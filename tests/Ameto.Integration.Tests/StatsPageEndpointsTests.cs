using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Core;
using Ameto.Metrics;
using Ameto.Metrics.Storage;
using Ameto.Server;
using Ameto.Storage;
using Ameto.Tracing;
using Ameto.Tracing.Storage;

namespace Ameto.Integration.Tests;

/// <summary>
/// The three aggregates the Statistics page draws: the log store's counters with the span they
/// cover (<c>GET /api/stats</c>), the trace stats with a chosen bucket count, the merged duration
/// histogram and the store's counters (<c>GET /api/traces/stats</c>), and the metric store's
/// catalogue bucketed over a window (<c>GET /api/metrics/stats</c>). Each over the real engine in
/// the real host; the log and metric ones are also refused once their store has closed, as their
/// siblings are. And the one request of the page that is NOT a catalogue read — the log counts,
/// a header scan of every event in the window — takes a search slot once the window is wide.
/// </summary>
public sealed class StatsPageEndpointsTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>One search slot, and a queue wait short enough for a refusal to come back within the test.</summary>
    private sealed class OneSlotFactory : AmetoWebAppFactory
    {
        protected override QueryOptions ConfiguredQuery => new() { MaxConcurrent = 1, QueueWait = TimeSpan.FromMilliseconds(150) };
    }

    private static string Iso(DateTimeOffset t) => Uri.EscapeDataString(t.ToString("O"));

    // ── Logs ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Stats_report_the_catalogue_and_the_span_of_time_it_covers()
    {
        using var factory = new AmetoWebAppFactory();
        var client  = factory.CreateClient();
        var storage = factory.Services.GetRequiredService<StorageEngine>();
        await storage.CatalogLoaded.WaitAsync(Patience);

        var empty = await client.GetFromJsonAsync<JsonElement>("/api/stats");
        Assert.Equal(0, empty.GetProperty("segments").GetInt32());
        Assert.Equal(0, empty.GetProperty("uncompressedBytes").GetInt64());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("oldestTimestamp").ValueKind);
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("newestTimestamp").ValueKind);

        var oldest = DateTimeOffset.UtcNow.AddDays(-2);
        var newest = DateTimeOffset.UtcNow.AddMinutes(-1);
        await TestHelpers.IngestAsync(client,
            TestHelpers.MakeEvent("two days ago", ts: oldest),
            TestHelpers.MakeEvent("a minute ago", ts: newest));
        await TestHelpers.WaitForEventsAsync(client, 2);
        await storage.FlushHotTierAsync();

        // The flush publishes its segment a moment after it returns; the catalogue is read until it shows.
        JsonElement stats = default;
        var deadline = DateTimeOffset.UtcNow + Patience;
        while (true)
        {
            stats = await client.GetFromJsonAsync<JsonElement>("/api/stats");
            if (stats.GetProperty("segments").GetInt32() >= 1 || DateTimeOffset.UtcNow > deadline) break;
            await Task.Delay(50);
        }

        Assert.True(stats.GetProperty("segments").GetInt32() >= 1, stats.GetRawText());
        Assert.Equal(2, stats.GetProperty("totalEvents").GetInt64());
        Assert.True(stats.GetProperty("compressedBytes").GetInt64() > 0);
        Assert.True(stats.GetProperty("uncompressedBytes").GetInt64() > 0);
        var reportedOldest = DateTimeOffset.Parse(stats.GetProperty("oldestTimestamp").GetString()!);
        var reportedNewest = DateTimeOffset.Parse(stats.GetProperty("newestTimestamp").GetString()!);
        Assert.True((reportedOldest - oldest).Duration() < TimeSpan.FromSeconds(1), $"{reportedOldest} vs {oldest}");
        Assert.True((reportedNewest - newest).Duration() < TimeSpan.FromSeconds(1), $"{reportedNewest} vs {newest}");
    }

    /// <summary>
    /// How far the counts backfill has got (counts.db): nothing until a pass over the loaded
    /// catalogue has finished — the service waits a minute after the boot scan — and then the
    /// segments it found and how many have their row.
    /// </summary>
    [Fact]
    public async Task Stats_report_how_far_the_counts_backfill_has_got()
    {
        using var factory = new AmetoWebAppFactory();
        var client  = factory.CreateClient();
        var storage = factory.Services.GetRequiredService<StorageEngine>();
        await storage.CatalogLoaded.WaitAsync(Patience);

        var before = (await client.GetFromJsonAsync<JsonElement>("/api/stats")).GetProperty("countsSummaries");
        Assert.Equal(0, before.GetProperty("segments").GetInt32());
        Assert.Equal(JsonValueKind.Null, before.GetProperty("asOf").ValueKind);

        await TestHelpers.IngestAsync(client, TestHelpers.MakeEvent("one"), TestHelpers.MakeEvent("two"));
        await TestHelpers.WaitForEventsAsync(client, 2);
        await storage.FlushHotTierAsync();
        var pass = await storage.BackfillCountsOnceAsync(CancellationToken.None, dutyCycle: 1);
        Assert.True(pass.Segments >= 1, "setup: the flush wrote a segment");

        var after = (await client.GetFromJsonAsync<JsonElement>("/api/stats")).GetProperty("countsSummaries");
        Assert.Equal(pass.Segments, after.GetProperty("segments").GetInt32());
        Assert.Equal(pass.Segments, after.GetProperty("summarised").GetInt32());
        Assert.Equal(JsonValueKind.String, after.GetProperty("asOf").ValueKind);
    }

    /// <summary>The store's sentence once it has closed (#95), as every other read of the log store gives it.</summary>
    [Fact]
    public async Task Stats_answer_503_once_the_log_store_has_closed()
    {
        using var factory = new AmetoWebAppFactory();
        var client  = factory.CreateClient();
        var storage = factory.Services.GetRequiredService<StorageEngine>();
        await storage.CatalogLoaded.WaitAsync(Patience);

        using var open = await client.GetAsync("/api/stats");
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);

        await storage.DisposeAsync();   // the store closes; the host is not stopping
        Assert.Equal(QueryAvailability.Closed, storage.Availability);

        using var closed = await client.GetAsync("/api/stats");
        string body = await closed.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, closed.StatusCode);
        Assert.Contains("log store has shut down", body);
    }

    /// <summary>
    /// The counts behind the Logs band decode every block in the window to read its headers, so a
    /// month or a quarter is a search's worth of work: past seven days the request takes a
    /// <see cref="QueryGuard"/> slot and is refused like a search when none is free, while a window
    /// of seven days or less — the page's 1d and 3d — stays the poll it always was and never waits
    /// for one. The page's 7d is over the threshold too: it asks from the bucket grid, so its window
    /// is seven days plus up to one 2-hour step. The narrow window below is six days, not a week.
    /// </summary>
    [Fact]
    public async Task Wide_count_windows_take_a_search_slot_and_narrow_ones_do_not()
    {
        using var factory = new OneSlotFactory();
        var client  = factory.CreateClient();
        var storage = factory.Services.GetRequiredService<StorageEngine>();
        await storage.CatalogLoaded.WaitAsync(Patience);
        await TestHelpers.IngestAsync(client, TestHelpers.MakeEvent("one event", ts: DateTimeOffset.UtcNow.AddMinutes(-5)));
        await TestHelpers.WaitForEventsAsync(client, 1);

        var now    = DateTimeOffset.UtcNow;
        string month   = $"/api/events/counts?from={Iso(now.AddDays(-30))}&bucket=43200";
        string sixDays = $"/api/events/counts?from={Iso(now.AddDays(-6))}&bucket=7200";

        // The only slot is held by a search that has not finished.
        var guard = factory.Services.GetRequiredService<QueryGuard>();
        var held  = await guard.TryEnterAsync(default, out _);
        Assert.NotNull(held);
        try
        {
            using var refused = await client.GetAsync(month);
            string body = await refused.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Contains("Too many searches", body);
            Assert.Equal(TimeSpan.FromSeconds(5), refused.Headers.RetryAfter?.Delta);

            using var served = await client.GetAsync(sixDays);
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
            var counts = await served.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1, counts.GetProperty("total").GetInt64());
        }
        finally { held.Value.Dispose(); }

        // The slot back, the same month is answered — and from the scan, not from a cached refusal.
        var answered = await client.GetFromJsonAsync<JsonElement>(month);
        Assert.Equal(43_200, answered.GetProperty("bucketSeconds").GetInt32());
        Assert.Equal(1, answered.GetProperty("total").GetInt64());
    }

    // ── Traces ────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The column of a trace is <c>(start − from) × buckets / range</c>; over a quarter in nanoseconds
    /// with the 2 000 columns the Statistics page may ask for, the product overflowed a long, and
    /// every trace of the window went to the first column (a negative product, clamped).
    /// </summary>
    [Fact]
    public async Task Trace_stats_put_a_recent_trace_in_the_last_of_two_thousand_columns_over_a_quarter()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<TraceStorageEngine>();
        await engine.ColdLoadCompleted.WaitAsync(Patience);

        var now = DateTimeOffset.UtcNow;
        Assert.True(engine.WriteSpan(new SpanIngestItem
        {
            TraceId           = new TraceId(0, 1),
            SpanId            = new SpanId(1),
            StartTimeUnixNano = now.AddHours(-1).ToUnixTimeMilliseconds() * 1_000_000L,
            DurationNanos     = 1_000_000,
            Name              = "GET /orders",
            ServiceName       = "checkout",
            Kind              = SpanKind.Server,
        }));

        var stats   = await client.GetFromJsonAsync<JsonElement>($"/api/traces/stats?from={Iso(now.AddDays(-92))}&buckets=2000");
        var columns = stats.GetProperty("totalSparkline").EnumerateArray().Select(c => c.GetDouble()).ToArray();
        Assert.Equal(2000, columns.Length);
        Assert.Equal(1, stats.GetProperty("totalTraces").GetInt32());
        Assert.Equal(1.0, columns[^1]);
        Assert.Equal(0.0, columns[0]);
    }

    [Fact]
    public async Task Trace_stats_take_the_bucket_count_and_carry_the_histogram_and_the_store()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<TraceStorageEngine>();
        await engine.ColdLoadCompleted.WaitAsync(Patience);

        // Twenty spans of one service in the last 20 s: 1 ms each, one trace apiece.
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
        for (int i = 0; i < 20; i++)
            Assert.True(engine.WriteSpan(new SpanIngestItem
            {
                TraceId           = new TraceId(0, (ulong)i + 1),
                SpanId            = new SpanId((ulong)i + 1),
                StartTimeUnixNano = now - (i + 1) * 1_000_000_000L,
                DurationNanos     = 1_000_000,
                Name              = "GET /orders",
                ServiceName       = "checkout",
                Kind              = SpanKind.Server,
            }));

        var stats = await client.GetFromJsonAsync<JsonElement>("/api/traces/stats?buckets=48&store=true");

        Assert.Equal(48, stats.GetProperty("totalSparkline").GetArrayLength());
        Assert.Equal(48, stats.GetProperty("errorSparkline").GetArrayLength());
        Assert.Equal(20, stats.GetProperty("totalTraces").GetInt32());
        Assert.Equal(20, stats.GetProperty("spanCount").GetInt64());
        Assert.Equal(1, stats.GetProperty("serviceCount").GetInt32());
        Assert.Equal(1.0, stats.GetProperty("maxLatencyMs").GetDouble());
        Assert.False(string.IsNullOrEmpty(stats.GetProperty("from").GetString()));

        var histogram = stats.GetProperty("histogram");
        Assert.Equal(HistogramBuckets.Count, histogram.GetProperty("counts").GetArrayLength());
        Assert.Equal(HistogramBuckets.Count - 1, histogram.GetProperty("boundsMs").GetArrayLength());
        Assert.Equal(1.0, histogram.GetProperty("boundsMs")[0].GetDouble());
        Assert.Equal(20, histogram.GetProperty("counts").EnumerateArray().Sum(c => c.GetInt64()));

        // What the span figures vouch for: all of it. The spans are unflushed, each placed by its own
        // start, and the window covered is the window asked — to the millisecond the server read.
        var spanRead = stats.GetProperty("spanRead");
        Assert.True(spanRead.GetProperty("exact").GetBoolean(), spanRead.GetRawText());
        Assert.Equal(0, spanRead.GetProperty("outsideAtMost").GetInt64());
        Assert.False(spanRead.GetProperty("unreadable").GetBoolean());
        Assert.Equal(Ms(stats.GetProperty("from")), spanRead.GetProperty("coveredFromMs").GetInt64());
        Assert.Equal(Ms(stats.GetProperty("to")),   spanRead.GetProperty("coveredToMs").GetInt64());

        // The latency rows say the same of each service.
        var row = Assert.Single((await client.GetFromJsonAsync<JsonElement>("/api/traces/latency")).EnumerateArray());
        Assert.Equal("checkout", row.GetProperty("service").GetString());
        Assert.Equal(20, row.GetProperty("spanCount").GetInt64());
        Assert.True(row.GetProperty("exact").GetBoolean(), row.GetRawText());
        Assert.Equal(0, row.GetProperty("outsideAtMost").GetInt64());
        Assert.False(row.GetProperty("unreadable").GetBoolean());

        // Nothing has been flushed: the store is the hot tier, and its services are the window's.
        var store = stats.GetProperty("store");
        Assert.Equal(20, store.GetProperty("spans").GetInt64());
        Assert.Equal(20, store.GetProperty("hotSpans").GetInt32());
        Assert.Equal(0, store.GetProperty("segments").GetInt32());
        Assert.Equal(0, store.GetProperty("fileBytes").GetInt64());
        Assert.Equal(1, store.GetProperty("services").GetInt32());
        Assert.Equal(JsonValueKind.Null, store.GetProperty("oldestStartMs").ValueKind);

        // The column count is bounded, and the default is the Traces page's twenty — without the
        // store's counters, which the page's poll does not ask for and so does not pay for.
        var capped = await client.GetFromJsonAsync<JsonElement>("/api/traces/stats?buckets=5000");
        Assert.Equal(2000, capped.GetProperty("totalSparkline").GetArrayLength());
        var plain = await client.GetFromJsonAsync<JsonElement>("/api/traces/stats");
        Assert.Equal(20, plain.GetProperty("totalSparkline").GetArrayLength());
        Assert.False(plain.TryGetProperty("store", out var noStore) && noStore.ValueKind != JsonValueKind.Null, plain.GetRawText());

        static long Ms(JsonElement roundTrip) =>
            DateTimeOffset.ParseExact(roundTrip.GetString()!, "O", System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
    }

    /// <summary>
    /// The percentiles lie between the window's shortest and longest span (#213): the tiles' over every
    /// service, a latency row's over its own. They were placed between their bucket's edges — these
    /// spans' p95 was 9.75 ms beside a Max of 8. A service with no span counted has no shortest one.
    /// </summary>
    [Fact]
    public async Task Percentiles_lie_between_the_shortest_and_the_longest_span()
    {
        static ServiceSegmentStats Of(string service, uint count, long minMs, long maxMs)
        {
            var buckets = new uint[HistogramBuckets.Count];
            buckets[HistogramBuckets.IndexOf(maxMs * 1_000_000)] = count;
            return new() { ServiceName = service, SpanCount = count, Buckets = buckets, MinDurationNanos = minMs * 1_000_000, MaxDurationNanos = maxMs * 1_000_000 };
        }
        long to = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
        using var factory = new FixedSpanReadFactory(new TraceStatsRead(
            [Of("billing", 60, 6, 6), Of("idle", 0, 0, 0), Of("ledger", 40, 7, 8)], to - 3_600_000_000_000L, to, 0, false));
        var client = factory.CreateClient();

        var tiles = await client.GetFromJsonAsync<JsonElement>("/api/traces/stats");
        Assert.Equal((7.0, 7.9, 7.98, 8.0), (Ms(tiles, "p50LatencyMs"), Ms(tiles, "p95LatencyMs"), Ms(tiles, "p99LatencyMs"), Ms(tiles, "maxLatencyMs")));

        var rows = (await client.GetFromJsonAsync<JsonElement>("/api/traces/latency")).EnumerateArray().ToDictionary(r => r.GetProperty("service").GetString()!);
        foreach (string p in new[] { "p50Ms", "p95Ms", "p99Ms", "p999Ms" }) Assert.Equal((p, 6.0), (p, Ms(rows["billing"], p)));
        Assert.Equal((7.5, 7.95, 8.0), (Ms(rows["ledger"], "p50Ms"), Ms(rows["ledger"], "p95Ms"), Ms(rows["ledger"], "p999Ms")));   // of 40: the 20th, the 38th and the last

        static double Ms(JsonElement of, string property) => Math.Round(of.GetProperty(property).GetDouble(), 9);
    }

    /// <summary>The span statistics provider replaced by one that gives the same read, whatever the window.</summary>
    private sealed class FixedSpanReadFactory(TraceStatsRead read) : AmetoWebAppFactory
    {
        public static readonly ServiceSegmentStats[] Whole =
        [
            new() { ServiceName = "billing", SpanCount = 7, ErrorCount = 1, Buckets = new uint[HistogramBuckets.Count] },
            new() { ServiceName = "ledger",  SpanCount = 5, Buckets = new uint[HistogramBuckets.Count] },
        ];

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.ConfigureTestServices(builder, services =>
            {
                Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<ITraceStatsProvider>(services);
                services.AddSingleton<ITraceStatsProvider>(new FixedSpanRead(read));
            });
        }

        private sealed class FixedSpanRead(TraceStatsRead read) : ITraceStatsProvider
        {
            public Task<IReadOnlyList<ServiceSegmentStats>> GetAggregateStatsAsync(
                DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) => Task.FromResult(read.Services);

            public Task<TraceStatsRead> GetWindowStatsAsync(
                DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) => Task.FromResult(read);
        }
    }

    /// <summary>
    /// WHAT THE SPAN FIGURES CANNOT VOUCH FOR IS ON THE WIRE. The stats' <c>spanRead</c> and every latency
    /// row say it: a provider with whole-segment totals only — every span possibly outside, per row its
    /// own count, the covered window unbounded (null) — and a window part of which could not be read,
    /// whose rows are not exact however exactly their own spans were placed.
    /// </summary>
    [Theory]
    [InlineData("counted whole")]
    [InlineData("partly unreadable")]
    public async Task Trace_span_figures_say_on_the_wire_what_they_cannot_vouch_for(string shape)
    {
        var read = shape == "counted whole"
            ? TraceStatsRead.CountedWhole(FixedSpanReadFactory.Whole)
            : new TraceStatsRead(FixedSpanReadFactory.Whole, 1_000_000_000L, 2_000_000_000L, OutsideAtMost: 0, Unreadable: true);
        bool whole = shape == "counted whole";
        using var factory = new FixedSpanReadFactory(read);
        var client = factory.CreateClient();

        var stats    = await client.GetFromJsonAsync<JsonElement>("/api/traces/stats");
        var spanRead = stats.GetProperty("spanRead");
        Assert.Equal(12, stats.GetProperty("spanCount").GetInt64());
        Assert.False(spanRead.GetProperty("exact").GetBoolean(), spanRead.GetRawText());
        Assert.Equal(whole ? 12 : 0, spanRead.GetProperty("outsideAtMost").GetInt64());
        Assert.Equal(!whole, spanRead.GetProperty("unreadable").GetBoolean());
        if (whole)
        {
            Assert.Equal(JsonValueKind.Null, spanRead.GetProperty("coveredFromMs").ValueKind);
            Assert.Equal(JsonValueKind.Null, spanRead.GetProperty("coveredToMs").ValueKind);
        }
        else
        {
            Assert.Equal(1_000, spanRead.GetProperty("coveredFromMs").GetInt64());
            Assert.Equal(2_000, spanRead.GetProperty("coveredToMs").GetInt64());
        }

        var rows = (await client.GetFromJsonAsync<JsonElement>("/api/traces/latency")).EnumerateArray().ToList();
        Assert.Equal(new[] { "billing", "ledger" }, rows.Select(r => r.GetProperty("service").GetString()));
        Assert.Equal(whole ? new long[] { 7, 5 } : new long[] { 0, 0 }, rows.Select(r => r.GetProperty("outsideAtMost").GetInt64()));
        Assert.All(rows, r => Assert.False(r.GetProperty("exact").GetBoolean(), r.GetRawText()));
        Assert.All(rows, r => Assert.Equal(!whole, r.GetProperty("unreadable").GetBoolean()));
    }

    /// <summary>
    /// THE LATENCY ANSWER SAYS IN A HEADER WHETHER ITS WINDOW WAS READ — the one place it can when no
    /// row came of it: an empty array alone reads "no spans", where the window may have been all
    /// unreadable. Sent on every answer, <c>true</c> or <c>false</c>, so a client tells this server's
    /// "read" from an older server's silence; the body stays the array every client parses.
    /// </summary>
    [Theory]
    [InlineData(true,  false)]
    [InlineData(true,  true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task The_latency_answer_says_in_a_header_whether_its_window_was_read(bool unreadable, bool rows)
    {
        ServiceSegmentStats[] services = rows ? FixedSpanReadFactory.Whole : [];
        var read = new TraceStatsRead(services, 1_000_000_000L, 2_000_000_000L, OutsideAtMost: 0, Unreadable: unreadable);
        using var factory = new FixedSpanReadFactory(read);
        var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/traces/latency");
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.TryGetValues("X-Ameto-Span-Unreadable", out var said), "no X-Ameto-Span-Unreadable header");
        Assert.Equal(unreadable ? "true" : "false", Assert.Single(said));

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Array, body.ValueKind);
        Assert.Equal(rows ? 2 : 0, body.GetArrayLength());
    }

    // ── Metrics ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Metric_stats_aggregate_the_catalogue_the_segments_and_the_hot_tier()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<MetricStorageEngine>();
        await engine.ColdLoadCompleted.WaitAsync(Patience);

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
        long Ago(int seconds) => now - seconds * 1_000_000_000L;
        MetricIngestItem[] points =
        [
            new() { Name = "cpu.load", Kind = MetricKind.Gauge, TimestampUnixNano = Ago(1800), ScalarValue = 0.4 },
            new() { Name = "cpu.load", Kind = MetricKind.Gauge, TimestampUnixNano = Ago(1200), ScalarValue = 0.5 },
            new() { Name = "cpu.load", Kind = MetricKind.Gauge, TimestampUnixNano = Ago(600),  ScalarValue = 0.6 },
            new() { Name = "http.requests", Kind = MetricKind.Counter, Labels = new LabelSet([KeyValuePair.Create("env", "a")]), TimestampUnixNano = Ago(1500), ScalarValue = 10 },
            new() { Name = "http.requests", Kind = MetricKind.Counter, Labels = new LabelSet([KeyValuePair.Create("env", "a")]), TimestampUnixNano = Ago(900),  ScalarValue = 20 },
            new() { Name = "http.requests", Kind = MetricKind.Counter, Labels = new LabelSet([KeyValuePair.Create("env", "b")]), TimestampUnixNano = Ago(1500), ScalarValue = 1 },
            new() { Name = "http.requests", Kind = MetricKind.Counter, Labels = new LabelSet([KeyValuePair.Create("env", "b")]), TimestampUnixNano = Ago(900),  ScalarValue = 2 },
        ];
        Assert.Equal(0, engine.Ingest(points));
        await engine.ScheduleThresholdFlushForTest();   // the hot tier becomes cold segments
        Assert.Equal(0, engine.HotPointCount);
        // One more point stays hot, so the answer has both tiers to count.
        Assert.Equal(0, engine.Ingest([new MetricIngestItem { Name = "cpu.load", Kind = MetricKind.Gauge, TimestampUnixNano = Ago(10), ScalarValue = 0.7 }]));

        var from = DateTimeOffset.UtcNow.AddHours(-1);
        var to   = DateTimeOffset.UtcNow;
        var dto  = await client.GetFromJsonAsync<JsonElement>(
            $"/api/metrics/stats?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}&bucket=600");

        Assert.Equal(600, dto.GetProperty("bucketSeconds").GetInt32());
        long expectedColumns = to.ToUnixTimeSeconds() / 600 - from.ToUnixTimeSeconds() / 600 + 1;
        Assert.Equal(expectedColumns, dto.GetProperty("buckets").GetArrayLength());

        var store = dto.GetProperty("store");
        Assert.Equal(2, store.GetProperty("metrics").GetInt32());
        Assert.Equal(3, store.GetProperty("series").GetInt64());          // cpu.load + two http.requests series
        Assert.True(store.GetProperty("segments").GetInt32() >= 1, dto.GetRawText());
        Assert.Equal(store.GetProperty("segments").GetInt32(), store.GetProperty("segmentsRaw").GetInt32());
        Assert.True(store.GetProperty("bytes").GetInt64() > 0);
        Assert.Equal(1, store.GetProperty("hotPoints").GetInt32());
        Assert.True(store.GetProperty("hotSeries").GetInt32() >= 1);
        Assert.NotEqual(JsonValueKind.Null, store.GetProperty("oldestMs").ValueKind);

        var kinds = dto.GetProperty("kinds").EnumerateArray().ToDictionary(k => k.GetProperty("kind").GetString()!);
        Assert.Equal(1, kinds["Gauge"].GetProperty("metrics").GetInt32());
        Assert.Equal(2, kinds["Counter"].GetProperty("series").GetInt64());

        var window = dto.GetProperty("window");
        Assert.Equal(2, window.GetProperty("metrics").GetInt32());
        long written = window.GetProperty("bytesWritten").GetInt64();
        Assert.True(written > 0);
        Assert.Equal(written, window.GetProperty("rawBytes").GetInt64());

        // The per-metric columns and `other` add up to exactly what the window says was written.
        var byMetric = dto.GetProperty("byMetric").EnumerateArray().ToList();
        Assert.Equal(["cpu.load", "http.requests"], byMetric.Select(m => m.GetProperty("name").GetString()!).Order().ToArray());
        long columns = byMetric.Sum(m => m.GetProperty("points").EnumerateArray().Sum(p => p.GetInt64()))
                     + dto.GetProperty("otherPoints").EnumerateArray().Sum(p => p.GetInt64());
        Assert.Equal(written, columns);
        Assert.Equal(written, byMetric.Sum(m => m.GetProperty("bytes").GetInt64()) + dto.GetProperty("otherBytes").GetInt64());
        Assert.Equal("Counter", byMetric.Single(m => m.GetProperty("name").GetString() == "http.requests").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Metric_stats_refuse_a_malformed_or_inverted_window()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();

        using var inverted = await client.GetAsync("/api/metrics/stats?from=2026-11-06T00:00:00Z&to=2026-11-05T00:00:00Z");
        Assert.Equal(HttpStatusCode.BadRequest, inverted.StatusCode);
        using var malformed = await client.GetAsync("/api/metrics/stats?from=yesterday");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);

        // The nanosecond arithmetic behind the answer holds 1677–2262: a window outside the years the
        // store can hold is refused, not wrapped around.
        using var prehistoric = await client.GetAsync("/api/metrics/stats?from=1969-12-31T00:00:00Z");
        Assert.Equal(HttpStatusCode.BadRequest, prehistoric.StatusCode);
        Assert.Contains("1970", await prehistoric.Content.ReadAsStringAsync());
        using var future = await client.GetAsync($"/api/metrics/stats?to={Iso(DateTimeOffset.UtcNow.AddDays(2))}");
        Assert.Equal(HttpStatusCode.BadRequest, future.StatusCode);
        using var tomorrow = await client.GetAsync($"/api/metrics/stats?to={Iso(DateTimeOffset.UtcNow.AddHours(20))}");
        Assert.Equal(HttpStatusCode.OK, tomorrow.StatusCode);
    }

    /// <summary>The store's sentence once it has closed (#95), as every other metric read gives it.</summary>
    [Fact]
    public async Task Metric_stats_answer_503_once_the_store_has_closed()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<MetricStorageEngine>();
        await engine.ColdLoadCompleted.WaitAsync(Patience);

        using var open = await client.GetAsync("/api/metrics/stats");
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);

        await engine.DisposeAsync();   // the store closes; the host is not stopping
        Assert.Equal(QueryAvailability.Closed, engine.Availability);

        using var closed = await client.GetAsync("/api/metrics/stats");
        string body = await closed.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, closed.StatusCode);
        Assert.Contains("metric store has shut down", body);
    }
}
