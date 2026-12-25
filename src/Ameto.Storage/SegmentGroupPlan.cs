namespace Ameto.Storage;

/// <summary>
/// What a query has decided about the index groups of one segment, asked for a group at a time
/// by the read that walks them (<see cref="SegmentReader.ReadGroupsAsync"/>).
///
/// <para>An interface and not a list, so that the answer for a group need not outlive its
/// reading, nor exist before it: <see cref="Read"/> is called at most once per group, in the
/// order the read walks them, from the thread that drives the read, and only for groups it gets
/// to — a plan may let go of an answer as it gives it, and a read that ends first never asks.</para>
/// </summary>
public interface ISegmentGroupPlan
{
    /// <summary>What to read of group <paramref name="group"/> (an index into <see cref="SegmentReader.Groups"/>).</summary>
    GroupRead Read(int group);
}

/// <summary>
/// One group's part in a read: none of it, all of it, or some of its pages. The three answers a
/// group's index can give about a filter, carried as what they are — "all of it" is a state here
/// and not a set with every bit on.
/// </summary>
public readonly struct GroupRead
{
    private enum Part : byte { None, Whole, Paged }

    private readonly Part _part;

    private GroupRead(Part part, ReadOnlyMemory<ulong> pages = default)
    {
        _part = part;
        Pages = pages;
    }

    /// <summary>Nothing of the group is read. The default value, so an unset slot reads nothing.</summary>
    public static GroupRead Skip => default;

    /// <summary>Every row of the group is read.</summary>
    public static GroupRead Whole => new(Part.Whole);

    /// <summary>
    /// Only the pages whose bit is set in <paramref name="pages"/>: bit <c>i</c> stands for the
    /// group's <c>i</c>-th block, in file order. Every row of such a page is read — and put to the
    /// read's row filter, if it has one — and no other block of the group is opened.
    ///
    /// <para>What an index of page granularity gives: it cannot name a row, only say which pages
    /// cannot hold one. A set too short for the group's blocks reads the blocks it does not
    /// reach as left out. Read-only memory: the set is the caller's, lent for the read.</para>
    /// </summary>
    public static GroupRead OnlyPages(ReadOnlyMemory<ulong> pages) => new(Part.Paged, pages);

    /// <summary>True for <see cref="Skip"/>.</summary>
    public bool IsSkip => _part == Part.None;

    /// <summary>True for a read of some pages of the group (<see cref="OnlyPages"/>).</summary>
    public bool IsPaged => _part == Part.Paged;

    /// <summary>The pages of an <see cref="OnlyPages"/> read; empty otherwise.</summary>
    public ReadOnlyMemory<ulong> Pages { get; }

    /// <summary>Whether a read of this kind opens the group's <paramref name="block"/>-th block.</summary>
    public bool Opens(int block)
    {
        if (_part != Part.Paged) return _part != Part.None;
        var pages = Pages.Span;
        return (uint)(block >> 6) < (uint)pages.Length && (pages[block >> 6] & (1UL << (block & 63))) != 0;
    }
}
