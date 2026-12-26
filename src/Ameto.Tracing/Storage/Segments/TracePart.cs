namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// What an outline in a file is of: a trace, or a part of one that knows nothing of the others (<see cref="TraceJoin"/>).
///
/// <para>A trace that goes on has an outline in every file it goes on in. WHERE TWO OF THEM MEET IN TIME THE NEWER ONE IS GONE BY:
/// it has all there was when it was made, though the older one may count more, as some of that has gone with its term. So an outline
/// is gone by when no newer one meets it, be that gone by itself or not. Who has met all that meet it knows, in whatever order they came.</para>
///
/// <para>Mostly the newer one is of all the time of the older one, and that is of no more use then: whatever it meets, the newer one meets
/// too. It is not so when the newer one was made of the rows there were (<see cref="TraceJoin"/>) and the first of the trace had gone: it begins later.</para>
/// </summary>
/// <param name="Made">The file it was made for, <see cref="TraceOutline.Generation"/>.</param>
/// <param name="Spans">How many it counts.</param>
/// <param name="First">When the first of them started.</param>
/// <param name="Last">And the last.</param>
internal readonly record struct TracePart(long Made, long Spans, long First, long Last)
{
    public bool Meets(long from, long to) => First <= to && Last >= from;

    public bool IsOfAll(long from, long to) => First <= from && Last >= to;

    /// <summary>Two that were made at once are told apart by what they say.</summary>
    public bool IsNewerThan(in TracePart other) => (Made, Spans, Last, First).CompareTo((other.Made, other.Spans, other.Last, other.First)) > 0;

    /// <summary>Whether the other one is of no use beside this, or says the same.</summary>
    public bool IsForAllOf(in TracePart other) => IsOfAll(other.First, other.Last) && !other.IsNewerThan(in this);
}
