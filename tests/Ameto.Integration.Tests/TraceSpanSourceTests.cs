using System.Buffers;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Server;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>from spans</c> over the trace store itself, both tiers: a filter finds there what it finds in a list of the same spans,
/// a page at a time, and what could not be read is said.
/// </summary>
public sealed class TraceSpanSourceTests : IDisposable
{
    private const long Ms = 1_000_000L;

    private static readonly DateTimeOffset Base     = new(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly long           BaseNano = Base.ToUnixTimeMilliseconds() * Ms;

    private readonly string                   _dir = Path.Combine(Path.GetTempPath(), "ameto-spansource-" + Guid.NewGuid().ToString("N"));
    private readonly List<TraceStorageEngine> _engines = [];

    public TraceSpanSourceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var e in _engines) e.Dispose();
        TestDataDirectory.Delete(_dir);
    }

    private TraceStorageEngine Engine(string name)
    {
        var e = new TraceStorageEngine(Path.Combine(_dir, name), NullLogger<TraceStorageEngine>.Instance);
        _engines.Add(e);
        e.LoadColdSegments();   // until it has, a trace read by its id is said to be a part
        return e;
    }

    private static void Flush(TraceStorageEngine e)
    {
        e.FlushHotTier();
        e.WaitForFlushForTest();
    }

    // ── The corpus ────────────────────────────────────────────────────────────

    private static readonly string[] Services = ["shop", "Shop", "pay", "", "stock"];

    /// <summary>A span of every kind there is, some at one instant, their durations not whole milliseconds.</summary>
    private static SpanIngestItem Item(int i)
    {
        var random = new Random(i);
        var buffer = new ArrayBufferWriter<byte>();
        var w      = new MessagePackWriter(buffer);
        int left   = i % 7 == 0 ? 0 : 3;
        w.WriteMapHeader(left);
        if (left > 0)
        {
            w.Write("http.route");       w.Write("/r" + i % 13);
            w.Write("http.status_code"); if (i % 3 == 0) w.Write("500"); else w.Write(200 + i % 5);
            w.Write("cache.hit");        w.Write(i % 2 == 0);
        }
        w.Flush();
        return new SpanIngestItem
        {
            TraceId = new TraceId(0xA0, (ulong)(i / 5 + 1)), SpanId = new SpanId((ulong)(i + 1)),
            ParentSpanId      = i % 5 == 0 ? default : new SpanId((ulong)(i / 5 * 5 + 1)),
            StartTimeUnixNano = BaseNano + i / 3 * 7 * Ms / 2 + (i % 3 == 0 ? 137 : 0),
            DurationNanos     = i % 11 == 0 ? 500 * Ms : random.NextInt64(2_000 * Ms),
            Name = i % 4 == 0 ? "GET /r" + i % 13 : "db.query", ServiceName = Services[i % Services.Length],
            Kind = (SpanKind)(i % 6), Status = (SpanStatusCode)(i % 3), AttributesBytes = buffer.WrittenSpan.ToArray(),
        };
    }

    private static SpanEvent Row(SpanIngestItem s) => TraceSpanSource.RowOf(new SpanRecord
    {
        TraceId = s.TraceId, SpanId = s.SpanId, ParentSpanId = s.ParentSpanId, StartTimeUnixNano = s.StartTimeUnixNano,
        DurationNanos = s.DurationNanos, Name = s.Name, ServiceName = s.ServiceName, Kind = s.Kind, Status = s.Status,
        AttributesBytes = s.AttributesBytes,
    }, new SpanEvent());

    /// <summary>The attributes <see cref="Text"/> reads.</summary>
    private static readonly string[] OfText = ["http.route", "http.status_code"];

    private static string Text(SpanEvent s) =>
        $"{s.TraceIdLo}/{s.SpanId}<{s.ParentSpanId} {s.Timestamp.UtcTicks} {s.DurationNanos} {s.MessageTemplate} {s.ServiceName} {s.Status} {s.Kind} " +
        $"{FilterEvaluator.ReadProperty(s, OfText[0])} {FilterEvaluator.ReadProperty(s, OfText[1])}";

    private static CompiledFilter Filter(string? where)
    {
        string? text = where is null ? null : AggregationParser.ParseStatement("from spans where " + where).FilterText;
        return FilterScan.PrepareAsync(null!, text, null, null, source: QuerySource.Spans).GetAwaiter().GetResult().Filter;   // no subquery: nothing is asked
    }

    private static async Task<(List<SpanEvent> Spans, string? Partial)> ScanAsync(
        ITraceProvider store, string? where, DateTimeOffset? from = null, DateTimeOffset? to = null, int count = int.MaxValue,
        int page = TraceSpanSource.PageSpans, IReadOnlyCollection<string>? reads = null, CancellationToken ct = default)
    {
        var report = new SpanScanReport();
        var spans  = new List<SpanEvent>();
        await foreach (var span in new TraceSpanSource(store, page).ScanAsync(Filter(where), reads, from, to, count, report, ct)) spans.Add(span);
        return (spans, report.PartialReason);
    }

    // ── A filter finds what it finds ──────────────────────────────────────────

    public static TheoryData<string?> Filters =>
    [
        null,
        "@service = 'shop'",
        "@service = 'SHOP' and @status = 'error'",
        "@service = 'nobody'",
        "@service in ['SHOP', 'pay']",
        "@service in ['stock', 'nobody', 'shop'] and @status = 'Ok'",
        "@service in ['nobody']",
        "@service in ['', 'pay']",
        "not (@service in ['shop', 'pay'])",
        "@service in ['shop', 'pay'] and @service in ['pay', 'stock']",
        "@status = 'Ok'",
        "@status = 'Broken'",
        "@duration = 500",
        "@duration > 500",
        "@duration >= 500 and @duration < 1200.25",
        "@parent = null",
        "@parent = null and @service = 'stock' and @duration > 100",
        "not has(@parent) and @status != 'Ok'",
        "@name = 'DB.QUERY' and @kind = 'Client'",
        "@name like 'GET /r1%'",
        "http.route = '/r3'",
        "http.status_code = 500",
        "http.status_code >= 203",
        "cache.hit = true and @status = 'Error'",
        "http.route = '/r3' or @status = 'Error'",
        "not (@service = 'shop')",
        "has(http.route) and not has(@service)",
        "query",
        "@tr = '00000000000000a00000000000000007'",
        "@tr = '00000000000000A00000000000000007' and @parent != null",
        "@tr = '00000000000000a0000000000000ffff'",
        "@tr in ['00000000000000a00000000000000007', '00000000000000a00000000000000009']",
        "@sp = '0000000000000010'",
        "@t >= '2026-09-01T12:00:00.4Z' and @t < '2026-09-01T12:00:00.9Z'",
        "@t < '2026-09-01T12:00:00.0035Z'",
        "@t = '2026-09-01T12:00:00.0000001Z'",
    ];

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task The_store_finds_what_the_filter_does(string? where)
    {
        const int Count = 1_500;
        var e     = Engine("all");
        var items = Enumerable.Range(0, Count).Select(Item).ToArray();
        // One segment, a second one over the same time, and the rest unflushed.
        foreach (var item in items.Where(static (_, i) => i % 3 == 0)) e.WriteSpan(item);
        Flush(e);
        foreach (var item in items.Where(static (_, i) => i % 3 == 1)) e.WriteSpan(item);
        Flush(e);
        foreach (var item in items.Where(static (_, i) => i % 3 == 2)) e.WriteSpan(item);

        var filter = Filter(where);
        foreach (var (from, to) in new (DateTimeOffset?, DateTimeOffset?)[]
                 {
                     (null, null),
                     (Base.AddMilliseconds(200), Base.AddMilliseconds(1_000)),
                     (Base.AddTicks(1), Base.AddTicks(1)),
                     (Base.AddDays(1), null),
                 })
        {
            var expected = items.Select(Row)
                .Where(s => (from is null || s.Timestamp >= from) && (to is null || s.Timestamp <= to) && filter.Matches(s))
                .Select(Text).Order(StringComparer.Ordinal).ToArray();

            foreach (int page in new[] { 7, 100, TraceSpanSource.PageSpans })
            {
                var (spans, partial) = await ScanAsync(e, where, from, to, page: page);
                Assert.Equal(expected, spans.Select(Text).Order(StringComparer.Ordinal));
                Assert.Null(partial);
                for (int i = 1; i < spans.Count; i++) Assert.True(spans[i].Timestamp <= spans[i - 1].Timestamp, "newest first");
            }
            // For a reader that says what it reads, the same.
            Assert.Equal(expected, (await ScanAsync(e, where, from, to, reads: OfText)).Spans.Select(Text).Order(StringComparer.Ordinal));
        }
        if (where is null) Assert.Equal(Count, (await ScanAsync(e, null)).Spans.Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(250)]
    public async Task It_stops_at_as_many_as_are_asked_for(int count)
    {
        var e = Engine("count");
        for (int i = 0; i < 300; i++) e.WriteSpan(Item(i));
        var all = (await ScanAsync(e, null)).Spans;
        foreach (int page in new[] { 7, 100 })
        {
            // Which of the spans of one instant are the last to get in is not said.
            var some = (await ScanAsync(e, null, count: count, page: page)).Spans;
            Assert.Equal(all[..count].ConvertAll(static s => s.Timestamp), some.ConvertAll(static s => s.Timestamp));
            Assert.Equal(count, some.Select(static s => s.SpanId).Distinct().Count());
        }
    }

    /// <summary>A span out of a file has of its attributes those that are read, and what the filter alone looked at is not among them.</summary>
    [Fact]
    public async Task A_span_comes_with_the_attributes_that_are_read()
    {
        var e = Engine("read");
        for (int i = 0; i < 300; i++) e.WriteSpan(Item(i));
        Flush(e);

        Assert.Equal("http.route", await KeysOf(["http.route", "@name", "@service", "nowhere"]));
        Assert.Equal("cache.hit, http.status_code", await KeysOf(["cache.hit", "http.status_code", "http.status_code"]));
        Assert.Equal("", await KeysOf(["@name", "@duration"]));
        Assert.Equal("", await KeysOf([]));
        Assert.Equal("cache.hit, http.route, http.status_code", await KeysOf(null));
        Assert.Equal("cache.hit, http.route, http.status_code", await KeysOf([.. Enumerable.Range(0, 40).Select(static i => $"key {i}")]));   // too many to tell apart

        async Task<string> KeysOf(string[]? reads)
        {
            var spans = (await ScanAsync(e, "cache.hit = true", reads: reads)).Spans;
            Assert.InRange(spans.Count, 100, 150);
            return Assert.Single(spans.Select(static s => string.Join(", ", s.Properties is { } map ? map.Keys.Order(StringComparer.Ordinal) : [])).Distinct());
        }
    }

    // ── What is not all there ─────────────────────────────────────────────────

    [Fact]
    public async Task More_spans_at_an_instant_than_two_pages_are_said_and_passed()
    {
        var e = Engine("instant");
        SpanIngestItem At(int i, long nano) => new()
        {
            TraceId = new TraceId(1, 1), SpanId = new SpanId((ulong)i + 1), StartTimeUnixNano = nano, DurationNanos = 1, Name = "a", ServiceName = "s",
        };
        for (int i = 0; i < 5; i++)   e.WriteSpan(At(i, BaseNano + i));
        for (int i = 5; i < 105; i++) e.WriteSpan(At(i, BaseNano + 1_000 * Ms));
        for (int i = 105; i < 108; i++) e.WriteSpan(At(i, BaseNano + 2_000 * Ms + i));

        var (spans, partial) = await ScanAsync(e, null, page: 10);
        Assert.Contains("more spans start at one instant", partial);
        Assert.Equal(5, spans.Count(static s => s.SpanId <= 5));   // those below it are here
        Assert.Equal(3, spans.Count(static s => s.SpanId > 105));
        Assert.Equal(spans.Count, spans.Select(static s => s.SpanId).Distinct().Count());
        Assert.InRange(spans.Count, 8 + 10, 8 + 20);

        (spans, partial) = await ScanAsync(e, null);
        Assert.Equal((108, null), (spans.Count, partial));
    }

    /// <summary>The first pages are short, and an instant that does not go into one is read with the longest.</summary>
    [Theory]
    [InlineData(3_000)]    // the first page, twice over, and more
    [InlineData(2 * TraceSpanSource.PageSpans)]
    public async Task An_instant_that_a_short_page_cuts_is_read_whole(int count)
    {
        var e = Engine("crowd");
        for (int i = 0; i < count + 20; i++)
            e.WriteSpan(new SpanIngestItem
            {
                // Some without an id of their own, which are spans all the same.
                TraceId = new TraceId(1, (ulong)(i % 7) + 1), SpanId = new SpanId(i % 10 == 3 ? 0 : (ulong)i + 1), DurationNanos = 1, Name = "a", ServiceName = "s",
                StartTimeUnixNano = BaseNano + (i < 10 ? i : i < count + 10 ? 1_000 * Ms : 2_000 * Ms + i),
            });
        var (spans, partial) = await ScanAsync(e, null);
        Assert.Equal((count + 20, null), (spans.Count, partial));
        var named = spans.Where(static s => s.SpanId != 0).Select(static s => s.SpanId).ToArray();
        Assert.Equal(named.Length, named.Distinct().Count());

        // As many as were asked for are all there is to say about.
        foreach (int some in new[] { 50, 2_000 })
        {
            (spans, partial) = await ScanAsync(e, null, count: some);
            Assert.Equal((some, null), (spans.Count, partial));
        }

        // Past twice the longest page the store has no more of the instant to give: that is said, and what is older is read.
        (spans, partial) = await ScanAsync(e, null, page: 600);
        Assert.Equal(1_200 + 20, spans.Count);
        Assert.Contains("more spans start at one instant", partial);
        Assert.Equal(10, spans.Count(static s => s.Timestamp < Base.AddSeconds(1)));
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_is_said_when_the_query_comes_to_it()
    {
        var e = Engine("faults");
        for (int i = 0; i < 20; i++) e.WriteSpan(Item(i));
        Flush(e);
        var old = Assert.Single(e.ColdSegmentsForTest);
        for (int i = 3_000; i < 3_020; i++) e.WriteSpan(Item(i));

        old.ReadingForTest = static _ => throw new UnauthorizedAccessException("held");
        var (spans, partial) = await ScanAsync(e, null);
        Assert.Equal(20, spans.Count);
        Assert.Contains("could not be opened just now", partial);

        old.ReadingForTest = static _ => throw new InvalidDataException("damaged");
        (spans, partial) = await ScanAsync(e, null);
        Assert.Equal(20, spans.Count);
        Assert.Contains("cannot be read", partial);

        // The newest ten are all here, whatever is the matter with what is older.
        (spans, partial) = await ScanAsync(e, null, count: 10, page: 10);
        Assert.Equal((10, null), (spans.Count, partial));
    }

    /// <summary>A trace asked for by its id says so when a file did not give its spans, and also when no span was found.</summary>
    [Fact]
    public async Task A_trace_that_is_not_read_whole_is_said_to_be_so()
    {
        const string trace = "@tr = '00000000000000a00000000000000001'";
        var e = Engine("trace");
        for (int i = 0; i < 3; i++) e.WriteSpan(Item(i));
        Flush(e);
        var file = Assert.Single(e.ColdSegmentsForTest);
        for (int i = 3; i < 5; i++) e.WriteSpan(Item(i));

        var (spans, partial) = await ScanAsync(e, trace);
        Assert.Equal((5, null), (spans.Count, partial));

        foreach (var (fault, said) in new (Exception, string)[]
        {
            (new UnauthorizedAccessException("held"), "could not be opened just now"),
            (new InvalidDataException("damaged"),     "cannot be read"),
        })
        {
            file.ReadingForTest = _ => throw fault;
            (spans, partial) = await ScanAsync(e, trace);
            Assert.Equal(2, spans.Count);
            Assert.Contains(said, partial);

            (spans, partial) = await ScanAsync(e, trace + " and @duration > 1000000");
            Assert.Empty(spans);
            Assert.Contains(said, partial);
        }
    }

    /// <summary>The newest ten are all here, whatever is the matter with what is older than they are.</summary>
    [Theory]
    [InlineData(9,  false, null)]
    [InlineData(9,  true,  null)]
    [InlineData(15, false, "cannot be read")]
    [InlineData(15, true,  "could not be opened just now")]
    public async Task What_lies_below_a_page_is_for_the_next_to_say(int height, bool isPassing, string? expected)
    {
        var store = new Scripted((_, floor) =>
        {
            floor.StoppedAbove(BaseNano + 9, SpanScanStop.Limit);
            Fault(floor, BaseNano + height, isPassing);
            return Enumerable.Range(0, 10).Select(static i => At(BaseNano + 19 - i, i));
        });
        var (spans, partial) = await ScanAsync(store, null, count: 10);
        Assert.Equal(10, spans.Count);
        if (expected is null) Assert.Null(partial);
        else                  Assert.Contains(expected, partial);
    }

    /// <summary>The next page begins below the instant, and does not meet a file that held nothing else.</summary>
    [Theory]
    [InlineData(false, "cannot be read")]
    [InlineData(true,  "could not be opened just now")]
    public async Task What_is_the_matter_with_a_crowded_instant_is_said(bool isPassing, string expected)
    {
        var store = new Scripted((scan, floor) =>
        {
            if (scan.ToNano < BaseNano) return [];
            Fault(floor, BaseNano, isPassing);
            if (scan.FromNano == BaseNano) return Enumerable.Range(0, 600).Select(static i => At(BaseNano, i));
            floor.StoppedAbove(BaseNano, SpanScanStop.Limit);
            floor.CutInstant();
            return Enumerable.Range(0, scan.Limit).Select(static i => At(BaseNano, i));
        });
        var (spans, partial) = await ScanAsync(store, null);
        Assert.Equal(Enumerable.Range(1, 600).Select(static i => (ulong)i), spans.Select(static s => s.SpanId));
        Assert.Contains(expected, partial);
        Assert.Equal(3, store.Scans);
    }

    /// <summary>A store that stands still is not asked for ever.</summary>
    [Fact]
    public async Task A_page_that_ends_where_it_began_is_the_last()
    {
        var store = new Scripted(static (scan, floor) =>
        {
            floor.StoppedAbove(scan.ToNano, SpanScanStop.Limit);
            return [];
        });
        Assert.Empty((await ScanAsync(store, null)).Spans);
        Assert.Equal(1, store.Scans);
    }

    private static void Fault(SpanScanFloor floor, long nano, bool isPassing)
    {
        if (isPassing) floor.StoppedAbove(nano, SpanScanStop.Fault);
        else           floor.MetUnreadable(nano);
    }

    private static SpanRecord At(long nano, int i) => new()
    {
        TraceId = new TraceId(1, 1), SpanId = new SpanId((ulong)i + 1), StartTimeUnixNano = nano, DurationNanos = 1, Name = "a", ServiceName = "s",
    };

    /// <summary>A store that answers a scan as the test says.</summary>
    private sealed class Scripted(Func<SpanScan, SpanScanFloor, IEnumerable<SpanRecord>> answer) : ITraceProvider
    {
        public int Scans { get; private set; }

        public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default) => throw new NotSupportedException();

        public IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null, SpanStatusCode? status = null,
            long? minDurationNanos = null, long? maxDurationNanos = null, short? httpStatusCode = null, int limit = 200,
            IReadOnlyList<AttrHint>? attrHints = null, bool rootOnly = false, SpanScanFloor? scanFloor = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<SpanRecord> ScanSpansAsync(
            SpanScan scan, SpanScanFloor floor, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            Scans++;
            foreach (var span in answer(scan, floor)) yield return span;
            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Out_of_time_it_ends_with_what_it_has()
    {
        var e = Engine("time");
        for (int i = 0; i < 100; i++) e.WriteSpan(Item(i));

        using var spent = new CancellationTokenSource();
        await spent.CancelAsync();
        foreach (string? where in new[] { null, "@tr = '00000000000000a00000000000000007'" })
            Assert.Empty((await ScanAsync(e, where, ct: spent.Token)).Spans);

        using var time = new CancellationTokenSource();
        int taken = 0;
        await foreach (var _ in new TraceSpanSource(e, 10).ScanAsync(Filter(null), null, null, null, int.MaxValue, new SpanScanReport(), time.Token))
            if (++taken == 5) await time.CancelAsync();
        Assert.InRange(taken, 5, 30);   // the page it was in, and no other
    }

    /// <summary>The store looks at the clock between its blocks alone, and a block of slow questions is minutes.</summary>
    [Fact]
    public async Task Out_of_time_no_more_spans_are_asked_about()
    {
        var e = Engine("slow");
        for (int i = 0; i < 400; i++) e.WriteSpan(Item(i));
        Flush(e);
        for (int i = 400; i < 800; i++) e.WriteSpan(Item(i));

        using var time = new CancellationTokenSource();
        int found = 0;
        var pages = new Pages(e) { Found = () => { if (++found == 20) time.Cancel(); } };
        await foreach (var _ in new TraceSpanSource(pages).ScanAsync(Filter("@duration >= 0"), null, null, null, int.MaxValue, new SpanScanReport(), time.Token)) { }
        Assert.Equal(20, found);
        Assert.Equal(time.Token, Assert.Single(pages.Scans).Stop);
    }

    /// <summary>A store that has shut down answers every read with nothing, which must not look like an answer (#95).</summary>
    [Fact]
    public async Task A_store_that_has_shut_down_is_said()
    {
        var e = Engine("closed");
        e.LoadColdSegments();
        Assert.Null(QueryEndpointMapper.Closed(QuerySource.Spans, null!, e));
        await e.DisposeAsync();
        Assert.NotNull(QueryEndpointMapper.Closed(QuerySource.Spans, null!, e));
        Assert.Null(QueryEndpointMapper.Closed(QuerySource.Spans, null!, null));
    }

    // ── What it costs ─────────────────────────────────────────────────────────

    /// <summary>Spans that carry the bodies of requests are read fewer at a time, and none is lost where the page changes.</summary>
    [Fact]
    public async Task A_page_is_as_long_as_its_spans_are_small()
    {
        Assert.Equal(TraceSpanSource.PageSpans, TraceSpanSource.NextPage(TraceSpanSource.PageBytes / TraceSpanSource.PageSpans, TraceSpanSource.PageSpans));
        Assert.Equal(TraceSpanSource.PageBytes / 20_000, TraceSpanSource.NextPage(20_000, TraceSpanSource.PageSpans));
        Assert.Equal(TraceSpanSource.ShortestPage, TraceSpanSource.NextPage(4_000_000, TraceSpanSource.PageSpans));
        Assert.Equal(7, TraceSpanSource.NextPage(4_000_000, 7));

        var e = Engine("heavy");
        var body = new byte[20_005];
        (body[0], body[1], body[2]) = (0x81, 0xA1, (byte)'B');      // { "B": bin16 }
        (body[3], body[4], body[5]) = (0xC5, 19_999 >> 8, 19_999 & 0xFF);
        for (int i = 0; i < 2_000; i++)
            e.WriteSpan(new SpanIngestItem
            {
                TraceId = new TraceId(1, 1), SpanId = new SpanId((ulong)i + 1), StartTimeUnixNano = BaseNano + i, DurationNanos = 1,
                Name = "a", ServiceName = "s", AttributesBytes = body,
            });
        var pages = new Pages(e);
        Assert.Equal(2_000, (await ScanAsync(pages, null)).Spans.Select(static s => s.SpanId).Distinct().Count());
        Assert.Equal(TraceSpanSource.FirstPage, pages.Scans[0].Limit);
        Assert.All(pages.Scans.Skip(1), static scan => Assert.InRange(scan.Limit, 300, 450));
    }

    /// <summary>What the filter says of the time and of the trace is not left for it to say of every span there is.</summary>
    [Fact]
    public async Task The_store_is_asked_for_no_more_than_the_filter_can_find()
    {
        var e = Engine("asked");
        for (int i = 0; i < 100; i++) e.WriteSpan(Item(i));

        var pages = new Pages(e);
        await ScanAsync(pages, "@t >= '2026-09-01T12:00:00.05Z' and @t < '2026-09-01T12:00:00.08Z'", Base.AddDays(-1), Base.AddDays(1));
        var scan = Assert.Single(pages.Scans);
        Assert.InRange(scan.FromNano, BaseNano + 49 * Ms, BaseNano + 50 * Ms);
        Assert.InRange(scan.ToNano,   BaseNano + 79 * Ms, BaseNano + 80 * Ms + 99);

        pages = new Pages(e);
        Assert.Equal(5, (await ScanAsync(pages, "@tr = '00000000000000a00000000000000007'")).Spans.Count);
        Assert.Equal((1, 0), (pages.Traces, pages.Scans.Count));

        pages = new Pages(e);
        await ScanAsync(pages, null, count: 10);
        Assert.Equal(10, Assert.Single(pages.Scans).Limit);
    }

    /// <summary>The store, with what is asked of it written down.</summary>
    private sealed class Pages(ITraceProvider store) : ITraceProvider
    {
        public List<SpanScan> Scans { get; } = [];

        public int Traces { get; private set; }

        /// <summary>Called for every span the filter answers yes about.</summary>
        public Action? Found { get; init; }

        public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default)
        {
            Traces++;
            return store.GetTraceAsync(traceId, ct);
        }

        public IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null, SpanStatusCode? status = null,
            long? minDurationNanos = null, long? maxDurationNanos = null, short? httpStatusCode = null, int limit = 200,
            IReadOnlyList<AttrHint>? attrHints = null, bool rootOnly = false, SpanScanFloor? scanFloor = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<SpanRecord> ScanSpansAsync(SpanScan scan, SpanScanFloor floor, CancellationToken ct = default)
        {
            Scans.Add(scan);
            return store.ScanSpansAsync(Found is null ? scan : new SpanScan
            {
                FromNano = scan.FromNano, ToNano = scan.ToNano, Limit = scan.Limit, Budget = scan.Budget, Stop = scan.Stop,
                Predicate = new Told(scan.Predicate, Found),
            }, floor, ct);
        }

        private sealed class Told(SpanPredicate inner, Action found) : SpanPredicate
        {
            public override bool? Evaluate(SpanRecord span)
            {
                bool? answer = inner.Evaluate(span);
                if (answer == true) found();
                return answer;
            }
        }
    }

    /// <summary>
    /// A scan asks its filter about every span, and there may be millions: one that does not match costs no object of its own.
    /// The text of an attribute compared is made anew for each, as it is for an event.
    /// </summary>
    [Theory]
    [InlineData("@name = 'nothing' and has(http.route)", 4)]
    [InlineData("@tr = '00000000000000a10000000000000007' or @tr = '00000000000000a10000000000000009'", 4)]
    [InlineData("http.route = '/nowhere'", 40)]
    public async Task A_span_that_does_not_match_allocates_next_to_nothing(string where, int most)
    {
        const int Count = 40_000;
        var e = Engine("alloc-" + where.Length);
        for (int i = 0; i < Count; i++) e.WriteSpan(Item(i));
        Flush(e);
        Assert.Empty((await ScanAsync(e, where)).Spans);   // warm

        long fewest = long.MaxValue;
        for (int i = 0; i < 5; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var scan = ScanAsync(e, where);
            Assert.True(scan.IsCompletedSuccessfully);     // on this thread, all of it
            fewest = Math.Min(fewest, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        Assert.True(fewest < (long)most * Count, $"{fewest} bytes over {Count} spans");
    }
}
