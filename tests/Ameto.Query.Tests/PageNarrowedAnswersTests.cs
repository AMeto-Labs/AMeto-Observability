using System.Buffers;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Query.Tests;

/// <summary>
/// THE ROWS OF A READ THE INDEX NARROWED ARE A SCAN'S ROWS — through the real executor, over real
/// flushed segments whose index groups are several pages each, so that the index has all three
/// things to say of a group: no row, every page, and some pages and not the others.
///
/// <para>ANSWERS. Whatever the filter, the level set, the direction, the page, the window or the
/// cursor, the rows are the ones a read of everything, filtered in memory, gives — an oracle
/// that never touches an index: what a row of these fixtures holds is a function of its number.
/// The fixtures of the older suites are groups of a page or two, of which the index can only
/// say all or nothing; here a group is many, and the class says so off the sections themselves
/// before it trusts a row (<see cref="TheStoreGivesTheIndexEveryAnswerToMake"/>).</para>
///
/// <para>COUNTS, for the one thing the rows cannot show: that a page the index ruled out is not
/// read. A scan of it would reject every row and the answer would be the same. Off
/// <see cref="SegmentReader.BlocksDecoded"/>, which is the process's, so this depends on the
/// assembly's <c>DisableTestParallelization</c> (see AssemblyInfo.cs).</para>
/// </summary>
public sealed class PageNarrowedAnswersTests : IAsyncLifetime
{
    /// <summary>More segments than the largest prefilter batch (eight), so that on any machine
    /// a read of everything goes on to a second batch.</summary>
    private const int Segments       = 12;
    private const int RowsPerSegment = 1_200;
    private const int Rows           = Segments * RowsPerSegment;

    private readonly string              _dir     = Path.Combine(Path.GetTempPath(), "ameto-pagenarrowed-" + Guid.NewGuid().ToString("N"));
    private readonly List<StorageEngine> _engines = [];

    private StorageEngine _engine = null!;
    private QueryExecutor _query  = null!;
    private long          _baseTicks;

    public async Task InitializeAsync()
    {
        (_engine, _query) = await QuerySegmentFixtures.ErrorSegmentsAsync(
            Path.Combine(_dir, "errors"), RowsPerSegment, percentWithException: 50, segments: Segments);
        _engines.Add(_engine);
        _baseTicks = new DateTimeOffset(2026, 7, 30, 0, 0, 0, TimeSpan.Zero).UtcTicks;
    }

    public async Task DisposeAsync()
    {
        foreach (var engine in _engines) { try { await engine.DisposeAsync(); } catch { } }
        QuerySegmentFixtures.DeleteDataDirectory(_dir);
    }

    // What the fixture writes, by row number: a hundred rows in every two hundred carry an
    // exception, and the lanes alternate.
    private static bool HasException(int row) => row % 100 < 50;
    private static bool Even(int row)         => row % 2 == 0;

    /// <summary>A filter, the level set beside it, and the rows it is owed — by row number.</summary>
    public sealed record Case(string Name, string? Filter, LogLevel[]? Levels, Func<int, bool> Matches)
    {
        public override string ToString() => Name;
    }

    public static readonly Case[] Cases =
    [
        // A value half the rows of every page hold: every page is kept, and half of each is rejected.
        new("has(@x)",                         "has(@x)",                                   null, HasException),
        new("Lane = 'even'",                   "Lane = 'even'",                             null, Even),
        // Two of them together.
        new("has(@x) and Lane",                "has(@x) and Lane = 'even'",                 null, static row => HasException(row) && Even(row)),
        // Two that share no row: every page holds both values, so every page is read, and no row is returned.
        new("Lane even and odd",               "Lane = 'even' and Lane = 'odd'",            null, static _ => false),
        // A value of every page beside a value of one row: the row's page, of its segment alone.
        new("Lane and one row",                "Lane = 'odd' and Row = '0000321'",          null, static row => row == 321),
        new("Lane and a row of the other",     "Lane = 'even' and Row = '0000321'",         null, static _ => false),
        // Beside the level every row has, typed and as the parameter.
        new("Lane and @l",                     "Lane = 'even' and @l = 'Error'",            null, Even),
        new("Lane, levels=Error",              "Lane = 'even'",                             [LogLevel.Error], Even),
        new("has(@x), levels=Warning,Error",   "has(@x)",                                   [LogLevel.Warning, LogLevel.Error], HasException),
        // The level alone, which every row has or none.
        new("@l = 'Error'",                    "@l = 'Error'",                              null, static _ => true),
        new("levels=Error",                    null,                                        [LogLevel.Error], static _ => true),
        new("levels=Warning",                  null,                                        [LogLevel.Warning], static _ => false),
        // A value no row holds, and one a single row does.
        new("Lane = 'nobody'",                 "Lane = 'nobody'",                           null, static _ => false),
        new("one row",                         "Row = '0004321'",                           null, static row => row == 4321),
        // A value beside a text every template holds.
        new("Lane and a substring",            "Lane = 'even' and @mt like '%settle%'",     null, Even),
    ];

    public static TheoryData<Case> EveryCase()
    {
        var data = new TheoryData<Case>();
        foreach (var c in Cases) data.Add(c);
        return data;
    }

    // ── The premise ───────────────────────────────────────────────────────────

    /// <summary>
    /// Every group of the store is several pages, and across the cases the index gives each of
    /// its answers about one: no row for a value none holds, every page for a value all of them
    /// hold, and for one row's own value a page of its group and not the rest.
    /// </summary>
    [Fact]
    public void TheStoreGivesTheIndexEveryAnswerToMake()
    {
        var seen = new HashSet<QueryExecutor.GroupVerdict>();
        foreach (var c in Cases)
        {
            var asked = new QueryExecutor.PageQuestions(CompiledFilter.Compile(c.Filter), LevelHints(c.Levels));
            foreach (var info in _engine.ListSegments())
            {
                using var reader = SegmentReader.Open(info.FilePath);
                Assert.Equal(1, reader.Groups.Length);
                Assert.True(reader.Groups[0].BlockCount >= 3, $"a group of {reader.Groups[0].BlockCount} page(s)");

                var verdict = QueryExecutor.NarrowPages(reader, 0, asked, out ulong[]? kept);
                seen.Add(verdict);

                // What the index kept holds every row the case is owed — the claim the answers
                // below make through the executor, made here of the index alone.
                int firstRow = (int)((reader.Groups[0].MinTs - _baseTicks) / TimeSpan.TicksPerSecond);
                for (int page = 0; page < reader.BlockCount; page++)
                {
                    bool read = verdict switch
                    {
                        QueryExecutor.GroupVerdict.Dropped => false,
                        QueryExecutor.GroupVerdict.Named   => (kept![page >> 6] & (1UL << (page & 63))) != 0,
                        _                                  => true,
                    };
                    if (read) continue;

                    int from = firstRow + (int)reader.FirstOrdinalOfBlock(page);
                    int to   = firstRow + (page + 1 < reader.BlockCount ? (int)reader.FirstOrdinalOfBlock(page + 1) : (int)reader.Info.EventCount);
                    Assert.False(Enumerable.Range(from, to - from).Any(c.Matches), $"{c}: page {page} was ruled out and holds a row it is owed");
                }
            }
        }

        Assert.Contains(QueryExecutor.GroupVerdict.Dropped,  seen);
        Assert.Contains(QueryExecutor.GroupVerdict.EveryRow, seen);
        Assert.Contains(QueryExecutor.GroupVerdict.Named,    seen);
    }

    // ── Answers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Every case, read every way a query reads: whole in both directions, by pages that end
    /// inside the newest segment, at its edge and several segments in, and through a window that
    /// opens and closes inside a group.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryCase))]
    public async Task TheRowsAreTheOnesAScanGives(Case c)
    {
        int[] owed = [.. Enumerable.Range(0, Rows).Where(c.Matches)];

        Assert.Equal(owed, await RowsAsync(_query, c, int.MaxValue, forward: true));
        Assert.Equal(owed.Reverse(), await RowsAsync(_query, c, int.MaxValue, forward: false));

        foreach (int page in (int[])[1, 50, RowsPerSegment / 2 + 1, 2_500])
        {
            Assert.Equal(owed.Take(page), await RowsAsync(_query, c, page, forward: true));
            Assert.Equal(owed.Reverse().Take(page), await RowsAsync(_query, c, page, forward: false));
        }

        // A window from the middle of the second segment to the middle of the eleventh.
        int opens = RowsPerSegment + 333, closes = 10 * RowsPerSegment + 777;
        int[] between = [.. owed.Where(row => row >= opens && row <= closes)];
        Assert.Equal(between, await RowsAsync(_query, c, int.MaxValue, forward: true, At(opens), At(closes)));
        Assert.Equal(between.Reverse().Take(70), await RowsAsync(_query, c, 70, forward: false, At(opens), At(closes)));
    }

    /// <summary>
    /// Paging by the (timestamp, id) cursor asks the index again on every page. The pages still
    /// join up into the whole, with no gap and no repeat.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CursorPagesJoinUpIntoTheWhole(bool forward)
    {
        const int Page = 173;
        var c = Cases[2];                                   // two values of every page, and a quarter of the rows
        int[] owed = [.. Enumerable.Range(0, Rows).Where(c.Matches)];
        if (!forward) Array.Reverse(owed);

        var      walked  = new List<int>();
        long?    afterTs = null;
        EventId? afterId = null;
        while (true)
        {
            var page = await RunAsync(_query, c, Page, forward, afterTs: afterTs, afterId: afterId);
            walked.AddRange(page.Select(RowOf));
            if (page.Count < Page) break;
            afterTs = page[^1].Timestamp.UtcTicks;
            afterId = page[^1].Id;
        }
        Assert.Equal(owed, walked);
    }

    // ── One segment of many groups ────────────────────────────────────────────

    /// <summary>
    /// The index answers per GROUP, and a segment of several is read through as many answers: a
    /// dropped group is not opened, one whose every page is kept is read whole, and of one in
    /// between only the pages kept — each counted from its own group's first page. The store
    /// above has one group to a segment and exercises none of that.
    ///
    /// <para>One segment whose rows run through five stretches of <c>Lane</c>: three rows in
    /// four 'even', none, all, one in ninety-seven, three in four again. Cut into A GROUP A
    /// PAGE, a group is dropped or read whole; cut by the ordinary budget, the stretch that
    /// holds no 'even' row is pages left closed inside a group that is read. Either way the
    /// pages decoded are the pages the index kept, to the page: read in both directions, by
    /// pages from either end, and through a window.</para>
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneSegmentWhoseGroupsAnswerDifferently_IsReadByThePagesTheIndexKept(bool aGroupAPage)
    {
        var (engine, query, even, baseTicks) = await ManyGroupsSegmentAsync(aGroupAPage);
        var c = new Case("Lane = 'even'", "Lane = 'even'", null, static _ => true);

        int[] owed = [.. Enumerable.Range(0, even.Length).Where(row => even[row])];
        DateTimeOffset at(int row) => new(baseTicks + row * TimeSpan.TicksPerSecond, TimeSpan.Zero);

        // The premise: the segment holds every kind of group its cut can make.
        var verdicts = GroupVerdicts(engine, "Lane = 'even'");
        int pages = verdicts.Sum(static v => v.Pages), kept = verdicts.Sum(static v => v.Kept);
        Assert.DoesNotContain(verdicts, static v => v.Verdict == QueryExecutor.GroupVerdict.NoInformation);
        Assert.True(kept > 0 && kept < pages, $"setup: the index kept {kept} of {pages} pages");
        if (aGroupAPage)
        {
            Assert.True(verdicts.Count >= 10, $"setup: only {verdicts.Count} groups");
            Assert.All(verdicts, static v => Assert.Equal(1, v.Pages));
            Assert.Contains(verdicts, static v => v.Verdict == QueryExecutor.GroupVerdict.Dropped);
            Assert.Contains(verdicts, static v => v.Verdict == QueryExecutor.GroupVerdict.EveryRow);
        }
        else
        {
            Assert.Contains(verdicts, static v => v.Verdict == QueryExecutor.GroupVerdict.Named);
        }

        // What the index rules out is not read: a read of everything decodes the pages it kept
        // and no other — which the rows alone would not show, since a scan of the others
        // rejects every row of them.
        long blocks = SegmentReader.BlocksDecoded;
        Assert.Equal(owed, await RowsAsync(query, c, int.MaxValue, forward: true));
        Assert.Equal(kept, SegmentReader.BlocksDecoded - blocks);

        Assert.Equal(owed.Reverse(), await RowsAsync(query, c, int.MaxValue, forward: false));
        Assert.Equal(owed.Take(20), await RowsAsync(query, c, 20, forward: true));
        Assert.Equal(owed.Reverse().Take(20), await RowsAsync(query, c, 20, forward: false));

        // A window inside the stretch that holds no 'even' row at all, to past the end of the
        // next: pages ruled out, pages kept, and the edges of both.
        int opens = Stretches[0] + 200, closes = Stretches[0] + Stretches[1] + Stretches[2] + 300;
        int[] between = [.. owed.Where(row => row >= opens && row <= closes)];
        Assert.Equal(between, await RowsAsync(query, c, int.MaxValue, forward: true, at(opens), at(closes)));
        Assert.Equal(between.Reverse(), await RowsAsync(query, c, int.MaxValue, forward: false, at(opens), at(closes)));
    }

    /// <summary>Rows in each stretch of <see cref="ManyGroupsSegmentAsync"/>, in the order written.</summary>
    private static readonly int[] Stretches = [6_000, 3_000, 3_000, 4_000, 6_000];

    /// <summary>Whether row <paramref name="i"/> of stretch <paramref name="stretch"/> is in the 'even' lane.</summary>
    private static bool StretchIsEven(int stretch, int i) => stretch switch
    {
        0 or 4 => i % 4 != 3,           // three rows in four
        1      => false,                // none: its pages are ruled out
        2      => true,                 // all
        _      => i % 97 == 0,          // a few to a page
    };

    /// <summary>
    /// One Warning segment, written through the production index wiring, whose index is cut into
    /// a group per page when <paramref name="aGroupAPage"/> (a group owns whole pages, and a
    /// budget of one byte fills it with the first) and by the ordinary budget otherwise. Returns,
    /// per row in the order written, whether that row is in the 'even' lane.
    /// </summary>
    private async Task<(StorageEngine Engine, QueryExecutor Query, bool[] Even, long BaseTicks)> ManyGroupsSegmentAsync(bool aGroupAPage)
    {
        string dir = Path.Combine(_dir, aGroupAPage ? "a-group-a-page" : "groups-of-pages");
        Directory.CreateDirectory(dir);
        var options = new ServerOptions { DataDirectory = dir };
        var engine  = new StorageEngine(
            Options.Create(options),
            new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        _engines.Add(engine);
        if (aGroupAPage) engine._groupPayloadBudgetBytes = 1;
        engine.IndexSinkFactory = static (_, _) => new PageIndexBuilder();
        var query = new QueryExecutor(engine, new SegmentIndexReaderFactory(), NullLogger<QueryExecutor>.Instance);

        long baseTicks = new DateTimeOffset(2026, 8, 30, 9, 0, 0, TimeSpan.Zero).UtcTicks;
        int  template  = engine.TemplatePool.Intern("settle {Row}");
        int  service   = engine.TemplatePool.Intern("Billing.API");
        var  buf       = new ArrayBufferWriter<byte>(64);
        var  even      = new List<bool>(Stretches.Sum());

        for (int stretch = 0; stretch < Stretches.Length; stretch++)
        for (int i = 0; i < Stretches[stretch]; i++)
        {
            int row = even.Count;
            even.Add(StretchIsEven(stretch, i));

            buf.ResetWrittenCount();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(2);
            w.Write("Row");  w.Write(row.ToString("D7", System.Globalization.CultureInfo.InvariantCulture));
            w.Write("Lane"); w.Write(even[row] ? QuerySegmentFixtures.EvenLane : QuerySegmentFixtures.OddLane);
            w.Flush();

            Assert.True(engine.TryWrite(new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)row).RawValue,
                TimestampUtcTicks        = baseTicks + row * TimeSpan.TicksPerSecond,
                Level                    = LogLevel.Warning,
                MessageTemplatePoolIndex = template,
                ServiceNamePoolIndex     = service,
            }, buf.WrittenSpan.ToArray()));
        }
        await engine.FlushHotTierAsync();

        Assert.Single(engine.ListSegments());
        return (engine, query, [.. even], baseTicks);
    }

    /// <summary>
    /// What the index says about <paramref name="filter"/> for every index group of the store's
    /// one segment, in file order (<see cref="QueryExecutor.NarrowPages"/>), with the group's
    /// pages and how many of them it keeps.
    /// </summary>
    private static List<(QueryExecutor.GroupVerdict Verdict, int Pages, int Kept)> GroupVerdicts(StorageEngine engine, string filter)
    {
        var asked    = new QueryExecutor.PageQuestions(CompiledFilter.Compile(filter), null);
        var verdicts = new List<(QueryExecutor.GroupVerdict, int, int)>();

        using var reader = SegmentReader.Open(Assert.Single(engine.ListSegments()).FilePath);
        for (int g = 0; g < reader.Groups.Length; g++)
        {
            int pages   = reader.Groups[g].BlockCount;
            var verdict = QueryExecutor.NarrowPages(reader, g, asked, out ulong[]? kept);
            verdicts.Add((verdict, pages, verdict switch
            {
                QueryExecutor.GroupVerdict.Dropped => 0,
                QueryExecutor.GroupVerdict.Named   => kept!.Sum(static w => System.Numerics.BitOperations.PopCount(w)),
                _                                  => pages,
            }));
        }
        return verdicts;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>A level set as the executor hands it to the index: one hint a level.</summary>
    private static (string, object?)[][]? LevelHints(LogLevel[]? levels) =>
        levels is null ? null : [.. levels.Select(static l => new (string, object?)[] { (ClefFields.Level, l.ToSeqString()) })];

    private DateTimeOffset At(int row) => new(_baseTicks + row * TimeSpan.TicksPerSecond, TimeSpan.Zero);

    private static int RowOf(LogEvent ev) =>
        int.Parse((string)ev.Properties!["Row"]!, System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<int[]> RowsAsync(
        QueryExecutor query, Case c, int count, bool forward, DateTimeOffset? from = null, DateTimeOffset? to = null) =>
        [.. (await RunAsync(query, c, count, forward, from, to)).Select(RowOf)];

    private static async Task<List<LogEvent>> RunAsync(
        QueryExecutor query, Case c, int count, bool forward,
        DateTimeOffset? from = null, DateTimeOffset? to = null, long? afterTs = null, EventId? afterId = null)
    {
        var rows = new List<LogEvent>();
        await foreach (var ev in query.ExecuteAsync(new QueryRequest
        {
            Filter              = c.Filter,
            Levels              = c.Levels is null ? null : [.. c.Levels],
            Count               = count,
            FromUtc             = from,
            ToUtc               = to,
            Direction           = forward ? QueryDirection.Forward : QueryDirection.Backward,
            AfterTimestampTicks = afterTs,
            AfterEventId        = afterId,
        }))
        {
            rows.Add(ev);
        }
        return rows;
    }
}
