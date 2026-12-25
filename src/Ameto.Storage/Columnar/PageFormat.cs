using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using Ameto.Core;

namespace Ameto.Storage.Columnar;

/// <summary>
/// A PAGE: up to <see cref="PageBuilder.DefaultMaxRows"/> events stored column by column.
///
/// <para>The block of a v7 segment keeps each event's properties as the MessagePack map it arrived as,
/// one after another, and LZ4 over 64 KB sees the same key names and the same few values again and
/// again without being able to say so. A page pulls the events apart instead: every property that
/// events share becomes a column of its own, with its values side by side, encoded by their kind
/// and then compressed with zstd. The key names are written once a page.</para>
///
/// <para>A page stands alone: its dictionaries, its key names and its shapes are inside it, so it can
/// be read, checked or copied into another file without anything around it.</para>
///
/// <code>
/// page:
///   header (32 bytes, little-endian)
///     u32 magic "AMPG"   u8 version   u8 flags (0)   u16 chunk count
///     u32 row count      u32 directory length
///     i64 smallest timestamp   i64 largest timestamp   (UTC ticks)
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
/// the order in which one event's map names its columns; events of one message template nearly
/// always share one. Each row stores the number of its shape, and each column stores the values of
/// the rows that have it, in row order. Shape 0 is an event with no property bytes at all, and
/// shape 1 an event kept whole in <see cref="ChunkKind.RawProperties"/>: one whose map this page
/// could not pull apart (see <see cref="MsgPackCanon"/>) or whose keys would not fit its tables.</para>
///
/// <para>Shape tokens: <c>varint entries</c>, then per entry either <c>column &lt;&lt; 1</c>, or
/// <c>(path &lt;&lt; 1) | 1</c> followed by the tokens of the map nested there.</para>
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

    /// <summary>
    /// The most chunks a page a writer makes lists: one of each kind, and of
    /// <see cref="ChunkKind.Property"/> a column at the most each (<see cref="PageBuilder.MaxColumns"/>).
    /// A count read ahead of the page's checksum is held to this, so that a torn one is not taken
    /// for a page wider than pages are.
    /// </summary>
    public const int  MaxChunks = (int)ChunkKind.Property - 1 + PageBuilder.MaxColumns;

    /// <summary>The most rows a page may say it has; a writer cuts far earlier.</summary>
    public const int MaxRows = 1 << 20;

    /// <summary>The most bytes one stream may say it unpacks to.</summary>
    public const int MaxStreamBytes = 1 << 30;

    public const int ShapeNone        = 0;
    public const int ShapeRaw         = 1;
    public const int FirstTableShape  = 2;

    public const int PropertyTypeCount = 6;
}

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
    private readonly PooledBytes _directory = new(2048);
    private readonly PooledBytes _streams   = new(64 * 1024);
    private readonly ZstdCodec   _zstd;
    private int _chunks;
    private int _streamCountAt = -1;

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
    }

    private void ClearScratch()
    {
        Meta.Clear();
        StreamA.Clear();
        StreamB.Clear();
    }

    public void BeginChunk(ChunkKind kind, int column, ChunkEncoding encoding, int valueCount, ReadOnlySpan<byte> meta)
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
    public void AddStream(byte slot, ReadOnlySpan<byte> raw)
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
        BeginChunk(kind, column, ChunkEncoding.Ints, values.Length, Meta.Written);
        AddStream(0, StreamA.Written);
    }

    public void CodeChunk(ChunkKind kind, int column, ReadOnlySpan<int> codes)
    {
        ClearScratch();
        ColumnCodec.EncodeCodes(codes, Meta, StreamA);
        BeginChunk(kind, column, ChunkEncoding.Codes, codes.Length, Meta.Written);
        AddStream(0, StreamA.Written);
    }

    public void BitChunk(ChunkKind kind, int column, ReadOnlySpan<byte> flags)
    {
        ClearScratch();
        ColumnCodec.EncodeBits(flags, Meta, StreamA);
        BeginChunk(kind, column, ChunkEncoding.Bits, flags.Length, Meta.Written);
        AddStream(0, StreamA.Written);
    }

    public void DoubleChunk(ChunkKind kind, int column, ReadOnlySpan<long> bits)
    {
        ClearScratch();
        int exponent = ColumnCodec.EncodeDoubles(bits, Scratch, Scratch2, Meta, StreamA);
        BeginChunk(kind, column, exponent >= 0 ? ChunkEncoding.DoubleScaled : ChunkEncoding.DoubleRaw, bits.Length, Meta.Written);
        AddStream(0, StreamA.Written);
    }

    public void OpaqueChunk(ChunkKind kind, int column, int valueCount, ReadOnlySpan<byte> bytes)
    {
        BeginChunk(kind, column, ChunkEncoding.Opaque, valueCount, default);
        AddStream(0, bytes);
    }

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
        _zstd.Dispose();
        Meta.Dispose();
        StreamA.Dispose();
        StreamB.Dispose();
        Scratch.Dispose();
        Scratch2.Dispose();
    }
}
