namespace Ameto.Storage.Columnar;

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

    public void Clear()
    {
        _distinct.Clear();
        _codes.Clear();
        _bytes.Clear();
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
        page.Meta.Clear();
        page.StreamA.Clear();
        page.StreamB.Clear();

        if (!_plain && (_distinct.Count <= 1 || (long)_distinct.Count * 4 <= _count))
        {
            int entries = _distinct.Count;
            page.Meta.WriteVarUInt((uint)entries);
            for (int i = 0; i < entries; i++) page.StreamA.WriteVarUInt((uint)_distinct.LengthOf(i));
            for (int i = 0; i < entries; i++) page.StreamA.Write(_distinct[i]);
            ColumnCodec.EncodeCodes(_codes.Span, page.Meta, page.StreamB);

            page.BeginChunk(kind, column, ChunkEncoding.StringDictionary, _count, page.Meta.Written);
            page.AddStream(0, page.StreamA.Written);
            page.AddStream(1, page.StreamB.Written);
            return;
        }

        if (!_plain) GoPlain();
        ColumnCodec.EncodeInts(_lengths.Span, tryDelta: false, page.Scratch, page.Meta, page.StreamA);
        page.BeginChunk(kind, column, ChunkEncoding.StringPlain, _count, page.Meta.Written);
        page.AddStream(0, page.StreamA.Written);
        page.AddStream(1, _bytes.Written);
    }

    public void Dispose()
    {
        _distinct.Dispose();
        _codes.Dispose();
        _bytes.Dispose();
        _lengths.Dispose();
    }
}
