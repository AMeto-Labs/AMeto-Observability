using System.Buffers;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;
using Xunit;
using Xunit.Abstractions;

namespace Ameto.Perf;

// xUnit1031 (blocking task operations) is off for this probe deliberately: it waits for each call
// where it makes it. These waits are on CPU-bound work with no synchronization context, so the
// deadlock the rule guards does not exist here.
//
// Every figure below is PROCESS-WIDE, GC.GetTotalAllocatedBytes(precise: true), read by Measure
// after a full collection, and not per thread: the header scan runs in a Parallel.For across
// segments, on pool threads, where a per-thread counter sees none of it. A process-wide counter
// also counts any other thread's allocations, and no other test runs beside this probe: the Perf
// assembly turns test parallelization off.
#pragma warning disable xUnit1031

/// <summary>
/// What a header-only <c>count(*)</c> costs, on the two roads it can take.
///
/// <para>old — the ordered k-way merge: every event in the window decoded into a LogEvent, its
/// properties copied, its exception rebuilt, then three columns read off it and thrown away;<br/>
/// new — the header scan behind <c>/api/events/counts</c>: timestamp, level and service pool
/// index, in parallel across segments, never materialising an event at all.</para>
///
/// <para>The corpus is deliberately fat — a realistic property map per event — because that is
/// the part the header road does not pay for, and a probe over empty events would report a
/// difference several times smaller than the one a real window shows.</para>
/// </summary>
public sealed class AggregationPathProbe
{
    private const int Events = 60_000;

    private static readonly DateTimeOffset Base = new(2026, 8, 24, 9, 0, 0, TimeSpan.Zero);
    private static readonly string[] Services = ["checkout", "billing", "gateway", "Bureau.API", "identity"];

    private readonly ITestOutputHelper _out;
    public AggregationPathProbe(ITestOutputHelper o) => _out = o;

    [Fact]
    public void HeaderScanBeatsTheOrderedEventScan()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ameto-aggpath-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var opts = new ServerOptions { DataDirectory = dir };
        var engine = new StorageEngine(
            Options.Create(opts),
            new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        try
        {
            engine.IndexSinkFactory = static () => new PageIndexBuilder();
            Fill(engine);

            var query    = new QueryExecutor(engine, NullLogger<QueryExecutor>.Instance);
            var scanOnly = new AggregationExecutor(query);
            var withHdr  = new AggregationExecutor(query, headerScan: engine);

            // `group by @l` and not `group by ['service.name']`: the header aggregator keys
            // services case-insensitively and folds empty/absent names together, so the service
            // grouping is DECLINED for correctness and stays on the scan road (see
            // AggregationHeaderPathTests). Levels are a closed set of canonical spellings, so
            // that grouping is exact — and it meets the same per-event decode either way, which
            // is what this probe weighs.
            Assert.True(AggregationParser.TryParse("select count(*) group by @l", out var q));
            var from = Base.AddMinutes(-1);
            var to   = Base.AddDays(2);

            // Same table out of both, or the comparison means nothing.
            var a = scanOnly.ExecuteAsync(q!, from, to).GetAwaiter().GetResult();
            var b = withHdr.ExecuteAsync(q!, from, to).GetAwaiter().GetResult();
            Assert.Equal(a.Rows.Count, b.Rows.Count);
            for (int i = 0; i < a.Rows.Count; i++)
            {
                Assert.Equal(a.Rows[i].Key[0],    b.Rows[i].Key[0]);
                Assert.Equal(a.Rows[i].Values[0], b.Rows[i].Values[0]);
            }
            Assert.Equal((double)Events, a.Rows.Sum(r => r.Values[0] ?? 0));

            var (scanMs, scanBytes) = Measure(3, () => scanOnly.ExecuteAsync(q!, from, to).GetAwaiter().GetResult());
            var (hdrMs,  hdrBytes)  = Measure(3, () => withHdr.ExecuteAsync(q!, from, to).GetAwaiter().GetResult());

            _out.WriteLine($"{Events:N0} events, {a.Rows.Count} levels, both tiers");
            _out.WriteLine($"ordered event scan : {scanMs,8:F1} ms | {scanBytes / (1024.0 * 1024.0),7:F1} MB allocated | {scanBytes / (double)Events,6:F0} B/event");
            _out.WriteLine($"parallel header scan: {hdrMs,8:F1} ms | {hdrBytes / (1024.0 * 1024.0),7:F1} MB allocated | {hdrBytes / (double)Events,6:F0} B/event");
            _out.WriteLine($"gain                : {scanMs / Math.Max(hdrMs, 0.001),4:F1}x faster, {scanBytes / (double)Math.Max(hdrBytes, 1),4:F0}x less allocated");

            // Allocation is the deterministic half and the one worth gating: the event scan
            // builds a LogEvent plus a property copy per event and the header scan builds
            // neither, so the ratio is structural rather than a property of this machine.
            Assert.True(hdrBytes * 5 < scanBytes,
                $"header scan should allocate far less: scan={scanBytes} B, header={hdrBytes} B");

            // The road the header scan CANNOT take — a user property as the group key — so the
            // per-event cost of group-key building is visible on its own terms rather than
            // hidden behind the shortcut.
            Assert.True(AggregationParser.TryParse("select count(*) group by ['ApplicationContext']", out var userKey));
            var userRun = withHdr.ExecuteAsync(userKey!, from, to).GetAwaiter().GetResult();
            Assert.Equal((double)Events, Assert.Single(userRun.Rows).Values[0]);

            var (keyMs, keyBytes) = Measure(3, () => withHdr.ExecuteAsync(userKey!, from, to).GetAwaiter().GetResult());
            _out.WriteLine($"scan road, user-property key: {keyMs,8:F1} ms | {keyBytes / (1024.0 * 1024.0),7:F1} MB allocated | {keyBytes / (double)Events,6:F0} B/event");
        }
        finally
        {
            try { engine.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>
    /// What it costs to tell the groups of one key apart by the service of their rows
    /// (<see cref="AggregationQuery.Apart"/>), which is how a table is counted whose key the rules of
    /// the AI endpoint show in more than one way. Off a page's columns it is one probe a row more
    /// than nothing; the road of events, which it took before, is measured beside it.
    /// </summary>
    [Fact]
    public void KeysToldApartByTheServiceAreCountedOffColumns()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ameto-aggapart-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var opts = new ServerOptions { DataDirectory = dir };
        var engine = new StorageEngine(
            Options.Create(opts),
            new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        try
        {
            engine.IndexSinkFactory = static () => new PageIndexBuilder();
            Fill(engine);
            engine.FlushHotTierAsync().GetAwaiter().GetResult();

            var query   = new QueryExecutor(engine, NullLogger<QueryExecutor>.Instance);
            var columns = new AggregationExecutor(query);
            var events  = new AggregationExecutor(new EventsOnly(query));
            foreach (string key in new[] { "ApplicationContext", "Elapsed" })
            {
                var plain = AggregationParser.Parse($"select count(*) group by {key} limit 10000");
                var apart = new AggregationQuery { Aggregates = plain.Aggregates, Keys = plain.Keys, Limit = plain.Limit, Apart = static (_, _, service) => service };

                var told = columns.ExecuteAsync(apart, null, null).GetAwaiter().GetResult();
                Assert.Equal(events.ExecuteAsync(apart, null, null).GetAwaiter().GetResult().GroupsFound, told.GroupsFound);
                Assert.Equal((double)Events, told.Rows.Sum(static r => r.Values[0] ?? 0));

                var (plainMs, plainBytes)   = Measure(3, () => columns.ExecuteAsync(plain, null, null).GetAwaiter().GetResult());
                var (apartMs, apartBytes)   = Measure(3, () => columns.ExecuteAsync(apart, null, null).GetAwaiter().GetResult());
                var (eventsMs, eventsBytes) = Measure(3, () => events.ExecuteAsync(apart, null, null).GetAwaiter().GetResult());

                _out.WriteLine($"group by {key}: {Events:N0} events, {told.GroupsFound} groups told apart");
                _out.WriteLine($"  columns, not told apart: {plainMs,8:F1} ms | {plainBytes / (double)Events,6:F1} B/event");
                _out.WriteLine($"  columns, told apart    : {apartMs,8:F1} ms | {apartBytes / (double)Events,6:F1} B/event");
                _out.WriteLine($"  events, told apart     : {eventsMs,8:F1} ms | {eventsBytes / (double)Events,6:F1} B/event");

                Assert.True(apartBytes * 5 < eventsBytes, $"told apart off columns {apartBytes} B, from events {eventsBytes} B");
            }
        }
        finally
        {
            try { engine.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            TestDataDirectory.Delete(dir);
        }
    }

    /// <summary>
    /// What a table of groups that take values of their events costs, and one of events in an order of
    /// their own, off the columns of the pages and from events.
    /// </summary>
    [Fact]
    public void GroupsWithValuesAndSortedTablesAreReadOffColumns()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ameto-aggvalues-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var opts = new ServerOptions { DataDirectory = dir };
        var engine = new StorageEngine(
            Options.Create(opts),
            new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        try
        {
            engine.IndexSinkFactory = static () => new PageIndexBuilder();
            Fill(engine);
            engine.FlushHotTierAsync().GetAwaiter().GetResult();

            var query   = new QueryExecutor(engine, NullLogger<QueryExecutor>.Instance);
            var columns = new StatementExecutor(query);
            var events  = new StatementExecutor(new EventsOnly(query));
            foreach (string text in new[]
            {
                "select @service, min(Elapsed), max(Elapsed), p95(Elapsed) from events group by @service",
                "select @service, first(RequestPath), last(RequestPath), last(@t) from events group by @service",
                "select @l, count(*), count(* where Elapsed > 250) from events group by @l",
                "select RequestPath, Elapsed from events order by Elapsed desc limit 100",
                "select RequestPath, Elapsed from events order by RequestPath limit 100",
            })
            {
                var statement = AggregationParser.ParseStatement(text);
                var table     = columns.ExecuteAsync(statement, null, null).GetAwaiter().GetResult();
                Assert.Equal(Events, table.Scanned);
                Assert.Equal(events.ExecuteAsync(statement, null, null).GetAwaiter().GetResult().Rows, table.Rows);

                var (columnsMs, columnsBytes) = Measure(3, () => columns.ExecuteAsync(statement, null, null).GetAwaiter().GetResult());
                var (eventsMs, eventsBytes)   = Measure(3, () => events.ExecuteAsync(statement, null, null).GetAwaiter().GetResult());
                _out.WriteLine(text);
                _out.WriteLine($"  columns: {columnsMs,8:F1} ms | {columnsBytes / (double)Events,6:F1} B/event");
                _out.WriteLine($"  events : {eventsMs,8:F1} ms | {eventsBytes / (double)Events,6:F1} B/event");

                Assert.True(columnsBytes * 2 < eventsBytes, $"{text}: off columns {columnsBytes} B, from events {eventsBytes} B");
            }
        }
        finally
        {
            try { engine.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            TestDataDirectory.Delete(dir);
        }
    }

    /// <summary>The executor as any other <see cref="IQueryExecutor"/>, which has a stream of events and no columns.</summary>
    private sealed class EventsOnly(IQueryExecutor inner) : IQueryExecutor
    {
        public IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, CancellationToken ct = default) => inner.ExecuteAsync(request, ct);
    }

    private static void Fill(StorageEngine engine)
    {
        var buf = new ArrayBufferWriter<byte>(512);
        for (int i = 0; i < Events; i++)
        {
            buf.ResetWrittenCount();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(4);
            w.Write("SourceContext");      w.Write("Common.MediatR.LoggingBehavior");
            w.Write("ApplicationContext"); w.Write("Bureau.API");
            w.Write("RequestPath");        w.Write("/api/v1/orders/" + i);
            w.Write("Elapsed");            w.Write((double)(i % 500));
            w.Flush();

            engine.TryWrite(new LogEventHeader
            {
                TimestampUtcTicks        = Base.UtcTicks + i * (TimeSpan.TicksPerSecond / 10),
                Level                    = (Ameto.Core.LogLevel)(i % 6),
                MessageTemplatePoolIndex = engine.TemplatePool.Intern("Command {0} handled; Response: {@1}"),
                ServiceNamePoolIndex     = engine.TemplatePool.Intern(Services[i % Services.Length]),
            }, buf.WrittenSpan.ToArray());

            // Two flushes, so the corpus spans several cold segments AND the hot tier — which
            // is what both roads actually meet in production.
            if (i == Events / 3 || i == 2 * Events / 3)
                engine.FlushHotTierAsync().GetAwaiter().GetResult();
        }
    }

    private static (double MsPerIter, long Bytes) Measure(int iters, Action body)
    {
        body();                       // warm the caches both roads share
        GC.Collect();
        GC.WaitForPendingFinalizers();
        long b0 = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < iters; i++) body();
        sw.Stop();
        return (sw.Elapsed.TotalMilliseconds / iters,
                (GC.GetTotalAllocatedBytes(precise: true) - b0) / iters);
    }
}
