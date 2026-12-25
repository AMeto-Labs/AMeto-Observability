using System.Buffers.Binary;
using System.Text;
using Ameto.Columnar;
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
    /// The most chunks a page this builder writes lists: one of each kind, and of
    /// <see cref="ChunkKind.Property"/> a column at the most each
    /// (<see cref="PropertyColumnsBuilder.MaxColumns"/>). A count read ahead of the page's checksum is
    /// held to this, so that a torn one is not taken for a page wider than pages are.
    /// </summary>
    public const int MaxChunks = (int)ChunkKind.Property - 1 + PropertyColumnsBuilder.MaxColumns;

    private readonly int  _maxRows;
    private readonly long _maxBytes;

    private readonly PageAssembler _page;

    private readonly Pooled<long> _timestamps = new();
    private readonly Pooled<long> _ids        = new();
    private readonly Pooled<int>  _levels     = new();

    private readonly StringColumnBuilder _templates     = new();
    private readonly StringColumnBuilder _services      = new();
    private readonly StringColumnBuilder _exceptions    = new();

    private readonly Pooled<byte> _hasTrace     = new();
    private readonly Pooled<byte> _hasSpan      = new();
    private readonly Pooled<byte> _hasException = new();
    private readonly PooledBytes  _traceIds     = new();
    private readonly PooledBytes  _spanIds      = new();
    private int _traces, _spans, _exceptionRows;

    private readonly PropertyColumnsBuilder _properties = new();

    private readonly PooledBytes _text   = new(256);
    private readonly Dictionary<string, int> _templateCodes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, int> _serviceCodes  = new(ReferenceEqualityComparer.Instance);

    private int  _rows;
    private long _stagedBytes;
    private long _minTimestamp, _maxTimestamp;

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
    public long RawRows   => _properties.RawRows;
    public long RawValues => _properties.RawValues;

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
        _properties.Add(properties);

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

        _properties.WriteTo(_page);

        int length = _page.Finish(_rows, _minTimestamp, _maxTimestamp, output);
        Reset();
        return length;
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
        _templates.Clear();
        _services.Clear();
        _exceptions.Clear();
        _hasTrace.Clear();
        _hasSpan.Clear();
        _hasException.Clear();
        _traceIds.Clear();
        _spanIds.Clear();
        _traces = _spans = _exceptionRows = 0;

        _properties.Clear();
        _templateCodes.Clear();
        _serviceCodes.Clear();
    }

    public void Dispose()
    {
        _page.Dispose();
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
        _properties.Dispose();
        _text.Dispose();
    }
}
