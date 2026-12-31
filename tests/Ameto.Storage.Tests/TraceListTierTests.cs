using System.Buffers;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// ONE TRACE, ONE ANSWER, WHEREVER ITS SPANS LIE (#210). A filter of the trace list is asked of the trace, and not of
/// the spans one place has of it: under "at most 10 ms" a root of 100 ms leaves its trace out, though a file has only
/// its children of 1 ms. So the list is asked the same of spans no file has, of one file, of traces cut between files,
/// between a file and what is not flushed, and of the file those were merged into.
/// </summary>
public sealed class TraceListTierTests : IDisposable
{
    private const long Ms = 1_000_000L;
    private static readonly DateTimeOffset Base = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ameto-trace-tiers-" + Guid.NewGuid().ToString("N"));
    private readonly List<TraceStorageEngine> _engines = [];
    private readonly List<SpanIngestItem>     _spans   = [];

    public void Dispose()
    {
        foreach (var engine in _engines) engine.Dispose();
        TestDataDirectory.Delete(_root);
    }

    /// <summary>A store with a part of the spans after the other, each but the last in a file of its own.</summary>
    private TraceStorageEngine Engine(params IEnumerable<SpanIngestItem>[] parts)
    {
        string dir = Directory.CreateDirectory(Path.Combine(_root, _engines.Count.ToString())).FullName;
        var engine = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        _engines.Add(engine);
        engine.LoadColdSegments();
        for (int part = 0; part < parts.Length; part++)
        {
            if (part > 0)
            {
                engine.FlushHotTier();
                engine.WaitForFlushForTest();
                Assert.Equal(part, engine.ColdSegmentCountForTest);
            }
            foreach (var span in parts[part]) Assert.True(engine.WriteSpan(span));
        }
        return engine;
    }

    private static TraceId Trace(int n) => new(210, (ulong)n);

    private SpanId Write(int trace, string service, string name, long durationNanos, SpanId parent = default, SpanStatusCode status = SpanStatusCode.Ok, byte[]? attributes = null)
    {
        var id = new SpanId((ulong)_spans.Count + 1);
        _spans.Add(new SpanIngestItem
        {
            TraceId = Trace(trace), SpanId = id, ParentSpanId = parent, StartTimeUnixNano = Base.ToUnixTimeMilliseconds() * Ms + _spans.Count * Ms,
            DurationNanos = durationNanos, Name = name, ServiceName = service, Status = status, AttributesBytes = attributes ?? [],
        });
        return id;
    }

    private sealed record Row(TraceId Trace, string Name, string Service, long Duration, bool HasRoot, uint Spans, bool Error, SpanStatusCode RootStatus, long Start);

    private static async Task<List<Row>> ListAsync(TraceStorageEngine engine, string? service = null, string? name = null, SpanStatusCode? status = null, long? min = null, long? max = null)
    {
        var page = await engine.GetTraceListAsync(Base.AddMinutes(-1), Base.AddMinutes(5), service, name, status, min, max, 1_000);
        Assert.False(page.Unreadable);
        return [.. page.Rows.Select(r => new Row(r.TraceId, r.Name, r.ServiceName, r.DurationNanos, r.HasRoot, r.SpanCount, r.HasError, r.RootStatus, r.RootStartNano))];
    }

    private static async Task<Dictionary<string, List<Row>>> EverythingAsync(TraceStorageEngine e) => new()
    {
        ["no filter"]       = await ListAsync(e),
        ["at most 10 ms"]   = await ListAsync(e, max: 10 * Ms),
        ["at most 0"]       = await ListAsync(e, max: 0),
        ["at least 50 ms"]  = await ListAsync(e, min: 50 * Ms),
        ["at least 0"]      = await ListAsync(e, min: 0),
        ["billing"]         = await ListAsync(e, service: "billing"),
        ["BILLING, 100 ms"] = await ListAsync(e, service: "BILLING", min: 100 * Ms, max: 100 * Ms),
        ["GET /pay"]        = await ListAsync(e, name: "GET /pay"),
        ["charge"]          = await ListAsync(e, name: "charge"),
        ["ok"]              = await ListAsync(e, status: SpanStatusCode.Ok),
        ["error"]           = await ListAsync(e, status: SpanStatusCode.Error),
    };

    [Fact]
    public async Task A_filter_answers_alike_wherever_the_spans_of_a_trace_lie()
    {
        // 1: a root of 100 ms over children of 1 ms.
        var root = Write(1, "gateway", "GET /pay", 100 * Ms);
        Write(1, "billing", "charge", Ms, root);
        Write(1, "billing", "charge", Ms, root);
        // 2: a root of 5 ms over a child of 2.
        Write(2, "billing", "charge", 2 * Ms, Write(2, "gateway", "GET /pay", 5 * Ms));
        // 3: a child alone, its root not arrived.
        Write(3, "billing", "charge", 3 * Ms, new SpanId(999_999));
        // 4: an ok root over a child that failed.
        Write(4, "billing", "charge", 4 * Ms, Write(4, "gateway", "GET /pay", 8 * Ms), SpanStatusCode.Error);
        // And enough others.
        for (int t = 5; t < 305; t++) Write(t, "filler-db", "SELECT", 20 * Ms, Write(t, "filler", "job", 30 * Ms));

        var live = await EverythingAsync(Engine(_spans));
        var even = _spans.Where(static (_, i) => i % 2 == 0);
        var odd  = _spans.Where(static (_, i) => i % 2 == 1);
        var cut  = Engine(odd, even, []);
        await AssertAlike("one file", Engine(_spans, []));
        await AssertAlike("roots in a file, the rest live", Engine(even, odd));
        await AssertAlike("roots live, the rest in a file", Engine(odd, even));
        await AssertAlike("two files", cut);
        Assert.Equal(1, cut.CompactSmallSegments());
        Assert.Equal(1, cut.ColdSegmentCountForTest);
        await AssertAlike("merged", cut);

        async Task AssertAlike(string where, TraceStorageEngine engine)
        {
            var there = await EverythingAsync(engine);
            foreach (string query in live.Keys)
            {
                Assert.Equal((where, query, live[query].Count), (where, query, there[query].Count));
                Assert.Equal(live[query], there[query]);
            }
        }

        // And the one answer is the right one: by the root, a trace without one under no bound.
        Assert.Equal([2, 4],       Ids(live["at most 10 ms"]));
        Assert.Empty(live["at most 0"]);
        Assert.Equal([1],          Ids(live["at least 50 ms"]));
        Assert.Equal(303, live["at least 0"].Count);
        Assert.Equal([1, 2, 3, 4], Ids(live["billing"]));
        Assert.Equal([1],          Ids(live["BILLING, 100 ms"]));
        Assert.Equal([1, 2, 4],    Ids(live["GET /pay"]));
        Assert.Empty(live["charge"]);            // a row's name is its root's
        Assert.Equal([4],          Ids(live["error"]));
        Assert.Equal((false, 0L), live["billing"].Where(r => r.Trace.Equals(Trace(3))).Select(r => (r.HasRoot, r.Duration)).Single());

        static int[] Ids(List<Row> rows) => [.. Enumerable.Range(1, 304).Where(n => rows.Any(r => r.Trace.Equals(Trace(n))))];
    }

    /// <summary>Two spans of a trace have no parent. Its row is of the one that started first, and so is the request the row says.</summary>
    [Fact]
    public async Task A_row_says_the_request_of_its_own_root_wherever_another_one_lies()
    {
        Write(1, "gateway", "first",  5 * Ms, attributes: Request("GET", "/first"));
        Write(1, "gateway", "second", 5 * Ms, attributes: Request("POST", "/second"));
        List<SpanIngestItem> first = [_spans[0]], second = [_spans[1]];
        foreach (var (where, engine) in new[]
                 {
                     ("live", Engine([.. first, .. second])), ("live, the second before the first", Engine([.. second, .. first])), ("one file", Engine(_spans, [])),
                     ("the first in a file", Engine(first, second)), ("the second in a file", Engine(second, first)),
                     ("two files", Engine(first, second, [])), ("two files, the second before the first", Engine(second, first, [])),
                 })
        {
            var row = Assert.Single((await engine.GetTraceListAsync(Base.AddMinutes(-1), Base.AddMinutes(5), null, null, null, null, null, 10)).Rows);
            Assert.Equal((where, 2U, "first", "GET", "/first"), (where, row.SpanCount, row.Name, row.HttpMethod, row.HttpPath));
        }

        static byte[] Request(string method, string path)
        {
            var bytes = new ArrayBufferWriter<byte>();
            var w     = new MessagePackWriter(bytes);
            w.WriteMapHeader(2);
            w.Write("http.request.method");
            w.Write(method);
            w.Write("url.path");
            w.Write(path);
            w.Flush();
            return bytes.WrittenSpan.ToArray();
        }
    }
}
