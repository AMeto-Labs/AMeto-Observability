using System.Diagnostics;
using Ameto.Core;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using EventId  = Microsoft.Extensions.Logging.EventId;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// D2, the background rebuild of <c>.stats</c> sidecars: what it takes first, what it does when the
/// old sidecar is held open, when the machine fails it, and the worker that runs it whatever the index
/// mode is.
/// </summary>
public sealed partial class TraceWindowStatsTests
{
    // ── Test furniture ──────────────────────────────────────────────────────────

    /// <summary>The clock rebuilds are due by, moved by hand: "not yet" and "now" without waiting out a pause.</summary>
    private sealed class FakeClock
    {
        public long Ms = 1_000_000_000;
        public long Now() => Volatile.Read(ref Ms);
    }

    /// <summary>Every line logged, with its level and its exception.</summary>
    private sealed class Captured<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Message, Exception? Error)> _entries = [];
        private readonly Lock _gate = new();

        public IReadOnlyList<(LogLevel Level, string Message, Exception? Error)> Entries
        {
            get { lock (_gate) return [.. _entries]; }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                                Func<TState, Exception?, string> formatter)
        {
            lock (_gate) _entries.Add((logLevel, formatter(state, exception), exception));
        }
    }

    /// <summary>What a rename over an open file is refused with: by Windows when every handle shares delete, and when one does not.</summary>
    private static Exception Refusal(string kind) => kind switch
    {
        "access denied"     => new UnauthorizedAccessException("Access to the path is denied."),
        "sharing violation" => new IOException("The process cannot access the file because it is being used by another process.",
                                               unchecked((int)0x80070020)),
        "lock violation"    => new IOException("The process cannot access the file because another process has locked a portion of the file.",
                                               unchecked((int)0x80070021)),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static async Task WaitUntil(Func<bool> done, string what, int timeoutMs = 15_000)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException($"Not within {timeoutMs} ms: {what}");
            await Task.Delay(10);
        }
    }

    // ── A rename the old sidecar's readers hold off ──────────────────────────────

    /// <summary>
    /// A RENAME HELD OFF FOR A MOMENT IS TRIED AGAIN WITHIN THE TICK. The old sidecar is open — a window
    /// read, which shares delete and gets the rename refused with "access denied", or another program,
    /// which does not and gets it refused with a sharing or a lock violation — for three tries: the
    /// fourth takes the old one's place, in the same tick, from the one read of the segment's spans,
    /// and nothing is logged as a fault. The waits between the tries are not taken under the engine's
    /// lock: a flush or a merge publishing meanwhile is not held up by a rename that waits.
    /// </summary>
    [Theory]
    [InlineData("access denied")]
    [InlineData("sharing violation")]
    [InlineData("lock violation")]
    public async Task A_rename_held_off_for_a_moment_is_tried_again_within_the_tick(string refusal)
    {
        string dir = Dir("rename-moment");
        var    all = Corpus(12_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        byte[] written = File.ReadAllBytes(StatsOf(trc));
        MakeFormat1(trc);

        var log = new Captured<TraceStorageEngine>();
        var e   = Open(dir, logger: log);
        int rebuildReads = 0, held = 0;
        var tries = new List<int>();
        e._statsRebuildReadForTest  = _ => rebuildReads++;
        var lockedWhileWaiting = new List<bool>();
        e._statsRenameHeldForTest   = (_, _) =>
        {
            held++;
            lockedWhileWaiting.Add(e.LockForTest.IsReadLockHeld || e.LockForTest.IsWriteLockHeld);
        };
        e._beforeStatsRenameForTest = (_, attempt) =>
        {
            tries.Add(attempt);
            if (attempt <= 3) throw Refusal(refusal);
        };
        var w = W(1_000, 9_000);
        Assert.False((await Read(e, w)).Exact);

        Assert.True(e.RebuildNextStatsSidecar());

        Assert.Equal([1, 2, 3, 4], tries);
        Assert.Equal(3, held);
        Assert.Equal([false, false, false], lockedWhileWaiting);
        Assert.Equal(1, rebuildReads);
        Assert.Equal(written, File.ReadAllBytes(StatsOf(trc)));
        Assert.Equal(0, e.StatsRebuildQueuedForTest);
        Assert.DoesNotContain(log.Entries, x => x.Level >= LogLevel.Warning);
        AssertExact(await Read(e, w), w);
    }

    /// <summary>
    /// A RENAME HELD OFF PAST ITS TRIES WAITS BESIDE THE OLD SIDECAR, AND ITS WAIT DOUBLES. Refused on
    /// every one of its <see cref="TraceStorageEngine.StatsRenameTries"/> tries, the new sidecar stays
    /// written beside the old one and is due again in five seconds, then — refused again — in ten:
    /// not a fault of the machine's (no warning, no failure counted), and not read from the segment
    /// again. Said once, as information. When the old one is let go, the next due tick renames it in.
    /// </summary>
    [Fact]
    public async Task A_rename_held_off_past_its_tries_waits_beside_the_old_sidecar_and_doubles_its_wait()
    {
        string dir = Dir("rename-held");
        var    all = Corpus(12_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        byte[] written = File.ReadAllBytes(StatsOf(trc));
        MakeFormat1(trc);
        byte[] format1 = File.ReadAllBytes(StatsOf(trc));
        string tmp     = StatsOf(trc) + ".tmp";

        var log   = new Captured<TraceStorageEngine>();
        var e     = Open(dir, logger: log);
        var clock = new FakeClock();
        e._clockMsForTest = clock.Now;
        int  rebuildReads = 0, tries = 0;
        bool refuse       = true;
        e._statsRebuildReadForTest  = _ => rebuildReads++;
        e._beforeStatsRenameForTest = (_, _) =>
        {
            tries++;
            if (Volatile.Read(ref refuse)) throw Refusal("access denied");
        };
        var w = W(1_000, 9_000);
        Assert.False((await Read(e, w)).Exact);

        Assert.True(e.RebuildNextStatsSidecar());
        Assert.Equal(TraceStorageEngine.StatsRenameTries, tries);
        Assert.Equal(written, File.ReadAllBytes(tmp));             // written, and waiting beside it
        Assert.Equal(format1, File.ReadAllBytes(StatsOf(trc)));
        Assert.Equal(1, e.StatsRebuildQueuedForTest);
        Assert.Equal(TimeSpan.FromSeconds(5), e.NextStatsRebuildIn());
        Assert.False(e.RebuildNextStatsSidecar());                 // not before its wait

        clock.Ms += 5_000;
        Assert.True(e.RebuildNextStatsSidecar());                  // held again: the wait doubles
        Assert.Equal(2 * TraceStorageEngine.StatsRenameTries, tries);
        Assert.Equal(TimeSpan.FromSeconds(10), e.NextStatsRebuildIn());

        clock.Ms += 10_000;
        Volatile.Write(ref refuse, false);
        Assert.True(e.RebuildNextStatsSidecar());

        Assert.Equal(1, rebuildReads);                             // the segment read once, on the first tick
        Assert.Equal(written, File.ReadAllBytes(StatsOf(trc)));
        Assert.False(File.Exists(tmp));
        Assert.Equal(0, e.StatsRebuildQueuedForTest);
        Assert.Single(log.Entries, x => x.Message.Contains("could not take the old one's place"));
        Assert.DoesNotContain(log.Entries, x => x.Level >= LogLevel.Warning);
        AssertExact(await Read(e, w), w);
    }

    // ── Faults: the machine's and the file's ─────────────────────────────────────

    /// <summary>
    /// A FAULT OF THE MACHINE'S IS TRIED AGAIN AFTER A WHILE, AND NEVER GIVEN UP. A directory where
    /// the rebuild writes its temp: <c>WriteTo</c> fails as on a full disk or a handle limit — the
    /// machine's, not the segment's bytes. The rebuild is due again in 15 s, 15 s, then — three in a
    /// row — after a pause of ten minutes, and the count starts over: 15 s, 15 s, ten minutes. Every
    /// warning says when it is tried again, which is true; none says it is given up. A read meanwhile
    /// says the window is unreadable and queues nothing twice. When the machine recovers, the next
    /// due tick brings the sidecar back.
    /// </summary>
    [Fact]
    public async Task A_machine_fault_is_tried_again_after_a_while_and_never_given_up()
    {
        string dir = Dir("machine-fault");
        var    all = Corpus(12_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        byte[] written = File.ReadAllBytes(StatsOf(trc));
        File.Delete(StatsOf(trc));

        var log   = new Captured<TraceStorageEngine>();
        var e     = Open(dir, logger: log);
        var clock = new FakeClock();
        e._clockMsForTest = clock.Now;
        int rebuildReads = 0;
        e._statsRebuildReadForTest = _ => rebuildReads++;
        string tmp = StatsOf(trc) + ".tmp";
        Directory.CreateDirectory(tmp);                            // after the load, which sweeps temps
        var w = W(1_000, 9_000);
        Assert.True((await Read(e, w)).Unreadable);

        (long Wait, int InARow)[] schedule = [(15_000, 1), (15_000, 2), (600_000, 3), (15_000, 1), (15_000, 2), (600_000, 3)];
        for (int k = 0; k < schedule.Length; k++)
        {
            var (wait, inARow) = schedule[k];
            Assert.True(e.RebuildNextStatsSidecar());
            Assert.Equal(k + 1, rebuildReads);
            Assert.Equal(1, e.StatsRebuildQueuedForTest);
            Assert.Equal(TimeSpan.FromMilliseconds(wait), e.NextStatsRebuildIn());

            var warning = log.Entries[^1];
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.NotNull(warning.Error);
            Assert.Contains($"({inARow} failure(s) in a row); it is tried again in {TimeSpan.FromMilliseconds(wait)}", warning.Message);
            Assert.DoesNotContain("not rebuilt again", warning.Message);

            if (k == 0)
            {
                Assert.True((await Read(e, w)).Unreadable);        // said meanwhile, and queued once
                Assert.Equal(1, e.StatsRebuildQueuedForTest);
            }
            clock.Ms += wait - 1;
            Assert.False(e.RebuildNextStatsSidecar());             // not a millisecond early
            clock.Ms += 1;
        }

        Directory.Delete(tmp);                                     // the machine recovers
        Assert.True(e.RebuildNextStatsSidecar());
        Assert.Equal(schedule.Length + 1, rebuildReads);
        Assert.Equal(written, File.ReadAllBytes(StatsOf(trc)));
        Assert.Equal(0, e.StatsRebuildQueuedForTest);
        AssertExact(await Read(e, w), w);
    }

    /// <summary>
    /// A REBUILT SIDECAR IS NOT REBUILT AGAIN FOR A READ THAT MET THE ONE IT REPLACED. A read whose
    /// snapshot was taken before a rebuild took its place meets the sidecar the rebuild replaced —
    /// missing, here — and does not queue it again: what it met is gone. A read after the rebuild that
    /// meets the sidecar missing again (deleted by hand) queues it, and it waits out a pause of ten
    /// minutes first: a sidecar a rebuild does not cure is not rebuilt on every tick.
    /// </summary>
    [Fact]
    public async Task A_rebuilt_sidecar_is_not_rebuilt_again_for_a_read_that_met_the_one_it_replaced()
    {
        string dir = Dir("published");
        var    all = Corpus(12_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        File.Delete(StatsOf(trc));

        var e     = Open(dir);
        var clock = new FakeClock();
        e._clockMsForTest = clock.Now;
        int rebuildReads = 0;
        e._statsRebuildReadForTest = _ => rebuildReads++;
        var w = W(1_000, 9_000);
        Assert.True((await Read(e, w)).Unreadable);
        Assert.Equal(1, e.StatsRebuildQueuedForTest);

        // The read's snapshot is taken; the rebuild takes its place; the read then meets no sidecar —
        // as it would meet the replaced one it had opened.
        int passes = 0;
        e._aggregatePassForTest = _ =>
        {
            if (++passes != 1) return;
            e.RebuildNextStatsSidecar();                           // no Assert inside the read
            File.Delete(StatsOf(trc));
        };
        Assert.True((await Read(e, w)).Unreadable);
        Assert.Equal(1, rebuildReads);
        Assert.Equal(0, e.StatsRebuildQueuedForTest);

        e._aggregatePassForTest = null;
        Assert.True((await Read(e, w)).Unreadable);
        Assert.Equal(1, e.StatsRebuildQueuedForTest);
        Assert.Equal(TimeSpan.FromMinutes(10), e.NextStatsRebuildIn());
        Assert.False(e.RebuildNextStatsSidecar());

        clock.Ms += 10 * 60_000;
        Assert.True(e.RebuildNextStatsSidecar());
        Assert.Equal(2, rebuildReads);
        AssertExact(await Read(e, w), w);
    }

    // ── The order of the queue ───────────────────────────────────────────────────

    /// <summary>
    /// THE QUEUE TAKES WHAT COSTS AN ANSWER MOST FIRST: a missing sidecar (its window unreadable until
    /// it is back), then one counted whole across an edge (the answer inexact), then one inside a
    /// window (exact already) — first come, first served within each. In the order queued: a, an
    /// older release's sidecar, from inside a window; b, the same, from across an edge; c, missing;
    /// d, an older release's, from inside a window — and then met across an edge, which moves it up
    /// to b's class, behind b. Taken: c, b, d, a — every class and both orders within one decide it.
    /// </summary>
    [Fact]
    public async Task The_rebuild_queue_takes_what_costs_an_answer_most_first()
    {
        string dir = Dir("queue-order");
        string a   = SpanWriter.Write(dir, Corpus(3_000, firstMs: 0,      seed: 1)).FilePath;
        string b   = SpanWriter.Write(dir, Corpus(3_000, firstMs: 10_000, seed: 2)).FilePath;
        string c   = SpanWriter.Write(dir, Corpus(3_000, firstMs: 20_000, seed: 3)).FilePath;
        string d   = SpanWriter.Write(dir, Corpus(3_000, firstMs: 30_000, seed: 4)).FilePath;
        MakeFormat1(a);
        MakeFormat1(b);
        File.Delete(StatsOf(c));
        MakeFormat1(d);

        var e     = Open(dir);
        var order = new List<string>();
        e._statsRebuildReadForTest = order.Add;

        Assert.True((await Read(e, W(-1_000, 4_000))).Exact);         // a, inside: exact from its body
        Assert.False((await Read(e, W(11_000, 12_000))).Exact);       // b, across both edges: counted whole
        Assert.True((await Read(e, W(20_500, 21_000))).Unreadable);   // c, missing
        Assert.True((await Read(e, W(29_000, 34_000))).Exact);        // d, inside
        Assert.False((await Read(e, W(31_000, 32_000))).Exact);       // d again, across an edge now
        Assert.Equal(4, e.StatsRebuildQueuedForTest);

        while (e.RebuildNextStatsSidecar()) { }

        Assert.Equal([c, b, d, a], order);
    }

    // ── The worker ──────────────────────────────────────────────────────────────

    /// <summary>
    /// THE WORKER REBUILDS A SIDECAR A READ FOUND MISSING, WITH THE INDEX BACKFILL OFF — and at once:
    /// idle for an hour, it is woken by the read that queues the rebuild. With an index step that
    /// throws on every tick too: the rebuild has a step of its own. A tick that only rebuilt a sidecar
    /// does not say the index backfill is running.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_worker_rebuilds_a_sidecar_a_read_found_missing_with_the_index_off(bool indexStepThrows)
    {
        string dir = Dir("worker-off");
        var    all = Corpus(12_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        byte[] written = File.ReadAllBytes(StatsOf(trc));
        File.Delete(StatsOf(trc));
        var e = Open(dir);

        var log  = new Captured<TraceIndexBackfillWorker>();
        var pace = new TraceWorkerPacing(StartDelay: TimeSpan.Zero, IdlePause: TimeSpan.FromMilliseconds(10),
                                         EagerPause: TimeSpan.FromMilliseconds(10), Quiet: TimeSpan.FromHours(1));
        using var worker = new TraceIndexBackfillWorker(
            e, new TraceIndexOptions(TraceIndexBackfillMode.Off) { Pacing = pace }, log);
        if (indexStepThrows) worker._indexStepForTest = static () => throw new IOException("the index step's own fault");

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntil(() => worker.TicksForTest >= 1, "the first tick");   // idle now, for an hour unless woken
            var w = W(1_000, 9_000);
            Assert.True((await Read(e, w)).Unreadable);
            await WaitUntil(() => File.Exists(StatsOf(trc)) && e.StatsRebuildQueuedForTest == 0, "the sidecar rebuilt");
            Assert.Equal(written, File.ReadAllBytes(StatsOf(trc)));
            AssertExact(await Read(e, w), w);
        }
        finally { await worker.StopAsync(CancellationToken.None); }

        Assert.DoesNotContain(log.Entries, x => x.Message.Contains("backfill running"));
        Assert.DoesNotContain(log.Entries, x => x.Message.Contains("cold segments"));   // no index work: no index announcement either way
        Assert.DoesNotContain(log.Entries, x => x.Message.Contains("rebuild pass failed"));
        if (indexStepThrows) Assert.Contains(log.Entries, x => x.Message.Contains("backfill pass failed"));
    }

    /// <summary>
    /// THE WORKER SAYS WHAT RAN, NOT A BACKFILL THAT IS OFF. Twelve flushes leave twelve index runs;
    /// with <c>IndexBackfill = Off</c> the worker's first tick merges them — the one index work Off
    /// leaves — and says "runs merging (backfill off)", then idle, never "backfill running (Off)".
    /// </summary>
    [Fact]
    public async Task The_worker_with_the_backfill_off_says_it_merges_runs_not_that_it_backfills()
    {
        string dir = Dir("worker-off-merging");
        var e = Open(dir);
        ulong span = 1;
        for (int flush = 0; flush < 12; flush++)
        {
            for (int k = 0; k < 3; k++)
                e.WriteSpan(new SpanIngestItem
                {
                    TraceId = new TraceId(0xFEED, (ulong)flush + 1), SpanId = new SpanId(span++), ParentSpanId = default,
                    StartTimeUnixNano = _baseNano + (flush * 10_000 + k) * Ms, DurationNanos = 2 * Ms,
                    Name = "GET /orders", ServiceName = "billing", Kind = SpanKind.Server, Status = SpanStatusCode.Ok,
                });
            e.FlushHotTier();
        }
        Assert.Equal(12, e.IndexStatsForTest.Runs);

        var log  = new Captured<TraceIndexBackfillWorker>();
        var pace = new TraceWorkerPacing(StartDelay: TimeSpan.Zero, IdlePause: TimeSpan.FromMilliseconds(10),
                                         EagerPause: TimeSpan.FromMilliseconds(10), Quiet: TimeSpan.FromHours(1));
        using var worker = new TraceIndexBackfillWorker(
            e, new TraceIndexOptions(TraceIndexBackfillMode.Off) { Pacing = pace }, log);

        await worker.StartAsync(CancellationToken.None);
        try     { await WaitUntil(() => worker.TicksForTest >= 2, "a tick that merged and one that found nothing"); }
        finally { await worker.StopAsync(CancellationToken.None); }

        Assert.True(e.IndexStatsForTest.Runs < 12, $"{e.IndexStatsForTest.Runs} runs: nothing merged");
        var said = log.Entries.Select(x => x.Message).ToList();
        Assert.Contains(said, m => m.StartsWith("Trace-id index runs merging (backfill off)", StringComparison.Ordinal));
        Assert.Contains(said, m => m.StartsWith("Trace-id index idle (backfill off)", StringComparison.Ordinal));
        Assert.DoesNotContain(said, m => m.Contains("backfill running", StringComparison.Ordinal));
        Assert.DoesNotContain(said, m => m.Contains("backfill idle", StringComparison.Ordinal));
    }

    /// <summary>
    /// THE WORKER'S IDLE WAIT ENDS WHEN THE NEXT REBUILD IS DUE: quiet (five minutes) with nothing
    /// queued; the eager pause when one is due now — not a spin; and after a fault of the machine's,
    /// the fifteen seconds until its retry, not five minutes.
    /// </summary>
    [Fact]
    public async Task The_worker_s_idle_wait_ends_when_the_next_rebuild_is_due()
    {
        string dir = Dir("idle-wait");
        string trc = SpanWriter.Write(dir, Corpus(3_000)).FilePath;
        File.Delete(StatsOf(trc));
        var e     = Open(dir);
        var clock = new FakeClock();
        e._clockMsForTest = clock.Now;
        Directory.CreateDirectory(StatsOf(trc) + ".tmp");          // the first try fails: the machine's
        var pace = new TraceWorkerPacing(StartDelay: TimeSpan.Zero, IdlePause: TimeSpan.FromSeconds(5),
                                         EagerPause: TimeSpan.FromMilliseconds(100), Quiet: TimeSpan.FromMinutes(5));
        using var worker = new TraceIndexBackfillWorker(
            e, new TraceIndexOptions(TraceIndexBackfillMode.Idle) { Pacing = pace }, NullLogger<TraceIndexBackfillWorker>.Instance);

        Assert.Equal(TimeSpan.FromMinutes(5), worker.IdleWaitForTest);
        Assert.True((await Read(e, W(1_000, 2_000))).Unreadable);
        Assert.Equal(TimeSpan.FromMilliseconds(100), worker.IdleWaitForTest);
        Assert.True(e.RebuildNextStatsSidecar());
        Assert.Equal(TimeSpan.FromSeconds(15), worker.IdleWaitForTest);
        clock.Ms += 14_950;
        Assert.Equal(TimeSpan.FromMilliseconds(100), worker.IdleWaitForTest);
    }
}
