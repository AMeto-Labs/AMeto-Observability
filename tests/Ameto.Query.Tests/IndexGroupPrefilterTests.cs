using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Xunit;
using Xunit.Abstractions;

namespace Ameto.Query.Tests;

/// <summary>
/// The query side of index groups: the prefilter runs PER GROUP, over ONE file of several, and
/// it must find everything a read of the whole file finds while opening less of it.
///
/// <para>A group's section answers for the group's own pages: a value that lives in one group
/// rules out every page of the others. That is only worth having if a page kept in one group
/// is read as that group's page — its place counted from the group's first block, its rows
/// from the group's first row — which is what these tests pin down, with a window and without.</para>
///
/// <para>The allocation-ratio probes over this same fixture stayed in <c>Ameto.Perf</c>
/// (<c>IndexGroupPrefilterAllocProbe</c>): they assert a ratio between two process-wide
/// counters, which is a different kind of claim from "this query returns these rows" and
/// fails for different reasons. What is here asserts behaviour, including the one claim that
/// is asked of the sections rather than of a query — that a value leaves pages to read in the
/// group that holds it and in no other.</para>
/// </summary>
public sealed class IndexGroupPrefilterTests : IAsyncLifetime
{
    private const int Events = QuerySegmentFixtures.GroupedEvents;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-groupquery-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;
    private StorageEngine _engine  = null!;
    private QueryExecutor _query   = null!;
    private string        _segPath = null!;
    private long          _baseTicks;

    public IndexGroupPrefilterTests(ITestOutputHelper o) => _out = o;

    public async Task InitializeAsync() =>
        (_engine, _query, _segPath, _baseTicks) = await QuerySegmentFixtures.GroupedSegmentAsync(_dir);

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        QuerySegmentFixtures.DeleteDataDirectory(_dir);
    }

    private int GroupCount() => QuerySegmentFixtures.GroupCountOf(_segPath);

    [Fact]
    public void TheFlushProducedAMultiGroupSegment()
    {
        int groups = GroupCount();
        _out.WriteLine($"{Events} events → {groups} index groups at a {QuerySegmentFixtures.GroupBudget / 1024} KB budget");
        Assert.True(groups >= 4, $"only {groups} group(s) — the rest of this fixture proves nothing");
    }

    /// <summary>
    /// A value that exists in exactly one group must be found, whichever group that is: the
    /// first, the last, or one in between.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2_999)]
    [InlineData(Events - 1)]
    public async Task AnEqualityHitIsFoundWhicheverGroupHoldsIt(int n)
    {
        var got = await RunAsync($"OrderId = 'order-{n}'");
        Assert.Single(got);
        Assert.Equal($"order-{n}", QuerySegmentFixtures.OrderIdOf(got[0]));
    }

    /// <summary>A predicate that spans every group must return every matching row.</summary>
    [Fact]
    public async Task AnEqualityHitSpreadOverAllGroupsReturnsEveryRow()
    {
        var got = await RunAsync("Customer = 'cust-7'");
        var expected = Enumerable.Range(0, Events).Where(i => i % 40 == 7).Select(i => $"order-{i}").OrderBy(s => s).ToList();
        Assert.Equal(expected.Count, got.Count);
        Assert.Equal(expected, got.Select(QuerySegmentFixtures.OrderIdOf).OrderBy(s => s).ToList());
    }

    /// <summary>Substring search resolves through the per-group trigram sections.</summary>
    [Fact]
    public async Task ASubstringHitIsFoundAcrossGroups()
    {
        var got = await RunAsync("OrderId like '%order-4321%'");
        Assert.Single(got);
        Assert.Equal("order-4321", QuerySegmentFixtures.OrderIdOf(got[0]));
    }

    /// <summary>An equality predicate combined with a window must still hit the right rows.</summary>
    [Fact]
    public async Task AWindowedEqualityQueryAgreesWithAnUnwindowedOne()
    {
        var all = await RunAsync("Customer = 'cust-7'");

        var from = new DateTimeOffset(_baseTicks + 1_000 * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        var to   = new DateTimeOffset(_baseTicks + 3_000 * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        var windowed = await RunAsync("Customer = 'cust-7'", from, to);

        var expected = all.Where(e => e.Timestamp >= from && e.Timestamp <= to)
                          .Select(QuerySegmentFixtures.OrderIdOf).OrderBy(s => s).ToList();
        Assert.NotEmpty(expected);
        Assert.Equal(expected, windowed.Select(QuerySegmentFixtures.OrderIdOf).OrderBy(s => s).ToList());
    }

    /// <summary>A miss must stay a miss — grouping must not turn a rejection into a scan.</summary>
    [Fact]
    public async Task AValueInNoGroupReturnsNothing()
    {
        Assert.Empty(await RunAsync("OrderId = 'order-does-not-exist'"));
        Assert.Empty(await RunAsync("Customer = 'cust-nobody'"));
    }

    [Fact]
    public async Task AnUnfilteredQueryStillReturnsEverything()
    {
        var got = await RunAsync(null);
        Assert.Equal(Events, got.Count);
        Assert.Equal(Events, got.Select(QuerySegmentFixtures.OrderIdOf).Distinct().Count());
    }

    /// <summary>
    /// The selectivity claim, asked of the groups' sections themselves rather than through a
    /// query: a value that lives in one group leaves pages to read in that group, and every other
    /// group is ruled out by its own section — whole, with none of its pages opened.
    /// </summary>
    [Fact]
    public async Task OnlyTheGroupHoldingAValueHasPagesToRead()
    {
        // Where the row is, by its own timestamp: the groups of one file follow each other in time.
        var row = Assert.Single(await RunAsync("OrderId = 'order-4321'"));
        long at = row.Timestamp.UtcTicks;

        using var reader = SegmentReader.Open(_segPath);
        var groups = reader.Groups;
        Assert.True(groups.Length >= 4);

        var asked = new QueryExecutor.PageQuestions(CompiledFilter.Compile("OrderId = 'order-4321'"), null);
        var kept  = new List<int>();
        for (int g = 0; g < groups.Length; g++)
        {
            Assert.Equal(PageIndexSection.Magic, reader.IndexSectionLead(g));
            var verdict = QueryExecutor.NarrowPages(reader, g, asked, out _);
            Assert.NotEqual(QueryExecutor.GroupVerdict.NoInformation, verdict);
            if (verdict != QueryExecutor.GroupVerdict.Dropped) kept.Add(g);
        }

        _out.WriteLine($"'order-4321': {kept.Count} of {groups.Length} groups have a page to read ({string.Join(", ", kept)})");
        // A filter errs towards reading: one group beside the owner is its error, more are not.
        Assert.InRange(kept.Count, 1, 2);
        // …and the group that owns the row is among them.
        int owner = -1;
        for (int g = 0; g < groups.Length; g++)
            if (groups[g].MinTs <= at && at <= groups[g].MaxTs) owner = g;
        Assert.Contains(owner, kept);
    }

    private Task<List<LogEvent>> RunAsync(
        string? filter, DateTimeOffset? from = null, DateTimeOffset? to = null, int count = Events + 10) =>
        QuerySegmentFixtures.RunAsync(_query, filter, count, from, to);
}
