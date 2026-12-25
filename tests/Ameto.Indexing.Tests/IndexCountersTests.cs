using System.Text;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Testing;
using Xunit;

namespace Ameto.Indexing.Tests;

/// <summary>
/// What the index builders of a process count for an operator (<see cref="IndexCounters"/>,
/// <c>/api/diagnostics</c>): the two places where an index is bounded and says less than it
/// might — a page with more entries than its filters are sized for, and a group with more
/// properties than its lists hold. Neither is an error and neither is logged; a count that grows
/// says which events to look at when a search reads more pages than it should.
/// </summary>
public sealed class IndexCountersTests
{
    private static byte[] Props(params (string Key, object? Value)[] fields) => ExceptionShapes.MapBytes(fields);

    private static void AddPage(PageIndexBuilder builder, ref uint ordinal, params byte[][] rows)
    {
        foreach (byte[] row in rows)
        {
            var ev = new SegmentEventRef(new EventId(0u, ordinal).RawValue, 1_000 + ordinal, LogLevel.Information, 0, 0, 0,
                                         "request handled", null, row);
            builder.Add(ordinal++, in ev);
        }
        builder.EndPage();
    }

    private static byte[][] RowsOfDistinctText(int seed, int count)
    {
        var rng  = new Random(seed);
        var rows = new byte[count][];
        var text = new StringBuilder(30);
        for (int i = 0; i < count; i++)
        {
            text.Clear();
            while (text.Length < 30) text.Append((char)('a' + rng.Next(26)));
            rows[i] = Props(("Id", text.ToString()), ("N", i));
        }
        return rows;
    }

    /// <summary>
    /// An overfull page is counted once, by the builder that ended it, in the count every builder
    /// of the process shares; a page within the bound is not.
    /// </summary>
    [Fact]
    public void OverfullPagesAreCountedAcrossTheBuildersOfAProcess()
    {
        var counters = new IndexCounters();
        Assert.Equal(0, counters.OverfullPages);

        for (int b = 0; b < 2; b++)
        {
            using var builder = new PageIndexBuilder(counters: counters) { MaxPageEntries = 64 };
            uint ordinal = 0;
            AddPage(builder, ref ordinal, RowsOfDistinctText(b, 1));      // a row: a few entries
            AddPage(builder, ref ordinal, RowsOfDistinctText(b, 40));     // forty rows of text of their own: hundreds
            AddPage(builder, ref ordinal, RowsOfDistinctText(b, 1));
            Assert.Equal(1, builder.OverfullPages);
            Assert.Equal(b + 1, counters.OverfullPages);
            builder.Serialise();
        }
        Assert.Equal(2, counters.OverfullPages);
        Assert.Equal(0, counters.GroupsWithCutLists);

        // A builder that stands alone counts its own and nothing else's.
        using var alone = new PageIndexBuilder { MaxPageEntries = 64 };
        uint at = 0;
        AddPage(alone, ref at, RowsOfDistinctText(9, 40));
        Assert.Equal(1, alone.OverfullPages);
        Assert.Equal(2, counters.OverfullPages);
    }

    /// <summary>
    /// A group whose list of properties was cut short is counted once, when its section is
    /// written; a group whose lists are whole is not.
    /// </summary>
    [Fact]
    public void AGroupWhoseListsWereCutIsCountedWhenItIsWritten()
    {
        var counters = new IndexCounters();

        using (var whole = new PageIndexBuilder(counters: counters))
        {
            uint ordinal = 0;
            AddPage(whole, ref ordinal, RowsOfDistinctText(1, 10));
            whole.Serialise();
        }
        Assert.Equal(0, counters.GroupsWithCutLists);

        using (var cut = new PageIndexBuilder(counters: counters))
        {
            // A property of its own on every row, one more than a list holds.
            var rows = new byte[PageIndexFormat.MaxListed + 1][];
            for (int r = 0; r < rows.Length; r++) rows[r] = Props(("P" + r, "v"));
            uint ordinal = 0;
            AddPage(cut, ref ordinal, rows);
            Assert.Equal(0, counters.GroupsWithCutLists);   // not before the group is written
            byte[] section = cut.Serialise();
            Assert.True(PageIndexSection.TryOpen(section, 1, out var index));
            Assert.False(index.ListsEveryName);
        }
        Assert.Equal(1, counters.GroupsWithCutLists);

        // Either list is enough. One property, a map with a key of its own on every row: the keys under it are more
        // than the list of buckets holds, and the list of properties has the one.
        using (var values = new PageIndexBuilder(counters: counters))
        {
            var rows = new byte[PageIndexFormat.MaxListed + 1][];
            for (int r = 0; r < rows.Length; r++) rows[r] = Props(("P", Props(("k" + r, "v"))));
            uint ordinal = 0;
            AddPage(values, ref ordinal, rows);
            byte[] section = values.Serialise();
            Assert.True(PageIndexSection.TryOpen(section, 1, out var index));
            Assert.True(index.ListsEveryName);
            Assert.False(index.ListsEveryBucket);
        }
        Assert.Equal(2, counters.GroupsWithCutLists);
        Assert.Equal(0, counters.OverfullPages);
    }
}
