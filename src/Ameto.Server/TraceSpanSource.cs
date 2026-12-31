using System.Globalization;
using System.Runtime.CompilerServices;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Tracing;
using Ameto.Tracing.TraceQL;

namespace Ameto.Server;

/// <summary>
/// The spans of a query (<c>from spans</c>), out of the trace store.
///
/// <para>The store's scan takes the filter in and hands over only what matched, the newest first, and holds all it hands over
/// at once, attributes and all. So it is asked for a page at a time, each from where the one before it ended, and as many as the
/// query goes on taking: a table of twenty rows reads one short page. How many make a page goes by the size of those before
/// (<see cref="PageBytes"/>).</para>
///
/// <para>A count of a million spans has no use for them in order, nor for two pages of them. Those a store shows one after
/// another, where it can (<see cref="ISpanFold"/>).</para>
/// </summary>
/// <param name="page">The most spans of one page. Every page opens the files of its part of the window anew, which is what a short one costs.</param>
internal sealed class TraceSpanSource(ITraceProvider traces, int page = TraceSpanSource.PageSpans) : ISpanSource
{
    public const int PageSpans = 20_000;

    /// <summary>
    /// What the attributes and the names of a page may take, about: a span with a body of a request in it takes tens of
    /// kilobytes, and five thousand of those are more than a small host has to give. The first page is short, for nothing is
    /// known of the spans yet.
    /// </summary>
    internal const int PageBytes = 8 * 1024 * 1024, FirstPage = 500, ShortestPage = 50;

    private const string Unread   = "some of the traces in this window cannot be read — see the server log";
    private const string NotNow   = "a file of the traces could not be opened just now — run the query again";
    private const string OneTime  = "more spans start at one instant than are read at a time, and not all of them are here";

    /// <summary>As the language says it of its own limit.</summary>
    private static readonly string TooMany = string.Create(CultureInfo.InvariantCulture, $"more than {SpanCopies.Most:N0} spans matched — narrow the window or the filter");

    public IAsyncEnumerable<SpanEvent> ScanAsync(
        CompiledFilter filter, IReadOnlyCollection<string>? reads, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int count,
        SpanScanReport report, CancellationToken ct)
    {
        var (from, to) = WindowOf(filter, fromUtc, toUtc);
        return SpanDemand.OneTrace(filter) is { } trace
            ? OneTraceAsync(new TraceId(trace.Hi, trace.Lo), filter, from, to, report, ct)
            : PagesAsync(filter, KeysOf(reads), NanoOf(from), NanoOf(to, last: true), count, report, ct);
    }

    public ValueTask FoldAsync(
        CompiledFilter filter, IReadOnlyCollection<string>? reads, DateTimeOffset? fromUtc, DateTimeOffset? toUtc,
        Func<SpanEvent, bool> take, SpanScanReport report, CancellationToken ct)
    {
        if (traces is not ISpanFold store || SpanDemand.OneTrace(filter) is not null)
            return ISpanSource.ShowAsync(ScanAsync(filter, reads, fromUtc, toUtc, int.MaxValue, report, ct), take);

        // The store passes over what cannot match, and the filter is asked here, of the row that is then read.
        var (from, to) = WindowOf(filter, fromUtc, toUtc);
        var fold = new SpanFold
        {
            FromNano       = NanoOf(from),
            ToNano         = NanoOf(to, last: true),
            Predicate      = SpanDemand.Of(filter) is { } demand ? PredicateOf(demand) : TruePredicate.Instance,
            AttributesRead = filter.PropertiesRead is { } asked && reads is not null ? KeysOf([.. asked, .. reads]) : null,
            Stop           = ct,
        };
        var row    = new SpanEvent();
        var missed = new TraceReadReport();
        store.FoldSpans(fold, Take, missed, CancellationToken.None);
        if ((missed.Gaps & TraceReadGaps.Unreadable) != 0) report.Lacks(Unread);
        if ((missed.Gaps & TraceReadGaps.Retry) != 0)      report.Lacks(NotNow);
        if ((missed.Gaps & TraceReadGaps.Limit) != 0)      report.Lacks(TooMany);
        return ValueTask.CompletedTask;

        // The clock is looked at here as well as between the pages: a regular expression may take a tenth of a second of each span.
        bool Take(SpanRecord span, SpanCopies? copies)
        {
            if (ct.IsCancellationRequested) return false;
            RowOf(span, row);
            if (!filter.IsMatchAll && !filter.Matches(row)) return true;
            return copies?.Has(span) == true || take(row);
        }
    }

    /// <summary>The window in ticks, the first and the last.</summary>
    private static (long From, long To) WindowOf(CompiledFilter filter, DateTimeOffset? fromUtc, DateTimeOffset? toUtc) =>
        (Math.Max(fromUtc?.UtcTicks ?? 0, filter.MinTimestampTicks ?? 0),
         Math.Min(toUtc?.UtcTicks ?? DateTime.MaxValue.Ticks, filter.MaxTimestampTicks ?? DateTime.MaxValue.Ticks));

    /// <summary>The attributes that are read for these properties. The rest of a span's need not be put together for it.</summary>
    private static SpanAttributeKeys? KeysOf(IReadOnlyCollection<string>? properties) =>
        SpanFields.AttributesOf(properties) is { } keys ? SpanAttributeKeys.Of(keys) : null;

    /// <summary>The first nanosecond of a tick, or the last. What is out of the reach of the store's clock is at the end of it.</summary>
    private static long NanoOf(long ticks, bool last = false)
    {
        long since = Math.Clamp(ticks - DateTime.UnixEpoch.Ticks, long.MinValue / 100, long.MaxValue / 100 - 1);
        return since * 100 + (last ? 99 : 0);
    }

    private async IAsyncEnumerable<SpanEvent> PagesAsync(
        CompiledFilter filter, SpanAttributeKeys? keys, long from, long to, int count, SpanScanReport report, [EnumeratorCancellation] CancellationToken ct)
    {
        var predicate = PredicateOf(filter, ct);
        int size      = Math.Min(page, FirstPage);
        while (from <= to && count > 0 && !ct.IsCancellationRequested)
        {
            int  asked         = Math.Min(count, size);
            var (spans, floor) = await PageAsync(from, to, asked).ConfigureAwait(false);
            long next          = floor.StopFloorNano;
            bool isCut         = floor.InstantCut;
            if (isCut && asked < page)
            {
                // More spans start at this instant than the page holds, and which of them it has goes by where they lie. The longest
                // page may hold them all; past that they are not to be had, for the store cuts the instant at the same place each time.
                int above = spans.Count;
                while (above > 0 && spans[above - 1].StartTimeUnixNano == next) above--;
                if (above < count)
                {
                    var (whole, its) = await PageAsync(next, next, page).ConfigureAwait(false);
                    if (whole.Count >= spans.Count - above)   // there may have been no time for it
                    {
                        spans.RemoveRange(above, spans.Count - above);
                        spans.AddRange(whole);
                    }
                    isCut = its.InstantCut;
                    // The next page begins below this instant, and may not meet what was the matter with it.
                    if (its.Unreadable)                 report.Lacks(Unread);
                    if (its.RetryAboveNano is not null) report.Lacks(NotNow);
                }
            }

            // What lies below this page is for the next to meet, if one is asked for: the twenty newest spans are all here
            // though a file of last week is not.
            if (floor.Unreadable && !(floor.UnreadableAboveNano <= floor.StopFloorNano)) report.Lacks(Unread);
            if (floor.RetryAboveNano > floor.StopFloorNano)                              report.Lacks(NotNow);

            long bytes = 0;
            foreach (var span in spans)
            {
                var row = RowOf(span, new SpanEvent());
                bytes += SpanBytes + row.RawProperties.Length + 2L * row.MessageTemplate.Length;
                yield return row;
                if (--count == 0) yield break;
            }
            if (floor.StopCause is SpanScanStop.None or SpanScanStop.Time) yield break;

            if (spans.Count > 0) size = NextPage(bytes / spans.Count, page);
            if (isCut)            report.Lacks(OneTime);
            if (floor.InstantCut) next--;   // what is to be had of it has been shown
            if (next >= to) yield break;    // no page ends where it began, and none may for ever
            to = next;
        }

        async ValueTask<(List<SpanRecord> Spans, SpanScanFloor Floor)> PageAsync(long first, long last, int limit)
        {
            var scan = new SpanScan
            {
                FromNano       = first,
                ToNano         = last,
                Predicate      = predicate,
                Limit          = limit,
                Budget         = int.MaxValue,   // the query has its own: the spans it takes, and its time
                Stop           = ct,             // softly: what was read by then is handed over
                AttributesRead = keys,
            };
            var spans = new List<SpanRecord>();
            var floor = new SpanScanFloor();
            await foreach (var span in traces.ScanSpansAsync(scan, floor, CancellationToken.None).ConfigureAwait(false)) spans.Add(span);
            return (spans, floor);
        }
    }

    /// <summary>A span with no attributes, about.</summary>
    private const int SpanBytes = 200;

    /// <summary>How many spans to ask for next, by what one of the last took.</summary>
    internal static int NextPage(long bytesOfOne, int most) => (int)Math.Min(most, Math.Max(ShortestPage, PageBytes / Math.Max(bytesOfOne, 1)));

    /// <summary>
    /// One trace, which the store finds by its id and not by the time: read whole, for that is how it comes. What it could not
    /// read of it is said even where nothing is found: the span asked for may stand in the file that did not open.
    /// </summary>
    private async IAsyncEnumerable<SpanEvent> OneTraceAsync(
        TraceId trace, CompiledFilter filter, long fromTicks, long toTicks, SpanScanReport report, [EnumeratorCancellation] CancellationToken ct)
    {
        var found = new List<SpanEvent>();
        var read  = new TraceReadReport();
        try
        {
            await foreach (var span in traces.GetTraceAsync(trace, read, maxSpans: int.MaxValue, ct).ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested) break;
                var row = RowOf(span, new SpanEvent());
                if (row.Timestamp.UtcTicks >= fromTicks && row.Timestamp.UtcTicks <= toTicks && filter.Matches(row)) found.Add(row);
            }
        }
        catch (OperationCanceledException) { /* said below */ }
        if (ct.IsCancellationRequested) yield break;
        if ((read.Gaps & TraceReadGaps.Unreadable) != 0) report.Lacks(Unread);
        if ((read.Gaps & TraceReadGaps.Retry) != 0)      report.Lacks(NotNow);

        // They come by their start, the earliest first.
        for (int i = found.Count - 1; i >= 0; i--) yield return found[i];
    }

    /// <summary>The filter as the store takes one: what lets it step over spans unread, and then the filter itself.</summary>
    private static SpanPredicate PredicateOf(CompiledFilter filter, CancellationToken ct)
    {
        SpanPredicate asked = filter.IsMatchAll ? TruePredicate.Instance : new Asked(filter, ct);
        return SpanDemand.Of(filter) is { } demand ? new AndPredicate(PredicateOf(demand), asked) : asked;
    }

    private static readonly SpanPredicate Nothing = new NotPredicate(TruePredicate.Instance);

    /// <summary>A demand in the store's own language. Every predicate of it is true of each span that meets the demand.</summary>
    private static SpanPredicate PredicateOf(SpanDemand demand)
    {
        switch (demand)
        {
            case SpanDemand.All all:         return Together(all.Parts, 0, all.Parts.Count, static (a, b) => new AndPredicate(a, b));
            case SpanDemand.Any any:         return Together(any.Parts, 0, any.Parts.Count, static (a, b) => new OrPredicate(a, b));
            case SpanDemand.Impossible:      return Nothing;
            case SpanDemand.Named span:      return new NamePredicate(TraceQLOp.Eq, span.Name);
            case SpanDemand.InService span:  return new ServicePredicate(TraceQLOp.Eq, span.Service);
            case SpanDemand.First:           return new RootSpanPredicate(true);

            // A number that has no name reads as Unset, and as Unspecified: spans of several numbers are of that name.
            case SpanDemand.OfStatus { Status: var name }:
                for (var status = SpanStatusCode.Ok; status <= SpanStatusCode.Error; status++)
                    if (Same(NameOf(status), name)) return new StatusPredicate(TraceQLOp.Eq, status);
                return Same(NameOf(SpanStatusCode.Unset), name) ? TruePredicate.Instance : Nothing;

            case SpanDemand.OfKind { Kind: var name }:
                for (var kind = SpanKind.Internal; kind <= SpanKind.Consumer; kind++)
                    if (Same(NameOf(kind), name)) return new KindPredicate(TraceQLOp.Eq, kind);
                return Same(NameOf(SpanKind.Unspecified), name) ? TruePredicate.Instance : Nothing;

            case SpanDemand.Lasting { Least: var least, Greatest: var most }:
                return (least, most) switch
                {
                    ({ } from, { } to) => new AndPredicate(new DurationPredicate(TraceQLOp.Gte, from), new DurationPredicate(TraceQLOp.Lte, to)),
                    ({ } from, null)   => new DurationPredicate(TraceQLOp.Gte, from),
                    (null, { } to)     => new DurationPredicate(TraceQLOp.Lte, to),
                    _                  => TruePredicate.Instance,
                };

            case SpanDemand.WithAttribute span:
                return new SoughtAttributePredicate { Key = span.Key, Within = span.Within, Value = span.Value, Least = span.Least, Greatest = span.Greatest };

            default: return TruePredicate.Instance;
        }

        static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>In halves, for a chain of a thousand services would be as many calls deep on every span.</summary>
    private static SpanPredicate Together(IReadOnlyList<SpanDemand> parts, int from, int to, Func<SpanPredicate, SpanPredicate, SpanPredicate> join)
    {
        if (to - from == 1) return PredicateOf(parts[from]);
        int middle = from + (to - from) / 2;
        return join(Together(parts, from, middle, join), Together(parts, middle, to, join));
    }

    /// <summary>
    /// A query's filter, asked of the spans of one scan, one after another and all through one row. The store looks at the clock
    /// between blocks of thousands, and a regular expression may take a tenth of a second of each span: when the time is out no
    /// more are asked, and the scan ends as fast as it can walk. Its answer is short then, which the query says of itself.
    /// </summary>
    private sealed class Asked(CompiledFilter filter, CancellationToken ct) : SpanPredicate
    {
        private readonly SpanEvent _row = new();

        public override SpanAttributeKeys? AttributesRead { get; } = KeysOf(filter.PropertiesRead);

        public override bool? Evaluate(SpanRecord span) => !ct.IsCancellationRequested && filter.Matches(RowOf(span, _row));
    }

    internal static SpanEvent RowOf(SpanRecord span, SpanEvent row) => row.Fill(
        span.TraceId.High, span.TraceId.Low, span.SpanId.RawValue, span.ParentSpanId.RawValue, span.StartTimeUnixNano, span.DurationNanos,
        span.Name, span.ServiceName, NameOf(span.Status), NameOf(span.Kind), SpanAttributeReading.BlobOf(span));

    private static string NameOf(SpanStatusCode status) => status switch
    {
        SpanStatusCode.Ok    => "Ok",
        SpanStatusCode.Error => "Error",
        _                    => "Unset",
    };

    private static string NameOf(SpanKind kind) => kind switch
    {
        SpanKind.Internal => "Internal",
        SpanKind.Server   => "Server",
        SpanKind.Client   => "Client",
        SpanKind.Producer => "Producer",
        SpanKind.Consumer => "Consumer",
        _                 => "Unspecified",
    };
}
