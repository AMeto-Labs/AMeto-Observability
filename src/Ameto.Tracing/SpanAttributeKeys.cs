using System.Text;

namespace Ameto.Tracing;

/// <summary>
/// The keys of the attributes a reader looks at, said to a store that puts a span's map together out of
/// columns: the pairs under other keys it may leave out. What the reader finds under these it would find
/// in the whole map.
/// </summary>
public sealed class SpanAttributeKeys
{
    /// <summary>The most keys worth telling apart. With more of them a map is made whole.</summary>
    internal const int Most = 16;

    private SpanAttributeKeys(byte[][] utf8) => Utf8 = utf8;

    public static SpanAttributeKeys None { get; } = new([]);

    /// <summary>The keys as they stand in a map, each once.</summary>
    internal byte[][] Utf8 { get; }

    /// <summary>Whether a name in a map is one of them.</summary>
    internal bool Has(ReadOnlySpan<byte> name)
    {
        foreach (var key in Utf8)
            if (name.SequenceEqual(key)) return true;
        return false;
    }

    /// <summary>These keys and no others; null, which says any of them, for more than <see cref="Most"/>.</summary>
    public static SpanAttributeKeys? Of(IReadOnlyCollection<string> keys)
    {
        var distinct = new HashSet<string>(keys, StringComparer.Ordinal);
        return distinct.Count > Most ? null : new([.. distinct.Select(Encoding.UTF8.GetBytes)]);
    }
}
