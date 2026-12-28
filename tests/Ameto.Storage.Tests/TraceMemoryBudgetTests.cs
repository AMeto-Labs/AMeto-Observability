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
/// <para>A span count is the wrong unit — the same 50 000 is 23 MB of ordinary spans and 250-500 MB of spans carrying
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

    /// <summary>What a span with so many bytes of attributes weighs in the tier when it shares none of them.</summary>
    private static long BytesOf(int blob) => SpanRows.BytesOfRow + blob;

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
        long span = BytesOf(OrdinaryBlob);

        _out.WriteLine($"stand  tier {tier / (double)MB:F1} MB = {N(tier / (double)span)} ordinary spans");

        // THE PLAN'S "≈ 20 MB, then byte-budgeted" FOR THE TIER: 5 % of the 384 MB heap limit.
        Assert.Equal((long)(384 * MB * MemoryBudgets.TraceHotTierFraction), tier);
        Assert.InRange(tier, 20 * 1000 * 1000, 21 * 1000 * 1000);
        // What that buys in ordinary spans — nine tenths of the 50 000 a large host holds.
        Assert.InRange(tier / span, 44_000, 45_000);
    }

    [Fact]
    public void On_a_large_host_the_trace_caps_are_what_they_always_were()
    {
        var o = new TracesOptions();

        long tier = o.HotTierMaxBytesFor(Large);

        Assert.Equal(MemoryBudgets.TraceHotTierCapBytes, tier);

        // The count cap still binds first for the ordinary span: 27 MB is MORE than 50 000
        // of them, so the flush cadence every trace test names is unchanged.
        Assert.True(tier / BytesOf(OrdinaryBlob) >= 50_000);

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
        int    six  = (1 << 16) + 6 * SpanRows.BytesOfRow;            // as many of them as lie in one piece, and what is left of it
        int    fits = (int)((MB - SpanRows.BytesOfResource) / six) * 6;

        for (int i = 0; i < fits; i++) e.WriteSpan(Span(i, blob));
        e.WaitForFlushForTest();
        Assert.Equal(0, e.ColdSegmentCountForTest);          // just under the budget: nothing yet
        Assert.InRange(e.HotBytesForTest, MB - six, MB - 1);

        for (; e.HotBytesForTest > 0; fits++) e.WriteSpan(Span(fits, blob));      // one of these reaches it
        e.WaitForFlushForTest();

        _out.WriteLine($"{fits} spans of {blob.Length:N0} B attributes flushed a {MB:N0} B tier "
                     + $"(the count half waits for 50 000)");
        Assert.InRange(fits, 90, 104);
        Assert.Equal(1, e.ColdSegmentCountForTest);
        Assert.Equal(0, e.HotBytesForTest);                  // the tier starts over, and so does its count
    }

    /// <summary>
    /// A name is there once for all spans that have it, and nobody weighs that. But some send a statement for a name, each time another: then the names are what a
    /// tier has most of, and it is written for them. The next one begins with none.
    /// </summary>
    [Fact]
    public void A_tier_is_written_when_its_names_have_come_to_its_size()
    {
        using var e = new TraceStorageEngine(Dir("names"), NullLogger<TraceStorageEngine>.Instance, options: new TracesOptions { HotTierMaxBytes = MB });
        int spans = 0;
        for (int tier = 1; tier <= 2; tier++)
        {
            int before = spans;
            while (e.PoolsForTest.NameBytes + e.HotBytesForTest < MB - 9_000) Write();
            e.WaitForFlushForTest();
            Assert.Equal(tier - 1, e.ColdSegmentCountForTest);
            Assert.InRange(spans - before, 120, 130);              // 8 KB each
            while (e.ColdSegmentCountForTest < tier)
            {
                Write();
                e.WaitForFlushForTest();
                Assert.InRange(spans - before, 120, 132);
            }
            Assert.Equal((0L, 0L), (e.PoolsForTest.NameBytes, e.HotBytesForTest));
        }

        void Write() => e.WriteSpan(OfALongName(spans++));
    }

    /// <summary>A span whose name no other has, and which weighs 8 KB.</summary>
    private SpanIngestItem OfALongName(int i)
    {
        var item = Span(i, []);
        return new SpanIngestItem
        {
            TraceId = item.TraceId, SpanId = item.SpanId, StartTimeUnixNano = item.StartTimeUnixNano, DurationNanos = item.DurationNanos,
            Name = "SELECT " + i + new string('x', 4_000), ServiceName = item.ServiceName, Kind = item.Kind,
        };
    }

    /// <summary>
    /// And while a tier cannot be written its names are in memory with it, as those of the next are: the most there may be is of them too. The pool the first
    /// had them from is gone by then.
    /// </summary>
    [Fact]
    public void Names_count_in_the_most_there_may_be_in_memory()
    {
        using var e = new TraceStorageEngine(Dir("names-held"), NullLogger<TraceStorageEngine>.Instance, options: new TracesOptions { HotTierMaxBytes = MB });
        e._beforeSegmentWrite  = static () => throw new IOException("the disk said no");
        e._mostUnflushedBytes  = 3 * MB;
        e._longestWaitForRoom  = TimeSpan.Zero;
        int taken = 0;
        var full  = Assert.Throws<IOException>(() => { for (; taken < 2_000; taken++) e.WriteSpan(OfALongName(taken)); });
        Assert.InRange(taken, 360, 390);                      // 8 KB each
        Assert.StartsWith($"{taken} spans (3.", full.Message);
        Assert.InRange(e.PoolsForTest.NameBytes, MB, 3 * MB);     // the live tier's: the other two thirds are not of the pool there is

        // Written, it has the room again, all of it.
        e._beforeSegmentWrite = null;
        e.FlushHotTier();
        e.WaitForFlushForTest();
        e.FlushHotTier();
        e.WaitForFlushForTest();
        Assert.Equal(taken, e.ColdSegmentsForTest.Sum(static f => f.Facts.Spans));
        e._beforeSegmentWrite = static () => throw new IOException("the disk said no");
        int more = 0;
        Assert.Throws<IOException>(() => { for (; more < 2_000; more++) e.WriteSpan(OfALongName(10_000 + more)); });
        Assert.InRange(more, 360, 390);
        e._beforeSegmentWrite = null;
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
        long   per  = BytesOf(blob.Length), what = SpanRows.BytesOfResource;   // it came from, once for each tier
        for (int i = 0; i < 10; i++) e.WriteSpan(Span(i, blob));
        Assert.Equal(10 * per + what, e.HotBytesForTest);
        Assert.Equal(3 * e.HotTierBudgetBytesForTest, e._mostUnflushedBytes);   // of a host with a budget above the least one

        e._beforeSegmentWrite = static () => throw new IOException("the disk said no");
        e.FlushHotTier();
        Assert.Equal(0, e.ColdSegmentCountForTest);
        Assert.Equal(0, e.HotBytesForTest);

        e._mostUnflushedBytes = 13 * per;
        e._longestWaitForRoom = TimeSpan.Zero;
        for (int i = 10; i < 13; i++) Assert.True(e.WriteSpan(Span(i, blob)));
        Assert.Equal(3 * per + what, e.HotBytesForTest);
        Assert.Throws<IOException>(() => e.WriteSpan(Span(13, blob)));

        e._beforeSegmentWrite = null;
        e.FlushHotTier();
        Assert.Equal(2, e.ColdSegmentCountForTest);
        Assert.True(e.WriteSpan(Span(13, blob)));
        Assert.Equal(per + what, e.HotBytesForTest);
    }

    /// <summary>A small tier does not make a small limit: a flush that takes a while on a slow disk has as much to go on as on any host.</summary>
    [Fact]
    public void The_most_there_may_be_in_memory_is_three_tiers_and_three_of_the_least_at_least()
    {
        using var small = new TraceStorageEngine(Dir("small"), NullLogger<TraceStorageEngine>.Instance, options: new TracesOptions { HotTierMaxBytes = MB });
        Assert.Equal(3 * MemoryBudgets.MinTraceHotTierBytes, small._mostUnflushedBytes);
        using var large = new TraceStorageEngine(Dir("large"), NullLogger<TraceStorageEngine>.Instance, options: new TracesOptions { HotTierMaxBytes = 20 * MB });
        Assert.Equal(60 * MB, large._mostUnflushedBytes);
        Assert.Equal(150_000, large._mostUnflushedSpans);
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
