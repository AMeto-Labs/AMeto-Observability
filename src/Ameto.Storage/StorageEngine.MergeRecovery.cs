using System.Buffers;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Storage;

public sealed partial class StorageEngine
{
    /// <summary>
    /// Finishes the merges a crash, or a source its commit could not unlink, left behind. A merge
    /// writes <c>{output}.mergemanifest</c> before anything else, listing its sources by file name,
    /// and drops it only once every one of them is gone (<see cref="MergeSmallSegmentsOnceAsync"/>).
    ///
    /// <para>COMMITTED is decided on the output alone. The manifest is written through before the
    /// output exists anywhere but at <c>.seg.tmp</c>, and the output reaches its final name only by
    /// the rename that follows the writer's fsync and its event-count check
    /// (<see cref="MergeToCold"/>). So a manifest without its output is a merge that never
    /// committed — killed while streaming, or before the rename: its sources are the only copy and
    /// stay in service, the constructor has swept the <c>.seg.tmp</c>, and the manifest goes. With
    /// its output, every source still on disk is a duplicate of events the output holds.</para>
    ///
    /// <para>A duplicate goes the way a merge's commit sends its sources
    /// (<see cref="ParkMergeSourceGuards"/>, then <see cref="SettleMergedSources"/>): parked under
    /// <c>_importLock</c> and <see cref="_scanDeleteGate"/>, then unlinked one file at a time
    /// through <see cref="TryCompletePendingSegmentDelete"/>, which records the path for a running
    /// catalog scan before the park goes. One that cannot be unlinked — on Windows a scanner or a
    /// backup agent holding it, or a query's pin; anywhere, a volume that refuses — STAYS PARKED:
    /// the catalog scan skips it, the background retry and every maintenance and retention pass try
    /// it again, and the manifest stays until it is gone. It used to be warned about and left
    /// where it was, and the scan behind this sweep then registered it beside the output: its
    /// events counted twice, until a pass unlinked the file out from under its entry. And the bare
    /// File.Delete it got otherwise, outside the gate, recorded nothing, so a scan already running
    /// could register a source this sweep had just deleted (#98).</para>
    ///
    /// <para>A listed file still PARKED is not this sweep's to unlink: it has an owner, the retry it
    /// was parked for, which deletes it once nothing holds it, under <c>_importLock</c> and against
    /// the catalog, and says so at Warning once its window is spent. Tried here as well it failed
    /// again on every pass, at Warning per source: a query pins every segment of its window for its
    /// whole run (#114), so a merge under a long query leaves every source it reached parked on
    /// Windows, and each 15 s pass logged up to <see cref="MergeMaxSources"/> Warnings for deletes
    /// already being retried. Left to the park, the manifest waits a pass longer. One the catalog
    /// names again — its peer pushed the replica again, and the import found the old file in place
    /// — is still taken out of the catalog, as below: skipped, it stayed in service, the retry let
    /// the park go for the path being named again, and the next merge took it into a second
    /// output, 1 080 events for 1 020.</para>
    ///
    /// <para>A listed file the catalog NAMES is a source served beside the output that holds its
    /// events: a catalog scan registered it because no sweep before it could settle this manifest
    /// (it could not read it, or the output's verdict waited), or its peer pushed the replica again
    /// after the merge took it. It is taken out as a commit takes out its sources: the entry removed
    /// and recorded for a running scan under both locks, the file parked and unlinked, the entry
    /// first so no entry is left naming a file that is gone. A replica name used to be left in
    /// service as "pushed again" and the manifest dropped: that kept its events counted twice for
    /// good, 660 for 600 whichever way it had come back.</para>
    ///
    /// <para>A DIFFERENT segment can be served at a listed path too: a merge that takes a replica
    /// frees its key, and a peer reinstalled with the same NodeId (its segment ids restarted) or a
    /// second node configured with one can push a new segment under it. Taken out, its events were
    /// gone without a word. Every source the merge read lies inside the time span its output's
    /// name carries, built from theirs, so an entry outside it is left in service, the manifest no
    /// longer waits for it, and an Error names it (<see cref="LogForeignListedSegments"/>). A start's
    /// sweep, which runs before its scan names anything, tests a listed file on disk by its own
    /// header instead (<see cref="ListedFileOutsideSpan"/>). One written inside that span is still
    /// taken out: telling it apart would take each source's header fields in the manifest.</para>
    ///
    /// <para>Deciding on the output alone holds only while the output stays where its manifest
    /// expects it, so the output of a manifest this sweep meets committed is kept out of the merge
    /// planner until the manifest goes (<see cref="_outputsWithKeptManifest"/>). Merged again first,
    /// it left before its held source did, read here as never committed, and its manifest went
    /// while the source still waited.</para>
    ///
    /// <para>What none of this tells apart is a crash from a merge in flight: both are a manifest
    /// beside an output at its final name, or beside none yet. The merge gate keeps them apart: a
    /// pass runs this sweep under it, and the catalog scan runs it before the gate opens
    /// (<see cref="TryEnterMergeGate"/>).</para>
    ///
    /// <para>An output at its final name is proved whole before its manifest is acted on, unless the
    /// catalog serves it — published by this process's own commit, which wrote and checked it, or by
    /// a scan whose sweep proved it at the start (<see cref="ReadMergeOutput"/>). No crash of this
    /// process leaves a torn output at its final name, but a restored backup, or storage that lost
    /// a flushed write in a power cut, can; read as committed, its sources — the batch's only
    /// readable copy — were deleted. A torn output is taken out of service instead: the sources
    /// still on disk stay, and the output is quarantined here, not left to the scan, which only
    /// refuses what it cannot frame; sources already gone are reported (<see cref="RecoverTornMerge"/>).
    /// That verdict, once reached, holds. An output nobody has been able to read (a holder that
    /// shares nothing) is neither: its verdict waits, the output out of service and its sources in
    /// (<see cref="DeferMergeVerdict"/>), and a pass that reads it commits it there.</para>
    ///
    /// <para><paramref name="stop"/> is the boot catalog scan's: shutdown stops its sweep between two
    /// manifests, never inside one — a manifest begun is recovered to its end, and one not reached
    /// is the next start's, as after a crash. A maintenance pass gives none; the teardown waits for
    /// its loop.</para>
    /// </summary>
    private void RecoverInterruptedMerges(CancellationToken stop = default)
    {
        foreach (var manifest in Directory.EnumerateFiles(_segDir, "*.mergemanifest"))
        {
            stop.ThrowIfCancellationRequested();
            // Per manifest, so one that cannot be read does not strand the others behind it. One that
            // throws keeps its span pinned (see RecoverInterruptedMerge).
            try { RecoverInterruptedMerge(manifest); }
            catch (Exception ex)
            {
                // Said by whether the pin still holds: a throw after the verdict let it go (the delete
                // of a manifest whose output never landed, a torn verdict's move, a commit's unlinks)
                // keeps nothing out of merges.
                if (_undecidedMergeOutputs.ContainsKey(manifest[..^".mergemanifest".Length]))
                    _logger.LogWarning(ex,
                        "Merge recovery failed for {Manifest}; the segments in its span are kept out of merges until a " +
                        "sweep finishes it", manifest);
                else
                    _logger.LogWarning(ex, "Merge recovery failed for {Manifest}; the next sweep tries it again", manifest);
            }
        }
    }

    /// <summary>
    /// One manifest of <see cref="RecoverInterruptedMerges"/>. The output's span is pinned out of the
    /// merge planner's way (<see cref="_undecidedMergeOutputs"/>) from the moment a sweep meets the
    /// manifest until one has carried its verdict out: the output committed with every source out of
    /// the catalog, or set aside. A verdict that waits keeps it, and so does a sweep that throws on
    /// the way. Until then the sources the manifest lists may be in the catalog — a scan registered
    /// them, or the verdict waits — and merged they put its events in a second output, which this
    /// manifest's own verdict then served beside it or called lost. The pin used to be let go on
    /// reaching the verdict, before the manifest was read: a pass that could read the waiting output
    /// but not its manifest merged the ten sources it had just failed to settle, and the next pass
    /// committed the output beside that merge, 1 200 events for 600 for good; torn, it called them
    /// already deleted, at Error. And a start that could not read a manifest pinned nothing at all.
    /// Two verdicts need no pin and let it go at once: a merge whose output never landed, whose
    /// sources are the only copy of its events, and a torn verdict already recorded.
    /// </summary>
    private void RecoverInterruptedMerge(string manifest)
    {
        string output = manifest[..^".mergemanifest".Length];

        // A MERGE OF THE BUILD BEFORE, whose output a start has set aside as .seg.old (see the Older
        // case below): the manifest waits with it, for that build, and nothing of it is this
        // build's to read, pin or call unserved. Asked of the set-aside file FIRST, and let go of
        // before the return. Asked of the output's own name first, a sweep whose look at that name
        // failed went on to defer a verdict on a file that is not there — its span pinned, the store
        // Degraded for an output "served by nobody" — and every later sweep returned here without
        // undoing either, until a restart. The manifest goes when the set-aside file does: see the
        // Absent case.
        //
        // The same while the output's old file is kept as a copy (.seg.migrated), and whatever stands
        // under the output's own name: once the migration has written the output again, the file there
        // is this build's, served like any segment, and the manifest is still the old files' — a return
        // to the release that wrote them, with the copies renamed back, needs it to tell that merge's
        // sources from its output. It goes with the last of the two (see the Absent case).
        if (Look(output + OldFormatMark) == Presence.There || Look(output + MigratedMark) == Presence.There)
        {
            LetGoOfMergeOutput(output);
            return;
        }

        _undecidedMergeOutputs.TryAdd(output, SpanOfMergeOutputName(output));

        // A verdict not to serve the output holds. The manifest RecoverTornMerge emptied when it could
        // not move the output aside — torn, or a newer format rolled back — is never decided by a read
        // again: a holder that lets nothing read the file answers any read with a failure that says
        // nothing about the bytes. Recorded with what it costs already counted (and the list set
        // aside), so the sources it listed are free to merge. An output that cannot be looked at goes on
        // to ReadMergeOutput, whose look then defers the verdict (round-6 review R5-M6).
        if (Look(output) == Presence.There && new FileInfo(manifest).Length == 0)
        {
            LetGoOfMergeOutput(output);
            RecoverTornMerge(manifest, output, SetAsideReason.EarlierVerdict);
            return;
        }

        switch (ReadMergeOutput(output, out var proved, out var unreadable))
        {
            case MergeOutputState.Absent:
                // Never committed (or gone since): the sources are the only copy, free to merge.
                LetGoOfMergeOutput(output);
                // Unless it is absent under its own name because a start set it aside as .seg.old
                // (see the top): then the manifest is that file's, and goes only once the file
                // system says there is no such file. Asked again here, at the verdict: the looks
                // above and this one are different moments, and a look that failed then — or one
                // that fails now — is not an absence.
                if (Look(output + OldFormatMark) != Presence.Gone || Look(output + MigratedMark) != Presence.Gone) return;
                _deleteMergeManifest(manifest);
                _outputsWithKeptManifest.TryRemove(output, out _);
                ForgetMergeOutputWarnings(output);
                return;
            case MergeOutputState.Torn:
                RecoverTornMerge(manifest, output, SetAsideReason.Torn);
                LetGoOfMergeOutput(output);
                return;
            case MergeOutputState.Unknown:
                DeferMergeVerdict(manifest, output, unreadable!, newer: false);
                return;
            case MergeOutputState.Older:
                // A MERGE OF THE BUILD BEFORE — the upgrade's case: a manifest stays behind a merge
                // whenever a source could not be unlinked at once, not only after a crash. Its output
                // is in a format this build does not read, so nothing of the merge is served here, by
                // the output or by a source, and nothing here can judge the output whole. All of it is
                // left exactly as it is, the manifest included: the catalog scan sets the files aside
                // as .seg.old, and a return to the build that wrote them, with the files renamed back,
                // meets this manifest and finishes the merge as it would have. Called torn — which is
                // what the refusal's type says — the output went to .seg.corrupt, which a rollback
                // does not bring back and retention never removes, and the manifest was deleted:
                // renamed back by hand, the output was then served beside the sources still on disk.
                // No pin: nothing in its span is this build's to merge.
                LetGoOfMergeOutput(output);
                if (FirstMergeOutputWarning("older", output))
                    _logger.LogInformation(
                        "Merge recovery: the output {File} of a merge the earlier release left unfinished is in an " +
                        "older segment format, which this build does not read — the merge is left as it is, manifest " +
                        "included, for that release; the manifest goes when the output does",
                        Path.GetFileName(output));
                return;
            case MergeOutputState.Newer:
                // A file in a format this release cannot read (#119): written by a newer release and met
                // after a rollback to this one, or a version field a bit flip pushed past the newest.
                // While every source is still on disk the merge can be rolled back whole, and is: the
                // sources stay in service, the output goes aside. With one already unlinked, the merge
                // did commit and that source's events live only in this output, which a release that
                // reads it can still commit: it waits, kept.
                if (EveryListedSourceOnDisk(manifest, output))
                {
                    _logger.LogWarning(unreadable,
                        "Merge recovery: the output {File} of an interrupted merge is in a segment format newer than " +
                        "this release reads, and every source it lists is still on disk — the merge is rolled back: the " +
                        "sources stay in service and the output is set aside as .corrupt", Path.GetFileName(output));
                    RecoverTornMerge(manifest, output, SetAsideReason.NewerRolledBack);
                    LetGoOfMergeOutput(output);
                }
                else DeferMergeVerdict(manifest, output, unreadable!, newer: true);
                return;
        }
        // Whole. The pin stays until every source is out of the catalog, below.

        // Out of the planner until this manifest goes, from before it is even read: one this
        // sweep fails to finish keeps its output out too (see _outputsWithKeptManifest).
        _outputsWithKeptManifest.TryAdd(output, 0);

        var sources = new List<string>();
        foreach (var name in _readMergeManifest(manifest))
        {
            // One plain *.seg file name a line, and never the output's, is all a merge writes here.
            // Anything else names nothing this sweep may unlink: a blank line, parked, would retry
            // unlinking the directory itself for the life of the process.
            if (!IsListedSourceName(name)) continue;
            string path = Path.Combine(_segDir, name);
            if (!string.Equals(path, output, StringComparison.OrdinalIgnoreCase)) sources.Add(path);
        }

        var keys    = new SegmentKey[sources.Count];
        var unlink  = new string?[sources.Count];   // what this sweep parks; what settling leaves was not unlinked
        var guarded = new bool[sources.Count];
        var foreign = new bool[sources.Count];      // a different segment at a listed path: not this manifest's
        var span    = SpanOfMergeOutputName(output);
        for (int i = 0; i < keys.Length; i++) keys[i] = KeyOfSegmentFileName(sources[i]);

        // A listed file on disk that the catalog does not name — every one, at a start, whose sweep
        // runs before its scan — is tested by its own header, as a named one is by its entry below:
        // a different segment registered under a merged replica's key in an earlier run was otherwise
        // unlinked by the next start. Read before the locks, which an import waits on; a file the
        // catalog names by the time they are taken is tested by its entry instead.
        var outsideOnDisk = new bool[sources.Count];
        for (int i = 0; i < sources.Count; i++)
        {
            if (_pendingSegmentDeletes.ContainsKey(sources[i])) continue;
            if (_segments.TryGetValue(keys[i], out var named0)
                && string.Equals(named0.FilePath, sources[i], StringComparison.OrdinalIgnoreCase)) continue;
            outsideOnDisk[i] = ListedFileOutsideSpan(sources[i], span);
        }

        SegmentInfo? displaced = null;
        bool         committed = false;
        lock (_importLock)
        lock (_scanDeleteGate)
        {
            List<(int Index, SegmentInfo Entry)>? named = null;
            for (int i = 0; i < unlink.Length; i++)
            {
                // The catalog first, then the park: a replica its peer pushed again while the merge's
                // unlink of it was parked is named at the parked path. Skipped as parked, it stayed in
                // service, the park's retry let it go for being named again, and the next merge took
                // it into a second output.
                bool parked = _pendingSegmentDeletes.ContainsKey(sources[i]);
                if (_segments.TryGetValue(keys[i], out var entry)
                    && string.Equals(entry.FilePath, sources[i], StringComparison.OrdinalIgnoreCase))
                {
                    // Not the segment the merge read: every source it took lies inside the span its
                    // output's name carries, built from theirs. A merge that takes a replica frees its
                    // key, and a peer reinstalled with the same NodeId (its segment ids restarted) or a
                    // second node configured with one can push a different segment under it. That one
                    // stays in service, and the manifest no longer waits for it (see
                    // RecoverInterruptedMerges).
                    if (entry.MinTimestampTicks < span.Min || entry.MaxTimestampTicks > span.Max)
                    {
                        foreign[i] = true;
                        continue;
                    }
                    // In the catalog beside its output: a catalog scan registered it because no sweep
                    // before it could settle this manifest, or its peer pushed a replica again. Either
                    // way its events are the output's, and it is taken out as a commit takes out its
                    // sources, entry first (see RecoverInterruptedMerges). One still parked stays its
                    // park's to unlink, once no entry names it.
                    (named ??= []).Add((i, entry));
                }
                else if (outsideOnDisk[i])
                {
                    foreign[i] = true;
                    continue;
                }
                if (!parked) unlink[i] = sources[i];
            }

            // An output proved here and not served, with no catalog scan running to register it: a
            // verdict that waited (see DeferMergeVerdict). It goes in as a merge's commit puts its
            // output in, with the sources' entries coming out in the same catalog generation, each
            // recorded as merged away first for a header scan running across the swap.
            if (proved is not null && _catalogScansRunning == 0)
            {
                var outKey  = SegmentKey.Of(proved);
                var remove  = new SegmentKey[named?.Count ?? 0];
                var removed = new SegmentInfo?[remove.Length];
                for (int j = 0; j < remove.Length; j++)
                {
                    remove[j] = keys[named![j].Index];
                    RecordMergedAwaySegment(remove[j], outKey);
                }
                displaced = _segments.Swap(proved, remove, removed);
                PublishMergedAwayMark();
                for (int j = 0; j < remove.Length; j++)
                {
                    if (removed[j] is { } gone) ForgetRemovedSegment(remove[j], gone.FilePath);
                    else unlink[named![j].Index] = null;   // gone some other way first: its remover's
                }
                committed = true;
            }
            else if (named is not null)
            {
                foreach (var (i, entry) in named)
                {
                    if (_segments.TryRemove(new KeyValuePair<SegmentKey, SegmentInfo>(keys[i], entry)))
                        ForgetRemovedSegment(keys[i], sources[i]);
                    else unlink[i] = null;
                }
            }
            ParkMergeSourceGuards(keys, unlink, guarded);
        }
        // The verdict carried out: every source the manifest lists is out of the catalog — taken out,
        // parked or gone; a different segment at a listed path is not one — so none of them can be
        // merged any more, and the span is let go.
        LetGoOfMergeOutput(output);
        if (committed)
        {
            if (displaced is not null && !IsTheSameSegment(displaced, proved!)) LogDisplacedLocalSegment(proved!, displaced);
            _logger.LogInformation(
                "Merge recovery: the output {File} of an interrupted merge, unread until now, is whole — committed: in " +
                "service, and the sources it lists out", Path.GetFileName(output));
        }
        LogForeignListedSegments(output, sources, foreign);
        try     { SettleMergedSources(keys, unlink, guarded); }
        finally { ReleaseUntriedMergeGuards(guarded); }

        // The manifest goes once nothing it lists is left to it: no source parked, none on disk.
        // A look, the merge's own test for the same decision — gone only as the file system says it
        // (round-6 review R5-M6): File.Exists answered false for a source it could not look at as well,
        // and the manifest went with that source still on disk, served beside the output after the next
        // start. A different segment served at a listed path is not the merge's to wait for.
        bool anyLeft = false;
        for (int i = 0; i < sources.Count && !anyLeft; i++)
            anyLeft = !foreign[i] && (_pendingSegmentDeletes.ContainsKey(sources[i]) || Look(sources[i]) != Presence.Gone);
        if (!anyLeft)
        {
            _deleteMergeManifest(manifest);
            _outputsWithKeptManifest.TryRemove(output, out _);
            ForgetMergeOutputWarnings(output);
            _logger.LogInformation("Merge recovery: completed interrupted merge for {File}", Path.GetFileName(output));
            return;
        }

        // Only for what this sweep tried: a source an earlier park still holds is that park's to report.
        int held = 0;
        foreach (var path in unlink)
            if (path is not null) held++;
        if (held != 0)
            _logger.LogInformation(
                "Merge recovery: {Count} source file(s) of {File} could not be deleted yet — kept out of the catalog and " +
                "retried; the manifest stays until they are gone",
                held, Path.GetFileName(output));
    }

    /// <summary>
    /// Whether the segment file at a listed path lies outside the time span of the merge that listed
    /// it, read from its own header: a different segment under a source's name (see
    /// <see cref="RecoverInterruptedMerge"/>). False when there is no span to test against, and when
    /// the file is gone or cannot be read — a torn source still goes as a source did.
    /// </summary>
    private static bool ListedFileOutsideSpan(string path, (long Min, long Max) span)
    {
        if (span == (long.MinValue, long.MaxValue) || !File.Exists(path)) return false;
        try
        {
            using var reader = SegmentReader.Open(path);
            return reader.Info.MinTimestampTicks < span.Min || reader.Info.MaxTimestampTicks > span.Max;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Says, once per output and at Error, which listed paths hold a segment the merge never read
    /// (see <see cref="RecoverInterruptedMerge"/>): two segments were written under
    /// one node id and segment id, the deployment error <see cref="LogDisplacedLocalSegment"/> names
    /// for an import. A duplicate NodeId writing inside the merge's own time span is not told apart
    /// here: that would take each source's header fields in the manifest.
    /// </summary>
    private void LogForeignListedSegments(string output, List<string> sources, bool[] foreign)
    {
        List<string>? names = null;
        for (int i = 0; i < foreign.Length; i++)
            if (foreign[i]) (names ??= []).Add(Path.GetFileName(sources[i]));
        if (names is null || !FirstMergeOutputWarning("foreign", output)) return;
        _logger.LogError(
            "Merge recovery: the manifest of {Output} lists {Files}, and a different segment is there under that " +
            "name — its time span lies outside the one the merge read. Two segments were written under one node id " +
            "and segment id: a node reinstalled with its NodeId and its segment ids restarted, or two nodes " +
            "configured with one NodeId. It is left in service, and the manifest no longer waits for it",
            Path.GetFileName(output), string.Join(", ", names));
    }

    /// <summary>What a sweep finds at a manifest's output name (<see cref="ReadMergeOutput"/>).</summary>
    private enum MergeOutputState : byte { Absent, Whole, Torn, Unknown, Newer, Older }

    /// <summary>
    /// Whether a manifest's merge committed (see <see cref="RecoverInterruptedMerges"/>): its output
    /// is absent, whole, torn, or not known — read by nobody yet.
    ///
    /// <para>Proved by reading (<see cref="ProveWholeMergeOutput"/>) unless the catalog serves the
    /// output, or served it until a delete parked its path: then this process's own commit wrote
    /// and checked it, or the sweep that let a scan register it proved it. An output no catalog serves
    /// is proved by every sweep that meets it: at a start every one, at a pass one whose verdict
    /// waits. <paramref name="proved"/> is its entry when proved here, for the commit to put in.</para>
    ///
    /// <para>One that cannot be read for a reason that is not its bytes — a scanner or a backup agent
    /// holding it without sharing — is <see cref="MergeOutputState.Unknown"/>, never whole. It used
    /// to be taken as committed, the rename being the proof of a whole file; but this proof exists
    /// because a restored backup or a lost write tears the file after the rename, and an output
    /// nobody has read may be that one. Taken as committed, every source was unlinked against it:
    /// 0 of 600 events served when it was torn, at a start and at a pass alike.</para>
    ///
    /// <para>One in a segment format newer than this release reads (#119's
    /// <see cref="NewerSegmentFormatException"/>) is <see cref="MergeOutputState.Newer"/>: written
    /// by a newer release and met after a rollback to this one, or a version field a bit flip
    /// pushed past the newest. It went down the same "taken as committed" road.
    /// <see cref="RecoverInterruptedMerge"/> rolls such a merge back while every source is on disk,
    /// and otherwise keeps the output waiting for a release that reads it.</para>
    ///
    /// <para>One in a segment format OLDER than this build reads is
    /// <see cref="MergeOutputState.Older"/>: a merge the release before the upgrade had not
    /// finished. Its refusal is of the type torn bytes give, and it was called torn.
    /// <see cref="RecoverInterruptedMerge"/> leaves such a merge as it is, manifest included.</para>
    /// </summary>
    private MergeOutputState ReadMergeOutput(string output, out SegmentInfo? proved, out Exception? unreadable)
    {
        proved     = null;
        unreadable = null;
        // Absent only as the file system says it (round-6 review R5-M6): File.Exists answered false for an
        // output it could not look at as well, and Absent lets the sources go free and deletes the
        // manifest — the output, still on disk and whole, then served beside its own sources after the
        // next start. One that cannot be looked at waits for its verdict, as one that cannot be read does.
        switch (Look(output))
        {
            case Presence.Gone:
                return MergeOutputState.Absent;
            case Presence.Unknown:
                unreadable = new IOException($"The merge output {output} could not be looked at");
                return MergeOutputState.Unknown;
        }
        if ((_segments.TryGetValue(KeyOfSegmentFileName(output), out var entry)
             && string.Equals(entry.FilePath, output, StringComparison.OrdinalIgnoreCase))
            || _pendingSegmentDeletes.ContainsKey(output))
            return MergeOutputState.Whole;
        try
        {
            proved = _proveMergeOutput(output);
            return MergeOutputState.Whole;
        }
        catch (Exception ex) when (SegmentReader.RefusedAsOlderFormat(ex, out _))
        {
            // Before the arm below, which this refusal's type would take: whole or not, it is not
            // this build's to say (see RecoverInterruptedMerge).
            unreadable = ex;
            return MergeOutputState.Older;
        }
        catch (Exception ex) when (FileBounds.DescribesContent(ex))
        {
            _logger.LogWarning(ex,
                "Merge recovery: the output {File} of an interrupted merge is not a whole segment — it is quarantined, " +
                "and the sources it lists that are still on disk stay in service",
                Path.GetFileName(output));
            return MergeOutputState.Torn;
        }
        catch (FileNotFoundException) { return MergeOutputState.Absent; }   // gone since the probe above
        catch (NewerSegmentFormatException ex)
        {
            unreadable = ex;
            return MergeOutputState.Newer;
        }
        catch (Exception ex)
        {
            unreadable = ex;
            return MergeOutputState.Unknown;
        }
    }

    /// <summary>Whether every source <paramref name="manifest"/> lists is still on disk (see <see cref="IsListedSourceName"/>).</summary>
    private bool EveryListedSourceOnDisk(string manifest, string output)
    {
        foreach (var name in _readMergeManifest(manifest))
        {
            if (!IsListedSourceName(name)) continue;
            string path = Path.Combine(_segDir, name);
            if (!string.Equals(path, output, StringComparison.OrdinalIgnoreCase) && !File.Exists(path)) return false;
        }
        return true;
    }

    /// <summary>
    /// Merge outputs whose manifest no sweep has finished, by path, with the time span their file
    /// names carry (<c>{node}-{id}-{minTs}-{maxTs}.seg</c>, every source inside it): one no sweep has
    /// been able to read, or one a sweep threw on (see <see cref="RecoverInterruptedMerge"/>). While
    /// one is here, <see cref="SelectMergeBatch"/> takes no segment overlapping that span: a source
    /// merged before the verdict is carried out would put its events in a new output, and the
    /// verdict would then serve them a second time or call them lost. Written by the sweeps, under
    /// the merge gate or before it opens; concurrent for the same reason as
    /// <see cref="_outputsWithKeptManifest"/>.
    /// </summary>
    private readonly ConcurrentDictionary<string, (long Min, long Max)> _undecidedMergeOutputs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Waiting merge outputs that hold the only copy of some events: nobody could read the output
    /// for a reason that is not its bytes, and the merge had committed and unlinked some of the
    /// sources it lists before it was interrupted (L1's "served by nobody"). While one is here the
    /// store is <see cref="QueryAvailability.Degraded"/> (<see cref="Availability"/>), as after a scan
    /// that left a segment unread for such a reason — the same short catalog, which the scan never
    /// sees because the sweep records the output as deleted for it. Not for an output in a newer
    /// format, kept for a release that reads it: what the disk holds for this build (#119's rule).
    /// Added by the sweep that defers the verdict, at a start before the scan's task completes, and
    /// taken out with the pin when the verdict is carried out (<see cref="LetGoOfMergeOutput"/>).
    /// <see cref="_unservedMergeOutputCount"/> is what <see cref="Availability"/> reads.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _unservedMergeOutputs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The size of <see cref="_unservedMergeOutputs"/>, for <see cref="Availability"/>'s lock-free read.</summary>
    private int _unservedMergeOutputCount;

    /// <summary>Lets go of a merge output whose verdict is carried out: its pin, and its mark as unserved.</summary>
    private void LetGoOfMergeOutput(string output)
    {
        _undecidedMergeOutputs.TryRemove(output, out _);
        if (_unservedMergeOutputs.TryRemove(output, out _)) Interlocked.Decrement(ref _unservedMergeOutputCount);
    }

    /// <summary>
    /// Reads a merge manifest for the recovery sweep: File.ReadAllLines, except in a test that swaps
    /// in the refusal of a holder that shares nothing, which only Windows' share modes produce on
    /// disk. With <see cref="_deleteMergeManifest"/> and <see cref="_proveMergeOutput"/>, it lets
    /// the roads a holder opens run on every platform. Costs production one field read.
    /// </summary>
    internal Func<string, string[]> _readMergeManifest = File.ReadAllLines;

    /// <summary>Deletes a merge manifest the recovery sweep is done with: File.Delete, or a test's refusal.</summary>
    internal Action<string> _deleteMergeManifest = File.Delete;

    /// <summary>
    /// Proves an unserved merge output whole for the recovery sweep (<see cref="ProveWholeMergeOutput"/>),
    /// or, in a test, refuses as a holder that shares nothing does: the road to a verdict that waits.
    /// </summary>
    internal Func<string, SegmentInfo> _proveMergeOutput = ProveWholeMergeOutput;

    /// <summary>
    /// The verdict on an output no sweep could read waits for one that can. Until then, the output
    /// is kept out of this run's catalog, recorded for a running scan as a delete is. The sources
    /// it lists that are on disk stay in service, out of the merge planner's way (the sweep's pin
    /// on the span stays, see <see cref="_undecidedMergeOutputs"/>), and the manifest stays as it
    /// is. The next pass proves the output again: whole, it is committed there; torn, it is
    /// quarantined. A start decides it the same way from the start. <paramref name="newer"/>: the
    /// output is in a format this release does not read, so only a release that does can decide it.
    ///
    /// <para>Said once at Warning, with what the wait costs: the events of a listed source already
    /// gone (the merge committed and unlinked it before it was interrupted) exist only in this output,
    /// and nobody serves them until it is committed. Unless the output is in a newer format, the store
    /// is Degraded meanwhile (<see cref="_unservedMergeOutputs"/>).</para>
    /// </summary>
    private void DeferMergeVerdict(string manifest, string output, Exception unreadable, bool newer)
    {
        lock (_scanDeleteGate) _deletedDuringCatalogScan?.Add(output);
        if (!FirstMergeOutputWarning("wait", output))
        {
            _logger.LogDebug(unreadable, "Merge recovery: the output {File} still waits for its verdict", Path.GetFileName(output));
            return;
        }

        string until = newer ? "a release that reads its format commits the merge" : "a sweep can read it";
        var (listed, missing) = CountListedSources(manifest, output);
        if (missing > 0 && !newer && _unservedMergeOutputs.TryAdd(output, 0))
            Interlocked.Increment(ref _unservedMergeOutputCount);   // Degraded until it is committed
        if (missing > 0)
            _logger.LogWarning(unreadable,
                "Merge recovery: the output {File} of an interrupted merge cannot be read here; it stays out of service " +
                "until {Until}. {Missing} of the {Listed} sources it lists are already gone, and their events are served " +
                "by nobody until then; the other sources stay in service", Path.GetFileName(output), until, missing, listed);
        else
            _logger.LogWarning(unreadable,
                "Merge recovery: the output {File} of an interrupted merge cannot be read here; it stays out of service, " +
                "and the sources it lists that are on disk stay in, until {Until}", Path.GetFileName(output), until);
    }

    /// <summary>
    /// How many sources a manifest lists and how many of those are not on disk, for a log line;
    /// (0, 0) when it cannot be read.
    /// </summary>
    private (int Listed, int Missing) CountListedSources(string manifest, string output)
    {
        try
        {
            int listed = 0, missing = 0;
            foreach (var name in _readMergeManifest(manifest))
            {
                if (!IsListedSourceName(name)) continue;
                string path = Path.Combine(_segDir, name);
                if (string.Equals(path, output, StringComparison.OrdinalIgnoreCase)) continue;
                listed++;
                if (!File.Exists(path)) missing++;
            }
            return (listed, missing);
        }
        catch (Exception) { return (0, 0); }   // said without the count
    }

    /// <summary>
    /// What a sweep has said at Warning or Error about a merge output, by kind and path: that its
    /// verdict waits, that it is torn and cannot be set aside, that a listed path serves a different
    /// segment. A held file is met by every pass while it is
    /// held, and the same Warning from each was noise; the repeats go to Debug. The pin used to tell
    /// the first sweep from the rest, being added only by it; every sweep that meets a manifest pins
    /// its span now. Cleared for an output when its manifest goes.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _mergeOutputWarnings = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True the first time <paramref name="kind"/> is said about <paramref name="output"/> (see <see cref="_mergeOutputWarnings"/>).</summary>
    private bool FirstMergeOutputWarning(string kind, string output) => _mergeOutputWarnings.TryAdd(kind + "|" + output, 0);

    /// <summary>Lets <see cref="_mergeOutputWarnings"/> say again about an output whose manifest has gone.</summary>
    private void ForgetMergeOutputWarnings(string output)
    {
        _mergeOutputWarnings.TryRemove("wait|" + output, out _);
        _mergeOutputWarnings.TryRemove("torn|" + output, out _);
        _mergeOutputWarnings.TryRemove("foreign|" + output, out _);
        _mergeOutputWarnings.TryRemove("older|" + output, out _);
    }

    /// <summary>
    /// The time span a merge output's NAME carries, <c>{node}-{id}-{minTs}-{maxTs}.seg</c>, which
    /// holds every source the merge took; all of time for a name of another shape.
    /// </summary>
    private static (long Min, long Max) SpanOfMergeOutputName(string path)
    {
        ReadOnlySpan<char> stem  = Path.GetFileNameWithoutExtension(path.AsSpan());
        Span<Range>        parts = stackalloc Range[5];
        if (stem.Split(parts, '-') == 4
            && long.TryParse(stem[parts[2]], System.Globalization.NumberStyles.None,
                             System.Globalization.CultureInfo.InvariantCulture, out long min)
            && long.TryParse(stem[parts[3]], System.Globalization.NumberStyles.None,
                             System.Globalization.CultureInfo.InvariantCulture, out long max))
            return (min, max);
        return (long.MinValue, long.MaxValue);
    }

    /// <summary>Whether <paramref name="s"/> overlaps the span of an output whose verdict is not carried out yet (see <see cref="_undecidedMergeOutputs"/>).</summary>
    private bool OverlapsUndecidedMergeOutput(SegmentInfo s)
    {
        foreach (var (_, span) in _undecidedMergeOutputs)
            if (s.MaxTimestampTicks >= span.Min && s.MinTimestampTicks <= span.Max) return true;
        return false;
    }

    /// <summary>
    /// A merge whose output is torn: the sources it lists that are still on disk stay in service,
    /// and the output goes aside here as the catalog scan quarantines an unreadable segment, to
    /// <c>{output}.corrupt</c>. Not left to the scan: the scan refuses only what it cannot frame, and
    /// a torn output it can frame — a block-index count read as 0, a block whose payload was lost —
    /// it registered beside the sources it had replaced, counting their events twice (every header
    /// count; every row a block still held). Recorded for a running scan first, so that one does
    /// not register it whatever fails below; when the move fails, the manifest stays, and the next
    /// sweep, which finds the output unserved, proves it again and retries the move.
    ///
    /// <para>A listed source missing from disk means the merge DID commit and had unlinked it before
    /// the output was damaged: its events now exist only in the quarantined file. That is said at
    /// Error, with how many, and the manifest is kept aside as <c>{output}.corrupt.sources</c> — a
    /// name no sweep lists — as the record of which served sources a salvage of the
    /// <c>.corrupt</c> file would duplicate. It used to be logged as "the sources stay in service"
    /// and the manifest deleted. Decided once, at the first verdict: when the move fails, the
    /// manifest is emptied after the list is set aside, and stays only to keep the output out of
    /// service, since the sources it listed are in service and later merges may take them.</para>
    ///
    /// <para>The emptied manifest is the verdict, kept: every later sweep comes straight here and
    /// only retries the move (<see cref="RecoverInterruptedMerge"/>). Proved again, the output
    /// would be read by whoever holds it last: one held without sharing failed the read, and that
    /// failure was taken for "committed" — the marker dropped, and the next start served the torn
    /// output beside what its sources had been merged into, 1 200 events for 600. A newer-format
    /// output whose merge is rolled back comes here too, and leaves the same marker, so a sweep that
    /// takes the verdict from one says only that the output is not to be served
    /// (<see cref="SetAsideReason.EarlierVerdict"/>). Whichever sweep fails the move first says why,
    /// once, at Warning; the repeats go to Debug.</para>
    /// </summary>
    private void RecoverTornMerge(string manifest, string output, SetAsideReason reason)
    {
        lock (_scanDeleteGate) _deletedDuringCatalogScan?.Add(output);

        int listed = 0, missing = 0;
        foreach (var name in _readMergeManifest(manifest))
        {
            if (!IsListedSourceName(name)) continue;
            string path = Path.Combine(_segDir, name);
            if (string.Equals(path, output, StringComparison.OrdinalIgnoreCase)) continue;
            listed++;
            if (!File.Exists(path)) missing++;
        }
        string setAside = output + ".corrupt.sources";
        if (missing != 0)
        {
            File.Copy(manifest, setAside, overwrite: true);
            _logger.LogError(
                "Merge recovery: {Missing} of {Listed} sources of the torn merge output {File} were already deleted; " +
                "their events exist only in the quarantined {Corrupt}. The sources it lists are kept in {Sources}",
                missing, listed, Path.GetFileName(output), Path.GetFileName(output) + ".corrupt", Path.GetFileName(setAside));
        }

        try { File.Move(output, output + ".corrupt", overwrite: true); }
        catch (Exception ex)
        {
            if (listed != 0) File.WriteAllBytes(manifest, []);
            // One Warning per output, with why the move failed, whichever sweep says it first.
            if (FirstMergeOutputWarning("torn", output))
                _logger.LogWarning(ex, reason switch
                {
                    SetAsideReason.Torn =>
                        "Merge recovery: the torn output {File} could not be moved aside — kept out of the catalog, and " +
                        "the manifest kept until a sweep moves it",
                    SetAsideReason.NewerRolledBack =>
                        "Merge recovery: the newer-format output {File} of the rolled-back merge could not be moved " +
                        "aside — kept out of the catalog, and the manifest kept until a sweep moves it",
                    _ =>
                        "Merge recovery: the manifest of {File} is empty — an earlier sweep decided the output is not to " +
                        "be served (torn, or a newer format rolled back) and could not set it aside; it still cannot be " +
                        "moved, so it stays out of the catalog until it can, and the sources still on disk stay in service",
                }, Path.GetFileName(output));
            else
                _logger.LogDebug(ex, "Merge recovery: the output {File} still cannot be moved aside", Path.GetFileName(output));
            return;
        }
        if (reason == SetAsideReason.EarlierVerdict)
        {
            // An emptied manifest taken as the verdict says so once, at Warning, unless this process
            // already said why it could not set the output aside.
            if (FirstMergeOutputWarning("torn", output))
                _logger.LogWarning(
                    "Merge recovery: the manifest of {File} is empty — an earlier sweep decided the output is not to be " +
                    "served (torn, or a newer format rolled back) and could not set it aside; it is set aside now as " +
                    ".corrupt, and the sources still on disk stay in service", Path.GetFileName(output));
            else
                _logger.LogInformation("Merge recovery: the output {File} is set aside now as .corrupt", Path.GetFileName(output));
        }
        _deleteMergeManifest(manifest);
        _outputsWithKeptManifest.TryRemove(output, out _);
        ForgetMergeOutputWarnings(output);
    }

    /// <summary>Why <see cref="RecoverTornMerge"/> sets a merge output aside, for what it says.</summary>
    private enum SetAsideReason : byte
    {
        /// <summary>This sweep proved it torn.</summary>
        Torn,
        /// <summary>A newer segment format, its merge rolled back while every source is on disk.</summary>
        NewerRolledBack,
        /// <summary>An emptied manifest: either of the two, decided by an earlier sweep that could not move it.</summary>
        EarlierVerdict,
    }

    /// <summary>
    /// Reads a merge output for <see cref="ReadMergeOutput"/>: opened as the catalog scan
    /// opens it (header, footer, block index, every block frame), then every row of every block
    /// decoded as a merge reads its sources, and the rows counted against the event count its
    /// header claims. Throws <see cref="InvalidDataException"/> when the two disagree; returns the
    /// entry the scan would register for it.
    ///
    /// <para>The open alone proves framing, not content. A block whose bytes were lost still frames,
    /// and was taken for a whole output: every source was unlinked against a file that cannot serve
    /// their events. The decode costs one read of the whole file, paid only for an output no catalog
    /// serves: a manifest that survived to a start (normally none).</para>
    /// </summary>
    private static SegmentInfo ProveWholeMergeOutput(string output)
    {
        var  reader   = SegmentReader.Open(output, computeUncompressedBytes: true);
        var  info     = reader.Info;
        long rows     = 0;
        using (var cursor = new SegmentEventCursor(reader, new Utf8StringTable()))
        {
            while (cursor.MoveNext())
            {
                _ = cursor.Current;   // every column of the row, as a merge or a query reads it
                rows++;
            }
        }
        if (rows != info.EventCount)
            throw new InvalidDataException(
                $"Segment {output} holds {rows} events in its blocks, but its header says {info.EventCount}");
        return info;
    }

    /// <summary>
    /// A manifest line that can name a source: a plain <c>*.seg</c> file name. A line that cannot —
    /// one a torn or hand-edited manifest holds — would otherwise be parked, fail its unlink on
    /// every retry and keep the manifest for good.
    /// </summary>
    private static bool IsListedSourceName(string name) =>
        name.Length > ".seg".Length
        && name.EndsWith(".seg", StringComparison.OrdinalIgnoreCase)
        && name.AsSpan().IndexOfAny(InvalidFileNameChars) < 0
        && string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal);

    private static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());

    /// <summary>
    /// The key a segment file's NAME carries — <c>{node}-{id}-{minTs}-{maxTs}.seg</c> as this node
    /// writes one, <c>{node}-{id}.seg</c> as a replica lands — for a source merge recovery parks with
    /// no catalog entry to take it from. It is what the park's retry checks the catalog for before
    /// its unlink (<see cref="TryCompletePendingSegmentDelete"/>), and what any registration of that
    /// path carries: a replica is pushed to the name of its key, and every other writer names its
    /// file after the key it writes. <c>default</c>, which no segment carries (ids start at 1), for
    /// a name of neither shape: only the catalog scan registers such a file, and it skips a parked
    /// path.
    /// </summary>
    private static SegmentKey KeyOfSegmentFileName(string path)
    {
        ReadOnlySpan<char> stem = Path.GetFileNameWithoutExtension(path.AsSpan());
        int dash = stem.IndexOf('-');
        if (dash > 0 && uint.TryParse(stem[..dash], System.Globalization.NumberStyles.None,
                                      System.Globalization.CultureInfo.InvariantCulture, out uint node))
        {
            var rest = stem[(dash + 1)..];
            int end  = rest.IndexOf('-');
            if (ulong.TryParse(end < 0 ? rest : rest[..end], System.Globalization.NumberStyles.None,
                               System.Globalization.CultureInfo.InvariantCulture, out ulong id))
                return new SegmentKey(new NodeId(node), new SegmentId(id));
        }
        return default;
    }
}
