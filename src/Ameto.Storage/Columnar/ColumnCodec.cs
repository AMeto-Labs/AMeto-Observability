using System.Buffers.Binary;
using System.Numerics;

namespace Ameto.Storage.Columnar;

/// <summary>Reads the small fixed and variable-length fields of a page; a field past the end is corrupt data, not a crash.</summary>
internal ref struct ByteReader
{
    private readonly ReadOnlySpan<byte> _s;
    private int _pos;

    public ByteReader(ReadOnlySpan<byte> s)
    {
        _s = s;
        _pos = 0;
    }

    public readonly int  Position  => _pos;
    public readonly int  Remaining => _s.Length - _pos;
    public readonly bool AtEnd     => _pos == _s.Length;

    public byte ReadByte()
    {
        if (_pos >= _s.Length) throw Truncated();
        return _s[_pos++];
    }

    public uint ReadUInt32()
    {
        if (_s.Length - _pos < 4) throw Truncated();
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(_s.Slice(_pos));
        _pos += 4;
        return v;
    }

    public long ReadInt64()
    {
        if (_s.Length - _pos < 8) throw Truncated();
        long v = BinaryPrimitives.ReadInt64LittleEndian(_s.Slice(_pos));
        _pos += 8;
        return v;
    }

    public ulong ReadVarUInt()
    {
        ulong value = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            if (_pos >= _s.Length) throw Truncated();
            byte b = _s[_pos++];
            value |= (ulong)(b & 0x7f) << shift;
            if (b < 0x80) return value;
        }
        throw new InvalidDataException("A variable-length number in a page runs past ten bytes.");
    }

    public long ReadVarInt()
    {
        ulong u = ReadVarUInt();
        return (long)(u >> 1) ^ -(long)(u & 1);
    }

    /// <summary>A count or an index that may not pass <paramref name="max"/>.</summary>
    public int ReadCount(int max)
    {
        ulong u = ReadVarUInt();
        if (max < 0 || u > (ulong)max) throw new InvalidDataException($"A page names {u} where at most {Math.Max(max, -1)} can be.");
        return (int)u;
    }

    public ReadOnlySpan<byte> ReadBytes(int length)
    {
        if (length < 0 || _s.Length - _pos < length) throw Truncated();
        var slice = _s.Slice(_pos, length);
        _pos += length;
        return slice;
    }

    private static InvalidDataException Truncated() => new("A page ends inside one of its fields.");
}

/// <summary>
/// How the values of one column become bytes before zstd sees them. Every encoder writes a few bytes
/// of <c>meta</c> (kept in the page directory, uncompressed) and at most one <c>stream</c>.
///
/// <para>The aim is to hand zstd bytes it can do something with: an integer as its distance from the
/// smallest one, in as few bytes as the widest distance needs, the low bytes of all values first,
/// then the next bytes. The high bytes of a column are nearly all zero and the low ones often
/// repeat, which a general compressor only sees when they stand together.</para>
/// </summary>
internal static class ColumnCodec
{
    public const byte IntsPlain = 0;
    public const byte IntsDelta = 1;

    /// <summary>The largest power of ten a double is scaled by to become an integer.</summary>
    public const int MaxDecimalExponent = 9;

    private static readonly double[] Pow10 = [1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9];

    private static int WidthOf(ulong span) => (64 - BitOperations.LeadingZeroCount(span) + 7) / 8;

    // ── Integers ─────────────────────────────────────────────────────────────

    /// <summary>
    /// meta: u8 mode, u8 width, varint base[, varint first]. stream: <c>width</c> planes of one byte per
    /// value (per step, when the mode is <see cref="IntsDelta"/>), absent when width is 0.
    /// </summary>
    /// <param name="tryDelta">Also consider the steps between neighbours, and take them when they need fewer bytes.</param>
    /// <param name="scratch">Working room for the steps.</param>
    public static void EncodeInts(ReadOnlySpan<long> values, bool tryDelta, Pooled<long> scratch,
                                  PooledBytes meta, PooledBytes stream)
    {
        if (values.Length == 0)
        {
            meta.WriteByte(IntsPlain);
            meta.WriteByte(0);
            meta.WriteVarInt(0);
            return;
        }

        long min = values[0], max = values[0];
        long stepMin = long.MaxValue, stepMax = long.MinValue;
        for (int i = 1; i < values.Length; i++)
        {
            long v = values[i];
            if (v < min) min = v;
            if (v > max) max = v;
            // A step may wrap; the reader adds with the same wrap, so the value comes back either way.
            long step = unchecked(v - values[i - 1]);
            if (step < stepMin) stepMin = step;
            if (step > stepMax) stepMax = step;
        }

        int width = WidthOf(unchecked((ulong)max - (ulong)min));
        if (tryDelta && values.Length > 1)
        {
            int stepWidth = WidthOf(unchecked((ulong)stepMax - (ulong)stepMin));
            if (stepWidth < width)
            {
                var steps = scratch.Resize(values.Length - 1);
                for (int i = 1; i < values.Length; i++) steps[i - 1] = unchecked(values[i] - values[i - 1]);
                meta.WriteByte(IntsDelta);
                meta.WriteByte((byte)stepWidth);
                meta.WriteVarInt(stepMin);
                meta.WriteVarInt(values[0]);
                WritePlanes(steps, stepMin, stepWidth, stream);
                return;
            }
        }

        meta.WriteByte(IntsPlain);
        meta.WriteByte((byte)width);
        meta.WriteVarInt(min);
        WritePlanes(values, min, width, stream);
    }

    private static void WritePlanes(ReadOnlySpan<long> values, long origin, int width, PooledBytes stream)
    {
        if (width == 0) return;
        int n   = values.Length;
        var dst = stream.GetSpan(checked(width * n)).Slice(0, width * n);
        for (int plane = 0; plane < width; plane++)
        {
            var row   = dst.Slice(plane * n, n);
            int shift = plane * 8;
            for (int i = 0; i < n; i++)
                row[i] = (byte)(unchecked((ulong)values[i] - (ulong)origin) >> shift);
        }
        stream.Advance(width * n);
    }

    public static void DecodeInts(ReadOnlySpan<byte> meta, ReadOnlySpan<byte> stream, Span<long> dst)
    {
        var  r     = new ByteReader(meta);
        byte mode  = r.ReadByte();
        int  width = r.ReadByte();
        long origin = r.ReadVarInt();
        if (width > 8 || mode > IntsDelta) throw new InvalidDataException("An integer column names a layout this version does not know.");

        if (mode == IntsPlain)
        {
            ReadPlanes(stream, width, dst);
            for (int i = 0; i < dst.Length; i++) dst[i] = unchecked(dst[i] + origin);
            return;
        }

        long first = r.ReadVarInt();
        if (dst.Length == 0) return;
        var steps = dst.Slice(1);
        ReadPlanes(stream, width, steps);
        dst[0] = first;
        long running = first;
        for (int i = 0; i < steps.Length; i++)
        {
            running = unchecked(running + steps[i] + origin);
            steps[i] = running;
        }
    }

    private static void ReadPlanes(ReadOnlySpan<byte> stream, int width, Span<long> dst)
    {
        int n = dst.Length;
        if ((long)width * n != stream.Length)
            throw new InvalidDataException($"An integer column of {n} values, {width} bytes each, holds {stream.Length} bytes.");
        dst.Clear();
        for (int plane = 0; plane < width; plane++)
        {
            var row   = stream.Slice(plane * n, n);
            int shift = plane * 8;
            for (int i = 0; i < n; i++) dst[i] |= (long)((ulong)row[i] << shift);
        }
    }

    // ── Small numbers: dictionary codes, levels, shapes ──────────────────────

    /// <summary>
    /// meta: u8 bits per value (0, 1, 2, 4, 8, 16 or 32)[, varint the one value, when bits is 0].
    /// stream: the values packed from the low bit up; whole bytes go in planes.
    /// </summary>
    public static void EncodeCodes(ReadOnlySpan<int> codes, PooledBytes meta, PooledBytes stream)
    {
        int  max = 0;
        bool same = true;
        for (int i = 0; i < codes.Length; i++)
        {
            if (codes[i] < 0) throw new ArgumentOutOfRangeException(nameof(codes));
            if (codes[i] > max) max = codes[i];
            if (codes[i] != codes[0]) same = false;
        }

        if (same)
        {
            meta.WriteByte(0);
            meta.WriteVarUInt(codes.Length > 0 ? (uint)codes[0] : 0u);
            return;
        }

        int bits = max < 2 ? 1 : max < 4 ? 2 : max < 16 ? 4 : max < 256 ? 8 : max < 65536 ? 16 : 32;
        meta.WriteByte((byte)bits);
        int n = codes.Length;

        if (bits < 8)
        {
            int bytes = (int)(((long)n * bits + 7) / 8);
            var dst   = stream.GetSpan(bytes).Slice(0, bytes);
            dst.Clear();
            for (int i = 0; i < n; i++)
            {
                int at = i * bits;
                dst[at >> 3] |= (byte)(codes[i] << (at & 7));
            }
            stream.Advance(bytes);
            return;
        }

        int width = bits / 8;
        var planes = stream.GetSpan(checked(width * n)).Slice(0, width * n);
        for (int plane = 0; plane < width; plane++)
        {
            var row   = planes.Slice(plane * n, n);
            int shift = plane * 8;
            for (int i = 0; i < n; i++) row[i] = (byte)(codes[i] >> shift);
        }
        stream.Advance(width * n);
    }

    /// <param name="limit">Every value must be below it: a code is an index, and an index out of range is corrupt data.</param>
    public static void DecodeCodes(ReadOnlySpan<byte> meta, ReadOnlySpan<byte> stream, Span<int> dst, int limit)
    {
        var r    = new ByteReader(meta);
        int bits = r.ReadByte();
        int n    = dst.Length;

        if (bits == 0)
        {
            int one = r.ReadCount(int.MaxValue);
            if (n > 0 && one >= limit) throw OutOfRange(one, limit);
            if (stream.Length != 0) throw new InvalidDataException("A column of one repeated value carries a stream.");
            dst.Fill(one);
            return;
        }

        if (bits is 1 or 2 or 4)
        {
            if (stream.Length != (int)(((long)n * bits + 7) / 8))
                throw new InvalidDataException($"A column of {n} values of {bits} bits holds {stream.Length} bytes.");
            int mask = (1 << bits) - 1;
            for (int i = 0; i < n; i++)
            {
                int at = i * bits;
                dst[i] = (stream[at >> 3] >> (at & 7)) & mask;
            }
        }
        else if (bits is 8 or 16 or 32)
        {
            int width = bits / 8;
            if ((long)width * n != stream.Length)
                throw new InvalidDataException($"A column of {n} values of {bits} bits holds {stream.Length} bytes.");
            dst.Clear();
            for (int plane = 0; plane < width; plane++)
            {
                var row   = stream.Slice(plane * n, n);
                int shift = plane * 8;
                for (int i = 0; i < n; i++) dst[i] |= row[i] << shift;
            }
        }
        else throw new InvalidDataException($"A column packs its values in {bits} bits, which this version does not know.");

        for (int i = 0; i < n; i++)
            if ((uint)dst[i] >= (uint)limit) throw OutOfRange(dst[i], limit);
    }

    private static InvalidDataException OutOfRange(int value, int limit) =>
        new($"A page refers to entry {value} of a table of {limit}.");

    // ── Flags: a boolean column, or which rows carry a value ─────────────────

    public const byte BitsMixed    = 0;
    public const byte BitsAllClear = 1;
    public const byte BitsAllSet   = 2;

    /// <summary>meta: u8 (<see cref="BitsMixed"/>, all clear, all set). stream: one bit per value from the low bit up, when mixed.</summary>
    public static void EncodeBits(ReadOnlySpan<byte> flags, PooledBytes meta, PooledBytes stream)
    {
        int set = 0;
        for (int i = 0; i < flags.Length; i++) set += flags[i] & 1;

        if (set == 0 || set == flags.Length)
        {
            meta.WriteByte(set == 0 ? BitsAllClear : BitsAllSet);
            return;
        }

        meta.WriteByte(BitsMixed);
        int bytes = (flags.Length + 7) / 8;
        var dst   = stream.GetSpan(bytes).Slice(0, bytes);
        dst.Clear();
        for (int i = 0; i < flags.Length; i++)
            dst[i >> 3] |= (byte)((flags[i] & 1) << (i & 7));
        stream.Advance(bytes);
    }

    /// <summary>The flags as 64-bit words, the bits past <paramref name="count"/> clear. Returns how many are set.</summary>
    public static int DecodeBits(ReadOnlySpan<byte> meta, ReadOnlySpan<byte> stream, int count, Span<ulong> words)
    {
        var  r    = new ByteReader(meta);
        byte kind = r.ReadByte();
        words.Clear();

        switch (kind)
        {
            case BitsAllClear:
                if (stream.Length != 0) throw new InvalidDataException("A column of flags all clear carries a stream.");
                return 0;

            case BitsAllSet:
                if (stream.Length != 0) throw new InvalidDataException("A column of flags all set carries a stream.");
                for (int i = 0; i < count >> 6; i++) words[i] = ulong.MaxValue;
                if ((count & 63) != 0) words[count >> 6] = (1UL << (count & 63)) - 1;
                return count;

            case BitsMixed:
            {
                if (stream.Length != (count + 7) / 8)
                    throw new InvalidDataException($"A column of {count} flags holds {stream.Length} bytes.");
                int set = 0;
                for (int i = 0; i < stream.Length; i++)
                {
                    words[i >> 3] |= (ulong)stream[i] << ((i & 7) * 8);
                }
                if ((count & 63) != 0) words[count >> 6] &= (1UL << (count & 63)) - 1;
                for (int i = 0; i < (count + 63) >> 6; i++) set += BitOperations.PopCount(words[i]);
                return set;
            }

            default:
                throw new InvalidDataException("A column of flags names a layout this version does not know.");
        }
    }

    // ── Doubles ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Most numbers in logs are decimals with a few places (12.5 ms, 99.95): times ten to some power
    /// they are integers, and integers pack. A column takes that road only when every value comes
    /// back with the same bits; otherwise its bits go as they are, in eight planes.
    ///
    /// <para>Returns the power of ten, or -1 for bits as they are. meta, scaled: u8 exponent, then the
    /// meta of <see cref="EncodeInts"/>. meta, as they are: empty.</para>
    /// </summary>
    public static int EncodeDoubles(ReadOnlySpan<long> bits, Pooled<long> scratch, Pooled<long> scratch2,
                                    PooledBytes meta, PooledBytes stream)
    {
        int exponent = 0;
        for (int i = 0; i < bits.Length && exponent >= 0; i++)
        {
            double v = BitConverter.Int64BitsToDouble(bits[i]);
            while (!TryScale(v, exponent, out _))
            {
                if (++exponent > MaxDecimalExponent)
                {
                    exponent = -1;
                    break;
                }
            }
        }

        if (exponent >= 0)
        {
            var scaled = scratch.Resize(bits.Length);
            for (int i = 0; i < bits.Length; i++)
            {
                if (!TryScale(BitConverter.Int64BitsToDouble(bits[i]), exponent, out scaled[i]))
                {
                    exponent = -1;
                    break;
                }
            }
        }

        if (exponent < 0)
        {
            WritePlanes(bits, 0, 8, stream);
            return -1;
        }

        meta.WriteByte((byte)exponent);
        EncodeInts(scratch.Span, tryDelta: false, scratch2, meta, stream);
        return exponent;
    }

    private static bool TryScale(double value, int exponent, out long scaled)
    {
        double product = value * Pow10[exponent];
        // Past 2^53 an integer is no longer exact as a double; a NaN fails the comparison too.
        if (!(Math.Abs(product) < 9007199254740992.0))
        {
            scaled = 0;
            return false;
        }
        scaled = (long)Math.Round(product);
        return BitConverter.DoubleToInt64Bits(scaled / Pow10[exponent]) == BitConverter.DoubleToInt64Bits(value);
    }

    /// <summary>The bits of each double, from a scaled column.</summary>
    public static void DecodeScaledDoubles(ReadOnlySpan<byte> meta, ReadOnlySpan<byte> stream, Span<long> dst)
    {
        if (meta.Length < 1) throw new InvalidDataException("A column of scaled numbers has no scale.");
        int exponent = meta[0];
        if (exponent > MaxDecimalExponent) throw new InvalidDataException("A column of scaled numbers names a scale this version does not know.");
        DecodeInts(meta.Slice(1), stream, dst);
        double divisor = Pow10[exponent];
        for (int i = 0; i < dst.Length; i++)
            dst[i] = BitConverter.DoubleToInt64Bits(dst[i] / divisor);
    }

    public static void DecodeRawDoubles(ReadOnlySpan<byte> stream, Span<long> dst) => ReadPlanes(stream, 8, dst);
}
