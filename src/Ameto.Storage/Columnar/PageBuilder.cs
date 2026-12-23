using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Ameto.Core;

namespace Ameto.Storage.Columnar;

/// <summary>
/// Fills one page with events and writes it; see <see cref="PageFormat"/> for what comes out.
///
/// <para>One builder serves a whole file: <see cref="WriteTo"/> empties it for the next page and
/// keeps every buffer at the size the last page needed.</para>
/// </summary>
internal sealed class PageBuilder : IDisposable
{
    /// <summary>
    /// Where a page ends when nobody says otherwise: at the first of these it reaches. The
    /// measurements behind the two numbers are on <c>SegmentWriter.PageRows</c>.
    /// </summary>
    public const int DefaultMaxRows  = 4096;
    public const int DefaultMaxBytes = 512 * 1024;

    /// <summary>
    /// zstd level of a page when nobody says otherwise: the one a flush writes at. See
    /// <c>SegmentWriter.FlushQuality</c> for the measurement behind it.
    /// </summary>
    public const int DefaultQuality = 1;

    /// <summary>
    /// Maps inside maps that are pulled apart into columns, the event's own map counted. A map nested
    /// deeper is one value, kept as the bytes it arrived as.
    /// </summary>
    public const int MaxShredDepth = 4;

    // What one page's tables hold. An event that needs one entry more is kept whole (shape 1): a
    // sender that names its keys after request ids gets a page of raw rows, not a page of a million
    // columns of one value each.
    public const int MaxKeys    = 4096;
    public const int MaxPaths   = 4096;
    public const int MaxColumns = 2048;
    public const int MaxShapes  = 4096;

    private readonly int  _maxRows;
    private readonly long _maxBytes;

    private readonly PageAssembler _page;

    private readonly Pooled<long> _timestamps = new();
    private readonly Pooled<long> _ids        = new();
    private readonly Pooled<int>  _levels     = new();
    private readonly Pooled<int>  _shapeCodes = new();

    private readonly StringColumnBuilder _templates     = new();
    private readonly StringColumnBuilder _services      = new();
    private readonly StringColumnBuilder _exceptions    = new();
    private readonly StringColumnBuilder _rawProperties = new(neverDictionary: true);

    private readonly Pooled<byte> _hasTrace     = new();
    private readonly Pooled<byte> _hasSpan      = new();
    private readonly Pooled<byte> _hasException = new();
    private readonly PooledBytes  _traceIds     = new();
    private readonly PooledBytes  _spanIds      = new();
    private int _traces, _spans, _exceptionRows;

    // The page's schema. A path is (parent path + 1, key) and a shape is its tokens, both stored as
    // the bytes of those ints, so one kind of set numbers all three.
    private readonly ByteStringSet _keys   = new();
    private readonly ByteStringSet _paths  = new();
    private readonly ByteStringSet _shapes = new();
    private readonly List<PropertyColumn> _columns = [];
    private int _columnCount;
    private readonly Pooled<int> _columnOfPath = new();   // path * PropertyTypeCount + type → column + 1

    // One event's map as tokens and value positions, before anything is added to a column: an
    // event that turns out not to fit must leave no half of itself behind.
    private readonly Pooled<int>      _rowTokens = new();
    private readonly Pooled<ValueRef> _rowValues = new();

    private readonly PooledBytes _text   = new(256);
    private readonly PooledBytes _schema = new(1024);
    private readonly Dictionary<string, int> _templateCodes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, int> _serviceCodes  = new(ReferenceEqualityComparer.Instance);

    private int  _rows;
    private long _stagedBytes;
    private long _minTimestamp, _maxTimestamp;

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

    public PageBuilder(int maxRows = DefaultMaxRows, long maxBytes = DefaultMaxBytes, int zstdQuality = DefaultQuality)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxRows, PageFormat.MaxRows);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        _maxRows  = maxRows;
        _maxBytes = maxBytes;
        _page     = new PageAssembler(zstdQuality);
        ResetBounds();
    }

    public int RowCount => _rows;

    /// <summary>The page has the rows or the bytes it was built to hold: write it before adding more.</summary>
    public bool IsFull => _rows >= _maxRows || _stagedBytes >= _maxBytes;

    /// <summary>Counters of the builder's life, for a size report: rows kept whole, and values kept as raw bytes.</summary>
    public long RawRows { get; private set; }
    public long RawValues { get; private set; }

    public void Add(in SegmentEventRef ev)
    {
        _text.Clear();
        int template = Encode(ev.MessageTemplate), service = Encode(ev.ServiceName);
        var utf8 = _text.Written;
        Add(in ev, utf8.Slice(0, template), utf8.Slice(template, service));
    }

    private int Encode(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int n = Encoding.UTF8.GetBytes(text, _text.GetSpan(Encoding.UTF8.GetMaxByteCount(text.Length)));
        _text.Advance(n);
        return n;
    }

    /// <summary>
    /// Adds an event whose template and service name the caller holds in UTF-8 already (empty for
    /// none): a segment writer encodes each once for its own counts, and a page need not again.
    /// </summary>
    public void Add(in SegmentEventRef ev, ReadOnlySpan<byte> templateUtf8, ReadOnlySpan<byte> serviceUtf8)
    {
        if (_rows >= PageFormat.MaxRows) throw new InvalidOperationException("The page is full.");

        _rows++;
        _timestamps.Add(ev.TimestampUtcTicks);
        _ids.Add(unchecked((long)ev.Id));
        _levels.Add((byte)ev.Level);
        if (ev.TimestampUtcTicks < _minTimestamp) _minTimestamp = ev.TimestampUtcTicks;
        if (ev.TimestampUtcTicks > _maxTimestamp) _maxTimestamp = ev.TimestampUtcTicks;

        AddText(_templates, _templateCodes, ev.MessageTemplate, templateUtf8);
        AddText(_services, _serviceCodes, ev.ServiceName, serviceUtf8);

        if (ev.HasTraceId)
        {
            _hasTrace.Add(1);
            _traces++;
            var span = _traceIds.GetSpan(16);
            BinaryPrimitives.WriteUInt64LittleEndian(span, ev.TraceIdHi);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(8), ev.TraceIdLo);
            _traceIds.Advance(16);
        }
        else _hasTrace.Add(0);

        if (ev.HasSpanId)
        {
            _hasSpan.Add(1);
            _spans++;
            BinaryPrimitives.WriteUInt64LittleEndian(_spanIds.GetSpan(8), ev.SpanId);
            _spanIds.Advance(8);
        }
        else _hasSpan.Add(0);

        if (ev.HasException)
        {
            _hasException.Add(1);
            _exceptionRows++;
            _exceptions.Add(ev.ExceptionPayload);
        }
        else _hasException.Add(0);

        var properties = ev.Properties;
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

        _stagedBytes += 40 + properties.Length + ev.ExceptionPayload.Length + ev.MessageTemplate.Length;
    }

    /// <summary>
    /// A template or a service name of more characters is a text of its row's own: its string is
    /// not kept to be known again by reference, here or by the writer that feeds the page — in a
    /// merge that string is two bytes a character of a message of megabytes, and nothing else
    /// holds it once its row is staged. Such a text is known again by its bytes, as any is.
    /// </summary>
    internal const int LongTextChars = 1 << 16;

    private static void AddText(StringColumnBuilder column, Dictionary<string, int> codes, string? text, ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty)
        {
            column.Add(default);
            return;
        }

        // Templates and service names are interned upstream: the same string object comes back for
        // every event of a template, and its number is then one lookup by reference.
        if (column.IsDictionary && codes.TryGetValue(text!, out int known))
        {
            column.AddCode(known);
            return;
        }

        int code = column.Add(utf8);
        if (code >= 0 && text!.Length <= LongTextChars && codes.Count < StringColumnBuilder.MaxDictionary) codes[text] = code;
    }

    // ── Pulling one event's map apart ────────────────────────────────────────

    /// <summary>
    /// Reads the map into <see cref="_rowTokens"/> and <see cref="_rowValues"/> and finds its shape.
    /// False when the event has to be kept whole: its bytes are not one map in the spelling this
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

    // ── Writing the page ─────────────────────────────────────────────────────

    /// <summary>Appends the page to <paramref name="output"/>, empties the builder and returns the page's length.</summary>
    public int WriteTo(PooledBytes output)
    {
        if (_rows == 0) throw new InvalidOperationException("A page needs at least one event.");

        _page.Begin();
        _page.IntChunk(ChunkKind.Timestamps, 0, _timestamps.Span, tryDelta: true);
        _page.IntChunk(ChunkKind.Ids, 0, _ids.Span, tryDelta: true);
        _page.CodeChunk(ChunkKind.Levels, 0, _levels.Span);
        _templates.Encode(_page, ChunkKind.Templates, 0);
        _services.Encode(_page, ChunkKind.Services, 0);

        if (_traces > 0)
        {
            _page.BitChunk(ChunkKind.TracePresence, 0, _hasTrace.Span);
            _page.OpaqueChunk(ChunkKind.TraceIds, 0, _traces, _traceIds.Written);
        }
        if (_spans > 0)
        {
            _page.BitChunk(ChunkKind.SpanPresence, 0, _hasSpan.Span);
            _page.OpaqueChunk(ChunkKind.SpanIds, 0, _spans, _spanIds.Written);
        }
        if (_exceptionRows > 0)
        {
            _page.BitChunk(ChunkKind.ExceptionPresence, 0, _hasException.Span);
            _exceptions.Encode(_page, ChunkKind.Exceptions, 0);
        }

        if (_shapes.Count > 0)
        {
            WriteSchema();
            _page.OpaqueChunk(ChunkKind.Schema, 0, _shapes.Count, _schema.Written);
        }
        _page.CodeChunk(ChunkKind.Shapes, 0, _shapeCodes.Span);
        if (_rawProperties.Count > 0) _rawProperties.Encode(_page, ChunkKind.RawProperties, 0);

        for (int c = 0; c < _columnCount; c++)
        {
            var column = _columns[c];
            if (column.Count == 0) continue;
            switch (column.Type)
            {
                case PropertyType.Bool:   _page.BitChunk(ChunkKind.Property, c, column.Flags.Span); break;
                case PropertyType.Int:    _page.IntChunk(ChunkKind.Property, c, column.Numbers.Span, tryDelta: true); break;
                case PropertyType.Double: _page.DoubleChunk(ChunkKind.Property, c, column.Numbers.Span); break;
                case PropertyType.String:
                case PropertyType.Raw:    column.Strings!.Encode(_page, ChunkKind.Property, c); break;
            }
        }

        int length = _page.Finish(_rows, _minTimestamp, _maxTimestamp, output);
        Reset();
        return length;
    }

    /// <summary>
    /// <code>
    /// varint keys,    then per key:    varint length;   then the keys, one after another
    /// varint paths,   then per path:   varint parent path + 1 (0: the event's own map), varint key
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

    private void ResetBounds()
    {
        _minTimestamp = long.MaxValue;
        _maxTimestamp = long.MinValue;
    }

    private void Reset()
    {
        _rows = 0;
        _stagedBytes = 0;
        ResetBounds();

        _timestamps.Clear();
        _ids.Clear();
        _levels.Clear();
        _shapeCodes.Clear();
        _templates.Clear();
        _services.Clear();
        _exceptions.Clear();
        _rawProperties.Clear();
        _hasTrace.Clear();
        _hasSpan.Clear();
        _hasException.Clear();
        _traceIds.Clear();
        _spanIds.Clear();
        _traces = _spans = _exceptionRows = 0;

        _keys.Clear();
        _paths.Clear();
        _shapes.Clear();
        _columnCount = 0;
        _columnOfPath.Clear();
        _templateCodes.Clear();
        _serviceCodes.Clear();
    }

    public void Dispose()
    {
        _page.Dispose();
        _timestamps.Dispose();
        _ids.Dispose();
        _levels.Dispose();
        _shapeCodes.Dispose();
        _templates.Dispose();
        _services.Dispose();
        _exceptions.Dispose();
        _rawProperties.Dispose();
        _hasTrace.Dispose();
        _hasSpan.Dispose();
        _hasException.Dispose();
        _traceIds.Dispose();
        _spanIds.Dispose();
        _keys.Dispose();
        _paths.Dispose();
        _shapes.Dispose();
        foreach (var column in _columns) column.Dispose();
        _columnOfPath.Dispose();
        _rowTokens.Dispose();
        _rowValues.Dispose();
        _text.Dispose();
        _schema.Dispose();
    }
}
