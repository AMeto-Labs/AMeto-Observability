using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// A segment file of spans, <c>.trc</c> of version 5:
/// <code>
///   header, 32 bytes
///     0  uint32  magic "RDTC"
///     4  uint16  version
///     6  uint32  spans
///    10  int64   start of the first span
///    18  int64   start of the last span
///    26  zeros
///   pages of spans (<see cref="SpanPage"/>), one after another, and between them now and then
///     the indexes (<see cref="SpanPageIndex"/>) of the pages before, one after another
///     and the figures (<see cref="SpanFigures"/>) of those pages, one after another
///     or a block of outlines (<see cref="OutlinePage"/>)
///   the parts, one after another (<see cref="SegmentPart"/>)
///   footer (<see cref="SegmentFooter"/>)
///   trailer, 16 bytes
///     0  int64   where the footer is
///     8  int32   its length
///    12  uint32  magic "RDTT"
/// </code>
/// <para>One file is a segment: nothing lies beside it. It appears whole under its name, by one
/// rename, and goes by one deletion.</para>
///
/// <para>THE FIRST 26 BYTES ARE THOSE OF EVERY VERSION BEFORE IT, and so is the name,
/// <c>spans-{first}-{last}-{spans}-{nonce}.trc</c>. A build that does not know the version finds it
/// where it looks for it, leaves the file alone, and says which window it cannot read; a file whose
/// start it could make nothing of it would take for damaged.</para>
///
/// <para>EVERYTHING BUT HEADER AND TRAILER HAS A CHECKSUM: the pages, the parts and the footer are
/// all pages of the shared format (<see cref="PageFormat"/>).</para>
///
/// <para>WHAT GROWS WITH THE SPANS IS WRITTEN AS IT COMES, so that nobody who writes a file has to
/// hold more of it than a page, about a megabyte of indexes and one block of outlines. The parts
/// say where each lies.</para>
/// </summary>
internal static class SegmentFormat
{
    public const uint   Magic = 0x52_44_54_43, TrailerMagic = 0x52_44_54_54;
    public const ushort Version = 5;
    public const int    HeaderSize = 32, HeaderUsed = 26, TrailerSize = 16;

    public static void WriteHeader(Span<byte> header, in SegmentFacts facts)
    {
        header.Slice(0, HeaderSize).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(4), Version);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(6), (uint)Math.Min(facts.Spans, uint.MaxValue));
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(10), facts.Starts.From);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(18), facts.Starts.To);
    }

    public static void WriteTrailer(Span<byte> trailer, long footerOffset, int footerLength)
    {
        BinaryPrimitives.WriteInt64LittleEndian(trailer, footerOffset);
        BinaryPrimitives.WriteInt32LittleEndian(trailer.Slice(8), footerLength);
        BinaryPrimitives.WriteUInt32LittleEndian(trailer.Slice(12), TrailerMagic);
    }

    /// <summary>The version of the file these are the first bytes of, 0 when it is no segment file.</summary>
    public static int VersionOf(ReadOnlySpan<byte> header) =>
        header.Length >= 6 && BinaryPrimitives.ReadUInt32LittleEndian(header) == Magic ? BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(4)) : 0;

    /// <summary>
    /// The name of a segment. The nonce keeps two of the same spans apart, and says when the file got
    /// it: it is a UUID of version 7, which begins with the time.
    /// </summary>
    public static string NameOf(in SegmentFacts facts, DateTimeOffset now) =>
        $"{NameStart}{facts.Starts.From}-{facts.Starts.To}-{facts.Spans}-{Guid.CreateVersion7(now):N}{Extension}";

    public const string NameStart = "spans-", Extension = ".trc";

    /// <summary>The last time a name can say, in milliseconds since 1970: in nanoseconds there are no later ones.</summary>
    public const long LatestName = long.MaxValue / 1_000_000;

    /// <summary>
    /// What a file is by its name: all there is to go by when it cannot be opened. Every version named
    /// its files so (the first ones without a nonce), and the ends may be negative. False for any
    /// other name, and strictly: a store that takes a stranger's file for one of its own would say,
    /// and delete, by what the name does not mean; and one that says it was named in a time there is none of would
    /// have every file named after it.
    /// </summary>
    public static bool TryParseName(ReadOnlySpan<char> name, out SegmentName said)
    {
        said = default;
        if (!name.StartsWith(NameStart, StringComparison.OrdinalIgnoreCase) || !name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) return false;
        name = name[NameStart.Length..^Extension.Length];
        if (!TakeNumber(ref name, out long first) || !TakeDash(ref name) || !TakeNumber(ref name, out long last) || !TakeDash(ref name)) return false;
        if (name.IsEmpty || name[0] == '-' || !TakeNumber(ref name, out long spans)) return false;
        long namedAt = 0;
        if (!name.IsEmpty)
        {
            if (!TakeDash(ref name) || name.IsEmpty) return false;
            foreach (char c in name) if (!char.IsAsciiLetterOrDigit(c)) return false;
            if (name.Length == 32 && name[12] == '7' && !long.TryParse(name[..12], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out namedAt)) namedAt = 0;
            if (namedAt > LatestName) return false;
        }
        var starts = new TimeRange();
        starts.Cover(first);
        starts.Cover(last);
        said = new SegmentName(starts, spans, namedAt);
        return true;

        static bool TakeDash(ref ReadOnlySpan<char> rest)
        {
            if (rest.IsEmpty || rest[0] != '-') return false;
            rest = rest[1..];
            return true;
        }

        static bool TakeNumber(ref ReadOnlySpan<char> rest, out long value)
        {
            int length = !rest.IsEmpty && rest[0] == '-' ? 1 : 0;
            while (length < rest.Length && char.IsAsciiDigit(rest[length])) length++;
            bool number = long.TryParse(rest[..length], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
            rest = rest[length..];
            return number;
        }
    }

    /// <summary>
    /// What the term of a file is counted from: the start of its last span. But a span can say it
    /// started when it has yet to, from a sender whose clock is ahead, and would keep the file for as
    /// long as that; so not from later than the file was <paramref name="written"/>. Of a file written
    /// before the FIRST of its spans it is this server's clock that was behind, and is not gone by.
    /// </summary>
    public static long TermFrom(TimeRange starts, long written) => written >= starts.From && written < starts.To ? written : starts.To;

    /// <summary>When a file was written to last, in nanoseconds since 1970: for one that does not say itself when its spans were.</summary>
    public static long WrittenAt(string path) => new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds() * 1_000_000;
}

/// <summary>What the name of a segment file says of it.</summary>
/// <param name="Starts">When its spans started.</param>
/// <param name="NamedAt">When it got the name, in milliseconds since 1970; 0 when that is not in it.</param>
internal readonly record struct SegmentName(TimeRange Starts, long Spans, long NamedAt)
{
    /// <summary>A clock that was set back between two files is hardly set back by more. In milliseconds.</summary>
    public const long LongestSetBack = 24L * 3600 * 1000;

    /// <summary>
    /// Whether the file may stand for <paramref name="other"/>. Made of it, it has its times and all its spans, and was
    /// named after it. It need not have more: a flush whose file could not be listed is written again, and nothing may have come meanwhile.
    /// </summary>
    public bool MayBeMadeOf(in SegmentName other) =>
        other.Starts.IsInside(Starts.From, Starts.To) && other.Spans <= Spans && (NamedAt == 0 || other.NamedAt <= NamedAt + LongestSetBack);
}

/// <summary>What a segment file has beside its pages of spans. PART OF THE FORMAT: a reader passes by a part whose number it does not know.</summary>
internal enum SegmentPart
{
    /// <summary>What is known of each page without reading it, and where it is (<see cref="PageTable"/>).</summary>
    PageTable = 1,

    /// <summary>The figures of all pages together (<see cref="SpanFigures"/>).</summary>
    Figures = 2,

    /// <summary>The blocks that say which pages have a trace (<see cref="TraceDirectory"/>), and the first number and the length of each.</summary>
    Directory = 3, DirectoryBlocks = 4,

    /// <summary>The traces counted by time (<see cref="TraceGrid"/>).</summary>
    Grid = 5,

    /// <summary>The calls no page could count (<see cref="Segments.LateCalls"/>).</summary>
    LateCalls = 6,

    /// <summary>What is known of each block of outlines without reading it, and where it is (<see cref="OutlineTable"/>). Not there when the file has no outlines.</summary>
    Outlines = 7,
}

/// <summary>What is known of a page without reading it.</summary>
internal struct PageEntry
{
    /// <summary>Where the page, its index and its figures are in the file, and how long each is. The writer's to say.</summary>
    public long Offset, IndexOffset, FiguresOffset;
    public int  Length, IndexLength, FiguresLength;

    public int Rows, Traces, Errors, Roots;

    /// <summary>What the attributes of its spans take unpacked, those they share as one sender's counted once.</summary>
    public long AttributeBytes;

    /// <summary>When its spans started, how long they took, where its traces have their rows in the trace list, and how long its roots took.</summary>
    public TimeRange Starts, Durations, RowStarts, RootDurations;

    /// <summary>What the page just filled is to have in the table.</summary>
    public static PageEntry Of(SpanPageBuilder page)
    {
        var entry = new PageEntry
        {
            Rows = page.RowCount, Traces = page.TraceCount, AttributeBytes = page.AttributeBytes,
            Starts = new(), Durations = new(), RowStarts = new(), RootDurations = new(),
        };
        var starts    = page.Starts;
        var durations = page.Durations;
        var parents   = page.Parents;
        var statuses  = page.Statuses;
        int row = 0;
        foreach (long rows in page.TraceRows)
        {
            long rowStart = starts[row];               // the first span's, until a root is met
            bool rooted   = false;
            for (int end = row + (int)rows; row < end; row++)
            {
                entry.Starts.Cover(starts[row]);
                entry.Durations.Cover(durations[row]);
                if (statuses[row] == (int)SpanStatusCode.Error) entry.Errors++;
                if (parents[row] != 0) continue;
                entry.Roots++;
                entry.RootDurations.Cover(durations[row]);
                if (rooted) continue;
                rooted   = true;
                rowStart = starts[row];
            }
            entry.RowStarts.Cover(rowStart);
        }
        return entry;
    }
}

/// <summary>What is known of a block of outlines (<see cref="OutlinePage"/>) without reading it.</summary>
internal struct OutlineEntry()
{
    public long Offset;
    public int  Length;

    /// <summary>How many traces it has the outlines of.</summary>
    public int Count;

    /// <summary>From the first start of a span of these traces to the last one: of all their spans, wherever they are.</summary>
    public TimeRange Starts = new();
}

/// <summary>Rows of numbers as the columns of a table, one after another.</summary>
internal static class TableColumns
{
    public delegate long Get<T>(in T row);
    public delegate void Set<T>(ref T row, long value);

    public static void Write<T>(PageAssembler table, int column, ReadOnlySpan<T> rows, Pooled<long> room, Get<T> of, bool tryDelta = false)
    {
        var values = room.Resize(rows.Length);
        for (int i = 0; i < rows.Length; i++) values[i] = of(in rows[i]);
        table.IntChunk(ChunkKind.TableColumn, column, values, tryDelta);
    }

    public static void Read<T>(SpanTable table, int column, Span<T> rows, Pooled<long> room, Set<T> set)
    {
        var values = table.Ints(column, rows.Length, room);
        for (int i = 0; i < values.Length; i++) set(ref rows[i], values[i]);
    }

    public static int Small(long value) =>
        value is >= 0 and <= int.MaxValue ? (int)value : throw new InvalidDataException($"A table of a segment has {value} of something.");
}

/// <summary>The entries of a file's pages as a table.</summary>
internal static class PageTable
{
    private const int Offsets = 0, Lengths = 1, IndexOffsets = 2, IndexLengths = 3, FiguresOffsets = 4, FiguresLengths = 5,
                      Rows = 6, Traces = 7, Errors = 8, Roots = 9, AttributeSizes = 10, FirstStart = 11, LastStart = 12,
                      ShortestSpan = 13, LongestSpan = 14, FirstRow = 15, LastRow = 16, ShortestRoot = 17, LongestRoot = 18;

    public static int Write(ReadOnlySpan<PageEntry> pages, PageAssembler table, PooledBytes output)
    {
        using var room = new Pooled<long>();
        table.Begin();
        TableColumns.Write(table, Offsets,        pages, room, static (in p) => p.Offset, tryDelta: true);
        TableColumns.Write(table, Lengths,        pages, room, static (in p) => p.Length);
        TableColumns.Write(table, IndexOffsets,   pages, room, static (in p) => p.IndexOffset, tryDelta: true);
        TableColumns.Write(table, IndexLengths,   pages, room, static (in p) => p.IndexLength);
        TableColumns.Write(table, FiguresOffsets, pages, room, static (in p) => p.FiguresOffset, tryDelta: true);
        TableColumns.Write(table, FiguresLengths, pages, room, static (in p) => p.FiguresLength);
        TableColumns.Write(table, Rows,           pages, room, static (in p) => p.Rows);
        TableColumns.Write(table, Traces,         pages, room, static (in p) => p.Traces);
        TableColumns.Write(table, Errors,         pages, room, static (in p) => p.Errors);
        TableColumns.Write(table, Roots,          pages, room, static (in p) => p.Roots);
        TableColumns.Write(table, AttributeSizes, pages, room, static (in p) => p.AttributeBytes);
        TableColumns.Write(table, FirstStart,     pages, room, static (in p) => p.Starts.From, tryDelta: true);
        TableColumns.Write(table, LastStart,      pages, room, static (in p) => p.Starts.To, tryDelta: true);
        TableColumns.Write(table, ShortestSpan,   pages, room, static (in p) => p.Durations.From, tryDelta: true);
        TableColumns.Write(table, LongestSpan,    pages, room, static (in p) => p.Durations.To, tryDelta: true);
        TableColumns.Write(table, FirstRow,       pages, room, static (in p) => p.RowStarts.From, tryDelta: true);
        TableColumns.Write(table, LastRow,        pages, room, static (in p) => p.RowStarts.To, tryDelta: true);
        TableColumns.Write(table, ShortestRoot,   pages, room, static (in p) => p.RootDurations.From, tryDelta: true);
        TableColumns.Write(table, LongestRoot,    pages, room, static (in p) => p.RootDurations.To, tryDelta: true);
        return table.Finish(1, 0, 0, output);
    }

    public static PageEntry[] Read(SpanTable table)
    {
        using var room = new Pooled<long>();
        var pages = new PageEntry[table.Count(Offsets)];
        TableColumns.Read(table, Offsets,        pages, room, static (ref p, v) => p.Offset = v);
        TableColumns.Read(table, Lengths,        pages, room, static (ref p, v) => p.Length = TableColumns.Small(v));
        TableColumns.Read(table, IndexOffsets,   pages, room, static (ref p, v) => p.IndexOffset = v);
        TableColumns.Read(table, IndexLengths,   pages, room, static (ref p, v) => p.IndexLength = TableColumns.Small(v));
        TableColumns.Read(table, FiguresOffsets, pages, room, static (ref p, v) => p.FiguresOffset = v);
        TableColumns.Read(table, FiguresLengths, pages, room, static (ref p, v) => p.FiguresLength = TableColumns.Small(v));
        TableColumns.Read(table, Rows,           pages, room, static (ref p, v) => p.Rows = TableColumns.Small(v));
        TableColumns.Read(table, Traces,         pages, room, static (ref p, v) => p.Traces = TableColumns.Small(v));
        TableColumns.Read(table, Errors,         pages, room, static (ref p, v) => p.Errors = TableColumns.Small(v));
        TableColumns.Read(table, Roots,          pages, room, static (ref p, v) => p.Roots = TableColumns.Small(v));
        TableColumns.Read(table, AttributeSizes, pages, room, static (ref p, v) => p.AttributeBytes = v);
        TableColumns.Read(table, FirstStart,     pages, room, static (ref p, v) => p.Starts.From = v);
        TableColumns.Read(table, LastStart,      pages, room, static (ref p, v) => p.Starts.To = v);
        TableColumns.Read(table, ShortestSpan,   pages, room, static (ref p, v) => p.Durations.From = v);
        TableColumns.Read(table, LongestSpan,    pages, room, static (ref p, v) => p.Durations.To = v);
        TableColumns.Read(table, FirstRow,       pages, room, static (ref p, v) => p.RowStarts.From = v);
        TableColumns.Read(table, LastRow,        pages, room, static (ref p, v) => p.RowStarts.To = v);
        TableColumns.Read(table, ShortestRoot,   pages, room, static (ref p, v) => p.RootDurations.From = v);
        TableColumns.Read(table, LongestRoot,    pages, room, static (ref p, v) => p.RootDurations.To = v);
        return pages;
    }
}

/// <summary>The entries of a file's blocks of outlines as a table.</summary>
internal static class OutlineTable
{
    private const int Offsets = 0, Lengths = 1, Counts = 2, FirstStart = 3, LastStart = 4;

    /// <summary>Appends the table to <paramref name="output"/> and returns its length, 0 for no blocks.</summary>
    public static int Write(ReadOnlySpan<OutlineEntry> blocks, PageAssembler table, PooledBytes output)
    {
        if (blocks.IsEmpty) return 0;
        using var room = new Pooled<long>();
        table.Begin();
        TableColumns.Write(table, Offsets,    blocks, room, static (in b) => b.Offset, tryDelta: true);
        TableColumns.Write(table, Lengths,    blocks, room, static (in b) => b.Length);
        TableColumns.Write(table, Counts,     blocks, room, static (in b) => b.Count);
        TableColumns.Write(table, FirstStart, blocks, room, static (in b) => b.Starts.From, tryDelta: true);
        TableColumns.Write(table, LastStart,  blocks, room, static (in b) => b.Starts.To, tryDelta: true);
        return table.Finish(1, 0, 0, output);
    }

    public static OutlineEntry[] Read(SpanTable table)
    {
        using var room = new Pooled<long>();
        var blocks = new OutlineEntry[table.Count(Offsets)];
        TableColumns.Read(table, Offsets,    blocks, room, static (ref b, v) => b.Offset = v);
        TableColumns.Read(table, Lengths,    blocks, room, static (ref b, v) => b.Length = TableColumns.Small(v));
        TableColumns.Read(table, Counts,     blocks, room, static (ref b, v) => b.Count = TableColumns.Small(v));
        TableColumns.Read(table, FirstStart, blocks, room, static (ref b, v) => b.Starts.From = v);
        TableColumns.Read(table, LastStart,  blocks, room, static (ref b, v) => b.Starts.To = v);
        return blocks;
    }
}

/// <summary>What a segment says of itself as a whole.</summary>
internal struct SegmentFacts()
{
    public long Spans;

    /// <summary>When its spans started.</summary>
    public TimeRange Starts = new();

    /// <summary>
    /// The times its counts are about: those of its own spans, and those of the older traces it
    /// corrects the count of. A window outside it needs nothing of the file.
    /// </summary>
    public TimeRange Reach = new();

    /// <summary>How many calls are on its list (<see cref="Segments.LateCalls"/>).</summary>
    public long LateCalls;

    /// <summary>When its spans were first written to a file, the last of them, in nanoseconds since 1970: a merge does not change it.</summary>
    public long Written;

    /// <summary>
    /// Which of two files has what came later: the greater one. It is the millisecond since 1970 the last
    /// of its spans were first written in, or where the clock has been set back since the newest file
    /// before it, one more than that one's. A merged file has the greatest of its sources', though what else is in it
    /// may have come before what is in files that were not merged with it: an outline says of itself when it was made
    /// (<see cref="TraceOutline.Generation"/>).
    /// </summary>
    public long Generation;

    /// <summary>
    /// What the term of the file is counted from (<see cref="SegmentFormat.TermFrom"/>); the day of it is the day the file is merged in.
    /// Of a merged file it is the last of its sources': were it counted of the whole again, with one span in it that is ahead of the clock
    /// it would come to be the next day's, and be merged with that, and so on, and nothing in it would ever be past its term.
    /// </summary>
    public long TermFrom;
}

/// <summary>The last part of a segment file, and the first one read: where the others are, and what the whole is.</summary>
internal sealed class SegmentFooter
{
    private const int Kinds = 0, Offsets = 1, Lengths = 2, Facts = 3, Replaced = 4;

    public SegmentFacts About = new();

    public readonly List<(SegmentPart Part, long Offset, long Length)> Parts = [];

    /// <summary>
    /// The names of the files this one stands for: those it was merged from, and those they stood
    /// for in turn that were still on the disk. While one of them is there beside this file, it is
    /// to be deleted and not read.
    /// </summary>
    public readonly List<string> Replaces = [];

    public bool TryFind(SegmentPart part, out long offset, out long length)
    {
        foreach (var known in Parts)
            if (known.Part == part)
            {
                (_, offset, length) = known;
                return true;
            }
        offset = length = 0;
        return false;
    }

    public int WriteTo(PageAssembler table, PooledBytes output)
    {
        table.Begin();
        table.IntChunk(ChunkKind.TableColumn, Kinds, Column(Parts, static p => (long)p.Part), tryDelta: false);
        table.IntChunk(ChunkKind.TableColumn, Offsets, Column(Parts, static p => p.Offset), tryDelta: false);
        table.IntChunk(ChunkKind.TableColumn, Lengths, Column(Parts, static p => p.Length), tryDelta: false);
        table.OpaqueChunk(ChunkKind.TableColumn, Facts, FactCount, MemoryMarshal.AsBytes(FactList().AsSpan()));
        if (Replaces.Count > 0)
        {
            using var names = new StringColumnBuilder(neverDictionary: true);
            foreach (string name in Replaces) names.Add(System.Text.Encoding.UTF8.GetBytes(name));
            names.Encode(table, ChunkKind.TableColumn, Replaced);
        }
        return table.Finish(1, 0, 0, output);

        static long[] Column<T>(List<T> of, Func<T, long> value) => [.. of.Select(value)];
    }

    public void Read(SpanTable table)
    {
        using var values = new Pooled<long>();
        int count = table.Count(Kinds);
        table.Ints(Kinds, count, values);
        Parts.Clear();
        for (int i = 0; i < values.Count; i++) Parts.Add(((SegmentPart)values[i], 0, 0));
        table.Ints(Offsets, count, values);
        for (int i = 0; i < values.Count; i++) Parts[i] = (Parts[i].Part, values[i], 0);
        table.Ints(Lengths, count, values);
        for (int i = 0; i < values.Count; i++) Parts[i] = (Parts[i].Part, Parts[i].Offset, values[i]);

        // More facts than this build knows are a later one's.
        using var bytes = new PooledBytes();
        int facts = table.Count(Facts);
        if (facts < FactCount) throw new InvalidDataException("The footer of a segment says less of it than there is to say.");
        SetFacts(MemoryMarshal.Cast<byte, long>(table.Fixed(Facts, facts, sizeof(long), bytes)));

        Replaces.Clear();
        int names = table.Texts(Replaced);
        for (int i = 0; i < names; i++) Replaces.Add(System.Text.Encoding.UTF8.GetString(table.Text(i)));
    }

    // PART OF THE FORMAT: a fact is known by its place, and a new one goes to the end.
    private const int FactCount = 9;

    private long[] FactList() =>
    [
        About.Spans, About.Starts.From, About.Starts.To, About.Reach.From, About.Reach.To, About.LateCalls, About.Written, About.Generation, About.TermFrom,
    ];

    private void SetFacts(ReadOnlySpan<long> facts)
    {
        About = new SegmentFacts
        {
            Spans      = facts[0],
            Starts     = new() { From = facts[1], To = facts[2] },
            Reach      = new() { From = facts[3], To = facts[4] },
            LateCalls  = facts[5],
            Written    = facts[6],
            Generation = facts[7],
            TermFrom   = facts[8],
        };
        // Whoever reads reckons with these: that a range ends where it begins, and that the reach is the wider one.
        if (!About.Starts.IsInside(About.Reach.From, About.Reach.To) || About.Spans <= 0 || About.LateCalls < 0 || About.Generation < 0
            || !About.Starts.Overlaps(About.TermFrom, About.TermFrom))
            throw new InvalidDataException("The footer of a segment says what cannot be.");
    }
}
