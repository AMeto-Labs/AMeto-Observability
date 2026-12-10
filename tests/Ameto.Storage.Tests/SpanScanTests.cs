using System.Buffers;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// THE SPAN SCAN (Д1), <see cref="ITraceProvider.ScanSpansAsync"/>: the filter is asked inside the read, so
/// the limit counts the spans it selects, the budget counts the spans it examines — those of a service the
/// filter can select, and no other — and every selected span above the floor it reports is handed over, once.
/// Each fact is one guarantee of the scan, asked of the unflushed spans and of a segment where the two read
/// differently; each is broken on purpose once, in the mutation table of the Д1 report.
/// </summary>
public sealed class SpanScanTests : IDisposable
{
    private const long Ms = 1_000_000L;

    private static readonly DateTimeOffset Base     = new(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly long           BaseNano = Base.ToUnixTimeMilliseconds() * Ms;

    private readonly string                   _dir = Path.Combine(Path.GetTempPath(), "ameto-scan-" + Guid.NewGuid().ToString("N"));
    private readonly List<TraceStorageEngine> _engines = [];
    private readonly ITestOutputHelper        _out;

    public SpanScanTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        foreach (var e in _engines) e.Dispose();
        TestDataDirectory.Delete(_dir);
    }

    // ── The limit counts selected spans ─────────────────────────────────────────

    /// <summary>
    /// A filter whose hints say nothing — an <c>||</c> — once spent the limit on the newest spans of any kind and
    /// left the filter to the caller: twenty matches under five thousand newer spans were a page of none.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_filter_the_hints_cannot_express_fills_its_limit_with_matches(bool flush)
    {
        var e = Engine($"rare-{flush}");
        for (int i = 0; i < 20; i++)    Write(e, (ulong)(1 + i),   BaseNano + i * Ms, name: "rare");
        for (int i = 0; i < 5_000; i++) Write(e, (ulong)(100 + i), BaseNano + (100 + i) * Ms);
        if (flush) Flush(e);

        var (spans, floor) = await Scan(e, "{ name = \"rare\" || .absent = \"x\" }", BaseNano, BaseNano + 10_000 * Ms, limit: 5);

        Assert.Equal([20UL, 19UL, 18UL, 17UL, 16UL], spans.Select(s => s.SpanId.RawValue));
        Assert.Equal((SpanScanStop.Limit, BaseNano + 14 * Ms, 5L), (floor.StopCause, floor.StopFloorNano, floor.Selected));
    }

    /// <summary>
    /// AN INSTANT IS KEPT WHOLE. Fifteen matches at one nanosecond under a limit of ten: the page holds all
    /// fifteen and stops below them, so the next page, asked down to that floor, starts below the instant —
    /// neither standing on it nor stepping over the five that did not fit. Unflushed, the newer span comes
    /// last, after the instant has filled the heap; in a segment, read newest first, it comes first.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_instant_with_more_matches_than_the_limit_is_handed_over_whole(bool flush)
    {
        var e = Engine($"instant-{flush}");
        long instant = BaseNano + 500 * Ms;
        for (int i = 0; i < 30; i++) Write(e, (ulong)(100 + i), BaseNano + i * Ms);   // older
        for (int i = 0; i < 15; i++) Write(e, (ulong)(1 + i), instant);                // fifteen at one nanosecond
        Write(e, 1_000, instant + 1);                                                  // newer, by a nanosecond
        if (flush) Flush(e);
        long to = BaseNano + 1_000 * Ms;

        var (first, floor) = await Scan(e, "{}", BaseNano, to, limit: 10);

        Assert.Equal(16, first.Count);
        Assert.Equal(1_000UL, first[0].SpanId.RawValue);
        Assert.All(first.Skip(1), s => Assert.Equal(instant, s.StartTimeUnixNano));
        Assert.Equal((SpanScanStop.Limit, 16L), (floor.StopCause, floor.Selected));
        Assert.True(floor.StopFloorNano < instant, $"the floor {floor.StopFloorNano} is not below the instant {instant}");

        var (all, pages) = await PageAll(e, "{}", BaseNano, to, limit: 10, budget: SpanScan.DefaultBudget);
        _out.WriteLine($"{pages.Count} pages");
        Assert.Equal(46, all.Count);
        Assert.Equal(46, all.Select(s => s.SpanId.RawValue).Distinct().Count());
    }

    /// <summary>The window is the nanoseconds asked, both ends in: two spans of one millisecond are told apart.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_window_is_read_to_the_nanosecond(bool flush)
    {
        var e = Engine($"ns-{flush}");
        long ms = BaseNano + 7 * Ms;
        Write(e, 1, ms + 100);
        Write(e, 2, ms + 900);
        Write(e, 3, ms - Ms);
        if (flush) Flush(e);

        Assert.Equal([1UL, 3UL], (await Scan(e, "{}", BaseNano, ms + 500, limit: 10)).Spans.Select(s => s.SpanId.RawValue));
        Assert.Equal([2UL], (await Scan(e, "{}", ms + 500, ms + Ms, limit: 10)).Spans.Select(s => s.SpanId.RawValue));
        Assert.Equal([1UL], (await Scan(e, "{}", ms + 100, ms + 100, limit: 10)).Spans.Select(s => s.SpanId.RawValue));
    }

    // ── The budget ──────────────────────────────────────────────────────────────

    /// <summary>
    /// ONE WALK OVER EVERYTHING, NEWEST FIRST. Two segments over the same minutes — the even milliseconds and
    /// the odd ones — both reach each page's top. Read one after the other, a budget spent in the first left
    /// the second's top as the floor: the page's own top, and the pager stood still. Here every page moves
    /// down, and the pages together hand over every match once — an instant of 1 500 matches, more than the
    /// budget, included: it is read whole, and the page after it starts below it.
    /// </summary>
    [Fact]
    public async Task A_budget_spent_in_one_of_two_segments_that_reach_the_top_still_moves_the_pager()
    {
        var e = Engine("two-tops");
        const int PerSegment = 9_000, Budget = 1_000;
        long instant = BaseNano + 4_001 * Ms;
        var expected = new HashSet<ulong>();
        ulong id = 0;
        for (int seg = 0; seg < 2; seg++)
        {
            for (int i = 0; i < PerSegment; i++)
            {
                bool pick = ++id % 7 == 0;
                Write(e, id, BaseNano + (2 * i + seg) * Ms, name: pick ? "pick" : "GET /");
                if (pick) expected.Add(id);
            }
            if (seg == 0)
                for (int i = 0; i < 1_500; i++) { Write(e, ++id, instant, name: "pick"); expected.Add(id); }
            Flush(e);
        }
        Assert.Equal(2, e.ColdSegmentCountForTest);

        var (all, pages) = await PageAll(e, "{ name = \"pick\" }", BaseNano, BaseNano + 20_000 * Ms, limit: 100_000, budget: Budget);

        _out.WriteLine($"{pages.Count} pages, {all.Count} spans");
        Assert.Equal(expected.Count, all.Count);
        Assert.True(expected.SetEquals(all.Select(s => s.SpanId.RawValue)));
        Assert.All(pages.SkipLast(1), p => Assert.Equal(SpanScanStop.Budget, p.StopCause));
        Assert.Equal(SpanScanStop.None, pages[^1].StopCause);
    }

    /// <summary>
    /// The budget counts the spans of the services the filter can select: another service's spans, ten to
    /// one or none, are stepped over before they are counted, and a budget of exactly the own spans reads
    /// the window to its bottom.
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(10, false)]
    [InlineData(0, true)]
    [InlineData(10, true)]
    public async Task The_budget_is_spent_on_the_services_the_filter_can_select_and_no_other(int foreignPerOwn, bool flush)
    {
        var e = Engine($"foreign-{foreignPerOwn}-{flush}");
        const int Own = 2_000;
        ulong id = 0;
        for (int i = 0; i < Own; i++)
        {
            Write(e, ++id, BaseNano + i * 10 * Ms, service: "own");
            for (int f = 0; f < foreignPerOwn; f++) Write(e, ++id, BaseNano + i * 10 * Ms + (f + 1) * 1_000, service: "foreign");
        }
        if (flush) Flush(e);

        var (spans, floor) = await Scan(e, "{ service = \"own\" && name = \"none\" }", BaseNano, BaseNano + Own * 10 * Ms,
                                        limit: 10, budget: Own);

        Assert.Empty(spans);
        Assert.Equal((Own, SpanScanStop.None, false), (floor.Examined, floor.StopCause, floor.Truncated));
    }

    // ── The services a filter can select ────────────────────────────────────────

    [Theory]
    [InlineData("{ service = \"a\" }",                                              "a A",  "b")]
    [InlineData("{ service != \"a\" }",                                             "b",    "a A")]
    [InlineData("{ service = \"a\" && name = \"x\" }",                              "a",    "b")]
    [InlineData("{ service = \"a\" || name = \"x\" }",                              "a b",  "")]
    [InlineData("{ !(service = \"a\") }",                                           "b",    "a")]
    [InlineData("{ !(service != \"a\") }",                                          "a",    "b")]
    [InlineData("{ !(service = \"a\" || service = \"b\") }",                        "c",    "a b")]
    [InlineData("{ service = \"a\" && service = \"b\" }",                           "",     "a b c")]
    [InlineData("{ service = \"a\" || !(service = \"a\") }",                        "a b",  "")]
    [InlineData("{ !(service = \"a\" && .k = \"v\") }",                             "a b",  "")]
    [InlineData("{ !(.k = \"v\") && service = \"a\" }",                             "a",    "b")]
    [InlineData("{ service =~ \"a.*\" }",                                           "a b",  "")]
    [InlineData("{ (service = \"a\" || service = \"b\") && !(service = \"b\") }",   "a",    "b c")]
    public void The_services_a_filter_can_select(string query, string admitted, string refused)
    {
        var scope = SpanServiceScope.Of(TraceQLParser.Parse(query));
        foreach (var s in admitted.Split(' ', StringSplitOptions.RemoveEmptyEntries)) Assert.True(scope.Admits(s),  $"{query} refuses {s}");
        foreach (var s in refused.Split(' ', StringSplitOptions.RemoveEmptyEntries))  Assert.False(scope.Admits(s), $"{query} admits {s}");
    }

    /// <summary>A thousand services joined by <c>||</c>, balanced or in one long chain: the exact set, and twice the filter is about twice the work.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_thousand_services_ORed_give_the_exact_scope_in_linear_work(bool balanced)
    {
        var (scope1, ops1) = Ors(1_000, balanced);
        var (scope2, ops2) = Ors(2_000, balanced);
        _out.WriteLine($"1 000 services: {ops1} operations; 2 000: {ops2}");

        Assert.Equal(1_000, scope1.Only!.Count);
        Assert.True(scope1.Admits("s999") && scope1.Admits("S0") && !scope1.Admits("s1000"));
        Assert.Equal(2_000, scope2.Only!.Count);
        Assert.InRange(ops2, ops1, ops1 * 5 / 2);
    }

    private static (SpanServiceScope Scope, long Ops) Ors(int n, bool balanced)
    {
        SpanPredicate Build(int lo, int hi) => hi - lo == 1
            ? new ServicePredicate(TraceQLOp.Eq, $"s{lo}")
            : new OrPredicate(Build(lo, (lo + hi) / 2), Build((lo + hi) / 2, hi));

        SpanPredicate p;
        if (balanced) p = Build(0, n);
        else
        {
            p = new ServicePredicate(TraceQLOp.Eq, "s0");
            for (int i = 1; i < n; i++) p = new OrPredicate(p, new ServicePredicate(TraceQLOp.Eq, $"s{i}"));
        }
        var scope = SpanServiceScope.Of(p, out long ops);
        return (scope, ops);
    }

    /// <summary>
    /// A segment holding none of the services the filter can select is not opened at all: the services it
    /// lists say so before its file is touched.
    /// </summary>
    [Fact]
    public async Task A_segment_of_none_of_the_filter_s_services_is_not_opened()
    {
        var e = Engine("other-services");
        for (int i = 0; i < 100; i++) Write(e, (ulong)(i + 1), BaseNano + i * Ms, service: "checkout");
        Flush(e);
        for (int i = 0; i < 100; i++) Write(e, (ulong)(i + 101), BaseNano + (i + 100) * Ms, service: "billing");
        Flush(e);
        Assert.Equal(2, e.ColdSegmentCountForTest);
        var opened = new List<string>();
        e._beforeColdSegmentRead = s => opened.Add(string.Join(",", s.Services));

        var (spans, _) = await Scan(e, "{ service = \"checkout\" }", BaseNano, BaseNano + 1_000 * Ms, limit: 1_000);

        Assert.Equal(100, spans.Count);
        Assert.Equal(["checkout"], opened);
    }

    // ── The soft stop ───────────────────────────────────────────────────────────

    [Fact]
    public async Task A_scan_stopped_before_it_starts_reads_nothing_and_says_so()
    {
        var e = Engine("stop-entry");
        for (int i = 0; i < 10; i++) Write(e, (ulong)(i + 1), BaseNano + i * Ms);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        long to = BaseNano + 100 * Ms;

        var (spans, floor) = await Scan(e, "{}", BaseNano, to, limit: 5, stop: cts.Token);

        Assert.Empty(spans);
        Assert.Equal((SpanScanStop.Time, to, 0L, 0L), (floor.StopCause, floor.StopFloorNano, floor.Examined, floor.Selected));
    }

    /// <summary>Stopped between two segments: every match above where it stopped is handed over, and none below.</summary>
    [Fact]
    public async Task A_scan_stopped_between_segments_hands_over_every_match_above_where_it_stopped()
    {
        var e = Engine("stop-mid");
        for (int seg = 0; seg < 3; seg++)
        {
            for (int i = 0; i < 100; i++)
                Write(e, (ulong)(seg * 1_000 + i + 1), BaseNano + (seg * 60_000 + i * 10) * Ms, name: i % 3 == 0 ? "pick" : "GET /");
            Flush(e);
        }
        Assert.Equal(3, e.ColdSegmentCountForTest);
        long to = BaseNano + 200_000 * Ms;

        using var cts = new CancellationTokenSource();
        int opened = 0;
        e._beforeScanSegmentOpenForTest = _ => { if (++opened == 2) cts.Cancel(); };
        var (spans, floor) = await Scan(e, "{ name = \"pick\" }", BaseNano, to, limit: 1_000, stop: cts.Token);
        e._beforeScanSegmentOpenForTest = null;

        var (whole, _) = await Scan(e, "{ name = \"pick\" }", BaseNano, to, limit: 1_000);
        Assert.Equal(SpanScanStop.Time, floor.StopCause);
        Assert.Equal(whole.Where(s => s.StartTimeUnixNano > floor.StopFloorNano).Select(s => s.SpanId.RawValue),
                     spans.Select(s => s.SpanId.RawValue));
        Assert.Equal(34, spans.Count);   // the newest segment's
        Assert.Equal(102, whole.Count);
    }

    /// <summary>
    /// A CALLER'S TIME, UP BEFORE AN AGGREGATION READS (<see cref="SpanScanLimits.Stop"/>): no group, and said —
    /// its stop its time, its floor the window's top — not an exception. The host's end, gone as well, still is one.
    /// </summary>
    [Fact]
    public async Task An_aggregation_whose_time_is_up_before_it_reads_answers_no_group_and_says_so()
    {
        var e = Engine("agg-stop-entry");
        for (int i = 0; i < 10; i++) Write(e, (ulong)(i + 1), BaseNano + i * Ms);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var from = DateTimeOffset.FromUnixTimeMilliseconds(BaseNano / Ms);
        var to   = from.AddSeconds(1);

        var agg = await TraceQLExecutor.AggregateAsync(e, TruePredicate.Instance, from, to, [], 100, 100,
                                                       new SpanScanLimits(0, stop.Token), CancellationToken.None);

        Assert.Empty(agg.Groups);
        Assert.Equal((0, 0, 0), (agg.GroupsFound, agg.SpansExamined, agg.SpansMatched));
        Assert.Equal((SpanScanStop.Time, SpanScanStop.Time, true), (agg.StopCause, agg.StoppedBy, agg.Truncated));
        Assert.Equal((SpanScan.NanosOf(to), SpanScan.NanosOf(to)), (agg.StopFloorNano, agg.ScanFloorNano));
        Assert.Null(agg.RetryAboveNano);

        using var host = new CancellationTokenSource();
        host.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TraceQLExecutor.AggregateAsync(
            e, TruePredicate.Instance, from, to, [], 100, 100, new SpanScanLimits(0, stop.Token), host.Token));
    }

    /// <summary>
    /// A CALLER'S TIME, UP PART-WAY: an aggregation answers the groups of every span above where it stopped —
    /// the newest segment's, here — and that point, below them and at or above everything it did not read.
    /// </summary>
    [Fact]
    public async Task An_aggregation_whose_time_runs_out_part_way_answers_the_groups_above_where_it_stopped()
    {
        var e = Engine("agg-stop-mid");
        for (int seg = 0; seg < 3; seg++)
        {
            for (int i = 0; i < 100; i++)
                Write(e, (ulong)(seg * 1_000 + i + 1), BaseNano + (seg * 60_000 + i * 10) * Ms, name: "op" + i % 4);
            Flush(e);
        }
        var from = DateTimeOffset.FromUnixTimeMilliseconds(BaseNano / Ms);
        var to   = from.AddSeconds(200);

        using var stop = new CancellationTokenSource();
        int opened = 0;
        e._beforeScanSegmentOpenForTest = _ => { if (++opened == 2) stop.Cancel(); };
        var agg = await TraceQLExecutor.AggregateAsync(e, TruePredicate.Instance, from, to, [SpanGroupKey.Parse("name")],
                                                       1_000, 100, new SpanScanLimits(0, stop.Token), CancellationToken.None);
        e._beforeScanSegmentOpenForTest = null;

        Assert.Equal((SpanScanStop.Time, 100, true), (agg.StopCause, agg.SpansMatched, agg.Truncated));
        Assert.Equal(["op0:25", "op1:25", "op2:25", "op3:25"], agg.Groups.Select(g => $"{g.Key[0].Text}:{g.Count}").Order());
        Assert.InRange(agg.StopFloorNano, BaseNano + 60_990 * Ms, BaseNano + 120_000 * Ms - 1);
    }

    /// <summary>
    /// A segment holding a span from the future — a clock that runs fast — reaches the walk at the window's
    /// top, not at its own: a scan stopped as it begins leaves its floor at the top it was asked, never above.
    /// </summary>
    [Fact]
    public async Task A_span_from_the_future_never_puts_the_floor_above_the_window()
    {
        var e = Engine("future");
        for (int i = 0; i < 100; i++) Write(e, (ulong)(i + 1), BaseNano + i * Ms);
        Write(e, 1_000, BaseNano + 3_600_000 * Ms);
        Flush(e);
        long to = BaseNano + 1_000 * Ms;

        using var cts = new CancellationTokenSource();
        e._searchSnapshotTakenForTest = cts.Cancel;
        var (stopped, floor) = await Scan(e, "{}", BaseNano, to, limit: 10, stop: cts.Token);
        e._searchSnapshotTakenForTest = null;
        Assert.Empty(stopped);
        Assert.Equal((SpanScanStop.Time, to), (floor.StopCause, floor.StopFloorNano));

        var (spans, limited) = await Scan(e, "{}", BaseNano, to, limit: 10);
        Assert.Equal(Enumerable.Range(90, 10).Reverse().Select(i => (ulong)(i + 1)), spans.Select(s => s.SpanId.RawValue));
        Assert.Equal(BaseNano + 89 * Ms, limited.StopFloorNano);
    }

    // ── Segments that will not read ─────────────────────────────────────────────

    /// <summary>
    /// The middle of three segments will not open: held by another process — ask again, its top is the
    /// floor's (<see cref="SpanScanFloor.RetryAboveNano"/>) — or damaged — its top is said
    /// (<see cref="SpanScanFloor.UnreadableAboveNano"/>), and no floor is held. Either way the walk goes on
    /// below it: the oldest segment is read whole.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_segment_that_will_not_open_has_its_height_said_and_the_walk_goes_on_below_it(bool damaged)
    {
        var e = Engine($"fault-{damaged}");
        var tops = new long[3];
        for (int seg = 0; seg < 3; seg++)
        {
            for (int i = 0; i < 50; i++) Write(e, (ulong)(seg * 1_000 + i + 1), BaseNano + (seg * 60_000 + i * 10) * Ms);
            tops[seg] = BaseNano + (seg * 60_000 + 490) * Ms;
            Flush(e);
        }
        string middle = e.ColdSegmentsForTest.Single(s => s.MaxStartNano == tops[1]).FilePath;

        List<SpanRecord> spans;
        SpanScanFloor    floor;
        if (damaged)
        {
            using (var fs = new FileStream(middle, FileMode.Open, FileAccess.Write)) fs.SetLength(fs.Length / 2);
            (spans, floor) = await Scan(e, "{}", BaseNano, BaseNano + 200_000 * Ms, limit: 1_000);
        }
        else
        {
            using var held = new FileStream(middle, FileMode.Open, FileAccess.Read, FileShare.None);
            (spans, floor) = await Scan(e, "{}", BaseNano, BaseNano + 200_000 * Ms, limit: 1_000);
        }

        Assert.Equal(100, spans.Count);
        Assert.DoesNotContain(spans, s => s.SpanId.RawValue is > 1_000 and < 2_000);
        Assert.Equal((SpanScanStop.None, long.MinValue), (floor.StopCause, floor.StopFloorNano));
        if (damaged)
            Assert.Equal((true, (long?)tops[1], (long?)null, long.MinValue),
                         (floor.Unreadable, floor.UnreadableAboveNano, floor.RetryAboveNano, floor.FloorNano));
        else
            Assert.Equal((false, (long?)null, (long?)tops[1], tops[1], SpanScanStop.Fault),
                         (floor.Unreadable, floor.UnreadableAboveNano, floor.RetryAboveNano, floor.FloorNano, floor.StoppedBy));
    }

    // ── What is handed over ─────────────────────────────────────────────────────

    /// <summary>
    /// Every row of a segment is read into one draft record before the filter is asked; what is handed over
    /// is a record of its own, whole — its attributes too, unless the caller said it needs none. Two full
    /// blocks: the older is unpacked over the newer one's buffer, so a map kept as a slice of it would read
    /// the other block's bytes.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_span_handed_over_is_a_record_of_its_own_and_whole(bool withAttributes)
    {
        const int N = 2 * SpanWriter.BlockSize;
        var e = Engine($"draft-{withAttributes}");
        for (int i = 0; i < N; i++)
            Write(e, (ulong)(i + 1), BaseNano + i * Ms, name: $"op-{i % 17}", service: $"svc-{i % 5}", attrs: Attrs(("i", i)));
        Flush(e);

        var (spans, _) = await Scan(e, "{ .i >= 0 }", BaseNano, BaseNano + 10_000 * Ms, limit: 10_000, withAttributes: withAttributes);

        Assert.Equal(N, spans.Count);
        Assert.Equal(N, spans.Distinct(ReferenceEqualityComparer.Instance).Count());
        foreach (var s in spans)
        {
            int i = (int)s.SpanId.RawValue - 1;
            Assert.Equal((BaseNano + i * Ms, $"op-{i % 17}", $"svc-{i % 5}"), (s.StartTimeUnixNano, s.Name, s.ServiceName));
            if (withAttributes) Assert.Equal((long)i, Convert.ToInt64(s.Attributes!["i"]));
            else                Assert.True(s.AttributesBytes.IsEmpty);
        }
    }

    // ── The order a segment says ────────────────────────────────────────────────

    [Fact]
    public void A_flush_says_its_spans_are_in_start_order()
    {
        var e = Engine("flag-flush");
        for (int i = 0; i < 100; i++) Write(e, (ulong)(i + 1), BaseNano + (100 - i) * Ms);   // written newest first: the flush sorts
        Flush(e);
        Assert.Equal(SpanWriter.SortedByStartFlag, FlagsOf(e.ColdSegmentsForTest.Single().FilePath));
    }

    /// <summary>
    /// A file whose spans are not in start order is not said to be — the writer checks every one — and is read
    /// whole, and right. Its newest spans but one are in its FIRST block: read newest block first, as a sorted
    /// file is, its three newest would be the newest one and two old ones.
    /// </summary>
    [Fact]
    public async Task A_file_out_of_start_order_is_not_said_to_be_in_it_and_is_read_whole_and_right()
    {
        var e = OutOfOrder("flag-unsorted", static _ => "GET /");

        var (three, _) = await Scan(e, "{}", BaseNano, BaseNano + 10_000 * Ms, limit: 3);
        Assert.Equal([5_000UL, 4_999UL, 4_998UL], three.Select(s => s.SpanId.RawValue));
        var (all, _) = await Scan(e, "{}", BaseNano, BaseNano + 10_000 * Ms, limit: 10_000);
        Assert.Equal(Enumerable.Range(1, OutOfOrderSpans).Reverse().Select(i => (ulong)i), all.Select(s => s.SpanId.RawValue));
    }

    /// <summary>
    /// A file read whole is read to its window, to the nanosecond, and hands over what the filter selects and
    /// nothing else: a filter the hints cannot express, every tenth span its match, and a window whose edges lie
    /// one nanosecond inside two matches' starts.
    /// </summary>
    [Fact]
    public async Task A_file_read_whole_hands_over_only_the_matches_inside_its_window()
    {
        var e = OutOfOrder("whole-window", static i => i % 10 == 0 ? "pay" : "GET /");

        // From 1 000 ms + 1 ns to 2 000 ms − 1 ns: the matches at 1 000 and 2 000 ms lie a nanosecond outside.
        var (got, floor) = await Scan(e, "{ name = \"pay\" || name = \"refund\" }",
                                      BaseNano + 1_000 * Ms + 1, BaseNano + 2_000 * Ms - 1, limit: 1_000);

        Assert.Equal(Enumerable.Range(101, 99).Reverse().Select(k => (ulong)(k * 10 + 1)), got.Select(s => s.SpanId.RawValue));
        Assert.Equal((SpanScanStop.None, 999L), (floor.StopCause, floor.Examined));
    }

    /// <summary>
    /// A file read whole and stopped part-way answers for none of it: nothing in a file out of start order says
    /// where its newest rows are, so the floor stands at its top, and the rows it did read are not handed over.
    /// </summary>
    [Fact]
    public async Task A_file_read_whole_and_stopped_part_way_answers_for_none_of_it()
    {
        var e = OutOfOrder("whole-stopped", static _ => "GET /");
        using var stop = new CancellationTokenSource();
        e._scanBlockDecodedForTest = b => { if (b == 0) stop.Cancel(); };   // its first block read, then the stop

        var (spans, floor) = await Scan(e, "{}", BaseNano, BaseNano + 10_000 * Ms, limit: 10_000, stop: stop.Token);

        Assert.Empty(spans);
        Assert.Equal((SpanScanStop.Time, BaseNano + (OutOfOrderSpans - 1) * Ms), (floor.StopCause, floor.StopFloorNano));
    }

    /// <summary>
    /// A legacy v2 segment — a map per row, each row read whole: the filter and the services it can select hold
    /// there as they do on v3. Only the selected spans are handed over, and only the filter's service is examined.
    /// </summary>
    [Fact]
    public async Task A_legacy_segment_hands_over_only_what_the_filter_selects_and_examines_only_its_services()
    {
        string dir = Path.Combine(_dir, "legacy-v2");
        Directory.CreateDirectory(dir);
        // Two services, row by row; every twentieth span — one of checkout's — is named "pay".
        var spans = Enumerable.Range(0, 2_000)
            .Select(i => Span((ulong)(i + 1), BaseNano + i * Ms, name: i % 20 == 0 ? "pay" : "GET /",
                              service: i % 2 == 0 ? "checkout" : "other"))
            .ToList();
        SpanFormatV3Tests.WriteV2File(Path.Combine(dir, "spans-legacy.trc"), spans);
        var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        _engines.Add(e);
        e.LoadColdSegments();
        Assert.Equal(2, e.ColdSegmentsForTest.Single().FormatVersion);

        var (got, floor) = await Scan(e, "{ service = \"checkout\" && (name = \"pay\" || name = \"refund\") }",
                                      BaseNano + 500 * Ms, BaseNano + 1_499 * Ms, limit: 1_000);

        Assert.Equal(Enumerable.Range(25, 50).Reverse().Select(k => (ulong)(k * 20 + 1)), got.Select(s => s.SpanId.RawValue));
        Assert.Equal(500L, floor.Examined);   // checkout's 500 spans of the window, and none of other's
    }

    /// <summary>The spans of <see cref="OutOfOrder"/>'s file.</summary>
    private const int OutOfOrderSpans = 5_000;

    /// <summary>
    /// An engine over one file of <see cref="OutOfOrderSpans"/> spans, one a millisecond, each named by
    /// <paramref name="nameOf"/>, written out of start order: the oldest first and the newest last, a believable
    /// range; between them the newer ones but the newest — the FIRST block — then the older ones.
    /// </summary>
    private TraceStorageEngine OutOfOrder(string name, Func<int, string> nameOf)
    {
        string dir = Path.Combine(_dir, name);
        Directory.CreateDirectory(dir);
        const int N = OutOfOrderSpans;
        var spans = Enumerable.Range(0, N).Select(i => Span((ulong)(i + 1), BaseNano + i * Ms, nameOf(i))).ToList();
        var order = new List<int> { 0 };
        order.AddRange(Enumerable.Range(N - 4_095, 4_094));
        order.AddRange(Enumerable.Range(1, N - 4_096));
        order.Add(N - 1);
        var info = SpanWriter.WriteInGivenOrderForTest(dir, spans, [.. order]);
        Assert.Equal(0, FlagsOf(info.FilePath));

        var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        _engines.Add(e);
        e.LoadColdSegments();
        Assert.Equal(1, e.ColdSegmentCountForTest);
        return e;
    }

    /// <summary>
    /// A sorted segment is read from the newest block its window reaches, down, and no further than the page
    /// needs: ten spans of the newest of three blocks are one block unpacked; a top inside the middle block,
    /// that block alone.
    /// </summary>
    [Fact]
    public async Task A_sorted_segment_is_read_from_its_newest_block_down_and_no_further_than_the_page_needs()
    {
        var e = Engine("newest-first");
        for (int i = 0; i < 12_000; i++) Write(e, (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);
        var decoded = new List<uint>();
        e._scanBlockDecodedForTest = decoded.Add;

        var (newest, _) = await Scan(e, "{}", BaseNano, BaseNano + 20_000 * Ms, limit: 10);
        Assert.Equal([2u], decoded);
        Assert.Equal(Enumerable.Range(11_991, 10).Reverse().Select(i => (ulong)i), newest.Select(s => s.SpanId.RawValue));

        decoded.Clear();
        var (middle, _) = await Scan(e, "{}", BaseNano, BaseNano + 5_000 * Ms, limit: 10);
        Assert.Equal([1u], decoded);
        Assert.Equal(Enumerable.Range(4_992, 10).Reverse().Select(i => (ulong)i), middle.Select(s => s.SpanId.RawValue));
    }

    // ── A provider with nothing but a search ────────────────────────────────────

    /// <summary>
    /// A SEARCH THAT FILLS ITS LIMIT SAYS THE HEIGHT OF THE OLDEST SPAN IT KEPT — handed over, but at the floor,
    /// not above it. The scan over such a search (<see cref="ITraceProvider.ScanSpansAsync"/>'s default) asks it
    /// for one more than its limit, and so still hands over the newest five of a limit of five, the floor at the
    /// sixth.
    /// </summary>
    [Fact]
    public async Task A_scan_over_a_search_hands_over_its_limit_though_the_search_says_the_oldest_it_kept()
    {
        var spans = Enumerable.Range(0, 10).Select(i => Span((ulong)(10 - i), BaseNano + (9 - i) * Ms)).ToArray();

        var (got, floor) = await Scan(new SearchOnly(spans), "{}", BaseNano, BaseNano + 100 * Ms, limit: 5);

        Assert.Equal([10UL, 9UL, 8UL, 7UL, 6UL], got.Select(s => s.SpanId.RawValue));
        Assert.Equal((SpanScanStop.Limit, spans[5].StartTimeUnixNano, 5L), (floor.StopCause, floor.StopFloorNano, floor.Selected));
    }

    /// <summary>
    /// A scan over a search stopped part-way answers for none of the window: the search is newest first only
    /// within each of its sources, so nothing it handed over is known to be all there is above any point.
    /// </summary>
    [Fact]
    public async Task A_scan_over_a_search_stopped_part_way_answers_for_none_of_the_window()
    {
        var spans = Enumerable.Range(0, 10).Select(i => Span((ulong)(10 - i), BaseNano + (9 - i) * Ms)).ToArray();
        using var stop = new CancellationTokenSource();
        var store = new SearchOnly(spans) { OnHand = n => { if (n == 3) stop.Cancel(); } };
        long to = BaseNano + 100 * Ms;

        var (got, floor) = await Scan(store, "{}", BaseNano, to, limit: 100, stop: stop.Token);

        Assert.Empty(got);
        Assert.Equal((SpanScanStop.Time, to, 2L, 0L), (floor.StopCause, floor.StopFloorNano, floor.Examined, floor.Selected));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private TraceStorageEngine Engine(string name)
    {
        var e = new TraceStorageEngine(Path.Combine(_dir, name), NullLogger<TraceStorageEngine>.Instance);
        _engines.Add(e);
        return e;
    }

    private static void Write(TraceStorageEngine e, ulong id, long start, string name = "GET /", string service = "checkout",
                              byte[]? attrs = null) =>
        e.WriteSpan(new SpanIngestItem
        {
            TraceId = new TraceId(0xD1, id), SpanId = new SpanId(id), ParentSpanId = default,
            StartTimeUnixNano = start, DurationNanos = 2 * Ms,
            Name = name, ServiceName = service, Kind = SpanKind.Server, Status = SpanStatusCode.Ok,
            AttributesBytes = attrs ?? [],
        });

    private static SpanRecord Span(ulong id, long start, string name = "GET /", string service = "checkout") => new()
    {
        TraceId = new TraceId(0xD1, id), SpanId = new SpanId(id), StartTimeUnixNano = start, DurationNanos = 2 * Ms,
        Name = name, ServiceName = service, Kind = SpanKind.Server, Status = SpanStatusCode.Ok,
    };

    private static void Flush(TraceStorageEngine e)
    {
        e.FlushHotTier();
        e.WaitForFlushForTest();
    }

    private static byte[] Attrs(params (string Key, long Value)[] attrs)
    {
        var buf = new ArrayBufferWriter<byte>();
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(attrs.Length);
        foreach (var (k, v) in attrs) { w.Write(k); w.Write(v); }
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    /// <summary>A <c>.trc</c> header's flags: after the magic (4), the version (2), the count (4) and the range (8 + 8).</summary>
    private static byte FlagsOf(string trc)
    {
        using var fs = new FileStream(trc, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        fs.Position = 26;
        return (byte)fs.ReadByte();
    }

    private static Task<(List<SpanRecord> Spans, SpanScanFloor Floor)> Scan(
        ITraceProvider store, string query, long from, long to, int limit,
        int budget = SpanScan.DefaultBudget, CancellationToken stop = default, bool withAttributes = true) =>
        Scan(store, TraceQLParser.Parse(query), from, to, limit, budget, stop, withAttributes);

    private static async Task<(List<SpanRecord> Spans, SpanScanFloor Floor)> Scan(
        ITraceProvider store, SpanPredicate predicate, long from, long to, int limit,
        int budget = SpanScan.DefaultBudget, CancellationToken stop = default, bool withAttributes = true)
    {
        var floor = new SpanScanFloor();
        var spans = new List<SpanRecord>();
        var scan  = new SpanScan
        {
            FromNano = from, ToNano = to, Predicate = predicate, Limit = limit, Budget = budget, Stop = stop,
            WithAttributes = withAttributes,
        };
        await foreach (var s in store.ScanSpansAsync(scan, floor, CancellationToken.None)) spans.Add(s);
        return (spans, floor);
    }

    /// <summary>Pages through the window as a caller does: each page asked down to the floor the last one left, that instant included.</summary>
    private static async Task<(List<SpanRecord> All, List<SpanScanFloor> Pages)> PageAll(
        ITraceProvider store, string query, long from, long to, int limit, int budget)
    {
        var all   = new List<SpanRecord>();
        var pages = new List<SpanScanFloor>();
        long top  = to;
        for (int p = 0; p < 1_000; p++)
        {
            var (spans, floor) = await Scan(store, query, from, top, limit, budget);
            all.AddRange(spans);
            pages.Add(floor);
            if (floor.StopCause == SpanScanStop.None) return (all, pages);
            Assert.True(floor.StopFloorNano < top, $"page {p} stood still: its floor {floor.StopFloorNano} is not below its top {top}");
            Assert.All(spans, s => Assert.True(s.StartTimeUnixNano > floor.StopFloorNano));
            top = floor.StopFloorNano;
        }
        throw new Xunit.Sdk.XunitException("the pager did not reach the window's bottom in 1 000 pages");
    }

    /// <summary>
    /// A provider with a search and nothing else: the spans given, in their order (newest first), up to its
    /// limit — and, cut by it, the height of the oldest span it kept, as the store's search says it of a tier it
    /// cut. <see cref="OnHand"/> is told the number of each span, from 1, before it is handed over.
    /// </summary>
    private sealed class SearchOnly(IReadOnlyList<SpanRecord> spans) : ITraceProvider
    {
        public Action<int>? OnHand { get; init; }

        public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null,
            SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null,
            short? httpStatusCode = null, int limit = 200, IReadOnlyList<AttrHint>? attrHints = null,
            bool rootOnly = false, SpanScanFloor? scanFloor = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            int n = Math.Min(limit, spans.Count);
            if (n < spans.Count) scanFloor?.StoppedAbove(spans[n - 1].StartTimeUnixNano);
            for (int i = 0; i < n; i++)
            {
                OnHand?.Invoke(i + 1);
                yield return spans[i];
            }
        }
    }
}
