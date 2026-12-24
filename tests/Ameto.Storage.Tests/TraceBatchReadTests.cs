using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;
using static Ameto.Storage.Tests.TraceReadStore;

namespace Ameto.Storage.Tests;

/// <summary>
/// MANY TRACES READ BY ID AT ONCE (Д5), <see cref="ITraceProvider.ReadTracesAsync"/>: every span of each that the
/// filter selects in the window, each once, wherever it lies; a block unpacked once however many of the traces are in
/// it; bounded, and what it left out said of the trace it left out of.
/// </summary>
public sealed class TraceBatchReadTests : IDisposable
{
    private const int Block = SpanWriter.BlockSize;

    private readonly TraceReadStore _store = new();

    public void Dispose() => _store.Dispose();

    // ── What it gives ───────────────────────────────────────────────────────────

    /// <summary>
    /// Three traces over two segments and the unflushed spans, among others; a filter that leaves some of their spans
    /// out, and a window that leaves out one at each end. With the index and without, in both formats.
    /// </summary>
    [Theory]
    [InlineData(true,  false)]
    [InlineData(true,  true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Every_selected_span_of_the_traces_comes_once_from_wherever_it_lies(bool index, bool v4)
    {
        var e = _store.Engine(index: index, v4: v4);
        var expected = new List<ulong>();
        ulong id = 0;
        for (int part = 0; part < 3; part++)
        {
            for (int i = 0; i < 300; i++)
            {
                int  trace = i % 10;
                long start = BaseNano + (part * 1_000 + i) * Ms;
                bool slow  = i % 3 == 0;
                Write(e, Trace(trace), ++id, start, duration: slow ? 50 * Ms : Ms);
                if (trace is 2 or 5 or 7 && slow && start > BaseNano + 2 * Ms && start < BaseNano + 2_297 * Ms) expected.Add(id);
            }
            if (part < 2) Flush(e);
        }
        Write(e, Trace(2), 13, BaseNano + 12 * Ms, duration: 50 * Ms);   // a flushed span again, as a replay writes it
        expected.Add(13);
        Assert.Contains(13UL, expected);

        var (spans, report) = await Read(e, [Trace(2), Trace(5), Trace(7), Trace(5), Trace(99)], "{ duration > 10ms }",
                                         BaseNano + 2 * Ms + 1, BaseNano + 2_297 * Ms - 1);

        Assert.Equal(expected.Distinct().Order(), Ids(spans).Order());
        Assert.Equal(TraceReadGaps.None, report.Gaps);
        Assert.False(report.Stopped);
    }

    /// <summary>The unflushed copy of a span is the one kept: it is what the store was told last.</summary>
    [Fact]
    public async Task Of_two_copies_the_unflushed_one_is_kept()
    {
        var e = _store.Engine();
        Write(e, Trace(1), 1, BaseNano, name: "old");
        Flush(e);
        Write(e, Trace(1), 1, BaseNano, name: "new");

        var (spans, _) = await Read(e, [Trace(1)]);

        Assert.Equal("new", Assert.Single(spans).Name);
    }

    /// <summary>Spans with no id cannot be told apart, and none is taken for a copy of another.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spans_with_no_id_are_all_given(bool flush)
    {
        var e = _store.Engine();
        for (int i = 0; i < 5; i++) Write(e, Trace(1), 0, BaseNano + i * Ms);
        if (flush) Flush(e);

        Assert.Equal(5, (await Read(e, [Trace(1)])).Spans.Count);
    }

    [Fact]
    public async Task A_legacy_segment_is_read_too()
    {
        var e = _store.Legacy([.. Enumerable.Range(0, 20).Select(i => new SpanRecord
        {
            TraceId = Trace(i % 4), SpanId = new SpanId((ulong)(i + 1)), StartTimeUnixNano = BaseNano + i * Ms,
            DurationNanos = Ms, Name = "GET /", ServiceName = "checkout", Kind = SpanKind.Server, Status = SpanStatusCode.Ok,
        })]);

        var (spans, report) = await Read(e, [Trace(1), Trace(3)], from: BaseNano + 4 * Ms);

        Assert.Equal([6UL, 8UL, 10UL, 12UL, 14UL, 16UL, 18UL, 20UL], Ids(spans).Order());
        Assert.Equal(TraceReadGaps.None, report.Gaps);
    }

    /// <summary>
    /// The window's bottom is inside an instant that runs over two blocks: the block that ends in it starts below the
    /// window, and its tail belongs to the answer.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_instant_over_two_blocks_at_the_windows_bottom_is_read_from_both(bool index)
    {
        var e = _store.Engine(index: index);
        long instant = BaseNano + 10_000 * Ms;
        for (int i = 0; i < 2 * Block; i++)
            Write(e, Trace(1), (ulong)(i + 1), i < Block - 100 ? BaseNano + i * Ms : i < Block + 100 ? instant : instant + i * Ms);
        Flush(e);

        Assert.Equal(200, (await Read(e, [Trace(1)], from: instant, to: instant)).Spans.Count);
        Assert.Equal(Block + 100, (await Read(e, [Trace(1)], from: instant)).Spans.Count);
    }

    // ── What it reads ───────────────────────────────────────────────────────────

    /// <summary>
    /// A hundred traces in the second of four blocks, one of them in the last as well: two blocks are unpacked, each
    /// once — not a block per trace, and not those the index says hold none of them.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_block_is_unpacked_once_however_many_of_the_traces_are_in_it(bool v4)
    {
        var e = _store.Engine(v4: v4);
        for (int i = 0; i < 4 * Block; i++)
        {
            int trace = i is >= Block and < 2 * Block ? i % 100 : i == 4 * Block - 1 ? 7 : 1_000 + i % 50;
            Write(e, Trace(trace), (ulong)(i + 1), BaseNano + i * Ms);
        }
        Flush(e);
        var decoded = new List<uint>();
        e._traceBlockDecodedForTest = decoded.Add;

        var (spans, _) = await Read(e, [.. Enumerable.Range(0, 100).Select(Trace)]);

        Assert.Equal(Block + 1, spans.Count);
        Assert.Equal([3u, 1u], decoded);
    }

    /// <summary>
    /// A PRODUCER OF 64-BIT IDS leaves the first half of a trace id zero in all of them, and the index — which knows a
    /// trace by that half — places every one of its spans under one key. The traces asked for are still told apart
    /// by the whole id, and what the index says is not taken for a mistake: no block is unpacked twice.
    /// </summary>
    [Fact]
    public async Task Traces_whose_ids_share_their_first_half_are_told_apart()
    {
        var e = _store.Engine();
        for (int i = 0; i < 2 * Block; i++) Write(e, new TraceId(0, (ulong)(1 + i % 500)), (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);
        var decoded = new List<uint>();
        e._traceBlockDecodedForTest = decoded.Add;

        var (spans, report) = await Read(e, [new TraceId(0, 3), new TraceId(0, 77)]);

        Assert.Equal(Enumerable.Range(0, 2 * Block).Where(i => i % 500 is 2 or 76).Select(i => (ulong)(i + 1)), Ids(spans).Order());
        Assert.Equal([1u, 0u], decoded);
        Assert.Equal(TraceReadGaps.None, report.Gaps);
    }

    /// <summary>
    /// THE INDEX IS A HINT. Places that say the first block for a trace that lies in the third: the rows met fall
    /// short of them, and the rest of the segment is read — once. Places past the last block, the same.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    public void Places_that_are_wrong_cost_a_read_of_the_segment_and_lose_nothing(int block)
    {
        var e = _store.Engine();
        for (int i = 0; i < 3 * Block; i++) Write(e, Trace(i >= 2 * Block + 10 ? 1 : 2), (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);
        var decoded = new List<uint>();
        var run     = new TraceBatchRun(Request([Trace(1)]), SpanServiceScope.Of(TruePredicate.Instance), new TraceReadReport(), default)
        {
            BlockDecoded = decoded.Add,
        };
        var buffers = new SpanReader.ScanBuffers();

        using (var open = SpanReader.OpenForTraces(Files(e)[0], run, [new(0, block, 1)], 3 * Block, trustOrder: true)!)
            while (open.Step(buffers)) { }
        buffers.Return();

        Assert.Equal(Block - 10, run.Taken.Count);
        Assert.Equal([0u, 1u, 2u], decoded.Order());
    }

    /// <summary>
    /// Places that are right cost their blocks and no more: said twice, by a merged run and one it was made of; and of
    /// rows outside the window, in the block that is read — met there, though not taken.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Places_that_are_right_cost_their_blocks_alone(bool twice)
    {
        var e = _store.Engine();
        for (int i = 0; i < 3 * Block; i++) Write(e, Trace(i is >= Block and < 2 * Block ? 1 : 2), (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);
        var decoded = new List<uint>();
        var read    = twice ? Request([Trace(1)]) : Request([Trace(1)], from: BaseNano + (Block + 100) * Ms);
        var run     = new TraceBatchRun(read, SpanServiceScope.Of(TruePredicate.Instance), new TraceReadReport(), default)
        {
            BlockDecoded = decoded.Add,
        };
        var buffers = new SpanReader.ScanBuffers();

        using (var open = SpanReader.OpenForTraces(Files(e)[0], run, twice ? [new(0, 1, Block), new(0, 1, Block)] : [new(0, 1, Block)], 3 * Block, trustOrder: true)!)
            while (open.Step(buffers)) { }
        buffers.Return();

        Assert.Equal(twice ? Block : Block - 100, run.Taken.Count);
        Assert.Equal([1u], decoded);
    }

    /// <summary>A segment whose blocks do not add up to its rows breaks the promise the places rest on: it is read whole.</summary>
    [Fact]
    public void A_segment_of_blocks_of_another_size_is_read_whole()
    {
        var e = _store.Engine();
        for (int i = 0; i < 3 * Block; i++) Write(e, Trace(i < Block ? 1 : 2), (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);
        var run = new TraceBatchRun(Request([Trace(1)]), SpanServiceScope.Of(TruePredicate.Instance), new TraceReadReport(), default);
        var buffers = new SpanReader.ScanBuffers();

        // The place names a row that IS in the second block, so nothing is short; the header's count says two blocks.
        using (var open = SpanReader.OpenForTraces(Files(e)[0], run, [new(0, 1, 0)], 2 * Block, trustOrder: true)!)
            while (open.Step(buffers)) { }
        buffers.Return();

        Assert.Equal(Block, run.Taken.Count);
    }

    /// <summary>
    /// For a row per trace only a span that can be the one shown comes with its attributes: the root — or, in a trace
    /// that has none here, the earliest, in whichever block and order it is met.
    /// </summary>
    [Fact]
    public async Task For_rows_only_the_span_a_row_shows_brings_its_attributes()
    {
        var e = _store.Engine();
        Write(e, Trace(1), 1, BaseNano, attrs: Attrs(("http.route", "/orders")));
        for (int i = 1; i < 50; i++) Write(e, Trace(1), (ulong)(i + 1), BaseNano + i * Ms, parent: 1, attrs: Attrs(("db.statement", "select 1")));
        for (int i = 0; i < Block + 50; i++) Write(e, Trace(2), (ulong)(i + 1_001), BaseNano + i * Ms, parent: 999, attrs: Attrs(("k", "v")));
        Flush(e);

        var rootless = (await Read(e, [Trace(2)], rowsOnly: true)).Spans.MinBy(s => s.StartTimeUnixNano)!;
        Assert.Equal(1_001UL, rootless.SpanId.RawValue);
        Assert.False(rootless.AttributesBytes.IsEmpty);

        var all  = await Read(e, [Trace(1)]);
        var rows = await Read(e, [Trace(1)], rowsOnly: true);
        var none = await Read(e, [Trace(1)], attributes: false);

        Assert.All(all.Spans, s => Assert.False(s.AttributesBytes.IsEmpty));
        Assert.Equal([1UL], rows.Spans.Where(s => !s.AttributesBytes.IsEmpty).Select(s => s.SpanId.RawValue));
        Assert.Equal(50, rows.Spans.Count);
        Assert.All(none.Spans, s => Assert.True(s.AttributesBytes.IsEmpty));
    }

    // ── What it leaves out, and says ────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_trace_over_its_limit_says_so_and_the_others_are_whole(bool flush)
    {
        var e = _store.Engine();
        for (int i = 0; i < 100; i++) Write(e, Trace(1), (ulong)(i + 1), BaseNano + i * Ms);
        for (int i = 0; i < 10; i++)  Write(e, Trace(2), (ulong)(i + 201), BaseNano + i * Ms);
        if (flush) Flush(e);

        var (spans, report) = await Read(e, [Trace(1), Trace(2)], perTrace: 10);

        Assert.Equal((10, 10), (spans.Count(s => s.TraceId.Equals(Trace(1))), spans.Count(s => s.TraceId.Equals(Trace(2)))));
        Assert.Equal((TraceReadGaps.Limit, TraceReadGaps.None), (report.GapsOf(Trace(1)), report.GapsOf(Trace(2))));
    }

    /// <summary>The limits of the read as a whole — its spans, its rows gone through — end it, and any of the traces may have more.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_read_out_of_spans_or_of_rows_says_so_of_every_trace(bool spansOut)
    {
        var e = _store.Engine();
        for (int i = 0; i < 4 * Block; i++) Write(e, Trace(i % 2), (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);
        var decoded = new List<uint>();
        e._traceBlockDecodedForTest = decoded.Add;

        var (spans, report) = spansOut ? await Read(e, [Trace(0), Trace(1)], max: 50)
                                       : await Read(e, [Trace(0), Trace(1)], maxRows: Block + 1);

        Assert.Equal(spansOut ? 50 : 2 * Block, spans.Count);
        Assert.Equal(spansOut ? [3u] : [3u, 2u], decoded);
        Assert.Equal((TraceReadGaps.Limit, TraceReadGaps.Limit), (report.GapsOf(Trace(0)), report.GapsOf(Trace(1))));
    }

    /// <summary>A read of exactly its limits is whole.</summary>
    [Fact]
    public async Task A_read_that_ends_at_its_limits_is_whole()
    {
        var e = _store.Engine();
        for (int i = 0; i < 2 * Block; i++) Write(e, Trace(1), (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);

        var (spans, report) = await Read(e, [Trace(1)], perTrace: 2 * Block, max: 2 * Block, maxRows: 2 * Block);

        Assert.Equal(2 * Block, spans.Count);
        Assert.Equal(TraceReadGaps.None, report.Gaps);
    }

    /// <summary>
    /// What a read holds is its limits', not its traces': a trace of forty thousand spans under a limit of a hundred
    /// costs a fraction of the trace read whole.
    /// </summary>
    [Fact]
    public async Task What_a_read_costs_is_bounded_by_its_limits()
    {
        const int N = 10 * Block;
        var e = _store.Engine();
        for (int i = 0; i < N; i++) Write(e, Trace(1), (ulong)(i + 1), BaseNano + i * Ms, attrs: Attrs(("body", new string('x', 300))));
        Flush(e);
        await Read(e, [Trace(1)], perTrace: 100);

        long limited = await Allocated(() => Read(e, [Trace(1)], perTrace: 100));
        long whole   = await Allocated(() => Read(e, [Trace(1)]));

        Assert.True(limited * 10 < whole, $"{limited:N0} bytes under a limit of a hundred spans, {whole:N0} for all {N:N0}");
    }

    private static async Task<long> Allocated(Func<Task> read)
    {
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await read();
        return GC.GetTotalAllocatedBytes(precise: true) - before;
    }

    // ── What it could not read ──────────────────────────────────────────────────

    // Trace 1 in both segments, 2 in the older alone, 3 in the newer alone.
    private TraceStorageEngine TwoSegments(bool index = true)
    {
        var e = _store.Engine(index: index);
        Write(e, Trace(1), 1, BaseNano, duration: 5_000 * Ms);
        Write(e, Trace(2), 2, BaseNano + Ms);
        Flush(e);
        Write(e, Trace(1), 3, BaseNano + 2_000 * Ms, parent: 1);
        Write(e, Trace(3), 4, BaseNano + 2_001 * Ms);
        Flush(e);
        return e;
    }

    [Theory]
    [InlineData(false, TraceReadGaps.Retry)]
    [InlineData(true,  TraceReadGaps.Unreadable)]
    public async Task A_file_that_cannot_be_read_is_said_of_the_traces_in_it(bool damaged, TraceReadGaps gap)
    {
        var e = TwoSegments();
        if (damaged) Damage(Files(e)[1]);
        using var held = damaged ? null : Hold(Files(e)[1]);

        var (spans, report) = await Read(e, [Trace(1), Trace(2), Trace(3)]);

        Assert.Equal([1UL, 2UL], Ids(spans).Order());
        Assert.Equal((gap, TraceReadGaps.None, gap), (report.GapsOf(Trace(1)), report.GapsOf(Trace(2)), report.GapsOf(Trace(3))));
    }

    [Fact]
    public async Task With_no_index_it_is_said_of_every_trace()
    {
        var e = TwoSegments(index: false);
        using var held = Hold(Files(e)[1]);

        var (_, report) = await Read(e, [Trace(1), Trace(2)]);

        Assert.Equal((TraceReadGaps.Retry, TraceReadGaps.Retry), (report.GapsOf(Trace(1)), report.GapsOf(Trace(2))));
    }

    /// <summary>A file that is gone: said by the read that finds it so, and by the next, which has no file to miss, of a trace of its time.</summary>
    [Fact]
    public async Task A_file_that_is_gone_is_said_by_every_later_read()
    {
        var e = TwoSegments();
        File.Delete(Files(e)[1]);

        for (int ask = 0; ask < 2; ask++)
        {
            var (spans, report) = await Read(e, [Trace(1), Trace(2)]);
            Assert.Equal([1UL, 2UL], Ids(spans).Order());
            Assert.Equal((TraceReadGaps.Unreadable, TraceReadGaps.None), (report.GapsOf(Trace(1)), report.GapsOf(Trace(2))));
        }
    }

    /// <summary>
    /// What is lost is said of a trace whose time it is in — as far as the read's window goes: past its top the trace may
    /// run on, but nothing there was asked for.
    /// </summary>
    [Theory]
    [InlineData(3_000, TraceReadGaps.None)]
    [InlineData(4_500, TraceReadGaps.Unreadable)]
    public async Task A_loss_above_the_window_is_not_the_reads(int windowMs, TraceReadGaps said)
    {
        var e = _store.Engine();
        Write(e, Trace(1), 1, BaseNano, duration: 10_000 * Ms);
        Flush(e);
        e.RecordVanishedForTest(BaseNano + 4_000 * Ms, BaseNano + 5_000 * Ms);

        Assert.Equal(said, (await Read(e, [Trace(1)], to: BaseNano + windowMs * Ms)).Report.GapsOf(Trace(1)));
    }

    /// <summary>A merge that lands between the store's list of files and their reading loses nothing, and says nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_merge_under_the_read_is_no_loss(bool index)
    {
        var e = TwoSegments(index);
        e._searchSnapshotTakenForTest = () =>
        {
            e._searchSnapshotTakenForTest = null;
            e.CompactSmallSegments();
        };

        var (spans, report) = await Read(e, [Trace(1), Trace(3)]);

        Assert.Single(e.ColdSegmentsForTest);
        Assert.Equal([1UL, 3UL, 4UL], Ids(spans).Order());
        Assert.Equal(TraceReadGaps.None, report.Gaps);
    }

    /// <summary>Coverage withdrawn between its snapshot and the lookup: the files are read whole rather than taken for cleared.</summary>
    [Fact]
    public async Task A_run_gone_before_the_lookup_clears_nothing()
    {
        var e = TwoSegments();
        e._betweenCoverageAndLookupForTest = () =>
        {
            e._betweenCoverageAndLookupForTest = null;
            e.DisableTraceIndexForTest();
        };

        Assert.Equal([1UL, 3UL], Ids((await Read(e, [Trace(1)])).Spans).Order());
    }

    // ── How it ends ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Stopped_it_ends_where_it_is_and_says_so()
    {
        var e = _store.Engine();
        for (int i = 0; i < 3 * Block; i++) Write(e, Trace(1), (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);

        using var before = new CancellationTokenSource();
        before.Cancel();
        var (none, unread) = await Read(e, [Trace(1)], stop: before.Token);
        Assert.Empty(none);
        Assert.True(unread.Stopped);

        using var during = new CancellationTokenSource();
        e._traceBlockDecodedForTest = _ => during.Cancel();
        var (part, partRead) = await Read(e, [Trace(1)], stop: during.Token);
        Assert.Equal(Block, part.Count);
        Assert.True(partRead.Stopped);
    }

    /// <summary>However it ends — cancelled, or left by its caller at the first span — its file is let go of.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Its_file_is_let_go_of_however_it_ends(bool cancelled)
    {
        var e = _store.Engine();
        for (int i = 0; i < 3 * Block; i++) Write(e, Trace(1), (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);
        using var cts = new CancellationTokenSource();
        if (cancelled) e._traceBlockDecodedForTest = _ => cts.Cancel();

        async Task Go()
        {
            await foreach (var _ in e.ReadTracesAsync(Request([Trace(1)]), new TraceReadReport(), cts.Token))
                if (!cancelled) return;
        }
        if (cancelled) await Assert.ThrowsAnyAsync<OperationCanceledException>(Go);
        else           await Go();

        Hold(Files(e)[0]).Dispose();   // refused while anything else has it open
    }

    [Fact]
    public async Task A_closed_store_may_hold_all_of_them()
    {
        var e = TwoSegments();
        e.Dispose();

        var (spans, report) = await Read(e, [Trace(1)]);

        Assert.Empty(spans);
        Assert.Equal(TraceReadGaps.Retry, report.GapsOf(Trace(1)));
    }

    // ── A provider with the one-trace read alone ────────────────────────────────

    /// <summary>The same contract over a provider that has only the read of one trace: window, filter, limits.</summary>
    [Fact]
    public async Task A_provider_with_only_the_one_trace_read_answers_the_same()
    {
        var spans = Enumerable.Range(0, 40).Select(i => new SpanRecord
        {
            TraceId = Trace(i % 4), SpanId = new SpanId((ulong)(i + 1)), StartTimeUnixNano = BaseNano + i * Ms,
            DurationNanos = Ms, Name = i % 8 == 0 ? "slow" : "GET /", ServiceName = "checkout", Status = SpanStatusCode.Ok,
        }).ToArray();
        ITraceProvider one = new OneTrace(spans);

        var (picked, whole) = await Read(one, [Trace(0), Trace(1)], "{ name = \"GET /\" }", BaseNano + 4 * Ms, BaseNano + 30 * Ms);
        Assert.Equal(spans.Where(s => (s.TraceId.Equals(Trace(0)) || s.TraceId.Equals(Trace(1))) && s.Name == "GET /"
                                   && s.StartTimeUnixNano >= BaseNano + 4 * Ms && s.StartTimeUnixNano <= BaseNano + 30 * Ms)
                          .Select(s => s.SpanId.RawValue), Ids(picked).Order());
        Assert.Equal(TraceReadGaps.None, whole.Gaps);

        var (_, cut) = await Read(one, [Trace(0), Trace(1)], "{ name = \"slow\" || name = \"GET /\" }", perTrace: 9);
        Assert.Equal(TraceReadGaps.Limit, cut.GapsOf(Trace(0)));

        var report = new TraceReadReport();
        var three  = new List<SpanRecord>();
        await foreach (var s in one.GetTraceAsync(Trace(0), report, 3))
        {
            Assert.Equal(TraceReadGaps.Limit, report.Gaps);   // complete before the first span
            three.Add(s);
        }
        Assert.Equal([1UL, 5UL, 9UL], Ids(three));
        Assert.Equal(TraceReadGaps.Limit, report.Gaps);
    }

    private sealed class OneTrace(SpanRecord[] spans) : ITraceProvider
    {
        public async IAsyncEnumerable<SpanRecord> GetTraceAsync(
            TraceId traceId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            foreach (var s in spans)
                if (s.TraceId.Equals(traceId)) yield return s;
        }

        public IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null,
            SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null,
            short? httpStatusCode = null, int limit = 200, IReadOnlyList<AttrHint>? attrHints = null,
            bool rootOnly = false, SpanScanFloor? scanFloor = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private static TraceRead Request(IReadOnlyCollection<TraceId> traces, long from = long.MinValue) => new()
    {
        TraceIds = traces, FromNano = from, ToNano = long.MaxValue, Predicate = TruePredicate.Instance,
    };

    private static async Task<(List<SpanRecord> Spans, TraceReadReport Report)> Read(
        ITraceProvider store, IReadOnlyCollection<TraceId> traces, string query = "{}", long from = long.MinValue, long to = long.MaxValue,
        int perTrace = TraceRead.DefaultMaxSpansPerTrace, int max = TraceRead.DefaultMaxSpans, int maxRows = TraceRead.DefaultMaxRows,
        bool rowsOnly = false, bool attributes = true, CancellationToken stop = default)
    {
        var report = new TraceReadReport();
        var spans  = new List<SpanRecord>();
        await foreach (var s in store.ReadTracesAsync(new TraceRead
                       {
                           TraceIds = traces, FromNano = from, ToNano = to, Predicate = TraceQLParser.Parse(query),
                           MaxSpansPerTrace = perTrace, MaxSpans = max, MaxRows = maxRows, Stop = stop,
                           RowAttributesOnly = rowsOnly, WithAttributes = attributes,
                       }, report))
            spans.Add(s);
        return (spans, report);
    }
}
