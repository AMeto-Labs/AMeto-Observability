using System.Diagnostics.CodeAnalysis;
using Ameto.Core;
using Ameto.Query.Filtering;

namespace Ameto.Query;

/// <summary>
/// A span as a query reads it: a row like an event, with the event's time, ids, service and named values, and the fields of
/// <see cref="SpanFields"/> beside them. A filter, a function, a column and a group need not know which of the two they are
/// asked of.
///
/// <para>What an event has and a span has not — a level, a message, an exception — reads as absent
/// (<see cref="TryReadField"/>), so that <c>from events, spans</c> is one table with nulls where a source has no such field.</para>
/// </summary>
public sealed class SpanEvent : LogEvent
{
    /// <summary>No level there is, so that no test of one holds of a span.</summary>
    private const LogLevel NoLevel = (LogLevel)byte.MaxValue;

    /// <summary>A row of nothing yet, for <see cref="Fill"/>.</summary>
    [SetsRequiredMembers]
    public SpanEvent()
    {
        Id              = default;
        Timestamp       = default;
        Level           = NoLevel;
        MessageTemplate = "";
    }

    /// <summary>
    /// Makes this the row of a span. A scan asks its filter about every span through one of these, filled again and again,
    /// and makes a new one of a span that matched.
    /// </summary>
    /// <param name="service">Empty for a span that was sent without one.</param>
    /// <param name="attributes">The span's attributes, a msgpack map. Read where they lie, not copied.</param>
    /// <returns>This.</returns>
    public SpanEvent Fill(
        ulong traceIdHi, ulong traceIdLo, ulong spanId, ulong parentSpanId, long startUnixNano, long durationNanos,
        string name, string service, string status, string kind, ReadOnlyMemory<byte> attributes)
    {
        Refill(
            new EventId(spanId),   // two rows of one instant are told apart by their ids, whatever ids they are
            new DateTimeOffset(DateTime.UnixEpoch.Ticks + startUnixNano / 100, TimeSpan.Zero),
            name,                  // plain words are looked for in it, as in an event's message
            traceIdHi, traceIdLo, spanId, service.Length > 0 ? service : null, attributes);
        ParentSpanId  = parentSpanId;
        DurationNanos = durationNanos;
        Status        = status;
        Kind          = kind;
        return this;
    }

    public ulong  ParentSpanId  { get; private set; }
    public long   DurationNanos { get; private set; }
    public string Status        { get; private set; } = "";
    public string Kind          { get; private set; } = "";

    /// <summary>What <see cref="SpanFields.Duration"/> is.</summary>
    internal double Milliseconds => DurationNanos / 1e6;

    /// <summary>
    /// The value of a field that is the span's own, or of one only an event has, which is null. False for what is read off a
    /// span as off an event: the fields they share, and an attribute.
    /// </summary>
    internal bool TryReadField(string property, out object? value)
    {
        value = null;
        if (BuiltinFields.TryResolve(property, out var field)) return !SpanFields.Shares(field);
        if (property.Length == 0 || property[0] != '@') return false;
        switch (property)
        {
            case SpanFields.Name:     value = MessageTemplate.Length > 0 ? MessageTemplate : null; return true;
            case SpanFields.Duration: value = Milliseconds; return true;
            case SpanFields.Status:   value = Status; return true;
            case SpanFields.Kind:     value = Kind; return true;
            case SpanFields.Parent:   value = TraceIdHelper.FormatSpanId(ParentSpanId); return true;
            default:                  return false;
        }
    }

    /// <summary>Whether a field of the span's own has a value (<see cref="TryReadField"/>), which is not made; null of what is no such field.</summary>
    internal bool? HasField(string property) => property switch
    {
        SpanFields.Name                                             => MessageTemplate.Length > 0,
        SpanFields.Parent                                           => ParentSpanId != 0,
        SpanFields.Duration or SpanFields.Status or SpanFields.Kind => true,
        _                                                           => null,
    };
}

/// <summary>What a scan of the spans has to say about itself beside the spans it finds.</summary>
public sealed class SpanScanReport
{
    /// <summary>Why spans of the window may be missing, in a sentence; null when none are.</summary>
    public string? PartialReason { get; private set; }

    /// <summary>The first reason is the one said.</summary>
    public void Lacks(string reason) => PartialReason ??= reason;
}

/// <summary>
/// Where the spans of a query come from. The language does not know the trace store, which is built beside it: the server,
/// which has both, puts one under the other.
/// </summary>
public interface ISpanSource
{
    /// <summary>
    /// The spans of the window that <paramref name="filter"/> matches, newest first, until the caller has enough. A
    /// cancellation ends the scan where it is, without an exception.
    /// </summary>
    /// <param name="reads">What the caller looks at of the spans (<see cref="QueryRequest.PropertiesRead"/>): they may come without their other attributes.</param>
    /// <param name="count">How many the caller may take.</param>
    IAsyncEnumerable<SpanEvent> ScanAsync(
        CompiledFilter filter, IReadOnlyCollection<string>? reads, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int count,
        SpanScanReport report, CancellationToken ct);

    /// <summary>
    /// The same spans for a reader that has to see all of them and keeps none, as a table that counts them does: each shown to
    /// <paramref name="take"/>, in no promised order, until it answers false.
    ///
    /// <para>The row may be one and the same, filled again for each span: a value read off it stays, the row does not. A source
    /// that has nothing better scans.</para>
    /// </summary>
    ValueTask FoldAsync(
        CompiledFilter filter, IReadOnlyCollection<string>? reads, DateTimeOffset? fromUtc, DateTimeOffset? toUtc,
        Func<SpanEvent, bool> take, SpanScanReport report, CancellationToken ct) =>
        ShowAsync(ScanAsync(filter, reads, fromUtc, toUtc, int.MaxValue, report, ct), take);

    /// <summary>Shows <paramref name="take"/> what a scan finds.</summary>
    protected internal static async ValueTask ShowAsync(IAsyncEnumerable<SpanEvent> spans, Func<SpanEvent, bool> take)
    {
        await foreach (var span in spans.ConfigureAwait(false))
            if (!take(span)) return;
    }
}
