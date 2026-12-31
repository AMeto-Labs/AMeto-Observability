using System.Text.Json;

namespace Ameto.Tracing;

/// <summary>
/// WHAT A SPAN HAS BESIDES ITS ATTRIBUTES, IN THE ANSWERS. With every span of a whole trace goes a brief of it
/// (<see cref="WriteBrief"/>), and only with the spans that have something: the others are answered as they were before
/// there was any of this. All of it is answered for one span at a time (<see cref="WriteWhole"/>).
///
/// <para>Written straight from the bytes, as <see cref="TraceDetailJson"/> writes the rest of a span. What cannot be read of
/// them is known before a byte is written, and is as if the span had nothing.</para>
/// </summary>
internal static class SpanMoreJson
{
    private static readonly JsonEncodedText PStatusMessage = JsonEncodedText.Encode("statusMessage");
    private static readonly JsonEncodedText PEventCount    = JsonEncodedText.Encode("eventCount");
    private static readonly JsonEncodedText PEvents        = JsonEncodedText.Encode("events");
    private static readonly JsonEncodedText PName          = JsonEncodedText.Encode("name");
    private static readonly JsonEncodedText PAt            = JsonEncodedText.Encode("at");
    private static readonly JsonEncodedText PAttributes    = JsonEncodedText.Encode("attributes");
    private static readonly JsonEncodedText PException     = JsonEncodedText.Encode("exception");
    private static readonly JsonEncodedText PType          = JsonEncodedText.Encode("type");
    private static readonly JsonEncodedText PMessage       = JsonEncodedText.Encode("message");
    private static readonly JsonEncodedText PLinkCount     = JsonEncodedText.Encode("linkCount");
    private static readonly JsonEncodedText PLinks         = JsonEncodedText.Encode("links");
    private static readonly JsonEncodedText PTraceId       = JsonEncodedText.Encode("traceId");
    private static readonly JsonEncodedText PSpanId        = JsonEncodedText.Encode("spanId");
    private static readonly JsonEncodedText PDroppedEvents = JsonEncodedText.Encode("droppedEvents");
    private static readonly JsonEncodedText PDroppedLinks  = JsonEncodedText.Encode("droppedLinks");
    private static readonly JsonEncodedText PLeftOutEvents = JsonEncodedText.Encode("leftOutEvents");
    private static readonly JsonEncodedText PLeftOutLinks  = JsonEncodedText.Encode("leftOutLinks");

    /// <summary>
    /// The members a span of a whole trace has beside the ones that every span has, each only when it says something:
    /// <c>statusMessage</c>; <c>eventCount</c> and <c>events</c>, the first of them with name and time; <c>exception</c>, the type and message of
    /// the first one among them; <c>linkCount</c>. A count of 0 says that there were some, and that none of them is here.
    /// </summary>
    /// <param name="brief">What <see cref="SpanMore.BriefOf"/> made.</param>
    internal static void WriteBrief(Utf8JsonWriter w, ReadOnlyMemory<byte> brief)
    {
        if (brief.IsEmpty) return;
        var bytes  = brief.Span;
        var reader = SpanMoreReader.OfThisThread;
        if (!reader.TryRead(bytes)) return;

        if (!reader.StatusText.IsEmpty) WriteText(w, PStatusMessage, reader.StatusText.In(bytes));
        if (!reader.Events.IsEmpty || reader.SenderDroppedEvents > 0 || reader.LeftOutEvents > 0)
        {
            w.WriteNumber(PEventCount, reader.Events.Length);
            WriteMarks(w, bytes, reader.Events);
        }
        if (!reader.Links.IsEmpty || reader.SenderDroppedLinks > 0 || reader.LeftOutLinks > 0) w.WriteNumber(PLinkCount, reader.Links.Length);
    }

    private static void WriteMarks(Utf8JsonWriter w, ReadOnlySpan<byte> bytes, ReadOnlySpan<SpanMoreReader.Event> events)
    {
        int exception = -1;
        w.WriteStartArray(PEvents);
        for (int i = 0; i < events.Length; i++)
        {
            ref readonly var e = ref events[i];
            if (!e.HasTime && e.Name.IsEmpty) continue;                       // there only to be counted
            if (exception < 0 && SpanMoreReader.IsException(bytes, in e)) exception = i;
            w.WriteStartObject();
            WriteNameAndTime(w, bytes, in e);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        if (exception < 0) return;

        var attributes = events[exception].Attributes;
        w.WriteStartObject(PException);
        WriteText(w, PType,    SpanMoreReader.TextOf(bytes, attributes, SpanMore.ExceptionType).In(bytes));
        WriteText(w, PMessage, SpanMoreReader.TextOf(bytes, attributes, SpanMore.ExceptionMessage).In(bytes));
        w.WriteEndObject();
    }

    /// <summary>All of what one span has, as an object of its own. Every member is there, whatever the span has.</summary>
    internal static void WriteWhole(Utf8JsonWriter w, ReadOnlyMemory<byte> more)
    {
        var bytes  = more.Span;
        var reader = SpanMoreReader.OfThisThread;
        reader.TryRead(bytes);

        w.WriteStartObject();
        if (reader.StatusText.IsEmpty) w.WriteNull(PStatusMessage);
        else                           WriteText(w, PStatusMessage, reader.StatusText.In(bytes));

        w.WriteStartArray(PEvents);
        foreach (ref readonly var e in reader.Events)
        {
            w.WriteStartObject();
            WriteNameAndTime(w, bytes, in e);
            WriteAttributes(w, more, e.Attributes);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        Span<byte> hex = stackalloc byte[32];
        w.WriteStartArray(PLinks);
        foreach (ref readonly var link in reader.Links)
        {
            w.WriteStartObject();
            TraceDetailJson.FormatHex(link.Trace, hex);
            w.WriteString(PTraceId, hex);
            TraceDetailJson.FormatHex(link.Span.RawValue, hex[..16]);
            w.WriteString(PSpanId, hex[..16]);
            WriteAttributes(w, more, link.Attributes);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteNumber(PDroppedEvents, reader.SenderDroppedEvents);
        w.WriteNumber(PDroppedLinks,  reader.SenderDroppedLinks);
        w.WriteNumber(PLeftOutEvents, reader.LeftOutEvents);
        w.WriteNumber(PLeftOutLinks,  reader.LeftOutLinks);
        w.WriteEndObject();
    }

    private static void WriteNameAndTime(Utf8JsonWriter w, ReadOnlySpan<byte> bytes, in SpanMoreReader.Event e)
    {
        WriteText(w, PName, e.Name.In(bytes));
        if (e.HasTime) w.WriteNumber(PAt, e.Offset);
        else           w.WriteNull(PAt);
    }

    private static void WriteAttributes(Utf8JsonWriter w, ReadOnlyMemory<byte> more, SpanMoreReader.Piece attributes)
    {
        w.WritePropertyName(PAttributes);
        TraceDetailJson.WriteMap(w, attributes.In(more));
    }

    /// <summary>A text as it came, which nobody has looked at: what of it is not UTF-8 goes out as the marks a decoder puts there.</summary>
    private static void WriteText(Utf8JsonWriter w, JsonEncodedText property, ReadOnlySpan<byte> utf8)
    {
        if (System.Text.Unicode.Utf8.IsValid(utf8)) w.WriteString(property, utf8);
        else                                        w.WriteString(property, System.Text.Encoding.UTF8.GetString(utf8));
    }
}
