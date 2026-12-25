using System.Buffers;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;
using Ameto.Core;
using Ameto.Storage;

namespace Ameto.Perf;

/// <summary>
/// What the (bucket, level) compaction policy does to a real catalog, on the sandbox stand's
/// SHAPE: ~370 MB of log payload a day across six levels, Information dominant, age-flushed on a
/// timer so every flush leaves one small segment per level present in the tier.
///
/// <para>Run at 1/16 of the stand's volume WITH the merged-file target divided by the same 16.
/// How many files a bucket ends with is set by the RATIO of the bucket's payload to that target,
/// so scaling both together reproduces the geometry — a busy level's files still land where the
/// size cap puts them, a rare level's still fill its whole span — at a sixteenth of the bytes.
/// The flush CADENCE is coarser than the stand's five minutes (36 a day, not 288), which is the
/// one thing not to read off this probe: the stand's pre-compaction file count is ~8× what is
/// printed here, the post-compaction one is not.</para>
/// </summary>
public sealed class DayBucketCompactionProbe : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-standshape-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;
    private StorageEngine _engine = null!;

    public DayBucketCompactionProbe(ITestOutputHelper output) => _out = output;

    private const int  Scale         = 16;
    private const int  Days          = 8;
    private const int  FlushesPerDay = 36;
    private const long StandDailyPayloadBytes = 370L * 1024 * 1024;
    private const int  BytesPerEvent = 2048;   // the stand's prop-dense shape

    /// <summary>Share of a day's payload by level — Information dominant, Fatal a rounding error.</summary>
    private static readonly (LogLevel Level, double Share)[] Mix =
    [
        (LogLevel.Verbose,     0.02),
        (LogLevel.Debug,       0.08),
        (LogLevel.Information, 0.70),
        (LogLevel.Warning,     0.12),
        (LogLevel.Error,       0.07),
        (LogLevel.Fatal,       0.01),
    ];

    /// <summary>
    /// The engine's own cold-maintenance loop is OFF: this probe compacts through
    /// <see cref="StorageEngine.MergeSmallSegmentsOnceAsync"/> itself and measures what that did.
    /// Left at the production three minutes, a slow CI runner (this assembly is in the solution,
    /// and the test job runs it) reaches the loop's first pass mid-probe; the pass takes the merge
    /// gate, the probe's merge is Busy and the fixpoint assertion fails — before the gate, the
    /// same overlap merged batches twice in silence. As in <c>SegmentBucketAdversarialProbe</c>:
    /// infinite, and asserted never to have started.
    /// </summary>
    private static readonly TimeSpan MaintenanceStartDelay = Timeout.InfiniteTimeSpan;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _engine = new StorageEngine(
            Options.Create(new ServerOptions { DataDirectory = _dir }),
            new RetentionStore(new ServerOptions { DataDirectory = _dir }, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance,
            MaintenanceStartDelay)
        {
            _allowIndexlessMerge     = true,
            _mergeTargetPayloadBytes = 512L * 1024 * 1024 / Scale,
        };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static byte[] Props(int n)
    {
        var buf = new ArrayBufferWriter<byte>(BytesPerEvent + 64);
        var w = new MessagePackWriter(buf);
        w.WriteMapHeader(4);
        w.Write("n");       w.Write((long)n);
        w.Write("wallet");  w.Write("wallet:" + n);
        w.Write("shard");   w.Write(n % 97);
        w.Write("payload"); w.Write(new string((char)('a' + n % 26), BytesPerEvent - 96));
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    /// <summary>
    /// <paramref name="sizeSpread"/> 1 is the stand's own smooth shape. 8 gives each (flush,
    /// level) a log-uniform volume multiplier spanning 8× — the shape level-split flushing makes
    /// by itself, since Warning and Error are bursty by construction (three events in one
    /// five-minute window, four hundred in the next) and each gets a segment of its own. Every
    /// file-count claim on this branch was measured at spread 1, and uniform sizes are the one
    /// distribution under which the size ratio and time-contiguity never disagree.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task StandShapeCollapsesToOneFilePerBucketPerLevel(int sizeSpread)
    {
        // Geometric mean 1, so the two runs carry comparable payload and only the SPREAD differs.
        var    rnd   = new Random(20260731);
        double lo    = 1.0 / Math.Sqrt(sizeSpread);
        double Scale1() => sizeSpread <= 1 ? 1.0 : lo * Math.Pow(sizeSpread, rnd.NextDouble());

        long dayPayload = StandDailyPayloadBytes / Scale;
        long width      = StorageEngine.MergeBucketTicks(RetentionPolicy.Default.GetTtl(LogLevel.Fatal));
        // Start far enough back that every bucket, including the last, is past its grace period:
        // this measures the STEADY STATE, not a half-compacted tail.
        long day0 = (DateTime.UtcNow.Ticks - 30 * TimeSpan.TicksPerDay) / width * width;

        int n = 0, ingested = 0;
        for (int d = 0; d < Days; d++)
        {
            for (int f = 0; f < FlushesPerDay; f++)
            {
                long t = day0 + d * TimeSpan.TicksPerDay + f * (TimeSpan.TicksPerDay / FlushesPerDay);
                foreach (var (level, share) in Mix)
                {
                    int events = (int)(dayPayload * share / FlushesPerDay / BytesPerEvent * Scale1());
                    for (int i = 0; i < events; i++)
                    {
                        _engine.TryWrite(new LogEventHeader
                        {
                            Id                       = new EventId(0u, (uint)n).RawValue,
                            TimestampUtcTicks        = t + i * TimeSpan.TicksPerSecond,
                            Level                    = level,
                            MessageTemplatePoolIndex = _engine.TemplatePool.Intern("evt {n} on {shard}"),
                            ServiceNamePoolIndex     = _engine.TemplatePool.Intern("Svc." + n % 5),
                        }, Props(n));
                        n++; ingested++;
                    }
                }
                await _engine.FlushHotTierAsync();
            }
        }

        var before      = _engine.ListSegments();
        long beforeMb   = before.Sum(s => s.UncompressedBytes) / 1048576;
        long beforeDisk = before.Sum(s => s.CompressedBytes) / 1048576;

        var  sw = System.Diagnostics.Stopwatch.StartNew();
        int  merges = 0;
        long written = 0;
        await _engine.CatalogLoaded;   // the outcome is Busy until the boot scan is done
        MergeOutcome outcome;
        long dearest = 0;   // the most a run's sources were priced to hold at a time
        int  deepest = 0;   // and the most files of a run that lay over one another
        while (true)
        {
            // WHAT A MERGE'S SOURCES HOLD bounds a run (StorageEngine.MergeSourceBytes), and on this
            // shape the bound takes nothing away: the run chosen with it is, at every step, the run
            // chosen without it. So the merges, and with them the bytes rewritten and the files
            // left, are what they were before there was a bound. Files of one level that a
            // timer flushed follow one another in time, so a merge of any number of them has one
            // or two in hand.
            var bounded = _engine.SelectMergeBatch(_engine._mergeSourcesBudgetBytes, null);
            var free    = _engine.SelectMergeBatch(long.MaxValue, null);
            Assert.Equal(free?.Select(static s => s.FilePath), bounded?.Select(static s => s.FilePath));
            if (bounded is not null)
            {
                long held = StorageEngine.MergeRunSourceBytes(bounded);
                dearest = Math.Max(dearest, held);
                deepest = Math.Max(deepest, (int)Math.Ceiling(held / (double)bounded.Max(StorageEngine.MergeSourceBytes)));
            }

            if ((outcome = await _engine.MergeSmallSegmentsOnceAsync(CancellationToken.None)) != MergeOutcome.Merged) break;
            merges++;
            Assert.True(merges < 3000, "compaction did not converge");
            written += _engine.ListSegments().OrderByDescending(s => s.Id.Value).First().UncompressedBytes;
        }
        sw.Stop();
        Assert.Empty(_engine._mergeUnfitWarned);
        // The engine's own loop never ran (see MaintenanceStartDelay), and the loop above ended on
        // a fixpoint, not on a merge gate someone else held: Busy stops it just as short.
        Assert.Equal(0, _engine.ColdMaintenancePassesStarted);
        Assert.Equal(MergeOutcome.NothingToMerge, outcome);

        var    after = _engine.ListSegments();
        double amp   = written / (double)Math.Max(1, before.Sum(s => s.UncompressedBytes));
        _out.WriteLine(
            $"stand shape at 1/{Scale}, size spread {sizeSpread}x: {Days} days x {FlushesPerDay} flushes, " +
            $"{ingested:N0} events, {beforeMb} MB payload ({beforeDisk} MB on disk)");
        _out.WriteLine($"segments: {before.Count} -> {after.Count} in {merges} merges, {sw.ElapsedMilliseconds} ms");
        _out.WriteLine($"compaction wrote {written / 1048576} MB for {beforeMb} MB ingested = {amp:F2}x");
        _out.WriteLine(
            $"the dearest run's sources are priced {dearest / 1048576.0:F1} MB at a time (about {deepest} file(s) lying over one another), " +
            $"of {_engine._mergeSourcesBudgetBytes / 1048576.0:F0} MB a merge may hold here: the same runs with the bound and without");

        foreach (var (level, _) in Mix)
        {
            var b = before.Where(s => s.MinLevel == level).ToList();
            var a = after .Where(s => s.MinLevel == level).ToList();
            if (b.Count == 0) continue;
            double maxSpanDays = a.Count == 0 ? 0
                : a.Max(s => (s.MaxTimestampTicks - s.MinTimestampTicks) / (double)TimeSpan.TicksPerDay);
            long mb = a.Sum(s => s.UncompressedBytes) / 1048576;
            _out.WriteLine(
                $"  {level,-11} {b.Count,5} -> {a.Count,3} file(s), {mb,4} MB payload, " +
                $"largest span {maxSpanDays * 24:F1} h, bound " +
                $"{StorageEngine.MergeBucketTicks(RetentionPolicy.Default.GetTtl(level)) / (double)TimeSpan.TicksPerHour:F0} h");
        }

        // Every event still served, exactly once.
        int served = 0;
        var dedup = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var s in after)
        {
            using var r = SegmentReader.Open(s.FilePath);
            served += r.ReadAllRaw(dedup).Count;
        }
        Assert.Equal(ingested, served);

        // The headline: file count is a function of buckets, not of uptime. Eight days at six
        // levels is 32 six-hour Debug buckets, two seven-day buckets for each 90-day level, and
        // a handful of size-capped files for the dominant one — MEASURED 1728 -> 45 at 1.00x,
        // because a backfill this settled hits every bucket's terminal state in one pass.
        //
        // Under an 8× spread the same backfill measures 1728 -> 96 in 502 merges at 3.36x. Both
        // halves of that are the size ladder rather than a defect, and the 1.00x is the outlier:
        // when every flush segment in a bucket is the same size they are ONE run and one merge
        // takes them all, where a spread splits them across tiers that have to climb the ladder
        // separately. log₄(65 MB per Information bucket / 455 KB per flush) = 3.6 rewrites, which
        // is what 3.36x is. The steady-state incremental figure is the same either way
        // (2.81–3.13× uniform, 2.91–3.19× at an 8× spread — see
        // SegmentBucketAdversarialProbe.AmplificationAndFileCountSurviveNonUniformFlushSizes).
        Assert.True(after.Count < before.Count / 10,
            $"{before.Count} -> {after.Count} segments is not a collapse");
        Assert.True(amp < 4.5, $"the backfill rewrote every byte {amp:F2} times");
        foreach (var s in after)
            Assert.True(s.MaxTimestampTicks - s.MinTimestampTicks <=
                        StorageEngine.MergeBucketTicks(RetentionPolicy.Default.GetTtl(s.MinLevel)),
                        $"{s.MinLevel} segment outlives its span bound");

        // The dominant level is the one whose bucket the size cap has to cut, so it is the one
        // that shows whether the cut partitions the bucket in time or interleaves it. Picking
        // the batch smallest-first gave 5.72 d per file here — every file spanning the whole
        // bucket — against 1.92 d oldest-first.
        //
        // Only asserted on the smooth shape. Under size variance the contiguous planner runs out
        // and the tier fallback takes over, and interleaving is precisely what it trades for a
        // terminal state: a 7-day bucket whose files all span it costs a query one extra open
        // file per size tier, where the contiguous-only rule cost it one per flush, forever.
        double infoSpan = after.Where(s => s.MinLevel == LogLevel.Information)
                               .Max(s => (s.MaxTimestampTicks - s.MinTimestampTicks) / (double)TimeSpan.TicksPerDay);
        if (sizeSpread <= 1)
            Assert.True(infoSpan < 3.0, $"Information files span {infoSpan:F2} d — the bucket was interleaved, not partitioned");
    }
}
