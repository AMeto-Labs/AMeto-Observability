using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;

namespace Ameto.Storage.Tests;

/// <summary>The rows of the list, of traces of which it is not known, or not said, what belongs together.</summary>
public sealed partial class SpanSegmentJoinTests
{
    /// <summary>
    /// Two parts of a trace lie on one page. That the earlier one has its row elsewhere is said by an outline alone, of a time the list is not of, and that cannot be read for
    /// the moment. The list has all rows above the page, and says that it goes no further down than that.
    /// </summary>
    [Fact]
    public void A_list_is_whole_down_to_the_page_of_which_it_could_not_be_told_what_is_in_other_rows()
    {
        var life   = new Life();
        var others = new RandomSpans(6);
        for (int day = 0; day <= 4; day++)
        {
            long at = Noon + day * Day;
            if (day is 0 or 3) Flush(life, [Span(Job, (ulong)day * 10 + 1, 99, "worker", at), Span(Job, (ulong)day * 10 + 2, 99, "worker", at + Second)]);
            Flush(life, [.. others.Next(3, at + Hour, 60), .. day == 0 ? [Span(Job, 3, 99, "worker", at + Hour)] : Array.Empty<SpanRecord>()], written: at + 2 * Hour);
        }
        var page = Merge(life, Large, [.. life.Files.FindAll(static file => file.Facts.Spans == 2)]);
        Assert.Equal((1, 4L), (page.Pages.Length, page.Facts.Spans));
        var says = Assert.Single(life.Files, static file => OutlinesOf(file).Exists(static outline => outline.Id.Equals(Job)));

        long from = Noon + 3 * Day - Hour, to = Noon + 3 * Day + 2 * Hour;
        says.ReadingForTest = at => { if (at == says.Outlines[0].Offset) throw new IOException("not now"); };
        var short_ = Read();
        Assert.Equal((3, true, Noon + 3 * Day + Second + 1), (short_.Rows.Count, short_.Capped, short_.ScanFloorNano));
        Assert.DoesNotContain(short_.Rows, static row => row.TraceId.Equals(Job));
        says.ReadingForTest = null;
        var whole = Read();
        Assert.Equal((4, false), (whole.Rows.Count, whole.Capped));
        Assert.Equal(2u, Assert.Single(whole.Rows, static row => row.TraceId.Equals(Job)).SpanCount);

        TraceListPage Read()
        {
            using var list = new TraceListRead(new TraceListAsk(from, to, null, null, null, null, null, 10), Listed(life.Files), new Dictionary<TraceId, TraceOutline>(), null, static (_, _) => false);
            return list.Read(default, default);
        }
    }

    /// <summary>
    /// A flush could read some rows of a trace and not what the same file says of the rest. There are two outlines then with as many spans, that share some of them. One of the two is
    /// gone by, and the rows that are not of its time count beside it.
    /// </summary>
    [Fact]
    public void Of_two_outlines_that_say_as_much_and_share_spans_one_is_gone_by()
    {
        var life = new Life();
        Flush(life, [Span(Job, 1, 99, "worker", Noon), Span(Job, 2, 99, "worker", Noon + Second)]);
        Flush(life, [Span(Job, 3, 99, "worker", Noon + 10 * Second)]);
        SpanRecord[] more = [Span(Job, 4, 99, "worker", Noon + 20 * Second), Span(Job, 5, 99, "worker", Noon + 21 * Second)];
        SpanSegment first = life.Files[0], second = life.Files[1];
        first.ReadingForTest  = static _ => throw new IOException("not now");
        second.ReadingForTest = at => { if (at == second.Outlines[0].Offset) throw new IOException("not now"); };
        life.Files.Add(Held(SpanFlush.Write(NewPath(), more.InMemory(), Listed(life.Files), pools: null, zstdQuality: 1, written: Noon + 22 * Second, unread: static (_, _) => { }, pageSize: Small)));
        life.Flushed.AddRange(more);
        first.ReadingForTest = second.ReadingForTest = null;
        Assert.Equal([(3u, Noon), (3u, Noon + 10 * Second)], life.Files.SelectMany(OutlinesOf).Select(static outline => ((uint)outline.SpanCount, outline.FirstStart)));
        AssertSays(life, volume: false, calls: false);
        Flush(life, [Span(Job, 6, 99, "worker", Noon + 30 * Second)]);
        AssertSays(life, volume: false, calls: false);
    }

    /// <summary>
    /// A flush could not look for a trace and has it on two pages, and so has an outline of its own spans alone. In the file it is merged into, a span of before lies on one page with the last of
    /// those: that one is in no outline's time, and counts beside it.
    /// </summary>
    /// <param name="at">When that span started. The flush had those of a minute.</param>
    [Theory]
    [InlineData(-1)]
    [InlineData(61)]
    public void A_span_that_lies_beside_those_of_an_outline_counts_too(int at)
    {
        var life = new Life();
        Flush(life, [Span(Job, 100, 99, "worker", Noon + at * Second)]);
        Flush(life, [.. Enumerable.Range(0, 33).Select(static i => Span(Job, (ulong)i + 1, 99, "worker", Noon + i * Second))], fault: static () => new IOException("not now"), written: Noon + 2 * Minute);
        var one = Merge(life);
        Assert.Equal([2, 32], one.Pages.Select(static page => page.Rows).Order());
        Assert.Equal(33, Assert.Single(OutlinesOf(one)).SpanCount);
        AssertSays(life, volume: false, calls: false);
    }

    /// <summary>
    /// A trace has spans in memory, and some on a page that these are not of: some file could not be read when they were looked for. What is on the page beside the time of the others counts beside them,
    /// and what is of that time does not count twice.
    /// </summary>
    [Fact]
    public void What_is_in_memory_takes_from_a_page_what_is_of_its_time_alone()
    {
        SpanSegment[] files = [Written(Noon, [], [.. new[] { 0, 1, 5, 6 }.Select(static hour => Span(Job, (ulong)hour + 1, 99, "worker", Noon + hour * Hour))])];
        foreach (var (from, to, rows) in new[] { (5, 7, new[] { (100L, 5), (2L, 0) }), (1, 5, [(100L, 1), (2L, 0)]), (0, 6, [(100L, 0)]), (-2, 0, [(3L, 1), (100L, -2)]), (7, 9, [(100L, 7), (4L, 0)]) })
        {
            var unflushed = new Dictionary<TraceId, TraceOutline> { [Job] = OutlineOf(Job, 0, 100, Noon + from * Hour, Noon + to * Hour) };
            using (var list = new TraceListRead(new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, 10), files, Copied(unflushed), null, static (_, ex) => throw ex))
                Assert.Equal((uint)rows.Sum(static row => row.Item1), Assert.Single(list.Read(default, default).Rows, static row => row.TraceId.Equals(Job)).SpanCount);
            if (from != -2) Assert.Equal(rows.Select(static row => (row.Item1, Noon + row.Item2 * Hour)), RowsOf([.. files], Job, long.MinValue, long.MaxValue, unflushed));
        }
    }

    /// <summary>
    /// Of the traces that are cut there may be any number, and those are forgotten that the pages to come are not about. That is not so of one that is above the walk already: a page
    /// is read where its last trace begins, and may have spans of another that go on for hours after that.
    /// </summary>
    /// <param name="inBetween">The many are read when that page is, for the trace that comes before the other.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Of_the_traces_that_are_cut_the_list_remembers_those_that_its_pages_are_about(bool inBetween)
    {
        List<SpanRecord> spans = [Span(Job, 1, 99, "worker", Noon), Span(Job, 2, 99, "worker", Noon + 5 * Hour), Span(Job, 3, 99, "worker", Noon + 6 * Hour),
                                  Span(new TraceId(5, 5), 1, 2, "worker", Noon + 20 * Minute), Span(new TraceId(5, 5), 2, 0, "shop", Noon + Hour)];
        // What other pages there are comes after that one, and is no reason to remember anything.
        List<SpanSegment> files = [Written(Noon + Hour, [], spans), Written(Noon - Hour, [OutlineOf(Job, 2, 100, Noon + 5 * Hour, Noon + 6 * Hour)])];
        ulong others = 0;
        for (int f = 0; f < 6; f++)
        {
            long at = Noon + (inBetween ? (30 + f) * Minute : (3 + 8 * f) * Hour);
            files.Add(Written(Noon - Hour, [.. Enumerable.Range(0, 3 * OutlineBlock.MostTraces).Select(i => OutlineOf(new TraceId(6, ++others), 1, 7, at + i, at + i + Second))]));
        }
        using var list = new TraceListRead(new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, 100_000), Listed(files), new Dictionary<TraceId, TraceOutline>(), null, static (_, ex) => throw ex);
        var rows = list.Read(default, default).Rows;
        Assert.Equal((int)others + files.Count + 2, rows.Count);
        Assert.Equal(101u, Assert.Single(rows, static row => row.TraceId.Equals(Job)).SpanCount);
        if (!inBetween) Assert.InRange(list.CutForTest, 1, 5 * OutlineBlock.MostTraces);
    }

    /// <summary>
    /// A page has spans of the time of two outlines, and one more than a day after. To know whether an outline has its row a block is read that the walk had not come to yet, and what is remembered
    /// of the trace has another order after that. The other one is asked about all the same: it has no row, for the sake of one that begins after the window.
    /// </summary>
    [Fact]
    public void Of_each_outline_a_page_has_spans_of_it_is_known_whether_it_has_its_row()
    {
        List<SpanSegment> files =
        [
            Written(Noon + 10 * Hour, [], [.. new[] { 10, 11, 20, 21, 50 }.Select(static hour => Span(Job, (ulong)hour, 99, "worker", Noon + hour * Hour))]),
            Written(Noon, [Of(1, 1, 2), Of(5, 8, 11), Of(4, 20, 30)]),
            Written(Noon, [Of(2, 1, 3), OutlineOf(new TraceId(6, 6), 9, 1, Noon + Hour, Noon + 9 * Hour)]),
            Written(Noon, [Of(9, 25, 40)]),
        ];
        using var list = new TraceListRead(new TraceListAsk(long.MinValue, Noon + 22 * Hour, null, null, null, null, null, 100), Listed(files), new Dictionary<TraceId, TraceOutline>(), null, static (_, ex) => throw ex);
        Assert.Equal(500u + 200 + 3, Assert.Single(list.Read(default, default).Rows, static row => row.TraceId.Equals(Job)).SpanCount);

        static TraceOutline Of(int made, int from, int to) => OutlineOf(Job, made, made * 100L, Noon + from * Hour, Noon + to * Hour);
    }

    /// <summary>A trace has three roots that start at once and last as long. Which of them its row is of goes neither by how they came nor by where they lie: it stays when they are written, and when files are merged.</summary>
    [Fact]
    public void Of_roots_that_are_alike_a_trace_has_the_same_one_wherever_they_lie()
    {
        foreach (int[] order in Orders(3))
        {
            SpanRecord[] roots = [.. order.Select(static i => Span(Job, (ulong)i + 1, 0, $"service {i}", Noon, name: $"root {i}"))];
            for (int flushed = 0; flushed <= 3; flushed++)
            {
                string what = $"{string.Join(' ', order)}, {flushed} of them in files";
                var atOnce  = new Life();
                if (flushed > 0) Flush(atOnce, [.. roots[..flushed]]);
                AssertSays(atOnce, roots[flushed..], what: what);

                var apart = new Life();
                foreach (var root in roots[..flushed]) Flush(apart, [root]);
                AssertSays(apart, roots[flushed..], what: $"{what} of their own");
                if (flushed < 2) continue;
                Merge(apart);
                AssertSays(apart, roots[flushed..], what: $"{what}, merged");
            }
        }
    }

    /// <summary>A trace whose root has not come goes by the service of its first span, in whichever file that lies; and by its root's as soon as there is one.</summary>
    [Fact]
    public void A_trace_without_a_root_goes_by_the_service_of_its_first_span()
    {
        SpanRecord[] spans = [Span(Job, 2, 1, "first", Noon), Span(Job, 3, 1, "second", Noon + Minute), Span(Job, 4, 1, "third", Noon + 2 * Minute)];
        var root = Span(Job, 1, 0, "root", Noon + 3 * Minute);
        foreach (int[] order in Orders(3))
        {
            var life = new Life();
            foreach (int i in order) Flush(life, [spans[i]]);
            Assert.Equal("first", Service(life));
            Merge(life);
            Assert.Equal("first", Service(life));
            Flush(life, [root]);
            Assert.Equal("root", Service(life));
            Merge(life);
            Assert.Equal("root", Service(life));
        }

        static string Service(Life life) => List(life, long.MinValue, long.MaxValue).ServiceName;
    }

    // ── Several outlines of one trace ──────────────────────────────────────

    /// <summary>
    /// A trace whose first spans have gone with their term was counted anew, and what was made of that begins later than the outlines of before, which lie in files that are there still. A row has
    /// each that no newer one meets, be that one gone by itself. It is the same rows in every window, whichever files they are in, and when these are merged.
    /// </summary>
    /// <param name="outlines">Each as when it was made, and the hours of its first span and its last.</param>
    /// <param name="rows">Those that have a row.</param>
    [Theory]
    [InlineData("1:0-10 2:8-20",         "2:8-20")]
    [InlineData("1:0-10 2:8-20 3:18-30", "3:18-30")]               // the second has none, and the first has none for its sake
    [InlineData("1:0-10 2:20-30 3:9-21", "3:9-21")]
    [InlineData("3:0-10 4:20-30 2:9-21", "3:0-10 4:20-30")]
    [InlineData("1:0-30 2:12-13",        "2:12-13")]
    [InlineData("1:0-30 2:0-30",         "2:0-30")]
    [InlineData("1:0-12 2:12-13",        "2:12-13")]               // both have the first span of the second, and the last of the first
    [InlineData("1:0-11 2:12-13",        "1:0-11 2:12-13")]
    [InlineData("1:0-10 2:5-20 3:5-20",  "3:5-20")]
    public void Of_outlines_that_meet_the_newest_has_the_row(string outlines, string rows)
    {
        var said = Array.ConvertAll(outlines.Split(' '), Parse);
        var life = new Life();
        foreach (int[] places in Orders(said.Length))
        {
            life.Files.Clear();
            for (int i = 0; i < said.Length; i++) life.Files.Add(Written(Noon + (6 + 6 * places[i]) * Hour, [OutlineOf(said[i])]));
            AssertRows($"placed {string.Join(' ', places)}");
            Merge(life);
            AssertRows($"placed {string.Join(' ', places)}, merged");
        }
        life.Files.Clear();
        life.Files.Add(Written(Noon + 6 * Hour, Array.ConvertAll(said, OutlineOf)));
        AssertRows("all in one file");

        void AssertRows(string what)
        {
            var expected = Array.ConvertAll(rows.Split(' '), Parse);
            for (int from = -1; from <= 31; from += 4)
                for (int to = from; to <= 31; to++)
                {
                    var its = expected.Where(row => row.From >= from && row.From <= to).OrderByDescending(static row => row.From).Select(static row => (row.Made * 100L, row.From));
                    var came = RowsOf(life.Files, Job, Noon + from * Hour, Noon + to * Hour).Select(static row => (row.Spans, (int)((row.At - Noon) / Hour)));
                    Assert.True(its.SequenceEqual(came), $"{what}, hours {from} to {to}: {string.Join(' ', came)}");
                }
        }

        static (int Made, int From, int To) Parse(string outline)
        {
            int[] its = Array.ConvertAll(outline.Split(':', '-'), static number => int.Parse(number, System.Globalization.CultureInfo.InvariantCulture));
            return (its[0], its[1], its[2]);
        }

        static TraceOutline OutlineOf((int Made, int From, int To) its) => SpanSegmentJoinTests.OutlineOf(Job, its.Made, its.Made * 100L, Noon + its.From * Hour, Noon + its.To * Hour);
    }

    /// <summary>The row of an outline is where its root began, which may be long after its first span. A newer one that ended before that takes it all the same, though the list has not come down to that.</summary>
    [Fact]
    public void An_outline_is_held_against_those_that_end_below_its_row()
    {
        var older = OutlineOf(Job, 1, 100, Noon, Noon + 30 * Hour);
        (older.Rooted, older.RootStart) = (true, Noon + 25 * Hour);
        Assert.Equal([(200L, Noon + 12 * Hour)], RowsOf([Written(Noon, [older]), Written(Noon, [OutlineOf(Job, 2, 200, Noon + 12 * Hour, Noon + 13 * Hour)])], Job, long.MinValue, long.MaxValue));
    }

    /// <summary>
    /// The same of any outlines in any files, and of traces that have spans in no file too: held against what the rule says of all there are, before any files were merged and after. A merge leaves out those
    /// that a newer one in the same files meets. Every other time the files have some of the spans on their pages as well, wherever these are: each counts once, in the row of its time or beside it.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Any_outlines_have_the_rows_the_rule_gives_them(int first)
    {
        for (int seed = first * 1000; seed < first * 1000 + 25; seed++) ListAny(seed);
    }

    internal void ListAny(int seed)
    {
        var rng     = new Random(seed);
        int hours   = rng.Next(4, 100);
        var traces  = Enumerable.Range(1, rng.Next(1, 4)).Select(static i => new TraceId(7, (ulong)i)).ToArray();
        var files   = new List<SpanSegment>();
        var all     = new Dictionary<SpanSegment, List<TraceOutline>>();
        long made   = 0;
        bool rows   = seed % 2 == 1;
        for (int f = rng.Next(1, 7); f > 0; f--)
        {
            var its = new List<TraceOutline>();
            for (int i = rng.Next(1, 5); i > 0; i--) its.Add(Any(++made / (seed % 3 == 0 ? 2 : 1)));           // some that were made at once
            var spans = new List<SpanRecord>();
            for (int i = rows ? rng.Next(20) : 0; i > 0; i--) spans.Add(Span(traces[rng.Next(traces.Length)], (ulong)(f * 100 + i), 99, "worker", Noon + rng.NextInt64(hours * Hour)));
            files.Add(Written(Noon + rng.NextInt64(hours * Hour), [.. its], spans, new PageSize(rng.Next(1, 8), 100_000)));
            all.Add(files[^1], its);
        }
        var unflushed = new Dictionary<TraceId, TraceOutline>();
        foreach (var trace in traces)
            if (rng.Next(3) == 0) unflushed.Add(trace, OutlineOf(trace, 0, 1000, Noon + rng.NextInt64(hours * Hour), Noon + 100 * Hour));

        Check("as they are");
        for (int merges = rng.Next(4); merges > 0 && files.Count > 1; merges--)
        {
            SpanSegment[] some = [.. files.OrderBy(_ => rng.Next()).Take(rng.Next(2, files.Count + 1))];
            var one = Held(SpanSegmentMerge.Write(NewPath(), some, [], pools: null, zstdQuality: 1, Small));
            files.RemoveAll(some.Contains);
            files.Add(one);
            var its = some.SelectMany(file => all[file]).ToList();
            all.Add(one, [.. traces.SelectMany(trace => Shown(its.FindAll(outline => outline.Id.Equals(trace)), whole: null))]);
            Check($"{merges - 1} merges to go");
        }

        TraceOutline Any(long made)
        {
            long from    = Noon + rng.NextInt64(hours * Hour);
            var  outline = OutlineOf(traces[rng.Next(traces.Length)], made, rng.Next(1, 100), from, from + rng.NextInt64(rng.Next(3) switch { 0 => Second, 1 => 10 * Hour, _ => 50 * Hour }));
            if (rng.Next(3) == 0) (outline.Rooted, outline.RootStart) = (true, rng.NextInt64(from, outline.LastStart + 1));
            return outline;
        }

        void Check(string what)
        {
            foreach (var trace in traces)
            {
                AssertIsListed(files, trace, rng, $"seed {seed}, {what}", unflushed);
                if (rows) continue;
                var shown = Shown([.. files.SelectMany(file => all[file]).Where(outline => outline.Id.Equals(trace))], unflushed.GetValueOrDefault(trace));
                for (int window = 0; window < 4; window++)
                {
                    long from = window == 0 ? long.MinValue : Noon + rng.NextInt64(hours * Hour), to = window < 2 ? long.MaxValue : from + rng.NextInt64(hours * Hour);
                    var expected = shown.Where(row => row.RowStart >= from && row.RowStart <= to).OrderByDescending(static row => row.RowStart).Select(static row => (row.SpanCount, row.RowStart));
                    var came     = RowsOf(files, trace, from, to, unflushed, rng.Next(1, 3) == 1 ? 1 : 0);
                    Assert.True(expected.SequenceEqual(came), $"seed {seed}, {what}, of {trace} {string.Join(' ', came)} and not {string.Join(' ', expected)}");
                }
            }
        }
    }

    /// <summary>Those of the outlines of a trace that have a row; <paramref name="whole"/> is what it has with spans that are in no file, and newer than any.</summary>
    private static List<TraceOutline> Shown(List<TraceOutline> outlines, TraceOutline? whole)
    {
        var shown = outlines.FindAll(outline => !outlines.Exists(newer => IsGoneByFor(outline, newer)) && whole?.Starts.Overlaps(outline.FirstStart, outline.LastStart) != true);
        if (whole is not null) shown.Add(whole);
        return shown;
    }

    /// <summary>Whether an outline has no row as there is <paramref name="newer"/>.</summary>
    private static bool IsGoneByFor(TraceOutline outline, TraceOutline newer) =>
        outline.Starts.Overlaps(newer.FirstStart, newer.LastStart)
        && (newer.Generation, newer.SpanCount, newer.LastStart, newer.FirstStart).CompareTo((outline.Generation, outline.SpanCount, outline.LastStart, outline.FirstStart)) > 0;

    /// <summary>
    /// The rows of a trace, asked for one at a time from the top down: two of them that come to be on one page of the list are put together there. The list forgets what it can at once.
    /// </summary>
    /// <param name="one">Not 0: of its service alone, so that nothing else is on a page.</param>
    internal static List<(long Spans, long At)> RowsOf(List<SpanSegment> files, TraceId trace, long from, long to, Dictionary<TraceId, TraceOutline>? unflushed = null, int one = 1)
    {
        var rows = new List<(long, long)>();
        while (true)
        {
            using var list = new TraceListRead(new TraceListAsk(from, to, one != 0 ? "worker" : null, null, null, null, null, 1), Listed(files), unflushed ?? [], null, static (_, ex) => throw ex) { ForgetsAtOnceForTest = true };
            var page = list.Read(default, default);
            foreach (var row in page.Rows)
                if (row.TraceId.Equals(trace)) rows.Add((row.SpanCount, row.RootStartNano));
            if (!page.Capped) return rows;
            Assert.True(page.ScanFloorNano <= to, "it comes down");
            if (page.ScanFloorNano <= from) return rows;
            to = page.ScanFloorNano - 1;
        }
    }

    /// <summary>A read has these for itself: it puts rows of one trace together in them.</summary>
    private static Dictionary<TraceId, TraceOutline> Copied(Dictionary<TraceId, TraceOutline> traces) => traces.ToDictionary(static trace => trace.Key, static trace =>
    {
        var its = new TraceOutline();
        its.Add(trace.Value);
        return its;
    });

    private static List<int[]> Orders(int count)
    {
        if (count == 0) return [[]];
        var orders = new List<int[]>();
        foreach (int[] rest in Orders(count - 1))
            for (int at = 0; at < count; at++) orders.Add([.. rest[..at], count - 1, .. rest[at..]]);
        return orders;
    }

    private static TraceOutline OutlineOf(TraceId trace, long made, long spans, long first, long last)
    {
        var outline = new TraceOutline { Id = trace, SpanCount = spans, Generation = made, FirstStart = first, LastStart = last, FirstService = "worker" };
        outline.Services.Add("worker");
        return outline;
    }

    /// <summary>A file of these outlines, whatever they were made of, and of a span of another trace at <paramref name="at"/> and what other spans it is to have.</summary>
    private SpanSegment Written(long at, TraceOutline[] outlines, List<SpanRecord>? rows = null, PageSize? size = null)
    {
        var spans        = new[] { Span(new TraceId(8, (ulong)_named), 1, 0, "others", at) }.Concat(rows ?? []).InMemory();
        using var writer = new SpanSegmentWriter(NewPath(), 1) { Generation = outlines.Select(static outline => outline.Generation).DefaultIfEmpty().Max(), Written = at };
        using var pages  = new SpanPageCutter(1, size ?? Small, writer.Add);
        using var order  = new SpanOrder();
        order.Sort(spans);
        for (int t = 0; t < order.TraceCount; t++) pages.Add(spans[order.RowsOf(t)[0]].TraceId, order.RowsOf(t), spans, []);
        pages.Finish();
        foreach (var outline in outlines) writer.Add(outline);
        return Held(writer.Finish());
    }
}
