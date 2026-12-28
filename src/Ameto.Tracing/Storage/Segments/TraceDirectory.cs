using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// Which pages of a file have rows of a trace: a number of 32 bits made of its id, and a page,
/// sorted by the number and cut into blocks. Whoever looks one trace up reads the block it would be
/// in; the first number of every block stays in memory.
///
/// <para>32 bits are not the id: of a million traces one in four thousand shares its number with
/// another trace looked for. The page says who it is.</para>
/// </summary>
internal sealed class TraceDirectory : IDisposable
{
    /// <summary>Entries a block. A block is some three kilobytes on disk.</summary>
    public const int BlockEntries = 1024;

    private const int Hashes = 0, Pages = 1;

    private readonly Pooled<ulong> _entries = new();
    private readonly Pooled<long>  _hashes  = new();
    private readonly Pooled<int>   _pages   = new();

    /// <summary>The number a trace is filed under: PART OF THE FORMAT.</summary>
    public static uint HashOf(TraceId id) => (uint)(FilterBits.Mix(id.High ^ FilterBits.Mix(id.Low ^ FilterBits.Odd)) >> 32);

    public int Count => _entries.Count;

    public void Add(TraceId id, int page) => Add(HashOf(id), page);

    public void Add(uint hash, int page) => _entries.Add((ulong)hash << 32 | (uint)page);

    /// <summary>The entries in order, each a number and the page behind it.</summary>
    public ReadOnlySpan<ulong> Sorted()
    {
        _entries.Span.Sort();
        return _entries.Span;
    }

    /// <summary>
    /// Appends the blocks to <paramref name="output"/>, one after another, and the first number and
    /// the length of each to <paramref name="firsts"/> and <paramref name="lengths"/>.
    /// </summary>
    public void WriteTo(PageAssembler table, PooledBytes output, Pooled<long> firsts, Pooled<long> lengths)
    {
        var entries = Sorted();
        for (int from = 0; from < entries.Length; from += BlockEntries)
        {
            var block  = entries.Slice(from, Math.Min(BlockEntries, entries.Length - from));
            var hashes = _hashes.Resize(block.Length);
            var pages  = _pages.Resize(block.Length);
            for (int i = 0; i < block.Length; i++)
            {
                hashes[i] = (long)(block[i] >> 32);
                pages[i]  = (int)(uint)block[i];
            }
            table.Begin();
            table.IntChunk(ChunkKind.TableColumn, Hashes, hashes, tryDelta: true);
            table.CodeChunk(ChunkKind.TableColumn, Pages, pages);
            firsts.Add(hashes[0]);
            lengths.Add(table.Finish(1, 0, 0, output));
        }
    }

    /// <summary>
    /// Reads a block: its numbers in order, and the page behind each, one of the file's
    /// <paramref name="pageCount"/>. Good until the next one is read.
    /// </summary>
    public ReadOnlySpan<long> Read(SpanTable block, int pageCount, out ReadOnlySpan<int> pages)
    {
        int count  = block.Count(Hashes);
        var hashes = block.Ints(Hashes, count, _hashes);
        for (int i = 1; i < hashes.Length; i++)
            if (hashes[i] < hashes[i - 1]) throw new InvalidDataException("A block of a trace directory is not in order.");
        pages = block.Codes(Pages, count, pageCount, _pages);
        return hashes;
    }

    /// <summary>
    /// The first block that can hold <paramref name="hash"/>, of a directory whose blocks begin with
    /// <paramref name="firsts"/>; it and those after it do as long as they begin at or below the
    /// number. Entries of one number may go on from a block into the next.
    /// </summary>
    public static int FirstBlock(ReadOnlySpan<uint> firsts, uint hash)
    {
        int low = 0, high = firsts.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (firsts[middle] < hash) low = middle + 1;
            else high = middle;
        }
        return Math.Max(0, low - 1);
    }

    public void Clear() => _entries.Clear();

    public void Dispose()
    {
        _entries.Dispose();
        _hashes.Dispose();
        _pages.Dispose();
    }
}
