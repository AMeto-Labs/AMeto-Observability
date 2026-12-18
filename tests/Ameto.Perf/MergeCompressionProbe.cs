using System.Buffers;
using System.Diagnostics;
using MessagePack;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Storage.Columnar;
using Xunit;
using Xunit.Abstractions;

namespace Ameto.Perf;

/// <summary>
/// What the merge's compression level buys and what it costs, measured on the path that does it.
///
/// <para>A flush writes its pages at <see cref="SegmentWriter.FlushQuality"/>: it runs on the
/// ingest's clock. A merge rewrites its files end to end in the background, and writes the result
/// at <see cref="SegmentWriter.MergeQuality"/>. Before v8 the same split was LZ4's fast level
/// against its HC; a page's streams are zstd, and the levels are zstd's.</para>
///
/// <para>The three questions this answers: how much smaller is a merged file at the merge level,
/// what does the extra encode cost against everything else a merge does, and is the level the
/// right rung of the ladder.</para>
///
/// <para>THE LEVEL IS PROVISIONAL. How much it is worth depends on how much of a file its events
/// are, and today that is a tenth or less
/// (<see cref="TheBlockPayloadIsAMinorityOfAMergedFile"/>); the index sections are next to be
/// rebuilt, and the level is decided again on the file that comes out of that.</para>
/// </summary>
public sealed class MergeCompressionProbe : IDisposable
{
    private const long GroupBudget = 8L * 1024 * 1024;
    private const int  Sources     = 8;

    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-hc-" + Guid.NewGuid().ToString("N"));

    public MergeCompressionProbe(ITestOutputHelper o)
    {
        _out = o;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>
    /// The merge, run over byte-identical sources at both levels: what the merge level costs the
    /// pass that does it, and what it returns.
    ///
    /// <para>MEASURED, 48 000 trace-carrying prop-dense events, on a machine that was not idle:
    /// the merged file's EVENTS go from 1.95 MB to 1.85 MB (-5.0 %) and the file from 17.25 MB to
    /// 17.16 MB (-0.6 %), for about a third more wall clock on the merge. This is the shape the
    /// level does least for — every event carries four identifiers no two events share, and no
    /// level packs those — and the gap between the two percentages is
    /// <see cref="TheBlockPayloadIsAMinorityOfAMergedFile"/>'s subject.</para>
    /// </summary>
    [Fact]
    public void TheMergeLevelCostsAMinorityOfAMergeAndTheFileKeepsIt()
    {
        const double MB = 1048576.0;

        var paths = BuildSources(eventsPerSource: 6_000);

        // Warm: JIT, ArrayPool growth and the page cache for the sources.
        Merge(paths, "warm-fast", SegmentCompression.Fast);
        Merge(paths, "warm-high", SegmentCompression.High);

        var fast = Best(paths, "fast", SegmentCompression.Fast);
        var high = Best(paths, "high", SegmentCompression.High);
        long fastBlocks = Breakdown(paths, "e2e-fast", SegmentCompression.Fast, GroupBudget).Blocks;
        long highBlocks = Breakdown(paths, "e2e-high", SegmentCompression.High, GroupBudget).Blocks;

        double payloadShrink = 1 - highBlocks / (double)fastBlocks;
        double fileShrink    = 1 - high.Bytes / (double)fast.Bytes;
        double slower        = high.Millis / fast.Millis;

        _out.WriteLine($"  events merged     : {fast.Events:N0}");
        _out.WriteLine($"  flush level (z{SegmentWriter.FlushQuality,2}) : file {fast.Bytes / MB,6:F2} MB  events {fastBlocks / MB,5:F2} MB  merge {fast.Millis,6:F0} ms");
        _out.WriteLine($"  merge level (z{SegmentWriter.MergeQuality,2}) : file {high.Bytes / MB,6:F2} MB  events {highBlocks / MB,5:F2} MB  merge {high.Millis,6:F0} ms");
        _out.WriteLine($"  the merge level shrinks the events {payloadShrink * 100:F1}%, the file {fileShrink * 100:F1}%, " +
                       $"for {(slower - 1) * 100:F0}% more merge time");

        // Same content on both sides — only the level changed.
        Assert.Equal(fast.Events, high.Events);
        Assert.True(high.Bytes < fast.Bytes, "the merge level produced a bigger file than the flush level");

        // The guard is on the EVENTS, because that is the quantity the level controls. Set well
        // below the measured 5.0 % so another build of zstd does not fail this, and far enough
        // above 0 that a merge silently writing at the flush level does.
        Assert.True(payloadShrink > 0.02,
            $"the merge level saved only {payloadShrink * 100:F1}% of the events — the merge is not writing at it");

        // Wall clock on a shared machine, so the bound is loose on purpose: it catches the SHAPE
        // of the answer (the encode is a minority of a merge, not a multiple of it) — the rung
        // itself is guarded by the ladder test, on bytes rather than on time.
        Assert.True(slower < 2.0,
            $"a merge at the merge level took {slower:F2}x one at the flush level — the encode is no longer a minority of the pass");
    }

    /// <summary>
    /// Which rung, measured on the pages themselves: the same events written as pages at every
    /// level, with nothing else of a merge in the way — no index build, no file.
    ///
    /// <para>MEASURED (48 000 events in pages of the production size; the write is timed around
    /// the page builder alone, per event, on a machine that was not idle):</para>
    /// <code>
    ///              id-dense                     text-dense
    ///   level  1   1989 KB           2.9 µs     1101 KB           1.8 µs
    ///   level  3   1972 KB  -0.8 %   3.2        1168 KB  +6.1 %   2.4
    ///   level  6   2005 KB  +0.8 %   3.2        1055 KB  -4.2 %   4.4
    ///   level  9   1995 KB  +0.3 %   3.4         960 KB -12.7 %   4.9
    ///   level 12   1992 KB  +0.2 %   4.5         926 KB -15.8 %   6.7
    ///   level 15   1886 KB  -5.1 %   9.0         906 KB -17.7 %   9.0
    ///   level 19   1885 KB  -5.2 %  14.1         850 KB -22.8 %   164
    /// </code>
    ///
    /// <para>Level 15 is the rung because on events made of identifiers no level below it gives
    /// anything at all, and on events made of text it is where the ladder flattens: level 19 buys
    /// that shape a further 6 % of its events — which are 3 % of its file — for eighteen times
    /// the write. Reading is measured too and does not pay for the choice: the pages written at
    /// 15 are read as fast as the pages written at 1, or faster.</para>
    /// </summary>
    [Theory]
    [InlineData(Shape.IdDense)]
    [InlineData(Shape.TextDense)]
    public void TheLevelLadderStopsAtTheMergeLevel(Shape shape)
    {
        var paths = BuildSources(eventsPerSource: 6_000, shape);

        _out.WriteLine($"  {shape}");
        _out.WriteLine("  level |    pages | vs flush | write µs/event");
        _out.WriteLine("  ------+----------+----------+---------------");

        int[] ladder = [1, 3, 6, 9, 12, 15, 19];
        Assert.Contains(SegmentWriter.FlushQuality, ladder);
        Assert.Contains(SegmentWriter.MergeQuality, ladder);

        WritePages(paths, SegmentWriter.FlushQuality, keep: false);   // warm: JIT, pools, the sources' pages

        var rungs = new Dictionary<int, Rung>();
        foreach (int quality in ladder)
        {
            // Two passes, the faster wins: one rung must not pay for what the machine did meanwhile.
            var rung  = WritePages(paths, quality, keep: true);
            var again = WritePages(paths, quality, keep: false);
            Assert.Equal(rung.Bytes, again.Bytes);
            if (again.WriteMicros < rung.WriteMicros) rung = rung with { WriteMicros = again.WriteMicros };
            rungs[quality] = rung;
        }

        long flush = rungs[SegmentWriter.FlushQuality].Bytes;
        foreach (int quality in ladder)
            _out.WriteLine($"  {quality,5} | {rungs[quality].Bytes / 1024.0,5:F0} KB | {100 - rungs[quality].Bytes * 100.0 / flush,7:F1}% | {rungs[quality].WriteMicros,14:F2}");

        // Reading is the query's side, and the level a page was written at is not its business:
        // whatever the size argument decides, a read must not pay for it.
        foreach (int quality in (int[])[SegmentWriter.FlushQuality, SegmentWriter.MergeQuality])
            _out.WriteLine($"  read every row of the level {quality,2} pages: {ReadPages(rungs[quality].Pages):F2} µs/event");

        long merge = rungs[SegmentWriter.MergeQuality].Bytes;
        long top   = rungs[19].Bytes;

        Assert.True(merge < flush * 0.98,
            $"the merge level is {(1 - merge / (double)flush) * 100:F1}% smaller than the flush level — not enough to write a merge slower for");

        // The rung, as a property rather than as a timing: the top of the ladder has little left
        // to give — a twentieth of the events measured, at up to eighteen times the write. If
        // another build of zstd, or another layout of a page, ever makes it a tenth, this fails
        // and the constant deserves another look — which is the only reason the ladder is a test
        // and not a paragraph.
        Assert.True(top > merge * 0.90,
            $"level 19 is {(1 - top / (double)merge) * 100:F1}% smaller than level {SegmentWriter.MergeQuality} — revisit the rung");
    }

    /// <summary>
    /// RUNTIME-UPGRADE CANARY. What packing one stream costs before it looks at the stream.
    ///
    /// <para>A page is some tens of streams, each packed by itself (a read opens the columns it
    /// needs and no others), so the encoder is entered tens of times a page where LZ4 was entered
    /// once a block. <c>ZstdCodec</c> keeps ONE <c>ZstandardEncoder</c> for a writer's life and
    /// resets it between streams. That is true of the runtime's encoder as it is today and of
    /// nothing else by right, which is the point of keeping it as a test: the assertion is on the
    /// behaviour that would hurt if a runtime changed it — that a stream is packed without
    /// allocating managed memory — and it fails on the upgrade that breaks it, not on the next
    /// time someone profiles a merge.</para>
    /// </summary>
    [Fact]
    public void PackingAStreamAllocatesNothing_AndWhatEachCallCostsIsAffordable()
    {
        // A 64-byte input, so the compression itself is nothing and what remains is the call's
        // fixed cost: resetting the context for a new frame.
        var tiny = new byte[64];
        for (int i = 0; i < tiny.Length; i++) tiny[i] = (byte)(i % 7);

        // And a stream of the size and kind a page holds: 64 KB of this probe's own properties.
        var stream = new byte[64 * 1024];
        int filled = 0;
        using (var source = MergingSegmentEventSource.Open(BuildSources(eventsPerSource: 2_000)))
        {
            while (filled < stream.Length && source.TryReadNext(out var ev))
            {
                int n = Math.Min(ev.Properties.Length, stream.Length - filled);
                ev.Properties[..n].CopyTo(stream.AsSpan(filled));
                filled += n;
            }
        }
        Assert.Equal(stream.Length, filled);

        _out.WriteLine("  fixed cost of a call (64-byte input) and its share of packing a 64 KB stream");
        using var dst = new PooledBytes(1 << 20);

        foreach (int quality in (int[])[SegmentWriter.FlushQuality, SegmentWriter.MergeQuality])
        {
            using var codec = new ZstdCodec(quality);
            for (int i = 0; i < 2_000; i++) { dst.Clear(); codec.Store(tiny, dst); }

            const int N = 20_000;
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < N; i++) { dst.Clear(); codec.Store(tiny, dst); }
            sw.Stop();
            double fixedNs      = sw.Elapsed.TotalMilliseconds * 1e6 / N;
            double allocPerCall = (GC.GetAllocatedBytesForCurrentThread() - allocBefore) / (double)N;

            int reps = quality == SegmentWriter.FlushQuality ? 2_000 : 200;
            for (int i = 0; i < 20; i++) { dst.Clear(); codec.Store(stream, dst); }
            int packed = dst.Length;
            sw.Restart();
            for (int i = 0; i < reps; i++) { dst.Clear(); codec.Store(stream, dst); }
            sw.Stop();
            double streamNs = sw.Elapsed.TotalMilliseconds * 1e6 / reps;

            _out.WriteLine($"    level {quality,2}: fixed {fixedNs / 1000.0,7:F1} µs   a 64 KB stream ({packed / 1024.0:F1} KB packed) "
                         + $"{streamNs / 1000.0,8:F1} µs   ⇒ {100 * fixedNs / streamNs,5:F1} % of it   managed {allocPerCall:F0} B/call");

            // Averaged over twenty thousand calls, so a collection's own few kilobytes do not
            // show: anything the encoder allocated per call would be tens of bytes at the least.
            Assert.True(allocPerCall < 1.0,
                $"level {quality} allocates {allocPerCall:F0} managed B per stream — the encoder is no longer reused as it stands");
        }
    }

    /// <summary>
    /// Where a merged file's bytes actually are — and therefore why events a twentieth to a sixth
    /// smaller are a file half a percent smaller. The level packs the PAGES; the inverted, trigram
    /// and bloom sections go to disk exactly as the index builder serialised them, and they are
    /// nearly all of a segment.
    ///
    /// <para>MEASURED, 48 000 events, one index group:</para>
    /// <code>
    ///   IdDense    18.23 MB  events 10.7 %  inverted 35.2 %  trigram 34.0 %  bloom 20.1 %
    ///   TextDense  37.26 MB  events  2.9 %  inverted 46.0 %  trigram 41.2 %  bloom  9.8 %
    /// </code>
    /// <para>With LZ4 blocks the events were 21.7 % and 9.2 % of the same two files: the pages
    /// halved and quartered them, and the sections did not move. That names where the bytes are
    /// to be attacked next — the index sections are not compressed at all, and they are 89-97 %
    /// of the file.</para>
    /// </summary>
    [Fact]
    public void TheBlockPayloadIsAMinorityOfAMergedFile()
    {
        const double MB = 1048576.0;

        foreach (var shape in new[] { Shape.IdDense, Shape.TextDense })
        {
            var paths  = BuildSources(eventsPerSource: 6_000, shape);
            long budget = SegmentWriter.DefaultGroupPayloadBudgetBytes;
            var b = Breakdown(paths, $"break-{shape}", SegmentCompression.Fast, budget);
            var h = Breakdown(paths, $"break-hc-{shape}", SegmentCompression.High, budget);
            _out.WriteLine(
                $"  {shape}, {b.Groups} group(s), {b.Total / MB:F2} MB file:");
            _out.WriteLine(
                $"    blocks {b.Blocks / MB,6:F2} MB ({b.Blocks * 100.0 / b.Total,4:F1}%) | " +
                $"inverted {b.Inverted / MB,6:F2} MB ({b.Inverted * 100.0 / b.Total,4:F1}%) | " +
                $"trigram {b.Trigram / MB,6:F2} MB ({b.Trigram * 100.0 / b.Total,4:F1}%) | " +
                $"bloom {b.Bloom / MB,5:F2} MB ({b.Bloom * 100.0 / b.Total,4:F1}%)");
            _out.WriteLine(
                $"    merge level: blocks {h.Blocks / MB,6:F2} MB (-{(1 - h.Blocks / (double)b.Blocks) * 100:F1}% of the payload) " +
                $"=> file {h.Total / MB:F2} MB (-{(1 - h.Total / (double)b.Total) * 100:F1}% of the file)");

            // The claim that decides how much the level is worth, asserted rather than printed:
            // whatever the event shape, most of a merged file is index. Set at half the file
            // against a measured 3-11 %, so it only fires when the balance genuinely inverts —
            // which is what rebuilding the index sections is for, and the day the merge level is
            // to be decided again.
            Assert.True(b.Blocks * 2 < b.Total,
                $"{shape}: blocks are {b.Blocks * 100.0 / b.Total:F1}% of the file — the payload is now the majority " +
                "and the merge level is worth deciding again");
            Assert.True(h.Blocks < b.Blocks, $"{shape}: the merge level did not shrink the payload");
        }
    }

    private readonly record struct Sections(int Groups, long Total, long Blocks, long Inverted, long Trigram, long Bloom);

    private Sections Breakdown(List<string> paths, string name, SegmentCompression c, long budget)
    {
        string p = Path.Combine(_dir, name + ".seg");
        using (var source = MergingSegmentEventSource.Open(paths))
        using (var writer = new SegmentWriter(p, budget, c))
        {
            writer.WriteEvents(source, static (count, termsPerEvent) => new SegmentIndexBuilder(count, 5, termsPerEvent), CancellationToken.None);
            writer.Finalise(new NodeId(0), new SegmentId(3UL));
        }

        using var fs = new FileStream(p, FileMode.Open, FileAccess.Read);
        using var br = new BinaryReader(fs);
        fs.Seek(-44, SeekOrigin.End);
        long dirOff = br.ReadInt64();
        br.ReadInt64(); br.ReadInt64();
        long blockIdxOff = br.ReadInt64();

        fs.Seek(dirOff, SeekOrigin.Begin);
        uint groups = br.ReadUInt32();
        long inv = 0, tri = 0, blo = 0;
        for (uint g = 0; g < groups; g++)
        {
            br.ReadUInt32(); br.ReadUInt32(); br.ReadUInt32(); br.ReadUInt32();
            br.ReadInt64();  br.ReadInt64();
            long invOff = br.ReadInt64(), triOff = br.ReadInt64(), bloOff = br.ReadInt64();
            inv += SectionLength(fs, br, invOff);
            tri += SectionLength(fs, br, triOff);
            blo += SectionLength(fs, br, bloOff);
        }

        long total  = fs.Length;
        long blocks = blockIdxOff - 46 - inv - tri - blo;   // everything before the block index that is not a section
        return new Sections((int)groups, total, blocks, inv, tri, blo);

        static long SectionLength(FileStream fs, BinaryReader br, long off)
        {
            if (off <= 0) return 0;
            long save = fs.Position;
            fs.Seek(off, SeekOrigin.Begin);
            long len = br.ReadUInt32() + 4L;
            fs.Seek(save, SeekOrigin.Begin);
            return len;
        }
    }

    private readonly record struct Result(int Events, long Bytes, double Millis);

    private Result Best(List<string> paths, string name, SegmentCompression c)
    {
        var a = Merge(paths, name + "-1", c);
        var b = Merge(paths, name + "-2", c);
        // Same bytes both times; take the faster run — the slower one is scheduler noise.
        Assert.Equal(a.Bytes, b.Bytes);
        return a.Millis <= b.Millis ? a : b;
    }

    private Result Merge(List<string> paths, string name, SegmentCompression compression)
    {
        string merged = Path.Combine(_dir, name + ".seg");
        var sw = Stopwatch.StartNew();
        SegmentInfo info;
        using (var source = MergingSegmentEventSource.Open(paths))
        using (var writer = new SegmentWriter(merged, GroupBudget, compression))
        {
            writer.WriteEvents(source, static (count, termsPerEvent) => new SegmentIndexBuilder(count, 5, termsPerEvent), CancellationToken.None);
            info = writer.Finalise(new NodeId(0), new SegmentId(1UL));
        }
        sw.Stop();
        return new Result((int)info.EventCount, info.CompressedBytes, sw.Elapsed.TotalMilliseconds);
    }

    /// <summary>One rung: the pages' bytes, what writing them cost, and the pages when asked to keep them.</summary>
    private readonly record struct Rung(long Bytes, double WriteMicros, List<byte[]> Pages);

    /// <summary>
    /// The sources' events, in the order a merge reads them, written as pages of the production
    /// size at <paramref name="quality"/>. Timed around the builder alone: reading the sources is
    /// the same at every rung and is not what a level costs.
    /// </summary>
    private static Rung WritePages(List<string> paths, int quality, bool keep)
    {
        using var builder = new PageBuilder(PageBuilder.DefaultMaxRows, PageBuilder.DefaultMaxBytes, quality);
        using var output  = new PooledBytes(1 << 20);
        var  pages = new List<byte[]>();
        long bytes = 0, ticks = 0;
        int  events = 0;

        using (var source = MergingSegmentEventSource.Open(paths))
        {
            while (source.TryReadNext(out var ev))
            {
                long t = Stopwatch.GetTimestamp();
                builder.Add(ev);
                ticks += Stopwatch.GetTimestamp() - t;
                events++;
                if (builder.IsFull) Emit();
            }
        }
        if (builder.RowCount > 0) Emit();
        return new Rung(bytes, Stopwatch.GetElapsedTime(0, ticks).TotalMicroseconds / events, pages);

        void Emit()
        {
            output.Clear();
            long t = Stopwatch.GetTimestamp();
            int length = builder.WriteTo(output);
            ticks += Stopwatch.GetTimestamp() - t;
            bytes += length;
            if (keep) pages.Add(output.Written[..length].ToArray());
        }
    }

    /// <summary>Opens every page and takes every column of every row; the fastest of three passes, per event.</summary>
    private static double ReadPages(List<byte[]> pages)
    {
        using var reader  = new PageReader();
        using var scratch = new PooledBytes(1 << 16);
        double best = double.MaxValue;
        long   sink = 0;
        for (int pass = 0; pass < 3; pass++)
        {
            long rows = 0;
            long t    = Stopwatch.GetTimestamp();
            foreach (byte[] page in pages)
            {
                reader.Open(page);
                int n = reader.RowCount;
                for (int i = 0; i < n; i++)
                {
                    reader.TryGetTraceId(i, out ulong hi, out ulong lo);
                    sink += reader.Timestamps[i] + reader.Ids[i] + reader.Levels[i] + (long)(hi ^ lo ^ reader.SpanId(i))
                          + reader.Template(i).Length + reader.Service(i).Length + reader.ExceptionPayload(i).Length;
                    scratch.Clear();
                    reader.WriteProperties(i, scratch);
                    sink += scratch.Length;
                }
                rows += n;
                reader.Close();
            }
            best = Math.Min(best, Stopwatch.GetElapsedTime(t).TotalMicroseconds / rows);
        }
        GC.KeepAlive(sink);
        return best;
    }

    /// <summary>
    /// The two ends of what a segment's bytes are made of. Both are prop-dense; they differ in
    /// how much of each event is INDEXED, which is what decides how much of the file a
    /// block-level codec can even reach.
    /// </summary>
    public enum Shape
    {
        /// <summary>
        /// Trace-carrying, high-cardinality ids: a trace id, a span id, a wallet id and a
        /// request id per event, every one distinct. Each is an inverted-index term and a bloom
        /// entry of its own, so the index sections outweigh the payload.
        /// </summary>
        IdDense,

        /// <summary>
        /// A service that logs bodies, not identifiers: one 600-byte request excerpt per event,
        /// no traces, three low-cardinality props. The trigram index grows with the text, but
        /// the payload grows faster.
        /// </summary>
        TextDense,
    }

    private List<string> BuildSources(int eventsPerSource, Shape shape = Shape.IdDense)
    {
        string sub = Path.Combine(_dir, $"src-{shape}-{eventsPerSource}");
        if (Directory.Exists(sub))
            return [.. Directory.GetFiles(sub, "*.seg").OrderBy(static f => f)];

        Directory.CreateDirectory(sub);
        var paths = new List<string>(Sources);
        for (int s = 0; s < Sources; s++) paths.Add(WriteSource(sub, s, eventsPerSource, shape));
        return paths;
    }

    /// <summary>
    /// Prop-dense events of the shape a payments service actually emits: eight properties, an
    /// id-heavy mix of high-entropy tokens (GUID-ish request ids, wallet ids) and repeated
    /// low-entropy ones (routes, regions, status codes), traces on every row and an exception on
    /// one in twenty. The mix is what decides what a level is worth: pure repetition flatters it,
    /// pure entropy defeats it.
    /// </summary>
    private static string WriteSource(string dir, int sourceIndex, int events, Shape shape)
    {
        if (shape == Shape.TextDense) return WriteTextDenseSource(dir, sourceIndex, events);

        var pool = new StringInternPool();
        using var hot = new HotTierSegment(events + 1, (long)events * 1024 + (32L << 20));
        int tmplIdx = pool.Intern("Settlement {Stage} for wallet {Wallet} finished with {Status} in {Elapsed} ms");
        int svcIdx  = pool.Intern("Etisalat.Payments.Settlement");

        var rng = new Random(4242 + sourceIndex);
        string[] stages   = ["authorize", "capture", "reconcile", "refund"];
        string[] routes   = ["/api/pay", "/api/topup", "/api/status", "/api/balance"];
        string[] regions  = ["ae-dxb", "ae-auh", "sa-ruh"];
        string[] statuses = ["Succeeded", "Retried", "Declined"];

        long baseTicks = new DateTimeOffset(2026, 7, 30, 0, 0, 0, TimeSpan.Zero).UtcTicks
                       + sourceIndex * (events / 2L) * TimeSpan.TicksPerMillisecond;

        var buf = new ArrayBufferWriter<byte>(1024);
        for (int i = 0; i < events; i++)
        {
            buf.ResetWrittenCount();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(8);
            w.Write("Stage");            w.Write(stages[rng.Next(stages.Length)]);
            w.Write("Wallet");           w.Write("wallet-" + rng.Next(0, 2_000_000).ToString("D9"));
            w.Write("Status");           w.Write(statuses[rng.Next(statuses.Length)]);
            w.Write("http.route");       w.Write(routes[rng.Next(routes.Length)]);
            w.Write("http.status_code"); w.Write(new[] { 200, 201, 400, 404, 500 }[rng.Next(5)]);
            w.Write("Elapsed");          w.Write(Math.Round(rng.NextDouble() * 500, 2));
            w.Write("region");           w.Write(regions[rng.Next(regions.Length)]);
            w.Write("RequestId");        w.Write("0HN" + rng.NextInt64().ToString("x16"));
            w.Flush();

            var h = new LogEventHeader
            {
                Id                       = new EventId((uint)sourceIndex, (uint)i).RawValue,
                TimestampUtcTicks        = baseTicks + i * TimeSpan.TicksPerMillisecond,
                Level                    = (i % 20) == 0 ? LogLevel.Error : LogLevel.Information,
                MessageTemplatePoolIndex = tmplIdx,
                ServiceNamePoolIndex     = svcIdx,
                TraceIdHi                = (ulong)rng.NextInt64(),
                TraceIdLo                = (ulong)rng.NextInt64(),
                SpanId                   = (ulong)rng.NextInt64(),
            };
            var exc = (i % 20) == 0 ? Exception(i) : null;
            if (!hot.TryWrite(h, buf.WrittenSpan, null, exc?.ToBytes())) break;
        }
        hot.Freeze();

        string path = Path.Combine(dir, $"src-{sourceIndex:D2}.seg");
        using var writer = new SegmentWriter(path);
        writer.WriteEvents(hot, pool, SegmentWriter.ComputeSortOrder(hot));
        writer.Finalise(new NodeId(0), new SegmentId((ulong)sourceIndex + 1));
        return path;
    }

    /// <summary>
    /// A service that logs request bodies: field names repeat across every event (what a
    /// compressor lives on), values vary, and none of it is a high-cardinality index term.
    /// </summary>
    private static string WriteTextDenseSource(string dir, int sourceIndex, int events)
    {
        var pool = new StringInternPool();
        using var hot = new HotTierSegment(events + 1, (long)events * 2048 + (32L << 20));
        int tmplIdx = pool.Intern("Outbound {Verb} to {Host} returned {Status}");
        int svcIdx  = pool.Intern("Etisalat.Payments.Gateway");

        var rng = new Random(99 + sourceIndex);
        string[] verbs  = ["POST", "PUT"];
        string[] hosts  = ["mintroute.ae", "ledger.internal", "kyc.internal"];
        string[] cities = ["Dubai", "Abu Dhabi", "Sharjah", "Riyadh"];

        long baseTicks = new DateTimeOffset(2026, 7, 30, 0, 0, 0, TimeSpan.Zero).UtcTicks
                       + sourceIndex * (events / 2L) * TimeSpan.TicksPerMillisecond;

        var buf = new ArrayBufferWriter<byte>(2048);
        for (int i = 0; i < events; i++)
        {
            string body =
                $$"""
                {"merchantReference":"MR-{{rng.Next(100_000, 999_999)}}","amount":{{rng.Next(10, 90_000)}},
                 "currency":"AED","payer":{"name":"Customer {{rng.Next(1, 5000)}}","city":"{{cities[rng.Next(cities.Length)]}}",
                 "country":"AE"},"items":[{"sku":"TOPUP-{{rng.Next(1, 40)}}","qty":1,"unitPrice":{{rng.Next(5, 500)}}},
                 {"sku":"FEE","qty":1,"unitPrice":{{rng.Next(1, 9)}}}],"channel":"mobile-app","attempt":{{rng.Next(1, 3)}},
                 "notes":"settlement window closes at midnight local time, retry policy is exponential backoff"}
                """;

            buf.ResetWrittenCount();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(4);
            w.Write("Verb");    w.Write(verbs[rng.Next(verbs.Length)]);
            w.Write("Host");    w.Write(hosts[rng.Next(hosts.Length)]);
            w.Write("Status");  w.Write(new[] { 200, 201, 502 }[rng.Next(3)]);
            w.Write("Request"); w.Write(body);
            w.Flush();

            var h = new LogEventHeader
            {
                Id                       = new EventId((uint)sourceIndex, (uint)i).RawValue,
                TimestampUtcTicks        = baseTicks + i * TimeSpan.TicksPerMillisecond,
                Level                    = LogLevel.Information,
                MessageTemplatePoolIndex = tmplIdx,
                ServiceNamePoolIndex     = svcIdx,
            };
            if (!hot.TryWrite(h, buf.WrittenSpan)) break;
        }
        hot.Freeze();

        string path = Path.Combine(dir, $"src-{sourceIndex:D2}.seg");
        using var writer = new SegmentWriter(path);
        writer.WriteEvents(hot, pool, SegmentWriter.ComputeSortOrder(hot));
        writer.Finalise(new NodeId(0), new SegmentId((ulong)sourceIndex + 1));
        return path;
    }

    private static ExceptionInfo Exception(int n) => new()
    {
        Type       = "System.InvalidOperationException",
        Message    = "wallet " + n + " is not in a state that permits settlement",
        StackTrace = string.Join('\n', Enumerable.Range(0, 12).Select(f =>
            $"   at Ameto.Payments.Settlement.Step{f}(WalletContext ctx, Int32 attempt) in /src/Settlement.cs:line {100 + f}")),
        Inner      = new ExceptionInfo { Type = "System.TimeoutException", Message = "ledger did not answer in 30s" },
    };
}
