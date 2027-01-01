using System.Buffers;
using MessagePack;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Testing;
using LogLevel = Ameto.Core.LogLevel;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// THE LOG FILES OF BEFORE THE FORMAT CHANGED ARE WRITTEN AGAIN. A start after an upgrade sets them
/// aside as <c>.seg.old</c>, unread (<see cref="OldFormatSegmentsAtUpgradeTests"/>); a pass of the
/// migration (<see cref="StorageEngine.MigrateOldFormatOnceAsync(Func{bool}?, CancellationToken)"/>)
/// writes one of them in the format this build reads, under the node and the id it had, and its
/// events are served again. The old file is kept beside it as <c>.seg.migrated</c> for some days.
///
/// <para>The files here are written by <see cref="OldFormatSegmentFile"/>, in the layout the earlier
/// releases wrote, and set aside by the engine's own scan.</para>
/// </summary>
public sealed class OldFormatMigrationTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private static readonly uint     Node    = NodeId.Local.Value;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-migrate-" + Guid.NewGuid().ToString("N"));

    /// <summary>An hour back: inside every term, whatever the day the test runs on.</summary>
    private readonly long _base = DateTime.UtcNow.Ticks - TimeSpan.TicksPerHour;

    private string SegDir => Path.Combine(_dir, "segments");
    private string WalDir => Path.Combine(_dir, "wal");

    public OldFormatMigrationTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => TestDataDirectory.Delete(_dir);

    // ── One file ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task A_file_of_each_older_format_is_written_again_and_served_under_the_name_it_had(int version)
    {
        var    rows   = Rows(0, 150, service: n => n % 4 == 0 ? null : "checkout", level: LogLevel.Error);
        string file   = OldFormatSegmentFile.Write(SegDir, (ushort)version, Node, 5, rows);
        byte[] before = File.ReadAllBytes(file);

        await using (var engine = await StartAsync())
        {
            Assert.Empty(engine.ListSegments());
            Assert.True(File.Exists(file + ".old"));
            Assert.Equal("waiting", (await SettleOnlyAsync(engine)).State);

            var pass = await PassAsync(engine);
            Assert.Equal((1, 150L, 0L, 0, 0, false), (pass.Migrated, pass.Events, pass.LeftOut, pass.Waiting, pass.Left, pass.PutOff));

            var seg = Assert.Single(engine.ListSegments());
            Assert.Equal(new SegmentKey(new NodeId(Node), new SegmentId(5)), SegmentKey.Of(seg));
            Assert.Equal(file, seg.FilePath);
            Assert.Equal(150u, seg.EventCount);
            Assert.NotNull(SegmentCountsSummary.Read(seg.FilePath, seg));   // with its counts, as a flush writes them
            Assert.Equal((rows[0].Ticks, rows[^1].Ticks), (seg.MinTimestampTicks, seg.MaxTimestampTicks));
            Assert.Equal(rows.Select(Stored.Of), Served(engine));

            // The old file is kept, byte for byte, under the name of a copy; nothing else is left behind.
            Assert.False(File.Exists(file + ".old"));
            Assert.Equal(before, File.ReadAllBytes(file + ".migrated"));
            Assert.Empty(Directory.GetFiles(SegDir, "*.tmp"));

            var state = engine.OldFormatMigration;
            Assert.Equal(("idle", 0, 1L, 150L, 0L), (state.State, state.WaitingFiles, state.MigratedFiles, state.MigratedEvents, state.LeftOutEvents));
        }

        // The next start reads the new file like any segment, and finds nothing to write.
        await using (var engine = await StartAsync())
        {
            Assert.Equal(rows.Select(Stored.Of), Served(engine));
            var pass = await PassAsync(engine);
            Assert.Equal((0, 0, 0, false), (pass.Migrated, pass.Settled, pass.Waiting, pass.PutOff));
            Assert.Equal(before, File.ReadAllBytes(file + ".migrated"));
        }
    }

    [Fact]
    public async Task The_newest_file_goes_first_and_a_pass_writes_one()
    {
        // Numbered against their age: the order is by the events, not by the names.
        OldFormatSegmentFile.Write(SegDir, 7, Node, 3, Rows(200, 20));   // the newest
        OldFormatSegmentFile.Write(SegDir, 7, Node, 4, Rows(100, 20));
        OldFormatSegmentFile.Write(SegDir, 6, Node, 5, Rows(0, 20));     // the oldest

        var log = new Entries();
        await using var engine = await StartAsync(log);

        var order = new List<ulong>();
        for (int waiting = 2; waiting >= 0; waiting--)
        {
            var pass = await PassAsync(engine);
            Assert.Equal((1, 20L, waiting), (pass.Migrated, pass.Events, pass.Waiting));
            var state = engine.OldFormatMigration;
            Assert.Equal(
                (waiting, Directory.GetFiles(SegDir, "*.seg.old").Sum(static f => new FileInfo(f).Length)),
                (state.WaitingFiles, state.WaitingBytes));
            order.Add(engine.ListSegments().Select(static s => s.Id.Value).Except(order).Single());
        }
        Assert.Equal([3UL, 4UL, 5UL], order);

        var idle = await PassAsync(engine);
        Assert.Equal((0, 0, false), (idle.Migrated, idle.Waiting, idle.PutOff));
        Assert.Equal(60, Served(engine).Count);

        // Said once when it begins and once when it is done, and nothing above Information but the scan's one line.
        Assert.Single(log.Snapshot(), static e => e.Message.StartsWith("Log migration: 3 log segment file(s)", StringComparison.Ordinal));
        var done = Assert.Single(log.Snapshot(), static e => e.Message.StartsWith("Log migration: done.", StringComparison.Ordinal));
        Assert.Contains("3 file(s), 60 event(s)", done.Message);
        Assert.Single(log.Snapshot(), static e => e.Level >= MsLogLevel.Warning);
    }

    [Fact]
    public async Task A_replica_of_another_node_keeps_its_node_and_its_name()
    {
        var    rows = Rows(0, 40);
        string file = OldFormatSegmentFile.Write(SegDir, 7, node: 7, id: 12, rows, replica: true);
        Assert.Equal("7-12.seg", Path.GetFileName(file));

        await using var engine = await StartAsync();
        Assert.Equal(1, (await PassAsync(engine)).Migrated);

        var seg = Assert.Single(engine.ListSegments());
        Assert.Equal((7u, 12UL, file), (seg.NodeId.Value, seg.Id.Value, seg.FilePath));
        Assert.Equal(rows.Select(Stored.Of), Served(engine));
        Assert.True(File.Exists(file + ".migrated"));
    }

    /// <summary>
    /// Two nodes hold the same old file — one wrote it, the other keeps its replica — and each
    /// writes its own again. Where a node's copy arrives at the other before that one's turn,
    /// the file there is a copy of events already served: put away, never written a second time.
    /// </summary>
    [Fact]
    public async Task A_segment_a_peer_sends_under_the_key_of_a_waiting_file_makes_that_file_a_copy()
    {
        var rows = Rows(0, 40);

        // The peer: it has written the file again.
        string peerDir = Path.Combine(_dir, "peer");
        string sent;
        {
            string theirs = OldFormatSegmentFile.Write(Path.Combine(peerDir, "segments"), 7, node: 7, id: 12, rows, replica: true);
            await using var peer = await StartAsync(dir: peerDir);
            Assert.Equal(1, (await PassAsync(peer)).Migrated);
            sent = Path.Combine(_dir, "sent.seg");
            File.Copy(theirs, sent);
        }

        string file = OldFormatSegmentFile.Write(SegDir, 7, node: 7, id: 12, rows, replica: true);
        await using var engine = await StartAsync();
        Assert.Equal(SegmentImportOutcome.Registered, engine.ImportSegment(sent, file));

        var pass = await PassAsync(engine);
        Assert.Equal((0, 1, 0), (pass.Migrated, pass.Settled, pass.Waiting));
        Assert.Equal(rows.Select(Stored.Of), Served(engine));   // once
        Assert.True(File.Exists(file + ".migrated"));
        Assert.False(File.Exists(file + ".old"));
    }

    // ── What was asked of the events meanwhile ───────────────────────────────

    [Fact]
    public async Task The_deletions_by_a_filter_are_asked_of_the_rows_and_a_stopped_one_is_not()
    {
        var rows = Rows(0, 100, service: static n => n % 2 == 0 ? "pay" : "cart");
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, rows);

        await using var engine = await StartAsync(deletions: true, compiler: new Compiler());
        var store = engine.DeletionStore!;
        // One that ran to its end, one still running, and one that was stopped: its filter is asked of nothing.
        var done = store.Begin(DateTimeOffset.UtcNow, "admin", "service:pay", rows[20].Ticks, rows[39].Ticks, false, 10, []);
        store.SetState(done.Id, LogDeletionState.Done, DateTimeOffset.UtcNow);
        store.Begin(DateTimeOffset.UtcNow, "admin", "service:cart", rows[60].Ticks, rows[69].Ticks, false, 5, []);
        var stopped = store.Begin(DateTimeOffset.UtcNow, "admin", "service:cart", rows[0].Ticks, rows[99].Ticks, true, 50, []);
        store.SetState(stopped.Id, LogDeletionState.Stopped, DateTimeOffset.UtcNow);

        var pass = await PassAsync(engine);
        Assert.Equal((1, 85L, 15L), (pass.Migrated, pass.Events, pass.LeftOut));

        var kept = rows.Where((r, n) => !(n is >= 20 and <= 39 && r.Service == "pay") && !(n is >= 60 and <= 69 && r.Service == "cart"));
        Assert.Equal(kept.Select(Stored.Of), Served(engine));
        Assert.Equal(15, engine.OldFormatMigration.LeftOutEvents);
    }

    [Fact]
    public async Task A_file_whose_every_event_was_deleted_is_put_away_and_nothing_of_it_is_served()
    {
        var    rows = Rows(0, 30, service: static _ => "pay");
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, rows);

        await using var engine = await StartAsync(deletions: true, compiler: new Compiler());
        engine.DeletionStore!.Begin(DateTimeOffset.UtcNow, "admin", "service:pay", rows[0].Ticks, rows[^1].Ticks, false, 30, []);

        var pass = await PassAsync(engine);
        Assert.Equal((1, 0L, 30L, 0), (pass.Migrated, pass.Events, pass.LeftOut, pass.Waiting));
        Assert.Empty(engine.ListSegments());
        Assert.False(File.Exists(file));
        Assert.True(File.Exists(file + ".migrated"));
        Assert.Empty(Directory.GetFiles(SegDir, "*.tmp"));
        Assert.Equal(0, (await PassAsync(engine)).Waiting);
    }

    /// <summary>
    /// A deletion whose filter cannot be read holds the files of its range — written without it,
    /// events that were asked to be removed would be served — and no other file.
    /// </summary>
    [Fact]
    public async Task A_deletion_whose_filter_cannot_be_read_holds_the_files_of_its_range_and_no_other()
    {
        var    inRange  = Rows(100, 20);
        string held     = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, inRange);       // the newer: taken first
        string free     = OldFormatSegmentFile.Write(SegDir, 7, Node, 6, Rows(0, 20));

        var log = new Entries();
        await using var engine = await StartAsync(log, deletions: true, compiler: new Compiler());
        // Done, as a deletion is whose filter was read when it ran: a running one would be stopped by the
        // start that cannot read it, and a stopped one asks nothing of a file.
        var unread = engine.DeletionStore!.Begin(DateTimeOffset.UtcNow, "admin", "not a filter", inRange[5].Ticks, inRange[6].Ticks, false, 2, []);
        engine.DeletionStore.SetState(unread.Id, LogDeletionState.Done, DateTimeOffset.UtcNow);

        var first = await PassAsync(engine);
        Assert.Equal((0, 2, false, "a deletion whose filter cannot be read"), (first.Migrated, first.Waiting, first.PutOff, first.WaitsFor));

        var second = await PassAsync(engine);
        Assert.Equal((1, 20L, 1), (second.Migrated, second.Events, second.Waiting));
        Assert.Equal(free, Assert.Single(engine.ListSegments()).FilePath);

        // The held one is passed over for a while, and stays as it was.
        var third = await PassAsync(engine);
        Assert.Equal((0, 1, true, "a deletion whose filter cannot be read"), (third.Migrated, third.Waiting, third.PutOff, third.WaitsFor));
        Assert.True(File.Exists(held + ".old"));
        Assert.Equal("waiting", engine.OldFormatMigration.State);

        // And taken again once that while has passed: said once, however many times it is met.
        engine.MigrationRetryAfter = TimeSpan.Zero;
        await PassAsync(engine);
        var again = await PassAsync(engine);
        Assert.Equal((0, 1), (again.Migrated, again.Waiting));
        Assert.Single(log.Snapshot(), static e => e.Level == MsLogLevel.Warning && e.Message.Contains("deletion", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_anything_to_read_a_filter_with_a_file_in_the_range_of_a_deletion_waits()
    {
        var    rows = Rows(0, 20);
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, rows);

        await using var engine = await StartAsync(deletions: true, compiler: null);
        engine.DeletionStore!.Begin(DateTimeOffset.UtcNow, "admin", "service:pay", rows[0].Ticks, rows[1].Ticks, false, 1, []);

        var pass = await PassAsync(engine);
        Assert.Equal((0, 1, "a deletion whose filter cannot be read"), (pass.Migrated, pass.Waiting, pass.WaitsFor));
        Assert.Empty(engine.ListSegments());
        Assert.True(File.Exists(file + ".old"));
    }

    [Fact]
    public async Task A_file_waits_while_a_deletion_is_being_previewed()
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        await using var engine = await StartAsync(deletions: true, compiler: new Compiler());

        var preview = await engine.HoldForPreviewAsync(new Nothing(), DateTimeOffset.MinValue, DateTimeOffset.MaxValue);
        Assert.NotNull(preview);
        var held = await PassAsync(engine);
        Assert.Equal((0, true, "a deletion being previewed"), (held.Migrated, held.PutOff, held.WaitsFor));

        engine.ReleasePreview(preview.Value.Token);
        Assert.Equal(1, (await PassAsync(engine)).Migrated);
    }

    [Fact]
    public async Task A_text_longer_than_its_limit_is_cut_as_the_door_cuts_one()
    {
        const int limit = 8 * 1024;
        byte[] longException  = ExceptionOf(3 * limit);
        byte[] shortException = ExceptionOf(limit / 2);
        string longTemplate   = "evt {n} " + new string('m', 2 * limit);
        var rows = new List<OldRow>
        {
            Row(0),
            Row(1, level: LogLevel.Error) with { Exception = longException },
            Row(2) with { Template = longTemplate },
            Row(3, level: LogLevel.Error) with { Exception = shortException },
        };
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, rows);

        await using var engine = await StartAsync(maxTextBytes: limit);
        var pass = await PassAsync(engine);
        Assert.Equal((1, 4L), (pass.Migrated, pass.Events));

        var served = Served(engine);
        Assert.Equal(Stored.Of(rows[0]), served[0]);
        Assert.Equal(Stored.Of(rows[3]), served[3]);
        Assert.Equal(Stored.Of(rows[1] with { Exception = CutTo(longException, limit) }), served[1]);
        Assert.Equal(Stored.Of(rows[2] with { Template = EventTextCut.CutMessage(longTemplate, limit) }), served[2]);
        Assert.Contains("limit Ingestion.MaxEventExceptionBytes]", System.Text.Encoding.UTF8.GetString(Convert.FromHexString(served[1].Exception)));
        Assert.EndsWith("limit Ingestion.MaxEventMessageBytes]", served[2].Template);
    }

    // ── A file that cannot be written again ──────────────────────────────────

    [Fact]
    public async Task A_damaged_file_is_left_as_it_is_and_said_once_and_the_others_go_on()
    {
        // The second block of the newer file ends short.
        string damaged = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(100, 100), rowsPerBlock: 40,
                                                    block: static (n, bytes) => n == 1 ? bytes[..(bytes.Length / 2)] : bytes);
        string whole   = OldFormatSegmentFile.Write(SegDir, 7, Node, 6, Rows(0, 20));
        byte[] before  = File.ReadAllBytes(damaged);

        var log = new Entries();
        await using var engine = await StartAsync(log);
        int slots = engine.FlushConcurrencyForTest.CurrentCount;

        var first = await PassAsync(engine);
        Assert.Equal((0, 1, 1, false), (first.Migrated, first.Waiting, first.Left, first.PutOff));
        Assert.Equal(slots, engine.FlushConcurrencyForTest.CurrentCount);   // the slot of the rewrite that failed is given back
        Assert.Empty(engine.ListSegments());
        Assert.Equal(before, File.ReadAllBytes(damaged + ".old"));
        Assert.Empty(Directory.GetFiles(SegDir, "*.tmp"));

        var second = await PassAsync(engine);
        Assert.Equal((1, 0, 1), (second.Migrated, second.Waiting, second.Left));
        Assert.Equal(whole, Assert.Single(engine.ListSegments()).FilePath);

        var third = await PassAsync(engine);
        Assert.Equal((0, 0, 1, false), (third.Migrated, third.Waiting, third.Left, third.PutOff));
        Assert.Equal(1, engine.OldFormatMigration.LeftFiles);

        var said = Assert.Single(log.Snapshot(), static e => e.Level >= MsLogLevel.Warning && e.Message.StartsWith("Log migration", StringComparison.Ordinal));
        Assert.Contains("cannot be read as the format it names", said.Message);
        Assert.Contains("1 file(s) could not be written again", Assert.Single(log.Snapshot(), static e => e.Message.StartsWith("Log migration: done.", StringComparison.Ordinal)).Message);
    }

    [Fact]
    public async Task A_file_whose_block_is_larger_than_the_host_reads_at_once_is_left_and_is_not_called_damaged()
    {
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 100));

        var log = new Entries();
        await using var engine = await StartAsync(log, arm: static e => e._migrationMostBlockBytes = 1000);

        var pass = await PassAsync(engine);
        Assert.Equal((0, 0, 1), (pass.Migrated, pass.Waiting, pass.Left));
        Assert.True(File.Exists(file + ".old"));
        var said = Assert.Single(log.Snapshot(), static e => e.Level >= MsLogLevel.Warning && e.Message.StartsWith("Log migration", StringComparison.Ordinal));
        Assert.Contains("larger than this host reads at once", said.Message);

        // A start on a host that reads it writes it: nothing was decided for good.
        await engine.DisposeAsync();
        await using var larger = await StartAsync();
        Assert.Equal(1, (await PassAsync(larger)).Migrated);
    }

    /// <summary>
    /// What this host reads at once is half of what a merge may hold of its sources: a block is held
    /// whole, and its packed bytes beside it while it is unpacked.
    /// </summary>
    [Fact]
    public async Task A_block_is_held_to_half_of_what_a_merge_may_hold_of_its_sources()
    {
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 100));

        var log = new Entries();
        await using var engine = await StartAsync(log, arm: static e => e._mergeSourcesBudgetBytes = 2000);

        var pass = await PassAsync(engine);
        Assert.Equal((0, 0, 1), (pass.Migrated, pass.Waiting, pass.Left));
        Assert.True(File.Exists(file + ".old"));
        var said = Assert.Single(log.Snapshot(), static e => e.Level >= MsLogLevel.Warning && e.Message.StartsWith("Log migration", StringComparison.Ordinal));
        Assert.Contains("larger than this host reads at once", said.Message);
    }

    /// <summary>
    /// The rewrite asks of no row whether a segment takes it, because every row of an old file does:
    /// it lay in one block, the reader opens no block larger than the releases that wrote these files
    /// made, and a row of that size — with what a segment adds to each row — is within what a page
    /// may be staged at. Should either figure move past the other, the rewrite needs that question.
    /// </summary>
    [Fact]
    public void A_row_of_an_older_file_is_never_larger_than_a_segment_takes() =>
        Assert.True(OldFormatSegmentSource.MostAnyBlockBytes + SegmentWriter.FixedRowCostBytes <= SegmentWriter.MaxRowBytes);

    /// <summary>
    /// Memory holds a file back only when the reading is of this process against its own ceiling,
    /// and at the target or over it: the memory of a whole host is other tenants' too.
    /// </summary>
    [Theory]
    [InlineData(85, true, 85, true)]     // at the target
    [InlineData(84, true, 85, false)]    // under it
    [InlineData(100, true, 85, true)]
    [InlineData(99, false, 85, false)]   // the whole host's: not waited for
    public void Memory_holds_a_file_back_only_by_this_process_s_own_ceiling(int percent, bool scoped, int target, bool tight) =>
        Assert.Equal(tight, StorageEngine.MemoryIsTightAt(percent, scoped, target));

    [Theory]
    [InlineData(false)]   // another number
    [InlineData(true)]    // another node
    public async Task A_file_named_after_another_segment_than_its_header_names_is_left_as_it_is(bool node)
    {
        string file  = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        string named = node ? $"{Node + 7}-5-" : $"{Node}-9-";
        string other = Path.Combine(SegDir, Path.GetFileName(file).Replace($"{Node}-5-", named, StringComparison.Ordinal));
        File.Move(file, other);

        var log = new Entries();
        await using var engine = await StartAsync(log);
        var pass = await PassAsync(engine);
        Assert.Equal((0, 0, 1), (pass.Migrated, pass.Waiting, pass.Left));
        Assert.Empty(engine.ListSegments());
        Assert.True(File.Exists(other + ".old"));
        Assert.Contains("named after another segment", Assert.Single(log.Snapshot(), static e => e.Message.StartsWith("Log migration", StringComparison.Ordinal)).Message);
    }

    [Fact]
    public async Task A_failure_of_the_moment_is_tried_again_and_after_a_few_tries_the_file_is_left_until_the_next_start()
    {
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));

        var log = new Entries();
        await using var engine = await StartAsync(log, arm: static e =>
        {
            e.MigrationRetryAfter   = TimeSpan.Zero;
            e.MigrationStrikes      = 3;
            e._beforeMigrationWrite = static _ => throw new IOException("the disk said no");
        });

        for (int tries = 1; tries <= 2; tries++)
        {
            var pass = await PassAsync(engine);
            Assert.Equal((0, 1, 0, false, "a failure of the moment"), (pass.Migrated, pass.Waiting, pass.Left, pass.PutOff, pass.WaitsFor));   // the file's own: no pass is put off
        }
        Assert.DoesNotContain(log.Snapshot(), static e => e.Level >= MsLogLevel.Warning && e.Message.StartsWith("Log migration", StringComparison.Ordinal));

        var last = await PassAsync(engine);
        Assert.Equal((0, 0, 1), (last.Migrated, last.Waiting, last.Left));
        Assert.Contains("in 3 tries", Assert.Single(log.Snapshot(), static e => e.Level >= MsLogLevel.Warning && e.Message.StartsWith("Log migration", StringComparison.Ordinal)).Message);
        Assert.True(File.Exists(file + ".old"));

        // The store is as it was: nothing of this puts it out of order.
        Assert.Equal(QueryAvailability.Available, engine.Availability);

        // One that worked in between is no longer counted against it.
        engine._beforeMigrationWrite = null;
        await engine.DisposeAsync();
        await using var next = await StartAsync();
        Assert.Equal(1, (await PassAsync(next)).Migrated);
    }

    // ── A stop in the middle ─────────────────────────────────────────────────

    [Fact]
    public async Task A_stop_before_the_new_file_is_moved_leaves_the_old_one_to_be_written_at_the_next_start()
    {
        var    rows = Rows(0, 50);
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, rows);

        await using (var engine = await StartAsync(arm: static e => e._beforeMigrationCommit = static _ => throw new Stop()))
        {
            await Assert.ThrowsAsync<Stop>(() => PassAsync(engine));
            Assert.Empty(engine.ListSegments());
            Assert.True(File.Exists(file + ".tmp"));
            Assert.True(File.Exists(file + ".old"));
            Assert.Equal("waiting", engine.OldFormatMigration.State);   // and not "working" for good
        }

        await using var next = await StartAsync();
        Assert.Empty(Directory.GetFiles(SegDir, "*.tmp"));
        Assert.Empty(next.ListSegments());
        Assert.Equal(1, (await PassAsync(next)).Migrated);
        Assert.Equal(rows.Select(Stored.Of), Served(next));
    }

    [Fact]
    public async Task A_stop_after_the_new_file_is_moved_leaves_a_copy_to_put_away_and_its_events_are_served_once()
    {
        var    rows = Rows(0, 50);
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, rows);

        await using (var engine = await StartAsync(arm: static e => e._afterMigrationCommit = static _ => throw new Stop()))
        {
            await Assert.ThrowsAsync<Stop>(() => PassAsync(engine));
            Assert.True(File.Exists(file));
            Assert.True(File.Exists(file + ".old"));
        }

        await using var next = await StartAsync();
        Assert.Equal(file, Assert.Single(next.ListSegments()).FilePath);

        var pass = await PassAsync(next);
        Assert.Equal((0, 1, 0), (pass.Migrated, pass.Settled, pass.Waiting));
        Assert.False(File.Exists(file + ".old"));
        Assert.True(File.Exists(file + ".migrated"));
        Assert.Equal(rows.Select(Stored.Of), Served(next));
    }

    /// <summary>
    /// Between the move and the rename the new file and the old one both stand under one key. Merged
    /// into another file then, nothing would say the old file's events are served, and the next pass
    /// would write them again. So the new file stays under its key until the old one is put away.
    /// </summary>
    [Fact]
    public async Task A_segment_whose_old_file_is_not_put_away_yet_is_not_merged_and_is_once_it_is()
    {
        long sealedBucket = MergeBucketGrid.SealedBucketStart(LogLevel.Information) + 2 * TimeSpan.TicksPerHour;
        var    rows = Rows(0, 50, from: sealedBucket);
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, rows);

        await using (var engine = await StartAsync(arm: static e => e._afterMigrationCommit = static _ => throw new Stop()))
            await Assert.ThrowsAsync<Stop>(() => PassAsync(engine));

        await using var next = await StartAsync();
        var key = new SegmentKey(new NodeId(Node), new SegmentId(5));
        for (int flush = 0; flush < 2; flush++)
        {
            // As many events as the old file has, in the two: the planner makes no run of files too unlike in size.
            for (int i = 0; i < 25; i++)
                Assert.True(next.TryWrite(new LogEventHeader
                {
                    Id                       = new Ameto.Core.EventId(0u, (uint)(1000 + flush * 25 + i)).RawValue,
                    TimestampUtcTicks        = sealedBucket + (100 + flush * 25 + i) * TimeSpan.TicksPerSecond,
                    Level                    = LogLevel.Information,
                    MessageTemplatePoolIndex = next.TemplatePool.Intern("evt {n}"),
                    ServiceNamePoolIndex     = next.TemplatePool.Intern("checkout"),
                }, Props(1000 + flush * 25 + i)));
            await next.FlushHotTierAsync();
        }
        Assert.Equal(3, next.ListSegments().Count);

        // The two flushes merge; the one with an old file under its key is left where it is.
        Assert.True(await next.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        Assert.Equal(2, next.ListSegments().Count);
        Assert.Equal(file, Assert.Single(next.ListSegments(), s => SegmentKey.Of(s).Equals(key)).FilePath);
        Assert.False(await next.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));

        Assert.Equal(1, (await PassAsync(next)).Settled);
        Assert.True(await next.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        Assert.Single(next.ListSegments());
        Assert.Equal(100, Served(next).Count);
        Assert.Equal(0, (await PassAsync(next)).Waiting);   // and the old file is not written again
    }

    [Fact]
    public async Task A_file_of_a_block_whose_log_is_still_on_disk_waits_for_that_block_to_be_written()
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 45, Rows(0, 20));   // a level of block 40: 40 + 5
        OldFormatSegmentFile.Write(SegDir, 7, Node, 46, Rows(100, 20)); // of another block: 40 + 6 is past its levels

        await using var engine = await StartAsync();
        string log = Path.Combine(WalDir, $"{Node}-40.wal");
        Directory.CreateDirectory(WalDir);
        File.WriteAllBytes(log, []);
        try
        {
            var first = await PassAsync(engine);
            Assert.Equal((1, 1), (first.Migrated, first.Waiting));
            Assert.Equal(46UL, Assert.Single(engine.ListSegments()).Id.Value);

            var held = await PassAsync(engine);
            Assert.Equal((0, 1, true, "a block still to be written from its log"), (held.Migrated, held.Waiting, held.PutOff, held.WaitsFor));
        }
        finally { File.Delete(log); }

        Assert.Equal(1, (await PassAsync(engine)).Migrated);
        Assert.Equal(2, engine.ListSegments().Count);
    }

    // ── A merge the earlier release left unfinished ──────────────────────────

    [Fact]
    public async Task The_output_of_an_unfinished_merge_is_written_and_its_sources_are_put_away_unwritten()
    {
        var (output, sources, manifest, other, rows) = AnUnfinishedMerge();

        await using (var engine = await StartAsync())
        {
            await AllPassesAsync(engine);

            Assert.Equal(new[] { output, other }.Order(StringComparer.Ordinal), engine.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
            Assert.Equal(rows.Select(Stored.Of), Served(engine));   // each once
            foreach (var source in sources)
            {
                Assert.False(File.Exists(source));
                Assert.False(File.Exists(source + ".old"));
                Assert.True(File.Exists(source + ".migrated"));
            }
            Assert.True(File.Exists(output + ".migrated"));
            Assert.True(File.Exists(manifest));
        }

        // While the copies are kept the manifest is theirs: a return to the release that wrote them needs it.
        await using (var engine = await StartAsync())
        {
            Assert.True(File.Exists(manifest));
            Assert.Equal(rows.Select(Stored.Of), Served(engine));
            Assert.Equal(QueryAvailability.Available, engine.Availability);
        }

        // Once they are gone it is an ordinary manifest of a merge that is whole, and goes.
        foreach (var copy in Directory.GetFiles(SegDir, "*.migrated")) File.Delete(copy);
        await using (var engine = await StartAsync())
        {
            Assert.False(File.Exists(manifest));
            Assert.Equal(rows.Select(Stored.Of), Served(engine));
        }
    }

    [Fact]
    public async Task The_sources_of_an_unfinished_merge_are_written_themselves_when_its_output_is_damaged()
    {
        var (output, sources, manifest, other, rows) = AnUnfinishedMerge(damagedOutput: true);

        var log = new Entries();
        await using (var engine = await StartAsync(log))
        {
            await AllPassesAsync(engine);
            Assert.Equal(sources.Append(other).Order(StringComparer.Ordinal), engine.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
            Assert.Equal(rows.Select(Stored.Of), Served(engine));
            Assert.True(File.Exists(output + ".old"));
            Assert.Equal(1, engine.OldFormatMigration.LeftFiles);
            // The verdict is where the next start reads it: the manifest, emptied.
            Assert.Equal(0, new FileInfo(manifest).Length);
        }

        // The next start has forgotten why the output was left, and still does not write it beside its sources.
        var later = new Entries();
        await using (var engine = await StartAsync(later))
        {
            await AllPassesAsync(engine);
            Assert.Equal(rows.Select(Stored.Of), Served(engine));
            Assert.True(File.Exists(output + ".old"));
            Assert.True(File.Exists(manifest));
            Assert.Equal(1, engine.OldFormatMigration.LeftFiles);
        }
    }

    /// <summary>
    /// The verdict on a damaged output is kept on disk and not in the mind of the process that
    /// reached it: a start between its two sources still writes the second. Kept in mind only, that
    /// start found one source served, left the output for it, and the other source waited for an
    /// output nobody would write.
    /// </summary>
    [Fact]
    public async Task A_restart_between_the_sources_of_a_damaged_output_still_writes_the_rest()
    {
        var (output, sources, manifest, other, rows) = AnUnfinishedMerge(damagedOutput: true);

        await using (var engine = await StartAsync())
        {
            // The file apart; the output, which is damaged; then the ruling, and the newer source.
            for (int i = 0; i < 3; i++) await PassAsync(engine);
            Assert.Equal(new[] { sources[1], other }.Order(StringComparer.Ordinal),
                         engine.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
            Assert.Equal(0, new FileInfo(manifest).Length);
            Assert.True(File.Exists(sources[0] + ".old"));
        }

        await using (var engine = await StartAsync())
        {
            await AllPassesAsync(engine);
            Assert.Equal(rows.Select(Stored.Of), Served(engine));   // each once
            Assert.True(File.Exists(output + ".old"));
            Assert.Equal(1, engine.OldFormatMigration.LeftFiles);
        }
    }

    /// <summary>
    /// An output a source of which is served already is not written — it would serve that source's
    /// events twice — and that is recorded before the source's old file is put away: once it is,
    /// the segment that serves the source may be merged away, and nothing would say it was served.
    /// </summary>
    [Fact]
    public async Task An_output_one_of_whose_sources_is_served_is_ruled_out_before_that_source_is_put_away()
    {
        var first  = Rows(0, 30);
        var second = Rows(30, 30);
        // The newer source alone, written again by a start that stops as it is served: its old file stays beside it.
        string served = OldFormatSegmentFile.Write(SegDir, 7, Node, 11, second);
        await using (var engine = await StartAsync(arm: static e => e._afterMigrationCommit = static _ => throw new Stop()))
            await Assert.ThrowsAsync<Stop>(() => PassAsync(engine));
        Assert.True(File.Exists(served));
        Assert.True(File.Exists(served + ".old"));

        // Then the merge it was a source of, as the release before left it.
        string waits    = OldFormatSegmentFile.Write(SegDir, 7, Node, 10, first);
        string output   = OldFormatSegmentFile.Write(SegDir, 7, Node, 30, [.. first, .. second]);
        string manifest = output + ".mergemanifest";
        File.WriteAllLines(manifest, [Path.GetFileName(waits), Path.GetFileName(served)]);

        var log = new Entries();
        await using (var engine = await StartAsync(log))
        {
            // The ruling can not be recorded: nothing is put away, and the served source stays the twin of its old file.
            engine._emptyOldMergeManifest = static _ => throw new IOException("the share did not answer");
            var held = await PassAsync(engine);
            Assert.Equal((0, 0, true, "a merge manifest"), (held.Migrated, held.Settled, held.PutOff, held.WaitsFor));
            Assert.True(File.Exists(served + ".old"));
            Assert.NotEqual(0, new FileInfo(manifest).Length);

            engine._emptyOldMergeManifest = static m => File.WriteAllBytes(m, []);
            var pass = await PassAsync(engine);
            Assert.Equal((1, 1), (pass.Migrated, pass.Settled));
            Assert.Equal(0, new FileInfo(manifest).Length);
            Assert.True(File.Exists(served + ".migrated"));
            await AllPassesAsync(engine);

            Assert.Equal(new[] { waits, served }, engine.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
            Assert.Equal(first.Concat(second).Select(Stored.Of), Served(engine));   // each once
            Assert.True(File.Exists(output + ".old"));
            Assert.Single(log.Snapshot(), static e => e.Level == MsLogLevel.Warning && e.Message.Contains("merged from is served already", StringComparison.Ordinal));
        }

        // Nor does a later start write it.
        await using (var engine = await StartAsync())
        {
            await AllPassesAsync(engine);
            Assert.Equal(first.Concat(second).Select(Stored.Of), Served(engine));
            Assert.True(File.Exists(output + ".old"));
        }
    }

    /// <summary>
    /// Whether the output of an unfinished merge is served already is read off the catalog and off
    /// its kept copy. While the look for that copy does not answer, nothing of the pass is done: a
    /// file of the merge put away or written on a guess could not be told apart later.
    /// </summary>
    [Fact]
    public async Task While_the_look_for_the_copy_of_a_merge_s_output_does_not_answer_no_file_is_written_or_put_away()
    {
        var (output, _, manifest, other, rows) = AnUnfinishedMerge();
        await using var engine = await StartAsync();

        StorageEngine.LookFailsForTest.Value = p => p == output + ".migrated";
        try
        {
            var held = await PassAsync(engine);
            Assert.Equal((0, 0, 4, true, "a merge manifest"), (held.Migrated, held.Settled, held.Waiting, held.PutOff, held.WaitsFor));
            Assert.Empty(engine.ListSegments());
            Assert.NotEqual(0, new FileInfo(manifest).Length);
        }
        finally { StorageEngine.LookFailsForTest.Value = null; }

        await AllPassesAsync(engine);
        Assert.Equal(new[] { output, other }.Order(StringComparer.Ordinal), engine.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
        Assert.Equal(rows.Select(Stored.Of), Served(engine));
    }

    /// <summary>
    /// A source can come to be served after a pass has judged the files and before the rewrite has
    /// the turn of the merges: a peer's copy pushed under its key. The output is then not written
    /// beside it — the rewrite asks again once it has the turn — and the next pass records the ruling.
    /// </summary>
    [Fact]
    public async Task An_output_is_not_written_beside_a_source_that_came_to_be_served_after_the_pass_judged_it()
    {
        var first  = Rows(0, 30);
        var second = Rows(30, 30);

        // The peer: it holds the newer source too, and has written it again.
        string peerDir = Path.Combine(_dir, "peer");
        string sent    = Path.Combine(_dir, "sent.seg");
        {
            string theirs = OldFormatSegmentFile.Write(Path.Combine(peerDir, "segments"), 7, node: 9, id: 11, second, replica: true);
            await using var peer = await StartAsync(dir: peerDir);
            Assert.Equal(1, (await PassAsync(peer)).Migrated);
            File.Copy(theirs, sent);
        }

        // A merge of two replicas, as the release before left it.
        string waits    = OldFormatSegmentFile.Write(SegDir, 7, 9, 10, first, replica: true);
        string pushed   = OldFormatSegmentFile.Write(SegDir, 7, 9, 11, second, replica: true);
        string output   = OldFormatSegmentFile.Write(SegDir, 7, Node, 30, [.. first, .. second]);
        string manifest = output + ".mergemanifest";
        File.WriteAllLines(manifest, [Path.GetFileName(waits), Path.GetFileName(pushed)]);

        var log = new Entries();
        await using var engine = await StartAsync(log);

        // The storage limit is asked about between the judging of the files and the turn: the copy arrives there.
        bool arrived = false;
        var pass = await PassAsync(engine, () =>
        {
            if (!arrived) Assert.Equal(SegmentImportOutcome.Registered, engine.ImportSegment(sent, pushed));
            arrived = true;
            return false;
        });
        Assert.True(arrived);
        Assert.Equal((0, 1), (pass.Migrated, pass.Left));
        Assert.False(File.Exists(output));
        Assert.True(File.Exists(output + ".old"));
        Assert.Single(log.Snapshot(), static e => e.Level == MsLogLevel.Warning && e.Message.Contains("merged from is served already", StringComparison.Ordinal));

        await AllPassesAsync(engine);
        Assert.Equal(0, new FileInfo(manifest).Length);   // the ruling, where the next start reads it
        Assert.Equal(new[] { waits, pushed }, engine.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
        Assert.Equal(first.Concat(second).Select(Stored.Of), Served(engine));   // each once
        Assert.True(File.Exists(output + ".old"));
        Assert.Equal(1, engine.OldFormatMigration.LeftFiles);
    }

    /// <summary>
    /// A merge that takes a replica frees its name, and a different segment can be pushed under it.
    /// Every file a merge read lies inside the times its output's name carries; one that does not is
    /// not a copy of the output's events, and is written itself — put away unwritten, its events
    /// were served by nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]   // newer than the merge: written before its output
    [InlineData(true)]    // older: the output is written first, and meets it under the name of a file it was merged from
    public async Task Another_segment_under_the_name_of_a_merged_file_is_written_itself(bool older)
    {
        var merged  = Rows(older ? 1000 : 0, 60);
        var pushed  = Rows(older ? 0 : 500, 30);
        string output   = OldFormatSegmentFile.Write(SegDir, 7, Node, 30, merged);
        string manifest = output + ".mergemanifest";
        File.WriteAllLines(manifest, ["9-10.seg", "9-11.seg"]);   // two replicas of node 9, both unlinked by the merge
        string other = OldFormatSegmentFile.Write(SegDir, 7, 9, 10, pushed, replica: true);
        Assert.Equal("9-10.seg", Path.GetFileName(other));

        await using var engine = await StartAsync();
        await AllPassesAsync(engine);

        Assert.Equal(new[] { output, other }.Order(StringComparer.Ordinal), engine.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
        Assert.Equal(merged.Concat(pushed).OrderBy(static r => r.Ticks).Select(Stored.Of), Served(engine));
        Assert.True(File.Exists(manifest));
    }

    [Fact]
    public async Task The_sources_are_written_themselves_when_the_output_does_not_begin_as_a_segment_does()
    {
        var (output, sources, manifest, other, rows) = AnUnfinishedMerge();
        byte[] bytes = File.ReadAllBytes(output);
        bytes[38] = 99;   // its lowest level: none there is
        File.WriteAllBytes(output, bytes);

        await using var engine = await StartAsync();
        await AllPassesAsync(engine);

        Assert.Equal(sources.Append(other).Order(StringComparer.Ordinal), engine.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
        Assert.Equal(rows.Select(Stored.Of), Served(engine));
        Assert.True(File.Exists(output + ".old"));
        Assert.Equal(0, new FileInfo(manifest).Length);
    }

    [Fact]
    public async Task An_output_that_was_not_to_be_served_is_not_written_and_the_other_files_are()
    {
        var (output, sources, manifest, other, rows) = AnUnfinishedMerge();
        // A start sets the files aside; the verdict is then left as the release before left one, and as
        // this build leaves its own: the manifest emptied. (Emptied before any start of this build, the
        // output is still a file under its own name, and the recovery sweep takes it out as that release would.)
        await using (await StartAsync(enabled: false)) { }
        File.WriteAllBytes(manifest, []);

        await using var engine = await StartAsync();
        await AllPassesAsync(engine);

        Assert.Equal(sources.Append(other).Order(StringComparer.Ordinal), engine.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
        Assert.Equal(rows.Select(Stored.Of), Served(engine));
        Assert.True(File.Exists(output + ".old"));
        Assert.Equal(1, engine.OldFormatMigration.LeftFiles);
    }

    // ── The copies that are kept ────────────────────────────────────────────

    [Fact]
    public async Task A_copy_is_kept_for_its_days_and_then_removed_by_retention()
    {
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-3));   // written before the upgrade: the days are counted from the rewrite
        await using var engine = await StartAsync(keepDays: 7);
        Assert.Equal(1, (await PassAsync(engine)).Migrated);

        var now = DateTimeOffset.UtcNow;
        await engine.EnforceRetentionAsync(now.AddDays(6.9), CancellationToken.None);
        Assert.True(File.Exists(file + ".migrated"));

        long copyBytes = new FileInfo(file + ".migrated").Length;
        var run = await engine.EnforceRetentionAsync(now.AddDays(7.1), CancellationToken.None);
        Assert.False(File.Exists(file + ".migrated"));
        Assert.Equal((1, copyBytes), (run.DeletedSegments, run.FreedBytes));   // counted with what the run removed
        Assert.Equal(file, Assert.Single(engine.ListSegments()).FilePath);   // the events stay
    }

    [Fact]
    public async Task A_copy_goes_no_later_than_the_events_it_would_bring_back()
    {
        // Debug is kept three days; these are two days old.
        long from = DateTime.UtcNow.Ticks - 2 * TimeSpan.TicksPerDay;
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20, level: LogLevel.Debug, from: from));
        await using var engine = await StartAsync(keepDays: 30);
        Assert.Equal(1, (await PassAsync(engine)).Migrated);

        await engine.EnforceRetentionAsync(DateTimeOffset.UtcNow.AddHours(12), CancellationToken.None);
        Assert.True(File.Exists(file + ".migrated"));

        await engine.EnforceRetentionAsync(DateTimeOffset.UtcNow.AddDays(1.5), CancellationToken.None);
        Assert.False(File.Exists(file + ".migrated"));
    }

    [Fact]
    public async Task With_no_days_to_keep_a_copy_the_old_file_goes_once_its_events_are_served()
    {
        var    rows = Rows(0, 20);
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, rows);
        await using var engine = await StartAsync(keepDays: 0);

        Assert.Equal(1, (await PassAsync(engine)).Migrated);
        Assert.Equal([file], Directory.GetFiles(SegDir));
        Assert.Equal(rows.Select(Stored.Of), Served(engine));
    }

    [Fact]
    public async Task A_file_past_its_own_term_is_left_to_retention()
    {
        long from = DateTime.UtcNow.Ticks - 4 * TimeSpan.TicksPerDay;   // Debug: three days
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20, level: LogLevel.Debug, from: from));
        await using var engine = await StartAsync();

        var pass = await PassAsync(engine);
        Assert.Equal((0, 0, 0, false), (pass.Migrated, pass.Waiting, pass.Left, pass.PutOff));
        Assert.Empty(engine.ListSegments());
        Assert.True(File.Exists(file + ".old"));

        await engine.EnforceRetentionAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Empty(Directory.GetFiles(SegDir));
    }

    [Fact]
    public async Task The_storage_limit_takes_the_copies_before_any_log_file_and_counts_no_file_for_them()
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(100, 200));
        OldFormatSegmentFile.Write(SegDir, 7, Node, 6, Rows(0, 200));
        await using var engine = await StartAsync();
        await AllPassesAsync(engine);
        string[] copies = Directory.GetFiles(SegDir, "*.migrated");
        Assert.Equal(2, copies.Length);
        // When a copy's events were served again is its last write: said here, not left to the clock.
        string first  = copies.Single(c => Path.GetFileName(c).StartsWith($"{Node}-6-", StringComparison.Ordinal));
        string second = copies.Single(c => Path.GetFileName(c).StartsWith($"{Node}-5-", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(first, DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(second, DateTime.UtcNow.AddHours(-1));

        long all  = engine.MeasureLogDisk().Total;        // what a limit is compared with: the logs of blocks too
        long kept = copies.Sum(static c => new FileInfo(c).Length);
        var  now  = DateTimeOffset.UtcNow.AddDays(2);     // past the day a limit never takes

        // A byte over: one copy is enough, and it is the one whose events were served again first.
        var limit = new StorageLimitSettings(true, all - 1, 0);
        var plan  = engine.PlanStorageLimit(limit, now);
        Assert.Equal((0, 0L), (plan.Files, plan.Bytes));
        Assert.Null(plan.Unkept);

        var run = Assert.IsType<StorageLimitRun>(await engine.EnforceStorageLimitAsync(limit, now, CancellationToken.None));
        Assert.Equal(0, run.RemovedFiles);
        Assert.Equal(second, Assert.Single(Directory.GetFiles(SegDir, "*.migrated")));
        Assert.Equal(2, engine.ListSegments().Count);

        // A limit only the log files can keep: the last copy first, then the oldest file.
        var tight = new StorageLimitSettings(true, all - kept - 1, 0);
        Assert.Equal(1, engine.PlanStorageLimit(tight, now).Files);
        run = Assert.IsType<StorageLimitRun>(await engine.EnforceStorageLimitAsync(tight, now, CancellationToken.None));
        Assert.Equal(1, run.RemovedFiles);
        Assert.Empty(Directory.GetFiles(SegDir, "*.migrated"));
        Assert.Equal(5UL, Assert.Single(engine.ListSegments()).Id.Value);   // the newer one stays
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]    // a replica's, named by its node and number alone
    public async Task The_number_of_a_kept_copy_is_not_given_to_a_new_segment(bool replica)
    {
        string file = replica
            ? OldFormatSegmentFile.Write(SegDir, 7, node: 7, id: 5_000, Rows(0, 20), replica: true)
            : OldFormatSegmentFile.Write(SegDir, 7, Node, 5_000, Rows(0, 20));
        File.Move(file, file + ".migrated");   // all that is left of it: its segment was merged away since

        await using var engine = await StartAsync();
        Assert.True(engine.TryWrite(new LogEventHeader
        {
            TimestampUtcTicks        = _base,
            Level                    = LogLevel.Information,
            MessageTemplatePoolIndex = engine.TemplatePool.Intern("evt"),
        }, Props(1)));
        await engine.FlushHotTierAsync();

        Assert.True(Assert.Single(engine.ListSegments()).Id.Value > 5_000);
    }

    // ── When it does not run ────────────────────────────────────────────────

    [Fact]
    public async Task Turned_off_it_writes_nothing_and_still_puts_away_a_copy_of_events_already_served()
    {
        string waits = OldFormatSegmentFile.Write(SegDir, 7, Node, 6, Rows(0, 20));
        string twin  = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(100, 20));
        await using (var engine = await StartAsync(arm: static e => e._afterMigrationCommit = static _ => throw new Stop()))
            await Assert.ThrowsAsync<Stop>(() => PassAsync(engine));

        var log = new Entries();
        await using var off = await StartAsync(log, enabled: false);
        Assert.Equal("off", off.OldFormatMigration.State);

        var pass = await PassAsync(off);
        Assert.Equal((0, 1, 1, false), (pass.Migrated, pass.Settled, pass.Waiting, pass.PutOff));
        Assert.True(File.Exists(twin + ".migrated"));
        Assert.True(File.Exists(waits + ".old"));
        Assert.Equal(twin, Assert.Single(off.ListSegments()).FilePath);
        Assert.DoesNotContain(log.Snapshot(), static e => e.Message.StartsWith("Log migration:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_scans_line_says_what_becomes_of_the_files_with_the_migration_on_and_off()
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        var on = new Entries();
        await using (await StartAsync(on)) { }
        string said = Assert.Single(on.Snapshot(), static e => e.Level == MsLogLevel.Warning).Message;
        Assert.Contains("are not served yet", said);
        Assert.Contains("written again in this build's format in the background", said);

        foreach (var f in Directory.GetFiles(SegDir, "*.old")) File.Move(f, f[..^".old".Length]);
        var off = new Entries();
        await using (await StartAsync(off, enabled: false)) { }
        said = Assert.Single(off.Snapshot(), static e => e.Level == MsLogLevel.Warning).Message;
        Assert.Contains("writing them again is turned off (Ameto:LogMigration:Enabled)", said);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("the storage limit")]
    [InlineData("the index layer")]
    public async Task A_file_is_not_started_while_the_server_is_short_of_something(string what)
    {
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        await using var engine = await StartAsync();

        Func<bool>? limitPassed = null;
        Action undo;
        switch (what)
        {
            case "memory":
                engine._migrationMemoryTight = static () => true;
                undo = () => engine._migrationMemoryTight = static () => false;
                break;
            case "the storage limit":
                bool passed = true;
                limitPassed = () => passed;
                undo = () => passed = false;
                break;
            default:
                engine._allowIndexlessMerge = false;
                undo = () => engine._allowIndexlessMerge = true;
                break;
        }

        var held = await PassAsync(engine, limitPassed);
        Assert.Equal((0, 1, true, what), (held.Migrated, held.Waiting, held.PutOff, held.WaitsFor));
        Assert.True(File.Exists(file + ".old"));
        Assert.Empty(Directory.GetFiles(SegDir, "*.tmp"));
        var state = engine.OldFormatMigration;
        Assert.Equal(("waiting", what, 1, new FileInfo(file + ".old").Length), (state.State, state.WaitsFor, state.WaitingFiles, state.WaitingBytes));

        undo();
        Assert.Equal(1, (await PassAsync(engine, limitPassed)).Migrated);
    }

    /// <summary>
    /// The new file is written beside the old one, so a file needs its own size free. One the disk
    /// has no room for keeps no smaller one waiting behind it: it is passed over for a while.
    /// </summary>
    [Fact]
    public async Task A_file_the_disk_has_no_room_for_is_passed_over_and_the_smaller_ones_behind_it_are_written()
    {
        string large = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(100, 400));   // the newer: taken first
        string small = OldFormatSegmentFile.Write(SegDir, 7, Node, 6, Rows(0, 20));
        long   room  = (new FileInfo(large).Length + new FileInfo(small).Length) / 2;    // for the small one only

        await using var engine = await StartAsync();
        engine._volumeAvailableBytes = _ => room;
        engine._volumeTotalBytes     = static _ => 1L << 40;

        var first = await PassAsync(engine);
        Assert.Equal((0, 2, false, "free space"), (first.Migrated, first.Waiting, first.PutOff, first.WaitsFor));
        Assert.Empty(Directory.GetFiles(SegDir, "*.tmp"));

        var second = await PassAsync(engine);
        Assert.Equal((1, 20L, 1), (second.Migrated, second.Events, second.Waiting));
        Assert.Equal(small, Assert.Single(engine.ListSegments()).FilePath);

        var third = await PassAsync(engine);
        Assert.Equal((0, 1, true, "free space"), (third.Migrated, third.Waiting, third.PutOff, third.WaitsFor));
        var state = engine.OldFormatMigration;
        Assert.Equal(("waiting", "free space", 1), (state.State, state.WaitsFor, state.WaitingFiles));
        Assert.True(File.Exists(large + ".old"));

        // Room for it, and the while it is passed over for gone: written.
        engine._volumeAvailableBytes = static _ => 1L << 39;
        Assert.Equal(0, (await PassAsync(engine)).Migrated);   // still passed over
        engine.MigrationRetryAfter = TimeSpan.Zero;
        Assert.Equal((1, 400L), await PassAsync(engine) is var last ? (last.Migrated, last.Events) : default);
    }

    /// <summary>A volume that cannot say what it has free is not a full one: the file is written.</summary>
    [Fact]
    public async Task A_disk_that_cannot_say_what_it_has_free_holds_no_file_back()
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        await using var engine = await StartAsync();
        engine.MigrationFreeFloorBytes = 64L * 1024 * 1024;
        engine._volumeAvailableBytes   = static _ => -1;

        var pass = await PassAsync(engine);
        Assert.Equal((1, 20L, 0), (pass.Migrated, pass.Events, pass.Waiting));
    }

    /// <summary>
    /// The first line the migration says is said before it takes the turn of the merges. Said after,
    /// a logger that could not write it — a sink whose disk is full — left that turn taken for as
    /// long as the process ran: no merge, no deletion, no storage-limit pass, and no file written again.
    /// </summary>
    [Fact]
    public async Task A_log_line_that_cannot_be_written_leaves_the_turn_of_the_merges_free()
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        var log = new Entries { Throws = static message => message.Contains("are written again in the format", StringComparison.Ordinal) };
        await using var engine = await StartAsync(log);

        await Assert.ThrowsAsync<IOException>(() => PassAsync(engine));
        Assert.Equal(1, (await PassAsync(engine)).Migrated);
    }

    // ── What the migration says of itself ────────────────────────────────────

    [Fact]
    public async Task What_waits_is_said_from_the_start_before_a_pass_has_looked()
    {
        string one = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        string two = OldFormatSegmentFile.Write(SegDir, 7, Node, 6, Rows(100, 40));
        await using var engine = await StartAsync();

        var state = engine.OldFormatMigration;
        Assert.Equal(
            ("waiting", "the start", 2, new FileInfo(one + ".old").Length + new FileInfo(two + ".old").Length),
            (state.State, state.WaitsFor, state.WaitingFiles, state.WaitingBytes));
    }

    [Fact]
    public async Task While_a_file_is_being_written_the_migration_says_it_is_working()
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        string? during = null;
        await using var engine = await StartAsync(arm: e => e._beforeMigrationWrite = _ => during = e.OldFormatMigration.State);

        Assert.Equal("waiting", engine.OldFormatMigration.State);
        Assert.Equal(1, (await PassAsync(engine)).Migrated);
        Assert.Equal("working", during);
        Assert.Equal("idle", engine.OldFormatMigration.State);
    }

    /// <summary>What the migration says it waits for is what holds the file it would take first — the newest.</summary>
    [Fact]
    public async Task With_files_held_by_different_things_the_one_said_is_what_holds_the_newest()
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 45, Rows(100, 20));   // the newer: a level of block 40
        OldFormatSegmentFile.Write(SegDir, 7, Node, 46, Rows(0, 20));     // of no block here
        await using var engine = await StartAsync();
        engine._volumeAvailableBytes = static _ => 1;                     // room for no file
        engine._volumeTotalBytes     = static _ => 1L << 40;

        string log = Path.Combine(WalDir, $"{Node}-40.wal");
        Directory.CreateDirectory(WalDir);
        File.WriteAllBytes(log, []);
        try
        {
            // The older one is taken, and passed over for the room it lacks.
            var first = await PassAsync(engine);
            Assert.Equal((0, 2, false, "free space"), (first.Migrated, first.Waiting, first.PutOff, first.WaitsFor));

            var held = await PassAsync(engine);
            Assert.Equal((0, 2, true, "a block still to be written from its log"), (held.Migrated, held.Waiting, held.PutOff, held.WaitsFor));
            Assert.Equal("a block still to be written from its log", engine.OldFormatMigration.WaitsFor);
        }
        finally { File.Delete(log); }
    }

    // ── What a pass waits for, besides the server's own shortages ────────────

    /// <summary>
    /// Until the scan has said what the disk holds a file's twin may not be in the catalog yet; and
    /// after a scan that failed the catalog is a part of what the disk holds, for as long as the
    /// process runs.
    /// </summary>
    [Fact]
    public async Task No_pass_is_run_before_the_scan_has_ended_or_after_one_that_failed()
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = await StartAsync(scanHeldUntil: hold.Task);

        var early = await PassAsync(engine);
        Assert.Equal((0, true, "the start"), (early.Migrated, early.PutOff, early.WaitsFor));

        engine._beforeCatalogScanForTest = static () => throw new IOException("the segments directory cannot be listed");
        hold.SetResult();
        await Assert.ThrowsAsync<IOException>(() => engine.CatalogLoaded.WaitAsync(Timeout));

        var after = await PassAsync(engine);
        Assert.Equal((0, true, "a start that did not read every file"), (after.Migrated, after.PutOff, after.WaitsFor));
        Assert.Empty(engine.ListSegments());
    }

    /// <summary>
    /// While the directory cannot be listed nothing says which segment is the twin of an old file:
    /// every one is held as a twin, and no pass is run. Once it can be listed, both go on.
    /// </summary>
    [Fact]
    public async Task While_the_old_files_cannot_be_listed_every_segment_is_held_as_a_twin_and_no_pass_is_run()
    {
        long sealedBucket = MergeBucketGrid.SealedBucketStart(LogLevel.Information) + 2 * TimeSpan.TicksPerHour;
        bool fails = true;
        StorageEngine.ListFailsForTest.Value = dir => fails && string.Equals(dir, SegDir, StringComparison.OrdinalIgnoreCase);
        try
        {
            await using var engine = await StartAsync();
            await TwoFlushesAsync(engine, sealedBucket);
            var any = SegmentKey.Of(engine.ListSegments().First());

            Assert.True(engine.HasOldFormatTwin(any));   // the ask that tried the listing
            Assert.True(engine.HasOldFormatTwin(any));   // and the ones after it, which do not try it again at once
            Assert.False(await engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
            var held = await PassAsync(engine);
            Assert.Equal((true, "the list of files"), (held.PutOff, held.WaitsFor));

            fails = false;
            Assert.False((await PassAsync(engine)).PutOff);
            Assert.False(engine.HasOldFormatTwin(any));
            Assert.True(await engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
            Assert.Single(engine.ListSegments());
        }
        finally { StorageEngine.ListFailsForTest.Value = null; }
    }

    [Fact]
    public async Task While_a_merge_manifest_of_the_release_before_cannot_be_read_no_file_is_written_or_put_away()
    {
        var (output, _, _, other, rows) = AnUnfinishedMerge();
        await using var engine = await StartAsync();

        var read = engine._readMergeManifest;
        engine._readMergeManifest = static _ => throw new IOException("the manifest is held");
        var held = await PassAsync(engine);
        Assert.Equal((0, 0, 4, true, "a merge manifest"), (held.Migrated, held.Settled, held.Waiting, held.PutOff, held.WaitsFor));
        Assert.Empty(engine.ListSegments());
        Assert.Empty(Directory.GetFiles(SegDir, "*.migrated"));

        engine._readMergeManifest = read;
        await AllPassesAsync(engine);
        Assert.Equal(new[] { output, other }.Order(StringComparer.Ordinal), engine.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
        Assert.Equal(rows.Select(Stored.Of), Served(engine));
    }

    [Fact]
    public async Task A_file_waits_for_a_merge_that_has_the_turn()
    {
        long sealedBucket = MergeBucketGrid.SealedBucketStart(LogLevel.Information) + 2 * TimeSpan.TicksPerHour;
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        await using var engine = await StartAsync();
        await TwoFlushesAsync(engine, sealedBucket);

        using var reading = new ManualResetEventSlim();
        using var goOn    = new ManualResetEventSlim();
        engine._beforeMergeStream = () => { reading.Set(); goOn.Wait(Timeout); };
        var merge = Task.Run(() => engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        Assert.True(reading.Wait(Timeout), "the merge did not start");
        try
        {
            engine.MigrationMergeWait = TimeSpan.FromMilliseconds(50);
            var held = await PassAsync(engine);
            Assert.Equal((0, 1, true, "a merge"), (held.Migrated, held.Waiting, held.PutOff, held.WaitsFor));
        }
        finally
        {
            engine._beforeMergeStream = null;
            goOn.Set();
            await merge;
        }

        engine.MigrationMergeWait = TimeSpan.FromSeconds(2);
        Assert.Equal(1, (await PassAsync(engine)).Migrated);
    }

    /// <summary>The new file is written beside the old one: a file needs its own size free, and the room the server keeps free besides.</summary>
    [Fact]
    public async Task A_file_needs_its_own_size_free_and_the_room_the_server_keeps_besides()
    {
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        long   size = new FileInfo(file).Length;

        await using (var engine = await StartAsync())
        {
            engine.MigrationFreeFloorBytes = 4096;
            engine._volumeAvailableBytes   = _ => size + 4095;
            engine._volumeTotalBytes       = static _ => 1L << 40;
            var pass = await PassAsync(engine);
            Assert.Equal((0, 1, false, "free space"), (pass.Migrated, pass.Waiting, pass.PutOff, pass.WaitsFor));
        }

        await using var next = await StartAsync();
        next.MigrationFreeFloorBytes = 4096;
        next._volumeAvailableBytes   = _ => size + 4096;
        next._volumeTotalBytes       = static _ => 1L << 40;
        Assert.Equal(1, (await PassAsync(next)).Migrated);
    }

    // ── An old file whose events are served, found late ──────────────────────

    /// <summary>
    /// A peer's copy that arrives after the pass has judged the file is found under the turn: the
    /// file is a copy of events already served, and is counted as one put away.
    /// </summary>
    [Fact]
    public async Task A_segment_a_peer_sends_after_the_pass_judged_the_file_makes_it_a_copy_under_the_turn()
    {
        var rows = Rows(0, 40);
        string peerDir = Path.Combine(_dir, "peer");
        string sent    = Path.Combine(_dir, "sent.seg");
        {
            string theirs = OldFormatSegmentFile.Write(Path.Combine(peerDir, "segments"), 7, node: 7, id: 12, rows, replica: true);
            await using var peer = await StartAsync(dir: peerDir);
            Assert.Equal(1, (await PassAsync(peer)).Migrated);
            File.Copy(theirs, sent);
        }

        string file = OldFormatSegmentFile.Write(SegDir, 7, node: 7, id: 12, rows, replica: true);
        await using var engine = await StartAsync();

        // The storage limit is asked about between the judging of the files and the turn: the copy arrives there.
        bool arrived = false;
        var pass = await PassAsync(engine, () =>
        {
            if (!arrived) Assert.Equal(SegmentImportOutcome.Registered, engine.ImportSegment(sent, file));
            arrived = true;
            return false;
        });
        Assert.True(arrived);
        Assert.Equal((0, 1, 0), (pass.Migrated, pass.Settled, pass.Waiting));
        Assert.Equal(rows.Select(Stored.Of), Served(engine));   // once
        Assert.True(File.Exists(file + ".migrated"));
        Assert.Equal(0, engine.OldFormatMigration.WaitingFiles);
    }

    /// <summary>
    /// A copy of a merged file that waits as a file to write again — renamed back by hand, as a
    /// return to the earlier release does — is still a copy: its events are in the output that is
    /// served, or was. That the output was served is read off the catalog, and, of one that is
    /// there no longer, off its own kept copy.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("gone")]      // the segment written from the output is gone since: its kept copy says it was served
    [InlineData("unread")]    // the output's own old file waits again too, and cannot be read: the catalog says it is served
    public async Task A_source_of_a_served_output_that_waits_again_is_put_away_and_not_written(string theOutput)
    {
        var (output, sources, manifest, other, rows) = AnUnfinishedMerge();
        await using (var engine = await StartAsync())
            await AllPassesAsync(engine);

        File.Move(sources[0] + ".migrated", sources[0] + ".old");
        if (theOutput == "gone") File.Delete(output);
        if (theOutput == "unread")
        {
            byte[] bytes = File.ReadAllBytes(output + ".migrated");
            bytes[38] = 99;   // its lowest level: none there is
            File.WriteAllBytes(output + ".old", bytes);
            File.Delete(output + ".migrated");
        }

        await using var next = await StartAsync();
        var pass = await PassAsync(next);
        Assert.Equal((0, theOutput == "unread" ? 2 : 1, 0), (pass.Migrated, pass.Settled, pass.Waiting));
        Assert.True(File.Exists(sources[0] + ".migrated"));
        Assert.False(File.Exists(sources[0] + ".old"));
        Assert.NotEqual(0, new FileInfo(manifest).Length);   // nothing was ruled out
        string[] served = theOutput == "gone" ? [other] : [output, other];
        Assert.Equal(served.Order(StringComparer.Ordinal), next.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
        if (theOutput != "gone") Assert.Equal(rows.Select(Stored.Of), Served(next));   // each once
    }

    /// <summary>
    /// The storage limit can take a segment whose old file is still beside it — the rename that puts
    /// it away had failed. That old file is a copy of events that were served and then removed, not
    /// a file to write: written again, it would bring back what the limit took.
    /// </summary>
    [Fact]
    public async Task An_old_file_whose_segment_the_storage_limit_took_is_put_away_and_not_written_a_second_time()
    {
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 200));
        await using var engine = await StartAsync();
        var moved = engine._keepMigratedCopy;
        engine._keepMigratedCopy = static (_, _) => throw new IOException("the old file is held");
        var first = await PassAsync(engine);
        Assert.Equal((1, 0), (first.Migrated, first.Settled));
        Assert.True(File.Exists(file + ".old"));   // served, and its old file not put away

        var now = DateTimeOffset.UtcNow.AddDays(2);   // past the day a limit never takes
        var run = Assert.IsType<StorageLimitRun>(await engine.EnforceStorageLimitAsync(
            new StorageLimitSettings(true, engine.MeasureLogDisk().Total - 1, 0), now, CancellationToken.None));
        Assert.Equal(1, run.RemovedFiles);
        Assert.Empty(engine.ListSegments());

        engine._keepMigratedCopy = moved;
        var next = await PassAsync(engine);
        Assert.Equal((0, 1, 0), (next.Migrated, next.Settled, next.Waiting));
        Assert.Empty(engine.ListSegments());
        Assert.True(File.Exists(file + ".migrated"));
    }

    /// <summary>
    /// The old files can be deleted by hand, with the server running. One that is gone holds its
    /// segment under its key no longer: the next pass reads the directory again.
    /// </summary>
    [Fact]
    public async Task An_old_file_deleted_by_hand_no_longer_keeps_its_segment_from_a_merge()
    {
        long   sealedBucket = MergeBucketGrid.SealedBucketStart(LogLevel.Information) + 2 * TimeSpan.TicksPerHour;
        string file         = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 50, from: sealedBucket));

        await using var engine = await StartAsync();
        engine._keepMigratedCopy = static (_, _) => throw new IOException("the old file is held");
        var first = await PassAsync(engine);
        Assert.Equal((1, 0), (first.Migrated, first.Settled));
        Assert.True(File.Exists(file + ".old"));   // served, and its old file not put away

        await TwoFlushesAsync(engine, sealedBucket);
        Assert.True(await engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));   // the two flushes: the twin is left
        Assert.Equal(2, engine.ListSegments().Count);
        Assert.False(await engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));

        File.Delete(file + ".old");
        var pass = await PassAsync(engine);
        Assert.Equal((0, 0, 0), (pass.Migrated, pass.Settled, pass.Waiting));
        Assert.True(await engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        Assert.Single(engine.ListSegments());
        Assert.Equal(100, Served(engine).Count);
    }

    /// <summary>
    /// A rewrite for a service's term gives the events it keeps a new file, under a new key. Of a
    /// segment whose old file is not put away yet nothing would then say that the old file's events
    /// are served: it is not written again for a term until the old file is with the copies.
    /// </summary>
    [Fact]
    public async Task A_segment_whose_old_file_is_not_put_away_yet_is_not_written_again_for_a_service_s_term_and_is_once_it_is()
    {
        var    now  = DateTimeOffset.UtcNow;
        var    rows = Rows(0, 60, static n => n % 2 == 0 ? "gateway" : "payments-api", from: now.AddDays(-12).UtcTicks);
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, rows);

        var terms = new ServiceTermsStore(new ServerOptions { DataDirectory = _dir }, NullLogger<ServiceTermsStore>.Instance);
        terms.Set([new ServiceTermsRow("gateway", InformationDays: 7)]);
        await using var engine = await StartAsync(arm: e =>
        {
            e.ServiceTermsStore = terms;
            e.ServiceTermPause  = TimeSpan.Zero;
        });
        var moved = engine._keepMigratedCopy;
        engine._keepMigratedCopy = static (_, _) => throw new IOException("the old file is held");
        Assert.Equal(1, (await PassAsync(engine)).Migrated);
        Assert.True(File.Exists(file + ".old"));   // served, and its old file not put away

        Assert.Equal(0, (await engine.EnforceServiceTermsAsync(now, CancellationToken.None)).RewrittenFiles);
        Assert.Equal(60, Served(engine).Count);

        engine._keepMigratedCopy = moved;
        Assert.Equal(1, (await PassAsync(engine)).Settled);
        var run = await engine.EnforceServiceTermsAsync(now, CancellationToken.None);
        Assert.Equal((1, 30L), (run.RewrittenFiles, run.RemovedEvents));
        Assert.All(Served(engine), static r => Assert.Equal("payments-api", r.Service));
    }

    // ── A block of this node whose events are not all in files yet ───────────

    /// <summary>
    /// A block that waits in a spill file is written into files under its own numbers, as one in a
    /// log is: a file of an older format under one of them waits for it. And while such a block
    /// waits the server has events of its own to write first: no other file is started either.
    /// </summary>
    [Theory]
    [InlineData(45UL, "a block still to be written from its log")]   // a level of the block: 40 + 5
    [InlineData(5UL, "events still to be written")]                   // of no block
    public async Task While_a_block_waits_in_a_spill_file_no_file_is_started(ulong id, string waitsFor)
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, id, Rows(0, 20));
        Directory.CreateDirectory(WalDir);
        using (var spill = WriteAheadLog.Open(Path.Combine(WalDir, $"{Node}-40{StorageEngine.SpillExtension}"), new NodeId(Node), new SegmentId(40), 1 << 20))
            spill.Append(_base, LogLevel.Information, 0, "spilled {n}", Props(1));

        var hold = new TaskCompletionSource();
        StorageEngine.HoldDespillForTest.Value = hold.Task;   // never let go: the block waits for as long as the engine runs
        StorageEngine engine;
        try { engine = await StartAsync(); }
        finally { StorageEngine.HoldDespillForTest.Value = null; }
        await using (engine)
        {
            Assert.Equal(1, engine.SpillFilesPending);
            var held = await PassAsync(engine);
            Assert.Equal((0, 1, true, waitsFor), (held.Migrated, held.Waiting, held.PutOff, held.WaitsFor));
        }
    }

    /// <summary>
    /// Which blocks have a log on disk is read off the directory. While it cannot be listed, a file
    /// of this node waits — it may be a level of such a block — and a replica of another node, which
    /// is no block's of this one, does not.
    /// </summary>
    [Fact]
    public async Task While_the_logs_of_blocks_cannot_be_listed_this_node_s_files_wait_and_a_replica_does_not()
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        OldFormatSegmentFile.Write(SegDir, 7, node: 7, id: 12, Rows(100, 20), replica: true);   // the newer
        bool fails = true;
        StorageEngine.ListFailsForTest.Value = dir => fails && string.Equals(dir, WalDir, StringComparison.OrdinalIgnoreCase);
        try
        {
            await using var engine = await StartAsync();

            var first = await PassAsync(engine);
            Assert.Equal((1, 1), (first.Migrated, first.Waiting));
            Assert.Equal(7u, Assert.Single(engine.ListSegments()).NodeId.Value);

            var held = await PassAsync(engine);
            Assert.Equal((0, 1, true, "a block still to be written from its log"), (held.Migrated, held.Waiting, held.PutOff, held.WaitsFor));

            fails = false;
            Assert.Equal(1, (await PassAsync(engine)).Migrated);
        }
        finally { StorageEngine.ListFailsForTest.Value = null; }
    }

    // ── A file that is not this pass's to write over ─────────────────────────

    /// <summary>
    /// A file under the name the old one had, that the catalog does not serve, is somebody's on its
    /// way in: it is not written over, and it holds only the old file of its name.
    /// </summary>
    [Fact]
    public async Task A_file_under_the_name_of_an_old_one_that_nothing_serves_is_not_written_over_and_holds_no_other()
    {
        string newer = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(100, 20));
        string older = OldFormatSegmentFile.Write(SegDir, 7, Node, 6, Rows(0, 20));
        await using var engine = await StartAsync();
        File.WriteAllBytes(newer, [1, 2, 3]);

        var first = await PassAsync(engine);
        Assert.Equal((0, 2, false, "a file under its name"), (first.Migrated, first.Waiting, first.PutOff, first.WaitsFor));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(newer));
        Assert.Empty(engine.ListSegments());
        Assert.Empty(Directory.GetFiles(SegDir, "*.tmp"));

        var second = await PassAsync(engine);
        Assert.Equal((1, 1), (second.Migrated, second.Waiting));
        Assert.Equal(older, Assert.Single(engine.ListSegments()).FilePath);

        File.Delete(newer);
        engine.MigrationRetryAfter = TimeSpan.Zero;
        Assert.Equal(1, (await PassAsync(engine)).Migrated);
        Assert.Equal(40, Served(engine).Count);
    }

    /// <summary>
    /// The files a merge of the release before read go with the kept copies BEFORE its output is
    /// served. Where one of them cannot be — the rename fails, or the look for it does not answer —
    /// the output is not served, what was written of it is removed, and the other files go on.
    /// </summary>
    [Theory]
    [InlineData(false)]   // the rename fails
    [InlineData(true)]    // the look for the file does not answer
    public async Task An_output_one_of_whose_merged_files_cannot_be_put_away_is_not_served_and_holds_no_other_file(bool look)
    {
        var (output, sources, _, other, rows) = AnUnfinishedMerge();
        await using var engine = await StartAsync();
        var    moved = engine._keepMigratedCopy;
        string stuck = sources[1] + ".old";
        if (look) StorageEngine.LookFailsForTest.Value = p => p == stuck;
        else
            engine._keepMigratedCopy = (from, to) =>
            {
                if (from == stuck) throw new IOException("the file is held");
                moved(from, to);
            };
        try
        {
            Assert.Equal(1, (await PassAsync(engine)).Migrated);   // the file of no merge: the newest

            var pass = await PassAsync(engine);
            Assert.Equal((0, false, "a file of its merge that cannot be moved"), (pass.Migrated, pass.PutOff, pass.WaitsFor));
            Assert.Equal(other, Assert.Single(engine.ListSegments()).FilePath);
            Assert.Empty(Directory.GetFiles(SegDir, "*.tmp"));
            Assert.True(File.Exists(output + ".old"));
            Assert.True(File.Exists(stuck));
        }
        finally
        {
            StorageEngine.LookFailsForTest.Value = null;
            engine._keepMigratedCopy = moved;
        }

        engine.MigrationRetryAfter = TimeSpan.Zero;
        await AllPassesAsync(engine);
        Assert.Equal(new[] { output, other }.Order(StringComparer.Ordinal), engine.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
        Assert.Equal(rows.Select(Stored.Of), Served(engine));   // each once
    }

    // ── The record of deletions ──────────────────────────────────────────────

    /// <summary>
    /// While the deletions a stopped server left unfinished cannot be read, nothing says which
    /// preview is about to become one: no file is written until they can be.
    /// </summary>
    [Fact]
    public async Task While_the_deletions_a_stopped_server_left_cannot_be_read_no_file_is_written()
    {
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        // A deletion that was running when the server stopped — of another time than the file's — and a row of its record that is no file's.
        var before = new LogDeletionStore(new ServerOptions { DataDirectory = _dir });
        before.Begin(
            DateTimeOffset.UtcNow, "admin", "service:pay", _base - 2 * TimeSpan.TicksPerHour, _base - TimeSpan.TicksPerHour, false, 1,
            [new HeldFile(new SegmentKey(new NodeId(Node), new SegmentId(99)), 1, 0, 1, 1, 1)]);
        Sql("UPDATE log_deletion_files SET node = -node - 1");

        await using var engine = await StartAsync(deletions: true, compiler: new Compiler());
        Assert.True(engine.DeletionsUnread);
        var held = await PassAsync(engine);
        Assert.Equal((0, 1, true, "the record of deletions"), (held.Migrated, held.Waiting, held.PutOff, held.WaitsFor));
        Assert.True(File.Exists(file + ".old"));
        Assert.Empty(Directory.GetFiles(SegDir, "*.tmp"));

        Sql("UPDATE log_deletion_files SET node = -node - 1");
        engine._holdsRetryAt = 0;
        Assert.Equal(1, (await PassAsync(engine)).Migrated);
    }

    /// <summary>The deletions are asked of every file as it is written. While their record cannot be read, no file is.</summary>
    [Fact]
    public async Task While_the_record_of_deletions_cannot_be_read_no_file_is_written()
    {
        var rows = Rows(0, 20);
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, rows);
        await using var engine = await StartAsync(deletions: true, compiler: new Compiler());
        var done = engine.DeletionStore!.Begin(DateTimeOffset.UtcNow, "admin", "service:pay", rows[0].Ticks, rows[^1].Ticks, false, 0, []);
        engine.DeletionStore.SetState(done.Id, LogDeletionState.Done, DateTimeOffset.UtcNow);
        Assert.False(engine.DeletionsUnread);   // what a stopped server left is read: nothing

        Sql("ALTER TABLE log_deletions RENAME COLUMN state TO state_was");
        var held = await PassAsync(engine);
        Assert.Equal((0, 1, true, "the record of deletions"), (held.Migrated, held.Waiting, held.PutOff, held.WaitsFor));
        Assert.Empty(engine.ListSegments());
        Assert.Empty(Directory.GetFiles(SegDir, "*.tmp"));

        Sql("ALTER TABLE log_deletions RENAME COLUMN state_was TO state");
        Assert.Equal(1, (await PassAsync(engine)).Migrated);
    }

    /// <summary>
    /// A file waits for a preview because what it will hide is recorded nowhere yet. A deletion that
    /// has begun is recorded: it is asked of the rows, and waited for by nothing.
    /// </summary>
    [Fact]
    public async Task A_deletion_that_has_begun_is_no_preview_to_wait_for_and_is_asked_of_the_rows()
    {
        var rows = Rows(0, 40, static n => n % 2 == 0 ? "pay" : "cart");
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, rows);
        await using var engine = await StartAsync(deletions: true, compiler: new Compiler());

        // A served file with an event of the service: what the preview holds, and the deletion begins with.
        Assert.True(engine.TryWrite(new LogEventHeader
        {
            Id                       = new Ameto.Core.EventId(0u, 5000u).RawValue,
            TimestampUtcTicks        = _base - TimeSpan.TicksPerMinute,
            Level                    = LogLevel.Information,
            MessageTemplatePoolIndex = engine.TemplatePool.Intern("evt {n}"),
            ServiceNamePoolIndex     = engine.TemplatePool.Intern("pay"),
        }, Props(5000)));
        await engine.FlushHotTierAsync();

        var (from, to) = (DateTimeOffset.MinValue, DateTimeOffset.MaxValue);
        var preview = await engine.HoldForPreviewAsync(new OfService("pay", from.UtcTicks, to.UtcTicks), from, to);
        Assert.NotNull(preview);
        Assert.True(engine.NarrowPreview(preview.Value.Token, [.. preview.Value.Files.Select(static seg => HeldFile.Of(seg, 1))]));
        engine.BeginDeletion(preview.Value.Token, "tester", "service:pay", from.UtcTicks, to.UtcTicks, allStored: false, 1, DateTimeOffset.UtcNow);

        var pass = await PassAsync(engine);
        Assert.Equal((1, 20L, 20L), (pass.Migrated, pass.Events, pass.LeftOut));
    }

    [Fact]
    public async Task A_preview_whose_time_has_run_out_holds_no_file()
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        await using var engine = await StartAsync(deletions: true, compiler: new Compiler());
        engine.PreviewHoldTime = TimeSpan.FromSeconds(-1);   // let go before it is given
        Assert.NotNull(await engine.HoldForPreviewAsync(new Nothing(), DateTimeOffset.MinValue, DateTimeOffset.MaxValue));

        Assert.Equal(1, (await PassAsync(engine)).Migrated);
    }

    // ── The step that puts the new file in place ─────────────────────────────

    /// <summary>
    /// The move and the catalog's entry are one step for an import. A segment a peer sends between
    /// the write and that step keeps the key and the name: what this pass wrote is removed, and the
    /// old file is a copy of the peer's.
    /// </summary>
    [Fact]
    public async Task A_segment_a_peer_sends_while_the_file_is_written_keeps_its_place_and_the_old_file_is_its_copy()
    {
        var rows = Rows(0, 40);
        string peerDir = Path.Combine(_dir, "peer");
        string sent    = Path.Combine(_dir, "sent.seg");
        {
            string theirs = OldFormatSegmentFile.Write(Path.Combine(peerDir, "segments"), 7, node: 7, id: 12, rows, replica: true);
            await using var peer = await StartAsync(dir: peerDir);
            Assert.Equal(1, (await PassAsync(peer)).Migrated);
            File.Copy(theirs, sent);
        }

        string file = OldFormatSegmentFile.Write(SegDir, 7, node: 7, id: 12, rows, replica: true);
        await using var engine = await StartAsync();
        bool arrived = false;
        engine._beforeMigrationCommit = _ =>
        {
            Assert.Equal(SegmentImportOutcome.Registered, engine.ImportSegment(sent, file));
            arrived = true;
        };

        var pass = await PassAsync(engine);
        Assert.True(arrived);
        Assert.Equal((0, 1, 0, ""), (pass.Migrated, pass.Settled, pass.Waiting, pass.WaitsFor));
        Assert.Equal(file, Assert.Single(engine.ListSegments()).FilePath);
        Assert.Equal(rows.Select(Stored.Of), Served(engine));   // once: the peer's
        Assert.True(File.Exists(file + ".migrated"));
        Assert.False(File.Exists(file + ".old"));
        Assert.Empty(Directory.GetFiles(SegDir, "*.tmp"));
    }

    /// <summary>A step that fails — a file stands under the name by then — leaves nothing of what was written, and the file is tried again.</summary>
    [Fact]
    public async Task A_new_file_that_cannot_be_put_in_place_is_removed_and_the_old_one_is_tried_again()
    {
        var    rows = Rows(0, 20);
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, rows);
        await using var engine = await StartAsync();
        engine.MigrationRetryAfter    = TimeSpan.Zero;
        engine._beforeMigrationCommit = _ => File.WriteAllBytes(file, [1, 2, 3]);

        var pass = await PassAsync(engine);
        Assert.Equal((0, 1, 0, false, "a failure of the moment"), (pass.Migrated, pass.Waiting, pass.Left, pass.PutOff, pass.WaitsFor));
        Assert.Empty(Directory.GetFiles(SegDir, "*.tmp"));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(file));
        Assert.True(File.Exists(file + ".old"));
        Assert.Empty(engine.ListSegments());

        engine._beforeMigrationCommit = null;
        File.Delete(file);
        Assert.Equal(1, (await PassAsync(engine)).Migrated);
        Assert.Equal(rows.Select(Stored.Of), Served(engine));
    }

    /// <summary>A file that is gone between the listing and the write — retention's — is no failure: nothing is said of it, and nothing waits.</summary>
    [Fact]
    public async Task A_file_gone_since_the_pass_listed_it_is_no_failure()
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 20));
        var log = new Entries();
        await using var engine = await StartAsync(log, arm: static e => e._beforeMigrationWrite = static path => File.Delete(path));

        var pass = await PassAsync(engine);
        Assert.Equal((0, 0, 0, false, ""), (pass.Migrated, pass.Waiting, pass.Left, pass.PutOff, pass.WaitsFor));
        Assert.Empty(Directory.GetFiles(SegDir, "*.tmp"));
        Assert.Empty(engine.ListSegments());
        Assert.DoesNotContain(log.Snapshot(), static e => e.Level >= MsLogLevel.Warning && e.Message.StartsWith("Log migration", StringComparison.Ordinal));

        var next = await PassAsync(engine);
        Assert.Equal((0, 0, 0, false), (next.Migrated, next.Waiting, next.Left, next.PutOff));
    }

    /// <summary>The ends of a deletion's range are its own: one that ends at a file's first event, or begins at its last, is asked of that event.</summary>
    [Theory]
    [InlineData(true)]    // ends at the file's first event
    [InlineData(false)]   // begins at its last
    public async Task A_deletion_that_meets_a_file_at_one_event_is_asked_of_that_event(bool first)
    {
        var rows = Rows(0, 20, service: static _ => "pay");
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, rows);
        await using var engine = await StartAsync(deletions: true, compiler: new Compiler());
        long at   = first ? rows[0].Ticks : rows[^1].Ticks;
        var  done = engine.DeletionStore!.Begin(
            DateTimeOffset.UtcNow, "admin", "service:pay", first ? at - TimeSpan.TicksPerHour : at, first ? at : at + TimeSpan.TicksPerHour, false, 1, []);
        engine.DeletionStore.SetState(done.Id, LogDeletionState.Done, DateTimeOffset.UtcNow);

        var pass = await PassAsync(engine);
        Assert.Equal((1, 19L, 1L), (pass.Migrated, pass.Events, pass.LeftOut));
        Assert.Equal(rows.Where(r => r.Ticks != at).Select(Stored.Of), Served(engine));
    }

    // ── The files of a merge the release before left unfinished: what cannot be read ──

    /// <summary>
    /// A merged file whose first bytes cannot be read goes as the merge's other files do — with the
    /// kept copies, once the output is served: nothing says it is another segment under that name.
    /// </summary>
    [Fact]
    public async Task A_merged_file_that_cannot_be_read_goes_with_the_copies_as_the_others_do()
    {
        var (output, sources, _, other, rows) = AnUnfinishedMerge();
        byte[] bytes = File.ReadAllBytes(sources[0]);
        bytes[38] = 99;   // its lowest level: none there is
        File.WriteAllBytes(sources[0], bytes);

        await using var engine = await StartAsync();
        await AllPassesAsync(engine);

        Assert.Equal(new[] { output, other }.Order(StringComparer.Ordinal), engine.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
        Assert.Equal(rows.Select(Stored.Of), Served(engine));   // each once
        Assert.True(File.Exists(sources[0] + ".migrated"));
        Assert.False(File.Exists(sources[0] + ".old"));
        Assert.Equal(0, (await PassAsync(engine)).Left);
    }

    /// <summary>
    /// An output whose first bytes cannot be read just now — a holder that lets nothing read the
    /// file — says nothing of what it is: it is not ruled out, and the files of its merge wait with it.
    /// </summary>
    [Fact]
    public async Task An_output_that_cannot_be_read_just_now_is_not_ruled_out()
    {
        var (output, _, manifest, other, rows) = AnUnfinishedMerge();
        await using var engine = await StartAsync(arm: static e => e.MigrationRetryAfter = TimeSpan.Zero);

        using (new FileStream(output + ".old", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var held = await PassAsync(engine);
            Assert.Equal((1, 2, 1), (held.Migrated, held.Waiting, held.Left));   // the file of no merge is written; the two merged files wait
            Assert.NotEqual(0, new FileInfo(manifest).Length);
        }

        await AllPassesAsync(engine);
        Assert.Equal(new[] { output, other }.Order(StringComparer.Ordinal), engine.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
        Assert.Equal(rows.Select(Stored.Of), Served(engine));   // each once
    }

    /// <summary>
    /// An output whose rewrite failed for a reason of the moment is left until the next start and
    /// is not ruled out: the files it was merged from wait with it, and the next start writes it.
    /// </summary>
    [Fact]
    public async Task An_output_that_failed_for_the_moment_is_not_ruled_out_and_the_next_start_writes_it()
    {
        var (output, sources, manifest, other, rows) = AnUnfinishedMerge();
        await using (var engine = await StartAsync(arm: e =>
        {
            e.MigrationRetryAfter   = TimeSpan.Zero;
            e.MigrationStrikes      = 2;
            e._beforeMigrationWrite = path => { if (path == output + ".old") throw new IOException("the disk said no"); };
        }))
        {
            Assert.Equal(1, (await PassAsync(engine)).Migrated);                            // the file of no merge
            Assert.Equal("a failure of the moment", (await PassAsync(engine)).WaitsFor);
            Assert.Equal(1, (await PassAsync(engine)).Left);                                // left until the next start

            var pass = await PassAsync(engine);
            Assert.Equal((0, 2, 1, true, "a merge of the release before, whose output is not written again yet"),
                         (pass.Migrated, pass.Waiting, pass.Left, pass.PutOff, pass.WaitsFor));
            Assert.NotEqual(0, new FileInfo(manifest).Length);
            Assert.All(sources, static s => Assert.True(File.Exists(s + ".old")));
            Assert.Equal(other, Assert.Single(engine.ListSegments()).FilePath);
        }

        await using var next = await StartAsync();
        await AllPassesAsync(next);
        Assert.Equal(new[] { output, other }.Order(StringComparer.Ordinal), next.ListSegments().Select(static s => s.FilePath).Order(StringComparer.Ordinal));
        Assert.Equal(rows.Select(Stored.Of), Served(next));   // each once
    }

    /// <summary>A manifest that is gone between its listing and its read is no manifest that cannot be read: the pass goes on.</summary>
    [Fact]
    public async Task A_merge_manifest_gone_since_it_was_listed_puts_no_pass_off()
    {
        AnUnfinishedMerge();
        await using var engine = await StartAsync();
        engine._readMergeManifest = static _ => throw new FileNotFoundException("gone since the listing");

        var pass = await PassAsync(engine);
        Assert.Equal((1, false), (pass.Migrated, pass.PutOff));
    }

    /// <summary>A start that cannot look for the kept copy of a merge's output keeps the manifest: a look that fails is not an absence.</summary>
    [Fact]
    public async Task A_start_that_cannot_look_for_the_copy_of_a_merge_s_output_keeps_its_manifest()
    {
        var (output, _, manifest, _, _) = AnUnfinishedMerge();
        await using (var engine = await StartAsync())
            await AllPassesAsync(engine);
        File.Delete(output);   // the segment written from the output is gone since; its old file is kept as a copy

        StorageEngine.LookFailsForTest.Value = p => p == output + ".migrated";
        try
        {
            await using var next = await StartAsync();
            Assert.True(File.Exists(manifest));
        }
        finally { StorageEngine.LookFailsForTest.Value = null; }
    }

    // ── The storage limit ────────────────────────────────────────────────────

    /// <summary>
    /// On a disk that does not give back what is removed, a copy that went for the free space is
    /// owed by the disk as a log file is: no log file is removed for the same shortfall.
    /// </summary>
    [Fact]
    public async Task What_a_removed_copy_does_not_give_back_is_not_asked_of_the_log_files()
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(100, 200));
        OldFormatSegmentFile.Write(SegDir, 7, Node, 6, Rows(0, 200));
        await using var engine = await StartAsync();
        await AllPassesAsync(engine);
        Assert.Equal(2, Directory.GetFiles(SegDir, "*.migrated").Length);

        engine._volumeAvailableBytes = static _ => 1_000_000;   // whatever is removed
        engine._volumeTotalBytes     = static _ => 1L << 40;
        var limit = new StorageLimitSettings(true, StorageLimitSettings.MaxBytes, 1_000_001);   // a byte short of what is to be kept free
        var now   = DateTimeOffset.UtcNow.AddDays(2);                                // past the day a limit never takes

        for (int pass = 0; pass < 2; pass++)   // the second: the same shortfall, and the disk owes what the copy took
        {
            var run = Assert.IsType<StorageLimitRun>(await engine.EnforceStorageLimitAsync(limit, now, CancellationToken.None));
            Assert.Equal(0, run.RemovedFiles);
            Assert.Single(Directory.GetFiles(SegDir, "*.migrated"));
            Assert.Equal(2, engine.ListSegments().Count);
        }
    }

    /// <summary>
    /// While a kept copy is left no log file goes for the limit, also where the disk owes space
    /// from an earlier pass. A copy that is as large as what is owed writes it off as the disk
    /// rises, and the next pass finds the limit passed as before it: the next copy goes, not a log
    /// file. One that is smaller leaves the rest owed, and the limit holds with a copy left. The
    /// plan an administrator is shown says the same before a pass does it.
    /// </summary>
    [Theory]
    [InlineData(100, 200, 200, 0)]
    [InlineData(400, 60, 330, 1)]
    public async Task No_log_file_goes_while_a_copy_is_left_also_where_the_disk_owed_space(int first, int second, int third, int copiesLeft)
    {
        int[] rows = [first, second, third];
        for (int i = 0; i < 3; i++) OldFormatSegmentFile.Write(SegDir, 7, Node, (ulong)(5 + i), Rows(i * 1000, rows[i]));
        await using var engine = await StartAsync();
        await AllPassesAsync(engine);

        // The order they go in is by when each file's events were served again: said here.
        string[] copies = Directory.GetFiles(SegDir, "*.migrated").Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(3, copies.Length);
        long[] bytes = copies.Select(static c => new FileInfo(c).Length).ToArray();
        for (int i = 0; i < 3; i++) File.SetLastWriteTimeUtc(copies[i], DateTime.UtcNow.AddHours(-3 + i));
        if (copiesLeft == 0)
            Assert.True(bytes[1] >= bytes[0] && bytes[2] >= bytes[0], string.Join(", ", bytes));
        else
            Assert.True(bytes[1] < bytes[0] / 2 && bytes[2] < bytes[0] && bytes[1] + 2 * bytes[2] >= bytes[0], string.Join(", ", bytes));

        // A disk that never gives back the first copy, and gives back the others as they go.
        const long Free = 1_000_000;
        engine._volumeAvailableBytes = _ => Free + (File.Exists(copies[1]) ? 0 : bytes[1]) + (File.Exists(copies[2]) ? 0 : bytes[2]);
        engine._volumeTotalBytes     = static _ => 1L << 40;
        var now = DateTimeOffset.UtcNow.AddDays(2);   // past the day a limit never takes

        var run = Assert.IsType<StorageLimitRun>(await engine.EnforceStorageLimitAsync(
            new StorageLimitSettings(true, StorageLimitSettings.MaxBytes, Free + 1), now, CancellationToken.None));
        Assert.Equal((0, bytes[0]), (run.RemovedFiles, run.UnfreedBytes));
        Assert.Equal([false, true, true], copies.Select(File.Exists));

        // More is to be kept free now, by exactly what the second copy takes.
        var more = new StorageLimitSettings(true, StorageLimitSettings.MaxBytes, Free + bytes[0] + bytes[1]);
        var plan = engine.PlanStorageLimit(more, now);
        Assert.Equal((0, null), (plan.Files, plan.Unkept));
        Assert.Equal([false, true, true], copies.Select(File.Exists));   // a plan removes nothing

        for (int pass = 0; pass < 2; pass++)
        {
            run = Assert.IsType<StorageLimitRun>(await engine.EnforceStorageLimitAsync(more, now, CancellationToken.None));
            Assert.Equal(0, run.RemovedFiles);
            Assert.Equal(pass == 0 ? 1 : copiesLeft, copies.Count(File.Exists));   // the first takes what is needed, and no more
            Assert.Equal((0, null), (engine.PlanStorageLimit(more, now).Files, engine.PlanStorageLimit(more, now).Unkept));
        }
        Assert.Equal(3, engine.ListSegments().Count);
    }

    /// <summary>A disk that has given back only a part of a copy the moment after it went owes the rest: it is not asked of the log files.</summary>
    [Fact]
    public async Task A_disk_that_gives_a_copy_s_space_back_by_and_by_costs_no_log_file()
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 300));
        await using var engine = await StartAsync();
        await AllPassesAsync(engine);
        string copy  = Assert.Single(Directory.GetFiles(SegDir, "*.migrated"));
        long   bytes = new FileInfo(copy).Length;

        const long Free = 1_000_000;
        engine._volumeAvailableBytes = _ => Free + (File.Exists(copy) ? 0 : bytes * 6 / 10);
        engine._volumeTotalBytes     = static _ => 1L << 40;

        var run = Assert.IsType<StorageLimitRun>(await engine.EnforceStorageLimitAsync(
            new StorageLimitSettings(true, StorageLimitSettings.MaxBytes, Free + bytes), DateTimeOffset.UtcNow.AddDays(2), CancellationToken.None));
        Assert.False(File.Exists(copy));
        Assert.Equal((0, null, bytes), (run.RemovedFiles, run.Unkept, run.UnfreedBytes));
        Assert.Single(engine.ListSegments());
    }

    /// <summary>
    /// What the copies do not cover is asked of the log files in the same pass, and no more than
    /// that: the copies' bytes count towards it, in the pass and in the plan, and are not among what
    /// is said of the log files.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_the_copies_do_not_cover_is_asked_of_the_log_files_in_the_same_pass(bool bySize)
    {
        for (uint id = 5; id < 8; id++) OldFormatSegmentFile.Write(SegDir, 7, Node, id, Rows((int)id * 300, 200));
        await using var engine = await StartAsync();
        await AllPassesAsync(engine);
        long copies = Directory.GetFiles(SegDir, "*.migrated").Sum(static c => new FileInfo(c).Length);
        var  oldest = engine.ListSegments().OrderBy(static s => s.MaxTimestampTicks).First();
        long total  = engine.MeasureLogDisk().Total;

        engine._volumeAvailableBytes = static _ => 1_000_000;
        engine._volumeTotalBytes     = static _ => 1L << 40;
        var limit = bySize ? new StorageLimitSettings(true, total - copies - 1, 0)
                           : new StorageLimitSettings(true, StorageLimitSettings.MaxBytes, 1_000_000 + copies + 1);
        var now   = DateTimeOffset.UtcNow.AddDays(2);

        var plan = engine.PlanStorageLimit(limit, now);
        Assert.Equal((1, oldest.CompressedBytes, null), (plan.Files, plan.Bytes, plan.Unkept));

        var run = Assert.IsType<StorageLimitRun>(await engine.EnforceStorageLimitAsync(limit, now, CancellationToken.None));
        Assert.Equal((1, oldest.CompressedBytes, total - copies, null), (run.RemovedFiles, run.RemovedBytes, run.LogBytes, run.Unkept));
        Assert.Equal(bySize ? 0 : copies + oldest.CompressedBytes, run.UnfreedBytes);
        Assert.Empty(Directory.GetFiles(SegDir, "*.migrated"));
        Assert.Equal(2, engine.ListSegments().Count);
        Assert.DoesNotContain(engine.ListSegments(), s => s.Id == oldest.Id);
    }

    /// <summary>
    /// A pass that does not come to its end leaves what it removed owed by the disk all the same:
    /// where the disk has given nothing back, the next one does not ask for that space again.
    /// </summary>
    [Fact]
    public async Task What_a_pass_removed_before_it_failed_is_owed_by_the_disk()
    {
        for (uint id = 5; id < 7; id++) OldFormatSegmentFile.Write(SegDir, 7, Node, id, Rows((int)id * 300, 200));
        await using var engine = await StartAsync();
        await AllPassesAsync(engine);
        long copies = Directory.GetFiles(SegDir, "*.migrated").Sum(static c => new FileInfo(c).Length);
        engine._volumeAvailableBytes = static _ => 1_000_000;
        engine._volumeTotalBytes     = static _ => 1L << 40;
        var now = DateTimeOffset.UtcNow.AddDays(2);

        int asked = 0;
        engine._deleteOldFormatFile = path =>
        {
            if (asked++ > 0) throw new InvalidOperationException("the pass fails here");
            File.Delete(path);
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.EnforceStorageLimitAsync(
            new StorageLimitSettings(true, StorageLimitSettings.MaxBytes, 1_000_000 + copies), now, CancellationToken.None));
        engine._deleteOldFormatFile = File.Delete;
        string left  = Assert.Single(Directory.GetFiles(SegDir, "*.migrated"));
        long   freed = copies - new FileInfo(left).Length;

        var run = Assert.IsType<StorageLimitRun>(await engine.EnforceStorageLimitAsync(
            new StorageLimitSettings(true, StorageLimitSettings.MaxBytes, 1_000_000 + freed), now, CancellationToken.None));
        Assert.Equal((0, freed), (run.RemovedFiles, run.UnfreedBytes));
        Assert.True(File.Exists(left));
        Assert.Equal(2, engine.ListSegments().Count);
    }

    /// <summary>
    /// A file that is no copy and does not answer for its length is left out of the count, and the pass goes on: only the
    /// copies have to be known before a log file goes.
    /// </summary>
    [Theory]
    [InlineData(".seg.old")]
    [InlineData(".seg.corrupt")]
    public async Task Another_file_without_a_length_does_not_stop_the_limit(string ends)
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 200));
        var log = new LimitLog();
        await using var engine = await StartAsync(log);
        await AllPassesAsync(engine);
        string silent = Path.Combine(SegDir, "0-996-1-2" + ends);
        File.WriteAllBytes(silent, new byte[900]);
        engine._volumeAvailableBytes = static _ => 1_000_000;
        engine._volumeTotalBytes     = static _ => 1L << 40;
        var limit = new StorageLimitSettings(true, StorageLimitSettings.MaxBytes, 1_000_001);

        StorageEngine.ListFailsForTest.Value = path => path == silent;
        try
        {
            Assert.IsType<StorageLimitRun>(await engine.EnforceStorageLimitAsync(limit, DateTimeOffset.UtcNow.AddDays(2), CancellationToken.None));
        }
        finally { StorageEngine.ListFailsForTest.Value = null; }
        Assert.Empty(Directory.GetFiles(SegDir, "*.migrated"));   // the copy went for the limit
        Assert.True(File.Exists(silent));
        Assert.DoesNotContain(log.Warnings, static w => w.Contains("could not be listed", StringComparison.Ordinal));
    }

    /// <summary>
    /// While the directory cannot be listed, or a copy in it does not answer for its length, which
    /// copies are kept is not known: the pass removes nothing and is left to the next look.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task While_the_kept_copies_cannot_be_listed_no_log_file_goes_for_the_limit(bool directory)
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 200));
        var log = new LimitLog();
        await using var engine = await StartAsync(log);
        await AllPassesAsync(engine);
        engine._volumeAvailableBytes = static _ => 1_000_000;
        engine._volumeTotalBytes     = static _ => 1L << 40;
        var limit = new StorageLimitSettings(true, StorageLimitSettings.MaxBytes, 1_000_001);
        var now   = DateTimeOffset.UtcNow.AddDays(2);

        StorageEngine.ListFailsForTest.Value = path => directory ? path == SegDir : path.EndsWith(".migrated", StringComparison.Ordinal);
        try
        {
            Assert.Null(await engine.EnforceStorageLimitAsync(limit, now, CancellationToken.None));
            Assert.Null(await engine.EnforceStorageLimitAsync(limit, now, CancellationToken.None));
            Assert.Single(Directory.GetFiles(SegDir, "*.migrated"));
            Assert.Single(engine.ListSegments());
            // Said once for both passes: a limit that does nothing is not to do it in silence.
            Assert.Contains(SegDir, Assert.Single(log.Warnings, static w => w.Contains("could not be listed", StringComparison.Ordinal)), StringComparison.Ordinal);
        }
        finally { StorageEngine.ListFailsForTest.Value = null; }

        var run = Assert.IsType<StorageLimitRun>(await engine.EnforceStorageLimitAsync(limit, now, CancellationToken.None));
        // Listed once in between, a failure is a new one and is said at once. More is asked for than the pass before has just freed.
        var more = new StorageLimitSettings(true, StorageLimitSettings.MaxBytes, 1L << 30);
        StorageEngine.ListFailsForTest.Value = static _ => true;
        try { Assert.Null(await engine.EnforceStorageLimitAsync(more, now, CancellationToken.None)); }
        finally { StorageEngine.ListFailsForTest.Value = null; }
        Assert.Equal(2, log.Warnings.Count(static w => w.Contains("could not be listed", StringComparison.Ordinal)));
        Assert.Equal(0, run.RemovedFiles);
        Assert.Empty(Directory.GetFiles(SegDir, "*.migrated"));
        Assert.Single(engine.ListSegments());
    }

    /// <summary>
    /// An old file or one set aside that does not answer for its length is left out of the count, and
    /// the pass goes on: only a kept copy makes the list unknown.
    /// </summary>
    [Fact]
    public async Task A_file_that_is_no_kept_copy_and_does_not_answer_for_its_length_stops_no_pass()
    {
        OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 200));
        await using var engine = await StartAsync();
        await AllPassesAsync(engine);
        File.WriteAllBytes(Path.Combine(SegDir, "a.seg.old"), new byte[100]);
        File.WriteAllBytes(Path.Combine(SegDir, "b.seg.corrupt"), new byte[100]);
        engine._volumeAvailableBytes = static _ => 1_000_000;
        engine._volumeTotalBytes     = static _ => 1L << 40;
        var limit = new StorageLimitSettings(true, StorageLimitSettings.MaxBytes, 1_000_001);

        StorageEngine.ListFailsForTest.Value = static path => path.EndsWith("a.seg.old", StringComparison.Ordinal) || path.EndsWith("b.seg.corrupt", StringComparison.Ordinal);
        try
        {
            Assert.IsType<StorageLimitRun>(await engine.EnforceStorageLimitAsync(limit, DateTimeOffset.UtcNow.AddDays(2), CancellationToken.None));
            Assert.Empty(Directory.GetFiles(SegDir, "*.migrated"));   // the need is met by the copy
        }
        finally { StorageEngine.ListFailsForTest.Value = null; }
    }

    private sealed class LimitLog : ILogger<StorageEngine>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            if (level == Microsoft.Extensions.Logging.LogLevel.Warning) lock (Warnings) Warnings.Add(format(state, error));
        }
    }

    /// <summary>The service asks the storage limit in force before each file: while it is passed none is written, and once it holds the file is.</summary>
    [Fact]
    public async Task The_service_writes_no_file_while_the_storage_limit_in_force_is_passed()
    {
        string file = OldFormatSegmentFile.Write(SegDir, 7, Node, 5, Rows(0, 30));
        await using var engine = await StartAsync();
        engine._volumeAvailableBytes = static _ => 1_000_000;
        engine._volumeTotalBytes     = static _ => 1L << 40;

        var limit = new StorageLimitStore(new ServerOptions { DataDirectory = _dir }, NullLogger<StorageLimitStore>.Instance);
        limit.Set(new StorageLimitSettings(true, StorageLimitSettings.MaxBytes, 1_000_001));   // a byte short of what is to be kept free
        var service = new LogMigrationBackgroundService(engine, limit, NullLogger<LogMigrationBackgroundService>.Instance)
        {
            FirstPassDelay = TimeSpan.Zero,
            LeastRest      = TimeSpan.FromMilliseconds(1),
            MostRest       = TimeSpan.FromMilliseconds(5),
            PutOff         = TimeSpan.FromMilliseconds(5),
            Idle           = TimeSpan.FromMilliseconds(20),
        };
        await service.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => service.Passes >= 3, Timeout), "the service did not look");
            Assert.Empty(engine.ListSegments());
            Assert.True(File.Exists(file + ".old"));
            var state = engine.OldFormatMigration;
            Assert.Equal(("waiting", "the storage limit", 1), (state.State, state.WaitsFor, state.WaitingFiles));

            limit.Set(new StorageLimitSettings(false, StorageLimitSettings.MaxBytes, 1_000_001));
            Assert.True(SpinWait.SpinUntil(() => engine.ListSegments().Count == 1, Timeout), "the service did not write the file once the limit held");
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task The_service_writes_every_file_by_itself_and_then_only_looks()
    {
        for (uint id = 5; id < 9; id++) OldFormatSegmentFile.Write(SegDir, 7, Node, id, Rows((int)id * 100, 30));
        await using var engine = await StartAsync();

        var opts    = new ServerOptions { DataDirectory = _dir };
        var service = new LogMigrationBackgroundService(
            engine, new StorageLimitStore(opts, NullLogger<StorageLimitStore>.Instance), NullLogger<LogMigrationBackgroundService>.Instance)
        {
            FirstPassDelay = TimeSpan.Zero,
            LeastRest      = TimeSpan.FromMilliseconds(1),
            MostRest       = TimeSpan.FromMilliseconds(5),
            PutOff         = TimeSpan.FromMilliseconds(5),
            Idle           = TimeSpan.FromMilliseconds(20),
        };
        await service.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => engine.ListSegments().Count == 4 && engine.OldFormatMigration.State == "idle", Timeout),
                        "the service did not write the four files");
            int passes = service.Passes;
            Assert.True(SpinWait.SpinUntil(() => service.Passes > passes, Timeout), "the service stopped looking");
        }
        finally { await service.StopAsync(CancellationToken.None); }

        Assert.Equal(120, Served(engine).Count);
        Assert.Equal(4, Directory.GetFiles(SegDir, "*.migrated").Length);
    }

    /// <summary>
    /// The service is unhurried, and never busy with nothing: after a file it rests as long as the
    /// file took, within its two bounds; after a pass that was put off, a little; with files that
    /// wait and none put off, the least — the next is looked for; and with nothing to write, or
    /// turned off, as long as it rests when idle — a host with the migration off and old files on
    /// disk is not looked at once a second for as long as it runs.
    /// </summary>
    [Fact]
    public async Task The_service_rests_by_what_the_pass_did()
    {
        await using var engine = await StartAsync();
        var service = new LogMigrationBackgroundService(
            engine, new StorageLimitStore(new ServerOptions { DataDirectory = _dir }, NullLogger<StorageLimitStore>.Instance),
            NullLogger<LogMigrationBackgroundService>.Instance)
        {
            LeastRest = TimeSpan.FromSeconds(1), MostRest = TimeSpan.FromSeconds(30), PutOff = TimeSpan.FromSeconds(15), Idle = TimeSpan.FromMinutes(5),
        };
        static OldFormatMigrationPass Pass(int migrated = 0, int waiting = 0, bool putOff = false) => new(migrated, 0, 0, 0, waiting, 0, putOff, "");

        // After a file: as long as it took, between the least and the most.
        Assert.Equal(TimeSpan.FromSeconds(7), service.RestAfter(Pass(migrated: 1, waiting: 3), TimeSpan.FromSeconds(7), enabled: true));
        Assert.Equal(TimeSpan.FromSeconds(1), service.RestAfter(Pass(migrated: 1, waiting: 3), TimeSpan.FromMilliseconds(40), enabled: true));
        Assert.Equal(TimeSpan.FromSeconds(30), service.RestAfter(Pass(migrated: 1), TimeSpan.FromMinutes(4), enabled: true));
        // Put off: a little, whatever waits.
        Assert.Equal(TimeSpan.FromSeconds(15), service.RestAfter(Pass(waiting: 3, putOff: true), TimeSpan.Zero, enabled: true));
        // A file that was not one to write, and others wait: the next at once.
        Assert.Equal(TimeSpan.FromSeconds(1), service.RestAfter(Pass(waiting: 3), TimeSpan.Zero, enabled: true));
        // Nothing waits.
        Assert.Equal(TimeSpan.FromMinutes(5), service.RestAfter(Pass(), TimeSpan.Zero, enabled: true));
        // Turned off: the files wait, and nobody waits for them.
        Assert.Equal(TimeSpan.FromMinutes(5), service.RestAfter(Pass(waiting: 3), TimeSpan.Zero, enabled: false));
        Assert.Equal(TimeSpan.FromMinutes(5), service.RestAfter(Pass(), TimeSpan.Zero, enabled: false));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private sealed class Stop : Exception;

    /// <summary>Hides nothing: a preview that only holds the files.</summary>
    private sealed class Nothing : EventVeil
    {
        public override bool Hides(LogEvent ev) => false;
    }

    /// <summary>The events of one service in a range.</summary>
    private sealed class OfService(string service, long fromTicks, long toTicks) : EventVeil
    {
        public override bool Hides(LogEvent ev) =>
            ev.ServiceName == service && ev.Timestamp.UtcTicks >= fromTicks && ev.Timestamp.UtcTicks <= toTicks;
    }

    /// <summary>Reads <c>service:name</c>, and nothing else.</summary>
    private sealed class Compiler : IEventVeilCompiler
    {
        public EventVeil Compile(string filter, long fromTicks, long toTicks) =>
            filter.StartsWith("service:", StringComparison.Ordinal)
                ? new OfService(filter["service:".Length..], fromTicks, toTicks)
                : throw new FormatException("not a filter this reads");
    }

    /// <summary>An event as a file holds it: every field a reader is given, the payloads as their bytes.</summary>
    private sealed record Stored(
        ulong Id, long Ticks, LogLevel Level, ulong TraceHi, ulong TraceLo, ulong Span, string Template, string Service, string Props, string Exception)
    {
        public static Stored Of(OldRow r) => new(
            r.Id, r.Ticks, r.Level, r.TraceHi, r.TraceLo, r.Span, r.Template, r.Service ?? "",
            Convert.ToHexString(r.Properties ?? []), Convert.ToHexString(r.Exception ?? []));
    }

    private static byte[] Props(int n)
    {
        var buf = new ArrayBufferWriter<byte>(64);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(2);
        w.Write("key"); w.Write("wallet:" + n);
        w.Write("n");   w.Write((long)n);
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    private static readonly byte[] Boom = MessagePackSerializer.Serialize("System.InvalidOperationException: boom\n   at Svc.Run()");

    /// <summary>An exception as it is stored — a map of its type and its stack — of exactly <paramref name="bytes"/>.</summary>
    private static byte[] ExceptionOf(int bytes)
    {
        var buf = new ArrayBufferWriter<byte>(bytes);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(2);
        w.Write("type"); w.Write("System.InvalidOperationException");
        w.Write("stk");
        w.Flush();
        w = new MessagePackWriter(buf);
        int header = bytes - buf.WrittenCount > 65_540 ? 5 : 3;
        w.Write(new string('s', bytes - buf.WrittenCount - header));
        w.Flush();
        Assert.Equal(bytes, buf.WrittenCount);
        return buf.WrittenSpan.ToArray();
    }

    /// <summary>An exception cut to <paramref name="limit"/> as the engine cuts one.</summary>
    private static byte[] CutTo(byte[] exception, int limit)
    {
        byte[] rented = EventTextCut.CutException(exception, limit, out int length, out _);
        try { return rented.AsSpan(0, length).ToArray(); }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    /// <summary>Event <paramref name="n"/>: a second after the one before, with a trace on every other one and an exception from Error up.</summary>
    private OldRow Row(int n, LogLevel level = LogLevel.Information, string? service = "checkout", long? from = null) => new(
        Id:         new Ameto.Core.EventId(0u, (uint)n).RawValue,
        Ticks:      (from ?? _base) + n * TimeSpan.TicksPerSecond,
        Level:      level,
        Template:   "evt {n} of " + n % 3,
        Service:    service,
        Properties: Props(n),
        Exception:  level >= LogLevel.Error ? Boom : null,
        TraceHi:    n % 2 == 0 ? 0 : (ulong)n + 1,
        TraceLo:    n % 2 == 0 ? 0 : (ulong)n * 7 + 3,
        Span:       n % 2 == 0 ? 0 : (ulong)n + 11);

    private List<OldRow> Rows(int first, int count, Func<int, string?>? service = null, LogLevel level = LogLevel.Information, long? from = null)
    {
        var rows = new List<OldRow>(count);
        for (int n = first; n < first + count; n++) rows.Add(Row(n, level, service is null ? "checkout" : service(n), from));
        return rows;
    }

    /// <summary>
    /// The directory as the earlier release leaves it when a merge has committed and its two sources
    /// could not be unlinked yet: the output, the sources, the manifest that names them, and a file
    /// the merge did not take. Returns the paths the files have before a start sets them aside, and
    /// every event once, in order.
    /// </summary>
    private (string Output, string[] Sources, string Manifest, string Other, List<OldRow> Rows) AnUnfinishedMerge(bool damagedOutput = false)
    {
        var first  = Rows(0, 30);
        var second = Rows(30, 30);
        var other  = Rows(100, 30);
        string[] sources =
        [
            OldFormatSegmentFile.Write(SegDir, 7, Node, 10, first),
            OldFormatSegmentFile.Write(SegDir, 7, Node, 11, second),
        ];
        string output = OldFormatSegmentFile.Write(
            SegDir, 7, Node, 30, [.. first, .. second], rowsPerBlock: 20,
            block: damagedOutput ? static (n, bytes) => n == 2 ? bytes[..(bytes.Length / 2)] : bytes : null);
        string manifest = output + ".mergemanifest";
        File.WriteAllLines(manifest, sources.Select(static s => Path.GetFileName(s)));
        string apart = OldFormatSegmentFile.Write(SegDir, 7, Node, 12, other);
        return (output, sources, manifest, apart, [.. first, .. second, .. other]);
    }

    /// <summary>An engine over <paramref name="dir"/> whose maintenance stays out of the way, returned when its scan has ended.</summary>
    private async Task<StorageEngine> StartAsync(
        ILogger<StorageEngine>? log = null, bool enabled = true, int keepDays = 7, bool deletions = false,
        IEventVeilCompiler? compiler = null, int maxTextBytes = 0, Action<StorageEngine>? arm = null, string? dir = null,
        Task? scanHeldUntil = null)
    {
        var opts = new ServerOptions
        {
            DataDirectory = dir ?? _dir,
            LogMigration  = new LogMigrationOptions { Enabled = enabled, KeepOldFilesDays = keepDays },
            Ingestion     = maxTextBytes > 0
                ? new IngestionOptions { MaxEventMessageBytes = maxTextBytes, MaxEventExceptionBytes = maxTextBytes }
                : new IngestionOptions(),
        };
        var engine = new StorageEngine(
            Options.Create(opts), new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            log ?? NullLogger<StorageEngine>.Instance, maintenanceStartDelay: TimeSpan.FromHours(1), bootScanHeldUntil: scanHeldUntil)
        {
            _allowIndexlessMerge    = true,                  // no index builder is wired here
            _migrationMemoryTight   = static () => false,    // the host's memory is not the test's
            MigrationFreeFloorBytes = 0,
            MigrationMergeWait      = TimeSpan.FromSeconds(2),
            DeletionStore           = deletions ? new LogDeletionStore(opts) : null,
            VeilCompiler            = compiler,
        };
        arm?.Invoke(engine);
        if (scanHeldUntil is null) await engine.CatalogLoaded.WaitAsync(Timeout);   // a held scan is its test's to wait for
        return engine;
    }

    /// <summary>Two flushes of 25 events each, from <paramref name="from"/> on: two small files a merge takes together.</summary>
    private static async Task TwoFlushesAsync(StorageEngine engine, long from)
    {
        for (int flush = 0; flush < 2; flush++)
        {
            for (int i = 0; i < 25; i++)
                Assert.True(engine.TryWrite(new LogEventHeader
                {
                    Id                       = new Ameto.Core.EventId(0u, (uint)(1000 + flush * 25 + i)).RawValue,
                    TimestampUtcTicks        = from + (100 + flush * 25 + i) * TimeSpan.TicksPerSecond,
                    Level                    = LogLevel.Information,
                    MessageTemplatePoolIndex = engine.TemplatePool.Intern("evt {n}"),
                    ServiceNamePoolIndex     = engine.TemplatePool.Intern("checkout"),
                }, Props(1000 + flush * 25 + i)));
            await engine.FlushHotTierAsync();
        }
    }

    private static Task<OldFormatMigrationPass> PassAsync(StorageEngine engine, Func<bool>? limitPassed = null) =>
        engine.MigrateOldFormatOnceAsync(limitPassed, DateTimeOffset.UtcNow, CancellationToken.None);

    /// <summary>A pass that may write nothing — the server "is short of memory" for it — so that only what it found is read.</summary>
    private static async Task<OldFormatMigrationState> SettleOnlyAsync(StorageEngine engine)
    {
        var tight = engine._migrationMemoryTight;
        engine._migrationMemoryTight = static () => true;
        try { await PassAsync(engine); }
        finally { engine._migrationMemoryTight = tight; }
        return engine.OldFormatMigration;
    }

    /// <summary>Passes until one neither writes nor puts away a file and has none to take at once.</summary>
    private static async Task AllPassesAsync(StorageEngine engine)
    {
        for (int i = 0; i < 100; i++)
        {
            var pass = await PassAsync(engine);
            if (pass.Migrated == 0 && pass.Settled == 0 && (pass.PutOff || pass.Waiting == 0)) return;
        }
        Assert.Fail("the passes did not come to an end");
    }

    /// <summary>Runs <paramref name="sql"/> on the database the record of deletions is kept in.</summary>
    private void Sql(string sql)
    {
        using var conn = new SqliteConnection($"Data Source={Path.Combine(_dir, "Ameto.db")};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Every event the catalog's segments hold, in order.</summary>
    private static List<Stored> Served(StorageEngine engine)
    {
        var rows = new List<Stored>();
        foreach (var seg in engine.ListSegments())
        {
            using var source = MergingSegmentEventSource.Open([seg.FilePath]);
            while (source.TryReadNext(out var ev))
                rows.Add(new Stored(
                    ev.Id, ev.TimestampUtcTicks, ev.Level, ev.TraceIdHi, ev.TraceIdLo, ev.SpanId, ev.MessageTemplate, ev.ServiceName ?? "",
                    Convert.ToHexString(ev.Properties), Convert.ToHexString(ev.ExceptionPayload)));
        }
        rows.Sort(static (a, b) => a.Ticks != b.Ticks ? a.Ticks.CompareTo(b.Ticks) : a.Id.CompareTo(b.Id));
        return rows;
    }

    /// <summary>Every entry at every level, formatted.</summary>
    private sealed class Entries : ILogger<StorageEngine>
    {
        private readonly List<(MsLogLevel Level, string Message, Exception? Error)> _entries = [];

        /// <summary>A line this says true for is not taken: the logger throws, as one does whose sink cannot write.</summary>
        public Func<string, bool>? Throws { get; init; }

        public List<(MsLogLevel Level, string Message, Exception? Error)> Snapshot() { lock (_entries) return [.. _entries]; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(MsLogLevel level) => true;

        public void Log<TState>(MsLogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? error,
                                Func<TState, Exception?, string> formatter)
        {
            string message = formatter(state, error);
            if (Throws?.Invoke(message) == true) throw new IOException("the sink cannot write");
            lock (_entries) _entries.Add((level, message, error));
        }
    }
}
