using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Core;
using Ameto.Metrics;
using Ameto.Metrics.Storage;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Ingestion;
using Ameto.Tracing.Storage;

namespace Ameto.Storage.Tests;

/// <summary>
/// A TEARDOWN WHOSE WAIT CANNOT BE SET UP — out of memory at an await of it (<see cref="OwnerAsync"/>'s remarks) — in the
/// three stores beside the log store, which #178 closed first. (The alert evaluator is the fourth: AlertShutdownTests.) Each had <see cref="IAsyncDisposable.DisposeAsync"/> as an
/// async method with a finally around its own awaits: the finally was skipped, and every later caller waited for good.
/// And each went on, or ended, while what it waited for was still at work in what it was about to free.
///
/// <para>The seams fail the teardown's own awaits and nothing else. The clocks only bound a hang.</para>
/// </summary>
public sealed class TeardownWaitNotSetUpTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-waitnotsetup-" + Guid.NewGuid().ToString("N"));

    public TeardownWaitNotSetUpTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => TestDataDirectory.Delete(_dir);

    [Theory]
    [InlineData(typeof(SpanDrainer))]
    [InlineData(typeof(TraceStorageEngine))]
    [InlineData(typeof(MetricStorageEngine))]
    [InlineData(typeof(SharedTeardown))]
    public void Dispose_awaits_nothing_whose_failure_could_leave_a_later_caller_waiting(Type owner)
    {
        var dispose = owner.GetMethod(owner == typeof(SharedTeardown) ? nameof(SharedTeardown.Run) : nameof(IAsyncDisposable.DisposeAsync),
            BindingFlags.Instance | BindingFlags.Public)!;
        Assert.Null(dispose.GetCustomAttribute<AsyncStateMachineAttribute>());
    }

    /// <summary>
    /// The later caller is let go when the teardown ends, whichever way, and not before; and it does not hear how.
    /// </summary>
    [Theory]
    [InlineData("ends")]
    [InlineData("fails")]
    [InlineData("throws out of its start")]
    public async Task A_later_caller_waits_for_the_teardown_and_does_not_hear_how_it_ended(string how)
    {
        var shared   = new SharedTeardown();
        var work     = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int disposed = 0, runs = 0;
        Task Teardown()
        {
            runs++;
            return how == "throws out of its start" ? throw new InvalidOperationException("test") : work.Task;
        }

        Task first;
        try { first = shared.Run(ref disposed, Teardown).AsTask(); }
        catch (InvalidOperationException ex) { first = Task.FromException(ex); }
        var second = shared.Run(ref disposed, Teardown).AsTask();

        if (how != "throws out of its start")
        {
            Assert.False(second.IsCompleted, "a later caller was let go while the teardown was still at work");
            if (how == "ends") work.SetResult(); else work.SetException(new InvalidOperationException("test"));
        }
        await second.WaitAsync(HangGuard);
        if (how == "ends") await first.WaitAsync(HangGuard);
        else               await Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(HangGuard));
        Assert.Equal((1, 1), (disposed, runs));
    }

    /// <summary>
    /// A later caller whose own wait cannot be set up — out of memory at its suspension, past the owner builder's tries — still
    /// waits for the teardown to end: polled for, on its own thread. It came while the teardown was still starting, and both
    /// of its waits fail (for the start, then for the end), or after, and only the one for the end does. On the default
    /// builder it was handed the out of memory at once, and returned with the teardown at work.
    /// </summary>
    [Theory]
    [InlineData("while it starts", 2)]
    [InlineData("after it started", 1)]
    public async Task A_later_caller_whose_wait_cannot_be_set_up_still_waits_for_the_teardown(string came, int waits)
    {
        var shared = new SharedTeardown();
        var work   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var starting = new ManualResetEventSlim(false);
        using var started  = new ManualResetEventSlim(came == "after it started");
        var owner = new StrongBox<int>();   // the owner's field: in a box, as the callers take it by ref on their own threads
        Task Teardown()
        {
            starting.Set();
            Assert.True(started.Wait(HangGuard), "setup: the teardown's start was not let go");
            return work.Task;
        }

        // Started on the test's thread when it is to be under way before the later caller comes: Run has handed it over then.
        Task first = came == "after it started"
            ? shared.Run(ref owner.Value, Teardown).AsTask()
            : Task.Run(() => shared.Run(ref owner.Value, Teardown).AsTask());
        Assert.True(starting.Wait(HangGuard), "setup: the teardown did not start");

        int failed = 0;
        bool Fails(Type stateMachine)
        {
            if (stateMachine.DeclaringType != typeof(SharedTeardown) || !stateMachine.Name.Contains("<EndedAsync>", StringComparison.Ordinal)) return false;
            Interlocked.Increment(ref failed);
            return true;
        }
        bool left;
        Task second;
        try
        {
            // On a thread of its own: the poll that stands in for the wait is made on the caller's.
            second = Task.Run(() =>
            {
                OwnerAsync.FirstSuspensionFailsForTest.Value = Fails;
                OwnerAsync.LaterSuspensionFailsForTest.Value = (t, _) => Fails(t);
                return shared.Run(ref owner.Value, Teardown).AsTask();
            });
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref failed) > 0, HangGuard), "setup: the later caller's wait was not failed");
            started.Set();
            if (waits == 2) Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref failed) == 2, HangGuard), "setup: its wait for the end was not failed");
            await Task.WhenAny(second, Task.Delay(200));   // a pause that can only give a caller that does not wait the time to return
            left = second.IsCompleted;
        }
        finally { started.Set(); work.TrySetResult(); }

        await second.WaitAsync(HangGuard);
        await first.WaitAsync(HangGuard);
        Assert.False(left, "a later caller whose wait could not be set up was let go while the teardown was at work");
        Assert.Equal(waits, Volatile.Read(ref failed));
        Assert.Equal(1, owner.Value);
    }

    /// <summary>
    /// No finally in the teardowns' own bodies, nor in the waits they make, as in the log store's
    /// (<c>ShutdownLoopJoinTests</c>): a lock statement, a using, a foreach over a disposable enumerator and a try/finally
    /// each compile to one, and each is skipped from a wait that could not be set up until an await suspends and resumes
    /// — a lock's exit with it, for good. Such a section is a method of its own. (The alert evaluator's: AlertShutdownTests.)
    /// </summary>
    [Theory]
    [InlineData(typeof(SpanDrainer), "DisposeCoreAsync")]
    [InlineData(typeof(TraceStorageEngine), "DisposeCoreAsync")]
    [InlineData(typeof(MetricStorageEngine), "DisposeCoreAsync")]
    [InlineData(typeof(MetricStorageEngine), "DrainThresholdFlushesAsync")]
    [InlineData(typeof(SharedTeardown), "EndedAsync")]
    public void The_teardown_holds_no_finally_an_await_could_skip(Type owner, string method)
    {
        var stateMachine = owner.GetNestedTypes(BindingFlags.NonPublic).Single(t => t.Name.Contains($"<{method}>", StringComparison.Ordinal));
        var moveNext     = stateMachine.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        var finallys     = moveNext.GetMethodBody()!.ExceptionHandlingClauses
                                   .Where(static c => c.Flags == ExceptionHandlingClauseOptions.Finally);
        Assert.Empty(finallys);
    }

    /// <summary>
    /// The drain loop is held in its final drain, inside the ring, when the wait for it fails. The disposal may not end
    /// before the loop has let go: the container frees the ring next. Then the tier is flushed, as it always is.
    /// </summary>
    [Fact]
    public async Task The_drainer_does_not_leave_a_loop_that_is_still_inside_the_ring()
    {
        var pools = new SpanStringPools();
        using var ring   = new SpanRingBuffer(capacity: 1_024, maxBytes: 8 * 1024 * 1024, pools);
        using var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance, false, true, null, pools);

        var inFinalDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var letGo  = new ManualResetEventSlim(false);
        engine._afterWriteHoldForTest = _ =>
        {
            inFinalDrain.TrySetResult();
            letGo.Wait(HangGuard);
        };

        int parks = 0;
        await using var drainer = new SpanDrainer(ring, engine, NullLogger<SpanDrainer>.Instance, startLoop: true,
            beforeParkForTest: cts =>
            {
                if (Interlocked.Increment(ref parks) != 1) return;
                var h = new SpanHeader
                {
                    TraceId           = new TraceId(0xD2A4, 3),
                    SpanId            = new SpanId(1),
                    StartTimeUnixNano = 1_785_000_000_000_000_000L,
                    DurationNanos     = 1_000,
                    Kind              = SpanKind.Server,
                };
                Assert.True(ring.TryEnqueueRaw(in h, "GET /held"u8, -1, "gateway"u8, []));
                ring.EndBatch();
                cts.Cancel();
            });

        int failed = 0;
        Task first, second;
        bool leftTheLoop;
        try
        {
            await inFinalDrain.Task.WaitAsync(HangGuard);
            // On a thread of its own: the poll that stands in for the wait is made on the caller's.
            first = Task.Run(() =>
            {
                OwnerAsync.FirstSuspensionFailsForTest.Value = t => Fails(t, typeof(SpanDrainer), ref failed);
                return drainer.DisposeAsync().AsTask();
            });
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref failed) > 0, HangGuard), "setup: the wait for the loop was not failed");
            second      = drainer.DisposeAsync().AsTask();
            leftTheLoop = first.Wait(200) || second.IsCompleted;   // a pause that can only give a disposal that does not wait the time to return
        }
        finally { letGo.Set(); }

        await first.WaitAsync(HangGuard);
        await second.WaitAsync(HangGuard);
        Assert.False(leftTheLoop, "a disposal returned while the drain loop was still inside the ring");
        Assert.Equal(1, failed);
        Assert.Equal(0, ring.ApproximateCount);
        Assert.NotEmpty(Directory.GetFiles(_dir, "*.trc", SearchOption.AllDirectories));   // the final flush was made
    }

    /// <summary>
    /// Every wait of the trace engine's teardown fails — the one for the final flush, then the one for a query still
    /// scanning. It waits the query out all the same and frees the engine only then, the log included: its disposal
    /// stands in a finally, which the teardown's own state would have skipped.
    /// </summary>
    [Fact]
    public async Task The_trace_engine_waits_a_query_out_and_closes_its_log()
    {
        var log    = new CapturingLogger<TraceStorageEngine>();
        var engine = new TraceStorageEngine(_dir, log);
        long start = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds() * 1_000_000L;
        for (int i = 0; i < 600; i++)
            Assert.True(engine.WriteSpan(new SpanIngestItem
            {
                TraceId           = new TraceId(0xD2A5, (ulong)i + 1),
                SpanId            = new SpanId((ulong)i + 1),
                StartTimeUnixNano = start + i,
                DurationNanos     = 1_000,
                ServiceName       = "gateway",
                Name              = "GET /held",
                AttributesBytes   = [],
            }), "setup: the live engine refused a span");
        engine.FlushHotTier();
        engine.LoadColdSegments();
        Assert.True(engine.ColdSegmentCountForTest > 0, "setup: the walk needs a cold segment to park before");

        var parked       = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var letGo  = new ManualResetEventSlim(false);
        engine._beforeColdSegmentRead = _ =>
        {
            parked.TrySetResult();
            letGo.Wait(HangGuard);
        };
        var query = Task.Run(() => engine.SearchSpansAsync(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1), limit: 5)
                                         .ToBlockingEnumerable().Count());
        var atWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine._onWaitingForReaders = () => atWait.TrySetResult();

        int failed = 0;
        Task dispose;
        bool leftTheQuery;
        try
        {
            await parked.Task.WaitAsync(HangGuard);
            dispose = Task.Run(() =>
            {
                OwnerAsync.FirstSuspensionFailsForTest.Value = t => Fails(t, typeof(TraceStorageEngine), ref failed);
                OwnerAsync.LaterSuspensionFailsForTest.Value = (t, _) => Fails(t, typeof(TraceStorageEngine), ref failed);
                return engine.DisposeAsync().AsTask();
            });
            await atWait.Task.WaitAsync(HangGuard);
            leftTheQuery = dispose.Wait(200) || engine.ResourcesFreedForTest;
        }
        finally { letGo.Set(); }

        await query.WaitAsync(HangGuard);
        await dispose.WaitAsync(HangGuard);
        Assert.False(leftTheQuery, "the teardown went past a query that was still inside the engine");
        Assert.True(Volatile.Read(ref failed) > 0, "setup: no wait of the teardown was failed");
        Assert.True(engine.ResourcesFreedForTest, "the log was not closed");
        Assert.Contains(log.Errors(), static l => l.StartsWith("Trace shutdown could not set up its wait for the callers inside the engine", StringComparison.Ordinal));
        await engine.DisposeAsync().AsTask().WaitAsync(HangGuard);
    }

    /// <summary>
    /// The final flush is still writing, and a compaction still running, when each of their waits fails. The flush is
    /// polled for, and not said to have failed — it had not: it was the line its own failure gets, unguarded, and a line
    /// that ran out of memory there ended the teardown with the log open. The compaction is polled for, and the engine
    /// freed once it ends. Each wait that went that way is said: nothing did before (#178).
    /// </summary>
    [Fact]
    public async Task The_trace_engine_polls_for_its_final_flush_and_a_compaction_and_says_so()
    {
        var log    = new CapturingLogger<TraceStorageEngine>();
        var engine = new TraceStorageEngine(_dir, log);
        long start = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds() * 1_000_000L;
        for (int i = 0; i < 600; i++)   // over the segment's minimum, so the final flush builds one
            Assert.True(engine.WriteSpan(new SpanIngestItem
            {
                TraceId           = new TraceId(0xD2A6, (ulong)i + 1),
                SpanId            = new SpanId((ulong)i + 1),
                StartTimeUnixNano = start + i,
                DurationNanos     = 1_000,
                ServiceName       = "gateway",
                Name              = "GET /held",
                AttributesBytes   = [],
            }), "setup: the live engine refused a span");

        var wedged       = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var letCompactionGo = new ManualResetEventSlim(false);
        engine._inCompactionRunForTest = () =>
        {
            wedged.TrySetResult();
            letCompactionGo.Wait(HangGuard);
        };
        var flushParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var letFlushGo = new ManualResetEventSlim(false);
        engine._beforeSegmentWrite = () =>
        {
            flushParked.TrySetResult();
            letFlushGo.Wait(HangGuard);
        };
        var atWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine._onWaitingForHeavyPhases = () => atWait.TrySetResult();

        int failed = 0;
        Task compaction, dispose;
        bool leftTheCompaction;
        try
        {
            compaction = Task.Run(engine.CompactSmallSegments);
            await wedged.Task.WaitAsync(HangGuard);
            dispose = Task.Run(() =>
            {
                OwnerAsync.FirstSuspensionFailsForTest.Value = t => Fails(t, typeof(TraceStorageEngine), ref failed);
                OwnerAsync.LaterSuspensionFailsForTest.Value = (t, _) => Fails(t, typeof(TraceStorageEngine), ref failed);
                return engine.DisposeAsync().AsTask();
            });
            await flushParked.Task.WaitAsync(HangGuard);
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref failed) == 1, HangGuard), "setup: the wait for the final flush was not failed");
            letFlushGo.Set();
            await atWait.Task.WaitAsync(HangGuard);
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref failed) == 2, HangGuard), "setup: the wait for the compaction was not failed");
            await Task.WhenAny(dispose, Task.Delay(200));   // a pause that can only give a teardown that does not wait the time to go on
            leftTheCompaction = dispose.IsCompleted || engine.ResourcesFreedForTest;
        }
        finally { letFlushGo.Set(); letCompactionGo.Set(); }

        await compaction.WaitAsync(HangGuard);
        await dispose.WaitAsync(HangGuard);
        Assert.False(leftTheCompaction, "the teardown went past a compaction that was still inside the engine");
        Assert.True(engine.ResourcesFreedForTest, "the log was not closed");
        Assert.Equal(2, Volatile.Read(ref failed));
        Assert.NotEmpty(Directory.GetFiles(_dir, "*.trc", SearchOption.AllDirectories));   // the final flush was made

        var errors = log.Errors();
        Assert.Contains(errors, static l => l.StartsWith("Trace shutdown could not set up its wait for the final span flush", StringComparison.Ordinal));
        Assert.Contains(errors, static l => l.StartsWith("Trace shutdown could not set up its wait for the heavy phases", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, static l => l.Contains("flush failed", StringComparison.Ordinal) || l.Contains("did not finish", StringComparison.Ordinal));
    }

    /// <summary>
    /// The metric store's flush loop is held in its final flush when the wait for it fails. The log stays open until that
    /// flush is over, the store closes, and the points are there when it opens again.
    /// </summary>
    [Fact]
    public async Task The_metric_store_waits_its_final_flush_out_and_closes()
    {
        long at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
        var engine = new MetricStorageEngine(_dir, NullLogger<MetricStorageEngine>.Instance);
        await engine.ColdLoadCompleted;
        engine.Ingest([new MetricIngestItem
        {
            Name = "held.metric", Kind = MetricKind.Gauge, TimestampUnixNano = at, ScalarValue = 7,
            Labels = new LabelSet(new Dictionary<string, string> { ["series"] = "s" }),
        }]);

        var inFlush     = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var letGo = new ManualResetEventSlim(false);
        engine.OnSnapshotTakenForTest = () =>
        {
            inFlush.TrySetResult();
            letGo.Wait(HangGuard);
        };

        int failed = 0;
        Task first, second;
        bool leftTheFlush;
        try
        {
            first = Task.Run(() =>
            {
                OwnerAsync.FirstSuspensionFailsForTest.Value = t => Fails(t, typeof(MetricStorageEngine), ref failed);
                OwnerAsync.LaterSuspensionFailsForTest.Value = (t, _) => Fails(t, typeof(MetricStorageEngine), ref failed);
                return engine.DisposeAsync().AsTask();
            });
            await inFlush.Task.WaitAsync(HangGuard);
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref failed) > 0, HangGuard), "setup: the wait for the loops was not failed");
            second       = engine.DisposeAsync().AsTask();
            leftTheFlush = first.Wait(200) || second.IsCompleted;
        }
        finally { letGo.Set(); }

        await first.WaitAsync(HangGuard);
        await second.WaitAsync(HangGuard);
        Assert.False(leftTheFlush, "the store closed under its own final flush");

        // Closed, and nothing left locked: a write is refused and a query answered, each on a thread of its own.
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Task.Run(() => engine.Ingest([])).WaitAsync(HangGuard));
        await Task.Run(() => engine.QueryAsync("held.metric").ToBlockingEnumerable().Count()).WaitAsync(HangGuard);

        var again = new MetricStorageEngine(_dir, NullLogger<MetricStorageEngine>.Instance);
        await again.ColdLoadCompleted;
        Assert.Equal(7, again.QueryAsync("held.metric").ToBlockingEnumerable().Single().Points.Single().Value);
        await again.DisposeAsync();
    }

    /// <summary>The lines a teardown writes, as they read.</summary>
    private sealed class CapturingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        private readonly ConcurrentQueue<(Microsoft.Extensions.Logging.LogLevel Level, string Text)> _lines = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) => _lines.Enqueue((logLevel, formatter(state, exception)));

        public List<string> Errors() =>
            [.. _lines.Where(static l => l.Level == Microsoft.Extensions.Logging.LogLevel.Error).Select(static l => l.Text)];
    }

    private static bool Fails(Type stateMachine, Type owner, ref int failed)
    {
        if (stateMachine.DeclaringType != owner || !stateMachine.Name.Contains("<DisposeCoreAsync>", StringComparison.Ordinal)) return false;
        Interlocked.Increment(ref failed);
        return true;
    }
}
