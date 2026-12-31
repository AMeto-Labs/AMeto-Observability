using System.Globalization;
using Ameto.Core;
using Ameto.Tracing;
using Ameto.Tracing.Ingestion;
using Ameto.Tracing.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// TS#3 (= TI#4): THE TRACE CAPS IN BYTES, FROM THE HOST.
///
/// <para>A span count is the wrong unit — the same 50 000 is 27 MB of ordinary spans and 250-500 MB of spans carrying
/// a SQL statement — and a 512 MB stand once got exactly what a 64 GB box got. These facts pin what the budgets
/// resolve to on the stand and on a large host, that the tier flushes on bytes, and that the ring's capacity is
/// reachable from configuration at all. A merge of the files has no budget: it holds a page at a time, whatever it
/// merges.</para>
/// </summary>
public sealed class TraceMemoryBudgetTests : IDisposable
{
    private const long MB = 1024 * 1024;
    private const long Ms = 1_000_000L;
    private static readonly DateTimeOffset Base = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string            _root = Path.Combine(Path.GetTempPath(), "ameto-tbudget-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;
    private readonly long              _baseNano = Base.ToUnixTimeMilliseconds() * Ms;

    public TraceMemoryBudgetTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_root);
    }

    public void Dispose() => Ameto.Testing.TestDataDirectory.Delete(_root);

    /// <summary>The stand as a real 512 MB container presents itself: 384 MB heap limit, 512 MB physical.</summary>
    private static MemoryBudgets Stand => MemoryBudgets.Derive(managedLimitBytes: 384 * MB, physicalLimitBytes: 512 * MB);

    /// <summary>A CI runner or a developer box: the caps bind, not the fractions.</summary>
    private static MemoryBudgets Large => MemoryBudgets.Derive(64 * 1024 * MB, 64 * 1024 * MB);

    /// <summary>The ordinary span every figure in the plan is quoted against: eight attributes, a 375-byte blob.</summary>
    private const int OrdinaryBlob = 375;

    private string Dir(string name)
    {
        string d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    private static string N(double v) => v.ToString("N0", CultureInfo.InvariantCulture);

    [Fact]
    public void The_derived_traces_caps_on_a_384_MB_managed_limit_are_what_the_plan_says()
    {
        long tier = new TracesOptions().HotTierMaxBytesFor(Stand);
        long span = TraceStorageEngine.HotSpanBytes(OrdinaryBlob);

        _out.WriteLine($"stand  tier {tier / (double)MB:F1} MB = {N(tier / (double)span)} ordinary spans");

        // THE PLAN'S "≈ 20 MB, then byte-budgeted" FOR THE TIER: 5 % of the 384 MB heap limit.
        Assert.Equal((long)(384 * MB * MemoryBudgets.TraceHotTierFraction), tier);
        Assert.InRange(tier, 20 * 1000 * 1000, 21 * 1000 * 1000);
        // What that buys in ordinary spans — three quarters of the 50 000 a large host holds.
        Assert.InRange(tier / span, 37_000, 38_000);
    }

    [Fact]
    public void On_a_large_host_the_trace_caps_are_what_they_always_were()
    {
        var o = new TracesOptions();

        long tier = o.HotTierMaxBytesFor(Large);

        Assert.Equal(MemoryBudgets.TraceHotTierCapBytes, tier);

        // The count cap still binds first for the ordinary span: 27 MB is a touch MORE than 50 000
        // of them, so the flush cadence every trace test names is unchanged.
        Assert.True(tier / TraceStorageEngine.HotSpanBytes(OrdinaryBlob) >= 50_000);

        // The ring: 65 536 slots unless told otherwise.
        Assert.Equal(TracesOptions.DefaultRingCapacity, o.EffectiveRingCapacity);
    }

    [Fact]
    public void An_explicit_setting_wins_over_the_host()
    {
        var o = new TracesOptions { HotTierMaxBytes = 3 * MB, RingCapacity = 5_000 };

        Assert.Equal(3 * MB, o.HotTierMaxBytesFor(Stand));
        Assert.Equal(8_192,  o.EffectiveRingCapacity);            // rounded up to a power of two
        Assert.Equal(1_024,  new TracesOptions { RingCapacity = 3 }.EffectiveRingCapacity);   // clamped
    }

    /// <summary>
    /// THE BYTE HALF OF THE FLUSH TRIGGER. Spans carrying 10 KB of attributes each, a 1 MB tier:
    /// the flush has to start near a hundred of them, where the count half would have waited for
    /// fifty thousand — 500 MB.
    /// </summary>
    [Fact]
    public void A_tier_of_heavy_spans_flushes_on_its_bytes_long_before_its_count()
    {
        using var e = new TraceStorageEngine(Dir("heavy"), NullLogger<TraceStorageEngine>.Instance,
                                             options: new TracesOptions { HotTierMaxBytes = MB });
        byte[] blob = Blob(10_000);
        long   per  = TraceStorageEngine.HotSpanBytes(blob.Length);
        int    fits = (int)(MB / per);                      // spans the budget holds before it is reached

        for (int i = 0; i < fits; i++) e.WriteSpan(Span(i, blob));
        e.WaitForFlushForTest();
        Assert.Equal(0, e.ColdSegmentCountForTest);          // just under the budget: nothing yet
        Assert.Equal(fits * per, e.HotBytesForTest);

        e.WriteSpan(Span(fits, blob));                       // this one reaches it
        e.WaitForFlushForTest();

        _out.WriteLine($"{fits + 1} spans of {blob.Length:N0} B attributes flushed a {MB:N0} B tier "
                     + $"(the count half waits for 50 000)");
        Assert.Equal(1, e.ColdSegmentCountForTest);
        Assert.Equal(0, e.HotBytesForTest);                  // the tier starts over, and so does its count
    }

    /// <summary>
    /// THE BYTES OF A FAILED FLUSH STAY WITH ITS SPANS. The tier that came after it counts its own from nothing, so that it is as
    /// large a file as any other; and what may be in memory in all is held against both, or a disk that takes nothing for an hour would have
    /// the tier grow for an hour.
    /// </summary>
    [Fact]
    public void The_bytes_of_a_failed_flush_are_held_against_the_most_there_may_be_and_not_against_the_next_tier()
    {
        using var e = new TraceStorageEngine(Dir("failed"), NullLogger<TraceStorageEngine>.Instance);
        byte[] blob = Blob(1_000);
        long   per  = TraceStorageEngine.HotSpanBytes(blob.Length);
        for (int i = 0; i < 10; i++) e.WriteSpan(Span(i, blob));
        Assert.Equal(10 * per, e.HotBytesForTest);

        e._beforeSegmentWrite = static () => throw new IOException("the disk said no");
        e.FlushHotTier();
        Assert.Equal(0, e.ColdSegmentCountForTest);
        Assert.Equal(0, e.HotBytesForTest);

        e._mostUnflushedBytes = 13 * per;
        e._longestWaitForRoom = TimeSpan.Zero;
        for (int i = 10; i < 13; i++) Assert.True(e.WriteSpan(Span(i, blob)));
        Assert.Equal(3 * per, e.HotBytesForTest);
        Assert.Throws<IOException>(() => e.WriteSpan(Span(13, blob)));

        e._beforeSegmentWrite = null;
        e.FlushHotTier();
        Assert.Equal(2, e.ColdSegmentCountForTest);
        Assert.True(e.WriteSpan(Span(13, blob)));
        Assert.Equal(per, e.HotBytesForTest);
    }

    /// <summary>
    /// <c>Traces:RingCapacity</c> REACHES THE RING. The ring used to be registered with
    /// <c>AddSingleton&lt;SpanRingBuffer&gt;()</c> — the parameterless constructor — so no setting
    /// could have sized it.
    /// </summary>
    [Fact]
    public void The_ring_capacity_is_read_from_configuration()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton(new ServerOptions { Traces = new TracesOptions { RingCapacity = 5_000 } });
        services.AddAmetoTracing(Dir("di"));

        using var sp = services.BuildServiceProvider();
        var ring = sp.GetRequiredService<SpanRingBuffer>();

        Assert.Equal(8_192, ring.Capacity);
    }

    // ── fixtures ────────────────────────────────────────────────────────────

    private SpanIngestItem Span(int i, byte[] blob) => new()
    {
        TraceId           = new TraceId(0xB0D6E7UL, (ulong)(i / 10 + 1)),
        SpanId            = new SpanId((ulong)(i + 1)),
        StartTimeUnixNano = _baseNano + i * Ms,
        DurationNanos     = 2 * Ms,
        Name              = "SELECT payments",
        ServiceName       = "billing",
        Kind              = SpanKind.Client,
        AttributesBytes   = blob,
    };

    /// <summary>A one-entry msgpack map whose value is <paramref name="bytes"/> long in total.</summary>
    private static byte[] Blob(int bytes)
    {
        var buf = new System.Buffers.ArrayBufferWriter<byte>(bytes + 16);
        var w   = new MessagePack.MessagePackWriter(buf);
        w.WriteMapHeader(1);
        w.Write("db.statement");
        w.Write(new string('x', Math.Max(0, bytes - 20)));
        w.Flush();
        return buf.WrittenMemory.ToArray();
    }
}
