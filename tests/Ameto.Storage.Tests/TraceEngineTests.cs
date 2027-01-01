using System.Collections.Concurrent;
using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;
using static Ameto.Storage.Tests.SpanQuestions;

namespace Ameto.Storage.Tests;

/// <summary>
/// The trace store as its callers have it, whatever it goes through: spans come in batches, the hot
/// tier is written out, a flush fails, files are merged, the server stops, or is killed, and starts
/// again, and reads fall in between. Every read must give what a walk over all the spans gives
/// (<see cref="SpanTruth"/>), at every moment and in every state.
/// </summary>
public sealed class TraceEngineTests(ITestOutputHelper log) : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ameto-trace-engine-" + Guid.NewGuid().ToString("N"))).FullName;
    private readonly List<TraceStorageEngine> _open = [];

    public void Dispose()
    {
        foreach (var engine in _open) engine.Dispose();
        TestDataDirectory.Delete(_root);
    }

    private string NewDirectory() => Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;

    /// <summary>The end of the hour after <see cref="RandomSpans.Noon"/>, or of the second day after it: the files of a day that is over are merged by another rule.</summary>
    private static ManualTimeProvider Clock(bool dayIsOver)
    {
        var clock = new ManualTimeProvider();
        clock.Advance(At(RandomSpans.Noon) - clock.GetUtcNow() + (dayIsOver ? TimeSpan.FromDays(2) : TimeSpan.FromHours(1)));
        return clock;
    }

    private TraceStorageEngine Start(string directory, TimeProvider clock, PageSize size)
    {
        var engine = new TraceStorageEngine(directory, NullLogger<TraceStorageEngine>.Instance, null, null, null, clock);
        _open.Add(engine);
        engine.StoreForTest.PageSize = size;
        engine.LoadColdSegments();
        return engine;
    }

    /// <summary>What is on the disk at this moment, as a start after a kill finds it.</summary>
    private string CopyOf(string directory)
    {
        string copy = NewDirectory();
        SpanLogFiles.Copy(directory, copy);
        return copy;
    }

    private static SpanIngestItem Item(SpanRecord s) => new()
    {
        TraceId = s.TraceId, SpanId = s.SpanId, ParentSpanId = s.ParentSpanId, StartTimeUnixNano = s.StartTimeUnixNano, DurationNanos = s.DurationNanos, Name = s.Name,
        ServiceName = s.ServiceName, Kind = s.Kind, Status = s.Status, HttpStatusCode = s.HttpStatusCode, AttributesBytes = s.AttributesBytes.ToArray(),
        MoreBytes = s.MoreBytes.ToArray(),
    };

    private static DateTimeOffset At(long nano) =>
        nano == long.MinValue ? DateTimeOffset.MinValue : nano == long.MaxValue ? DateTimeOffset.MaxValue : DateTimeOffset.UnixEpoch.AddTicks(nano / 100);

    // ── Whatever it goes through ────────────────────────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void Whatever_the_store_goes_through_its_reads_give_what_its_spans_do(int seed)
    {
        var rng       = new Random(seed);
        var clock     = Clock(dayIsOver: seed % 2 == 0);
        var size      = new PageSize(rng.Next(5, 60), rng.Next(1, 5) * 2000);
        var spans     = new RandomSpans(seed).Next(150, RandomSpans.Noon, rng.Next(60, 900));
        string dir    = NewDirectory();
        var engine    = Start(dir, clock, size);
        int sent      = 0, merges = 0, left = 25;
        var gone      = new SortedDictionary<string, int>();
        while (sent < spans.Count || left-- > 0)
        {
            string step = rng.Next(12) switch
            {
                <= 4 when sent < spans.Count => "sent",
                5 or 6 => "flushed",
                7      => "a flush that failed",
                8      => "a read while a flush is under way",
                9      => "a read while files are merged",
                10     => "a stop",
                11     => "a kill",
                _      => "merged",
            };
            gone[step] = gone.GetValueOrDefault(step) + 1;
            string when = $"seed {seed}, after {sent} spans, {step}";
            Exception? within = null;
            switch (step)
            {
                case "sent":
                    int count = Math.Min(rng.Next(1, 200), spans.Count - sent);
                    Assert.Equal(count, engine.WriteSpans([.. spans.GetRange(sent, count).Select(Item)]));
                    sent += count;
                    break;
                case "flushed":
                    engine.FlushHotTier();
                    Assert.Empty(engine.HotSpansForTest);
                    break;
                case "a flush that failed":
                    if (rng.Next(2) == 0) engine._beforeSegmentWrite = static () => throw new IOException("no room");
                    else engine.StoreForTest.ChangingForTest = static () => throw new IOException("not listed");
                    engine.FlushHotTier();
                    engine._beforeSegmentWrite = null;
                    engine.StoreForTest.ChangingForTest = null;
                    break;
                case "a read while a flush is under way":
                    engine._beforeSegmentWrite = () => within = Record.Exception(() =>
                    {
                        // What comes meanwhile is in a tier of its own.
                        int more = Math.Min(rng.Next(60), spans.Count - sent);
                        engine.WriteSpans([.. spans.GetRange(sent, more).Select(Item)]);
                        sent += more;
                        AssertAnswers(engine, spans.GetRange(0, sent), rng, when);
                    });
                    engine.FlushHotTier();
                    engine._beforeSegmentWrite = null;
                    break;
                case "a read while files are merged":
                    engine.StoreForTest.MergedForTest = () => within ??= Record.Exception(() => AssertAnswers(engine, spans.GetRange(0, sent), rng, when));
                    merges += engine.CompactSmallSegments();
                    engine.StoreForTest.MergedForTest = null;
                    break;
                case "merged":
                    merges += engine.CompactSmallSegments();
                    break;
                case "a stop":
                    engine.Dispose();
                    engine = Start(dir, clock, size);
                    Assert.Empty(engine.HotSpansForTest);
                    break;
                case "a kill":
                    string copy = "";
                    switch (rng.Next(3))
                    {
                        case 0:
                            engine._beforeSegmentWrite = () => copy = CopyOf(dir);
                            engine.FlushHotTier();
                            break;
                        case 1:
                            engine.StoreForTest.MergedForTest = () => copy = CopyOf(dir);
                            merges += engine.CompactSmallSegments();
                            break;
                    }
                    if (copy == "") copy = CopyOf(dir);
                    engine._beforeSegmentWrite = null;
                    engine.Dispose();
                    engine = Start(dir = copy, clock, size);
                    break;
            }
            Assert.True(within is null, $"{when}: {within}");
            AssertAnswers(engine, spans.GetRange(0, sent), rng, when);
        }
        // Its day over, all of it comes together.
        engine.FlushHotTier();
        clock.Advance(TimeSpan.FromDays(2));
        int files = engine.ColdSegmentCountForTest;
        merges += engine.CompactSmallSegments();
        AssertAnswers(engine, spans, rng, $"seed {seed}, at the end");
        log.WriteLine($"{spans.Count} spans; {string.Join(", ", gone.Select(static g => $"{g.Key} {g.Value}"))}; merges {merges}; {files} files at the end, then {engine.ColdSegmentCountForTest}");
        Assert.True(merges > 0);
    }

    /// <summary>
    /// Spans that come late, of requests that lie in hundreds of pages. Of each page something has to be read before
    /// anybody can say what the whole of a request is; and none may go from the list, or lose its root, for their being many.
    /// </summary>
    [Fact]
    public void Late_spans_of_requests_in_hundreds_of_pages_leave_every_request_whole()
    {
        var rng    = new Random(9);
        var engine = Start(NewDirectory(), Clock(dayIsOver: false), new PageSize(8, 8000));
        // Each on a page of its own, so without events: of one that is on two the file has an outline, and for its calls alone so many pages are not read.
        var spans  = new RandomSpans(9, more: false).Next(1000, RandomSpans.Noon, 900).GroupBy(static s => s.TraceId).Where(static t => t.Count() < 8).SelectMany(static t => t).ToList();
        Assert.Equal(spans.Count, engine.WriteSpans([.. spans.Select(Item)]));
        engine.FlushHotTier();
        Assert.True(Assert.Single(engine.ColdSegmentsForTest).Pages.Length > 2 * TraceJoin.MostPages);

        var late = spans.GroupBy(static s => s.TraceId).Select(static t => new SpanRecord
        {
            TraceId = t.Key, SpanId = new SpanId(7_000), ParentSpanId = t.First().SpanId, StartTimeUnixNano = t.Max(static s => s.StartTimeUnixNano) + 5_000_000_000L,
            DurationNanos = 1_000_000, Name = "late", ServiceName = "late", AttributesBytes = new byte[] { 0x80 },
        }).ToList();
        Assert.Equal(late.Count, engine.WriteSpans([.. late.Select(Item)]));
        spans.AddRange(late);
        for (int i = 0; i < 10; i++) AssertAnswers(engine, spans, rng, "in memory");
        engine.FlushHotTier();
        Assert.Equal(late.Count, engine.ColdSegmentsForTest.Sum(static f => f.CutTraces));
        for (int i = 0; i < 10; i++) AssertAnswers(engine, spans, rng, "in a file");
    }

    /// <summary>Asks every read once and holds what it says against a walk over <paramref name="sent"/>.</summary>
    private static void AssertAnswers(TraceStorageEngine engine, List<SpanRecord> sent, Random rng, string when)
    {
        SpanRecord[] hot = [], flushing = [];
        engine._viewTakenForTest = (f, h, _) => (flushing, hot) = (f, h);
        Assert.Equal((QueryAvailability.Available, 0, null), (engine.Availability, engine.UnreadableFileCountForTest, engine.NextRetryIn));
        var stats = engine.GetStoreStats();
        Assert.Equal((sent.Count, hot.Length + flushing.Length), (stats.Spans, stats.HotSpans));
        if (sent.Count == 0) return;

        var truth    = new SpanTruth(sent);
        var distinct = sent.DistinctBy(static s => (s.TraceId, s.SpanId)).ToList();

        // The newest spans a filter selects.
        var (from, to) = Window(rng, sent);
        var scan  = new SpanScan
        {
            FromNano = from, ToNano = to, Predicate = Filter(rng, rng.Next(4)),
            Limit = new[] { 1, 7, 40, 100_000 }[rng.Next(4)], Budget = rng.Next(3) == 0 ? rng.Next(1, 300) : 100_000,
        };
        var floor = new SpanScanFloor();
        var kept  = engine.ScanSpansAsync(scan, floor).ToBlockingEnumerable().ToList();
        AssertScan(distinct, scan, kept, floor, $"{when}: {scan.Predicate} from {from} to {to}, limit {scan.Limit}, budget {scan.Budget}");
        Assert.Equal((null, null), (floor.RetryAboveNano, floor.UnreadableAboveNano));

        AssertSearch(engine, distinct, rng, when);

        // Traces by their ids, one at a time and many at once.
        var ids = distinct.Select(static s => s.TraceId).Distinct().Where(_ => rng.Next(4) == 0).Append(new TraceId(7, 7)).ToList();
        foreach (var id in ids.TakeLast(4))
        {
            var report = new TraceReadReport();
            int most   = rng.Next(2) == 0 ? 100_000 : rng.Next(1, 12);
            var came   = engine.GetTraceAsync(id, report, most).ToBlockingEnumerable().ToList();
            var all    = distinct.Where(s => s.TraceId.Equals(id)).OrderBy(static s => s.StartTimeUnixNano).ThenByDescending(static s => s.DurationNanos).ThenBy(static s => s.SpanId.RawValue).ToList();
            Assert.Equal(all.Take(most).Select(static s => Text(s)), came.Select(static s => Text(s)));
            Assert.Equal(all.Count > most ? TraceReadGaps.Limit : TraceReadGaps.None, report.Gaps);
        }
        (from, to) = Window(rng, sent);
        var filter    = Filter(rng, rng.Next(3));
        var evaluator = new SpanPredicateEvaluator(filter);
        var many      = new TraceReadReport();
        var batch     = engine.ReadTracesAsync(new TraceRead { TraceIds = ids, FromNano = from, ToNano = to, Predicate = filter, WithAttributes = true }, many).ToBlockingEnumerable().ToList();
        Assert.Equal(Texts(distinct.Where(s => ids.Contains(s.TraceId) && s.StartTimeUnixNano >= from && s.StartTimeUnixNano <= to && evaluator.Evaluate(s) == true)), Texts(batch));
        Assert.Equal(TraceReadGaps.None, many.Gaps);

        // The list of traces.
        var ask = Ask(rng, sent, Millisecond);
        AssertPage(truth.Rows(), ask, engine.GetTraceListAsync(At(ask.From), At(ask.To), ask.Service, ask.Name, ask.Status, ask.Shortest, ask.Longest, ask.Limit, ask.Http).Result);
        Assert.Equal(new TraceCount(Asked(truth.Rows(), ask).Count), engine.CountTracesAsync(FilterOf(ask), At(ask.From), At(ask.To)).Result);

        // A window in figures.
        (from, to) = Window(rng, sent, Millisecond);
        var figures = engine.GetWindowStatsAsync(At(from), At(to)).Result;
        Assert.Equal((from, to, 0L, false), (figures.CoveredFromNano, figures.CoveredToNano, figures.OutsideAtMost, figures.Unreadable));
        Assert.Equal(truth.Statistics(from, to), SpanTruth.Lines(figures.Services));
        Assert.Equal(truth.Graph(from, to), SpanTruth.Lines(engine.GetServiceGraphAsync(At(from), At(to)).Result));

        // Traces over time. One that lies in files is known by its ten seconds, and is said to be in the middle of them.
        if (from == long.MinValue) (from, to) = (RandomSpans.Noon - 3_600_000_000_000L, RandomSpans.Noon + 7_200_000_000_000L);
        int columns   = rng.Next(1, 200);
        var volume    = engine.GetTraceVolumeAsync(At(from), At(to), columns).Result;
        var unflushed = hot.Concat(flushing).Select(static s => s.TraceId).ToHashSet();
        var traces    = sent.GroupBy(static s => s.TraceId).Select(t => (
            At:     unflushed.Contains(t.Key) ? SpanTruth.RowStart(t) : TraceGrid.CellOf(SpanTruth.RowStart(t)) * TraceGrid.CellNanos + TraceGrid.CellNanos / 2,
            Failed: t.Any(static s => s.Status == SpanStatusCode.Error))).Where(t => t.At >= from && t.At <= to).ToList();
        var expected  = new double[columns];
        foreach (var (at, _) in traces) expected[Math.Min(columns - 1, (int)((decimal)(at - from) * columns / Math.Max(1, to - from)))]++;
        Assert.Equal((traces.Count, traces.Count(static t => t.Failed)), (volume.TotalTraces, volume.ErrorTraces));
        Assert.Equal(expected, volume.TotalSparkline);
        engine._viewTakenForTest = null;
    }

    /// <summary>The older way to ask for spans, whose conditions are arguments: as many as it is allowed, the newest, and the floor under them.</summary>
    private static void AssertSearch(TraceStorageEngine engine, List<SpanRecord> distinct, Random rng, string when)
    {
        var (from, to)  = Window(rng, distinct, Millisecond);
        string? service = rng.Next(3) == 0 ? "PAYMENTS" : null, name = rng.Next(3) == 0 ? "OrDeRs" : null;
        SpanStatusCode? status = rng.Next(4) == 0 ? SpanStatusCode.Error : null;
        long?  shortest = rng.Next(4) == 0 ? rng.NextInt64(2_000_000_000L) : null, longest = rng.Next(4) == 0 ? rng.NextInt64(3_000_000_000L) : null;
        short? http     = rng.Next(6) == 0 ? (short)500 : null;
        bool   roots    = rng.Next(4) == 0;
        int    limit    = new[] { 1, 10, 200, 100_000 }[rng.Next(4)];
        var    floor    = new SpanScanFloor();
        var    came     = engine.SearchSpansAsync(At(from), At(to), service, name, status, shortest, longest, http, limit, null, roots, floor).ToBlockingEnumerable().ToList();
        var    selected = distinct.Where(s => s.StartTimeUnixNano >= from && s.StartTimeUnixNano <= to
                                           && (service is null || s.ServiceName.Equals(service, StringComparison.OrdinalIgnoreCase)) && (name is null || s.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
                                           && (status is null || s.Status == status) && (shortest is null || s.DurationNanos >= shortest) && (longest is null || s.DurationNanos <= longest)
                                           && (http is null || s.HttpStatusCode == http) && (!roots || s.ParentSpanId.IsEmpty))
                                  .OrderByDescending(static s => s.StartTimeUnixNano).ToList();
        string what = $"{when}: {selected.Count} spans, limit {limit}";
        Assert.Equal(selected.Take(limit).Select(static s => s.StartTimeUnixNano), came.Select(static s => s.StartTimeUnixNano));
        Assert.True(!came.Select(static s => Text(s, false)).Except(selected.Select(static s => Text(s, false))).Any(), what);
        Assert.True(floor.Truncated || selected.Count <= limit, what);
        // As many as were asked for, and no word of how much of the window that is: the walk ends where it has them.
        if (floor.Truncated) Assert.True(came.Count == limit && floor.FloorNano <= came[^1].StartTimeUnixNano && selected.Count(s => s.StartTimeUnixNano > floor.FloorNano) <= limit, what);
    }

    // ── From one page to the next ─────────────────────────────────────────

    /// <summary>
    /// The list is asked for page after page, each below the one before it, and meanwhile the store is written out, merged, stopped and started, and
    /// newer spans come. No trace comes twice for it, none is left out, and each is whole.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Pages_of_the_list_go_on_whatever_happens_between_them(int seed)
    {
        const long Minute = 60_000_000_000L;
        var rng     = new Random(seed);
        var clock   = Clock(dayIsOver: seed == 3);
        var size    = new PageSize(20, 8000);
        string dir  = NewDirectory();
        var engine  = Start(dir, clock, size);
        var spans   = new RandomSpans(seed).Next(400, RandomSpans.Noon, 600);
        var later   = new RandomSpans(seed + 100).Next(200, RandomSpans.Noon + 30 * Minute, 60);
        for (int sent = 0; sent < spans.Count;)
        {
            int count = Math.Min(rng.Next(100, 500), spans.Count - sent);
            Assert.Equal(count, engine.WriteSpans([.. spans.GetRange(sent, count).Select(Item)]));
            sent += count;
            if (sent < spans.Count * 3 / 4) engine.FlushHotTier();                    // the rest is in memory when the first page is asked for
        }
        Assert.True(engine.ColdSegmentCountForTest > 1 && engine.HotSpansForTest.Count > 300);

        var came  = new List<string>();
        var known = new HashSet<TraceId>();
        var gone  = new SortedDictionary<string, int>();
        long to   = RandomSpans.Noon + 25 * Minute;
        for (int pages = 1; ; pages++)
        {
            Assert.True(pages < 400);
            var page = engine.GetTraceListAsync(DateTimeOffset.MinValue, At(to), null, null, null, null, null, limit: rng.Next(5, 40)).Result;
            Assert.False(page.Unreadable);
            came.AddRange(page.Rows.Where(row => known.Add(row.TraceId)).Select(SpanTruth.Line));
            if (!page.Capped) break;
            to = page.ScanFloorNano;

            string between = rng.Next(6) switch { 0 or 1 => "written out", 2 => "merged", 3 => "stopped and started", _ => "newer spans" };
            gone[between] = gone.GetValueOrDefault(between) + 1;
            switch (between)
            {
                case "written out":
                    engine.FlushHotTier();
                    break;
                case "merged":
                    engine.CompactSmallSegments();
                    break;
                case "stopped and started":
                    engine.Dispose();
                    engine = Start(dir, clock, size);
                    break;
                case "newer spans":
                    int more = Math.Min(rng.Next(50, 200), later.Count);
                    Assert.Equal(more, engine.WriteSpans([.. later.GetRange(0, more).Select(Item)]));
                    later.RemoveRange(0, more);
                    break;
            }
        }
        log.WriteLine($"{came.Count} traces; between the pages {string.Join(", ", gone.Select(static g => $"{g.Key} {g.Value}"))}");
        Assert.Equal(new SpanTruth(spans).Rows().Select(static r => r.Line), came);
        Assert.Equal(4, gone.Count);
    }

    // ── A caller who goes ─────────────────────────────────────────────────

    /// <summary>One read of each kind, of all there is.</summary>
    private static async Task ReadAll(TraceStorageEngine engine, string what, TraceId[] traces, Action given, CancellationToken ct)
    {
        DateTimeOffset from = DateTimeOffset.MinValue, to = DateTimeOffset.MaxValue;
        IAsyncEnumerable<SpanRecord> spans;
        switch (what)
        {
            case "list":                       await engine.GetTraceListAsync(from, to, null, null, null, null, null, 1000, ct: ct); return;
            case "count":                      await engine.CountTracesAsync(default, from, to, ct: ct); return;
            case "volume":                     await engine.GetTraceVolumeAsync(from, to, 10, ct); return;
            case "statistics":                 await engine.GetWindowStatsAsync(from, to, ct); return;
            case "statistics, the older way":  await engine.GetAggregateStatsAsync(from, to, ct); return;
            case "map":                        await engine.GetServiceGraphAsync(from, to, ct); return;
            case "a trace" or "a trace nobody has":
                spans = engine.GetTraceAsync(traces[0], new TraceReadReport(), 100_000, ct);
                break;
            case "many traces":
                spans = engine.ReadTracesAsync(new TraceRead { TraceIds = traces, FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = TruePredicate.Instance }, new TraceReadReport(), ct);
                break;
            case "a scan":
                spans = engine.ScanSpansAsync(new SpanScan { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = TruePredicate.Instance, Limit = 100_000 }, new SpanScanFloor(), ct);
                break;
            case "a search":
                spans = engine.SearchSpansAsync(limit: 100_000, ct: ct);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(what), what, null);
        }
        await foreach (var _ in spans) given();
    }

    /// <summary>
    /// Nobody waits for the answer any more, and the read ends where it is. When its caller has gone before it begins it reads nothing, and a figure is
    /// not begun; whichever read of a file it is that they go at, it is the last one (of files as small as these: a step may be a few reads of one file).
    /// Nothing stays held after it.
    /// </summary>
    /// <param name="goOn">Some of the traces go on in spans that no file has yet, and the files are looked through for them before anything else.</param>
    [Theory]
    [InlineData("list")]
    [InlineData("list", true)]
    [InlineData("count")]
    [InlineData("count", true)]
    [InlineData("volume")]
    [InlineData("volume", true)]
    [InlineData("statistics")]
    [InlineData("statistics, the older way")]
    [InlineData("map")]
    [InlineData("map", true)]
    [InlineData("a trace")]
    [InlineData("a trace nobody has")]
    [InlineData("many traces")]
    [InlineData("a scan")]
    [InlineData("a search")]
    public async Task A_read_whose_caller_has_gone_ends_where_it_is(string what, bool goOn = false)
    {
        const long Second = 1_000_000_000L, Hour = 3600 * Second;
        var engine = Start(NewDirectory(), Clock(dayIsOver: false), new PageSize(8, 8000));
        for (int file = 0; file < 4; file++)
        {
            Assert.Equal(40, engine.WriteSpans([.. Enumerable.Range(0, 40).Select(i => One(file * 40 + i, span: 1, parent: 0, RandomSpans.Noon - file * Hour + i * Second, "s"))]));
            engine.FlushHotTier();
        }
        if (goOn) Assert.Equal(4, engine.WriteSpans([.. Enumerable.Range(0, 4).Select(file => One(file * 40, span: 2, parent: 1, RandomSpans.Noon + 60 * Second, "t"))]));
        // Those of the newest file, which is asked first; or one the directories have to be looked at for, and in vain.
        TraceId[] traces = [.. Enumerable.Range(0, 40).Select(static i => new TraceId(9, (ulong)i))];
        if (what == "a trace nobody has") traces = [Enumerable.Range(0, 1000).Select(static i => new TraceId(8, (ulong)i)).MaxBy(TraceDirectory.HashOf)];

        using var before = new CancellationTokenSource();
        before.Cancel();
        var read = new List<long>();
        int begun = 0;
        Action whenRead = static () => { };
        engine._aggregatePassForTest = _ => begun++;
        foreach (var file in engine.ColdSegmentsForTest)
            file.ReadingForTest = at =>
            {
                read.Add(at);
                whenRead();
            };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAll(engine, what, traces, static () => { }, before.Token));
        Assert.Equal((0, 0), (begun, read.Count));

        // What is found of traces that go on is remembered once it is found, so the second time there are the reads after that.
        for (int time = 0; time < (goOn ? 2 : 1); time++)
        {
            int goesAt = 0;
            for (bool isThere = true; isThere; )
            {
                using var gone = new CancellationTokenSource();
                read.Clear();
                goesAt++;
                whenRead = () => { if (read.Count == goesAt) gone.Cancel(); };
                var fault = await Record.ExceptionAsync(() => ReadAll(engine, what, traces, static () => { }, gone.Token));
                Assert.True(fault is null or OperationCanceledException, fault?.ToString());
                Assert.Equal(0, engine.ActiveReadersForTest);
                isThere = gone.IsCancellationRequested;                                  // or there are fewer reads than that
                if (isThere) Assert.Equal(goesAt, read.Count);
            }
            Assert.True(goesAt > 4);
        }

        AssertNobodyHoldsAFile(engine, files: 4);

        SpanIngestItem One(int trace, ulong span, ulong parent, long start, string service) => new()
        {
            TraceId = new TraceId(9, (ulong)trace), SpanId = new SpanId(span), ParentSpanId = new SpanId(parent), StartTimeUnixNano = start, DurationNanos = 1, Name = "n", ServiceName = service, AttributesBytes = [],
        };
    }

    /// <summary>However a read ends, it lets go of the files: once the engine is closed nobody can take hold of them any more.</summary>
    private static void AssertNobodyHoldsAFile(TraceStorageEngine engine, int files)
    {
        SpanSegment[] all = [.. engine.ColdSegmentsForTest];
        Assert.Equal(files, all.Length);
        engine.Dispose();
        Assert.All(all, static file => Assert.False(file.TryHold(), "somebody still holds the file"));
    }

    /// <summary>What is read is handed over span by span, and a caller who goes meanwhile is not given the rest.</summary>
    [Theory]
    [InlineData("a trace")]
    [InlineData("a scan")]
    [InlineData("a search")]
    public async Task A_caller_who_goes_is_not_given_the_rest(string what)
    {
        const int Spans = 1000;
        var engine = Start(NewDirectory(), Clock(dayIsOver: false), new PageSize(100, 8000));
        var trace  = new TraceId(9, 9);
        Assert.Equal(Spans, engine.WriteSpans([.. Enumerable.Range(1, Spans).Select(i => new SpanIngestItem
        {
            TraceId = trace, SpanId = new SpanId((ulong)i), StartTimeUnixNano = RandomSpans.Noon + i, DurationNanos = 1, Name = "n", ServiceName = "s", AttributesBytes = [],
        })]));
        using var gone = new CancellationTokenSource();
        int given = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAll(engine, what, [trace], () =>
        {
            if (++given == 10) gone.Cancel();
        }, gone.Token));
        Assert.InRange(given, 10, TraceStorageEngine.CancelStride);

        given = 0;
        await ReadAll(engine, what, [trace], () => given++, CancellationToken.None);
        Assert.Equal(Spans, given);
    }

    /// <summary>A filter may take its time over a span. Of those in memory none is asked about for a caller who has gone.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_more_spans_in_memory_are_asked_about_for_a_caller_who_has_gone(bool byTheirTraces)
    {
        const int Spans = 1000;
        var engine = Start(NewDirectory(), Clock(dayIsOver: false), new PageSize(100, 8000));
        TraceId[] traces = [new(9, 1), new(9, 2)];
        Assert.Equal(1, engine.WriteSpans([Of(0)]));
        engine.FlushHotTier();
        Assert.Equal(Spans, engine.WriteSpans([.. Enumerable.Range(1, Spans).Select(Of)]));
        using var gone = new CancellationTokenSource();
        int asked  = 0;
        var filter = new Watched(() => { if (++asked == 10) gone.Cancel(); });
        var spans  = byTheirTraces
            ? engine.ReadTracesAsync(new TraceRead { TraceIds = traces, FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = filter }, new TraceReadReport(), gone.Token)
            : engine.ScanSpansAsync(new SpanScan { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = filter, Limit = 100_000 }, new SpanScanFloor(), gone.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await foreach (var _ in spans) { } });
        Assert.Equal(10, asked);
        AssertNobodyHoldsAFile(engine, files: 1);

        SpanIngestItem Of(int i) => new()
        {
            TraceId = traces[i % 2], SpanId = new SpanId((ulong)i + 1), StartTimeUnixNano = RandomSpans.Noon + i, DurationNanos = 1, Name = "n", ServiceName = "s", AttributesBytes = [],
        };
    }

    /// <summary>Selects every span, and says when it is asked about one.</summary>
    private sealed class Watched(Action asked) : SpanPredicate
    {
        public override bool? Evaluate(SpanRecord span)
        {
            asked();
            return true;
        }
    }

    // ── All at once ──────────────────────────────────────────────────────

    // What the store showed the read under way on this thread.
    [ThreadStatic] private static (SpanRecord[] Flushing, SpanRecord[] Hot, SpanSegment[] Files) t_view;

    /// <summary>
    /// Readers while spans come, the hot tier is written out, every third time in vain, and files are
    /// merged. Each view must be ALL the spans that had come at one moment, each in one place; and what a
    /// read answers must be the truth of those spans, not of a moment before or after.
    /// </summary>
    [Fact]
    public void Reads_that_race_everything_else_have_each_span_of_their_moment_once()
    {
        const int Readers = 3, LeastReads = 30;
        var spans  = new RandomSpans(77).Next(900, RandomSpans.Noon, 600);
        var clock  = Clock(dayIsOver: false);
        var engine = Start(NewDirectory(), clock, new PageSize(40, 8000));
        engine._viewTakenForTest = static (flushing, hot, files) => t_view = (flushing, hot, files);

        var failures = new ConcurrentQueue<string>();
        int written = 0, done = 0, merges = 0, flushes = 0;
        var reads   = new int[Readers];
        var states  = new int[2];

        var threads = Enumerable.Range(0, Readers).Select(r => Guarded($"reader {r}", () =>
        {
            var rng = new Random(500 + r);
            while (Volatile.Read(ref done) == 0 || reads[r] < LeastReads)
            {
                int before = Volatile.Read(ref written);
                if (before == 0) { Thread.Yield(); continue; }
                Read(engine, spans, before, rng, () => Volatile.Read(ref written), states);
                reads[r]++;
            }
        })).ToList();
        threads.Add(Guarded("flushes", () =>
        {
            for (int n = 1; Volatile.Read(ref done) == 0; n++)
            {
                engine._beforeSegmentWrite = n % 3 == 0 ? static () => throw new IOException("no room") : static () => Thread.Sleep(2);
                engine.FlushHotTier();
                flushes++;
                Thread.Sleep(3);
            }
            engine._beforeSegmentWrite = null;
        }));
        threads.Add(Guarded("merges", () =>
        {
            while (Volatile.Read(ref done) == 0)
            {
                merges += engine.CompactSmallSegments();
                engine.RetryColdSegments();
                Thread.Sleep(5);
            }
        }));
        threads.ForEach(static t => t.Start());
        for (int i = 0; i < spans.Count;)
        {
            int count = Math.Min(40, spans.Count - i);
            Assert.Equal(count, engine.WriteSpans([.. spans.GetRange(i, count).Select(Item)]));
            Volatile.Write(ref written, i += count);
            Thread.Sleep(2);
        }
        Volatile.Write(ref done, 1);
        foreach (var thread in threads) Assert.True(thread.Join(HangGuard), $"{thread.Name} does not end");

        log.WriteLine($"{spans.Count} spans, {flushes} flushes, {merges} merges, {engine.ColdSegmentCountForTest} files; reads {string.Join(" + ", reads)}, {states[0]} during a flush, {states[1]} of files");
        Assert.True(failures.IsEmpty, string.Join(Environment.NewLine, failures.Take(5)));
        Assert.True(merges > 0 && states[0] > 0 && states[1] > 0);

        Thread Guarded(string name, Action body) => new(() =>
        {
            try { body(); }
            catch (Exception ex) { failures.Enqueue($"{name}: {ex}"); }
        }) { IsBackground = true, Name = name };
    }

    /// <summary>
    /// A flush takes spans out of memory and lists their file in one hold of the lock, and a read looks at both in one. However close
    /// readers are behind each other, none sees a span that moves in both places, or in neither.
    /// </summary>
    [Fact]
    public void A_span_that_moves_into_a_file_is_counted_once()
    {
        const int Spans = 200;
        var engine = Start(NewDirectory(), Clock(dayIsOver: false), new PageSize(40, 8000));
        var wrong  = new ConcurrentQueue<string>();
        int there  = 0, done = 0, reads = 0;
        var readers = Enumerable.Range(0, Math.Clamp(Environment.ProcessorCount - 2, 2, 12)).Select(_ => new Thread(() =>
        {
            while (Volatile.Read(ref done) == 0)
            {
                int last = Volatile.Read(ref there);
                if (last == 0) continue;
                var  at    = At(RandomSpans.Noon + last * 1_000_000_000L);          // of this span alone: so of no other file
                long count = engine.GetWindowStatsAsync(at, at).Result.Services.Sum(static s => s.SpanCount);
                if (count != 1) wrong.Enqueue($"span {last}: {count}");
                Interlocked.Increment(ref reads);
            }
        }) { IsBackground = true }).ToList();
        readers.ForEach(static r => r.Start());
        for (int i = 1; i <= Spans; i++)
        {
            Assert.True(engine.WriteSpan(new SpanIngestItem
            {
                TraceId = new TraceId(9, (ulong)i), SpanId = new SpanId(1), StartTimeUnixNano = RandomSpans.Noon + i * 1_000_000_000L, DurationNanos = 1, Name = "n", ServiceName = "s", AttributesBytes = [],
            }));
            Volatile.Write(ref there, i);
            engine.FlushHotTier();
        }
        Volatile.Write(ref done, 1);
        foreach (var reader in readers) Assert.True(reader.Join(HangGuard));
        log.WriteLine($"{reads} reads during {Spans} flushes");
        Assert.True(wrong.IsEmpty, string.Join(", ", wrong.Take(5)));
        Assert.Equal(Spans, engine.ColdSegmentCountForTest);
    }

    private static void Read(TraceStorageEngine engine, List<SpanRecord> spans, int before, Random rng, Func<int> written, int[] states)
    {
        int kind = rng.Next(4);
        if (kind == 3)
        {
            // A trace by its id: all of it there was when it was asked for, and nothing nobody sent.
            var id   = spans[rng.Next(before)].TraceId;
            var came = engine.GetTraceAsync(id).ToBlockingEnumerable().Select(static s => Text(s)).ToList();
            int after = Math.Min(spans.Count, written() + 40);               // a batch is there before it is counted
            Assert.Equal(came.Count, came.Distinct().Count());
            Assert.Empty(spans.Take(before).Where(s => s.TraceId.Equals(id)).Select(static s => Text(s)).Except(came));
            Assert.Empty(came.Except(spans.Take(after).Where(s => s.TraceId.Equals(id)).Select(static s => Text(s))));
            return;
        }

        t_view   = default;
        var ask  = Ask(rng, spans.GetRange(0, before), Millisecond);
        var scan = new SpanScan { FromNano = ask.From, ToNano = ask.To, Predicate = Filter(rng, 1), Limit = ask.Limit };
        var floor = new SpanScanFloor();
        object answer = kind switch
        {
            0 => engine.ScanSpansAsync(scan, floor).ToBlockingEnumerable().ToList(),
            1 => engine.GetTraceListAsync(At(ask.From), At(ask.To), ask.Service, ask.Name, ask.Status, ask.Shortest, ask.Longest, ask.Limit, ask.Http).Result,
            _ => engine.GetWindowStatsAsync(At(ask.From), At(ask.To)).Result,
        };

        var (flushing, hot, files) = t_view;
        if (files is null)
        {
            // A filter no span can pass is answered without a look at the store.
            Assert.Empty((List<SpanRecord>)answer);
            Assert.DoesNotContain(spans, s => new SpanPredicateEvaluator(scan.Predicate).Evaluate(s) == true);
            return;
        }
        long inFiles = files.Sum(static f => f.Facts.Spans);
        int  count   = (int)inFiles + flushing.Length + hot.Length;
        Assert.InRange(count, before, spans.Count);
        var moment = spans.GetRange(0, count);
        Assert.Equal(moment.TakeLast(hot.Length).Select(static s => (s.TraceId, s.SpanId)), hot.Select(static s => (s.TraceId, s.SpanId)));
        Assert.Equal(moment.SkipLast(hot.Length).TakeLast(flushing.Length).Select(static s => (s.TraceId, s.SpanId)), flushing.Select(static s => (s.TraceId, s.SpanId)));
        if (flushing.Length > 0) Interlocked.Increment(ref states[0]);
        if (files.Length > 0) Interlocked.Increment(ref states[1]);

        switch (answer)
        {
            case List<SpanRecord> kept:    AssertScan(moment.DistinctBy(static s => (s.TraceId, s.SpanId)), scan, kept, floor, $"{scan.Predicate}, limit {scan.Limit}, {count} spans"); break;
            case TraceListPage page:       AssertPage(new SpanTruth(moment).Rows(), ask, page); break;
            case TraceStatsRead statistic: Assert.Equal(new SpanTruth(moment).Statistics(ask.From, ask.To), SpanTruth.Lines(statistic.Services)); break;
        }
    }
}
