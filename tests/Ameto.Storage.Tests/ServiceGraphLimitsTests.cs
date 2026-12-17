using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// The p95 of the service map's edges and nodes lies between the shortest and the longest call (#213). An
/// edge's are in its <c>.svcgraph</c> from version 2 on, after the edges; of an older file the edge is
/// held to what its buckets allow.
/// </summary>
public sealed class ServiceGraphLimitsTests : IDisposable
{
    private const long Ms = 1_000_000L;
    private static readonly DateTimeOffset Base = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly long BaseNano = Base.ToUnixTimeMilliseconds() * Ms;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-svcgraph-limits-" + Guid.NewGuid().ToString("N"));

    public ServiceGraphLimitsTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => TestDataDirectory.Delete(_dir);

    /// <summary>One call a duration: a span of <c>gateway</c> and under it one of <c>billing</c> that long.</summary>
    private static List<SpanRecord> Calls(ulong firstId, params long[] durations)
    {
        var spans = new List<SpanRecord>();
        ulong id = firstId;
        foreach (long d in durations)
        {
            var trace = new TraceId(213, id);
            var root  = new SpanId(id++);
            spans.Add(new SpanRecord { TraceId = trace, SpanId = root, StartTimeUnixNano = BaseNano + (long)id, DurationNanos = 400 * Ms, Name = "GET /pay", ServiceName = "gateway" });
            spans.Add(new SpanRecord { TraceId = trace, SpanId = new SpanId(id++), ParentSpanId = root, StartTimeUnixNano = BaseNano + (long)id, DurationNanos = d, Name = "charge", ServiceName = "billing" });
        }
        return spans;
    }

    private static void Write(TraceStorageEngine engine, List<SpanRecord> spans)
    {
        foreach (var s in spans)
            Assert.True(engine.WriteSpan(new SpanIngestItem
            {
                TraceId = s.TraceId, SpanId = s.SpanId, ParentSpanId = s.ParentSpanId, StartTimeUnixNano = s.StartTimeUnixNano,
                DurationNanos = s.DurationNanos, Name = s.Name, ServiceName = s.ServiceName, AttributesBytes = [],
            }));
    }

    private static async Task<(double Edge, double Callee)> P95Async(TraceStorageEngine engine)
    {
        var graph = await engine.GetServiceGraphAsync(Base.AddMinutes(-5), Base.AddMinutes(5));
        return (Assert.Single(graph.Edges).P95Ms, graph.Nodes.Single(n => n.ServiceName == "billing").P95Ms);
    }

    private string Sidecar(List<SpanRecord> spans, string name)
    {
        string trc = Path.Combine(_dir, name + ".trc");
        ServiceGraphSidecar.Write(trc, spans);
        return trc;
    }

    /// <summary>The file as the writer before version 2 wrote it: the limits cut off its end, its version 1.</summary>
    private static void AsVersion1(string trc, int edges)
    {
        string path = Path.ChangeExtension(trc, ".svcgraph");
        byte[] file = File.ReadAllBytes(path);
        Assert.Equal(2, BitConverter.ToUInt16(file, 4));
        file = file[..^(16 * edges)];
        BitConverter.TryWriteBytes(file.AsSpan(4, 2), (ushort)1);
        File.WriteAllBytes(path, file);
    }

    /// <summary>Calls of 6 ms: the edge's p95 is 6 ms — it was 9.75 — from the live spans, from the sidecar, and from both at once.</summary>
    [Fact]
    public async Task Calls_of_one_length_have_it_as_their_p95_from_either_tier_and_from_both()
    {
        string dir = Path.Combine(_dir, "engine");
        Directory.CreateDirectory(dir);
        using var engine = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance, options: new TracesOptions { HotTierFlushAge = TimeSpan.Zero });
        Write(engine, Calls(1, [.. Enumerable.Repeat(6 * Ms, 400)]));
        Assert.Equal((6, 6), await P95Async(engine));

        engine.FlushIfDue();
        engine.WaitForFlushForTest();
        Assert.Single(Directory.GetFiles(dir, "*.svcgraph"));
        Assert.Equal((6, 6), await P95Async(engine));

        Write(engine, Calls(10_001, [.. Enumerable.Repeat(6 * Ms, 20)]));   // and some live beside it
        Assert.Equal((6, 6), await P95Async(engine));

        Write(engine, Calls(20_001, [.. Enumerable.Repeat(8 * Ms, 40)]));   // the longest is live: 8 ms, and the p95 under it
        var (edge, callee) = await P95Async(engine);
        Assert.InRange(edge, 6, 8);
        Assert.Equal(callee, edge, 9);
    }

    [Fact]
    public void A_flush_and_a_merge_record_the_shortest_and_the_longest_call()
    {
        string first = Sidecar(Calls(1, 6 * Ms, 7 * Ms), "first"), second = Sidecar(Calls(101, 5 * Ms, 300 * Ms), "second");
        var one = Assert.Single(ServiceGraphSidecar.ReadEdges(first));
        Assert.Equal((6 * Ms, 7 * Ms), (one.MinDurationNanos, one.MaxDurationNanos));

        var merge = new ServiceGraphSidecar.MergeEdges(windowNanos: 1_000 * Ms, maxSpans: 16);
        foreach (string trc in new[] { first, second })
        {
            Assert.True(ServiceGraphSidecar.TryReadEdges(trc, out var recorded));
            merge.AddRecorded(recorded);
        }
        Assert.Equal((5 * Ms, 300 * Ms), Merged());

        // A call whose two spans came from different sources, which no sidecar recorded.
        var split = Calls(201, 900 * Ms);
        merge.Add(split[0], source: 0);
        merge.Add(split[1], source: 1);
        Assert.Equal(1, merge.CrossSourceCalls);
        Assert.Equal((5 * Ms, 900 * Ms), Merged());

        (long, long) Merged()
        {
            string trc = Path.Combine(_dir, "merged.trc");
            merge.Write(Path.ChangeExtension(trc, ".svcgraph"));
            Assert.True(ServiceGraphSidecar.TryReadEdges(trc, out var edges));
            var edge = Assert.Single(edges);
            return (edge.MinDurationNanos, edge.MaxDurationNanos);
        }
    }

    /// <summary>A sidecar of version 1 reads as before, by the query and by the merge; its limits are its buckets' edges.</summary>
    [Fact]
    public void A_sidecar_written_before_the_limits_is_held_to_its_buckets()
    {
        string trc = Sidecar(Calls(1, 6 * Ms, 7 * Ms, 300 * Ms), "old");
        AsVersion1(trc, edges: 1);

        Assert.True(ServiceGraphSidecar.TryReadEdges(trc, out var recorded));
        foreach (var edge in new[] { Assert.Single(ServiceGraphSidecar.ReadEdges(trc)), Assert.Single(recorded) })
            Assert.Equal((3u, 5 * Ms, 500 * Ms - 1), (edge.CallCount, edge.MinDurationNanos, edge.MaxDurationNanos));
    }

    /// <summary>
    /// A merge of an older file with a newer one writes limits no narrower than the calls: the older one's
    /// buckets', not a duration anybody measured. What it wrote reads back as it was written.
    /// </summary>
    [Fact]
    public void A_merge_with_an_older_sidecar_writes_limits_no_narrower_than_the_calls()
    {
        string old = Sidecar(Calls(1, 6 * Ms, 300 * Ms), "older"), measured = Sidecar(Calls(101, 7 * Ms, 260 * Ms), "newer");
        AsVersion1(old, edges: 1);
        var merge = new ServiceGraphSidecar.MergeEdges(windowNanos: 1_000 * Ms, maxSpans: 16);
        foreach (string trc in new[] { old, measured })
        {
            Assert.True(ServiceGraphSidecar.TryReadEdges(trc, out var recorded));
            merge.AddRecorded(recorded);
        }
        string merged = Path.Combine(_dir, "mixed.trc");
        merge.Write(Path.ChangeExtension(merged, ".svcgraph"));

        var edge = Assert.Single(ServiceGraphSidecar.ReadEdges(merged));
        Assert.Equal((4u, 5 * Ms, 500 * Ms - 1), (edge.CallCount, edge.MinDurationNanos, edge.MaxDurationNanos));
    }

    /// <summary>
    /// Limits that the edge's own buckets contradict are damage: its buckets say them instead, to a query
    /// and to a merge, and the rest of the edge stands.
    /// </summary>
    [Theory]
    [InlineData(7 * Ms,        6 * Ms)]                // the shortest above the longest
    [InlineData(-1L,           7 * Ms)]
    [InlineData(6 * Ms,        -1L)]
    [InlineData(6 * Ms,        12 * Ms)]               // longer than the last bucket in use holds
    [InlineData(4 * Ms,        7 * Ms)]                // shorter than the first one does
    [InlineData(long.MaxValue, long.MinValue)]
    [InlineData(0L,            long.MaxValue)]
    public void Damaged_limits_give_way_to_the_buckets(long min, long max)
    {
        string trc = Sidecar(Calls(1, 6 * Ms, 7 * Ms), "damaged");
        Damage(Path.ChangeExtension(trc, ".svcgraph"), min, max);

        Assert.True(ServiceGraphSidecar.TryReadEdges(trc, out var recorded));
        foreach (var edge in new[] { Assert.Single(ServiceGraphSidecar.ReadEdges(trc)), Assert.Single(recorded) })
            Assert.Equal((2u, 5 * Ms, 10 * Ms - 1), (edge.CallCount, edge.MinDurationNanos, edge.MaxDurationNanos));
    }

    /// <summary>
    /// One damaged file does not move the p95 of the whole window: the edge's calls elsewhere are in the last
    /// bucket, which reaches as far as the longest call — and the file says two hundred years.
    /// </summary>
    [Fact]
    public async Task A_damaged_sidecar_does_not_carry_the_windows_p95_out_of_its_buckets()
    {
        const long Minute = 60_000 * Ms;
        string dir = Path.Combine(_dir, "damaged-engine");
        Directory.CreateDirectory(dir);
        using var engine = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance, options: new TracesOptions { HotTierFlushAge = TimeSpan.Zero });
        Write(engine, Calls(1, [.. Enumerable.Repeat(6 * Ms, 400)]));
        engine.FlushIfDue();
        engine.WaitForFlushForTest();
        string sidecar = Assert.Single(Directory.GetFiles(dir, "*.svcgraph"));

        foreach (var (min, max) in new[] { (6 * Ms, 200L * 365 * 24 * 60 * Minute), (long.MinValue, long.MaxValue - 1), (long.MaxValue, long.MinValue) })
        {
            Damage(sidecar, min, max);
            Assert.InRange((await P95Async(engine)).Edge, 5, 10);
        }

        Write(engine, Calls(10_001, [.. Enumerable.Repeat(31 * Minute, 40)]));
        Damage(sidecar, 6 * Ms, long.MaxValue - 1);
        Assert.InRange((await P95Async(engine)).Edge, 30 * 60_000, 31 * 60_000);
    }

    private static void Damage(string sidecar, long min, long max)
    {
        byte[] file = File.ReadAllBytes(sidecar);      // one edge: its limits are the last sixteen bytes
        Assert.True(BitConverter.TryWriteBytes(file.AsSpan(file.Length - 16, 8), min) && BitConverter.TryWriteBytes(file.AsSpan(file.Length - 8, 8), max));
        File.WriteAllBytes(sidecar, file);
    }

    /// <summary>A file cut inside its limits is damaged: no edges for a query, and no for a merge, which rebuilds them from the spans.</summary>
    [Fact]
    public void A_sidecar_cut_inside_its_limits_does_not_read()
    {
        string trc = Sidecar(Calls(1, 6 * Ms), "cut"), path = Path.ChangeExtension(trc, ".svcgraph");
        File.WriteAllBytes(path, File.ReadAllBytes(path)[..^8]);

        Assert.Empty(ServiceGraphSidecar.ReadEdges(trc));
        Assert.False(ServiceGraphSidecar.TryReadEdges(trc, out _));
    }
}
