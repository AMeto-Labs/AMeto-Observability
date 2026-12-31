using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Ameto.Columnar;
using Ameto.Tracing.Ingestion;

namespace Ameto.Tracing.Storage;

/// <summary>A span read back from the log. What the texts, the attributes and the rest lie in is used again once the call returns.</summary>
internal delegate void LoggedSpan(in SpanHeader span, ReadOnlySpan<byte> name, ReadOnlySpan<byte> service, ReadOnlySpan<byte> attributes, ReadOnlySpan<byte> more);

/// <summary>
/// THE ROWS OF A FRAME of the <see cref="SpanLog"/>. A row is a whole span, and says only THAT it has in common with the row
/// before what it has: the trace, the parent, the service, and the first bytes of its attributes. Those are what its resource
/// says, the same for all spans of a request, and more: over half of the bytes of an ordinary span. What is left is packed by
/// the log.
///
/// <para>The bytes come back as they were given, whatever they are: nothing here reads an attribute, or needs the map to be
/// one. A row is read after the one before it, a frame by itself.</para>
///
/// <code>
///   what     1   the bits of <see cref="Row"/>
///   trace   16   unless it is the row before's
///   id       8
///   parent   8   when it is said
///   start        varint, from the start of the row before (the first from 0)
///   duration     varint
///   kind, status 1 + 1
///   HTTP status  varint, when there is one
///   name         varint, bytes
///   service      varint, bytes; unless it is the row before's
///   attributes   varint: their length; when that is not 0
///                varint: how many bytes AFTER THE HEAD of the map are the row before's, four times that, and which head it is
///                the head of the map, and the bytes that are its own
///   resource     varint: how many bytes of the attributes the resource's are (<see cref="SpanHeader.ResourceByteLength"/>);
///                unless as many as the row before's, or none in the first
///   more         varint, bytes: what the span has besides its attributes (<see cref="SpanMore"/>), when it has something
/// </code>
///
/// <para>A row of version 4 of the log never has the last of these, and is read as any other.</para>
/// </summary>
internal static class SpanLogRows
{
    [Flags]
    private enum Row : byte
    {
        SameTrace     = 1,
        HasParent     = 2,      // one that is neither of the two below
        SameParent    = 4,
        ParentIsLast  = 8,      // the span of the row before
        SameService   = 16,
        HasHttpStatus = 32,
        OtherResource = 64,     // of another length than that of the row before
        HasMore       = 128,
    }

    /// <summary>The most a row takes beside its texts, its attributes and what else it has.</summary>
    public const int MostFixedBytes = 1 + 16 + 8 + 8 + 10 + 10 + 2 + 3 + 5 + 5 + 5 + 5 + 3 + 5;

    /// <summary>Appends rows for the spans of a batch from <paramref name="from"/> on.</summary>
    /// <param name="scratch">Is cleared, and holds the service of the row before: a batch may use its bytes again for the next.</param>
    public static void Write<TBatch>(ref TBatch batch, int from, int count, PooledBytes scratch, PooledBytes to)
        where TBatch : ISpanBatch, allows ref struct
    {
        TraceId trace = default;
        SpanId  id = default, parent = default;
        long    start = 0;
        int     resource = 0;
        bool    isFirst = true;
        scratch.Clear();

        for (int i = from; i < from + count; i++)
        {
            var span    = batch.Header(i);
            var service = batch.ServiceUtf8(i);
            var more    = batch.More(i);

            Row what = 0;
            if (!isFirst && span.TraceId.Equals(trace))                 what |= Row.SameTrace;
            if (!isFirst && service.SequenceEqual(scratch.Written))     what |= Row.SameService;
            if (span.HttpStatusCode != 0)                               what |= Row.HasHttpStatus;
            if (span.ResourceByteLength != resource)                    what |= Row.OtherResource;
            if (!more.IsEmpty)                                          what |= Row.HasMore;
            if (!span.ParentSpanId.IsEmpty)
                what |= span.ParentSpanId.Equals(parent) ? Row.SameParent : span.ParentSpanId.Equals(id) ? Row.ParentIsLast : Row.HasParent;

            to.WriteByte((byte)what);
            if ((what & Row.SameTrace) == 0)
            {
                span.TraceId.WriteTo(to.GetSpan(16));
                to.Advance(16);
            }
            to.WriteInt64((long)span.SpanId.RawValue);
            if ((what & Row.HasParent) != 0) to.WriteInt64((long)span.ParentSpanId.RawValue);
            to.WriteVarInt(unchecked(span.StartTimeUnixNano - start));
            to.WriteVarInt(span.DurationNanos);
            to.WriteByte((byte)span.Kind);
            to.WriteByte((byte)span.Status);
            if ((what & Row.HasHttpStatus) != 0) to.WriteVarInt(span.HttpStatusCode);

            var name = batch.NameUtf8(i);
            to.WriteVarUInt((ulong)name.Length);
            to.Write(name);
            if ((what & Row.SameService) == 0)
            {
                to.WriteVarUInt((ulong)service.Length);
                to.Write(service);
                scratch.Clear();
                scratch.Write(service);
            }

            var attributes = batch.Attributes(i);
            to.WriteVarUInt((ulong)attributes.Length);
            if (attributes.Length > 0)
            {
                int head   = HeadOf(attributes);
                int common = isFirst ? 0 : CommonWith(batch.Attributes(i - 1), attributes[HeadBytes(head)..]);
                to.WriteVarUInt((ulong)common << 2 | (uint)head);
                to.Write(attributes[..HeadBytes(head)]);
                to.Write(attributes[(HeadBytes(head) + common)..]);
            }
            if ((what & Row.OtherResource) != 0) to.WriteVarUInt(span.ResourceByteLength);
            if ((what & Row.HasMore) != 0)
            {
                to.WriteVarUInt((ulong)more.Length);
                to.Write(more);
            }

            (trace, id, parent, start, resource, isFirst) = (span.TraceId, span.SpanId, span.ParentSpanId, span.StartTimeUnixNano, span.ResourceByteLength, false);
        }
    }

    /// <summary>Hands over the spans of a frame, in the order they were written.</summary>
    /// <param name="before">Scratch: the attributes of the row before.</param>
    /// <param name="now">Scratch: the attributes of the row.</param>
    /// <exception cref="InvalidDataException">The rows are not what <see cref="Write"/> makes.</exception>
    public static void Read(ReadOnlySpan<byte> rows, int count, PooledBytes before, PooledBytes now, LoggedSpan each)
    {
        var    row    = new Reader(rows);
        TraceId trace = default;
        SpanId  id = default, parent = default;
        long    start = 0;
        ushort  resource = 0;
        ReadOnlySpan<byte> service = default;
        before.Clear();

        for (int i = 0; i < count; i++)
        {
            var what = (Row)row.Byte();
            if (i == 0 && (what & (Row.SameTrace | Row.SameService | Row.SameParent | Row.ParentIsLast)) != 0)
                throw new InvalidDataException("The first row of a frame of the span log speaks of one before it.");

            if ((what & Row.SameTrace) == 0) trace = TraceId.Parse(row.Bytes(16));
            var last = id;
            id     = new SpanId((ulong)row.Int64());
            parent = (what & Row.HasParent)    != 0 ? new SpanId((ulong)row.Int64())
                   : (what & Row.SameParent)   != 0 ? parent
                   : (what & Row.ParentIsLast) != 0 ? last
                   : default;
            start  = unchecked(start + row.VarInt());

            var span = new SpanHeader
            {
                TraceId           = trace,
                SpanId            = id,
                ParentSpanId      = parent,
                StartTimeUnixNano = start,
                DurationNanos     = row.VarInt(),
                Kind              = (SpanKind)row.Byte(),
                Status            = (SpanStatusCode)row.Byte(),
                HttpStatusCode    = (what & Row.HasHttpStatus) != 0 ? row.Int16() : (short)0,
            };
            var name = row.Text();
            if ((what & Row.SameService) == 0) service = row.Text();

            now.Clear();
            int length = row.Length();
            if (length > 0)
            {
                ulong said   = row.VarUInt();
                int   head   = HeadBytes((int)(said & 3));
                ulong common = said >> 2;

                now.Write(row.Bytes(head));
                if (common > 0)
                {
                    var theirs = before.Written;
                    int from   = theirs.IsEmpty ? 0 : HeadBytes(HeadOf(theirs));
                    if (common > (ulong)(theirs.Length - from)) throw new InvalidDataException("A row of the span log has more in common with the one before than that one has.");
                    now.Write(theirs.Slice(from, (int)common));
                }
                now.Write(row.Bytes(length - head - (int)common));      // less than none, when it has more in common than it has: refused
            }
            if ((what & Row.OtherResource) != 0) resource = row.UInt16();
            span.ResourceByteLength = resource;
            var more = (what & Row.HasMore) != 0 ? row.Text() : default;

            each(in span, name, service, now.Written, more);
            (before, now) = (now, before);
        }
        if (!row.IsAtEnd) throw new InvalidDataException("A frame of the span log goes on after its last row.");
    }

    /// <summary>How many of the first bytes, after the head of the map, two spans have in common.</summary>
    private static int CommonWith(ReadOnlySpan<byte> theirs, ReadOnlySpan<byte> own) =>
        theirs.IsEmpty ? 0 : theirs[HeadBytes(HeadOf(theirs))..].CommonPrefixLength(own);

    /// <summary>
    /// Which head a map has: it says how many pairs there are, so it differs where all pairs of the resource are the same.
    /// 0 for what has none: no map, or one cut off.
    /// </summary>
    private static int HeadOf(ReadOnlySpan<byte> attributes) => attributes[0] switch
    {
        >= 0x80 and <= 0x8F                        => 1,
        0xDE when attributes.Length >= HeadBytes(2) => 2,
        0xDF when attributes.Length >= HeadBytes(3) => 3,
        _                                          => 0,
    };

    private static int HeadBytes(int head) => head switch { 0 => 0, 1 => 1, 2 => 3, _ => 5 };

    /// <summary>Reads the numbers and texts of rows, and never past them.</summary>
    private ref struct Reader(ReadOnlySpan<byte> rows)
    {
        private readonly ReadOnlySpan<byte> _rows = rows;
        private int _at;

        public readonly bool IsAtEnd => _at == _rows.Length;

        public byte Byte() => Bytes(1)[0];

        public long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Bytes(8));

        public ReadOnlySpan<byte> Bytes(int count)
        {
            if ((uint)count > (uint)(_rows.Length - _at)) throw new InvalidDataException("A frame of the span log ends within a row.");
            var bytes = _rows.Slice(_at, count);
            _at += count;
            return bytes;
        }

        public ulong VarUInt()
        {
            ulong value = 0;
            for (int shift = 0; shift < 64; shift += 7)
            {
                byte next = Byte();
                value |= (ulong)(next & 0x7F) << shift;
                if (next < 0x80) return value;
            }
            throw new InvalidDataException("A number in the span log goes on for more than ten bytes.");
        }

        public long VarInt()
        {
            ulong value = VarUInt();
            return (long)(value >> 1) ^ -(long)(value & 1);
        }

        public short Int16()
        {
            long value = VarInt();
            return value is >= short.MinValue and <= short.MaxValue ? (short)value : throw new InvalidDataException("An HTTP status in the span log is no such number.");
        }

        public ushort UInt16()
        {
            ulong value = VarUInt();
            return value <= ushort.MaxValue ? (ushort)value : throw new InvalidDataException("The length of a resource in the span log is no such number.");
        }

        /// <summary>A length of bytes that follow, or are partly the row before's.</summary>
        public int Length()
        {
            ulong length = VarUInt();
            return length <= int.MaxValue ? (int)length : throw new InvalidDataException("A length in the span log is more than an array can have.");
        }

        public ReadOnlySpan<byte> Text() => Bytes(Length());
    }
}
