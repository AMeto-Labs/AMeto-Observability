using System.Runtime.CompilerServices;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;
using static Ameto.Storage.Tests.TraceReadStore;

namespace Ameto.Storage.Tests;

/// <summary>
/// A store that shows a reader its spans and hands none of them over (<see cref="ISpanFold"/>): where it begins and where it
/// ends, what it says of what it could not read, and which spans it says it may show twice. That those it shows are the right
/// ones is asked where all the reads are (<see cref="SpanReadsTests"/>).
/// </summary>
public sealed class SpanFoldTests : IDisposable
{
    private const long Second = 1000 * Ms;

    private readonly TraceReadStore _stores = new();

    public void Dispose() => _stores.Dispose();

    // ── From the newest down, and no further than is wanted ─────────────────────

    /// <summary>
    /// Nine traces of ten spans, each a second after the one before: two to a file, a page each, and the last in no file. The
    /// spans are numbered from 1 as they start.
    /// </summary>
    private TraceStorageEngine Nine((long, long)? lost = null)
    {
        var e = _stores.Engine(page: 10, lost: lost);
        for (int trace = 0; trace < 9; trace++)
        {
            for (int i = 0; i < 10; i++) Write(e, Trace(trace), (ulong)(trace * 10 + i + 1), BaseNano + trace * Second + i * Ms, name: "span " + trace);
            if (trace % 2 == 1) Flush(e);
        }
        Assert.Equal([2, 2, 2, 2], e.ColdSegmentsForTest.Select(static f => f.Pages.Length));
        return e;
    }

    private static SpanFold All(CancellationToken stop = default) =>
        new() { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = TruePredicate.Instance, Stop = stop };

    private static (ulong[] Ids, TraceReadReport Report) Show(TraceStorageEngine e, SpanFold? fold = null, int enough = int.MaxValue, Action<int>? at = null, CancellationToken ct = default)
    {
        var ids    = new List<ulong>();
        var report = new TraceReadReport();
        e.FoldSpans(fold ?? All(), (span, _) =>
        {
            ids.Add(span.SpanId.RawValue);
            at?.Invoke(ids.Count);
            return ids.Count < enough;
        }, report, ct);
        return ([.. ids], report);
    }

    private static ulong[] Numbers(int from, int to) => [.. Enumerable.Range(from, to - from + 1).Select(static i => (ulong)i)];

    /// <summary>The first so many of the nine traces as they are shown, the last of their spans first.</summary>
    private static ulong[] AsShown(int count) => [.. Enumerable.Range(0, count).Select(static i => (ulong)(90 - i))];

    [Theory]
    [InlineData(1,  0)]
    [InlineData(10, 0)]
    [InlineData(11, 1)]
    [InlineData(20, 1)]
    [InlineData(21, 2)]
    [InlineData(90, 8)]
    public void A_reader_that_has_seen_enough_is_shown_no_more(int enough, int pages)
    {
        var e    = Nine();
        int read = 0;
        e._pageReadForTest = _ => read++;
        var (ids, report) = Show(e, enough: enough);
        Assert.Equal(AsShown(enough), ids);
        Assert.Equal((pages, TraceReadGaps.None, false), (read, report.Gaps, report.Stopped));
    }

    [Theory]
    [InlineData(0,  0)]      // before it began
    [InlineData(3,  10)]     // among those in no file, which are read a block at a time
    [InlineData(13, 20)]
    [InlineData(80, 80)]
    [InlineData(81, 90)]     // in the last page: nothing is left
    public void Stopped_softly_it_ends_with_the_page_it_is_in_and_says_so(int after, int shown)
    {
        var e = Nine();
        using var stop = new CancellationTokenSource();
        if (after == 0) stop.Cancel();
        var (ids, report) = Show(e, All(stop.Token), at: count => { if (count == after) stop.Cancel(); });
        Assert.Equal(AsShown(shown), ids);
        Assert.Equal((TraceReadGaps.None, shown < 90), (report.Gaps, report.Stopped));
    }

    [Theory]
    [InlineData(0,  0)]
    [InlineData(3,  3)]
    [InlineData(13, 20)]
    public void The_caller_s_own_end_is_thrown(int after, int shown)
    {
        var e = Nine();
        using var end = new CancellationTokenSource();
        if (after == 0) end.Cancel();
        int seen = 0;
        Assert.Throws<OperationCanceledException>(() => Show(e, at: count => { if ((seen = count) == after) end.Cancel(); }, ct: end.Token));
        Assert.Equal(shown, seen);
    }

    /// <summary>
    /// Spans in no file are found by their place, some of them each for itself: those that came long before or after the others
    /// about them. Whichever way they are gone through, each is shown once.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Of_those_in_no_file_each_is_shown_once(int seed)
    {
        var rng    = new Random(seed);
        var e      = _stores.Engine();
        var starts = new long[3_001];
        for (int i = 1; i <= 3_000; i++)
            Write(e, Trace(i / 3), (ulong)i, starts[i] = BaseNano + i * 10 * Ms + (rng.Next(40) == 0 ? rng.Next(-90, 90) * Second : 0));
        Assert.True(e.HotOutliersForTest > 20, $"{e.HotOutliersForTest} stand apart");

        Assert.Equal(Numbers(1, 3_000), Show(e).Ids.Order());
        var (from, to) = (BaseNano + 7 * Second, BaseNano + 19 * Second);
        Assert.Equal(Numbers(1, 3_000).Where(id => starts[id] >= from && starts[id] <= to),
                     Show(e, new SpanFold { FromNano = from, ToNano = to, Predicate = TruePredicate.Instance }).Ids.Order());
    }

    /// <summary>
    /// What was in memory when a reading began is in a file soon after, and then nobody's. A table of a long window has all the
    /// files to read by then, and may not keep it from being given back.
    /// </summary>
    [Fact]
    public void What_was_in_memory_is_let_go_before_the_files_are_read()
    {
        var e = Nine();
        WeakReference? inMemory = null;
        bool? isThere = null;
        int pages = 0;
        e._viewTakenForTest = (_, live, _) => inMemory ??= LastOf(live);
        e._pageReadForTest  = _ =>
        {
            if (++pages == 1) Flush(e);
            if (pages != 3) return;
            for (int i = 0; i < 3; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
                GC.WaitForPendingFinalizers();
            }
            isThere = inMemory!.IsAlive;
        };
        Assert.Equal(AsShown(90), Show(e).Ids);
        Assert.Equal((8, false), (pages, isThere));

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference LastOf(SpanRecord[] spans) => new(spans[^1]);
    }

    /// <summary>The window and the filter are asked before a page is read, and of the pages read before a span is shown.</summary>
    [Fact]
    public void Only_what_is_asked_for_is_read()
    {
        var e    = Nine();
        int read = 0;
        e._pageReadForTest = _ => read++;

        // From the fifth span of the third trace to the fifth of the fifth, ends and all.
        var (ids, report) = Show(e, new SpanFold { FromNano = BaseNano + 2 * Second + 4 * Ms, ToNano = BaseNano + 4 * Second + 4 * Ms, Predicate = TruePredicate.Instance });
        Assert.Equal(Numbers(25, 45).Reverse(), ids);
        Assert.Equal((3, TraceReadGaps.None), (read, report.Gaps));

        // The names are in the tables of the files.
        read = 0;
        Assert.Equal(Numbers(21, 30).Reverse(), Show(e, new SpanFold { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = new NamePredicate(TraceQLOp.Eq, "SPAN 2") }).Ids);
        Assert.InRange(read, 1, 2);     // an index says "maybe" for nothing once in a hundred times

        read = 0;
        Assert.Empty(Show(e, new SpanFold { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = new ServicePredicate(TraceQLOp.Eq, "nobody") }).Ids);
        Assert.Empty(Show(e, new SpanFold { FromNano = 2, ToNano = 1, Predicate = TruePredicate.Instance }).Ids);
        Assert.Equal(0, read);

        // The table of the pages says how many errors one has, and what is its longest span.
        Assert.Empty(Show(e, new SpanFold { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = new StatusPredicate(TraceQLOp.Eq, SpanStatusCode.Error) }).Ids);
        Assert.Empty(Show(e, new SpanFold { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = new DurationPredicate(TraceQLOp.Gt, Second) }).Ids);
        Assert.Equal(0, read);
    }

    /// <summary>A map with what nobody looks at would be put together for each of a million spans.</summary>
    [Fact]
    public void A_span_out_of_a_file_brings_the_attributes_the_reader_looks_at_and_no_others()
    {
        var e = _stores.Engine(page: 10);
        for (int i = 0; i < 30; i++) Write(e, Trace(i / 3), (ulong)i + 1, BaseNano + i * Ms, attrs: Attrs(("a", "1"), ("b", "of " + i), ("c", "3")));
        Flush(e);

        foreach (var (keys, all) in new (SpanAttributeKeys?, string[])[] { (null, ["a", "b", "c"]), (SpanAttributeKeys.Of(["b", "z"]), ["b"]), (SpanAttributeKeys.None, []) })
        {
            int shown = 0;
            e.FoldSpans(new SpanFold { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = TruePredicate.Instance, AttributesRead = keys }, (span, _) =>
            {
                shown++;
                Assert.Equal(all, span.Attributes?.Keys.Order() ?? Enumerable.Empty<string>());
                if (all.Contains("b")) Assert.Equal("of " + (span.SpanId.RawValue - 1), span.Attributes!["b"]);
                return true;
            }, new TraceReadReport());
            Assert.Equal(30, shown);
        }
    }

    [Fact]
    public void A_store_that_has_shut_down_shows_nothing()
    {
        var e = Nine();
        e.Dispose();
        Assert.Empty(Show(e).Ids);
    }

    // ── What is not all there ───────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_page_that_cannot_be_read_is_said_and_the_rest_is_shown(bool forGood)
    {
        var e    = Nine();
        var file = Files(e)[1];                 // of the third trace and the fourth
        long gone = BaseNano + 3 * Second;
        if (forGood) Damage(file, page: 1);
        using (forGood ? null : Refuse(file, file.Pages[1].Offset))
            for (int time = 0; time < 2; time++)
            {
                var (ids, report) = Show(e);
                Assert.Equal([.. AsShown(50), .. Numbers(1, 30).Reverse()], ids);
                Assert.Equal((forGood ? TraceReadGaps.Unreadable : TraceReadGaps.Retry, false), (report.Gaps, report.Stopped));

                // Of the time the page is not of, nothing is missing.
                (ids, report) = Show(e, new SpanFold { FromNano = gone + Second, ToNano = long.MaxValue, Predicate = TruePredicate.Instance });
                Assert.Equal((50, TraceReadGaps.None), (ids.Length, report.Gaps));
                (ids, report) = Show(e, new SpanFold { FromNano = long.MinValue, ToNano = gone - 1, Predicate = TruePredicate.Instance });
                Assert.Equal((30, TraceReadGaps.None), (ids.Length, report.Gaps));
            }

        // It is that file the log names, and no other: only it has had a fault of the kind.
        foreach (var other in Files(e)) Assert.Equal(other != file, other.Remember(forGood ? new InvalidDataException() : new IOException()));
        if (forGood) return;
        var whole = Show(e);
        Assert.Equal((90, TraceReadGaps.None), (whole.Ids.Length, whole.Report.Gaps));
    }

    /// <summary>Which traces the files have cut is in the outlines of all of them. A reader whose time is out does not wait for the rest of those.</summary>
    [Fact]
    public void Stopped_among_the_outlines_it_reads_no_more_of_them()
    {
        var e = _stores.Engine();
        for (int file = 0; file < 6; file++)
        {
            for (int i = 0; i < 5; i++) Write(e, Trace(file / 2), (ulong)(file * 5 + i + 1), BaseNano + file * Second + i * Ms);
            Flush(e);
        }
        var files = Files(e);
        Assert.Equal([0, 1, 0, 1, 0, 1], files.Select(static f => f.Outlines.Length));

        using var stop = new CancellationTokenSource();
        int opened = 0, copies = 0;
        foreach (var file in files.Where(static f => f.Outlines.Length > 0)) file.ReadingForTest = at => { if (at == file.Outlines[0].Offset) { opened++; stop.Cancel(); } };
        using var run   = new SpanFoldRun(All(stop.Token), SpanServiceScope.Of(TruePredicate.Instance), (_, known) => { if (known is not null) copies++; return true; }, 10, default);
        using var pages = new PageFold(files, run, null, asksAfter: 0);
        pages.ReadNext();
        Assert.Equal((1, 5L, 5), (opened, run.Shown, copies));    // of the trace of this page, whose outline it did not come to, nothing is known
    }

    /// <summary>Which traces the files have cut is read once, when it is first asked, and only as far as the window goes.</summary>
    [Fact]
    public void The_outlines_of_the_window_are_read_once()
    {
        const int Traces = 3000;
        var e = _stores.Engine(page: 100);
        for (int time = 0; time < 2; time++)
        {
            for (int t = 0; t < Traces; t++) Write(e, Trace(t), (ulong)(time * Traces + t + 1), BaseNano + t * Second + time * Ms);
            Flush(e);
        }
        var file = Assert.Single(e.ColdSegmentsForTest, static f => f.Outlines.Length > 0);
        Assert.Equal(3, file.Outlines.Length);
        var opened = new List<int>();
        file.ReadingForTest = at => { if (Array.FindIndex(file.Outlines, o => o.Offset == at) is >= 0 and var block) opened.Add(block); };

        // Some ten pages, their traces in the second block.
        int copies = 0;
        var window = new SpanFold { FromNano = BaseNano + 1200 * Second, ToNano = BaseNano + 1700 * Second - 1, Predicate = TruePredicate.Instance };
        using var run   = new SpanFoldRun(window, SpanServiceScope.Of(TruePredicate.Instance), (_, known) => { if (known is not null) copies++; return true; }, 10_000, default);
        using var pages = new PageFold(Files(e), run, null, asksAfter: 0);
        while (pages.HasNext) pages.ReadNext();
        Assert.Equal([1], opened);
        Assert.Equal((1000L, 1000), (run.Shown, copies));
    }

    /// <summary>A trace that lies on one page alone has a span twice where it has an id twice, and nowhere else.</summary>
    [Theory]
    [InlineData(1, 3,   "",      false)]
    [InlineData(1, 3,   "1",     true)]       // the two are not next to each other: they differ in their starts
    [InlineData(1, 3,   "0 0 0", false)]      // without an id no span is known to be another
    [InlineData(1, 100, "",      false)]
    [InlineData(1, 100, "7",     true)]
    [InlineData(1, 100, "0 0 0", false)]
    public void A_trace_of_one_page_has_a_span_twice_where_it_has_an_id_twice(int from, int to, string and, bool twice)
    {
        ulong[] ids = [.. Numbers(from, to), .. and.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(ulong.Parse)];
        var e = _stores.Engine();
        // Three traces, the ids of each those of the others.
        for (int trace = 0; trace < 3; trace++)
            for (int i = 0; i < ids.Length; i++) Write(e, Trace(trace), ids[i], BaseNano + trace * Second + i * Ms);
        Flush(e);

        int copies = 0;
        using var run   = new SpanFoldRun(All(), SpanServiceScope.Of(TruePredicate.Instance), (_, known) => { if (known is not null) copies++; return true; }, 10, default);
        using var pages = new PageFold(Files(e), run, null, asksAfter: 0);
        pages.ReadNext();
        Assert.Equal((false, 3L * ids.Length, twice ? 3 * ids.Length : 0), (pages.HasNext, run.Shown, copies));
    }

    /// <summary>Of more spans that may come again than can be told apart those are shown that can be, and it is said that there are others.</summary>
    [Fact]
    public void More_spans_than_can_be_told_apart_are_said()
    {
        var e = _stores.Engine();
        for (int i = 0; i < 100; i++) Write(e, Trace(1), (ulong)i + 1, BaseNano + i * Ms);   // in no file yet, and each may be in one too
        e._copiesForTest = new SpanCopies(first: 8, most: 64);
        int taken  = 0;
        var report = new TraceReadReport();
        e.FoldSpans(All(), (span, copies) => { if (!copies!.Has(span)) taken++; return true; }, report);
        Assert.Equal((62, TraceReadGaps.Limit, false), (taken, report.Gaps, report.Stopped));
    }

    [Fact]
    public void A_file_that_is_gone_is_said_of_the_windows_of_its_time()
    {
        var e = Nine(lost: (BaseNano + 20 * Second, BaseNano + 30 * Second));
        Assert.Equal(TraceReadGaps.Unreadable, Show(e).Report.Gaps);
        Assert.Equal(TraceReadGaps.Unreadable, Show(e, Until(BaseNano + 20 * Second)).Report.Gaps);
        Assert.Equal(TraceReadGaps.None,       Show(e, Until(BaseNano + 20 * Second - 1)).Report.Gaps);
        Assert.Equal(TraceReadGaps.None,       Show(e, Until(BaseNano + 24 * Second, from: BaseNano + 26 * Second)).Report.Gaps);     // there is no such time

        static SpanFold Until(long to, long from = long.MinValue) => new() { FromNano = from, ToNano = to, Predicate = TruePredicate.Instance };
    }

    /// <summary>No page is read for what no service can be, though each has spans of the one and of the other.</summary>
    [Fact]
    public void What_no_service_can_answer_is_looked_for_in_no_page()
    {
        var e = _stores.Engine(page: 10);
        for (int i = 0; i < 30; i++) Write(e, Trace(i / 3), (ulong)i + 1, BaseNano + i * Ms, service: i % 2 == 0 ? "shop" : "pay");
        Flush(e);
        int read = 0;
        e._pageReadForTest = _ => read++;
        SpanPredicate shop = new ServicePredicate(TraceQLOp.Eq, "shop"), pay = new ServicePredicate(TraceQLOp.Eq, "pay");
        Assert.Equal((0, 0), (Show(e, Of(new AndPredicate(shop, pay))).Ids.Length, read));
        Assert.Equal((30, 3), (Show(e, Of(new OrPredicate(shop, pay))).Ids.Length, read));

        static SpanFold Of(SpanPredicate filter) => new() { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = filter };
    }

    /// <summary>What a reader throws while it is shown a span of a file is not the file's fault.</summary>
    [Theory]
    [InlineData(typeof(InvalidDataException))]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    public void What_the_reader_throws_comes_back_to_it(Type fault)
    {
        var e = Nine();
        foreach (int at in new[] { 5, 15 })          // of those in no file, and of a page
        {
            int seen   = 0;
            var thrown = Assert.Throws(fault, () => e.FoldSpans(All(), (_, _) => ++seen < at ? true : throw (Exception)Activator.CreateInstance(fault, "the reader's own")!, new TraceReadReport()));
            Assert.Equal(("the reader's own", at), (thrown.Message, seen));
        }
        var whole = Show(e);
        Assert.Equal((90, TraceReadGaps.None, 0), (whole.Ids.Length, whole.Report.Gaps, e.UnreadableFileCountForTest));
    }

    /// <summary>A read of the store holds its files, and lets them go however it ends.</summary>
    [Theory]
    [InlineData("read out")]
    [InlineData("enough")]
    [InlineData("the reader throws")]
    [InlineData("the caller ends it")]
    public async Task The_files_are_let_go(string how)
    {
        var e = Nine();
        var files = Files(e);
        using var end = new CancellationTokenSource();
        switch (how)
        {
            case "read out":          Show(e); break;
            case "enough":            Show(e, enough: 15); break;
            case "the reader throws": Assert.Throws<NotSupportedException>(() => Show(e, at: static count => { if (count == 15) throw new NotSupportedException(); })); break;
            default:                  Assert.Throws<OperationCanceledException>(() => Show(e, at: count => { if (count == 15) end.Cancel(); }, ct: end.Token)); break;
        }
        await e.PruneAsync(TimeSpan.FromMilliseconds(1));       // the store lets go of all of them
        Assert.Equal(4, files.Length);
        Assert.All(files, static file => Assert.False(file.TryHold(), "somebody still holds the file"));
        Assert.All(files, static file => Assert.False(File.Exists(file.FilePath)));
    }

    // ── A span the store has twice ────────────────────────────────────────────────

    /// <summary>
    /// Of many spans only those that may be in the store twice are said to be: of the traces that have spans in more than one
    /// place, and of those a span of which was sent twice to one place. A reader that looks to those counts each once.
    /// </summary>
    [Fact]
    public void Few_spans_are_said_to_be_there_twice_and_all_that_are()
    {
        // Three files of three thousand traces of three spans, their pages of five hundred, and some spans in no file.
        const int Traces = 3000;
        var e  = _stores.Engine();
        var of = new Dictionary<ulong, int>();
        ulong id = 0;
        for (int file = 0; file < 3; file++)
        {
            for (int t = 0; t < Traces; t++)
                for (int i = 0; i < 3; i++) Send(Trace(file * Traces + t), ++id, BaseNano + (file * Traces + t) * Second + i * Ms);
            if (file == 1)
            {
                Send(Trace(7), 7 * 3 + 2, BaseNano + 7 * Second + Ms);                            // one of the first file, again
                Send(Trace(Traces + 9), (Traces + 9) * 3 + 1, BaseNano + (Traces + 9) * Second);  // and one of the same
            }
            if (file == 2) Send(Trace(Traces + 11), 900_000, BaseNano + (Traces + 11) * Second);  // a trace goes on
            Flush(e);
        }
        Send(Trace(13), 13 * 3 + 3, BaseNano + 13 * Second + 2 * Ms);                             // and one that is in no file yet
        void Send(TraceId trace, ulong span, long start)
        {
            of[span] = of.GetValueOrDefault(span) + 1;
            Write(e, trace, span, start);
        }

        var said = new Dictionary<ulong, List<bool>>();
        var taken = new List<ulong>();
        int shown = 0, doubted = 0;
        e.FoldSpans(All(), (span, copies) =>
        {
            if (!said.TryGetValue(span.SpanId.RawValue, out var times)) said[span.SpanId.RawValue] = times = [];
            times.Add(copies is not null);
            if (++shown > 5000 && copies is not null) doubted++;    // until about four thousand it does not ask
            if (copies?.Has(span) != true) taken.Add(span.SpanId.RawValue);
            return true;
        }, new TraceReadReport());

        Assert.Equal(of.Keys.Order(), taken.Order());
        Assert.Equal(of.Where(static s => s.Value > 1).Select(static s => s.Key).Order(), said.Where(static s => s.Value.Count > 1).Select(static s => s.Key).Order());
        Assert.All(said.Values, static times => Assert.True(times.Count == 1 || times.TrueForAll(static may => may)));
        // The pages cut some traces, two of which are on either side of each cut.
        Assert.InRange(doubted, 9, 250);
    }

    /// <summary>An outline that is damaged costs no span: each may be there twice then, for all that is known.</summary>
    [Fact]
    public void Without_the_outlines_every_span_may_be_there_twice()
    {
        var e = _stores.Engine(page: 10);
        for (int time = 0; time < 2; time++)
        {
            for (int i = 0; i < 6000; i++) Write(e, Trace(i / 3), (ulong)i + 1, BaseNano + i * Ms);     // sent again, all of them
            Flush(e);
        }
        var file = Assert.Single(e.ColdSegmentsForTest, static f => f.Outlines.Length > 0);
        file.ReadingForTest = offset => { if (offset == file.Outlines[0].Offset) throw new InvalidDataException("damaged"); };

        int count = 0;
        var report = new TraceReadReport();
        e.FoldSpans(All(), (span, copies) =>
        {
            if (!copies!.Has(span)) count++;
            return true;
        }, report);
        Assert.Equal((6000, TraceReadGaps.None), (count, report.Gaps));
    }

    [Fact]
    public void A_reader_knows_a_span_again()
    {
        using var known = new SpanCopies();
        static SpanRecord Of(int trace, ulong id) => new() { TraceId = Trace(trace), SpanId = new SpanId(id) };

        // More than there is room for at first, and their ids the same in every trace.
        for (int time = 0; time < 2; time++)
            for (int trace = 0; trace < 500; trace++)
                for (ulong id = 1; id <= 20; id++) Assert.Equal(time == 1, known.Has(Of(trace, id)));
        // One without an id is never another.
        for (int time = 0; time < 3; time++) Assert.False(known.Has(Of(1, 0)));
    }

    /// <summary>
    /// Of a span that may still come again it knows whether it was there, whatever it has forgotten of others and however little
    /// room there is; and it is full only of such.
    /// </summary>
    [Theory]
    [InlineData(1, 8, 64)]
    [InlineData(2, 8, 4096)]
    [InlineData(3, 16, 256)]
    [InlineData(4, 1024, 1024)]
    [InlineData(5, 2, 128)]
    [InlineData(6, 4, 4)]
    public void A_reader_knows_a_span_for_as_long_as_it_may_come_again(int seed, int first, int most)
    {
        const long Step = 1L << 32;            // what it keeps of an instant
        int room = (int)(31L * most / 32), again = 0, forgotten = 0, full = 0;
        var rng  = new Random(seed);
        ulong next = 0;
        while (next < 20_000)
        {
            using var known = new SpanCopies(first, most);
            var  there  = new List<(ulong Id, long Start)>();
            long latest = 1L << 60;
            while (next < 20_000)
            {
                if (rng.Next(room / 3 + 1) == 0) known.LatestToCome = latest -= rng.NextInt64(3 * Step);

                // One of the last that may come again, or one that was not there yet.
                int  back = 1 + rng.Next(Math.Max(1, Math.Min(there.Count, room)));
                bool isOld = there.Count > 0 && rng.Next(3) == 0 && there[^back].Start <= latest;
                var  (id, start) = isOld ? there[^back] : (++next, latest - rng.NextInt64(2 * Step));
                bool isThere = known.Has(new SpanRecord { TraceId = Trace(1), SpanId = new SpanId(id), StartTimeUnixNano = start });
                if (known.IsFull)
                {
                    Assert.True(isThere);      // it is not to be taken
                    Assert.InRange(there.Count(s => s.Start >> 32 <= latest >> 32), room - room / 16, room);
                    full++;
                    break;
                }
                Assert.Equal(isOld, isThere);
                if (isOld) again++;
                else there.Add((id, start));
            }
            forgotten += Math.Max(0, there.Count - room);
        }
        Assert.True(again > 1_000 && forgotten > 1_000, $"{again} came again, {forgotten} were forgotten, {full} times full");
    }

    /// <summary>As many as it may keep, and then no more: the reading ends there, for the next might come twice. A query ends before that.</summary>
    [Fact]
    public void A_reader_knows_only_so_many_at_a_time()
    {
        Assert.True(SpanCopies.Most > 2_000_000, "a query reads as many");
        using var known = new SpanCopies();
        static SpanRecord Of(int id) => new() { TraceId = Trace(1), SpanId = new SpanId((ulong)id), StartTimeUnixNano = BaseNano };
        for (int id = 1; id <= SpanCopies.Most; id++) if (known.Has(Of(id))) Assert.Fail($"{id} was not there");
        foreach (int id in new[] { 1, 2, SpanCopies.Most - 1, SpanCopies.Most }) Assert.True(known.Has(Of(id)));
        Assert.False(known.IsFull);
        Assert.True(known.Has(Of(SpanCopies.Most + 1)));
        Assert.True(known.IsFull);
    }

    /// <summary>
    /// A trace that goes on for the whole of a window lies in every page of it, and all its spans are asked about. They are
    /// forgotten as the pages go by; where that is not to be, the reading ends and says so.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_was_sent_twice_is_taken_once_however_long_the_window(bool isFull)
    {
        const int Spans = 4_000, Again = 100;
        var e = _stores.Engine(page: 50);
        for (int i = 0; i < Again; i++) Write(e, Trace(1), (ulong)i + 1, BaseNano + i * Second);
        Flush(e);
        for (int i = 0; i < Spans; i++) Write(e, Trace(1), (ulong)i + 1, BaseNano + i * Second);
        Flush(e);

        var files = e.ColdSegmentsForTest.ToArray();
        var taken = new List<ulong>();
        using var run = new SpanFoldRun(All(), SpanServiceScope.Of(TruePredicate.Instance), (span, copies) =>
        {
            if (copies?.Has(span) != true) taken.Add(span.SpanId.RawValue);
            return true;
        }, 10, default) { Copies = new SpanCopies(first: 8, most: isFull ? 64 : 512) };
        using (var pages = new PageFold(files, run, null))
            while (!run.Done && pages.HasNext) pages.ReadNext();
        run.ThrowIfFailed();

        Assert.Equal(isFull, run.Copies.IsFull);
        // Of the newest page there is room for sixty-two.
        Assert.Equal(isFull ? Numbers(Spans - 61, Spans) : Numbers(1, Spans), taken.Order());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1_000)]
    [InlineData(100_000)]
    public void Marked_traces_are_found_and_few_others(int traces)
    {
        using var marks = new TraceMarks(traces);
        Assert.False(marks.MayHave(Trace(0)));
        for (int i = 0; i < traces; i++) marks.Add(Trace(i));
        for (int i = 0; i < traces; i++) Assert.True(marks.MayHave(Trace(i)));
        int wrong = 0;
        for (int i = traces; i < traces + 100_000; i++) if (marks.MayHave(Trace(i))) wrong++;
        Assert.InRange(wrong, 0, 1_000);

        // Either half of an id may be the same in all there are.
        wrong = 0;
        for (int i = 0; i < 1_000; i++)
        {
            if (marks.MayHave(new TraceId(Trace(0).High, ulong.MaxValue - (ulong)i))) wrong++;
            if (marks.MayHave(new TraceId(ulong.MaxValue - (ulong)i, Trace(0).Low))) wrong++;
        }
        Assert.InRange(wrong, 0, 50);

        marks.AddAll();
        Assert.True(marks.MayHave(Trace(-5)));
    }
}
