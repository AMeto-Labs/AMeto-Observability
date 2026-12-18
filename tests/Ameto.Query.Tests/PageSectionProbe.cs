using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Query.Tests;

/// <summary>
/// A page-index section asked by a test the way <see cref="QueryExecutor"/> asks one: the filter's
/// question for the section's shape (<see cref="QueryExecutor.PageQuestions"/>), then the pages it
/// leaves (<see cref="PageIndexSection.Narrow"/>). The sections built here hold ONE ROW A PAGE,
/// so a page's number is its row's, and "the pages left" reads as "the rows the index did not
/// rule out" — which lets a test built by hand say which rows an answer names.
/// </summary>
internal static class PageSectionProbe
{
    /// <summary>The section over every row of a frozen hot tier, in the tier's own order, one row a page.</summary>
    public static byte[] OneRowAPage(
        HotTierSegment hot, StringInternPool pool, int depth = IndexingOptions.DefaultMaxPropertyFlattenDepth) =>
        OneRowAPage(hot, pool, depth, out _);

    /// <summary>The same, and how many exception payloads the walk could not read (<see cref="PageIndexBuilder.MalformedExceptionPayloads"/>).</summary>
    public static byte[] OneRowAPage(HotTierSegment hot, StringInternPool pool, int depth, out long malformedExceptions)
    {
        using var builder = new PageIndexBuilder(depth);
        var  source  = new HotTierEventSource(hot, pool);
        uint ordinal = 0;
        while (source.TryReadNext(out var ev))
        {
            builder.Add(ordinal++, in ev);
            builder.EndPage();
        }
        byte[] section = builder.Serialise();
        malformedExceptions = builder.MalformedExceptionPayloads;
        return section;
    }

    /// <summary>
    /// The pages a filter leaves to read, in order — and null when the section is asked nothing.
    /// The executor reads the group whole on either, and a test has to tell them apart: "asked
    /// nothing" is the filter's doing, "every page" is the section's answer.
    /// </summary>
    public static int[]? PagesFor(
        ReadOnlySpan<byte> section, int pages, CompiledFilter filter, IReadOnlyCollection<LogLevel>? levels = null)
    {
        Assert.True(PageIndexSection.TryOpen(section, pages, out var index), "the section does not open");
        var question = new QueryExecutor.PageQuestions(filter, LevelHints(levels)).For(index.Shape);
        return question.AsksNothing ? null : Left(in index, question, pages);
    }

    /// <summary>
    /// The pages that hold a value under a bucket, asked of the bucket by its own name and through
    /// no filter. A bucket the section does not know leaves every page: it says nothing of it.
    /// </summary>
    public static int[] PagesHolding(ReadOnlySpan<byte> section, int pages, string bucket, object? value)
    {
        Assert.True(PageIndexSection.TryOpen(section, pages, out var index), "the section does not open");
        var question = PageIndexQuestion.Build(index.Shape, [(bucket, value)], false, null, null, []);
        Assert.False(question.AsksNothing, $"({bucket}, {value}) asks the section nothing");
        return Left(in index, question, pages);
    }

    private static int[] Left(in PageIndexSection index, PageIndexQuestion question, int pages)
    {
        var bits = new ulong[(pages + 63) >> 6];
        int left = index.Narrow(question, bits);

        var held = new List<int>(left);
        for (int p = 0; p < pages; p++)
            if ((bits[p >> 6] & (1UL << (p & 63))) != 0) held.Add(p);
        Assert.Equal(left, held.Count);
        return [.. held];
    }

    /// <summary>A level set as the executor hands it to the index: one hint a level.</summary>
    private static (string, object?)[][]? LevelHints(IReadOnlyCollection<LogLevel>? levels)
    {
        if (levels is not { Count: > 0 }) return null;

        var hints = new (string, object?)[levels.Count][];
        int i = 0;
        foreach (var level in levels) hints[i++] = [(ClefFields.Level, level.ToSeqString())];
        return hints;
    }
}
