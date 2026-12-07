using System.Globalization;
using System.Text;
using Ameto.Core;
using Ameto.Mcp.Masking;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Mcp.Tools;

/// <summary>
/// The built-in trace tools. Each reads through the trace engine's own interfaces — the TraceQL
/// executor the Traces page runs, the span search, the per-service sidecars — and differs from the
/// page only in what it does with the result: narrows it to the spans the profile sees, hides what
/// the traces rules hide, and writes it in as few characters as carry the meaning.
///
/// <para><b>Only visible spans, everywhere.</b> A profile limited to services is shown, counted and
/// timed by the spans of those services alone: a trace is found by them (the scope is part of the
/// predicate, <see cref="TraceGuard"/>), its row is made of them, and its tree starts, lasts and
/// counts errors by them. A trace none of whose spans it sees does not exist for it.</para>
///
/// <para><b>No search slot.</b> The Traces page takes none of the log store's slots, and neither do
/// these: a call holds one of the AI places and runs under the search time budget, as every AI
/// call does.</para>
/// </summary>
internal sealed class TraceTools
{
    private const string Stamp   = "yyyy-MM-dd HH:mm:ss";
    private const string StampMs = "yyyy-MM-dd HH:mm:ss.fff";

    /// <summary>The most spans of one trace an answer reads; past it the trace is said to be cut.</summary>
    internal const int MaxTraceSpans = 10_000;

    /// <summary>The most recent spans traces_fields reads.</summary>
    internal const int FieldsSpans = 1_000;

    /// <summary>
    /// A profile of up to this many services is read service by service, each through the engine's
    /// service index; one of more is read across every service and narrowed to its own.
    /// </summary>
    private const int ServicesReadOneByOne = 8;

    private readonly ITraceProvider?        _traces;
    private readonly ITraceStatsProvider?   _stats;
    private readonly IServiceGraphProvider? _graph;
    private readonly ITraceSummaryProvider? _summaries;
    private readonly McpStore               _store;

    public TraceTools(IServiceProvider services, McpStore store)
    {
        _store = store;
        // Tracing can be switched off on a server (Ameto:Tracing:Enabled): then none of these is
        // registered, and the trace tools are neither offered nor run.
        _traces    = services.GetService<ITraceProvider>();
        _stats     = services.GetService<ITraceStatsProvider>();
        _graph     = services.GetService<IServiceGraphProvider>();
        _summaries = services.GetService<ITraceSummaryProvider>();
    }

    /// <summary>False when the server keeps no traces at all.</summary>
    public bool Enabled => _traces is not null;

    /// <summary>The trace store's state: closed once it has shut down, loading while it reads what it holds on disk.</summary>
    public QueryAvailability Availability => _traces?.Availability ?? QueryAvailability.Closed;

    public Task<ToolResult> RunAsync(string tool, ToolCall call, CancellationToken ct) => tool switch
    {
        BuiltInTools.TracesOverview => OverviewAsync(call, ct),
        BuiltInTools.TracesSearch   => SearchAsync(call, ct),
        BuiltInTools.TracesGet      => GetAsync(call, ct),
        BuiltInTools.TracesFields   => FieldsAsync(call, ct),
        _                           => Task.FromResult(ToolResult.Refused(RefusalKind.Input, $"There is no tool named '{tool}'.")),
    };

    /// <summary>A line about the store's state, when it is not whole: what an answer then lacks.</summary>
    private void NoteAvailability(StringBuilder sb)
    {
        if (Availability is QueryAvailability.Loading or QueryAvailability.Degraded)
            sb.Append("note: the trace store is still reading what it holds on disk, so older spans may be missing from this answer.\n");
    }

    private static ToolResult? CheckService(ToolCall call, out string? service)
    {
        service = call.Str("service");
        return service is not null && !FilterGuard.MaySee(call.Profile, service)
            ? ToolResult.Refused(RefusalKind.Scope, $"This profile does not see the service '{service}'.")
            : null;
    }

    /// <summary>
    /// A call whose time ran out before it had anything to show: a timed-out call, said to be one —
    /// never "not found", which nothing read can tell.
    /// </summary>
    private static ToolResult OutOfTime(string what) => new()
    {
        Text    = $"The call ran out of its time budget {what}. Call again: a busy trace store answers more slowly.",
        IsError = true,
        Status  = ToolResult.TimedOut,
    };

    // ── traces_overview ───────────────────────────────────────────────────────

    private async Task<ToolResult> OverviewAsync(ToolCall call, CancellationToken ct)
    {
        if (!TimeWindow.TryResolve(call.Str("from"), call.Str("to"), call.Now, call.MaxWindow, TimeWindow.Default,
                out var from, out var to, out string? windowNote, out string? error))
            return ToolResult.Refused(RefusalKind.Input, error!);
        if (CheckService(call, out string? service) is { } refused) return refused;

        var profile = call.Profile;
        bool Shown(string name) =>
            FilterGuard.MaySee(profile, name) && (service is null || name.Equals(service, StringComparison.OrdinalIgnoreCase));

        var notes = new List<string>();
        IReadOnlyList<ServiceSegmentStats> byService = [];
        ServiceGraphDto? graph = null;
        TraceVolume? volume = null;
        try
        {
            if (_stats is not null) byService = await _stats.GetAggregateStatsAsync(from, to, ct).ConfigureAwait(false);
            if (_graph is not null) graph = await _graph.GetServiceGraphAsync(from, to, ct).ConfigureAwait(false);

            // The number of traces is counted over every service, so only a profile that sees them
            // all is told it — and the share of them with an error.
            if (_summaries is not null && profile.Services.Count == 0 && service is null)
                volume = await _summaries.GetTraceVolumeAsync(from, to, 1, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (call.TimedOut()) { }

        var rows = byService.Where(s => Shown(s.ServiceName)).OrderByDescending(static s => s.SpanCount).ToList();
        long spans  = rows.Sum(static s => (long)s.SpanCount);
        long errors = rows.Sum(static s => (long)s.ErrorCount);

        var sb = new StringBuilder(1_024);
        sb.Append("traces ").Append(from.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" … ")
          .Append(to.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" UTC (")
          .Append(TimeWindow.Describe(to - from)).Append(") · ").Append(spans).Append(spans == 1 ? " span" : " spans")
          .Append(" · ").Append(errors).Append(" with an error");
        if (service is not null) sb.Append(" · ").Append(service);
        sb.Append('\n');
        if (volume is { TotalTraces: > 0 })
            sb.Append("traces: ").Append(volume.TotalTraces).Append(" · with an error: ")
              .Append(Percent(volume.ErrorTraces, volume.TotalTraces)).Append('\n');
        if (windowNote is not null) sb.Append("note: ").Append(windowNote).Append('\n');
        if (profile.Services.Count > 0) sb.Append("note: only the services this profile sees are counted.\n");
        // The engine adds up a stored segment's totals whole when it overlaps the window, for the
        // services and for the calls between them alike: a short window says more than it held.
        // How much more is the time a segment covers: the hot tier is written after five minutes
        // with 500 spans (HotTierFlushAge), else after an hour (MaxHotAge), and compaction merges
        // segments older than an hour (CompactionMinAge) into ones that cover up to a day (the
        // 24 h window of SelectStreamingBatch and SelectCompactionBatch).
        // The number of traces is not among them: it counts the traces that start in the window.
        sb.Append("note: the counts by service and of the calls from one service to another include whole stored segments that overlap the window, so they may hold spans from outside it: a segment holds a few minutes of a busy server's spans, up to an hour of a quiet server's, and up to a day once small segments are merged.\n");
        NoteAvailability(sb);
        if (call.TimedOut()) sb.Append("note: the overview ran out of its time budget; what is missing below was not counted. Narrow the window.\n");

        if (rows.Count == 0)
            sb.Append("No spans in this window.\n");
        else
        {
            var grid = new List<string?[]>(Math.Min(rows.Count, 30));
            foreach (var row in rows.Take(30))
                grid.Add([
                    row.ServiceName,
                    row.SpanCount.ToString(CultureInfo.InvariantCulture),
                    row.ErrorCount.ToString(CultureInfo.InvariantCulture),
                    Percent(row.ErrorCount, row.SpanCount),
                    Ms(HistogramBuckets.Percentile(row.Buckets, 0.50)),
                    Ms(HistogramBuckets.Percentile(row.Buckets, 0.95)),
                    Ms(HistogramBuckets.Percentile(row.Buckets, 0.99)),
                ]);
            sb.Append('\n');
            EventTable.WriteGrid(sb, ["service", "spans", "errors", "error %", "p50", "p95", "p99"], grid);
            if (rows.Count > 30) sb.Append("… ").Append(rows.Count - 30).Append(" more services with fewer spans\n");
        }

        // A call between two services is shown when the profile sees both: an edge to a service it
        // does not see would name that service, and its numbers are made of that service's spans.
        var edges = (graph?.Edges ?? []).Where(e => FilterGuard.MaySee(profile, e.From) && FilterGuard.MaySee(profile, e.To)
                                                  && (service is null || Shown(e.From) || Shown(e.To)))
                                         .OrderByDescending(static e => e.CallCount).ToList();
        if (edges.Count > 0)
        {
            var grid = new List<string?[]>(Math.Min(edges.Count, 20));
            foreach (var edge in edges.Take(20))
                grid.Add([
                    edge.From, edge.To,
                    edge.CallCount.ToString(CultureInfo.InvariantCulture),
                    edge.ErrorCount.ToString(CultureInfo.InvariantCulture),
                    Ms(edge.P95Ms),
                ]);
            sb.Append("\ncalls between services\n");
            EventTable.WriteGrid(sb, ["caller", "callee", "calls", "errors", "p95"], grid);
            if (edges.Count > 20) sb.Append("… ").Append(edges.Count - 20).Append(" more\n");
        }

        return new ToolResult
        {
            Text   = sb.ToString(),
            Status = call.TimedOut() ? ToolResult.TimedOut : ToolResult.Ok,
            Events = rows.Count,
        };
    }

    // ── traces_search ─────────────────────────────────────────────────────────

    private async Task<ToolResult> SearchAsync(ToolCall call, CancellationToken ct)
    {
        if (!TimeWindow.TryResolve(call.Str("from"), call.Str("to"), call.Now, call.MaxWindow, TimeWindow.Default,
                out var from, out var to, out string? windowNote, out string? error))
            return ToolResult.Refused(RefusalKind.Input, error!);
        if (CheckService(call, out string? service) is { } refused) return refused;

        string? asWritten = call.Str("filter");
        var policy   = call.TracesPolicy;
        var prepared = TraceGuard.Prepare(asWritten, policy, _store.Vault, call.Profile, service);
        if (prepared.Predicate is not { } predicate) return ToolResult.Refused(prepared.Kind, prepared.Error!, asWritten);

        var resume = TraceCursor.Start;
        if (call.Str("cursor") is { } rawCursor && !TraceCursor.TryParse(rawCursor, out resume))
            return ToolResult.Refused(RefusalKind.Input,
                "'cursor' is not a cursor from an earlier answer. Pass it exactly as the answer gave it, or leave it out to start again.", asWritten);

        int limit = Math.Clamp(call.Int("limit") ?? 20, 1, call.MaxEvents);
        // A filter on a service the profile does not see selects nothing: said without a read, so
        // that the store's spans of that service decide neither the answer nor how long it took.
        var found = prepared.SelectsNothing
            ? new Found([], null, resume.Skipped, resume.Unreadable, Stalled: false)
            : await PageAsync(predicate, from, to, resume, limit, call, ct).ConfigureAwait(false);

        // Rows into the answer in the order the pages gave them, until the budget is spent. Each is
        // masked as it is taken, so nothing is counted that was not sent.
        var stats = new MaskStats();
        var grid  = new List<string?[]>(found.Rows.Count);
        int used  = EventTable.HeaderCost;
        int shown = 0;
        bool trimmed = false;
        foreach (var row in found.Rows)
        {
            var own = new MaskStats();
            string?[] cells =
            [
                row.TraceId,
                FormatNano(row.StartTimeUnixNano),
                Duration(row.DurationNanos),
                row.ServiceName,
                Truncate(EventTable.Cell(policy.MaskName(row.Name, row.ServiceName, own)), 80),
                StatusText(row.Status),
                row.SpanCount.ToString(CultureInfo.InvariantCulture),
                string.Join(", ", row.Services),
            ];
            int cost = 16;
            foreach (string? cell in cells) cost += (cell?.Length ?? 4) + 2;
            if (shown > 0 && used + cost > call.BudgetChars) { trimmed = true; break; }
            used += cost;
            grid.Add(cells);
            stats.Merge(own);
            shown++;
        }

        // Where the next call goes on from: after the last row sent. A row the budget cut is not
        // sent, and the cursor stands above it.
        string? next = trimmed ? TraceCursor.After(found.Rows, shown, found.Skipped, found.Unreadable, resume)
                     : found.Next;

        bool timedOut = call.TimedOut();
        var sb = new StringBuilder(used + 256);
        sb.Append(shown).Append(shown == 1 ? " trace" : " traces").Append(" · ")
          .Append(from.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" … ")
          .Append(to.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" UTC · newest first\n");
        if (windowNote is not null) sb.Append("note: ").Append(windowNote).Append('\n');
        NoteAvailability(sb);
        if (timedOut) sb.Append("note: the search ran out of its time budget, so this is a part of the result. Narrow the window or the filter.\n");
        if (found.Unreadable)
            sb.Append("note: a part of the window is stored in files that could not be read; traces in it are missing from these results.\n");
        else if (found.Skipped)
            sb.Append("note: a part of the window was passed over by the scan; some traces in it may be missing from these results. Narrow the window to read it.\n");
        if (found.Stalled)
            sb.Append("note: the search could not move past one instant of the window. Narrow the window to read below it.\n");
        if (shown > 0)
        {
            sb.Append('\n');
            EventTable.WriteGrid(sb, ["ref", "start (UTC)", "duration", "service", "name", "status", "spans", "services"], grid);
            // A row is made of the matching spans one page of the scan read, not of the whole trace.
            sb.Append("(ref is the trace id for traces_get; start, duration, service and name are those of the trace's first matching span " +
                      "among the spans read, and spans counts the matching spans read: a trace whose matching spans lie far apart in time " +
                      "can come again further on, with the same ref)\n");
        }

        sb.Append('\n');
        if (next is not null)
            sb.Append(trimmed ? "more: the answer reached its size budget. " : "more: ")
              .Append("call again with cursor=").Append(next).Append('\n');
        else if (timedOut)
            sb.Append("The search did not get far enough to go on from; narrow the window or the filter.\n");
        else if (shown == 0 && resume.Nano is null)
            // Not "none in this window" over a window a note above says was not read whole.
            sb.Append(found.Stalled || found.Skipped || found.Unreadable
                ? "No traces match in the part of the window that was read.\n"
                : "No traces match in this window.\n");
        else
            sb.Append("end of results\n");

        return new ToolResult
        {
            Text   = sb.ToString(),
            Status = timedOut ? ToolResult.TimedOut : trimmed ? ToolResult.Trimmed : ToolResult.Ok,
            Events = shown,
            Stats  = stats,
            Filter = asWritten,
        };
    }

    /// <summary>What a search's pages came to: the rows in order, and where the next call goes on from.</summary>
    private sealed record Found(List<TraceRowDto> Rows, string? Next, bool Skipped, bool Unreadable, bool Stalled);

    /// <summary>
    /// Pages backwards through the window from <paramref name="resume"/> until <paramref name="limit"/>
    /// rows are found, the window is read out, or the budget runs out — the pager of the TraceQL
    /// stream (<c>TraceQueryEndpointMapper.StreamTracePagesAsync</c>), whose reasons hold here word
    /// for word:
    /// <list type="bullet">
    /// <item>a short page — or an empty one — is not the end; a page that is not <c>Capped</c> is;</item>
    /// <item>the cursor is a nanosecond, and the millisecond it rounds UP to is only how a page is
    /// asked: rows above the cursor are the overlap, and are not sent again. One of them that no
    /// page sent — a row this call did not send, in a band this call read itself — will never be
    /// sent, and is said to be passed over, as the stream says it. On a call's first page the band
    /// above the cursor is the earlier call's, which sent what it sent, and nothing is told;</item>
    /// <item>the cursor is the oldest row a page returned; the scan floor is the cursor only of a
    /// page with no row to go on from, and a cursor that drops below a page's floor has passed
    /// over a band nobody read — said, and kept said across calls.</item>
    /// </list>
    /// </summary>
    private async Task<Found> PageAsync(
        SpanPredicate predicate, DateTimeOffset from, DateTimeOffset to, TraceCursor.Position resume, int limit,
        ToolCall call, CancellationToken ct)
    {
        long fromNano = from.ToUnixTimeMilliseconds() * 1_000_000L;
        long toNano   = to.ToUnixTimeMilliseconds() * 1_000_000L;

        // A cursor above the window — one from a call whose window ended later — reads from the
        // window's top: what lies above it was not asked for.
        long startNano  = Math.Min(resume.Nano ?? toNano, toNano);
        long cursorNano = startNano;
        var  boundary   = resume.Ids;         // traces an earlier call sent at exactly the cursor
        bool skipped    = resume.Skipped, unreadable = resume.Unreadable, stalled = false;
        int  pageSize   = Math.Clamp(limit + 10, 50, 200);

        var rows = new List<TraceRowDto>(limit);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (cursorNano < fromNano) return Done();

        // A row no earlier call sent: each sent its rows at or above the cursor it handed on, and
        // named those at exactly it. On a call's first page no row above the cursor is one.
        bool NoEarlierCallSent(TraceRowDto row) =>
            row.StartTimeUnixNano < startNano || (row.StartTimeUnixNano == startNano && !resume.Ids.Contains(row.TraceId));

        while (true)
        {
            if (call.TimedOut() || ct.IsCancellationRequested) break;
            if (!TryCeilToMillisecond(cursorNano, out var pageTo)) { stalled = true; return Done(); }

            TraceQueryPage page;
            try
            {
                page = await TraceQLExecutor.ExecuteAsync(_traces!, predicate, from, pageTo, pageSize, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (call.TimedOut())
            {
                break;
            }
            unreadable |= page.Unreadable;

            long oldestReturned = long.MaxValue;
            bool moreInPage = false;
            foreach (var row in page.Rows)
            {
                if (row.StartTimeUnixNano < oldestReturned) oldestReturned = row.StartTimeUnixNano;
                if (row.StartTimeUnixNano > cursorNano)
                {
                    // The overlap: sent already, or by nobody — a row of a band this call read
                    // itself that it did not send (a span written between two pages) is passed over.
                    if (!seen.Contains(row.TraceId) && NoEarlierCallSent(row)) skipped = true;
                    continue;
                }
                if (row.StartTimeUnixNano == cursorNano && boundary.Contains(row.TraceId)) continue;  // sent by an earlier call
                if (seen.Contains(row.TraceId)) continue;
                if (rows.Count >= limit) { moreInPage = true; continue; }
                seen.Add(row.TraceId);
                rows.Add(row);
            }

            if (rows.Count >= limit)
            {
                // Enough. The next call goes on below the oldest row sent — unless nothing is
                // left: no row of this page held back, and the page read its window out.
                if (!moreInPage && !page.Capped) return Done();
                long oldestSent = MinStart(rows);
                bool passedOver = skipped || page.ScanFloorNano > oldestSent;
                return new Found(rows, TraceCursor.At(oldestSent, rows, rows.Count, passedOver, unreadable, resume), passedOver, unreadable, stalled);
            }

            if (!page.Capped) return Done();

            long nextNano = oldestReturned;
            if (page.Rows.Count == 0 || nextNano >= cursorNano)
            {
                if (page.ScanFloorNano >= cursorNano) { stalled = true; return Done(); }
                nextNano = page.ScanFloorNano;
            }
            else if (nextNano < page.ScanFloorNano)
            {
                skipped = true;
            }
            if (nextNano <= fromNano) return Done();

            cursorNano = nextNano;
            boundary   = seen;
        }

        // Out of time. A cursor only when the call moved, so a window that cannot be read in one
        // budget is not offered for ever; it stands where the reading stopped, and names the
        // traces this call sent at exactly that instant.
        string? next = rows.Count == 0 && cursorNano == startNano ? null
                     : TraceCursor.At(cursorNano, rows, rows.Count, skipped, unreadable, resume);
        return new Found(rows, next, skipped, unreadable, stalled);

        Found Done() => new(rows, null, skipped, unreadable, stalled);
    }

    private static long MinStart(List<TraceRowDto> rows)
    {
        long min = long.MaxValue;
        foreach (var row in rows) if (row.StartTimeUnixNano < min) min = row.StartTimeUnixNano;
        return min;
    }

    /// <summary>The page the newest match is looked for in: the size the TraceQL stream pages at.</summary>
    private const int NewestMatchPage = 200;

    /// <summary>
    /// The newest trace of the window with a span <paramref name="predicate"/> matches — or none,
    /// and whether that is known. One page of the executor is not the window: it reads
    /// <c>limit × 10</c> spans by the hints alone (none for an attribute in the hot tier, none for an
    /// OR of services) and filters only those, so a page without a row says nothing of what lies
    /// under its scan floor. Pages down the window as <see cref="PageAsync"/> does, until a row, a
    /// page that read its window out, or <paramref name="ct"/>. <c>Partial</c>: it stopped before
    /// the window was read — out of time, at a floor that would not move, or past a file it could
    /// not read — and "none" is then no answer.
    /// </summary>
    internal static async Task<(TraceRowDto? Row, bool Partial)> NewestMatchAsync(
        ITraceProvider traces, SpanPredicate predicate, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        long fromNano   = from.ToUnixTimeMilliseconds() * 1_000_000L;
        long cursorNano = to.ToUnixTimeMilliseconds() * 1_000_000L;
        bool unreadable = false;
        try
        {
            while (true)
            {
                if (!TryCeilToMillisecond(cursorNano, out var pageTo)) return (null, true);
                var page = await TraceQLExecutor.ExecuteAsync(traces, predicate, from, pageTo, NewestMatchPage, ct).ConfigureAwait(false);
                unreadable |= page.Unreadable;

                // Newest first, and every band above this page was read without a match.
                if (page.Rows.Count > 0) return (page.Rows[0], false);
                if (!page.Capped || page.ScanFloorNano <= fromNano) return (null, unreadable);
                if (page.ScanFloorNano >= cursorNano) return (null, true);
                cursorNano = page.ScanFloorNano;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (null, true);
        }
    }

    /// <summary>The millisecond a page is asked up to: the lowest one the cursor does not sit above.</summary>
    private static bool TryCeilToMillisecond(long nano, out DateTimeOffset ceiling)
    {
        ceiling = default;
        if (nano > long.MaxValue - 999_999L) return false;
        long ms = (nano + 999_999L) / 1_000_000L;
        if (ms < DateTimeOffset.MinValue.ToUnixTimeMilliseconds() || ms > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) return false;
        ceiling = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return true;
    }

    // ── traces_get ────────────────────────────────────────────────────────────

    private async Task<ToolResult> GetAsync(ToolCall call, CancellationToken ct)
    {
        if (call.Str("trace") is not { } rawTrace || !TraceId.TryParseHex(rawTrace, out var traceId) || traceId.IsEmpty)
            return ToolResult.Refused(RefusalKind.Input,
                "'trace' is not a trace id. Pass 32 hex digits, as a traces_search row's ref or a log event's @tr gave it.");

        SpanId? only = null;
        if (call.Str("span") is { } rawSpan)
        {
            if (!SpanId.TryParseHex(rawSpan, out var parsed) || parsed.IsEmpty)
                return ToolResult.Refused(RefusalKind.Input, "'span' is not a span id. Pass 16 hex digits, as a traces_get line gave it.");
            only = parsed;
        }

        string mode = (call.Str("attributes") ?? "auto").ToLowerInvariant();
        if (mode is not ("auto" or "all" or "none"))
            return ToolResult.Refused(RefusalKind.Input, "'attributes' is one of auto, all and none.");

        var profile = call.Profile;
        var spans   = new List<SpanRecord>();
        bool cut    = false;
        try
        {
            await foreach (var span in _traces!.GetTraceAsync(traceId, ct).ConfigureAwait(false))
            {
                if (!FilterGuard.MaySee(profile, span.ServiceName)) continue;
                if (spans.Count == MaxTraceSpans) { cut = true; break; }
                spans.Add(span);
            }
        }
        catch (OperationCanceledException) when (call.TimedOut()) { }

        // Out of time before a span the profile sees came: whether the trace is there is not known.
        // The same for a trace of other services and for none — what the call read is not said.
        if (spans.Count == 0 && call.TimedOut())
            return OutOfTime("before it read a span of this trace, so whether the trace is there is not known");

        // A trace none of whose spans the profile sees is, to the profile, one that does not exist.
        if (spans.Count == 0)
            return ToolResult.Refused(RefusalKind.Scope,
                "There is no trace with this id among the traces this profile sees. The id comes from a traces_search row or a log event's @tr; " +
                "the trace may also have passed its retention.");

        var tree   = SpanTree.Build(spans);
        var policy = call.TracesPolicy;
        var stats  = new MaskStats();
        var sb     = new StringBuilder(4_096);

        // Every number from the visible spans: where the trace starts and ends, how many spans
        // it has and how many failed. A span the profile does not see adds nothing to any of them.
        long start = long.MaxValue, end = long.MinValue;
        int errorCount = 0;
        var services = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var span in spans)
        {
            start = Math.Min(start, span.StartTimeUnixNano);
            end   = Math.Max(end, span.StartTimeUnixNano + Math.Max(0, span.DurationNanos));
            if (span.Status == SpanStatusCode.Error) errorCount++;
            services.Add(span.ServiceName);
        }

        sb.Append("trace ").Append(traceId.ToString()).Append(" · ").Append(FormatNano(start)).Append(" UTC · ")
          .Append(Duration(end - start)).Append(" · ").Append(spans.Count).Append(spans.Count == 1 ? " span" : " spans");
        if (errorCount > 0) sb.Append(" (").Append(errorCount).Append(" with an error)");
        sb.Append(" · services: ").AppendJoin(", ", services).Append('\n');
        if (profile.Services.Count > 0) sb.Append("note: spans of services this profile does not see are not shown.\n");
        if (cut) sb.Append("note: the trace has more spans than one answer reads; the first ").Append(MaxTraceSpans).Append(" are below.\n");
        NoteAvailability(sb);

        int shownSpans;
        bool trimmed;
        if (only is { } spanId)
        {
            if (tree.Find(spanId) is not { } span)
                return call.TimedOut()
                    ? OutOfTime($"before it reached span {spanId}, so whether the trace holds it is not known")
                    : ToolResult.Refused(RefusalKind.Scope,
                        $"The trace has no span {spanId} among the spans this profile sees. Span ids are the bracketed ones of a traces_get line.");
            sb.Append('\n');
            AppendSpanLine(sb, span, start, depth: 0, policy, stats);
            if (!span.ParentSpanId.IsEmpty && tree.Find(span.ParentSpanId) is not null)
                sb.Append("  parent ").Append(span.ParentSpanId.ToString()).Append('\n');
            int children = tree.ChildrenOf(span).Count;
            if (children > 0) sb.Append("  ").Append(children).Append(children == 1 ? " child span\n" : " child spans\n");
            trimmed = !AppendAttributes(sb, span, policy, stats, call.BudgetChars, indent: 2);
            shownSpans = 1;
        }
        else
        {
            sb.Append('\n');
            (shownSpans, trimmed) = WriteTree(sb, tree, start, mode, policy, stats, call.BudgetChars);
        }

        if (BuiltInTools.Find(BuiltInTools.Search) is { } logSearch && McpToolHost.OffersBuiltIn(profile, logSearch, call.Snapshot.Settings, McpSignals.Logs))
            sb.Append("\nlogs of this trace: logs_search with filter @tr = '").Append(traceId.ToString()).Append("'\n");
        if (call.TimedOut()) sb.Append("\nnote: the call ran out of its time budget; the trace above may be incomplete.\n");

        return new ToolResult
        {
            Text   = sb.ToString(),
            Status = call.TimedOut() ? ToolResult.TimedOut : trimmed || cut ? ToolResult.Trimmed : ToolResult.Ok,
            Events = shownSpans,
            Stats  = stats,
        };
    }

    /// <summary>
    /// The tree, depth first, each span one line. Attributes: with <c>auto</c> the roots' and the
    /// failed spans' first and then the others' in order while the budget lasts; with <c>all</c>
    /// every span's in order while it lasts; with <c>none</c> no span's. The lines come first: a
    /// tree cut short says how many spans it left out, and how many of those failed.
    /// </summary>
    private static (int Shown, bool Trimmed) WriteTree(
        StringBuilder sb, SpanTree tree, long start, string mode, MaskingPolicy policy, MaskStats stats, int budget)
    {
        var order = tree.DepthFirst();
        var lines = new List<string>(Math.Min(order.Count, 256));
        var lineStats = new List<MaskStats>(lines.Capacity);
        int used = sb.Length;
        // A line is written — and the name in it masked — only while the lines fit: the first that
        // does not ends the walk, and the spans after it are only counted.
        for (int i = 0; i < order.Count; i++)
        {
            var line = new StringBuilder(160);
            var own  = new MaskStats();
            AppendSpanLine(line, order[i].Span, start, order[i].Depth, policy, own);
            if (i > 0 && used + line.Length > budget) break;
            used += line.Length;
            lines.Add(line.ToString());
            lineStats.Add(own);
        }
        int fit = lines.Count;

        // Which of the spans shown get their attributes, in the order of who comes first.
        var blocks = new string?[fit];
        int dropped = 0;
        if (mode != "none")
        {
            IEnumerable<int> wanted = Enumerable.Range(0, fit);
            if (mode == "auto")
                wanted = wanted.OrderBy(i => order[i].Depth == 0 || order[i].Span.Status == SpanStatusCode.Error ? 0 : 1).ThenBy(static i => i);
            foreach (int i in wanted)
            {
                var own   = new MaskStats();
                var block = new StringBuilder(256);
                AppendAttributes(block, order[i].Span, policy, own, int.MaxValue, indent: 2 * order[i].Depth + 4);
                if (block.Length == 0) continue;
                if (used + block.Length > budget) { dropped++; continue; }
                used += block.Length;
                blocks[i] = block.ToString();
                stats.Merge(own);
            }
        }

        int left = 0, leftWithError = 0;
        for (int i = 0; i < order.Count; i++)
        {
            if (i < fit)
            {
                sb.Append(lines[i]);
                stats.Merge(lineStats[i]);
                if (blocks[i] is { } block) sb.Append(block);
            }
            else
            {
                left++;
                if (order[i].Span.Status == SpanStatusCode.Error) leftWithError++;
            }
        }
        if (left > 0)
        {
            sb.Append("… ").Append(left).Append(left == 1 ? " more span" : " more spans");
            if (leftWithError > 0) sb.Append(" (").Append(leftWithError).Append(" with an error)");
            sb.Append(": the answer reached its size budget. Ask traces_get with 'span' for one of them.\n");
        }
        if (dropped > 0)
            sb.Append("(the attributes of ").Append(dropped).Append(dropped == 1 ? " span are" : " spans are")
              .Append(" left out for the size budget; traces_get with 'span' shows one span with all of its attributes)\n");
        return (fit, left > 0 || dropped > 0);
    }

    /// <summary>One span as a line: <c>[id] service kind +offset duration status: name</c>, indented by its depth.</summary>
    private static void AppendSpanLine(StringBuilder sb, SpanRecord span, long start, int depth, MaskingPolicy policy, MaskStats stats)
    {
        sb.Append(' ', 2 * depth)
          .Append('[').Append(span.SpanId.ToString()).Append("] ")
          .Append(span.ServiceName).Append(' ')
          .Append(KindText(span.Kind)).Append(" +")
          .Append(Duration(span.StartTimeUnixNano - start)).Append(' ')
          .Append(Duration(span.DurationNanos)).Append(' ')
          .Append(span.Status switch { SpanStatusCode.Error => "ERROR", SpanStatusCode.Ok => "ok", _ => "unset" })
          .Append(": ")
          .Append(Truncate(EventTable.Cell(policy.MaskName(span.Name, span.ServiceName, stats)), 160))
          .Append('\n');
    }

    /// <summary>
    /// A span's attributes, one per line, under the traces rules of its service. False when the
    /// budget cut them short. Read as the engine reads them: one value per key, the last copy's.
    /// </summary>
    private static bool AppendAttributes(StringBuilder sb, SpanRecord span, MaskingPolicy policy, MaskStats stats, int budget, int indent)
    {
        var entries = new List<SpanAttributeEntry>();
        if (!SpanAttributeReading.TryReadEffective(SpanAttributeReading.BlobOf(span), entries))
        {
            sb.Append(' ', indent).Append("(attributes unreadable)\n");
            return true;
        }
        foreach (var (name, value, _) in policy.MaskAttributes(entries, span.ServiceName, stats))
        {
            int before = sb.Length;
            sb.Append(' ', indent).Append(EventTable.Cell(name)).Append(" = ").Append(EventTable.Cell(value)).Append('\n');
            if (sb.Length > budget)
            {
                sb.Length = before;
                sb.Append(' ', indent).Append("… more attributes: the answer reached its size budget\n");
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// The visible spans of a trace as a tree. A span whose parent is not among them — a span of
    /// another service, one not yet arrived, one past retention — is the root of its own subtree.
    /// A parent link that loops is cut where the walk meets it again.
    /// </summary>
    private sealed class SpanTree
    {
        private readonly Dictionary<SpanId, SpanRecord> _byId = [];
        private readonly Dictionary<SpanId, List<SpanRecord>> _children = [];
        private readonly List<SpanRecord> _roots = [];
        private readonly List<SpanRecord> _all;

        private SpanTree(List<SpanRecord> spans) => _all = spans;

        public static SpanTree Build(List<SpanRecord> spans)
        {
            var tree = new SpanTree(spans);
            foreach (var span in spans) tree._byId.TryAdd(span.SpanId, span);
            foreach (var span in spans)
            {
                if (!ReferenceEquals(tree._byId[span.SpanId], span)) continue;   // a second copy of one id
                if (!span.ParentSpanId.IsEmpty && !span.ParentSpanId.Equals(span.SpanId) && tree._byId.ContainsKey(span.ParentSpanId))
                {
                    if (!tree._children.TryGetValue(span.ParentSpanId, out var list)) tree._children[span.ParentSpanId] = list = [];
                    list.Add(span);
                }
                else tree._roots.Add(span);
            }
            Comparison<SpanRecord> byStart = static (a, b) =>
            {
                int c = a.StartTimeUnixNano.CompareTo(b.StartTimeUnixNano);
                return c != 0 ? c : a.SpanId.RawValue.CompareTo(b.SpanId.RawValue);
            };
            tree._roots.Sort(byStart);
            foreach (var list in tree._children.Values) list.Sort(byStart);
            return tree;
        }

        public SpanRecord? Find(SpanId id) => _byId.GetValueOrDefault(id);

        public IReadOnlyList<SpanRecord> ChildrenOf(SpanRecord span) => _children.GetValueOrDefault(span.SpanId) ?? [];

        /// <summary>Every span once, depth first, with its depth; spans only a loop reaches come last, as roots.</summary>
        public List<(SpanRecord Span, int Depth)> DepthFirst()
        {
            var order   = new List<(SpanRecord, int)>(_byId.Count);
            var visited = new HashSet<SpanId>();
            var stack   = new Stack<(SpanRecord Span, int Depth)>();

            void Walk(SpanRecord root)
            {
                stack.Push((root, 0));
                while (stack.Count > 0)
                {
                    var (span, depth) = stack.Pop();
                    if (!visited.Add(span.SpanId)) continue;
                    order.Add((span, depth));
                    if (!_children.TryGetValue(span.SpanId, out var kids)) continue;
                    for (int i = kids.Count - 1; i >= 0; i--) stack.Push((kids[i], depth + 1));
                }
            }

            foreach (var root in _roots) Walk(root);
            foreach (var span in _all)
                if (ReferenceEquals(_byId[span.SpanId], span) && !visited.Contains(span.SpanId)) Walk(span);
            return order;
        }
    }

    // ── traces_fields ─────────────────────────────────────────────────────────

    private sealed class FieldInfo
    {
        /// <summary>The key the attribute is stored under: what the rules judge it by.</summary>
        public required string Key { get; init; }
        public int Count;
        public readonly SortedSet<string> Types = new(StringComparer.Ordinal);
        public readonly List<string> Examples = new(3);
    }

    private async Task<ToolResult> FieldsAsync(ToolCall call, CancellationToken ct)
    {
        if (!TimeWindow.TryResolve(call.Str("from"), call.Str("to"), call.Now, call.MaxWindow, TimeWindow.Default,
                out var from, out var to, out string? windowNote, out string? error))
            return ToolResult.Refused(RefusalKind.Input, error!);
        if (CheckService(call, out string? service) is { } refused) return refused;

        var profile = call.Profile;
        var policy  = call.TracesPolicy;
        var spans   = await RecentSpansAsync(profile, service, from, to, call, ct).ConfigureAwait(false);

        var stats    = new MaskStats();
        var fields   = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
        var services = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var entries  = new List<SpanAttributeEntry>();
        int unreadable = 0;
        foreach (var span in spans)
        {
            services[span.ServiceName] = services.GetValueOrDefault(span.ServiceName) + 1;
            if (!SpanAttributeReading.TryReadEffective(SpanAttributeReading.BlobOf(span), entries)) { unreadable++; continue; }

            var types = new Dictionary<string, string>(entries.Count, StringComparer.Ordinal);
            foreach (var entry in entries) types[entry.Key] = TypeName(entry.Value);

            HashSet<string>? sampled = null;
            foreach (var (name, cell, key) in policy.MaskAttributes(entries, span.ServiceName, new MaskStats()))
            {
                if (!fields.TryGetValue(name, out var info)) fields[name] = info = new FieldInfo { Key = key };
                info.Count++;
                info.Types.Add(types[key]);
                if (info.Examples.Count >= 3) continue;
                string example = Truncate(EventTable.Cell(cell), 36);
                if (info.Examples.Contains(example)) continue;
                info.Examples.Add(example);
                (sampled ??= new HashSet<string>(StringComparer.Ordinal)).Add(key);
            }
            // What is counted as hidden is what this answer shows: the attributes an example was
            // taken from, and no others of the same span.
            if (sampled is not null) policy.MaskAttributes(entries, span.ServiceName, stats, sampled);
        }

        var sb = new StringBuilder();
        sb.Append("attributes in ").Append(spans.Count).Append(spans.Count == FieldsSpans ? " most recent spans" : " spans");
        if (service is not null) sb.Append(" of ").Append(service);
        sb.Append(" · ").Append(from.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" … ")
          .Append(to.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture)).Append(" UTC\n");
        if (windowNote is not null) sb.Append("note: ").Append(windowNote).Append('\n');
        if (unreadable > 0) sb.Append("note: ").Append(unreadable).Append(unreadable == 1 ? " span's attributes" : " spans' attributes").Append(" could not be read.\n");
        NoteAvailability(sb);
        // Out of time, the spans read are a part of the window's, and none read is not "none there".
        bool timedOut = call.TimedOut();
        if (timedOut)
            sb.Append("note: the call ran out of its time budget; what is below comes from the spans read before it did. Narrow the window or name a service.\n");

        if (fields.Count == 0)
            sb.Append(spans.Count > 0 ? "No attributes on these spans.\n"
                      : timedOut       ? "No attributes: no span was read before the time ran out.\n"
                      :                  "No attributes: there are no spans in this window.\n");
        else
        {
            var ordered = fields.OrderByDescending(static f => f.Value.Count).ThenBy(static f => f.Key, StringComparer.Ordinal).ToList();
            var rows = new List<string?[]>(Math.Min(ordered.Count, 60));
            foreach (var (name, info) in ordered.Take(60))
            {
                string path = MaskingPolicy.AttributePath(info.Key);
                rows.Add([
                    name,
                    info.Count.ToString(CultureInfo.InvariantCulture),
                    string.Join('|', info.Types),
                    // As logs_fields marks a property, by the same two questions of the same policy.
                    !policy.HidesField(path, profile.Services) ? ""
                        : policy.HidesEverywhere(path, profile.Services) ? "= only" : "= only, no token",
                    string.Join(", ", info.Examples),
                ]);
            }
            sb.Append('\n');
            EventTable.WriteGrid(sb, ["attribute", "spans", "type", "filter", "examples"], rows);
            if (ordered.Count > 60) sb.Append("… ").Append(ordered.Count - 60).Append(" rarer attributes not listed\n");
        }

        // The span's name is no attribute, and a rule on @name is the only thing that hides it.
        sb.Append("\nspan names: ").Append(
            !policy.HidesField(McpMaskRule.SpanName, profile.Services) ? "shown as stored, but for what the detectors hide"
            : policy.HidesEverywhere(McpMaskRule.SpanName, profile.Services) ? "hidden — name takes = and != only, a token too"
            : "hidden in some services — name takes = and != only, and not a token").Append('\n');

        if (services.Count > 0)
        {
            sb.Append("services in these spans: ");
            sb.AppendJoin(" · ", services.OrderByDescending(static s => s.Value).Select(static s => $"{s.Key} {s.Value}"));
            sb.Append('\n');
        }

        sb.Append('\n').Append(BuiltInTools.TraceQLReference);
        if (sb[^1] != '\n') sb.Append('\n');

        return new ToolResult
        {
            Text   = sb.ToString(),
            Status = timedOut ? ToolResult.TimedOut : ToolResult.Ok,
            Events = spans.Count,
            Stats  = stats,
        };
    }

    /// <summary>
    /// The most recent spans of the window that the profile sees, newest first. One service named,
    /// or a profile of a few: each read through the engine's service index. Otherwise one read
    /// across every service, of more than is wanted, narrowed to the profile's.
    /// </summary>
    private async Task<List<SpanRecord>> RecentSpansAsync(
        McpProfile profile, string? service, DateTimeOffset from, DateTimeOffset to, ToolCall call, CancellationToken ct)
    {
        IReadOnlyList<string?> asks =
            service is not null ? [service]
            : profile.Services.Count is > 0 and <= ServicesReadOneByOne ? [.. profile.Services]
            : [null];
        int each = asks.Count == 1 && asks[0] is null && profile.Services.Count > 0 ? FieldsSpans * 5 : FieldsSpans;

        var spans = new List<SpanRecord>();
        try
        {
            foreach (string? ask in asks)
                await foreach (var span in _traces!.SearchSpansAsync(from, to, serviceName: ask, limit: each, ct: ct).ConfigureAwait(false))
                    if (FilterGuard.MaySee(profile, span.ServiceName)) spans.Add(span);
        }
        catch (OperationCanceledException) when (call.TimedOut()) { }

        spans.Sort(static (a, b) => b.StartTimeUnixNano.CompareTo(a.StartTimeUnixNano));
        if (spans.Count > FieldsSpans) spans.RemoveRange(FieldsSpans, spans.Count - FieldsSpans);
        return spans;
    }

    private static string TypeName(ReadOnlyMemory<byte> value)
    {
        var reader = new MessagePackReader(value);
        return reader.NextMessagePackType switch
        {
            MessagePackType.String  => "string",
            MessagePackType.Integer => "number",
            MessagePackType.Float   => "number",
            MessagePackType.Boolean => "bool",
            MessagePackType.Nil     => "null",
            MessagePackType.Array   => "array",
            MessagePackType.Map     => "object",
            _                       => "value",
        };
    }

    // ── Writing ───────────────────────────────────────────────────────────────

    internal static string Duration(long nanos)
    {
        if (nanos < 0) nanos = 0;
        var inv = CultureInfo.InvariantCulture;
        return nanos switch
        {
            < 1_000          => string.Create(inv, $"{nanos} ns"),
            < 1_000_000      => string.Create(inv, $"{nanos / 1_000.0:0.#} µs"),
            < 1_000_000_000  => string.Create(inv, $"{nanos / 1_000_000.0:0.#} ms"),
            < 60_000_000_000 => string.Create(inv, $"{nanos / 1_000_000_000.0:0.##} s"),
            _                => string.Create(inv, $"{nanos / 60_000_000_000.0:0.#} min"),
        };
    }

    private static string Ms(double ms) => Duration((long)Math.Round(ms * 1_000_000));

    private static string Percent(long part, long whole) =>
        whole <= 0 ? "0%" : string.Create(CultureInfo.InvariantCulture, $"{100.0 * part / whole:0.#}%");

    private static string FormatNano(long nano) =>
        DateTimeOffset.FromUnixTimeMilliseconds(nano / 1_000_000).UtcDateTime.ToString(StampMs, CultureInfo.InvariantCulture);

    private static string StatusText(string status) =>
        status.Equals("Error", StringComparison.OrdinalIgnoreCase) ? "ERROR" : status.ToLowerInvariant();

    private static string KindText(SpanKind kind) => kind switch
    {
        SpanKind.Server   => "server",
        SpanKind.Client   => "client",
        SpanKind.Producer => "producer",
        SpanKind.Consumer => "consumer",
        SpanKind.Internal => "internal",
        _                 => "span",
    };

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : string.Concat(text.AsSpan(0, max), "…");
}

/// <summary>
/// Where a <c>traces_search</c> call left off: the nanosecond the search reached — the start of the
/// oldest row it sent or, when a page had no row to go on from, the floor that page's scan stopped
/// at — the traces it sent at exactly that nanosecond, and whether a page so far passed over part
/// of the window or met a part it could not read, both said once more by every later call, so that
/// an answer never claims "end of results" over a window it did not read.
///
/// <para>A floor is the start of a span the scan read. A profile of one service, or a call narrowed
/// to one, has the engine read that service alone (<see cref="TraceGuard.Compose"/>); for a profile
/// of several services, or of all, the engine reads every service — it takes no set of services as
/// a hint — so a floor, and the time a search takes, can come of spans of a service the profile
/// does not see. docs/MCP.md says so where it lists the limits.</para>
/// </summary>
internal static class TraceCursor
{
    private const string Prefix = "t1.";

    /// <summary>The most trace ids a cursor carries: the traces sent at one nanosecond.</summary>
    private const int MaxIds = 32;

    internal readonly record struct Position(long? Nano, IReadOnlySet<string> Ids, bool Skipped, bool Unreadable);

    public static readonly Position Start = new(null, new HashSet<string>(StringComparer.Ordinal), false, false);

    /// <summary>The cursor below the oldest of the first <paramref name="count"/> of <paramref name="rows"/>.</summary>
    public static string? After(List<TraceRowDto> rows, int count, bool skipped, bool unreadable, Position resume)
    {
        if (count == 0) return null;
        long nano = long.MaxValue;
        for (int i = 0; i < count; i++) nano = Math.Min(nano, rows[i].StartTimeUnixNano);
        return At(nano, rows, count, skipped, unreadable, resume);
    }

    /// <summary>
    /// The cursor at <paramref name="nano"/>. It names every trace sent at exactly that instant —
    /// by this call, and by the calls before it when the cursor has not moved — so that a run of
    /// traces sharing one instant is read through and not sent round and round. A run longer
    /// than a cursor can name is passed over, and said to be.
    /// </summary>
    public static string At(long nano, List<TraceRowDto> rows, int count, bool skipped, bool unreadable, Position resume)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (resume.Nano == nano) ids.UnionWith(resume.Ids);
        for (int i = 0; i < count; i++)
            if (rows[i].StartTimeUnixNano == nano) ids.Add(rows[i].TraceId);
        return ids.Count <= MaxIds || nano == long.MinValue
            ? Format(nano, skipped, unreadable, ids)
            : Format(nano - 1, skipped: true, unreadable, []);
    }

    public static string Format(long nano, bool skipped, bool unreadable, IReadOnlyCollection<string> ids)
    {
        int flags = (skipped ? 1 : 0) | (unreadable ? 2 : 0);
        return string.Concat(Prefix, nano.ToString(CultureInfo.InvariantCulture), ".",
                             flags.ToString(CultureInfo.InvariantCulture), ".", string.Join('-', ids));
    }

    public static bool TryParse(string text, out Position position)
    {
        position = Start;
        if (!text.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        string[] parts = text[Prefix.Length..].Split('.');
        if (parts.Length != 3
            || !long.TryParse(parts[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long nano)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int flags) || flags is < 0 or > 3)
            return false;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (parts[2].Length > 0)
            foreach (string id in parts[2].Split('-'))
            {
                if (id.Length != 32 || !TraceId.TryParseHex(id, out _) || ids.Count >= MaxIds) return false;
                ids.Add(id.ToLowerInvariant());
            }
        position = new Position(nano, ids, (flags & 1) != 0, (flags & 2) != 0);
        return true;
    }
}
