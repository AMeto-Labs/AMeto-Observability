namespace Ameto.Storage;

/// <summary>
/// Which rows a merge leaves out of its output: the one way a segment file loses some of its
/// events and keeps the rest. A file is never changed; it is written again without them, through
/// the merge's own commit (see <c>StorageEngine.MergeSourcesAsync</c>).
///
/// <para>One instance is one merge's: it counts what it left out, and the merge publishes only
/// when what it wrote and what it left out add up to what its sources hold. Not thread-safe — a
/// merge reads its rows on one thread.</para>
/// </summary>
internal abstract class MergeRowDrop
{
    /// <summary>How many rows <see cref="Take"/> has left out.</summary>
    public long Dropped { get; private set; }

    /// <summary>
    /// How many rows the merge is to leave out, when another reading of its source has counted
    /// them: a merge that would leave out another number publishes nothing
    /// (<see cref="RewriteRefusedException"/>). Null: nothing counted them.
    /// </summary>
    public long? Expected { get; init; }

    /// <summary>Whether the row is left out. Asked once of every row of every source, in the merge's order.</summary>
    protected abstract bool Drops(in SegmentEventRef ev);

    /// <summary><see cref="Drops"/>, counted.</summary>
    internal bool Take(in SegmentEventRef ev)
    {
        if (!Drops(in ev)) return false;
        Dropped++;
        return true;
    }
}

/// <summary>A rewrite that would leave out another number of rows than was counted for it. Nothing is published.</summary>
internal sealed class RewriteRefusedException(string message) : Exception(message);

/// <summary>
/// A source's rows less the ones a <see cref="MergeRowDrop"/> names.
///
/// <para>Deliberately not an <see cref="IReadyPageSource"/>: the writer moves a ready page as the
/// bytes it is, and a page that holds a row to leave out cannot be moved — nor, as things stand,
/// can it be told from one that does not without reading its rows. So every page of the output is
/// packed anew from its rows. Each row that stays is handed on as its source gave it: the same
/// id, time, level, trace, template, service and the same bytes of its properties and exception.</para>
/// </summary>
internal sealed class RowsLeftSource(ISegmentEventSource inner, MergeRowDrop drop) : ISegmentEventSource
{
    public bool TryReadNext(out SegmentEventRef ev)
    {
        while (inner.TryReadNext(out ev))
            if (!drop.Take(in ev)) return true;
        return false;
    }
}
