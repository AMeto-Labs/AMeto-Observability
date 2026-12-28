using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Ameto.Columnar;
using Ameto.Core;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// Reads one block of outlines, as <see cref="OutlineBlock"/> writes it: those of up to
/// <see cref="OutlineBlock.MostTraces"/> of the traces that a file has only a part of. These are the
/// traces another file had begun when it was written, and those with more spans than a page holds.
///
/// <para>A page's rows make the row of a trace in the list when they are all of the trace. Of a trace
/// that is cut they are not, and no page can know it; the file written LAST with a part of it does,
/// and keeps the outline of the whole. Which file each was made for it says too (<see cref="Generations"/>):
/// merged files have older ones beside newer ones.</para>
///
/// <para>A FILE MAY HAVE A HUNDRED THOUSAND OF THEM, and a read wants a few. So what is asked of all
/// is asked of the columns, each unpacked when it is first looked at, and an outline is made
/// (<see cref="Outline"/>) of a row somebody wants.</para>
/// </summary>
internal sealed class OutlinePage : ColumnPage
{
    // PART OF THE FORMAT. The last start and the root's are kept as the time since the first start.
    internal const int Ids = 0, RootIds = 1, Spans = 2, FailedFlags = 3, Firsts = 4, SinceFirst = 5, FirstServices = 6,
                       RootedFlags = 7, RootsSinceFirst = 8, Durations = 9, Statuses = 10, Http = 11, Names = 12, RootServices = 13,
                       Methods = 14, Paths = 15, ServiceCounts = 16, ServiceCodes = 17, Services = 18, MadeFor = 19, Lacking = 20;

    private const int ColumnCount = 21;

    // Room for the values of each column, made when one is first asked for, and which of them has the open block's.
    private readonly Pooled<long>?[] _numbers = new Pooled<long>?[ColumnCount];
    private readonly Pooled<int>?[]  _codes   = new Pooled<int>?[ColumnCount];
    private readonly Strings?[]      _texts   = new Strings?[ColumnCount];
    private readonly string?[]?[]    _made    = new string?[]?[ColumnCount];     // one string a distinct text of the block
    private uint _have;

    private readonly PooledBytes     _bytes        = new(0);
    private readonly Pooled<TraceId> _traceIds     = new();
    private readonly Pooled<ulong>   _rootIds      = new();
    private readonly Pooled<long>    _rowStarts    = new(), _lastStarts = new();
    private readonly Pooled<int>     _firstService = new();                       // of each trace among all, and one past the last
    private bool _haveRowStarts, _haveLastStarts, _haveServices;

    public OutlinePage() : base(1UL << (int)ChunkKind.TableColumn) { }

    protected override void Forget()
    {
        base.Forget();
        _have = 0;
        _haveRowStarts = _haveLastStarts = _haveServices = false;
        foreach (var made in _made) if (made is not null) Array.Clear(made);
    }

    public override void Release()
    {
        base.Release();
        _bytes.Dispose();
        _traceIds.Dispose();
        _rootIds.Dispose();
        _rowStarts.Dispose();
        _lastStarts.Dispose();
        _firstService.Dispose();
        for (int i = 0; i < ColumnCount; i++)
        {
            _numbers[i]?.Dispose();
            _codes[i]?.Dispose();
            _texts[i]?.Dispose();
            _made[i] = null;
        }
        _have = 0;
        _haveRowStarts = _haveLastStarts = _haveServices = false;
    }

    private bool Has(int column) => (_have >> column & 1) != 0;

    private ReadOnlySpan<long> Numbers(int column)
    {
        var values = _numbers[column] ??= new Pooled<long>();
        if (!Has(column))
        {
            LoadInts(column, RowCount, values);
            _have |= 1U << column;
        }
        return values.Span;
    }

    private ReadOnlySpan<int> Codes(int column, int count, int limit)
    {
        var values = _codes[column] ??= new Pooled<int>();
        if (!Has(column))
        {
            LoadCodes(column, count, limit, values);
            _have |= 1U << column;
        }
        return values.Span;
    }

    private Strings Texts(int column, int count)
    {
        var values = _texts[column] ??= new Strings();
        if (!Has(column))
        {
            LoadStrings(column, count, values);
            _have |= 1U << column;
        }
        return values;
    }

    private void LoadIds(int column, int width, Span<ulong> into)
    {
        LoadFixed(column, RowCount, width, _bytes);
        for (int i = 0; i < into.Length; i++) into[i] = BinaryPrimitives.ReadUInt64BigEndian(_bytes.Written.Slice(i * sizeof(ulong)));
        _have |= 1U << column;
    }

    /// <summary>The text of a trace in <paramref name="column"/>.</summary>
    private string Text(int column, int trace, StringInternPool? shared) => TextAt(column, Texts(column, RowCount).SlotOf(trace), shared);

    private string TextAt(int column, int slot, StringInternPool? shared)
    {
        var texts = _texts[column]!;
        var made  = _made[column];
        if (made is null || made.Length < texts.Slots) _made[column] = made = new string?[texts.Slots];
        return made[slot] ??= Make(texts.Slot(slot), shared);

        // Looked up in the pool, never put into it: it is the hot tier's.
        static string Make(ReadOnlySpan<byte> utf8, StringInternPool? shared) =>
            utf8.IsEmpty ? string.Empty
            : shared is not null && shared.TryGet(utf8, out string? canonical, out _) ? canonical
            : Encoding.UTF8.GetString(utf8);
    }

    // ── Columns, a value for each trace ─────────────────────────────────────

    public ReadOnlySpan<TraceId> TraceIds
    {
        get
        {
            if (!Has(Ids)) LoadIds(Ids, 16, MemoryMarshal.Cast<TraceId, ulong>(_traceIds.Resize(RowCount)));
            return _traceIds.Span;
        }
    }

    public ReadOnlySpan<long> SpanCounts => Numbers(Spans);

    /// <summary>Which file the outline of each trace was made for (<see cref="TraceOutline.Generation"/>).</summary>
    public ReadOnlySpan<long> Generations => Numbers(MadeFor);

    /// <summary>What each of them may lack: a number of <see cref="OutlineLacks"/>.</summary>
    public ReadOnlySpan<int> Lacks => Codes(Lacking, RowCount, (int)OutlineLacks.WhatCameLater + 1);

    public ReadOnlySpan<int> Failed => Codes(FailedFlags, RowCount, 2);

    public ReadOnlySpan<int> Rooted => Codes(RootedFlags, RowCount, 2);

    /// <summary>When the first span of each trace started.</summary>
    public ReadOnlySpan<long> FirstStarts => Numbers(Firsts);

    /// <summary>When the last span of each trace started.</summary>
    public ReadOnlySpan<long> LastStarts => SinceTheFirst(SinceFirst, _lastStarts, ref _haveLastStarts);

    /// <summary>Where each trace has its row in the list: at its root's start, or at the first span's when no root is known.</summary>
    public ReadOnlySpan<long> RowStarts => SinceTheFirst(RootsSinceFirst, _rowStarts, ref _haveRowStarts);

    private ReadOnlySpan<long> SinceTheFirst(int column, Pooled<long> into, ref bool have)
    {
        if (!have)
        {
            var first = FirstStarts;
            var since = Numbers(column);
            var times = into.Resize(first.Length);
            for (int i = 0; i < times.Length; i++) times[i] = unchecked(first[i] + since[i]);
            have = true;
        }
        return into.Span;
    }

    public ReadOnlySpan<long> RootDurations => Numbers(Durations);

    public ReadOnlySpan<int> RootStatuses => Codes(Statuses, RowCount, byte.MaxValue + 1);

    public ReadOnlySpan<long> RootHttpStatuses => Numbers(Http);

    public string RootName(int trace, SpanStringPools? pools) => Text(Names, trace, pools?.Names);

    // ── The services of a trace ─────────────────────────────────────────────

    /// <summary>The distinct services of the traces of the block.</summary>
    public int ServiceCount => Texts(Services, CountOf(Services)).Slots;

    /// <summary>The name of one of them. To be asked when their count has been.</summary>
    public string ServiceAt(int service, SpanStringPools? pools) => TextAt(Services, service, pools?.Services);

    /// <summary>The services of a trace, each a number under <see cref="ServiceCount"/>.</summary>
    public ReadOnlySpan<int> ServicesOf(int trace)
    {
        var codes = Codes(ServiceCodes, CountOf(ServiceCodes), ServiceCount);
        if (!_haveServices)
        {
            var  counts = Numbers(ServiceCounts);
            var  first  = _firstService.Resize(counts.Length + 1);
            long next   = 0;
            for (int i = 0; i < counts.Length; i++)
            {
                first[i] = (int)next;
                if (counts[i] < 0 || counts[i] > codes.Length - next) throw new InvalidDataException("The traces of a block have more services than it lists.");
                next += counts[i];
            }
            first[^1] = (int)next;
            _haveServices = true;
        }
        return codes[_firstService[trace].._firstService[trace + 1]];
    }

    // ── A whole outline ──────────────────────────────────────────────────

    /// <summary>The outline of a trace, as an object of its own.</summary>
    public TraceOutline Outline(int trace, SpanStringPools? pools)
    {
        if (!Has(RootIds)) LoadIds(RootIds, sizeof(ulong), _rootIds.Resize(RowCount));
        var outline = new TraceOutline
        {
            Id             = TraceIds[trace],
            SpanCount      = SpanCounts[trace],
            Generation     = Generations[trace],
            Lacks          = (OutlineLacks)Lacks[trace],
            Failed         = Failed[trace] != 0,
            FirstStart     = FirstStarts[trace],
            LastStart      = LastStarts[trace],
            FirstService   = Text(FirstServices, trace, pools?.Services),
            Rooted         = Rooted[trace] != 0,
            RootId         = new SpanId(_rootIds[trace]),
            RootDuration   = RootDurations[trace],
            RootStatus     = (SpanStatusCode)RootStatuses[trace],
            RootHttpStatus = (short)RootHttpStatuses[trace],
            RootName       = RootName(trace, pools),
            RootService    = Text(RootServices, trace, pools?.Services),
            HttpMethod     = Text(Methods, trace, null),
            HttpPath       = Text(Paths, trace, null),
        };
        if (outline.Rooted) outline.RootStart = RowStarts[trace];
        foreach (int service in ServicesOf(trace)) outline.Services.Add(ServiceAt(service, pools));
        return outline;
    }
}

/// <summary>Writes blocks of outlines; <see cref="OutlinePage"/> reads them.</summary>
internal sealed class OutlineBlock : IDisposable
{
    /// <summary>The most traces a block has. It is unpacked for one of them too.</summary>
    public const int MostTraces = 1024;

    private readonly Pooled<long> _values = new();
    private readonly Pooled<int>  _codes  = new();
    private readonly PooledBytes  _bytes  = new();
    private readonly StringColumnBuilder _texts    = new();
    private readonly TextTable           _services = new();

    /// <summary>
    /// Appends <paramref name="traces"/> to <paramref name="output"/> as a block and returns its
    /// length. The times their spans started at widen <paramref name="starts"/>.
    /// </summary>
    public int Write(IReadOnlyList<TraceOutline> traces, PageAssembler table, PooledBytes output, ref TimeRange starts)
    {
        foreach (var trace in traces)
        {
            starts.Cover(trace.FirstStart);
            starts.Cover(trace.LastStart);
        }

        table.Begin();
        _bytes.Clear();
        foreach (var trace in traces) Id(trace.Id.High, trace.Id.Low);
        table.OpaqueChunk(ChunkKind.TableColumn, OutlinePage.Ids, traces.Count, _bytes.Written);
        _bytes.Clear();
        foreach (var trace in traces) Id(trace.RootId.RawValue);
        table.OpaqueChunk(ChunkKind.TableColumn, OutlinePage.RootIds, traces.Count, _bytes.Written);

        Numbers(OutlinePage.Spans, static t => t.SpanCount);
        Numbers(OutlinePage.MadeFor, static t => t.Generation, tryDelta: true);
        Codes(OutlinePage.Lacking, static t => (int)t.Lacks);
        Codes(OutlinePage.FailedFlags, static t => t.Failed ? 1 : 0);
        Numbers(OutlinePage.Firsts, static t => t.FirstStart, tryDelta: true);
        Numbers(OutlinePage.SinceFirst, static t => unchecked(t.LastStart - t.FirstStart));
        Codes(OutlinePage.RootedFlags, static t => t.Rooted ? 1 : 0);
        Numbers(OutlinePage.RootsSinceFirst, static t => t.Rooted ? unchecked(t.RootStart - t.FirstStart) : 0);
        Numbers(OutlinePage.Durations, static t => t.RootDuration);
        Codes(OutlinePage.Statuses, static t => (int)t.RootStatus);
        Numbers(OutlinePage.Http, static t => t.RootHttpStatus);
        Texts(OutlinePage.Names, static t => t.RootName);
        Texts(OutlinePage.Methods, static t => t.HttpMethod);
        Texts(OutlinePage.Paths, static t => t.HttpPath);
        Texts(OutlinePage.FirstServices, static t => t.FirstService);
        Texts(OutlinePage.RootServices, static t => t.RootService);

        Numbers(OutlinePage.ServiceCounts, static t => t.Services.Count);
        _services.Clear();
        foreach (var trace in traces)
            for (int i = 0; i < trace.Services.Count; i++) _services.Add(trace.Services[i]);
        table.CodeChunk(ChunkKind.TableColumn, OutlinePage.ServiceCodes, _services.Codes);
        var each = _codes.Resize(_services.Texts.Count);
        for (int i = 0; i < each.Length; i++) each[i] = i;
        StringColumnBuilder.EncodeDictionary(table, ChunkKind.TableColumn, OutlinePage.Services, _services.Texts, each);
        return table.Finish(traces.Count, 0, 0, output);

        void Id(params ReadOnlySpan<ulong> parts)
        {
            foreach (ulong part in parts)
            {
                BinaryPrimitives.WriteUInt64BigEndian(_bytes.GetSpan(sizeof(ulong)), part);
                _bytes.Advance(sizeof(ulong));
            }
        }

        void Numbers(int column, Func<TraceOutline, long> of, bool tryDelta = false)
        {
            var values = _values.Resize(traces.Count);
            for (int i = 0; i < values.Length; i++) values[i] = of(traces[i]);
            table.IntChunk(ChunkKind.TableColumn, column, values, tryDelta);
        }

        void Codes(int column, Func<TraceOutline, int> of)
        {
            var codes = _codes.Resize(traces.Count);
            for (int i = 0; i < codes.Length; i++) codes[i] = of(traces[i]);
            table.CodeChunk(ChunkKind.TableColumn, column, codes);
        }

        void Texts(int column, Func<TraceOutline, string> of)
        {
            _texts.Clear();
            foreach (var trace in traces)
            {
                _bytes.Clear();
                string text = of(trace);
                _bytes.Advance(Encoding.UTF8.GetBytes(text, _bytes.GetSpan(Encoding.UTF8.GetMaxByteCount(text.Length))));
                _texts.Add(_bytes.Written);
            }
            _texts.Encode(table, ChunkKind.TableColumn, column);
        }
    }

    public void Dispose()
    {
        _values.Dispose();
        _codes.Dispose();
        _bytes.Dispose();
        _texts.Dispose();
        _services.Dispose();
    }
}
