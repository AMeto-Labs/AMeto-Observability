using System.Runtime.CompilerServices;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;
using Xunit.Abstractions;
using static Ameto.Storage.Tests.TraceReadStore;

namespace Ameto.Storage.Tests;

/// <summary>
/// A TRACE IS ON A TRACEQL LIST ONCE, WHOLE (Д5), <see cref="TraceQLPager"/>: its row is of every span of it the query
/// selects in the window, at the place of the earliest of them, whichever page's scan met which of its spans.
/// NO TEST HERE DROPS A SECOND ROW: what the pages give is compared as it came.
/// </summary>
public sealed class TraceQLPagerTests(ITestOutputHelper output) : IDisposable
{
    private readonly TraceReadStore _store = new();

    public void Dispose() => _store.Dispose();

    // ── Against every span there is ─────────────────────────────────────────────

    /// <summary>
    /// Traces of random spans, the long ones over many pages, read page after page with floors at every kind of place —
    /// the scan's budget is a few hundred spans — equal the list made from all the spans at once: the same traces in
    /// the same order, and in each row the same span shown, count, status and services. Unflushed, flushed, and with a
    /// segment boundary through the middle of the traces.
    /// </summary>
    [Theory]
    [InlineData(1, "{}", "hot")]
    [InlineData(2, "{}", "flushed")]
    [InlineData(3, "{}", "both")]
    [InlineData(4, "{ status = error }", "both")]
    [InlineData(5, "{ service = \"pay\" || name = \"op-3\" }", "both")]
    [InlineData(6, "{ duration > 5ms }", "flushed")]
    [InlineData(7, "{ nestedSetParent < 0 }", "both")]
    [InlineData(8, "{ service = \"pay\" && name != \"op-3\" }", "both")]
    public async Task The_pages_are_the_list_made_from_every_span(int seed, string query, string where)
    {
        var rnd   = new Random(seed);
        var spans = RandomTraces(rnd, traces: 700, windowMs: 20_000);
        var e     = Fill(spans, where);
        long from = BaseNano + 1_000 * Ms, to = BaseNano + 19_000 * Ms;
        var  expected = ListOf(spans, query, from, to);
        Assert.True(expected.Count > 100, $"{expected.Count} rows: the query leaves nothing to page through");

        int pages = 0, most = 0;
        var pager = new TraceQLPager(e, TraceQLParser.Parse(query), from, to);
        var rows  = new List<TraceRowDto>();
        while (!pager.AtEnd)
        {
            var page = await pager.NextAsync(limit: rnd.Next(1, 60), new SpanScanLimits(rnd.Next(50, 600), default), default);
            Assert.True(pager.Moved, "the pager stands still");
            Assert.All(page.Rows, r => Assert.True(pager.AtEnd || r.PlaceNano > pager.CursorNano));
            rows.AddRange(page.Rows);
            most = Math.Max(most, page.Rows.Count);
            pages++;
        }
        output.WriteLine($"{expected.Count} rows of {spans.Count} spans on {pages} pages, the longest {most}");

        Assert.True(pages > 5);
        Assert.Equal(expected.Select(Describe), rows.Select(Describe));
        Assert.All(rows, r => Assert.Null(r.Partial));
    }

    private static List<SpanRecord> RandomTraces(Random rnd, int traces, int windowMs)
    {
        var spans = new List<SpanRecord>();
        ulong id = 0;
        for (int t = 0; t < traces; t++)
        {
            int  count  = rnd.Next(10) == 0 ? rnd.Next(50, 150) : rnd.Next(1, 8);
            long length = (rnd.Next(10) == 0 ? rnd.Next(5_000, 15_000) : rnd.Next(1, 200)) * Ms;
            long start  = BaseNano + rnd.Next(windowMs) * Ms;
            ulong root  = ++id;
            for (int s = 0; s < count; s++)
            {
                // Whole milliseconds: many traces share a start, and an instant falls on a page's edge.
                long at = s == 0 ? start : start + rnd.NextInt64(length / Ms + 1) * Ms;
                spans.Add(new SpanRecord
                {
                    TraceId = Trace(t), SpanId = new SpanId(s == 0 ? root : ++id), ParentSpanId = s == 0 ? default : new SpanId(root),
                    StartTimeUnixNano = at, DurationNanos = rnd.Next(1, 12) * Ms, Name = $"op-{rnd.Next(6)}",
                    ServiceName = rnd.Next(4) switch { 0 => "pay", 1 => "cart", 2 => "Cart", _ => "web" },
                    Kind = SpanKind.Server, Status = rnd.Next(12) == 0 ? SpanStatusCode.Error : SpanStatusCode.Ok,
                });
            }
        }
        return [.. spans.OrderBy(s => s.StartTimeUnixNano)];
    }

    private TraceStorageEngine Fill(List<SpanRecord> spans, string where)
    {
        var e = _store.Engine();
        for (int i = 0; i < spans.Count; i++)
        {
            var s = spans[i];
            Write(e, s.TraceId, s.SpanId.RawValue, s.StartTimeUnixNano, s.ParentSpanId.RawValue, s.Name, s.ServiceName,
                  s.Status == SpanStatusCode.Error, s.DurationNanos);
            if (where == "both" && (i == spans.Count / 3 || i == spans.Count * 2 / 3)) Flush(e);
        }
        if (where == "flushed") Flush(e);
        return e;
    }

    /// <summary>The list, from all the spans: the plain way to say what the pages must add up to.</summary>
    private static List<TraceRowDto> ListOf(List<SpanRecord> spans, string query, long from, long to)
    {
        var filter = new SpanPredicateEvaluator(TraceQLParser.Parse(query));
        return [.. spans
            .Where(s => s.StartTimeUnixNano >= from && s.StartTimeUnixNano <= to && filter.Evaluate(s) == true)
            .GroupBy(s => s.TraceId)
            .Select(g =>
            {
                var ordered = g.OrderBy(s => s.StartTimeUnixNano).ThenBy(s => s.SpanId.RawValue).ToList();
                var root    = ordered.FirstOrDefault(s => s.ParentSpanId.IsEmpty);
                var shown   = root ?? ordered[0];
                return new TraceRowDto
                {
                    TraceId = g.Key.ToString(), SpanId = shown.SpanId.ToString(), Name = shown.Name, ServiceName = shown.ServiceName,
                    Services = [.. ordered.Select(s => s.ServiceName).Distinct(StringComparer.OrdinalIgnoreCase)],
                    Status = ordered.Any(s => s.Status == SpanStatusCode.Error) ? "Error" : shown.Status.ToString(),
                    StartTimeUnixNano = shown.StartTimeUnixNano, DurationNanos = shown.DurationNanos, SpanCount = ordered.Count,
                    HasRoot = root is null ? null : true, PlaceNano = ordered[0].StartTimeUnixNano,
                };
            })
            .OrderByDescending(r => r.PlaceNano).ThenByDescending(r => r.TraceId, StringComparer.Ordinal)];
    }

    private static string Describe(TraceRowDto r) =>
        $"{r.TraceId} at {r.PlaceNano - BaseNano} shows {r.SpanId} {r.Name}/{r.ServiceName} {r.StartTimeUnixNano - BaseNano}+{r.DurationNanos} "
      + $"{r.Status} root={r.HasRoot} spans={r.SpanCount} "
      + string.Join(",", r.Services.Select(s => s.ToLowerInvariant()).Order(StringComparer.Ordinal));

    // ── One trace over many pages ───────────────────────────────────────────────

    /// <summary>
    /// A trace whose matching spans lie on both sides of every floor: its error is its oldest span, ten minutes below the
    /// newest. One row, on the page that reads down to that span, with the count of all and the error — where the first
    /// page used to give a row of what it had met, with no error, and each page below another of its own.
    /// </summary>
    [Fact]
    public async Task A_trace_longer_than_a_page_is_one_row_at_its_earliest_span()
    {
        var e = _store.Engine();
        Write(e, Trace(0), 1, BaseNano + Ms, name: "job", error: true, duration: 600_000 * Ms);
        for (int i = 1; i < 6_000; i++)
        {
            Write(e, Trace(i), (ulong)(i + 1), BaseNano + i * 100 * Ms);
            if (i % 1_000 == 0) Write(e, Trace(0), (ulong)(i + 10_000), BaseNano + i * 100 * Ms + 1, parent: 1, name: "step", service: $"s{i / 1_000}");
        }
        Flush(e);

        var (rows, pages) = await All(e, "{}", limit: 200);

        Assert.True(pages > 20);
        Assert.Equal(6_000, rows.Count);
        var row = Assert.Single(rows, r => r.TraceId == Trace(0).ToString());
        Assert.Same(rows[^1], row);
        Assert.Equal(("job", "Error", 6, true), (row.Name, row.Status, row.SpanCount, row.HasRoot));
        Assert.Equal(["s5", "s4", "s3", "s2", "s1", "checkout"], row.Services);   // the newest first, as a page lists them
        Assert.Equal(BaseNano + Ms, row.PlaceNano);
    }

    /// <summary>
    /// The place is of the earliest matching span, not of the span shown: under a root whose clock runs ahead of its
    /// child's the row stands where the child began, and shows the root.
    /// </summary>
    [Fact]
    public async Task The_place_is_the_earliest_span_and_the_row_the_roots()
    {
        var e = _store.Engine();
        Write(e, Trace(1), 1, BaseNano + 50 * Ms, name: "root");
        Write(e, Trace(1), 2, BaseNano + 10 * Ms, parent: 1, name: "child");
        Write(e, Trace(2), 3, BaseNano + 30 * Ms);

        var (rows, _) = await All(e, "{}", limit: 10);

        Assert.Equal([Trace(2).ToString(), Trace(1).ToString()], rows.Select(r => r.TraceId));
        Assert.Equal(("root", BaseNano + 50 * Ms, BaseNano + 10 * Ms), (rows[1].Name, rows[1].StartTimeUnixNano, rows[1].PlaceNano));
    }

    // ── An instant ──────────────────────────────────────────────────────────────

    /// <summary>More traces begin in one nanosecond than a page reads: all of them come, and those below them.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_instant_of_more_traces_than_a_page_is_not_split(bool flush)
    {
        var e = _store.Engine();
        for (int i = 0; i < 20; i++)  Write(e, Trace(i), (ulong)(i + 1), BaseNano + i * Ms);
        for (int i = 20; i < 470; i++) Write(e, Trace(i), (ulong)(i + 1), BaseNano + 100 * Ms);
        for (int i = 470; i < 480; i++) Write(e, Trace(i), (ulong)(i + 1), BaseNano + 200 * Ms);
        if (flush) Flush(e);

        var (rows, _) = await All(e, "{}", limit: 100);

        Assert.Equal(480, rows.Count);
        Assert.Equal(480, rows.Select(r => r.TraceId).Distinct().Count());
        Assert.Equal(rows.OrderByDescending(r => r.PlaceNano).ThenByDescending(r => r.TraceId, StringComparer.Ordinal), rows);
    }

    /// <summary>
    /// More spans begin in one nanosecond than a scan keeps: some of the traces there are on no page, the page says so
    /// (<see cref="TraceQueryPage.InstantCut"/>), and the pages go on below it.
    /// </summary>
    [Fact]
    public async Task An_instant_of_more_spans_than_a_scan_keeps_is_said_and_paged_past()
    {
        const int Most = 2 * TraceQLPager.MinScanSpans;
        var e = _store.Engine();
        for (int i = 0; i < 30; i++)            Write(e, Trace(i), (ulong)(i + 1), BaseNano + i * Ms);
        for (int i = 100; i < Most + 600; i++)  Write(e, Trace(i), (ulong)(i + 1), BaseNano + 100 * Ms);
        Flush(e);

        var pager = new TraceQLPager(e, TruePredicate.Instance, BaseNano, BaseNano + 1_000 * Ms);
        var rows  = new List<TraceRowDto>();
        int cuts  = 0;
        while (!pager.AtEnd)
        {
            var page = await pager.NextAsync(100, default, default);
            Assert.True(pager.Moved);
            if (page.InstantCut) { cuts++; Assert.Equal(BaseNano + 100 * Ms, page.StopFloorNano); }
            rows.AddRange(page.Rows);
        }

        Assert.Equal(1, cuts);
        Assert.Equal(30, rows.Count(r => r.PlaceNano < BaseNano + 100 * Ms));
        Assert.Equal(Most, rows.Count(r => r.PlaceNano == BaseNano + 100 * Ms));
        Assert.Equal(rows.Count, rows.Select(r => r.TraceId).Distinct().Count());
    }

    // ── What it reads ───────────────────────────────────────────────────────────

    /// <summary>A trace is read whole once, however many pages meet it while it waits; a window one scan reads out reads none by id.</summary>
    [Fact]
    public async Task A_trace_is_read_whole_once_and_not_at_all_when_one_scan_is_the_window()
    {
        var e = _store.Engine();
        for (int i = 0; i < 3_000; i++) Write(e, Trace(i), (ulong)(i + 1), BaseNano + i * Ms);
        for (int i = 0; i < 3_000; i++) Write(e, Trace(i), (ulong)(i + 5_001), BaseNano + (i + 900) * Ms, parent: (ulong)(i + 1));   // each ends 900 ms on
        Flush(e);
        var store = new Counting(e);

        var (rows, pages) = await All(store, "{}", limit: 200);

        Assert.True(pages > 5);
        Assert.Equal(3_000, rows.Count);
        Assert.All(rows, r => Assert.Equal(2, r.SpanCount));
        Assert.Equal(3_000, store.Asked.Count);
        Assert.Equal(3_000, store.Asked.Distinct().Count());

        store.Asked.Clear();
        var (few, onePage) = await All(store, "{}", limit: 200, to: BaseNano + 100 * Ms);
        Assert.Equal((101, 1), (few.Count, onePage));
        Assert.Empty(store.Asked);
    }

    /// <summary>
    /// A span the scan met and the read by id did not — a file went between the two — is not taken back: the row counts
    /// it, and stands where it began. The same for spans with no id, of a trace the read gave nothing of.
    /// </summary>
    [Fact]
    public async Task A_span_the_scan_met_is_not_lost_to_a_read_that_did_not()
    {
        var e = _store.Engine();
        for (int i = 0; i < 2_500; i++) Write(e, Trace(i), (ulong)(i + 1), BaseNano + (100 + i) * Ms);
        Write(e, Trace(9_000), 9_001, BaseNano + 9_000 * Ms);
        Write(e, Trace(9_000), 9_002, BaseNano + 9_001 * Ms, parent: 9_001, error: true);
        Write(e, Trace(9_001), 0, BaseNano + 9_002 * Ms);
        Write(e, Trace(9_001), 0, BaseNano + 9_003 * Ms);
        var store = new Counting(e) { Drop = s => s.TraceId.Equals(Trace(9_001)) || s.SpanId.RawValue == 9_002 };

        var page = await new TraceQLPager(store, TruePredicate.Instance, BaseNano, BaseNano + 10_000 * Ms).NextAsync(200, default, default);

        Assert.NotEmpty(store.Asked);
        Assert.Equal((Trace(9_001).ToString(), 2, BaseNano + 9_002 * Ms), (page.Rows[0].TraceId, page.Rows[0].SpanCount, page.Rows[0].PlaceNano));
        Assert.Equal((Trace(9_000).ToString(), 2, "Error"), (page.Rows[1].TraceId, page.Rows[1].SpanCount, page.Rows[1].Status));
    }

    // ── What it says ────────────────────────────────────────────────────────────

    /// <summary>
    /// A page with a trace's earlier spans that does not read: the row says it is not of the whole trace, and why; the
    /// rows of the traces with nothing in it say nothing. Of a file that gives nothing at all, not even which traces it
    /// has, every row says so. The page of a scan that reached the file says it of the window.
    /// </summary>
    [Theory]
    [InlineData("a damaged page", "unreadable")]
    [InlineData("a page",         "retry")]
    [InlineData("the file",       "retry")]
    public async Task A_row_of_a_trace_with_an_unreadable_part_says_so(string what, string word)
    {
        bool damaged = word == "unreadable";
        var e = _store.Engine();
        Write(e, Trace(9_000), 9_001, BaseNano);
        Write(e, Trace(9_001), 9_002, BaseNano + Ms);
        Flush(e);
        for (int i = 0; i < 2_500; i++) Write(e, Trace(i), (ulong)(i + 1), BaseNano + (1_000 + i) * Ms);
        Write(e, Trace(9_000), 9_003, BaseNano + 3_600 * Ms, parent: 9_001);
        Flush(e);
        using var held = Lose(Files(e)[0], what);

        var pager = new TraceQLPager(e, TruePredicate.Instance, BaseNano, BaseNano + 10_000 * Ms);
        var first = await pager.NextAsync(200, default, default);

        Assert.Equal((Trace(9_000).ToString(), word, 1), (first.Rows[0].TraceId, first.Rows[0].Partial, first.Rows[0].SpanCount));
        Assert.All(first.Rows.Skip(1), r => Assert.Equal(what == "the file" ? word : null, r.Partial));
        Assert.Equal((false, null), (first.Unreadable, first.RetryAboveNano));

        bool unreadable = false, retry = false;
        int  rows = first.Rows.Count;
        while (!pager.AtEnd)
        {
            var page = await pager.NextAsync(200, default, default);
            Assert.True(pager.Moved, "a file that will not open holds the pager");
            unreadable |= page.Unreadable;
            retry      |= page.RetryAboveNano is not null;
            rows       += page.Rows.Count;
        }
        Assert.Equal((damaged, !damaged, 2_501), (unreadable, retry, rows));
    }

    /// <summary>
    /// Traces over the read's limit: a row each, of the spans that were read, which says so. The pages below meet the
    /// rest of their spans; they neither make another row nor read the trace again.
    /// </summary>
    [Fact]
    public async Task A_trace_over_the_reads_limit_is_one_row_and_read_once()
    {
        var e = _store.Engine();
        for (int i = 0; i < 12_000; i++) Write(e, Trace(i % 12), (ulong)(i + 1), BaseNano + i * Ms, parent: i < 12 ? 0UL : (ulong)(i % 12 + 1));
        Flush(e);
        var store = new Counting(e) { PerTrace = 300 };

        var (rows, pages) = await All(store, "{}", limit: 200);

        Assert.True(pages > 5);
        Assert.Equal(12, rows.Select(r => r.TraceId).Distinct().Count());
        Assert.Equal(12, rows.Count);
        // Three hundred by the read, and what the scan had met besides.
        Assert.All(rows, r => { Assert.Equal("limit", r.Partial); Assert.InRange(r.SpanCount, 300, 500); });
        Assert.Equal(rows.OrderByDescending(r => r.PlaceNano), rows);
        Assert.Equal(12, store.Asked.Count);
    }

    /// <summary>A file that opens again between two pages brings the rest of a trace into view; its row is given, and stays the one.</summary>
    [Fact]
    public async Task A_file_that_opens_again_does_not_bring_a_trace_back()
    {
        var e = _store.Engine();
        Write(e, Trace(9_000), 9_001, BaseNano);
        Write(e, Trace(9_001), 9_002, BaseNano + Ms);
        Flush(e);
        for (int i = 0; i < 2_500; i++) Write(e, Trace(i), (ulong)(i + 1), BaseNano + (1_000 + i) * Ms);
        Write(e, Trace(9_000), 9_003, BaseNano + 3_600 * Ms, parent: 9_001);
        Flush(e);

        var pager = new TraceQLPager(e, TruePredicate.Instance, BaseNano, BaseNano + 10_000 * Ms);
        var rows  = new List<TraceRowDto>();
        using (Refuse(Files(e)[0])) rows.AddRange((await pager.NextAsync(200, default, default)).Rows);
        while (!pager.AtEnd) rows.AddRange((await pager.NextAsync(200, default, default)).Rows);

        Assert.Equal(2_502, rows.Count);
        Assert.Equal((Trace(9_000).ToString(), "retry"), (rows[0].TraceId, rows[0].Partial));
        Assert.Equal((Trace(9_001).ToString(), null), (rows[^1].TraceId, rows[^1].Partial));
    }

    /// <summary>And when one scan is the whole window: what the file held is missing from the rows it did make.</summary>
    [Theory]
    [InlineData("a damaged page", "unreadable")]
    [InlineData("a page",         "retry")]
    [InlineData("the file",       "retry")]
    public async Task A_window_of_one_scan_says_it_of_its_rows_too(string what, string word)
    {
        var e = _store.Engine();
        Write(e, Trace(1), 1, BaseNano);
        Flush(e);
        Write(e, Trace(1), 2, BaseNano + 1_000 * Ms, parent: 1);
        Write(e, Trace(2), 3, BaseNano + 1_001 * Ms);
        Flush(e);
        using var held = Lose(Files(e)[0], what);

        var (rows, _) = await All(e, "{}", limit: 200);

        Assert.Equal([(Trace(2).ToString(), what == "the file" ? word : null), (Trace(1).ToString(), word)], rows.Select(r => (r.TraceId, r.Partial)));
    }

    private static IDisposable? Lose(SpanSegment file, string what)
    {
        if (what == "the file") return Refuse(file);
        if (what == "a page")   return Refuse(file, file.Pages[0].Offset);
        Damage(file);
        return null;
    }

    /// <summary>A store still loading may hold more of any trace: every row says so, of one scan or of many, until it has loaded.</summary>
    [Theory]
    [InlineData(300)]
    [InlineData(3_000)]
    public async Task While_the_store_loads_every_row_may_be_a_part(int spans)
    {
        var e = _store.Engine(load: false);
        for (int i = 0; i < spans; i++) Write(e, Trace(i / 3), (ulong)(i + 1), BaseNano + i * Ms, parent: i % 3 == 0 ? 0UL : 1UL);

        var (rows, _) = await All(e, "{}", limit: 200);
        Assert.Equal(spans / 3, rows.Count);
        Assert.All(rows, r => Assert.Equal((3, "retry"), (r.SpanCount, r.Partial)));

        e.LoadColdSegments();
        (rows, _) = await All(e, "{}", limit: 200);
        Assert.Equal(spans / 3, rows.Count);
        Assert.All(rows, r => Assert.Null(r.Partial));
    }

    // ── How high, and how much ──────────────────────────────────────────────────

    /// <summary>A window with no bottom ends as any other: with the page that read it out, not with an empty one after it.</summary>
    [Fact]
    public async Task A_window_of_all_time_ends_with_its_last_page()
    {
        var e = _store.Engine();
        for (int i = 0; i < 3_000; i++) Write(e, Trace(i), (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);
        var pager = new TraceQLPager(e, TruePredicate.Instance, long.MinValue, long.MaxValue);

        int rows = 0;
        while (!pager.AtEnd)
        {
            var page = await pager.NextAsync(200, default, default);
            Assert.True(pager.Moved);
            Assert.NotEmpty(page.Rows);
            rows += page.Rows.Count;
        }
        Assert.Equal(3_000, rows);
    }

    /// <summary>
    /// A page of the list reads nothing above itself, by its scan or by id: the file is gone through once, whatever is
    /// asked of it on the way down.
    /// </summary>
    [Fact]
    public async Task A_page_deep_in_the_window_does_not_read_again_what_is_above_it()
    {
        const int Rows = 3_000, Spans = 5 * Rows;
        var e = _store.Engine(page: Rows);
        for (int i = 0; i < Spans; i++) Write(e, Trace(i / 3), (ulong)(i + 1), BaseNano + i * Ms, parent: i % 3 == 0 ? 0UL : 1UL);
        Flush(e);
        Assert.Equal(Spans / Rows, Assert.Single(Files(e)).Pages.Length);
        var pages = new List<int>();
        e._pageReadForTest = pages.Add;

        var pager = new TraceQLPager(e, TruePredicate.Instance, BaseNano, BaseNano + Spans * Ms);
        int rows  = 0;
        while (!pager.AtEnd)
        {
            pages.Clear();
            // The page above may have left traces of its own to this one: up to its top, two thousand spans higher at the most.
            long above = (pager.CursorNano - BaseNano) / Ms + TraceQLPager.MinScanSpans;
            var  page  = await pager.NextAsync(200, default, default);
            Assert.All(page.Rows, r => Assert.True(r.SpanCount == 3 || r.TraceId == Trace((Spans - 1) / 3).ToString()));
            Assert.All(pages, p => Assert.True(p <= above / Rows, $"page {p} of the file read by a page of the list that begins at span {above}"));
            rows += page.Rows.Count;
        }
        Assert.Equal((Spans + 2) / 3, rows);
    }

    /// <summary>
    /// Unless something above was passed unread: a trace met below it has its spans there read for, or is said to lack them.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_part_of_a_trace_in_a_file_the_scan_passed_unread_is_looked_for_again(bool damaged)
    {
        var e = _store.Engine();
        Write(e, Trace(9_000), 9_001, BaseNano);
        for (int i = 0; i < 2_500; i++) Write(e, Trace(i), (ulong)(i + 1), BaseNano + (1_000 + i) * Ms);
        Flush(e);
        Write(e, Trace(9_000), 9_002, BaseNano + 5_000 * Ms, parent: 9_001);
        Flush(e);
        if (damaged) Damage(Files(e)[1]);

        var pager = new TraceQLPager(e, TruePredicate.Instance, BaseNano, BaseNano + 10_000 * Ms);
        var rows  = new List<TraceRowDto>();
        using (damaged ? null : Refuse(Files(e)[1])) rows.AddRange((await pager.NextAsync(200, default, default)).Rows);
        while (!pager.AtEnd) rows.AddRange((await pager.NextAsync(200, default, default)).Rows);

        Assert.Equal(2_501, rows.Count);
        Assert.Equal((Trace(9_000).ToString(), damaged ? 1 : 2, damaged ? "unreadable" : null),
                     (rows[^1].TraceId, rows[^1].SpanCount, rows[^1].Partial));
    }

    /// <summary>The same of a store that was still loading when the scan passed: what it had not come to yet is above.</summary>
    [Fact]
    public async Task A_part_of_a_trace_the_store_had_not_loaded_is_looked_for_again()
    {
        var e = _store.Engine();
        Write(e, Trace(9_000), 9_002, BaseNano + 5_000 * Ms, parent: 9_001);
        Flush(e);
        e.Dispose();
        e = _store.Engine(load: false);
        Write(e, Trace(9_000), 9_001, BaseNano);
        for (int i = 0; i < 2_500; i++) Write(e, Trace(i), (ulong)(i + 1), BaseNano + (1_000 + i) * Ms);

        var pager = new TraceQLPager(e, TruePredicate.Instance, BaseNano, BaseNano + 10_000 * Ms);
        var rows  = (await pager.NextAsync(200, default, default)).Rows.ToList();
        Assert.All(rows, r => Assert.Equal("retry", r.Partial));
        e.LoadColdSegments();
        while (!pager.AtEnd) rows.AddRange((await pager.NextAsync(200, default, default)).Rows);

        Assert.Equal((Trace(9_000).ToString(), 2, null), (rows[^1].TraceId, rows[^1].SpanCount, rows[^1].Partial));
    }

    /// <summary>More traces under way at once than rows are kept: those not kept are met again lower down, and are whole there too.</summary>
    [Fact]
    public async Task Rows_there_is_no_room_to_keep_are_read_again_whole()
    {
        var e = _store.Engine();
        const int Traces = TraceQLPager.MaxDeferred + 1_500;
        for (int i = 0; i < 2 * Traces; i++) Write(e, Trace(i % Traces), (ulong)(i + 1), BaseNano + i * Ms, parent: i < Traces ? 0UL : 1UL);
        Flush(e);

        // A thousand spans a page: the first pages meet each a thousand traces by their last spans, and none of its first.
        var pager = new TraceQLPager(e, TruePredicate.Instance, BaseNano, BaseNano + 2 * Traces * Ms);
        var rows  = new List<TraceRowDto>();
        while (!pager.AtEnd) rows.AddRange((await pager.NextAsync(1_000, new SpanScanLimits(1_000, default), default)).Rows);

        Assert.Equal(Enumerable.Range(0, Traces).Select(k => Trace(Traces - 1 - k).ToString()), rows.Select(r => r.TraceId));
        Assert.All(rows, r => Assert.Equal((2, null), (r.SpanCount, r.Partial)));
    }

    // ── How it stops ────────────────────────────────────────────────────────────

    /// <summary>
    /// Stopped before it read anything it gives nothing and has not moved; stopped while it reads the traces whole it
    /// gives no row of a part of one. Asked again, it goes on, and nothing is missing.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true,  true)]
    [InlineData(true,  false)]
    public async Task Stopped_it_gives_no_part_of_a_trace_and_goes_on_when_asked(bool inTheReadById, bool longTraces)
    {
        // Long: a trace's three spans three seconds apart, so that the pages below the stopped one meet it again. Short:
        // three milliseconds, all above the floor the scan came down to — only the page itself can have it.
        var e = _store.Engine();
        for (int i = 0; i < 9_000; i++)
            Write(e, Trace(longTraces ? i % 3_000 : i / 3), (ulong)(i + 1), BaseNano + i * Ms, parent: (longTraces ? i < 3_000 : i % 3 == 0) ? 0UL : 1UL);
        Flush(e);
        var pager = new TraceQLPager(e, TruePredicate.Instance, BaseNano, BaseNano + 10_000 * Ms);
        using var stop = new CancellationTokenSource();
        // The store is looked at twice for a page: by its scan, and then by the read by id.
        int looks = 0;
        if (inTheReadById) e._searchSnapshotTakenForTest = () => { if (++looks == 2) stop.Cancel(); };
        else               stop.Cancel();

        var stopped = await pager.NextAsync(200, new SpanScanLimits(0, stop.Token), default);
        e._searchSnapshotTakenForTest = null;

        Assert.Empty(stopped.Rows);
        Assert.Equal(SpanScanStop.Time, stopped.StopCause);
        Assert.False(pager.AtEnd);
        Assert.Equal(inTheReadById, pager.Moved);

        var rows = new List<TraceRowDto>();
        while (!pager.AtEnd) rows.AddRange((await pager.NextAsync(200, default, default)).Rows);
        Assert.Equal(3_000, rows.Count);
        Assert.All(rows, r => Assert.Equal(3, r.SpanCount));
    }

    /// <summary>
    /// The rows that wait, for a caller that asks for no more pages: whole, the newest first, below every row it has —
    /// and given once.
    /// </summary>
    [Fact]
    public async Task The_rows_that_wait_are_whole_and_given_once()
    {
        var e = _store.Engine();
        for (int i = 0; i < 9_000; i++) Write(e, Trace(i % 3_000), (ulong)(i + 1), BaseNano + i * Ms, parent: i < 3_000 ? 0UL : (ulong)(i % 3_000 + 1));
        var pager = new TraceQLPager(e, TruePredicate.Instance, BaseNano, BaseNano + 10_000 * Ms);

        var page    = await pager.NextAsync(200, default, default);
        var waiting = pager.TakeWaiting();

        Assert.Empty(page.Rows);   // every trace of the page began six seconds below it
        Assert.Equal(200, waiting.Count);
        Assert.All(waiting, r => Assert.Equal(3, r.SpanCount));
        Assert.Equal(waiting.OrderByDescending(r => r.PlaceNano), waiting);
        Assert.Empty(pager.TakeWaiting());
    }

    /// <summary>
    /// The list a request is answered with whole, when its scans are spent before it is full: every trace of the window
    /// began far below them, and the ones read are on it, not none.
    /// </summary>
    [Fact]
    public async Task A_list_whose_scans_are_spent_is_filled_with_the_rows_that_waited()
    {
        var e = _store.Engine();
        for (int i = 0; i < 9_000; i++) Write(e, Trace(i % 3_000), (ulong)(i + 1), BaseNano + i * Ms, parent: i < 3_000 ? 0UL : (ulong)(i % 3_000 + 1));

        Task<List<TraceRowDto>> List(int limit, int budget) => TraceQueryEndpointMapper.NewestTracesAsync(
            e, TruePredicate.Instance, At(BaseNano), At(BaseNano + 10_000 * Ms), limit, default, budget);

        var spent = await List(100, budget: 2_000);
        Assert.Equal(100, spent.Count);
        Assert.All(spent, r => Assert.Equal(3, r.SpanCount));
        Assert.Equal(spent.OrderByDescending(r => r.PlaceNano), spent);

        var full = await List(100, budget: 100_000);
        Assert.Equal(Enumerable.Range(0, 100).Select(k => Trace(2_999 - k).ToString()), full.Select(r => r.TraceId));

        // And while there are scans to spend it is not the first page's: that one met traces that began long before others.
        for (int i = 0; i < 3_000; i++) Write(e, Trace(5_000 + i), (ulong)(20_000 + i), BaseNano + (3_000 + i) * Ms + Ms / 2);
        full = await List(100, budget: 100_000);
        Assert.Equal(Enumerable.Range(0, 100).Select(k => Trace(7_999 - k).ToString()), full.Select(r => r.TraceId));

        static DateTimeOffset At(long nano) => DateTimeOffset.FromUnixTimeMilliseconds(nano / Ms);
    }

    /// <summary>
    /// A LIST LOOKS AS DEEP INTO LONG TRACES AS INTO SHORT ONES: it has every trace that is met among as many of the newest spans as it
    /// may pass. A file keeps each trace together, so as many of its pages reach over one moment as there are traces under way,
    /// and a scan asks about all of them to come down by a few spans. Counted by that, what the list may look at was spent on the first
    /// traces of the window, and it ended there without a word.
    /// </summary>
    /// <param name="apart">Milliseconds from the beginning of one trace to that of the next; each takes a second.</param>
    [Theory]
    [InlineData(100)]
    [InlineData(1)]
    public async Task A_list_looks_as_deep_into_long_traces_as_into_short_ones(int apart)
    {
        const int Traces = 40, Spans = 300, Budget = 6_000;
        var (e, spans) = LongTraces(Traces, Spans, apart);
        int  met       = spans.OrderByDescending(static s => s.Start).Take(Budget).Select(static s => s.Trace).Distinct().Count();
        Assert.True(met > Traces / 2 && e.ColdSegmentsForTest[0].Pages.Length > Traces / 4, $"{met} traces are met in {e.ColdSegmentsForTest[0].Pages.Length} pages");

        var list = await ListOf(e, met, Budget);

        Assert.Equal(Enumerable.Range(1, met).Select(k => Trace(Traces - k).ToString()), list.Select(static r => r.TraceId));
        Assert.All(list, static r => Assert.Equal((Spans, null), (r.SpanCount, r.Partial)));
    }

    /// <summary>The same list has a bound for its work too: what it goes through by its scans and by its reads by id, counted together.</summary>
    [Fact]
    public async Task A_list_of_long_traces_goes_through_no_more_than_it_may()
    {
        const int Traces = 40, Spans = 300, Budget = 3_000;
        var (e, _) = LongTraces(Traces, Spans, apart: 1);
        var file   = e.ColdSegmentsForTest[0];
        long asked = 0;
        int  looks = 0;
        e._pageReadForTest            = page => asked += file.Pages[page].Rows;
        e._searchSnapshotTakenForTest = () => looks++;

        await ListOf(e, Traces, Budget);
        long free = asked;
        (asked, looks) = (0, 0);
        var list = await ListOf(e, Traces, Budget, maxRows: 9_000);

        output.WriteLine($"{asked} spans gone through in {looks} looks, {list.Count} rows; {free} when it may go through all");
        Assert.InRange(asked, 9_000, 20_000);
        Assert.True(free > 2 * asked);
        Assert.InRange(list.Count, 1, Traces - 1);
    }

    /// <summary>
    /// The reads by id are counted into that work: of long traces in which the filter is asked about few spans they are nearly all of it.
    /// </summary>
    [Fact]
    public async Task The_reads_by_id_of_a_list_count_against_what_it_may_go_through()
    {
        const int Traces = 40, Spans = 300, Budget = 60;
        var (e, _) = LongTraces(Traces, Spans, apart: 1, errorEvery: 100);
        int looks = 0;
        e._searchSnapshotTakenForTest = () => looks++;

        await ListOf(e, Traces, Budget, query: "{ status = error }");
        int free = looks;
        looks = 0;
        // More than all its scans ask about, and less than one page's reads by id.
        await ListOf(e, Traces, Budget, maxRows: 600, query: "{ status = error }");

        output.WriteLine($"{looks} looks; {free} when it may go through all");
        Assert.Equal(2, looks);                                  // one page: its scan, and its read by id
        Assert.True(free > looks);
    }

    /// <summary>A list ends once its scans have passed what they may, though it has room for more rows and its work has not run out.</summary>
    [Fact]
    public async Task A_list_ends_when_its_scans_have_passed_what_they_may()
    {
        const int Traces = 3_000, Budget = 2_000;
        var e = _store.Engine();
        for (int i = 0; i < Traces; i++) Write(e, Trace(i), (ulong)(i + 1), BaseNano + i * Ms);

        var list = await ListOf(e, limit: 5_000, Budget);

        Assert.InRange(list.Count, Budget - 200, Budget + 200);
    }

    /// <summary>One file of traces as long as each other, one begun after the other. And its spans.</summary>
    private (TraceStorageEngine Engine, List<(int Trace, long Start)> Spans) LongTraces(int traces, int each, int apart, int errorEvery = 0)
    {
        var e     = _store.Engine();
        var spans = new List<(int Trace, long Start)>();
        ulong id  = (ulong)traces;
        for (int i = 0; i < each; i++)
            for (int t = 0; t < traces; t++)
            {
                long start = BaseNano + t * apart * Ms + i * 1_000 * Ms / each;
                spans.Add((t, start));
                Write(e, Trace(t), i == 0 ? (ulong)(t + 1) : ++id, start, parent: i == 0 ? 0UL : (ulong)(t + 1),
                      error: errorEvery > 0 && i % errorEvery == errorEvery - 1);
            }
        Flush(e);
        Assert.Single(e.ColdSegmentsForTest);
        return (e, spans);
    }

    private static Task<List<TraceRowDto>> ListOf(TraceStorageEngine e, int limit, int budget, long maxRows = 5_000_000, string? query = null) => TraceQueryEndpointMapper.NewestTracesAsync(
        e, query is null ? TruePredicate.Instance : TraceQLParser.Parse(query),
        DateTimeOffset.FromUnixTimeMilliseconds(BaseNano / Ms), DateTimeOffset.FromUnixTimeMilliseconds(BaseNano / Ms + 60_000),
        limit, default, budget, maxRows);

    /// <summary>
    /// The reads by id of one list are bounded together: a list has no deadline, and each of its pages may go through as
    /// many rows as a page may. What was read whole by then is on it.
    /// </summary>
    [Fact]
    public async Task A_list_whose_reads_by_id_are_spent_ends_with_what_it_has()
    {
        var e = _store.Engine();
        for (int i = 0; i < 9_000; i++) Write(e, Trace(i % 3_000), (ulong)(i + 1), BaseNano + i * Ms, parent: i < 3_000 ? 0UL : (ulong)(i % 3_000 + 1));
        Flush(e);
        int looks = 0;
        e._searchSnapshotTakenForTest = () => looks++;

        Task<List<TraceRowDto>> List(long maxRows) => TraceQueryEndpointMapper.NewestTracesAsync(
            e, TruePredicate.Instance, DateTimeOffset.FromUnixTimeMilliseconds(BaseNano / Ms),
            DateTimeOffset.FromUnixTimeMilliseconds(BaseNano / Ms + 10_000), 100, default, maxRows: maxRows);

        var one = await List(maxRows: 1);
        Assert.Equal((100, 2), (one.Count, looks));   // one page: its scan, and its read by id
        Assert.All(one, r => Assert.Equal(3, r.SpanCount));

        looks = 0;
        var full = await List(maxRows: 1_000_000);
        Assert.True(looks > 2);
        Assert.Equal(Enumerable.Range(0, 100).Select(k => Trace(2_999 - k).ToString()), full.Select(r => r.TraceId));
    }

    /// <summary>The query's matches are timed against one budget over all its pages, the reads by id among them.</summary>
    [Fact]
    public async Task The_pages_and_the_reads_by_id_share_the_querys_budget()
    {
        var e = _store.Engine();
        for (int i = 0; i < 3_000; i++) Write(e, Trace(i), (ulong)(i + 1), BaseNano + i * Ms);
        var spent  = new TraceQLMatchBudget();
        var pager  = new TraceQLPager(e, TraceQLParser.Parse("{ name =~ \"GET.*\" }"), BaseNano, BaseNano + 10_000 * Ms, spent);
        await pager.NextAsync(200, default, default);
        long one = spent.MatchesForTest;
        await pager.NextAsync(200, default, default);

        // The scan's two thousand spans at the least, and the two hundred traces read whole; the next page's on top.
        Assert.True(one >= TraceQLPager.MinScanSpans + 200, $"{one} matches charged");
        Assert.True(spent.MatchesForTest >= one + 200, $"{spent.MatchesForTest} matches charged after {one}");
    }

    /// <summary>
    /// A row shows a method and a path, of one span of its trace. The scan behind a page of rows says so and is handed no more of any span, out of memory and out of
    /// a file alike: it keeps ten spans for each row, and some have a map of many kilobytes.
    /// </summary>
    [Theory]
    [InlineData("hot")]
    [InlineData("flushed")]
    public async Task The_scan_behind_a_page_has_of_a_span_what_a_row_shows(string where)
    {
        byte[] map = Attrs(("db.statement", new string('s', 5_000)), ("http.request.method", "PUT"), ("order.id", "7"), ("http.route", "/orders/{id}"), ("url.path", "/orders/7"));
        var e = _store.Engine();
        for (int i = 0; i < 300; i++) Write(e, Trace(i / 3), (ulong)(i + 1), BaseNano + i * Ms, parent: i % 3 == 0 ? 0UL : (ulong)(i / 3 * 3 + 1), attrs: map);
        if (where == "flushed") Flush(e);

        var store = new Counting(e);
        long to   = BaseNano + 1_000 * Ms;
        foreach (string query in new[] { "{}", "{ .order.id = \"7\" }", "{ .db.statement =~ \"s+\" }" })
        {
            store.Scanned.Clear();
            var pager = new TraceQLPager(store, TraceQLParser.Parse(query), BaseNano, to);
            var rows  = (await pager.NextAsync(200, default, default)).Rows;
            Assert.Equal(300, store.Scanned.Count);
            rows.AddRange((await TraceQLExecutor.ExecuteAsync(store, TraceQLParser.Parse(query), DateTimeOffset.FromUnixTimeMilliseconds(BaseNano / Ms), DateTimeOffset.FromUnixTimeMilliseconds(to / Ms), 200, default)).Rows);
            Assert.Equal(600, store.Scanned.Count);

            Assert.Equal(200, rows.Count);
            Assert.All(rows, static r => Assert.Equal(("PUT", "/orders/7", 3), (r.HttpMethod, r.HttpPath, r.SpanCount)));
            Assert.All(store.Scanned, static s => Assert.Equal(["http.request.method", "http.route", "url.path"], s.Attributes!.Keys.Order(StringComparer.Ordinal)));
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private static async Task<(List<TraceRowDto> Rows, int Pages)> All(ITraceProvider store, string query, int limit, long? to = null)
    {
        var pager = new TraceQLPager(store, TraceQLParser.Parse(query), BaseNano, to ?? BaseNano + 3_600_000 * Ms);
        var rows  = new List<TraceRowDto>();
        int pages = 0;
        while (!pager.AtEnd)
        {
            if (++pages > 2_000) throw new Xunit.Sdk.XunitException("the pager does not reach the window's bottom");
            rows.AddRange((await pager.NextAsync(limit, default, default)).Rows);
        }
        return (rows, pages);
    }

    /// <summary>The store, telling which traces it is asked for by id; dropping spans from that read, or holding it to fewer of a trace.</summary>
    private sealed class Counting(ITraceProvider store) : ITraceProvider
    {
        public List<TraceId> Asked { get; } = [];
        public List<SpanRecord> Scanned { get; } = [];
        public Func<SpanRecord, bool>? Drop { get; init; }
        public int? PerTrace { get; init; }

        public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default) => store.GetTraceAsync(traceId, ct);

        public async IAsyncEnumerable<SpanRecord> ScanSpansAsync(SpanScan scan, SpanScanFloor floor, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var s in store.ScanSpansAsync(scan, floor, ct))
            {
                Scanned.Add(s);
                yield return s;
            }
        }

        public async IAsyncEnumerable<SpanRecord> ReadTracesAsync(
            TraceRead read, TraceReadReport report, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Asked.AddRange(read.TraceIds);
            if (PerTrace is { } max)
                read = new TraceRead
                {
                    TraceIds = read.TraceIds, FromNano = read.FromNano, ToNano = read.ToNano, Predicate = read.Predicate,
                    MaxSpansPerTrace = max, Stop = read.Stop,
                };
            await foreach (var s in store.ReadTracesAsync(read, report, ct))
                if (Drop?.Invoke(s) != true) yield return s;
        }

        public IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null,
            SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null,
            short? httpStatusCode = null, int limit = 200, IReadOnlyList<AttrHint>? attrHints = null,
            bool rootOnly = false, SpanScanFloor? scanFloor = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
