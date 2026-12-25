namespace Ameto.Tracing.Storage;

/// <summary>
/// THE COLD DATA THIS PROCESS CANNOT READ BUT HAS NOT LOST — the start-time ranges of segment files
/// the cold scan found on disk and left out of the snapshot: a format newer than this build reads,
/// damage that left no header to read, a file still held open when the scan's retries ran out. A read
/// whose window overlaps one of them reports an unreadable region; a window clear of all of them is
/// whole, because outside them the scan read every file there is.
///
/// <para>WHY NOT ONE FLAG. Each of those used to raise the engine's process-wide
/// <c>_coldTierIncomplete</c>, so one segment of a newer build — left behind by a rollback — made
/// every window on the install Unreadable until a roll-forward, and one file an antivirus held at
/// startup did the same until a restart: the trace list and the span search answered "part of this
/// window is unreadable" over the last five minutes because of a file from last week.</para>
///
/// <para>WHY NOT <see cref="VanishedRegionLog"/>. That one remembers data that is GONE: it clamps a
/// claim to the clock and coalesces past a cap, which is right only for a range nothing will ever
/// re-read. These files are still there, and one held at startup comes back
/// (<c>TraceStorageEngine.RetryDeferredColdSegments</c>), so its range is kept BY PATH and removed
/// the moment the segment is in the snapshot — and nothing here makes a range narrower than the
/// file's own claim: no clamp, no cap, and the merge below only joins ranges that overlap.
/// (<see cref="Replace"/> narrows every window to a claim the file makes later; never below it.)</para>
///
/// <para>WHAT A RANGE IS: see <see cref="TryClaimedRange"/>. A file with no range at all that
/// nothing will read again (a newer format, damage) is not recorded here; its caller raises the
/// process-wide flag instead. One held at startup is recorded as every window,
/// <c>[long.MinValue, long.MaxValue]</c> — by its path, so that the retry that reads it takes it
/// back. A retry that settles it instead, as gone or as damaged with no header to read either, leaves
/// it here as every window until a restart: what the flag would say, by its path; retention, which
/// forgets a range by its end, never passes it.</para>
///
/// <para>READ ON EVERY TRACE LIST AND SPAN SEARCH, so <see cref="Overlaps"/> takes no lock and
/// allocates nothing: it searches an immutable array of disjoint ranges that every change rebuilds,
/// and changes happen only at startup and on the maintenance tick.</para>
/// </summary>
internal sealed class UnreadableRegionLog
{
    private readonly Lock _gate = new();

    /// <summary>Each file's claim, by path. Under <see cref="_gate"/>.</summary>
    private readonly Dictionary<string, (long Min, long Max)> _byPath = new(StringComparer.Ordinal);

    /// <summary>
    /// The union of <see cref="_byPath"/>: sorted by Min, overlapping ranges joined, so the ranges are
    /// disjoint and their Max ascends too. Replaced whole under <see cref="_gate"/>, never mutated
    /// once published — a reader takes the field once and walks it without a lock.
    /// </summary>
    private volatile Region[] _merged = [];

    private readonly record struct Region(long Min, long Max);

    /// <summary>Open <see cref="Batch"/> scopes. Under <see cref="_gate"/>.</summary>
    private int  _batchDepth;
    /// <summary>A change made inside a batch and not published yet. Under <see cref="_gate"/>.</summary>
    private bool _dirty;
    /// <summary>How many times <see cref="_merged"/> has been rebuilt. Under <see cref="_gate"/>.</summary>
    private int  _publishes;

    /// <summary>How many files have a range here.</summary>
    public int Count { get { lock (_gate) return _byPath.Count; } }

    /// <summary>Test hook: how many times the merged ranges have been rebuilt.</summary>
    internal int PublishesForTest { get { lock (_gate) return _publishes; } }

    /// <summary>
    /// Records <paramref name="path"/>'s claim. A second claim for the same path WIDENS the first —
    /// it never replaces it with something narrower.
    /// </summary>
    public void Record(string path, long minNano, long maxNano)
    {
        if (minNano > maxNano) (minNano, maxNano) = (maxNano, minNano);
        lock (_gate)
        {
            if (_byPath.TryGetValue(path, out var had))
            {
                minNano = Math.Min(minNano, had.Min);
                maxNano = Math.Max(maxNano, had.Max);
            }
            _byPath[path] = (minNano, maxNano);
            ChangedLocked();
        }
    }

    /// <summary>
    /// Sets <paramref name="path"/>'s range to what the file claims NOW, whatever was recorded before.
    /// For a claim read later than the first one: a file held at startup whose name says nothing was
    /// recorded as every window, its header unreadable behind the handle; once a retry can read the
    /// header (<see cref="TryClaimedRange"/>), every window is no longer what the file says, and
    /// <see cref="Record"/> would keep it — it only widens. Never narrower than the file's own claim: the
    /// caller passes that claim. One change, under the gate: a reader sees the old range or the new one,
    /// and the new one covers what the file says it holds.
    /// </summary>
    public void Replace(string path, long minNano, long maxNano)
    {
        if (minNano > maxNano) (minNano, maxNano) = (maxNano, minNano);
        lock (_gate)
        {
            _byPath[path] = (minNano, maxNano);
            ChangedLocked();
        }
    }

    /// <summary>
    /// Forgets <paramref name="path"/>'s range. Called only once the segment is IN the snapshot, so
    /// that no read can find the window neither unreadable nor served.
    /// </summary>
    public bool Remove(string path) => RemoveAll([path]) > 0;

    /// <summary>
    /// <see cref="Remove"/> for many files, with ONE rebuild of the merged ranges: a retry that reads a
    /// volume's worth of files back rebuilt them once per file — a sort of every range each time.
    /// Returns how many of the paths had a range.
    /// </summary>
    public int RemoveAll(IReadOnlyCollection<string> paths)
    {
        lock (_gate)
        {
            int removed = 0;
            foreach (string path in paths)
                if (_byPath.Remove(path)) removed++;
            if (removed > 0) ChangedLocked();
            return removed;
        }
    }

    /// <summary>
    /// ONE REBUILD FOR MANY RECORDS. Every change rebuilds the merged ranges — a sort of all of them —
    /// so a cold scan that met a volume gone mid-listing and recorded its files one by one did
    /// O(N² log N) work for it (twenty thousand files: some 6·10⁹ comparisons). Inside a batch the
    /// changes go to <see cref="_byPath"/> and the merged ranges are rebuilt once, when the last open
    /// batch ends.
    ///
    /// <para>Until then <see cref="Overlaps"/> answers from the ranges as they were, so a range
    /// recorded in the batch is not reported yet. The cold scan is the one batch: it ends before the
    /// scan publishes what it read and before the store leaves Loading — and a read during Loading
    /// sees none of what the scan has read either. Nothing that removes a range batches: a removal
    /// must be seen right after the publish that makes it safe (<see cref="RemoveAll"/>).</para>
    /// </summary>
    public BatchScope Batch()
    {
        lock (_gate) _batchDepth++;
        return new BatchScope(this);
    }

    /// <summary>Ends a <see cref="Batch"/>. A struct holding only its log: disposing it allocates nothing.</summary>
    public readonly struct BatchScope(UnreadableRegionLog log) : IDisposable
    {
        public void Dispose() => log?.EndBatch();
    }

    private void EndBatch()
    {
        lock (_gate)
            if (--_batchDepth == 0 && _dirty) PublishLocked();
    }

    private void ChangedLocked()
    {
        if (_batchDepth > 0) _dirty = true;
        else                 PublishLocked();
    }

    /// <summary>
    /// Whether <c>[fromNano, toNano]</c> overlaps any recorded range, bounds inclusive — the rule a
    /// cold walk opens a segment by. No lock, no allocation.
    /// </summary>
    public bool Overlaps(long fromNano, long toNano) => Overlaps(_merged, fromNano, toNano);

    /// <summary>
    /// The ranges as they are now, to be asked later. For a read that learns the times it was about only at its end:
    /// a file read again after a start is published first and its range removed after, so a read that asked at its
    /// end could find the range gone and hold a snapshot from before the file was in it.
    /// </summary>
    public Captured Capture() => new(_merged);

    /// <summary>What <see cref="Capture"/> took.</summary>
    public readonly struct Captured
    {
        private readonly Region[]? _regions;
        internal Captured(object regions) => _regions = (Region[])regions;

        /// <summary><see cref="UnreadableRegionLog.Overlaps(long, long)"/>, of the ranges as they were.</summary>
        public bool Overlaps(long fromNano, long toNano) =>
            _regions is not null && UnreadableRegionLog.Overlaps(_regions, fromNano, toNano);
    }

    private static bool Overlaps(Region[] merged, long fromNano, long toNano)
    {
        // Disjoint and sorted, so the first range ending at or after `from` is the only one that can
        // reach back into the window: every range before it ends below `from`, every one after it
        // starts above its start.
        int lo = 0, hi = merged.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (merged[mid].Max < fromNano) lo = mid + 1;
            else                            hi = mid;
        }
        return lo < merged.Length && merged[lo].Min <= toNano;
    }

    /// <summary>
    /// The top of the highest recorded range inside <c>[fromNano, toNano]</c> — its end, or
    /// <paramref name="toNano"/> when it reaches past the window — or null when none overlaps: where a
    /// span scan says it met data it cannot read (<see cref="SpanScanFloor.UnreadableAboveNano"/>,
    /// Д1). No lock, no allocation.
    /// </summary>
    public long? HighestOverlap(long fromNano, long toNano)
    {
        var merged = _merged;
        // The last range starting at or below `to` is the highest that can reach into the window: the
        // ranges after it start above it, and those before it end below its start.
        int lo = 0, hi = merged.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (merged[mid].Min <= toNano) lo = mid + 1;
            else                           hi = mid;
        }
        if (lo == 0 || merged[lo - 1].Max < fromNano) return null;
        return Math.Min(merged[lo - 1].Max, toNano);
    }

    /// <summary>
    /// Drops every range wholly older than <paramref name="cutoffNano"/> — retention's cutoff, as for
    /// <see cref="VanishedRegionLog.Forget"/>: a window that old is outside what may be asked for.
    /// </summary>
    public int Forget(long cutoffNano)
    {
        lock (_gate)
        {
            List<string>? old = null;
            foreach (var (path, range) in _byPath)
                if (range.Max < cutoffNano) (old ??= []).Add(path);
            if (old is null) return 0;
            foreach (string path in old) _byPath.Remove(path);
            ChangedLocked();
            return old.Count;
        }
    }

    private void PublishLocked()
    {
        _dirty = false;
        _publishes++;
        if (_byPath.Count == 0) { _merged = []; return; }

        var all = new Region[_byPath.Count];
        int n = 0;
        foreach (var (min, max) in _byPath.Values) all[n++] = new Region(min, max);
        Array.Sort(all, static (a, b) => a.Min.CompareTo(b.Min));

        int last = 0;
        for (int i = 1; i < all.Length; i++)
        {
            if (all[i].Min <= all[last].Max)
            {
                if (all[i].Max > all[last].Max) all[last] = all[last] with { Max = all[i].Max };
            }
            else all[++last] = all[i];
        }
        _merged = all[..(last + 1)];
    }

    /// <summary>
    /// The start-time range a segment file CLAIMS to hold, from the two places that say it: its name
    /// (<see cref="SpanWriter.TryParseSegmentName"/>) and its 27-byte header — the header only when
    /// its version is one this build knows, since a newer layout may have put anything at offsets 10
    /// and 18. When both answer, the UNION: the two are written from the same values, so they differ
    /// only when one of them is wrong, and the wider one is the one that cannot hide a span.
    /// False when neither answers: the window is unknown, which is every window.
    /// </summary>
    public static bool TryClaimedRange(string trcPath, out long minNano, out long maxNano)
    {
        bool named = SpanWriter.TryParseSegmentName(trcPath, out minNano, out maxNano);
        if (named && minNano > maxNano) (minNano, maxNano) = (maxNano, minNano);

        if (SpanReader.TryReadHeaderRange(trcPath, out long headMin, out long headMax, out ushort version)
            && version is >= 1 and <= SpanReader.MaxKnownVersion)
        {
            if (headMin > headMax) (headMin, headMax) = (headMax, headMin);
            if (!named)
            {
                (minNano, maxNano) = (headMin, headMax);
                return true;
            }
            minNano = Math.Min(minNano, headMin);
            maxNano = Math.Max(maxNano, headMax);
        }
        return named;
    }
}
