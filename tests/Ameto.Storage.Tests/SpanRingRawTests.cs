using System.Text;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Tracing;
using Ameto.Tracing.Ingestion;
using Ameto.Tracing.Storage;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// TI#3: THE RAW SPAN RING — 72-byte headers in native slots, payloads in a slab arena — and the sink
/// and the drainer on either side of it. Every concurrency fact here is judged by a SEAM: a thread is
/// parked at an exact instant and the window is observed, never waited for.
/// </summary>
public sealed class SpanRingRawTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);
    private static readonly DateTimeOffset Base = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string            _root = Path.Combine(Path.GetTempPath(), "ameto-rawring-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;
    private readonly long              _baseNano = Base.ToUnixTimeMilliseconds() * 1_000_000L;

    public SpanRingRawTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_root);
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private string Dir(string name)
    {
        string d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    // ── the ring ────────────────────────────────────────────────────────────

    /// <summary>
    /// A PAYLOAD GOES IN AND COMES BACK BYTE FOR BYTE, in every shape the arena treats differently:
    /// nothing at all, an ordinary span, one exactly a chunk long, and one larger than a chunk (kept
    /// apart in a managed array). And the budget is whole again once the run is released.
    /// </summary>
    [Fact]
    public void A_payload_goes_through_the_ring_and_comes_back_byte_for_byte()
    {
        using var ring = new SpanRingBuffer(capacity: 64, maxBytes: 4 * 1024 * 1024);
        var shapes = new (string Name, string Service, byte[] Attrs, byte[] More)[]
        {
            ("", "", [], []),
            ("GET /orders/{id}", "billing", Blob("/orders/1", "GET"), []),
            ("x", "s", new byte[SpanRingBuffer.ChunkBytes - 2], []),    // exactly one chunk of payload
            ("big", "billing", Filled(100_000), []),                     // larger than a chunk: kept apart
            ("é ünïcode 名前", "サービス", Blob("/ü", "PUT"), []),
            ("POST /charge", "billing", Blob("/charge", "POST"), Stamp(7)),              // and what a span has besides its attributes
            ("", "", [], [1]),
            ("x", "s", Stamp(1), new byte[SpanRingBuffer.ChunkBytes - 2 - Stamp(1).Length - 4]),   // the three and a length: one chunk again
            ("big", "billing", Stamp(2), Filled(60_000)),
        };

        for (int i = 0; i < shapes.Length; i++)
        {
            var h = Fields(i);
            int idx = shapes[i].Service.Length == 0 ? -1 : ring.Pools.Services.Intern(Encoding.UTF8.GetBytes(shapes[i].Service));
            Assert.True(ring.TryEnqueueRaw(in h, Encoding.UTF8.GetBytes(shapes[i].Name), idx,
                                           Encoding.UTF8.GetBytes(shapes[i].Service), shapes[i].Attrs, shapes[i].More));
        }
        ring.EndBatch();

        var headers = new SpanHeader[16];
        var apart   = new byte[]?[16];
        int n = ring.TryDequeueMany(headers, apart);
        Assert.Equal(shapes.Length, n);

        var batch = ring.Drained(headers.AsSpan(0, n), apart.AsSpan(0, n), new ServiceIndexCache());
        for (int i = 0; i < n; i++)
        {
            Assert.Equal(Fields(i).SpanId, batch.Header(i).SpanId);
            Assert.Equal(shapes[i].Name,    Encoding.UTF8.GetString(batch.NameUtf8(i)));
            Assert.Equal(shapes[i].Service, Encoding.UTF8.GetString(batch.ServiceUtf8(i)));
            Assert.True(shapes[i].Attrs.AsSpan().SequenceEqual(batch.Attributes(i)), $"attributes of shape {i}");
            Assert.True(shapes[i].More.AsSpan().SequenceEqual(batch.More(i)), $"what shape {i} has besides them");
        }
        Assert.NotNull(apart[3]);                                        // the big one never touched the arena
        Assert.True(headers[3].PayloadArenaOffset <= -2);                // parked apart, by place

        ring.Release(headers.AsSpan(0, n));
        Assert.Equal(0, ring.BytesInFlight);
    }

    /// <summary>
    /// THE OLD RING'S "PUBLISHED HEAD WITH A NULL SLOT", PRESERVED. A producer that has CLAIMED a slot
    /// and not yet written it is parked; a later producer publishes the slot after it. The consumer
    /// must take what is before the gap, STOP at the gap — not skip it, not read it half-written, not
    /// spin on it — and take both, in order, once the gap is written.
    /// </summary>
    [Fact]
    public async Task A_claimed_but_unwritten_slot_stops_the_consumer_and_is_taken_in_order()
    {
        using var ring = new SpanRingBuffer(capacity: 16, maxBytes: 1024 * 1024);
        var claimed = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        using var _ = Seam.ReleasedOnExit(release);

        Enqueue(ring, 0);                                                // published: position 0
        ring.EndBatch();   // on THIS thread: a batch begins and ends on one thread, and this test awaits

        ring._afterSlotClaimedForTest = pos =>
        {
            if (pos != 1) return;
            claimed.TrySetResult();
            release.Task.GetAwaiter().GetResult();                       // claimed, NOT written
        };
        var gap = Task.Run(() => { Enqueue(ring, 1); ring.EndBatch(); });
        await claimed.Task.WaitAsync(HangGuard);
        ring._afterSlotClaimedForTest = null;

        await Task.Run(() => { Enqueue(ring, 2); ring.EndBatch(); });   // published behind the gap: position 2

        var headers = new SpanHeader[8];
        var apart   = new byte[]?[8];
        int first = ring.TryDequeueMany(headers, apart);
        Assert.Equal(1, first);                                          // took 0, stopped at the gap
        Assert.Equal(new SpanId(1), headers[0].SpanId);
        ring.Release(headers.AsSpan(0, first));

        Assert.Equal(0, ring.TryDequeueMany(headers, apart));            // still stopped, still not skipped

        release.SetResult();
        await gap.WaitAsync(HangGuard);

        int rest = ring.TryDequeueMany(headers, apart);
        Assert.Equal(2, rest);
        Assert.Equal(new SpanId(2), headers[0].SpanId);                  // the gap, first
        Assert.Equal(new SpanId(3), headers[1].SpanId);                  // then what was behind it
        ring.Release(headers.AsSpan(0, rest));
        ring.EndBatch();
    }

    /// <summary>
    /// F2 — A FAULT BETWEEN CLAIM AND PUBLISH MUST NOT WEDGE THE RING. The consumer stops at a
    /// claimed-but-unwritten slot and waits for it; a producer that throws in that window (the
    /// oversize path used to allocate a dictionary node there — an OutOfMemoryException on a
    /// 512 MB host) left the slot claimed forever, the consumer stopped at it forever, the ring
    /// filled and every later span was refused until a restart. The seam throws at exactly that
    /// point, for an ordinary span and for one kept apart from the arena: the spans after it must
    /// still come out, and the budget must be whole again.
    /// </summary>
    [Theory]
    [InlineData(100)]
    [InlineData(SpanRingBuffer.ChunkBytes + 1_000)]
    public void A_fault_between_claim_and_publish_does_not_wedge_the_ring(int blobBytes)
    {
        using var ring = new SpanRingBuffer(capacity: 16, maxBytes: 4 * 1024 * 1024);
        ring._afterSlotClaimedForTest = pos => { if (pos == 1) throw new OutOfMemoryException("injected at the claim"); };

        Enqueue(ring, 0);
        var h = Fields(1);
        Assert.Throws<OutOfMemoryException>(() => ring.TryEnqueueRaw(in h, "op"u8, -1, "svc"u8, Filled(blobBytes), []));
        for (int i = 2; i < 5; i++) Enqueue(ring, i);
        ring.EndBatch();
        ring._afterSlotClaimedForTest = null;

        var headers = new SpanHeader[16];
        var apart   = new byte[]?[16];
        int n = ring.TryDequeueMany(headers, apart);
        Assert.Equal(4, n);                                              // 0, 2, 3, 4 — the faulted one is skipped, not waited for
        Assert.Equal(new SpanId(1), headers[0].SpanId);
        Assert.Equal(new SpanId(3), headers[1].SpanId);
        Assert.Equal(new SpanId(5), headers[3].SpanId);
        ring.Release(headers.AsSpan(0, n));
        Assert.Equal(0, ring.BytesInFlight);                            // the faulted span gave its bytes back

        for (int round = 0; round < 40; round++)                         // and the ring keeps flowing past the lap
        {
            Enqueue(ring, 100 + round);
            ring.EndBatch();
            Assert.Equal(1, ring.TryDequeueMany(headers, apart));
            ring.Release(headers.AsSpan(0, 1));
        }
    }

    // ── F3: the idle trim ────────────────────────────────────────────────────

    private const int ChunkSpan = 40_000;   // one span per chunk: two would not fit in 64 KB

    private int EnqueueChunkSpans(SpanRingBuffer ring, int first, int count)
    {
        for (int i = first; i < first + count; i++)
        {
            var h = Fields(i);
            Assert.True(ring.TryEnqueueRaw(in h, "op"u8, -1, "svc"u8, Stamp(i), []));
        }
        return count;
    }

    /// <summary>
    /// A drained 32-chunk burst whose spans in the LOW chunks (below <see cref="SpanRingBuffer.LowWaterChunks"/>)
    /// are still in use: the low free list is empty, so a producer that needs a chunk must go to the
    /// high list — the one a trim takes. Returns the held spans, to be released by the caller.
    /// </summary>
    private SpanHeader[] DrainHoldingTheLowChunks(SpanRingBuffer ring)
    {
        var headers = new SpanHeader[64];
        var apart   = new byte[]?[64];
        EnqueueChunkSpans(ring, 0, 32);
        ring.EndBatch();
        int n = ring.TryDequeueMany(headers, apart);
        Assert.Equal(32, n);

        var held = new List<SpanHeader>();
        for (int i = 0; i < n; i++)
        {
            if (headers[i].PayloadArenaOffset / SpanRingBuffer.ChunkBytes < SpanRingBuffer.LowWaterChunks) held.Add(headers[i]);
            else ring.Release(headers.AsSpan(i, 1));
        }
        Assert.Equal(SpanRingBuffer.LowWaterChunks, held.Count);
        return held.ToArray();
    }

    /// <summary>A payload whose bytes say which span it is, so a chunk given back under a span shows.</summary>
    private static byte[] Stamp(int i)
    {
        var a = new byte[ChunkSpan];
        for (int k = 0; k < a.Length; k++) a[k] = (byte)(i * 7 + k);
        return a;
    }

    /// <summary>
    /// F3 — A BURST IS GIVEN BACK ONCE THE RING IS IDLE. Sixty-four chunks of backlog, drained: the
    /// high-water mark used to be the arena's residency for the life of the process. The trim takes
    /// it down to the low-water mark, and the ring works across the given-back range afterwards —
    /// the chunks are committed again as they are reached, and every byte comes back as it went in.
    /// </summary>
    [Fact]
    public void A_burst_is_given_back_once_the_ring_is_idle_and_the_ring_still_works()
    {
        using var ring = new SpanRingBuffer(capacity: 1_024, maxBytes: 8 * 1024 * 1024);
        var headers = new SpanHeader[128];
        var apart   = new byte[]?[128];

        EnqueueChunkSpans(ring, 0, 64);
        ring.EndBatch();
        int n = ring.TryDequeueMany(headers, apart);
        ring.Release(headers.AsSpan(0, n));
        long before = ring.ArenaHighWaterBytes;

        long given = ring.TrimIdleArena();
        _out.WriteLine($"burst reached {before:N0} B; trim gave back {given:N0} B; high water now {ring.ArenaHighWaterBytes:N0} B");
        Assert.Equal(64L * SpanRingBuffer.ChunkBytes, before);
        if (TrimGivesBack)
        {
            Assert.True(given >= (64 - SpanRingBuffer.LowWaterChunks) * (long)SpanRingBuffer.ChunkBytes - Environment.SystemPageSize);
            Assert.Equal((long)SpanRingBuffer.LowWaterChunks * SpanRingBuffer.ChunkBytes, ring.ArenaHighWaterBytes);
        }
        else Assert.Equal(0, given);

        // Across the given-back range again: committed afresh, byte for byte.
        EnqueueChunkSpans(ring, 1_000, 64);
        ring.EndBatch();
        n = ring.TryDequeueMany(headers, apart);
        Assert.Equal(64, n);
        var batch = ring.Drained(headers.AsSpan(0, n), apart.AsSpan(0, n), new ServiceIndexCache());
        for (int i = 0; i < n; i++)
            Assert.True(Stamp(1_000 + i).AsSpan().SequenceEqual(batch.Attributes(i)), $"span {i} after the trim");
        ring.Release(headers.AsSpan(0, n));
        Assert.Equal(0, ring.RefusedNoArena);
    }

    /// <summary>
    /// Whether this platform's trim gives memory back at all: VirtualFree on Windows, madvise on the
    /// plain Linux allocation. Anywhere else the arena keeps its pages and the trim answers 0.
    /// </summary>
    private static bool TrimGivesBack => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    /// <summary>
    /// THE TRIM NEVER GIVES BACK A CHUNK SOMETHING STILL USES. Sixty-four chunks drained, but the
    /// spans in chunks 10, 39 and 40 not yet released (the drainer is still copying them): the trim
    /// may give back only what lies ABOVE chunk 40, and those spans' bytes must read back whole —
    /// chunk 40 sits right against the cut, so a page rounded the wrong way at the boundary shows
    /// here. Released, the next trim takes the rest down to the low-water mark.
    ///
    /// <para>PLATFORM-AWARE, because the bytes given back are counted differently: exactly the 23
    /// chunks on Windows (the committed range is decommitted), from the cut to the END of the arena
    /// on Linux (madvise covers never-touched pages too), and nothing elsewhere. The high-water mark
    /// and the live bytes are the same claim everywhere.</para>
    /// </summary>
    [Fact]
    public void The_trim_never_gives_back_a_chunk_a_span_still_uses()
    {
        using var ring = new SpanRingBuffer(capacity: 1_024, maxBytes: 8 * 1024 * 1024);
        var headers = new SpanHeader[128];
        var apart   = new byte[]?[128];

        EnqueueChunkSpans(ring, 0, 64);
        ring.EndBatch();
        int n = ring.TryDequeueMany(headers, apart);
        Assert.Equal(64, n);

        int[] heldChunks = [10, 39, 40];
        var   held = new List<int>();
        for (int i = 0; i < n; i++)
        {
            if (Array.IndexOf(heldChunks, headers[i].PayloadArenaOffset / SpanRingBuffer.ChunkBytes) >= 0) held.Add(i);
            else ring.Release(headers.AsSpan(i, 1));                      // everything else
        }
        Assert.Equal(3, held.Count);

        long given = ring.TrimIdleArena();
        _out.WriteLine($"trim with chunks 10, 39, 40 in use gave back {given:N0} B");
        if (OperatingSystem.IsWindows())    Assert.Equal((64 - 41) * (long)SpanRingBuffer.ChunkBytes, given);
        else if (OperatingSystem.IsLinux()) Assert.True(given >= (64 - 41) * (long)SpanRingBuffer.ChunkBytes - Environment.SystemPageSize);
        else                                Assert.Equal(0, given);
        if (TrimGivesBack) Assert.Equal(41L * SpanRingBuffer.ChunkBytes, ring.ArenaHighWaterBytes);

        foreach (int i in held)
        {
            var batch = ring.Drained(headers.AsSpan(i, 1), apart.AsSpan(i, 1), new ServiceIndexCache());
            Assert.True(Stamp(i).AsSpan().SequenceEqual(batch.Attributes(0)),
                $"the span in chunk {headers[i].PayloadArenaOffset / SpanRingBuffer.ChunkBytes}, still in use, did not read back whole");
            ring.Release(headers.AsSpan(i, 1));
        }

        long rest = ring.TrimIdleArena();
        if (TrimGivesBack)
        {
            Assert.True(rest > 0);
            Assert.Equal((long)SpanRingBuffer.LowWaterChunks * SpanRingBuffer.ChunkBytes, ring.ArenaHighWaterBytes);
        }
    }

    /// <summary>
    /// L4 — A CHUNK RELEASED DURING A TRIM GOES BACK ABOVE THE GIVEN-BACK ONES. Sixty-four chunks
    /// drained, the low sixteen and chunk 20 still in use; the trim takes the high list and, while it
    /// holds it (seam), chunk 20 is released. The trim gives back 21..63. Chunk 20 was in use, so it
    /// is committed — and it used to land UNDER the given-back chunks, breaking the order
    /// AcquireChunk relies on (every committed free chunk above every uncommitted one): on Windows,
    /// with commit charge exhausted, a failed commit at the head refused a span with chunk 20 free
    /// underneath. Platform-independent claim: the next five chunks handed out are 16..20, all
    /// committed, before any given-back one.
    /// </summary>
    [Fact]
    public void A_chunk_released_during_a_trim_goes_back_above_the_given_back_ones()
    {
        using var ring = new SpanRingBuffer(capacity: 1_024, maxBytes: 8 * 1024 * 1024);
        var headers = new SpanHeader[128];
        var apart   = new byte[]?[128];

        EnqueueChunkSpans(ring, 0, 64);
        ring.EndBatch();
        int n = ring.TryDequeueMany(headers, apart);
        Assert.Equal(64, n);
        var held = new List<SpanHeader>();
        int twenty = -1;
        for (int i = 0; i < n; i++)
        {
            int chunk = headers[i].PayloadArenaOffset / SpanRingBuffer.ChunkBytes;
            if (chunk == 20) twenty = i;
            else if (chunk < SpanRingBuffer.LowWaterChunks) held.Add(headers[i]);   // producers must go to the high list
            else ring.Release(headers.AsSpan(i, 1));
        }
        Assert.True(twenty >= 0);

        ring._whileTrimmingForTest = () => ring.Release(headers.AsSpan(twenty, 1));   // released while the trim holds the list
        long given = ring.TrimIdleArena();
        ring._whileTrimmingForTest = null;

        var next = new int[5];
        var fresh = new SpanHeader[8];
        EnqueueChunkSpans(ring, 2_000, next.Length);
        ring.EndBatch();
        Assert.Equal(next.Length, ring.TryDequeueMany(fresh, apart));
        for (int i = 0; i < next.Length; i++) next[i] = fresh[i].PayloadArenaOffset / SpanRingBuffer.ChunkBytes;
        _out.WriteLine($"trim gave back {given:N0} B; the next chunks handed out: {string.Join(", ", next)}");

        Array.Sort(next);
        Assert.Equal([16, 17, 18, 19, 20], next);
        ring.Release(fresh.AsSpan(0, next.Length));
        ring.Release(held.ToArray());
    }

    /// <summary>
    /// L2 — A TRIM UNDER STEADY TRAFFIC STILL GIVES THE BURST BACK. A 64-chunk burst, drained, frees
    /// its chunks in order, so with one LIFO free list the chunk on top was the HIGHEST the burst
    /// reached: steady single-batch traffic then lived in chunk 63, and a trim that met a batch open
    /// there (as one will, under steady traffic) could give back nothing above it — the burst stayed
    /// resident for as long as the traffic lasted. The low chunks are now popped first: the traffic
    /// lives below the low-water mark, and the trim that meets its open batch gives back 16..63.
    /// </summary>
    [Fact]
    public void A_trim_under_steady_single_batch_traffic_gives_the_burst_back()
    {
        using var ring = new SpanRingBuffer(capacity: 1_024, maxBytes: 8 * 1024 * 1024);
        var headers = new SpanHeader[128];
        var apart   = new byte[]?[128];

        EnqueueChunkSpans(ring, 0, 64);
        ring.EndBatch();
        int n = ring.TryDequeueMany(headers, apart);
        Assert.Equal(64, n);
        ring.Release(headers.AsSpan(0, n));                               // the burst, drained in order

        for (int round = 0; round < 100; round++)                         // steady traffic, drained as it comes
        {
            Enqueue(ring, 100 + round);
            ring.EndBatch();
            Assert.Equal(1, ring.TryDequeueMany(headers, apart));
            ring.Release(headers.AsSpan(0, 1));
        }

        // The trim meets the traffic mid-batch: a request is being parsed, its span in the ring.
        Enqueue(ring, 1_000);
        Assert.Equal(1, ring.TryDequeueMany(headers, apart));
        int inUse = headers[0].PayloadArenaOffset / SpanRingBuffer.ChunkBytes;

        long given = ring.TrimIdleArena();
        _out.WriteLine($"steady traffic lives in chunk {inUse}; a trim meeting its open batch gave back {given:N0} B, high water now {ring.ArenaHighWaterBytes:N0} B");
        Assert.True(inUse < SpanRingBuffer.LowWaterChunks, $"steady traffic after a burst lives in chunk {inUse}, above the low-water mark");
        if (TrimGivesBack)
        {
            Assert.True(given >= (64 - SpanRingBuffer.LowWaterChunks) * (long)SpanRingBuffer.ChunkBytes - Environment.SystemPageSize,
                $"a trim under steady traffic gave back {given:N0} B of a 64-chunk burst");
            Assert.Equal((long)SpanRingBuffer.LowWaterChunks * SpanRingBuffer.ChunkBytes, ring.ArenaHighWaterBytes);
        }

        var batch = ring.Drained(headers.AsSpan(0, 1), apart.AsSpan(0, 1), new ServiceIndexCache());
        Assert.True(Blob("/r/1000", "GET").AsSpan().SequenceEqual(batch.Attributes(0)), "the span in use did not read back whole");
        ring.EndBatch();
        ring.Release(headers.AsSpan(0, 1));
    }

    /// <summary>
    /// THE DRAINER TRIMS THE ARENA WHEN IT FINDS THE RING IDLE — the wiring, not the trim. A 64-chunk
    /// burst is waiting when a real drain loop starts (trim interval zero, so the first idle wake
    /// qualifies): the loop drains it into the engine, finds the ring empty, and must call the trim
    /// (seam, with what it gave back) — and the ring's high-water mark must be back at the low-water mark.
    /// </summary>
    [Fact]
    public async Task The_drainer_trims_the_arena_once_it_finds_the_ring_idle_after_a_burst()
    {
        var pools = new SpanStringPools();
        using var ring   = new SpanRingBuffer(capacity: 1_024, maxBytes: 8 * 1024 * 1024, pools);
        using var engine = new TraceStorageEngine(Dir("trim"), NullLogger<TraceStorageEngine>.Instance,
                                                  null, pools);

        string wide = new('x', 39_000);                                    // one span per chunk
        for (int i = 0; i < 64; i++)
        {
            var h = Fields(i);
            Assert.True(ring.TryEnqueueRaw(in h, "op"u8, -1, "svc"u8, Blob(wide, "GET"), []));
        }
        ring.EndBatch();
        Assert.Equal(64L * SpanRingBuffer.ChunkBytes, ring.ArenaHighWaterBytes);

        var trimmed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var drainer = new SpanDrainer(ring, engine, NullLogger<SpanDrainer>.Instance, startLoop: true,
                                      arenaTrimInterval: TimeSpan.Zero,
                                      afterArenaTrimForTest: given => trimmed.TrySetResult(given));
        try
        {
            long given = await trimmed.Task.WaitAsync(HangGuard);
            _out.WriteLine($"the drain loop's first idle wake trimmed {given:N0} B; high water now {ring.ArenaHighWaterBytes:N0} B");
            Assert.Equal(64, engine.HotSpansForTest.Count);
            if (TrimGivesBack)
            {
                Assert.True(given >= (64 - SpanRingBuffer.LowWaterChunks) * (long)SpanRingBuffer.ChunkBytes - Environment.SystemPageSize);
                Assert.Equal((long)SpanRingBuffer.LowWaterChunks * SpanRingBuffer.ChunkBytes, ring.ArenaHighWaterBytes);
            }
        }
        finally { await drainer.DisposeAsync(); }
    }

    /// <summary>
    /// A PRODUCER THAT MEETS A TRIM WAITS FOR IT, IT DOES NOT REFUSE. The trim holds the whole high
    /// free list; with every low chunk in use, a producer that needs a chunk in that moment finds
    /// both lists empty. Parked inside the
    /// trim (seam), a producer on another thread asks for a chunk: it must be seen WAITING, and once
    /// the trim is done its span must be taken — not counted as refused for want of arena.
    /// </summary>
    [Fact]
    public async Task A_producer_that_meets_a_trim_waits_for_it_instead_of_refusing()
    {
        using var ring = new SpanRingBuffer(capacity: 1_024, maxBytes: 8 * 1024 * 1024);
        var headers = new SpanHeader[128];
        var apart   = new byte[]?[128];
        var held = DrainHoldingTheLowChunks(ring);                       // a producer must go to the high list

        var waiting = new TaskCompletionSource();
        ring._onWaitingForTrimForTest = () => waiting.TrySetResult();
        Task<bool>? producer = null;
        Task? first = null;
        ring._whileTrimmingForTest = () =>
        {
            producer = Task.Run(() =>
            {
                var h = Fields(500);
                bool ok = ring.TryEnqueueRaw(in h, "op"u8, -1, "svc"u8, Stamp(500), []);
                ring.EndBatch();
                return ok;
            });
            first = Task.WhenAny(waiting.Task, producer).WaitAsync(HangGuard).GetAwaiter().GetResult();
        };

        ring.TrimIdleArena();
        ring._whileTrimmingForTest = null;
        ring._onWaitingForTrimForTest = null;

        Assert.Same(waiting.Task, first);                                // it waited, rather than answering
        Assert.True(await producer!.WaitAsync(HangGuard), "the span was refused because a trim held the free list");
        Assert.Equal(0, ring.RefusedNoArena);
        Assert.Equal(1, ring.TryDequeueMany(headers, apart));
        ring.Release(headers.AsSpan(0, 1));
        ring.Release(held);
    }

    /// <summary>
    /// L3 — A PRODUCER WAITING FOR A TRIM SLEEPS, IT DOES NOT SPIN. The trim is held (seam) for a
    /// fixed 200 ms after the producer is first seen waiting, standing in for a drainer descheduled
    /// mid-trim in a CPU-limited container. A waiter that escalates to Sleep(1) goes round its loop
    /// a few hundred times at most in that window (20 spins/yields, then one iteration per ≥ 0.5 ms
    /// sleep); a pure spin goes round it tens of thousands of times, burning the quota the request
    /// threads need. The verdict is the iteration count over the held window, with an order of
    /// magnitude on each side of the bound.
    /// </summary>
    [Fact]
    public async Task A_producer_waiting_for_a_trim_backs_off_to_sleeping_instead_of_spinning()
    {
        using var ring = new SpanRingBuffer(capacity: 1_024, maxBytes: 8 * 1024 * 1024);
        var headers = new SpanHeader[128];
        var apart   = new byte[]?[128];
        var held = DrainHoldingTheLowChunks(ring);                       // a producer must go to the high list

        long waits = 0, duringHold = 0;
        var waiting = new TaskCompletionSource();
        ring._onWaitingForTrimForTest = () => { Interlocked.Increment(ref waits); waiting.TrySetResult(); };
        Task<bool>? producer = null;
        ring._whileTrimmingForTest = () =>
        {
            producer = Task.Run(() =>
            {
                var h = Fields(500);
                bool ok = ring.TryEnqueueRaw(in h, "op"u8, -1, "svc"u8, Stamp(500), []);
                ring.EndBatch();
                return ok;
            });
            waiting.Task.WaitAsync(HangGuard).GetAwaiter().GetResult();
            long from = Interlocked.Read(ref waits);
            Thread.Sleep(200);                                           // the descheduled drainer
            duringHold = Interlocked.Read(ref waits) - from;
        };

        ring.TrimIdleArena();
        ring._whileTrimmingForTest = null;
        ring._onWaitingForTrimForTest = null;

        _out.WriteLine($"a producer went round its wait {duringHold:N0} times while a trim was held for 200 ms");
        Assert.True(await producer!.WaitAsync(HangGuard), "the span was refused because a trim held the free list");
        Assert.True(duringHold < 2_000,
            $"the producer went round its wait {duringHold:N0} times in 200 ms: it spins instead of sleeping");
        ring.Release(headers.AsSpan(0, ring.TryDequeueMany(headers, apart)));
        ring.Release(held);
    }

    /// <summary>
    /// A PRODUCER THAT LOOKED DURING A TRIM AND DECIDES AFTER IT ENDED RETRIES — IT DOES NOT REFUSE.
    /// The producer finds both lists empty because the trim holds the high one, and is parked (seam)
    /// before it decides; the trim then finishes and puts the list back. Deciding by "is a trim
    /// running NOW?" answered no, and the span was refused with the list full of free chunks. The
    /// decision now asks whether a trim ran at any point while it looked (an epoch, odd during a
    /// trim, moved at both ends), and a producer that cannot rule that out looks again.
    /// </summary>
    [Fact]
    public async Task A_producer_that_looked_during_a_trim_and_decides_after_it_ends_retries_instead_of_refusing()
    {
        using var ring = new SpanRingBuffer(capacity: 1_024, maxBytes: 8 * 1024 * 1024);
        var headers = new SpanHeader[128];
        var apart   = new byte[]?[128];
        var held = DrainHoldingTheLowChunks(ring);                       // a producer must go to the high list

        var sawEmpty = new TaskCompletionSource();
        var trimDone = new TaskCompletionSource();
        using var _ = Seam.ReleasedOnExit(trimDone);
        int looks = 0;
        ring._afterListsFoundEmptyForTest = () =>
        {
            if (Interlocked.Increment(ref looks) != 1) return;
            sawEmpty.TrySetResult();
            trimDone.Task.WaitAsync(HangGuard).GetAwaiter().GetResult(); // the trim ends between the look and the decision
        };
        Task<bool>? producer = null;
        ring._whileTrimmingForTest = () =>
        {
            producer = Task.Run(() =>
            {
                var h = Fields(500);
                bool ok = ring.TryEnqueueRaw(in h, "op"u8, -1, "svc"u8, Stamp(500), []);
                ring.EndBatch();
                return ok;
            });
            sawEmpty.Task.WaitAsync(HangGuard).GetAwaiter().GetResult();
        };

        ring.TrimIdleArena();
        ring._whileTrimmingForTest = null;
        trimDone.SetResult();

        bool taken = await producer!.WaitAsync(HangGuard);
        ring._afterListsFoundEmptyForTest = null;
        _out.WriteLine($"looked {looks} time(s); taken: {taken}; refused for want of arena: {ring.RefusedNoArena}");
        Assert.True(taken, "the span was refused: the producer decided after the trim ended that the lists were really empty");
        Assert.Equal(0, ring.RefusedNoArena);
        Assert.Equal(1, ring.TryDequeueMany(headers, apart));
        ring.Release(headers.AsSpan(0, 1));
        ring.Release(held);
    }

    /// <summary>
    /// A CHUNK FREED INTO THE LOW LIST AFTER THE PRODUCER LOOKED THERE IS FOUND BEFORE A REFUSAL (#94).
    /// The two free lists are read one after the other: a producer finds the low list empty, a drained
    /// span then frees a low chunk while another producer takes the last high one, and the producer
    /// finds the high list empty too — with no trim running, so it refused the span for want of an
    /// arena that had a free chunk the whole time.
    ///
    /// <para>At the seam, on one thread: the arena is filled to its last chunk and drained but not
    /// released, so both lists are empty; the producer's look-then-decide seam frees one LOW chunk
    /// (a drained span's release) after the lists were found empty. Reverted (refused on "both
    /// empty, no trim"): the span is refused and <c>RefusedNoArena</c> moves.</para>
    /// </summary>
    [Fact]
    public void A_low_chunk_freed_between_the_look_and_the_decision_is_taken_not_refused()
    {
        using var ring = new SpanRingBuffer(capacity: 1_024, maxBytes: 8 * 1024 * 1024);
        var headers = new SpanHeader[1_024];
        var apart   = new byte[]?[1_024];

        // Every chunk of the arena, one span each, then one more: refused for want of arena. That
        // refusal is the fixture's proof that both free lists are now empty.
        int filled = 0;
        while (true)
        {
            var h = Fields(filled);
            if (!ring.TryEnqueueRaw(in h, "op"u8, -1, "svc"u8, Stamp(filled), [])) break;
            filled++;
            Assert.True(filled < 1_000, "the arena never filled");
        }
        ring.EndBatch();
        Assert.Equal(1, ring.RefusedNoArena);
        int n = ring.TryDequeueMany(headers, apart);                      // drained, still unreleased
        Assert.Equal(filled, n);
        int low = Array.FindIndex(headers, 0, n, static h => h.PayloadArenaOffset / SpanRingBuffer.ChunkBytes == 5);
        Assert.True(low >= 0, "no span in low chunk 5");

        int looks = 0;
        ring._afterListsFoundEmptyForTest = () =>
        {
            if (Interlocked.Increment(ref looks) != 1) return;
            ring.Release(headers.AsSpan(low, 1));                          // chunk 5 back on the LOW list, after the look
        };

        var span = Fields(5_000);
        bool taken = ring.TryEnqueueRaw(in span, "op"u8, -1, "svc"u8, Stamp(5_000), []);
        ring.EndBatch();
        ring._afterListsFoundEmptyForTest = null;

        _out.WriteLine($"{filled} chunks filled; looked {looks} time(s); taken: {taken}; refused for want of arena: {ring.RefusedNoArena}");
        Assert.Equal(1, looks);
        Assert.True(taken, "the span was refused with a free chunk on the low list");
        Assert.Equal(1, ring.RefusedNoArena);                             // only the fixture's own refusal

        int m = ring.TryDequeueMany(headers.AsSpan(n), apart.AsSpan(n));
        Assert.Equal(1, m);
        Assert.Equal(5, headers[n].PayloadArenaOffset / SpanRingBuffer.ChunkBytes);
        for (int i = 0; i < n + m; i++)
            if (i != low) ring.Release(headers.AsSpan(i, 1));
    }

    /// <summary>
    /// …AND ONE TAKEN AGAIN BEFORE THE DECISION, WITH A HIGH CHUNK FREED MEANWHILE, IS NOT A REFUSAL
    /// EITHER (review F4). Re-reading the low list's index once narrowed the false refusal and did not
    /// close it: A finds the low list empty; low chunk L is freed; A finds the high list empty; high
    /// chunk H is freed and producer C takes L; A re-reads the low list — empty — and refused, with H
    /// free and no instant at which both lists were empty. The decision now compares the low head's
    /// VERSIONED value with the one read before the look, and L's round trip moved it.
    ///
    /// <para>At the seams: the arena is filled and drained unreleased, as above; between A's two
    /// looks the seam frees low chunk 5; after both were found empty it frees high chunk 20 and runs
    /// producer C to completion on another thread (C pops the low list first, so it takes chunk 5).
    /// Reverted (one re-read of the low index): A's span is refused and <c>RefusedNoArena</c> moves
    /// to 2.</para>
    /// </summary>
    [Fact]
    public void A_low_chunk_freed_and_taken_again_while_a_high_one_frees_is_not_a_refusal()
    {
        using var ring = new SpanRingBuffer(capacity: 1_024, maxBytes: 8 * 1024 * 1024);
        var headers = new SpanHeader[1_024];
        var apart   = new byte[]?[1_024];

        int filled = 0;
        while (true)
        {
            var h = Fields(filled);
            if (!ring.TryEnqueueRaw(in h, "op"u8, -1, "svc"u8, Stamp(filled), [])) break;
            filled++;
            Assert.True(filled < 1_000, "the arena never filled");
        }
        ring.EndBatch();
        Assert.Equal(1, ring.RefusedNoArena);                             // both free lists are empty now
        int n = ring.TryDequeueMany(headers, apart);                      // drained, still unreleased
        Assert.Equal(filled, n);
        int low  = Array.FindIndex(headers, 0, n, static h => h.PayloadArenaOffset / SpanRingBuffer.ChunkBytes == 5);
        int high = Array.FindIndex(headers, 0, n, static h => h.PayloadArenaOffset / SpanRingBuffer.ChunkBytes == 20);
        Assert.True(low >= 0 && high >= 0, "no span in low chunk 5 or high chunk 20");
        Assert.True(20 >= SpanRingBuffer.LowWaterChunks && 5 < SpanRingBuffer.LowWaterChunks);

        int between = 0, decided = 0;
        bool cTaken = false;
        int  cChunk = -1;
        ring._betweenListLooksForTest = () =>
        {
            if (Interlocked.Increment(ref between) != 1) return;
            ring.Release(headers.AsSpan(low, 1));                         // L freed after A's low look
        };
        ring._afterListsFoundEmptyForTest = () =>
        {
            if (Interlocked.Increment(ref decided) != 1) return;
            ring.Release(headers.AsSpan(high, 1));                        // H freed…
            Task.Run(() =>                                                // …and producer C takes L
            {
                var c = Fields(6_000);
                cTaken = ring.TryEnqueueRaw(in c, "op"u8, -1, "svc"u8, Stamp(6_000), []);
                ring.EndBatch();
            }).Wait(HangGuard);
        };

        var span = Fields(5_000);
        bool taken = ring.TryEnqueueRaw(in span, "op"u8, -1, "svc"u8, Stamp(5_000), []);
        ring.EndBatch();
        ring._betweenListLooksForTest     = null;
        ring._afterListsFoundEmptyForTest = null;

        int m = ring.TryDequeueMany(headers.AsSpan(n), apart.AsSpan(n));
        for (int i = n; i < n + m; i++)
            if (headers[i].TraceId.Equals(Fields(6_000).TraceId)) cChunk = headers[i].PayloadArenaOffset / SpanRingBuffer.ChunkBytes;

        _out.WriteLine($"{filled} chunks filled; looks between {between}, decisions {decided}; C took chunk {cChunk}; "
                     + $"A taken: {taken}; refused for want of arena: {ring.RefusedNoArena}");
        Assert.True(cTaken, "producer C was refused");
        Assert.Equal(5, cChunk);                                          // C did take L
        Assert.True(taken, "A's span was refused with high chunk 20 free");
        Assert.Equal(1, ring.RefusedNoArena);                             // only the fixture's own refusal
        Assert.Equal(2, m);
        for (int i = 0; i < n + m; i++)
            if (i != low && i != high) ring.Release(headers.AsSpan(i, 1));
    }

    /// <summary>
    /// A CHUNK IS REUSED ONLY WHEN EVERY SPAN IN IT IS DRAINED, AND THEN FIRST. Three spans in one chunk,
    /// one drained: a new batch must NOT be packed into that chunk. All drained: the next batch gets it
    /// back (LIFO), so a drainer that keeps up works in one chunk forever — the arena's residency is
    /// the deepest the backlog has been, not how much has passed through.
    /// </summary>
    [Fact]
    public void A_chunk_comes_back_only_when_its_last_span_is_drained_and_is_reused_first()
    {
        using var ring = new SpanRingBuffer(capacity: 64, maxBytes: 8 * 1024 * 1024);
        var headers = new SpanHeader[8];
        var apart   = new byte[]?[8];

        for (int i = 0; i < 3; i++) Enqueue(ring, i);
        ring.EndBatch();
        int c0 = ChunkOf(Peek(ring, headers, apart, take: 1));           // drains ONE of the three

        for (int i = 3; i < 4; i++) Enqueue(ring, i);
        ring.EndBatch();
        int n = ring.TryDequeueMany(headers, apart);
        Assert.Equal(3, n);                                               // the two left in c0, and the new one
        Assert.NotEqual(c0, ChunkOf(headers[2]));                         // the new one went elsewhere
        ring.Release(headers.AsSpan(0, n));

        // Everything drained: c0 and the other are free, and the LAST freed comes back first.
        for (int round = 0; round < 1_000; round++)
        {
            Enqueue(ring, 10 + round);
            ring.EndBatch();
            Assert.Equal(1, ring.TryDequeueMany(headers, apart));
            ring.Release(headers.AsSpan(0, 1));
        }
        _out.WriteLine($"1 000 rounds of a drainer keeping up: arena reached {ring.ArenaHighWaterBytes:N0} B");
        Assert.True(ring.ArenaHighWaterBytes <= 2 * SpanRingBuffer.ChunkBytes,
            $"a drainer that keeps up walked the arena to {ring.ArenaHighWaterBytes:N0} B");
    }

    /// <summary>
    /// DISPOSE DOES NOT FREE THE ARENA UNDER A PRODUCER. A request thread inside its batch is parked;
    /// the ring is disposed on another thread; the memory must still be there while the producer is
    /// inside, and freed once it ends its batch.
    /// </summary>
    [Fact]
    public async Task Dispose_frees_the_arena_only_after_the_last_open_batch_ends()
    {
        var ring = new SpanRingBuffer(capacity: 16, maxBytes: 1024 * 1024) { _producerWaitBudget = HangGuard };
        var inside  = new TaskCompletionSource();
        var endIt   = new TaskCompletionSource();
        using var _ = Seam.ReleasedOnExit(endIt);

        var producer = Task.Run(() =>
        {
            Enqueue(ring, 0);                                             // the batch is open
            inside.SetResult();
            endIt.Task.GetAwaiter().GetResult();
            ring.EndBatch();
        });
        await inside.Task.WaitAsync(HangGuard);

        // The seam fires from INSIDE the wait, so a teardown that does not wait never reaches it:
        // the disposer then finishes first, and that is the failure — no clock decides it.
        var waiting = new TaskCompletionSource();
        ring._onWaitingForProducersForTest = () => waiting.TrySetResult();
        var disposer = Task.Run(ring.Dispose);
        var first    = await Task.WhenAny(waiting.Task, disposer).WaitAsync(HangGuard);

        Assert.Same(waiting.Task, first);
        Assert.False(ring.FreedForTest, "the arena was freed with a producer still inside its batch");
        Assert.False(disposer.IsCompleted, "Dispose returned with a producer still inside its batch");

        endIt.SetResult();
        await producer.WaitAsync(HangGuard);
        await disposer.WaitAsync(HangGuard);
        Assert.True(ring.FreedForTest);
    }

    // ── the sink ────────────────────────────────────────────────────────────

    /// <summary>
    /// A RAW BATCH LANDS AS A PREFIX, exactly as an item batch always has: once one span is refused,
    /// every later span of the batch is refused too — even one that would have fit — and the batch
    /// is one refused request, reported at its end.
    /// </summary>
    [Fact]
    public void The_sink_takes_a_batch_as_a_prefix_and_reports_it_once()
    {
        using var ring = new SpanRingBuffer(capacity: 64, maxBytes: 30_000);
        var sink = new SpanIngestionEndpoint(ring, NullLogger<SpanIngestionEndpoint>.Instance);

        var big   = Filled(10_000);
        var small = Filled(10);
        int taken = 0;
        for (int i = 0; i < 5; i++) if (Raw(sink, i, big)) taken++;      // 2 fit, the 3rd is refused
        bool smallAfter = Raw(sink, 9, small);                           // would fit — refused all the same
        sink.EndBatch();

        Assert.Equal(2, taken);
        Assert.False(smallAfter);
        Assert.Equal(1, sink.RefusedRequests);
        Assert.Equal(4, sink.RefusedSpans);

        // A new batch starts clean.
        Assert.True(Raw(sink, 10, small));
        sink.EndBatch();
        Assert.Equal(1, sink.RefusedRequests);
    }

    // ── the raw path into the engine ────────────────────────────────────────

    /// <summary>
    /// THROUGH THE RING, THE DRAINER AND THE ENGINE, A SPAN ARRIVES AS IT WAS SENT: the tier holds its
    /// name, service and attribute bytes, the log holds the same, and the names are one shared string
    /// per distinct value — interned from UTF-8 on the drainer, never built per span.
    /// </summary>
    [Fact]
    public void Spans_through_the_ring_reach_the_log_and_the_tier_as_they_arrived()
    {
        var pools = new SpanStringPools();
        using var ring   = new SpanRingBuffer(capacity: 256, maxBytes: 4 * 1024 * 1024, pools);
        using var engine = new TraceStorageEngine(Dir("raw"), NullLogger<TraceStorageEngine>.Instance,
                                                  null, pools);
        var sink    = new SpanIngestionEndpoint(ring, NullLogger<SpanIngestionEndpoint>.Instance);
        var drainer = new SpanDrainer(ring, engine, NullLogger<SpanDrainer>.Instance, startLoop: false);

        byte[] svc = Encoding.UTF8.GetBytes("Wallet.API");
        int svcIdx = sink.InternService(svc);
        for (int i = 0; i < 200; i++)
        {
            var name = Encoding.UTF8.GetBytes(i % 2 == 0 ? "GET /orders/{id}" : "SELECT orders");
            Assert.True(sink.TryIngestRaw(new TraceId(7, (ulong)(i / 10 + 1)), new SpanId((ulong)(i + 1)), default,
                _baseNano + i, 1_000, name, svcIdx, svc, SpanKind.Server, SpanStatusCode.Ok, 200,
                Blob($"/orders/{i}", "GET"), 0, []));
        }
        sink.EndBatch();

        while (drainer.DrainOnce(out _) > 0) { }

        var hot = engine.HotSpansForTest;
        var wal = SpanLogFiles.Read(Dir("raw"));
        Assert.Equal(200, hot.Count);
        Assert.Equal(200, wal.Count);
        for (int i = 0; i < 200; i++)
        {
            string name = i % 2 == 0 ? "GET /orders/{id}" : "SELECT orders";
            Assert.Equal(name, hot[i].Name);
            Assert.Equal("Wallet.API", hot[i].ServiceName);
            Assert.True(Blob($"/orders/{i}", "GET").AsSpan().SequenceEqual(hot[i].AttributesBytes.Span));
            Assert.Equal((short)200, hot[i].HttpStatusCode);

            Assert.Equal(name, wal[i].Name);
            Assert.Equal("Wallet.API", wal[i].ServiceName);
            Assert.True(Blob($"/orders/{i}", "GET").AsSpan().SequenceEqual(wal[i].AttributesBytes));
        }
        Assert.Same(hot[0].Name, hot[2].Name);
        Assert.Same(hot[0].ServiceName, hot[199].ServiceName);
        Assert.Equal(0, ring.BytesInFlight);
    }

    /// <summary>
    /// How much of a span's map is its sender's a decoder says once, at the receiver. The file it ends in has to know it, or it keeps the sender's
    /// pairs again with every span: so it goes through the ring, into memory, and through the log and a start after a kill.
    /// </summary>
    [Fact]
    public void How_long_the_resource_is_goes_from_the_receiver_to_the_file()
    {
        var pools = new SpanStringPools();
        using var ring   = new SpanRingBuffer(capacity: 256, maxBytes: 4 * 1024 * 1024, pools);
        using var engine = new TraceStorageEngine(Dir("resource"), NullLogger<TraceStorageEngine>.Instance, null, pools);
        var sink    = new SpanIngestionEndpoint(ring, NullLogger<SpanIngestionEndpoint>.Instance);
        var drainer = new SpanDrainer(ring, engine, NullLogger<SpanDrainer>.Instance, startLoop: false);

        // Two senders by turns, of whose pairs one has twice as many; and one nothing is known of.
        byte[][] senders = [[0xA1, (byte)'h', 0xA1, (byte)'1'], [0xA1, (byte)'h', 0xA1, (byte)'2', 0xA1, (byte)'v', 0xA1, (byte)'3'], []];
        byte[] MapOf(int i) => [(byte)(0x81 + senders[i % 3].Length / 4), .. senders[i % 3], 0xA1, (byte)'k', (byte)(i & 0x7F)];
        for (int i = 0; i < 90; i++)
            Assert.True(sink.TryIngestRaw(new TraceId(9, (ulong)(i + 1)), new SpanId((ulong)(i + 1)), default, _baseNano + i, 1_000, "op"u8,
                                          sink.InternService("s"u8), "s"u8, SpanKind.Server, SpanStatusCode.Unset, 0, MapOf(i), senders[i % 3].Length, []));
        sink.EndBatch();
        while (drainer.DrainOnce(out _) > 0) { }
        AssertKnown(engine.HotSpansForTest, "in memory");

        string killed = Dir("resource-killed");
        SpanLogFiles.Copy(Path.Combine(_root, "resource"), killed);
        using var next = new TraceStorageEngine(killed, NullLogger<TraceStorageEngine>.Instance);
        next.LoadColdSegments();
        AssertKnown(next.HotSpansForTest, "after a kill");
        next.FlushHotTier();
        AssertKnown([.. SpanSegmentTests.SpansOf(Assert.Single(next.ColdSegmentsForTest))], "in the file");

        void AssertKnown(IReadOnlyList<SpanRecord> spans, string where)
        {
            Assert.Equal(90, spans.Count);
            foreach (var span in spans)
            {
                int i = (int)span.SpanId.RawValue - 1;
                Assert.True(span.ResourceBytes == senders[i % 3].Length, $"{where}, span {i}: {span.ResourceBytes} bytes are its sender's, for {senders[i % 3].Length}");
                Assert.Equal(MapOf(i), span.AttributesBytes.ToArray());
            }
        }
    }

    /// <summary>
    /// A SATURATED POOL ON THE RAW PATH NEVER DROPS A SPAN. Pools of two names and one service, fifty
    /// distinct names and five services through the ring: every span is in the tier under its own name
    /// and service — the service index a full pool could not give (-1) and the name it could not pool
    /// both fall back to the bytes the span carried.
    /// </summary>
    [Fact]
    public void A_saturated_pool_on_the_raw_path_keeps_every_span_under_its_own_name()
    {
        var pools = new SpanStringPools(maxNames: 2, maxServices: 1);
        using var ring   = new SpanRingBuffer(capacity: 256, maxBytes: 4 * 1024 * 1024, pools);
        using var engine = new TraceStorageEngine(Dir("rawsat"), NullLogger<TraceStorageEngine>.Instance,
                                                  null, pools);
        var sink    = new SpanIngestionEndpoint(ring, NullLogger<SpanIngestionEndpoint>.Instance);
        var drainer = new SpanDrainer(ring, engine, NullLogger<SpanDrainer>.Instance, startLoop: false);

        for (int i = 0; i < 100; i++)
        {
            byte[] svc = Encoding.UTF8.GetBytes($"svc-{i % 5}");
            Assert.True(sink.TryIngestRaw(new TraceId(9, (ulong)(i + 1)), new SpanId((ulong)(i + 1)), default,
                _baseNano + i, 1_000, Encoding.UTF8.GetBytes($"GET /api/user/{i % 50}"),
                sink.InternService(svc), svc, SpanKind.Server, SpanStatusCode.Unset, 0, [], 0, []));
        }
        sink.EndBatch();
        while (drainer.DrainOnce(out _) > 0) { }

        var hot = engine.HotSpansForTest;
        Assert.Equal(100, hot.Count);
        for (int i = 0; i < 100; i++)
        {
            Assert.Equal($"GET /api/user/{i % 50}", hot[i].Name);
            Assert.Equal($"svc-{i % 5}", hot[i].ServiceName);
        }
        Assert.True(pools.UnpooledNames > 0 && pools.UnpooledServices > 0, "the pools never saturated — the fact tests nothing");
    }

    /// <summary>
    /// THE ARENA'S LIFETIME IS NOT THE TIER'S, AND NO LOCK-FREE READER CAN TELL. The trace list's pass
    /// walks the unflushed records it captured AFTER letting go of the read lock (5de1c8f) and reads
    /// each root span's attribute bytes as it goes (the row's HTTP method and path). Park that pass
    /// mid-walk; then push a second wave of spans through the ring — the drainer releases the first
    /// wave's chunks and the second wave is written INTO THEM, byte offset for byte offset (asserted);
    /// then release the pass. Every row must still carry the first wave's method and path.
    ///
    /// <para>It holds because nothing the tier keeps points into the arena: the drainer copies each
    /// blob out (<see cref="SpanRows.Add"/>) and interns each name and service, all before it
    /// releases the run. A record that kept a VIEW of the arena would read the second wave here.</para>
    /// </summary>
    [Fact]
    public async Task A_lock_free_pass_parked_mid_walk_reads_intact_records_while_the_arena_is_reused()
    {
        const int Traces = 100;
        var pools = new SpanStringPools();
        using var ring   = new SpanRingBuffer(capacity: 1_024, maxBytes: 4 * 1024 * 1024, pools);
        using var engine = new TraceStorageEngine(Dir("arena"), NullLogger<TraceStorageEngine>.Instance,
                                                  null, pools);
        var sink = new SpanIngestionEndpoint(ring, NullLogger<SpanIngestionEndpoint>.Instance);

        // Wave A: a root per trace carrying (GET, /a/NNNN), and a child.
        var aOffsets = new List<int>();
        Wave(sink, ring, engine, first: 0, method: "GET", pathPrefix: "/a/", aOffsets);

        var parked  = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        using var _ = Seam.ReleasedOnExit(release);
        engine._aggregatePassForTest = name =>
        {
            if (name != nameof(TraceStorageEngine.GetTraceListAsync)) return;
            parked.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        };
        var page = Task.Run(() => engine.GetTraceListAsync(Base.AddMinutes(-1), Base.AddDays(1),
                                                           null, null, null, null, null, Traces * 2));
        await parked.Task.WaitAsync(HangGuard);
        engine._aggregatePassForTest = null;

        // Wave B, while the pass is parked: same shapes, other bytes (PUT, /b/NNNN) — into the chunks
        // wave A just gave back.
        var bOffsets = new List<int>();
        Wave(sink, ring, engine, first: 10_000, method: "PUT", pathPrefix: "/b/", bOffsets);
        Assert.True(aOffsets.Intersect(bOffsets).Count() >= aOffsets.Count / 2,
            "wave B did not land on wave A's arena offsets — the fact would prove nothing");

        release.SetResult();
        var rows = (await page.WaitAsync(HangGuard)).Rows;

        _out.WriteLine($"{rows.Count} rows; wave B reused {aOffsets.Intersect(bOffsets).Count()} of wave A's "
                     + $"{aOffsets.Count} arena offsets while the pass was parked");
        Assert.Equal(Traces, rows.Count);
        foreach (var r in rows)
        {
            Assert.Equal("GET", r.HttpMethod);
            Assert.StartsWith("/a/", r.HttpPath);
        }
    }

    /// <summary>One wave of <see cref="Traces"/> two-span traces through sink, ring and engine, recording the arena offset of every span.</summary>
    private void Wave(SpanIngestionEndpoint sink, SpanRingBuffer ring, TraceStorageEngine engine,
                      int first, string method, string pathPrefix, List<int> offsets)
    {
        byte[] svc = Encoding.UTF8.GetBytes("gateway");
        int idx = sink.InternService(svc);
        for (int t = 0; t < 100; t++)
        {
            var trace = new TraceId(0xA7E4, (ulong)(first + t + 1));
            var root  = new SpanId((ulong)(first + 2 * t + 1));
            Assert.True(sink.TryIngestRaw(trace, root, default, _baseNano + (first + t) * 1_000_000L, 5_000_000,
                "GET /x"u8, idx, svc, SpanKind.Server, SpanStatusCode.Unset, 200, Blob($"{pathPrefix}{t:D4}", method), 0, []));
            Assert.True(sink.TryIngestRaw(trace, new SpanId((ulong)(first + 2 * t + 2)), root, _baseNano + (first + t) * 1_000_000L + 1,
                1_000_000, "SELECT"u8, idx, svc, SpanKind.Client, SpanStatusCode.Unset, 0, Blob($"{pathPrefix}{t:D4}", method), 0, []));
        }
        sink.EndBatch();

        // What the drainer does, with the offsets written down on the way.
        var headers = new SpanHeader[512];
        var apart   = new byte[]?[512];
        var cache   = new ServiceIndexCache();
        int n;
        while ((n = ring.TryDequeueMany(headers, apart)) > 0)
        {
            for (int i = 0; i < n; i++) offsets.Add(headers[i].PayloadArenaOffset);
            var batch = ring.Drained(headers.AsSpan(0, n), apart.AsSpan(0, n), cache);
            Assert.Equal(n, engine.WriteRaw(ref batch));
            ring.Release(headers.AsSpan(0, n));
        }
    }

    // ── fixtures ────────────────────────────────────────────────────────────

    /// <summary>
    /// #138: the receivers answer 503/UNAVAILABLE — which exporters retry — for a batch refused whole,
    /// but only for want of ROOM. A span heavier than the whole ring is refused for bytes exactly like a
    /// span that found the budget spent by others, and only the ring can tell them apart: no retry fits
    /// the first, while the drainer frees room for the second. The endpoint carries the answer to the
    /// parsers as <see cref="ISpanSink.RefusedForRoom"/>.
    /// </summary>
    [Fact]
    public void A_refusal_says_whether_a_retry_could_fit_the_span()
    {
        using var ring = new SpanRingBuffer(capacity: 16, maxBytes: 64 * 1024);
        var sink = new SpanIngestionEndpoint(ring, NullLogger<SpanIngestionEndpoint>.Instance);

        // Heavier than the ring on its own: refused for bytes, and no retry fits it.
        Assert.False(Raw(sink, 0, Filled(100_000)));
        Assert.False(ring.LastRefusalWasForRoom);
        Assert.False(sink.RefusedForRoom);
        Assert.Equal(1, ring.RefusedForBytes);
        sink.EndBatch();

        // The budget spent by spans that fit: refused for bytes too, but a retry finds it freer.
        int filled = 0;
        while (Raw(sink, 100 + filled, Filled(16 * 1024)))
            Assert.True(++filled < 16, "the budget never ran out");
        Assert.InRange(filled, 1, 15);
        Assert.True(ring.LastRefusalWasForRoom);
        Assert.True(sink.RefusedForRoom);
        Assert.Equal(2, ring.RefusedForBytes);
        sink.EndBatch();
    }

    /// <summary>
    /// While the store takes nothing the ring takes nothing either, however much room it has: a batch that begins then is refused from its first
    /// span to its last, and its sender told that a retry could fit. One that had begun goes on to its end: the rest of a batch
    /// that is taken in part is rejected for good.
    /// </summary>
    [Fact]
    public void A_ring_that_is_held_up_turns_whole_batches_away_and_none_in_the_middle()
    {
        using var ring = new SpanRingBuffer(capacity: 64, maxBytes: 64 * 1024);
        var sink = new SpanIngestionEndpoint(ring, NullLogger<SpanIngestionEndpoint>.Instance);

        Assert.True(Raw(sink, 0, Filled(10)));
        ring.IsHeldUp = true;
        Assert.True(Raw(sink, 1, Filled(10)));
        sink.EndBatch();
        Assert.Equal(2, ring.ApproximateCount);

        Assert.False(Raw(sink, 2, Filled(10)));
        Assert.True(sink.RefusedForRoom);
        sink.EndBatch();
        Assert.Equal(1, ring.RefusedHeldUp);

        // To its last span, though the store takes spans again meanwhile.
        var span = new SpanHeader { TraceId = new TraceId(1, 1), SpanId = new SpanId(1), StartTimeUnixNano = 1 };
        Assert.False(ring.TryEnqueueRaw(in span, "n"u8, -1, "s"u8, [], []));
        ring.IsHeldUp = false;
        Assert.False(ring.TryEnqueueRaw(in span, "n"u8, -1, "s"u8, [], []));
        Assert.True(ring.LastRefusalWasForRoom);
        ring.EndBatch();
        Assert.True(ring.TryEnqueueRaw(in span, "n"u8, -1, "s"u8, [], []));
        ring.EndBatch();
        Assert.Equal(3, ring.ApproximateCount);
        Assert.Equal(3, ring.RefusedHeldUp);

        // One that would never fit is told that, held up or not: nobody is to send it again and again.
        ring.IsHeldUp = true;
        Assert.False(Raw(sink, 3, Filled(100_000)));
        Assert.False(sink.RefusedForRoom);
        sink.EndBatch();
        Assert.Equal((4L, 0L, 0L, 0L), (ring.RefusedHeldUp, ring.RefusedForBytes, ring.RefusedNoSlot, ring.RefusedNoArena));
        Assert.Equal(3, ring.ApproximateCount);
    }

    private const int Traces = 100;

    private static int ChunkOf(in SpanHeader h) => h.PayloadArenaOffset / SpanRingBuffer.ChunkBytes;

    private static SpanHeader Peek(SpanRingBuffer ring, SpanHeader[] headers, byte[]?[] apart, int take)
    {
        int n = ring.TryDequeueMany(headers.AsSpan(0, take), apart.AsSpan(0, take));
        Assert.Equal(take, n);
        var first = headers[0];
        ring.Release(headers.AsSpan(0, n));
        return first;
    }

    private SpanHeader Fields(int i) => new()
    {
        TraceId           = new TraceId(0x5EED, (ulong)(i + 1)),
        SpanId            = new SpanId((ulong)(i + 1)),
        StartTimeUnixNano = _baseNano + i,
        DurationNanos     = 1_000,
        Kind              = SpanKind.Server,
    };

    private void Enqueue(SpanRingBuffer ring, int i)
    {
        var h = Fields(i);
        Assert.True(ring.TryEnqueueRaw(in h, "op"u8, -1, "svc"u8, Blob($"/r/{i}", "GET"), []));
    }

    private bool Raw(SpanIngestionEndpoint sink, int i, byte[] attrs) =>
        sink.TryIngestRaw(new TraceId(3, (ulong)(i + 1)), new SpanId((ulong)(i + 1)), default,
                          _baseNano + i, 1, "op"u8, -1, "svc"u8, SpanKind.Server, SpanStatusCode.Unset, 0, attrs, 0, []);

    private static byte[] Filled(int n)
    {
        var a = new byte[n];
        for (int i = 0; i < n; i++) a[i] = (byte)(i * 31 + 7);
        return a;
    }

    /// <summary>A root span's HTTP attributes as the OTLP mapper would write them.</summary>
    private static byte[] Blob(string path, string method)
    {
        var buf = new System.Buffers.ArrayBufferWriter<byte>(64);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(2);
        w.Write("http.request.method"); w.Write(method);
        w.Write("url.path");            w.Write(path);
        w.Flush();
        return buf.WrittenMemory.ToArray();
    }
}
