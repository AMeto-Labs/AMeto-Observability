using System.Buffers;   // BuffersExtensions.ToArray for the rare multi-segment string
using System.Text.Json;
using MessagePack;

namespace Ameto.Core.Serialization;

/// <summary>
/// Writes a msgpack property map straight into a <see cref="Utf8JsonWriter"/>, without
/// building the <c>Dictionary&lt;string, object?&gt;</c> in between.
///
/// <para>The query path used to decode every event's properties into a dictionary of
/// boxed values, nested dictionaries and lists — and then hand it to System.Text.Json,
/// which walked it straight back out as text. A CPU profile of the stand under log
/// scrolling put that round trip at ~25% of the process, and the allocations it produced
/// behind most of the GC polling on top of it. Nothing ever read the dictionary; it
/// existed only to be re-serialised.</para>
///
/// <para>Output must match the server's old <c>DynamicObjectConverter</c> exactly (the
/// converter itself is gone from src; its copies live in the parity tests), quirks included:
/// a nil INSIDE an array becomes the string <c>"&lt;null&gt;"</c> (the old reader
/// substituted it while materialising), while a nil map VALUE stays JSON null; and a
/// msgpack binary value renders as <c>"System.Byte[]"</c>, because the old path decoded
/// it to <c>byte[]</c> which the converter had no case for and fell through to
/// <c>ToString()</c>. Both are pinned by parity tests — behaviour is preserved here, not
/// corrected, so this stays a pure performance change.</para>
/// </summary>
public static class MsgPackJsonTranscoder
{
    /// <summary>The literal the old materialiser substituted for a nil array element.</summary>
    private static ReadOnlySpan<byte> NullPlaceholder => "<null>"u8;
    /// <summary>What <c>byte[].ToString()</c> produced when the converter fell through.</summary>
    private static ReadOnlySpan<byte> BinaryPlaceholder => "System.Byte[]"u8;

    /// <summary>
    /// Writes <paramref name="msgpack"/> — expected to be a map — as a JSON object.
    /// Writes an empty object when the payload is empty or not a map, which is what the
    /// dictionary path produced for the same input.
    /// </summary>
    public static void WriteMap(Utf8JsonWriter writer, ReadOnlyMemory<byte> msgpack)
    {
        if (msgpack.IsEmpty) { writer.WriteStartObject(); writer.WriteEndObject(); return; }

        // Memory, not Span: MessagePackReader keeps the buffer, and taking a span here
        // would force a defensive copy of the very payload this class exists to avoid.
        var reader = new MessagePackReader(msgpack);
        if (reader.NextMessagePackType != MessagePackType.Map)
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
            return;
        }
        WriteMapCore(writer, ref reader, nesting: 0);
    }

    private static void WriteMapCore(Utf8JsonWriter writer, ref MessagePackReader reader, int nesting)
    {
        int count = reader.ReadMapHeader();
        writer.WriteStartObject();
        for (int i = 0; i < count; i++)
        {
            WritePropertyName(writer, ref reader);
            WriteValue(writer, ref reader, insideArray: false, nesting);
        }
        writer.WriteEndObject();
    }

    private static void WritePropertyName(Utf8JsonWriter writer, ref MessagePackReader reader)
    {
        if (reader.NextMessagePackType == MessagePackType.String)
        {
            // Write the UTF-8 bytes through — no string materialised for the key.
            var seq = reader.ReadStringSequence();
            if (seq is { } s)
            {
                if (s.IsSingleSegment) writer.WritePropertyName(s.First.Span);
                else                   writer.WritePropertyName(s.ToArray());
                return;
            }
            writer.WritePropertyName(ReadOnlySpan<byte>.Empty);
            return;
        }

        // Non-string key: msgpack allows it, and it is shown under the text ReadScalarAsObject
        // makes of it. The scan and the index skip such a pair (LogEventSerializer.ReadMap,
        // SegmentIndexBuilder.WalkMap): no filter can name it.
        object? key = ReadScalarAsObject(ref reader);
        writer.WritePropertyName(key?.ToString() ?? string.Empty);
    }

    /// <param name="nesting">
    /// The arrays and maps the value lies in, the property map itself not counted: past
    /// <see cref="LogEventSerializer.MaxValueNesting"/> one more is written as the null the dictionary path reads.
    /// </param>
    private static void WriteValue(Utf8JsonWriter writer, ref MessagePackReader reader, bool insideArray, int nesting)
    {
        switch (reader.NextMessagePackType)
        {
            case MessagePackType.Nil:
                reader.ReadNil();
                // Array elements were substituted with "<null>" while materialising;
                // map values kept a real null.
                if (insideArray) writer.WriteStringValue(NullPlaceholder);
                else             writer.WriteNullValue();
                break;

            case MessagePackType.Boolean:
                writer.WriteBooleanValue(reader.ReadBoolean());
                break;

            case MessagePackType.Integer:
                // Mirrors LogEventSerializer.ReadInteger: only a true uint64 above
                // long.MaxValue stays unsigned; everything else goes through Int64.
                if (reader.NextCode == MessagePackCode.UInt64)
                {
                    ulong u = reader.ReadUInt64();
                    if (u <= long.MaxValue) writer.WriteNumberValue((long)u);
                    else                    writer.WriteNumberValue(u);
                }
                else writer.WriteNumberValue(reader.ReadInt64());
                break;

            case MessagePackType.Float:
                double d = reader.ReadDouble();
                if (double.IsFinite(d)) writer.WriteNumberValue(d);
                else                    WriteNonFinite(writer, d);
                break;

            case MessagePackType.String:
            {
                var seq = reader.ReadStringSequence();
                if (seq is { } s)
                {
                    if (s.IsSingleSegment) writer.WriteStringValue(s.First.Span);
                    else                   writer.WriteStringValue(s.ToArray());
                }
                else writer.WriteNullValue();
                break;
            }

            case MessagePackType.Binary:
                reader.Skip();
                writer.WriteStringValue(BinaryPlaceholder);
                break;

            case MessagePackType.Array when nesting < LogEventSerializer.MaxValueNesting:
            {
                int n = reader.ReadArrayHeader();
                writer.WriteStartArray();
                for (int i = 0; i < n; i++) WriteValue(writer, ref reader, insideArray: true, nesting + 1);
                writer.WriteEndArray();
                break;
            }

            case MessagePackType.Map when nesting < LogEventSerializer.MaxValueNesting:
                WriteMapCore(writer, ref reader, nesting + 1);
                break;

            default:
                // Extension / unknown, or nested too deep: the old path skipped it and yielded null.
                reader.Skip();
                if (insideArray) writer.WriteStringValue(NullPlaceholder);
                else             writer.WriteNullValue();
                break;
        }
    }

    /// <summary>
    /// A NaN or an infinity as a string: JSON has no number for it, and <see cref="Utf8JsonWriter"/> throws on one — which
    /// ended the whole answer, so one such property hid every event of the page it was on. The three names are the ones
    /// OTLP/JSON and a CLEF producer (Serilog) send the value under, and the ones the index files it under.
    /// </summary>
    internal static void WriteNonFinite(Utf8JsonWriter writer, double value) =>
        writer.WriteStringValue(double.IsNaN(value) ? "NaN"u8 : value > 0 ? "Infinity"u8 : "-Infinity"u8);

    /// <summary>Reads one scalar for the rare non-string map key.</summary>
    private static object? ReadScalarAsObject(ref MessagePackReader reader) =>
        reader.NextMessagePackType switch
        {
            MessagePackType.Integer => reader.ReadInt64(),
            MessagePackType.Boolean => reader.ReadBoolean(),
            MessagePackType.Float   => reader.ReadDouble(),
            _                       => SkipNull(ref reader),
        };

    private static object? SkipNull(ref MessagePackReader reader)
    {
        reader.Skip();
        return null;
    }
}
