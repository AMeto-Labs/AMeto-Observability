using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// WHAT A PAGE OVER THE UNFLUSHED SPANS READS, AND WHAT IT COSTS (#94, #122, #127). That its answers are
/// right in every state of the store is <see cref="TraceEngineTests"/>' to say; here, that the scan goes by the
/// start index down from the newest span and no further than it is asked for, whatever order spans arrive in;
/// that no page holds the lock its writers wait for; and that a page pays for what it returns.
/// </summary>
public sealed class TraceHotTierWindowTests : IDisposable
{
    private static readonly DateTimeOffset Base = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset From = Base.AddMinutes(-1);
    private static readonly DateTimeOffset To   = Base.AddMinutes(10);
    private static readonly TimeSpan HangGuard  = TimeSpan.FromSeconds(30);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-hotwin-" + Guid.NewGuid().ToString("N"));
    private readonly List<TraceStorageEngine> _engines = [];
    private readonly Xunit.Abstractions.ITestOutputHelper _out;

    public TraceHotTierWindowTests(Xunit.Abstractions.ITestOutputHelper output) => _out = output;

    public void Dispose()
    {
        foreach (var engine in _engines) engine.Dispose();
        TestDataDirectory.Delete(_dir);
    }

    private TraceStorageEngine Engine(SpanIngestItem[] spans)
    {
        string dir = Path.Combine(_dir, $"{_engines.Count}");
        Directory.CreateDirectory(dir);
        var engine = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        _engines.Add(engine);
        engine.LoadColdSegments();
        Write(engine, spans);
        return engine;
    }

    // In drainer-sized calls, so the write path takes them hold by hold as it does in production.
    private static void Write(TraceStorageEngine engine, SpanIngestItem[] spans)
    {
        foreach (var call in spans.Chunk(512)) Assert.Equal(call.Length, engine.WriteSpans(call));
    }

    private static long Nano(DateTimeOffset t) => t.ToUnixTimeMilliseconds() * 1_000_000L;

    private static SpanIngestItem At(SpanIngestItem s, long start) => new()
    {
        TraceId = s.TraceId, SpanId = s.SpanId, ParentSpanId = s.ParentSpanId, StartTimeUnixNano = start,
        DurationNanos = s.DurationNanos, Name = s.Name, ServiceName = s.ServiceName, Kind = s.Kind,
        Status = s.Status, HttpStatusCode = s.HttpStatusCode, AttributesBytes = s.AttributesBytes,
    };

    private static SpanIngestItem Status(SpanIngestItem s, SpanStatusCode status) => new()
    {
        TraceId = s.TraceId, SpanId = s.SpanId, ParentSpanId = s.ParentSpanId, StartTimeUnixNano = s.StartTimeUnixNano,
        DurationNanos = s.DurationNanos, Name = s.Name, ServiceName = s.ServiceName, Kind = s.Kind,
        Status = status, HttpStatusCode = s.HttpStatusCode, AttributesBytes = s.AttributesBytes,
    };

    // ── The lock ────────────────────────────────────────────────────────────────

    /// <summary>
    /// THE SCAN WALKS WITH THE LOCK FREE, and answers for exactly what it captured. It is parked after its capture,
    /// before its walk; from there another thread must take the engine's write lock without waiting
    /// (TryEnterWriteLock(0): no timer decides it), and 500 newer spans and a whole flush go in underneath it —
    /// appends past the captured prefix, a list growth, a widening of the captured partial block, a detach and a
    /// publish. Let go, the walk must return the newest of the spans it captured — not one of the newer ones.
    /// </summary>
    [Fact]
    public async Task The_TraceQL_hot_pass_walks_with_the_lock_free_and_answers_for_what_it_captured()
    {
        var engine   = Engine(TraceAggregateLockProbe.Corpus(0, 2_000));
        var captured = engine.HotSpansForTest;

        using var parked  = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        bool readLockHeld = true;
        engine._searchSnapshotTakenForTest = () =>
        {
            readLockHeld = engine.LockForTest.IsReadLockHeld;
            parked.Set();
            release.Wait(HangGuard);
        };

        var call = Task.Run(() => engine.SearchSpansAsync(From, To, limit: 300).ToBlockingEnumerable().ToList());
        Assert.True(parked.Wait(HangGuard), "hang guard: the hot pass never started");

        bool writerGotIn = false;
        var writer = new Thread(() =>
        {
            if (engine.LockForTest.TryEnterWriteLock(0)) { writerGotIn = true; engine.LockForTest.ExitWriteLock(); }
        });
        writer.Start();
        writer.Join();
        if (writerGotIn)
        {
            Write(engine, TraceAggregateLockProbe.Corpus(2_000, 500));   // newer than anything captured
            engine.FlushHotTier();
        }
        release.Set();
        var got = await call.WaitAsync(HangGuard);

        Assert.False(readLockHeld, "the TraceQL hot pass walked holding the read lock");
        Assert.True(writerGotIn, "a writer could not take the lock while the hot pass was parked after its capture");
        Assert.Equal(captured.OrderByDescending(static s => s.StartTimeUnixNano).Take(300).Select(static s => s.SpanId), got.Select(static s => s.SpanId));
    }

    // ── What is read ────────────────────────────────────────────────────────────

    /// <summary>
    /// A TRACEQL PAGE READS THE TOP OF ITS WINDOW, NOT THE TIER. 20 000 spans in arrival order, a page of 200: the
    /// walk reads the blocks holding the newest 200 and one block more, where it read all 20 000 before. A page deep
    /// in the window does not open the blocks above its ceiling at all.
    /// </summary>
    [Fact]
    public void A_TraceQL_page_reads_the_top_of_its_window_not_the_tier()
    {
        var engine  = Engine(TraceAggregateLockProbe.Corpus(0, 20_000));   // one span a millisecond from Base
        int visited = -1;
        engine._hotSearchVisitedForTest = n => visited = n;

        Assert.Equal(200, Search(engine, limit: 200).Spans);
        Assert.InRange(visited, 200, 200 + 2 * SpanStartIndex.BlockSize);

        var deep = engine.SearchSpansAsync(From, Base.AddMilliseconds(5_000), limit: 200).ToBlockingEnumerable().ToList();
        Assert.Equal(200, deep.Count);
        Assert.Equal(Nano(Base) + 5_000_000_000L, deep[0].StartTimeUnixNano);
        Assert.InRange(visited, 200, 200 + 2 * SpanStartIndex.BlockSize);
    }

    /// <summary>
    /// A TRACEQL PAGE READS THE TOP OF ITS WINDOW HOWEVER MANY CLOCKS RUN AHEAD (#127). One span in
    /// <paramref name="oneIn"/> starts 30 s ahead of its neighbours. Each lifted its whole block's largest start above
    /// everything a page kept, so the walk could stop at none of them: at one in a hundred, page 0 read all 20 000
    /// spans (#122 review L1). Kept out of the block bounds, each is a block of one span, read when the walk reaches
    /// its own start. So every page of the stream reads its 2 000 rows, a block at each end, and the skewed spans in
    /// its window.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1_000)]
    [InlineData(100)]
    [InlineData(20)]
    public void A_TraceQL_page_reads_the_top_of_its_window_however_many_clocks_run_ahead(int oneIn)
    {
        var items  = TraceAggregateLockProbe.Corpus(0, 20_000);
        var skewed = new List<long>();
        for (int i = oneIn / 2; oneIn > 0 && i < items.Length; i += oneIn)
        {
            items[i] = At(items[i], items[i].StartTimeUnixNano + 30_000_000_000L);
            skewed.Add(items[i].StartTimeUnixNano);
        }
        var engine  = Engine(items);
        int visited = -1;
        engine._hotSearchVisitedForTest = n => visited = n;

        long cursor = Nano(To);
        int  pages  = 0;
        for (; ; pages++)
        {
            Assert.True(TraceQueryEndpointMapper.TryCeilToMillisecond(cursor, out var pageTo));
            var (n, oldest) = Search(engine, limit: 2_000, to: pageTo);
            long toNano = Nano(pageTo);
            int  bound  = 2_000 + 2 * SpanStartIndex.BlockSize + skewed.Count(s => s <= toNano);
            Assert.True(visited <= bound, $"page {pages} read {visited:N0} spans for {n:N0} (bound {bound:N0}): a skewed span is lifting its block above what the page kept");
            if (n < 2_000) break;
            Assert.True(oldest < cursor);
            cursor = oldest;
        }
        Assert.True(pages >= 9, $"the stream ended after {pages + 1} pages");
    }

    /// <summary>
    /// STOPPING EARLY IS SAID. Two blocks, every span a match, and a page exactly one block deep: the newest block fills
    /// the page to its last span without turning anything away, and the next block lies wholly below what was kept, so
    /// the walk stops there and does not read it. Its floor is where that block begins: below all it hands over, and
    /// below nothing it left out.
    /// </summary>
    [Fact]
    public void A_pass_that_stops_early_says_where_it_stopped()
    {
        var items   = TraceAggregateLockProbe.Corpus(0, 2 * SpanStartIndex.BlockSize);
        var engine  = Engine(items);
        int visited = -1;
        engine._hotSearchVisitedForTest = n => visited = n;

        var floor = new SpanScanFloor();
        var got   = engine.SearchSpansAsync(From, To, limit: SpanStartIndex.BlockSize, scanFloor: floor).ToBlockingEnumerable().ToList();

        Assert.Equal(items.Reverse().Take(SpanStartIndex.BlockSize).Select(static s => s.SpanId), got.Select(static s => s.SpanId));
        Assert.Equal((SpanScanStop.Limit, items[SpanStartIndex.BlockSize - 1].StartTimeUnixNano), (floor.StopCause, floor.FloorNano));
        Assert.Equal(SpanStartIndex.BlockSize, visited);
    }

    /// <summary>
    /// A TIE IS CUT THE SAME WAY EVERY TIME: three hundred spans with one start, a page of a hundred. Which hundred is
    /// nobody's promise, that it is the same one is — and that the page says the instant goes on.
    /// </summary>
    [Fact]
    public void A_tie_is_cut_the_same_way_every_time()
    {
        var items  = TraceAggregateLockProbe.Corpus(0, 300);
        long start = items[150].StartTimeUnixNano;
        for (int i = 0; i < items.Length; i++) items[i] = At(items[i], start);
        var engine = Engine(items);
        var known  = items.Select(static s => s.SpanId).ToHashSet();

        SpanId[]? first = null;
        for (int ask = 0; ask < 3; ask++)
        {
            var floor = new SpanScanFloor();
            var got   = engine.SearchSpansAsync(From, To, limit: 100, scanFloor: floor).ToBlockingEnumerable().Select(static s => s.SpanId).ToArray();

            Assert.Equal((100, 100), (got.Length, got.Distinct().Count(known.Contains)));
            Assert.Equal(first ??= got, got);
            Assert.Equal((start, true), (floor.FloorNano, floor.InstantCut));
        }
    }

    /// <summary>
    /// A SPAN FROM A CLOCK RUNNING AHEAD IS THE NEWEST, WHEREVER IT ARRIVED. It arrives first — in the oldest block by
    /// arrival — and starts an hour after everything else. The walk orders blocks by their newest start, so it reads
    /// that span first, keeps it, and stops; a walk in arrival order from the end would have read the whole tier to
    /// find it.
    /// </summary>
    [Fact]
    public void A_span_from_a_clock_running_ahead_is_found_first_wherever_it_arrived()
    {
        var items   = TraceAggregateLockProbe.Corpus(0, 5_000);
        items[0]    = At(items[0], items[^1].StartTimeUnixNano + 3_600_000_000_000L);
        var engine  = Engine(items);
        int visited = -1;
        engine._hotSearchVisitedForTest = n => visited = n;

        var got = engine.SearchSpansAsync(From, Base.AddHours(2), limit: 1).ToBlockingEnumerable().ToList();

        Assert.Equal(items[0].StartTimeUnixNano, Assert.Single(got).StartTimeUnixNano);
        Assert.InRange(visited, 1, 2 * SpanStartIndex.BlockSize);
    }

    /// <summary>
    /// A NEW TIER'S FIRST SPAN IS JUDGED AGAINST THE TIER BEFORE IT (#128 review F6). A flush hands new spans to a new
    /// list with a new start index, whose first span used to be judged against nothing: one 30 s ahead became its
    /// block's range, the on-time spans after it were outliers until four of them made a new level, and the block ended
    /// 30 s wide, as before #127. The new index continues where the detached one left off, so that span is listed and
    /// its block stays tight.
    /// </summary>
    [Fact]
    public void A_new_tiers_first_span_is_judged_against_the_tier_before_it()
    {
        var engine = Engine(TraceAggregateLockProbe.Corpus(0, 2_000));
        engine.FlushHotTier();
        var next = TraceAggregateLockProbe.Corpus(2_000, 300);
        next[0] = At(next[0], next[0].StartTimeUnixNano + 30_000_000_000L);
        Write(engine, next);

        var view = engine.HotStartsForTest;

        Assert.Equal(300, view.Spans);
        Assert.Equal(1, view.Outliers);
        Assert.Equal(0, view.OutlierPosition(0));
        Assert.True(view.MaxOf(0) - view.MinOf(0) < 1_000_000_000L,
            $"the new tier's first block spans {(view.MaxOf(0) - view.MinOf(0)) / 1e9:0.###} s: its skewed first span widened it");
    }

    // ── What a page costs ───────────────────────────────────────────────────────

    /// <summary>
    /// A SELECTIVE TRACEQL PAGE PAYS FOR WHAT IT FINDS, NOT FOR ITS LIMIT (#122 review L2). The page asks for 2 000
    /// spans; how many it finds is the query's business. The durations of the tier's 20 000 spans go round through
    /// 1..2 000 ms, so a least duration of (2 001 − k) ms selects k of every 2 000. And a full page costs the same
    /// however the spans arrive.
    /// </summary>
    [Fact]
    public void A_selective_TraceQL_page_pays_for_what_it_finds_not_for_its_limit()
    {
        var engine     = Engine(TraceAggregateLockProbe.Corpus(0, 20_000));
        var disordered = Engine(TraceStreamPageProbe.Disordered(TraceAggregateLockProbe.Corpus(0, 20_000)));

        var failures = new List<string>();
        foreach (var (store, shape, shortest, matches, bound) in ((TraceStorageEngine, string, long?, int, long)[])
                 [
                     (engine,     "100",               1_991_000_000L,   100,  40 * 1024),
                     (engine,     "300",               1_971_000_000L,   300,  90 * 1024),
                     (engine,     "600",               1_941_000_000L,   600, 160 * 1024),
                     (engine,     "1 000",             1_901_000_000L, 1_000, 310 * 1024),
                     (engine,     "a full page",       null,           2_000, 380 * 1024),
                     (disordered, "a full page, late", null,           2_000, 380 * 1024),
                 ])
        {
            long best = long.MaxValue;
            for (int round = 0; round < 6; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                int  n      = Search(store, limit: 2_000, shortest: shortest).Spans;
                long bytes  = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(matches, n);
                if (round > 0) best = Math.Min(best, bytes);   // the first round is the warm-up
            }
            _out.WriteLine($"{shape,-18} {best / 1024.0,7:N1} KB  (bound {bound / 1024:N0} KB)");
            if (best > bound) failures.Add($"{shape}: {best / 1024.0:N1} KB > {bound / 1024:N0} KB");
        }

        Assert.True(failures.Count == 0, "a TraceQL page allocated more than it should for the matches it found — " + string.Join("; ", failures));
    }

    /// <summary>
    /// A LIST PAGE MAKES ROWS ONLY FOR WHAT IT RETURNS. 2 000 traces in three services, a page of 100: every trace is
    /// looked at in outline — the filters need all of them — but the row (a TraceSummary, its services array) and the
    /// root's HTTP method and path (a walk of its attribute blob and a string) are made for the 100 the page keeps. An
    /// outline is 160 B and its place among the others 40: the bound leaves no room for a list or an array in each.
    /// </summary>
    [Fact]
    public async Task A_list_page_makes_rows_only_for_the_traces_it_returns()
    {
        const int Traces = 2_000;
        var engine = Engine(TraceAggregateLockProbe.Corpus(0, 20_000, services: 3));
        await engine.GetTraceListAsync(From, To, null, null, null, null, null, 100);   // warm

        long best = long.MaxValue;
        for (int r = 0; r < 5; r++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var  task   = engine.GetTraceListAsync(From, To, null, null, null, null, null, 100);
            bool sync   = task.IsCompleted;
            var  page   = await task;
            best = Math.Min(best, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.True(sync, "a hot-only list page yielded, so this thread saw only part of it");
            Assert.Equal(100, page.Rows.Count);
            Assert.Equal("/api/v1/tenants/{tenantId}/payments", page.Rows[0].HttpPath);   // resolved for the rows kept
        }

        _out.WriteLine($"list page of 100 over {Traces:N0} hot traces: {best:N0} B, {best / Traces:N0} B a trace looked at");
        Assert.True(best / Traces < 300, $"a list page allocated {best / Traces:N0} B a trace it looked at — rows or service sets are being made for traces it does not return");
    }

    /// <summary>
    /// A STREAM OF LIST PAGES LEAVES NO DECODED ATTRIBUTE MAP ON THE TIER. The root's HTTP method and path are read
    /// straight out of its blob; reaching them through <c>SpanRecord.Attributes</c> instead would decode the map and
    /// MEMOISE it on a record the tier keeps until it flushes: one page a twentieth of what it cost, and still the
    /// whole tier inflated, one page at a time, over a stream. So the guard is the memo flag itself, read off every
    /// record after a stream has returned every trace in the tier.
    /// </summary>
    [Fact]
    public async Task A_stream_of_list_pages_leaves_no_decoded_attributes_on_the_tier()
    {
        // Private by design; found by name and asserted found, so a rename fails here, loudly.
        var decodedFlag = typeof(SpanRecord).GetField("_decoded",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(decodedFlag);
        var engine = Engine(TraceAggregateLockProbe.Corpus(0, 5_000, services: 3));

        long cursor   = Nano(To);
        var  traces   = new HashSet<TraceId>();   // the stream's own: the ceiling's millisecond overlaps
        int  withPath = 0;
        for (bool more = true; more;)
        {
            Assert.True(TraceQueryEndpointMapper.TryCeilToMillisecond(cursor, out var pageTo));
            var page = await engine.GetTraceListAsync(From, pageTo, null, null, null, null, null, 100);
            foreach (var row in page.Rows)
                if (traces.Add(row.TraceId) && row.HttpPath.Length > 0) withPath++;
            more = page.Capped;
            if (more) { Assert.True(page.ScanFloorNano < cursor); cursor = page.ScanFloorNano; }
        }

        Assert.Equal(500, traces.Count);   // every trace of the tier came back
        Assert.Equal(500, withPath);       // and each row read its path out of its root's blob
        Assert.DoesNotContain(engine.HotSpansForTest, s => !s.AttributesBytes.IsEmpty && (bool)decodedFlag!.GetValue(s)!);
    }

    /// <summary>A search driven by hand, on this thread to its end: how many spans came back, and the oldest start among them.</summary>
    private static (int Spans, long Oldest) Search(TraceStorageEngine engine, int limit, DateTimeOffset? to = null, long? shortest = null)
    {
        int  n      = 0;
        long oldest = long.MaxValue;
        var  e      = engine.SearchSpansAsync(From, to ?? To, minDurationNanos: shortest, limit: limit).GetAsyncEnumerator();
        while (true)
        {
            var step = e.MoveNextAsync();
            Assert.True(step.IsCompleted, "a search of unflushed spans alone yielded, so this thread saw only part of it");
            if (!step.Result) break;
            oldest = Math.Min(oldest, e.Current.StartTimeUnixNano);
            n++;
        }
        Assert.True(e.DisposeAsync().IsCompleted);
        return (n, oldest);
    }
}
