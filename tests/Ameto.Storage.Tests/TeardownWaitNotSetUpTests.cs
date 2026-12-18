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
        var engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);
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
        await engine.DisposeAsync().AsTask().WaitAsync(HangGuard);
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

    private static bool Fails(Type stateMachine, Type owner, ref int failed)
    {
        if (stateMachine.DeclaringType != owner || !stateMachine.Name.Contains("<DisposeCoreAsync>", StringComparison.Ordinal)) return false;
        Interlocked.Increment(ref failed);
        return true;
    }
}
