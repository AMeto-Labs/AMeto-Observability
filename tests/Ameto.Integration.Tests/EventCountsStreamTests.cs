using System.Buffers;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MessagePack;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Core;
using Ameto.Server;
using Ameto.Storage;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>GET /api/events/counts/stream</c>: the events a filter matches, by time bucket and level —
/// the chart above the log list. Over the real engine in the real host.
///
/// <para>WHAT IS HELD: the last frame is the count a reader of every event would make; a frame
/// before it is that count for the buckets it says are counted (<c>countedFrom</c> onward) and
/// nothing for the rest, so a chart drawn from any frame shows no bar that will change; a filter
/// the headers can answer comes in one frame and equals the scan's answer; a count its budget
/// stops ends in a frame that says so, with what it had; and everything that can be refused is
/// refused before the stream opens.</para>
/// </summary>
public sealed class EventCountsStreamTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private const int Events = 240, Cold = 160, StepSeconds = 30, BucketSeconds = 300;

    private static readonly LogLevel[] Levels = [LogLevel.Information, LogLevel.Warning, LogLevel.Error, LogLevel.Debug];

    private static LogLevel LevelOf(int i)   => Levels[i % Levels.Length];
    private static string   ServiceOf(int i) => i % 3 == 0 ? "checkout" : "billing";

    private static string Iso(DateTimeOffset t) => Uri.EscapeDataString(t.ToString("O"));

    /// <summary>
    /// Two hours of events, one every thirty seconds from <paramref name="t0"/>: four levels in
    /// turn, two services, <c>Elapsed</c> the event's number. The first <see cref="Cold"/> are
    /// flushed, the rest stay in the hot tier, so one count is put together from both.
    /// </summary>
    private static async Task SeedAsync(StorageEngine engine, DateTimeOffset t0)
    {
        await engine.CatalogLoaded.WaitAsync(Patience);
        var buf = new ArrayBufferWriter<byte>(64);
        for (int i = 0; i < Events; i++)
        {
            if (i == Cold) await engine.FlushHotTierAsync();

            buf.ResetWrittenCount();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(1);
            w.Write("Elapsed");
            w.Write(i);
            w.Flush();

            Assert.True(engine.TryWrite(new LogEventHeader
            {
                TimestampUtcTicks        = t0.UtcTicks + i * StepSeconds * TimeSpan.TicksPerSecond,
                Level                    = LevelOf(i),
                MessageTemplatePoolIndex = engine.TemplatePool.Intern("request {Elapsed}"),
                ServiceNamePoolIndex     = engine.TemplatePool.Intern(ServiceOf(i)),
            }, buf.WrittenSpan, "request {Elapsed}"));
        }
    }

    /// <summary>An hour boundary three hours back: every bucket width used here divides it.</summary>
    private static DateTimeOffset Start()
    {
        var now = DateTimeOffset.UtcNow;
        return new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero).AddHours(-3);
    }

    private static string Url(string? filter, DateTimeOffset from, DateTimeOffset to, int? bucket = BucketSeconds)
    {
        var sb = new System.Text.StringBuilder("/api/events/counts/stream?from=").Append(Iso(from)).Append("&to=").Append(Iso(to));
        if (bucket is not null) sb.Append("&bucket=").Append(bucket.Value);
        if (filter is not null) sb.Append("&filter=").Append(Uri.EscapeDataString(filter));
        return sb.ToString();
    }

    /// <summary>What a reader of every event counts: for each level that has a match, a point for every bucket.</summary>
    private static Dictionary<string, long[]> Expected(DateTimeOffset t0, long firstBucketMs, int buckets, Func<int, bool> matches)
    {
        var byLevel = new Dictionary<string, long[]>();
        for (int i = 0; i < Events; i++)
        {
            if (!matches(i)) continue;
            long ms     = t0.ToUnixTimeMilliseconds() + i * StepSeconds * 1000L;
            long bucket = (ms - firstBucketMs) / (BucketSeconds * 1000L);
            if (bucket < 0 || bucket >= buckets) continue;

            string level = LevelOf(i).ToSeqString();
            if (!byLevel.TryGetValue(level, out var points)) byLevel[level] = points = new long[buckets];
            points[bucket]++;
        }
        return byLevel;
    }

    private static Dictionary<string, long[]> LevelsOf(JsonElement frame)
    {
        var byLevel = new Dictionary<string, long[]>();
        foreach (var series in frame.GetProperty("levels").EnumerateArray())
        {
            long[] points = [.. series.GetProperty("points").EnumerateArray().Select(static p => p.GetInt64())];
            Assert.Equal(points.Sum(), series.GetProperty("count").GetInt64());
            byLevel.Add(series.GetProperty("level").GetString()!, points);
        }
        return byLevel;
    }

    private static long[] BucketsOf(JsonElement frame) =>
        [.. frame.GetProperty("buckets").EnumerateArray().Select(static b => b.GetInt64())];

    private static void AssertAnswer(Dictionary<string, long[]> expected, JsonElement frame)
    {
        var actual = LevelsOf(frame);
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var (level, points) in expected) Assert.Equal(points, actual[level]);
        Assert.Equal(expected.Values.Sum(static p => p.Sum()), frame.GetProperty("total").GetInt64());
    }

    // ── A filter the columns or the evaluator answer: a scan, in slices ──────────

    [Theory]
    [InlineData("Elapsed >= 100")]
    [InlineData("Elapsed < 35 or Elapsed > 200")]
    [InlineData("@service = 'checkout' and Elapsed >= 7")]
    [InlineData("@l = 'Error' and Elapsed != 2")]
    [InlineData("Elapsed = 100000")]
    public async Task A_filter_is_counted_newest_first_and_no_frame_shows_a_bar_that_changes(string filter)
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var t0 = Start();
        await SeedAsync(factory.Services.GetRequiredService<StorageEngine>(), t0);

        Func<int, bool> matches = filter switch
        {
            "Elapsed >= 100"                          => static i => i >= 100,
            "Elapsed < 35 or Elapsed > 200"           => static i => i < 35 || i > 200,
            "@service = 'checkout' and Elapsed >= 7"  => static i => i % 3 == 0 && i >= 7,
            "@l = 'Error' and Elapsed != 2"           => static i => LevelOf(i) == LogLevel.Error && i != 2,
            _                                         => static _ => false,
        };

        // The window ends on a bucket's first instant, so the axis has one bucket more than the
        // two hours hold: twenty-five, read three at a time.
        var sse = await TestHelpers.CaptureSseAsync(client, Url(filter, t0, t0.AddHours(2)));

        Assert.Equal(HttpStatusCode.OK, sse.Status);
        Assert.Equal("done", sse.Terminal);
        Assert.Equal(1, sse.TerminalCount);
        Assert.Equal(9, sse.Rows.Count);

        long[] buckets = BucketsOf(sse.Rows[^1]);
        Assert.Equal(25, buckets.Length);
        Assert.Equal(t0.ToUnixTimeMilliseconds(), buckets[0]);
        for (int b = 1; b < buckets.Length; b++) Assert.Equal(BucketSeconds * 1000L, buckets[b] - buckets[b - 1]);

        var expected = Expected(t0, buckets[0], buckets.Length, matches);
        AssertAnswer(expected, sse.Rows[^1]);
        Assert.Equal(buckets[0], sse.Rows[^1].GetProperty("countedFrom").GetInt64());

        int counted = buckets.Length;
        foreach (var frame in sse.Rows)
        {
            Assert.Equal(BucketSeconds, frame.GetProperty("bucketSeconds").GetInt32());
            Assert.Equal(buckets, BucketsOf(frame));
            Assert.False(frame.TryGetProperty("partial", out _));

            int lo = Array.IndexOf(buckets, frame.GetProperty("countedFrom").GetInt64());
            Assert.True(lo >= 0 && lo < counted, $"countedFrom moved from bucket {counted} to {lo}");
            counted = lo;

            // From `countedFrom` on, the bars are the ones the answer has; before it there are none.
            long total = 0;
            var levels = LevelsOf(frame);
            foreach (var (level, points) in levels)
            {
                Assert.Equal(expected[level].AsSpan(lo).ToArray(), points.AsSpan(lo).ToArray());
                Assert.All(points.AsSpan(0, lo).ToArray(), static n => Assert.Equal(0, n));
                total += points.Sum();
            }
            Assert.Equal(total, frame.GetProperty("total").GetInt64());
        }
        Assert.Equal(0, counted);
    }

    /// <summary>
    /// The window's own ends bound the count, not the buckets they fall in — the same whether the
    /// events are searched (the first filter) or their headers counted (none at all).
    /// </summary>
    [Theory]
    [InlineData("Elapsed >= 0", 10)]   // nineteen buckets, two to a slice
    [InlineData(null, 1)]
    public async Task A_window_that_starts_and_ends_inside_a_bucket_counts_only_what_is_inside_it(string? filter, int frames)
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var t0 = Start();
        await SeedAsync(factory.Services.GetRequiredService<StorageEngine>(), t0);

        // Events 21…200 are inside: 20 is half a minute before `from`, 201 half a minute after `to`.
        DateTimeOffset from = t0.AddSeconds(20 * StepSeconds + 1), to = t0.AddSeconds(200 * StepSeconds);
        var sse = await TestHelpers.CaptureSseAsync(client, Url(filter, from, to));

        Assert.Equal("done", sse.Terminal);
        Assert.Equal(frames, sse.Rows.Count);
        long[] buckets = BucketsOf(sse.Rows[^1]);
        Assert.Equal(t0.AddSeconds(600).ToUnixTimeMilliseconds(), buckets[0]);   // the bucket `from` is in
        AssertAnswer(Expected(t0, buckets[0], buckets.Length, static i => i is >= 21 and <= 200), sse.Rows[^1]);
        Assert.Equal(180, sse.Rows[^1].GetProperty("total").GetInt64());
    }

    // ── A filter the headers answer: one frame, the same count ───────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("@l = 'Error'")]
    [InlineData("@l in ['Error', 'Warning']")]
    [InlineData("@service = 'checkout'")]
    [InlineData("@l = 'Debug' and @service = 'billing'")]
    [InlineData("@l = 'Error' and @l = 'Warning'")]
    [InlineData("@l = 'Fatal'")]
    public async Task A_filter_of_levels_and_a_service_is_one_frame_and_the_same_count(string? filter)
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var t0 = Start();
        await SeedAsync(factory.Services.GetRequiredService<StorageEngine>(), t0);

        Func<int, bool> matches = filter switch
        {
            null                                     => static _ => true,
            "@l = 'Error'"                           => static i => LevelOf(i) == LogLevel.Error,
            "@l in ['Error', 'Warning']"             => static i => LevelOf(i) is LogLevel.Error or LogLevel.Warning,
            "@service = 'checkout'"                  => static i => i % 3 == 0,
            "@l = 'Debug' and @service = 'billing'"  => static i => LevelOf(i) == LogLevel.Debug && i % 3 != 0,
            _                                        => static _ => false,
        };

        var sse = await TestHelpers.CaptureSseAsync(client, Url(filter, t0, t0.AddHours(2)));

        Assert.Equal(HttpStatusCode.OK, sse.Status);
        Assert.Equal("done", sse.Terminal);
        var frame = Assert.Single(sse.Rows);

        long[] buckets = BucketsOf(frame);
        Assert.Equal(25, buckets.Length);
        Assert.Equal(buckets[0], frame.GetProperty("countedFrom").GetInt64());
        Assert.False(frame.TryGetProperty("partial", out _));
        AssertAnswer(Expected(t0, buckets[0], buckets.Length, matches), frame);
    }

    /// <summary>With no window and no bucket: the last day, in about a hundred and twenty columns.</summary>
    [Fact]
    public async Task The_window_defaults_to_the_last_day_and_the_bucket_to_what_fits_a_chart()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var t0 = Start();
        await SeedAsync(factory.Services.GetRequiredService<StorageEngine>(), t0);

        var before = DateTimeOffset.UtcNow;
        var sse    = await TestHelpers.CaptureSseAsync(client, "/api/events/counts/stream");
        var after  = DateTimeOffset.UtcNow;

        var frame = Assert.Single(sse.Rows);
        int  seconds  = frame.GetProperty("bucketSeconds").GetInt32();
        long[] buckets = BucketsOf(frame);
        Assert.InRange(buckets.Length, 60, 200);
        Assert.InRange(buckets[0], before.AddDays(-1).ToUnixTimeMilliseconds() - seconds * 1000L, after.AddDays(-1).ToUnixTimeMilliseconds());
        Assert.InRange(buckets[^1], before.ToUnixTimeMilliseconds() - seconds * 1000L, after.ToUnixTimeMilliseconds());
        Assert.Equal(Events, frame.GetProperty("total").GetInt64());
    }

    // ── Refused before the stream opens ─────────────────────────────────────────

    [Theory]
    [InlineData("filter=" + "Elapsed%20%3E",                          "filter")]
    [InlineData("filter=select%20count(*)",                            "aggregation")]
    [InlineData("from=yesterday",                                      "'from'")]
    [InlineData("to=soon",                                             "'to'")]
    [InlineData("from=2026-07-30T00:00:00Z&to=2026-07-29T00:00:00Z",   "later than")]
    public async Task What_cannot_be_asked_is_a_400_with_the_reason(string query, string says)
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/events/counts/stream?" + query);
        string body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(says, body, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>One search slot, and a queue wait short enough for a refusal to come back within the test.</summary>
    private sealed class OneSlotFactory : AmetoWebAppFactory
    {
        protected override QueryOptions ConfiguredQuery => new() { MaxConcurrent = 1, QueueWait = TimeSpan.FromMilliseconds(150) };
    }

    /// <summary>
    /// A count under a filter is a search of the window and takes a slot like one. A count the
    /// headers answer is the poll <c>/api/events/counts</c> is, and takes one only past the same
    /// seven days.
    /// </summary>
    [Fact]
    public async Task A_scan_takes_a_search_slot_and_a_header_count_only_over_a_wide_window()
    {
        using var factory = new OneSlotFactory();
        var client = factory.CreateClient();
        var t0 = Start();
        await SeedAsync(factory.Services.GetRequiredService<StorageEngine>(), t0);

        var guard = factory.Services.GetRequiredService<QueryGuard>();
        var held  = await guard.TryEnterAsync(default, out _);
        Assert.NotNull(held);
        try
        {
            using var scan = await client.GetAsync(Url("Elapsed >= 100", t0, t0.AddHours(2)));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, scan.StatusCode);
            Assert.Contains("Too many searches", await scan.Content.ReadAsStringAsync());
            Assert.Equal(TimeSpan.FromSeconds(5), scan.Headers.RetryAfter?.Delta);

            using var wide = await client.GetAsync(Url("@l = 'Error'", t0.AddDays(-30), t0.AddHours(2), bucket: 43_200));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, wide.StatusCode);

            var narrow = await TestHelpers.CaptureSseAsync(client, Url("@l = 'Error'", t0, t0.AddHours(2)));
            Assert.Equal("done", narrow.Terminal);
            Assert.Equal(Events / 4, Assert.Single(narrow.Rows).GetProperty("total").GetInt64());
        }
        finally { held.Value.Dispose(); }

        // The slot back, the scan is answered, and it gave its slot back in turn.
        for (int round = 0; round < 2; round++)
        {
            var answered = await TestHelpers.CaptureSseAsync(client, Url("Elapsed >= 100", t0, t0.AddHours(2)));
            Assert.Equal("done", answered.Terminal);
            Assert.Equal(Events - 100, answered.Rows[^1].GetProperty("total").GetInt64());
        }
    }

    /// <summary>Four search slots, so two for counts; the same short queue wait.</summary>
    private sealed class FourSlotFactory : AmetoWebAppFactory
    {
        protected override QueryOptions ConfiguredQuery => new() { MaxConcurrent = 4, QueueWait = TimeSpan.FromMilliseconds(150) };
    }

    /// <summary>
    /// The page starts a count beside every search, and a count holds its slot for far longer.
    /// Counts under a filter hold at most half of the slots between them, so with free slots
    /// left a third count is refused and the search it would have kept waiting is answered.
    /// </summary>
    [Fact]
    public async Task Counts_under_a_filter_hold_half_of_the_slots_and_leave_the_rest_to_searches()
    {
        using var factory = new FourSlotFactory();
        var client = factory.CreateClient();
        var t0 = Start();
        await SeedAsync(factory.Services.GetRequiredService<StorageEngine>(), t0);

        var guard = factory.Services.GetRequiredService<QueryGuard>();
        Assert.True(guard.TryEnterCountNow(out var first));
        Assert.True(guard.TryEnterCountNow(out var second));
        try
        {
            // Two of the four slots are free, and the third count is refused all the same.
            using var third = await client.GetAsync(Url("Elapsed >= 100", t0, t0.AddHours(2)));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, third.StatusCode);
            Assert.Contains("Too many searches", await third.Content.ReadAsStringAsync());
            Assert.Equal(TimeSpan.FromSeconds(5), third.Headers.RetryAfter?.Delta);

            // A search is not: the half that counts cannot hold is its.
            var list = await TestHelpers.CaptureSseAsync(client,
                $"/api/events?from={Iso(t0)}&to={Iso(t0.AddHours(2))}&count=10&filter={Uri.EscapeDataString("Elapsed >= 100")}");
            Assert.Equal(HttpStatusCode.OK, list.Status);
            Assert.Equal(10, list.Rows.Count);

            // Nor is a count the headers answer, at any width: it is no search of the window.
            var narrow = await TestHelpers.CaptureSseAsync(client, Url("@l = 'Error'", t0, t0.AddHours(2)));
            Assert.Equal("done", narrow.Terminal);
            var wide = await TestHelpers.CaptureSseAsync(client, Url("@l = 'Error'", t0.AddDays(-30), t0.AddHours(2), bucket: 43_200));
            Assert.Equal("done", wide.Terminal);
        }
        finally { first.Dispose(); }

        // One count slot back: counts are answered again, one after another — each gives its own
        // back — while the other is still held.
        try
        {
            for (int round = 0; round < 3; round++)
            {
                var answered = await TestHelpers.CaptureSseAsync(client, Url("Elapsed >= 100", t0, t0.AddHours(2)));
                Assert.Equal("done", answered.Terminal);
                Assert.Equal(Events - 100, answered.Rows[^1].GetProperty("total").GetInt64());
            }
        }
        finally { second.Dispose(); }
    }

    /// <summary>Two slots, one for counts, and a queue wait long enough to be seen waiting in.</summary>
    private sealed class PatientFactory : AmetoWebAppFactory
    {
        protected override QueryOptions ConfiguredQuery => new() { MaxConcurrent = 2, QueueWait = TimeSpan.FromSeconds(20) };
    }

    /// <summary>
    /// A count that finds the count slots taken queues as a search does — the page's last count
    /// is still winding down when its next one arrives — and takes the slot that frees. One that
    /// leaves the queue leaves nothing in it.
    /// </summary>
    [Fact]
    public async Task A_count_queues_for_a_count_slot_and_takes_the_one_that_frees()
    {
        using var factory = new PatientFactory();
        var client = factory.CreateClient();
        var t0 = Start();
        await SeedAsync(factory.Services.GetRequiredService<StorageEngine>(), t0);

        var guard = factory.Services.GetRequiredService<QueryGuard>();
        Assert.True(guard.TryEnterCountNow(out var held));
        try
        {
            // A caller that gives up while it queues.
            using var gone = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => client.GetAsync(Url("Elapsed >= 100", t0, t0.AddHours(2)), gone.Token));

            var waiting = TestHelpers.CaptureSseAsync(client, Url("Elapsed >= 100", t0, t0.AddHours(2)));
            await Task.Delay(300);
            Assert.False(waiting.IsCompleted, "no count slot was free yet");

            held.Dispose();
            held = default;
            var sse = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("done", sse.Terminal);
            Assert.Equal(Events - 100, sse.Rows[^1].GetProperty("total").GetInt64());
        }
        finally { held.Dispose(); }

        // Both slots are back: a count and a search side by side, twice over.
        for (int round = 0; round < 2; round++)
        {
            Assert.True(guard.TryEnterCountNow(out var count));
            var search = await guard.TryEnterAsync(TimeSpan.FromMilliseconds(50), default, out _);
            Assert.NotNull(search);
            search.Value.Dispose();
            count.Dispose();
        }
    }

    [Fact]
    public async Task A_closed_log_store_is_refused_before_the_stream_opens()
    {
        using var factory = new AmetoWebAppFactory();
        var client  = factory.CreateClient();
        var storage = factory.Services.GetRequiredService<StorageEngine>();
        var t0 = Start();
        await SeedAsync(storage, t0);

        await storage.DisposeAsync();   // the store closes; the host is not stopping
        Assert.Equal(QueryAvailability.Closed, storage.Availability);

        foreach (string? filter in new[] { null, "Elapsed >= 100" })
        {
            using var closed = await client.GetAsync(Url(filter, t0, t0.AddHours(2)));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, closed.StatusCode);
            Assert.Contains("log store has shut down", await closed.Content.ReadAsStringAsync());
        }
    }

    /// <summary>
    /// The count that queued through the close: it passed the check made before the queue — the
    /// store was open — and waited; the store closed; a slot freed. It is refused after the queue
    /// rather than opening a stream over a closed store. Both queues: a scan's, for a count slot,
    /// and a wide header count's, for a search slot. The seam is the guard's own entry, so the
    /// request is known to be past the first check, not merely sent.
    /// </summary>
    [Theory]
    [InlineData("Elapsed >= 100", 0)]
    [InlineData("@l = 'Error'", 30)]
    public async Task A_count_queued_while_the_store_closes_is_refused_after_the_queue(string filter, int daysBack)
    {
        using var factory = new PatientFactory();
        var client  = factory.CreateClient();
        var storage = factory.Services.GetRequiredService<StorageEngine>();
        var guard   = factory.Services.GetRequiredService<QueryGuard>();
        var t0 = Start();
        await SeedAsync(storage, t0);

        Assert.True(guard.TryEnterCountNow(out var count));      // the one count slot, and a search slot with it
        var other = await guard.TryEnterAsync(default, out _);   // and the other search slot
        Assert.NotNull(other);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        guard._onEnteringForTest = () => queued.TrySetResult();

        var asked = client.GetAsync(
            Url(filter, t0.AddDays(-daysBack), t0.AddHours(2), bucket: daysBack > 0 ? 43_200 : BucketSeconds),
            HttpCompletionOption.ResponseHeadersRead);
        await queued.Task.WaitAsync(TimeSpan.FromSeconds(60));   // past the pre-queue check, waiting
        guard._onEnteringForTest = null;

        await storage.DisposeAsync();
        count.Dispose();
        other.Value.Dispose();

        using var res = await asked.WaitAsync(TimeSpan.FromSeconds(60));
        string body = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == HttpStatusCode.ServiceUnavailable, $"{(int)res.StatusCode} — {body}");
        Assert.Contains("log store has shut down", body);
    }

    // ── A count its budget stops ────────────────────────────────────────────────

    /// <summary>
    /// A store that answers <see cref="Whole"/> windows — an Error event at the first instant of
    /// every minute asked for — and then reads on until it is stopped, quietly or by throwing,
    /// the two ways the real executor ends on a cancelled token.
    /// </summary>
    public sealed class StallingScan : IQueryExecutor
    {
        public int  Whole  { get; set; }
        public bool Throws { get; set; }

        private int _asked;
        public  int Asked => Volatile.Read(ref _asked);

        public async IAsyncEnumerable<LogEvent> ExecuteAsync(
            QueryRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (request.Count != int.MaxValue) yield break;   // not the count: nothing else in the host is answered

            if (Interlocked.Increment(ref _asked) > Whole)
            {
                // Half a window first, so a count that kept what it had read would show it.
                yield return At(request.FromUtc!.Value);
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) when (!Throws) { }
                yield break;
            }

            long minute = TimeSpan.TicksPerMinute;
            for (long t = (request.FromUtc!.Value.UtcTicks + minute - 1) / minute * minute; t <= request.ToUtc!.Value.UtcTicks; t += minute)
                yield return At(new DateTimeOffset(t, TimeSpan.Zero));
        }

        private static LogEvent At(DateTimeOffset t) => new()
        {
            Id              = new EventId(0u, 1u),
            Timestamp       = t,
            Level           = LogLevel.Error,
            MessageTemplate = "scripted",
        };
    }

    private sealed class StallingFactory(StallingScan scan) : AmetoWebAppFactory
    {
        // Long enough that the windows answered whole are all in before it fires: they are loops
        // over memory. Short enough to wait out twice a test.
        protected override QueryOptions ConfiguredQuery => new() { Timeout = TimeSpan.FromSeconds(3) };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services => services.AddSingleton<IQueryExecutor>(scan));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_count_its_budget_stops_ends_with_what_it_had_and_says_how_far_it_got(bool throws)
    {
        var scan = new StallingScan { Whole = 4, Throws = throws };
        using var factory = new StallingFactory(scan);
        var client = factory.CreateClient();

        // Two hours in five-minute buckets, as above: twenty-five buckets, three to a slice.
        var t0  = Start();
        var sse = await TestHelpers.CaptureSseAsync(client, Url("Elapsed >= 100", t0, t0.AddHours(2)));

        Assert.Equal(HttpStatusCode.OK, sse.Status);
        Assert.Equal("done", sse.Terminal);
        Assert.Equal(1, sse.TerminalCount);
        Assert.Equal(5, scan.Asked);

        // Four frames as the slices came in, and the same count once more with the reason.
        Assert.Equal(5, sse.Rows.Count);
        for (int f = 0; f < 4; f++) Assert.False(sse.Rows[f].TryGetProperty("partial", out _));
        var last = sse.Rows[^1];
        Assert.Contains("3s budget", last.GetProperty("partial").GetString());

        long[] buckets = BucketsOf(last);
        Assert.Equal(buckets[13], last.GetProperty("countedFrom").GetInt64());   // slices 22-24, 19-21, 16-18, 13-15
        Assert.Equal(sse.Rows[3].GetProperty("total").GetInt64(), last.GetProperty("total").GetInt64());

        // An event a minute from the fourteenth bucket to the window's last instant, and not the
        // one the stopped slice had read: buckets 13…23 whole, and the instant `to` in the last.
        long[] points = Assert.Single(LevelsOf(last)).Value;
        Assert.All(points.AsSpan(0, 13).ToArray(), static n => Assert.Equal(0, n));
        Assert.All(points.AsSpan(13, 11).ToArray(), static n => Assert.Equal(5, n));
        Assert.Equal(1, points[24]);
        Assert.Equal(56, last.GetProperty("total").GetInt64());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_count_stopped_before_its_first_slice_has_nothing_to_show_and_says_why(bool throws)
    {
        var scan = new StallingScan { Whole = 0, Throws = throws };
        using var factory = new StallingFactory(scan);
        var client = factory.CreateClient();

        var t0  = Start();
        var sse = await TestHelpers.CaptureSseAsync(client, Url("Elapsed >= 100", t0, t0.AddHours(2)));

        Assert.Equal(HttpStatusCode.OK, sse.Status);
        Assert.Empty(sse.Rows);
        Assert.Equal("query-error", sse.Terminal);
        Assert.Equal(1, sse.TerminalCount);
        Assert.Contains("3s budget", sse.Error);

        // The slot it held is free again: the next count is answered.
        scan.Whole = int.MaxValue;
        var next = await TestHelpers.CaptureSseAsync(client, Url("Elapsed >= 100", t0, t0.AddHours(2)));
        Assert.Equal("done", next.Terminal);
        Assert.Equal(9, next.Rows.Count);
    }

    // ── A reader that does not take what it is sent ──────────────────────────────

    /// <summary>
    /// A response body whose first <paramref name="lost"/> writes never finish: a reader that has
    /// stopped taking what it is sent, for that long.
    /// </summary>
    private sealed class SlowBody(Stream inner, int lost) : Stream
    {
        private int _lost = lost;

        public override bool CanRead  => false;
        public override bool CanSeek  => false;
        public override bool CanWrite => true;
        public override long Length   => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override int  Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin)       => throw new NotSupportedException();
        public override void SetLength(long value)                      => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (Interlocked.Decrement(ref _lost) >= 0) await Task.Delay(Timeout.Infinite, ct);
            await inner.WriteAsync(buffer, ct);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    }

    /// <summary>
    /// Two search slots, a two-second budget, and a body that loses its first frame for a request
    /// that asks for it with <c>slow=1</c>.
    /// </summary>
    private sealed class SlowReaderFactory : AmetoWebAppFactory
    {
        protected override QueryOptions ConfiguredQuery => new() { MaxConcurrent = 2, Timeout = TimeSpan.FromSeconds(2) };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(static services => services.AddSingleton<IStartupFilter>(new SlowBodies()));
        }

        private sealed class SlowBodies : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use(static (ctx, rest) =>
                {
                    if (ctx.Request.Query.ContainsKey("slow")) ctx.Response.Body = new SlowBody(ctx.Response.Body, lost: 1);
                    return rest(ctx);
                });
                next(app);
            };
        }
    }

    /// <summary>
    /// The frames are sent under the count's budget, as the rows of a search are: the time a
    /// reader takes to accept one is the request's time. A count whose first frame is not taken
    /// ends when the budget does — with what it had counted, where it is a scan — and its slots
    /// are free for the next request.
    /// </summary>
    [Theory]
    [InlineData("Elapsed >= 100", 0, "done")]          // a scan: the count slot and a search slot
    [InlineData("@l = 'Error'", 30, "query-error")]    // the headers, over a window wide enough to take a slot
    public async Task A_frame_the_reader_does_not_take_is_waited_for_no_longer_than_the_budget(string filter, int daysBack, string ends)
    {
        using var factory = new SlowReaderFactory();
        var client = factory.CreateClient();
        var t0 = Start();
        await SeedAsync(factory.Services.GetRequiredService<StorageEngine>(), t0);
        var guard = factory.Services.GetRequiredService<QueryGuard>();

        string url = Url(filter, t0.AddDays(-daysBack), t0.AddHours(2), bucket: daysBack > 0 ? 43_200 : BucketSeconds);
        var sse = await TestHelpers.CaptureSseAsync(client, url + "&slow=1").WaitAsync(Patience);

        Assert.Equal(HttpStatusCode.OK, sse.Status);
        Assert.Equal(ends, sse.Terminal);
        Assert.Equal(1, sse.TerminalCount);
        if (ends == "done")
        {
            // The slice whose frame was lost is counted all the same, and said to be as far as the count got.
            var last = sse.Rows[^1];
            Assert.Contains("2s budget", last.GetProperty("partial").GetString());
            long[] buckets = BucketsOf(last);
            Assert.Equal(buckets[22], last.GetProperty("countedFrom").GetInt64());   // twenty-five buckets, three to a slice
            Assert.True(last.GetProperty("total").GetInt64() > 0);
        }
        else
        {
            Assert.Empty(sse.Rows);
            Assert.Contains("2s budget", sse.Error);
        }

        // Every slot is back: two searches and a count side by side.
        var first  = await guard.TryEnterAsync(TimeSpan.FromMilliseconds(50), default, out _);
        var second = await guard.TryEnterAsync(TimeSpan.FromMilliseconds(50), default, out _);
        Assert.NotNull(first);
        Assert.NotNull(second);
        second.Value.Dispose();
        Assert.True(guard.TryEnterCountNow(out var count));
        count.Dispose();
        first.Value.Dispose();

        // And a reader that takes its frames is answered whole.
        var whole = await TestHelpers.CaptureSseAsync(client, url);
        Assert.Equal("done", whole.Terminal);
        Assert.False(whole.Rows[^1].TryGetProperty("partial", out _));
    }

    /// <summary>A long budget, and the scripted store: a count that only its reader's leaving can end.</summary>
    private sealed class UnhurriedStallingFactory(StallingScan scan) : AmetoWebAppFactory
    {
        protected override QueryOptions ConfiguredQuery => new() { MaxConcurrent = 2, Timeout = TimeSpan.FromMinutes(10) };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services => services.AddSingleton<IQueryExecutor>(scan));
        }
    }

    /// <summary>A reader that leaves while a slice is being read ends the read, and both slots come back.</summary>
    [Fact]
    public async Task A_reader_that_leaves_in_the_middle_of_a_count_gives_its_slots_back()
    {
        var scan = new StallingScan { Whole = 1 };
        using var factory = new UnhurriedStallingFactory(scan);
        var client = factory.CreateClient();
        var guard  = factory.Services.GetRequiredService<QueryGuard>();
        var t0     = Start();

        using (var leaving = new CancellationTokenSource())
        {
            using var response = await client.GetAsync(
                Url("Elapsed >= 100", t0, t0.AddHours(2)), HttpCompletionOption.ResponseHeadersRead, leaving.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            // The first slice is in, the second is being read and will not end by itself.
            var deadline = DateTime.UtcNow + Patience;
            while (scan.Asked < 2 && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.Equal(2, scan.Asked);
            Assert.False(guard.TryEnterCountNow(out _), "the count holds the one count slot");

            leaving.Cancel();
        }

        // Its slots come back once the read has noticed: a count and two searches side by side.
        var until = DateTime.UtcNow + Patience;
        QueryGuard.Lease count;
        while (!guard.TryEnterCountNow(out count))
        {
            Assert.True(DateTime.UtcNow < until, "the count slot never came back");
            await Task.Delay(20);
        }
        var search = await guard.TryEnterAsync(TimeSpan.FromSeconds(5), default, out _);
        Assert.NotNull(search);
        search.Value.Dispose();
        count.Dispose();
        Assert.Equal(2, scan.Asked);
    }

    // ── The ends of what a window can be ─────────────────────────────────────────

    /// <summary>
    /// A window may end at the last date there is — an "open end" some clients send — and begin
    /// at the first: the axis is then some hundred and fifty columns, and the count is the count.
    /// </summary>
    [Theory]
    [InlineData("Elapsed >= 100", false)]
    [InlineData("Elapsed >= 100", true)]
    [InlineData(null, false)]
    [InlineData(null, true)]
    public async Task A_window_as_wide_as_dates_go_is_counted_like_any_other(string? filter, bool fromTheFirstDate)
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var t0 = Start();
        await SeedAsync(factory.Services.GetRequiredService<StorageEngine>(), t0);

        var from = fromTheFirstDate ? DateTimeOffset.MinValue : t0;
        var sse  = await TestHelpers.CaptureSseAsync(client, Url(filter, from, DateTimeOffset.MaxValue, bucket: null));

        Assert.Equal(HttpStatusCode.OK, sse.Status);
        Assert.Equal("done", sse.Terminal);
        var last = sse.Rows[^1];
        Assert.Equal(filter is null ? Events : Events - 100, last.GetProperty("total").GetInt64());
        Assert.InRange(BucketsOf(last).Length, 100, 200);
        Assert.True(last.GetProperty("bucketSeconds").GetInt32() > 0);

        // The count the headers give for the same window, as a plain answer.
        using var plain = await client.GetAsync(
            $"/api/events/counts?from={Iso(from)}&to={Iso(DateTimeOffset.MaxValue)}");
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
    }

    /// <summary>
    /// The last day there is, by the hour: its last bucket ends exactly one second past the last
    /// date — the first edge that is not one.
    /// </summary>
    [Fact]
    public async Task A_window_whose_last_bucket_ends_where_dates_do_is_counted()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();

        var from = new DateTimeOffset(9999, 12, 31, 0, 0, 0, TimeSpan.Zero);
        var sse  = await TestHelpers.CaptureSseAsync(client, Url("Elapsed >= 100", from, DateTimeOffset.MaxValue, bucket: 3600));

        Assert.Equal("done", sse.Terminal);
        var last = sse.Rows[^1];
        Assert.Equal(24, BucketsOf(last).Length);
        Assert.Equal(0, last.GetProperty("total").GetInt64());
    }

    /// <summary>
    /// A bucket narrower than a chart can draw for its window — more than two thousand columns —
    /// becomes the width a request that names none gets.
    /// </summary>
    [Theory]
    [InlineData("Elapsed >= 100")]
    [InlineData(null)]
    public async Task A_bucket_too_narrow_for_its_window_is_widened(string? filter)
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var t0 = Start();
        await SeedAsync(factory.Services.GetRequiredService<StorageEngine>(), t0);

        // Two hours in seconds would be 7 201 columns.
        var sse  = await TestHelpers.CaptureSseAsync(client, Url(filter, t0, t0.AddHours(2), bucket: 1));
        var last = sse.Rows[^1];

        Assert.Equal("done", sse.Terminal);
        Assert.Equal(60, last.GetProperty("bucketSeconds").GetInt32());
        Assert.Equal(121, BucketsOf(last).Length);
        Assert.Equal(filter is null ? Events : Events - 100, last.GetProperty("total").GetInt64());
    }
}
