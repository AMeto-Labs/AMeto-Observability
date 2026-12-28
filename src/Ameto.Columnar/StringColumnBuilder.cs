namespace Ameto.Columnar;

/// <summary>
/// The values of one column of byte strings while a page is being filled: message templates, service
/// names, a string property, exception payloads, values kept as raw MessagePack.
///
/// <para>It starts as a dictionary, the distinct values once and a number per row, because that is
/// what most log columns are: a handful of methods, hosts and statuses. A column that turns out not
/// to repeat (request ids) gives the dictionary up and keeps its values one after another. The
/// rows are stored once either way: as numbers while the dictionary lives, as bytes after.</para>
/// </summary>
internal sealed class StringColumnBuilder : IDisposable
{
    /// <summary>The most distinct values a dictionary holds; one more and the column goes plain.</summary>
    public const int MaxDictionary = 4096;

    /// <summary>From this many rows on, a dictionary where more than every second row is new is given up.</summary>
    private const int EarlyVerdictRows = 256;

    private readonly bool _neverDictionary;

    private readonly ByteStringSet _distinct = new();
    private readonly Pooled<int>   _codes    = new();
    private readonly PooledBytes   _bytes    = new(1024);
    private readonly Pooled<long>  _lengths  = new();

    private bool _plain;
    private int  _count;
    private long _byteCount;

    public StringColumnBuilder(bool neverDictionary = false)
    {
        _neverDictionary = neverDictionary;
        _plain = neverDictionary;
    }

    public int Count => _count;

    /// <summary>The bytes of all values added, repeats included.</summary>
    public long ByteCount => _byteCount;

    public bool IsDictionary => !_plain;

    /// <summary>Returns the value's number in the dictionary, or -1 once the column is plain.</summary>
    public int Add(ReadOnlySpan<byte> value)
    {
        _count++;
        _byteCount += value.Length;

        if (!_plain)
        {
            int before = _distinct.Count;
            int code   = _distinct.GetOrAdd(value, MaxDictionary);
            if (code >= 0)
            {
                _codes.Add(code);
                if (_distinct.Count == before || _count < EarlyVerdictRows || (long)_distinct.Count * 2 <= _count)
                    return code;
                GoPlain();
                return -1;
            }
            GoPlain();
        }

        _bytes.Write(value);
        _lengths.Add(value.Length);
        return -1;
    }

    /// <summary>Adds a row that repeats entry <paramref name="code"/>. Only while <see cref="IsDictionary"/>.</summary>
    public void AddCode(int code)
    {
        if (_plain) throw new InvalidOperationException("The column no longer keeps a dictionary.");
        _count++;
        _byteCount += _distinct.LengthOf(code);
        _codes.Add(code);
    }

    private void GoPlain()
    {
        var codes = _codes.Span;
        for (int i = 0; i < codes.Length; i++)
        {
            var value = _distinct[codes[i]];
            _bytes.Write(value);
            _lengths.Add(value.Length);
        }
        _codes.Clear();
        _distinct.Clear();
        _plain = true;
    }

    /// <summary>
    /// The values of the column: each distinct one once while it keeps a dictionary, every one
    /// after. For an index over a page, which files a value once however many rows have it.
    /// </summary>
    public ValueEnumerator GetEnumerator() => new(this);

    public ref struct ValueEnumerator(StringColumnBuilder column)
    {
        private readonly int _count = column._plain ? column._count : column._distinct.Count;
        private int _next, _offset;

        public ReadOnlySpan<byte> Current { get; private set; }

        public bool MoveNext()
        {
            if (_next >= _count) return false;
            if (column._plain)
            {
                int length = (int)column._lengths[_next];
                Current  = column._bytes.Written.Slice(_offset, length);
                _offset += length;
            }
            else Current = column._distinct[_next];
            _next++;
            return true;
        }
    }

    /// <param name="mostKept">A buffer of more bytes than this is given back.</param>
    public void Clear(int mostKept = int.MaxValue)
    {
        _distinct.Clear(mostKept);
        _codes.Clear();
        _bytes.Clear(mostKept);
        _lengths.Clear();
        _plain = _neverDictionary;
        _count = 0;
        _byteCount = 0;
    }

    /// <summary>
    /// Writes the column as one chunk. A dictionary is kept when it holds one value, or at most a
    /// quarter as many values as there are rows: below that the numbers cost more than they save.
    /// </summary>
    public void Encode(PageAssembler page, ChunkKind kind, int column)
    {
        if (!_plain && (_distinct.Count <= 1 || (long)_distinct.Count * 4 <= _count))
        {
            EncodeDictionary(page, kind, column, _distinct, _codes.Span);
            return;
        }

        if (!_plain) GoPlain();
        page.Meta.Clear();
        page.StreamA.Clear();
        ColumnCodec.EncodeInts(_lengths.Span, tryDelta: false, page.Scratch, page.Meta, page.StreamA);
        page.Chunk(kind, column, ChunkEncoding.StringPlain, _count, page.Meta.Written, page.StreamA.Written, _bytes.Written);
    }

    /// <summary>
    /// Writes a column of texts as the distinct ones, <paramref name="distinct"/>, and the number of
    /// one a row: for an owner that keeps the two itself, and wants them so however few rows repeat.
    /// </summary>
    public static void EncodeDictionary(PageAssembler page, ChunkKind kind, int column, ByteStringSet distinct, ReadOnlySpan<int> codes)
    {
        page.Meta.Clear();
        page.StreamA.Clear();
        page.StreamB.Clear();

        int entries = distinct.Count;
        page.Meta.WriteVarUInt((uint)entries);
        for (int i = 0; i < entries; i++) page.StreamA.WriteVarUInt((uint)distinct.LengthOf(i));
        for (int i = 0; i < entries; i++) page.StreamA.Write(distinct[i]);
        ColumnCodec.EncodeCodes(codes, page.Meta, page.StreamB);
        page.Chunk(kind, column, ChunkEncoding.StringDictionary, codes.Length, page.Meta.Written, page.StreamA.Written, page.StreamB.Written);
    }

    public void Dispose()
    {
        _distinct.Dispose();
        _codes.Dispose();
        _bytes.Dispose();
        _lengths.Dispose();
    }
}
