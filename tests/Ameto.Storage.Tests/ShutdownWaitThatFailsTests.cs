using System.Buffers;
using System.Reflection;
using MessagePack;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Testing;
using LogLevel = Ameto.Core.LogLevel;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// The teardown's waits outside its joins (<see cref="ShutdownLoopJoinTests"/> has those): the cancellation it begins
/// with, the swap lock, the heavy phases, the readers. One that cannot be set up — out of memory — ended the teardown
/// where it stood, with the write-ahead log and counts.db open. Each is a poll now, within the same budget, and the
/// teardown goes on to its end.
/// </summary>
public sealed class ShutdownWaitThatFailsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ameto-shutwait-" + Guid.NewGuid().ToString("N"));

    /// <summary>Bound on a step that, on a correct engine, a signal ends at once: only a hang reaches it.</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    public void Dispose() => TestDataDirectory.Delete(_root);

    /// <summary>Three pauses in a row fail; then the lock is let go, and the teardown takes it.</summary>
    [Fact]
    public async Task A_pause_at_the_swap_lock_that_fails_is_slept_out()
    {
        var engine = Open();
        await engine.CatalogLoaded.WaitAsync(HangGuard);
        Assert.True(engine.FlushLockForTest.Wait(HangGuard));
        int failed = 0;
        engine._beforeOwnerPollForTest = semaphore =>
        {
            if (!ReferenceEquals(semaphore, engine.FlushLockForTest)) return;
            if (Interlocked.Increment(ref failed) == 3) engine.FlushLockForTest.Release();
            throw new OutOfMemoryException("test: the pause");
        };

        await engine.DisposeAsync().AsTask().WaitAsync(HangGuard);

        Assert.True(failed >= 3, $"setup: {failed} pauses failed");
        AssertClosed(engine);
    }

    /// <summary>The flush is let go only at the poll's third pause, so the teardown polls for it, and does not free the tier under it.</summary>
    [Fact]
    public async Task A_wait_for_a_flush_that_fails_is_a_poll_for_it()
    {
        var engine = Open();
        await engine.CatalogLoaded.WaitAsync(HangGuard);
        Write(engine, 50);
        var tier = engine.LiveHotTier;

        using var parked = new ManualResetEventSlim();
        using var letGo  = new ManualResetEventSlim();
        bool freedUnderIt = true;
        engine._afterLevelPublished = _ =>
        {
            parked.Set();
            letGo.Wait(HangGuard);
            freedUnderIt = tier.IsDisposed;
        };
        var flush = Task.Run(() => engine.FlushHotTierAsync());
        Assert.True(parked.Wait(HangGuard), "setup: the flush reached no level");

        using var seam = new FailingWait();
        int pauses = 0;
        engine._onWaitingForHeavyPhases      = seam.Arm;
        engine._onPollPauseAtShutdownForTest = name => { if (name == "heavy phases" && ++pauses == 3) letGo.Set(); };
        try { await seam.Dispose(engine).WaitAsync(HangGuard); }
        finally { letGo.Set(); }
        await flush.WaitAsync(HangGuard);

        Assert.True(seam.Failed, "setup: the wait for the flush did not fail");
        Assert.True(pauses >= 3, $"the flush was polled for {pauses} times, and it was still running");
        Assert.False(freedUnderIt, "the tier was freed under the flush that was writing it");
        Assert.True(tier.IsDisposed, "the tier was not freed once its flush had ended");
        AssertClosed(engine);
    }

    [Fact]
    public async Task A_wait_for_a_reader_that_fails_is_a_poll_for_it()
    {
        var engine = Open();
        await engine.CatalogLoaded.WaitAsync(HangGuard);
        var tier   = engine.LiveHotTier;
        var reader = engine.OpenHotTierReader();

        using var seam = new FailingWait();
        bool freedUnderIt = true;
        int  pauses       = 0;
        engine._onWaitingForReaders          = seam.Arm;
        engine._onPollPauseAtShutdownForTest = name =>
        {
            if (name != "readers" || ++pauses != 3) return;
            freedUnderIt = tier.IsDisposed;
            reader.Dispose();
        };
        try { await seam.Dispose(engine).WaitAsync(HangGuard); }
        finally { reader.Dispose(); }

        Assert.True(seam.Failed, "setup: the wait for the reader did not fail");
        Assert.False(freedUnderIt, "the tier was freed under the reader");
        Assert.True(tier.IsDisposed, "the tier was not freed once its reader had closed");
        AssertClosed(engine);
    }

    /// <summary>The registration of the await fails, the cancellation itself is on its way: the loops hear it.</summary>
    [Fact]
    public async Task A_cancellation_that_cannot_be_awaited_does_not_end_the_teardown()
    {
        var log    = new Lines();
        var engine = Open(log);
        await engine.CatalogLoaded.WaitAsync(HangGuard);
        using var seam = new FailingWait();
        engine.ShutdownTokenForTest.Register(() => seam.Failing.Wait(HangGuard));   // so that the await does suspend
        seam.Arm();

        await seam.Dispose(engine).WaitAsync(HangGuard);

        Assert.True(seam.Failed, "setup: the await did not fail");
        Assert.All(engine.BackgroundLoopsForTest, static loop => Assert.True(loop.IsCompleted));
        Assert.Contains(log.Snapshot(), static l => l.Contains("could not cancel the background work in full", StringComparison.Ordinal));
        AssertClosed(engine);
    }

    /// <summary>
    /// A cancellation that reached nobody: the loops sleep on, told to stop only by a token they look at when they wake. They
    /// are polled for, not joined. One that wakes within the budget has ended when the teardown returns; past it the teardown
    /// goes on without them, where a join would have waited for as long as they sleep.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Loops_the_cancellation_did_not_reach_are_waited_for_within_the_budget(bool theyWake)
    {
        var log    = new Lines();
        var engine = Open(log);
        var loops  = engine.BackgroundLoopsForTest;
        await engine.CatalogLoaded.WaitAsync(HangGuard);
        var source       = typeof(StorageEngine).GetField("_cts", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using var theirs = (CancellationTokenSource)source.GetValue(engine)!;   // what the loops listen to
        var unheard      = new CancellationTokenSource();
        unheard.Token.Register(static () => throw new OutOfMemoryException("test: the cancellation"));
        source.SetValue(engine, unheard);
        if (theyWake) engine._onPollingAtShutdownForTest = (_, _) => theirs.Cancel();
        else          engine._shutdownWaitBudget = TimeSpan.FromMilliseconds(300);

        try
        {
            await engine.DisposeAsync().AsTask().WaitAsync(HangGuard);

            AssertClosed(engine);
            Assert.Equal(theyWake, loops.All(static loop => loop.IsCompleted));
            var lines = log.Snapshot();
            Assert.Contains(lines, static l => l.Contains("could not cancel the background work in full", StringComparison.Ordinal));
            Assert.Equal(!theyWake, lines.Any(static l => l.Contains("The cancellation did not reach the maintenance loop, and the loop had not ended", StringComparison.Ordinal)));
            // No wait was set up on this road, so no line says one failed.
            Assert.DoesNotContain(lines, static l => l.Contains("could not set up its wait", StringComparison.Ordinal));
        }
        finally
        {
            theirs.Cancel();
            await Task.WhenAny(Task.WhenAll(loops), Task.Delay(HangGuard));
        }
    }

    /// <summary>
    /// The same road for the loop that retries parked segment deletes: its token cancelled, its callbacks held back, so the
    /// loop sleeps out its backoff. The teardown says so and returns; when the pause then ends on its own timer, the loop
    /// finds the token and ends without a pass. A pass then would delete after the teardown has returned, under a new
    /// engine a host may open on the directory at once.
    /// </summary>
    [Fact]
    public async Task The_retry_loop_the_cancellation_did_not_reach_makes_no_pass_once_the_teardown_has_returned()
    {
        var log    = new Lines();
        var engine = Open(log);
        await engine.CatalogLoaded.WaitAsync(HangGuard);
        Write(engine, 10);
        await engine.FlushHotTierAsync().WaitAsync(HangGuard);
        var segment = Assert.Single(engine.ListSegments());

        using var held    = new ManualResetEventSlim();
        using var pausing = new ManualResetEventSlim();
        int returned = 0, late = 0;
        engine._deleteSegmentFile = static p => throw new IOException($"test: the process cannot access the file '{p}'.");
        engine._beforePendingDeleteCatalogCheck = _ => { if (Volatile.Read(ref returned) == 1) Interlocked.Increment(ref late); };
        // At every pause, a callback registered after the pause's own: the cancellation runs it first, and it holds the
        // rest back until the fact lets them go.
        engine._onSegmentDeleteRetryPausingForTest = ct =>
        {
            ct.Register(() => held.Wait(HangGuard));
            pausing.Set();
        };
        engine.SegmentDeleteRetryInitialDelay = TimeSpan.FromSeconds(3);   // past the teardown, which waits 0.3 s in all
        engine._shutdownWaitBudget            = TimeSpan.FromMilliseconds(300);
        var loops = engine.BackgroundLoopsForTest;

        try
        {
            await engine.DeleteSegmentAsync(SegmentKey.Of(segment)).WaitAsync(HangGuard);
            Assert.Equal(1, engine.PendingSegmentDeleteCount);                   // setup: parked
            Assert.True(pausing.Wait(HangGuard), "setup: the retry loop never paused");
            var retries = engine.SegmentDeleteRetryLoop;

            // The cancellation is held back by the callback above, so the teardown's await of it suspends: failed there,
            // as an out-of-memory registration fails it, it reached nobody.
            Task dispose;
            OwnerAsync.FirstSuspensionFailsForTest.Value = static stateMachine => stateMachine.Name.Contains("<DisposeCoreAsync>", StringComparison.Ordinal);
            try { dispose = engine.DisposeAsync().AsTask(); }
            finally { OwnerAsync.FirstSuspensionFailsForTest.Value = null; }
            await dispose.WaitAsync(HangGuard);
            Volatile.Write(ref returned, 1);

            AssertClosed(engine);
            Assert.False(retries.IsCompleted, "setup: the retry loop woke before the teardown returned");
            var lines = log.Snapshot();
            Assert.Contains(lines, static l => l.Contains("could not cancel the background work in full", StringComparison.Ordinal));
            Assert.Contains(lines, static l => l.Contains("The cancellation did not reach the segment delete retry loop, and the loop had not ended",
                                                          StringComparison.Ordinal));

            await retries.WaitAsync(HangGuard);   // its pause ends on its own timer
            Assert.True(Volatile.Read(ref late) == 0, "the retry loop made a pass at the parked deletes after the teardown had returned");
        }
        finally
        {
            held.Set();
            await Task.WhenAny(Task.WhenAll(loops), Task.Delay(HangGuard));
        }
    }

    /// <summary>How a loop the poll gave up on has ended by the time its line is written.</summary>
    public enum AfterThePoll { Ended, Failed }

    /// <summary>
    /// The road where the cancellation reached nobody, and a loop the poll gave up on that ends before its line is
    /// written: the line says it has ended since, or that it had failed, with its own failure, and nothing of a wait
    /// that could not be set up. None was set up on this road: what threw beside the loop's failure was the poll that
    /// gave up on it. A stand-in takes the loop's place, so that it ends just then, as the line's last look at it begins.
    /// </summary>
    [Theory]
    [InlineData("_maintenanceLoop",        "maintenance",          AfterThePoll.Ended)]
    [InlineData("_maintenanceLoop",        "maintenance",          AfterThePoll.Failed)]
    [InlineData("_segmentDeleteRetryLoop", "segment delete retry", AfterThePoll.Ended)]
    [InlineData("_segmentDeleteRetryLoop", "segment delete retry", AfterThePoll.Failed)]
    public async Task A_loop_that_ends_once_the_poll_has_given_up_on_it_is_said_as_it_ended(string field, string named, AfterThePoll after)
    {
        var log    = new Lines();
        var engine = Open(log);
        var loops  = engine.BackgroundLoopsForTest;   // the engine's own, for the way out
        await engine.CatalogLoaded.WaitAsync(HangGuard);
        var source       = typeof(StorageEngine).GetField("_cts", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using var theirs = (CancellationTokenSource)source.GetValue(engine)!;   // what the loops listen to
        var unheard      = new CancellationTokenSource();
        unheard.Token.Register(static () => throw new OutOfMemoryException("test: the cancellation"));
        source.SetValue(engine, unheard);
        engine._shutdownWaitBudget = TimeSpan.FromMilliseconds(300);

        var failure = new InvalidOperationException("test: the loop failed once the poll had given up on it");
        var stand   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(StorageEngine).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(engine, stand.Task);
        int polled = 0;
        engine._onPollingAtShutdownForTest = (at, _) =>
        {
            // The first poll is the one that gives up on the loop; the second, the line's last look at it.
            if (at != named || Interlocked.Increment(ref polled) != 2) return;
            if (after == AfterThePoll.Failed) stand.SetException(failure);
            else                              stand.SetResult();
        };

        try
        {
            await engine.DisposeAsync().AsTask().WaitAsync(HangGuard);

            AssertClosed(engine);
            Assert.Equal(2, Volatile.Read(ref polled));   // setup: given up on, then looked at once more
            var entries = log.Entries();
            if (after == AfterThePoll.Failed)
                Assert.Contains(entries, e => e.Line == $"The {named} loop had failed — the teardown goes on" && ReferenceEquals(e.Error, failure));
            else
                Assert.Contains(entries, e => e.Line == $"The cancellation did not reach the {named} loop; the loop has ended since, and the teardown goes on");
            Assert.DoesNotContain(entries, e => e.Line.Contains($"the {named} loop, and the loop had not ended", StringComparison.Ordinal));
            Assert.DoesNotContain(entries, static e => e.Line.Contains("could not set up its wait", StringComparison.Ordinal));
        }
        finally
        {
            stand.TrySetResult();
            theirs.Cancel();
            await Task.WhenAny(Task.WhenAll(loops), Task.Delay(HangGuard));
        }
    }

    /// <summary>
    /// The loop that retries parked segment deletes had failed before the teardown: the teardown says so, with the loop's
    /// own failure, and goes on to its end. Its join used to take that in silence.
    /// </summary>
    [Fact]
    public async Task A_retry_loop_that_had_failed_is_said_and_the_teardown_goes_on()
    {
        var log    = new Lines();
        var engine = Open(log);
        await engine.CatalogLoaded.WaitAsync(HangGuard);
        var failure = new InvalidOperationException("test: the retry loop failed");
        typeof(StorageEngine).GetField("_segmentDeleteRetryLoop", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(engine, Task.FromException(failure));

        await engine.DisposeAsync().AsTask().WaitAsync(HangGuard);

        AssertClosed(engine);
        Assert.Contains(log.Entries(), e => e.Line == "The segment delete retry loop had failed — the teardown goes on" && ReferenceEquals(e.Error, failure));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>Fails the next suspension of the teardown once armed: its registration out of memory, past the builder's tries.</summary>
    private sealed class FailingWait : IDisposable
    {
        private int _armed;
        public readonly ManualResetEventSlim Failing = new();
        public bool Failed => Failing.IsSet;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public Task Dispose(StorageEngine engine)
        {
            OwnerAsync.FirstSuspensionFailsForTest.Value = Fails;
            OwnerAsync.LaterSuspensionFailsForTest.Value = (stateMachine, _) => Fails(stateMachine);
            try { return engine.DisposeAsync().AsTask(); }
            finally
            {
                OwnerAsync.FirstSuspensionFailsForTest.Value = null;
                OwnerAsync.LaterSuspensionFailsForTest.Value = null;
            }
        }

        private bool Fails(Type stateMachine)
        {
            if (!stateMachine.Name.Contains("<DisposeCoreAsync>", StringComparison.Ordinal) || Interlocked.Exchange(ref _armed, 0) == 0) return false;
            Failing.Set();
            return true;
        }

        public void Dispose() => Failing.Dispose();
    }

    /// <summary>The teardown came to its end: what it closes last is closed.</summary>
    private static void AssertClosed(StorageEngine engine)
    {
        Assert.Equal(QueryAvailability.Closed, engine.Availability);
        Assert.True(IsDisposed(engine.LiveWalForTest!), "the live WAL is still open");
        Assert.True(IsDisposed(engine.CountsStoreForTest!), "the counts store is still open");

        static bool IsDisposed(object disposable) =>
            (bool)disposable.GetType().GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(disposable)!;
    }

    private StorageEngine Open(ILogger<StorageEngine>? logger = null)
    {
        string dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var opts = new ServerOptions { DataDirectory = dir, HotTier = new HotTierOptions { MaxSizeBytes = 8 * 1024 * 1024 } };
        return new StorageEngine(Options.Create(opts), new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
                                 logger ?? NullLogger<StorageEngine>.Instance);
    }

    private static void Write(StorageEngine engine, int events)
    {
        var buffer = new ArrayBufferWriter<byte>(32);
        var w      = new MessagePackWriter(buffer);
        w.WriteMapHeader(1);
        w.Write("n"); w.Write(1L);
        w.Flush();
        int template = engine.TemplatePool.Intern("evt {n}");
        for (int i = 0; i < events; i++)
            Assert.True(engine.TryWrite(new LogEventHeader
            {
                TimestampUtcTicks = DateTime.UtcNow.Ticks, Level = LogLevel.Information, MessageTemplatePoolIndex = template,
            }, buffer.WrittenSpan));
    }

    private sealed class Lines : ILogger<StorageEngine>
    {
        private readonly List<(string Line, Exception? Error)> _entries = [];
        public string[] Snapshot() { lock (_entries) return [.. _entries.Select(static e => e.Line)]; }
        public (string Line, Exception? Error)[] Entries() { lock (_entries) return [.. _entries]; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(MsLogLevel logLevel) => true;
        public void Log<TState>(MsLogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
                                Func<TState, Exception?, string> formatter)
        {
            string line = formatter(state, exception);
            lock (_entries) _entries.Add((line, exception));
        }
    }
}
