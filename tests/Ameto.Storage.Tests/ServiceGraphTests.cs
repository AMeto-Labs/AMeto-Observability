using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>The service map over a window, wherever the spans of its calls lie.</summary>
public sealed class ServiceGraphTests : IDisposable
{
    private const long Ms = 1_000_000L;
    private static readonly DateTimeOffset Base = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-svcgraph-" + Guid.NewGuid().ToString("N"));
    private readonly TraceStorageEngine _engine;

    public ServiceGraphTests()
    {
        Directory.CreateDirectory(_dir);
        _engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance, options: new TracesOptions { HotTierFlushAge = TimeSpan.Zero });
    }

    public void Dispose()
    {
        _engine.Dispose();
        TestDataDirectory.Delete(_dir);
    }

    /// <summary>One call a duration, one after another from <paramref name="at"/> on: a span of <c>gateway</c> and under it one of <c>billing</c> that long.</summary>
    private void Call(ulong firstId, DateTimeOffset at, TimeSpan every, params long[] durations)
    {
        long  start = at.ToUnixTimeMilliseconds() * Ms;
        ulong id    = firstId;
        foreach (long d in durations)
        {
            var trace = new TraceId(213, id);
            var root  = new SpanId(id++);
            Write(new() { TraceId = trace, SpanId = root, StartTimeUnixNano = start, DurationNanos = 400 * Ms, Name = "GET /pay", ServiceName = "gateway", AttributesBytes = [] });
            Write(new() { TraceId = trace, SpanId = new SpanId(id++), ParentSpanId = root, StartTimeUnixNano = start + 1, DurationNanos = d, Name = "charge", ServiceName = "billing", AttributesBytes = [] });
            start += (long)every.TotalMilliseconds * Ms;
        }
        void Write(SpanIngestItem span) => Assert.True(_engine.WriteSpan(span));
    }

    private async Task<(double Edge, double Callee)> P95Async()
    {
        var graph = await _engine.GetServiceGraphAsync(Base.AddMinutes(-5), Base.AddMinutes(5));
        return (Assert.Single(graph.Edges).P95Ms, graph.Nodes.Single(n => n.ServiceName == "billing").P95Ms);
    }

    /// <summary>A p95 lies between the shortest and the longest call (#213): of calls of 6 ms it is 6 ms, not the end of the bucket they are counted in.</summary>
    [Fact]
    public async Task Calls_of_one_length_have_it_as_their_p95_from_the_hot_tier_from_files_and_from_both()
    {
        var step = TimeSpan.FromMilliseconds(1);
        Call(1, Base, step, [.. Enumerable.Repeat(6 * Ms, 400)]);
        Assert.Equal((6, 6), await P95Async());

        _engine.FlushHotTier();
        Assert.Equal((6, 6), await P95Async());

        Call(10_001, Base, step, [.. Enumerable.Repeat(6 * Ms, 20)]);     // and some live beside it
        Assert.Equal((6, 6), await P95Async());

        Call(20_001, Base, step, [.. Enumerable.Repeat(8 * Ms, 40)]);     // the longest is live: 8 ms, and the p95 under it
        var (edge, callee) = await P95Async();
        Assert.InRange(edge, 6, 8);
        Assert.Equal(callee, edge, 9);
    }

    /// <summary>
    /// A window has the calls that began in it. A file that reaches past its ends, as one merged from the
    /// files of a day does, gives those of its calls that lie in the window, and no others.
    /// </summary>
    [Fact]
    public async Task A_window_that_cuts_a_merged_file_has_its_own_calls_and_no_others()
    {
        const int Hours = 4, CallsAnHour = 60;
        for (int hour = 0; hour < Hours; hour++)
        {
            Call((ulong)(1 + hour * 1000), Base.AddHours(hour), TimeSpan.FromMinutes(1), [.. Enumerable.Repeat((5 + hour) * Ms, CallsAnHour)]);
            _engine.FlushHotTier();
        }
        Assert.Equal(Hours, _engine.ColdSegmentCountForTest);
        _engine.CompactSmallSegments();
        Assert.Equal(1, _engine.ColdSegmentCountForTest);

        for (int hour = 0; hour < Hours; hour++)
        {
            var graph = await _engine.GetServiceGraphAsync(Base.AddHours(hour), Base.AddHours(hour + 1).AddSeconds(-1));
            var edge  = Assert.Single(graph.Edges);
            Assert.Equal(("gateway", "billing", CallsAnHour, 5.0 + hour), (edge.From, edge.To, (int)edge.CallCount, edge.P95Ms));
            Assert.Equal([("billing", CallsAnHour), ("gateway", CallsAnHour)], graph.Nodes.Select(static n => (n.ServiceName, (int)n.SpanCount)).Order());
        }

        var half = await _engine.GetServiceGraphAsync(Base.AddMinutes(-30), Base.AddMinutes(29).AddSeconds(30));
        Assert.Equal(30u, Assert.Single(half.Edges).CallCount);
        var all = await _engine.GetServiceGraphAsync(Base, Base.AddHours(Hours));
        Assert.Equal((uint)(Hours * CallsAnHour), Assert.Single(all.Edges).CallCount);
        Assert.Empty((await _engine.GetServiceGraphAsync(Base.AddHours(Hours), Base.AddHours(Hours + 1))).Edges);
    }
}
