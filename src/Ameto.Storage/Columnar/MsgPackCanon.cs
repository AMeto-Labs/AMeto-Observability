using System.Buffers.Binary;

namespace Ameto.Storage.Columnar;

/// <summary>
/// The one MessagePack spelling of a value that a page rebuilds, and the readers that accept only it.
///
/// <para>A page stores a property value by its meaning (the integer 5, the string "abc") and writes
/// the bytes again when the event is read. MessagePack has several spellings for one value (5 as
/// <c>05</c>, <c>cc 05</c>, <c>d2 00 00 00 05</c>, …), and an event must come back byte for byte as it
/// was stored: the filter, the index and the JSON writer all read those bytes. So a value goes into
/// a typed column only when its bytes are exactly what <c>Write…</c> here produces for it; any other
/// spelling is kept whole, as bytes. The readers below return false for it, and for a value cut short,
/// and leave the position where it was.</para>
///
/// <para>The spelling is the shortest one, positive integers in the unsigned family: what
/// MessagePack-CSharp's writer and the OTLP path of this server produce.</para>
/// </summary>
internal static class MsgPackCanon
{
    public const byte Nil       = 0xc0;
    public const byte False     = 0xc2;
    public const byte True      = 0xc3;
    public const byte Float64   = 0xcb;

    // ── Readers ──────────────────────────────────────────────────────────────

    public static bool TryReadMapHeader(ReadOnlySpan<byte> s, ref int pos, out int count)
    {
        count = 0;
        if ((uint)pos >= (uint)s.Length) return false;
        byte b = s[pos];
        if (b is >= 0x80 and <= 0x8f)
        {
            count = b & 0x0f;
            pos += 1;
            return true;
        }
        if (b == 0xde)
        {
            if (s.Length - pos < 3) return false;
            int n = BinaryPrimitives.ReadUInt16BigEndian(s.Slice(pos + 1));
            if (n <= 15) return false;
            count = n;
            pos += 3;
            return true;
        }
        if (b == 0xdf)
        {
            if (s.Length - pos < 5) return false;
            uint n = BinaryPrimitives.ReadUInt32BigEndian(s.Slice(pos + 1));
            if (n <= ushort.MaxValue || n > int.MaxValue) return false;
            count = (int)n;
            pos += 5;
            return true;
        }
        return false;
    }

    /// <summary>A string header and its bytes; <paramref name="start"/> is where the bytes begin.</summary>
    public static bool TryReadString(ReadOnlySpan<byte> s, ref int pos, out int start, out int length)
    {
        start = 0;
        length = 0;
        if ((uint)pos >= (uint)s.Length) return false;
        byte b = s[pos];
        int header;
        long n;
        if (b is >= 0xa0 and <= 0xbf)
        {
            header = 1;
            n = b & 0x1f;
        }
        else if (b == 0xd9)
        {
            if (s.Length - pos < 2) return false;
            header = 2;
            n = s[pos + 1];
            if (n <= 31) return false;
        }
        else if (b == 0xda)
        {
            if (s.Length - pos < 3) return false;
            header = 3;
            n = BinaryPrimitives.ReadUInt16BigEndian(s.Slice(pos + 1));
            if (n <= byte.MaxValue) return false;
        }
        else if (b == 0xdb)
        {
            if (s.Length - pos < 5) return false;
            header = 5;
            n = BinaryPrimitives.ReadUInt32BigEndian(s.Slice(pos + 1));
            if (n <= ushort.MaxValue) return false;
        }
        else return false;

        if (n > s.Length - pos - header) return false;
        start  = pos + header;
        length = (int)n;
        pos    = start + length;
        return true;
    }

    /// <summary>An integer that fits <see cref="long"/>, in its shortest spelling.</summary>
    public static bool TryReadInt(ReadOnlySpan<byte> s, ref int pos, out long value)
    {
        value = 0;
        if ((uint)pos >= (uint)s.Length) return false;
        byte b = s[pos];
        if (b <= 0x7f)
        {
            value = b;
            pos += 1;
            return true;
        }
        if (b >= 0xe0)
        {
            value = (sbyte)b;
            pos += 1;
            return true;
        }

        int left = s.Length - pos - 1;
        var body = s.Slice(pos + 1);
        switch (b)
        {
            case 0xcc:
                if (left < 1 || body[0] <= 0x7f) return false;
                value = body[0];
                pos += 2;
                return true;
            case 0xcd:
                if (left < 2) return false;
                value = BinaryPrimitives.ReadUInt16BigEndian(body);
                if (value <= byte.MaxValue) return false;
                pos += 3;
                return true;
            case 0xce:
                if (left < 4) return false;
                value = BinaryPrimitives.ReadUInt32BigEndian(body);
                if (value <= ushort.MaxValue) return false;
                pos += 5;
                return true;
            case 0xcf:
            {
                if (left < 8) return false;
                ulong u = BinaryPrimitives.ReadUInt64BigEndian(body);
                if (u <= uint.MaxValue || u > long.MaxValue) return false;
                value = (long)u;
                pos += 9;
                return true;
            }
            case 0xd0:
                if (left < 1) return false;
                value = (sbyte)body[0];
                if (value >= -32) return false;
                pos += 2;
                return true;
            case 0xd1:
                if (left < 2) return false;
                value = BinaryPrimitives.ReadInt16BigEndian(body);
                if (value >= sbyte.MinValue) return false;
                pos += 3;
                return true;
            case 0xd2:
                if (left < 4) return false;
                value = BinaryPrimitives.ReadInt32BigEndian(body);
                if (value >= short.MinValue) return false;
                pos += 5;
                return true;
            case 0xd3:
                if (left < 8) return false;
                value = BinaryPrimitives.ReadInt64BigEndian(body);
                if (value >= int.MinValue) return false;
                pos += 9;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Steps over one value of any kind and any spelling. False when it is cut short or uses the byte
    /// MessagePack never assigned (<c>c1</c>).
    ///
    /// <para>No recursion: a value nested a million arrays deep is walked with a counter of the values
    /// still owed, so the depth of what a sender wrote costs no stack here.</para>
    /// </summary>
    public static bool TrySkip(ReadOnlySpan<byte> s, ref int pos)
    {
        int  p    = pos;
        long owed = 1;
        while (owed > 0)
        {
            if ((uint)p >= (uint)s.Length) return false;
            byte b = s[p++];
            owed--;
            long payload = 0;

            if (b <= 0x7f || b >= 0xe0) continue;
            if (b <= 0x8f) { owed += 2 * (b & 0x0f); continue; }
            if (b <= 0x9f) { owed += b & 0x0f; continue; }
            if (b <= 0xbf) payload = b & 0x1f;
            else
            {
                int left = s.Length - p;
                switch (b)
                {
                    case 0xc0: case 0xc2: case 0xc3: continue;
                    case 0xc1: return false;
                    case 0xc4: case 0xd9:
                        if (left < 1) return false;
                        payload = s[p]; p += 1; break;
                    case 0xc5: case 0xda:
                        if (left < 2) return false;
                        payload = BinaryPrimitives.ReadUInt16BigEndian(s.Slice(p)); p += 2; break;
                    case 0xc6: case 0xdb:
                        if (left < 4) return false;
                        payload = BinaryPrimitives.ReadUInt32BigEndian(s.Slice(p)); p += 4; break;
                    case 0xc7:
                        if (left < 1) return false;
                        payload = s[p] + 1L; p += 1; break;
                    case 0xc8:
                        if (left < 2) return false;
                        payload = BinaryPrimitives.ReadUInt16BigEndian(s.Slice(p)) + 1L; p += 2; break;
                    case 0xc9:
                        if (left < 4) return false;
                        payload = BinaryPrimitives.ReadUInt32BigEndian(s.Slice(p)) + 1L; p += 4; break;
                    case 0xca: payload = 4; break;
                    case 0xcb: payload = 8; break;
                    case 0xcc: payload = 1; break;
                    case 0xcd: payload = 2; break;
                    case 0xce: payload = 4; break;
                    case 0xcf: payload = 8; break;
                    case 0xd0: payload = 1; break;
                    case 0xd1: payload = 2; break;
                    case 0xd2: payload = 4; break;
                    case 0xd3: payload = 8; break;
                    case 0xd4: payload = 2; break;
                    case 0xd5: payload = 3; break;
                    case 0xd6: payload = 5; break;
                    case 0xd7: payload = 9; break;
                    case 0xd8: payload = 17; break;
                    case 0xdc:
                        if (left < 2) return false;
                        owed += BinaryPrimitives.ReadUInt16BigEndian(s.Slice(p)); p += 2; continue;
                    case 0xdd:
                        if (left < 4) return false;
                        owed += BinaryPrimitives.ReadUInt32BigEndian(s.Slice(p)); p += 4; continue;
                    case 0xde:
                        if (left < 2) return false;
                        owed += 2L * BinaryPrimitives.ReadUInt16BigEndian(s.Slice(p)); p += 2; continue;
                    case 0xdf:
                        if (left < 4) return false;
                        owed += 2L * BinaryPrimitives.ReadUInt32BigEndian(s.Slice(p)); p += 4; continue;
                }
            }

            if (payload > s.Length - p) return false;
            p += (int)payload;
        }
        pos = p;
        return true;
    }

    // ── Writers ──────────────────────────────────────────────────────────────

    public static void WriteMapHeader(PooledBytes dst, int count)
    {
        if (count <= 15) dst.WriteByte((byte)(0x80 | count));
        else if (count <= ushort.MaxValue)
        {
            var span = dst.GetSpan(3);
            span[0] = 0xde;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(1), (ushort)count);
            dst.Advance(3);
        }
        else
        {
            var span = dst.GetSpan(5);
            span[0] = 0xdf;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(1), (uint)count);
            dst.Advance(5);
        }
    }

    public static void WriteString(PooledBytes dst, ReadOnlySpan<byte> utf8)
    {
        int n = utf8.Length;
        var span = dst.GetSpan(5 + n);
        int header;
        if (n <= 31)
        {
            span[0] = (byte)(0xa0 | n);
            header = 1;
        }
        else if (n <= byte.MaxValue)
        {
            span[0] = 0xd9;
            span[1] = (byte)n;
            header = 2;
        }
        else if (n <= ushort.MaxValue)
        {
            span[0] = 0xda;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(1), (ushort)n);
            header = 3;
        }
        else
        {
            span[0] = 0xdb;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(1), (uint)n);
            header = 5;
        }
        utf8.CopyTo(span.Slice(header));
        dst.Advance(header + n);
    }

    public static void WriteInt(PooledBytes dst, long value)
    {
        var span = dst.GetSpan(9);
        int n;
        if (value >= 0)
        {
            if (value <= 0x7f) { span[0] = (byte)value; n = 1; }
            else if (value <= byte.MaxValue) { span[0] = 0xcc; span[1] = (byte)value; n = 2; }
            else if (value <= ushort.MaxValue) { span[0] = 0xcd; BinaryPrimitives.WriteUInt16BigEndian(span.Slice(1), (ushort)value); n = 3; }
            else if (value <= uint.MaxValue) { span[0] = 0xce; BinaryPrimitives.WriteUInt32BigEndian(span.Slice(1), (uint)value); n = 5; }
            else { span[0] = 0xcf; BinaryPrimitives.WriteUInt64BigEndian(span.Slice(1), (ulong)value); n = 9; }
        }
        else
        {
            if (value >= -32) { span[0] = (byte)value; n = 1; }
            else if (value >= sbyte.MinValue) { span[0] = 0xd0; span[1] = (byte)value; n = 2; }
            else if (value >= short.MinValue) { span[0] = 0xd1; BinaryPrimitives.WriteInt16BigEndian(span.Slice(1), (short)value); n = 3; }
            else if (value >= int.MinValue) { span[0] = 0xd2; BinaryPrimitives.WriteInt32BigEndian(span.Slice(1), (int)value); n = 5; }
            else { span[0] = 0xd3; BinaryPrimitives.WriteInt64BigEndian(span.Slice(1), value); n = 9; }
        }
        dst.Advance(n);
    }

    /// <summary>A float64 from its bits, so a NaN keeps its payload and a negative zero its sign.</summary>
    public static void WriteDoubleBits(PooledBytes dst, long bits)
    {
        var span = dst.GetSpan(9);
        span[0] = Float64;
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(1), bits);
        dst.Advance(9);
    }
}
