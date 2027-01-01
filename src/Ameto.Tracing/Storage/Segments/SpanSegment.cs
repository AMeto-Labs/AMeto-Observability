using System.Buffers.Binary;
using Ameto.Columnar;
using Microsoft.Win32.SafeHandles;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// One segment file, open: what is known of it without reading a page is in memory, and the rest is
/// read when it is asked for, by whole parts, into the buffers of whoever asks.
///
/// <para>IT STAYS READABLE FOR AS LONG AS IT IS HELD. The store holds it while it is one of its
/// files, a read for as long as it reads; the file is closed when the last of them lets go. A file
/// deleted meanwhile, merged away or past its term, has its name gone and its bytes still there, on
/// Windows too: it is opened to share with a deletion. So a read that has begun over the files of
/// one moment ends over the same files.</para>
///
/// <para>A FAULT IS ONE OF TWO: the bytes are not what was written, an
/// <see cref="InvalidDataException"/>, and will not be on another try; or the machine did not hand
/// them over, any other <see cref="IOException"/>, and may the next time.</para>
/// </summary>
internal sealed class SpanSegment
{
    /// <summary>
    /// Read from the end of the file at once when it is opened. The page table and the footer of
    /// a file of a million spans are within it, so opening one is one read or two.
    /// </summary>
    private const int TailBytes = 16 * 1024;

    private readonly SafeFileHandle _file;
    private readonly DirectoryHead  _directory;
    private readonly SegmentFooter  _footer;
    private Holders _holders = new();

    public readonly long        FileBytes;
    public readonly PageEntry[] Pages;

    /// <summary>The blocks of outlines of the traces the file has only a part of (<see cref="OutlinePage"/>), in no order.</summary>
    public readonly OutlineEntry[] Outlines;

    /// <summary>How many traces those are.</summary>
    public readonly long CutTraces;

    /// <summary>The times it says something of: when its spans started, and those its outlines are of, whose spans may be in other files.</summary>
    public readonly TimeRange Times;

    private SpanSegment(string path, long length, SafeFileHandle file, SegmentFooter footer, PageEntry[] pages, OutlineEntry[] outlines, DirectoryHead directory)
    {
        FilePath   = path;
        FileBytes  = length;
        _file      = file;
        _footer    = footer;
        Pages      = pages;
        Outlines   = outlines;
        CutTraces  = outlines.Sum(static block => (long)block.Count);
        Times      = footer.About.Starts;
        foreach (ref readonly var block in outlines.AsSpan()) Times.Cover(block.Starts);
        _directory = directory;
    }

    /// <summary>Where the file is: under the name it is written by first, and then under its own (<see cref="MoveTo"/>).</summary>
    public string FilePath { get; private set; }

    /// <summary>Its name in the directory: what a merged file knows its sources by.</summary>
    public string Name => Path.GetFileName(FilePath);

    public ref readonly SegmentFacts Facts => ref _footer.About;

    /// <summary>The names of the files this one stands for.</summary>
    public IReadOnlyList<string> Replaces => _footer.Replaces;

    /// <summary>Where a part of the file is, and the bytes it takes: 0 when it has none.</summary>
    public (long Offset, long Length) PlaceOf(SegmentPart part) => _footer.TryFind(part, out long offset, out long length) ? (offset, length) : default;

    /// <summary>Test seam: about to read at an offset of the file. What it throws, the read threw.</summary>
    internal Action<long>? ReadingForTest;

    /// <summary>Whether <paramref name="fault"/> is of the two kinds above: of the file, and not of the reader or its caller.</summary>
    public static bool IsReadFault(Exception fault) => fault is InvalidDataException or IOException or UnauthorizedAccessException;

    private int _faults;

    /// <summary>A read has met damage in the file. What of it is sound is still read; it is not merged, which would need all of it.</summary>
    public bool IsDamaged => (Volatile.Read(ref _faults) & 1) != 0;

    private volatile bool _isDirectoryLost;

    /// <summary>A read has met damage in the directory of the traces: which of them other spans go on with is not to be found out any more.</summary>
    public bool IsDirectoryLost => _isDirectoryLost;

    /// <summary>Remembers a fault of one of the two kinds. True for the first of its kind: the one to say.</summary>
    public bool Remember(Exception fault)
    {
        int kind = fault is InvalidDataException ? 1 : 2;
        return (Interlocked.Or(ref _faults, kind) & kind) == 0;
    }

    // ── What flushes went without ──────────────────────────────────────────

    /// <summary>Counts the times a place is remembered or asked for, of any file: what each says is when it was last.</summary>
    private static long _turns;

    /// <summary>
    /// The places of the file that the machine did not hand over to a flush, until somebody has seen them (<see cref="AskAgain"/>), and when each was asked for
    /// last. Only a flush leaves something behind that lacks what is there. What any other reader is refused is not remembered. Its own lock.
    /// </summary>
    private readonly Dictionary<FilePlace, long> _withheld = [];

    /// <summary>A flush goes without what is there.</summary>
    public void Withhold(FilePlace place)
    {
        lock (_withheld) _withheld[place] = Interlocked.Increment(ref _turns);
    }

    /// <summary>A flush has gone without what is there, and nobody has seen it since. So who is refused it once more need not try at once whether that is over.</summary>
    public bool Withholds(FilePlace place)
    {
        lock (_withheld) return _withheld.ContainsKey(place);
    }

    /// <summary>There is a place that a flush has gone without, and nobody has seen since.</summary>
    public bool WithholdsAny
    {
        get { lock (_withheld) return _withheld.Count > 0; }
    }

    /// <summary>Adds those places to <paramref name="all"/>, and when each was asked for last.</summary>
    public void AddWithheld(List<(long Turn, SpanSegment File, FilePlace Place)> all)
    {
        lock (_withheld)
            foreach (var (place, turn) in _withheld) all.Add((turn, this, place));
    }

    /// <summary>
    /// Asks for a place again. True when it was handed over, or is known to be damaged now: there is an answer where there was none. For
    /// who holds the file.
    /// </summary>
    public bool AskAgain(FilePlace place)
    {
        try
        {
            using var bytes = new PooledBytes(0);
            Read(place.Offset, place.Length, bytes, reader: null);
        }
        catch (InvalidDataException) { }
        catch (Exception fault) when (IsReadFault(fault))
        {
            Withhold(place);
            return false;
        }
        lock (_withheld) _withheld.Remove(place);
        return true;
    }

    // ── Holding it ────────────────────────────────────────────────────

    /// <summary>Holds the file. False when it has been closed.</summary>
    public bool TryHold() => _holders.TryAdd();

    public void LetGo()
    {
        if (_holders.Remove()) _file.Dispose();
    }

    /// <summary>The name it has is on the disk, so that a power loss cannot bring an earlier one back. True of a file that was found.</summary>
    public bool IsNameSafe { get; set; } = true;

    /// <summary>
    /// Gives the file another name, for good when this returns true; false when a power loss may bring
    /// the old one back. Its bytes are open all the while, so that nobody can come between a file being
    /// written and its being read.
    /// </summary>
    public bool MoveTo(string path)
    {
        Ameto.Core.DurableFile.Replace(FilePath, path);
        FilePath = path;
        return Ameto.Core.DurableFile.SyncDirectory(Path.GetDirectoryName(path)!);
    }

    // ── Opening it ────────────────────────────────────────────────────

    /// <summary>Opens the file, held once, by the caller.</summary>
    /// <exception cref="OtherSpanFormatException">It is a segment file, and another version than this build reads.</exception>
    /// <exception cref="InvalidDataException">It is not a segment file, or damaged.</exception>
    public static SpanSegment Open(string path)
    {
        var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            return Open(path, file);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static SpanSegment Open(string path, SafeFileHandle file)
    {
        long length = RandomAccess.GetLength(file);
        using var tail  = new PooledBytes();
        using var other = new PooledBytes();
        using var table = new SpanTable();

        Read(file, 0, (int)Math.Min(length, SegmentFormat.HeaderSize), tail);
        int version = SegmentFormat.VersionOf(tail.Written);
        if (version == 0) throw new InvalidDataException($"{path} is not a segment file.");
        if (version != SegmentFormat.Version) throw new OtherSpanFormatException(path, version);
        if (length < SegmentFormat.HeaderSize + SegmentFormat.TrailerSize) throw new InvalidDataException($"{path} ends before its footer.");

        int  kept = (int)Math.Min(length - SegmentFormat.HeaderSize, TailBytes);
        long from = length - kept;
        Read(file, from, kept, tail);

        var  trailer      = tail.Written.Slice(kept - SegmentFormat.TrailerSize);
        long footerOffset = BinaryPrimitives.ReadInt64LittleEndian(trailer);
        long footerLength = BinaryPrimitives.ReadInt32LittleEndian(trailer.Slice(8));
        if (BinaryPrimitives.ReadUInt32LittleEndian(trailer.Slice(12)) != SegmentFormat.TrailerMagic || footerLength <= 0
            || footerOffset != length - SegmentFormat.TrailerSize - footerLength || footerOffset < SegmentFormat.HeaderSize)
            throw new InvalidDataException($"{path} does not end as a segment file does.");

        var footer = new SegmentFooter();
        table.Open(Part(footerOffset, footerLength));
        footer.Read(table);

        // The header has no checksum of its own, and is what an older build goes by.
        Span<byte> header = stackalloc byte[SegmentFormat.HeaderSize], said = stackalloc byte[SegmentFormat.HeaderSize];
        SegmentFormat.WriteHeader(said, in footer.About);
        Read(file, 0, SegmentFormat.HeaderSize, other);
        other.Written.CopyTo(header);
        if (!header.Slice(0, SegmentFormat.HeaderUsed).SequenceEqual(said.Slice(0, SegmentFormat.HeaderUsed)))
            throw new InvalidDataException($"{path} says other things of itself in its header than in its footer.");

        long partsBegin = footerOffset;
        foreach (var (_, offset, size) in footer.Parts)
        {
            if (offset < SegmentFormat.HeaderSize || size <= 0 || offset > footerOffset - size)
                throw new InvalidDataException($"{path} has a part outside of it.");
            partsBegin = Math.Min(partsBegin, offset);
        }

        var (at, partLength) = Required(SegmentPart.PageTable);
        table.Open(Part(at, partLength));
        var pages = PageTable.Read(table);
        long rows = 0;
        foreach (ref readonly var page in pages.AsSpan())
        {
            rows += page.Rows;
            Check(page.Offset, page.Length);
            Check(page.IndexOffset, page.IndexLength);
            Check(page.FiguresOffset, page.FiguresLength);
        }
        if (rows != footer.About.Spans) throw new InvalidDataException($"{path} has pages of {rows} spans and says it has {footer.About.Spans}.");

        OutlineEntry[] outlines = [];
        if (footer.TryFind(SegmentPart.Outlines, out at, out partLength))
        {
            table.Open(Part(at, partLength));
            outlines = OutlineTable.Read(table);
            foreach (ref readonly var block in outlines.AsSpan()) Check(block.Offset, block.Length);
        }

        (at, partLength) = Required(SegmentPart.Directory);
        table.Open(Part(at, partLength));
        var directory = DirectoryHead.Read(table);
        if (directory.Offsets[^1] != Required(SegmentPart.DirectoryBlocks).Length)
            throw new InvalidDataException($"{path} has a trace directory of another length than its blocks have.");
        return new SpanSegment(path, length, file, footer, pages, outlines, directory);

        void Check(long offset, int size)
        {
            if (offset < SegmentFormat.HeaderSize || offset > partsBegin - size) throw new InvalidDataException($"{path} has a page outside of its pages.");
        }

        (long Offset, long Length) Required(SegmentPart part) =>
            footer.TryFind(part, out long offset, out long size) ? (offset, size) : throw new InvalidDataException($"{path} lacks its part {part}.");

        ReadOnlyMemory<byte> Part(long offset, long size)
        {
            if (offset >= from) return tail.WrittenMemory.Slice((int)(offset - from), (int)size);
            if (size > int.MaxValue) throw new InvalidDataException($"{path} has a part of {size} bytes.");
            Read(file, offset, (int)size, other);
            return other.WrittenMemory;
        }
    }

    // ── Reading its parts ───────────────────────────────────────────────

    /// <summary>Reads <paramref name="length"/> bytes at <paramref name="offset"/> into <paramref name="into"/>, in place of what it had.</summary>
    private static void Read(SafeFileHandle file, long offset, int length, PooledBytes into)
    {
        into.Clear();
        var room = into.GetSpan(length).Slice(0, length);
        for (int done = 0; done < length;)
        {
            int read = RandomAccess.Read(file, room.Slice(done), offset + done);
            if (read == 0) throw new InvalidDataException("A segment file ends before a part of it does.");
            done += read;
        }
        into.Advance(length);
    }

    private void Read(long offset, int length, PooledBytes into, SpanReadSession? reader)
    {
        if (reader is not null) reader.Asked = new(offset, length);
        ReadingForTest?.Invoke(offset);
        Read(_file, offset, length, into);
    }

    /// <summary>Opens a page of the file in <paramref name="read"/>.</summary>
    public SpanPage OpenPage(int page, SpanReadSession read)
    {
        ref readonly var entry = ref Pages[page];
        Read(entry.Offset, entry.Length, read.PageBytes, read);
        read.Page.Open(read.PageBytes.WrittenMemory);
        if (read.Page.RowCount != entry.Rows) throw new InvalidDataException("A page of a segment has other rows than its table says.");
        return read.Page;
    }

    /// <summary>Opens the index of a page in <paramref name="read"/>.</summary>
    public SpanPageIndex OpenIndex(int page, SpanReadSession read)
    {
        ref readonly var entry = ref Pages[page];
        Read(entry.IndexOffset, entry.IndexLength, read.IndexBytes, read);
        read.Index.Open(read.IndexBytes.WrittenMemory);
        return read.Index;
    }

    /// <summary>
    /// Opens a block of outlines of the file in <paramref name="read"/>. Damage anywhere in it is found
    /// here: who has the ids of its traces passes over their pages, and has to get the rest too.
    /// </summary>
    public OutlinePage OpenOutlines(int block, SpanReadSession read)
    {
        ref readonly var entry = ref Outlines[block];
        Read(entry.Offset, entry.Length, read.OutlineBytes, read);
        read.Outlines.Open(read.OutlineBytes.WrittenMemory);
        read.Outlines.CheckStreams();
        if (read.Outlines.RowCount != entry.Count) throw new InvalidDataException("A block of outlines has other traces than its table says.");
        return read.Outlines;
    }

    /// <summary>The bytes of a page, its index and its figures as they lie in the file: for a merge that takes them over.</summary>
    public void ReadStored(int page, PooledBytes pageBytes, PooledBytes index, PooledBytes figures)
    {
        ref readonly var entry = ref Pages[page];
        Read(entry.Offset, entry.Length, pageBytes, reader: null);
        Read(entry.IndexOffset, entry.IndexLength, index, reader: null);
        Read(entry.FiguresOffset, entry.FiguresLength, figures, reader: null);
    }

    /// <summary>Adds to <paramref name="figures"/> those of a page.</summary>
    public void AddPageFigures(int page, SpanFigures figures, SpanReadSession read)
    {
        ref readonly var entry = ref Pages[page];
        Read(entry.FiguresOffset, entry.FiguresLength, read.Bytes, read);
        read.Table.Open(read.Bytes.WrittenMemory);
        figures.Add(read.Table);
    }

    private string[]? _services;

    /// <summary>The services whose spans the file has, in no order. Read when they are first asked for, and kept.</summary>
    public string[] ServicesOf(SpanReadSession read)
    {
        if (_services is { } known) return known;
        if (!TryOpen(SegmentPart.Figures, read, out var table)) return _services = [];
        using var figures = new SpanFigures();
        figures.Add(table);
        var services = new string[figures.ServiceCount];
        for (int i = 0; i < services.Length; i++) services[i] = System.Text.Encoding.UTF8.GetString(figures.ServiceAt(i));
        return _services = services;
    }

    /// <summary>Opens a part of the file that is one table. False when the file has none: there was nothing to say.</summary>
    public bool TryOpen(SegmentPart part, SpanReadSession read, out SpanTable table)
    {
        table = read.Table;
        if (!_footer.TryFind(part, out long offset, out long length)) return false;
        Read(offset, checked((int)length), read.Bytes, read);
        table.Open(read.Bytes.WrittenMemory);
        return true;
    }

    // ── Finding traces ──────────────────────────────────────────────────

    /// <summary>
    /// Finds the pages that may have rows of the traces asked for: each of <paramref name="wanted"/>
    /// is the number of a trace (<see cref="TraceDirectory.HashOf"/>) in the upper half and the
    /// caller's own in the lower, and they are in order. The page's table of traces says whether it
    /// is the trace.
    /// </summary>
    /// <exception cref="InvalidDataException">The directory is damaged. What was found of the others is right (<see cref="IsDirectoryLost"/>).</exception>
    public void FindPages(ReadOnlySpan<ulong> wanted, SpanReadSession read, List<(int Which, int Page)> found)
    {
        try { FindPagesIn(wanted, read, found); }
        catch (InvalidDataException)
        {
            _isDirectoryLost = true;
            throw;
        }
    }

    private void FindPagesIn(ReadOnlySpan<ulong> wanted, SpanReadSession read, List<(int Which, int Page)> found)
    {
        if (!_footer.TryFind(SegmentPart.DirectoryBlocks, out long blocksAt, out _)) return;
        var firsts = _directory.FirstHashes.AsSpan();
        int loaded = -1;
        InvalidDataException? damage = null;
        ReadOnlySpan<long> hashes = default;
        ReadOnlySpan<int>  pages  = default;
        foreach (ulong one in wanted)
        {
            uint hash = (uint)(one >> 32);
            for (int block = TraceDirectory.FirstBlock(firsts, hash); block < firsts.Length && firsts[block] <= hash; block++)
            {
                if (block != loaded)
                {
                    hashes = default;
                    loaded = block;
                    try { hashes = OpenBlock(block, out pages); }
                    catch (InvalidDataException fault) { damage = fault; }       // the other blocks may be sound
                }
                int i = hashes.BinarySearch((long)hash);
                if (i < 0) continue;
                while (i > 0 && hashes[i - 1] == hash) i--;
                for (; i < hashes.Length && hashes[i] == hash; i++)
                {
                    // Two traces of one number in one page are two entries, next to each other: one page to look at.
                    var place = ((int)(uint)one, pages[i]);
                    if (found.Count == 0 || found[^1] != place) found.Add(place);
                }
            }
        }
        if (damage is not null) throw damage;

        ReadOnlySpan<long> OpenBlock(int block, out ReadOnlySpan<int> pages)
        {
            long at = _directory.Offsets[block];
            Read(blocksAt + at, checked((int)(_directory.Offsets[block + 1] - at)), read.Bytes, read);
            read.Table.Open(read.Bytes.WrittenMemory);
            return read.Directory.Read(read.Table, Pages.Length, out pages);
        }
    }
}

/// <summary>A part of a file that is read at once.</summary>
internal readonly record struct FilePlace(long Offset, int Length);

/// <summary>How many hold a thing that ends with the last of them. Begins with one, whoever made it.</summary>
internal struct Holders
{
    private int _count = 1;

    public Holders() { }

    /// <summary>One more. False when there are none any more: it has ended.</summary>
    public bool TryAdd()
    {
        for (int seen = Volatile.Read(ref _count); seen > 0;)
        {
            int now = Interlocked.CompareExchange(ref _count, seen + 1, seen);
            if (now == seen) return true;
            seen = now;
        }
        return false;
    }

    /// <summary>One less. True when it was the last.</summary>
    public bool Remove() => Interlocked.Decrement(ref _count) == 0;
}

/// <summary>
/// A segment file of a version this build does not read: written by a later build, or by one before
/// this format. The file is sound for all that is known, so this is no <see cref="InvalidDataException"/>.
/// </summary>
internal sealed class OtherSpanFormatException(string path, int version)
    : NotSupportedException($"{path} is a segment file of version {version}, and this build reads version {SegmentFormat.Version}.")
{
    public int Version => version;

    public bool IsNewer => version > SegmentFormat.Version;
}

/// <summary>A file could not be read in the course of something that reads several: which of them, and why.</summary>
internal sealed class SegmentReadException(SpanSegment file, Exception fault)
    : IOException($"{file.Name} could not be read: {fault.Message}", fault)
{
    public SpanSegment File => file;
}

/// <summary>
/// What a read of segments takes them apart with: a reader of pages, one of indexes, one of outlines,
/// and room for the bytes of each. One read rents a session for its length, for a page reader is one
/// read's at a time; it goes back with its buffers given up, so that a server nobody asks keeps none.
/// </summary>
internal sealed class SpanReadSession
{
    private static readonly System.Collections.Concurrent.ConcurrentQueue<SpanReadSession> Idle = new();
    private static readonly int MaxIdle = Math.Max(4, Ameto.Core.ProcessLimits.ProcessorCount);
    private static int _idle;

    public readonly SpanPage       Page      = new();
    public readonly SpanPageIndex  Index     = new();
    public readonly OutlinePage    Outlines  = new();
    public readonly SpanTable      Table     = new();
    public readonly TraceDirectory Directory = new();

    /// <summary>The bytes <see cref="Page"/>, <see cref="Index"/>, <see cref="Outlines"/> and <see cref="Table"/> read from, each until the next of its kind is opened.</summary>
    public readonly PooledBytes PageBytes = new(0), IndexBytes = new(0), OutlineBytes = new(0), Bytes = new(0);

    /// <summary>What a file was asked for last. When the machine did not hand it over, this is what is missing.</summary>
    public FilePlace Asked;

    private SpanReadSession() { }

    public static SpanReadSession Rent()
    {
        if (!Idle.TryDequeue(out var session)) return new SpanReadSession();
        Interlocked.Decrement(ref _idle);
        return session;
    }

    /// <summary>Gives its arrays back to the pool, and with them all it had open; it rents others when it is next used.</summary>
    public void GiveBack()
    {
        Page.Release();
        Index.Release();
        Outlines.Release();
        Table.Release();
        Directory.Dispose();
        PageBytes.Dispose();
        IndexBytes.Dispose();
        OutlineBytes.Dispose();
        Bytes.Dispose();
    }

    public static void Return(SpanReadSession session)
    {
        session.GiveBack();
        if (Interlocked.Increment(ref _idle) <= MaxIdle)
        {
            Idle.Enqueue(session);
            return;
        }
        Interlocked.Decrement(ref _idle);
        session.Page.Dispose();
        session.Index.Dispose();
        session.Outlines.Dispose();
        session.Table.Dispose();
    }
}
