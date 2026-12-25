using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Ameto.Core;

namespace Ameto.Storage.Columnar;

/// <summary>
/// Reads one page written by <see cref="PageBuilder"/>.
///
/// <para>Nothing is unpacked until it is asked for: a caller that wants the timestamps and levels of
/// a page pays for those two columns, and one that wants three events pays for the columns those
/// three events have. Every stream is checked against its CRC before it is used, and every number
/// that is an index is checked against the table it points into, so a damaged page is an
/// <see cref="InvalidDataException"/> and never a wrong event.</para>
///
/// <para>One reader serves many pages: <see cref="Open"/> forgets the last page and keeps the
/// buffers. It is not safe for two threads at once.</para>
/// </summary>
internal sealed class PageReader : IDisposable
{
    /// <summary>Maps inside maps a shape may describe; a writer stops at <see cref="PageBuilder.MaxShredDepth"/>.</summary>
    private const int MaxShapeDepth = 32;

    private const int SystemKinds = 16;

    [StructLayout(LayoutKind.Sequential)]
    private struct Chunk
    {
        public ChunkKind     Kind;
        public ChunkEncoding Encoding;
        public int Column;
        public int ValueCount;
        public int MetaOffset, MetaLength;
        public int FirstStream, StreamCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamRef
    {
        public byte Slot;
        public int  Offset;
        public int  StoredLength;
        public int  RawLength;      // 0: stored as it is
        public uint Crc;
    }

    private sealed class Strings : IDisposable
    {
        public bool Loaded, Dictionary;
        public int  Count;
        public readonly PooledBytes Bytes   = new(1024);
        public readonly Pooled<int> Offsets = new();
        public readonly Pooled<int> Codes   = new();

        public ReadOnlySpan<byte> Get(int index)
        {
            if ((uint)index >= (uint)Count) throw NoSuchValue(index, Count);
            int entry = Dictionary ? Codes[index] : index;
            var offsets = Offsets.Span;
            return Bytes.Written.Slice(offsets[entry], offsets[entry + 1] - offsets[entry]);
        }

        /// <summary><see cref="Get"/> as memory of the column: good while the page is open.</summary>
        public ReadOnlyMemory<byte> GetMemory(int index)
        {
            if ((uint)index >= (uint)Count) throw NoSuchValue(index, Count);
            int entry = Dictionary ? Codes[index] : index;
            var offsets = Offsets.Span;
            return Bytes.WrittenMemory.Slice(offsets[entry], offsets[entry + 1] - offsets[entry]);
        }

        /// <summary>The distinct places a value is kept at: the dictionary's entries, or one for each value.</summary>
        public int Slots => Offsets.Count - 1;

        /// <summary>The slot value <paramref name="index"/> is kept at.</summary>
        public int SlotOf(int index)
        {
            if ((uint)index >= (uint)Count) throw NoSuchValue(index, Count);
            return Dictionary ? Codes[index] : index;
        }

        public ReadOnlySpan<byte> Slot(int slot)
        {
            if ((uint)slot >= (uint)Slots) throw NoSuchValue(slot, Slots);
            var offsets = Offsets.Span;
            return Bytes.Written.Slice(offsets[slot], offsets[slot + 1] - offsets[slot]);
        }

        public void Dispose()
        {
            Bytes.Dispose();
            Offsets.Dispose();
            Codes.Dispose();
        }
    }

    private sealed class Flags : IDisposable
    {
        public bool Loaded;
        public int  Count, SetCount;
        public readonly Pooled<ulong> Words  = new();
        public readonly Pooled<int>   Before = new();   // set bits in the words before each word

        public bool Get(int index)
        {
            if ((uint)index >= (uint)Count) throw NoSuchValue(index, Count);
            return (Words[index >> 6] >> (index & 63) & 1) != 0;
        }

        /// <summary>How many flags before <paramref name="index"/> are set.</summary>
        public int Rank(int index) =>
            Before[index >> 6] + BitOperations.PopCount(Words[index >> 6] & ((1UL << (index & 63)) - 1));

        public void Dispose()
        {
            Words.Dispose();
            Before.Dispose();
        }
    }

    private sealed class PropertyValues : IDisposable
    {
        public bool Loaded;
        public int  Count;
        public readonly Pooled<long> Numbers = new();
        public Flags?   Bits;
        public Strings? Text;

        public void Dispose()
        {
            Numbers.Dispose();
            Bits?.Dispose();
            Text?.Dispose();
        }
    }

    private readonly ZstdCodec   _zstd     = new(PageBuilder.DefaultQuality);
    private readonly PooledBytes _scratchA = new(16 * 1024);
    private readonly PooledBytes _scratchB = new(16 * 1024);
    private readonly Pooled<long> _lengths = new();

    private ReadOnlyMemory<byte> _page;
    private int _rowCount;

    private readonly Pooled<Chunk>     _chunks  = new();
    private readonly Pooled<StreamRef> _streams = new();
    private readonly int[]             _systemChunk = new int[SystemKinds];
    private readonly Pooled<int>       _propertyChunk = new();   // column → chunk + 1

    private readonly Pooled<long> _timestamps = new();
    private readonly Pooled<long> _ids        = new();
    private readonly Pooled<int>  _levels     = new();
    private bool _haveTimestamps, _haveIds, _haveLevels;

    private readonly Strings _templates  = new();
    private readonly Strings _services   = new();
    private readonly Strings _exceptions = new();
    private readonly Strings _rawProperties = new();
    private readonly Flags   _hasTrace = new(), _hasSpan = new(), _hasException = new();
    private readonly PooledBytes _traceIds = new(), _spanIds = new();
    private bool _haveTraceIds, _haveSpanIds;

    // The schema, and what follows from it.
    private bool _haveShapes;
    private readonly PooledBytes  _keyBytes    = new(1024);
    private readonly Pooled<int>  _keyOffsets  = new();
    private readonly Pooled<int>  _pathKey     = new();
    private readonly Pooled<int>  _columnPath  = new();
    private readonly Pooled<byte> _columnType  = new();
    private readonly Pooled<int>  _shapeTokens = new();
    private readonly Pooled<int>  _shapeStart  = new();
    private readonly Pooled<int>  _shapeCodes  = new();
    private int _columnCount, _shapeCount;

    // Where a row's value sits in its column: the rows before it that have the column. A column
    // belongs to a few shapes, so that is a few multiplications over the counts of rows seen.
    private readonly Pooled<int> _columnShapesStart = new();
    private readonly Pooled<int> _columnShapes      = new();   // pairs: shape, times the shape names the column
    private readonly Pooled<int> _seen              = new();   // rows before the cursor, per shape code
    private readonly Pooled<int> _usedStamp         = new();
    private readonly Pooled<int> _usedCount         = new();
    private int _seenUpTo, _stamp;

    // What ReadValues works out per shape code: what the shape holds under the name asked for,
    // and how many values of the column in hand a row of that shape has.
    private readonly Pooled<int> _useByCode   = new();
    private readonly Pooled<int> _timesByCode = new();

    private readonly List<PropertyValues> _columns = [];

    public int  RowCount     => _rowCount;
    public long MinTimestamp { get; private set; }
    public long MaxTimestamp { get; private set; }

    // ── Opening ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Opens the page that starts at the first byte of <paramref name="page"/>, which may run on past the page's end:
    /// <see cref="PageLength"/> says where the page stops. Only the header and the directory are read here.
    /// </summary>
    public void Open(ReadOnlyMemory<byte> page)
    {
        Forget();
        var span = page.Span;
        if (span.Length < PageFormat.HeaderSize + 4) throw new InvalidDataException("A page is shorter than its header.");
        if (BinaryPrimitives.ReadUInt32LittleEndian(span) != PageFormat.Magic) throw new InvalidDataException("A page does not start with its mark.");
        if (span[4] != PageFormat.Version) throw new InvalidDataException($"A page is of version {span[4]}; this build reads version {PageFormat.Version}.");

        int  chunkCount = PageFormat.ChunkCountOf(span);
        uint rows       = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(8));
        uint directory  = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(12));
        if (rows == 0 || rows > PageFormat.MaxRows) throw new InvalidDataException($"A page says it holds {rows} rows.");
        if (directory > span.Length - PageFormat.HeaderSize - 4) throw new InvalidDataException("A page's directory runs past the page.");

        int covered = PageFormat.HeaderSize + (int)directory;
        if (Crc32c.Append(0, span.Slice(0, covered)) != BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(covered)))
            throw new InvalidDataException("A page's header and directory do not match their checksum.");

        _page        = page;
        _rowCount    = (int)rows;
        MinTimestamp = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(16));
        MaxTimestamp = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(24));

        var  r      = new ByteReader(span.Slice(PageFormat.HeaderSize, (int)directory));
        long offset = covered + 4;
        for (int i = 0; i < chunkCount; i++)
        {
            var chunk = new Chunk
            {
                Kind       = (ChunkKind)r.ReadByte(),
                Column     = r.ReadCount(1 << 24),
                Encoding   = (ChunkEncoding)r.ReadByte(),
                ValueCount = r.ReadCount(1 << 28),
            };
            chunk.MetaLength  = r.ReadCount(r.Remaining);
            chunk.MetaOffset  = PageFormat.HeaderSize + r.Position;
            r.ReadBytes(chunk.MetaLength);
            chunk.StreamCount = r.ReadByte();
            chunk.FirstStream = _streams.Count;

            for (int s = 0; s < chunk.StreamCount; s++)
            {
                var stream = new StreamRef
                {
                    Slot         = r.ReadByte(),
                    StoredLength = r.ReadCount(PageFormat.MaxStreamBytes),
                    RawLength    = r.ReadCount(PageFormat.MaxStreamBytes),
                    Crc          = r.ReadUInt32(),
                };
                if (offset + stream.StoredLength > span.Length) throw new InvalidDataException("A page's stream runs past the page.");
                stream.Offset = (int)offset;
                offset += stream.StoredLength;
                _streams.Add(stream);
            }

            if (chunk.Kind == ChunkKind.Property)
            {
                if (chunk.Column >= _propertyChunk.Count)
                {
                    int had = _propertyChunk.Count;
                    _propertyChunk.Resize(chunk.Column + 1).Slice(had).Clear();
                }
                if (_propertyChunk[chunk.Column] != 0) throw new InvalidDataException("A page lists one property column twice.");
                _propertyChunk[chunk.Column] = i + 1;
            }
            else
            {
                int kind = (int)chunk.Kind;
                if (kind is <= 0 or >= SystemKinds) throw new InvalidDataException($"A page holds a chunk of kind {kind}, which this version does not know.");
                if (_systemChunk[kind] != 0) throw new InvalidDataException($"A page lists its chunk of kind {chunk.Kind} twice.");
                _systemChunk[kind] = i + 1;
            }
            _chunks.Add(chunk);
        }
        if (!r.AtEnd) throw new InvalidDataException("A page's directory holds more than its chunks.");
        PageLength = (int)offset;
    }

    /// <summary>The bytes the open page takes, from its header to the end of its last stream.</summary>
    public int PageLength { get; private set; }

    private void Forget()
    {
        _page = default;
        _rowCount = 0;
        _chunks.Clear();
        _streams.Clear();
        Array.Clear(_systemChunk);
        _propertyChunk.Clear();

        _haveTimestamps = _haveIds = _haveLevels = _haveTraceIds = _haveSpanIds = _haveShapes = false;
        _templates.Loaded = _services.Loaded = _exceptions.Loaded = _rawProperties.Loaded = false;
        _hasTrace.Loaded = _hasSpan.Loaded = _hasException.Loaded = false;
        for (int i = 0; i < _columns.Count; i++) _columns[i].Loaded = false;
        _columnCount = _shapeCount = 0;
        _seenUpTo = 0;
    }

    // ── Streams ──────────────────────────────────────────────────────────────

    private bool TryFindSystem(ChunkKind kind, out Chunk chunk)
    {
        int at = _systemChunk[(int)kind];
        chunk = at == 0 ? default : _chunks[at - 1];
        return at != 0;
    }

    private Chunk RequireSystem(ChunkKind kind, int valueCount)
    {
        if (!TryFindSystem(kind, out var chunk)) throw new InvalidDataException($"A page has no chunk of kind {kind}.");
        if (chunk.ValueCount != valueCount)
            throw new InvalidDataException($"A page's chunk of kind {kind} holds {chunk.ValueCount} values where {valueCount} belong.");
        return chunk;
    }

    private ReadOnlySpan<byte> MetaOf(in Chunk chunk) => _page.Span.Slice(chunk.MetaOffset, chunk.MetaLength);

    /// <summary>
    /// The raw bytes of a chunk's stream, unpacked into <paramref name="into"/> (which is emptied
    /// first); an empty span when the chunk has no stream in that slot.
    /// </summary>
    private ReadOnlySpan<byte> Unpack(in Chunk chunk, byte slot, PooledBytes into)
    {
        into.Clear();
        var streams = _streams.Span.Slice(chunk.FirstStream, chunk.StreamCount);
        for (int i = 0; i < streams.Length; i++)
        {
            ref StreamRef s = ref streams[i];
            if (s.Slot != slot) continue;

            var stored = _page.Span.Slice(s.Offset, s.StoredLength);
            if (Crc32c.Append(0, stored) != s.Crc)
                throw new InvalidDataException($"A stream of a page's chunk of kind {chunk.Kind} does not match its checksum.");

            int length = s.RawLength == 0 ? s.StoredLength : s.RawLength;
            _zstd.Load(stored, compressed: s.RawLength != 0, into.GetSpan(length).Slice(0, length));
            into.Advance(length);
            return into.Written;
        }
        return default;
    }

    /// <summary>
    /// Checks every stream of the open page against its checksum, those no column has asked for
    /// included. A page moved whole into another file is checked by this, since nothing of it is
    /// unpacked on the way: what is moved is then what its writer wrote.
    /// </summary>
    public void CheckStreams()
    {
        var page    = _page.Span;
        var streams = _streams.Span;
        for (int i = 0; i < streams.Length; i++)
        {
            ref StreamRef s = ref streams[i];
            if (Crc32c.Append(0, page.Slice(s.Offset, s.StoredLength)) != s.Crc)
                throw new InvalidDataException("A stream of a page does not match its checksum.");
        }
    }

    // ── The columns every event has ──────────────────────────────────────────

    public ReadOnlySpan<long> Timestamps
    {
        get
        {
            if (!_haveTimestamps)
            {
                LoadInts(RequireSystem(ChunkKind.Timestamps, _rowCount), _timestamps);
                _haveTimestamps = true;
            }
            return _timestamps.Span;
        }
    }

    /// <summary>Event ids, as the bits of the unsigned 64-bit id.</summary>
    public ReadOnlySpan<long> Ids
    {
        get
        {
            if (!_haveIds)
            {
                LoadInts(RequireSystem(ChunkKind.Ids, _rowCount), _ids);
                _haveIds = true;
            }
            return _ids.Span;
        }
    }

    public ReadOnlySpan<int> Levels
    {
        get
        {
            if (!_haveLevels)
            {
                var chunk = RequireSystem(ChunkKind.Levels, _rowCount);
                RequireEncoding(chunk, ChunkEncoding.Codes);
                ColumnCodec.DecodeCodes(MetaOf(chunk), Unpack(chunk, 0, _scratchA), _levels.Resize(_rowCount), limit: 256);
                _haveLevels = true;
            }
            return _levels.Span;
        }
    }

    public ReadOnlySpan<byte> Template(int row)
    {
        if (!_templates.Loaded) LoadStrings(RequireSystem(ChunkKind.Templates, _rowCount), _templates);
        return _templates.Get(row);
    }

    /// <summary>The service name; empty when the event has none.</summary>
    public ReadOnlySpan<byte> Service(int row)
    {
        if (!_services.Loaded) LoadStrings(RequireSystem(ChunkKind.Services, _rowCount), _services);
        return _services.Get(row);
    }

    public bool TryGetTraceId(int row, out ulong hi, out ulong lo)
    {
        hi = lo = 0;
        if (!TryLoadFlags(ChunkKind.TracePresence, _hasTrace) || !_hasTrace.Get(row)) return false;
        if (!_haveTraceIds)
        {
            LoadFixed(ChunkKind.TraceIds, _hasTrace.SetCount, 16, _traceIds);
            _haveTraceIds = true;
        }
        var id = _traceIds.Written.Slice(_hasTrace.Rank(row) * 16, 16);
        hi = BinaryPrimitives.ReadUInt64LittleEndian(id);
        lo = BinaryPrimitives.ReadUInt64LittleEndian(id.Slice(8));
        return true;
    }

    /// <summary>The span id; 0 when the event has none.</summary>
    public ulong SpanId(int row)
    {
        if (!TryLoadFlags(ChunkKind.SpanPresence, _hasSpan) || !_hasSpan.Get(row)) return 0;
        if (!_haveSpanIds)
        {
            LoadFixed(ChunkKind.SpanIds, _hasSpan.SetCount, 8, _spanIds);
            _haveSpanIds = true;
        }
        return BinaryPrimitives.ReadUInt64LittleEndian(_spanIds.Written.Slice(_hasSpan.Rank(row) * 8, 8));
    }

    /// <summary>The exception as the bytes it arrived as; empty when the event has none.</summary>
    public ReadOnlySpan<byte> ExceptionPayload(int row)
    {
        if (!TryLoadFlags(ChunkKind.ExceptionPresence, _hasException) || !_hasException.Get(row)) return default;
        if (!_exceptions.Loaded) LoadStrings(RequireSystem(ChunkKind.Exceptions, _hasException.SetCount), _exceptions);
        return _exceptions.Get(_hasException.Rank(row));
    }

    /// <summary>
    /// <see cref="ExceptionPayload"/> as memory of the open page, for a reader of MessagePack,
    /// which takes no span: good until the page is closed.
    /// </summary>
    public ReadOnlyMemory<byte> ExceptionMemory(int row)
    {
        if (!TryLoadFlags(ChunkKind.ExceptionPresence, _hasException) || !_hasException.Get(row)) return default;
        if (!_exceptions.Loaded) LoadStrings(RequireSystem(ChunkKind.Exceptions, _hasException.SetCount), _exceptions);
        return _exceptions.GetMemory(_hasException.Rank(row));
    }

    private static void RequireEncoding(in Chunk chunk, ChunkEncoding encoding)
    {
        if (chunk.Encoding != encoding)
            throw new InvalidDataException($"A page's chunk of kind {chunk.Kind} is laid out as {chunk.Encoding} where {encoding} belongs.");
    }

    private void LoadInts(in Chunk chunk, Pooled<long> into)
    {
        RequireEncoding(chunk, ChunkEncoding.Ints);
        ColumnCodec.DecodeInts(MetaOf(chunk), Unpack(chunk, 0, _scratchA), into.Resize(chunk.ValueCount));
    }

    private void LoadFixed(ChunkKind kind, int count, int width, PooledBytes into)
    {
        var chunk = RequireSystem(kind, count);
        RequireEncoding(chunk, ChunkEncoding.Opaque);
        if (Unpack(chunk, 0, into).Length != (long)count * width)
            throw new InvalidDataException($"A page's chunk of kind {kind} does not hold {count} values of {width} bytes.");
    }

    /// <summary>False when the page has no such chunk: no row carries the value.</summary>
    private bool TryLoadFlags(ChunkKind kind, Flags into)
    {
        if (into.Loaded) return true;
        if (!TryFindSystem(kind, out var chunk)) return false;
        if (chunk.ValueCount != _rowCount) throw new InvalidDataException($"A page's chunk of kind {kind} holds {chunk.ValueCount} flags for {_rowCount} rows.");
        LoadFlags(chunk, into);
        return true;
    }

    private void LoadFlags(in Chunk chunk, Flags into)
    {
        RequireEncoding(chunk, ChunkEncoding.Bits);
        int words = (chunk.ValueCount + 63) >> 6;
        var bits  = into.Words.Resize(words + 1);   // one past the end, so a rank at the last row has a word to read
        into.SetCount = ColumnCodec.DecodeBits(MetaOf(chunk), Unpack(chunk, 0, _scratchA), chunk.ValueCount, bits);
        into.Count    = chunk.ValueCount;

        var before  = into.Before.Resize(words + 1);
        int running = 0;
        for (int i = 0; i <= words; i++)
        {
            before[i] = running;
            running += BitOperations.PopCount(bits[i]);
        }
        into.Loaded = true;
    }

    private void LoadStrings(in Chunk chunk, Strings into)
    {
        int count  = chunk.ValueCount;
        into.Count = count;

        if (chunk.Encoding == ChunkEncoding.StringDictionary)
        {
            var meta    = new ByteReader(MetaOf(chunk));
            int entries = meta.ReadCount(Math.Max(count, 1));
            var codeMeta = MetaOf(chunk).Slice(meta.Position);

            var table   = new ByteReader(Unpack(chunk, 0, into.Bytes));
            var offsets = into.Offsets.Resize(entries + 1);
            long total  = 0;
            for (int i = 0; i < entries; i++)
            {
                offsets[i] = (int)total;     // relative to the first entry for now
                total += table.ReadCount(PageFormat.MaxStreamBytes);
                if (total > PageFormat.MaxStreamBytes) throw new InvalidDataException("A dictionary's entries are longer than a stream can be.");
            }
            offsets[entries] = (int)total;
            if (table.Remaining != total) throw new InvalidDataException("A dictionary's entries do not fill its stream.");
            int shift = table.Position;
            for (int i = 0; i <= entries; i++) offsets[i] += shift;

            ColumnCodec.DecodeCodes(codeMeta, Unpack(chunk, 1, _scratchA), into.Codes.Resize(count), limit: entries);
            into.Dictionary = true;
        }
        else if (chunk.Encoding == ChunkEncoding.StringPlain)
        {
            var lengths = _lengths.Resize(count);
            ColumnCodec.DecodeInts(MetaOf(chunk), Unpack(chunk, 0, _scratchA), lengths);
            long have    = Unpack(chunk, 1, into.Bytes).Length;
            var  offsets = into.Offsets.Resize(count + 1);
            long total   = 0;
            for (int i = 0; i < count; i++)
            {
                offsets[i] = (int)total;
                if (lengths[i] < 0 || lengths[i] > have || (total += lengths[i]) > have) throw new InvalidDataException("A column's values are longer than its stream.");
            }
            offsets[count] = (int)total;
            if (total != have) throw new InvalidDataException("A column's values do not fill its stream.");
            into.Dictionary = false;
        }
        else throw new InvalidDataException($"A page's chunk of kind {chunk.Kind} is laid out as {chunk.Encoding}, which holds no strings.");

        into.Loaded = true;
    }

    // ── Properties ───────────────────────────────────────────────────────────

    /// <summary>The shape number of a row: <see cref="PageFormat.ShapeNone"/>, <see cref="PageFormat.ShapeRaw"/>, or a shape of the page's table.</summary>
    public int ShapeOf(int row)
    {
        EnsureShapes();
        return _shapeCodes[row];
    }

    private void EnsureShapes()
    {
        if (_haveShapes) return;

        _columnCount = _shapeCount = 0;
        _shapeTokens.Clear();
        _shapeStart.Clear();
        _shapeStart.Add(0);
        if (TryFindSystem(ChunkKind.Schema, out var schema)) LoadSchema(schema);

        var codes = RequireSystem(ChunkKind.Shapes, _rowCount);
        RequireEncoding(codes, ChunkEncoding.Codes);
        ColumnCodec.DecodeCodes(MetaOf(codes), Unpack(codes, 0, _scratchA), _shapeCodes.Resize(_rowCount),
                                limit: PageFormat.FirstTableShape + _shapeCount);

        _seen.Resize(PageFormat.FirstTableShape + _shapeCount).Clear();
        _seenUpTo = 0;
        _usedStamp.Resize(_columnCount).Clear();
        _usedCount.Resize(_columnCount);
        _stamp = 0;
        while (_columns.Count < _columnCount) _columns.Add(new PropertyValues());
        _haveShapes = true;
    }

    private void LoadSchema(in Chunk chunk)
    {
        RequireEncoding(chunk, ChunkEncoding.Opaque);
        var raw = Unpack(chunk, 0, _scratchB);
        var r   = new ByteReader(raw);

        int keys = r.ReadCount(r.Remaining);
        var keyOffsets = _keyOffsets.Resize(keys + 1);
        long total = 0;
        for (int i = 0; i < keys; i++)
        {
            keyOffsets[i] = (int)total;
            total += r.ReadCount(r.Remaining);
            if (total > raw.Length) throw new InvalidDataException("A page's key names are longer than its schema.");
        }
        keyOffsets[keys] = (int)total;
        _keyBytes.Clear();
        _keyBytes.Write(r.ReadBytes((int)total));

        int paths   = r.ReadCount(r.Remaining);
        var pathKey = _pathKey.Resize(paths);
        for (int i = 0; i < paths; i++)
        {
            r.ReadCount(i);                       // the parent, a path listed earlier (or 0: none)
            pathKey[i] = r.ReadCount(keys - 1);
        }

        int columns = r.ReadCount(r.Remaining);
        var columnPath = _columnPath.Resize(columns);
        var columnType = _columnType.Resize(columns);
        for (int i = 0; i < columns; i++)
        {
            columnPath[i] = r.ReadCount(paths - 1);
            columnType[i] = r.ReadByte();
            if (columnType[i] >= PageFormat.PropertyTypeCount) throw new InvalidDataException("A page's column is of a type this version does not know.");
        }

        int shapes = r.ReadCount(r.Remaining);
        for (int i = 0; i < shapes; i++)
        {
            int tokens = r.ReadCount(r.Remaining);
            int start  = _shapeTokens.Count;
            for (int t = 0; t < tokens; t++) _shapeTokens.Add(r.ReadCount(int.MaxValue));

            int at = 0;
            CheckShape(_shapeTokens.Span.Slice(start), ref at, columns, paths, depth: 1);
            if (at != tokens) throw new InvalidDataException("A page's shape holds more than its map.");
            _shapeStart.Add(_shapeTokens.Count);
        }
        if (!r.AtEnd) throw new InvalidDataException("A page's schema holds more than its tables.");

        _columnCount = columns;
        _shapeCount  = shapes;
        BuildColumnShapes();
    }

    private static void CheckShape(ReadOnlySpan<int> tokens, ref int at, int columns, int paths, int depth)
    {
        if (depth > MaxShapeDepth) throw new InvalidDataException("A page's shape nests deeper than this version reads.");
        if (at >= tokens.Length) throw new InvalidDataException("A page's shape ends inside its map.");
        int entries = tokens[at++];
        for (int i = 0; i < entries; i++)
        {
            if (at >= tokens.Length) throw new InvalidDataException("A page's shape ends inside its map.");
            int token = tokens[at++];
            if ((token & 1) == 0)
            {
                if ((uint)(token >> 1) >= (uint)columns) throw new InvalidDataException("A page's shape names a column the page does not have.");
            }
            else
            {
                if ((uint)(token >> 1) >= (uint)paths) throw new InvalidDataException("A page's shape names a path the page does not have.");
                CheckShape(tokens, ref at, columns, paths, depth + 1);
            }
        }
    }

    /// <summary>For each column, the shapes that name it and how many times each does.</summary>
    private void BuildColumnShapes()
    {
        // start[c + 1] is where column c's pairs begin while they are filled, and where they end after:
        // the counts are taken one slot further right, so one array serves as count, cursor and bound.
        var start = _columnShapesStart.Resize(_columnCount + 2);
        start.Clear();
        var stamp = _usedStamp.Resize(_columnCount);
        stamp.Clear();
        var times = _usedCount.Resize(_columnCount);

        for (int pass = 0; pass < 2; pass++)
        {
            for (int s = 0; s < _shapeCount; s++)
            {
                var tokens = _shapeTokens.Span.Slice(_shapeStart[s], _shapeStart[s + 1] - _shapeStart[s]);
                int mark   = pass * _shapeCount + s + 1;

                for (int pos = 0; ;)
                {
                    int token = NextLeaf(tokens, ref pos);
                    if (token < 0) break;
                    int column = token >> 1;
                    if (stamp[column] != mark)
                    {
                        stamp[column] = mark;
                        times[column] = 0;
                    }
                    times[column]++;
                }

                for (int pos = 0; ;)
                {
                    int token = NextLeaf(tokens, ref pos);
                    if (token < 0) break;
                    int column = token >> 1;
                    if (times[column] == 0) continue;          // this shape's pair for the column is written
                    if (pass == 0) start[column + 2]++;
                    else
                    {
                        int at = start[column + 1]++ * 2;
                        _columnShapes[at]     = s;
                        _columnShapes[at + 1] = times[column];
                    }
                    times[column] = 0;
                }
            }

            if (pass == 0)
            {
                for (int c = 1; c < start.Length; c++) start[c] += start[c - 1];
                _columnShapes.Resize(start[_columnCount + 1] * 2);
            }
        }
    }

    /// <summary>The next token that names a column, skipping entry counts and the tokens that open a nested map. -1 at the end.</summary>
    private static int NextLeaf(ReadOnlySpan<int> tokens, ref int pos)
    {
        // A shape is: count, then per entry a column token, or a path token followed by a nested
        // shape. Read flat, every token is a count, a column or a path, and a count only ever
        // follows the start or a path token.
        bool expectCount = pos == 0;
        while (pos < tokens.Length)
        {
            int token = tokens[pos++];
            if (expectCount)
            {
                expectCount = false;
                continue;
            }
            if ((token & 1) == 0) return token;
            expectCount = true;
        }
        return -1;
    }

    private void MoveTo(int row)
    {
        if ((uint)row >= (uint)_rowCount) throw new ArgumentOutOfRangeException(nameof(row));
        EnsureShapes();
        // The counts are of the rows BEFORE the cursor, so they follow it either way: a step forward
        // adds the rows passed, a step back takes them out again. A read from the newest row to
        // the oldest, which is what a page of results is, then costs one step a row, as a read in
        // rising order does -- counted again from the page's first row at every step back, it cost
        // half the page a row.
        var seen  = _seen.Span;
        var codes = _shapeCodes.Span;
        for (int r = _seenUpTo; r < row; r++) seen[codes[r]]++;
        for (int r = _seenUpTo - 1; r >= row; r--) seen[codes[r]]--;
        _seenUpTo = row;
    }

    /// <summary>
    /// Appends the row's properties to <paramref name="dst"/>, the bytes the event was stored with.
    /// A row costs what it holds and the rows between it and the row read before it, in either direction.
    /// </summary>
    public void WriteProperties(int row, PooledBytes dst)
    {
        MoveTo(row);
        int code = _shapeCodes[row];
        if (code == PageFormat.ShapeNone) return;

        if (code == PageFormat.ShapeRaw)
        {
            if (!_rawProperties.Loaded)
            {
                if (!TryFindSystem(ChunkKind.RawProperties, out var raw)) throw new InvalidDataException("A page has rows kept whole and no chunk that holds them.");
                LoadStrings(raw, _rawProperties);
            }
            dst.Write(_rawProperties.Get(_seen[PageFormat.ShapeRaw]));
            return;
        }

        int shape  = code - PageFormat.FirstTableShape;
        var tokens = _shapeTokens.Span.Slice(_shapeStart[shape], _shapeStart[shape + 1] - _shapeStart[shape]);
        _stamp++;
        int at = 0;
        WriteMap(tokens, ref at, dst);
    }

    private void WriteMap(ReadOnlySpan<int> tokens, ref int at, PooledBytes dst)
    {
        int entries = tokens[at++];
        MsgPackCanon.WriteMapHeader(dst, entries);
        for (int i = 0; i < entries; i++)
        {
            int token = tokens[at++];
            if ((token & 1) != 0)
            {
                MsgPackCanon.WriteString(dst, KeyOf(_pathKey[token >> 1]));
                WriteMap(tokens, ref at, dst);
                continue;
            }

            int column = token >> 1;
            MsgPackCanon.WriteString(dst, KeyOf(_pathKey[_columnPath[column]]));
            WriteValue(column, dst);
        }
    }

    private ReadOnlySpan<byte> KeyOf(int key)
    {
        var offsets = _keyOffsets.Span;
        return _keyBytes.Written.Slice(offsets[key], offsets[key + 1] - offsets[key]);
    }

    private void WriteValue(int column, PooledBytes dst)
    {
        var type = (PropertyType)_columnType[column];
        if (type == PropertyType.Nil)
        {
            dst.WriteByte(MsgPackCanon.Nil);
            return;
        }

        // The value's place in its column: the rows before this one that have the column, plus the
        // times this row has named it already.
        int index  = 0;
        var seen   = _seen.Span;
        var shapes = _columnShapes.Span.Slice(_columnShapesStart[column] * 2,
                                              (_columnShapesStart[column + 1] - _columnShapesStart[column]) * 2);
        for (int i = 0; i < shapes.Length; i += 2) index += seen[PageFormat.FirstTableShape + shapes[i]] * shapes[i + 1];
        if (_usedStamp[column] != _stamp)
        {
            _usedStamp[column] = _stamp;
            _usedCount[column] = 0;
        }
        index += _usedCount[column]++;

        var values = _columns[column];
        if (!values.Loaded) LoadProperty(column, type, values);
        if ((uint)index >= (uint)values.Count) throw NoSuchValue(index, values.Count);

        switch (type)
        {
            case PropertyType.Bool:   dst.WriteByte(values.Bits!.Get(index) ? MsgPackCanon.True : MsgPackCanon.False); break;
            case PropertyType.Int:    MsgPackCanon.WriteInt(dst, values.Numbers[index]); break;
            case PropertyType.Double: MsgPackCanon.WriteDoubleBits(dst, values.Numbers[index]); break;
            case PropertyType.String: MsgPackCanon.WriteString(dst, values.Text!.Get(index)); break;
            case PropertyType.Raw:    dst.Write(values.Text!.Get(index)); break;
        }
    }

    private void LoadProperty(int column, PropertyType type, PropertyValues into)
    {
        int at = column < _propertyChunk.Count ? _propertyChunk[column] : 0;
        if (at == 0) throw new InvalidDataException("A page's shape names a column that has no values.");
        var chunk = _chunks[at - 1];
        into.Count = chunk.ValueCount;

        switch (type)
        {
            case PropertyType.Bool:
                LoadFlags(chunk, into.Bits ??= new Flags());
                break;
            case PropertyType.Int:
                LoadInts(chunk, into.Numbers);
                break;
            case PropertyType.Double:
            {
                var bits = into.Numbers.Resize(chunk.ValueCount);
                if (chunk.Encoding == ChunkEncoding.DoubleScaled) ColumnCodec.DecodeScaledDoubles(MetaOf(chunk), Unpack(chunk, 0, _scratchA), bits);
                else if (chunk.Encoding == ChunkEncoding.DoubleRaw) ColumnCodec.DecodeRawDoubles(Unpack(chunk, 0, _scratchA), bits);
                else throw new InvalidDataException($"A column of numbers is laid out as {chunk.Encoding}.");
                break;
            }
            case PropertyType.String:
            case PropertyType.Raw:
                LoadStrings(chunk, into.Text ??= new Strings());
                break;
        }
        into.Loaded = true;
    }

    // ── A property as a column ──────────────────────────────────────────────

    private const int UseAbsent = -1, UseOther = -2;

    /// <summary>
    /// What every row of the page holds under the property <paramref name="key"/> names at the top
    /// level of its map, one entry a row: its <see cref="PageValueKind"/>, and in
    /// <paramref name="values"/> the integer, the bits of the double, or for text the slot of
    /// <paramref name="textColumn"/> it is kept at (<see cref="TextSlots"/>, <see cref="Text"/>).
    /// Only the page's shapes and the columns of that one property are unpacked.
    ///
    /// <para>It answers for the bytes <see cref="WriteProperties"/> would write for the row: a row
    /// reported with a value has that name once, with that value; a row reported absent does not
    /// have the name. Everything else is <see cref="PageValueKind.Other"/>, the rows kept whole
    /// among it, and a reader that needs to know builds the row.</para>
    /// </summary>
    public void ReadValues(ReadOnlySpan<byte> key, Span<PageValueKind> kinds, Span<long> values, out int textColumn)
    {
        EnsureShapes();
        int rows  = _rowCount;
        var codes = _shapeCodes.Span;
        kinds  = kinds.Slice(0, rows);
        values = values.Slice(0, rows);
        textColumn = -1;

        int codeCount = PageFormat.FirstTableShape + _shapeCount;
        var use = _useByCode.Resize(codeCount);
        use[PageFormat.ShapeNone] = UseAbsent;
        use[PageFormat.ShapeRaw]  = UseOther;
        for (int s = 0; s < _shapeCount; s++)
        {
            var tokens = _shapeTokens.Span.Slice(_shapeStart[s], _shapeStart[s + 1] - _shapeStart[s]);
            use[PageFormat.FirstTableShape + s] = TopLevelUse(tokens, key);
        }

        for (int r = 0; r < rows; r++)
            kinds[r] = use[codes[r]] == UseAbsent ? PageValueKind.Absent : PageValueKind.Other;

        // The values, a column at a time: a property is one column for each type its values come
        // in, so this is as many passes over the rows as the property has types in this page.
        _stamp++;
        for (int s = 0; s < _shapeCount; s++)
        {
            int column = use[PageFormat.FirstTableShape + s];
            if (column < 0 || _usedStamp[column] == _stamp) continue;
            _usedStamp[column] = _stamp;

            if ((PropertyType)_columnType[column] == PropertyType.String)
            {
                // One column of text a name, as a writer makes it. A page that has a second (its
                // key table lists the name twice) keeps those rows Other: a slot says which text
                // only within one column.
                if (textColumn >= 0) continue;
                textColumn = column;
            }
            FillValues(column, use, kinds, values);
        }
    }

    // A column of text is named by a number: a property's column by its own, as ReadValues gives
    // it, and the two every event has by these.
    private const int ServiceTextColumn = -1, TemplateTextColumn = -2;

    /// <summary>The service names as a column of text, unpacked if they were not.</summary>
    public int ServiceText()
    {
        if (!_services.Loaded) LoadStrings(RequireSystem(ChunkKind.Services, _rowCount), _services);
        return ServiceTextColumn;
    }

    /// <summary>The message templates as a column of text, unpacked if they were not.</summary>
    public int TemplateText()
    {
        if (!_templates.Loaded) LoadStrings(RequireSystem(ChunkKind.Templates, _rowCount), _templates);
        return TemplateTextColumn;
    }

    private Strings TextOf(int column)
    {
        // A column that was not unpacked for THIS page is one nobody was handed: its buffers hold
        // another page's texts. A property's column says so itself, not its texts, which keep
        // their own word from the page before.
        Strings? text = column switch
        {
            ServiceTextColumn  => _services.Loaded  ? _services  : null,
            TemplateTextColumn => _templates.Loaded ? _templates : null,
            _                  => (uint)column < (uint)_columnCount && _columns[column].Loaded ? _columns[column].Text : null,
        };
        return text ?? throw new InvalidDataException("A page was asked for a column of text it has not unpacked.");
    }

    /// <summary>The slots the text of <paramref name="column"/> is kept at: a dictionary's entries, or one for each value.</summary>
    public int TextSlots(int column) => TextOf(column).Slots;

    /// <summary>The text at <paramref name="slot"/> of <paramref name="column"/>, UTF-8 as the event had it.</summary>
    public ReadOnlySpan<byte> Text(int column, int slot) => TextOf(column).Slot(slot);

    /// <summary>The slot value <paramref name="index"/> of <paramref name="column"/> is kept at.</summary>
    public int TextSlotOf(int column, int index) => TextOf(column).SlotOf(index);

    /// <summary>Every text of <paramref name="column"/>, one after another with nothing between them.</summary>
    public ReadOnlySpan<byte> TextBytes(int column)
    {
        var text    = TextOf(column);
        var offsets = text.Offsets.Span;
        return offsets.Length < 2 ? default : text.Bytes.Written.Slice(offsets[0], offsets[^1] - offsets[0]);
    }

    // ── Every text of the properties, for a reader that looks for a text wherever it is ──

    /// <summary>The columns the page's properties are kept in, of every kind. Only the page's shapes are unpacked.</summary>
    public int PropertyColumns
    {
        get
        {
            EnsureShapes();
            return _columnCount;
        }
    }

    /// <summary>
    /// Unpacks property column <paramref name="column"/> when it is one of bytes — of text, or of
    /// values kept as the bytes they arrived as (<paramref name="raw"/>): a list, a map deeper
    /// than a page pulls apart, anything that is neither a number, a flag nor a text — and a row
    /// of the page has a value in it. Its values are then read by its number
    /// (<see cref="TextSlots"/>, <see cref="Text"/>, <see cref="TextBytes"/>). False for a column
    /// of another kind, and for one no shape of the page names.
    /// </summary>
    public bool TryLoadBytesColumn(int column, out bool raw)
    {
        EnsureShapes();
        if ((uint)column >= (uint)_columnCount) throw new ArgumentOutOfRangeException(nameof(column));
        var type = (PropertyType)_columnType[column];
        raw = type == PropertyType.Raw;
        if (type is not (PropertyType.String or PropertyType.Raw)) return false;
        if (_columnShapesStart[column + 1] == _columnShapesStart[column]) return false;

        var data = _columns[column];
        if (!data.Loaded) LoadProperty(column, type, data);
        return true;
    }

    /// <summary>
    /// Sets in <paramref name="rows"/> the bit of every row that has, among its values of property
    /// column <paramref name="column"/> — a column of bytes unpacked for this page — one kept at a
    /// slot <paramref name="marked"/> is not zero at. A row has a column as often as its map, at
    /// whatever depth, names it; one marked value is enough.
    /// </summary>
    public void MarkRowsOfSlots(int column, ReadOnlySpan<byte> marked, Span<ulong> rows)
    {
        EnsureShapes();
        if ((uint)column >= (uint)_columnCount) throw new ArgumentOutOfRangeException(nameof(column));
        var text = TextOf(column);
        if (marked.Length < text.Slots) throw new ArgumentException("Fewer marks than the column has slots.", nameof(marked));
        RequireABitARow(rows);

        var times = _timesByCode.Resize(PageFormat.FirstTableShape + _shapeCount);
        times.Clear();
        var pairs = _columnShapes.Span.Slice(_columnShapesStart[column] * 2,
                                             (_columnShapesStart[column + 1] - _columnShapesStart[column]) * 2);
        for (int i = 0; i < pairs.Length; i += 2) times[PageFormat.FirstTableShape + pairs[i]] = pairs[i + 1];

        var codes = _shapeCodes.Span;
        int at = 0;
        for (int r = 0; r < codes.Length; r++)
        {
            int t = times[codes[r]];
            for (int j = 0; j < t; j++)
            {
                if (marked[text.SlotOf(at + j)] == 0) continue;
                rows[r >> 6] |= 1UL << (r & 63);
                break;
            }
            at += t;
        }
    }

    /// <summary>
    /// Sets in <paramref name="rows"/> the bit of every row the page keeps whole, as the bytes of
    /// its properties: no column has a value of such a row. Only the page's shapes are unpacked.
    /// </summary>
    public void MarkRowsKeptWhole(Span<ulong> rows)
    {
        EnsureShapes();
        RequireABitARow(rows);

        var codes = _shapeCodes.Span;
        for (int r = 0; r < codes.Length; r++)
            if (codes[r] == PageFormat.ShapeRaw) rows[r >> 6] |= 1UL << (r & 63);
    }

    /// <summary>Sets in <paramref name="rows"/> the bit of every row that has an exception.</summary>
    public void MarkRowsWithException(Span<ulong> rows)
    {
        RequireABitARow(rows);
        if (!TryLoadFlags(ChunkKind.ExceptionPresence, _hasException)) return;

        var has = _hasException.Words.Span;
        int whole = _rowCount >> 6, rest = _rowCount & 63;
        for (int i = 0; i < whole; i++) rows[i] |= has[i];
        if (rest != 0) rows[whole] |= has[whole] & ((1UL << rest) - 1);
    }

    private void RequireABitARow(Span<ulong> rows)
    {
        if ((long)rows.Length * 64 < _rowCount) throw new ArgumentException("Fewer bits than the page has rows.", nameof(rows));
    }

    /// <summary>
    /// What a shape holds under <paramref name="key"/> at the top level of its map: the number of
    /// the column, when the name is there once and its value is one a column hands out;
    /// <see cref="UseAbsent"/> when it is not there; <see cref="UseOther"/> for the rest (a value
    /// kept as its bytes, a nested map, the name twice).
    /// </summary>
    private int TopLevelUse(ReadOnlySpan<int> tokens, ReadOnlySpan<byte> key)
    {
        int at = 0, found = 0, column = UseOther;
        int entries = tokens[at++];
        for (int i = 0; i < entries; i++)
        {
            int token = tokens[at++];
            if ((token & 1) != 0)
            {
                if (KeyOf(_pathKey[token >> 1]).SequenceEqual(key))
                {
                    found++;
                    column = UseOther;
                }
                SkipMap(tokens, ref at);
                continue;
            }

            int c = token >> 1;
            if (!KeyOf(_pathKey[_columnPath[c]]).SequenceEqual(key)) continue;
            found++;
            column = (PropertyType)_columnType[c] == PropertyType.Raw ? UseOther : c;
        }
        return found == 0 ? UseAbsent : found == 1 ? column : UseOther;
    }

    private static void SkipMap(ReadOnlySpan<int> tokens, ref int at)
    {
        int entries = tokens[at++];
        for (int i = 0; i < entries; i++)
            if ((tokens[at++] & 1) != 0) SkipMap(tokens, ref at);
    }

    private void FillValues(int column, ReadOnlySpan<int> use, Span<PageValueKind> kinds, Span<long> values)
    {
        var type = (PropertyType)_columnType[column];
        var data = _columns[column];
        if (type != PropertyType.Nil && !data.Loaded) LoadProperty(column, type, data);

        var times = _timesByCode.Resize(use.Length);
        times.Clear();
        var pairs = _columnShapes.Span.Slice(_columnShapesStart[column] * 2,
                                             (_columnShapesStart[column + 1] - _columnShapesStart[column]) * 2);
        for (int i = 0; i < pairs.Length; i += 2) times[PageFormat.FirstTableShape + pairs[i]] = pairs[i + 1];

        var codes   = _shapeCodes.Span;
        var numbers = type is PropertyType.Int or PropertyType.Double ? data.Numbers.Span : default;
        int at      = 0;
        for (int r = 0; r < kinds.Length; r++)
        {
            int code = codes[r];
            int t    = times[code];
            if (t == 0) continue;

            // The column once in the row, at the top of its map: that value is the property's.
            // A shape that names the name once names its column once, so the count says nothing
            // new of a page as it was written; it is asked for a page that was not, whose row
            // would otherwise be handed the first of several values as the one it has.
            if (t == 1 && use[code] == column)
            {
                switch (type)
                {
                    case PropertyType.Nil:
                        kinds[r] = PageValueKind.Nil;
                        break;
                    case PropertyType.Bool:
                        kinds[r] = data.Bits!.Get(at) ? PageValueKind.True : PageValueKind.False;
                        break;
                    case PropertyType.String:
                        values[r] = data.Text!.SlotOf(at);
                        kinds[r]  = PageValueKind.Text;
                        break;
                    default:
                        if ((uint)at >= (uint)numbers.Length) throw NoSuchValue(at, numbers.Length);
                        values[r] = numbers[at];
                        kinds[r]  = type == PropertyType.Int ? PageValueKind.Integer : PageValueKind.Double;
                        break;
                }
            }
            at += t;
        }
    }

    private static InvalidDataException NoSuchValue(int index, int count) =>
        new($"A page asks for value {index} of a column of {count}.");

    // ── A size report ────────────────────────────────────────────────────────

    /// <summary>Adds the stored bytes of each chunk to its kind's slot; slot 0 takes the header and the directory.</summary>
    public void AddSizes(Span<long> byKind)
    {
        long streams = 0;
        var chunks = _chunks.Span;
        for (int i = 0; i < chunks.Length; i++)
        {
            var refs = _streams.Span.Slice(chunks[i].FirstStream, chunks[i].StreamCount);
            long stored = 0;
            for (int s = 0; s < refs.Length; s++) stored += refs[s].StoredLength;
            byKind[(int)chunks[i].Kind] += stored;
            streams += stored;
        }
        byKind[0] += PageLength - streams;
    }

    /// <summary>Adds the stored bytes of each property column to the slot of its <see cref="PropertyType"/>.</summary>
    public void AddPropertySizes(Span<long> byType)
    {
        EnsureShapes();
        var chunks = _chunks.Span;
        for (int i = 0; i < chunks.Length; i++)
        {
            if (chunks[i].Kind != ChunkKind.Property) continue;
            if ((uint)chunks[i].Column >= (uint)_columnCount) throw new InvalidDataException("A page holds values of a column its schema does not list.");
            var refs = _streams.Span.Slice(chunks[i].FirstStream, chunks[i].StreamCount);
            for (int r = 0; r < refs.Length; r++) byType[_columnType[chunks[i].Column]] += refs[r].StoredLength;
        }
    }

    /// <summary>Forgets the open page. The buffers stay, for the next one.</summary>
    public void Close() => Forget();

    /// <summary>
    /// Forgets the open page and gives every buffer back to the pool. The reader opens the next
    /// page as before; its buffers grow again as that page needs them.
    /// </summary>
    public void Release()
    {
        Forget();
        _scratchA.Dispose();
        _scratchB.Dispose();
        _lengths.Dispose();
        _chunks.Dispose();
        _streams.Dispose();
        _propertyChunk.Dispose();
        _timestamps.Dispose();
        _ids.Dispose();
        _levels.Dispose();
        _templates.Dispose();
        _services.Dispose();
        _exceptions.Dispose();
        _rawProperties.Dispose();
        _hasTrace.Dispose();
        _hasSpan.Dispose();
        _hasException.Dispose();
        _traceIds.Dispose();
        _spanIds.Dispose();
        _keyBytes.Dispose();
        _keyOffsets.Dispose();
        _pathKey.Dispose();
        _columnPath.Dispose();
        _columnType.Dispose();
        _shapeTokens.Dispose();
        _shapeStart.Dispose();
        _shapeCodes.Dispose();
        _columnShapesStart.Dispose();
        _columnShapes.Dispose();
        _seen.Dispose();
        _usedStamp.Dispose();
        _usedCount.Dispose();
        _useByCode.Dispose();
        _timesByCode.Dispose();
        foreach (var column in _columns) column.Dispose();
    }

    public void Dispose()
    {
        Release();
        _zstd.Dispose();
    }
}
