using System.Runtime.CompilerServices;
using Ameto.Tracing.TraceQL;

namespace Ameto.Tracing;

/// <summary>Why a trace read by its id may lack some of its spans.</summary>
[Flags]
public enum TraceReadGaps : byte
{
    /// <summary>Nothing is missing: every span of the trace the store holds was read.</summary>
    None = 0,

    /// <summary>The trace holds more spans than the read was allowed to give.</summary>
    Limit = 1,

    /// <summary>
    /// A file that holds the trace, or may, could not be read RIGHT NOW — another process had it open, a volume
    /// blipped, the store is still loading. Reading the trace again usually gives the rest.
    /// </summary>
    Retry = 2,

    /// <summary>
    /// A file that held the trace, or may have, is damaged, gone, or written by a newer build. Reading again does
    /// not help.
    /// </summary>
    Unreadable = 4,
}

/// <summary>
/// WHAT A READ OF TRACES BY ID COULD NOT GIVE, filled in by the read for a caller that must not take a part of a
/// trace for the whole (Д5). Such a read met a file it could not open, wrote a line to the server log and answered
/// with the rest: a trace with half its spans looked like a trace with half as many spans.
///
/// <para>Allocated by the caller and passed in, as <see cref="SpanScanFloor"/> is and for the same reason: an
/// async iterator has no second value. Complete once the read's enumeration ends — for one trace, already when
/// its first span is handed over, since the store reads the whole trace before that. A provider that leaves the
/// report untouched is asserting it read every trace whole.</para>
///
/// <para>Safe to fill from several threads at once: the store reads a trace's files in parallel.</para>
/// </summary>
public sealed class TraceReadReport
{
    private readonly Lock _gate = new();
    private Dictionary<TraceId, TraceReadGaps>? _ofTrace;
    private volatile byte _ofAll;
    private volatile bool _stopped;

    /// <summary>What any trace of the read lacks: every gap met, together.</summary>
    public TraceReadGaps Gaps
    {
        get
        {
            var gaps = (TraceReadGaps)_ofAll;
            lock (_gate)
                if (_ofTrace is not null)
                    foreach (var own in _ofTrace.Values) gaps |= own;
            return gaps;
        }
    }

    /// <summary>
    /// The read's soft stop (<see cref="TraceRead.Stop"/>) ended it part-way: of no trace is it known that it was read
    /// to its end, and what was handed over may be a part of each.
    /// </summary>
    public bool Stopped => _stopped;

    /// <summary>What <paramref name="traceId"/> lacks: the gaps of its own, and those that may concern any trace of the read.</summary>
    public TraceReadGaps GapsOf(TraceId traceId)
    {
        var gaps = (TraceReadGaps)_ofAll;
        lock (_gate)
            if (_ofTrace is not null && _ofTrace.TryGetValue(traceId, out var own)) gaps |= own;
        return gaps;
    }

    /// <summary>Records a gap that may concern every trace of the read.</summary>
    public void Missed(TraceReadGaps gaps)
    {
        lock (_gate) _ofAll |= (byte)gaps;
    }

    /// <summary>Records a gap of one trace.</summary>
    public void Missed(TraceId traceId, TraceReadGaps gaps)
    {
        if (gaps == TraceReadGaps.None) return;
        lock (_gate)
        {
            _ofTrace ??= [];
            _ofTrace[traceId] = _ofTrace.GetValueOrDefault(traceId) | gaps;
        }
    }

    /// <summary>
    /// How many rows the read went through, whosever they were: what <see cref="TraceRead.MaxRows"/> bounds, for a
    /// caller of several reads that bounds them together.
    /// </summary>
    internal long RowsRead { get; private set; }

    internal void CountRows(int rows) => RowsRead += rows;

    /// <summary>Records that the read's soft stop ended it part-way.</summary>
    public void WasStopped() => _stopped = true;

    /// <summary>
    /// The one word a response carries for <paramref name="gaps"/> — the gap that leaves the reader the least to
    /// do, first: <c>unreadable</c>, <c>retry</c>, <c>limit</c>; null when nothing is missing.
    /// </summary>
    public static string? CodeOf(TraceReadGaps gaps) =>
        (gaps & TraceReadGaps.Unreadable) != 0 ? "unreadable"
      : (gaps & TraceReadGaps.Retry)      != 0 ? "retry"
      : (gaps & TraceReadGaps.Limit)      != 0 ? "limit"
      :                                          null;
}

/// <summary>
/// ONE READ OF MANY TRACES BY ID (<see cref="ITraceProvider.ReadTracesAsync"/>): of each, the spans of the window the
/// filter selects. What a page of TraceQL rows is built from: the scan meets a trace by some of its spans, and the row
/// is of all that match.
/// </summary>
public sealed class TraceRead
{
    /// <summary>The most spans of one trace a read hands over when it is given no limit of its own.</summary>
    public const int DefaultMaxSpansPerTrace = 100_000;

    /// <summary>The most spans of all its traces together a read hands over when it is given no limit of its own.</summary>
    public const int DefaultMaxSpans = 500_000;

    /// <summary>The most rows a read goes through to find its spans when it is given no limit of its own.</summary>
    public const int DefaultMaxRows = 4_000_000;

    /// <summary>The traces; one named twice is read once.</summary>
    public required IReadOnlyCollection<TraceId> TraceIds { get; init; }

    /// <summary>The window's lower bound, a span's start in nanoseconds, INCLUSIVE.</summary>
    public required long FromNano { get; init; }

    /// <summary>The window's upper bound, a span's start in nanoseconds, INCLUSIVE.</summary>
    public required long ToNano { get; init; }

    /// <summary>The filter: a span is handed over only when it answers TRUE.</summary>
    public required SpanPredicate Predicate { get; init; }

    /// <summary>
    /// The most spans of one trace handed over. A trace that holds more is cut there, and the cut said of it
    /// (<see cref="TraceReadGaps.Limit"/>): the read keeps an id of every span it hands over, so this and
    /// <see cref="MaxSpans"/> are what bounds its memory, not the size of the traces.
    /// </summary>
    public int MaxSpansPerTrace { get; init; } = DefaultMaxSpansPerTrace;

    /// <summary>The most spans of all the traces together; past it the read ends, and says <see cref="TraceReadGaps.Limit"/> of every trace.</summary>
    public int MaxSpans { get; init; } = DefaultMaxSpans;

    /// <summary>
    /// The most spans of the traces gone through, whether the filter selects them or not: without a bound a filter
    /// that selects a span in a thousand could read a few long traces for as long as they are. Past it the
    /// read ends, and says <see cref="TraceReadGaps.Limit"/> of every trace. The newest files are read first.
    /// </summary>
    public int MaxRows { get; init; } = DefaultMaxRows;

    /// <summary>False: the spans come without their attributes — for a caller that reads none.</summary>
    public bool WithAttributes { get; init; } = true;

    /// <summary>
    /// For a caller that builds a row per trace, and reads the attributes of the one span the row shows — the
    /// earliest without a parent, or the earliest: only a span that can still be it comes with its attributes. An
    /// attribute map is most of what a span weighs, and a page of rows reads thousands of spans.
    /// </summary>
    internal bool RowAttributesOnly { get; init; }

    /// <summary>A SOFT stop: cancelled, the read ends where it is and says so (<see cref="TraceReadReport.Stopped"/>).</summary>
    public CancellationToken Stop { get; init; }

    /// <summary>The evaluator the read asks — one that times its matches against a query's budget; null: one of the read's own.</summary>
    internal SpanPredicateEvaluator? Evaluator { get; init; }
}

/// <summary>
/// The reads by id of a provider that has only <see cref="ITraceProvider.GetTraceAsync(TraceId, CancellationToken)"/>:
/// one trace after another, whole, the window, the filter and the limits applied to what comes back.
/// </summary>
internal static class TraceReadsOverGetTrace
{
    /// <summary>The default of <see cref="ITraceProvider.GetTraceAsync(TraceId, TraceReadReport, int, CancellationToken)"/>.</summary>
    internal static async IAsyncEnumerable<SpanRecord> GetAsync(
        ITraceProvider provider, TraceId traceId, TraceReadReport report, int maxSpans,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSpans, 1);
        // Read first and given after: the report is complete before the first span.
        var spans = new List<SpanRecord>();
        await foreach (var s in provider.GetTraceAsync(traceId, ct).ConfigureAwait(false))
        {
            // In start order: what is left out are the latest of its spans.
            if (spans.Count == maxSpans) { report.Missed(TraceReadGaps.Limit); break; }
            spans.Add(s);
        }
        foreach (var s in spans) yield return s;
    }

    /// <summary>The default of <see cref="ITraceProvider.GetSpanAsync"/>.</summary>
    internal static async Task<SpanRecord?> GetSpanAsync(
        ITraceProvider provider, TraceId traceId, SpanId spanId, TraceReadReport report, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (spanId.IsEmpty) return null;
        await foreach (var s in provider.GetTraceAsync(traceId, report, int.MaxValue, ct).ConfigureAwait(false))
            if (s.SpanId.Equals(spanId)) return s;
        return null;
    }

    /// <summary>The default of <see cref="ITraceProvider.ReadTracesAsync"/>.</summary>
    internal static async IAsyncEnumerable<SpanRecord> ReadAsync(
        ITraceProvider provider, TraceRead read, TraceReadReport report, [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(report);
        var evaluator = read.Evaluator ?? new SpanPredicateEvaluator(read.Predicate);
        int all = 0;
        foreach (var id in new HashSet<TraceId>(read.TraceIds))
        {
            int of  = 0;
            var own = new TraceReadReport();
            await foreach (var s in provider.GetTraceAsync(id, own, int.MaxValue, ct).ConfigureAwait(false))
            {
                if (read.Stop.IsCancellationRequested) { report.WasStopped(); yield break; }
                if (s.StartTimeUnixNano < read.FromNano || s.StartTimeUnixNano > read.ToNano) continue;
                if (evaluator.Evaluate(s) != true) continue;   // ONLY TRUE SELECTS (#74)
                if (of == read.MaxSpansPerTrace) { report.Missed(id, TraceReadGaps.Limit); break; }
                if (all == read.MaxSpans)        { report.Missed(TraceReadGaps.Limit); yield break; }
                of++;
                all++;
                yield return s;
            }
            report.Missed(id, own.Gaps);
        }
    }
}
