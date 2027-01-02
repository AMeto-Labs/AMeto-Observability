using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Ameto.Core;

namespace Ameto.Metrics.Storage;

/// <summary>
/// The points one series holds between flushes, each written as what it differs by from the one before:
/// a byte of flags, the change of the step between timestamps, and the value, count, sum and bucket
/// counts as differences.
///
/// <para>A point used to be 40 bytes of a list that grows by doubling, and a histogram's a
/// <c>long[]</c> besides, 184 bytes for fifteen buckets, all of it alive until the flush. That was most
/// of what the process moved into gen2, and gen2 is not compacted while the server runs: each flush left
/// holes where the points had been, and the heap was as large as everything promoted between two
/// collections of it. A scalar point is some ten bytes here and a histogram point some twenty, in one
/// array per series.</para>
///
/// <para><b>Exact:</b> what is read back is bit for bit what was added, a NaN's payload, the sign of a
/// zero and the difference between no buckets and zero buckets included.</para>
///
/// <para><b>Threads:</b> <see cref="Add"/> is called under the lock of the series. The bytes below a
/// length once handed out never change (growth copies them to a new array), so a <see cref="View"/>
/// taken under that lock is read after it is released.</para>
/// </summary>
internal sealed class PackedPoints
{
    // The flags of a point. A field whose flag says "as before" takes no bytes at all.
    private const byte SameValue     = 1;    // the value is the previous one, bit for bit
    private const byte WholeValue    = 2;    // the value is a whole number: its difference from the last one
    private const byte SameHistogram = 4;    // count, sum and buckets are the previous ones: every scalar point, and a histogram nothing was added to
    private const byte WholeSum      = 8;    // as WholeValue, for the sum
    private const byte BucketsFollow = 16;   // bucket counts follow, each as its difference from the previous point's
    private const byte SameLength    = 32;   // as many buckets as the previous point had, so their number is not written

    /// <summary>A point without its buckets at its longest: flags, three ten-byte integers, two doubles, a bucket count.</summary>
    private const int MaxFixedBytes  = 1 + 3 * 10 + 2 * 10 + 5;
    private const int MaxStackBytes  = 256;
    private const int MinCapacity    = 32;

    private byte[]          _bytes;
    private int             _length;
    private long            _step;     // between the last two timestamps
    private MetricDataPoint _last;     // what the next point is written against, and the answer to "latest"
    private long[]?         _lastBuckets;   // the array its buckets are in: one for the life of these points, not the sender's for each point

    public PackedPoints(int capacity = 0) => _bytes = capacity <= 0 ? [] : new byte[capacity];

    public int Count { get; private set; }

    /// <summary>Some point is older than one added before it, so the points are not in the order of their timestamps.</summary>
    public bool IsOutOfOrder { get; private set; }

    /// <summary>Bytes the points take, as distinct from the array's length.</summary>
    public int Length => _length;

    /// <summary>The point added last, its buckets in an array of the caller's own. Only while <see cref="Count"/> is not zero, and under the lock of the series.</summary>
    public MetricDataPoint Last => _last with { BucketCounts = _last.BucketCounts?.AsSpan().ToArray() };

    public View AsView() => new(_bytes, _length, Count, IsOutOfOrder, _last.TimestampUnixNano);

    public void Add(in MetricDataPoint p)
    {
        int     buckets = p.BucketCounts?.Length ?? 0;
        int     bound   = MaxFixedBytes + 10 * buckets;
        byte[]? rented  = null;
        Span<byte> at   = bound <= MaxStackBytes ? stackalloc byte[MaxStackBytes] : (rented = LargeArrayPool<byte>.Shared.Rent(bound));

        // Written aside first and copied at its real size: the bound is ten times what a point takes,
        // and growing the array for it would reserve that much in every series.
        int n = Write(at, in p);
        int need = _length + n;
        if (need > _bytes.Length) Grow(need);
        long[]? own = p.BucketCounts is null ? null : _lastBuckets?.Length == buckets ? _lastBuckets : new long[buckets];
        // All that can run out of memory is done: from here on the point is in.
        at[..n].CopyTo(_bytes.AsSpan(_length));
        if (rented is not null) LargeArrayPool<byte>.Shared.Return(rented);

        if (Count > 0 && p.TimestampUnixNano < _last.TimestampUnixNano) IsOutOfOrder = true;
        _step   = unchecked(p.TimestampUnixNano - _last.TimestampUnixNano);
        _last   = p;
        if (own is not null)
        {
            p.BucketCounts!.CopyTo(own, 0);
            _last.BucketCounts = _lastBuckets = own;
        }
        _length = need;
        Count++;
    }

    /// <summary>A new array, never a write into the old one's bytes: a view may be reading them.</summary>
    private void Grow(int need)
    {
        var grown = GC.AllocateUninitializedArray<byte>(Math.Max(need, Math.Max(MinCapacity, _bytes.Length * 2)));
        _bytes.AsSpan(0, _length).CopyTo(grown);
        _bytes = grown;
    }

    private int Write(Span<byte> at, in MetricDataPoint p)
    {
        unchecked
        {
            byte flags = 0;
            int  n     = 1;
            long whole;
            long step  = p.TimestampUnixNano - _last.TimestampUnixNano;
            n += WriteSigned(at[n..], step - _step);

            if (SameBits(p.Value, _last.Value)) flags |= SameValue;
            else if (IsWhole(p.Value, out whole)) { flags |= WholeValue; n += WriteSigned(at[n..], whole - WholeOrZero(_last.Value)); }
            else { BinaryPrimitives.WriteDoubleLittleEndian(at[n..], p.Value); n += sizeof(double); }

            long[]? buckets = p.BucketCounts, before = _last.BucketCounts;
            if (p.Count == _last.Count && SameBits(p.Sum, _last.Sum) && SameBuckets(buckets, before))
            {
                at[0] = (byte)(flags | SameHistogram);
                return n;
            }

            n += WriteSigned(at[n..], p.Count - _last.Count);
            if (IsWhole(p.Sum, out whole)) { flags |= WholeSum; n += WriteSigned(at[n..], whole - WholeOrZero(_last.Sum)); }
            else { BinaryPrimitives.WriteDoubleLittleEndian(at[n..], p.Sum); n += sizeof(double); }

            if (buckets is not null)
            {
                flags |= BucketsFollow;
                if (before is not null && before.Length == buckets.Length)
                {
                    flags |= SameLength;
                    for (int i = 0; i < buckets.Length; i++) n += WriteSigned(at[n..], buckets[i] - before[i]);
                }
                else
                {
                    n += WriteUnsigned(at[n..], (ulong)buckets.Length);
                    for (int i = 0; i < buckets.Length; i++) n += WriteSigned(at[n..], buckets[i]);
                }
            }
            at[0] = flags;
            return n;
        }
    }

    /// <summary>
    /// The points of a series as they stood when it was asked. A struct over an array that is only ever
    /// added to past <paramref name="length"/>: safe to read with no lock held, and for as long as wanted.
    /// </summary>
    internal readonly struct View(byte[] bytes, int length, int count, bool isOutOfOrder, long last)
    {
        public int Count => count;

        /// <summary>
        /// The points in <c>[fromNano, toNano]</c>, oldest first and, of one timestamp, in the order they
        /// came, in a list the caller owns. Points whose buckets did not change share one array, and no array
        /// is built for a caller that will not read them (<paramref name="buckets"/> false).
        /// </summary>
        public List<MetricDataPoint> Read(long fromNano, long toNano, bool buckets = true)
        {
            if (count == 0 || (!isOutOfOrder && last < fromNano)) return [];

            List<MetricDataPoint>? into = null;          // made at the first point of the range: an alert asks for the last five minutes of an hour
            var decoder = new Decoder(bytes.AsSpan(0, length));
            long[]? given = null;                       // the array the last point handed out holds, while it is still right
            for (int i = 0; i < count; i++)
            {
                if (decoder.Next()) given = null;
                long at = decoder.Point.TimestampUnixNano;
                if (at < fromNano) continue;
                if (at > toNano) { if (isOutOfOrder) continue; break; }

                var p = decoder.Point;
                if (buckets && decoder.HasBuckets) p.BucketCounts = given ??= decoder.Buckets.ToArray();
                (into ??= new List<MetricDataPoint>(toNano >= last ? count - i : 0)).Add(p);
            }
            if (into is null) return [];
            if (isOutOfOrder) SortByTime(into);
            return into;
        }

        /// <summary>
        /// Every point, oldest first, into what <paramref name="scratch"/> already has: the flush reads
        /// one series after another this way, and allocates for none once the first few are through.
        /// The span is good until the next read into the same scratch.
        /// </summary>
        public ReadOnlySpan<MetricDataPoint> Read(Scratch scratch)
        {
            var into    = scratch.Points;
            into.Clear();
            into.EnsureCapacity(count);
            var decoder = new Decoder(bytes.AsSpan(0, length));
            long[]? given = null;
            for (int i = 0; i < count; i++)
            {
                if (decoder.Next()) given = null;
                var p = decoder.Point;
                if (decoder.HasBuckets)
                {
                    if (given is null) decoder.Buckets.CopyTo(given = scratch.Buckets(i, decoder.Buckets.Length));
                    p.BucketCounts = given;
                }
                into.Add(p);
            }
            if (isOutOfOrder) SortByTime(into);
            return CollectionsMarshal.AsSpan(into);
        }

        /// <summary>Stable: points of one timestamp keep the order they came in. An exporter alone on its series never gets here.</summary>
        private static void SortByTime(List<MetricDataPoint> points)
        {
            var keys = new (long At, int Arrival)[points.Count];
            for (int i = 0; i < keys.Length; i++) keys[i] = (points[i].TimestampUnixNano, i);
            Array.Sort(keys);   // no two keys are equal, so an unstable sort gives the stable order
            var sorted = new MetricDataPoint[keys.Length];
            for (int i = 0; i < keys.Length; i++) sorted[i] = points[keys[i].Arrival];
            sorted.CopyTo(CollectionsMarshal.AsSpan(points));
        }
    }

    /// <summary>What <see cref="View.Read(Scratch)"/> reads into, kept from one series to the next by the flush and dropped with it.</summary>
    internal sealed class Scratch
    {
        internal List<MetricDataPoint> Points { get; } = [];
        private long[]?[] _buckets = [];

        /// <summary>The array for the buckets of point <paramref name="i"/>: the one it had for the last series, when that is of the length.</summary>
        internal long[] Buckets(int i, int length)
        {
            if (i >= _buckets.Length) Array.Resize(ref _buckets, Math.Max(i + 1, Math.Max(16, _buckets.Length * 2)));
            return _buckets[i] is { } had && had.Length == length ? had : _buckets[i] = new long[length];
        }
    }

    /// <summary>Walks the points of a view from the first. Keeps one set of bucket counts and adds each point's differences to it.</summary>
    private ref struct Decoder(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> _bytes = bytes;
        private int     _at;
        private long    _step;
        private long[]? _state;
        private int     _buckets = -1;      // -1: the point has none

        /// <summary>The point just read, all but its buckets.</summary>
        public MetricDataPoint Point;

        public readonly bool               HasBuckets => _buckets >= 0;
        public readonly ReadOnlySpan<long> Buckets    => _state.AsSpan(0, _buckets);

        /// <summary>Reads the next point. True when its buckets are not the previous point's.</summary>
        public bool Next()
        {
            unchecked
            {
                byte flags = _bytes[_at++];
                _step += ReadSigned();
                Point.TimestampUnixNano += _step;
                if      ((flags & WholeValue) != 0) Point.Value = WholeOrZero(Point.Value) + ReadSigned();
                else if ((flags & SameValue)  == 0) Point.Value = ReadDouble();
                if ((flags & SameHistogram) != 0) return false;

                Point.Count += ReadSigned();
                Point.Sum    = (flags & WholeSum) != 0 ? WholeOrZero(Point.Sum) + ReadSigned() : ReadDouble();
                if ((flags & BucketsFollow) == 0) { _buckets = -1; return true; }
                if ((flags & SameLength) == 0)
                {
                    _buckets = (int)ReadUnsigned();
                    if (_state is null || _state.Length < _buckets) _state = new long[_buckets];
                    else Array.Clear(_state, 0, _buckets);
                }
                AddDifferences(_state.AsSpan(0, _buckets));
                return true;
            }
        }

        /// <summary>Adds the differences that follow to the counts: eight at a time while each of them is one byte.</summary>
        private void AddDifferences(Span<long> state)
        {
            int i = 0;
            if (Vector256.IsHardwareAccelerated)
                for (; i + 8 <= state.Length && _at + 8 <= _bytes.Length; i += 8)
                {
                    ulong eight = BinaryPrimitives.ReadUInt64LittleEndian(_bytes[_at..]);
                    if ((eight & 0x8080_8080_8080_8080UL) != 0) break;
                    _at += 8;
                    if (eight == 0) continue;
                    // A byte holds the sign in its lowest bit: half of it, turned over where that bit is set.
                    ulong signs = eight & 0x0101_0101_0101_0101UL;
                    ulong bytes = ((eight >> 1) & 0x7F7F_7F7F_7F7F_7F7FUL) ^ (signs * 0xFF);
                    var   wide  = Vector128.WidenLower(Vector128.CreateScalarUnsafe(bytes).AsSByte());
                    var   ints  = Vector256.Create(Vector128.WidenLower(wide), Vector128.WidenUpper(wide));
                    ref long at = ref MemoryMarshal.GetReference(state[i..]);
                    (Vector256.LoadUnsafe(ref at)    + Vector256.WidenLower(ints)).StoreUnsafe(ref at);
                    (Vector256.LoadUnsafe(ref at, 4) + Vector256.WidenUpper(ints)).StoreUnsafe(ref at, 4);
                }
            for (; i < state.Length; i++) state[i] += ReadSigned();
        }

        private double ReadDouble()
        {
            double v = BinaryPrimitives.ReadDoubleLittleEndian(_bytes[_at..]);
            _at += sizeof(double);
            return v;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long ReadSigned()
        {
            ulong v = ReadUnsigned();
            return (long)(v >> 1) ^ -(long)(v & 1);
        }

        /// <summary>Nearly every difference is below 64, one byte: that one is read in place.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ulong ReadUnsigned()
        {
            ulong b = _bytes[_at++];
            return b < 0x80 ? b : ReadLonger(b & 0x7F);
        }

        private ulong ReadLonger(ulong v)
        {
            ulong b;
            for (int shift = 7; ; shift += 7)
            {
                b  = _bytes[_at++];
                v |= (b & 0x7F) << shift;
                if (b < 0x80) return v;
            }
        }
    }

    private static int WriteSigned(Span<byte> at, long v) => WriteUnsigned(at, (ulong)((v << 1) ^ (v >> 63)));

    private static int WriteUnsigned(Span<byte> at, ulong v)
    {
        int n = 0;
        while (v >= 0x80) { at[n++] = (byte)(v | 0x80); v >>= 7; }
        at[n++] = (byte)v;
        return n;
    }

    private static bool SameBits(double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);

    /// <summary>Whether <paramref name="v"/> comes back from a <c>long</c> bit for bit. Not so for a fraction, a NaN, an infinity, a minus zero.</summary>
    private static bool IsWhole(double v, out long whole)
    {
        whole = (long)v;
        return SameBits(whole, v);
    }

    /// <summary>What a whole number is written against: the previous one, or zero when that was no whole number. The same on both sides.</summary>
    private static long WholeOrZero(double v) => IsWhole(v, out long whole) ? whole : 0;

    /// <summary>The same counts, and the same of "none" and "zero of them".</summary>
    private static bool SameBuckets(long[]? a, long[]? b) =>
        ReferenceEquals(a, b) || (a is not null && b is not null && a.AsSpan().SequenceEqual(b));
}
