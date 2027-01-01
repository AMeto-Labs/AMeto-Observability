using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;
using Xunit.Abstractions;
using static Ameto.Storage.Tests.SpanQuestions;

namespace Ameto.Storage.Tests;

/// <summary>
/// Every way the store is read: the newest spans a filter selects, a trace by its id, many traces at
/// once, the figures of a window, the volume of traces and their list. The spans of these tests are
/// flushed wherever it happened to be, some files are merged since, and the last spans are in no file
/// yet. What a read gives must be what a walk over ALL the spans gives, however they lie, and what it
/// says of its own reach must be true.
/// </summary>
public sealed class SpanReadsTests(ITestOutputHelper log) : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ameto-span-reads-" + Guid.NewGuid().ToString("N"))).FullName;
    private readonly List<SpanSegment> _open = [];
    private int _named;

    public void Dispose()
    {
        foreach (var file in _open) file.LetGo();
        TestDataDirectory.Delete(_dir);
    }

    // ── A store ───────────────────────────────────────────────────────

    /// <summary>What a store has at one moment: its files, the newest first, a flush under way, and what came since.</summary>
    private sealed class Store
    {
        public List<SpanSegment> Files = [];
        public SpanRecord[] Flushing = [], Hot = [];
        public OlderParts Older = new();
        public SpanStringPools? Pools;
        public List<SpanRecord> Spans = [];

        /// <summary>The spans, each once: one sent again is the same span.</summary>
        public List<SpanRecord> Distinct = [];
    }

    private SpanSegment Open(string path) => Held(SpanSegment.Open(path));

    private SpanSegment Held(SpanSegment file)
    {
        _open.Add(file);
        return file;
    }

    private SpanSegment Flush(Store store, List<SpanRecord> spans, PageSize size)
    {
        string path = Path.Combine(_dir, $"{_named++}.trc");
        return Held(SpanFlush.Write(path, spans.InMemory(), store.Files, store.Pools, zstdQuality: 1, written: spans.Max(static s => s.StartTimeUnixNano), unread: static (_, ex) => throw ex, pageSize: size));
    }

    private void Merge(Store store, Random rng, PageSize size)
    {
        if (store.Files.Count < 2) return;
        int first  = rng.Next(store.Files.Count - 1), count = Math.Min(rng.Next(2, 5), store.Files.Count - first);
        var source = store.Files.GetRange(first, count);
        string path = Path.Combine(_dir, $"{_named++}.trc");
        var merged = Held(SpanSegmentMerge.Write(path, [.. source], [], store.Pools, zstdQuality: 1, size));
        store.Files.RemoveRange(first, count);
        store.Files.Add(merged);
        NewestFirst(store);
    }

    private static void NewestFirst(Store store) => store.Files.Sort(static (a, b) => b.Facts.Starts.To.CompareTo(a.Facts.Starts.To));

    /// <summary>Spans of <paramref name="traces"/> traces within some minutes, flushed and merged at random, the last of them in no file.</summary>
    /// <param name="numbers">See <see cref="RandomSpans"/>.</param>
    private Store NewStore(Random rng, int traces, PageSize? pageSize = null, int numbers = 0)
    {
        var size  = pageSize ?? new PageSize(rng.Next(5, 45), rng.Next(1, 5) * 2000);      // smaller ones, and a flush looks into more pages than it may
        var spans = new RandomSpans(rng.Next(), numbers).Next(traces, RandomSpans.Noon, rng.Next(30, 900));
        for (int batch = rng.Next(3); batch > 0; batch--)
        {
            // A sender that stamps a whole batch with one time.
            long at = spans[rng.Next(spans.Count)].StartTimeUnixNano;
            var  one = new RandomSpans(rng.Next()).Next(rng.Next(1, 12), at, 1).ConvertAll(s => At(s, at));
            spans.InsertRange(rng.Next(spans.Count), one);
        }

        var store = new Store { Spans = spans, Pools = rng.Next(2) == 0 ? new SpanStringPools() : null };
        var seen  = new HashSet<(TraceId, SpanId)>();
        foreach (var span in spans) if (seen.Add((span.TraceId, span.SpanId))) store.Distinct.Add(span);

        int unflushed = rng.Next(4) == 0 ? 0 : rng.Next(spans.Count / 3), at0 = 0;
        int most      = spans.Count / new[] { 3, 12, 40 }[rng.Next(3)] + 2, merges = rng.Next(2, 9);
        while (at0 < spans.Count - unflushed)
        {
            int count = Math.Min(rng.Next(1, most), spans.Count - unflushed - at0);
            store.Files.Add(Flush(store, spans.GetRange(at0, count), size));
            at0 += count;
            NewestFirst(store);
            if (rng.Next(merges) == 0) Merge(store, rng, size);
        }
        int flushing   = rng.Next(unflushed + 1);
        store.Flushing = [.. spans.GetRange(at0, flushing)];
        store.Hot      = [.. spans.GetRange(at0 + flushing, unflushed - flushing)];
        return store;
    }

    private static SpanRecord At(SpanRecord s, long start) => new()
    {
        TraceId = s.TraceId, SpanId = s.SpanId, ParentSpanId = s.ParentSpanId, StartTimeUnixNano = start, DurationNanos = s.DurationNanos, Name = s.Name,
        ServiceName = s.ServiceName, Kind = s.Kind, Status = s.Status, HttpStatusCode = s.HttpStatusCode, AttributesBytes = s.AttributesBytes, ResourceBytes = s.ResourceBytes,
        MoreBytes = s.MoreBytes,
    };

    private static (long From, long To) Window(Random rng, Store store) => SpanQuestions.Window(rng, store.Spans);

    /// <summary>
    /// Tests over random spans are worth what those are. Whatever the seed there is among them all that a store may stumble over, so that nobody makes
    /// well-behaved traces of them without noticing.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Random_spans_are_as_odd_as_they_are_said_to_be(int seed)
    {
        const long Second = 1_000_000_000L;
        var spans  = new RandomSpans(seed).Next(300, RandomSpans.Noon, 600);
        var traces = spans.GroupBy(static s => s.TraceId).Select(static t => t.DistinctBy(static s => s.SpanId).ToList()).ToList();
        var places = new Dictionary<(TraceId, SpanId), int>();
        for (int i = 0; i < spans.Count; i++) places.TryAdd((spans[i].TraceId, spans[i].SpanId), i);
        long latest = long.MinValue;
        int  late   = 0;
        foreach (var span in spans)
        {
            if (span.StartTimeUnixNano < latest - 10 * Second) late++;
            latest = Math.Max(latest, span.StartTimeUnixNano);
        }

        (string What, int Count)[] there =
        [
            ("traces of one span",                      traces.Count(static t => t.Count == 1)),
            ("traces of dozens",                        traces.Count(static t => t.Count > 24)),
            ("traces with no root",                     traces.Count(static t => !t.Exists(static s => s.ParentSpanId.IsEmpty))),
            ("traces with two",                         traces.Count(static t => t.Count(static s => s.ParentSpanId.IsEmpty) == 2)),
            ("traces that begin before their root",     traces.Count(static t => t.Find(static s => s.ParentSpanId.IsEmpty) is { } root && t.Exists(s => s.StartTimeUnixNano < root.StartTimeUnixNano))),
            ("traces with two spans that start at once", traces.Count(static t => t.DistinctBy(static s => s.StartTimeUnixNano).Count() < t.Count)),
            ("traces of minutes",                       traces.Count(static t => t.Max(static s => s.StartTimeUnixNano) - t.Min(static s => s.StartTimeUnixNano) > 60 * Second)),
            ("spans whose parent never came",           spans.Count(s => !s.ParentSpanId.IsEmpty && !places.ContainsKey((s.TraceId, s.ParentSpanId)))),
            ("spans whose parent came after them",      spans.Count(s => places.TryGetValue((s.TraceId, s.ParentSpanId), out int parent) && parent > places[(s.TraceId, s.SpanId)])),
            ("spans that are their own parent",         spans.Count(static s => s.ParentSpanId.Equals(s.SpanId))),
            ("spans sent twice",                        spans.Count - places.Count),
            ("spans that came late",                    late),
            ("spans with no name",                      spans.Count(static s => s.Name.Length == 0)),
            ("spans with no attributes",                spans.Count(static s => s.AttributesBytes.IsEmpty)),
            ("spans that failed",                       spans.Count(static s => s.Status == SpanStatusCode.Error)),
            ("services told apart by case alone",       spans.Select(static s => s.ServiceName).Distinct().Count(static s => s.Equals("orders", StringComparison.OrdinalIgnoreCase)) - 1),
        ];
        log.WriteLine(string.Join(", ", there.Select(static t => $"{t.Count} {t.What}")));
        Assert.DoesNotContain(there, static t => t.Count < 1);
    }

    // ── The newest spans a filter selects ───────────────────────────────────────

    /// <summary>The walk of the engine over the pages, what no file has yet read before them.</summary>
    private static (List<SpanRecord> Kept, SpanScanFloor Floor) Scan(Store store, SpanScan scan, Action<SpanSegment, SpanScanFloor, long, Exception>? unread = null, Action<int>? pageRead = null)
    {
        var floor = new SpanScanFloor();
        var run   = new SpanScanRun(scan, scan.Evaluator ?? new SpanPredicateEvaluator(scan.Predicate), SpanServiceScope.Of(scan.Predicate), TraceQLExecutor.ExtractHints(scan.Predicate), scan.Budget, default) { PageRead = pageRead };
        store.Hot.OfferTo(run);
        store.Flushing.OfferTo(run);
        run.NoteSpent(scan.ToNano);
        using var pages = new PageScan(store.Files, run, store.Pools);
        while (pages.TryPeek(out long top))
        {
            if (run.ClosedAt(top)) { floor.StoppedAbove(top, SpanScanStop.Limit); break; }
            if (run.Spent && top < run.SpentAt) { floor.StoppedAbove(top, SpanScanStop.Budget); break; }
            try { pages.ReadNext(); }
            catch (Exception ex) when (unread is not null && SpanSegment.IsReadFault(ex)) { unread(pages.Reading!, floor, top, ex); }
            run.NoteSpent(top);
        }
        return (TraceStorageEngine.Finish(run, floor), floor);
    }

    private static readonly string[] ScannedKeys =
        ["service.version", "host.name", "http.request.method", "url.path", "rows", "ratio", "cached", "db.query.parameter.7", "nowhere"];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void The_newest_spans_a_filter_selects_are_those_of_a_plain_walk(int seed)
    {
        var rng   = new Random(seed);
        var store = NewStore(rng, traces: 60, new PageSize(rng.Next(1, 40), rng.Next(1, 5) * 2000));
        int cut   = 0, whole = 0, limited = 0, spent = 0;
        long allPairs = 0, somePairs = 0;
        for (int ask = 0; ask < 400; ask++)
        {
            var filter     = Filter(rng, rng.Next(4));
            var (from, to) = Window(rng, store);
            var scan       = new SpanScan { FromNano = from, ToNano = to, Predicate = filter, Limit = new[] { 1, 2, 7, 40, 100_000 }[rng.Next(5)], Budget = rng.Next(3) == 0 ? rng.Next(1, 300) : 100_000 };
            string what    = $"seed {seed}, ask {ask}: {filter} from {from} to {to}, limit {scan.Limit}, budget {scan.Budget}";
            var (kept, floor) = Scan(store, scan);

            var (stop, instant) = AssertScan(store.Distinct, scan, kept, floor, what);
            cut     += instant ? 1 : 0;
            whole   += stop == SpanScanStop.None ? 1 : 0;
            limited += stop == SpanScanStop.Limit ? 1 : 0;
            spent   += stop == SpanScanStop.Budget ? 1 : 0;

            // Asked again for a few of their attributes: the same spans, and under those keys what the whole ones have.
            string[] keys       = [.. ScannedKeys.OrderBy(_ => rng.Next()).Take(rng.Next(4))];
            var (some, reached) = Scan(store, new SpanScan
            {
                FromNano = from, ToNano = to, Predicate = filter, Limit = scan.Limit, Budget = scan.Budget, AttributesRead = SpanAttributeKeys.Of(keys),
            });
            Assert.Equal((floor.StopFloorNano, floor.StopCause, floor.InstantCut, floor.Examined), (reached.StopFloorNano, reached.StopCause, reached.InstantCut, reached.Examined));
            Assert.Equal(kept.Select(s => Told(s, keys)), some.Select(s => Told(s, keys)));
            allPairs  += kept.Sum(static s => s.Attributes?.Count ?? 0);
            somePairs += some.Sum(static s => s.Attributes?.Count ?? 0);
        }
        // Three of the names at the most, whether a file has the span or not. A map no page can pull apart is whole.
        Assert.True(somePairs * 4 < allPairs, $"{somePairs} of {allPairs} pairs");
        log.WriteLine($"{store.Files.Count} files, {store.Files.Sum(static f => f.Pages.Length)} pages, {store.Hot.Length + store.Flushing.Length} spans in none; read out {whole}, limit {limited}, budget {spent}, instants cut {cut}");
        Assert.True(whole > 50 && limited > 20 && spent > 5);
    }

    /// <summary>A span as a reader of these attributes sees it.</summary>
    private static string Told(SpanRecord s, string[] keys) => $"{Text(s, attributes: false)}: " +
        string.Join(", ", keys.Select(key => s.Attributes is { } all && all.TryGetValue(key, out object? value) ? $"{key} = {value}" : $"no {key}"));

    // ── Every span a filter selects, shown and not kept ─────────────────────────────

    /// <summary>The walk of the engine for a reader that keeps no span, those no file has yet before the pages.</summary>
    /// <param name="asksAfter">How many spans are shown before it is asked which traces the files have cut.</param>
    /// <param name="most">How many places there are for the spans that may come again (<see cref="SpanCopies"/>).</param>
    /// <returns>False when those were too few, and the reading ended there.</returns>
    private static bool Fold(Store store, SpanFold fold, int asksAfter, int most, SpanTake take)
    {
        long traces = store.Hot.Length + store.Flushing.Length + store.Files.Sum(static f => f.CutTraces);
        using var run = new SpanFoldRun(fold, SpanServiceScope.Of(fold.Predicate), take, traces, default) { Copies = new SpanCopies(first: 8, most) };
        store.Flushing.OfferTo(run);
        store.Hot.OfferTo(run);
        using var pages = new PageFold(store.Files, run, store.Pools, asksAfter);
        while (!run.Done && pages.HasNext) pages.ReadNext();
        run.ThrowIfFailed();
        return !run.Copies.IsFull;
    }

    /// <summary>
    /// Shown one after another they are those of a plain walk, each once to a reader that asks whether it has it. Of a span that
    /// is said to have no copy none is shown. When too many may have one, those shown by then are some of them, each once.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void What_is_shown_is_what_a_plain_walk_selects(int seed)
    {
        var rng   = new Random(seed);
        var store = NewStore(rng, traces: 60, new PageSize(rng.Next(1, 40), rng.Next(1, 5) * 2000));
        long all = 0, single = 0, twice = 0, full = 0;
        for (int ask = 0; ask < 400; ask++)
        {
            var filter     = Filter(rng, rng.Next(4));
            var (from, to) = Window(rng, store);
            string[]? keys = rng.Next(2) == 0 ? null : [.. ScannedKeys.OrderBy(_ => rng.Next()).Take(rng.Next(4))];
            int asksAfter  = rng.Next(3) * rng.Next(100);
            int most       = 1 << rng.Next(3, 14);
            string what    = $"seed {seed}, ask {ask}: {filter} from {from} to {to}, asks after {asksAfter}, {most} places";

            var said   = new Dictionary<(TraceId, SpanId), List<bool>>();
            var taken  = new List<string>();
            bool isWhole = Fold(store, new SpanFold { FromNano = from, ToNano = to, Predicate = filter, AttributesRead = keys is null ? null : SpanAttributeKeys.Of(keys) }, asksAfter, most, (span, copies) =>
            {
                if (!said.TryGetValue((span.TraceId, span.SpanId), out var times)) said[(span.TraceId, span.SpanId)] = times = [];
                times.Add(copies is not null);
                if (copies?.Has(span) != true) taken.Add(AsRead(span));
                return true;
            });

            var evaluator = new SpanPredicateEvaluator(filter);
            var expected  = store.Distinct.Where(s => s.StartTimeUnixNano >= from && s.StartTimeUnixNano <= to && evaluator.Evaluate(s) == true).Select(AsRead).ToList();
            if (isWhole) Assert.True(expected.Order(StringComparer.Ordinal).SequenceEqual(taken.Order(StringComparer.Ordinal)), what);
            else
            {
                full++;
                Assert.True(taken.Count >= (int)(31L * most / 32) - most / 16, $"{what}: {taken.Count} taken");
                foreach (string one in taken) Assert.True(expected.Remove(one), what);
            }
            Assert.True(said.Values.All(static times => times.Count == 1 || times.TrueForAll(static may => may)), what);
            all    += said.Count;
            single += said.Values.Count(static times => times is [false]);
            twice  += said.Values.Count(static times => times.Count > 1);

            string AsRead(SpanRecord s) => keys is null ? Text(s) : Told(s, keys);
        }
        log.WriteLine($"{store.Files.Count} files, {store.Files.Sum(static f => f.Pages.Length)} pages; {all} spans shown, {twice} of them twice, {single} said to be single; {full} times too many");
        Assert.True(twice > 50, $"{twice} shown twice");
    }

    /// <summary>
    /// What a budget counts are the spans the filter is asked about, and those a page can say of itself that they are not selected are none:
    /// a filter that is put into such words whole is asked about what it selects. The scan ends where the budget is spent, not a page later,
    /// and a page that by the table of its file has no such span is not read at all.
    /// </summary>
    [Fact]
    public void A_budget_counts_what_the_filter_is_asked_about_and_ends_the_scan_when_it_is_spent()
    {
        // Pages of ten spans, a trace each, a minute from one to the next; every second one has no error, no root and nothing that is slow.
        var store = new Store();
        for (int minute = 0; minute < 8; minute++)
        {
            bool isPlain = minute % 2 != 0;
            List<SpanRecord> spans = [.. Enumerable.Range(1, 10).Select(i => new SpanRecord
            {
                TraceId = new TraceId(83, (ulong)minute + 1), SpanId = new SpanId((ulong)i), ParentSpanId = new SpanId(i > 2 || isPlain ? 99UL : 0UL), StartTimeUnixNano = RandomSpans.Noon + minute * 60_000_000_000L + i,
                DurationNanos = i > 7 && !isPlain ? 1000 + i : i, Name = "n", ServiceName = i % 2 == 0 ? "shop" : "bank", Status = i < 5 && !isPlain ? SpanStatusCode.Error : SpanStatusCode.Ok, HttpStatusCode = i < 7 ? (short)200 : (short)0,
            })];
            store.Spans.AddRange(spans);
            store.Files.Add(Flush(store, spans, new PageSize(40, 100_000)));
        }
        NewestFirst(store);
        store.Distinct = store.Spans;
        Assert.All(store.Files, static file => Assert.Single(file.Pages));

        // The filter, how many spans of a page it selects, and in how many pages there are any.
        foreach (var (filter, each, pages) in new (SpanPredicate, int, int)[]
        {
            (TruePredicate.Instance, 10, 8),
            (new RootSpanPredicate(true), 2, 4),
            (new StatusPredicate(TraceQLOp.Eq, SpanStatusCode.Error), 4, 4),
            (new HttpStatusCodePredicate(TraceQLOp.Eq, 200), 6, 8),
            (new DurationPredicate(TraceQLOp.Gt, 1000), 3, 4),
            (new DurationPredicate(TraceQLOp.Lte, 7), 7, 8),
            (new ServicePredicate(TraceQLOp.Eq, "shop"), 5, 8),
        })
            foreach (int budget in new[] { each - 1, each, each + 1, 2 * each, 1000 })
            {
                int read = 0;
                var scan = new SpanScan { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = filter, Limit = 100, Budget = budget };
                var (kept, floor) = Scan(store, scan, pageRead: _ => read++);
                int expected = Math.Min(pages, (budget + each - 1) / each);
                Assert.Equal((expected, (long)expected * each, expected * each), (read, floor.Examined, kept.Count));
                Assert.Equal(expected == pages ? SpanScanStop.None : SpanScanStop.Budget, floor.StopCause);
                AssertScan(store.Distinct, scan, kept, floor, $"{filter}, budget {budget}");
            }
    }

    /// <summary>
    /// Of an instant with more spans than are handed over it is said that there are more, for who goes on from there. When the answer ends above it, as the
    /// budget was spent before what is newer in a file was read, none of the instant is in it, and nothing is said of it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_instant_that_is_cut_is_said_to_be_when_the_answer_ends_there(bool isSpent)
    {
        long later = RandomSpans.Noon + 60_000_000_000L;
        var  store = new Store { Hot = [.. Spans(10, RandomSpans.Noon)] };
        store.Files.Add(Flush(store, Spans(1, later), new PageSize(40, 100_000)));

        var scan = new SpanScan { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = TruePredicate.Instance, Limit = 2, Budget = isSpent ? 5 : 100_000 };
        var (kept, floor) = Scan(store, scan);
        if (isSpent) Assert.Equal((0, later, SpanScanStop.Budget, false), (kept.Count, floor.StopFloorNano, floor.StopCause, floor.InstantCut));
        else         Assert.Equal((4, RandomSpans.Noon, SpanScanStop.Limit, true), (kept.Count, floor.StopFloorNano, floor.StopCause, floor.InstantCut));

        static List<SpanRecord> Spans(int count, long start) =>
            [.. Enumerable.Range(1, count).Select(i => new SpanRecord { TraceId = new TraceId(85, (ulong)i), SpanId = new SpanId(1), StartTimeUnixNano = start, DurationNanos = 1, Name = "n", ServiceName = "s" })];
    }

    /// <summary>
    /// Of any spans in any order a scan keeps the newest, so many as it was asked for, and what else there is of the instant of the oldest of them: all
    /// of that, or as many again and the word that there are more. What was pushed out leaves nothing behind, and no copy counts.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void What_a_scan_keeps_does_not_go_by_the_order_in_which_it_comes(int first)
    {
        int cut = 0, whole = 0, copies = 0, late = 0;
        for (int seed = first * 1000; seed < first * 1000 + 300; seed++)
        {
            var rng     = new Random(seed);
            int limit   = rng.Next(1, 7), instants = rng.Next(1, 8);
            var scan    = new SpanScan { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = TruePredicate.Instance, Limit = limit };
            var run     = new SpanScanRun(scan, new SpanPredicateEvaluator(scan.Predicate), SpanServiceScope.Any, TraceQLExecutor.ExtractHints(scan.Predicate), scan.Budget, default);
            var offered = new List<SpanRecord>();                         // those that are no copies
            for (int i = rng.Next(80); i > 0; i--)
            {
                string what = $"seed {seed}, {i} to come";
                var span    = offered.Count > 0 && rng.Next(4) == 0 ? offered[rng.Next(offered.Count)] : new SpanRecord
                {
                    TraceId = new TraceId(84, (ulong)rng.Next(1, 3)), SpanId = new SpanId(rng.Next(6) == 0 ? 0UL : (ulong)i), StartTimeUnixNano = rng.Next(1, instants + 1), Name = "n", ServiceName = "s",
                };
                bool isCopy = !span.SpanId.IsEmpty && offered.Contains(span);
                var before  = Expected(offered, limit);
                var verdict = run.Judge(span.TraceId, span.SpanId, span.StartTimeUnixNano);
                if (verdict == SpanScanRun.Verdict.Keep) run.Add(span);
                if (!isCopy) offered.Add(span);
                else if (span.StartTimeUnixNano != before.CutAt)          // of an instant that is cut it may be one of those kept or not
                {
                    bool isKept = span.StartTimeUnixNano > before.TurnedAway;
                    Assert.True((isKept ? SpanScanRun.Verdict.Copy : SpanScanRun.Verdict.TurnedAway) == verdict, $"{what}: a copy is {verdict}");
                    if (isKept) copies++; else late++;
                }
                var now = Expected(offered, limit);
                Assert.True((now.Kept.Count, now.CutAt, now.TurnedAway) == (run.Kept, run.CutAt, run.TurnedAway),
                            $"{what}: expected {(now.Kept.Count, now.CutAt, now.TurnedAway)}, but {(run.Kept, run.CutAt, run.TurnedAway)}");
            }
            var all  = Expected(offered, limit);
            var kept = run.TakeNewestFirst();
            Assert.Equal(all.Kept, kept.Select(static s => s.StartTimeUnixNano));
            var named = kept.Where(static s => !s.SpanId.IsEmpty).ToList();
            Assert.Equal(named.Count, named.Distinct().Count());
            if (all.CutAt != long.MinValue) cut++;
            else if (all.TurnedAway != long.MinValue && all.Kept.Count > limit) whole++;
        }
        Assert.True(cut > 30 && whole > 30 && copies > 300 && late > 300, $"{cut} cut, {whole} whole beside the limit, {copies} copies of what is kept, {late} of what is not");

        static (List<long> Kept, long CutAt, long TurnedAway) Expected(List<SpanRecord> offered, int limit)
        {
            var starts = offered.Select(static s => s.StartTimeUnixNano).OrderDescending().ToList();
            if (starts.Count <= limit) return (starts, long.MinValue, long.MinValue);
            long oldest = starts[limit - 1];
            int  newer  = starts.Count(s => s > oldest), at = starts.Count(s => s == oldest), most = limit - newer + limit;
            if (at > most) return (starts.GetRange(0, newer + most), oldest, oldest);
            return (starts.GetRange(0, newer + at), long.MinValue, newer + at < starts.Count ? starts[newer + at] : long.MinValue);
        }
    }

    // ── Traces by their ids ──────────────────────────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5, 7)]
    public void A_trace_is_its_spans_wherever_they_lie(int seed, int numbers = 0)
    {
        var rng   = new Random(seed);
        var store = NewStore(rng, traces: 80, numbers: numbers);
        Read(read =>
        {
            // Of all the pages those are read that have a trace of its number, each once.
            var pages  = new Dictionary<uint, HashSet<(string, int)>>();
            var opened = new List<(string, int)>();
            foreach (var file in store.Files)
            {
                for (int p = 0; p < file.Pages.Length; p++)
                    foreach (var id in file.OpenPage(p, read).TraceIds)
                    {
                        if (!pages.TryGetValue(TraceDirectory.HashOf(id), out var those)) pages.Add(TraceDirectory.HashOf(id), those = []);
                        those.Add((file.Name, p));
                    }
                file.ReadingForTest = at =>
                {
                    int page = Array.FindIndex(file.Pages, entry => entry.Offset == at);
                    if (page >= 0) opened.Add((file.Name, page));
                };
            }

            foreach (var trace in store.Distinct.GroupBy(static s => s.TraceId))
                foreach (int most in new[] { 1, 2, trace.Count(), 100_000 })
                {
                    opened.Clear();
                    var spans = new EarliestSpans(most);
                    foreach (var span in store.Hot.Concat(store.Flushing))
                        if (span.TraceId.Equals(trace.Key) && spans.Takes(span.SpanId, span.StartTimeUnixNano, span.DurationNanos)) spans.Add(span);
                    TracePages.ReadTrace(trace.Key, store.Files, spans, read, store.Pools, static (_, ex) => throw ex);

                    var all = trace.OrderBy(static s => s.StartTimeUnixNano).ThenByDescending(static s => s.DurationNanos).ThenBy(static s => s.SpanId.RawValue).Take(most).Select(static s => Text(s));
                    Assert.Equal(trace.Count() > most, spans.Cut);
                    Assert.Equal(all, spans.Take().Select(static s => Text(s)));
                    Assert.Equal(pages.GetValueOrDefault(TraceDirectory.HashOf(trace.Key), []).Order(), opened.Order());
                }

            var none = new EarliestSpans(5);
            TracePages.ReadTrace(new TraceId(1, 1), store.Files, none, read, store.Pools, static (_, ex) => throw ex);
            Assert.Empty(none.Take());
        });
    }

    [Fact]
    public void Spans_without_an_id_are_no_copies_of_each_other()
    {
        var spans = new EarliestSpans(3);
        for (int i = 5; i > 0; i--)
            if (spans.Takes(default, i, 1)) spans.Add(new SpanRecord { StartTimeUnixNano = i, DurationNanos = 1 });
        Assert.True(spans.Cut);
        Assert.Equal([1L, 2, 3], spans.Take().Select(static s => s.StartTimeUnixNano));
    }

    /// <summary>One that has gone because earlier ones came is not remembered either: sent again with another start it is a span like any other.</summary>
    [Fact]
    public void A_span_that_had_to_go_may_come_again()
    {
        var spans = new EarliestSpans(2);
        foreach (var (id, start) in new[] { (1ul, 100L), (2ul, 50L), (3ul, 40L), (1ul, 10L) })
            if (spans.Takes(new SpanId(id), start, 1)) spans.Add(new SpanRecord { SpanId = new SpanId(id), StartTimeUnixNano = start, DurationNanos = 1 });
        Assert.Equal([1ul, 3ul], spans.Take().Select(static s => s.SpanId.RawValue));
    }

    /// <param name="pageRead">Called with the number of each page that is read.</param>
    private static List<SpanRecord> ReadMany(Store store, TraceRead read, TraceReadReport report, Action<SpanSegment, Exception, TraceId[]?>? unread = null, Action<int>? pageRead = null)
    {
        var run  = new TraceBatchRun(read, SpanServiceScope.Of(read.Predicate), report, default) { PageRead = pageRead };
        var came = new List<SpanRecord>();
        store.Hot.Concat(store.Flushing).Where(span => run.Wants(span.TraceId)).OfferTo(run);
        using var pages = new TraceBatchPages(store.Files, run, store.Pools, unread ?? (static (_, ex, _) => throw ex));
        do
        {
            came.AddRange(run.Taken);
            run.Taken.Clear();
        }
        while (!run.Exhausted && pages.ReadNext());
        came.AddRange(run.Taken);
        return came;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5, 7)]
    public void Many_traces_are_read_at_once_and_each_whole(int seed, int numbers = 0)
    {
        var rng    = new Random(seed);
        var store  = NewStore(rng, traces: 80, numbers: numbers);
        var traces = store.Distinct.Select(static s => s.TraceId).Distinct().ToArray();
        for (int ask = 0; ask < 200; ask++)
        {
            var ids        = traces.Where(_ => rng.Next(100) < ask % 100).Append(new TraceId(7, 7)).Append(traces[0]).ToList();
            var filter     = Filter(rng, rng.Next(3));
            var (from, to) = Window(rng, store);
            var read       = new TraceRead { TraceIds = ids, FromNano = from, ToNano = to, Predicate = filter, WithAttributes = true, MaxSpansPerTrace = 100_000 };
            var report     = new TraceReadReport();
            var came       = ReadMany(store, read, report);

            var evaluator = new SpanPredicateEvaluator(filter);
            var selected  = store.Distinct.Where(s => ids.Contains(s.TraceId) && s.StartTimeUnixNano >= from && s.StartTimeUnixNano <= to && evaluator.Evaluate(s) == true).ToList();
            Assert.Equal(Texts(selected), Texts(came));
            Assert.Equal(TraceReadGaps.None, report.Gaps);
            // Only rows of these traces count against the bound of a read, not all the rows of the pages they are in.
            Assert.InRange(report.RowsRead, 0, store.Spans.Count(s => ids.Contains(s.TraceId)));

            // Bounded: no more than was allowed, and it is said.
            var few     = new TraceReadReport();
            var bounded = ReadMany(store, new TraceRead { TraceIds = ids, FromNano = from, ToNano = to, Predicate = filter, WithAttributes = true, MaxSpansPerTrace = 3 }, few);
            Assert.All(bounded.GroupBy(static s => s.TraceId), t => Assert.Equal(Math.Min(3, selected.Count(s => s.TraceId.Equals(t.Key))), t.Count()));
            Assert.Equal(selected.GroupBy(static s => s.TraceId).Any(static t => t.Count() > 3) ? TraceReadGaps.Limit : TraceReadGaps.None, few.Gaps);
        }
    }

    /// <summary>Traces that are asked for together often lie together: a page is read once for all of them.</summary>
    [Fact]
    public void A_page_is_read_once_for_all_the_traces_it_has()
    {
        var store = NewStore(new Random(13), traces: 80, new PageSize(40, 100_000));
        var read  = new TraceRead { TraceIds = [.. store.Distinct.Select(static s => s.TraceId).Distinct().Reverse()], FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = TruePredicate.Instance };
        Assert.Contains(store.Files, static f => f.Pages.Length > 3);
        foreach (var file in store.Files)
        {
            var pages = new List<int>();
            ReadMany(new Store { Files = [file] }, read, new TraceReadReport(), pageRead: pages.Add);
            Assert.Equal(Enumerable.Range(0, file.Pages.Length), pages);
        }
    }

    /// <summary>What has none of the window's time is not read for its traces.</summary>
    [Fact]
    public void A_read_of_many_traces_reads_what_is_of_its_window()
    {
        var store = NewStore(new Random(15), traces: 80, new PageSize(10, 4000));
        var ids   = store.Distinct.Select(static s => s.TraceId).Distinct().ToList();
        int files = 0, pages = 0;
        foreach (var about in store.Files)
        {
            var window = about.Pages[0].Starts;
            var read   = new TraceRead { TraceIds = ids, FromNano = window.From, ToNano = window.To, Predicate = TruePredicate.Instance };
            foreach (var file in store.Files)
            {
                bool isRead = false, isOfIt = file.Facts.Starts.Overlaps(window.From, window.To);
                file.ReadingForTest = _ => isRead = true;
                ReadMany(new Store { Files = [file] }, read, new TraceReadReport(), pageRead: number =>
                {
                    Assert.True(file.Pages[number].Starts.Overlaps(window.From, window.To));
                    pages++;
                });
                file.ReadingForTest = null;
                Assert.Equal(isOfIt, isRead);
                files += isOfIt ? 1 : 0;
            }
        }
        Assert.InRange(files, store.Files.Count, store.Files.Count * store.Files.Count - 1);
        Assert.InRange(pages, store.Files.Count, store.Files.Count * store.Files.Sum(static f => f.Pages.Length) - 1);
    }

    /// <summary>What bounds a read is the rows it goes through, whichever of them the filter takes.</summary>
    [Fact]
    public void A_row_that_is_not_selected_was_gone_through_all_the_same()
    {
        var store  = NewStore(new Random(16), traces: 80, new PageSize(60, 1_000_000));
        var report = new TraceReadReport();
        var came   = ReadMany(new Store { Files = store.Files }, new TraceRead
        {
            TraceIds  = [.. store.Distinct.Select(static s => s.TraceId).Distinct()], FromNano = long.MinValue, ToNano = long.MaxValue,
            Predicate = new StatusPredicate(TraceQLOp.Eq, SpanStatusCode.Error),
        }, report);
        int rows = store.Files.Sum(static file => file.Pages.Where(static page => page.Errors > 0).Sum(static page => page.Rows));
        Assert.InRange(came.Count, 1, rows / 2);
        Assert.Equal(rows, report.RowsRead);
    }

    [Fact]
    public void A_read_of_many_traces_ends_where_its_rows_or_its_spans_do()
    {
        var store = NewStore(new Random(11), traces: 80, new PageSize(10, 4000));
        var ids   = store.Distinct.Select(static s => s.TraceId).Distinct().ToList();
        foreach (var read in new[]
        {
            new TraceRead { TraceIds = ids, FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = TruePredicate.Instance, MaxRows = 25 },
            new TraceRead { TraceIds = ids, FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = TruePredicate.Instance, MaxSpans = store.Hot.Length + store.Flushing.Length + 25 },
        })
        {
            var report = new TraceReadReport();
            var came   = ReadMany(store, read, report);
            Assert.Equal(TraceReadGaps.Limit, report.Gaps);
            Assert.InRange(came.Count, 1, store.Distinct.Count - 1);
            Assert.InRange(report.RowsRead, 25, 150);
        }
    }

    [Fact]
    public void For_a_row_per_trace_only_the_span_that_can_be_the_row_comes_with_its_attributes()
    {
        var store  = NewStore(new Random(12), traces: 80);
        var ids    = store.Distinct.Select(static s => s.TraceId).Distinct().ToList();
        var came   = ReadMany(store, new TraceRead { TraceIds = ids, FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = TruePredicate.Instance, WithAttributes = true, RowAttributesOnly = true }, new TraceReadReport());
        var spans  = store.Distinct.ToDictionary(static s => (s.TraceId, s.SpanId), static s => Text(s));
        int with   = 0;
        Assert.Equal(store.Distinct.Select(static s => Text(s, false)).Order(), came.Select(static s => Text(s, false)).Order());
        foreach (var trace in came.GroupBy(static s => s.TraceId))
        {
            var row = trace.Where(static s => s.ParentSpanId.IsEmpty).OrderBy(static s => s.StartTimeUnixNano).ThenByDescending(static s => s.DurationNanos).FirstOrDefault() ?? trace.MinBy(static s => s.StartTimeUnixNano)!;
            Assert.Equal(spans[(row.TraceId, row.SpanId)], Text(row));
            with += trace.Count(static s => s.AttributesBytes.Length > 0);
        }
        Assert.InRange(with, ids.Count / 2, came.Count / 2);
    }

    // ── A window in figures ─────────────────────────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void The_figures_of_a_window_are_those_of_its_spans(int seed)
    {
        var rng   = new Random(seed);
        var store = NewStore(rng, traces: 60);
        var truth = new SpanTruth(store.Spans);
        for (int ask = 0; ask < 60; ask++)
        {
            var (from, to) = Window(rng, store);
            using SpanFigures figures = new(), services = new();
            Read(read =>
            {
                foreach (var (into, withCalls) in new[] { (figures, true), (services, false) })
                {
                    WindowRead.AddFigures(store.Files, from, to, withCalls, into, read, static (_, ex) => throw ex);
                    UnflushedSpans.AddFigures(store.Flushing.InMemory(), from, to, into);
                    UnflushedSpans.AddFigures(store.Hot.InMemory(), from, to, into);
                }
                Unflushed(store, read).AddCalls(store.Flushing.InMemory(), store.Hot.InMemory(), from, to, figures, store.Files, read, store.Pools, static (_, ex) => throw ex);
            });
            var expected = truth.Figures(from, to);
            Assert.Equal(Lines(expected), Lines(SpanTruth.Said(figures)));
            Assert.Equal(Lines(OfServices(expected)), Lines(OfServices(SpanTruth.Said(services))));

            // A merge between two reads changes nothing they say, nor what is remembered of the traces.
            if (ask == 30) Merge(store, rng, new PageSize(20, 4000));
        }
    }

    private static Dictionary<(string From, string To), T> OfServices<T>(Dictionary<(string From, string To), T> figures) =>
        figures.Where(static f => f.Key.From == f.Key.To).ToDictionary();

    private static UnflushedSpans Unflushed(Store store, SpanReadSession read)
    {
        var unflushed = new UnflushedSpans();
        unflushed.Add(store.Flushing.InMemory());
        unflushed.Add(store.Hot.InMemory());
        unflushed.Join(store.Older, store.Files, read, store.Pools, static (_, ex) => throw ex);
        return unflushed;
    }

    // ── The volume of traces ────────────────────────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5, 7)]
    public void The_volume_has_each_trace_once_where_its_row_is(int seed, int numbers = 0)
    {
        var rng   = new Random(seed);
        var store = NewStore(rng, traces: 300, numbers: numbers);
        var unflushed = store.Hot.Concat(store.Flushing).Select(static s => s.TraceId).ToHashSet();
        var traces = store.Spans.GroupBy(static s => s.TraceId).Select(t =>
        {
            // A trace all in files is known by its ten seconds, and is said to be in the middle of them.
            long at = SpanTruth.RowStart(t);
            return (At: unflushed.Contains(t.Key) ? at : TraceGrid.CellOf(at) * TraceGrid.CellNanos + TraceGrid.CellNanos / 2, Failed: t.Any(static s => s.Status == SpanStatusCode.Error));
        }).ToList();
        for (int ask = 0; ask < 60; ask++)
        {
            var (from, to) = Window(rng, store);
            if (from == long.MinValue) (from, to) = (RandomSpans.Noon - 3_600_000_000_000L, RandomSpans.Noon + 7_200_000_000_000L);
            int columns = rng.Next(1, 200);
            var volume  = new VolumeColumns(from, to, columns);
            Read(read =>
            {
                using var grid = new TraceGrid();
                WindowRead.AddTraces(store.Files, from, to, grid, read, static (_, ex) => throw ex);
                foreach (var (cell, _) in grid) Assert.InRange(cell, TraceGrid.CellOf(from), TraceGrid.CellOf(to));     // a file may be of a day, and the window of an hour
                Unflushed(store, read).CountInto(grid, volume);
                volume.Add(grid);
            });

            var inside   = traces.Where(t => t.At >= from && t.At <= to).ToList();
            var expected = new double[columns];
            foreach (var (at, _) in inside) expected[Math.Min(columns - 1, (int)((decimal)(at - from) * columns / Math.Max(1, to - from)))]++;
            var said = volume.ToVolume();
            Assert.Equal((inside.Count, inside.Count(static t => t.Failed)), (said.TotalTraces, said.ErrorTraces));
            Assert.Equal(expected, said.TotalSparkline);
            Assert.Equal(said.ErrorTraces, said.ErrorSparkline.Sum());
        }
    }

    /// <summary>A trace that goes on is taken back from where a file has counted it. When that file has gone with its term less than nothing is left there, which is not taken off the others.</summary>
    [Fact]
    public void What_is_taken_back_of_a_file_that_is_gone_is_dropped()
    {
        using var grid = new TraceGrid();
        grid.Add(cell: 0, traces: 3,  failed: -1);
        grid.Add(cell: 1, traces: -2, failed: -1);
        grid.Add(cell: 2, traces: 4,  failed: 5);
        grid.Add(cell: 3, traces: 5,  failed: 2);
        var columns = new VolumeColumns(0, 4 * TraceGrid.CellNanos - 1, 4);
        columns.Add(grid);
        var volume = columns.ToVolume();
        Assert.Equal((12, 6), (volume.TotalTraces, volume.ErrorTraces));
        Assert.Equal(new double[] { 3, 0, 4, 5 }, volume.TotalSparkline);
        Assert.Equal(new double[] { 0, 0, 4, 2 }, volume.ErrorSparkline);
    }

    // ── The list of traces ─────────────────────────────────────────────

    /// <summary>A page of the list, which forgets what it can of the traces that are cut at once.</summary>
    /// <param name="reads">The list is told to end soon when it has read so many parts of files.</param>
    private static TraceListPage List(Store store, TraceListAsk ask, int reads = int.MaxValue, Func<SpanSegment, Exception, bool>? isLost = null)
    {
        TraceListPage page = default;
        using var soon = new CancellationTokenSource();
        Read(read =>
        {
            var unflushed = Unflushed(store, read).Traces;
            if (reads == 0) soon.Cancel();
            foreach (var file in store.Files) file.ReadingForTest = _ => { if (--reads == 0) soon.Cancel(); };
            using var list = new TraceListRead(ask, store.Files, unflushed, store.Pools, isLost ?? (static (_, ex) => throw ex)) { ForgetsAtOnceForTest = true };
            page = list.Read(soon.Token, default);
        });
        return page;
    }

    /// <summary>How many rows the list has in all, whatever its limit.</summary>
    /// <param name="reads">It is told to end soon when it has read so many parts of files.</param>
    private static TraceCount Count(Store store, TraceListAsk ask, int reads = int.MaxValue)
    {
        TraceCount count = default;
        using var soon = new CancellationTokenSource();
        Read(read =>
        {
            var unflushed = Unflushed(store, read).Traces;
            if (reads == 0) soon.Cancel();
            foreach (var file in store.Files) file.ReadingForTest = _ => { if (--reads == 0) soon.Cancel(); };
            using var list = new TraceListRead(ask, store.Files, unflushed, store.Pools, static (_, ex) => throw ex) { ForgetsAtOnceForTest = true };
            count = list.Count(soon.Token, default);
        });
        return count;
    }

    private static TraceListAsk Ask(Random rng, Store store) => SpanQuestions.Ask(rng, store.Spans);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7, 7)]
    public void The_list_has_the_newest_rows_asked_for(int seed, int numbers = 0)
    {
        var rng   = new Random(seed);
        var store = NewStore(rng, traces: 150, numbers: numbers);
        var rows  = new SpanTruth(store.Spans).Rows();
        int more  = 0, stopped = 0, cut = 0;
        for (int i = 0; i < 300; i++)
        {
            var ask      = Ask(rng, store);
            var expected = Asked(rows, ask);
            var page     = List(store, ask);
            AssertPage(rows, ask, page);
            more += page.Capped ? 1 : 0;

            // How many there are is not a matter of the limit. Told to end soon, it has counted some of them, and says that
            // there may be more.
            Assert.Equal(new TraceCount(expected.Count), Count(store, ask));
            var some = Count(store, ask, rng.Next(20));
            Assert.Equal(new TraceCount(some.Stopped ? some.Traces : expected.Count, some.Stopped), some);
            Assert.InRange(some.Traces, 0, expected.Count);
            cut += some.Traces > 0 && some.Traces < expected.Count ? 1 : 0;

            // Told to end soon, it gives all there is above the height it says, and nothing from below.
            var whole = page;
            page = List(store, ask, rng.Next(20));
            if (page.ScanFloorNano == whole.ScanFloorNano && page.Rows.Count == whole.Rows.Count) continue;        // it had come to its end before
            Assert.Equal(expected.Where(r => r.Start > page.ScanFloorNano).Select(static r => r.Line), page.Rows.Select(SpanTruth.Line));
            Assert.True(page.Capped && (Int128)ask.To - page.ScanFloorNano >= 1_000_000);
            stopped++;
        }
        log.WriteLine($"{store.Files.Count} files, {store.Files.Sum(static f => f.Pages.Length)} pages, {store.Files.Sum(static f => f.CutTraces)} cut traces; went on {more}, ended soon {stopped}, counted some {cut} of 300");
        Assert.True(more > 30 && stopped > 30 && cut > 10);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Asked_for_again_below_what_it_gave_the_list_comes_to_its_end_and_leaves_nothing_out(int seed)
    {
        var rng   = new Random(seed);
        var store = NewStore(rng, traces: 150);
        var rows  = new SpanTruth(store.Spans).Rows();
        for (int i = 0; i < 40; i++)
        {
            var  ask  = Ask(rng, store) with { Limit = 20 };
            var  came = new Dictionary<TraceId, TraceSummary>();
            var  full = new HashSet<long>();                           // times with as many rows as a page has, or more: all of them cannot be asked for
            long to   = ask.To;
            for (int asked = 0; to >= ask.From; asked++)
            {
                Assert.True(asked < 1000);
                var page = List(store, ask with { To = to }, rng.Next(2) == 0 ? rng.Next(8) : int.MaxValue);
                foreach (var row in page.Rows) came.TryAdd(row.TraceId, row);
                if (!page.Capped) break;
                Assert.True(page.ScanFloorNano < to || page.Rows.Count == ask.Limit);
                if (page.ScanFloorNano < to) to = page.ScanFloorNano;
                else full.Add(to--);
            }
            Assert.Equal(Asked(rows, ask).Where(r => !full.Contains(r.Start)).Select(static r => r.Line).Order(StringComparer.Ordinal),
                         came.Values.Where(r => !full.Contains(r.RootStartNano)).Select(SpanTruth.Line).Order(StringComparer.Ordinal));
        }
    }

    /// <summary>Of traces that begin at one instant those with the greater ids are the first, whichever of them are in no file yet, in one or in two.</summary>
    [Fact]
    public void Traces_of_one_instant_are_in_the_order_of_their_ids_wherever_they_lie()
    {
        const int Each = 3;
        foreach (int[] places in new int[][] { [0, 1, 2], [0, 2, 1], [1, 0, 2], [1, 2, 0], [2, 0, 1], [2, 1, 0] })
        {
            var store = new Store();
            var (none, one, two) = (Some(places[0]), Some(places[1]), Some(places[2]));
            Flush([.. one.Select(static id => At(id, 0)), .. two.Select(static id => At(id, 0))]);
            Flush([.. two.Select(static id => At(id, 1_000_000_000L))]);
            store.Hot = [.. none.Select(static id => At(id, 0))];
            store.Spans.AddRange(store.Hot);
            var rows = new SpanTruth(store.Spans).Rows();
            Assert.Equal(3 * Each, rows.Count);
            for (int limit = 1; limit <= rows.Count + 1; limit++)
            {
                var ask = new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, limit);
                AssertPage(rows, ask, List(store, ask));
            }

            void Flush(List<SpanRecord> spans)
            {
                store.Spans.AddRange(spans);
                store.Files.Add(this.Flush(store, spans, new PageSize(40, 100_000)));
                NewestFirst(store);
            }
        }

        static ulong[] Some(int place) => [.. Enumerable.Range(1, Each).Select(i => (ulong)(place * Each + i))];

        static SpanRecord At(ulong trace, long after) => new()
        {
            TraceId = new TraceId(80, trace), SpanId = new SpanId((ulong)after + 1), ParentSpanId = new SpanId(after == 0 ? 0UL : 1UL), StartTimeUnixNano = RandomSpans.Noon + after,
            DurationNanos = 5, Name = "n", ServiceName = "shop",
        };
    }

    /// <summary>All of a trace may have started at one instant and lie in several files: what the newest of them says of it is known before the row of an older one is taken.</summary>
    [Fact]
    public void A_trace_of_one_instant_in_several_files_is_one_row()
    {
        var store = new Store();
        for (ulong i = 1; i <= 6; i++)
        {
            List<SpanRecord> spans =
            [
                new()
                {
                    TraceId = new TraceId(81, 1), SpanId = new SpanId(i), ParentSpanId = new SpanId(i == 1 ? 0UL : 1UL), StartTimeUnixNano = RandomSpans.Noon,
                    DurationNanos = i == 1 ? 50 : 5, Name = "n", ServiceName = "shop",
                },
            ];
            store.Spans.AddRange(spans);
            store.Files.Add(Flush(store, spans, new PageSize(40, 100_000)));
            NewestFirst(store);
            var row = Assert.Single(List(store, new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, 10)).Rows);
            Assert.Equal(i, row.SpanCount);
        }

        // The file with its root has gone with its term, and no page is read for what is asked of that: there are the outlines alone, one after another.
        store.Files.RemoveAt(store.Files.FindIndex(static f => f.Outlines.Length == 0));
        foreach (var files in new[] { store.Files.ToList(), store.Files.AsEnumerable().Reverse().ToList() })
        {
            store.Files.Clear();
            store.Files.AddRange(files);
            var ask = new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, 50, null, 10);
            Assert.All(store.Files, f => Assert.False(ask.May(in f.Pages[0])));
            Assert.Equal(6u, Assert.Single(List(store, ask).Rows).SpanCount);
        }
    }

    /// <summary>
    /// Parts of a trace that came with more than a day between them do not know of each other: no file is looked
    /// into from so far away. On one page of the list they are one row all the same, where the root is, and the
    /// rows of others keep their order around it.
    /// </summary>
    [Fact]
    public void Parts_of_a_trace_that_know_nothing_of_each_other_are_one_row_of_a_page()
    {
        const long Day = TraceJoin.WithinNanos;
        var made  = new RandomSpans(12);
        var store = new Store();
        for (int day = 0; day < 3; day++)
        {
            // Two traces go on every day, one with its root on the last and one with it on the first; and others of one time with them.
            long at    = RandomSpans.Noon + day * (Day + 60_000_000_000L);
            var  spans = made.Next(5, at, 1);
            spans.Add(Part(1, day, at, isRoot: day == 2));
            spans.Add(Part(2, day, at, isRoot: day == 0));
            spans.AddRange(Enumerable.Range(3, 4).Select(t => Part((ulong)(day * 10 + t), 0, at, isRoot: true)));
            Add(spans);
            Add(made.Next(2, at + Day + 30_000_000_000L, 1));               // and so that of the day before is not of the last day any more
        }
        Assert.All(store.Files, static f => Assert.Empty(f.Outlines));

        var page = List(store, new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, 100));
        Assert.Equal(new SpanTruth(store.Spans).Rows().Select(static r => r.Line), page.Rows.Select(SpanTruth.Line));
        Assert.Equal((false, false), (page.Capped, page.Unreadable));

        void Add(List<SpanRecord> spans)
        {
            store.Spans.AddRange(spans);
            store.Files.Add(Flush(store, spans, new PageSize(40, 100_000)));
            NewestFirst(store);
        }

        static SpanRecord Part(ulong trace, int part, long at, bool isRoot) => new()
        {
            TraceId = new TraceId(80, trace), SpanId = new SpanId((ulong)part + 1), ParentSpanId = new SpanId(isRoot ? 0UL : 99UL), StartTimeUnixNano = at,
            DurationNanos = 5, Name = "part " + part, ServiceName = "service-" + part,
        };
    }

    /// <summary>
    /// The same where some of the parts were cut themselves and have outlines, and where the last of them is in no file yet. A list of
    /// all the time has one row with everything; one of a day has the part of that day, whatever is said of the others; and on the pages of
    /// one that is read on and on each part has one row, and each span is counted once.
    /// </summary>
    [Fact]
    public void What_is_said_of_one_part_of_a_trace_is_not_said_of_the_others()
    {
        const long Day = TraceJoin.WithinNanos;
        int[] sizes    = [4, 6, 3];
        for (int cut = 0; cut < 8; cut++)
            foreach (bool unflushed in new[] { false, true })
            {
                string what = $"cut {cut}, the last {(unflushed ? "not " : "")}flushed";
                var store   = new Store();
                var parts   = new List<SpanRecord>[3];
                for (int day = 0; day < 3; day++)
                {
                    // The spans of the trace have rows of others between them.
                    long at    = RandomSpans.Noon + day * (Day + 60_000_000_000L);
                    parts[day] = [.. Enumerable.Range(0, sizes[day]).Select(i => One(i, day, at + i * 900_000_000L, isRoot: day == cut % 3 && i == 1)),
                                  .. Enumerable.Range(1, 20).Select(i => One(0, 100 * (day + 1) + i, at + i * 200_000_000L + 7, isRoot: true))];
                    var others = new RandomSpans(cut * 10 + day).Next(3, at - 1000, 1);
                    parts[day].AddRange(others);
                    store.Spans.AddRange(parts[day]);
                    if (day == 2 && unflushed)
                    {
                        store.Hot = [.. parts[day]];
                        break;
                    }
                    if ((cut >> day & 1) != 0)
                    {
                        Add([.. parts[day].Take(2)]);
                        Add([.. parts[day].Skip(2)]);
                    }
                    else Add(parts[day]);
                    var later = new RandomSpans(cut * 10 + day + 5).Next(2, at + Day + 30_000_000_000L, 1);      // and so that this day is not the last any more
                    store.Spans.AddRange(later);
                    Add(later);
                }
                Assert.Equal(System.Numerics.BitOperations.PopCount((uint)(unflushed ? cut & 3 : cut)), store.Files.Sum(static f => f.CutTraces));

                var ask = new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, 100);
                Same(store.Spans, ask);
                var counted = new Dictionary<TraceId, long>();
                var ofParts = new List<int>();
                for (var page = List(store, ask with { Limit = 4 }); ; page = List(store, ask with { Limit = 4, To = page.ScanFloorNano }))
                {
                    foreach (var row in page.Rows)
                    {
                        if (page.Capped && row.RootStartNano <= page.ScanFloorNano) continue;
                        counted[row.TraceId] = counted.GetValueOrDefault(row.TraceId) + row.SpanCount;
                        if (row.TraceId.Equals(new TraceId(80, 1))) ofParts.Add((int)row.SpanCount);
                    }
                    if (!page.Capped) break;
                }
                Assert.Equal(store.Spans.CountBy(static s => s.TraceId.ToString()).OrderBy(static t => t.Key).Select(static t => $"{t.Key}: {t.Value}"), counted.OrderBy(static t => t.Key.ToString()).Select(static t => $"{t.Key}: {t.Value}"));
                Assert.True(sizes.Reverse().SequenceEqual(ofParts), $"{what}: rows of {string.Join(", ", ofParts)}");
                for (int day = 0; day < 3; day++)
                    Same(parts[day], ask with { From = parts[day].Min(static s => s.StartTimeUnixNano), To = parts[day].Max(static s => s.StartTimeUnixNano) });

                void Same(List<SpanRecord> of, TraceListAsk asked) =>
                    Assert.True(Asked(new SpanTruth(of).Rows(), asked).Take(asked.Limit).Select(static r => r.Line).SequenceEqual(List(store, asked).Rows.Select(SpanTruth.Line)), $"{what}, {asked}");

                void Add(List<SpanRecord> spans)
                {
                    store.Files.Add(Flush(store, spans, new PageSize(40, 100_000)));
                    NewestFirst(store);
                }
            }

        static SpanRecord One(int id, int part, long at, bool isRoot) => new()
        {
            TraceId = new TraceId(80, part < 10 ? 1UL : (ulong)part), SpanId = new SpanId((ulong)(part * 10 + id + 1)), ParentSpanId = new SpanId(isRoot ? 0UL : 99UL), StartTimeUnixNano = at,
            DurationNanos = 5, Name = "part " + part, ServiceName = "service-" + part,
        };
    }

    /// <summary>
    /// With thousands of traces that are cut the list forgets those it has come by. Of a trace of two parts it has come by the later one long before the other: that one is
    /// known until its own first span is reached. And a part after the end of the window is known to the last, for a page may have some of it beside what is of the window.
    /// </summary>
    [Fact]
    public void A_part_of_a_trace_is_known_until_the_list_has_come_by_it_though_a_later_part_is_forgotten()
    {
        const long Ms = 1_000_000, Minute = 60_000 * Ms, Day = TraceJoin.WithinNanos + 5 * Minute;
        var store = new Store();
        for (int day = 0; day < 2; day++)
        {
            // Each trace has a span in both flushes. Those of days start before all others of their day, and go on after them; the second of the two went on only on the last day.
            for (int flush = 0; flush < 2; flush++)
                Add([One(1, RandomSpans.Noon + day * Day + flush * (Minute + 6_000 * Ms)),
                     .. day == 1 || flush == 0 ? [One(90_000, RandomSpans.Noon + day * Day + flush * (Minute + 7_000 * Ms) + 1)] : Array.Empty<SpanRecord>(),
                     .. Enumerable.Range(1, 4_200 + 200 * (1 - day)).Select(t => One((ulong)(day * 10_000 + t + 1), RandomSpans.Noon + day * Day + flush * Minute + t * Ms))]);
            if (day == 0) Add([One(99_999, RandomSpans.Noon + Day - Minute)]);                         // and so the first day is not the last any more
        }
        Assert.Equal([0L, 4_401, 0, 0, 4_202], store.Files.OrderBy(static f => f.Facts.Written).Select(static f => f.CutTraces));

        var page = List(store, new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, 20_000));
        Assert.Equal(new SpanTruth(store.Spans).Rows().Select(static r => r.Line), page.Rows.Select(SpanTruth.Line));

        // The first day alone, when a page of a merged file has what the traces of days have of either.
        var first = store.Files.FindAll(static f => f.Facts.Starts.From < RandomSpans.Noon + Day / 2);
        long to   = first.Max(static f => f.Facts.Starts.To);
        Assert.Equal(2, first.Count);
        var some = store.Files.FindAll(static f => f.CutTraces == 0 && f.Facts.Spans > 1);
        Assert.Equal(2, some.Count);
        store.Files.RemoveAll(some.Contains);
        store.Files.Add(Held(SpanSegmentMerge.Write(Path.Combine(_dir, "of-two-days.trc"), some, [], null, zstdQuality: 1, new PageSize(20_000, 1 << 24))));
        NewestFirst(store);
        Assert.Single(store.Files[0].Pages);
        page = List(store, new TraceListAsk(long.MinValue, to, null, null, null, null, null, 20_000));
        Assert.Equal(new SpanTruth(store.Spans.FindAll(s => s.StartTimeUnixNano <= to)).Rows().Select(static r => r.Line), page.Rows.Select(SpanTruth.Line));

        void Add(List<SpanRecord> spans)
        {
            store.Spans.AddRange(spans);
            store.Files.Add(Flush(store, spans, new PageSize(4_000, 1 << 20)));
            NewestFirst(store);
        }

        static SpanRecord One(ulong trace, long at) => new()
        {
            TraceId = new TraceId(81, trace), SpanId = new SpanId((ulong)at), ParentSpanId = default, StartTimeUnixNano = at, DurationNanos = 5, Name = "one", ServiceName = "service",
        };
    }

    /// <summary>
    /// A page of the window has spans of a trace that started after its end, and are of another part of it: what is said of that part is read with thousands of others of its time, and is not
    /// forgotten though the list is below all that.
    /// </summary>
    [Fact]
    public void A_part_after_the_window_is_not_in_its_row()
    {
        const long Ms = 1_000_000, Minute = 60_000 * Ms;
        long first = RandomSpans.Noon, second = first + TraceJoin.WithinNanos + 10 * Minute;
        var store = new Store();
        Add([One(1, first), .. Enumerable.Range(2, 10).Select(t => One((ulong)t, first + t * Ms))]);
        Add([One(99_999, second - 5 * Minute)]);
        for (int flush = 0; flush < 2; flush++)
            Add([One(1, second + flush * Minute), One(1, second + flush * Minute + 5_000 * Ms), .. Enumerable.Range(1, 4_200).Select(t => One((ulong)(10_000 + t), second + flush * Minute + t * Ms))]);
        Assert.Equal([0L, 0, 0, 4_201], store.Files.OrderBy(static f => f.Facts.Written).Select(static f => f.CutTraces));

        var some = store.Files.FindAll(static f => f.CutTraces == 0 && f.Facts.Spans > 1);
        store.Files.RemoveAll(some.Contains);
        store.Files.Add(Held(SpanSegmentMerge.Write(Path.Combine(_dir, "of-both.trc"), some, [], null, zstdQuality: 1, new PageSize(20_000, 1 << 24))));
        NewestFirst(store);
        Assert.Single(store.Files, static f => f.Facts.Spans == 4_213);
        long to  = first + Minute;
        var page = List(store, new TraceListAsk(long.MinValue, to, null, null, null, null, null, 100));
        Assert.Equal(new SpanTruth(store.Spans.FindAll(s => s.StartTimeUnixNano <= to)).Rows().Select(static r => r.Line), page.Rows.Select(SpanTruth.Line));

        void Add(List<SpanRecord> spans)
        {
            store.Spans.AddRange(spans);
            store.Files.Add(Flush(store, spans, new PageSize(4_000, 1 << 20)));
            NewestFirst(store);
        }

        static SpanRecord One(ulong trace, long at) => new()
        {
            TraceId = new TraceId(81, trace), SpanId = new SpanId((ulong)at), ParentSpanId = default, StartTimeUnixNano = at, DurationNanos = 5, Name = "one", ServiceName = "service",
        };
    }

    // ── What cannot be read ──────────────────────────────────────────────

    /// <summary>Puts in place of one file of the store a copy with a byte changed at <paramref name="at"/> of it.</summary>
    private SpanSegment Damage(Store store, int file, Func<SpanSegment, long> at)
    {
        var    whole = store.Files[file];
        byte[] bytes = File.ReadAllBytes(whole.FilePath);
        bytes[at(whole)] ^= 0x10;
        string path = Path.Combine(_dir, $"{_named++}.trc");
        File.WriteAllBytes(path, bytes);
        return store.Files[file] = Open(path);
    }

    /// <summary>The spans of the store without those that only the page has.</summary>
    private static List<SpanRecord> Without(Store store, SpanSegment file, int page, List<SpanRecord> ofPage)
    {
        var kept = store.Hot.Concat(store.Flushing).ToList();
        Read(read =>
        {
            foreach (var other in store.Files)
                for (int p = 0; p < other.Pages.Length; p++)
                {
                    var into  = other == file && p == page ? ofPage : kept;
                    var open  = other.OpenPage(p, read);
                    var first = open.FirstRows;
                    for (int t = 0; t + 1 < first.Length; t++)
                        for (int row = first[t]; row < first[t + 1]; row++) into.Add(open.ReadSpan(row, t, null, more: SpanMorePart.Whole));
                }
        });
        return kept;
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    public void A_page_that_cannot_be_read_costs_its_own_spans_and_is_said(int seed, bool forGood)
    {
        var rng   = new Random(seed);
        var store = NewStore(rng, traces: 80, new PageSize(12, 4000));
        int file  = rng.Next(store.Files.Count), page = rng.Next(store.Files[file].Pages.Length);
        var lost  = new List<SpanRecord>();
        var kept  = Without(store, store.Files[file], page, lost).DistinctBy(static s => (s.TraceId, s.SpanId)).ToList();
        lost      = lost.ExceptBy(kept.Select(static s => (s.TraceId, s.SpanId)), static s => (s.TraceId, s.SpanId)).ToList();
        if (forGood) Damage(store, file, f => f.Pages[page].Offset + 9);         // where whoever reads the page looks, whatever it is after
        else store.Files[file].ReadingForTest = at => { if (at == store.Files[file].Pages[page].Offset) throw new IOException("not now"); };
        ref var entry = ref store.Files[file].Pages[page];
        Type fault    = forGood ? typeof(InvalidDataException) : typeof(IOException);

        // The scan goes on past the page, and says how high it reached.
        var (came, floor) = Scan(store, new SpanScan { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = TruePredicate.Instance, Limit = 100_000 }, (its, floor, top, ex) =>
        {
            Assert.IsType(fault, ex);
            Assert.Same(store.Files[file], its);
            if (forGood) floor.MetUnreadable(top);
            else floor.StoppedAbove(top, SpanScanStop.Fault);
        });
        Assert.Equal(entry.Starts.To, forGood ? floor.UnreadableAboveNano : floor.RetryAboveNano);
        Assert.Equal(Texts(kept), Texts(came));

        // A trace by its id lacks what it had there.
        Read(read =>
        {
            foreach (var id in lost.Select(static s => s.TraceId).Distinct())
            {
                var spans  = new EarliestSpans(1000);
                int faults = 0;
                foreach (var span in store.Hot.Concat(store.Flushing))
                    if (span.TraceId.Equals(id) && spans.Takes(span.SpanId, span.StartTimeUnixNano, span.DurationNanos)) spans.Add(span);
                TracePages.ReadTrace(id, store.Files, spans, read, store.Pools, (at, ex) =>
                {
                    Assert.IsType(fault, ex);
                    Assert.Same(store.Files[file], at);
                    faults++;
                });
                Assert.Equal(1, faults);
                Assert.Equal(Texts(kept.Where(s => s.TraceId.Equals(id))), Texts(spans.Take()));
            }
        });

        // And of many it is said which may lack some.
        var may  = new HashSet<TraceId>();
        var many = ReadMany(store, new TraceRead { TraceIds = store.Distinct.Select(static s => s.TraceId).Distinct().ToList(), FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = TruePredicate.Instance, WithAttributes = true },
                            new TraceReadReport(), (_, _, ids) => may.UnionWith(ids!));
        Assert.Equal(Texts(kept), Texts(many));
        Assert.Superset(lost.Select(static s => s.TraceId).ToHashSet(), may);
        Assert.InRange(may.Count, 1, entry.Traces);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    [InlineData(6, false)]
    public void The_list_goes_on_past_what_it_cannot_read_and_says_so(int seed, bool forGood)
    {
        var rng   = new Random(seed);
        var store = NewStore(rng, traces: 80, new PageSize(12, 4000));
        var rows  = new SpanTruth(store.Spans).Rows();
        var ask   = new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, 1000);
        for (int file = 0; file < store.Files.Count; file++)
        {
            // A page: its rows are missing, and no other.
            var at    = store.Files[file];
            int page  = rng.Next(at.Pages.Length);
            var there = new HashSet<TraceId>();
            Read(read => { foreach (var id in at.OpenPage(page, read).TraceIds) there.Add(id); });
            long top  = at.Pages[page].RowStarts.To;
            var said  = WithFault(f => f.Pages[page].Offset + (forGood ? 9 : 0));
            var came  = said.Rows.Select(SpanTruth.Line).ToHashSet();
            Assert.Equal((forGood, !forGood, forGood ? long.MinValue : top + 1, long.MinValue), (said.Unreadable, said.Capped, said.ScanFloorNano, said.StopFloorNano));
            Assert.All(rows, r => Assert.True(came.Contains(r.Line) || there.Contains(r.Id)));
            Assert.Equal(said.Rows.Count, came.Intersect(rows.Select(static r => r.Line)).Count());

            // A block of outlines: its traces are in the list with what their pages have, each once. It is asked for when the list comes to it, or to a page of its
            // time before that, and above there each row is right.
            if (at.Outlines.Length == 0) continue;
            var block = at.Outlines[rng.Next(at.Outlines.Length)];
            said = WithFault(_ => block.Offset + (forGood ? block.Length / 2 : 0));
            Assert.Equal((forGood, !forGood), (said.Unreadable, said.Capped));
            if (forGood) Assert.Equal(long.MinValue, said.ScanFloorNano);
            else
            {
                long height  = said.ScanFloorNano - 1;
                long highest = store.Files.SelectMany(static f => f.Pages).Where(p => p.Starts.Overlaps(block.Starts.From, block.Starts.To)).Max(static p => p.RowStarts.To);
                Assert.InRange(height, block.Starts.To, Math.Max(block.Starts.To, highest));
                Assert.Equal(rows.Where(r => r.Start > height).Select(static r => r.Line), said.Rows.Where(r => r.RootStartNano > height).Select(SpanTruth.Line));
            }
            Assert.Equal(rows.Select(static r => r.Id.ToString()).Order(), said.Rows.Select(static r => r.TraceId.ToString()).Order());
            Assert.True(said.Rows.Zip(said.Rows.Skip(1)).All(static p => p.First.RootStartNano >= p.Second.RootStartNano));

            TraceListPage WithFault(Func<SpanSegment, long> where)
            {
                long offset = where(at);
                store.Older = new OlderParts();
                TraceListPage page = default;
                Read(read =>
                {
                    var unflushed = Unflushed(store, read).Traces;
                    if (forGood) Damage(store, file, _ => offset);
                    else at.ReadingForTest = o => { if (o == offset) throw new IOException("not now"); };
                    using var list = new TraceListRead(ask, store.Files, unflushed, store.Pools, (f, ex) =>
                    {
                        Assert.Same(store.Files[file], f);
                        Assert.Equal(forGood, ex is InvalidDataException);
                        return forGood;
                    });
                    page = list.Read(default, default);

                    // What is counted has the rows that came, and says the same of the others.
                    using var tally = new TraceListRead(ask, store.Files, unflushed, store.Pools, (_, _) => forGood);
                    Assert.Equal(new TraceCount(page.Rows.Count, Stopped: false, page.Capped, page.Unreadable), tally.Count(default, default));
                });
                at.ReadingForTest = null;
                store.Files[file] = at;
                return page;
            }
        }
    }

    /// <summary>A trace of one span in a file of its own, <paramref name="minute"/> minutes after noon.</summary>
    private void FlushOne(Store store, int minute, string service, short http)
    {
        List<SpanRecord> spans =
        [
            new()
            {
                TraceId = new TraceId(82, (ulong)minute + 1), SpanId = new SpanId(1), StartTimeUnixNano = RandomSpans.Noon + minute * 60_000_000_000L,
                DurationNanos = 5, Name = "n", ServiceName = service, HttpStatusCode = http,
            },
        ];
        store.Spans.AddRange(spans);
        store.Files.Add(Flush(store, spans, new PageSize(40, 100_000)));
        NewestFirst(store);
    }

    /// <summary>
    /// Of several places that could not be read just now the highest says above where the list is whole: what it has at that height and below may lack something. Where it has ended itself is said beside it.
    /// </summary>
    [Fact]
    public void Where_the_list_is_whole_is_said_by_the_highest_place_that_was_not_read()
    {
        var store = new Store();
        for (int i = 0; i < 6; i++) FlushOne(store, i, "shop", 200);
        foreach (int i in new[] { 1, 2, 4 })
        {
            var file = store.Files[i];
            file.ReadingForTest = at => { if (at == file.Pages[0].Offset) throw new IOException("not now"); };
        }
        AssertHas([5, 2, 0], end: null, List(10));
        AssertHas([5, 2],    end: 2,    List(2));                              // there are more
        using var soon = new CancellationTokenSource();
        store.Files[3].ReadingForTest = _ => soon.Cancel();
        AssertHas([5, 2],    end: 1,    List(10, soon.Token));

        TraceListPage List(int limit, CancellationToken soon = default)
        {
            using var list = new TraceListRead(new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, limit), store.Files, new Dictionary<TraceId, TraceOutline>(), store.Pools, static (_, _) => false);
            return list.Read(soon, default);
        }

        void AssertHas(long[] rows, int? end, TraceListPage page)
        {
            Assert.Equal((true, At(4) + 1, end is { } minute ? At(minute) : long.MinValue, false), (page.Capped, page.ScanFloorNano, page.StopFloorNano, page.Unreadable));
            Assert.Equal(rows, page.Rows.Select(static r => (r.RootStartNano - RandomSpans.Noon) / 60_000_000_000L));
        }

        static long At(int minute) => RandomSpans.Noon + minute * 60_000_000_000L;
    }

    /// <summary>A rule asks how many traces there are at every check, and there may be a hundred thousand: nothing is made for one that is only counted.</summary>
    [Fact]
    public void A_count_makes_nothing_for_a_trace()
    {
        const int Traces = 20_000;
        var store = new Store();
        store.Files.Add(Flush(store, [.. Enumerable.Range(1, Traces).Select(static t => new SpanRecord
        {
            TraceId = new TraceId(84, (ulong)t), SpanId = new SpanId(1), StartTimeUnixNano = RandomSpans.Noon + t * 1_000_000L, DurationNanos = 5, Name = "n", ServiceName = "shop",
        })], new PageSize(8_000, 1 << 20)));
        Assert.Equal(Traces, Count());

        var counting = AllocationWindows.Measure(below: 8 * Traces, _ => Count());
        log.WriteLine($"{Traces:N0} traces on {store.Files[0].Pages.Length} pages: {counting}");
        Assert.InRange(counting.Fewest, 0, 8 * Traces - 1);

        long Count()
        {
            using var list = new TraceListRead(new TraceListAsk(long.MinValue, long.MaxValue, "shop", null, null, null, null, 10), store.Files, new Dictionary<TraceId, TraceOutline>(), store.Pools, static (_, ex) => throw ex);
            return list.Count(default, default).Traces;
        }
    }

    /// <summary>There is no time above the last there is: what was refused there is said by that one.</summary>
    [Fact]
    public void A_place_at_the_end_of_time_that_was_not_read_is_said()
    {
        var store = new Store();
        FlushOne(store, 0, "shop", 200);
        var last = Flush(store, [new SpanRecord { TraceId = new TraceId(83, 1), SpanId = new SpanId(1), StartTimeUnixNano = long.MaxValue, DurationNanos = 5, Name = "n", ServiceName = "shop" }], new PageSize(40, 100_000));
        store.Files.Insert(0, last);
        last.ReadingForTest = _ => throw new IOException("not now");
        using var list = new TraceListRead(new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, 10), store.Files, new Dictionary<TraceId, TraceOutline>(), store.Pools, static (_, _) => false);
        var page = list.Read(default, default);
        Assert.Equal((1, true, long.MaxValue), (page.Rows.Count, page.Capped, page.ScanFloorNano));
    }

    /// <summary>A page is read when it may have each of the things that are asked for, and not when it lacks one of them.</summary>
    [Theory]
    [InlineData("shop", 500, "2")]
    [InlineData("bank", 500, "1")]
    [InlineData("bank", 200, "3")]
    [InlineData("post", 500, "")]
    [InlineData("shop", 404, "")]
    public void The_list_reads_the_pages_alone_that_may_have_all_it_is_asked_for(string service, int http, string read)
    {
        var store = new Store();
        FlushOne(store, 0, "shop", 200);
        FlushOne(store, 1, "bank", 500);
        FlushOne(store, 2, "shop", 500);
        FlushOne(store, 3, "bank", 200);
        var opened = new List<long>();
        foreach (var file in store.Files)
            file.ReadingForTest = at => { if (at == file.Pages[0].Offset) opened.Add((file.Facts.Starts.From - RandomSpans.Noon) / 60_000_000_000L); };
        TraceListPage page = default;
        Read(session =>
        {
            var ask = new TraceListAsk(long.MinValue, long.MaxValue, service, null, null, null, null, 10, new HttpStatusRange(http, http));
            using var list = new TraceListRead(ask, store.Files, new Dictionary<TraceId, TraceOutline>(), store.Pools, static (_, ex) => throw ex);
            page = list.Read(default, default);
        });
        Assert.Equal(read, string.Join(' ', opened));
        Assert.Equal(read.Length, page.Rows.Count);
    }

    [Fact]
    public void A_damaged_index_costs_nothing_but_the_reading_of_its_page()
    {
        var rng   = new Random(3);
        var store = NewStore(rng, traces: 80, new PageSize(12, 4000));
        for (int file = 0; file < store.Files.Count; file++)
            for (int page = 0; page < store.Files[file].Pages.Length; page++) Damage(store, file, f => f.Pages[page].IndexOffset + f.Pages[page].IndexLength / 2);
        var rows = new SpanTruth(store.Spans).Rows();
        for (int i = 0; i < 100; i++)
        {
            var filter    = Filter(rng, 2);
            var evaluator = new SpanPredicateEvaluator(filter);
            var (came, _) = Scan(store, new SpanScan { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = filter, Limit = 100_000 });
            Assert.Equal(Texts(store.Distinct.Where(s => evaluator.Evaluate(s) == true)), Texts(came));

            var ask = Ask(rng, store);
            Assert.Equal(Asked(rows, ask).Take(ask.Limit).Select(static r => r.Line), List(store, ask).Rows.Select(SpanTruth.Line));
        }
    }

    /// <summary>
    /// A file from before the events were filed has indexes that say nothing of them: its pages are read for a question about them, and the spans found
    /// that have what it asks for. So they are once a merge has taken such pages over as they lie.
    /// </summary>
    [Fact]
    public void Pages_whose_indexes_know_nothing_of_the_events_are_read_for_them()
    {
        var rng   = new Random(7);
        var size  = new PageSize(12, 4000);
        var store = NewStore(rng, traces: 80, size);
        for (int file = 0; file < store.Files.Count; file++)
            if (file % 3 != 0) ForgetEvents(store, file);
        AssertFound();
        for (int i = 0; i < 6; i++) Merge(store, rng, size);
        AssertFound();

        void AssertFound()
        {
            var (ofOthers, all) = (0, 0);
            Read(read =>
            {
                foreach (var file in store.Files)
                    for (int page = 0; page < file.Pages.Length; page++, all++) ofOthers += file.OpenIndex(page, read).KnowsMore ? 0 : 1;
            });
            Assert.InRange(ofOthers, 5, all - 5);
            foreach (string filter in new[]
            {
                "event:name = exception", "event:name != nil", "event:name = nil", "event:name = nobody", "event.key.1 > 20000", "event.exception.message =~ \"The bank.*\"", "statusMessage != nil", "event.nobody = 1",
                "event:name = exception && status = error", "!(event:name = exception)", "event:name = exception || duration > 1s",
            })
            {
                var predicate = TraceQLParser.Parse($"{{ {filter} }}");
                var evaluator = new SpanPredicateEvaluator(predicate);
                var (came, _) = Scan(store, new SpanScan { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = predicate, Limit = 100_000 });
                Assert.Equal(Texts(store.Distinct.Where(s => evaluator.Evaluate(s) == true)), Texts(came));
            }
        }
    }

    /// <summary>Puts in place of one file of the store the same with indexes that say of the events what another build would.</summary>
    private void ForgetEvents(Store store, int file)
    {
        var    whole = store.Files[file];
        byte[] bytes = File.ReadAllBytes(whole.FilePath);
        foreach (var page in whole.Pages)
        {
            int    at    = (int)page.IndexOffset;
            byte[] index = SpanColumnFilterTests.WithMoreOf(bytes[at..(at + page.IndexLength)], SpanPageIndex.MoreVersion + 1);
            Assert.Equal(page.IndexLength, index.Length);
            index.CopyTo(bytes, at);
        }
        string path = Path.Combine(_dir, $"{_named++}.trc");
        File.WriteAllBytes(path, bytes);
        store.Files[file] = Open(path);
    }

    [Fact]
    public void Figures_that_cannot_be_read_are_not_counted_in_part()
    {
        var store = NewStore(new Random(5), traces: 80, new PageSize(12, 4000));
        store.Hot = store.Flushing = [];
        for (int file = 0; file < store.Files.Count; file++)
        {
            var at = store.Files[file];
            foreach (var part in new[] { SegmentPart.Figures, SegmentPart.LateCalls, SegmentPart.Grid })
            {
                var (offset, length) = at.PlaceOf(part);
                if (length == 0) continue;
                using SpanFigures all = new(), without = new(), damaged = new();
                using TraceGrid allCells = new(), withoutCells = new(), damagedCells = new();
                Read(read =>
                {
                    WindowRead.AddFigures(store.Files, long.MinValue, long.MaxValue, true, all, read, static (_, ex) => throw ex);
                    WindowRead.AddTraces(store.Files, long.MinValue, long.MaxValue, allCells, read, static (_, ex) => throw ex);
                    int faults = 0;
                    at.ReadingForTest = o => { if (o == offset) throw new IOException("not now"); };
                    WindowRead.AddFigures(store.Files, long.MinValue, long.MaxValue, true, without, read, (f, _) => { Assert.Same(at, f); faults++; });
                    WindowRead.AddTraces(store.Files, long.MinValue, long.MaxValue, withoutCells, read, (f, _) => { Assert.Same(at, f); faults++; });
                    at.ReadingForTest = null;
                    Damage(store, file, _ => offset + length / 2);
                    WindowRead.AddFigures(store.Files, long.MinValue, long.MaxValue, true, damaged, read, (_, ex) => { Assert.IsType<InvalidDataException>(ex); faults++; });
                    WindowRead.AddTraces(store.Files, long.MinValue, long.MaxValue, damagedCells, read, (_, ex) => { Assert.IsType<InvalidDataException>(ex); faults++; });
                    store.Files[file] = at;
                    Assert.Equal(2, faults);
                });
                Assert.Equal(Lines(SpanTruth.Said(without)), Lines(SpanTruth.Said(damaged)));
                Assert.Equal(SpanTruth.Said(withoutCells), SpanTruth.Said(damagedCells));
                if (part == SegmentPart.Grid) Assert.NotEqual(SpanTruth.Said(allCells), SpanTruth.Said(damagedCells));
                else Assert.NotEqual(Lines(SpanTruth.Said(all)), Lines(SpanTruth.Said(damaged)));
            }
        }
    }

    [Fact]
    public void What_the_files_have_of_a_trace_is_looked_for_once_and_again_after_a_fault_that_goes_by()
    {
        var store = NewStore(new Random(21), traces: 120, new PageSize(12, 4000));
        Assert.NotEmpty(store.Hot);
        int reads = 0;
        foreach (var file in store.Files) file.ReadingForTest = _ => reads++;
        var truth = new SpanTruth(store.Spans);
        Read(read =>
        {
            Join(static (_, ex) => throw ex);
            int first = reads;
            Assert.True(first > 0);
            Join(static (_, ex) => throw ex);
            Assert.Equal(first, reads);                                       // nothing is read again

            store.Older = new OlderParts();
            foreach (var file in store.Files) file.ReadingForTest = _ => { reads++; throw new IOException("not now"); };
            int faults = 0;
            Assert.ThrowsAny<Exception>(() => Join((_, _) => faults++));       // its rows are not whole
            Assert.True(faults > 0);
            foreach (var file in store.Files) file.ReadingForTest = _ => reads++;
            Join(static (_, ex) => throw ex);

            void Join(Action<SpanSegment, Exception> unread)
            {
                var unflushed = new UnflushedSpans();
                unflushed.Add(store.Flushing.InMemory());
                unflushed.Add(store.Hot.InMemory());
                unflushed.Join(store.Older, store.Files, read, store.Pools, unread);
                Assert.All(unflushed.Traces, t => Assert.Equal(truth.Row(t.Key), SpanTruth.Line(t.Value.ToSummary())));
            }
        });
    }

    private static void Read(Action<SpanReadSession> read)
    {
        var session = SpanReadSession.Rent();
        try { read(session); }
        finally { SpanReadSession.Return(session); }
    }
}
