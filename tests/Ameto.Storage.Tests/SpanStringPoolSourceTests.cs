using System.Text;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Ingestion;
using Ameto.Tracing.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// #138 item 6: one request does not take the span pools from the rest. The service pool is never shed, and one request
/// of 4 096 service names filled it until a restart: every later service cost a string a run of spans. The name pool is
/// a tier's, and one request of 16 384 names at a tier's start left every other span of the tier with a string of its own.
///
/// <para>Through the ring and the drainer, as spans arrive: a name turned away is asked for a second time there, behind
/// the request, and a test of the pool by itself does not see that.</para>
/// </summary>
public sealed class SpanStringPoolSourceTests : IDisposable
{
    private readonly string             _root  = Path.Combine(Path.GetTempPath(), "ameto-spanpool-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _clock = new();
    private readonly SpanStringPools       _pools;
    private readonly SpanRingBuffer        _ring;
    private readonly TraceStorageEngine    _engine;
    private readonly SpanIngestionEndpoint _sink;
    private readonly SpanDrainer           _drainer;
    private ulong _span;
    private int   _blocks;

    public SpanStringPoolSourceTests()
    {
        Directory.CreateDirectory(_root);
        _pools   = new SpanStringPools(clock: _clock);
        _ring    = new SpanRingBuffer(capacity: 1_024, maxBytes: 4 * 1024 * 1024, _pools);
        _engine  = new TraceStorageEngine(_root, NullLogger<TraceStorageEngine>.Instance, false, true, null, _pools);
        _sink    = new SpanIngestionEndpoint(_ring, NullLogger<SpanIngestionEndpoint>.Instance);
        _drainer = new SpanDrainer(_ring, _engine, NullLogger<SpanDrainer>.Instance, startLoop: false);
    }

    public void Dispose()
    {
        _engine.Dispose();
        _ring.Dispose();
        TestDataDirectory.Delete(_root);
    }

    /// <summary>A resource block of one service: its name interned once, its spans after it.</summary>
    private void Block(string service, string name = "op", int spans = 2)
    {
        byte[] svc = Encoding.UTF8.GetBytes(service);
        int index  = _sink.InternService(svc);
        for (int i = 0; i < spans; i++)
        {
            _span++;
            Assert.True(_sink.TryIngestRaw(new TraceId(5, _span), new SpanId(_span), default, 1_785_000_000_000_000_000L + (long)_span, 1_000,
                                           Encoding.UTF8.GetBytes(name), index, svc, SpanKind.Server, SpanStatusCode.Unset, 0, []));
        }
        if (++_blocks % 256 == 0) Drain();
    }

    /// <summary>The request ended, and what it brought moved into the tier.</summary>
    private void Drain()
    {
        _sink.EndBatch();
        while (_drainer.DrainOnce(out _) > 0) { }
    }

    [Theory]
    [InlineData(1)]   // one request
    [InlineData(2)]   // and the same one, sent again ten seconds later
    public void A_request_of_five_thousand_services_leaves_room_for_the_next_one(int sent)
    {
        for (int i = 0; i < sent; i++)
        {
            for (int s = 0; s < 5_000; s++) { Block("pod-" + s); Block("pod-" + s); }   // two blocks of each: still one sight
            Drain();
            _clock.Advance(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(SpanStringPools.DefaultMaxServices / 2, _pools.Services.ClaimedCount);

        // A block a minute, until one takes the place: the second — or the third, where the slot its first sight goes into
        // is a pod's for the first minute. Until then, a string of its own a run.
        int blocks = 0;
        string? pooled = null;
        for (; pooled is null && blocks < 3; blocks++)
        {
            Block("billing");
            _clock.Advance(Ameto.Core.StringInternPool.NameSightsApart);
            _pools.Services.TryGet("billing", out pooled, out _);
        }
        Assert.True(pooled is not null, "a service that came again two minutes later took no place");
        Assert.True(blocks > 1, "a service took a place at its first sight");
        Block("other");
        Block("billing");
        Drain();
        var billing = _engine.HotSpansForTest.Where(static r => r.ServiceName == "billing").Select(static r => r.ServiceName).ToList();
        Assert.Equal(2 * blocks + 2, billing.Count);
        Assert.All(billing[(2 * blocks - 2)..], s => Assert.Same(pooled, s));          // one string from the block that took it on
    }

    /// <summary>
    /// The drainer may come to a block minutes after its request: the engine had no room, the ring held the spans. What it
    /// asks for then is still that request's name, and no second sight of it.
    /// </summary>
    [Fact]
    public void A_drain_minutes_after_the_request_is_no_second_sight_of_its_services()
    {
        for (int s = 0; s < SpanStringPools.DefaultMaxServices / 2; s++) Block("pod-" + s, spans: 1);
        Drain();
        _blocks = 0;
        for (int s = 0; s < 200; s++) Block("late-" + s, spans: 1);                    // in the ring: short of the blocks that drain it
        _clock.Advance(2 * Ameto.Core.StringInternPool.NameSightsApart);
        int before = _engine.HotSpansForTest.Count;
        Drain();

        Assert.Equal(before + 200, _engine.HotSpansForTest.Count);
        Assert.Equal(SpanStringPools.DefaultMaxServices / 2, _pools.Services.ClaimedCount);
    }

    /// <summary>The pool's own names, each under its service: those turned away included.</summary>
    [Fact]
    public void A_service_turned_away_keeps_its_own_name_and_is_counted()
    {
        for (int s = 0; s < 3_000; s++) Block("pod-" + s, spans: 1);
        Drain();
        var hot = _engine.HotSpansForTest;
        Assert.Equal(3_000, hot.Count);
        for (int s = 0; s < 3_000; s++) Assert.Equal("pod-" + s, hot[s].ServiceName);
        Assert.Equal(3_000 - SpanStringPools.DefaultMaxServices / 2, _sink.UnpooledServiceNames);
    }

    /// <summary>Items — the log's replay is one road of them — are held to the same half: a restart over a log full of names does not spend the pool either.</summary>
    [Fact]
    public void Services_that_come_as_items_take_no_more_than_half_at_their_first_sight()
    {
        for (int s = 0; s < 5_000; s++) _pools.Service("pod-" + s, out _);
        for (int s = 0; s < 5_000; s++) _pools.Service("pod-" + s, out _);
        Assert.Equal(SpanStringPools.DefaultMaxServices / 2, _pools.Services.ClaimedCount);
    }

    [Fact]
    public void A_request_of_twenty_thousand_names_leaves_the_tiers_pool_to_the_names_that_come_again()
    {
        for (int i = 0; i < 20_000; i++) _pools.Name(Encoding.UTF8.GetBytes("GET /api/user/" + i), out _);
        Assert.Equal(SpanStringPools.DefaultMaxNames / 2, _pools.NamesForTest.ClaimedCount);

        for (int i = 0; i < 10; i++) Block("billing", "GET /orders/{id}", spans: 1);
        Drain();
        var names = _engine.HotSpansForTest.Select(static r => r.Name).ToList();
        Assert.Equal(10, names.Count);
        Assert.All(names[1..], n => Assert.Same(names[1], n));                         // pooled at its second span
    }

    /// <summary>What was seen once stays so when the pool is renewed with its tier: a name of the last one is taken at its first sight in this one.</summary>
    [Fact]
    public void A_name_seen_in_the_last_tier_is_taken_at_its_first_sight_in_this_one()
    {
        FillHalf("a");
        _pools.Name("GET /orders/{id}"u8, out bool first);
        _pools.ShedNames();
        FillHalf("b");
        _pools.Name("GET /orders/{id}"u8, out bool next);
        Assert.Equal((false, true), (first, next));

        void FillHalf(string of) { for (int i = 0; i < SpanStringPools.DefaultMaxNames / 2; i++) _pools.Name(Encoding.UTF8.GetBytes($"{of} {i}"), out _); }
    }
}
