using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Ameto.Core;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using K4os.Compression.LZ4;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// D2, what a window read meets that is not as written: a store where every segment reaches into
/// the future, a caller that goes, a sidecar body or section that is not the one written, a cut
/// block whose content is torn, a sidecar another program holds, a cold tier that is short.
/// </summary>
public sealed partial class TraceWindowStatsTests
{
    private const int MiB = 1024 * 1024;

    // ── What one read may cost ──────────────────────────────────────────────────

    /// <summary>
    /// A READ DECOMPRESSES NO MORE CUT BLOCKS THAN ITS BUDGET, AND SAYS THE REST. Twenty segments, each
    /// a hundred spans between half an hour and ten minutes ago and ONE a year from now — a host whose
    /// clock is ahead puts such a span in every flush — so each segment is one block whose range reaches
    /// past now, and every recent window cuts it, to add nothing. The window "the last five minutes"
    /// decompresses sixteen of those blocks (the budget, which docs/CONFIGURATION.md names) and counts
    /// the other four whole from their section entries: their spans possibly outside, the window covered
    /// widened to them — and NOT unreadable, since nothing of them is missing.
    /// </summary>
    [Fact]
    public async Task A_read_decompresses_no_more_cut_blocks_than_its_budget_and_says_the_rest()
    {
        Assert.Equal(16, StatsSidecar.MaxCutBlocksPerRead);
        const int Segments = 16 + 4, Past = 100;
        long nowMs    = 3_600_000;
        long futureMs = nowMs + 365L * 24 * 3_600_000;
        string dir = Dir("budget");
        for (int i = 0; i < Segments; i++)
            SpanWriter.Write(dir, Corpus(Past + 1, seed: (ulong)i + 1,
                startMs: k => k < Past ? nowMs - 1_800_000 + i * 50_000 + k * 1_000 : futureMs));
        var e = Open(dir);
        var w = W(nowMs - 300_000, nowMs);

        var read = await Read(e, w);

        Assert.Equal(16, BlockReads());
        Assert.False(read.Unreadable);
        Assert.False(read.Exact);
        Assert.Equal(4L * (Past + 1), read.OutsideAtMost);
        Assert.Equal(4L * (Past + 1), read.Services.Sum(s => (long)s.SpanCount));
        Assert.Equal(read.OutsideAtMost, read.Services.Sum(s => (long)s.OutsideAtMost));
        Assert.Equal(_baseNano + futureMs * Ms, read.CoveredToNano);
        Assert.True(read.CoveredFromNano < w.FromNano);
        Assert.Equal(0, e.StatsRebuildQueuedForTest);
    }

    /// <summary>
    /// A READ THAT STARTS OVER HAS ONLY WHAT IS LEFT OF ITS BUDGET. Ten segments over the same twelve
    /// seconds: a window inside them cuts two blocks of each — twenty, past the budget. As the first
    /// pass begins, the segment its walk reaches last vanishes (its files gone, the snapshot without
    /// it), so the walk meets it unlisted and starts over from the snapshot that does not list it: the
    /// sixteen blocks the first pass decompressed are the read's, and the second decompresses none —
    /// not sixteen more — and counts every cut block of its nine segments whole, and says so.
    /// </summary>
    [Fact]
    public async Task A_read_that_starts_over_has_only_what_is_left_of_its_budget()
    {
        Assert.Equal(16, StatsSidecar.MaxCutBlocksPerRead);
        string dir = Dir("budget-handover");
        for (int i = 0; i < 10; i++) SpanWriter.Write(dir, Corpus(12_000, firstMs: i, seed: (ulong)i + 1));
        var e    = Open(dir);
        var last = e.ColdSegmentsForTest[^1];
        int passes = 0;
        e._aggregatePassForTest = _ =>
        {
            if (++passes != 1) return;
            File.Delete(last.FilePath);
            File.Delete(StatsOf(last.FilePath));
            e.MeetMissingSegmentFileForTest(last);   // no Assert inside the read
        };
        var w = W(1_000, 9_000);

        var read = await Read(e, w);

        Assert.Equal(2, passes);
        Assert.Equal(9, e.ColdSegmentsForTest.Length);
        Assert.Equal(16, BlockReads());
        Assert.Equal(9L * (12_000 - SpanWriter.BlockSize), read.OutsideAtMost);   // the first and last block of each, whole
        Assert.False(read.Exact);
    }

    /// <summary>
    /// WHAT ONE CUT BLOCK COSTS — a full block of 4 096 spans, each with eight attributes as an
    /// ordinary OTel server span carries them, and the same block without: both edges of the window in
    /// the block, so each read decompresses and walks it once (twice over: to prove it whole, then to
    /// add). Printed for the report; held to the one block a read.
    /// </summary>
    [Fact]
    public async Task What_one_cut_block_costs_with_attributes_and_without()
    {
        foreach (bool attributes in new[] { true, false })
        {
            string dir   = Dir(attributes ? "cost-attributes" : "cost-plain");
            var    spans = Corpus(SpanWriter.BlockSize, seed: attributes ? 1UL : 2UL);
            if (attributes) spans = spans.Select(WithAttributes).ToList();
            string trc = SpanWriter.Write(dir, spans).FilePath;
            var e = Open(dir);
            var w = W(1_000, 2_000);
            for (int i = 0; i < 5; i++) await Read(e, w);         // pools and the JIT
            ForgetBlockReads();

            const int Reads = 40;
            var ms = new double[Reads];
            for (int i = 0; i < Reads; i++)
            {
                long t0   = Stopwatch.GetTimestamp();
                var  read = await Read(e, w);
                ms[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                Assert.True(read.Exact);
            }
            Array.Sort(ms);
            _out.WriteLine($"{(attributes ? "with 8 attributes" : "no attributes    ")}: one cut block of {SpanWriter.BlockSize} spans, "
                         + $"median {ms[Reads / 2]:N3} ms, p90 {ms[Reads * 9 / 10]:N3} ms; segment {new FileInfo(trc).Length:N0} B");
            Assert.Equal(Reads, BlockReads());
        }

        static SpanRecord WithAttributes(SpanRecord s) => new()
        {
            TraceId = s.TraceId, SpanId = s.SpanId, ParentSpanId = s.ParentSpanId,
            StartTimeUnixNano = s.StartTimeUnixNano, DurationNanos = s.DurationNanos,
            Name = s.Name, ServiceName = s.ServiceName, Kind = s.Kind, Status = s.Status, HttpStatusCode = 200,
            Attributes = new Dictionary<string, object?>
            {
                ["http.request.method"]       = "GET",
                ["http.route"]                = "/orders/{id}",
                ["http.response.status_code"] = 200L,
                ["url.path"]                  = $"/orders/{s.SpanId}",
                ["server.address"]            = "orders.internal",
                ["network.peer.address"]      = "10.0.12.7",
                ["user_agent.original"]       = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36",
                ["thread.name"]               = "worker-7",
            },
        };
    }

    // ── A caller that goes ──────────────────────────────────────────────────────

    private static Task Call(TraceStorageEngine e, string method, Window w, CancellationToken ct) => method switch
    {
        "window"    => e.GetWindowStatsAsync(w.From, w.To, ct),
        "aggregate" => e.GetAggregateStatsAsync(w.From, w.To, ct),
        "graph"     => e.GetServiceGraphAsync(w.From, w.To, ct),
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, null),
    };

    /// <summary>
    /// A READ WHOSE CALLER HAS GONE BEFORE IT STARTS IS CANCELLED AND MAKES NO PASS — the new method,
    /// the old one the alert rules call, and the service graph whose nodes are a window read. Over a
    /// window no segment reaches, where nothing in the walk would notice the token: only the check
    /// before it.
    /// </summary>
    [Theory]
    [InlineData("window")]
    [InlineData("aggregate")]
    [InlineData("graph")]
    public async Task A_read_whose_caller_has_gone_before_it_starts_makes_no_pass(string method)
    {
        string dir = Dir("cancel-before");
        SpanWriter.Write(dir, Corpus(3_000));
        var e = Open(dir);
        int passes = 0;
        e._aggregatePassForTest = _ => passes++;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(e, method, W(100_000, 200_000), cts.Token));
        Assert.Equal(0, passes);
    }

    /// <summary>
    /// A READ WHOSE CALLER GOES DURING THE WALK STOPS AT THE NEXT SEGMENT — through all three methods.
    /// Two segments inside the window: the caller goes as the first one's sidecar is opened, and the
    /// second's is missing, so a walk that went on would queue it for a rebuild. Neither has a block to
    /// cut: only the walk's own check, at the next segment, can stop it — not one made before the walk.
    /// </summary>
    [Theory]
    [InlineData("window")]
    [InlineData("aggregate")]
    [InlineData("graph")]
    public async Task A_read_whose_caller_goes_during_the_walk_stops_at_the_next_segment(string method)
    {
        string dir = Dir("cancel-walk");
        SpanWriter.Write(dir, Corpus(3_000,                  seed: 1));
        SpanWriter.Write(dir, Corpus(3_000, firstMs: 10_000, seed: 2));
        var e = Open(dir);
        File.Delete(StatsOf(e.ColdSegmentsForTest[1].FilePath));   // the one the walk reaches second
        string first = StatsOf(e.ColdSegmentsForTest[0].FilePath);
        using var cts = new CancellationTokenSource();
        int opened = 0;
        StatsSidecar._afterSidecarOpenForTest = path =>
        {
            if (!string.Equals(path, first, StringComparison.OrdinalIgnoreCase)) return;
            Interlocked.Increment(ref opened);
            cts.Cancel();
        };
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(e, method, W(-1_000, 20_000), cts.Token));
            Assert.Equal(1, opened);
            Assert.Equal(0, e.StatsRebuildQueuedForTest);
        }
        finally { StatsSidecar._afterSidecarOpenForTest = null; }
    }

    /// <summary>
    /// A READ WHOSE CALLER GOES BETWEEN TWO CUT BLOCKS DECOMPRESSES NO SECOND: one segment, both edges
    /// mid-block, the caller gone once the first block is read.
    /// </summary>
    [Fact]
    public async Task A_read_whose_caller_goes_between_two_cut_blocks_decompresses_no_second()
    {
        string dir = Dir("cancel-cut");
        SpanWriter.Write(dir, Corpus(12_000));
        var e = Open(dir);
        using var cts = new CancellationTokenSource();
        _onBlockRead = cts.Cancel;
        try
        {
            var w = W(1_000, 9_000);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => e.GetWindowStatsAsync(w.From, w.To, cts.Token));
            Assert.Equal(1, BlockReads());
        }
        finally { _onBlockRead = null; }
    }

    // ── A body that is not the one written ────────────────────────────────────────

    /// <summary>Where the first service's entry of a sidecar's body is.</summary>
    private static (int NameAt, int NameLen, int ErrorsAt, int MinAt, int BucketsAt) FirstBodyEntry(byte[] stats)
    {
        int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(stats.AsSpan(10));
        int nameAt  = 12;
        int spansAt = nameAt + nameLen;
        return (nameAt, nameLen, spansAt + 4, spansAt + 8, spansAt + 24);
    }

    /// <summary>
    /// A BODY THAT IS NOT THE ONE ITS HEAD WAS WRITTEN OVER IS UNREADABLE, AND REBUILT. Inside the
    /// window the body is the answer, said to be exact; each tear here keeps the body's shape — errors
    /// no more than spans, buckets adding up to them — so nothing but the checksum the head keeps of
    /// the body can tell: an error fewer, a span moved to the next bucket, the shortest duration a
    /// nanosecond longer, a letter of a name. The window is unreadable, inside and across an edge, and
    /// nothing of the segment is counted; the segment is queued, and the rebuild writes the sidecar back.
    /// </summary>
    [Theory]
    [InlineData("an error fewer")]
    [InlineData("a span moved to the next bucket")]
    [InlineData("the shortest duration longer")]
    [InlineData("a letter of a name")]
    public async Task A_body_not_the_one_its_head_was_written_over_is_unreadable_and_rebuilt(string tear)
    {
        string dir = Dir("body-torn");
        var    all = Corpus(6_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        byte[] written = File.ReadAllBytes(StatsOf(trc));
        byte[] torn    = (byte[])written.Clone();
        var    at      = FirstBodyEntry(torn);
        switch (tear)
        {
            case "an error fewer":
            {
                uint errors = BinaryPrimitives.ReadUInt32LittleEndian(torn.AsSpan(at.ErrorsAt));
                Assert.True(errors > 0);
                BinaryPrimitives.WriteUInt32LittleEndian(torn.AsSpan(at.ErrorsAt), errors - 1);
                break;
            }
            case "a span moved to the next bucket":
            {
                int b = 0;
                while (BinaryPrimitives.ReadUInt32LittleEndian(torn.AsSpan(at.BucketsAt + 4 * b)) == 0) b++;
                var from = torn.AsSpan(at.BucketsAt + 4 * b);
                var to   = torn.AsSpan(at.BucketsAt + 4 * (b + 1));
                BinaryPrimitives.WriteUInt32LittleEndian(from, BinaryPrimitives.ReadUInt32LittleEndian(from) - 1);
                BinaryPrimitives.WriteUInt32LittleEndian(to,   BinaryPrimitives.ReadUInt32LittleEndian(to) + 1);
                break;
            }
            case "the shortest duration longer":
                BinaryPrimitives.WriteInt64LittleEndian(torn.AsSpan(at.MinAt), BinaryPrimitives.ReadInt64LittleEndian(torn.AsSpan(at.MinAt)) + 1);
                break;
            case "a letter of a name":
                torn[at.NameAt + at.NameLen - 1] ^= 0x20;          // "billing" → "billinG": the same service, another name
                break;
        }
        File.WriteAllBytes(StatsOf(trc), torn);
        var e = Open(dir);

        foreach (var w in new[] { W(-1_000, 10_000), W(1_000, 2_000) })
        {
            var read = await Read(e, w);
            Assert.True(read.Unreadable, $"{tear}: {w}");
            Assert.Empty(read.Services);
        }
        Assert.Equal(0, BlockReads());
        Assert.Equal(1, e.StatsRebuildQueuedForTest);

        Assert.True(e.RebuildNextStatsSidecar());
        Assert.Equal(written, File.ReadAllBytes(StatsOf(trc)));
        var inside = W(-1_000, 10_000);
        var after  = await Read(e, inside);
        AssertCounts(Count(all, inside.FromNano, inside.ToNano), after);
        AssertExact(after, inside);
    }

    // ── A section that is not the one written, sealed as if it were ─────────────

    /// <summary>
    /// A format-2 sidecar taken apart: the body and the section's head as bytes, the blocks as values —
    /// so a test can write a section no writer writes and seal it, checksums and all, as a writer with a
    /// bug would have.
    /// </summary>
    private sealed class Section
    {
        public byte[]      Body     = [];
        /// <summary>The head without its own checksum: magic, range, sums, block count, the blocks' length, body checksum.</summary>
        public byte[]      Head     = [];
        public List<Block> Blocks   = [];
        public byte[]      Trailing = [];

        public uint HeadMagic  { get => BinaryPrimitives.ReadUInt32LittleEndian(Head); set => BinaryPrimitives.WriteUInt32LittleEndian(Head, value); }
        public long HeadMin    { get => BinaryPrimitives.ReadInt64LittleEndian(Head.AsSpan(4));  set => BinaryPrimitives.WriteInt64LittleEndian(Head.AsSpan(4), value); }
        public long HeadMax    { get => BinaryPrimitives.ReadInt64LittleEndian(Head.AsSpan(12)); set => BinaryPrimitives.WriteInt64LittleEndian(Head.AsSpan(12), value); }
        public uint BlockCount
        {
            get => BinaryPrimitives.ReadUInt32LittleEndian(Head.AsSpan(Head.Length - 16));
            set => BinaryPrimitives.WriteUInt32LittleEndian(Head.AsSpan(Head.Length - 16), value);
        }

        /// <summary>The blocks' length in bytes, as the head says it: <see cref="Encode"/> sets it to what it writes.</summary>
        public long BlocksLength
        {
            get => BinaryPrimitives.ReadInt64LittleEndian(Head.AsSpan(Head.Length - 12));
            set => BinaryPrimitives.WriteInt64LittleEndian(Head.AsSpan(Head.Length - 12), value);
        }

        public Entry Of(int block, uint service) => Blocks[block].Entries.Single(x => x.Service == service);

        public static Section Parse(byte[] stats)
        {
            var l = LayoutOf(stats);
            var s = new Section { Body = stats[..l.SectionAt], Head = stats[l.SectionAt..l.HeadEnd] };
            int pos = l.BlocksAt;
            for (uint b = 0; b < s.BlockCount; b++)
            {
                var blk = new Block { Offset = I64(stats, ref pos), Min = I64(stats, ref pos), Max = I64(stats, ref pos) };
                uint n = (uint)Var(stats, ref pos);
                for (uint k = 0; k < n; k++)
                {
                    var e = new Entry
                    {
                        Service = (uint)Var(stats, ref pos), Count = (uint)Var(stats, ref pos), Errors = (uint)Var(stats, ref pos),
                        MinDur  = ZigZag(Var(stats, ref pos)), MaxDur = ZigZag(Var(stats, ref pos)), DurSum = ZigZag128(stats, ref pos),
                        Mask    = stats[pos] | (uint)stats[pos + 1] << 8 | (uint)stats[pos + 2] << 16,
                    };
                    pos += 3;
                    for (int x = 0; x < HistogramBuckets.Count; x++)
                        if ((e.Mask & (1u << x)) != 0) e.Buckets[x] = (uint)Var(stats, ref pos);
                    blk.Entries.Add(e);
                }
                s.Blocks.Add(blk);
            }
            Assert.Equal(l.BlocksEnd, pos);                        // the model holds every byte
            return s;
        }

        /// <summary>
        /// The sidecar, sealed: the blocks' length in the head — every byte of the blocks, <see cref="Trailing"/>
        /// too, as a writer that wrote them would have said it — the head's checksum, the blocks', the tail.
        /// </summary>
        public byte[] Encode()
        {
            var blocks = new List<byte>();
            foreach (var b in Blocks)
            {
                PutI64(blocks, b.Offset); PutI64(blocks, b.Min); PutI64(blocks, b.Max);
                PutVar(blocks, (ulong)b.Entries.Count);
                foreach (var e in b.Entries)
                {
                    PutVar(blocks, e.Service); PutVar(blocks, e.Count); PutVar(blocks, e.Errors);
                    PutVar(blocks, (ulong)((e.MinDur << 1) ^ (e.MinDur >> 63)));
                    PutVar(blocks, (ulong)((e.MaxDur << 1) ^ (e.MaxDur >> 63)));
                    for (var z = unchecked((UInt128)((e.DurSum << 1) ^ (e.DurSum >> 127))); ; z >>= 7)
                    {
                        if (z < 0x80) { blocks.Add((byte)(ulong)z); break; }
                        blocks.Add((byte)((ulong)(z & 0x7F) | 0x80));
                    }
                    blocks.Add((byte)e.Mask); blocks.Add((byte)(e.Mask >> 8)); blocks.Add((byte)(e.Mask >> 16));
                    for (int x = 0; x < HistogramBuckets.Count; x++)
                        if ((e.Mask & (1u << x)) != 0) PutVar(blocks, e.Buckets[x]);
                }
            }
            blocks.AddRange(Trailing);
            byte[] blockBytes = [.. blocks];
            BlocksLength = blockBytes.Length;

            var o = new List<byte>(Body);
            o.AddRange(Head);
            PutU32(o, Crc32c.Append(0, Head));
            o.AddRange(blockBytes);
            PutU32(o, Crc32c.Append(0, blockBytes));
            PutI64(o, Body.Length);
            PutU32(o, StatsSidecar.TailMagic);
            return [.. o];
        }

        private static long I64(byte[] b, ref int pos) { long v = BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(pos)); pos += 8; return v; }

        private static ulong Var(byte[] b, ref int pos)
        {
            ulong v = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte x = b[pos++];
                v |= (ulong)(x & 0x7F) << shift;
                if (x < 0x80) return v;
            }
        }

        private static long ZigZag(ulong z) => (long)(z >> 1) ^ -(long)(z & 1);

        private static Int128 ZigZag128(byte[] b, ref int pos)
        {
            UInt128 z = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte x = b[pos++];
                z |= (UInt128)(x & 0x7F) << shift;
                if (x < 0x80) return unchecked((Int128)(z >> 1)) ^ -unchecked((Int128)(z & 1));
            }
        }

        private static void PutVar(List<byte> o, ulong v)
        {
            while (v >= 0x80) { o.Add((byte)(v | 0x80)); v >>= 7; }
            o.Add((byte)v);
        }

        private static void PutI64(List<byte> o, long v) { var b = new byte[8]; BinaryPrimitives.WriteInt64LittleEndian(b, v); o.AddRange(b); }

        private static void PutU32(List<byte> o, uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); o.AddRange(b); }
    }

    private sealed class Block
    {
        public long        Offset, Min, Max;
        public List<Entry> Entries = [];
    }

    private sealed class Entry
    {
        public uint   Service, Count, Errors, Mask;
        public long   MinDur, MaxDur;
        public Int128 DurSum;
        public readonly uint[] Buckets = new uint[HistogramBuckets.Count];

        /// <summary>Moves one span's count from the first bucket that has one to the next bucket, the mask kept true.</summary>
        public void MoveOneUp()
        {
            int b = Array.FindIndex(Buckets, c => c != 0);
            Buckets[b]--;
            Buckets[b + 1]++;
            Mask = 0;
            for (int x = 0; x < Buckets.Length; x++) if (Buckets[x] != 0) Mask |= 1u << x;
        }
    }

    /// <summary>
    /// A SECTION SEALED OVER WHAT NO WRITER WRITES MAKES ITS SEGMENT UNREADABLE UNTIL IT IS REBUILT. Every
    /// tear here is sealed — the blocks' length and checksum and, where the head is touched, the head's
    /// — so only the check that is its own can catch it; each names the check. A byte after the last
    /// block is inside the blocks' length, and the walk of the blocks ends short of it. The sidecar says
    /// this release wrote it, so it is held to all of it, never read as an older release's instead:
    /// read across an edge, the window is unreadable, nothing of the segment counted, no block read —
    /// and the segment queued, and rebuilt to the bytes the writer wrote, which read exact.
    /// </summary>
    [Theory]
    // The blocks' places and ranges
    [InlineData("a block before the first a .trc can hold")]   // offset at or before the header's end
    [InlineData("blocks out of file order")]
    [InlineData("a block upside down")]                         // min > max
    [InlineData("a block starting before the section")]         // min < the head's min
    [InlineData("a block ending past the section")]             // max > the head's max
    [InlineData("a block of no entry")]                         // n == 0
    // The entries against the body
    [InlineData("a service the body does not have")]            // the service index past the body's
    [InlineData("a service twice in a block")]
    [InlineData("counts that wrap past a uint")]                // a service's spans past the body's
    [InlineData("a byte after the last block")]
    [InlineData("errors that do not add up")]
    [InlineData("a sum that does not add up")]
    [InlineData("a shortest duration shorter than the body's")]
    [InlineData("a longest duration longer than the body's")]
    [InlineData("a bucket that does not add up")]
    // An entry against itself
    [InlineData("a count its buckets do not make")]
    [InlineData("a mask bit past the last bucket")]
    [InlineData("a bucket named with nothing in it")]
    [InlineData("more errors than spans")]
    [InlineData("a sum below its shortest duration")]
    [InlineData("a sum above its longest duration")]
    // The head
    [InlineData("the section's magic")]
    [InlineData("the head's range upside down")]
    public async Task A_section_sealed_over_what_no_writer_writes_makes_its_segment_unreadable_until_rebuilt(string tear)
    {
        string dir = Dir("sealed-tear");
        var all = tear switch
        {
            // Block 1 lacks a service — "rare" is block 0's alone — so a split entry keeps the count of entries possible.
            "a service twice in a block"   => Corpus(12_000, service: i => i == 0 ? "rare" : Spellings[i % Spellings.Length]),
            // One service, every duration 0: wrapped counts leave nothing else to disagree.
            "counts that wrap past a uint" => Corpus(12_000, service: _ => "billing", duration: _ => 0),
            // One service, no error in block 0 and only errors after it: room to move errors between blocks.
            "more errors than spans"       => Corpus(12_000, service: _ => "billing",
                                                     status: i => i < SpanWriter.BlockSize ? SpanStatusCode.Ok : SpanStatusCode.Error),
            _                              => Corpus(12_000),
        };
        string trc     = SpanWriter.Write(dir, all).FilePath;
        byte[] written = File.ReadAllBytes(StatsOf(trc));
        var    s       = Section.Parse(written);
        Assert.Equal(3, s.Blocks.Count);
        Assert.Equal(written, s.Encode());                         // the model is the file

        switch (tear)
        {
            case "a block before the first a .trc can hold": s.Blocks[0].Offset = 26; break;
            case "blocks out of file order":
                (s.Blocks[0].Offset, s.Blocks[1].Offset) = (s.Blocks[1].Offset, s.Blocks[0].Offset);
                break;
            case "a block upside down":                 s.Blocks[1].Min = s.Blocks[1].Max + 1; break;
            case "a block starting before the section": s.Blocks[0].Min = s.HeadMin - 1;      break;
            case "a block ending past the section":     s.Blocks[2].Max = s.HeadMax + 1;      break;
            case "a block of no entry":
                s.Blocks.Add(new Block { Offset = s.Blocks[2].Offset + 1, Min = s.HeadMax, Max = s.HeadMax });
                s.BlockCount++;
                break;
            case "a service the body does not have":    s.Blocks[1].Entries[0].Service = 1_000; break;
            case "a service twice in a block":
            {
                // Service 1 ("billing") in block 1, split: one span of its shortest duration, and the rest.
                var whole = s.Of(1, 1);
                var one   = new Entry { Service = 1, Count = 1, MinDur = whole.MinDur, MaxDur = whole.MinDur, DurSum = whole.MinDur };
                int at    = HistogramBuckets.IndexOf(whole.MinDur);
                one.Buckets[at] = 1;
                one.Mask        = 1u << at;
                whole.Count--;
                whole.DurSum -= whole.MinDur;
                whole.Buckets[at]--;
                if (whole.Buckets[at] == 0) whole.Mask &= ~(1u << at);
                s.Blocks[1].Entries.Add(one);
                break;
            }
            case "counts that wrap past a uint":
            {
                // 4 096 + 4 096 + 3 808 spans as 2³² − 1, 8 193 and 3 808: the same total, modulo 2³².
                var e0 = s.Of(0, 0);
                var e1 = s.Of(1, 0);
                int at = HistogramBuckets.IndexOf(0);
                e0.Count = uint.MaxValue; e0.Buckets[at] = uint.MaxValue;
                e1.Count = 8_193;         e1.Buckets[at] = 8_193;
                break;
            }
            case "a byte after the last block":                     s.Trailing = [0]; break;
            case "errors that do not add up":                       s.Of(1, 0).Errors++; break;
            case "a sum that does not add up":                      s.Of(1, 0).DurSum++; break;
            case "a shortest duration shorter than the body's":     s.Of(1, 0).MinDur--; break;
            case "a longest duration longer than the body's":       s.Of(1, 0).MaxDur++; break;
            case "a bucket that does not add up":                   s.Of(1, 0).MoveOneUp(); break;
            case "a count its buckets do not make":
                s.Of(1, 0).Count++;
                s.Of(2, 0).Count--;
                break;
            case "a mask bit past the last bucket":                 s.Of(1, 0).Mask |= 1u << 20; break;
            case "a bucket named with nothing in it":
            {
                var e = s.Of(1, 0);
                e.Mask |= 1u << Array.FindIndex(e.Buckets, c => c == 0);
                break;
            }
            case "more errors than spans":
                s.Of(0, 0).Errors = (uint)SpanWriter.BlockSize + 1;     // was 0
                s.Of(1, 0).Errors = 0;                                  // was 4 096
                s.Of(2, 0).Errors--;                                    // the same total
                break;
            case "a sum below its shortest duration":
            {
                var e = s.Of(1, 0);
                e.MinDur = (long)(e.DurSum / e.Count) + 1;             // the service's shortest is still blocks 0 and 2's
                break;
            }
            case "a sum above its longest duration":
            {
                var e = s.Of(1, 0);
                e.MaxDur = (long)(e.DurSum / e.Count) - 1;             // the service's longest is still blocks 0 and 2's
                break;
            }
            case "the section's magic":          s.HeadMagic = 0x5A5A5A5A; break;
            case "the head's range upside down": (s.HeadMin, s.HeadMax) = (s.HeadMax, s.HeadMin); break;
            default: throw new ArgumentOutOfRangeException(nameof(tear), tear, null);
        }
        File.WriteAllBytes(StatsOf(trc), s.Encode());
        var e1w = Open(dir);
        var w   = W(1_000, 9_000);

        var read = await Read(e1w, w);

        Assert.True(read.Unreadable, tear);
        Assert.False(read.Exact);
        Assert.Empty(read.Services);
        Assert.Equal(0, read.OutsideAtMost);
        Assert.Equal(0, BlockReads());
        Assert.Equal(1, e1w.StatsRebuildQueuedForTest);

        Assert.True(e1w.RebuildNextStatsSidecar());
        Assert.Equal(written, File.ReadAllBytes(StatsOf(trc)));
        var after = await Read(e1w, w);
        AssertCounts(Count(all, w.FromNano, w.ToNano), after);
        AssertExact(after, w);
    }

    // ── A cut block whose content is torn ────────────────────────────────────────

    /// <summary>
    /// A CUT BLOCK WHOSE CONTENT IS TORN IS COUNTED WHOLE AND SAID — torn inside, past its lengths: the
    /// LZ4 bytes flipped; garbage that decompresses (random bytes, stored); an LZ4 header claiming 60 MiB
    /// from a frame of a few kilobytes, which no frame can expand to (255 to 1); a frame length of
    /// 48 MiB in a file of a few hundred kilobytes, under the block ceiling and past the file. Whatever
    /// the codec or the walk throws is the file's word — never an exception out of the read — and
    /// nothing is sized by a torn length: the read allocates as a read does.
    /// </summary>
    [Theory]
    [InlineData("the LZ4 bytes flipped",              0)]
    [InlineData("garbage that decompresses",          1)]
    [InlineData("garbage that decompresses",          2)]
    [InlineData("garbage that decompresses",          3)]
    [InlineData("an LZ4 header claiming 60 MiB",      0)]
    [InlineData("a frame length of 48 MiB",           0)]
    public void A_cut_block_whose_content_is_torn_is_counted_whole_and_said(string tear, int seed)
    {
        string dir = Dir("content-torn");
        var    all = Corpus(12_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        var (offset, length) = BlocksOf(trc)[0];
        int    frameAt  = offset + 8;
        int    frameLen = length - 8;
        byte[] frame    = File.ReadAllBytes(trc).AsSpan(frameAt, frameLen).ToArray();
        switch (tear)
        {
            case "the LZ4 bytes flipped":
                for (int i = 0; i < 16; i++) frame[1 + i] ^= 0xFF;   // the first sequences: the block's own head
                Patch(trc, frameAt, frame);
                break;
            case "garbage that decompresses":
                Patch(trc, frameAt, GarbageFrame(frameLen, seed));
                break;
            case "an LZ4 header claiming 60 MiB":
            {
                // LZ4Pickler, format 0: a flags byte whose top two bits give the width of the field
                // after it (3: four bytes), the decompressed length less the payload's; then the payload.
                byte[] claim = new byte[frameLen];
                claim[0] = 3 << 6;
                BinaryPrimitives.WriteInt32LittleEndian(claim.AsSpan(1), 60 * MiB - (frameLen - 5));
                frame.AsSpan(5).CopyTo(claim.AsSpan(5));
                Assert.Equal(60 * MiB, LZ4Pickler.UnpickledSize(claim));   // the header this test means to write
                Patch(trc, frameAt, claim);
                break;
            }
            case "a frame length of 48 MiB":
                Assert.True(new FileInfo(trc).Length < MiB);
                Patch(trc, offset + 4, U32(48 * MiB));
                break;
        }
        var e = Open(dir);
        var w = W(1_000, 9_000);

#pragma warning disable xUnit1031 // synchronous ON PURPOSE: the per-thread counter must see the whole read
        long a0        = GC.GetAllocatedBytesForCurrentThread();
        var  read      = e.GetWindowStatsAsync(w.From, w.To).GetAwaiter().GetResult();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - a0;
#pragma warning restore xUnit1031
        _out.WriteLine($"{tear} ({seed}): {allocated:N0} B allocated");
        Assert.True(allocated < 4 * MiB, $"{tear}: the read allocated {allocated:N0} B — something was sized by the tear");

        // Block 0 whole from its entries, said; blocks 1 and 2 by the window, block 2 from its spans.
        var block0  = all.Take(SpanWriter.BlockSize).ToList();
        var counted = block0.Concat(all.Skip(SpanWriter.BlockSize).Where(x => x.StartTimeUnixNano >= w.FromNano && x.StartTimeUnixNano <= w.ToNano));
        AssertCounts(Count(counted, long.MinValue, long.MaxValue), read);
        Assert.True(read.Unreadable);
        Assert.Equal(block0.Count, read.OutsideAtMost);
        Assert.Equal(all[0].StartTimeUnixNano, read.CoveredFromNano);
        Assert.Equal(1, BlockReads());
        Assert.Equal(0, e.StatsRebuildQueuedForTest);

        static byte[] GarbageFrame(int length, int seed)
        {
            var rng = new Random(seed);
            for (int k = 1; k <= 16; k++)
            {
                var garbage = new byte[length - k];
                rng.NextBytes(garbage);
                var pickled = LZ4Pickler.Pickle(garbage);
                if (pickled.Length != length) continue;
                Assert.Equal(garbage, LZ4Pickler.Unpickle(pickled));
                return pickled;
            }
            throw new InvalidOperationException($"No pickle of random bytes is {length} B long");
        }
    }

    /// <summary>
    /// A BLOCK PAST THE 64 MiB CEILING IS REFUSED BEFORE IT SIZES A BUFFER, where nothing else would
    /// refuse it: a frame length past the ceiling in a file long enough to hold it (the read is told
    /// the file is a gigabyte), and a decompressed length past it claimed by a frame large enough to
    /// expand to it (4 096 spans of random bytes, a frame of ~700 KB, which 255 to 1 lets reach
    /// 170 MB). Either throws what describes the file's content, having allocated as a read does.
    /// </summary>
    [Theory]
    [InlineData("a frame length past the ceiling, in a file said to hold it")]
    [InlineData("a claim past the ceiling, from a frame that could expand to it")]
    public void A_block_past_the_block_ceiling_is_refused_before_it_sizes_a_buffer(string tear)
    {
        string dir = Dir("ceiling");
        var    rng = new Random(7);
        var    all = Corpus(SpanWriter.BlockSize).Select(x => WithBlob(x, rng)).ToList();
        string trc = SpanWriter.Write(dir, all).FilePath;
        var (offset, length) = BlocksOf(trc)[0];
        int  frameAt  = offset + 8;
        int  frameLen = length - 8;
        long saidLength;
        if (tear.StartsWith("a frame length", StringComparison.Ordinal))
        {
            Patch(trc, offset + 4, U32(64 * MiB + 1));
            saidLength = 1L << 30;
        }
        else
        {
            Assert.True((long)frameLen * 255 > 80L * MiB, $"a frame of {frameLen} B cannot claim 80 MiB");
            byte[] claim = File.ReadAllBytes(trc).AsSpan(frameAt, frameLen).ToArray();
            claim[0] = 3 << 6;
            BinaryPrimitives.WriteInt32LittleEndian(claim.AsSpan(1), 80 * MiB - (frameLen - 5));
            Assert.Equal(80 * MiB, LZ4Pickler.UnpickledSize(claim));
            Patch(trc, frameAt, claim);
            saidLength = new FileInfo(trc).Length;
        }

        using var handle = File.OpenHandle(trc);
        var into  = new StatsSidecar.WindowStats(all[0].StartTimeUnixNano, all[^1].StartTimeUnixNano);
        var proof = StatsSidecar.CutProofForTest(StatsOf(trc), 0);   // the sidecar is the writer's: only the .trc is torn
        Exception? ex;
        long allocated;
        try
        {
            long a0   = GC.GetAllocatedBytesForCurrentThread();
            ex        = Record.Exception(() => SpanReader.AddBlockWindow(handle, saidLength, offset, ref proof, into, trc));
            allocated = GC.GetAllocatedBytesForCurrentThread() - a0;
        }
        finally { proof.Dispose(); }

        Assert.NotNull(ex);
        Assert.True(FileBounds.DescribesContent(ex), ex.ToString());
        Assert.True(allocated < 4 * MiB, $"{tear}: {allocated:N0} B allocated — something was sized by the tear");
        Assert.Empty(into.Build().Services);

        static SpanRecord WithBlob(SpanRecord x, Random rng)
        {
            const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
            var blob = new char[160];
            for (int i = 0; i < blob.Length; i++) blob[i] = Alphabet[rng.Next(Alphabet.Length)];
            return new SpanRecord
            {
                TraceId = x.TraceId, SpanId = x.SpanId, ParentSpanId = x.ParentSpanId,
                StartTimeUnixNano = x.StartTimeUnixNano, DurationNanos = x.DurationNanos,
                Name = x.Name, ServiceName = x.ServiceName, Kind = x.Kind, Status = x.Status,
                Attributes = new Dictionary<string, object?> { ["blob"] = new string(blob) },
            };
        }
    }

    /// <summary>
    /// WHATEVER A TORN FRAME THROWS IS THE FILE'S WORD, AND WHAT IT DOES NOT THROW IS PROVED. A
    /// thousand copies of a cut block's frame, each torn at one to four random bytes (seeded), read as
    /// a cut block is read, under the proof the writer's sidecar makes: each either reads — the tear
    /// missed what decides a span, the block still comes to what its entries say, and it is counted
    /// as it was written — or reads into spans its entries do not describe and adds nothing, or
    /// throws what <c>FileBounds.DescribesContent</c> calls the file's content, having added nothing.
    /// An exception of the codec's or the walk's own kind would leave the read as a 500.
    /// </summary>
    [Fact]
    public void Whatever_a_torn_frame_throws_is_the_file_s_word()
    {
        string dir = Dir("torn-frames");
        var    all = Corpus(SpanWriter.BlockSize);
        string trc = SpanWriter.Write(dir, all).FilePath;
        var (offset, length) = BlocksOf(trc)[0];
        byte[] file  = File.ReadAllBytes(trc);
        string stats = StatsOf(trc);
        string torn  = Path.Combine(dir, "torn.bin");
        var    rng   = new Random(20_261_207);
        var    kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < 1_000; i++)
        {
            byte[] copy  = (byte[])file.Clone();
            int    tears = 1 + rng.Next(4);
            for (int k = 0; k < tears; k++) copy[offset + 8 + rng.Next(length - 8)] ^= (byte)(1 + rng.Next(255));
            File.WriteAllBytes(torn, copy);

            using var handle = File.OpenHandle(torn);
            var  into  = new StatsSidecar.WindowStats(all[0].StartTimeUnixNano, all[^1].StartTimeUnixNano);
            var  proof = StatsSidecar.CutProofForTest(stats, 0);
            bool held  = false;
            Exception? ex;
            try     { ex = Record.Exception(() => held = SpanReader.AddBlockWindow(handle, copy.Length, offset, ref proof, into, torn)); }
            finally { proof.Dispose(); }
            string kind = ex is not null
                ? ex.InnerException is { } inner ? $"{ex.GetType().Name}({inner.GetType().Name})" : ex.GetType().Name
                : held ? "(read)" : "(not what its entries say)";
            kinds[kind] = kinds.GetValueOrDefault(kind) + 1;
            if (ex is not null) Assert.True(FileBounds.DescribesContent(ex), ex.ToString());
            if (held) AssertCounts(Count(all, long.MinValue, long.MaxValue), into.Build());
            else      Assert.Empty(into.Build().Services);   // all or nothing
        }
        _out.WriteLine(string.Join(", ", kinds.Select(k => $"{k.Key} {k.Value}")));
    }

    /// <summary>
    /// WHATEVER THE CODEC THROWS FOR A CUT BLOCK IS THE FILE'S WORD: an argument, an invalid operation
    /// or a not-supported out of the LZ4 codec as a cut block is decompressed (the seam, where no torn
    /// frame of the thousand above found one). Each cut block is counted whole from its entries and
    /// said, the window unreadable — never an exception out of the read, which would be a 500 — and
    /// the sidecar, sound, is not rebuilt.
    /// </summary>
    [Theory]
    [InlineData("argument")]
    [InlineData("invalid operation")]
    [InlineData("not supported")]
    public async Task Whatever_the_codec_throws_for_a_cut_block_is_the_file_s_word(string kind)
    {
        string dir = Dir("codec-" + kind.Replace(' ', '-'));
        var    all = Corpus(12_000);
        SpanWriter.Write(dir, all);
        var e = Open(dir);
        string root = _root;
        SpanReader._unpickleForTest = path =>
        {
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;
            throw kind switch
            {
                "argument"          => new ArgumentException("The frame is not one this codec reads."),
                "invalid operation" => new InvalidOperationException("The frame is not one this codec reads."),
                _                   => new NotSupportedException("The frame is not one this codec reads."),
            };
        };
        try
        {
            var w    = W(1_000, 9_000);
            var read = await Read(e, w);
            AssertCounts(Count(all, long.MinValue, long.MaxValue), read);   // both cut blocks whole, from their entries
            Assert.True(read.Unreadable);
            Assert.Equal(all.Count - SpanWriter.BlockSize, read.OutsideAtMost);
            Assert.Equal(all[0].StartTimeUnixNano,  read.CoveredFromNano);
            Assert.Equal(all[^1].StartTimeUnixNano, read.CoveredToNano);
            Assert.Equal(0, BlockReads());
            Assert.Equal(0, e.StatsRebuildQueuedForTest);
        }
        finally { SpanReader._unpickleForTest = null; }
    }
    // ── A sidecar another program holds ──────────────────────────────────────────

    /// <summary>
    /// A SIDECAR ANOTHER PROGRAM HOLDS SHUT IS UNREADABLE FOR THE READ, NOT MISSING AND EXACT: the
    /// read cannot open it (a sharing violation), says so, counts nothing of it — and queues nothing:
    /// a lock is not the file's fault, and a rebuild would meet the same lock. Once it is let go, the
    /// read is exact.
    /// </summary>
    [Fact]
    public async Task A_sidecar_another_program_holds_shut_is_unreadable_for_the_read_and_not_rebuilt()
    {
        string dir = Dir("held-shut");
        var    all = Corpus(6_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        var e = Open(dir);
        var w = W(-1_000, 10_000);

        using (new FileStream(StatsOf(trc), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var read = await Read(e, w);
            Assert.True(read.Unreadable);
            Assert.Empty(read.Services);
            Assert.Equal(0, e.StatsRebuildQueuedForTest);
        }

        var free = await Read(e, w);
        AssertCounts(Count(all, w.FromNano, w.ToNano), free);
        AssertExact(free, w);
    }

    /// <summary>
    /// A SIDECAR READ THAT FAILS AFTER IT OPENED IS UNREADABLE FOR THE READ. Another program locks the
    /// sidecar's bytes: on Windows the read opens it and is refused its bytes (a lock violation) — the
    /// read says unreadable, counts nothing of it, and queues nothing. Elsewhere a byte-range lock is
    /// advisory and the read reads through it.
    /// </summary>
    [Fact]
    [UnsupportedOSPlatform("macos")]   // FileStream.Lock: not on macOS, which CI does not run
    public async Task A_sidecar_read_that_fails_after_it_opened_is_unreadable_for_the_read()
    {
        string dir = Dir("locked-bytes");
        var    all = Corpus(6_000);
        string trc = SpanWriter.Write(dir, all).FilePath;
        var e = Open(dir);
        var w = W(-1_000, 10_000);

        using (var holder = new FileStream(StatsOf(trc), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            holder.Lock(0, holder.Length);
            var read = await Read(e, w);
            if (OperatingSystem.IsWindows())
            {
                Assert.True(read.Unreadable);
                Assert.Empty(read.Services);
                Assert.Equal(0, e.StatsRebuildQueuedForTest);
            }
            else
            {
                AssertCounts(Count(all, w.FromNano, w.ToNano), read);
                AssertExact(read, w);
            }
            holder.Unlock(0, holder.Length);
        }
    }

    /// <summary>
    /// A SIDECAR WHOSE READ FAILS AFTER IT OPENED IS UNREADABLE FOR THE READ — ON ANY OS: a disk error,
    /// or access refused, between the open and the first byte (the seam, where the test above needs
    /// Windows' mandatory byte-range locks). The read says unreadable, counts nothing of the segment
    /// and queues nothing: the file is not at fault. Once the fault is gone, the read is exact.
    /// </summary>
    [Theory]
    [InlineData("a disk error")]
    [InlineData("access refused")]
    public async Task A_sidecar_whose_read_fails_after_it_opened_is_unreadable_for_the_read_on_any_os(string fault)
    {
        string dir = Dir("after-open");
        var    all = Corpus(6_000);
        SpanWriter.Write(dir, all);
        var e = Open(dir);
        var w = W(-1_000, 10_000);
        string root = _root;
        StatsSidecar._afterSidecarOpenForTest = path =>
        {
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;
            throw fault == "a disk error"
                ? new IOException("The request could not be performed because of an I/O device error.")
                : new UnauthorizedAccessException("Access to the path is denied.");
        };
        try
        {
            var read = await Read(e, w);
            Assert.True(read.Unreadable);
            Assert.Empty(read.Services);
            Assert.Equal(0, e.StatsRebuildQueuedForTest);
        }
        finally { StatsSidecar._afterSidecarOpenForTest = null; }

        var free = await Read(e, w);
        AssertCounts(Count(all, w.FromNano, w.ToNano), free);
        AssertExact(free, w);
    }
    // ── A cold tier that is short ─────────────────────────────────────────────────

    /// <summary>
    /// A WINDOW READ BEFORE THE LOAD HAS ENDED IS UNREADABLE — whatever the window. Until the load
    /// publishes the cold tier, no segment on disk is in the snapshot: a window over one would count
    /// none of its spans, only what came in since the start, and call that exact. Any window may reach
    /// a segment on disk, so every window is said to be short — one far from every span too. Once the
    /// load has ended the same window is exact, at once: the memo (left on here) is keyed by the
    /// snapshot the load's publish replaces, so the answer memoised during the load is not served.
    /// </summary>
    [Fact]
    public async Task A_window_read_before_the_load_has_ended_is_unreadable_and_exact_once_it_has()
    {
        string dir = Dir("before-load");
        var    all = Corpus(3_000, seed: 1);
        SpanWriter.Write(dir, all);
        var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        _engines.Add(e);
        var w   = W(1_000, 2_000);
        var far = W(100_000_000, 100_001_000);

        var before = await Read(e, w);
        Assert.True(before.Unreadable, "a window read before the load has ended is called whole");
        Assert.False(before.Exact);
        Assert.Empty(before.Services);                                       // the segment on disk is not counted yet
        Assert.True((await Read(e, far)).Unreadable, "a window far from every span is called whole before the load has ended");

        e.LoadColdSegments();
        var after = await Read(e, w);
        AssertCounts(Count(all, w.FromNano, w.ToNano), after);
        AssertExact(after, w);
        AssertExact(await Read(e, far), far);
    }

    /// <summary>
    /// A .TRC GONE UNDER A BLOCK AN EDGE CUTS TAKES ITS SEGMENT OUT, as a search or a trace by id would
    /// (#189). Two segments; the second's .trc is deleted, its sidecar kept. A window over the whole of
    /// the second is answered from its sidecar alone and is still exact: nothing has opened the file. A
    /// window whose edge cuts a block of it opens the file, finds it gone and says unreadable — and the
    /// segment leaves the snapshot with its range recorded: the window over the whole of it is
    /// unreadable from then on, and a window over the first segment alone stays exact.
    /// </summary>
    [Fact]
    public async Task A_trc_gone_under_a_cut_block_takes_its_segment_out_of_every_window()
    {
        string dir = Dir("gone-under-cut");
        var    a   = Corpus(12_000, seed: 1);
        SpanWriter.Write(dir, a);
        string trc   = SpanWriter.Write(dir, Corpus(12_000, firstMs: 50_000, seed: 2)).FilePath;
        var    e     = Open(dir);
        var    whole = W(40_000, 70_000);
        var    cut   = W(55_000, 70_000);
        var    first = W(1_000, 9_000);
        File.Delete(trc);

        AssertExact(await Read(e, whole), whole);                            // the sidecar alone: the file not opened
        Assert.True((await Read(e, cut)).Unreadable, "a window whose edge cuts a block of a segment without its .trc is called whole");

        Assert.Single(e.ColdSegmentsForTest);                                // the segment left the snapshot
        Assert.Equal(1, e.VanishedRegionCountForTest);                      // and its range is recorded
        Assert.True((await Read(e, whole)).Unreadable, "a window over the whole of a lost segment is called whole once the loss is met");
        var free = await Read(e, first);
        AssertCounts(Count(a, first.FromNano, first.ToNano), free);
        AssertExact(free, first);
    }

    /// <summary>
    /// A SEGMENT A NEWER BUILD WROTE COSTS THE WINDOW ITS NAME DECLARES — OR EVERY WINDOW, WHEN IT
    /// DECLARES NONE. The load leaves it out of the tier. Under its own name its window is known
    /// (#183): a window of the readable segment alone is exact, one over the newer segment's window is
    /// counted from what the tier has and said to be short. Under a name that declares no window, and
    /// with a header this build does not read, its window is unknown: every window is said to be short.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_segment_a_newer_build_wrote_makes_the_window_it_declares_unreadable(bool named)
    {
        string dir = Dir("short-tier");
        var    a   = Corpus(3_000, seed: 1);
        SpanWriter.Write(dir, a);
        string newer = SpanWriter.Write(dir, Corpus(3_000, firstMs: 50_000, seed: 2)).FilePath;
        var    version = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(version, SpanReader.MaxKnownVersion + 1);
        Patch(newer, 4, version);
        if (!named) File.Move(newer, Path.Combine(dir, "spans-copy.trc"));
        var e = Open(dir);
        Assert.Equal(!named, e.ColdTierIncompleteForTest);
        var w     = W(-1_000, 4_000);
        var other = W(49_000, 54_000);

        var read = await Read(e, w);

        Assert.Equal(!named, read.Unreadable);
        AssertCounts(Count(a, w.FromNano, w.ToNano), read);
        if (named) AssertExact(read, w);

        read = await Read(e, other);
        Assert.True(read.Unreadable, "a window over the newer build's segment reads as whole");
        Assert.Empty(read.Services);
    }

    /// <summary>
    /// A RANGE RECORDED AFTER A READ WAS MEMOISED REACHES THE MEMOISED ANSWER. A segment that vanishes
    /// leaves the snapshot first and has its range recorded after (RemoveColdSegment): a read of the new
    /// snapshot between the two is clean, and memoised under it. The next read of that snapshot finds
    /// the memo — and the range, asked before the snapshot is taken: unreadable.
    /// </summary>
    [Fact]
    public async Task A_range_recorded_after_a_read_was_memoised_reaches_the_memoised_answer()
    {
        string dir = Dir("memo-vanished");
        var    a   = Corpus(3_000);
        SpanWriter.Write(dir, a);
        var e = Open(dir);
        e._aggregateMemoTicks = Stopwatch.Frequency * 60;
        var w = W(-1_000, 4_000);

        var first = await Read(e, w);
        AssertExact(first, w);
        e.RecordVanishedForTest(_baseNano + 3_500 * Ms, _baseNano + 3_600 * Ms);
        var second = await Read(e, w);

        Assert.True(second.Unreadable);
        AssertCounts(Count(a, w.FromNano, w.ToNano), second);
    }

    /// <summary>
    /// A RANGE RECORDED WHILE THE WALK IS UNDER WAY MAKES THE ANSWER UNREADABLE — asked again once the
    /// walk is done.
    /// </summary>
    [Fact]
    public async Task A_range_recorded_during_the_walk_makes_the_answer_unreadable()
    {
        string dir = Dir("walk-vanished");
        SpanWriter.Write(dir, Corpus(3_000));
        var e = Open(dir);
        e._aggregatePassForTest = _ => e.RecordVanishedForTest(_baseNano + 3_500 * Ms, _baseNano + 3_600 * Ms);

        Assert.True((await Read(e, W(-1_000, 4_000))).Unreadable);
    }

    /// <summary>
    /// A RANGE THE READ BEGAN OVER STAYS SAID WHEN RETENTION FORGETS IT DURING THE WALK: asked before
    /// the snapshot was taken, it is what the read began over.
    /// </summary>
    [Fact]
    public async Task A_range_forgotten_during_the_walk_leaves_the_answer_unreadable()
    {
        string dir = Dir("walk-forgotten");
        SpanWriter.Write(dir, Corpus(3_000));
        var e = Open(dir);
        e.RecordVanishedForTest(_baseNano + 3_500 * Ms, _baseNano + 3_600 * Ms);
        e._aggregatePassForTest = _ => e.ForgetVanishedForTest(long.MaxValue);

        Assert.True((await Read(e, W(-1_000, 4_000))).Unreadable);
        Assert.Equal(0, e.VanishedRegionCountForTest);
    }

    // ── Format v4 ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// A v4 SEGMENT IS CUT AND REBUILT LIKE A v3 ONE: its blocks are walked by position as v3's are, its
    /// window is exact reading the two blocks the edges cut, and the rebuild of an older release's
    /// sidecar for it writes the bytes the writer wrote.
    /// </summary>
    [Fact]
    public async Task A_v4_segment_is_cut_and_rebuilt_like_a_v3_one()
    {
        string dir = Dir("v4");
        var    all = Corpus(12_000);
        var    seg = SpanWriter.Write(dir, all, version: 4);
        Assert.Equal(4, (int)seg.FormatVersion);
        string trc     = seg.FilePath;
        byte[] written = File.ReadAllBytes(StatsOf(trc));
        var e = Open(dir);
        var w = W(1_000, 9_000);

        var read = await Read(e, w);
        AssertCounts(Count(all, w.FromNano, w.ToNano), read);
        AssertExact(read, w);
        Assert.Equal(2, BlockReads());

        MakeFormat1(trc);
        Assert.False((await Read(e, w)).Exact);
        Assert.True(e.RebuildNextStatsSidecar());
        Assert.Equal(written, File.ReadAllBytes(StatsOf(trc)));
        AssertExact(await Read(e, w), w);
    }

    // ── The rollback's reader ────────────────────────────────────────────────────

    /// <summary>
    /// <c>SpanReader.ReadStats</c> AS RELEASED BEFORE FORMAT 2 — copied from 42f09136
    /// (<c>src/Ameto.Tracing/Storage/SpanReader.cs</c>), statement for statement: only its comments
    /// and its name differ. A rolled-back build reads sidecars with exactly this; the branch's own
    /// copy may change, this one may not.
    /// </summary>
    private static List<ServiceSegmentStats> RolledBackReadStats(string trcFilePath)
    {
        var statsPath = Path.ChangeExtension(trcFilePath, ".stats");
        if (!File.Exists(statsPath)) return [];

        const uint StatsMagic = 0x52_44_54_53; // "RDTS"

        try
        {
            using var fs = new FileStream(statsPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
            using var br = new BinaryReader(fs);

            if (br.ReadUInt32() != StatsMagic) return [];
            br.ReadUInt16(); // version
            uint count = br.ReadUInt32();

            int minEntryBytes = 2 + 4 + 4 + 8 + 8 + 4 * HistogramBuckets.Count;
            FileBounds.RequireCountFits(count, fs.Length - fs.Position,
                fileBytesPerElement: minEntryBytes,
                "Stats sidecar", statsPath);

            var result = new List<ServiceSegmentStats>((int)count);
            for (uint i = 0; i < count; i++)
            {
                ushort nameLen  = br.ReadUInt16();
                string name     = Encoding.UTF8.GetString(br.ReadBytes(nameLen));
                uint   spans    = br.ReadUInt32();
                uint   errors   = br.ReadUInt32();
                long   minDur   = br.ReadInt64();
                long   maxDur   = br.ReadInt64();
                var    buckets  = new uint[HistogramBuckets.Count];
                for (int b = 0; b < HistogramBuckets.Count; b++)
                    buckets[b] = br.ReadUInt32();

                result.Add(new ServiceSegmentStats
                {
                    ServiceName      = name,
                    SpanCount        = spans,
                    ErrorCount       = errors,
                    MinDurationNanos = minDur,
                    MaxDurationNanos = maxDur,
                    Buckets          = buckets,
                });
            }
            return result;
        }
        catch
        {
            return [];
        }
    }

    // ── A segment startup could not open (D3) ─────────────────────────────────

    /// <summary>
    /// A SEGMENT HELD OPEN THROUGH THE COLD SCAN COSTS THE WINDOW IT CLAIMS, AND ONLY UNTIL IT IS READ.
    /// Startup leaves it out of the snapshot and records the window its file claims: window statistics
    /// over that claim say "unreadable" — the snapshot alone has no span of it, and its answer would be
    /// "exact" — a window clear of it is exact, and once the file is released and the retry has read
    /// it, the same window is exact, its spans counted.
    /// </summary>
    [Fact]
    public async Task A_window_over_a_segment_held_through_the_load_is_unreadable_and_exact_once_the_retry_reads_it()
    {
        string dir   = Dir("held-at-load");
        var    early = Corpus(3_000,                  seed: 1);
        var    late  = Corpus(3_000, firstMs: 10_000, seed: 2);
        string held  = SpanWriter.Write(dir, early).FilePath;
        SpanWriter.Write(dir, late);

        TraceStorageEngine e;
        using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            e = Open(dir);
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);

        var inside = W(500, 2_500);
        var clear  = W(10_500, 12_500);
        Assert.True((await Read(e, inside)).Unreadable, "a window over a segment startup could not open reads as whole");
        Assert.True((await Read(e, W(0, 12_999))).Unreadable);
        var read = await Read(e, clear);
        AssertExact(read, clear);
        AssertCounts(Count(late, clear.FromNano, clear.ToNano), read);

        Assert.Equal(1, e.RetryDeferredColdSegmentsForTest());
        read = await Read(e, inside);
        AssertExact(read, inside);
        AssertCounts(Count(early, inside.FromNano, inside.ToNano), read);
    }

    /// <summary>
    /// THE RANGES OF WHAT STARTUP COULD NOT OPEN ARE ASKED BEFORE THE SNAPSHOT. A retry publishes the
    /// segment it read and only then drops its range: a read whose snapshot was taken before the
    /// publish, and whose walk ended after the drop, would find neither the segment nor its range —
    /// and call the window exact without the segment's spans. Here the retry runs between the read's
    /// snapshot and its walk.
    /// </summary>
    [Fact]
    public async Task A_read_whose_snapshot_misses_a_segment_a_retry_publishes_meanwhile_is_unreadable()
    {
        string dir   = Dir("held-race");
        var    spans = Corpus(3_000, seed: 1);
        string held  = SpanWriter.Write(dir, spans).FilePath;

        TraceStorageEngine e;
        using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            e = Open(dir);
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);

        int joined = -1;
        e._aggregatePassForTest = _ =>
        {
            if (joined < 0) joined = e.RetryDeferredColdSegmentsForTest();   // after the snapshot, before the walk
        };
        var w    = W(500, 2_500);
        var read = await Read(e, w);
        Assert.Equal(1, joined);
        Assert.Equal(0, e.UnreadableFileCountForTest);                       // published, and its range dropped
        Assert.True(read.Unreadable, "the read's snapshot did not have the segment, and the read said nothing");

        e._aggregatePassForTest = null;
        read = await Read(e, w);
        AssertExact(read, w);
        AssertCounts(Count(spans, w.FromNano, w.ToNano), read);
    }
}
