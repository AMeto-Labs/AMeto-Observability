using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// Some columns under one checksum, each named by a number: what every part of a segment file but its
/// pages of spans is kept as. It is a page of the shared format whose chunks are all
/// <see cref="ChunkKind.TableColumn"/>; what a column holds, and how many values belong in it, the
/// part it is in says.
/// </summary>
internal sealed class SpanTable : ColumnPage
{
    private readonly Strings _strings = new();
    private readonly Pooled<long> _one = new();

    public SpanTable() : base(1UL << (int)ChunkKind.TableColumn) { }

    protected override void Forget()
    {
        base.Forget();
        _strings.Loaded = false;
    }

    public override void Release()
    {
        base.Release();
        _strings.Dispose();
        _one.Dispose();
    }

    /// <summary>How many values the column has; 0 when it was left out.</summary>
    public int Count(int column) => CountOf(column);

    public ReadOnlySpan<long> Ints(int column, int count, Pooled<long> into)
    {
        LoadInts(column, count, into);
        return into.Span;
    }

    /// <summary>Small numbers, each checked to be under <paramref name="limit"/>.</summary>
    public ReadOnlySpan<int> Codes(int column, int count, int limit, Pooled<int> into)
    {
        LoadCodes(column, count, limit, into);
        return into.Span;
    }

    /// <summary>Values of <paramref name="width"/> bytes each, one after another.</summary>
    public ReadOnlySpan<byte> Fixed(int column, int count, int width, PooledBytes into)
    {
        LoadFixed(column, count, width, into);
        return into.Written;
    }

    /// <summary>The one number the column holds.</summary>
    public long One(int column)
    {
        LoadInts(column, 1, _one);
        return _one[0];
    }

    /// <summary>
    /// Unpacks a column of texts, of which one is held at a time: <see cref="Text"/> reads the one
    /// unpacked last.
    /// </summary>
    public int Texts(int column)
    {
        int count = CountOf(column);
        if (count > 0) LoadStrings(column, count, _strings);
        return count;
    }

    public ReadOnlySpan<byte> Text(int index) => _strings.Get(index);
}
