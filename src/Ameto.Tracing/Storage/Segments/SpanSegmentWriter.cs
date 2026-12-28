using System.Runtime.InteropServices;
using Ameto.Columnar;
using Microsoft.Win32.SafeHandles;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// Writes one segment file (<see cref="SegmentFormat"/>): the pages it is given, in their order, and
/// from them the parts that are looked at before a page is.
///
/// <para>What concerns traces that are only partly in the file (their outlines, their calls, where
/// they count in the volume) the writer cannot see from a page. Whoever has the whole of them says
/// it: <see cref="Grid"/>, <see cref="Late"/>, <see cref="Add(TraceOutline)"/>.</para>
///
/// <para>IT HOLDS LITTLE, WHATEVER IT WRITES. The indexes of pages whose every value is another one take
/// half a megabyte each, and a file may have the outlines of a hundred thousand traces: both go to the
/// file as they come, between the pages. Of a file of ordinary spans all indexes are one run, behind
/// the last page.</para>
///
/// <para>NOTHING IS PUBLISHED HERE. The file has the name it was given, a temporary one, and is on
/// the disk when <see cref="Finish"/> returns; the rename is the owner's (<see cref="SpanSegment.MoveTo"/>).
/// Disposed of before that, the writer leaves a file nobody finished, for the owner to delete.</para>
/// </summary>
internal sealed class SpanSegmentWriter : IDisposable
{
    /// <summary>The indexes and the figures of the pages are written when they come to this together, those of some pages one after another.</summary>
    internal const int RunBytes = 1 << 20;

    private readonly string         _path;
    private readonly SafeFileHandle _file;
    private long _at = SegmentFormat.HeaderSize;

    private readonly PageAssembler        _table;
    private readonly SpanPageIndexBuilder _index = new();
    private readonly SpanFigures          _pageFigures = new(), _figures = new();
    private readonly SpanTable            _read = new();
    private readonly TraceDirectory       _directory = new();
    private readonly List<PageEntry>      _pages = [];
    private readonly PooledBytes          _page = new(), _part = new();

    // The run in hand: of the pages from _runBegins on, whose entries say where in it theirs are until it is written.
    private readonly PooledBytes _indexes = new(), _figuresOfPages = new();
    private int _runBegins;

    // The block in hand, and those written.
    private readonly OutlineBlock       _block    = new();
    private readonly List<TraceOutline> _outlines = [];
    private readonly List<OutlineEntry> _blocks   = [];

    /// <summary>The traces of the file counted by time, the corrections of older ones among them.</summary>
    public readonly TraceGrid Grid = new();

    /// <summary>The calls between spans that are not in one page.</summary>
    public readonly LateCalls Late = new();

    /// <summary>The files this one stands for; see <see cref="SegmentFooter.Replaces"/>.</summary>
    public readonly List<string> Replaces = [];

    /// <summary>What came later than which; see <see cref="SegmentFacts.Generation"/>.</summary>
    public long Generation;

    /// <summary>When the spans were first written to a file, the last of them; see <see cref="SegmentFacts.Written"/>.</summary>
    public long Written;

    /// <summary>Of a file made of others, what the last of their terms is counted from; see <see cref="SegmentFacts.TermFrom"/>.</summary>
    public long? TermFrom;

    /// <param name="path">A name nothing has yet.</param>
    public SpanSegmentWriter(string path, int zstdQuality)
    {
        _table = new PageAssembler(zstdQuality);
        _path  = path;
        _file  = File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete);
    }

    public int PageCount => _pages.Count;

    /// <summary>Writes the page <paramref name="page"/> has been filled with, and empties it for the next.</summary>
    public void Add(SpanPageBuilder page)
    {
        var entry = PageEntry.Of(page);
        foreach (var id in page.TraceIds) _directory.Add(id, _pages.Count);

        _pageFigures.Clear();
        _pageFigures.AddPage(page);
        entry.FiguresOffset = _figuresOfPages.Length;
        entry.FiguresLength = _pageFigures.WriteTo(_table, _figuresOfPages);
        _figures.Add(_pageFigures);
        entry.IndexOffset = _indexes.Length;
        entry.IndexLength = _index.Write(page, _table, _indexes);

        _page.Clear();
        entry.Length = page.WriteTo(_page);
        Append(entry, _page.Written);
    }

    /// <summary>
    /// Writes a page of another file as it is, with its index and its figures. Its traces are in the
    /// directory of that file: <paramref name="traces"/> has the number of each.
    /// </summary>
    public void Copy(PageEntry entry, ReadOnlySpan<byte> page, ReadOnlyMemory<byte> index, ReadOnlyMemory<byte> figures, ReadOnlySpan<uint> traces)
    {
        foreach (uint hash in traces) _directory.Add(hash, _pages.Count);
        _read.Open(figures);
        _figures.Add(_read);
        entry.FiguresOffset = _figuresOfPages.Length;
        _figuresOfPages.Write(figures.Span);
        entry.IndexOffset = _indexes.Length;
        _indexes.Write(index.Span);
        Append(entry, page);
    }

    private void Append(PageEntry entry, ReadOnlySpan<byte> page)
    {
        entry.Offset = _at;
        Append(page);
        _pages.Add(entry);
        if (_indexes.Length + _figuresOfPages.Length >= RunBytes) EndRun();
    }

    private void EndRun()
    {
        foreach (ref var page in CollectionsMarshal.AsSpan(_pages).Slice(_runBegins))
        {
            page.IndexOffset   += _at;
            page.FiguresOffset += _at + _indexes.Length;
        }
        _runBegins = _pages.Count;
        Append(_indexes.Written);
        Append(_figuresOfPages.Written);
        _indexes.Clear();
        _figuresOfPages.Clear();
    }

    /// <summary>Adds the outline of a trace the file has only a part of, or more of than a page holds.</summary>
    public void Add(TraceOutline trace)
    {
        _outlines.Add(trace);
        if (_outlines.Count == OutlineBlock.MostTraces) EndBlock();
    }

    private void EndBlock()
    {
        if (_outlines.Count == 0) return;
        var entry = new OutlineEntry { Offset = _at, Count = _outlines.Count };
        _part.Clear();
        entry.Length = _block.Write(_outlines, _table, _part, ref entry.Starts);
        Append(_part.Written);
        _blocks.Add(entry);
        _outlines.Clear();
    }

    private void Append(ReadOnlySpan<byte> bytes)
    {
        RandomAccess.Write(_file, bytes, _at);
        _at += bytes.Length;
    }

    /// <summary>
    /// Writes what goes behind the pages and the header before them, sees the file onto the disk, and
    /// opens it, held once, by the caller. It is opened while the writer has it still: whatever else
    /// looks at new files cannot have it for itself in between.
    /// </summary>
    public SpanSegment Finish()
    {
        if (_pages.Count == 0) throw new InvalidOperationException("A segment has at least one page.");
        EndRun();
        EndBlock();
        var footer = new SegmentFooter();
        ref var facts = ref footer.About;
        facts.Written    = Written;
        facts.Generation = Generation;
        foreach (var page in _pages)
        {
            facts.Spans += page.Rows;
            facts.Starts.Cover(page.Starts);
        }
        facts.Reach.Cover(facts.Starts);
        facts.TermFrom = TermFrom ?? SegmentFormat.TermFrom(facts.Starts, Written);

        using Pooled<long> firsts = new(), lengths = new();
        _part.Clear();
        _directory.WriteTo(_table, _part, firsts, lengths);
        Part(SegmentPart.DirectoryBlocks, _part);

        _part.Clear();
        _figures.WriteTo(_table, _part);
        Part(SegmentPart.Figures, _part);

        _part.Clear();
        Grid.WriteTo(_table, _part, ref facts.Reach);
        Part(SegmentPart.Grid, _part);

        _part.Clear();
        Late.WriteTo(_table, _part, ref facts.Reach);
        facts.LateCalls = Late.Count;
        Part(SegmentPart.LateCalls, _part);

        // Those that opening the file reads come last: one read of its end has them all.
        _part.Clear();
        DirectoryHead.Write(firsts.Span, lengths.Span, _table, _part);
        Part(SegmentPart.Directory, _part);

        _part.Clear();
        OutlineTable.Write(CollectionsMarshal.AsSpan(_blocks), _table, _part);
        Part(SegmentPart.Outlines, _part);

        _part.Clear();
        PageTable.Write(CollectionsMarshal.AsSpan(_pages), _table, _part);
        Part(SegmentPart.PageTable, _part);

        footer.Replaces.AddRange(Replaces);
        _part.Clear();
        int length = footer.WriteTo(_table, _part);
        SegmentFormat.WriteTrailer(_part.GetSpan(SegmentFormat.TrailerSize), _at, length);
        _part.Advance(SegmentFormat.TrailerSize);
        Append(_part.Written);

        Span<byte> header = stackalloc byte[SegmentFormat.HeaderSize];
        SegmentFormat.WriteHeader(header, in facts);
        RandomAccess.Write(_file, header, 0);
        RandomAccess.FlushToDisk(_file);
        return SpanSegment.Open(_path);

        void Part(SegmentPart part, PooledBytes bytes)
        {
            if (bytes.Length == 0) return;
            footer.Parts.Add((part, _at, bytes.Length));
            Append(bytes.Written);
        }
    }

    public void Dispose()
    {
        _file.Dispose();
        _table.Dispose();
        _index.Dispose();
        _pageFigures.Dispose();
        _figures.Dispose();
        _read.Dispose();
        _directory.Dispose();
        _page.Dispose();
        _indexes.Dispose();
        _figuresOfPages.Dispose();
        _part.Dispose();
        _block.Dispose();
        Grid.Dispose();
        Late.Dispose();
    }
}

/// <summary>What a segment keeps of its trace directory in memory: the first number of each block, and where the block is.</summary>
internal sealed class DirectoryHead
{
    private const int Firsts = 0, Lengths = 1;

    /// <summary>The first number of each block, in order.</summary>
    public uint[] FirstHashes = [];

    /// <summary>Where each block begins, from the first of them on, and at the end where the last one ends.</summary>
    public long[] Offsets = [0];

    public static int Write(ReadOnlySpan<long> firsts, ReadOnlySpan<long> lengths, PageAssembler table, PooledBytes output)
    {
        table.Begin();
        table.IntChunk(ChunkKind.TableColumn, Firsts, firsts, tryDelta: true);
        table.IntChunk(ChunkKind.TableColumn, Lengths, lengths, tryDelta: false);
        return table.Finish(1, 0, 0, output);
    }

    public static DirectoryHead Read(SpanTable table)
    {
        using var values = new Pooled<long>();
        int blocks = table.Count(Firsts);
        table.Ints(Firsts, blocks, values);
        var head = new DirectoryHead { FirstHashes = new uint[values.Count], Offsets = new long[values.Count + 1] };
        for (int i = 0; i < values.Count; i++) head.FirstHashes[i] = (uint)values[i];
        table.Ints(Lengths, blocks, values);
        for (int i = 0; i < values.Count; i++)
        {
            if (values[i] <= 0) throw new InvalidDataException("A trace directory has a block of no length.");
            head.Offsets[i + 1] = head.Offsets[i] + values[i];
        }
        return head;
    }
}
