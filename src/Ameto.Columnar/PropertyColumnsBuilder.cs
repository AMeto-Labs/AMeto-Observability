using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Ameto.Columnar;

/// <summary>
/// The properties of a page's rows while the page is being filled: the map of each row pulled apart
/// into the columns of the keys it has; see <see cref="PageFormat"/> for what comes out.
///
/// <para>One builder serves a whole file, as the page builder that owns it does:
/// <see cref="Clear"/> empties it for the next page and keeps every buffer at the size the last
/// page needed.</para>
/// </summary>
internal sealed class PropertyColumnsBuilder : IDisposable
{
    /// <summary>
    /// Maps inside maps that are pulled apart into columns, the row's own map counted. A map nested
    /// deeper is one value, kept as the bytes it arrived as.
    /// </summary>
    public const int MaxShredDepth = 4;

    // What one page's tables hold. A row that needs one entry more is kept whole (shape 1): a
    // sender that names its keys after request ids gets a page of raw rows, not a page of a million
    // columns of one value each.
    public const int MaxKeys    = 4096;
    public const int MaxPaths   = 4096;
    public const int MaxColumns = 2048;
    public const int MaxShapes  = 4096;

    private readonly Pooled<int>         _shapeCodes    = new();
    private readonly StringColumnBuilder _rawProperties = new(neverDictionary: true);

    // The page's schema. A path is (parent path + 1, key) and a shape is its tokens, both stored as
    // the bytes of those ints, so one kind of set numbers all three.
    private readonly ByteStringSet _keys   = new();
    private readonly ByteStringSet _paths  = new();
    private readonly ByteStringSet _shapes = new();
    private readonly List<PropertyColumn> _columns = [];
    private int _columnCount;
    private readonly Pooled<int> _columnOfPath = new();   // path * PropertyTypeCount + type → column + 1

    // One row's map as tokens and value positions, before anything is added to a column: a row
    // that turns out not to fit must leave no half of itself behind.
    private readonly Pooled<int>      _rowTokens = new();
    private readonly Pooled<ValueRef> _rowValues = new();

    private readonly PooledBytes _schema = new(1024);
    private readonly PooledBytes _whole  = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct ValueRef
    {
        public int  Column;
        public int  Offset;
        public int  Length;
        public long Bits;
    }

    private sealed class PropertyColumn : IDisposable
    {
        /// <summary>
        /// What a column keeps of its buffers from page to page. A key has the column of its turn in the
        /// page, another one in another page: with no such bound the one key that has long texts would
        /// leave a buffer of them behind in every column it has ever had.
        /// </summary>
        private const int MostKept = 1 << 20;

        public int          Path;
        public PropertyType Type;
        public int          Count;
        public readonly Pooled<long> Numbers = new();
        public readonly Pooled<byte> Flags   = new();
        public StringColumnBuilder?  Strings;

        public void Reset(int path, PropertyType type)
        {
            Path  = path;
            Type  = type;
            Count = 0;
            Numbers.Clear();
            Flags.Clear();
            if (type is PropertyType.String or PropertyType.Raw) (Strings ??= new StringColumnBuilder()).Clear();
        }

        public void Done() => Strings?.Clear(MostKept);

        public void Dispose()
        {
            Numbers.Dispose();
            Flags.Dispose();
            Strings?.Dispose();
        }
    }

    /// <summary>Counters of the builder's life, for a size report: rows kept whole, and values kept as raw bytes.</summary>
    public long RawRows { get; private set; }
    public long RawValues { get; private set; }

    /// <summary>Adds the next row's map, as the bytes it arrived as; empty for a row that has none.</summary>
    public void Add(ReadOnlySpan<byte> properties)
    {
        if (properties.IsEmpty)
        {
            _shapeCodes.Add(PageFormat.ShapeNone);
            return;
        }
        int pos = 0;
        if (MsgPackCanon.TryReadMapHeader(properties, ref pos, out int count) && TryShred(count, properties.Slice(pos), out int shape))
            _shapeCodes.Add(shape);
        else AddWhole(properties);
    }

    /// <summary>
    /// Adds the next row's map without its header: <paramref name="count"/> pairs of a key and a
    /// value, one after another. For a row whose map this page is to have only a part of.
    /// </summary>
    public void Add(int count, ReadOnlySpan<byte> pairs)
    {
        if (count == 0 && pairs.IsEmpty) _shapeCodes.Add(PageFormat.ShapeNone);
        else if (TryShred(count, pairs, out int shape)) _shapeCodes.Add(shape);
        else
        {
            _whole.Clear();
            MsgPackCanon.WriteMapHeader(_whole, count);
            _whole.Write(pairs);
            AddWhole(_whole.Written);
        }
    }

    private void AddWhole(ReadOnlySpan<byte> properties)
    {
        _rawProperties.Add(properties);
        RawRows++;
        _shapeCodes.Add(PageFormat.ShapeRaw);
    }

    // ── Pulling one row's map apart ────────────────────────────────────────

    /// <summary>
    /// Pulls the row's <paramref name="count"/> pairs apart into the columns they belong to and gives
    /// its shape code. False, with nothing added to a column, when the row has to be kept whole: its
    /// bytes are not that many pairs in the spelling this page rebuilds, or its keys, paths, columns
    /// or shape no longer fit the page's tables.
    /// </summary>
    private bool TryShred(int count, ReadOnlySpan<byte> pairs, out int shapeCode)
    {
        shapeCode = PageFormat.ShapeRaw;
        _rowTokens.Clear();
        _rowValues.Clear();

        int pos = 0;
        if (!ShredEntries(pairs, ref pos, count, parentPath: -1, depth: 1)) return false;
        if (pos != pairs.Length) return false;

        int shape = _shapes.GetOrAdd(MemoryMarshal.AsBytes(_rowTokens.Span), MaxShapes);
        if (shape < 0) return false;
        Commit(pairs);
        shapeCode = PageFormat.FirstTableShape + shape;
        return true;
    }

    private bool ShredEntries(ReadOnlySpan<byte> s, ref int pos, int count, int parentPath, int depth)
    {
        _rowTokens.Add(count);

        Span<int> pathKey = stackalloc int[2];
        for (int entry = 0; entry < count; entry++)
        {
            if (!MsgPackCanon.TryReadString(s, ref pos, out int keyStart, out int keyLength)) return false;
            int key = _keys.GetOrAdd(s.Slice(keyStart, keyLength), MaxKeys);
            if (key < 0) return false;

            pathKey[0] = parentPath + 1;
            pathKey[1] = key;
            int path = _paths.GetOrAdd(MemoryMarshal.AsBytes(pathKey), MaxPaths);
            if (path < 0) return false;

            if ((uint)pos >= (uint)s.Length) return false;
            byte head = s[pos];

            if (head == MsgPackCanon.Nil)
            {
                pos++;
                if (!Leaf(path, PropertyType.Nil, 0, 0, 0)) return false;
                continue;
            }
            if (head is MsgPackCanon.False or MsgPackCanon.True)
            {
                pos++;
                if (!Leaf(path, PropertyType.Bool, 0, 0, head == MsgPackCanon.True ? 1 : 0)) return false;
                continue;
            }
            if (head == MsgPackCanon.Float64)
            {
                if (s.Length - pos < 9) return false;
                long bits = BinaryPrimitives.ReadInt64BigEndian(s.Slice(pos + 1));
                pos += 9;
                if (!Leaf(path, PropertyType.Double, 0, 0, bits)) return false;
                continue;
            }
            if (MsgPackCanon.TryReadInt(s, ref pos, out long number))
            {
                if (!Leaf(path, PropertyType.Int, 0, 0, number)) return false;
                continue;
            }
            if (MsgPackCanon.TryReadString(s, ref pos, out int start, out int length))
            {
                if (!Leaf(path, PropertyType.String, start, length, 0)) return false;
                continue;
            }

            bool isMap = head is (>= 0x80 and <= 0x8f) or 0xde or 0xdf;
            if (isMap && depth < MaxShredDepth)
            {
                int tokenMark = _rowTokens.Count, valueMark = _rowValues.Count, posMark = pos;
                _rowTokens.Add((path << 1) | 1);
                if (MsgPackCanon.TryReadMapHeader(s, ref pos, out int nested) && ShredEntries(s, ref pos, nested, path, depth + 1)) continue;

                // Not a map this page can rebuild: the whole value is kept as its bytes instead.
                _rowTokens.Truncate(tokenMark);
                _rowValues.Truncate(valueMark);
                pos = posMark;
            }

            int rawStart = pos;
            if (!MsgPackCanon.TrySkip(s, ref pos)) return false;
            if (!Leaf(path, PropertyType.Raw, rawStart, pos - rawStart, 0)) return false;
        }
        return true;
    }

    private bool Leaf(int path, PropertyType type, int offset, int length, long bits)
    {
        int slot = path * PageFormat.PropertyTypeCount + (int)type;
        if (slot >= _columnOfPath.Count)
        {
            int had  = _columnOfPath.Count;
            var grown = _columnOfPath.Resize((path + 1) * PageFormat.PropertyTypeCount);
            grown.Slice(had).Clear();
        }

        int column = _columnOfPath[slot] - 1;
        if (column < 0)
        {
            if (_columnCount >= MaxColumns) return false;
            column = _columnCount++;
            if (column == _columns.Count) _columns.Add(new PropertyColumn());
            _columns[column].Reset(path, type);
            _columnOfPath[slot] = column + 1;
        }

        _rowTokens.Add(column << 1);
        _rowValues.Add(new ValueRef { Column = column, Offset = offset, Length = length, Bits = bits });
        return true;
    }

    private void Commit(ReadOnlySpan<byte> properties)
    {
        var values = _rowValues.Span;
        for (int i = 0; i < values.Length; i++)
        {
            ref ValueRef v = ref values[i];
            var column = _columns[v.Column];
            column.Count++;
            switch (column.Type)
            {
                case PropertyType.Bool:
                    column.Flags.Add((byte)v.Bits);
                    break;
                case PropertyType.Int:
                case PropertyType.Double:
                    column.Numbers.Add(v.Bits);
                    break;
                case PropertyType.String:
                    column.Strings!.Add(properties.Slice(v.Offset, v.Length));
                    break;
                case PropertyType.Raw:
                    column.Strings!.Add(properties.Slice(v.Offset, v.Length));
                    RawValues++;
                    break;
            }
        }
    }

    // ── What the rows hold, for an index over the page ───────────────────────

    /// <summary>
    /// Hands <paramref name="visitor"/> every name the rows' maps have at their top, and what stands
    /// under it: whatever a question about a property of a row can be about. Names inside a nested
    /// map are not handed out, only the name the map is under, and that there is one.
    /// </summary>
    public void Visit<TVisitor>(ref TVisitor visitor) where TVisitor : IPropertyVisitor, allows ref struct
    {
        Span<bool> nested = _paths.Count <= 1024 ? stackalloc bool[_paths.Count] : new bool[_paths.Count];
        for (int path = 0; path < nested.Length; path++)
        {
            int under = MemoryMarshal.Cast<byte, int>(_paths[path])[0];
            if (under != 0) nested[under - 1] = true;
        }

        for (int path = 0; path < _paths.Count; path++)
        {
            var pair = MemoryMarshal.Cast<byte, int>(_paths[path]);
            if (pair[0] != 0) continue;                       // under a nested map
            visitor.Name(_keys[pair[1]]);
            if (nested[path]) visitor.Nested();

            for (int type = 0; type < PageFormat.PropertyTypeCount; type++)
            {
                int slot   = path * PageFormat.PropertyTypeCount + type;
                int number = slot < _columnOfPath.Count ? _columnOfPath[slot] - 1 : -1;
                if (number < 0) continue;
                var column = _columns[number];
                if (column.Count == 0) continue;
                switch (column.Type)
                {
                    case PropertyType.Bool:   visitor.Flags(column.Flags.Span); break;
                    case PropertyType.Int:    visitor.Integers(column.Numbers.Span); break;
                    case PropertyType.Double: visitor.Doubles(column.Numbers.Span); break;
                    case PropertyType.String: visitor.Texts(column.Strings!); break;
                    case PropertyType.Raw:    visitor.Bytes(column.Strings!); break;
                }
            }
        }
        if (_rawProperties.Count > 0) visitor.WholeMaps(_rawProperties);
    }

    // ── Writing them ─────────────────────────────────────────────────────────

    /// <summary>
    /// Writes the chunks of the properties, the last of the page: the schema when a row has a shape
    /// of it, every row's shape, the rows kept whole when there are any, and a chunk a column — but,
    /// with <paramref name="groups"/>, the small columns together (<see cref="ChunkKind.PropertyGroup"/>).
    /// </summary>
    public void WriteTo(PageAssembler page, bool groups = false)
    {
        if (_shapes.Count > 0)
        {
            WriteSchema();
            page.OpaqueChunk(ChunkKind.Schema, 0, _shapes.Count, _schema.Written);
        }
        page.CodeChunk(ChunkKind.Shapes, 0, _shapeCodes.Span);
        if (_rawProperties.Count > 0) _rawProperties.Encode(page, ChunkKind.RawProperties, 0);

        if (groups) page.BeginGroups(_shapeCodes.Count);
        for (int c = 0; c < _columnCount; c++)
        {
            var column = _columns[c];
            if (column.Count == 0) continue;
            switch (column.Type)
            {
                case PropertyType.Bool:   page.BitChunk(ChunkKind.Property, c, column.Flags.Span); break;
                case PropertyType.Int:    page.IntChunk(ChunkKind.Property, c, column.Numbers.Span, tryDelta: true); break;
                case PropertyType.Double: page.DoubleChunk(ChunkKind.Property, c, column.Numbers.Span); break;
                case PropertyType.String:
                case PropertyType.Raw:    column.Strings!.Encode(page, ChunkKind.Property, c); break;
            }
        }
        if (groups) page.EndGroups();
    }

    /// <summary>
    /// <code>
    /// varint keys,    then per key:    varint length;   then the keys, one after another
    /// varint paths,   then per path:   varint parent path + 1 (0: the row's own map), varint key
    /// varint columns, then per column: varint path, u8 type
    /// varint shapes,  then per shape:  varint token count, the tokens as varints
    /// </code>
    /// </summary>
    private void WriteSchema()
    {
        _schema.Clear();

        _schema.WriteVarUInt((uint)_keys.Count);
        for (int i = 0; i < _keys.Count; i++) _schema.WriteVarUInt((uint)_keys.LengthOf(i));
        for (int i = 0; i < _keys.Count; i++) _schema.Write(_keys[i]);

        _schema.WriteVarUInt((uint)_paths.Count);
        for (int i = 0; i < _paths.Count; i++)
        {
            var pair = MemoryMarshal.Cast<byte, int>(_paths[i]);
            _schema.WriteVarUInt((uint)pair[0]);
            _schema.WriteVarUInt((uint)pair[1]);
        }

        _schema.WriteVarUInt((uint)_columnCount);
        for (int i = 0; i < _columnCount; i++)
        {
            _schema.WriteVarUInt((uint)_columns[i].Path);
            _schema.WriteByte((byte)_columns[i].Type);
        }

        _schema.WriteVarUInt((uint)_shapes.Count);
        for (int i = 0; i < _shapes.Count; i++)
        {
            var tokens = MemoryMarshal.Cast<byte, int>(_shapes[i]);
            _schema.WriteVarUInt((uint)tokens.Length);
            for (int t = 0; t < tokens.Length; t++) _schema.WriteVarUInt((uint)tokens[t]);
        }
    }

    /// <summary>Empties the builder for the next page. The buffers stay, but for the largest.</summary>
    public void Clear()
    {
        for (int c = 0; c < _columnCount; c++) _columns[c].Done();
        _shapeCodes.Clear();
        _rawProperties.Clear();
        _keys.Clear();
        _paths.Clear();
        _shapes.Clear();
        _columnCount = 0;
        _columnOfPath.Clear();
    }

    public void Dispose()
    {
        _shapeCodes.Dispose();
        _rawProperties.Dispose();
        _keys.Dispose();
        _paths.Dispose();
        _shapes.Dispose();
        foreach (var column in _columns) column.Dispose();
        _columnOfPath.Dispose();
        _rowTokens.Dispose();
        _rowValues.Dispose();
        _schema.Dispose();
        _whole.Dispose();
    }
}

/// <summary>What <see cref="PropertyColumnsBuilder.Visit"/> hands out: a name, then the values the rows have under it, a call for each kind of them.</summary>
internal interface IPropertyVisitor
{
    /// <summary>What the calls up to the next name are about, UTF-8. A name may come with no value after it.</summary>
    void Name(ReadOnlySpan<byte> name);

    /// <summary>Under the name some row has a map with something in it, which became columns of its own.</summary>
    void Nested();

    void Flags(ReadOnlySpan<byte> flags);
    void Integers(ReadOnlySpan<long> values);
    /// <summary>Doubles, as their bits.</summary>
    void Doubles(ReadOnlySpan<long> bits);
    void Texts(StringColumnBuilder texts);
    /// <summary>Values kept as the MessagePack they arrived as: lists, maps nested too deep, single-precision numbers.</summary>
    void Bytes(StringColumnBuilder values);

    /// <summary>The maps of the rows that could not be pulled apart, each whole: their names were not handed out.</summary>
    void WholeMaps(StringColumnBuilder maps);
}
