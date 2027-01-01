using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// WHAT THE TRACE ENGINE DOES WITH ITS LOG: spans are in it before a read can see them and until a segment has
/// them, so a trickle of spans need not cost a segment file per tick, and a stop of any kind costs no span.
/// The log by itself is tested in <see cref="SpanLogTests"/>.
/// </summary>
public sealed class SpanWalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-swal-" + Guid.NewGuid().ToString("N"));

    public SpanWalTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>A server took these spans in and was killed before any flush.</summary>
    private void KilledAfter(params SpanIngestItem[] spans)
    {
        using var log = SpanLog.Open(_dir, NullLogger.Instance);
        var batch = new ItemSpanBatch(spans);
        try     { log.Append(ref batch, 0, spans.Length); }
        finally { batch.Dispose(); }
    }

    private static SpanIngestItem Item(int i, long startNano, string? name = null, byte[]? attrs = null) => new()
    {
        TraceId           = new TraceId((ulong)(i + 1) * 0x9E3779B97F4A7C15UL, (ulong)(i + 7)),
        SpanId            = new SpanId((ulong)(i + 100)),
        ParentSpanId      = i == 0 ? default : new SpanId((ulong)(i + 99)),
        StartTimeUnixNano = startNano,
        DurationNanos     = 1_000_000L + i,
        Name              = name ?? $"GET /api/thing/{i}",
        ServiceName       = i % 2 == 0 ? "OrderDesk.API" : "BoothAgent.API",
        Kind              = i % 3 == 0 ? SpanKind.Server : SpanKind.Client,
        Status            = i % 5 == 0 ? SpanStatusCode.Error : SpanStatusCode.Unset,
        HttpStatusCode    = (short)(i % 3 == 0 ? 200 : 0),
        AttributesBytes   = attrs ?? [],
    };

    // ── A trickle, and a batch ───────────────────────────────────────────────

    private static int TrcCount(string dir) => Directory.GetFiles(dir, "*.trc").Length;

    [Fact]
    public void A_trickle_of_spans_writes_no_segment()
    {
        // The old behaviour: SpanDrainer flushed unconditionally every 30 s, so five spans
        // bought a full .trc plus a .stats sidecar — ~5 800 files/day on a quiet instance.
        using var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);

        for (int tick = 0; tick < 20; tick++)
        {
            for (int i = 0; i < 5; i++)
                engine.WriteSpan(Item(i, 1_784_800_000_000_000_000L + tick * 1_000_000L + i));
            engine.FlushIfDue();
        }

        Assert.Equal(0, TrcCount(_dir));                    // 100 spans, still not worth a file
        Assert.Equal(100, SpanLogFiles.Read(_dir).Count);   // …but all of them are durable
    }

    [Fact]
    public void A_real_batch_still_writes_a_segment_and_clears_the_log()
    {
        var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance,   // a due check writes 500 spans at once
                                            options: new Ameto.Core.TracesOptions { HotTierFlushAge = TimeSpan.Zero });

        for (int i = 0; i < 600; i++)                       // over MinSegmentSpans (500)
            engine.WriteSpan(Item(i, 1_784_800_000_000_000_000L + i * 1_000L));
        engine.FlushIfDue();
        engine.WaitForFlushForTest();                       // the segment build runs off the lock now

        Assert.Equal(1, TrcCount(_dir));
        Assert.Empty(SpanLogFiles.Read(_dir));              // gave its spans to the segment and stood down

        engine.Dispose();                                   // hot tier already empty: no second segment
        Assert.Equal(1, TrcCount(_dir));
        Assert.Empty(Directory.GetFiles(_dir, "*.wal"));
    }

    [Fact]
    public async Task Spans_held_back_from_a_segment_are_still_searchable()
    {
        // The WAL is a durability copy, never a query source: everything in it is also in
        // the hot tier, and every read path merges hot with cold. Holding a trickle back
        // from disk must therefore be invisible to a lookup by id and to the trace list.
        using var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);

        long baseNano = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
        for (int i = 0; i < 40; i++) engine.WriteSpan(Item(i, baseNano + i * 1_000_000L));
        engine.FlushIfDue();
        Assert.Equal(0, TrcCount(_dir));                    // still nothing on disk

        var byId = engine.GetTraceAsync(Item(11, 0).TraceId).ToBlockingEnumerable().ToList();
        Assert.Single(byId);
        Assert.Equal(baseNano + 11 * 1_000_000L, byId[0].StartTimeUnixNano);

        var list = await engine.GetTraceListAsync(
            DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1),
            serviceName: null, spanName: null, status: null,
            minDurationNanos: null, maxDurationNanos: null, limit: 100);
        Assert.Equal(40, list.Rows.Count);                  // one trace per span in the corpus
    }

    [Fact]
    public void A_log_begun_beside_files_that_are_there_neither_hides_nor_touches_them()
    {
        // A directory of files and no log: one put back from a copy, or one whose log was deleted.
        long before = DateTimeOffset.UtcNow.AddMinutes(-30).ToUnixTimeMilliseconds() * 1_000_000L;
        WriteFile([.. Enumerable.Range(0, 6).Select(i => new SpanRecord
        {
            TraceId           = new TraceId(0xAAAA_0000_0000_0001UL, (ulong)(i + 1)),
            SpanId            = new SpanId((ulong)(500 + i)),
            StartTimeUnixNano = before + i * 1_000_000L,
            DurationNanos     = 2_000_000L,
            Name              = "there before",
            ServiceName       = "OrderDesk.API",
            Kind              = SpanKind.Server,
            Status            = SpanStatusCode.Unset,
        })]);
        string file = Assert.Single(Directory.GetFiles(_dir, "*.trc"));
        byte[] was  = File.ReadAllBytes(file);

        using var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);
        engine.LoadColdSegments();
        Assert.Equal("there before", Assert.Single(engine.GetTraceAsync(new TraceId(0xAAAA_0000_0000_0001UL, 3)).ToBlockingEnumerable()).Name);

        // New spans go to the log and are there beside those of the file.
        engine.WriteSpan(Item(1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L));
        Assert.Single(engine.GetTraceAsync(Item(1, 0).TraceId).ToBlockingEnumerable());
        Assert.Equal(file, Assert.Single(Directory.GetFiles(_dir, "*.trc")));
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var now = new byte[stream.Length];
        stream.ReadExactly(now);
        Assert.Equal(was, now);
    }

    // ── De-duplication on read ────────────────────────────────────────────────

    /// <summary>The spans as the one file of the directory: what a flush of the run before left there.</summary>
    private void WriteFile(params SpanRecord[] spans)
    {
        using var store = new SpanSegmentStore(_dir, pools: null, new UnreadableRegionLog(), NullLogger.Instance);
        store.Load();
        store.Add(store.Write(spans.InMemory()));
    }

    /// <summary>
    /// The crash window this design admits: the segment reached disk, the generation bump
    /// did not, so replay puts spans back into the hot tier that the segment also holds.
    /// A waterfall must not show them twice.
    /// </summary>
    [Fact]
    public void A_span_in_both_the_hot_tier_and_a_segment_is_returned_once()
    {
        long baseNano = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
        var traceId   = new TraceId(0xBBBB_0000_0000_0002UL, 42);

        // The segment written just before the crash.
        WriteFile(new SpanRecord
        {
            TraceId = traceId, SpanId = new SpanId(900), StartTimeUnixNano = baseNano,
            DurationNanos = 1_000_000L, Name = "dup", ServiceName = "OrderDesk.API",
            Kind = SpanKind.Server, Status = SpanStatusCode.Unset,
        });

        using var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);
        engine.LoadColdSegments();

        // The same span replayed into the hot tier, plus one that only exists there.
        engine.WriteSpan(new SpanIngestItem
        {
            TraceId = traceId, SpanId = new SpanId(900), StartTimeUnixNano = baseNano,
            DurationNanos = 1_000_000L, Name = "dup", ServiceName = "OrderDesk.API",
            Kind = SpanKind.Server, Status = SpanStatusCode.Unset,
        });
        engine.WriteSpan(new SpanIngestItem
        {
            TraceId = traceId, SpanId = new SpanId(901), StartTimeUnixNano = baseNano + 1_000L,
            DurationNanos = 1_000_000L, Name = "only-hot", ServiceName = "OrderDesk.API",
            Kind = SpanKind.Client, Status = SpanStatusCode.Unset,
        });

        var spans = engine.GetTraceAsync(traceId).ToBlockingEnumerable().ToList();

        Assert.Equal(2, spans.Count);
        Assert.Single(spans, s => s.SpanId.RawValue == 900);
        Assert.Single(spans, s => s.SpanId.RawValue == 901);

        // The search path returns individual spans too, and folds the same repeat.
        var found = engine.SearchSpansAsync(
            from: DateTimeOffset.UtcNow.AddHours(-1), to: DateTimeOffset.UtcNow.AddHours(1))
            .ToBlockingEnumerable().ToList();
        Assert.Equal(2, found.Count);
    }

    [Fact]
    public void Spans_without_an_id_are_never_folded_together()
    {
        // A producer omitting the span id would otherwise collapse every such span into one.
        // Dropping distinct spans is data loss, not de-duplication.
        long baseNano = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
        var traceId   = new TraceId(0xCCCC_0000_0000_0003UL, 7);

        using var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);
        for (int i = 0; i < 3; i++)
            engine.WriteSpan(new SpanIngestItem
            {
                TraceId = traceId, SpanId = default, StartTimeUnixNano = baseNano + i * 1_000L,
                DurationNanos = 1_000_000L, Name = $"no-id-{i}", ServiceName = "OrderDesk.API",
                Kind = SpanKind.Internal, Status = SpanStatusCode.Unset,
            });

        var spans = engine.GetTraceAsync(traceId).ToBlockingEnumerable().ToList();
        Assert.Equal(3, spans.Count);
    }

    [Fact]
    public void Unflushed_spans_come_back_after_a_crash()
    {
        long baseNano = 1_784_800_000_000_000_000L;

        KilledAfter([.. Enumerable.Range(0, 12).Select(i => Item(i, baseNano + i * 1_000L))]);

        using var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);

        // Recovered into the hot tier and queryable, with no segment on disk.
        var spans = engine.GetTraceAsync(Item(3, 0).TraceId).ToBlockingEnumerable().ToList();
        Assert.Single(spans);
        Assert.Equal(baseNano + 3 * 1_000L, spans[0].StartTimeUnixNano);
        Assert.Equal(0, TrcCount(_dir));
    }

    /// <summary>
    /// Round-6 review R6-M3's span twin. A WAL whose replay fails at the start is not given up for an empty hot tier: the
    /// engine went on, and its next flush — its shutdown's, here — let go of every span the replay had not read. The
    /// start fails now, the log kept, and the next start replays it.
    /// </summary>
    [Fact]
    public void A_span_wal_whose_replay_fails_fails_the_start_and_the_next_start_replays_it()
    {
        long baseNano = 1_784_800_000_000_000_000L;
        KilledAfter([.. Enumerable.Range(0, 12).Select(i => Item(i, baseNano + i * 1_000L))]);

        TraceStorageEngine? went = null;
        Exception? failed;
        TraceStorageEngine.ReplayFailsForTest.Value = static () => new IOException("test: the replay could not read the log");
        try { failed = Record.Exception(() => went = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance)); }
        finally { TraceStorageEngine.ReplayFailsForTest.Value = null; }
        if (went is not null)
        {
            // The road it took: on with an empty hot tier, a new span, and the flush that commits the log.
            went.WriteSpan(Item(100, baseNano + 100_000L));
            went.FlushHotTier();
            went.Dispose();
        }

        using var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);
        int found = 0;
        for (int i = 0; i < 12; i++) found += engine.GetTraceAsync(Item(i, 0).TraceId).ToBlockingEnumerable().Count();
        Assert.True(found == 12, $"{found} of the crash's 12 spans replayed by the next start");
        Assert.IsType<IOException>(failed);
    }

    // ── A flush ──────────────────────────────────────────────────────────────

    private const long BaseNano = 1_784_800_000_000_000_000L;

    [Fact]
    public void What_a_flush_wrote_is_in_no_log_and_what_came_in_meanwhile_is()
    {
        using var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);
        for (int i = 0; i < 600; i++) engine.WriteSpan(Item(i, BaseNano + i * 1_000L));

        // While its segment is written all of its spans are in the log, and so are those that come in.
        int before = -1;
        engine._beforeSegmentWrite = () =>
        {
            engine.WriteSpan(Item(700, BaseNano));
            before = SpanLogFiles.Read(_dir).Count;
        };
        engine.FlushHotTier();
        Assert.Equal(601, before);
        Assert.Equal(1, TrcCount(_dir));
        Assert.Equal(800UL, Assert.Single(SpanLogFiles.Read(_dir)).SpanId.RawValue);
        Assert.Equal(800UL, Assert.Single(engine.HotSpansForTest).SpanId.RawValue);

        // A segment that could not be written costs nothing: the log has all of it, and each of the two flushes after it lets go of its own.
        engine._beforeSegmentWrite = () => throw new IOException("test: the disk is full");
        engine.FlushHotTier();
        engine.WriteSpan(Item(701, BaseNano));
        Assert.Equal([800UL, 801UL], SpanLogFiles.Read(_dir).Select(static s => s.SpanId.RawValue));
        Assert.Equal([800UL, 801UL], engine.UnflushedSpansForTest.Select(static s => s.SpanId.RawValue));
        Assert.Equal(801UL, Assert.Single(engine.HotSpansForTest).SpanId.RawValue);
        Assert.Equal(2, Directory.GetFiles(_dir, "*.wal").Length);
        int left = -1;
        engine._beforeSegmentWrite = () => left = Directory.GetFiles(_dir, "*.wal").Length;
        engine.FlushHotTier();
        Assert.Equal(1, left);                                          // when the second of them began
        Assert.Empty(Directory.GetFiles(_dir, "*.wal"));
        Assert.Equal(3, TrcCount(_dir));
    }

    /// <summary>
    /// A FLUSH THAT BEGINS WHILE A BATCH IS TAKEN IN. What is in the tier by then goes with it, and the file of the log with
    /// that; the rest of the batch, whose frame is in that file, is written again into the next. Begun by another thread:
    /// a stop's. The ingest itself begins one between two frames only.
    /// </summary>
    [Fact]
    public void Spans_logged_before_a_flush_took_the_tier_and_not_in_it_yet_are_in_the_next_file_of_the_log()
    {
        using var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);
        var spans = Enumerable.Range(0, 1_200).Select(static i => Item(i, BaseNano + i * 1_000L)).ToArray();

        // Between the frame and its first span in the tier.
        int frames = 0;
        engine.LogForTest.AppendedForTest = () => { if (++frames == 2) engine.FlushHotTier(); };
        // And in the middle of a frame.
        engine._betweenWriteHoldsForTest = taken => { if (taken == 1_024 + 128) engine.FlushHotTier(); };
        Assert.Equal(1_200, engine.WriteSpans(spans));
        engine.LogForTest.AppendedForTest = null;
        engine._betweenWriteHoldsForTest  = null;

        Assert.Equal(5, frames);                                        // three, and two of them twice
        ulong[] tail = [.. spans.Skip(1_024 + 128).Select(static s => s.SpanId.RawValue)];
        Assert.Equal(tail, engine.HotSpansForTest.Select(static s => s.SpanId.RawValue));
        Assert.Equal(tail, SpanLogFiles.Read(_dir).Select(static s => s.SpanId.RawValue));
        Assert.Equal([512, 640], engine.ColdSegmentsForTest.Select(static s => (int)s.Facts.Spans).Order());
        Assert.Equal(1_200, engine.SearchSpansAsync(limit: 5_000).ToBlockingEnumerable().Count());
    }

    // ── The batched write path (TS#4) ─────────────────────────────────────────
    //
    // The drainer hands the engine up to 512 spans at a time, and the engine takes them in holds
    // of TraceStorageEngine.MaxSpansPerWriteHold: one engine write lock per hold and one write of
    // the log per frame, not per span. Two properties are what make that safe, and each is pinned here.

    /// <summary>
    /// A READER CAN GET IN BETWEEN TWO HOLDS. One hold for a whole drained batch would make every
    /// point lookup that lands behind the drainer wait for all of it; the cap exists so that it
    /// waits for a hold's worth at most. Judged at the seam that runs after each hold is released:
    /// the first one must come with a hold's worth of spans taken, not the whole batch, and a
    /// query run from inside it — on another thread, so it needs the read lock for real — must
    /// see exactly those spans and no more.
    /// </summary>
    [Fact]
    public void A_drained_batch_is_taken_in_holds_a_reader_can_get_between()
    {
        const int Batch = 300;
        int perHold = TraceStorageEngine.MaxSpansPerWriteHold;
        Assert.True(Batch > 2 * perHold, "the batch has to span at least three holds");

        using var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);

        var items = new SpanIngestItem[Batch];
        for (int i = 0; i < Batch; i++) items[i] = Item(i, BaseNano + i * 1_000L);

        var takenAfterHold = new List<int>();
        int seenMidBatch   = -1;
        engine._afterWriteHoldForTest = taken =>
        {
            takenAfterHold.Add(taken);
            if (takenAfterHold.Count != 1) return;
            // The writer is between holds right now. A reader on another thread must get the read
            // lock and find the first hold's spans — the batch is visibly half-taken.
            var read = Task.Run(() => engine.SearchSpansAsync(limit: 10_000).ToBlockingEnumerable().Count());
            Assert.True(read.Wait(TimeSpan.FromSeconds(30)), "a reader could not get in between two holds");
            seenMidBatch = read.Result;
        };

        Assert.Equal(Batch, engine.WriteSpans(items));

        Assert.Equal(perHold, takenAfterHold[0]);                       // a hold, not the batch
        Assert.Equal(perHold, seenMidBatch);                            // and the reader saw exactly it
        Assert.Equal((Batch + perHold - 1) / perHold, takenAfterHold.Count);
        Assert.Equal(Batch, takenAfterHold[^1]);
        Assert.Equal(Batch, engine.SearchSpansAsync(limit: 10_000).ToBlockingEnumerable().Count());
    }

    /// <summary>
    /// THE LOG AND THE TIER HOLD THE SAME SPANS EVEN WHEN THE LOG FAILS PART-WAY THROUGH A BATCH.
    /// A frame is written whole before any of its spans joins the tier; if the disk takes the first
    /// and a part of the second, the spans of the first are durable and must be queryable, and the rest
    /// must be in neither. Adding the whole batch to the tier would make spans queryable
    /// that no restart can bring back; adding none would hide those the next restart replays.
    /// </summary>
    [Fact]
    public void A_log_failure_part_way_through_a_batch_leaves_the_log_and_the_tier_holding_the_same_spans()
    {
        using var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);
        var items = Enumerable.Range(0, 1_200).Select(static i => Item(i, BaseNano + i * 1_000L)).ToArray();

        int frames = 0;
        engine.LogForTest.WriteFrame = (file, bytes, at) =>
        {
            if (++frames < 2) { RandomAccess.Write(file, bytes, at); return; }
            RandomAccess.Write(file, bytes[..(bytes.Length / 2)], at);
            throw new IOException("injected: the log refused its second frame");
        };
        Assert.Throws<IOException>(() => engine.WriteSpans(items));
        engine.LogForTest.WriteFrame = RandomAccess.Write;

        ulong[] InTier() => [.. engine.SearchSpansAsync(limit: 5_000).ToBlockingEnumerable().Select(static s => s.SpanId.RawValue).Order()];
        ulong[] InLog()  => [.. SpanLogFiles.Read(_dir).Select(static s => s.SpanId.RawValue).Order()];
        ulong[] first    = [.. items.Take(SpanLog.MostSpans).Select(static s => s.SpanId.RawValue)];
        Assert.Equal(first, InLog());                                   // the frame it took
        Assert.Equal(first, InTier());                                  // and exactly those are queryable

        // And the path is not wedged by the failure: the rest goes in whole.
        Assert.Equal(1_200 - first.Length, engine.WriteSpans(items.AsSpan(first.Length)));
        Assert.Equal(items.Select(static s => s.SpanId.RawValue), InLog());
        Assert.Equal(1_200, InTier().Length);
    }

    /// <summary>
    /// A READER QUEUED BEHIND A HOLD GETS IN BEFORE THE NEXT ONE. Holds back to back leave no gap:
    /// <c>ReaderWriterLockSlim</c> wakes a queued reader when the writer exits, and the drainer is
    /// back inside the lock long before the woken thread runs. <c>TraceAggregateLockProbe</c>
    /// measured it at ONE point lookup completed in 29 ms of batched ingest.
    ///
    /// <para>DECIDED AT SEAMS, NOT BY THE SCHEDULER — built like the writer twin below (#90). The
    /// first version queued the reader from inside the first hold and let the lock's release wake
    /// it, and whether the drainer then re-entered first was up to the scheduler and the JIT: the
    /// gap before a cold engine's second hold compiles the code between holds, time enough for any
    /// woken reader. It passed with NO hand-off at all — green 10/10 unpinned and 9/10 on two pinned
    /// cores — so a revert of the reader half would have gone unnoticed. Now, in the gap after the
    /// first hold, a HOLDER takes the free lock as a writer and the reader queues behind it; the
    /// holder lets go only once the drainer has decided — it waits in the hand-off (the hand-off
    /// seam), or it went for its next hold with the reader still queued (a waiting writer, which
    /// the lock then lets in AHEAD of the reader). The hand-off budget is a hang guard. Without the
    /// reader half of the hand-off the drainer queues behind the holder, every run.</para>
    /// </summary>
    [Fact]
    public void A_reader_queued_behind_a_hold_gets_in_before_the_next_one()
    {
        var hang    = TimeSpan.FromSeconds(30);
        int perHold = TraceStorageEngine.MaxSpansPerWriteHold;
        using var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);
        engine._readerHandoffTicks = System.Diagnostics.Stopwatch.Frequency * 30;   // a hang guard, not a timer
        var rw = engine.LockForTest;

        var items = new SpanIngestItem[3 * perHold];
        for (int i = 0; i < items.Length; i++) items[i] = Item(i, BaseNano + i * 1_000L);

        using var holderIn    = new ManualResetEventSlim();
        using var readerWasIn = new ManualResetEventSlim();
        Thread? holder = null, reader = null;
        int  handoffWaits    = 0;
        bool queued          = false;
        bool reenteredPastIt = false;
        bool inBySecondHold  = false;

        engine._handoffWaitingForTest = () => Interlocked.Increment(ref handoffWaits);
        engine._betweenWriteHoldsForTest = taken =>
        {
            if (taken != perHold) return;                                  // the gap after the first hold only

            holder = new Thread(() =>
            {
                rw.EnterWriteLock();                                       // the lock is free: the gap
                holderIn.Set();
                SpinWait.SpinUntil(() => Volatile.Read(ref handoffWaits) > 0 || rw.WaitingWriteCount >= 1, hang);
                reenteredPastIt = rw.WaitingWriteCount >= 1;               // the drainer queued for its next hold
                rw.ExitWriteLock();
            }) { IsBackground = true };
            holder.Start();
            Assert.True(holderIn.Wait(hang), "setup: the holder never took the lock");

            reader = new Thread(() =>
            {
                rw.EnterReadLock();
                readerWasIn.Set();
                rw.ExitReadLock();
            }) { IsBackground = true };
            reader.Start();
            // In the lock's own wait, behind the holder — not merely started.
            queued = SpinWait.SpinUntil(() => rw.WaitingReadCount > 0, hang);
        };
        engine._insideWriteHoldForTest = taken =>
        {
            if (taken == 2 * perHold) inBySecondHold = readerWasIn.IsSet;
        };

        Assert.Equal(items.Length, engine.WriteSpans(items));
        Assert.True(holder!.Join(hang));
        Assert.True(reader!.Join(hang));

        Assert.True(queued, "setup: the reader never queued on the engine lock");
        Assert.False(reenteredPastIt, "the drainer went for its next hold with a reader still queued behind the last one");
        Assert.Equal(1, Volatile.Read(ref handoffWaits));
        Assert.True(inBySecondHold, "the next hold began with a reader still queued behind the last one");
    }

    /// <summary>
    /// A WRITER QUEUED BEHIND A HOLD GETS IN BEFORE THE NEXT ONE — the same barging, on the other
    /// side of the lock. The engine's other writers are the flush that publishes a segment and the
    /// compaction and retention passes that swap the cold set; the hand-off used to look only at
    /// <c>WaitingReadCount</c>, so one of them queued behind a busy drainer was woken at every exit
    /// and beaten back in at every re-entry, for as long as ingest stayed busy — a flush publish,
    /// and with it the WAL commit and the hot tier's release, deferred by load.
    ///
    /// <para>DECIDED AT SEAMS, NOT BY THE SCHEDULER (#90). The first version queued the writer from
    /// inside the first hold and let the lock's release wake it; whether the drainer then re-entered
    /// first was up to which thread ran first, so without the fix it was red 5/5 unpinned but 1/10
    /// on two pinned cores — a revert that CI's two-core runner would almost always miss — and only
    /// after a JIT warm-up. Now, in the gap between the holds (a seam on the drainer's thread, the
    /// hand-off not yet decided), a HOLDER takes the free lock and the writer queues behind it; the
    /// holder lets go only once the drainer has decided — it waits in the hand-off (the hand-off
    /// seam), or it went for its next hold with the writer still queued (a second waiting writer).
    /// The hand-off budget is a hang guard. Reverted (the hand-off looks at readers only): the
    /// drainer queues for its next hold behind the holder, beside the writer, every run.</para>
    /// </summary>
    [Fact]
    public void A_writer_queued_behind_a_hold_gets_in_before_the_next_one()
    {
        var hang    = TimeSpan.FromSeconds(30);
        int perHold = TraceStorageEngine.MaxSpansPerWriteHold;
        using var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);
        engine._readerHandoffTicks = System.Diagnostics.Stopwatch.Frequency * 30;   // a hang guard, not a timer
        var rw = engine.LockForTest;

        var items = new SpanIngestItem[3 * perHold];
        for (int i = 0; i < items.Length; i++) items[i] = Item(i, BaseNano + i * 1_000L);

        using var holderIn    = new ManualResetEventSlim();
        using var writerWasIn = new ManualResetEventSlim();
        Thread? holder = null, writer = null;
        int  handoffWaits    = 0;
        bool queued          = false;
        bool reenteredPastIt = false;
        bool inBySecondHold  = false;

        engine._handoffWaitingForTest = () => Interlocked.Increment(ref handoffWaits);
        engine._betweenWriteHoldsForTest = taken =>
        {
            if (taken != perHold) return;                                  // the gap after the first hold only

            holder = new Thread(() =>
            {
                rw.EnterWriteLock();                                       // the lock is free: the gap
                holderIn.Set();
                SpinWait.SpinUntil(() => Volatile.Read(ref handoffWaits) > 0 || rw.WaitingWriteCount >= 2, hang);
                reenteredPastIt = rw.WaitingWriteCount >= 2;               // the drainer queued beside the writer
                rw.ExitWriteLock();
            }) { IsBackground = true };
            holder.Start();
            Assert.True(holderIn.Wait(hang), "setup: the holder never took the lock");

            writer = new Thread(() =>
            {
                rw.EnterWriteLock();
                writerWasIn.Set();
                rw.ExitWriteLock();
            }) { IsBackground = true };
            writer.Start();
            // In the lock's own wait, behind the holder — not merely started.
            queued = SpinWait.SpinUntil(() => rw.WaitingWriteCount > 0, hang);
        };
        engine._insideWriteHoldForTest = taken =>
        {
            if (taken == 2 * perHold) inBySecondHold = writerWasIn.IsSet;
        };

        Assert.Equal(items.Length, engine.WriteSpans(items));
        Assert.True(holder!.Join(hang));
        Assert.True(writer!.Join(hang));

        Assert.True(queued, "setup: the writer never queued on the engine lock");
        Assert.False(reenteredPastIt, "the drainer went for its next hold with a writer still queued behind the last one");
        Assert.Equal(1, Volatile.Read(ref handoffWaits));
        Assert.True(inBySecondHold, "the next hold began with a writer still queued behind the last one");
    }

}
