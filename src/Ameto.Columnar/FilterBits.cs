using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Ameto.Columnar;

/// <summary>
/// The Bloom filters of the page indexes, the log's and the trace's: how many bits a filter has, which
/// of them an entry sets, and how the bytes an entry is made from become its 64-bit hash.
///
/// <para>PART OF THE FORMATS THAT USE IT: a builder and a reader of another release must get the same
/// number for the same bytes and the same bits for the same number, so none of this may be swapped
/// for the runtime's own hashing, or changed without a new version of both.</para>
/// </summary>
internal static class FilterBits
{
    public const int MaxProbes = 16;

    /// <summary>Bits set per entry in a filter of <paramref name="bitsPerEntry"/>: the count that leaves it least often wrong.</summary>
    public static int Probes(int bitsPerEntry) =>
        bitsPerEntry <= 0 ? 0 : Math.Clamp((int)Math.Round(bitsPerEntry * 0.6931471805599453), 1, MaxProbes);

    /// <summary>The bytes of a filter for <paramref name="entries"/> entries: whole 64-bit words, none for none.</summary>
    public static int Bytes(long entries, int bitsPerEntry)
    {
        if (entries <= 0 || bitsPerEntry <= 0) return 0;
        long words = (entries * bitsPerEntry + 63) >> 6;
        return checked((int)(Math.Max(1, words) * 8));
    }

    // The i-th of an entry's bits is at (a + i·b) mod m: a and b the two halves of its hash, each
    // scaled into the filter's m bits by one multiply, and b made odd. Two independent hashes are
    // as good as k for a Bloom filter (Kirsch and Mitzenmacher). The step is taken INSIDE the
    // filter: a filter is whole 64-bit words, so m is a multiple of 64, and an odd step under
    // sixteen probes never comes back to a bit it has set — every entry sets, and is asked
    // through, as many different bits as it has probes. (Stepping the hash and scaling after
    // gave an entry whose upper half is small all its bits in one place: one entry in m, and in
    // a filter of a page with three terms that is one question in sixty-four answered by two
    // bits.)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Set(Span<byte> bits, ulong hash, int probes)
    {
        uint m  = (uint)bits.Length << 3;
        uint at = (uint)(((ulong)(uint)hash * m) >> 32);
        uint by = (uint)(((hash >> 32) * m) >> 32) | 1;
        for (int i = 0; i < probes; i++)
        {
            bits[(int)(at >> 3)] |= (byte)(1 << (int)(at & 7));
            at += by;
            if (at >= m) at -= m;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool MayHold(ReadOnlySpan<byte> bits, ulong hash, int probes)
    {
        if (bits.IsEmpty) return false;
        uint m  = (uint)bits.Length << 3;
        uint at = (uint)(((ulong)(uint)hash * m) >> 32);
        uint by = (uint)(((hash >> 32) * m) >> 32) | 1;
        for (int i = 0; i < probes; i++)
        {
            if ((bits[(int)(at >> 3)] & (1 << (int)(at & 7))) == 0) return false;
            at += by;
            if (at >= m) at -= m;
        }
        return true;
    }

    // ── Hashes ───────────────────────────────────────────────────────

    public const ulong Odd = 0x9E3779B97F4A7C15UL;
    private const ulong K2 = 0xBF58476D1CE4E5B9UL, K3 = 0x94D049BB133111EBUL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Mix(ulong x)
    {
        x ^= x >> 30; x *= K2;
        x ^= x >> 27; x *= K3;
        return x ^ (x >> 31);
    }

    /// <summary>A 64-bit hash of bytes, continued from <paramref name="seed"/>.</summary>
    public static ulong Hash(ReadOnlySpan<byte> s, ulong seed)
    {
        ulong h = seed ^ ((ulong)s.Length * Odd);
        while (s.Length >= 8)
        {
            h = Mix(h ^ BinaryPrimitives.ReadUInt64LittleEndian(s)) + Odd;
            s = s[8..];
        }
        if (!s.IsEmpty)
        {
            ulong tail = 0;
            for (int i = 0; i < s.Length; i++) tail |= (ulong)s[i] << (i << 3);
            h = Mix(h ^ tail) + Odd;
        }
        return Mix(h);
    }

    /// <summary>
    /// The entry of <paramref name="value"/> filed under <paramref name="bucket"/>: both hashes, or a
    /// value small enough to be its own.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Term(ulong bucket, ulong value) => Mix(bucket ^ (value * Odd));
}
