using System.Buffers;
using MessagePack;
using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>
/// What a store may hand over of a span to a reader that said what it looks at: the span, and of its attributes no others
/// (<see cref="SpanFields.AttributesOf"/>).
/// </summary>
internal static class NarrowedSpan
{
    public static SpanEvent To(SpanEvent span, IReadOnlyCollection<string>? properties)
    {
        if (SpanFields.AttributesOf(properties) is not { } keys) return span;
        return new SpanEvent().Fill(
            span.TraceIdHi, span.TraceIdLo, span.SpanId, span.ParentSpanId, (span.Timestamp - DateTimeOffset.UnixEpoch).Ticks * 100,
            span.DurationNanos, span.MessageTemplate, span.ServiceName ?? "", span.Status, span.Kind, Only(span.RawProperties, keys));
    }

    private static ReadOnlyMemory<byte> Only(ReadOnlyMemory<byte> map, IReadOnlyCollection<string> keys)
    {
        if (map.IsEmpty) return map;
        var reader = new MessagePackReader(map);
        var pairs  = new List<ReadOnlyMemory<byte>>();
        for (int left = reader.ReadMapHeader(); left > 0; left--)
        {
            int start = (int)reader.Consumed;
            string key = reader.ReadString()!;
            reader.Skip();
            if (keys.Contains(key)) pairs.Add(map[start..(int)reader.Consumed]);
        }
        if (pairs.Count == 0) return default;

        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteMapHeader(pairs.Count);
        foreach (var pair in pairs) writer.WriteRaw(pair.Span);
        writer.Flush();
        return buffer.WrittenMemory;
    }
}
