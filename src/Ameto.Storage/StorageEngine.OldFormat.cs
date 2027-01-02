using System.Buffers;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Storage;

/// <summary>What one pass of the migration of older-format log files did (<see cref="StorageEngine.MigrateOldFormatOnceAsync(Func{bool}?, CancellationToken)"/>).</summary>
/// <param name="Migrated">Files written again in this pass: one at the most.</param>
/// <param name="Events">The events of that file that are served again.</param>
/// <param name="LeftOut">Its events that were not written: the ones a deletion by a filter had asked to remove.</param>
/// <param name="Settled">Older-format files found to be copies of events already served, and put with the kept copies.</param>
/// <param name="Waiting">Files still to be written again.</param>
/// <param name="Left">Files that will not be: damaged, or holding a block larger than this host reads at once.</param>
/// <param name="PutOff">The pass had a file to write and did not start it; <paramref name="WaitsFor"/> says what for.</param>
public readonly record struct OldFormatMigrationPass(
    int Migrated, long Events, long LeftOut, int Settled, int Waiting, int Left, bool PutOff, string WaitsFor);

/// <summary>How the migration stands (<see cref="StorageEngine.OldFormatMigration"/>), for the diagnostics endpoint.</summary>
/// <param name="State"><c>off</c>, <c>idle</c> (nothing waits), <c>waiting</c> (files wait for <paramref name="WaitsFor"/>) or <c>working</c>.</param>
public readonly record struct OldFormatMigrationState(
    bool Enabled, string State, string WaitsFor, int WaitingFiles, long WaitingBytes, int LeftFiles,
    long MigratedFiles, long MigratedEvents, long LeftOutEvents);

public sealed partial class StorageEngine
{
    // ── The log files of before the format changed, written again ────────────────────────────
    //
    // A start after an upgrade sets the log segments of an older format aside as *.seg.old, unread
    // (SetAsideOldFormat). Here they are written again in the format this build reads, so that
    // their events are served: one file at a time, the newest first, in the background.
    //
    // A FILE KEEPS WHO IT IS. X.seg.old is written as X.seg.tmp, checked, moved to X.seg — the
    // commit — and entered in the catalog under the node and the id its header names; then the
    // old file is renamed X.seg.migrated and kept for a while (Ameto:LogMigration:KeepOldFilesDays),
    // for a return to the release that wrote it. No manifest: a crash before the move leaves a
    // .tmp the next start sweeps, and one after it leaves X.seg served beside X.seg.old, which is
    // the one state to settle — below.
    //
    // AN OLD FILE WHOSE EVENTS ARE SERVED IS NEVER WRITTEN AGAIN. Three ways lead there: the crash
    // above; a block whose log outlived the upgrade, whose despill writes its levels again under
    // their ids; and a merge of the release before that was not finished, whose output and sources
    // hold the same events. So: a segment the catalog serves under the key of a *.seg.old is that
    // file's twin, and is not merged or rewritten while the old file is there (HasOldFormatTwin) —
    // merged away, nothing would say the old file's events are served; a pass puts such an old file
    // with the kept copies, and only then is the twin an ordinary segment. And the files of an old
    // merge go by its manifest (OldMerges): its output is written and the files it was merged from
    // are put with the copies unwritten — or, where the output will not be served, that is recorded
    // in the manifest first and those files are written each by itself (RuleOldMergeOutputsOut).
    //
    // IT IS A REWRITE OF ONE FILE, and takes what one takes: the merge gate, so nothing else writes
    // files again meanwhile, and one heavy-phase permit, so a flush's memory and this are counted
    // together. It does not start while the server spills, is short of memory, or is over its
    // storage limit.
    //
    // WHAT WAS ASKED OF THE EVENTS MEANWHILE HOLDS FOR THEM TOO. A deletion by a filter removes
    // what matched in its range; an old file was not served then, so every deletion that hid
    // events is asked of its rows as they are written (the stopped ones aside, whose filter
    // nothing could read). Texts longer than the limits in force are cut as the door cuts them.
    // The terms of levels and services and the storage limit apply to what is written as to any
    // segment.

    /// <summary>What an older-format file is renamed with once its events are served again: <c>{name}.seg.migrated</c>.</summary>
    internal const string MigratedMark = ".migrated";

    /// <summary>How long a pass waits for a merge to let go of the files.</summary>
    internal TimeSpan MigrationMergeWait = TimeSpan.FromSeconds(30);

    /// <summary>Attempts at a file that fail for a reason of the moment before the file is left for the next start.</summary>
    internal int MigrationStrikes = 5;

    /// <summary>The least free space a file is started with, over its own size: the new file is written beside the old one.</summary>
    internal long MigrationFreeFloorBytes = 64L * 1024 * 1024;

    /// <summary>How long a file is passed over after a try at it was put off for a reason of its own, so that the files after it go on.</summary>
    internal TimeSpan MigrationRetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>Test seam: the most a block of an old file may unpack to, in place of the figure derived from the merge budget.</summary>
    internal long? _migrationMostBlockBytes;

    /// <summary>Test seam: whether the process is short of memory, in place of <see cref="RamPressureService"/>'s reading.</summary>
    internal Func<bool>? _migrationMemoryTight;

    /// <summary>Test seams: a file is about to be read; its new file is checked and about to be moved; it has been moved and entered.</summary>
    internal Action<string>? _beforeMigrationWrite, _beforeMigrationCommit, _afterMigrationCommit;

    /// <summary>Test seam: the rename that puts an old file with the kept copies (from, to).</summary>
    internal Action<string, string> _keepMigratedCopy = static (from, to) => File.Move(from, to, overwrite: true);

    /// <summary>Test seam: the write that empties the manifest of an old merge whose output is ruled out (<see cref="RuleOldMergeOutputsOut"/>).</summary>
    internal Action<string> _emptyOldMergeManifest = static manifest => File.WriteAllBytes(manifest, []);

    /// <summary>
    /// The keys of the older-format files on disk (<c>*.seg.old</c>), each with its path: read off
    /// their names when the catalog scan ends and at every pass. See <see cref="HasOldFormatTwin"/>.
    /// </summary>
    private readonly ConcurrentDictionary<SegmentKey, string> _oldFormatWaiting = new();

    /// <summary>Whether <see cref="_oldFormatWaiting"/> has been read from the directory at least once.</summary>
    private volatile bool _oldFormatKeysKnown;

    /// <summary>When a listing for <see cref="_oldFormatWaiting"/> last failed (<see cref="Environment.TickCount64"/>; 0 = never).</summary>
    private long _oldFormatKeysTriedAt;

    /// <summary>
    /// Keys a pass has seen the catalog serve while their old file was there, each with the times of
    /// that old file's events: never written again by this process.
    /// </summary>
    private readonly ConcurrentDictionary<SegmentKey, (long Min, long Max)> _oldFormatServed = new();

    /// <summary>The times of a file whose header was not read: they lie inside any span (<see cref="Inside"/>).</summary>
    private static readonly (long Min, long Max) TimesUnknown = (long.MaxValue, long.MinValue);

    /// <summary>Why a file is not written again by this process, by path. Said once, when found.</summary>
    private readonly ConcurrentDictionary<string, OldFormatVerdict> _oldFormatLeft = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Failed attempts at a file for a reason of the moment, by path.</summary>
    private readonly ConcurrentDictionary<string, int> _oldFormatStrikes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Files passed over after a try that was put off for a reason of their own, by path, with the
    /// moment of that try (<see cref="Environment.TickCount64"/>) and the reason: not taken for
    /// <see cref="MigrationRetryAfter"/> after it.
    /// </summary>
    private readonly ConcurrentDictionary<string, (long At, string Why)> _oldFormatPassedOver = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The headers of the older-format files, by path: a file is not written to once it is set aside.</summary>
    private readonly ConcurrentDictionary<string, OldFormatHeader> _oldFormatHeaders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The veils of the deletions asked of migrated rows, by deletion; null for a filter that cannot be read.</summary>
    private readonly ConcurrentDictionary<long, EventVeil?> _migrationVeils = new();

    private long   _migratedFiles, _migratedEvents, _migrationLeftOut;
    private int    _migrationWaitingFiles, _migrationLeftFiles, _migrationWorking, _migrationBegunSaid, _migrationDoneSaid;
    private long   _migrationWaitingBytes, _migrationSaidAt;
    private string _migrationWaitsFor = "";

    private enum OldFormatVerdict { Damaged, TooLarge, NamedOtherwise, NotServed, SourcesServed, Failing }

    /// <summary>An older-format file on disk: its path, the key its name carries, its size and its header (null when it has none this reads).</summary>
    /// <param name="NotOne">Without a header, and for good: the file was read, and does not begin as a segment of these formats does.</param>
    private readonly record struct OldFile(string Path, SegmentKey Key, long Bytes, OldFormatHeader? Header, bool NotOne)
    {
        /// <summary>The times of its events, by its header.</summary>
        public (long Min, long Max) Times => Header is { } header ? (header.MinTimestampTicks, header.MaxTimestampTicks) : TimesUnknown;
    }

    /// <summary>How the migration stands. Costs nothing: what the last pass found.</summary>
    public OldFormatMigrationState OldFormatMigration
    {
        get
        {
            bool   enabled = _options.LogMigration.Enabled;
            int    waiting = Volatile.Read(ref _migrationWaitingFiles);
            string state   = !enabled ? "off"
                           : Volatile.Read(ref _migrationWorking) != 0 ? "working"
                           : waiting > 0 ? "waiting" : "idle";
            return new OldFormatMigrationState(
                enabled, state, state == "waiting" ? Volatile.Read(ref _migrationWaitsFor) : "",
                waiting, Volatile.Read(ref _migrationWaitingBytes), Volatile.Read(ref _migrationLeftFiles),
                Volatile.Read(ref _migratedFiles), Volatile.Read(ref _migratedEvents), Volatile.Read(ref _migrationLeftOut));
        }
    }

    /// <summary>
    /// Whether an older-format file of this key is on disk: then a segment the catalog serves under
    /// the key holds that file's events, and stays under the key until a pass has put the old file
    /// with the kept copies. Asked by the merge planner and by every rewrite of one file.
    ///
    /// <para>True for every key while the directory could not be listed: without the list nothing
    /// says which segment is such a twin.</para>
    /// </summary>
    internal bool HasOldFormatTwin(SegmentKey key)
    {
        if (!_oldFormatKeysKnown)
        {
            // Asked for every file of a plan: a listing that failed is tried again a second later, not for each.
            long at = Environment.TickCount64, tried = Volatile.Read(ref _oldFormatKeysTriedAt);
            if (tried != 0 && at - tried < 1000) return true;
            Volatile.Write(ref _oldFormatKeysTriedAt, at == 0 ? 1 : at);
            if (!TryNoteOldFormatKeys()) return true;
        }
        return !_oldFormatWaiting.IsEmpty && _oldFormatWaiting.ContainsKey(key);
    }

    /// <summary>
    /// Reads the keys of the <c>*.seg.old</c> files off their names. Called when the catalog scan
    /// ends — before a merge may plan — and by every pass. False when the directory cannot be listed.
    /// </summary>
    private bool TryNoteOldFormatKeys()
    {
        try
        {
            ThrowIfListFailsForTest(_segDir);
            var seen = new HashSet<SegmentKey>();
            foreach (var path in Directory.EnumerateFiles(_segDir, "*.seg" + OldFormatMark))
            {
                if (!TryParseSegmentKeyOfName(path, out var key)) continue;
                _oldFormatWaiting[key] = path;
                seen.Add(key);
            }
            foreach (var known in _oldFormatWaiting)
                if (!seen.Contains(known.Key)) _oldFormatWaiting.TryRemove(known);
            _oldFormatKeysKnown = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Log migration: {Dir} could not be listed for the files of an older format", _segDir);
            return false;
        }
    }

    /// <summary>
    /// Test seam: true for a directory the migration cannot list — the segments, for the files of
    /// an older format, or the logs of blocks. A static AsyncLocal, as <see cref="LookFailsForTest"/>
    /// is: it reaches the scan the constructor starts, and only the test's flows.
    /// </summary>
    internal static readonly AsyncLocal<Func<string, bool>?> ListFailsForTest = new();

    private static void ThrowIfListFailsForTest(string dir)
    {
        if (ListFailsForTest.Value is { } fails && fails(dir)) throw new IOException("the directory cannot be listed");
    }

    /// <summary>
    /// What waits, as the scan left it: how the migration stands until its first pass has judged each
    /// file. Without it the first half a minute of a start would say that nothing waits.
    /// </summary>
    private void NoteOldFormatWaitingAtStart()
    {
        if (_oldFormatWaiting.IsEmpty) return;
        int  files = 0;
        long bytes = 0;
        foreach (var path in _oldFormatWaiting.Values)
        {
            files++;
            try { bytes += new FileInfo(path).Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* counted by the pass */ }
        }
        Volatile.Write(ref _migrationWaitsFor, "the start");
        Volatile.Write(ref _migrationWaitingBytes, bytes);
        Volatile.Write(ref _migrationWaitingFiles, files);
    }

    /// <summary><c>{node}-{id}-{min}-{max}.seg</c>, or <c>{node}-{id}.seg</c> for a replica, with or without a mark after it → the key.</summary>
    private static bool TryParseSegmentKeyOfName(string path, out SegmentKey key)
    {
        key = default;
        ReadOnlySpan<char> name = Path.GetFileName(path.AsSpan());
        int seg = name.IndexOf(".seg", StringComparison.OrdinalIgnoreCase);
        if (seg <= 0) return false;
        name = name[..seg];
        int dash = name.IndexOf('-');
        if (dash <= 0) return false;
        var rest = name[(dash + 1)..];
        int next = rest.IndexOf('-');
        if (next >= 0) rest = rest[..next];
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (!uint.TryParse(name[..dash], System.Globalization.NumberStyles.None, invariant, out uint node)
            || !ulong.TryParse(rest, System.Globalization.NumberStyles.None, invariant, out ulong id)) return false;
        key = new SegmentKey(new NodeId(node), new SegmentId(id));
        return true;
    }

    /// <summary>
    /// One pass: settles the older-format files whose events are served already, then writes ONE
    /// file again — the newest that may be — if nothing holds it back. The caller paces the passes.
    /// </summary>
    /// <param name="storageLimitPassed">Whether the storage limit is passed now; null where there is none to ask.</param>
    public Task<OldFormatMigrationPass> MigrateOldFormatOnceAsync(Func<bool>? storageLimitPassed = null, CancellationToken ct = default) =>
        MigrateOldFormatOnceAsync(storageLimitPassed, DateTimeOffset.UtcNow, ct);

    /// <param name="now">The moment the periods are counted back from: the clock's, but for a test.</param>
    internal async Task<OldFormatMigrationPass> MigrateOldFormatOnceAsync(Func<bool>? storageLimitPassed, DateTimeOffset now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Not before the scan has said what the disk holds: until then a file's twin may not be in the
        // catalog yet. And not after a scan that failed: the catalog is then a part of what the disk holds.
        if (!_catalogLoad.IsCompletedSuccessfully)
            return PutOffPass(0, 0, 0, _catalogLoad.IsCompleted ? "a start that did not read every file" : "the start");
        if (!TryNoteOldFormatKeys()) return PutOffPass(0, 0, 0, "the list of files");

        var files   = ListOldFormatFiles();
        int settled = 0;

        // The merges of the release before FIRST, and what they rule: an output that will not be served
        // is recorded as such before a file of its merge is put away or written (RuleOldMergeOutputsOut).
        OldMerges? merges;
        bool       unruled = false;
        try
        {
            merges = ReadOldMerges();
            if (merges is not null && RuleOldMergeOutputsOut(merges, files, out unruled)) merges = ReadOldMerges();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Log migration: a merge manifest of the release before could not be read; the pass is left to the next");
            merges  = null;
            unruled = true;
        }
        if (unruled)
        {
            // Which file is a merge's source, or what a merge ruled, is not known: none is started, and none put away.
            NoteMigrationCounts(files.Count, BytesOf(files), Volatile.Read(ref _migrationLeftFiles));
            return PutOffPass(0, files.Count, Volatile.Read(ref _migrationLeftFiles), "a merge manifest");
        }

        // What is served already is no file to write: a crash after a commit, or a block's despill.
        for (int i = files.Count - 1; i >= 0; i--)
        {
            var file = files[i];
            if (!_segments.ContainsKey(file.Key) && !_oldFormatServed.ContainsKey(file.Key)) continue;
            _oldFormatServed.TryAdd(file.Key, file.Times);
            if (KeepAsMigratedCopy(file.Path, file.Key)) settled++;
            files.RemoveAt(i);
        }

        var policy = _retentionStore.GetPolicy();
        var ruling = ServiceTermRulingAt(now, out _);

        // Newest first: the events most likely to be asked for.
        files.Sort(static (a, b) =>
        {
            int byNewest = (b.Header?.MaxTimestampTicks ?? long.MinValue).CompareTo(a.Header?.MaxTimestampTicks ?? long.MinValue);
            return byNewest != 0 ? byNewest : string.CompareOrdinal(a.Path, b.Path);
        });

        OldFile? next    = null;
        int      waiting = 0, left = 0;
        long     waitingBytes = 0;
        string?  heldBy = null;
        var      logs = default(BlockLogs);
        foreach (var file in files)
        {
            switch (Judge(file, merges, policy, ruling, now, ref logs, out string? why))
            {
                case OldFileTurn.Now:
                    next ??= file;
                    waiting++;
                    waitingBytes += file.Bytes;
                    break;
                case OldFileTurn.Later:
                    heldBy ??= why;
                    waiting++;
                    waitingBytes += file.Bytes;
                    break;
                case OldFileTurn.Never:
                    left++;
                    break;
                case OldFileTurn.Copy:
                    // A source of a merge whose output is served: its events are in the output.
                    if (KeepAsMigratedCopy(file.Path, file.Key)) settled++;
                    break;
                case OldFileTurn.PastItsTerm:
                    break;   // retention's: it removes the file, and its events would go at once
            }
        }
        NoteMigrationCounts(waiting, waitingBytes, left);

        if (!_options.LogMigration.Enabled) return new OldFormatMigrationPass(0, 0, 0, settled, waiting, left, false, "");
        if (next is not { } take)
        {
            if (waiting > 0) return PutOffPass(settled, waiting, left, heldBy ?? "a later pass");
            SayMigrationDone(left);
            return new OldFormatMigrationPass(0, 0, 0, settled, 0, left, false, "");
        }

        if (WhatHoldsMigration(storageLimitPassed) is { } reason) return PutOffPass(settled, waiting, left, reason);
        // Too little room for THIS file keeps no smaller one waiting behind it: the new file is written
        // beside the old one, so a file needs its own size free, and the next may need a hundredth of it.
        long free = FreeBytesCountingParkedDeletes();
        if (free >= 0 && free < take.Bytes + MigrationFreeFloorBytes) return PassOver(take, settled, waiting, left, "free space");

        // Said BEFORE the gate is taken. Between taking it and the rewrite, which gives it back,
        // nothing may throw — and a logger can, a sink of whose cannot write: the gate then stayed
        // taken for as long as the process ran, with no merge, no deletion and no storage-limit pass.
        SayMigrationBegun(waiting, waitingBytes);
        if (!await EnterMergeGateAsync(MigrationMergeWait, ct).ConfigureAwait(false))
            return PutOffPass(settled, waiting, left, "a merge");

        Volatile.Write(ref _migrationWorking, 1);
        OldFormatWritten end;
        try
        {
            // The gate is given back by the rewrite, whatever it ends as.
            end = await MigrateOldFormatUnderGateAsync(take, merges, ct).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _migrationWorking, 0); }

        if (end.WaitsFor is { } waitsFor)
        {
            if (!end.ThisFileOnly) return PutOffPass(settled, waiting, left, waitsFor);
            return PassOver(take, settled, waiting, left, waitsFor);
        }

        // Whatever it ended as, it is no longer a file to write: done, a copy, gone, or left for good.
        waiting--;
        waitingBytes -= take.Bytes;
        if (end.Left) left++;
        if (end.Settled) settled++;
        NoteMigrationCounts(waiting, waitingBytes, left);
        if (!end.Done) return new OldFormatMigrationPass(0, 0, 0, settled, waiting, left, false, "");

        Interlocked.Increment(ref _migratedFiles);
        Interlocked.Add(ref _migratedEvents, end.Events);
        Interlocked.Add(ref _migrationLeftOut, end.LeftOut);
        SayMigrationProgress(waiting);
        // A rewrite holds a block of the old file, the writer's page and an index group: asked back
        // once it is over, as after a merge.
        ReleaseMaintenanceMemory();
        return new OldFormatMigrationPass(1, end.Events, end.LeftOut, settled, waiting, left, false, "");
    }

    private OldFormatMigrationPass PutOffPass(int settled, int waiting, int left, string waitsFor)
    {
        Volatile.Write(ref _migrationWaitsFor, waitsFor);
        return new OldFormatMigrationPass(0, 0, 0, settled, waiting, left, true, waitsFor);
    }

    /// <summary>
    /// A file held back by a reason of its own, not the server's: it is passed over for
    /// <see cref="MigrationRetryAfter"/>, and the files after it go on meanwhile. Not a pass put
    /// off: the next one is run at once, for the next file.
    /// </summary>
    private OldFormatMigrationPass PassOver(in OldFile file, int settled, int waiting, int left, string waitsFor)
    {
        _oldFormatPassedOver[file.Path] = (Environment.TickCount64, waitsFor);
        Volatile.Write(ref _migrationWaitsFor, waitsFor);
        return new OldFormatMigrationPass(0, 0, 0, settled, waiting, left, false, waitsFor);
    }

    private void NoteMigrationCounts(int waiting, long waitingBytes, int left)
    {
        Volatile.Write(ref _migrationWaitingFiles, Math.Max(0, waiting));
        Volatile.Write(ref _migrationWaitingBytes, Math.Max(0, waitingBytes));
        Volatile.Write(ref _migrationLeftFiles, left);
    }

    private static long BytesOf(List<OldFile> files)
    {
        long bytes = 0;
        foreach (var file in files) bytes += file.Bytes;
        return bytes;
    }

    private void SayMigrationBegun(int waiting, long waitingBytes)
    {
        if (Interlocked.Exchange(ref _migrationBegunSaid, 1) != 0) return;
        Volatile.Write(ref _migrationSaidAt, Environment.TickCount64);
        Volatile.Write(ref _migrationDoneSaid, 0);
        _logger.LogInformation(
            "Log migration: {Count} log segment file(s) of an older format, {Bytes:N0} bytes, are written again in the format " +
            "this build reads, in the background, the newest first. The events of each are served once it is done; the old " +
            "file is then kept as .seg.migrated for {Days} day(s). Ameto:LogMigration:Enabled turns this off",
            waiting, waitingBytes, _options.LogMigration.KeepOldFilesDays);
    }

    private void SayMigrationProgress(int waiting)
    {
        long said = Volatile.Read(ref _migrationSaidAt), at = Environment.TickCount64;
        if (waiting == 0 || at - said < 10 * 60_000 || Interlocked.CompareExchange(ref _migrationSaidAt, at, said) != said) return;
        _logger.LogInformation(
            "Log migration: {Done} file(s), {Events} event(s) are served again so far; {Waiting} file(s) wait",
            Volatile.Read(ref _migratedFiles), Volatile.Read(ref _migratedEvents), waiting);
    }

    private void SayMigrationDone(int left)
    {
        // Only by a process that had a file to write: an install with nothing of an older format says nothing.
        if (Volatile.Read(ref _migrationBegunSaid) == 0 || Interlocked.Exchange(ref _migrationDoneSaid, 1) != 0) return;
        Volatile.Write(ref _migrationBegunSaid, 0);
        _logger.LogInformation(
            "Log migration: done. {Files} file(s), {Events} event(s) of an older format are served again; {LeftOut} event(s) that a " +
            "deletion had asked to remove were not written; {Left} file(s) could not be written again and stay as .seg.old until " +
            "the period of their own events has passed",
            Volatile.Read(ref _migratedFiles), Volatile.Read(ref _migratedEvents), Volatile.Read(ref _migrationLeftOut), left);
    }

    /// <summary>The <c>*.seg.old</c> files with their headers. One gone since the listing is left out.</summary>
    private List<OldFile> ListOldFormatFiles()
    {
        var files = new List<OldFile>(_oldFormatWaiting.Count);
        var live  = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, path) in _oldFormatWaiting)
        {
            long bytes;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) continue;
                bytes = info.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            live.Add(path);
            OldFormatHeader? header = null;
            bool             notOne = false;
            if (_oldFormatHeaders.TryGetValue(path, out var known)) header = known;
            else if (OldFormatSegmentSource.TryReadHeader(path, out var read, out notOne)) _oldFormatHeaders[path] = (header = read).Value;
            files.Add(new OldFile(path, key, bytes, header, notOne));
        }
        foreach (var path in _oldFormatHeaders.Keys)
            if (!live.Contains(path)) _oldFormatHeaders.TryRemove(path, out _);
        return files;
    }

    private enum OldFileTurn { Now, Later, Never, Copy, PastItsTerm }

    /// <summary>Whether <paramref name="file"/> is one to write again, now or later, a copy of events served already, or neither.</summary>
    private OldFileTurn Judge(in OldFile file, OldMerges? merges, RetentionPolicy policy, ServiceTermRuling? ruling,
                              DateTimeOffset now, ref BlockLogs logs, out string? why)
    {
        why = null;
        if (_oldFormatLeft.ContainsKey(file.Path)) return OldFileTurn.Never;
        // No header this reads: not a segment of these formats, or one that cannot be read just now.
        // Retention removes it by its last write.
        if (file.Header is not { } header) return OldFileTurn.Never;
        if (header.NodeId != file.Key.Node.Value || header.SegmentId != file.Key.Id.Value)
        {
            // The catalog would know it by its header, and everything here knows it by its name.
            Leave(file.Path, OldFormatVerdict.NamedOtherwise, null,
                "Log migration: {File} is named after another segment than its header names and is left as it is; it is removed " +
                "when the period of its own events has passed", file.Path);
            return OldFileTurn.Never;
        }
        if (now.UtcTicks - header.MaxTimestampTicks > OldFormatTerm((int)header.MinLevel, policy, ruling).Ticks)
            return OldFileTurn.PastItsTerm;

        if (merges is not null)
        {
            // The output of a merge whose verdict was not to serve it.
            if (merges.NotServed.Contains(file.Path))
            {
                _oldFormatLeft.TryAdd(file.Path, OldFormatVerdict.NotServed);
                return OldFileTurn.Never;
            }
            // A source of a merge of the release before: its events are in that merge's output. Not a
            // file outside the times the output's name carries — every source the merge read lies
            // inside them, so that one is another segment under a source's name
            // (RecoverInterruptedMerge), and a file of its own: put away as a copy, its events were
            // served by nothing.
            if (merges.OutputOf.TryGetValue(file.Path, out var output) && Inside(file.Times, SpanOfMergeOutputName(output)))
            {
                if (OldMergeOutputServed(output, out _)) return OldFileTurn.Copy;
                // It waits for the output: served, this is a copy of it; ruled out, the manifest names
                // this file no longer and it is written by itself (RuleOldMergeOutputsOut). For as long
                // as the manifest names it, a start may still write the output.
                why = "a merge of the release before, whose output is not written again yet";
                return OldFileTurn.Later;
            }
        }

        // A level of a block whose log is still on disk: the despill writes that level again under
        // this id, and the file is then a copy of it.
        if (header.NodeId == _options.NodeId.Value)
        {
            if (!logs.Read) logs = BlocksWithLogOnDisk();
            why = "a block still to be written from its log";
            if (logs.Blocks is not { } blocks) return OldFileTurn.Later;   // not known: this node's files wait a pass
            for (ulong lvl = 0; lvl < LevelSegmentSlots; lvl++)
                if (header.SegmentId >= lvl && blocks.Contains(header.SegmentId - lvl)) return OldFileTurn.Later;
            why = null;
        }

        // Passed over after a try that was put off for a reason of its own.
        if (_oldFormatPassedOver.TryGetValue(file.Path, out var passed))
        {
            if (Environment.TickCount64 - passed.At < (long)MigrationRetryAfter.TotalMilliseconds)
            {
                why = passed.Why;
                return OldFileTurn.Later;
            }
            _oldFormatPassedOver.TryRemove(file.Path, out _);
        }
        return OldFileTurn.Now;
    }

    /// <summary>The blocks whose log is on disk, as one pass read them: <see cref="Blocks"/> is null when the listing failed.</summary>
    private readonly record struct BlockLogs(bool Read, HashSet<ulong>? Blocks);

    /// <summary>The blocks whose write-ahead log or spill file is on disk, read off their names.</summary>
    private BlockLogs BlocksWithLogOnDisk()
    {
        var blocks = new HashSet<ulong>();
        try
        {
            ThrowIfListFailsForTest(_walDir);
            foreach (var file in Directory.EnumerateFiles(_walDir))
                if ((file.EndsWith(".wal", StringComparison.OrdinalIgnoreCase) || file.EndsWith(SpillExtension, StringComparison.OrdinalIgnoreCase))
                    && TryParseBlockId(file, out ulong block))
                    blocks.Add(block);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Log migration: {Dir} could not be listed for the logs of blocks", _walDir);
            return new BlockLogs(true, null);
        }
        return new BlockLogs(true, blocks);
    }

    /// <summary>What keeps any file from being started now, or null. Asked before the merge gate is taken.</summary>
    private string? WhatHoldsMigration(Func<bool>? storageLimitPassed)
    {
        // Never a file without its indexes.
        if (IndexSinkFactory is null && !_allowIndexlessMerge) return "the index layer";
        // The server takes events faster than it writes them: the disk and the permits are theirs.
        if (IsSpilling || SpillFilesPending > 0) return "events still to be written";
        if (MemoryIsTight()) return "memory";
        if (storageLimitPassed?.Invoke() == true) return "the storage limit";
        return null;
    }

    private bool MemoryIsTight()
    {
        if (_migrationMemoryTight is { } asked) return asked();
        int percent = RamPressureService.GetSystemRamPercent(out bool scopedToThisProcess);
        return MemoryIsTightAt(percent, scopedToThisProcess, _options.RamTargetPercent);
    }

    /// <summary>
    /// Whether a reading of memory holds the migration back: only a reading of this process against
    /// its own ceiling — a container's limit, or the one <c>config.yml</c> gives it
    /// (<see cref="ProcessLimits"/>) — that is at the target or over it. The memory of a whole host
    /// is other tenants' too, and not the migration's to wait for.
    /// </summary>
    internal static bool MemoryIsTightAt(int percent, bool scopedToThisProcess, int targetPercent) =>
        scopedToThisProcess && percent >= targetPercent;

    /// <summary>How a rewrite of one file ended (<see cref="MigrateOldFormatUnderGateAsync"/>).</summary>
    /// <param name="ThisFileOnly">What it waits for is this file's own, and no reason not to take another.</param>
    private readonly record struct OldFormatWritten(
        bool Done, long Events, long LeftOut, bool Settled, bool Left, string? WaitsFor, bool ThisFileOnly)
    {
        public static OldFormatWritten Later(string why) => new(false, 0, 0, false, false, why, false);
        public static OldFormatWritten LaterForThisFile(string why) => new(false, 0, 0, false, false, why, true);
        public static OldFormatWritten Gone => default;
        public static OldFormatWritten WasCopy => new(false, 0, 0, true, false, null, false);
        public static OldFormatWritten NotWritten => new(false, 0, 0, false, true, null, false);
        public static OldFormatWritten Served(long events, long leftOut) => new(true, events, leftOut, false, false, null, false);
    }

    /// <summary>
    /// Writes <paramref name="file"/> again and serves it. The caller has taken the merge gate, and
    /// this gives it back.
    ///
    /// <para>Under the gate no other rewrite runs, and no preview of a deletion can begin — a preview
    /// lists its files under the gate — so the deletions read here are all there will be until the
    /// file is in the catalog: one begun after that finds it there.</para>
    ///
    /// <para>Built with the owner builder for the reason <see cref="MergeUnderGateAsync"/> is: it
    /// holds the gate across its waits.</para>
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder<>))]
    private async Task<OldFormatWritten> MigrateOldFormatUnderGateAsync(OldFile file, OldMerges? merges, CancellationToken ct)
    {
        try { await Task.Yield(); }
        catch
        {
            Volatile.Write(ref _mergeGate, 0);
            throw;
        }
        try
        {
            var    header = file.Header!.Value;
            var    key    = file.Key;
            var    times  = file.Times;
            string final  = file.Path[..^OldFormatMark.Length];
            // Named here, before the permit is taken: between taking it and the try that gives it back nothing may throw.
            string tmp    = final + ".tmp";

            // Served since the pass listed it: a despill's level.
            if (_segments.ContainsKey(key))
            {
                _oldFormatServed.TryAdd(key, times);
                KeepAsMigratedCopy(file.Path, key);
                return OldFormatWritten.WasCopy;
            }
            // A file under its name that the catalog does not serve is somebody's on its way in, or one
            // a look cannot see: not this pass's to write over.
            if (Look(final) != Presence.Gone) return OldFormatWritten.LaterForThisFile("a file under its name");
            if (IndexSinkFactory is null && !_allowIndexlessMerge) return OldFormatWritten.Later("the index layer");

            // A preview may be about to become a deletion, and what it will hide is not recorded yet:
            // the file waits for it. One whose time has run out can no longer become one (BeginDeletion).
            if (DeletionsUnread) return OldFormatWritten.Later("the record of deletions");
            EventVeil? veil;
            VeilAnswer answer;
            // Both under the lock a preview is confirmed under (BeginDeletion): a confirmation that
            // read the clock a moment before its preview's time ran out is either recorded by now, and
            // among the deletions read here, or has not begun, and will be refused. Asked without it,
            // a confirmation still writing its record read as a preview nobody had confirmed, and the
            // file was written with the events that deletion was about to remove.
            lock (_holdLock)
            {
                long tick = Environment.TickCount64;
                foreach (var hold in Holds())
                    if (hold.Deletion is null && tick <= hold.ExpiresAt) return OldFormatWritten.Later("a deletion being previewed");
                answer = DeletionVeilFor(header.MinTimestampTicks, header.MaxTimestampTicks, out veil);
            }
            switch (answer)
            {
                case VeilAnswer.RecordUnread: return OldFormatWritten.Later("the record of deletions");
                case VeilAnswer.FilterUnread: return OldFormatWritten.LaterForThisFile("a deletion whose filter cannot be read");
            }

            // The output of a merge of the release before, one of whose sources is served: written,
            // it would serve that source's events twice. A pass rules such an output out before it
            // comes this far (RuleOldMergeOutputsOut); this is for a source served since, and the next
            // pass records it.
            List<string>? sources = null;
            var           span    = SpanOfMergeOutputName(final);
            if (merges is not null && merges.SourcesOf.TryGetValue(file.Path, out sources))
                foreach (var source in sources)
                    if (TryParseSegmentKeyOfName(source, out var sourceKey) && ServedInside(sourceKey, span))
                    {
                        LeaveForAServedSource(file.Path);
                        return OldFormatWritten.NotWritten;
                    }

            // One heavy-phase permit, as a merge takes one: what a flush builds and this are counted together.
            ct.ThrowIfCancellationRequested();
            for (int pause = 1; !_flushConcurrency.Wait(0); )   // never queued in it (OwnerPoll)
                await OwnerPoll(_flushConcurrency, ref pause, 0, ct).ConfigureAwait(false);

            // The rewrite runs in this frame, and the permit goes back by plain code and in the catches,
            // not in a finally: nothing of it runs on when this method goes on (see MergeSourcesAsync).
            SegmentInfo? written;
            long         leftOut, cut;
            try
            {
                _beforeMigrationWrite?.Invoke(file.Path);
                written = WriteMigrated(file.Path, header, tmp, veil, ct, out leftOut, out cut);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                ReleaseHeavyPermit();
                throw;
            }
            catch (Exception ex)
            {
                ReleaseHeavyPermit();
                return NotMigrated(file, ex);
            }
            ReleaseHeavyPermit();

            // The sources of a merge this file is the output of hold the same events: with the kept
            // copies BEFORE the output is served, so that at no moment both are files to write.
            if (sources is not null)
                foreach (var source in sources)
                {
                    var there = Look(source);
                    if (there == Presence.Gone) continue;
                    // Another segment under a source's name holds none of these events: a file of its own (Judge).
                    if (there == Presence.There && OldFileOutside(source, span)) continue;
                    if (there == Presence.Unknown || !TryParseSegmentKeyOfName(source, out var sourceKey) || !KeepAsMigratedCopy(source, sourceKey))
                    {
                        TryDelete(tmp);
                        return OldFormatWritten.LaterForThisFile("a file of its merge that cannot be moved");
                    }
                }

            if (written is not { } info)
            {
                // Every event of it is one a deletion had asked to remove: there is nothing to serve.
                _oldFormatServed.TryAdd(key, times);
                KeepAsMigratedCopy(file.Path, key);
                _logger.LogDebug("Log migration: {File} held only events a deletion had asked to remove ({LeftOut}); nothing of it is served",
                    Path.GetFileName(file.Path), leftOut);
                return OldFormatWritten.Served(0, leftOut);
            }

            _beforeMigrationCommit?.Invoke(file.Path);
            bool twin = false;
            try
            {
                // The move and the entry as one step for an import and a delete, which take these locks:
                // an entry under this key that got there first keeps it.
                lock (_importLock)
                lock (_scanDeleteGate)
                {
                    if (_segments.ContainsKey(key)) twin = true;
                    else
                    {
                        File.Move(tmp, final, overwrite: false);
                        info = info.At(final);
                        if (!_segments.TryAdd(key, info))
                        {
                            // An entry got there between the look and the add. The file just moved is this
                            // pass's, and is taken back — unless the entry names this very path: then its
                            // own file is on its way to it.
                            twin = true;
                            if (!_segments.TryGetValue(key, out var other) || !string.Equals(other.FilePath, final, StringComparison.OrdinalIgnoreCase))
                                TryDelete(final);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(tmp);
                return NotMigrated(file, ex);
            }
            if (twin)
            {
                TryDelete(tmp);
                _oldFormatServed.TryAdd(key, times);
                KeepAsMigratedCopy(file.Path, key);
                return OldFormatWritten.WasCopy;
            }

            // Served. From here the old file is a copy; until it is renamed the entry is its twin and
            // stays under its key (HasOldFormatTwin), and a start in between finds both and settles them.
            _oldFormatServed.TryAdd(key, times);
            _oldFormatStrikes.TryRemove(file.Path, out _);
            _afterMigrationCommit?.Invoke(final);
            KeepAsMigratedCopy(file.Path, key);

            _logger.LogDebug(
                "Log migration: {File} written again: {Events} event(s), {Before:N0} → {After:N0} bytes; {LeftOut} left out for " +
                "deletions, {Cut} with a text cut to its limit",
                Path.GetFileName(final), info.EventCount, file.Bytes, info.CompressedBytes, leftOut, cut);
            return OldFormatWritten.Served(info.EventCount, leftOut);
        }
        finally { Volatile.Write(ref _mergeGate, 0); }
    }

    /// <summary>
    /// Reads the old file and writes its rows, less those <paramref name="veil"/> hides, to
    /// <paramref name="tmp"/> under the node and id its header names. Null, and no file, when every
    /// row was left out. What was written and what was left out add up to the header's count, or
    /// nothing is left at <paramref name="tmp"/> and this throws.
    ///
    /// <para>Synchronous, in its caller's frame, as <see cref="MergeToCold(List{SegmentReader}, SegmentId, string, long, CancellationToken)"/>
    /// is and for its reason.</para>
    /// </summary>
    private SegmentInfo? WriteMigrated(string path, OldFormatHeader header, string tmp, EventVeil? veil, CancellationToken ct,
                                       out long leftOut, out long cut)
    {
        leftOut = cut = 0;
        OldFormatSegmentSource? source = null;
        OldFormatRows?          rows   = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            // One block of the old file is held whole, and its packed bytes beside it while it is
            // unpacked: within what a merge may hold of its sources, and never more than the release
            // that wrote the file read at once.
            long most = _migrationMostBlockBytes ?? Math.Min(2L * HotTierSegment.ChunkPayloadBytes, _mergeSourcesBudgetBytes / 2);
            source = OldFormatSegmentSource.Open(path, most);

            // A deletion is asked of the event as it was stored; the limits are applied to what is left.
            MergeRowDrop? drop = veil is null ? null : new VeilRowDrop(veil);
            rows = new OldFormatRows(this, drop is null ? source : new RowsLeftSource(source, drop));

            SegmentInfo info;
            using (var writer = new SegmentWriter(tmp, _groupPayloadBudgetBytes, SegmentCompression.High)
                                { WritesCountsSummary = _segmentsCarryCounts })
            {
                writer.WriteEvents(rows, IndexSinkFactory, ct);
                info = writer.Finalise(new NodeId(header.NodeId), new SegmentId(header.SegmentId));
            }
            source.Dispose();
            source = null;

            leftOut = drop?.Dropped ?? 0;
            cut     = rows.Cut;
            if (info.EventCount + leftOut != header.EventCount)
                throw new InvalidDataException(
                    $"the rewrite of {path} wrote {info.EventCount} events and left out {leftOut}, and its header counts {header.EventCount}");
            if (info.EventCount == 0)
            {
                File.Delete(tmp);
                return null;
            }
            ct.ThrowIfCancellationRequested();
            return info;
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
        finally
        {
            rows?.Dispose();
            source?.Dispose();
        }
    }

    /// <summary>What becomes of a file whose rewrite failed: left for good where the failure is the file's or the host's, tried again where it is the moment's.</summary>
    private OldFormatWritten NotMigrated(in OldFile file, Exception ex)
    {
        if (ex is FileNotFoundException or DirectoryNotFoundException) return OldFormatWritten.Gone;   // retention's, since the listing
        if (ex is OldFormatBlockTooLargeException)
        {
            Leave(file.Path, OldFormatVerdict.TooLarge, ex,
                "Log migration: {File} holds a block larger than this host reads at once and is left as it is; it is removed when " +
                "the period of its own events has passed", file.Path);
            return OldFormatWritten.NotWritten;
        }
        if (FileBounds.DescribesContent(ex))
        {
            Leave(file.Path, OldFormatVerdict.Damaged, ex,
                "Log migration: {File} cannot be read as the format it names and is left as it is; it is removed when the period " +
                "of its own events has passed", file.Path);
            return OldFormatWritten.NotWritten;
        }

        // The moment's: a disk that filled, a share that blinked, memory. Tried again, a few times.
        int strikes = _oldFormatStrikes.AddOrUpdate(file.Path, 1, static (_, n) => n + 1);
        if (strikes >= MigrationStrikes)
        {
            Leave(file.Path, OldFormatVerdict.Failing, ex,
                "Log migration: {File} could not be written again in {Tries} tries and is left as it is until the next start",
                file.Path, strikes);
            return OldFormatWritten.NotWritten;
        }
        _logger.LogDebug(ex, "Log migration: {File} could not be written again; tried again at a later pass", file.Path);
        return OldFormatWritten.LaterForThisFile("a failure of the moment");
    }

    /// <summary>Records why a file is not written again by this process and says it, once.</summary>
    private void Leave(string path, OldFormatVerdict verdict, Exception? ex, string message, params object?[] args)
    {
        if (_oldFormatLeft.TryAdd(path, verdict)) _logger.LogWarning(ex, message, args);
    }

    /// <summary>
    /// Puts an older-format file whose events are served with the kept copies: renamed
    /// <c>.seg.migrated</c>, its last write set to now — what its days are counted from — or removed
    /// at once where no copy is kept. False when it could not be: the next pass tries again, and
    /// until then the segment that serves its events stays under its key.
    /// </summary>
    private bool KeepAsMigratedCopy(string path, SegmentKey key)
    {
        try
        {
            if (_options.LogMigration.KeepOldFilesDays <= 0) _deleteOldFormatFile(path);
            else
            {
                // The date first: a copy whose rename worked and whose date did not would go at the next retention pass.
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                _keepMigratedCopy(path, path[..^OldFormatMark.Length] + MigratedMark);
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Gone since the listing: there is nothing to keep.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Log migration: {File} could not be put with the kept copies; the next pass tries again", path);
            return false;
        }
        _oldFormatWaiting.TryRemove(new KeyValuePair<SegmentKey, string>(key, path));
        _oldFormatHeaders.TryRemove(path, out _);
        return true;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a .tmp is swept at the next start */ }
    }

    private enum VeilAnswer { Known, RecordUnread, FilterUnread }

    /// <summary>
    /// The veil of every deletion that hid events in <paramref name="minTicks"/>..<paramref name="maxTicks"/>,
    /// null when there is none. Not <see cref="VeilAnswer.Known"/> when what a deletion hid cannot be
    /// said — the record of deletions cannot be read, which holds every file, or a filter in this
    /// range cannot, which holds the files of that range: written without it, events that were
    /// asked to be removed would be served.
    /// </summary>
    private VeilAnswer DeletionVeilFor(long minTicks, long maxTicks, out EventVeil? veil)
    {
        veil = null;
        if (DeletionStore is not { } store) return VeilAnswer.Known;

        IReadOnlyList<LogDeletion> deletions;
        try { deletions = store.NotStopped(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Log migration: the deletions of log events could not be read; the pass is left to the next");
            return VeilAnswer.RecordUnread;
        }

        foreach (var deletion in deletions)
        {
            if (deletion.ToTicks < minTicks || deletion.FromTicks > maxTicks) continue;
            if (!_migrationVeils.TryGetValue(deletion.Id, out var one))
            {
                if (VeilCompiler is not { } compiler)
                {
                    if (_migrationVeils.TryAdd(-1, null))
                        _logger.LogWarning(
                            "Log migration: log events were deleted by a filter, and this engine was given nothing to read a filter " +
                            "with: the files of an older format that hold events of those ranges are not written again");
                    veil = null;
                    return VeilAnswer.FilterUnread;
                }
                try { one = compiler.Compile(deletion.Filter, deletion.FromTicks, deletion.ToTicks); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    one = null;
                    _logger.LogWarning(ex,
                        "Log migration: the filter of deletion {Id} cannot be read: the files of an older format that hold events " +
                        "of its range are not written again, and are removed when the period of their own events has passed",
                        deletion.Id);
                }
                _migrationVeils[deletion.Id] = one;
            }
            if (one is null)
            {
                veil = null;
                return VeilAnswer.FilterUnread;
            }
            veil = veil is null ? one : new EitherVeil(veil, one);
        }
        return VeilAnswer.Known;
    }

    /// <summary>
    /// The rows of an old file as they are stored now: a message template or an exception longer
    /// than the limit in force is cut to it, as the door cuts one (<see cref="CutToLimits"/>).
    ///
    /// <para>Every row fits a segment, cut or not: it lay in one block of the old file, and no block
    /// is read that is larger than <see cref="OldFormatSegmentSource.MostAnyBlockBytes"/> — well
    /// within <see cref="SegmentWriter.MaxRowBytes"/>. A test holds the two figures to that.</para>
    /// </summary>
    private sealed class OldFormatRows(StorageEngine engine, ISegmentEventSource inner) : ISegmentEventSource, IDisposable
    {
        private byte[]? _rented;

        /// <summary>Rows whose template or exception was cut.</summary>
        public long Cut { get; private set; }

        public bool TryReadNext(out SegmentEventRef ev)
        {
            // The row before has been copied by the writer: its cut exception goes back.
            Return();
            if (!inner.TryReadNext(out ev)) return false;

            string?            template  = ev.MessageTemplate;
            ReadOnlySpan<byte> exception = ev.ExceptionPayload;
            if (engine.MessageTooLong(template) || exception.Length > engine._maxExceptionBytes)
            {
                var header = default(LogEventHeader);
                header.MessageTemplatePoolIndex = -1;
                engine.CutToLimits(ref header, ref template, ref exception, out _rented, out int messageWas, out int exceptionWas, rows: null);
                if ((messageWas | exceptionWas) != 0) Cut++;
                ev = new SegmentEventRef(ev.Id, ev.TimestampUtcTicks, ev.Level, ev.TraceIdHi, ev.TraceIdLo, ev.SpanId,
                                         template ?? string.Empty, ev.ServiceName, ev.Properties, exception);
            }
            return true;
        }

        private void Return()
        {
            if (_rented is null) return;
            LargeArrayPool<byte>.Shared.Return(_rented);
            _rented = null;
        }

        public void Dispose() => Return();
    }

    /// <summary>
    /// The merges the release before left unfinished, read from their manifests: which old file is the
    /// output of one, which is a source of one, and which outputs were not to be served. A manifest
    /// is such a merge's when its output stands beside it as <c>.seg.old</c> or <c>.seg.migrated</c>;
    /// a merge of this build is the recovery sweep's.
    /// </summary>
    private sealed class OldMerges
    {
        /// <summary>A source's <c>.seg.old</c> path → its merge's output, as the manifest names it (<c>….seg</c>).</summary>
        public readonly Dictionary<string, string> OutputOf = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>An output's <c>.seg.old</c> path → the <c>.seg.old</c> paths of the files it was merged from.</summary>
        public readonly Dictionary<string, List<string>> SourcesOf = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The <c>.seg.old</c> paths of outputs whose manifest was emptied: a verdict not to serve them.</summary>
        public readonly HashSet<string> NotServed = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the output of an old merge is served, or was: the catalog names its key, this process
    /// saw it served, or its old file is with the kept copies. <paramref name="unknown"/>: a look for
    /// that copy failed, and nothing says either way.
    /// </summary>
    private bool OldMergeOutputServed(string output, out bool unknown)
    {
        unknown = false;
        if (TryParseSegmentKeyOfName(output, out var key) && (_segments.ContainsKey(key) || _oldFormatServed.ContainsKey(key))) return true;
        switch (Look(output + MigratedMark))
        {
            case Presence.There:   return true;
            case Presence.Unknown: unknown = true; break;
        }
        return false;
    }

    /// <summary>Whether <paramref name="times"/> lie inside <paramref name="span"/>: times that are not known do, and all do in a span of all time.</summary>
    private static bool Inside((long Min, long Max) times, (long Min, long Max) span) =>
        times == TimesUnknown || (times.Min >= span.Min && times.Max <= span.Max);

    /// <summary>
    /// Whether a segment under <paramref name="key"/> is served, or was seen served by this process,
    /// with its events inside <paramref name="span"/> — the times a merge output's name carries. One
    /// outside them is not the file that merge read, whatever its name (<see cref="RecoverInterruptedMerge"/>).
    /// </summary>
    private bool ServedInside(SegmentKey key, (long Min, long Max) span) =>
        (_segments.TryGetValue(key, out var entry) && Inside((entry.MinTimestampTicks, entry.MaxTimestampTicks), span))
        || (_oldFormatServed.TryGetValue(key, out var times) && Inside(times, span));

    /// <summary>
    /// Whether the old file at <paramref name="path"/> lies outside <paramref name="span"/> by its own
    /// header. Not when its header cannot be read: such a file goes as a source did
    /// (<see cref="ListedFileOutsideSpan"/>).
    /// </summary>
    private bool OldFileOutside(string path, (long Min, long Max) span)
    {
        if (!_oldFormatHeaders.TryGetValue(path, out var header) && !OldFormatSegmentSource.TryReadHeader(path, out header)) return false;
        return !Inside((header.MinTimestampTicks, header.MaxTimestampTicks), span);
    }

    private void LeaveForAServedSource(string path) =>
        Leave(path, OldFormatVerdict.SourcesServed, null,
            "Log migration: {File} is the output of a merge the release before did not finish, and a file it was " +
            "merged from is served already: it is left as it is, and removed when the period of its own events has passed",
            path);

    /// <summary>
    /// Rules out, where every later start reads it, the outputs of the old merges that are not to be
    /// served: one whose bytes will not be written again, and one a source of which is served
    /// already — written, it would serve that source's events twice. The ruling is the mark the
    /// release before left for the same verdict, the manifest emptied (<see cref="RecoverTornMerge"/>):
    /// <see cref="ReadOldMerges"/> then names the output as not served, and the files the merge read
    /// are named by no manifest — each is written by itself.
    ///
    /// <para>On disk, and BEFORE a file of the merge is written or put away. Kept in mind only, the
    /// reason an output was left did not outlive the process: the next start met a source written
    /// and the output not, left the output for that, and the sources still to be written waited for
    /// an output nobody would write, until retention took them. And the segment that serves a
    /// source is an ordinary one once the source's old file is with the copies: merged away, nothing
    /// says the source was served, and a later start wrote the output beside it.</para>
    ///
    /// <para>An output whose attempts failed for a reason of the moment (<see cref="OldFormatVerdict.Failing"/>)
    /// is not ruled out: the next start tries it, and the files of its merge wait with it.</para>
    /// </summary>
    /// <param name="failed">
    /// A ruling that was due could not be recorded, or whether an output is served could not be
    /// looked up: nothing of the pass is done.
    /// </param>
    /// <returns>Whether a manifest was emptied: the merges are to be read again.</returns>
    private bool RuleOldMergeOutputsOut(OldMerges merges, List<OldFile> files, out bool failed)
    {
        failed = false;
        bool ruled = false;
        foreach (var file in files)
        {
            if (!merges.SourcesOf.TryGetValue(file.Path, out var sources)) continue;
            string output = file.Path[..^OldFormatMark.Length];
            // Served: the files it was merged from are copies of it.
            if (OldMergeOutputServed(output, out bool unknown)) continue;
            // A look that did not answer: nothing says whether it is served, and nothing of the pass is
            // done on a guess — a file of the merge put away now could not be told from a copy later.
            if (unknown)
            {
                failed = true;
                continue;
            }

            bool never = file.Header is null
                ? file.NotOne
                : _oldFormatLeft.TryGetValue(file.Path, out var verdict)
                  && verdict is not (OldFormatVerdict.Failing or OldFormatVerdict.NotServed);
            if (!never)
            {
                var span = SpanOfMergeOutputName(output);
                foreach (var source in sources)
                    if (TryParseSegmentKeyOfName(source, out var sourceKey) && ServedInside(sourceKey, span))
                    {
                        LeaveForAServedSource(file.Path);
                        never = true;
                        break;
                    }
            }
            if (!never) continue;

            string manifest = output + ".mergemanifest";
            try
            {
                _emptyOldMergeManifest(manifest);
                ruled = true;
                _logger.LogInformation(
                    "Log migration: the output {File} of a merge the release before did not finish is not written again; the " +
                    "files it was merged from that are still on disk are written again themselves",
                    Path.GetFileName(file.Path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed = true;
                _logger.LogDebug(ex, "Log migration: the manifest {Manifest} could not be written; the files of its merge wait for it", manifest);
            }
        }
        return ruled;
    }

    /// <exception cref="IOException">A manifest could not be read: nothing says which files are a merge's.</exception>
    private OldMerges? ReadOldMerges()
    {
        OldMerges? merges = null;
        foreach (var manifest in Directory.EnumerateFiles(_segDir, "*.mergemanifest"))
        {
            string output = manifest[..^".mergemanifest".Length];
            if (Look(output + OldFormatMark) == Presence.Gone && Look(output + MigratedMark) == Presence.Gone) continue;

            merges ??= new OldMerges();
            string   outputOld = output + OldFormatMark;
            string[] lines;
            try { lines = _readMergeManifest(manifest); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }   // gone since the listing

            var sources = new List<string>(lines.Length);
            foreach (var name in lines)
            {
                if (!IsListedSourceName(name)) continue;
                string source = Path.Combine(_segDir, name);
                if (string.Equals(source, output, StringComparison.OrdinalIgnoreCase)) continue;
                sources.Add(source + OldFormatMark);
                merges.OutputOf[source + OldFormatMark] = output;
            }
            // An emptied manifest is a verdict that holds: the output is not to be served, and the
            // files it listed are named nowhere any more — each is a file of its own.
            if (sources.Count == 0) merges.NotServed.Add(outputOld);
            else merges.SourcesOf[outputOld] = sources;
        }
        return merges;
    }

    /// <summary>
    /// Removes the kept copies (<c>*.seg.migrated</c>) whose days have passed, counted from the
    /// moment their events were served again, and those whose own events are past their term: a
    /// copy is kept for a return to the release that wrote it, and no longer than the events it
    /// would bring back.
    /// </summary>
    private (int Files, long Bytes) DeleteMigratedCopies(RetentionPolicy policy, ServiceTermRuling? ruling, DateTimeOffset now)
    {
        int  files = 0;
        long bytes = 0, keepTicks = TimeSpan.FromDays(Math.Max(0, _options.LogMigration.KeepOldFilesDays)).Ticks;
        try
        {
            foreach (var path in Directory.EnumerateFiles(_segDir, "*.seg" + MigratedMark))
            {
                try
                {
                    bool due = now.UtcTicks - File.GetLastWriteTimeUtc(path).Ticks > keepTicks;
                    if (!due && SegmentReader.TryReadExpiryOfHeader(path, out long maxTicks, out var minLevel))
                        due = now.UtcTicks - maxTicks > OldFormatTerm((int)minLevel, policy, ruling).Ticks;
                    if (!due) continue;

                    long length = new FileInfo(path).Length;
                    _deleteOldFormatFile(path);
                    files++;
                    bytes += length;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { /* gone since the listing */ }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(ex, "Retention: the kept copy {File} could not be removed; the next pass tries again", path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Retention: {Dir} could not be listed for kept copies of older-format segment files", _segDir);
        }
        if (files > 0)
            _logger.LogInformation(
                "Retention: deleted {Count} kept copy(ies) of older-format segment files ({Bytes:N0} bytes) whose events are served " +
                "from the files written again", files, bytes);
        return (files, bytes);
    }
}
