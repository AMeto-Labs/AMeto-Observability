using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;

namespace Ameto.Testing;

/// <summary>Records as spans in memory, for what takes those.</summary>
internal static class SpansInMemory
{
    public static SpanRun InMemory(this IEnumerable<SpanRecord> spans)
    {
        var rows = new SpanRows();
        foreach (var span in spans) Add(rows, span);
        return rows.All;
    }

    public static void Add(SpanRows rows, SpanRecord span)
    {
        var map      = SpanAttributeReading.BlobOf(span).Span;
        var more     = span.MoreBytes.Span;
        var resource = rows.MakeRoom(span.ServiceName, isServicePooled: true, map, span.ResourceBytes, more);
        rows.Add(HeaderOf(span), span.Name, isNamePooled: true, resource, map, more);
    }

    public static SpanHeader HeaderOf(SpanRecord span) => new()
    {
        TraceId           = span.TraceId,
        SpanId            = span.SpanId,
        ParentSpanId      = span.ParentSpanId,
        StartTimeUnixNano = span.StartTimeUnixNano,
        DurationNanos     = span.DurationNanos,
        Kind              = span.Kind,
        Status            = span.Status,
        HttpStatusCode    = span.HttpStatusCode,
    };

    /// <summary>Has a scan offered these one by one, as those that are in no file yet.</summary>
    public static void OfferTo(this IEnumerable<SpanRecord> spans, SpanScanRun run)
    {
        var some        = spans.InMemory();
        using var draft = new SpanDraft();
        for (int i = 0; i < some.Count; i++) TraceStorageEngine.OfferHot(some, i, run, draft);
    }
}
