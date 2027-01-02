using System.Buffers;
using System.Buffers.Binary;
using K4os.Compression.LZ4;
using Microsoft.Win32.SafeHandles;
using Ameto.Core;

namespace Ameto.Storage;

/// <summary>What the header of a log segment of an older format says of the file.</summary>
internal readonly record struct OldFormatHeader(
    ushort Version, uint NodeId, ulong SegmentId, long MinTimestampTicks, long MaxTimestampTicks, uint EventCount, LogLevel MinLevel);

/// <summary>
/// A block of an older-format file unpacks to more than its reader was told it may hold. Not damage:
/// what a host reads at once is the host's, and a larger one reads the same file.
/// </summary>
internal sealed class OldFormatBlockTooLargeException(string path, long bytes, long most)
    : Exception($"A block of {path} unpacks to {bytes} bytes, and this host reads {most} at once");

/// <summary>
/// The events of ONE log segment written in an older format (v4 to v7), in file order, for a
/// <see cref="SegmentWriter"/> to write again in the format this build reads.
///
/// <para>Those formats share their rows: a file is a run of LZ4 blocks, each holding nine columns
/// for some hundreds of events, and a block index at the end names where each begins. What changed
/// from one to the next is what stands beside the rows — the index sections, the group directory,
/// a block's first ordinal and its earliest time — and none of that is read here: an index is
/// built anew for the file that is written. So one reader reads all four.</para>
///
/// <para><b>Read only, and by plain reads</b> — never mapped. A mapped file cannot be renamed or
/// deleted on Windows, and this one is renamed the moment its events are served again, and may
/// be deleted under the reader by retention, whose term for it may run out meanwhile: opened
/// with <see cref="FileShare.Delete"/>, it lets both happen and reads on to its end.</para>
///
/// <para><b>Nothing of the file is trusted.</b> It is months old and was written by another build:
/// every offset, count and length is held to the bytes that are there, and a file that fails one
/// is named as damaged (<see cref="FileBounds.DescribesContent"/>) before a row of it is handed
/// out wrong. One block is held at a time, whatever the file's size.</para>
/// </summary>
internal sealed class OldFormatSegmentSource : ISegmentEventSource, IDisposable
{
    private const uint MagicHeader = 0x52_44_4C_47;   // "RDLG"
    private const uint MagicFooter = 0x52_44_46_54;   // "RDFT"

    /// <summary>The formats this reads: v4 gave a row its trace, span and service, and nothing older is any release's file.</summary>
    internal const ushort OldestVersion = 4, NewestVersion = 7;

    /// <summary>The bytes of the header that are read, and the footer: 44 bytes in every one of these formats.</summary>
    private const int HeaderBytes = 39, FooterBytes = 44;

    /// <summary>A block's own header: its row count, its earliest time, its lowest id, its column count.</summary>
    private const int BlockHeaderBytes = 4 + 8 + 8 + 1;

    /// <summary>The least a row takes of a block: its time, its level and its id.</summary>
    private const int LeastRowBytes = 8 + 1 + 8;

    /// <summary>
    /// The most a block of these formats unpacks to: no writer of them made a block above one chunk
    /// of a tier's payload and its framing, and the readers of the releases that wrote them refused
    /// a frame above twice the chunk as torn. So does this one.
    /// </summary>
    internal const long MostAnyBlockBytes = 2 * HotTierSegment.ChunkPayloadBytes;

    /// <summary>The bytes of the block index held at once while its entries are checked: the index is as long as the file makes it.</summary>
    private const int IndexWindowBytes = 64 * 1024;

    private readonly SafeFileHandle  _file;
    private readonly string          _path;
    private readonly long            _length;
    private readonly long            _mostBlockBytes;
    private readonly long            _indexAt;      // of the index's first entry
    private readonly long            _blocksEnd;    // where the blocks' part of the file ends: at the index's count
    private readonly int             _blockCount, _stride;
    private readonly Utf8StringTable _strings = new();

    private byte[] _block = [];
    private int    _blockLength;
    private int    _blockIndex = -1;
    private int    _row;
    private Layout _layout;

    private long  _lastTicks = long.MinValue;
    private ulong _lastId;

    public OldFormatHeader Header { get; }

    /// <summary>The rows handed out so far.</summary>
    public long EventsRead { get; private set; }

    /// <summary>The blocks the file's index names.</summary>
    public int BlockCount => _blockCount;

    /// <summary>
    /// The header of <paramref name="path"/>, when it is a log segment of one of the formats this
    /// reads. False for any other file, and for one that cannot be read just now.
    /// </summary>
    public static bool TryReadHeader(string path, out OldFormatHeader header) => TryReadHeader(path, out header, out _);

    /// <param name="notOne">
    /// The file was read, and does not begin as a segment of these formats does: no later look finds
    /// a header in it. False where the read itself failed, which says nothing of the bytes.
    /// </param>
    public static bool TryReadHeader(string path, out OldFormatHeader header, out bool notOne)
    {
        header = default;
        notOne = false;
        try
        {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> bytes = stackalloc byte[HeaderBytes];
            if (RandomAccess.GetLength(file) < HeaderBytes + FooterBytes)
            {
                notOne = true;
                return false;
            }
            if (!TryFill(file, bytes, 0)) return false;   // shorter than it was a moment ago
            if (TryParseHeader(bytes, out header)) return true;
            notOne = true;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryParseHeader(ReadOnlySpan<byte> bytes, out OldFormatHeader header)
    {
        header = default;
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes) != MagicHeader) return false;
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]);
        byte   level   = bytes[38];
        if (version < OldestVersion || version > NewestVersion || level > (byte)LogLevel.Fatal) return false;
        // The two bounds are the earliest and the latest of the file's events (0 and 0 with none): a pair
        // that runs back, or lies outside what a time can be, is no header a writer left. Every row is
        // held to them, so no row leaves here with a time that is none.
        long min = BinaryPrimitives.ReadInt64LittleEndian(bytes[18..]), max = BinaryPrimitives.ReadInt64LittleEndian(bytes[26..]);
        if (min < 0 || max > DateTime.MaxValue.Ticks || min > max) return false;
        header = new OldFormatHeader(
            version,
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[6..]),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[10..]),
            min,
            max,
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[34..]),
            (LogLevel)level);
        return true;
    }

    /// <summary>
    /// Opens <paramref name="path"/> and reads its header and its block index.
    /// </summary>
    /// <param name="mostBlockBytes">
    /// The most one block may unpack to: a block is held whole, and a file with a larger one is
    /// refused with <see cref="OldFormatBlockTooLargeException"/> when the read reaches it.
    /// </param>
    /// <exception cref="InvalidDataException">The file is not one of these formats, or its bytes do not hold together.</exception>
    public static OldFormatSegmentSource Open(string path, long mostBlockBytes)
    {
        var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.SequentialScan);
        try { return new OldFormatSegmentSource(file, path, mostBlockBytes); }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private OldFormatSegmentSource(SafeFileHandle file, string path, long mostBlockBytes)
    {
        _file           = file;
        _path           = path;
        _mostBlockBytes = mostBlockBytes;
        _length         = RandomAccess.GetLength(file);
        if (_length < HeaderBytes + FooterBytes)
            throw new InvalidDataException($"{path} is {_length} bytes, shorter than a segment's header and footer");

        Span<byte> head = stackalloc byte[HeaderBytes];
        Fill(head, 0);
        if (!TryParseHeader(head, out var header))
            throw new InvalidDataException(
                $"{path} does not begin as a log segment of format v{OldestVersion} to v{NewestVersion} does");
        Header = header;

        long footerAt = _length - FooterBytes;
        Span<byte> foot = stackalloc byte[FooterBytes];
        Fill(foot, footerAt);
        if (BinaryPrimitives.ReadUInt32LittleEndian(foot[40..]) != MagicFooter)
            throw new InvalidDataException($"Segment footer magic mismatch in {path}");

        // The index lies between the header and the footer, and its count is read AT it.
        long indexAt = BinaryPrimitives.ReadInt64LittleEndian(foot[24..]);
        if (indexAt < HeaderBytes || indexAt > footerAt - 4)
            throw new InvalidDataException($"Block index of {path} is named at {indexAt}, outside the file's {_length} bytes");
        Span<byte> four = stackalloc byte[4];
        Fill(four, indexAt);
        int count  = BinaryPrimitives.ReadInt32LittleEndian(four);
        int stride = header.Version >= 5 ? 20 : 16;   // v5 gave an entry its block's first ordinal
        FileBounds.RequireCountFits(count, footerAt - indexAt - 4, stride, "Block index", path);
        if (count == 0 && header.EventCount > 0)
            throw new InvalidDataException(
                $"Segment {path} counts {header.EventCount} events in its header and lists no block — a lost or torn block index");

        _indexAt    = indexAt + 4;
        _blocksEnd  = indexAt;
        _blockCount = count;
        _stride     = stride;

        // Every entry is checked here, before a row is handed out, and none is kept: the count is held
        // only to the bytes between the index and the footer, which a torn offset can make most of the
        // file. Read a window at a time, the index costs the same whatever it claims to be.
        byte[] rented = LargeArrayPool<byte>.Shared.Rent(IndexWindowBytes);
        try
        {
            int perWindow = IndexWindowBytes / stride;
            for (int first = 0; first < count; first += perWindow)
            {
                int entries = Math.Min(perWindow, count - first);
                Fill(rented.AsSpan(0, entries * stride), _indexAt + (long)first * stride);
                for (int i = 0; i < entries; i++)
                    RequireBlockAt(BinaryPrimitives.ReadInt64LittleEndian(rented.AsSpan(i * stride, 8)), first + i);
            }
        }
        finally { LargeArrayPool<byte>.Shared.Return(rented); }
    }

    /// <summary>A block's frame is eight bytes AT its offset, between the header and the index.</summary>
    private void RequireBlockAt(long at, int index)
    {
        if (at < HeaderBytes || at > _blocksEnd - 8)
            throw new InvalidDataException($"Block {index} of {_path} is named at {at}, outside the blocks' part of the file");
    }

    /// <summary>
    /// The next row, valid until the call after it. False at the end of the file — reached only
    /// when the rows read are as many as the header counts.
    /// </summary>
    /// <exception cref="InvalidDataException">A block does not hold together, the rows are not in (time, id) order, or their number is not the header's.</exception>
    /// <exception cref="OldFormatBlockTooLargeException">A block is larger than this reader may hold.</exception>
    public bool TryReadNext(out SegmentEventRef ev)
    {
        while (_blockIndex < 0 || _row >= _layout.Rows)
        {
            if (_blockIndex + 1 >= _blockCount)
            {
                if (EventsRead != Header.EventCount)
                    throw new InvalidDataException(
                        $"{_path} holds {EventsRead} events in its blocks and counts {Header.EventCount} in its header");
                ev = default;
                return false;
            }
            LoadBlock(++_blockIndex);
        }

        ReadOnlySpan<byte> block = _block.AsSpan(0, _blockLength);
        int i = _row++;
        long  ticks = _layout.MinTicks + BinaryPrimitives.ReadInt64LittleEndian(block.Slice(_layout.Times + i * 8, 8));
        ulong id    = _layout.MinId + BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(_layout.Ids + i * 8, 8));
        byte  level = block[_layout.Levels + i];
        if (level > (byte)LogLevel.Fatal)
            throw new InvalidDataException($"Block {_blockIndex} of {_path} gives a row the level {level}, which is none");
        // The header's bounds and its lowest level were taken from these rows by the writer of every one
        // of these formats, and what is asked of the file is asked by them: which deletions reach its
        // events, and when its term has passed. A row outside them is a byte that changed since —
        // a packed block carries no checksum — and is not written again as if it were an event.
        if (ticks < Header.MinTimestampTicks || ticks > Header.MaxTimestampTicks || level < (byte)Header.MinLevel)
            throw new InvalidDataException(
                $"Block {_blockIndex} of {_path} holds a row outside the times or below the level its header names");
        // The writer is handed rows in the order of the file it writes, and its index and its pages
        // rest on that order: a file that is out of it is not written again as if it were in it.
        if (ticks < _lastTicks || (ticks == _lastTicks && id < _lastId))
            throw new InvalidDataException(
                $"Block {_blockIndex} of {_path} holds a row before the one it follows: the file is not in (time, id) order");
        _lastTicks = ticks;
        _lastId    = id;

        ulong traceHi = 0, traceLo = 0, span = 0;
        if (_layout.TraceLength >= (i + 1) * 16)
        {
            traceHi = BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(_layout.Traces + i * 16, 8));
            traceLo = BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(_layout.Traces + i * 16 + 8, 8));
        }
        if (_layout.SpanLength >= (i + 1) * 8)
            span = BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(_layout.Spans + i * 8, 8));

        string  template = _strings.Get(_layout.Templates.Of(block, i)) ?? string.Empty;
        string? service  = _strings.Get(_layout.Services.Of(block, i));

        // The exception and the properties go as the bytes they are, like every writer's source hands them.
        ev = new SegmentEventRef(id, ticks, (LogLevel)level, traceHi, traceLo, span, template, service,
                                 _layout.Properties.Of(block, i), _layout.Exceptions.Of(block, i));
        EventsRead++;
        return true;
    }

    private void LoadBlock(int index)
    {
        Span<byte> frame = stackalloc byte[8];
        Fill(frame, _indexAt + (long)index * _stride);
        long at = BinaryPrimitives.ReadInt64LittleEndian(frame);
        RequireBlockAt(at, index);

        Fill(frame, at);
        int unpacked = BinaryPrimitives.ReadInt32LittleEndian(frame);
        int packed   = BinaryPrimitives.ReadInt32LittleEndian(frame[4..]);
        // Both sizes are structure, and each is held from both sides before a byte is rented for it.
        // The unpacked one: by the most LZ4 makes of a byte, 255 — a ratio above it is no large block,
        // it is a torn field — and by the most any block of these formats is. The packed one: by the
        // file that must hold it, and by the most LZ4 makes of a block in which nothing repeats, which
        // is the buffer every writer of these formats packed into; the file alone would let a torn
        // word rent as much as the file is long.
        if (unpacked < BlockHeaderBytes || packed <= 0 || at + 8 + packed > _length
            || unpacked > 255L * packed || unpacked > MostAnyBlockBytes || packed > LZ4Codec.MaximumOutputSize(unpacked))
            throw new InvalidDataException(
                $"Block {index} at {at} in {_path} stores sizes {unpacked}/{packed} that do not fit the file — a torn block frame");
        if (unpacked > _mostBlockBytes)
            throw new OldFormatBlockTooLargeException(_path, unpacked, _mostBlockBytes);

        if (_block.Length < unpacked)
        {
            // Rented before the one in hand goes back: a rent that fails leaves the field holding an array that is still ours.
            byte[] grown = LargeArrayPool<byte>.Shared.Rent(unpacked);
            if (_block.Length > 0) LargeArrayPool<byte>.Shared.Return(_block);
            _block = grown;
        }
        _blockLength = 0;

        byte[] compressed = LargeArrayPool<byte>.Shared.Rent(packed);
        try
        {
            Fill(compressed.AsSpan(0, packed), at + 8);
            if (LZ4Codec.Decode(compressed, 0, packed, _block, 0, unpacked) != unpacked)
                throw new InvalidDataException($"Corrupt block {index} at {at} in {_path}");
        }
        finally { LargeArrayPool<byte>.Shared.Return(compressed); }

        _layout      = Layout.Parse(_block.AsSpan(0, unpacked), _path, index);
        _blockLength = unpacked;
        _row         = 0;
    }

    private void Fill(Span<byte> into, long offset)
    {
        if (!TryFill(_file, into, offset))
            throw new EndOfStreamException($"{_path} ends before the {into.Length} bytes its structure names at {offset}");
    }

    private static bool TryFill(SafeFileHandle file, Span<byte> into, long offset)
    {
        while (!into.IsEmpty)
        {
            int read = RandomAccess.Read(file, into, offset);
            if (read <= 0) return false;
            into    = into[read..];
            offset += read;
        }
        return true;
    }

    public void Dispose()
    {
        if (_block.Length > 0)
        {
            LargeArrayPool<byte>.Shared.Return(_block);
            _block = [];
        }
        _blockLength = 0;
        _file.Dispose();
    }

    /// <summary>
    /// A column of texts in an unpacked block: one more offset than there are rows, four bytes each,
    /// then the texts end to end. <see cref="At"/> below zero is a column the block does not have,
    /// whose every row is empty.
    /// </summary>
    private readonly struct TextColumn(int at, int rows)
    {
        public int At => at;

        public ReadOnlySpan<byte> Of(ReadOnlySpan<byte> block, int row)
        {
            if (at < 0) return default;
            int start = (int)BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(at + row * 4, 4));
            int end   = (int)BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(at + (row + 1) * 4, 4));
            return end > start ? block.Slice(at + (rows + 1) * 4 + start, end - start) : default;
        }
    }

    /// <summary>Where the columns of one unpacked block lie: parsed and checked once a block, not once a row.</summary>
    private struct Layout
    {
        public int   Rows;
        public long  MinTicks;
        public ulong MinId;
        public int   Times, Levels, Ids;
        public int   Traces, TraceLength, Spans, SpanLength;
        public TextColumn Templates, Exceptions, Properties, Services;

        public static Layout Parse(ReadOnlySpan<byte> block, string path, int index)
        {
            var layout = default(Layout);
            layout.Times = layout.Levels = layout.Ids = -1;
            uint rows = BinaryPrimitives.ReadUInt32LittleEndian(block);
            // A count the block cannot hold is a claim about its bytes: every row has a time, a level and an id.
            if (rows > (uint)((block.Length - BlockHeaderBytes) / LeastRowBytes))
                throw Torn(path, index, $"counts {rows} rows in {block.Length} bytes");
            layout.Rows     = (int)rows;
            layout.MinTicks = BinaryPrimitives.ReadInt64LittleEndian(block[4..]);
            layout.MinId    = BinaryPrimitives.ReadUInt64LittleEndian(block[12..]);
            layout.Templates = layout.Exceptions = layout.Properties = layout.Services = new TextColumn(-1, layout.Rows);

            int columns = block[20];
            int at      = BlockHeaderBytes;
            for (int c = 0; c < columns; c++)
            {
                if (block.Length - at < 5) throw Torn(path, index, $"ends inside the header of its column {c}");
                byte id     = block[at];
                uint length = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(at + 1, 4));
                at += 5;
                if (length > (uint)(block.Length - at)) throw Torn(path, index, $"gives its column {id} {length} bytes, more than it has left");
                int bytes = (int)length;
                switch (id)
                {
                    case 1: layout.Times  = Fixed(at, bytes, layout.Rows * 8, id, path, index); break;
                    case 2: layout.Levels = Fixed(at, bytes, layout.Rows,     id, path, index); break;
                    case 3: layout.Ids    = Fixed(at, bytes, layout.Rows * 8, id, path, index); break;
                    case 4: layout.Templates  = Texts(block, at, bytes, layout.Rows, id, path, index); break;
                    case 5: layout.Exceptions = Texts(block, at, bytes, layout.Rows, id, path, index); break;
                    case 6: layout.Properties = Texts(block, at, bytes, layout.Rows, id, path, index); break;
                    case 7: layout.Traces = at; layout.TraceLength = bytes; break;
                    case 8: layout.Spans  = at; layout.SpanLength  = bytes; break;
                    case 9: layout.Services   = Texts(block, at, bytes, layout.Rows, id, path, index); break;
                    default: break;   // a column no reader of these formats knew: passed over, as they passed over it
                }
                at += bytes;
            }
            if (layout.Rows > 0 && (layout.Times < 0 || layout.Levels < 0 || layout.Ids < 0))
                throw Torn(path, index, "has no column of times, of levels or of ids");
            return layout;
        }

        private static int Fixed(int at, int bytes, int needed, byte id, string path, int index) =>
            bytes >= needed ? at : throw Torn(path, index, $"gives its column {id} {bytes} bytes where its rows take {needed}");

        /// <summary>
        /// A column of texts whose offsets hold: they do not run back, and the last is within the
        /// texts. Checked here, for every row of the block at once, so that no row is handed out
        /// as a slice of another column.
        /// </summary>
        private static TextColumn Texts(ReadOnlySpan<byte> block, int at, int bytes, int rows, byte id, string path, int index)
        {
            // Empty altogether: the block has the column and no row has a text in it.
            if (bytes == 0) return new TextColumn(-1, rows);
            int offsets = (rows + 1) * 4;
            if (bytes < offsets) throw Torn(path, index, $"gives its column {id} {bytes} bytes, less than its {rows + 1} offsets take");
            uint texts = (uint)(bytes - offsets), last = 0;
            for (int row = 0; row <= rows; row++)
            {
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(at + row * 4, 4));
                if (offset < last || offset > texts)
                    throw Torn(path, index, $"has an offset of its column {id} that runs back, or past the column's end");
                last = offset;
            }
            return new TextColumn(at, rows);
        }

        private static InvalidDataException Torn(string path, int index, string what) =>
            new($"Block {index} of {path} {what} — a torn block");
    }
}
