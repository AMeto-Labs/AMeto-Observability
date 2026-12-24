using System.Buffers;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Core;
using Ameto.Testing;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// A despill the process died in has moved some of its block's levels into place. The next start
/// despills the block again and must not write those levels a second time, whatever has happened to
/// their files meanwhile: the boot scan registers them as ordinary segments, a merge may take one
/// into another segment before the despill — in the background, behind other blocks or a new spill —
/// gets to the block, and a failed despill's retry used to unlink every level file of the block as a
/// leftover. The despill used to ask the disk only when it ran; the start now notes which levels an
/// earlier run published, and the despill and its retry skip exactly those.
/// </summary>
public sealed class DespillHalfFlushedBlockTests : IDisposable
{
    /// <summary>Weeks back: the merge planner merges only inside a sealed bucket.</summary>
    private static readonly long Base = new DateTimeOffset(2026, 8, 20, 9, 0, 0, TimeSpan.Zero).UtcTicks;

    private const ulong Block = 9_000;

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-despill-half-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>
    /// A deletion's preview counts files, after what the server holds in memory is written to them.
    /// What waits in a block is in no file yet, and a flush does not put it there: the preview is
    /// told so at once — it neither counts without those events nor waits out its minute.
    /// </summary>
    [Fact]
    public async Task LogDeletion_preview_is_told_at_once_that_a_block_waits_to_be_despilled()
    {
        var opts = Options();
        var (spill, _) = await HalfDespilledBlockAsync(opts);

        var hold = new TaskCompletionSource();
        StorageEngine.HoldDespillForTest.Value = hold.Task;
        await using var run2 = Engine(opts);
        StorageEngine.HoldDespillForTest.Value = null;
        await run2.CatalogLoaded;
        Assert.Equal(1, run2.SpillFilesPending);
        run2.PreviewDrainWait = HangGuard;

        var asked = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(await run2.DrainToFilesAsync());
        Assert.True(asked.Elapsed < HangGuard / 2, "the answer waited for the block");

        hold.SetResult();
        WaitFor(() => run2.SpillFilesPending == 0 && !File.Exists(spill), "the block to be despilled");
        Assert.True(await run2.DrainToFilesAsync());
    }

    /// <summary>
    /// The earlier run's level is not merged before the block's despill (round-6 review R5-M2): the merge
    /// planner owns every level of a queued block, those an earlier run published included. It used to
    /// leave them to merges, which a stop before the despill turned into events stored twice (the next
    /// test). Once the block is despilled the level is a segment like any other, and merges.
    /// </summary>
    [Fact]
    public async Task A_level_an_earlier_run_published_is_not_merged_before_its_blocks_despill()
    {
        var opts = Options();
        var (spill, infoLevel) = await HalfDespilledBlockAsync(opts);

        var hold = new TaskCompletionSource();
        StorageEngine.HoldDespillForTest.Value = hold.Task;
        await using var run2 = Engine(opts);
        StorageEngine.HoldDespillForTest.Value = null;
        await run2.CatalogLoaded;
        for (int i = 150; i < 250; i++)
            Assert.True(run2.TryWrite(Header(run2, i, LogLevel.Information), Props(i), "event {n}"));
        await run2.FlushHotTierAsync();
        run2._allowIndexlessMerge = true;
        await run2.TryMergeSmallSegmentsOnceAsync(CancellationToken.None);
        Assert.True(File.Exists(infoLevel), "a merge took the level an earlier run published before its block's despill");

        hold.SetResult();
        WaitFor(() => run2.SpillFilesPending == 0 && !File.Exists(spill), "the block to be despilled");
        Assert.True(await run2.TryMergeSmallSegmentsOnceAsync(CancellationToken.None), "the level stayed out of merges after its block was despilled");
        Assert.False(File.Exists(infoLevel), "the merge left the despilled block's level in place");

        AssertEveryEventOnce(run2, 250);
    }

    /// <summary>
    /// Round-6 review R5-M2 (pre-existing): a merge took the earlier run's level while the block waited for its
    /// despill, the process stopped before that despill, and the next start — no longer finding the level on
    /// disk — wrote it again: its events twice (the round-5 reviewer's R5-5, 30 for 20). Owned until the block
    /// is published, the level is still on disk at the next start, which keeps it.
    /// </summary>
    [Fact]
    public async Task A_level_an_earlier_run_published_is_not_written_again_after_a_stop_before_the_despill()
    {
        var opts = Options();
        var (spill, _) = await HalfDespilledBlockAsync(opts);

        var hold = new TaskCompletionSource();
        StorageEngine.HoldDespillForTest.Value = hold.Task;
        var run2 = Engine(opts);
        StorageEngine.HoldDespillForTest.Value = null;
        try
        {
            await run2.CatalogLoaded;
            for (int i = 150; i < 250; i++)
                Assert.True(run2.TryWrite(Header(run2, i, LogLevel.Information), Props(i), "event {n}"));
            await run2.FlushHotTierAsync();
            run2._allowIndexlessMerge = true;
            await run2.TryMergeSmallSegmentsOnceAsync(CancellationToken.None);
        }
        finally { await run2.DisposeAsync(); }   // the despill was never let go: the stop comes before it

        await using var run3 = Engine(opts);
        await run3.CatalogLoaded;
        WaitFor(() => run3.SpillFilesPending == 0 && !File.Exists(spill), "run 3 to despill the block");
        AssertEveryEventOnce(run3, 250);
    }

    /// <summary>
    /// An event a despill cuts to the limits in force is counted by the run that writes it. Of a block
    /// an earlier run half-wrote, this run writes the levels that run did not publish, and counts the
    /// cuts of those alone: the published level keeps the events it has, as that run wrote and
    /// counted them.
    /// </summary>
    [Fact]
    public async Task The_cuts_of_a_level_an_earlier_run_published_are_not_counted_again()
    {
        Directory.CreateDirectory(_dir);
        var opts = new ServerOptions { DataDirectory = _dir, Ingestion = new IngestionOptions { MaxEventMessageBytes = 4096 } };
        var (spill, _) = await HalfDespilledBlockAsync(opts, "event {n} " + new string('t', 6000));

        await using var run2 = Engine(opts);
        await run2.CatalogLoaded;
        WaitFor(() => run2.SpillFilesPending == 0 && !File.Exists(spill), "run 2 to despill the block");

        Assert.Equal(50, run2.IngestTruncated);   // the Error level's; the Information level's were run 1's
        AssertEveryEventOnce(run2, 150);
    }

    /// <summary>
    /// The despill's own flush fails (after it has moved its Error level): its retry used to delete
    /// every level file of the block as a leftover of the failed attempt — the earlier run's
    /// Information level, a registered segment, among them — and write them all again, while the
    /// catalog still named the deleted file. It keeps that level now, and writes only the rest.
    /// </summary>
    [Fact]
    public async Task The_retry_of_a_failed_despill_keeps_the_levels_an_earlier_run_published()
    {
        var opts = Options();
        var (spill, infoLevel) = await HalfDespilledBlockAsync(opts);
        var infoWritten = File.GetLastWriteTimeUtc(infoLevel);

        var hold = new TaskCompletionSource();
        StorageEngine.HoldDespillForTest.Value = hold.Task;
        await using var run2 = Engine(opts);
        StorageEngine.HoldDespillForTest.Value = null;
        await run2.CatalogLoaded;
        run2._flushRetryDelay = TimeSpan.FromMilliseconds(50);
        int armed = 1;
        run2._afterLevelPublished = _ =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1) throw new IOException("test: the despill's flush fails after a level");
        };

        hold.SetResult();
        WaitFor(() => run2.SpillFilesPending == 0 && !File.Exists(spill), "the retry to despill the block");

        Assert.True(File.Exists(infoLevel), "the retry deleted the level an earlier run published");
        Assert.Equal(infoWritten, File.GetLastWriteTimeUtc(infoLevel));
        Assert.Equal(50, run2.DespilledEvents);   // the Error level, written by the retry and counted by it
        AssertEveryEventOnce(run2, 150);
    }

    /// <summary>
    /// A level the earlier run published that the boot scan finds torn, and sets aside as
    /// <c>.seg.corrupt</c>, is written again by the despill. The levels to keep were noted before the
    /// scan ran, so the despill skipped it — once at once, before the scan, and once after it, alike —
    /// and its events were left in a file served by nobody. The despill of such a block now waits
    /// for the scan, and keeps only the levels the scan accepted.
    /// </summary>
    [Fact]
    public async Task A_level_the_boot_scan_sets_aside_as_torn_is_written_again_by_the_despill()
    {
        var opts = Options();
        var (spill, infoLevel) = await HalfDespilledBlockAsync(opts);
        using (var torn = new FileStream(infoLevel, FileMode.Open, FileAccess.Write))
            torn.SetLength(16);   // too short for its footer: the scan sets it aside

        var scan = new TaskCompletionSource();
        StorageEngine.HoldCatalogScanForTest.Value = scan.Task;
        StorageEngine run2;
        try { run2 = Engine(opts); }
        finally { StorageEngine.HoldCatalogScanForTest.Value = null; }
        try
        {
            // A despill that did not wait for the scan would be done well within this.
            SpinWait.SpinUntil(() => run2.SpillFilesPending == 0, TimeSpan.FromSeconds(1));

            scan.SetResult();
            await run2.CatalogLoaded;
            Assert.True(File.Exists(infoLevel + ".corrupt"), "setup: the scan did not set the torn level aside");

            WaitFor(() => run2.SpillFilesPending == 0 && !File.Exists(spill), "the block to be despilled");
            AssertEveryEventOnce(run2, 150);
        }
        finally
        {
            scan.TrySetResult();
            await run2.DisposeAsync();
        }
    }

    /// <summary>
    /// R4-2. The same torn level, which the boot scan rejects but cannot move aside — held by another
    /// process, on Windows. The scan recorded a level only once its move had worked: this one stayed
    /// in the mask, the despill skipped it, and its 100 events were in no segment anyone serves. It is
    /// recorded as rejected before the move is tried; the despill writes it again (once the file can
    /// be replaced, by its retry).
    /// </summary>
    [Fact]
    public async Task A_torn_level_the_boot_scan_cannot_move_aside_is_still_written_again_by_the_despill()
    {
        var opts = Options();
        var (spill, infoLevel) = await HalfDespilledBlockAsync(opts);
        using (var torn = new FileStream(infoLevel, FileMode.Open, FileAccess.Write))
            torn.SetLength(16);

        var scan = new TaskCompletionSource();
        StorageEngine.HoldCatalogScanForTest.Value = scan.Task;
        StorageEngine run2;
        try { run2 = Engine(opts); }
        finally { StorageEngine.HoldCatalogScanForTest.Value = null; }
        run2._flushRetryDelay = TimeSpan.FromMilliseconds(50);
        run2._beforeQuarantineMoveForTest = _ => throw new IOException("test: the torn level is held by another process");
        try
        {
            scan.SetResult();
            await run2.CatalogLoaded;
            Assert.False(File.Exists(infoLevel + ".corrupt"), "setup: the torn level was moved aside");

            WaitFor(() => run2.SpillFilesPending == 0 && !File.Exists(spill), "the block to be despilled");
            AssertEveryEventOnce(run2, 150);
        }
        finally
        {
            scan.TrySetResult();
            await run2.DisposeAsync();
        }
    }

    /// <summary>
    /// THE UPGRADE'S CASE. The level the earlier run published is of an OLDER FORMAT: the run that
    /// died was the build before, and this one does not read its segments. The boot scan sets such a
    /// file aside as <c>.seg.old</c>, and it is a rejected level like a torn one — whether the rename
    /// worked or not — so the despill writes it again from the spill file, in the format this build
    /// reads. Taken as a level the scan kept, its 100 events were in no segment anyone serves, and the
    /// spill file that held them was deleted.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_level_of_an_older_format_is_written_again_by_the_despill(bool renamed)
    {
        var opts = Options();
        var (spill, infoLevel) = await HalfDespilledBlockAsync(opts);
        using (var header = new FileStream(infoLevel, FileMode.Open, FileAccess.Write))
        {
            header.Seek(4, SeekOrigin.Begin);   // header bytes 4-5: the format version
            header.Write([7, 0]);
        }

        var scan = new TaskCompletionSource();
        StorageEngine.HoldCatalogScanForTest.Value = scan.Task;
        StorageEngine run2;
        try { run2 = Engine(opts); }
        finally { StorageEngine.HoldCatalogScanForTest.Value = null; }
        run2._flushRetryDelay = TimeSpan.FromMilliseconds(50);
        if (!renamed)
            run2._beforeQuarantineMoveForTest = _ => throw new IOException("test: the old level is held by another process");
        try
        {
            scan.SetResult();
            await run2.CatalogLoaded;
            Assert.Equal(renamed, File.Exists(infoLevel + ".old"));
            Assert.False(File.Exists(infoLevel + ".corrupt"), "an old-format level was quarantined as torn");

            WaitFor(() => run2.SpillFilesPending == 0 && !File.Exists(spill), "the block to be despilled");
            AssertEveryEventOnce(run2, 150);

            // The level is there again under the name it had, in this build's format. Where the old
            // file was set aside it is still there beside it, with the same events, for the build
            // that wrote it. Where it could not be, it was in the way of the level being written,
            // and the despill removed it as it removes any file in the way of one: its first attempt
            // fails on the name, and the retry clears the block's unpublished levels first.
            Assert.Equal(SegmentReader.SupportedVersion, FormatVersionOf(infoLevel));
            Assert.Equal(renamed, File.Exists(infoLevel + ".old"));
        }
        finally
        {
            scan.TrySetResult();
            await run2.DisposeAsync();
        }
    }

    /// <summary>
    /// …AND A BOOT SCAN THAT FAILED. A scan that fails as a whole has judged only the files it
    /// reached: here none, so the older-format level is neither accepted nor set aside. Its block
    /// waits as any block does with a level the scan has no word on: the log stays on disk, the
    /// file of the build before under its name, and the next start, whose scan sets that file
    /// aside, writes every event of the block once, in the format this build reads. (The despill
    /// used to look at such a level's header itself when the scan had failed, and write the
    /// block in that run. A block now waits for the scan's word on every level, whatever the
    /// level turns out to be, and one rule stands where there were two.)
    /// </summary>
    [Fact]
    public async Task A_level_of_an_older_format_waits_for_a_scan_that_judges_it()
    {
        var opts = Options();
        try
        {
            var (spill, infoLevel) = await HalfDespilledBlockAsync(opts);
            using (var header = new FileStream(infoLevel, FileMode.Open, FileAccess.Write))
            {
                header.Seek(4, SeekOrigin.Begin);   // header bytes 4-5: the format version
                header.Write([7, 0]);
            }

            var (taken, kept) = await SecondRunAsync(opts, ScanFails, ScanFaulted);
            bool leftAsItWas = File.Exists(spill) && File.Exists(infoLevel) && !File.Exists(infoLevel + ".old")
                            && FormatVersionOf(infoLevel) == 7;

            await ThirdRunHoldsEveryEventOnceAsync(opts, spill);
            Assert.False(taken, "a block with a level of an older format was taken after a boot scan that failed — a scan that judged none of its levels");
            Assert.True(leftAsItWas, "the run whose scan failed moved the log, or the level of the build before");
            AssertKeptForTheNextStart(kept, spill, levels: 1);
            Assert.True(File.Exists(infoLevel + ".old"), "the next start did not set the level of the build before aside");
            Assert.Equal(SegmentReader.SupportedVersion, FormatVersionOf(infoLevel));
        }
        finally { TestDataDirectory.Delete(_dir); }   // every engine is disposed by then
    }

    /// <summary>The format version a segment file's header names (bytes 4-5), read past whoever has the file open.</summary>
    private static ushort FormatVersionOf(string segment)
    {
        using var fs = new FileStream(segment, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> head = stackalloc byte[6];
        fs.ReadExactly(head);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(head[4..]);
    }

    /// <summary>
    /// R4-2, the replay. A WAL whose flush a crash cut short — one level moved into place — has the
    /// same race: the replay runs in the constructor while the boot scan runs in the background, and
    /// it skipped every level whose file was there. A torn one, which the scan then set aside, was
    /// skipped: its events were in no segment anyone serves, and the WAL that held them was deleted.
    /// Such a WAL is despilled now, after the scan, keeping only the levels the scan accepted.
    /// </summary>
    [Fact]
    public async Task A_torn_level_of_a_wal_the_crash_cut_short_is_written_again_after_the_boot_scan()
    {
        var opts = Options();
        var (spill, infoLevel) = await HalfDespilledBlockAsync(opts);
        string wal = Path.ChangeExtension(spill, ".wal");   // the same log, as a crash leaves a live WAL
        File.Move(spill, wal);
        File.Move(spill + ".pool", wal + ".pool");
        using (var torn = new FileStream(infoLevel, FileMode.Open, FileAccess.Write))
            torn.SetLength(16);

        var scan = new TaskCompletionSource();
        StorageEngine.HoldCatalogScanForTest.Value = scan.Task;
        StorageEngine run2;
        try { run2 = Engine(opts); }
        finally { StorageEngine.HoldCatalogScanForTest.Value = null; }
        try
        {
            bool keptForTheScan = File.Exists(wal);
            scan.SetResult();
            await run2.CatalogLoaded;
            WaitFor(() => run2.SpillFilesPending == 0 && !File.Exists(wal), "the WAL to be written after the scan");
            AssertEveryEventOnce(run2, 150);
            Assert.True(keptForTheScan, "the WAL was replayed before the scan had read its levels");
        }
        finally
        {
            scan.TrySetResult();
            await run2.DisposeAsync();
        }
    }

    /// <summary>
    /// The despill of a half-written block waits for the boot scan because it keeps the scan's
    /// verdict on the block's levels. A scan SHUTDOWN stopped has given none: its task has ended —
    /// Canceled — with the files it did not reach unjudged, and "the scan has ended" used to be all
    /// the loop asked. The block is not for the taking then; the next start, whose scan runs to
    /// its end, takes it.
    ///
    /// <para>Asked of the loop's own question, with the loop itself held: the token that stops the
    /// scan stops the loop too, so the loop cannot be seen deciding this from outside.</para>
    /// </summary>
    [Fact]
    public async Task A_block_an_earlier_run_half_wrote_is_not_taken_after_a_scan_shutdown_stopped()
    {
        var opts = Options();
        var (spill, _) = await HalfDespilledBlockAsync(opts);

        var scan    = new TaskCompletionSource();
        var despill = new TaskCompletionSource();
        StorageEngine.HoldCatalogScanForTest.Value = scan.Task;
        StorageEngine.HoldDespillForTest.Value     = despill.Task;
        var log = new Lines();
        StorageEngine run2;
        try { run2 = Engine(opts, log); }
        finally
        {
            StorageEngine.HoldCatalogScanForTest.Value = null;
            StorageEngine.HoldDespillForTest.Value     = null;
        }
        bool takenBeforeTheScan;
        try
        {
            Assert.Equal(1, run2.SpillFilesPending);
            takenBeforeTheScan = run2.AnyBlockDespillableNowForTest;
        }
        finally { await run2.DisposeAsync(); }   // neither hold was released: the scan is stopped, not run

        Assert.False(takenBeforeTheScan, "setup: the block did not wait for the boot scan");
        Assert.True(run2.CatalogLoaded.IsCanceled, "setup: the boot scan was not stopped by shutdown");
        Assert.Equal(1, run2.SpillFilesPending);
        Assert.False(run2.AnyBlockDespillableNowForTest,
            "a block an earlier run half-wrote is for the taking after a boot scan that shutdown stopped — a scan that judged none of its levels");
        Assert.DoesNotContain(log.Snapshot(), e => e.Message.Contains("is kept in", StringComparison.Ordinal));

        await using var run3 = Engine(opts);
        await run3.CatalogLoaded;
        WaitFor(() => run3.SpillFilesPending == 0 && !File.Exists(spill), "run 3, whose scan ran to its end, to despill the block");
        AssertEveryEventOnce(run3, 150);
    }

    /// <summary>
    /// A block an earlier run half-wrote is despilled on the boot scan's word on each level that run
    /// published. A scan that FAILED as a whole has given none on the files it did not reach (after a
    /// listing that failed, on no file at all), so the block, one level of it torn here, is not
    /// despilled in that run: its spill file stays on disk, the log says so once, and the next start,
    /// whose scan sets the torn level aside, writes every event of the block once.
    /// </summary>
    [Fact]
    public async Task A_block_an_earlier_run_half_wrote_is_not_taken_after_a_scan_that_failed()
    {
        var opts = Options();
        try
        {
            var (spill, infoLevel) = await HalfDespilledBlockAsync(opts);
            using (var torn = new FileStream(infoLevel, FileMode.Open, FileAccess.Write))
                torn.SetLength(16);

            var (taken, kept) = await SecondRunAsync(opts, ScanFails, ScanFaulted);

            await ThirdRunHoldsEveryEventOnceAsync(opts, spill);
            Assert.False(taken, "a block an earlier run half-wrote was taken after a boot scan that failed — a scan that judged none of its levels");
            AssertKeptForTheNextStart(kept, spill, levels: 1);
        }
        finally { TestDataDirectory.Delete(_dir); }   // every engine is disposed by then
    }

    /// <summary>
    /// The same after a scan that failed, for a WAL whose flush a crash cut short (one level moved into
    /// place, torn): the replay hands it to the despill, which keeps it, and nothing else in the run
    /// that follows (the start's sweeps of the log directory, its shutdown) takes it away. The next
    /// start writes it, the torn level included.
    /// </summary>
    [Fact]
    public async Task A_wal_the_crash_cut_short_is_kept_on_disk_after_a_scan_that_failed()
    {
        var opts = Options();
        try
        {
            var (spill, infoLevel) = await HalfDespilledBlockAsync(opts);
            string wal = Path.ChangeExtension(spill, ".wal");   // the same log, as a crash leaves a live WAL
            File.Move(spill, wal);
            File.Move(spill + ".pool", wal + ".pool");
            using (var torn = new FileStream(infoLevel, FileMode.Open, FileAccess.Write))
                torn.SetLength(16);

            var (taken, kept) = await SecondRunAsync(opts, ScanFails, ScanFaulted);
            bool keptOnDisk = File.Exists(wal) && File.Exists(wal + ".pool");

            await ThirdRunHoldsEveryEventOnceAsync(opts, wal);
            Assert.False(taken, "a WAL the crash cut short was taken after a boot scan that failed");
            Assert.True(keptOnDisk, "the WAL, or its pool, did not outlive the run whose scan failed");
            AssertKeptForTheNextStart(kept, wal, levels: 1);
        }
        finally { TestDataDirectory.Delete(_dir); }   // every engine is disposed by then
    }

    /// <summary>
    /// The same block after a boot scan that ran to its end but could not open the published level,
    /// for a reason that is not its bytes (held by another process past the scan's retries, here the
    /// scan's open made to fail): the level is left where it is, unjudged, and the store reads
    /// Degraded. The block is not despilled in that run; the next start, whose scan reads the level,
    /// writes it.
    /// </summary>
    [Fact]
    public async Task A_block_an_earlier_run_half_wrote_is_not_taken_while_the_scan_could_not_open_its_level()
    {
        var opts = Options();
        try
        {
            var (spill, infoLevel) = await HalfDespilledBlockAsync(opts);
            using (var torn = new FileStream(infoLevel, FileMode.Open, FileAccess.Write))
                torn.SetLength(16);

            string level = Path.GetFileName(infoLevel);
            var (taken, kept) = await SecondRunAsync(opts,
                run2 =>
                {
                    run2._catalogScanWaitForTest = static _ => { };
                    run2._beforeScanOpensSegment = f =>
                    {
                        if (Path.GetFileName(f) == level) throw new IOException("test: the level is held by another process");
                    };
                },
                static async run2 =>
                {
                    await run2.CatalogLoaded;
                    Assert.Equal(QueryAvailability.Degraded, run2.Availability);
                });

            await ThirdRunHoldsEveryEventOnceAsync(opts, spill);
            Assert.False(taken, "a block an earlier run half-wrote was taken while the boot scan had not read one of its published levels");
            AssertKeptForTheNextStart(kept, spill, levels: 1);
        }
        finally { TestDataDirectory.Delete(_dir); }   // every engine is disposed by then
    }

    /// <summary>
    /// A level the scan could not open makes a block wait only when it is one of that block's: with
    /// another segment unread instead, the scan has judged the block's level, and the block is
    /// despilled in the same run, the torn level written again, nothing said.
    /// </summary>
    [Fact]
    public async Task A_segment_the_scan_could_not_open_keeps_no_other_block_from_its_despill()
    {
        var opts = Options();
        try
        {
            var (spill, infoLevel) = await HalfDespilledBlockAsync(opts);
            using (var torn = new FileStream(infoLevel, FileMode.Open, FileAccess.Write))
                torn.SetLength(16);
            string other = Path.Combine(Path.GetDirectoryName(infoLevel)!, $"{opts.NodeId.Value}-1-0-0.seg");
            File.WriteAllBytes(other, new byte[64]);

            var log = new Lines();
            var scan = new TaskCompletionSource();
            StorageEngine.HoldCatalogScanForTest.Value = scan.Task;
            StorageEngine run2;
            try { run2 = Engine(opts, log); }
            finally { StorageEngine.HoldCatalogScanForTest.Value = null; }
            try
            {
                run2._catalogScanWaitForTest = static _ => { };
                run2._beforeScanOpensSegment = f =>
                {
                    if (Path.GetFileName(f) == Path.GetFileName(other)) throw new IOException("test: another segment is held by another process");
                };
                scan.SetResult();
                await run2.CatalogLoaded;
                Assert.Equal(QueryAvailability.Degraded, run2.Availability);

                WaitFor(() => run2.SpillFilesPending == 0 && !File.Exists(spill), "the block to be despilled");
                Assert.True(File.Exists(infoLevel + ".corrupt"), "setup: the scan did not set the torn level aside");
                AssertEveryEventOnce(run2, 150);
                Assert.DoesNotContain(log.Snapshot(), e => e.Message.Contains("is kept in", StringComparison.Ordinal));
            }
            finally
            {
                scan.TrySetResult();
                await run2.DisposeAsync();
            }
        }
        finally { TestDataDirectory.Delete(_dir); }   // every engine is disposed by then
    }

    private static void ScanFails(StorageEngine run2) =>
        run2._beforeCatalogScanForTest = static () => throw new IOException("test: the segments directory cannot be listed");

    private static async Task ScanFaulted(StorageEngine run2) => await Assert.ThrowsAsync<IOException>(() => run2.CatalogLoaded);

    /// <summary>
    /// Run 2 of the tests above: its scan and its despill held, <paramref name="arrange"/> sets the
    /// scan's seams, the scan runs and <paramref name="scanned"/> checks how it ended. Returns whether
    /// the despill would take the block then — asked twice, as the loop asks at every round — and the
    /// Warning lines run 2 wrote. A block it takes is despilled before run 2 goes. Asked first while
    /// the scan is still held: nothing is said of a block before the scan has ended.
    /// </summary>
    private static async Task<(bool Taken, List<string> Kept)> SecondRunAsync(
        ServerOptions opts, Action<StorageEngine> arrange, Func<StorageEngine, Task> scanned)
    {
        var log     = new Lines();
        var scan    = new TaskCompletionSource();
        var despill = new TaskCompletionSource();
        StorageEngine.HoldCatalogScanForTest.Value = scan.Task;
        StorageEngine.HoldDespillForTest.Value     = despill.Task;
        StorageEngine run2;
        try { run2 = Engine(opts, log); }
        finally
        {
            StorageEngine.HoldCatalogScanForTest.Value = null;
            StorageEngine.HoldDespillForTest.Value     = null;
        }
        bool taken;
        try
        {
            arrange(run2);
            Assert.False(run2.AnyBlockDespillableNowForTest, "setup: the block did not wait for the boot scan");
            Assert.DoesNotContain(log.Snapshot(), e => e.Message.Contains("is kept in", StringComparison.Ordinal));
            scan.SetResult();
            await scanned(run2);
            Assert.Equal(1, run2.SpillFilesPending);
            taken = run2.AnyBlockDespillableNowForTest;
            Assert.Equal(taken, run2.AnyBlockDespillableNowForTest);
            despill.SetResult();
            if (taken) WaitFor(() => run2.DespillsCompletedForTest == 1, "run 2's despill of the block");
        }
        finally
        {
            scan.TrySetResult();
            despill.TrySetResult();
            await run2.DisposeAsync();
        }
        var kept = new List<string>();
        foreach (var (level, message) in log.Snapshot())
            if (level == MsLogLevel.Warning && message.Contains("is kept in", StringComparison.Ordinal)) kept.Add(message);
        return (taken, kept);
    }

    /// <summary>Run 3, whose scan reads every file: it sets the torn level aside, and the block's despill writes it again.</summary>
    private static async Task ThirdRunHoldsEveryEventOnceAsync(ServerOptions opts, string log)
    {
        await using var run3 = Engine(opts);
        await run3.CatalogLoaded;
        WaitFor(() => run3.SpillFilesPending == 0 && !File.Exists(log), "run 3 to despill the block");
        AssertEveryEventOnce(run3, 150);
    }

    /// <summary>One Warning for the block, naming it and its log, and saying what to do.</summary>
    private static void AssertKeptForTheNextStart(List<string> kept, string log, int levels)
    {
        string line = Assert.Single(kept);
        Assert.Contains($"Spilled block {Block} is kept in {log} until the next start", line);
        Assert.Contains($"has no word on {levels} of the levels", line);
        Assert.Contains("Restart once the cause the scan logged is fixed", line);
    }

    /// <summary>The lines an engine logs, with their level.</summary>
    private sealed class Lines : Microsoft.Extensions.Logging.ILogger<StorageEngine>
    {
        private readonly List<(MsLogLevel Level, string Message)> _lines = [];

        public List<(MsLogLevel Level, string Message)> Snapshot() { lock (_lines) return [.. _lines]; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(MsLogLevel level) => true;

        public void Log<TState>(MsLogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? error,
                                Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add((level, formatter(state, error)));
        }
    }

    /// <summary>
    /// Writes the spilled block — events 0..99 at Information, 100..149 at Error — and runs an engine
    /// whose despill moves the Information level into place and then "dies": the throw stands in for
    /// the kill, and the shutdown cancels the retry it schedules. Returns the spill file, still on
    /// disk, and the level file the despill left beside it. Every event has <paramref name="template"/>.
    /// </summary>
    private async Task<(string Spill, string InfoLevel)> HalfDespilledBlockAsync(ServerOptions opts, string template = "event {n}")
    {
        string walDir = Path.Combine(_dir, "wal");
        Directory.CreateDirectory(walDir);
        string spill = Path.Combine(walDir, $"{opts.NodeId.Value}-{Block}{StorageEngine.SpillExtension}");
        using (var wal = WriteAheadLog.Open(spill, opts.NodeId, new SegmentId(Block), 1 << 20))
            for (int i = 0; i < 150; i++)
                wal.Append(At(i), i < 100 ? LogLevel.Information : LogLevel.Error, 0, template, Props(i));

        var hold = new TaskCompletionSource();
        StorageEngine.HoldDespillForTest.Value = hold.Task;
        var run1 = Engine(opts);
        StorageEngine.HoldDespillForTest.Value = null;
        // Disposed whatever happens: a failed wait used to leave run 1 running, its files open, and the
        // test's directory undeletable.
        try
        {
            run1._afterLevelPublished = _ => throw new IOException("test: the process dies after its first level's move");
            hold.SetResult();
            WaitFor(() => run1.DespillsCompletedForTest == 1, "run 1's despill to stop after its first level");
        }
        finally
        {
            hold.TrySetResult();
            await run1.DisposeAsync();
        }

        string infoLevel = Assert.Single(Directory.GetFiles(Path.Combine(_dir, "segments"), $"{opts.NodeId.Value}-{Block + 2}-*.seg"));
        Assert.True(File.Exists(spill), "the spill file must outlive run 1");
        return (spill, infoLevel);
    }

    private static void AssertEveryEventOnce(StorageEngine engine, int expected)
    {
        var seen  = new HashSet<long>();
        var dedup = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var seg in engine.ListSegments())
        {
            using var r = SegmentReader.Open(seg.FilePath);
            foreach (var ev in r.ReadAllRaw(dedup))
            {
                long n = (ev.TsTicks - Base) / TimeSpan.TicksPerMillisecond;
                Assert.True(seen.Add(n), $"event {n} is in the segments twice");
            }
        }
        Assert.Equal(expected, seen.Count);
    }

    private ServerOptions Options()
    {
        Directory.CreateDirectory(_dir);
        return new ServerOptions { DataDirectory = _dir };
    }

    private static long At(int i) => Base + i * TimeSpan.TicksPerMillisecond;

    private static LogEventHeader Header(StorageEngine engine, int i, LogLevel level) => new()
    {
        TimestampUtcTicks        = At(i),
        Level                    = level,
        MessageTemplatePoolIndex = engine.TemplatePool.Intern("event {n}"),
    };

    private static byte[] Props(long n)
    {
        var buf = new ArrayBufferWriter<byte>(32);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(1);
        w.Write("n"); w.Write(n);
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    private static StorageEngine Engine(ServerOptions opts, Microsoft.Extensions.Logging.ILogger<StorageEngine>? log = null) => new(
        Microsoft.Extensions.Options.Options.Create(opts),
        new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
        log ?? NullLogger<StorageEngine>.Instance);

    private static void WaitFor(Func<bool> condition, string what) =>
        Assert.True(SpinWait.SpinUntil(condition, HangGuard), $"timed out waiting for {what}");
}
