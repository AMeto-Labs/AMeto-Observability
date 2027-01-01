using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Ameto.Core;

namespace Ameto.Columnar;

/// <summary>
/// Reads one page (<see cref="PageFormat"/>), as far as pages are alike: its chunks and their
/// streams, and the properties its rows carry. The columns a row has beside its properties are its
/// owner's: a reader of events derives from this for the columns of events.
///
/// <para>Nothing is unpacked until it is asked for: a caller that wants two columns of a page pays
/// for those two, and one that wants three rows pays for the columns those three rows have. Every
/// stream is checked against its CRC before it is used, and every number that is an index is
/// checked against the table it points into, so a damaged page is an
/// <see cref="InvalidDataException"/> and never a wrong row.</para>
///
/// <para>One reader serves many pages: <see cref="Open"/> forgets the last page and keeps the
/// buffers. It is not safe for two threads at once.</para>
/// </summary>
internal abstract class ColumnPage : IDisposable
{
    /// <summary>Maps inside maps a shape may describe; a writer stops at <see cref="PropertyColumnsBuilder.MaxShredDepth"/>.</summary>
    private const int MaxShapeDepth = 32;

    /// <summary>The chunks every page may have, whatever its rows are: those its properties are kept in, but for their columns.</summary>
    private const ulong PropertyKinds = 1UL << (int)ChunkKind.Schema | 1UL << (int)ChunkKind.Shapes | 1UL << (int)ChunkKind.RawProperties;

    /// <summary>
    /// A chunk of the page, or a column one of its groups holds (<see cref="ChunkKind.PropertyGroup"/>):
    /// the meta of the latter lies in the list of the groups' columns, and its streams, already
    /// unpacked, in its group.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Chunk
    {
        public ChunkKind     Kind;
        public ChunkEncoding Encoding;
        public int Column;
        public int ValueCount;
        public int MetaOffset, MetaLength;
        public int FirstStream, StreamCount;
        public int Group;           // 0: a chunk of the page; else the number of its group, plus 1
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

    /// <summary>The unpacked stream of one group of small columns.</summary>
    private sealed class GroupStream : IDisposable
    {
        public bool Loaded;
        public readonly PooledBytes Bytes = new();

        public void Dispose() => Bytes.Dispose();
    }

    /// <summary>A column of texts or of other values kept as bytes, unpacked.</summary>
    protected sealed class Strings : IDisposable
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

        public ReadOnlySpan<byte> Slot(int slot) => SlotMemory(slot).Span;

        /// <summary><see cref="Slot"/> as memory of the column: good while the page is open.</summary>
        public ReadOnlyMemory<byte> SlotMemory(int slot)
        {
            if ((uint)slot >= (uint)Slots) throw NoSuchValue(slot, Slots);
            var offsets = Offsets.Span;
            return Bytes.WrittenMemory.Slice(offsets[slot], offsets[slot + 1] - offsets[slot]);
        }

        public void Dispose()
        {
            Bytes.Dispose();
            Offsets.Dispose();
            Codes.Dispose();
        }
    }

    /// <summary>A column of one bit a row, unpacked: whether the row has a value in another column.</summary>
    protected sealed class Flags : IDisposable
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

    private readonly ZstdCodec   _zstd     = new(ZstdCodec.StoredOnly);   // it only unpacks here
    private readonly PooledBytes _scratchA = new(16 * 1024);
    private readonly PooledBytes _scratchB = new(16 * 1024);
    private readonly Pooled<long> _lengths = new();

    private ReadOnlyMemory<byte> _page;
    private int _rowCount;

    private readonly ulong             _kinds, _passedBy;
    private readonly Pooled<Chunk>     _chunks  = new();
    private readonly Pooled<StreamRef> _streams = new();
    private readonly int[]             _systemChunk;             // kind → chunk + 1
    private readonly Pooled<int>       _columnChunk = new();     // property column, or column of a table → chunk + 1

    // The chunks and streams the page itself lists; those of the columns its groups hold come after.
    private int _ownChunks, _ownStreams;

    private bool _haveGrouped;
    private readonly Pooled<int>       _groupChunk = new();      // group → chunk
    private readonly List<GroupStream> _groups     = [];
    private readonly PooledBytes       _grouped    = new();      // the list of the groups' columns, their metas in it

    private readonly Strings _rawProperties = new();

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

    /// <param name="kinds">
    /// The kinds of chunk the deriving reader has columns for, a bit each at the number of its
    /// <see cref="ChunkKind"/>. A page with a chunk of another kind is not one this reader reads.
    /// A reader of pages whose small columns are in groups names both kinds the groups are made of.
    /// </param>
    /// <param name="passedBy">
    /// The kinds that say more about the rows than this reader hands out: a page has them or not,
    /// and is read all the same.
    /// </param>
    protected ColumnPage(ulong kinds, ulong passedBy = 0)
    {
        _kinds       = kinds | PropertyKinds;
        _passedBy    = passedBy & ~_kinds;
        _systemChunk = new int[64 - BitOperations.LeadingZeroCount(_kinds)];
    }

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

            int kind = (int)chunk.Kind;
            if (chunk.Kind == ChunkKind.Property) NoteColumn(chunk.Column, i + 1);
            else if (kind < _systemChunk.Length && (_kinds >> kind & 1) != 0)
            {
                if (chunk.Kind == ChunkKind.TableColumn) NoteColumn(chunk.Column, i + 1);
                else if (chunk.Kind == ChunkKind.PropertyGroup)
                {
                    if (chunk.Column != _groupChunk.Count) throw new InvalidDataException("A page does not list its groups of columns in their order.");
                    _groupChunk.Add(i);
                }
                else
                {
                    if (_systemChunk[kind] != 0) throw new InvalidDataException($"A page lists its chunk of kind {chunk.Kind} twice.");
                    _systemChunk[kind] = i + 1;
                }
            }
            else if (kind >= 64 || (_passedBy >> kind & 1) == 0)
                throw new InvalidDataException($"A page holds a chunk of kind {kind}, which this version does not know.");
            _chunks.Add(chunk);
        }
        if (!r.AtEnd) throw new InvalidDataException("A page's directory holds more than its chunks.");
        _ownChunks  = _chunks.Count;
        _ownStreams = _streams.Count;
        PageLength  = (int)offset;
    }

    /// <summary>Notes that column <paramref name="column"/> of the properties, or of a table, is chunk <paramref name="chunk"/> - 1.</summary>
    private void NoteColumn(int column, int chunk)
    {
        if (column >= _columnChunk.Count)
        {
            int had = _columnChunk.Count;
            _columnChunk.Resize(column + 1).Slice(had).Clear();
        }
        if (_columnChunk[column] != 0) throw new InvalidDataException("A page lists one column twice.");
        _columnChunk[column] = chunk;
    }

    /// <summary>The bytes the open page takes, from its header to the end of its last stream.</summary>
    public int PageLength { get; private set; }

    /// <summary>Forgets what was unpacked of the open page. A deriving reader forgets its own columns with it.</summary>
    protected virtual void Forget()
    {
        _page = default;
        _rowCount = 0;
        _chunks.Clear();
        _streams.Clear();
        Array.Clear(_systemChunk);
        _columnChunk.Clear();
        _ownChunks = _ownStreams = 0;

        _haveGrouped = false;
        _groupChunk.Clear();
        for (int i = 0; i < _groups.Count; i++) _groups[i].Loaded = false;

        _haveShapes = false;
        _rawProperties.Loaded = false;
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

    /// <summary>How many values the page's chunk of <paramref name="kind"/> holds; 0 when it has none.</summary>
    protected int CountOf(ChunkKind kind) => TryFindSystem(kind, out var chunk) ? chunk.ValueCount : 0;

    /// <summary>How many values column <paramref name="column"/> of a table holds; 0 when the table has no such column.</summary>
    protected int CountOf(int column) => TryFindColumn(column, out var chunk) ? chunk.ValueCount : 0;

    private bool TryFindColumn(int column, out Chunk chunk)
    {
        int at = (uint)column < (uint)_columnChunk.Count ? _columnChunk[column] : 0;
        chunk = at == 0 ? default : _chunks[at - 1];
        return at != 0;
    }

    private Chunk RequireColumn(int column, int valueCount)
    {
        if (!TryFindColumn(column, out var chunk)) throw new InvalidDataException($"A table has no column {column}.");
        if (chunk.ValueCount != valueCount)
            throw new InvalidDataException($"Column {column} of a table holds {chunk.ValueCount} values where {valueCount} belong.");
        return chunk;
    }

    private ReadOnlySpan<byte> MetaOf(in Chunk chunk) =>
        (chunk.Group == 0 ? _page.Span : _grouped.Written).Slice(chunk.MetaOffset, chunk.MetaLength);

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

            if (chunk.Group != 0)
            {
                into.Write(StreamOfGroup(chunk.Group - 1).Slice(s.Offset, s.StoredLength));
                return into.Written;
            }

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
    /// The columns the page's groups hold, noted as if each were a chunk of its own. Asked for when
    /// a column is not among the page's chunks: a page whose reader wants none of them never
    /// unpacks the list.
    /// </summary>
    private void EnsureGrouped()
    {
        if (_haveGrouped) return;
        if ((_kinds >> (int)ChunkKind.GroupedColumns & 1) != 0 && TryFindSystem(ChunkKind.GroupedColumns, out var list)) ListGrouped(list);
        else if (_groupChunk.Count > 0) throw new InvalidDataException("A page has groups of columns and no list of what they hold.");
        _haveGrouped = true;
    }

    private void ListGrouped(in Chunk list)
    {
        RequireEncoding(list, ChunkEncoding.Opaque);
        Unpack(list, 0, _grouped);
        var r    = new ByteReader(_grouped.Written);
        int left = list.ValueCount;
        for (int g = 0; g < _groupChunk.Count; g++)
        {
            var group = _chunks[_groupChunk[g]];
            RequireEncoding(group, ChunkEncoding.Opaque);
            int length = 0, at = 0;
            var streams = _streams.Span.Slice(group.FirstStream, group.StreamCount);
            for (int s = 0; s < streams.Length; s++)
                if (streams[s].Slot == 0) length = streams[s].RawLength == 0 ? streams[s].StoredLength : streams[s].RawLength;

            left -= group.ValueCount;
            if (left < 0) break;
            for (int c = 0; c < group.ValueCount; c++)
            {
                var chunk = new Chunk
                {
                    Kind        = ChunkKind.Property,
                    Column      = r.ReadCount(1 << 24),
                    Encoding    = (ChunkEncoding)r.ReadByte(),
                    ValueCount  = r.ReadCount(1 << 28),
                    Group       = g + 1,
                    FirstStream = _streams.Count,
                    StreamCount = 2,
                };
                chunk.MetaLength = r.ReadCount(r.Remaining);
                chunk.MetaOffset = r.Position;
                r.ReadBytes(chunk.MetaLength);
                for (byte slot = 0; slot < 2; slot++)
                {
                    int bytes = r.ReadCount(length - at);
                    _streams.Add(new StreamRef { Slot = slot, Offset = at, StoredLength = bytes });
                    at += bytes;
                }
                _chunks.Add(chunk);
                NoteColumn(chunk.Column, _chunks.Count);
            }
            if (at != length) throw new InvalidDataException("A group's columns do not fill its stream.");
        }
        if (left != 0 || !r.AtEnd) throw new InvalidDataException("A page's list of grouped columns does not fit its groups.");
    }

    private ReadOnlySpan<byte> StreamOfGroup(int group)
    {
        while (_groups.Count <= group) _groups.Add(new GroupStream());
        var stream = _groups[group];
        if (!stream.Loaded)
        {
            Unpack(_chunks[_groupChunk[group]], 0, stream.Bytes);
            stream.Loaded = true;
        }
        return stream.Bytes.Written;
    }

    /// <summary>
    /// Checks every stream of the open page against its checksum, those no column has asked for
    /// included. A page moved whole into another file is checked by this, since nothing of it is
    /// unpacked on the way: what is moved is then what its writer wrote.
    /// </summary>
    public void CheckStreams()
    {
        var page    = _page.Span;
        var streams = _streams.Span.Slice(0, _ownStreams);
        for (int i = 0; i < streams.Length; i++)
        {
            ref StreamRef s = ref streams[i];
            if (Crc32c.Append(0, page.Slice(s.Offset, s.StoredLength)) != s.Crc)
                throw new InvalidDataException("A stream of a page does not match its checksum.");
        }
    }

    // ── Columns, unpacked ──────────────────────────────────────────────────────

    // Each comes in two forms: the page's one chunk of a kind, and a column of a table by its number.

    /// <summary>A column of <paramref name="count"/> integers.</summary>
    protected void LoadInts(ChunkKind kind, int count, Pooled<long> into) => LoadInts(RequireSystem(kind, count), into);

    protected void LoadInts(int column, int count, Pooled<long> into) => LoadInts(RequireColumn(column, count), into);

    /// <summary>A column of <paramref name="count"/> small numbers, each under <paramref name="limit"/>.</summary>
    protected void LoadCodes(ChunkKind kind, int count, int limit, Pooled<int> into) => LoadCodes(RequireSystem(kind, count), limit, into);

    protected void LoadCodes(int column, int count, int limit, Pooled<int> into) => LoadCodes(RequireColumn(column, count), limit, into);

    /// <summary>A column of <paramref name="count"/> texts, or of other values kept as bytes.</summary>
    protected void LoadStrings(ChunkKind kind, int count, Strings into) => LoadStrings(RequireSystem(kind, count), into);

    protected void LoadStrings(int column, int count, Strings into) => LoadStrings(RequireColumn(column, count), into);

    /// <summary>A column of <paramref name="count"/> values of <paramref name="width"/> bytes each, one after another.</summary>
    protected void LoadFixed(ChunkKind kind, int count, int width, PooledBytes into) => LoadFixed(RequireSystem(kind, count), width, into);

    protected void LoadFixed(int column, int count, int width, PooledBytes into) => LoadFixed(RequireColumn(column, count), width, into);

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

    private void LoadCodes(in Chunk chunk, int limit, Pooled<int> into)
    {
        RequireEncoding(chunk, ChunkEncoding.Codes);
        ColumnCodec.DecodeCodes(MetaOf(chunk), Unpack(chunk, 0, _scratchA), into.Resize(chunk.ValueCount), limit);
    }

    private void LoadFixed(in Chunk chunk, int width, PooledBytes into)
    {
        RequireEncoding(chunk, ChunkEncoding.Opaque);
        if (Unpack(chunk, 0, into).Length != (long)chunk.ValueCount * width)
            throw new InvalidDataException($"A page's chunk of kind {chunk.Kind} does not hold {chunk.ValueCount} values of {width} bytes.");
    }

    /// <summary>A flag a row. False when the page has no such chunk: no row carries the value.</summary>
    protected bool TryLoadFlags(ChunkKind kind, Flags into)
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

        LoadCodes(ChunkKind.Shapes, _rowCount, limit: PageFormat.FirstTableShape + _shapeCount, _shapeCodes);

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
    /// Appends the row's properties to <paramref name="dst"/>, the bytes the row was stored with.
    /// A row costs what it holds and the rows between it and the row read before it, in either direction.
    /// </summary>
    public void WriteProperties(int row, PooledBytes dst) => WriteProperties(row, 0, default, dst);

    /// <summary>
    /// <see cref="WriteProperties(int, PooledBytes)"/> with <paramref name="before"/> pairs more in
    /// front of the row's own, <paramref name="pairs"/>, as one map. For a page that keeps what many
    /// rows' maps begin with apart from the rest.
    /// </summary>
    protected void WriteProperties(int row, int before, ReadOnlySpan<byte> pairs, PooledBytes dst)
    {
        MoveTo(row);
        int code = _shapeCodes[row];
        if (code == PageFormat.ShapeNone)
        {
            if (before == 0) return;
            MsgPackCanon.WriteMapHeader(dst, before);
            dst.Write(pairs);
            return;
        }

        if (code == PageFormat.ShapeRaw)
        {
            if (!_rawProperties.Loaded)
            {
                if (!TryFindSystem(ChunkKind.RawProperties, out var raw)) throw new InvalidDataException("A page has rows kept whole and no chunk that holds them.");
                LoadStrings(raw, _rawProperties);
            }
            var whole = _rawProperties.Get(_seen[PageFormat.ShapeRaw]);
            if (before > 0)
            {
                int own = 0;
                if (!MsgPackCanon.TryReadMapHeader(whole, ref own, out int count))
                    throw new InvalidDataException("A row kept whole beside pairs of its own is not a map.");
                MsgPackCanon.WriteMapHeader(dst, checked(before + count));
                dst.Write(pairs);
                whole = whole.Slice(own);
            }
            dst.Write(whole);
            return;
        }

        int shape  = code - PageFormat.FirstTableShape;
        var tokens = _shapeTokens.Span.Slice(_shapeStart[shape], _shapeStart[shape + 1] - _shapeStart[shape]);
        _stamp++;
        int at = 0;
        MsgPackCanon.WriteMapHeader(dst, checked(before + tokens[0]));
        dst.Write(pairs);
        WriteEntries(tokens, ref at, dst);
    }

    private void WriteEntries(ReadOnlySpan<int> tokens, ref int at, PooledBytes dst)
    {
        int entries = tokens[at++];
        for (int i = 0; i < entries; i++)
        {
            int token = tokens[at++];
            if ((token & 1) != 0)
            {
                MsgPackCanon.WriteString(dst, KeyOf(_pathKey[token >> 1]));
                MsgPackCanon.WriteMapHeader(dst, tokens[at]);
                WriteEntries(tokens, ref at, dst);
                continue;
            }

            int column = token >> 1;
            MsgPackCanon.WriteString(dst, KeyOf(_pathKey[_columnPath[column]]));
            WriteValue(column, dst);
        }
    }

    /// <summary>
    /// Appends those pairs of the row's map that are under one of <paramref name="names"/>, as the row was stored with them and
    /// without a header, and returns how many they are. The columns of the others stay packed: a reader of few rows pays for
    /// what it gets. For many rows <see cref="ReadValues"/> is the cheaper. -1 for a row that is kept whole: its bytes are not
    /// looked into here.
    /// </summary>
    public int WritePairs(int row, ReadOnlySpan<byte[]> names, PooledBytes dst)
    {
        MoveTo(row);
        int code = _shapeCodes[row];
        if (code == PageFormat.ShapeNone) return 0;
        if (code == PageFormat.ShapeRaw) return -1;

        int shape  = code - PageFormat.FirstTableShape;
        var tokens = _shapeTokens.Span.Slice(_shapeStart[shape], _shapeStart[shape + 1] - _shapeStart[shape]);
        _stamp++;
        int at = 0, entries = tokens[at++], count = 0;
        for (int i = 0; i < entries; i++)
        {
            int  token = tokens[at++];
            bool isMap = (token & 1) != 0;
            var  name  = KeyOf(_pathKey[isMap ? token >> 1 : _columnPath[token >> 1]]);
            if (!IsAmong(name, names))
            {
                // Its columns are not counted as named by this row: each is of one path, and none is of those written here.
                if (isMap) PassMap(tokens, ref at);
                continue;
            }
            count++;
            MsgPackCanon.WriteString(dst, name);
            if (isMap)
            {
                MsgPackCanon.WriteMapHeader(dst, tokens[at]);
                WriteEntries(tokens, ref at, dst);
            }
            else WriteValue(token >> 1, dst);
        }
        return count;
    }

    private static bool IsAmong(ReadOnlySpan<byte> name, ReadOnlySpan<byte[]> names)
    {
        foreach (byte[] one in names)
            if (name.SequenceEqual(one)) return true;
        return false;
    }

    private static void PassMap(ReadOnlySpan<int> tokens, ref int at)
    {
        for (int entries = tokens[at++]; entries > 0; entries--)
            if ((tokens[at++] & 1) != 0) PassMap(tokens, ref at);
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
        if (!TryFindColumn(column, out var chunk))
        {
            EnsureGrouped();
            if (!TryFindColumn(column, out chunk)) throw new InvalidDataException("A page's shape names a column that has no values.");
        }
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

    /// <summary>
    /// The columns of text a deriving reader has beside the properties. A column of text is named by
    /// a number: a property's column by its own, as <see cref="ReadValues"/> gives it, and these by
    /// the numbers below zero, the first of them by -1.
    /// </summary>
    protected Strings[] OwnTexts { get; init; } = [];

    private Strings TextOf(int column)
    {
        // A column that was not unpacked for THIS page is one nobody was handed: its buffers hold
        // another page's texts. A property's column says so itself, not its texts, which keep
        // their own word from the page before.
        Strings? text = null;
        if (column < 0)
        {
            var own = OwnTexts;
            if (~column < own.Length && own[~column].Loaded) text = own[~column];
        }
        else if (column < _columnCount && _columns[column].Loaded) text = _columns[column].Text;
        return text ?? throw new InvalidDataException("A page was asked for a column of text it has not unpacked.");
    }

    /// <summary>The slots the text of <paramref name="column"/> is kept at: a dictionary's entries, or one for each value.</summary>
    public int TextSlots(int column) => TextOf(column).Slots;

    /// <summary>The text at <paramref name="slot"/> of <paramref name="column"/>, UTF-8 as the row had it.</summary>
    public ReadOnlySpan<byte> Text(int column, int slot) => TextOf(column).Slot(slot);

    /// <summary><see cref="Text"/> as memory of the page: good while it is open.</summary>
    public ReadOnlyMemory<byte> TextMemory(int column, int slot) => TextOf(column).SlotMemory(slot);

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

    protected void RequireABitARow(Span<ulong> rows)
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
        var chunks = _chunks.Span.Slice(0, _ownChunks);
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

    /// <summary>Adds the stored bytes of each property column with streams of its own to the slot of its <see cref="PropertyType"/>.</summary>
    public void AddPropertySizes(Span<long> byType)
    {
        EnsureShapes();
        var chunks = _chunks.Span.Slice(0, _ownChunks);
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
    public virtual void Release()
    {
        Forget();
        _scratchA.Dispose();
        _scratchB.Dispose();
        _lengths.Dispose();
        _chunks.Dispose();
        _streams.Dispose();
        _columnChunk.Dispose();
        _groupChunk.Dispose();
        _grouped.Dispose();
        foreach (var group in _groups) group.Dispose();
        _rawProperties.Dispose();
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
