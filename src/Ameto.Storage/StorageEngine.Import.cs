using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Storage;

public sealed partial class StorageEngine
{
    /// <summary>
    /// Registers a segment file received from a peer, taking ownership of it. The file is STAGED
    /// at <paramref name="stagedPath"/> and moves to <paramref name="finalPath"/> only once it
    /// has been accepted; on any other outcome nothing on disk is touched and the staged file is
    /// still the caller's to unlink. <see cref="ImportSegment(string)"/> is this same call for a
    /// file that already sits where it belongs.
    ///
    /// <para>That the move is on THIS side of the verdict is the reason for the two paths. The
    /// receiving endpoint derives the final name from the ROUTE — <c>{nodeId}-{segmentId}.seg</c>
    /// — so two peers misconfigured with one NodeId push two different segments to one path. While
    /// the endpoint moved first and asked afterwards, the second push had already overwritten the
    /// first peer's bytes before anything compared anything, and the comparison then found a path
    /// equal to itself: a re-push, refresh the entry, 204. Both senders recorded a successful
    /// push, the receiver logged nothing, and the first peer's events existed nowhere.</para>
    ///
    /// <para>Which is also why a re-push is not recognised BY its path. Under a duplicated NodeId
    /// a path says nothing about who sent it, so the file already held and the file arriving are
    /// compared as segments: the same key, at the same path, over the same time span, with the
    /// same event count and the same minimum level. A sender re-pushing its own segment matches
    /// all of that and refreshes the entry — its bytes may still differ, since a re-compression
    /// rewrites a file without changing what is in it — while a stranger's segment differs in the
    /// span or the count and is refused, the incumbent untouched in the catalog and on disk. Two
    /// distinct segments would have to agree on their first and last event to 100 ns and on how
    /// many events lie between to be taken for one, and that outcome is the overwrite this method
    /// already performs for a genuine re-push.</para>
    ///
    /// <para>Runs on a request thread, concurrently with everything: the flush swap reserving a
    /// level block, the merge planner reserving a single id, another import. The allocator update
    /// below therefore goes through <see cref="AdvanceSegmentIdFloor"/> like every other one — it
    /// used to be a bare read-compare-write on a field whose other writers hold <c>_flushLock</c>,
    /// which is not a lock this path can take.</para>
    ///
    /// <para>An imported id landing on one this node has already used is no longer a collision:
    /// the catalog is keyed by <see cref="SegmentKey"/>, so the peer's segment and the local one
    /// occupy separate slots and both stay queryable, expirable and mergeable. It used to evict
    /// the local entry — the file surviving on disk (the names cannot collide) but leaving
    /// queries, retention and the merge planner at once, since all three read the catalog rather
    /// than the directory, and a restart re-ran the same race in directory order.</para>
    ///
    /// <para>The allocator is load-bearing here rather than tidy, and in two different ways
    /// depending on whose NodeId is in the header. For a peer with its own id, raising the floor
    /// costs nothing and keeps the directory readable to a human. For a peer wearing OURS it is
    /// the verdict: <see cref="TryClaimLocalSegmentId"/> refuses an id the allocator has already
    /// handed out. The floor by itself never gave that. It is monotonic, so it cannot retract a
    /// reservation already made — <c>OpenWal</c> takes a block of six ids the moment a WAL opens
    /// and the flush publishes into that block much later, a merge takes an id and publishes
    /// after streaming towards a 512 MB target — and an import is not HANDED an id by the
    /// allocator, it arrives carrying one. So "the floor stops a local flush being handed an id
    /// an import occupies" was true only of ids handed out after the import; the reserved-but-
    /// unpublished ones were exactly the window bug #43 came back through. It also still matters
    /// for <c>SegmentFileExists</c> and the WAL block probe — both of which match
    /// <c>{localNode}-{id}-*.seg</c> — which would otherwise be looking at somebody else's
    /// file.</para>
    /// </summary>
    /// <returns>
    /// What happened to the file, so the caller that WROTE it can act: see
    /// <see cref="SegmentImportOutcome"/>.
    /// </returns>
    public SegmentImportOutcome ImportSegment(string stagedPath, string finalPath)
    {
        SegmentInfo staged;
        try
        {
            using var reader = SegmentReader.Open(stagedPath, computeUncompressedBytes: true);
            staged = reader.Info;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to import replicated segment {File}", stagedPath);
            return SegmentImportOutcome.Unreadable;
        }

        var key = SegmentKey.Of(staged);

        // Before the catalog, and outside _importLock so that the only lock ordering in this
        // method is no ordering at all.
        //
        // A segment from a peer with its own NodeId can never share a key with a local one, so
        // the floor is raised for it and nothing else: monotonic, so an import that is about to
        // be refused for some other reason can only ever move it forward, and it keeps the
        // directory readable to a human.
        //
        // Our OWN NodeId on an incoming segment is the case the key cannot separate, and there
        // the floor is not a note — it is the decision. See TryClaimLocalSegmentId: an id the
        // allocator has already handed out belongs to a local segment that is published, or to
        // one of the reserved blocks a flush, a merge or WAL recovery is about to publish into,
        // and none of those three can refuse a key. Accepting such an id put the peer's entry in
        // the catalog for exactly as long as it took the local writer to reach its own
        // publication, which is bug #43 with the sender told 204.
        bool claimed = true;
        if (staged.NodeId.Value == _options.NodeId.Value)
            claimed = TryClaimLocalSegmentId(staged.Id.Value);
        else if (IsUsableBlockId(staged.Id.Value))   // an id near the end would wrap the floor (see ReserveWalBlock)
            AdvanceSegmentIdFloor(staged.Id.Value + 1);

        bool inPlace = string.Equals(stagedPath, finalPath, StringComparison.OrdinalIgnoreCase);
        var  info    = inPlace ? staged : AtPath(staged, finalPath);

        // First segment under a key keeps it. The assignment this replaces warned about the clash
        // and then performed it anyway, which is the same eviction the key change removed, in the
        // one case the key cannot separate — two nodes carrying the same NodeId. Leaving the
        // catalog is leaving queries, retention and the merge planner at once, so the refused file
        // held disk for the life of the install, never served, never expired, never compacted.
        //
        // The lock is NOT what makes the decision safe, and the compare-and-swap below is not
        // redundant with it. _importLock is taken here, in DeleteSegmentAsync and in a merge's
        // commit, while three other writers reach this dictionary knowing nothing about it: flush
        // publication (under _frozenLock), the boot catalog scan and WAL recovery. A probe
        // followed by a store therefore decides on a value that another writer can replace in
        // between — and the
        // catalog scan is a BACKGROUND task, so a replication POST is live while it is still
        // walking the directory. The import finds the key free because the scan has not reached
        // the local {node}-{id}-{min}-{max}.seg yet; the scan then adds it; the store overwrites
        // it. That is bug #43 again — the local segment out of queries, retention and the merge
        // planner at once with its file still on disk — and silently, because the conflict branch
        // never fired and the scan's error branch had already been passed.
        //
        // So the WRITE decides: TryAdd when the key looked free, TryUpdate against the exact
        // instance that was read when it did not. Losing the exchange means somebody landed in
        // the window, and the loop re-reads and judges again rather than assuming the worst — the
        // interleaving is not always a conflict. A peer re-pushing a segment this node already
        // holds on disk, while the boot scan registers that very file, loses the exchange to an
        // entry describing the same segment, and answering 409 there would tell a healthy sender
        // that two nodes share its id.
        //
        // The lock stays, and the rename stays under it, but the rename now happens only AFTER
        // the exchange is won. It is the irreversible half of this method — overwrite: true — and
        // deciding it on the stale probe is what let a refusal arrive with the other peer's bytes
        // already destroyed. Registering first opens a window in the other direction, where the
        // entry names a path the file has not reached. For the two QUERY consumers that is
        // harmless -- QueryExecutor yields nothing for an unreadable path, and the header
        // aggregation waits for this lock on a missing file and opens it again (see
        // OpenForHeaderScan), so it neither drops the segment nor calls its count partial --
        // but retention and the merge planner act on the ENTRY, not the file:
        // retention could remove it and orphan the file the move then lands, and the planner
        // could quarantine the not-yet-arrived path until restart. Both are held off explicitly
        // instead of argued away: DeleteSegmentAsync takes this same lock, and the planner
        // quarantines only corruption, never a file that failed to open.
        SegmentInfo? refreshEntryOutsideLock = null;
        try
        {
        lock (_importLock)
        {
            while (true)
            {
                // The bool is redundant: a null value is never stored, so "absent" and "null"
                // are the same state, and one variable then carries both the answer and the
                // value the exchange below has to be made against.
                _segments.TryGetValue(key, out var existing);

                if (existing is not null && !IsTheSameSegment(existing, info))
                {
                    _logger.LogError(
                        "Refused replicated segment {File}: {Key} is already held by {Existing}, which " +
                        "carries the same node id AND the same segment id. Two nodes appear to be " +
                        "configured as NodeId {Node} — a deployment error no id space can resolve. The " +
                        "segment already being served was kept and the incoming one was NOT registered.",
                        staged.FilePath, key, existing.FilePath, info.NodeId);
                    return SegmentImportOutcome.ConflictDifferentSegment;
                }

                if (existing is not null)
                {
                    // Same segment, by the header five-tuple. The old path refreshed the bytes
                    // here with File.Move(overwrite: true) -- betting the file already being
                    // served on a heuristic its own docstring calls uncertain: the header
                    // carries no digest, and under a duplicated NodeId the path comes from the
                    // route, so five coinciding fields were licence to destroy the one copy
                    // this node serves. A re-push needs no refresh -- the entry and the bytes
                    // already held stay, the staged body is dropped, and the sender hears
                    // success, which for an idempotent push it is. If the five fields coincided
                    // on genuinely DIFFERENT segments, the incoming one is not stored and the
                    // line below is the only trace -- keeping the served file is the safe side
                    // of a bet this method cannot avoid making.
                    if (!inPlace)
                        try { File.Delete(stagedPath); }
                        catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete staged body {File}", stagedPath); }
                    _logger.LogInformation(
                        "Re-push of {Key} matched the segment already held ({File}) by its header " +
                        "fields; existing bytes kept, staged body discarded.",
                        key, existing.FilePath);
                    return SegmentImportOutcome.Registered;
                }

                // A free key is not the same thing as an available one. The claim above failed,
                // so this id is inside the span the local allocator has already handed out — the
                // entry that will occupy this key has not been written yet, or its file has been
                // written and not yet published, and either way the writer holding it cannot
                // stand down for us. Registering here would be answered 204 and then stored over.
                //
                // Below the equality test on purpose: a re-push of a segment this node has
                // already accepted fails the claim too — the first push raised the floor past it
                // — and that is ordinary traffic, so the incumbent decides it. Only a key with
                // nothing under it is refused on the claim alone.
                if (!claimed)
                {
                    _logger.LogError(
                        "Refused replicated segment {File}: {Key} names a segment id this node has " +
                        "already allocated for itself, or one past the highest it can reserve, so a local " +
                        "flush, merge or WAL replay holds it or may publish under it — and none of those can " +
                        "give a key back. Two nodes appear to be configured as NodeId {Node}. Nothing was " +
                        "registered and the body was left where it was staged.",
                        staged.FilePath, key, info.NodeId);
                    return SegmentImportOutcome.ConflictAllocatedLocally;
                }

                _beforeImportPublish?.Invoke();

                // Only a FREE key reaches this line -- both occupied outcomes returned above --
                // so the publication is a plain TryAdd. Losing it means somebody landed in the
                // window; the loop re-reads and judges again rather than assuming the worst.
                if (!_segments.TryAdd(key, info)) continue;

                break;
            }

            _afterImportPublish?.Invoke();

            if (!inPlace)
            {
                // No overwrite: a free KEY is a statement about the catalog, and the catalog is
                // still being built while the boot scan runs -- a file can sit at the final path
                // with no entry naming it yet. overwrite: true here was a bet that a free key
                // means a free path, and losing that bet destroyed a peer's bytes with the only
                // trace a Debug line whose text says nothing was lost. The move now refuses, and
                // an incumbent ON DISK is judged exactly as an incumbent in the catalog is.
                try { File.Move(stagedPath, finalPath); }
                catch (IOException) when (File.Exists(finalPath))
                {
                    SegmentInfo onDisk;
                    try
                    {
                        // No block walk here: this runs under _importLock with retention and the
                        // merge cleanup queued behind it, and the comparison below reads none of
                        // what the walk computes. The entry stored for the incumbent then carries
                        // the file size as its uncompressed size -- conservative until the next
                        // start's scan reads the honest value.
                        using var incumbent = SegmentReader.Open(finalPath);
                        onDisk = incumbent.Info;
                    }
                    catch (Exception ex)
                    {
                        // Unreadable incumbent: refuse rather than replace -- and SAY that,
                        // rather than a diagnosis this branch just failed to make. It used to
                        // return ConflictDifferentSegment here, and the endpoint then told the
                        // sender "already held by a different file... two nodes appear to be
                        // configured with NodeId {N}" -- claims nothing established, quoted at
                        // Error by the sender and marked permanent by the contract, when the
                        // real cause is local and clears with the file.
                        _segments.TryRemove(new KeyValuePair<SegmentKey, SegmentInfo>(key, info));
                        _logger.LogError(ex,
                            "Refused replicated segment {File}: the final path {Final} is occupied by a " +
                            "file that could not be read, and a push does not adjudicate that. Nothing " +
                            "was registered and the file on disk was kept.",
                            stagedPath, finalPath);
                        return SegmentImportOutcome.ConflictUnreadableIncumbent;
                    }

                    if (IsTheSameSegment(onDisk, info))
                    {
                        // A re-push landing after a restart, before the scan reached this file:
                        // the same segment already sits at the final path, so the body is
                        // dropped -- and the entry is exchanged for one describing the file that
                        // SURVIVED. The published info was built from the staged body, and this
                        // branch exists precisely because the two may differ in bytes (a
                        // re-compression), so leaving info in place kept a catalog entry whose
                        // sizes belonged to a file this same branch just deleted.
                        //
                        // onDisk was read without the block walk (this is under the import
                        // lock), so its UncompressedBytes is the file size -- an UNDERSTATED
                        // value, and understatement here is the harmful direction: the merge
                        // planner takes max(Uncompressed, Compressed) into its batch budget, so
                        // a shrunken entry lets a batch overfill. The honest value is re-read
                        // below, outside the lock, and swapped in.
                        _segments.TryUpdate(key, onDisk, info);
                        try { File.Delete(stagedPath); }
                        catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete staged body {File}", stagedPath); }
                        _logger.LogInformation(
                            "Re-push of {Key} matched the file already at {Final}; existing bytes kept, " +
                            "staged body discarded.",
                            key, finalPath);
                        refreshEntryOutsideLock = onDisk;
                        return SegmentImportOutcome.Registered;
                    }

                    _segments.TryRemove(new KeyValuePair<SegmentKey, SegmentInfo>(key, info));
                    _logger.LogError(
                        "Refused replicated segment {File}: {Key} was free in the catalog but {Final} is " +
                        "occupied by a different segment the boot scan has not reached yet. Two nodes " +
                        "appear to be configured as NodeId {Node}. The file on disk was kept and nothing " +
                        "was registered.",
                        stagedPath, key, finalPath, info.NodeId);
                    return SegmentImportOutcome.ConflictDifferentSegment;
                }
                catch
                {
                    // The entry is already published and names a file that never arrived. Nothing
                    // else would ever take it back — the catalog is not rebuilt until the next
                    // start — so a disk error here would leave a permanent entry for a path
                    // holding either nothing or the previous segment. Conditional both ways: only
                    // an entry that is still OURS is withdrawn.
                    _segments.TryRemove(new KeyValuePair<SegmentKey, SegmentInfo>(key, info));
                    throw;
                }
            }
        }

        _logger.LogInformation("Imported replicated segment {Key} ({Events} events)", key, info.EventCount);
        return SegmentImportOutcome.Registered;
        }
        finally
        {
            // The honest uncompressed size, computed off the lock: the block walk pages in a
            // slice of every block and has no business inside a section retention queues on.
            // Conditional swap -- if retention deleted the entry in between, it stays deleted.
            if (refreshEntryOutsideLock is { } placeholder)
            {
                try
                {
                    using var honest = SegmentReader.Open(placeholder.FilePath, computeUncompressedBytes: true);
                    _segments.TryUpdate(key, honest.Info, placeholder);
                }
                catch { /* the file may already be gone again; the placeholder stays conservative */ }
            }
        }
    }

    /// <summary>
    /// Registers a segment file that already sits at its final path in the segments directory.
    /// </summary>
    public SegmentImportOutcome ImportSegment(string filePath) => ImportSegment(filePath, filePath);

    /// <summary>
    /// Whether two catalog entries describe ONE segment rather than two that collided on a key.
    /// Deliberately not a byte comparison: a segment re-pushed after a re-compression is the same
    /// segment carrying different bytes, and the header holds no digest to compare instead.
    /// </summary>
    private static bool IsTheSameSegment(SegmentInfo a, SegmentInfo b) =>
        string.Equals(a.FilePath, b.FilePath, StringComparison.OrdinalIgnoreCase) &&
        a.MinTimestampTicks == b.MinTimestampTicks &&
        a.MaxTimestampTicks == b.MaxTimestampTicks &&
        a.EventCount        == b.EventCount        &&
        a.MinLevel          == b.MinLevel;

    /// <summary>
    /// Publishes a segment THIS node produced — a flush's level segment, a merged segment, a
    /// segment rebuilt by WAL recovery. The three of them are the writers into the catalog that
    /// <see cref="ImportSegment"/> cannot be: their events exist in no other file, so refusing a
    /// key is not something they are able to do, and this method always ends with the entry
    /// theirs.
    ///
    /// <para>What it does not do any more is get there in SILENCE. All three used to be a bare
    /// <c>_segments[key] = w</c>, which is why making the import decide by compare-and-swap
    /// closed bug #43 in one direction only: an import that found the key free, WON its exchange,
    /// was answered <c>Registered</c> and told its peer 204 could still have its entry stored
    /// over by any of them a moment later. The peer's <c>.seg</c> then sat in the segments
    /// directory in no catalog — never served by a query, never expired by retention, never
    /// picked by the merge planner — with a successful push recorded at the other end and not one
    /// line logged at this one. That is the whole of #43, reached through the one route the
    /// compare-and-swap does not cover, and it needed no race at all: an import into the block a
    /// live WAL had already reserved, then an ordinary flush.</para>
    ///
    /// <para><see cref="TryClaimLocalSegmentId"/> is what now stops that arrangement arising —
    /// an import may not take an id this node has already been handed. This method is the
    /// backstop for what the claim cannot see, which is the catalog scan: it runs as a background
    /// task while <see cref="ReplayOrphanedWals"/> is still publishing, so a peer file already in
    /// the directory under <c>{localNode}-{id}.seg</c> can be registered by the scan and then
    /// displaced by a recovered level segment carrying that id.</para>
    ///
    /// <para>So the displacement stays possible and stops being invisible. Which file left the
    /// catalog is the only remedy this node has for two peers wearing one NodeId — it cannot
    /// renumber either of them — so it is logged with both paths, and the file itself is left
    /// alone: its owner still holds it and can push it again once the ids are fixed.</para>
    /// </summary>
    /// <returns>The entry it displaced under the key, or null when it added one (see <see cref="UnpublishLocalSegment"/>).</returns>
    private SegmentInfo? PublishLocalSegment(SegmentInfo written)
    {
        var key = SegmentKey.Of(written);

        while (true)
        {
            if (_segments.TryAdd(key, written)) return null;

            // TryAdd lost, so somebody holds the key — read WHO, and exchange against that exact
            // reference. A plain store would decide on a value another writer can replace in
            // between, which is the defect this method exists to end rather than to repeat.
            if (!_segments.TryGetValue(key, out var existing)) continue;   // removed under us

            if (!IsTheSameSegment(existing, written))
                LogDisplacedLocalSegment(written, existing);

            if (_segments.TryUpdate(key, written, existing)) return existing;
        }
    }

    /// <summary>
    /// Takes back what <see cref="PublishLocalSegment"/> registered — the entry it displaced put back,
    /// or its own removed — while it is still the one under the key. Allocates nothing: a reference
    /// value is updated in place, and a removal unlinks a node.
    /// </summary>
    private void UnpublishLocalSegment(SegmentInfo written, SegmentInfo? displaced)
    {
        var key = SegmentKey.Of(written);
        if (displaced is not null) _segments.TryUpdate(key, displaced, written);
        else                       _segments.TryRemove(new KeyValuePair<SegmentKey, SegmentInfo>(key, written));
    }

    /// <summary>Test seam: runs as a flushed tier's segment is about to be registered; throwing from it is that registration failing.</summary>
    internal Action<SegmentInfo>? _beforeSegmentPublishForTest;

    /// <summary>
    /// Says, at Error, that registering a segment this node wrote displaced a different one under
    /// the same key (see <see cref="PublishLocalSegment"/>; a merge's commit reports the same).
    /// </summary>
    private void LogDisplacedLocalSegment(SegmentInfo written, SegmentInfo existing) =>
        // One placeholder per argument: a repeated name in a structured template is a
        // second positional slot, not a second rendering of the first.
        _logger.LogError(
            "Registering {File} under {Key} displaced {Existing}, which carries the same node id " +
            "AND the same segment id. Two nodes appear to be configured as NodeId {Node} — a " +
            "deployment error no id space can resolve. This node wrote the incoming file itself " +
            "and its events are in no other file, so it MUST be registered; the displaced one is " +
            "no longer served, expired or merged, and its bytes stay on disk until it is " +
            "re-pushed by its owner or removed.",
            written.FilePath, SegmentKey.Of(written), existing.FilePath, written.NodeId);

    /// <summary>The same segment, described at the path it is about to occupy.</summary>
    private static SegmentInfo AtPath(SegmentInfo info, string filePath) => new()
    {
        Id                = info.Id,
        NodeId            = info.NodeId,
        FilePath          = filePath,
        MinTimestampTicks = info.MinTimestampTicks,
        MaxTimestampTicks = info.MaxTimestampTicks,
        EventCount        = info.EventCount,
        MinLevel          = info.MinLevel,
        CompressedBytes   = info.CompressedBytes,
        UncompressedBytes = info.UncompressedBytes,
    };
}
