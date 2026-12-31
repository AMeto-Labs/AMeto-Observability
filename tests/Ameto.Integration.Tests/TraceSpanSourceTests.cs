using System.Buffers;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Server;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;
using Xunit.Abstractions;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>from spans</c> over the trace store itself, both tiers: a filter finds there what it finds in a list of the same spans,
/// a page at a time, and what could not be read is said.
/// </summary>
public sealed class TraceSpanSourceTests(ITestOutputHelper log) : IDisposable
{
    private const long Ms = 1_000_000L;

    private static readonly DateTimeOffset Base     = new(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly long           BaseNano = Base.ToUnixTimeMilliseconds() * Ms;

    private readonly string                   _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ameto-spansource-" + Guid.NewGuid().ToString("N"))).FullName;
    private readonly List<TraceStorageEngine> _engines = [];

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
            Kind = (SpanKind)(i % 8), Status = (SpanStatusCode)(i % 4), AttributesBytes = buffer.WrittenSpan.ToArray(),   // of the kinds two have no name, of the statuses one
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

    /// <summary>What is shown one after another, each put to text while it is: they may all come through one row.</summary>
    private static async Task<(string[] Spans, string? Partial)> ShowAsync(
        ITraceProvider store, string? where, DateTimeOffset? from = null, DateTimeOffset? to = null, IReadOnlyCollection<string>? reads = null,
        Func<SpanEvent, string>? text = null)
    {
        var report = new SpanScanReport();
        var spans  = new List<string>();
        await new TraceSpanSource(store).FoldAsync(Filter(where), reads, from, to, span => { spans.Add((text ?? Text)(span)); return true; }, report, default);
        spans.Sort(StringComparer.Ordinal);
        return ([.. spans], report.PartialReason);
    }

    private static async Task AssertShowsAsync(
        IEnumerable<string> expected, string? partial, ITraceProvider store, string? where, DateTimeOffset? from = null, DateTimeOffset? to = null, IReadOnlyCollection<string>? reads = null)
    {
        var (shown, said) = await ShowAsync(store, where, from, to, reads);
        Assert.Equal(expected.Order(StringComparer.Ordinal), shown);
        Assert.Equal(partial, said);
    }

    /// <summary>The ids of spans as text, in the order of what is shown.</summary>
    private static string[] Ids(IEnumerable<SpanEvent> spans) => [.. spans.Select(static s => $"{s.SpanId}").Order(StringComparer.Ordinal)];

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
        "@status = 'Unset'",
        "@status = 'Broken'",
        "@kind = 'unspecified'",
        "@kind = 'Server' and @status = 'UNSET'",
        "@kind = 'Wheel'",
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

            // And for one that is shown each of them, by a store that can and over one that has only its scan.
            await AssertShowsAsync(expected, null, e, where, from, to);
            await AssertShowsAsync(expected, null, e, where, from, to, OfText);
            await AssertShowsAsync(expected, null, new Pages(e), where, from, to, OfText);
        }
        if (where is null) Assert.Equal(Count, (await ScanAsync(e, null)).Spans.Count);
    }

    /// <summary>
    /// A page of a file is passed over when its index knows of nothing the filter could find there. What the language finds
    /// and TraceQL does not, in a list or in a map in a map, is there all the same, and so is a text that reads as a number.
    /// </summary>
    [Theory]
    [InlineData(1, 10)]
    [InlineData(2, 10)]
    [InlineData(3, 10)]
    [InlineData(4, 7)]     // plain values alone
    [InlineData(5, 7)]
    public async Task Nothing_is_missed_in_the_pages_passed_over(int seed, int kinds)
    {
        var rng = new Random(seed);
        int found = 0, opened = 0, shown = 0, there = 0;
        for (int store = 0; store < 10; store++)
        {
            var e = Engine("random-" + store);
            e.StoreForTest.PageSize = new PageSize(rng.Next(1, 8), 4096);
            var items = new SpanIngestItem[120];
            for (int i = 0; i < items.Length; i++)
            {
                e.WriteSpan(items[i] = new SpanIngestItem
                {
                    TraceId = new TraceId(1, (ulong)(i / 3 + 1)), SpanId = new SpanId((ulong)i + 1), ParentSpanId = i % 3 == 0 ? default : new SpanId((ulong)(i / 3 * 3 + 1)),
                    StartTimeUnixNano = BaseNano + rng.Next(100) * Ms, DurationNanos = rng.Next(8) * Ms, Kind = (SpanKind)rng.Next(8), Status = (SpanStatusCode)rng.Next(3),
                    Name = RandomSpanFilters.Name(rng), ServiceName = RandomSpanFilters.Service(rng), AttributesBytes = RandomSpanFilters.Attributes(rng, kinds),
                });
                if (i is 60 or 105) Flush(e);
            }
            int pages = e.ColdSegmentsForTest.Sum(static file => file.Pages.Length);
            e._pageReadForTest = _ => opened++;

            for (int i = 0; i < 60; i++)
            {
                string where  = RandomSpanFilters.Filter(rng);
                var filter    = Filter(where);
                var expected  = items.Select(Row).Where(filter.Matches).Select(static s => s.SpanId).Order().ToArray();
                var (spans, partial) = await ScanAsync(e, where);
                Assert.True(expected.AsSpan().SequenceEqual(spans.Select(static s => s.SpanId).Order().ToArray()),
                    $"{where}: {string.Join(",", expected)} and not {string.Join(",", spans.Select(static s => s.SpanId).Order())}");
                Assert.Null(partial);
                int before = opened;
                Assert.Equal(Ids(spans), (await ShowAsync(e, where, text: static s => $"{s.SpanId}")).Spans);
                shown  += opened - before;
                opened  = before;
                found  += expected.Length;
                there  += pages;
            }
        }
        log.WriteLine($"{found} spans found; {opened} pages of {there} read, and {shown} when they are shown");
        Assert.True(found > 5_000);
        Assert.True(opened < there * (kinds == 7 ? 0.75 : 0.9), $"{opened} pages of {there} read");
        Assert.Equal(opened, shown);
    }

    /// <summary>
    /// A span sent twice is one to a query, wherever the two lie: on one page or two, in two files, or one in none yet. When they
    /// differ the span is there for a filter that finds either.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task A_span_sent_twice_is_one(int seed)
    {
        var rng = new Random(seed);
        int found = 0, twice = 0;
        for (int store = 0; store < 10; store++)
        {
            var e = Engine("twice-" + store);
            e.StoreForTest.PageSize = new PageSize(rng.Next(1, 40), 4096);
            var sent = new List<SpanIngestItem>();
            for (int i = 0; i < 160; i++)
            {
                var again = i > 0 && rng.Next(3) == 0 ? sent[rng.Next(sent.Count)] : null;
                bool isOther = again is not null && rng.Next(2) == 0;
                var item = again is not null && !isOther ? again : new SpanIngestItem
                {
                    TraceId = again?.TraceId ?? new TraceId(1, (ulong)(i / 3 + 1)), SpanId = again?.SpanId ?? new SpanId((ulong)i + 1), ParentSpanId = new SpanId((ulong)rng.Next(3)),
                    StartTimeUnixNano = again is not null && rng.Next(2) == 0 ? again.StartTimeUnixNano : BaseNano + rng.Next(100) * Ms,
                    DurationNanos = rng.Next(8) * Ms, Kind = (SpanKind)rng.Next(8), Status = (SpanStatusCode)rng.Next(3),
                    Name = RandomSpanFilters.Name(rng), ServiceName = RandomSpanFilters.Service(rng), AttributesBytes = RandomSpanFilters.Attributes(rng),
                };
                sent.Add(item);
                e.WriteSpan(item);
                if (rng.Next(50) == 0) Flush(e);
            }

            for (int i = 0; i < 60; i++)
            {
                string where = RandomSpanFilters.Filter(rng);
                var filter   = Filter(where);
                var matched  = sent.Select(Row).Where(filter.Matches).ToList();
                var expected = Ids(matched.DistinctBy(static s => s.SpanId));
                Assert.Equal(expected, Ids((await ScanAsync(e, where)).Spans));
                Assert.Equal(expected, (await ShowAsync(e, where, text: static s => $"{s.SpanId}")).Spans);
                found += expected.Length;
                twice += matched.Count - expected.Length;
            }
        }
        log.WriteLine($"{found} spans found, {twice} of them twice");
        Assert.True(twice > 1_000, $"{twice} of {found} spans twice");
    }

    /// <summary>One trace that goes on lies in every page there is, and any of its spans may come again. A batch of them does.</summary>
    [Fact]
    public async Task Of_a_trace_that_goes_on_a_span_sent_twice_is_one_too()
    {
        const int All = 300_000, Again = 1_000;
        static SpanIngestItem At(int i) => new()
        {
            TraceId = new TraceId(9, 1), SpanId = new SpanId((ulong)i + 1), StartTimeUnixNano = BaseNano + i * Ms, DurationNanos = Ms,
            Name = "GET /a", ServiceName = "shop", Kind = SpanKind.Server, AttributesBytes = new byte[] { 0x80 },
        };
        var e = Engine("goes-on");
        for (int i = 0; i < Again; i++) e.WriteSpan(At(i));
        for (int i = 0; i < All; i++)   e.WriteSpan(At(i));
        Flush(e);

        int count = 0;
        var report = new SpanScanReport();
        await new TraceSpanSource(e).FoldAsync(Filter(null), [], null, null, _ => ++count > 0, report, default);
        Assert.Equal((All, null), (count, report.PartialReason));
    }

    /// <summary>A question has one answer, wherever its spans lie: in no file yet, in one, in several, and in one made of those.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task The_same_question_has_the_same_answer_wherever_the_spans_lie(int seed)
    {
        var rng   = new Random(seed);
        var spans = Enumerable.Range(0, 600).Select(i => new SpanIngestItem
        {
            TraceId = new TraceId(1, (ulong)rng.Next(150) + 1), SpanId = new SpanId((ulong)i + 1), ParentSpanId = new SpanId((ulong)rng.Next(3)),
            StartTimeUnixNano = BaseNano + rng.Next(100) * Ms + rng.Next(3) * 40, DurationNanos = rng.NextInt64(900 * Ms),   // some of one tick, not of one nanosecond
            Kind = (SpanKind)rng.Next(8), Status = (SpanStatusCode)rng.Next(3),
            Name = RandomSpanFilters.Name(rng), ServiceName = RandomSpanFilters.Service(rng), AttributesBytes = RandomSpanFilters.Attributes(rng),
        }).ToArray();

        string[]? first = null;
        foreach (var (name, flushes, merges) in new[] { ("none", 0, false), ("one", 1, false), ("several", 6, false), ("merged", 6, true) })
        {
            var e = Engine(name);
            e.StoreForTest.PageSize = new PageSize(rng.Next(5, 60), 4096);
            rng.Shuffle(spans);
            for (int i = 0; i < spans.Length; i++)
            {
                e.WriteSpan(spans[i]);
                if (flushes > 0 && (i + 1) % (spans.Length / flushes) == 0) Flush(e);
            }
            if (merges) e.CompactSmallSegments();
            Assert.Equal(merges ? 1 : flushes, e.ColdSegmentsForTest.Count());

            var answers = new List<string>();
            foreach (string text in new[]
            {
                "select a, b, count(*) from spans group by a, b limit 500",
                "select a.b, tags, a[''], count(*), count(a), count(@parent) from spans group by a.b, tags, a[''] limit 500",
                "select sum(@duration), avg(@duration), p50(@duration), p95(@duration), min(@duration), max(@duration), sum(a), avg(b), min(a), max(b) from spans",
                "select @name, @service, sum(a), avg(b), p90(b), first(a), last(b), count(* where a = 5) from spans group by @name, @service",
                "select @tr, count(*), list(a), sum(@duration) from spans group by @tr limit 200",
                "select @parent, max(@duration) from spans where has(a) or b != null group by @parent",
                "select @t, @sp, a, b from spans order by a, b desc limit 400",
                "select @sp, a.b.c from spans where tags = 5 or a[''] = 5 order by @duration desc limit 300",
            })
            {
                var table = await new StatementExecutor(null!, spans: new TraceSpanSource(e)).ExecuteAsync(AggregationParser.ParseStatement(text), null, null);
                Assert.Null(table.PartialReason);
                answers.AddRange(table.Rows.Select(row => text + " → " + string.Join("|", row.Select(Text))));
            }
            first ??= [.. answers];
            Assert.Equal(first, answers);
        }

        static string Text(object? cell) => cell is object?[] list
            ? "[" + string.Join(",", list.Select(Text)) + "]"
            : Convert.ToString(cell, System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    /// <summary>
    /// Of more groups than a table may have it has those of the newest spans, each with all of its own: the slowest traces of a
    /// day are looked for among the last ten thousand of it, and not among some.
    /// </summary>
    [Theory]
    [InlineData("none",    0, false)]
    [InlineData("one",     1, false)]
    [InlineData("several", 3, false)]
    [InlineData("merged",  3, true)]
    public async Task Of_too_many_groups_the_newest_are_kept(string name, int flushes, bool merges)
    {
        // Two spans to a trace, a second between one trace and the next. Of the first two thousand none can be in the table; ten
        // of the two thousand after them took long.
        const int Traces = 12_000;
        var e = Engine(name);
        for (int i = 0; i < Traces; i++)
        {
            for (int s = 0; s < 2; s++)
                e.WriteSpan(new SpanIngestItem
                {
                    TraceId = new TraceId((ulong)i * 0x9E3779B97F4A7C15UL, (ulong)i + 1), SpanId = new SpanId((ulong)(2 * i + s) + 1),
                    StartTimeUnixNano = BaseNano + (i * 1000L + s) * Ms, DurationNanos = (i < 4_000 && i % 200 == 37 ? 100_000 + i : 5) * Ms,
                    Name = "GET /", ServiceName = "shop", AttributesBytes = new byte[] { 0x80 },
                });
            if (flushes > 0 && (i + 1) % (Traces / flushes) == 0) Flush(e);
        }
        if (merges) e.CompactSmallSegments();
        Assert.Equal(merges ? 1 : flushes, e.ColdSegmentsForTest.Count());

        var slowest = await new StatementExecutor(null!, spans: new TraceSpanSource(e)).ExecuteAsync(
            AggregationParser.ParseStatement("select @tr, max(@duration) as ms, count(*) as n from spans group by @tr order by ms desc limit 10"), null, null);
        Assert.Equal([103_837d, 103_637d, 103_437d, 103_237d, 103_037d, 102_837d, 102_637d, 102_437d, 102_237d, 102_037d], slowest.Rows.Select(static row => Convert.ToDouble(row[1])));
        Assert.All(slowest.Rows, static row => Assert.Equal(2L, row[2]));
        Assert.Equal((2L * Traces, 10_000), (slowest.Scanned, slowest.GroupsFound));
        Assert.Contains("more than 10,000 distinct groups", slowest.PartialReason);
    }

    /// <summary>What a filter cannot do without is asked of the index of every page, and a page without it is not read.</summary>
    [Theory]
    [InlineData("order = 'A17'",                                    1)]
    [InlineData("order = 'a17' and route = '/r1'",                  1)]
    [InlineData("order in ['A3', 'A17', 'B1']",                     2)]
    [InlineData("order = 'A3' or (order = 'A17' and @kind = 'Server')", 2)]
    [InlineData("order = 'A3' or not has(order)",                  20)]
    [InlineData("order = 'nowhere'",                                0)]
    [InlineData("n = 17",                                           1)]
    [InlineData("n = '17'",                                         1)]
    [InlineData("n > 17",                                           2)]
    [InlineData("n >= 17",                                          3)]
    [InlineData("n < 2",                                            2)]
    [InlineData("n > 5 and n < 8",                                  2)]
    [InlineData("n > 100",                                          0)]
    [InlineData("n > '17'",                                        20)]     // by its letters
    [InlineData("has(rare)",                                        1)]
    [InlineData("rare != null",                                     1)]
    [InlineData("rare like 'x%'",                                   1)]
    [InlineData("rare != 'x'",                                     20)]     // where there is none it differs
    [InlineData("has(nowhere)",                                     0)]
    [InlineData("nested.in = 5",                                    1)]
    [InlineData("nested.in = 6",                                    1)]     // what a map in a map has is not known
    [InlineData("nested.out.deep = 6",                              1)]
    [InlineData("list[%] = 'b'",                                    1)]
    [InlineData("list[1] = 'b'",                                    1)]
    [InlineData("list = 'b'",                                       1)]
    [InlineData("rare[%] = 'b'",                                    0)]     // which is a text, and no list
    [InlineData("rare.in = 5",                                      0)]
    [InlineData("n.in = 5",                                         0)]
    [InlineData("@name = 'span 7'",                                 1)]
    [InlineData("@name in ['SPAN 7', 'span 9'] and @kind = 'server'", 2)]
    [InlineData("@name = 'span 7' and order = 'A17'",               0)]
    [InlineData("@kind = 'Client'",                                 0)]
    [InlineData("@kind = 'Nothing'",                                0)]
    [InlineData("@kind = 'Server'",                                20)]
    [InlineData("@status = 'Nothing'",                              0)]
    [InlineData("@duration = 17",                                   1)]
    [InlineData("@parent = null",                                   1)]
    public async Task A_page_without_what_is_asked_for_is_not_read(string where, int pages)
    {
        // A page of ten spans for each number from 0 to 19, and in the page of the 17 one span has what no other has.
        var e = Engine("pages");
        e.StoreForTest.PageSize = new PageSize(10, 100_000);
        for (int i = 0; i < 200; i++)
        {
            int page   = i / 10;
            var buffer = new ArrayBufferWriter<byte>();
            var w      = new MessagePackWriter(buffer);
            w.WriteMapHeader(i == 175 ? 6 : 3);
            w.Write("order"); w.Write("A" + page);
            w.Write("route"); w.Write("/r" + i % 3);
            w.Write("n");     w.Write(page);
            if (i == 175)
            {
                w.Write("rare");   w.Write("x");
                w.Write("list");   w.WriteArrayHeader(2); w.Write("a"); w.Write("b");
                w.Write("nested"); w.WriteMapHeader(1); w.Write("in"); w.Write(5);
            }
            w.Flush();
            e.WriteSpan(new SpanIngestItem
            {
                TraceId = new TraceId(1, (ulong)page + 1), SpanId = new SpanId((ulong)i + 1), ParentSpanId = i == 175 ? default : new SpanId(7), Kind = SpanKind.Server,
                StartTimeUnixNano = BaseNano + i * Ms, DurationNanos = page * Ms, Name = "span " + page, ServiceName = "shop", AttributesBytes = buffer.WrittenSpan.ToArray(),
            });
        }
        Flush(e);
        Assert.Equal(20, Assert.Single(e.ColdSegmentsForTest).Pages.Length);
        int opened = 0;
        e._pageReadForTest = _ => opened++;
        await ScanAsync(e, where);
        Assert.InRange(opened, pages, pages + 1);     // an index says "maybe" for nothing once in a hundred times
    }

    /// <summary>A question of events and spans may name what only events have. No span is that, and no page of them is opened for it.</summary>
    [Theory]
    [InlineData("@l = 'Error'",                          false)]
    [InlineData("@x.type = 'E' and http.route = '/r3'",  false)]
    [InlineData("@l = 'Error' or http.route = '/r3'",    true)]
    public async Task What_only_events_have_is_looked_for_in_no_page_of_spans(string where, bool isRead)
    {
        const QuerySource both = QuerySource.Events | QuerySource.Spans;
        var e = Engine("events alone");
        for (int i = 0; i < 300; i++) e.WriteSpan(Item(i));
        Flush(e);
        int opened = 0, found = 0;
        e._pageReadForTest = _ => opened++;
        var filter = (await FilterScan.PrepareAsync(null!, AggregationParser.ParseStatement("from events, spans where " + where).FilterText, null, null, source: both)).Filter;
        await foreach (var _ in new TraceSpanSource(e).ScanAsync(filter, null, null, null, int.MaxValue, new SpanScanReport(), default)) found++;
        Assert.Equal((isRead, isRead), (opened > 0, found > 0));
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
            Assert.Equal(all[..count].ConvertAll(Text), (await ScanAsync(e, null, count: count, page: page)).Spans.ConvertAll(Text));
    }

    /// <summary>
    /// Of spans that start at one time the first of them are shown, by their ids, and those are the same ones wherever they lie and
    /// in whatever order they came: also where more start then than twice as many as are asked for, which is more than the store
    /// holds of an instant beside its limit.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(1_300)]     // more than the first page, twice over
    public async Task Of_spans_that_start_at_one_time_the_same_ones_are_shown_wherever_they_lie(int crowd)
    {
        SpanIngestItem At(int i, long nano) => new()
        {
            TraceId = new TraceId(1, (ulong)i / 2), SpanId = new SpanId((ulong)i + 1), ParentSpanId = i % 2 == 0 ? default : new SpanId((ulong)i), StartTimeUnixNano = nano,
            DurationNanos = (i * 7 % 11 + 1) * Ms, Name = "span " + (i + 1), ServiceName = "s" + i % 3,
        };
        var given = Enumerable.Range(0, crowd).Select(i => At(i, BaseNano + Ms)).Append(At(crowd, BaseNano)).Append(At(crowd + 1, BaseNano + 2 * Ms)).ToArray();
        var names = Enumerable.Range(1, crowd).Reverse().Prepend(crowd + 2).Append(crowd + 1).Select(static i => "span " + i).ToArray();
        foreach (string how in new[] { "as they came", "the other way round", "in a file", "in a file and in memory" })
        {
            var e = Engine($"{crowd} {how}");
            foreach (var (n, item) in (how == "the other way round" ? given.Reverse() : given).Index())
            {
                if (how == "in a file and in memory" && n == crowd / 2) Flush(e);
                e.WriteSpan(item);
            }
            if (how == "in a file") Flush(e);
            foreach (int count in new[] { 1, 2, 3, 4, 7, 20, 600, 5_000 })
            {
                var (spans, partial) = await ScanAsync(e, null, count: count);
                Assert.True(names.Take(count).SequenceEqual(spans.Select(static s => s.MessageTemplate)), $"{how}, {count}: {string.Join(", ", spans.Take(8).Select(static s => s.MessageTemplate))}");
                Assert.Null(partial);
            }
            var table = await new StatementExecutor(null!, spans: new TraceSpanSource(e)).ExecuteAsync(
                AggregationParser.ParseStatement("select @name from spans limit 2"), Base.AddHours(-1), Base.AddHours(1), default);
            Assert.Equal(names.Take(2), table.Rows.Select(static r => r[0]));
        }
    }

    /// <summary>What was read of an instant is shown when there was no time to read all of it, or a file of it did not open the second time.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_instant_that_cannot_be_read_again_is_shown_as_far_as_it_was_read(bool isPassing)
    {
        var store = new Scripted((scan, floor) =>
        {
            if (scan.ToNano < BaseNano) return [];
            if (scan.FromNano == BaseNano)
            {
                if (isPassing) floor.StoppedAbove(BaseNano, SpanScanStop.Fault);
                else           floor.StoppedAbove(BaseNano, SpanScanStop.Time);
                return [At(BaseNano, 50)];
            }
            floor.StoppedAbove(BaseNano, SpanScanStop.Limit);
            floor.CutInstant();
            return [At(BaseNano + 1, 9), At(BaseNano, 3), At(BaseNano, 1)];
        });
        var (spans, partial) = await ScanAsync(store, null, count: 4);
        Assert.Equal([10UL, 4UL, 2UL], spans.Select(static s => s.SpanId));
        if (isPassing) Assert.Contains("could not be opened just now", partial);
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
        await AssertShowsAsync(spans.Select(Text), partial, e, null);

        old.ReadingForTest = static _ => throw new InvalidDataException("damaged");
        (spans, partial) = await ScanAsync(e, null);
        Assert.Equal(20, spans.Count);
        Assert.Contains("cannot be read", partial);
        await AssertShowsAsync(spans.Select(Text), partial, e, null);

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
            await AssertShowsAsync(spans.Select(Text), partial, e, trace);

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

    /// <summary>What is shown ends when the reader has seen enough of it, and when its time is out: the query says so itself.</summary>
    [Theory]
    [InlineData(20)]         // of those in no file
    [InlineData(420)]        // of a page
    public async Task No_more_is_shown_than_is_wanted_or_there_is_time_for(int enough)
    {
        var e = Engine("shown");
        for (int i = 0; i < 400; i++) e.WriteSpan(Item(i));
        Flush(e);
        for (int i = 400; i < 800; i++) e.WriteSpan(Item(i));
        var source = new TraceSpanSource(e);
        var report = new SpanScanReport();

        int seen = 0;
        await source.FoldAsync(Filter("@duration >= 0"), null, null, null, _ => ++seen < enough, report, default);
        Assert.Equal(enough, seen);

        using var time = new CancellationTokenSource();
        seen = 0;
        await source.FoldAsync(Filter("@duration >= 0"), null, null, null, _ => { if (++seen == enough) time.Cancel(); return true; }, report, time.Token);
        Assert.Equal((enough, null), (seen, report.PartialReason));
        await source.FoldAsync(Filter(null), null, null, null, _ => ++seen > 0, report, time.Token);
        Assert.Equal((enough, null), (seen, report.PartialReason));
    }

    /// <summary>Where more spans may come again than can be told apart the reading ends, and the query says so as of its own limit.</summary>
    [Fact]
    public async Task More_spans_than_can_be_told_apart_are_said()
    {
        int seen   = 0;
        var report = new SpanScanReport();
        await new TraceSpanSource(new Crowded(Engine("crowded"))).FoldAsync(Filter(null), null, null, null, _ => ++seen > 0, report, default);
        Assert.Equal((1, "more than 2,031,616 spans matched — narrow the window or the filter"), (seen, report.PartialReason));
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

    /// <summary>A trace has its own way in the store: it is read by its id, not looked for in a fold of the window.</summary>
    [Fact]
    public async Task One_trace_is_not_folded()
    {
        var e = Engine("one-trace");
        for (int i = 0; i < 100; i++) e.WriteSpan(Item(i));
        var store = new Watched(e);
        var (spans, _) = await ShowAsync(store, "@tr = '00000000000000a00000000000000007'");
        Assert.Equal((5, 0), (spans.Length, store.Folds.Count));
    }

    /// <summary>The store is told what of the attributes will be looked at, by the filter and by the query: the rest it need not put together.</summary>
    [Fact]
    public async Task A_fold_is_told_which_attributes_are_looked_at()
    {
        var store  = new Watched(Engine("told"));
        var source = new TraceSpanSource(store);
        await source.FoldAsync(Filter("cache.hit = true"), ["http.route"], null, null, static _ => true, new SpanScanReport(), default);
        await source.FoldAsync(Filter("cache.hit = true"), null, null, null, static _ => true, new SpanScanReport(), default);
        await new StatementExecutor(null!, spans: source).ExecuteAsync(
            AggregationParser.ParseStatement("select http.route, count(*) from spans group by http.route"), null, null);
        Assert.Equal([true, false, true], store.Folds.Select(static f => f.AttributesRead is not null));
    }

    /// <summary>The store, with every fold asked of it written down.</summary>
    private sealed class Watched(TraceStorageEngine store) : ITraceProvider, ISpanFold
    {
        public List<SpanFold> Folds { get; } = [];

        public void FoldSpans(SpanFold fold, SpanTake take, TraceReadReport report, CancellationToken ct = default)
        {
            Folds.Add(fold);
            store.FoldSpans(fold, take, report, ct);
        }

        public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default) => store.GetTraceAsync(traceId, ct);

        public IAsyncEnumerable<SpanRecord> ScanSpansAsync(SpanScan scan, SpanScanFloor floor, CancellationToken ct = default) =>
            store.ScanSpansAsync(scan, floor, ct);

        public IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null, SpanStatusCode? status = null,
            long? minDurationNanos = null, long? maxDurationNanos = null, short? httpStatusCode = null, int limit = 200,
            IReadOnlyList<AttrHint>? attrHints = null, bool rootOnly = false, SpanScanFloor? scanFloor = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    /// <summary>Shows a span, and ends there.</summary>
    private sealed class Crowded(ITraceProvider store) : ITraceProvider, ISpanFold
    {
        public void FoldSpans(SpanFold fold, SpanTake take, TraceReadReport report, CancellationToken ct = default)
        {
            Assert.True(take(new SpanRecord { TraceId = new TraceId(1, 1), SpanId = new SpanId(1), StartTimeUnixNano = BaseNano }, null));
            report.Missed(TraceReadGaps.Limit);
        }

        public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default) => store.GetTraceAsync(traceId, ct);

        public IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null, SpanStatusCode? status = null,
            long? minDurationNanos = null, long? maxDurationNanos = null, short? httpStatusCode = null, int limit = 200,
            IReadOnlyList<AttrHint>? attrHints = null, bool rootOnly = false, SpanScanFloor? scanFloor = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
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

    /// <summary>And of those that are counted, or added up, none does either: they come through one row.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("@status != 'Error' and @duration > 1")]
    [InlineData("http.status_code >= 201 and http.route <> '/r5' and http.route in ['/r1', '/r5', '/r9']")]
    public async Task Spans_that_are_counted_allocate_nothing_each(string? where)
    {
        const int Count = 40_000;
        var e = Engine("counted");
        for (int i = 0; i < Count; i++) e.WriteSpan(Item(i));
        Flush(e);
        var source = new TraceSpanSource(e);
        var filter = Filter(where);
        int seen   = 0;
        double sum = 0;
        await CountAsync();   // warm
        Assert.Equal((await ScanAsync(e, where)).Spans.Count, seen);

        long fewest = long.MaxValue;
        for (int i = 0; i < 5; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var count = CountAsync();
            Assert.True(count.IsCompletedSuccessfully);     // on this thread, all of it
            fewest = Math.Min(fewest, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        log.WriteLine($"{fewest} bytes over {seen} spans, {sum}");
        Assert.True(fewest < Count, $"{fewest} bytes over {Count} spans");

        ValueTask CountAsync()
        {
            seen = 0;
            return source.FoldAsync(filter, [], null, null, span => { seen++; sum += span.DurationNanos; return true; }, new SpanScanReport(), default);
        }
    }
}
