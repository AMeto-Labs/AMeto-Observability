using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using MessagePack;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ameto.Core;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;
using HistogramBuckets = Ameto.Tracing.Storage.HistogramBuckets;

namespace Ameto.Tracing;

public static class TraceQueryEndpointMapper
{
    /// <summary>
    /// On <c>GET /api/traces/latency</c>: <c>true</c> when part of the window could not be read — what
    /// every row's <c>unreadable</c> says, and the only place it is said when there is no row.
    /// </summary>
    internal const string SpanUnreadableHeader = "X-Ameto-Span-Unreadable";

    /// <summary>
    /// On a trace read by its id — the detail, the flame graph — when it may lack spans (Д5): <c>unreadable</c>, a file
    /// that holds or held them is damaged or gone; <c>retry</c>, one could not be read right now, or the store is still
    /// loading; <c>limit</c> (<see cref="TraceReadReport.CodeOf"/>). On the compare view, which of the two:
    /// <c>a=retry, b=unreadable</c>. Absent when the trace was read whole — and it is on the flame graph's 404 too, for
    /// "not found" of a store with a hole in it is not "there is none".
    /// </summary>
    internal const string TraceIncompleteHeader = "X-Ameto-Trace-Incomplete";

    public static void MapTraceEndpoints(this WebApplication app)
    {
        // All trace read endpoints require the Traces view scope (admin bypasses).
        var group = app.MapGroup("").RequireAuthorization(ViewPolicies.Traces);

        // GET /api/traces/stats?from=&to=&buckets=&store=
        // Sidecar-based: percentiles and the histogram from the .stats sidecars (three reads per
        // segment in the window), volume/sparkline from the .tracesum volume headers. No span is
        // deserialized, so a quarter costs its segment count, not its span count.
        //   buckets — sparkline columns (default 20, the Traces page's tiles; the Statistics page
        //             asks for the grid its other charts use, so the three line up). The columns
        //             are EQUAL slices of [from, to], not aligned to any clock: a caller that wants
        //             them on a grid sends the grid's own bounds, as the Statistics page does.
        //   store   — `true` adds the store's counters (ITraceStoreStats: one pass over the segment
        //             catalogue, a file stat for any segment the catalogue has no length for). Off
        //             by default, so the Traces page's 30-second poll pays nothing for a figure it
        //             does not show.
        // The answer also carries the merged duration histogram, for the Statistics page.
        group.MapGet("/api/traces/stats", async (HttpContext ctx) =>
        {
            var statsProvider   = ctx.RequestServices.GetRequiredService<ITraceStatsProvider>();
            var summaryProvider = ctx.RequestServices.GetRequiredService<ITraceSummaryProvider>();
            var (from, to)      = ParseFromTo(ctx);
            int buckets         = ParseInt(ctx.Request.Query["buckets"], 20, 1, 2000);
            var storeStats      = ParseBool(ctx.Request.Query["store"]) ? ctx.RequestServices.GetService<ITraceStoreStats>() : null;

            var  read          = await statsProvider.GetWindowStatsAsync(from, to, ctx.RequestAborted);
            var  perService    = read.Services;
            var  mergedBuckets = new uint[HistogramBuckets.Count];
            long spans = 0, maxDuration = 0, minDuration = long.MaxValue;
            foreach (var svc in perService)
            {
                for (int i = 0; i < HistogramBuckets.Count; i++)
                    mergedBuckets[i] += svc.Buckets[i];
                spans += svc.SpanCount;
                if (svc.MaxDurationNanos > maxDuration) maxDuration = svc.MaxDurationNanos;
                if (svc.SpanCount > 0 && svc.MinDurationNanos < minDuration) minDuration = svc.MinDurationNanos;
            }

            var volume = await summaryProvider.GetTraceVolumeAsync(from, to, buckets, ctx.RequestAborted);
            var store  = storeStats?.GetStoreStats();
            if (TraceStoreGate.RefuseIfClosed(ctx, statsProvider, summaryProvider) is { } closed) { await closed; return; }

            double windowSeconds = Math.Max(1, (to - from).TotalSeconds);

            TraceStoreDto? storeDto = null;
            if (store is not null)
            {
                // The services the store knows: the cold headers' names, plus those the window's
                // aggregate saw (the hot tier has no header to list them in).
                var names = new HashSet<string>(store.Services, StringComparer.OrdinalIgnoreCase);
                foreach (var svc in perService) names.Add(svc.ServiceName);
                storeDto = new TraceStoreDto
                {
                    Spans         = store.Spans,
                    HotSpans      = store.HotSpans,
                    Segments      = store.Segments,
                    FileBytes     = store.FileBytes,
                    Services      = names.Count,
                    OldestStartMs = store.OldestStartNano / 1_000_000L,
                    NewestStartMs = store.NewestStartNano / 1_000_000L,
                };
            }

            var stats = new TraceStatsDto
            {
                TotalTraces    = volume.TotalTraces,
                ErrorRate      = volume.TotalTraces > 0 ? (double)volume.ErrorTraces / volume.TotalTraces * 100.0 : 0,
                P50LatencyMs   = HistogramBuckets.Percentile(mergedBuckets, 0.50, minDuration, maxDuration),
                P95LatencyMs   = HistogramBuckets.Percentile(mergedBuckets, 0.95, minDuration, maxDuration),
                P99LatencyMs   = HistogramBuckets.Percentile(mergedBuckets, 0.99, minDuration, maxDuration),
                ThroughputRps  = volume.TotalTraces / windowSeconds,
                TotalSparkline = volume.TotalSparkline,
                ErrorSparkline = volume.ErrorSparkline,
                From           = from.ToString("O"),
                To             = to.ToString("O"),
                MaxLatencyMs   = maxDuration / 1_000_000.0,
                SpanCount      = spans,
                ServiceCount   = perService.Count,
                Histogram      = new TraceHistogramDto { BoundsMs = HistogramBoundsMs, Counts = mergedBuckets },
                Store          = storeDto,
                SpanRead       = SpanReadDto.From(read),
            };

            await ctx.Response.WriteAsJsonAsync(stats, TraceStreamJson.Default.TraceStatsDto, cancellationToken: ctx.RequestAborted);
        });

        // GET /api/traces?from=&to=&service=&name=&status=&limit=&minDurationMs=&maxDurationMs=&httpStatus=
        // Served from .tracesum bodies (pre-aggregated per-trace rows) — no span deserialization.
        group.MapGet("/api/traces", async (HttpContext ctx) =>
        {
            var summaryProvider = ctx.RequestServices.GetRequiredService<ITraceSummaryProvider>();
            var (from, to)      = ParseFromTo(ctx);
            int limit           = ParseInt(ctx.Request.Query["limit"], 200, 1, 1000);
            if (!TryReadTraceFilter(ctx, out var filter, out string? refusal))
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsync(refusal);
                return;
            }

            var page = await FetchTracePageAsync(
                summaryProvider, filter, from, to, limit, ctx.RequestAborted);
            if (TraceStoreGate.RefuseIfClosed(ctx, summaryProvider) is { } closed) { await closed; return; }

            await ctx.Response.WriteAsJsonAsync(page.Rows);
        });

        // GET /api/traces/latency?from=&to=&service=
        // Returns per-service duration histograms + p50/p95/p99/p999 from .stats sidecars.
        group.MapGet("/api/traces/latency", async (HttpContext ctx) =>
        {
            var statsProvider = ctx.RequestServices.GetRequiredService<ITraceStatsProvider>();
            var (from, to)    = ParseFromTo(ctx);
            string? service   = NullIfEmpty(ctx.Request.Query["service"]);

            var read = await statsProvider.GetWindowStatsAsync(from, to, ctx.RequestAborted);
            if (TraceStoreGate.RefuseIfClosed(ctx, statsProvider) is { } closed) { await closed; return; }

            // Each row says what its own figures vouch for: how many of its spans may have started
            // outside the window, and whether part of the window could not be read at all (the
            // window's, the same on every row — a row cannot know which service a lost file held).
            var result = read.Services
                .Where(s => service is null || s.ServiceName.Equals(service, StringComparison.OrdinalIgnoreCase))
                .Select(s =>
                {
                    var buckets = s.Buckets;
                    var bounds  = HistogramBuckets.Bounds;
                    var dto = new
                    {
                        service       = s.ServiceName,
                        spanCount     = s.SpanCount,
                        errorCount    = s.ErrorCount,
                        p50Ms         = HistogramBuckets.Percentile(buckets, 0.50,  s.MinDurationNanos, s.MaxDurationNanos),
                        p95Ms         = HistogramBuckets.Percentile(buckets, 0.95,  s.MinDurationNanos, s.MaxDurationNanos),
                        p99Ms         = HistogramBuckets.Percentile(buckets, 0.99,  s.MinDurationNanos, s.MaxDurationNanos),
                        p999Ms        = HistogramBuckets.Percentile(buckets, 0.999, s.MinDurationNanos, s.MaxDurationNanos),
                        buckets       = BuildBucketList(s.Buckets),
                        exact         = s.OutsideAtMost == 0 && !read.Unreadable,
                        outsideAtMost = s.OutsideAtMost,
                        unreadable    = read.Unreadable,
                    };
                    return dto;
                })
                .ToList();

            // THE WINDOW'S WORD, WHERE A ROW CANNOT CARRY IT: a window none of whose spans could be
            // read has no row to say so on, and its empty array read as "no spans". In a header, so
            // the body stays the array every client parses; sent with every array — not with a
            // closed store's 503, which carries none — so a client can tell this server's "false"
            // from an older server's silence.
            ctx.Response.Headers[SpanUnreadableHeader] = read.Unreadable ? "true" : "false";
            await ctx.Response.WriteAsJsonAsync(result);
        });

        // GET /api/traces/compare?a={traceId}&b={traceId}
        group.MapGet("/api/traces/compare", static (HttpContext ctx) =>
            TraceStoreGate.RefuseIfClosed<ITraceProvider>(ctx) ?? WriteCompareAsync(ctx));

        // GET /api/traces/service-graph?from=&to=
        group.MapGet("/api/traces/service-graph", async (HttpContext ctx) =>
        {
            var graphProvider = ctx.RequestServices.GetRequiredService<IServiceGraphProvider>();
            var (from, to)    = ParseFromTo(ctx);
            var graph = await graphProvider.GetServiceGraphAsync(from, to, ctx.RequestAborted);
            if (TraceStoreGate.RefuseIfClosed(ctx, graphProvider) is { } closed) { await closed; return; }
            await ctx.Response.WriteAsJsonAsync(graph);
        });

        // POST /api/traces/query  — TraceQL
        // Body: { "query": "{ .http.status_code = 500 }", "from": "...", "to": "...", "limit": 100 }
        group.MapPost("/api/traces/query", async (HttpContext ctx) =>
        {
            TraceQueryRequest? req = null;
            try { req = await ctx.Request.ReadFromJsonAsync<TraceQueryRequest>(ctx.RequestAborted); }
            catch { ctx.Response.StatusCode = 400; await ctx.Response.WriteAsync("Invalid JSON"); return; }

            if (req is null || string.IsNullOrWhiteSpace(req.Query))
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsync("'query' field is required");
                return;
            }

            SpanPredicate predicate;
            try   { predicate = TraceQLParser.Parse(req.Query); }
            catch (TraceQLException ex)
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsync($"TraceQL parse error: {ex.Message}");
                return;
            }

            var from  = ParseDate(req.From) ?? DateTimeOffset.UtcNow.AddHours(-1);
            var to    = ParseDate(req.To)   ?? DateTimeOffset.UtcNow;
            int limit = Math.Clamp(req.Limit, 1, 1000);

            var provider = ctx.RequestServices.GetRequiredService<ITraceProvider>();
            List<TraceRowDto> rows;
            try { rows = await NewestTracesAsync(provider, predicate, from, to, limit, ctx.RequestAborted); }
            catch (TraceQLException ex)
            {
                // A query that parsed and could not be run to the end: a regular expression past its
                // clock (RegexPredicate.MatchTimeout), or its matches past the query's budget
                // (TraceQLMatchBudget). The query's fault, said as the parse errors are.
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsync($"TraceQL error: {ex.Message}");
                return;
            }
            if (TraceStoreGate.RefuseIfClosed(ctx, provider) is { } closed) { await closed; return; }
            await ctx.Response.WriteAsJsonAsync(rows);
        });

        // GET /api/traces/query/stream?ql=&from=&to=&max=&ticket=   — TraceQL over SSE
        //
        // GET, and the query text rides in ?ql=, because EventSource can neither POST nor
        // carry a body. Auth is the ?ticket= single-use ticket, which needs nothing here:
        // redemption is a JwtBearerEvents.OnMessageReceived hook on the bearer scheme itself
        // (Ameto.Server/Auth/AuthServiceExtensions.cs), and this group's policy includes it.
        group.MapGet("/api/traces/query/stream", async (HttpContext ctx, ILoggerFactory loggerFactory) =>
        {
            var provider   = ctx.RequestServices.GetRequiredService<ITraceProvider>();
            var (from, to) = ParseFromTo(ctx);
            int max        = ParseInt(ctx.Request.Query["max"], 2000, 1, 5000);
            string ql      = ctx.Request.Query["ql"].ToString();
            if (TraceStoreGate.RefuseIfClosed(ctx, provider) is { } closed) { await closed; return; }

            await BeginEventStreamAsync(ctx);
            using var sse = new SseJsonWriter(ctx.Response.Body, TraceDetailJson.WriterOptions(ctx));   // done / query-error in the host encoding (#94)
            try
            {
                SpanPredicate predicate;
                try { predicate = TraceQLParser.Parse(ql); }
                catch (TraceQLException ex)
                {
                    // A parse error is a query-error FRAME on a 200, never a 400. EventSource
                    // never exposes the body of a non-200 response — the page would get an
                    // anonymous `error` event and the banner would have nothing to show but
                    // "connection failed", throwing away the one diagnostic that names the
                    // typo. The status line is the wrong channel for a browser that cannot
                    // read it.
                    await SafeErrorAsync(sse, $"TraceQL parse error: {ex.Message}", ctx);
                    return;
                }

                // ONE PAGER, ONE BUDGET FOR THE STREAM: its pages are one query, so their matches are
                // timed together. A budget per page would let a stream of max / QlStreamPageSize pages
                // match for that many times TraceQLMatchBudget.Limit.
                var pager = new TraceQLPager(provider, predicate, SpanScan.NanosOf(from), SpanScan.NanosOf(to));
                await FinishStreamAsync(sse, await StreamTraceQLAsync(ctx, sse, max, pager), ctx);
            }
            catch (OperationCanceledException) { /* client disconnected */ }
            catch (TraceQLException ex)
            {
                // The query's own fault, met while it ran — a regular expression past its clock, or the
                // stream's matches past its budget: its words name a pattern and nothing of the store, so
                // they go to the page as they are.
                await SafeErrorAsync(sse, $"TraceQL error: {ex.Message}", ctx);
            }
            catch (Exception ex)
            {
                loggerFactory.CreateLogger(TraceStreamLogCategory)
                             .LogError(ex, "TraceQL stream failed after the response had opened");
                // A stable sentence for the client; the exception text can name segment paths
                // and internals, and it is already in the log where it belongs.
                await SafeErrorAsync(sse, "The trace search failed while streaming results. See the server log for details.", ctx);
            }
        });

        // GET /api/traces/stream?from=&to=&service=&name=&status=&minDurationMs=&maxDurationMs=&httpStatus=&max=&ticket=
        // The filter list of GET /api/traces, streamed — same filters, same rows, same order.
        group.MapGet("/api/traces/stream", async (HttpContext ctx, ILoggerFactory loggerFactory) =>
        {
            var summaryProvider = ctx.RequestServices.GetRequiredService<ITraceSummaryProvider>();
            var (from, to)      = ParseFromTo(ctx);
            bool filterRead     = TryReadTraceFilter(ctx, out var filter, out string? refusal);
            int max             = ParseInt(ctx.Request.Query["max"], 2000, 1, 5000);
            if (TraceStoreGate.RefuseIfClosed(ctx, summaryProvider) is { } closed) { await closed; return; }

            await BeginEventStreamAsync(ctx);
            using var sse = new SseJsonWriter(ctx.Response.Body, TraceDetailJson.WriterOptions(ctx));   // done / query-error in the host encoding (#94)
            try
            {
                // A filter the server cannot apply as written is a query-error FRAME on a 200, as
                // the TraceQL stream's parse error is: EventSource never exposes the body of a
                // non-200, and the page shows this frame's text in its banner.
                if (!filterRead)
                {
                    await SafeErrorAsync(sse, refusal!, ctx);
                    return;
                }

                var end = await StreamTracePagesAsync(ctx, sse, max, FilterStreamPageSize, from, to,
                    (pageTo, size, ct) => FetchTracePageAsync(summaryProvider, filter, from, pageTo, size, ct));

                await FinishStreamAsync(sse, end, ctx);
            }
            catch (OperationCanceledException) { /* client disconnected */ }
            catch (Exception ex)
            {
                loggerFactory.CreateLogger(TraceStreamLogCategory)
                             .LogError(ex, "Trace list stream failed after the response had opened");
                await SafeErrorAsync(sse, "The trace list failed while streaming results. See the server log for details.", ctx);
            }
        });

        // GET /api/traces/{traceId}/flamegraph
        group.MapGet("/api/traces/{traceId}/flamegraph",
            static (HttpContext ctx, string traceId) =>
                TraceStoreGate.RefuseIfClosed<ITraceProvider>(ctx) ?? WriteFlamegraphAsync(ctx, traceId));

        // GET /api/traces/index — what the trace-id index is doing, and whether it is finished.
        //
        // The numbers nobody had. A trace lookup used to consult every cold segment and inflate
        // every segment's trace index to do it, and that went unnoticed for as long as it did
        // because the segment count and the weight of those indexes were invisible from outside.
        // Cheap enough to poll: it reads the snapshot and stats the run files, nothing else.
        group.MapGet("/api/traces/index", (HttpContext ctx) =>
        {
            var engine = ctx.RequestServices.GetService<Storage.TraceStorageEngine>();
            return engine is null
                ? Results.NotFound()
                : Results.Json(engine.DescribeIndex());
        });

        // GET /api/traces/{traceId}
        group.MapGet("/api/traces/{traceId}",
            static (HttpContext ctx, string traceId) =>
                TraceStoreGate.RefuseIfClosed<ITraceProvider>(ctx) ?? WriteTraceDetailAsync(ctx, traceId));
    }

    // ── Trace detail and flame graph ──────────────────────────────────────────

    /// <summary>
    /// <c>GET /api/traces/{traceId}</c>: every span of one trace, in start order. A method rather
    /// than a lambda in <see cref="MapTraceEndpoints"/> so <c>TraceDetailAllocProbe</c> can drive
    /// the handler itself over a <c>DefaultHttpContext</c>, without a host.
    ///
    /// <para>WRITTEN, NOT SERIALISED. Each span goes straight from the record into the response —
    /// ids as hex into the writer, the attribute map transcoded out of its msgpack bytes by
    /// <see cref="TraceDetailJson"/> — where it used to become a <see cref="SpanDto"/> with three id
    /// strings, a <c>Dictionary&lt;string,string&gt;</c> and a string per attribute value, all of
    /// them buffered in a list until the last span arrived, and then walked back out by the
    /// reflection serialiser. On a hot-tier trace that route also DECODED the blob through
    /// <see cref="SpanRecord.Attributes"/>, which memoises the dictionary on the record — so one
    /// look at a trace left every one of its spans ~1.5 KB heavier in the live tier until it
    /// flushed (<c>TraceDetailAllocProbe.A_trace_detail_or_compare_does_not_inflate_the_hot_tier_it_read</c>).</para>
    ///
    /// <para>THE BYTES ARE THE OLD BYTES, pinned by <c>TraceDetailShapeTests</c>: the same property
    /// names and order, every attribute value still the STRING <c>ToString()</c> gave it under the
    /// request's culture, and the host's JSON encoder (see <see cref="TraceDetailJson.WriterOptions"/>).
    /// </para>
    ///
    /// <para>STREAMED, and nothing is written before the first span arrives: the provider does all
    /// of its reading before it yields anything (it sorts the union of both tiers), so a lookup
    /// that fails still fails before the response has started — a 500, as before — and once a span
    /// is in hand the rest are already in memory.</para>
    /// </summary>
    internal static async Task WriteTraceDetailAsync(HttpContext ctx, string traceId)
    {
        if (!TraceId.TryParseHex(traceId, out var tid))
        {
            ctx.Response.StatusCode = 400;
            return;
        }
        var provider = ctx.RequestServices.GetRequiredService<ITraceProvider>();
        var body     = ctx.Response.BodyWriter;

        Utf8JsonWriter? json    = null;
        long            flushed = 0;
        var             report  = new TraceReadReport();
        try
        {
            await foreach (var s in provider.GetTraceAsync(tid, report, int.MaxValue, ctx.RequestAborted))
            {
                if (json is null)
                {
                    // The report is complete before the first span comes, and no byte is sent before it.
                    SayIncomplete(ctx, TraceReadReport.CodeOf(report.Gaps));
                    json = TraceDetailJson.BeginArray(ctx);
                }
                TraceDetailJson.WriteSpan(json, s);

                if (json.BytesCommitted + json.BytesPending - flushed < TraceDetailJson.FlushThresholdBytes)
                    continue;
                json.Flush();
                flushed = json.BytesCommitted;
                // No token, as WriteAsJsonAsync passed none that could fail a write: a client that
                // has gone completes the pipe, and that is the signal to stop writing.
                if ((await body.FlushAsync()).IsCompleted) return;
            }

            // NOTHING CAME BACK, and nothing is written yet: ask again (#95). A store that closed
            // after the route's check refused this read and answered empty — which is not "a trace
            // with no spans". A trace that did come back was read whole, inside the engine.
            if (json is null && TraceStoreGate.RefuseIfClosed(ctx, provider) is { } closed) { await closed; return; }

            if (json is null)
            {
                SayIncomplete(ctx, TraceReadReport.CodeOf(report.Gaps));
                json = TraceDetailJson.BeginArray(ctx);
            }
            json.WriteEndArray();
            json.Flush();
            await body.FlushAsync();
        }
        finally { json?.Dispose(); }
    }

    /// <summary>
    /// <c>GET /api/traces/compare?a=&amp;b=</c>: <c>{"traceA":[…],"traceB":[…]}</c>, each array exactly
    /// the body <see cref="WriteTraceDetailAsync"/> writes for that trace — and for the same reasons
    /// written from the records: it used to build a <see cref="SpanDto"/> per span of BOTH traces,
    /// and to decode every hot-tier span's blob through the memoising
    /// <see cref="SpanRecord.Attributes"/>, which left both traces ~1.5 KB per span heavier in the
    /// live tier. <c>TraceDetailShapeTests</c> pins the body.
    /// </summary>
    internal static async Task WriteCompareAsync(HttpContext ctx)
    {
        var provider = ctx.RequestServices.GetRequiredService<ITraceProvider>();
        string? aHex = ctx.Request.Query["a"];
        string? bHex = ctx.Request.Query["b"];

        if (!TraceId.TryParseHex(aHex, out var tidA) || !TraceId.TryParseHex(bHex, out var tidB))
        {
            ctx.Response.StatusCode = 400;
            await ctx.Response.WriteAsync("'a' and 'b' must be valid 32-char hex trace IDs");
            return;
        }

        // Both traces are collected before anything is written, as before: a lookup that fails is
        // still a 500 before the response has started. What is collected is the records the
        // provider already holds — no DTO, no dictionary, no decode memoised onto the hot tier.
        var (reportA, reportB) = (new TraceReadReport(), new TraceReadReport());
        var taskA = CollectSpansRawAsync(provider, tidA, reportA, ctx.RequestAborted);
        var taskB = CollectSpansRawAsync(provider, tidB, reportB, ctx.RequestAborted);
        await Task.WhenAll(taskA, taskB);

        // Asked again after the read (#95): the route's check came before it, and a store closing
        // in between answers empty arrays, not two traces.
        if (TraceStoreGate.RefuseIfClosed(ctx, provider) is { } closed) { await closed; return; }

        SayIncomplete(ctx, (TraceReadReport.CodeOf(reportA.Gaps), TraceReadReport.CodeOf(reportB.Gaps)) switch
        {
            (null, null)     => null,
            ({ } a, null)    => $"a={a}",
            (null, { } b)    => $"b={b}",
            ({ } a, { } b)   => $"a={a}, b={b}",
        });
        await TraceDetailJson.WriteCompareAsync(ctx, taskA.Result, taskB.Result);
    }

    /// <summary>
    /// <c>GET /api/traces/{traceId}/flamegraph</c> — a method for the same reason as
    /// <see cref="WriteTraceDetailAsync"/>. The tree is written by <see cref="TraceFlamegraphJson"/>,
    /// iteratively and with the host's encoder, where it used to be a <see cref="FlamegraphNode"/>
    /// graph handed to the reflection serialiser — which answered 500 for any trace deeper than 32
    /// levels (issue #91).
    /// </summary>
    internal static async Task WriteFlamegraphAsync(HttpContext ctx, string traceId)
    {
        if (!TraceId.TryParseHex(traceId, out var tid))
        {
            ctx.Response.StatusCode = 400;
            return;
        }
        var provider = ctx.RequestServices.GetRequiredService<ITraceProvider>();
        var report   = new TraceReadReport();
        var spans    = await CollectSpansRawAsync(provider, tid, report, ctx.RequestAborted);

        // Asked again after the read (#95), before a 404 says "trace not found" about a store that
        // closed after the route's check and refused the read.
        if (TraceStoreGate.RefuseIfClosed(ctx, provider) is { } closed) { await closed; return; }

        SayIncomplete(ctx, TraceReadReport.CodeOf(report.Gaps));
        if (spans.Count == 0) { ctx.Response.StatusCode = 404; return; }

        await TraceFlamegraphJson.WriteAsync(ctx, spans);
    }

    // ── SSE streaming ─────────────────────────────────────────────────────────

    /// <summary>Rows per internal page — what the Angular client asked for per HTTP round trip.</summary>
    private const int QlStreamPageSize     = 200;
    private const int FilterStreamPageSize = 500;

    /// <summary>Log category for trace-stream failures reported to clients only in summary.</summary>
    private const string TraceStreamLogCategory = "Ameto.Tracing.Stream";

    /// <summary>
    /// Commits the response as an event stream BEFORE any framing: headers first, then an
    /// empty-body flush, so the client's EventSource opens on the status line rather than on
    /// the first row — which on a query that matches nothing would never arrive.
    /// </summary>
    private static async Task BeginEventStreamAsync(HttpContext ctx)
    {
        ctx.Response.ContentType          = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers.Connection   = "keep-alive";
        // nginx buffers proxied responses by default, and this feature ships behind one — the
        // deployment serves Ameto under a /ameto prefix (see Ameto.Server/config.yml). Buffered,
        // every frame is held until the handler returns and streaming buys nothing at all.
        // NOTE: the log SSE endpoints (GET /api/events and /api/events/live in
        // Ameto.Server/EndpointMapper.cs) do NOT set this header — if the live tail is choppy
        // behind that same proxy, this is why.
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
    }

    /// <summary>
    /// How long one stream may run before it gives up and says so. A window can be arbitrarily
    /// wide over arbitrarily many cold segments, and neither the page loop nor the scans under
    /// it were otherwise bounded by anything but the client hanging up — a pathological request
    /// could hold a handler and a connection for as long as the process lived.
    ///
    /// <para>Deliberately NOT QueryGuard: the trace endpoints have never taken a slot from it,
    /// and giving them one would change what a trace search costs the log path. This is a wall
    /// clock and nothing else.</para>
    ///
    /// <para>Settable only so a test can reach the deadline branch without spending two minutes
    /// in it; production never assigns it.</para>
    /// </summary>
    internal static TimeSpan StreamDeadline { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The longest the stream may stay silent. nginx's <c>proxy_read_timeout</c> defaults to
    /// 60 s BETWEEN READS from upstream, and this deployment sits behind one (see
    /// Ameto.Server/config.yml) — so the month-wide cold scan this feature exists for is exactly
    /// the request whose first page outlives the proxy's patience. The connection is then torn
    /// down, EventSource reports an anonymous failure, and the user gets nothing; it is not even
    /// retryable, because the SSE ticket is single-use. <c>X-Accel-Buffering: no</c> does not
    /// help: it turns off BUFFERING, not the read timeout.
    ///
    /// <para>Settable for the same reason as <see cref="StreamDeadline"/>: a test proving that a
    /// keepalive reaches the WIRE cannot wait fifteen seconds for one. Production never assigns
    /// it.</para>
    /// </summary>
    internal static TimeSpan StreamKeepalive { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>One bounded page of trace rows, newest-first, over <c>[from, pageTo]</c>.</summary>
    private delegate Task<TracePage> TracePageFetcher(
        DateTimeOffset pageTo, int pageSize, CancellationToken ct);

    /// <summary>
    /// A page of rows plus the two bits the paging loop cannot infer for itself: whether the
    /// fetch behind it stopped for want of ROOM or for want of DATA, and how deep into the
    /// window it actually looked.
    /// </summary>
    /// <param name="ScanFloorNano">
    /// THE HEIGHT ABOVE WHICH THIS FETCH SETTLED ITS WINDOW: every match STRICTLY ABOVE it was
    /// emitted or deliberately filtered out, and nothing at or below it was necessarily looked
    /// at. <c>long.MinValue</c> means the fetch read the window out to its floor.
    ///
    /// Floors compose by MAXIMUM, never by minimum. Each one names a height above which some
    /// part of the work is settled, so only the highest is a claim all the others sit under.
    ///
    /// IT IS NOT THE CURSOR. See <see cref="StreamTracePagesAsync"/> for what it is instead.
    /// </param>
    /// <param name="Unreadable">
    /// True when the fetch met a segment inside its window it COULD NOT READ, rather than one it
    /// had no room left to open. Carried separately from the floor because the engine heals a
    /// vanished segment out of its snapshot on the page that discovers it — see
    /// <see cref="TraceListPage.Unreadable"/>. The paging loop makes it STICKY for the life of the
    /// stream, which is the only thing that stops a later page reporting the window exhausted.
    /// </param>
    private readonly record struct TracePage(
        List<TraceRowDto> Rows, long ScanFloorNano, bool Unreadable)
    {
        /// <summary>
        /// Derived rather than passed, so the contradictory pair cannot be constructed: capped
        /// with no floor has no honest ending, and a floor with "not capped" invites a caller to
        /// page past it. One fact, one field.
        /// </summary>
        public bool Capped => ScanFloorNano != long.MinValue;
    }

    /// <summary>Why the paging loop stopped. Only the first two earn an <c>event: done</c>.</summary>
    private enum StreamEnd
    {
        /// <summary>The window was read out to its floor. The strong, positive claim.</summary>
        Complete,
        /// <summary>The caller's <c>max</c> was reached with window left — <c>done</c>, but not complete.</summary>
        MaxRows,
        /// <summary>
        /// The loop reached the bottom of the window, but a page had settled its window only
        /// down to a height ABOVE where the cursor then went — the band between was never read
        /// and never will be. Results are truncated.
        /// </summary>
        RegionSkipped,
        /// <summary>
        /// A page met a segment it COULD NOT READ. Separate from <see cref="RegionSkipped"/>
        /// because the advice is the opposite: a budget skip comes back with a narrower window,
        /// a file that will not open does not — see <see cref="FinishStreamAsync"/>.
        /// </summary>
        RegionUnreadable,
        /// <summary>The cursor could not move off a millisecond — results are truncated.</summary>
        TimestampCollision,
        /// <summary>
        /// A page produced neither a row to page from nor a floor below the cursor — a segment
        /// that would not open, or a scan that got no further than the window's own ceiling.
        /// Results are truncated, and NOT for a reason that has anything to do with milliseconds.
        /// </summary>
        NoProgress,
        /// <summary>A row's start time cannot be turned into a cursor at all — results are truncated.</summary>
        UnusableTimestamp,
        /// <summary>The wall clock ran out — results are partial.</summary>
        Deadline,
    }

    /// <summary>
    /// Streams up to <paramref name="max"/> rows by driving the existing BOUNDED page
    /// computation backwards through the window — the very loop the Angular client ran across
    /// HTTP round trips, minus the round trips.
    ///
    /// <para>THE FILTER LIST'S STREAM ALONE since Д5: a TraceQL query's is <see cref="StreamTraceQLAsync"/>,
    /// which keeps its own cursor. What is said below of the TraceQL fetch was measured when both came
    /// through here, and is true of the scans that stream makes.</para>
    ///
    /// <para>The source cannot stream: GetTraceListAsync returns a finished list. Rewriting it into a
    /// streaming group-by is not the answer — the spans of one trace are spread in time, so a row
    /// emitted before its scan window closes can be emitted incomplete.</para>
    ///
    /// <para>WHAT THE PAGING COSTS, honestly. Each page re-enters the fetch over a narrower
    /// window, and what the narrower window saves differs by where the rows live:</para>
    /// <list type="bullet">
    ///   <item>cold segments ENTIRELY newer than the cursor fail the segment-level range check
    ///   and are never opened again. This is the saving, and it is real;</item>
    ///   <item>a segment that STRADDLES the cursor is reopened, its body decompressed and its
    ///   rows re-parsed, on every page it straddles — and <c>SelectCompactionBatch</c> groups
    ///   sources within a 24-hour window, so a compacted segment can straddle a whole day of
    ///   pagination. The <c>[from, to]</c> bound now pushed into
    ///   <c>TraceSummarySidecar.TryReadSummaries</c> cuts the per-row allocation but not the
    ///   decompression: the body is one LZ4 blob with no index;</item>
    ///   <item>the HOT TIER is read through its START INDEX (#94): every tier list carries the
    ///   bounds of each 128-span block of it, in arrival order (<c>SpanStartIndex</c>), and both
    ///   fetchers read the unflushed spans after the engine's read lock is released. The TraceQL
    ///   fetch (<c>SearchSpansAsync</c>) visits blocks newest-first and stops once nothing it has
    ///   not read could make the cut, so — when spans arrive roughly in start order — a page reads
    ///   about the spans it returns and a block more, wherever in the window it is. The list fetch
    ///   CANNOT stop early — every in-window trace is merged, because its filters run after the
    ///   merge and the cold walk's scan cap counts the merge — but it opens no block wholly outside
    ///   its window, and it makes rows (a summary, a service array, the root's HTTP method and
    ///   path) only for the <c>limit</c> it returns. Measured (Release, a 49 000-span hot tier
    ///   arriving in order, ten spans a trace, pages 0-5 walking down the window; tiered compilation
    ///   off, so no measured call runs code the JIT has not optimised yet — with it on, a short probe
    ///   times tier-0 code and reads several times these; old and new runs interleaved, two a side):
    ///   the filter list's 500-row pages 3.0, 2.7, 2.5, 2.2, 1.9, 1.4 MB and 4.4, 4.5, 4.2, 3.7, 2.6,
    ///   2.5 ms before, 1.2, 1.2, 1.1, 1.0, 0.9, 0.6 MB and 1.6, 1.3, 1.3, 1.1, 1.1, 0.8 ms after; the
    ///   TraceQL page's engine call (2 000 spans) 638 KB and 4.5-6.4 ms — all of it inside the read
    ///   lock — before, 275 KB and 0.33-0.37 ms, none of it inside the lock, after.
    ///   <para>AND WHEN THEY DO NOT (#127). A block's bounds used to cover all of its spans, so one
    ///   span from a clock running ahead kept its whole block in every TraceQL page, and one long span
    ///   reported late kept its block in every list page reaching back over its duration: at one span
    ///   in a hundred 30 s ahead a TraceQL page read most of the tier again (#122 review L1). The index
    ///   now lists a span more than a second outside its block's range instead of widening the range,
    ///   and both fetchers read each listed span on its own. On <c>TraceStreamPageProbe</c>'s
    ///   disordered tier (one span in a hundred 30 s ahead, one in fifty 10 s late) the TraceQL page's
    ///   engine call reads 2 032-2 168 of the 49 000 spans, against 31 720-41 960 before, in
    ///   0.39-0.48 ms against 1.8-2.0; a list page reads its window and the late spans that start in
    ///   it — page 2 of that stream reads 39 239 spans for the 38 911 in its window, against 49 000. A
    ///   skew under the second, a skewed producer's run of four or more, and anything past the list's
    ///   4 096 still widen their blocks, as before. The walk's pooled buffers stay under the
    ///   large-object threshold at any number of outliers: the blocks' at 24 bytes and the tier's block
    ///   count, the window's outliers apart at 16 bytes each, 64 KB at a list's cap.</para></item>
    /// </list>
    /// <para>NOT MEMOISED, and a memo keyed on the tier generation cannot be made to serve this —
    /// the question was put by the plan (issue #83, TS "SSE hot-tier re-walk") and the answer is
    /// recorded here so it is not asked again. What a page computes is a function of its WINDOW:
    /// <c>MergeSpanInto</c> only merges spans inside <c>[from, pageTo]</c>, so a trace straddling
    /// the ceiling contributes a different summary on every page, and every page of a stream has a
    /// different ceiling. A memo keyed on (window, filters, cold array, unflushed generation, hot
    /// count) — the key <c>TraceStorageEngine</c> already uses for its aggregate memo — is exact
    /// and would never hit here: the window moves every page, and on a live server the hot count
    /// moves between any two pages as well. A memo keyed on the tier alone would have to hold
    /// every trace's spans to re-derive a window's summary from them, which is the walk again with
    /// a copy of the tier on top. What cut the cost was inside the engine (#94): an index of the
    /// unflushed spans by start time, extended per append and replaced per generation, so a page
    /// visits only the blocks of its own window, and a TraceQL hot pass bounded like the cold one.
    /// The list's hot merge stays unbounded for the reason given above; it is the rows it no longer
    /// makes, and the blocks it no longer opens, that it saves.</para>
    /// <para>So the cost is bounded by the number of pages, not independent of it, and the
    /// per-page scan budget (<c>max(limit*5, 500)</c> merged summaries) is a budget on the MERGE,
    /// not on the reading: <c>MaxSpansPerPass</c> lets one compacted segment hold 200 000 spans,
    /// which is tens of thousands of summary rows read to fill 2 500 slots. <c>visitedAny</c>
    /// makes reading the first relevant segment unconditional on top of that.</para>
    /// </summary>
    private static async Task<StreamOutcome> StreamTracePagesAsync(
        HttpContext       ctx,
        SseJsonWriter     sse,
        int               max,
        int               pageSize,
        DateTimeOffset    from,
        DateTimeOffset    to,
        TracePageFetcher  fetchPage)
    {
        var ct = ctx.RequestAborted;

        // The scans get their own token so the deadline can cut a page that is taking for ever,
        // while the FRAMES keep being written under the request token alone — a deadline that
        // could fire in the middle of a `data:` line would corrupt the very frame that has to
        // carry the bad news.
        using var deadline = new DeadlineScope(ct, StreamDeadline);
        var scanCt = deadline.Token;

        // Each row in the host's encoding, byte for byte what GET /api/traces and POST /api/traces/query
        // send for it — not the SSE writer's default one (issue #93; see TraceStreamRowJson).
        using var rowJson = new TraceStreamRowJson(ctx);

        // NOTHING HERE MAY GROW WITH THE NUMBER OF MATCHES IN THE WINDOW. The dedupe set is
        // capped by `max` and each page by `pageSize`; a month-wide query on a busy service is
        // the shape that killed a 512 MB server when a collection was allowed to track matches
        // instead of results (see 3fc5472).
        var  seen      = new HashSet<string>(StringComparer.Ordinal);
        int  emitted   = 0;
        long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        // THE CURSOR IS A NANOSECOND, and the millisecond it rounds up to is only how the fetch
        // is ASKED. The providers take a millisecond-resolution ceiling — GetTraceListAsync and
        // SearchSpansAsync both open with `to.ToUnixTimeMilliseconds() * 1_000_000` — and
        // rounding a nanosecond cursor DOWN to reach one opens a hole that no later page can
        // close, so the ask is rounded UP and the boundary millisecond deliberately OVERLAPS.
        //
        // Doing the ARITHMETIC in that rounded millisecond as well is what put rows out of order.
        // A row inside the overlap band that the previous page did not return — because a segment
        // was budget-skipped — arrived on the next page AFTER rows older than it, and the dedupe
        // set cannot help: it stops the SAME trace recurring, not a DIFFERENT one. Found by a
        // 40-shape property fuzz, minimised to 0.5 ms, and it is exactly the invariant
        // AssertNewestFirstAcrossPages claims. Below, `cursorNano` is the real boundary: the
        // fetch is still asked for the enclosing millisecond, and the rows that come back above
        // the cursor are the overlap — duplicates, or rows in a band this stream has already
        // reported it jumped.
        long fromNano   = from.ToUnixTimeMilliseconds() * 1_000_000L;
        long cursorNano = to.ToUnixTimeMilliseconds()   * 1_000_000L;

        // STICKY, and it is the whole honesty story of this loop. Set the moment a page's cursor
        // lands BELOW the height that page settled its window down to: the band between them was
        // examined by nobody, and every later ceiling is lower still, so nobody ever will. Once
        // set it can never be unset — a later page reading ITS window out says nothing about the
        // band an earlier one jumped, and treating it as if it did is exactly the false `done`
        // this endpoint exists to stop.
        bool skippedRegion = false;

        // STICKY FOR A SECOND, STRONGER REASON. A page that could not READ a segment does not
        // merely leave a band for a later page: the engine REMOVES a vanished segment from its
        // snapshot on the page that discovers it, so no later page can find it, fail on it, or
        // report its floor. The fault is therefore recorded exactly once, and if the cursor never
        // had to descend past that one floor the flag above never fired either — every later page
        // saw a clean window and the stream ended `done {"complete":true}` over half of it.
        // Measured through this route: two segments of 40 traces, the OLDER one unlinked, 40 rows
        // delivered and a positive claim of completeness. Note the shape of the bug — the SAME
        // fault with the segment NEWER, or with the file corrupt but still PRESENT, was reported
        // correctly, because those two keep re-arriving on later pages. This flag is what a
        // healed snapshot costs.
        //
        // THIS FLAG IS NOT THE MEMORY, and it must not be mistaken for one. It is a LOCAL: it
        // dies with the stream, while the removal it compensates for is process-wide and
        // permanent. On its own it therefore only ever moved the bug one request along — the
        // stream that discovered the fault reported it and the IDENTICAL request behind it, which
        // in the product is the refresh button next to the banner, got a clean `done`. The record
        // that survives a request lives in the engine (VanishedRegionLog), reaches this loop as
        // `page.Unreadable` like any other, and is why a page can arrive here NOT capped and still
        // carrying the bit. What this flag does is keep it once it has arrived.
        bool unreadableRegion = false;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // On the wall clock as well as through the token: the token cuts a fetch that is
            // already running, this one catches a loop whose pages keep completing, each of
            // them cheap, long after the stream as a whole should have given up.
            if (System.Diagnostics.Stopwatch.GetElapsedTime(startedAt) >= StreamDeadline)
                return new StreamOutcome(StreamEnd.Deadline, skippedRegion, unreadableRegion);

            // The millisecond the fetch is asked for: the lowest boundary the cursor does not sit
            // above, so nothing between the cursor and it can be missed by the ask.
            if (!TryCeilToMillisecond(cursorNano, out var pageTo))
                return new StreamOutcome(StreamEnd.UnusableTimestamp, skippedRegion, unreadableRegion);

            TracePage page;
            try
            {
                // OFF THE HANDLER THREAD, DELIBERATELY. The keepalive below can only fire while
                // this await is pending, and nothing in the fetch chain ever pends: SpanReader
                // contains no await tokens at all, the .tracesum sidecar path is a blocking
                // FileStream + LZ4 + parse, and the async iterators over them hand back
                // synchronously-completed ValueTasks. Passing `fetchPage(...)` straight in as an
                // ARGUMENT was worse still — arguments are evaluated before the callee is
                // entered, so the whole scan ran to completion before the keepalive helper had
                // begun. Either way `work.IsCompleted` was true on entry, the keepalive loop
                // never ran a single iteration, and the stream was silent for the entire first
                // page — the exact stretch on a month-wide scan that outlives nginx's 60 s
                // proxy_read_timeout, which is what the keepalive was added to prevent.
                //
                // Task.Run is therefore the fix and not a workaround: the scan is blocking work,
                // and blocking work belongs on the pool while the handler stays free to write.
                var pageCursor = pageTo;
                page = await AwaitWithKeepaliveAsync(
                    Task.Run(() => fetchPage(pageCursor, pageSize, scanCt), scanCt),
                    sse, StreamKeepalive, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Ours, not the client's.
                return new StreamOutcome(StreamEnd.Deadline, skippedRegion, unreadableRegion);
            }

            // Once true, always true: nothing later makes a file that would not open readable,
            // and the engine has already dropped a vanished one from the snapshot so no later
            // page will even try.
            unreadableRegion |= page.Unreadable;

            // Data frames are written HERE and keepalives only inside the await above, so the two
            // can never interleave: one thread of control, and the helper has returned before the
            // first `data:` byte of this page is written.
            //
            // The oldest row the page RETURNED, which is not the oldest it EMITTED: a row an
            // earlier page already sent still bounds where this fetch looked, and it is the
            // bound, not the novelty, that the cursor is made of. Taken as a minimum rather than
            // as `Rows[^1]` because "the fetch sorts newest-first" is a property of two separate
            // implementations and a cursor that silently depends on it is a cursor waiting to be
            // wrong.
            long oldestReturned = long.MaxValue;
            long oldestEmitted  = long.MaxValue;   // how deep this stream has actually delivered
            foreach (var row in page.Rows)
            {
                if (row.StartTimeUnixNano < oldestReturned) oldestReturned = row.StartTimeUnixNano;

                // THE OVERLAP BAND, and the only place rows are held back. `pageTo` is the cursor
                // rounded UP, so this page was asked for up to a millisecond MORE than the cursor
                // allows. A row in that sliver is one of two things:
                //   * one an earlier page already sent — the ordinary case, and the reason the
                //     rounding is safe at all;
                //   * one no page has sent, because the segment holding it was skipped. Emitting
                //     THAT is the sub-millisecond inversion: a row newer than one the client has
                //     already appended, in a list it renders in arrival order and never re-sorts.
                // Neither may be emitted here. The second is a row this stream will never deliver
                // — every later ceiling is lower — so it is reported, exactly as any other jumped
                // band is. In practice the floor test below has already set the flag whenever a
                // skipped segment is the cause; what this catches on its own is a row INGESTED
                // between two pages, which no floor knows about.
                if (row.StartTimeUnixNano > cursorNano)
                {
                    if (!seen.Contains(row.TraceId)) skippedRegion = true;
                    continue;
                }

                if (!seen.Add(row.TraceId)) continue;
                await rowJson.WriteAsync(sse, row, ct);   // the REST answers' bytes (issue #93)
                if (row.StartTimeUnixNano < oldestEmitted) oldestEmitted = row.StartTimeUnixNano;
                // Not Complete: the window was NOT read out, the ceiling was hit. Saying `done`
                // for both makes a truncated list indistinguishable from an exhausted one for
                // every consumer that cannot count its own rows against the max it asked for.
                //
                // Nor is it RegionSkipped, even when a region WAS skipped: `max-rows` already
                // carries `complete: false`, so it makes no positive claim to withdraw, and
                // turning the ordinary "I asked for 100 rows and got them" ending into an error
                // frame would be a regression for every well-behaved query. What it must NOT do
                // is stay SILENT about the skip, which is what returning a bare MaxRows did: the
                // same lost segment reached the user as `done {"reason":"max-rows"}` at one row
                // ceiling and as a red truncation banner at another, purely because of which
                // test the loop reached first. The outcome carries both facts and the terminal
                // frame prints both.
                //
                // AND THE SKIP IS TESTED HERE TOO, not only where the cursor moves. `max` can be
                // reached on the FIRST page, before the cursor has moved at all, so `skippedRegion`
                // may still be false while this page's own floor sits ABOVE everything the stream
                // has delivered — which is exactly a band of unsettled window sitting among the
                // rows the client is looking at. Measured on the M1 fixture: at max=1000 the
                // unopened segment was reported, and at max=50 the identical skip came back as a
                // bare `done {"reason":"max-rows"}` because the loop never reached the cursor test.
                if (++emitted >= max)
                    return new StreamOutcome(
                        StreamEnd.MaxRows,
                        skippedRegion || page.ScanFloorNano > oldestEmitted,
                        unreadableRegion);
            }

            // A SHORT PAGE IS NOT AN ENDING, and `page.Rows.Count < pageSize` must never be
            // reinstated as one. The fetch does not return pageSize rows whenever pageSize rows
            // exist — it over-fetches a fixed amount and POST-FILTERS what comes back:
            //   * the filter list has no httpStatus parameter at all, so the endpoint fetches
            //     the newest min(1000, limit*3) traces and filters them here. At a 2% error
            //     rate ?httpStatus=5xx&max=2000 fills ~20 rows of a 500-row page;
            //   * GetTraceListAsync merges summaries UNFILTERED up to its own scan cap and only
            //     then applies status/service/duration, so ?status=Error does the same.
            // Ending there sent `done` — a positive assertion that the list is complete — after
            // 20 of the 2000 error traces the user asked for, which is the exact complaint this
            // feature exists to answer. The honest signal is Capped: the fetch itself says
            // whether it stopped for want of room or for want of data.
            if (!page.Capped) return EndOfWindow(skippedRegion, unreadableRegion);

            // AN EMPTY PAGE IS NOT AN ENDING EITHER — zero is just the limiting case of short,
            // and it arrives for exactly the reasons the essay above lists. `?httpStatus=5xx`
            // over a month whose only 5xx traces are the OLDEST: the provider merges unfiltered,
            // truncates to the newest 1000 and reports Capped, and the post-filter here then
            // matches NOTHING among them. Ending on `page.Rows.Count == 0` sent `done` with zero
            // rows over a window full of matches, and the page rendered "No traces found" for an
            // incident three weeks back.
            //
            // ── THE CURSOR IS THE OLDEST ROW THE PAGE RETURNED ────────────────────────────
            //
            // It is the only candidate that does the two things a cursor must do. It DESCENDS
            // STRICTLY, so the loop progresses; and the next page's ceiling is a row already
            // sent, so nothing can arrive NEWER than something the client has already appended —
            // which matters because the client appends and re-emits, it does not re-sort, so an
            // out-of-order row renders at the top of a list the UI labels newest-first.
            //
            // The SCAN FLOOR is not the cursor, and the version that made it one failed in three
            // independent ways, all of them measured:
            //   * NO FORWARD PROGRESS. The floor is an unvisited segment's ceiling. A wide
            //     segment holding more than the scan budget BELOW that ceiling refills the budget
            //     on every page, breaks on the same nested segment, reports the same floor, and
            //     the cursor lands where it already was — for ever, over a shape as ordinary as
            //     a compacted week-wide segment with an hour-long one inside it;
            //   * ROWS OUT OF ORDER ACROSS PAGES. A floor ABOVE the page's own oldest row makes
            //     the next page's ceiling higher than a row already sent, so that page emits
            //     newer rows behind older ones;
            //   * the floor is clamped to the window ceiling, which is already millisecond
            //     aligned, so an unread segment reaching above `to` collapsed the floor onto the
            //     cursor and stalled the FIRST page — with a message about milliseconds.
            //
            // What the floor is good for is everything below.
            //
            // ALL OF IT IN NANOSECONDS. It used to run on `TryCeilToMillisecond` of both sides,
            // which quietly changed the answers in BOTH directions: a floor 0.1 ms above the
            // cursor rounded to the same millisecond and the skip went unreported, and a floor
            // 0.1 ms below one rounded apart and a skip was reported that had not happened. The
            // rounding belongs on the ASK — `pageTo`, above — and nowhere else.
            long nextNano = oldestReturned;
            bool haveNext = page.Rows.Count > 0 && nextNano < cursorNano;

            if (!haveNext)
            {
                // FLOOR JOB ONE: THE PAGE WITH NO ROW TO PAGE FROM. Either it came back empty, or
                // every row in it was one an earlier page already sent (or sat in the overlap
                // band above the cursor) — the same situation, and the old "the page was entirely
                // duplicates" guard is this branch, not a separate one. The floor is sound HERE
                // and only here: everything above it was examined by this very page, so moving
                // the ceiling down to it skips nothing. INCLUSIVE, because the floor is an
                // exclusive lower bound on what was settled — a row sitting exactly on it was not
                // necessarily returned.
                if (page.ScanFloorNano >= cursorNano)
                    // Two different failures, and they used to share one message about
                    // milliseconds. With rows in hand it really is the timestamp: the page could
                    // not be advanced off the instant it started from. With no rows it is the scan
                    // that could not be advanced — a segment that would not open, or a floor
                    // clamped to the window's own ceiling — and telling that user to narrow their
                    // window is advice about the wrong thing.
                    return new StreamOutcome(
                        page.Rows.Count > 0 ? StreamEnd.TimestampCollision : StreamEnd.NoProgress,
                        skippedRegion, unreadableRegion);
                nextNano = page.ScanFloorNano;
            }
            else if (nextNano < page.ScanFloorNano)
            {
                // FLOOR JOB TWO: HONESTY. The cursor is about to move BELOW the height this page
                // settled down to, so the band between them is read by no page: this one did not
                // reach it, and every later ceiling is lower.
                //
                // THIS IS A REAL AND ACCEPTED LOSS, not a theoretical one. It is what the fixture
                // in TraceStreamPagingFloorTests measures: a hundred matches in a cold segment
                // that a single late-arriving hot span pages the stream straight past. The cure
                // is not a cleverer cursor — the alternatives are the three failures listed above
                // — it is provider work: a scan budget one segment cannot monopolise, plus range
                // pushdown deep enough that a straddling segment costs what it contributes.
                // Deliberately not attempted here. What IS done here is refusing to hide it: the
                // stream can no longer end with `done {"complete":true}` after jumping a gap.
                skippedRegion = true;
            }

            // Walked back to the floor of the window; there is nothing older to ask for. Tested
            // AFTER the stall above, because the two overlap — both hold once the cursor reaches
            // the window's own floor millisecond, which a zero-width window (ParseFromTo
            // validates nothing) reaches on its first page — and a stall reported as `done` is a
            // positive claim of completeness over rows demonstrably still unread.
            if (nextNano <= fromNano) return EndOfWindow(skippedRegion, unreadableRegion);

            cursorNano = nextNano;
        }
    }

    /// <summary>
    /// Streams up to <paramref name="max"/> rows of a TraceQL query, a page of <see cref="TraceQLPager"/> after another.
    ///
    /// <para>Not <see cref="StreamTracePagesAsync"/>, whose care is a cursor made of its rows in a window asked for in
    /// milliseconds: this pager keeps its own cursor, in nanoseconds, and never moves it below what a page settled. So
    /// nothing here is skipped by the paging, and a row is of the whole trace; what can be missing is what the pages say
    /// — a segment that did not open, or an instant of more spans than a scan keeps.</para>
    /// </summary>
    private static async Task<StreamOutcome> StreamTraceQLAsync(HttpContext ctx, SseJsonWriter sse, int max, TraceQLPager pager)
    {
        var ct = ctx.RequestAborted;
        using var deadline = new DeadlineScope(ct, StreamDeadline);   // cuts the reading, never a frame: see StreamTracePagesAsync
        var scanCt = deadline.Token;
        using var rowJson = new TraceStreamRowJson(ctx);              // the REST answers' bytes (issue #93)

        int  emitted    = 0;
        bool skipped    = false;
        bool unreadable = false;   // sticky: the engine drops a vanished segment on the page that meets it
        long startedAt  = System.Diagnostics.Stopwatch.GetTimestamp();

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (System.Diagnostics.Stopwatch.GetElapsedTime(startedAt) >= StreamDeadline)
                return await StoppedShortAsync(StreamEnd.Deadline);

            TraceQueryPage page;
            try
            {
                // Off the handler's thread: the reading blocks, and the keepalives need the handler free.
                page = await AwaitWithKeepaliveAsync(
                    Task.Run(() => pager.NextAsync(QlStreamPageSize, default, scanCt), scanCt), sse, StreamKeepalive, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return await StoppedShortAsync(StreamEnd.Deadline);   // ours, not the client's
            }
            unreadable |= page.Unreadable;
            skipped    |= page.RetryAboveNano is not null;   // a segment that did not open: its traces are on no page

            if (await WriteRowsAsync(page.Rows)) return new StreamOutcome(StreamEnd.MaxRows, skipped, unreadable);

            // Some traces of that instant are on no page, whatever is read below it: the list ends here, and says so.
            if (page.InstantCut) return await StoppedShortAsync(StreamEnd.TimestampCollision);
            if (pager.AtEnd)     return EndOfWindow(skipped, unreadable);
            if (!pager.Moved)    return await StoppedShortAsync(StreamEnd.NoProgress);
        }

        // The rows of a page; true when the list is as long as was asked for.
        async Task<bool> WriteRowsAsync(List<TraceRowDto> rows)
        {
            foreach (var row in rows)
            {
                await rowJson.WriteAsync(sse, row, ct);
                if (++emitted >= max) return true;
            }
            return false;
        }

        // An ending that says the list is not whole: the rows already read that waited for their page go out first.
        async Task<StreamOutcome> StoppedShortAsync(StreamEnd end)
        {
            await WriteRowsAsync(pager.TakeWaiting());
            return new StreamOutcome(end, skipped, unreadable);
        }
    }

    /// <summary>
    /// The three ways a stream can reach the bottom of its window, in the order of what they withdraw. An unreadable
    /// segment is the strongest: it is the only one narrowing the window does not fix, so it must not be reported as if
    /// it were the budget.
    /// </summary>
    private static StreamOutcome EndOfWindow(bool skipped, bool unreadable) => new(
        unreadable ? StreamEnd.RegionUnreadable
      : skipped    ? StreamEnd.RegionSkipped
      :              StreamEnd.Complete,
        skipped, unreadable);

    /// <summary>
    /// The most rows the pages of one list go through by id. It has no deadline as the stream has, and in a store
    /// without a trace-id index each of its fifty pages may go through <see cref="TraceQLPager.MaxReadRows"/>.
    /// </summary>
    private const long MaxListRows = 5_000_000;

    /// <summary>
    /// The newest <paramref name="limit"/> traces a TraceQL query selects — fewer only when the window holds no more, or
    /// the query's scans have asked its filter about <see cref="SpanScan.DefaultBudget"/> spans between them: what one
    /// page of it was bounded by — or its reads by id have gone through <see cref="MaxListRows"/>. Then the rows already
    /// read whole fill the list, though a trace no scan got down to may belong between them: a window full of long
    /// traces must not be answered with nothing.
    /// </summary>
    internal static async Task<List<TraceRowDto>> NewestTracesAsync(
        ITraceProvider provider, SpanPredicate predicate, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken ct,
        int budget = SpanScan.DefaultBudget, long maxRows = MaxListRows)
    {
        var  pager    = new TraceQLPager(provider, predicate, SpanScan.NanosOf(from), SpanScan.NanosOf(to));
        var  rows     = new List<TraceRowDto>();
        long examined = 0;
        while (!pager.AtEnd && pager.Moved && rows.Count < limit && examined < budget && pager.RowsRead < maxRows)
        {
            var page = await pager.NextAsync(limit - rows.Count,
                new SpanScanLimits((int)(budget - examined), default), ct);
            rows.AddRange(page.Rows);
            examined += page.SpansExamined;
        }
        if (rows.Count < limit) rows.AddRange(pager.TakeWaiting());
        if (rows.Count > limit) rows.RemoveRange(limit, rows.Count - limit);
        return rows;
    }

    /// <summary>
    /// How the paging loop ended, plus the two facts that outlive any single page.
    ///
    /// <para>They are carried BESIDE the ending rather than folded into it because they are not
    /// alternatives to it. "I reached your row ceiling" and "I skipped part of the window" are
    /// both true at once, routinely, and the loop used to report whichever test it reached first
    /// — so the SAME lost segment came back as <c>done {"reason":"max-rows"}</c> at one row
    /// ceiling and as a truncation banner at another.</para>
    /// </summary>
    private readonly record struct StreamOutcome(StreamEnd End, bool Skipped, bool Unreadable)
    {
        /// <summary>
        /// Machine-readable cause for the <c>done</c> payload, or null when nothing was lost.
        /// Only meaningful on an ending that is still a <c>done</c>; the error endings say it in
        /// their sentence instead.
        /// </summary>
        public string? TruncatedBy =>
            Unreadable ? "unreadable-segment"
          : Skipped    ? "unread-segment"
          :              null;
    }

    /// <summary>
    /// A linked deadline that CANCELS when it goes out of scope, not merely disposes.
    ///
    /// <para>Plain <c>using var cts = CreateLinkedTokenSource(...)</c> does not do this. Disposing
    /// a linked source stops its <c>CancelAfter</c> timer and unregisters its callback on the outer
    /// token — it leaves its OWN token uncancelled. So when an exception that is not a
    /// cancellation unwinds the paging loop (a write throwing <c>IOException</c> on a socket the
    /// client has already dropped is the realistic one), the scan running on the pool under that
    /// token has nothing left that can ever stop it: it reads segments off disk to completion for
    /// a reader who left minutes ago. It also outlives the request that owns it, which is how an
    /// abandoned scan reaches process-wide state after the code that set it has moved on.</para>
    /// </summary>
    private readonly struct DeadlineScope : IDisposable
    {
        private readonly CancellationTokenSource _cts;

        public DeadlineScope(CancellationToken outer, TimeSpan after)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
            _cts.CancelAfter(after);
        }

        public CancellationToken Token => _cts.Token;

        public void Dispose()
        {
            // Cancel BEFORE dispose — the other order throws. Callbacks run synchronously here and
            // one of them throwing must not replace the exception that is already unwinding.
            try { _cts.Cancel(); } catch { /* nothing left to tell */ }
            _cts.Dispose();
        }
    }

    /// <summary>
    /// Awaits <paramref name="work"/>, writing a keepalive comment frame every
    /// <paramref name="every"/> until it finishes. The interval is a parameter so a test can
    /// prove the keepalives without waiting a production interval for one.
    /// </summary>
    internal static async Task<T> AwaitWithKeepaliveAsync<T>(
        Task<T> work, SseJsonWriter sse, TimeSpan every, CancellationToken ct)
    {
        try
        {
            while (!work.IsCompleted)
            {
                // Cancelled the moment either side wins, so a finished page does not leave a live
                // 15-second timer behind on every iteration of the paging loop.
                using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var       done = await Task.WhenAny(work, Task.Delay(every, tick.Token))
                                           .ConfigureAwait(false);
                tick.Cancel();
                if (ReferenceEquals(done, work)) break;

                ct.ThrowIfCancellationRequested();
                await sse.WriteKeepaliveAsync(ct).ConfigureAwait(false);
            }
            // The single await of `work`, so a fetch that threw surfaces its exception here
            // rather than vanishing into a task nobody looked at.
            return await work.ConfigureAwait(false);
        }
        catch
        {
            // Leaving without having awaited `work` — the request was aborted, or writing the
            // keepalive itself failed on a socket that has gone. The fetch is still running on
            // the pool and its own token will stop it, but its exception would then be a Task
            // fault no code ever observes. Attach the observer before unwinding.
            ObserveQuietly(work);
            throw;
        }
    }

    /// <summary>
    /// Swallows the eventual fault of a task this handler has stopped waiting for. Only ever
    /// applied to a fetch whose caller is already unwinding — never to one whose result is
    /// still wanted.
    /// </summary>
    private static void ObserveQuietly(Task work) =>
        _ = work.ContinueWith(static t => _ = t.Exception,
                              CancellationToken.None,
                              TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                              TaskScheduler.Default);

    /// <summary>
    /// Writes the terminal frame the loop earned. <c>done</c> is a positive claim that the list
    /// is complete, so anything that stopped early says so instead — on a 200, as a
    /// <c>query-error</c> frame, because EventSource cannot read the body of anything else.
    /// </summary>
    private static Task FinishStreamAsync(SseJsonWriter sse, StreamOutcome o, HttpContext ctx) => o.End switch
    {
        // Both are `done`, and a client that only listens for the event name (which is what the
        // Angular client does) keeps treating either as a normal completion. The payload is what
        // separates "the window was read out" from "your row ceiling stopped it" — and, on the
        // second, whether something was lost on the way there. `truncatedBy` is the field that
        // stops the same skipped segment being invisible at one row ceiling and a red banner at
        // another; Complete cannot carry it, because Complete is only reachable with neither flag.
        StreamEnd.Complete => sse.WriteDoneAsync(complete: true,  "exhausted", null,          ctx.RequestAborted),
        StreamEnd.MaxRows  => sse.WriteDoneAsync(complete: false, "max-rows",  o.TruncatedBy,  ctx.RequestAborted),

        // The two skip causes are deliberately different sentences, because the ADVICE is
        // opposite. A segment the walk had no budget left to open comes back when the window is
        // narrower; a segment that will not open does not come back for any window — it comes back
        // by itself if a background retry reads it (a file held at startup), or not at all — and
        // telling that user to narrow their window sends them round a loop that cannot help them.
        StreamEnd.RegionSkipped => SafeErrorAsync(sse,
            "Results are truncated: part of this window sits inside a storage segment the search "
          + "ran out of room to open before it had to move on, so the traces it holds are missing "
          + "from this list. Narrow the time window to bring them back into reach.", ctx, o.TruncatedBy),

        StreamEnd.RegionUnreadable => SafeErrorAsync(sse, UnreadableSegmentSentence, ctx, o.TruncatedBy),

        // EVERY OTHER ENDING ASKS ABOUT THE LOSS FIRST, and that ordering is the fix, not a
        // flourish. These four used to read o.End alone, so they dropped Skipped and Unreadable
        // entirely — while StreamOutcome's own docstring promised the terminal frame prints both.
        //
        // It was not a corner. A CORRUPT segment is deliberately kept in the snapshot so it fails
        // again on every page, which means it supplies its ceiling to every page too — and that
        // value lands exactly ON the page ceiling as soon as the cursor descends to it, so the
        // no-progress test fires BEFORE the end-of-window test can apply its unreadable-over-
        // skipped-over-complete priority. RegionUnreadable was therefore reachable only for a
        // VANISHED segment, which is removed from the snapshot and so contributes its bit without
        // a ceiling. The user of a damaged file got "narrow the time window" — the one piece of
        // advice that state exists to avoid giving.
        // The cause travels with the sentence. Both terminal roads now carry it, so a page can give
        // one fault one treatment instead of deciding from English prose which fault it was —
        // decided, before this, by nothing more principled than how many rows happened to fit above
        // the loss.
        _ => SafeErrorAsync(sse, LossAwareSentence(o), ctx, o.TruncatedBy),
    };

    /// <summary>
    /// The sentence for <c>unreadable-segment</c>, on either ending that can carry one. Every cause it
    /// can have, and no promise that the loss is for good: a file held open at startup comes back by
    /// itself once a background retry reads it, and one a newer build wrote is neither deleted nor
    /// damaged — the sentence used to say "it was deleted or damaged" of both. Copied verbatim to the
    /// client (<c>client/src/app/pages/traces/traces.ts</c>, <c>LOSS_SENTENCE</c>) for the <c>done</c>
    /// frame, which carries only the code, and to that page's spec (<c>traces.header-claims.spec.ts</c>,
    /// <c>UNREADABLE</c>); <c>TraceStreamPagingFloorTests</c> holds all three to the same words.
    /// </summary>
    internal const string UnreadableSegmentSentence =
        "Results are truncated: a storage segment inside this window could not be read, so the "
      + "traces it holds are missing from this list. The file may be held open by another process "
      + "(an antivirus, a backup agent) or sit on a volume that is not reachable — the server then "
      + "retries it in the background, and the traces come back by themselves — or it was deleted, "
      + "damaged, or written by a newer version of the server. Narrowing the time window will not "
      + "bring them back; the server log names the file and the cause.";

    /// <summary>
    /// The sentence for an ending that is not a <c>done</c>. A loss outranks the mechanics: which
    /// of the pager's stopping conditions tripped is interesting, but "a segment could not be read"
    /// is what the reader has to act on, and its advice is the opposite of the mechanical one.
    /// </summary>
    private static string LossAwareSentence(StreamOutcome o)
    {
        if (o.Unreadable) return UnreadableSegmentSentence;

        if (o.Skipped)
            return "Results are truncated: part of this window sits inside a storage segment the search "
                 + "ran out of room to open before it had to move on, so the traces it holds are missing "
                 + "from this list. Narrow the time window to bring them back into reach.";

        return o.End switch
        {
            StreamEnd.NoProgress =>
                "Results are truncated: the search could not be advanced past a part of this window "
              + "it was unable to read — a storage segment that would not open, or a scan that got no "
              + "further than the window's own edge. Narrow the time window (or the filter) to see the rest.",

            StreamEnd.TimestampCollision =>
                "Results are truncated: more spans or traces share the oldest timestamp than one page can carry, "
              + "and the search cannot page past a millisecond it cannot move off. "
              + "Narrow the time window (or the filter) to see the rest.",

            StreamEnd.UnusableTimestamp =>
                "Results are truncated: a trace in this window carries a start time that cannot be turned "
              + "into a search boundary, and the search cannot page past it. "
              + "Narrow the time window (or the filter) to see the rest.",

            _ => $"Results are partial: the search hit its {DescribeDeadline(StreamDeadline)} limit "
               + "before reaching the end of the window. Narrow the time window (or the filter) to see the rest.",
        };
    }

    /// <summary>
    /// The deadline in the largest unit that does not round it to zero. <c>{X:N0}-second</c> alone
    /// rendered every sub-second deadline as "0-second limit" — a sentence that reads as a bug
    /// report about the server rather than as an explanation to the user.
    /// </summary>
    private static string DescribeDeadline(TimeSpan d) =>
        d.TotalSeconds >= 60 ? $"{d.TotalMinutes:0.##}-minute"
      : d.TotalSeconds >= 1  ? $"{d.TotalSeconds:0.##}-second"
      :                        $"{d.TotalMilliseconds:0.##}-millisecond";

    /// <summary>
    /// A nanosecond cursor rounded UP to the enclosing millisecond — the window the next page is
    /// ASKED for. False when the value cannot be turned into one at all.
    ///
    /// <para>The providers take millisecond-resolution timestamps while rows carry nanoseconds.
    /// Rounding DOWN would put the ask at or below the boundary row's own millisecond, and since
    /// the bound is inclusive, a trace at ...122.5 ms sitting between a floor-rounded ask and the
    /// oldest loaded row would be excluded by that page and by every later one — a hole no dedupe
    /// can close. Rounding up instead makes the boundary millisecond OVERLAP, which is the whole
    /// reason the caller's dedupe set exists. Identical to the rule the client already used.</para>
    ///
    /// <para>THE OVERLAP IS NOT THE CURSOR, and conflating the two is what put rows out of order.
    /// The caller keeps its cursor in exact nanoseconds and uses this only to widen the ask;
    /// what comes back inside the sliver above the cursor is either a duplicate or a row from a
    /// band the stream has already reported it jumped, and neither may be emitted. See
    /// <see cref="StreamTracePagesAsync"/>.</para>
    ///
    /// <para>The guards are for data the ingest path never validated. A start within a
    /// millisecond of <see cref="long.MaxValue"/> — a corrupt field, or a nanosecond column fed
    /// seconds-since-epoch multiplied by a billion one time too many — makes <c>+ 999_999</c>
    /// wrap NEGATIVE, and the ceiling then lands three centuries before the window instead of
    /// inside it. The caller's floor test sees a cursor below <c>from</c>, calls the window read
    /// out, and sends <c>done</c> over a list it truncated. Refusing the value instead ends the
    /// stream saying it was truncated, which is what happened.</para>
    ///
    /// <para>The range test after it is belt and braces: every value a wrapped nanosecond can
    /// divide down to today lands inside <see cref="DateTimeOffset"/>'s range, so it is the
    /// overflow test above that bites — but the two are one line apart and the day the scale
    /// changes, an <c>ArgumentOutOfRangeException</c> out of
    /// <see cref="DateTimeOffset.FromUnixTimeMilliseconds"/> would reach the handler's outer catch
    /// and be reported as the misleading "failed while streaming results".</para>
    /// </summary>
    internal static bool TryCeilToMillisecond(long startTimeUnixNano, out DateTimeOffset ceiling)
    {
        ceiling = default;
        if (startTimeUnixNano > long.MaxValue - 999_999L) return false;

        long ms = (startTimeUnixNano + 999_999L) / 1_000_000L;
        if (ms < DateTimeOffset.MinValue.ToUnixTimeMilliseconds() ||
            ms > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) return false;

        ceiling = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return true;
    }

    /// <summary>
    /// Best-effort terminal error frame. The stream is already committed and half-written, so a
    /// failure to report the failure must not throw out of the handler — and it is bounded by
    /// its own short deadline rather than by the request token alone, because a client that has
    /// stopped reading would otherwise pin this handler open for as long as it lives.
    /// </summary>
    private static async Task SafeErrorAsync(
        SseJsonWriter sse, string message, HttpContext ctx, string? truncatedBy = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try { await sse.WriteErrorAsync(message, cts.Token, truncatedBy); }
        catch { /* the client is gone, or will not read — nothing left to tell */ }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>The cheap list filters, read off the query string once.</summary>
    private readonly record struct TraceFilter(
        string?         Service,
        string?         SpanName,
        SpanStatusCode? Status,
        long?           MinDurationNanos,
        long?           MaxDurationNanos,
        HttpStatuses?   HttpStatus);

    /// <summary>The HTTP statuses a list is asked for, both ends included: one, or a class of them.</summary>
    private readonly record struct HttpStatuses(int From, int To)
    {
        /// <summary>A trace whose root carries no HTTP status (0) is in no range.</summary>
        internal bool Holds(int code) => code >= From && code <= To;
    }

    /// <summary>
    /// The list filters of <c>GET /api/traces</c> and its stream, read off the query string — or
    /// the sentence that refuses them (D7). A status or a duration bound the server could not
    /// apply as written used to be dropped without a word, so the search ran wider than the one
    /// asked: "at most 0.5 ms" listed every trace, and so did <c>status=Eror</c>. A bound is now
    /// applied exactly, 0 included (<see cref="DurationBound"/>), a status is one of the three names,
    /// and an HTTP status a class or a code (#211: a typo in it matched no trace, and the list came
    /// back empty); anything else is refused, naming the parameter. An empty parameter is an absent one.
    /// </summary>
    private static bool TryReadTraceFilter(
        HttpContext ctx, out TraceFilter filter, [NotNullWhen(false)] out string? refusal)
    {
        filter = default;
        var query = ctx.Request.Query;

        SpanStatusCode? status = null;
        string statusText = query["status"].ToString().Trim();
        if (statusText.Length > 0)
        {
            // The names alone: Enum.TryParse also took "2", "Ok, Error" and "7" — the last two a
            // status no span has, so the list came back empty — and dropped a typo.
            if      (statusText.Equals("Unset", StringComparison.OrdinalIgnoreCase)) status = SpanStatusCode.Unset;
            else if (statusText.Equals("Ok",    StringComparison.OrdinalIgnoreCase)) status = SpanStatusCode.Ok;
            else if (statusText.Equals("Error", StringComparison.OrdinalIgnoreCase)) status = SpanStatusCode.Error;
            else
            {
                refusal = $"status \"{statusText}\" is none of Unset, Ok and Error";
                return false;
            }
        }

        if (!TryReadHttpStatus(query["httpStatus"].ToString().Trim(), out HttpStatuses? httpStatus, out refusal))
            return false;

        if (!TryReadDurationBound(query, "minDurationMs", out string? minText, out long minAtLeast, out long minAtMost, out refusal)
         || !TryReadDurationBound(query, "maxDurationMs", out string? maxText, out long maxAtLeast, out long maxAtMost, out refusal))
            return false;

        // A span lasts a whole number of nanoseconds: none lasts at least the minimum's next one
        // up and at most the maximum's one below when the first is the greater.
        if (minText is not null && maxText is not null && minAtLeast > maxAtMost)
        {
            // Either rounding of the minimum above the same of the maximum: the minimum is the
            // greater number. Neither: both lie inside one nanosecond, (k, k + 1) — whichever is
            // the greater, there is nothing to say about their order that the clause does not.
            string why = minAtMost > maxAtMost || minAtLeast > maxAtLeast
                ? "minDurationMs is above maxDurationMs"
                : "minDurationMs and maxDurationMs both fall inside one nanosecond, and a span lasts a whole number of nanoseconds";
            refusal = $"No span lasts at least {minText} ms and at most {maxText} ms: {why}";
            return false;
        }

        filter = new TraceFilter(
            Service          : NullIfEmpty(query["service"]),
            SpanName         : NullIfEmpty(query["name"]),
            Status           : status,
            MinDurationNanos : minText is null ? null : minAtLeast,
            MaxDurationNanos : maxText is null ? null : maxAtMost,
            HttpStatus       : httpStatus);
        refusal = null;
        return true;
    }

    /// <summary>
    /// <c>httpStatus</c>, trimmed: a class <c>1xx</c> to <c>5xx</c>, in any case, or a code of three
    /// digits, 100 to 599 — absent when empty, refused otherwise.
    /// </summary>
    private static bool TryReadHttpStatus(
        string text, out HttpStatuses? range, [NotNullWhen(false)] out string? refusal)
    {
        range = null;
        refusal = null;
        if (text.Length == 0) return true;

        if (text is [>= '1' and <= '5', _, _])
        {
            int hundreds = (text[0] - '0') * 100;
            if (text[1] is 'x' or 'X' && text[2] is 'x' or 'X')
            {
                range = new HttpStatuses(hundreds, hundreds + 99);
                return true;
            }
            if (char.IsAsciiDigit(text[1]) && char.IsAsciiDigit(text[2]))
            {
                int code = hundreds + (text[1] - '0') * 10 + (text[2] - '0');
                range = new HttpStatuses(code, code);
                return true;
            }
        }
        refusal = $"httpStatus \"{text}\" is neither a class of HTTP statuses, 1xx to 5xx, nor a status from 100 to 599";
        return false;
    }

    /// <summary>
    /// One duration bound off the query string: absent (<paramref name="text"/> <c>null</c>), read
    /// — rounded both ways, see <see cref="DurationBound.Read"/> — or refused.
    /// </summary>
    private static bool TryReadDurationBound(
        IQueryCollection query, string parameter,
        out string? text, out long atLeastNanos, out long atMostNanos,
        [NotNullWhen(false)] out string? refusal)
    {
        refusal = null;
        atLeastNanos = atMostNanos = 0;
        text = query[parameter].ToString();
        if (string.IsNullOrWhiteSpace(text)) { text = null; return true; }
        text = text.Trim();

        switch (DurationBound.Read(text, out atLeastNanos, out atMostNanos))
        {
            case DurationBound.Reading.Read:
                return true;
            case DurationBound.Reading.Negative:
                refusal = $"{parameter} \"{text}\" is negative, and a span's duration cannot be";
                return false;
            case DurationBound.Reading.TooLarge:
                refusal = $"{parameter} \"{text}\" is above {DurationBound.MaxMilliseconds} ms, the longest a span's duration can be";
                return false;
            default:
                refusal = $"{parameter} \"{text}\" is not a number of milliseconds: write it as 250, 0.5 or 1e-3";
                return false;
        }
    }

    /// <summary>
    /// One page of the trace list: newest-first, at most <paramref name="limit"/> rows. Shared
    /// by GET /api/traces and its SSE twin so the two cannot drift into returning different
    /// rows for the same filters.
    ///
    /// <para>The page reports itself CAPPED when the provider's scan was cut short OR when this
    /// method's own httpStatus post-filter stopped at the limit with summaries still unread.
    /// Over-reporting is safe — it costs one more fetch — while under-reporting silently ends
    /// a stream in the middle of the window.</para>
    /// </summary>
    private static async Task<TracePage> FetchTracePageAsync(
        ITraceSummaryProvider provider,
        TraceFilter           filter,
        DateTimeOffset        from,
        DateTimeOffset        to,
        int                   limit,
        CancellationToken     ct)
    {
        // Over-fetch when a post-filter (httpStatus) is active so the page still fills.
        int fetch = filter.HttpStatus is null ? limit : Math.Min(1000, limit * 3);

        var page = await provider.GetTraceListAsync(
            from, to, filter.Service, filter.SpanName, filter.Status,
            filter.MinDurationNanos, filter.MaxDurationNanos, fetch, ct);

        var summaries = page.Rows;

        // The post-filter's OWN stopping point, tracked separately from the provider's. The two
        // are different facts and the raise below depends on which one happened.
        bool postFilterStoppedEarly = false;

        var traces = new List<TraceRowDto>(Math.Min(summaries.Count, limit));
        foreach (var s in summaries)
        {
            int? httpSc = s.HttpStatusCode != 0 ? s.HttpStatusCode : null;
            if (filter.HttpStatus is { } asked && !asked.Holds(s.HttpStatusCode)) continue;

            traces.Add(new TraceRowDto
            {
                TraceId           = s.TraceId.ToString(),
                SpanId            = s.RootSpanId.ToString(),
                Name              = s.Name,
                ServiceName       = s.ServiceName,
                Services          = s.Services,
                Status            = (s.HasError ? SpanStatusCode.Error : s.RootStatus).ToString(),
                HttpMethod        = s.HttpMethod,
                HttpPath          = s.HttpPath,
                HttpStatusCode    = httpSc,
                StartTimeUnixNano = s.RootStartNano,
                DurationNanos     = s.DurationNanos,
                SpanCount         = (int)s.SpanCount,
                HasRoot           = s.HasRoot,
            });
            // Stopped with summaries still unexamined — whatever is in them is behind this page.
            if (traces.Count >= limit) { postFilterStoppedEarly = true; break; }
        }

        // The provider's floor, RAISED to the last row this method emitted — but ONLY when this
        // method's own post-filter is what stopped early. That is the condition the raise has
        // always been justified by, and it was not the condition it fired on: `capped` was
        // seeded from the provider's own answer, so the raise ALSO fired when the PROVIDER hit
        // its cap while the post-filter here ran clean to the end of the summaries. It then
        // discarded the provider's deeper, honest floor in favour of a shallower one derived
        // from rows, and threw away real matches doing it: 3 000 traces one per millisecond with
        // an httpStatus match on the first and the 2 501st, asked for at ?max=100, had the floor
        // pushed from trace 2 000 up to trace 2 500 — page two then found only the match it had
        // already sent, and the one at the bottom of the window was never delivered at all.
        //
        // When the post-filter DID break early, the raise is right and necessary: summaries below
        // the break were never shown to the httpStatus filter, so this page decided nothing about
        // them. Floors compose by maximum.
        long scanFloor = page.ScanFloorNano;
        if (postFilterStoppedEarly && traces.Count > 0)
            scanFloor = Math.Max(scanFloor, traces[^1].StartTimeUnixNano);

        return new TracePage(traces, scanFloor, page.Unreadable);
    }

    /// <summary><see cref="HistogramBuckets.Bounds"/> in milliseconds, computed once: the bounds every histogram answer carries.</summary>
    private static readonly double[] HistogramBoundsMs = BoundsToMs();

    private static double[] BoundsToMs()
    {
        var bounds = HistogramBuckets.Bounds;
        var ms     = new double[bounds.Length];
        for (int i = 0; i < bounds.Length; i++) ms[i] = bounds[i] / 1_000_000.0;
        return ms;
    }

    private static (DateTimeOffset from, DateTimeOffset to) ParseFromTo(HttpContext ctx, double defaultHours = 1)
    {
        var to   = DateTimeOffset.UtcNow;
        var from = to.AddHours(-defaultHours);
        if (ctx.Request.Query.TryGetValue("from", out var fv) && DateTimeOffset.TryParse(fv, out var fp)) from = fp;
        if (ctx.Request.Query.TryGetValue("to",   out var tv) && DateTimeOffset.TryParse(tv, out var tp)) to   = tp;
        return (from, to);
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static int ParseInt(string? s, int def, int min, int max) =>
        int.TryParse(s, out var v) ? Math.Clamp(v, min, max) : def;

    /// <summary><c>true</c> or <c>1</c>, in any case, is true; anything else — an absent parameter included — is false.</summary>
    private static bool ParseBool(string? s) =>
        string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1";

    // ── Misc helpers ──────────────────────────────────────────────────────────

    /// <summary>Sets <see cref="TraceIncompleteHeader"/>; null — the read was whole — sets nothing.</summary>
    private static void SayIncomplete(HttpContext ctx, string? gaps)
    {
        if (gaps is not null) ctx.Response.Headers[TraceIncompleteHeader] = gaps;
    }

    private static async Task<List<SpanRecord>> CollectSpansRawAsync(
        ITraceProvider provider, TraceId tid, TraceReadReport report, CancellationToken ct)
    {
        var list = new List<SpanRecord>();
        // No span limit: a page that cut a trace would have to show that it did, and none does yet.
        await foreach (var s in provider.GetTraceAsync(tid, report, int.MaxValue, ct))
            list.Add(s);
        return list;
    }

    private static object[] BuildBucketList(uint[] buckets)
    {
        var bounds = Ameto.Tracing.Storage.HistogramBuckets.Bounds;
        var result = new object[buckets.Length];
        for (int i = 0; i < buckets.Length; i++)
        {
            double upperMs = i < bounds.Length ? bounds[i] / 1_000_000.0 : double.MaxValue;
            result[i] = new { upperMs, count = buckets[i] };
        }
        return result;
    }

    private static DateTimeOffset? ParseDate(string? s) =>
        DateTimeOffset.TryParse(s, out var v) ? v : null;

}

/// <summary>
/// The generated contract for the row type the trace stream emits. Source-generated rather than
/// reflected: this runs once per ROW, and a stream is the one place in the codebase where the
/// per-item serialisation cost is paid thousands of times for a single request.
/// </summary>
/// <remarks>
/// camelCase, and deliberately WITHOUT <c>WhenWritingNull</c>: the client reads
/// <c>httpStatusCode: null</c> on every row that carries no HTTP status and distinguishes it from
/// a row that was never asked. Dropping the property — which is exactly what EndpointMapper's own
/// options do, so they must not be borrowed here — would turn "no status" into "field missing" on
/// the wire. JsonSourceGenerationOptions leaves DefaultIgnoreCondition at Never, so the property
/// stays; TraceStreamEndpointTests pins it.
///
/// <para>NOT THE ENCODER. The options here only pre-escape the (ASCII) property names; every string
/// VALUE is escaped by the writer the contract is serialised into, and <see cref="TraceStreamRowJson"/>
/// hands it one over the host's options — so the rows go out in the REST answers' bytes (issue #93).
/// A <c>Web</c> instance of this context with the relaxed encoder, the way <c>MetricJson.Web</c>
/// serves the metrics answers, changes nothing on this route: measured.</para>
/// </remarks>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(TraceRowDto))]
[JsonSerializable(typeof(TraceStatsDto))]   // the Traces page polls /api/traces/stats every 30 s: no reflection on its answer
internal partial class TraceStreamJson : JsonSerializerContext;

/// <summary>One row per trace (root span) for the trace list view.</summary>
public sealed class TraceRowDto
{
    public string   TraceId           { get; init; } = string.Empty;
    public string   SpanId            { get; init; } = string.Empty;
    public string   Name              { get; init; } = string.Empty;
    public string   ServiceName       { get; init; } = string.Empty;
    /// <summary>All unique service names across all spans in this trace.</summary>
    public string[] Services          { get; init; } = [];
    public string   Status            { get; init; } = string.Empty;
    public string   HttpMethod        { get; init; } = string.Empty;
    public string   HttpPath          { get; init; } = string.Empty;
    public int?     HttpStatusCode    { get; init; }
    public long     StartTimeUnixNano { get; init; }
    public long     DurationNanos     { get; init; }
    public int      SpanCount         { get; init; }

    /// <summary>
    /// Whether the row is the trace's ROOT span's: its name, start, duration and HTTP fields.
    /// <list type="bullet">
    /// <item><c>false</c> — on the trace list alone: the list read no root of the trace, so its duration is
    /// not known and <see cref="DurationNanos"/> is 0 for want of one.</item>
    /// <item><c>null</c> — a TraceQL row of a trace whose root is not among the spans that matched: the row
    /// is of the earliest of those, its duration that span's own, and whether the trace has a root was
    /// not asked.</item>
    /// </list>
    /// </summary>
    public bool?    HasRoot           { get; init; }

    /// <summary>
    /// On a TraceQL row of the list (Д5): why the row may lack spans of its trace — <c>unreadable</c>, a file that
    /// holds or held them is damaged or gone; <c>retry</c>, one could not be read right now; <c>limit</c>, the trace
    /// has more than a row reads (<see cref="TraceReadReport.CodeOf"/>). Absent on a row of the whole trace: every
    /// span of it the query selects.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string?  Partial           { get; init; }

    /// <summary>
    /// The row's place in a TraceQL list: the start of the earliest of its matching spans. Not the row's start,
    /// which is that of the span it shows — a root its clock puts after its own child. Not on the wire.
    /// </summary>
    internal long   PlaceNano         { get; init; }
}

/// <summary>
/// JSON DTO for a single span — the shape the Angular client reads from the trace detail and the
/// compare view. NO ENDPOINT SERIALISES IT ANY MORE: both are written by <see cref="TraceDetailJson"/>
/// straight from the records. It stays as the definition of that shape and as the REFERENCE the
/// writer is held to byte for byte (<c>TraceDetailTranscodeParityTests</c> serialises
/// <see cref="From"/>'s output next to <see cref="TraceDetailJson.WriteSpan"/>'s).
/// </summary>
public sealed class SpanDto
{
    public string                    TraceId           { get; init; } = string.Empty;
    public string                    SpanId            { get; init; } = string.Empty;
    public string                    ParentSpanId      { get; init; } = string.Empty;
    public long                      StartTimeUnixNano { get; init; }
    public long                      DurationNanos     { get; init; }
    public string                    Name              { get; init; } = string.Empty;
    public string                    ServiceName       { get; init; } = string.Empty;
    public string                    Kind              { get; init; } = string.Empty;
    public string                    Status            { get; init; } = string.Empty;
    public int                       HttpStatusCode    { get; init; }
    public Dictionary<string,string> Attributes        { get; init; } = [];

    public static SpanDto From(SpanRecord s) => new()
    {
        TraceId           = s.TraceId.ToString(),
        SpanId            = s.SpanId.ToString(),
        ParentSpanId      = s.ParentSpanId.ToString(),
        StartTimeUnixNano = s.StartTimeUnixNano,
        DurationNanos     = s.DurationNanos,
        Name              = s.Name,
        ServiceName       = s.ServiceName,
        Kind              = s.Kind.ToString(),
        Status            = s.Status.ToString(),
        HttpStatusCode    = s.HttpStatusCode,
        Attributes        = s.Attributes?.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? string.Empty) ?? [],
    };
}

/// <summary>
/// THE TRACE DETAIL'S WIRE FORMAT, WRITTEN BY HAND — byte for byte what serialising a
/// <c>List&lt;SpanDto&gt;</c> through the host's JSON options produced, without the DTO, its
/// dictionary, or a string per attribute value. <c>TraceDetailShapeTests</c> pins the bytes over
/// every attribute shape, both tiers and two cultures; <c>TraceDetailTranscodeParityTests</c> holds
/// <see cref="WriteSpan"/> to <see cref="SpanDto.From"/> over seeded random blobs.
/// </summary>
internal static class TraceDetailJson
{
    /// <summary>
    /// How much of the response may sit in the pipe before it is flushed — what
    /// <c>JsonSerializer.SerializeAsync</c> buffered, near enough (16 KB × 0.9), so the socket sees
    /// the same rhythm of writes it always did.
    /// </summary>
    internal const int FlushThresholdBytes = 16 * 1024;

    /// <summary>What <c>WriteAsJsonAsync</c> sets, and so what the client has always been sent.</summary>
    internal const string ContentType = "application/json; charset=utf-8";

    private static readonly JsonEncodedText PTraceId           = JsonEncodedText.Encode("traceId");
    private static readonly JsonEncodedText PSpanId            = JsonEncodedText.Encode("spanId");
    private static readonly JsonEncodedText PParentSpanId      = JsonEncodedText.Encode("parentSpanId");
    private static readonly JsonEncodedText PStartTimeUnixNano = JsonEncodedText.Encode("startTimeUnixNano");
    private static readonly JsonEncodedText PDurationNanos     = JsonEncodedText.Encode("durationNanos");
    private static readonly JsonEncodedText PName              = JsonEncodedText.Encode("name");
    private static readonly JsonEncodedText PServiceName       = JsonEncodedText.Encode("serviceName");
    private static readonly JsonEncodedText PKind              = JsonEncodedText.Encode("kind");
    private static readonly JsonEncodedText PStatus            = JsonEncodedText.Encode("status");
    private static readonly JsonEncodedText PHttpStatusCode    = JsonEncodedText.Encode("httpStatusCode");
    private static readonly JsonEncodedText PAttributes        = JsonEncodedText.Encode("attributes");

    /// <summary>
    /// The enum names, as <c>ToString()</c> spells them, for every DEFINED value — derived from the
    /// enums rather than typed out, so a renamed member cannot put a different word on the wire
    /// than the DTO did. An undefined value (a producer can send kind 9) is rare and takes
    /// <c>ToString()</c> itself, which prints its number. The flame graph writes these same tables
    /// (<see cref="TraceFlamegraphJson"/>) — its own string copies are gone (issue #91), so the two
    /// views cannot spell one span two ways.
    /// </summary>
    internal static readonly JsonEncodedText[] KindNames   = EnumNames<SpanKind>();
    internal static readonly JsonEncodedText[] StatusNames = EnumNames<SpanStatusCode>();

    private static JsonEncodedText[] EnumNames<T>() where T : struct, Enum
    {
        var values = Enum.GetValues<T>();
        int max = 0;
        foreach (var v in values) max = Math.Max(max, Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture));
        var names = new JsonEncodedText[max + 1];
        for (int i = 0; i <= max; i++)
            names[i] = JsonEncodedText.Encode(((T)Enum.ToObject(typeof(T), i)).ToString());
        return names;
    }

    /// <summary>The fallback for a host with no <c>JsonOptions</c> registered — what
    /// <c>WriteAsJsonAsync</c> falls back to as well: a fresh <c>JsonOptions</c>' serializer
    /// options, whose encoder is ASP.NET Core's relaxed one.</summary>
    private static readonly JsonSerializerOptions FallbackOptions =
        new Microsoft.AspNetCore.Http.Json.JsonOptions().SerializerOptions;

    /// <summary>
    /// THE HOST'S ENCODER AND LAYOUT, taken from the options <c>WriteAsJsonAsync</c> resolves — not
    /// System.Text.Json's defaults, and not a source-generated context's. ASP.NET Core's HTTP JSON
    /// options carry <c>JavaScriptEncoder.UnsafeRelaxedJsonEscaping</c>, under which <c>&lt;</c>,
    /// <c>&amp;</c>, <c>'</c> and non-ASCII text go out as UTF-8 rather than as <c>\uXXXX</c>; the
    /// default encoder would change the bytes of every span with a non-ASCII name or value. The
    /// property names and their order are this type's own and fixed: they ARE the contract.
    /// </summary>
    internal static JsonWriterOptions WriterOptions(HttpContext ctx) => WriterOptions(HostOptions(ctx));

    /// <summary>The serializer options <c>WriteAsJsonAsync</c> would have used for this request.</summary>
    internal static JsonSerializerOptions HostOptions(HttpContext ctx) =>
        ctx.RequestServices?.GetService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
            ?.Value?.SerializerOptions
     ?? FallbackOptions;

    /// <summary>The writer settings of <paramref name="o"/> that change bytes: encoder and layout.</summary>
    internal static JsonWriterOptions WriterOptions(JsonSerializerOptions o) => new()
    {
        Encoder         = o.Encoder,
        Indented        = o.WriteIndented,
        IndentCharacter = o.IndentCharacter,
        IndentSize      = o.IndentSize,
        NewLine         = o.NewLine,
    };

    private static readonly JsonEncodedText PTraceA = JsonEncodedText.Encode("traceA");
    private static readonly JsonEncodedText PTraceB = JsonEncodedText.Encode("traceB");

    /// <summary>
    /// The compare view's body: what serialising <c>new { traceA, traceB }</c> — two
    /// <c>List&lt;SpanDto&gt;</c> — through the host's options produced.
    /// </summary>
    internal static async Task WriteCompareAsync(HttpContext ctx, List<SpanRecord> a, List<SpanRecord> b)
    {
        ctx.Response.ContentType = ContentType;
        var body = ctx.Response.BodyWriter;
        using var json = new Utf8JsonWriter(body, WriterOptions(ctx));

        json.WriteStartObject();
        json.WritePropertyName(PTraceA);
        long flushed = await WriteArrayAsync(json, body, a, 0);
        if (flushed < 0) return;
        json.WritePropertyName(PTraceB);
        flushed = await WriteArrayAsync(json, body, b, flushed);
        if (flushed < 0) return;
        json.WriteEndObject();
        json.Flush();
        await body.FlushAsync();
    }

    /// <summary>
    /// One array of spans, flushed every <see cref="FlushThresholdBytes"/>. Returns the new flushed
    /// mark, or -1 when the client has gone (the pipe completed) and nothing more should be written.
    /// </summary>
    private static async ValueTask<long> WriteArrayAsync(
        Utf8JsonWriter json, System.IO.Pipelines.PipeWriter body, List<SpanRecord> spans, long flushed)
    {
        json.WriteStartArray();
        foreach (var s in spans)
        {
            WriteSpan(json, s);
            if (json.BytesCommitted + json.BytesPending - flushed < FlushThresholdBytes) continue;
            json.Flush();
            flushed = json.BytesCommitted;
            if ((await body.FlushAsync()).IsCompleted) return -1;
        }
        json.WriteEndArray();
        return flushed;
    }

    /// <summary>Sets the content type, opens a writer on the response body and writes <c>[</c>.</summary>
    internal static Utf8JsonWriter BeginArray(HttpContext ctx)
    {
        ctx.Response.ContentType = ContentType;
        var json = new Utf8JsonWriter(ctx.Response.BodyWriter, WriterOptions(ctx));
        json.WriteStartArray();
        return json;
    }

    /// <summary>One span, exactly as <c>SpanDto.From(s)</c> serialised.</summary>
    internal static void WriteSpan(Utf8JsonWriter w, SpanRecord s)
    {
        Span<byte> hex = stackalloc byte[32];

        w.WriteStartObject();
        FormatHex(s.TraceId, hex);
        w.WriteString(PTraceId, hex);
        FormatHex(s.SpanId.RawValue, hex[..16]);
        w.WriteString(PSpanId, hex[..16]);
        FormatHex(s.ParentSpanId.RawValue, hex[..16]);
        w.WriteString(PParentSpanId, hex[..16]);
        w.WriteNumber(PStartTimeUnixNano, s.StartTimeUnixNano);
        w.WriteNumber(PDurationNanos,     s.DurationNanos);
        w.WriteString(PName,              s.Name);
        w.WriteString(PServiceName,       s.ServiceName);
        WriteEnum(w, PKind,   (byte)s.Kind,   KindNames,   s.Kind);
        WriteEnum(w, PStatus, (byte)s.Status, StatusNames, s.Status);
        w.WriteNumber(PHttpStatusCode, (int)s.HttpStatusCode);
        w.WritePropertyName(PAttributes);
        WriteAttributes(w, s);
        w.WriteEndObject();
    }

    internal static void WriteEnum<T>(Utf8JsonWriter w, JsonEncodedText property, byte value,
                                     JsonEncodedText[] names, T boxedOnlyWhenUndefined) where T : struct, Enum
    {
        if (value < names.Length) w.WriteString(property, names[value]);
        else                      w.WriteString(property, boxedOnlyWhenUndefined.ToString());
    }

    private static ReadOnlySpan<byte> HexDigits => "0123456789abcdef"u8;

    /// <summary><c>SpanId.ToString()</c> — <c>{value:x16}</c> — as UTF-8, into the caller's stack.</summary>
    internal static void FormatHex(ulong value, Span<byte> dest16)
    {
        for (int i = 15; i >= 0; i--)
        {
            dest16[i] = HexDigits[(int)(value & 0xF)];
            value >>= 4;
        }
    }

    /// <summary><c>TraceId.ToString()</c> — high half then low half, each <c>x16</c>.</summary>
    internal static void FormatHex(TraceId id, Span<byte> dest32)
    {
        Span<byte> raw = stackalloc byte[16];
        id.WriteTo(raw);
        FormatHex(System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(raw),      dest32[..16]);
        FormatHex(System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(raw[8..]), dest32[16..]);
    }

    // ── The attribute map ─────────────────────────────────────────────────────

    /// <summary>
    /// The attribute map as the DTO's <c>Dictionary&lt;string,string&gt;</c> serialised: the map
    /// <see cref="SpanAttributeBlob.Decode"/> builds, each value as <c>ToString()</c> of the box it
    /// decodes to, <c>""</c> for null, and <c>{}</c> when there is no map or it will not decode.
    ///
    /// <para>READ FROM THE BYTES, NEVER FROM <see cref="SpanRecord.Attributes"/> for a record that
    /// has them: that property memoises its decode on the record, and a hot-tier record belongs to
    /// the tier. A record with no bytes is one built from a dictionary (test fixtures) or one with
    /// no attributes, and takes the dictionary it has.</para>
    /// </summary>
    internal static void WriteAttributes(Utf8JsonWriter w, SpanRecord s)
    {
        var blob = s.AttributesBytes;
        if (blob.IsEmpty)                   { WriteDecoded(w, s.Attributes); return; }
        if (TryWriteBlob(w, blob))          return;
        WriteDecoded(w, SpanAttributeBlob.Decode(blob));   // not memoised: Decode, not .Attributes
    }

    /// <summary>
    /// THE REFERENCE PATH, and the one every shape the fast path declines takes: the dictionary,
    /// in its own order, each value through <c>ToString()</c>. Exact by construction — it is the
    /// old code minus the copy <c>ToDictionary</c> made of a map it then only enumerated.
    /// </summary>
    private static void WriteDecoded(Utf8JsonWriter w, IReadOnlyDictionary<string, object?>? attrs)
    {
        w.WriteStartObject();
        if (attrs is not null)
            foreach (var kv in attrs)
                w.WriteString(kv.Key, kv.Value?.ToString() ?? string.Empty);
        w.WriteEndObject();
    }

    /// <summary>One pair of the map, located in the blob. Unmanaged, so it can live on the stack.</summary>
    private struct AttrPair
    {
        public int          KeyStart, KeyLength;       // a nil key is the empty key: length 0
        public int          ValueStart, ValueLength;   // Kind == Utf8String
        public SpanAttrKind Kind;
        public bool         Boolean;
        public long         Integer;
        public double       Float;
        public int          Last;                      // on a key's FIRST copy: the index of its last
        public bool         Repeat;                    // a later copy of a key already seen
    }

    /// <summary>Pairs located on the stack; a larger map rents.</summary>
    private const int StackPairs = 32;

    /// <summary>
    /// Past this many pairs the fast path declines and the reference path's dictionary takes the
    /// map. Not a cost limit any more — duplicate detection is a hash probe per key (see
    /// <see cref="FindCopies"/>) — but a bound on what is rented for one span.
    /// </summary>
    private const int MaxFastPairs = 256;

    /// <summary>Probe slots on the stack; a larger map rents. Twice <see cref="StackPairs"/>.</summary>
    private const int StackSlots = 64;

    /// <summary>
    /// The map straight from its bytes. FALSE — with nothing written — when this path cannot
    /// PROVE it would write what the reference path writes, and the caller then takes that path:
    /// <list type="bullet">
    ///   <item>a key that is not valid UTF-8: two DIFFERENT byte strings can decode to the SAME key
    ///   (every ill-formed sequence becomes U+FFFD), which the dictionary folds into one entry and a
    ///   byte comparison would not;</item>
    ///   <item>more than <see cref="MaxFastPairs"/> pairs.</item>
    /// </list>
    ///
    /// <para>A MAP THAT WILL NOT DECODE IS ANSWERED HERE, as <c>{}</c>, and not declined. The walk
    /// makes the SAME reader calls <see cref="SpanAttributeBlob.Decode"/> makes, in its order —
    /// nil-or-string keys, <c>ReadInt64</c> for every integer (which throws past
    /// <c>long.MaxValue</c>), <c>Skip</c> for everything it boxes as null — so it throws exactly
    /// where Decode throws, and Decode's answer to a throw is null, which the reference path writes
    /// as <c>{}</c>. Declining bought nothing but a SECOND exception per span per request — the
    /// walk's, then Decode's — where the DTO path paid one (and memoised it on a hot record); an
    /// exception is most of what such a span costs (<c>TraceDetailJsonFaultTests</c> counts them).
    /// The fuzz (<c>TraceDetailTranscodeParityTests</c>, ~17% of its spans undecodable) holds the two
    /// answers equal.</para>
    ///
    /// <para>What it then writes: each key once, at the position of its FIRST copy, with the value of
    /// its LAST — which is where a dictionary indexer leaves them — and each value as the text
    /// <c>ToString()</c> gives its box: a string as decoded (an ill-formed one through the decoder,
    /// so its U+FFFD land where they did), an integer and a double through
    /// <see cref="IUtf8SpanFormattable"/> with the CURRENT culture — the same call
    /// <c>long.ToString()</c> and <c>double.ToString()</c> make — a bool as <c>True</c> /
    /// <c>False</c>, and nil, arrays, maps, binary and extensions as <c>""</c>. Trailing bytes after
    /// the map are ignored, as Decode ignores them.</para>
    /// </summary>
    internal static bool TryWriteBlob(Utf8JsonWriter w, ReadOnlyMemory<byte> blob)
    {
        var reader = new MessagePackReader(blob);
        int count;
        try   { count = reader.ReadMapHeader(); }
        catch { count = -1; }     // not a map, or torn in its header: Decode answers null
        if (count < 0)            { WriteEmptyMap(w); return true; }
        if (count > MaxFastPairs) return false;

        // Open addressing at no more than half full: a power of two at least twice the pair count.
        int slots = Math.Max(8, (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)count * 2));

        // Both rentals sit inside the try, so a second Rent that throws still returns the first.
        AttrPair[]? rented = null;
        int[]?      rentedSlots = null;
        try
        {
            Span<AttrPair> pairs = count <= StackPairs
                ? stackalloc AttrPair[StackPairs]
                : (rented = ArrayPool<AttrPair>.Shared.Rent(count));
            Span<int> table = slots <= StackSlots
                ? stackalloc int[StackSlots]
                : (rentedSlots = ArrayPool<int>.Shared.Rent(slots));
            pairs = pairs[..count];
            table = table[..slots];
            var bytes = blob.Span;
            switch (Walk(ref reader, bytes, pairs))
            {
                case WalkResult.IllFormedKey: return false;
                case WalkResult.Undecodable:  WriteEmptyMap(w); return true;   // Decode's null
            }

            // NOTHING BELOW IS CAUGHT. Only the walk may turn a throw into a decline — a throw there
            // means the blob will not decode, and nothing has been written. A throw from here on is
            // the WRITER's (its output failed, say), with a half-written object behind it: falling
            // back would open a second object where a property name is due, and the writer's own
            // state check would replace the real failure with an InvalidOperationException
            // (TraceDetailJsonFaultTests).
            FindCopies(bytes, pairs, table);

            w.WriteStartObject();
            for (int i = 0; i < count; i++)
            {
                if (pairs[i].Repeat) continue;   // written at its first copy, with its last copy's value
                var key = bytes.Slice(pairs[i].KeyStart, pairs[i].KeyLength);
                WriteValue(w, key, bytes, in pairs[pairs[i].Last]);
            }
            w.WriteEndObject();
            return true;
        }
        finally
        {
            if (rented is not null)      ArrayPool<AttrPair>.Shared.Return(rented);
            if (rentedSlots is not null) ArrayPool<int>.Shared.Return(rentedSlots);
        }
    }

    /// <summary>
    /// Links every key's copies in ONE pass: a hash of the key's UTF-8 bytes into an open-addressed
    /// table of first-copy indexes, so the first copy of a key learns the index of its LAST copy
    /// and every later copy is marked a repeat — where a dictionary indexer leaves them. It was a
    /// pairwise scan, ~n² key comparisons per span: at 256 attributes with keys of one length,
    /// 6x the old decode's cost (review of WP9, finding 1). Byte equality is key equality here
    /// because an ill-formed key has already declined the map (see <see cref="TryWriteBlob"/>);
    /// a nil key and the empty key are both empty spans, and meet.
    /// </summary>
    private static void FindCopies(ReadOnlySpan<byte> bytes, Span<AttrPair> pairs, Span<int> table)
    {
        table.Clear();
        int mask = table.Length - 1;
        for (int i = 0; i < pairs.Length; i++)
        {
            var key = bytes.Slice(pairs[i].KeyStart, pairs[i].KeyLength);
            var hash = new HashCode();
            hash.AddBytes(key);
            int slot = hash.ToHashCode() & mask;
            while (true)
            {
                int entry = table[slot];
                if (entry == 0)
                {
                    table[slot]   = i + 1;   // 0 is "empty", so indexes are stored one up
                    pairs[i].Last = i;
                    break;
                }
                int first = entry - 1;
                if (KeyEquals(pairs[first], bytes, key))
                {
                    pairs[first].Last = i;
                    pairs[i].Repeat   = true;
                    break;
                }
                slot = (slot + 1) & mask;
            }
        }
    }

    private enum WalkResult { Walked, IllFormedKey, Undecodable }

    /// <summary>What the reference path writes for a map Decode answers null to.</summary>
    private static void WriteEmptyMap(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteEndObject();
    }

    /// <summary>
    /// Locates every pair, making the reader calls <see cref="SpanAttributeBlob.Decode"/> makes, in
    /// its order — so it throws exactly where Decode throws, and that is reported as
    /// <see cref="WalkResult.Undecodable"/>. Writes nothing.
    /// </summary>
    private static WalkResult Walk(ref MessagePackReader reader, ReadOnlySpan<byte> bytes, scoped Span<AttrPair> pairs)
    {
        try
        {
            for (int i = 0; i < pairs.Length; i++)
            {
                ref var p = ref pairs[i];
                p = default;

                // ReadString's rules for the key: nil is the empty key, a string is its bytes, and
                // anything else throws.
                if (!reader.TryReadNil())
                {
                    long len = reader.ReadStringSequence()!.Value.Length;
                    p.KeyLength = (int)len;
                    p.KeyStart  = (int)(reader.Consumed - len);
                    if (!System.Text.Unicode.Utf8.IsValid(bytes.Slice(p.KeyStart, p.KeyLength)))
                        return WalkResult.IllFormedKey;
                }

                // SpanAttributeBlob.ReadBoxedValue's rules for the value, call for call.
                switch (reader.NextMessagePackType)
                {
                    case MessagePackType.String:
                    {
                        long len = reader.ReadStringSequence()!.Value.Length;
                        p.Kind        = SpanAttrKind.Utf8String;
                        p.ValueLength = (int)len;
                        p.ValueStart  = (int)(reader.Consumed - len);
                        break;
                    }
                    case MessagePackType.Integer: p.Kind = SpanAttrKind.Integer; p.Integer = reader.ReadInt64();   break;
                    case MessagePackType.Float:   p.Kind = SpanAttrKind.Float;   p.Float   = reader.ReadDouble();  break;
                    case MessagePackType.Boolean: p.Kind = SpanAttrKind.Boolean; p.Boolean = reader.ReadBoolean(); break;
                    case MessagePackType.Nil:     p.Kind = SpanAttrKind.Null;    reader.ReadNil();                 break;
                    default:                      p.Kind = SpanAttrKind.Other;   reader.Skip();                    break;
                }
            }
            return WalkResult.Walked;
        }
        catch
        {
            return WalkResult.Undecodable;
        }
    }

    private static bool KeyEquals(in AttrPair p, ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> key) =>
        p.KeyLength == key.Length && bytes.Slice(p.KeyStart, p.KeyLength).SequenceEqual(key);

    private static void WriteValue(Utf8JsonWriter w, ReadOnlySpan<byte> key, ReadOnlySpan<byte> bytes, in AttrPair p)
    {
        switch (p.Kind)
        {
            case SpanAttrKind.Utf8String:
            {
                var v = bytes.Slice(p.ValueStart, p.ValueLength);
                if (System.Text.Unicode.Utf8.IsValid(v)) w.WriteString(key, v);
                else                                     w.WriteString(key, System.Text.Encoding.UTF8.GetString(v));
                break;
            }
            case SpanAttrKind.Integer: WriteFormatted(w, key, p.Integer); break;
            case SpanAttrKind.Float:   WriteFormatted(w, key, p.Float);   break;
            case SpanAttrKind.Boolean: w.WriteString(key, p.Boolean ? "True"u8 : "False"u8); break;
            default:                   w.WriteString(key, ReadOnlySpan<byte>.Empty); break;
        }
    }

    /// <summary>
    /// <c>value.ToString()</c> as UTF-8 on the stack: <c>TryFormat</c> with no format and no
    /// provider is the call <c>ToString()</c> makes — the current culture's NumberFormatInfo — so
    /// "0,375" on a ru-KZ host stays "0,375" (issue #86 is a decision for the client, not for this
    /// writer). A culture whose symbols do not fit the buffer takes <c>ToString()</c> itself.
    /// </summary>
    private static void WriteFormatted<T>(Utf8JsonWriter w, ReadOnlySpan<byte> key, T value)
        where T : struct, IUtf8SpanFormattable
    {
        Span<byte> text = stackalloc byte[128];
        if (value.TryFormat(text, out int n, default, provider: null)) w.WriteString(key, text[..n]);
        else                                                           w.WriteString(key, value.ToString());
    }
}

/// <summary>
/// One node of the flame graph — the shape the Angular client reads from
/// <c>GET /api/traces/{id}/flamegraph</c>, plus three flags this type does not carry, each written
/// only where it is true: <c>truncated</c>, on a node whose subtree was cut (at
/// <see cref="TraceFlamegraphJson.MaxLevels"/> or at the node budget); <c>orphan</c>, on a span whose
/// parent was not received; <c>noRoot</c>, on the empty top of a trace with no root span. NO ENDPOINT
/// SERIALISES IT ANY MORE: the tree is written by <see cref="TraceFlamegraphJson"/> straight from
/// the span index (issue #91). It stays as the definition of that shape and as the REFERENCE the
/// writer is held to byte for byte where no flag is due: <c>TraceFlamegraphParityTests</c> serialises
/// the old builder's tree of these next to the writer's output.
/// </summary>
public sealed class FlamegraphNode
{
    public string          SpanId   { get; init; } = string.Empty;
    public string          Name     { get; init; } = string.Empty;
    public string          Service  { get; init; } = string.Empty;
    public string          Kind     { get; init; } = string.Empty;
    public string          Status   { get; init; } = string.Empty;
    public double          TotalMs  { get; init; }
    public double          SelfMs   { get; init; }
    public FlamegraphNode[] Children { get; init; } = [];
}

/// <summary>Request body for POST /api/traces/query.</summary>
public sealed class TraceQueryRequest
{
    public string  Query { get; init; } = string.Empty;
    public string? From  { get; init; }
    public string? To    { get; init; }
    public int     Limit { get; init; } = 100;
}

/// <summary>Aggregate stats for the trace stats cards and the Statistics page's Traces band.</summary>
public sealed class TraceStatsDto
{
    public int      TotalTraces    { get; init; }
    public double   ErrorRate      { get; init; }
    public double   P50LatencyMs   { get; init; }
    public double   P95LatencyMs   { get; init; }
    public double   P99LatencyMs   { get; init; }
    public double   ThroughputRps  { get; init; }
    public double[] TotalSparkline { get; init; } = [];
    public double[] ErrorSparkline { get; init; } = [];
    /// <summary>The window the sparklines divide into <c>buckets</c> equal columns, as the server read it.</summary>
    public string   From           { get; init; } = string.Empty;
    public string   To             { get; init; } = string.Empty;
    public double   MaxLatencyMs   { get; init; }
    /// <summary>Spans and distinct services in the window, from the per-service aggregate.</summary>
    public long     SpanCount      { get; init; }
    public int      ServiceCount   { get; init; }
    public TraceHistogramDto Histogram { get; init; } = new();
    /// <summary>The store's counters; null when the host registers no <see cref="ITraceStoreStats"/>.</summary>
    public TraceStoreDto? Store    { get; init; }
    /// <summary>
    /// What the span figures above vouch for — <see cref="SpanCount"/>, <see cref="ServiceCount"/>,
    /// the percentiles, <see cref="MaxLatencyMs"/> and the histogram. Not the trace counts and
    /// sparklines, which come from the trace summaries.
    /// </summary>
    public SpanReadDto SpanRead    { get; init; } = new();
}

/// <summary>
/// What a window's span statistics vouch for — <see cref="TraceStatsRead"/> on the wire.
/// </summary>
public sealed class SpanReadDto
{
    /// <summary>Every span counted started in the window, and the whole window was read.</summary>
    public bool  Exact         { get; init; }
    /// <summary>How many of the spans counted may have started outside the window; 0 when none.</summary>
    public long  OutsideAtMost { get; init; }
    /// <summary>
    /// The earliest and the latest a counted span may have started, in ms — the window itself, or
    /// wider where a segment or a block was counted whole across an edge; null where the provider
    /// cannot bound it.
    /// </summary>
    public long? CoveredFromMs { get; init; }
    public long? CoveredToMs   { get; init; }
    /// <summary>
    /// Part of the window could not be read: spans there are missing from the counts, not estimated —
    /// except a block an edge cuts whose spans would not read, or read and are not the ones its
    /// sidecar describes (the segment changed since its sidecar was written), which is counted whole
    /// from its sidecar and is in <see cref="OutsideAtMost"/>.
    /// </summary>
    public bool  Unreadable    { get; init; }

    public static SpanReadDto From(TraceStatsRead read) => new()
    {
        Exact         = read.Exact,
        OutsideAtMost = read.OutsideAtMost,
        CoveredFromMs = read.CoveredFromNano == long.MinValue ? null : Math.DivRem(read.CoveredFromNano, 1_000_000L, out long r1) - (r1 < 0 ? 1 : 0),
        CoveredToMs   = read.CoveredToNano   == long.MaxValue ? null : Math.DivRem(read.CoveredToNano,   1_000_000L, out long r2) + (r2 > 0 ? 1 : 0),
        Unreadable    = read.Unreadable,
    };
}

/// <summary>The window's spans by duration: <see cref="HistogramBuckets"/>' 19 buckets, bounds in ms (the last bucket is open).</summary>
public sealed class TraceHistogramDto
{
    public double[] BoundsMs { get; init; } = [];
    public uint[]   Counts   { get; init; } = [];
}

/// <summary>The trace store as a whole — see <see cref="TraceStoreStats"/>.</summary>
public sealed class TraceStoreDto
{
    public long  Spans         { get; init; }
    public int   HotSpans      { get; init; }
    public int   Segments      { get; init; }
    public long  FileBytes     { get; init; }
    public int   Services      { get; init; }
    public long? OldestStartMs { get; init; }
    public long? NewestStartMs { get; init; }
}
