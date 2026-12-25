using System.Runtime.CompilerServices;

namespace Ameto.Tracing.TraceQL;

/// <summary>
/// ONE TRACEQL QUERY READ PAGE AFTER PAGE, EACH TRACE ONCE (Д5): the pages of
/// <see cref="TraceQLExecutor.ExecuteAsync(ITraceProvider, SpanPredicate, long, long, int, CancellationToken)"/> joined
/// into a list with no trace on it twice and every row a row of the whole trace.
///
/// <para><b>What a page alone cannot do.</b> A page's scan reads down to a floor, and a trace has matching spans on both
/// sides of it: its row told of the spans above — a part of its span count, no error when the error lay below — and
/// the next page met the rest and made a second row of the same trace.</para>
///
/// <para><b>The row is of every matching span of the trace in the query's window</b>, read by the trace's id
/// (<see cref="ITraceProvider.ReadTracesAsync"/>) however far below the floor they lie. <b>Its place is the start of
/// the earliest of them.</b> A row whose place is above the page's floor is on this page; one whose place is at the
/// floor or below waits for the page that reads down past it — where the trace is met again, at the latest by the
/// span at its place. So the order — by place, the newest first — holds across the pages as it does within one.
/// Rows that wait are kept, up to <see cref="MaxDeferred"/>, to save reading them again; one that was not kept is.</para>
///
/// <para><b>A trace handed over is remembered, by its id, and is not read again.</b> A row of the whole trace is met
/// by no page below it; one that is not whole is — of a trace over the read's limit, of a file that opened again, of a
/// span that came in between two pages — and must not come twice, nor be read again on every page that meets it.</para>
///
/// <para><b>Not whole is said on the row</b> (<see cref="TraceRowDto.Partial"/>): a file of the trace that did not open
/// or is damaged, or more spans than the read may give. What the SCAN could not read is said of the page, as before.</para>
///
/// <para>For one caller at a time, and one query: it holds the query's evaluator.</para>
/// </summary>
public sealed class TraceQLPager
{
    /// <summary>
    /// The most rows kept for a later page: as many traces as may be under way at one moment of the window — each met
    /// at its last span, due at its first — before some are read twice. A row is about half a kilobyte.
    /// </summary>
    internal const int MaxDeferred = 5_000;

    /// <summary>
    /// The fewest spans a page's scan may select, however few traces are asked for: a page of one trace that scanned ten
    /// spans at a time would take a hundred scans to get past a trace of a thousand.
    /// </summary>
    internal const int MinScanSpans = 2_000;

    /// <summary>
    /// The most spans a page goes through for its traces in segments the trace-id index does not answer for — a store
    /// without one, a producer of 64-bit ids, all of whose traces share one key: a fifth of a second. Its rows then
    /// say they may be of more (<see cref="TraceReadGaps.Limit"/>); the spans nearest below the page are read first,
    /// and a trace's lie, as a rule, among them.
    /// </summary>
    internal const int MaxReadRows = 1_000_000;

    private readonly ITraceProvider         _provider;
    private readonly SpanPredicateEvaluator _evaluator;
    private readonly long _fromNano;
    private readonly long _toNano;
    private readonly Dictionary<TraceId, TraceRowDto> _deferred = [];
    private readonly HashSet<TraceId>                 _given    = [];

    // Traces met and not settled, their rows a later page's: each with the top of the page that met it first.
    private readonly Dictionary<TraceId, long> _unsettled = [];
    private bool _missedAbove;   // a scan so far did not hand over all it passed
    private long _cursor;

    /// <param name="fromNano">The window's bottom, a span's start in nanoseconds, inclusive.</param>
    /// <param name="toNano">The window's top, inclusive.</param>
    /// <param name="matches">The budget the query's matches are timed against, over all its pages; null — one of the pager's own.</param>
    public TraceQLPager(ITraceProvider provider, SpanPredicate predicate, long fromNano, long toNano,
                        TraceQLMatchBudget? matches = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(predicate);
        _provider  = provider;
        _evaluator = matches is null ? new SpanPredicateEvaluator(predicate) : new SpanPredicateEvaluator(predicate, matches);
        _fromNano  = fromNano;
        _toNano    = toNano;
        _cursor    = toNano;
    }

    /// <summary>The top of what the next page reads, inclusive: every trace placed above it has been handed over.</summary>
    public long CursorNano => _cursor;

    /// <summary>The window is read out: there is no next page.</summary>
    public bool AtEnd { get; private set; }

    /// <summary>The rows gone through so far by the reads by id, whosever they were.</summary>
    internal long RowsRead { get; private set; }

    /// <summary>
    /// The last page got further down the window. False only when it was stopped (<see cref="SpanScanLimits.Stop"/>)
    /// before it settled anything: asked again, the pager starts from the same place.
    /// </summary>
    public bool Moved { get; private set; } = true;

    /// <summary>
    /// The next page: the rows of the traces placed between its floor and the last page's, the newest first.
    ///
    /// <para><paramref name="limit"/> is how many traces the page reads whole — not how many rows it gives. Fewer come
    /// when their places are below its floor, and none is no end: ask again until <see cref="AtEnd"/>. More come when
    /// rows that waited are due, or when more traces than the limit begin in one nanosecond: an instant is not split,
    /// as the scan does not split one.</para>
    ///
    /// <para>Its <see cref="TraceQueryPage.InstantCut"/> says that more spans begin in the nanosecond at its floor than
    /// a scan keeps, and some traces of it are on no page; the pager goes on below it.</para>
    /// </summary>
    /// <exception cref="TraceQLException">The query's matches ran past their clock or their budget.</exception>
    public async Task<TraceQueryPage> NextAsync(int limit, SpanScanLimits limits, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        if (AtEnd) return new TraceQueryPage([], long.MinValue);
        long top = _cursor;

        // Asked before the scan: a store still loading may hold more of every trace than is there to be read yet.
        bool loading = _provider.Availability == Ameto.Core.QueryAvailability.Loading;

        // ── What the scan meets ──
        // Ten selected spans a trace of headroom: see ExecuteAsync for what that holds in memory.
        var floor   = new SpanScanFloor();
        var scanned = new List<SpanRecord>();
        var met     = new Dictionary<TraceId, long>();   // the earliest start met of each trace: its place is there or below
        await foreach (var s in _provider.ScanSpansAsync(new SpanScan
                       {
                           FromNano  = _fromNano,
                           ToNano    = _cursor,
                           Predicate = _evaluator.Predicate,
                           Limit     = (int)Math.Clamp(limit * 10L, MinScanSpans, int.MaxValue),
                           Budget    = limits.Budget > 0 ? limits.Budget : SpanScan.DefaultBudget,
                           Stop      = limits.Stop,
                           Evaluator = _evaluator,
                       }, floor, ct).ConfigureAwait(false))
        {
            scanned.Add(s);
            if (!met.TryGetValue(s.TraceId, out long earliest) || s.StartTimeUnixNano < earliest)
                met[s.TraceId] = s.StartTimeUnixNano;
        }

        // ── Which traces to read whole ──
        // Past a cut instant the next page asks strictly below it: what the scan kept of it is all there will be.
        bool cut       = floor.InstantCut;
        long floorNano = cut ? floor.StopFloorNano - 1 : floor.StopFloorNano;
        var  cause     = floor.StopCause;

        var read = new List<(long Met, TraceId Id)>(met.Count);
        foreach (var (id, at) in met)
            if (!_deferred.ContainsKey(id) && !_given.Contains(id)) read.Add((at, id));
        read.Sort(static (a, b) => NewestFirst(a.Met, a.Id, b.Met, b.Id));
        int keep = limit;
        while (keep < read.Count && read[keep].Met == read[limit - 1].Met) keep++;   // an instant is not split
        if (keep < read.Count)
        {
            // The rest is the next page's: none of it is placed above where it was met.
            (floorNano, cause, cut) = (read[keep].Met, SpanScanStop.Limit, false);
            for (int i = keep; i < read.Count; i++) _unsettled.TryAdd(read[i].Id, top);
            read.RemoveRange(keep, read.Count - keep);
        }

        // ── The rows ──
        var report = new TraceReadReport();
        if (loading) report.Missed(TraceReadGaps.Retry);
        var folds  = new Dictionary<TraceId, TraceFold>(read.Count);
        foreach (var (_, id) in read) folds.Add(id, new TraceFold());

        if (_cursor == _toNano && floor.FloorNano == long.MinValue && !floor.Unreadable)
        {
            // One scan read the whole window, and nothing of it was missing: it holds every matching span there is.
            foreach (var s in scanned)
                if (folds.TryGetValue(s.TraceId, out var fold)) fold.Add(s);
        }
        else if (read.Count > 0)
        {
            await ReadWholeAsync(folds, ReadTop(read, top), scanned, report, limits.Stop, ct).ConfigureAwait(false);
            if (report.Stopped)
            {
                // A part of a trace is no row, and no place: everything above the highest of them is settled, they are not.
                (floorNano, cause, cut) = (read[0].Met, SpanScanStop.Time, false);
                folds.Clear();
                foreach (var (_, id) in read) _unsettled.TryAdd(id, top);
            }
        }
        RowsRead     += report.RowsRead;
        _missedAbove |= loading || floor.InstantCut || floor.Unreadable || floor.RetryAboveNano is not null;

        var rows = new List<(TraceId Id, TraceRowDto Row)>(folds.Count);
        foreach (var (id, row) in _deferred)
            if (row.PlaceNano > floorNano) rows.Add((id, row));
        foreach (var (id, _) in rows) _deferred.Remove(id);
        foreach (var (id, fold) in folds)
        {
            var row = fold.ToRow(report.GapsOf(id));
            if (row.PlaceNano > floorNano)          rows.Add((id, row));
            else if (_deferred.Count < MaxDeferred) _deferred.Add(id, row);
            else { _unsettled.TryAdd(id, top); continue; }
            _unsettled.Remove(id);
        }
        rows.Sort(static (a, b) => NewestFirst(a.Row.PlaceNano, a.Id, b.Row.PlaceNano, b.Id));
        foreach (var (id, _) in rows) _given.Add(id);

        AtEnd = floorNano < _fromNano || floorNano == long.MinValue;
        Moved = AtEnd || floorNano < _cursor;
        if (!AtEnd) _cursor = Math.Min(_cursor, floorNano);

        long stopNano = cut ? floorNano + 1 : floorNano;
        return new TraceQueryPage(rows.ConvertAll(static r => r.Row), Math.Max(stopNano, floor.FloorNano), floor.Unreadable)
        {
            StoppedBy           = stopNano >= floor.FloorNano ? cause : floor.StoppedBy,
            StopFloorNano       = stopNano,
            StopCause           = cause,
            RetryAboveNano      = floor.RetryAboveNano,
            UnreadableAboveNano = floor.UnreadableAboveNano,
            SpansExamined       = floor.Examined,
            InstantCut          = cut,
        };
    }

    /// <summary>
    /// The rows that wait, for a caller that will ask for no more pages: each of a whole trace, placed below every row
    /// handed over, the newest first — with others perhaps between them that no page has met. The pager keeps none.
    /// </summary>
    public List<TraceRowDto> TakeWaiting()
    {
        var waiting = new List<(TraceId Id, TraceRowDto Row)>(_deferred.Count);
        foreach (var (id, row) in _deferred) waiting.Add((id, row));
        waiting.Sort(static (a, b) => NewestFirst(a.Row.PlaceNano, a.Id, b.Row.PlaceNano, b.Id));
        _deferred.Clear();
        return waiting.ConvertAll(static w => w.Row);
    }

    /// <summary>
    /// How high in the window the traces can have spans: no higher than the page, whose scans passed everything above it
    /// and met none of theirs, or than the page that met one first and left it — but anywhere, once a scan has passed
    /// something it did not hand over. Read from the window's top each time, a page deep in it would go again through
    /// all that is above, and in a store without an index spend its rows (<see cref="MaxReadRows"/>) before it came to
    /// its own traces.
    /// </summary>
    private long ReadTop(List<(long Met, TraceId Id)> read, long top)
    {
        if (_missedAbove) return _toNano;
        foreach (var (_, id) in read)
            if (_unsettled.TryGetValue(id, out long first) && first > top) top = first;
        return top;
    }

    /// <summary>
    /// Every matching span of the traces, from <paramref name="top"/> to the window's bottom — those the scan met among
    /// them. One the scan met and this read did not is folded in too: between the two a file can go (a merge,
    /// retention), and a span that was read is not taken back.
    /// </summary>
    private async Task ReadWholeAsync(Dictionary<TraceId, TraceFold> folds, long top, List<SpanRecord> scanned, TraceReadReport report,
                                      CancellationToken stop, CancellationToken ct)
    {
        var missing = new Dictionary<(TraceId, ulong), SpanRecord>(scanned.Count);
        foreach (var s in scanned)
            if (!s.SpanId.IsEmpty && folds.ContainsKey(s.TraceId)) missing.TryAdd((s.TraceId, s.SpanId.RawValue), s);

        await foreach (var s in _provider.ReadTracesAsync(new TraceRead
                       {
                           TraceIds  = folds.Keys,
                           FromNano  = _fromNano,
                           ToNano    = top,
                           Predicate = _evaluator.Predicate,
                           MaxRows   = MaxReadRows,
                           Stop      = stop,
                           Evaluator = _evaluator,
                           RowAttributesOnly = true,
                       }, report, ct).ConfigureAwait(false))
        {
            if (!folds.TryGetValue(s.TraceId, out var fold)) continue;
            fold.Add(s);
            if (!s.SpanId.IsEmpty) missing.Remove((s.TraceId, s.SpanId.RawValue));
        }
        if (report.Stopped) return;

        // A span with no id cannot be told from another: those the scan met count only for a trace the read gave nothing of.
        HashSet<TraceId>? unread = null;
        foreach (var (id, fold) in folds)
            if (fold.Count == 0) (unread ??= []).Add(id);
        foreach (var s in missing.Values) folds[s.TraceId].Add(s);
        if (unread is null) return;
        foreach (var s in scanned)
            if (s.SpanId.IsEmpty && unread.Contains(s.TraceId)) folds[s.TraceId].Add(s);
    }

    /// <summary>The list's order: the newest place first, and of one place the higher id — so that which rows share a page is not luck.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int NewestFirst(long a, TraceId idA, long b, TraceId idB) =>
        a != b ? b.CompareTo(a) : idB.CompareTo(idA);
}

/// <summary>
/// A trace's row as its spans come, in any order, none of them kept but the one the row shows: the earliest without a
/// parent, or — none matched — the earliest.
/// </summary>
internal sealed class TraceFold
{
    private SpanRecord? _shown;
    private bool        _ofRoot;
    private bool        _hasError;
    private long        _place = long.MaxValue;

    // Each service with the start of its newest span: a row lists them the newest first, as a page read newest first met
    // them. A trace crosses a handful, so a list is searched; one that crosses many gets an index of the list.
    private readonly List<(string Name, long Newest)> _services = new(2);
    private Dictionary<string, int>? _serviceAt;

    /// <summary>The spans added.</summary>
    public int Count { get; private set; }

    public void Add(SpanRecord s)
    {
        Count++;
        long start = s.StartTimeUnixNano;
        if (start < _place) _place = start;
        if (s.Status == SpanStatusCode.Error) _hasError = true;

        bool root = s.ParentSpanId.IsEmpty;
        if (_shown is null || (root && !_ofRoot) || (root == _ofRoot && IsEarlier(s, _shown)))
            (_shown, _ofRoot) = (s, root);

        int at = ServiceAt(s.ServiceName);
        if (at < 0) AddService(s.ServiceName, start);
        else if (start > _services[at].Newest) _services[at] = (_services[at].Name, start);
    }

    /// <summary>By start, and by id at one start: which span a row shows must not depend on the order they were read in.</summary>
    private static bool IsEarlier(SpanRecord a, SpanRecord b) =>
        a.StartTimeUnixNano != b.StartTimeUnixNano
            ? a.StartTimeUnixNano < b.StartTimeUnixNano
            : a.SpanId.RawValue < b.SpanId.RawValue;

    private int ServiceAt(string name)
    {
        if (_serviceAt is not null) return _serviceAt.GetValueOrDefault(name, -1);
        for (int i = 0; i < _services.Count; i++)
            if (string.Equals(_services[i].Name, name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    private void AddService(string name, long start)
    {
        _services.Add((name, start));
        if (_serviceAt is not null) { _serviceAt.Add(name, _services.Count - 1); return; }
        if (_services.Count <= 16) return;
        _serviceAt = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _services.Count; i++) _serviceAt.Add(_services[i].Name, i);
    }

    /// <summary>The row, at least one span having been added.</summary>
    public TraceRowDto ToRow(TraceReadGaps gaps)
    {
        _services.Sort(static (a, b) =>
            a.Newest != b.Newest ? b.Newest.CompareTo(a.Newest) : string.CompareOrdinal(a.Name, b.Name));
        var names = new string[_services.Count];
        for (int i = 0; i < names.Length; i++) names[i] = _services[i].Name;
        return TraceQLExecutor.RowOf(_shown!, _ofRoot, _hasError, names, Count, _place, TraceReadReport.CodeOf(gaps));
    }
}
