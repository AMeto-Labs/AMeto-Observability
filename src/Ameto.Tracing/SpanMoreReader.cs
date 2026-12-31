using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Ameto.Columnar;

namespace Ameto.Tracing;

/// <summary>
/// A <see cref="SpanMore"/> TAKEN APART: where its texts and maps lie in it, which stay where they are. All of it is looked at before
/// anything is handed out, so that who writes an answer never comes upon something unreadable halfway. One reader serves many
/// spans one after another, and allocates nothing after the first few.
/// </summary>
internal sealed class SpanMoreReader
{
    /// <summary>A part of the bytes that were read.</summary>
    internal readonly record struct Piece(int Start, int Length)
    {
        public bool IsEmpty => Length == 0;

        public ReadOnlySpan<byte> In(ReadOnlySpan<byte> bytes) => bytes.Slice(Start, Length);

        public ReadOnlyMemory<byte> In(ReadOnlyMemory<byte> bytes) => bytes.Slice(Start, Length);
    }

    /// <param name="Offset">Nanoseconds from the span's start, when it was sent with a time.</param>
    /// <param name="Attributes">A map, its head included.</param>
    internal readonly record struct Event(bool HasTime, long Offset, Piece Name, Piece Attributes);

    /// <param name="Ids">Both ids as they lie there.</param>
    /// <param name="Attributes">A map, its head included.</param>
    internal readonly record struct Link(TraceId Trace, SpanId Span, Piece Ids, Piece Attributes);

    [ThreadStatic] private static SpanMoreReader? t_reader;

    /// <summary>The reader of this thread, for a caller that is done with one span before it comes to another.</summary>
    public static SpanMoreReader OfThisThread => t_reader ??= new();

    private readonly List<Event> _events = [];
    private readonly List<Link>  _links  = [];

    /// <summary>Empty when it has none.</summary>
    public Piece StatusText { get; private set; }

    public ReadOnlySpan<Event> Events => CollectionsMarshal.AsSpan(_events);
    public ReadOnlySpan<Link>  Links  => CollectionsMarshal.AsSpan(_links);

    /// <summary>What the sender says that it dropped, and what this server left out.</summary>
    public long SenderDroppedEvents { get; private set; }
    public long SenderDroppedLinks  { get; private set; }
    public long LeftOutEvents       { get; private set; }
    public long LeftOutLinks        { get; private set; }

    /// <summary>Takes one apart. False, and nothing is in it, when it is empty or not laid out as <see cref="SpanMore"/> says.</summary>
    public bool TryRead(ReadOnlySpan<byte> more)
    {
        Clear();
        if (more.IsEmpty) return false;
        if (TryTakeApart(more)) return true;
        Clear();
        return false;
    }

    private void Clear()
    {
        StatusText = default;
        _events.Clear();
        _links.Clear();
        SenderDroppedEvents = SenderDroppedLinks = LeftOutEvents = LeftOutLinks = 0;
    }

    private bool TryTakeApart(ReadOnlySpan<byte> more)
    {
        int at = 0;
        if (!TryReadArrayHeader(more, ref at, out int parts)) return false;
        if (parts > 0 && !TryReadStatus(more, ref at)) return false;
        if (parts > 1 && !TryReadEvents(more, ref at)) return false;
        if (parts > 2 && !TryReadLinks(more, ref at))  return false;
        for (int part = 3; part < Math.Min(parts, 7); part++)                  // what comes behind them, this reader does not know
        {
            if (!MsgPackCanon.TryReadInt(more, ref at, out long count)) return false;
            switch (part)
            {
                case 3:  SenderDroppedEvents = count; break;
                case 4:  SenderDroppedLinks  = count; break;
                case 5:  LeftOutEvents       = count; break;
                default: LeftOutLinks        = count; break;
            }
        }
        return true;
    }

    private bool TryReadStatus(ReadOnlySpan<byte> more, ref int at)
    {
        if (TryReadNil(more, ref at)) return true;
        if (!TryReadText(more, ref at, out var text)) return false;
        StatusText = text;
        return true;
    }

    private bool TryReadEvents(ReadOnlySpan<byte> more, ref int at)
    {
        if (!TryReadArrayHeader(more, ref at, out int count)) return false;
        for (int i = 0; i < count; i++)
        {
            long offset  = 0;
            if (!IsArrayOf(3, more, ref at)) return false;
            bool hasTime = !TryReadNil(more, ref at);
            if (hasTime && !MsgPackCanon.TryReadInt(more, ref at, out offset)) return false;
            if (!TryReadText(more, ref at, out var name) || !TryReadMap(more, ref at, out var attributes)) return false;
            _events.Add(new Event(hasTime, offset, name, attributes));
        }
        return true;
    }

    private bool TryReadLinks(ReadOnlySpan<byte> more, ref int at)
    {
        if (!TryReadArrayHeader(more, ref at, out int count)) return false;
        for (int i = 0; i < count; i++)
        {
            if (!IsArrayOf(3, more, ref at)) return false;
            int from = at;
            if (!TryReadId(more, ref at, 16, out var trace) || !TryReadId(more, ref at, 8, out var span)) return false;
            var ids = new Piece(from, at - from);
            if (!TryReadMap(more, ref at, out var attributes)) return false;
            _links.Add(new Link(TraceId.Parse(trace.In(more)), SpanId.Parse(span.In(more)), ids, attributes));
        }
        return true;
    }

    /// <summary>Whether an event is an exception.</summary>
    public static bool IsException(ReadOnlySpan<byte> more, in Event e) => e.Name.In(more).SequenceEqual(SpanMore.ExceptionEvent);

    /// <summary>The text a map has under a key; empty when it has none, or something else than a text.</summary>
    public static Piece TextOf(ReadOnlySpan<byte> more, Piece map, ReadOnlySpan<byte> key)
    {
        int at = map.Start;
        if (!MsgPackCanon.TryReadMapHeader(more, ref at, out int pairs)) return default;
        for (int i = 0; i < pairs; i++)
        {
            if (!TryReadText(more, ref at, out var name)) return default;
            if (name.In(more).SequenceEqual(key)) return TryReadText(more, ref at, out var text) ? text : default;
            if (!MsgPackCanon.TrySkip(more, ref at)) return default;
        }
        return default;
    }

    private static bool TryReadNil(ReadOnlySpan<byte> more, ref int at)
    {
        if ((uint)at >= (uint)more.Length || more[at] != MsgPackCanon.Nil) return false;
        at++;
        return true;
    }

    private static bool TryReadText(ReadOnlySpan<byte> more, ref int at, out Piece text)
    {
        bool isText = MsgPackCanon.TryReadString(more, ref at, out int start, out int length);
        text = new Piece(start, length);
        return isText;
    }

    private static bool TryReadMap(ReadOnlySpan<byte> more, ref int at, out Piece map)
    {
        int from = at, head = at;
        map = default;
        if (!MsgPackCanon.TryReadMapHeader(more, ref head, out _) || !MsgPackCanon.TrySkip(more, ref at)) return false;
        map = new Piece(from, at - from);
        return true;
    }

    private static bool TryReadId(ReadOnlySpan<byte> more, ref int at, int length, out Piece id)
    {
        id = new Piece(at + 2, length);
        if (more.Length - at < 2 + length || more[at] != 0xC4 || more[at + 1] != length) return false;
        at += 2 + length;
        return true;
    }

    private static bool IsArrayOf(int count, ReadOnlySpan<byte> more, ref int at) => TryReadArrayHeader(more, ref at, out int has) && has == count;

    private static bool TryReadArrayHeader(ReadOnlySpan<byte> more, ref int at, out int count)
    {
        count = 0;
        if ((uint)at >= (uint)more.Length) return false;
        if (more[at] is >= 0x90 and <= 0x9F)
        {
            count = more[at++] & 0x0F;
            return true;
        }
        if (more[at] != 0xDC || more.Length - at < 3) return false;           // no part of it is longer
        count = BinaryPrimitives.ReadUInt16BigEndian(more[(at + 1)..]);
        at   += 3;
        return true;
    }
}
