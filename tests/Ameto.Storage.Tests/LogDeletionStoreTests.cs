using Ameto.Core;
using Ameto.Testing;

namespace Ameto.Storage.Tests;

/// <summary>
/// The record of the deletions of log events by a filter: what the History of the page shows, and
/// what a restart goes on from. How far a deletion is is not a number kept beside its files — it is
/// how many of them are still listed.
/// </summary>
public sealed class LogDeletionStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-deletions-" + Guid.NewGuid().ToString("N"));
    private readonly LogDeletionStore _store;
    private static readonly DateTimeOffset At = new(2026, 12, 13, 14, 31, 0, TimeSpan.Zero);

    public LogDeletionStoreTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new LogDeletionStore(new ServerOptions { DataDirectory = _dir });
    }

    public void Dispose() => TestDataDirectory.Delete(_dir);

    private static HeldFile File(uint node, ulong segment, long matches) =>
        new(new SegmentKey(new NodeId(node), new SegmentId(segment)), Events: 1_000 + (uint)matches, MinTicks: At.UtcTicks - 500,
            MaxTicks: At.UtcTicks + (long)(segment % 1000), Bytes: 64_000 + matches, Matches: matches);

    [Fact]
    public void A_held_file_is_the_file_of_its_key_that_still_holds_what_it_held()
    {
        static SegmentInfo Seg(ulong id = 7, uint node = 1, uint events = 100, long min = 10, long max = 20, long bytes = 4_096) => new()
        {
            Id = new SegmentId(id), NodeId = new NodeId(node), FilePath = "x.seg", MinTimestampTicks = min, MaxTimestampTicks = max,
            EventCount = events, MinLevel = Ameto.Core.LogLevel.Information, CompressedBytes = bytes, UncompressedBytes = 3 * bytes,
        };

        var held = HeldFile.Of(Seg(), matches: 5);

        Assert.Equal(new HeldFile(new SegmentKey(new NodeId(1), new SegmentId(7)), Events: 100, MinTicks: 10, MaxTicks: 20, Bytes: 4_096, Matches: 5), held);
        Assert.True(held.Is(Seg()));
        Assert.True(held.Is(Seg().At("moved.seg")));   // the same file under another path
        Assert.False(held.Is(Seg(id: 8)));
        Assert.False(held.Is(Seg(node: 2)));
        Assert.False(held.Is(Seg(events: 99)));
        Assert.False(held.Is(Seg(min: 11)));
        Assert.False(held.Is(Seg(max: 21)));
        Assert.False(held.Is(Seg(bytes: 4_097)));
    }

    [Fact]
    public void A_database_nothing_was_deleted_from_lists_nothing()
    {
        Assert.Empty(_store.List());
        Assert.Empty(_store.Unfinished());
    }

    [Fact]
    public void A_deletion_is_as_far_as_the_files_it_still_lists()
    {
        // A number past the signed half, and a node that is not this one: both are kept as they are.
        HeldFile one = File(1, 7, 11), two = File(4_000_000_000, ulong.MaxValue - 3, 22), three = File(1, 9, 33);

        var begun = _store.Begin(At, "ruslan", "@service = 'gateway'", At.UtcTicks - 1_000, At.UtcTicks, allStored: false, 66, [one, two, three]);

        var expected = new LogDeletion(begun.Id, At, "ruslan", "@service = 'gateway'", At.UtcTicks - 1_000, At.UtcTicks, false, 66,
                                       FilesTotal: 3, FilesDone: 0, FilesLeft: 0, LogDeletionState.Running, FinishedAt: null);
        Assert.Equal(expected, begun);
        Assert.Equal(expected, Assert.Single(_store.List()));
        var unfinished = Assert.Single(_store.Unfinished());
        Assert.Equal(expected, unfinished.Deletion);
        Assert.Equal(new[] { one, three, two }.OrderBy(static f => f.Key.Id.Value), unfinished.Pending.OrderBy(static f => f.Key.Id.Value));
        Assert.Empty(unfinished.Left);

        // One written again, one that could not be.
        _store.FileDone(begun.Id, one.Key);
        _store.FileLeft(begun.Id, two.Key);
        var half = Assert.Single(_store.List());
        Assert.Equal((3, 1, 1, LogDeletionState.Running), (half.FilesTotal, half.FilesDone, half.FilesLeft, half.State));
        unfinished = Assert.Single(_store.Unfinished());
        Assert.Equal([three], unfinished.Pending);
        Assert.Equal([two], unfinished.Left);

        // The last one done: it has written again all it could, and still holds the one it could not.
        _store.FileDone(begun.Id, three.Key);
        var finished = At.AddMinutes(6);
        _store.SetState(begun.Id, LogDeletionState.Incomplete, finished);
        var incomplete = Assert.Single(_store.List());
        Assert.Equal((3, 2, 1, LogDeletionState.Incomplete, (DateTimeOffset?)finished),
                     (incomplete.FilesTotal, incomplete.FilesDone, incomplete.FilesLeft, incomplete.State, incomplete.FinishedAt));
        unfinished = Assert.Single(_store.Unfinished());
        Assert.Empty(unfinished.Pending);
        Assert.Equal([two], unfinished.Left);

        // That file gone: done, at the time it had finished.
        _store.SetState(begun.Id, LogDeletionState.Done, null);
        var done = Assert.Single(_store.List());
        Assert.Equal((3, 3, 0, LogDeletionState.Done, (DateTimeOffset?)finished),
                     (done.FilesTotal, done.FilesDone, done.FilesLeft, done.State, done.FinishedAt));
        Assert.Empty(_store.Unfinished());
    }

    [Fact]
    public void A_step_of_one_deletion_is_not_another_deletions()
    {
        var shared = File(1, 7, 5);
        var first  = _store.Begin(At, "a", "x = 1", 0, 10, false, 5, [shared]);
        var second = _store.Begin(At.AddMinutes(1), "b", "y = 2", 0, 10, true, 5, [shared, File(1, 8, 2)]);

        _store.FileDone(second.Id, shared.Key);
        _store.FileLeft(first.Id, File(1, 8, 2).Key);   // not a file of the first: nothing to mark

        var unfinished = _store.Unfinished();
        Assert.Equal([first.Id, second.Id], unfinished.Select(static u => u.Deletion.Id));   // oldest first
        Assert.Equal([shared], unfinished[0].Pending);
        Assert.Empty(unfinished[0].Left);
        Assert.Equal([File(1, 8, 2)], unfinished[1].Pending);

        // One stopped: its files are let go, the other's are not.
        _store.SetState(first.Id, LogDeletionState.Stopped, At.AddHours(1));
        var only = Assert.Single(_store.Unfinished());
        Assert.Equal(second.Id, only.Deletion.Id);
        Assert.Equal([File(1, 8, 2)], only.Pending);
    }

    [Fact]
    public void The_history_is_newest_first_and_as_long_as_asked()
    {
        for (int i = 0; i < 5; i++)
            _store.Begin(At.AddMinutes(i), "u" + i, "n = " + i, 0, 1, allStored: i % 2 == 0, events: i, []);

        var all = _store.List();
        Assert.Equal(["u4", "u3", "u2", "u1", "u0"], all.Select(static d => d.User));
        Assert.Equal([true, false, true, false, true], all.Select(static d => d.AllStored));
        Assert.Equal(["u4", "u3"], _store.List(2).Select(static d => d.User));

        // Kept by another object of the store, as after a restart.
        var again = new LogDeletionStore(new ServerOptions { DataDirectory = _dir });
        Assert.Equal(all, again.List());
    }
}
