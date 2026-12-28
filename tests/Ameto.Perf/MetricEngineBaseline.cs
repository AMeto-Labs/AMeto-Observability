using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ameto.Core;
using Ameto.Metrics;
using Ameto.Metrics.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Perf;

/// <summary>
/// The metric engine end to end over one made-up corpus: what storing, flushing and rolling up cost,
/// what a point weighs in each tier, what opening the store again takes, what a fixed set of reads
/// takes and answers, and how far some of those answers are from a plain recount of the points sent.
///
/// <code>
///   dotnet run -c Release --project tests/Ameto.Perf -- metric-baseline --days 30 --out result.json
///   … --against earlier.json   also compares the answers, and exits 1 when one differs
///   … --rounds 5  --work folder  --keep folder  --pin 2
/// </code>
///
/// <para>The corpus is made up: 36 services, 15-bucket histograms of which many are idle, about 2 200
/// series. The store lives through it on a clock of its own, a pass of compaction and rollup every five
/// minutes of it, as the server's timer does. The last two days are what is measured: a point a minute and
/// a flush every three, a setting chosen to make many small files. The days before them only make the
/// store as old as it should be: a point every five minutes, a flush every hour. Their points are not in
/// the figures of ingest and flush; a measured pass does merge and roll up their files.</para>
///
/// <para>The corpus ends at a fixed instant, so sizes and answers are the same on any day. Points go in
/// decoded; what decoding costs is <c>OtlpMetricProtoProbe</c>'s to say. Figures are process-wide: run
/// it in Release and alone, and read the clock only from a quiet machine.</para>
/// </summary>
internal static class MetricEngineBaseline
{
    private const long   Ms     = 1_000_000L;
    private const long   Minute = 60_000L * Ms;
    private const long   Hour   = 60 * Minute;
    private const long   Day    = 24 * Hour;
    private const double MB     = 1048576.0;

    /// <summary>Where the corpus ends: noon UTC, on the edge of every step a read takes. In the past, or ingest would refuse it.</summary>
    private static readonly long s_newest = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * Ms;

    private const int MeasuredDays = 2;

    private static readonly double[] s_bounds =
        [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10];

    public static async Task<int> RunAsync(string[] args)
    {
        string? Arg(string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        int Number(string name, int otherwise) =>
            Arg(name) is { } text ? int.Parse(text, CultureInfo.InvariantCulture) : otherwise;

        CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        Console.OutputEncoding = Encoding.UTF8;
#if DEBUG
        Console.Error.WriteLine("warning: a Debug build — the CPU and wall-clock figures mean nothing.");
#endif
        if (Arg("--pin") is { } pin) LogEngineBaseline.Pin(int.Parse(pin, CultureInfo.InvariantCulture));

        int    days = Math.Clamp(Number("--days", 30), MeasuredDays + 1, 40), rounds = Number("--rounds", 5), seed = Number("--seed", 42);
        string dir  = Path.Combine(Arg("--work") ?? Path.GetTempPath(), "ameto-metric-baseline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Console.WriteLine($"{RuntimeInformation.FrameworkDescription}, {Environment.ProcessorCount} cores, " +
                              $"{GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / MB:F0} MB for the process");
            string data = Path.Combine(Arg("--keep") ?? dir, "metrics");
            if (Directory.Exists(data) && Directory.EnumerateFileSystemEntries(data).Any())
                throw new InvalidOperationException(data + " already holds a store");
            var result = await MeasureAsync(data, days, rounds, seed);
            if (Arg("--out") is { } outFile)
                await File.WriteAllTextAsync(outFile, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            return Arg("--against") is { } before ? Compare(before, result) : 0;
        }
        finally
        {
            Ameto.Testing.TestDataDirectory.Delete(dir);
        }
    }

    private static int Compare(string earlierFile, Result now)
    {
        var earlier = JsonSerializer.Deserialize<Result>(File.ReadAllText(earlierFile))!;
        if ((earlier.Days, earlier.Seed, earlier.Series) != (now.Days, now.Seed, now.Series))
            throw new InvalidOperationException("not the same corpus");
        Console.WriteLine();
        int different = 0;
        foreach (var q in now.Queries)
        {
            var e = earlier.Queries.FirstOrDefault(e => e.Name == q.Name);
            if (e is not null && e.Answer == q.Answer) continue;
            different++;
            Console.WriteLine($"ANSWER DIFFERS: {q.Name}");
        }
        foreach (var e in earlier.Queries.Where(e => now.Queries.All(q => q.Name != e.Name)))
        {
            different++;
            Console.WriteLine($"NOT ASKED NOW: {e.Name}");
        }
        Console.WriteLine($"{now.Queries.Length} answers compared, {different} differ");
        return different == 0 ? 0 : 1;
    }

    // ── The corpus ───────────────────────────────────────────────────────────

    private sealed class Source(string name, MetricKind kind, string unit, LabelSet labels, int service, double pace, bool watched)
    {
        public readonly string     Name = name;
        public readonly MetricKind Kind = kind;
        public readonly LabelSet   Labels = labels;
        public readonly int        Service = service;
        /// <summary>What was sent, kept for the series the answers are checked on; null for the others.</summary>
        public readonly List<(long At, double Value)>? Sent = watched ? [] : null;

        private double _value, _sum;
        private long   _count;
        private long[] _buckets = new long[s_bounds.Length + 1];

        public MetricIngestItem Next(long at, double minutes, bool restarted, Random random)
        {
            if (restarted) { _value = _sum = 0; _count = 0; _buckets = new long[_buckets.Length]; }
            switch (Kind)
            {
                case MetricKind.Counter:
                    _value += Math.Floor(pace * minutes * (0.5 + random.NextDouble()) + random.NextDouble());
                    break;
                case MetricKind.Gauge when pace == 0:
                    _value = 100 + Service;                                     // one that never moves
                    break;
                case MetricKind.Gauge:
                    _value = pace * (1 + 0.1 * random.NextDouble());
                    if (random.Next(200) == 0) _value = pace * 20;              // a spike of one sample
                    break;
                default:
                    int seen = (int)(pace * minutes * random.NextDouble() + random.NextDouble());
                    _buckets = (long[])_buckets.Clone();                        // an array a point, idle or not, as the decoder makes them
                    for (int i = 0; i < seen; i++)
                    {
                        double took = 0.004 * Math.Exp(3 * random.NextDouble() * random.NextDouble() * 2);
                        int b = Array.FindIndex(s_bounds, x => took <= x);
                        _buckets[b < 0 ? s_bounds.Length : b]++;
                        _sum += took;
                        _count++;
                    }
                    break;
            }
            Sent?.Add((at, _value));
            bool histogram = Kind == MetricKind.Histogram;
            return new MetricIngestItem
            {
                Name = Name, Kind = Kind, Unit = unit, Labels = Labels, TimestampUnixNano = at,
                ScalarValue = histogram ? 0 : _value, HistogramCount = _count, HistogramSum = _sum,
                BucketBounds = histogram ? s_bounds : null, BucketCounts = histogram ? _buckets : null,
            };
        }
    }

    private const int Services = 36;

    private static List<Source> MakeSources()
    {
        var all = new List<Source>();
        void Add(string name, MetricKind kind, string unit, int perService, double pace, string? key, bool watched = false)
        {
            for (int s = 0; s < Services; s++)
                for (int i = 0; i < perService; i++)
                {
                    var labels = new Dictionary<string, string> { ["Environment"] = "Production", ["service.name"] = $"service-{s:00}" };
                    if (key is not null) labels[key] = $"/api/v1/{key}/item-{i:00}";
                    // The busy ones are few: every fourth series carries the traffic.
                    double own = kind == MetricKind.Gauge ? pace * (1 + s) : (s + i) % 4 == 0 ? pace : pace / 50;
                    all.Add(new Source(name, kind, unit, new LabelSet(labels), s, own, watched));
                }
        }
        Add("http.server.request.duration",      MetricKind.Histogram, "s",  10, 20,     "http.route");
        Add("dns.lookup.duration",               MetricKind.Histogram, "s",  5,  1,      "dns.question.name");
        Add("aspnetcore.routing.match_attempts", MetricKind.Counter,   "1",  14, 30,     "http.route");
        Add("dotnet.exceptions",                 MetricKind.Counter,   "1",  8,  0.5,    "error.type");
        Add("dotnet.gc.collections",             MetricKind.Counter,   "1",  3,  2,      "gc.heap.generation");
        Add("dotnet.gc.heap.total_allocated",    MetricKind.Counter,   "By", 1,  40e6,   null, watched: true);
        Add("process.memory.usage",              MetricKind.Gauge,     "By", 1,  1.5e6,  null, watched: true);
        Add("dotnet.gc.fragmentation",           MetricKind.Gauge,     "By", 5,  70_001, "gc.heap.generation");
        Add("dotnet.assembly.count",             MetricKind.Gauge,     "1",  1,  0,      null);
        for (int i = 0; i < 12; i++)
            Add($"app.queue_{i:00}.length",      MetricKind.Gauge,     "1",  1,  3 + i,  null);
        return all;
    }

    // ── The run ──────────────────────────────────────────────────────────────

    /// <summary>The corpus's own time. Its timers are the machine's, and none of the engine's comes due in a run.</summary>
    private sealed class CorpusClock : TimeProvider
    {
        public long Nano;
        public override DateTimeOffset GetUtcNow() => At(Nano);
    }

    private static MetricStorageEngine Open(string data, CorpusClock clock)
    {
        // The engine's own timers are put out of the way: the run flushes and rolls up when the corpus's clock says.
        MetricStorageEngine.RollupIntervalForTest.Value = TimeSpan.FromDays(20);
        return new MetricStorageEngine(data, NullLogger<MetricStorageEngine>.Instance,
                                       new MetricsOptions { MinFlushBytes = 1, FlushCheckInterval = TimeSpan.FromDays(20) }, clock)
        { RollupClockForTest = clock };
    }

    /// <summary>Only the timer moves the round-robin on, and the timer is off here.</summary>
    private static readonly FieldInfo s_cursor =
        typeof(MetricStorageEngine).GetField("_rollupCursor", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("MetricStorageEngine._rollupCursor is gone: see how a pass picks its metrics now");

    private static async Task<Result> MeasureAsync(string data, int days, int rounds, int seed)
    {
        var  sources = MakeSources();
        int  names   = sources.Select(static s => s.Name).Distinct().Count();
        var  random  = new Random(seed);
        long newest  = s_newest, oldest = newest - days * Day, measured = newest - MeasuredDays * Day;
        LogEngineBaseline.Meter ingest = new("ingest"), flush = new("flush"), rollup = new("rollup");
        long points = 0, measuredPoints = 0, walPeak = 0;
        int  flushes = 0, passes = 0;
        double longestPass = 0;
        var  items   = new MetricIngestItem[sources.Count];
        // Each service starts anew every nine days, not all at once.
        var  restart = Enumerable.Range(0, Services).Select(s => oldest + (s % 9 + 1) * Day + (s * 37 + 13) * Minute).ToArray();
        var  clock   = new CorpusClock { Nano = oldest };

        var engine = Open(data, clock);
        QueryResult[] queries;
        Check[]       checks;
        Weight[]      weights;
        try
        {
            await engine.ColdLoadCompleted;
            int step = 0;
            for (long at = oldest; at <= newest; at += at < measured ? 5 * Minute : Minute)
            {
                bool   counts  = at >= measured;
                double minutes = at <= measured ? 5 : 1;
                clock.Nano = at;
                var again = new bool[Services];
                for (int s = 0; s < Services; s++)
                    if (at >= restart[s]) { again[s] = true; restart[s] += 9 * Day; }
                for (int i = 0; i < items.Length; i++)
                    items[i] = sources[i].Next(at, minutes, again[sources[i].Service], random);

                if (counts) ingest.Start();
                int refused = engine.Ingest(items);
                if (counts) ingest.Stop();
                if (refused != 0) throw new InvalidOperationException($"{refused} points refused");
                points += items.Length;
                if (counts) measuredPoints += items.Length;

                // The last points stay in memory, as the newest ones of a running server do.
                if (++step % (counts ? 3 : 12) == 0 && at < newest - 2 * Minute)
                {
                    if (counts) { walPeak = Math.Max(walPeak, engine.WalForTest.WrittenBytes); flush.Start(); }
                    await engine.FlushPeriodicForTest();
                    if (counts) { flush.Stop(); flushes++; }
                    if (engine.GetStoreSnapshot().HotPoints != 0) throw new InvalidOperationException("a flush left points behind");
                }
                if (at % (5 * Minute) != 0) continue;
                if (counts) rollup.Start();
                long t = Stopwatch.GetTimestamp();
                await engine.PerformRollupForTest();
                if (counts)
                {
                    longestPass = Math.Max(longestPass, Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                    rollup.Stop();
                    passes++;
                }
                s_cursor.SetValue(engine, (int)s_cursor.GetValue(engine)! + 4);
            }

            Console.WriteLine($"corpus: {points:N0} points of {sources.Count:N0} series, {names} metrics, {days} days; measured: {measuredPoints:N0} points");
            Console.WriteLine();
            Console.WriteLine($"{"phase",-8} {"CPU µs/pt",10} {"wall ms",9} {"alloc B/pt",11} {"gen0/1/2",12} {"GC pause ms",12} {"peak private MB",16}");
            var phases = new[] { ingest, flush, rollup }.Select(m => m.Report(measuredPoints)).ToArray();
            Console.WriteLine($"flushes {flushes}, rollup passes {passes}, the longest {longestPass:F0} ms; metrics.wal held at most {walPeak / MB:F1} MB");

            weights = Weigh(data, out int doubled);
            queries = await QueriesAsync(engine, newest, days, rounds);
            checks  = await CheckAsync(engine, sources, newest, days, doubled);

            await engine.DisposeAsync();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            long t0 = Stopwatch.GetTimestamp();
            await using var reopened = Open(data, clock);
            await reopened.ColdLoadCompleted;
            double openMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            Console.WriteLine();
            Console.WriteLine($"opened again in {openMs:F0} ms");
            return new Result(RuntimeInformation.FrameworkDescription, Environment.ProcessorCount, days, seed, sources.Count, points, measuredPoints,
                              phases, flushes, passes, longestPass, walPeak, weights, openMs, queries, checks);
        }
        finally { await engine.DisposeAsync(); }
    }

    private static Weight[] Weigh(string data, out int doubled)
    {
        var rows = new SortedDictionary<string, (int Files, long Points, long Bytes)>(StringComparer.Ordinal);
        // One metric's tier at a time, and of its points the times alone: this has to fit beside the store in a small container.
        var times = new Dictionary<LabelSet, List<long>>();
        (string, MetricGranularity) tier = default;
        int twice = 0;
        void CountTwice()
        {
            foreach (var at in times.Values)
            {
                at.Sort();
                for (int i = 1; i < at.Count; i++) if (at[i] == at[i - 1]) twice++;
            }
            times.Clear();
        }
        foreach (var (file, info) in Directory.EnumerateFiles(data, "*.mts").Select(static f => (f, MetricReader.ReadSegmentInfo(f)))
                                              .OrderBy(static f => f.Item2.MetricName, StringComparer.Ordinal).ThenBy(static f => f.Item2.Granularity))
        {
            if (tier != (info.MetricName, info.Granularity)) CountTwice();
            tier = (info.MetricName, info.Granularity);
            long points = 0;
            var  kind   = MetricKind.Gauge;
            foreach (var s in MetricReader.ReadAllSync(file))
            {
                kind    = s.Kind;
                points += s.Points.Count;
                if (info.Granularity == MetricGranularity.Raw) continue;
                if (!times.TryGetValue(s.Labels, out var at)) times[s.Labels] = at = [];
                foreach (var p in s.Points) at.Add(p.TimestampUnixNano);
            }
            string row = $"{info.Granularity} {kind}";
            var    had = rows.GetValueOrDefault(row);
            rows[row] = (had.Files + 1, had.Points + points, had.Bytes + new FileInfo(file).Length);
        }
        CountTwice();
        doubled = twice;
        Console.WriteLine();
        Console.WriteLine($"{"size",-20} {"files",7} {"points",12} {"MB",8} {"B/point",8}");
        var weights = rows.Select(static r => new Weight(r.Key, r.Value.Files, r.Value.Points, r.Value.Bytes)).ToList();
        weights.Add(new Weight("all", weights.Sum(static w => w.Files), weights.Sum(static w => w.Points), weights.Sum(static w => w.Bytes)));
        foreach (var w in weights)
            Console.WriteLine($"{w.Name,-20} {w.Files,7:N0} {w.Points,12:N0} {w.Bytes / MB,8:F2} {w.Bytes / (double)w.Points,8:F2}");
        return [.. weights];
    }

    // ── The reads ────────────────────────────────────────────────────────────

    private static async Task<QueryResult[]> QueriesAsync(MetricStorageEngine engine, long newest, int days, int rounds)
    {
        var aggregator = new MetricAggregator(engine);
        var asked      = new List<(string Name, Func<Answer?, Task<int>> Ask)>();

        // The windows of the page with about the step it takes for them.
        (string Name, long Span, TimeSpan? Step)[] windows =
        [
            ("1 h",  Hour,     TimeSpan.FromSeconds(30)),
            ("24 h", Day,      TimeSpan.FromMinutes(10)),
            ("7 d",  7 * Day,  TimeSpan.FromHours(1)),
            ("30 d", 30 * Day, TimeSpan.FromHours(6)),
        ];
        var oneSeries = new Dictionary<string, string> { ["service.name"] = "service-04", ["http.route"] = "/api/v1/http.route/item-00" };
        foreach (var w in windows.Where(w => w.Span <= days * Day))
        {
            void Series(string name, string metric, MetricAggregation how, string[]? by = null, Dictionary<string, string>? only = null) =>
                asked.Add(($"{name}, {w.Name}", async a =>
                {
                    var series = await aggregator.QueryAsync(new MetricQueryRequest
                    {
                        Metric = metric, From = At(newest - w.Span), To = At(newest), Step = w.Step,
                        Aggregation = how, Quantile = 0.95, GroupBy = by, Filters = only,
                    });
                    a?.Add(series, newest);
                    return series.Count;
                }));

            Series("rate by service",    "http.server.request.duration",      MetricAggregation.Rate,     by: ["service.name"]);
            Series("p95 by service",     "http.server.request.duration",      MetricAggregation.Quantile, by: ["service.name"]);
            Series("p95, one series",    "http.server.request.duration",      MetricAggregation.Quantile, only: oneSeries);
            Series("counter by service", "aspnetcore.routing.match_attempts", MetricAggregation.Rate,     by: ["service.name"]);
            Series("gauge, each",        "process.memory.usage",              MetricAggregation.Avg);
            asked.Add(($"heatmap, {w.Name}", async a =>
            {
                var map = await aggregator.HeatmapAsync("http.server.request.duration", At(newest - w.Span), At(newest), w.Step, null);
                a?.Add($"{map.Unit} {string.Join(',', map.Bounds)}");
                if (a is not null)
                    foreach (var c in map.Columns)
                    {
                        a.Add((c.Ts - newest / Ms).ToString(CultureInfo.InvariantCulture));
                        foreach (double n in c.Counts) a.Add(n);
                    }
                return map.Columns.Length;
            }));
        }
        asked.Add(("alert, 5 min by service", async a =>
        {
            var series = await aggregator.QueryAsync(new MetricQueryRequest
            {
                Metric = "http.server.request.duration", From = At(newest - 5 * Minute), To = At(newest),
                Aggregation = MetricAggregation.Rate, GroupBy = ["service.name"],
            });
            a?.Add(series, newest);
            return series.Count;
        }));
        asked.Add(("catalog", a =>
        {
            var catalog = engine.GetCatalog();
            if (a is not null)
                foreach (var c in catalog.OrderBy(static c => c.Name, StringComparer.Ordinal)) a.Add($"{c.Name} {c.Kind} {c.Cardinality}");
            return Task.FromResult(catalog.Count);
        }));

        Console.WriteLine();
        Console.WriteLine($"{"read",-28} {"rows",6} {"ms",9} {"CPU ms",9} {"alloc KB",11}");
        var results = new List<QueryResult>();
        foreach (var (name, ask) in asked)
        {
            // The answer first, outside the window: it also warms the JIT and the page cache.
            var answer = new Answer();
            int rows   = await ask(answer);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var    times = new List<double>();
            long   a0    = GC.GetTotalAllocatedBytes(precise: true);
            double c0    = Environment.CpuUsage.TotalTime.TotalMilliseconds;
            long   begun = Stopwatch.GetTimestamp();
            while (times.Count < rounds || Stopwatch.GetElapsedTime(begun).TotalMilliseconds < 500)
            {
                long t0 = Stopwatch.GetTimestamp();
                await ask(null);
                times.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            }
            double cpu   = (Environment.CpuUsage.TotalTime.TotalMilliseconds - c0) / times.Count;
            long   alloc = (GC.GetTotalAllocatedBytes(precise: true) - a0) / times.Count;
            var r = new QueryResult(name, rows, answer.Sha(), LogEngineBaseline.Median([.. times]), cpu, alloc);
            results.Add(r);
            Console.WriteLine($"{r.Name,-28} {r.Rows,6:N0} {r.Ms,9:F2} {r.CpuMs,9:F2} {r.AllocatedBytes / 1024.0,11:N0}");
        }
        return [.. results];
    }

    private static DateTimeOffset At(long nano) => DateTimeOffset.FromUnixTimeMilliseconds(nano / Ms);

    // ── The answers against a plain recount ──────────────────────────────────

    private static async Task<Check[]> CheckAsync(MetricStorageEngine engine, List<Source> sources, long newest, int days, int doubled)
    {
        var aggregator = new MetricAggregator(engine);
        var checks     = new List<Check> { new("rolled-up points stored twice", 0, doubled) };

        async Task<Dictionary<LabelSet, IReadOnlyList<MetricDataPoint>>> AskAsync(string metric, MetricAggregation how, long span, TimeSpan step) =>
            (await aggregator.QueryAsync(new MetricQueryRequest
            {
                Metric = metric, From = At(newest - span), To = At(newest), Step = step, Aggregation = how,
            })).ToDictionary(static s => s.Labels, static s => s.Points);

        List<Source> Watched(string metric) => sources.Where(s => s.Name == metric && s.Sent is not null).ToList();
        IEnumerable<(long At, double Value)> Sent(Source s, long span) => s.Sent!.Where(p => p.At >= newest - span && p.At <= newest);

        foreach (var (name, span, step) in new[]
                 {
                     ("1 h", Hour, TimeSpan.FromMinutes(5)), ("24 h", Day, TimeSpan.FromMinutes(10)),
                     ("7 d", 7 * Day, TimeSpan.FromHours(1)), ("30 d", 30 * Day, TimeSpan.FromHours(6)),
                 })
        {
            if (span > days * Day) continue;
            long wide = (long)step.TotalMilliseconds * Ms;

            // Gauges: the highest sample, summed over the series, and the steps whose average is off by more than a millionth.
            var    gauges = Watched("process.memory.usage");
            var    highs  = await AskAsync("process.memory.usage", MetricAggregation.Max, span, step);
            var    means  = await AskAsync("process.memory.usage", MetricAggregation.Avg, span, step);
            double high = 0, highSaid = 0;
            int    steps = 0, off = 0;
            foreach (var s in gauges)
            {
                high     += Sent(s, span).Max(static p => p.Value);
                highSaid += highs[s.Labels].Max(static p => p.Value);
                var said  = means[s.Labels].ToDictionary(static p => p.TimestampUnixNano, static p => p.Value);
                foreach (var g in Sent(s, span).GroupBy(p => p.At / wide * wide))
                {
                    steps++;
                    double mean = g.Average(static p => p.Value);
                    if (!said.TryGetValue(g.Key, out double v) || Math.Abs(v - mean) > 1e-6 * mean) off++;
                }
            }
            checks.Add(new Check($"gauge maximum, {name} by {step.TotalMinutes:0} min", high, highSaid));
            checks.Add(new Check($"steps with a right average, {name} by {step.TotalMinutes:0} min", steps, steps - off));

            // Counters: everything counted after the first step, restarts and all. The first step's last sample is
            // what the engine's first difference is from, so what grew before it is nobody's to report.
            var    grew = await AskAsync("dotnet.gc.heap.total_allocated", MetricAggregation.Increase, span, step);
            double increase = 0, increaseSaid = 0;
            foreach (var s in Watched("dotnet.gc.heap.total_allocated"))
            {
                double last = double.NaN;
                long first  = Sent(s, span).First().At / wide;
                foreach (var (at, v) in Sent(s, span))
                {
                    if (at / wide == first) { last = v; continue; }
                    increase += v >= last ? v - last : v;
                    last = v;
                }
                if (grew.TryGetValue(s.Labels, out var said)) increaseSaid += said.Sum(static p => p.Value);
            }
            checks.Add(new Check($"counter increase, {name} by {step.TotalMinutes:0} min", increase, increaseSaid));
        }

        Console.WriteLine();
        Console.WriteLine($"{"against a recount",-48} {"expected",18} {"answered",18} {"ratio",8}");
        foreach (var c in checks)
            Console.WriteLine($"{c.Name,-48} {c.Expected,18:N0} {c.Answered,18:N0} {(c.Expected == 0 ? "" : (c.Answered / c.Expected).ToString("P1", CultureInfo.InvariantCulture)),8}");
        return [.. checks];
    }

    /// <summary>A hash of an answer: times as distances from the newest instant, values to ten digits, series in the order of their labels.</summary>
    private sealed class Answer
    {
        private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public void Add(string text)
        {
            _sha.AppendData(Encoding.UTF8.GetBytes(text));
            _sha.AppendData([0]);
        }

        public void Add(double value) => Add(value.ToString("G10", CultureInfo.InvariantCulture));

        public void Add(IReadOnlyList<MetricSeries> series, long newest)
        {
            foreach (var (labels, points) in series.Select(static s => (string.Join('\u0001', s.Labels.Interleaved.ToArray()), s.Points))
                                                   .OrderBy(static s => s.Item1, StringComparer.Ordinal))
            {
                Add(labels);
                foreach (var p in points)
                {
                    Add((p.TimestampUnixNano - newest).ToString(CultureInfo.InvariantCulture));
                    Add(p.Value);
                }
            }
        }

        public string Sha() => Convert.ToHexStringLower(_sha.GetHashAndReset())[..16];
    }

    private sealed record Weight(string Name, int Files, long Points, long Bytes);

    private sealed record QueryResult(string Name, int Rows, string Answer, double Ms, double CpuMs, long AllocatedBytes);

    private sealed record Check(string Name, double Expected, double Answered);

    private sealed record Result(
        string Runtime, int Cores, int Days, int Seed, int Series, long Points, long MeasuredPoints, LogEngineBaseline.Phase[] Phases,
        int Flushes, int RollupPasses, double LongestPassMs, long WalPeakBytes, Weight[] Weights, double OpenMs,
        QueryResult[] Queries, Check[] Checks);
}
