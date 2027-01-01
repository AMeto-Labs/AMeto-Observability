using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using EventId = Microsoft.Extensions.Logging.EventId;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>The work on the segment files goes on by itself: nobody calls for it.</summary>
public sealed class TraceFilesWorkerTests : IAsyncLifetime
{
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(5), HangGuard = TimeSpan.FromSeconds(60);

    private readonly string _dir = Directory.CreateTempSubdirectory("ameto-trace-worker-").FullName;
    private readonly ManualTimeProvider _clock  = new();
    private readonly Errors             _errors = new();
    private readonly RandomSpans        _random = new(1);
    private readonly List<SpanRecord>   _sent   = [];
    private TraceStorageEngine _engine;
    private TraceFilesWorker?  _worker;

    public TraceFilesWorkerTests()
    {
        _clock.Advance(TimeSpan.FromHours(12));
        _engine = Engine();
        _engine.LoadColdSegments();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_worker is not null) await _worker.StopAsync(CancellationToken.None);
        await _engine.DisposeAsync();
        TestDataDirectory.Delete(_dir);
    }

    private sealed class Errors : ILogger<TraceFilesWorker>
    {
        public readonly List<string> Said = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? fault, Func<TState, Exception?, string> format)
        {
            if (level >= LogLevel.Error) lock (Said) Said.Add(format(state, fault));
        }
    }

    private TraceStorageEngine Engine() => new(_dir, NullLogger<TraceStorageEngine>.Instance, null, null, null, _clock) { };

    /// <summary>A file of its own.</summary>
    private void Flush()
    {
        var spans = _random.Next(5, _clock.GetUtcNow().ToUnixTimeMilliseconds() * 1_000_000 - 3_600_000_000_000, 60);
        _engine.WriteSpans([.. spans.Select(static s => new SpanIngestItem
        {
            TraceId = s.TraceId, SpanId = s.SpanId, ParentSpanId = s.ParentSpanId, StartTimeUnixNano = s.StartTimeUnixNano, DurationNanos = s.DurationNanos, Name = s.Name,
            ServiceName = s.ServiceName, Kind = s.Kind, Status = s.Status, HttpStatusCode = s.HttpStatusCode, AttributesBytes = s.AttributesBytes.ToArray(),
            MoreBytes = s.MoreBytes.ToArray(),
        })]);
        _engine.FlushHotTier();
        _sent.AddRange(spans);
    }

    private async Task WorkAsync()
    {
        _worker = new TraceFilesWorker(_engine, _errors) { Round = Soon, Soonest = Soon };
        await _worker.StartAsync(CancellationToken.None);
    }

    private static void Until(Func<bool> done) => Assert.True(SpinWait.SpinUntil(done, HangGuard));

    private long Spans() => _engine.GetStoreStats().Spans;

    [Fact]
    public async Task Files_are_found_at_a_start_and_merged_as_they_come()
    {
        for (int i = 0; i < 3; i++) Flush();
        await _engine.DisposeAsync();
        _engine = Engine();
        Assert.Equal(QueryAvailability.Loading, _engine.Availability);

        await WorkAsync();
        Until(() => _engine.Availability == QueryAvailability.Available);
        Assert.Equal((3, _sent.Count), (_engine.ColdSegmentCountForTest, Spans()));

        for (int i = 0; i < 3; i++) Flush();
        Until(() => _engine.ColdSegmentCountForTest < 4);
        Assert.Equal(_sent.Count, Spans());
        Assert.Empty(_errors.Said);
    }

    [Fact]
    public async Task A_file_that_did_not_open_is_asked_for_again_when_it_is_due()
    {
        for (int i = 0; i < 2; i++) Flush();
        string held = _engine.ColdSegmentsForTest[0].FilePath;
        await _engine.DisposeAsync();
        _engine = Engine();
        bool opens = false;
        int  asked = 0;
        _engine.StoreForTest.Soon     = TimeSpan.Zero;
        _engine.StoreForTest.OpenFile = path =>
        {
            if (path != held) return SpanSegment.Open(path);
            Interlocked.Increment(ref asked);
            return Volatile.Read(ref opens) ? SpanSegment.Open(path) : throw new IOException("in use");
        };
        await WorkAsync();
        Until(() => _engine.Availability == QueryAvailability.Degraded);
        int atStart = asked;
        Volatile.Write(ref opens, true);
        await Task.Delay(Soon * 10);
        Assert.Equal(atStart, asked);                                  // it is not due yet

        _clock.Advance(_engine.NextRetryIn!.Value);
        Until(() => _engine.Availability == QueryAvailability.Available);
        Assert.Equal(_sent.Count, Spans());
        Assert.Empty(_errors.Said);
    }

    /// <summary>Between two rounds what was refused is asked for when it is due: not in a loop when that is now, or was long ago.</summary>
    [Fact]
    public async Task The_next_look_is_when_something_is_due_and_neither_at_once_nor_late()
    {
        Flush();
        string held = _engine.ColdSegmentsForTest[0].FilePath;
        await _engine.DisposeAsync();
        _engine = Engine();
        _engine.StoreForTest.Soon     = TimeSpan.Zero;
        _engine.StoreForTest.OpenFile = path => path != held ? SpanSegment.Open(path) : throw new IOException("in use");
        using var worker = new TraceFilesWorker(_engine, _errors);
        TimeSpan round = TimeSpan.FromMinutes(1), soonest = TimeSpan.FromSeconds(10);
        Assert.Equal((round, soonest), (worker.Round, worker.Soonest));
        Assert.Equal(round, worker.Pause());                           // nothing is due

        _engine.LoadColdSegments();
        var due = _engine.NextRetryIn!.Value;
        Assert.InRange(due, soonest, round);
        Assert.Equal(due, worker.Pause());
        _clock.Advance(due - TimeSpan.FromSeconds(1));                 // in a second
        Assert.Equal((TimeSpan.FromSeconds(1), soonest), (_engine.NextRetryIn!.Value, worker.Pause()));
        _clock.Advance(TimeSpan.FromSeconds(31));                      // half a minute ago
        Assert.Equal((TimeSpan.FromSeconds(-30), soonest), (_engine.NextRetryIn!.Value, worker.Pause()));

        for (int i = 0; i < 2; i++)
        {
            _engine.RetryColdSegments();                               // in vain: twice as long until the next
            due += due;
            Assert.Equal(due, _engine.NextRetryIn!.Value);
            Assert.Equal(due, worker.Pause());
            _clock.Advance(due);
        }
        _engine.RetryColdSegments();
        Assert.True(_engine.NextRetryIn > round);
        Assert.Equal(round, worker.Pause());
    }

    /// <summary>What fails every time is said every time and keeps nothing else from its turn.</summary>
    [Fact]
    public async Task A_failure_ends_neither_the_work_nor_the_round()
    {
        for (int i = 0; i < 5; i++) Flush();
        string held = _engine.ColdSegmentsForTest[0].FilePath;
        await _engine.DisposeAsync();
        _engine = Engine();
        var  store   = _engine.StoreForTest;
        bool loaded  = false, merging = false;
        store.Soon     = TimeSpan.Zero;
        store.OpenFile = path => path != held || loaded ? SpanSegment.Open(path) : throw new IOException("in use");
        _engine.LoadColdSegments();
        Assert.Equal(4, _engine.ColdSegmentCountForTest);

        // From here on a file that opens is not taken in, and a merged one is.
        loaded = true;
        store.MergedForTest   = () => merging = true;
        store.ChangingForTest = () => { if (merging) merging = false; else throw new InvalidOperationException("not this one"); };
        _clock.Advance(TimeSpan.FromDays(2));                          // due, and the day of the files is over
        await WorkAsync();
        Until(() => { lock (_errors.Said) return _errors.Said.Count >= 3; });
        Assert.All(_errors.Said.ToArray(), static line => Assert.Contains("asking again for files that were refused", line));

        store.ChangingForTest = null;
        Until(() => _engine.ColdSegmentCountForTest == 1);
        Assert.Equal((_sent.Count, QueryAvailability.Available), (Spans(), _engine.Availability));
    }

    /// <summary>There may be twenty thousand files of an earlier version, and each is a rename. A stop waits for the one under way: at a start, and when renames that were refused are asked for again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_does_not_wait_until_all_earlier_files_are_set_aside(bool isAgain)
    {
        await _engine.DisposeAsync();
        for (int i = 0; i < 20; i++) File.WriteAllBytes(Path.Combine(_dir, $"spans-{i}-{i + 1}-100-ab12cd34.trc"), [0x43, 0x54, 0x44, 0x52, 3, 0, .. new byte[100]]);
        _engine = Engine();
        using ManualResetEventSlim moving = new(), stopping = new();
        int moved = 0;
        if (isAgain)
        {
            _engine.StoreForTest.MoveFile = static (_, _) => throw new IOException("in use");
            _engine.LoadColdSegments();
            _clock.Advance(TimeSpan.FromMinutes(1));
        }
        _engine.StoreForTest.MoveFile = (from, to) =>
        {
            moving.Set();
            Assert.True(stopping.Wait(HangGuard));
            Interlocked.Increment(ref moved);
            File.Move(from, to);
        };
        await WorkAsync();
        Assert.True(moving.Wait(HangGuard));
        var stop = _worker!.StopAsync(CancellationToken.None);
        stopping.Set();
        await stop.WaitAsync(HangGuard);
        Assert.Equal((1, 1), (moved, Directory.GetFiles(_dir, "*.trc.old").Length));
        Assert.Empty(_errors.Said);
    }

    [Fact]
    public async Task A_stop_does_not_wait_for_a_merge_to_come_to_its_end()
    {
        for (int i = 0; i < 4; i++) Flush();
        using ManualResetEventSlim merging = new(), stopping = new();
        _engine._inCompactionRunForTest = () =>
        {
            merging.Set();
            Assert.True(stopping.Wait(HangGuard));
        };
        await WorkAsync();
        Assert.True(merging.Wait(HangGuard));
        var stop = _worker!.StopAsync(CancellationToken.None);
        stopping.Set();
        await stop.WaitAsync(HangGuard);
        Assert.Equal((4, _sent.Count), (_engine.ColdSegmentCountForTest, Spans()));
        Assert.Empty(_errors.Said);
    }
}
