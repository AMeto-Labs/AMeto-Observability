using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Ameto.Core;
using Ameto.Tracing.Storage.Segments;

namespace Ameto.Tracing.Storage;

/// <summary>
/// THE STORE OF THE TRACES: takes spans in, keeps them for their term, and answers what is asked of them.
///
/// <para><b>The hot tier</b> is the newest spans, in memory in the order they came, with an index of
/// their traces and one of their starts. Each of them is in the write-ahead log before it is here
/// (<see cref="SpanWriteAheadLog"/>), so a stop loses none.</para>
///
/// <para><b>The files</b> hold all the others (<see cref="SpanSegmentStore"/>). A flush makes one of the
/// hot tier, a merge makes one of many, and retention deletes those whose term is over.</para>
///
/// <para><b>A read sees every span once.</b> It takes the spans in memory and the list of files at one
/// moment (<see cref="TakeView"/>), and a flush gives its file to the list and its spans out of memory
/// at one.</para>
/// </summary>
public sealed partial class TraceStorageEngine : ITraceProvider, ITraceStatsProvider, IServiceGraphProvider, ITraceSummaryProvider, ITraceStoreStats, IRetentionTarget, IAsyncDisposable, IDisposable
{
    // ── Hot tier ─────────────────────────────────────────────────────────────
    // _hotSpans is SWAPPED at flush start (the snapshot goes to the writer, a fresh list
    // takes its place), so it is not readonly; _traceIdx is cleared and refilled in place.
    private          List<SpanRecord>                          _hotSpans  = new();
    private readonly Dictionary<TraceId, List<int>>            _traceIdx  = new();
    private readonly ReaderWriterLockSlim                      _lock      = new();
    // The start-time bounds of _hotSpans, block by block (#94) — replaced wherever _hotSpans is,
    // and travelling with it into _flushingStarts. See SpanStartIndex. Under _lock.
    private          SpanStartIndex                            _hotStarts;
    private          SpanStartIndex?                           _flushingStarts;

    // ── In-flight flush ──────────────────────────────────────────────────────
    // A flush takes the tier away under the lock, writes it as a file with no lock held, and takes
    // the lock again only to change places: the file into the list, its spans out of memory. The
    // write once ran under the lock, on the drainer's thread, and ingest and every query stood still
    // for as long as it took.
    private bool _flushInProgress;                                      // under _lock(write)
    private Task? _flushTask;                                           // under _lock(write)
    // The spans of the flush under way, or of one that has failed and is to be tried again. They have
    // left _hotSpans and are in no file yet: every read takes them along (UnflushedRunsLocked). While
    // there are any, the log's flush window is open: they are what is before its boundary.
    private volatile List<SpanRecord>? _flushingSpans;
    private int  _failedFlushes;                                        // under _lock(write), as the two below
    private long _nextFlushAt;                                          // _clock's timestamps
    private long _flushFailureSaidAt;

    // ── Shutdown gate ────────────────────────────────────────────────────────
    //
    // Ported from Ameto.Storage.StorageEngine, which closed this exact shape first. The engine is
    // registered under six singleton interfaces, so the container disposes it six times; before
    // the gate callers 2-6 returned on the exchange WHILE caller 1 was still inside a
    // multi-hundred-millisecond flush, merges and retention checked nothing and went on deleting
    // files after the teardown had freed the lock they take, and SpanWriteAheadLog.Append answered
    // a post-dispose append with `return;` while the very next line still put the span in the hot
    // tier — durable nowhere and queryable at once.

    /// <summary>
    /// 0 = live, 1 = disposed. The exchange that elects ONE teardown; the other five callers
    /// wait for it (<see cref="_teardown"/>) rather than returning into a half-torn engine.
    /// </summary>
    private int _disposed;

    /// <summary>
    /// The one teardown. Waited for by every later disposer — the container
    /// holds this instance under six interfaces and a hosted service disposes it as well.
    /// </summary>
    private readonly SharedTeardown _teardown = new();

    /// <summary>
    /// 1 once <see cref="DisposeCoreAsync"/> has shut the door: <see cref="WriteSpan"/> refuses,
    /// no NEW heavy phase starts, and no NEW reader enters. Set with a full fence, because the
    /// other half of every one of those handshakes is a lock-free read.
    ///
    /// <para>It gates reads as well as writes on purpose. Kestrel outlives the hosted services —
    /// the metrics engine learned this the same way — so a trace query really does arrive after
    /// the teardown, and the honest answer is an empty page, not an
    /// <see cref="ObjectDisposedException"/> out of the middle of a response.</para>
    /// </summary>
    private int _writesClosed;

    /// <summary>
    /// Phases that hold something the teardown frees: a flush, a run of merges, a retention pass,
    /// the search for the files, a retry of what was refused. Raised only by a phase that passed
    /// the close check, so once <see cref="_writesClosed"/> is set it can only fall.
    /// </summary>
    private int _heavyPhases;

    /// <summary>Installed by the teardown; completed by the decrement that takes <see cref="_heavyPhases"/> to zero.</summary>
    private TaskCompletionSource? _heavyPhasesDrained;

    /// <summary>
    /// Callers inside the engine's lock-taking surface: the six read paths AND the write path.
    /// Writers count here too because <c>_lock.Dispose()</c> is what the count protects, and a
    /// span arriving one instruction before it is exactly as fatal as a query.
    /// </summary>
    private int _activeReaders;

    /// <summary>Installed by the teardown; completed by the release that takes <see cref="_activeReaders"/> to zero.</summary>
    private TaskCompletionSource? _readersDrained;

    /// <summary>
    /// Shared by both waits. Running out of it leaves the lock, the files and the log OPEN, with an
    /// Error naming what is still running — freeing them under a wedged merge is the use-after-free
    /// this gate exists to prevent, and a hung shutdown is not an improvement on it.
    /// </summary>
    internal TimeSpan _shutdownWaitBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Test seam: when set, the shutdown budget is spent when THIS is cancelled rather than
    /// <see cref="_shutdownWaitBudget"/> after the teardown begins. The budget is one span of time
    /// the final flush and both waits share, so on a clock a slow final flush decides how much of it
    /// the heavy-phase wait gets — a test that means to judge the wait cannot let a disk's fsync
    /// latency decide that. Never set in production.
    /// </summary>
    internal CancellationTokenSource? _shutdownBudgetForTest;

    /// <summary>Test seam: the teardown is about to wait for running heavy phases. Only fires when there is one.</summary>
    internal Action? _onWaitingForHeavyPhases;

    /// <summary>Test seam: the teardown is about to wait for open readers. Only fires when there is one.</summary>
    internal Action? _onWaitingForReaders;

    /// <summary>
    /// Test seam: the teardown has just shut the door, so from here every read answers empty — the
    /// moment at which a consumer still running (the alert evaluator) would read "no spans".
    /// </summary>
    internal Action? _onWritesClosedForTest;

    /// <summary>
    /// Test seam: <see cref="GetTraceAsync"/> is about to try the door — the window between an
    /// endpoint's own availability check and the read, where a closing engine turns a trace into
    /// "not found". Null in production.
    /// </summary>
    internal Action? _beforeTraceReadForTest;

    /// <summary>Test hook: heavy phases in flight (see <see cref="_heavyPhases"/>).</summary>
    internal int HeavyPhasesInFlight => Volatile.Read(ref _heavyPhases);

    /// <summary>Test hook: callers inside the engine (see <see cref="_activeReaders"/>).</summary>
    internal int ActiveReadersForTest => Volatile.Read(ref _activeReaders);

    /// <summary>Test hook: true once the teardown has shut the write path.</summary>
    internal bool WritesClosedForTest => Volatile.Read(ref _writesClosed) != 0;

    /// <summary>
    /// Whether a read issued now gets a TRUE answer (#95) — the question every read path's
    /// <see cref="TryEnterEngine"/> already asks, put where a caller that ACTS on the answer can ask
    /// it too. A closed engine answers every read with an empty result, which is the right answer
    /// for a request arriving late and the wrong one for the alert evaluator, which reads it as 0.
    ///
    /// <para><see cref="QueryAvailability.Closed"/> from the instant the teardown shuts the door
    /// (<see cref="_writesClosed"/>) — the same instant from which <see cref="TryEnterEngine"/>
    /// refuses. Not earlier: the final flush runs BEFORE that, with every read still whole.</para>
    ///
    /// <para><see cref="QueryAvailability.Loading"/> until the files have been searched for
    /// (<see cref="LoadColdSegments"/>): reads before that see the spans in memory alone. The files are
    /// listed before this changes, so a caller that saw Available and then reads finds them.</para>
    ///
    /// <para><see cref="QueryAvailability.Degraded"/> while files are missing that may yet be handed over: one
    /// another program has open, or a directory that would not be listed. It is over when they are
    /// (<see cref="RetryColdSegments"/>). NOT for a file that is damaged, gone, or of a later version: no
    /// waiting brings its spans, and held for those it would silence every trace alert for good. A read
    /// says itself that such a file is missing from its window (<see cref="_unreadable"/>).</para>
    ///
    /// <para>No lock and no allocation: cheap enough to ask on every request.</para>
    /// </summary>
    public QueryAvailability Availability =>
        Volatile.Read(ref _writesClosed) != 0 ? QueryAvailability.Closed
      : !_store.Loaded.IsCompleted            ? QueryAvailability.Loading
      : _store.IsShort                        ? QueryAvailability.Degraded
      :                                         QueryAvailability.Available;

    /// <summary>Ends when the search for the files has, whatever it found.</summary>
    internal Task ColdLoadCompleted => _store.Loaded;

    /// <summary>
    /// Test hook: true once the teardown has actually freed the lock, the files and the log.
    /// FALSE is the interesting value — it is how a test sees "left frozen" rather than
    /// inferring it from a file handle the OS may or may not have released yet.
    /// </summary>
    internal bool ResourcesFreedForTest { get; private set; }

    /// <summary>Test hook: bytes the span WAL currently holds. A refused span must not move it.</summary>
    internal long WalWrittenBytesForTest => _wal.WrittenBytes;

    /// <summary>
    /// Test seam: called by <see cref="CompactSmallSegments"/> with the heavy-phase slot ALREADY
    /// claimed and before any merging starts. Blocking in it is the wedged merge the shutdown budget
    /// exists for — the one heavy phase this engine cannot reach through a flush seam, because
    /// nothing in the teardown joins it.
    /// </summary>
    internal Action? _inCompactionRunForTest;

    /// <summary>
    /// Claims a heavy-phase slot, or refuses because the teardown has begun. The re-check after
    /// the increment is not belt-and-braces: the teardown samples the counter AFTER setting the
    /// flag, so a phase that incremented on the other side of that store would run unwatched.
    /// </summary>
    private bool TryBeginHeavyPhase()
    {
        if (Volatile.Read(ref _writesClosed) != 0) return false;
        Interlocked.Increment(ref _heavyPhases);
        if (Volatile.Read(ref _writesClosed) == 0) return true;
        EndHeavyPhase();
        return false;
    }

    /// <summary>Releases a heavy-phase slot and wakes the teardown if it was the last one.</summary>
    private void EndHeavyPhase()
    {
        if (Interlocked.Decrement(ref _heavyPhases) == 0)
            Volatile.Read(ref _heavyPhasesDrained)?.TrySetResult();
    }

    /// <summary>Enters the engine as a reader or a writer, or refuses because the teardown has begun.</summary>
    private bool TryEnterEngine()
    {
        if (Volatile.Read(ref _writesClosed) != 0) return false;
        Interlocked.Increment(ref _activeReaders);
        if (Volatile.Read(ref _writesClosed) == 0) return true;
        ExitEngine();
        return false;
    }

    /// <summary>Leaves the engine and wakes the teardown if it was the last caller inside.</summary>
    private void ExitEngine()
    {
        if (Interlocked.Decrement(ref _activeReaders) == 0)
            Volatile.Read(ref _readersDrained)?.TrySetResult();
    }

    // ── The files ─────────────────────────────────────────────────────────────

    private readonly SpanSegmentStore            _store;
    private readonly ILogger<TraceStorageEngine> _logger;
    private readonly TimeProvider                _clock;

    /// <summary>
    /// The times of files that are on the disk, or were, and cannot be read: held open by another
    /// program, damaged, gone, or of a later version. A read of such a time says that some of it is
    /// missing. TO BE ASKED BEFORE A VIEW IS TAKEN: a file that opens after all is listed first, and
    /// only then not missing any more.
    /// </summary>
    private readonly UnreadableRegionLog _unreadable = new();

    /// <summary>The turn a merge takes with the rewrites of the metric store: one of them at a time, the memory of both being counted on once.</summary>
    private readonly BackgroundRewriteGate _rewriteGate;

    /// <summary>Test hook: the gate this engine's merges take their turn at.</summary>
    internal BackgroundRewriteGate RewriteGateForTest => _rewriteGate;

    /// <summary>Cancelled when the engine begins to stop: a merge under way gives up what it has written.</summary>
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>Test hook: the files, those with the latest spans first. Also how a test comes to one, to damage it or to see what is read of it.</summary>
    internal SpanSegment[] ColdSegmentsForTest => _store.Files;

    /// <summary>Test hook: the store of the files, for its seams.</summary>
    internal SpanSegmentStore StoreForTest => _store;

    internal int ColdSegmentCountForTest => _store.Files.Length;

    /// <summary>Test hook: whether spans of this time are known to be missing. Milliseconds since 1970, as a read takes them.</summary>
    internal bool ColdRangeUnreadableForTest(long fromNano, long toNano) => _unreadable.Overlaps(fromNano, toNano);

    /// <summary>Test hook: how many files are known that cannot be read.</summary>
    internal int UnreadableFileCountForTest => _unreadable.Count;

    /// <summary>
    /// Test hook: called on the flush thread with the tier already detached, just before the
    /// segment build. Blocking in it holds the engine in the exact window the off-lock flush
    /// opened — spans in neither tier — which is the only way to assert that readers still
    /// see them.
    /// </summary>
    internal Action? _beforeSegmentWrite;

    /// <summary>
    /// Test hook: called at the top of <see cref="GetTraceListAsync"/>, BLOCKING, with the
    /// caller's cancellation token, so it runs synchronously on whatever thread invoked the fetch.
    /// That is the real shape of this path: a read of files waits for the disk and gives its thread
    /// to nobody meanwhile, which a test cannot reproduce with <c>Task.Delay</c>.
    /// </summary>
    internal Action<CancellationToken>? _beforeTraceListScan;

    /// <summary>
    /// Test hook: called after <see cref="_beforeTraceListScan"/> with the token that says the page has had its time. A timer cancels it,
    /// which on a busy machine is late by any amount, so a test that needs a page out of time waits for the token and not for the clock.
    /// </summary>
    internal Action<CancellationToken>? _traceListSoonForTest;

    /// <summary>Test hook: joins the in-flight background flush, if any.</summary>
    internal void WaitForFlushForTest()
    {
        Task? t;
        _lock.EnterReadLock();
        try { t = _flushTask; }
        finally { _lock.ExitReadLock(); }
        try { t?.Wait(); } catch { /* CompleteFlush logged it */ }
    }

    /// <summary>
    /// Spans before a flush is forced, WHATEVER THEY WEIGH — the count half of
    /// <c>max(spanCount ≥ this, hotBytes ≥ budget)</c>. The byte half is
    /// <see cref="_hotTierBudgetBytes"/>, and on a host with room for its cap the two meet at the
    /// ordinary eight-attribute span: 27 MB is 50 000 of them (see
    /// <see cref="MemoryBudgets.TraceHotTierCapBytes"/>). The count stays as a ceiling of its own
    /// because some of what a span costs is not in its bytes — a trace-index entry, a list slot —
    /// and a flood of attribute-less spans must not buy a tier of millions of them.
    /// </summary>
    private const int HotFlushThreshold    = 50_000;

    // ── Memory budgets (TS#3) ────────────────────────────────────────────────
    //
    // A SPAN COUNT IS THE WRONG UNIT, and the comments below this block said so for most of the
    // engine's life: the same 50 000-span tier was 27 MB of ordinary spans and 250-500 MB of
    // spans carrying a SQL statement or a stack, and a 512 MB stand got exactly the caps a 64 GB
    // box got. The tier flushes on bytes as well as on a count; the budget comes from
    // TracesOptions, which defaults it to MemoryBudgets' share for traces — min(the old constant,
    // a share of the managed-heap limit).

    /// <summary>
    /// What one span costs the hot tier beyond its attribute blob: the <see cref="SpanRecord"/>,
    /// its slot in <c>_hotSpans</c>, its share of <c>_traceIdx</c>, and the blob array's own
    /// header. <c>TraceHotTierProbe</c> measures an attribute-less span at 140 B retained and an
    /// eight-attribute one (375-byte blob) at 532 B, so 160 + the blob length prices the ordinary
    /// span at 535 B — within 1 % of what it weighs — and 27 MB at 50 467 of them, just past the
    /// count cap, so a large host still flushes on the count.
    ///
    /// <para>THE NAME AND THE SERVICE ARE NOT CHARGED, deliberately, although the plan sketched
    /// <c>nameLen + serviceLen + attrLen</c>. Both are shared strings in the tier — the service
    /// by construction, one per resource block, and both through the intern pools — so charging
    /// them per span would count one string fifty thousand times; and a length-only sum would
    /// have missed the ~140 B a span costs with no bytes at all, which is a quarter of the
    /// ordinary span. A name or service the pool could NOT share — a full pool keeps the span's own
    /// string — is charged at its object size (<see cref="SpanStringPools.UnpooledStringBytes"/>),
    /// because then it really is one string per span.</para>
    /// </summary>
    internal const int HotSpanOverheadBytes = 160;

    /// <summary>A span's weight in the hot tier's byte budget. See <see cref="HotSpanOverheadBytes"/>.</summary>
    internal static long HotSpanBytes(int attributeBytes) => HotSpanOverheadBytes + (long)attributeBytes;

    /// <summary>
    /// The byte half of the flush trigger — <see cref="TracesOptions.HotTierMaxBytes"/>, by default
    /// <see cref="MemoryBudgets.TraceHotTierBytes"/>: 27 MB on a large host, ~20 MB on the 512 MB
    /// stand (5 % of its 384 MB heap limit).
    /// </summary>
    private readonly long _hotTierBudgetBytes;

    /// <summary>
    /// What may be in memory and in no file at the most: three times what begins a flush, for the spans of one that is under way or
    /// has failed and for those that come meanwhile. Past it none are taken in (<see cref="WaitForRoom"/>). A budget below the least a server
    /// gives itself counts as that: it is a flush for every request then, and not a store that takes nothing.
    ///
    /// <para>WITHOUT AN END THERE IS NO WAY BACK. Flushes that fail for as long as a volume is out of reach would leave
    /// all there is in memory, until the process had none; and the log, which has the same spans, would be read back by
    /// the next start, to end the same way.</para>
    /// </summary>
    internal long _mostUnflushedBytes;
    internal int  _mostUnflushedSpans = 3 * HotFlushThreshold;

    /// <summary>Test seam: how long a batch waits for room before it is refused.</summary>
    internal TimeSpan _longestWaitForRoom = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The span-name and service intern pools (TI#5): the tier keeps one shared string per distinct
    /// name and service instead of one per span. See <see cref="SpanStringPools"/>.
    /// </summary>
    private readonly SpanStringPools _pools;

    /// <summary>Test hook: the intern pools this engine resolves names and services through.</summary>
    internal SpanStringPools PoolsForTest => _pools;

    /// <summary>Test hook: the live tier's records, copied under the read lock.</summary>
    internal List<SpanRecord> HotSpansForTest
    {
        get { _lock.EnterReadLock(); try { return [.. _hotSpans]; } finally { _lock.ExitReadLock(); } }
    }

    /// <summary>Test hook: the spans of a flush under way, or of one that failed; and then the live tier's.</summary>
    internal List<SpanRecord> UnflushedSpansForTest
    {
        get { _lock.EnterReadLock(); try { return [.. _flushingSpans ?? [], .. _hotSpans]; } finally { _lock.ExitReadLock(); } }
    }

    /// <summary>Bytes the live tier holds, by <see cref="HotSpanBytes"/>. Under the write lock.</summary>
    private long _hotBytes;

    /// <summary>What <see cref="_flushingSpans"/> held when they left the tier. Under the write lock.</summary>
    private long _flushingBytes;

    /// <summary>Test hook: the live tier's bytes by <see cref="HotSpanBytes"/>.</summary>
    internal long HotBytesForTest { get { _lock.EnterReadLock(); try { return _hotBytes; } finally { _lock.ExitReadLock(); } } }

    /// <summary>The byte half of the flush trigger this engine was built with — see <see cref="TraceDiagnostics"/>.</summary>
    internal long HotTierBudgetBytes => _hotTierBudgetBytes;

    /// <summary>Test hook: the byte half of the flush trigger this engine was built with.</summary>
    internal long HotTierBudgetBytesForTest => _hotTierBudgetBytes;

    // ── Flush policy ──────────────────────────────────────────────────────────
    // Durability belongs to the WAL, not to the segment writer, so a timed flush does not
    // have to run just to avoid losing spans. A file costs a sort, the packing of its
    // columns, its tables and a sync of the disk — a price worth paying for a real batch
    // and pure waste for five spans. Below the minimum the hot tier simply keeps
    // accumulating; the hard age bound still lands a trickle on disk so it becomes eligible
    // for merging and retention. A minimum in spans alone was not enough: 500 spans is five
    // seconds of a modest install, so the periodic check also waits for the tier to be
    // _hotFlushAge old — see FlushIfDue.
    private const int MinSegmentSpans = 500;
    private static readonly TimeSpan MaxHotAge = TimeSpan.FromHours(1);

    /// <summary>When the oldest span currently in the hot tier arrived. Null = tier empty.</summary>
    private DateTime? _hotSince;

    /// <summary>
    /// Write-ahead log for the hot tier. Every span lands here before it is visible in
    /// memory, so an unflushed tier survives a crash without a segment per 30 seconds.
    /// </summary>
    private readonly SpanWriteAheadLog _wal;

    /// <param name="options">
    /// The memory and the age of the hot tier (<see cref="TracesOptions.HotTierMaxBytes"/>,
    /// <see cref="TracesOptions.HotTierFlushAge"/>). Null, or unset, take the defaults: the memory is
    /// <see cref="MemoryBudgets"/>' share of THIS process's limits, read once here.
    /// </param>
    public TraceStorageEngine(string dataDir, ILogger<TraceStorageEngine> logger, TracesOptions? options = null)
        : this(dataDir, logger, options, pools: null)
    {
    }

    /// <param name="pools">
    /// The span-name and service intern pools, shared with the ingest ring when the container
    /// builds both. Null: the engine keeps its own.
    /// </param>
    /// <param name="rewriteGate">
    /// The process's one instance, from DI (<see cref="_rewriteGate"/>). Null: the engine's own, shared with nothing.
    /// </param>
    internal TraceStorageEngine(string dataDir, ILogger<TraceStorageEngine> logger, TracesOptions? options,
                                SpanStringPools? pools, BackgroundRewriteGate? rewriteGate = null, TimeProvider? clock = null)
    {
        options ??= new TracesOptions();
        _hotStarts          = new SpanStartIndex(_hotSpans);
        _hotTierBudgetBytes = options.HotTierMaxBytesFor(MemoryBudgets.Current());
        _mostUnflushedBytes = 3 * Math.Max(_hotTierBudgetBytes, MemoryBudgets.MinTraceHotTierBytes);
        _hotFlushAge        = options.EffectiveHotTierFlushAge;
        _rewriteGate        = rewriteGate ?? new BackgroundRewriteGate();
        _pools              = pools ?? new SpanStringPools();
        _logger             = logger;
        _clock              = clock ?? TimeProvider.System;

        Directory.CreateDirectory(dataDir);

        // The WAL first of all: it is what keeps a second server off the directory, and the store deletes
        // what a flush has begun and not finished: that of a server that runs, too.
        // A v1 log whose upgrade cannot complete opens as v1 rather than throwing out of here —
        // a throw from this constructor fails the host (see SpanWriteAheadLog.Open).
        _wal = SpanWriteAheadLog.Open(Path.Combine(dataDir, "spans.wal"), logger: logger);
        try
        {
            // The files are not searched for here: this runs before Kestrel binds, and a directory of thousands
            // of them would delay the first span taken in. LoadColdSegments does it, in the background.
            _store = new SpanSegmentStore(dataDir, _pools, _unreadable, logger, clock, _stopping.Token);

            // What is in the WAL, by contrast, must be read before the first span is
            // accepted, or a restart would interleave recovered and live spans. Replay is a
            // sequential walk of one mmap'd file, of what one or two flushes take, so it costs
            // milliseconds even at the 50k ceiling; three times a tier, and what was in the ring at the end, when
            // they could not be written.
            RecoverFromWal();
        }
        catch
        {
            // Closed as it is: the next start replays it.
            try { _wal.Dispose(); }
            catch (Exception) { /* the process is ending its start; the handle goes with it */ }
            throw;
        }
    }

    /// <summary>
    /// Test seam: asked as the start replays the WAL; an exception it returns is thrown there, as a replay that cannot
    /// read the log throws. An <see cref="AsyncLocal{T}"/>, so it reaches only the engines its test constructs. Null in
    /// production.
    /// </summary>
    internal static readonly AsyncLocal<Func<Exception>?> ReplayFailsForTest = new();

    /// <summary>
    /// Rebuilds the hot tier from the log left behind by an unclean shutdown. Recovered
    /// spans are NOT re-appended to the log — they are already in it, and the log keeps
    /// writing after the last valid entry.
    /// </summary>
    private void RecoverFromWal()
    {
        List<SpanIngestItem> recovered;
        try
        {
            if (ReplayFailsForTest.Value?.Invoke() is { } failure) throw failure;
            recovered = _wal.ReadAll();
        }
        catch (Exception ex)
        {
            // The start fails (round-6 review R6-M3's span twin), as the open's failed walk does. It went on "with an
            // empty hot tier", and its next flush (SpanWriteAheadLog.BeginFlush, then the commit) reclaimed every span
            // the replay had not read. The log is closed as it is, and the next start replays it.
            try { _logger.LogCritical(ex, "Span WAL replay failed — the trace engine does not start; the WAL is kept for the next start to replay"); }
            catch (Exception) { /* the throw below says it */ }
            throw new IOException("The span WAL could not be replayed; it is kept for the next start (see the inner exception)", ex);
        }

        if (recovered.Count == 0) return;

        _lock.EnterWriteLock();
        try
        {
            for (int i = 0; i < recovered.Count; i++)
                AddToHotTierLocked(recovered[i]);

            // Date the tier by the data, not by this restart. Leaving _hotSince at "now"
            // restarts the MaxHotAge clock on every start, so a crash-restart loop could
            // keep spans out of a segment indefinitely. Clamped to now because the start
            // time is the client's to report, and a skewed clock must not push the tier
            // into the future — an implausibly old one merely flushes a little early.
            DateTime oldest = DateTime.UtcNow;
            for (int i = 0; i < recovered.Count; i++)
            {
                long nano = recovered[i].StartTimeUnixNano;
                if (nano <= 0) continue;
                var at = DateTimeOffset.FromUnixTimeMilliseconds(nano / 1_000_000L).UtcDateTime;
                if (at < oldest) oldest = at;
            }
            _hotSince = oldest;
        }
        finally { _lock.ExitWriteLock(); }

        _logger.LogInformation("Recovered {Count} span(s) from the write-ahead log", recovered.Count);
    }

    // ── Ingestion (called by SpanDrainer) ─────────────────────────────────────

    /// <summary>
    /// Takes one span into the log and the hot tier. Returns false when the teardown has closed
    /// the write path — the caller keeps the span, exactly as it keeps one the ring refused.
    /// A batch of one: <see cref="WriteSpans"/> is the path, this is its single-span spelling.
    /// </summary>
    internal bool WriteSpan(SpanIngestItem item) =>
        WriteSpans(new ReadOnlySpan<SpanIngestItem>(in item)) == 1;

    /// <summary>
    /// The most spans taken under ONE hold of the engine's write lock (and of the log's append
    /// lock inside it). See <see cref="WriteSpans"/> for why a drained batch is split at all.
    /// </summary>
    internal const int MaxSpansPerWriteHold = 128;

    /// <summary>Test/probe seam: <see cref="MaxSpansPerWriteHold"/>, overridable so a probe can price the cap.</summary>
    internal int _maxSpansPerWriteHold = MaxSpansPerWriteHold;

    /// <summary>
    /// Test seam: called after each write-lock hold of <see cref="WriteSpans"/> is RELEASED, with
    /// the number of spans the call has taken so far. A reader can run from inside it — which is
    /// the property the cap exists for.
    /// </summary>
    internal Action<int>? _afterWriteHoldForTest;

    /// <summary>
    /// Takes a drained batch into the log and the hot tier: ONE engine write lock and ONE log
    /// append lock per <see cref="MaxSpansPerWriteHold"/> spans, instead of both locks — four
    /// interlocked round trips and a point at which a reader could interleave — per span.
    /// Returns how many spans were taken: all of them, or 0 when the teardown has closed the
    /// write path (the gate is checked once, above both halves, so a batch is never split
    /// across the close). A log failure part-way throws AFTER the spans already logged have
    /// joined the hot tier, so the log and the tier still hold exactly the same spans.
    ///
    /// <para>WHY THE BATCH IS SPLIT. A write-lock hold is a wait for every reader:
    /// <c>ReaderWriterLockSlim</c> lets a waiting writer block new readers, so a point lookup
    /// that arrives behind the drainer waits out the whole hold. The drainer hands over up to
    /// 512 spans; one hold for all of them is ~150 µs on the eight-attribute shape, 128 of them
    /// ~40 µs. <c>TraceAggregateLockProbe</c> prices both against a concurrent reader: the cap
    /// keeps nearly all of the amortisation (the locks are paid once per 128 spans instead of
    /// once per span) and gives the reader a quarter of the worst-case wait. A cap alone is not
    /// enough, though: holds back to back leave a sleeping reader no gap to wake into, so between
    /// two holds <see cref="LetQueuedWaitersIn"/> hands the lock to any reader or writer already queued.</para>
    ///
    /// <para>WHAT ONE HOLD STILL GUARANTEES. The log's generation stamps are taken inside the
    /// same engine hold as the hot-tier insert, and a flush's <c>BeginFlush</c> can only run
    /// under that lock too — so no flush can open between a span's append and its insert, and
    /// the stamp is still exactly what decides whether the span is replayed. The flush trigger
    /// moves to the end of each hold, so a tier can pass <see cref="HotFlushThreshold"/> by at
    /// most one hold's worth of spans before the flush starts.</para>
    ///
    /// <para>REFUSED BEFORE THE APPEND, AND THAT IS THE FIX FROM THE SHUTDOWN GATE. The log used
    /// to answer a post-dispose append with <c>return;</c>, silently, while the very next line
    /// still added the span to the hot tier: unrecoverable and queryable at the same instant.
    /// One gate above both halves is the only arrangement in which the two cannot disagree.</para>
    /// </summary>
    internal int WriteSpans(ReadOnlySpan<SpanIngestItem> items)
    {
        var batch = new ItemSpanBatch(items);
        int taken = 0;
        try     { WriteBatch(ref batch, ref taken); return taken; }
        finally { batch.Dispose(); }
    }

    /// <summary>
    /// THE DRAINER'S DOOR (TI#3): a batch taken out of the raw span ring, its payload still in the
    /// ring's arena. Everything <see cref="WriteSpans"/> says holds, and one thing more — nothing the
    /// tier keeps points into the arena: <see cref="ISpanBatch.AttributesForTier"/> copies the blob
    /// out and the name and service become pool strings, all BEFORE the drainer releases the batch.
    /// That is what keeps the lock-free aggregate passes (which walk captured
    /// <see cref="SpanRecord"/>s long after the lock is gone) clear of the arena's reuse.
    /// </summary>
    internal int WriteRaw<TBatch>(ref TBatch batch) where TBatch : ISpanBatch, allows ref struct
    {
        int taken = 0;
        WriteBatch(ref batch, ref taken);
        return taken;
    }

    /// <summary>
    /// <see cref="WriteRaw{TBatch}(ref TBatch)"/> for a caller that must know how far the write got when
    /// it THROWS: <paramref name="taken"/> counts the spans that are in the log and the tier, advanced as
    /// each appended span is inserted into the tier, and is current when an exception leaves. The
    /// drainer reads it to release the spans the engine took and keep the rest for another pass (#138);
    /// the return value of the other overload is lost to a throw. A span the log took and the tier did
    /// not — an insert that ran out of memory — is behind the count, and the retry appends it to the
    /// log a second time: the tier holds it once, the log twice until the next flush commits it.
    /// A count that falls short WITHOUT a throw says one thing only: the write path has closed.
    /// </summary>
    /// <param name="isLast">
    /// Nobody can offer these again, for the server stops: they are taken though there is no room for them (<see cref="WaitForRoom"/>). It is
    /// one ring of them at the most, and the log takes them for the next start whether a segment can be written or not.
    /// </param>
    internal void WriteRaw<TBatch>(ref TBatch batch, ref int taken, bool isLast = false) where TBatch : ISpanBatch, allows ref struct
        => WriteBatch(ref batch, ref taken, isLast);

    /// <summary>
    /// The one write core. Per hold: the tier's strings and blob copies are resolved OUTSIDE the
    /// lock (an intern lookup and a copy per span have no business in a hold every reader waits
    /// out), then the log and the tier take them under ONE hold, exactly as before.
    /// <paramref name="takenSoFar"/> mirrors the count of spans taken after every hold, so a caller
    /// reads it even when this throws.
    /// </summary>
    private void WriteBatch<TBatch>(ref TBatch batch, ref int takenSoFar, bool isLast = false) where TBatch : ISpanBatch, allows ref struct
    {
        int count = batch.Count;
        if (count == 0) return;

        // A hold is at most 4 096 spans whatever a probe sets (the production cap is 128), so the
        // per-hold scratch is bounded by a literal the convention scan can read.
        // RENTED BEFORE THE ENGINE IS ENTERED: a rent that ran out of memory behind the gate left a caller
        // counted who was gone, and the teardown waited for it until its budget was spent.
        int perHold = Math.Clamp(_maxSpansPerWriteHold, 1, 4_096);
        int scratch = Math.Min(perHold, count);
        string[] names    = System.Buffers.ArrayPool<string>.Shared.Rent(Math.Min(scratch, 4_096));
        string[] services = System.Buffers.ArrayPool<string>.Shared.Rent(Math.Min(scratch, 4_096));
        var      blobs    = System.Buffers.ArrayPool<ReadOnlyMemory<byte>>.Shared.Rent(Math.Min(scratch, 4_096));
        bool[]   pooled   = System.Buffers.ArrayPool<bool>.Shared.Rent(Math.Min(2 * scratch, 8_192));
        int  taken   = 0;
        bool entered = false;
        Exception? flushStartFault = null;
        try
        {
            entered = TryEnterEngine();
            while (entered && taken < count)
            {
                if (!isLast) WaitForRoom();
                int n        = Math.Min(perHold, count - taken);
                int appended = 0;

                for (int j = 0; j < n; j++)
                {
                    names[j]    = batch.Name(taken + j, _pools, out pooled[2 * j]);
                    services[j] = batch.Service(taken + j, _pools, out pooled[2 * j + 1]);
                    blobs[j]    = batch.AttributesForTier(taken + j);
                }

                _lock.EnterWriteLock();
                try
                {
                    // The log's append lock, taken WITHOUT waiting while the engine lock is held:
                    // the one holder that keeps it for long is CommitFlush's persistence barrier
                    // (a drive flush, up to milliseconds), and waiting for it in here would hold
                    // every reader of the hot tier behind that fsync. So on a busy log the engine
                    // lock is let go, the wait happens outside it, and the hold starts over.
                    // Nothing was taken yet, so starting over changes nothing.
                    SpanWriteAheadLog.AppendScope scope;
                    while (!_wal.TryEnterAppendScope(out scope))
                    {
                        _lock.ExitWriteLock();
                        try { _wal.WaitUntilAppendable(); }
                        finally { _lock.EnterWriteLock(); }
                    }

                    // Write-ahead: every span is in the log before it is queryable. If the log
                    // fails part-way, the spans it did take still join the tier — the finally —
                    // and the ones it did not stay out of both.
                    // THE LOG TAKES THE BYTES AS THEY ARRIVED: the ring's UTF-8 name and service go
                    // straight to the UTF-8 append overload, with no string in between (the
                    // item adapter transcodes its strings once, into scratch, for the tests).
                    try
                    {
                        for (; appended < n; appended++)
                        {
                            int i = taken + appended;
                            var h = batch.Header(i);
                            scope.Append(h.TraceId, h.SpanId, h.ParentSpanId, h.StartTimeUnixNano, h.DurationNanos,
                                         h.Kind, h.Status, h.HttpStatusCode,
                                         batch.NameUtf8(i), batch.ServiceUtf8(i), batch.Attributes(i));
                        }
                    }
                    finally
                    {
                        scope.Dispose();
                        // ONE STORE PER SPAN. The insert allocates (a SpanRecord, the tier list's and the
                        // trace index's growth), and one that ran out of memory at span j must leave the
                        // caller counting [0, j): mirrored once at the end of the hold, the whole hold came
                        // back and the tier held [0, j) twice (#138 review).
                        for (int j = 0; j < appended; j++)
                        {
                            AddToHotTierLocked(batch.Header(taken + j), names[j], pooled[2 * j],
                                               services[j], pooled[2 * j + 1], blobs[j]);
                            takenSoFar = taken + j + 1;   // in the log and the tier: what the caller keeps if the next line is the last thing it hears
                        }
                        taken += appended;
                    }

                    // BEST-EFFORT, AS FAR AS THIS BATCH IS CONCERNED. This hold's spans are already
                    // in the log and in the tier; a flush that cannot START changes nothing about
                    // them (TryStartFlushLocked leaves the tier and the log as they were), and the
                    // next hold or due check retries it. Letting the throw out of here ended the
                    // batch after this hold, and the drainer then released the rest of what it had
                    // drained — 384 of every 512 spans, already acknowledged to the exporter, gone.
                    if (IsFlushToBeginLocked())
                    {
                        try     { TryStartFlushLocked(); }
                        catch (Exception ex) { flushStartFault = ex; }   // logged off the lock, below
                    }
                    _insideWriteHoldForTest?.Invoke(taken);
                }
                finally
                {
                    _lock.ExitWriteLock();
                }
                _betweenWriteHoldsForTest?.Invoke(taken);
                LetQueuedWaitersIn();
                if (flushStartFault is not null)
                {
                    NoteFlushStartFailure(flushStartFault);
                    flushStartFault = null;
                }
                _afterWriteHoldForTest?.Invoke(taken);
            }
        }
        finally
        {
            Array.Clear(names, 0, scratch);    // the pool must not keep a tier's strings alive
            Array.Clear(services, 0, scratch);
            Array.Clear(blobs, 0, scratch);
            System.Buffers.ArrayPool<string>.Shared.Return(names);
            System.Buffers.ArrayPool<string>.Shared.Return(services);
            System.Buffers.ArrayPool<ReadOnlyMemory<byte>>.Shared.Return(blobs);
            System.Buffers.ArrayPool<bool>.Shared.Return(pooled);
            if (entered) ExitEngine();
        }
    }

    /// <summary>
    /// Waits until there is room in memory for the next hold's spans, for as long as a flush under way may take on a disk that is well. It begins
    /// one itself when one is due.
    /// </summary>
    /// <exception cref="IOException">
    /// There is none: spans come faster than they can be written, or cannot be written at all. The caller keeps its own and offers them
    /// again, and who sends more is told to come back later.
    /// </exception>
    private void WaitForRoom()
    {
        _lock.EnterReadLock();
        try { if (!IsFullLocked()) return; }
        finally { _lock.ExitReadLock(); }

        long begun = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            Exception? fault = null;
            Task?      flush;
            (int Spans, long Bytes) held;
            _lock.EnterWriteLock();
            try
            {
                if (!IsFullLocked()) return;
                if (IsFlushToBeginLocked())
                {
                    try     { TryStartFlushLocked(); }
                    catch (Exception ex) { fault = ex; }     // logged off the lock, below
                }
                flush = _flushTask;
                held  = UnflushedLocked();
            }
            finally { _lock.ExitWriteLock(); }
            if (fault is not null) NoteFlushStartFailure(fault);

            var left = _longestWaitForRoom - System.Diagnostics.Stopwatch.GetElapsedTime(begun);
            if (flush is null || left <= TimeSpan.Zero || !HasEnded(flush, left))
                throw new IOException(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{held.Spans:N0} spans ({held.Bytes / 1e6:N1} MB) are in memory and in no segment yet, the most there may be. No more are taken in until a flush has written some of them."));
        }

        static bool HasEnded(Task flush, TimeSpan within)
        {
            try { return flush.Wait(within); }
            catch (AggregateException) { return true; }     // CompleteFlush logged it
        }
    }

    private bool IsFullLocked()
    {
        var (spans, bytes) = UnflushedLocked();
        return spans >= _mostUnflushedSpans || bytes >= _mostUnflushedBytes;
    }

    /// <summary>How many spans are in memory and in no file, and what they weigh.</summary>
    private (int Spans, long Bytes) UnflushedLocked() => (_hotSpans.Count + (_flushingSpans?.Count ?? 0), _hotBytes + _flushingBytes);

    // ── A FLUSH THAT CANNOT START IS SAID, AT MOST ONCE A MINUTE ─────────────────
    //
    // The write path swallows it (see WriteBatch) because the batch must go on; the operator must
    // still hear it, and under load every hold past the threshold retries — ten thousand warnings a
    // second would bury the one line that matters. The ingest endpoint's pool warning is the model.

    /// <summary>The shortest gap between two "could not start a flush" warnings.</summary>
    internal static readonly TimeSpan FlushStartWarningInterval = TimeSpan.FromMinutes(1);

    private long _nextFlushStartWarningAt = long.MinValue;   // Environment.TickCount64, ms
    private long _flushStartFailuresSinceWarning;
    private long _flushStartFailures;

    /// <summary>Test hook: flush starts the write path caught and carried on past, since the engine was built.</summary>
    internal long FlushStartFailuresForTest => Interlocked.Read(ref _flushStartFailures);

    private void NoteFlushStartFailure(Exception ex)
    {
        Interlocked.Increment(ref _flushStartFailures);
        Interlocked.Increment(ref _flushStartFailuresSinceWarning);
        long now  = Environment.TickCount64;
        long next = Volatile.Read(ref _nextFlushStartWarningAt);
        if (now < next) return;
        long step = (long)FlushStartWarningInterval.TotalMilliseconds;
        if (Interlocked.CompareExchange(ref _nextFlushStartWarningAt, now + step, next) != next) return;

        LogFlushStartFailed(_logger, ex, Interlocked.Exchange(ref _flushStartFailuresSinceWarning, 0));
    }

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error,
        Message = "Could not start a hot-tier flush ({Failures} failed start(s) since the last warning) — the spans "
                + "stay in the hot tier and in spans.wal, the batch carries on, and the next write hold or due check retries")]
    private static partial void LogFlushStartFailed(ILogger logger, Exception ex, long failures);

    /// <summary>
    /// One span into a held log scope, from an ingest ITEM: the log takes UTF-8 and the item
    /// carries strings, so the name and service are transcoded here, into the stack (or a pooled
    /// buffer for a pathological name). The production path no longer comes through here — the
    /// drainer hands the ring's UTF-8 straight to the log (<see cref="WriteRaw"/>) — and it stays
    /// for the WAL tests' single-span helper, which appends an item the way the engine once did.
    /// </summary>
    internal static void AppendTranscoded(in SpanWriteAheadLog.AppendScope scope, SpanIngestItem item)
    {
        string name    = item.Name        ?? string.Empty;
        string service = item.ServiceName ?? string.Empty;

        // UTF-8 never needs more than 3 bytes per UTF-16 unit (a surrogate pair is 4 for 2).
        int maxBytes = (name.Length + service.Length) * 3;
        byte[]? rented = null;
        Span<byte> buf = maxBytes <= 1024
            ? stackalloc byte[1024]
            : (rented = System.Buffers.ArrayPool<byte>.Shared.Rent((name.Length + service.Length) * 3));
        try
        {
            int n = System.Text.Encoding.UTF8.GetBytes(name, buf);
            int s = System.Text.Encoding.UTF8.GetBytes(service, buf[n..]);
            scope.Append(item.TraceId, item.SpanId, item.ParentSpanId, item.StartTimeUnixNano, item.DurationNanos,
                         item.Kind, item.Status, item.HttpStatusCode,
                         buf[..n], buf.Slice(n, s), item.AttributesBytes);
        }
        finally
        {
            if (rented is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// The longest <see cref="WriteSpans"/> waits, after a hold, for readers or a writer that queued
    /// up behind it to get in — 100 µs, about one hold. See <see cref="LetQueuedWaitersIn"/>.
    /// </summary>
    internal static readonly long ReaderHandoffTicks = System.Diagnostics.Stopwatch.Frequency / 10_000;

    /// <summary>Test seam: <see cref="ReaderHandoffTicks"/>, so a test can make the hand-off wait as long as its reader needs.</summary>
    internal long _readerHandoffTicks = ReaderHandoffTicks;

    /// <summary>
    /// Called between two write holds: if readers are queued on the engine lock, spins — never
    /// sleeps — until one of them is in, or until <see cref="ReaderHandoffTicks"/> has passed.
    ///
    /// <para>WITHOUT IT A READER STARVES FOR AS LONG AS THE DRAINER IS BUSY, and that was measured,
    /// not assumed: <c>TraceAggregateLockProbe</c> completed ONE point lookup in 29 ms of batched
    /// ingest, against 881 with a hold per span. <c>ReaderWriterLockSlim</c> wakes the queued
    /// readers when a writer exits, but a woken reader needs microseconds to run and the drainer
    /// re-enters within nanoseconds — the lock has no fairness to stop it barging. A hold per span
    /// hid this because the gaps between holds were as frequent as the holds, and a SPINNING reader
    /// caught one; holds of 128 back to back leave no gap a sleeping reader can reach. Under
    /// sustained overload, which is when the drainer never parks, the trace UI would stop answering.
    /// </para>
    ///
    /// <para>ONE READER IN IS ENOUGH. The next <c>EnterWriteLock</c> then waits for it — and for every
    /// reader the same wake-up let in — while blocking NEW readers, which is the lock's ordinary
    /// writer preference. So readers and the drainer alternate in groups, and a reader waits for at
    /// most one hold instead of for the whole backlog. Bounded, because a queued reader may have been
    /// cancelled or descheduled, and the drainer must not idle for a reader that is not coming.</para>
    ///
    /// <para>A QUEUED WRITER IS BARGED THE SAME WAY, and is let in the same way. The engine's other
    /// writer is the flush, changing places. <c>ReaderWriterLockSlim</c> wakes it when the drainer
    /// exits, and the drainer's next <c>EnterWriteLock</c> can take the lock before the woken thread does (measured:
    /// 5 of 5 warm runs, <c>A_writer_queued_behind_a_hold_gets_in_before_the_next_one</c>), so a flush
    /// publish — and the WAL commit and tier release behind it — waited for ingest to go quiet. The
    /// spin ends when the waiting-writer count falls below what it was: the woken writer has left its
    /// wait, and with the drainer outside the lock nothing stands between it and the lock.</para>
    /// </summary>
    private void LetQueuedWaitersIn()
    {
        int writersQueued = _lock.WaitingWriteCount;
        if (writersQueued == 0 && _lock.WaitingReadCount == 0) return;
        _handoffWaitingForTest?.Invoke();
        long deadline = System.Diagnostics.Stopwatch.GetTimestamp() + _readerHandoffTicks;
        var  spin     = new SpinWait();
        while ((writersQueued > 0 && _lock.WaitingWriteCount >= writersQueued)          // none of them in yet
            || (_lock.WaitingReadCount > 0 && _lock.CurrentReadCount == 0))              // no reader in yet
        {
            if (System.Diagnostics.Stopwatch.GetTimestamp() >= deadline) return;
            spin.SpinOnce(sleep1Threshold: -1);   // never Sleep(1): a millisecond is ten holds
        }
    }

    /// <summary>Test hook: the engine lock itself, so a test can queue a reader on it at an exact point.</summary>
    internal ReaderWriterLockSlim LockForTest => _lock;

    /// <summary>Test seam: called INSIDE each write hold of <see cref="WriteSpans"/>, after the spans joined the tier.</summary>
    internal Action<int>? _insideWriteHoldForTest;

    /// <summary>
    /// Test seam: called between two write holds of <see cref="WriteSpans"/> — the lock just released,
    /// the hand-off (<see cref="LetQueuedWaitersIn"/>) not yet decided — with the spans taken so far.
    /// A test queues a writer here, behind a holder it controls, so whether the next hold waits for
    /// it is decided by the hand-off and not by which thread the scheduler runs first.
    /// </summary>
    internal Action<int>? _betweenWriteHoldsForTest;

    /// <summary>Test seam: <see cref="LetQueuedWaitersIn"/> found a reader or a writer queued and is about to wait for it.</summary>
    internal Action? _handoffWaitingForTest;

    /// <summary>
    /// Test hook: the live log. Lets a test hold the log and the hot tier side by side — the pair
    /// the write path must keep equal — and reach the log's own seams.
    /// </summary>
    internal SpanWriteAheadLog WalForTest => _wal;

    /// <summary>
    /// Materialises a span into the hot tier and its trace index — the ONE insert, shared by live
    /// ingest (either door: the ring's raw batches and the item adapter) and WAL replay. Replay
    /// must not append to the log it is reading from, so it comes in here directly.
    ///
    /// <para><paramref name="attributes"/> is memory the tier keeps for the tier's whole life —
    /// the item's own array, or a copy taken out of the ring's arena. Never a view of the arena:
    /// the lock-free aggregate passes read these records after the lock is gone, and an arena
    /// chunk is reused the instant its last span is drained.</para>
    /// </summary>
    private void AddToHotTierLocked(
        in SpanHeader h, string name, bool namePooled, string service, bool servicePooled,
        ReadOnlyMemory<byte> attributes)
    {
        var record = new SpanRecord
        {
            TraceId           = h.TraceId,
            SpanId            = h.SpanId,
            ParentSpanId      = h.ParentSpanId,
            StartTimeUnixNano = h.StartTimeUnixNano,
            DurationNanos     = h.DurationNanos,
            // ONE STRING PER DISTINCT NAME AND SERVICE IN THE TIER (TI#5), the pool's shared
            // instance rather than the fresh copy every span arrives with. A full pool hands the
            // span's own string back and the span is kept all the same; the budget then charges it.
            Name              = name,
            ServiceName       = service,
            Kind              = h.Kind,
            Status            = h.Status,
            HttpStatusCode    = h.HttpStatusCode,  // promoted — no attrs deserialization

            // THE BLOB, NOT A DICTIONARY, AND THAT IS WHAT THIS LOCK HOLD IS. The mapper already
            // produced these bytes; inflating them here into a Dictionary plus a string per key
            // and a box per value cost 3.5 µs and 1 496 B per span — 68 % of the CPU and 91 % of
            // the allocation of a WriteSpan — inside the engine's EXCLUSIVE write lock, to
            // reproduce a map nothing on the ingest path ever reads. SpanRecord.Attributes decodes
            // it on demand at the four sites that do (TraceQL, GetAttr on ROOT spans, the trace
            // detail DTO), and the flush hands the same bytes to the file's columns untouched.
            AttributesBytes   = attributes,
        };

        // WHAT CAN RUN OUT OF MEMORY COMES FIRST, and nothing is in the tier then: the drainer offers this
        // span again, and one that was in the list without its place in the trace index was there twice after that.
        int offset = _hotSpans.Count;
        _hotSpans.EnsureCapacity(offset + 1);
        if (!_traceIdx.TryGetValue(h.TraceId, out var offsets))
        {
            offsets = new List<int>(4);
            _traceIdx[h.TraceId] = offsets;
        }
        offsets.EnsureCapacity(offsets.Count + 1);
        _hotStarts.Append(h.StartTimeUnixNano);   // the last that can throw, and changes nothing when it does

        offsets.Add(offset);
        _hotSpans.Add(record);
        _hotBytes += HotSpanBytes(attributes.Length)
                   + (namePooled    ? 0 : SpanStringPools.UnpooledStringBytes(name))
                   + (servicePooled ? 0 : SpanStringPools.UnpooledStringBytes(service));

        _hotSince ??= DateTime.UtcNow;
    }

    /// <summary>A replayed item, through the one insert: interned exactly as live ingest is.</summary>
    private void AddToHotTierLocked(SpanIngestItem item)
    {
        string name    = _pools.Name(item.Name ?? string.Empty, out bool namePooled);
        string service = _pools.Service(item.ServiceName ?? string.Empty, out bool servicePooled);
        AddToHotTierLocked(HeaderOf(item), name, namePooled, service, servicePooled, item.AttributesBytes ?? []);
    }

    /// <summary>An item's fixed fields as a <see cref="SpanHeader"/> — the lengths and arena fields are the ring's and stay 0.</summary>
    internal static SpanHeader HeaderOf(SpanIngestItem item) => new()
    {
        TraceId           = item.TraceId,
        SpanId            = item.SpanId,
        ParentSpanId      = item.ParentSpanId,
        StartTimeUnixNano = item.StartTimeUnixNano,
        DurationNanos     = item.DurationNanos,
        Kind              = item.Kind,
        Status            = item.Status,
        HttpStatusCode    = item.HttpStatusCode,
    };

    // ── Flush ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// SYNCHRONOUSLY writes what is in memory when it is called: waits out any
    /// in-flight background flush first, then runs the write on the calling thread; the spans of a flush that
    /// has failed first, then the live tier. It ends with the first that fails, and does not wait for the time of the next try.
    /// No-op when empty. Used on shutdown and by tests; the periodic path is
    /// <see cref="FlushIfDue"/>.
    /// </summary>
    internal void FlushHotTier()
    {
        // A heavy phase for its whole duration — it publishes a segment and commits the log,
        // which is precisely what the teardown must not free the lock underneath. Refused once
        // shutdown has begun: the teardown has already taken the final flush, and a second one
        // arriving from the drainer's own disposal (DI decides which of the two runs first) would
        // be racing it for the same tier.
        if (!TryBeginHeavyPhase()) return;
        try { FlushHotTierCore(); }
        finally { EndHeavyPhase(); }
    }

    private void FlushHotTierCore()
    {
        List<SpanRecord>? last = null;      // the live tier of the call: what comes after it has gone is not waited for
        while (true)
        {
            Task?                 inflight;
            List<SpanRecord>?     snapshot = null;
            TaskCompletionSource? done     = null;
            _lock.EnterWriteLock();
            try
            {
                last   ??= _hotSpans;
                inflight = _flushTask;
                if (!_flushInProgress)
                {
                    if (last != _hotSpans && last != _flushingSpans) return;
                    if (_flushingSpans is null && _hotSpans.Count == 0) return;
                    // Publish the INLINE flush as the in-flight one as well. Without a task
                    // to wait on, a second caller (the drainer's dispose overlapping the
                    // engine's) saw _flushInProgress with _flushTask still null and spun the
                    // write lock flat out for the whole multi-second build.
                    // BUILT BEFORE THE SNAPSHOT IS TAKEN: allocated after it, a throw here left
                    // _flushInProgress set with no task to wait on and nothing to complete it —
                    // this very loop then spun on it for ever. See TakeSnapshotLocked.
                    done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (_flushingSpans is null) TakeSnapshotLocked();
                    snapshot         = _flushingSpans;
                    _flushInProgress = true;
                    _flushTask       = done.Task;
                }
            }
            finally { _lock.ExitWriteLock(); }

            if (snapshot is null)
            {
                try { inflight?.Wait(); } catch { /* CompleteFlush logged it */ }
                continue;
            }

            // On this thread — the caller wants it durable NOW.
            bool isWritten;
            try     { isWritten = CompleteFlush(snapshot); }
            finally { done!.TrySetResult(); }
            if (!isWritten || snapshot == last) return;
        }
    }

    /// <summary>
    /// Flushes only when the hot tier has earned a file: enough spans to be worth the packing
    /// AND old enough (<see cref="_hotFlushAge"/>), or old enough that they should be on disk for
    /// merging and retention whatever their number
    /// (<see cref="MaxHotAge"/>). Called on <see cref="Ingestion.SpanDrainer"/>'s tick; spans that
    /// do not meet either bar stay in memory, durable through the WAL. A tier that reaches its
    /// byte budget or the span cap is flushed by the write path, without waiting for this. A flush that
    /// failed is tried again here when nothing comes that would have it tried sooner.
    ///
    /// <para><b>THE AGE BAR IS WHAT KEEPS A SEGMENT A SEGMENT.</b> This used to flush any tier of
    /// <see cref="MinSegmentSpans"/> on every 30-second tick, so at a hundred spans a second —
    /// a modest production install — the tier never came near its budget: it wrote a ~3 000-span
    /// segment every 30 s, 120 an hour, each with its sort, its tables and an fsync, and every one
    /// of them a file the reads and the merges then had to handle. Five minutes of the same traffic
    /// is one segment of ~30 000 spans.</para>
    /// </summary>
    internal void FlushIfDue()
    {
        _lock.EnterWriteLock();
        try
        {
            if (IsFlushToBeginLocked() || (_flushingSpans is null && IsOldEnough())) TryStartFlushLocked();
        }
        finally { _lock.ExitWriteLock(); }

        bool IsOldEnough()
        {
            if (_hotSpans.Count == 0 || _hotSince is not { } since) return false;
            var age = FlushClockNow() - since;
            return (_hotSpans.Count >= MinSegmentSpans && age >= _hotFlushAge) || age >= MaxHotAge;
        }
    }

    /// <summary>How old the hot tier must be before a due check writes it (<see cref="TracesOptions.HotTierFlushAge"/>).</summary>
    private readonly TimeSpan _hotFlushAge;

    /// <summary>Test seam: the clock <see cref="FlushIfDue"/> measures the tier's age against. Null: the wall clock.</summary>
    internal Func<DateTime>? _flushClockForTest;

    private DateTime FlushClockNow() => _flushClockForTest?.Invoke() ?? DateTime.UtcNow;

    /// <summary>
    /// Whether there is a flush to begin that does not wait for its age. The spans of one that has failed come before the live tier, once their
    /// pause is over; the live tier when it has reached its size, whichever comes first: the
    /// count bounds what a span costs beyond its bytes; the bytes bound what a
    /// span carrying a SQL statement or a stack would otherwise make of 50 000.
    /// </summary>
    private bool IsFlushToBeginLocked() =>
        _flushingSpans is not null
            ? !_flushInProgress && IsPauseOver()
            : _hotSpans.Count >= HotFlushThreshold || _hotBytes >= _hotTierBudgetBytes;

    /// <summary>
    /// A flush that failed is not tried again at once: it takes as much work as one that does not, and the disk is seldom well again a
    /// moment later. A second, then two, at last ten.
    /// </summary>
    private bool IsPauseOver() => _failedFlushes == 0 || _clock.GetTimestamp() >= _nextFlushAt;

    private const int LongestFlushPauseSeconds = 10;

    /// <summary>
    /// Detaches the hot tier for a flush: its spans become <see cref="_flushingSpans"/>, a fresh list
    /// takes its place, and the WAL opens its two-generation window. Caller holds the
    /// write lock, there are none of a failed flush, and it hands them to <see cref="CompleteFlush"/>.
    ///
    /// <para><b>NOTHING AFTER THE LOG OPENS ITS WINDOW MAY THROW</b> — every allocation the detach
    /// needs is made before <see cref="SpanWriteAheadLog.BeginFlush"/>, and after it there are only
    /// stores (<see cref="DetachTierLocked"/>). The name pool used to be built AFTER the window
    /// opened and the tier was detached, and an <see cref="OutOfMemoryException"/> there (the 512 MB
    /// stand runs a 384 MB heap hard limit, and has run out) left the snapshot referenced by
    /// nothing — up to 50 000 spans invisible to every query until a restart — and the window open
    /// for good: every later flush met "already open", so the tier and the log grew without bound.
    /// Allocated first, a failure leaves the tier and the log exactly where they were.</para>
    /// </summary>
    private void TakeSnapshotLocked()
    {
        var nextTier   = new List<SpanRecord>();
        var nextStarts = new SpanStartIndex(nextTier, _hotStarts);   // continues where this tier's left off
        var nextNames  = _pools.CreateNamePool();

        // The log opens its window only now, and first of the two: if BeginFlush throws, the tier
        // must still be where it was — detaching first would strand the snapshot with no flush to
        // carry it and no caller holding a reference.
        _wal.BeginFlush();
        DetachTierLocked(nextTier, nextStarts, nextNames);
    }

    /// <summary>
    /// The detach itself, once the log's window is open: stores and a <c>Clear</c>, nothing that
    /// allocates or throws. <paramref name="nextTier"/>, its <paramref name="nextStarts"/> and
    /// <paramref name="nextNames"/> were built by the caller before the window opened. The snapshot
    /// takes its start index with it. Under _lock(write).
    /// </summary>
    private void DetachTierLocked(
        List<SpanRecord> nextTier, SpanStartIndex nextStarts, Ameto.Core.StringInternPool nextNames)
    {
        _flushingSpans  = _hotSpans;
        _flushingStarts = _hotStarts;
        _hotSpans  = nextTier;
        _hotStarts = nextStarts;
        _traceIdx.Clear();
        _hotSince = null;
        _flushingBytes = _hotBytes;
        _hotBytes      = 0;
        // SHED ON FLUSH: the next tier interns into an empty name pool, so the pool never holds
        // more than one tier's distinct names. Safe at any moment — the tier stores the shared
        // instances, never pool indices, so nothing that was handed out can change meaning.
        _pools.InstallNames(nextNames);
    }

    /// <summary>
    /// Test seam: the background flush task is about to be started, with the log's window already
    /// open and the tier not yet detached. Throwing from it is <c>Task.Start</c> failing — the
    /// thread pool's queue could not take the work item. Null in production.
    /// </summary>
    internal Action? _beforeFlushTaskStartForTest;

    /// <summary>
    /// Starts a background flush unless one is already running — or the engine is shutting
    /// down. <see cref="TryBeginHeavyPhase"/> is the FENCE that lets the teardown free the lock
    /// safely: without it a span arriving between the final drain and <c>_lock.Dispose()</c>
    /// could start a flush that publishes its segment and then faults trying to commit the WAL,
    /// leaving a segment on disk whose spans the log still replays — permanent duplicates.
    /// Spans refused here stay in the hot tier AND in the WAL, so the next start replays them.
    ///
    /// <para><b>A START THAT THROWS CHANGES NOTHING, AND GIVES ITS SLOT BACK.</b> The slot used to
    /// be released only from inside the task, so a throw before the task existed leaked one per
    /// attempt — and every due check and every hold over the threshold is an attempt — until the
    /// teardown spent its whole budget waiting for phases that would never end and left the engine
    /// frozen. Now everything that can fail runs while nothing has been touched: the next tier, its
    /// name pool and the task are built first; <c>BeginFlush</c> changes nothing when it throws; a
    /// task that cannot be started closes the window it opened (<c>AbandonFlush</c>, which leaves the
    /// log as a failed flush does: every entry still replays); and only a STARTED task is followed
    /// by the detach, which is stores alone. The task may begin while the detach is still running
    /// — it reads the snapshot list, which nothing appends to while this caller holds the write
    /// lock, and it touches the engine's fields only under that lock.</para>
    /// </summary>
    private void TryStartFlushLocked()
    {
        if (_flushInProgress || (_flushingSpans is null && _hotSpans.Count == 0)) return;
        // The slot is claimed BEFORE the tier is detached. Claimed after, there would be an
        // instant in which the spans are in neither tier and nothing counts the task that holds
        // them — the one state the teardown must never mistake for quiet.
        if (!TryBeginHeavyPhase()) return;
        bool started = false;
        try
        {
            // Those of a flush that failed first: they have left the tier, and the log's window is open for them.
            bool isAgain   = _flushingSpans is not null;
            var snapshot   = _flushingSpans ?? _hotSpans;
            var nextTier   = isAgain ? null : new List<SpanRecord>();
            var nextStarts = isAgain ? null : new SpanStartIndex(nextTier!, _hotStarts);   // continues where this tier's left off
            var nextNames  = isAgain ? null : _pools.CreateNamePool();
            var flush      = new Task(() =>
            {
                try     { CompleteFlush(snapshot); }
                finally { EndHeavyPhase(); }
            }, TaskCreationOptions.DenyChildAttach);            // what Task.Run passes

            if (!isAgain) _wal.BeginFlush();
            try
            {
                _beforeFlushTaskStartForTest?.Invoke();
                flush.Start(TaskScheduler.Default);
            }
            catch
            {
                if (!isAgain) _wal.AbandonFlush();              // flag-only, no I/O — fine under the lock
                throw;
            }
            started = true;                                     // the slot is the task's to release now

            if (!isAgain) DetachTierLocked(nextTier!, nextStarts!, nextNames!);
            _flushInProgress = true;
            _flushTask       = flush;
        }
        finally
        {
            if (!started) EndHeavyPhase();
        }
    }

    /// <summary>
    /// The heavy half of a flush, OFF the engine lock: writes the spans as a file, then takes the lock
    /// only to change places — the file into the list, the spans out of memory — and lets the log go of
    /// them. Whether they are in a file now.
    ///
    /// <para>WHEN THEY ARE NOT, NOTHING HAS CHANGED, and nothing is made: the spans are where every read finds them,
    /// the log has every one of them too, its window open for them, and they are the next to be written. They used to be
    /// put back into the tier in front of those that had come since, which takes memory, a list and two indexes of all of
    /// them; there being none is one of the reasons for a flush to fail, and the next one that went through then had the log let
    /// go of spans that no file had.</para>
    /// </summary>
    private bool CompleteFlush(List<SpanRecord> snapshot)
    {
        SpanSegment? file    = null;
        Exception?   failure = null;
        try
        {
            _beforeSegmentWrite?.Invoke();   // test seam: parks a flush mid-build
            file = _store.Write(snapshot);
        }
        catch (Exception ex) { failure = ex; }

        int  failures = 0;
        bool isToSay  = false;
        try
        {
            // ── The change of places. _flushInProgress deliberately STAYS set: it is
            //    what stops another flush opening a WAL cycle before this one commits.
            if (file is not null)
            {
                _lock.EnterWriteLock();
                try
                {
                    _store.Add(file);
                    _flushingSpans  = null;       // the file has them now
                    _flushingStarts = null;
                    _flushingBytes  = 0;
                }
                catch (Exception ex) { failure = ex; }
                finally { _lock.ExitWriteLock(); }
            }

            // ── Commit the log OFF the lock: it relocates the tail and issues two
            //    whole-mapping device flushes. Under the exclusive lock that would stall
            //    every ingest and query for the duration. A failure here is survivable and
            //    reported: the header keeps the flushed generation, and those spans replay at the next
            //    start beside the file that has them. So they do when the process ends between the
            //    file's name and this. A trace by its id and a search show each of them once then; the statistics,
            //    the trace list and the map count them twice.
            if (failure is null)
            {
                try { _wal.CommitFlush(); }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "Span WAL commit failed after publishing {File} — its spans will replay on the next start",
                        file!.FilePath);
                }
            }
        }
        finally
        {
            // Reopening the gate is the LAST thing and it always happens: an exception
            // anywhere above would otherwise leave _flushInProgress wedged true — no
            // further flush would ever start, and FlushHotTier/Dispose would spin.
            _lock.EnterWriteLock();
            try
            {
                _flushInProgress = false;
                _flushTask       = null;
                if (failure is null) _failedFlushes = 0;
                else
                {
                    long now     = _clock.GetTimestamp();
                    int  pause   = Math.Min(LongestFlushPauseSeconds, 1 << Math.Min(_failedFlushes, 10));
                    failures     = ++_failedFlushes;
                    _nextFlushAt = now + pause * _clock.TimestampFrequency;
                    isToSay      = failures == 1 || _clock.GetElapsedTime(_flushFailureSaidAt, now) >= FlushStartWarningInterval;
                    if (isToSay) _flushFailureSaidAt = now;
                }
            }
            finally { _lock.ExitWriteLock(); }
        }

        if (failure is null)
            _logger.LogInformation("Flushed {Count} spans to {File}", snapshot.Count, file!.FilePath);
        else if (isToSay)
            _logger.LogError(failure, "Failed to flush hot-tier spans to cold storage ({Failures} time(s) in a row) — {Count} spans stay in memory and in the span WAL until they can be written", failures, snapshot.Count);
        return failure is null;
    }

    // ── Work on the files, by the background worker ───────────────────────────────

    /// <summary>
    /// Finds the files of the directory. Spans are taken in and reads are answered meanwhile, from what
    /// is in memory (<see cref="Availability"/>); a flush waits for the end of it.
    /// </summary>
    /// <param name="ct">The caller is to end: files an earlier version left are set aside by the next start then.</param>
    internal void LoadColdSegments(CancellationToken ct = default)
    {
        if (!TryBeginHeavyPhase()) return;
        try { _store.Load(ct); }
        finally { EndHeavyPhase(); }
    }

    /// <summary>
    /// Merges files for as long as some are worth it. How many merges were made. It ends early when it is
    /// cancelled or the engine begins to stop, and what a merge had written by then goes: its sources are
    /// all there.
    /// </summary>
    internal int CompactSmallSegments(CancellationToken ct = default)
    {
        // ONE heavy phase for the whole run, not one a merge: the teardown waits for what it counts, and
        // between two merges it would see nothing.
        if (!TryBeginHeavyPhase()) return 0;
        try
        {
            _inCompactionRunForTest?.Invoke();   // test seam: parks a run inside its heavy phase
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping.Token);
            int merges = _store.Merge(_rewriteGate, stop.Token);
            if (merges > 0) _logger.LogInformation("Merged span segments {Count} time(s); there are {Files} now", merges, _store.Files.Length);
            return merges;
        }
        finally { EndHeavyPhase(); }
    }

    /// <summary>Asks again for what the file system refused, as far as it is due: files that did not open, deletions.</summary>
    internal void RetryColdSegments(CancellationToken ct = default)
    {
        if (!TryBeginHeavyPhase()) return;
        try { _store.Retry(ct); }
        finally { EndHeavyPhase(); }
    }

    /// <summary>How long until <see cref="RetryColdSegments"/> has something to ask for; null when nothing was refused.</summary>
    internal TimeSpan? NextRetryIn => _store.NextRetry() - _clock.GetUtcNow();

    // ── A read's view ─────────────────────────────────────────────────────────

    /// <summary>
    /// The unflushed spans as two runs — the detached flush snapshot, then the live tier — taken
    /// UNDER the read lock and walked AFTER it. Taking it is O(1) and allocates nothing.
    ///
    /// <para><b>WHY A RUN IS SAFE TO WALK WITHOUT THE LOCK.</b> Each is a prefix of a
    /// <c>List&lt;SpanRecord&gt;</c>'s backing array, and nothing ever writes inside that prefix:
    /// <c>_hotSpans</c> only grows (an <c>Add</c> writes past the captured count, or into a NEW
    /// array, leaving this one as it was); a flush SWAPS it for a fresh list instead of clearing it;
    /// the detached snapshot is never
    /// mutated: a flush sorts places, not the list (<see cref="SpanOrder.Sort"/>). A <c>SpanRecord</c>
    /// is init-only. So the elements a run covers cannot change while it is walked.</para>
    ///
    /// <para><b>BOTH RUNS, ALWAYS.</b> Every reader of the unflushed spans reads the snapshot as well
    /// as the live tier. Once the segment build moved off the lock, the detached snapshot — up to
    /// <see cref="HotFlushThreshold"/> spans — belonged to neither tier for the build's whole
    /// duration, so the trace list, per-service stats, volume sparkline and service graph each
    /// carried a rolling hole just behind the live edge; at load, where flushes run back to back,
    /// that hole was close to permanent. Tier order is the snapshot, then the live tier: the
    /// snapshot left the tier before anything now in it arrived.</para>
    ///
    /// <para><b>EACH RUN WITH ITS START INDEX</b> (#94), captured in the same hold and safe to read
    /// after it for the reason <see cref="SpanStartIndex"/> gives. A run whose index is not the one
    /// built for its list, or does not count exactly its spans, is captured UNINDEXED and walked
    /// whole — the pairing is maintained at four sites by hand, and a slip at one of them must cost
    /// speed, never rows. <see cref="UnindexedCapturesForTest"/> counts it happening.</para>
    /// </summary>
    private readonly ref struct UnflushedRuns(
        ReadOnlySpan<SpanRecord> flushing, SpanStartView flushingStarts,
        ReadOnlySpan<SpanRecord> hot,      SpanStartView hotStarts, int hotTraces)
    {
        public readonly ReadOnlySpan<SpanRecord> Flushing       = flushing;
        public readonly SpanStartView            FlushingStarts = flushingStarts;
        public readonly ReadOnlySpan<SpanRecord> Hot            = hot;
        public readonly SpanStartView            HotStarts      = hotStarts;

        /// <summary>How many traces the spans of the live tier are of.</summary>
        public readonly int                      HotTraces      = hotTraces;
    }

    /// <summary>See <see cref="UnflushedRuns"/>. Caller holds the read lock.</summary>
    private UnflushedRuns UnflushedRunsLocked()
    {
        var flushing = _flushingSpans;
        return new(
            flushing is not null ? CollectionsMarshal.AsSpan(flushing) : default, StartViewLocked(_flushingStarts, flushing),
            CollectionsMarshal.AsSpan(_hotSpans),                                StartViewLocked(_hotStarts, _hotSpans), _traceIdx.Count);
    }

    /// <summary>The start view of <paramref name="list"/>, or an unindexed one when the index is not provably its own.</summary>
    private SpanStartView StartViewLocked(SpanStartIndex? index, List<SpanRecord>? list)
    {
        if (list is null) return default;
        if (index is not null && ReferenceEquals(index.Owner, list) && index.Count == list.Count)
            return index.View(list.Count);
        Interlocked.Increment(ref _unindexedCaptures);
        return default;
    }

    private long _unindexedCaptures;

    /// <summary>Test hook: runs captured without a start index they could prove was theirs. Zero in a healthy engine.</summary>
    internal long UnindexedCapturesForTest => Interlocked.Read(ref _unindexedCaptures);

    /// <summary>Test hook: the live tier's start index, captured as a reader captures it.</summary>
    internal SpanStartView HotStartsForTest
    {
        get
        {
            _lock.EnterReadLock();
            try     { return _hotStarts.View(_hotSpans.Count); }
            finally { _lock.ExitReadLock(); }
        }
    }

    /// <summary>Test hook: the unflushed spans the start indexes keep out of their blocks' ranges (#127).</summary>
    internal int HotOutliersForTest
    {
        get
        {
            _lock.EnterReadLock();
            try     { return _hotStarts.Outliers + (_flushingStarts?.Outliers ?? 0); }
            finally { _lock.ExitReadLock(); }
        }
    }

    /// <summary>
    /// ALL SPANS THERE ARE AT ONE MOMENT, each once: those in memory and the list of the files, which
    /// it holds until it is disposed of. What it has in memory needs no holding: see <see cref="UnflushedRuns"/>.
    /// </summary>
    private readonly ref struct StoreView(UnflushedRuns runs, SegmentList list)
    {
        public readonly UnflushedRuns Runs = runs;
        public readonly SegmentList   List = list;

        /// <summary>By the start of their last span, the latest first.</summary>
        public SpanSegment[] Files => List.Files;

        public void Dispose() => List.LetGo();
    }

    private StoreView TakeView()
    {
        _lock.EnterReadLock();
        try
        {
            var view = new StoreView(UnflushedRunsLocked(), _store.Hold());
            _viewTakenForTest?.Invoke(view.Runs.Flushing.ToArray(), view.Runs.Hot.ToArray(), view.Files);
            return view;
        }
        finally { _lock.ExitReadLock(); }
    }

    /// <summary>
    /// Test seam: what a read has just taken — the snapshot's spans, the live tier's, the files — on its thread
    /// and inside its one hold of the lock: a race test holds the answer against exactly these.
    /// </summary>
    internal Action<SpanRecord[], SpanRecord[], SpanSegment[]>? _viewTakenForTest;

    /// <summary>
    /// The teardown. One caller runs it; the other five — the container holds this instance
    /// under six interfaces, and <c>TraceStorageHostedService</c> disposes it as well — await it.
    /// Returning early on the exchange is what let a test fixture delete the data directory, or
    /// a process exit, run on top of a flush that was still writing a segment.
    /// </summary>
    public ValueTask DisposeAsync() => _teardown.Run(ref _disposed, DisposeCoreAsync);

    /// <summary>
    /// The synchronous bridge, kept because <see cref="IDisposable"/> is how most of this
    /// engine's callers still stop it. It blocks on the same teardown; nothing on that path
    /// captures a synchronisation context, so there is none to deadlock against.
    /// </summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// In the order the lifetime invariant needs: final flush (while writes are still open, so
    /// it is an ordinary heavy phase and the wait below covers it) → close the door on writes,
    /// new heavy phases and new readers → wait out running heavy phases → wait out callers
    /// inside the engine → free the lock, the files and the log. Both waits share one budget. A merge
    /// is told to give up first of all: its sources are all there, and what it has written is nobody's.
    ///
    /// <para>RUNNING OUT OF THE BUDGET FREES NOTHING. A merge wedged on a network volume is still
    /// reading its files; closing them underneath it
    /// is the use-after-free this gate exists to prevent, and hanging the host instead is not an
    /// improvement on it. The engine is left allocated with an Error naming what is still
    /// running — the process is on its way out, and a leaked lock for its last second costs
    /// nothing.</para>
    ///
    /// <para>ONE BUDGET, AND THE FINAL FLUSH SPENDS IT TOO — deliberately. What the budget bounds is
    /// how long this teardown holds up the host's stop, and that is one number however the time is
    /// divided. A slow final flush leaving the heavy-phase wait little or nothing is the right
    /// trade: running out is SAFE by construction (the engine is left frozen, not freed, and the WAL
    /// replays whatever the flush did not commit), and a disk slow enough to eat the budget in a
    /// flush is the same disk the wedged merge is on. A fresh budget per wait would double the
    /// worst-case stop to a minute — twice what the host allots its whole shutdown, and far past a
    /// container runtime's kill — to reach the same frozen state later. So the budget stays shared, and is a token rather
    /// than a deadline only so that a test can decide the instant it is spent
    /// (<see cref="_shutdownBudgetForTest"/>) instead of a disk's fsync latency deciding it.</para>
    ///
    /// <para>A WAIT THAT CANNOT BE SET UP — out of memory, past the owner builder's tries — ends neither the teardown nor
    /// the waiting: what it waited for is polled for, within the same budget (<see cref="SharedTeardown.Poll"/>), and a
    /// line says so. It used to throw out of here, and the engine stayed allocated with its log open and no line saying so.</para>
    ///
    /// <para>No lock, using or other finally in this method's own body (a fact holds it to that): from such a wait on, every
    /// finally of the method is skipped until an await suspends and resumes (<see cref="OwnerAsync"/>'s remarks). The
    /// budget's source is disposed by hand at each way out, and every line is guarded (#137): a line that runs out of
    /// memory after four seconds of failed registrations may not end the teardown before the log is closed.</para>
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task DisposeCoreAsync()
    {
        var clockBudget = _shutdownBudgetForTest is null
            ? new CancellationTokenSource(_shutdownWaitBudget > TimeSpan.Zero ? _shutdownWaitBudget : TimeSpan.Zero)
            : null;
        CancellationToken budget = (clockBudget ?? _shutdownBudgetForTest!).Token;

        try { _stopping.Cancel(); }
        catch (Exception) { /* a merge then goes on to its end, and is waited for below */ }

        // ── Final flush, BEFORE the close, so it goes through the ordinary heavy-phase path.
        //    It waits out an in-flight background flush and then drains the tier — a clean stop
        //    commits the WAL and leaves nothing to replay. A failure leaves every span in the
        //    log, and FreeAtShutdown says how many. Off this thread and bounded, because the
        //    wait inside it is a blocking Task.Wait on whatever flush is already running.
        //    How it ended is read off its task: the await throws only when it cannot be set up,
        //    and the flush is then still at work — not failed — and polled for (#178).
        Task? flush = null;
        try
        {
            flush = Task.Run(FlushHotTier);
            await flush.WaitAsync(budget).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        catch (Exception ex)
        {
            if (flush is not null)
            {
                SharedTeardown.Poll(flush, budget);
                LogWaitNotSetUp(ex, "the final span flush");
            }
            else
            {
                try { _logger.LogError(ex, "The final span flush could not be started — the WAL replays the tier next start"); }
                catch (Exception) { /* the line is lost; the teardown is not */ }
            }
        }
        try
        {
            if (flush is { IsCompleted: false })
                _logger.LogError(
                    "The final span flush did not finish within {Budget}s — the WAL replays the tier "
                  + "on the next start", _shutdownWaitBudget.TotalSeconds);
            else if (flush?.Exception?.InnerException is { } failed)
                _logger.LogError(failed, "Final span flush failed — the WAL replays the tier next start");
        }
        catch (Exception) { /* the line is lost; the teardown is not */ }

        // ── Close the door. A full fence: the other half of each handshake (WriteSpan,
        //    TryBeginHeavyPhase, TryEnterEngine) is a lock-free read, and a store sinking below
        //    those loads would let a phase start after shutdown had stopped counting.
        Interlocked.Exchange(ref _writesClosed, 1);
        Interlocked.MemoryBarrier();
        _onWritesClosedForTest?.Invoke();

        // ── Wait for heavy phases. Only a phase that passed the close check is counted, so from
        //    here the number can only fall.
        bool phasesEnded = true;
        var heavyDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _heavyPhasesDrained, heavyDrained);
        Interlocked.MemoryBarrier();   // the decrement's read of the source must see it, or this read must see the zero
        if (Volatile.Read(ref _heavyPhases) != 0)
        {
            _onWaitingForHeavyPhases?.Invoke();
            try { await heavyDrained.Task.WaitAsync(budget).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
            catch (Exception ex)
            {
                SharedTeardown.Poll(heavyDrained.Task, budget);
                LogWaitNotSetUp(ex, "the heavy phases");
            }
            phasesEnded = heavyDrained.Task.IsCompleted;
        }

        // ── Wait for callers inside the engine: a query still scanning, a span still between
        //    EnterWriteLock and ExitWriteLock.
        bool callersEnded = true;
        var readersDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _readersDrained, readersDrained);
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _activeReaders) != 0)
        {
            _onWaitingForReaders?.Invoke();
            try { await readersDrained.Task.WaitAsync(budget).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
            catch (Exception ex)
            {
                SharedTeardown.Poll(readersDrained.Task, budget);
                LogWaitNotSetUp(ex, "the callers inside the engine");
            }
            callersEnded = readersDrained.Task.IsCompleted;
        }

        clockBudget?.Dispose();   // by hand, not by a using: see the summary
        if (!phasesEnded || !callersEnded)
        {
            try
            {
                _logger.LogError(
                    "Shutdown: {Phases} trace heavy phase(s) and {Callers} caller(s) still inside the "
                  + "engine after {Budget}s — the engine lock, the segment files and the span WAL are "
                  + "left frozen rather than freed under them",
                    Volatile.Read(ref _heavyPhases), Volatile.Read(ref _activeReaders),
                    _shutdownWaitBudget.TotalSeconds);
            }
            catch (Exception) { /* the line is lost; the engine stays frozen all the same */ }
            return;
        }

        FreeAtShutdown();
    }

    /// <summary>
    /// The line for a wait of the teardown that could not be set up and was polled for instead (#178): the teardown goes
    /// on, and without it nothing would say that it went that way. Guarded, as every line on these roads is (#137).
    /// </summary>
    private void LogWaitNotSetUp(Exception notSetUp, string what)
    {
        try
        {
            _logger.LogError(notSetUp, "Trace shutdown could not set up its wait for {What}; it was polled for within the "
                + "shutdown budget, and the teardown goes on", what);
        }
        catch (Exception) { /* the line is lost; the teardown is not */ }
    }

    /// <summary>
    /// The teardown's last step. The files are closed whatever else fails; the WAL's disposal carries the
    /// log's last fsync, so nothing above may be allowed to skip it.
    ///
    /// <para>A method of its own, and not an async one: a finally in <see cref="DisposeCoreAsync"/> is skipped once a
    /// wait of it could not be set up (<see cref="OwnerAsync"/>'s remarks), and the log's disposal is in one.</para>
    /// </summary>
    private void FreeAtShutdown()
    {
        // Nobody is inside the engine any more: what is in memory now stays in the log.
        if (UnflushedLocked().Spans is > 0 and var left)
        {
            try { _logger.LogError("The final span flush left {Count} spans in the span WAL: they are in no segment yet, and the next start reads them back", left); }
            catch (Exception) { /* the line is lost; the teardown is not */ }
        }

        try { _store.Dispose(); } catch (Exception ex) { _logger.LogWarning(ex, "Not all span segments could be closed"); }

        try { _lock.Dispose(); }
        catch (SynchronizationLockException ex) { _logger.LogWarning(ex, "Trace engine lock still in use at shutdown — left to the finalizer"); }
        finally { _wal.Dispose(); ResourcesFreedForTest = true; }
    }

    // ── IRetentionTarget ───────────────────────────────────────────────────

    public string RetentionKey => "traces";

    /// <summary>
    /// Deletes the files whose last span started longer than <paramref name="ttl"/> ago, those of an
    /// earlier version too. How many went.
    /// </summary>
    public Task<int> PruneAsync(TimeSpan ttl, CancellationToken ct = default)
    {
        // RetentionService holds this engine as an IRetentionTarget and can call at any time,
        // including after the teardown. Gated, a late pass is a no-op and the next start's expires
        // the same files.
        if (!TryBeginHeavyPhase()) return Task.FromResult(0);
        try
        {
            // Saturating (#130): a term of some centuries — 200 000 days typed for "forever" — once wrapped into
            // a cutoff in the FUTURE, and every trace file went, every hour. Past the epoch, nothing is older.
            int gone = _store.DeleteBefore(RetentionMath.CutoffNano(_clock.GetUtcNow(), ttl));
            if (gone > 0) _logger.LogInformation("Retention deleted {Count} trace file(s) older than {Days:N0} days", gone, ttl.TotalDays);
            return Task.FromResult(gone);
        }
        finally { EndHeavyPhase(); }
    }
}

/// <summary>
/// A run of spans the write path takes into the log and the hot tier — the ONE shape the engine
/// consumes (TI#3), whichever door the spans came through: the raw ring's drained batch, or the
/// item adapter the tests and the WAL-era callers use. Implemented by <c>ref struct</c>s and
/// consumed through a generic constraint, so no batch is ever boxed.
/// </summary>
internal interface ISpanBatch
{
    int Count { get; }

    /// <summary>The span's fixed fields; only ids, times, kind, status and HTTP status are read.</summary>
    SpanHeader Header(int i);

    /// <summary>The name as UTF-8 — valid until the next <see cref="NameUtf8"/> call on this batch.</summary>
    ReadOnlySpan<byte> NameUtf8(int i);

    /// <summary>The service as UTF-8 — valid until the next <see cref="ServiceUtf8"/> call on this batch.</summary>
    ReadOnlySpan<byte> ServiceUtf8(int i);

    /// <summary>The msgpack attribute blob, for the log.</summary>
    ReadOnlySpan<byte> Attributes(int i);

    /// <summary>The name as the tier keeps it: through the pools.</summary>
    string Name(int i, SpanStringPools pools, out bool pooled);

    /// <summary>The service as the tier keeps it: through the pools.</summary>
    string Service(int i, SpanStringPools pools, out bool pooled);

    /// <summary>
    /// The blob as the tier keeps it — memory that lives as long as the record does. A batch whose
    /// bytes live in memory that is REUSED (the ring's arena) must copy here; see
    /// <c>TraceStorageEngine.WriteRaw</c> for why.
    /// </summary>
    ReadOnlyMemory<byte> AttributesForTier(int i);
}

/// <summary>
/// <see cref="SpanIngestItem"/>s as a <see cref="ISpanBatch"/>: the names and services are the items'
/// strings, transcoded to UTF-8 into pooled scratch for the log (one buffer for names, one for
/// services, so both are valid at the append); the blob is the item's own array.
/// </summary>
internal ref struct ItemSpanBatch : ISpanBatch
{
    private readonly ReadOnlySpan<SpanIngestItem> _items;
    private byte[]? _nameScratch;
    private byte[]? _serviceScratch;

    public ItemSpanBatch(ReadOnlySpan<SpanIngestItem> items) => _items = items;

    public readonly int Count => _items.Length;

    public readonly SpanHeader Header(int i) => TraceStorageEngine.HeaderOf(_items[i]);

    public ReadOnlySpan<byte> NameUtf8(int i)    => Utf8(_items[i].Name, ref _nameScratch);

    public ReadOnlySpan<byte> ServiceUtf8(int i) => Utf8(_items[i].ServiceName, ref _serviceScratch);

    public readonly ReadOnlySpan<byte> Attributes(int i) => _items[i].AttributesBytes;

    public readonly string Name(int i, SpanStringPools pools, out bool pooled) =>
        pools.Name(_items[i].Name ?? string.Empty, out pooled);

    public readonly string Service(int i, SpanStringPools pools, out bool pooled) =>
        pools.Service(_items[i].ServiceName ?? string.Empty, out pooled);

    public readonly ReadOnlyMemory<byte> AttributesForTier(int i) => _items[i].AttributesBytes ?? [];

    private static ReadOnlySpan<byte> Utf8(string? s, scoped ref byte[]? scratch)
    {
        if (string.IsNullOrEmpty(s)) return default;
        int max = System.Text.Encoding.UTF8.GetMaxByteCount(s.Length);
        if (scratch is null || scratch.Length < max)
        {
            if (scratch is not null) System.Buffers.ArrayPool<byte>.Shared.Return(scratch);
            scratch = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Max(256, (s.Length + 1) * 3));
        }
        int n = System.Text.Encoding.UTF8.GetBytes(s, scratch);
        return scratch.AsSpan(0, n);
    }

    public void Dispose()
    {
        if (_nameScratch    is not null) System.Buffers.ArrayPool<byte>.Shared.Return(_nameScratch);
        if (_serviceScratch is not null) System.Buffers.ArrayPool<byte>.Shared.Return(_serviceScratch);
        _nameScratch = _serviceScratch = null;
    }
}
