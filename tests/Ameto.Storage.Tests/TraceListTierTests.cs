using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// ONE TRACE, ONE ANSWER, WHEREVER IT LIES (#210). The trace list reads the live spans, the summaries of a
/// segment (<c>.tracesum</c>), or the spans of a segment written before summaries were — and that last road
/// asked the search's filters of each SPAN. Under "at most 10 ms" it dropped a root of 100 ms and kept its
/// 1 ms children, so the trace was listed, with no root, where the two other roads left it out.
/// </summary>
public sealed class TraceListTierTests : IDisposable
{
    private const long Ms = 1_000_000L;
    private static readonly DateTimeOffset Base = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string             _dir = Path.Combine(Path.GetTempPath(), "ameto-trace-tiers-" + Guid.NewGuid().ToString("N"));
    private readonly TraceStorageEngine _engine;
    private ulong _span;
    private int   _placed;

    public TraceListTierTests()
    {
        Directory.CreateDirectory(_dir);
        _engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance, options: new TracesOptions { HotTierFlushAge = TimeSpan.Zero });
    }

    public void Dispose()
    {
        _engine.Dispose();
        TestDataDirectory.Delete(_dir);
    }

    private static TraceId Trace(int n) => new(210, (ulong)n);

    private SpanId Write(int trace, string service, string name, long durationNanos, SpanId parent = default, SpanStatusCode status = SpanStatusCode.Ok)
    {
        var id = new SpanId(++_span);
        Assert.True(_engine.WriteSpan(new SpanIngestItem
        {
            TraceId = Trace(trace), SpanId = id, ParentSpanId = parent, StartTimeUnixNano = Base.ToUnixTimeMilliseconds() * Ms + _placed++ * Ms,
            DurationNanos = durationNanos, Name = name, ServiceName = service, Status = status, AttributesBytes = [],
        }));
        return id;
    }

    private sealed record Row(TraceId Trace, string Name, string Service, long Duration, bool HasRoot, uint Spans, bool Error, SpanStatusCode RootStatus, long Start);

    private async Task<List<Row>> ListAsync(string? service = null, string? name = null, SpanStatusCode? status = null, long? min = null, long? max = null)
    {
        var page = await _engine.GetTraceListAsync(Base.AddMinutes(-1), Base.AddMinutes(5), service, name, status, min, max, 1_000);
        Assert.False(page.Unreadable);
        return [.. page.Rows.Select(r => new Row(r.TraceId, r.Name, r.ServiceName, r.DurationNanos, r.HasRoot, r.SpanCount, r.HasError, r.RootStatus, r.RootStartNano))];
    }

    private async Task<Dictionary<string, List<Row>>> EverythingAsync() => new()
    {
        ["no filter"]       = await ListAsync(),
        ["at most 10 ms"]   = await ListAsync(max: 10 * Ms),
        ["at most 0"]       = await ListAsync(max: 0),
        ["at least 50 ms"]  = await ListAsync(min: 50 * Ms),
        ["at least 0"]      = await ListAsync(min: 0),
        ["billing"]         = await ListAsync(service: "billing"),
        ["BILLING, 100 ms"] = await ListAsync(service: "BILLING", min: 100 * Ms, max: 100 * Ms),
        ["GET /pay"]        = await ListAsync(name: "GET /pay"),
        ["charge"]          = await ListAsync(name: "charge"),
        ["ok"]              = await ListAsync(status: SpanStatusCode.Ok),
        ["error"]           = await ListAsync(status: SpanStatusCode.Error),
    };

    [Fact]
    public async Task A_filter_answers_alike_over_live_spans_over_summaries_and_over_a_segment_without_them()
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
        // And enough others for a segment.
        for (int t = 5; t < 305; t++) Write(t, "filler-db", "SELECT", 20 * Ms, Write(t, "filler", "job", 30 * Ms));

        var live = await EverythingAsync();
        _engine.FlushIfDue();
        _engine.WaitForFlushForTest();
        string summaries = Assert.Single(Directory.GetFiles(_dir, "*.tracesum"));
        var summed = await EverythingAsync();
        File.Delete(summaries);
        var spans = await EverythingAsync();
        Assert.False(File.Exists(summaries));   // read from the spans, not written anew

        foreach (string query in live.Keys)
        {
            Assert.Equal((query, live[query].Count), (query, summed[query].Count));
            Assert.Equal((query, live[query].Count), (query, spans[query].Count));
            Assert.Equal(live[query], summed[query]);
            Assert.Equal(live[query], spans[query]);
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
}
