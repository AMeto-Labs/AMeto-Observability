using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Ameto.Columnar;
using Ameto.Core;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// Reads one page of spans, as <see cref="SpanPageBuilder"/> writes it: the traces the page has and
/// the rows of each, and every value of a span as a column of the whole page.
///
/// <para>A column is unpacked when it is first asked for, whole, and is then a span of values by
/// row; a caller that asks for two columns pays for two. What a column says is checked where it is
/// unpacked (a row count that does not add up, a parent outside its trace), so a damaged page is an
/// <see cref="InvalidDataException"/> and never a wrong span.</para>
/// </summary>
internal sealed class SpanPage : ColumnPage
{
    private const ulong SpanKinds =
        1UL << (int)ChunkKind.PropertyGroup | 1UL << (int)ChunkKind.GroupedColumns |
        1UL << (int)ChunkKind.TraceTable    | 1UL << (int)ChunkKind.TraceRows      | 1UL << (int)ChunkKind.TraceStarts    |
        1UL << (int)ChunkKind.StartOffsets  | 1UL << (int)ChunkKind.Durations      | 1UL << (int)ChunkKind.RowIds         |
        1UL << (int)ChunkKind.Parents       | 1UL << (int)ChunkKind.OutsideParents | 1UL << (int)ChunkKind.Kinds          |
        1UL << (int)ChunkKind.Statuses      | 1UL << (int)ChunkKind.HttpStatuses   | 1UL << (int)ChunkKind.Names          |
        1UL << (int)ChunkKind.SpanServices  | 1UL << (int)ChunkKind.Resources      | 1UL << (int)ChunkKind.TimeUnit       |
        1UL << (int)ChunkKind.MorePresence  | 1UL << (int)ChunkKind.More;

    /// <summary>
    /// The kinds kept for what a span may have besides its columns. Two of them are read here; a build that stores
    /// something else writes chunks of the others, and one that does not know them reads the spans without.
    /// </summary>
    private const ulong MoreOfASpan = ulong.MaxValue << 48;

    /// <summary>The columns of text a filter asks by number; see <see cref="ColumnPage.OwnTexts"/>.</summary>
    public const int NameText = -1, ServiceText = -2, ResourceText = -3;

    private readonly PooledBytes  _bytes  = new();
    private readonly Pooled<long> _scaled = new();

    private readonly Pooled<TraceId> _traceIds = new();
    private readonly Pooled<int>     _firstRow = new();   // of each trace, and one past the last row
    private readonly Pooled<long>    _starts = new(), _durations = new(), _http = new();
    private readonly Pooled<ulong>   _ids = new(), _parentIds = new();
    private readonly Pooled<int>     _parents = new(), _kinds = new(), _statuses = new();
    private readonly Strings         _names = new(), _services = new(), _resources = new(), _more = new();
    private readonly Flags           _hasMore = new();
    private long _timeUnit;
    private bool _haveTraceIds, _haveRows, _haveStarts, _haveDurations, _haveHttp, _haveIds, _haveParents, _haveParentIds, _haveKinds, _haveStatuses;

    // The names and services handed out as strings, one a distinct text of the open page.
    private string?[] _nameStrings = [], _serviceStrings = [];

    public SpanPage() : base(SpanKinds, MoreOfASpan) => OwnTexts = [_names, _services, _resources];

    protected override void Forget()
    {
        base.Forget();
        _timeUnit = 0;
        _haveTraceIds = _haveRows = _haveStarts = _haveDurations = _haveHttp = _haveIds = _haveParents = _haveParentIds = _haveKinds = _haveStatuses = false;
        _names.Loaded = _services.Loaded = _resources.Loaded = _more.Loaded = _hasMore.Loaded = false;
        Array.Clear(_nameStrings);
        Array.Clear(_serviceStrings);
    }

    public override void Release()
    {
        base.Release();
        _bytes.Dispose();
        _scaled.Dispose();
        _traceIds.Dispose();
        _firstRow.Dispose();
        _starts.Dispose();
        _durations.Dispose();
        _http.Dispose();
        _ids.Dispose();
        _parentIds.Dispose();
        _parents.Dispose();
        _kinds.Dispose();
        _statuses.Dispose();
        _names.Dispose();
        _services.Dispose();
        _resources.Dispose();
        _more.Dispose();
        _hasMore.Dispose();
        _nameStrings = _serviceStrings = [];
    }

    // ── Traces ───────────────────────────────────────────────────────

    /// <summary>The traces of the page, in the order their rows lie. A trace is here once, though other pages may have more of it.</summary>
    public ReadOnlySpan<TraceId> TraceIds
    {
        get
        {
            if (!_haveTraceIds)
            {
                int traces = CountOf(ChunkKind.TraceTable);
                LoadFixed(ChunkKind.TraceTable, traces, 16, _bytes);
                BigEndian(_bytes.Written, MemoryMarshal.Cast<TraceId, ulong>(_traceIds.Resize(traces)));
                _haveTraceIds = true;
            }
            return _traceIds.Span;
        }
    }

    /// <summary>The first row of each trace, and after the last the count of rows: trace <c>t</c> has the rows from <c>[t]</c> up to <c>[t + 1]</c>.</summary>
    public ReadOnlySpan<int> FirstRows
    {
        get
        {
            if (!_haveRows)
            {
                int traces = TraceIds.Length;
                LoadInts(ChunkKind.TraceRows, traces, _scaled);
                var first = _firstRow.Resize(traces + 1);
                long row = 0;
                for (int t = 0; t < traces; t++)
                {
                    first[t] = (int)row;
                    long rows = _scaled[t];
                    if (rows <= 0 || rows > RowCount - row) throw new InvalidDataException("The traces of a page do not have the rows it says it holds.");
                    row += rows;
                }
                first[traces] = (int)row;
                if (row != RowCount) throw new InvalidDataException("The traces of a page have fewer rows than it says it holds.");
                _haveRows = true;
            }
            return _firstRow.Span;
        }
    }

    /// <summary>The place of a trace in <see cref="TraceIds"/>, or -1.</summary>
    public int FindTrace(TraceId id) => TraceIds.IndexOf(id);

    // ── Columns by row ────────────────────────────────────────────────────

    private long TimeUnit()
    {
        if (_timeUnit == 0)
        {
            long unit = 1;
            if (CountOf(ChunkKind.TimeUnit) > 0)
            {
                LoadInts(ChunkKind.TimeUnit, 1, _scaled);
                unit = _scaled[0];
                if (unit <= 0) throw new InvalidDataException($"A page's time unit is {unit} ns.");
            }
            _timeUnit = unit;
        }
        return _timeUnit;
    }

    /// <summary>When each span started, in Unix nanoseconds.</summary>
    public ReadOnlySpan<long> Starts
    {
        get
        {
            if (!_haveStarts)
            {
                long unit  = TimeUnit();
                var  first = FirstRows;
                LoadInts(ChunkKind.StartOffsets, RowCount, _starts);
                LoadInts(ChunkKind.TraceStarts, first.Length - 1, _scaled);
                var starts = _starts.Span;
                for (int t = 0; t < first.Length - 1; t++)
                {
                    long trace = _scaled[t];
                    foreach (ref long start in starts[first[t]..first[t + 1]]) start = unchecked((trace + start) * unit);
                }
                _haveStarts = true;
            }
            return _starts.Span;
        }
    }

    /// <summary>How long each span lasted, in nanoseconds.</summary>
    public ReadOnlySpan<long> Durations
    {
        get
        {
            if (!_haveDurations)
            {
                long unit = TimeUnit();
                LoadInts(ChunkKind.Durations, RowCount, _durations);
                if (unit != 1) foreach (ref long duration in _durations.Span) duration = unchecked(duration * unit);
                _haveDurations = true;
            }
            return _durations.Span;
        }
    }

    /// <summary>Each span's own id, as <see cref="SpanId.RawValue"/> has it.</summary>
    public ReadOnlySpan<ulong> Ids
    {
        get
        {
            if (!_haveIds)
            {
                LoadFixed(ChunkKind.RowIds, RowCount, sizeof(ulong), _bytes);
                BigEndian(_bytes.Written, _ids.Resize(RowCount));
                _haveIds = true;
            }
            return _ids.Span;
        }
    }

    /// <summary>
    /// Where each span's parent is, as <see cref="ChunkKind.Parents"/> has it: 0, it is a root; 1, the
    /// parent is not in the page; else <see cref="ParentRow"/> says which row it is.
    /// </summary>
    public ReadOnlySpan<int> Parents
    {
        get
        {
            if (!_haveParents)
            {
                var first = FirstRows;
                LoadCodes(ChunkKind.Parents, RowCount, limit: 2 + 2 * RowCount, _parents);
                var parents = _parents.Span;
                int outside = 0;
                for (int t = 0; t < first.Length - 1; t++)
                    for (int r = first[t]; r < first[t + 1]; r++)
                    {
                        if (parents[r] == 1) outside++;
                        else if (parents[r] > 1 && ParentRow(r, parents[r]) is int at && (at < first[t] || at >= first[t + 1]))
                            throw new InvalidDataException("A page places the parent of a span outside its trace.");
                    }
                if (outside != CountOf(ChunkKind.OutsideParents)) throw new InvalidDataException("A page does not name the parents it says are not in it.");
                _haveParents = true;
            }
            return _parents.Span;
        }
    }

    /// <summary>The row the parent of the span in <paramref name="row"/> is in, for a <paramref name="parent"/> above 1 of <see cref="Parents"/>.</summary>
    public static int ParentRow(int row, int parent)
    {
        int zigzag = parent - 2;
        return row - ((zigzag >> 1) ^ -(zigzag & 1));
    }

    /// <summary>Each span's parent, as <see cref="SpanId.RawValue"/> has it; 0 for a root.</summary>
    public ReadOnlySpan<ulong> ParentIds
    {
        get
        {
            if (!_haveParentIds)
            {
                var ids     = Ids;
                var parents = Parents;
                int outside = CountOf(ChunkKind.OutsideParents);
                if (outside > 0) LoadFixed(ChunkKind.OutsideParents, outside, sizeof(ulong), _bytes);
                var into = _parentIds.Resize(RowCount);
                int next = 0;
                for (int r = 0; r < into.Length; r++)
                    into[r] = parents[r] switch
                    {
                        0 => 0,
                        1 => BinaryPrimitives.ReadUInt64BigEndian(_bytes.Written.Slice(next++ * sizeof(ulong))),
                        _ => ids[ParentRow(r, parents[r])],
                    };
                _haveParentIds = true;
            }
            return _parentIds.Span;
        }
    }

    /// <summary>Each span's <see cref="SpanKind"/>, as a number.</summary>
    public ReadOnlySpan<int> Kinds => Small(ChunkKind.Kinds, _kinds, ref _haveKinds);

    /// <summary>Each span's <see cref="SpanStatusCode"/>, as a number.</summary>
    public ReadOnlySpan<int> Statuses => Small(ChunkKind.Statuses, _statuses, ref _haveStatuses);

    private ReadOnlySpan<int> Small(ChunkKind kind, Pooled<int> into, ref bool have)
    {
        if (!have)
        {
            LoadCodes(kind, RowCount, limit: byte.MaxValue + 1, into);
            have = true;
        }
        return into.Span;
    }

    /// <summary>The HTTP status each span was given; 0 for one that has none.</summary>
    public ReadOnlySpan<long> HttpStatuses
    {
        get
        {
            if (!_haveHttp)
            {
                LoadInts(ChunkKind.HttpStatuses, RowCount, _http);
                _haveHttp = true;
            }
            return _http.Span;
        }
    }

    /// <summary>Unpacks one of the page's own columns of text; its slots are then read by its number.</summary>
    public int Unpacked(int text)
    {
        var (kind, into) = text switch
        {
            NameText     => (ChunkKind.Names, _names),
            ServiceText  => (ChunkKind.SpanServices, _services),
            ResourceText => (ChunkKind.Resources, _resources),
            _            => throw new ArgumentOutOfRangeException(nameof(text)),
        };
        if (!into.Loaded) LoadStrings(kind, RowCount, into);
        return text;
    }

    /// <summary>Which slot of a column of text (<see cref="Unpacked"/>) each row is at.</summary>
    public ReadOnlySpan<int> SlotsOf(int text)
    {
        var column = OwnTexts[~Unpacked(text)];
        if (!column.Dictionary) throw new InvalidDataException("A page of spans keeps its names, services and resources as the distinct ones.");
        return column.Codes.Span;
    }

    /// <summary>The name at <paramref name="slot"/> of <see cref="NameText"/>: the instance <paramref name="pools"/> shares, when it has the text.</summary>
    public string NameAt(int slot, SpanStringPools? pools) => StringAt(_names, NameText, slot, ref _nameStrings, pools?.Names);

    /// <summary>The service at <paramref name="slot"/> of <see cref="ServiceText"/>, as <see cref="NameAt"/> gives a name.</summary>
    public string ServiceAt(int slot, SpanStringPools? pools) => StringAt(_services, ServiceText, slot, ref _serviceStrings, pools?.Services);

    private string StringAt(Strings column, int text, int slot, ref string?[] made, StringInternPool? shared)
    {
        Unpacked(text);
        if (made.Length < column.Slots) made = new string?[column.Slots];
        return made[slot] ??= Make(column.Slot(slot), shared);

        // Looked up in the pool, never put into it: it is the hot tier's, and a read of old spans
        // must not fill it with their names.
        static string Make(ReadOnlySpan<byte> utf8, StringInternPool? shared) =>
            utf8.IsEmpty ? string.Empty
            : shared is not null && shared.TryGet(utf8, out string? canonical, out _) ? canonical
            : Encoding.UTF8.GetString(utf8);
    }

    // ── Attributes ──────────────────────────────────────────────────────

    /// <summary>
    /// The map of the resource at <paramref name="slot"/> of <see cref="ResourceText"/>, as memory of
    /// the page: good while it is open.
    /// </summary>
    public ReadOnlyMemory<byte> Resource(int slot)
    {
        Unpacked(ResourceText);
        return _resources.SlotMemory(slot);
    }

    /// <summary>
    /// Appends the span's whole attribute map to <paramref name="dst"/>, the pairs of its resource
    /// first: the bytes it was stored with. Nothing for a span that had none. Returns how many of
    /// the bytes behind the map's header are the resource's.
    /// </summary>
    public int WriteAttributes(int row, PooledBytes dst)
    {
        Unpacked(ResourceText);
        var resource = _resources.Get(row);
        int pairs = 0;
        if (!MsgPackCanon.TryReadMapHeader(resource, ref pairs, out int count)) throw new InvalidDataException("A resource of a page is not a map.");
        WriteProperties(row, count, resource.Slice(pairs), dst);
        return resource.Length - pairs;
    }

    /// <summary>
    /// What the span has besides its attributes (<see cref="SpanMore"/>), byte for byte as it was stored; empty when it has nothing. Good
    /// while the page is open.
    /// </summary>
    public ReadOnlySpan<byte> More(int row) => MoreMemory(row).Span;

    /// <inheritdoc cref="More"/>
    public ReadOnlyMemory<byte> MoreMemory(int row) =>
        TryLoadFlags(ChunkKind.MorePresence, _hasMore) && _hasMore.Get(row) ? MoreAt(MoreSlotOf(row)) : default;

    /// <summary>The rows that have something besides their attributes, a bit a row; empty when none of the page has.</summary>
    public ReadOnlySpan<ulong> RowsWithMore => TryLoadFlags(ChunkKind.MorePresence, _hasMore) ? _hasMore.Words.Span : default;

    /// <summary>How many different ones there are, or one for each row that has it when the page does not tell them apart.</summary>
    public int MoreSlots => Mores().Slots;

    /// <summary>Which of them a row of <see cref="RowsWithMore"/> has.</summary>
    public int MoreSlotOf(int row) => Mores().SlotOf(_hasMore.Rank(row));

    public ReadOnlyMemory<byte> MoreAt(int slot) => Mores().SlotMemory(slot);

    private Strings Mores()
    {
        if (!_more.Loaded) LoadStrings(ChunkKind.More, _hasMore.SetCount, _more);
        return _more;
    }

    // ── Whole spans ─────────────────────────────────────────────────────

    /// <summary>The span in <paramref name="row"/>, one of the rows of <paramref name="trace"/>, as a record of its own.</summary>
    /// <param name="attributes">Without them the record says it has none: for a caller that does not look at them.</param>
    /// <param name="maps">Of this page, for a caller that looks at a few of the attributes.</param>
    /// <param name="more">How much of what it has besides them (<see cref="SpanRecord.MoreBytes"/>). None is not unpacked.</param>
    public SpanRecord ReadSpan(int row, int trace, SpanStringPools? pools, bool attributes = true, NarrowMaps? maps = null, SpanMorePart more = SpanMorePart.None)
    {
        ReadOnlyMemory<byte> map = default;
        int resource = 0;
        if (attributes)
        {
            _bytes.Clear();
            resource = maps?.Write(row, _bytes) ?? WriteAttributes(row, _bytes);
            if (_bytes.Length > 0) map = _bytes.Written.ToArray();
        }
        return new SpanRecord
        {
            TraceId           = TraceIds[trace],
            SpanId            = new SpanId(Ids[row]),
            ParentSpanId      = new SpanId(ParentIds[row]),
            StartTimeUnixNano = Starts[row],
            DurationNanos     = Durations[row],
            Name              = NameAt(SlotsOf(NameText)[row], pools),
            ServiceName       = ServiceAt(SlotsOf(ServiceText)[row], pools),
            Kind              = (SpanKind)Kinds[row],
            Status            = (SpanStatusCode)Statuses[row],
            HttpStatusCode    = (short)HttpStatuses[row],
            AttributesBytes   = map,
            ResourceBytes     = resource,
            MoreBytes         = more == SpanMorePart.None ? default : SpanMore.Copy(More(row), more),
        };
    }

    /// <summary>Adds the span in <paramref name="row"/> to spans in memory.</summary>
    public void CopyTo(SpanRows spans, int row, int trace, SpanStringPools? pools)
    {
        var span = new SpanHeader
        {
            TraceId           = TraceIds[trace],
            SpanId            = new SpanId(Ids[row]),
            ParentSpanId      = new SpanId(ParentIds[row]),
            StartTimeUnixNano = Starts[row],
            DurationNanos     = Durations[row],
            Kind              = (SpanKind)Kinds[row],
            Status            = (SpanStatusCode)Statuses[row],
            HttpStatusCode    = (short)HttpStatuses[row],
        };
        string name = NameAt(SlotsOf(NameText)[row], pools), service = ServiceAt(SlotsOf(ServiceText)[row], pools);

        // After all else: the columns above are read by way of the same bytes.
        _bytes.Clear();
        int shared   = WriteAttributes(row, _bytes);
        var more     = More(row);
        var resource = spans.MakeRoom(service, isServicePooled: true, _bytes.Written, shared, more);
        spans.Add(in span, name, isNamePooled: true, resource, _bytes.Written, more);
    }

    /// <summary>
    /// Fills <paramref name="draft"/> in as the span in <paramref name="row"/>, its map in <paramref name="map"/>:
    /// for a question only a span can be asked. Both are the caller's, for one row after another.
    /// </summary>
    /// <param name="more">Whether it is to say what the span has besides its attributes (<see cref="SpanRecord.MoreBytes"/>), which is unpacked then.</param>
    public void Redraft(SpanRecord draft, int row, int trace, PooledBytes map, SpanStringPools? pools, NarrowMaps? maps, bool more = false)
    {
        map.Clear();
        if (maps is null) WriteAttributes(row, map);
        else maps.Write(row, map);
        draft.Redraft(TraceIds[trace], new SpanId(Ids[row]), new SpanId(ParentIds[row]), Starts[row], Durations[row],
                      NameAt(SlotsOf(NameText)[row], pools), ServiceAt(SlotsOf(ServiceText)[row], pools),
                      (SpanKind)Kinds[row], (SpanStatusCode)Statuses[row], (short)HttpStatuses[row], map.WrittenMemory, more ? MoreMemory(row) : default);
    }

    private static void BigEndian(ReadOnlySpan<byte> bytes, Span<ulong> into)
    {
        for (int i = 0; i < into.Length; i++) into[i] = BinaryPrimitives.ReadUInt64BigEndian(bytes.Slice(i * sizeof(ulong)));
    }
}
