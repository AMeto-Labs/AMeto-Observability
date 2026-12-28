using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;
using static Ameto.Storage.Tests.TraceReadStore;

namespace Ameto.Storage.Tests;

/// <summary>
/// MANY TRACES READ BY ID AT ONCE (Д5), <see cref="ITraceProvider.ReadTracesAsync"/>: every span of each that the
/// filter selects in the window, each once, wherever it lies; a page unpacked once however many of the traces are in
/// it; bounded, and what it left out said of the trace it left out of.
/// </summary>
public sealed class TraceBatchReadTests : IDisposable
{
    /// <summary>The rows of a page. One trace is cut at twice the size a page is meant to have, hence the halves below.</summary>
    private const int Page = 500;

    private readonly TraceReadStore _store = new();

    public void Dispose() => _store.Dispose();

    // ── What it gives ───────────────────────────────────────────────────────────

    /// <summary>
    /// Three traces over two segments and the unflushed spans, among others; a filter that leaves some of their spans
    /// out, and a window that leaves out one at each end.
    /// </summary>
    [Fact]
    public async Task Every_selected_span_of_the_traces_comes_once_from_wherever_it_lies()
    {
        var e = _store.Engine(page: 100);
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

    /// <summary>
    /// Those in memory are copied out some at a time, as many as a reader can have beside each other: all of them at once would be a tier once more, and with
    /// what it has once for all spans of a sender there for each. They are those of one moment all the same, whatever goes on meanwhile.
    /// </summary>
    [Theory]
    [InlineData(1_300, 0, 512)]
    [InlineData(100, 100_000, 11)]
    public async Task Unflushed_spans_are_handed_over_some_at_a_time(int count, int attributes, int most)
    {
        var e = _store.Engine();
        byte[] map = attributes == 0 ? [] : [0x81, 0xa1, (byte)'a', 0xc6, 0, (byte)(attributes >> 16), (byte)(attributes >> 8), (byte)attributes, .. new byte[attributes]];
        for (int i = 0; i < count; i++) Write(e, Trace(i % 3), (ulong)(i + 1), BaseNano + i * Ms, attrs: map);

        var asked  = new Counts();
        var report = new TraceReadReport();
        var spans  = new List<SpanRecord>();
        int taken  = 0, steps = 0;
        await foreach (var s in e.ReadTracesAsync(new TraceRead { TraceIds = [Trace(0), Trace(1), Trace(2)], FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = asked, WithAttributes = true }, report))
        {
            if (asked.Spans > taken)
            {
                Assert.Equal(spans.Count, taken);                  // all of those before have been handed over
                Assert.InRange(asked.Spans - taken, 1, most);
                taken = asked.Spans;
                if (steps++ == 0)
                {
                    Flush(e);
                    for (int i = 0; i < 50; i++) Write(e, Trace(i % 3), (ulong)(10_000 + i), BaseNano + i * Ms);
                }
            }
            Assert.Equal(map.Length, s.AttributesBytes.Length);
            spans.Add(s);
        }

        Assert.Equal(Enumerable.Range(1, count).Select(static i => (ulong)i), Ids(spans).Order());
        Assert.Equal((count, TraceReadGaps.None), (taken, report.Gaps));
        Assert.Equal((count + most - 1) / most, steps);
    }

    /// <summary>Selects every span, and counts how many it was asked about.</summary>
    private sealed class Counts : SpanPredicate
    {
        public int Spans;

        public override bool? Evaluate(SpanRecord span) { Spans++; return true; }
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

    /// <summary>So it is while the first one is on its way into a file; and the trace read alone has the same copy.</summary>
    [Fact]
    public async Task Of_two_copies_the_one_that_came_while_the_other_was_flushed_is_kept()
    {
        var e = _store.Engine();
        Write(e, Trace(1), 1, BaseNano, name: "old");
        var (among, alone) = (new List<SpanRecord>(), new List<SpanRecord>());
        Task? reads = null;
        e._beforeSegmentWrite = () =>
        {
            Write(e, Trace(1), 1, BaseNano, name: "new");
            reads = ReadBoth();
        };
        Flush(e);
        await reads!;
        Assert.Equal(("new", "new"), (Assert.Single(among).Name, Assert.Single(alone).Name));

        async Task ReadBoth()
        {
            among.AddRange((await Read(e, [Trace(1)])).Spans);
            await foreach (var span in e.GetTraceAsync(Trace(1))) alone.Add(span);
        }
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

    /// <summary>The window's bottom is inside an instant that runs over two pages of one trace: its spans come from both.</summary>
    [Fact]
    public async Task An_instant_over_two_pages_at_the_windows_bottom_is_read_from_both()
    {
        var e = _store.Engine(page: Page / 2);
        long instant = BaseNano + 10_000 * Ms;
        for (int i = 0; i < 2 * Page; i++)
            Write(e, Trace(1), (ulong)(i + 1), i < Page - 100 ? BaseNano + i * Ms : i < Page + 100 ? instant : instant + i * Ms);
        Flush(e);
        Assert.Equal(2, Files(e)[0].Pages.Length);

        Assert.Equal(200, (await Read(e, [Trace(1)], from: instant, to: instant)).Spans.Count);
        Assert.Equal(Page + 100, (await Read(e, [Trace(1)], from: instant)).Spans.Count);
    }

    // ── What it reads ───────────────────────────────────────────────────────────

    /// <summary>
    /// Ten traces of the second of four pages, and one of the last: two pages are unpacked, each once — not a page per
    /// trace, and not those that hold none of them.
    /// </summary>
    [Fact]
    public async Task A_page_is_unpacked_once_however_many_of_the_traces_are_in_it()
    {
        const int ATrace = Page / 10;
        var e = _store.Engine(page: Page);
        for (int i = 0; i < 4 * Page; i++) Write(e, Trace(i / ATrace), (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);
        Assert.Equal([Page, Page, Page, Page], Files(e)[0].Pages.Select(static p => p.Rows));
        var read = new List<int>();
        e._pageReadForTest = read.Add;

        var (spans, _) = await Read(e, [.. Enumerable.Range(10, 10).Append(35).Select(Trace)]);

        Assert.Equal(Page + ATrace, spans.Count);
        Assert.Equal([1, 3], read.Order());
    }

    /// <summary>
    /// A PRODUCER OF 64-BIT IDS leaves the first half of a trace id zero in all of them. The traces asked for are told
    /// apart by the whole id, and no page is unpacked twice.
    /// </summary>
    [Fact]
    public async Task Traces_whose_ids_share_their_first_half_are_told_apart()
    {
        var e = _store.Engine();
        for (int i = 0; i < 2 * Page; i++) Write(e, new TraceId(0, (ulong)(1 + i % 100)), (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);
        var read = new List<int>();
        e._pageReadForTest = read.Add;

        var (spans, report) = await Read(e, [new TraceId(0, 3), new TraceId(0, 77)]);

        Assert.Equal(Enumerable.Range(0, 2 * Page).Where(static i => i % 100 is 2 or 76).Select(static i => (ulong)(i + 1)), Ids(spans).Order());
        Assert.Equal([0, 1], read.Order());
        Assert.Equal(TraceReadGaps.None, report.Gaps);
    }

    /// <summary>
    /// For a row per trace only a span that can be the one shown comes with its attributes: the root — or, in a trace
    /// that has none here, the earliest, in whichever page and order it is met.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task For_rows_only_the_span_a_row_shows_brings_its_attributes(bool flush)
    {
        var e = _store.Engine();
        Write(e, Trace(1), 1, BaseNano, attrs: Attrs(("http.route", "/orders")));
        for (int i = 1; i < 50; i++) Write(e, Trace(1), (ulong)(i + 1), BaseNano + i * Ms, parent: 1, attrs: Attrs(("db.statement", "select 1")));
        for (int i = 0; i < Page + 50; i++) Write(e, Trace(2), (ulong)(i + 1_001), BaseNano + i * Ms, parent: 999, attrs: Attrs(("k", "v")));
        if (flush) Flush(e);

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
        var e = _store.Engine(page: Page / 2);
        for (int i = 0; i < 4 * Page; i++) Write(e, Trace(i % 2), (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);
        var read = new List<int>();
        e._pageReadForTest = read.Add;

        var (spans, report) = spansOut ? await Read(e, [Trace(0), Trace(1)], max: 50)
                                       : await Read(e, [Trace(0), Trace(1)], maxRows: Page + 1);

        Assert.Equal(spansOut ? 50 : 2 * Page, spans.Count);
        Assert.Equal(spansOut ? 1 : 2, read.Count);
        Assert.Equal((TraceReadGaps.Limit, TraceReadGaps.Limit), (report.GapsOf(Trace(0)), report.GapsOf(Trace(1))));
    }

    /// <summary>A read of exactly its limits is whole.</summary>
    [Fact]
    public async Task A_read_that_ends_at_its_limits_is_whole()
    {
        var e = _store.Engine();
        for (int i = 0; i < 2 * Page; i++) Write(e, Trace(1), (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);

        var (spans, report) = await Read(e, [Trace(1)], perTrace: 2 * Page, max: 2 * Page, maxRows: 2 * Page);

        Assert.Equal(2 * Page, spans.Count);
        Assert.Equal(TraceReadGaps.None, report.Gaps);
    }

    /// <summary>
    /// What a read holds is its limits', not its traces': a trace of forty thousand spans under a limit of a hundred
    /// costs a fraction of the trace read whole.
    /// </summary>
    [Fact]
    public async Task What_a_read_costs_is_bounded_by_its_limits()
    {
        const int N = 40_000;
        var e = _store.Engine(page: PageSize.Standard.Rows);
        for (int i = 0; i < N; i++) Write(e, Trace(1), (ulong)(i + 1), BaseNano + i * Ms, attrs: Attrs(("body", new string('x', 300))));
        Flush(e);

        long limited = await FewestAllocated(() => Read(e, [Trace(1)], perTrace: 100));
        long whole   = await FewestAllocated(() => Read(e, [Trace(1)]));

        Assert.True(limited * 10 < whole, $"{limited:N0} bytes under a limit of a hundred spans, {whole:N0} for all {N:N0}");
    }

    // ── What it could not read ──────────────────────────────────────────────────

    // Trace 1 in both segments, 2 in the older alone, 3 in the newer alone.
    private TraceStorageEngine TwoSegments()
    {
        var e = _store.Engine();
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
        var file = Files(e)[1];
        if (damaged) Damage(file);
        using var refused = damaged ? null : Refuse(file, file.Pages[0].Offset);

        var (spans, report) = await Read(e, [Trace(1), Trace(2), Trace(3)]);

        Assert.Equal([1UL, 2UL], Ids(spans).Order());
        Assert.Equal((gap, TraceReadGaps.None, gap), (report.GapsOf(Trace(1)), report.GapsOf(Trace(2)), report.GapsOf(Trace(3))));
    }

    /// <summary>Which traces a file has could not be looked up: any of them may be in it.</summary>
    [Fact]
    public async Task Of_a_file_that_does_not_say_what_traces_it_has_it_is_said_of_every_trace()
    {
        var e = TwoSegments();
        using var refused = Refuse(Files(e)[1], Files(e)[1].PlaceOf(SegmentPart.DirectoryBlocks).Offset);

        var (spans, report) = await Read(e, [Trace(1), Trace(2)]);

        Assert.Equal([1UL, 2UL], Ids(spans).Order());
        Assert.Equal((TraceReadGaps.Retry, TraceReadGaps.Retry), (report.GapsOf(Trace(1)), report.GapsOf(Trace(2))));
    }

    /// <summary>
    /// A file says in blocks where its traces are. One that is not handed over costs those it is of, and each trace may
    /// be one of them; what the blocks before it said is read.
    /// </summary>
    [Fact]
    public async Task What_a_directory_said_before_it_failed_is_read()
    {
        const int Traces = 2_500;
        var e = _store.Engine();
        for (int i = 0; i < Traces; i++) Write(e, Trace(i), (ulong)(i + 1), BaseNano + i);
        Flush(e);
        var file = Assert.Single(Files(e));
        var (at, length) = file.PlaceOf(SegmentPart.DirectoryBlocks);
        int blocks = 0;
        file.ReadingForTest = asked => { if (asked >= at && asked < at + length && ++blocks == 2) throw new IOException("not now"); };

        var (spans, report) = await Read(e, [.. Enumerable.Range(0, Traces).Select(Trace)]);

        var said = Enumerable.Range(0, Traces).OrderBy(static i => TraceDirectory.HashOf(Trace(i))).Take(TraceDirectory.BlockEntries);
        Assert.Empty(said.Select(static i => (ulong)(i + 1)).Except(Ids(spans)));       // and others that are on the same pages
        Assert.Equal((2, TraceReadGaps.Retry), (blocks, report.Gaps));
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
        var e = _store.Engine(lost: (BaseNano + 4_000 * Ms, BaseNano + 5_000 * Ms));
        Write(e, Trace(1), 1, BaseNano, duration: 10_000 * Ms);
        Flush(e);

        Assert.Equal(said, (await Read(e, [Trace(1)], to: BaseNano + windowMs * Ms)).Report.GapsOf(Trace(1)));
    }

    /// <summary>A merge that lands between the store's list of files and their reading loses nothing, and says nothing.</summary>
    [Fact]
    public async Task A_merge_under_the_read_is_no_loss()
    {
        var e = TwoSegments();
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

    // ── How it ends ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Stopped_it_ends_where_it_is_and_says_so()
    {
        var e = _store.Engine(page: Page / 2);
        for (int i = 0; i < 3 * Page; i++) Write(e, Trace(1), (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);

        using var before = new CancellationTokenSource();
        before.Cancel();
        var (none, unread) = await Read(e, [Trace(1)], stop: before.Token);
        Assert.Empty(none);
        Assert.True(unread.Stopped);

        using var during = new CancellationTokenSource();
        e._pageReadForTest = _ => during.Cancel();
        var (part, partRead) = await Read(e, [Trace(1)], stop: during.Token);
        Assert.Equal(Page, part.Count);
        Assert.True(partRead.Stopped);
    }

    /// <summary>
    /// A store has files of weeks, and the directory of each is asked for the traces. Before each it is asked whether the
    /// read is to go on; when the one before was the last, or the others are of another time, it has come to its end.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(3)]
    public async Task Stopped_it_looks_into_no_more_files(int files)
    {
        // Five files an hour apart, the newest first, and a read of the last hours. None has the trace, and none can tell that without a look.
        const long Hour = 3_600_000 * Ms;
        var e = _store.Engine();
        for (int i = 0; i < 5; i++)
        {
            Write(e, Trace(i), 1, BaseNano + i * Hour);
            Flush(e);
        }
        var nobodys = Enumerable.Range(10, 1_000).Select(Trace).MaxBy(TraceDirectory.HashOf);
        for (int stopsAt = 1; stopsAt <= files; stopsAt++)
        {
            using var stop = new CancellationTokenSource();
            int looks = 0;
            foreach (var file in Files(e)) file.ReadingForTest = _ => { if (++looks == stopsAt) stop.Cancel(); };

            var (spans, report) = await Read(e, [nobodys], from: BaseNano + (5 - files) * Hour, stop: stop.Token);

            Assert.Empty(spans);
            Assert.Equal((stopsAt, stopsAt < files), (looks, report.Stopped));
        }
    }

    /// <summary>However it ends — cancelled, or left by its caller at the first span — its file is let go of.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Its_file_is_let_go_of_however_it_ends(bool cancelled)
    {
        var e = _store.Engine(page: Page / 2);
        for (int i = 0; i < 3 * Page; i++) Write(e, Trace(1), (ulong)(i + 1), BaseNano + i * Ms);
        Flush(e);
        using var cts = new CancellationTokenSource();
        if (cancelled) e._pageReadForTest = _ => cts.Cancel();

        async Task Go()
        {
            await foreach (var _ in e.ReadTracesAsync(Request([Trace(1)]), new TraceReadReport(), cts.Token))
                if (!cancelled) return;
        }
        if (cancelled) await Assert.ThrowsAnyAsync<OperationCanceledException>(Go);
        else           await Go();

        await AssertLetGoAsync(e, Files(e)[0]);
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
