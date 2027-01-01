namespace Ameto.Tracing.Storage;

/// <summary>
/// THE TIMES OF SPANS THE STORE CANNOT READ: the first and the last start of each file that is on the
/// disk, or was, and is not in the list of files — held open by another program, damaged, gone, of a
/// later version. A read whose window overlaps one of them says that part of it is unreadable, and one
/// clear of all of them is whole.
///
/// <para>BY FILE, NOT ONE FLAG: one file that a later version left behind would make every window of
/// the install unreadable until that version is back, the last five minutes too.</para>
///
/// <para>Kept BY PATH, and removed the moment the file is in the list after all. Nothing here makes a
/// range narrower than the file's own claim: the merge below only joins ranges that overlap. A file
/// whose time nothing says has all of it.</para>
///
/// <para>ASKED BY EVERY READ, so <see cref="Overlaps"/> takes no lock and
/// allocates nothing: it searches an immutable array of disjoint ranges that every change rebuilds,
/// and changes are rare.</para>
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
    /// Forgets <paramref name="path"/>'s range. Called only once the file is IN the list, so that no read
    /// can find the window neither unreadable nor served — or when its time is over.
    /// </summary>
    public void Remove(string path)
    {
        lock (_gate)
            if (_byPath.Remove(path)) ChangedLocked();
    }

    /// <summary>
    /// ONE REBUILD FOR MANY RECORDS. Every change rebuilds the merged ranges — a sort of all of them —
    /// so the files of a volume gone while they were listed, recorded one by one, cost
    /// O(N² log N) (twenty thousand files: some 6·10⁹ comparisons). Inside a batch the
    /// changes go to <see cref="_byPath"/> and the merged ranges are rebuilt once, when the last open
    /// batch ends.
    ///
    /// <para>Until then <see cref="Overlaps"/> answers from the ranges as they were. The search for the
    /// files is the one batch: it ends before the store leaves Loading. Nothing that removes a range
    /// batches: a removal must be seen right after the publish that makes it safe
    /// (<see cref="Remove"/>).</para>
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

    /// <summary>Whether <c>[fromNano, toNano]</c> overlaps any recorded range, bounds inclusive. No lock, no allocation.</summary>
    public bool Overlaps(long fromNano, long toNano) => Overlaps(_merged, fromNano, toNano);

    /// <summary>
    /// The ranges as they are now, to be asked later. For a read that learns the times it was about only at its end:
    /// a file that opens after all is listed first and its range removed after, so a read that asked at its
    /// end could find the range gone and hold a list from before the file was in it.
    /// </summary>
    public Captured Capture() => new(_merged);

    /// <summary>What <see cref="Capture"/> took.</summary>
    public readonly struct Captured
    {
        private readonly Region[]? _regions;
        internal Captured(object regions) => _regions = (Region[])regions;

        /// <summary>There were none.</summary>
        public bool IsEmpty => _regions is not { Length: > 0 };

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
}
