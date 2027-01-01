using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Ameto.Columnar;
using Ameto.Core;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;

namespace Ameto.Tracing.Storage;

// ── The reads ─────────────────────────────────────────────────────────────────
//
// Each takes a view of all there is at one moment (TakeView) and reads it with no lock held: the spans in
// memory as they are, those of the files off their columns. None of them waits for anything but the disk,
// so none is asynchronous inside. The door is passed by the public method and left by it.
//
// WHAT CANNOT BE READ is said by every read that has a word for it. What is known of already is asked for
// BEFORE the view is taken (_unreadable): a file that opens after all is listed first and only then no longer
// missing, so a read either has it or says that it lacks it. What a read meets itself it gives to the store,
// which remembers it and says whether to ask again can help (SpanSegmentStore.Met).

public sealed partial class TraceStorageEngine
{
    /// <summary>How many spans a read hands over between two looks at its caller's token.</summary>
    internal const int CancelStride = 256;

    /// <summary>
    /// Test seam: a read has taken its view and is about to read it, with the name of its method. Blocking in it
    /// holds a read where ingest and flushes must be able to go on.
    /// </summary>
    internal Action<string>? _aggregatePassForTest;

    // ── A trace by its id ─────────────────────────────────────────────────────

    public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default) =>
        GetTraceAsync(traceId, new TraceReadReport(), int.MaxValue, ct);

    /// <summary>
    /// <see cref="ITraceProvider.GetTraceAsync(TraceId, TraceReadReport, int, CancellationToken)"/>. A file that could not
    /// be read is said only when it may have held spans of the trace: what else is damaged is nothing to it.
    /// </summary>
    public IAsyncEnumerable<SpanRecord> GetTraceAsync(
        TraceId traceId, TraceReadReport report, int maxSpans, CancellationToken ct = default) =>
        GetTrace(traceId, report, maxSpans, SpanMorePart.None, ct);

    /// <inheritdoc/>
    public IAsyncEnumerable<SpanRecord> GetTraceWithBriefsAsync(
        TraceId traceId, TraceReadReport report, int maxSpans, CancellationToken ct = default) =>
        GetTrace(traceId, report, maxSpans, SpanMorePart.Brief, ct);

    private IAsyncEnumerable<SpanRecord> GetTrace(TraceId traceId, TraceReadReport report, int maxSpans, SpanMorePart more, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSpans, 1);
        return GetTraceIterator(traceId, report, maxSpans, more, ct);
    }

    private async IAsyncEnumerable<SpanRecord> GetTraceIterator(
        TraceId traceId, TraceReadReport report, int maxSpans, SpanMorePart more, [EnumeratorCancellation] CancellationToken ct)
    {
        _beforeTraceReadForTest?.Invoke();
        if (!TryEnterEngine())
        {
            // Shut down: an empty trace, not an ObjectDisposedException — and not a trace of no spans either.
            report.Missed(TraceReadGaps.Retry);
            yield break;
        }
        SpanRecord[] spans;
        try     { spans = ReadTrace(traceId, new EarliestSpans(maxSpans, more: more), report, ct); }
        finally { ExitEngine(); }

        for (int i = 0; i < spans.Length; i++)
        {
            if ((i + 1) % CancelStride == 0) ct.ThrowIfCancellationRequested();
            yield return spans[i];
        }
        await Task.CompletedTask.ConfigureAwait(false);   // an iterator whose every step completes at once
    }

    /// <inheritdoc/>
    public Task<SpanRecord?> GetSpanAsync(TraceId traceId, SpanId spanId, TraceReadReport report, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (ct.IsCancellationRequested) return Task.FromCanceled<SpanRecord?>(ct);
        if (spanId.IsEmpty) return Task.FromResult<SpanRecord?>(null);
        _beforeTraceReadForTest?.Invoke();
        if (!TryEnterEngine())
        {
            report.Missed(TraceReadGaps.Retry);
            return Task.FromResult<SpanRecord?>(null);
        }
        try { return Task.FromResult(ReadTrace(traceId, new EarliestSpans(1, only: spanId, SpanMorePart.Whole), report, ct) is [var span, ..] ? span : null); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<SpanRecord?>(ct);
        }
        finally { ExitEngine(); }
    }

    /// <summary>The spans of one trace, those that <paramref name="found"/> takes, in the order of their starts and each once: the first copy met is the one kept.</summary>
    private SpanRecord[] ReadTrace(TraceId id, EarliestSpans found, TraceReadReport report, CancellationToken ct)
    {
        var lost = _unreadable.Capture();
        if (!_store.Loaded.IsCompleted) report.Missed(TraceReadGaps.Retry);

        UnflushedRuns unflushed;
        SegmentList   list;
        _lock.EnterReadLock();
        try
        {
            unflushed = new UnflushedRuns(_flushing, _live);
            list      = _store.Hold();
        }
        finally { _lock.ExitReadLock(); }

        try
        {
            using (var places = new Pooled<int>())
            {
                Offer(unflushed.Hot, places);
                Offer(unflushed.Flushing, places);
            }

            var read = SpanReadSession.Rent();
            try
            {
                TracePages.ReadTrace(id, list.Files, found, read, _pools,
                    (file, fault) => report.Missed(_store.Met(file, fault) ? TraceReadGaps.Unreadable : TraceReadGaps.Retry), ct);
            }
            finally { SpanReadSession.Return(read); }
        }
        finally { list.LetGo(); }

        if (found.Cut) report.Missed(TraceReadGaps.Limit);
        var spans = found.Take();

        // Spans that are lost may be of this trace when they are of its time; and of a trace with no spans
        // the time is not known.
        long first = long.MinValue, last = long.MaxValue;
        if (spans.Length > 0)
        {
            first = last = spans[0].StartTimeUnixNano;
            foreach (var span in spans) last = Math.Max(last, EndOf(span));
        }
        if (lost.Overlaps(first, last)) report.Missed(TraceReadGaps.Unreadable);
        return spans;

        void Offer(SpanTierView tier, Pooled<int> places)
        {
            tier.Find(id, places);
            foreach (int at in places.Span)
            {
                ref readonly var span = ref tier.Spans[at];
                if (found.Takes(span.SpanId, span.StartTimeUnixNano, span.DurationNanos)) found.Add(tier.Spans.Rows.RecordOf(in span, more: found.More));
            }
        }
    }

    /// <summary>When a span ended; its start when its duration is negative or runs past the last nanosecond there is.</summary>
    internal static long EndOf(SpanRecord s) => EndOf(s.StartTimeUnixNano, s.DurationNanos);

    internal static long EndOf(long start, long duration) =>
        duration > 0 && start <= long.MaxValue - duration ? start + duration : start;

    // ── The search ────────────────────────────────────────────────────────────

    /// <summary>
    /// <see cref="ITraceProvider.SearchSpansAsync"/>: a scan (<see cref="ScanSpansAsync"/>) for spans that have all of
    /// what is asked for, and no more than <paramref name="limit"/> of them.
    /// </summary>
    public async IAsyncEnumerable<SpanRecord> SearchSpansAsync(
        DateTimeOffset?   from             = null,
        DateTimeOffset?   to               = null,
        string?           serviceName      = null,
        string?           spanName         = null,
        SpanStatusCode?   status           = null,
        long?             minDurationNanos = null,
        long?             maxDurationNanos = null,
        short?            httpStatusCode   = null,
        int               limit            = 200,
        IReadOnlyList<AttrHint>? attrHints = null,
        bool              rootOnly         = false,
        SpanScanFloor?    scanFloor        = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (limit < 1 || !TryEnterEngine()) yield break;
        List<SpanRecord> spans;
        try
        {
            SpanPredicate asked = TruePredicate.Instance;
            if (rootOnly)                            Ask(new RootSpanPredicate(true));
            if (status is { } st)                    Ask(new StatusPredicate(TraceQLOp.Eq, st));
            if (httpStatusCode is { } code)          Ask(new HttpStatusCodePredicate(TraceQLOp.Eq, code));
            if (minDurationNanos is { } shortest)    Ask(new DurationPredicate(TraceQLOp.Gte, shortest));
            if (maxDurationNanos is { } longest)     Ask(new DurationPredicate(TraceQLOp.Lte, longest));
            if (serviceName is not null)             Ask(new ServicePredicate(TraceQLOp.Eq, serviceName));
            if (spanName is not null)                Ask(new NameHasPredicate(spanName));

            var floor = scanFloor ?? new SpanScanFloor();
            spans = ScanSpansCore(new SpanScan
            {
                FromNano  = from is { } f ? SpanScan.NanosOf(f) : long.MinValue,
                ToNano    = to   is { } t ? SpanScan.NanosOf(t) : long.MaxValue,
                Predicate = asked,
                Limit     = limit,
                Budget    = int.MaxValue,
            }, floor, ct);

            // A scan hands over an instant whole; a search, no more than it was asked for.
            if (spans.Count > limit)
            {
                floor.StoppedAbove(spans[limit].StartTimeUnixNano);
                floor.Counted(floor.Examined, limit, floor.Passed);
                spans.RemoveRange(limit, spans.Count - limit);
            }

            void Ask(SpanPredicate also) => asked = asked is TruePredicate ? also : new AndPredicate(asked, also);
        }
        finally { ExitEngine(); }

        for (int i = 0; i < spans.Count; i++)
        {
            if ((i + 1) % CancelStride == 0) ct.ThrowIfCancellationRequested();
            yield return spans[i];
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>The name has this text in it, in any case: what a search asks, and TraceQL has no words for.</summary>
    private sealed class NameHasPredicate(string part) : SpanPredicate
    {
        public override bool? Evaluate(SpanRecord span) => span.Name.Contains(part, StringComparison.OrdinalIgnoreCase);

        public override SpanAttributeKeys? AttributesRead => SpanAttributeKeys.None;
    }

    // ── The list of traces ────────────────────────────────────────────────────

    /// <inheritdoc/>
    public Task<TraceListPage> GetTraceListAsync(
        DateTimeOffset   from,
        DateTimeOffset   to,
        string?          serviceName,
        string?          spanName,
        SpanStatusCode?  status,
        long?            minDurationNanos,
        long?            maxDurationNanos,
        int              limit,
        HttpStatusRange?  httpStatus = null,
        CancellationToken soon       = default,
        CancellationToken ct         = default)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<TraceListPage>(ct);
        // An empty page, not a half-read one: nothing was left out, there is no storage left to ask.
        if (!TryEnterEngine()) return Task.FromResult(new TraceListPage([], false, long.MinValue, long.MinValue));
        try
        {
            _beforeTraceListScan?.Invoke(ct);
            _traceListSoonForTest?.Invoke(soon);
            var ask = new TraceListAsk(SpanScan.NanosOf(from), SpanScan.NanosOf(to), serviceName, spanName, status,
                                       minDurationNanos, maxDurationNanos, limit, httpStatus);
            return Task.FromResult(ReadTraceList(ask, soon, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<TraceListPage>(ct);
        }
        finally { ExitEngine(); }
    }

    /// <inheritdoc/>
    public Task<TraceCount> CountTracesAsync(
        TraceListFilter filter, DateTimeOffset from, DateTimeOffset to, CancellationToken soon = default, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<TraceCount>(ct);
        // A closed engine counts nothing, and says so: its zero is not a quiet window's.
        if (!TryEnterEngine()) return Task.FromResult(new TraceCount(0, Unreadable: true));
        try
        {
            _beforeTraceListScan?.Invoke(ct);
            bool isLoading = !_store.Loaded.IsCompleted;
            var  ask       = new TraceListAsk(SpanScan.NanosOf(from), SpanScan.NanosOf(to), filter.Service, filter.Name, filter.Status,
                                              filter.MinDurationNanos, filter.MaxDurationNanos, Limit: 1, filter.HttpStatus);
            var count = WalkTraces(ask, nameof(CountTracesAsync), list => list.Count(soon, ct), out bool lacksSome, ct);
            return Task.FromResult(count with { AskAgain = count.AskAgain || isLoading, Unreadable = count.Unreadable || lacksSome });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<TraceCount>(ct);
        }
        finally { ExitEngine(); }
    }

    private TraceListPage ReadTraceList(in TraceListAsk ask, CancellationToken soon, CancellationToken ct)
    {
        var page = WalkTraces(ask, nameof(GetTraceListAsync), list => list.Read(soon, ct), out bool lacksSome, ct);
        return lacksSome ? page with { Unreadable = true } : page;
    }

    /// <summary>Walks the traces of the store as it is now, those that no file has yet among them.</summary>
    /// <param name="lacksSome">What the files have of these could not all be read: some are not whole, or are two.</param>
    private T WalkTraces<T>(in TraceListAsk ask, string reading, Func<TraceListRead, T> walk, out bool lacksSome, CancellationToken ct)
    {
        var lost = _unreadable.Capture();
        using var view = TakeView();
        _aggregatePassForTest?.Invoke(reading);

        var read = SpanReadSession.Rent();
        UnflushedSpans unflushed;
        try     { unflushed = UnflushedOf(view, read, ct); }
        finally { SpanReadSession.Return(read); }

        lacksSome = unflushed.LacksSome;
        using var list = new TraceListRead(ask, view.Files, unflushed.Traces, _pools, _store.Met, lost);
        return walk(list);
    }

    /// <summary>The spans of a view that no file has yet, with what the files have of their traces.</summary>
    private UnflushedSpans UnflushedOf(in StoreView view, SpanReadSession read, CancellationToken ct)
    {
        var unflushed = new UnflushedSpans(view.Runs.Traces);
        unflushed.Add(view.Runs.Flushing.Spans);
        unflushed.Add(view.Runs.Hot.Spans);
        unflushed.Join(view.List.Older, view.Files, read, _pools, Met, ct);
        return unflushed;
    }

    // ── How many traces there were ────────────────────────────────────────────

    /// <inheritdoc/>
    public Task<TraceVolume> GetTraceVolumeAsync(DateTimeOffset from, DateTimeOffset to, int buckets, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<TraceVolume>(ct);
        if (!TryEnterEngine()) return Task.FromResult(new TraceVolume());
        try { return Task.FromResult(ReadVolume(SpanScan.NanosOf(from), SpanScan.NanosOf(to), buckets, ct)); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<TraceVolume>(ct);
        }
        finally { ExitEngine(); }
    }

    private TraceVolume ReadVolume(long from, long to, int columns, CancellationToken ct)
    {
        using var view = TakeView();
        _aggregatePassForTest?.Invoke(nameof(GetTraceVolumeAsync));

        var volume     = new VolumeColumns(from, to, columns);
        using var grid = new TraceGrid();
        var read       = SpanReadSession.Rent();
        try
        {
            WindowRead.AddTraces(view.Files, from, to, grid, read, Met, ct);
            // These take back from the grid what the files have counted of their traces: before it is added.
            UnflushedOf(view, read, ct).CountInto(grid, volume);
        }
        finally { SpanReadSession.Return(read); }
        volume.Add(grid);
        return volume.ToVolume();
    }

    /// <summary>For a read that has no word for what it lacks: it is remembered, and logged once.</summary>
    private void Met(SpanSegment file, Exception fault) => _store.Met(file, fault);

    // ── The services of a window ──────────────────────────────────────────────

    /// <inheritdoc/>
    public Task<TraceStatsRead> GetWindowStatsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<TraceStatsRead>(ct);
        long first = SpanScan.NanosOf(from), last = SpanScan.NanosOf(to);
        // A closed engine reads nothing, and says so: its zeros are not a quiet window's.
        if (!TryEnterEngine()) return Task.FromResult(new TraceStatsRead([], first, last, 0, Unreadable: true));
        try { return Task.FromResult(ReadWindowStats(first, last, ct)); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<TraceStatsRead>(ct);
        }
        finally { ExitEngine(); }
    }

    private TraceStatsRead ReadWindowStats(long from, long to, CancellationToken ct)
    {
        bool lost = !_store.Loaded.IsCompleted || _unreadable.Overlaps(from, to);
        using var view    = TakeView();
        using var figures = new SpanFigures();
        _aggregatePassForTest?.Invoke(nameof(GetWindowStatsAsync));

        var read = SpanReadSession.Rent();
        try
        {
            WindowRead.AddFigures(view.Files, from, to, withCalls: false, figures, read,
                (file, fault) => { _store.Met(file, fault); lost = true; }, ct);
        }
        finally { SpanReadSession.Return(read); }
        UnflushedSpans.AddFigures(view.Runs.Flushing.Spans, from, to, figures);
        UnflushedSpans.AddFigures(view.Runs.Hot.Spans,      from, to, figures);

        var services = new ServiceFigures(figures, withCalls: false);
        var rows     = new List<ServiceSegmentStats>(services.Count);
        for (int i = 0; i < services.Count; i++) rows.Add(StatsOf(services.NameOf(i), services.Own(i)));
        return new TraceStatsRead(rows, from, to, OutsideAtMost: 0, Unreadable: lost);
    }

    /// <summary><see cref="GetWindowStatsAsync"/>'s services alone.</summary>
    public async Task<IReadOnlyList<ServiceSegmentStats>> GetAggregateStatsAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
        (await GetWindowStatsAsync(from, to, ct).ConfigureAwait(false)).Services;

    private static ServiceSegmentStats StatsOf(string service, in SpanFigure figure)
    {
        var buckets = new uint[HistogramBuckets.Count];
        CountsOf(figure, buckets);
        return new ServiceSegmentStats
        {
            ServiceName      = service,
            SpanCount        = Clamped(figure.Count),
            ErrorCount       = Clamped(figure.Errors),
            MinDurationNanos = figure.Shortest,
            MaxDurationNanos = figure.Longest,
            Buckets          = buckets,
            DurationSumNanos = figure.Total,
        };
    }

    // ── Which service calls which ─────────────────────────────────────────────

    /// <inheritdoc/>
    public Task<ServiceGraphDto> GetServiceGraphAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<ServiceGraphDto>(ct);
        if (!TryEnterEngine()) return Task.FromResult(new ServiceGraphDto());
        try { return Task.FromResult(ReadServiceGraph(SpanScan.NanosOf(from), SpanScan.NanosOf(to), ct)); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<ServiceGraphDto>(ct);
        }
        finally { ExitEngine(); }
    }

    /// <summary>
    /// A call is a span whose parent is one of another service, and is counted when IT started in the window,
    /// whenever its parent did. The services shown are those that call or are called.
    /// </summary>
    private ServiceGraphDto ReadServiceGraph(long from, long to, CancellationToken ct)
    {
        using var view    = TakeView();
        using var figures = new SpanFigures();
        _aggregatePassForTest?.Invoke(nameof(GetServiceGraphAsync));

        var read = SpanReadSession.Rent();
        try
        {
            WindowRead.AddFigures(view.Files, from, to, withCalls: true, figures, read, Met, ct);
            UnflushedSpans.AddFigures(view.Runs.Flushing.Spans, from, to, figures);
            UnflushedSpans.AddFigures(view.Runs.Hot.Spans,      from, to, figures);
            UnflushedOf(view, read, ct).AddCalls(view.Runs.Flushing.Spans, view.Runs.Hot.Spans, from, to, figures, view.Files, read, _pools, Met, ct);
        }
        finally { SpanReadSession.Return(read); }

        var services = new ServiceFigures(figures, withCalls: true);
        var edges    = new List<ServiceEdgeDto>();
        var shown    = new HashSet<int>();
        foreach (var ((caller, called), calls) in services.Calls)
        {
            shown.Add(caller);
            shown.Add(called);
            edges.Add(new ServiceEdgeDto
            {
                From       = services.NameOf(caller),
                To         = services.NameOf(called),
                CallCount  = Clamped(calls.Figure.Count),
                ErrorCount = Clamped(calls.Figure.Errors),
                ErrorRate  = calls.Figure.Errors / (double)calls.Figure.Count,
                P95Ms      = P95Of(calls.Figure),
            });
        }

        var nodes = new List<ServiceNodeDto>(shown.Count);
        foreach (int service in shown)
        {
            ref readonly var own = ref services.Own(service);
            nodes.Add(new ServiceNodeDto
            {
                ServiceName = services.NameOf(service),
                SpanCount   = Clamped(own.Count),
                ErrorRate   = own.Count == 0 ? 0 : own.Errors / (double)own.Count,
                P95Ms       = P95Of(own),
            });
        }
        return new ServiceGraphDto { Nodes = [.. nodes], Edges = [.. edges] };
    }

    /// <summary>
    /// Figures by service without regard to case: spans that spell one service in two ways are one row, under the
    /// ordinal-least of the spellings that what is counted here has, and a call between the two is none. So a name
    /// says nothing of how the spans lie in files: these bring spellings nothing in the window has.
    /// </summary>
    private sealed class ServiceFigures
    {
        /// <summary>A figure in a place of its own: it is a large struct.</summary>
        public sealed class Holder { public SpanFigure Figure; }

        private readonly List<string> _names = [];
        private readonly List<Holder> _own   = [];

        /// <param name="withCalls">Without them the calls of a file or a page, which come with its figures, are left out.</param>
        public ServiceFigures(SpanFigures figures, bool withCalls)
        {
            var met = new bool[figures.ServiceCount];
            for (int i = 0; i < figures.Count; i++)
            {
                var (from, to) = figures.Between(i);
                if (from == to || withCalls) met[from] = met[to] = true;
            }

            var places = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var place  = new int[figures.ServiceCount];
            for (int i = 0; i < place.Length; i++)
            {
                if (!met[i]) continue;
                string name = Encoding.UTF8.GetString(figures.ServiceAt(i));
                if (!places.TryGetValue(name, out place[i]))
                {
                    places.Add(name, place[i] = _names.Count);
                    _names.Add(name);
                    _own.Add(new Holder());
                }
                else if (string.CompareOrdinal(name, _names[place[i]]) < 0) _names[place[i]] = name;
            }

            for (int i = 0; i < figures.Count; i++)
            {
                ref var figure = ref figures[i];
                var (from, to) = figures.Between(i);
                if (from == to) _own[place[from]].Figure.Add(figure);
                else if (withCalls && place[from] != place[to])
                {
                    ref var calls = ref CollectionsMarshal.GetValueRefOrAddDefault(Calls, (place[from], place[to]), out _);
                    (calls ??= new Holder()).Figure.Add(figure);
                }
            }
        }

        public int Count => _names.Count;

        public string NameOf(int service) => _names[service];

        /// <summary>The figures of the service's own spans; of none when it only calls.</summary>
        public ref readonly SpanFigure Own(int service) => ref _own[service].Figure;

        public Dictionary<(int Caller, int Called), Holder> Calls { get; } = [];
    }

    private static uint Clamped(long count) => (uint)Math.Min(count, uint.MaxValue);

    private static void CountsOf(in SpanFigure figure, Span<uint> buckets)
    {
        ReadOnlySpan<long> durations = figure.Durations;
        for (int i = 0; i < buckets.Length; i++) buckets[i] = Clamped(durations[i]);
    }

    private static double P95Of(in SpanFigure figure)
    {
        Span<uint> buckets = stackalloc uint[HistogramBuckets.Count];
        CountsOf(figure, buckets);
        return HistogramBuckets.Percentile(buckets, 0.95, figure.Shortest, figure.Longest);
    }

    // ── The store as a whole ──────────────────────────────────────────────────

    /// <inheritdoc/>
    public TraceStoreStats GetStoreStats()
    {
        if (!TryEnterEngine()) return new TraceStoreStats();
        try
        {
            using var view = TakeView();
            long spans = 0, bytes = 0;
            var  starts   = new TimeRange();
            var  services = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var  read     = SpanReadSession.Rent();
            try
            {
                foreach (var file in view.Files)
                {
                    spans += file.Facts.Spans;
                    bytes += file.FileBytes;
                    starts.Cover(file.Facts.Starts);
                    try { services.UnionWith(file.ServicesOf(read)); }
                    catch (Exception fault) when (SpanSegment.IsReadFault(fault)) { Met(file, fault); }
                }
            }
            finally { SpanReadSession.Return(read); }

            int unflushed = view.Runs.Flushing.Count + view.Runs.Hot.Count;
            return new TraceStoreStats
            {
                Spans           = spans + unflushed,
                HotSpans        = unflushed,
                Segments        = view.Files.Length,
                FileBytes       = bytes,
                Services        = services,
                OldestStartNano = starts.IsEmpty ? null : starts.From,
                NewestStartNano = starts.IsEmpty ? null : starts.To,
            };
        }
        finally { ExitEngine(); }
    }
}
