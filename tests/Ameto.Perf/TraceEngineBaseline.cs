using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ameto.Core;
using Ameto.Otel;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Server;
using Ameto.Tracing;
using Ameto.Tracing.Ingestion;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Perf;

/// <summary>
/// The span engine end to end over one corpus (<see cref="SpanCorpus"/>): what ingest, flush and
/// merge cost, what the files weigh part by part, what opening them again takes, and what a fixed
/// set of reads takes and ANSWERS. The yardstick for a change of the storage: run it before and
/// after, compare the numbers, and account for every answer that is not equal.
///
/// <code>
///   dotnet run -c Release --project tests/Ameto.Perf -- trace-baseline --spans 1000000 --out result.json
///   … --hours 24          how much time the spans are spread over
///   … --corpus spans.bin  makes the corpus there, or reads the one that is there, whatever --spans, --hours and --seed say
///   … --against earlier.json     also compares the answers, and exits 1 when one differs or was asked in one of the two only
///   … --merge-every 12    merges after every twelfth flush, as a running server does, not once at the end
///   … --keep folder       leaves the files there, for a prototype that wants the same spans
///   … --pin 2             see <see cref="LogEngineBaseline.Pin"/>
/// </code>
///
/// <para>The tier is flushed by the corpus's own clock, on the rule a server flushes by: five
/// minutes after its first span when it holds 500, an hour after it whatever it holds, and at
/// <c>--flush-spans</c> before it reaches the budget the engine itself flushes at.</para>
///
/// <para>Figures are process-wide. Run it in Release, alone in the process, and read wall clock only
/// from a quiet machine; sizes and answers do not depend on one, and what a read allocates only where a
/// collection made the pools let go of their arrays and rent them anew: take the median of a few runs.</para>
/// </summary>
internal static class TraceEngineBaseline
{
    private const int    QlRows   = 200;    // a page of the TraceQL stream
    private const int    ListRows = 500;    // a page of the trace list's stream
    private const long   Ms       = 1_000_000L;
    private const double MB       = 1048576.0;

    public static async Task<int> RunAsync(string[] args)
    {
        string? Arg(string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        double Number(string name, double otherwise) =>
            Arg(name) is { } text ? double.Parse(text, CultureInfo.InvariantCulture) : otherwise;

        CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        Console.OutputEncoding = Encoding.UTF8;
#if DEBUG
        Console.Error.WriteLine("warning: a Debug build — the CPU and wall-clock figures mean nothing.");
#endif
        if (Arg("--pin") is { } pin) LogEngineBaseline.Pin(int.Parse(pin, CultureInfo.InvariantCulture));

        int    spans      = (int)Number("--spans", 1_000_000), seed = (int)Number("--seed", 42);
        double hours      = Number("--hours", 24);
        int    flushSpans = (int)Number("--flush-spans", 20_000), mergeEvery = (int)Number("--merge-every", 0);
        int    rounds     = (int)Number("--rounds", 5);
        string dir        = Path.Combine(Arg("--work") ?? Path.GetTempPath(), "ameto-trace-baseline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string bodies = Arg("--corpus") ?? Path.Combine(dir, "corpus.bin");
            var    corpus = File.Exists(bodies)
                ? JsonSerializer.Deserialize<Corpus>(File.ReadAllText(bodies + ".json"))!
                : MakeCorpus(bodies, spans, seed, hours);
            // What making the corpus left behind is not the engine's.
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            var s = corpus.Samples;
            Console.WriteLine($"{RuntimeInformation.FrameworkDescription}, {Environment.ProcessorCount} cores, " +
                              $"{GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / MB:F0} MB for the process");
            Console.WriteLine($"corpus: {s.Spans:N0} spans of {s.Traces:N0} traces over {corpus.Hours:0.#} h, " +
                              $"{new FileInfo(bodies).Length / (double)s.Spans:F0} B of OTLP a span; the longest trace has {s.LongestTraceSpans:N0}");

            string data   = Path.Combine(Arg("--keep") ?? dir, "traces");
            var    result = await MeasureAsync(data, bodies, corpus, flushSpans, mergeEvery, rounds);
            if (Arg("--out") is { } outFile)
                await File.WriteAllTextAsync(outFile, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            return Arg("--against") is { } before ? Compare(before, result) : 0;
        }
        finally
        {
            Ameto.Testing.TestDataDirectory.Delete(dir);
        }
    }

    private static Corpus MakeCorpus(string bodies, int spans, int seed, double hours)
    {
        // The newest span sits at the last UTC midnight: inside every retention, and aligned the
        // same way on any day, so what is cut by the clock is cut alike from run to run.
        long day    = 86_400_000L * Ms;
        long newest = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * Ms / day * day;
        var  made   = SpanCorpus.Write(bodies, spans, seed, DateTimeOffset.FromUnixTimeMilliseconds(newest / Ms),
                                       TimeSpan.FromHours(hours), exportEvery: TimeSpan.FromSeconds(5));
        var corpus = new Corpus(seed, hours, newest, made);
        File.WriteAllText(bodies + ".json", JsonSerializer.Serialize(corpus));
        return corpus;
    }

    /// <summary>0 when both results asked the same reads and every answer is the same; 1 when one differs, or was asked in one of the two only.</summary>
    private static int Compare(string earlierFile, Result now)
    {
        // The day a corpus was made on is not a part of it: answers hold times as distances from its newest instant.
        static (int, double, int, int) Corpus(Result r) => (r.Corpus.Seed, r.Corpus.Hours, r.Corpus.Samples.Spans, r.Corpus.Samples.Traces);

        var earlier = JsonSerializer.Deserialize<Result>(File.ReadAllText(earlierFile))!;
        if (Corpus(earlier) != Corpus(now)) throw new InvalidOperationException("not the same corpus");
        int compared = 0, different = 0, alone = 0;
        Console.WriteLine();
        foreach (var q in now.Queries)
        {
            var e = earlier.Queries.FirstOrDefault(e => e.Name == q.Name && e.Text == q.Text);
            if (e is null)
            {
                alone++;
                Console.WriteLine($"NOT ASKED THEN: {q.Name}: {q.Rows} rows now");
                continue;
            }
            compared++;
            if (e.Answer == q.Answer && e.Rows == q.Rows) continue;
            different++;
            Console.WriteLine($"ANSWER DIFFERS: {q.Name}: {e.Rows} rows then, {q.Rows} now");
        }
        foreach (var e in earlier.Queries)
        {
            if (now.Queries.Any(q => q.Name == e.Name && q.Text == e.Text)) continue;
            alone++;
            Console.WriteLine($"NOT ASKED NOW: {e.Name}: {e.Rows} rows then");
        }
        Console.WriteLine($"{compared} answers compared, {different} differ; {alone} reads asked in one of the two only");
        return different + alone == 0 ? 0 : 1;
    }

    // ── The run ──────────────────────────────────────────────────────────────

    private static readonly TracesOptions s_options = new() { CompactionMinAge = TimeSpan.Zero };

    private static TraceStorageEngine Open(string data, SpanStringPools pools)
    {
        var engine = new TraceStorageEngine(data, NullLogger<TraceStorageEngine>.Instance,
                                            writeSegmentFormatV4: false, indexEnabled: true, s_options, pools);
        engine.LoadColdSegments();
        return engine;
    }

    private static async Task<Result> MeasureAsync(
        string data, string bodies, Corpus corpus, int flushSpans, int mergeEvery, int rounds)
    {
        int count = corpus.Samples.Spans;
        LogEngineBaseline.Meter ingest = new("ingest"), flush = new("flush"), merge = new("merge"), index = new("index");
        long flushedBytes = 0, mergedBytes = 0;
        int  flushes = 0, merges = 0;
        var  known = new HashSet<string>();
        Weight afterFlush, afterMerge;

        // What appeared in the folder since the last look, side files and all.
        long Appeared()
        {
            long bytes = 0;
            foreach (var f in new DirectoryInfo(data).EnumerateFiles("*", SearchOption.AllDirectories))
                if (f.Extension is ".trc" or ".stats" or ".svcgraph" or ".tracesum" or ".tix" && known.Add(f.FullName)) bytes += f.Length;
            return bytes;
        }

        var pools  = new SpanStringPools();
        var engine = Open(data, pools);
        try
        {
            void Merge()
            {
                merge.Start();
                engine.CompactSmallSegments();
                merge.Stop();
                merges += engine.LastCompactionPassesForTest;
                index.Start();
                while (engine.CompactIndexOnce()) { }
                index.Stop();
                mergedBytes += Appeared();
            }

            // ── ingest and flush, alternating ────────────────────────────────
            var ring    = new SpanRingBuffer(s_options.EffectiveRingCapacity, s_options.EffectiveRingMaxBytes, pools);
            var sink    = new SpanIngestionEndpoint(ring, NullLogger<SpanIngestionEndpoint>.Instance);
            var drainer = new SpanDrainer(ring, engine, NullLogger<SpanDrainer>.Instance, startLoop: false);
            using (var file = new BinaryReader(File.OpenRead(bodies)))
            {
                byte[] body = [];
                int  written = 0, inTier = 0;
                long since = 0;
                while (written < count)
                {
                    int  n = file.ReadInt32(), length = file.ReadInt32();
                    long now = file.ReadInt64();
                    if (body.Length < length) body = new byte[length + length / 4];
                    file.BaseStream.ReadExactly(body.AsSpan(0, length));

                    ingest.Start();
                    var (took, refused, _) = OtlpTraceProtoParser.Parse(body.AsSpan(0, length), sink);
                    int drained = 0;
                    while (drainer.DrainOnce(out int taken) > 0 && taken > 0) drained += taken;
                    ingest.Stop();
                    if (took != n || refused != 0 || drained != n)
                        throw new InvalidOperationException($"{n} spans sent, {took} taken, {refused} refused, {drained} written");

                    if (inTier == 0) since = now;
                    written += n;
                    inTier  += n;
                    long age = (now - since) / Ms;
                    if (inTier < flushSpans && written < count && !(age >= 300_000 && inTier >= 500) && age < 3_600_000) continue;

                    if (engine.GetStoreStats().HotSpans != inTier)
                        throw new InvalidOperationException("the tier was flushed inside the ingest window: take a smaller --flush-spans");
                    inTier = 0;
                    flush.Start();
                    engine.FlushHotTier();
                    engine.WaitForFlushForTest();
                    flush.Stop();
                    flushes++;
                    flushedBytes += Appeared();
                    if (mergeEvery > 0 && flushes % mergeEvery == 0) Merge();
                }
            }
            var stored = engine.GetStoreStats();
            if (stored.Spans != count || stored.HotSpans != 0)
                throw new InvalidOperationException($"{count} spans sent, {stored.Spans} stored, {stored.HotSpans} not flushed");
            afterFlush = Weigh(data, count);

            // ── merge, as far as it goes ─────────────────────────────────────
            Merge();
            afterMerge = Weigh(data, count);
            if (engine.GetStoreStats().Spans != count) throw new InvalidOperationException("a merge lost or doubled spans");
        }
        finally { await engine.DisposeAsync(); }

        Console.WriteLine();
        Console.WriteLine($"{"phase",-8} {"CPU µs/sp",10} {"wall ms",9} {"alloc B/sp",11} {"gen0/1/2",12} {"GC pause ms",12} {"peak private MB",16}");
        var phases = new[] { ingest, flush, merge, index }.Select(m => m.Report(count)).ToArray();
        Console.WriteLine($"flushes {flushes}, merges {merges}; written to disk: flush {flushedBytes / MB:F1} MB + merge {mergedBytes / MB:F1} MB = " +
                          $"{(flushedBytes + mergedBytes) / (double)afterMerge.Total:F2}x of the final size");
        Console.WriteLine();
        Console.WriteLine($"{"size, B/span",-12} {"files",6} {"total",8} {"spans",8} {"tr.index",9} {"services",9} {"blooms",8} {".stats",8} {".svcgraph",10} {".tracesum",10} {".tix",8}");
        afterFlush.Print("after flush");
        afterMerge.Print("after merge");

        // ── open what is on the disk ─────────────────────────────────────────
        // The first store is let go of and both are settled, so what the heap grew by is what the open store holds.
        engine = null!;
        pools  = null!;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        long heap0 = GC.GetTotalMemory(forceFullCollection: true), private0 = LogEngineBaseline.PrivateBytes();
        long t0    = Stopwatch.GetTimestamp();
        engine = Open(data, new SpanStringPools());
        double openMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        try
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            var atRest = new AtRest(openMs, GC.GetTotalMemory(forceFullCollection: true) - heap0, LogEngineBaseline.PrivateBytes() - private0);
            Console.WriteLine();
            Console.WriteLine($"opened in {atRest.OpenMs:F0} ms; at rest the open store holds {atRest.HeapBytes / MB:F1} MB of heap, " +
                              $"{atRest.PrivateBytes / MB:F1} MB of private memory");

            var queries = await QueriesAsync(engine, corpus, rounds);
            return new Result(RuntimeInformation.FrameworkDescription, Environment.ProcessorCount, corpus, flushSpans, mergeEvery,
                              phases, flushes, merges, flushedBytes, mergedBytes, afterFlush, afterMerge, atRest, queries);
        }
        finally { await engine.DisposeAsync(); }
    }

    /// <summary>The files as they lie: a segment split at the offsets of its footer, and beside it every file kept for it.</summary>
    private static Weight Weigh(string data, int count)
    {
        long spans = 0, traceIndex = 0, services = 0, blooms = 0, stats = 0, graph = 0, summary = 0, index = 0, other = 0;
        int  files = 0;
        Span<byte> footer = stackalloc byte[28];
        foreach (var f in new DirectoryInfo(data).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            switch (f.Extension)
            {
                case ".trc":
                    files++;
                    using (var h = File.OpenHandle(f.FullName))
                        RandomAccess.Read(h, footer, f.Length - footer.Length);
                    long atTraces   = BinaryPrimitives.ReadInt64LittleEndian(footer);
                    long atServices = BinaryPrimitives.ReadInt64LittleEndian(footer[8..]);
                    long atBlooms   = BinaryPrimitives.ReadInt64LittleEndian(footer[16..]);
                    spans      += atTraces;
                    traceIndex += atServices - atTraces;
                    services   += atBlooms - atServices;
                    blooms     += f.Length - atBlooms;
                    break;
                case ".stats":    stats   += f.Length; break;
                case ".svcgraph": graph   += f.Length; break;
                case ".tracesum": summary += f.Length; break;
                case ".tix":      index   += f.Length; break;
                case ".wal":      break;                         // the log of what is not flushed: preallocated, and empty here
                default:          other   += f.Length; break;
            }
        }
        return new Weight(files, count, spans, traceIndex, services, blooms, stats, graph, summary, index, other);
    }

    // ── The reads ────────────────────────────────────────────────────────────

    /// <param name="Ask">Runs it, puts what it answered into the hash when there is one, and returns how many rows came.
    /// The number is the round's: a window is moved by that many milliseconds past the newest span, so that an answer
    /// remembered for a second is not what is timed.</param>
    private sealed record Question(string Name, string Text, Func<TraceStorageEngine, int, Answer?, Task<int>> Ask);

    private static async Task<QueryResult[]> QueriesAsync(TraceStorageEngine engine, Corpus corpus, int rounds)
    {
        int blocks = 0;
        engine._scanBlockDecodedForTest  = _ => blocks++;
        engine._traceBlockDecodedForTest = _ => blocks++;

        Console.WriteLine();
        Console.WriteLine($"{"read",-32} {"rows",7} {"ms",9} {"CPU ms",9} {"alloc KB",10} {"blocks",7}  asked");
        var results = new List<QueryResult>();
        int round = 0;
        foreach (var q in Questions(corpus))
        {
            // The answer first, outside the window: it also warms the JIT and the page cache.
            var answer = new Answer(corpus.NewestNano);
            int rows   = await q.Ask(engine, 0, answer);

            // Repeated for half a second at least: the process clock moves in steps of 15.6 ms on Windows,
            // and a read of one millisecond would read as nothing or as a step.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            blocks = 0;
            var    times = new List<double>();
            long   a0    = GC.GetTotalAllocatedBytes(precise: true);
            double c0    = Environment.CpuUsage.TotalTime.TotalMilliseconds;
            long   begun = Stopwatch.GetTimestamp();
            while (times.Count < rounds || Stopwatch.GetElapsedTime(begun).TotalMilliseconds < 500)
            {
                long t0 = Stopwatch.GetTimestamp();
                await q.Ask(engine, ++round, null);
                times.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            }
            double cpu   = (Environment.CpuUsage.TotalTime.TotalMilliseconds - c0) / times.Count;
            long   alloc = (GC.GetTotalAllocatedBytes(precise: true) - a0) / times.Count;

            var r = new QueryResult(q.Name, q.Text, rows, answer.Sha(), LogEngineBaseline.Median([.. times]), cpu, alloc, blocks / times.Count, answer.Partial);
            results.Add(r);
            Console.WriteLine($"{r.Name,-32} {r.Rows,7:N0} {r.Ms,9:F2} {r.CpuMs,9:F2} {r.AllocatedBytes / 1024.0,10:N0} {r.Blocks,7:N0}  {r.Text}" +
                              (r.Partial is null ? "" : $"   [in part: {r.Partial}]"));
        }
        Console.WriteLine($"{"all of them",-32} {"",7} {results.Sum(static r => r.Ms),9:F0} {results.Sum(static r => r.CpuMs),9:F0} {results.Sum(static r => r.AllocatedBytes) / 1024.0,10:N0}");
        return [.. results];
    }

    private static List<Question> Questions(Corpus c)
    {
        var  s    = c.Samples;
        long from = s.FirstStart / Ms - 60_000, to = c.NewestNano / Ms + 60_000, middle = (s.FirstStart + s.LastStart) / 2 / Ms;
        var  all  = (from, to);
        // An hour whose ends fall where they fall: inside blocks, not between them.
        var  hour = (middle - 1_800_000 + 137, middle + 1_800_000 + 137);
        string order = s.MiddleOrder.ToString(CultureInfo.InvariantCulture);

        Question Trace(string name, string id) =>
            new(name, id, (e, _, a) => TraceAsync(e, id, a));
        Question Ql(string name, string text) =>
            new(name, text, (e, _, a) => PagesAsync(e, text, all, a));
        Question List(string name, string? service = null, SpanStatusCode? status = null, long? longerMs = null) =>
            new("list, " + name, $"service {service ?? "any"}, status {status?.ToString() ?? "any"}, longer than {longerMs ?? 0} ms",
                (e, round, a) => ListAsync(e, all, round, service, status, longerMs * Ms, a));
        Question Table(string name, string text) =>
            new("from spans, " + name, text, (e, round, a) => TableAsync(e, text, all, round, a));

        return
        [
            Trace("trace, the newest",      s.NewestTrace),
            Trace("trace, of the middle",   s.MiddleTrace),
            Trace("trace, the oldest",      s.OldestTrace),
            Trace("trace, the longest",     s.LongestTrace),
            Trace("trace, no such",         "0123456789abcdef0123456789abcdef"),

            Ql("ql, everything",            "{ }"),
            Ql("ql, service",               "{ service = \"payments\" }"),
            Ql("ql, errors",                "{ status = error }"),
            Ql("ql, name",                  "{ name = \"OrderService.Create\" }"),
            Ql("ql, slow roots",            "{ nestedSetParent < 0 && duration > 3s }"),
            Ql("ql, HTTP status",           "{ .http.response.status_code = 502 }"),
            Ql("ql, attribute, common",     "{ .db.system = \"redis\" }"),
            Ql("ql, attribute, one trace",  "{ .order.id = " + order + " }"),
            Ql("ql, attribute, a GUID",     "{ .messaging.message.id = \"" + s.MiddleMessage + "\" }"),
            Ql("ql, attribute, no such",    "{ .order.id = 1 }"),
            Ql("ql, number, few",           "{ .order.total > 905 }"),
            Ql("ql, pattern",               "{ .db.statement =~ \".*update .*payments.*status.*\" }"),
            Ql("ql, or",                    "{ status = error || .order.total > 905 }"),
            Ql("ql, and",                   "{ service = \"orders\" && name = \"orders_db\" && duration > 100ms }"),

            List("everything"),
            List("service",                 service: "payments"),
            List("errors",                  status: SpanStatusCode.Error),
            List("slow",                    longerMs: 3_000),

            new("window, all of it",        "statistics by service", (e, round, a) => StatsAsync(e, all, round, a)),
            new("window, one hour",         "statistics by service", (e, round, a) => StatsAsync(e, hour, round, a)),
            new("graph, all of it",         "service graph",         (e, round, a) => GraphAsync(e, all, round, a)),
            new("graph, one hour",          "service graph",         (e, round, a) => GraphAsync(e, hour, round, a)),
            new("volume, all of it",        "60 buckets",            (e, round, a) => VolumeAsync(e, all, round, a)),
            new("errors by name",           "{ status = error } by service, name", (e, _, a) => GroupsAsync(e, "{ status = error }", all, a)),

            Table("count",                  "select count(*) as n from spans"),
            Table("by service",             "select @service, count(*) as n, p95(@duration) as ms from spans group by @service order by n desc"),
            Table("by name, one service",   "select @name, count(*) as n, p95(@duration) as ms from spans where @service = 'payments' group by @name order by n desc"),
            Table("by attribute",           "select db.statement, count(*) as n, p95(@duration) as ms from spans where db.system = 'mssql' group by db.statement order by n desc"),
            Table("one order",              "select count(*) as n from spans where order.id = " + order),
        ];
    }

    private static DateTimeOffset At(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);

    private static async Task<int> TraceAsync(TraceStorageEngine e, string id, Answer? a)
    {
        var  report = new TraceReadReport();
        int  rows   = 0;
        if (!TraceId.TryParseHex(id, out var trace)) throw new InvalidOperationException(id);
        await foreach (var s in e.GetTraceAsync(trace, report, int.MaxValue))
        {
            rows++;
            a?.Add(s);
        }
        if (report.Gaps != TraceReadGaps.None) throw new InvalidOperationException("a trace was not read whole");
        return rows;
    }

    /// <summary>As the page asks: one page of traces after another, until there are as many as a screen takes or the window ends.</summary>
    private static async Task<int> PagesAsync(TraceStorageEngine e, string text, (long From, long To) window, Answer? a)
    {
        var pager = new TraceQLPager(e, TraceQLParser.Parse(text), window.From * Ms, window.To * Ms);
        int rows  = 0;
        while (!pager.AtEnd && rows < QlRows)
        {
            var page = await pager.NextAsync(QlRows, default, CancellationToken.None);
            rows += page.Rows.Count;
            if (a is null) continue;
            foreach (var r in page.Rows)
            {
                a.Add(r.TraceId, r.SpanId, r.Name, r.ServiceName, string.Join(',', r.Services.Order(StringComparer.Ordinal)),
                      r.Status, r.HttpMethod, r.HttpPath);
                a.Add(r.HttpStatusCode ?? -1, r.DurationNanos, r.SpanCount, r.HasRoot is { } root ? root ? 1 : 0 : -1);
                a.AddTime(r.StartTimeUnixNano);
                if (r.Partial is not null) a.InPart(r.Partial);
            }
        }
        return rows;
    }

    private static async Task<int> ListAsync(TraceStorageEngine e, (long From, long To) window, int round, string? service,
                                             SpanStatusCode? status, long? longer, Answer? a)
    {
        var page = await e.GetTraceListAsync(At(window.From), At(window.To + round), service, null, status, longer, null, ListRows);
        if (a is null) return page.Rows.Count;
        if (page.Capped && page.Rows.Count < ListRows) a.InPart("a page that is not full, and more below it");
        foreach (var t in page.Rows)
        {
            a.Add(t.TraceId.ToString(), t.RootSpanId.ToString(), t.Name, t.ServiceName,
                  string.Join(',', t.Services.Order(StringComparer.Ordinal)), t.RootStatus.ToString(), t.HttpMethod, t.HttpPath);
            a.Add(t.DurationNanos, t.SpanCount, t.HasRoot ? 1 : 0, t.HasError ? 1 : 0, t.HttpStatusCode);
            a.AddTime(t.RootStartNano);
        }
        return page.Rows.Count;
    }

    private static async Task<int> StatsAsync(TraceStorageEngine e, (long From, long To) window, int round, Answer? a)
    {
        var read = await e.GetWindowStatsAsync(At(window.From), At(window.To + round));
        if (a is null) return read.Services.Count;
        if (!read.Exact) a.InPart($"up to {read.OutsideAtMost} spans outside");
        foreach (var s in read.Services.OrderBy(static s => s.ServiceName, StringComparer.Ordinal))
        {
            a.Add(s.ServiceName, s.DurationSumNanos?.ToString(CultureInfo.InvariantCulture));
            a.Add(s.SpanCount, s.ErrorCount, s.MinDurationNanos, s.MaxDurationNanos);
            foreach (uint b in s.Buckets) a.Add(b);
        }
        return read.Services.Count;
    }

    private static async Task<int> GraphAsync(TraceStorageEngine e, (long From, long To) window, int round, Answer? a)
    {
        var graph = await e.GetServiceGraphAsync(At(window.From), At(window.To + round));
        if (a is not null)
        {
            foreach (var n in graph.Nodes.OrderBy(static n => n.ServiceName, StringComparer.Ordinal))
                a.Add(n.ServiceName, n.SpanCount.ToString(CultureInfo.InvariantCulture), n.ErrorRate.ToString("G9", CultureInfo.InvariantCulture), n.P95Ms.ToString("G9", CultureInfo.InvariantCulture));
            foreach (var x in graph.Edges.OrderBy(static x => x.From, StringComparer.Ordinal).ThenBy(static x => x.To, StringComparer.Ordinal))
            {
                a.Add(x.From, x.To, x.P95Ms.ToString("G9", CultureInfo.InvariantCulture));
                a.Add(x.CallCount, x.ErrorCount);
            }
        }
        return graph.Edges.Length;
    }

    private static async Task<int> VolumeAsync(TraceStorageEngine e, (long From, long To) window, int round, Answer? a)
    {
        var v = await e.GetTraceVolumeAsync(At(window.From), At(window.To + round), 60);
        if (a is not null)
        {
            a.Add(v.TotalTraces, v.ErrorTraces);
            foreach (double x in v.TotalSparkline) a.Add((long)x);
            foreach (double x in v.ErrorSparkline) a.Add((long)x);
        }
        return v.TotalTraces;
    }

    private static readonly SpanGroupKey[] s_byName = [SpanGroupKey.Parse("service"), SpanGroupKey.Parse("name")];

    private static async Task<int> GroupsAsync(TraceStorageEngine e, string text, (long From, long To) window, Answer? a)
    {
        var read = await TraceQLExecutor.AggregateAsync(e, TraceQLParser.Parse(text), At(window.From), At(window.To), s_byName,
                                                        TraceQLExecutor.MaxAggregateSpans, 100, CancellationToken.None);
        if (a is not null)
        {
            if (read.Truncated) a.InPart($"the newest {read.SpansMatched} spans");
            foreach (var g in read.Groups)
            {
                foreach (var part in g.Key) a.Add(part.Text);
                a.Add(g.Count, g.Errors, g.MinDurationNanos, g.MaxDurationNanos);
            }
        }
        return read.Groups.Count;
    }

    private static async Task<int> TableAsync(TraceStorageEngine e, string text, (long From, long To) window, int round, Answer? a)
    {
        var table = await new StatementExecutor(NoEvents.Instance, headerScan: null, new TraceSpanSource(e))
            .ExecuteAsync(AggregationParser.ParseStatement(text), At(window.From), At(window.To + round));
        if (a is not null)
        {
            if (table.PartialReason is { } reason) a.InPart(reason);
            // Groups that tie come in no promised order, so the hash is of the rows sorted, and the order that was asked for is looked at by itself.
            if (text.EndsWith("order by n desc", StringComparison.Ordinal))
            {
                int  n    = table.Columns.Select(static c => c.Name).ToList().IndexOf("n");
                long last = long.MaxValue;
                foreach (var row in table.Rows)
                {
                    long count = Convert.ToInt64(row[n], CultureInfo.InvariantCulture);
                    if (count > last) throw new InvalidOperationException("the groups did not come largest first: " + text);
                    last = count;
                }
            }
            foreach (string line in table.Rows.Select(static row => string.Join('\u0002', row.Select(static v => v switch
                     {
                         null     => "\u0001",
                         double d => d.ToString("G12", CultureInfo.InvariantCulture),
                         _        => Convert.ToString(v, CultureInfo.InvariantCulture),
                     }))).Order(StringComparer.Ordinal))
                a.Add(line);
        }
        return table.Rows.Count;
    }

    /// <summary>The events of a store that has none: a query of spans reads no event.</summary>
    private sealed class NoEvents : IQueryExecutor
    {
        public static readonly NoEvents Instance = new();
        public async IAsyncEnumerable<LogEvent> ExecuteAsync(
            QueryRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    /// <summary>
    /// A hash of everything a client can see in an answer. Times go in as a distance from the
    /// newest instant of the corpus, so a run on another day compares.
    /// </summary>
    private sealed class Answer(long newest)
    {
        private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        /// <summary>Why the answer was only a part of one, when it was.</summary>
        public string? Partial { get; private set; }

        public void InPart(string why) => Partial ??= why;

        public void Add(params ReadOnlySpan<string?> values)
        {
            foreach (string? s in values)
            {
                _sha.AppendData(Encoding.UTF8.GetBytes(s ?? "\u0001"));
                _sha.AppendData([0]);
            }
        }

        public void Add(params ReadOnlySpan<long> values)
        {
            Span<byte> b = stackalloc byte[8];
            foreach (long v in values)
            {
                BinaryPrimitives.WriteInt64LittleEndian(b, v);
                _sha.AppendData(b);
            }
        }

        public void AddTime(long nanos) => Add(nanos - newest);

        public void Add(SpanRecord s)
        {
            Add(s.TraceId.ToString(), s.SpanId.ToString(), s.ParentSpanId.ToString(), s.Name, s.ServiceName);
            Add((long)s.Kind, (long)s.Status, s.HttpStatusCode, s.DurationNanos);
            AddTime(s.StartTimeUnixNano);
            // By name: the order they are kept in is the store's own business.
            foreach (var (key, value) in (s.Attributes ?? new Dictionary<string, object?>()).OrderBy(static p => p.Key, StringComparer.Ordinal))
                Add(key, value?.GetType().Name, value is double d ? d.ToString("R", CultureInfo.InvariantCulture) : Convert.ToString(value, CultureInfo.InvariantCulture));
        }

        public string Sha() => Convert.ToHexStringLower(_sha.GetHashAndReset())[..16];
    }

    // ── Records ──────────────────────────────────────────────────────────────

    private sealed record Corpus(int Seed, double Hours, long NewestNano, SpanCorpus.Samples Samples);

    private sealed record AtRest(double OpenMs, long HeapBytes, long PrivateBytes);

    private sealed record Weight(
        int Files, int SpanCount, long Spans, long TraceIndex, long Services, long Blooms,
        long Stats, long Graph, long Summary, long Index, long Other)
    {
        public long Total => Spans + TraceIndex + Services + Blooms + Stats + Graph + Summary + Index + Other;

        public void Print(string name)
        {
            string Each(long bytes) => (bytes / (double)SpanCount).ToString("F1", CultureInfo.InvariantCulture);
            Console.WriteLine($"{name,-12} {Files,6} {Each(Total),8} {Each(Spans),8} {Each(TraceIndex),9} {Each(Services),9} {Each(Blooms),8} " +
                              $"{Each(Stats),8} {Each(Graph),10} {Each(Summary),10} {Each(Index),8}");
        }
    }

    private sealed record QueryResult(
        string Name, string Text, int Rows, string Answer, double Ms, double CpuMs, long AllocatedBytes, int Blocks, string? Partial);

    private sealed record Result(
        string Runtime, int Cores, Corpus Corpus, int FlushSpans, int MergeEvery, LogEngineBaseline.Phase[] Phases,
        int Flushes, int Merges, long FlushedBytes, long MergedBytes, Weight AfterFlush, Weight AfterMerge, AtRest AtRest,
        QueryResult[] Queries);
}
