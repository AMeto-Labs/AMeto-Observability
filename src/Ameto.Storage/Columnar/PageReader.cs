using System.Buffers.Binary;
using Ameto.Columnar;

namespace Ameto.Storage.Columnar;

/// <summary>
/// Reads one page written by <see cref="PageBuilder"/>: the columns every event has. Its properties,
/// and how a page is opened, checked and unpacked, are the <see cref="ColumnPage"/>'s.
/// </summary>
internal sealed class PageReader : ColumnPage
{
    /// <summary>The chunks of a page of events, a bit each: every kind before the columns of its properties.</summary>
    private const ulong EventKinds = (1UL << (int)ChunkKind.Property) - (1UL << (int)ChunkKind.Timestamps);

    private readonly Pooled<long> _timestamps = new();
    private readonly Pooled<long> _ids        = new();
    private readonly Pooled<int>  _levels     = new();
    private bool _haveTimestamps, _haveIds, _haveLevels;

    private readonly Strings _templates  = new();
    private readonly Strings _services   = new();
    private readonly Strings _exceptions = new();
    private readonly Flags   _hasTrace = new(), _hasSpan = new(), _hasException = new();
    private readonly PooledBytes _traceIds = new(), _spanIds = new();
    private bool _haveTraceIds, _haveSpanIds;

    public PageReader() : base(EventKinds) => OwnTexts = [_services, _templates];

    protected override void Forget()
    {
        base.Forget();
        _haveTimestamps = _haveIds = _haveLevels = _haveTraceIds = _haveSpanIds = false;
        _templates.Loaded = _services.Loaded = _exceptions.Loaded = false;
        _hasTrace.Loaded = _hasSpan.Loaded = _hasException.Loaded = false;
    }

    // ── The columns every event has ──────────────────────────────────────────

    public ReadOnlySpan<long> Timestamps
    {
        get
        {
            if (!_haveTimestamps)
            {
                LoadInts(ChunkKind.Timestamps, RowCount, _timestamps);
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
                LoadInts(ChunkKind.Ids, RowCount, _ids);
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
                LoadCodes(ChunkKind.Levels, RowCount, limit: 256, _levels);
                _haveLevels = true;
            }
            return _levels.Span;
        }
    }

    public ReadOnlySpan<byte> Template(int row)
    {
        if (!_templates.Loaded) LoadStrings(ChunkKind.Templates, RowCount, _templates);
        return _templates.Get(row);
    }

    /// <summary>The service name; empty when the event has none.</summary>
    public ReadOnlySpan<byte> Service(int row)
    {
        if (!_services.Loaded) LoadStrings(ChunkKind.Services, RowCount, _services);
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
        if (!_exceptions.Loaded) LoadStrings(ChunkKind.Exceptions, _hasException.SetCount, _exceptions);
        return _exceptions.Get(_hasException.Rank(row));
    }

    /// <summary>
    /// <see cref="ExceptionPayload"/> as memory of the open page, for a reader of MessagePack,
    /// which takes no span: good until the page is closed.
    /// </summary>
    public ReadOnlyMemory<byte> ExceptionMemory(int row)
    {
        if (!TryLoadFlags(ChunkKind.ExceptionPresence, _hasException) || !_hasException.Get(row)) return default;
        if (!_exceptions.Loaded) LoadStrings(ChunkKind.Exceptions, _hasException.SetCount, _exceptions);
        return _exceptions.GetMemory(_hasException.Rank(row));
    }

    // The numbers of the two columns of text every event has: their places in OwnTexts.
    private const int ServiceTextColumn = -1, TemplateTextColumn = -2;

    /// <summary>The service names as a column of text, unpacked if they were not.</summary>
    public int ServiceText()
    {
        if (!_services.Loaded) LoadStrings(ChunkKind.Services, RowCount, _services);
        return ServiceTextColumn;
    }

    /// <summary>The message templates as a column of text, unpacked if they were not.</summary>
    public int TemplateText()
    {
        if (!_templates.Loaded) LoadStrings(ChunkKind.Templates, RowCount, _templates);
        return TemplateTextColumn;
    }

    /// <summary>Sets in <paramref name="rows"/> the bit of every row that has an exception.</summary>
    public void MarkRowsWithException(Span<ulong> rows)
    {
        RequireABitARow(rows);
        if (!TryLoadFlags(ChunkKind.ExceptionPresence, _hasException)) return;

        var has = _hasException.Words.Span;
        int whole = RowCount >> 6, rest = RowCount & 63;
        for (int i = 0; i < whole; i++) rows[i] |= has[i];
        if (rest != 0) rows[whole] |= has[whole] & ((1UL << rest) - 1);
    }

    public override void Release()
    {
        base.Release();
        _timestamps.Dispose();
        _ids.Dispose();
        _levels.Dispose();
        _templates.Dispose();
        _services.Dispose();
        _exceptions.Dispose();
        _hasTrace.Dispose();
        _hasSpan.Dispose();
        _hasException.Dispose();
        _traceIds.Dispose();
        _spanIds.Dispose();
    }
}
