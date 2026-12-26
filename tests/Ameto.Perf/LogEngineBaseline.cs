using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ameto.Core;
using Ameto.Core.Serialization;
using Ameto.Indexing;
using Ameto.Ingestion;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Storage;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Ameto.Perf;

/// <summary>
/// The log engine end to end over one corpus: what ingest, flush and merge cost, what the files
/// weigh section by section, and what a fixed set of queries takes and ANSWERS. It is the yardstick
/// for a change of the storage format: run it before and after, compare the numbers, and require
/// the answers to be equal.
///
/// <code>
///   dotnet run -c Release --project tests/Ameto.Perf -- baseline --corpus loggen --events 1000000 --out result.json
///   dotnet run -c Release --project tests/Ameto.Perf -- baseline --corpus D:\data\segments --redact --out result.json
///   … --against earlier.json     also compares the answers, and exits 1 when one differs
///   … --page-rows 2048 --page-bytes 262144     writes pages of another size than the default
///   … --term-bits 12 --trigram-bits 8 --gram-bits 10     the bits a page's filters spend on an entry; 0 leaves a filter out
///   … --no-copy     a merge builds every page from its rows, and moves none as it is
///   … --merge-every 1     merges after every flush, as a running server does, not once at the end
///   … --pin 2 --warm-ms 30     for telling the machine from the engine: see <see cref="Pin"/> and <see cref="s_warmMs"/>
/// </code>
///
/// <para>The corpus is either the seeded generator of tools/loggen or a folder of existing
/// <c>.seg</c> files, re-ingested through the same CLEF path. Queries are derived from the events
/// themselves (the busiest service, a rare id, a numeric percentile…), so both corpora are asked
/// the same KINDS of question. Nothing here calls into a format detail except
/// <see cref="Weigh"/>, which splits a file into its sections.</para>
///
/// <para>Figures are process-wide. Run it in Release, alone in the process, and read wall clock
/// only from a quiet machine; sizes, answers and (nearly) allocations do not depend on one.</para>
/// </summary>
internal static partial class LogEngineBaseline
{
    private const int BatchEvents = 1_000;
    private const int PageSize    = 500;
    private const double MB       = 1048576.0;

    public static async Task<int> RunAsync(string[] args)
    {
        string? Arg(string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        string corpus     = Arg("--corpus") ?? "loggen";
        int    events     = int.Parse(Arg("--events") ?? "1000000", CultureInfo.InvariantCulture);
        int    flushEvery = int.Parse(Arg("--flush-every") ?? "125000", CultureInfo.InvariantCulture);
        int    rounds     = int.Parse(Arg("--rounds") ?? "5", CultureInfo.InvariantCulture);
        int    seed       = int.Parse(Arg("--seed") ?? "42", CultureInfo.InvariantCulture);
        string work       = Arg("--work") ?? Path.GetTempPath();
        string? outFile   = Arg("--out");
        bool   redact     = args.Contains("--redact");

        // The page a segment is cut into, for choosing its size by what the queries and the
        // merges then cost. Process-wide, and set before any writer exists.
        if (Arg("--page-rows") is { } pageRows)
            SegmentWriter.DefaultPageRows = int.Parse(pageRows, CultureInfo.InvariantCulture);
        if (Arg("--page-bytes") is { } pageBytes)
            SegmentWriter.DefaultPageBytesCut = int.Parse(pageBytes, CultureInfo.InvariantCulture);

        // Whether a merge moves the pages it can (the default) or builds every page again: the
        // two runs side by side are what moving saves. Process-wide, like the page size.
        if (args.Contains("--no-copy")) SegmentWriter.DefaultCopiesReadyPages = false;

        // When the merges run. By default once, after the last flush: every file merged is then a
        // flushed one, and each byte is merged once. A server merges as it goes — what it merged
        // is merged again with what came after, a byte several times on its way up — and that is
        // what a count of flushes here stands for: after every so many, the merges run until
        // nothing is left for them.
        int mergeEvery = int.Parse(Arg("--merge-every") ?? "0", CultureInfo.InvariantCulture);
        if (Arg("--pin") is { } pin) Pin(int.Parse(pin, CultureInfo.InvariantCulture));
        s_warmMs = int.Parse(Arg("--warm-ms") ?? "0", CultureInfo.InvariantCulture);

        // The index a segment gets names pages; these are the bits each of its filters spends on
        // an entry — a filter given no bits is not written. ("--index pages" is still taken from
        // a command line written when there was another index to choose.)
        if (Arg("--index") is { } kind && kind != "pages")
            throw new ArgumentException($"--index {kind}: the index that named rows is gone; a segment's index names pages");
        int Number(string name, int otherwise) =>
            Arg(name) is { } text ? int.Parse(text, CultureInfo.InvariantCulture) : otherwise;
        var d = PageIndexOptions.Default;
        var pageIndex = d with
        {
            TermBits    = Number("--term-bits", d.TermBits),
            TrigramBits = Number("--trigram-bits", d.TrigramBits),
            GramBits    = Number("--gram-bits", d.GramBits),
            GramLength  = Number("--gram-length", d.GramLength),
            GramWindow  = Number("--gram-window", d.GramWindow),
        };

        CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        Console.OutputEncoding = Encoding.UTF8;
#if DEBUG
        Console.Error.WriteLine("warning: a Debug build — the CPU and wall-clock figures mean nothing.");
#endif

        string dir = Path.Combine(work, "ameto-baseline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // The newest event sits at the last UTC midnight: inside every level's retention, and
            // aligned the same way on any day, so merge buckets fall alike from run to run.
            var newest = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);

            string bodies = Path.Combine(dir, "corpus.bin");
            int count = corpus == "loggen"
                ? WriteGenerated(bodies, events, seed, newest)
                : await WriteFromSegmentsAsync(bodies, corpus, newest);
            Console.WriteLine($"corpus {(redact ? "(segments)" : corpus)}: {count:N0} events, " +
                              $"{new FileInfo(bodies).Length / MB:F1} MB of CLEF msgpack, flush every {flushEvery:N0}");
            Console.WriteLine($"pages of up to {SegmentWriter.DefaultPageRows:N0} rows or " +
                              $"{SegmentWriter.DefaultPageBytesCut:N0} staged bytes");
            Console.WriteLine($"index: names pages — bits an entry: terms {pageIndex.TermBits}, trigrams {pageIndex.TrigramBits}, " +
                              $"grams {pageIndex.GramBits} (of {pageIndex.GramLength}, one kept in {pageIndex.GramWindow})");

            // The bodies alone, for a prototype that wants the same events without the engine.
            if (Arg("--export") is { } export)
            {
                File.Copy(bodies, export, overwrite: true);
                return 0;
            }

            var result = await MeasureAsync(Path.Combine(dir, "data"), bodies, count, flushEvery, rounds, newest, redact, pageIndex, mergeEvery);
            if (outFile is not null)
                await File.WriteAllTextAsync(outFile, JsonSerializer.Serialize(
                    result with { Corpus = redact ? "segments" : corpus, Seed = seed },
                    new JsonSerializerOptions { WriteIndented = true }));
            return Arg("--against") is { } before ? Compare(before, result) : 0;
        }
        finally
        {
            Ameto.Testing.TestDataDirectory.Delete(dir);
        }
    }

    /// <summary>1 when any query answers differently than in the earlier result, or was not asked there.</summary>
    private static int Compare(string earlierFile, Result now)
    {
        var earlier = JsonSerializer.Deserialize<Result>(File.ReadAllText(earlierFile))!;
        if (earlier.EventCount != now.EventCount)
            throw new InvalidOperationException($"not the same corpus: {earlier.EventCount} events there, {now.EventCount} here");
        int different = 0;
        Console.WriteLine();
        foreach (var q in now.Queries)
        {
            var e = earlier.Queries.FirstOrDefault(e => e.Name == q.Name);
            if (e is null)
            {
                // A question the earlier run did not ask has no answer there to differ from.
                Console.WriteLine($"not asked then: {q.Name}: {q.Rows} rows now");
                continue;
            }
            if (e.Answer == q.Answer && e.Rows == q.Rows) continue;
            different++;
            Console.WriteLine($"ANSWER DIFFERS: {q.Name}: {e.Rows} rows then, {q.Rows} now");
        }
        Console.WriteLine($"{now.Queries.Length} answers compared, {different} differ");
        return different == 0 ? 0 : 1;
    }

    // ── Corpus ───────────────────────────────────────────────────────────────
    // Request bodies on disk, [events][length][bytes]…, so a million events are neither held on the
    // heap during the run nor generated inside a measured window.

    private static int WriteGenerated(string path, int events, int seed, DateTimeOffset newest)
    {
        // One day of steady traffic. Distinct timestamps, so the order of an answer is settled by
        // the corpus and not by the ids an engine hands out.
        long step = TimeSpan.TicksPerDay / events;
        long tick = newest.UtcTicks - step * events;
        var  gen  = new EventGenerator(new Random(seed)) { Clock = () => new DateTimeOffset(tick += step, TimeSpan.Zero) };
        var  buf  = new ArrayBufferWriter<byte>(512 * 1024);

        using var file = new BinaryWriter(File.Create(path));
        for (int left = events; left > 0; left -= BatchEvents)
        {
            buf.ResetWrittenCount();
            int n = Math.Min(left, BatchEvents);
            gen.WriteBatch(buf, n);
            file.Write(n);
            file.Write(buf.WrittenCount);
            file.Write(buf.WrittenSpan);
        }
        return events;
    }

    /// <summary>
    /// Existing segments as CLEF bodies, shifted in time as a whole so the newest event lands on
    /// <paramref name="newest"/> and nothing in them is past retention.
    /// </summary>
    private static async Task<int> WriteFromSegmentsAsync(string path, string folder, DateTimeOffset newest)
    {
        var segments = new List<SegmentInfo>();
        foreach (string f in Directory.EnumerateFiles(folder, "*.seg"))
            using (var r = SegmentReader.Open(f)) segments.Add(r.Info);
        if (segments.Count == 0) throw new InvalidOperationException("no .seg files in the corpus folder");
        segments.Sort(static (a, b) => a.MinTimestampTicks != b.MinTimestampTicks
            ? a.MinTimestampTicks.CompareTo(b.MinTimestampTicks)
            : string.CompareOrdinal(Path.GetFileName(a.FilePath), Path.GetFileName(b.FilePath)));
        long shift = newest.UtcTicks - segments.Max(static s => s.MaxTimestampTicks);

        using var file = new BinaryWriter(File.Create(path));
        var one   = new ArrayBufferWriter<byte>(64 * 1024);
        var batch = new ArrayBufferWriter<byte>(4 * 1024 * 1024);
        int total = 0, inBatch = 0;

        void EndBatch()
        {
            if (inBatch == 0) return;
            var body = new ArrayBufferWriter<byte>(batch.WrittenCount + 8);
            var w = new MessagePackWriter(body);
            w.WriteArrayHeader(inBatch);
            w.WriteRaw(batch.WrittenSpan);
            w.Flush();
            file.Write(inBatch);
            file.Write(body.WrittenCount);
            file.Write(body.WrittenSpan);
            batch.ResetWrittenCount();
            inBatch = 0;
        }

        foreach (var s in segments)
        {
            using var reader = SegmentReader.Open(s.FilePath);
            await foreach (var ev in reader.ReadEventsAsync(null, null, false, CancellationToken.None))
            {
                one.ResetWrittenCount();
                WriteClef(one, ev, shift);
                batch.Write(one.WrittenSpan);
                total++;
                if (++inBatch == BatchEvents || batch.WrittenCount > 2 * 1024 * 1024) EndBatch();
            }
        }
        EndBatch();
        return total;
    }

    private static void WriteClef(IBufferWriter<byte> output, LogEvent ev, long shift)
    {
        int propCount = 0;
        ReadOnlyMemory<byte> props = default;
        if (!ev.RawProperties.IsEmpty)
        {
            var r = new MessagePackReader(ev.RawProperties);
            propCount = r.ReadMapHeader();
            props = ev.RawProperties[(int)r.Consumed..];
        }
        bool trace = (ev.TraceIdHi | ev.TraceIdLo) != 0;

        var w = new MessagePackWriter(output);
        w.WriteMapHeader(3 + propCount + (trace ? 1 : 0) + (ev.SpanId != 0 ? 1 : 0)
                         + (ev.HasException ? 1 : 0) + (ev.ServiceName is null ? 0 : 1));
        w.Write(ClefFields.Timestamp);       w.Write(ev.Timestamp.AddTicks(shift).ToString("O", CultureInfo.InvariantCulture));
        w.Write(ClefFields.MessageTemplate); w.Write(ev.MessageTemplate);
        w.Write(ClefFields.Level);           w.Write(ev.Level.ToSeqString());
        if (ev.ServiceName is not null) { w.Write(ClefFields.ServiceName); w.Write(ev.ServiceName); }
        if (trace)                      { w.Write(ClefFields.TraceId);     w.Write($"{ev.TraceIdHi:x16}{ev.TraceIdLo:x16}"); }
        if (ev.SpanId != 0)             { w.Write(ClefFields.SpanId);      w.Write($"{ev.SpanId:x16}"); }
        if (ev.Exception is { } exc && ev.HasException) { w.Write(ClefFields.Exception); exc.Write(ref w); }
        if (propCount > 0) w.WriteRaw(props.Span);
        w.Flush();
    }

    // ── Telling the machine from the engine ──────────────────────────────────

    /// <summary>
    /// Holds the process to the first <paramref name="processors"/> logical processors, at high
    /// priority. A short burst of work — a small flush between two waits for the disk — is timed
    /// by where the scheduler puts it and at what clock that core is running, as much as by what
    /// it does; on one core every burst of the run meets the same conditions.
    /// </summary>
    internal static void Pin(int processors)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var me = Process.GetCurrentProcess();
        me.ProcessorAffinity = (nint)((1L << Math.Clamp(processors, 1, 62)) - 1);
        me.PriorityClass     = ProcessPriorityClass.High;
    }

    /// <summary>
    /// Milliseconds a core is kept busy right before each flush, outside every window. If a flush
    /// costs more after a merge that had little to compute, and this takes the difference away,
    /// the difference was the core coming up to speed and not the flush's own work.
    /// </summary>
    private static int s_warmMs;

    private static void KeepBusy(int milliseconds)
    {
        long t0 = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(t0).TotalMilliseconds < milliseconds) Thread.SpinWait(256);
    }

    // ── The run ──────────────────────────────────────────────────────────────

    private static async Task<Result> MeasureAsync(
        string data, string bodies, int count, int flushEvery, int rounds, DateTimeOffset newest, bool redact,
        PageIndexOptions pageIndex, int mergeEvery = 0)
    {
        Directory.CreateDirectory(data);
        var opts = new ServerOptions { DataDirectory = data };
        // The background maintenance loop is put off for the whole run: merges happen when this
        // asks for them, inside their own window.
        await using var engine = new StorageEngine(
            Options.Create(opts), new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance, maintenanceStartDelay: TimeSpan.FromDays(1));
        int depth = opts.Indexing.MaxPropertyFlattenDepth;
        engine.IndexSinkFactory = () => new PageIndexBuilder(depth, pageIndex);
        var endpoint = new IngestionEndpoint(engine, engine.TemplatePool, opts, NullLogger<IngestionEndpoint>.Instance);

        Meter ingest = new("ingest"), flush = new("flush"), merge = new("merge");
        long flushedBytes = 0, mergedBytes = 0, mergedPages = 0;
        int  merges = 0, flushes = 0;
        long copied0 = SegmentWriter.PagesCopied, stretched0 = SegmentWriter.PagesStretched;
        var  known = new HashSet<string>();

        // The files that appeared since the last look: their bytes, and — of a merge's — their pages.
        void Count(ref long bytes, bool pages)
        {
            foreach (var s in engine.ListSegments())
            {
                if (!known.Add(s.FilePath)) continue;
                bytes += new FileInfo(s.FilePath).Length;
                if (!pages) continue;
                using var written = SegmentReader.Open(s.FilePath);
                mergedPages += written.BlockCount;
            }
        }

        // What the merges did between the last flush and this one — 0 nothing, 1 merged and moved
        // no page, 2 moved pages — and what a flush took after each.
        int      passBefore = 0;
        int[]    flushesAfter = new int[3];
        double[] flushMsAfter = new double[3], flushUserAfter = new double[3], flushKernelAfter = new double[3];
        long[]   flushFaultsAfter = new long[3];

        async Task MergeToAFixpointAsync()
        {
            int  merged0 = merges;
            long moved0  = SegmentWriter.PagesCopied;
            try { await Passes(); }
            finally { passBefore = merges == merged0 ? 0 : SegmentWriter.PagesCopied == moved0 ? 1 : 2; }
        }

        async Task Passes()
        {
            while (true)
            {
                merge.Start();
                var outcome = await engine.MergeSmallSegmentsOnceAsync(CancellationToken.None);
                merge.Stop();
                if (outcome == MergeOutcome.NothingToMerge) break;
                if (outcome == MergeOutcome.Busy) { await Task.Delay(50); continue; }
                merges++;
                Count(ref mergedBytes, pages: true);
            }
        }

        // ── ingest and flush, alternating ────────────────────────────────────
        using (var file = new BinaryReader(File.OpenRead(bodies)))
        {
            byte[] body = [];
            int written = 0, inTier = 0;
            while (written < count)
            {
                int n = file.ReadInt32(), len = file.ReadInt32();
                if (body.Length < len) body = new byte[len + len / 4];
                file.BaseStream.ReadExactly(body.AsSpan(0, len));

                ingest.Start();
                using (var batch = endpoint.BeginBatch(len))
                {
                    LogEventSerializer.StreamBatch(body.AsMemory(0, len), batch, out int dropped);
                    var r = await batch.CommitAsync();
                    if (r.Ingested != n || dropped != 0)
                        throw new InvalidOperationException($"{n} events sent, {r.Ingested} ingested, {dropped} dropped");
                }
                ingest.Stop();

                written += n;
                inTier  += n;
                if (inTier >= flushEvery || written >= count)
                {
                    inTier = 0;
                    if (s_warmMs > 0) KeepBusy(s_warmMs);
                    long flushed0 = Stopwatch.GetTimestamp();
                    var  cpu0     = Environment.CpuUsage;
                    long faults0  = PageFaults();
                    flush.Start();
                    await engine.FlushHotTierAsync();
                    await Task.WhenAll(engine.InFlightFlushTasks());
                    flush.Stop();
                    flushesAfter[passBefore]++;
                    flushMsAfter[passBefore] += Stopwatch.GetElapsedTime(flushed0).TotalMilliseconds;
                    var cpu1 = Environment.CpuUsage;
                    flushUserAfter[passBefore]   += (cpu1.UserTime - cpu0.UserTime).TotalMilliseconds;
                    flushKernelAfter[passBefore] += (cpu1.PrivilegedTime - cpu0.PrivilegedTime).TotalMilliseconds;
                    flushFaultsAfter[passBefore] += PageFaults() - faults0;
                    passBefore = 0;
                    Count(ref flushedBytes, pages: false);
                    if (mergeEvery > 0 && ++flushes % mergeEvery == 0) await MergeToAFixpointAsync();
                }
            }
        }
        long stored = engine.ListSegments().Sum(static s => (long)s.EventCount);
        if (stored != count) throw new InvalidOperationException($"{count} events sent, {stored} stored");
        // With merges between the flushes this is the store as the last flush left it, part of it merged already.
        var afterFlush = Weigh(engine);

        // ── merge to a fixpoint ──────────────────────────────────────────────
        await MergeToAFixpointAsync();
        long pagesCopied = SegmentWriter.PagesCopied - copied0, pagesStretched = SegmentWriter.PagesStretched - stretched0;
        if (engine.ColdMaintenancePassesStarted != 0) throw new InvalidOperationException("the maintenance loop ran inside the measurement");
        var afterMerge = Weigh(engine);

        Console.WriteLine();
        Console.WriteLine($"{"phase",-8} {"CPU µs/ev",10} {"wall ms",9} {"alloc B/ev",11} {"gen0/1/2",12} {"GC pause ms",12} {"peak private MB",16}");
        var phases = new[] { ingest, flush, merge }.Select(m => m.Report(count)).ToArray();
        Console.WriteLine($"merges {merges}; written to disk: flush {flushedBytes / MB:F1} MB + merge {mergedBytes / MB:F1} MB = " +
                          $"{(flushedBytes + mergedBytes) / (double)afterMerge.Total:F2}x of the final size");
        Console.WriteLine($"pages the merges wrote: {mergedPages:N0}, of them moved as they were {pagesCopied:N0}" +
                          $" ({(mergedPages == 0 ? 0 : 100.0 * pagesCopied / mergedPages):F0} %), built long to take a short tail {pagesStretched:N0}");
        if (mergeEvery > 0)
        {
            // Each: how many, and what one took — on the clock, in the process's own code, in the
            // kernel, and in pages of memory it had to be given.
            string After(int kind) => flushesAfter[kind] == 0
                ? "none"
                : $"{flushesAfter[kind]} of {flushMsAfter[kind] / flushesAfter[kind]:F1} ms" +
                  $" (user {flushUserAfter[kind] / flushesAfter[kind]:F1}, kernel {flushKernelAfter[kind] / flushesAfter[kind]:F1}," +
                  $" {flushFaultsAfter[kind] / flushesAfter[kind]:N0} page faults)";
            Console.WriteLine($"a flush after: no merge — {After(0)}; a merge that moved no page — {After(1)}; one that moved pages — {After(2)}");
        }
        Console.WriteLine();
        Console.WriteLine($"{"size, B/event",-14} {"files",6} {"total",8} {"events",8} {"inverted",9} {"trigram",8} {"bloom",7} {"index %",8}");
        afterFlush.Print("after flush");
        afterMerge.Print("after merge");

        var queries = await QueriesAsync(engine, opts, rounds, newest, redact);
        return new Result(
            RuntimeInformation.FrameworkDescription, Environment.ProcessorCount,
            "", 0, count, flushEvery, phases, merges, flushedBytes, mergedBytes, afterFlush, afterMerge, queries,
            mergedPages, pagesCopied, pagesStretched);
    }

    /// <summary>The files as they lie, split into the index sections and the rest (blocks, block index, directories).</summary>
    private static Weight Weigh(StorageEngine engine)
    {
        long total = 0, inverted = 0, trigram = 0, bloom = 0, events = 0;
        long pageTerms = 0, pageTrigrams = 0, pageGrams = 0, pageRanges = 0;
        int files = 0, groups = 0, pages = 0, indexedPages = 0;
        foreach (var s in engine.ListSegments())
        {
            files++;
            events += s.EventCount;
            total  += new FileInfo(s.FilePath).Length;
            using var r = SegmentReader.Open(s.FilePath);
            for (int g = 0; g < r.Groups.Length; g++)
            {
                groups++;
                pages += r.Groups[g].BlockCount;
                using (var x = r.RentInvertedIndexBytes(g))
                {
                    inverted += x.Span.Length;
                    // A page index lies where the inverted section did: weighed with it, and its
                    // three filters and its ranges of numbers apart.
                    if (r.IndexSectionLead(g) == PageIndexSection.Magic &&
                        PageIndexSection.TryOpen(x.Span, r.Groups[g].BlockCount, out var index))
                    {
                        indexedPages += index.Pages;
                        for (int p = 0; p < index.Pages; p++)
                        {
                            var (terms, trigrams, grams) = index.FilterBytes(p);
                            pageTerms    += terms;
                            pageTrigrams += trigrams;
                            pageGrams    += grams;
                            pageRanges   += index.RangeBytes(p);
                        }
                    }
                }
                // A group's other two slots, which no builder of this build fills.
                trigram += r.SectionLength(r.Groups[g].TrigramOffset);
                bloom   += r.SectionLength(r.Groups[g].BloomOffset);
            }
        }
        return new Weight(files, groups, events, total, total - inverted - trigram - bloom, inverted, trigram, bloom,
                          pages, indexedPages, pageTerms, pageTrigrams, pageGrams, pageRanges);
    }

    // ── Queries ──────────────────────────────────────────────────────────────

    private static async Task<QueryResult[]> QueriesAsync(
        StorageEngine engine, ServerOptions opts, int rounds, DateTimeOffset newest, bool redact)
    {
        QueryExecutor NewExecutor() => new(
            engine, NullLogger<QueryExecutor>.Instance, Options.Create(opts));

        Question[] questions = (await Facts.ReadAsync(NewExecutor())).Questions();

        Console.WriteLine();
        Console.WriteLine($"{"query",-26} {"rows",8} {"first ms",9} {"again ms",9} {"CPU ms",8} {"alloc KB",10} {"pages",6} {"ruled",6} {"built",8}  filter");
        var results = new List<QueryResult>();
        foreach (var q in questions)
        {
            // The answer first, outside every window: it also warms the JIT and the page cache, so
            // "first" below means an executor that has not run the query, and nothing else.
            var (rows, sha) = await AnswerAsync(NewExecutor(), engine, q, newest);

            var first = new double[rounds];
            for (int i = 0; i < rounds; i++)
            {
                var exec = NewExecutor();
                long t0 = Stopwatch.GetTimestamp();
                await DrainAsync(exec, engine, q);
                first[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            }

            // Repeated for half a second at least: the process clock moves in steps of 15.6 ms on Windows,
            // and a query of one millisecond would read as nothing or as a step.
            var again = new List<double>();
            double cpu; long alloc; int pages, ruled; long built;
            {
                var exec = NewExecutor();
                await DrainAsync(exec, engine, q);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                long   a0 = GC.GetTotalAllocatedBytes(precise: true);
                double c0 = Environment.CpuUsage.TotalTime.TotalMilliseconds;
                long begun = Stopwatch.GetTimestamp();
                while (again.Count < rounds || Stopwatch.GetElapsedTime(begun).TotalMilliseconds < 500)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    await DrainAsync(exec, engine, q);
                    again.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                }
                cpu   = (Environment.CpuUsage.TotalTime.TotalMilliseconds - c0) / again.Count;
                alloc = (GC.GetTotalAllocatedBytes(precise: true) - a0) / again.Count;

                // Once more, outside the windows, for what the query opened: nothing else reads here.
                long p0 = SegmentReader.PagesOpened, b0 = SegmentReader.RowsMaterialised, r0 = QueryExecutor.PagesRuledOut;
                await DrainAsync(exec, engine, q);
                pages = (int)(SegmentReader.PagesOpened - p0);
                built = SegmentReader.RowsMaterialised - b0;
                ruled = (int)(QueryExecutor.PagesRuledOut - r0);
            }

            var res = new QueryResult(q.Name, redact ? null : q.Text, rows, sha, Median(first), Median([.. again]), cpu, alloc, pages, built, ruled);
            results.Add(res);
            Console.WriteLine($"{res.Name,-26} {res.Rows,8:N0} {res.FirstMs,9:F1} {res.AgainMs,9:F1} {res.CpuMs,8:F1} {res.AllocatedBytes / 1024.0,10:N0} {res.PagesOpened,6:N0} {res.PagesRuledOut,6:N0} {res.RowsBuilt,8:N0}  {(redact ? "" : q.Text)}");
        }
        return [.. results];
    }

    internal static double Median(double[] v)
    {
        Array.Sort(v);
        return v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
    }

    private static QueryRequest Page(string? filter) => new() { Filter = filter, Count = PageSize, Direction = QueryDirection.Backward };

    private static async Task DrainAsync(QueryExecutor exec, StorageEngine engine, Question q)
    {
        if (AggregationParser.TryParse(q.Text, out var agg))
        {
            await new AggregationExecutor(exec, headerScan: engine).ExecuteAsync(agg!, null, null);
            return;
        }
        await foreach (var _ in exec.ExecuteAsync(Page(q.Text), CancellationToken.None)) { }
    }

    /// <summary>
    /// Rows and a hash of everything a client can see in them except the id, which an engine
    /// assigns as it ingests. Times are hashed as a distance from the newest event, so a run on
    /// another day compares.
    /// </summary>
    private static async Task<(int Rows, string Sha)> AnswerAsync(QueryExecutor exec, StorageEngine engine, Question q, DateTimeOffset newest)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string? s) { sha.AppendData(Encoding.UTF8.GetBytes(s ?? "\u0001")); sha.AppendData([0]); }
        int rows = 0;

        if (AggregationParser.TryParse(q.Text, out var agg))
        {
            var r = await new AggregationExecutor(exec, headerScan: engine).ExecuteAsync(agg!, null, null);
            if (r.Partial) throw new InvalidOperationException($"{q.Name}: partial, {r.PartialReason}");
            // Rows that tie on the first column come in no promised order, and a sum of doubles
            // depends on the order they were added in: sorted by key, twelve digits.
            foreach (var line in r.Rows
                         .Select(static row => string.Join('\u0002', row.Key.Select(static k => k ?? "\u0001")) + "=" +
                             string.Join(',', row.Values.Select(static v => v?.ToString("G12", CultureInfo.InvariantCulture) ?? "null")))
                         .Order(StringComparer.Ordinal))
            {
                rows++;
                Add(line);
            }
        }
        else
        {
            await foreach (var ev in exec.ExecuteAsync(Page(q.Text), CancellationToken.None))
            {
                rows++;
                Add((ev.Timestamp.UtcTicks - newest.UtcTicks).ToString(CultureInfo.InvariantCulture));
                Add(ev.Level.ToString());
                Add(ev.MessageTemplate);
                Add(ev.ServiceName);
                Add($"{ev.TraceIdHi:x16}{ev.TraceIdLo:x16}{ev.SpanId:x16}");
                Add(ev.RawProperties.IsEmpty ? null : MessagePackSerializer.ConvertToJson(ev.RawProperties));
                Add(ev.HasException ? JsonSerializer.Serialize(ev.Exception) : null);
            }
        }
        return (rows, Convert.ToHexStringLower(sha.GetHashAndReset())[..16]);
    }

    private sealed record Question(string Name, string? Text);

    /// <summary>What the corpus holds, read once through the engine, for picking values to ask about.</summary>
    private sealed class Facts
    {
        private sealed class Prop
        {
            public long Strings, Numbers;
            public readonly Dictionary<string, int> Values = [];        // strings, as many as there are
            public readonly List<double> Sample = [];                   // every 16th number
        }

        private readonly Dictionary<string, int>  _services = [], _templates = [], _exceptions = [];
        private readonly SortedDictionary<string, Prop> _props = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _failed = new(StringComparer.Ordinal);   // by property: an id-like value of an event that has an exception
        private string? _trace;
        private long _events;

        public static async Task<Facts> ReadAsync(QueryExecutor exec)
        {
            var f = new Facts();
            var all = new QueryRequest { Count = int.MaxValue, Direction = QueryDirection.Forward };
            await foreach (var ev in exec.ExecuteAsync(all, CancellationToken.None)) f.Add(ev);
            return f;
        }

        private void Add(LogEvent ev)
        {
            static void Count(Dictionary<string, int> d, string? k)
            {
                if (!string.IsNullOrEmpty(k)) CollectionsMarshal.GetValueRefOrAddDefault(d, k, out _)++;
            }
            _events++;
            Count(_services, ev.ServiceName);
            Count(_templates, ev.MessageTemplate);
            if (ev.HasException) Count(_exceptions, ev.Exception?.Type);
            if ((ev.TraceIdHi | ev.TraceIdLo) != 0 && _events % 1000 == 0 || _trace is null && ev.TraceIdHi != 0)
                _trace = $"{ev.TraceIdHi:x16}{ev.TraceIdLo:x16}";
            if (ev.Properties is not { } props) return;
            foreach (var (k, v) in props)
            {
                // A name that needs no quoting, so a question is about the search and not the parser.
                if (!k.All(char.IsAsciiLetterOrDigit) || !char.IsAsciiLetter(k[0])) continue;
                if (!_props.TryGetValue(k, out var p)) _props[k] = p = new Prop();
                if (v is string s)
                {
                    p.Strings++;
                    if (s.Length is > 0 and <= 128 && !s.Contains('\'')) Count(p.Values, s);
                    // The first in ordinal order, so that the question is the same from run to run.
                    if (ev.HasException && s.Length is >= 12 and <= 128 && !s.Contains('\'') && !s.Contains('"')
                        && (!_failed.TryGetValue(k, out string? least) || string.CompareOrdinal(s, least) < 0)) _failed[k] = s;
                }
                else if (v is sbyte or byte or short or ushort or int or uint or long or ulong or float or double
                         && p.Numbers++ % 16 == 0) p.Sample.Add(Convert.ToDouble(v, CultureInfo.InvariantCulture));
            }
        }

        private static string Top(Dictionary<string, int> d) =>
            d.OrderByDescending(static e => e.Value).ThenBy(static e => e.Key, StringComparer.Ordinal).First().Key;

        public Question[] Questions()
        {
            static string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
            static string Q(string s) => "'" + s.Replace("'", "''") + "'";

            // The property closest to "a new value every time", the one closest to a short enum, and
            // the number with the widest spread; ties go to the first name.
            var (idName, id) = _props.Where(static p => p.Value.Values.Keys.Any(static v => v.Length >= 12))
                                     .MaxBy(static p => p.Value.Values.Count(static v => v.Key.Length >= 12));
            var (enumName, en) = _props.Where(static p => p.Value.Values.Count is >= 2 and <= 50)
                                       .MaxBy(static p => p.Value.Strings);
            var (numName, num) = _props.Where(static p => p.Value.Sample.Count >= 100)
                                       .MaxBy(static p => p.Value.Sample.Distinct().Count());

            var ids = id.Values.Where(static v => v.Key.Length >= 12).OrderBy(static v => v.Value)
                               .ThenBy(static v => v.Key, StringComparer.Ordinal).Select(static v => v.Key).ToArray();
            string a = ids[ids.Length / 3], b = ids[ids.Length / 2], c = ids[ids.Length * 2 / 3];
            string rareEnum = en.Values.OrderBy(static v => v.Value).ThenBy(static v => v.Key, StringComparer.Ordinal).First().Key;
            num.Sample.Sort();
            double p50 = num.Sample[num.Sample.Count / 2], p999 = num.Sample[(int)(num.Sample.Count * 0.999)], top = num.Sample[^1];
            string service = Top(_services), template = Top(_templates);
            string[] words = [.. template.Split([' ', '{', '}', '(', ')', ':', ',', ';', '[', ']', '\'', '"', '@', '/'],
                                  StringSplitOptions.RemoveEmptyEntries)
                              .Where(static w => w.Length >= 4 && w.All(char.IsAsciiLetter)).Distinct().Take(2)];

            var q = new List<Question>
            {
                new("page, no filter",         null),
                new("level",                   "@l = 'Error'"),
                new("service",                 $"@service = {Q(service)}"),
                new("level and service",       $"@l = 'Error' and @service = {Q(service)}"),
                new("template",                $"@mt = {Q(template)}"),
                new("id, one event",           $"{idName} = {Q(a)}"),
                new("id, no such value",       $"{idName} = {Q(a + "-none")}"),
                new("id, in of three",         $"{idName} in [{Q(a)}, {Q(b)}, {Q(c)}]"),
                new("id, or of two",           $"{idName} = {Q(a)} or {idName} = {Q(b)}"),
                new("id, middle of it",        $"contains({idName}, {Q(a[2..^2])})"),
                new("id, end of it",           $"endsWith({idName}, {Q(a[^10..])})"),
                new("id, as plain text",       "\"" + a + "\""),
                new("short list, rare value",  $"{enumName} = {Q(rareEnum)}"),
                new("number, 0.1 % of them",   $"{numName} > {N(p999)}"),
                new("number, half of them",    $"{numName} > {N(p50)}"),
                new("number, the largest",     $"{numName} >= {N(top)}"),
                new("number, above the largest", $"{numName} > {N(top)}"),
                new("count by level",          "select count(*) group by @l"),
                new("count by service",        "select count(*) group by @service"),
                new("count by template",       "select count(*) group by @mt"),
                new("count where id",          $"select count(*) where {idName} = {Q(a)}"),
                new("count where number",      $"select count(*) where {numName} > {N(p999)}"),
                new("average by short list",   $"select count(*), avg({numName}), max({numName}) group by {enumName}"),
            };
            if (words.Length > 0)        q.Insert(10, new("words of a message", string.Join(' ', words)));
            if (_trace is not null)      q.Insert(5,  new("trace id", $"@tr = '{_trace}'"));
            if (_exceptions.Count > 0)   q.Insert(5,  new("exception type", $"@x.type = {Q(Top(_exceptions))}"));
            if (_exceptions.Count > 0)
            {
                // A field of the exception under an aggregate: every row that passes the page index is counted.
                q.Add(new("count where exception",   $"select count(*) where @x.type = {Q(Top(_exceptions))}"));
                q.Add(new("count by exception type", "select count(*) group by @x.type"));
            }
            if (_failed.TryGetValue(idName, out string? failed))
            {
                // Plain text that lands on pages of failures, where every row has an exception:
                // a row is built only if its texts — the exception's type and message among them — may hold the term.
                q.Add(new("id of a failure, as plain text", "\"" + failed + "\""));
            }
            return [.. q];
        }
    }

    // ── Meters and records ───────────────────────────────────────────────────

    /// <summary>Adds up the windows between Start and Stop, process-wide.</summary>
    internal sealed class Meter(string name)
    {
        private long _t0, _wall, _a0, _alloc, _peak;
        private TimeSpan _c0, _cpu, _p0, _pause;
        private int _g0, _g1, _g2, _n0, _n1, _n2;
        private Timer? _sampler;

        public void Start()
        {
            // 20 ms apart and allocating nothing; a window shorter than that is caught by the read at its end.
            _sampler ??= new Timer(static m => ((Meter)m!).SamplePeak(), this, Timeout.Infinite, Timeout.Infinite);
            _sampler.Change(20, 20);
            _a0 = GC.GetTotalAllocatedBytes();
            (_n0, _n1, _n2) = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
            _p0 = GC.GetTotalPauseDuration();
            _c0 = Environment.CpuUsage.TotalTime;
            _t0 = Stopwatch.GetTimestamp();
        }

        public void Stop()
        {
            _wall  += Stopwatch.GetTimestamp() - _t0;
            _cpu   += Environment.CpuUsage.TotalTime - _c0;
            _pause += GC.GetTotalPauseDuration() - _p0;
            _g0 += GC.CollectionCount(0) - _n0;
            _g1 += GC.CollectionCount(1) - _n1;
            _g2 += GC.CollectionCount(2) - _n2;
            _alloc += GC.GetTotalAllocatedBytes() - _a0;
            _sampler!.Change(Timeout.Infinite, Timeout.Infinite);
            SamplePeak();
        }

        private void SamplePeak()
        {
            long now = PrivateBytes();
            if (now > Volatile.Read(ref _peak)) Volatile.Write(ref _peak, now);
        }

        public Phase Report(long events)
        {
            _sampler?.Dispose();
            var p = new Phase(name, _cpu.TotalMilliseconds, _wall * 1000.0 / Stopwatch.Frequency, _alloc, _g0, _g1, _g2,
                              _pause.TotalMilliseconds, _peak, _cpu.TotalMicroseconds / events, _alloc / (double)events);
            Console.WriteLine($"{p.Name,-8} {p.CpuMicrosPerEvent,10:F2} {p.WallMs,9:F0} {p.AllocatedPerEvent,11:F0} {$"{p.Gen0}/{p.Gen1}/{p.Gen2}",12} {p.GcPauseMs,12:F0} {p.PeakPrivateBytes / MB,16:F0}");
            return p;
        }
    }

    /// <summary>Page faults of the process so far: memory it touched that had to be given to it or brought back.</summary>
    private static long PageFaults()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        var c = new MemoryCounters { Size = (uint)Marshal.SizeOf<MemoryCounters>() };
        return GetProcessMemoryInfo(-1, ref c, c.Size) ? c.PageFaultCount : 0;
    }

    /// <summary>Memory only this process has: its private bytes on Windows, its anonymous resident pages on Linux — what a container's limit counts and cannot take back.</summary>
    internal static long PrivateBytes()
    {
        if (OperatingSystem.IsLinux())
        {
            Span<byte> text = stackalloc byte[4096];
            using var status = File.OpenHandle("/proc/self/status");
            ReadOnlySpan<byte> line = text[..RandomAccess.Read(status, text, 0)];
            int at = line.IndexOf("RssAnon:"u8);
            if (at < 0) return Environment.WorkingSet;
            line = line[(at + 8)..].TrimStart("\t "u8);
            return System.Buffers.Text.Utf8Parser.TryParse(line, out long kilobytes, out _) ? kilobytes * 1024 : Environment.WorkingSet;
        }
        if (!OperatingSystem.IsWindows()) return Environment.WorkingSet;
        var c = new MemoryCounters { Size = (uint)Marshal.SizeOf<MemoryCounters>() };
        return GetProcessMemoryInfo(-1, ref c, c.Size) ? (long)c.PrivateUsage : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCounters
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSet, WorkingSet, QuotaPeakPaged, QuotaPaged, QuotaPeakNonPaged, QuotaNonPaged,
                     Pagefile, PeakPagefile, PrivateUsage;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessMemoryInfo(nint process, ref MemoryCounters counters, uint size);

    internal sealed record Phase(
        string Name, double CpuMs, double WallMs, long AllocatedBytes, int Gen0, int Gen1, int Gen2, double GcPauseMs,
        long PeakPrivateBytes, double CpuMicrosPerEvent, double AllocatedPerEvent);

    private sealed record Weight(
        int Files, int Groups, long EventCount, long Total, long Events, long Inverted, long Trigram, long Bloom,
        int Pages = 0, int IndexedPages = 0, long PageTerms = 0, long PageTrigrams = 0, long PageGrams = 0, long PageRanges = 0)
    {
        public void Print(string name)
        {
            Console.WriteLine(
                $"{name,-14} {Files,6} {Total / (double)EventCount,8:F1} {Events / (double)EventCount,8:F1} {Inverted / (double)EventCount,9:F1} " +
                $"{Trigram / (double)EventCount,8:F1} {Bloom / (double)EventCount,7:F1} {100.0 * (Inverted + Trigram + Bloom) / Total,8:F1}");
            // The page index is the "inverted" column above; here its three filters and its ranges
            // of numbers apart, and what is left of it (headers, directories, lists, checksums).
            if (IndexedPages > 0)
                Console.WriteLine(
                    $"{"",-14} {"",6} page index of {IndexedPages:N0} of {Pages:N0} pages: terms {PageTerms / (double)EventCount:F2}, " +
                    $"trigrams {PageTrigrams / (double)EventCount:F2}, grams {PageGrams / (double)EventCount:F2}, " +
                    $"ranges {PageRanges / (double)EventCount:F2}, " +
                    $"frame {(Inverted - PageTerms - PageTrigrams - PageGrams - PageRanges) / (double)EventCount:F2} B/event");
        }
    }

    private sealed record QueryResult(
        string Name, string? Text, int Rows, string Answer, double FirstMs, double AgainMs, double CpuMs, long AllocatedBytes,
        int PagesOpened = 0, long RowsBuilt = 0, int PagesRuledOut = 0);

    private sealed record Result(
        string Runtime, int Cores, string Corpus, int Seed, int EventCount, int FlushEvery, Phase[] Phases, int Merges,
        long FlushedBytes, long MergedBytes, Weight AfterFlush, Weight AfterMerge, QueryResult[] Queries,
        long MergedPages = 0, long PagesCopied = 0, long PagesStretched = 0);
}
