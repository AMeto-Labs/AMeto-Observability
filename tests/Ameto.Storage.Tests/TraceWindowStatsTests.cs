using System.Buffers.Binary;
using System.Diagnostics;
using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using EventId  = Microsoft.Extensions.Logging.EventId;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// D2: A WINDOW'S SPAN STATISTICS ARE THE WINDOW'S, AND SAY WHAT THEY CANNOT VOUCH FOR.
///
/// <para>The aggregate used to add up the <c>.stats</c> of every segment that touched the window,
/// whole: a merged segment reaches a day back, so "the last five minutes" could count a day and say
/// nothing. Now a segment an edge cuts is counted block by block from the sidecar's section (format
/// 2, <see cref="StatsSidecar"/>), the block the edge falls in from its own spans, and what cannot
/// be placed is counted and SAID (<see cref="TraceStatsRead"/>): an older release's sidecar counts
/// its segment whole and says how many spans may lie outside; a missing one makes the window
/// unreadable until the background rebuild brings it back — never a recount of the segment's spans
/// on the caller's time.</para>
///
/// <para>Every exact answer here is held to a brute-force count of the same spans: by start,
/// inclusive at both ends, the service without regard to case and named by its ordinal-least
/// spelling.</para>
/// </summary>
public sealed partial class TraceWindowStatsTests : IDisposable
{
    private const long Ms = 1_000_000L;
    private static readonly DateTimeOffset Base = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly string[] Spellings = ["billing", "ledger", "Billing", "gateway", "BILLING"];
    private static readonly long[]   Durations =
        [1_000, 250_000, 3 * Ms, 47 * Ms, 1_200 * Ms, 60_000 * Ms, 9 * Ms, 600 * Ms, 2 * Ms];

    private readonly string                     _root = Path.Combine(Path.GetTempPath(), "ameto-winstats-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper          _out;
    private readonly long                       _baseNano = Base.ToUnixTimeMilliseconds() * Ms;
    private readonly List<TraceStorageEngine>   _engines = [];
    private readonly List<(string File, long Offset)> _blockReads = [];
    private readonly Lock                       _gate = new();

    /// <summary>Called after every block of this class's files the window statistics read spans of — a test's own hook on top of the count.</summary>
    private volatile Action?                    _onBlockRead;

    public TraceWindowStatsTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_root);

        // Process-wide, like every reader seam; this class's files only, so a read another class
        // runs meanwhile is not counted here.
        string root = _root;
        SpanReader._statsBlockReadForTest = (file, offset) =>
        {
            if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;
            lock (_gate) _blockReads.Add((file, offset));
            _onBlockRead?.Invoke();
        };
    }

    public void Dispose()
    {
        SpanReader._statsBlockReadForTest = null;
        foreach (var e in _engines) e.Dispose();
        TestDataDirectory.Delete(_root);
    }

    // ── The corpus and the brute force ───────────────────────────────────────

    private string Dir(string name)
    {
        string d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    /// <summary>
    /// <paramref name="count"/> spans a millisecond apart from <paramref name="firstMs"/> on — every
    /// third a further 0.4 ms in, so an edge on a whole millisecond has spans on it and just past it —
    /// in five spellings of three services, every seventh an error, durations across the buckets.
    /// </summary>
    private List<SpanRecord> Corpus(int count, long firstMs = 0, ulong seed = 0, Func<int, string>? service = null,
                                    Func<int, long>? duration = null, Func<int, long>? startMs = null,
                                    Func<int, SpanStatusCode>? status = null)
    {
        var list = new List<SpanRecord>(count);
        for (int i = 0; i < count; i++)
        {
            long start = startMs is null
                ? _baseNano + (firstMs + i) * Ms + (i % 3 == 2 ? 400_000 : 0)
                : _baseNano + startMs(i) * Ms;
            list.Add(new SpanRecord
            {
                TraceId           = new TraceId(0x5EED + seed, (ulong)(i / 4 + 1)),
                SpanId            = new SpanId((seed << 32) + (ulong)i + 1),
                ParentSpanId      = default,
                StartTimeUnixNano = start,
                DurationNanos     = duration?.Invoke(i) ?? Durations[i % Durations.Length],
                Name              = "GET /orders",
                ServiceName       = service?.Invoke(i) ?? Spellings[i % Spellings.Length],
                Kind              = SpanKind.Server,
                Status            = status?.Invoke(i) ?? (i % 7 == 0 ? SpanStatusCode.Error : SpanStatusCode.Ok),
            });
        }
        return list;
    }

    private sealed class Tally
    {
        public string Name = "";
        public uint   Spans, Errors;
        public long   Min = long.MaxValue, Max = long.MinValue;
        public Int128 Sum;
        public readonly uint[] Buckets = new uint[HistogramBuckets.Count];
    }

    /// <summary>The brute force: every span whose start is in <c>[fromNano, toNano]</c>.</summary>
    private static Dictionary<string, Tally> Count(IEnumerable<SpanRecord> spans, long fromNano, long toNano)
    {
        var d = new Dictionary<string, Tally>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in spans)
        {
            if (s.StartTimeUnixNano < fromNano || s.StartTimeUnixNano > toNano) continue;
            if (!d.TryGetValue(s.ServiceName, out var t)) d[s.ServiceName] = t = new Tally { Name = s.ServiceName };
            else if (string.CompareOrdinal(s.ServiceName, t.Name) < 0) t.Name = s.ServiceName;
            t.Spans++;
            if (s.Status == SpanStatusCode.Error) t.Errors++;
            t.Min  = Math.Min(t.Min, s.DurationNanos);
            t.Max  = Math.Max(t.Max, s.DurationNanos);
            t.Sum += s.DurationNanos;
            t.Buckets[HistogramBuckets.IndexOf(s.DurationNanos)]++;
        }
        return d;
    }

    private static void AssertCounts(Dictionary<string, Tally> want, TraceStatsRead read, bool sums = true)
    {
        Assert.Equal(want.Count, read.Services.Count);
        foreach (var s in read.Services)
        {
            Assert.True(want.TryGetValue(s.ServiceName, out var w), $"{s.ServiceName} is in the answer and has no span in the window");
            Assert.Equal(w.Name,    s.ServiceName);
            Assert.Equal(w.Spans,   s.SpanCount);
            Assert.Equal(w.Errors,  s.ErrorCount);
            Assert.Equal(w.Min,     s.MinDurationNanos);
            Assert.Equal(w.Max,     s.MaxDurationNanos);
            Assert.Equal(w.Buckets, s.Buckets);
            if (sums) Assert.Equal(w.Sum, s.DurationSumNanos);
            else      Assert.Null(s.DurationSumNanos);
        }
    }

    private static void AssertExact(TraceStatsRead read, Window w)
    {
        Assert.False(read.Unreadable, "the read says part of the window is unreadable");
        Assert.Equal(0, read.OutsideAtMost);
        Assert.True(read.Exact);
        Assert.Equal(w.FromNano, read.CoveredFromNano);
        Assert.Equal(w.ToNano,   read.CoveredToNano);
        foreach (var s in read.Services) Assert.Equal(0u, s.OutsideAtMost);
    }

    private readonly record struct Window(DateTimeOffset From, DateTimeOffset To, long FromNano, long ToNano);

    private static Window W(long fromMs, long toMs)
    {
        var from = Base.AddMilliseconds(fromMs);
        var to   = Base.AddMilliseconds(toMs);
        return new(from, to, from.ToUnixTimeMilliseconds() * Ms, to.ToUnixTimeMilliseconds() * Ms);
    }

    private static Task<TraceStatsRead> Read(TraceStorageEngine e, Window w) => e.GetWindowStatsAsync(w.From, w.To);

    /// <summary>An engine over <paramref name="dir"/> with its cold tier loaded and the memo off: every read counts.</summary>
    private TraceStorageEngine Open(string dir, TracesOptions? options = null, ILogger<TraceStorageEngine>? logger = null)
    {
        var e = new TraceStorageEngine(dir, logger ?? NullLogger<TraceStorageEngine>.Instance, options: options);
        _engines.Add(e);
        e.LoadColdSegments();
        e._aggregateMemoTicks = 0;
        return e;
    }

    private int BlockReads()
    {
        lock (_gate) return _blockReads.Count;
    }

    private void ForgetBlockReads()
    {
        lock (_gate) _blockReads.Clear();
    }

    private static string StatsOf(string trc) => Path.ChangeExtension(trc, ".stats");

    // ── The .stats layout, for the tests that tear it ─────────────────────────

    /// <summary>
    /// Where the parts of a format-2 sidecar are: the section, its head's block count, blocks' length
    /// and body checksum, the end of its head (where the head's CRC is), the blocks and their end
    /// (where theirs is) — by the length the head gives, as a reader takes them.
    /// </summary>
    private readonly record struct Layout(
        int SectionAt, int Services, int BlockCountAt, int BlocksLengthAt, int BodyCrcAt, int HeadEnd, int BlocksAt, int BlocksEnd);

    private static Layout LayoutOf(byte[] stats)
    {
        int sectionAt    = (int)BinaryPrimitives.ReadInt64LittleEndian(stats.AsSpan(stats.Length - 12));
        int services     = (int)BinaryPrimitives.ReadUInt32LittleEndian(stats.AsSpan(6));
        int blockCountAt = sectionAt + 20 + 16 * services;      // after magic, range, sums
        int headEnd      = blockCountAt + 4 + 8 + 4;            // blockCount, blocksLength, bodyCrc
        int blocksAt     = headEnd + 4;
        int blocksLength = (int)BinaryPrimitives.ReadInt64LittleEndian(stats.AsSpan(blockCountAt + 4));
        return new(sectionAt, services, blockCountAt, blockCountAt + 4, blockCountAt + 12, headEnd, blocksAt, blocksAt + blocksLength);
    }

    /// <summary>The head's checksum made right again: what a writer with a bug would have produced.</summary>
    private static void ResealHead(byte[] stats)
    {
        var l = LayoutOf(stats);
        BinaryPrimitives.WriteUInt32LittleEndian(stats.AsSpan(l.HeadEnd), Crc32c.Append(0, stats.AsSpan(l.SectionAt, l.HeadEnd - l.SectionAt)));
    }

    /// <summary>The sidecar a release before format 2 wrote for the same spans: the body, version 1, nothing after it.</summary>
    private static void MakeFormat1(string trc)
    {
        byte[] v2 = File.ReadAllBytes(StatsOf(trc));
        byte[] v1 = v2[..LayoutOf(v2).SectionAt];
        BinaryPrimitives.WriteUInt16LittleEndian(v1.AsSpan(4), 1);
        File.WriteAllBytes(StatsOf(trc), v1);
    }

    /// <summary>The span blocks of a <c>.trc</c>: offset and length (the length pair included), in file order.</summary>
    private static List<(int Offset, int Length)> BlocksOf(string trc)
    {
        byte[] file   = File.ReadAllBytes(trc);
        int    spans  = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(6));
        var    blocks = new List<(int, int)>();
        int    pos    = 27;
        for (int b = 0; b < (spans + SpanWriter.BlockSize - 1) / SpanWriter.BlockSize; b++)
        {
            int len = 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(pos + 4));
            blocks.Add((pos, len));
            pos += len;
        }
        return blocks;
    }

    private static void Patch(string path, long offset, ReadOnlySpan<byte> bytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Write);
        fs.Seek(offset, SeekOrigin.Begin);
        fs.Write(bytes);
    }

    private static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }

    // ── Exact at the edges ────────────────────────────────────────────────────

    /// <summary>
    /// AN EDGE INSIDE A BLOCK IS COUNTED BY THAT BLOCK'S SPANS, AND ONLY THAT BLOCK'S. Twelve thousand
    /// spans in three blocks (0–4 095, 4 096–8 191, 8 192–11 999 ms): the counts are the brute
    /// force's for every window, and the spans read are those of the blocks an edge cuts — none when
    /// the window holds the segment or a block exactly, one when both edges fall in the same block,
    /// and one for an edge on a block boundary's either side.
    /// </summary>
    [Theory]
    [InlineData(1_000,  9_000,  2)]   // both edges mid-block
    [InlineData(1_000,  2_000,  1)]   // both in block 0: read once
    [InlineData(4_096,  8_191,  0)]   // block 1 exactly
    [InlineData(-5_000, 20_000, 0)]   // the whole segment: the body
    [InlineData(4_095,  4_096,  2)]   // the last span of block 0 and the first of block 1
    [InlineData(11_999, 11_999, 1)]   // a millisecond with no span (11 999,4 is past it)
    public async Task An_edge_inside_a_block_is_counted_by_that_block_s_spans(long fromMs, long toMs, int blocksRead)
    {
        string dir  = Dir("edges");
        var    all  = Corpus(12_000);
        SpanWriter.Write(dir, all);
        var e = Open(dir);
        var w = W(fromMs, toMs);

        var read = await Read(e, w);

        AssertCounts(Count(all, w.FromNano, w.ToNano), read);
        AssertExact(read, w);
        Assert.Equal(blocksRead, BlockReads());
        Assert.Equal(0, e.StatsRebuildQueuedForTest);
    }

    /// <summary>
    /// A BLOCK BOUNDARY INSIDE A RUN OF EQUAL STARTS. Eight spans a millisecond, so spans 4 095 and
    /// 4 096 — the last of block 0 and the first of block 1 — start in the same millisecond, and an
    /// edge on it makes block 0's last span and block 1's first both inclusive. Each block is cut or
    /// taken by its own range; nothing is counted twice or dropped.
    /// </summary>
    [Theory]
    [InlineData(512, 600)]
    [InlineData(0,   512)]
    [InlineData(512, 512)]
    public async Task A_block_boundary_inside_equal_starts_is_counted_once(long fromMs, long toMs)
    {
        string dir = Dir("ties");
        var    all = Corpus(8_192, startMs: i => (i + 4) / 8);
        Assert.Equal(all[4_095].StartTimeUnixNano, all[4_096].StartTimeUnixNano);
        SpanWriter.Write(dir, all);
        var e = Open(dir);
        var w = W(fromMs, toMs);

        var read = await Read(e, w);

        AssertCounts(Count(all, w.FromNano, w.ToNano), read);
        AssertExact(read, w);
    }

    /// <summary>
    /// BLOCKS OUT OF START ORDER ARE EACH CUT BY THEIR OWN RANGE. Today's writers sort, so the blocks
    /// of a segment are in start order — but the section is rebuilt for segments older writers left,
    /// and nothing in the read may lean on the order. The three blocks of a segment written in
    /// reverse, its sidecar rebuilt from them: the first block in the file is wholly after the
    /// window, and a read that stopped there would count nothing of the two after it.
    /// </summary>
    [Fact]
    public void Blocks_out_of_start_order_are_each_cut_by_their_own_range()
    {
        string dir = Dir("reversed");
        var    all = Corpus(12_000);
        string trc = SpanWriter.Write(dir, all).FilePath;

        byte[] file   = File.ReadAllBytes(trc);
        var    blocks = BlocksOf(trc);
        int    at     = 27;
        foreach (var (offset, length) in Enumerable.Reverse(blocks))
        {
            File.ReadAllBytes(trc).AsSpan(offset, length).CopyTo(file.AsSpan(at));
            at += length;
        }
        File.WriteAllBytes(trc, file);
        File.Delete(StatsOf(trc));
        using (var rebuilt = SpanReader.RebuildStats(trc, CancellationToken.None))
            rebuilt.WriteTo(StatsOf(trc));

        var w    = W(1_000, 5_000);
        var into = new StatsSidecar.WindowStats(w.FromNano, w.ToNano);
        var seg  = SpanReader.ReadSegmentInfo(trc);
        Assert.Equal(StatsSidecar.Condition.Sound, StatsSidecar.AddWindow(seg, w.FromNano, w.ToNano, into, CancellationToken.None));
        var read = into.Build();

        AssertCounts(Count(all, w.FromNano, w.ToNano), read);
        AssertExact(read, w);
        Assert.Equal(2, BlockReads());
    }

    /// <summary>
    /// A SERVICE WITH NO SPAN IN THE WINDOW IS NOT IN THE ANSWER, AND ITS SPELLING NAMES NOTHING. The
    /// sidecar's body lists every service of the segment; a segment an edge cuts must not bring the
    /// ones whose spans all lie past the edge — as a row of zero spans — nor let a spelling met only
    /// there name the entry of a service that is in the window.
    /// </summary>
    [Fact]
    public async Task A_service_with_no_span_in_the_window_is_not_in_the_answer()
    {
        string dir = Dir("absent");
        var    all = Corpus(12_000, service: i => i < 500 ? "early" : i < 1_500 ? "BILLING" : "billing");
        SpanWriter.Write(dir, all);
        var e = Open(dir);
        var w = W(2_000, 9_000);

        var read = await Read(e, w);

        var billing = Assert.Single(read.Services);
        Assert.Equal("billing", billing.ServiceName);
        AssertCounts(Count(all, w.FromNano, w.ToNano), read);
        AssertExact(read, w);
    }

    /// <summary>
    /// THE NAME IS THE ORDINAL-LEAST SPELLING MET, WHATEVER ORDER THE SEGMENTS ARE READ IN. Two
    /// segments of one service, "billing" in one and "Billing" in the other, either way round: the
    /// entry is "Billing". The first spelling met would follow the segment order. Spans of "BILLING"
    /// in the hot tier then name it "BILLING" — the unflushed spans spell like everything else.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_name_is_the_ordinal_least_spelling_whatever_order_the_segments_are_read_in(bool reversed)
    {
        string dir    = Dir("spelling");
        string first  = reversed ? "Billing" : "billing";
        string second = reversed ? "billing" : "Billing";
        var    a      = Corpus(3_000, firstMs: 0,      seed: 1, service: _ => first);
        var    b      = Corpus(3_000, firstMs: 10_000, seed: 2, service: _ => second);
        SpanWriter.Write(dir, a);
        SpanWriter.Write(dir, b);
        var e = Open(dir);
        var w = W(1_000, 11_000);

        var read = await Read(e, w);
        Assert.Equal("Billing", Assert.Single(read.Services).ServiceName);
        AssertCounts(Count(a.Concat(b), w.FromNano, w.ToNano), read);
        AssertExact(read, w);

        Assert.True(e.WriteSpan(new SpanIngestItem
        {
            TraceId = new TraceId(9, 9), SpanId = new SpanId(9), StartTimeUnixNano = _baseNano + 5_000 * Ms,
            DurationNanos = 3 * Ms, Name = "GET /orders", ServiceName = "BILLING", Kind = SpanKind.Server,
        }));
        var withHot = await Read(e, w);
        var entry   = Assert.Single(withHot.Services);
        Assert.Equal("BILLING", entry.ServiceName);
        Assert.Equal(read.Services[0].SpanCount + 1, entry.SpanCount);
    }

    /// <summary>
    /// THE UNFLUSHED SPANS AND THE COLD ONES, ONE WINDOW. A segment and spans still in the hot tier
    /// on both sides of both edges: counted by their own starts, together.
    /// </summary>
    [Fact]
    public async Task Hot_and_cold_spans_are_counted_together_by_their_starts()
    {
        string dir  = Dir("hot");
        var    cold = Corpus(9_000);
        SpanWriter.Write(dir, cold);
        var e   = Open(dir);
        var hot = Corpus(4_000, firstMs: 8_000, seed: 3);
        foreach (var s in hot)
            Assert.True(e.WriteSpan(new SpanIngestItem
            {
                TraceId = s.TraceId, SpanId = s.SpanId, StartTimeUnixNano = s.StartTimeUnixNano,
                DurationNanos = s.DurationNanos, Name = s.Name, ServiceName = s.ServiceName,
                Kind = s.Kind, Status = s.Status,
            }));
        var w = W(2_500, 10_500);

        var read = await Read(e, w);

        AssertCounts(Count(cold.Concat(hot), w.FromNano, w.ToNano), read);
        AssertExact(read, w);

        // Past the segment: the hot spans alone — "billing", then "Billing", then "BILLING" — and
        // the name is the least of them however late it came, with no cold spelling to settle it.
        var hotOnly = W(9_500, 11_500);
        var alone   = await Read(e, hotOnly);
        AssertCounts(Count(hot, hotOnly.FromNano, hotOnly.ToNano), alone);
        AssertExact(alone, hotOnly);
        Assert.Contains(alone.Services, s => s.ServiceName == "BILLING");
    }

    /// <summary>
    /// A DURATION SUM PAST A LONG IS KEPT. Spans of about 2⁶² ns each: four of them pass
    /// <see cref="long.MaxValue"/>. The sum is right from every place a span is counted — a segment
    /// inside the window (the section's head), the blocks inside (their entries), the block an edge
    /// cuts (its spans), and the hot tier.
    /// </summary>
    [Fact]
    public async Task A_duration_sum_past_a_long_is_kept()
    {
        string dir  = Dir("sums");
        long   huge = long.MaxValue / 2 - 1_000;
        var    a    = Corpus(9_000,                  seed: 1, service: _ => "batch", duration: i => huge - i);
        var    b    = Corpus(1_000, firstMs: 20_000, seed: 2, service: _ => "batch", duration: i => huge - i);
        SpanWriter.Write(dir, a);
        SpanWriter.Write(dir, b);
        var e = Open(dir);
        Assert.True(e.WriteSpan(new SpanIngestItem
        {
            TraceId = new TraceId(7, 7), SpanId = new SpanId(7), StartTimeUnixNano = _baseNano + 25_000 * Ms,
            DurationNanos = huge, Name = "nightly", ServiceName = "batch", Kind = SpanKind.Internal,
        }));
        var hot = new SpanRecord { StartTimeUnixNano = _baseNano + 25_000 * Ms, DurationNanos = huge, ServiceName = "batch", Name = "nightly" };
        var w   = W(1_000, 30_000);

        var read = await Read(e, w);

        var want = Count(a.Concat(b).Append(hot), w.FromNano, w.ToNano);
        Assert.True(want["batch"].Sum > long.MaxValue, "the corpus does not pass a long");
        AssertCounts(want, read);
        AssertExact(read, w);
    }

    /// <summary>
    /// A WINDOW PAST THE ENDS OF <c>long</c> NANOSECONDS IS HELD AT THEM, NOT WRAPPED. An edge's
    /// milliseconds times a million wrap after 2262 and before 1677 — to the other side of the epoch,
    /// where an answer called exact would count another window. From a second before the corpus to
    /// 2300, and from 1600 to 2300: every span, exact, the window covered to the end of <c>long</c>.
    /// Wholly after 2262: nothing, exact. And a closed store's refusal says the same window.
    /// </summary>
    [Fact]
    public async Task A_window_past_the_ends_of_long_nanoseconds_is_held_at_them_not_wrapped()
    {
        string dir = Dir("saturate");
        var    all = Corpus(3_000);
        SpanWriter.Write(dir, all);
        var e     = Open(dir);
        var y1600 = new DateTimeOffset(1600, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var y2300 = new DateTimeOffset(2300, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var y2301 = new DateTimeOffset(2301, 1, 1, 0, 0, 0, TimeSpan.Zero);

        foreach (var (from, fromNano) in new[] { (Base.AddSeconds(-1), _baseNano - 1_000 * Ms), (y1600, long.MinValue) })
        {
            var read = await e.GetWindowStatsAsync(from, y2300);
            AssertCounts(Count(all, long.MinValue, long.MaxValue), read);
            Assert.True(read.Exact);
            Assert.Equal(fromNano,      read.CoveredFromNano);
            Assert.Equal(long.MaxValue, read.CoveredToNano);
        }

        var past = await e.GetWindowStatsAsync(y2300, y2301);
        Assert.Empty(past.Services);
        Assert.True(past.Exact);
        Assert.Equal(long.MaxValue, past.CoveredFromNano);

        var closed = new TraceStorageEngine(Dir("saturate-closed"), NullLogger<TraceStorageEngine>.Instance);
        closed.Dispose();
        var refused = await closed.GetWindowStatsAsync(y1600, y2300);
        Assert.True(refused.Unreadable);
        Assert.Equal(long.MinValue, refused.CoveredFromNano);
        Assert.Equal(long.MaxValue, refused.CoveredToNano);
    }
    // ── What a read cannot vouch for, it says ──────────────────────────────────

    /// <summary>
    /// AN OLDER RELEASE'S SIDECAR IS COUNTED WHOLE, SAID, AND REBUILT. A format-1 sidecar has no
    /// blocks to cut by: across an edge its segment is counted whole, every span of it "possibly
    /// outside" (per service, its whole count), the window covered widened to the segment, no
    /// duration sum — and inside the window, exact but without sums. Either way the segment is queued,
    /// the background rebuild writes the very bytes the writer would have, and the next read is exact
    /// — at once, with the memo on: a rebuilt sidecar is a new key.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_older_release_s_sidecar_is_counted_whole_said_and_rebuilt(bool atEdge)
    {
        string dir = Dir("format1");
        var    all = Corpus(12_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        byte[] written = File.ReadAllBytes(StatsOf(trc));
        MakeFormat1(trc);

        var e = Open(dir);
        e._aggregateMemoTicks = Stopwatch.Frequency * 60;   // no expiry inside the test
        int rebuildReads = 0;
        e._statsRebuildReadForTest = _ => Interlocked.Increment(ref rebuildReads);
        var w = atEdge ? W(1_000, 9_000) : W(-1_000, 13_000);

        var before = await Read(e, w);
        Assert.Same(before, await Read(e, w));
        Assert.False(before.Unreadable);
        Assert.Equal(0, BlockReads());
        Assert.Equal(1, e.StatsRebuildQueuedForTest);
        if (atEdge)
        {
            var whole = Count(all, long.MinValue, long.MaxValue);
            AssertCounts(whole, before, sums: false);
            Assert.Equal(all.Count, before.OutsideAtMost);
            foreach (var s in before.Services) Assert.Equal(s.SpanCount, s.OutsideAtMost);
            Assert.Equal(all.Min(s => s.StartTimeUnixNano), before.CoveredFromNano);
            Assert.Equal(all.Max(s => s.StartTimeUnixNano), before.CoveredToNano);
            Assert.False(before.Exact);
        }
        else
        {
            AssertCounts(Count(all, w.FromNano, w.ToNano), before, sums: false);
            AssertExact(before, w);
        }

        Assert.True(e.RebuildNextStatsSidecar());
        Assert.Equal(1, rebuildReads);
        Assert.Equal(written, File.ReadAllBytes(StatsOf(trc)));
        Assert.Equal(0, e.StatsRebuildQueuedForTest);
        Assert.False(e.RebuildNextStatsSidecar());

        var after = await Read(e, w);
        AssertCounts(Count(all, w.FromNano, w.ToNano), after);
        AssertExact(after, w);
        Assert.Equal(atEdge ? 2 : 0, BlockReads());
        Assert.Equal(0, e.StatsRebuildQueuedForTest);
    }

    /// <summary>
    /// AN OLDER RELEASE'S ENTRY OF NO SPAN COUNTS NOTHING AND NAMES NOTHING. A format-1 body with one
    /// entry more than its spans need: "BILLING", no span, its shortest and longest duration 0 — the
    /// body's mark of "none". It is not in the answer: counted, it would bring billing's shortest
    /// duration down to 0 and lend billing its spelling, the ordinal-least, though no span of it is
    /// in the window.
    /// </summary>
    [Fact]
    public async Task An_older_release_s_entry_of_no_span_counts_nothing_and_names_nothing()
    {
        string dir = Dir("no-span-entry");
        var    all = Corpus(3_000, service: i => i % 2 == 0 ? "billing" : "ledger");
        string trc = SpanWriter.Write(dir, all).FilePath;
        MakeFormat1(trc);
        byte[] v1    = File.ReadAllBytes(StatsOf(trc));
        byte[] name  = "BILLING"u8.ToArray();
        byte[] entry = new byte[2 + name.Length + 4 + 4 + 8 + 8 + 4 * HistogramBuckets.Count];   // all zero but the name
        BinaryPrimitives.WriteUInt16LittleEndian(entry, (ushort)name.Length);
        name.CopyTo(entry, 2);
        byte[] body = [.. v1, .. entry];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(6), BinaryPrimitives.ReadUInt32LittleEndian(v1.AsSpan(6)) + 1);
        File.WriteAllBytes(StatsOf(trc), body);
        var e = Open(dir);
        var w = W(-1_000, 4_000);

        var read = await Read(e, w);

        AssertCounts(Count(all, w.FromNano, w.ToNano), read, sums: false);
        Assert.True(read.Exact);
    }

    /// <summary>
    /// A MISSING SIDECAR MAKES THE WINDOW UNREADABLE — IT IS NOT RECOUNTED FROM THE SPANS ON THE READ —
    /// AND IS REBUILT ONCE. Two reads say "unreadable" and read no span of the segment; the segment is
    /// queued once; the rebuild reads its spans once; from then on the sidecar answers, and no read
    /// queues it again.
    /// </summary>
    [Fact]
    public async Task A_missing_sidecar_is_unreadable_not_recounted_and_rebuilt_once()
    {
        string dir = Dir("missing");
        var    all = Corpus(12_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        File.Delete(StatsOf(trc));

        var e = Open(dir);
        int rebuildReads = 0;
        e._statsRebuildReadForTest = _ => Interlocked.Increment(ref rebuildReads);
        var w = W(1_000, 9_000);

        for (int call = 0; call < 2; call++)
        {
            var read = await Read(e, w);
            Assert.True(read.Unreadable);
            Assert.False(read.Exact);
            Assert.Empty(read.Services);
        }
        Assert.Equal(0, BlockReads());
        Assert.Equal(0, rebuildReads);
        Assert.Equal(1, e.StatsRebuildQueuedForTest);

        Assert.True(e.RebuildNextStatsSidecar());
        Assert.Equal(1, rebuildReads);

        for (int call = 0; call < 2; call++)
        {
            var read = await Read(e, w);
            AssertCounts(Count(all, w.FromNano, w.ToNano), read);
            AssertExact(read, w);
        }
        Assert.Equal(1, rebuildReads);
        Assert.Equal(0, e.StatsRebuildQueuedForTest);
        Assert.False(e.RebuildNextStatsSidecar());
    }

    /// <summary>
    /// A REBUILT SIDECAR TAKES THE PLACE OF ONE A READ HOLDS OPEN. A window read holds the old sidecar
    /// as <c>StatsSidecar.AddWindow</c> opens it — read and delete shared — while the worker's rebuild
    /// renames the new one over it. On Windows that rename is refused for as long as the handle is
    /// open, delete sharing or not: the rebuild keeps what it wrote, says nothing is lost (no attempt
    /// counted), and takes the old one's place once the handle is gone — without reading the
    /// segment's spans a second time. Elsewhere the rename does not wait for readers.
    /// </summary>
    [Fact]
    public async Task A_rebuilt_sidecar_takes_the_place_of_one_a_read_holds_open()
    {
        string dir = Dir("held-open");
        var    all = Corpus(12_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        byte[] written = File.ReadAllBytes(StatsOf(trc));
        MakeFormat1(trc);
        byte[] format1 = File.ReadAllBytes(StatsOf(trc));

        var e = Open(dir);
        int rebuildReads = 0;
        e._statsRebuildReadForTest = _ => Interlocked.Increment(ref rebuildReads);
        var w = W(1_000, 9_000);
        Assert.False((await Read(e, w)).Exact);
        Assert.Equal(1, e.StatsRebuildQueuedForTest);

        using (var held = File.OpenHandle(StatsOf(trc), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            Assert.True(e.RebuildNextStatsSidecar());
            Assert.Equal(1, rebuildReads);
            if (OperatingSystem.IsWindows())
            {
                Assert.Equal(format1, File.ReadAllBytes(StatsOf(trc)));    // the old one, still in place
                Assert.Equal(1, e.StatsRebuildQueuedForTest);              // and its replacement waiting
            }
        }

        if (OperatingSystem.IsWindows())
        {
            e._clockMsForTest = static () => Environment.TickCount64 + 3_600_000;
            Assert.True(e.RebuildNextStatsSidecar());
        }
        Assert.Equal(1, rebuildReads);
        Assert.Equal(written, File.ReadAllBytes(StatsOf(trc)));
        Assert.Equal(0, e.StatsRebuildQueuedForTest);
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

        var after = await Read(e, w);
        AssertCounts(Count(all, w.FromNano, w.ToNano), after);
        AssertExact(after, w);
    }

    /// <summary>
    /// A SIDECAR IS NOT REBUILT FOR A SEGMENT THAT HAS LEFT THE COLD TIER. Queued by a read, then
    /// merged away or expired — before the worker came to it, or while it was reading the spans: the
    /// rebuild publishes nothing and leaves no temp — a sidecar renamed in after the segment's files
    /// were deleted would be an orphan no deletion ever lists.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sidecar_is_not_rebuilt_for_a_segment_that_left_the_cold_tier(bool whileRebuilding)
    {
        string dir = Dir("left");
        string trc = SpanWriter.Write(dir, Corpus(6_000)).FilePath;
        File.Delete(StatsOf(trc));
        var e = Open(dir);
        int  rebuildReads = 0;
        bool left         = false;
        e._statsRebuildReadForTest = _ =>
        {
            Interlocked.Increment(ref rebuildReads);
            if (whileRebuilding) left = e.MeetMissingSegmentFileForTest(e.ColdSegmentsForTest[0]);   // no Assert: the rebuild's catch would swallow it
        };

        Assert.True((await Read(e, W(1_000, 2_000))).Unreadable);
        Assert.Equal(1, e.StatsRebuildQueuedForTest);
        if (!whileRebuilding) left = e.MeetMissingSegmentFileForTest(Assert.Single(e.ColdSegmentsForTest));

        Assert.True(e.RebuildNextStatsSidecar());
        Assert.True(left);
        Assert.Equal(whileRebuilding ? 1 : 0, rebuildReads);
        Assert.False(File.Exists(StatsOf(trc)));
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
    }

    /// <summary>
    /// A SEGMENT WHOSE SPANS WILL NOT READ IS NOT REBUILT AGAIN AND AGAIN. Its sidecar missing and a
    /// block of its <c>.trc</c> torn: the rebuild fails on the file's own bytes, and asking again will
    /// not change them — no later read queues it in this process, an hour on or not, and the one
    /// warning says so: not "tried again", which a machine fault's says. So too when a read meets the
    /// sidecar missing while the rebuild reads the spans, and queues the segment again: what it put
    /// back is settled with the rest, not taken a second time.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_segment_whose_spans_will_not_read_is_rebuilt_once_and_not_again(bool metDuringItsRebuild)
    {
        string dir = Dir("torn-rebuild");
        string trc = SpanWriter.Write(dir, Corpus(6_000)).FilePath;
        File.Delete(StatsOf(trc));
        Patch(trc, BlocksOf(trc)[1].Offset + 4, U32(0x7FFF_FFFF));   // block 1's frame claims 2 GB
        var log   = new Captured<TraceStorageEngine>();
        var e     = Open(dir, logger: log);
        var clock = new FakeClock();
        e._clockMsForTest = clock.Now;
        var w = W(1_000, 2_000);
        int rebuildReads = 0;
        e._statsRebuildReadForTest = _ =>
        {
            Interlocked.Increment(ref rebuildReads);
            if (!metDuringItsRebuild) return;
#pragma warning disable xUnit1031 // the seam is synchronous: the read runs inside the rebuild, as a request's would beside it
            e.GetWindowStatsAsync(w.From, w.To).GetAwaiter().GetResult();   // queues it again; no Assert: the rebuild's catch would swallow it
#pragma warning restore xUnit1031
        };

        Assert.True((await Read(e, w)).Unreadable);
        Assert.Equal(1, e.StatsRebuildQueuedForTest);
        Assert.True(e.RebuildNextStatsSidecar());
        Assert.Equal(1, rebuildReads);
        Assert.Equal(0, e.StatsRebuildQueuedForTest);              // what the read put back, settled with the rest
        Assert.Null(e.NextStatsRebuildIn());
        Assert.False(File.Exists(StatsOf(trc)));
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

        var warning = Assert.Single(log.Entries, x => x.Level == LogLevel.Warning);
        Assert.Contains("it is not rebuilt again before the server restarts", warning.Message);
        Assert.DoesNotContain("tried again", warning.Message);
        Assert.True(FileBounds.DescribesContent(warning.Error!));   // the file's own bytes, not the machine

        for (int hour = 0; hour < 2; hour++)
        {
            Assert.True((await Read(e, w)).Unreadable);
            Assert.Equal(0, e.StatsRebuildQueuedForTest);
            Assert.Null(e.NextStatsRebuildIn());
            Assert.False(e.RebuildNextStatsSidecar());
            clock.Ms += 3_600_000;
        }
        Assert.Equal(1, rebuildReads);
        Assert.Single(log.Entries, x => x.Level == LogLevel.Warning);
    }

    /// <summary>
    /// A BLOCK AN EDGE CUTS WHOSE SPANS WILL NOT READ IS COUNTED WHOLE FROM THE SECTION, AND SAID.
    /// Torn in the <c>.trc</c>, or the <c>.trc</c> gone: the block's entries are counted — every span
    /// of it, "possibly outside", the covered window widened to it — and the window is unreadable;
    /// the rest of the segment is exact. Nothing of the torn block is added from its spans: the block
    /// read is all or nothing.
    /// </summary>
    [Theory]
    [InlineData("block torn")]
    [InlineData("trc gone")]
    public async Task A_cut_block_that_will_not_read_is_counted_whole_and_said(string fault)
    {
        string dir = Dir("cut-torn");
        var    all = Corpus(12_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        var e = Open(dir);
        if (fault == "block torn") Patch(trc, BlocksOf(trc)[0].Offset + 4, U32(0x7FFF_FFFF));
        else                       File.Delete(trc);
        var w = W(1_000, 9_000);

        var read = await Read(e, w);

        // Block 0 whole; blocks 1 and 2 by the window — block 2 from its spans when the file is there.
        var block0 = all.Take(SpanWriter.BlockSize).ToList();
        var rest   = all.Skip(SpanWriter.BlockSize).ToList();
        bool trcGone = fault == "trc gone";
        var block2 = all.Skip(2 * SpanWriter.BlockSize).ToList();
        var counted = trcGone
            ? block0.Concat(all.Skip(SpanWriter.BlockSize).Take(SpanWriter.BlockSize)).Concat(block2)
            : block0.Concat(rest.Where(s => s.StartTimeUnixNano >= w.FromNano && s.StartTimeUnixNano <= w.ToNano));
        AssertCounts(Count(counted, long.MinValue, long.MaxValue), read);

        long outside = block0.Count + (trcGone ? block2.Count : 0);
        Assert.True(read.Unreadable);
        Assert.False(read.Exact);
        Assert.Equal(outside, read.OutsideAtMost);
        Assert.Equal(outside, read.Services.Sum(s => (long)s.OutsideAtMost));
        Assert.Equal(all[0].StartTimeUnixNano, read.CoveredFromNano);
        Assert.Equal(trcGone ? all[^1].StartTimeUnixNano : w.ToNano, read.CoveredToNano);
        Assert.Equal(trcGone ? 0 : 1, BlockReads());
        Assert.Equal(0, e.StatsRebuildQueuedForTest);   // the sidecar is sound: nothing to rebuild
    }

    /// <summary>A span as a cut block's proof is handed it.</summary>
    private readonly record struct Fed(long Start, long Duration, string Service, SpanStatusCode Status);

    /// <summary>
    /// A CUT BLOCK HOLDS ONLY SPANS THAT COME TO WHAT ITS ENTRIES SAY, FIGURE BY FIGURE. The proof of
    /// block 0, made from the sidecar as a read makes it, is handed the block's own spans with ONE
    /// figure of one service changed — and every other figure of every service still what the
    /// entries say, which the case checks first on its own count: a proof that did not hold that
    /// figure would pass them. A span of a service no entry names, a start a nanosecond inside
    /// either end of the block's range, a span fewer: the same. Unchanged, they hold.
    /// </summary>
    [Theory]
    [InlineData("unchanged")]
    [InlineData("an error more")]
    [InlineData("the duration sum")]
    [InlineData("the shortest duration")]
    [InlineData("the longest duration")]
    [InlineData("a bucket")]
    [InlineData("a span of a service no entry names")]
    [InlineData("the first start later")]
    [InlineData("the last start earlier")]
    [InlineData("a span fewer")]
    public void A_cut_block_holds_only_spans_that_come_to_what_its_entries_say(string change)
    {
        string dir   = Dir("cut-proof");
        var    all   = Corpus(12_000);
        string trc   = SpanWriter.Write(dir, all).FilePath;
        var    block = all.Take(SpanWriter.BlockSize)
                          .Select(s => new Fed(s.StartTimeUnixNano, s.DurationNanos, s.ServiceName, s.Status)).ToList();
        var    was   = Figures(block);

        // Every service of the five is given every one of the nine durations, ok and in error.
        int At(long duration, int skip = 0) =>
            block.Select((s, i) => (s, i)).Where(x => x.s.Service == "ledger" && x.s.Duration == duration).Skip(skip).First().i;
        void Move(int i, long by) => block[i] = block[i] with { Duration = block[i].Duration + by };

        string? figure = null;   // the one figure of "ledger" the change moves
        switch (change)
        {
            case "unchanged": break;
            case "an error more":
            {
                int ok = block.FindIndex(s => s.Service == "ledger" && s.Status != SpanStatusCode.Error);
                block[ok] = block[ok] with { Status = SpanStatusCode.Error };
                figure = "errors";
                break;
            }
            case "the duration sum":        // 3 ms and a nanosecond: the same bucket, neither end
                Move(At(3 * Ms), +1);
                figure = "sum";
                break;
            case "the shortest duration":   // 1 µs a nanosecond shorter, 3 ms a nanosecond longer: the same sum and buckets
                Move(At(1_000), -1);
                Move(At(3 * Ms), +1);
                figure = "min";
                break;
            case "the longest duration":    // 60 s a nanosecond longer, 3 ms a nanosecond shorter
                Move(At(60_000 * Ms), +1);
                Move(At(3 * Ms), -1);
                figure = "max";
                break;
            case "a bucket":                // 9 ms to 10 ms, across the 10 ms bound; 47 ms to 46 ms, within its bucket
                Move(At(9 * Ms), +Ms);
                Move(At(47 * Ms), -Ms);
                figure = "buckets";
                break;
            case "a span of a service no entry names":
                block.Insert(2, new Fed(block[1].Start, 3 * Ms, "nobody", SpanStatusCode.Ok));
                break;
            case "the first start later":
                block[0] = block[0] with { Start = block[0].Start + 1 };
                break;
            case "the last start earlier":
                block[^1] = block[^1] with { Start = block[^1].Start - 1 };
                break;
            case "a span fewer":
                block.RemoveAt(block.Count / 2);
                break;
        }

        // The case moves what it says, and nothing else.
        if (figure is not null)
        {
            var now   = Figures(block.Where(s => s.Service != "nobody"));
            var moved = was.Keys.SelectMany(svc => was[svc].Zip(now[svc], (a, b) => (svc, a.Name, a.Value, Now: b.Value)))
                           .Where(x => x.Value != x.Now).Select(x => $"{x.svc}.{x.Name}").ToList();
            Assert.Equal(new[] { $"ledger.{figure}" }, moved);
        }

        var proof = StatsSidecar.CutProofForTest(StatsOf(trc), 0);
        try
        {
            foreach (var s in block)
                if (proof.Wants(s.Start)) proof.Span(s.Start, s.Duration, s.Service, s.Status);
            Assert.Equal(change == "unchanged", proof.Holds());
        }
        finally { proof.Dispose(); }

        // Per service, as the writer keys them — by exact name: spans, errors, min, max, sum, buckets.
        static Dictionary<string, (string Name, string Value)[]> Figures(IEnumerable<Fed> spans) =>
            spans.GroupBy(s => s.Service, StringComparer.Ordinal).ToDictionary(g => g.Key, g => new (string, string)[]
            {
                ("spans",   g.Count().ToString()),
                ("errors",  g.Count(s => s.Status == SpanStatusCode.Error).ToString()),
                ("min",     g.Min(s => s.Duration).ToString()),
                ("max",     g.Max(s => s.Duration).ToString()),
                ("sum",     g.Aggregate(Int128.Zero, (a, s) => a + s.Duration).ToString()),
                ("buckets", string.Join(",", g.GroupBy(s => HistogramBuckets.IndexOf(s.Duration)).OrderBy(b => b.Key).Select(b => $"{b.Key}:{b.Count()}"))),
            }, StringComparer.Ordinal);
    }

    /// <summary>
    /// A CUT BLOCK WHOSE SPANS ITS ENTRIES DO NOT DESCRIBE ADDS NOTHING. A segment written from the same
    /// spans but one span's status, read under the first segment's sidecar: the block reads whole, it
    /// is walked to prove it, it does not hold — and nothing of it is added, the caller told so. Its
    /// own segment's block holds, and is added by the window.
    /// </summary>
    [Fact]
    public void A_cut_block_whose_spans_its_entries_do_not_describe_adds_nothing()
    {
        var    all   = Corpus(12_000);
        var    other = Corpus(12_000, status: i => i == 1 ? SpanStatusCode.Error : i % 7 == 0 ? SpanStatusCode.Error : SpanStatusCode.Ok);
        string trc   = SpanWriter.Write(Dir("described"), all).FilePath;
        string swap  = SpanWriter.Write(Dir("not-described"), other).FilePath;
        var    w     = W(1_000, 9_000);

        foreach (var (file, holds) in new[] { (swap, false), (trc, true) })
        {
            var proof = StatsSidecar.CutProofForTest(StatsOf(trc), 0);
            try
            {
                using var handle = File.OpenHandle(file);
                var into = new StatsSidecar.WindowStats(w.FromNano, w.ToNano);
                Assert.Equal(holds, SpanReader.AddBlockWindow(handle, RandomAccess.GetLength(handle), BlocksOf(file)[0].Offset, ref proof, into, file));
                if (holds) AssertCounts(Count(all.Take(SpanWriter.BlockSize), w.FromNano, w.ToNano), into.Build());
                else       Assert.Empty(into.Build().Services);
            }
            finally { proof.Dispose(); }
        }
    }

    /// <summary>
    /// A SERVICE NAMED PAST WHAT THE BODY CARRIES IS PROVED BY THE NAME THE WRITER WROTE. Two services
    /// whose names agree on their first 65 535 UTF-8 bytes — the most the body's 16-bit length holds —
    /// are two entries the body cannot tell apart; the proof cuts each span's name as the writer cut
    /// it and holds the block to the two entries added together. The cut keeps a character whole:
    /// a four-byte one across the bound is left out entirely, as the writer leaves it.
    /// </summary>
    [Fact]
    public void A_service_named_past_what_the_body_carries_is_proved_by_the_name_the_writer_wrote()
    {
        string common = new string('a', ushort.MaxValue - 2) + "\U0001F600";   // the emoji's 4 bytes straddle 65 535
        var    all    = Corpus(64, service: i => common + (i % 2 == 0 ? "-x" : "-y"));
        string trc    = SpanWriter.Write(Dir("long-names"), all).FilePath;

        var proof = StatsSidecar.CutProofForTest(StatsOf(trc), 0);
        try
        {
            foreach (var s in all)
                if (proof.Wants(s.StartTimeUnixNano)) proof.Span(s.StartTimeUnixNano, s.DurationNanos, s.ServiceName, s.Status);
            Assert.True(proof.Holds());
        }
        finally { proof.Dispose(); }
    }

    /// <summary>
    /// A SEGMENT THAT VANISHED FROM DISK MAKES ITS WINDOW UNREADABLE, and the rest is still counted.
    /// </summary>
    [Fact]
    public async Task A_vanished_segment_makes_its_window_unreadable()
    {
        string dir = Dir("vanished");
        var    a   = Corpus(3_000,                  seed: 1);
        var    b   = Corpus(3_000, firstMs: 10_000, seed: 2);
        SpanWriter.Write(dir, a);
        SpanWriter.Write(dir, b);
        var e = Open(dir);
        var w = W(0, 20_000);

        var lost = e.ColdSegmentsForTest.Single(s => s.MinStartNano == a[0].StartTimeUnixNano);
        Assert.True(e.MeetMissingSegmentFileForTest(lost));
        var read = await Read(e, w);

        Assert.True(read.Unreadable);
        Assert.Equal(0, read.OutsideAtMost);
        AssertCounts(Count(b, w.FromNano, w.ToNano), read);

        var elsewhere = W(10_000, 20_000);
        var clean     = await Read(e, elsewhere);
        AssertExact(clean, elsewhere);
    }

    /// <summary>
    /// SEGMENTS MERGED AWAY UNDER THE READ ARE A HANDOVER, NOT A HOLE — WHATEVER THE READ MEETS OF
    /// THEM. Two segments; between the read's snapshot and its first sidecar, a merge publishes their
    /// union and deletes them, and the read meets:
    /// <list type="bullet">
    /// <item>"files gone": nothing — every file deleted (Missing);</item>
    /// <item>"sidecars met first": their sidecars, the <c>.trc</c> of the block an edge cuts gone (Gone);</item>
    /// <item>"older sidecars met": format-1 sidecars — across an edge (CountedWhole), and with the
    /// window over both (Stale): exact counts from the bodies, but no duration sums, and queued;</item>
    /// <item>"sidecars held shut": sidecars another program holds with no sharing (Unreachable);</item>
    /// <item>"the .trc held shut": the sidecars, and the <c>.trc</c> of each block an edge cuts held with no
    /// sharing — as Windows answers a file whose deletion is under way (Unreachable, #189).</item>
    /// </list>
    /// Each time the read starts over once, from the snapshot that has the merged segment, and is
    /// exact, sums and all — not unreadable, not short, nothing queued for a rebuild (the files are
    /// gone on purpose; a rebuild of them would be an orphan).
    /// </summary>
    [Theory]
    [InlineData("files gone",         false)]
    [InlineData("sidecars met first", false)]
    [InlineData("older sidecars met", false)]
    [InlineData("older sidecars met", true)]
    [InlineData("sidecars held shut", false)]
    [InlineData("the .trc held shut", false)]
    public async Task Segments_merged_away_under_the_read_are_read_again_from_the_merge(string met, bool inside)
    {
        string dir = Dir("handover");
        var    a   = Corpus(5_000,                 seed: 1);
        var    b   = Corpus(5_000, firstMs: 5_000, seed: 2);
        string ta  = SpanWriter.Write(dir, a).FilePath;
        string tb  = SpanWriter.Write(dir, b).FilePath;
        var sidecars = new List<(string Path, byte[] Bytes, byte[] Format1)>();
        foreach (var trc in new[] { ta, tb })
        {
            byte[] bytes = File.ReadAllBytes(StatsOf(trc));
            MakeFormat1(trc);
            sidecars.Add((StatsOf(trc), bytes, File.ReadAllBytes(StatsOf(trc))));
            File.WriteAllBytes(StatsOf(trc), bytes);
        }
        var trcs = new[] { (Path: ta, Bytes: File.ReadAllBytes(ta)), (Path: tb, Bytes: File.ReadAllBytes(tb)) };
        var e = Open(dir, new TracesOptions { CompactionMinAge = TimeSpan.Zero });
        Assert.Equal(2, e.ColdSegmentsForTest.Length);

        int passes = 0;
        var held   = new List<FileStream>();
        e._aggregatePassForTest = name =>
        {
            if (name != nameof(TraceStorageEngine.GetAggregateStatsAsync) || ++passes != 1) return;
            e.CompactSmallSegments();
            foreach (var (path, bytes, format1) in sidecars)
            {
                switch (met)
                {
                    case "sidecars met first": File.WriteAllBytes(path, bytes);   break;
                    case "older sidecars met": File.WriteAllBytes(path, format1); break;
                    case "sidecars held shut":
                        File.WriteAllBytes(path, bytes);
                        held.Add(new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
                        break;
                    case "the .trc held shut":
                        File.WriteAllBytes(path, bytes);
                        break;
                }
            }
            if (met == "the .trc held shut")
                foreach (var (trc, bytes) in trcs)
                {
                    File.WriteAllBytes(trc, bytes);
                    held.Add(new FileStream(trc, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
                }
        };
        var w = inside ? W(-1_000, 11_000) : W(2_500, 7_500);

        TraceStatsRead read;
        try     { read = await Read(e, w); }
        finally { foreach (var h in held) h.Dispose(); }

        Assert.Equal(2, passes);
        Assert.Single(e.ColdSegmentsForTest);
        AssertCounts(Count(a.Concat(b), w.FromNano, w.ToNano), read);
        AssertExact(read, w);
        Assert.Equal(0, e.StatsRebuildQueuedForTest);
    }

    /// <summary>
    /// A SECOND HANDOVER IN A ROW IS SAID, NOT CHASED. The merge under the first pass as above, and
    /// under the second, retention expires the merged segment: the read does not start a third time
    /// — a walk that restarts for as long as segments move has no bound — and says the window is
    /// unreadable; what it could not read is not counted, and nothing is queued.
    /// </summary>
    [Fact]
    public async Task A_second_handover_in_a_row_makes_the_window_unreadable()
    {
        string dir = Dir("handover-twice");
        SpanWriter.Write(dir, Corpus(5_000,                 seed: 1));
        SpanWriter.Write(dir, Corpus(5_000, firstMs: 5_000, seed: 2));
        var e = Open(dir, new TracesOptions { CompactionMinAge = TimeSpan.Zero });
        int passes = 0;
        e._aggregatePassForTest = name =>
        {
            if (name != nameof(TraceStorageEngine.GetAggregateStatsAsync)) return;
            if (++passes == 1) e.CompactSmallSegments();
            else               Assert.Equal(1, e.PruneAsync(TimeSpan.FromDays(1)).GetAwaiter().GetResult());   // the corpus is months old
        };
        var w = W(2_500, 7_500);

        var read = await Read(e, w);

        Assert.Equal(2, passes);
        Assert.Empty(e.ColdSegmentsForTest);
        Assert.True(read.Unreadable);
        Assert.False(read.Exact);
        Assert.Empty(read.Services);
        Assert.Equal(0, e.StatsRebuildQueuedForTest);
    }

    // ── A sidecar that does not pass what its release put in it ──────────────────

    /// <summary>
    /// A SIDECAR THIS RELEASE WRITES THAT FAILS ANY OF WHAT IT PUT IN IT IS UNREADABLE, AND REBUILT —
    /// never read as an older release's instead. Its version word (2) or its tail ("RDT2") says this
    /// release wrote it, and then it must pass all of it: the tail, the body ending exactly where the
    /// tail says the section starts, the head and the body under their checksums, the blocks by their
    /// length, under theirs. Each tear is one a lenient read would have believed some of:
    /// <list type="bullet">
    /// <item>"tail past the file": the tail's offset 60 MB beyond the end — and nothing sized by it;</item>
    /// <item>"a gap before the section, sealed": bytes between the body and a section that is whole in
    /// itself, taken under the body's checksum and the head resealed over it, as a writer with a bug
    /// would have — every checksum passes, and only the body's ending short of the section refuses it;</item>
    /// <item>"head range torn", "block range torn", "head garbage": unsealed — only a checksum can tell;</item>
    /// <item>"sum off by one", "block count huge", "blocks' length short of the blocks", "blocks' length
    /// past its blocks" (eight bytes more under the blocks' checksum: the walk ends short of the length):
    /// sealed, as a writer with a bug would have — each refused by its own check;</item>
    /// <item>"blocks' length past the file": 200 MB, under what a section may be — and nothing sized by
    /// it;</item>
    /// <item>"a service count that lost a bit": five services read as four would be a body of the same
    /// file, a service gone and the answer "exact" — the body must end where the section starts;</item>
    /// <item>"zeroed from inside the body to the end", "the tail's magic zeroed": version 2 with no tail —
    /// half a file this release wrote;</item>
    /// <item>"version 1 with the tail", "version 3 with the tail": the tail says this release, the
    /// version says otherwise;</item>
    /// <item>"version 3 without the tail": a later release's, or none's — not trusted at all;</item>
    /// <item>"body count huge": five hundred million services claimed — and nothing like it allocated.</item>
    /// </list>
    /// Each: the window unreadable, nothing of the segment counted, no block read, the segment queued —
    /// and the rebuild writes the bytes the writer wrote, which read exact.
    /// </summary>
    [Theory]
    [InlineData("tail past the file")]
    [InlineData("a gap before the section, sealed")]
    [InlineData("head range torn")]
    [InlineData("block range torn")]
    [InlineData("head garbage")]
    [InlineData("sum off by one")]
    [InlineData("block count huge")]
    [InlineData("blocks' length past the file")]
    [InlineData("blocks' length short of the blocks")]
    [InlineData("blocks' length past its blocks")]
    [InlineData("a service count that lost a bit")]
    [InlineData("zeroed from inside the body to the end")]
    [InlineData("the tail's magic zeroed")]
    [InlineData("version 1 with the tail")]
    [InlineData("version 3 with the tail")]
    [InlineData("version 3 without the tail")]
    [InlineData("body count huge")]
    public async Task A_sidecar_this_release_writes_that_fails_what_it_put_in_it_is_unreadable_and_rebuilt(string tear)
    {
        string dir = Dir("tear");
        var    all = Corpus(12_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        byte[] written = File.ReadAllBytes(StatsOf(trc));
        byte[] torn    = (byte[])written.Clone();
        var    l       = LayoutOf(torn);
        var    w       = W(1_000, 9_000);
        Assert.Equal(5, l.Services);

        switch (tear)
        {
            case "tail past the file":                            // far enough that a body read sized by it would rent 64 MB
                BinaryPrimitives.WriteInt64LittleEndian(torn.AsSpan(torn.Length - 12), torn.Length + 60L * 1024 * 1024);
                break;
            case "a gap before the section, sealed":
            {
                // Eight bytes no writer puts between the body and a section that is itself whole — taken
                // under the body's checksum, and the head resealed over that: every checksum passes and
                // the five entries parse; only the last one ending short of the section tells.
                var gapped = new byte[torn.Length + 8];
                torn.AsSpan(0, l.SectionAt).CopyTo(gapped);
                gapped.AsSpan(l.SectionAt, 8).Fill(0xAB);
                torn.AsSpan(l.SectionAt).CopyTo(gapped.AsSpan(l.SectionAt + 8));
                BinaryPrimitives.WriteInt64LittleEndian(gapped.AsSpan(gapped.Length - 12), l.SectionAt + 8L);
                var g = LayoutOf(gapped);
                BinaryPrimitives.WriteUInt32LittleEndian(gapped.AsSpan(g.BodyCrcAt), Crc32c.Append(0, gapped.AsSpan(0, g.SectionAt)));
                ResealHead(gapped);
                torn = gapped;
                break;
            }
            case "head range torn":
                BinaryPrimitives.WriteInt64LittleEndian(torn.AsSpan(l.SectionAt + 4),  _baseNano + 5_000 * Ms);
                BinaryPrimitives.WriteInt64LittleEndian(torn.AsSpan(l.SectionAt + 12), _baseNano + 7_000 * Ms);
                break;
            case "block range torn":
                BinaryPrimitives.WriteInt64LittleEndian(torn.AsSpan(l.BlocksAt + 16), _baseNano + 500 * Ms);
                break;
            case "head garbage":
                new Random(42).NextBytes(torn.AsSpan(l.SectionAt, l.HeadEnd - l.SectionAt));
                break;
            case "sum off by one":
            {
                var at  = torn.AsSpan(l.SectionAt + 20, 16);
                var sum = new Int128(BinaryPrimitives.ReadUInt64LittleEndian(at[8..]), BinaryPrimitives.ReadUInt64LittleEndian(at)) + 1;
                BinaryPrimitives.WriteUInt64LittleEndian(at, (ulong)sum);
                BinaryPrimitives.WriteUInt64LittleEndian(at[8..], (ulong)(sum >> 64));
                ResealHead(torn);
                break;
            }
            case "block count huge":
                BinaryPrimitives.WriteUInt32LittleEndian(torn.AsSpan(l.BlockCountAt), uint.MaxValue);
                ResealHead(torn);
                break;
            case "blocks' length past the file":
                // Under the 256 MiB a section may be: a read sized by it would rent 200 MB.
                BinaryPrimitives.WriteInt64LittleEndian(torn.AsSpan(l.BlocksLengthAt), 200L * 1024 * 1024);
                ResealHead(torn);
                break;
            case "blocks' length short of the blocks":
            {
                // As a writer of the shorter length would have sealed it: the head, and the blocks'
                // checksum right after that length. The blocks' last bytes are then past it — bytes this
                // release does not read — and the walk of three blocks runs out before its third ends.
                int shortLength = l.BlocksEnd - l.BlocksAt - 40;
                BinaryPrimitives.WriteInt64LittleEndian(torn.AsSpan(l.BlocksLengthAt), shortLength);
                ResealHead(torn);
                BinaryPrimitives.WriteUInt32LittleEndian(torn.AsSpan(l.BlocksAt + shortLength),
                    Crc32c.Append(0, torn.AsSpan(l.BlocksAt, shortLength)));
                break;
            }
            case "blocks' length past its blocks":
            {
                // Eight zero bytes more under the blocks' length and their checksum, sealed as a writer
                // would seal them: every byte passes its checksum, and the walk of the blocks ends
                // eight bytes short of the length it was given.
                int    blocksLength = l.BlocksEnd - l.BlocksAt;
                byte[] grown        = new byte[torn.Length + 8];
                torn.AsSpan(0, l.BlocksEnd).CopyTo(grown);
                BinaryPrimitives.WriteUInt32LittleEndian(grown.AsSpan(l.BlocksEnd + 8),
                    Crc32c.Append(0, grown.AsSpan(l.BlocksAt, blocksLength + 8)));
                torn.AsSpan(l.BlocksEnd + 4).CopyTo(grown.AsSpan(l.BlocksEnd + 12));   // the tail
                torn = grown;
                BinaryPrimitives.WriteInt64LittleEndian(torn.AsSpan(l.BlocksLengthAt), blocksLength + 8);
                ResealHead(torn);
                break;
            }
            case "a service count that lost a bit":
                torn[6] ^= 0x01;                                    // 5 → 4
                break;
            case "zeroed from inside the body to the end":
                torn.AsSpan(l.SectionAt / 2).Clear();
                break;
            case "the tail's magic zeroed":
                torn.AsSpan(torn.Length - 4).Clear();
                break;
            case "version 1 with the tail":
                BinaryPrimitives.WriteUInt16LittleEndian(torn.AsSpan(4), 1);
                break;
            case "version 3 with the tail":
                BinaryPrimitives.WriteUInt16LittleEndian(torn.AsSpan(4), 3);
                break;
            case "version 3 without the tail":
                torn = torn[..l.SectionAt];
                BinaryPrimitives.WriteUInt16LittleEndian(torn.AsSpan(4), 3);
                break;
            case "body count huge":
                BinaryPrimitives.WriteUInt32LittleEndian(torn.AsSpan(6), 500_000_000);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(tear), tear, null);
        }
        File.WriteAllBytes(StatsOf(trc), torn);

        var e = Open(dir);
#pragma warning disable xUnit1031 // synchronous ON PURPOSE: the per-thread counter must see the whole read
        // The first read too, pools cold: a buffer sized by the tear and returned to the pool would
        // not show in the second — and would stay in the pool for the process's life.
        long a0        = GC.GetAllocatedBytesForCurrentThread();
        e.GetWindowStatsAsync(w.From, w.To).GetAwaiter().GetResult();
        long firstRead = GC.GetAllocatedBytesForCurrentThread() - a0;
        long a1        = GC.GetAllocatedBytesForCurrentThread();
        var  read      = e.GetWindowStatsAsync(w.From, w.To).GetAwaiter().GetResult();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - a1;
#pragma warning restore xUnit1031
        _out.WriteLine($"{tear}: first read {firstRead:N0} B, then {allocated:N0} B allocated, unreadable={read.Unreadable}");
        Assert.True(firstRead < 4 * 1024 * 1024, $"{tear}: the first read allocated {firstRead:N0} B — something was sized by the tear");
        Assert.True(allocated < 256 * 1024, $"{tear}: the read allocated {allocated:N0} B");

        Assert.True(read.Unreadable, tear);
        Assert.False(read.Exact);
        Assert.Empty(read.Services);
        Assert.Equal(0, read.OutsideAtMost);
        Assert.Equal(0, BlockReads());
        Assert.Equal(1, e.StatsRebuildQueuedForTest);

        Assert.True(e.RebuildNextStatsSidecar());
        Assert.Equal(written, File.ReadAllBytes(StatsOf(trc)));
        var after = await Read(e, w);
        AssertCounts(Count(all, w.FromNano, w.ToNano), after);
        AssertExact(after, w);
    }

    /// <summary>
    /// A TORN HEAD MAKES A SEGMENT INSIDE THE WINDOW UNREADABLE TOO. Inside, the body is the answer
    /// and the head gives its sums and its range — the blocks are not walked, so nothing adds them up:
    /// a head whose checksum fails, or one sealed over a value no writer could have written (a sum past
    /// its spans × their longest duration, a block count or a blocks' length the bytes after the head
    /// cannot hold), is no answer: the window unreadable, nothing of the segment counted — not the body
    /// "exact without sums" — and the segment queued first.
    /// </summary>
    [Theory]
    [InlineData("one bit")]
    [InlineData("sum past its spans, sealed")]
    [InlineData("block count past the bytes, sealed")]
    [InlineData("blocks' length past the bytes, sealed")]
    public async Task A_torn_head_makes_a_segment_inside_the_window_unreadable_too(string tear)
    {
        string dir = Dir("tear-inside");
        var    all = Corpus(6_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        byte[] written = File.ReadAllBytes(StatsOf(trc));
        byte[] torn    = (byte[])written.Clone();
        var    l       = LayoutOf(torn);
        int    sum0    = l.SectionAt + 20;                         // the first service's sum: low, then high
        switch (tear)
        {
            case "one bit":
                torn[sum0] ^= 0x01;
                break;
            case "sum past its spans, sealed":
                BinaryPrimitives.WriteUInt64LittleEndian(torn.AsSpan(sum0),     ulong.MaxValue);
                BinaryPrimitives.WriteInt64LittleEndian (torn.AsSpan(sum0 + 8), long.MaxValue / 2);
                ResealHead(torn);
                break;
            case "block count past the bytes, sealed":             // the sums themselves untouched
                BinaryPrimitives.WriteUInt32LittleEndian(torn.AsSpan(l.BlockCountAt), uint.MaxValue);
                ResealHead(torn);
                break;
            case "blocks' length past the bytes, sealed":
                BinaryPrimitives.WriteInt64LittleEndian(torn.AsSpan(l.BlocksLengthAt), l.BlocksEnd - l.BlocksAt + 1);
                ResealHead(torn);
                break;
        }
        File.WriteAllBytes(StatsOf(trc), torn);
        var e = Open(dir);
        var w = W(-1_000, 10_000);

        var read = await Read(e, w);

        Assert.True(read.Unreadable, tear);
        Assert.Empty(read.Services);
        Assert.Equal(1, e.StatsRebuildQueuedForTest);

        Assert.True(e.RebuildNextStatsSidecar());
        Assert.Equal(written, File.ReadAllBytes(StatsOf(trc)));
        var after = await Read(e, w);
        AssertCounts(Count(all, w.FromNano, w.ToNano), after);
        AssertExact(after, w);
    }

    /// <summary>
    /// WHAT A LATER RELEASE PUTS BETWEEN THE BLOCKS AND THE TAIL IS NEITHER READ NOR TRUSTED. The head
    /// says how long the blocks are, and their checksum follows them: what lies after that — nothing, as
    /// this release writes the file; a later release's section, of any length — is left alone. Across
    /// an edge and inside the window the read is exact, reading only the blocks the edges cut, and
    /// nothing is queued: the file is one this release writes, and it passes.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(37)]
    [InlineData(4_096)]
    public async Task What_a_later_release_puts_after_the_blocks_is_neither_read_nor_trusted(int extra)
    {
        string dir = Dir("after-blocks");
        var    all = Corpus(12_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        byte[] written = File.ReadAllBytes(StatsOf(trc));
        var    l       = LayoutOf(written);
        int    tailAt  = written.Length - 12;
        Assert.Equal(l.BlocksEnd + 4, tailAt);                     // nothing there, as this release writes it

        var later = new byte[written.Length + extra];
        written.AsSpan(0, tailAt).CopyTo(later);
        new Random(extra).NextBytes(later.AsSpan(tailAt, extra));  // a later release's: anything
        written.AsSpan(tailAt).CopyTo(later.AsSpan(tailAt + extra)); // the tail, the section where it was
        File.WriteAllBytes(StatsOf(trc), later);
        var e = Open(dir);

        foreach (var (w, blocks) in new[] { (W(1_000, 9_000), 2), (W(-1_000, 13_000), 0) })
        {
            ForgetBlockReads();
            var read = await Read(e, w);
            AssertCounts(Count(all, w.FromNano, w.ToNano), read);
            AssertExact(read, w);
            Assert.Equal(blocks, BlockReads());
        }
        Assert.Equal(0, e.StatsRebuildQueuedForTest);
    }

    /// <summary>
    /// A SERVICE EVERY SPAN OF WHICH LASTS <c>long.MaxValue</c> IS READ, AND NOT REBUILT FOR EVER. A span
    /// that starts at 0 and ends at 2⁶³ − 1 is taken in as it is (OTLP, protobuf and JSON), and lasts
    /// that long. The body has always written such a service's shortest duration as 0 — the mark of "no
    /// span" — where the blocks carry the value; the check that the blocks add up to the body compares
    /// as the writer writes, so the sidecar passes: the window is exact across an edge, nothing is
    /// queued, and nothing is rebuilt into the same bytes every ten minutes. The answer says 0 for that
    /// service's shortest duration either way — inside the window from the body, across an edge as
    /// every answer says a minimum no span came under — as every release's read has.
    /// </summary>
    [Fact]
    public async Task A_service_whose_every_span_lasts_long_MaxValue_is_read_and_not_rebuilt()
    {
        string dir = Dir("longest");
        var    all = Corpus(12_000, duration: i => i % Spellings.Length == 1 ? long.MaxValue : Durations[i % Durations.Length]);
        Assert.All(all.Where(s => s.ServiceName == "ledger"), s => Assert.Equal(long.MaxValue, s.DurationNanos));
        SpanWriter.Write(dir, all);
        var e = Open(dir);

        var across = W(1_000, 9_000);
        var read   = await Read(e, across);
        var cut    = Count(all, across.FromNano, across.ToNano);
        cut["ledger"].Min = 0;                                     // the answer's word for a minimum nothing came under
        AssertCounts(cut, read);
        AssertExact(read, across);
        Assert.Equal(2, BlockReads());

        var inside = W(-1_000, 13_000);
        var body   = await Read(e, inside);
        var want   = Count(all, inside.FromNano, inside.ToNano);
        want["ledger"].Min = 0;                                    // the body's word for it
        AssertCounts(want, body);
        AssertExact(body, inside);

        Assert.Equal(0, e.StatsRebuildQueuedForTest);
        Assert.Null(e.NextStatsRebuildIn());
    }

    /// <summary>
    /// … AND ITS 0 IS NOT THE SHORTEST OF A WINDOW THAT HOLDS ANOTHER SEGMENT TOO (#189). The body's 0
    /// for such a service is the writer's mark of none; read as a duration, it would be the shortest
    /// of every window over the whole of that segment and any other span of the service. Its duration
    /// sum — spans × long.MaxValue — says every span lasts that long: the shortest is the other
    /// spans', whether they are read from another body or from the blocks an edge cuts. A body whose
    /// 0 is a span's own — some spans of the service last 0, the others long.MaxValue — keeps it: its
    /// sum is not every span that long.
    /// </summary>
    [Fact]
    public async Task A_service_whose_every_span_lasts_long_MaxValue_leaves_the_shortest_to_its_other_spans()
    {
        string dir     = Dir("longest-and-another");
        var    longest = Corpus(12_000, duration: i => i % Spellings.Length == 1 ? long.MaxValue : Durations[i % Durations.Length]);
        var    another = Corpus(12_000, firstMs: 50_000, seed: 2);
        var    mixed   = Corpus(12_000, firstMs: 100_000, seed: 3,
                                duration: i => i % Spellings.Length != 1 ? Durations[i % Durations.Length] : i % 2 == 0 ? 0 : long.MaxValue);
        SpanWriter.Write(dir, longest);
        SpanWriter.Write(dir, another);
        SpanWriter.Write(dir, mixed);
        var e   = Open(dir);
        var all = longest.Concat(another).Concat(mixed).ToList();

        // Two bodies, then a body and a segment an edge cuts: the other segment's shortest, never the
        // mark of none. Then a body whose 0 is a span's own, beside another: 0.
        foreach (var (w, shortest) in new[] { (W(-1_000, 70_000), 1_000L), (W(-1_000, 55_000), 1_000L), (W(40_000, 120_000), 0L) })
        {
            var read = await Read(e, w);
            var want = Count(all, w.FromNano, w.ToNano);
            Assert.Equal(shortest, want["ledger"].Min);
            AssertCounts(want, read);
            AssertExact(read, w);
        }
        Assert.Equal(0, e.StatsRebuildQueuedForTest);
    }

    // ── Merges, rebuilds and the rollback's reader ─────────────────────────────

    /// <summary>
    /// A MERGE WRITES THE SECTION THE WRITER AND THE REBUILD WOULD. Three sources — all format 2, or
    /// one of them an older release's — merged by the streaming merge and by the materialising one:
    /// the merged sidecar is byte for byte the one rebuilt from the merged spans (nothing merges
    /// sidecars, so a format-1 source cannot leave a hole), and a window across the merged segment is
    /// exact, reading two blocks at most.
    /// </summary>
    [Theory]
    [InlineData(true,  false)]
    [InlineData(true,  true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_merge_writes_the_section_the_writer_and_the_rebuild_would(bool streaming, bool format1Source)
    {
        string dir = Dir("merge");
        var    a   = Corpus(5_000,                  seed: 1);
        var    b   = Corpus(5_000, firstMs: 5_000,  seed: 2);
        var    c   = Corpus(5_000, firstMs: 10_000, seed: 3);
        SpanWriter.Write(dir, a);
        string middle = SpanWriter.Write(dir, b).FilePath;
        SpanWriter.Write(dir, c);
        if (format1Source) MakeFormat1(middle);

        var e = Open(dir, new TracesOptions { CompactionMinAge = TimeSpan.Zero, StreamingCompaction = streaming });
        e.CompactSmallSegments();
        var merged = Assert.Single(e.ColdSegmentsForTest);

        string rebuiltPath = Path.Combine(_root, $"rebuilt-{streaming}-{format1Source}.stats");
        using (var rebuilt = SpanReader.RebuildStats(merged.FilePath, CancellationToken.None))
            rebuilt.WriteTo(rebuiltPath);
        Assert.Equal(File.ReadAllBytes(rebuiltPath), File.ReadAllBytes(StatsOf(merged.FilePath)));

        var w    = W(2_500, 12_500);
        var read = await Read(e, w);
        AssertCounts(Count(a.Concat(b).Concat(c), w.FromNano, w.ToNano), read);
        AssertExact(read, w);
        Assert.InRange(BlockReads(), 1, 2);
    }

    /// <summary>
    /// THE ROLLBACK'S READER READS A FORMAT-2 SIDECAR AS ITS OWN. <c>RolledBackReadStats</c> is
    /// <c>SpanReader.ReadStats</c> as the release before this one shipped it (42f09136), frozen in
    /// this class: over a format-2 file it returns, entry for entry, what it returns over the
    /// format-1 file of the same spans — the body and nothing after it. And the branch's own
    /// <c>ReadStats</c> returns what the frozen copy does over both, so a change to it that a
    /// rolled-back build would not share is a failure here, not a surprise after a release.
    /// </summary>
    [Fact]
    public void The_rollback_s_reader_reads_a_format_2_sidecar_as_its_own()
    {
        string dir  = Dir("rollback-reader");
        var    all  = Corpus(12_000);
        string trc  = SpanWriter.Write(dir, all).FilePath;

        var asTwo     = RolledBackReadStats(trc);
        var branchTwo = SpanReader.ReadStats(trc);
        MakeFormat1(trc);
        var asOne     = RolledBackReadStats(trc);
        var branchOne = SpanReader.ReadStats(trc);

        Assert.Equal(5, asTwo.Count);
        AssertSameStats(asOne, asTwo);
        AssertSameStats(asTwo, branchTwo);
        AssertSameStats(asOne, branchOne);
        Assert.Equal(all.Count, asTwo.Sum(s => (long)s.SpanCount));

        static void AssertSameStats(List<ServiceSegmentStats> want, List<ServiceSegmentStats> got)
        {
            Assert.Equal(want.Count, got.Count);
            for (int i = 0; i < want.Count; i++)
            {
                Assert.Equal(want[i].ServiceName,      got[i].ServiceName);
                Assert.Equal(want[i].SpanCount,        got[i].SpanCount);
                Assert.Equal(want[i].ErrorCount,       got[i].ErrorCount);
                Assert.Equal(want[i].MinDurationNanos, got[i].MinDurationNanos);
                Assert.Equal(want[i].MaxDurationNanos, got[i].MaxDurationNanos);
                Assert.Equal(want[i].Buckets,          got[i].Buckets);
            }
        }
    }

    // ── The two methods, the default, the wire ──────────────────────────────────

    /// <summary>
    /// THE OLD METHOD IS THE NEW ONE'S SERVICES — the same object while memoised, so the two callers
    /// of one window share one pass and can never disagree.
    /// </summary>
    [Fact]
    public async Task The_old_method_answers_the_new_one_s_services()
    {
        string dir = Dir("old-method");
        SpanWriter.Write(dir, Corpus(12_000));
        var e = Open(dir);
        e._aggregateMemoTicks = Stopwatch.Frequency * 60;
        var w = W(1_000, 9_000);

        var read = await Read(e, w);
        Assert.Same(read.Services, await e.GetAggregateStatsAsync(w.From, w.To));
    }

    private sealed class WholeSegmentsOnly(IReadOnlyList<ServiceSegmentStats> whole) : ITraceStatsProvider
    {
        public Task<IReadOnlyList<ServiceSegmentStats>> GetAggregateStatsAsync(
            DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) => Task.FromResult(whole);
    }

    /// <summary>
    /// A PROVIDER THAT ONLY HAS WHOLE-SEGMENT TOTALS SAYS SO — the interface's default: every span
    /// counted possibly outside (per service, its whole count), the window covered unbounded, no
    /// sums. Never exact, and never 0 where nothing was proved.
    /// </summary>
    [Fact]
    public async Task A_provider_with_only_whole_segments_says_so()
    {
        ITraceStatsProvider provider = new WholeSegmentsOnly(
        [
            new ServiceSegmentStats { ServiceName = "billing", SpanCount = 7, ErrorCount = 1, Buckets = new uint[HistogramBuckets.Count] },
            new ServiceSegmentStats { ServiceName = "ledger",  SpanCount = 5, Buckets = new uint[HistogramBuckets.Count] },
        ]);

        var read = await provider.GetWindowStatsAsync(Base, Base.AddMinutes(5));

        Assert.False(read.Exact);
        Assert.False(read.Unreadable);
        Assert.Equal(12, read.OutsideAtMost);
        Assert.Equal(new uint[] { 7, 5 }, read.Services.Select(s => s.OutsideAtMost));
        Assert.All(read.Services, s => Assert.Null(s.DurationSumNanos));
        Assert.Equal(long.MinValue, read.CoveredFromNano);
        Assert.Equal(long.MaxValue, read.CoveredToNano);

        var wire = SpanReadDto.From(read);
        Assert.False(wire.Exact);
        Assert.Equal(12, wire.OutsideAtMost);
        Assert.Null(wire.CoveredFromMs);
        Assert.Null(wire.CoveredToMs);
    }

    /// <summary>
    /// THE WIRE'S COVERED WINDOW NEVER SHRINKS: nanoseconds to milliseconds, the start floored and the
    /// end ceiled — negative ones included — so a client is never told less than was counted.
    /// </summary>
    [Theory]
    [InlineData(0L,          2_000_000L, 0L,  2L)]
    [InlineData(1_500_000L,  1_000_001L, 1L,  2L)]
    [InlineData(-1_500_000L, -1_000_000L, -2L, -1L)]
    [InlineData(-1L,         -1L,        -1L, 0L)]
    public void The_wire_s_covered_window_never_shrinks(long fromNano, long toNano, long fromMs, long toMs)
    {
        var wire = SpanReadDto.From(new TraceStatsRead([], fromNano, toNano, OutsideAtMost: 0, Unreadable: false));
        Assert.True(wire.Exact);
        Assert.Equal(fromMs, wire.CoveredFromMs);
        Assert.Equal(toMs,   wire.CoveredToMs);
    }

    // ── What a read costs ───────────────────────────────────────────────────────

    /// <summary>
    /// A WINDOW CUT TWICE ALLOCATES PER SERVICE, NOT PER SPAN. Twelve thousand spans, both edges
    /// mid-block, the memo off: the two cut blocks are read into pooled buffers and walked without a
    /// record or a string per span. Printed, and bounded far above what it is.
    /// </summary>
    [Fact]
    public async Task A_window_cut_twice_allocates_per_service_not_per_span()
    {
        string dir = Dir("alloc");
        SpanWriter.Write(dir, Corpus(12_000));
        var e = Open(dir);
        var w = W(1_000, 9_000);
        for (int i = 0; i < 3; i++) await Read(e, w);              // pools and the JIT

#pragma warning disable xUnit1031 // synchronous ON PURPOSE: the per-thread counter must see the whole read
        ForgetBlockReads();
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        var  t0 = Stopwatch.GetTimestamp();
        var  read = e.GetWindowStatsAsync(w.From, w.To).GetAwaiter().GetResult();
        var  elapsed = Stopwatch.GetElapsedTime(t0);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - a0;
#pragma warning restore xUnit1031

        _out.WriteLine($"window cut twice: {allocated:N0} B, {elapsed.TotalMilliseconds:N2} ms, {BlockReads()} blocks read, {read.Services.Count} services");
        Assert.True(read.Exact);
        Assert.Equal(2, BlockReads());
        Assert.True(allocated < 32 * 1024, $"the read allocated {allocated:N0} B");
    }
}
