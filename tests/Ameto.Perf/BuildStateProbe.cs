using System.Buffers;
using System.Diagnostics.Tracing;
using MessagePack;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Testing;
using Xunit;
using Xunit.Abstractions;

namespace Ameto.Perf;

/// <summary>
/// What one flush and one merge keep reachable in the managed heap while they run, against what
/// <c>StorageEngine</c> prices them at when it settles how many may run at once
/// (<c>StorageEngine.FlushBuildBytes</c>, <c>StorageEngine.MergeBuildBytes</c>).
///
/// <para>Read at every page end, every 1 024th row, every row of 64 KB or more and every group
/// seal, after a full blocking collection: what is HELD, not what was allocated. Two figures
/// come of a reading (see <see cref="Heap"/>). What the build has IN USE is the one a price is
/// held to: it is the same whatever ran before in the process. Beside it is printed what the
/// build left IDLE in the array pool at the most: buffers it handed back, which the pool keeps
/// until the runtime trims it. That is memory too, and no price covers it; the live heap, which
/// has both, moves by tens of MB with what earlier work left in the pool and with how soon it
/// is trimmed.</para>
///
/// <para>The figures are a process's, so nothing else may run beside a reading: the assembly
/// runs its classes one at a time (AssemblyInfo.cs).</para>
///
/// <para><b>What the prices cover, and what they do not.</b> A case marked covered asserts that the
/// price is at least 1.1 times what the build held: the price is the worst shape's, and the
/// probe watches that it covers the shape, not how closely. A case not marked is one the price
/// does NOT cover today; its figure is printed and nothing is asserted. Those cases are what is
/// to be bounded before this format is released, by a change that then marks them covered:</para>
/// <list type="bullet">
/// <item>a merge that unpacks pages of one large value each (2 sources of 4 MB pages: 157 MB):
/// what its sources hold is priced, and it is the WRITER that holds the rest, several copies of
/// the value at once.</item>
/// </list>
///
/// <para>Closed since: a merge of many sources. It held an unpacked page of every source at
/// once, whatever their number (64 of a wide schema: 254 MB against a price of 96). A source is
/// now read when the merge comes to its rows and gives back what it held after its last, a
/// source is priced by its largest page and its widest (<c>StorageEngine.MergeSourceBytes</c>,
/// held to what <see cref="WhatASourceHolds"/> reads), and the planner takes no run whose
/// sources would hold more together than a merge may. <see cref="WhatAMergeHolds"/> merges the
/// run the planner takes of the sources it is given, and holds it to the writer's part and
/// that run's sources.</para>
///
/// <para>Closed since: rows that each bring property names no other row has. The page index's
/// lists of a group's buckets and names grew with them (a flush had 75 MB in use and left 62 MB
/// idle in the pool, a merge of 8 such sources had 100 MB) until the lists were bounded
/// (<c>PageIndexFormat.MaxListed</c>): 15 MB and 40 MB now.</para>
/// </summary>
public sealed class BuildStateProbe : IDisposable
{
    private const double MB          = 1048576.0;
    private const long   DefaultTier = 64L * 1024 * 1024;   // HotTier.MaxSizeBytes as it ships

    /// <summary>How far above what a build held its price has to be, where the price covers it.</summary>
    private const double Margin = 1.1;

    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-buildstate-" + Guid.NewGuid().ToString("N"));

    public BuildStateProbe(ITestOutputHelper o)
    {
        _out = o;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        TestDataDirectory.Delete(_dir);
        // Tens of MB of heap and a grown pool: handed back before a wall-clock probe runs next.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>What a tier's events are like.</summary>
    public enum Shape
    {
        /// <summary>Eight properties of an HTTP request log, a trace and a span id of its own on every row.</summary>
        Thin,
        /// <summary>Eight properties a row, their names drawn from 20 000: more names than a page has columns for.</summary>
        Wide,
        /// <summary>Eight properties a row whose names no other row has.</summary>
        Unique,
        /// <summary>A large event: one property of so many KB, and an exception of so many.</summary>
        Fat,
    }

    // ── A flush ──────────────────────────────────────────────────────

    /// <summary>
    /// One flush of a full tier, or several at once on threads of their own. The last two rows are
    /// the largest events the default limits admit (<c>Ingestion.MaxEventPayloadBytes</c> of
    /// properties, and an exception the size of an OTLP request) and the worst tier measured: one
    /// event with the properties' limit raised as far as it goes, which is why the flush price is
    /// what it is.
    /// </summary>
    [Theory]
    [InlineData(Shape.Thin,    64, 4,    0,    0)]
    [InlineData(Shape.Wide,    64, 4,    0,    0)]
    [InlineData(Shape.Unique,  64, 1,    0,    0)]
    [InlineData(Shape.Thin,   256, 1,    0,    0)]   // a tier four times the default
    [InlineData(Shape.Unique, 256, 1,    0,    0)]
    [InlineData(Shape.Fat,     64, 1,   64, 8192)]
    [InlineData(Shape.Fat,     64, 1, 7680, 7680)]
    public void WhatAFlushHolds(Shape shape, int tierMb, int atOnce, int propertyKb, int exceptionKb)
    {
        long tierBytes = tierMb * 1024L * 1024;
        var  rows      = new Rows(shape, propertyKb * 1024, exceptionKb * 1024);
        var  pool      = new StringInternPool();

        // The JIT, on a tier too small to leave the pool the buffers of a full one.
        Flush(pool, new Rows(Shape.Thin), DefaultTier, tiers: 1, events: 500, "warm");

        var    r     = Flush(pool, rows, tierBytes, atOnce, int.MaxValue, "measured");
        long   held  = r.InUse / atOnce;
        long   price = StorageEngine.FlushBuildBytes(tierBytes);
        _out.WriteLine(
            $"  {rows,-22} | tier {tierMb,3} MB | {atOnce} at once | {r.EventsPerTier,9:N0} events a tier | " +
            $"a flush holds {held / MB,6:F1} MB and leaves up to {r.Idle / atOnce / MB,5:F1} MB idle in the pool | " +
            $"priced {price / MB,6:F1} MB = {price / (double)Math.Max(1, held),5:F1}x{r.Unsized}");

        Assert.True(held * Margin <= price,
            $"a flush of a {tierMb} MB tier of {rows} held {held / MB:F1} MB, and StorageEngine prices it at " +
            $"{price / MB:F1} MB: under {Margin}x of what it costs");
    }

    private readonly record struct FlushResult(int EventsPerTier, long InUse, long Idle, string Unsized);

    private FlushResult Flush(StringInternPool pool, Rows rows, long tierBytes, int tiers, int events, string name)
    {
        string sub = Path.Combine(_dir, name);
        Directory.CreateDirectory(sub);

        var hot = new HotTierSegment[tiers];
        try
        {
            for (int t = 0; t < tiers; t++) hot[t] = FullTier(pool, seed: 7 + t, rows, events, tierBytes);

            using var heap = Heap.Start();
            var failed  = new Exception?[tiers];
            var threads = new Thread[tiers];
            for (int t = 0; t < tiers; t++)
            {
                int at = t;
                threads[t] = new Thread(() =>
                {
                    try
                    {
                        // As StorageEngine.FlushToCold: the order is the flush's own, and counted.
                        int[] order = SegmentWriter.ComputeSortOrder(hot[at]);
                        using var writer = new SegmentWriter(Path.Combine(sub, $"flush-{at}.seg"));
                        writer.WriteEvents(new HotTierEventSource(hot[at], pool, order, 0, order.Length),
                                           () => new SamplingSink(new PageIndexBuilder(), heap));
                        heap.Sample();
                        writer.Finalise(new NodeId(0), new SegmentId((ulong)at + 1));
                        heap.Sample();
                        GC.KeepAlive(order);
                    }
                    catch (Exception ex) { failed[at] = ex; }
                });
            }
            foreach (var th in threads) th.Start();
            foreach (var th in threads) th.Join();
            foreach (var ex in failed) if (ex is not null) throw new InvalidOperationException("a flush failed", ex);

            return new FlushResult(hot[0].Count, heap.InUse, heap.Idle, heap.Unsized);
        }
        finally
        {
            foreach (var h in hot) h?.Dispose();
        }
    }

    // ── A merge ──────────────────────────────────────────────────────

    /// <summary>
    /// One merge into groups of the default budget, of sources whose rows interleave in time (no
    /// page of a source can be moved into the output as it is: each is unpacked and packed anew)
    /// or lie one source after another (every page is moved). A source of 40 960 or 5 120 rows is
    /// cut into pages of the default size; a source of large events is a page an event.
    /// <paramref name="covered"/>: whether the price covers the case today (see the class).
    ///
    /// <para>WHAT IS MERGED is the run the planner takes of these sources where a merge may hold
    /// what it may on a host with room (<see cref="SourcesBudget"/>): all of them, or as many as
    /// can be held together (<paramref name="taken"/>, which the planner is held to). THE PRICE is
    /// the writer's part and what that run's sources hold, each by its largest page and its
    /// widest — never more than a build permit stands for, which is how the run was chosen.</para>
    /// </summary>
    [Theory]
    [InlineData(Shape.Thin,    8, 40_960, false,    0,  8, true)]    // MergeMinSources, full pages
    [InlineData(Shape.Thin,    8, 40_960, true,     0,  8, true)]
    [InlineData(Shape.Thin,   64,  5_120, false,    0, 55, true)]    // as many rows from eight times the sources
    [InlineData(Shape.Wide,    8, 40_960, false,    0,  8, true)]
    [InlineData(Shape.Fat,     8,      4, true,  4096,  8, true)]    // pages of 4 MB, every one moved
    [InlineData(Shape.Wide,   64,  5_120, false,    0, 21, true)]    // was 254 MB in use, all 64 held at once
    [InlineData(Shape.Unique,  8, 40_960, false,    0,  8, true)]
    [InlineData(Shape.Fat,     2,      4, false, 4096,  2, false)]   // the same pages, every one unpacked
    public void WhatAMergeHolds(Shape shape, int sources, int perSource, bool disjoint, int propertyKb, int taken, bool covered)
    {
        var rows = new Rows(shape, propertyKb * 1024);
        Merge(WriteSources("warm", new Rows(Shape.Thin), 2, 500, disjoint), "warm");

        var given = new List<SegmentInfo>(sources);
        foreach (string p in WriteSources("measured", rows, sources, perSource, disjoint))
        {
            using var reader = SegmentReader.Open(p, computeUncompressedBytes: true);
            given.Add(reader.Info);
        }
        given.Sort(static (a, b) => a.MinTimestampTicks.CompareTo(b.MinTimestampTicks));

        // The run of a bucket that is closed, as the engine chooses it: no fan-in to wait for, and
        // the one bound that cuts these sources is what a merge may hold of them.
        var run = StorageEngine.SelectMergeRun(given, StorageEngine.MergeSealedMinSources, long.MaxValue / 4, long.MaxValue / 8, SourcesBudget);
        Assert.NotNull(run);
        Assert.Equal(taken, run.Count);

        long sourceBytes = 0, largestPage = 0, events = 0;
        var  paths = new List<string>(run.Count);
        foreach (var s in run)
        {
            paths.Add(s.FilePath);
            sourceBytes += s.UncompressedBytes;
            events      += s.EventCount;
            largestPage  = Math.Max(largestPage, s.LargestPageStagedBytes);
        }

        var  r       = Merge(paths, "merged");
        long writer  = StorageEngine.MergeWriterBytes(SegmentWriter.DefaultGroupPayloadBudgetBytes);
        long ofThem  = StorageEngine.MergeRunSourceBytes(run);
        long price   = writer + ofThem;
        _out.WriteLine(
            $"  {rows,-22} | {taken,2} of {sources,2} sources of {perSource,6:N0} rows ({sourceBytes / MB / taken,6:F2} MB each, " +
            $"largest page {largestPage / MB,5:F2} MB) | {(disjoint ? "one after another" : "interleaved      ")} | " +
            $"{r.Groups} group(s), {r.Pages} pages ({r.Moved} moved), {r.Held,2} sources held at once | holds {r.InUse / MB,6:F1} MB " +
            $"and leaves up to {r.Idle / MB,5:F1} MB idle in the pool | " +
            $"priced {price / MB,5:F1} MB = {writer / MB:F0} the writer + {ofThem / MB,5:F1} the sources" +
            $"{(covered ? "" : ": NOT COVERED, to be bounded before this format is released")}{r.Unsized}");

        Assert.Equal(events, r.Events);
        // The run was chosen to hold no more of its sources than a merge may, and a merge may hold
        // what a build permit stands for, less the writer's part.
        Assert.True(ofThem <= SourcesBudget, $"the run's sources are priced {ofThem / MB:F1} MB, over the {SourcesBudget / MB:F1} MB a merge may hold");
        Assert.Equal(disjoint ? 1 : taken, r.Held);
        if (covered)
            Assert.True(r.InUse * Margin <= price,
                $"a merge of {taken} sources of {rows} held {r.InUse / MB:F1} MB, and StorageEngine prices it at " +
                $"{price / MB:F1} MB: under {Margin}x of what it costs");
    }

    /// <summary>
    /// What a merge may hold of its sources on a host with room, with the tier and the groups as
    /// they ship: a build permit is a flush's 175 MB there, and the writer's part of a merge is
    /// 32 MB of it.
    /// </summary>
    private static readonly long SourcesBudget = StorageEngine.MergeSourcesBudget(
        Math.Max(StorageEngine.FlushBuildBytes(DefaultTier), StorageEngine.MergeBuildBytes(SegmentWriter.DefaultGroupPayloadBudgetBytes)),
        long.MaxValue, SegmentWriter.DefaultGroupPayloadBudgetBytes);

    private readonly record struct MergeResult(int Events, int Groups, int Pages, long Moved, int Held, long InUse, long Idle, string Unsized);

    // ── What a merge's sources hold ───────────────────────────────────────

    /// <summary>
    /// Sources whose rows interleave, read as a merge reads them and with no writer: what is in
    /// use is theirs alone, a page in hand of every one. THE PRICE of a source
    /// (<c>StorageEngine.MergeSourceBytes</c>) is by its largest page and its widest, and is held
    /// here to every shape: rows of a few properties, of two thousand, a page that is one large
    /// property (which a source holds four and a half times over: packed, unpacked, and rebuilt
    /// into a buffer that grew by doubling), a page that is one large exception.
    /// </summary>
    [Theory]
    [InlineData(Shape.Thin,   8, 40_960,    0,    0)]
    [InlineData(Shape.Thin,  32,  1_000,    0,    0)]    // files of a quarter of a page
    [InlineData(Shape.Wide,   8, 40_960,    0,    0)]
    [InlineData(Shape.Unique, 8, 40_960,    0,    0)]
    [InlineData(Shape.Fat,    4,      4, 1024,    0)]
    [InlineData(Shape.Fat,    2,      4, 4096,    0)]
    [InlineData(Shape.Fat,    2,      4, 4300,    0)]    // just over a size the pool has arrays of
    [InlineData(Shape.Fat,    2,      4,   64, 4096)]
    [InlineData(Shape.Fat,    2,      4,   64, 8192)]
    public void WhatASourceHolds(Shape shape, int sources, int perSource, int propertyKb, int exceptionKb)
    {
        var rows = new Rows(shape, propertyKb * 1024, exceptionKb * 1024);
        Read(WriteSources("warm", new Rows(Shape.Thin), 2, 500, disjoint: false), out _);

        var  paths = WriteSources("read", rows, sources, perSource, disjoint: false);
        long largest = 0, widest = 0, payload = 0, price = 0;
        foreach (string p in paths)
        {
            using var reader = SegmentReader.Open(p, computeUncompressedBytes: true);
            largest = Math.Max(largest, reader.Info.LargestPageStagedBytes);
            widest  = Math.Max(widest, reader.Info.WidestPageChunks);
            payload += reader.Info.UncompressedBytes;
            price   += StorageEngine.MergeSourceBytes(reader.Info);
        }

        var (inUse, idle, unsized) = Read(paths, out int held);
        _out.WriteLine(
            $"  {rows,-22} | {sources,2} sources of {perSource,6:N0} rows ({payload / MB / sources,6:F2} MB each) | largest page {largest / 1024.0,8:F0} KB, " +
            $"widest {widest,5} chunks | {held,2} held at once | a source holds {inUse / MB / held,6:F2} MB " +
            $"= {inUse / (double)held / largest,5:F2} of its largest page, priced {price / MB / sources,6:F2} MB; up to {idle / MB,5:F1} MB idle in the pool{unsized}");

        Assert.Equal(sources, held);
        Assert.True(inUse * Margin <= price,
            $"{sources} sources of {rows} held {inUse / MB:F2} MB, and StorageEngine prices them at {price / MB:F2} MB: under {Margin}x of what they cost");
    }

    /// <summary>Reads <paramref name="paths"/> as a merge does, row by row and with no writer: what is held is the sources' alone.</summary>
    private (long InUse, long Idle, string Unsized) Read(List<string> paths, out int heldAtOnce)
    {
        using var heap   = Heap.Start();
        using var source = MergingSegmentEventSource.Open(paths);
        for (int n = 0; source.TryReadNext(out var ev); n++)
            if ((n & 1023) == 0 || ev.Properties.Length + ev.ExceptionPayload.Length >= 64 * 1024) heap.Sample();
        heldAtOnce = source.MostSourcesHeldAtOnce;
        return (heap.InUse, heap.Idle, heap.Unsized);
    }

    private MergeResult Merge(List<string> paths, string name)
    {
        string merged = Path.Combine(_dir, name + ".seg");
        int groups = 0, pages = 0;

        long movedBefore = Interlocked.Read(ref SegmentWriter.PagesCopied);
        using var heap   = Heap.Start();
        SegmentInfo info;
        int held;
        using (var source = MergingSegmentEventSource.Open(paths))
        // As StorageEngine.MergeToCold: the merge's own compression level.
        using (var writer = new SegmentWriter(merged, SegmentWriter.DefaultGroupPayloadBudgetBytes, SegmentCompression.High))
        {
            writer.WriteEvents(source, () => new SamplingSink(new PageIndexBuilder(), heap, sealedPages =>
            {
                pages += sealedPages;
                groups++;
            }));
            heap.Sample();
            info = writer.Finalise(new NodeId(0), new SegmentId(1UL));
            heap.Sample();
            held = source.MostSourcesHeldAtOnce;
        }
        return new MergeResult((int)info.EventCount, groups, pages,
                               Interlocked.Read(ref SegmentWriter.PagesCopied) - movedBefore, held, heap.InUse, heap.Idle, heap.Unsized);
    }

    /// <summary>
    /// <paramref name="sources"/> files of <paramref name="perSource"/> rows each. Interleaved: a
    /// row's neighbours in time are the other sources' rows, so no page of one source can be moved
    /// into the output as it is. Disjoint, and packed as a merge packs (a merge packs a page a
    /// flush wrote anew, once): every page can.
    /// </summary>
    private List<string> WriteSources(string name, Rows rows, int sources, int perSource, bool disjoint)
    {
        string sub = Path.Combine(_dir, "sources-" + name);
        Directory.CreateDirectory(sub);

        var pool  = new StringInternPool();
        var paths = new List<string>(sources);
        for (int s = 0; s < sources; s++)
        {
            long first = disjoint ? (long)s * perSource : s;
            long step  = disjoint ? 1 : sources;
            var  level = disjoint ? SegmentCompression.High : SegmentCompression.Fast;
            string path = Path.Combine(sub, $"src-{s}.seg");

            // A tier takes as many rows as fit it; a source of more is the merge of as many tiers.
            var parts = new List<string>();
            for (int written = 0; written < perSource; )
            {
                using var hot = FullTier(pool, seed: 100 + s * 31 + parts.Count, rows, perSource - written, DefaultTier,
                                         first + written * step, step);
                string part = Path.Combine(sub, $"src-{s}-part-{parts.Count}.seg");
                Write(part, new HotTierEventSource(hot, pool, SegmentWriter.ComputeSortOrder(hot)), level);
                parts.Add(part);
                written += hot.Count;
            }
            if (parts.Count == 1) File.Move(parts[0], path);
            else
            {
                using (var whole = MergingSegmentEventSource.Open(parts)) Write(path, whole, level);
                foreach (string part in parts) File.Delete(part);
            }
            paths.Add(path);
        }
        return paths;

        static void Write(string path, ISegmentEventSource source, SegmentCompression level)
        {
            using var writer = new SegmentWriter(path, SegmentWriter.DefaultGroupPayloadBudgetBytes, level);
            writer.WriteEvents(source, static () => new PageIndexBuilder());
            writer.Finalise(new NodeId(0), new SegmentId(1UL));
        }
    }

    // ── What is measured, and on what ────────────────────────────────

    /// <summary>
    /// What a build holds, at its highest reading: the live heap over a baseline less what the
    /// shared array pools hold idle, which is what the build has IN USE, and that idle part apart.
    ///
    /// <para>The pools are why what is IN USE is the figure a price is held to. A buffer a build has
    /// handed back stays in the pool, and in the live heap, until the runtime trims the pool: at the
    /// next collection where memory is short, after half a minute where it is not. A buffer an
    /// earlier build left in the pool is in the baseline, and leaves it when one of this build's
    /// collections trims it. So the live heap over the baseline read one flush of one 15 MB event
    /// as 112, 135, 147 and 160 MB, by what had run before it in the process. What the pools keep
    /// idle is theirs to drop when memory is short; what a build has in use is not.</para>
    ///
    /// <para>The pools say what they do (<c>System.Buffers.ArrayPoolEventSource</c>), and the idle
    /// bytes are counted from that against what they held at the baseline: in on a return the pool
    /// kept, out on a rent it served and on a trim. One reading at a time: a collection and the
    /// figures after it, whichever thread asks.</para>
    /// </summary>
    private sealed class Heap : EventListener
    {
        /// <summary>The shared pools by their id in the events, with the bytes of an element.</summary>
        private static readonly Dictionary<int, int> ElementBytes = PoolsByTheirId();

        /// <summary>
        /// An event names a pool by its id and a buffer by its length in elements, not by its element.
        /// So every pool a build can rent from is asked its id beforehand: those of the simple types,
        /// and those of every struct of the assemblies a build runs in, most of them private to the
        /// class that rents them (a column's value references, a flush's sort keys).
        /// </summary>
        private static Dictionary<int, int> PoolsByTheirId()
        {
            var pools = new Dictionary<int, int>();
            var sizeOf = typeof(System.Runtime.CompilerServices.Unsafe).GetMethod(nameof(System.Runtime.CompilerServices.Unsafe.SizeOf))!;
            Type[] simple =
            [
                typeof(byte), typeof(sbyte), typeof(bool), typeof(char), typeof(short), typeof(ushort), typeof(int), typeof(uint),
                typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(Int128), typeof(Guid), typeof(string), typeof(object),
            ];
            foreach (Type type in simple) Add(type);
            foreach (var assembly in new[] { typeof(SegmentWriter).Assembly, typeof(PageIndexBuilder).Assembly, typeof(StringInternPool).Assembly })
            {
                Type?[] types;
                try { types = assembly.GetTypes(); }
                catch (System.Reflection.ReflectionTypeLoadException ex) { types = ex.Types; }
                foreach (Type? type in types)
                    if (type is { IsValueType: true, ContainsGenericParameters: false, IsByRefLike: false }) Add(type);
            }
            return pools;

            void Add(Type element)
            {
                try
                {
                    object pool = typeof(ArrayPool<>).MakeGenericType(element).GetProperty(nameof(ArrayPool<byte>.Shared))!.GetValue(null)!;
                    pools[pool.GetHashCode()] = element.IsValueType
                        ? (int)sizeOf.MakeGenericMethod(element).Invoke(null, null)!
                        : IntPtr.Size;
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or TypeLoadException
                                               or System.Reflection.TargetInvocationException)
                {
                    // A type no array can be made of: no pool of it either.
                }
            }
        }

        private readonly Lock _gate = new();
        private long _baseline;
        private long _idle;      // what the pools hold idle, against what they held at the baseline
        private long _unsized;   // elements that went through a pool whose element this probe has no size for
        private long _inUse;
        private long _idlePeak;
        private volatile bool _on;

        public static Heap Start()
        {
            var heap = new Heap();
            heap._baseline = SettledBaseline();
            heap._on = true;
            return heap;
        }

        public long InUse => Volatile.Read(ref _inUse);

        /// <summary>The most the pools held idle over what they held at the baseline: what the build handed back and they kept.</summary>
        public long Idle  => Volatile.Read(ref _idlePeak);

        /// <summary>Said beside a figure that left something out: a pool of an element type not listed above was used.</summary>
        public string Unsized => Interlocked.Read(ref _unsized) is var n && n >= 65_536
            ? $" | {n:N0} elements went through a pool this probe has no element size for (Heap.PoolsByTheirId)"
            : "";

        public void Sample()
        {
            lock (_gate)
            {
                // A pool trims after a collection, on the finaliser's thread: the trim that followed
                // the collection before this one has run, and been counted, before this one is read.
                GC.WaitForPendingFinalizers();
                long idle = Interlocked.Read(ref _idle);
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
                long live = GC.GetTotalMemory(forceFullCollection: false) - _baseline;
                if (idle > _idlePeak) Volatile.Write(ref _idlePeak, idle);
                if (live - idle > _inUse) Volatile.Write(ref _inUse, live - idle);
            }
        }

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "System.Buffers.ArrayPoolEventSource") EnableEvents(source, EventLevel.Verbose);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            // Every event of the source that names a buffer begins: its id, its length in elements, its pool's id.
            if (!_on || e.Payload is not { Count: >= 3 } payload) return;
            int sign = e.EventName switch
            {
                // A rent says BufferRented; one the pool could not serve says BufferAllocated as well.
                // A return says BufferReturned; one the pool did not keep says BufferDropped as well.
                "BufferReturned" or "BufferAllocated"                 => 1,
                "BufferRented" or "BufferDropped" or "BufferTrimmed"  => -1,
                _                                                     => 0,
            };
            if (sign == 0 || payload[1] is not int elements || payload[2] is not int pool) return;
            if (ElementBytes.TryGetValue(pool, out int bytes)) Interlocked.Add(ref _idle, (long)sign * elements * bytes);
            else Interlocked.Add(ref _unsized, elements);
        }
    }

    /// <summary>A heap baseline nothing is about to drop: what earlier work left for the finaliser is gone before it is read.</summary>
    private static long SettledBaseline()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    /// <summary>
    /// Reads the heap where a build holds the most — a page about to be closed, a group about to
    /// be sealed, a large row just taken — and through a page as it fills, then delegates. It is
    /// every interface the builder is, so that the writer cuts, seals and takes ready pages as it
    /// does in production.
    /// </summary>
    private sealed class SamplingSink(PageIndexBuilder inner, Heap heap, Action<int>? onSeal = null)
        : ISegmentIndexSink, IReadyPageSink
    {
        private int _rows;

        public void Add(uint fileOrdinal, in SegmentEventRef ev)
        {
            inner.Add(fileOrdinal, in ev);
            if ((++_rows & 1023) == 0 || ev.Properties.Length + ev.ExceptionPayload.Length >= 64 * 1024) heap.Sample();
        }

        public void EndPage()
        {
            heap.Sample();
            inner.EndPage();
        }

        public bool Accepts(ReadOnlySpan<byte> section, int pages) => inner.Accepts(section, pages);

        public void AddPage(ReadOnlySpan<byte> section, int pages, int page)
        {
            inner.AddPage(section, pages, page);
            heap.Sample();
        }

        public void WriteSections(Stream destination, out long invertedOffset, out long trigramOffset, out long bloomOffset)
        {
            heap.Sample();
            onSeal?.Invoke(inner.Pages);
            inner.WriteSections(destination, out invertedOffset, out trigramOffset, out bloomOffset);
            heap.Sample();
        }

        public void Dispose() => inner.Dispose();
    }

    /// <summary>The rows a tier is filled with: a shape, and for <see cref="Shape.Fat"/> the bytes of its property and of its exception.</summary>
    private readonly record struct Rows(Shape Shape, int PropertyBytes = 0, int ExceptionBytes = 0)
    {
        public override string ToString() => Shape == Shape.Fat
            ? $"Fat {PropertyBytes / 1024} KB + {ExceptionBytes / 1024} KB"
            : Shape.ToString();
    }

    /// <summary>
    /// A tier as the engine makes it, written until it refuses a row or <paramref name="events"/>
    /// are in. The text of a large event is words drawn at random: the page index keeps a set of
    /// the grams of a page's text, and text that repeats itself would cost it less than a body or
    /// an encoded blob does.
    /// </summary>
    private static HotTierSegment FullTier(StringInternPool pool, int seed, Rows rows, int events, long tierBytes,
                                           long firstMs = 0, long stepMs = 1)
    {
        var hot = new HotTierSegment(HotTierSegment.EventCapacityFor(tierBytes), tierBytes);
        int tmplIdx = pool.Intern("HTTP {Method} {Route} responded {Status} in {Elapsed} ms");
        int svcIdx  = pool.Intern("Etisalat.API");

        var rng = new Random(seed);
        string[] methods = ["GET", "POST", "PUT", "DELETE"];
        string[] routes  = ["/api/pay", "/api/topup", "/api/status", "/api/balance"];
        int[]    codes   = [200, 201, 400, 404, 500];
        string[] words   = Vocabulary(rng, 4_000);

        long baseTicks = new DateTimeOffset(2026, 7, 30, 0, 0, 0, TimeSpan.Zero).UtcTicks;
        var  text      = new System.Text.StringBuilder(1_200);
        var  buf       = new ArrayBufferWriter<byte>(2_048);
        var  exception = new ArrayBufferWriter<byte>(16);
        for (int i = 0; i < events && !hot.IsFull; i++)
        {
            buf.ResetWrittenCount();
            exception.ResetWrittenCount();
            var w = new MessagePackWriter(buf);
            switch (rows.Shape)
            {
                case Shape.Wide:
                    w.WriteMapHeader(8);
                    for (int p = 0; p < 8; p++)
                    {
                        // Distinct in a row (a different 2 500 each), 20 000 over the tier.
                        w.Write("field_" + (p * 2_500 + rng.Next(2_500)));
                        if ((p & 1) == 0) w.Write(rng.Next(0, 1_000_000)); else w.Write(words[rng.Next(words.Length)]);
                    }
                    break;

                case Shape.Unique:
                    w.WriteMapHeader(8);
                    for (int p = 0; p < 8; p++)
                    {
                        w.Write("k" + seed + "_" + i + "_" + p);
                        if ((p & 1) == 0) w.Write(rng.Next(0, 1_000_000)); else w.Write(words[rng.Next(words.Length)]);
                    }
                    break;

                case Shape.Fat:
                    w.WriteMapHeader(2);
                    w.Write("RequestId"); w.Write("0HN" + rng.Next().ToString("x"));
                    w.Write("body");      w.Write(Text(text, rng, words, rows.PropertyBytes));
                    if (rows.ExceptionBytes == 0) break;
                    var x = new MessagePackWriter(exception);
                    x.WriteMapHeader(3);
                    x.Write("type"); x.Write("System.InvalidOperationException");
                    x.Write("msg");  x.Write("the request could not be read");
                    x.Write("stk");  x.Write(Text(text, rng, words, rows.ExceptionBytes));
                    x.Flush();
                    break;

                default:
                    w.WriteMapHeader(8);
                    w.Write("orderId");          w.Write(rng.Next(0, 10_000_000));
                    w.Write("customerId");       w.Write("cust-" + rng.Next(0, 100_000));
                    w.Write("http.method");      w.Write(methods[rng.Next(methods.Length)]);
                    w.Write("http.route");       w.Write(routes[rng.Next(routes.Length)]);
                    w.Write("http.status_code"); w.Write(codes[rng.Next(codes.Length)]);
                    w.Write("duration_ms");      w.Write(Math.Round(rng.NextDouble() * 500, 2));
                    w.Write("region");           w.Write("ae-dxb");
                    w.Write("RequestId");        w.Write("0HN" + rng.Next().ToString("x"));
                    break;
            }
            w.Flush();

            var h = new LogEventHeader
            {
                Id                       = new EventId((uint)seed, (uint)i).RawValue,
                TimestampUtcTicks        = baseTicks + (firstMs + i * stepMs) * TimeSpan.TicksPerMillisecond,
                Level                    = LogLevel.Information,
                MessageTemplatePoolIndex = tmplIdx,
                ServiceNamePoolIndex     = svcIdx,
                TraceIdHi                = (ulong)rng.NextInt64(),
                TraceIdLo                = (ulong)rng.NextInt64(),
                SpanId                   = (ulong)rng.NextInt64(),
            };
            // Refused: full, where the engine swaps the tier.
            if (!hot.TryWrite(h, buf.WrittenSpan, exception: exception.WrittenSpan)) break;
        }
        hot.Freeze();
        return hot;
    }

    private static string Text(System.Text.StringBuilder into, Random rng, string[] words, int length)
    {
        into.Clear();
        while (into.Length < length) into.Append(words[rng.Next(words.Length)]).Append(' ');
        return into.ToString();
    }

    private static string[] Vocabulary(Random rng, int count)
    {
        var words = new string[count];
        Span<char> letters = stackalloc char[12];
        for (int i = 0; i < count; i++)
        {
            int length = rng.Next(3, 12);
            for (int c = 0; c < length; c++) letters[c] = (char)('a' + rng.Next(26));
            words[i] = new string(letters[..length]);
        }
        return words;
    }
}
