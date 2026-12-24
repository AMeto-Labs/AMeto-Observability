using Ameto.Tracing;
using Ameto.Tracing.Storage;
using static Ameto.Storage.Tests.TraceReadStore;

namespace Ameto.Storage.Tests;

/// <summary>
/// A TRACE NOT READ WHOLE SAYS SO (Д5). <see cref="ITraceProvider.GetTraceAsync(TraceId, TraceReadReport, int, CancellationToken)"/>
/// met a file it could not open, wrote a line to the server log and answered with the rest: a trace of half its spans
/// looked like a trace of half as many. What is held here is the report — said when spans are missing, of the trace
/// they are missing from, and not said when none are.
/// </summary>
public sealed class TraceReadReportTests : IDisposable
{
    private readonly TraceReadStore _store = new();

    public void Dispose() => _store.Dispose();

    // Trace A: spans 1 and 2 in the first segment, 3 in the second, 4 unflushed. Trace B: the first segment alone.
    private TraceStorageEngine TwoSegmentsAndUnflushed(string name = "store", bool index = true)
    {
        var e = _store.Engine(name, index);
        Write(e, Trace(1), 1, BaseNano,               duration: 5_000 * Ms);
        Write(e, Trace(1), 2, BaseNano + 10 * Ms,     parent: 1);
        Write(e, Trace(2), 11, BaseNano + 20 * Ms);
        Flush(e);
        Write(e, Trace(1), 3, BaseNano + 2_000 * Ms,  parent: 1);
        Write(e, Trace(3), 21, BaseNano + 2_010 * Ms);
        Flush(e);
        Write(e, Trace(1), 4, BaseNano + 4_000 * Ms,  parent: 1);
        return e;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_trace_read_whole_lacks_nothing(bool index)
    {
        var e = TwoSegmentsAndUnflushed(index: index);

        var (spans, gaps) = await Read(e, Trace(1));

        Assert.Equal([1UL, 2UL, 3UL, 4UL], Ids(spans));
        Assert.Equal(TraceReadGaps.None, gaps);
        Assert.Null(TraceReadReport.CodeOf(gaps));
    }

    /// <summary>
    /// A file another process holds: the trace with spans in it lacks them for now, one the trace-id index clears of
    /// the file lacks nothing — and once the file is let go of, the first is whole again.
    /// </summary>
    [Fact]
    public async Task A_file_held_by_another_process_is_missing_for_now_and_only_to_its_own_traces()
    {
        var e = TwoSegmentsAndUnflushed();
        using (Hold(Files(e)[1]))
        {
            var (spans, gaps) = await Read(e, Trace(1));
            Assert.Equal([1UL, 2UL, 4UL], Ids(spans));
            Assert.Equal(TraceReadGaps.Retry, gaps);

            Assert.Equal(TraceReadGaps.None, (await Read(e, Trace(2))).Gaps);
        }

        var (all, after) = await Read(e, Trace(1));
        Assert.Equal(4, all.Count);
        Assert.Equal(TraceReadGaps.None, after);
    }

    /// <summary>With no index a file that will not open may hold any trace's spans, and every trace says so.</summary>
    [Fact]
    public async Task With_no_index_a_held_file_may_hold_any_trace()
    {
        var e = TwoSegmentsAndUnflushed(index: false);
        using var held = Hold(Files(e)[1]);

        var (spans, gaps) = await Read(e, Trace(2));

        Assert.Equal([11UL], Ids(spans));
        Assert.Equal(TraceReadGaps.Retry, gaps);
    }

    [Fact]
    public async Task A_damaged_file_is_missing_for_good()
    {
        var e = TwoSegmentsAndUnflushed();
        Damage(Files(e)[1]);

        for (int ask = 0; ask < 2; ask++)   // and says so again: nothing about the first read made it good
        {
            var (spans, gaps) = await Read(e, Trace(1));
            Assert.Equal([1UL, 2UL, 4UL], Ids(spans));
            Assert.Equal(TraceReadGaps.Unreadable, gaps);
        }
        Assert.Equal(TraceReadGaps.None, (await Read(e, Trace(2))).Gaps);
    }

    /// <summary>
    /// A file deleted under the store. The read that finds it gone takes it out of the store's list, so the next one
    /// has no file to fail on: it knows by the time the file covered — the trace's own, from its first start to its
    /// last end. A trace of another time lacks nothing; an id of which nothing is found may have been there.
    /// </summary>
    [Fact]
    public async Task A_file_that_is_gone_is_missing_to_every_later_read_of_a_trace_of_its_time()
    {
        var e = TwoSegmentsAndUnflushed();
        File.Delete(Files(e)[1]);

        for (int ask = 0; ask < 2; ask++)
        {
            var (spans, gaps) = await Read(e, Trace(1));
            Assert.Equal([1UL, 2UL, 4UL], Ids(spans));
            Assert.Equal(TraceReadGaps.Unreadable, gaps);
        }
        Assert.Single(e.ColdSegmentsForTest);

        Assert.Equal(TraceReadGaps.None, (await Read(e, Trace(2))).Gaps);

        var (none, unknown) = await Read(e, Trace(3));
        Assert.Empty(none);
        Assert.Equal(TraceReadGaps.Unreadable, unknown);
    }

    /// <summary>
    /// The lost file held the trace's LATER spans, and the span that was read ended before they began — but its root is
    /// still running then: the trace's time is to its last end, not to its last start.
    /// </summary>
    [Fact]
    public async Task A_loss_under_a_running_root_is_the_traces_loss()
    {
        var e = _store.Engine();
        Write(e, Trace(1), 1, BaseNano, duration: 10_000 * Ms);
        Write(e, Trace(2), 2, BaseNano, duration: 10 * Ms);
        Flush(e);
        e.RecordVanishedForTest(BaseNano + 5_000 * Ms, BaseNano + 6_000 * Ms);

        Assert.Equal(TraceReadGaps.Unreadable, (await Read(e, Trace(1))).Gaps);
        Assert.Equal(TraceReadGaps.None,       (await Read(e, Trace(2))).Gaps);
    }

    /// <summary>
    /// A merge that lands inside the read: its sources are gone, or — refused to open while they are being deleted —
    /// not openable, and what replaced them is read instead. Nothing is missing, and nothing is said.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_merge_under_the_read_is_no_loss(bool refused)
    {
        var e = TwoSegmentsAndUnflushed();
        var sources = Files(e);
        e._betweenCoverageAndLookupForTest = () =>
        {
            e._betweenCoverageAndLookupForTest = null;
            e.CompactSmallSegments();
        };
        if (refused)
            e._traceSegmentOpeningForTest = s =>
            {
                if (sources.Contains(s.FilePath)) throw new UnauthorizedAccessException("Access to the path is denied.");
            };

        var (spans, gaps) = await Read(e, Trace(1));

        Assert.Single(e.ColdSegmentsForTest);
        Assert.Equal([1UL, 2UL, 3UL, 4UL], Ids(spans));
        Assert.Equal(TraceReadGaps.None, gaps);
    }

    /// <summary>And when what replaced them will not open either, the spans are missing, and it is said.</summary>
    [Fact]
    public async Task A_merge_whose_result_will_not_open_is_missing()
    {
        var e = TwoSegmentsAndUnflushed();
        e._betweenCoverageAndLookupForTest = () =>
        {
            e._betweenCoverageAndLookupForTest = null;
            e.CompactSmallSegments();
        };
        e._traceSegmentOpeningForTest = s => throw new IOException("The process cannot access the file.");

        var (spans, gaps) = await Read(e, Trace(1));

        Assert.Equal([4UL], Ids(spans));
        Assert.Equal(TraceReadGaps.Retry, gaps);
    }

    /// <summary>
    /// A file the start could not open is in no list, so no read meets it: it is said by the time its name claims, of a
    /// trace of that time and of no other — until the retry that reads it.
    /// </summary>
    [Fact]
    public async Task A_file_held_at_startup_is_missing_to_the_traces_of_its_time()
    {
        var e = TwoSegmentsAndUnflushed();
        Flush(e);   // three files: the held one is the middle
        string held = Files(e)[1];
        e.Dispose();

        using (Hold(held))
        {
            e = _store.Engine();
            var (spans, gaps) = await Read(e, Trace(1));
            Assert.Equal([1UL, 2UL, 4UL], Ids(spans));
            Assert.Equal(TraceReadGaps.Unreadable, gaps);
            Assert.Equal(TraceReadGaps.None, (await Read(e, Trace(2))).Gaps);
        }

        Assert.Equal(1, e.RetryDeferredColdSegmentsForTest());
        var (all, after) = await Read(e, Trace(1));
        Assert.Equal((4, TraceReadGaps.None), (all.Count, after));
    }

    /// <summary>
    /// A file of a newer build is missing to the traces of the time its name claims — and, when its name claims none, to
    /// every trace there is: any may have spans in it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_of_a_newer_format_is_missing_to_the_traces_it_may_hold(bool named)
    {
        var e = TwoSegmentsAndUnflushed();
        string newer = Files(e)[1];
        e.Dispose();
        FromTheFuture(newer);
        if (!named) File.Move(newer, Path.Combine(Path.GetDirectoryName(newer)!, "spans-copy.trc"));
        e = _store.Engine();
        Assert.Equal(!named, e.ColdTierIncompleteForTest);

        Assert.Equal(TraceReadGaps.Unreadable, (await Read(e, Trace(1))).Gaps);
        Assert.Equal(named ? TraceReadGaps.None : TraceReadGaps.Unreadable, (await Read(e, Trace(2))).Gaps);
    }

    // ── The limit ───────────────────────────────────────────────────────────────

    /// <summary>
    /// A trace over the limit gives its earliest spans, wherever they lie, and says there were more. One of exactly the
    /// limit is whole — a copy of a span in two places does not count twice, unflushed or in a file.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_trace_over_the_limit_gives_its_earliest_spans_and_says_there_are_more(bool allFlushed)
    {
        var e = _store.Engine();
        // Thirty spans dealt over two segments and the unflushed ones: 1, 4, 7… / 2, 5, 8… / 3, 6, 9…
        for (int part = 0; part < 3; part++)
        {
            for (int i = part; i < 30; i += 3) Write(e, Trace(1), (ulong)(i + 1), BaseNano + i * Ms, parent: i == 0 ? 0UL : 1);
            if (part < 2) Flush(e);
        }
        Write(e, Trace(1), 1, BaseNano);   // the first segment's span again, as a replay writes it
        if (allFlushed) Flush(e);

        var (ten, gaps) = await Read(e, Trace(1), 10);
        Assert.Equal(Enumerable.Range(1, 10).Select(i => (ulong)i), Ids(ten));
        Assert.Equal(TraceReadGaps.Limit, gaps);

        var (all, whole) = await Read(e, Trace(1), 30);
        Assert.Equal(30, all.Count);
        Assert.Equal(TraceReadGaps.None, whole);
    }

    /// <summary>
    /// The limit counts the trace's spans, not the rows the index names: ids of 64 bits all share its key, and the
    /// first rows under it are other traces'.
    /// </summary>
    [Theory]
    [InlineData(5,   TraceReadGaps.None)]
    [InlineData(100, TraceReadGaps.None)]
    [InlineData(4,   TraceReadGaps.Limit)]
    public async Task The_limit_is_of_the_trace_and_not_of_those_that_share_its_key(int limit, TraceReadGaps expected)
    {
        var e = _store.Engine();
        for (int i = 0; i < 6_000; i++) Write(e, new TraceId(0, (ulong)i + 10), (ulong)(i + 100), BaseNano + i * Ms);
        for (int i = 0; i < 5; i++) Write(e, new TraceId(0, 1), (ulong)(i + 1), BaseNano + (5_990 + 2 * i) * Ms, parent: i == 0 ? 0UL : 1);
        Flush(e);

        var (spans, gaps) = await Read(e, new TraceId(0, 1), limit);

        Assert.Equal(Enumerable.Range(1, Math.Min(5, limit)).Select(i => (ulong)i), Ids(spans));
        Assert.Equal(expected, gaps);
    }

    /// <summary>What a limited read costs is the limit's, not the trace's: twenty thousand spans of a kilobyte, a hundred asked for.</summary>
    [Fact]
    public async Task A_limited_read_does_not_build_the_spans_it_leaves_out()
    {
        const int N = 20_000;
        var e = _store.Engine();
        for (int i = 0; i < N; i++)
            Write(e, Trace(1), (ulong)(i + 1), BaseNano + i * Ms, parent: i == 0 ? 0UL : 1, attrs: Attrs(("body", new string((char)('a' + i % 26), 1_000))));
        Flush(e);

        await Read(e, Trace(1), 100);
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var (spans, gaps) = await Read(e, Trace(1), 100);
        long spent = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.Equal(100, spans.Count);
        Assert.Equal(TraceReadGaps.Limit, gaps);
        Assert.True(spent < 4_000_000, $"{spent:N0} bytes for a hundred spans of a {N:N0}-span trace: twenty million would be all of them");
    }

    // ── The store itself ────────────────────────────────────────────────────────

    [Fact]
    public async Task A_store_still_loading_or_closed_may_hold_more()
    {
        var e = _store.Engine(load: false);
        Write(e, Trace(1), 1, BaseNano);

        var (spans, gaps) = await Read(e, Trace(1));
        Assert.Equal([1UL], Ids(spans));
        Assert.Equal(TraceReadGaps.Retry, gaps);

        e.LoadColdSegments();
        Assert.Equal(TraceReadGaps.None, (await Read(e, Trace(1))).Gaps);

        e.Dispose();
        var (none, closed) = await Read(e, Trace(1));
        Assert.Empty(none);
        Assert.Equal(TraceReadGaps.Retry, closed);
    }

    /// <summary>The three gaps in one word, the one that leaves the reader the least to do first.</summary>
    [Theory]
    [InlineData(TraceReadGaps.None, null)]
    [InlineData(TraceReadGaps.Limit, "limit")]
    [InlineData(TraceReadGaps.Limit | TraceReadGaps.Retry, "retry")]
    [InlineData(TraceReadGaps.Limit | TraceReadGaps.Retry | TraceReadGaps.Unreadable, "unreadable")]
    public void The_word_for_what_is_missing(TraceReadGaps gaps, string? code) => Assert.Equal(code, TraceReadReport.CodeOf(gaps));

    private static async Task<(List<SpanRecord> Spans, TraceReadGaps Gaps)> Read(ITraceProvider store, TraceId trace, int max = int.MaxValue)
    {
        var report = new TraceReadReport();
        var spans  = new List<SpanRecord>();
        TraceReadGaps? atFirst = null;
        await foreach (var s in store.GetTraceAsync(trace, report, max))
        {
            atFirst ??= report.Gaps;
            spans.Add(s);
        }
        // Complete before the first span is out: a response says it in its headers.
        if (atFirst is { } first) Assert.Equal(first, report.Gaps);
        return (spans, report.Gaps);
    }
}
