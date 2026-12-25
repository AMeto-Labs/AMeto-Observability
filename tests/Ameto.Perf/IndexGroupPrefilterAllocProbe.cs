using Ameto.Core;
using Ameto.Query;
using Ameto.Query.Tests;   // QuerySegmentFixtures, compiled in from the query suite (see .csproj)
using Ameto.Storage;
using Xunit;
using Xunit.Abstractions;

namespace Ameto.Perf;

/// <summary>
/// What the per-group prefilter SAVES, over the same segment
/// <c>Ameto.Query.Tests.IndexGroupPrefilterTests</c> asserts correctness on.
///
/// <para>These stayed out of the functional suite deliberately. Both compare two readings of
/// <c>GC.GetTotalAllocatedBytes</c> — a process-wide counter — against a hard ratio, so they
/// fail for reasons that have nothing to do with the prefilter: a background collection, a
/// machine under load, another class allocating in the window. That is the right trade for a
/// number you go and read, and the wrong one for a gate on every commit.</para>
/// </summary>
public sealed class IndexGroupPrefilterAllocProbe : IAsyncLifetime
{
    private const int Events = QuerySegmentFixtures.GroupedEvents;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-groupalloc-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;
    private StorageEngine _engine  = null!;
    private QueryExecutor _query   = null!;
    private string        _segPath = null!;

    public IndexGroupPrefilterAllocProbe(ITestOutputHelper o) => _out = o;

    public async Task InitializeAsync() =>
        (_engine, _query, _segPath, _) = await QuerySegmentFixtures.GroupedSegmentAsync(_dir);

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>
    /// The selectivity claim. A unique value is in one page of one group: every other group is
    /// dropped on its page index, unread, and of the group that holds it one page is opened.
    /// Allocation is the proxy: what is not read is not decoded into rows.
    ///
    /// <para>This fixture shrinks the group budget to a test value, so its groups are far
    /// smaller than a production file's and the ratio it prints is not a production number.</para>
    /// </summary>
    [Fact]
    public async Task AUniqueValueCostsFarLessThanReadingTheSegment()
    {
        await RunAsync("OrderId = 'order-4321'");   // warm
        await RunAsync(null);

        // Process-wide, not per-thread: the prefilter runs under Parallel.ForEachAsync, so
        // GetAllocatedBytesForCurrentThread misses exactly the work being measured. The
        // assembly disables test parallelisation, so this counter is attributable.
        long b0 = GC.GetTotalAllocatedBytes(precise: true);
        await RunAsync("OrderId = 'order-4321'");
        long hinted = GC.GetTotalAllocatedBytes(precise: true) - b0;

        long b1 = GC.GetTotalAllocatedBytes(precise: true);
        await RunAsync(null);
        long full = GC.GetTotalAllocatedBytes(precise: true) - b1;

        _out.WriteLine($"groups            : {QuerySegmentFixtures.GroupCountOf(_segPath)}");
        _out.WriteLine($"unique-value query: {hinted / 1024.0:F0} KB");
        _out.WriteLine($"unfiltered read   : {full / 1024.0:F0} KB   ({(double)full / hinted:F1}x)");

        Assert.True(hinted * 3 < full,
            $"per-group prefilter is not narrowing: {hinted} B for one row vs {full} B for {Events}");
    }

    /// <summary>
    /// An unfiltered query must not pay for grouping. It takes the passthrough path — no
    /// segment is even opened during prefiltering — so a small page must still cost a small
    /// fraction of a full read.
    /// </summary>
    [Fact]
    public async Task AnUnfilteredPageDoesNotPayForTheGroups()
    {
        await RunAsync(null, count: 5);
        await RunAsync(null);

        long b0 = GC.GetTotalAllocatedBytes(precise: true);
        await RunAsync(null, count: 5);
        long page = GC.GetTotalAllocatedBytes(precise: true) - b0;

        long b1 = GC.GetTotalAllocatedBytes(precise: true);
        await RunAsync(null);
        long full = GC.GetTotalAllocatedBytes(precise: true) - b1;

        _out.WriteLine($"page of 5      : {page / 1024.0:F0} KB");
        _out.WriteLine($"full read      : {full / 1024.0:F0} KB   ({(double)full / page:F1}x)");
        Assert.True(page * 10 < full, $"an unfiltered page got expensive: {page} B vs {full} B");
    }

    /// <summary>
    /// A search for exceptions over a segment that holds none — every Information segment of a
    /// level-split store. <c>has(@x)</c> asks the index's marker, which no page of any group
    /// holds, and each group is dropped unread: no page is opened. The same question spelled so
    /// that the hint does not recognise it (<c>not not has(@x)</c>) opens the pages to find that
    /// no row matches.
    ///
    /// <para>The pages are what the marker saves, and they are what is counted. It used to be
    /// the rows as well: the scan built every one to ask it, at three times the marker's
    /// allocation and more. A page now says of its own rows that none has an exception, so the
    /// scan builds none either, and the two allocations are printed to be read, not compared.</para>
    /// </summary>
    [Fact]
    public async Task ASearchForExceptionsDoesNotReadTheGroupsThatHoldNone()
    {
        const string Asked = "has(@x)", Scanned = "not not has(@x)";

        Assert.Empty(await RunAsync(Asked));     // warm — and the premise: no row has one
        Assert.Empty(await RunAsync(Scanned));

        long p0 = SegmentReader.PagesOpened, r0 = SegmentReader.RowsMaterialised, b0 = GC.GetTotalAllocatedBytes(precise: true);
        await RunAsync(Asked);
        long asked = GC.GetTotalAllocatedBytes(precise: true) - b0;
        long askedPages = SegmentReader.PagesOpened - p0, askedRows = SegmentReader.RowsMaterialised - r0;

        long p1 = SegmentReader.PagesOpened, r1 = SegmentReader.RowsMaterialised, b1 = GC.GetTotalAllocatedBytes(precise: true);
        await RunAsync(Scanned);
        long scanned = GC.GetTotalAllocatedBytes(precise: true) - b1;
        long scannedPages = SegmentReader.PagesOpened - p1, scannedRows = SegmentReader.RowsMaterialised - r1;

        _out.WriteLine($"groups              : {QuerySegmentFixtures.GroupCountOf(_segPath)}");
        _out.WriteLine($"has(@x), by marker  : {asked / 1024.0:F0} KB, {askedPages} pages opened, {askedRows} rows built");
        _out.WriteLine($"the same, by a scan : {scanned / 1024.0:F0} KB, {scannedPages} pages opened, {scannedRows} rows built");

        Assert.True(askedPages == 0, $"the exception marker is not dropping groups: {askedPages} pages opened for {Events} rows with no exception");
        Assert.True(scannedPages >= QuerySegmentFixtures.GroupCountOf(_segPath), $"the scan opened {scannedPages} pages: it is no scan to hold the marker against");
        Assert.Equal(0, askedRows);
        Assert.Equal(0, scannedRows);
    }

    private Task<List<LogEvent>> RunAsync(string? filter, int count = Events + 10) =>
        QuerySegmentFixtures.RunAsync(_query, filter, count);
}
