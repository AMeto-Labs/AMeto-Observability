using System.Buffers.Binary;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Testing;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// WHAT A START DOES WITH LOG FILES OF AN OLDER FORMAT. The reader of segments reads one format, so
/// the first start after an upgrade meets a directory full of files it does not read. They were
/// refused like torn bytes: an Error apiece, and the name
/// <c>.seg.corrupt</c>, which nothing ever removes — hundreds of Errors for a store in order, and
/// its disk held for good.
///
/// <para>Now such a file is set aside under a name of its own, <c>.seg.old</c>; the scan says so in
/// ONE line, with how many and how many bytes; the store is Available; and retention removes each
/// file when the period of its own events has passed — when it would have removed it anyway. Until
/// then the build that wrote the files reads them again once they are renamed back.</para>
///
/// <para>What the start leaves is what the migration begins from: it writes those files again in
/// this build's format, one at a time (<see cref="OldFormatMigrationTests"/>). No test here runs a
/// pass of it, and retention's part is for the files it does not write.</para>
///
/// <para>The files here are this build's own with the header's version field rewritten: the reader
/// judges the version before it reads anything else, and the header's first 39 bytes are laid out
/// alike in every version since 4.</para>
/// </summary>
public sealed class OldFormatSegmentsAtUpgradeTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-oldformat-" + Guid.NewGuid().ToString("N"));

    /// <summary>Where every batch of segments begins, so a second batch lies in the span of the first.</summary>
    private readonly long _baseTicks = DateTimeOffset.UtcNow.AddMinutes(-10).UtcTicks;

    private string SegDir => Path.Combine(_dir, "segments");

    public OldFormatSegmentsAtUpgradeTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => TestDataDirectory.Delete(_dir);

    // ── The start after the upgrade ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Files_of_an_older_format_are_set_aside_as_old_and_said_in_one_line()
    {
        var segs = await WriteSegmentsAsync(4);
        WriteUInt16At(segs[0], 4, 6);   // met in this order: neither the lowest nor the highest comes first
        WriteUInt16At(segs[1], 4, 5);
        WriteUInt16At(segs[2], 4, 7);
        long bytes = new FileInfo(segs[0]).Length + new FileInfo(segs[1]).Length + new FileInfo(segs[2]).Length;
        byte[] before = File.ReadAllBytes(segs[0]);

        var log = new Entries();
        await using (var engine = await StartAsync(log))
        {
            Assert.Equal(segs[3], Assert.Single(engine.ListSegments()).FilePath);
            Assert.Equal(QueryAvailability.Available, engine.Availability);
        }

        for (int i = 0; i < 3; i++)
        {
            Assert.False(File.Exists(segs[i]), "an old-format file is still under its own name");
            Assert.True(File.Exists(segs[i] + ".old"));
        }
        Assert.Equal(before, File.ReadAllBytes(segs[0] + ".old"));   // renamed, byte for byte
        Assert.Empty(Directory.GetFiles(SegDir, "*.corrupt"));

        // One line for the three, a Warning, and nothing above it.
        var said = Assert.Single(log.Snapshot(), e => e.Level >= MsLogLevel.Warning);
        Assert.Equal(MsLogLevel.Warning, said.Level);
        Assert.StartsWith("3 log segment file(s)", said.Message);
        Assert.Contains("(v5 to v7)", said.Message);
        Assert.Contains($"reads (v{SegmentReader.SupportedVersion})", said.Message);
        Assert.Contains($"3 file(s), {N0(bytes)} bytes, are set aside as .seg.old", said.Message);
        Assert.Contains(" 0 could not be renamed", said.Message);
        Assert.Null(said.Error);
    }

    /// <summary>
    /// Every later start meets the files where the first left them: they are not scanned again, and
    /// one Information line says they are there — disk that no catalog figure counts.
    /// </summary>
    [Fact]
    public async Task A_later_start_leaves_the_set_aside_files_alone_and_says_they_are_there()
    {
        var segs = await WriteSegmentsAsync(2);
        WriteUInt16At(segs[0], 4, 7);
        long bytes = new FileInfo(segs[0]).Length;
        await using (await StartAsync(new Entries())) { }

        var log = new Entries();
        await using (var engine = await StartAsync(log))
            Assert.Equal(segs[1], Assert.Single(engine.ListSegments()).FilePath);

        Assert.True(File.Exists(segs[0] + ".old"));
        Assert.DoesNotContain(log.Snapshot(), e => e.Level >= MsLogLevel.Warning);
        var said = Assert.Single(log.Snapshot(), e => e.Message.StartsWith("Segments of an older format present", StringComparison.Ordinal));
        Assert.Equal(MsLogLevel.Information, said.Level);
        Assert.Contains($"1 file(s), {N0(bytes)} bytes", said.Message);
    }

    /// <summary>
    /// A file the scan cannot rename — held by another process, on Windows — stays under its name
    /// and out of the catalog, the line says so with the reason, and the next start sets it aside.
    /// </summary>
    [Fact]
    public async Task A_file_that_cannot_be_renamed_stays_unread_and_the_next_start_sets_it_aside()
    {
        var segs = await WriteSegmentsAsync(2);
        WriteUInt16At(segs[0], 4, 6);
        var held = new IOException("test: the file is held by another process");

        var log = new Entries();
        await using (var engine = await StartAsync(log, e => e._beforeQuarantineMoveForTest = _ => throw held))
        {
            Assert.Equal(segs[1], Assert.Single(engine.ListSegments()).FilePath);
            Assert.Equal(QueryAvailability.Available, engine.Availability);
        }
        Assert.True(File.Exists(segs[0]));
        Assert.False(File.Exists(segs[0] + ".old"));
        var said = Assert.Single(log.Snapshot(), e => e.Level >= MsLogLevel.Warning);
        Assert.StartsWith("1 log segment file(s)", said.Message);
        Assert.Contains("0 file(s), 0 bytes, are set aside", said.Message);
        Assert.Contains(" 1 could not be renamed", said.Message);
        Assert.Same(held, said.Error);

        await using (await StartAsync(new Entries())) { }
        Assert.False(File.Exists(segs[0]));
        Assert.True(File.Exists(segs[0] + ".old"));
    }

    /// <summary>
    /// Torn bytes are still torn bytes: a file whose header says this build's version and whose body
    /// is cut short goes to <c>.seg.corrupt</c> with its Error, beside an older one that does not.
    /// </summary>
    [Fact]
    public async Task A_torn_file_is_still_quarantined_beside_an_older_one()
    {
        var segs = await WriteSegmentsAsync(3);
        WriteUInt16At(segs[0], 4, 7);
        using (var fs = new FileStream(segs[1], FileMode.Open, FileAccess.Write))
            fs.SetLength(fs.Length / 2);

        var torn = Assert.Throws<InvalidDataException>(() => SegmentReader.Open(segs[1]));
        Assert.False(SegmentReader.RefusedAsOlderFormat(torn, out _));

        var log = new Entries();
        await using (var engine = await StartAsync(log))
            Assert.Equal(segs[2], Assert.Single(engine.ListSegments()).FilePath);

        Assert.True(File.Exists(segs[0] + ".old"));
        Assert.False(File.Exists(segs[0] + ".corrupt"));
        Assert.True(File.Exists(segs[1] + ".corrupt"));
        Assert.False(File.Exists(segs[1] + ".old"));
        var error = Assert.Single(log.Snapshot(), e => e.Level >= MsLogLevel.Error);
        Assert.Contains(Path.GetFileName(segs[1]), error.Message);
    }

    /// <summary>
    /// A FILE THE RELEASE BEFORE WROTE, not one of this build's with its version rewritten: fourteen
    /// Warning events flushed by <c>main</c> at <c>bc182d60</c>, format v7 (SHA-256
    /// <c>738556e4f97372c069032739f2472d4e715eaebf47ad64e027131b643a4e1b23</c>). It holds what the rest
    /// of this class takes on trust from the older releases' source: that such a file is refused for
    /// its version before anything else of it is read, and that the newest timestamp and the lowest
    /// level sit in its header where retention reads them.
    /// </summary>
    [Fact]
    public async Task A_segment_the_release_before_wrote_is_set_aside_and_its_header_says_when_it_goes()
    {
        const string name = "0-4-639236772000000000-639236772130000000.seg";
        Directory.CreateDirectory(SegDir);
        string file = Path.Combine(SegDir, name);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "OlderFormat", name), file);
        byte[] bytes = File.ReadAllBytes(file);

        var refused = Assert.Throws<InvalidDataException>(() => SegmentReader.Open(file));
        Assert.True(SegmentReader.RefusedAsOlderFormat(refused, out ushort version));
        Assert.Equal(7, version);

        var log = new Entries();
        await using (var engine = await StartAsync(log))
        {
            Assert.Empty(engine.ListSegments());
            Assert.Equal(QueryAvailability.Available, engine.Availability);
        }
        Assert.False(File.Exists(file));
        Assert.Equal(bytes, File.ReadAllBytes(file + ".old"));
        var said = Assert.Single(log.Snapshot(), e => e.Level >= MsLogLevel.Warning);
        Assert.StartsWith("1 log segment file(s)", said.Message);
        Assert.Contains("(v7 to v7)", said.Message);

        // The file's name carries the newest timestamp as the build that wrote it knew it.
        Assert.True(SegmentReader.TryReadExpiryOfHeader(file + ".old", out long newest, out var lowest));
        Assert.Equal(639236772130000000, newest);
        Assert.Equal(Ameto.Core.LogLevel.Warning, lowest);
    }

    /// <summary>
    /// "OLDER" IS A FORMAT AN EARLIER RELEASE WROTE (v4 to v7), not any number below this build's.
    /// A version below 4 is no release's file: a damaged field — one cleared bit of an 8 is a 0 —
    /// and torn bytes to every release before this one. Taken for an older format, such a file
    /// joined the one line that says nothing is wrong, was set aside with the whole files, and went
    /// by a header no format vouches for.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task A_version_no_release_wrote_is_torn_bytes_and_not_an_older_format(ushort version)
    {
        var segs = await WriteSegmentsAsync(2);
        WriteUInt16At(segs[0], 4, version);

        var refused = Assert.Throws<InvalidDataException>(() => SegmentReader.Open(segs[0]));
        Assert.False(SegmentReader.RefusedAsOlderFormat(refused, out _));
        Assert.False(SegmentReader.TryReadExpiryOfHeader(segs[0], out _, out _));

        var log = new Entries();
        await using (var engine = await StartAsync(log))
            Assert.Equal(segs[1], Assert.Single(engine.ListSegments()).FilePath);

        Assert.True(File.Exists(segs[0] + ".corrupt"));
        Assert.False(File.Exists(segs[0] + ".old"));
        var error = Assert.Single(log.Snapshot(), e => e.Level >= MsLogLevel.Error);
        Assert.Contains(Path.GetFileName(segs[0]), error.Message);
        Assert.DoesNotContain(log.Snapshot(), e => e.Message.Contains("older segment format", StringComparison.Ordinal));
    }

    /// <summary>
    /// A scan that shutdown stops has renamed what it has renamed, and says so: the line is the
    /// operator's only word that the logs of before are no longer served. It was said at the scan's
    /// end, which a stopped scan never reached.
    /// </summary>
    [Fact]
    public async Task A_scan_stopped_by_shutdown_says_what_it_had_set_aside()
    {
        var segs = await WriteSegmentsAsync(3);
        foreach (var s in segs) WriteUInt16At(s, 4, 7);

        var atFirst = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int met = 0;
        var log  = new Entries();
        var opts = new ServerOptions { DataDirectory = _dir };
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new StorageEngine(
            Options.Create(opts), new RetentionStore(opts, NullLogger<RetentionStore>.Instance), log,
            maintenanceStartDelay: TimeSpan.FromHours(1), bootScanHeldUntil: hold.Task);
        // Parked between deciding to set the first file aside and its rename: a file the scan had begun.
        engine._beforeQuarantineMoveForTest = file =>
        {
            if (Interlocked.Increment(ref met) != 1) return;
            atFirst.TrySetResult(file);
            release.Wait(Timeout);
        };
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine._onWaitingForCatalogScan = () => waiting.TrySetResult();

        Task? dispose = null;
        try
        {
            hold.SetResult();
            await atFirst.Task.WaitAsync(Timeout);
            dispose = engine.DisposeAsync().AsTask();
            await waiting.Task.WaitAsync(Timeout);   // the teardown has asked the scan to stop, and waits for it
        }
        finally
        {
            release.Set();
            hold.TrySetResult();
            await (dispose ?? engine.DisposeAsync().AsTask()).WaitAsync(Timeout);
        }

        Assert.True(engine.CatalogLoaded.IsCanceled, "the scan, stopped by shutdown, did not end Canceled");
        string first = await atFirst.Task;
        Assert.Equal(1, Volatile.Read(ref met));
        foreach (var s in segs)
            Assert.Equal(s == first, File.Exists(s + ".old"));   // the one it had begun, and no other

        var said = Assert.Single(log.Snapshot(), e => e.Level >= MsLogLevel.Warning);
        Assert.StartsWith("1 log segment file(s)", said.Message);
        Assert.Contains($"1 file(s), {N0(new FileInfo(first + ".old").Length)} bytes, are set aside as .seg.old", said.Message);
    }

    /// <summary>
    /// The ids of the files set aside stay taken. A return to the build that wrote them renames them
    /// back beside whatever this build wrote meanwhile, and the catalog knows a segment by its node
    /// and id: two files of one id are one entry there. The allocator was seeded from <c>*.seg</c>
    /// names alone, so with no write-ahead log left to hold the ids by its name — a first start
    /// killed before it had opened one — it began again at the bottom.
    /// </summary>
    [Fact]
    public async Task The_ids_of_set_aside_files_stay_taken()
    {
        var segs = await WriteSegmentsAsync(3);
        foreach (var s in segs) WriteUInt16At(s, 4, 7);
        ulong highest = segs.Max(static s => ulong.Parse(Path.GetFileName(s).Split('-')[1], System.Globalization.CultureInfo.InvariantCulture));

        await using (await StartAsync(new Entries())) { }
        Assert.Empty(Directory.GetFiles(SegDir, "*.seg"));
        Assert.Equal(3, Directory.GetFiles(SegDir, "*.seg.old").Length);
        foreach (var left in Directory.GetFiles(Path.Combine(_dir, "wal"))) File.Delete(left);

        await using (var engine = await StartAsync(new Entries()))
            Assert.True(engine.NextSegmentIdForTest > highest,
                        $"the allocator hands out {engine.NextSegmentIdForTest} next, and a set-aside file holds {highest}");

        // A replica is named by its node and id alone, and its id counts as it did under *.seg.
        ulong replica = highest + 1_000;
        File.WriteAllBytes(Path.Combine(SegDir, $"9-{replica}.seg.old"), new byte[64]);
        foreach (var left in Directory.GetFiles(Path.Combine(_dir, "wal"))) File.Delete(left);
        await using (var engine = await StartAsync(new Entries()))
            Assert.True(engine.NextSegmentIdForTest > replica,
                        $"the allocator hands out {engine.NextSegmentIdForTest} next, and a set-aside replica holds {replica}");
    }

    /// <summary>
    /// The line a start says about the files it finds set aside sums their bytes, and a file an
    /// operator deletes between the listing and the sum is not a reason not to start.
    /// </summary>
    [Fact]
    public void The_bytes_of_a_file_gone_since_it_was_listed_count_as_none()
    {
        Directory.CreateDirectory(SegDir);
        string here = Path.Combine(SegDir, "0-1-1-2.seg.old"), gone = Path.Combine(SegDir, "0-2-1-2.seg.old");
        File.WriteAllBytes(here, new byte[64]);

        Assert.Equal(64, StorageEngine.BytesStillOnDisk([gone, here]));
    }

    // ── A merge the earlier release had not finished ───────────────────────────────

    /// <summary>
    /// THE UPGRADE'S ORDINARY CASE, not a crash's: a merge leaves its manifest beside its output
    /// whenever a source could not be unlinked at once (a query was reading it), for the recovery
    /// sweep to finish. This build's sweep met such an output, was refused it as it is refused any
    /// file of an older format, and — the refusal being of the kind torn bytes give — called the
    /// merge torn: the output renamed <c>.seg.corrupt</c>, which retention never removes and a
    /// rollback does not bring back, and the manifest deleted, so that an output renamed back by hand
    /// was served beside the sources still on disk.
    ///
    /// <para>Now the merge is left exactly as it is. The output and its sources are set aside as
    /// <c>.seg.old</c> like every other file of that format, the manifest stays, and a return to the
    /// build that wrote them — the files renamed back — finishes the merge as it would have.</para>
    /// </summary>
    [Fact]
    public async Task A_merge_the_earlier_release_left_unfinished_waits_whole_and_is_finished_on_a_return()
    {
        var (output, sources, manifest, all) = await AnUnfinishedMergeOfTheEarlierReleaseAsync();
        string[] listed = File.ReadAllLines(manifest);

        var log = new Entries();
        await using (var engine = await StartAsync(log))
        {
            Assert.Empty(engine.ListSegments());
            Assert.Equal(QueryAvailability.Available, engine.Availability);
        }
        foreach (var f in all)
        {
            Assert.False(File.Exists(f), "a file of the unfinished merge is still under its own name");
            Assert.True(File.Exists(f + ".old"));
        }
        Assert.Empty(Directory.GetFiles(SegDir, "*.corrupt*"));   // neither the output nor a list of its sources
        Assert.Equal(listed, File.ReadAllLines(manifest));
        var said = Assert.Single(log.Snapshot(), e => e.Level >= MsLogLevel.Warning);   // the scan's one line, and no Error
        Assert.Equal(MsLogLevel.Warning, said.Level);
        Assert.StartsWith($"{all.Length} log segment file(s)", said.Message);
        var left = Assert.Single(log.Snapshot(), e => e.Message.StartsWith("Merge recovery: the output", StringComparison.Ordinal));
        Assert.Equal(MsLogLevel.Information, left.Level);
        Assert.Contains("older segment format", left.Message);

        // Every later start finds it so, and says nothing above Information.
        var later = new Entries();
        await using (await StartAsync(later)) { }
        Assert.Equal(listed, File.ReadAllLines(manifest));
        Assert.DoesNotContain(later.Snapshot(), e => e.Level >= MsLogLevel.Warning);
        Assert.DoesNotContain(later.Snapshot(), e => e.Message.StartsWith("Merge recovery", StringComparison.Ordinal));

        // The return: the files renamed back, read by the build that wrote them — here, this one, with
        // the version it wrote put back. The manifest is where that build left it, and its sweep
        // finishes the merge: the output served, the two sources unlinked, the manifest consumed.
        foreach (var f in all)
        {
            File.Move(f + ".old", f);
            WriteUInt16At(f, 4, SegmentReader.SupportedVersion);
        }
        var back = new Entries();
        await using (var engine = await StartAsync(back))
        {
            var served = engine.ListSegments().Select(static s => s.FilePath).ToArray();
            Assert.Contains(output, served);
            Assert.Equal(all.Length - sources.Length, served.Length);
        }
        foreach (var s in sources) Assert.False(File.Exists(s), "a source of the finished merge is still on disk, beside its output");
        Assert.False(File.Exists(manifest));
        Assert.DoesNotContain(back.Snapshot(), e => e.Level >= MsLogLevel.Error);
    }

    /// <summary>
    /// The manifest of such a merge goes when its output does — removed by retention when its period
    /// has passed, or by an operator sooner — and not before: an output the sweep could not look at is
    /// not an output that is gone.
    /// </summary>
    [Fact]
    public async Task The_manifest_of_such_a_merge_goes_when_its_output_has_gone()
    {
        var (output, sources, manifest, _) = await AnUnfinishedMergeOfTheEarlierReleaseAsync();
        await using (await StartAsync(new Entries())) { }
        Assert.True(File.Exists(output + ".old"));
        Assert.True(File.Exists(manifest));

        string aside = Path.GetFileName(output) + ".old";
        StorageEngine.LookFailsForTest.Value = path => path.EndsWith(aside, StringComparison.Ordinal);
        try { await using (await StartAsync(new Entries())) { } }
        finally { StorageEngine.LookFailsForTest.Value = null; }
        Assert.True(File.Exists(manifest), "a look that failed was taken for the output's absence");

        File.Delete(output + ".old");
        await using (await StartAsync(new Entries())) { }
        Assert.False(File.Exists(manifest));
        foreach (var s in sources) Assert.True(File.Exists(s + ".old"));   // each by its own period
    }

    /// <summary>
    /// A PASS, NOT A START. The sweep runs again at every maintenance pass, and one pass may fail to
    /// look at a file the next one sees.
    ///
    /// <para>The set-aside file is asked FIRST: where it is there, a look at the output's own name
    /// that fails settles nothing and changes nothing. Asked the other way round, such a pass went
    /// on to defer a verdict on a file that is not there. And a pass that can look at neither name
    /// does defer one, as it does for any merge — the store Degraded, the span pinned — which the
    /// next pass that sees the set-aside file undoes; it used to return before it had, and both held
    /// until a restart.</para>
    ///
    /// <para>The manifest goes in the same process once the set-aside output has: by retention when
    /// its period has passed, or by an operator sooner.</para>
    /// </summary>
    [Fact]
    public async Task A_pass_that_could_not_look_at_the_files_leaves_nothing_pinned_or_unserved_behind()
    {
        var (output, _, manifest, _) = await AnUnfinishedMergeOfTheEarlierReleaseAsync();
        await using (await StartAsync(new Entries())) { }   // the first start: every file set aside

        await using var engine = await StartAsync(new Entries(), static e => e._allowIndexlessMerge = true);
        string own = Path.GetFileName(output), aside = own + ".old";

        // A pass that cannot look at the output's own name: the set-aside file is there, and that is all there is to know.
        StorageEngine.LookFailsForTest.Value = path => path.EndsWith(own, StringComparison.Ordinal);
        try { await engine.RunColdMaintenancePassAsync(CancellationToken.None); }
        finally { StorageEngine.LookFailsForTest.Value = null; }
        Assert.True(File.Exists(manifest));
        Assert.Equal(QueryAvailability.Available, engine.Availability);

        // A pass that can look at neither: for all it knows an output waits there, unread.
        StorageEngine.LookFailsForTest.Value = path =>
            path.EndsWith(own, StringComparison.Ordinal) || path.EndsWith(aside, StringComparison.Ordinal);
        try { await engine.RunColdMaintenancePassAsync(CancellationToken.None); }
        finally { StorageEngine.LookFailsForTest.Value = null; }
        Assert.True(File.Exists(manifest));
        Assert.Equal(QueryAvailability.Degraded, engine.Availability);

        // The next pass sees the file set aside, and lets go of what that one held.
        await engine.RunColdMaintenancePassAsync(CancellationToken.None);
        Assert.True(File.Exists(manifest));
        Assert.Equal(QueryAvailability.Available, engine.Availability);
        await WriteAsync(engine, 10);
        Assert.True(await engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None),
                    "the span of the earlier release's merge is still pinned by a pass that could not look at its files");

        // And the manifest goes with the file it waits for, without a restart.
        File.Delete(output + ".old");
        await engine.RunColdMaintenancePassAsync(CancellationToken.None);
        Assert.False(File.Exists(manifest));
    }

    /// <summary>
    /// The files of such a merge that could not be renamed stay under their names, and every pass
    /// meets the output again: left alone each time — nothing renamed, nothing quarantined, the
    /// manifest whole, the store Available — and said once.
    /// </summary>
    [Fact]
    public async Task A_merge_whose_files_could_not_be_renamed_is_left_alone_by_every_pass()
    {
        var (_, _, manifest, all) = await AnUnfinishedMergeOfTheEarlierReleaseAsync();
        string[] listed = File.ReadAllLines(manifest);

        var log = new Entries();
        await using var engine = await StartAsync(
            log, static e => e._beforeQuarantineMoveForTest = static _ => throw new IOException("test: held by another process"));
        await engine.RunColdMaintenancePassAsync(CancellationToken.None);
        await engine.RunColdMaintenancePassAsync(CancellationToken.None);

        foreach (var f in all) Assert.True(File.Exists(f));
        Assert.Empty(Directory.GetFiles(SegDir, "*.old"));
        Assert.Empty(Directory.GetFiles(SegDir, "*.corrupt*"));
        Assert.Equal(listed, File.ReadAllLines(manifest));
        Assert.Equal(QueryAvailability.Available, engine.Availability);
        Assert.Single(log.Snapshot(), static e => e.Message.StartsWith("Merge recovery: the output", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Snapshot(), static e => e.Level >= MsLogLevel.Error);
    }

    /// <summary>
    /// Nothing in the span of such a merge is kept out of this build's merges: the sweep pins the span
    /// of an output it has still to judge, and this one it does not judge at all. The pin left on, the
    /// segments this build wrote into that span were never merged for the life of the process.
    /// </summary>
    [Fact]
    public async Task Segments_in_the_span_of_such_a_merge_are_merged_by_this_build()
    {
        await AnUnfinishedMergeOfTheEarlierReleaseAsync();

        await using var engine = await StartAsync(new Entries(), static e => e._allowIndexlessMerge = true);
        Assert.Empty(engine.ListSegments());
        await WriteAsync(engine, 10);
        Assert.Equal(10, engine.ListSegments().Count);

        Assert.True(await engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None),
                    "ten small segments in the span of the earlier release's unfinished merge were not merged");
    }

    // ── Retention ────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A set-aside file goes when it would have gone had it been served: by the newest timestamp and
    /// the lowest level its header names (the default policy keeps Debug for 3 days, the rest for 90).
    /// A retention pass that went by the longest period would hold a Debug file thirty times too
    /// long; one that went by the shortest would remove four-day-old Information logs a rollback
    /// could still have read.
    /// </summary>
    [Fact]
    public async Task Retention_removes_a_set_aside_file_when_the_period_of_its_own_events_has_passed()
    {
        var segs = await WriteSegmentsAsync(4);
        var now  = DateTimeOffset.UtcNow;
        (Ameto.Core.LogLevel Level, double DaysOld, bool Goes)[] cases =
        [
            (Ameto.Core.LogLevel.Information, 91, true),
            (Ameto.Core.LogLevel.Information,  4, false),
            (Ameto.Core.LogLevel.Debug,        4, true),
            (Ameto.Core.LogLevel.Debug,        2, false),
        ];
        long freed = 0;
        for (int i = 0; i < segs.Length; i++)
        {
            WriteUInt16At(segs[i], 4, 7);
            WriteInt64At(segs[i], 26, now.AddDays(-cases[i].DaysOld).UtcTicks);   // header: the newest timestamp
            WriteByteAt(segs[i], 38, (byte)cases[i].Level);                       // header: the lowest level
            if (cases[i].Goes) freed += new FileInfo(segs[i]).Length;
        }

        var log = new Entries();
        await using var engine = await StartAsync(log);
        Assert.Equal(4, Directory.GetFiles(SegDir, "*.seg.old").Length);

        var result = await engine.EnforceRetentionAsync();

        for (int i = 0; i < segs.Length; i++)
            Assert.True(File.Exists(segs[i] + ".old") != cases[i].Goes,
                        $"{cases[i].Level}, {cases[i].DaysOld} days old: {(cases[i].Goes ? "still on disk" : "removed before its time")}");
        Assert.Equal(2, result.DeletedSegments);
        Assert.Equal(freed, result.FreedBytes);
        var said = Assert.Single(log.Snapshot(), e => e.Message.StartsWith("Retention: deleted 2 segment file(s) of an older format", StringComparison.Ordinal));
        Assert.Contains($"({N0(freed)} bytes)", said.Message);

        // And a pass with nothing to remove removes nothing and says nothing.
        var again = await engine.EnforceRetentionAsync();
        Assert.Equal(0, again.DeletedSegments);
        Assert.Equal(0, again.FreedBytes);
        Assert.Equal(2, Directory.GetFiles(SegDir, "*.seg.old").Length);
        Assert.Single(log.Snapshot(), e => e.Message.StartsWith("Retention: deleted", StringComparison.Ordinal));
    }

    /// <summary>
    /// With terms of services' own, a set-aside file — which cannot say whose events it holds — is
    /// kept for the longest term anything of its level has: the level's, or a service's that is
    /// longer. A shorter term of a service does not shorten it.
    /// </summary>
    [Fact]
    public async Task A_set_aside_file_is_kept_for_the_longest_term_a_service_has_at_its_level()
    {
        var segs = await WriteSegmentsAsync(5);
        var now  = DateTimeOffset.UtcNow;
        (Ameto.Core.LogLevel Level, double DaysOld, bool Goes)[] cases =
        [
            (Ameto.Core.LogLevel.Information,  91, false),   // a service keeps Information for a year
            (Ameto.Core.LogLevel.Information, 366, true),
            (Ameto.Core.LogLevel.Debug,         2, false),   // a service's one day of Debug is not the file's: the level's three
            (Ameto.Core.LogLevel.Debug,         4, true),
            (Ameto.Core.LogLevel.Verbose,      91, true),    // the lowest level is a level too: its own ninety days, not the year
        ];
        for (int i = 0; i < segs.Length; i++)
        {
            WriteUInt16At(segs[i], 4, 7);
            WriteInt64At(segs[i], 26, now.AddDays(-cases[i].DaysOld).UtcTicks);
            WriteByteAt(segs[i], 38, (byte)cases[i].Level);
        }
        // And one with no header to read, by its last write: inside the year, past the policy's longest.
        string headless = Path.Combine(SegDir, "9-77.seg.old"), longAgo = Path.Combine(SegDir, "9-78.seg.old");
        File.WriteAllBytes(headless, new byte[64]);
        File.WriteAllBytes(longAgo, new byte[64]);
        File.SetLastWriteTimeUtc(headless, DateTime.UtcNow.AddDays(-91));
        File.SetLastWriteTimeUtc(longAgo,  DateTime.UtcNow.AddDays(-366));

        var terms = new ServiceTermsStore(new ServerOptions { DataDirectory = _dir }, NullLogger<ServiceTermsStore>.Instance);
        terms.Set([new ServiceTermsRow("payments-api", InformationDays: 365), new ServiceTermsRow("gateway", DebugDays: 1)]);
        await using var engine = await StartAsync(new Entries(), e => e.ServiceTermsStore = terms);

        var result = await engine.EnforceRetentionAsync();

        for (int i = 0; i < segs.Length; i++)
            Assert.True(File.Exists(segs[i] + ".old") != cases[i].Goes,
                        $"{cases[i].Level}, {cases[i].DaysOld} days old: {(cases[i].Goes ? "still on disk" : "removed before its time")}");
        Assert.True(File.Exists(headless));
        Assert.False(File.Exists(longAgo));
        Assert.Equal(4, result.DeletedSegments);
    }

    /// <summary>
    /// A <c>.seg.old</c> whose header says nothing — not a segment's, too short for one, or naming a
    /// level there is none of — goes by the file's last write and the LONGEST period of the policy:
    /// late rather than early.
    /// </summary>
    [Fact]
    public async Task A_set_aside_file_with_no_header_to_read_goes_by_its_last_write_and_the_longest_period()
    {
        Directory.CreateDirectory(SegDir);
        // The first is named as a replica is, by node and id alone: retention goes by the mark, not by the name's shape.
        string longAgo = Path.Combine(SegDir, "9-77.seg.old"), recent = Path.Combine(SegDir, "0-2-1-2.seg.old");
        File.WriteAllBytes(longAgo, new byte[64]);
        // Begins as a segment does and ends before its header: the bytes that are not there are not
        // read as a timestamp of zero and the lowest level.
        File.WriteAllBytes(recent,  [0x47, 0x4C, 0x44, 0x52, 8, 0, 0, 0, 0, 0]);
        // A segment's first four bytes, a newest timestamp of zero — long past by any period — and a
        // level byte no level has: nothing of this header is believed.
        string noSuchLevel = Path.Combine(SegDir, "0-3-1-2.seg.old");
        byte[] header = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0x52_44_4C_47);
        header[38] = 9;
        File.WriteAllBytes(noSuchLevel, header);
        // A whole header of a version below the ones whose layout is known (v3), a newest timestamp
        // of zero and the Debug level: its offsets are nobody's word, and it is not believed either.
        string noSuchVersion = Path.Combine(SegDir, "0-4-1-2.seg.old");
        byte[] v3 = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(v3, 0x52_44_4C_47);
        BinaryPrimitives.WriteUInt16LittleEndian(v3.AsSpan(4), 3);
        v3[38] = (byte)Ameto.Core.LogLevel.Debug;
        File.WriteAllBytes(noSuchVersion, v3);
        File.SetLastWriteTimeUtc(longAgo,       DateTime.UtcNow.AddDays(-91));
        File.SetLastWriteTimeUtc(recent,        DateTime.UtcNow.AddDays(-4));    // past Debug's 3 days, inside the longest
        File.SetLastWriteTimeUtc(noSuchLevel,   DateTime.UtcNow.AddDays(-4));
        File.SetLastWriteTimeUtc(noSuchVersion, DateTime.UtcNow.AddDays(-4));

        Assert.False(SegmentReader.TryReadExpiryOfHeader(longAgo,       out _, out _));
        Assert.False(SegmentReader.TryReadExpiryOfHeader(recent,        out _, out _));
        Assert.False(SegmentReader.TryReadExpiryOfHeader(noSuchLevel,   out _, out _));
        Assert.False(SegmentReader.TryReadExpiryOfHeader(noSuchVersion, out _, out _));

        await using var engine = await StartAsync(new Entries());
        var result = await engine.EnforceRetentionAsync();

        Assert.False(File.Exists(longAgo));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(noSuchLevel));
        Assert.True(File.Exists(noSuchVersion));
        Assert.Equal(1, result.DeletedSegments);
        Assert.Equal(64, result.FreedBytes);
    }

    /// <summary>
    /// A file past its period that retention cannot remove — its permissions, a process that holds
    /// it — is met again by every pass. The first pass of a process says so in a Warning with the
    /// reason; the passes after it at Debug. It was a Debug line every time: disk held for good, and
    /// nothing an operator reads said why.
    /// </summary>
    [Fact]
    public async Task A_file_past_its_period_that_cannot_be_removed_is_said_once_in_a_warning()
    {
        var segs = await WriteSegmentsAsync(2);
        foreach (var s in segs)
        {
            WriteUInt16At(s, 4, 7);
            WriteInt64At(s, 26, DateTimeOffset.UtcNow.AddDays(-91).UtcTicks);
        }
        string stuck   = segs[0] + ".old";
        var    refused = new UnauthorizedAccessException("test: the file may not be deleted");

        var log = new Entries();
        await using var engine = await StartAsync(log, e => e._deleteOldFormatFile = path =>
        {
            if (string.Equals(Path.GetFileName(path), Path.GetFileName(stuck), StringComparison.Ordinal)) throw refused;
            File.Delete(path);
        });

        var first = await engine.EnforceRetentionAsync();
        Assert.Equal(1, first.DeletedSegments);
        Assert.True(File.Exists(stuck));
        Assert.False(File.Exists(segs[1] + ".old"));

        var second = await engine.EnforceRetentionAsync();
        Assert.Equal(0, second.DeletedSegments);
        Assert.Equal(0, second.FreedBytes);

        var said = log.Snapshot().Where(static e => e.Message.StartsWith("Retention: 1 segment file(s) of an older format", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, said.Count);
        Assert.Equal(MsLogLevel.Warning, said[0].Level);
        Assert.Same(refused, said[0].Error);
        Assert.Contains("could not be removed", said[0].Message);
        Assert.Equal(MsLogLevel.Debug, said[1].Level);
    }

    /// <summary>
    /// A file gone since the pass listed the directory — an operator deleting the files while the
    /// server runs, which the documentation invites — is not a file that could not be removed. Counted
    /// as one, it said a Warning that was not true, and spent the one a process says: a file that
    /// truly cannot be deleted was then said at Debug only.
    /// </summary>
    [Fact]
    public async Task A_file_gone_since_the_listing_is_not_one_that_could_not_be_removed()
    {
        var segs = await WriteSegmentsAsync(1);
        WriteUInt16At(segs[0], 4, 7);
        WriteInt64At(segs[0], 26, DateTimeOffset.UtcNow.AddDays(-91).UtcTicks);

        Exception fails = new FileNotFoundException("test: gone since the listing");
        var log = new Entries();
        await using var engine = await StartAsync(log, e => e._deleteOldFormatFile = _ => throw fails);

        var gone = await engine.EnforceRetentionAsync();
        Assert.Equal(0, gone.DeletedSegments);
        Assert.DoesNotContain(log.Snapshot(), static e => e.Message.Contains("could not be removed", StringComparison.Ordinal));

        fails = new UnauthorizedAccessException("test: the file may not be deleted");
        await engine.EnforceRetentionAsync();
        var said = Assert.Single(log.Snapshot(), static e => e.Message.Contains("could not be removed", StringComparison.Ordinal));
        Assert.Equal(MsLogLevel.Warning, said.Level);   // the one Warning was not spent on a file that had gone
    }

    /// <summary>A byte count as the log writes it: the logger formats its values in the invariant culture, whatever the host's.</summary>
    private static string N0(long value) => value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────────

    private static void WriteUInt16At(string path, long at, ushort value)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, value);
        WriteAt(path, at, b);
    }

    private static void WriteInt64At(string path, long at, long value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, value);
        WriteAt(path, at, b);
    }

    private static void WriteByteAt(string path, long at, byte value) => WriteAt(path, at, [value]);

    private static void WriteAt(string path, long at, ReadOnlySpan<byte> bytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Write);
        fs.Seek(at, SeekOrigin.Begin);
        fs.Write(bytes);
    }

    /// <summary><paramref name="count"/> segments of ten events each, ten minutes ago, written by an engine that is then closed.</summary>
    private async Task<string[]> WriteSegmentsAsync(int count)
    {
        var opts   = new ServerOptions { DataDirectory = _dir };
        var engine = new StorageEngine(
            Options.Create(opts), new RetentionStore(opts, NullLogger<RetentionStore>.Instance), NullLogger<StorageEngine>.Instance);
        try
        {
            await engine.CatalogLoaded.WaitAsync(Timeout);
            await WriteAsync(engine, count);
        }
        finally { await engine.DisposeAsync(); }

        var files = Directory.GetFiles(SegDir, "*.seg");
        Array.Sort(files, StringComparer.Ordinal);
        Assert.Equal(count, files.Length);
        return files;
    }

    /// <summary><paramref name="count"/> flushes of ten events each into <paramref name="engine"/>, from <see cref="_baseTicks"/> on.</summary>
    private async Task WriteAsync(StorageEngine engine, int count)
    {
        byte[] payload = [0x81, 0xA1, (byte)'k', 0x00];   // msgpack {"k": 0}
        for (int s = 0; s < count; s++)
        {
            for (int i = 0; i < 10; i++)
                Assert.True(engine.TryWrite(new LogEventHeader
                {
                    TimestampUtcTicks        = _baseTicks + (s * 10 + i) * TimeSpan.TicksPerSecond,
                    Level                    = Ameto.Core.LogLevel.Information,
                    MessageTemplatePoolIndex = engine.TemplatePool.Intern("evt {k}"),
                    ServiceNamePoolIndex     = engine.TemplatePool.Intern("checkout"),
                }, payload));
            await engine.FlushHotTierAsync();
        }
    }

    /// <summary>
    /// The directory as the earlier release leaves it when a merge has committed and two of its
    /// sources could not be unlinked yet: the output, those two sources — whole segments inside its
    /// span — and the manifest that names them, beside whatever the merge did not take. Every segment
    /// file is then given format v7. Built from a real merge of this build's: the sources are copied
    /// before it and two of them put back after it.
    /// </summary>
    private async Task<(string Output, string[] Sources, string Manifest, string[] All)> AnUnfinishedMergeOfTheEarlierReleaseAsync()
    {
        var before = await WriteSegmentsAsync(10);
        var bytes  = before.Select(File.ReadAllBytes).ToArray();

        var opts   = new ServerOptions { DataDirectory = _dir };
        var engine = new StorageEngine(
            Options.Create(opts), new RetentionStore(opts, NullLogger<RetentionStore>.Instance), NullLogger<StorageEngine>.Instance)
        {
            _allowIndexlessMerge = true,   // no index builder is wired here; production merges wait for one
        };
        try
        {
            await engine.CatalogLoaded.WaitAsync(Timeout);
            Assert.True(await engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        }
        finally { await engine.DisposeAsync(); }

        string output = Assert.Single(Directory.GetFiles(SegDir, "*.seg").Except(before, StringComparer.OrdinalIgnoreCase));
        Assert.Empty(Directory.GetFiles(SegDir, "*.mergemanifest"));
        var sources = new List<string>();
        for (int i = 0; i < before.Length && sources.Count < 2; i++)
        {
            if (File.Exists(before[i])) continue;   // not one this merge took
            File.WriteAllBytes(before[i], bytes[i]);
            sources.Add(before[i]);
        }
        Assert.Equal(2, sources.Count);
        string manifest = output + ".mergemanifest";
        File.WriteAllLines(manifest, sources.Select(static s => Path.GetFileName(s)));

        var all = Directory.GetFiles(SegDir, "*.seg");
        foreach (var f in all) WriteUInt16At(f, 4, 7);
        return (output, [.. sources], manifest, all);
    }

    /// <summary>An engine over the directory whose boot scan runs only once <paramref name="arm"/> has set its seams; returned when the scan has ended.</summary>
    private async Task<StorageEngine> StartAsync(Entries log, Action<StorageEngine>? arm = null)
    {
        var opts = new ServerOptions { DataDirectory = _dir };
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new StorageEngine(
            Options.Create(opts), new RetentionStore(opts, NullLogger<RetentionStore>.Instance), log,
            maintenanceStartDelay: TimeSpan.FromHours(1), bootScanHeldUntil: hold.Task);
        arm?.Invoke(engine);
        hold.SetResult();
        await engine.CatalogLoaded.WaitAsync(Timeout);
        return engine;
    }

    /// <summary>Every entry at every level, formatted.</summary>
    private sealed class Entries : ILogger<StorageEngine>
    {
        private readonly List<(MsLogLevel Level, string Message, Exception? Error)> _entries = [];

        public List<(MsLogLevel Level, string Message, Exception? Error)> Snapshot() { lock (_entries) return [.. _entries]; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(MsLogLevel level) => true;

        public void Log<TState>(MsLogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? error,
                                Func<TState, Exception?, string> formatter)
        {
            lock (_entries) _entries.Add((level, formatter(state, error), error));
        }
    }
}
