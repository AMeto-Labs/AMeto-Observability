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
/// query goes on taking: a table of twenty rows reads one short page, and a count of a million spans holds no more than two
/// pages of them. How many make a page goes by the size of those before (<see cref="PageBytes"/>).</para>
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

    public IAsyncEnumerable<SpanEvent> ScanAsync(
        CompiledFilter filter, IReadOnlyCollection<string>? reads, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int count,
        SpanScanReport report, CancellationToken ct)
    {
        long from = Math.Max(fromUtc?.UtcTicks ?? 0, filter.MinTimestampTicks ?? 0);
        long to   = Math.Min(toUtc?.UtcTicks ?? DateTime.MaxValue.Ticks, filter.MaxTimestampTicks ?? DateTime.MaxValue.Ticks);
        var  bounds = SpanBounds.Of(filter);
        return bounds.Trace is { } trace
            ? OneTraceAsync(new TraceId(trace.Hi, trace.Lo), filter, from, to, report, ct)
            : PagesAsync(filter, KeysOf(reads), bounds, NanoOf(from), NanoOf(to, last: true), count, report, ct);
    }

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
        CompiledFilter filter, SpanAttributeKeys? keys, SpanBounds bounds, long from, long to, int count, SpanScanReport report, [EnumeratorCancellation] CancellationToken ct)
    {
        var predicate = PredicateOf(filter, bounds, ct);
        int size      = Math.Min(page, FirstPage);

        // Those handed over of the oldest instant so far: a page may end inside it.
        long instant = long.MinValue;
        var  ofIt    = new List<(TraceId, SpanId)>();
        while (from <= to && count > 0 && !ct.IsCancellationRequested)
        {
            var  floor = new SpanScanFloor();
            int  asked = Math.Min(count, size), taken = 0;
            long bytes = 0;
            await foreach (var span in traces.ScanSpansAsync(Page(from, to, asked), floor, CancellationToken.None).ConfigureAwait(false))
            {
                if (span.StartTimeUnixNano != instant)
                {
                    instant = span.StartTimeUnixNano;
                    ofIt.Clear();
                }
                ofIt.Add((span.TraceId, span.SpanId));

                var row = RowOf(span, new SpanEvent());
                bytes += SpanBytes + row.RawProperties.Length + 2L * row.MessageTemplate.Length;
                taken++;
                yield return row;
                if (--count == 0) break;
            }
            if (taken > 0) size = NextPage(bytes / taken, page);

            // What lies below this page is for the next to meet, if one is asked for: the twenty newest spans are all here
            // though a file of last week is not.
            if (floor.Unreadable && !(floor.UnreadableAboveNano <= floor.StopFloorNano)) report.Lacks(Unread);
            if (floor.RetryAboveNano > floor.StopFloorNano)                              report.Lacks(NotNow);
            if (count == 0 || floor.StopCause is SpanScanStop.None or SpanScanStop.Time) yield break;

            long next = floor.StopFloorNano;
            if (floor.InstantCut)
            {
                // More spans start at this instant than the page holds. The longest page may hold them all; past that they
                // are not to be had, for the store cuts the instant at the same place each time.
                bool isCut = true;
                if (asked < page)
                {
                    if (instant != next) ofIt.Clear();   // none of it was
                    var rest = new SpanScanFloor();
                    await foreach (var span in traces.ScanSpansAsync(Page(next, next, page), rest, CancellationToken.None).ConfigureAwait(false))
                    {
                        if (ofIt.Remove((span.TraceId, span.SpanId))) continue;   // handed over above
                        yield return RowOf(span, new SpanEvent());
                        if (--count == 0) yield break;
                    }
                    isCut = rest.InstantCut;
                    // The next page begins below this instant, and may not meet what was the matter with it.
                    if (rest.Unreadable)                 report.Lacks(Unread);
                    if (rest.RetryAboveNano is not null) report.Lacks(NotNow);
                }
                if (isCut) report.Lacks(OneTime);
                next--;
            }
            if (next >= to) yield break;   // no page ends where it began, and none may for ever
            to = next;
        }

        SpanScan Page(long first, long last, int limit) => new()
        {
            FromNano       = first,
            ToNano         = last,
            Predicate      = predicate,
            Limit          = limit,
            Budget         = int.MaxValue,   // the query has its own: the spans it takes, and its time
            Stop           = ct,             // softly: what was read by then is handed over
            AttributesRead = keys,
        };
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
    private static SpanPredicate PredicateOf(CompiledFilter filter, SpanBounds bounds, CancellationToken ct)
    {
        SpanPredicate all = filter.IsMatchAll ? TruePredicate.Instance : new Asked(filter, ct);
        if (bounds.RootOnly)                       all = new AndPredicate(new RootSpanPredicate(true), all);
        if (bounds.LeastDuration is { } least)     all = new AndPredicate(new DurationPredicate(TraceQLOp.Gte, least), all);
        if (bounds.GreatestDuration is { } most)   all = new AndPredicate(new DurationPredicate(TraceQLOp.Lte, most), all);
        if (StatusOf(bounds.Status) is { } status) all = new AndPredicate(new StatusPredicate(TraceQLOp.Eq, status), all);
        if (bounds.Service is { } service)         all = new AndPredicate(new ServicePredicate(TraceQLOp.Eq, service), all);
        if (bounds.Services is { } services)       all = new AndPredicate(AnyOf(services, 0, services.Count), all);
        return all;
    }

    /// <summary>In halves, for a chain of a thousand services would be as many calls deep on every span.</summary>
    private static SpanPredicate AnyOf(IReadOnlyList<string> services, int from, int to)
    {
        if (to - from == 1) return new ServicePredicate(TraceQLOp.Eq, services[from]);
        int middle = from + (to - from) / 2;
        return new OrPredicate(AnyOf(services, from, middle), AnyOf(services, middle, to));
    }

    private static SpanStatusCode? StatusOf(string? name)
    {
        for (var status = SpanStatusCode.Unset; status <= SpanStatusCode.Error; status++)
            if (NameOf(status).Equals(name, StringComparison.OrdinalIgnoreCase)) return status;
        return null;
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
