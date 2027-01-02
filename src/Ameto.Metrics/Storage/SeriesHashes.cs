using System.Numerics;

namespace Ameto.Metrics.Storage;

/// <summary>
/// The hashes of the label sets one metric was seen with, to count them: a table of four-byte integers,
/// no object for any of them.
///
/// <para>It was a <c>ConcurrentDictionary&lt;int, byte&gt;</c>: 40 bytes of a node and some 25 of a table for
/// every four-byte hash, and a table and its locks for every metric with a single series. On a server with
/// 148 000 series that was 9.4 MB, the largest thing the metric catalog held.</para>
///
/// <para><b>Threads:</b> <see cref="Contains"/> runs for every series new to the hot tier, on every ingest
/// thread at once, and takes no lock. <see cref="Add"/> does. Nothing is ever removed, and a table that has become too small is
/// left as it is to whoever reads it: a reader that misses a hash there asks <see cref="Add"/>, which looks
/// again under the lock.</para>
/// </summary>
internal sealed class SeriesHashes
{
    private const int FirstSlots = 4;

    private int[] _slots = [];     // a power of two of them, a free one is 0; at least a quarter is free, so that a search ends
    private bool  _hasZero;        // the hash that is 0
    private int   _count;

    public int Count => Volatile.Read(ref _count);

    public bool Contains(int hash)
    {
        if (hash == 0) return Volatile.Read(ref _hasZero);
        int[] slots = Volatile.Read(ref _slots);
        return slots.Length != 0 && Volatile.Read(ref slots[SlotOf(slots, hash)]) == hash;
    }

    /// <summary>Adds <paramref name="hash"/> unless it is there, or there are <paramref name="most"/> already. Whether it was added.</summary>
    public bool Add(int hash, int most)
    {
        lock (this)
        {
            if (_count >= most || Contains(hash)) return false;
            if (hash == 0) Volatile.Write(ref _hasZero, true);
            else
            {
                if (4L * (_count + 1) > 3L * _slots.Length) Grow();
                Volatile.Write(ref _slots[SlotOf(_slots, hash)], hash);
            }
            Volatile.Write(ref _count, _count + 1);
            return true;
        }
    }

    private void Grow()
    {
        var more = new int[Math.Max(FirstSlots, 2 * _slots.Length)];
        foreach (int hash in _slots)
            if (hash != 0) more[SlotOf(more, hash)] = hash;
        Volatile.Write(ref _slots, more);
    }

    /// <summary>Where the hash is, or the free slot where it would go.</summary>
    private static int SlotOf(int[] slots, int hash)
    {
        int mask = slots.Length - 1;
        // The high bits of a product, as many as the slots need: they depend on every bit of the hash.
        for (int i = (int)((uint)hash * 2_654_435_769u >> BitOperations.LeadingZeroCount((uint)mask)); ; i = (i + 1) & mask)
        {
            int at = Volatile.Read(ref slots[i]);
            if (at == hash || at == 0) return i;
        }
    }
}
