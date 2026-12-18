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
/// A search for exceptions — <c>has(@x)</c>, <c>@x.exists = true</c> — answered from the segment
/// index instead of by reading every row of the window. It used to scan everything: the
/// predicate gave the index nothing to look up, so a week of Information segments holding no
/// exception at all was decoded row by row to say so.
///
/// <para>What is pinned here, over real flushed segments and through the real executor:</para>
/// <list type="bullet">
///   <item>THE ROWS DO NOT CHANGE — for the predicates that ask the marker and for the ones that
///   still scan (<c>not has(@x)</c>, <c>@x.exists = false</c>), including the row whose exception
///   map the index could not read and the row whose exception column holds nil.</item>
///   <item>WHAT THE INDEX SAYS PER GROUP: a group with no exception is dropped unread, one whose
///   every page holds one is read whole, and of a mixed one the pages that hold one are read and
///   the rest stay closed. A page kept is not a row matched: it may hold rows without an
///   exception, and those the scan still has to reject.</item>
/// </list>
/// </summary>
public sealed class ExceptionPresenceIndexTests : IAsyncLifetime
{
    /// <summary>Rows of each level in each of the two flushes.</summary>
    private const int PerLevel = 60;

    private static readonly LogLevel[] Levels = [LogLevel.Information, LogLevel.Warning, LogLevel.Error];

    private static readonly string[] AskForAnException =
    [
        "has(@x)", "isDefined(@x)", "has(Exception)", "has(@x.type)",
        "@x.exists = true", "@x.exists = 'TRUE'", "@x.exists != false", "@x.exists in [true]",
        "['@x.exists'] = true", "Exception.Exists = true",
    ];

    private static readonly string[] AskForNone =
    [
        "not has(@x)", "@x.exists = false", "@x.exists != true", "@x.exists in [false]",
    ];

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-xpresence-" + Guid.NewGuid().ToString("N"));
    private readonly List<StorageEngine> _engines = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var engine in _engines) { try { await engine.DisposeAsync(); } catch { } }
        QuerySegmentFixtures.DeleteDataDirectory(_dir);
    }

    // ── A store this build wrote ──────────────────────────────────────────────

    [Fact]
    public async Task AStoreWrittenByThisBuild_AnswersFromTheMarker_AndReturnsTheSameRows()
    {
        var store = await StoreAsync("flushed");

        await AssertAnswersAsync(store);

        // Six segments of one group and one page each: an Information, a Warning and an Error
        // one per flush. Information holds no exception; every Error row has one; a third of
        // Warning does, plus the row whose map cannot be read — and a page that holds any is the
        // whole of its group.
        string[] expected = ["dropped", "dropped", "every row", "every row", "every row", "every row"];
        foreach (string filter in AskForAnException)
            Assert.Equal(expected, GroupVerdicts(store.Engine, filter));

        // The predicates that are not that question still ask the index nothing.
        foreach (string filter in AskForNone)
            Assert.All(GroupVerdicts(store.Engine, filter), static verdict => Assert.Equal("no information", verdict));
    }

    /// <summary>
    /// The same after the merge that puts the two flushes of a level into one segment: the rows
    /// are the ones they were, and a level with no exception is still dropped unread.
    /// </summary>
    [Fact]
    public async Task AfterTheMerge_TheRowsAreTheSame_AndALevelWithNoExceptionIsStillDropped()
    {
        var store = await StoreAsync("merged");

        int before = store.Engine.ListSegments().Count;
        while (await store.Engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None)) { }
        Assert.True(store.Engine.ListSegments().Count < before, "setup: nothing was merged — the test proves nothing");

        await AssertAnswersAsync(store);
        foreach (string filter in AskForAnException)
        {
            string[] verdicts = GroupVerdicts(store.Engine, filter);
            Assert.DoesNotContain("no information", verdicts);
            Assert.Contains("dropped", verdicts);
            Assert.Contains("every row", verdicts);
        }
    }

    // ── A level where any share of the rows carries an exception ─────────────

    /// <summary>
    /// The Error level of a level-split store, with every share of its rows carrying an
    /// exception: all of them, nearly all, half, none. The index drops a group only when it
    /// holds none; however little a kept page narrows, the rows returned are the ones that
    /// match — the rows without an exception are still in the pages read, and the scan has to
    /// reject them. A page is asked for as well as the whole window, newest first as the UI does.
    ///
    /// <para>"Drops a group that holds none" is a filter's word, and a filter errs towards
    /// reading: about once in three hundred asks it keeps a page that does not hold the value
    /// (<see cref="PageIndexOptions.TermBits"/>). Of the eight groups here one is such an
    /// error, so what is held is that no more than one is — and, by the rows, that reading it
    /// costs nothing but the read.</para>
    /// </summary>
    [Theory]
    [InlineData(100)]
    [InlineData(97)]
    [InlineData(93)]
    [InlineData(50)]
    [InlineData(0)]
    public async Task ALevelWithAnyShareOfExceptions_IsDroppedOnlyWhenItHasNone_AndReturnsOnlyTheRowsThatMatch(int percent)
    {
        const int PerSegment = 200, Rows = QuerySegmentFixtures.ErrorSegments * PerSegment, Page = 50;

        var (engine, query) = await QuerySegmentFixtures.ErrorSegmentsAsync(
            Path.Combine(_dir, "dense-" + percent), PerSegment, percent);
        _engines.Add(engine);

        foreach (string filter in (string[])["has(@x)", "@x.exists = true and @l = 'Error'"])
        {
            string[] verdicts = GroupVerdicts(engine, filter);
            Assert.DoesNotContain("no information", verdicts);
            if (percent == 0)
                Assert.True(verdicts.Count(static v => v == "dropped") >= verdicts.Length - 1,
                    $"no row has an exception, and the index kept [{string.Join(", ", verdicts)}]");
            else
                Assert.DoesNotContain("dropped", verdicts);
        }

        string[] with    = [.. Enumerable.Range(0, Rows).Where(row => row % 100 <  percent).Select(RowName)];
        string[] without = [.. Enumerable.Range(0, Rows).Where(row => row % 100 >= percent).Select(RowName)];
        string[] newest  = [.. with.Reverse().Take(Page)];

        foreach (string filter in (string[])["has(@x)", "@x.exists = true", "has(@x) and @l = 'Error'"])
        {
            Assert.Equal(with, await RowsAsync(query, filter));
            Assert.Equal(newest, RowsOf(await QuerySegmentFixtures.RunAsync(query, filter, Page)));
        }
        Assert.Equal(without, await RowsAsync(query, "not has(@x)"));

        // Beside a value of the row's own, which narrows to its page whatever the marker says.
        string one = RowName(Rows / 2 + 7);
        Assert.Equal(7 < percent ? [one] : [], await RowsAsync(query, $"has(@x) and Row = '{one}'"));

        static string RowName(int row) => row.ToString("D7", System.Globalization.CultureInfo.InvariantCulture);
    }

    // ── One segment, groups of every kind ─────────────────────────────────────

    /// <summary>
    /// The verdicts are per index GROUP, and a segment is read by them: a dropped group is not
    /// opened, an "every row" group is read whole, and of a narrowed one only the pages kept —
    /// each counted from its own group's first block. Every other test here has one group to a
    /// segment and so exercises none of that.
    ///
    /// <para>One segment whose rows run through six stretches: all with an exception, none,
    /// every third, all but one in thirty-two, none, all. Cut into A GROUP A PAGE, the groups
    /// are dropped or read whole, the dropped ones between the read ones, and one kind of group
    /// read whole holds rows WITHOUT an exception that only the scan can reject. Cut by the
    /// ordinary budget it is few groups of many pages, and the stretches with no exception are
    /// pages left closed inside a group that is read. Either way: read in both directions, by
    /// the page from either end, and through two time windows.</para>
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneSegmentWhoseGroupsAnswerDifferently_ReturnsTheSameRows_InEitherDirection(bool aGroupAPage)
    {
        var (engine, query, hasException, baseTicks) = await ManyGroupsSegmentAsync(aGroupAPage);

        // The premise: the segment really does hold every kind of group its cut can make.
        var groups = GroupAnswers(engine, "has(@x)");
        Assert.DoesNotContain(groups, static g => g.Verdict == "no information");
        if (aGroupAPage)
        {
            bool Whole(int g) => groups[g].Verdict == "every row";
            bool HoldsARowWithout(int g) =>
                Enumerable.Range((int)groups[g].First, (int)groups[g].Count).Any(row => !hasException[row]);
            int[] all = [.. Enumerable.Range(0, groups.Count)];

            Assert.True(groups.Count >= 12, $"setup: only {groups.Count} groups");
            Assert.All(groups, static g => Assert.True(g.Verdict is "dropped" or "every row", g.Verdict));
            Assert.Contains(all, g => Whole(g) && !HoldsARowWithout(g));
            Assert.Contains(all, g => Whole(g) && HoldsARowWithout(g));
            int firstDropped = Array.FindIndex(all, g => !Whole(g)), lastDropped = Array.FindLastIndex(all, g => !Whole(g));
            Assert.True(firstDropped >= 0, "setup: no group was dropped");
            Assert.Contains(all, g => Whole(g) && g < firstDropped);
            Assert.Contains(all, g => Whole(g) && g > lastDropped);
            Assert.Contains(all, g => Whole(g) && g > firstDropped && g < lastDropped);
        }
        else
        {
            // "n of m pages": some pages of a group kept, the others not.
            Assert.Contains(groups, static g => g.Verdict.Contains(" of ", StringComparison.Ordinal));
        }

        int      rows    = hasException.Length;
        string[] with    = [.. Enumerable.Range(0, rows).Where(row => hasException[row]).Select(RowName)];
        string[] without = [.. Enumerable.Range(0, rows).Where(row => !hasException[row]).Select(RowName)];

        // A window that opens and closes inside a stretch with no exception, so every group
        // between is asked whole; and one that opens half a second before a row deep in the last
        // stretch, where every page it reaches holds an exception in every row.
        int opens = Stretches[0] + Stretches[1] / 2, closes = rows - Stretches[5] - Stretches[4] / 2;
        int late  = rows - Stretches[5] / 2;
        DateTimeOffset At(int row, long nudge = 0) => new(baseTicks + row * TimeSpan.TicksPerSecond + nudge, TimeSpan.Zero);
        string[] between = [.. Enumerable.Range(opens, closes - opens + 1).Where(row => hasException[row]).Select(RowName)];
        string[] tail    = [.. Enumerable.Range(late, rows - late).Select(RowName)];
        Assert.All(Enumerable.Range(late, rows - late), row => Assert.True(hasException[row]));

        long leftOut = SegmentReader.PagesLeftOut;
        foreach (string filter in (string[])["has(@x)", "@x.exists = true"])
        {
            Assert.Equal(with, RowsOf(await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true)));
            Assert.Equal(with.Reverse(), RowsOf(await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue)));
            Assert.Equal(with.Take(40), RowsOf(await QuerySegmentFixtures.RunAsync(query, filter, 40, forward: true)));
            Assert.Equal(with.Reverse().Take(40), RowsOf(await QuerySegmentFixtures.RunAsync(query, filter, 40)));

            Assert.Equal(between, RowsOf(await QuerySegmentFixtures.RunAsync(
                query, filter, int.MaxValue, At(opens), At(closes), forward: true)));
            Assert.Equal(between.Reverse(), RowsOf(await QuerySegmentFixtures.RunAsync(
                query, filter, int.MaxValue, At(opens), At(closes))));
            Assert.Equal(tail, RowsOf(await QuerySegmentFixtures.RunAsync(
                query, filter, int.MaxValue, At(late, -TimeSpan.TicksPerSecond / 2), At(rows + 60), forward: true)));
        }
        // …and inside a group that was read, the pages the index ruled out stayed closed.
        if (!aGroupAPage)
            Assert.True(SegmentReader.PagesLeftOut > leftOut, "no page of a read group was left closed");

        Assert.Equal(without, RowsOf(await QuerySegmentFixtures.RunAsync(query, "not has(@x)", int.MaxValue, forward: true)));

        static string RowName(int row) => row.ToString("D5", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Rows in each stretch of <see cref="ManyGroupsSegmentAsync"/>, in the order written.</summary>
    private static readonly int[] Stretches = [700, 3_000, 1_500, 1_000, 3_000, 700];

    /// <summary>Whether row <paramref name="i"/> of stretch <paramref name="stretch"/> carries an exception.</summary>
    private static bool StretchHasException(int stretch, int i) => stretch switch
    {
        0 or 5 => true,
        1 or 4 => false,
        2      => i % 3 == 0,
        _      => i % 32 != 5,          // one row in thirty-two without: inside the one in sixteen
    };

    /// <summary>
    /// One Warning segment, written through the production index wiring, whose index is cut into
    /// a group per page when <paramref name="aGroupAPage"/> (a group owns whole pages, and a
    /// budget of one byte fills it with the first) and by the ordinary budget otherwise. Returns,
    /// per row in the order written, whether that row carries an exception.
    /// </summary>
    private async Task<(StorageEngine Engine, QueryExecutor Query, bool[] HasException, long BaseTicks)> ManyGroupsSegmentAsync(
        bool aGroupAPage)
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
        var  has       = new List<bool>(Stretches.Sum());

        for (int stretch = 0; stretch < Stretches.Length; stretch++)
        for (int i = 0; i < Stretches[stretch]; i++)
        {
            int row = has.Count;
            has.Add(StretchHasException(stretch, i));

            buf.ResetWrittenCount();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(1);
            w.Write("Row"); w.Write(row.ToString("D5", System.Globalization.CultureInfo.InvariantCulture));
            w.Flush();

            Assert.True(engine.TryWrite(new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)row).RawValue,
                TimestampUtcTicks        = baseTicks + row * TimeSpan.TicksPerSecond,
                Level                    = LogLevel.Warning,
                MessageTemplatePoolIndex = template,
                ServiceNamePoolIndex     = service,
            }, buf.WrittenSpan, "settle {Row}", has[row] ? Readable : default));
        }
        await engine.FlushHotTierAsync();

        Assert.Single(engine.ListSegments());
        return (engine, query, [.. has], baseTicks);
    }

    // ── Assertions ────────────────────────────────────────────────────────────

    private sealed record Store(StorageEngine Engine, QueryExecutor Query, string[] WithAnException, string[] Without);

    private static string[] RowsOf(List<LogEvent> events) =>
        [.. events.Select(static ev => (string)ev.Properties!["Row"]!)];

    private static async Task AssertAnswersAsync(Store store)
    {
        foreach (string filter in AskForAnException)
            Assert.Equal(store.WithAnException, await RowsAsync(store.Query, filter));

        foreach (string filter in AskForNone)
            Assert.Equal(store.Without, await RowsAsync(store.Query, filter));

        // Beside a conjunct of its own, in either order, and beside the level the UI adds.
        string[] warnings = [.. store.WithAnException.Where(static row => row.StartsWith("W", StringComparison.Ordinal))];
        Assert.Equal(warnings, await RowsAsync(store.Query, "has(@x) and @l = 'Warning'"));
        Assert.Equal(warnings, await RowsAsync(store.Query, "@l = 'Warning' and @x.exists = true"));
        string[] first = [warnings[0]];
        Assert.Equal(first, await RowsAsync(store.Query, $"@x.exists = true and Row = '{warnings[0]}'"));

        // And the whole store is still there for a query that asks nothing.
        Assert.Equal(store.WithAnException.Length + store.Without.Length, (await RowsAsync(store.Query, null)).Length);
    }

    /// <summary>The <c>Row</c> of every event a filter returns, oldest first — the order written.</summary>
    private static async Task<string[]> RowsAsync(QueryExecutor query, string? filter)
    {
        var events = await QuerySegmentFixtures.RunAsync(query, filter, int.MaxValue, forward: true);
        return [.. events.Select(static ev => (string)ev.Properties!["Row"]!)];
    }

    /// <summary>
    /// What the index says about <paramref name="filter"/> for every index group of every
    /// segment (<see cref="QueryExecutor.NarrowPages"/>), sorted: "dropped" (proven to hold no
    /// match), "every row", "n of m pages" (the pages it keeps) or "no information" (scan).
    /// </summary>
    private static string[] GroupVerdicts(StorageEngine engine, string filter)
    {
        var verdicts = GroupAnswers(engine, filter).ConvertAll(static g => g.Verdict);
        verdicts.Sort(StringComparer.Ordinal);
        return [.. verdicts];
    }

    /// <summary>
    /// The same verdicts in file order, each with the rows its group covers — for a test that
    /// needs to know which group said what.
    /// </summary>
    private static List<(string Verdict, uint First, uint Count)> GroupAnswers(StorageEngine engine, string filter)
    {
        var compiled = CompiledFilter.Compile(filter);
        var asked    = new QueryExecutor.PageQuestions(compiled, null);
        var answers  = new List<(string, uint, uint)>();
        foreach (var segment in engine.ListSegments())
        {
            using var reader = SegmentReader.Open(segment.FilePath);
            for (int g = 0; g < reader.Groups.Length; g++)
            {
                int    pages   = reader.Groups[g].BlockCount;
                string verdict = QueryExecutor.NarrowPages(reader, g, asked, out ulong[]? kept) switch
                {
                    QueryExecutor.GroupVerdict.Dropped  => "dropped",
                    QueryExecutor.GroupVerdict.EveryRow => "every row",
                    QueryExecutor.GroupVerdict.Named    =>
                        $"{kept!.Sum(static w => System.Numerics.BitOperations.PopCount(w))} of {pages} pages",
                    _                                   => "no information",
                };
                answers.Add((verdict, reader.Groups[g].FirstOrdinal, reader.Groups[g].EventCount));
            }
        }
        return answers;
    }

    // ── Fixture ───────────────────────────────────────────────────────────────

    private static readonly byte[] Readable =
        new ExceptionInfo
        {
            Type       = "System.InvalidOperationException",
            Message    = "gateway timeout on settle",
            StackTrace = "   at Billing.Settle()",
            Inner      = new ExceptionInfo { Type = "System.IO.IOException", Message = "disk" },
        }.ToBytes();

    /// <summary>
    /// A map whose <c>type</c> is not a string. <c>LogEvent.HasException</c> answers from the lead
    /// byte and says yes; the index cannot read its fields.
    /// </summary>
    private static readonly byte[] Unreadable = Pack(static (ref MessagePackWriter w) =>
    {
        w.WriteMapHeader(1);
        w.Write("type");
        w.Write(7);
    });

    /// <summary>msgpack nil: an exception column that is not empty and holds no exception.</summary>
    private static readonly byte[] Nil = [0xC0];

    /// <summary>What row <paramref name="i"/> of a level carries in its exception column.</summary>
    private static byte[] ExceptionOf(LogLevel level, int i) => level switch
    {
        LogLevel.Error                  => Readable,
        LogLevel.Warning when i == 1    => Unreadable,
        LogLevel.Warning when i == 2    => Nil,
        LogLevel.Warning when i % 3 == 0 => Readable,
        _                               => [],
    };

    /// <summary>
    /// Two flushes of <see cref="PerLevel"/> rows per level. A flush splits by level, so each
    /// makes three segments — one that holds no exception, one where every row has one, and a
    /// mixed one — and two of each is what a merge needs to have something to do.
    /// </summary>
    private async Task<Store> StoreAsync(string name)
    {
        string dir = Path.Combine(_dir, name);
        Directory.CreateDirectory(dir);
        var options = new ServerOptions { DataDirectory = dir };
        var engine  = new StorageEngine(
            Options.Create(options),
            new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        _engines.Add(engine);
        engine.IndexSinkFactory = static (_, _) => new PageIndexBuilder();
        var query = new QueryExecutor(engine, new SegmentIndexReaderFactory(), NullLogger<QueryExecutor>.Instance);

        // Well in the past, so the merge treats each level's bucket as sealed and takes a pair.
        long baseTicks = new DateTimeOffset(2026, 8, 30, 9, 0, 0, TimeSpan.Zero).UtcTicks;
        int  template  = engine.TemplatePool.Intern("settle {Row}");
        int  service   = engine.TemplatePool.Intern("Billing.API");
        var  buf       = new ArrayBufferWriter<byte>(64);
        var  with      = new List<string>();
        var  without   = new List<string>();
        int  written   = 0;

        for (int flush = 0; flush < 2; flush++)
        {
            foreach (var level in Levels)
            for (int i = 0; i < PerLevel; i++)
            {
                // Named so that the order of the names is the order written, and the level reads off the name.
                string row       = $"{level.ToString()[0]}-{flush}-{i:D3}";
                byte[] exception = ExceptionOf(level, i);
                (ExceptionInfo.IsPresent(exception) ? with : without).Add(row);

                buf.ResetWrittenCount();
                var w = new MessagePackWriter(buf);
                w.WriteMapHeader(1);
                w.Write("Row"); w.Write(row);
                w.Flush();

                Assert.True(engine.TryWrite(new LogEventHeader
                {
                    Id                       = new EventId(0u, (uint)written).RawValue,
                    TimestampUtcTicks        = baseTicks + written * TimeSpan.TicksPerSecond,
                    Level                    = level,
                    MessageTemplatePoolIndex = template,
                    ServiceNamePoolIndex     = service,
                }, buf.WrittenSpan, "settle {Row}", exception));
                written++;
            }
            await engine.FlushHotTierAsync();
        }

        Assert.Equal(2 * Levels.Length, engine.ListSegments().Count);
        return new Store(engine, query, [.. with], [.. without]);
    }

    private delegate void PackAction(ref MessagePackWriter writer);

    private static byte[] Pack(PackAction write)
    {
        var buf = new ArrayBufferWriter<byte>(32);
        var w   = new MessagePackWriter(buf);
        write(ref w);
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }
}
