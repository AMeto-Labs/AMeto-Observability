using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Storage;

public sealed partial class StorageEngine
{
    // ── Startup recovery ──────────────────────────────────────────────────────

    /// <summary>
    /// Seeds <see cref="_nextSegmentId"/> from segment file NAMES only — must run
    /// synchronously before the first flush so new segments never reuse an id,
    /// while the expensive per-file catalog load happens in the background.
    ///
    /// <para>Counts EVERY node's files, replicas included, which is deliberate rather than
    /// left over. Since the catalog is keyed by <see cref="SegmentKey"/> a peer's id is no
    /// longer something the local counter has to avoid, but <see cref="ImportSegment"/> raises
    /// the floor past an imported id at run time, and a restart that did not would let the
    /// allocator fall back behind ids it had already skipped.</para>
    /// </summary>
    private void InitNextSegmentIdFromFileNames()
    {
        // And the files of an older format a start set aside (*.seg.old): their ids stay taken. A
        // return to the build that wrote them renames them back, beside whatever this build wrote
        // meanwhile, and the catalog knows a segment by its node and id: two files of one id are
        // one entry there, and the other's events are served by nobody. Left out, their ids were
        // held only by the write-ahead log's name, and a start with no log left to name them
        // handed them out again. The same for the copies kept of the files that were written again
        // (*.seg.migrated): renamed back, each stands under the name of the segment that serves its
        // events now, or of one a merge has taken since.
        foreach (var file in Directory.EnumerateFiles(_segDir, "*.seg")
                                      .Concat(Directory.EnumerateFiles(_segDir, "*.seg" + OldFormatMark))
                                      .Concat(Directory.EnumerateFiles(_segDir, "*.seg" + MigratedMark)))
        {
            // {nodeId}-{segId}-{minTs}-{maxTs}.seg, or {nodeId}-{segId}.seg for a replica
            string name = Path.GetFileName(file);
            if (name.EndsWith(OldFormatMark, StringComparison.Ordinal)) name = name[..^OldFormatMark.Length];
            else if (name.EndsWith(MigratedMark, StringComparison.Ordinal)) name = name[..^MigratedMark.Length];
            var parts = Path.GetFileNameWithoutExtension(name).Split('-');
            // An id near the end of the id space is no file this store wrote, and would wrap the floor
            // (see ReserveWalBlock): the catalog scan decides what the file is; the allocator ignores it.
            if (parts.Length >= 2 && ulong.TryParse(parts[1], out var segId) && IsUsableBlockId(segId))
                AdvanceSegmentIdFloor(segId + 1);
        }
    }

    /// <summary>
    /// Deletes temp files left behind by an interrupted flush, merge or re-compression.
    /// Called ONCE, from the constructor, before the background catalog scan is started and
    /// before any endpoint can stage a body -- see the constructor comment for why running
    /// this any later races the two live writers whose files match these masks.
    /// </summary>
    private void SweepLeftoverTempFiles()
    {
        foreach (var pattern in new[] { "*.seg.tmp", "*.hctmp" })
            foreach (var tmp in Directory.EnumerateFiles(_segDir, pattern))
            {
                try { File.Delete(tmp); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete leftover temp segment {File}", tmp); }
            }
    }

    /// <summary>
    /// The boot scan of a test engine built to hold it (see the constructor's <c>bootScanHeldUntil</c>).
    /// The hold ends with the engine: shutdown cancels the wait, the scan never starts, and this task
    /// ends Canceled like a scan stopped on its way (see <see cref="_catalogLoad"/>).
    ///
    /// <para>Canceled for SHUTDOWN alone, as <c>Task.Run</c> keeps it for the constructor's own
    /// scan. An async method ends Canceled for any cancellation that leaves it — a hold that was
    /// itself cancelled, one a seam threw out of the scan — and a store whose scan never ran
    /// would then read Loading for good, a merge Busy for good. Such a scan failed: it faults.</para>
    /// </summary>
    private async Task LoadSegmentCatalogOnceReleasedAsync(Task release)
    {
        try
        {
            await release.WaitAsync(_shutdown).ConfigureAwait(false);
            LoadSegmentCatalog();
        }
        catch (OperationCanceledException ex) when (!_shutdown.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                "The boot catalog scan was cancelled, and not by the engine's shutdown: it did not run to its end", ex);
        }
    }

    /// <summary>
    /// Rebuilds the catalog from the segments directory. Started by the constructor as a
    /// BACKGROUND task, so it runs with ingest and the HTTP endpoints already up.
    ///
    /// <para>internal, not private, so a test can put it under contention with an import
    /// directly — the same reason the segment-id allocator's three entry points are internal.
    /// Through the constructor there is nothing to time against: the scan is a task nobody can
    /// step, and by the time a test holds the engine it has usually finished.</para>
    ///
    /// <para><b>Shutdown stops it</b>, between two files (see <see cref="LoadSegmentCatalogCore"/>):
    /// it then throws <see cref="OperationCanceledException"/> for the engine's shutdown token —
    /// which is what ends the constructor's task Canceled — having said so once, at Information.
    /// Not the Error of a scan that failed: nothing is wrong with the directory, and the next start
    /// reads it whole.</para>
    /// </summary>
    internal void LoadSegmentCatalog()
    {
        // From before the directory is listed until the scan ends, every delete records its path
        // for it (see _deletedDuringCatalogScan). A delete before this line either unlinked its
        // file before the listing or parked it, and the scan sees both.
        lock (_scanDeleteGate)
        {
            _catalogScansRunning++;
            _deletedDuringCatalogScan ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        // The files of an older format this scan meets (see its catch): said once, when it ends.
        var oldFormat = new OldFormatTally();
        try
        {
            _beforeCatalogScanForTest?.Invoke();
            LoadSegmentCatalogCore(_shutdown, ref oldFormat);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Stopped, not failed. Guarded: a line that throws from here would replace the
            // cancellation, the task would end Faulted, and a store on its way down read Degraded.
            try { StorageEngineLog.CatalogScanStopped(_logger, _segDir, _segments.Count); }
            catch (Exception) { /* the line is lost; the stop is not */ }
            throw;
        }
        catch (Exception ex)
        {
            // Rethrown: CatalogLoaded faults as it always has. Logged here, where the failure is, and
            // not by whoever awaits the task — the maintenance loop's warning says only that it goes
            // on, and a test's await says nothing to an operator.
            StorageEngineLog.CatalogScanFailed(_logger, ex, _segDir);
            throw;
        }
        finally
        {
            // Whatever ended the scan — its end, a stop, a failure: what it renamed is renamed, and is
            // said. Guarded like the line above: a throw from here would replace what ended the scan.
            try { SayOldFormatSetAside(in oldFormat); }
            catch (Exception) { /* the line is lost; what ended the scan is not */ }

            // And which keys have a file of an older format on disk — before this task completes, and so
            // before a merge may plan: a segment served under such a key is that file's twin
            // (HasOldFormatTwin). A listing that fails is asked again by whoever needs the answer.
            try
            {
                if (TryNoteOldFormatKeys()) NoteOldFormatWaitingAtStart();
            }
            catch (Exception) { /* asked again */ }

            // Recording stops with the last scan, and what it recorded goes with it.
            lock (_scanDeleteGate)
            {
                if (--_catalogScansRunning == 0) _deletedDuringCatalogScan = null;
            }
        }
    }

    /// <summary>
    /// The scan itself. <paramref name="stop"/> is the engine's shutdown token, and the scan asks it
    /// BETWEEN FILES: before the sweep's first manifest and between two of them, between the sweep
    /// and the listing of the directory, before each listed segment, and before another attempt at
    /// one that would not open. A segment read whole is registered as on any other day, and a
    /// manifest begun is recovered to its end. It asks once more before it acts on a read that
    /// FAILED: a failure met once shutdown has begun is left for the next start to judge — nothing
    /// is set aside for it and nothing counted against the store (a file the scan had begun to set
    /// aside before the stop, it finishes). So a shutdown waits for one unit of the scan at most —
    /// one segment's read, the listing, or one manifest's recovery, which can be the read of a whole
    /// merge output — not for the thousands of files a large store lists (tens of seconds of scan),
    /// and what the scan leaves behind is what a crash at the same point would: files the next
    /// start reads.
    ///
    /// <para>It used to run on after <see cref="DisposeAsync"/> had returned — opening segments
    /// (a handle and a mapping each, which on Windows keep a file from being deleted), registering
    /// them, finishing interrupted merges, renaming torn files aside, and logging — in an engine
    /// whose host believed storage was down, and beside the scan of a new engine opened on the same
    /// directory.</para>
    /// </summary>
    private void LoadSegmentCatalogCore(CancellationToken stop, ref OldFormatTally oldFormat)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // A scan released, or run by hand, once shutdown has begun does nothing at all.
        stop.ThrowIfCancellationRequested();

        // Finish merges interrupted between publishing the merged segment and
        // deleting its sources — otherwise those events would be served twice. Before the
        // listing and inside this scan's recording window: a source it cannot unlink is parked
        // and one it unlinks is recorded, so the enumeration below skips it either way (#98).
        RecoverInterruptedMerges(stop);

        // And between the sweep and the listing: a stop that came while the sweep was in its last
        // manifest. Without this the directory was still listed and sorted — a store with no segment
        // in it then read as scanned to its end — and a listing is not always harmless once the
        // engine is gone: of a directory its host has removed by then, it is a scan that FAILED.
        stop.ThrowIfCancellationRequested();

        // Sorted, and a key is claimed once. The assignment this replaces was unconditional and
        // ran in Directory.EnumerateFiles order, so a directory already holding two files under
        // one key dropped one of them from the catalog at every start — silently, and not
        // necessarily the same one twice. Leaving the catalog is leaving queries, retention and
        // the merge planner at once, since all three read it rather than the directory, so the
        // dropped file was served by nobody, expired by nothing and compacted by no merge while
        // holding its bytes for the life of the install. That is bug #43 in full, reached without
        // any import running: an install upgraded from a build that registered the intruder, an
        // endpoint whose unlink of a refused body failed, a restore from backup, an operator copy.
        //
        // One arrangement can produce it — a locally written {node}-{id}-{min}-{max}.seg and a
        // replica {node}-{id}.seg — because two files can share the replica name only by being
        // the same file. Ordinal order puts the local one first ('-' sorts below '.'), and that
        // is the file this node cannot get back: a replica's owner still holds it and can push it
        // again. It is also the same rule the import applies while running, which is what makes a
        // refusal survive the restart that follows it — the segment already held keeps the key.
        //
        // The loser is not deleted. Which of two files is the wrong one is not this node's to
        // decide, and the cost of being wrong is unrecoverable; the cost of keeping it is disk
        // and an error at every start, which is how an operator finds out at all.
        var files = Directory.GetFiles(_segDir, "*.seg");
        Array.Sort(files, StringComparer.Ordinal);
        long retryTicksLeft = CatalogReadRetryBudget.Ticks;
        foreach (var file in files)
        {
            // Where shutdown stops the scan: no file is opened once it has begun.
            stop.ThrowIfCancellationRequested();
            try
            {
                // Closed before the gate: nothing below reads the file, and on Windows a mapping
                // held while waiting for the gate is what made a delete of this very file fail
                // its unlink and park. Retried there if the failure may clear by itself (#119).
                SegmentInfo info = ReadCatalogSegmentInfo(file, ref retryTicksLeft, stop);
                var key = SegmentKey.Of(info);

                _beforeScanRegistersSegment?.Invoke(file);

                // Retention runs while this scan is still walking the directory, so a segment the
                // catalog has already let go can reach this line in two states, and neither may
                // be registered again:
                // - PARKED: the delete removed the entry, but its unlink failed because a query,
                //   or this scan while reading the file, held it open. Registering it put the
                //   expired segment back in service, and the parked retry then found the catalog
                //   naming its path, took that for a re-import and dropped the delete, until the
                //   next retention pass.
                // - DELETED: the delete ran while this scan was running, and recorded the path
                //   in _deletedDuringCatalogScan whatever its unlink did. Typically the unlink
                //   succeeded after this scan opened the file (Linux unlinks a mapped file;
                //   everywhere, once the reader above is closed), so nothing was parked, and
                //   registering it added an entry for a file that no longer exists: every header
                //   count over its window was Partial and every merge that picked it failed,
                //   until the next retention pass removed the entry. The record, not File.Exists,
                //   is what tells: File.Exists also says false when NFS or SMB fails the probe,
                //   and a live segment skipped on that stayed unserved until the next restart.
                //
                // Under _scanDeleteGate, which DeleteSegmentAsync holds across removing the entry,
                // recording the path, unlinking the file and parking a failed unlink, and a merge's
                // commit across removing its sources' entries, recording their paths and parking
                // every one of them until its unlink (see CommitMerge). What that
                // gives is atomicity against a delete, not a fresh reading: the info above was
                // read before the gate and says nothing about a delete since. A delete of this key
                // is instead either wholly before these checks -- and left a park or a record,
                // both seen here -- or wholly after the add, and removes the entry the add made.
                // A delete from before the scan began recorded nothing: its unlink either
                // succeeded before the directory was listed, or was parked, and a retry that
                // settles the parked path during the scan records it before unparking it (see
                // TryCompletePendingSegmentDelete). What that does not
                // cover is such a delete whose unlink failed and was NOT parked (past
                // PendingSegmentDeleteCap, or an exception no retry fixes): the file is still on
                // disk, is registered again, and the next retention pass deletes it again. (The
                // same failure during the scan is recorded, so the file stays on disk unserved
                // until the next start, as it does when no scan runs.) Not under _importLock,
                // which an import holds across its publish while this scan must still be able to
                // land (see ImportSegment).
                ScanSkip skip;
                bool     added;
                lock (_scanDeleteGate)
                {
                    skip  = ScanSkipUnderGate(file);
                    added = skip == ScanSkip.None && _segments.TryAdd(key, info);
                }
                if (LogScanSkip(skip, file, error: null)) continue;
                if (added) continue;

                // A live flush or import may have registered this very file while the scan was
                // running — the scan is a background task, not a barrier — so only a genuinely
                // different segment under the key is the collision being reported.
                if (_segments.TryGetValue(key, out var kept))
                {
                    if (!IsTheSameSegment(kept, info))
                        _logger.LogError(
                            "Segment {File} carries {Key}, which is already held by {Existing}. Two nodes " +
                            "are configured as NodeId {Node}, or a file was copied in from another node. " +
                            "The first is served, retained and merged; this one is NOT, and holds its disk " +
                            "until one of the two is removed or the nodes are renumbered.",
                            file, key, kept.FilePath, info.NodeId);
                    else
                        // The same FILE: an import or a flush publication beat the scan to the
                        // key, and the five-field comparison includes the path, so two DISTINCT
                        // files can never land here -- they differ in path and take the error
                        // branch above. Debug, because this is the expected overlap of a
                        // background scan with a live writer, and nothing is lost or unserved.
                        _logger.LogDebug(
                            "Segment {File} was already registered under {Key} before the scan reached it.",
                            file, key);
                }
            }
            catch (Exception ex)
            {
                // Shutdown first: the stop itself, thrown from between two attempts at this file —
                // and a failure met once shutdown has begun, which is nobody's verdict. Nothing is
                // set aside, called unreachable or counted against the store by a scan that is
                // ending anyway; the next start reads the file and decides.
                if (stop.IsCancellationRequested)
                {
                    // Not dropped without a word, though. Guarded: a throw from here would leave as
                    // the scan failing as a whole — its Error, and a store Degraded on its way down.
                    if (ex is not OperationCanceledException)
                    {
                        try
                        {
                            _logger.LogDebug(ex,
                                "Segment {File} could not be read while the engine was shutting down; the catalog scan " +
                                "stops here, and the next start reads the file and decides what it is", file);
                        }
                        catch (Exception) { /* the line is lost; the stop is not */ }
                    }
                    stop.ThrowIfCancellationRequested();
                }

                // Not unreadable: a delete got there first. Retention runs beside this scan, so a
                // delete can reach a file between the listing above and the open, unlink it
                // (always on Linux; on Windows whenever no query holds it) and record it, or park
                // it. The open then throws, FileNotFoundException for the unlinked file, and this
                // branch used to quarantine it: an Error calling a segment "served by nobody" that
                // the delete had just meant to serve nobody, then a Warning when the rename found no
                // file. One false pair per expired file on a big catalog whose retention starts
                // right after boot. The park and the record decide it, read under the same gate as
                // the registration above and by the same rule. Not FileNotFoundException, and not
                // File.Exists: a file that vanished with no delete of ours, or a probe a failing NFS
                // or SMB mount answers false for a live segment, would then be skipped at Debug and
                // nobody told. The record says what a delete did and nothing else.
                ScanSkip skip;
                lock (_scanDeleteGate) skip = ScanSkipUnderGate(file);
                if (LogScanSkip(skip, file, ex)) continue;

                // A NEWER FORMAT IS NEITHER (#119 review F2): not torn bytes to set aside — .seg.corrupt
                // is enumerated by nothing, so a build that reads the file would never see it again —
                // and not a load left unfinished, since no restart of THIS build reads it. Kept under
                // its name and out of the catalog, one Error naming its version, the store not
                // Degraded; its id stays reserved, the allocator counting file names.
                if (ex is NewerSegmentFormatException newer)
                {
                    StorageEngineLog.CatalogSegmentNewerFormat(_logger, ex, file, newer.Version);
                    continue;
                }

                // AN OLDER FORMAT IS NOT TORN BYTES EITHER. The file is whole, and the reader of
                // segments reads none of it. Set aside under a name of its own, .seg.old, and counted,
                // to be said ONCE when the scan ends: an upgraded store holds hundreds of them, and the
                // branch below gave each an Error calling it unreadable and a name, .seg.corrupt, that
                // nothing ever removes. A .seg.old is written again in this build's format in the
                // background (MigrateOldFormatOnceAsync); one that is not — the migration is off, or
                // the file cannot be written again — is removed by retention when the period of its
                // own events has passed (DeleteExpiredOldFormatFiles). Until either, the build that
                // wrote it reads it again once it is renamed back. The store is not Degraded: nothing that should be served
                // is missing. Recorded as REJECTED like a torn file, and before the rename, for the
                // reason given below: events of it that a spill file or a WAL still holds are written
                // again by the despill, in the format this build reads.
                if (SegmentReader.RefusedAsOlderFormat(ex, out ushort oldVersion))
                {
                    if (TryParseLocalSegmentId(file, out ulong old))
                        lock (_bootQuarantined) _bootQuarantined.Add(old);
                    SetAsideOldFormat(file, oldVersion, ref oldFormat);
                    continue;
                }

                // NOT ABOUT THE BYTES: LEFT WHERE IT IS (#119 review — #108's rule for metrics and
                // traces). This branch set aside whatever the open threw: a segment an antivirus or
                // a backup agent held for a moment, one on a share that blinked, one a process out
                // of handles could not open — every byte of it good, renamed .seg.corrupt and served
                // by nobody until an operator renamed it back. ReadCatalogSegmentInfo has retried
                // such a failure; one that outlasted the retries is the LAST attempt's, and it leaves
                // the file under its name, out of this run's catalog, for the next start to read:
                // the store is Degraded until then, its alert rules not evaluated on the part it
                // holds. That includes a file gone with no delete of ours recorded — skipped quietly
                // it would be the case the comment above refuses: a probe a failing mount answers
                // "not there" for a live segment. Quarantine stays for what the BYTES say
                // (FileBounds.DescribesContent): a torn frame, a file too short for a footer, a torn
                // merge output (#98) — the reader names every one of those as content, an offset or
                // a count the file cannot hold included (SegmentReader.RequireOffsetWithin,
                // RequireCountFits): a tear that surfaced as an ArgumentException or an
                // OutOfMemoryException would be kept here, the store Degraded, at every start.
                if (!FileBounds.DescribesContent(ex))
                {
                    // Recorded as UNREAD, before the scan's task completes: a level of a half-flushed block
                    // among such files has no word from the scan, and the despill keeps its block for the
                    // next start (LevelsWithoutTheScansWord).
                    if (TryParseLocalSegmentId(file, out ulong unread))
                        lock (_bootUnread) _bootUnread.Add(unread);
                    Volatile.Write(ref _catalogScanShort, 1);   // before the scan's task completes
                    StorageEngineLog.CatalogSegmentUnreachable(_logger, ex, file);
                    continue;
                }

                // Renamed aside, NOT deleted. The delete was written when "unreadable" meant a
                // header or footer that nothing could ever parse; the reader now also throws on
                // one torn block FRAME -- four bad bytes in a file whose every other block is
                // readable -- and an unlink here turned that into losing the whole segment at
                // the next start. Error, not Warning: an operator must decide what a
                // .seg.corrupt file is worth, and nothing else will ever mention it again --
                // the catalog scan, the merge planner and retention all enumerate *.seg.
                // A level of a half-flushed block among them — a spill file's, or a WAL's a crash cut
                // short (ReplayOrphanedWal) — is written again by its despill (LevelsTheScanKept),
                // which waits for this scan before it decides. Recorded as REJECTED, before the
                // rename is tried: it used to be recorded only once the rename had worked, and a
                // torn level the rename could not move (held by another process, on Windows) stayed
                // in the mask, was skipped, and its events were in no segment anyone serves.
                if (TryParseLocalSegmentId(file, out ulong torn))
                    lock (_bootQuarantined) _bootQuarantined.Add(torn);
                _logger.LogError(ex, "Quarantining unreadable segment {File} as .corrupt — kept on disk, served by nobody", file);
                try
                {
                    string aside = file + ".corrupt";
                    if (File.Exists(aside)) File.Delete(aside);   // keep one generation of quarantine
                    _beforeQuarantineMoveForTest?.Invoke(file);
                    File.Move(file, aside);
                }
                catch (Exception mvEx) { _logger.LogWarning(mvEx, "Failed to quarantine corrupt segment {File}", file); }
            }
        }
        _logger.LogInformation("Loaded {Count} segments from {Dir} in {Ms} ms", _segments.Count, _segDir, sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// What a file of an older format is renamed with: <c>{name}.seg.old</c>. Not <c>*.seg</c>, so
    /// the scan, the merge planner and retention's walk of the catalog do not meet it again; and not
    /// <c>.seg.corrupt</c>, which means bytes an operator has to judge and which nothing removes.
    /// </summary>
    internal const string OldFormatMark = ".old";

    /// <summary>The files of an older format one catalog scan met: those it set aside, those it could not, their bytes and their versions.</summary>
    private struct OldFormatTally
    {
        public int        SetAside, Kept;
        public long       Bytes;
        public ushort     Lowest, Highest;
        public Exception? WhyKept;
    }

    /// <summary>
    /// One line for all the files of an older format a scan met, and a Warning: nothing is wrong with
    /// them, but an operator who upgraded must be told once that the logs of before are not served
    /// yet, where they are and what will happen to them. Said by whatever ends the scan (see
    /// <see cref="LoadSegmentCatalog"/>): a scan that shutdown stopped has renamed what it has renamed.
    /// </summary>
    private void SayOldFormatSetAside(in OldFormatTally met)
    {
        if (met.SetAside + met.Kept == 0) return;
        string next = _options.LogMigration.Enabled
            ? "they are written again in this build's format in the background, the newest first, and the events of each " +
              "are served once it is done (Ameto:LogMigration:Enabled turns this off); a file that cannot be written again " +
              "is removed by retention when the period of its own events has passed"
            : "writing them again is turned off (Ameto:LogMigration:Enabled), and retention removes each when the period " +
              "of its own events has passed, as it would have";
        _logger.Log(
            Microsoft.Extensions.Logging.LogLevel.Warning, met.WhyKept,
            "{Count} log segment file(s) in {Dir} were written in an older segment format (v{Lowest} to v{Highest}) " +
            "than this build reads (v{Supported}): their events are not served yet. {SetAside} file(s), {Bytes:N0} bytes, " +
            "are set aside as .seg.old: {Next}. Until then the build that wrote them reads them again once they are " +
            "renamed back to .seg. {Kept} could not be renamed and stay under their names, unread: the next start " +
            "sets them aside.",
            met.SetAside + met.Kept, _segDir, met.Lowest, met.Highest,
            SegmentReader.SupportedVersion, met.SetAside, met.Bytes, next, met.Kept);
    }

    /// <summary>
    /// Renames one file of an older format aside and counts it. One that cannot be renamed — held by
    /// another process — stays under its name, out of the catalog, and the next start meets it again.
    /// The one exception is a level of a block still to be despilled: the despill writes that level
    /// again under the same name, and removes the file in its way as it does a torn one's.
    /// </summary>
    private void SetAsideOldFormat(string file, ushort version, ref OldFormatTally tally)
    {
        if (tally.SetAside + tally.Kept == 0) tally.Lowest = tally.Highest = version;
        else
        {
            if (version < tally.Lowest)  tally.Lowest  = version;
            if (version > tally.Highest) tally.Highest = version;
        }
        try
        {
            long length = new FileInfo(file).Length;
            _beforeQuarantineMoveForTest?.Invoke(file);
            File.Move(file, file + OldFormatMark, overwrite: true);
            tally.SetAside++;
            tally.Bytes += length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            tally.Kept++;
            tally.WhyKept ??= ex;
        }
    }

    /// <summary>
    /// The pauses between the catalog scan's attempts at a segment it could not open for a reason
    /// that is not its bytes: six attempts over ~0.8 s — the metric WAL upgrade's schedule (#105),
    /// which the metric and trace cold scans also follow (#108, #119 review).
    /// </summary>
    private static readonly TimeSpan[] CatalogReadRetryDelays =
    [
        TimeSpan.FromMilliseconds(25), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(400),
    ];

    /// <summary>
    /// What one scan may spend waiting on such segments, IN ALL — the other scans' figure: forty
    /// files a backup agent holds must not keep every log alert in Loading for half a minute. Past
    /// it, a segment that cannot be opened gets one attempt.
    /// </summary>
    private static readonly TimeSpan CatalogReadRetryBudget = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Test seam: the pause between the catalog scan's attempts at a segment, in place of
    /// <see cref="Thread.Sleep(TimeSpan)"/>. Set it on an engine built with its boot scan held. Null
    /// in production.
    /// </summary>
    internal Action<TimeSpan>? _catalogScanWaitForTest;

    /// <summary>
    /// One listed segment's info, the reader closed again — or the failure of the LAST attempt,
    /// rethrown for the scan's catch to classify (#119 review). A failure that may clear by itself
    /// is retried after each of <see cref="CatalogReadRetryDelays"/> while
    /// <paramref name="retryTicksLeft"/> lasts: one that says nothing about the bytes
    /// (<see cref="FileBounds.DescribesContent"/>), for a file no delete has let go. Content is not
    /// retried — the same bytes fail the same way — and a file parked for deletion, or deleted
    /// while the scan runs, is the delete's (see <see cref="ScanSkipUnderGate"/>), whatever a wait
    /// would show. No lock is held across a pause.
    ///
    /// <para>Shutdown (<paramref name="stop"/>) ends a pause at once, and no attempt follows it: the
    /// scan's stop is thrown from here, for the caller to pass on.</para>
    /// </summary>
    private SegmentInfo ReadCatalogSegmentInfo(string file, ref long retryTicksLeft, CancellationToken stop)
    {
        for (int attempt = 1; ; attempt++)
        {
            Exception fault;
            try
            {
                _beforeScanOpensSegment?.Invoke(file);
                using var reader = SegmentReader.Open(file, computeUncompressedBytes: true);
                _whileScanHoldsSegmentOpen?.Invoke(file);
                if (attempt > 1)
                    _logger.LogWarning("Segment {File} could not be read at first and was read on attempt {Attempt}",
                                       file, attempt);
                return reader.Info;
            }
            catch (Exception ex) { fault = ex; }

            bool letGo;
            lock (_scanDeleteGate) letGo = ScanSkipUnderGate(file) != ScanSkip.None;
            if (letGo || FileBounds.DescribesContent(fault) || fault is NewerSegmentFormatException
                || attempt > CatalogReadRetryDelays.Length || retryTicksLeft <= 0)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(fault);

            long wait = Math.Min(CatalogReadRetryDelays[attempt - 1].Ticks, retryTicksLeft);
            retryTicksLeft -= wait;
            if (_catalogScanWaitForTest is { } pause) pause(TimeSpan.FromTicks(wait));
            else                                      SleepUnlessStopped(TimeSpan.FromTicks(wait), stop);
            stop.ThrowIfCancellationRequested();   // the pause was cut short, or shutdown began during it: no next attempt
        }
    }

    /// <summary>How long the catalog scan's pause sleeps between two looks at whether shutdown has begun.</summary>
    private const int CatalogScanPauseSliceMs = 20;

    /// <summary>
    /// The catalog scan's pause before another attempt at a segment: <paramref name="wait"/>, or until
    /// shutdown begins. Slept in slices and asked in between, where a wait on the token's handle
    /// would be woken at once: that handle belongs to a source the teardown disposes, and a scan
    /// that reaches for it afterwards — it can outlast the shutdown budget — gets a throw. A pause
    /// is 400 ms at its longest and a scan spends two seconds on them in all, so the slices cost a
    /// handful of wake-ups, and shutdown waits one slice for a scan that is in one. Internal for
    /// its test.
    /// </summary>
    internal static void SleepUnlessStopped(TimeSpan wait, CancellationToken stop)
    {
        long until = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        for (long left; !stop.IsCancellationRequested && (left = until - Environment.TickCount64) > 0; )
            Thread.Sleep((int)Math.Min(left, CatalogScanPauseSliceMs));
    }

    /// <summary>Why the catalog scan leaves a file alone, if it does.</summary>
    private enum ScanSkip : byte { None, Parked, Deleted }

    /// <summary>
    /// The catalog scan's one rule for a file the catalog has let go of, whether the scan read the
    /// file or failed to: its delete is parked, or a delete removed it while the scan was running
    /// (see <see cref="_deletedDuringCatalogScan"/>). The caller holds <see cref="_scanDeleteGate"/>.
    /// </summary>
    private ScanSkip ScanSkipUnderGate(string file) =>
        _pendingSegmentDeletes.ContainsKey(file)            ? ScanSkip.Parked
        : _deletedDuringCatalogScan?.Contains(file) == true ? ScanSkip.Deleted
        : ScanSkip.None;

    /// <summary>Says at Debug why the scan skips <paramref name="file"/>; false when it does not.</summary>
    private bool LogScanSkip(ScanSkip skip, string file, Exception? error)
    {
        switch (skip)
        {
            case ScanSkip.Parked:
                _logger.LogDebug(error, "Segment {File} is waiting for its delete to complete; the catalog scan skips it", file);
                return true;
            case ScanSkip.Deleted:
                _logger.LogDebug(error, "Segment {File} was deleted while the catalog scan was running; the scan skips it", file);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Test seam: called with each orphaned WAL's path just before the startup replay reads it —
    /// throwing from it is a read that failed. An <see cref="AsyncLocal{T}"/>, as
    /// <see cref="HoldCatalogScanForTest"/> is: the replay runs in the constructor, before a test
    /// could set anything on the instance. Null in production.
    /// </summary>
    internal static readonly AsyncLocal<Action<string>?> BeforeWalReplayReadForTest = new();

    /// <summary>
    /// Test seam: called in the constructor, after the replay and the spill discovery and right before
    /// the boot log is opened — the window a crash used to leave no log in (#131). Throwing from it is
    /// that crash. An <see cref="AsyncLocal{T}"/>, like <see cref="BeforeWalReplayReadForTest"/>: it runs
    /// in the constructor — and only there, not in <see cref="OpenWalCore"/>, which every swap calls too:
    /// a value set around a constructor flows into the loops it starts. Null in production.
    /// </summary>
    internal static readonly AsyncLocal<Action?> BeforeBootWalOpenForTest = new();

    /// <summary>
    /// The logs <see cref="ReplayOrphanedWal"/> read nothing from — empty, or a header it could not
    /// read — with their pools and completion markers, waiting for the boot log to exist before they go.
    /// Filled by the replay, emptied by <see cref="DeleteLogsSpentBeforeBootWal"/>, both in the constructor.
    /// </summary>
    private readonly List<string> _logsSpentBeforeBootWal = new();

    /// <summary>
    /// Deletes what <see cref="_logsSpentBeforeBootWal"/> holds. Called once the boot log is open and
    /// so is the record on disk of the last block handed out (#131). Best-effort: a file that will not
    /// go is one the next start's replay spends again and the sweeps in <see cref="ReplayOrphanedWals"/>
    /// take once its log is gone.
    /// </summary>
    private void DeleteLogsSpentBeforeBootWal(WriteAheadLog bootWal)
    {
        foreach (var path in _logsSpentBeforeBootWal)
        {
            // Never the boot log itself: at the very end of the id space, where the allocator is not
            // raised past a log's block (AdvanceSegmentIdFloor), a spent log can be the very file
            // OpenWalCore reopened, and this would unlink the live log and its pool.
            if (path.Equals(bootWal.FilePath, StringComparison.OrdinalIgnoreCase)
                || path.Equals(bootWal.PoolPath, StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(path); }
            catch (Exception) { /* the next start takes it */ }
        }
        _logsSpentBeforeBootWal.Clear();
    }

    /// <summary>
    /// A spent log's NAME and header are the mark (#131) and stay until the boot log exists; its blocks —
    /// a whole log's pre-size, 64 MiB by default, which a live log keeps at close — go back to the volume
    /// now, before the boot log reserves its own. Deleted here, as it was before #131, the spent log was
    /// where a start on a nearly full volume found the room for its boot log: kept whole, a start that
    /// used to come up refused its boot log, and a restart loop repeated that until someone freed a whole
    /// log's room by hand — likelier the very throw the deferral guards the mark against. The next start
    /// reads a 32-byte log as it reads an empty one: the header names the block, nothing is readable, and
    /// the name has reserved the block before either is looked at. Best-effort: a log that cannot be cut
    /// is kept whole and deleted with the rest.
    /// </summary>
    private static void CutSpentLogToHeader(string walFile)
    {
        try
        {
            using var fs = new FileStream(walFile, FileMode.Open, FileAccess.Write, FileShare.Read);
            if (fs.Length > WriteAheadLog.FileHeaderBytes) fs.SetLength(WriteAheadLog.FileHeaderBytes);
        }
        catch (Exception) { /* kept whole: deleted after the boot log, with the rest */ }
    }

    /// <summary>
    /// Test seam: called with the WAL's path once the startup replay has read every entry into its
    /// recovery tier, before the tier is flushed — on the thread that read them, as
    /// <see cref="BeforeWalReplayReadForTest"/> is, so the two bracket the read. Null in production.
    /// </summary>
    internal static readonly AsyncLocal<Action<string>?> AfterWalReplayReadForTest = new();

    /// <summary>
    /// Replays every WAL left behind by a previous process, one at a time, then clears markers
    /// whose WAL is already gone.
    ///
    /// <para>A WAL is dropped only against a COMPLETION MARKER. It used to be dropped against
    /// "some segment inside its reserved block exists", which was exact only while a tier
    /// flushed to a single file. It now flushes to one file per level, published one move at a
    /// time, so that predicate answers true the instant the FIRST level lands — and the WAL it
    /// then deleted was the only copy of every level that had not been published yet. A crash,
    /// or an exception on one level, between the first move and the last was silent, total loss
    /// of the rest of the tier.</para>
    /// </summary>
    private void ReplayOrphanedWals()
    {
        // Listed first, so the set a failed hand-off adds its block to has room for every one of them
        // before any replay runs: the add then allocates nothing (round-6 review R5-M1).
        var walFiles = Directory.GetFiles(_walDir, "*.wal");
        lock (_blocksLeftByReplay) _blocksLeftByReplay.EnsureCapacity(walFiles.Length);
        foreach (var walFile in walFiles)
        {
            // Per WAL, so one unreadable log cannot strand the others behind it.
            ulong flushing = 0;
            try { ReplayOrphanedWal(walFile, ref flushing); }
            catch (Exception ex)
            {
                // Read again in THIS process, by the despill, with its backoff — not left for the next
                // start, its events served by nobody until a restart however soon the cause cleared
                // (a read the heap could not hold, a file a scanner held, a flush the disk refused).
                bool retried = false;
                try { retried = HandFailedReplayToDespill(walFile, flushing); }
                catch (Exception) { /* left for the next start */ }
                try
                {
                    _logger.LogError(ex, retried
                        ? "WAL recovery failed for {File} — the log is kept and read again in the background, backing off while it fails, until its events are in segments"
                        : "WAL recovery failed for {File} — the log is kept for the next start",
                        walFile);
                }
                catch (Exception) { /* the line is lost; the log is not */ }
            }
        }

        // Markers whose WAL is gone: the delete pair is WAL-then-marker, so a crash between
        // them leaves this. Harmless but unbounded if never collected. A spilled block's marker
        // sits beside its .spill rather than a .wal, and is the despill's to read: it says the
        // block is in segments already.
        foreach (var marker in Directory.EnumerateFiles(_walDir, "*.flushed"))
        {
            string stem = marker[..^".flushed".Length];
            if (Look(stem + ".wal") != Presence.Gone || Look(stem + SpillExtension) != Presence.Gone) continue;
            try { File.Delete(marker); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete stale flush marker {File}", marker); }
        }

        // Markers a retry or a give-up voided whose delete was lost (RemoveFlushMarkerDurably, on
        // Windows): a name no recovery reads, so nothing hangs on them; they only take a directory entry.
        foreach (var voided in Directory.EnumerateFiles(_walDir, "*" + VoidedMarkerExtension))
        {
            try { File.Delete(voided); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete voided flush marker {File}", voided); }
        }

        // Pool files whose log is gone (round-4 L18). A log's pool goes with it (DeleteLogAndMarker),
        // but that delete is best-effort, and on Windows it fails while any handle to the file is
        // open: the tick fsyncs a pool off the pool's lock, a log disposed meanwhile closes its stream
        // while that fsync still holds the handle, and the delete right behind met a sharing
        // violation. The .pool then stayed for good — nothing else lists them. Swept here, for the
        // logs and the spill files alike: nothing writes a log yet (the first opens after this), and a
        // log is created before its pool, so a pool without its log is never one being written.
        foreach (var pool in Directory.EnumerateFiles(_walDir, "*.pool"))
        {
            string log = pool[..^".pool".Length];
            if (!log.EndsWith(".wal", StringComparison.OrdinalIgnoreCase)
                && !log.EndsWith(SpillExtension, StringComparison.OrdinalIgnoreCase)) continue;
            if (Look(log) != Presence.Gone) continue;
            try { File.Delete(pool); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete pool file {File}, whose log is gone", pool); }
        }
    }

    /// <summary>What a look at a path found (<see cref="Look"/>).</summary>
    private enum Presence { There, Gone, Unknown }

    /// <summary>
    /// Whether <paramref name="path"/> is there (round-5 review L-18). <see cref="File.Exists"/> answers
    /// false for a file it could not look at as well as for one that is gone, and the sweeps that delete
    /// what a gone log leaves — its pool, its completion marker — took a failure to look (a share that
    /// did not answer, an access check) for the log's absence: a live log's pool deleted, its templates
    /// lost to its replay. <see cref="Presence.Gone"/> only when the file system says so. Every check in
    /// the log engine that decides from a file's presence whether a log, a marker or a merge's file is
    /// gone goes through here (round-6 review R5-M6), and the recovery reads open their file the same way
    /// (<see cref="WriteAheadLog.OpenForRecovery"/>).
    /// </summary>
    private static Presence Look(string path)
    {
        if (LookFailsForTest.Value is { } fails && fails(path)) return Presence.Unknown;
        // The one look every engine uses now (#138 item 7); this enum stays for the many readers in this file.
        return FileLook.Of(path) switch
        {
            FilePresence.There => Presence.There,
            FilePresence.Gone  => Presence.Gone,
            _                  => Presence.Unknown,
        };
    }

    /// <summary>Test seam: true for a path whose look fails (<see cref="Presence.Unknown"/>). A static
    /// AsyncLocal, so it reaches the constructor's startup sweeps, and only the test's flows.</summary>
    internal static readonly AsyncLocal<Func<string, bool>?> LookFailsForTest = new();

    /// <summary>
    /// Round-4 L14: hands a WAL whose startup replay failed to the despill, which reads it again in
    /// this process — with its backoff (M5) — until its events are in segments, as it does a spill
    /// file or a WAL whose flush a crash cut short. It was left for the next start: its events served
    /// by nobody until a restart, however soon the cause cleared. Counted in
    /// <see cref="SpillFilesPending"/> meanwhile, which is what a rollback waits on.
    ///
    /// <para>False — left for the next start, as before — for a file the despill cannot take: one whose
    /// name carries no block, or a block past the last usable id; and for one whose flush completed,
    /// its marker beside it: the next start removes it, and the levels it wrote are the boot scan's.</para>
    ///
    /// <para>The levels on disk. A replay that failed before it looked (<paramref name="flushingBlock"/>
    /// 0) may have found levels an EARLIER run published: they are kept, as the branch that despills a
    /// crash-cut WAL keeps them. One that failed while reading or flushing a block with none
    /// (<paramref name="flushingBlock"/> set) wrote any there are itself — moved into place, registered
    /// by nobody — and they are deleted (recorded for a running boot scan, as every such delete is):
    /// the despill writes the whole block again, and never moves a level over a file that is there. A
    /// delete that fails is done again by the despill's own failure path, which runs whenever such a
    /// file stops its flush.</para>
    /// </summary>
    private bool HandFailedReplayToDespill(string walFile, ulong flushingBlock)
    {
        ulong segId = flushingBlock;
        if (segId == 0 && (!TryParseBlockId(walFile, out segId) || !IsUsableBlockId(segId))) return false;   // allocates nothing

        // Out of merges from here, before anything below can throw (round-6 review R5-M1): the boot
        // scan may have registered levels the failed replay moved into place, and a hand-off that
        // throws — the marker's removal allocates, and on Linux fsyncs — left the WAL for the next start
        // with those entries owned by nobody: a merge took one, and the next start wrote it again, its
        // events twice (30 for 20). In the set the merge planner skips (LevelIdsAFlushOwns), sized for
        // every WAL of the start before the first replay, so the add allocates nothing. A block that is
        // handed over leaves it below, the despill queue owning it from there; one that is not stays.
        // Before the looks too (round-7): the marker's path and the looks allocate, and an out of memory
        // there was the same hole.
        lock (_blocksLeftByReplay) _blocksLeftByReplay.Add(segId);

        // Looks, not File.Exists (round-6 review R5-M6): a log that cannot be looked at is handed over
        // (the despill reads it with its backoff), and so is one whose marker cannot be (the despill's
        // own check waits for that look to answer); only a log that is gone, or one whose marker is
        // there, is not — and its levels are the boot scan's.
        if (Look(walFile) == Presence.Gone || Look(FlushMarkerPath(segId)) == Presence.There)
        {
            lock (_blocksLeftByReplay) _blocksLeftByReplay.Remove(segId);
            return false;
        }

        BeforeFailedReplayHandOffForTest.Value?.Invoke(walFile);
        byte published = 0;
        if (flushingBlock != 0)
            DeleteUnpublishedLevelFiles(segId);
        else
            for (int lvl = 0; lvl < LevelSegmentSlots; lvl++)
                if (SegmentFileExists(segId + (ulong)lvl)) published |= (byte)(1 << lvl);

        ReserveWalBlock(segId);
        lock (_spillQueueLock)
        {
            if (!_spillQueue.ContainsKey(segId)) _spillQueue[segId] = new QueuedSpill(walFile, published);
        }
        lock (_blocksLeftByReplay) _blocksLeftByReplay.Remove(segId);   // queued: the queue owns it now
        WakeDespill();
        return true;
    }

    /// <summary>
    /// Blocks a failed startup replay left for the next start because their hand-off to the despill threw
    /// (see <see cref="HandFailedReplayToDespill"/>): their levels are owned — the merge planner skips them
    /// (<see cref="LevelIdsAFlushOwns"/>) — for the life of the process. At most one per WAL the start
    /// found: <see cref="ReplayOrphanedWals"/> sizes the set for all of them before the first replay
    /// (round-6 review R5-M1). Under its own lock.
    /// </summary>
    private readonly HashSet<ulong> _blocksLeftByReplay = new();

    /// <summary>Test hook: the blocks a failed replay left for the next start (<see cref="_blocksLeftByReplay"/>).</summary>
    internal int BlocksLeftByReplayForTest { get { lock (_blocksLeftByReplay) return _blocksLeftByReplay.Count; } }

    /// <summary>
    /// Test seam: called with the WAL's path as a failed startup replay is about to be handed to the
    /// despill — before it deletes the levels the replay moved into place. An <see cref="AsyncLocal{T}"/>:
    /// the replay runs in the constructor. Null in production.
    /// </summary>
    internal static readonly AsyncLocal<Action<string>?> BeforeFailedReplayHandOffForTest = new();

    /// <param name="flushing">
    /// Set to the block once the replay is past the check for levels an earlier run published, and so
    /// reads and flushes a block with no level on disk: a failure from there on leaves only level files
    /// of its own (see <see cref="HandFailedReplayToDespill"/>). Left 0 before that.
    /// </param>
    private void ReplayOrphanedWal(string walFile, ref ulong flushing)
    {
        // The block the file is NAMED after is spent before a byte of it is read. It used to be
        // reserved only once a read had worked (from the header, below — still done), so a read that
        // failed — out of memory, the file held by a scanner — left it free: the first WAL this run
        // opened could be handed that block, and with it the same file name. It reopened the file,
        // appended after the entries no replay had read, and its own flush deleted them:
        // acknowledged events lost. The file is now left for the next start whatever happens here.
        if (TryParseBlockId(walFile, out ulong namedBlock)) ReserveWalBlock(namedBlock);
        BeforeWalReplayReadForTest.Value?.Invoke(walFile);

        string poolPath = walFile + ".pool";
        // Read where it lies, one entry at a time, straight into the tier below: the replay used to
        // collect every entry first, payloads copied into the heap, and held the log twice — that
        // list beside the tier it filled. Disposed (unmapped) before the file is deleted: on Windows
        // a mapped file cannot be.
        using var reader = WriteAheadLog.RecoveryReader.Open(walFile);
        ulong  segId          = reader.SegmentId;
        ushort version        = reader.Version;
        bool   recordsEntries = reader.HeaderRecordsEntries;

        // A block past the last usable id, by its name or its header: its levels' ids would wrap past
        // zero onto other blocks. Not this store's — left in place, not replayed, never deleted.
        if ((namedBlock != 0 && !IsUsableBlockId(namedBlock)) || !IsUsableBlockId(segId))
        {
            _logger.LogError(
                "WAL {File} names block {Block}, past the last block id this store can use: left in place, not replayed",
                walFile, IsUsableBlockId(segId) ? namedBlock : segId);
            return;
        }

        // Written by a LATER release, in a format this one cannot read — a rollback is how one gets
        // here. Cleaning it up as the branch below does with what it cannot read is what every
        // release before log WAL v5 does to a v5 log, and it throws away every acknowledged event
        // the log holds. Left in place, the release that wrote it replays it when it starts again.
        // Its block is reserved all the same, so nothing written meanwhile takes the ids that
        // replay will write into; and this runs again at every start for as long as it stays.
        //
        // Kept whether or not its header records entries — this release cannot read the rest of it —
        // but only a log that may hold events is an Error. The other kind is what the most common
        // rollback leaves: the empty log of a clean stop. Reported as holding events, it raised an
        // Error at every start, for a preallocated file nobody could tell was empty.
        if (version > WriteAheadLog.FormatVersion)
        {
            ReserveWalBlock(segId);
            if (recordsEntries)
                _logger.LogError(
                    "WAL {File} is format v{Version}, newer than this release reads (v{Current}): left in place, not " +
                    "replayed. Its events come back when the release that wrote it starts again; delete the file and " +
                    "its .pool only to give them up.",
                    walFile, version, WriteAheadLog.FormatVersion);
            else
                _logger.LogInformation(
                    "WAL {File} is format v{Version}, newer than this release reads (v{Current}); its header records " +
                    "no entries — the log a clean stop of that release leaves. Left in place for the release that wrote it.",
                    walFile, version, WriteAheadLog.FormatVersion);
            return;
        }

        // The block this WAL names is spent whatever happens next — its levels are either
        // already on disk or about to be written below. Burning it here stops a later flush or
        // merge being handed an id that already carries a file: the allocator is seeded from
        // segment file NAMES, and a block whose flush never produced one leaves it behind.
        if (segId != 0) ReserveWalBlock(segId);

        // The flush of this WAL completed — every level reached disk before the marker did.
        // Read off the FILESYSTEM, not off _segments: the catalog load runs in the background
        // (it opens every file), so a catalog lookup here races the enumeration that would
        // answer it, and losing that race replays a WAL whose events are already cold. Asked
        // before the log is read at all: a flushed log needs nothing from its entries. It was asked
        // after the first one was read, and a first entry that could not be read — an
        // out-of-memory decoding its exception — failed, at every start, the replay of a log that
        // only had to be deleted.
        //
        // Asked as a look (round-6 review R5-M6): File.Exists answered false for a marker it could not
        // look at as well, and the log was replayed — every level of a flushed block written a second
        // time. A marker that cannot be looked at answers neither way: the log is read again, by the
        // despill, whose own check waits for the look to answer (the catch hands it over).
        if (segId != 0)
        {
            switch (Look(FlushMarkerPath(segId)))
            {
                case Presence.There:
                    reader.Dispose();
                    _logger.LogInformation("WAL {File} already flushed — removing", walFile);
                    DeleteLogAndMarker(walFile, segId);   // the marker stays while the WAL does
                    return;
                case Presence.Unknown:
                    throw new IOException(
                        $"Whether the flush of WAL {walFile} completed cannot be told: its completion marker could not be looked at");
            }
        }

        // Empty or corrupt WAL — spent, and cleaned up once the boot log exists.
        //
        // NOT DELETED HERE (#131). The empty log a clean stop leaves is the only record on disk of the
        // last block that run handed out: the allocator seeds itself from segment file NAMES, of which
        // a run that flushed nothing left none, and from the logs' names and headers. The boot log
        // that takes this one's place is created in OpenWalCore, after every orphan has been replayed
        // and the spill files discovered — seconds to minutes with a large orphan ahead in the
        // listing. A crash between this delete and that create, or a throw (a boot log the full
        // volume refuses, DiscoverSpillFiles failing), left no log on disk at all, and the next start
        // handed the same block out again: a replica holding a segment of that (node, id) answered 409
        // different-segment, and the segment written under the old id could meet a log not yet
        // replayed. So the file, its pool and its completion marker wait on a list the constructor
        // empties right after the boot log is open (DeleteLogsSpentBeforeBootWal). Until then the
        // sweeps in ReplayOrphanedWals leave the pool and the marker alone: their log is still there.
        bool any = reader.TryReadNext(out var record);
        if (segId == 0 || !any)
        {
            reader.Dispose();   // unmapped first: on Windows a mapped file can be neither cut nor deleted
            CutSpentLogToHeader(walFile);
            _logsSpentBeforeBootWal.Add(walFile);
            _logsSpentBeforeBootWal.Add(poolPath);
            if (segId != 0) _logsSpentBeforeBootWal.Add(FlushMarkerPath(segId));
            return;
        }

        // Some of the block's levels reached disk before the crash cut the flush short. Which of them
        // are whole is the boot scan's to say, and it runs in the background: trusting their presence,
        // the replay skipped a level the scan then set aside as torn, and its events were in no
        // segment anyone serves. Such a WAL is despilled instead, as a half-written spill file an
        // earlier run left is: once the scan has run, keeping only the levels it accepted, its
        // strings interned by their text (the live pool is in use by then).
        byte published = 0;
        for (int lvl = 0; lvl < LevelSegmentSlots; lvl++)
            if (SegmentFileExists(segId + (ulong)lvl)) published |= (byte)(1 << lvl);
        if (published != 0)
        {
            reader.Dispose();
            lock (_spillQueueLock) _spillQueue[segId] = new QueuedSpill(walFile, published);
            _logger.LogInformation(
                "WAL {File}: its flush got some levels out before the process stopped; the rest are written by the " +
                "despill once the boot scan has read the ones on disk", walFile);
            return;
        }

        // No level of the block is on disk: every one this replay writes is its own (HandFailedReplayToDespill).
        flushing = segId;

        // Load template pool. An empty pool used to discard the ENTIRE WAL — dropping events
        // whose payloads DID reach disk because their template strings did not. Replay them
        // template-less instead: timestamp, level, properties and exception all survive,
        // only @mt is lost, and the index below must not alias a live pool entry.
        //
        // Empty has TWO causes. Pool writes are only fsynced periodically, so power loss can zero
        // the file, or keep only part of it — that is the one this started as, and the warning
        // below counts the events whose rows it lost. But since the template pool stopped writing a
        // row for an event it could not intern, a WAL every one of whose events arrived past a
        // SATURATED pool writes no rows either, and its .pool file stays at 0 bytes with nothing
        // wrong: those entries are unpooled, need no row, and are not counted.
        var pool = WriteAheadLog.LoadPool(poolPath, version);   // which rows a zero-fill can be told from (R5-M5)

        // Restore templates into TemplatePool
        foreach (var (idx, tmpl) in pool)
            TemplatePool.ForceIntern(idx, tmpl);

        // Replay entries into a hot tier of this WAL's own — one WAL per tier, so the recovered
        // events flush into the block the WAL is NAMED from and recovery obeys exactly the same
        // marker protocol as the live flush. Pooling several WALs into one tier could not: their
        // events would land in some other block, no marker would ever be written for the WAL's
        // own, and a crash before the WAL was unlinked would replay it into duplicates.
        //
        // Sized from the WAL, not only from today's HotTier.MaxSizeBytes: a restart that lowered
        // the setting used to replay into a tier that refused the WAL's tail, and a refused event
        // was simply not counted as replayed — lost without a word. From its bytes, which bound
        // its payloads and its entries: the tier allocates its chunks as events arrive, so the
        // bound costs nothing the events themselves do not.
        using var recoveredHot = CreateRecoveryTier(reader.DataBytes);
        int count = 0, replayed = 0, withoutTemplate = 0, cut = 0;
        Dictionary<string, string>? cutRows = null;   // see CutToLimits: the events of a pool row share one cut of it
        // The journal of first sights lost what it was told since its last save, and this log holds
        // those events: each row's earliest, told once the log is read (a row's text is one string).
        Dictionary<string, long>? firstOfRow = null;
        var undecoded  = new UndecodedExceptions();
        var pastLimits = new PastTheLimits();
        do
        {
            count++;
            undecoded.Note(in record);
            // Unpooled: the event's template had no pool row when it was logged. Its index field
            // is 0 and names nothing — resolving the 0 attached index 0's template to it. A v6
            // entry carries the text itself (InlineTemplate), attached here with no pool index —
            // claiming one could take a slot a later WAL's rows are force-interned into — and an
            // older entry never stored it, so that event replays with no template.
            //
            // Pooled: its index's row in THIS log's pool file, and only there — as the service is
            // (ServiceIndexIn). A row the file lost (a power loss before the pool was fsynced, a
            // torn tail) used to be resolved through the LIVE pool, whose slot holds whatever is
            // there — another orphaned log's row, force-interned by the replay before this one — and
            // the event was stamped with that template, in its segment, for good. It replays with
            // none (-1, persisted as an empty @mt) and is counted below.
            string? rowTemplate = null;
            bool    fromRow     = !record.Unpooled && pool.TryGetValue(record.TemplateIndex, out rowTemplate);
            if (!record.Unpooled && !fromRow) withoutTemplate++;
            var header = new LogEventHeader
            {
                Id                       = _idGen.Next(record.TimestampTicks),
                TimestampUtcTicks        = record.TimestampTicks,
                Level                    = record.Level,
                // Without its row the stored index points at whatever the LIVE pool holds at that
                // slot — resolving it would stamp another template onto the recovered event.
                // -1 = "no template", persisted as an empty @mt.
                MessageTemplatePoolIndex = fromRow ? record.TemplateIndex : -1,
                // The service the event was logged with (WAL v5): its pool index, whose text
                // is one of the rows force-interned above — templates and services share the
                // pool — so the flush below resolves it to the string a normal flush would
                // have written, in the @svc column every @service filter, index bucket and
                // event JSON reads. -1 when there is none to give back: the event had no
                // service, the entry is older than v5, or this WAL's pool file lost the row
                // (then the slot holds whatever the live pool has there, so it is not read).
                //
                // Never left unset: the field is a plain int on a struct, and its default of 0
                // is a VALID pool index, not the sentinel every reader tests for
                // (`ServiceNamePoolIndex >= 0`). Slot 0 is ordinarily this WAL's first
                // template, and that is what every recovered event was once stamped with,
                // permanently, in its segment's @svc column.
                ServiceNamePoolIndex     = record.ServiceIndexIn(pool),
                // WAL v6 keeps the trace context; an older entry has none to give back, and an
                // event replayed out of one comes back unlinked from its trace, as it always did.
                TraceIdHi                = record.TraceIdHi,
                TraceIdLo                = record.TraceIdLo,
                SpanId                   = record.SpanId,
            };
            // The template's text — the entry's own, or its row, the string force-interned above —
            // attached to the hot tier so the recovery flush persists @mt correctly.
            string? tmpl = record.Template ?? rowTemplate ?? string.Empty;
            // A text past the limits in force is cut to them, as the door cuts one (CutToLimits): this log
            // may have been written under other limits. One no cut can read stays as it is, for the rule below.
            ReadOnlySpan<byte> exception = record.Exception;
            byte[]? rented = null;
            bool    wasCut = false;
            if (exception.Length > _maxExceptionBytes || MessageTooLong(tmpl))
            {
                // A row's text is one string for every entry that names the row, and so is its cut.
                var shared = record.Template is null ? cutRows ??= new Dictionary<string, string>(ReferenceEqualityComparer.Instance) : null;
                CutToLimits(ref header, ref tmpl, ref exception, out rented, out int messageWas, out int exceptionWas, shared);
                wasCut = (messageWas | exceptionWas) != 0;
            }
            try
            {
                // An event of another day's limits: left out where no page could hold it, counted where it is kept.
                if (!pastLimits.Take(_largestPageBytes, record.Payload.Length, tmpl, exception.Length, record.Service)) continue;
                // A service logged outside a full pool comes back by the text its entry carries, kept
                // beside the event with no pool index — as the unpooled template is, and for the same reason.
                if (recoveredHot.TryWrite(header, record.Payload, tmpl, exception, record.Service))
                {
                    replayed++;
                    if (wasCut) cut++;   // counted as it is kept, not as it is cut
                    if (record.Template is not null) Templates.NoteUnpooled(tmpl, record.TimestampTicks);   // as the door told of it
                    else if (tmpl.Length != 0)
                    {
                        firstOfRow ??= new Dictionary<string, long>(ReferenceEqualityComparer.Instance);
                        ref long first = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(firstOfRow, tmpl, out bool told);
                        if (!told || record.TimestampTicks < first) first = record.TimestampTicks;
                    }
                }
            }
            finally
            {
                if (rented is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
        }
        while (reader.TryReadNext(out record));
        if (firstOfRow is not null)
            foreach (var (text, first) in firstOfRow) Templates.Note(TemplateJournal.KeyOf(text.AsSpan()), first);
        AfterWalReplayReadForTest.Value?.Invoke(walFile);
        reader.Dispose();   // the tier holds its own copy now; the mapping goes before the flush
        undecoded.Report(_logger, walFile);
        pastLimits.Report(_logger, walFile, _largestPageBytes);
        ReportCut(walFile, cut);

        // Counted, not assumed: a v6 log carries the text of every template no row can hold — one
        // outside a saturated pool, one too long for a row — and those events replay with it. Only
        // the pooled ones whose rows the pool file lost come back without one. (The line used to say
        // every event replayed without its template, which a log of nothing but such events made
        // false for every one of them; and it was said only when the file held no row at all.)
        if (withoutTemplate > 0)
            _logger.LogWarning(
                "Orphaned WAL {File}: its pool file holds {Rows} template row(s), and not the rows of some of its "
              + "events — a power loss before the pool was fsynced, or a torn tail. {Without} of its {Count} "
              + "event(s) replay without a template",
                walFile, pool.Count, withoutTemplate, count);
        if (replayed + pastLimits.LeftOut < count)
            _logger.LogError("WAL recovery: {Refused} of {Count} event(s) in {File} did not fit the recovery tier and were not replayed",
                count - replayed - pastLimits.LeftOut, count, walFile);
        _logger.LogInformation("WAL recovery: replayed {Count} events from {File}", replayed, walFile);

        // Flush recovered events to cold segments (no index — acceptable for crash recovery),
        // ONE PER LEVEL like the live flush path. Writing the recovered tier as a single
        // mixed-level segment reopened the data loss the level split exists to prevent:
        // expiry is Ttl(MinLevel), TTL is not monotonic in the level's value, so a
        // recovered tier holding one Debug event put every Error beside it on a 3-day
        // deadline. Crash recovery is exactly when that is least acceptable.
        //
        // skipPublishedLevels: the interrupted flush may have got some levels out. Those files
        // are whole — a level is one move of one file — so they are kept and only the missing
        // levels are written. That is what makes this replay idempotent, and it is also the
        // answer for a data directory written by the PREVIOUS build, which carries no marker at
        // all: its complete flush replays to zero new segments and the WAL is simply dropped.
        if (recoveredHot.Count > 0)
        {
            // In this frame (see FlushTierByLevel): the `using` above frees the tier only once nothing reads it.
            var written = FlushTierByLevel(recoveredHot, segId, CancellationToken.None, skipPublishedLevels: true);
            long recovered = 0;
            for (int i = 0; i < written.Count; i++)
            {
                PublishLocalSegment(written[i]);
                recovered += written[i].EventCount;
            }
            _logger.LogInformation("WAL recovery: wrote {Segments} level segment(s), {Count} events",
                written.Count, recovered);
        }
        // A tier that accepted nothing needs no marker: replaying it again writes nothing again.

        DeleteLogAndMarker(walFile, segId);   // the marker stays while the WAL does
    }
}
