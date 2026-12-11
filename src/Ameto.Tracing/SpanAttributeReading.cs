using System.Buffers;
using MessagePack;

namespace Ameto.Tracing;

/// <summary>One attribute of a span as the engine reads it: the key, and the msgpack bytes of the value that counts.</summary>
public readonly record struct SpanAttributeEntry(string Key, ReadOnlyMemory<byte> Value);

/// <summary>
/// A span's attributes as the TraceQL engine reads them, for a reader outside the engine that has
/// to agree with it: the AI tools hide a value under the same key a query compares, and a key read
/// two ways is a value hidden under one and compared under the other.
///
/// <para><b>Not the dictionary.</b> <see cref="SpanRecord.Attributes"/> memoises a decoded map on a
/// hot-tier record, about two and a half times the blob's size, for as long as the tier holds it.
/// These read the bytes and keep nothing.</para>
/// </summary>
public static class SpanAttributeReading
{
    /// <summary>
    /// The span's attribute map as msgpack: its own bytes, or — for a record built from a
    /// dictionary — the bytes a flush would store for it, so that what the reader sees is what the
    /// same span reads as once it is in a segment. Empty when the span has no attributes.
    /// </summary>
    public static ReadOnlyMemory<byte> BlobOf(SpanRecord span)
    {
        if (!span.AttributesBytes.IsEmpty) return span.AttributesBytes;
        if (span.Attributes is not { Count: > 0 } map) return ReadOnlyMemory<byte>.Empty;

        var buffer = new ArrayBufferWriter<byte>(256);
        var writer = new MessagePackWriter(buffer);
        Storage.SpanWriter.WriteAttributes(ref writer, map);
        writer.Flush();
        return buffer.WrittenMemory;
    }

    /// <summary>
    /// Every key of the map once, in the order of its first copy, with the value of its LAST copy —
    /// the one a TraceQL predicate compares (<see cref="SpanAttributeBlob.TryFind"/> walks on past a
    /// match, so that a span attribute shadows a resource attribute of the same key). Keys are told
    /// apart by their UTF-8 bytes, as the engine looks them up; a key that is msgpack nil is one no
    /// query can name, and is left out.
    ///
    /// <para>False, with <paramref name="into"/> empty, when the bytes are not one readable msgpack
    /// map: the engine cannot read a key out of such a map either, and answers every question about
    /// it with "absent".</para>
    /// </summary>
    public static bool TryReadEffective(ReadOnlyMemory<byte> blob, List<SpanAttributeEntry> into)
    {
        into.Clear();
        if (blob.IsEmpty) return true;
        try
        {
            var reader = new MessagePackReader(blob);
            int count  = reader.ReadMapHeader();

            // By the key's bytes, one char per byte: two keys are one exactly when their bytes are,
            // which a UTF-8 decode would not promise for bytes that are not UTF-8.
            var first = new Dictionary<string, int>(count, StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                if (reader.ReadStringSequence() is not { } keySequence)
                {
                    reader.Skip();   // a nil key: no query can name it
                    continue;
                }

                byte[] keyBytes = keySequence.ToArray();
                int start = (int)reader.Consumed;
                reader.Skip();
                var value = blob[start..(int)reader.Consumed];

                string identity = System.Text.Encoding.Latin1.GetString(keyBytes);
                if (first.TryGetValue(identity, out int at))
                    into[at] = into[at] with { Value = value };
                else
                {
                    first[identity] = into.Count;
                    into.Add(new SpanAttributeEntry(System.Text.Encoding.UTF8.GetString(keyBytes), value));
                }
            }
            return true;
        }
        catch (Exception)
        {
            // Whatever the reader throws on, as the engine's own walk takes it: not a map it reads.
            into.Clear();
            return false;
        }
    }
}
