using Ameto.Columnar;
using MessagePack;

namespace Ameto.Tracing;

/// <summary>
/// WHAT A SPAN HAS BESIDES ITS ATTRIBUTES: the text of its status, its events — an exception is one of them — and its
/// links to other spans. Few spans have any, so all of it is ONE piece of msgpack beside the attributes, empty for a
/// span without, and everything between the parsers and the answer carries it without looking in: the ring, the log, the
/// memory, a page of a file.
///
/// <code>
/// [ status text | nil,
///   [ event, … ],                     event = [ nanoseconds from the span's start | nil, name, { attributes } ]
///   [ link, … ],                      link  = [ trace id (16 bytes), span id (8 bytes), { attributes } ]
///   events the SENDER dropped,        as it says itself
///   links the SENDER dropped,
///   events THIS SERVER left out,      what was over the bounds of a span
///   links THIS SERVER left out ]
/// </code>
///
/// <para>It ends behind the last of these that says something: a status text alone is an array of one. A reader passes by
/// what it does not know behind them.</para>
///
/// <para>The events lie in the order they were sent, whatever was left out between them. Ids are big-endian, as on the
/// wire. A time is an offset because the span has its start already, and small numbers are short ones; an event sent with no time has nil.</para>
/// </summary>
public static class SpanMore
{
    /// <summary>The name of the event that is an exception, as OpenTelemetry has it.</summary>
    public static ReadOnlySpan<byte> ExceptionEvent => "exception"u8;

    /// <summary>The attributes of that event: the type of the exception, its message, its stack.</summary>
    public static ReadOnlySpan<byte> ExceptionType => "exception.type"u8;

    /// <inheritdoc cref="ExceptionType"/>
    public static ReadOnlySpan<byte> ExceptionMessage => "exception.message"u8;

    /// <inheritdoc cref="ExceptionType"/>
    public static ReadOnlySpan<byte> ExceptionStack => "exception.stacktrace"u8;

    /// <summary>What a read hands out of it, in an array of its own; an empty one for nothing.</summary>
    internal static byte[] Copy(ReadOnlySpan<byte> more, SpanMorePart part) =>
        more.IsEmpty || part == SpanMorePart.None ? []
        : part == SpanMorePart.Whole              ? more.ToArray()
        : BriefOf(more);

    // ── The brief ─────────────────────────────────────────────────────────────

    /// <summary>How many characters of the status text, and of an exception's type and message, are in a brief.</summary>
    internal const int BriefText = 300;

    /// <summary>How many characters of an event's name are.</summary>
    internal const int BriefName = 100;

    /// <summary>How many events are in it with their name and time.</summary>
    internal const int BriefEvents = 32;

    /// <summary>
    /// What the answer about a WHOLE TRACE says of one of its spans, laid out as the whole is: the beginning of the status text; the
    /// events with name and time, no more than <see cref="BriefEvents"/> of them and exceptions before others, the rest as
    /// empty ones that are only there to be counted; the links with their ids; how much was dropped and left out; and no attributes, but for the type
    /// and the message of the first exception, or their beginning.
    ///
    /// <para>A trace may have thousands of spans that failed, each with a stack trace of some kilobytes. Those are read a
    /// span at a time, by whoever looks at the span.</para>
    /// </summary>
    /// <returns>Nothing for what is not laid out as described: it is not worth a trace that cannot be read.</returns>
    internal static byte[] BriefOf(ReadOnlySpan<byte> more)
    {
        var reader = SpanMoreReader.OfThisThread;
        if (!reader.TryRead(more)) return [];

        int parts = reader.LeftOutLinks > 0 ? 7 : reader.LeftOutEvents > 0 ? 6 : reader.SenderDroppedLinks > 0 ? 5 : reader.SenderDroppedEvents > 0 ? 4 : reader.Links.IsEmpty ? 2 : 3;
        using var brief = new PooledBytes(512);
        var w = new MessagePackWriter(brief);
        w.WriteArrayHeader(parts);
        if (reader.StatusText.IsEmpty) w.WriteNil();
        else                           WriteBeginning(ref w, reader.StatusText.In(more), BriefText);
        WriteEvents(ref w, more, reader.Events);
        if (parts > 2) w.WriteArrayHeader(reader.Links.Length);
        foreach (ref readonly var link in reader.Links)
        {
            w.WriteArrayHeader(3);
            w.WriteRaw(link.Ids.In(more));
            w.WriteMapHeader(0);
        }
        if (parts > 3) w.Write(reader.SenderDroppedEvents);
        if (parts > 4) w.Write(reader.SenderDroppedLinks);
        if (parts > 5) w.Write(reader.LeftOutEvents);
        if (parts > 6) w.Write(reader.LeftOutLinks);
        w.Flush();
        return brief.Written.ToArray();
    }

    private static void WriteEvents(ref MessagePackWriter w, ReadOnlySpan<byte> more, ReadOnlySpan<SpanMoreReader.Event> events)
    {
        int exceptions = 0;
        foreach (ref readonly var e in events)
            if (SpanMoreReader.IsException(more, in e)) exceptions++;
        int roomForExceptions = Math.Min(exceptions, BriefEvents), roomForOthers = BriefEvents - roomForExceptions;

        w.WriteArrayHeader(events.Length);
        bool isFirst = true;
        foreach (ref readonly var e in events)
        {
            bool isException = SpanMoreReader.IsException(more, in e);
            ref int room = ref (isException ? ref roomForExceptions : ref roomForOthers);
            w.WriteArrayHeader(3);
            if (room == 0)
            {
                w.WriteNil();
                w.WriteString(ReadOnlySpan<byte>.Empty);
                w.WriteMapHeader(0);
                continue;
            }
            room--;
            if (e.HasTime) w.Write(e.Offset);
            else           w.WriteNil();
            WriteBeginning(ref w, e.Name.In(more), BriefName);
            if (isException && isFirst)
            {
                isFirst = false;
                var type    = SpanMoreReader.TextOf(more, e.Attributes, ExceptionType).In(more);
                var message = SpanMoreReader.TextOf(more, e.Attributes, ExceptionMessage).In(more);
                w.WriteMapHeader((type.IsEmpty ? 0 : 1) + (message.IsEmpty ? 0 : 1));
                WritePair(ref w, ExceptionType, type);
                WritePair(ref w, ExceptionMessage, message);
            }
            else w.WriteMapHeader(0);
        }

        static void WritePair(ref MessagePackWriter w, ReadOnlySpan<byte> key, ReadOnlySpan<byte> text)
        {
            if (text.IsEmpty) return;
            w.WriteString(key);
            WriteBeginning(ref w, text, BriefText);
        }
    }

    /// <summary>The first characters of a text, with a mark that it goes on; all of it when it has no more.</summary>
    private static void WriteBeginning(ref MessagePackWriter w, ReadOnlySpan<byte> utf8, int characters)
    {
        int length = LengthOf(utf8, characters);
        if (length == utf8.Length)
        {
            w.WriteString(utf8);
            return;
        }
        w.WriteStringHeader(length + "…"u8.Length);
        w.WriteRaw(utf8[..length]);
        w.WriteRaw("…"u8);
    }

    /// <summary>How many bytes the first characters of a text take. A character has four at most, so what is not UTF-8 ends as well.</summary>
    private static int LengthOf(ReadOnlySpan<byte> utf8, int characters)
    {
        int most = Math.Min(utf8.Length, characters * 4);
        for (int at = 0, seen = 0; at < most; at++)
            if ((utf8[at] & 0xC0) != 0x80 && seen++ == characters) return at;                // where the next one begins
        return most;
    }
}

/// <summary>How much of what a span has besides its attributes (<see cref="SpanMore"/>) a read hands out with it.</summary>
internal enum SpanMorePart : byte
{
    None,

    /// <summary><see cref="SpanMore.BriefOf"/>: for a whole trace.</summary>
    Brief,

    /// <summary>Byte for byte: for one span.</summary>
    Whole,
}
