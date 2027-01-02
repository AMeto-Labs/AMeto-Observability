using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Storage;

public sealed partial class StorageEngine
{
    // ── ISegmentProvider ──────────────────────────────────────────────────────

    /// <summary>
    /// Newest MaxTs first. Off the catalog's cached sorted snapshot (see
    /// <see cref="SegmentCatalog"/>): the walk + LINQ sort + list per call used to be
    /// paid by every query and every live-tail poll for an answer that changes only
    /// when a segment is added or removed.
    /// </summary>
    public IReadOnlyList<SegmentInfo> GetSegments(DateTimeOffset? from, DateTimeOffset? to)
        => _segments.GetOverlapping(from?.UtcTicks ?? long.MinValue, to?.UtcTicks ?? long.MaxValue);

    /// <summary>
    /// Total native bytes the hot tier is charged for right now: the live segment plus
    /// any frozen segments still being drained to cold storage during a flush
    /// overlap. This is process RSS that lives outside the GC heap.
    /// </summary>
    public long HotTierAllocatedBytes
    {
        get
        {
            lock (_frozenLock)
            {
                long total = _write.Hot.CommittedBytes;
                for (int i = 0; i < _frozenHot.Count; i++)
                    total += _frozenHot[i].Tier.CommittedBytes;
                return total;
            }
        }
    }

    public IHotTierReader OpenHotTierReader()
    {
        var (current, frozen, covered) = SnapshotTiers();
        return new HotTierReaderSnapshot(current, frozen, covered, TemplatePool, this);
    }

    /// <summary>
    /// Captures the current hot tier plus any frozen-but-not-yet-released tiers, along with the
    /// set of cold segment ids those frozen tiers still cover (to avoid double counting during a
    /// flush overlap). Increments the active-reader count so a concurrent flush cannot free a
    /// captured tier's native memory while it is being scanned — callers <b>must</b> pair this
    /// with exactly one <see cref="OnReaderDisposed"/> when finished.
    /// </summary>
    private (HotTierSegment Current, HotTierSegment[] Frozen, IReadOnlySet<SegmentKey> Covered) SnapshotTiers()
    {
        HotTierSegment    current;
        HotTierSegment[]  frozen;
        IReadOnlySet<SegmentKey> covered;
        lock (_frozenLock)
        {
            // After shutdown collected the tiers it frees, a snapshot would capture memory that
            // is about to go — and its reader count would arrive after the wait that honours it.
            ObjectDisposedException.ThrowIf(_snapshotsClosed, this);

            current = _write.Hot;
            if (_frozenHot.Count == 0)
            {
                // The common case — no flush in progress — covers nothing, and every poll
                // took this branch and allocated an empty set to say so.
                frozen  = Array.Empty<HotTierSegment>();
                covered = EmptyCoveredSet.Instance;
            }
            else
            {
                frozen  = new HotTierSegment[_frozenHot.Count];
                var set = new HashSet<SegmentKey>(_frozenHot.Count * LevelSegmentSlots);
                covered = set;
                for (int i = 0; i < _frozenHot.Count; i++)
                {
                    frozen[i] = _frozenHot[i].Tier;
                    // The tier flushes to one segment per level, so every id in its
                    // reserved block is covered — otherwise a query would serve the
                    // already-registered per-level segments AND the still-frozen tier.
                    ulong first = _frozenHot[i].SegId;
                    for (int s = 0; s < LevelSegmentSlots; s++)
                        set.Add(new SegmentKey(_options.NodeId, new SegmentId(first + (ulong)s)));
                }
            }
            Interlocked.Increment(ref _activeReaders);
        }
        _afterReaderSnapshotForTest?.Invoke();
        return (current, frozen, covered);
    }

    /// <summary>
    /// Test seam: called by <see cref="SnapshotTiers"/> once a reader holds its snapshot and before
    /// it reads anything — the instant a read has begun on a store that can still close under it.
    /// Null in production.
    /// </summary>
    internal Action? _afterReaderSnapshotForTest;

    /// <summary>
    /// Near-zero-allocation log-volume aggregation: buckets <c>(bucket, service, level)</c> event
    /// counts by scanning event <b>headers</b> across the hot tier and cold-tier segments in
    /// <c>[fromUtc, toUtc]</c>, never materialising a <see cref="LogEvent"/>. Backs
    /// <c>GET /api/events/counts</c>. Bucketing parameters are supplied by the caller so the axis
    /// matches the endpoint's column-cap logic.
    ///
    /// <para>A cold segment that throws while being read is skipped rather than failing the
    /// whole aggregate, and counted in <see cref="LogVolumeCounts.SkippedSegments"/> when the
    /// catalog still serves it: when that is non-zero every total is a floor, and a caller that
    /// reports a count as a fact must say so. A segment that left the catalog while the scan ran
    /// is a race, not damage, and is never counted there. A retention delete is not counted at
    /// all, because its events are gone; a merge's source is counted in
    /// <see cref="LogVolumeCounts.MergedAwaySegments"/>, because its events are in an output this
    /// scan's snapshot does not list. See <see cref="OnHeaderSegmentUnreadable"/>.</para>
    /// </summary>
    /// <param name="totalsOnly">
    /// Opt-in shortcut for a caller that wants ONE number (the alert evaluator, which runs this
    /// every 15 s per rule over a window that can span hundreds of segments). A cold segment is
    /// immutable and its catalog <c>EventCount</c> is exact, so a segment lying entirely inside
    /// the window contributes that count with no mmap and no LZ4 decode at all — for a 24 h
    /// window only the two boundary segments and the hot tier are still read. In exchange
    /// <see cref="LogVolumeCounts.Services"/> and <see cref="LogVolumeCounts.Levels"/> stop
    /// summing to <see cref="LogVolumeCounts.Total"/>, which is why it is off by default and
    /// ignored whenever a <paramref name="serviceFilter"/> is set — the catalog cannot say how
    /// many of a segment's events belong to one service, so the shortcut would over-count.
    /// </param>
    public async ValueTask<LogVolumeCounts> AggregateLogVolumeAsync(
        DateTimeOffset fromUtc, DateTimeOffset toUtc,
        long minBucket, int bucketSeconds, int nBuckets,
        string? serviceFilter, CancellationToken ct = default, bool totalsOnly = false)
    {
        long fromTicks = fromUtc.UtcTicks;
        long toTicks   = toUtc.UtcTicks;

        // Taken BEFORE the segment snapshot below, so a merge that removes a segment the snapshot
        // lists has recorded it above this mark; MayHaveBeenMergedAway relies on that when the
        // record has had to evict.
        long mergedAwayMark = Interlocked.Read(ref _mergedAwayMark);

        var agg = new LogVolumeAggregator(
            fromTicks, toTicks, minBucket, bucketSeconds, nBuckets, serviceFilter, TemplatePool);

        // Hold a reader snapshot for the whole scan so frozen tiers stay mapped.
        var (current, frozen, covered) = SnapshotTiers();
        try
        {
            // Hot tier: direct header walk (frozen tiers hold the older events, current the newest).
            for (int i = 0; i < frozen.Length; i++)
                frozen[i].AggregateInto(agg, fromTicks, toTicks);
            current.AggregateInto(agg, fromTicks, toTicks);

            // Cold tier: segments overlapping the window, minus those still covered by frozen hot
            // tiers. CPU-bound (mmap reads + LZ4 decode), so it runs on the thread pool and IN
            // PARALLEL across segments — serially, a wide dashboard window over hundreds of
            // segments was the whole latency of /api/events/counts. Each worker feeds its OWN
            // aggregator (the per-event path stays lock-free) and folds it into the shared one
            // once, at worker exit. Bounded below the prefilter's parallelism: this backs a
            // 10-second dashboard poll and must not saturate the box.
            var segInfos = GetSegments(fromUtc, toUtc);
            if (segInfos.Count > 0)
            {
                // A segment that holds events past their service's term, or events a deletion by a
                // filter has hidden (the pass that removes them has not written the file again yet),
                // is counted row by row, behind its veil: its catalog count and its summary both
                // count what is no longer to be shown.
                var veils = VeilsOf(segInfos);
                string? svcFilter = serviceFilter;
                // Whole-segment counting is only sound when nothing per-service or per-level is
                // read back out — see the totalsOnly parameter. With a service filter the
                // catalog cannot answer at all, so the shortcut turns itself off.
                bool wholeSegments = totalsOnly && svcFilter is null;
                // A segment wholly inside the window is answered from its counts summary when the
                // grid's buckets are whole 15-minute slots — every Statistics preset's are: first
                // from counts.db, at the coarsest resolution the grid allows, in one pass before
                // the workers start; then, for a segment the store has no row for, from its file's
                // own section; and one that has neither is scanned once and its summary stored.
                // Other grids (the aggregate road's one-second axis, an alert's own window) never
                // read a summary, so they never pay for building one.
                bool summaryGrid = _countSummaries && SegmentCountsSummary.Answers(bucketSeconds);
                // A summary is BUILT only for a store that can keep it. Without one — none opened,
                // or one whose last write failed — a file's section is still added straight from
                // its bytes, and a segment without one is scanned plainly: building and dropping
                // a summary per segment per request is work nothing keeps.
                bool canStore = summaryGrid && _countsStore is { Writable: true };
                SegmentCountsStore.Lookup[]? stored = null;
                if (summaryGrid && !wholeSegments && _countsStore is { } store)
                {
                    int resolution = SegmentCountsSummary.ResolutionFor(bucketSeconds);
                    stored = new SegmentCountsStore.Lookup[segInfos.Count];
                    for (int i = 0; i < segInfos.Count; i++)
                    {
                        var info = segInfos[i];
                        if (veils?[i] is not null) continue;
                        if (covered.Contains(SegmentKey.Of(info))) continue;
                        if (info.MinTimestampTicks < fromTicks || info.MaxTimestampTicks > toTicks) continue;
                        ct.ThrowIfCancellationRequested();
                        stored[i] = store.TryAddTo(info, resolution, agg, bucketSeconds);
                    }
                }
                // The snapshot's keys as a set, built only if a worker meets a merged-away source
                // (see SnapshotLists). Declared beside the other captured locals so it shares
                // their closure rather than adding one.
                HashSet<SegmentKey>? snapshotKeys = null;
                await Task.Run(() =>
                {
                    int degree = Math.Clamp(ProcessLimits.ProcessorCount / 2, 2, 8);
                    Parallel.For(
                        0, segInfos.Count,
                        new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = ct },
                        localInit: () => new LogVolumeAggregator(
                            fromTicks, toTicks, minBucket, bucketSeconds, nBuckets, svcFilter, TemplatePool),
                        body: (index, _, local) =>
                        {
                            var found = stored?[index] ?? SegmentCountsStore.Lookup.Missing;
                            if (found == SegmentCountsStore.Lookup.Added) return local;
                            var info = segInfos[index];
                            if (covered.Contains(SegmentKey.Of(info))) return local;
                            if (info.MaxTimestampTicks < fromTicks || info.MinTimestampTicks > toTicks) return local;
                            bool inside = info.MinTimestampTicks >= fromTicks && info.MaxTimestampTicks <= toTicks;
                            var  veil   = veils?[index];

                            // Entirely inside the window: every event in it is in the answer, and
                            // the catalog already knows how many there are. No mmap, no block
                            // index read, no LZ4 decode — the whole cost of this segment is one
                            // comparison. Boundary segments still have to be decoded, because
                            // only the headers say which of their events fall in the window.
                            if (wholeSegments && inside && veil is null)
                            {
                                local.AddWholeSegment(info.EventCount);
                                return local;
                            }

                            // Entirely inside, with no row in the store: the file's own section,
                            // three small reads, and the row written for next time.
                            bool summarise = veil is null && inside && summaryGrid && found != SegmentCountsStore.Lookup.Unsummarisable;
                            if (summarise && TryCountFromFileSection(info, local, bucketSeconds, canStore))
                                return local;

                            try
                            {
                                _beforeHeaderSegmentOpen?.Invoke(info);
                                using var reader = OpenForHeaderScan(info);
                                // Here an inside segment on a slot grid has no summary anywhere: one
                                // written before summaries existed. Its scan yields one, stored.
                                if (veil is ServiceTermVeil ofTerms)
                                    reader.AggregateHeaders(local, fromTicks, toTicks, ofTerms);
                                else if (veil is not null)
                                    AggregateBehindVeil(reader, local, fromTicks, toTicks, veil);
                                else if (summarise && canStore)
                                    AggregateAndSummarise(reader, info, local, fromTicks, toTicks);
                                else
                                    reader.AggregateHeaders(local, fromTicks, toTicks);
                            }
                            catch (Exception ex)
                            {
                                // Never lose the whole aggregate over one bad/racing segment file —
                                // but never HIDE a bad one either. Whatever the segment yielded
                                // before the throw stays in; it is real data.
                                OnHeaderSegmentUnreadable(ex, info, local, mergedAwayMark, segInfos, ref snapshotKeys);
                            }
                            return local;
                        },
                        localFinally: local => { lock (agg) agg.MergeFrom(local); });
                }, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            OnReaderDisposed();
        }

        return agg.Build();
    }

    /// <summary>
    /// Opens a cold segment for the header scan, waiting out an import that has published the
    /// entry but not yet landed its file.
    ///
    /// <para><see cref="ImportSegment(string, string)"/> publishes the catalog entry BEFORE its
    /// <c>File.Move</c> (see the comment there for why that order), and holds <c>_importLock</c>
    /// across both. A scan whose snapshot caught the entry in that window finds no file. Waiting
    /// for the lock waits the rename out, and one more open then reads the segment that was
    /// always going to be there. If that open fails too, the caller decides what it means: the
    /// import may have withdrawn its entry, or a delete (which takes the same lock) may have
    /// removed it in the meantime.</para>
    ///
    /// <para>Only a missing file waits. A torn file is not something an import can be in the
    /// middle of fixing, and every other caller that removes a file removes its entry first.</para>
    /// </summary>
    private SegmentReader OpenForHeaderScan(SegmentInfo info)
    {
        try { return SegmentReader.Open(info.FilePath); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            lock (_importLock) { }   // wait out an import between its publish and its move
            return SegmentReader.Open(info.FilePath);
        }
    }

    /// <summary>
    /// Sorts a failed header read into a race or a real unreadable segment, and the race into
    /// the two kinds that mean opposite things for the count.
    ///
    /// <para><b>A race</b>: the catalog no longer holds this segment under its key and path. The
    /// scan works from a snapshot, and a merge swaps its output in for its sources and then
    /// deletes them, and retention deletes expired ones, while a poll is still walking that
    /// snapshot. Nothing is damaged, so neither kind is a skip and neither warns: counting every
    /// race as a skip made every merge that overlapped a histogram poll warn about a corruption
    /// that did not exist, and the once-per-key warning could not help, since each merge removes
    /// new keys.</para>
    ///
    /// <para>But the kinds differ in where the events went. <b>Retention</b> removed them from the
    /// store: leaving them out is the right answer, so the race is only logged at Debug.
    /// <b>A merge</b> moved them into its output. When this snapshot does not list that output
    /// the total is low; it is counted in <see cref="LogVolumeCounts.MergedAwaySegments"/> for a
    /// caller that presents the total as a fact to call it a floor. Silencing that case too made
    /// <c>select count(*)</c> over a wide window report a low number as complete whenever a merge
    /// landed under it. Were the snapshot to list the output as well, the scan would read the
    /// events there, and the race would be as silent as retention's; the merge's single-step swap
    /// (<see cref="CommitMerge"/>) means a snapshot never lists both.</para>
    ///
    /// <para>Told apart, rather than answered by scanning the window again with a fresh snapshot.
    /// A rescan doubles the decode cost of exactly the wide windows a merge is most likely to land
    /// under. It can race too — while a backlog lasts the maintenance loop merges again every
    /// 15 s — so it would still need this verdict. And the next poll, or a rerun, reads the merged
    /// output anyway.</para>
    ///
    /// <para><b>Unreadable</b>: the catalog still serves it — checked again once its place under
    /// the warning cap is taken, since a delete can land in between. The skip is counted, so a
    /// caller that presents the total as a fact can say it is a floor, and named once at
    /// Warning.</para>
    /// </summary>
    private void OnHeaderSegmentUnreadable(
        Exception ex, SegmentInfo info, LogVolumeAggregator local,
        long mergedAwayMark, IReadOnlyList<SegmentInfo> snapshot, ref HashSet<SegmentKey>? snapshotKeys)
    {
        var key = SegmentKey.Of(info);

        // Counted as a skip only AFTER LogUnreadableSegment has taken the segment's place under
        // the warning cap and found it still served. A delete can land between this catalog
        // check and that place; counted up front, a segment retention removed in that window was
        // a skip, and the partial reason pointed at a Warning the take-back never let be written,
        // for a count that was exact. It is the same race the check here catches, one step
        // later, so it is sorted the same way.
        if (CatalogServes(key, info) && LogUnreadableSegment(ex, info, key))
        {
            local.AddSkippedSegment();
            return;
        }

        // The catalog first and the record second, never the other way round: the merge
        // records a key before its swap takes the entry out, so an entry seen gone by a merge
        // is always already recorded. Read in the opposite order, a merge landing between the
        // two reads would be found in neither and pass for retention.
        if (MayHaveBeenMergedAway(key, mergedAwayMark, snapshot, ref snapshotKeys))
        {
            local.AddMergedAwaySegment();
            _logger.LogDebug(ex,
                "Header aggregation skipped segment {NodeId}-{Id}: a merge rewrote it while the scan ran, so counts over its window are a floor",
                info.NodeId, info.Id);
        }
        else
            _logger.LogDebug(ex,
                "Header aggregation skipped segment {NodeId}-{Id}: it left the catalog while the scan ran (retention, delete, or a merge whose output the scan reads)",
                info.NodeId, info.Id);
    }

    /// <summary>Whether the catalog still holds this segment under its key AND at its path.</summary>
    private bool CatalogServes(SegmentKey key, SegmentInfo info) =>
        _segments.TryGetValue(key, out var current)
        && string.Equals(current.FilePath, info.FilePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Records that a merge is about to take <paramref name="key"/> out of the catalog, whose
    /// events its output <paramref name="output"/> holds. Called for every source of a batch
    /// before the swap (<see cref="CommitMerge"/>) takes any of them out, so each record is in
    /// place before its entry goes (see <see cref="_mergedAwaySegments"/>). Does not move the mark
    /// scans read: <see cref="PublishMergedAwayMark"/> does, once the swap is done.
    /// </summary>
    private void RecordMergedAwaySegment(SegmentKey key, SegmentKey output)
    {
        lock (_mergedAwayGate)
        {
            var  ring = _mergedAwayRing ??= new SegmentKey[Math.Max(1, MergedAwaySegmentCap)];
            long n    = _mergedAwayRecorded + 1;
            int  slot = (int)((n - 1) % ring.Length);

            if (n > ring.Length)
            {
                // The slot holds the oldest record kept. Its key leaves the lookup only if no
                // later record names it again, and the eviction point moves either way: what a
                // scan needs to know is how far eviction has reached, not whether this key
                // survived it.
                long evicted = n - ring.Length;
                var  old     = ring[slot];
                if (_mergedAwaySegments.TryGetValue(old, out var at) && at.Number == evicted)
                    _mergedAwaySegments.Remove(old);
                _mergedAwayEvictedThrough = evicted;
            }

            ring[slot] = key;
            _mergedAwaySegments[key] = new MergedAwayRecord(n, output);
            _mergedAwayRecorded = n;
        }
    }

    /// <summary>
    /// Moves the mark scans read (<see cref="_mergedAwayMark"/>) up to every record made so far.
    /// Called by <see cref="CommitMerge"/> right after the swap, when the sources those records
    /// name have left the catalog — never before, see <see cref="MayHaveBeenMergedAway"/>.
    /// </summary>
    private void PublishMergedAwayMark()
    {
        long recorded;
        lock (_mergedAwayGate) recorded = _mergedAwayRecorded;
        Interlocked.Exchange(ref _mergedAwayMark, recorded);   // the scan reads it without the gate
    }

    /// <summary>
    /// Whether a segment that left the catalog during the scan whose mark is
    /// <paramref name="mark"/> and whose snapshot is <paramref name="snapshot"/> may have been a
    /// merge's source whose events that scan does not read — rather than a retention delete, or
    /// a merge whose output the snapshot lists.
    ///
    /// <para>True when the record names it and the snapshot does not list the output it names.
    /// A listed output was published before the snapshot was taken, so the scan reads the
    /// source's events there (or, if the output cannot be read either, sorts THAT failure on its
    /// own). The snapshot's keys are looked up only here, after the record has named an output,
    /// so a scan that meets no merged-away source builds nothing.</para>
    ///
    /// <para>Also true when eviction may have dropped its record,
    /// which is the conservative direction: a retention delete called a merge makes one count a
    /// floor that was exact, where a merge called retention makes a low count look exact.</para>
    ///
    /// <para>"May have" is decided by the mark, not by whether anything was ever evicted — on a
    /// server that has merged more than <see cref="MergedAwaySegmentCap"/> sources in its life
    /// something always has been, and every retention delete racing a scan would then be called
    /// a merge. Merges run one at a time (<see cref="_mergeGate"/>), and each records ALL its
    /// sources and then takes them out of the catalog in one swap; the mark scans read
    /// (<see cref="_mergedAwayMark"/>) moves past a batch's records only after that swap. The
    /// scan read its mark before its snapshot
    /// listed the key, so before the swap took the key's entry out, so before this batch's
    /// records were published: the mark is at most the previous batch's last record, and every
    /// record of this batch is above it. Eviction that has not reached the mark cannot have
    /// dropped the key's record.</para>
    ///
    /// <para>Published with the records instead, as it was while the merge recorded and deleted
    /// one source at a time, a scan could take its mark after a batch's records and its snapshot
    /// before the swap: its mark was then ABOVE the records of the sources it lists, eviction
    /// could drop one of them without reaching the mark, and the removal passed for retention —
    /// a low count presented as exact.</para>
    /// </summary>
    private bool MayHaveBeenMergedAway(
        SegmentKey key, long mark, IReadOnlyList<SegmentInfo> snapshot, ref HashSet<SegmentKey>? snapshotKeys)
    {
        SegmentKey output;
        lock (_mergedAwayGate)
        {
            // An evicted record took its output with it: no telling whether the snapshot lists
            // it, so the cautious answer stands.
            if (!_mergedAwaySegments.TryGetValue(key, out var record))
                return _mergedAwayEvictedThrough > 0 && _mergedAwayEvictedThrough >= mark;
            output = record.Output;
        }

        // Outside the gate: the first lookup a scan makes builds a set of its snapshot, and the
        // merge's cleanup must not wait on that.
        return !SnapshotLists(snapshot, output, ref snapshotKeys);
    }

    /// <summary>
    /// Whether <paramref name="snapshot"/> lists <paramref name="key"/>. The key set is built by
    /// the first call a scan makes and shared by its parallel workers: published whole by a
    /// compare-exchange and never written after, so concurrent lookups are safe. Two workers
    /// racing to build it each build one and one wins, and both answer from a complete set.
    /// A merge output's key is freshly allocated, so the key alone names it.
    /// </summary>
    private static bool SnapshotLists(IReadOnlyList<SegmentInfo> snapshot, SegmentKey key, ref HashSet<SegmentKey>? keys)
    {
        var set = Volatile.Read(ref keys);
        if (set is null)
        {
            var built = new HashSet<SegmentKey>(snapshot.Count);
            for (int i = 0; i < snapshot.Count; i++) built.Add(SegmentKey.Of(snapshot[i]));
            set = Interlocked.CompareExchange(ref keys, built, null) ?? built;
        }
        return set.Contains(key);
    }

    /// <summary>
    /// A segment the header aggregation could not read is now visible to users — the query
    /// language reports the count as partial because of it — so its cause has to be findable in
    /// the server log at a level that is kept: Warning, with the segment id and the exception.
    /// Once per segment, because the histogram polls every few seconds and every alert rule ticks
    /// every 15 s, and a torn file stays in the catalog until the next start quarantines it; a
    /// warning per poll would bury everything else. Repeats go to Debug, as before, and so does
    /// every segment past <see cref="WarnedUnreadableSegmentCap"/>.
    ///
    /// <para>Returns whether the catalog still served the segment once its place was taken: true
    /// means a real skip, logged here; false means it left the catalog after the caller's check,
    /// nothing is logged, and the caller sorts the race as it sorts one its own check caught.</para>
    /// </summary>
    private bool LogUnreadableSegment(Exception ex, SegmentInfo info, SegmentKey key)
    {
        _beforeUnreadableSegmentWarned?.Invoke(info);

        // Count first: a full set never grows and is never cleared, so past the cap each poll
        // costs a Debug line rather than a Warning per segment. The check and the add are one
        // step under a gate, or parallel workers would all see room and all add: this runs only
        // for a segment that failed to read, so the gate costs the scan nothing. A delete
        // removing a key outside it can only make room.
        bool warn;
        lock (_warnedUnreadableGate)
            warn = _warnedUnreadableSegments.Count < WarnedUnreadableSegmentCap
                && _warnedUnreadableSegments.TryAdd(key, 0);

        // Added, THEN checked against the catalog, and taken back if the segment has gone. The
        // caller's catalog check came before the add, and DeleteSegmentAsync evicts the key
        // without the gate: a delete landing between the two evicted a key not yet added, and
        // the add then left a key nothing would ever remove, holding one of the capped places
        // for a segment that no longer exists. In this order a delete either evicts after the
        // add or removed the entry before this check, which sees it gone.
        //
        // Rather than the delete evicting under the gate and the check moving inside it: that
        // closes the same window, but only by adding a lock to DeleteSegmentAsync's nest for a
        // log line, and the ordering here needs no lock at all. The gate stays a leaf.
        //
        // Checked whether or not a place was taken: a segment gone by now is gone for the count
        // too, cap or no cap, and giving the place back is only the half of it that needs one.
        if (!CatalogServes(key, info))
        {
            if (warn) _warnedUnreadableSegments.TryRemove(key, out _);
            return false;
        }

        if (warn)
            _logger.LogWarning(ex,
                "Header aggregation could not read segment {NodeId}-{Id} ({File}); counts over its window are partial",
                info.NodeId, info.Id, info.FilePath);
        else
            _logger.LogDebug(ex, "Header aggregation skipped segment {Id}", info.Id);
        return true;
    }

    private void OnReaderDisposed()
    {
        if (Interlocked.Decrement(ref _activeReaders) == 0)
        {
            DrainRetired();
            Volatile.Read(ref _readersDrained)?.TrySetResult();
        }
    }

    /// <summary>
    /// Non-owning read-only view of the current hot tier plus any tiers that
    /// have been frozen but not yet released. Resolves message templates via
    /// the engine's <see cref="StringInternPool"/>.
    /// <see cref="Dispose"/> is intentionally a no-op — tiers are owned by
    /// <see cref="StorageEngine"/> and must outlive individual query operations.
    /// </summary>
    private sealed class HotTierReaderSnapshot(
        HotTierSegment   current,
        HotTierSegment[] frozen,
        IReadOnlySet<SegmentKey> covered,
        StringInternPool pool,
        StorageEngine    owner) : IHotTierReader
    {
        private int _disposed;

        public IEnumerable<LogEvent> ReadAll()
        {
            // Older events (already-frozen tiers) first, then current.
            for (int i = 0; i < frozen.Length; i++)
                foreach (var ev in frozen[i].ReadAll(pool))
                    yield return ev;
            foreach (var ev in current.ReadAll(pool))
                yield return ev;
        }

        /// <summary>
        /// Header-level filtered + sorted scan (see <see cref="HotTierScan"/>): only the
        /// events actually yielded are materialised, instead of the whole tier per query.
        /// </summary>
        public IEnumerable<LogEvent> ReadSorted(
            long fromTicks, long toTicks,
            long? afterTsTicks, ulong? afterIdRaw, bool forward,
            IReadOnlySet<Ameto.Core.LogLevel>? levels)
            => HotTierScan.ReadSorted(current, frozen, pool, fromTicks, toTicks, afterTsTicks, afterIdRaw, forward, levels);

        /// <summary>Same scan, with the filter's header-level part applied before materialisation.</summary>
        public IEnumerable<LogEvent> ReadSorted(
            long fromTicks, long toTicks,
            long? afterTsTicks, ulong? afterIdRaw, bool forward,
            IReadOnlySet<Ameto.Core.LogLevel>? levels,
            IHotHeaderPredicate? headerPredicate)
            => HotTierScan.ReadSorted(current, frozen, pool, fromTicks, toTicks, afterTsTicks, afterIdRaw, forward, levels, headerPredicate);

        public IReadOnlySet<SegmentKey> CoveredSegmentKeys => covered;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.OnReaderDisposed();
        }
    }
}
