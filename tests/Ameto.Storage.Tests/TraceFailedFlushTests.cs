using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Ingestion;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// A FLUSH THAT CANNOT BE WRITTEN COSTS NO SPAN AND NO ANSWER. Its spans stay where they are, in memory and in the log; every read finds them there; and they are the
/// first to be written when the disk is well again. What comes in meanwhile is a tier of its own behind them. Both together have a limit: past
/// it nothing more is taken in, which who holds the spans is told by an exception, and they are offered again.
/// </summary>
public sealed class TraceFailedFlushTests : IDisposable
{
    /// <summary>Bound on a step a correct engine ends at once. Only a hang reaches it.</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-failedflush-" + Guid.NewGuid().ToString("N"));
    private readonly SpanLogLines _lines = new();
    private readonly List<TraceStorageEngine> _engines = [];

    public void Dispose()
    {
        FileRefusal.ForTest.Value = null;
        SpanStartIndex.ShapeForTest.Value = null;
        foreach (var engine in _engines) engine.Dispose();
        TestDataDirectory.Delete(_dir);
    }

    private sealed class Lines(SpanLogLines to) : ILogger<TraceStorageEngine>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? fault, Func<TState, Exception?, string> text) => to.Log(level, id, state, fault, text);
    }

    private TraceStorageEngine Start(TracesOptions? options = null, TimeProvider? clock = null, string? directory = null)
    {
        var engine = new TraceStorageEngine(directory ?? _dir, new Lines(_lines), options, pools: null, rewriteGate: null, clock);
        _engines.Add(engine);
        engine.LoadColdSegments();
        return engine;
    }

    private TraceStorageEngine Restart(TraceStorageEngine before)
    {
        before.Dispose();
        return Start();
    }

    private static SpanIngestItem[] Spans(int first, int count) => [.. Enumerable.Range(first, count).Select(static id => new SpanIngestItem
    {
        TraceId           = new TraceId(9, (ulong)(id / 4) + 1),
        SpanId            = new SpanId((ulong)id),
        ParentSpanId      = id % 4 == 0 ? default : new SpanId((ulong)id - 1),
        StartTimeUnixNano = 1_785_000_000_000_000_000L + id * 1_000_000L,
        DurationNanos     = 1_000,
        Name              = "GET /api/thing/" + id % 5,
        ServiceName       = "billing",
        Kind              = SpanKind.Server,
        AttributesBytes   = [0x81, 0xA1, (byte)'k', 0xCE, .. BitConverter.GetBytes(id * 7919)],
    })];

    private static ulong[] Ids(int first, int count) => [.. Enumerable.Range(first, count).Select(static i => (ulong)i)];

    /// <summary>All spans of the files and of the memory, as often as they are there.</summary>
    private static ulong[] All(TraceStorageEngine engine) =>
        [.. engine.UnflushedSpansForTest.Concat(engine.ColdSegmentsForTest.SelectMany(SpanSegmentTests.SpansOf)).Select(static s => s.SpanId.RawValue).Order()];

    private string[] LogFiles(string? directory = null) => [.. Directory.GetFiles(directory ?? _dir, "*.wal").Select(static p => Path.GetFileName(p)!).Order(StringComparer.Ordinal)];

    /// <summary>What the next start finds when this server is killed now.</summary>
    private ulong[] AfterAKill()
    {
        string copy = Path.Combine(_dir, "killed");
        SpanLogFiles.Copy(_dir, copy);
        try
        {
            using var next = new TraceStorageEngine(copy, NullLogger<TraceStorageEngine>.Instance);
            next.LoadColdSegments();
            return All(next);
        }
        finally { TestDataDirectory.Delete(copy); }
    }

    public enum Fault { BeforeTheFile, Writing, Naming, Listing }

    private static IOException NoRoom() => new("There is not enough space on the disk.");

    /// <summary>From here on every flush fails, at one of the steps of it that can.</summary>
    private static void Fail(TraceStorageEngine engine, Fault at = Fault.Writing)
    {
        switch (at)
        {
            case Fault.BeforeTheFile: engine._beforeSegmentWrite           = static () => throw NoRoom(); break;
            case Fault.Writing:       engine.StoreForTest.WritingForTest   = static _ => throw NoRoom(); break;
            case Fault.Naming:        engine.StoreForTest.NameFile         = static (_, _) => throw NoRoom(); break;
            case Fault.Listing:       engine.StoreForTest.ChangingForTest  = static () => throw NoRoom(); break;
        }
    }

    private static void Heal(TraceStorageEngine engine)
    {
        engine._beforeSegmentWrite          = null;
        engine.StoreForTest.WritingForTest  = null;
        engine.StoreForTest.NameFile        = static (file, path) => file.MoveTo(path);
        engine.StoreForTest.ChangingForTest = null;
    }

    // ── The spans of it ──────────────────────────────────────────────

    [Theory]
    [InlineData(Fault.BeforeTheFile)]
    [InlineData(Fault.Writing)]
    [InlineData(Fault.Naming)]
    [InlineData(Fault.Listing)]
    public async Task Its_spans_are_read_from_where_they_are_and_written_before_those_that_came_after(Fault at)
    {
        var engine = Start();
        Assert.Equal(100, engine.WriteSpans(Spans(1, 100)));
        Fail(engine, at);
        engine.FlushHotTier();
        Assert.Equal(50, engine.WriteSpans(Spans(101, 50)));
        engine.FlushHotTier();                                   // the first again, and no better

        Assert.Equal(0, engine.ColdSegmentCountForTest);
        Assert.Equal(Ids(1, 150), All(engine));
        Assert.Equal(Ids(101, 50), engine.HotSpansForTest.Select(static s => s.SpanId.RawValue));
        Assert.Equal(Ids(1, 150), AfterAKill());
        await AssertReads();

        Heal(engine);
        engine.WriteSpans(Spans(151, 1));
        engine.FlushHotTier();
        Assert.Equal([100L, 51L], engine.ColdSegmentsForTest.OrderBy(static f => f.Facts.Starts.From).Select(static f => f.Facts.Spans));
        Assert.True(engine.ColdSegmentsForTest.MinBy(static f => f.Facts.Generation)!.Facts.Spans == 100, "the later spans were written first");
        Assert.Empty(engine.UnflushedSpansForTest);
        Assert.Empty(LogFiles());
        Assert.Equal(Ids(1, 151), All(engine));
        Assert.Equal(Ids(1, 151), All(Restart(engine)));

        async Task AssertReads()
        {
            var found = new List<ulong>();
            await foreach (var s in engine.SearchSpansAsync(limit: 1_000)) found.Add(s.SpanId.RawValue);
            Assert.Equal(Ids(1, 150).Reverse(), found);
            // The trace that has spans of both: 100 of the flush, 101 to 103 after it.
            found.Clear();
            await foreach (var s in engine.GetTraceAsync(new TraceId(9, 26))) found.Add(s.SpanId.RawValue);
            Assert.Equal(Ids(100, 4), found);
            var list = await engine.GetTraceListAsync(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddYears(200), null, null, null, null, null, 1_000);
            Assert.Equal(38, list.Rows.Count);
            Assert.Equal(150, list.Rows.Sum(static row => row.SpanCount));
        }
    }

    /// <summary>
    /// The first spans of it could not be put back in front of those that came after, for want of memory, and were let go of by the flush of those. Nothing is put back now: that a
    /// flush fails takes no memory at all.
    /// </summary>
    [Fact]
    public void That_a_flush_fails_makes_nothing_and_changes_nothing()
    {
        var engine = Start(clock: new ManualTimeProvider());
        engine.WriteSpans(Spans(1, 2_000));
        Fail(engine, Fault.BeforeTheFile);
        engine.FlushHotTier();
        var before = engine.UnflushedSpansForTest;
        long fewest = AllocationWindows.Measure(20_000, _ => engine.FlushHotTier()).Fewest;
        Assert.True(fewest < 20_000, $"a flush of 2,000 spans that fails allocates {fewest} bytes");
        Assert.Equal(before.Select(static s => SpanQuestions.Text(s)), engine.UnflushedSpansForTest.Select(static s => SpanQuestions.Text(s)));
    }

    // ── The next try ─────────────────────────────────────────────────

    [Fact]
    public void It_is_tried_again_after_a_pause_that_grows_and_a_stop_does_not_wait_for_it()
    {
        var clock  = new ManualTimeProvider();
        var engine = Start(new TracesOptions { HotTierFlushAge = TimeSpan.Zero }, clock);
        int tries  = 0;
        engine._beforeSegmentWrite = () => { tries++; throw NoRoom(); };
        engine.WriteSpans(Spans(1, 600));                        // enough for a due check to write them

        int expected = 1;
        Due("at first");
        foreach (int pause in new[] { 1, 2, 4, 8, 10, 10 })
        {
            Due($"right after failure {expected}");
            engine.WriteSpan(Spans(1_000 + expected, 1)[0]);     // nor does the ingest begin one
            engine.WaitForFlushForTest();
            clock.Advance(TimeSpan.FromSeconds(pause) - TimeSpan.FromMilliseconds(1));
            Due($"a millisecond before {pause} s were over");
            clock.Advance(TimeSpan.FromMilliseconds(1));
            expected++;
            Due($"after {pause} s");
        }
        expected++;
        engine.FlushHotTier();
        Assert.Equal(expected, tries);

        // After one that went through a failure is the first of its row again.
        engine._beforeSegmentWrite = null;
        engine.FlushHotTier();
        Assert.Equal(2, engine.ColdSegmentCountForTest);
        engine._beforeSegmentWrite = () => { tries++; throw NoRoom(); };
        engine.WriteSpans(Spans(2_000, 600));
        expected++;
        Due("at first");
        clock.Advance(TimeSpan.FromSeconds(1));
        expected++;
        Due("after a second");
        engine._beforeSegmentWrite = null;

        void Due(string when)
        {
            engine.FlushIfDue();
            engine.WaitForFlushForTest();
            Assert.True(tries == expected, $"{when}: {tries} tries for {expected}");
        }
    }

    /// <summary>The ingest tries it again too, once the pause is over: with frames coming in there need be no due check.</summary>
    [Fact]
    public void A_frame_that_comes_in_after_the_pause_begins_it()
    {
        var clock  = new ManualTimeProvider();
        var engine = Start(new TracesOptions { HotTierMaxBytes = 1 }, clock);
        Fail(engine);
        engine.WriteSpans(Spans(1, 1));
        engine.WaitForFlushForTest();
        Heal(engine);
        engine.WriteSpans(Spans(2, 1));
        engine.WaitForFlushForTest();
        Assert.Equal(0, engine.ColdSegmentCountForTest);
        clock.Advance(TimeSpan.FromSeconds(1));
        engine.WriteSpans(Spans(3, 1));
        engine.WaitForFlushForTest();
        Assert.Equal(Ids(1, 1), engine.ColdSegmentsForTest.SelectMany(SpanSegmentTests.SpansOf).Select(static s => s.SpanId.RawValue));
        engine.WriteSpans(Spans(4, 1));                          // and the live one next, which has long had its size
        engine.WaitForFlushForTest();
        Assert.Equal(2, engine.ColdSegmentCountForTest);
        Assert.Empty(engine.UnflushedSpansForTest);
        Assert.Equal(Ids(1, 4), All(engine));
    }

    [Fact]
    public void It_is_said_at_once_and_then_once_a_minute()
    {
        var clock  = new ManualTimeProvider();
        var engine = Start(new TracesOptions { HotTierFlushAge = TimeSpan.Zero }, clock);
        Fail(engine);
        engine.WriteSpans(Spans(1, 600));
        string[] Said() => [.. _lines.Of(LogLevel.Error).Where(static line => line.StartsWith("Failed to flush", StringComparison.Ordinal))];
        var at = new List<int>();
        for (int second = 0; second <= 130; second++)
        {
            int before = Said().Length;
            engine.FlushIfDue();
            engine.WaitForFlushForTest();
            if (Said().Length > before) at.Add(second);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Equal([0, 65, 125], at);                          // the tries are at 0, 1, 3, 7, 15, 25, 35 …
        Assert.Contains("1 time(s) in a row", Said()[0]);
        Assert.Contains("600 spans stay in memory", Said()[0]);
        Assert.Contains("10 time(s) in a row", Said()[1]);

        // The first of the next row is said whenever it comes.
        Heal(engine);
        engine.FlushHotTier();
        Fail(engine);
        engine.WriteSpans(Spans(601, 1));
        engine.FlushHotTier();
        Assert.Equal(4, Said().Length);
        Heal(engine);
    }

    // ── The log meanwhile ────────────────────────────────────────────

    /// <summary>Each attempt used to have the log go on in a file of its own: three hundred of them for three hundred requests.</summary>
    [Fact]
    public void The_log_has_two_files_however_often_it_is_tried()
    {
        var engine = Start(new TracesOptions { HotTierMaxBytes = 20_000 });
        engine.LoadColdSegments();
        Fail(engine);
        for (int i = 0; i < 100; i++)
        {
            engine.WriteSpans(Spans(1 + i * 50, 50));
            engine.WaitForFlushForTest();
            if (i % 10 == 0) engine.FlushHotTier();
            Assert.InRange(LogFiles().Length, 1, 2);
        }
        Assert.Equal(Ids(1, 5_000), AfterAKill());
        Heal(engine);
        engine.FlushHotTier();
        Assert.Empty(LogFiles());
        Assert.Equal(Ids(1, 5_000), All(engine));
    }

    /// <summary>
    /// Where a directory cannot be written through to the disk no name of a file is ever safe. The log is kept a flush longer then, and no longer: kept until the name is safe
    /// it was all there, and a restart took all of it back beside the segments that have it.
    /// </summary>
    [Fact]
    public void A_directory_that_is_never_safe_costs_a_file_of_the_log_and_no_span_twice()
    {
        var engine = Start();
        engine.StoreForTest.NameFile = static (file, path) => { file.MoveTo(path); return false; };
        for (int flush = 0; flush < 5; flush++)
        {
            engine.WriteSpans(Spans(1 + flush * 10, 10));
            engine.FlushHotTier();
            Assert.Single(LogFiles());
            Assert.Equal(Ids(1, 10 + flush * 10), AfterAKill());
        }
        // The file is there after a stop in good order too, and the next start sees that the segment has its spans.
        engine.LogForTest.SyncDirectory = static _ => false;
        engine.Dispose();
        Assert.Single(LogFiles());
        engine = Restart(engine);
        Assert.Empty(LogFiles());
        Assert.Empty(engine.UnflushedSpansForTest);
        Assert.Equal(Ids(1, 50), All(engine));
    }

    /// <summary>The segment is listed before the log lets go of its files. A merge must not take it away in between: the mark names it.</summary>
    [Fact]
    public void A_segment_the_log_has_not_let_go_for_is_not_merged_away()
    {
        var engine = Start();
        for (int i = 0; i < 3; i++)
        {
            engine.WriteSpans(Spans(1 + i * 100, 100));
            engine.FlushHotTier();
        }
        ulong[]? killed = null;
        int merges = -1;
        engine.LogForTest.DeleteFile = path =>
        {
            merges = engine.StoreForTest.Merge(new BackgroundRewriteGate(), CancellationToken.None);
            killed = AfterAKill();
            File.Delete(path);
        };
        engine.WriteSpans(Spans(301, 100));
        engine.FlushHotTier();
        Assert.Equal(Ids(1, 400), killed);
        Assert.Equal(1, merges);                                 // the three before it, whose day is over
        Assert.Equal([100L, 300L], engine.ColdSegmentsForTest.Select(static f => f.Facts.Spans).Order());
        Assert.Equal(1, engine.StoreForTest.Merge(new BackgroundRewriteGate(), CancellationToken.None));
        Assert.Equal(400L, Assert.Single(engine.ColdSegmentsForTest).Facts.Spans);
        Assert.Equal(Ids(1, 400), All(engine));
    }

    // ── How much there may be ────────────────────────────────────────

    /// <summary>An engine that asks for a flush after every frame, and has no room for more than a thousand spans.</summary>
    private TraceStorageEngine StartSmall(bool byBytes, TimeProvider? clock = null)
    {
        var engine = Start(new TracesOptions { HotTierMaxBytes = 1 }, clock);
        if (byBytes) engine._mostUnflushedBytes = 1_000 * (SpanRows.BytesOfRow + Spans(1, 1)[0].AttributesBytes.Length);
        else         engine._mostUnflushedSpans = 1_000;
        engine._longestWaitForRoom = TimeSpan.Zero;
        return engine;
    }

    private static int Offer(TraceStorageEngine engine, SpanIngestItem[] spans, out Exception? fault)
    {
        var batch = new ItemSpanBatch(spans);
        int taken = 0;
        fault = null;
        try { engine.WriteRaw(ref batch, ref taken); }
        catch (Exception ex) { fault = ex; }
        finally { batch.Dispose(); }
        return taken;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Past_the_most_there_may_be_nothing_is_taken_in_until_something_was_written(bool byBytes)
    {
        var clock  = new ManualTimeProvider();
        var engine = StartSmall(byBytes, clock);
        Fail(engine);
        var spans = Spans(1, 3_000);

        // Two frames: with one there is still room for the next.
        Assert.Equal(2 * SpanLog.MostSpans, Offer(engine, spans, out var fault));
        Assert.Contains("1,024 spans", Assert.IsType<IOException>(fault).Message);
        Assert.Equal(Ids(1, 1_024), All(engine));
        Assert.Equal(1_024, SpanLogFiles.Read(_dir).Count);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(0, Offer(engine, spans[1_024..], out fault));
            Assert.NotNull(fault);
            clock.Advance(TimeSpan.FromSeconds(20));             // it is tried again, and no better
        }
        Assert.Equal(Ids(1, 1_024), All(engine));
        Assert.Equal(1_024, SpanLogFiles.Read(_dir).Count);

        // The disk is well: who offers them again has the flush begun by that, and waits for it.
        Heal(engine);
        engine._longestWaitForRoom = HangGuard;
        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(3_000 - 1_024, Offer(engine, spans[1_024..], out fault));
        Assert.Null(fault);
        engine.FlushHotTier();
        Assert.Equal(Ids(1, 3_000), All(engine));
        Assert.Empty(LogFiles());
    }

    /// <summary>Spans that come faster than they can be written wait for the flush that is under way, for as long as one may take, and are refused after that.</summary>
    [Fact]
    public async Task A_flush_that_is_slow_is_waited_for_and_not_for_ever()
    {
        var engine = StartSmall(byBytes: false);
        using var gate = new ManualResetEventSlim();
        engine._beforeSegmentWrite = () => gate.Wait(HangGuard);
        var spans = Spans(1, 3_000);
        engine._longestWaitForRoom = TimeSpan.FromMilliseconds(20);
        Assert.Equal(1_024, Offer(engine, spans, out var fault));
        Assert.NotNull(fault);
        Assert.Equal(1_024, engine.UnflushedSpansForTest.Count);

        engine._longestWaitForRoom = HangGuard;
        var rest = Task.Run(() => { int taken = Offer(engine, spans[1_024..], out var later); return (taken, later); });
        Assert.NotSame(rest, await Task.WhenAny(rest, Task.Delay(200)));
        Assert.Equal(1_024, engine.UnflushedSpansForTest.Count);
        gate.Set();
        var (taken, none) = await rest.WaitAsync(HangGuard);
        Assert.Null(none);
        Assert.Equal(3_000 - 1_024, taken);
        engine._beforeSegmentWrite = null;
        engine.FlushHotTier();
        Assert.Equal(Ids(1, 3_000), All(engine));
    }

    /// <summary>What a full engine makes of the way in: the ring keeps what the drainer could not hand on, and takes no more after that, which an exporter is told.</summary>
    [Fact]
    public async Task Who_sends_more_is_refused_by_the_ring_and_no_span_that_was_accepted_is_lost()
    {
        var pools  = new SpanStringPools();
        var clock  = new ManualTimeProvider();
        var engine = StartSmall(byBytes: false, clock);
        Fail(engine);
        using var ring = new SpanRingBuffer(capacity: 1_024, maxBytes: 8 * 1024 * 1024, pools);
        await using var drainer = new SpanDrainer(ring, engine, NullLogger<SpanDrainer>.Instance, startLoop: false);

        int sent = 0, refused = 0;
        while (refused < 3)
        {
            var h = TraceStorageEngine.HeaderOf(Spans(sent + 1, 1)[0]);
            if (ring.TryEnqueueRaw(in h, "GET /kept"u8, -1, "gateway"u8, [], [])) sent++;
            else refused++;
            Assert.True(sent < 10_000, "nobody is ever refused");
            if (sent % 100 != 0 && refused == 0) continue;
            ring.EndBatch();
            try { drainer.DrainOnce(out _); } catch (IOException) { }
        }
        Assert.True(engine.UnflushedSpansForTest.Count < 1_000 + SpanLog.MostSpans, $"{engine.UnflushedSpansForTest.Count} spans in memory");
        // A few and not a ring full: they are in no log, and a server that is killed now has lost them.
        Assert.InRange(ring.ApproximateCount + drainer.HeldForTest, 1, 300);
        Assert.Equal((3L, 0L, 0L), (ring.RefusedHeldUp, ring.RefusedNoSlot, ring.RefusedNoArena));

        Heal(engine);
        engine._longestWaitForRoom = HangGuard;
        clock.Advance(TimeSpan.FromSeconds(20));
        while (drainer.DrainOnce(out _) > 0) { }
        engine.FlushHotTier();
        Assert.Equal(Ids(1, sent), All(engine));
    }

    /// <summary>A server that was killed with much in its log takes all of it back, whatever there may be: it was taken in before. It is written first.</summary>
    [Fact]
    public void A_start_takes_back_more_than_there_may_be()
    {
        var engine = Start();
        engine.WriteSpans(Spans(1, 2_500));
        Fail(engine);
        engine = Restart(engine);
        engine.Dispose();                                        // written by the stop of this one
        Assert.Empty(LogFiles());

        string killed = Path.Combine(_dir, "another");
        Directory.CreateDirectory(killed);
        using (var log = SpanLog.Open(killed, NullLogger.Instance))
        {
            var batch = new ItemSpanBatch(Spans(1, 2_500));
            for (int at = 0; at < batch.Count; at += 500) log.Append(ref batch, at, 500);
            batch.Dispose();
        }
        engine = Start(new TracesOptions { HotTierMaxBytes = 1 }, directory: killed);
        engine._mostUnflushedSpans = 1_000;
        engine._longestWaitForRoom = HangGuard;
        Assert.Equal(2_500, engine.HotSpansForTest.Count);
        Assert.Equal(1, engine.WriteSpans(Spans(2_501, 1)));
        engine.FlushHotTier();
        Assert.Equal(Ids(1, 2_501), All(engine));
    }

    // ── The end, and the start after it ──────────────────────────────

    /// <summary>
    /// A stop has nobody it could tell to come back later: what the ring has accepted goes into the log whether there is room in memory or not, and
    /// the next start has it.
    /// </summary>
    /// <param name="isSlow">Nothing fails, and the flush that is under way takes longer than the last drain would have waited for it.</param>
    /// <param name="isHealed">A segment can be written again when the server is stopped.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true,  false)]
    public async Task A_stop_while_there_is_no_room_loses_no_span_that_was_accepted(bool isSlow, bool isHealed)
    {
        var engine = StartSmall(byBytes: false);
        using var gate = new ManualResetEventSlim();
        if (isSlow) engine._beforeSegmentWrite = () => gate.Wait(HangGuard);
        else        Fail(engine);
        using var ring = new SpanRingBuffer(capacity: 4_096, maxBytes: 8 * 1024 * 1024, new SpanStringPools());
        await using var drainer = new SpanDrainer(ring, engine, NullLogger<SpanDrainer>.Instance);

        // Until the drainer has found twice in a row that it can hand nothing on: what it offered then is in the ring.
        int sent = 0;
        for (long until = Environment.TickCount64 + (long)HangGuard.TotalMilliseconds; !ring.IsHeldUp;)
        {
            var h = TraceStorageEngine.HeaderOf(Spans(sent + 1, 1)[0]);
            if (ring.TryEnqueueRaw(in h, "GET /kept"u8, -1, "gateway"u8, [], [])) sent++;
            else                                                             Thread.Sleep(1);
            ring.EndBatch();
            Assert.True(Environment.TickCount64 < until, $"nobody is ever refused: {sent} were sent, {engine.UnflushedSpansForTest.Count} are in memory");
        }
        Assert.InRange(engine.UnflushedSpansForTest.Count, 1_000, sent - 1);

        if (isHealed) Heal(engine);
        var stop = drainer.DisposeAsync().AsTask();
        if (isSlow) await Task.Delay(300);
        gate.Set();
        await stop.WaitAsync(HangGuard);
        engine = Restart(engine);
        Assert.Equal(Ids(1, sent), All(engine));
    }

    /// <summary>docs/CONFIGURATION.md tells who puts an earlier release back to look for these words: spans that release would not read are left.</summary>
    [Fact]
    public void A_stop_whose_last_flush_fails_says_how_many_spans_are_left_in_the_log()
    {
        var engine = Start();
        engine.WriteSpans(Spans(1, 100));
        engine.FlushHotTier();
        engine.WriteSpans(Spans(101, 10));
        engine.Dispose();
        Assert.Empty(_lines.Of(LogLevel.Error));                 // nothing is left, and nothing said
        Assert.Empty(LogFiles());

        engine = Start();
        engine.WriteSpans(Spans(111, 7));
        Fail(engine);
        engine.FlushHotTier();
        engine.WriteSpans(Spans(118, 3));
        _lines.Clear();
        engine.Dispose();
        Assert.Contains(_lines.Of(LogLevel.Error), static line => line.Contains("final span flush", StringComparison.OrdinalIgnoreCase) && line.Contains("10 spans", StringComparison.Ordinal));
        Assert.Equal(2, LogFiles().Length);
        engine = Start();
        Assert.Equal(Ids(111, 10), engine.HotSpansForTest.Select(static s => s.SpanId.RawValue));
        Assert.Equal(Ids(1, 120), All(engine));
    }

    /// <summary>docs/CONFIGURATION.md: the server does not start when the log cannot be read, and says so in these words, whichever of its files it is.</summary>
    [Theory]
    [InlineData("spans-000001.wal")]
    [InlineData("spans.wal")]
    [InlineData("spans.mark")]
    public void A_log_that_cannot_be_opened_is_said_in_the_words_of_the_document(string name)
    {
        var engine = Start();
        engine.WriteSpans(Spans(1, 5));
        Fail(engine);
        engine.Dispose();
        File.WriteAllBytes(Path.Combine(_dir, "spans.wal"), []);
        _lines.Clear();
        FileRefusal.ForTest.Value = (path, access) => Path.GetFileName(path) == name && access == FileRefusal.Access.Open ? new UnauthorizedAccessException("test") : null;
        Assert.ThrowsAny<IOException>(() => new TraceStorageEngine(_dir, new Lines(_lines)));
        Assert.Contains("Span WAL replay failed — the trace engine does not start", Assert.Single(_lines.Of(LogLevel.Critical)));

        // It has kept nothing open and deleted nothing.
        FileRefusal.ForTest.Value = null;
        Assert.Equal(Ids(1, 5), All(Start()));
    }

    /// <summary>A server that is turned away, for there is one over the directory, does nothing to it: not to the file that one is writing either, which has no name yet.</summary>
    [Fact]
    public void A_second_server_that_is_turned_away_does_nothing_to_the_flush_of_the_first()
    {
        var first = Start();
        first.WriteSpans(Spans(1, 10));
        int seconds = 0;
        first.StoreForTest.NameFile = (file, path) =>
        {
            Assert.ThrowsAny<IOException>(() => new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance));
            seconds++;
            return file.MoveTo(path);
        };
        first.FlushHotTier();
        Assert.Equal(1, seconds);
        Assert.Single(first.ColdSegmentsForTest);
        Assert.Empty(_lines.Above(LogLevel.Warning));
        Assert.Equal(Ids(1, 10), All(Restart(first)));
    }

    // ── A want of memory ─────────────────────────────────────────────

    /// <summary>
    /// A start that cannot take a span back into memory is none: with a part of them the next flush would let go of the file that has the others. What
    /// the span's place in memory throws may look like damage of that file, and used to be taken for it.
    /// </summary>
    [Fact]
    public void A_start_that_cannot_take_back_every_span_is_none_and_loses_nothing()
    {
        var engine = Start();
        engine.WriteSpans(Spans(1, 100));
        Fail(engine);
        engine.Dispose();
        _lines.Clear();
        SpanStartIndex.ShapeForTest.Value = (0, -5, int.MaxValue);     // as in the test below
        Assert.IsType<OverflowException>(Assert.ThrowsAny<IOException>(() => new TraceStorageEngine(_dir, new Lines(_lines))).InnerException);
        SpanStartIndex.ShapeForTest.Value = null;
        Assert.Contains("Span WAL replay failed — the trace engine does not start", Assert.Single(_lines.Of(LogLevel.Critical)));
        Assert.Equal(Ids(1, 100), All(Start()));
    }

    /// <summary>
    /// A span that ran out of memory on its way into the tier is offered again. It used to be in the list of the tier by then, and not in its indexes: there twice after
    /// the second time, for good.
    /// </summary>
    [Fact]
    public void A_span_whose_insert_ran_out_of_memory_is_there_once_after_the_next_try()
    {
        // An index of this shape throws where it would keep a start apart from the others: at its second span.
        SpanStartIndex.ShapeForTest.Value = (0, -5, int.MaxValue);
        var engine = Start();
        SpanStartIndex.ShapeForTest.Value = null;
        var spans = Spans(1, 100);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(i == 0 ? 1 : 0, Offer(engine, spans[Math.Min(i, 1)..], out var fault));
            Assert.NotNull(fault);
            Assert.Equal(1UL, Assert.Single(engine.HotSpansForTest).SpanId.RawValue);
            Assert.Equal(SpanRows.BytesOfRow + spans[0].AttributesBytes.Length + SpanRows.BytesOfResource, engine.HotBytesForTest);
        }
        engine.FlushHotTier();                                   // the next tier is well
        Assert.Equal(99, engine.WriteSpans(spans.AsSpan(1)));
        Assert.Equal(Ids(1, 100), All(engine));
        Assert.Equal(Ids(1, 100), All(Restart(engine)));
    }

    /// <summary>The ingest tries it again too, once the pause is over: with spans coming in there need be no due check.</summary>
    [Fact]
    public void A_span_that_comes_in_after_the_pause_begins_it()
    {
        var clock  = new ManualTimeProvider();
        var engine = Start(new TracesOptions { HotTierMaxBytes = 1 }, clock);
        Fail(engine);
        engine.WriteSpans(Spans(1, 1));
        engine.WaitForFlushForTest();
        Heal(engine);
        engine.WriteSpans(Spans(2, 1));
        engine.WaitForFlushForTest();
        Assert.Equal(0, engine.ColdSegmentCountForTest);
        clock.Advance(TimeSpan.FromSeconds(1));
        engine.WriteSpans(Spans(3, 1));
        engine.WaitForFlushForTest();
        Assert.Equal(Ids(1, 1), engine.ColdSegmentsForTest.SelectMany(SpanSegmentTests.SpansOf).Select(static s => s.SpanId.RawValue));
        engine.WriteSpans(Spans(4, 1));                          // and the live one next, which has long had its size
        engine.WaitForFlushForTest();
        Assert.Equal(2, engine.ColdSegmentCountForTest);
        Assert.Empty(engine.UnflushedSpansForTest);
        Assert.Equal(Ids(1, 4), All(engine));
    }

    [Fact]
    public void A_hold_that_brings_them_to_the_most_there_may_be_is_the_last()
    {
        var engine = StartSmall(byBytes: false, new ManualTimeProvider());
        engine._mostUnflushedSpans = 1_024;                      // what eight holds of 128 come to
        Fail(engine);
        Assert.Equal(1_024, Offer(engine, Spans(1, 3_000), out var fault));
        Assert.IsType<IOException>(fault);
    }

    /// <summary>
    /// The bound a server has: three times what begins a flush there, in bytes and in spans. A small budget has a smaller count, and so a smaller bound: what comes in
    /// while a flush is slow is one file afterwards, and that is to be no larger than such a machine writes. A budget below the least a server gives itself is a bound of three times that.
    /// </summary>
    [Theory]
    [InlineData(1L,          3L * 8 * 1024 * 1024, 60_000)]
    [InlineData(10_000_000L, 30_000_000L,          75_000)]
    [InlineData(20_000_000L, 60_000_000L,          150_000)]
    [InlineData(27_000_000L, 81_000_000L,          150_000)]
    public void There_may_be_three_tiers(long budget, long bytes, int spans)
    {
        var engine = Start(new TracesOptions { HotTierMaxBytes = budget });
        Assert.Equal((bytes, spans, TimeSpan.FromSeconds(1)), (engine._mostUnflushedBytes, engine._mostUnflushedSpans, engine._longestWaitForRoom));
    }

    /// <summary>And no more than that come in on a small machine while a flush does not end.</summary>
    [Fact]
    public void A_small_machine_holds_three_of_its_own_tiers_and_no_more()
    {
        var engine = Start(new TracesOptions { HotTierMaxBytes = 8L << 20 });
        engine._longestWaitForRoom = TimeSpan.Zero;
        Fail(engine);
        int most = 3 * TraceStorageEngine.FlushAtSpansFor(8L << 20), taken = Offer(engine, Spans(1, 100_000), out var fault);
        Assert.IsType<IOException>(fault);
        Assert.InRange(taken, most, most + SpanLog.MostSpans);
    }

    /// <summary>Who runs out of memory on the way in is not counted as inside the engine: a stop does not wait for them.</summary>
    [Fact]
    public void Nobody_is_left_inside_the_engine_by_a_batch_that_fails()
    {
        var engine = StartSmall(byBytes: false);
        Fail(engine);
        for (int i = 0; i < 3; i++) Offer(engine, Spans(1 + i * 1_100, 1_100), out _);
        Assert.Equal(0, engine.ActiveReadersForTest);
    }

    /// <summary>A flush needs memory for each span it writes: a small machine takes fewer of them into one, a large one as many as before.</summary>
    [Theory]
    [InlineData(1L,          20_000)]
    [InlineData(8_388_608L,  20_971)]
    [InlineData(20_132_659L, 50_000)]
    [InlineData(27_000_000L, 50_000)]
    public void The_count_a_flush_waits_for_follows_a_small_budget(long budget, int expected) =>
        Assert.Equal(expected, TraceStorageEngine.FlushAtSpansFor(budget));

    /// <summary>And it is that count the engine flushes at, though the bytes are far under the budget.</summary>
    [Fact]
    public void A_small_budget_flushes_at_its_count()
    {
        var engine = Start(new TracesOptions { HotTierMaxBytes = 8L << 20 });
        engine.WriteSpans(Spans(1, 20_000));
        engine.WaitForFlushForTest();
        Assert.Equal(0, engine.ColdSegmentCountForTest);
        engine.WriteSpans(Spans(20_001, 1_500));
        engine.WaitForFlushForTest();
        Assert.Equal(1, engine.ColdSegmentCountForTest);
    }
}
