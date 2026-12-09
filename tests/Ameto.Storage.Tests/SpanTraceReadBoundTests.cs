using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using K4os.Compression.LZ4;
using MessagePack;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// ONE cold segment holding two traces worth naming, in a geometry that is fixed every run.
///
/// <para>The span shape is <see cref="ColdSpanSegmentFixture.SqlClientAttributes"/> — the same
/// eight-attribute SqlClient span the search bound is measured on — because a record's WEIGHT is
/// the entire subject here: a fixture that writes attribute-less spans defends a shape twenty
/// times lighter than the one that killed the server.</para>
///
/// <list type="bullet">
///   <item><see cref="Wide"/> owns the FIRST span of every block, so a read of it decodes every
///   block in the file and a test can sample the live set between them;</item>
///   <item><see cref="Needle"/> owns exactly ONE span, and it is the LAST span of the file — the
///   worst case for a reader that resolves offsets by walking, and the shape the finding was
///   measured on.</item>
/// </list>
/// Every other span is a trace of its own, so nothing else shares an id by accident.
///
/// <para>ITS SIZE, AND THE NUMBER IT IS NOT. The headline figure the finding was reported in —
/// 159.42 MB allocated to open a one-span trace — was measured on a 100 000-span segment. This
/// fixture is HALF that, and deliberately: 50 000 is exactly <c>HotFlushThreshold</c>, the size of
/// an ordinary flushed segment, so it is the file a user meets rather than a worst case chosen to
/// make a number look bad (a compacted segment reaches <c>MaxSpansPerPass</c> = 200 000, four
/// times this again). Every assertion below is therefore a RATIO against this fixture's own
/// measured whole-file cost, printed beside it, and never a comparison with the reported
/// constant — which would be a test of the machine the finding was taken on.</para>
/// </summary>
public sealed class TraceLookupSegmentFixture : IDisposable
{
    /// <summary>Exactly <c>HotFlushThreshold</c>: the size of an ordinary flushed segment, and
    /// half the 100 000 the reported 159.42 MB was measured on — see the class remarks.</summary>
    public const int Spans     = 50_000;
    /// <summary><c>SpanWriter.BlockSize</c>. The unit a trace read is allowed to hold.</summary>
    public const int BlockSize = 4096;

    public static int Blocks => (Spans + BlockSize - 1) / BlockSize;   // 13

    public static readonly TraceId Wide   = new(0x0A11CE_0000_0000_01UL, 0x1);
    public static readonly TraceId Needle = new(0x0A11CE_0000_0000_01UL, 0x2);

    /// <summary>The one span <see cref="Needle"/> owns — the last of the file.</summary>
    public const int NeedleOffset = Spans - 1;

    public static readonly DateTimeOffset Base = new(2026, 8, 2, 9, 0, 0, TimeSpan.Zero);

    public static long StartNano(int i) => Base.ToUnixTimeMilliseconds() * 1_000_000L + i * 1_000_000L;

    /// <summary>Which trace span <paramref name="i"/> belongs to.</summary>
    public static TraceId TraceOf(int i) =>
        i % BlockSize == 0 ? Wide
      : i == NeedleOffset  ? Needle
      : new TraceId(0xB0B_0000_0000_0000UL, (ulong)(i + 1));

    /// <summary>The global span offsets <see cref="Wide"/> occupies — one per block.</summary>
    public static int[] WideOffsets =>
        [.. Enumerable.Range(0, Blocks).Select(b => b * BlockSize)];

    public string Dir         { get; }
    public string SegmentPath { get; }

    public TraceLookupSegmentFixture()
    {
        Dir = Path.Combine(Path.GetTempPath(), "ameto-trcread-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Dir);

        var corpus = new List<SpanRecord>(Spans);
        for (int i = 0; i < Spans; i++)
            corpus.Add(new SpanRecord
            {
                TraceId           = TraceOf(i),
                SpanId            = new SpanId((ulong)(i + 1)),
                // Every span but the block-leading ones has a parent, so the v3 encoder writes
                // both branches of the parent field and the skip has to step over both.
                ParentSpanId      = i % BlockSize == 0 ? default : new SpanId((ulong)i),
                StartTimeUnixNano = StartNano(i),
                DurationNanos     = 1_000_000L * (1 + i % 2000),
                Name              = "SELECT payments",
                ServiceName       = "billing",
                Kind              = SpanKind.Client,
                Status            = SpanStatusCode.Unset,
                HttpStatusCode    = 0,
                Attributes        = ColdSpanSegmentFixture.SqlClientAttributes(i),
            });

        SegmentPath = SpanWriter.Write(Dir, corpus).FilePath;

        corpus.Clear();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    public void Dispose()
    {
        try { Directory.Delete(Dir, true); } catch { }
    }
}

/// <summary>
/// Opening ONE TRACE must cost the trace, not the segment it lives in.
///
/// <para>The span search was bounded first (see <c>SpanSearchBoundTests</c>) and the trace-detail
/// path was left holding exactly the fault that had just been removed from it: the trace index
/// stores GLOBAL SPAN OFFSETS, and the reader honoured them by materialising every span of the
/// file into a <c>List</c> so it could index into it. <c>GET /api/traces/{id}</c> and
/// <c>/flamegraph</c> therefore did on one click what the search had stopped doing on one
/// query — the stream returned the row and opening the row killed the box.</para>
///
/// <para>WHY THE FIX IS NOT A SEEK, and what these tests are really pinning. Offsets are indices
/// into the span SEQUENCE, and a v3 block's timestamps are a delta chain off the block's first
/// span — so the spans before a wanted one, inside its block, still have to be walked or every
/// start time after them is wrong. They are walked without being BUILT. That is the whole trick,
/// and it has two ways to go wrong that a memory test alone would never see: the Δts chain
/// silently drifting (covered by asserting exact start times against the whole-file reader), and
/// the block-geometry shortcut resolving an offset to another trace's span (covered by files
/// written to a geometry the shortcut does not expect).</para>
///
/// <para>WHERE THE MEASUREMENTS ARE TAKEN. A trace read hands back nothing until its walk is
/// over, so sampling "at the first yielded span" would sample after the peak — the mistake an
/// earlier round of the search tests made and measured 0.08 MB against a reader that materialises
/// whole files. <c>SpanReader._afterTraceBlockForTest</c> fires once per DECODED block, which is
/// inside the walk, and a reader that materialises the file never reaches it at all — so the
/// sample count is itself the assertion that the streamed path ran.</para>
/// </summary>
public sealed class SpanTraceReadBoundTests : IClassFixture<TraceLookupSegmentFixture>
{
    private readonly TraceLookupSegmentFixture _fx;
    private readonly ITestOutputHelper         _out;

    public SpanTraceReadBoundTests(TraceLookupSegmentFixture fx, ITestOutputHelper output)
    {
        _fx  = fx;
        _out = output;
    }

    private async Task<List<SpanRecord>> ReadTrace(TraceId id, string? path = null)
    {
        var got = new List<SpanRecord>();
        await foreach (var s in SpanReader.ReadTraceAsync(path ?? _fx.SegmentPath, id, CancellationToken.None))
            got.Add(s);
        return got;
    }

    // ── The bound ─────────────────────────────────────────────────────────────

    /// <summary>Whether this assembly was built unoptimised — the only configuration in which a
    /// live-bytes probe measures what it claims to.</summary>
    private static bool IsDebugBuild()
    {
        var attrs = typeof(SpanTraceReadBoundTests).Assembly
            .GetCustomAttributes(typeof(System.Diagnostics.DebuggableAttribute), false);
        return attrs.Length > 0
            && ((System.Diagnostics.DebuggableAttribute)attrs[0]).IsJITOptimizerDisabled;
    }

    // SKIPPED BY THE FRAMEWORK, NOT BY RETURNING — issue #67. This stood down under Release with a
    // bare `return`, which xUnit reports as PASSED: the probe claimed a healthy number without
    // taking a single measurement, and it was absent from the runner's `Skipped:` tally, which is
    // the one thing the skip-guard in .github/workflows/tests.yml reads. That guard was written
    // for this very test and its own comment says a self-skip by early return "is invisible here".
    //
    // A `Skip=` on the attribute is the form the guard can see. Dynamic skip is not available: this
    // project is on xunit 2.9.3, and xUnit's own documentation on SkipException.ForSkip says it
    // "only works in v3 and later of xUnit.net, as it requires runtime infrastructure changes".
    // The condition is a build configuration, known at compile time, so it does not need to be.
    //
    // CI builds Debug and so RUNS this — the guard's "zero skips under Debug" expectation is
    // unaffected, which is the point of keying on the compilation rather than on a runtime probe.
#if DEBUG
    [Fact]
#else
    [Fact(Skip = "A live-bytes probe is only sound in an unoptimised build — see IsDebugBuild.")]
#endif
    public Task The_peak_of_a_trace_read_is_one_block_not_the_segment()
        => PeakOfATraceRead(LiveBytesHoldingTheWholeFile, LiveBytesHoldingOneBlock);

    /// <summary>
    /// The fact above, its two yardsticks passed in so that a test can script them without
    /// shrinking a heap (#190 round 2, item 7).
    /// </summary>
    private async Task PeakOfATraceRead(Func<long> wholeFileProbe, Func<long> oneBlockProbe)
    {
        // THIS PROBE ONLY WORKS UNOPTIMISED, so it says so rather than reporting a healthy number
        // over defective code. Measured against the round-three mutation: Debug caught it 5 runs of
        // 5; Release caught 2 of 8, at 1.45-2.21 MB against a 3.3 MB budget. The cause is not the
        // seam's placement but LIVENESS — the decoded list is dead after its last use, an optimising
        // JIT stops reporting it as a root, and the forced collection inside the probe then reclaims
        // the very allocation the probe exists to see. Debug and tier-0 keep every local alive for
        // the whole frame; the bimodality within Release is tiering, since the walk decodes thirteen
        // blocks per read and sits on the promotion boundary.
        //
        // dotnet test builds Debug, so this runs by default and in CI. Under Release the attribute
        // above skips it through the framework, because a green result there would mean nothing.
        //
        // ASSERTED RATHER THAN RETURNED FROM. The attribute keys on the DEBUG symbol while the
        // probe's soundness depends on <Optimize>; they agree in every configuration this repo
        // ships, and if they ever stop agreeing this must be a loud failure and not a quiet pass —
        // the whole defect this test was carrying was a green report from a measurement that never
        // ran.
        Assert.True(IsDebugBuild(),
            "DEBUG is defined but the JIT optimiser is enabled — the live-bytes probe below cannot "
          + "measure what it claims to in this configuration, so a green result would be false");
        // Warm-up: JIT, and the ArrayPool block buffers, which are rented on the first decode and
        // stay in the pool afterwards — an unwarmed first pass reports the pool's growth as the
        // reader's live set.
        Assert.Equal(TraceLookupSegmentFixture.Blocks,
                     (await ReadTrace(TraceLookupSegmentFixture.Wide)).Count);
        Assert.Single(await ReadTrace(TraceLookupSegmentFixture.Needle));

        // THE YARDSTICK, IN THE DEFECT'S OWN FORM (#89). The defect this guards against is a walk
        // that materialises a block's spans and selects from them, so "one block" is measured as
        // exactly that: one block's spans, decoded by the reader, held in a list. It used to be the
        // whole file's cost divided down (per span x BlockSize) — a number that was right for the
        // record shape it was tuned on and stopped being right when the shape changed.
        //
        // TAKEN AGAIN WHEN IT IS NO SIZE (#190 round 2, item 7). A yardstick is the live heap held
        // over a baseline, and the heap can shrink under the probe by more than it holds: memory
        // released elsewhere in this process while it measures — ArrayPool.Shared trimming its
        // buffers after a full collection, as it does under memory pressure, or work an earlier
        // test left running. CI's Windows runner read one block as about -13.8 MB that way, and the
        // floors below, held to a quarter of it, failed as a pool that had moved. A reading of zero
        // or less is no measurement, so it is taken once more; a second is INCONCLUSIVE in words
        // about the yardstick (Yardstick) — never a verdict on the reader, and never about a floor.
        long materialised = Yardstick("the whole file", wholeFileProbe, _out.WriteLine);
        long oneBlock     = Yardstick("one block", oneBlockProbe, _out.WriteLine);

        // THE FLOOR, MEASURED, NOT ASSUMED (#89). Every trace read goes through pooled buffers — the
        // trace index's two (2 MB and 512 KB buckets for this file) and the block's — and whether
        // they count against the baseline depends on the POOL, not on the reader. Measured on the box
        // #89 was reported from, at 86 % memory load: the one-span read leaves 2.52 MB live when it
        // has finished, those buffers back in ArrayPool.Shared, and one more full collection takes it
        // to zero — so the collection before each baseline empties the pool and every read rents
        // afresh. A machine with memory to spare keeps them pooled and they fall inside the baseline
        // instead: the likeliest reason this fact was red there and green in CI with the same tree.
        // The needle read goes through the same buffers and holds one span: its peak is that floor,
        // in this process, in this pool state.
        //
        // MEASURED ON BOTH SIDES OF THE WIDE READ, because that state can change under it: a machine
        // near the pressure line (the #89 box runs at 86 % load) can cross it between the needle read
        // and the wide one, and the buffers — about a block's worth — then count in one reading and not
        // in the other, moving peak - floor by a block either way: a false red, or a false green over
        // the very defect below. Two floors a quarter block apart or less mean the state held, and the
        // lower is subtracted (the stricter). Otherwise the whole measurement is taken once more, and a
        // second disagreement is reported as INCONCLUSIVE — a failure that says it is about the pool,
        // never a verdict on the reader either way.
        long floor = 0, floorAfter = 0, peak = 0;
        int  floorSamples = 0, samples = 0;
        bool settled = false;
        for (int attempt = 1; attempt <= 2 && !settled; attempt++)
        {
            (floor, floorSamples) = await PeakOfTraceRead(TraceLookupSegmentFixture.Needle);
            (peak,  samples)      = await PeakOfTraceRead(TraceLookupSegmentFixture.Wide);
            (floorAfter, _)       = await PeakOfTraceRead(TraceLookupSegmentFixture.Needle);
            settled = Math.Abs(floorAfter - floor) <= oneBlock / 4;
            _out.WriteLine($"attempt {attempt}: floor {floor / 1048576.0:N2} MB before the wide read, "
                         + $"{floorAfter / 1048576.0:N2} MB after{(settled ? "" : " — the pool's state moved")}");
        }
        Assert.True(settled,
            $"INCONCLUSIVE — not a verdict on the trace reader: twice, the one-span read's floor moved from "
          + $"{floor / 1048576.0:N2} MB to {floorAfter / 1048576.0:N2} MB across the wide read, more than a "
          + $"quarter block ({oneBlock / 4 / 1048576.0:N2} MB). The pooled buffers every read goes through counted "
          + "in one reading and not the other (memory pressure crossing ArrayPool's trim line), so the wide "
          + "read's peak above the floor could be off by a block either way. Re-run on a machine that is not "
          + "at the edge of its memory.");
        floor = Math.Min(floor, floorAfter);

        _out.WriteLine($"segment       = {TraceLookupSegmentFixture.Spans:N0} spans, "
                     + $"{TraceLookupSegmentFixture.Blocks} blocks, "
                     + $"{new FileInfo(_fx.SegmentPath).Length / 1048576.0:N1} MB on disk");
        _out.WriteLine($"one block     = {oneBlock / 1048576.0,8:N2} MB   <- {TraceLookupSegmentFixture.BlockSize:N0} decoded spans held, "
                     + $"{oneBlock / TraceLookupSegmentFixture.BlockSize:N0} B each");
        _out.WriteLine($"whole file    = {materialised / 1048576.0,8:N2} MB   <- peak of the materialising reader");
        _out.WriteLine($"floor         = {floor / 1048576.0,8:N2} MB   <- peak of the one-span read, over {floorSamples} decoded block(s)");
        _out.WriteLine($"trace read    = {peak / 1048576.0,8:N2} MB   <- peak of the wide read, over {samples} decoded block(s)");
        _out.WriteLine($"above floor   = {(peak - floor) / 1048576.0,8:N2} MB = {(double)(peak - floor) / oneBlock:N2} blocks");

        // A reader that materialises the file never enters the block walk, so it would sail
        // through every threshold below on a peak of zero. The sample count is what stops that.
        Assert.True(samples >= TraceLookupSegmentFixture.Blocks,
            $"the walk decoded {samples} block(s) for a trace with one span in each of "
          + $"{TraceLookupSegmentFixture.Blocks} — the trace read is not walking blocks at all");
        Assert.True(floorSamples >= 1, "the one-span read decoded no block at all");

        // The floor read must not be able to hide the defect it is subtracted from: under it, the
        // needle read materialises ITS block too — the file's last, which holds only the remainder.
        int lastBlockSpans = TraceLookupSegmentFixture.Spans % TraceLookupSegmentFixture.BlockSize;   // not const: a guard, not a proof
        Assert.True(lastBlockSpans is > 0 and <= TraceLookupSegmentFixture.BlockSize / 4,
            $"the needle's block holds {lastBlockSpans} spans: the floor read would carry most of the defect it measures against");

        // THE SHAPE ASSERTION, in this fixture's own bytes: what the wide read holds ABOVE the floor
        // stays under half of what one block's decoded spans cost. Measured on that box, Debug, 10
        // runs each pinned to two cores, after WP2 (#84) made a span record an attribute blob rather
        // than a dictionary: one block is 2.38-2.56 MB (608-654 B a span; the whole file 31.6 MB, 663 B
        // a span — the old yardstick divided THAT down, 2.59 MB, against 6.84 MB before WP2); the
        // honest walk peaks at 2.69 MB over a 2.58 MB floor, 0.05-0.06 blocks above it; the defect —
        // the walk materialising each block and selecting from it — peaks at 5.06-5.20 MB over a
        // 3.07-3.16 MB floor (the needle's own block is 848 spans, a fifth of one), 0.83-0.86 blocks
        // above it. On the same box at 74 % load the pool kept its buffers: a 0.06 MB floor, the honest
        // walk 0.00 blocks above it, the defect 0.80 (a 0.55 MB floor). Half a block sits between the
        // two with room on both sides in both states, and the floor makes
        // the pool's state cancel out of the comparison instead of deciding it.
        Assert.True(peak - floor < oneBlock / 2,
            $"the wide trace read held {(peak - floor) / 1048576.0:N2} MB above the one-span read's "
          + $"{floor / 1048576.0:N2} MB = {(double)(peak - floor) / oneBlock:N2} blocks of decoded spans "
          + $"({oneBlock / 1048576.0:N2} MB a block) — a trace read is holding a block's worth of decoded "
          + "spans, not just the block");

        Assert.True(peak < materialised / 4,
            $"peak retention was {peak * 100.0 / materialised:N1}% of the whole file");
    }

    /// <summary>
    /// The largest live set the trace walk reaches for <paramref name="id"/>, sampled once per
    /// decoded block through <see cref="SpanReader._afterTraceBlockForTest"/>, against a baseline
    /// taken after a compacting collection — and how many blocks it decoded.
    /// </summary>
    private async Task<(long Peak, int Samples)> PeakOfTraceRead(TraceId id)
    {
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        long baseline = GC.GetTotalMemory(forceFullCollection: true);

        long peak    = 0;
        int  samples = 0;
        SpanReader._afterTraceBlockForTest = () =>
        {
            samples++;
            long live = GC.GetTotalMemory(forceFullCollection: true) - baseline;
            if (live > peak) peak = live;
        };

        List<SpanRecord> spans;
        try     { spans = await ReadTrace(id); }
        finally { SpanReader._afterTraceBlockForTest = null; }

        Assert.Equal(id.Equals(TraceLookupSegmentFixture.Wide) ? TraceLookupSegmentFixture.Blocks : 1, spans.Count);
        return (peak, samples);
    }

    /// <summary>
    /// A yardstick of live bytes, taken again when it is no size (#190 round 2, item 7). A reading
    /// of zero or less says the heap shrank under the probe by more than it held — not what holding
    /// <paramref name="what"/>'s decoded spans costs — so it is measured once more; two in a row
    /// fail as INCONCLUSIVE, in words about the yardstick and not about a floor.
    /// </summary>
    internal static long Yardstick(string what, Func<long> probe, Action<string> log)
    {
        long first = probe();
        if (first > 0) return first;
        log($"{what}: {first / 1048576.0:N2} MB held — no size, the heap shrank under the probe; measured once more");

        long second = probe();
        Assert.True(second > 0,
            $"INCONCLUSIVE — not a verdict on the trace reader: twice, holding {what}'s decoded spans read as "
          + $"{first / 1048576.0:N2} MB and then {second / 1048576.0:N2} MB of live heap, which is no size at all. "
          + "The yardstick this test's bounds are drawn against could not be taken: the heap shrank under the "
          + "probe by more than it held — memory released elsewhere in this process while it measured "
          + "(ArrayPool.Shared trimming its buffers after a full collection, as it does under memory pressure, "
          + "or work an earlier test left running). Re-run on a machine that is not at the edge of its memory.");
        return second;
    }

    // ── The yardsticks, through the seam ──────────────────────────────────────

    [Fact]
    public void A_yardstick_of_no_size_is_measured_once_more_and_twice_is_inconclusive_about_itself()
    {
        // SCRIPTED READINGS, NO MEMORY PRESSURE (#190 round 2, item 7): the rule is pinned without
        // having to shrink a heap under a probe.
        var log = new List<string>();

        // A size is the yardstick at once: one reading, nothing said.
        var readings = new Queue<long>(new long[] { 2_500_000 });
        Assert.Equal(2_500_000, Yardstick("one block", readings.Dequeue, log.Add));
        Assert.Empty(readings);
        Assert.Empty(log);

        // Zero, or less — as CI read it — is measured once more, and the second reading is the yardstick.
        foreach (long none in new long[] { 0, -14_428_160 })
        {
            log.Clear();
            readings = new Queue<long>(new long[] { none, 2_400_000 });
            Assert.Equal(2_400_000, Yardstick("one block", readings.Dequeue, log.Add));
            Assert.Empty(readings);
            Assert.Contains("measured once more", Assert.Single(log));
        }

        // Twice no size: INCONCLUSIVE, about the yardstick and both its readings — not about a floor.
        readings = new Queue<long>(new long[] { -14_428_160, 0 });
        var ex = Assert.Throws<Xunit.Sdk.TrueException>(() => Yardstick("one block", readings.Dequeue, log.Add));
        Assert.StartsWith("INCONCLUSIVE — not a verdict on the trace reader", ex.Message);
        Assert.Contains($"holding one block's decoded spans read as {-14_428_160 / 1048576.0:N2} MB and then "
                      + $"{0 / 1048576.0:N2} MB", ex.Message);
        Assert.Contains("The yardstick", ex.Message);
        Assert.DoesNotContain("floor", ex.Message);
    }

    // The probe's own body runs here, and it asserts an unoptimised build first — so this stands
    // down where the probe does, through the framework.
#if DEBUG
    [Fact]
#else
    [Fact(Skip = "It runs the live-bytes probe's own body, which is only sound in an unoptimised build — see IsDebugBuild.")]
#endif
    public async Task The_peak_probe_takes_both_its_yardsticks_by_that_rule()
    {
        // The probe's own body, its yardsticks scripted (#190 round 2, item 7): each goes through
        // Yardstick, so two readings of no size end it INCONCLUSIVE about that yardstick — before
        // the bounds are drawn against it, and in no words about a floor.
        var whole = await Assert.ThrowsAsync<Xunit.Sdk.TrueException>(
            () => PeakOfATraceRead(Script(0, -1), Script(2_500_000)));
        Assert.Contains("holding the whole file's decoded spans read as", whole.Message);
        Assert.DoesNotContain("floor", whole.Message);

        var block = await Assert.ThrowsAsync<Xunit.Sdk.TrueException>(
            () => PeakOfATraceRead(Script(33_000_000), Script(-14_428_160, -1)));
        Assert.Contains("holding one block's decoded spans read as", block.Message);
        Assert.DoesNotContain("floor", block.Message);

        static Func<long> Script(params long[] readings) => new Queue<long>(readings).Dequeue;
    }

    [Fact]
    public async Task A_one_span_trace_does_not_allocate_the_segment()
    {
        // Allocation counters, not heap sampling: exact, and they see the work a materialising
        // reader does and then drops before any GC could be asked about it. This is the KIND of
        // number the finding was reported in — 159.42 MB to open a one-span trace — but that
        // figure was taken on a 100 000-span segment and this fixture is 50 000, so the assertion
        // is a ratio against the whole-file read measured right here, not against the constant.
        await ReadTrace(TraceLookupSegmentFixture.Needle);        // warm

        long a0 = GC.GetTotalAllocatedBytes(precise: true);
        var  got = await ReadTrace(TraceLookupSegmentFixture.Needle);
        long allocTrace = GC.GetTotalAllocatedBytes(precise: true) - a0;

        long b0 = GC.GetTotalAllocatedBytes(precise: true);
        var  all = SpanReader.ReadAll(_fx.SegmentPath);
        long allocFile = GC.GetTotalAllocatedBytes(precise: true) - b0;
        GC.KeepAlive(all);

        _out.WriteLine($"one-span trace : {allocTrace / 1048576.0,8:N2} MB allocated");
        _out.WriteLine($"whole file     : {allocFile  / 1048576.0,8:N2} MB allocated");
        _out.WriteLine($"                 {100.0 * allocTrace / allocFile:N2} % of reading the file");

        Assert.Single(got);
        Assert.Equal(TraceLookupSegmentFixture.StartNano(TraceLookupSegmentFixture.NeedleOffset),
                     got[0].StartTimeUnixNano);

        // The reader this replaced read the whole file to answer this, so the two numbers were
        // the same number. A tenth is a generous bar for "one block out of thirteen, and the
        // twelve it skipped are not decompressed either".
        Assert.True(allocTrace < allocFile / 10,
            $"opening a ONE-SPAN trace allocated {allocTrace / 1048576.0:N2} MB against the "
          + $"{allocFile / 1048576.0:N2} MB of reading the whole {TraceLookupSegmentFixture.Spans:N0}-span "
          + "segment — the trace read is still materialising the file");
    }

    // ── What the bound must not have cost ─────────────────────────────────────

    [Fact]
    public async Task A_trace_read_returns_exactly_what_the_whole_file_reader_would()
    {
        // The equivalence, checked against the one reader that still materialises whole files.
        // Start times are the load-bearing field: they are a per-block DELTA CHAIN, so a walk
        // that skips a span without carrying its delta returns spans whose timestamps are
        // plausible, ordered, and wrong.
        var all = SpanReader.ReadAll(_fx.SegmentPath);

        foreach (var (id, label) in new[]
                 {
                     (TraceLookupSegmentFixture.Wide,   "wide (one span per block)"),
                     (TraceLookupSegmentFixture.Needle, "needle (one span, last of the file)"),
                     (TraceLookupSegmentFixture.TraceOf(4097), "an ordinary mid-block trace"),
                     (TraceLookupSegmentFixture.TraceOf(1),    "an ordinary first-block trace"),
                 })
        {
            var expected = all.Where(s => s.TraceId.Equals(id))
                              .Select(s => (s.SpanId, s.ParentSpanId, s.StartTimeUnixNano,
                                            s.DurationNanos, s.Name, s.ServiceName, s.Status))
                              .ToList();
            var actual = (await ReadTrace(id))
                              .Select(s => (s.SpanId, s.ParentSpanId, s.StartTimeUnixNano,
                                            s.DurationNanos, s.Name, s.ServiceName, s.Status))
                              .ToList();

            Assert.NotEmpty(expected);
            Assert.Equal(expected, actual);
        }

        // And the attributes survive: the skip must apply to spans the trace does not own.
        var wide = await ReadTrace(TraceLookupSegmentFixture.Wide);
        foreach (var s in wide)
        {
            Assert.NotNull(s.Attributes);
            Assert.Equal(8, s.Attributes!.Count);
            Assert.Equal("mssql", s.Attributes["db.system"]);
            Assert.Equal(1433L,   s.Attributes["net.peer.port"]);
        }
    }

    [Fact]
    public async Task A_trace_the_segment_does_not_hold_yields_nothing()
    {
        Assert.Empty(await ReadTrace(new TraceId(0xDEAD, 0xBEEF)));
    }

    // ── The geometry shortcut, and what happens when it is wrong ──────────────

    [Theory]
    // A block size SMALLER than the reader assumes: the offset lands in a block whose first span
    // sits above it, which the walk can see without decoding anything.
    [InlineData(1_000)]
    // LARGER: the shortcut skips a block that actually held the span and then resolves the offset
    // onto a span belonging to a different trace — only the per-span trace-id check catches this.
    [InlineData(8_000)]
    // And a file whose whole content is one block, where the shortcut happens to be right.
    [InlineData(20_000)]
    public async Task A_v3_segment_written_to_another_block_size_still_resolves_its_offsets(int blockSpans)
    {
        const int Total = 10_000;
        string dir = Path.Combine(Path.GetTempPath(), "ameto-trcgeom-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var corpus = BuildOddCorpus(Total);
            string path = Path.Combine(dir, "odd.trc");
            OddGeometryV3Writer.Write(path, corpus, blockSpans);

            // Offsets chosen to land on both sides of every 4096-boundary the shortcut assumes.
            foreach (int offset in new[] { 0, 1, 3_000, 4_095, 4_096, 5_000, 8_500, Total - 1 })
            {
                var id       = corpus[offset].TraceId;
                var expected = corpus.Where(s => s.TraceId.Equals(id))
                                     .Select(s => (s.SpanId, s.StartTimeUnixNano, s.Name))
                                     .ToList();
                var actual   = (await ReadTrace(id, path))
                                     .Select(s => (s.SpanId, s.StartTimeUnixNano, s.Name))
                                     .ToList();

                Assert.Equal(expected, actual);
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task A_legacy_v2_segment_resolves_its_offsets_by_counting_blocks()
    {
        // v2 has no delta chain and no fixed block size the reader can lean on, so it always
        // takes the counting walk. It is also the format the migration path keeps alive, so a
        // trace opened on a not-yet-compacted segment goes through exactly this code.
        const int Total = 9_000;
        string dir = Path.Combine(Path.GetTempPath(), "ameto-trcv2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var corpus = BuildOddCorpus(Total);
            string path = Path.Combine(dir, "legacy.trc");
            SpanFormatV3Tests.WriteV2File(path, corpus);

            Assert.Equal(2, SpanReader.ReadSegmentInfo(path).FormatVersion);

            foreach (int offset in new[] { 0, 4_095, 4_096, 8_192, Total - 1 })
            {
                var id       = corpus[offset].TraceId;
                var expected = corpus.Where(s => s.TraceId.Equals(id))
                                     .Select(s => (s.SpanId, s.StartTimeUnixNano, s.Name))
                                     .ToList();
                var actual   = (await ReadTrace(id, path))
                                     .Select(s => (s.SpanId, s.StartTimeUnixNano, s.Name))
                                     .ToList();
                Assert.Equal(expected, actual);
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Spans whose traces straddle block boundaries at every plausible block size: every fifth
    /// span joins a trace 2 500 spans behind it, so no matter where the blocks fall, some trace
    /// has spans on both sides of one.
    /// </summary>
    private static List<SpanRecord> BuildOddCorpus(int total)
    {
        var spans = new List<SpanRecord>(total);
        for (int i = 0; i < total; i++)
            spans.Add(new SpanRecord
            {
                TraceId           = new TraceId(0xC0FFEEUL, (ulong)(i % 5 == 0 && i >= 2500 ? i - 2500 : i)),
                SpanId            = new SpanId((ulong)(i + 1)),
                ParentSpanId      = i % 3 == 0 ? default : new SpanId((ulong)i),
                StartTimeUnixNano = TraceLookupSegmentFixture.StartNano(i),
                DurationNanos     = 1_000_000L * (1 + i % 700),
                Name              = "span-" + i,
                ServiceName       = "billing",
                Kind              = SpanKind.Client,
                Status            = SpanStatusCode.Unset,
                HttpStatusCode    = (short)(i % 7 == 0 ? 500 : 0),
                Attributes        = ColdSpanSegmentFixture.SqlClientAttributes(i),
            });
        return spans;
    }

    private long LiveBytesHoldingTheWholeFile()
    {
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        long baseline = GC.GetTotalMemory(forceFullCollection: true);
        var  held     = SpanReader.ReadAll(_fx.SegmentPath);
        long live     = GC.GetTotalMemory(forceFullCollection: true) - baseline;
        GC.KeepAlive(held);
        return live;
    }

    /// <summary>
    /// What holding ONE block's decoded spans costs — the form of the defect the peak test guards
    /// against: the reader's records for the file's first block, in a list of their own, with the
    /// rest of the file dropped (#89).
    /// </summary>
    private long LiveBytesHoldingOneBlock()
    {
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        long baseline = GC.GetTotalMemory(forceFullCollection: true);
        var  held     = OneBlockOfSpans(_fx.SegmentPath);
        long live     = GC.GetTotalMemory(forceFullCollection: true) - baseline;
        GC.KeepAlive(held);
        return live;
    }

    /// <summary>
    /// A frame of its own, so the whole-file list is dead by the time the block is measured: an
    /// unoptimised frame keeps every local alive to its end, and this probe only runs unoptimised.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static List<SpanRecord> OneBlockOfSpans(string path)
    {
        var all   = SpanReader.ReadAll(path);
        var block = new List<SpanRecord>(TraceLookupSegmentFixture.BlockSize);
        for (int i = 0; i < TraceLookupSegmentFixture.BlockSize; i++) block.Add(all[i]);
        return block;
    }
}

/// <summary>
/// A v3 writer with a SETTABLE block size — the one thing <see cref="SpanWriter"/> fixes and the
/// one thing <c>SpanReader</c>'s offset shortcut assumes. Encodes spans exactly as the real
/// writer does (positional array, per-block Δts chain, inline attributes) and lays out the same
/// four sections, minus the per-block blooms, which are optional by format (a zero-length bitset
/// means "never skip").
/// </summary>
internal static class OddGeometryV3Writer
{
    public static void Write(string filePath, IList<SpanRecord> spans, int blockSpans)
    {
        var ordered = new List<SpanRecord>(spans);
        ordered.Sort(static (a, b) => a.StartTimeUnixNano.CompareTo(b.StartTimeUnixNano));

        using var fs = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
        using var bw = new BinaryWriter(fs);

        bw.Write(0x52_44_54_43u);                        // "RDTC"
        bw.Write((ushort)3);
        bw.Write((uint)ordered.Count);
        bw.Write(ordered[0].StartTimeUnixNano);
        bw.Write(ordered[^1].StartTimeUnixNano);
        bw.Write((byte)0);                               // flags

        var traceIndex  = new Dictionary<TraceId, List<uint>>();
        var svcBlockMap = new Dictionary<string, SortedSet<uint>>(StringComparer.Ordinal);

        int written    = 0;
        int blockCount = 0;
        Span<byte> idBuf = stackalloc byte[16];   // one for the whole walk — not one per block
        while (written < ordered.Count)
        {
            int  count    = Math.Min(blockSpans, ordered.Count - written);
            uint blockIdx = (uint)blockCount;

            var buf = new ArrayBufferWriter<byte>(1024 * 1024);
            var w   = new MessagePackWriter(buf);
            w.WriteArrayHeader(count);

            long prevTs = 0;
            for (int i = 0; i < count; i++)
            {
                var s = ordered[written + i];
                if (!traceIndex.TryGetValue(s.TraceId, out var t))
                    traceIndex[s.TraceId] = t = new List<uint>(4);
                t.Add((uint)(written + i));
                if (!svcBlockMap.TryGetValue(s.ServiceName, out var blk))
                    svcBlockMap[s.ServiceName] = blk = new SortedSet<uint>();
                blk.Add(blockIdx);

                w.WriteArrayHeader(11);
                s.TraceId.WriteTo(idBuf);
                w.Write((ReadOnlySpan<byte>)idBuf);
                BinaryPrimitives.WriteUInt64BigEndian(idBuf, s.SpanId.RawValue);
                w.Write((ReadOnlySpan<byte>)idBuf[..8]);
                if (s.ParentSpanId.IsEmpty) w.WriteNil();
                else
                {
                    BinaryPrimitives.WriteUInt64BigEndian(idBuf, s.ParentSpanId.RawValue);
                    w.Write((ReadOnlySpan<byte>)idBuf[..8]);
                }
                w.Write(i == 0 ? s.StartTimeUnixNano : s.StartTimeUnixNano - prevTs);
                prevTs = s.StartTimeUnixNano;
                w.Write(s.DurationNanos);
                w.Write(s.Name);
                w.Write(s.ServiceName);
                w.Write((byte)s.Kind);
                w.Write((byte)s.Status);
                w.Write(s.HttpStatusCode);
                if (s.Attributes is { Count: > 0 } attrs)
                {
                    w.WriteMapHeader(attrs.Count);
                    foreach (var (k, v) in attrs)
                    {
                        w.Write(k);
                        switch (v)
                        {
                            case null:       w.WriteNil();               break;
                            case string str: w.Write(str);               break;
                            case bool b:     w.Write(b);                 break;
                            case long l:     w.Write(l);                 break;
                            case double d:   w.Write(d);                 break;
                            default:         w.Write(v.ToString() ?? ""); break;
                        }
                    }
                }
                else w.WriteNil();
            }
            w.Flush();

            var raw  = buf.WrittenSpan;
            var comp = LZ4Pickler.Pickle(raw, LZ4Level.L09_HC);
            bw.Write((uint)raw.Length);
            bw.Write((uint)comp.Length);
            bw.Write(comp);

            written += count;
            blockCount++;
        }

        long traceIdxOffset = fs.Position;
        {
            var idxBuf = new MemoryStream(traceIndex.Count * 32);
            var idxBw  = new BinaryWriter(idxBuf);
            Span<byte> tid = stackalloc byte[16];
            idxBw.Write((uint)traceIndex.Count);
            foreach (var (traceId, offsets) in traceIndex)
            {
                traceId.WriteTo(tid);
                idxBw.Write(tid);
                idxBw.Write((uint)offsets.Count);
                foreach (var o in offsets) idxBw.Write(o);
            }
            idxBw.Flush();
            var raw  = idxBuf.GetBuffer().AsSpan(0, (int)idxBuf.Length);
            var comp = LZ4Pickler.Pickle(raw, LZ4Level.L09_HC);
            bw.Write((uint)raw.Length);
            bw.Write((uint)comp.Length);
            bw.Write(comp);
        }

        long svcIdxOffset = fs.Position;
        bw.Write((uint)svcBlockMap.Count);
        foreach (var (svcName, blocks) in svcBlockMap)
        {
            var nameBytes = Encoding.UTF8.GetBytes(svcName);
            bw.Write((ushort)nameBytes.Length);
            bw.Write(nameBytes);
            bw.Write((uint)blocks.Count);
            foreach (var b in blocks) bw.Write(b);
        }

        long bloomIdxOffset = fs.Position;
        bw.Write((uint)blockCount);
        for (int i = 0; i < blockCount; i++) bw.Write(0u);   // no bloom ⇒ never skip

        bw.Write((ulong)traceIdxOffset);
        bw.Write((ulong)svcIdxOffset);
        bw.Write((ulong)bloomIdxOffset);
        bw.Write(0x52_44_54_46u);                            // "RDTF"
    }
}
