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
        int shape;
        if (properties.IsEmpty) shape = PageFormat.ShapeNone;
        else if (TryShred(properties, out int tableShape))
        {
            Commit(properties);
            shape = PageFormat.FirstTableShape + tableShape;
        }
        else
        {
            _rawProperties.Add(properties);
            RawRows++;
            shape = PageFormat.ShapeRaw;
        }
        _shapeCodes.Add(shape);
    }

    // ── Pulling one row's map apart ────────────────────────────────────────

    /// <summary>
    /// Reads the map into <see cref="_rowTokens"/> and <see cref="_rowValues"/> and finds its shape.
    /// False when the row has to be kept whole: its bytes are not one map in the spelling this
    /// page rebuilds, or its keys, paths, columns or shape no longer fit the page's tables.
    /// </summary>
    private bool TryShred(ReadOnlySpan<byte> properties, out int shape)
    {
        shape = -1;
        _rowTokens.Clear();
        _rowValues.Clear();

        int pos = 0;
        if (!ShredMap(properties, ref pos, parentPath: -1, depth: 1)) return false;
        if (pos != properties.Length) return false;

        shape = _shapes.GetOrAdd(MemoryMarshal.AsBytes(_rowTokens.Span), MaxShapes);
        return shape >= 0;
    }

    private bool ShredMap(ReadOnlySpan<byte> s, ref int pos, int parentPath, int depth)
    {
        if (!MsgPackCanon.TryReadMapHeader(s, ref pos, out int count)) return false;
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
                if (ShredMap(s, ref pos, path, depth + 1)) continue;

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

    // ── Writing them ─────────────────────────────────────────────────────────

    /// <summary>
    /// Writes the chunks of the properties, the last of the page: the schema when a row has a shape
    /// of it, every row's shape, the rows kept whole when there are any, and a chunk a column.
    /// </summary>
    public void WriteTo(PageAssembler page)
    {
        if (_shapes.Count > 0)
        {
            WriteSchema();
            page.OpaqueChunk(ChunkKind.Schema, 0, _shapes.Count, _schema.Written);
        }
        page.CodeChunk(ChunkKind.Shapes, 0, _shapeCodes.Span);
        if (_rawProperties.Count > 0) _rawProperties.Encode(page, ChunkKind.RawProperties, 0);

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

    /// <summary>Empties the builder for the next page. The buffers stay.</summary>
    public void Clear()
    {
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
    }
}
