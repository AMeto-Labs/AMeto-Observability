using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using Ameto.Core;

namespace Ameto.Columnar;

/// <summary>
/// A PAGE: some thousands of rows stored column by column. The rows are its owner's: events, for the
/// log store.
///
/// <para>Rows kept one after another, each with its properties as the MessagePack map it arrived as,
/// show a compressor the same key names and the same few values again and again without being able
/// to say so. A page pulls the rows apart instead: every property that rows share becomes a column
/// of its own, with its values side by side, encoded by their kind and then compressed with zstd.
/// The key names are written once a page.</para>
///
/// <para>A page stands alone: its dictionaries, its key names and its shapes are inside it, so it can
/// be read, checked or copied into another file without anything around it.</para>
///
/// <code>
/// page:
///   header (32 bytes, little-endian)
///     u32 magic "AMPG"   u8 version   u8 flags (0)   u16 chunk count
///     u32 row count      u32 directory length
///     i64 smallest timestamp   i64 largest timestamp   (in the unit of its owner's rows; UTC ticks for events)
///   directory
///     per chunk:
///       u8 kind   varint column   u8 encoding   varint value count
///       varint meta length, meta
///       u8 stream count, per stream:
///         u8 slot   varint stored length   varint raw length (0: stored as it is)   u32 CRC-32C of the stored bytes
///   u32 CRC-32C of the header and the directory
///   the streams, in directory order
/// </code>
///
/// <para>A chunk is one column. Its <c>meta</c> says how the values were laid out (see
/// <see cref="ColumnCodec"/>); each stream is one zstd frame, or the bytes as they are when zstd
/// would not make them smaller. A reader takes only the streams of the columns it needs.</para>
///
/// <para><b>Properties.</b> The <see cref="ChunkKind.Schema"/> chunk lists the page's key names, its
/// paths (a key under a parent path, so <c>Order.Total</c> is the key <c>Total</c> under the path of
/// <c>Order</c>), its columns (a path and a <see cref="PropertyType"/>) and its shapes. A SHAPE is
/// the order in which one row's map names its columns; events of one message template nearly
/// always share one. Each row stores the number of its shape, and each column stores the values of
/// the rows that have it, in row order. Shape 0 is a row with no property bytes at all, and
/// shape 1 a row kept whole in <see cref="ChunkKind.RawProperties"/>: one whose map this page
/// could not pull apart (see <see cref="MsgPackCanon"/>) or whose keys would not fit its tables.</para>
///
/// <para>Shape tokens: <c>varint entries</c>, then per entry either <c>column &lt;&lt; 1</c>, or
/// <c>(path &lt;&lt; 1) | 1</c> followed by the tokens of the map nested there.</para>
///
/// <para><b>Small columns together.</b> A column costs a line of the directory and a frame that
/// shares nothing with its neighbours: some forty bytes before its first value. Rows with hundreds
/// of properties that few of them have (a query's parameters, one name each) pay that hundreds of
/// times a page. So a writer may put the streams of its small columns one after another into the
/// stream of a <see cref="ChunkKind.PropertyGroup"/>, and list those columns in one
/// <see cref="ChunkKind.GroupedColumns"/> chunk:</para>
///
/// <code>
/// per group, in the order of the groups' numbers, per column of it:
///   varint column   u8 encoding   varint value count   varint meta length, meta
///   varint length of its stream 0   varint length of its stream 1   (0: it has none)
/// </code>
///
/// <para>A group's chunk says how many columns are its, and they fill its stream to the last byte.
/// Pages of events do not use it.</para>
/// </summary>
internal static class PageFormat
{
    public const uint Magic      = 0x47504D41;   // "AMPG"
    public const byte Version    = 1;
    public const int  HeaderSize = 32;

    /// <summary>How many chunks the page that starts at the first byte of <paramref name="page"/> lists: its header's third field.</summary>
    public static int ChunkCountOf(ReadOnlySpan<byte> page) => BinaryPrimitives.ReadUInt16LittleEndian(page.Slice(ChunkCountOffset));

    /// <summary>Where a page's header has its chunk count, a u16.</summary>
    public const int  ChunkCountOffset = 6;

    /// <summary>The most rows a page may say it has; a writer cuts far earlier.</summary>
    public const int MaxRows = 1 << 20;

    /// <summary>The most bytes one stream may say it unpacks to.</summary>
    public const int MaxStreamBytes = 1 << 30;

    public const int ShapeNone        = 0;
    public const int ShapeRaw         = 1;
    public const int FirstTableShape  = 2;

    public const int PropertyTypeCount = 6;
}

/// <summary>
/// What a chunk holds. The numbers are in files: one is never given to anything else, and all are
/// below 64, for a reader names the kinds it takes as bits of one word. Up to
/// <see cref="Exceptions"/> they are the columns of an event; from <see cref="Schema"/> to
/// <see cref="GroupedColumns"/>, what the properties of any page are kept in; from
/// <see cref="TraceTable"/> to <see cref="TimeUnit"/>, the columns of a span. From 48 on lies what a span may have
/// besides, which a reader that does not know a kind of it passes by.
/// </summary>
internal enum ChunkKind : byte
{
    Timestamps        = 1,
    Ids               = 2,
    Levels            = 3,
    Templates         = 4,
    Services          = 5,
    TracePresence     = 6,
    TraceIds          = 7,
    SpanPresence      = 8,
    SpanIds           = 9,
    ExceptionPresence = 10,
    Exceptions        = 11,
    Schema            = 12,
    Shapes            = 13,
    RawProperties     = 14,
    Property          = 15,

    /// <summary>The streams of several small property columns, one after another. Its column number is the group's, counted from 0.</summary>
    PropertyGroup     = 16,
    /// <summary>Which columns the page's groups hold, and how each is laid out; see <see cref="PageFormat"/>.</summary>
    GroupedColumns    = 17,

    // A page of spans. A trace's rows lie together, and a value a trace has once is stored once.

    /// <summary>The page's traces, 16 bytes each, in the order their rows lie.</summary>
    TraceTable        = 18,
    /// <summary>How many rows each trace has.</summary>
    TraceRows         = 19,
    /// <summary>When each trace's first span of the page starts, in the page's time unit.</summary>
    TraceStarts       = 20,
    /// <summary>How long after <see cref="TraceStarts"/> each row starts, in the page's time unit.</summary>
    StartOffsets      = 21,
    /// <summary>How long each row lasted, in the page's time unit.</summary>
    Durations         = 22,
    /// <summary>Each row's own id, 8 bytes.</summary>
    RowIds            = 23,
    /// <summary>
    /// Where each row's parent is: 0, it has none; 1, a span that is not among the trace's rows in
    /// this page, its id the next of <see cref="OutsideParents"/>; from 2 on, <c>2 + zigzag(d)</c>,
    /// the row <c>d</c> rows before this one.
    /// </summary>
    Parents           = 24,
    /// <summary>The ids of the parents that are not in the page, 8 bytes each. Left out when there are none.</summary>
    OutsideParents    = 25,
    Kinds             = 26,
    Statuses          = 27,
    /// <summary>The HTTP status a span was given out of its attributes; 0, it has none.</summary>
    HttpStatuses      = 28,
    Names             = 29,
    SpanServices      = 30,
    /// <summary>
    /// The attributes of the resource each row came from, as one map a distinct resource: the pairs
    /// every span of a sender repeats in front of its own. The page's properties are then the pairs
    /// that are the span's own.
    /// </summary>
    Resources         = 31,
    /// <summary>One value: the nanoseconds of the page's time unit. Left out when it is one.</summary>
    TimeUnit          = 32,

    /// <summary>A column of a table that is not rows with properties; its column number says which, and the owner of the table what that is.</summary>
    TableColumn       = 33,

    /// <summary>Which rows have something in <see cref="More"/>. Left out, as that is, when none has.</summary>
    MorePresence      = 48,
    /// <summary>A span's status text, its events and its links, as one value a row that has any.</summary>
    More              = 49,
}

internal enum ChunkEncoding : byte
{
    /// <summary><see cref="ColumnCodec.EncodeInts"/>.</summary>
    Ints             = 1,
    /// <summary><see cref="ColumnCodec.EncodeCodes"/>.</summary>
    Codes            = 2,
    /// <summary><see cref="ColumnCodec.EncodeBits"/>.</summary>
    Bits             = 3,
    /// <summary>meta: varint entries, then the meta of the codes. Slot 0: varint lengths, then the entries. Slot 1: the codes.</summary>
    StringDictionary = 4,
    /// <summary>meta: the meta of the lengths. Slot 0: the lengths. Slot 1: the values, one after another.</summary>
    StringPlain      = 5,
    /// <summary>Slot 0: bytes whose layout the kind of the chunk defines.</summary>
    Opaque           = 6,
    /// <summary><see cref="ColumnCodec.EncodeDoubles"/>, scaled to integers.</summary>
    DoubleScaled     = 7,
    /// <summary><see cref="ColumnCodec.EncodeDoubles"/>, the bits as they are.</summary>
    DoubleRaw        = 8,
}

/// <summary>What a property column holds. <see cref="Raw"/> is a value kept as the bytes it arrived as.</summary>
internal enum PropertyType : byte
{
    Nil    = 0,
    Bool   = 1,
    Int    = 2,
    Double = 3,
    String = 4,
    Raw    = 5,
}

/// <summary>zstd for the streams of a page, with one encoder and one decoder kept for the life of their owner.</summary>
internal sealed class ZstdCodec : IDisposable
{
    /// <summary>Below this a frame's own header eats what compression saves.</summary>
    private const int SmallestWorthCompressing = 48;

    /// <summary>
    /// In place of a level: every stream stored as it is. A page written so is the format and
    /// nothing else, which is what a hash of a file can pin — zstd promises that any build of it
    /// reads what another wrote, not that two builds write the same bytes, and the runtime brings
    /// its own. A reader needs no telling: a stream says of itself whether it is packed.
    /// </summary>
    public const int StoredOnly = int.MinValue;

    private readonly int _quality;
    private ZstandardEncoder? _encoder;
    private ZstandardDecoder? _decoder;

    /// <summary>Neither side is created before it is used: a reader never pays for an encoder.</summary>
    public ZstdCodec(int quality) => _quality = quality;

    /// <summary>
    /// Appends <paramref name="raw"/> to <paramref name="dst"/>, compressed when that is smaller.
    /// Returns the raw length to record: 0 when the bytes were stored as they are.
    /// </summary>
    public int Store(ReadOnlySpan<byte> raw, PooledBytes dst)
    {
        if (_quality != StoredOnly && raw.Length >= SmallestWorthCompressing)
        {
            int room = checked((int)ZstandardEncoder.GetMaxCompressedLength(raw.Length));
            var span = dst.GetSpan(room);
            _encoder ??= new ZstandardEncoder(_quality);
            _encoder.Reset();
            var status = _encoder.Compress(raw, span, out int consumed, out int written, isFinalBlock: true);
            if (status == OperationStatus.Done && consumed == raw.Length && written < raw.Length)
            {
                dst.Advance(written);
                return raw.Length;
            }
        }
        dst.Write(raw);
        return 0;
    }

    /// <summary>Unpacks one stream into <paramref name="dst"/>, which is exactly as long as the stream says it is.</summary>
    public void Load(ReadOnlySpan<byte> stored, bool compressed, Span<byte> dst)
    {
        if (!compressed)
        {
            if (stored.Length != dst.Length) throw new InvalidDataException("A stream stored as it is does not have the length its page gives.");
            stored.CopyTo(dst);
            return;
        }

        _decoder ??= new ZstandardDecoder();
        _decoder.Reset();
        var status = _decoder.Decompress(stored, dst, out int consumed, out int written);
        if (status != OperationStatus.Done || consumed != stored.Length || written != dst.Length)
            throw new InvalidDataException(
                $"A compressed stream of a page did not unpack to the {dst.Length} bytes its page gives ({status}, {written} written).");
    }

    public void Dispose()
    {
        _encoder?.Dispose();
        _decoder?.Dispose();
    }
}

/// <summary>
/// Puts the chunks of one page together: the directory as the chunks arrive, their streams
/// compressed behind it, and the header last, once everything it counts is known.
/// </summary>
internal sealed class PageAssembler : IDisposable
{
    /// <summary>
    /// A property column shares a stream when its own are at most this long together and few rows
    /// have it, or when they are so short that no reader notices (<see cref="TinyColumnBytes"/>).
    /// </summary>
    private const int SmallColumnBytes = 8 * 1024, TinyColumnBytes = 512;

    /// <summary>
    /// "Few": a row in eight. A column many rows have is one many questions ask for, and asking for
    /// a column of a group unpacks the group.
    /// </summary>
    private const int FewRows = 8;

    /// <summary>
    /// A group is closed before it would pass this. It is what a reader unpacks for one value of one
    /// of its columns: some tens of microseconds.
    /// </summary>
    public const int GroupBytes = 128 * 1024;

    private readonly PooledBytes _directory = new(2048);
    private readonly PooledBytes _streams   = new(64 * 1024);
    private readonly ZstdCodec   _zstd;
    private int _chunks;
    private int _streamCountAt = -1;

    // The group being filled, the list of the columns of all groups, and the rows of the page while
    // small columns are to be grouped (0: every column has streams of its own).
    private readonly PooledBytes _group   = new();
    private readonly PooledBytes _grouped = new();
    private int _groupRows, _groups, _columnsInGroup, _groupedColumns;

    /// <summary>Working room for the encoders: the meta and up to two streams of the chunk being written.</summary>
    public readonly PooledBytes  Meta     = new(64);
    public readonly PooledBytes  StreamA  = new(16 * 1024);
    public readonly PooledBytes  StreamB  = new(16 * 1024);
    public readonly Pooled<long> Scratch  = new();
    public readonly Pooled<long> Scratch2 = new();

    public PageAssembler(int zstdQuality) => _zstd = new ZstdCodec(zstdQuality);

    public void Begin()
    {
        _directory.Clear();
        _streams.Clear();
        _chunks = 0;
        _streamCountAt = -1;
        _groupRows = 0;
    }

    /// <summary>
    /// From here to <see cref="EndGroups"/> the small property columns of the page, which has
    /// <paramref name="rows"/> rows, share streams.
    /// </summary>
    public void BeginGroups(int rows)
    {
        _group.Clear();
        _grouped.Clear();
        _groups = _columnsInGroup = _groupedColumns = 0;
        _groupRows = rows;
    }

    /// <summary>Writes the last group and the list of what the groups hold, when a column went into one.</summary>
    public void EndGroups()
    {
        CloseGroup();
        _groupRows = 0;
        if (_groupedColumns == 0) return;
        BeginChunk(ChunkKind.GroupedColumns, 0, ChunkEncoding.Opaque, _groupedColumns, default);
        AddStream(0, _grouped.Written);
    }

    private void CloseGroup()
    {
        if (_columnsInGroup == 0) return;
        BeginChunk(ChunkKind.PropertyGroup, _groups++, ChunkEncoding.Opaque, _columnsInGroup, default);
        AddStream(0, _group.Written);
        _group.Clear();
        _columnsInGroup = 0;
    }

    private bool SharesAStream(int valueCount, long bytes) =>
        bytes <= TinyColumnBytes || (bytes <= SmallColumnBytes && (long)valueCount * FewRows <= _groupRows);

    /// <summary>Writes one chunk with its streams, the second of them only when the encoding has two.</summary>
    public void Chunk(ChunkKind kind, int column, ChunkEncoding encoding, int valueCount,
                      ReadOnlySpan<byte> meta, ReadOnlySpan<byte> first, ReadOnlySpan<byte> second = default)
    {
        if (_groupRows == 0 || kind != ChunkKind.Property || !SharesAStream(valueCount, (long)first.Length + second.Length))
        {
            BeginChunk(kind, column, encoding, valueCount, meta);
            AddStream(0, first);
            AddStream(1, second);
            return;
        }

        if (_group.Length > 0 && _group.Length + first.Length + second.Length > GroupBytes) CloseGroup();
        _grouped.WriteVarUInt((uint)column);
        _grouped.WriteByte((byte)encoding);
        _grouped.WriteVarUInt((uint)valueCount);
        _grouped.WriteVarUInt((uint)meta.Length);
        _grouped.Write(meta);
        _grouped.WriteVarUInt((uint)first.Length);
        _grouped.WriteVarUInt((uint)second.Length);
        _group.Write(first);
        _group.Write(second);
        _columnsInGroup++;
        _groupedColumns++;
    }

    private void ClearScratch()
    {
        Meta.Clear();
        StreamA.Clear();
        StreamB.Clear();
    }

    private void BeginChunk(ChunkKind kind, int column, ChunkEncoding encoding, int valueCount, ReadOnlySpan<byte> meta)
    {
        _directory.WriteByte((byte)kind);
        _directory.WriteVarUInt((uint)column);
        _directory.WriteByte((byte)encoding);
        _directory.WriteVarUInt((uint)valueCount);
        _directory.WriteVarUInt((uint)meta.Length);
        _directory.Write(meta);
        _streamCountAt = _directory.Length;
        _directory.WriteByte(0);
        _chunks++;
    }

    /// <summary>A stream of the chunk begun last; an empty one is left out.</summary>
    private void AddStream(byte slot, ReadOnlySpan<byte> raw)
    {
        if (raw.IsEmpty) return;
        int at        = _streams.Length;
        int rawLength = _zstd.Store(raw, _streams);
        var stored    = _streams.Written.Slice(at);

        _directory.WriteByte(slot);
        _directory.WriteVarUInt((uint)stored.Length);
        _directory.WriteVarUInt((uint)rawLength);
        _directory.WriteUInt32(Crc32c.Append(0, stored));
        _directory.WrittenSpan[_streamCountAt]++;
    }

    public void IntChunk(ChunkKind kind, int column, ReadOnlySpan<long> values, bool tryDelta)
    {
        ClearScratch();
        ColumnCodec.EncodeInts(values, tryDelta, Scratch, Meta, StreamA);
        Chunk(kind, column, ChunkEncoding.Ints, values.Length, Meta.Written, StreamA.Written);
    }

    public void CodeChunk(ChunkKind kind, int column, ReadOnlySpan<int> codes)
    {
        ClearScratch();
        ColumnCodec.EncodeCodes(codes, Meta, StreamA);
        Chunk(kind, column, ChunkEncoding.Codes, codes.Length, Meta.Written, StreamA.Written);
    }

    public void BitChunk(ChunkKind kind, int column, ReadOnlySpan<byte> flags)
    {
        ClearScratch();
        ColumnCodec.EncodeBits(flags, Meta, StreamA);
        Chunk(kind, column, ChunkEncoding.Bits, flags.Length, Meta.Written, StreamA.Written);
    }

    public void DoubleChunk(ChunkKind kind, int column, ReadOnlySpan<long> bits)
    {
        ClearScratch();
        int exponent = ColumnCodec.EncodeDoubles(bits, Scratch, Scratch2, Meta, StreamA);
        Chunk(kind, column, exponent >= 0 ? ChunkEncoding.DoubleScaled : ChunkEncoding.DoubleRaw, bits.Length, Meta.Written, StreamA.Written);
    }

    public void OpaqueChunk(ChunkKind kind, int column, int valueCount, ReadOnlySpan<byte> bytes) =>
        Chunk(kind, column, ChunkEncoding.Opaque, valueCount, default, bytes);

    /// <summary>Appends the finished page to <paramref name="output"/> and returns its length.</summary>
    public int Finish(int rowCount, long minTimestamp, long maxTimestamp, PooledBytes output)
    {
        if (_chunks > ushort.MaxValue) throw new InvalidOperationException("A page cannot hold more than 65,535 chunks.");

        int start  = output.Length;
        var header = output.GetSpan(PageFormat.HeaderSize).Slice(0, PageFormat.HeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header, PageFormat.Magic);
        header[4] = PageFormat.Version;
        header[5] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(6), (ushort)_chunks);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(8), (uint)rowCount);
        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(12), (uint)_directory.Length);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(16), minTimestamp);
        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(24), maxTimestamp);
        output.Advance(PageFormat.HeaderSize);

        output.Write(_directory.Written);
        output.WriteUInt32(Crc32c.Append(0, output.Written.Slice(start)));
        output.Write(_streams.Written);
        return output.Length - start;
    }

    public void Dispose()
    {
        _directory.Dispose();
        _streams.Dispose();
        _group.Dispose();
        _grouped.Dispose();
        _zstd.Dispose();
        Meta.Dispose();
        StreamA.Dispose();
        StreamB.Dispose();
        Scratch.Dispose();
        Scratch2.Dispose();
    }
}
