using Ameto.Columnar;
using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;

namespace Ameto.Storage.Tests;

/// <summary>
/// Traces that go on from file to file, for hours or for days. In whatever order their spans come, whichever of
/// the files are merged, and when a flush could not look into the files before it: what the files say of a
/// trace is what its spans do.
/// </summary>
public sealed partial class SpanSegmentJoinTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ameto-span-join-").FullName;
    private readonly List<SpanSegment> _open = [];
    private int _named;

    public void Dispose()
    {
        foreach (var file in _open) file.LetGo();
        TestDataDirectory.Delete(_dir);
    }

    // ── Helpers ──────────────────────────────────────────────────────

    private static readonly PageSize Small = new(16, 4096), Large = new(8192, 1 << 20);
    private const long Second = 1_000_000_000, Minute = 60 * Second, Hour = 60 * Minute, Day = 24 * Hour;
    private static readonly long Noon = RandomSpans.Noon;

    private static readonly TraceId Job = new(7, 7);

    /// <summary>The files of a store, and the spans they have.</summary>
    private sealed class Life
    {
        public readonly List<SpanSegment> Files = [];
        public readonly List<SpanRecord>  Flushed = [];

        /// <summary>What was found of traces that go on, for as long as no file is added.</summary>
        public OlderParts Older = new();

        /// <summary>What was away from a flush is there again (<see cref="OlderParts.Returned"/>).</summary>
        public void HasReturned() => Older = new(Files.Max(static file => file.Facts.Generation));
    }

    /// <summary>In the order the store has them in: by the start of their last span, the latest first.</summary>
    private static List<SpanSegment> Listed(IEnumerable<SpanSegment> files) =>
        [.. files.OrderByDescending(static f => f.Facts.Starts.To).ThenBy(static f => f.FilePath, StringComparer.Ordinal)];

    private SpanSegment Held(SpanSegment file)
    {
        _open.Add(file);
        return file;
    }

    private string NewPath() => Path.Combine(_dir, $"{_named++}.trc");

    /// <summary>Flushes spans that have all ended by now, which is when the last of them did. What was away from it is there again when it is done.</summary>
    /// <param name="fault">What every read of the files before throws, if any.</param>
    /// <param name="written">When it is, if it is later than that.</param>
    /// <param name="isAway">There is a file that is not open.</param>
    private SpanSegment Flush(Life life, IReadOnlyList<SpanRecord> spans, PageSize? size = null, Func<Exception>? fault = null, long written = 0, bool isAway = false)
    {
        var unread = new List<Exception>();
        if (fault is not null) foreach (var older in life.Files) older.ReadingForTest = _ => throw fault();
        var file = Held(SpanFlush.Write(NewPath(), spans.InMemory(), Listed(life.Files), pools: null, zstdQuality: 1, written: Math.Max(written, spans.Max(static s => s.StartTimeUnixNano + s.DurationNanos)),
                                        unread: (_, ex) => unread.Add(ex), pageSize: size ?? Small, returned: life.Older.Returned, away: isAway ? 0 : null));
        foreach (var older in life.Files) older.ReadingForTest = null;
        Assert.Equal(fault is not null, unread.Count > 0);
        life.Files.Add(file);
        life.Flushed.AddRange(spans);
        life.Older = new(life.Older.Returned);
        if (fault is not null || isAway) life.HasReturned();
        return file;
    }

    private SpanSegment Merge(Life life, PageSize? size = null, params SpanSegment[] sources)
    {
        if (sources.Length == 0) sources = [.. life.Files];
        var one = Held(SpanSegmentMerge.Write(NewPath(), sources, [], pools: null, zstdQuality: 1, size ?? Small));
        life.Files.RemoveAll(sources.Contains);
        life.Files.Add(one);
        return one;
    }

    private static SpanRecord Span(TraceId trace, ulong id, ulong parent, string service, long start, long duration = 1000, string name = "n", SpanStatusCode status = SpanStatusCode.Unset) => new()
    {
        TraceId = trace, SpanId = new SpanId(id), ParentSpanId = new SpanId(parent), StartTimeUnixNano = start, DurationNanos = duration, Name = name, ServiceName = service, Status = status,
    };

    private static string[] Lines<TKey, TValue>(IEnumerable<KeyValuePair<TKey, TValue>> of) where TKey : notnull => [.. of.Select(static f => $"{f.Key}: {f.Value}").Order(StringComparer.Ordinal)];

    /// <summary>What the store says of all time with spans no file has, <paramref name="hot"/>: the list, and what else is asked for, held against the spans.</summary>
    private static void AssertSays(Life life, SpanRecord[]? hot = null, bool volume = true, bool calls = true, string what = "")
    {
        hot ??= [];
        var files = Listed(life.Files);
        var truth = new SpanTruth([.. life.Flushed, .. hot]);
        var read  = SpanReadSession.Rent();
        try
        {
            var unflushed = new UnflushedSpans();
            unflushed.Add(hot.InMemory());
            unflushed.Join(life.Older, files, read, null, static (_, ex) => throw ex);
            using var list = new TraceListRead(new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, 100_000), files, unflushed.Traces, null, static (_, ex) => throw ex);
            Same("the list", truth.Rows().Select(static r => r.Line), list.Read(default, default).Rows.Select(SpanTruth.Line));
            using var tally = new TraceListRead(new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, 1), files, unflushed.Traces, null, static (_, ex) => throw ex);
            Same("the count", [$"{new TraceCount(truth.Rows().Count)}"], [$"{tally.Count(default, default)}"]);

            if (volume)
            {
                // A column a cell of the grid.
                var  cells = truth.Grid();
                long first = cells.Keys.First() - 1, last = cells.Keys.Last() + 1, from = first * TraceGrid.CellNanos, to = (last + 1) * TraceGrid.CellNanos;
                using var grid = new TraceGrid();
                WindowRead.AddTraces(files, from, to - 1, grid, read, static (_, ex) => throw ex);
                var columns = new VolumeColumns(from, to, (int)(last - first + 1));
                unflushed.CountInto(grid, columns);
                columns.Add(grid);
                var said = columns.ToVolume();
                Same("the volume", Lines(cells), Lines(Enumerable.Range(0, said.TotalSparkline.Length).Where(c => said.TotalSparkline[c] != 0 || said.ErrorSparkline[c] != 0)
                                                                 .Select(c => KeyValuePair.Create(first + c, (said.TotalSparkline[c], said.ErrorSparkline[c])))));
            }

            using var figures = new SpanFigures();
            WindowRead.AddFigures(files, long.MinValue, long.MaxValue, withCalls: true, figures, read, static (_, ex) => throw ex);
            UnflushedSpans.AddFigures(hot.InMemory(), long.MinValue, long.MaxValue, figures);
            unflushed.AddCalls(hot.InMemory(), default, long.MinValue, long.MaxValue, figures, files, read, null, static (_, ex) => throw ex);
            Same("the figures", Lines(truth.Figures().Where(f => calls || f.Key.From == f.Key.To)), Lines(SpanTruth.Said(figures).Where(f => calls || f.Key.From == f.Key.To)));
        }
        finally { SpanReadSession.Return(read); }

        void Same(string of, IEnumerable<string> expected, IEnumerable<string> said)
        {
            string[] its = [.. expected], came = [.. said];
            Assert.True(its.SequenceEqual(came), $"{what}: {of} lacks {string.Join(" | ", its.Except(came).Take(2))}, and has {string.Join(" | ", came.Except(its).Take(2))}");
        }
    }

    // ── Traces of days ───────────────────────────────────────────────

    /// <summary>
    /// A step every hour, each in the flush of its hour, and the job's own span, which starts first and is sent last, when
    /// the job ends. After a day the files with the newest steps are more than a day from the start of that one.
    /// </summary>
    [Theory]
    [InlineData(20)]
    [InlineData(23)]
    [InlineData(26)]
    [InlineData(60)]
    public void A_job_of_more_than_a_day_is_one_trace_though_its_own_span_comes_last(int hours)
    {
        var life = new Life();
        for (int h = 1; h < hours; h++) Flush(life, [Span(Job, (ulong)h + 1, 1, "worker", Noon + h * Hour, Minute, "step")]);
        AssertSays(life, what: "without its own span");

        // Of a job of more than two days some steps are neither near its start nor in the files of the last day: the map lacks their calls until they are on one page with it.
        bool calls = hours < 48;
        var  own   = Span(Job, 1, 0, "scheduler", Noon, hours * Hour, "the job", SpanStatusCode.Error);
        AssertSays(life, [own], calls: calls, what: "its own span is in no file");
        Flush(life, [own]);
        AssertSays(life, calls: calls, what: "with its own span");
        Merge(life);
        AssertSays(life, calls: calls, what: "in one file");
        Merge(life, Large);
        Assert.Empty(Assert.Single(life.Files).Outlines);
        AssertSays(life, calls: true, what: "on one page");
    }

    [Fact]
    public void A_span_that_comes_late_belongs_to_all_there_is_of_its_trace()
    {
        var life = new Life();
        foreach (var (id, hour) in new[] { (1, 0), (2, 1), (3, 40), (4, 20) })
        {
            Flush(life, [Span(Job, (ulong)id, id == 1 ? 0UL : 1UL, "worker", Noon + hour * Hour, id == 4 ? 21 * Hour : Second)]);
            // The third knows nothing of the two of forty hours before, nor when they were written; the fourth knows of all.
            if (id != 3) AssertSays(life, what: $"span {id}");
        }
        Assert.Equal(4u, List(life, Noon, Noon).SpanCount);
        Merge(life, Large);
        AssertSays(life, what: "on one page");
    }

    /// <summary>A span that is sent long after it ended: what there is of its trace from the time it lasted is found, though it began more than a day after the span did and lies in a file of days ago.</summary>
    [Fact]
    public void What_began_while_a_span_lasted_is_of_its_trace_however_late_that_comes()
    {
        var life = new Life();
        Flush(life, [Span(Job, 2, 1, "worker", Noon + 26 * Hour)]);
        Flush(life, [Span(new TraceId(7, 8), 1, 0, "worker", Noon + 60 * Hour)]);

        var own = Span(Job, 1, 0, "scheduler", Noon, 30 * Hour);
        AssertSays(life, [own], what: "in no file");
        Flush(life, [own], written: Noon + 61 * Hour);
        AssertSays(life, what: "in a file");
    }

    private static TraceSummary List(Life life, long from, long to)
    {
        using var list = new TraceListRead(new TraceListAsk(from, to, null, null, null, null, null, 10), Listed(life.Files), new Dictionary<TraceId, TraceOutline>(), null, static (_, ex) => throw ex);
        return Assert.Single(list.Read(default, default).Rows);
    }

    /// <summary>
    /// What was found for a trace is remembered. A span that comes after and started long before the others does not make that wrong; and as
    /// long as it is within a day of what is known of the trace, new or old, no file is asked again.
    /// </summary>
    [Fact]
    public void What_is_remembered_of_a_trace_holds_for_the_spans_that_come_after()
    {
        var life  = new Life();
        int asked = 0;
        Flush(life, [Span(Job, 1, 0, "worker", Noon, 29 * Hour, "root")]);
        SpanRecord first = Span(Job, 3, 1, "worker", Noon + 30 * Hour), late = Span(Job, 2, 1, "worker", Noon + 12 * Hour), later = Span(Job, 4, 1, "worker", Noon + 2 * Hour);
        AssertSays(life, [first], calls: false, what: "one span");
        AssertSays(life, [first, late], calls: false, what: "another that started between");
        life.Files[0].ReadingForTest = _ => asked++;
        Assert.Equal(3, SpansWith([first, late]));
        Assert.Equal(4, SpansWith([first, late, later]));
        Assert.Equal(3, SpansWith([first, later]));
        Assert.Equal(0, asked);
        life.Files[0].ReadingForTest = null;
        Flush(life, [first, late, later]);
        AssertSays(life, what: "all in a file");

        long SpansWith(SpanRecord[] hot)
        {
            var read = SpanReadSession.Rent();
            try
            {
                var unflushed = new UnflushedSpans();
                unflushed.Add(hot.InMemory());
                unflushed.Join(life.Older, life.Files, read, null, static (_, ex) => throw ex);
                return unflushed.Traces[Job].SpanCount;
            }
            finally { SpanReadSession.Return(read); }
        }
    }

    /// <summary>
    /// Parts of a trace that came more than a day apart know nothing of each other. When a later span is of both, or when parts are found on either side
    /// of one, that one is found too: it is of the time the row is of, and would be passed over there.
    /// </summary>
    /// <param name="spans">
    /// Of each when it started and ended, and when it was sent, in hours. Those of one flush are joined by a plus, and are asked for as they come. Other
    /// traces are flushed all the time.
    /// </param>
    [Theory]
    [InlineData("0 0 0, 48 48 48, 2 2 96, 98 98 98")]
    [InlineData("0 0 0, 48 48 48, 98 98 98, 0 99 99")]
    [InlineData("0 0 0, 48 48 48, 84 84 84, 0 1 98")]
    [InlineData("0 0 0, 48 48 48, 84 84 84, 85 85 85, 1 1 98, 99 99 99")]
    [InlineData("0 0 0, 48 48 48, 47 47 49, 96 96 96, 1 1 97")]
    [InlineData("0 0 0, 0 0 1, 48 48 48, 48 48 49, 96 96 96, 1 96 97")]
    [InlineData("50 50 50, 0 0 51, 100 100 100, 25 25 101")]
    [InlineData("0 0 0, 30 30 30, 60 60 60, 90 90 90, 120 120 120, 119 119 121, 3 3 122")]
    [InlineData("0 0 0, 48 48 48 + -10 -10 48, 49 49 49")]
    [InlineData("0 0 0, 48 48 48 + 90 90 90 + 91 91 91 + -30 -30 91")]
    [InlineData("0 0 0, 100 100 100 + 50 50 100 + -3 -3 100, 101 101 101")]
    [InlineData("0 0 0, 31 31 31, 31 31 32, 15 32 33, -1 34 34")]
    [InlineData("0 0 0, 31 31 31, 31 31 32, 15 32 33 + -1 34 34")]
    [InlineData("44 44 44 + 44 44 44, 54 54 54, 17 17 86")]
    [InlineData("12 59 61, 62 62 62, 32 32 95")]
    [InlineData("34 34 34, 16 37 37, 4 43 43, 30 88 88")]
    public void No_part_of_a_trace_is_left_out_of_a_row_that_is_of_its_time(string spans)
    {
        var   life   = new Life();
        var   others = new RandomSpans(3);
        ulong id     = 0;
        long  now    = Noon;
        foreach (string flush in spans.Split(", "))
        {
            var hot = new List<SpanRecord>();
            foreach (string one in flush.Split(" + "))
            {
                long[] at = [.. one.Split(' ').Select(static hour => Noon + long.Parse(hour) * Hour)];
                for (; now + 6 * Hour < at[2]; now += 6 * Hour)
                    if (hot.Count == 0) Flush(life, others.Next(1, now + 5 * Hour, 1), written: now + 5 * Hour);
                now = at[2];
                hot.Add(Span(Job, ++id, 99, "worker-" + id, at[0], at[1] - at[0]));
                AssertSays(life, [.. hot], volume: false, calls: false, what: $"{one}, not flushed");
            }
            Flush(life, [.. hot, .. others.Next(2, now, 1)], written: now);
            AssertSays(life, volume: false, calls: false, what: $"{flush}, flushed");
        }
        Merge(life);
        AssertSays(life, volume: false, calls: false, what: "merged");
        Merge(life, Large);
        AssertSays(life, volume: false, calls: false, what: "on one page");
    }

    /// <summary>
    /// Two parts that know nothing of each other, each with an outline of its own, and that of the older one is in the last file: a span of it came days late. Each has one
    /// row, whichever outline is met first, wherever other rows are between their spans.
    /// </summary>
    [Fact]
    public void Two_parts_of_a_trace_that_are_cut_have_a_row_each()
    {
        var life   = new Life();
        var others = new RandomSpans(5);
        var also   = new TraceId(7, 8);
        for (int h = 0; h <= 132; h += 2)
        {
            SpanRecord[] its = h switch
            {
                10       => [Span(Job, 1, 99, "worker", Noon + 10 * Hour)],
                100      => [Span(Job, 3, 99, "worker", Noon + 100 * Hour)],
                102      => [Span(Job, 4, 99, "worker", Noon + 102 * Hour)],
                130      => [Span(Job, 2, 99, "worker", Noon + 14 * Hour), Span(also, 1, 99, "worker", Noon + 130 * Hour)],
                128      => [Span(also, 2, 99, "worker", Noon + 128 * Hour)],
                _        => [],
            };
            Flush(life, [.. others.Next(1, Noon + h * Hour, 1), .. its], written: Noon + h * Hour + 10 * Second);
        }
        Assert.Equal([(2 * Hour, 2L), (4 * Hour, 2L)], life.Files.SelectMany(OutlinesOf).Where(static o => o.Id.Equals(Job)).Select(static o => (o.LastStart - o.FirstStart, o.SpanCount)));
        AssertSays(life, volume: false, calls: false);

        var rows = new List<(long, uint)>();
        for (long to = long.MaxValue; ;)
        {
            using var list = new TraceListRead(new TraceListAsk(long.MinValue, to, null, null, null, null, null, 2), Listed(life.Files), new Dictionary<TraceId, TraceOutline>(), null, static (_, ex) => throw ex);
            var page = list.Read(default, default);
            foreach (var row in page.Rows)
                if (row.TraceId.Equals(Job) && (!page.Capped || row.RootStartNano > page.ScanFloorNano)) rows.Add(((row.RootStartNano - Noon) / Hour, row.SpanCount));
            if (!page.Capped) break;
            to = page.ScanFloorNano;
        }
        Assert.Equal([(100, 2u), (10, 2u)], rows);
    }

    /// <summary>
    /// Two parts of a trace, three days apart, lie on one page since a merge, and one of them went on in another file. That file says what row it has; the row of the other is of what
    /// is on the page beside it. A list of the time of either has one of them, though what is said of the other is of no time of the list.
    /// </summary>
    /// <param name="goesOn">The day on which the part that goes on is.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void Of_two_parts_on_one_page_each_has_its_row_in_a_list_of_its_day(int goesOn)
    {
        var life   = new Life();
        var others = new RandomSpans(6);
        var parts  = new List<SpanSegment>();
        for (int day = 0; day <= 4; day++)
        {
            long at = Noon + day * Day;
            if (day is 0 or 3) parts.Add(Flush(life, [Span(Job, (ulong)day * 10 + 1, 99, "worker", at), Span(Job, (ulong)day * 10 + 2, 99, "worker", at + Second)]));
            Flush(life, [.. others.Next(3, at + Hour, 60), .. day == goesOn ? [Span(Job, (ulong)day * 10 + 3, 99, "worker", at + Hour)] : Array.Empty<SpanRecord>()], written: at + 2 * Hour);
        }
        var page = Merge(life, Large, [.. parts]);
        Assert.Equal((1, 0L), (page.Pages.Length, page.CutTraces));
        var outline = Assert.Single(life.Files.SelectMany(OutlinesOf), static o => o.Id.Equals(Job));
        Assert.Equal((3u, Noon + goesOn * Day), (outline.SpanCount, outline.FirstStart));

        foreach (int day in new[] { 0, 3 })
        {
            var row = List(life, Noon + day * Day - Hour, Noon + day * Day + Minute);
            Assert.Equal((Job, day == goesOn ? 3u : 2u, Noon + day * Day), (row.TraceId, row.SpanCount, row.RootStartNano));
        }
        AssertSays(life, volume: false, calls: false);
    }

    /// <summary>One span of a trace says it started in 1970. The page it lies on is of all the time since then, and nothing that is said of that is read for it.</summary>
    [Fact]
    public void For_a_span_with_a_wrong_clock_what_is_said_of_the_years_between_is_not_read()
    {
        var life = new Life();
        for (int day = 0; day < 20; day++)
            for (int part = 0; part < 2; part++) Flush(life, [Span(new TraceId(8, (ulong)day + 1), (ulong)part + 1, 99, "worker", Noon + day * Day + part * Minute)]);
        long now  = Noon + 20 * Day;
        var  last = Flush(life, [Span(Job, 1, 99, "worker", 1), Span(Job, 2, 0, "worker", now)]);
        Assert.Equal(20, life.Files.Sum(static f => f.CutTraces));
        var read = new HashSet<SpanSegment>();
        foreach (var file in life.Files) file.ReadingForTest = _ => read.Add(file);
        Assert.Equal(2u, List(life, now, now).SpanCount);
        Assert.Equal([last], read);
        foreach (var file in life.Files) file.ReadingForTest = null;
        AssertSays(life, volume: false, calls: false);
    }

    /// <summary>
    /// A job that rests for more than a day between its steps, and sends its own span when it ends. That one is of all the time the job took, and the job is one
    /// row wherever it is asked for from then on. Without it the steps know nothing of each other.
    /// </summary>
    [Fact]
    public void The_own_span_of_a_job_that_rested_for_days_makes_it_one()
    {
        var life   = new Life();
        var others = new RandomSpans(4);
        for (int h = 0; h <= 90; h += 5) Flush(life, [.. others.Next(1, Noon + h * Hour, 1), .. h % 30 == 0 ? [Span(Job, (ulong)h + 2, 1, "worker", Noon + h * Hour)] : Array.Empty<SpanRecord>()]);
        Assert.Equal(1u, SpanCount([]));

        SpanRecord own = Span(Job, 1, 0, "scheduler", Noon, 90 * Hour);
        Assert.Equal(5u, SpanCount([own]));
        Flush(life, [own]);
        Assert.Equal(5u, SpanCount([]));
        AssertSays(life, volume: false, calls: false);

        uint SpanCount(SpanRecord[] hot)
        {
            var read = SpanReadSession.Rent();
            try
            {
                var unflushed = new UnflushedSpans();
                unflushed.Add(hot.InMemory());
                unflushed.Join(new OlderParts(), Listed(life.Files), read, null, static (_, ex) => throw ex);
                using var list = new TraceListRead(new TraceListAsk(Noon, Noon + Minute, null, null, null, null, null, 10), Listed(life.Files), unflushed.Traces, null, static (_, ex) => throw ex);
                return Assert.Single(list.Read(default, default).Rows, static row => row.TraceId.Equals(Job)).SpanCount;
            }
            finally { SpanReadSession.Return(read); }
        }
    }

    /// <summary>A span may say of itself that it took a month. One that says a year has no true start, and the files are not all looked into for the time it says.</summary>
    [Theory]
    [InlineData(59, 6)]
    [InlineData(61, 1)]
    public void A_span_of_more_than_two_months_is_looked_for_by_its_start(int days, int files)
    {
        // A file is asked by the number of the trace, which has to be among those it has.
        var life  = new Life();
        var other = Enumerable.Range(1, 1000).Select(static t => new TraceId(8, (ulong)t)).First(static id => TraceDirectory.HashOf(id) < TraceDirectory.HashOf(Job));
        for (int day = 50; day >= 0; day -= 10) Flush(life, [Span(other, (ulong)day + 1, 0, "worker", Noon - day * 24 * Hour)]);
        var asked = new HashSet<SpanSegment>();
        foreach (var file in life.Files) file.ReadingForTest = _ => asked.Add(file);
        Flush(life, [Span(Job, 1, 0, "worker", Noon - days * 24 * Hour, days * 24 * Hour)]);
        Assert.Equal(files, asked.Count);
    }

    /// <summary>The directory of a file knows a trace by 32 bits made of its id: a flush may be sent to a page for a trace of which there is nothing on it.</summary>
    [Fact]
    public void A_trace_whose_number_is_that_of_another_has_nothing_of_it()
    {
        var life = new Life();
        var twin = RandomSpans.Alike(Job, 8);
        Assert.Equal(TraceDirectory.HashOf(Job), TraceDirectory.HashOf(twin));
        Flush(life, [Span(Job, 1, 0, "shop", Noon), Span(Job, 2, 1, "worker", Noon + 1), Span(Job, 3, 2, "store", Noon + 2)]);
        Flush(life, [Span(twin, 1, 0, "mail", Noon + Second), Span(twin, 2, 1, "sender", Noon + Second + 1)]);
        Assert.All(life.Files, static file => Assert.Empty(file.Outlines));             // neither goes on in another file
        SpanRecord[] next = [Span(twin, 3, 2, "gate", Noon + Minute), Span(Job, 4, 3, "disk", Noon + Minute)];
        AssertSays(life, next);
        Flush(life, next);
        AssertSays(life);
        Assert.Equal([3L, 4L], OutlinesOf(life.Files[^1]).Select(static trace => trace.SpanCount).Order());
        Merge(life, Small, [.. life.Files]);
        AssertSays(life);
    }

    /// <summary>
    /// Jobs as they are sent: a step when it ends, some of which ran for a day or more, and the job's own span last of
    /// all; ordinary traces with them; and any of the files merged with any others. Some rest for days, and their steps may wait for days before they are sent: the
    /// volume and the map do not know then that what comes after is of the same trace, and the list has it in one row.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(6, true)]
    [InlineData(7, true)]
    [InlineData(8, true)]
    public void Jobs_of_days_are_whole_at_every_moment_of_their_lives(int first, bool restForDays)
    {
        string[] services = ["orders", "payments", "gateway", "mail"];
        int jobsEnded = 0;
        for (int seed = first * 100; seed < first * 100 + 12; seed++)
        {
            var rng    = new Random(seed);
            var size   = new PageSize(rng.Next(6, 60), 100_000);
            var random = new RandomSpans(seed);
            var life   = new Life();
            var jobs   = new List<(TraceId Id, ulong Last, long Began, long Sent)>();
            long at    = Noon;
            for (int step = restForDays ? 24 : rng.Next(4, 16); step > 0; step--)
            {
                at += rng.NextInt64(1, 12) * Hour + rng.NextInt64(Hour);
                if (jobs.Count < 4 && rng.Next(2) == 0) jobs.Add((new TraceId(999, (ulong)(seed * 100L + step)), 1, at - Hour, at));
                var batch = random.Next(rng.Next(1, 8), at, rng.Next(5, 40));
                for (int j = jobs.Count - 1; j >= 0; j--)
                {
                    var (id, last, began, sent) = jobs[j];
                    if (restForDays ? rng.Next(4) != 0 : rng.Next(3) == 0 && at - sent < 10 * Hour) continue;        // nothing of it ended this time
                    long start = rng.Next(3) == 0 ? began + rng.NextInt64(at - began) : at - rng.NextInt64(Minute);
                    long took  = restForDays && rng.Next(3) == 0 ? rng.NextInt64(Math.Min(at - start, Hour) + 1) : at - start;
                    batch.Insert(rng.Next(batch.Count + 1), Span(id, last + 1, 1, services[rng.Next(4)], start, took, "step", rng.Next(20) == 0 ? SpanStatusCode.Error : SpanStatusCode.Unset));
                    jobs[j] = (id, last + 1, began, at);
                    if (rng.Next(6) != 0) continue;
                    batch.Add(Span(id, 1, 0, "scheduler", began, at - began, "the job", SpanStatusCode.Error));
                    jobs.RemoveAt(j);
                    jobsEnded++;
                }
                AssertSays(life, [.. batch], volume: !restForDays, calls: !restForDays, what: $"seed {seed}, {step} steps before the end, not flushed");
                Flush(life, batch, size, written: at);
                if (life.Files.Count > 1 && rng.Next(2) == 0) Merge(life, size, [.. life.Files.OrderBy(_ => rng.Next()).Take(rng.Next(2, life.Files.Count + 1))]);
                Assert.InRange(life.Files.Sum(static f => f.Pages.Length), 1, 3 * TraceJoin.MostPages);
                AssertSays(life, volume: !restForDays, calls: !restForDays && life.Files.Sum(static f => f.Pages.Length) <= TraceJoin.MostPages, what: $"seed {seed}, {step} steps before the end");
            }
        }
        Assert.InRange(jobsEnded, restForDays ? 3 : 8, int.MaxValue);
    }

    // ── Any traces of days ───────────────────────────────────────────

    /// <summary>
    /// Traces of many days: steps that rest for hours or for days, jobs that lie in one another, spans that began when an earlier one did, spans that are sent
    /// days late. There is a flush every few hours; after it the merges a store would plan, or any files merged with any others, or none. At every moment
    /// a list of all there is has one row for each trace, which says what all its spans do. Asked for a few rows at a time it has each span
    /// once, and no more rows of a trace than there are times it rested for more than a day.
    /// </summary>
    [Theory]
    [InlineData(1, "planned")]
    [InlineData(2, "planned")]
    [InlineData(3, "any")]
    [InlineData(4, "any")]
    [InlineData(5, "none")]
    [InlineData(6, "none")]
    public void Traces_of_days_are_whole_whichever_files_are_merged(int first, string merges)
    {
        for (int seed = first * 1000; seed < first * 1000 + 3; seed++)
        {
            var rng      = new Random(seed);
            var size     = new PageSize(rng.Next(2) == 0 ? rng.Next(1, 8) : rng.Next(8, 40), 100_000);
            var ordinary = new RandomSpans(seed);
            var life     = new Life();
            int days     = rng.Next(3, 8), next = 0;
            var sent     = new List<(SpanRecord Span, long At)>();
            for (ulong t = 1, count = (ulong)rng.Next(1, 5); t <= count; t++) sent.AddRange(OfDays(new TraceId(999, t), rng, Noon + rng.NextInt64(days * Day / 2), Noon + days * Day));
            sent.Sort(static (a, b) => a.At.CompareTo(b.At));
            for (long now = Noon; next < sent.Count || now < Noon + days * Day;)
            {
                now += Hour + rng.NextInt64(11 * Hour);
                string what = $"seed {seed}, {(now - Noon) / (double)Hour:F1} h";
                int    end  = next;
                while (end < sent.Count && sent[end].At <= now) end++;
                for (int look = next + rng.Next(3); look < end; look += rng.Next(1, 4))         // as they come: what is remembered of the first has to hold for the others
                {
                    SpanRecord[] hot = [.. sent[next..(look + 1)].Select(static s => s.Span)];
                    AssertSays(life, hot, volume: false, calls: false, what: $"{what}, {hot.Length} not flushed");
                    AssertHasEachOnce(life, hot, rng.Next(1, 5), $"{what}, {hot.Length} not flushed");
                }
                Flush(life, [.. sent[next..end].Select(static s => s.Span), .. ordinary.Next(rng.Next(1, 4), now - Hour, 60)], size, written: now);
                next = end;
                Check("flushed");
                if (merges == "planned" && MergeAsPlanned(life, now, size) > 0) Check("merged");
                if (merges != "any" || life.Files.Count < 2 || rng.Next(2) == 0) continue;
                Merge(life, size, [.. life.Files.OrderBy(_ => rng.Next()).Take(rng.Next(2, Math.Min(8, life.Files.Count) + 1))]);
                Check("merged");

                void Check(string when)
                {
                    AssertSays(life, volume: false, calls: false, what: $"{what}, {when}");
                    AssertHasEachOnce(life, [], rng.Next(1, 5), $"{what}, {when}");
                }
            }
        }
    }

    /// <summary>Merges the files as the store does, for as long as there is something to merge.</summary>
    private int MergeAsPlanned(Life life, long now, PageSize size)
    {
        for (int merges = 0; ; merges++)
        {
            var some = MergePlan.Next([.. life.Files.Select(static f => new MergeFile(f.Facts.Spans, f.Facts.TermFrom, f.CutTraces, f.Facts.LateCalls))], now);
            if (some.Count == 0) return merges;
            Merge(life, size, [.. some.Select(i => life.Files[i])]);
        }
    }

    /// <summary>The list asked for a few rows at a time until it comes to its end.</summary>
    private static void AssertHasEachOnce(Life life, SpanRecord[] hot, int rows, string what)
    {
        var files   = Listed(life.Files);
        var counted = new Dictionary<TraceId, (long Spans, int Rows)>();
        var read    = SpanReadSession.Rent();
        try
        {
            var unflushed = new UnflushedSpans();
            unflushed.Add(hot.InMemory());
            unflushed.Join(life.Older, files, read, null, static (_, ex) => throw ex);
            for (long to = long.MaxValue; ;)
            {
                using var list = new TraceListRead(new TraceListAsk(long.MinValue, to, null, null, null, null, null, rows), files, unflushed.Traces, null, static (_, ex) => throw ex);
                var page = list.Read(default, default);
                foreach (var row in page.Rows)
                {
                    if (page.Capped && row.RootStartNano <= page.ScanFloorNano) continue;
                    var (spans, had) = counted.GetValueOrDefault(row.TraceId);
                    counted[row.TraceId] = (spans + row.SpanCount, had + 1);
                }
                if (!page.Capped) break;
                if (page.ScanFloorNano >= to) rows *= 2;                    // there are as many at one time
                Assert.True(rows < 10_000, $"{what}: the list does not get below {to}");
                to = page.ScanFloorNano;
            }

            // However many rows a trace has, it is one.
            using var tally = new TraceListRead(new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, 1), files, unflushed.Traces, null, static (_, ex) => throw ex);
            Assert.True(new TraceCount(counted.Count) == tally.Count(default, default), what);
        }
        finally { SpanReadSession.Return(read); }

        foreach (var trace in life.Flushed.Concat(hot).GroupBy(static s => s.TraceId))
        {
            long[] starts = [.. trace.Select(static s => s.StartTimeUnixNano).Order()];
            int    most   = 1 + Enumerable.Range(1, starts.Length - 1).Count(i => starts[i] - starts[i - 1] > Day);
            var (spans, had) = counted.GetValueOrDefault(trace.Key);
            Assert.True(spans == starts.Length && had <= most, $"{what}: {rows} rows at a time have {spans} of the {starts.Length} spans of {trace.Key} in {had} rows, of {most} at the most");
        }
    }

    /// <summary>The spans of a trace of days, each with when it is sent: mostly when it ends.</summary>
    private static List<(SpanRecord Span, long At)> OfDays(TraceId id, Random rng, long from, long to)
    {
        string[] services = ["orders", "payments", "gateway"];
        var   sent = new List<(SpanRecord Span, long At)>();
        ulong last = 0;
        switch (rng.Next(4))
        {
            case 0: Rests(); break;
            case 1: Nested(0, from, to, rng.Next(2, 5)); break;
            case 2: Anywhere(); break;
            default: Called(0, from, to, 3); break;
        }
        return sent;

        // Steps after a rest of minutes, of hours, of about a day, of days. Every other one is long, and began about when one before it did.
        void Rests()
        {
            long at = from;
            for (int i = rng.Next(4, 11); i > 0; i--)
            {
                at += rng.Next(4) switch { 0 => rng.NextInt64(Hour), 1 => rng.NextInt64(12 * Hour), 2 => 20 * Hour + rng.NextInt64(10 * Hour), _ => 26 * Hour + rng.NextInt64(34 * Hour) };
                long start = sent.Count == 0 || rng.Next(2) == 0 ? at - Second : Math.Min(at - Second, sent[rng.Next(sent.Count)].Span.StartTimeUnixNano + rng.NextInt64(50 * Hour) - 25 * Hour);
                Add(i == 1 ? 0UL : 99UL, start, at);
            }
        }

        // A job that does something, waits, has another done, and does something at the end; and so has that one.
        void Nested(ulong parent, long begins, long ends, int levels)
        {
            if (ends <= begins) return;
            ulong me = Add(parent, begins, ends);
            for (int i = rng.Next(3); i > 0; i--) Step(begins + rng.NextInt64(Hour));
            long inner = begins + rng.NextInt64(44 * Hour), over = ends - Minute - rng.NextInt64(10 * Hour);
            if (levels == 0 || inner >= over) return;
            Nested(me, inner, over, levels - 1);
            for (int i = rng.Next(3); i > 0; i--) Step(over + rng.NextInt64(ends - over));

            void Step(long at) => Add(me, at, at + Second);
        }

        // A few spans of any time, some of which their sender could not send for days.
        void Anywhere()
        {
            for (int i = rng.Next(3, 8); i > 0; i--)
            {
                long start = from + rng.NextInt64(to - from);
                Add(i == 1 ? 0UL : 99UL, start, rng.Next(2) == 0 ? start + Minute : Math.Min(start + rng.NextInt64(Hour, 72 * Hour), Math.Max(to, start + Minute)), rng.Next(6) == 0 ? rng.NextInt64(3 * Day) : 0);
            }
        }

        // A job, what it calls, what that calls. Some only begin what goes on without them.
        void Called(ulong parent, long begins, long ends, int depth)
        {
            ulong me = Add(parent, begins, ends, rng.Next(10) == 0 ? rng.NextInt64(3 * Day) : 0);
            for (int i = depth == 0 ? 0 : rng.Next(4); i > 0; i--)
            {
                long start = begins + rng.NextInt64(ends - begins + 1);
                Called(me, start, (rng.Next(2) == 0 ? Math.Min(ends, start + rng.NextInt64(Minute)) : start + rng.NextInt64(ends - start + 1)) + (rng.Next(8) == 0 ? rng.NextInt64(Day) : 0), depth - 1);
            }
        }

        ulong Add(ulong parent, long start, long end, long late = 0)
        {
            sent.Add((Span(id, ++last, parent, services[rng.Next(3)], start, end - start, "step", rng.Next(20) == 0 ? SpanStatusCode.Error : SpanStatusCode.Unset), end + late + rng.NextInt64(Minute)));
            return last;
        }
    }

    // ── What is looked into ──────────────────────────────────────────

    /// <summary>With thousands of traces that go on in every flush the newest file has the outlines of them all: the others are not asked.</summary>
    [Fact]
    public void Files_behind_the_one_that_has_all_the_outlines_are_not_looked_into()
    {
        var life = new Life();
        var ids  = Enumerable.Range(1, 40).Select(static t => new TraceId(9, (ulong)t)).ToArray();
        for (int f = 0; f < 12; f++) Flush(life, [.. ids.Select((id, t) => Span(id, (ulong)f + 1, 0, "worker", Noon + f * Minute + t))], Large);
        var asked = new List<int>();
        for (int f = 0; f < life.Files.Count; f++)
        {
            int file = f;
            life.Files[f].ReadingForTest = _ => { if (asked.Count == 0 || asked[^1] != file) asked.Add(file); };
        }

        SpanRecord[] next = [.. ids.Select((id, t) => Span(id, 100, 0, "worker", Noon + Hour + t))];
        AssertSays(life, next, volume: false, calls: false);                    // asked for the list, and once more by it
        asked.Clear();
        Look(life, next, forCalls: false);
        Assert.Equal([11], asked);

        // For the calls there are pages to read too: of so many files as it takes.
        asked.Clear();
        Look(life, next, forCalls: true);
        Assert.Equal([11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0], asked);            // a page each is far from enough
        var many = new Life();
        for (int f = 0; f < TraceJoin.MostPages + 6; f++) Flush(many, [Span(Job, (ulong)f + 1, 0, "worker", Noon + f * Minute)]);
        var looked = new HashSet<SpanSegment>();
        foreach (var file in many.Files) file.ReadingForTest = _ => looked.Add(file);
        Look(many, [Span(Job, 100, 0, "worker", Noon + 3 * Hour)], forCalls: true);
        Assert.Equal(many.Files.Skip(6), many.Files.Where(looked.Contains));

        // And of its newest pages, when they are all in one.
        var one   = Merge(many, new PageSize(1, 4096));
        var pages = new SortedSet<int>();
        Assert.Equal(TraceJoin.MostPages + 6, one.Pages.Length);
        one.ReadingForTest = offset => { if (Array.FindIndex(one.Pages, page => page.Offset == offset) is >= 0 and var page) pages.Add(page); };
        Look(many, [Span(Job, 100, 0, "worker", Noon + 3 * Hour)], forCalls: true, reads: true);
        Assert.Equal(Enumerable.Range(6, TraceJoin.MostPages), pages);
    }

    /// <summary>
    /// A sender has the unit of its durations wrong, and says of each span that it took thirty hours. The files are asked for all of that time: what is there was found anyway, and a
    /// flush reads no more for it than for spans of a second, however long the trace goes on.
    /// </summary>
    [Fact]
    public void Spans_that_say_they_took_days_cost_a_flush_no_more_reads()
    {
        int[] asIsRight = ReadsOf(Second), asIsWrong = ReadsOf(30 * Hour);
        Assert.Equal(asIsRight, asIsWrong);
        Assert.InRange(asIsRight[^1], TraceJoin.MostPages, 2 * TraceJoin.MostPages + 10);
        Assert.Equal(asIsRight[^10], asIsRight[^1]);

        // Of each flush, a minute after the one before, how often it reads in the files.
        int[] ReadsOf(long duration)
        {
            var life  = new Life();
            var reads = new int[TraceJoin.MostPages + 30];
            for (int f = 0; f < reads.Length; f++)
            {
                int flush = f;
                foreach (var file in life.Files) file.ReadingForTest = _ => reads[flush]++;
                long at = Noon + f * Minute;
                Held(SpanFlush.Write(NewPath(), Enumerable.Range(0, 16).Select(i => Span(Job, (ulong)(flush * 16 + i + 1), 99, "worker", at + i, duration)).InMemory(), Listed(life.Files), pools: null, zstdQuality: 1,
                                     written: at + Second, unread: static (_, ex) => throw ex, pageSize: Small));
                foreach (var file in life.Files) file.ReadingForTest = null;
                life.Files.Add(_open[^1]);
            }
            return reads;
        }
    }

    /// <summary>What a read finds of the traces that go on is found once for all, and the others wait for it: for as long as they like.</summary>
    [Fact]
    public async Task Who_waits_for_what_another_read_finds_may_go()
    {
        var life = new Life();
        Flush(life, [Span(Job, 1, 0, "worker", Noon)]);
        SpanRecord[] next = [Span(Job, 2, 1, "worker", Noon + Second)];
        using ManualResetEventSlim reading = new(), go = new();
        int reads = 0;
        life.Files[0].ReadingForTest = _ =>
        {
            Interlocked.Increment(ref reads);
            reading.Set();
            Assert.True(go.Wait(TimeSpan.FromSeconds(30)));
        };
        var first = Task.Run(() => SpansWith(default));
        Assert.True(reading.Wait(TimeSpan.FromSeconds(30)));
        using var gone = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        Assert.ThrowsAny<OperationCanceledException>(() => SpansWith(gone.Token));
        var second = Task.Run(() => SpansWith(default));
        Assert.False(second.Wait(30));
        go.Set();
        Assert.Equal((2, 2), (await first, await second));
        int before = reads;
        Assert.Equal(2, SpansWith(default));
        Assert.Equal(before, reads);

        long SpansWith(CancellationToken ct)
        {
            var read = SpanReadSession.Rent();
            try
            {
                var unflushed = new UnflushedSpans();
                unflushed.Add(next.InMemory());
                unflushed.Join(life.Older, life.Files, read, null, static (_, ex) => throw ex, ct);
                return unflushed.Traces[Job].SpanCount;
            }
            finally { SpanReadSession.Return(read); }
        }
    }

    private static TraceJoin Look(Life life, SpanRecord[] spans, bool forCalls, bool reads = false)
    {
        var read = SpanReadSession.Rent();
        try
        {
            var join = new TraceJoin([.. spans.Select(static s => s.TraceId)], [.. spans.Select(static s => new TimeRange { From = s.StartTimeUnixNano, To = s.StartTimeUnixNano })],
                                     Listed(life.Files), life.Older.Returned, read, null, static (_, ex) => throw ex);
            join.Look(forCalls);
            Assert.Equal(spans.Length, join.Older.Count);
            if (reads) join.Read(forCalls ? new CutCalls() : null);
            return join;
        }
        finally { SpanReadSession.Return(read); }
    }

    /// <summary>A sender may make a service of what is an id, and a trace of days have any number of them. They are written with every file that has a part of it.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(1024)]
    [InlineData(1031)]
    public void The_services_of_a_trace_are_kept_once_each_and_only_so_many(int different)
    {
        var rng      = new Random(different);
        var texts    = new FewTexts();
        var expected = new List<string>();
        for (int i = 0; i < different * 5; i++)
        {
            string text = "service-" + (i < different ? i : rng.Next(different));
            texts.Add(text);
            if (!expected.Contains(text) && expected.Count < 1024) expected.Add(text);
            Assert.Equal(expected.Count, texts.Count);
        }
        Assert.Equal(expected, texts.ToArray());
        Assert.Equal(expected, Enumerable.Range(0, texts.Count).Select(i => texts[i]));

        // And so in the files: the outline of the second has them of both.
        var life = new Life();
        SpanRecord[] spans = [.. Enumerable.Range(0, different).Select(i => Span(Job, (ulong)i + 1, 0, "service-" + i, Noon + i))];
        Flush(life, spans[..(different / 2 + 1)]);
        Flush(life, [.. spans[(different / 2)..], Span(Job, 9_999, 0, "service-0", Noon + Second)]);
        Assert.Equal(expected.Order(StringComparer.Ordinal), Assert.Single(OutlinesOf(life.Files[1])).Services.ToArray().Order(StringComparer.Ordinal));
    }

    internal static List<TraceOutline> OutlinesOf(SpanSegment file)
    {
        var read = SpanReadSession.Rent();
        try
        {
            var outlines = new List<TraceOutline>();
            for (int b = 0; b < file.Outlines.Length; b++)
            {
                var block = file.OpenOutlines(b, read);
                for (int i = 0; i < block.RowCount; i++) outlines.Add(block.Outline(i, null));
            }
            return outlines;
        }
        finally { SpanReadSession.Return(read); }
    }

    // ── A flush that could not look into the files ────────────────────

    /// <summary>
    /// Four flushes of a trace of four spans, and the third can read nothing of the files before it, however often it tries. It has
    /// the trace's own span, which started before the others or among them. The next one that has a span of the trace makes it whole again, and so does a page that has all of it.
    /// </summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    public void What_a_flush_could_not_look_for_is_found_by_the_next_one(bool memory, int started)
    {
        SpanRecord[] spans =
        [
            Span(Job, 2, 1, "back", Noon + 2 * Second), Span(Job, 3, 1, "store", Noon + 3 * Second),
            Span(Job, 1, 0, "front", Noon + started * Second + 1, 9 * Second, "the request", SpanStatusCode.Error), Span(Job, 4, 1, "mail", Noon + 4 * Second),
        ];
        var others = new RandomSpans(3, more: false);
        foreach (string then in new[] { "flush", "merge", "merge two, flush", "one page" })
        {
            var life = new Life();
            for (int f = 0; f < 3; f++)
                Flush(life, [spans[f], .. others.Next(2, Noon + f * Minute, 5)], fault: f < 2 ? null : memory ? () => new OutOfMemoryException() : () => new IOException("not now"));
            Assert.Equal((1, 0), (life.Files[1].CutTraces, life.Files[2].Outlines.Length));

            switch (then)
            {
                case "flush":
                    AssertSays(life, [spans[3]], volume: false, calls: false, what: "a span is in no file");
                    Flush(life, [spans[3]]);
                    break;
                case "merge":
                    Merge(life);                                               // where all of it is on a page of a few rows
                    break;
                case "one page":
                    Merge(life, Large);
                    Assert.Empty(life.Files[0].Outlines);
                    break;
                default:
                    // The outline of the second file and the rows of the third are in one file now: nothing says that one came after the other.
                    Merge(life, Small, life.Files[1], life.Files[2]);
                    Assert.Equal(1, life.Files[1].CutTraces);
                    Flush(life, [spans[3]]);
                    break;
            }
            AssertSays(life, volume: false, calls: false, what: then);
        }
    }

    /// <summary>
    /// The same with a flush that has more of the trace than a page holds. It writes an outline of what it has, which says that it may lack something: nobody goes by
    /// it who looks for all of the trace, whether what was before it has an outline or not. That stays so when the file is merged with others.
    /// </summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void An_outline_of_a_flush_that_could_not_look_is_not_gone_by(bool memory, bool merged, bool after)
    {
        var life   = new Life();
        var others = new RandomSpans(6);
        SpanRecord[] spans = [.. Enumerable.Range(1, 80).Select(static i => Span(Job, (ulong)i, i == 5 ? 0UL : 5UL, "worker-" + i % 3, Noon + i * Second))];
        SpanRecord[] first = [.. spans.Where((_, i) => i % (after ? 2 : 9) == 1)], second = [.. spans.Except(first)];
        Flush(life, first);
        Assert.Equal(after ? 1 : 0, OutlinesOf(life.Files[0]).Count);
        Flush(life, second, fault: memory ? static () => new OutOfMemoryException() : static () => new IOException("not now"));
        Assert.Equal((second.Length, OutlineLacks.WhatWasAway), ((int)Assert.Single(OutlinesOf(life.Files[1])).SpanCount, Assert.Single(OutlinesOf(life.Files[1])).Lacks));
        if (merged)
        {
            Flush(life, others.Next(3, Noon + Hour, 1));
            var one = Merge(life, Small, life.Files[1], life.Files[2]);
            Assert.Equal(OutlineLacks.WhatWasAway, Assert.Single(OutlinesOf(one), static o => o.Id.Equals(Job)).Lacks);
        }
        SpanRecord[] next = [Span(Job, 90, 5, "worker-1", Noon + Minute)];
        AssertSays(life, next, volume: false, calls: false, what: "it goes on");
        Flush(life, next);
        AssertSays(life, volume: false, calls: false, what: "it went on");
        var last = Assert.Single(OutlinesOf(life.Files[^1]));
        Assert.Equal((81, life.Files[^1].Facts.Generation, OutlineLacks.Nothing), ((int)last.SpanCount, last.Generation, last.Lacks));
    }

    /// <summary>Most of what keeps a flush from reading a file is over in a moment, and what the flush writes is there to stay: it tries again.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public void What_cannot_be_read_for_a_moment_costs_a_flush_nothing(int faults, bool memory)
    {
        var life   = new Life();
        var random = new RandomSpans(5);
        var spans  = random.Next(12, Noon, 60);
        Flush(life, spans.GetRange(0, spans.Count / 3));
        Flush(life, spans.GetRange(spans.Count / 3, spans.Count / 3));

        // Each try fails at another place: at its first read, and in the midst of it.
        int reads = 0, failed = 0;
        foreach (var file in life.Files)
            file.ReadingForTest = _ =>
            {
                if (failed >= faults || reads++ < failed * 3) return;
                failed++;
                reads = 0;
                throw memory ? new OutOfMemoryException() : new IOException("not now");
            };
        var said = new List<(SpanSegment? File, Exception Fault)>();
        var last = spans.GetRange(2 * (spans.Count / 3), spans.Count - 2 * (spans.Count / 3));
        var made = Held(SpanFlush.Write(NewPath(), last.InMemory(), Listed(life.Files), pools: null, zstdQuality: 1, unread: (file, fault) => said.Add((file, fault)), pageSize: Small));
        foreach (var file in life.Files) file.ReadingForTest = null;
        life.Files.Add(made);
        life.Flushed.AddRange(last);
        Assert.Equal(faults, failed);
        Assert.Equal(memory ? 0 : faults, said.Count);              // no memory is said when it was so the last time too
        AssertSays(life);
    }

    /// <summary>What is damaged is so the next time too. The spans wait in memory while a flush tries.</summary>
    [Fact]
    public void What_is_damaged_is_not_asked_for_again()
    {
        var life = new Life();
        Flush(life, [Span(Job, 1, 0, "worker", Noon)]);
        Flush(life, [Span(Job, 2, 1, "worker", Noon + Second)]);
        int said = 0;
        life.Files[1].ReadingForTest = static _ => throw new InvalidDataException("damaged");
        Held(SpanFlush.Write(NewPath(), new[] { Span(Job, 3, 1, "worker", Noon + 2 * Second) }.InMemory(), Listed(life.Files), pools: null, zstdQuality: 1, unread: (_, _) => said++, pageSize: Small));
        int once = said;
        said = 0;
        life.Files[1].ReadingForTest = static _ => throw new IOException("not now");
        Held(SpanFlush.Write(NewPath(), new[] { Span(Job, 3, 1, "worker", Noon + 2 * Second) }.InMemory(), Listed(life.Files), pools: null, zstdQuality: 1, unread: (_, _) => said++, pageSize: Small));
        life.Files[1].ReadingForTest = null;
        Assert.InRange(once, 1, 4);
        Assert.Equal(3 * once, said);
    }

    /// <summary>The same with anything: flushes that find nothing out now and then, and any files merged. When each trace of theirs has gone on in one more flush, the list is right.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Whatever_flushes_could_not_look_for_the_list_is_right_again_when_the_traces_go_on(int first)
    {
        int failures = 0;
        for (int seed = first * 1000; seed < first * 1000 + 15; seed++)
        {
            var rng    = new Random(seed);
            var size   = new PageSize(rng.Next(6, 60), 100_000);
            var life   = new Life();
            var coming = new RandomSpans(seed).Next(rng.Next(5, 25), Noon, rng.Next(10, 90));
            var again  = new HashSet<TraceId>();
            for (int next = 0; next < coming.Count;)
            {
                var batch = coming.GetRange(next, Math.Min(rng.Next(1, 40), coming.Count - next));
                next += batch.Count;
                bool fails = life.Files.Count > 0 && rng.Next(4) == 0;
                Flush(life, batch, size, fails ? static () => new OutOfMemoryException() : null);
                foreach (var span in batch) if (fails) again.Add(span.TraceId); else again.Remove(span.TraceId);
                failures += fails ? 1 : 0;
                if (life.Files.Count > 1 && rng.Next(3) == 0) Merge(life, size, [.. life.Files.OrderBy(_ => rng.Next()).Take(rng.Next(2, life.Files.Count + 1))]);
            }
            if (again.Count > 0) Flush(life, [.. again.Select((id, i) => Span(id, 90_000, 1, "late", Noon + 200 * Second + i))], size);
            AssertSays(life, volume: false, calls: false, what: $"seed {seed}");
        }
        Assert.InRange(failures, 10, int.MaxValue);
    }

    /// <summary>
    /// A file is made that has more rows of a trace than its outline says there are spans, on several pages: some copied as they lie, some made of small ones.
    /// When these are of the time the outline is of it does not get into the file. When they are of another it does, and is of its own; and nobody goes
    /// by it. So all the rows count, for the list and for the next flush, which has the trace whole again.
    /// </summary>
    [Theory]
    [InlineData(7, false)]
    [InlineData(20, false)]
    [InlineData(7, true)]
    [InlineData(20, true)]
    public void An_outline_with_fewer_spans_than_a_new_file_has_is_not_gone_by(int rows, bool ofItsTime)
    {
        var life = new Life();
        SpanRecord[] spans = [.. Enumerable.Range(1, 100).Select(static i => Span(Job, (ulong)i, i == 60 ? 0UL : 60UL, "worker-" + i % 3, Noon + i * Second, name: "part " + i))];
        SpanRecord[][] flushes = [.. Enumerable.Range(0, 4).Select(f => ofItsTime ? spans[..(4 * rows)].Where((_, i) => i % 4 == (f + 3) % 4).ToArray() : spans[(f * rows)..((f + 1) * rows)])];
        for (int f = 0; f < 4; f++) Flush(life, flushes[f], fault: f < 2 ? null : static () => new OutOfMemoryException());
        Assert.Equal([0L, 1, 0, 0], life.Files.Select(static f => f.CutTraces));

        // Those of its time are as many as it says when only one of the two files is merged with it, but others: nothing shows that but when they came.
        var some = Merge(life, Small, life.Files[1], life.Files[2]);
        Assert.Equal((2 * rows, ofItsTime && rows == 7 ? 0L : 1L), ((int)some.Facts.Spans, some.CutTraces));
        Assert.All(OutlinesOf(some), static trace => Assert.Equal(OutlineLacks.WhatCameLater, trace.Lacks));
        AssertSays(life, spans[80..90], volume: false, calls: false, what: "some merged, and it goes on");
        var all = Merge(life);
        Assert.Equal((4 * rows, ofItsTime ? 0L : 1L), ((int)all.Facts.Spans, all.CutTraces));
        Assert.All(OutlinesOf(all), static trace => Assert.Equal(OutlineLacks.WhatCameLater, trace.Lacks));
        Assert.InRange(all.Pages.Length, rows == 7 ? 1 : 3, 4);
        AssertSays(life, volume: false, calls: false, what: "without an outline to go by");
        AssertSays(life, spans[80..90], volume: false, calls: false, what: "it goes on");
        Flush(life, spans[80..90]);
        Assert.Equal(1, life.Files[^1].CutTraces);
        AssertSays(life, volume: false, calls: false, what: "with an outline");
        Merge(life);
        Assert.Equal(1, life.Files[0].CutTraces);
        AssertSays(life, volume: false, calls: false, what: "in one file");
    }

    /// <summary>
    /// A file that is merged with a later one is as late as that one, and what it says of a trace is as old as it was. A file from
    /// between the two knows more of a trace that has gone on in it, or has more of it and does not know what: it could not be looked for.
    /// For the list, and for a flush that has read enough for calls.
    /// </summary>
    [Theory]
    [InlineData(3, false, false)]
    [InlineData(3, false, true)]
    [InlineData(40 * TraceJoin.MostPages, false, false)]
    [InlineData(40 * TraceJoin.MostPages, true, false)]
    [InlineData(40 * TraceJoin.MostPages, true, true)]
    public void What_a_file_from_between_says_of_a_trace_is_later_than_what_was_merged_with_a_later_file(int spans, bool withTheFirst, bool lost)
    {
        var life    = new Life();
        ulong next  = 1;
        var  others = new RandomSpans(3, more: false);
        long at     = Noon;
        Flush(life, Go(spans));
        Flush(life, Go(1));
        Flush(life, Go(2), fault: lost ? static () => new OutOfMemoryException() : null);
        Flush(life, others.Next(3, at, 5));
        var late = Merge(life, Small, withTheFirst ? [life.Files[0], life.Files[1], life.Files[3]] : [life.Files[1], life.Files[3]]);
        Assert.Equal(1, late.CutTraces);
        AssertSays(life, volume: false, calls: false, what: "merged");
        AssertSays(life, Go(1), volume: false, calls: false, what: "it goes on");
        Flush(life, Go(1));
        AssertSays(life, volume: false, calls: false, what: "it went on");

        SpanRecord[] Go(int more) => [.. Enumerable.Range(0, more).Select(_ => Span(Job, next, next++ == 1 ? 0UL : 1UL, "worker", at += Second / 100))];
    }

    /// <summary>
    /// The same of two merged files, each with an older outline than it is itself: the later of them has the later one, and the other is looked into for all that
    /// the outline does not know. Of two outlines the one that was made last is the trace's.
    /// </summary>
    [Fact]
    public void Of_two_outlines_the_one_that_was_made_last_is_taken()
    {
        var life   = new Life();
        var others = new RandomSpans(3);
        for (int f = 0; f < 5; f++)
            Flush(life, [.. others.Next(3, Noon + f * Second, 1), .. f < 3 ? [Span(Job, (ulong)f + 1, 0, "worker", Noon + f * Second)] : Array.Empty<SpanRecord>()]);
        var files = life.Files.ToArray();
        var older = Merge(life, Small, files[1], files[3]);
        var later = Merge(life, Small, files[2], files[4]);
        TraceOutline first = Assert.Single(OutlinesOf(older), static o => o.Id.Equals(Job)), last = Assert.Single(OutlinesOf(later), static o => o.Id.Equals(Job));
        Assert.Equal((2u, 3u), (first.SpanCount, last.SpanCount));
        Assert.True(first.Generation < last.Generation && last.Generation < older.Facts.Generation && older.Facts.Generation < later.Facts.Generation);
        AssertSays(life, volume: false, calls: false, what: "two merged files");
        SpanRecord[] next = [Span(Job, 9, 0, "worker", Noon + Minute)];
        AssertSays(life, next, volume: false, calls: false, what: "it goes on");
        Flush(life, next);
        AssertSays(life, volume: false, calls: false, what: "it went on");
    }

    /// <summary>
    /// An older file merged with a newer one has the older one's rows, and is the newer by when it was written: rows without an outline there do not
    /// mean that the outline behind lacks them.
    /// </summary>
    [Fact]
    public void A_file_with_others_between_its_parts_makes_no_trace_count_twice()
    {
        var life   = new Life();
        var random = new RandomSpans(8);
        var spans  = random.Next(30, Noon, 60);
        int part   = spans.Count / 5;
        for (int f = 0; f < 4; f++) Flush(life, [.. spans.GetRange(f * part, part), .. random.Next(3, Noon + f * Minute, 5)]);
        Merge(life, Small, life.Files[0], life.Files[3]);
        AssertSays(life);
        SpanRecord[] rest = [.. spans.GetRange(4 * part, spans.Count - 4 * part)];
        AssertSays(life, rest, what: "in no file");
        Flush(life, rest);
        AssertSays(life, what: "in a file");
    }
}
