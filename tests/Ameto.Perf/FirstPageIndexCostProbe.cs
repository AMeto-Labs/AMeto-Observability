using System.Diagnostics;
using Ameto.Core;
using Ameto.Query;
using Ameto.Query.Tests;   // QuerySegmentFixtures, compiled in from the query suite (see .csproj)
using Ameto.Storage;
using Xunit;
using Xunit.Abstractions;

namespace Ameto.Perf;

/// <summary>
/// What the FIRST PAGE of an indexed filter costs, next to the same page read by a plain scan —
/// which is what a page ought to cost: about what it reads.
///
/// <para>The prefilter works a batch of segments before the first row is returned
/// (<c>QueryExecutor.PrefilterParallelism</c>, eight at its cap), and what it does for an index
/// group it does for every group of every segment in the batch, most of which a page never
/// reads. So whatever asking a group costs, a page pays it several times over, and it must not
/// follow the group's size. It once did: the index named ROWS, a group answered an equality
/// with the list of the rows it named, and a page paid twelve to sixteen bytes for each row
/// named in groups it never read — four times the rows in a group, 3.2-3.9 times the page.</para>
///
/// <para>A group's index names PAGES now. Asked a question it clears bits in a word or two, one
/// bit a page (<c>QueryExecutor.NarrowPages</c>), and builds nothing whose size follows the
/// rows. What a page pays over its plain scan is opening the batch's segments, which a plain
/// scan opens one of, and renting each group's section to ask it.</para>
///
/// <para>MEASURED (Release, a page of 50, KB allocated — the least of five runs). Eight
/// one-group segments of Error rows, half of them with an exception, at two group sizes, and
/// the 80 000 rows of the first as ONE segment of eight groups, the shape compaction leaves a
/// day in:</para>
/// <code>
///                          10 000 rows a group    40 000 rows a group    one segment, 8 groups
///                             plain    asked         plain    asked         plain    asked
///   has(@x)                     91      101            92      107            92       95
///   @l = 'Error'                16       29            17       42            17       22
///   levels=Error                16       26            17       33            17       20
///   Lane = 'even'               52       61            53       68            53       55
///   @mt like '%settle%'         16       28            17       34            17       22
/// </code>
/// <para>Four times the rows in a group adds 5 to 13 KB to an asked page: a larger section to
/// rent, eight times over.</para>
///
/// <para>WHAT IS ASSERTED, loosely: that a page costs less, over its plain scan, than ONE
/// four-byte copy of the rows the question names in its batch — the yardstick the lists were
/// measured by, kept because it follows the group's size and what is measured must not. And
/// the rows: each asking returns the page the plain scan does.</para>
///
/// <para>TIME is printed and never asserted, and on a machine doing anything else it says
/// little: a page is a millisecond or two. It is the least of the runs, like the bytes.</para>
/// </summary>
public sealed class FirstPageIndexCostProbe(ITestOutputHelper output) : IAsyncLifetime
{
    private const int Page = 50;
    private const int Runs = 5;

    private readonly string              _root    = Path.Combine(Path.GetTempPath(), "ameto-firstpage-" + Guid.NewGuid().ToString("N"));
    private readonly List<StorageEngine> _engines = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var engine in _engines) await engine.DisposeAsync();
        QuerySegmentFixtures.DeleteDataDirectory(_root);
    }

    /// <summary>
    /// One question put to the store two ways: as the index hears it, and spelled so that no
    /// hint recognises it — the plain scan the page is compared with. <paramref name="Named"/>
    /// is the share of each group's rows the question names.
    /// </summary>
    private sealed record Question(string Name, string? Filter, LogLevel? Level, string? Scanned, double Named);

    private static readonly Question[] Questions =
    [
        new("has(@x), half the rows",       "has(@x)",               null,           "not not has(@x)",       0.5),
        new("@l = 'Error', every row",      "@l = 'Error'",          null,           null,                    1.0),
        new("levels=Error, every row",      null,                    LogLevel.Error, null,                    1.0),
        new("Lane = 'even', half the rows", "Lane = 'even'",         null,           "not not Lane = 'even'", 0.5),
        new("@mt like '%settle%', every row", "@mt like '%settle%'", null,           null,                    1.0),
    ];

    /// <summary>
    /// Eight one-group segments: one prefilter batch, of which a page reads the newest. At two
    /// group sizes, because what a page paid grew with the group and what it pays must not.
    /// </summary>
    [Theory]
    [InlineData(10_000)]
    [InlineData(40_000)]
    public async Task AFirstPageCostsWhatItReads_NotWhatItsBatchCouldName(int rowsPerSegment)
    {
        var (engine, query) = await QuerySegmentFixtures.ErrorSegmentsAsync(
            Path.Combine(_root, "r" + rowsPerSegment), rowsPerSegment, percentWithException: 50);
        _engines.Add(engine);

        output.WriteLine($"{QuerySegmentFixtures.ErrorSegments} segments x {rowsPerSegment:N0} Error rows, half of them with an exception; a page of {Page}");
        await MeasureAsync(query, QuerySegmentFixtures.ErrorSegments * rowsPerSegment);
    }

    /// <summary>
    /// The same rows as ONE segment of several index groups — the shape compaction leaves a day
    /// in. The whole segment is in the batch, so every group of it is asked, for a page that
    /// reads the last.
    /// </summary>
    [Fact]
    public async Task APageOffASegmentOfManyGroupsPaysForNoneItDoesNotRead()
    {
        const int Rows = 80_000;
        var (engine, query) = await QuerySegmentFixtures.ErrorSegmentsAsync(
            Path.Combine(_root, "groups"), Rows, percentWithException: 50, segments: 1,
            groupPayloadBudgetBytes: 7_500_000);
        _engines.Add(engine);

        int groups;
        using (var reader = SegmentReader.Open(engine.ListSegments()[0].FilePath))
            groups = reader.Groups.Length;
        Assert.True(groups >= 4, $"setup: the segment has {groups} index group(s)");

        output.WriteLine($"1 segment of {groups} index groups, {Rows:N0} Error rows, half of them with an exception; a page of {Page}");
        await MeasureAsync(query, Rows);
    }

    private async Task MeasureAsync(QueryExecutor query, int rows)
    {
        output.WriteLine("                                 |  plain scan      |  asked           | bound over the scan");
        output.WriteLine("                                 |     KB      ms   |     KB      ms   |     KB");

        foreach (var q in Questions)
        {
            var scanned = await MeasureAsync(query, q.Scanned, null);
            var asked   = await MeasureAsync(query, q.Filter, q.Level);

            // The premise of the comparison: the asking found the page the plain scan finds.
            Assert.Equal(Page, scanned.Rows.Length);
            Assert.Equal(scanned.Rows, asked.Rows);

            // One four-byte copy of the rows the question names in every group in reach.
            long bound = (long)(rows * q.Named * 4);
            output.WriteLine($"{q.Name,-32} |{Cell(scanned)} |{Cell(asked)} | {Kb(bound),6}");

            Assert.True(asked.Bytes - scanned.Bytes < bound,
                $"a page of {q.Name} is paying by the rows of groups it does not read: {asked.Bytes} B against {scanned.Bytes} B scanned (bound {bound} B over)");
        }
    }

    private static string Cell((long Bytes, double Ms, string[] Rows) m) => $" {Kb(m.Bytes),6}  {m.Ms,6:F2}  ";

    private static string Kb(long bytes) => (bytes / 1024.0).ToString("F0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// What one page allocates and how long it takes, after a run that is not counted (the JIT
    /// and the segment mappings). Both are the LEAST of the runs. Allocation, because the
    /// counter is process-wide — the prefilter runs under <c>Parallel.ForEachAsync</c> — and the
    /// executor rents a buffer for each group's section from the shared array pool: whether the
    /// pool has one to give is not the query's doing, and after a collection has trimmed it a
    /// run allocates them. Time, because the prefilter runs on the thread pool and a page is a
    /// millisecond or two: on a machine doing anything else the mean reports the machine.
    /// </summary>
    private static async Task<(long Bytes, double Ms, string[] Rows)> MeasureAsync(
        QueryExecutor query, string? filter, LogLevel? level)
    {
        string[] expected = RowsOf(await PageAsync(query, filter, level));

        long   least   = long.MaxValue;
        double fastest = double.MaxValue;
        for (int i = 0; i < Runs; i++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            long start  = Stopwatch.GetTimestamp();
            var got = await PageAsync(query, filter, level);
            fastest = Math.Min(fastest, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            least   = Math.Min(least, GC.GetTotalAllocatedBytes(precise: true) - before);
            Assert.Equal(expected, RowsOf(got));
        }
        return (least, fastest, expected);
    }

    private static async Task<List<LogEvent>> PageAsync(QueryExecutor query, string? filter, LogLevel? level)
    {
        var rows = new List<LogEvent>(Page);
        await foreach (var ev in query.ExecuteAsync(new QueryRequest
        {
            Filter = filter,
            Count  = Page,
            Levels = level is { } l ? [l] : null,
        }))
        {
            rows.Add(ev);
        }
        return rows;
    }

    /// <summary>The page as its rows' names, read outside the measured window: properties decode on first touch.</summary>
    private static string[] RowsOf(List<LogEvent> page) => [.. page.Select(static ev => (string)ev.Properties!["Row"]!)];
}
