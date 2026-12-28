using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using K4os.Compression.LZ4;
using MessagePack;
using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Metrics.Storage;

/// <summary>
/// In-memory metric storage with periodic flush to <c>.mts</c> files.
///
/// <para>
/// Hot tier: <c>ConcurrentDictionary&lt;SeriesKey, Series&gt;</c> where
/// <see cref="SeriesKey"/> = (name, labels). Points are appended in chronological order.
/// </para>
///
/// <para>
/// Flush policy: every <c>MetricsOptions.FlushCheckInterval</c> (default 60 s)
/// <em>or</em> when the hot tier passes <c>MetricsOptions.HotTierBytes</c> — BYTES, because a
/// 16-bucket histogram point is 4.3x a scalar one and a point count cannot bound memory.
/// Flushed data is written as a <c>.mts</c> LZ4+msgpack file (see <see cref="MetricWriter"/>).
/// </para>
///
/// <para>
/// Rollup: a background pass converts raw-resolution cold files older than 1 hour
/// into 5-minute-granularity aggregates, and files older than 24 hours into
/// 1-hour-granularity aggregates. Raw files are deleted after rollup.
/// </para>
/// </summary>
public sealed partial class MetricStorageEngine : IMetricIngester, IMetricQuery, IMetricCatalog, IMetricExemplars, IMetricStats, IRetentionTarget, IMemoryShedder, IAsyncDisposable
{
    // ── Configuration ─────────────────────────────────────────────────────────
    //
    // EVERY CEILING BELOW USED TO BE A LITERAL, identical on a 512 MB container and a 64 GB
    // host, and nothing in this module consulted MemoryBudgets at all. They are now read from
    // MetricsOptions, whose defaults are min(what they have always been, a share of what this
    // process may use) — so a host large enough for the caps flushes on exactly the cadence it
    // always did, and a 512 MB one gets a tier it can hold. See MetricsOptions.

    private readonly MetricsOptions _options;

    /// <summary>
    /// BYTES, not points, before a flush is forced — see <see cref="EstimatedPointBytes"/>. The
    /// default is 500 000 scalar points restated in bytes, which is what the threshold has always
    /// been; a 16-bucket histogram point is 4.3x a scalar one and now costs 4.3x of it.
    /// </summary>
    private readonly long _hotFlushBytes;

    /// <summary>
    /// The bar a PERIODIC tick clears to write files at all. Below it the tier keeps
    /// accumulating: the points are already durable in the log, and a file per metric name is not
    /// worth writing for a handful of them. The age bound still lands a trickle on disk so it
    /// becomes eligible for rollup and retention.
    /// </summary>
    private readonly long _minFlushBytes;

    /// <summary>
    /// How often a tick asks whether the tier has earned its files. A CHECK interval and not a
    /// flush interval — durability belongs to the log. It used to be a flush interval, sized at
    /// 60 s purely to bound crash loss to about a minute, and since a flush writes one .mts PER
    /// METRIC NAME a 40-instrument deployment paid 40 files a minute for that.
    /// </summary>
    private readonly TimeSpan _flushCheckInterval;

    /// <summary>
    /// How long the tier may hold points before a flush is due whatever its size. One hour
    /// matches the rollup's own first cutoff, so nothing waits longer because of this.
    /// </summary>
    private readonly TimeSpan _maxHotAge;

    /// <summary>Distinct values remembered per label key, per metric — bounds catalog memory.</summary>
    private readonly int _maxLabelValuesPerKey;

    /// <summary>Distinct label-set hashes counted per metric before cardinality stops rising.</summary>
    private readonly int _maxTrackedSeriesPerMetric;

    /// <summary>
    /// How far into the future a point's client-supplied timestamp may reach before it is
    /// dropped instead of stored. Generous on purpose: real clock trouble — NTP drift, a
    /// client stamping local time as UTC — stays under a day, and such points must keep
    /// flowing. What this exists to stop is garbage: the poisoned-WAL incident replayed a
    /// torn entry whose timestamp decoded to the year 2116, and once flushed it became a
    /// cold file's MaxNano — a file the rollup never selects (`MaxNano < cutoff` false for
    /// ninety years), retention never expires (same comparison), and every query scans (its
    /// range overlaps every window). One bad point, three immortalities. The guard sits at
    /// the hot tier's two entrances, because MaxNano is computed from whatever got in.
    /// </summary>
    private static readonly long MaxFutureSkewNanos = (long)TimeSpan.FromHours(24).TotalSeconds * 1_000_000_000L;

    private long _futureDroppedTotal;      // lifetime count, carried in every warning
    private long _futureDropLastLogTicks;  // Environment.TickCount64 of the last warning; 0 = never

    /// <summary>
    /// The refusal boundary, computed in one place: ingest and WAL recovery must agree on it to
    /// the nanosecond, and two hand-expanded copies of the formula were one edited unit away
    /// from quietly disagreeing.
    /// </summary>
    internal static long FutureLimitNanos()
        => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L + MaxFutureSkewNanos;

    /// <summary>When the hot tier last went from empty to holding points. Null = empty.</summary>
    private DateTime? _hotSince;

    /// <summary>
    /// Write-ahead log for the hot tier. Every point lands here before it is visible to a
    /// query, so an unflushed tier survives a crash without a file per metric per minute.
    /// </summary>
    private readonly MetricWriteAheadLog _wal;

    /// <summary>The log itself, for tests that need its fault-injection seam. See BeforeResize.</summary>
    internal MetricWriteAheadLog WalForTest => _wal;

    /// <summary>
    /// Makes "log the point, then publish it" atomic against a flush taking its snapshot.
    /// Ingest holds it shared and stays parallel — concurrent ingests are already safe
    /// against each other (a concurrent dictionary plus a per-series lock, which is how this
    /// worked before the log existed); only the drain needs exclusion, and it holds the lock
    /// for the drain alone, never while files are written.
    /// </summary>
    private readonly ReaderWriterLockSlim _snapshotLock = new();

    /// <summary>
    /// One flush at a time, from the snapshot through to the WAL commit. See the long note in
    /// <see cref="FlushHotTierAsync"/> for what a second concurrent flush cost.
    ///
    /// <para>Never disposed, for the same reason <see cref="_snapshotLock"/> is not: flushes
    /// scheduled during shutdown are turned away before they reach it, and a
    /// <see cref="SemaphoreSlim"/> only allocates a finalizable wait handle if
    /// <c>AvailableWaitHandle</c> is read, which nothing here does.</para>
    /// </summary>
    private readonly SemaphoreSlim _flushGate = new(1, 1);

    /// <summary>
    /// Test seam: invoked by <see cref="FlushHotTierAsync"/> after the snapshot and the log's
    /// generation bump, before the .mts files are written. Blocking in it holds a flush inside
    /// exactly the window where an overlapping flush used to reclaim its records. Null in
    /// production. The same shape as <c>StorageEngine.OnMergeManifestWritten</c>.
    /// </summary>
    internal Action? OnSnapshotTakenForTest;

    /// <summary>Test seam: runs before each periodic flush of the flush loop; throwing from it is a flush that failed. Null in production.</summary>
    internal Action? _beforePeriodicFlushForTest;

    /// <summary>Test seam: runs before each pass of the rollup loop; throwing from it is a pass that failed. Null in production.</summary>
    internal Action? _beforeRollupForTest;

    /// <summary>
    /// Test seam: the rollup loop's interval for an engine constructed while this is set — the
    /// production five minutes are more than a test that watches the loop go round can wait. An
    /// <see cref="AsyncLocal{T}"/>, read in the constructor; null in production.
    /// </summary>
    internal static readonly AsyncLocal<TimeSpan?> RollupIntervalForTest = new();

    private readonly TimeSpan _rollupInterval;

    /// <summary>Test observers: the two background loops, to tell a loop that still runs from one that ended.</summary>
    internal Task FlushLoopForTest  => _flushTask;
    internal Task RollupLoopForTest => _rollupTask;

    /// <summary>
    /// Test seam: handed to <see cref="MetricWriter.Write"/> and invoked with each <c>.mts</c>
    /// path the moment that file is complete. Throwing from it is a PARTIAL write — the disk
    /// state a full disk leaves when it fills between two of the files a flush writes — which
    /// nothing else in the suite can produce, since the file names carry a random nonce and the
    /// writer has no other way to fail on the second file but not the first. An instance field
    /// rather than a static on the writer, so parallel test classes cannot see each other's.
    /// Null in production.
    /// </summary>
    internal Action<string>? OnFileWrittenForTest;

    /// <summary>
    /// Test seam: invoked inside the snapshot write lock, after the log's generation is open and
    /// before the drain — the stretch that has no other way to fail on demand. See its call site.
    /// Null in production.
    /// </summary>
    internal Action? OnGenerationOpenedForTest;

    /// <summary>
    /// Test seam: invoked when a flush finds <see cref="_flushGate"/> already held — that is, when
    /// it is about to park rather than walk straight through. Once it has fired, the flush provably
    /// cannot reach its snapshot until the holder releases, which is what lets a test assert the
    /// gate is there without timing anything.
    ///
    /// <para>Deliberately phrased as a question about the wait rather than as a line standing above
    /// it: the wait has to be materialised to ask whether it completed, so a build that drops the
    /// gate drops this with it and will not compile past a test that waits on it. A seam that only
    /// sat above <c>WaitAsync</c> would still fire in such a build, and would report a flush that
    /// sailed straight past the gate as one parked on it. Null in production, and read only on the
    /// contended path.</para>
    /// </summary>
    internal Action? OnFlushGateBlockedForTest;

    /// <summary>
    /// Test seam: invoked with a threshold flush's task on the thread that scheduled it, once the
    /// task is registered and free to start — so for a byte-threshold crossing, inside the
    /// <see cref="Ingest"/> call that crossed. It is how a test learns WHICH batch the engine
    /// judged over budget, and gets the flush that judgement started to await.
    ///
    /// <para>The alternative a test has is the drain, and the drain is a scheduler measurement:
    /// the flush runs on the thread pool, so a single-threaded ingest loop that never blocks keeps
    /// filling the tier until a pool thread reaches the snapshot — milliseconds, and on a starved
    /// pair of cores tens of thousands of points past the crossing. Null in production; read once
    /// per scheduled flush, never per point.</para>
    /// </summary>
    internal Action<Task>? OnThresholdFlushScheduledForTest;

    // ── Hot tier ─────────────────────────────────────────────────────────────
    private readonly ConcurrentDictionary<SeriesKey, HotSeries> _hot = new();

    /// <summary>
    /// THE SAME SERIES, FILED BY METRIC NAME — so <see cref="QueryAsync"/> and
    /// <see cref="GetLatestAsync"/> walk their own metric and nothing else. They used to walk every
    /// series of every metric in <see cref="_hot"/> with a per-character case-insensitive compare
    /// per entry; the alert evaluator runs one per enabled rule every 15 s.
    ///
    /// <para>Keyed case-insensitively because that is how the query matched names. It is kept
    /// exactly in step with <see cref="_hot"/> by the only three places that change it: a series
    /// is filed on its first point (<see cref="IndexSeries"/>, one flag read per point after that),
    /// the failed-write restore files what it re-creates, and eviction
    /// (<see cref="TryEvictLocked"/>) takes the very instance it took out of <c>_hot</c>. Eviction
    /// and restore hold <c>_snapshotLock</c>'s write lock and ingest holds it shared, so no
    /// series can be evicted between its creation and its filing. A name's inner table stays
    /// behind when its last series goes: the catalog (<c>_meta</c>) keeps every name for the life
    /// of the process anyway, and an empty table is a few hundred bytes.</para>
    /// </summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<SeriesKey, HotSeries>> _hotByName =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What a query walks for a name the hot tier has never filed.</summary>
    private static readonly ConcurrentDictionary<SeriesKey, HotSeries> EmptyHotIndex = new();

    private          int  _hotPointCount;

    /// <summary>
    /// The same tier measured in bytes — see <see cref="EstimatedPointBytes"/> for why a point
    /// count cannot be the memory bound. Kept beside the count rather than instead of it: the
    /// count is what every existing test and log line speaks in, and the two are maintained by
    /// the same three statements.
    /// </summary>
    private          long _hotPointBytes;
    // 1 while a threshold-triggered flush is queued/running. Without this gate, every
    // Ingest call past the threshold scheduled ANOTHER flush until the first finally
    // reset the counter — a stampede of concurrent flush tasks under load.
    private          int _thresholdFlushScheduled;

    // Threshold flushes in flight, so shutdown can await them: they run OFF the flush loop
    // and were therefore invisible to it. DisposeAsync awaited _flushTask/_rollupTask and
    // then disposed the WAL and both locks while such a flush could still be draining,
    // writing its .mts and committing.
    //
    // Both failures the orphan can cause are reachable; which one you get depends on whether
    // the hot tier is empty when the loop takes its final pass:
    //   • tier NON-EMPTY (ingest still flowing — the OTLP case): the final flush has real
    //     data, so it opens generation G+1 and commits it. Committing compacts everything at
    //     or below G+1, INCLUDING the orphan's own generation G — its records leave the log
    //     while its file is still being written. Kill the process there and those points are
    //     in neither place. SILENT LOSS, and the bigger of the two: it is the tier that was
    //     large enough to trigger a threshold flush in the first place.
    //   • tier EMPTY (ingest quiesced): the final flush returns before opening a generation,
    //     so G is never superseded, stays uncommitted, and is replayed next start beside the
    //     file the orphan did manage to write — duplicates.
    // Nothing warned about either. MetricWriteAheadLog.CommitFlush returned NOTHING once the
    // log was disposed — indistinguishable from a commit that moved the watermark — so the
    // catch around it never fired; and in the more common interleaving the commit was not even
    // reached, because _coldLock.EnterWriteLock() threw ObjectDisposedException first (the lock
    // is no longer disposed — see _coldClosed — so that particular throw is gone, and a late
    // publish is refused by the fence instead). The silence is gone too: the commit answers
    // MetricWalCommit, and a Refused answer takes the flush's own files back rather than
    // leaving them to be replayed beside (see UnwriteRefusedFlush).
    //
    // Tracking the orphan fixed its LIFETIME — shutdown waits for it. The first bullet's loss
    // needed the other half too, and did not stop at shutdown: any periodic flush overlapping
    // any threshold flush reclaimed the earlier generation the same way. _flushGate closes it
    // by making the two run one after the other; see FlushHotTierAsync.
    //
    // A set rather than one Task field: a field records only the flush published LAST, and
    // publication order is not completion order. A thread preempted between starting its
    // flush and storing the handle can store an ALREADY-COMPLETED task over a live one
    // (its own flush found an empty snapshot and returned while it was descheduled), and
    // shutdown then awaits a completed task and walks straight past the running flush. An
    // entry here removes itself when its flush completes and can never overwrite another.
    private readonly ConcurrentDictionary<Task, byte> _inFlightFlushes = new();

    /// <summary>
    /// Threshold flushes currently inside <see cref="FlushHotTierAsync"/> — that is, holding
    /// or about to hold the locks and the log. Shutdown must leave this at zero, which is
    /// otherwise only assertable by reading the comment on <see cref="DisposeAsync"/>.
    /// </summary>
    private int _runningThresholdFlushes;

    internal int RunningThresholdFlushes => Volatile.Read(ref _runningThresholdFlushes);

    /// <summary>Test hook: the count a threshold flush leaves behind when its finallys are skipped (<see cref="WaitThresholdFlushesOutByCount"/>), and its undoing.</summary>
    internal void CountThresholdFlushForTest(int delta) => System.Threading.Interlocked.Add(ref _thresholdFlushesPastGate, delta);

    /// <summary>
    /// Threshold flushes past their gate and not yet returned, the ones that turn back at the disposed check included:
    /// the shutdown's stand-in for its drain, when the list of the flushes to wait for cannot be taken (out of memory),
    /// counted with nothing allocated (<see cref="WaitThresholdFlushesOutByCount"/>). Counted BEFORE that check, so
    /// that either the teardown, which reads this after the store is marked disposed, sees a flush, or the flush sees the
    /// store disposed — the handshake <c>TryBeginHeavyPhase</c> makes in the trace engine.
    /// </summary>
    private int _thresholdFlushesPastGate;

    /// <summary>
    /// Test seam: run as the shutdown's drain of the threshold flushes begins, before it takes their list — where a test
    /// throws what that list's allocation would throw out of memory. Null in production.
    /// </summary>
    internal Action? OnThresholdDrainForTest;

    /// <summary>Test hook: hot-tier point count — 0 once a flush has taken its snapshot.</summary>
    internal int HotPointCount => Volatile.Read(ref _hotPointCount);

    /// <summary>Test hook: the same tier in bytes. See <see cref="EstimatedPointBytes"/>.</summary>
    internal long HotByteCount => Volatile.Read(ref _hotPointBytes);

    /// <summary>
    /// Test hook: series NAMED by the tier, points or not. The figure the leak was in — it only
    /// ever grew, because nothing removed a key once a series had been seen.
    /// </summary>
    internal int HotSeriesCount => _hot.Count;

    /// <summary>Test hook: series filed under <paramref name="metricName"/> in the name index.</summary>
    internal int IndexedSeriesCount(string metricName) =>
        _hotByName.TryGetValue(metricName, out var byName) ? byName.Count : 0;

    /// <summary>Test hook: series the stale sweep has evicted since start.</summary>
    internal long StaleSeriesEvicted => Volatile.Read(ref _staleSeriesEvicted);

    /// <summary>
    /// Test hook: the <see cref="MetricsOptions"/> instance this engine was built from — the
    /// object, not a copy of its figures.
    ///
    /// <para>A suite that pins its thresholds so its premises hold on every host can only assert
    /// that pinning by comparing constants, and two constants that happen to be equal on the
    /// host running them prove nothing about the wiring: on a large host the derived ceilings ARE
    /// the pinned literals by design, so the check passes whether or not anything was injected.
    /// Reference identity is the one form of the question that has the same answer everywhere.
    /// See <c>MetricWalTests.The_batches_this_class_ingests_stay_in_the_tier_on_every_host</c>.</para>
    /// </summary>
    internal MetricsOptions ConfiguredOptions => _options;

    /// <summary>
    /// Test hook: the tier size in bytes that <see cref="Ingest"/> actually schedules a flush
    /// above — the derivation's answer for THIS host, after the explicit-value and floor rules.
    /// </summary>
    internal long HotFlushThresholdBytes => _hotFlushBytes;

    private long _staleSeriesEvicted;

    // ── Metadata catalog (maintained at ingestion, survives hot-tier drains) ───
    private readonly ConcurrentDictionary<string, MetricMeta> _meta =
        new(StringComparer.Ordinal);

    // ── Exemplars (recent, in-memory ring per metric — for metric→trace jumps) ──
    //
    // TWO ceilings, where there used to be one. A ring is allocated at FULL capacity the first
    // time a name carries an exemplar — 4 000 slots is ~480 KB with the trace and span id
    // strings — and nothing bounded the number of NAMES, so an instrumentation change could add
    // rings until the heap ran out. An exemplar is a correlation hint, never data: past the cap
    // they are dropped and the metric is unaffected.
    private readonly int _exemplarsPerMetric;
    private readonly int _maxExemplarMetrics;
    private readonly ConcurrentDictionary<string, ExemplarRing> _exemplars =
        new(StringComparer.Ordinal);

    /// <summary>
    /// 1 once <see cref="_exemplars"/> has reached <see cref="_maxExemplarMetrics"/>. Sticky on
    /// purpose: nothing ever removes a ring, so the count is monotone and the cap, once reached,
    /// can never be un-reached. See <see cref="ExemplarRingsFull"/> for what that saves.
    /// </summary>
    private int _exemplarRingsFull;

    /// <summary>
    /// Exemplars refused because the ring cap was reached — a metric name that arrived after
    /// <see cref="MaxExemplarMetrics"/> names already own a ring. Reported by GET /api/diagnostics
    /// as <c>metricsExemplarMetricsRefused</c>: an exemplar is a correlation hint, never data, so the
    /// refusal drops nothing else, and this counter is the only place it shows.
    /// </summary>
    public long ExemplarMetricsRefused => Volatile.Read(ref _exemplarMetricsRefused);

    // ── The EFFECTIVE budgets, as this engine was built with them ────────────────
    //
    // config.yml and CONFIGURATION.md promise these at startup and in GET /api/diagnostics; before
    // they were exposed here the promise had nothing behind it. What the engine ENFORCES, after the
    // explicit-value, floor and budget rules — never a fresh derivation, which could disagree.

    /// <summary>Bytes the hot tier may hold before a flush is forced (<c>Metrics:HotTierBytes</c>, effective).</summary>
    public long HotTierBudgetBytes => _hotFlushBytes;

    /// <summary>The bar a periodic flush tick must clear (<c>Metrics:MinFlushBytes</c>, effective).</summary>
    public long MinFlushBytes => _minFlushBytes;

    /// <summary>The capacity <c>metrics.wal</c> was opened with (<c>Metrics:WalInitialBytes</c>, effective).</summary>
    public long WalInitialBytes => _walInitialBytes;

    /// <summary>Slots per exemplar ring (<c>Metrics:ExemplarsPerMetric</c>, effective).</summary>
    public int ExemplarsPerMetric => _exemplarsPerMetric;

    /// <summary>Metric names that may own an exemplar ring (<c>Metrics:MaxExemplarMetrics</c>, after the budget).</summary>
    public int MaxExemplarMetrics => _maxExemplarMetrics;

    private readonly long _walInitialBytes;

    /// <summary>What one chunk of a rewrite may hold (<c>Metrics:RewriteBudgetBytes</c>, effective; #125).</summary>
    public long RewriteBudgetBytes => _rewriteBudgetBytes;

    private readonly long _rewriteBudgetBytes;

    /// <summary>The turn rewrite chunks take with the trace compaction pass (#125).</summary>
    private readonly BackgroundRewriteGate _rewriteGate;

    /// <summary>Test hook: the gate this engine's rewrites take their turn through.</summary>
    internal BackgroundRewriteGate RewriteGateForTest => _rewriteGate;

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Information,
        Message = "Metric budgets: hot tier {HotTierBytes} B (a flush is forced above it), periodic flush above {MinFlushBytes} B, "
                + "metrics.wal opened at {WalInitialBytes} B, exemplars {ExemplarsPerMetric} per metric in at most "
                + "{MaxExemplarMetrics} rings ({ExemplarRingBytes} B resident at most), a rewrite chunk {RewriteBudgetBytes} B "
                + "(in turn with trace compaction); derived from a {ManagedLimitMB} MB managed-heap limit, explicit "
                + "Ameto:Metrics values win")]
    private static partial void LogBudgets(ILogger logger, long hotTierBytes, long minFlushBytes, long walInitialBytes,
                                           int exemplarsPerMetric, int maxExemplarMetrics, long exemplarRingBytes,
                                           long rewriteBudgetBytes, long managedLimitMB);

    private long _exemplarMetricsRefused;

    /// <summary>
    /// Test hook: how many times the ring cap has cost a full <c>ConcurrentDictionary.Count</c>.
    /// Bounded by the number of rings plus one for the life of the process — the one that latches
    /// the cap — where it used to be one per refused NAME per batch, forever.
    /// </summary>
    internal long ExemplarCapCounts => Volatile.Read(ref _exemplarCapCounts);

    private long _exemplarCapCounts;

    /// <summary>
    /// Test hook: batches that actually needed the exemplar pass. One increment per BATCH that
    /// carries an exemplar, which is what makes "the pass no longer re-walks every batch"
    /// assertable rather than a claim about a loop nobody can see.
    /// </summary>
    internal long ExemplarPasses => Volatile.Read(ref _exemplarPasses);

    private long _exemplarPasses;

    /// <summary>
    /// Test hook: series whose catalog entry was walked in full — once per series, where the
    /// walk used to run once per POINT.
    /// </summary>
    internal long MetaRegistrations => Volatile.Read(ref _metaRegistrations);

    private long _metaRegistrations;

    // ── Cold tier ─────────────────────────────────────────────────────────────
    private readonly List<MetricSegmentInfo>      _coldSegments = new();
    private readonly ReaderWriterLockSlim          _coldLock     = new();

    /// <summary>
    /// 1 once the cold list is closed for good, set inside <see cref="_coldLock"/>'s WRITE lock
    /// at the very end of the teardown. Every taker of that lock checks it and answers empty.
    ///
    /// <para><b>What this replaces.</b> The teardown used to <c>Dispose</c> the lock, and four
    /// callers take it — <see cref="QueryAsync"/>, <see cref="GetMetricNames"/>,
    /// <c>PerformRollupAsync</c> and <see cref="PruneAsync"/> — of which the first two are
    /// reached from Kestrel, which is STILL SERVING: hosted services stop in reverse
    /// registration order and the HTTP pipeline outlives <c>MetricStorageHostedService.StopAsync</c>.
    /// A query holding the read lock at that moment got an <see cref="ObjectDisposedException"/>
    /// out of the middle of its response. A query WAITING on it was worse:
    /// <see cref="ReaderWriterLockSlim.Dispose"/> throws
    /// <see cref="SynchronizationLockException"/> when a thread is waiting, nothing caught around
    /// that line, and the other two disposers were let go all the same: they returned believing
    /// the teardown had finished, with the fault still propagating out of the first.</para>
    ///
    /// <para>So the lock is NOT disposed, for the same reason <see cref="_snapshotLock"/> is not:
    /// it is a process-lifetime singleton whose wait handles are finalizable, and a fence costs
    /// one volatile read per acquisition where disposal costs an exception nobody can prevent.
    /// The fence is what makes "no reader touches the list after this" true rather than likely.</para>
    /// </summary>
    private int _coldClosed;

    /// <summary>
    /// Takes the cold read lock, or answers false because the tier is closed — in which case the
    /// caller must behave as though there were no cold segments. Checked twice on purpose: once
    /// before waiting, so a late caller never queues behind the teardown's write lock, and once
    /// after acquiring, because the fence can be set while this one waits.
    /// </summary>
    private bool TryEnterColdRead()
    {
        if (Volatile.Read(ref _coldClosed) != 0) return false;
        _coldLock.EnterReadLock();
        if (Volatile.Read(ref _coldClosed) == 0) return true;
        _coldLock.ExitReadLock();
        return false;
    }

    /// <summary>The same for the write lock. A refused writer must not publish or unlink.</summary>
    private bool TryEnterColdWrite()
    {
        if (Volatile.Read(ref _coldClosed) != 0) return false;
        _coldLock.EnterWriteLock();
        if (Volatile.Read(ref _coldClosed) == 0) return true;
        _coldLock.ExitWriteLock();
        return false;
    }

    // Cold discovery is deliberately off the startup path (see the constructor), so for a
    // window after construction a query legitimately sees no cold data at all. Without a
    // signal there is no way to tell that window apart from "there is nothing on disk",
    // and a caller that treats the first non-empty answer as the whole answer reads a
    // fraction of the data and cannot know it.
    private readonly TaskCompletionSource _coldLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the background cold-segment scan has published its result.</summary>
    internal Task ColdLoadCompleted => _coldLoaded.Task;

    /// <summary>
    /// 1 once the startup cold scan has left segments on disk that it did not load (#94): it failed
    /// as a whole, or skipped a file it could not reach (#108). Written once, before
    /// <see cref="_coldLoaded"/> completes, and never cleared — nothing scans again before a
    /// restart, and the next start reads those files. See <see cref="Availability"/>.
    /// </summary>
    private int _coldScanShort;

    /// <summary>
    /// Whether a query issued now gets a TRUE answer (#95) — for a caller that ACTS on the answer
    /// (the alert evaluator, through <see cref="MetricAggregator"/>) and so must not take the empty
    /// answer of a closed tier, or the hot-only answer of one not yet scanned, for a measurement.
    ///
    /// <para><see cref="QueryAvailability.Closed"/> from the <see cref="_coldClosed"/> fence, the
    /// instant from which <see cref="TryEnterColdRead"/> answers "no cold segments". Not earlier:
    /// until then the teardown's final flush has moved the hot tier to cold and every query is
    /// still whole. After it, a query sees at most the points that arrived after that flush.</para>
    ///
    /// <para><see cref="QueryAvailability.Loading"/> until the background cold scan has ended — the
    /// window this engine already documents on <see cref="_coldLoaded"/>. The scan publishes its
    /// segments before it completes that, so Available is never seen ahead of them; a scan that
    /// FAILS ends the window too, as it always has for <see cref="ColdLoadCompleted"/>.</para>
    ///
    /// <para><see cref="QueryAvailability.Degraded"/> after a scan that ended short — see
    /// <see cref="_coldScanShort"/> — for the rest of the process: queries answer from what loaded,
    /// and the files it left on disk are read at the next start. The flag is written before the
    /// scan completes <see cref="_coldLoaded"/> (a release, which the read of <c>IsCompleted</c>
    /// below acquires), so a store that ends Degraded never reads Available first.</para>
    ///
    /// <para>At most three volatile reads, no lock, no allocation.</para>
    /// </summary>
    public QueryAvailability Availability =>
        Volatile.Read(ref _coldClosed) != 0     ? QueryAvailability.Closed
      : !_coldLoaded.Task.IsCompleted          ? QueryAvailability.Loading
      : Volatile.Read(ref _coldScanShort) != 0 ? QueryAvailability.Degraded
      :                                          QueryAvailability.Available;

    /// <summary>
    /// Test seam: an engine constructed while this holds a task starts its cold scan only once that
    /// task completes — the only way to hold <see cref="QueryAvailability.Loading"/> open. An
    /// <see cref="AsyncLocal{T}"/>, which the constructor's <c>Task.Run</c> carries into the flush
    /// loop, so it reaches only the engines the setting test constructs. Null in production.
    /// </summary>
    internal static readonly AsyncLocal<Task?> HoldColdLoadForTest = new();

    /// <summary>How old a file's newest point is before the raw file is rolled into 5-minute buckets, and the 5-minute one into hours.</summary>
    private readonly TimeSpan _rawAge, _fiveMinAge;

    private readonly string                        _dataDir;
    private readonly ILogger<MetricStorageEngine>  _logger;

    /// <summary>
    /// The clock every age in this engine is read from — the hot tier's age, a series' last
    /// append, the flush tick. A seam and not a convenience: the sweep below evicts a series
    /// that has been silent for hours, and a test that has to wait hours, or sleep for a
    /// proportional fraction of them, is a test nobody runs. <see cref="TimeProvider.System"/>
    /// in production.
    /// </summary>
    private readonly TimeProvider _time;

    /// <summary>
    /// Registration with <see cref="MemoryShedRegistry"/>, or null when nothing registered this
    /// engine. See <see cref="RegisterForMemoryPressure"/>.
    /// </summary>
    private readonly System.Threading.Lock _shedLock = new();
    private IDisposable? _shedRegistration;

    // ── Background tasks ──────────────────────────────────────────────────────
    private readonly CancellationTokenSource _cts        = new();
    private readonly Task                    _flushTask;
    private readonly Task                    _rollupTask;

    // 0 = live, 1 = disposed. Guards against the multiple DisposeAsync calls
    // that occur at host shutdown (see DisposeAsync).
    private int _disposed;

    /// <summary>
    /// The one teardown. A later caller waits for it to end rather
    /// than returning on the <see cref="_disposed"/> exchange: being idempotent means not
    /// tearing down twice, not telling the second caller that a teardown it never waited for
    /// is over. Three call sites dispose this engine at host shutdown, and a shutdown timeout
    /// turns that sequence into an overlap — see <see cref="DisposeAsync"/>.
    /// </summary>
    private readonly SharedTeardown _teardown = new();

    /// <summary>
    /// 1 once the log is about to be unmapped. <see cref="Ingest"/> is gated on THIS and not
    /// on <see cref="_disposed"/>, because everything between the two is still fully durable:
    /// the log is open, the final flush has not run, and a point arriving there is written and
    /// replayed like any other. Only the last step of the teardown has to turn callers away.
    /// </summary>
    private int _ingestClosed;

    /// <param name="rewriteGate">
    /// The turn the metric rewrites take with the trace compaction pass (#125) — the process's one
    /// instance, from DI. Null: this engine's own, shared with nothing.
    /// </param>
    public MetricStorageEngine(string dataDir, ILogger<MetricStorageEngine> logger,
                               MetricsOptions? options = null, TimeProvider? timeProvider = null,
                               BackgroundRewriteGate? rewriteGate = null)
    {
        _dataDir = dataDir;
        _logger  = logger;
        _time    = timeProvider ?? TimeProvider.System;
        _options = options ?? new MetricsOptions();
        _rewriteGate = rewriteGate ?? new BackgroundRewriteGate();
        Directory.CreateDirectory(dataDir);

        // ONE MemoryBudgets.Current() for the whole engine: it allocates (the GC's configuration
        // dictionary) and the figures cannot change while the process runs, so reading it per
        // derived cap would be five dictionaries for five identical answers.
        var budgets                = MemoryBudgets.Current();
        _hotFlushBytes             = Math.Max(HotPointBytes, _options.HotTierBytesFor(in budgets));
        _minFlushBytes             = Math.Min(_hotFlushBytes, _options.MinFlushBytesFor(in budgets));
        _flushCheckInterval        = _options.FlushCheckInterval > TimeSpan.Zero
                                        ? _options.FlushCheckInterval : TimeSpan.FromSeconds(60);
        _rollupInterval            = RollupIntervalForTest.Value ?? TimeSpan.FromMinutes(5);
        _maxHotAge                 = _options.MaxHotAge > TimeSpan.Zero
                                        ? _options.MaxHotAge : TimeSpan.FromHours(1);
        _staleSeriesAge            = TimeSpan.FromTicks(_maxHotAge.Ticks * 2);
        // At least an hour of raw points, and 5-minute points no younger than the raw ones.
        var rawAge    = _options.RawRetention > TimeSpan.FromHours(1) ? _options.RawRetention : TimeSpan.FromHours(1);
        var fiveMin   = _options.FiveMinuteRetention > rawAge ? _options.FiveMinuteRetention : rawAge;
        if (rawAge != _options.RawRetention)
            _logger.LogWarning("Metric RawRetention {Configured} is below the 1 h floor and was raised to {Effective}.", _options.RawRetention, rawAge);
        if (fiveMin != _options.FiveMinuteRetention)
            _logger.LogWarning("Metric FiveMinuteRetention {Configured} is below RawRetention {Raw} and was raised to {Effective}.", _options.FiveMinuteRetention, rawAge, fiveMin);
        _rawAge = rawAge;
        _fiveMinAge = fiveMin;
        _maxLabelValuesPerKey      = Math.Max(1, _options.MaxLabelValuesPerKey);
        _maxTrackedSeriesPerMetric = Math.Max(1, _options.MaxTrackedSeriesPerMetric);
        _exemplarsPerMetric        = _options.ExemplarsPerMetricFor(in budgets);
        // Not MaxExemplarMetrics: that is the operator's ceiling, and the BUDGET is the other
        // one. Once the depth has hit its 64-slot floor the cap alone bounds nothing — every
        // further ring is 13 KB of heap nothing can ever take back — so the ring count gives way
        // instead. See MetricsOptions.MaxExemplarMetricsFor.
        _maxExemplarMetrics        = _options.MaxExemplarMetricsFor(in budgets);
        _walInitialBytes           = _options.WalInitialBytesFor(in budgets);
        _rewriteBudgetBytes        = Math.Max(1, _options.RewriteBudgetBytesFor(in budgets));

        LogBudgets(_logger, _hotFlushBytes, _minFlushBytes, _walInitialBytes, _exemplarsPerMetric, _maxExemplarMetrics,
                   (long)_exemplarsPerMetric * _maxExemplarMetrics * MetricsOptions.ExemplarBytes,
                   _rewriteBudgetBytes, budgets.ManagedLimitBytes / 1048576);

        // The WAL, unlike cold-segment discovery, must be open and replayed before the first
        // point is accepted, or a restart would interleave recovered and live data. Replay is
        // a sequential walk of one mmap'd file bounded by the flush thresholds.
        _wal = MetricWriteAheadLog.Open(Path.Combine(dataDir, "metrics.wal"),
                                        _walInitialBytes, logger);
        RecoverFromWal();

        // Leftover builds from a flush or rollup killed between the write and the rename. HERE,
        // and not beside the cold scan that it was written next to: that scan runs in the flush
        // loop, in the background, while ingest is already being accepted, and a wildcard delete
        // over *.mts.tmp in a directory with live writers unlinks whatever a flush crossing
        // the flush threshold has open at that moment. On Linux the unlink succeeds under the open
        // handle — the writer goes on filling an inode with no name, then FileInfo(tmpPath) or
        // the rename throws — and the flush treats a healthy write as a failed one: the whole
        // snapshot back into the hot tier, the generation abandoned, "Failed to flush metric hot
        // tier" logged against a disk that was fine. The *.seg.tmp sweep this was modelled on is
        // safe because it shares the flush lock with the path that writes those files; the metric
        // threshold flush is scheduled off the ingest path and shares no lock with the scan.
        //
        // Nothing races the constructor. The engine that owns every writer of these files is the
        // one being built, so there is no flush, no rollup and no ingest to collide with, and
        // that is a property of WHERE this runs rather than of what it checks — no age or
        // ownership test would give it.
        foreach (var tmp in Directory.EnumerateFiles(dataDir, "*.mts" + MetricWriter.TempSuffix))
        {
            try { File.Delete(tmp); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete leftover temp metric segment {File}", tmp); }
        }

        // Cold-segment discovery + catalog seeding read every .mts file — far too
        // heavy for the startup path (it ran before Kestrel bound the port). The
        // flush loop performs it as its first act in the background instead:
        // ingest works from second zero, cold data becomes queryable when done.
        _flushTask  = Task.Run(FlushLoopAsync);
        _rollupTask = Task.Run(RollupLoopAsync);
    }

    /// <summary>
    /// Rebuilds the hot tier from the log left behind by an unclean shutdown. Recovered
    /// points are NOT written back to the log — they are already in it, and it keeps
    /// appending after the last valid entry.
    /// </summary>
    /// <summary>
    /// Test seam: asked as the start replays the WAL; an exception it returns is thrown there, as a replay that cannot
    /// read the log throws. An <see cref="AsyncLocal{T}"/>, so it reaches only the engines its test constructs. Null in
    /// production.
    /// </summary>
    internal static readonly AsyncLocal<Func<Exception>?> ReplayFailsForTest = new();

    private void RecoverFromWal()
    {
        List<MetricWriteAheadLog.RecoveredPoint> recovered;
        int unresolved;
        try
        {
            if (ReplayFailsForTest.Value?.Invoke() is { } failure) throw failure;
            recovered = _wal.ReadAll(out unresolved);
        }
        catch (Exception ex)
        {
            // The start fails (round-6 review R6-M3), as the open's failed walk does. It went on "with an empty hot
            // tier", and its next flush committed the log: every point the replay had not read went with it — 0 of a
            // crash's 10 in the review's probe. The log is closed as it is, and the next start replays it.
            try { _logger.LogCritical(ex, "Metric WAL replay failed — the metric engine does not start; the WAL is kept for the next start to replay"); }
            catch (Exception) { /* the throw below says it */ }
            try { _wal.Dispose(); }
            catch (Exception) { /* the process is ending its start; the handle goes with it */ }
            throw new IOException("The metric WAL could not be replayed; it is kept for the next start (see the inner exception)", ex);
        }

        if (unresolved > 0)
            _logger.LogWarning("Metric WAL: {Count} point(s) referenced a series missing from the pool and were skipped",
                unresolved);
        if (recovered.Count == 0) return;

        long oldestNano    = long.MaxValue;
        long futureLimit   = FutureLimitNanos();
        int  droppedFuture = 0;
        long nowTicks      = _time.GetUtcNow().UtcTicks;
        long replayedBytes = 0;
        int  replayed      = 0;

        foreach (var r in recovered)
        {
            // See MaxFutureSkewNanos. Recovery replays whatever the log holds, and the log is
            // exactly where the incident's year-2116 point came from — every restart pushed it
            // back into the hot tier, and every flush from there minted another immortal file.
            if (r.Point.TimestampUnixNano > futureLimit) { droppedFuture++; continue; }

            var item = new MetricIngestItem
            {
                Name              = r.Name,
                Kind              = r.Kind,
                Unit              = r.Unit,
                Labels            = r.Labels,
                TimestampUnixNano = r.Point.TimestampUnixNano,
                BucketBounds      = r.Bounds,
                // Exemplars are not logged (see MetricWriteAheadLog) — a flush never
                // persisted them either, so replay restores exactly what a flush would have.
            };
            replayedBytes += ApplyToHotTier(item, r.Point, nowTicks, out _);
            replayed++;
            if (r.Point.TimestampUnixNano > 0 && r.Point.TimestampUnixNano < oldestNano)
                oldestNano = r.Point.TimestampUnixNano;
        }
        CountIntoTier(replayed, replayedBytes);   // dated below, by the data

        // Date the tier by the data, not by this restart: leaving _hotSince at "now" would
        // restart the MaxHotAge clock on every start, so a crash-restart loop could keep
        // points out of a file indefinitely. Clamped to now, because the timestamp comes
        // from the client and a skewed clock must not push the tier into the future.
        if (oldestNano is > 0 and < long.MaxValue)
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(oldestNano / 1_000_000L).UtcDateTime;
            var nowUtc = _time.GetUtcNow().UtcDateTime;
            _hotSince = at < nowUtc ? at : nowUtc;
        }

        if (droppedFuture > 0) ReportFutureDrops(droppedFuture, "WAL recovery");

        _logger.LogInformation("Recovered {Count} metric point(s) from the write-ahead log",
            recovered.Count - droppedFuture);
    }

    /// <summary>
    /// Says that far-future points were refused, without saying it once per batch: a client
    /// with a broken clock sends every batch broken, and ingest handles many batches a second.
    /// One warning a minute, carrying both the increment and the lifetime total, reads the
    /// same and costs nothing.
    /// </summary>
    private void ReportFutureDrops(int dropped, string where)
    {
        long total = Interlocked.Add(ref _futureDroppedTotal, dropped);

        long now  = Environment.TickCount64;
        long last = Volatile.Read(ref _futureDropLastLogTicks);
        if (last != 0 && now - last < 60_000) return;
        if (Interlocked.CompareExchange(ref _futureDropLastLogTicks, now, last) != last) return;

        _logger.LogWarning(
            "Dropped {Dropped} metric point(s) at {Where} with timestamps more than 24 h in the future " +
            "({Total} since start). A point that far ahead makes its cold file immortal for rollup and " +
            "retention; real clock skew stays well under the margin.",
            dropped, where, total);
    }

    // ── IMetricIngester ───────────────────────────────────────────────────────

    public int Ingest(ReadOnlySpan<MetricIngestItem> items)
    {
        long hotBytes = 0;

        long futureLimit   = FutureLimitNanos();
        int  droppedFuture = 0;

        // WHAT THE EXEMPLAR PASS BELOW NEEDS FROM THIS LOOP, BY ITEM ORDINAL. Exemplars are
        // optional in OTLP and most exporters send none, but the pass re-walked the WHOLE batch
        // regardless — re-testing every item's timestamp against the future limit a second time
        // to discover, item by item, that there was nothing there. Worse, for an item that DID
        // carry one it re-resolved the series with a second _hot.TryGetValue on a rebuilt
        // SeriesKey, whose hash is uncached (a string hash of the name and one of the unit) —
        // work ApplyToHotTier had just done for that same item. The loop already holds both
        // answers; this is what it costs to remember them. Null while the batch has shown no
        // exemplar, which is the common case and the one that must stay free. (Folding the pass
        // INTO this loop is the change that cannot be made: the loop runs under _snapshotLock,
        // and the exemplar ring must not.)
        HotSeries?[]? resolved = null;

        // THE HIGHEST ORDINAL THIS BATCH WROTE, so the return path can clear what it wrote
        // instead of the array it was given. See the finally below.
        int  lastResolved      = -1;
        bool exemplarsConsumed = false;

        // THE BATCH AS THE LOG WANTS IT — see the three passes below. In the ordinary case
        // (nothing refused by the future-skew guard) this is `items` itself and these stay null:
        // the batch is already contiguous and its ordinals are already its indices, so there is
        // nothing to build. Only a refused point makes the accepted set non-contiguous, and only
        // then are the two arrays rented — `accepted` for the log's span and `accOrdinal` to map
        // back, because the exemplar pass indexes `resolved` by the ORIGINAL ordinal.
        MetricIngestItem[]? accepted   = null;
        int[]?              accOrdinal = null;
        int                 accCount   = 0;

        // One pool index per accepted point, resolved without the log's write lock; and the
        // registry epoch they were resolved in, which the log re-checks under it.
        uint[]?             seriesIndex = null;
        long                walEpoch    = 0;

        try
        {
            // Logging a point and making it visible must be one step with respect to a flush's
            // snapshot, or a point that lands between the two would be in neither the files nor
            // (after the commit) the log — durable nowhere despite the guarantee above. Held
            // shared: this excludes the drain, not other ingests, which need no exclusion.
            _snapshotLock.EnterReadLock();
            try
            {
                // The log is gone or is about to be. MetricWriteAheadLog.Append returns SILENTLY
                // once disposed, so carrying on would file every remaining point of this batch
                // into a hot tier nobody will flush again and then return normally — the caller is
                // told a batch was accepted that is durable nowhere. Throwing is what an exporter
                // reads as a failed export and retries. Checked under the read lock, which the
                // teardown takes exclusively before it sets this: no Append can straddle the two.
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _ingestClosed) != 0, this);

                // PASS 1 — decide, and resolve. Two things ride on this one traversal because a
                // second one does not get the item graph back out of L2 at OTLP batch sizes:
                //
                //  * See MaxFutureSkewNanos: a refused point must not become the durable copy of
                //    anything, so the refusals are found BEFORE the log is touched. The common
                //    batch has none and walks out of here having copied nothing — `logged` is
                //    the caller's own span and `accepted`/`accOrdinal` stay null.
                //  * The log's series index is resolved here, OUTSIDE its write lock, so the
                //    critical section holds no dictionary lookup per point. See
                //    MetricWriteAheadLog.ResolveSeries / SeriesEpoch.
                var logged = items;

                walEpoch     = _wal.SeriesEpoch;      // read BEFORE the first resolution
                seriesIndex  = ArrayPool<uint>.Shared.Rent(items.Length);
                int resolvedCount = 0;

                for (int i = 0; i < items.Length; i++)
                {
                    var item = items[i];

                    if (item.TimestampUnixNano > futureLimit)
                    {
                        droppedFuture++;
                        if (accepted is null)
                        {
                            // First refusal: the accepted set stops being the batch, so it has to
                            // be compacted — and the original ordinal of every survivor carried,
                            // because the exemplar pass indexes its handover by THAT.
                            accepted   = ArrayPool<MetricIngestItem>.Shared.Rent(items.Length);
                            accOrdinal = ArrayPool<int>.Shared.Rent(items.Length);
                            items[..i].CopyTo(accepted);
                            for (int j = 0; j < i; j++) accOrdinal[j] = j;
                            accCount = i;
                        }
                        continue;
                    }

                    if (accepted is not null)
                    {
                        accepted[accCount]   = item;
                        accOrdinal![accCount] = i;
                        accCount++;
                    }

                    seriesIndex[resolvedCount++] = _wal.ResolveSeries(item);
                }

                if (accepted is not null) logged = accepted.AsSpan(0, accCount);

                // PASS 2 — durable. ONE write-lock acquisition for the whole batch, and
                // all-or-nothing: a throw here (Grow on a full disk) leaves nothing claimed in
                // the log AND nothing in the tier, where the per-point shape left the prefix in
                // both and the remainder in neither.
                _wal.AppendResolved(logged, seriesIndex.AsSpan(0, resolvedCount), walEpoch);

                // PASS 3 — visible. Ordering against a flush's snapshot is what _snapshotLock
                // provides, and it is held across all three passes, so "logged, then published"
                // is still one step as far as the drain is concerned. The tier's counters are
                // added once for the whole batch, below — see CountIntoTier.
                long nowTicks   = _time.GetUtcNow().UtcTicks;
                long batchBytes = 0;
                for (int j = 0; j < logged.Length; j++)
                {
                    var item    = logged[j];
                    var point   = item.ToDataPoint();        // the same derivation the log used
                    batchBytes += ApplyToHotTier(item, in point, nowTicks, out var series);

                    if (item.Exemplars is { Length: > 0 })
                    {
                        // Rented, not allocated: an exemplar-carrying batch is a steady-state shape,
                        // not a one-off, and this must not put a per-batch array in front of the GC.
                        int ordinal  = accOrdinal is null ? j : accOrdinal[j];
                        resolved   ??= ArrayPool<HotSeries?>.Shared.Rent(items.Length);
                        resolved[ordinal] = series;
                        if (ordinal > lastResolved) lastResolved = ordinal;
                    }
                }

                hotBytes = CountIntoTier(logged.Length, batchBytes);
            }
            finally { _snapshotLock.ExitReadLock(); }

            // THE FLUSH FIRST, the moment the batch is visible: it is the one piece of what this
            // call owes that another thread does, so every microsecond spent here before it is a
            // microsecond the tier sits over its budget with nobody draining it. It used to come
            // last, behind the pre-grow below (a file extension) and the exemplar pass. Neither
            // needs it later: the pre-grow serialises with the flush's commit on the log's
            // _resizeLock and re-checks the room under it (a commit that emptied the log first
            // simply leaves nothing to grow), and the exemplar rings are not part of the flush.
            // OnThresholdFlushScheduledForTest still fires inside this call.
            if (hotBytes >= _hotFlushBytes
                && System.Threading.Interlocked.CompareExchange(ref _thresholdFlushScheduled, 1, 0) == 0)
            {
                // Discarded, necessarily — an ingest call cannot wait on a flush. What the flush
                // has to say about itself is therefore said by the continuation inside, not here.
                _ = ScheduleThresholdFlush();
            }

            // A log growth this batch claimed runs HERE, outside the snapshot lock, so the
            // threshold flush's write lock is never held off by a file extension. See
            // MetricWriteAheadLog.WantsPreGrowLocked.
            _wal.PreGrowIfClaimed();

            if (droppedFuture > 0) ReportFutureDrops(droppedFuture, "ingest");

            if (resolved is not null)
            {
                AddExemplars(items, futureLimit, resolved);
                exemplarsConsumed = true;   // every ordinal it read, it also cleared
            }

            return droppedFuture;
        }
        finally
        {
            // NOTHING THIS BATCH WROTE MAY OUTLIVE IT — and that is a statement about the
            // ordinals it wrote, not about the array it happened to be handed.
            //
            // A HotSeries reference left in a pooled slot keeps a series — its points, its label
            // set, its catalog entry — alive for as long as the pool holds the array, long after
            // a stale sweep had evicted it, so it has to go. `clearArray: true` was the blunt way
            // to say so and it says far too much: ArrayPool rounds a rent up to a power of two,
            // so a 10 000-point batch is handed 16 384 slots and the return memset all of them
            // — 128 KB of writes, per exemplar-carrying batch, to null a handful of references
            // and then re-null 16 000 slots that were already null.
            //
            // <see cref="AddExemplars"/> nulls each slot as it consumes it, which is exactly the
            // set that was written and costs one store per exemplar-carrying item. The span clear
            // is the net under it: reached only when the pass did not run (an exception on the
            // way there), bounded by the ordinals this batch actually wrote rather than by the
            // rented length, and never by the whole array.
            if (resolved is not null)
            {
                if (!exemplarsConsumed && lastResolved >= 0) resolved.AsSpan(0, lastResolved + 1).Clear();
                ArrayPool<HotSeries?>.Shared.Return(resolved, clearArray: false);
            }

            // The same argument for the compaction array, on the rarer path that rented one:
            // `accepted` holds MetricIngestItem references, so a slot left set keeps a whole
            // point graph — its labels, its bucket arrays, its exemplars — alive for as long as
            // the pool holds the array, which is the life of the process. Cleared over the
            // ordinals this batch wrote, not over the rounded-up rented length (a 10 000-item
            // batch is handed 16 384 slots). `accOrdinal` is int[] and refers to nothing.
            if (accepted is not null)
            {
                accepted.AsSpan(0, accCount).Clear();
                ArrayPool<MetricIngestItem>.Shared.Return(accepted, clearArray: false);
            }
            if (accOrdinal is not null)
                ArrayPool<int>.Shared.Return(accOrdinal, clearArray: false);
            if (seriesIndex is not null)
                ArrayPool<uint>.Shared.Return(seriesIndex, clearArray: false);
        }
    }

    /// <summary>
    /// Files the batch's exemplars into their per-metric rings. Reached only when the ingest loop
    /// saw at least one — see <c>resolved</c> in <see cref="Ingest"/> — because the rings are
    /// optional in OTLP, most exporters send none, and this walk used to run over every batch
    /// regardless, re-testing each item's timestamp to find nothing.
    ///
    /// <para>Outside <c>_snapshotLock</c> on purpose: exemplars are not written to the log and a
    /// ring takes a lock of its own, so they have no business inside the window that excludes the
    /// flush drain.</para>
    ///
    /// <para><paramref name="resolved"/> is the ingest loop's own answer, by item ordinal: the
    /// <see cref="HotSeries"/> each exemplar-carrying item was filed into. It is here because
    /// this pass needs the series' canonical label set and used to go and find it again — a
    /// second <c>_hot</c> probe, on a <see cref="SeriesKey"/> whose record-struct hash is
    /// recomputed from scratch (the name's string hash, the unit's, the label set's cached one),
    /// per exemplar-carrying item, for an answer the caller had already computed. Only the
    /// ordinals this pass will read are written, and the array is pooled, so the handover costs
    /// no allocation.</para>
    /// </summary>
    private void AddExemplars(ReadOnlySpan<MetricIngestItem> items, long futureLimit, HotSeries?[] resolved)
    {
        Interlocked.Increment(ref _exemplarPasses);

        // The ring handle is carried across items: an OTLP batch arrives grouped by instrument,
        // so consecutive items share a name and the reference test replaces a dictionary lookup
        // per point with a pointer comparison.
        string?       lastName = null;
        ExemplarRing? lastRing = null;

        // THE RUN: consecutive exemplars bound for one ring, handed over with ONE slot claim
        // (ExemplarRing.AddRange) instead of one interlocked add each. Rented, and cleared of
        // what it held before it goes back — an entry references a label set.
        ExemplarSample[]? run      = null;
        int               runCount = 0;
        ExemplarRing?     runRing  = null;
        try
        {
            for (int i = 0; i < items.Length; i++)
            {
                var item = items[i];

                // See MaxFutureSkewNanos. A refused point's exemplars are stamped by the same
                // broken clock, and GetExemplars sorts newest-first — an admitted far-future
                // exemplar would sort to the TOP of every answer until the ring rotates it out.
                if (item.TimestampUnixNano > futureLimit) continue;
                if (item.Exemplars is not { Length: > 0 } exs) continue;

                // TAKEN AND CLEARED IN ONE STEP, HERE AND NOT BELOW, because the slot has to be
                // cleared on every way out of this iteration and there are three of them (a refused
                // ring, a full ring table, and the ordinary path). The ingest loop writes a slot
                // exactly when both tests above pass, so this is precisely the written set — which
                // is what lets the caller return the array without a memset of all 16 384 slots.
                var series = resolved[i];
                resolved[i] = null;

                ExemplarRing? ring;
                if (ReferenceEquals(item.Name, lastName))
                {
                    ring = lastRing;
                    if (ring is null) continue;                 // the same name, refused above
                }
                else if (!_exemplars.TryGetValue(item.Name, out ring))
                {
                    // The ring cap is checked before GetOrAdd creates one: past it a NEW name is
                    // refused, while names that already have a ring keep working. GetOrAdd's factory
                    // can run more than once under contention, so the count is the gate, not the
                    // allocation.
                    if (ExemplarRingsFull())
                    {
                        Interlocked.Increment(ref _exemplarMetricsRefused);
                        lastName = item.Name;
                        lastRing = null;
                        continue;
                    }
                    ring = _exemplars.GetOrAdd(item.Name, static (_, s) => new ExemplarRing(s), _exemplarsPerMetric);
                }
                lastName = item.Name;
                lastRing = ring;

                // THE SERIES' CANONICAL LABEL SET, NOT THE POINT'S OWN INSTANCE. A ring entry is the
                // one piece of metric memory nothing prunes, ages out, sheds or counts, and it used
                // to be handed `item.Labels` — the LabelSet the OTLP parser builds FRESH for every
                // data point (~480 B for the five-label HTTP shape, strings included). Nothing else
                // keeps that instance: `_hot` keeps only the first batch's key, `_meta` keeps only
                // the first instance of each string, and `MetricDataPoint` carries no labels at all.
                // So from the second batch on the ring was the sole owner of one distinct label set
                // per exemplar, and an entry cost 860 B weighed against a budget divisor of
                // MetricsOptions.ExemplarBytes = 208 — every derived ring 4.1x the budget it was
                // sized against, inside the heap this whole package exists to fit.
                //
                // The ingest loop filed this very point into that series and left the reference in
                // `resolved`, so there is nothing to look up: the second _hot probe this used to do
                // re-hashed a SeriesKey the caller had just hashed. Holding the reference is also
                // stricter than the lookup was — a stale sweep between the two passes could make the
                // lookup miss and fall back to the point's own (uncanonical, uniquely owned) set.
                var labels = series is not null ? series.Labels : item.Labels;

                if (!ReferenceEquals(ring, runRing))
                {
                    if (runCount > 0) FlushExemplarRun(runRing!, run!, ref runCount);
                    runRing = ring;
                }

                foreach (var ex in exs)
                {
                    // The exemplar's OWN clock, not the point's: OTLP parses time_unix_nano per
                    // exemplar, so a sane point can carry a 2116-stamped exemplar — and the skip
                    // above, keyed on the point, would wave it straight through to the top of
                    // every newest-first answer.
                    if (ex.TimestampUnixNano > futureLimit) continue;

                    run ??= ArrayPool<ExemplarSample>.Shared.Rent(64);
                    if (runCount == run.Length)
                    {
                        // A run as long as the ring cannot keep more than the ring holds anyway.
                        if (runCount >= ring.Capacity) FlushExemplarRun(ring, run, ref runCount);
                        else
                        {
                            var bigger = ArrayPool<ExemplarSample>.Shared.Rent(run.Length * 2);
                            run.AsSpan(0, runCount).CopyTo(bigger);
                            Array.Clear(run, 0, runCount);
                            ArrayPool<ExemplarSample>.Shared.Return(run);
                            run = bigger;
                        }
                    }

                    run[runCount++] = new ExemplarSample
                    {
                        TimestampUnixNano = ex.TimestampUnixNano,
                        Value             = ex.Value,
                        TraceId           = ex.TraceId,
                        SpanId            = ex.SpanId,
                        Labels            = labels,
                    };
                }
            }

            if (runCount > 0) FlushExemplarRun(runRing!, run!, ref runCount);
        }
        finally
        {
            if (run is not null)
            {
                Array.Clear(run, 0, runCount);
                ArrayPool<ExemplarSample>.Shared.Return(run);
            }
        }
    }

    /// <summary>Hands a run to its ring and empties it. See <see cref="ExemplarRing.AddRange"/>.</summary>
    private static void FlushExemplarRun(ExemplarRing ring, ExemplarSample[] run, ref int runCount)
    {
        ring.AddRange(run.AsSpan(0, runCount));
        Array.Clear(run, 0, runCount);
        runCount = 0;
    }

    /// <summary>
    /// Whether a metric name that has no ring may still take one.
    ///
    /// <para><b>The count is asked at most once more than there are rings.</b>
    /// <c>ConcurrentDictionary.Count</c> acquires EVERY lock in the table — the reason
    /// <see cref="RegisterMeta"/> tests <c>ContainsKey</c> before it counts — and this dictionary
    /// is built with the default <c>growLockArray</c>, so a table holding the 256-name cap
    /// carries 64-128 monitors, taken from lock 0 upwards, on the ingest path. Nothing ever
    /// removes a ring, so the count is monotone and the answer past the cap is permanently yes:
    /// a deployment with more exemplar-carrying instruments than the cap was paying one full
    /// all-locks sweep per REFUSED NAME per batch, for the life of the process, with every
    /// concurrent ingest thread's exemplar pass serialising against the others inside it.</para>
    ///
    /// <para>The latch is deliberately set only here and never cleared. <c>GetOrAdd</c>'s factory
    /// can run more than once under contention and the count is the gate rather than the
    /// allocation, so the table may end a race a ring or two over the cap — which is what the
    /// cap has always allowed, and one more reason the answer cannot come back down.</para>
    /// </summary>
    private bool ExemplarRingsFull()
    {
        if (Volatile.Read(ref _exemplarRingsFull) != 0) return true;

        Interlocked.Increment(ref _exemplarCapCounts);
        if (_exemplars.Count < _maxExemplarMetrics) return false;

        Volatile.Write(ref _exemplarRingsFull, 1);
        return true;
    }

    /// <summary>
    /// Fire-and-forget the threshold flush, tracked so shutdown can await it — the same shape
    /// as <c>Ameto.Storage.StorageEngine.ScheduleFlush</c>, which solved this first.
    ///
    /// <para>The handle is registered BEFORE the flush can run, which <c>Task.Run</c> cannot
    /// do: its argument is evaluated first, so a pool thread is already inside the flush while
    /// the calling thread has yet to publish anything. The body's first act is to await a gate
    /// completed at the end of this method, so registration is not merely likely to win that
    /// race — it precedes the body's first instruction.</para>
    /// </summary>
    private Task ScheduleThresholdFlush()
    {
        var gate  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flush = RunThresholdFlushAsync(gate.Task);

        _inFlightFlushes[flush] = 0;
        // Static lambda + state argument: no closure is captured for a path that runs on
        // every threshold crossing. ExecuteSynchronously keeps the bookkeeping on the
        // completing thread rather than queueing a work item just to erase a dictionary entry.
        //
        // Reporting the failure is the second half, and it belongs here because this is the
        // only place that HOLDS the task: the periodic path got its "a tick that throws must
        // cost one tick" wrapper in the loop that awaits it, while the threshold path's only
        // caller is Ingest, which discards it. A throw out of FlushHotTierAsync therefore went
        // nowhere — no log line, no rethrow, nothing but a TaskScheduler.UnobservedTaskException
        // at some later finalisation, which no deployment reads. The tripwire this PR added to
        // BeginFlush is exactly such a throw. (Not, as this comment once claimed, a permanent
        // one: a log dead enough to be tested by CommitFlush refuses every later BeginFlush on
        // its own account, so the order of the clear never decided anything — see the paragraph
        // in MetricWriteAheadLog.CommitFlush, which keeps the clear first as defence, not as
        // repair.) The reporting below is what makes either state visible at all. Silence was
        // the whole cost.
        //
        // Reading t.Exception is also what marks it observed, so the discarded task above is no
        // longer a finaliser-time surprise. The task is still handed back to whoever called,
        // faulted and all — ScheduleThresholdFlushForTest depends on that.
        _ = flush.ContinueWith(
            static (t, s) =>
            {
                var self = (MetricStorageEngine)s!;
                self._inFlightFlushes.TryRemove(t, out _);
                if (t.Exception is { } ex)
                    self._logger.LogError(ex.InnerException ?? ex,
                        "Threshold metric flush failed; the hot tier keeps its points and the next crossing schedules another");
            },
            this, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        gate.SetResult();   // registered — the flush may start
        OnThresholdFlushScheduledForTest?.Invoke(flush);
        return flush;
    }

    /// <summary>
    /// Test hook: schedules a threshold flush exactly as crossing
    /// the byte threshold does, without the points needed to cross it.
    /// </summary>
    internal Task ScheduleThresholdFlushForTest() => ScheduleThresholdFlush();

    /// <summary>
    /// Test hook: one tick of the PERIODIC path — the flush that is not behind the threshold
    /// CAS, and therefore the one that could overlap a threshold flush. Goes through
    /// <see cref="FlushIfDueAsync"/> rather than straight to the flush, so the tier still has
    /// to earn its files exactly as it does in the loop.
    /// </summary>
    internal Task FlushPeriodicForTest() => FlushIfDueAsync();

    /// <summary>
    /// Test seam: the clock a rollup pass reads the ages of files from, so that a run over weeks of points
    /// can live through them. Apart from the constructor's clock, which the back-off tests move while their
    /// files are dated by the machine's. Null in production: the machine's clock.
    /// </summary>
    internal TimeProvider? RollupClockForTest;

    /// <summary>Test hook: one rollup pass, now — what the rollup loop runs on its timer.</summary>
    internal Task PerformRollupForTest(CancellationToken ct = default) => PerformRollupAsync(ct);

    /// <summary>
    /// Test hook: files written beside the engine into its data directory, entered into the cold
    /// catalog as a flush or a rollup would enter its own outputs.
    /// </summary>
    internal void AdoptColdSegmentsForTest(IEnumerable<MetricSegmentInfo> infos)
    {
        if (!TryEnterColdWrite()) return;
        try { _coldSegments.AddRange(infos); }
        finally { _coldLock.ExitWriteLock(); }
    }

    /// <summary>Test hook: the cold tier's catalog, copied under its read lock. Empty once the tier is closed.</summary>
    internal List<MetricSegmentInfo> ColdSegmentsForTest
    {
        get
        {
            if (!TryEnterColdRead()) return [];
            try { return [.. _coldSegments]; }
            finally { _coldLock.ExitReadLock(); }
        }
    }

    /// <summary>
    /// Test hook: the flush-check tick's stale sweep on its own, synchronously, with its evicted
    /// count returned. What <see cref="FlushPeriodicForTest"/> reaches on an idle tier, minus the
    /// async machinery around it — so a measurement of what the sweep costs is a measurement of
    /// the sweep.
    /// </summary>
    internal int SweepStaleSeriesForTest() => SweepStaleSeriesIfIdle();

    // On the owner builder: the finallys below give back the gate's flag and the count shutdown may wait by, and a
    // registration of the await between that runs out of memory is made again rather than let in to skip them.
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task RunThresholdFlushAsync(Task gate)
    {
        await gate.ConfigureAwait(false);
        System.Threading.Interlocked.Increment(ref _thresholdFlushesPastGate);   // before the check: see the field
        try
        {
            // Reached only after this task was registered above, and DisposeAsync sets
            // _disposed before it drains — so the two orders are mutually exclusive. Either
            // the drain saw this task and is awaiting it, or it did not, in which case
            // _disposed was already set when the registration happened and this returns
            // without touching a lock, the log or the disk. There is no third case, which is
            // what leaves an orphan nowhere to start. The points are not lost by returning:
            // they are in the WAL above the last committed generation, so the next start
            // replays them.
            if (Volatile.Read(ref _disposed) != 0) return;

            System.Threading.Interlocked.Increment(ref _runningThresholdFlushes);
            try     { await FlushHotTierAsync().ConfigureAwait(false); }
            finally { System.Threading.Interlocked.Decrement(ref _runningThresholdFlushes); }
        }
        finally
        {
            System.Threading.Interlocked.Decrement(ref _thresholdFlushesPastGate);
            System.Threading.Interlocked.Exchange(ref _thresholdFlushScheduled, 0);
        }
    }

    /// <summary>
    /// Files one point into its series and the metadata catalog, returning what the point weighs
    /// IN BYTES — the unit the flush threshold is spent in. Shared by live ingest and WAL replay:
    /// replay must not write back into the log it is reading from, and must not trigger a flush
    /// from the constructor.
    ///
    /// <para><b>It does not touch the tier's counters; the caller adds the whole batch once, with
    /// <see cref="CountIntoTier"/>.</b> Two interlocked adds per POINT on two process-wide fields
    /// were what was left serialising ingest once the log took its lock per batch: every Kestrel
    /// thread's every point bounced the same cache lines between cores. See the commit that moved
    /// them, and <c>MetricIngestContentionProbe</c>'s disjoint sweep.</para>
    ///
    /// <para><paramref name="nowUtcTicks"/> is the batch's clock reading, taken once: it only ever
    /// feeds <see cref="HotSeries.LastAppendUtcTicks"/>, which the stale sweep compares against an
    /// age measured in hours.</para>
    ///
    /// <para><paramref name="series"/> is the series the point landed on, handed out because the
    /// exemplar pass needs exactly that instance and resolving it is the expensive half of this
    /// method — see <see cref="AddExemplars"/>. Replay discards it.</para>
    /// </summary>
    private int ApplyToHotTier(MetricIngestItem item, in MetricDataPoint point, long nowUtcTicks, out HotSeries series)
    {
        var key = new SeriesKey(item.Name, item.Kind, item.Unit, item.Labels);
        series  = _hot.GetOrAdd(key, static k => new HotSeries(k.Labels));
        if (!series.Indexed) IndexSeries(in key, series);

        series.Append(point, item.BucketBounds, nowUtcTicks);
        UpdateMeta(item, series);

        return EstimatedPointBytes(in point);
    }

    /// <summary>
    /// Files a series in <see cref="_hotByName"/> — once per series life, not per point. Two
    /// threads first seeing the same new series both get here and both store the same instance;
    /// the store is an overwrite so that is idempotent. Call under <c>_snapshotLock</c> (read or
    /// write), which is what keeps eviction out of the window between the <c>_hot</c> insert and
    /// this.
    /// </summary>
    private void IndexSeries(in SeriesKey key, HotSeries series)
    {
        var byName = _hotByName.GetOrAdd(key.Name, static _ => new ConcurrentDictionary<SeriesKey, HotSeries>());
        byName[key]    = series;
        series.Indexed = true;
    }

    /// <summary>
    /// Adds a batch's points to the tier's counters — ONE interlocked add per counter per batch —
    /// and returns the tier's new size in bytes. Dates the tier when this batch is the one that
    /// took it from empty, which is the per-point rule (<c>total == 1</c>) stated for a batch: of
    /// all concurrent adders, exactly one sees the total equal to its own contribution.
    ///
    /// <para>Call from inside <c>_snapshotLock</c>'s read section, after the batch's points are
    /// in their series, as the per-point adds were: the drain zeroes these under the write lock,
    /// so a batch's points and its counts land on the same side of it.</para>
    /// </summary>
    private long CountIntoTier(int points, long bytes)
    {
        if (points == 0) return Volatile.Read(ref _hotPointBytes);

        long total = System.Threading.Interlocked.Add(ref _hotPointBytes, bytes);
        if (System.Threading.Interlocked.Add(ref _hotPointCount, points) == points)
            _hotSince = _time.GetUtcNow().UtcDateTime;   // tier went from empty to holding data
        return total;
    }

    /// <summary>
    /// What one point weighs in the tier, in the unit the memory budget is spent in.
    ///
    /// <para>A POINT COUNT IS THE WRONG UNIT and that is the whole reason this exists: a
    /// 16-bucket histogram point carries its own <c>long[]</c> and is 4.3x a scalar point
    /// (measured: 346 B against 185 B resident), so the same 500 000-point ceiling is 20 MB of
    /// gauges or 84 MB of histograms — on a host that was never asked how much it had.</para>
    ///
    /// <para><see cref="HotPointBytes"/> is the marginal cost of a scalar point, not the 40 bytes
    /// <see cref="MetricDataPoint"/> measures: the points live in a <see cref="List{T}"/> that
    /// grows by doubling, so a series holding N points owns between N and 2N slots. Measured at
    /// 300 points a series (capacity 512): 75 B a point including the series' own share. The
    /// bucket array, by contrast, is exact — the reconnaissance's gauge-to-histogram delta was
    /// 153 B a point for 16 buckets against the 152 B this computes.</para>
    /// </summary>
    internal const int HotPointBytes       = 64;
    private  const int BucketArrayOverhead = 24;   // object header + length, on 64-bit

    internal static int EstimatedPointBytes(in MetricDataPoint point) =>
        point.BucketCounts is { Length: > 0 } buckets
            ? HotPointBytes + BucketArrayOverhead + buckets.Length * sizeof(long)
            : HotPointBytes;

    /// <summary>
    /// Keeps the Explore catalog current for one ingested point.
    ///
    /// <para><b>The steady state is "this series is already known", and it now costs one field
    /// read.</b> This used to run <c>_meta.GetOrAdd</c> plus a nested <c>GetOrAdd</c> and a
    /// <c>ContainsKey</c> PER LABEL PER POINT — four to eight concurrent-dictionary lookups on
    /// every data point, on the ingest hot path, in a state where by construction nothing can
    /// have changed: a label set IS the series identity, so a point with different labels is a
    /// different series and lands on a different <see cref="HotSeries"/>. The same argument
    /// covers <c>Kind</c> and <c>Unit</c>, which <c>SeriesKey</c> also carries.</para>
    ///
    /// <para>So the catalog entry is cached on the series the first time it is registered, and
    /// after that only <c>LastSeenMs</c> — the one field that genuinely moves — is touched. A
    /// series evicted by the stale sweep and re-created registers again, which is correct and
    /// idempotent: <c>AddSeries</c> is keyed on the label-set hash and the label values are a
    /// set.</para>
    ///
    /// <para>The race between two threads first seeing the same new series is benign: both do
    /// the full walk, both write the same <c>MetricMeta</c> instance (it comes from a
    /// <c>GetOrAdd</c>), and every step of the walk is idempotent.</para>
    /// </summary>
    private void UpdateMeta(MetricIngestItem item, HotSeries series)
    {
        var meta = series.Meta;
        if (meta is null)
        {
            meta = RegisterMeta(item);
            series.Meta = meta;
        }

        long ms = item.TimestampUnixNano / 1_000_000L;
        if (ms > meta.LastSeenMs) meta.LastSeenMs = ms;
    }

    /// <summary>
    /// The full catalog walk — once per series, not once per point. See <see cref="UpdateMeta"/>.
    /// </summary>
    private MetricMeta RegisterMeta(MetricIngestItem item)
    {
        var meta = _meta.GetOrAdd(item.Name, static (_, cap) => new MetricMeta(cap), _maxTrackedSeriesPerMetric);
        meta.Kind = item.Kind;
        if (!string.IsNullOrEmpty(item.Unit)) meta.Unit = item.Unit;

        ReadOnlySpan<string> kv = item.Labels.Interleaved;
        for (int i = 0; i < kv.Length; i += 2)
        {
            if (!IsLastOfItsRun(kv, i)) continue;
            string k = kv[i], v = kv[i + 1];
            var values = meta.LabelValues.GetOrAdd(k, static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
            // ContainsKey first: ConcurrentDictionary.Count acquires EVERY lock in the
            // table, and the cap only needs checking for a value that is actually new.
            if (values.ContainsKey(v)) continue;
            if (values.Count < _maxLabelValuesPerKey) values.TryAdd(v, 0);
        }

        meta.AddSeries(item.Labels.GetHashCode());
        Interlocked.Increment(ref _metaRegistrations);
        return meta;
    }

    /// <summary>
    /// Whether pair <paramref name="i"/> of canonically sorted pairs is the one the catalog records
    /// for its key: always, unless the key repeats — a set stored before ingest collapsed repeated
    /// keys (#92) — and then only the LAST of its run, the ordinal-greatest value, which is the value
    /// the answers write and a filter matches (<see cref="MetricReader.MatchesLabels"/>). Recording
    /// the others offered, in <c>/labels/{key}/values</c>, a value no filter ever selects.
    /// </summary>
    private static bool IsLastOfItsRun(ReadOnlySpan<string> kv, int i) =>
        i + 2 >= kv.Length || !string.Equals(kv[i], kv[i + 2]);

    // ── IMetricStats ──────────────────────────────────────────────────────────

    /// <summary>
    /// What <c>GET /api/metrics/stats</c> aggregates: the cold catalogue copied under its read lock,
    /// the hot tier's counters, and the metric names the hot tier holds series for. Nothing here
    /// opens a file; a segment's bytes are the size it was catalogued with. A closed cold tier
    /// answers with no segments, and the endpoint asks <see cref="Availability"/> to say so.
    /// </summary>
    public MetricStoreSnapshot GetStoreSnapshot()
    {
        List<MetricSegmentInfo> cold = [];
        if (TryEnterColdRead())
        {
            try { cold = [.. _coldSegments]; }
            finally { _coldLock.ExitReadLock(); }
        }

        var hotNames = new List<string>();
        foreach (var (name, byName) in _hotByName)
            if (!byName.IsEmpty) hotNames.Add(name);

        return new MetricStoreSnapshot
        {
            ColdSegments   = cold,
            HotMetricNames = hotNames,
            // Count takes every lock in the table — a page's request, never a poll; see HotSeriesCount.
            HotSeries      = _hot.Count,
            HotPoints      = Volatile.Read(ref _hotPointCount),
            HotBytes       = Volatile.Read(ref _hotPointBytes),
        };
    }

    // ── IMetricCatalog ────────────────────────────────────────────────────────

    public IReadOnlyList<MetricCatalogEntry> GetCatalog(string? search = null)
    {
        var result = new List<MetricCatalogEntry>(_meta.Count);
        foreach (var (name, meta) in _meta)
        {
            if (search is not null && !name.Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
            var keys = meta.LabelValues.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
            result.Add(new MetricCatalogEntry
            {
                Name        = name,
                Kind        = meta.Kind,
                Unit        = meta.Unit,
                LabelKeys   = keys,
                Cardinality = meta.Cardinality,
                LastSeenMs  = meta.LastSeenMs,
            });
        }
        result.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return result;
    }

    public IReadOnlyList<string> GetLabelKeys(string metricName) =>
        _meta.TryGetValue(metricName, out var meta)
            ? meta.LabelValues.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList()
            : [];

    public IReadOnlyList<string> GetLabelValues(string metricName, string labelKey) =>
        _meta.TryGetValue(metricName, out var meta) && meta.LabelValues.TryGetValue(labelKey, out var values)
            ? values.Keys.OrderBy(v => v, StringComparer.Ordinal).ToList()
            : [];

    // ── IMetricExemplars ──────────────────────────────────────────────────────

    public IReadOnlyList<ExemplarSample> GetExemplars(
        string metricName, DateTimeOffset? from, DateTimeOffset? to,
        IReadOnlyDictionary<string, string>? filters, int limit = 200)
    {
        if (!_exemplars.TryGetValue(metricName, out var ring)) return [];

        long fromNano = from.HasValue ? from.Value.ToUnixTimeMilliseconds() * 1_000_000L : long.MinValue;
        long toNano   = to.HasValue   ? to.Value.ToUnixTimeMilliseconds()   * 1_000_000L : long.MaxValue;

        // THE NEWEST `limit` MATCHES, kept in a min-heap on the timestamp while the ring is walked
        // IN PLACE — no copy of the ring (see ExemplarRing), no list of every match, no sort of
        // it, no GetRange copy of the sorted list. Walked newest sequence first: arrival is close
        // to timestamp order, so once the heap is full nearly every older entry fails the one
        // comparison against its minimum and costs nothing more.
        if (limit <= 0) return [];
        long written = ring.Written;
        long oldest  = Math.Max(0, written - ring.Capacity);
        int  size    = (int)Math.Min(limit, written - oldest);
        ExemplarSample[]? heap = null;                     // on the first match: a miss allocates nothing
        int  n       = 0;

        for (long seq = written - 1; seq >= oldest; seq--)
        {
            if (ring.At(seq) is not { } ex) continue;       // claimed, not yet written
            if (ex.TimestampUnixNano < fromNano || ex.TimestampUnixNano > toNano) continue;
            if (n == size && ex.TimestampUnixNano <= heap![0].TimestampUnixNano) continue;
            if (!MatchesLabels(ex.Labels, filters)) continue;

            heap ??= new ExemplarSample[size];
            if (n < size) { heap[n] = ex; SiftUp(heap, n++); }
            else          { heap[0] = ex; SiftDown(heap, n); }
        }

        if (heap is null) return [];
        Array.Sort(heap, 0, n, NewestFirst.Instance);
        if (n == size) return heap;
        return heap.AsSpan(0, n).ToArray();

        static void SiftUp(ExemplarSample[] h, int i)
        {
            while (i > 0)
            {
                int parent = (i - 1) >> 1;
                if (h[parent].TimestampUnixNano <= h[i].TimestampUnixNano) break;
                (h[parent], h[i]) = (h[i], h[parent]);
                i = parent;
            }
        }

        static void SiftDown(ExemplarSample[] h, int count)
        {
            int i = 0;
            while (true)
            {
                int l = 2 * i + 1, r = l + 1, least = i;
                if (l < count && h[l].TimestampUnixNano < h[least].TimestampUnixNano) least = l;
                if (r < count && h[r].TimestampUnixNano < h[least].TimestampUnixNano) least = r;
                if (least == i) return;
                (h[least], h[i]) = (h[i], h[least]);
                i = least;
            }
        }
    }

    /// <summary>Newest timestamp first — the order <see cref="GetExemplars"/> answers in. A singleton, so no delegate per call.</summary>
    private sealed class NewestFirst : IComparer<ExemplarSample>
    {
        public static readonly NewestFirst Instance = new();
        public int Compare(ExemplarSample? a, ExemplarSample? b) => b!.TimestampUnixNano.CompareTo(a!.TimestampUnixNano);
    }

    // ── IMetricQuery ──────────────────────────────────────────────────────────

    /// <summary>
    /// Every metric name this server can answer for, hot and cold, filtered by
    /// <paramref name="prefix"/> and sorted — the Explore page's first request.
    ///
    /// <para><b>The hot half comes from <c>_meta</c>, not from <c>_hot</c>.</b> Reading
    /// <c>_hot.Keys</c> on a <see cref="ConcurrentDictionary{TKey,TValue}"/> acquires EVERY lock
    /// in its table and materialises a list of every SERIES — at the sandbox's 38 741 series that
    /// is ~1.2 MB allocated and every ingest thread in the process blocked for the duration, per
    /// page load, to produce a few dozen distinct names. <c>_meta</c> is keyed by name, is
    /// maintained on the same ingest path, is seeded from the cold segments at startup and
    /// survives hot-tier drains, so it holds tens of entries where <c>_hot</c> holds tens of
    /// thousands — and is enumerated without taking a lock at all.</para>
    ///
    /// <para>The answer is the same set: every name in <c>_hot</c> got there through
    /// <c>ApplyToHotTier</c>, which registers it in <c>_meta</c> in the same call, and every name
    /// only in <c>_meta</c> is a name the cold segments also carry. The one difference is a
    /// window of a few instructions, on the very first point of a brand-new metric, between the
    /// series being added and its metadata — where a caller could once have seen a name whose
    /// catalog entry did not exist yet.</para>
    ///
    /// <para>The ordering is <c>Comparer&lt;string&gt;.Default</c>, as <c>OrderBy(n =&gt; n)</c>
    /// was — culture-sensitive, and deliberately unchanged: this is the list the UI renders.</para>
    /// </summary>
    public IEnumerable<string> GetMetricNames(string? prefix = null)
    {
        var names = new List<string>(_meta.Count + 16);
        var seen  = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (name, _) in _meta)
            if (Matches(name, prefix) && seen.Add(name)) names.Add(name);

        if (TryEnterColdRead())
        {
            try
            {
                for (int i = 0; i < _coldSegments.Count; i++)
                {
                    string name = _coldSegments[i].MetricName;
                    if (Matches(name, prefix) && seen.Add(name)) names.Add(name);
                }
            }
            finally { _coldLock.ExitReadLock(); }
        }

        names.Sort();
        return names;

        static bool Matches(string name, string? prefix) =>
            prefix is null || name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public IAsyncEnumerable<MetricSeries> QueryAsync(
        string             metricName,
        DateTimeOffset?    from         = null,
        DateTimeOffset?    to           = null,
        TimeSpan?          step         = null,
        IReadOnlyDictionary<string, string>? labelMatchers = null,
        CancellationToken  ct           = default) =>
        QueryAsync(metricName, from, to, step, labelMatchers, MetricPointFields.All, ct);

    /// <summary>
    /// The query, for a caller that reads only <paramref name="fields"/>. With
    /// <see cref="MetricPointFields.NoBuckets"/> the COLD read builds no bucket arrays (the hot
    /// tier's points carry references to arrays that exist anyway, and are left as they are) —
    /// every other field, series and point is the same answer.
    /// </summary>
    public async IAsyncEnumerable<MetricSeries> QueryAsync(
        string             metricName,
        DateTimeOffset?    from,
        DateTimeOffset?    to,
        TimeSpan?          step,
        IReadOnlyDictionary<string, string>? labelMatchers,
        MetricPointFields  fields,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        long fromNano = from.HasValue ? from.Value.ToUnixTimeMilliseconds() * 1_000_000L : long.MinValue;
        long toNano   = to.HasValue   ? to.Value.ToUnixTimeMilliseconds()   * 1_000_000L : long.MaxValue;

        // Hot tier — this metric's series only; see _hotByName. Matched case-insensitively, as the
        // scan over every series of every metric was.
        // A stepped answer comes OLDEST FRAGMENT FIRST, so that of two counter points of one bucket the later
        // fragment's is the newer: cold files by their newest point, then memory. Memory is still READ first, so
        // a flush in between cannot take points out of both reads. An answer without a step is as it was.
        List<MetricSeries>? hot = null;
        _hotByName.TryGetValue(metricName, out var byName);
        foreach (var (key, series) in byName ?? EmptyHotIndex)
        {
            if (!MatchesLabels(key.Labels, labelMatchers)) continue;
            ct.ThrowIfCancellationRequested();

            var points = series.GetPoints(fromNano, toNano);
            if (points.Count == 0) continue;

            var fragment = new MetricSeries
            {
                Name         = key.Name,
                Kind         = key.Kind,
                Unit         = key.Unit,
                Labels       = key.Labels,
                BucketBounds = series.Bounds,
                Points       = step.HasValue ? Downsample(points, step.Value, key.Kind) : points,
            };
            if (step.HasValue) (hot ??= []).Add(fragment);
            else               yield return fragment;
        }

        // Cold tier. A closed tier answers empty rather than throwing out of the middle of a
        // response: this enumerator is driven by Kestrel, which serves for a while after the
        // engine's hosted service has stopped.
        List<MetricSegmentInfo> coldCandidates = [];
        if (TryEnterColdRead())
        {
            try
            {
                // A loop, not Where().ToList(): the same segments in the same order (the order the
                // fragments come back in, which the aggregator's merge tie-break depends on),
                // without a closure and an iterator per query.
                for (int i = 0; i < _coldSegments.Count; i++)
                {
                    var s = _coldSegments[i];
                    if (s.MetricName.Equals(metricName, StringComparison.OrdinalIgnoreCase)
                        && s.MaxNano >= fromNano && s.MinNano <= toNano)
                        coldCandidates.Add(s);
                }
            }
            finally { _coldLock.ExitReadLock(); }
        }

        if (step.HasValue)
            coldCandidates.Sort(static (a, b) => a.MaxNano != b.MaxNano ? a.MaxNano.CompareTo(b.MaxNano) : a.MinNano.CompareTo(b.MinNano));
        foreach (var seg in coldCandidates)
        {
            ct.ThrowIfCancellationRequested();
            await foreach (var series in MetricReader.ReadAsync(seg.FilePath, metricName, fromNano, toNano, labelMatchers,
                                                                buckets: fields != MetricPointFields.NoBuckets, ct))
            {
                // The reader's series is already this query's answer — its points are the ones in
                // range, in a list nothing else holds — so without a step it is handed on as is.
                if (!step.HasValue) { yield return series; continue; }
                yield return new MetricSeries
                {
                    Name         = series.Name,
                    Kind         = series.Kind,
                    Unit         = series.Unit,
                    Labels       = series.Labels,
                    BucketBounds = series.BucketBounds,
                    Points       = Downsample(series.Points, step.Value, series.Kind),
                };
            }
        }

        if (hot is not null)
            foreach (var series in hot) yield return series;
    }

    public async IAsyncEnumerable<MetricSeries> GetLatestAsync(
        string            metricName,
        IReadOnlyDictionary<string, string>? labelMatchers = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        // This metric's series only — see _hotByName. Matched case-insensitively, as the scan was.
        if (!_hotByName.TryGetValue(metricName, out var byName)) yield break;
        foreach (var (key, series) in byName)
        {
            if (!MatchesLabels(key.Labels, labelMatchers)) continue;
            ct.ThrowIfCancellationRequested();

            var latest = series.GetLatest();
            if (latest is null) continue;

            yield return new MetricSeries
            {
                Name         = key.Name,
                Kind         = key.Kind,
                Unit         = key.Unit,
                Labels       = key.Labels,
                BucketBounds = series.Bounds,
                Points       = [latest.Value],
            };
        }
        await Task.CompletedTask; // satisfy async iterator requirement
    }

    // ── Flush ─────────────────────────────────────────────────────────────────

    private async Task FlushLoopAsync()
    {
        var ct = _cts.Token;

        // Test seam (#95): hold the cold scan, so a test can see this engine Loading. Null in production.
        if (HoldColdLoadForTest.Value is { } hold)
        {
            try { await hold.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* disposed while held: load and go on to the final flush */ }
        }

        // Background init (see ctor comment): discover cold segments + seed catalog.
        try { LoadColdSegments(); }
        catch (Exception ex)
        {
            // Before the load completes, so the store goes from Loading straight to Degraded (#94).
            Volatile.Write(ref _coldScanShort, 1);
            // Guarded: a scan that fails, with a line that throws, ended this method before its while —
            // no periodic flush and no final flush for the life of the process (#137).
            try { LogColdScanFailed(_logger, ex, _dataDir); }
            catch (Exception) { /* the line is lost; the flush loop below is not */ }
        }
        finally { _coldLoaded.TrySetResult(); }   // a failed scan must not leave waiters hanging

        while (!ct.IsCancellationRequested)
        {
            try
            {
                try { await Task.Delay(_flushCheckInterval, _time, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }

                // A tick that throws must cost one tick. Bare, this await made any escaping
                // exception terminal: the loop ended, so no periodic flush ran again for the life
                // of the process, the final flush below never ran either, and — because
                // DisposeAsync only catches OperationCanceledException off this task — the fault
                // came back out of shutdown and skipped the ingest fence and the log's close. The
                // hot tier and the log then grew without bound and nothing said why. The flush
                // logs its own failures; this is only here so that the loop outlives them.
                try
                {
                    _beforePeriodicFlushForTest?.Invoke();
                    await FlushIfDueAsync();
                }
                catch (Exception ex)
                {
                    try { _logger.LogError(ex, "Periodic metric flush failed; the loop continues"); }
                    catch (Exception) { /* the line is lost; the loop is not */ }
                }

                // The label pool's reset bridge ends on its interval even when churn has stopped and no
                // new label arrives to end it (see MetricLabelInterner.EndBridgeIfDue): a volatile read
                // per tick while there is no bridge.
                MetricLabelInterner.Shared.EndBridgeIfDue();
            }
            catch (Exception ex)
            {
                // A FAILURE OUTSIDE THE FLUSH — the error line above running out of memory, a delay
                // that could not be set up — used to end the loop all the same (#137; the log engine's
                // e6fe109). Said, if the logger can; one blocked second, which allocates nothing; and
                // the loop goes on — the shutdown flag is read at the top.
                try { _logger.LogError(ex, "The metric flush loop failed outside a flush; it goes on"); }
                catch (Exception) { /* the line is lost; the loop is not */ }
                Thread.Sleep(1000);
            }
        }
        // Final flush on shutdown — unconditional, so a clean stop leaves nothing to replay.
        try { await FlushHotTierAsync(); }
        catch (Exception ex) { _logger.LogError(ex, "Final metric flush failed during shutdown"); }
    }

    /// <summary>
    /// Flushes only when the hot tier has earned its files: enough points to be worth one
    /// <c>.mts</c> per metric name, or old enough that it should become rollup- and
    /// retention-eligible regardless. Points below both bars stay in memory, durable through
    /// the WAL and fully queryable — every read path consults the hot tier.
    ///
    /// <para><b>THE STALE SWEEP RUNS ON THE TICK, NOT ONLY ON A FLUSH THAT CARRIES POINTS.</b>
    /// It used to ride along with the drain and nowhere else, so the one tier that could never
    /// shed a series was the one with nothing left to report: the early return below, and the
    /// <c>snapshot.Count == 0</c> return inside <see cref="FlushHotTierAsync"/>, both stand
    /// BEFORE the sweep. A deployment whose 30 000 series stop arriving — an exporter removed, a
    /// fleet scaled to zero, a label that stopped being emitted — then keeps every
    /// <c>HotSeries</c>, <c>SeriesKey</c>, <c>LabelSet</c> and dictionary node for the life of
    /// the process, because a tier with no points never flushes again. Nothing but
    /// <see cref="Shed"/> under RAM pressure could take them back, and pressure is exactly the
    /// state this is supposed to keep the process out of.</para>
    ///
    /// <para>The cost of running it on every tick instead is one pass over <c>_hot</c> under the
    /// write lock — the same pass the drain was already making — and it is only ever paid when
    /// there is nothing else for the tick to do.</para>
    /// </summary>
    private async Task FlushIfDueAsync()
    {
        int points = Volatile.Read(ref _hotPointCount);
        if (points == 0) { SweepStaleSeriesIfIdle(); return; }

        bool due = Volatile.Read(ref _hotPointBytes) >= _minFlushBytes
                || (_hotSince is { } since && _time.GetUtcNow().UtcDateTime - since >= _maxHotAge);
        if (due) await FlushHotTierAsync().ConfigureAwait(false);
    }

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Ameto.Core.OwnerTaskMethodBuilder))]
    private async Task FlushHotTierAsync()
    {
        // Cheap pre-check, deliberately OUTSIDE the gate: an empty tier has nothing to flush,
        // and a periodic tick that queued behind a running flush just to discover that would
        // turn every tick during a long write into a wait. _hot keeps its keys after a drain,
        // so the point count — not _hot.IsEmpty — is what "nothing to flush" means here.
        if (_hot.IsEmpty || Volatile.Read(ref _hotPointCount) == 0) return;

        // Boxed before it waits for the gate (round-5 review L-16). A flush that found the gate held
        // awaited it, and that await was its first real suspension: a box that could not be allocated
        // there threw with the wait still queued, and the next release granted the gate to it — to
        // nobody. No metric flush ran again, every later one waiting on the gate for ever, and the hot
        // tier and the log grew until a restart. A failure here owns nothing.
        await Task.Yield();

        // One flush at a time, from the snapshot through to the commit.
        //
        // The threshold CAS gates threshold flushes against each other and nothing else, so a
        // PERIODIC flush could take its snapshot, write its (small) files and commit while a
        // threshold flush was still writing its own. The log's watermark is a single u64 and a
        // commit frees everything at or below it, so the later commit reclaimed the earlier
        // flush's records mid-write: from that instant until its last .mts closed, its points
        // were in no file and no log, and if the write then failed they were restored to the
        // tier in memory only. Nothing logged it.
        //
        // Serialising here makes the watermark a prefix boundary BY CONSTRUCTION — at most one
        // generation is ever between Begin and Commit — instead of by an assumption spread
        // across two classes. It also makes the failure path correct rather than accidentally
        // correct: the next flush's drain now provably happens after the restore below, so its
        // snapshot carries the restored points and its commit legitimately covers the
        // abandoned generation.
        //
        // What this does NOT give up is the thing moving the write off the lock bought: the
        // gate is not _snapshotLock, so ingest is still never blocked on disk. What it gives
        // up is flush-versus-flush parallelism, of which there are only ever two candidates —
        // one periodic and one threshold. A SemaphoreSlim rather than System.Threading.Lock
        // because C# forbids await inside a lock body; there is no true suspension point in
        // here (MetricWriter.Write is synchronous), so a holder always runs to completion.
        // Acquire order is gate → _snapshotLock → _coldLock → the log's own lock, and nothing
        // takes the gate while holding any of them.
        // Materialised rather than awaited inline so that "this flush had to queue" is a fact the
        // engine can hand to a test, instead of something a test infers from a stopwatch. An
        // uncontended wait returns the cached completed task, so this costs nothing a plain await
        // did not already cost.
        var gate = _flushGate.WaitAsync();
        if (!gate.IsCompleted) OnFlushGateBlockedForTest?.Invoke();
        await gate.ConfigureAwait(false);
        try
        {
            // The pre-check above describes the tier BEFORE the wait, and the wait is exactly
            // where it goes stale: whoever held the gate was draining the tier, so a tick that
            // queued behind a threshold flush wakes over an empty one by construction, not by
            // chance. Without this it went on to open a generation, bump the counter, write the
            // new value into the mapped header, drain nothing and abandon — correct, but "there
            // was nothing to write" is a normal outcome of crossing a flush, not the rare race
            // the branch below reads as. Repeated per tick for as long as a large flush runs.
            if (Volatile.Read(ref _hotPointCount) == 0) return;

            // Snapshot and clear hot tier. Bounds must travel with the snapshot —
            // without them cold histogram files have no bucket bounds and quantile /
            // heatmap queries over anything older than the hot tier return nothing.
            //
            // The drain, the counter reset and the log's generation bump are one atomic step
            // against ingest: a point that arrives while this runs must land wholly on one
            // side, either inside the snapshot or stamped with the next generation. Writing
            // the files happens after the lock is released, so ingest is never blocked on disk.
            var snapshot = new List<(SeriesKey Key, HotSeries Series)>();
            ulong flushedGeneration = 0;
            bool  generationOpened  = false;
            try
            {
                _snapshotLock.EnterWriteLock();
                try
                {
                    // Opened BEFORE the drain. Order inside the lock is irrelevant to atomicity —
                    // ingest is excluded for all of it — but it decides what a tripwire costs: the
                    // log throws here if a flush is somehow still open, and throwing before the
                    // drain leaves the tier untouched instead of stranding a snapshot nobody holds.
                    flushedGeneration = _wal.BeginFlush();
                    generationOpened  = true;

                    // Test seam standing INSIDE the write lock, between the open generation and
                    // the drain — the one stretch of this method no catch used to reach, and the
                    // one nothing else can throw from on demand: what throws there in production
                    // is the drain's own allocation (a fresh List per series, at up to 500 000
                    // points), so an OutOfMemoryException, which a test cannot ask for. Without
                    // it the finally below would be held up by its comment alone.
                    OnGenerationOpenedForTest?.Invoke();

                    // The stale sweep rides along with the drain: one pass over _hot, and the
                    // eviction happens where it is provably safe — see SweepStaleSeriesLocked.
                    long staleBefore = _time.GetUtcNow().UtcTicks - _staleSeriesAge.Ticks;
                    List<SeriesKey>? stale = null;

                    foreach (var (k, v) in _hot)
                    {
                        // FromDrain, not the list constructor: the order is the series' own answer,
                        // so nothing walks the points a second time under this lock.
                        var points = v.Drain(out bool outOfOrder);
                        if (points.Count > 0)
                            snapshot.Add((k, HotSeries.FromDrain(points, v.Bounds, outOfOrder)));
                        else if (v.LastAppendUtcTicks < staleBefore)
                            (stale ??= []).Add(k);
                    }

                    if (snapshot.Count == 0)
                    {
                        // Nothing to write, so nothing to commit — hand the generation back rather
                        // than leaving it open. The empty generation is covered by the next commit.
                        //
                        // Genuinely rare now, which it was not before the re-check above the lock:
                        // the counter is raised under the read lock after the point is appended, so
                        // a non-zero count seen from inside the WRITE lock means some series holds
                        // points. Kept because the two are separate pieces of state and this costs
                        // one comparison.
                        //
                        // The sweep happens FIRST: the scan above has already named the candidates
                        // and this return is the other door out of the drain, so leaving through it
                        // without evicting is how an idle tier kept its series for ever.
                        if (stale is not null) SweepStaleSeriesLocked(stale, _staleSeriesAge);
                        _wal.AbandonFlush(flushedGeneration);
                        return;
                    }

                    System.Threading.Interlocked.Exchange(ref _hotPointCount, 0);
                    System.Threading.Interlocked.Exchange(ref _hotPointBytes, 0);
                    _hotSince = null;

                    // AFTER the counters are zeroed, as the drain itself is: a series evicted
                    // here holds nothing that either of them still counts.
                    if (stale is not null) SweepStaleSeriesLocked(stale, _staleSeriesAge);
                }
                finally { _snapshotLock.ExitWriteLock(); }

                List<MetricSegmentInfo> infos;

                // A SERIES NO FILE CAN HOLD IS LEFT OUT, NOT ALLOWED TO HOLD THE FLUSH BACK (#126 review
                // NEW-0). One histogram point of more than 7.4 million buckets is larger than any block a
                // reader opens; the writer threw on it, the catch below put every point back, and the
                // next flush threw on the same point — no metric was written again until a restart's
                // replay cut the point down to the log's 65 535 buckets, while the tier grew at the
                // ingest rate. The writer now leaves such a series out and names it here; the rest of
                // the snapshot is written and committed, and the Error below says what was lost.
                var unwritable = new List<UnwritableSeries>(0);
                try
                {
                    // Test seam, INSIDE the try on purpose: it stands where the file write does, so
                    // holding in it holds the flush in the window the loss lived in, and throwing
                    // from it is a failed write — restore, abandon, no commit. Outside the try a
                    // throw would skip both and wedge the log. Null in production: one delegate
                    // read per flush, not per point.
                    OnSnapshotTakenForTest?.Invoke();

                    // The write and NOTHING ELSE. What follows it — publishing the files to the
                    // cold list, committing, logging — happens on the far side of the durability
                    // boundary, and treating a failure there as a failed write is how every point
                    // of the snapshot ended up in a complete .mts file AND back in the hot tier AND
                    // in a generation deliberately left replayable: served twice, replayed twice,
                    // every counter and sum over the window doubled. No crash needed.
                    infos = MetricWriter.Write(_dataDir, snapshot, afterFileWritten: OnFileWrittenForTest,
                                               unwritable: unwritable);
                }
                catch (Exception ex)
                {
                    // The points were drained out of _hot before the write, so a failure here used
                    // to lose them outright. Put them back: the log still holds them, but only a
                    // restart would have brought them back, and a transient disk error is not a
                    // restart. Sound only because the writer is all-or-nothing about what it
                    // leaves on disk — it deletes the files it had already written before it
                    // rethrows — so "the write failed" really does mean no file carries these
                    // points and putting every one of them back cannot duplicate anything.
                    int  restored      = 0;
                    long restoredBytes = 0;
                    _snapshotLock.EnterWriteLock();
                    try
                    {
                        long nowTicks = _time.GetUtcNow().UtcTicks;
                        foreach (var (key, snap) in snapshot)
                        {
                            // The snapshot's list is the one Drain handed over, and `live`'s is the
                            // fresh one it left behind — two different lists, which is what makes
                            // appending into one while reading the other sound. GetOrAdd rather
                            // than a lookup because the stale sweep above may have evicted the key.
                            var live = _hot.GetOrAdd(key, static k => new HotSeries(k.Labels));
                            if (!live.Indexed) IndexSeries(in key, live);
                            foreach (var p in snap.GetPoints(long.MinValue, long.MaxValue))
                            {
                                live.Append(p, snap.Bounds, nowTicks);
                                restoredBytes += EstimatedPointBytes(in p);
                                restored++;
                            }
                        }
                        System.Threading.Interlocked.Add(ref _hotPointCount, restored);
                        System.Threading.Interlocked.Add(ref _hotPointBytes, restoredBytes);
                        if (restored > 0) _hotSince ??= _time.GetUtcNow().UtcDateTime;

                        // Inside the same lock as the restore, and that matters: the generation is
                        // given back only once the points it covers are visible again, so the next
                        // flush cannot drain between the two and miss them. The restored points are
                        // NOT re-logged — deliberately, since the usual cause is a full disk and the
                        // log grows by doubling — so this generation's records are what keeps them
                        // durable until a later flush snapshots them and commits above it.
                        _wal.AbandonFlush(flushedGeneration);
                        generationOpened = false;
                    }
                    finally { _snapshotLock.ExitWriteLock(); }

                    _logger.LogError(ex,
                        "Failed to flush metric hot tier — {Count} point(s) kept in memory for the next attempt",
                        restored);
                    return;
                }

                // ── Past the durability boundary ─────────────────────────────────────────
                // Every .mts file is complete at its final path. The points are durable in
                // files from here, so nothing below may put them back into the tier, and the
                // steps run in descending order of what they cost to skip: the commit is the
                // only one whose omission is a correctness fault (the log would replay points
                // that are already in a file), publishing costs visibility until the next
                // start's LoadColdSegments finds the files anyway, and the log line costs
                // nothing. One catch over all three, because a flush reports failure by
                // logging it, not by throwing at whoever scheduled it.
                try
                {
                    var commit = _wal.CommitFlush(flushedGeneration);
                    generationOpened = false;

                    // The commit could not move the watermark, so the sentence above stops
                    // being true for this flush alone: the log still holds this generation,
                    // intact and uncompacted, and the files just written are a SECOND copy of
                    // points it will replay at the next start. Nothing below may publish them
                    // and this one must take them back — a duplicate needs two copies, and
                    // this is the last moment anything knows which of the two is the spare.
                    if (commit == MetricWalCommit.Refused)
                    {
                        UnwriteRefusedFlush(infos, flushedGeneration);
                        return;
                    }

                    // A closed tier cannot be published to. The files are complete and durable
                    // where they are; the next start's LoadColdSegments finds them, which is the
                    // same cost the catch below already accepts.
                    if (TryEnterColdWrite())
                    {
                        try { _coldSegments.AddRange(infos); }
                        finally { _coldLock.ExitWriteLock(); }
                    }

                    // After the commit: the generation that held these points is gone, so they are.
                    foreach (var dropped in unwritable)
                        LogUnwritableSeriesDropped(_logger, dropped.Key.Name, dropped.Key.Labels.ToString(),
                                                   dropped.Points, dropped.Why, MetricReader.MaxBlockBytes);

                    _logger.LogDebug("Flushed {SeriesCount} metric series to {FileCount} .mts files",
                        snapshot.Count, infos.Count);
                }
                catch (Exception ex)
                {
                    // A throw out of CommitFlush cannot mean "not committed" — the log throws
                    // only from past its watermark store, and refuses by returning — so these
                    // files ARE the durable copy and the branch above must not be reached from
                    // here. Keeping them, unpublished, costs visibility until the next start's
                    // LoadColdSegments picks them up off the disk.
                    _logger.LogError(ex,
                        "Metric flush wrote {FileCount} .mts file(s) but failed afterwards; the points are " +
                        "durable in those files and are NOT returned to the hot tier", infos.Count);
                }
            }
            finally
            {
                // The generation does not outlive the flush that opened it, whatever happens in
                // between — including the drain above, which allocates a copy of every series
                // and sat outside every handler. A leaked open flush is not one lost snapshot:
                // BeginFlush refuses every later flush, so the tier never drains again and the
                // log grows by doubling until it cannot. AbandonFlush only releases a generation
                // that is still the open one, so the committed and abandoned paths no-op here.
                if (generationOpened) _wal.AbandonFlush(flushedGeneration);
            }
        }
        finally { _flushGate.Release(); }
    }

    // ── Stale-series sweep ────────────────────────────────────────────────────

    /// <summary>
    /// How long a series may hold no points before the tier stops naming it. Twice
    /// <c>MetricsOptions.MaxHotAge</c>, so a series is only evicted well after the flush that would
    /// have carried its points: a series still reporting at any cadence the tier is built for
    /// is never a candidate, and one that comes back is re-created for free — its cold data is
    /// untouched, and <c>_meta</c> (which the catalog and the names list are fed from) never
    /// forgets it at all.
    /// </summary>
    private readonly TimeSpan _staleSeriesAge;

    /// <summary>
    /// Drops the named series from the hot tier. <b>Call only under <c>_snapshotLock</c>'s WRITE
    /// lock</b>: ingest holds that lock shared across a whole batch and does
    /// <c>_hot.GetOrAdd</c> then <c>Append</c> as two steps, so evicting between them would file
    /// a point into an object no query can reach — the point acknowledged, durable in the log,
    /// and invisible until the next restart replays it.
    ///
    /// <para>The pair-wise <c>TryRemove</c> is a compare-and-remove: it takes the key out only
    /// while it still maps to the very object that was found empty, so a series re-created
    /// between the scan and the removal survives. Under the write lock nothing can do that; the
    /// overload is here because <see cref="Shed"/> holds the same lock on a try-basis and the
    /// cost of being right anyway is one reference comparison per evicted series.</para>
    /// </summary>
    private int SweepStaleSeriesLocked(List<SeriesKey> stale, TimeSpan idleFor)
    {
        int evicted = 0;
        foreach (var key in stale)
            if (_hot.TryGetValue(key, out var series) && TryEvictLocked(key, series)) evicted++;

        ReportSweep(evicted, idleFor);
        return evicted;
    }

    /// <summary>
    /// The same eviction, over a tier NOBODY has just drained: it finds its own candidates. This
    /// is the form the flush-check tick and <see cref="Shed"/> need, because neither has a drain's
    /// list to ride along with.
    ///
    /// <para>Removing from a <see cref="System.Collections.Concurrent.ConcurrentDictionary{TKey,TValue}"/>
    /// while enumerating it is defined — the enumerator is a moment-in-time walk, not a snapshot —
    /// so the candidate list the drain has to build (it is scanning for something else at the same
    /// time) is not needed here. What it costs is ONE object: a concurrent dictionary's
    /// <c>GetEnumerator</c> returns the interface and not a struct, so <c>foreach</c> allocates
    /// that enumerator however few series it then walks. Nothing per series and nothing per
    /// eviction, which is the part that scales; a sweep is a per-minute tick, not a per-point
    /// path, and one enumerator is cheaper than the list it replaces.</para>
    ///
    /// <para><b>Call only under <c>_snapshotLock</c>'s WRITE lock</b>, for the reason
    /// <see cref="SweepStaleSeriesLocked(List{SeriesKey}, TimeSpan)"/> gives.</para>
    /// </summary>
    private int SweepIdleSeriesLocked(long idleBeforeTicks, TimeSpan idleFor)
    {
        int evicted = 0;
        foreach (var (key, series) in _hot)
            if (series.LastAppendUtcTicks < idleBeforeTicks && TryEvictLocked(key, series)) evicted++;

        ReportSweep(evicted, idleFor);
        return evicted;
    }

    /// <summary>
    /// Takes the key out only while it still maps to the very object that was found empty, and
    /// only while it IS empty — see the class remarks above for why both halves matter.
    /// </summary>
    private bool TryEvictLocked(SeriesKey key, HotSeries series)
    {
        if (series.PointCount != 0 || !_hot.TryRemove(new KeyValuePair<SeriesKey, HotSeries>(key, series)))
            return false;

        // The same compare-and-remove on the name index: the instance just evicted, and only it.
        if (_hotByName.TryGetValue(key.Name, out var byName))
            byName.TryRemove(new KeyValuePair<SeriesKey, HotSeries>(key, series));
        return true;
    }

    /// <summary>
    /// What a sweep says about itself, AT THE PRICE OF WHAT IT SAYS WHEN NOBODY IS LISTENING.
    ///
    /// <para>This ran <c>_logger.LogDebug(…, evicted, idleFor.TotalHours, _hot.Count)</c>, which
    /// binds to <c>LoggerExtensions.LogDebug(ILogger, string, params object?[])</c>: the
    /// <c>object[3]</c> and the three boxes — an <c>int</c>, a <c>double</c>, an <c>int</c> —
    /// are built at the CALL SITE, before <c>IsEnabled</c> is ever consulted, and Debug is off
    /// in every deployment this round exists for. Worse than the 112 bytes was the third
    /// argument: <see cref="System.Collections.Concurrent.ConcurrentDictionary{TKey,TValue}.Count"/>
    /// acquires EVERY lock in the table to answer, and it was being asked from inside
    /// <c>_snapshotLock</c>'s write lock — the lock that excludes all ingest — to fill a hole in
    /// a string nobody would read.</para>
    ///
    /// <para><see cref="LoggerMessage.Define{T1,T2}"/> asks <c>IsEnabled</c> first and formats
    /// nothing when the answer is no: 0 bytes, one virtual call. The count of still-named series
    /// is gone rather than moved outside the lock — <c>StaleSeriesEvicted</c> and the sweep's own
    /// figure are what an operator can act on, and the tier's size is <c>/api/diagnostics</c>'
    /// question, asked where no lock is held.</para>
    /// </summary>
    private static readonly Action<ILogger, int, double, Exception?> _staleSeriesSwept =
        LoggerMessage.Define<int, double>(
            Microsoft.Extensions.Logging.LogLevel.Debug,
            new Microsoft.Extensions.Logging.EventId(1, "MetricStaleSeriesSwept"),
            "Hot metric tier dropped {Count} series idle for over {Hours} h");

    private void ReportSweep(int evicted, TimeSpan idleFor)
    {
        if (evicted == 0) return;
        Interlocked.Add(ref _staleSeriesEvicted, evicted);
        _staleSeriesSwept(_logger, evicted, idleFor.TotalHours, null);
    }

    /// <summary>
    /// The flush-check tick's sweep, for a tier that has no points to flush — see
    /// <see cref="FlushIfDueAsync"/> for why the drain's own sweep is not enough.
    ///
    /// <para>Try-enter, not enter: this runs on the flush loop, which must not park behind an
    /// ingest batch holding the snapshot lock shared, and a sweep that is skipped costs nothing —
    /// the next tick makes the same pass, and a series one tick staler is still stale.</para>
    /// </summary>
    private int SweepStaleSeriesIfIdle()
    {
        if (Volatile.Read(ref _disposed) != 0 || _hot.IsEmpty) return 0;

        long idleBefore = _time.GetUtcNow().UtcTicks - _staleSeriesAge.Ticks;
        if (!_snapshotLock.TryEnterWriteLock(0)) return 0;
        try { return SweepIdleSeriesLocked(idleBefore, _staleSeriesAge); }
        finally { _snapshotLock.ExitWriteLock(); }
    }

    // ── IMemoryShedder ────────────────────────────────────────────────────────

    /// <summary>
    /// What a flush plus a sweep would hand back: the points in the tier, plus the series
    /// <see cref="Shed"/> IS ALLOWED TO TAKE. All of it managed, hence
    /// <see cref="ShedableNativeBytes"/> = 0 — the pressure loop already counts the managed heap
    /// through <c>GC.GetGCMemoryInfo</c>, and reporting these bytes there as well would count
    /// them twice.
    /// </summary>
    ///
    /// <remarks>
    /// <para>The second term was <c>_hot.Count * EmptySeriesBytes</c> — the WHOLE table — and
    /// that stopped being true when <c>Shed</c> learned that idle is not "holds no points right
    /// now": it evicts only what has said nothing for a <c>MaxHotAge</c>, so on the tier a busy
    /// deployment actually runs — thirty thousand series, every one of them reporting, every one
    /// of them empty between flushes — this advertised 11 MB that a shed would not release one
    /// byte of. The figure is what <c>MemoryShedRegistry.ShedableBytes</c> sums for the pressure
    /// loop's "is it worth asking anybody" gate, so over-reporting there is a decision to shed
    /// taken on memory that is not coming back.</para>
    ///
    /// <para><b>An upper bound, and honestly one.</b> It counts the series past the bar without
    /// asking whether each is empty, because <see cref="TryEvictLocked"/> also requires that and
    /// a series holding points is evicted only after the flush this same <c>Shed</c> schedules —
    /// so the bytes are real, one tick later. It cannot be a lower bound and be cheap.</para>
    ///
    /// <para>The walk is the price: <c>Count</c> takes every lock in the table to answer, this
    /// takes none and reads every entry instead, and the pressure loop asks about once a tick.
    /// The empty tier — the one the loop asks about most, and the one <c>Count</c> was no
    /// cheaper for — is answered without walking at all.</para>
    /// </remarks>
    public long ShedableBytes => Volatile.Read(ref _hotPointBytes) + (long)IdleSeriesCount() * EmptySeriesBytes;

    /// <summary>
    /// The series a <see cref="Shed"/> right now would be allowed to evict: those whose last
    /// append is further back than <see cref="_maxHotAge"/>, which is the bar <c>Shed</c> itself
    /// computes. Lock-free, and it must stay that way — <see cref="ShedableBytes"/> is read from
    /// the RAM pressure loop, which may not park behind an ingest batch.
    /// </summary>
    private int IdleSeriesCount()
    {
        if (_hot.IsEmpty) return 0;

        long idleBefore = _time.GetUtcNow().UtcTicks - _maxHotAge.Ticks;
        int  idle       = 0;
        foreach (var (_, series) in _hot)
            if (series.LastAppendUtcTicks < idleBefore) idle++;
        return idle;
    }

    /// <inheritdoc/>
    public long ShedableNativeBytes => 0;

    /// <summary>
    /// A series with no points still costs a <c>HotSeries</c>, its lock, its list, its
    /// <c>SeriesKey</c> + <c>LabelSet</c> + pair array and a concurrent-dictionary node.
    /// Structural, and deliberately not the 12 565 B the reconnaissance measured per series —
    /// that figure WAS the retained point array, which no longer survives a drain.
    /// </summary>
    private const int EmptySeriesBytes = 384;

    /// <summary>
    /// Lets go of what can be let go of without waiting for anybody: the empty series go now,
    /// and the live points leave through a flush, which is the only thing that may move them.
    ///
    /// <para>Try-enter and not enter: <see cref="IMemoryShedder.Shed"/> is called from the RAM
    /// pressure loop and must never park behind a caller of its own, and an ingest batch holds
    /// the snapshot lock shared for a whole OTLP request. Losing the race costs nothing — the
    /// flush this schedules sweeps on its own way through.</para>
    ///
    /// <para><b>IDLE IS NOT "HOLDS NO POINTS RIGHT NOW".</b> It used to be, and the state every
    /// tier is in for most of its life is the state immediately after a flush: the drain empties
    /// every series, so a pressure tick landing there evicted the ENTIRE hot table — a busy
    /// 30 000-series deployment reduced to nothing, every live series re-created on its next
    /// point and paying a full <c>RegisterMeta</c> walk to do it, while the log line said they
    /// had been "idle for over 2 h" and <c>released</c> counted bytes that came straight back.
    /// It also hid the leak it was meant to relieve: a table emptied wholesale reports a large
    /// <c>released</c> every time, so the pressure loop learns nothing from it.</para>
    ///
    /// <para>What pressure changes is the BAR, not the rule: <see cref="_staleSeriesAge"/> (twice
    /// <c>MaxHotAge</c>) comes down to <c>MaxHotAge</c>, so a series that reported within one
    /// hot-tier age — which is every series the tier is built for — is never a candidate, and
    /// one that has said nothing for longer leaves sooner than the ordinary sweep would have let
    /// it. Oldest-idle first falls out of that: a bar is a time, so the series furthest past it
    /// go on every tick until none is.</para>
    /// </summary>
    public long Shed()
    {
        if (Volatile.Read(ref _disposed) != 0) return 0;

        long released = 0;
        if (_snapshotLock.TryEnterWriteLock(0))
        {
            try
            {
                // The evicted COUNT, from the sweep that did the evicting — not a difference of
                // two _hot.Count readings, each of which takes every lock in the table to answer
                // a question the sweep already knew.
                long idleBefore = _time.GetUtcNow().UtcTicks - _maxHotAge.Ticks;
                released = (long)SweepIdleSeriesLocked(idleBefore, _maxHotAge) * EmptySeriesBytes;
            }
            finally { _snapshotLock.ExitWriteLock(); }
        }

        // The points themselves: only a flush moves them, and it must not run under this lock.
        if (Volatile.Read(ref _hotPointCount) > 0
            && System.Threading.Interlocked.CompareExchange(ref _thresholdFlushScheduled, 1, 0) == 0)
            _ = ScheduleThresholdFlush();

        return released;
    }

    /// <summary>
    /// Registers this engine with <see cref="MemoryShedRegistry"/> and returns it, for chaining
    /// from a DI factory. Explicit rather than automatic in the constructor: registration is a
    /// process-wide effect, and an engine built by a test has no business being swept because
    /// something else in the process reported pressure. Idempotent; undone by <see cref="DisposeAsync"/>.
    /// </summary>
    public MetricStorageEngine RegisterForMemoryPressure()
    {
        lock (_shedLock) _shedRegistration ??= MemoryShedRegistry.Register(this);
        return this;
    }

    /// <summary>
    /// Removes the files of a flush whose generation the log could not commit, so the points
    /// they hold are durable exactly ONCE — in the log, which still carries the generation's
    /// records below an unchanged watermark and replays them at the next start.
    ///
    /// <para>The alternative was doing nothing, which is what used to happen and what was
    /// argued to be unavoidable: leave the files and let the replay add the same points a
    /// second time. It is not unavoidable, because a duplicate needs two copies and this one
    /// is deletable — the reclaim never ran (it is on the far side of the watermark store the
    /// commit did not reach), so the log's copy is whole. Nor is it cheap to leave: metric
    /// points are summed, so a doubled counter is not a visible artefact but a wrong number,
    /// and it recurs at every start for as long as the log keeps those records. (No precedent
    /// is claimed for the delete: retention's <see cref="PruneAsync"/> also unlinks files, but
    /// an expired file's points are durable nowhere afterwards — expiry is the point — while
    /// here the log still carries every record the deleted files held.)</para>
    ///
    /// <para>What it costs is visibility until that start: the points have left the hot tier,
    /// their files are gone, and nothing reads the log except recovery. That is the right side
    /// to err on and the window is bounded by the fault itself — a log with no mapping refuses
    /// every append, so ingest is already failing loudly and this process is not long for the
    /// world. Said out loud in the log line, because an operator who sees a gap needs to know
    /// it closes on restart rather than staying a hole.</para>
    /// </summary>
    private void UnwriteRefusedFlush(List<MetricSegmentInfo> infos, ulong flushedGeneration)
    {
        int kept = 0;
        foreach (var info in infos)
        {
            try { File.Delete(info.FilePath); }
            catch (Exception ex)
            {
                kept++;
                _logger.LogError(ex,
                    "Could not remove {File}, whose points the metric log still holds under generation " +
                    "{Generation}; they will be replayed beside it and counted twice", info.FilePath, flushedGeneration);
            }
        }

        if (kept == 0)
            _logger.LogError(
                "Metric log refused to commit generation {Generation}: it is closed or has lost its mapping, " +
                "so the watermark did not move. The {FileCount} .mts file(s) this flush wrote have been " +
                "removed and their points stay durable in the log alone — they are replayed, and visible " +
                "again, at the next start", flushedGeneration, infos.Count);
        else
            _logger.LogError(
                "Metric log refused to commit generation {Generation} and {Kept} of {FileCount} .mts file(s) " +
                "could not be removed; the points those files hold are also in the log and will be counted " +
                "twice from the next start", flushedGeneration, kept, infos.Count);
    }

    // ── Rollup ────────────────────────────────────────────────────────────────

    private async Task RollupLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                try { await Task.Delay(_rollupInterval, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }

                try
                {
                    _beforeRollupForTest?.Invoke();
                    await PerformRollupAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }   // shutdown mid-pass is not an error
                catch (Exception ex)
                {
                    try { _logger.LogError(ex, "Metric rollup error"); }
                    catch (Exception) { /* the line is lost; the loop is not */ }
                }
                // Advance the round-robin so the next pass serves the next metrics.
                _rollupCursor += MaxMetricsPerPass;
            }
            catch (Exception ex)
            {
                // The error line above ran out of memory, or the delay could not be set up: the loop
                // used to end, and with it every rollup and compaction for the life of the process
                // (#137). Said, if the logger can; one blocked second; and it goes on — the shutdown
                // flag is read at the top.
                try { _logger.LogError(ex, "The metric rollup loop failed outside a pass; it goes on"); }
                catch (Exception) { /* the line is lost; the loop is not */ }
                Thread.Sleep(1000);
            }
        }
    }

    /// <summary>
    /// One rollup pass at a time: the loop and <see cref="PerformRollupForTest"/> are its callers, and
    /// what a pass remembers between passes — the back-offs and the merge records (#125) — has one owner.
    /// </summary>
    private readonly Lock _rollupPassLock = new();

    private Task PerformRollupAsync(CancellationToken ct)
    {
        lock (_rollupPassLock) PerformRollupPass(ct);
        return Task.CompletedTask;
    }

    /// <summary>
    /// One pass of compactions, merges and rollups. <paramref name="ct"/> — the engine's shutdown —
    /// is honoured between units of work (#126 review L2): between metrics, and before every turn at
    /// <see cref="BackgroundRewriteGate"/> a rewrite takes (each chunk, slice and planning walk). A
    /// rewrite stopped part-way takes back the outputs it wrote, its sources stay as they were, and
    /// a stop is neither an Error line nor a back-off. It used to run to the end of the pass —
    /// with #125's byte-bounded chunks, many more units — past a container's stop timeout, which
    /// killed the process mid-rewrite with outputs beside their sources.
    /// </summary>
    private void PerformRollupPass(CancellationToken ct)
    {
        // Compact raw files older than 10 min but not yet due for rollup, an hour of them at a time
        // (merges many small flush files into one without downsampling)
        var now           = RollupClockForTest?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        var compactCutoff = now.AddMinutes(-10).ToUnixTimeMilliseconds() * 1_000_000L;

        // Rollup raw files past the raw tier's age → 5-min buckets, and 5-min files past theirs → 1 h
        var rawCutoff     = RetentionMath.CutoffNano(now, _rawAge);
        var fiveMinCutoff = RetentionMath.CutoffNano(now, _fiveMinAge);

        List<MetricSegmentInfo> toCompact;
        List<MetricSegmentInfo> toMerge5m;
        List<MetricSegmentInfo> toMerge1h;
        List<MetricSegmentInfo> toRollup5m;
        List<MetricSegmentInfo> toRollup1h;
        var catalogPaths = new HashSet<string>(StringComparer.Ordinal);
        var catalogNames = new HashSet<string>(StringComparer.Ordinal);

        // A closed tier has no work: this pass would otherwise rewrite and unlink .mts files
        // after the engine has been torn down.
        if (!TryEnterColdRead()) return;
        try
        {
            foreach (var s in _coldSegments)
            {
                catalogPaths.Add(s.FilePath);
                catalogNames.Add(s.MetricName);
            }

            // A SAME-GRANULARITY MERGE TAKES ONLY FILES LYING WHOLLY INSIDE ITS TIER'S WINDOW (#125):
            // MinNano as well as MaxNano. Selected by MaxNano alone, a merged file was always the
            // freshest thing in the tier — its output keeps the OLDEST point of every input and the
            // NEWEST MaxNano — so it was merged again with every new arrival, never aged past the
            // tier boundary into the next rollup, and never expired: retention decides by MaxNano
            // too. The FiveMin tier carried its whole history forward that way, ~288 points a series
            // a day, until one 512-series chunk of a histogram no longer fit a 384 MB heap and every
            // pass ended in an OutOfMemoryException. The trace planner closes the same trap with a
            // 24-hour window on both ends (TraceStorageEngine.SelectCompactionBatch). A file that
            // reaches back past the window is left alone here: its MaxNano ages, and it is rolled up
            // (or expires) as a file of the tier below would be. The MaxNano bounds stay beside the
            // MinNano ones so a file whose header claims MaxNano < MinNano cannot land in two lists.
            // A source no rewrite can read is left out of all of them (#125 review F1): see
            // _rewriteQuarantine. The set is the pass's own; this is the pass.
            var rewritable = _rewriteQuarantine.Count == 0
                ? _coldSegments
                : _coldSegments.Where(s => !_rewriteQuarantine.Contains(s.FilePath)).ToList();

            toCompact  = rewritable
                .Where(s => s.Granularity == MetricGranularity.Raw
                         && s.MinNano >= rawCutoff
                         && s.MaxNano < compactCutoff
                         && s.MaxNano >= rawCutoff)
                .ToList();
            toRollup5m = rewritable
                .Where(s => s.Granularity == MetricGranularity.Raw && s.MaxNano < rawCutoff)
                .ToList();
            toRollup1h = rewritable
                .Where(s => s.Granularity == MetricGranularity.FiveMin && s.MaxNano < fiveMinCutoff)
                .ToList();
            // Same-granularity merges: each rollup pass emits one small file per
            // metric, so without merging the 5-min and 1-h tiers accumulate
            // hundreds of label-repeating files per metric over the retention
            // window. Also selects lone legacy-v2 files so old data migrates to v3.
            toMerge5m  = rewritable
                .Where(s => s.Granularity == MetricGranularity.FiveMin
                         && s.MinNano >= fiveMinCutoff
                         && s.MaxNano >= fiveMinCutoff)
                .ToList();
            toMerge1h  = rewritable
                .Where(s => s.Granularity == MetricGranularity.OneHour)
                .ToList();
        }
        finally { _coldLock.ExitReadLock(); }

        ForgetRewritesOf(catalogPaths, catalogNames);

        // Work budget: every stage below materialises a WHOLE metric (all series,
        // all points — histograms carry a bucket array per point) before writing
        // it back. Processing all metrics in one pass therefore scales with total
        // cardinality: on a 38k-series deployment it allocated ~180 MB/s for
        // minutes and drove the working set past 1 GB every 5 minutes. Take only a
        // few metrics per pass, rotating so every metric is served across passes.
        toCompact  = TakeMetricSlice(toCompact);
        toMerge5m  = TakeMetricSlice(toMerge5m);
        toMerge1h  = TakeMetricSlice(toMerge1h);
        toRollup5m = TakeMetricSlice(toRollup5m);
        toRollup1h = TakeMetricSlice(toRollup1h);

        // The source bytes this pass actually hands to a rewrite — counted by CompactSegments and
        // Rollup as they do — not the bytes it LISTED (#126 review L3): a listed file is often
        // left alone (not due, backing off, alone in its window, straddling one).
        _passRewrittenBytes = 0;

        // A tier that keeps more than a window is merged window by window, so a merge never rewrites the whole of
        // it; one no longer than a window is bounded by its own selection above and merged whole.
        MergeTier(toCompact, MetricGranularity.Raw, RewriteWork.RawCompaction, ct,
                  _rawAge > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : null, minFiles: 2);
        MergeTier(toMerge5m, MetricGranularity.FiveMin, RewriteWork.FiveMinMerge, ct,
                  _fiveMinAge > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : null);
        // A merged file expires whole (MaxNano vs the retention cutoff), so its
        // window is also its retention granularity — never let it exceed the TTL
        // itself, or a short retention would be violated several times over.
        var window1h = TimeSpan.FromTicks(Math.Min(TimeSpan.FromDays(7).Ticks,
            Interlocked.Read(ref _lastPruneTtlTicks)));
        MergeTier(toMerge1h, MetricGranularity.OneHour, RewriteWork.OneHourMerge, ct, maxSpan: window1h);
        if (toRollup5m.Count > 0)  Rollup(toRollup5m, MetricGranularity.FiveMin, TimeSpan.FromMinutes(5), RewriteWork.FiveMinRollup, ct);
        if (toRollup1h.Count > 0)  Rollup(toRollup1h, MetricGranularity.OneHour, TimeSpan.FromHours(1), RewriteWork.OneHourRollup, ct);
        if (ct.IsCancellationRequested) return;    // stopped: no collection for a pass cut short

        // Reclaim the pass's peak — but only when there WAS a peak. This used to run unconditionally:
        // a silent blocking compacting gen2 every 5 minutes around the clock, even for
        // a pass whose every work list was empty. A day's MEM telemetry showed exactly
        // that shape — the idle CPU sawing 0.2→5% on a drifting 5-minute period with
        // nothing in the log to explain it, 41 of 46 idle spikes unaccounted for.
        // The gate interval still applies when the floor is met (see AggressiveGcGate);
        // without coordination this call and StorageEngine's maintenance collect once
        // landed 8 s apart mid-load — the two longest pauses in a 7-minute GC trace.
        // The floor is met by what was REWRITTEN (#126 review L3). It used to be the bytes the
        // pass listed, and since #125 stopped re-merging a window's own outputs and carried files
        // every pass, most passes list a metric's 1-hour files and rewrite nothing: each still
        // stopped the world for 100–250 ms on the 5-minute cadence.
        // WHAT IS ASKED FOR is the log merge's background collection (ReleaseRollupMemory), not the
        // aggressive blocking compacting one this forced until #141's follow-up — see the method for
        // what that does and does not do.
        if (_passRewrittenBytes >= AggressiveGcGate.MaintenancePassBytesFloor)
        {
            OnMaintenanceCollectRequestedForTest?.Invoke(_passRewrittenBytes);
            ReleaseRollupMemory();
        }
    }

    /// <summary>The source bytes the running pass has handed to rewrites. Owned by the pass.</summary>
    private long _passRewrittenBytes;

    /// <summary>
    /// Hands back what a rollup pass just used — as a BACKGROUND gen2, the shape a log merge asks for
    /// (<c>StorageEngine.ReleaseMaintenanceMemory</c>, #141), not the aggressive blocking compacting one
    /// this forced after every pass that met the floor. That one stopped every thread, ingest and query
    /// included, for a full mark and compaction of the heap — 100–250 ms on the two-core stand — raised
    /// the memory-pressure signal that drains <c>ArrayPool.Shared</c>, undoing the pooling on the ingest
    /// and query hot paths, and decommitted everything it freed. Its reason was the pass's peak — whole
    /// metrics materialised, up to four a pass — handed back to the OS so RSS did not ratchet up across
    /// passes (078610d). Since #125 that peak is one chunk of <see cref="RewriteBudgetBytes"/>, and a pass
    /// that meets the floor is followed by another five minutes later that commits the same chunk again:
    /// nothing in the rollup is the process going idle that aggressive mode is for, any more than the
    /// merge was.
    ///
    /// <para>What the background collection does and does not do: it reclaims the pass's garbage and
    /// fires the gen2 callbacks the pools trim on (<c>PoolTrimPolicy.OnGen2Collection</c>), with two
    /// short suspensions in the common case — the runtime decides the shape, and under
    /// <c>GCConserveMemory</c> with a fragmented heap it may compact instead. It does NOT decommit what it
    /// frees: handing pages back to the OS is the aggressive shape's alone now, <c>RamPressureService</c>'s
    /// under pressure, so an idle server's RSS settles at the pass's high-water mark instead of dropping
    /// after it. Routed through <see cref="AggressiveGcGate"/>, which keeps a timestamp per shape: this
    /// request yields to a recent aggressive collection and to a recent background one (a log merge's
    /// sweep within two minutes reclaimed what this one would), and an aggressive collection never yields
    /// to it. Skipping is fine: the next natural gen2 reclaims the garbage either way.</para>
    ///
    /// <para>Internal so a fact can pin which shape a rollup asks for (<c>MetricRollupCollectShapeTests</c>):
    /// back on the aggressive entry point, every fact about the gate itself would stay green.</para>
    /// </summary>
    internal static void ReleaseRollupMemory() =>
        AggressiveGcGate.TryCollectInBackground(TimeSpan.FromMinutes(2));

    /// <summary>
    /// Test seam: a pass is about to ask for its collection (<see cref="ReleaseRollupMemory"/>), with the
    /// source bytes it rewrote (#126 review L3). <see cref="AggressiveGcGate"/> is process-wide and
    /// rate-limited, so the decision is observed here rather than there; the SHAPE asked for is pinned
    /// through the gate's own seam. Null in production.
    /// </summary>
    internal Action<long>? OnMaintenanceCollectRequestedForTest;

    /// <summary>Metrics processed per rollup pass (rotating) — bounds peak memory.</summary>
    private const int MaxMetricsPerPass = 4;

    private static long TotalSizeBytes(IEnumerable<MetricSegmentInfo> segments)
    {
        long bytes = 0;
        foreach (var s in segments) bytes += s.SizeBytes;
        return bytes;
    }

    /// <summary>Round-robin cursor over metric names, so no metric is starved.</summary>
    private int _rollupCursor;

    /// <summary>
    /// Restricts a work list to <see cref="MaxMetricsPerPass"/> metric names,
    /// starting where the previous pass stopped. Segments of the chosen metrics
    /// are kept whole — a metric is never split across passes, which would leave
    /// its files half-merged.
    /// </summary>
    private List<MetricSegmentInfo> TakeMetricSlice(List<MetricSegmentInfo> segments)
    {
        if (segments.Count == 0) return segments;
        var names = segments.Select(s => s.MetricName).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();
        if (names.Count <= MaxMetricsPerPass) return segments;

        int start = _rollupCursor % names.Count;
        var take  = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < MaxMetricsPerPass; i++)
            take.Add(names[(start + i) % names.Count]);

        return segments.Where(s => take.Contains(s.MetricName)).ToList();
    }

    /// <summary>
    /// Merges same-granularity cold files per metric: when several have piled up,
    /// or when any is still in the legacy v2 format (so old data migrates to v3
    /// and shrinks). <paramref name="maxSpan"/> windows the merge so one file
    /// never grows beyond that time range (used for the long-lived 1-h tier).
    ///
    /// <para><b>A file belongs to a window only when BOTH its ends are in it</b> (#125). Grouped by
    /// MinNano alone, a file reaching into the next window joined the merge of the one it started
    /// in, and the output carried that window's start to the later MaxNano — the window bounded
    /// where a merged file BEGAN and nothing about where it ended, so it was neither the merge's
    /// bound nor the retention granularity the 1-h tier's caller takes it for. A file straddling a
    /// boundary is left as it is and expires on its own MaxNano.</para>
    /// </summary>
    private void MergeTier(List<MetricSegmentInfo> tier, MetricGranularity granularity, RewriteWork work,
                           CancellationToken ct, TimeSpan? maxSpan = null, int minFiles = 4)
    {
        foreach (var group in tier.GroupBy(s => s.MetricName))
        {
            if (ct.IsCancellationRequested) return;
            // Window by maxSpan so a merged file's range stays bounded. A window is known by where
            // it starts (0 for the unwindowed tier): the back-off and the merge record are per window.
            IEnumerable<(long Start, List<MetricSegmentInfo> Files)> windows;
            if (maxSpan is { } span)
            {
                long spanNanos = (long)span.TotalMilliseconds * 1_000_000L;
                windows = group
                    .Where(s => s.MinNano / spanNanos == s.MaxNano / spanNanos)
                    .GroupBy(s => s.MinNano / spanNanos)
                    .Select(g => (g.Key * spanNanos, g.ToList()));
            }
            else
            {
                windows = [(0L, group.ToList())];
            }

            foreach (var (start, files) in windows)
                CompactSegments(files, granularity, work, minFiles, ct, start);
        }
    }

    /// <summary>
    /// Merges multiple segments of one granularity into one file per metric
    /// without downsampling. Points are de-duplicated by timestamp (last wins)
    /// so a crash between write-new and delete-old can never double data.
    ///
    /// <para>Per metric, in its window: not while that work is backing off from a failure, and not
    /// unless enough of the files are NEW (<see cref="MergeDue"/>) — a merge whose inputs are its own
    /// last outputs is a rewrite of the same points into the same files (#125).</para>
    /// </summary>
    private void CompactSegments(List<MetricSegmentInfo> sources, MetricGranularity granularity, RewriteWork work,
                                 int minFiles, CancellationToken ct, long windowStart = 0)
    {
        foreach (var group in sources.GroupBy(s => s.MetricName))
        {
            if (ct.IsCancellationRequested) return;
            var slot = new RewriteSlot(group.Key, work, windowStart);
            // Oldest first: where two files hold one bucket, the later one's point is read second.
            var segs = group.OrderBy(static s => s.MaxNano).ThenBy(static s => s.MinNano).ToList();
            if (segs.Count < 2 && segs.All(s => s.FormatVersion >= 3)) continue;
            if (!MergeDue(slot, segs, minFiles) || BackingOff(slot)) continue;

            try
            {
                _passRewrittenBytes += TotalSizeBytes(segs);
                var newInfos = RewriteMetricInChunks(
                    segs, granularity,
                    granularity == MetricGranularity.Raw
                        ? static (pts, _) => DedupeByTimestamp(pts)
                        : static (pts, kind) => MergeRolledPoints(pts, kind),
                    RetentionKeepFromNano(), ct: ct);

                if (!TryEnterColdWrite()) return;      // closed mid-pass: leave both sets on disk
                try
                {
                    foreach (var s in segs) _coldSegments.Remove(s);
                    _coldSegments.AddRange(newInfos);
                }
                finally { _coldLock.ExitWriteLock(); }

                foreach (var s in segs)
                    try { File.Delete(s.FilePath); } catch { /* best effort */ }

                _lastMergeOutputs[slot] = new HashSet<string>(newInfos.Select(static i => i.FilePath), StringComparer.Ordinal);
                RewriteSucceeded(slot);
                _logger.LogDebug("Compacted {Count} {Granularity} segment(s) for metric '{Metric}'",
                    segs.Count, granularity, group.Key);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Stopping (#126 review L2): the rewrite took back what it wrote, the sources are as
                // they were. Not a failure of the work — no Error line, no back-off.
                return;
            }
            catch (UnreadableSourceException ex)
            {
                // The file's failure, not the work's: it leaves every later rewrite, and the rest of
                // the group goes at the metric's next turn without it — no back-off (#125 review F1).
                QuarantineFromRewrites(ex.Segment, ex.InnerException!);
            }
            catch (Exception ex)
            {
                RewriteFailed(slot, ex);
            }
        }
    }

    /// <summary>
    /// The most series one chunk of a rewrite holds. Matches the writer's per-file cap so a chunk
    /// is one output file. Since #125 a chunk also ends at <see cref="RewriteBudgetBytes"/>.
    /// </summary>
    private const int SeriesChunk = 512;

    /// <summary>What a point costs a chunk while it is held: its slot in a list.</summary>
    private static readonly int PointHeapBytes = Unsafe.SizeOf<MetricDataPoint>();

    /// <summary>
    /// What a series costs a chunk beyond its points: its list, its <see cref="HotSeries"/>, its
    /// slot in the writer's batch, and the one all-zero bucket array idle histogram points share.
    /// </summary>
    private const int SeriesOverheadBytes = 256;

    /// <summary>
    /// The most heap one ENCODED byte can cost a chunk — a scalar point a few bytes on disk is a
    /// 40-byte slot, its writer's copy and its compressed copy — by which the headers alone may say
    /// a whole metric fits one chunk (<see cref="FitsOneChunk"/>). Generous on purpose: a metric it
    /// turns away is planned exactly instead, which costs a second read and nothing else.
    /// </summary>
    private const int MaxHeapPerEncodedByte = 24;

    /// <summary>One hour in nanoseconds: the grid a series too heavy for one chunk is cut on (see <see cref="RewriteMetricInChunks"/>).</summary>
    private const long HourNanos = 3_600_000_000_000L;

    /// <summary>The most time slices one series is cut into, however heavy — a backstop on the loop, not a budget.</summary>
    private const int MaxSlicesPerSeries = 4_096;

    /// <summary>
    /// Test seam: invoked by <see cref="RewriteMetricInChunks"/> with a chunk's first key index the
    /// moment that chunk's output is written — where retention deleting a source, or a later chunk
    /// failing, would leave an output nothing publishes. Null in production.
    /// </summary>
    internal Action<int>? OnRewriteChunkWrittenForTest;

    /// <summary>
    /// Test seam: invoked by a planned rewrite (one the headers did not show fits a single chunk) for
    /// each chunk it cuts — its first key index, one past its last, and the weight it planned for it
    /// (#125). Null in production.
    /// </summary>
    internal Action<int, int, long>? OnRewriteChunkPlannedForTest;

    /// <summary>
    /// The retention cutoff a rewrite clips its reads at: points older than it are walked and never
    /// decoded (#125). <see cref="long.MinValue"/> — nothing clipped — until a retention run has named
    /// the TTL; <see cref="_lastPruneTtlTicks"/> starts at a 7-day guess, and a guess must not decide
    /// that points of a 30-day store are expired.
    /// </summary>
    private long RetentionKeepFromNano()
    {
        long ttl = Interlocked.Read(ref _retentionTtlTicks);
        if (ttl <= 0) return long.MinValue;
        return RetentionCutoffNano(DateTimeOffset.UtcNow, TimeSpan.FromTicks(ttl));
    }

    /// <summary>
    /// <paramref name="now"/> − <paramref name="ttl"/> in Unix nanoseconds: what retention deletes
    /// before (by a file's newest point) and a rewrite clips at. <see cref="long.MinValue"/> — nothing
    /// is older — when the TTL reaches back past the Unix epoch (#125 review F2). It used to be
    /// computed in <see cref="DateTimeOffset"/> and multiplied out: a TTL reaching past year 1 (about
    /// 2 025 years) threw, so retention never ran and — once the clip shared the formula — every
    /// rewrite failed; and a TTL some centuries long (roughly 350 to 585 years: "200000 days" for
    /// "forever") wrapped the multiplication into a cutoff in the FUTURE, so retention deleted every
    /// metric file, every hour. The arithmetic now lives in <see cref="RetentionMath.CutoffNano"/>,
    /// shared with the trace prune (#130); this is the name the rewrite and the tests know.
    /// </summary>
    internal static long RetentionCutoffNano(DateTimeOffset now, TimeSpan ttl)
        => RetentionMath.CutoffNano(now, ttl);

    /// <summary>The TTL the last retention run pruned with; 0 until one has run. See <see cref="RetentionKeepFromNano"/>.</summary>
    private long _retentionTtlTicks;

    /// <summary>
    /// Whether the headers alone say <paramref name="segs"/> fit one chunk: v3 files, at most
    /// <see cref="SeriesChunk"/> series between them, and sections small enough that no encoding
    /// could make them heavier than <see cref="RewriteBudgetBytes"/> held. Then the rewrite reads
    /// every source once and keeps what it decodes, as it always did for a one-chunk metric.
    /// </summary>
    private bool FitsOneChunk(IEnumerable<MetricSegmentInfo> segs)
    {
        long series = 0, encoded = 0;
        foreach (var seg in segs)
        {
            if (seg.FormatVersion < 3) return false;
            int  count;
            long raw;
            try { (count, raw) = MetricReader.ReadSectionSize(seg.FilePath); }
            catch (Exception ex) when (FailedOnContent(ex)) { throw new UnreadableSourceException(seg, ex); }
            series  += count;
            encoded += raw;
            if (series > SeriesChunk || encoded * MaxHeapPerEncodedByte > _rewriteBudgetBytes) return false;
        }
        return true;
    }

    /// <summary>
    /// Rewrites ONE metric's source files, transforming each series' points, in chunks bounded BY
    /// BYTES (#125): a chunk ends at <see cref="SeriesChunk"/> series or at
    /// <see cref="RewriteBudgetBytes"/> of what its points weigh decoded, written and compressed —
    /// whichever comes first — and each chunk is held under <see cref="BackgroundRewriteGate"/>, in
    /// turn with the trace compaction pass, so the two never stack. A chunk used to end at 512
    /// series and at nothing else, so it weighed whatever those series' histories weighed: on the
    /// 512 MB stand one FiveMin chunk of <c>http.server.request.duration</c> reached ~200 MB at peak
    /// and the compaction failed with an OutOfMemoryException on every pass. It is NOT fully
    /// independent of cardinality: the key list, its index, the bounds and the plan hold a few
    /// entries per series for the whole rewrite (tens of bytes each, single-digit MB for 40k series).
    ///
    /// <para><b>The plan comes before any point is held.</b> Unless the headers alone show the metric
    /// fits one chunk (<see cref="FitsOneChunk"/> — then every source is read once and kept, as a
    /// one-chunk metric always was), a first pass walks every source
    /// (<see cref="MetricReader.PlanForRewrite"/>): it numbers the keys in the order they are first
    /// met, gathers their bucket bounds, records where each series sits and how many bytes it is
    /// encoded in, and adds up what its points would weigh decoded — every check a decode makes,
    /// nothing built. The chunks are cut from those weights, and each goes back only to the sources
    /// holding one of its series, and reads only those series, at their recorded positions, without
    /// their labels (<see cref="MetricReader.ReadAt"/>). A series heavier than the budget on its own
    /// is read in hour-aligned time slices, one output each: the rollups' 5-minute and 1-hour buckets
    /// never straddle a slice, and a later merge or a query puts the slices back together.</para>
    ///
    /// <para><b>Points past the retention cutoff are not read.</b> <paramref name="keepFromNano"/> —
    /// the cutoff of the last retention run, <see cref="RetentionKeepFromNano"/> — clips every read:
    /// such points are walked and never decoded, and a series left with none is not written. History
    /// that a pre-#125 merge carried forward past the TTL in a file whose newest point is fresh goes
    /// at its next rewrite, instead of the rewrite holding all of it.</para>
    ///
    /// <para>Chunks are key-ordered and deliberately NOT aligned to source files: file membership is
    /// insertion order at write time, so the same series lands in different file slots across time
    /// windows, and the sources being merged here are of mixed vintage. Pairing by file index would
    /// silently split a series across two outputs.</para>
    ///
    /// <para>Below the budget what is written is what was always written, byte for byte: the same
    /// chunks, the same series order within one (first seen), the same points in the same order
    /// (sources in order, series in file order), the same bounds (the last non-null seen), the same
    /// key text. <c>MetricDownsampleGoldenTests</c> pins the output files.</para>
    /// </summary>
    /// <param name="outputBucketNanos">The rollup's bucket, when the transform downsamples (it sizes
    /// the output a chunk writes); 0 for a merge, whose output is its input less duplicates.</param>
    /// <param name="ct">The engine's stop (#126 review L2): checked before every turn at the gate —
    /// each chunk, slice and planning walk — and inside each read. A rewrite stopped part-way throws
    /// <see cref="OperationCanceledException"/> having taken back every output it wrote.</param>
    internal List<MetricSegmentInfo> RewriteMetricInChunks(
        IEnumerable<MetricSegmentInfo> segs,
        MetricGranularity       target,
        Func<List<MetricDataPoint>, MetricKind, List<MetricDataPoint>> transform,
        long keepFromNano      = long.MinValue,
        long outputBucketNanos = 0,
        CancellationToken ct   = default)
    {
        var keys   = new List<SeriesKey>();
        var index  = new Dictionary<SeriesKey, int>();
        var bounds = new List<double[]?>();

        // One pair of block buffers for every read of this rewrite: the largest source's, held for
        // the rewrite rather than allocated afresh per read (see MetricReader.ReadScratch).
        var scratch = new MetricReader.ReadScratch();

        // The plan, per key: what its points add up to across every source (PlanForRewrite).
        var walked  = new List<long>();
        var kept    = new List<long>();
        var weighed = new List<long>();     // bucket arrays a decode builds
        var encoded = new List<long>();     // encoded bytes of the kept points
        var minTs   = new List<long>();
        var maxTs   = new List<long>();

        Func<SeriesKey, int> keyOf = key =>
        {
            if (index.TryGetValue(key, out int k)) return k;
            k = keys.Count;
            index[key] = k;
            keys.Add(key);
            bounds.Add(null);
            walked.Add(0); kept.Add(0); weighed.Add(0); encoded.Add(0);
            minTs.Add(long.MaxValue); maxTs.Add(long.MinValue);
            return k;
        };

        // ALL OR NOTHING ON DISK, like MetricWriter.Write itself. A chunk is written before a later
        // chunk's series are decoded, so a later chunk can fail AFTER an output exists: a source
        // corrupt past the first chunk, or one retention deleted mid-rewrite. The caller then keeps
        // the sources and publishes nothing, and an output left behind would be loaded at the next
        // start beside the sources it duplicates, one more per failed rewrite. So a failure takes
        // back every output first.
        var written = new List<MetricSegmentInfo>();
        try
        {
            if (FitsOneChunk(segs)) RewriteInOnePass();
            else                    RewritePlanned();
        }
        catch
        {
            // Best effort — the original failure is what the caller must see. An output that cannot be
            // deleted (a scanner holding it on Windows) is loaded beside its sources at the next start,
            // so it is named here: the operator can remove it before then.
            foreach (var info in written)
                try { File.Delete(info.FilePath); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete the partial rewrite output {File}; it duplicates its sources until removed", info.FilePath); }
            throw;
        }
        return written;

        // ── One chunk, known from the headers: every source read once, its points kept as read ──
        void RewriteInOnePass()
        {
            var first = new List<List<MetricDataPoint>?>();
            long hint = 0;
            ct.ThrowIfCancellationRequested();
            using (_rewriteGate.Enter())
            {
                foreach (var seg in segs)
                {
                    foreach (var item in ReadingFrom(seg, MetricReader.ReadForRewrite(seg.FilePath, keyOf, int.MaxValue, keepFromNano, scratch, ct)))
                    {
                        int k = item.Key;
                        if (item.Series.BucketBounds is not null) bounds[k] = item.Series.BucketBounds;
                        if (item.Series.Points.Count == 0 && item.Stats.Walked > 0) continue;   // all of it past the cutoff
                        while (first.Count <= k) first.Add(null);
                        (first[k] ??= []).AddRange(item.Series.Points);
                        hint += item.Length;
                    }
                }
                if (keys.Count == 0) return;
                WriteChunk(0, first, hint);
                OnRewriteChunkWrittenForTest?.Invoke(0);
            }
        }

        // ── Plan from the weights, then each chunk: only its series, at their positions ──
        void RewritePlanned()
        {
            var located = new List<(MetricSegmentInfo Seg, List<long> Positions, List<int> Keys)>();
            foreach (var seg in segs)
            {
                var positions = new List<long>();
                var keyOrder  = new List<int>();

                // The planning walk takes its turn as well (#125 review F4): it inflates each source's
                // whole block, the largest thing a rewrite reads. Source by source, so a trace pass
                // gets in between two of them.
                ct.ThrowIfCancellationRequested();
                using var turn = _rewriteGate.Enter();
                foreach (var item in ReadingFrom(seg, MetricReader.PlanForRewrite(seg.FilePath, keyOf, keepFromNano, scratch, ct)))
                {
                    int k = item.Key;
                    positions.Add(item.Position);
                    keyOrder.Add(k);
                    if (item.Series.BucketBounds is not null) bounds[k] = item.Series.BucketBounds;

                    var st = item.Stats;
                    walked[k]  += st.Walked;
                    kept[k]    += st.Kept;
                    weighed[k] += st.BucketBytes;
                    if (st.Walked > 0) encoded[k] += (long)((double)item.Length * st.Kept / st.Walked);
                    if (st.Kept > 0)
                    {
                        minTs[k] = Math.Min(minTs[k], st.MinKept);
                        maxTs[k] = Math.Max(maxTs[k], st.MaxKept);
                    }
                }
                located.Add((seg, positions, keyOrder));
            }
            if (keys.Count == 0) return;

            int start = 0;
            long load = 0;
            for (int k = 0; k <= keys.Count; k++)
            {
                long w = k < keys.Count ? Weight(k) : 0;
                if (k == keys.Count || (k > start && (k - start == SeriesChunk || load + w > _rewriteBudgetBytes)))
                {
                    OnRewriteChunkPlannedForTest?.Invoke(start, k, load);
                    if (k - start == 1 && load > _rewriteBudgetBytes && CanSlice(start)) WriteSlices(start, located);
                    else                                                                   WriteKeys(start, k, located);
                    start = k;
                    load  = 0;
                }
                load += w;
            }
        }

        // Keys [off, end), read back from every source that holds one, as one chunk.
        void WriteKeys(int off, int end, List<(MetricSegmentInfo Seg, List<long> Positions, List<int> Keys)> located)
        {
            ct.ThrowIfCancellationRequested();
            using var turn = _rewriteGate.Enter();
            var acc  = new List<MetricDataPoint>?[end - off];
            long hint = 0;
            foreach (var (seg, positions, keyOrder) in located)
            {
                var at    = new List<long>();
                var atKey = new List<int>();
                for (int j = 0; j < positions.Count; j++)
                {
                    int k = keyOrder[j];
                    if (k < off || k >= end) continue;
                    if (walked[k] > 0 && kept[k] == 0) continue;   // every point of it is past the cutoff
                    at.Add(positions[j]);
                    atKey.Add(k);
                }
                if (at.Count == 0) continue;     // nothing of this chunk lives here: not even opened

                int n = 0;
                foreach (var item in ReadingFrom(seg, MetricReader.ReadAt(seg.FilePath, at, keepFromNano, scratch: scratch, ct: ct)))
                {
                    int k = atKey[n++];
                    (acc[k - off] ??= new List<MetricDataPoint>(FileBounds.PreallocFor(kept[k], PointHeapBytes))).AddRange(item.Series.Points);
                }
            }
            for (int k = off; k < end; k++) hint += OutputBytes(k);
            WriteChunk(off, acc, hint);
            OnRewriteChunkWrittenForTest?.Invoke(off);
        }

        // One key heavier than a chunk: its points in hour-aligned time slices, each a chunk of its own.
        void WriteSlices(int k, List<(MetricSegmentInfo Seg, List<long> Positions, List<int> Keys)> located)
        {
            int  slices = (int)Math.Min(MaxSlicesPerSeries, (Weight(k) + _rewriteBudgetBytes - 1) / _rewriteBudgetBytes);
            long lo     = minTs[k] / HourNanos * HourNanos;
            long width  = Math.Max(HourNanos, ((maxTs[k] - lo) / slices + HourNanos) / HourNanos * HourNanos);
            for (long from = lo; from <= maxTs[k]; from = from > long.MaxValue - width ? long.MaxValue : from + width)
            {
                long to = from > long.MaxValue - width ? long.MaxValue : from + width - 1;
                ct.ThrowIfCancellationRequested();
                using var turn = _rewriteGate.Enter();
                List<MetricDataPoint>? acc = null;
                foreach (var (seg, positions, keyOrder) in located)
                {
                    List<long>? at = null;
                    for (int j = 0; j < positions.Count; j++)
                        if (keyOrder[j] == k) (at ??= []).Add(positions[j]);
                    if (at is null) continue;
                    foreach (var item in ReadingFrom(seg, MetricReader.ReadAt(seg.FilePath, at, Math.Max(from, keepFromNano), to, scratch, ct)))
                        (acc ??= []).AddRange(item.Series.Points);
                }
                if (acc is { Count: > 0 })
                {
                    WriteChunk(k, [acc], OutputBytes(k) / slices);
                    OnRewriteChunkWrittenForTest?.Invoke(k);
                }
                if (to == long.MaxValue) break;
            }
        }

        // A series can be cut in time when it has a range to cut, in timestamps the hour grid and the
        // rollups' truncating bucket keys agree on (they part below zero).
        bool CanSlice(int k) => kept[k] > 1 && minTs[k] >= 0 && maxTs[k] > minTs[k];

        // What key k costs the chunk holding it: its points and their bucket arrays as decoded, and
        // the section it is written as with that section's LZ4 copy. A rollup also holds the stable
        // sort's copy (RollupPoints, when its input is out of order) and the downsampled list.
        long Weight(int k)
        {
            long w = SeriesOverheadBytes + kept[k] * PointHeapBytes + weighed[k];
            if (kept[k] == 0) return w;
            if (outputBucketNanos > 0) w += (kept[k] + OutputPoints(k)) * PointHeapBytes;
            return w + 2 * OutputBytes(k);
        }

        long OutputPoints(int k) =>
            outputBucketNanos <= 0 || kept[k] == 0
                ? kept[k]
                : Math.Min(kept[k], maxTs[k] / outputBucketNanos - minTs[k] / outputBucketNanos + 1);

        long OutputBytes(int k) => kept[k] == 0 ? 0 : (long)((double)encoded[k] * OutputPoints(k) / kept[k]);

        // One chunk's series, in key order, to its output file(s).
        void WriteChunk(int off, IReadOnlyList<List<MetricDataPoint>?> points, long sectionSizeHint)
        {
            var batch = new List<(SeriesKey, HotSeries)>(points.Count);
            for (int i = 0; i < points.Count; i++)
            {
                if (points[i] is not { } pts) continue;
                var key = keys[off + i];
                batch.Add((key, new HotSeries(transform(pts, key.Kind), bounds[off + i])));
            }
            if (batch.Count > 0) written.AddRange(MetricWriter.Write(_dataDir, batch, target, sectionSizeHint: sectionSizeHint));
        }
    }

    /// <summary>
    /// Sorts by timestamp and drops duplicate-timestamp points (last wins) — IN PLACE: the list it is
    /// given is the list it returns (#125). A merge used to build a second list of every point of
    /// every series in a chunk beside the first, both held until the chunk was written.
    /// </summary>
    internal static List<MetricDataPoint> DedupeByTimestamp(List<MetricDataPoint> pts)
    {
        pts.Sort(static (a, b) => a.TimestampUnixNano.CompareTo(b.TimestampUnixNano));
        var span = CollectionsMarshal.AsSpan(pts);
        int kept = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (i + 1 < span.Length && span[i + 1].TimestampUnixNano == span[i].TimestampUnixNano)
                continue; // superseded by the later entry with the same ts
            span[kept++] = span[i];
        }
        pts.RemoveRange(kept, pts.Count - kept);
        return pts;
    }

    /// <summary>
    /// The transform of a merge of rolled-up files: <see cref="DedupeByTimestamp"/> would keep one of two points
    /// of a bucket, and here both may be parts of it (<see cref="GaugePoint.Combine"/>). A counter or a histogram
    /// keeps the later one, its cumulative state holding the earlier's.
    /// </summary>
    internal static List<MetricDataPoint> MergeRolledPoints(List<MetricDataPoint> pts, MetricKind kind)
    {
        if (!IsSortedByTimestamp(CollectionsMarshal.AsSpan(pts))) pts = StableSortedByTimestamp(pts);
        var span = CollectionsMarshal.AsSpan(pts);
        int kept = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (kept == 0 || span[kept - 1].TimestampUnixNano != span[i].TimestampUnixNano) span[kept++] = span[i];
            else if (kind == MetricKind.Gauge) span[kept - 1] = GaugePoint.Combine(span[kept - 1], span[i]);
            else if (double.IsFinite(span[i].Value) || !double.IsFinite(span[kept - 1].Value)) span[kept - 1] = span[i];
        }
        pts.RemoveRange(kept, pts.Count - kept);
        return pts;
    }

    private void Rollup(
        List<MetricSegmentInfo> sources,
        MetricGranularity       targetGranularity,
        TimeSpan                bucketSize,
        RewriteWork             work,
        CancellationToken       ct)
    {
        // Group source files by metric name, aggregate points into buckets
        var groupedByMetric = sources.GroupBy(s => s.MetricName);

        foreach (var group in groupedByMetric)
        {
            if (ct.IsCancellationRequested) return;
            var slot = new RewriteSlot(group.Key, work, Window: 0);
            if (BackingOff(slot)) continue;
            try
            {
                // Aggregate into time buckets — type-aware (see Downsample) — in
                // bounded series chunks so a high-cardinality metric can't pin
                // hundreds of MB while it is rewritten.
                _passRewrittenBytes += TotalSizeBytes(group);
                var newInfos = RewriteMetricInChunks(
                    group, targetGranularity,
                    (pts, kind) => RollupPoints(pts, bucketSize, kind),
                    RetentionKeepFromNano(), (long)bucketSize.TotalMilliseconds * 1_000_000L, ct);

                if (!TryEnterColdWrite()) return;      // closed mid-pass: leave both sets on disk
                try
                {
                    foreach (var s in group) _coldSegments.Remove(s);
                    _coldSegments.AddRange(newInfos);
                }
                finally { _coldLock.ExitWriteLock(); }

                // Delete old files
                foreach (var s in group)
                    try { File.Delete(s.FilePath); } catch { /* best effort */ }

                RewriteSucceeded(slot);
                _logger.LogDebug("Rolled up {Count} segments for metric '{Metric}' → {Granularity}",
                    group.Count(), group.Key, targetGranularity);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;                                // stopping: as in CompactSegments
            }
            catch (UnreadableSourceException ex)
            {
                // As in CompactSegments: the file leaves, the rest of the group does not wait on it.
                QuarantineFromRewrites(ex.Segment, ex.InnerException!);
            }
            catch (Exception ex)
            {
                RewriteFailed(slot, ex);
            }
        }
    }

    // ── A rewrite that keeps failing backs off (#125) ─────────────────────────

    /// <summary>What a rollup pass rewrites, for one metric. With the metric and a window, the unit a failure backs off.</summary>
    internal enum RewriteWork : byte
    {
        RawCompaction, FiveMinMerge, OneHourMerge, FiveMinRollup, OneHourRollup,
    }

    /// <summary>One metric's work of one kind in one window (its start in nanoseconds; 0 for the unwindowed kinds).</summary>
    private readonly record struct RewriteSlot(string Metric, RewriteWork Work, long Window);

    private sealed class RewriteFailure
    {
        public int            Failures;
        public DateTimeOffset NotBefore;
    }

    /// <summary>The slots whose last attempt failed, and until when they are not tried again. Owned by the pass (<see cref="_rollupPassLock"/>).</summary>
    private readonly Dictionary<RewriteSlot, RewriteFailure> _rewriteFailures = new();

    /// <summary>The files each slot's last successful merge wrote. Owned by the pass, like <see cref="_rewriteFailures"/>.</summary>
    private readonly Dictionary<RewriteSlot, HashSet<string>> _lastMergeOutputs = new();

    /// <summary>
    /// How long a slot waits after its <paramref name="failures"/>-th failure in a row: 5 minutes —
    /// the next pass — doubling to a ceiling of 6 hours. The stand's OneHour merge failed every pass
    /// for an hour, each attempt allocating 224-382 MiB before it did and pushing the heap against its
    /// limit, where an OTLP request then failed beside it; nothing about a retry five minutes later
    /// was different.
    /// </summary>
    internal static TimeSpan RewriteBackoff(int failures) =>
        TimeSpan.FromMinutes(Math.Min(360, 5L << Math.Clamp(failures - 1, 0, 7)));

    /// <summary>Whether <paramref name="slot"/>'s last failure still holds it off.</summary>
    private bool BackingOff(RewriteSlot slot) =>
        _rewriteFailures.TryGetValue(slot, out var f) && _time.GetUtcNow() < f.NotBefore;

    /// <summary>One failure more, its back-off, and ONE log line saying both.</summary>
    private void RewriteFailed(RewriteSlot slot, Exception ex)
    {
        if (!_rewriteFailures.TryGetValue(slot, out var f)) _rewriteFailures[slot] = f = new RewriteFailure();
        f.Failures++;
        var backoff = RewriteBackoff(f.Failures);
        f.NotBefore = _time.GetUtcNow() + backoff;
        LogRewriteFailed(_logger, ex, WorkName(slot.Work), slot.Metric, WindowName(slot.Window), f.Failures, backoff);
    }

    /// <summary>The slot works again: its back-off is forgotten, and a streak of failures ends in one line.</summary>
    private void RewriteSucceeded(RewriteSlot slot)
    {
        if (_rewriteFailures.Remove(slot, out var f))
            LogRewriteRecovered(_logger, WorkName(slot.Work), slot.Metric, WindowName(slot.Window), f.Failures);
    }

    /// <summary>
    /// Whether a merge of <paramref name="files"/> is worth its rewrite: any legacy v2 file (it
    /// migrates), else <paramref name="minFiles"/> files — or, when the slot's last merge is on record,
    /// <paramref name="minFiles"/> - 1 files that are NOT its own outputs (#125). A merge whose inputs
    /// are its own last outputs rewrote the same points into the same files; a metric whose window
    /// held four or more of them — over 1 536 series, or a chunked rewrite — did it on every pass. So
    /// the outputs never count towards the next merge, and a window merges again when as many new
    /// files have joined them as used to join one merged file. With no record (after a restart) the
    /// old rule decides, once.
    /// </summary>
    private bool MergeDue(RewriteSlot slot, List<MetricSegmentInfo> files, int minFiles)
    {
        foreach (var f in files) if (f.FormatVersion < 3) return true;
        if (!_lastMergeOutputs.TryGetValue(slot, out var own)) return files.Count >= minFiles;

        int fresh = 0;
        foreach (var f in files) if (!own.Contains(f.FilePath)) fresh++;
        return fresh >= minFiles - 1;
    }

    /// <summary>
    /// Forgets what no longer has a file: a merge record none of whose outputs is still in the
    /// catalog (rolled up, pruned), a back-off for a metric with no file left at all, and a
    /// quarantined source retention has removed.
    /// </summary>
    private void ForgetRewritesOf(HashSet<string> catalogPaths, HashSet<string> catalogNames)
    {
        if (_rewriteQuarantine.Count > 0) _rewriteQuarantine.RemoveWhere(path => !catalogPaths.Contains(path));

        // Two lists, each forgotten from its own map (#126 review N4): a stale merge record used to
        // take its slot's live back-off with it, so a window that had merged once, then failed,
        // was tried again early as soon as retention took the record's outputs.
        List<RewriteSlot>? staleRecords = null, deadFailures = null;
        foreach (var (slot, own) in _lastMergeOutputs)
            if (!own.Overlaps(catalogPaths)) (staleRecords ??= []).Add(slot);
        foreach (var slot in _rewriteFailures.Keys)
            if (!catalogNames.Contains(slot.Metric)) (deadFailures ??= []).Add(slot);
        if (staleRecords is not null) foreach (var slot in staleRecords) _lastMergeOutputs.Remove(slot);
        if (deadFailures is not null) foreach (var slot in deadFailures) _rewriteFailures.Remove(slot);
    }

    private static string WorkName(RewriteWork work) => work switch
    {
        RewriteWork.RawCompaction => "Raw compaction",
        RewriteWork.FiveMinMerge  => "FiveMin compaction",
        RewriteWork.OneHourMerge  => "OneHour compaction",
        RewriteWork.FiveMinRollup => "Rollup to FiveMin",
        _                         => "Rollup to OneHour",
    };

    private static string WindowName(long windowStart) =>
        windowStart == 0 ? string.Empty
                         : " (window from " + DateTimeOffset.FromUnixTimeMilliseconds(windowStart / 1_000_000L)
                                                .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ")";

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error,
        Message = "{Work} failed for metric '{Metric}'{Window}, {Failures} time(s) in a row; it is not tried again for {Backoff}")]
    private static partial void LogRewriteFailed(ILogger logger, Exception exception, string work, string metric, string window,
                                                 int failures, TimeSpan backoff);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Information,
        Message = "{Work} succeeded for metric '{Metric}'{Window} after {Failures} failure(s) in a row")]
    private static partial void LogRewriteRecovered(ILogger logger, string work, string metric, string window, int failures);

    /// <summary>
    /// A series the hot-tier flush left out because no block a reader opens can hold it (#126 review
    /// NEW-0), written once the rest of the flush is committed. One Error per such series, naming it.
    /// </summary>
    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error,
        Message = "Metric flush dropped the series '{Metric}'{Labels}: {Why}, and a block a reader opens holds at most "
                + "{MaxBlockBytes} bytes. Its {Points} point(s) are lost; every other series of the flush was written")]
    private static partial void LogUnwritableSeriesDropped(ILogger logger, string metric, string labels, int points, string why,
                                                           int maxBlockBytes);

    // ── A source that will not decode is left out, not allowed to hold its metric back (#125) ──

    /// <summary>
    /// Source files a rewrite could not read for their CONTENT, by path: left out of every rewrite this
    /// process plans, on disk, until retention removes them (#125 review F1). Owned by the pass, like
    /// <see cref="_rewriteFailures"/>; a path is forgotten when its file leaves the catalog. In memory
    /// only, so for the life of this process: after a restart the first rewrite that meets the file
    /// fails its group once more, warns again and leaves it out again — still with no back-off.
    ///
    /// <para>A rollup or merge rewrites ALL of a metric's files of its kind together, so one file that
    /// fails the same way on every read failed every attempt for its whole group. The case #125 left
    /// behind: a pre-#125 merge on a host with more memory than the 512 MB stand could write a block over
    /// <see cref="MetricReader.MaxBlockBytes"/>, which no reader opens. Excluded from the 5-minute merge
    /// by its old MinNano, it joins the 1-hour rollup a day later — and the rollup of every other 5-minute
    /// file of its metric failed with it, backing off to 6 hours, until retention took it a TTL later.
    /// Left out, it is no longer read and the rest go on; it fails the rewrite that meets it once.
    /// A failure of the MACHINE — I/O, memory — is not the file's and leaves it in: the slot backs off
    /// and the next attempt reads it again. <c>TraceStorageEngine.QuarantineFromCompaction</c> is the
    /// trace engine's same rule.</para>
    /// </summary>
    private readonly HashSet<string> _rewriteQuarantine = new(StringComparer.Ordinal);

    /// <summary>A rewrite's read of one source that failed on the file's content, naming that source.</summary>
    private sealed class UnreadableSourceException(MetricSegmentInfo source, Exception inner)
        : Exception($"Metric file {source.FilePath} will not decode", inner)
    {
        /// <summary>The source that failed (named <c>Segment</c>, not <c>Source</c>: that hides <see cref="Exception.Source"/>, CS0114).</summary>
        public MetricSegmentInfo Segment { get; } = source;
    }

    /// <summary>Whether a read failed on what the file holds, not on the machine reading it.</summary>
    private static bool FailedOnContent(Exception ex) =>
        FileBounds.DescribesContent(ex) && ex.InnerException is not OutOfMemoryException;

    /// <summary>
    /// The items of one source's read, a failure on its content rethrown as an
    /// <see cref="UnreadableSourceException"/> naming it. Only the READ is attributed: the caller's own
    /// work on an item happens outside the try, so a fault of the rewrite is never blamed on a file.
    /// </summary>
    private static IEnumerable<T> ReadingFrom<T>(MetricSegmentInfo source, IEnumerable<T> read)
    {
        using var items = read.GetEnumerator();
        while (true)
        {
            bool more;
            try { more = items.MoveNext(); }
            catch (Exception ex) when (FailedOnContent(ex)) { throw new UnreadableSourceException(source, ex); }
            if (!more) yield break;
            yield return items.Current;
        }
    }

    /// <summary>Takes <paramref name="source"/> out of every later rewrite, and says so once.</summary>
    private void QuarantineFromRewrites(MetricSegmentInfo source, Exception fault)
    {
        if (_rewriteQuarantine.Add(source.FilePath))
            LogSourceQuarantined(_logger, fault, source.FilePath, source.MetricName);
    }

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Metric file {File} of '{Metric}' will not decode — left on disk and out of compaction and rollup for the life of this process "
                + "(a restart meets it once more); retention removes it as usual")]
    private static partial void LogSourceQuarantined(ILogger logger, Exception exception, string file, string metric);

    /// <summary>
    /// The rollup's transform of one series' gathered points: ordered by timestamp, then
    /// <see cref="Downsample"/>d into <paramref name="bucketSize"/> buckets. What reaches the
    /// <c>.mts</c> files a rollup writes — <c>MetricDownsampleGoldenTests</c> pins it.
    ///
    /// <para>The order is a STABLE sort by timestamp, as <c>OrderBy</c> was: equal timestamps keep
    /// the order the sources were read in, which decides the last bit of a gauge's average and
    /// which of two equal counter points a bucket keeps. The gathered list is already in order
    /// whenever the series lives in one source file (the common case — the writer emits sorted
    /// points), and then nothing is copied at all; otherwise a copy is sorted and the caller's list
    /// is left as it was, as the LINQ chain left it.</para>
    /// </summary>
    internal static List<MetricDataPoint> RollupPoints(List<MetricDataPoint> pts, TimeSpan bucketSize, MetricKind kind) =>
        Downsample(IsSortedByTimestamp(CollectionsMarshal.AsSpan(pts)) ? pts : StableSortedByTimestamp(pts), bucketSize, kind);

    private static bool IsSortedByTimestamp(ReadOnlySpan<MetricDataPoint> pts)
    {
        for (int i = 1; i < pts.Length; i++)
            if (pts[i].TimestampUnixNano < pts[i - 1].TimestampUnixNano) return false;
        return true;
    }

    /// <summary>
    /// A copy of <paramref name="pts"/> ordered by timestamp, ties in input order — the order
    /// <c>OrderBy</c> gives. (timestamp, input index) pairs are unique, so an unstable sort of
    /// them IS the stable order; the pair array is rented.
    /// </summary>
    private static List<MetricDataPoint> StableSortedByTimestamp(List<MetricDataPoint> pts)
    {
        var src  = CollectionsMarshal.AsSpan(pts);
        var keys = ArrayPool<(long Ts, int Index)>.Shared.Rent(src.Length);
        try
        {
            for (int i = 0; i < src.Length; i++) keys[i] = (src[i].TimestampUnixNano, i);
            Array.Sort(keys, 0, src.Length);
            var sorted = new List<MetricDataPoint>(src.Length);
            for (int i = 0; i < src.Length; i++) sorted.Add(src[keys[i].Index]);
            return sorted;
        }
        finally { ArrayPool<(long, int)>.Shared.Return(keys); }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The hot tier's and the exemplar ring's filter: no matchers (null OR empty) match
    /// everything WITHOUT looking at the labels — which is why an empty filter never reached the
    /// repeated-key throw here and still does not — and anything else is
    /// <see cref="MetricReader.MatchesLabels"/>, the scan the cold reader uses.
    /// </summary>
    private static bool MatchesLabels(
        LabelSet labels,
        IReadOnlyDictionary<string, string>? matchers) =>
        matchers is null || matchers.Count == 0 || MetricReader.MatchesLabels(labels, matchers);

    /// <summary>
    /// Type-aware downsample into fixed time buckets:
    /// <list type="bullet">
    ///   <item>Counter / Histogram (cumulative): take the LAST point in each bucket so the
    ///   monotonic cumulative series — and the bucket-count snapshot — are preserved for
    ///   later rate/quantile computation. Averaging would corrupt them.</item>
    ///   <item>Gauge: the average within the bucket, weighted by the samples each point stands for, with their
    ///   number, total, minimum and maximum (<see cref="GaugePoint"/>).</item>
    /// </list>
    ///
    /// <para><b>One forward pass, and the answer the LINQ chain gave, to the bit.</b> It was
    /// <c>GroupBy</c> + <c>Select</c> + an inner <c>OrderBy</c> + <c>Last</c> / <c>Average</c> /
    /// <c>Sum</c> + <c>OrderBy</c> + <c>ToList</c> — five iterators, a grouping per bucket and a
    /// list per series, on every stepped query and every rollup. What each link decided, and what
    /// stands in for it here (<c>MetricDownsampleGoldenTests</c> pins every line):</para>
    /// <list type="bullet">
    /// <item>the key is <c>ts / b * b</c>, truncating toward zero, and a step under a millisecond
    /// divides by zero on the first point (never on empty input) — the same expression;</item>
    /// <item>counter / histogram keep the greatest timestamp, the LATER of equal greatest ones
    /// (<c>OrderBy</c> is stable, then <c>Last</c>) — a <c>&gt;=</c> in input order;</item>
    /// <item><c>Average</c> seeds its sum with the first value and adds the rest in input order,
    /// <c>Sum</c> seeds with +0.0 (a lone -0.0 averages to -0.0 and sums to +0.0), and the long sum
    /// is <c>checked</c> — the same seeds, the same order, the same <c>checked</c>;</item>
    /// <item>buckets come out in key order — which a sorted input (every caller's: the hot tier,
    /// the files, the rollup's sort) already is, so the pass emits them as it closes them. Input
    /// whose keys go backwards takes <see cref="DownsampleUnsorted"/>, which groups by a stable
    /// sort on the key so each bucket still sees its points in input order.</item>
    /// </list>
    /// </summary>
    internal static List<MetricDataPoint> Downsample(
        IReadOnlyList<MetricDataPoint> points,
        TimeSpan step,
        MetricKind kind)
    {
        long bucketNanos = (long)step.TotalMilliseconds * 1_000_000L;
        bool takeLast    = kind is MetricKind.Counter or MetricKind.Histogram;
        if (points.Count == 0) return [];

        MetricDataPoint[]? rented = null;
        ReadOnlySpan<MetricDataPoint> all;
        if (points is List<MetricDataPoint> list) all = CollectionsMarshal.AsSpan(list);
        else if (points is MetricDataPoint[] array) all = array;
        else
        {
            rented = ArrayPool<MetricDataPoint>.Shared.Rent(points.Count);
            for (int i = 0; i < points.Count; i++) rented[i] = points[i];
            all = rented.AsSpan(0, points.Count);
        }

        try
        {
            // Sized to the buckets the span can hold, when the ends say so; never above the point
            // count, which is the most buckets there can be. The span is taken UNSIGNED: two keys
            // more than long.MaxValue apart (an OTLP timestamp with its top bit set is a long at or
            // below -7.5e18, and ingest refuses only future ones) wrap a signed difference negative,
            // and a negative capacity threw where GroupBy had answered. last >= first, so the
            // unsigned difference is the true one.
            long firstKey = all[0].TimestampUnixNano / bucketNanos * bucketNanos;
            long lastKey  = all[^1].TimestampUnixNano / bucketNanos * bucketNanos;
            int  capacity = all.Length;
            if (bucketNanos > 0 && lastKey >= firstKey)
            {
                ulong buckets = unchecked((ulong)(lastKey - firstKey)) / (ulong)bucketNanos;
                if (buckets < (ulong)all.Length) capacity = (int)buckets + 1;
            }

            var result = new List<MetricDataPoint>(Math.Min(capacity, all.Length));
            int start = 0;
            long key  = firstKey;
            for (int i = 1; i <= all.Length; i++)
            {
                long next = i < all.Length ? all[i].TimestampUnixNano / bucketNanos * bucketNanos : 0;
                if (i < all.Length && next == key) continue;
                if (i < all.Length && next < key) return DownsampleUnsorted(all, bucketNanos, takeLast);

                result.Add(Reduce(all[start..i], key, takeLast));
                start = i;
                key   = next;
            }
            return result;
        }
        finally
        {
            if (rented is not null) ArrayPool<MetricDataPoint>.Shared.Return(rented, clearArray: true);
        }
    }

    /// <summary>
    /// One bucket's points, in input order, reduced by the kind's rule. See <see cref="Downsample"/>.
    ///
    /// <para><b>A NaN or ±Infinity value is no measurement here either</b> (#92), as in every reducer
    /// of <c>MetricAggregator</c>: a gauge averages its FINITE values, and a counter or a histogram
    /// takes its latest point with a finite value (a cumulative snapshot, so an earlier one of the
    /// same bucket loses nothing — the next step's delta carries the rest). A bucket with no finite
    /// value answers NaN — null on the wire, a gap — as its latest point did. Folded in, one NaN made
    /// the gauge's whole bucket NaN and a counter bucket ending on one NaN, in every stepped read
    /// (the Metrics page always sends a step: one bad sample blanked ~7 minutes of a 24-hour chart)
    /// and in the 5-minute and 1-hour rollups — which then delete the raw file, so the bucket's
    /// finite samples were gone for good. On finite buckets every value is what it was, to the bit.</para>
    /// </summary>
    private static MetricDataPoint Reduce(ReadOnlySpan<MetricDataPoint> bucket, long key, bool takeLast)
    {
        if (takeLast)
        {
            // The latest point with a finite value (the later of equal timestamps, as before); the
            // latest point outright when none has one.
            int best = -1, latest = 0;
            for (int i = 0; i < bucket.Length; i++)
            {
                if (i > 0 && bucket[i].TimestampUnixNano >= bucket[latest].TimestampUnixNano) latest = i;
                if (double.IsFinite(bucket[i].Value)
                    && (best < 0 || bucket[i].TimestampUnixNano >= bucket[best].TimestampUnixNano)) best = i;
            }
            ref readonly var last = ref bucket[best >= 0 ? best : latest];
            return new MetricDataPoint
            {
                TimestampUnixNano = key,
                Value             = last.Value,
                Count             = last.Count,
                Sum               = last.Sum,
                BucketCounts      = last.BucketCounts,
            };
        }

        long   samples = 0;
        double total = 0, min = 0, max = 0;
        for (int i = 0; i < bucket.Length; i++)
        {
            ref readonly var p = ref bucket[i];
            if (!double.IsFinite(p.Value)) continue;
            double pTotal = p.Count > 0 ? p.Sum : p.Value;
            long   pSamples = p.Count > 0 ? p.Count : 1L;
            double pMin, pMax;
            if (p.BucketCounts is { Length: 2 } bc)
            {
                pMin = BitConverter.Int64BitsToDouble(bc[0]);
                pMax = BitConverter.Int64BitsToDouble(bc[1]);
            }
            else
            {
                pMin = p.Value;
                pMax = p.Value;
            }
            if (samples == 0) { total = pTotal; min = pMin; max = pMax; }
            else
            {
                total += pTotal;
                min    = Math.Min(min, pMin);
                max    = Math.Max(max, pMax);
            }
            samples = checked(samples + pSamples);
        }
        return samples == 0
            ? new MetricDataPoint { TimestampUnixNano = key, Value = double.NaN }   // no finite value: NaN (null)
            : GaugePoint.Of(key, samples, total, min, max);
    }

    /// <summary>
    /// The general case of <see cref="Downsample"/>, for input whose bucket keys go backwards —
    /// which no caller in this engine produces, and which must still answer what <c>GroupBy</c>
    /// answered: buckets in key order, each reducing its points in INPUT order. A stable sort on
    /// (key, input index) gives exactly that grouping. The pair array is rented.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<MetricDataPoint> DownsampleUnsorted(ReadOnlySpan<MetricDataPoint> all, long bucketNanos, bool takeLast)
    {
        var order  = ArrayPool<(long Key, int Index)>.Shared.Rent(all.Length);
        var bucket = ArrayPool<MetricDataPoint>.Shared.Rent(all.Length);
        try
        {
            for (int i = 0; i < all.Length; i++) order[i] = (all[i].TimestampUnixNano / bucketNanos * bucketNanos, i);
            Array.Sort(order, 0, all.Length);

            var result = new List<MetricDataPoint>(all.Length);
            int start  = 0;
            for (int i = 1; i <= all.Length; i++)
            {
                if (i < all.Length && order[i].Key == order[start].Key) continue;
                int n = i - start;
                for (int j = 0; j < n; j++) bucket[j] = all[order[start + j].Index];
                result.Add(Reduce(bucket.AsSpan(0, n), order[start].Key, takeLast));
                start = i;
            }
            return result;
        }
        finally
        {
            ArrayPool<(long, int)>.Shared.Return(order);
            ArrayPool<MetricDataPoint>.Shared.Return(bucket, clearArray: true);
        }
    }

    /// <summary>
    /// The cold scan failed AS A WHOLE (#94) — the directory could not be listed, the segment list
    /// could not be published — so the cold tier holds none of what was on disk (a file that fails
    /// on its own is handled inside the scan), and nothing will scan again before a restart. The
    /// engine still completes <see cref="ColdLoadCompleted"/>, so every reader goes on answering from
    /// the hot tier and whatever flushes have published since — and the store says it is
    /// <see cref="QueryAvailability.Degraded"/>, which the alert evaluator skips rather than reading
    /// a missing window as a quiet one. Said once, as an Error, naming both.
    /// </summary>
    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error,
        Message = "The cold metric segment scan of {DataDirectory} failed: the segments on disk are not served until a "
                + "restart, and metric queries answer from the hot tier and what has been flushed since. The metric "
                + "store reports itself Degraded until then, and metric ALERT RULES are not evaluated on that partial "
                + "data (unless Ameto:Alerts:EvaluateOnDegradedStore is set): a missing window would read as a quiet "
                + "one. Restart once the cause is fixed")]
    private static partial void LogColdScanFailed(ILogger logger, Exception exception, string dataDirectory);

    /// <summary>
    /// Test seam: an engine constructed while this holds an exception throws it from its cold scan,
    /// before the directory is listed — the scan failing as a whole, which nothing else produces on
    /// demand. An <see cref="AsyncLocal{T}"/>, which the constructor's <c>Task.Run</c> carries into
    /// the flush loop, so it reaches only the engines the setting test constructs. Null in production.
    /// </summary>
    internal static readonly AsyncLocal<Exception?> FailColdScanForTest = new();

    /// <summary>
    /// The cold scan's read of one file's header, and the pause between its attempts at a file it
    /// could not reach, as a seam (#108) — the metric WAL upgrade's <c>UpgradeIo</c> is the model: a
    /// test fails one file's read the way a busy disk does and waits for nothing. Production uses
    /// <see cref="Default"/>.
    /// </summary>
    internal sealed class ColdScanIo
    {
        public static readonly ColdScanIo Default = new();

        public Func<string, MetricSegmentInfo> ReadSegmentInfo { get; init; } = MetricReader.ReadSegmentInfo;
        public Action<TimeSpan>                Wait            { get; init; } = static d => Thread.Sleep(d);
    }

    /// <summary>
    /// Test seam: the <see cref="ColdScanIo"/> of the engines constructed while this holds one. An
    /// <see cref="AsyncLocal{T}"/>, which the constructor's <c>Task.Run</c> carries into the flush loop,
    /// so it reaches only the engines the setting test constructs. Null in production.
    /// </summary>
    internal static readonly AsyncLocal<ColdScanIo?> ColdScanIoForTest = new();

    /// <summary>
    /// The pauses between the scan's attempts at a file it could not reach: six attempts over
    /// ~0.8 s — the metric WAL upgrade's schedule (#105), and for the same reason: long enough for an
    /// antivirus scanner or a backup agent to let go of a file, short enough that one that never
    /// lets go costs the start less than a second.
    /// </summary>
    private static readonly TimeSpan[] ColdReadRetryDelays =
    [
        TimeSpan.FromMilliseconds(25), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(400),
    ];

    /// <summary>
    /// What one scan may spend waiting on such files, IN ALL — the trace scan's figure, for the
    /// trace scan's reason: per file the pauses look cheap and are not, and forty files a backup
    /// agent holds would keep every metric alert in Loading for half a minute. Past it, a file that
    /// cannot be reached gets one attempt.
    /// </summary>
    private static readonly TimeSpan ColdReadRetryBudget = TimeSpan.FromSeconds(2);

    /// <summary>What the cold scan may conclude about a file whose header it could not read (#108).</summary>
    private enum ColdReadFault : byte
    {
        /// <summary>
        /// <see cref="FileNotFoundException"/>: listed, and gone by the time it was opened. There is
        /// nothing to load and nothing to delete.
        /// </summary>
        Gone,

        /// <summary>
        /// <see cref="NewerMetricFormatException"/>: written in a format newer than this build reads —
        /// the file a rollback meets (#119 review). NOT damage: kept on disk, untouched, out of the
        /// catalog, with an Error; and not a load left unfinished either, so the store is not
        /// Degraded by it — it is what the disk holds for this build until a build that reads it runs.
        /// </summary>
        Newer,

        /// <summary>
        /// <see cref="InvalidDataException"/> or <see cref="EndOfStreamException"/> — what
        /// <see cref="MetricReader.ReadSegmentInfo"/> throws on BYTES it refuses: a v1 file (no bucket
        /// data), a foreign or torn one. Deleted, as every unreadable file used to be.
        /// </summary>
        Damaged,

        /// <summary>
        /// Anything else: a sharing violation (an antivirus, a backup agent), a network share that
        /// dropped, too many open files, access denied, the data directory itself gone. None of it is
        /// a word about the file's contents, so the file is kept, and read at the next start.
        /// </summary>
        Unreachable,
    }

    /// <summary>
    /// The verdict on a failed header read. An ALLOW-LIST for deletion: only the two exceptions that
    /// describe the bytes condemn a file, so an exception nobody foresaw keeps it — the cost of being
    /// wrong that way is a file read again at the next start, the cost of being wrong the other way
    /// was a segment gone for good (#108). Ordered by type, not by base class:
    /// <see cref="EndOfStreamException"/> and <see cref="FileNotFoundException"/> ARE
    /// <see cref="IOException"/>s, so "is it an IOException" would keep a torn file for ever and call
    /// a vanished one busy. A missing DIRECTORY is not a missing file: the engine never removes its
    /// data directory, so its absence is the volume, not the data. And a NEWER format is not damage:
    /// <see cref="NewerMetricFormatException"/> is deliberately not an <see cref="InvalidDataException"/>,
    /// so no order of these arms can route it to Damaged — and were its own arm lost, it would fall to
    /// Unreachable: kept, never deleted.
    /// </summary>
    private static ColdReadFault ClassifyColdReadFault(Exception ex) => ex switch
    {
        FileNotFoundException                        => ColdReadFault.Gone,
        NewerMetricFormatException                   => ColdReadFault.Newer,
        InvalidDataException or EndOfStreamException => ColdReadFault.Damaged,
        _                                            => ColdReadFault.Unreachable,
    };

    /// <summary>
    /// A file in a newer format than this build reads (#119 review): kept, untouched, out of the
    /// catalog. An Error, because its points are not served — but not Degraded: no restart of this
    /// build changes it, and holding every metric alert rule until a roll-forward would be the cost.
    /// </summary>
    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error,
        Message = "Metric segment {File} was written in .mts format v{Version}, newer than this build reads: it is left "
                + "on disk untouched — deleting it would destroy points a build that knows the format can read — and its "
                + "points are not served until this node runs such a build")]
    private static partial void LogNewerColdSegment(ILogger logger, Exception exception, string file, int version);

    /// <summary>
    /// A file the scan could not reach through its retries (#108): left on disk, out of this run's
    /// cold tier, and the store <see cref="QueryAvailability.Degraded"/> until a restart reads it.
    /// One Error per such file, naming it.
    /// </summary>
    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error,
        Message = "Metric segment {File} could not be read at startup after {Attempts} attempt(s), for a reason that is "
                + "not its contents: it is left on disk, not deleted, and is read at the next start. Until then its points "
                + "are not served: the metric store reports itself Degraded, and metric ALERT RULES are not evaluated on "
                + "the partial data (unless Ameto:Alerts:EvaluateOnDegradedStore is set). Restart once whatever holds the "
                + "file has let go of it; if a restart names the same file again, the failure is not transient — check "
                + "the file's permissions and its volume, or move it aside")]
    private static partial void LogColdSegmentUnreachable(ILogger logger, Exception exception, string file, int attempts);

    /// <summary>
    /// One listed file's header — or null, the file not loaded, with what happens to it decided by
    /// what the failure says (<see cref="ClassifyColdReadFault"/>). A file that cannot be REACHED is
    /// tried again after each of <see cref="ColdReadRetryDelays"/> while
    /// <paramref name="retryTicksLeft"/> lasts: most of what lands there clears by itself, and a file
    /// that stays out makes the store Degraded until a restart. The LAST attempt's failure is the
    /// verdict, so a file held open while its deleter finished (on Windows a delete-pending file
    /// refuses an open with access denied) ends as Gone, not as a store Degraded over nothing.
    /// </summary>
    private MetricSegmentInfo? ReadColdSegmentInfo(string file, ColdScanIo io, ref long retryTicksLeft)
    {
        for (int attempt = 1; ; attempt++)
        {
            Exception fault;
            try
            {
                var info = io.ReadSegmentInfo(file);
                if (attempt > 1)
                    _logger.LogWarning("Metric segment {File} could not be read at first and was read on attempt {Attempt}",
                                       file, attempt);
                return info;
            }
            catch (Exception ex) { fault = ex; }

            switch (ClassifyColdReadFault(fault))
            {
                case ColdReadFault.Gone:
                    _logger.LogWarning(fault, "Metric segment {File} was gone by the time the cold scan opened it — nothing to load", file);
                    return null;

                case ColdReadFault.Newer:
                    LogNewerColdSegment(_logger, fault, file, ((NewerMetricFormatException)fault).Version);
                    return null;

                case ColdReadFault.Damaged:
                    // v1 files (no bucket data) are incompatible with the v2 format — delete them.
                    _logger.LogWarning(fault, "Unreadable metric segment {File} — deleting (likely format v1)", file);
                    try { File.Delete(file); } catch { /* best effort */ }
                    return null;

                default:
                    if (attempt <= ColdReadRetryDelays.Length && retryTicksLeft > 0)
                    {
                        long wait = Math.Min(ColdReadRetryDelays[attempt - 1].Ticks, retryTicksLeft);
                        retryTicksLeft -= wait;
                        io.Wait(TimeSpan.FromTicks(wait));
                        continue;
                    }
                    // Before the scan completes the load: the store goes from Loading to Degraded.
                    Volatile.Write(ref _coldScanShort, 1);
                    LogColdSegmentUnreachable(_logger, fault, file, attempt);
                    return null;
            }
        }
    }

    private void LoadColdSegments()
    {
        if (FailColdScanForTest.Value is { } fail) throw fail;
        var io = ColdScanIoForTest.Value ?? ColdScanIo.Default;

        var sw = System.Diagnostics.Stopwatch.StartNew();

        // No *.mts.tmp sweep here, deliberately — see the constructor. This method runs in the
        // flush loop with ingest already live, so the files a wildcard would match include the
        // ones a concurrent flush has open.

        // A file that fails is no longer deleted whatever the failure (#108): deleting was the v1
        // migration path, and it took a segment held open for a moment by an antivirus, or read
        // through a share that blinked, along with the v1 files — for good, at a start. Only a
        // failure that says the BYTES are wrong deletes; one that says nothing about them keeps the
        // file for the next start, and a file a NEWER build wrote is kept for the build that reads
        // it (#119 review). See ReadColdSegmentInfo.
        var  loaded         = new List<MetricSegmentInfo>();
        long retryTicksLeft = ColdReadRetryBudget.Ticks;
        foreach (var file in Directory.EnumerateFiles(_dataDir, "*.mts").OrderBy(f => f))
            if (ReadColdSegmentInfo(file, io, ref retryTicksLeft) is { } info) loaded.Add(info);

        // Runs in the background, so flushes may already have registered new
        // segments — merge, don't overwrite (dedup by path).
        if (!TryEnterColdWrite()) return;   // disposed before the background scan finished
        try
        {
            var known = new HashSet<string>(_coldSegments.Select(s => s.FilePath), StringComparer.Ordinal);
            _coldSegments.InsertRange(0, loaded.Where(s => !known.Contains(s.FilePath)));
        }
        finally { _coldLock.ExitWriteLock(); }

        _logger.LogInformation("Loaded {Count} cold metric segments in {Ms} ms", loaded.Count, sw.ElapsedMilliseconds);
        SeedCatalogFromCold(loaded);
    }

    /// <summary>
    /// Rebuilds the in-memory metric catalog from cold segments on startup so the
    /// Explore catalog / Overview detection work immediately after a restart, instead
    /// of staying blank until the next live export repopulates metadata.
    ///
    /// <para><b>Identities from the file, the time from its header</b> (#94). This decoded every
    /// point of every series of every <c>.mts</c> — every file of the retention window, at every
    /// start — to take one timestamp per series, its last point's, and fold it into the METRIC's
    /// <see cref="MetricMeta.LastSeenMs"/> as a maximum. Per file that maximum is the header's
    /// <see cref="MetricSegmentInfo.MaxNano"/>, exactly: every writer of the format — v3's and the
    /// one v2 writer there ever was — sets it to the greatest of its series' last points, taken
    /// from the very lists it then writes, oldest first; a series with no points used the header
    /// already; and the millisecond is the same one (v3 stores <c>ns / 1e6</c> and reads back
    /// <c>ms x 1e6</c>, whose <c>/ 1e6</c> is the header's <c>/ 1e6</c>). So the series are read
    /// for what only they carry — kind, unit, labels, in the same order, for the same
    /// last-wins and first-N rules — and their bounds and points are walked past, not built
    /// (<see cref="MetricReader.ReadIdentities"/>). <c>MetricCatalogSeedTests</c> holds the catalog
    /// to the one the full decode builds. The one difference is a file torn inside its points: the
    /// full decode stopped at the torn series, this reads the identities past it.</para>
    ///
    /// <para><b>What it trusts</b> (#106 review, F5): the header's <c>MaxNano</c>, for every series of the
    /// file, where it used to read each series' own last point. A v3 file carries no checksum, so a
    /// damaged header now moves <see cref="MetricMeta.LastSeenMs"/> where the points would not have —
    /// display only (the catalog's "last seen"), and the same field queries and retention already
    /// trust for the file's range.</para>
    /// </summary>
    private void SeedCatalogFromCold(List<MetricSegmentInfo> segments)
    {
        int seeded = 0;
        foreach (var seg in segments)
        {
            long lastMs = seg.MaxNano / 1_000_000L;
            try
            {
                foreach (var s in MetricReader.ReadIdentities(seg.FilePath))
                {
                    var meta = _meta.GetOrAdd(s.Name, static (_, cap) => new MetricMeta(cap), _maxTrackedSeriesPerMetric);
                    meta.Kind = s.Kind;
                    if (!string.IsNullOrEmpty(s.Unit)) meta.Unit = s.Unit;
                    if (lastMs > meta.LastSeenMs) meta.LastSeenMs = lastMs;
                    ReadOnlySpan<string> kv = s.Labels.Interleaved;
                    for (int i = 0; i < kv.Length; i += 2)
                    {
                        if (!IsLastOfItsRun(kv, i)) continue;   // a stored repeated key: see IsLastOfItsRun
                        var values = meta.LabelValues.GetOrAdd(kv[i], static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
                        if (values.Count < _maxLabelValuesPerKey) values.TryAdd(kv[i + 1], 0);
                    }
                    meta.AddSeries(s.Labels.GetHashCode());
                    seeded++;
                }
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Catalog seed failed for {File}", seg.FilePath); }
        }
        if (seeded > 0) _logger.LogInformation("Seeded metric catalog with {Count} series from cold segments", seeded);
    }

    public ValueTask DisposeAsync()
    {
        // Idempotent: this engine is disposed more than once at host shutdown —
        // the DI container disposes the singleton IAsyncDisposable, and
        // MetricStorageHostedService additionally calls DisposeAsync from both
        // StopAsync and its own DisposeAsync. Cancelling/disposing the CTS twice
        // throws ObjectDisposedException, so only the first caller tears down.
        //
        // The others WAIT for it. Returning on the exchange made every guarantee below true
        // for the caller that won it and for nobody else, and the three calls are not always
        // a sequence: StopAsync discards its CancellationToken and this method has no timeout
        // of its own, so when the host's shutdown timeout elapses it stops waiting on
        // StopAsync and goes on to dispose the container — a second, CONCURRENT call, which
        // returned in microseconds and let the process exit on top of a running flush.
        return _teardown.Run(ref _disposed, DisposeCoreAsync);
    }

    /// <summary>
    /// The teardown. A wait of it that cannot be set up — out of memory, past the owner builder's tries — ends neither it
    /// nor the waiting: what it waited for is polled for (<see cref="SharedTeardown.Poll"/>), and the log is closed only then.
    /// From there on its finallys are skipped (<see cref="OwnerAsync"/>'s remarks), so the lock sections that
    /// close the store are in methods of their own (<see cref="DropShedRegistration"/>, <see cref="CloseAtShutdown"/>), and
    /// no lock, using or other finally stands in this method's own body (a fact holds it to that).
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task DisposeCoreAsync()
    {
        DropShedRegistration();

        _cts.Cancel();
        Exception? notSetUp = null;
        try { await Task.WhenAll(_flushTask, _rollupTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
        catch (Exception ex) { notSetUp = ex; }
        if (notSetUp is not null)
        {
            SharedTeardown.Poll(_flushTask);
            SharedTeardown.Poll(_rollupTask);
            try { _logger.LogError(notSetUp, "Metric shutdown could not set up its wait for the background loops; they have ended since, and the teardown goes on"); }
            catch (Exception) { /* the line is lost; the teardown is not */ }
        }
        // Everything below this line is the teardown itself — the ingest fence, the log's
        // close, the locks — and a background loop that faulted must not be able to skip
        // it. Catching only the cancellation let one exception out of the flush loop take
        // the whole sequence with it, and the host's other two disposers returned all the same,
        // believing the engine was down, with the log still mapped and the OTLP door still open.
        // The line itself may not throw past this point either (#137).
        if ((_flushTask.Exception ?? _rollupTask.Exception)?.InnerException is { } fault)
        {
            try { _logger.LogError(fault, "Metric background loop faulted before shutdown"); }
            catch (Exception) { /* the line is lost; the teardown is not */ }
        }

        // Threshold flushes are scheduled off the ingest path, so they are in neither loop
        // and used to outlive shutdown entirely. Ingest keeps scheduling them throughout
        // this — the engine is disposed by MetricStorageHostedService.StopAsync, hosted
        // services stop in reverse registration order, and Kestrel can still be serving
        // /otlp/v1/metrics for all of it — and ONE drain covers them, because _disposed
        // was set above and a flush is registered before its body can run (see
        // ScheduleThresholdFlush). For any flush: either this snapshot holds it and awaits
        // it, or it was registered after the snapshot, hence after _disposed, and its body
        // returns before reaching a lock, the log or the disk. There is no third case.
        //
        // StorageEngine.DisposeAsync drains twice for a reason that does not carry over:
        // it FLUSHES between its two calls, and that flush can schedule more work. Two
        // back-to-back calls would close only the window between them, which is empty.
        //
        // How the drain ended is read off its task. Its await throws only when it cannot be set up (out of memory): the
        // drain is then polled for, and said. A drain that failed before its own wait — the list of the flushes could not
        // be taken — waited for nothing, and the close went on under a flush still writing, with no line (#178's road):
        // the flushes under way are waited for by their count instead, and that is said too.
        Exception? notStarted = null;
        Task? drain = null;
        try
        {
            drain = DrainThresholdFlushesAsync();
            await drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        catch (Exception ex)
        {
            if (drain is null) notStarted = ex;   // the count below stands in for it, and its line says this
            else
            {
                SharedTeardown.Poll(drain);
                try { _logger.LogError(ex, "Metric shutdown could not set up its wait for the drain of the threshold flushes; it has ended since, and the teardown goes on"); }
                catch (Exception) { /* the line is lost; the teardown is not */ }
            }
        }
        if (drain is not { IsCompletedSuccessfully: true })
            WaitThresholdFlushesOutByCount(notStarted ?? drain?.Exception?.InnerException);

        // For threshold flushes this is now exact: one already running was waited for above,
        // and one that registers from here on returns without touching anything.
        CloseAtShutdown();
    }

    /// <summary>
    /// The teardown's first step, so the pressure loop cannot start a sweep or schedule a flush against an engine that is
    /// on its way down. The registry's weak reference is a backstop for a registrant that was dropped without this; it is
    /// not the mechanism. A method of its own, as its lock is a finally (<see cref="DisposeCoreAsync"/>).
    /// </summary>
    private void DropShedRegistration()
    {
        lock (_shedLock)
        {
            _shedRegistration?.Dispose();
            _shedRegistration = null;
        }
    }

    /// <summary>
    /// The drain's stand-in when it waited for nothing (<see cref="DisposeCoreAsync"/>): every threshold flush past its gate
    /// is counted with nothing allocated (<see cref="_thresholdFlushesPastGate"/>), and waited for by that count. One that
    /// passes its gate from now on finds the store disposed and turns back. The count does not fall for a flush whose
    /// finallys were skipped — out of memory past its builder's tries (<see cref="OwnerTaskMethodBuilder"/>) — but that
    /// flush's task has ended, and its entry has left the flushes in flight (<see cref="_inFlightFlushes"/>): the wait
    /// ends on either, and an empty list is read without allocating. It waits for ever only when one flush lost both,
    /// its count and its entry. No budget of its own, as the drain has none.
    /// </summary>
    private void WaitThresholdFlushesOutByCount(Exception? failure)
    {
        while (Volatile.Read(ref _thresholdFlushesPastGate) != 0 && !_inFlightFlushes.IsEmpty) Thread.Sleep(10);
        try { _logger.LogError(failure, "Metric shutdown could not take the list of the threshold flushes to wait for; it waited for the ones under way by their count, and the teardown goes on"); }
        catch (Exception) { /* the line is lost; the teardown is not */ }
    }

    /// <summary>The teardown's last step: ingest, the log and the cold tier, in that order.</summary>
    private void CloseAtShutdown()
    {
        // Shut the door on ingest, and wait for the callers already through it. Ingest is
        // ungated for the whole shutdown up to this line, deliberately: the log is open
        // until a few instructions below, so a point arriving during the final flush is
        // still written and still replayed, and refusing it early would turn a point that
        // survives into one that does not.
        //
        // What it must not do is keep accepting points once the log is gone. Ingest holds
        // the snapshot lock shared across a WHOLE batch — an OTLP request — and taking it
        // exclusively here is what makes "no Append is in flight" true rather than likely:
        // ReaderWriterLockSlim.Dispose does NOT throw for a read lock held on another
        // thread (it inspects the calling thread's counts and the global waiter counts),
        // so without this fence the unmapping below happened underneath a live batch,
        // every remaining Append hit `if (_disposed) return;` and the caller was told its
        // points had landed. Measured at ~48 000 points per shutdown under load, silently.
        _snapshotLock.EnterWriteLock();
        try { Volatile.Write(ref _ingestClosed, 1); }
        finally { _snapshotLock.ExitWriteLock(); }

        // The log first: nothing durable depends on the locks, and disposing a
        // ReaderWriterLockSlim throws if a thread happens to be WAITING on it, which must
        // not be able to skip the unmap. After the loop's final flush, which commits it.
        _wal.Dispose();
        _cts.Dispose();

        // The cold tier closes behind a FENCE, and the lock is not disposed — see the note
        // on _coldClosed for what disposing it did to a query that was holding or waiting on
        // it while Kestrel was still serving. Taken exclusively so that every reader is
        // either already finished or has yet to start, and the ones yet to start answer
        // empty.
        _coldLock.EnterWriteLock();
        try { Volatile.Write(ref _coldClosed, 1); }
        finally { _coldLock.ExitWriteLock(); }

        // _snapshotLock is deliberately NOT disposed. Its only two users are Ingest and
        // FlushHotTierAsync; both are shut above, and the gate turns a late ingest away by
        // itself, so disposal would buy nothing — while costing something real, because a
        // reader released by the ExitWriteLock a few lines up is still counted as waiting
        // until it wakes, and Dispose throws SynchronizationLockException on a waiter. Its
        // wait handles are finalizable and this engine is a process-lifetime singleton.
    }

    /// <summary>
    /// Waits for every threshold flush registered as of this call. How each ended is not this wait's to say: a flush's
    /// failure is said by the flush (<see cref="ScheduleThresholdFlush"/>). Its await throws only when it cannot be set up
    /// (out of memory), and the flushes are then polled for and that is said — it used to be logged as a flush that had
    /// failed. A list that cannot be taken fails this drain before any wait (<see cref="DisposeCoreAsync"/>).
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task DrainThresholdFlushesAsync()
    {
        OnThresholdDrainForTest?.Invoke();
        var pending = _inFlightFlushes.Keys.ToArray();
        if (pending.Length == 0) return;
        try { await Task.WhenAll(pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
        catch (Exception ex)
        {
            foreach (var flush in pending) SharedTeardown.Poll(flush);
            try { _logger.LogError(ex, "Metric shutdown could not set up its wait for the threshold flushes; they have ended since, and the teardown goes on"); }
            catch (Exception) { /* the line is lost; the teardown is not */ }
        }
    }

    // ── IRetentionTarget ──────────────────────────────────────────────────────

    public string RetentionKey => "metrics";

    /// <summary>Last TTL retention pruned with — bounds the 1-h merge window (default 7 days).</summary>
    private long _lastPruneTtlTicks = TimeSpan.FromDays(7).Ticks;

    public Task<int> PruneAsync(TimeSpan ttl, CancellationToken ct = default)
    {
        // RetentionService holds this engine as an IRetentionTarget and is a hosted service of
        // its own, so its stop order against this one is a registration detail, not a guarantee.
        // Ungated, a prune that arrived after the teardown unlinked .mts files from a directory
        // this process had finished with — and did it through a lock the teardown had disposed.
        if (Volatile.Read(ref _disposed) != 0) return Task.FromResult(0);

        Interlocked.Exchange(ref _lastPruneTtlTicks, ttl.Ticks);
        Interlocked.Exchange(ref _retentionTtlTicks, ttl.Ticks);   // what a rewrite may now clip at (#125)
        var cutoffNano = RetentionCutoffNano(DateTimeOffset.UtcNow, ttl);

        List<MetricSegmentInfo> toDelete;
        if (!TryEnterColdWrite()) return Task.FromResult(0);
        try
        {
            toDelete = _coldSegments.Where(s => s.MaxNano < cutoffNano).ToList();
            foreach (var s in toDelete)
                _coldSegments.Remove(s);
        }
        finally { _coldLock.ExitWriteLock(); }

        foreach (var s in toDelete)
            try { File.Delete(s.FilePath); } catch { /* best effort */ }

        if (toDelete.Count > 0)
            _logger.LogInformation("Retention pruned {Count} metric file(s) older than {Days} days",
                toDelete.Count, (int)ttl.TotalDays);

        return Task.FromResult(toDelete.Count);
    }
}

// ── Internal helpers ──────────────────────────────────────────────────────────

internal readonly record struct SeriesKey(
    string    Name,
    MetricKind Kind,
    string    Unit,
    LabelSet  Labels);

/// <summary>
/// Fixed-capacity circular buffer of exemplars for one metric (newest overwrite oldest).
/// Exemplars are recent correlation hints, not durable history — which is what lets this be
/// lock-free.
///
/// <para><b>No monitor.</b> <see cref="Add"/> took a <c>lock</c> per exemplar, and every ingest
/// thread carrying exemplars for one instrument queued on it (measured 15.8 ns/add alone, 250
/// ns/add each at four threads). A writer now claims its slots with ONE <c>Interlocked.Add</c> on
/// a running sequence — one per run of same-metric exemplars in a batch, see
/// <see cref="AddRange"/> — and publishes each entry with a reference store. Slot = sequence mod
/// capacity. Two writers a whole lap apart can land on one slot in either order, so the ring may
/// keep the older of the two: for a sampling hint that is the same answer a slightly different
/// arrival order would have given.</para>
///
/// <para><b>No copy on read.</b> <c>Snapshot()</c> copied all of the ring (4 000 slots, 32 KB) per
/// <c>GET /exemplars</c> before the filter threw most of it away. Readers now walk the slots in
/// place through <see cref="Written"/> and <see cref="At"/>, newest first. A slot claimed but not
/// yet written reads as null (first lap) or as the entry a lap older, and a walk that a full lap
/// of writers overtakes sees newer entries in some slots — each slot is read once, so never one
/// entry twice.</para>
/// </summary>
internal sealed class ExemplarRing
{
    private readonly ExemplarSample?[] _buf;

    /// <summary>Exemplars ever claimed; the next one goes to <c>_next % capacity</c>.</summary>
    private long _next;

    public ExemplarRing(int capacity) => _buf = new ExemplarSample?[capacity];

    public int Capacity => _buf.Length;

    /// <summary>Sequence numbers handed out so far: the ring holds <c>[Written - Capacity, Written)</c>.</summary>
    public long Written => Volatile.Read(ref _next);

    /// <summary>The entry in sequence <paramref name="seq"/>'s slot, or null if none is there yet.</summary>
    public ExemplarSample? At(long seq) => Volatile.Read(ref _buf[(int)(seq % _buf.Length)]);

    public void Add(ExemplarSample s)
    {
        long seq = Interlocked.Increment(ref _next) - 1;
        Volatile.Write(ref _buf[(int)(seq % _buf.Length)], s);
    }

    /// <summary>Claims <paramref name="samples"/>.Length slots with one interlocked add and fills them in order.</summary>
    public void AddRange(ReadOnlySpan<ExemplarSample> samples)
    {
        if (samples.IsEmpty) return;
        long first = Interlocked.Add(ref _next, samples.Length) - samples.Length;

        // Only the last lap's worth can survive; writing the rest would be overwritten by this call.
        int skip = Math.Max(0, samples.Length - _buf.Length);
        for (int i = skip; i < samples.Length; i++)
            Volatile.Write(ref _buf[(int)((first + i) % _buf.Length)], samples[i]);
    }

    /// <summary>Every entry held, oldest sequence first. Tests and diagnostics.</summary>
    public void ForEach<TState>(TState state, Action<TState, ExemplarSample> visit)
    {
        long written = Written;
        for (long seq = Math.Max(0, written - _buf.Length); seq < written; seq++)
            if (At(seq) is { } s) visit(state, s);
    }
}

/// <summary>
/// In-memory metadata for one metric name. Survives hot-tier drains so the Explore
/// catalog stays complete. Cardinality is tracked as distinct label-set hashes (capped).
/// </summary>
internal sealed class MetricMeta
{
    /// <summary>
    /// Distinct label-set hashes this metric counts before cardinality stops rising. From
    /// <c>MetricsOptions.MaxTrackedSeriesPerMetric</c>, carried per instance because the engine
    /// that owns the catalog is what was configured — a static would make one host's setting the
    /// process's.
    /// </summary>
    private readonly int _maxTrackedSeries;

    public MetricMeta(int maxTrackedSeries) => _maxTrackedSeries = maxTrackedSeries;

    public MetricKind Kind        { get; set; }
    public string     Unit        { get; set; } = string.Empty;
    public long       LastSeenMs  { get; set; }

    /// <summary>label key → set of observed values (capped per key).</summary>
    public ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> LabelValues { get; } =
        new(StringComparer.Ordinal);

    // Cardinality tracking sits on the ingest hot path — it runs once per data point, on
    // every OTLP request, from every Kestrel thread at once. A HashSet behind a Monitor
    // serialised all of them on one lock per metric name, and a CPU profile of the stand
    // showed the contention (Monitor.Enter_Slowpath under MetricStorageEngine.Ingest).
    // The steady state is "this series was already seen" — exporters re-send the same
    // series every interval — so make that case a lock-free read and pay only for a
    // genuinely new series. Count is tracked separately because ConcurrentDictionary.Count
    // takes every lock in the table.
    private readonly ConcurrentDictionary<int, byte> _seriesHashes = new();
    private int _trackedCount;

    public int Cardinality => Volatile.Read(ref _trackedCount);

    public void AddSeries(int labelSetHash)
    {
        if (_seriesHashes.ContainsKey(labelSetHash)) return;                   // hot path, no lock
        if (Volatile.Read(ref _trackedCount) >= _maxTrackedSeries) return;
        if (_seriesHashes.TryAdd(labelSetHash, 0))
            Interlocked.Increment(ref _trackedCount);
    }
}

internal sealed class HotSeries
{
    /// <summary>
    /// The most slots a drained series carries into its next life. A series that held 500 000
    /// points used to keep a 500 000-slot array until the process died (see <see cref="Drain"/>);
    /// carrying the FULL drained count instead would only shorten that to one flush interval,
    /// and at 2 000 series x 300 points it measured 4 333 B still held per series. So the carry
    /// is capped at a fill a steady exporter actually reaches between flushes — 15-second
    /// scrapes across a 60-second cadence is four points — and a burst re-grows by doubling from
    /// there, which costs a handful of small arrays and no retention at all.
    /// </summary>
    private const int MaxCarriedCapacity = 16;

    private List<MetricDataPoint> _points;
    private readonly object _lock = new();

    /// <summary>
    /// <c>DateTime.UtcNow.Ticks</c> of the last <see cref="Append"/>, from the engine's clock.
    /// Read without the series lock — a sweep only needs to know the series has been idle for
    /// hours, and one tick of staleness in that answer changes nothing.
    /// </summary>
    private long _lastAppendUtcTicks;

    /// <summary>
    /// Histogram bucket upper bounds shared by every point. Set once from the first
    /// histogram point; null for scalar series.
    /// </summary>
    public double[]? Bounds { get; private set; }

    /// <summary>
    /// This series' catalog entry, cached after the first point. The series identity carries the
    /// metric name, kind, unit and label set, so once it is known nothing the catalog records
    /// about this series can change again — see <c>MetricStorageEngine.UpdateMeta</c>, which the
    /// cache turns from four to eight concurrent-dictionary lookups per POINT into one field
    /// read. Not volatile: a thread that misses another's write does the full walk a second time,
    /// which is idempotent, and every path that reads it holds the series' own lock moments
    /// before or after.
    /// </summary>
    public MetricMeta? Meta { get; set; }

    /// <summary>
    /// A new series starts with NO array, not with 64 slots. Sixty-four
    /// <see cref="MetricDataPoint"/>s is 2 560 B reserved the moment a label set is first seen,
    /// and the deployments this round exists for have tens of thousands of series that carry
    /// four points a flush: 38 741 of them is ~99 MB of reservation for ~6 MB of points. The
    /// list grows by doubling from its first add, which is a handful of small arrays per series
    /// per flush and nothing that survives one.
    /// </summary>
    public HotSeries(LabelSet labels)
    {
        _points = [];
        Labels  = labels;
    }

    /// <summary>
    /// A series over a list somebody else built — the rollup's batch, a test's. Nothing says that
    /// list is in order, and <see cref="GetPoints"/> is how <c>MetricWriter</c> reads it, so the
    /// order is established here with one pass, not assumed. (The drain's snapshot, whose list is
    /// in ARRIVAL order, is built by <see cref="FromDrain"/> with the order the series reported.)
    /// </summary>
    public HotSeries(List<MetricDataPoint> points, double[]? bounds = null)
    {
        _points = points;
        Bounds  = bounds;
        _snapshot = true;   // a list somebody else built: nothing appends to it

        ReadOnlySpan<MetricDataPoint> all = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(points);
        for (int i = 1; i < all.Length; i++)
            if (all[i].TimestampUnixNano < all[i - 1].TimestampUnixNano) { _outOfOrder = true; break; }
    }

    private HotSeries(List<MetricDataPoint> points, double[]? bounds, bool outOfOrder)
    {
        _points     = points;
        Bounds      = bounds;
        _outOfOrder = outOfOrder;
        _snapshot   = true;
    }

    /// <summary>
    /// The flush's snapshot of a series: the list <see cref="Drain"/> handed over, with the order
    /// Drain REPORTED for it rather than one found by walking it again.
    ///
    /// <para>The public constructor walks every point to learn whether the list is sorted, and
    /// the drain calls this once per series while holding <c>_snapshotLock</c>'s WRITE lock —
    /// the one lock ingest cannot get past — so a 500 000-point tier paid a second full pass over
    /// its points there, for a fact the series already held: <see cref="_outOfOrder"/> is set by
    /// exactly the <see cref="Append"/> whose timestamp goes backwards on the list being drained,
    /// and cleared only when Drain starts a fresh one, so it IS "this list is unsorted", the
    /// question the walk asked. The walking constructor stays for lists nobody has vouched for —
    /// the rollup's batch, the tests'.</para>
    /// </summary>
    public static HotSeries FromDrain(List<MetricDataPoint> drained, double[]? bounds, bool outOfOrder) =>
        new(drained, bounds, outOfOrder);

    /// <summary>
    /// THE ONE <see cref="LabelSet"/> INSTANCE THIS SERIES IS KNOWN BY — the same object the
    /// series' <see cref="SeriesKey"/> holds, taken from the first point that created the series
    /// and shared by everything that needs a label set for it afterwards.
    ///
    /// <para>It exists because <c>ConcurrentDictionary</c> will not hand a stored KEY back, and
    /// the exemplar rings need exactly that. <c>OtlpMetricProtoParser.BuildLabels</c> allocates a
    /// FRESH <c>LabelSet</c> per data point — a 32 B object, a 104 B pair array and ten strings
    /// decoded straight out of the protobuf, ~480 B for the five-label HTTP shape — and every one
    /// of them is garbage the moment its point is filed, because the label set IS the series
    /// identity and this one already stands for it. A ring entry, by contrast, outlives its point
    /// by the life of the process; see <c>AddExemplars</c>.</para>
    ///
    /// <para>Eight bytes a series, pointing at an object the key holds anyway, so it retains
    /// nothing new — it is inside the structural estimate <c>EmptySeriesBytes</c> already makes.
    /// Empty on the snapshot instances the drain and the rollup build, which are never published
    /// into <c>_hot</c> and are never asked.</para>
    /// </summary>
    public LabelSet Labels { get; } = LabelSet.Empty;

    /// <summary>When this series last took a point. See <see cref="_lastAppendUtcTicks"/>.</summary>
    public long LastAppendUtcTicks => Volatile.Read(ref _lastAppendUtcTicks);

    /// <summary>Points held right now — 0 immediately after a <see cref="Drain"/>.</summary>
    public int PointCount { get { lock (_lock) return _points.Count; } }

    /// <summary>
    /// Filed in the engine's name index. Set once, under <c>_snapshotLock</c>, and never cleared:
    /// an evicted series is a dead object and its re-creation is a new one. Not volatile — a thread
    /// that misses another's write files the same instance a second time, which is idempotent.
    /// </summary>
    public bool Indexed { get; set; }

    /// <summary>
    /// Some point in <see cref="_points"/> is older than one appended before it. Points arrive in
    /// the order <c>Ingest</c> sees them, which is chronological for a single exporter and not for
    /// two interleaving on one series (or a retried batch), so <see cref="GetPoints"/> can only
    /// binary-search the range while this is false. Cleared by <see cref="Drain"/>, which starts an
    /// empty list. Read and written under <see cref="_lock"/>.
    /// </summary>
    private bool _outOfOrder;

    /// <summary>
    /// Built over a list somebody handed over — the drain's (<see cref="FromDrain"/>), a rewrite's
    /// batch, a test's — and never published into <c>_hot</c>, so nothing appends to it: the one kind
    /// of series <see cref="PointsForWrite"/> may read without its lock. False for a live series.
    /// </summary>
    private readonly bool _snapshot;

    public void Append(MetricDataPoint p, double[]? bounds, long nowUtcTicks)
    {
        lock (_lock)
        {
            if (bounds is not null && Bounds is null) Bounds = bounds;
            int n = _points.Count;
            if (n > 0 && p.TimestampUnixNano < _points[n - 1].TimestampUnixNano) _outOfOrder = true;
            _points.Add(p);
        }
        Volatile.Write(ref _lastAppendUtcTicks, nowUtcTicks);
    }

    /// <summary>
    /// Hands the flush the list itself and starts this series over on a fresh one.
    ///
    /// <para>It used to copy — <c>new List&lt;MetricDataPoint&gt;(_points)</c> then
    /// <c>_points.Clear()</c> — which paid for the snapshot twice over. Once in allocation: a
    /// second full copy of every point, per flush, on the path that already holds the engine's
    /// write lock. And once, permanently, in retention: <see cref="List{T}.Clear"/> does not
    /// shrink the backing array, so the series kept an array sized to the largest burst it had
    /// ever seen for the life of the process, whether or not it ever reported again. Measured at
    /// 12 565 B retained per series by a tier holding ZERO points — 54 % of the burst's heap
    /// surviving the drain, which on the sandbox's 38 741 series is ~470 MB of gen2 nothing can
    /// reclaim, in a container whose GC heap limit is 384 MB.</para>
    ///
    /// <para>The handover is safe because the caller owns what it is given: the drained list goes
    /// into a snapshot <see cref="HotSeries"/> that nothing else can reach, and the restore path
    /// on a failed write appends into THIS object's new list while reading that one — two
    /// different lists, which is the invariant the copy used to provide by brute force.</para>
    ///
    /// <para><paramref name="outOfOrder"/> is whether the list handed over is out of timestamp
    /// order — hand it to <see cref="FromDrain"/>, which then need not walk the list to find
    /// out.</para>
    /// </summary>
    public List<MetricDataPoint> Drain(out bool outOfOrder)
    {
        lock (_lock)
        {
            var drained = _points;
            outOfOrder  = _outOfOrder;
            _points     = new List<MetricDataPoint>(Math.Min(drained.Count, MaxCarriedCapacity));
            _outOfOrder = false;
            return drained;
        }
    }

    /// <summary>
    /// The points in <c>[fromNano, toNano]</c>, oldest first, in a list the caller owns — the
    /// query's answer and the writer's input (<c>MetricWriter</c>) alike.
    ///
    /// <para>This was <c>Where().OrderBy().ToList()</c> under the series lock: a filter over every
    /// point, a full stable sort of a list that is ALREADY in order for every exporter alone on its
    /// series, and a list grown by doubling. Now, while no append has gone backwards
    /// (<see cref="_outOfOrder"/>), the range is found with two binary searches and copied once
    /// into a list of exactly its size. An out-of-order series takes the slow path, which keeps
    /// the old answer exactly: the in-range points ordered by timestamp, ties in arrival order.</para>
    /// </summary>
    public List<MetricDataPoint> GetPoints(long fromNano, long toNano)
    {
        lock (_lock)
        {
            ReadOnlySpan<MetricDataPoint> all = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_points);
            if (_outOfOrder) return SortedSlice(all, fromNano, toNano);

            int lo = FirstAtOrAfter(all, fromNano);
            int hi = toNano == long.MaxValue ? all.Length : FirstAtOrAfter(all, toNano + 1);
            if (hi <= lo) return [];

            var slice = new List<MetricDataPoint>(hi - lo);
            slice.AddRange(all[lo..hi]);
            return slice;
        }
    }

    /// <summary>
    /// Every point, oldest first, for <c>MetricWriter</c> — IN PLACE when the list is in order,
    /// which is every series but one two exporters interleave on; an out-of-order list comes back
    /// as the sorted copy <see cref="GetPoints"/> would have made. The writer used to call
    /// <see cref="GetPoints"/> twice per series (the file's time range, then the serialisation):
    /// two full copies of every point it wrote, 2.4 MB per 512-series file of 60 points.
    ///
    /// <para><b>Only for a series nothing appends to.</b> The span is over this series' own list
    /// and is read after the lock is released. The writer's input always is such a series: the
    /// drain's snapshot (<see cref="FromDrain"/> — its list was handed over, and the live series
    /// took a fresh one) or a rewrite's batch; never a series in <c>_hot</c>.</para>
    /// </summary>
    internal ReadOnlySpan<MetricDataPoint> PointsForWrite()
    {
        // The rule above, checked where it can be (#106 review, F3): a live series' list grows
        // under the span — torn points written with no error.
        System.Diagnostics.Debug.Assert(_snapshot,
            "PointsForWrite on a live series: its list can grow under the span the writer reads");
        lock (_lock)
        {
            ReadOnlySpan<MetricDataPoint> all = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_points);
            return _outOfOrder
                ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(SortedSlice(all, long.MinValue, long.MaxValue))
                : all;
        }
    }

    /// <summary>First index whose timestamp is at or after <paramref name="nano"/>; the span is sorted.</summary>
    private static int FirstAtOrAfter(ReadOnlySpan<MetricDataPoint> sorted, long nano)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            int mid = (int)((uint)(lo + hi) >> 1);
            if (sorted[mid].TimestampUnixNano < nano) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>
    /// The out-of-order path: filter, then sort STABLY — by (timestamp, arrival index), which is
    /// the order <c>OrderBy</c> gave — without LINQ. Allocates the key array; it is the exception.
    /// </summary>
    private static List<MetricDataPoint> SortedSlice(ReadOnlySpan<MetricDataPoint> all, long fromNano, long toNano)
    {
        int count = 0;
        for (int i = 0; i < all.Length; i++)
        {
            long ts = all[i].TimestampUnixNano;
            if (ts >= fromNano && ts <= toNano) count++;
        }
        if (count == 0) return [];

        var keys = new (long Ts, int Arrival)[count];
        int k = 0;
        for (int i = 0; i < all.Length; i++)
        {
            long ts = all[i].TimestampUnixNano;
            if (ts >= fromNano && ts <= toNano) keys[k++] = (ts, i);
        }
        Array.Sort(keys);   // (Ts, Arrival) is unique, so an unstable sort yields the stable order

        var result = new List<MetricDataPoint>(count);
        for (int i = 0; i < keys.Length; i++) result.Add(all[keys[i].Arrival]);
        return result;
    }

    public MetricDataPoint? GetLatest()
    {
        lock (_lock)
            return _points.Count > 0 ? _points[^1] : null;
    }
}

public enum MetricGranularity : byte
{
    Raw     = 0,
    FiveMin = 1,
    OneHour = 2,
}

public sealed class MetricSegmentInfo
{
    public string           FilePath   { get; init; } = string.Empty;
    public string           MetricName { get; init; } = string.Empty;
    public long             MinNano    { get; init; }
    public long             MaxNano    { get; init; }
    public MetricGranularity Granularity { get; init; }
    /// <summary>On-disk format version (2 = legacy per-series blocks, 3 = current). Drives v2→v3 migration.</summary>
    public ushort           FormatVersion { get; init; } = 3;
    /// <summary>On-disk size, captured at write/load time (mirrors <c>SegmentInfo.CompressedBytes</c>) —
    /// lets the rollup pass budget itself without a stat call per file.</summary>
    public long             SizeBytes  { get; init; }
}
