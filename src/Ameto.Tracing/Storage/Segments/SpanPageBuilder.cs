using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// Fills one page (<see cref="PageFormat"/>) with spans and writes it.
///
/// <para>The rows of a trace lie together: its id is then stored once, a start is the time since the
/// trace's first span, and a parent is the distance to its row. A trace comes whole
/// (<see cref="BeginTrace"/>, its spans in the order they are to lie, <see cref="EndTrace"/>); the
/// builder orders nothing itself.</para>
///
/// <para>One builder serves a whole file: <see cref="WriteTo"/> empties it for the next page and
/// keeps every buffer at the size the last page needed.</para>
/// </summary>
internal sealed class SpanPageBuilder : IDisposable
{
    /// <summary>Below this many spans a trace's parents are looked for among its ids one after another, some at a time; from it on, through a table.</summary>
    private const int ManySpans = 256;

    private readonly PageAssembler          _page;
    private readonly PropertyColumnsBuilder _attributes = new();

    private readonly Pooled<TraceId> _traceIds    = new();
    private readonly Pooled<long>    _traceStarts = new();
    private readonly Pooled<long>    _traceRows   = new();

    private readonly Pooled<long>  _starts    = new();
    private readonly Pooled<long>  _durations = new();
    private readonly Pooled<ulong> _ids       = new();
    private readonly Pooled<int>   _parents   = new();   // as ChunkKind.Parents has them
    private readonly Pooled<ulong> _outside   = new();
    private readonly Pooled<int>   _kinds     = new();
    private readonly Pooled<int>   _statuses  = new();
    private readonly Pooled<long>  _http      = new();
    private readonly TextTable     _names     = new();
    private readonly TextTable     _services  = new();

    // The resources: their pairs without a header, and how many pairs each is. And which of them the senders
    // are whose spans were added: most spans are of the one before them, and nearly all of some met before.
    private readonly ByteStringSet _resources     = new();
    private readonly Pooled<int>   _resourcePairs = new();
    private readonly Pooled<int>   _resourceCodes = new();
    private readonly Dictionary<SpanResource, int> _codeOf = new(ReferenceEqualityComparer.Instance);
    private SpanResource? _last;
    private int           _lastCode;

    // What spans have besides their attributes (SpanMore), of those that have something, and which rows those are.
    private readonly StringColumnBuilder _more    = new();
    private readonly Pooled<byte>        _hasMore = new();

    // The trace being added: its spans' parents, which of them were apart from theirs, and where its ids are when it has many.
    private readonly Pooled<ulong>          _parentIds = new();
    private readonly Pooled<bool>           _apart     = new();
    private readonly Dictionary<ulong, int> _rowOfId   = [];

    private readonly Pooled<long> _scaled = new();
    private readonly PooledBytes  _bytes  = new();
    private int _traceBegin;

    private readonly LateCalls? _late;

    /// <param name="zstdQuality">A level of zstd, or <see cref="ZstdCodec.StoredOnly"/>.</param>
    /// <param name="late">
    /// For spans that lay in other pages before: the calls that no page counted. A span that was apart
    /// from its parent is put to it only when there is no call between the two, or it is on this list
    /// and can be taken off it. Else some other file has it on its own, and it would count twice.
    /// </param>
    public SpanPageBuilder(int zstdQuality, LateCalls? late = null)
    {
        _page = new PageAssembler(zstdQuality);
        _late = late;
    }

    public int RowCount   => _ids.Count;
    public int TraceCount => _traceIds.Count;

    /// <summary>
    /// The attributes in bytes, those the spans share as one sender's counted once, and what the spans have besides them: what a page is
    /// cut by when they are large, and what it takes to have its spans in memory.
    /// </summary>
    public long AttributeBytes { get; private set; }

    // ── What a page's statistics and its index are made from ─────────────────────

    public ReadOnlySpan<TraceId> TraceIds  => _traceIds.Span;
    public ReadOnlySpan<long>    TraceRows => _traceRows.Span;
    public ReadOnlySpan<ulong>   Ids       => _ids.Span;
    public ReadOnlySpan<long>    Starts    => _starts.Span;
    public ReadOnlySpan<long>    Durations => _durations.Span;
    public ReadOnlySpan<int>     Parents   => _parents.Span;
    public ReadOnlySpan<int>     Kinds     => _kinds.Span;
    public ReadOnlySpan<int>     Statuses  => _statuses.Span;
    public ReadOnlySpan<long>    HttpStatuses => _http.Span;
    public TextTable              Names      => _names;
    public TextTable              Services   => _services;
    public PropertyColumnsBuilder Attributes => _attributes;

    /// <summary>What the spans have besides their attributes (<see cref="SpanMore"/>), of those that have something.</summary>
    public StringColumnBuilder    More       => _more;

    /// <summary>The distinct resources of the page, and one of them as the map its pairs make.</summary>
    public int ResourceCount => _resources.Count;

    public void WriteResource(int resource, PooledBytes dst)
    {
        MsgPackCanon.WriteMapHeader(dst, _resourcePairs[resource]);
        dst.Write(_resources[resource]);
    }

    // ── Adding spans ────────────────────────────────────────────────────

    /// <summary>Begins the next trace of the page: the spans added from here to <see cref="EndTrace"/> are its.</summary>
    public void BeginTrace(TraceId id)
    {
        _traceIds.Add(id);
        _traceBegin = _ids.Count;
        _parentIds.Clear();
        _apart.Clear();
    }

    /// <param name="spans">Where the span lies.</param>
    /// <param name="apart">It lay in a page before, and its parent did not lie there.</param>
    public void Add(SpanRows spans, in SpanRow span, bool apart = false)
    {
        _apart.Add(apart);
        _ids.Add(span.SpanId.RawValue);
        _parentIds.Add(span.ParentSpanId.RawValue);
        _starts.Add(span.StartTimeUnixNano);
        _durations.Add(span.DurationNanos);
        _kinds.Add((int)span.Kind);
        _statuses.Add((int)span.Status);
        _http.Add(span.HttpStatusCode);
        _names.Add(span.Name);
        _services.Add(span.Resource.Service);
        _resourceCodes.Add(CodeOf(span.Resource));

        // The span's map in two parts: the pairs of its resource are there once for all, and here are its own.
        // One that did not come apart is all its own, and what is not a map at all is kept as its bytes.
        var own = spans.OwnOf(in span);
        int at  = 0;
        if (span.Resource.Count > 0 && MsgPackCanon.TryReadMapHeader(own, ref at, out int pairs)) _attributes.Add(pairs - span.Resource.Count, own[at..]);
        else _attributes.Add(own);

        var more = spans.MoreOf(in span);
        _hasMore.Add(more.IsEmpty ? (byte)0 : (byte)1);
        if (!more.IsEmpty) _more.Add(more);
        AttributeBytes += own.Length - at + more.Length;
    }

    /// <summary>The number of the pairs a sender has. Two senders may have the same.</summary>
    private int CodeOf(SpanResource resource)
    {
        if (ReferenceEquals(resource, _last)) return _lastCode;
        if (!_codeOf.TryGetValue(resource, out int code))
        {
            code = _resources.GetOrAdd(resource.Pairs);
            if (code == _resourcePairs.Count)
            {
                _resourcePairs.Add(resource.Count);
                AttributeBytes += resource.Pairs.Length;
            }
            _codeOf.Add(resource, code);
        }
        _last = resource;
        return _lastCode = code;
    }

    /// <summary>Ends the trace begun last, which has at least one span: says of each where its parent is.</summary>
    public void EndTrace()
    {
        var ids     = _ids.Span.Slice(_traceBegin);
        var parents = _parentIds.Span;
        if (ids.IsEmpty) throw new InvalidOperationException("A trace of a page has at least one span.");
        _traceStarts.Add(_starts[_traceBegin]);
        _traceRows.Add(ids.Length);

        bool many = ids.Length >= ManySpans;
        if (many)
        {
            _rowOfId.Clear();
            for (int i = 0; i < ids.Length; i++) _rowOfId.TryAdd(ids[i], i);
        }

        for (int i = 0; i < ids.Length; i++)
        {
            ulong parent = parents[i];
            if (parent == 0)
            {
                _parents.Add(0);
                continue;
            }
            int at = many ? _rowOfId.GetValueOrDefault(parent, -1) : ids.IndexOf(parent);
            if (at < 0 || (_apart[i] && !MayJoin(_traceBegin + i, _traceBegin + at)))
            {
                _parents.Add(1);
                _outside.Add(parent);
                continue;
            }
            int back = i - at;
            _parents.Add(2 + ((back << 1) ^ (back >> 31)));
        }
    }

    /// <summary>Whether a span that was apart from its parent may be with it here (<see cref="_late"/>).</summary>
    private bool MayJoin(int row, int parent) =>
        _services.Codes[row] == _services.Codes[parent]
        || _late?.Take(LateCalls.KeyOf(_traceIds[_traceIds.Count - 1], _ids[row]), _starts[row], _durations[row], _statuses[row] == (int)SpanStatusCode.Error) == true;

    // ── Writing the page ──────────────────────────────────────────────────

    /// <summary>
    /// The time units a page's times may be stored in, the largest first. A clock ticks in
    /// milliseconds, microseconds, .NET's 100 ns or nanoseconds; the zeros below its tick are the
    /// same for every span of its sender, and are stored once.
    /// </summary>
    private static ReadOnlySpan<long> TimeUnits => [1_000_000, 1_000, 100];

    private long TimeUnit()
    {
        foreach (long unit in TimeUnits)
            if (AreWhole(_starts.Span, unit) && AreWhole(_durations.Span, unit)) return unit;
        return 1;
    }

    /// <summary>
    /// Whether every value is a whole number of units. A time before 1970, or a duration below zero,
    /// is none: the distance between two such may not fit, and in nanoseconds it wraps and comes back.
    /// </summary>
    private static bool AreWhole(ReadOnlySpan<long> values, long unit)
    {
        for (int i = 0; i < values.Length; i++)
            if (values[i] < 0 || (ulong)values[i] % (ulong)unit != 0) return false;
        return true;
    }

    /// <summary>
    /// Appends the page of the spans added to <paramref name="output"/>, returns its length, and
    /// empties the builder for the next.
    /// </summary>
    public int WriteTo(PooledBytes output)
    {
        int rows = _ids.Count;
        if (rows == 0) throw new InvalidOperationException("A page has at least one span.");

        long unit   = TimeUnit();
        var  starts = _starts.Span;
        long min = long.MaxValue, max = long.MinValue;
        for (int i = 0; i < starts.Length; i++)
        {
            min = Math.Min(min, starts[i]);
            max = Math.Max(max, starts[i]);
        }

        _page.Begin();
        if (unit != 1) _page.IntChunk(ChunkKind.TimeUnit, 0, [unit], tryDelta: false);

        _page.OpaqueChunk(ChunkKind.TraceTable, 0, _traceIds.Count, BigEndian(MemoryMarshal.Cast<TraceId, ulong>(_traceIds.Span)));
        _page.IntChunk(ChunkKind.TraceRows, 0, _traceRows.Span, tryDelta: false);

        var scaled = _scaled.Resize(rows);
        var traces = _traceStarts.Span;
        for (int t = 0, r = 0; t < traces.Length; t++)
            for (int end = r + (int)_traceRows[t]; r < end; r++) scaled[r] = (starts[r] - traces[t]) / unit;
        _page.IntChunk(ChunkKind.StartOffsets, 0, scaled, tryDelta: false);

        for (int i = 0; i < rows; i++) scaled[i] = _durations[i] / unit;
        _page.IntChunk(ChunkKind.Durations, 0, scaled, tryDelta: false);

        for (int t = 0; t < traces.Length; t++) scaled[t] = traces[t] / unit;
        _page.IntChunk(ChunkKind.TraceStarts, 0, scaled.Slice(0, traces.Length), tryDelta: true);

        _page.OpaqueChunk(ChunkKind.RowIds, 0, rows, BigEndian(_ids.Span));
        _page.CodeChunk(ChunkKind.Parents, 0, _parents.Span);
        if (_outside.Count > 0) _page.OpaqueChunk(ChunkKind.OutsideParents, 0, _outside.Count, BigEndian(_outside.Span));

        _page.CodeChunk(ChunkKind.Kinds, 0, _kinds.Span);
        _page.CodeChunk(ChunkKind.Statuses, 0, _statuses.Span);
        _page.IntChunk(ChunkKind.HttpStatuses, 0, _http.Span, tryDelta: false);
        StringColumnBuilder.EncodeDictionary(_page, ChunkKind.Names, 0, _names.Texts, _names.Codes);
        StringColumnBuilder.EncodeDictionary(_page, ChunkKind.SpanServices, 0, _services.Texts, _services.Codes);
        WriteResources();
        _attributes.WriteTo(_page, groups: true);
        if (_more.Count > 0)
        {
            _page.BitChunk(ChunkKind.MorePresence, 0, _hasMore.Span);
            _more.Encode(_page, ChunkKind.More, 0);
        }

        int length = _page.Finish(rows, min, max, output);
        Clear();
        return length;
    }

    /// <summary>Ids as a span's sender writes them: the first digit first.</summary>
    private ReadOnlySpan<byte> BigEndian(ReadOnlySpan<ulong> ids)
    {
        _bytes.Clear();
        int length = checked(ids.Length * sizeof(ulong));
        var bytes  = _bytes.GetSpan(length).Slice(0, length);
        for (int i = 0; i < ids.Length; i++) BinaryPrimitives.WriteUInt64BigEndian(bytes.Slice(i * sizeof(ulong)), ids[i]);
        _bytes.Advance(length);
        return _bytes.Written;
    }

    /// <summary>The dictionary of the resources has each as a map of its own, so that a reader asks it like any other map.</summary>
    private void WriteResources()
    {
        _page.Meta.Clear();
        _page.StreamA.Clear();
        _page.StreamB.Clear();
        _bytes.Clear();

        _page.Meta.WriteVarUInt((uint)_resources.Count);
        for (int i = 0; i < _resources.Count; i++)
        {
            int before = _bytes.Length;
            WriteResource(i, _bytes);
            _page.StreamA.WriteVarUInt((uint)(_bytes.Length - before));
        }
        _page.StreamA.Write(_bytes.Written);
        ColumnCodec.EncodeCodes(_resourceCodes.Span, _page.Meta, _page.StreamB);
        _page.Chunk(ChunkKind.Resources, 0, ChunkEncoding.StringDictionary, _resourceCodes.Count,
                    _page.Meta.Written, _page.StreamA.Written, _page.StreamB.Written);
    }

    /// <summary>Empties the builder: the spans of a page that is not to be written are forgotten.</summary>
    public void Clear()
    {
        _traceIds.Clear();
        _traceStarts.Clear();
        _traceRows.Clear();
        _starts.Clear();
        _durations.Clear();
        _ids.Clear();
        _parents.Clear();
        _outside.Clear();
        _kinds.Clear();
        _statuses.Clear();
        _http.Clear();
        _names.Clear();
        _services.Clear();
        _resources.Clear();
        _resourcePairs.Clear();
        _resourceCodes.Clear();
        _codeOf.Clear();
        _last = null;
        _parentIds.Clear();
        _attributes.Clear();
        _more.Clear();
        _hasMore.Clear();
        AttributeBytes = 0;
    }

    public void Dispose()
    {
        _page.Dispose();
        _attributes.Dispose();
        _apart.Dispose();
        _traceIds.Dispose();
        _traceStarts.Dispose();
        _traceRows.Dispose();
        _starts.Dispose();
        _durations.Dispose();
        _ids.Dispose();
        _parents.Dispose();
        _outside.Dispose();
        _kinds.Dispose();
        _statuses.Dispose();
        _http.Dispose();
        _names.Dispose();
        _services.Dispose();
        _resources.Dispose();
        _resourcePairs.Dispose();
        _resourceCodes.Dispose();
        _parentIds.Dispose();
        _more.Dispose();
        _hasMore.Dispose();
        _scaled.Dispose();
        _bytes.Dispose();
    }
}

/// <summary>
/// The distinct texts of one column of a page, and the number of one a row, however few rows repeat:
/// a question about a name or a service is then answered once a distinct text.
/// </summary>
internal sealed class TextTable : IDisposable
{
    private readonly ByteStringSet _texts = new();
    private readonly Pooled<int>   _codes = new();
    private readonly PooledBytes   _utf8  = new();

    // Spans hold their name and service as strings shared through a pool, so most rows repeat a
    // string by reference, and that is cheaper to know again than its bytes.
    private readonly Dictionary<string, int> _codeOf = new(ReferenceEqualityComparer.Instance);

    public ByteStringSet     Texts => _texts;
    public ReadOnlySpan<int> Codes => _codes.Span;

    public void Add(string text) => _codes.Add(CodeOf(text));

    public void Add(ReadOnlySpan<byte> utf8) => _codes.Add(CodeOf(utf8));

    /// <summary>The number of a text, which is one of the distinct from here on, with no row that has it.</summary>
    public int CodeOf(ReadOnlySpan<byte> utf8) => _texts.GetOrAdd(utf8);

    public int CodeOf(string text)
    {
        if (!_codeOf.TryGetValue(text, out int code))
        {
            _utf8.Clear();
            _utf8.Advance(Encoding.UTF8.GetBytes(text, _utf8.GetSpan(Encoding.UTF8.GetMaxByteCount(text.Length))));
            code = _texts.GetOrAdd(_utf8.Written);
            _codeOf.Add(text, code);
        }
        return code;
    }

    public void Clear()
    {
        _texts.Clear();
        _codes.Clear();
        _codeOf.Clear();
    }

    public void Dispose()
    {
        _texts.Dispose();
        _codes.Dispose();
        _utf8.Dispose();
    }
}
