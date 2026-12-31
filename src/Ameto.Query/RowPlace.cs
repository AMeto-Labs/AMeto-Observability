using Ameto.Core;

namespace Ameto.Query;

/// <summary>
/// Where a row stands among those of a scan, which come newest first: by its time, and at one time an event before a span,
/// then by the ids. So what goes by it, the newest row of a group, its first and its last value, the order of rows whose
/// keys are alike, is the same however the rows were read, and tells nothing of what their keys are. The id of a span alone
/// does not do: those of two traces may have the same one. Only spans of one trace that came without an id, at one time, share
/// a place.
///
/// <para>There is one beside every value that is kept, so it is as short as that can be said.</para>
/// </summary>
internal readonly record struct RowPlace : IComparable<RowPlace>
{
    private readonly long  _when;      // twice the ticks, and one more of an event
    private readonly ulong _id;
    private readonly ulong _trace;     // of a span: a number made of both halves of the trace's id

    private RowPlace(long when, ulong id, ulong trace) => (_when, _id, _trace) = (when, id, trace);

    /// <summary>Before every row there is.</summary>
    public static RowPlace None => new(long.MinValue, 0, 0);

    public long Ticks => _when >> 1;

    public static RowPlace Of(LogEvent ev) => ev is SpanEvent
        ? new(ev.Timestamp.UtcTicks << 1, ev.Id.RawValue, ev.TraceIdLo + ev.TraceIdHi * 0x9E3779B97F4A7C15UL)
        : OfEvent(ev.Timestamp.UtcTicks, ev.Id.RawValue);

    /// <summary>The same of an event that is a row of a page.</summary>
    public static RowPlace OfEvent(long ticks, ulong id) => new(ticks << 1 | 1, id, 0);

    public int CompareTo(RowPlace other) =>
        _when != other._when ? _when.CompareTo(other._when)
        : _id != other._id   ? _id.CompareTo(other._id)
                             : _trace.CompareTo(other._trace);
}
