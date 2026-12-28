using Ameto.Core;

namespace Ameto.Query;

/// <summary>
/// Where a row stands among those of a scan, which come newest first: by its time, and at one time an event before a span,
/// then by the ids. So what goes by it, the newest row of a group, its first and its last value, the order of rows whose
/// keys are alike, is the same however the rows were read, and tells nothing of what their keys are. An id alone does not
/// do: spans of two traces may have the same one. Only spans of one trace that came without an id, at one time, share a place.
/// </summary>
internal readonly record struct RowPlace(long Ticks, bool IsEvent, ulong Id, ulong TraceIdHi, ulong TraceIdLo) : IComparable<RowPlace>
{
    public static RowPlace Of(LogEvent ev) => new(ev.Timestamp.UtcTicks, ev is not SpanEvent, ev.Id.RawValue, ev.TraceIdHi, ev.TraceIdLo);

    /// <summary>The same of an event that is a row of a page.</summary>
    public static RowPlace OfEvent(long ticks, ulong id) => new(ticks, IsEvent: true, id, 0, 0);

    public int CompareTo(RowPlace other) =>
        (Ticks, IsEvent, Id, TraceIdHi, TraceIdLo).CompareTo((other.Ticks, other.IsEvent, other.Id, other.TraceIdHi, other.TraceIdLo));
}
