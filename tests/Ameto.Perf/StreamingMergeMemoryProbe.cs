using System.Buffers;
using MessagePack;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Xunit;
using Xunit.Abstractions;

namespace Ameto.Perf;

/// <summary>
/// The point of the streaming merge, measured.
///
/// <para>Compaction used to read every source with <c>ReadAllRaw</c> into a managed
/// <c>List&lt;RawSegmentEvent&gt;</c> (one <c>byte[]</c> per properties payload), copy that into
/// a <see cref="HotTierSegment"/> and index the batch whole — peak ≈ 3× the batch. That is why
/// the merge budgets were 32 MB / 100k events: they were a MEMORY bound wearing a policy hat.</para>
///
/// <para>The writer now pulls from a k-way merged stream and holds one block plus one index
/// group. This probe merges the same source shape at 1×, 2×, 4×, 8× and 16× the size and shows
/// what the merge keeps reachable at its peak staying flat — stated as an absolute ceiling on
/// that state at every size, an absolute bound on what each further merged event may add, and
/// ratios against the smaller merges.</para>
///
/// <para>Beside it, for scale, the cost of merely MATERIALISING the same events: the first and
/// cheapest of the three stages the old pipeline paid for. It is checked only for scaling with
/// the data. It used to be the yardstick (the peak had to undercut it), which tied a merge guard
/// to the query decoder's cost: the decoder then got cheaper (template and service strings
/// shared per enumeration, a lazy exception column), materialising 96k events fell from 44.9 to
/// 29.5 MB, and the guard failed with the merge unchanged.</para>
/// </summary>
public sealed class StreamingMergeMemoryProbe : IDisposable
{
    /// <summary>Small enough to seal several index groups out of a test-sized merge.</summary>
    private const long GroupBudget = 4L * 1024 * 1024;
    private const int  Sources     = 12;

    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-mergemem-" + Guid.NewGuid().ToString("N"));

    public StreamingMergeMemoryProbe(ITestOutputHelper o)
    {
        _out = o;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
        // This probe deliberately grows the heap to tens of MB. Hand it back before the next
        // test class runs — Ameto.Perf disables parallelisation, so a fat gen2 left behind
        // lands squarely on whichever wall-clock probe happens to run next.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>
    /// The k-way merge's string-dedup table is the one thing in the pipeline that is NOT
    /// O(block + group): it holds an entry per distinct template or service name for the whole
    /// merge. With structured templates that is a handful of strings; with a RENDERED message —
    /// a template built by interpolation, which is what <see cref="StringInternPool"/>'s
    /// exhaustion warning exists for — it is one per event, and unbounded it would put back the
    /// memory ceiling the streaming merge removed, at a merged file that may now hold millions
    /// of rows.
    ///
    /// <para>Measured on the SOURCE alone — no writer, no index sink — because that is where the
    /// table lives and the writer's own flat cost would drown it. Ten times the events must not
    /// cost ten times the retention.</para>
    /// </summary>
    [Fact]
    public void TheMergeStreamsStringDedupIsBounded()
    {
        const double MB = 1048576.0;

        MeasureSourceRetention(200, "hc-warm");
        var small = MeasureSourceRetention(2_000,  "hc-small");   // 24k events — inside the cap
        var large = MeasureSourceRetention(20_000, "hc-large");   // 240k events — well past it

        _out.WriteLine(
            $"  dedup retention with a distinct template per event: {small.Events:N0} events " +
            $"{small.Bytes / MB:F1} MB ({small.Bytes / (double)small.Events:F0} B/event) -> " +
            $"{large.Events:N0} events {large.Bytes / MB:F1} MB " +
            $"({large.Bytes / (double)large.Events:F0} B/event)");

        Assert.Equal(small.Events * 10, large.Events);
        // At least a megabyte: something let go meanwhile can take the small measure down to nothing.
        double few = Math.Max(small.Bytes, MB);
        Assert.True(large.Bytes < few * 5,
            $"10x the events retained {large.Bytes / few:F1}x the memory — the dedup table is unbounded");
    }

    /// <summary>Live bytes the merge SOURCE still holds after draining it — the dedup table.</summary>
    private (int Events, long Bytes) MeasureSourceRetention(int eventsPerSource, string name)
    {
        string sub = Path.Combine(_dir, name);
        Directory.CreateDirectory(sub);

        var paths = new List<string>(Sources);
        for (int s = 0; s < Sources; s++)
            paths.Add(WriteSource(sub, s, eventsPerSource, distinctTemplates: true));

        long baseline = SettledBaseline();
        using var source = MergingSegmentEventSource.Open(paths);
        int n = 0;
        while (source.TryReadNext(out var ev)) { if (ev.Id != 0) n++; else n++; }
        long live = GC.GetTotalMemory(forceFullCollection: true) - baseline;
        GC.KeepAlive(source);
        return (n, live);
    }

    /// <summary>
    /// What one further merged event may add to the merge's peak reachable state, over the
    /// 168 000 events from the 2× merge to the 16× one.
    ///
    /// <para>What legitimately grows with the merged size is per PAGE or per GROUP (the block
    /// index, the group directory): well under a byte an event here. The measured slope is a few
    /// bytes BELOW nothing (-2.2 B in Release, -4.1 in Debug), and what moves it is not events:
    /// the 2× merge reads 0.3 to 0.6 MB more than the 16× one, for the reason
    /// <see cref="MaxMergeStateBytes"/> gives, which over this span is 2 to 4 B an event. The span
    /// is 16× and not 8× so that a difference of that size between two readings stays a few
    /// bytes.</para>
    ///
    /// <para>What it lets through. Retention of one entry per merged event, held for the whole
    /// merge, adds its size to the slope: 8 B an event passes, 16 B does not, and what lies
    /// between depends on how the leak allocates. That was measured with throwaway retention in
    /// <c>SegmentWriter.WriteEvents</c> when a group's index named rows — an 8 B id in an array
    /// sized up front read 8.9 B, the same id appended to a <c>List</c>, which over-allocates as
    /// it doubles, 12.6 B, a 16 B record 17.3 B — and the index has changed since: the slope now
    /// starts a few bytes lower, so each of those would read that much lower too.</para>
    /// </summary>
    private const double MaxMarginalBytesPerEvent = 12;

    /// <summary>
    /// Ceiling on what the merge keeps reachable at a group seal, at every size.
    ///
    /// <para>What is read is the heap at the seal over a baseline taken before the merge opened
    /// its sources: what the merge holds BEYOND what the process held already. A buffer the
    /// shared array pool had parked at the baseline is one the process held already, so a merge
    /// that rents it does not show it. The warm-up merge is there to make that the same at every
    /// size: its sources are cut into pages at the cap, as those of every merge from 4× up are.
    /// With a warm-up of 250 events a source the 2× merge read 5.8 MB; with this one, 1.9.</para>
    ///
    /// <para>Measured from 12 000 to 192 000 events (Release; Debug is within 0.3 MB): 3.3 MB at
    /// 1×, 1.9 at 2×, 1.4 to 1.6 MB from 4× to 16×. The two small merges read higher because
    /// their sources are a page or two each, of sizes the warm-up's are not. The ceiling is
    /// 8 MB, 2.4× the largest reading and 5× the readings the slope rests on. By those readings,
    /// and not by a run that held such an array, flat retention of up to about 4.5 MB for the
    /// whole merge passes every assertion here.</para>
    ///
    /// <para>This is the absolute half of the guard. The slope and the ratios compare this
    /// probe's merges with each other, so a cost that is flat in the merged size passes them
    /// however large it is, and only this ceiling fails it. It stood at 32 MB while a group's
    /// index named rows: the merge's state was then 20 to 22 MB at every size, nearly all of it
    /// the build state of the index of the group being sealed. An index of pages holds a filter
    /// a page, and the state at a seal fell to what the table prints.</para>
    /// </summary>
    private const long MaxMergeStateBytes = 8L << 20;

    [Fact]
    public void PeakMergeMemoryIsFlatInTheMergedSegmentSize()
    {
        const double MB = 1048576.0;

        // The JIT, and the array pool grown to the buffers a merge of capped pages rents: see
        // MaxMergeStateBytes for what a smaller warm-up does to the readings.
        Measure(4_000, "warm");

        var m1  = Measure(1_000,  "merge 1x");
        var m2  = Measure(2_000,  "merge 2x");
        var m4  = Measure(4_000,  "merge 4x");
        var m8  = Measure(8_000,  "merge 8x");
        var m16 = Measure(16_000, "merge 16x");

        _out.WriteLine("   events | groups | pages | merge state at peak | materialising the same");
        _out.WriteLine("  --------+--------+-------+---------------------+-----------------------");
        foreach (var r in new[] { m1, m2, m4, m8, m16 })
            _out.WriteLine($"  {r.Events,7:N0} | {r.Groups,6} | {r.Pages,5} | {r.PeakBytes / MB,16:F1} MB | {r.MaterialisedBytes / MB,18:F1} MB");

        double mergePerEvent = (m16.PeakBytes - m2.PeakBytes) / (double)(m16.Events - m2.Events);
        double matPerEvent   = (m16.MaterialisedBytes - m2.MaterialisedBytes) / (double)(m16.Events - m2.Events);
        _out.WriteLine($"  each merged event from {m2.Events:N0} to {m16.Events:N0}: merge state {mergePerEvent:F1} B " +
                       $"(bound {MaxMarginalBytesPerEvent} B), materialising {matPerEvent:F1} B");

        Assert.True(m16.Groups >= 12, $"budget did not cut the merged file: {m16.Groups} group(s)");
        Assert.Equal(m1.Events * 16, m16.Events);

        // The sources must hold data that scales, or a flat merge proves nothing.
        Assert.True(m16.MaterialisedBytes > m1.MaterialisedBytes * 10,
            "the materialised baseline is not scaling — the probe is measuring nothing");

        // The absolute half: however flat, the merge's working state has a size. A cost that does
        // not grow with the merged file passes the slope and the ratios below, and this catches it.
        foreach (var r in new[] { m1, m2, m4, m8, m16 })
            Assert.True(r.PeakBytes < MaxMergeStateBytes,
                $"the {r.Events:N0}-event merge held {r.PeakBytes / MB:F1} MB at a seal (ceiling {MaxMergeStateBytes / MB:F0} MB)");

        // The claim, as a slope: between two multi-group merges, 8× the events apart, each further
        // event adds at most a few bytes to what the merge holds at its peak. The bound is
        // absolute, so a change to another code path's cost cannot move it.
        Assert.True(mergePerEvent < MaxMarginalBytesPerEvent,
            $"each merged event adds {mergePerEvent:F1} B to the merge's peak (bound {MaxMarginalBytesPerEvent} B; " +
            $"materialising adds {matPerEvent:F1} B) — the merge is not streaming");

        // And as ratios: 16× the merged data does not cost 16× the peak.
        Assert.True(m16.PeakBytes < m1.PeakBytes * 1.6,
            $"peak grew with the merged file: {m1.PeakBytes / MB:F1} MB at {m1.Events:N0} events " +
            $"vs {m16.PeakBytes / MB:F1} MB at {m16.Events:N0} — the merge is not streaming");
        Assert.True(m16.PeakBytes < m4.PeakBytes * 1.6,
            $"peak grew with the merged file: {m4.PeakBytes / MB:F1} MB at {m4.Events:N0} events " +
            $"vs {m16.PeakBytes / MB:F1} MB at {m16.Events:N0} — the merge is not streaming");
    }

    /// <param name="PeakBytes">The most the merge kept reachable at any group seal, above a settled baseline.</param>
    /// <param name="Pages">The pages the merged file's groups were indexed by.</param>
    private readonly record struct Result(int Events, int Groups, int Pages, long PeakBytes, long MaterialisedBytes);

    /// <summary>A heap baseline nothing is about to drop: what earlier work left for the finaliser is gone before it is read.</summary>
    private static long SettledBaseline()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    private Result Measure(int eventsPerSource, string name, bool distinctTemplates = false)
    {
        string sub = Path.Combine(_dir, name.Replace(' ', '-'));
        Directory.CreateDirectory(sub);

        var paths = new List<string>(Sources);
        for (int s = 0; s < Sources; s++)
            paths.Add(WriteSource(sub, s, eventsPerSource, distinctTemplates));

        int totalEvents = Sources * eventsPerSource;
        long peak = 0;
        int  groups = 0, pages = 0;

        string mergedPath = Path.Combine(sub, "merged.seg");
        long baseline = SettledBaseline();
        using (var source = MergingSegmentEventSource.Open(paths))
        using (var writer = new SegmentWriter(mergedPath, GroupBudget))
        {
            writer.WriteEvents(source, () => new PeakSink(new PageIndexBuilder(), sealedPages =>
            {
                // Sampled at the seal: the group's index at its fullest, a filter for every page
                // of it, with everything from earlier groups already unreachable.
                long live = GC.GetTotalMemory(forceFullCollection: true) - baseline;
                if (live > peak) peak = live;
                pages += sealedPages;
                groups++;
            }));
            var info = writer.Finalise(new NodeId(0), new SegmentId(1UL));
            Assert.Equal((uint)totalEvents, info.EventCount);
        }

        // What the old pipeline's FIRST stage costs: every event of the batch in managed
        // memory. The tier copy and the batch-wide index build came on top of this.
        long materialised = MeasureMaterialised(paths);

        return new Result(totalEvents, groups, pages, peak, materialised);
    }

    /// <summary>The most of three: whatever else lets go of its memory during a measure takes that one down.</summary>
    private static long MeasureMaterialised(List<string> paths) =>
        Math.Max(MaterialisedOnce(paths), Math.Max(MaterialisedOnce(paths), MaterialisedOnce(paths)));

    private static long MaterialisedOnce(List<string> paths)
    {
        long baseline = SettledBaseline();
        var  held     = new List<List<LogEvent>>(paths.Count);
        foreach (var p in paths)
        {
            using var reader = SegmentReader.Open(p);
            held.Add(Drain(reader.ReadEventsAsync(null, null)));
        }
        long live = GC.GetTotalMemory(forceFullCollection: true) - baseline;
        GC.KeepAlive(held);
        return live;
    }

    private static List<LogEvent> Drain(IAsyncEnumerable<LogEvent> src)
    {
        var list = new List<LogEvent>();
        var e = src.GetAsyncEnumerator();
        try { while (e.MoveNextAsync().GetAwaiter().GetResult()) list.Add(e.Current); }
        finally { e.DisposeAsync().GetAwaiter().GetResult(); }
        return list;
    }

    /// <summary>
    /// Samples the live heap the instant a group seals, then delegates. It is every interface the
    /// builder is, so that the writer cuts, seals and takes ready pages as it does in production.
    /// </summary>
    private sealed class PeakSink(PageIndexBuilder inner, Action<int> onSeal) : ISegmentIndexSink, IReadyPageSink
    {
        public void Add(uint fileOrdinal, in SegmentEventRef ev) => inner.Add(fileOrdinal, in ev);
        public void EndPage() => inner.EndPage();
        public long HeldBytes => inner.HeldBytes;

        public bool Accepts(ReadOnlySpan<byte> section, int pages) => inner.Accepts(section, pages);
        public void AddPage(ReadOnlySpan<byte> section, int pages, int page) => inner.AddPage(section, pages, page);

        public void WriteSections(Stream destination, out long invertedOffset, out long trigramOffset, out long bloomOffset)
        {
            onSeal(inner.Pages);
            inner.WriteSections(destination, out invertedOffset, out trigramOffset, out bloomOffset);
        }

        public void Dispose() => inner.Dispose();
    }

    /// <summary>
    /// One source segment: trace-carrying, prop-dense events, disjoint time ranges per source so
    /// the heap actually has to interleave them (sources overlap by half a range).
    /// </summary>
    /// <param name="distinctTemplates">
    /// Give every event its own message template — a rendered message rather than a structured
    /// one. It is what the merge's string dedup has to stay bounded against, and the shared
    /// template below hides it completely.
    /// </param>
    private static string WriteSource(string dir, int sourceIndex, int events, bool distinctTemplates = false)
    {
        var pool = new StringInternPool();
        using var hot = new HotTierSegment(events + 1, (long)events * 768 + (16L << 20));
        int tmplIdx = pool.Intern("HTTP {Method} {Route} responded {Status} in {Elapsed} ms");
        int svcIdx  = pool.Intern("Cobaltix.API");

        var rng = new Random(1000 + sourceIndex);
        string[] methods = ["GET", "POST", "PUT", "DELETE"];
        string[] routes  = ["/api/pay", "/api/topup", "/api/status", "/api/balance"];

        long baseTicks = new DateTimeOffset(2026, 7, 30, 0, 0, 0, TimeSpan.Zero).UtcTicks
                       + sourceIndex * (events / 2L) * TimeSpan.TicksPerMillisecond;

        var buf = new ArrayBufferWriter<byte>(512);
        for (int i = 0; i < events; i++)
        {
            buf.ResetWrittenCount();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(8);
            w.Write("orderId");          w.Write(rng.Next(0, 10_000_000));
            w.Write("customerId");       w.Write("cust-" + rng.Next(0, 100_000));
            w.Write("http.method");      w.Write(methods[rng.Next(methods.Length)]);
            w.Write("http.route");       w.Write(routes[rng.Next(routes.Length)]);
            w.Write("http.status_code"); w.Write(new[] { 200, 201, 400, 404, 500 }[rng.Next(5)]);
            w.Write("duration_ms");      w.Write(Math.Round(rng.NextDouble() * 500, 2));
            w.Write("region");           w.Write("ae-dxb");
            w.Write("RequestId");        w.Write("0HN" + rng.Next().ToString("x"));
            w.Flush();

            var h = new LogEventHeader
            {
                Id                       = new EventId((uint)sourceIndex, (uint)i).RawValue,
                TimestampUtcTicks        = baseTicks + i * TimeSpan.TicksPerMillisecond,
                Level                    = LogLevel.Information,
                MessageTemplatePoolIndex = tmplIdx,
                ServiceNamePoolIndex     = svcIdx,
                TraceIdHi                = (ulong)rng.NextInt64(),
                TraceIdLo                = (ulong)rng.NextInt64(),
                SpanId                   = (ulong)rng.NextInt64(),
            };
            string? tmpl = distinctTemplates
                ? $"HTTP GET /api/pay/{sourceIndex}/{i} responded 200 in {i % 500} ms for cust-{i}"
                : null;
            if (!hot.TryWrite(h, buf.WrittenSpan, tmpl)) break;
        }
        hot.Freeze();

        string path = Path.Combine(dir, $"src-{sourceIndex}.seg");
        using var writer = new SegmentWriter(path);
        writer.WriteEvents(hot, pool, SegmentWriter.ComputeSortOrder(hot));
        writer.Finalise(new NodeId(0), new SegmentId((ulong)sourceIndex + 1));
        return path;
    }
}
