using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Storage;

/// <summary>
/// The log files on the disk, by what holds them: the segments the catalog names and, outside it,
/// the write-ahead logs, the segments set aside as damaged and those of an older format — with the
/// copies kept of the older-format files whose events are served again (<c>*.seg.migrated</c>).
/// </summary>
public readonly record struct LogDiskUsage(long CatalogBytes, long WalBytes, long QuarantinedBytes, long OldFormatBytes)
{
    /// <summary>What the limit's size is compared with, and what the settings page shows as "Logs".</summary>
    public long Total => CatalogBytes + WalBytes + QuarantinedBytes + OldFormatBytes;

    internal long OutsideCatalog => WalBytes + QuarantinedBytes + OldFormatBytes;
}

public sealed partial class StorageEngine
{
    // ── The storage limit ─────────────────────────────────────────────────────
    //
    // An administrator may keep the log files under a size and the disk above a free space. When
    // either is passed, the files whose newest event is oldest go first, whatever their level or
    // service, until both hold again — and no file with an event younger than a day goes at all:
    // a burst that fills the limit in an hour must not take the hour with it. What is left then
    // is said, not removed.
    //
    // Whole files, as retention removes them, through the same delete: nothing here reads a row.
    // Two things come first. What has passed its own term goes before the limit takes anything a
    // term would have kept. And the files go between merges, under the merge gate: a merge that
    // had one of them open would write its events into its output and bring them back.
    //
    // A removed file is not free space everywhere. A reader that still maps it holds its blocks
    // (Linux; on Windows such a file is parked and counted where it lies), a snapshot of the volume
    // holds them for as long as it lives, a network share may answer late. Were the free space
    // judged by the disk alone there, every look would find the same space short and remove as
    // much again, until nothing older than a day was left. So what a pass removed for the free
    // space is counted as freed from then on, and written off as the disk is seen to rise: on a
    // disk that gives the space back, at the next pass; on one that does not, never — and then
    // nothing more goes for the same shortfall, and the pass says what the disk still owes.
    //
    // Before a limit is saved an administrator is told what it would remove (PlanStorageLimit):
    // the pass's own measure, its own order and its own arithmetic, with nothing removed and
    // nothing written down.
    //
    // Off the hot paths — a pass an hour, and a look a minute at what costs nothing to ask.

    /// <summary>What the limit never removes: a file with an event newer than this.</summary>
    internal static readonly TimeSpan StorageLimitYoungest = TimeSpan.FromDays(1);

    /// <summary>How long a pass waits for a running merge to end before it leaves the files to the next pass.</summary>
    internal TimeSpan StorageLimitMergeWait = TimeSpan.FromMinutes(5);

    /// <summary>The free space of the volume that holds a directory, or -1; a test's disk stands in here.</summary>
    internal Func<string, long> _volumeAvailableBytes = VolumeAvailableBytes;

    /// <summary>The size of the volume that holds a directory, or 0; a test's disk stands in here.</summary>
    internal Func<string, long> _volumeTotalBytes = VolumeTotalBytes;

    /// <summary>
    /// Under <see cref="_unfreedLock"/>: the bytes removed for the free space that the disk has not
    /// given back, and the free space they are counted over — the disk's when the last of them
    /// went, then every height it has reached since.
    /// </summary>
    private long _unfreedBytes, _unfreedBase;
    private readonly Lock _unfreedLock = new();

    /// <summary>One pass at a time: two measuring the same files would each remove what both needed gone.</summary>
    private readonly SemaphoreSlim _storageLimitGate = new(1, 1);

    /// <summary>The bytes outside the catalog as last measured, for the look between passes.</summary>
    private long _logBytesOutsideCatalog;

    /// <summary>When (<see cref="Environment.TickCount64"/>, never 0) a limit that cannot be kept was last said, or 0.</summary>
    private long _storageLimitUnkeptSaidAt;

    /// <summary>When it was last said that the log files cannot be listed (TickCount64; 0 = not since they last could).</summary>
    private long _storageLimitUnlistedSaidAt;

    /// <summary>Runs in a pass that has taken the merge gate, before it lists what to remove (tests).</summary>
    internal Action? _afterStorageLimitGate;

    /// <summary>The log files on the disk, measured now: a listing of two directories.</summary>
    public LogDiskUsage MeasureLogDisk() => MeasureLogDisk(out _);

    /// <summary>
    /// The size of the disk that holds the log files and what it has free: -1 for the free space
    /// and 0 for the size when the disk cannot say.
    /// </summary>
    public (long FreeBytes, long TotalBytes) MeasureDisk() => (_volumeAvailableBytes(_segDir), _volumeTotalBytes(_segDir));

    /// <summary>The size of the volume that holds <paramref name="directory"/>, or 0; asked as <see cref="VolumeAvailableBytes"/> asks.</summary>
    internal static long VolumeTotalBytes(string directory)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return new DriveInfo(Path.GetFullPath(directory)).TotalSize;

            string path = DurableFile.ExtendedPath(directory);
            if (!Path.EndsInDirectorySeparator(path)) path += '\\';
            return Native.GetDiskFreeSpaceEx(path, out _, out ulong total, out _)
                ? (long)Math.Min(total, (ulong)long.MaxValue)
                : 0;
        }
        catch (Exception) { return 0; }
    }

    /// <summary>
    /// Whether a pass has anything to do or to say, from what costs nothing to ask: the catalog's
    /// sizes, the last measure of the rest, and the disk's free space as the disk gives it. The
    /// look a minute takes; a pass measures for itself, and counts what the disk has not given back.
    /// </summary>
    public bool StorageLimitIsPassed(StorageLimitSettings limit)
    {
        if (!limit.Enabled) return false;
        if (CatalogBytes() + Volatile.Read(ref _logBytesOutsideCatalog) > limit.MaxLogBytes) return true;
        if (limit.MinFreeBytes <= 0) return false;
        long free = FreeBytesCountingParkedDeletes();
        return free >= 0 && free < limit.MinFreeBytes;
    }

    /// <summary>
    /// Removes the oldest log files while the limit is passed; see the section's note. <c>null</c>
    /// when the pass was put off — a merge held the files for longer than a pass waits — and so
    /// found out nothing: the next one tries again.
    /// </summary>
    public Task<StorageLimitRun?> EnforceStorageLimitAsync(StorageLimitSettings limit, CancellationToken ct = default) =>
        EnforceStorageLimitAsync(() => limit, DateTimeOffset.UtcNow, ct);

    /// <param name="current">
    /// The limit in force, asked again once the pass holds the files: a pass may wait minutes for a
    /// merge, and what an administrator saved in them — a larger limit, the limit off — is what it
    /// removes by.
    /// </param>
    public Task<StorageLimitRun?> EnforceStorageLimitAsync(Func<StorageLimitSettings> current, CancellationToken ct = default) =>
        EnforceStorageLimitAsync(current, DateTimeOffset.UtcNow, ct);

    /// <param name="now">The moment a day is counted back from: the clock's, but for a test.</param>
    internal Task<StorageLimitRun?> EnforceStorageLimitAsync(StorageLimitSettings limit, DateTimeOffset now, CancellationToken ct) =>
        EnforceStorageLimitAsync(() => limit, now, ct);

    internal async Task<StorageLimitRun?> EnforceStorageLimitAsync(Func<StorageLimitSettings> current, DateTimeOffset now, CancellationToken ct)
    {
        var limit = current();
        if (!limit.Enabled) return StorageLimitRun.Off(now);

        await _storageLimitGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Files an earlier pass could not unlink because a query held them open: gone now,
            // they are free space this pass need not make again.
            RetryPendingSegmentDeletes();

            var  usage = MeasureLogDisk(out _);
            long free  = FreeForLimit(out long disk, out long unfreed);
            if (Over(limit, usage.Total, free, out _, out _) <= 0)
                return WithUnfreed(new StorageLimitRun(
                    now, true, usage.Total, disk, 0, 0, new long[StorageLimitState.Levels], OwedBy(limit, now, usage.Total, disk, unfreed)));

            // What has passed its own term goes first.
            await EnforceRetentionAsync(now, ct).ConfigureAwait(false);

            if (!await EnterMergeGateAsync(StorageLimitMergeWait, ct).ConfigureAwait(false))
            {
                _logger.LogDebug("Storage limit: a merge held the log files for {Wait}; the pass is left to the next look", StorageLimitMergeWait);
                return null;
            }
            try
            {
                limit = current();
                if (!limit.Enabled) return StorageLimitRun.Off(now);
                _afterStorageLimitGate?.Invoke();
                return RemoveOldestForLimit(limit, now) is { } run ? WithUnfreed(run) : null;
            }
            finally { Volatile.Write(ref _mergeGate, 0); }
        }
        finally { _storageLimitGate.Release(); }
    }

    /// <summary>
    /// What the disk has not given back of the bytes removed for its free space, to be kept across
    /// a restart with what else the limit has done: a server that forgot it would remove as much again.
    /// </summary>
    public void RestoreStorageLimitUnfreed(long bytes, long freeBase)
    {
        lock (_unfreedLock)
        {
            _unfreedBytes = Math.Clamp(bytes, 0, StorageLimitSettings.MaxBytes);
            _unfreedBase  = _unfreedBytes == 0 ? 0 : Math.Max(0, freeBase);
        }
    }

    /// <summary>A limit that is off keeps nothing, and is owed nothing when it is switched on again.</summary>
    public void ForgetStorageLimitUnfreed() => RestoreStorageLimitUnfreed(0, 0);

    /// <summary>What the disk is counted as owing now (tests).</summary>
    internal long StorageLimitUnfreedBytes { get { lock (_unfreedLock) return _unfreedBytes; } }

    private StorageLimitRun WithUnfreed(StorageLimitRun run)
    {
        lock (_unfreedLock) return run with { UnfreedBytes = _unfreedBytes, UnfreedBase = _unfreedBase };
    }

    /// <summary>
    /// The free space as the limit counts it — the disk's (<paramref name="disk"/>) and what it has
    /// not given back (<paramref name="unfreed"/>) — or -1 when the disk cannot say.
    ///
    /// <para>What the disk owes is written off here as it is seen to rise. Half of it back is the
    /// disk giving back, and clears the rest: on a disk that frees what is removed, the rest is
    /// what was written to it in the minute between.</para>
    /// </summary>
    private long FreeForLimit(out long disk, out long unfreed)
    {
        unfreed = 0;
        disk    = FreeBytesCountingParkedDeletes();
        if (disk < 0) return -1;
        lock (_unfreedLock)
        {
            (_unfreedBytes, _unfreedBase) = WrittenOff(_unfreedBytes, _unfreedBase, disk);
            unfreed = _unfreedBytes;
        }
        return Counted(disk, unfreed);
    }

    /// <summary>
    /// What the disk owes, and the free space that is counted over, once the disk is seen to have
    /// <paramref name="disk"/> bytes free: the rule of <see cref="FreeForLimit"/>, which keeps the answer.
    /// </summary>
    private static (long Bytes, long Base) WrittenOff(long bytes, long @base, long disk)
    {
        long rise = disk - @base;
        if (bytes <= 0 || rise <= 0) return (bytes, @base);
        bytes = rise >= bytes - rise ? 0 : bytes - rise;
        return (bytes, bytes == 0 ? 0 : disk);
    }

    /// <summary>The free space as the limit counts it: the disk's and what it has not given back.</summary>
    private static long Counted(long disk, long unfreed) => disk > long.MaxValue - unfreed ? long.MaxValue : disk + unfreed;

    /// <summary>
    /// What a pass would remove for <paramref name="limit"/> were it the limit in force, and what
    /// it would still not keep: the files are measured and put in order as a pass does it, and
    /// nothing is removed or written down — not a file, not what the disk owes.
    ///
    /// <para>For the question an administrator is asked before a limit is saved. The count is of
    /// this moment: by the time the pass runs, within a minute, a flush or a merge may have made
    /// it a file more or less. What has passed its own term is not in the count. A pass removes
    /// that first, as retention would within the hour, and it is space the limit need not make —
    /// on a disk that gives back what is removed, which is what the count takes the disk for.</para>
    /// </summary>
    public StorageLimitPlan PlanStorageLimit(StorageLimitSettings limit) => PlanStorageLimit(limit, DateTimeOffset.UtcNow);

    /// <param name="now">The moment a day and the terms are counted back from: the clock's, but for a test.</param>
    internal StorageLimitPlan PlanStorageLimit(StorageLimitSettings limit, DateTimeOffset now)
    {
        if (!limit.Enabled) return StorageLimitPlan.Nothing;

        var  usage = MeasureLogDisk(out var oldFormat, out var copies);
        long disk  = FreeBytesCountingParkedDeletes();
        long owed  = 0, owedOver = 0;
        if (disk >= 0)
            lock (_unfreedLock) (owed, owedOver) = WrittenOff(_unfreedBytes, _unfreedBase, disk);

        // A limit that holds does not run the terms, and removes nothing — also where it holds by
        // what the disk owes, which the space a term frees would write off.
        if (Over(limit, usage.Total, disk < 0 ? -1 : Counted(disk, owed), out _, out _) <= 0) return StorageLimitPlan.Nothing;

        // What has passed its own term goes first: off the size, and into the free space of a
        // disk that is then seen to have risen by it.
        var  segments = _segments.Values;
        var  expired  = new HashSet<string>(StringComparer.Ordinal);
        long freed    = PastTheirTerm(segments, oldFormat, now, expired);
        long total    = usage.Total - freed;
        if (disk >= 0)
        {
            disk = Counted(disk, freed);
            (owed, owedOver) = WrittenOff(owed, owedOver, disk);
        }

        // Not positive when the terms freed enough: then no file is taken below, and nothing is left over.
        long need = Over(limit, total, disk < 0 ? -1 : Counted(disk, owed), out long overSize, out long overFree);

        // The copies kept of older-format files go next, as a pass removes them, and are not in the
        // count either: no event goes with them.
        long fromCopies = 0;
        copies?.Sort(OldestCopyFirst);
        for (int i = 0; copies is not null && i < copies.Count && fromCopies < need; i++) fromCopies += copies[i].Bytes;

        bool onlyLastDay = usage.QuarantinedBytes == 0;
        var  candidates  = OldestFirst(segments, oldFormat, now.UtcTicks - StorageLimitYoungest.Ticks, expired, ref onlyLastDay);

        int  files   = 0;
        long removed = 0, newest = 0;
        foreach (var c in candidates)
        {
            if (fromCopies + removed >= need) break;
            files++;
            removed += c.Bytes;
            newest   = c.MaxTicks;   // oldest first: the last one taken holds the newest event
        }
        return new StorageLimitPlan(
            files, removed, newest,
            fromCopies + removed < need ? LeftUnkept(now, overSize, overFree, total, fromCopies + removed, disk, onlyLastDay, owed) : null);
    }

    /// <summary>
    /// The files a retention pass at <paramref name="now"/> would remove, by retention's own two
    /// rules: their paths into <paramref name="paths"/>, and the bytes they take.
    /// </summary>
    private long PastTheirTerm(ICollection<SegmentInfo> segments, List<OldFormatFile> oldFormat, DateTimeOffset now, HashSet<string> paths)
    {
        var policy = _retentionStore.GetPolicy();
        var ruling = ServiceTermRulingAt(now, out bool termsUnreadable);
        if (termsUnreadable) return 0;   // nothing goes for a term then

        long bytes = 0;
        foreach (var seg in segments)
            if (PastItsTerm(seg, policy, ruling, now) && paths.Add(seg.FilePath))
                bytes += seg.CompressedBytes;
        foreach (var old in oldFormat)
            if (now.UtcTicks - old.MaxTicks > OldFormatTerm(old.Level, policy, ruling).Ticks && paths.Add(old.Path))
                bytes += old.Bytes;
        return bytes;
    }

    /// <summary>
    /// The files the limit may take, oldest first by the newest event each holds: that is the event
    /// a file is kept for. <paramref name="gone"/> names the files counted as removed already.
    /// <paramref name="onlyLastDay"/> is cleared by a file that stays and holds more than the last day.
    /// </summary>
    private static List<LimitCandidate> OldestFirst(
        ICollection<SegmentInfo> segments, List<OldFormatFile> oldFormat, long horizon, HashSet<string>? gone, ref bool onlyLastDay)
    {
        var candidates = new List<LimitCandidate>();
        foreach (var seg in segments)
        {
            if (gone is not null && gone.Contains(seg.FilePath)) continue;
            if (seg.MaxTimestampTicks <= horizon)
                candidates.Add(new LimitCandidate(seg.MaxTimestampTicks, seg.CompressedBytes, (int)seg.MinLevel, seg, null));
            else if (seg.MinTimestampTicks <= horizon)
                onlyLastDay = false;   // kept for its newest events, with older ones in it
        }
        foreach (var old in oldFormat)
        {
            if (gone is not null && gone.Contains(old.Path)) continue;
            if (old.MaxTicks <= horizon) candidates.Add(new LimitCandidate(old.MaxTicks, old.Bytes, old.Level, null, old.Path));
            else onlyLastDay = false;   // its header names no oldest event
        }
        candidates.Sort(static (a, b) =>
        {
            int byNewest = a.MaxTicks.CompareTo(b.MaxTicks);
            // Equal ends: the same order at every pass, so two passes agree on which is oldest.
            return byNewest != 0 ? byNewest : string.CompareOrdinal(a.Path, b.Path);
        });
        return candidates;
    }

    /// <summary>What is said of a limit that is still passed when every file that may go has gone.</summary>
    private static StorageLimitUnkept LeftUnkept(
        DateTimeOffset now, long overSize, long overFree, long logBytes, long removed, long disk, bool onlyLastDay, long unfreed) =>
        new(now, Size: overSize >= overFree, logBytes - removed, disk < 0 ? -1 : disk + removed, onlyLastDay, unfreed);

    /// <summary>
    /// What a pass that removes nothing has to say all the same: the free space holds only by what
    /// the disk has not given back. Null when the disk has the space, or owes none — as one that
    /// cannot say what it has free never does.
    /// </summary>
    private static StorageLimitUnkept? OwedBy(StorageLimitSettings limit, DateTimeOffset now, long logBytes, long disk, long unfreed) =>
        unfreed > 0 && disk < limit.MinFreeBytes
            ? new StorageLimitUnkept(now, Size: false, logBytes, disk, OnlyLastDay: false, unfreed)
            : null;

    /// <summary>
    /// How many bytes have to go for the limit to hold: the larger of what the size is passed by
    /// and what the free space is short of. Not positive when it holds.
    /// </summary>
    private static long Over(StorageLimitSettings limit, long logBytes, long free, out long overSize, out long overFree)
    {
        overSize = logBytes - limit.MaxLogBytes;
        // A disk that cannot say what it has free keeps the size only.
        overFree = free < 0 ? long.MinValue : limit.MinFreeBytes - free;
        return Math.Max(overSize, overFree);
    }

    /// <summary>Under the merge gate: measures, and removes the oldest files until the limit holds or none is old enough.</summary>
    /// <returns>Null when the files could not be listed: the pass is left to the next look.</returns>
    private StorageLimitRun? RemoveOldestForLimit(StorageLimitSettings limit, DateTimeOffset now)
    {
        var  usage = MeasureLogDisk(out var oldFormat, out var copies);
        long free  = FreeForLimit(out long disk, out long unfreed);
        long need  = Over(limit, usage.Total, free, out long overSize, out long overFree);
        var  cut   = new long[StorageLimitState.Levels];
        if (need <= 0)
            return new StorageLimitRun(now, true, usage.Total, disk, 0, 0, cut, OwedBy(limit, now, usage.Total, disk, unfreed));

        // Which copies are kept is not known then, and a log file is not to go before one.
        if (copies is null)
        {
            if (DueOnceAnHour(ref _storageLimitUnlistedSaidAt))
                _logger.LogWarning("Storage limit: the log files in {Dir} could not be listed, so nothing is removed for the limit until they can be", _segDir);
            return null;
        }
        Volatile.Write(ref _storageLimitUnlistedSaidAt, 0);

        // The copies kept of older-format files whose events are served again go before any log file:
        // no event goes with them. They count towards the same need, by the figures measured once
        // above: a disk asked again a moment after a file has gone may have given back a part of it
        // only, and the rest would be asked of the log files.
        long fromCopies = 0, removed = 0, forFree = 0;
        int  files      = 0;
        bool onlyLastDay = usage.QuarantinedBytes == 0;
        try
        {
            fromCopies = FreeKeptCopies(copies, need, overFree, out forFree);

            var candidates = OldestFirst(_segments.Values, oldFormat, now.UtcTicks - StorageLimitYoungest.Ticks, null, ref onlyLastDay);
            foreach (var c in candidates)
            {
                if (fromCopies + removed >= need) break;
                if (c.Segment is { } seg)
                {
                    // Gone since the listing — retention's, from the endpoint — frees nothing here.
                    if (!_segments.TryGetValue(SegmentKey.Of(seg), out var current) || !ReferenceEquals(current, seg)) continue;
                    DeleteSegmentAsync(SegmentKey.Of(seg)).GetAwaiter().GetResult();   // completes where it is called
                }
                else
                {
                    try { _deleteOldFormatFile(c.OldFormatPath!); }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Held, or not ours to delete: retention says so of these files. The limit goes on to the next.
                        _logger.LogDebug(ex, "Storage limit: {File} could not be removed", c.OldFormatPath);
                        onlyLastDay = false;
                        continue;
                    }
                }
                files++;
                if (fromCopies + removed < overFree) forFree += c.Bytes;   // gone while the free space was still short
                removed += c.Bytes;
                if ((uint)c.Level < (uint)cut.Length && c.MaxTicks > cut[c.Level]) cut[c.Level] = c.MaxTicks;
            }
        }
        finally
        {
            // Removed here, a file is gone from the size at once; from the free space when the disk
            // gives it back. Counted as freed from now, and owed by the disk until it is seen to rise —
            // also of a pass that did not come to its end: the next would ask for the same space again.
            if (forFree > 0)
                lock (_unfreedLock)
                {
                    _unfreedBytes = Math.Min(StorageLimitSettings.MaxBytes, _unfreedBytes + forFree);
                    _unfreedBase  = disk;
                }
        }

        // What the disk owed before this pass it owes still, whatever went now.
        long gone   = fromCopies + removed;
        var  unkept = gone < need
            ? LeftUnkept(now, overSize, overFree, usage.Total, gone, disk, onlyLastDay, unfreed)
            : OwedBy(limit, now, usage.Total - gone, disk, unfreed);

        if (files > 0)
            _logger.LogInformation(
                "Storage limit: removed the {Files} oldest log file(s), {Bytes:N0} bytes. The logs took {LogBytes:N0} bytes of the {MaxBytes:N0} " +
                "allowed and the disk had {Free:N0} bytes free of the {MinFree:N0} to keep",
                files, removed, usage.Total, limit.MaxLogBytes, disk, limit.MinFreeBytes);
        if (unkept is not null) SayStorageLimitUnkept(limit, unkept);
        else Volatile.Write(ref _storageLimitUnkeptSaidAt, 0);

        return new StorageLimitRun(now, true, usage.Total - fromCopies, disk, files, removed, cut, unkept);
    }

    private static bool DueOnceAnHour(ref long saidAt)
    {
        long nowMs = Environment.TickCount64;
        long said  = Volatile.Read(ref saidAt);
        if (said != 0 && nowMs - said < 3_600_000) return false;
        Volatile.Write(ref saidAt, nowMs == 0 ? 1 : nowMs);
        return true;
    }

    /// <summary>Once an hour while it lasts: a pass runs every minute then, and the log is not where to count them.</summary>
    private void SayStorageLimitUnkept(StorageLimitSettings limit, StorageLimitUnkept unkept)
    {
        if (!DueOnceAnHour(ref _storageLimitUnkeptSaidAt)) return;

        if (unkept is { Size: false, UnfreedBytes: > 0 })
            _logger.LogWarning(
                "Storage limit: the free space cannot be kept. {Unfreed:N0} bytes of log files were removed for it and the disk has not " +
                "given the space back: it has {Free:N0} bytes free, less than the {MinFree:N0} to keep. A program may hold the removed " +
                "files open, or the volume keeps snapshots. Nothing more is removed for the same shortfall",
                unkept.UnfreedBytes, unkept.FreeBytes, limit.MinFreeBytes);
        else if (unkept.Size)
            _logger.LogWarning(
                "Storage limit: cannot be kept. The log files that may not be removed for it take {Left:N0} bytes, more than the limit of " +
                "{MaxBytes:N0}: no file with an event newer than a day is removed for the limit. Raise the limit or send fewer events",
                unkept.LeftLogBytes, limit.MaxLogBytes);
        else
            _logger.LogWarning(
                "Storage limit: the free space cannot be kept. With every log file older than a day removed the disk has {Free:N0} bytes " +
                "free, less than the {MinFree:N0} to keep: no file with an event newer than a day is removed for the limit",
                unkept.FreeBytes, limit.MinFreeBytes);
    }

    /// <summary>The kept copies in the order they go: the one whose events were served again first, first.</summary>
    private static readonly Comparison<OldFormatFile> OldestCopyFirst = static (a, b) =>
    {
        int byAge = a.MaxTicks.CompareTo(b.MaxTicks);
        return byAge != 0 ? byAge : string.CompareOrdinal(a.Path, b.Path);
    };

    /// <summary>
    /// Removes kept copies of older-format files (<c>*.seg.migrated</c>), the oldest first, until
    /// <paramref name="need"/> bytes have gone or none is left, and returns the bytes removed;
    /// <paramref name="forFree"/> is what of them went while the free space was still short, owed by
    /// the disk as with a log file removed for the limit.
    /// </summary>
    private long FreeKeptCopies(List<OldFormatFile> copies, long need, long overFree, out long forFree)
    {
        forFree = 0;
        if (copies.Count == 0) return 0;
        copies.Sort(OldestCopyFirst);

        int  files   = 0;
        long removed = 0;
        foreach (var copy in copies)
        {
            if (removed >= need) break;
            try { _deleteOldFormatFile(copy.Path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Storage limit: the kept copy {File} could not be removed", copy.Path);
                continue;
            }
            files++;
            if (removed < overFree) forFree += copy.Bytes;
            removed += copy.Bytes;
        }
        if (files > 0)
            _logger.LogInformation(
                "Storage limit: removed {Files} kept copy(ies) of older-format log files, {Bytes:N0} bytes, before any log file: " +
                "their events are served from the files written again",
                files, removed);
        return removed;
    }

    /// <summary>
    /// Takes the merge gate, waiting for a merge that holds it: between two batches the gate is
    /// free for the maintenance loop's pause, so a wait of a few minutes meets it. False when the
    /// wait ran out, or the gate is shut for good (see <see cref="TryEnterMergeGate"/>).
    /// </summary>
    private async Task<bool> EnterMergeGateAsync(TimeSpan wait, CancellationToken ct)
    {
        long until = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        while (!TryEnterMergeGate())
        {
            if (Environment.TickCount64 >= until) return false;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        return true;
    }

    private readonly record struct LimitCandidate(long MaxTicks, long Bytes, int Level, SegmentInfo? Segment, string? OldFormatPath)
    {
        public string Path => Segment?.FilePath ?? OldFormatPath ?? "";
    }

    private readonly record struct OldFormatFile(string Path, long Bytes, long MaxTicks, int Level);

    private long CatalogBytes()
    {
        long bytes = 0;
        foreach (var seg in _segments.Values) bytes += seg.CompressedBytes;
        return bytes;
    }

    /// <summary>
    /// The disk's free space with the files whose catalog entry is gone and whose unlink waits for
    /// a reader to let go: neither in the size nor yet in the free space, they are counted as
    /// freed, or every pass until the reader lets go would remove as much again. -1 when the disk
    /// cannot say.
    /// </summary>
    private long FreeBytesCountingParkedDeletes()
    {
        long free = _volumeAvailableBytes(_segDir);
        if (free < 0) return -1;
        // A volume that names no size answers 0 for what it has free as well (some network and
        // overlay mounts do): that is a disk that cannot say, not a full one.
        if (free == 0 && _volumeTotalBytes(_segDir) <= 0) return -1;
        if (_pendingSegmentDeletes.IsEmpty) return free;
        foreach (var (path, _) in _pendingSegmentDeletes)
        {
            try
            {
                var file = new FileInfo(path);
                if (file.Exists) free += file.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return free;
    }

    /// <summary>
    /// Measures the log files and lists those of an older format, each with the newest event its
    /// header names — its last write when the header cannot be read, late rather than early — for
    /// the limit to take the oldest of.
    /// </summary>
    private LogDiskUsage MeasureLogDisk(out List<OldFormatFile> oldFormat) => MeasureLogDisk(out oldFormat, out _);

    /// <param name="copies">
    /// The copies kept of older-format files whose events are served again (<c>*.seg.migrated</c>),
    /// each with the moment that was — its last write. Counted with the files of an older format.
    /// Null when the directory could not be listed to its end, or one of them does not answer for its
    /// length: which there are is then not known.
    /// </param>
    private LogDiskUsage MeasureLogDisk(out List<OldFormatFile> oldFormat, out List<OldFormatFile>? copies)
    {
        oldFormat = new List<OldFormatFile>();
        copies    = new List<OldFormatFile>();
        long wal = 0, quarantined = 0, old = 0;
        try
        {
            var segments = new DirectoryInfo(_segDir);
            foreach (var file in segments.EnumerateFiles("*.seg.corrupt"))
                quarantined += Math.Max(0, LengthOf(file));
            foreach (var file in segments.EnumerateFiles("*.seg" + OldFormatMark))
            {
                long length = LengthOf(file);
                if (length < 0) continue;
                old += length;
                if (SegmentReader.TryReadExpiryOfHeader(file.FullName, out long maxTicks, out var level))
                    oldFormat.Add(new OldFormatFile(file.FullName, length, maxTicks, (int)level));
                else
                    oldFormat.Add(new OldFormatFile(file.FullName, length, file.LastWriteTimeUtc.Ticks, -1));
            }
            ThrowIfListFailsForTest(_segDir);
            foreach (var file in segments.EnumerateFiles("*.seg" + MigratedMark))
            {
                long length = LengthOf(file, orGone: true);
                if (length < 0) continue;
                old += length;
                copies.Add(new OldFormatFile(file.FullName, length, file.LastWriteTimeUtc.Ticks, -1));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            copies = null;
            _logger.LogDebug(ex, "Storage limit: {Dir} could not be listed", _segDir);
        }
        try
        {
            foreach (var file in new DirectoryInfo(_walDir).EnumerateFiles("*", SearchOption.AllDirectories))
                wal += Math.Max(0, LengthOf(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Storage limit: {Dir} could not be listed", _walDir);
        }

        var usage = new LogDiskUsage(CatalogBytes(), wal, quarantined, old);
        Volatile.Write(ref _logBytesOutsideCatalog, usage.OutsideCatalog);
        return usage;

        // A file gone since the listing has no length to add, nor has one that does not answer —
        // unless only the first is asked for: the other is there still, and throws.
        static long LengthOf(FileInfo file, bool orGone = false)
        {
            try
            {
                ThrowIfListFailsForTest(file.FullName);
                return file.Length;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return -1; }
            catch (Exception ex) when (!orGone && (ex is IOException or UnauthorizedAccessException)) { return -1; }
        }
    }
}
