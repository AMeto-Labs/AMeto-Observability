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
/// at once. So it is asked for a page at a time, each from where the one before it ended, and as many as the query goes on
/// taking: a table of twenty rows reads one short page, and a count of a million spans holds no more than two pages of them.</para>
/// </summary>
/// <param name="page">The spans of one page. Every page opens the files of its part of the window anew, which is what a short one costs.</param>
internal sealed class TraceSpanSource(ITraceProvider traces, int page = TraceSpanSource.PageSpans) : ISpanSource
{
    public const int PageSpans = 5_000;

    private const string Unread   = "some of the traces in this window cannot be read — see the server log";
    private const string NotNow   = "a file of the traces could not be opened just now — run the query again";
    private const string OneTime  = "more spans start at one instant than are read at a time, and not all of them are here";

    public IAsyncEnumerable<SpanEvent> ScanAsync(
        CompiledFilter filter, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int count, SpanScanReport report, CancellationToken ct)
    {
        long from = Math.Max(fromUtc?.UtcTicks ?? 0, filter.MinTimestampTicks ?? 0);
        long to   = Math.Min(toUtc?.UtcTicks ?? DateTime.MaxValue.Ticks, filter.MaxTimestampTicks ?? DateTime.MaxValue.Ticks);
        var  bounds = SpanBounds.Of(filter);
        return bounds.Trace is { } trace
            ? OneTraceAsync(new TraceId(trace.Hi, trace.Lo), filter, from, to, ct)
            : PagesAsync(filter, bounds, NanoOf(from), NanoOf(to, last: true), count, report, ct);
    }

    /// <summary>The first nanosecond of a tick, or the last. What is out of the reach of the store's clock is at the end of it.</summary>
    private static long NanoOf(long ticks, bool last = false)
    {
        long since = Math.Clamp(ticks - DateTime.UnixEpoch.Ticks, long.MinValue / 100, long.MaxValue / 100 - 1);
        return since * 100 + (last ? 99 : 0);
    }

    private async IAsyncEnumerable<SpanEvent> PagesAsync(
        CompiledFilter filter, SpanBounds bounds, long from, long to, int count, SpanScanReport report, [EnumeratorCancellation] CancellationToken ct)
    {
        var predicate = PredicateOf(filter, bounds);
        while (from <= to && count > 0 && !ct.IsCancellationRequested)
        {
            var floor = new SpanScanFloor();
            var scan  = new SpanScan
            {
                FromNano  = from,
                ToNano    = to,
                Predicate = predicate,
                Limit     = Math.Min(count, page),
                Budget    = int.MaxValue,   // the query has its own: the spans it takes, and its time
                Stop      = ct,             // softly: what was read by then is handed over
            };
            await foreach (var span in traces.ScanSpansAsync(scan, floor, CancellationToken.None).ConfigureAwait(false))
            {
                yield return RowOf(span, new SpanEvent());
                if (--count == 0) break;
            }

            // What lies below this page is for the next to meet, if one is asked for: the twenty newest spans are all here
            // though a file of last week is not.
            if (floor.Unreadable && !(floor.UnreadableAboveNano <= floor.StopFloorNano)) report.Lacks(Unread);
            if (floor.RetryAboveNano > floor.StopFloorNano)                              report.Lacks(NotNow);
            if (floor.StopCause is SpanScanStop.None or SpanScanStop.Time) yield break;

            long next = floor.StopFloorNano;
            if (floor.InstantCut)
            {
                // The rest of the instant is not to be had: asked again, the store cuts it at the same place.
                report.Lacks(OneTime);
                next--;
            }
            if (next >= to) yield break;   // no page ends where it began, and none may for ever
            to = next;
        }
    }

    /// <summary>
    /// One trace, which the store finds by its id and not by the time: read whole, for that is how it comes.
    /// </summary>
    private async IAsyncEnumerable<SpanEvent> OneTraceAsync(
        TraceId trace, CompiledFilter filter, long fromTicks, long toTicks, [EnumeratorCancellation] CancellationToken ct)
    {
        var found = new List<SpanEvent>();
        try
        {
            await foreach (var span in traces.GetTraceAsync(trace, ct).ConfigureAwait(false))
            {
                var row = RowOf(span, new SpanEvent());
                if (row.Timestamp.UtcTicks >= fromTicks && row.Timestamp.UtcTicks <= toTicks && filter.Matches(row)) found.Add(row);
            }
        }
        catch (OperationCanceledException) { /* said below */ }
        if (ct.IsCancellationRequested) yield break;

        // They come by their start, the earliest first.
        for (int i = found.Count - 1; i >= 0; i--) yield return found[i];
    }

    /// <summary>The filter as the store takes one: what lets it step over spans unread, and then the filter itself.</summary>
    private static SpanPredicate PredicateOf(CompiledFilter filter, SpanBounds bounds)
    {
        SpanPredicate all = new Asked(filter);
        if (bounds.RootOnly)                       all = new AndPredicate(new RootSpanPredicate(true), all);
        if (bounds.LeastDuration is { } least)     all = new AndPredicate(new DurationPredicate(TraceQLOp.Gte, least), all);
        if (bounds.GreatestDuration is { } most)   all = new AndPredicate(new DurationPredicate(TraceQLOp.Lte, most), all);
        if (StatusOf(bounds.Status) is { } status) all = new AndPredicate(new StatusPredicate(TraceQLOp.Eq, status), all);
        if (bounds.Service is { } service)         all = new AndPredicate(new ServicePredicate(TraceQLOp.Eq, service), all);
        return all;
    }

    private static SpanStatusCode? StatusOf(string? name)
    {
        for (var status = SpanStatusCode.Unset; status <= SpanStatusCode.Error; status++)
            if (NameOf(status).Equals(name, StringComparison.OrdinalIgnoreCase)) return status;
        return null;
    }

    /// <summary>A query's filter, asked of the spans of one scan, one after another and all through one row.</summary>
    private sealed class Asked(CompiledFilter filter) : SpanPredicate
    {
        private readonly SpanEvent _row = new();

        public override bool? Evaluate(SpanRecord span) => filter.Matches(RowOf(span, _row));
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
