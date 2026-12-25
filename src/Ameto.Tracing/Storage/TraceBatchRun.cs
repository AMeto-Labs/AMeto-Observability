using Ameto.Tracing.TraceQL;

namespace Ameto.Tracing.Storage;

/// <summary>
/// ONE READ OF MANY TRACES AS IT RUNS (Д5): a span scan's state (<see cref="SpanScanRun"/>) — the window, the filter,
/// the draft every row is read into — with the heap of the newest spans replaced by the traces asked for. A selected
/// span of one of them is taken once, whatever its place, and handed on by the block; what stays is its id.
///
/// <para><b>What it holds</b> is an id per span taken — to know a second copy of it: a re-sent span, a WAL replay, a
/// crash that left a merge's sources beside its output — and a few numbers per trace. Both are bounded by the read's
/// limits, <see cref="TraceRead.MaxSpansPerTrace"/> and <see cref="TraceRead.MaxSpans"/>; no span is held.</para>
///
/// <para><b>Traces and keys.</b> The trace-id index knows a trace by the first half of its id
/// (<see cref="TraceIndexFile.KeyOf"/>), and a producer of 64-bit ids leaves that half zero in every one of them. So
/// what the index says is asked and counted per KEY — once for all the traces that share it — and only the rows
/// themselves are told apart by the whole id.</para>
/// </summary>
internal sealed class TraceBatchRun : SpanScanRun
{
    private readonly Dictionary<TraceId, int> _traces;
    private readonly Dictionary<ulong, int>   _keys = [];
    private readonly HashSet<(int Trace, ulong Span)> _present = [];
    private readonly TraceReadReport _report;
    private readonly int[]  _given;
    private readonly long[] _first;
    private readonly long[] _last;
    private readonly int    _maxPerTrace;
    private readonly int    _max;
    private readonly bool   _rowOnly;
    private int  _all;
    private long _rowsLeft;

    public TraceBatchRun(TraceRead read, SpanServiceScope services, TraceReadReport report, CancellationToken ct)
        : base(AsScan(read), read.Evaluator ?? new SpanPredicateEvaluator(read.Predicate), services,
               TraceQLExecutor.ExtractHints(read.Predicate), int.MaxValue, ct)
    {
        _traces = new Dictionary<TraceId, int>(read.TraceIds.Count);
        foreach (var id in read.TraceIds)
            if (_traces.TryAdd(id, _traces.Count)) _keys.TryAdd(TraceIndexFile.KeyOf(id), _keys.Count);

        Ids       = new TraceId[_traces.Count];
        KeyTraces = new TraceId[_keys.Count];
        foreach (var (id, at) in _traces) { Ids[at] = id; KeyTraces[_keys[TraceIndexFile.KeyOf(id)]] = id; }

        _report      = report;
        _maxPerTrace = read.MaxSpansPerTrace;
        _max         = read.MaxSpans;
        _rowOnly     = read.RowAttributesOnly;
        _rowsLeft    = read.MaxRows;
        _given       = new int[Ids.Length];
        _first       = new long[Ids.Length];
        _last        = new long[Ids.Length];
        Expected     = new int[KeyTraces.Length];
        Met          = new int[KeyTraces.Length];
    }

    private static SpanScan AsScan(TraceRead read) => new()
    {
        FromNano = read.FromNano, ToNano = read.ToNano, Predicate = read.Predicate, Limit = 1,
        WithAttributes = read.WithAttributes, Stop = read.Stop,
    };

    /// <summary>The traces, each once; a trace is its place here everywhere else in the read.</summary>
    public readonly TraceId[] Ids;

    /// <summary>One trace of each index key: what the index is asked with.</summary>
    public readonly TraceId[] KeyTraces;

    /// <summary>The spans taken since the list was last handed on. The read hands it on after every block and clears it.</summary>
    public readonly List<SpanRecord> Taken = [];

    /// <summary>In the segment being read: how many rows of each key the index places in the blocks chosen by it.</summary>
    public readonly int[] Expected;

    /// <summary>In the segment being read: how many rows of each key were met in the blocks read, selected or not.</summary>
    public readonly int[] Met;

    /// <summary>
    /// A limit of the read as a whole is spent — its spans (<see cref="TraceRead.MaxSpans"/>) or its rows
    /// (<see cref="TraceRead.MaxRows"/>) — with more to read: it ends here, and has said so of every trace, since
    /// what is left unread may be any of theirs.
    /// </summary>
    public bool Exhausted { get; private set; }

    /// <summary>Asks for one more block to read; false — and the read <see cref="Exhausted"/> — when its rows are spent.</summary>
    public bool MayReadMore()
    {
        if (_rowsLeft > 0) return true;
        Exhaust();
        return false;
    }

    /// <summary>Counts a block's rows against <see cref="TraceRead.MaxRows"/>.</summary>
    public void CountRows(int rows)
    {
        _rowsLeft -= rows;
        _report.CountRows(rows);
    }

    private void Exhaust()
    {
        if (!Exhausted) _report.Missed(TraceReadGaps.Limit);
        Exhausted = true;
    }

    public override bool Wants(TraceId trace) => _traces.ContainsKey(trace);

    /// <summary>For a row per trace: those of a span that can still be the one the row shows (<see cref="TraceRead.RowAttributesOnly"/>).</summary>
    public override bool WantsAttributes(TraceId trace, SpanId parent, long start)
    {
        if (!WithAttributes) return false;
        if (!_rowOnly || parent.IsEmpty) return true;
        int t = _traces[trace];
        return _given[t] == 0 || start <= _first[t];
    }

    /// <summary>The place of an index key, or -1 when none of the traces has it.</summary>
    public int PlaceOfKey(ulong key) => _keys.TryGetValue(key, out int at) ? at : -1;

    /// <summary>A selected span of one of the traces: taken, a copy of one taken before, or past a limit — which is said.</summary>
    public override Verdict Judge(TraceId trace, SpanId span, long start)
    {
        int t = _traces[trace];
        if (!span.IsEmpty && _present.Contains((t, span.RawValue))) return Verdict.Copy;
        if (_given[t] >= _maxPerTrace)
        {
            _report.Missed(trace, TraceReadGaps.Limit);
            return Verdict.TurnedAway;
        }
        if (_all < _max) return Verdict.Keep;
        Exhaust();
        return Verdict.TurnedAway;
    }

    public override void Add(SpanRecord r)
    {
        int  t     = _traces[r.TraceId];
        long start = r.StartTimeUnixNano;
        long end   = TraceStorageEngine.EndOf(r);
        if (_given[t] == 0 || start < _first[t]) _first[t] = start;
        if (_given[t] == 0 || end   > _last[t])  _last[t]  = end;
        _given[t]++;
        _all++;
        if (!r.SpanId.IsEmpty) _present.Add((t, r.SpanId.RawValue));
        Taken.Add(r);
    }

    /// <summary>The time a trace's taken spans cover, from the first start to the last end; false when none was taken.</summary>
    public bool TryExtent(int trace, out long first, out long last)
    {
        first = _first[trace];
        last  = _last[trace];
        return _given[trace] > 0;
    }
}
