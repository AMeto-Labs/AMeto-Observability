using System.Buffers;
using System.Collections.Concurrent;
using System.Numerics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ameto.Core;

namespace Ameto.Storage;

/// <summary>
/// What <see cref="StorageEngine.ImportSegment"/> did with the file it was handed. The caller
/// that wrote that file owns it on anything but <see cref="Registered"/> — nothing in the engine
/// refers to it, so leaving it in the segments directory means a file no query, no retention pass
/// and no merge will ever touch again.
/// </summary>
public enum SegmentImportOutcome
{
    /// <summary>
    /// In the catalog: either the key was free, or the same segment was re-pushed under it — in
    /// which case the entry and the bytes already held stay and the pushed body is discarded.
    /// </summary>
    Registered,

    /// <summary>
    /// Refused. A DIFFERENT segment — read and compared, not guessed — already holds this
    /// (node, id): in the catalog, or on disk at the final path the boot scan has not reached
    /// yet. It was kept; the incoming one was not registered. Two nodes are configured with the
    /// same NodeId — the one ambiguity the key cannot resolve, and a configuration error rather
    /// than a race.
    /// </summary>
    ConflictDifferentSegment,

    /// <summary>
    /// Refused. The final path is occupied by a file this node COULD NOT READ, so nothing about
    /// "different" or "same" was established — adjudicating a torn leftover is the boot sweep's
    /// job, not a push's. The file on disk was kept and nothing was registered. Unlike the two
    /// conflicts above this says nothing about NodeId configuration, and it is not necessarily
    /// permanent: it clears when the unreadable file is removed.
    /// </summary>
    ConflictUnreadableIncumbent,

    /// <summary>
    /// Refused. The id falls inside the span this node's own allocator has already handed out:
    /// a local flush, merge or WAL replay holds it or is about to publish under it, and none of
    /// those can give a key back — or it is at or past the highest id the allocator can be raised
    /// to, where nothing keeps the allocator from handing it out later. Same deployment fault as
    /// above, different evidence — split so the endpoint can tell the sender which one it saw.
    /// </summary>
    ConflictAllocatedLocally,

    /// <summary>The file could not be opened as a segment. Nothing was registered.</summary>
    Unreadable,
}

/// <summary>
/// Manages the full lifecycle of storage segments:
///   - Maintains the active hot-tier segment
///   - Triggers flush (hot → cold) when size/age thresholds are exceeded
///   - Manages cold-tier segment catalog
///   - Enforces retention policy (deletes expired segments)
///
/// This class is the central coordinator — it implements ISegmentProvider for
/// the query layer and ISegmentManager for the admin API.
/// </summary>
public sealed partial class StorageEngine : ISegmentProvider, ISegmentManager, IQueryAvailability, IAsyncDisposable
{
    /// <summary>
    /// Creates the index sink for ONE INDEX GROUP. Injected by the Indexing layer at startup to
    /// avoid a circular project reference; null until it is wired, which is why merge waits.
    ///
    /// <para>A FRESH sink per group is the mechanism that keeps peak index-build memory
    /// O(group) rather than O(segment) — the accumulators die at the boundary. The sink must
    /// emit posting-list offsets as the FILE ordinals the writer hands it, not group-local
    /// ones.</para>
    /// </summary>
    public SegmentIndexSinkFactory? IndexSinkFactory
    {
        get => _indexSinkFactory;
        set
        {
            _indexSinkFactory = value;
            if (value is not null) _indexSinkWired.TrySetResult();
        }
    }
    private SegmentIndexSinkFactory? _indexSinkFactory;

    /// <summary>Completed once <see cref="IndexSinkFactory"/> is first set — what the despill's first block waits for.</summary>
    private readonly TaskCompletionSource _indexSinkWired = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// How long the despill loop waits, at its start, for <see cref="IndexSinkFactory"/>. The loop
    /// starts with the engine, and the indexing layer wires the sink only in its hosted service's
    /// StartAsync, after every hosted service has been built — so a block an earlier run left could
    /// be despilled into segments with no index sections. The server's registration asks for the
    /// wait (<see cref="StorageServiceExtensions.AddAmetoStorage"/>); an engine built directly, with
    /// no indexing layer to come, has none. Past it the despill goes on without an index, and says so.
    /// </summary>
    private readonly TimeSpan _indexSinkWait;

    /// <summary>
    /// Optional hook called on the write path after each event is accepted into the hot tier.
    /// Used by the Alerts layer to evaluate rules without a circular project reference.
    /// The callback must be fast and non-blocking.
    /// Provides the event header and resolved message template string.
    ///
    /// <para>Called by the request writing the event, under the writer lock, and by a despill as it
    /// makes spilled events visible — not under that lock — so it must be thread-safe. A spilled
    /// event is announced when it becomes visible, not when it was acknowledged.</para>
    /// </summary>
    public Action<LogEventHeader, string>? EventWritten { get; set; }

    /// <summary>
    /// Optional hook called after a hot-tier segment has been written to cold storage.
    /// Used by the Cluster layer to replicate the segment to followers.
    /// </summary>
    public Action<SegmentInfo>? SegmentFlushed { get; set; }

    private readonly ServerOptions                        _options;
    private readonly RetentionStore                       _retentionStore;
    private readonly ILogger<StorageEngine>               _logger;
    private readonly string                               _dataDir;
    private readonly string                               _walDir;
    private readonly string                               _segDir;

    // Hot tier + WAL travel as ONE immutable triple, swapped by a single volatile store.
    // TryWrite runs on no lock while the flush swap mutated the two old fields one at a
    // time — which gave every rotation a window where an accepted event hit the new tier
    // while the WAL reference was still null (never journaled, lost on crash) or already
    // disposed (append through a released mapping: AccessViolation). A reference can't
    // tear, so a writer always sees a tier WITH the WAL that journals it.
    private volatile WriteState                           _write;

    private sealed class WriteState(HotTierSegment hot, WriteAheadLog? wal, ulong walSegId, SpillTarget? spill = null)
    {
        public readonly HotTierSegment Hot = hot;
        public readonly WriteAheadLog? Wal = wal;

        /// <summary>
        /// Where writes go while the engine SPILLS (see <see cref="SpillTarget"/>): set, every write
        /// goes to this block's WAL and none to <see cref="Hot"/>, which is full and stays the live
        /// tier — queryable, unfrozen — until a flush slot lets the swap freeze it. Null otherwise.
        /// </summary>
        public readonly SpillTarget? Spill = spill;

        /// <summary>
        /// Set, under the writer lock, once <see cref="Hot"/> has refused a write. What tells a swap
        /// that finds no flush slot whether to spill: a timed flush of a tier with room left must
        /// not send the events after it to a block nobody can search yet.
        /// </summary>
        public bool HotRefused;

        /// <summary>
        /// Set, under the writer lock, once an append to <see cref="Wal"/> has failed. From then on
        /// <see cref="Hot"/> takes no more events (and <see cref="HotRefused"/> is set with it): an
        /// event written into the tier now would be acknowledged as durable while it is in memory
        /// only. Cleared by replacement — the swap installs a state with a fresh WAL.
        /// </summary>
        public bool WalFaulted;
        /// <summary>
        /// First id of the block RESERVED FOR THE LIVE WAL, i.e. the ids its events will
        /// occupy once they are flushed. The WAL file is named from it, and startup uses
        /// that name to decide whether a WAL still holds unflushed events.
        ///
        /// <para>It is a reservation, not a peek at <c>_nextSegmentId</c>, and that is the
        /// whole point. The WAL used to be named from whatever <c>_nextSegmentId</c>
        /// happened to be, which is also the id a MERGE takes — so the first merge after
        /// any flush published a segment carrying the live WAL's id, the restart check
        /// "a segment with this id exists ⇒ this WAL was already flushed" fired on it, and
        /// every un-flushed event in that WAL was deleted. Measured before this change:
        /// WAL id 25, merged segment id 25, 30 events written, 0 recovered, on 3 of 3 runs.</para>
        /// </summary>
        public readonly ulong WalSegId = walSegId;
    }
    // Serialises only the fast hot-tier/WAL *swap* — NOT the heavy cold-segment write.
    // WaitAsync(0) drops a trigger that finds it held; a write's trigger is asked again when the
    // holder releases it (ReleaseFlushLock), since the holder may be a merge or a despill, or a
    // swap that has already made its decision.
    private readonly SemaphoreSlim                        _flushLock  = new(1, 1);
    // Bounds how many cold-segment builds (index + compress + write) run concurrently.
    // The swap hands off to this so multiple segments persist in parallel on idle cores
    // instead of serialising behind one flush (the 50k/s ingest-drop bottleneck).
    private readonly SemaphoreSlim                        _flushConcurrency;
    // Back-pressure gate: caps how many frozen-but-not-yet-persisted hot tiers may be
    // in flight, bounding RAM (≈ slots × HotTier.MaxSizeBytes). When exhausted the swap
    // is skipped, so writes spill to disk (or wait) instead of buffering unbounded tiers
    // in memory. Acquired non-blocking at swap, released after persist.
    private readonly SemaphoreSlim                        _flushSlots;
    // In-flight parallel cold-flush tasks, so DisposeAsync can await them before the
    // tiers they read are freed. Self-pruning via ContinueWith on completion.
    //
    // NOT what makes freeing a tier safe: a task is registered only after Task.Run has
    // already handed it to the pool, so its body can swap and start reading a tier before any
    // snapshot of this dictionary can see it, and FlushHotTierAsync's inline flush is never
    // registered at all. _heavyPhases is the count that shutdown waits on.
    private readonly ConcurrentDictionary<Task, byte>    _inFlightFlushes = new();

    // ── Shutdown fences ─────────────────────────────────────────────────────────
    //
    // THE INVARIANT: a hot tier's native memory is freed only once every flush that swapped it
    // has ended and no reader snapshot holds it. DisposeAsync used to ASSUME the first half ("no
    // writes remain") and ignore the second. When a late write filled the tier after
    // DisposeAsync's in-flight snapshot, the flush it scheduled read the tier while DisposeAsync
    // freed it: AccessViolation in HotTierEventSource.EventAt. And since freed chunk arenas and
    // pooled slot arrays can be handed straight to a successor tier, the losing flush could
    // also write another tier's rows into a segment without crashing.

    /// <summary>
    /// 1 once <see cref="DisposeAsync"/> has shut the write path. <see cref="TryWrite"/> refuses
    /// from then on (a volatile read, the only cost on the ingest path), and no flush but
    /// DisposeAsync's own may swap a tier. Set with a full fence; see <see cref="DisposeCoreAsync"/>.
    /// </summary>
    private int _writesClosed;

    /// <summary>
    /// Frozen tiers whose HEAVY PHASE has not ended — the cold write in
    /// <see cref="TryFlushAsync"/>, or the background retry that took it over. Incremented under
    /// <see cref="_flushLock"/> in the same step that publishes the tier to
    /// <see cref="_frozenHot"/>, and decremented when that phase ends, whoever started it: the
    /// flush loop, a write that found the tier full, <see cref="FlushHotTierAsync"/>, or a retry.
    /// Since only the swap increments it, a shutdown holding <see cref="_flushLock"/> after
    /// <see cref="_writesClosed"/> sees it only fall.
    /// </summary>
    private int _heavyPhases;

    /// <summary>Installed by DisposeAsync; completed by the decrement that takes <see cref="_heavyPhases"/> to zero.</summary>
    private TaskCompletionSource? _heavyPhasesDrained;

    /// <summary>Installed by DisposeAsync; completed by the reader release that takes <see cref="_activeReaders"/> to zero.</summary>
    private TaskCompletionSource? _readersDrained;

    /// <summary>
    /// Set under <see cref="_frozenLock"/> once DisposeAsync has collected the tiers it will free.
    /// A reader snapshot is taken under the same lock, so after it no reader can capture a tier
    /// and <see cref="_activeReaders"/> only falls.
    /// </summary>
    private bool _snapshotsClosed;

    /// <summary>
    /// How long shutdown waits, in total, for its turn at the flush lock and a flush slot, for
    /// running flushes and for open readers. Past it a tier that may still be in use is LEFT
    /// ALLOCATED and an Error says so — never freed under its user. Internal so a test can
    /// shorten it.
    /// </summary>
    internal TimeSpan _shutdownWaitBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Test hook: called by <see cref="DisposeAsync"/> after the write path is closed, the writer
    /// fenced, flushes drained and readers drained — immediately before tiers are freed.
    /// </summary>
    internal Action? _beforeTiersFreed;

    /// <summary>
    /// Test hook: called by <see cref="TryWrite"/> right after the shutdown gate let it through,
    /// before it captures the write state — the window in which the tier's Freeze, not the gate,
    /// is what fences the write. Costs the ingest path one field read while unset.
    /// </summary>
    internal Action? _afterWriteGate;

    /// <summary>
    /// Test hook: called by <see cref="TryFlushAsync"/> holding <see cref="_flushLock"/>, after the
    /// in-lock close re-check and before the swap reads the live tier — the window in which a flush
    /// has committed to swapping but has not yet counted a heavy phase.
    /// </summary>
    internal Action? _beforeSwap;

    /// <summary>
    /// Test hook: called by <see cref="DisposeAsync"/>, after closing the write path, when its take
    /// of <see cref="_flushLock"/> has to wait for a flush that holds it.
    /// </summary>
    internal Action? _onWaitingForFlushLock;

    /// <summary>
    /// Test hook: called by <see cref="DisposeAsync"/> as it starts waiting for running heavy
    /// phases — only when there is one to wait for, so a test can tell "shutdown is waiting for the
    /// flush" from "shutdown went straight on" by which happens first, with no timer.
    /// </summary>
    internal Action? _onWaitingForHeavyPhases;

    /// <summary>
    /// Test hook: called by <see cref="DisposeAsync"/> as it starts waiting for open readers — only
    /// when one is open. Reader snapshots are already closed by then, and nothing is freed.
    /// </summary>
    internal Action? _onWaitingForReaders;

    /// <summary>
    /// Test hook: called by <see cref="DisposeAsync"/> as it starts waiting for the boot catalog
    /// scan — only when the scan, told to stop, has not ended yet (it is inside a file, or its
    /// task has not been given a thread). So a test can tell "shutdown is waiting for the scan"
    /// from "shutdown went on without it" by which happens first, with no timer.
    /// </summary>
    internal Action? _onWaitingForCatalogScan;

    /// <summary>
    /// Test hook: the four background loops, in the order <see cref="DisposeCoreAsync"/> joins them —
    /// the hot-tier age loop, the WAL flush loop, the maintenance loop and the despill loop.
    /// </summary>
    internal Task[] BackgroundLoopsForTest => [_flushLoop, _walFlushLoop, _maintenanceLoop, _despillLoop];

    /// <summary>
    /// Test hook: the token the teardown cancels — the constructor's copy, which still answers after
    /// the teardown has disposed its source. A callback a test registers on it is run by the
    /// teardown's <c>CancelAsync</c>, on a pool thread, and that task completes only once it returns.
    /// </summary>
    internal CancellationToken ShutdownTokenForTest => _shutdown;

    /// <summary>Test hook: the retire list's lock, for a test to see that nothing kept it.</summary>
    internal object RetireLockForTest => _retireLock;

    /// <summary>Test hook: the live hot tier.</summary>
    internal HotTierSegment LiveHotTier => _write.Hot;

    /// <summary>Test hook: the live tier has refused a write — a writer is waiting for the swap (or the spill) it asked for.</summary>
    internal bool LiveHotTierRefused { get { var w = _write; return Volatile.Read(ref w.HotRefused); } }

    /// <summary>Test hook: heavy phases in flight (see <see cref="_heavyPhases"/>).</summary>
    internal int HeavyPhasesInFlight => Volatile.Read(ref _heavyPhases);

    /// <summary>Test hook: the scheduled flush tasks registered right now.</summary>
    internal Task[] InFlightFlushTasks() => _inFlightFlushes.Keys.ToArray();
    /// <summary>
    /// Segments the header aggregation has already warned it could not read, so a torn file is
    /// named at Warning ONCE rather than on every histogram poll and alert tick that meets it.
    ///
    /// <para>Bounded by <see cref="WarnedUnreadableSegmentCap"/>, and never cleared to make room:
    /// clearing it once full made every unreadable segment past the cap warn again on every poll.
    /// Once full, a segment not already in it is logged at Debug only (the count still reports
    /// it). A key leaves when <see cref="DeleteSegmentAsync"/> removes its segment, and an add
    /// that finds its segment already removed takes itself back (see
    /// <see cref="LogUnreadableSegment"/>), so the set holds segments the catalog still serves,
    /// not every torn file this process ever met.</para>
    /// </summary>
    private readonly ConcurrentDictionary<SegmentKey, byte> _warnedUnreadableSegments = new();
    /// <summary>Makes the cap check and the add in <see cref="LogUnreadableSegment"/> one step.</summary>
    private readonly System.Threading.Lock _warnedUnreadableGate = new();
    /// <summary>How many unreadable segments are named at Warning; internal so a test can lower it.</summary>
    internal int WarnedUnreadableSegmentCap = 1024;
    /// <summary>
    /// Segments a merge has taken out of the catalog, by key, with the number of the record that
    /// named each and the key of the output that now holds its events. The header aggregation
    /// consults it when a segment in its snapshot is gone by the time a worker opens it, because
    /// the two ways a segment leaves mid-scan mean opposite things for the count. Retention's
    /// removal took the events out of the store, so leaving them out IS the answer. A merge's
    /// removal moved them into its output, which a snapshot taken before the merge published
    /// does not list, so leaving them out gives a low total — and presented as complete, a wrong
    /// one.
    ///
    /// <para>The output is kept so that a snapshot which lists it is never called a floor: such a
    /// scan reads the source's events there, and missing the source loses nothing. The merge
    /// used to publish its output first and delete its sources after, and a snapshot taken in
    /// between listed both. Since #85 it swaps the one for the others in a single catalog
    /// generation (<see cref="CommitMerge"/>), so a snapshot lists the sources or the output,
    /// never both, and the check is a guard rather than a case that arises.</para>
    ///
    /// <para>Written by the merge (<see cref="RecordMergedAwaySegment"/>), not by
    /// <see cref="DeleteSegmentAsync"/>: every caller of the delete — retention, anything calling
    /// the public method — arrives with nothing but a key. And written BEFORE the swap takes the
    /// sources out, so a scan that finds an entry gone always finds the record too.</para>
    ///
    /// <para>Bounded by <see cref="MergedAwaySegmentCap"/>, oldest record out first. Eviction is
    /// not allowed to turn a merge back into a silent low count: <see cref="_mergedAwayEvictedThrough"/>
    /// says how far it has reached, and a scan that may have lost a record to it reports the
    /// removal as a merge (see <see cref="MayHaveBeenMergedAway"/>). Everything here is under
    /// <see cref="_mergedAwayGate"/>, a leaf, taken by the merge — alone for its records, and
    /// under <c>_importLock</c> and <see cref="_scanDeleteGate"/> to publish the mark in its commit —
    /// by merge recovery's late commit of an output whose verdict waited, under both for its
    /// records and its mark (<see cref="RecoverInterruptedMerges"/>), and by a scan that has
    /// already failed to read a segment.</para>
    /// </summary>
    private readonly Dictionary<SegmentKey, MergedAwayRecord> _mergedAwaySegments = new();
    /// <summary>One entry of <see cref="_mergedAwaySegments"/>: which record named the source, and where its events went.</summary>
    private readonly record struct MergedAwayRecord(long Number, SegmentKey Output);
    /// <summary>Record <c>n</c>'s key at <c>[(n - 1) % Length]</c>; allocated by the first merge.</summary>
    private SegmentKey[]? _mergedAwayRing;
    /// <summary>Records ever made. Under the gate.</summary>
    private long _mergedAwayRecorded;
    /// <summary>
    /// What a scan reads, without the gate, as its mark: the number of the newest record whose
    /// source has LEFT THE CATALOG. Records are made for a whole batch before its swap, so this
    /// is advanced only after the swap (<see cref="PublishMergedAwayMark"/>), never by the record
    /// itself; see <see cref="MayHaveBeenMergedAway"/> for why that matters.
    /// </summary>
    private long _mergedAwayMark;
    /// <summary>Number of the newest record evicted from <see cref="_mergedAwaySegments"/>; 0 while none has been.</summary>
    private long _mergedAwayEvictedThrough;
    private readonly System.Threading.Lock _mergedAwayGate = new();
    /// <summary>
    /// How many merged-away keys are kept: eight full merge batches, a few hundred KB once full. A
    /// record only has to outlive the scans already running when it was made, and a scan that
    /// outlives this many records calls any removal it meets a merge rather than guess. Internal
    /// so a test can lower it before the first merge.
    /// </summary>
    internal int MergedAwaySegmentCap = 8 * MergeMaxSources;
    /// <summary>Pause between attempts to persist a frozen tier whose flush failed.</summary>
    private static readonly TimeSpan FlushRetryDelay = TimeSpan.FromSeconds(15);
    /// <summary>The pause a frozen tier's flush retry waits between attempts: <see cref="FlushRetryDelay"/>, but for a test that shortens it.</summary>
    internal TimeSpan _flushRetryDelay = FlushRetryDelay;
    /// <summary>EventWritten subscriber faults, for throttled logging (writer thread only).</summary>
    private long _hookFaults;
    private readonly CancellationTokenSource               _cts        = new();
    /// <summary>
    /// <see cref="_cts"/>'s token, taken once: what the catalog scan reads to learn that shutdown has
    /// begun. A copy, because the scan may read it after the teardown has disposed the source — a
    /// scan that outlasted the shutdown budget, or one a test runs by hand — and the source's own
    /// <c>Token</c> throws from then on, while a token taken earlier still answers.
    /// </summary>
    private readonly CancellationToken                     _shutdown;
    private readonly Task                                  _flushLoop;
    /// <summary>Timer msyncing the live WAL (see <see cref="RunWalFlushLoopAsync"/>).</summary>
    private readonly Task                                  _walFlushLoop;
    /// <summary>Low-priority cold-tier loop: merge recovery, then small-segment merges.</summary>
    private readonly Task                                  _maintenanceLoop;
    /// <summary>Test hook: lets merge run without an index builder (tests verify the scan fallback).</summary>
    internal bool _allowIndexlessMerge;
    /// <summary>Test hook: shrinks the index-group budget so a small segment still spans several groups.</summary>
    internal long _groupPayloadBudgetBytes = SegmentWriter.DefaultGroupPayloadBudgetBytes;
    /// <summary>
    /// Test hook: called with the level whose segment has just been MOVED into place — the exact
    /// seam at which a crash can split a multi-level flush. Throwing from it reproduces a kill
    /// between two <c>File.Move</c>s without needing a second process.
    /// </summary>
    internal Action<int>? _afterLevelPublished;

    /// <summary>Test seam: runs as a flush is about to write a level (its argument); throwing from it is that write failing.</summary>
    internal Action<int>? _beforeLevelWriteForTest;

    /// <summary>
    /// Test hook: called with the manifest on disk and the sources owned but not yet streamed —
    /// the window in which a merge can be cancelled or fail transiently. Cancelling a token from
    /// it reproduces a shutdown landing between the flush-slot wait and the merge task; throwing
    /// from it reproduces a source that dies mid-stream, without corrupting a file to get there.
    /// </summary>
    internal Action? _beforeMergeStream;
    /// <summary>
    /// Test hook: called by the merge with its output at its final name and every source recorded
    /// as merged away, just before <see cref="CommitMerge"/> — the window in which a scan can take
    /// its mark after the records and its snapshot before the swap.
    /// </summary>
    internal Action? _beforeMergeSwap;
    /// <summary>
    /// Test hook: called by <see cref="CommitMerge"/> once the catalog has swapped the output in
    /// for the sources and the sources are parked, before any source file is unlinked, with no
    /// lock held — the window the merge's old publish-then-delete order left open for readers to
    /// count the batch twice. A throw from it is a crash between the two.
    /// </summary>
    internal Action? _afterMergeSwap;
    /// <summary>
    /// Test hook: called inside <see cref="ImportSegment(string, string)"/> between reading the
    /// catalog and writing to it — the window in which one of the four writers that know nothing
    /// about <c>_importLock</c> can claim the key. Blocking in it lets the boot scan's
    /// registration land there on purpose, which is the only way to tell a compare-and-swap from
    /// a store: with a store the interleaving is silent, and a test that merely calls the two in
    /// sequence passes either way.
    /// </summary>
    internal Action? _beforeImportPublish;
    /// <summary>
    /// Test hook: called inside <see cref="ImportSegment(string, string)"/> after the entry is
    /// published and before <c>File.Move</c> lands the file, under <c>_importLock</c> — the window
    /// in which the catalog names a path that does not exist yet.
    /// </summary>
    internal Action? _afterImportPublish;
    /// <summary>
    /// Test hook: called by the header aggregation's cold scan just before it opens a segment
    /// from its catalog snapshot, so a test can remove the segment in between, as a merge does.
    /// </summary>
    internal Action<SegmentInfo>? _beforeHeaderSegmentOpen;
    /// <summary>
    /// Test hook: called by the header aggregation for a segment it could not read and that the
    /// catalog still served, before it takes a place under the warning cap — the window in which
    /// a delete can remove the segment after the catalog was checked.
    /// </summary>
    internal Action<SegmentInfo>? _beforeUnreadableSegmentWarned;
    /// <summary>Test hook: first id of the block reserved for the live WAL (see <see cref="WriteState.WalSegId"/>).</summary>
    internal ulong LiveWalSegmentId => _write.WalSegId;
    /// <summary>Test hook: the live tier's WAL, which a test disposes to make the next append fail.</summary>
    internal WriteAheadLog? LiveWalForTest => _write.Wal;
    /// <summary>Test hook: the open spill file's log, while the engine spills.</summary>
    internal WriteAheadLog? LiveSpillWalForTest => _write.Spill?.Wal;
    /// <summary>
    /// Test hook: scales the merged-file target. What determines how many files a bucket ends
    /// with is the RATIO of the bucket's payload to this, so dividing both by the same factor
    /// reproduces a stand's file geometry at a fraction of its volume.
    /// </summary>
    internal long _mergeTargetPayloadBytes = MergeTargetPayloadBytes;

    // ── Flush memory budgets (see the constructor for how these combine) ───────

    /// <summary>
    /// Managed bytes one in-flight index build retains per event. Measured on the flush
    /// path by <c>tests/Ameto.Perf/IndexBuildRetentionProbe</c>: 147 MB of accumulators +
    /// 28 MB of serialised blobs for a 130k-event trace-carrying tier ≈ 1.35 KB/event;
    /// 123 MB for the same tier without trace ids ≈ 0.95 KB/event. Budget the worse case.
    /// </summary>
    private const long IndexBuildBytesPerEvent = 1_400;

    /// <summary>
    /// Managed index-build state ONE MERGE holds per byte of its group payload budget.
    ///
    /// <para>A merge takes the same flush slot as an ingest flush (see <c>MergeToCold</c>)
    /// but is not sized by the tier: its writer forecasts a group from the GROUP PAYLOAD BUDGET,
    /// and its source hint is every source segment's event count, so the tier-shaped figure above
    /// does not bound it. MEASURED (<c>tests/Ameto.Perf/IndexBuildPoolProbe</c>, prop-dense
    /// trace-carrying events): 30 MB held for 16 MB groups and 90 MB for 64 MB ones — about
    /// 1.5 bytes of build state per byte of group payload.</para>
    /// </summary>
    private const double MergeBuildBytesPerGroupByte = 1.5;

    /// <summary>
    /// Share of the managed build budget one merge's GROUP may be worth — a quarter, so that at
    /// the ratio above a merge build costs about a third of the budget and stays inside the slot
    /// the admission arithmetic priced. The default 64 MB group is the ceiling, so a host with
    /// room merges exactly as it always did.
    /// </summary>
    private const int MergeGroupBudgetDivisor = 4;

    /// <summary>Floor on the group payload budget: below this a group stops being worth its index sections.</summary>
    private const long MinGroupPayloadBudgetBytes = 8L * 1024 * 1024;

    /// <summary>
    /// Ceilings on managed index-build state and on native frozen-tier memory, derived once at
    /// construction from what this process may actually use — see <see cref="MemoryBudgets"/>.
    ///
    /// <para>On a host with room they are the constants they always were: 640 MB of concurrent
    /// builds, which at the default 64 MB tier (131,072 events ⇒ ~184 MB per build) yields a
    /// width of 3 — enough to stay ahead of ingest (a tier fills in ~0.9 s at 150k events/s, a
    /// build takes ~1.3 s, so 3 in flight clears one every ~0.44 s) — and 512 MB of frozen
    /// tiers. In a 512 MB container they become 115 MB (30 % of the GC's 384 MB heap limit —
    /// index builds are managed) and 128 MB (25 % of the container — frozen tiers are native and
    /// not under the heap limit), which is the difference between back-pressure and an OOM kill.
    /// Override the width with <c>HotTier.FlushConcurrency</c>
    /// when trading RAM for throughput deliberately.</para>
    /// </summary>
    private readonly MemoryBudgets _budgets;

    /// <summary>
    /// Concurrent index builds the constructor settled on (the <c>_flushConcurrency</c> count).
    /// Internal so a test can see the budgets actually reach the engine.
    /// </summary>
    internal int FlushWidth { get; }

    /// <summary>
    /// Frozen tiers allowed in flight at once (the <c>_flushSlots</c> count). Internal for the
    /// same reason as <see cref="FlushWidth"/>.
    /// </summary>
    internal int FlushSlots { get; }

    /// <summary>
    /// The managed text the frozen tiers hold of their events' own — templates and services the intern
    /// pool did not take (<see cref="HotTierSegment.ManagedBytes"/>) — as each swap, and each
    /// despill as it listed its tier (round-6 R5-M11), charged it, and each tier's flush slot gave it back
    /// (round-5 review H-D). A tier bounds its own
    /// (<see cref="HotTierSegment.TryWrite"/>), and the slots bound how many tiers are frozen — by their
    /// NATIVE footprint, against the physical limit. Nothing bounded what they held on the managed heap:
    /// on a 384 MiB heap limit with a host's RAM behind the native budget, 30 frozen tiers of one 8 MB
    /// CLEF stack each ran it out. See <see cref="_frozenTextBudgetBytes"/>.
    /// </summary>
    private long _frozenTextBytes;

    /// <summary>
    /// The most of that text the frozen tiers may hold (<see cref="FrozenTextBudget"/>). A tier whose
    /// freeze would take the backlog past this waits as for a slot — its events spill, or wait in their
    /// requests — and so does a spilled block's despill; unless no frozen tier holds any, so one always can.
    /// </summary>
    private readonly long _frozenTextBudgetBytes;

    /// <summary>Test hook: <see cref="_frozenTextBytes"/>.</summary>
    internal long FrozenTextBytesForTest => Volatile.Read(ref _frozenTextBytes);

    /// <summary>Test hook: <see cref="_frozenTextBudgetBytes"/>.</summary>
    internal long FrozenTextBudgetForTest => _frozenTextBudgetBytes;

    /// <summary>
    /// The most managed text of its events' own a live tier holds (<see cref="HotTierSegment.ManagedBytes"/>:
    /// a template or a service the intern pool did not take, one string an event, counted as the heap
    /// holds it): the tier's payload size (<paramref name="tierBytes"/>), or the heap's share for it
    /// (<see cref="MemoryBudgets.LogOwnTextBytes"/>) where that is less. A spill block is held to the
    /// same (<see cref="HotTierAdmission"/>), and the frozen tiers' budget counts its tiers by it
    /// (<see cref="FrozenTextBudget"/>).
    ///
    /// <para>Not a tier a replay or a despill reads its log into (<see cref="CreateRecoveryTier(int, long)"/>): the
    /// log bounds what that holds, and one written under a larger bound is read whole. Nor an empty
    /// tier's first event, which is taken whatever its text.</para>
    /// </summary>
    internal static long TierTextBudget(long tierBytes, in MemoryBudgets budgets) =>
        Math.Min(Math.Max(1L, tierBytes), Math.Max(1L, budgets.LogOwnTextBytes));

    /// <summary>The most managed text of its events' own a live tier of this engine holds (<see cref="TierTextBudget"/>).</summary>
    private readonly long _tierTextBytes;

    /// <summary>Test hook: <see cref="_tierTextBytes"/>.</summary>
    internal long TierTextBytesForTest => _tierTextBytes;

    /// <summary>
    /// The longest message template and the longest exception an event is stored with
    /// (<see cref="MaxMessageBytes"/>, <see cref="MaxExceptionBytes"/>). A longer one is cut to it, a mark
    /// at its end (<see cref="CutToLimits"/>): at the endpoint, at the door, at a replay and at a despill.
    /// </summary>
    private readonly int _maxMessageBytes, _maxExceptionBytes;

    /// <summary>The most either text limit of an event may be set to: what a block of a tier's exception arena holds, 8 MB.</summary>
    internal const int MaxEventTextBytes = HotTierSegment.ExceptionBlockBytes;

    /// <summary>The longest message template an event is stored with: <c>Ingestion.MaxEventMessageBytes</c>, at most <see cref="MaxEventTextBytes"/>.</summary>
    internal static int MaxMessageBytes(IngestionOptions ingestion) => TextLimit(ingestion.MaxEventMessageBytes);

    /// <summary>The longest exception an event is stored with: <c>Ingestion.MaxEventExceptionBytes</c>, at most <see cref="MaxEventTextBytes"/>.</summary>
    internal static int MaxExceptionBytes(IngestionOptions ingestion) => TextLimit(ingestion.MaxEventExceptionBytes);

    /// <summary>
    /// A text limit as it is applied: the most where none is set (zero or below), never above the most,
    /// and never below what a cut text needs for its mark (<see cref="EventTextCut.MinLimitBytes"/>, 4 KB).
    /// </summary>
    private static int TextLimit(int configured) =>
        configured > 0 ? Math.Clamp(configured, EventTextCut.MinLimitBytes, MaxEventTextBytes) : MaxEventTextBytes;

    /// <summary>
    /// Says, as the engine starts, that a text limit is applied as another value than the one it was set
    /// to — under the least or past the most (<see cref="TextLimit"/>). One that is not set (zero or
    /// below) is the most, as its documentation says, and nothing is said of it.
    /// </summary>
    private void WarnOfATextLimitNotAsSet(string setting, int configured, int applied)
    {
        if (configured <= 0 || configured == applied) return;
        _logger.LogWarning(
            "{Setting} is set to {Configured} B and is applied as {Applied} B: a text limit is never under {Least} B " +
            "(the least a cut text and its mark have room in) nor over {Most} B (a block of the hot tier's exception arena)",
            setting, configured, applied, EventTextCut.MinLimitBytes, MaxEventTextBytes);
    }

    /// <summary>
    /// What the frozen tiers may hold of their events' own text (round-5 H-D; round-6 review R5-M10): the part of
    /// the managed build share (<see cref="MemoryBudgets.ManagedBuildBytes"/>) the concurrent builds leave unused —
    /// <paramref name="width"/> builds of <paramref name="perBuildBytes"/> each — and never less than as many tiers'
    /// worth (<paramref name="tierBytes"/>: the text a tier may hold, <see cref="TierTextBudget"/>) as flushes run
    /// at once, nor more than the slots' tiers could hold.
    ///
    /// <para>It was the width's tiers alone: on the two-core stand, width 1, one 16 MB tier of text — and
    /// text-bearing traffic spilled three to four times sooner than before the bound (a CLEF mix with 2 % of its
    /// events carrying a 6 000-character stack: 98 500 events absorbed in memory with every flush held, against
    /// 262 500). The text lives on the managed heap, as the builds' state does, and the build share is sized for
    /// as many builds as memory affords where the width is often held lower by the cores: what that leaves is
    /// managed memory already counted against the heap, which the frozen tiers' text now holds — no new share of
    /// the heap is taken (<see cref="MemoryBudgets"/>' managed shares stay at their total). The stand: 96 MiB of
    /// build share, one 43.8 MiB build, 52.3 MiB of text — three tiers' worth where it was one. A host whose
    /// width the memory sets keeps the floor: as many tiers' worth as builds.</para>
    /// </summary>
    internal static long FrozenTextBudget(int width, int slots, long tierBytes, long managedBuildBytes, long perBuildBytes)
    {
        long tier     = Math.Max(1L, tierBytes);
        long floor    = width * tier;
        long unused   = managedBuildBytes - width * perBuildBytes;
        return Math.Max(floor, Math.Min(slots * tier, unused));
    }
    /// <summary>
    /// Window anchors that produced no usable merge batch — excluded so the sweep advances
    /// (reset on restart). Keyed by <see cref="SegmentKey"/> for the same reason the catalog is:
    /// an id alone names a segment on one node only, so skip-listing an unreadable local file
    /// would also have excluded a healthy peer replica that shared its id.
    /// </summary>
    internal readonly HashSet<SegmentKey> _mergeSkip = new();   // internal for the quarantine test, as LoadSegmentCatalog is for the scan tests

    /// <summary>
    /// Anchors deferred for the REMAINDER OF THE CURRENT PASS, cleared at the top of every
    /// pass. A bucket whose batch cannot assemble defers its anchor: the candidate set
    /// strictly shrinks within the pass and re-selection falls through to the next bucket —
    /// but a broken bucket still costs one of the pass's MergeWindowAttempts re-selections,
    /// so deferral alone protects the catalog only from FEWER broken buckets than that.
    /// <see cref="_mergeDeferStrikes"/> is the other half: a bucket deferred pass after pass
    /// escalates to the skip-list and stops costing attempts. Until it does, a gone-for-good
    /// file costs two Debug lines and one attempt per pass.
    /// </summary>
    private readonly HashSet<SegmentKey> _mergePassDeferred = new();

    /// <summary>
    /// Deferrals since this anchor last merged. (Not consecutive passes: a pass in which the
    /// bucket simply was not selected does not reset it — only a merge does. Anything that
    /// defers three times without ever merging is broken by any reading.) At
    /// <see cref="MergeDeferEscalationPasses"/> it escalates into <see cref="_mergeSkip"/>:
    /// per-pass deferral alone only moved the stall to the window threshold — each broken
    /// bucket still ate one of the <see cref="MergeWindowAttempts"/> re-selections every pass,
    /// so MergeWindowAttempts broken buckets ahead of a healthy one starved it forever. A
    /// blink (an import mid-rename, a briefly held file) clears in a pass or two and never
    /// reaches the limit; a bucket that is broken pass after pass stops costing attempts.
    /// Strikes are erased when the segment merges. The sets are not disjoint — a corrupt
    /// anchor of a two-segment bucket lands in the skip-list AND the pass deferral — and do
    /// not need to be: the skip-list simply wins.
    /// </summary>
    internal readonly Dictionary<SegmentKey, int> _mergeDeferStrikes = new();   // internal for the bookkeeping test, as _mergeSkip is

    /// <summary>Deferred passes before an anchor is treated as broken rather than blinking.</summary>
    private const int MergeDeferEscalationPasses = 3;

    /// <summary>
    /// Merge outputs, by path, whose manifest is kept because a source it lists may still be on
    /// disk — held by a query's pin, a scanner, a volume that refuses. <see cref="SelectMergeBatch"/>
    /// does not merge one of them again until its manifest is gone.
    ///
    /// <para>Recovery decides a manifest on its output alone, and an output that is gone reads as
    /// a merge that never committed (<see cref="RecoverInterruptedMerges"/>). Merged a second time
    /// while a source of its own was still held, the output left before that source did: the next
    /// sweep dropped the manifest, the held source sat on disk with nothing naming it, and the next
    /// start served it beside the new output — 540 events for 480. Two manifests surviving to one
    /// start, the second listing the first one's output, came to the same end in either order the
    /// directory listed them. An output with a live manifest is never a source, so no manifest
    /// lists another's output.</para>
    ///
    /// <para>Added when a merge keeps its manifest and when a sweep meets a committed one; removed
    /// when either drops it, so one a sweep could not read stays in. The catalog scan's sweep fills
    /// it before the merge gate opens, so a restart forgets nothing. Concurrent only because a scan
    /// a test runs by hand sweeps outside the gate; every other writer and the planner hold it.</para>
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _outputsWithKeptManifest = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Segment ids reserved per flushed tier: one per <see cref="LogLevel"/>, so a tier
    /// can be written as one segment PER LEVEL and the level's id is always
    /// <c>firstId + (byte)level</c>.
    ///
    /// <para>Level-pure segments are what makes retention exact. Expiry is
    /// <c>MaxTimestamp + Ttl(MinLevel)</c>, and MinLevel is the lowest severity VALUE in
    /// the segment — but TTL is not monotonic in that value (Debug 3 d sits below
    /// Information 90 d), so one Debug event in a mixed segment used to drag every Error
    /// beside it to a 3-day deadline. Measured on the sandbox stand before this change:
    /// 279 segments / 1116 MB inside 3 days, 10 segments / ~2 MB older — a clean cliff
    /// exactly where Debug's TTL falls.</para>
    /// </summary>
    private const int LevelSegmentSlots = 6;   // Verbose..Fatal

    // Cold-tier catalog (thread-safe).
    //
    // Keyed by (node, id), not by id. Segment ids are monotonic PER NODE and every node's
    // counter starts at 1, so once a peer replicates anything the two series overlap as a matter
    // of course. Keyed by id alone the second registration simply evicted the first —
    // the flush assigns unconditionally and so, then, did the import — and because the file NAMES
    // cannot collide (a replica is {node}-{id}.seg, a locally written segment
    // {node}-{id}-{minTs}-{maxTs}.seg) both files stayed on disk while only one was in here.
    //
    // All three consumers read this dictionary rather than the directory, so the evicted file
    // left every one of them at once: queries (GetSegments/ListSegments), retention (Values
    // where IsExpired) and the merge planner (foreach over Values). It was therefore never
    // served, never expired and never compacted — disk held for the life of the install, with
    // nothing logged. LoadSegmentCatalog re-ran the same collision on every restart in
    // directory-enumeration order, so which of the two survived could change from boot to boot.
    private readonly SegmentCatalog _segments = new();
    /// <summary>
    /// The background catalog scan the constructor starts, and the record of how it ended — its
    /// state is what every reader goes by:
    /// <list type="bullet">
    /// <item>RAN TO COMPLETION: every listed file was read or decided (whole unless
    /// <see cref="_catalogScanShort"/>).</item>
    /// <item>FAULTED: the scan failed as a whole, and the catalog is short for good (#94).</item>
    /// <item>CANCELED: shutdown stopped it between two files, or before it began — a scan still
    /// held by a test included. Nothing but the engine's own end cancels it: the teardown, or a
    /// constructor that fails after it has started the scan
    /// (<see cref="StopCatalogScanOfAFailedStart"/>); a cancellation of any other kind is a scan
    /// that failed, and faults. The catalog is short because the engine is going away, not because
    /// anything is wrong, and nothing that needs a scanned catalog may take this for one: the store
    /// stays <see cref="QueryAvailability.Loading"/> until the teardown closes it
    /// (<see cref="Availability"/>), the merge gate stays shut (<see cref="TryEnterMergeGate"/>), a
    /// half-written block is not despilled (<see cref="NextDespillableNow"/>), and the counts sweep
    /// does not run (<see cref="BackfillCountsOnceAsync"/>).</item>
    /// </list>
    /// <see cref="DisposeAsync"/> cancels it and waits for it (see <see cref="DisposeCoreAsync"/>).
    /// </summary>
    private readonly Task _catalogLoad;

    /// <summary>
    /// The boot catalog scan has ended and shutdown did not stop it: it read the directory to its
    /// end, or failed as a whole — the two endings after which the catalog is all this process will
    /// ever have of the disk, so a merge may plan over it. A scan shutdown stopped ended early for
    /// neither reason (<see cref="_catalogLoad"/>), and is never this. Final once true: a task's state
    /// does not change after it has completed. (A half-written block asks more of the scan: a word on
    /// each level an earlier run published, which a scan that failed has not given —
    /// <see cref="LevelsWithoutTheScansWord"/>.)
    /// </summary>
    private bool CatalogScanRanToItsEnd => _catalogLoad.IsCompleted && !_catalogLoad.IsCanceled;

    /// <summary>
    /// Completes when the constructor's catalog scan has finished publishing every segment it
    /// found. Until it does, <see cref="ListSegments"/> reports whatever has been added SO FAR —
    /// the scan calls TryAdd one file at a time — so a count taken before this task completes is
    /// a snapshot of a partial catalog, not of the directory.
    ///
    /// <para>Exposed because the absence of it was the whole bug. Tests reached for the only
    /// signal there was: poll until ListSegments() is non-empty, then assert on the total. On an
    /// idle machine the enumeration of a handful of small files finishes inside the first 25 ms
    /// tick and the two are indistinguishable; on a loaded CI runner they are not, and the
    /// assertion sees four, six, eight of ten. Others called LoadSegmentCatalog() by hand to
    /// "drive the scan to completion", which does not replace the background one — it runs a
    /// second scan alongside it, over the same directory.</para>
    ///
    /// <para>Faults are not swallowed: awaiting a scan that threw rethrows here, which is the
    /// right answer for a test asking whether the catalog is ready. So is the cancellation of a scan
    /// <see cref="DisposeAsync"/> stopped: awaited, it throws
    /// <see cref="OperationCanceledException"/> — that catalog is never ready.</para>
    /// </summary>
    internal Task CatalogLoaded => _catalogLoad;

    /// <summary>
    /// Whether a read issued now gets a TRUE answer (#95) — for a caller that ACTS on the answer,
    /// the alert evaluator, which turns a count into a threshold decision.
    ///
    /// <para><see cref="QueryAvailability.Loading"/> until the constructor's catalog scan
    /// (<see cref="CatalogLoaded"/>) has ended: before that, a count covers the hot tier and
    /// whichever segments the scan has registered SO FAR — after a restart, whose final flush put
    /// everything on disk, that is a partial count of the whole window. A scan that FAULTS ends the
    /// state too; the segments it could not reach are missing either way, and holding "loading"
    /// for ever would stop every log alert from ever being evaluated.</para>
    ///
    /// <para><see cref="QueryAvailability.Degraded"/> instead of Available after such a scan (#94):
    /// the task that faulted IS the record that the catalog is short, and it
    /// is final — nothing scans again before a restart. Degraded as well after a scan that left a
    /// segment unread for a reason that is not its bytes (<see cref="_catalogScanShort"/>), and while
    /// a merge output nobody could read for such a reason holds the only copy of events a committed
    /// merge unlinked the sources of (<see cref="_unservedMergeOutputCount"/>). A segment set aside
    /// FOR its bytes (<c>.seg.corrupt</c>), or kept unread because a newer build wrote it, does not
    /// make the store degraded: that is what the disk holds for this build, not a load left
    /// unfinished.</para>
    ///
    /// <para><see cref="QueryAvailability.Closed"/> from <see cref="_writesClosed"/>, the first
    /// step of the teardown after its final flush. Conservative by a few steps — reads stay whole
    /// until <see cref="_snapshotsClosed"/>, after which <see cref="SnapshotTiers"/> THROWS rather
    /// than answering — but past it nothing a caller acts on is worth reading.</para>
    ///
    /// <para><b>A scan SHUTDOWN stopped stays Loading until that Closed</b> — never Available, and
    /// not Degraded either. The teardown cancels the scan first and closes the write path only after
    /// its final flush, and in between the catalog holds whatever the scan had reached: read as
    /// Available, a count over it is the partial count this property exists to keep from a caller.
    /// And Degraded is the wrong word for it: that is a load that ENDED short and stays short until
    /// an operator restarts, which a host may be configured to evaluate its rules on
    /// (<c>Ameto:Alerts:EvaluateOnDegradedStore</c>) — a store on its way down is not that store, and
    /// a rule resolved or fired on its half catalog in its last second would be #95 again. The scan's
    /// task ends Canceled, and nothing but the engine's own end cancels it (<see cref="_catalogLoad"/>).</para>
    ///
    /// <para>Four volatile reads at most (the task's state is one), no lock, no allocation.</para>
    /// </summary>
    public QueryAvailability Availability
    {
        get
        {
            if (Volatile.Read(ref _writesClosed) != 0) return QueryAvailability.Closed;
            switch (_catalogLoad.Status)
            {
                case TaskStatus.RanToCompletion:
                    return Volatile.Read(ref _catalogScanShort) != 0 || Volatile.Read(ref _unservedMergeOutputCount) != 0
                        ? QueryAvailability.Degraded
                        : QueryAvailability.Available;
                case TaskStatus.Faulted:
                    return QueryAvailability.Degraded;
                default:
                    // Still running (or held, or not started) — or Canceled: stopped by shutdown.
                    return QueryAvailability.Loading;
            }
        }
    }

    /// <summary>
    /// 1 once the boot catalog scan has left a segment on disk unregistered for a reason that is not
    /// its bytes — held open by another process, on a share that dropped, a process out of handles —
    /// after its retries (#108's rule, here per the #119 review). Written by the scan, so before its
    /// task completes (a release the read of the task's state above acquires), and never cleared: the
    /// next start reads the file. See <see cref="LoadSegmentCatalogCore"/>.
    /// </summary>
    private int _catalogScanShort;

    /// <summary>
    /// Test seam: an engine constructed while this holds a task starts its catalog scan only once
    /// that task completes — the only way to hold <see cref="QueryAvailability.Loading"/> open. An
    /// <see cref="AsyncLocal{T}"/>, so it reaches only the engines the setting test constructs and
    /// never one a parallel test builds. Null in production.
    ///
    /// <para>A hold nobody releases ends with the engine: <see cref="DisposeAsync"/> cancels the
    /// wait, and a release that comes after it starts nothing. It used to start the scan then — in
    /// a disposed engine, over a directory its test was already deleting.</para>
    /// </summary>
    internal static readonly AsyncLocal<Task?> HoldCatalogScanForTest = new();

    // Hot tiers that have been frozen but whose cold-tier segment file is still
    // being written (or has just been registered but we haven't released the
    // reference yet). Queries must read from these to avoid a visibility gap
    // during flush. Mutated under <see cref="_frozenLock"/>.
    private readonly List<(HotTierSegment Tier, ulong SegId)> _frozenHot = new();
    private readonly object                                   _frozenLock = new();

    // Frozen hot tiers whose cold segment has been written and which are no longer in
    // _frozenHot, but which an in-flight query may still hold a reference to. Disposed
    // once _activeReaders hits zero (see RetireHotTier / DrainRetired). A list (not a
    // single slot) because parallel flushes can retire several tiers concurrently.
    private readonly List<HotTierSegment>                     _retired    = new();
    private readonly object                                   _retireLock = new();

    // Number of HotTierReaderSnapshot instances currently in-flight. Incremented
    // by OpenHotTierReader, decremented by snapshot.Dispose(). Used to eagerly
    // release retired hot tiers when no query could possibly observe them.
    private int _activeReaders;

    // Monotonic segment-id allocator. Every id a segment file can ever carry comes from
    // here — flush blocks, merges, WAL-recovery segments — so an id is never reused.
    //
    // NEVER touch this field directly. Go through AllocateSegmentId /
    // AllocateSegmentIdBlock / AdvanceSegmentIdFloor, which hold _segIdLock.
    private          ulong                                _nextSegmentId = 1;

    /// <summary>
    /// Guards <see cref="_nextSegmentId"/>. Its own lock rather than <c>_flushLock</c> because the
    /// writers do not share a thread model: flush and merge reserve ids while holding the async
    /// flush lock, but <see cref="ImportSegment"/> runs synchronously on whatever thread the
    /// replication endpoint handed it, and making that path wait on a <c>SemaphoreSlim</c> would
    /// either block a request thread behind a swap or force the import path to become async.
    ///
    /// <para>Every critical section under it is a read, an add and a store — no I/O, no await, so
    /// the lock is never held across a suspension point and the ordering (_flushLock outside,
    /// _segIdLock inside) is the only one that exists.</para>
    /// </summary>
    private readonly System.Threading.Lock                _segIdLock = new();

    /// <summary>
    /// Serialises <see cref="ImportSegment(string, string)"/> against other imports AND against
    /// <see cref="DeleteSegmentAsync(SegmentKey, CancellationToken)"/>: two peers pushing
    /// different segments under one key would otherwise both find it free and both rename onto
    /// the same path, and a delete landing between an import's publish and its rename would
    /// orphan the file the rename lands. On the collision path the section also reads the
    /// incumbent's header and footer (never its blocks) to judge it — so the hold is bounded by
    /// metadata reads, not by file size.
    ///
    /// <para>Taken by <c>ImportSegment</c>, by <c>DeleteSegmentAsync</c> — a delete landing
    /// inside an import's publish-to-rename window would otherwise orphan the file the rename
    /// lands — by the parked-delete retry (<see cref="TryCompletePendingSegmentDelete"/>), by a
    /// merge's commit for its swap (<see cref="CommitMerge"/>) and, one source file at a time, by
    /// the unlinks after it (<see cref="SettleMergedSources"/>, through the retry), by merge
    /// recovery the same way for a crashed merge's sources (<see cref="RecoverInterruptedMerges"/>,
    /// the catalog scan's own sweep included, before it lists the directory); and emptied
    /// by the header scan's missing-file fallback (<see cref="OpenForHeaderScan"/>) to wait out
    /// an import's rename. It still excludes none of the other writers into the catalog: flush
    /// publication holds <c>_frozenLock</c>, WAL recovery holds nothing, and the boot scan runs
    /// on a background task while the replication endpoint is already serving. That is why the
    /// registration itself is a compare-and-swap rather than a store: holding this lock says
    /// nothing about whether the value read at the top of the section is still there at the
    /// bottom of it.</para>
    ///
    /// <para>Lock order: this, then <see cref="_scanDeleteGate"/>, then either of two leaves —
    /// the catalog's build lock (<see cref="SegmentCatalog.Swap"/>) and
    /// <see cref="_mergedAwayGate"/> (<see cref="RecordMergedAwaySegment"/>,
    /// <see cref="PublishMergedAwayMark"/>), both taken under the two by a merge's commit and by
    /// merge recovery's late commit of an output whose verdict waited
    /// (<see cref="RecoverInterruptedMerges"/>). Nothing that holds any of those three takes this
    /// one, and the allocator floor is raised before an import enters, so <c>_segIdLock</c> is never
    /// taken under it. Each hold is short: an import's is a dictionary exchange and a rename (the
    /// segment's contents were read before it); a delete's, a removal and one unlink; a merge
    /// commit's, one swap and a park per source, with no unlink at all; merge recovery's, a lookup
    /// and a park per source, the removal of each listed source the catalog names, and — committing
    /// a verdict that waited — one swap with a record per source.</para>
    /// </summary>
    private readonly System.Threading.Lock                _importLock = new();

    // The live WAL's reserved id block lives in WriteState.WalSegId (see its doc) so it
    // swaps atomically with the WAL it names.

    // Time-sortable event id generator (Snowflake layout). Assigns EventId.RawValue
    // on the write path so sorting by Id ≡ sorting by ingest time.
    private readonly EventIdGenerator                    _idGen;

    // String intern pool shared with ingestion
    public StringInternPool TemplatePool { get; } = new();

    public StorageEngine(IOptions<ServerOptions> options, RetentionStore retentionStore, ILogger<StorageEngine> logger)
        : this(options, retentionStore, logger, MemoryBudgets.Current())
    {
    }

    /// <summary>
    /// The engine a test gets when it intends to drive compaction ITSELF. Identical to the
    /// public constructor but for <paramref name="maintenanceStartDelay"/> — how long
    /// <see cref="RunColdMaintenanceLoopAsync"/> lets startup settle before its first pass.
    /// <see cref="DefaultMaintenanceStartDelay"/> everywhere else, and nothing the production
    /// path can reach any other way.
    ///
    /// <para>A constructor parameter rather than a settable field because the constructor is
    /// what STARTS that loop: a field assigned from an object initialiser is assigned after the
    /// constructor returns, and on an empty data directory the catalog scan the loop waits on
    /// finishes in microseconds — so the loop can read the field before the test writes it. That
    /// is the race this seam exists to remove, so the seam may not contain one.</para>
    ///
    /// <para><paramref name="bootScanHeldUntil"/>, when given, holds the boot catalog scan until
    /// it completes — for a test of what may and may not run before the catalog has loaded. A
    /// constructor parameter for the same reason: the constructor starts that scan.</para>
    /// </summary>
    internal StorageEngine(
        IOptions<ServerOptions> options, RetentionStore retentionStore, ILogger<StorageEngine> logger,
        TimeSpan maintenanceStartDelay, Task? bootScanHeldUntil = null)
        : this(options, retentionStore, logger, MemoryBudgets.Current(), maintenanceStartDelay, bootScanHeldUntil)
    {
    }

    /// <summary>
    /// Takes the memory budgets instead of reading them from this process, so a test can build
    /// the engine a 512 MB container would get on a machine that is not one. Not public: the DI
    /// container only sees the constructor above.
    /// </summary>
    internal StorageEngine(
        IOptions<ServerOptions> options, RetentionStore retentionStore, ILogger<StorageEngine> logger,
        MemoryBudgets budgets, TimeSpan? maintenanceStartDelay = null, Task? bootScanHeldUntil = null,
        TimeSpan indexSinkWait = default)
    {
        _shutdown              = _cts.Token;
        _maintenanceStartDelay = maintenanceStartDelay ?? DefaultMaintenanceStartDelay;
        _indexSinkWait         = indexSinkWait;
        _options        = options.Value;
        _retentionStore = retentionStore;
        _logger         = logger;
        _budgets        = budgets;
        // ── Flush RAM budgets ────────────────────────────────────────────────────
        // A flush costs memory in two separate places, and each needs its own bound:
        //
        //   managed — the index build (inverted + trigram + bloom accumulators, then the
        //             serialised blobs). Measured at ~1.15 KB/event for trace-carrying
        //             events, ~0.8 KB/event without trace ids
        //             (tests/Ameto.Perf/IndexBuildRetentionProbe). One of these is live
        //             per CONCURRENT flush, so it scales with _flushConcurrency.
        //   native  — the frozen tier itself, held until its cold segment is written.
        //             Scales with _flushSlots.
        //
        // Sizing the width off Environment.ProcessorCount alone (the old
        // ProcessorCount / 2, capped 8) ignored the managed half entirely: on a 20-core
        // host that is 8 concurrent builds, i.e. 8 × ~150 MB of index state on top of the
        // frozen tiers — the observed ~1 GB sawtooth, at ~40 % CPU for the length of the
        // burst. The width is now the smaller of the core-based figure and what the
        // managed budget affords.
        long tierFootprint  = HotTierSegment.NativeBytesFor(Math.Max(1, _options.HotTier.MaxSizeBytes));
        int  eventCapacity  = HotTierSegment.EventCapacityFor(Math.Max(1, _options.HotTier.MaxSizeBytes));
        long perFlushManaged = Math.Max(1L, (long)eventCapacity * IndexBuildBytesPerEvent);

        // The OTHER workload this semaphore admits. A merge runs the same index build through the
        // same slot, but its size comes from the group payload budget rather than from the tier:
        // at the 64 MB default that is a heavier build than the stand's whole 16 MB tier, so the
        // width — which exists to bound concurrent builds — was computed for the lighter of the
        // two, and the ceiling logged below was not the ceiling enforced. Both halves are fixed
        // here: the group budget is scaled by what the managed budget affords, and the width is
        // taken from the HEAVIER build.
        _groupPayloadBudgetBytes = Math.Clamp(
            _budgets.ManagedBuildBytes / MergeGroupBudgetDivisor,
            MinGroupPayloadBudgetBytes,
            SegmentWriter.DefaultGroupPayloadBudgetBytes);
        long perMergeManaged = Math.Max(1L, (long)(_groupPayloadBudgetBytes * MergeBuildBytesPerGroupByte));
        long perBuildManaged = Math.Max(perFlushManaged, perMergeManaged);

        int widthByMemory = (int)Math.Clamp(_budgets.ManagedBuildBytes / perBuildManaged, 1, 64);
        int flushWidth = _options.HotTier.FlushConcurrency > 0
            ? Math.Min(_options.HotTier.FlushConcurrency, 64)
            : Math.Clamp(Math.Min(Environment.ProcessorCount / 2, widthByMemory), 1, 8);
        _flushConcurrency = new SemaphoreSlim(flushWidth);

        // In-flight tier cap: bound the frozen-tier backlog by REAL native footprint.
        // The previous 1.4 × MaxSizeBytes estimate under-counted by up to 17x on small
        // events, so the "1 GB" budget it computed could hold multiple GB in practice.
        // Floored at the flush width so every concurrent flush can still hold a slot.
        int flushSlots = Math.Clamp((int)(_budgets.NativeTierBytes / tierFootprint), flushWidth, 64);
        _flushSlots = new SemaphoreSlim(flushSlots, flushSlots);
        FlushWidth  = flushWidth;
        FlushSlots  = flushSlots;
        _tierTextBytes         = TierTextBudget(_options.HotTier.MaxSizeBytes, in _budgets);
        _frozenTextBudgetBytes = FrozenTextBudget(flushWidth, flushSlots, _tierTextBytes,
                                                  _budgets.ManagedBuildBytes, perBuildManaged);
        _maxMessageBytes       = MaxMessageBytes(_options.Ingestion);
        _maxExceptionBytes     = MaxExceptionBytes(_options.Ingestion);
        WarnOfATextLimitNotAsSet("Ingestion.MaxEventMessageBytes", _options.Ingestion.MaxEventMessageBytes, _maxMessageBytes);
        WarnOfATextLimitNotAsSet("Ingestion.MaxEventExceptionBytes", _options.Ingestion.MaxEventExceptionBytes, _maxExceptionBytes);

        // Report the ceilings these settings actually produce, not just the inputs — an
        // explicit HotTier.FlushConcurrency override raises them, and that should be
        // visible in the journal rather than inferred.
        long managedCeiling = (long)flushWidth * perBuildManaged;
        long nativeCeiling  = (long)flushSlots * tierFootprint;

        _logger.LogInformation(
            "Flush budgets: width={Width} (×{PerBuild} MB managed = {ManagedCeiling} MB; " +
            "a flush holds {PerFlush} MB, a merge {PerMerge} MB in {GroupBudget} MB groups), " +
            "slots={Slots} (×{Tier} MB native = {NativeCeiling} MB), frozen text≤{FrozenText} MB, tier={Events} events / {Payload} MB payload / {TierText} MB of its events' own text; " +
            "derived from a {ManagedLimit} MB managed-heap limit and {PhysicalLimit} MB physical: " +
            "managed≤{ManagedBudget} MB, native≤{NativeBudget} MB ({Source}); " +
            "index cache≤{CacheBudget} MB ({CacheSource}), native≤{CacheNativeBudget} MB, idle evict {IdleEvict}",
            flushWidth, perBuildManaged / 1048576, managedCeiling / 1048576,
            perFlushManaged / 1048576, perMergeManaged / 1048576, _groupPayloadBudgetBytes / 1048576,
            flushSlots, tierFootprint / 1048576, nativeCeiling / 1048576, _frozenTextBudgetBytes / 1048576,
            eventCapacity, _options.HotTier.MaxSizeBytes / 1048576, _tierTextBytes / 1048576,
            _budgets.ManagedLimitBytes / 1048576,
            _budgets.PhysicalLimitBytes / 1048576,
            _budgets.ManagedBuildBytes / 1048576,
            _budgets.NativeTierBytes / 1048576,
            _budgets.IsConstrained ? "host-constrained" : "fixed ceilings",
            // The EFFECTIVE figure, not the derivation: Query.IndexCacheBytes overrides it, and
            // this line is the only place an operator is told what the cache will hold. Reporting
            // the derivation meant a stand configured to 48 MB was told 57, and a big host
            // configured to 4 GB was told 256 — under-reporting, which is the direction that
            // ends in an OOM kill. /api/diagnostics was given exactly this treatment in this same
            // round (indexCacheBudgetBytes reports what the cache was BUILT with); the startup
            // line was not. Resolving SegmentIndexCache itself is not available here: storage is
            // registered before the query services that construct it.
            _options.Query.EffectiveIndexCacheBytes / 1048576,
            _options.Query.IndexCacheBytes.HasValue ? "configured" : "derived",
            // The cache's OTHER ceiling, on the same line for the same reason: an operator can now
            // move it — a configured budget raises it, clamped to the host's share — and these are
            // the bytes the GC cannot see. Reading it off a running server's /api/diagnostics is
            // the harder road on exactly the constrained hosts this line was added for.
            _options.Query.EffectiveIndexCacheNativeBytes / 1048576,
            _options.Query.IndexCacheIdleEvict);

        // Both clamps are floored so at least one flush can always proceed. That floor
        // WINS over the budget: at a large MaxSizeBytes a single tier no longer fits, and
        // the engine quietly runs above the ceiling rather than refusing to start. The
        // budget is a target, not a guarantee — say so instead of letting the line above
        // read like one.
        if (perBuildManaged > _budgets.ManagedBuildBytes || tierFootprint > _budgets.NativeTierBytes)
            _logger.LogWarning(
                "A single build of a {Payload} MB tier ({PerFlush} MB managed + {Tier} MB native) does not fit " +
                "the flush budget ({ManagedBudget} MB managed / {NativeBudget} MB native). One flush must always " +
                "be allowed to run, so these budgets cannot be honoured at this tier size — peak RAM will exceed " +
                "them. Lower HotTier.MaxSizeBytes to bring the peak down.",
                _options.HotTier.MaxSizeBytes / 1048576, perBuildManaged / 1048576, tierFootprint / 1048576,
                _budgets.ManagedBuildBytes / 1048576, _budgets.NativeTierBytes / 1048576);
        _idGen    = new EventIdGenerator(_options.NodeId);
        _dataDir  = _options.DataDirectory;
        _walDir   = Path.Combine(_dataDir, "wal");
        _segDir   = Path.Combine(_dataDir, "segments");

        Directory.CreateDirectory(_walDir);
        Directory.CreateDirectory(_segDir);

        // Surface intern-pool saturation: past it, every event stores its own template
        // string instead of a pool index, so per-event memory rises permanently. Either limit
        // saturates it — the count of strings or the text they hold (round-5 M-E: the line named
        // only the count, and a pool spent by a few long texts read as one built by interpolation).
        // With a part for each service (#138) the pool no longer fills: the line comes when it would
        // have, and names the service that took most — the one to look at. Of service names alone it comes
        // later than that: a name that waits for another's slot is not counted, so at most
        // StringInternPool.MostNameSights of them are in a minute.
        TemplatePool.PoolExhausted += size =>
        {
            var (service, held) = TemplatePool.LargestSource();
            _logger.LogWarning(
                "Message-template intern pool turns new texts away: {Count} of {Size} entries and {Chars} of {MaxChars} characters " +
                "of text are taken, and {Refused} new texts were turned away. Most entries came from service {Service}: {Held}. A template or service " +
                "name the pool turns away is not de-duplicated — each event carries its own, and per-event memory and WAL size " +
                "rise. Many entries usually means templates built by interpolation (a distinct template per event) rather than " +
                "passed as structured parameters; much text, long templates (a text over {MaxText} characters is never pooled).",
                TemplatePool.ClaimedCount, size, TemplatePool.PooledChars, TemplatePool.MaxPooledChars, TemplatePool.RefusedCount,
                service, held, TemplatePool.MaxTextChars);
        };

        _write = new WriteState(CreateHotTier(), null, 0);
        // The next segment id MUST be known before any flush, but it lives in the
        // file NAMES ({node}-{segId}-{minTs}-{maxTs}.seg) — a cheap directory
        // listing, no file opens. The expensive part (opening every segment to
        // read its catalog entry) runs in the background: ingest and the HTTP
        // endpoints come up immediately; cold segments become queryable as the
        // scan progresses (the catalog is a ConcurrentDictionary keyed by id, so
        // concurrent flush registrations are safe).
        InitNextSegmentIdFromFileNames();
        // Leftover temp files are swept HERE, not in the background catalog scan, because the
        // scan runs with everything else already up. Two live writers produce files this sweep's
        // masks match: the replication endpoint staging a body under {node}-{id}.{nonce}.seg.tmp
        // -- written by a request thread holding no lock -- and the WAL replay two lines down. A
        // background sweep deleted them out from under their writers; on Linux the unlink
        // succeeds beneath the open handle and a healthy push then fails on a file that no
        // longer has a name. In the constructor there is nothing to race: no endpoint is bound,
        // no recovery has started, no merge can be running. Same reasoning and same shape as the
        // metrics engine's constructor sweep.
        SweepLeftoverTempFiles();
        // Quarantined segments are invisible to everything else on purpose -- the sweep walks
        // *.seg.tmp, the scan and the planner walk *.seg, retention walks the catalog -- so
        // without this line they would be mentioned exactly once, at the moment of quarantine,
        // and an operator a year later would see disk usage disagree with retention with no
        // hint as to why. One Warning per start: nothing is deleted, the silence is.
        var corrupt = Directory.GetFiles(_segDir, "*.seg.corrupt");
        if (corrupt.Length > 0)
            _logger.LogWarning(
                "Quarantined segments present: {Count} file(s), {Bytes:N0} bytes in {Dir} — " +
                "unreadable at some earlier start, kept for an operator to inspect or remove.",
                corrupt.Length, corrupt.Sum(static f => new FileInfo(f).Length), _segDir);
        // Two seams, one hold: #97's constructor parameter for a test that builds the engine itself,
        // and #95's AsyncLocal for one that gets it from the container (the host's DI).
        //
        // Started WITH the shutdown token: Task.Run ends a task Canceled only for the token it was
        // given, and Canceled is how every reader of this task tells a scan shutdown stopped from one
        // that ran to its end (see _catalogLoad). A scan the teardown overtakes before it has started
        // never runs at all.
        var heldUntil = bootScanHeldUntil ?? HoldCatalogScanForTest.Value;
        _catalogLoad  = heldUntil is null ? Task.Run(LoadSegmentCatalog, _shutdown) : LoadSegmentCatalogOnceReleasedAsync(heldUntil);
        // A block an earlier run half-despilled waits for the scan (RunDespillLoopAsync): wake the loop when it ends.
        _catalogLoad.ContinueWith(static (_, s) => ((StorageEngine)s!).WakeDespill(), this,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            ReplayOrphanedWals();
            // After the replay, before the first WAL opens: their blocks must be reserved before
            // anything new is handed one. They are despilled in the background, not here — a long
            // spill can be gigabytes, and the server takes ingest from second zero.
            DiscoverSpillFiles();
            BeforeBootWalOpenForTest.Value?.Invoke();   // the window #131 is about; throwing from it is the crash in it
            var (bootWal, bootSegId) = OpenWalCore();
            _write = new WriteState(_write.Hot, bootWal, bootSegId);
            // The empty and corrupt logs the replay spent: deleted only now, with the boot log — the new
            // record on disk of the last block handed out — in place (#131; see ReplayOrphanedWal).
            DeleteLogsSpentBeforeBootWal(bootWal);
        }
        catch
        {
            // A start that fails here fails with its scan already running, and nobody will dispose
            // an engine that never came to be: the scan ends with it, here.
            StopCatalogScanOfAFailedStart();
            throw;
        }

        // Age-based flush loop
        _flushLoop = RunFlushLoopAsync(_cts.Token);
        // Periodic WAL msync — the durability contract for acknowledged-but-unflushed events
        _walFlushLoop = RunWalFlushLoopAsync(_cts.Token);
        // Cold-tier maintenance: interrupted-merge recovery + small-segment merges
        _maintenanceLoop = RunColdMaintenanceLoopAsync(_cts.Token);
        // Spilled blocks into segments, as flush slots come free. Started OFF the constructor: the
        // loop's first pass reads and registers a whole block (a tier's worth) before its first
        // real await, and called inline it did that here, delaying the engine — and always before
        // the indexing layer had wired IndexSinkFactory, so that block's segments were written
        // without index sections. On the pool it usually starts after the wiring; the window is
        // narrowed to the hosted services' start, not closed.
        var despillHeld = HoldDespillForTest.Value;
        _despillLoop = Task.Run(() => RunDespillLoopAsync(despillHeld, _cts.Token));
        // The spill volume's free space, measured off every lock (SpillVolumeFreeBytes): the first
        // measurement now, so the floor check has one by the time a spill is wanted.
        StartSpillFreeMeasure();
        // Last: a constructor that throws before here leaves no counts.db handle behind (review of
        // #158, N4). Nothing above reads the store; Open itself never throws.
        _countsStore = SegmentCountsStore.Open(_options.DataDirectory, logger);
    }

    /// <summary>
    /// The constructor threw after it had started the catalog scan — the replay of an orphaned log,
    /// or the open of the boot log, failed. The scan is the one thing of this engine already
    /// running, and no <see cref="DisposeAsync"/> will ever come for it: it used to read the
    /// directory to its end in an engine nobody held, beside whatever its caller opened next. It
    /// is stopped and waited for as the teardown does it — between two files, within the shutdown
    /// budget, with an Error for a scan that outlasts it — on the thread the constructor is failing
    /// on. Never throws: the constructor's own failure is what its caller must hear.
    ///
    /// <para>Internal so a test can run it by hand on an engine it holds, with the budget
    /// shortened: through the constructor the budget is the 30 s it is born with.</para>
    /// </summary>
    internal void StopCatalogScanOfAFailedStart()
    {
        // Each in a try of its own: a callback that throws from the cancel has told the scan all the
        // same, and the wait must still be made — the line below says the budget ran out.
        try { _cts.Cancel(); }
        catch (Exception) { /* the token is cancelled whatever a callback threw */ }
        try { _catalogLoad.Wait(_shutdownWaitBudget); }   // throws for a scan that ended Canceled or faulted: ended is all that is asked
        catch (Exception) { /* however the scan ended */ }

        if (_catalogLoad.IsCompleted) return;
        try
        {
            _logger.LogError(
                "The log engine failed to start, and the catalog scan of {Dir} it had begun had not ended {Budget}s after " +
                "it was told to stop. It stops at its next check; until then it may hold a segment open",
                _segDir, _shutdownWaitBudget.TotalSeconds);
        }
        catch (Exception) { /* the line is lost; the constructor's failure is not */ }
    }

    /// <summary>How long the cold-maintenance loop lets startup settle before its first pass.</summary>
    internal static readonly TimeSpan DefaultMaintenanceStartDelay = TimeSpan.FromMinutes(3);

    /// <summary>
    /// The settle delay THIS instance uses. Readonly and assigned in the constructor, so the
    /// loop the constructor starts cannot observe it unwritten. Off every hot path: read once
    /// per process, before the first pass.
    /// </summary>
    private readonly TimeSpan _maintenanceStartDelay;

    private int _coldMaintenancePasses;

    /// <summary>
    /// How many passes <see cref="RunColdMaintenanceLoopAsync"/> has STARTED. A test that drives
    /// <see cref="TryMergeSmallSegmentsOnceAsync"/> itself and then counts the events its
    /// segments serve is only meaningful while this reads 0. The merge gate
    /// (<see cref="_mergeGate"/>) keeps a background pass from merging a batch a second time,
    /// but not from holding the gate when the test calls, and the test's merge is then
    /// <see cref="MergeOutcome.Busy"/> and merges nothing. Asserting on it means a settle delay
    /// that quietly came back cannot pass itself off as a flake.
    /// </summary>
    internal int ColdMaintenancePassesStarted => Volatile.Read(ref _coldMaintenancePasses);

    /// <summary>
    /// 1 while a merge, or a maintenance pass around one, runs; a compare-exchange from 0 is what
    /// starts either (<see cref="TryEnterMergeGate"/>), and a caller that loses it does nothing
    /// and reports <see cref="MergeOutcome.Busy"/>.
    ///
    /// <para>The planner is deterministic, oldest bucket first, so two merges started together
    /// pick the SAME batch, both write an output, both commit, and the batch's events are then on
    /// disk twice for good (#85: +6 400 and +48 281 events when a test's merges met the
    /// background loop's). Excluding the second CALL rather than the batch — an "in merge" mark
    /// on its sources — because that is not the only thing two merges share: the planner's
    /// bookkeeping (<see cref="_mergeSkip"/>, <c>_mergePassDeferred</c>, <c>_mergeDeferStrikes</c>)
    /// is plain collections owned by one thread, the merged-away mark
    /// (<see cref="MayHaveBeenMergedAway"/>) is argued for one merge at a time, and a pass's
    /// recovery sweep reads an in-flight merge's manifest, with its output already moved into
    /// place, as a crashed merge and deletes sources the catalog still names. Merges are bounded
    /// by the flush slots anyway, so a second one in parallel would buy nothing.</para>
    ///
    /// <para>Not a wait: the loser returns at once with no queued work, no semaphore and no
    /// cancellation to thread through. It says Busy, not "nothing to merge": a caller that runs
    /// merges to a fixpoint would otherwise stop short, and the maintenance loop would take a
    /// lost gate for an idle catalog and sleep its long pause (see <see cref="PauseAfter"/>).</para>
    ///
    /// <para>Shut until the boot catalog scan has finished (<see cref="TryEnterMergeGate"/>).
    /// The scan does not take the gate, and it does what the gate keeps a pass from doing beside
    /// a live merge: it runs the same recovery sweep, and it registers every <c>*.seg</c> it
    /// lists — a merge output between its move and its swap among them, beside the sources the
    /// catalog still names, which is #85's double count by another road. The maintenance loop
    /// waits for the load before its first pass; the gate makes that hold for every caller.
    /// A scan a TEST runs by hand (<see cref="LoadSegmentCatalog"/>) is not covered.</para>
    /// </summary>
    private int _mergeGate;

    /// <summary>The answer of a merge or pass that found the gate taken; cached, since it carries no state.</summary>
    private static readonly Task<MergeOutcome> BusyOutcome = Task.FromResult(MergeOutcome.Busy);

    /// <summary>Pause after a pass that merged a batch, or lost the gate to one that is merging: a backlog may be waiting.</summary>
    internal static readonly TimeSpan BacklogPause = TimeSpan.FromSeconds(15);

    /// <summary>Pause after a pass that found nothing to merge.</summary>
    internal static readonly TimeSpan IdlePause = TimeSpan.FromSeconds(600);

    /// <summary>
    /// How long the maintenance loop waits after a pass that ended with
    /// <paramref name="outcome"/>. Busy is a backlog pause, not an idle one: the gate was taken
    /// by a merge (a test's, or a manual trigger's), which says nothing about whether more is
    /// waiting, and ten minutes is a long time to find out.
    /// </summary>
    internal static TimeSpan PauseAfter(MergeOutcome outcome) =>
        outcome == MergeOutcome.NothingToMerge ? IdlePause : BacklogPause;

    /// <summary>
    /// Takes the merge gate, unless another merge or pass holds it or the boot catalog scan has
    /// not finished yet (faulted counts as finished, as it does for the maintenance loop). The
    /// load only ever goes from running to finished, so a check before the exchange cannot be
    /// overtaken.
    ///
    /// <para>A scan shutdown stopped has not finished and never will
    /// (<see cref="CatalogScanRanToItsEnd"/>): the gate stays shut. Its recovery sweep may not have
    /// reached every manifest, so the outputs a merge must leave alone
    /// (<see cref="_outputsWithKeptManifest"/>) may not all be known — and the engine is closing.</para>
    /// </summary>
    private bool TryEnterMergeGate() =>
        CatalogScanRanToItsEnd && Interlocked.CompareExchange(ref _mergeGate, 1, 0) == 0;

    /// <summary>
    /// Cold-tier maintenance: finish any interrupted merge, then MERGE small segments into
    /// large ones. A long-running server accumulates thousands of ~100 KB age-flush segments
    /// and per-file index/catalog overhead dwarfs their payload. Paced by a pause between
    /// batches; the flush path stays untouched, so ingest is unaffected.
    ///
    /// <para>This loop also ran a one-shot LZ4-HC sweep over cold segments, removed once the
    /// merge started writing <see cref="SegmentCompression.High"/> itself. The sweep could
    /// only rewrite v4/v5 envelopes, so on a v7 catalog it walked every segment on every tick
    /// and rewrote none — see the commit that deleted it for why a v7-capable transform is
    /// not worth having.</para>
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task RunColdMaintenanceLoopAsync(CancellationToken ct)
    {
        // Wait for the catalog ENUMERATION, not for a guess at how long it takes. It opens every
        // .seg with computeUncompressedBytes: true, which is slowest in exactly the
        // thousands-of-small-segments case compaction exists for — so a fixed delay can expire
        // mid-scan, and a source this sweep deletes then gets re-registered by the enumeration
        // still running behind it, leaving a catalog entry pointing at a file that is gone.
        // (Not data loss: RecoverInterruptedMerges does run before the enumeration. But the
        // resurrected entry becomes a merge candidate, fails to open and is skip-listed until
        // restart.)
        try { await _catalogLoad.WaitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            try { _logger.LogWarning(ex, "Segment catalog load faulted — maintenance continues"); }
            catch (Exception) { /* the line is lost; maintenance is not */ }
        }

        try { await Task.Delay(_maintenanceStartDelay, ct); } // let startup settle
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception) { /* the pause could not be set up: start now */ }

        // Round again whatever fails, as the WAL loop (round-5 review L-3, the same here): the line that
        // says a pass failed allocates, and so does the pause, and a throw out of either ended the loop
        // for good — no segment merged, no interrupted merge finished, no parked delete swept again until
        // a restart.
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // One batch per iteration, short pause while a backlog exists.
                MergeOutcome outcome;
                Interlocked.Increment(ref _coldMaintenancePasses);
                try { outcome = await RunColdMaintenancePassAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    try { _logger.LogError(ex, "Segment merge pass failed"); }
                    catch (Exception) { /* the line is lost; the loop is not */ }
                    outcome = MergeOutcome.NothingToMerge;
                }
                if (outcome == MergeOutcome.Merged)
                {
                    // A merge briefly holds the batch, its native tier copy and the index builders.
                    // Ask for a background gen2 once it is over, so that garbage is reclaimed and the
                    // pools' gen2 trims fire — not the blocking compacting collection and working-set
                    // dump this used to force (see ReleaseMaintenanceMemory). What it no longer does
                    // is hand the freed pages back to the OS at once: after the last merge of a
                    // backlog the heap stays committed, and on Windows resident, until the GC's own
                    // policy or an aggressive collection gives it back — who still asks for one is
                    // said in ReleaseMaintenanceMemory's doc, and only there. RSS on an idle server
                    // therefore settles at the merge's high-water mark rather than falling right after
                    // it, which is the price of not stopping the world every two minutes while merges
                    // run.
                    //
                    // Gated on a merge having HAPPENED, which is what keeps an idle server from
                    // paying for this. The removed HC sweep had its own release behind a bytes
                    // floor for the same reason: its idle pass rewrote the one or two tiny
                    // segments flushed since the last tick ("saved 0.0 MB") and a day's log
                    // showed that shape paying a blocking compacting gen2 plus a working-set
                    // dump six times an hour, around the clock, the working set sawing between
                    // ~50 and ~130 MB. With the sweep gone an idle tick does no work at all, so
                    // there is nothing to release and no floor to test.
                    ReleaseMaintenanceMemory();
                }

                try { _beforeLoopWaitForTest?.Invoke("maintenance"); await Task.Delay(_maintenancePauseForTest ?? PauseAfter(outcome), ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }
            catch (Exception)
            {
                // Anything else — the pause could not be set up, out of memory: a blocked pause, with
                // nothing to allocate, then round again.
                Thread.Sleep(1000);
            }
        }
    }

    /// <summary>Test seam: the maintenance loop's pause after every pass, in place of <see cref="PauseAfter"/>'s.</summary>
    internal TimeSpan? _maintenancePauseForTest;

    /// <summary>
    /// One pass of <see cref="RunColdMaintenanceLoopAsync"/>: the two sweeps, then one merge
    /// batch; the outcome is the merge's. The merge's exceptions, cancellation included,
    /// reach the loop; the sweeps log their own and never stop the merge behind them.
    ///
    /// <para>Internal so a test can run a pass without the loop's three-minute settle. Past the
    /// background retry's window the deferred-delete sweep below and retention's are the only
    /// retries a parked file gets, so dropping either must fail a test and not only a stand.</para>
    ///
    /// <para>Under the merge gate (<see cref="_mergeGate"/>), sweeps included: a pass that finds
    /// a merge or another pass running, or the boot catalog scan not yet finished, does nothing
    /// and returns <see cref="MergeOutcome.Busy"/>.</para>
    /// </summary>
    internal Task<MergeOutcome> RunColdMaintenancePassAsync(CancellationToken ct)
    {
        // The recovery sweep below cannot tell a crashed merge from one in flight: both are a
        // manifest beside an output at its final name. Only the gate keeps it off a live one.
        if (!TryEnterMergeGate()) return BusyOutcome;

        try
        {
            _beforeMaintenanceSweeps?.Invoke();

            // Finish any merge whose source deletion was blocked by an open reader
            // (the manifest survives until every source file is gone).
            try { RecoverInterruptedMerges(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Merge recovery sweep failed"); }

            // Segment files whose delete outlasted the background retry (see DeleteSegmentAsync).
            try { RetryPendingSegmentDeletes(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Deferred segment delete sweep failed"); }
        }
        catch
        {
            // Until MergeUnderGateAsync takes it over, the gate is this method's to let go. The
            // sweeps catch their own failures, but not a throw from the logging in those catches,
            // nor anything else between here and the hand-over; escaping with the gate taken, it
            // stayed taken for the life of the process — every later pass and merge reporting
            // "nothing merged", and compaction stopped without another word.
            Volatile.Write(ref _mergeGate, 0);
            throw;
        }

        // Handed back, not awaited: MergeUnderGateAsync lets go of the gate when the merge ends.
        return MergeUnderGateAsync(ct);
    }

    /// <summary>
    /// Test hook: called by <see cref="RunColdMaintenancePassAsync"/> with the merge gate taken,
    /// before its sweeps. A throw from it is anything escaping the pass before the merge.
    /// </summary>
    internal Action? _beforeMaintenanceSweeps;

    /// <summary>
    /// Hands back what a merge pass just used — as a BACKGROUND gen2, not the aggressive blocking
    /// compacting one this used to force. That one stopped every thread, ingest and query included,
    /// for a full mark and compaction of the heap (40–65 ms on 20 cores; longer on the two-core
    /// stand), decommitted everything it freed for the next flush to re-commit page by page, and on
    /// Windows emptied the working set behind it, so the mapped WALs and the native tiers faulted
    /// back in — once every two minutes for as long as merges had a backlog. Aggressive mode is for
    /// a process going idle, not one about to allocate the same 40–90 MB again.
    ///
    /// <para>What the background collection does and does not do: it reclaims the same garbage and
    /// fires the gen2 callbacks the pools trim on (<see cref="PoolTrimPolicy.OnGen2Collection"/>),
    /// with two short suspensions in the common case — the runtime decides the shape, and under
    /// <c>GCConserveMemory</c> with a fragmented heap it may compact instead. It does not decommit
    /// what it frees: handing pages back to the OS is the aggressive shape's job, and that shape is
    /// <see cref="RamPressureService"/>'s alone, under pressure only (the metric rollup asks for a
    /// background collection too, <c>MetricStorageEngine.ReleaseRollupMemory</c>) — so an idle server's
    /// RSS now settles at the merge's high-water mark instead of dropping right after it. Routed
    /// through <see cref="AggressiveGcGate"/>, which keeps a timestamp per shape: this request yields
    /// to a recent aggressive collection (nothing left to reclaim) and to a recent background one —
    /// its own spacing, or a metric rollup's sweep (<c>MetricStorageEngine.ReleaseRollupMemory</c>)
    /// within the two minutes — and an aggressive collection never yields to it. Skipping is fine:
    /// the next natural gen2 reclaims the garbage either way.</para>
    ///
    /// <para>What the maintenance loop asks for is pinned on a running engine
    /// (<c>MaintenanceCollectShapeTests</c>): this shape after a pass that merged, nothing after one
    /// that merged nothing. Back on the aggressive entry point, or asked after every pass, every fact
    /// about the gate itself would stay green. Internal for that class's fact that the request yields
    /// to a recent aggressive collection.</para>
    /// </summary>
    internal static void ReleaseMaintenanceMemory() =>
        AggressiveGcGate.TryCollectInBackground(TimeSpan.FromMinutes(2));

    // ── ISegmentProvider ──────────────────────────────────────────────────────

    /// <summary>
    /// Newest MaxTs first. Off the catalog's cached sorted snapshot (see
    /// <see cref="SegmentCatalog"/>): the walk + LINQ sort + list per call used to be
    /// paid by every query and every live-tail poll for an answer that changes only
    /// when a segment is added or removed.
    /// </summary>
    public IReadOnlyList<SegmentInfo> GetSegments(DateTimeOffset? from, DateTimeOffset? to)
        => _segments.GetOverlapping(from?.UtcTicks ?? long.MinValue, to?.UtcTicks ?? long.MaxValue);

    /// <summary>
    /// Total native bytes held by the hot tier right now: the live segment plus
    /// any frozen segments still being drained to cold storage during a flush
    /// overlap. This is process RSS that lives outside the GC heap.
    /// </summary>
    public long HotTierAllocatedBytes
    {
        get
        {
            lock (_frozenLock)
            {
                long total = _write.Hot.AllocatedBytes;
                for (int i = 0; i < _frozenHot.Count; i++)
                    total += _frozenHot[i].Tier.AllocatedBytes;
                return total;
            }
        }
    }

    public IHotTierReader OpenHotTierReader()
    {
        var (current, frozen, covered) = SnapshotTiers();
        return new HotTierReaderSnapshot(current, frozen, covered, TemplatePool, this);
    }

    /// <summary>
    /// Captures the current hot tier plus any frozen-but-not-yet-released tiers, along with the
    /// set of cold segment ids those frozen tiers still cover (to avoid double counting during a
    /// flush overlap). Increments the active-reader count so a concurrent flush cannot free a
    /// captured tier's native memory while it is being scanned — callers <b>must</b> pair this
    /// with exactly one <see cref="OnReaderDisposed"/> when finished.
    /// </summary>
    private (HotTierSegment Current, HotTierSegment[] Frozen, IReadOnlySet<SegmentKey> Covered) SnapshotTiers()
    {
        HotTierSegment    current;
        HotTierSegment[]  frozen;
        IReadOnlySet<SegmentKey> covered;
        lock (_frozenLock)
        {
            // After shutdown collected the tiers it frees, a snapshot would capture memory that
            // is about to go — and its reader count would arrive after the wait that honours it.
            ObjectDisposedException.ThrowIf(_snapshotsClosed, this);

            current = _write.Hot;
            if (_frozenHot.Count == 0)
            {
                // The common case — no flush in progress — covers nothing, and every poll
                // took this branch and allocated an empty set to say so.
                frozen  = Array.Empty<HotTierSegment>();
                covered = EmptyCoveredSet.Instance;
            }
            else
            {
                frozen  = new HotTierSegment[_frozenHot.Count];
                var set = new HashSet<SegmentKey>(_frozenHot.Count * LevelSegmentSlots);
                covered = set;
                for (int i = 0; i < _frozenHot.Count; i++)
                {
                    frozen[i] = _frozenHot[i].Tier;
                    // The tier flushes to one segment per level, so every id in its
                    // reserved block is covered — otherwise a query would serve the
                    // already-registered per-level segments AND the still-frozen tier.
                    ulong first = _frozenHot[i].SegId;
                    for (int s = 0; s < LevelSegmentSlots; s++)
                        set.Add(new SegmentKey(_options.NodeId, new SegmentId(first + (ulong)s)));
                }
            }
            Interlocked.Increment(ref _activeReaders);
        }
        _afterReaderSnapshotForTest?.Invoke();
        return (current, frozen, covered);
    }

    /// <summary>
    /// Test seam: called by <see cref="SnapshotTiers"/> once a reader holds its snapshot and before
    /// it reads anything — the instant a read has begun on a store that can still close under it.
    /// Null in production.
    /// </summary>
    internal Action? _afterReaderSnapshotForTest;

    /// <summary>
    /// Near-zero-allocation log-volume aggregation: buckets <c>(bucket, service, level)</c> event
    /// counts by scanning event <b>headers</b> across the hot tier and cold-tier segments in
    /// <c>[fromUtc, toUtc]</c>, never materialising a <see cref="LogEvent"/>. Backs
    /// <c>GET /api/events/counts</c>. Bucketing parameters are supplied by the caller so the axis
    /// matches the endpoint's column-cap logic.
    ///
    /// <para>A cold segment that throws while being read is skipped rather than failing the
    /// whole aggregate, and counted in <see cref="LogVolumeCounts.SkippedSegments"/> when the
    /// catalog still serves it: when that is non-zero every total is a floor, and a caller that
    /// reports a count as a fact must say so. A segment that left the catalog while the scan ran
    /// is a race, not damage, and is never counted there. A retention delete is not counted at
    /// all, because its events are gone; a merge's source is counted in
    /// <see cref="LogVolumeCounts.MergedAwaySegments"/>, because its events are in an output this
    /// scan's snapshot does not list. See <see cref="OnHeaderSegmentUnreadable"/>.</para>
    /// </summary>
    /// <param name="totalsOnly">
    /// Opt-in shortcut for a caller that wants ONE number (the alert evaluator, which runs this
    /// every 15 s per rule over a window that can span hundreds of segments). A cold segment is
    /// immutable and its catalog <c>EventCount</c> is exact, so a segment lying entirely inside
    /// the window contributes that count with no mmap and no LZ4 decode at all — for a 24 h
    /// window only the two boundary segments and the hot tier are still read. In exchange
    /// <see cref="LogVolumeCounts.Services"/> and <see cref="LogVolumeCounts.Levels"/> stop
    /// summing to <see cref="LogVolumeCounts.Total"/>, which is why it is off by default and
    /// ignored whenever a <paramref name="serviceFilter"/> is set — the catalog cannot say how
    /// many of a segment's events belong to one service, so the shortcut would over-count.
    /// </param>
    public async ValueTask<LogVolumeCounts> AggregateLogVolumeAsync(
        DateTimeOffset fromUtc, DateTimeOffset toUtc,
        long minBucket, int bucketSeconds, int nBuckets,
        string? serviceFilter, CancellationToken ct = default, bool totalsOnly = false)
    {
        long fromTicks = fromUtc.UtcTicks;
        long toTicks   = toUtc.UtcTicks;

        // Taken BEFORE the segment snapshot below, so a merge that removes a segment the snapshot
        // lists has recorded it above this mark; MayHaveBeenMergedAway relies on that when the
        // record has had to evict.
        long mergedAwayMark = Interlocked.Read(ref _mergedAwayMark);

        var agg = new LogVolumeAggregator(
            fromTicks, toTicks, minBucket, bucketSeconds, nBuckets, serviceFilter, TemplatePool);

        // Hold a reader snapshot for the whole scan so frozen tiers stay mapped.
        var (current, frozen, covered) = SnapshotTiers();
        try
        {
            // Hot tier: direct header walk (frozen tiers hold the older events, current the newest).
            for (int i = 0; i < frozen.Length; i++)
                frozen[i].AggregateInto(agg, fromTicks, toTicks);
            current.AggregateInto(agg, fromTicks, toTicks);

            // Cold tier: segments overlapping the window, minus those still covered by frozen hot
            // tiers. CPU-bound (mmap reads + LZ4 decode), so it runs on the thread pool and IN
            // PARALLEL across segments — serially, a wide dashboard window over hundreds of
            // segments was the whole latency of /api/events/counts. Each worker feeds its OWN
            // aggregator (the per-event path stays lock-free) and folds it into the shared one
            // once, at worker exit. Bounded below the prefilter's parallelism: this backs a
            // 10-second dashboard poll and must not saturate the box.
            var segInfos = GetSegments(fromUtc, toUtc);
            if (segInfos.Count > 0)
            {
                string? svcFilter = serviceFilter;
                // Whole-segment counting is only sound when nothing per-service or per-level is
                // read back out — see the totalsOnly parameter. With a service filter the
                // catalog cannot answer at all, so the shortcut turns itself off.
                bool wholeSegments = totalsOnly && svcFilter is null;
                // A segment wholly inside the window is answered from its counts summary when the
                // grid's buckets are whole 15-minute slots — every Statistics preset's are: first
                // from counts.db, at the coarsest resolution the grid allows, in one pass before
                // the workers start; then, for a segment the store has no row for, from its file's
                // own section; and one that has neither is scanned once and its summary stored.
                // Other grids (the aggregate road's one-second axis, an alert's own window) never
                // read a summary, so they never pay for building one.
                bool summaryGrid = _countSummaries && SegmentCountsSummary.Answers(bucketSeconds);
                // A summary is BUILT only for a store that can keep it. Without one — none opened,
                // or one whose last write failed — a file's section is still added straight from
                // its bytes, and a segment without one is scanned plainly: building and dropping
                // a summary per segment per request is work nothing keeps.
                bool canStore = summaryGrid && _countsStore is { Writable: true };
                SegmentCountsStore.Lookup[]? stored = null;
                if (summaryGrid && !wholeSegments && _countsStore is { } store)
                {
                    int resolution = SegmentCountsSummary.ResolutionFor(bucketSeconds);
                    stored = new SegmentCountsStore.Lookup[segInfos.Count];
                    for (int i = 0; i < segInfos.Count; i++)
                    {
                        var info = segInfos[i];
                        if (covered.Contains(SegmentKey.Of(info))) continue;
                        if (info.MinTimestampTicks < fromTicks || info.MaxTimestampTicks > toTicks) continue;
                        ct.ThrowIfCancellationRequested();
                        stored[i] = store.TryAddTo(info, resolution, agg, bucketSeconds);
                    }
                }
                // The snapshot's keys as a set, built only if a worker meets a merged-away source
                // (see SnapshotLists). Declared beside the other captured locals so it shares
                // their closure rather than adding one.
                HashSet<SegmentKey>? snapshotKeys = null;
                await Task.Run(() =>
                {
                    int degree = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
                    Parallel.For(
                        0, segInfos.Count,
                        new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = ct },
                        localInit: () => new LogVolumeAggregator(
                            fromTicks, toTicks, minBucket, bucketSeconds, nBuckets, svcFilter, TemplatePool),
                        body: (index, _, local) =>
                        {
                            var found = stored?[index] ?? SegmentCountsStore.Lookup.Missing;
                            if (found == SegmentCountsStore.Lookup.Added) return local;
                            var info = segInfos[index];
                            if (covered.Contains(SegmentKey.Of(info))) return local;
                            if (info.MaxTimestampTicks < fromTicks || info.MinTimestampTicks > toTicks) return local;
                            bool inside = info.MinTimestampTicks >= fromTicks && info.MaxTimestampTicks <= toTicks;

                            // Entirely inside the window: every event in it is in the answer, and
                            // the catalog already knows how many there are. No mmap, no block
                            // index read, no LZ4 decode — the whole cost of this segment is one
                            // comparison. Boundary segments still have to be decoded, because
                            // only the headers say which of their events fall in the window.
                            if (wholeSegments && inside)
                            {
                                local.AddWholeSegment(info.EventCount);
                                return local;
                            }

                            // Entirely inside, with no row in the store: the file's own section,
                            // three small reads, and the row written for next time.
                            bool summarise = inside && summaryGrid && found != SegmentCountsStore.Lookup.Unsummarisable;
                            if (summarise && TryCountFromFileSection(info, local, bucketSeconds, canStore))
                                return local;

                            try
                            {
                                _beforeHeaderSegmentOpen?.Invoke(info);
                                using var reader = OpenForHeaderScan(info);
                                // Here an inside segment on a slot grid has no summary anywhere: one
                                // written before summaries existed. Its scan yields one, stored.
                                if (summarise && canStore)
                                    AggregateAndSummarise(reader, info, local, fromTicks, toTicks);
                                else
                                    reader.AggregateHeaders(local, fromTicks, toTicks);
                            }
                            catch (Exception ex)
                            {
                                // Never lose the whole aggregate over one bad/racing segment file —
                                // but never HIDE a bad one either. Whatever the segment yielded
                                // before the throw stays in; it is real data.
                                OnHeaderSegmentUnreadable(ex, info, local, mergedAwayMark, segInfos, ref snapshotKeys);
                            }
                            return local;
                        },
                        localFinally: local => { lock (agg) agg.MergeFrom(local); });
                }, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            OnReaderDisposed();
        }

        return agg.Build();
    }

    // ── Counts summaries (see SegmentCountsSummary and SegmentCountsStore) ─────────

    /// <summary>
    /// <c>counts.db</c>: every segment's counts at three resolutions, on disk. Null when it cannot be
    /// opened; every segment is then counted from its file's section or by a scan, as before it.
    /// </summary>
    private readonly SegmentCountsStore? _countsStore;

    /// <summary>
    /// Test seam: false turns the summary road off entirely — no summary is read, built or stored
    /// — so a test can hold the header scan's answer against the summary's on the same data.
    /// </summary>
    internal bool _countSummaries = true;

    /// <summary>Test seam: false makes the flush and the merge write segments without a counts section, as before it existed.</summary>
    internal bool _segmentsCarryCounts = true;

    internal SegmentCountsStore? CountsStoreForTest => _countsStore;

    /// <summary>Test seam: called for each segment a backfill pass is about to summarise.</summary>
    internal Action<SegmentInfo>? _beforeBackfillSegment;

    /// <summary>Test seam: backfill passes begun in this process.</summary>
    internal int BackfillPassesForTest => Volatile.Read(ref _backfillPasses);
    private int _backfillPasses;

    /// <summary>Test seam: summaries built by scans of a counting request so far.</summary>
    internal int SummaryBuildsForTest => Volatile.Read(ref _summaryBuilds);
    private int _summaryBuilds;

    /// <summary>What the last backfill pass found: segments in the catalog, and how many have a row in <c>counts.db</c>.</summary>
    public CountsSummaryProgress CountsSummaries => Volatile.Read(ref _countsProgress) ?? CountsSummaryProgress.NotYet;
    private CountsSummaryProgress? _countsProgress;

    /// <summary>
    /// Adds a segment that lies wholly inside the window, and has no row in the store, from its
    /// file's own 15-minute section; with <paramref name="store"/> it builds the summary and stores
    /// the row for next time, without it it adds straight from the section's bytes and builds
    /// nothing. False when the file carries none (written before summaries, or its writer gave up)
    /// or could not be read: the caller then scans it, and the scan's handling of a missing or
    /// damaged file is the one that decides what that means.
    /// </summary>
    private bool TryCountFromFileSection(SegmentInfo info, LogVolumeAggregator local, int bucketSeconds, bool store)
    {
        if (!store)
        {
            try { return SegmentCountsSummary.TryAddFromFile(info.FilePath, info, local, bucketSeconds); }
            catch (Exception) { return false; }
        }

        SegmentCountsSummary? summary;
        try { summary = SegmentCountsSummary.Read(info.FilePath, info); }
        catch (Exception) { return false; }
        if (summary is null) return false;
        summary.AddTo(local, bucketSeconds);
        TryStore(info, summary);
        return true;
    }

    /// <summary>
    /// Scans a segment that lies wholly inside the window and has no summary anywhere — one written
    /// before summaries existed — and stores the summary the scan yields, so no later window, and no
    /// later process, decodes it again. A scan that throws keeps what it added (see the caller) and
    /// stores nothing; one whose count or bounds disagree with the catalog's stores that the segment
    /// has no summary, so it is not built again.
    /// </summary>
    private void AggregateAndSummarise(SegmentReader reader, SegmentInfo info, LogVolumeAggregator local,
                                       long fromTicks, long toTicks)
    {
        Interlocked.Increment(ref _summaryBuilds);
        var counts = new SegmentCountsBuilder();
        reader.AggregateAndSummariseHeaders(local, counts, fromTicks, toTicks);
        TryStore(info, counts);
    }

    /// <summary>
    /// Stores a summary, or a builder's, outside the scan's own failure handling: every event was
    /// added already, so a failure here — only an allocation can fail before the store's own catch —
    /// costs the row, never the segment's place in the answer.
    /// </summary>
    private void TryStore(SegmentInfo info, SegmentCountsBuilder counts)
    {
        try { _countsStore?.TryUpsert(info, counts.Build(info.EventCount, info.MinTimestampTicks, info.MaxTimestampTicks)); }
        catch (Exception) { /* the row is lost; the count is not */ }
    }

    private void TryStore(SegmentInfo info, SegmentCountsSummary summary)
    {
        try { _countsStore?.TryUpsert(info, summary); }
        catch (Exception) { /* the row is lost; the count is not */ }
    }

    /// <summary>
    /// One pass of the counts backfill: every cold segment the catalog serves gets its row in
    /// <c>counts.db</c> — from its file's section if it carries one, else from one header scan —
    /// newest first, since recent windows are the ones looked at; then the rows of segments that
    /// have left the catalog are cleared. A segment with a matching row costs nothing, so a pass
    /// over a store that is up to date is one read of the fingerprints and a comparison.
    ///
    /// <para>It runs at <paramref name="dutyCycle"/> of one thread: after each segment it rests for
    /// the time that segment took, scaled, so a 512 MB two-core host keeps serving while a month of
    /// older segments is summarised. Progress is the store itself: a pass stopped half way (a
    /// shutdown, a deploy) resumes where it stopped.</para>
    ///
    /// <para>Two things stop it short. A store it cannot read or write gives it nothing to do but
    /// decode for nothing, so the pass ends there and the next one tries again. And the sweep, which
    /// deletes the row of every key the catalog does not hold, runs only over a catalog that has
    /// finished loading with nothing left unread: during the boot scan the catalog is a partial
    /// view, and every row it has not reached yet would look stale (review of #158, M1).</para>
    /// </summary>
    internal async Task<CountsBackfillResult> BackfillCountsOnceAsync(CancellationToken ct, double dutyCycle = 0.25)
    {
        Interlocked.Increment(ref _backfillPasses);
        var store = _countsStore;
        if (store is null) return default;

        // Read BEFORE the snapshot: a catalog that has finished loading by now is whole for the
        // snapshot taken after it.
        bool catalogWhole = _catalogLoad.IsCompletedSuccessfully && Volatile.Read(ref _catalogScanShort) == 0;
        var segments = new List<SegmentInfo>(_segments.Values);
        segments.Sort(static (a, b) => b.MaxTimestampTicks.CompareTo(a.MaxTimestampTicks));
        if (!store.TryReadFingerprints(out var rows))
            return new CountsBackfillResult(segments.Count, 0, 0, 0, 0, 0, 0, StoppedOnStoreFailure: true);

        int already = 0, fromFiles = 0, scanned = 0, none = 0, failed = 0;
        foreach (var info in segments)
        {
            ct.ThrowIfCancellationRequested();
            if (rows.TryGetValue(SegmentKey.Of(info), out var fp) && fp.Matches(info)) { already++; continue; }
            _beforeBackfillSegment?.Invoke(info);

            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            SegmentCountsSummary? summary = null;
            bool read = false;
            try { summary = SegmentCountsSummary.Read(info.FilePath, info); read = summary is not null; }
            catch (Exception) { /* not readable this way: the scan below says whether it is readable at all */ }

            if (!read)
            {
                try
                {
                    using var reader = SegmentReader.Open(info.FilePath);
                    var counts = new SegmentCountsBuilder();
                    reader.SummariseHeaders(counts);
                    summary = counts.Build(info.EventCount, info.MinTimestampTicks, info.MaxTimestampTicks);
                }
                catch (Exception)
                {
                    // Gone (merged or deleted since the snapshot) or unreadable: the catalog's and the
                    // scan's business, not the backfill's. A later pass looks again.
                    failed++;
                    continue;
                }
            }

            // A store that will not take this row will not take the next: stop decoding for nothing.
            if (!store.TryUpsert(info, summary))
                return new CountsBackfillResult(segments.Count, already, fromFiles, scanned, none, failed + 1, 0, StoppedOnStoreFailure: true);
            if (summary is null) none++;
            else if (read) fromFiles++;
            else scanned++;

            if (dutyCycle is > 0 and < 1)
            {
                double spentMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                await Task.Delay(TimeSpan.FromMilliseconds(spentMs * (1 / dutyCycle - 1)), ct).ConfigureAwait(false);
            }
        }

        int swept = 0;
        if (catalogWhole)
        {
            swept = store.DeleteStale(rows, key => _segments.TryGetValue(key, out var current) ? current : null);
            int summarised = already + fromFiles + scanned + none;
            Volatile.Write(ref _countsProgress, new CountsSummaryProgress(segments.Count, summarised, DateTimeOffset.UtcNow));
        }
        return new CountsBackfillResult(segments.Count, already, fromFiles, scanned, none, failed, swept);
    }

    /// <summary>
    /// Opens a cold segment for the header scan, waiting out an import that has published the
    /// entry but not yet landed its file.
    ///
    /// <para><see cref="ImportSegment(string, string)"/> publishes the catalog entry BEFORE its
    /// <c>File.Move</c> (see the comment there for why that order), and holds <c>_importLock</c>
    /// across both. A scan whose snapshot caught the entry in that window finds no file. Waiting
    /// for the lock waits the rename out, and one more open then reads the segment that was
    /// always going to be there. If that open fails too, the caller decides what it means: the
    /// import may have withdrawn its entry, or a delete (which takes the same lock) may have
    /// removed it in the meantime.</para>
    ///
    /// <para>Only a missing file waits. A torn file is not something an import can be in the
    /// middle of fixing, and every other caller that removes a file removes its entry first.</para>
    /// </summary>
    private SegmentReader OpenForHeaderScan(SegmentInfo info)
    {
        try { return SegmentReader.Open(info.FilePath); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            lock (_importLock) { }   // wait out an import between its publish and its move
            return SegmentReader.Open(info.FilePath);
        }
    }

    /// <summary>
    /// Sorts a failed header read into a race or a real unreadable segment, and the race into
    /// the two kinds that mean opposite things for the count.
    ///
    /// <para><b>A race</b>: the catalog no longer holds this segment under its key and path. The
    /// scan works from a snapshot, and a merge swaps its output in for its sources and then
    /// deletes them, and retention deletes expired ones, while a poll is still walking that
    /// snapshot. Nothing is damaged, so neither kind is a skip and neither warns: counting every
    /// race as a skip made every merge that overlapped a histogram poll warn about a corruption
    /// that did not exist, and the once-per-key warning could not help, since each merge removes
    /// new keys.</para>
    ///
    /// <para>But the kinds differ in where the events went. <b>Retention</b> removed them from the
    /// store: leaving them out is the right answer, so the race is only logged at Debug.
    /// <b>A merge</b> moved them into its output. When this snapshot does not list that output
    /// the total is low; it is counted in <see cref="LogVolumeCounts.MergedAwaySegments"/> for a
    /// caller that presents the total as a fact to call it a floor. Silencing that case too made
    /// <c>select count(*)</c> over a wide window report a low number as complete whenever a merge
    /// landed under it. Were the snapshot to list the output as well, the scan would read the
    /// events there, and the race would be as silent as retention's; the merge's single-step swap
    /// (<see cref="CommitMerge"/>) means a snapshot never lists both.</para>
    ///
    /// <para>Told apart, rather than answered by scanning the window again with a fresh snapshot.
    /// A rescan doubles the decode cost of exactly the wide windows a merge is most likely to land
    /// under. It can race too — while a backlog lasts the maintenance loop merges again every
    /// 15 s — so it would still need this verdict. And the next poll, or a rerun, reads the merged
    /// output anyway.</para>
    ///
    /// <para><b>Unreadable</b>: the catalog still serves it — checked again once its place under
    /// the warning cap is taken, since a delete can land in between. The skip is counted, so a
    /// caller that presents the total as a fact can say it is a floor, and named once at
    /// Warning.</para>
    /// </summary>
    private void OnHeaderSegmentUnreadable(
        Exception ex, SegmentInfo info, LogVolumeAggregator local,
        long mergedAwayMark, IReadOnlyList<SegmentInfo> snapshot, ref HashSet<SegmentKey>? snapshotKeys)
    {
        var key = SegmentKey.Of(info);

        // Counted as a skip only AFTER LogUnreadableSegment has taken the segment's place under
        // the warning cap and found it still served. A delete can land between this catalog
        // check and that place; counted up front, a segment retention removed in that window was
        // a skip, and the partial reason pointed at a Warning the take-back never let be written,
        // for a count that was exact. It is the same race the check here catches, one step
        // later, so it is sorted the same way.
        if (CatalogServes(key, info) && LogUnreadableSegment(ex, info, key))
        {
            local.AddSkippedSegment();
            return;
        }

        // The catalog first and the record second, never the other way round: the merge
        // records a key before its swap takes the entry out, so an entry seen gone by a merge
        // is always already recorded. Read in the opposite order, a merge landing between the
        // two reads would be found in neither and pass for retention.
        if (MayHaveBeenMergedAway(key, mergedAwayMark, snapshot, ref snapshotKeys))
        {
            local.AddMergedAwaySegment();
            _logger.LogDebug(ex,
                "Header aggregation skipped segment {NodeId}-{Id}: a merge rewrote it while the scan ran, so counts over its window are a floor",
                info.NodeId, info.Id);
        }
        else
            _logger.LogDebug(ex,
                "Header aggregation skipped segment {NodeId}-{Id}: it left the catalog while the scan ran (retention, delete, or a merge whose output the scan reads)",
                info.NodeId, info.Id);
    }

    /// <summary>Whether the catalog still holds this segment under its key AND at its path.</summary>
    private bool CatalogServes(SegmentKey key, SegmentInfo info) =>
        _segments.TryGetValue(key, out var current)
        && string.Equals(current.FilePath, info.FilePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Records that a merge is about to take <paramref name="key"/> out of the catalog, whose
    /// events its output <paramref name="output"/> holds. Called for every source of a batch
    /// before the swap (<see cref="CommitMerge"/>) takes any of them out, so each record is in
    /// place before its entry goes (see <see cref="_mergedAwaySegments"/>). Does not move the mark
    /// scans read: <see cref="PublishMergedAwayMark"/> does, once the swap is done.
    /// </summary>
    private void RecordMergedAwaySegment(SegmentKey key, SegmentKey output)
    {
        lock (_mergedAwayGate)
        {
            var  ring = _mergedAwayRing ??= new SegmentKey[Math.Max(1, MergedAwaySegmentCap)];
            long n    = _mergedAwayRecorded + 1;
            int  slot = (int)((n - 1) % ring.Length);

            if (n > ring.Length)
            {
                // The slot holds the oldest record kept. Its key leaves the lookup only if no
                // later record names it again, and the eviction point moves either way: what a
                // scan needs to know is how far eviction has reached, not whether this key
                // survived it.
                long evicted = n - ring.Length;
                var  old     = ring[slot];
                if (_mergedAwaySegments.TryGetValue(old, out var at) && at.Number == evicted)
                    _mergedAwaySegments.Remove(old);
                _mergedAwayEvictedThrough = evicted;
            }

            ring[slot] = key;
            _mergedAwaySegments[key] = new MergedAwayRecord(n, output);
            _mergedAwayRecorded = n;
        }
    }

    /// <summary>
    /// Moves the mark scans read (<see cref="_mergedAwayMark"/>) up to every record made so far.
    /// Called by <see cref="CommitMerge"/> right after the swap, when the sources those records
    /// name have left the catalog — never before, see <see cref="MayHaveBeenMergedAway"/>.
    /// </summary>
    private void PublishMergedAwayMark()
    {
        long recorded;
        lock (_mergedAwayGate) recorded = _mergedAwayRecorded;
        Interlocked.Exchange(ref _mergedAwayMark, recorded);   // the scan reads it without the gate
    }

    /// <summary>
    /// Whether a segment that left the catalog during the scan whose mark is
    /// <paramref name="mark"/> and whose snapshot is <paramref name="snapshot"/> may have been a
    /// merge's source whose events that scan does not read — rather than a retention delete, or
    /// a merge whose output the snapshot lists.
    ///
    /// <para>True when the record names it and the snapshot does not list the output it names.
    /// A listed output was published before the snapshot was taken, so the scan reads the
    /// source's events there (or, if the output cannot be read either, sorts THAT failure on its
    /// own). The snapshot's keys are looked up only here, after the record has named an output,
    /// so a scan that meets no merged-away source builds nothing.</para>
    ///
    /// <para>Also true when eviction may have dropped its record,
    /// which is the conservative direction: a retention delete called a merge makes one count a
    /// floor that was exact, where a merge called retention makes a low count look exact.</para>
    ///
    /// <para>"May have" is decided by the mark, not by whether anything was ever evicted — on a
    /// server that has merged more than <see cref="MergedAwaySegmentCap"/> sources in its life
    /// something always has been, and every retention delete racing a scan would then be called
    /// a merge. Merges run one at a time (<see cref="_mergeGate"/>), and each records ALL its
    /// sources and then takes them out of the catalog in one swap; the mark scans read
    /// (<see cref="_mergedAwayMark"/>) moves past a batch's records only after that swap. The
    /// scan read its mark before its snapshot
    /// listed the key, so before the swap took the key's entry out, so before this batch's
    /// records were published: the mark is at most the previous batch's last record, and every
    /// record of this batch is above it. Eviction that has not reached the mark cannot have
    /// dropped the key's record.</para>
    ///
    /// <para>Published with the records instead, as it was while the merge recorded and deleted
    /// one source at a time, a scan could take its mark after a batch's records and its snapshot
    /// before the swap: its mark was then ABOVE the records of the sources it lists, eviction
    /// could drop one of them without reaching the mark, and the removal passed for retention —
    /// a low count presented as exact.</para>
    /// </summary>
    private bool MayHaveBeenMergedAway(
        SegmentKey key, long mark, IReadOnlyList<SegmentInfo> snapshot, ref HashSet<SegmentKey>? snapshotKeys)
    {
        SegmentKey output;
        lock (_mergedAwayGate)
        {
            // An evicted record took its output with it: no telling whether the snapshot lists
            // it, so the cautious answer stands.
            if (!_mergedAwaySegments.TryGetValue(key, out var record))
                return _mergedAwayEvictedThrough > 0 && _mergedAwayEvictedThrough >= mark;
            output = record.Output;
        }

        // Outside the gate: the first lookup a scan makes builds a set of its snapshot, and the
        // merge's cleanup must not wait on that.
        return !SnapshotLists(snapshot, output, ref snapshotKeys);
    }

    /// <summary>
    /// Whether <paramref name="snapshot"/> lists <paramref name="key"/>. The key set is built by
    /// the first call a scan makes and shared by its parallel workers: published whole by a
    /// compare-exchange and never written after, so concurrent lookups are safe. Two workers
    /// racing to build it each build one and one wins, and both answer from a complete set.
    /// A merge output's key is freshly allocated, so the key alone names it.
    /// </summary>
    private static bool SnapshotLists(IReadOnlyList<SegmentInfo> snapshot, SegmentKey key, ref HashSet<SegmentKey>? keys)
    {
        var set = Volatile.Read(ref keys);
        if (set is null)
        {
            var built = new HashSet<SegmentKey>(snapshot.Count);
            for (int i = 0; i < snapshot.Count; i++) built.Add(SegmentKey.Of(snapshot[i]));
            set = Interlocked.CompareExchange(ref keys, built, null) ?? built;
        }
        return set.Contains(key);
    }

    /// <summary>
    /// A segment the header aggregation could not read is now visible to users — the query
    /// language reports the count as partial because of it — so its cause has to be findable in
    /// the server log at a level that is kept: Warning, with the segment id and the exception.
    /// Once per segment, because the histogram polls every few seconds and every alert rule ticks
    /// every 15 s, and a torn file stays in the catalog until the next start quarantines it; a
    /// warning per poll would bury everything else. Repeats go to Debug, as before, and so does
    /// every segment past <see cref="WarnedUnreadableSegmentCap"/>.
    ///
    /// <para>Returns whether the catalog still served the segment once its place was taken: true
    /// means a real skip, logged here; false means it left the catalog after the caller's check,
    /// nothing is logged, and the caller sorts the race as it sorts one its own check caught.</para>
    /// </summary>
    private bool LogUnreadableSegment(Exception ex, SegmentInfo info, SegmentKey key)
    {
        _beforeUnreadableSegmentWarned?.Invoke(info);

        // Count first: a full set never grows and is never cleared, so past the cap each poll
        // costs a Debug line rather than a Warning per segment. The check and the add are one
        // step under a gate, or parallel workers would all see room and all add: this runs only
        // for a segment that failed to read, so the gate costs the scan nothing. A delete
        // removing a key outside it can only make room.
        bool warn;
        lock (_warnedUnreadableGate)
            warn = _warnedUnreadableSegments.Count < WarnedUnreadableSegmentCap
                && _warnedUnreadableSegments.TryAdd(key, 0);

        // Added, THEN checked against the catalog, and taken back if the segment has gone. The
        // caller's catalog check came before the add, and DeleteSegmentAsync evicts the key
        // without the gate: a delete landing between the two evicted a key not yet added, and
        // the add then left a key nothing would ever remove, holding one of the capped places
        // for a segment that no longer exists. In this order a delete either evicts after the
        // add or removed the entry before this check, which sees it gone.
        //
        // Rather than the delete evicting under the gate and the check moving inside it: that
        // closes the same window, but only by adding a lock to DeleteSegmentAsync's nest for a
        // log line, and the ordering here needs no lock at all. The gate stays a leaf.
        //
        // Checked whether or not a place was taken: a segment gone by now is gone for the count
        // too, cap or no cap, and giving the place back is only the half of it that needs one.
        if (!CatalogServes(key, info))
        {
            if (warn) _warnedUnreadableSegments.TryRemove(key, out _);
            return false;
        }

        if (warn)
            _logger.LogWarning(ex,
                "Header aggregation could not read segment {NodeId}-{Id} ({File}); counts over its window are partial",
                info.NodeId, info.Id, info.FilePath);
        else
            _logger.LogDebug(ex, "Header aggregation skipped segment {Id}", info.Id);
        return true;
    }

    private void OnReaderDisposed()
    {
        if (Interlocked.Decrement(ref _activeReaders) == 0)
        {
            DrainRetired();
            Volatile.Read(ref _readersDrained)?.TrySetResult();
        }
    }

    /// <summary>
    /// Non-owning read-only view of the current hot tier plus any tiers that
    /// have been frozen but not yet released. Resolves message templates via
    /// the engine's <see cref="StringInternPool"/>.
    /// <see cref="Dispose"/> is intentionally a no-op — tiers are owned by
    /// <see cref="StorageEngine"/> and must outlive individual query operations.
    /// </summary>
    private sealed class HotTierReaderSnapshot(
        HotTierSegment   current,
        HotTierSegment[] frozen,
        IReadOnlySet<SegmentKey> covered,
        StringInternPool pool,
        StorageEngine    owner) : IHotTierReader
    {
        private int _disposed;

        public IEnumerable<LogEvent> ReadAll()
        {
            // Older events (already-frozen tiers) first, then current.
            for (int i = 0; i < frozen.Length; i++)
                foreach (var ev in frozen[i].ReadAll(pool))
                    yield return ev;
            foreach (var ev in current.ReadAll(pool))
                yield return ev;
        }

        /// <summary>
        /// Header-level filtered + sorted scan (see <see cref="HotTierScan"/>): only the
        /// events actually yielded are materialised, instead of the whole tier per query.
        /// </summary>
        public IEnumerable<LogEvent> ReadSorted(
            long fromTicks, long toTicks,
            long? afterTsTicks, ulong? afterIdRaw, bool forward,
            IReadOnlySet<Ameto.Core.LogLevel>? levels)
            => HotTierScan.ReadSorted(current, frozen, pool, fromTicks, toTicks, afterTsTicks, afterIdRaw, forward, levels);

        /// <summary>Same scan, with the filter's header-level part applied before materialisation.</summary>
        public IEnumerable<LogEvent> ReadSorted(
            long fromTicks, long toTicks,
            long? afterTsTicks, ulong? afterIdRaw, bool forward,
            IReadOnlySet<Ameto.Core.LogLevel>? levels,
            IHotHeaderPredicate? headerPredicate)
            => HotTierScan.ReadSorted(current, frozen, pool, fromTicks, toTicks, afterTsTicks, afterIdRaw, forward, levels, headerPredicate);

        public IReadOnlySet<SegmentKey> CoveredSegmentKeys => covered;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.OnReaderDisposed();
        }
    }

    // ── Write path (called by ingestion) ──────────────────────────────────────

    // TryWrite, WriteBatchAsync and the spill live in StorageEngine.Ingest.cs and StorageEngine.Spill.cs.

    // ── ISegmentManager ───────────────────────────────────────────────────────

    /// <summary>
    /// Flushes the live hot tier inline. Not registered in <see cref="_inFlightFlushes"/>, and
    /// does not need to be: its heavy phase is counted in <see cref="_heavyPhases"/> like every
    /// other, so shutdown waits for it. After shutdown has begun it does nothing.
    /// </summary>
    public async Task FlushHotTierAsync(CancellationToken ct = default) =>
        await TryFlushAsync(ct);

    /// <summary>
    /// Deletes the segment under <paramref name="key"/>, whichever node produced it.
    ///
    /// <para>By the pair, and with no id-only overload beside it: an id names a segment only
    /// within one node, so a delete taking one alone would unlink whichever of the overlapping
    /// series happened to hold it. Every caller here already has a <see cref="SegmentInfo"/> and
    /// passes <c>SegmentKey.Of(info)</c>.</para>
    /// </summary>
    public Task DeleteSegmentAsync(SegmentKey key, CancellationToken ct = default)
    {
        // Under _importLock, because an import PUBLISHES its entry before its File.Move lands
        // the file -- the reverse order was the earlier bug, the rename being the irreversible
        // half. A delete landing inside that window removed the fresh entry and failed to
        // delete a file that was not there yet; the import's move then produced a file no
        // entry names -- served by nobody, expired by nothing, compacted by no merge. Retention
        // is the caller that can land there (an imported segment may already be past its TTL).
        // A merge's commit takes the same two locks for its sources (see CommitMerge).
        //
        // And under _scanDeleteGate, the one lock the boot catalog scan registers under (that must
        // never wait for _importLock -- see LoadSegmentCatalog). Removing the entry, recording the
        // path for a running scan, unlinking the file and parking a failed unlink are then one step
        // to the scan: it cannot register this path after the entry has gone but before the record
        // or the park that tells it to leave the path alone.
        lock (_importLock)
        lock (_scanDeleteGate)
        {
            if (_segments.TryRemove(key, out var info))
            {
                ForgetRemovedSegment(key, info.FilePath);

                _afterSegmentEntryRemoved?.Invoke();

                // The merge bookkeeping (_mergeDeferStrikes, _mergeSkip) is deliberately NOT
                // touched here. Both are plain collections owned lock-free by the maintenance
                // thread, and this method also runs on retention's threads — a background
                // service and an HTTP endpoint — where a Remove would be a concurrent mutation
                // that _importLock does not cover: the merge takes it only for its commit and its
                // unlinks, and touches the bookkeeping outside it. Keys the delete orphans are
                // pruned at the top of the next merge pass, on the owner.
                UnlinkRemovedSegment(key, info.FilePath);
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// What taking an entry out of the catalog owes everything else that tracks it, for
    /// <see cref="DeleteSegmentAsync"/> and a merge's commit (<see cref="CommitMerge"/>). The
    /// caller holds <c>_importLock</c> and <see cref="_scanDeleteGate"/>, has just removed the
    /// entry, and before it lets go of either lock either unlinks the file
    /// (<see cref="UnlinkRemovedSegment"/>, the delete) or parks it (the merge).
    /// </summary>
    private void ForgetRemovedSegment(SegmentKey key, string path)
    {
        // Whatever the unlink does -- succeeds, parks, or fails outright -- a running catalog
        // scan must not register this path again. Null, and so free, once no scan runs (see
        // _deletedDuringCatalogScan).
        _deletedDuringCatalogScan?.Add(path);

        // Its place under the header aggregation's warning cap goes with it: the set bounds
        // unreadable segments still SERVED, not every one this process has met.
        _warnedUnreadableSegments.TryRemove(key, out _);
    }

    /// <summary>
    /// Unlinks the file of an entry the caller has taken out of the catalog and passed through
    /// <see cref="ForgetRemovedSegment"/>, parking a failure a retry may fix. The caller holds
    /// <c>_importLock</c> and <see cref="_scanDeleteGate"/>, the same hold it removed the entry
    /// under: a catalog scan starting between the two would find the file neither gone, parked
    /// nor recorded for it, and register it again.
    /// </summary>
    private void UnlinkRemovedSegment(SegmentKey key, string path)
    {
        try { _deleteSegmentFile(path); }
        catch (Exception ex) when (IsAlreadyGone(ex))
        {
            // Gone is what the delete wanted. File.Delete is already silent about a missing
            // file; this only guards against a runtime that is not. A missing DIRECTORY is not
            // "gone": it is an unreachable one, and parks below.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Windows: a query still maps the file (a prefilter reader lives for the whole
            // query). The entry stays removed, so no NEW query picks the segment, and the
            // unlink is retried once the reader is gone. The same exceptions also mean a
            // read-only volume or a denied ACL, which no retry fixes; the pending set is capped
            // for that. See ParkSegmentDelete.
            ParkSegmentDelete(key, path, ex);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete segment {Key}", key); }
    }

    // ── Deferred segment-file deletes ─────────────────────────────────────────

    /// <summary>
    /// Segment files whose catalog entry is gone but whose <c>File.Delete</c> failed, by path,
    /// with the key the entry had. On Windows a file cannot be unlinked while any reader maps
    /// it, and a query holds its readers for its whole duration, so a retention or merge delete
    /// racing a query used to log a warning and leave the file behind for good. No entry named
    /// it any more, so nothing expired or deleted it, and after a restart the catalog scan
    /// loaded the expired segment back and served it until the next retention pass.
    ///
    /// <para>A path is in here from the failed delete until an attempt deletes it, finds it
    /// already gone, or finds the catalog naming it again. ONE background loop
    /// (<see cref="RunSegmentDeleteRetryLoopAsync"/>) serves every path for
    /// <see cref="SegmentDeleteRetryWindow"/> after it was parked; what outlasts that is retried
    /// by <see cref="RetryPendingSegmentDeletes"/> from every maintenance and retention pass. It
    /// used to be one task per path, each with its own 120 s of backoff.</para>
    ///
    /// <para>Bounded by <see cref="PendingSegmentDeleteCap"/>. The exceptions an open reader
    /// causes are also what a read-only volume or a denied ACL throws, and nothing about the
    /// failure tells them apart. Unbounded, such a volume parked every expired segment for the
    /// life of the process, and every maintenance and retention pass retried them all, one
    /// <c>_importLock</c> each. Past the cap a failed delete is logged and left on disk, where
    /// the next start's catalog scan and retention pass find it again.</para>
    ///
    /// <para>Added only under <c>_importLock</c> and <see cref="_scanDeleteGate"/>, and removed
    /// only under <c>_importLock</c>, so the cap check and the add are one step. A merge's commit
    /// adds its sources past the cap on purpose, as a guard for the catalog scan until their
    /// unlinks, and holds what is left to the cap once those are tried
    /// (<see cref="SettleMergedSources"/>); merge recovery does the same with a crashed merge's
    /// (<see cref="RecoverInterruptedMerges"/>).</para>
    /// </summary>
    private readonly ConcurrentDictionary<string, PendingSegmentDelete> _pendingSegmentDeletes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One parked path: the key its entry had, and when its delete failed.</summary>
    private sealed class PendingSegmentDelete(SegmentKey key, long parkedAtTimestamp)
    {
        public readonly SegmentKey Key               = key;
        public readonly long       ParkedAtTimestamp = parkedAtTimestamp;

        /// <summary>
        /// Set once the background loop has given up on this path and said so; the maintenance
        /// and retention passes still retry it. Written only by the loop, of which one runs at a
        /// time, and read by it (a stale read costs one extra attempt at most).
        /// </summary>
        public bool LeftToMaintenance;
    }

    /// <summary>
    /// Serialises the boot catalog scan's check-and-register with <see cref="DeleteSegmentAsync"/>'s
    /// remove, record, unlink and park, with a merge commit's swap, record and park
    /// (<see cref="CommitMerge"/>) and with merge recovery's removals, park and late commit
    /// (<see cref="RecoverInterruptedMerges"/>), and guards <see cref="_deletedDuringCatalogScan"/>
    /// and <see cref="_catalogScansRunning"/>. Its own lock and not <c>_importLock</c>, because an
    /// import holds that one across its publish and the scan must still be able to land inside
    /// that window (see <see cref="ImportSegment(string, string)"/>). Taken inside
    /// <c>_importLock</c> by the delete, the merge's commit and cap check, merge recovery's
    /// removals, park and late commit (the scan's own sweep's too, before its listing, holding
    /// nothing else) and the parked retry's record; alone by the scan's registrations and by the
    /// record of a file that leaves with no entry to remove (a flush's unpublished level files,
    /// merge recovery's output set aside or left waiting). Under it only the two leaves a merge's
    /// commit and merge recovery's late commit take: the catalog's build lock and
    /// <see cref="_mergedAwayGate"/> (see <c>_importLock</c> for the whole order).
    /// </summary>
    private readonly System.Threading.Lock _scanDeleteGate = new();

    /// <summary>
    /// Paths whose catalog entry <see cref="DeleteSegmentAsync"/> removed while a catalog scan was
    /// running, whatever became of the unlink, and parked paths a retry settled while one was
    /// running (see <see cref="TryCompletePendingSegmentDelete"/>); null while none runs. The scan
    /// skips a path in here, as it skips a parked one, whether it read the file or failed to.
    ///
    /// <para>A record the delete keeps, not a question put to the filesystem. The scan used to
    /// skip a path when <c>File.Exists</c> said false, and that says false for any error too: EIO
    /// or ESTALE on NFS, a bad network path during an SMB hiccup. A LIVE segment skipped on such an
    /// answer stayed out of queries, retention and merges until the next restart. Only a delete
    /// and its retry write here, so a path in here was deleted.</para>
    ///
    /// <para>Created when a scan starts and dropped when the last one ends, both under
    /// <see cref="_scanDeleteGate"/>, so it holds one boot scan's deletes and cannot grow for the
    /// life of the process.</para>
    /// </summary>
    private HashSet<string>? _deletedDuringCatalogScan;

    /// <summary>Catalog scans running: the boot scan, and any a test runs beside it. Under <see cref="_scanDeleteGate"/>.</summary>
    private int _catalogScansRunning;

    /// <summary>Paths recorded for running catalog scans (tests); 0 once none runs.</summary>
    internal int DeletedDuringCatalogScanCount
    {
        get { lock (_scanDeleteGate) return _deletedDuringCatalogScan?.Count ?? 0; }
    }

    /// <summary>
    /// Test hook: called by <see cref="DeleteSegmentAsync"/> after the entry is removed and
    /// before the file is unlinked, under both of its locks.
    /// </summary>
    internal Action? _afterSegmentEntryRemoved;

    /// <summary>
    /// Test hook: called by <see cref="LoadSegmentCatalog"/> with a file's path after it has read
    /// and closed the file and before it takes <see cref="_scanDeleteGate"/> to register it: the
    /// window in which retention can delete the segment under the scan.
    /// </summary>
    internal Action<string>? _beforeScanRegistersSegment;

    /// <summary>
    /// Test hook: called by <see cref="LoadSegmentCatalog"/> with a listed file's path just before
    /// each attempt to open the file: the window in which a delete can remove the file under the
    /// scan before the scan has read it. It runs inside the scan's open, so a throw from it is
    /// handled as that attempt's failure — classified, and retried when it says nothing about the
    /// bytes (see <see cref="ReadCatalogSegmentInfo"/>).
    /// </summary>
    internal Action<string>? _beforeScanOpensSegment;

    /// <summary>
    /// Test hook: called by <see cref="LoadSegmentCatalog"/> with a listed file's path while the scan
    /// has that file OPEN — its handle and its mapping, which on Windows keep the file from being
    /// deleted: the window a teardown that did not wait for the scan left open behind it. Like
    /// <see cref="_beforeScanOpensSegment"/> it runs inside the scan's open, so a throw from it is
    /// that attempt's failure.
    /// </summary>
    internal Action<string>? _whileScanHoldsSegmentOpen;

    /// <summary>Test seam: runs as the boot scan moves a torn segment aside; throwing from it is a move that failed (the file held by another process). Null in production.</summary>
    internal Action<string>? _beforeQuarantineMoveForTest;

    /// <summary>
    /// Test hook: called by <see cref="LoadSegmentCatalog"/> before the scan begins, inside its
    /// failure handling — a throw from it is the scan failing as a whole, the case #94's Error line
    /// is for, which a real disk produces only by failing to list the directory.
    /// </summary>
    internal Action? _beforeCatalogScanForTest;

    /// <summary>The running background retry loop, or the last one to have run.</summary>
    private Task _segmentDeleteRetryLoop = Task.CompletedTask;

    /// <summary>1 while a retry loop runs; a compare-and-swap from 0 is what starts one.</summary>
    private int _segmentDeleteRetryLoopRunning;

    /// <summary>First pause of the background delete retry; it doubles up to <see cref="SegmentDeleteRetryMaxDelay"/>.</summary>
    internal TimeSpan SegmentDeleteRetryInitialDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SegmentDeleteRetryMaxDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long after a path is parked the background loop keeps trying it before leaving it to
    /// the maintenance and retention passes: twice the query timeout, since a query holding the
    /// mapping is bounded by it (60 s when unbounded). Internal and settable so a test can make
    /// the give-up path fast.
    /// </summary>
    internal TimeSpan? SegmentDeleteRetryWindowOverride;

    private TimeSpan SegmentDeleteRetryWindow =>
        SegmentDeleteRetryWindowOverride
        ?? 2 * (_options.Query.Timeout > TimeSpan.Zero ? _options.Query.Timeout : TimeSpan.FromSeconds(60));

    /// <summary>
    /// Most paths parked at once. Reaching it takes a thousand deleted segment files held open at
    /// one moment by queries, a volume that refuses deletes, or a segments directory an operator
    /// deleted outright (on Windows every delete under it throws DirectoryNotFoundException, and
    /// parks: see <see cref="IsAlreadyGone"/>); the last two are the likelier.
    /// Past it a failed delete behaves as it did before deletes were retried: logged, and left
    /// on disk, for the next start's catalog scan and retention pass to find (a merge's source
    /// is also retried by the merge recovery sweep, from its manifest). Internal so a test can
    /// lower it.
    /// </summary>
    internal int PendingSegmentDeleteCap = 1024;

    /// <summary>1 once the cap's Warning is logged; cleared when the set drains to half the cap.</summary>
    private int _pendingSegmentDeleteCapWarned;

    /// <summary>Paths still waiting for their file to be unlinked (tests).</summary>
    internal int PendingSegmentDeleteCount => _pendingSegmentDeletes.Count;

    /// <summary>The running background retry loop, or the last one to have run (tests).</summary>
    internal Task SegmentDeleteRetryLoop => Volatile.Read(ref _segmentDeleteRetryLoop);

    /// <summary>
    /// Whether a segment-file delete that threw <paramref name="ex"/> found nothing to delete,
    /// which is success. Only <see cref="FileNotFoundException"/>, and File.Delete does not
    /// normally throw even that: the runtime swallows ERROR_FILE_NOT_FOUND and ENOENT and returns.
    /// It is kept so a runtime that does throw it is still not parked.
    ///
    /// <para>NEVER <see cref="DirectoryNotFoundException"/>. With a missing file under a directory
    /// that exists, File.Delete returns without throwing, so this exception already means a
    /// directory on the path could not be reached: a missing drive letter, or a broken junction or
    /// symlink during a volume outage (ERROR_PATH_NOT_FOUND), with the file still there behind a
    /// directory that will come back. It is parked like any other IO failure. Counted as gone,
    /// the path was dropped with no park and no log, the file leaked until restart, and the boot
    /// scan then served the expired segment again until the first retention pass.</para>
    ///
    /// <para>It used to count as gone while <c>Directory.Exists</c> said the parent was there.
    /// That probe cannot tell: when the segments directory is itself a junction or symlink whose
    /// target volume went offline, Windows reports on the link, the parent "exists", and the file
    /// leaked all the same. A segments directory an operator deleted outright now parks every
    /// delete instead, which <see cref="PendingSegmentDeleteCap"/> bounds.</para>
    /// </summary>
    private static bool IsAlreadyGone(Exception ex) => ex is FileNotFoundException;

    /// <summary>
    /// Unlinks a segment file for <see cref="DeleteSegmentAsync"/> and the parked retry: File.Delete,
    /// except in a test that swaps in a failure it cannot stage on disk, such as an unreachable
    /// directory whose link still resolves. Costs production one field read.
    /// </summary>
    internal Action<string> _deleteSegmentFile = File.Delete;

    /// <summary>
    /// Test hook: called by <see cref="TryCompletePendingSegmentDelete"/> with the parked path just
    /// before it reads the catalog for an entry naming that path, inside the same hold of
    /// <c>_importLock</c> as the unlink it then makes through <see cref="_deleteSegmentFile"/>.
    /// From the two a test asserts, on every run, that the read and the unlink are both under the
    /// lock (<see cref="ImportLockIsHeldByCurrentThread"/>); a re-import landing between them is
    /// otherwise only caught when the scheduler lets it in inside the test's wait. It runs outside
    /// the attempt's catch, so a throw from it leaves the retry. Costs production one field read
    /// per attempt, and attempts are made only for parked paths.
    /// </summary>
    internal Action<string>? _beforePendingDeleteCatalogCheck;

    /// <summary>
    /// Test hook: called by the retry loop with its token once a pause is set up, before it waits on it. A token runs its
    /// callbacks newest first, so one a test registers here runs ahead of the pause's own, and can hold it back: the
    /// road where a cancellation's callbacks never ran, the token cancelled all the same (see
    /// <see cref="DisposeCoreAsync"/>). Null in production.
    /// </summary>
    internal Action<CancellationToken>? _onSegmentDeleteRetryPausingForTest;

    /// <summary>Whether the calling thread holds <c>_importLock</c> (tests, from inside a hook).</summary>
    internal bool ImportLockIsHeldByCurrentThread => _importLock.IsHeldByCurrentThread;

    /// <summary>
    /// Parks a failed delete and makes sure the background loop runs. The caller holds
    /// <c>_importLock</c> and <see cref="_scanDeleteGate"/>. Never blocks.
    /// </summary>
    private void ParkSegmentDelete(SegmentKey key, string path, Exception ex)
    {
        // Already parked: that entry's retries cover this failure too.
        if (_pendingSegmentDeletes.ContainsKey(path)) return;

        // A merge's guard parks waiting for their unlink are not failed deletes, and do not fill
        // the set for one (see _mergeGuardParks).
        if (_pendingSegmentDeletes.Count - Volatile.Read(ref _mergeGuardParks) >= PendingSegmentDeleteCap)
        {
            LogNotRetried(path, ex);
            return;
        }

        _pendingSegmentDeletes.TryAdd(path, new PendingSegmentDelete(key, System.Diagnostics.Stopwatch.GetTimestamp()));
        _logger.LogDebug(ex, "Segment {Key} could not be deleted (still open?) — its file delete is retried in the background", key);
        EnsureSegmentDeleteRetryLoop();
    }

    /// <summary>
    /// Says that a segment file whose delete failed is left on disk unretried because the
    /// pending-delete set is full: once at Warning per episode, then per file at Information.
    /// </summary>
    private void LogNotRetried(string path, Exception? error)
    {
        if (Interlocked.Exchange(ref _pendingSegmentDeleteCapWarned, 1) == 0)
            _logger.LogWarning(
                "{Count} segment files are already waiting to be deleted, the most that are retried. A segment " +
                "file whose delete fails from now on is not retried: each is logged at Information and stays on " +
                "disk until the next start's catalog scan and retention pass find it. This many failing at once " +
                "usually means the volume refuses deletes (read-only, permissions), not that queries hold the files.",
                _pendingSegmentDeletes.Count);
        _logger.LogInformation(error,
            "Segment file {File} could not be deleted and is not retried: the pending-delete set is full", path);
    }

    /// <summary>Starts the background retry loop unless one is running or shutdown has begun.</summary>
    private void EnsureSegmentDeleteRetryLoop()
    {
        // A delete after shutdown began (a late retention call) stays parked: DisposeAsync makes
        // one last attempt, and nothing else in this process will.
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.CompareExchange(ref _segmentDeleteRetryLoopRunning, 1, 0) != 0) return;

        CancellationToken ct;
        try { ct = _cts.Token; }
        catch (ObjectDisposedException)
        {
            Volatile.Write(ref _segmentDeleteRetryLoopRunning, 0);
            return;
        }

        Volatile.Write(ref _segmentDeleteRetryLoop,
            Task.Run(() => RunSegmentDeleteRetryLoopAsync(ct), CancellationToken.None));
    }

    /// <summary>
    /// The one background retry loop. Each pass tries every path it has not yet left to
    /// maintenance, with exponential backoff between passes; a path still failing
    /// <see cref="SegmentDeleteRetryWindow"/> after it was parked is left to the maintenance and
    /// retention passes, with one Warning. The loop ends when no path is left to it, and the next
    /// park starts another. It holds <c>_importLock</c> only around each attempt.
    /// </summary>
    private async Task RunSegmentDeleteRetryLoopAsync(CancellationToken ct)
    {
        TimeSpan delay = SegmentDeleteRetryInitialDelay;
        // True once the running flag is no longer this loop's to clear: it stood down and found nothing
        // to do, or another loop took the flag in the window below. Every other way out — the
        // cancellation, and a fault nothing in the body caught — leaves the flag for the finally.
        bool handedOver = false;
        try
        {
            while (true)
            {
                try
                {
                    Task pause = Task.Delay(delay, ct);
                    _onSegmentDeleteRetryPausingForTest?.Invoke(ct);
                    await pause.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;   // shutdown: DisposeAsync makes one last attempt
                }
                catch (Exception)
                {
                    // The pause could not be set up (a stand out of memory): a blocked second instead,
                    // which allocates nothing, and the pass goes on (#137).
                    Thread.Sleep(1000);
                }
                // Told to stop while it slept, by a cancellation whose callbacks never ran: the pause then ends on its
                // own timer, not at the cancellation, and a pass now could delete after the teardown has returned. The
                // token's state is set before its callbacks, so it is read here.
                if (ct.IsCancellationRequested) return;

                bool more;
                try { more = RetrySegmentDeletesInBackground(); }
                catch (Exception ex)
                {
                    try { _logger.LogWarning(ex, "Deferred segment delete pass failed"); }
                    catch (Exception) { /* the line is lost; the loop is not */ }
                    more = true;
                }

                if (more)
                {
                    delay = delay * 2 < SegmentDeleteRetryMaxDelay ? delay * 2 : SegmentDeleteRetryMaxDelay;
                    continue;
                }

                // Nothing left to this loop. Stand down, then look once more: a path parked after the
                // pass above saw this loop still running, and so did not start another.
                Volatile.Write(ref _segmentDeleteRetryLoopRunning, 0);
                handedOver = true;    // the flag is not this loop's from here: the look below allocates, and a
                                      // throw out of it must not clear a flag another loop may have taken since
                if (!HasSegmentDeletesForBackground()
                    || Interlocked.CompareExchange(ref _segmentDeleteRetryLoopRunning, 1, 0) != 0)
                    return;           // the flag is down, or another loop's
                handedOver = false;   // taken back: this loop's again
                delay = SegmentDeleteRetryInitialDelay;
            }
        }
        finally
        {
            // A LOOP THAT ENDED ANY OTHER WAY MUST NOT KEEP THE FLAG. It used to end with the flag at 1
            // when its own warning threw or its pause failed for a reason other than cancellation, and
            // EnsureSegmentDeleteRetryLoop then never started another: parked deletes waited for the
            // next maintenance or retention pass, the disk freed later than it should (#137).
            if (!handedOver) Volatile.Write(ref _segmentDeleteRetryLoopRunning, 0);
        }
    }

    /// <summary>One background pass. True while some path is still inside its window.</summary>
    private bool RetrySegmentDeletesInBackground()
    {
        TimeSpan window   = SegmentDeleteRetryWindow;
        bool     inWindow = false;
        foreach (var (path, pending) in _pendingSegmentDeletes)
        {
            if (pending.LeftToMaintenance || TryCompletePendingSegmentDelete(path)) continue;

            TimeSpan waited = System.Diagnostics.Stopwatch.GetElapsedTime(pending.ParkedAtTimestamp);
            if (waited < window)
            {
                inWindow = true;
                continue;
            }

            pending.LeftToMaintenance = true;
            _logger.LogWarning(
                "Segment file {File} still could not be deleted {Seconds:F0}s after its catalog entry was removed — " +
                "no longer retrying in the background; every maintenance and retention pass retries it",
                path, waited.TotalSeconds);
        }
        return inWindow;
    }

    private bool HasSegmentDeletesForBackground()
    {
        foreach (var (_, pending) in _pendingSegmentDeletes)
            if (!pending.LeftToMaintenance) return true;
        return false;
    }

    /// <summary>
    /// Retries every parked segment-file delete once. Called from the maintenance loop, from
    /// retention, and at shutdown; internal so tests can drive it deterministically.
    /// </summary>
    /// <returns>How many paths are still pending afterwards.</returns>
    internal int RetryPendingSegmentDeletes()
    {
        if (_pendingSegmentDeletes.IsEmpty) return 0;   // the common case costs no enumeration
        foreach (var (path, _) in _pendingSegmentDeletes)
            TryCompletePendingSegmentDelete(path);
        return _pendingSegmentDeletes.Count;
    }

    /// <summary>
    /// One attempt at a deferred delete. True when the path is settled: deleted, already gone,
    /// failed for a reason a retry will not fix, or named by the catalog again.
    /// </summary>
    private bool TryCompletePendingSegmentDelete(string path)
    {
        if (!_pendingSegmentDeletes.TryGetValue(path, out var pending)) return true;   // settled elsewhere

        // Under _importLock, the lock DeleteSegmentAsync and ImportSegment take. An import
        // publishes its entry BEFORE its File.Move lands the file, so checking the catalog
        // outside the lock could pass, let a re-import of the same segment to the same path
        // publish and land its file, and then unlink the file that import just registered.
        // Only the check and the unlink are under it; the waits between attempts are not.
        lock (_importLock)
        {
            // Named again: a re-import of the segment to the same path, and the file is live and
            // belongs to that entry now. A stale retry must not touch it. (Not the boot catalog
            // scan: it skips a parked path, and cannot slip in ahead of the park -- see
            // LoadSegmentCatalog. Flushes and merges only ever write new names.)
            _beforePendingDeleteCatalogCheck?.Invoke(path);
            if (_segments.TryGetValue(pending.Key, out var current)
                && string.Equals(current.FilePath, path, StringComparison.OrdinalIgnoreCase))
            {
                Unpark(path);
                return true;
            }

            try { _deleteSegmentFile(path); }   // silent when the file is already gone
            catch (Exception ex) when (IsAlreadyGone(ex))
            {
                // Nothing left to delete: settled. (A missing directory is an unreachable one,
                // and stays parked below.)
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;            // still held open, or refused — try again later
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete segment file {File} — not retried", path);
            }

            // Settled, and no entry names the path. A catalog scan running now may have listed it,
            // and the park is what has kept the scan off it; the record takes over BEFORE the park
            // goes, both under the gate the scan reads them under, so the scan never sees neither.
            // A path parked before the scan began has no record of the delete's, and without this
            // one the scan registered a file it had read just before this unlink (an entry for a
            // missing file), or quarantined it at Error when its open came after the unlink.
            // Recorded for an exception no retry fixes too, as the delete records it: that file
            // stays on disk unserved until the next start.
            lock (_scanDeleteGate) _deletedDuringCatalogScan?.Add(path);
            Unpark(path);
            return true;
        }
    }

    /// <summary>Removes a settled path, re-arming the cap's Warning once the set has drained to half.</summary>
    private void Unpark(string path)
    {
        _pendingSegmentDeletes.TryRemove(path, out _);
        if (_pendingSegmentDeletes.Count <= PendingSegmentDeleteCap / 2)
            Volatile.Write(ref _pendingSegmentDeleteCapWarned, 0);
    }

    public IReadOnlyList<SegmentInfo> ListSegments() => _segments.Values.ToList();

    // ── Flush loop ────────────────────────────────────────────────────────────

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task RunFlushLoopAsync(CancellationToken ct)
    {
        var maxAge = _options.HotTier.MaxAge;
        using var timer = new PeriodicTimer(maxAge);
        // Round again whatever fails, as the WAL loop (round-5 review L-3, the same here): the line that
        // says a flush failed allocates, and so does the wait, and a throw out of either ended the loop
        // for good — no tier was flushed for its age again until a restart.
        while (true)
        {
            try
            {
                while (await NextTick(timer, "age", ct))
                {
                    try { _beforeAgeFlushForTest?.Invoke(); await TryFlushAsync(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                    catch (Exception ex)
                    {
                        // A full disk fails the SWAP itself (creating the successor 64 MB WAL).
                        // The loop must survive it: this tick is the retry mechanism for swap
                        // failures, and a faulted loop would also detonate DisposeAsync's await.
                        try { _logger.LogError(ex, "Age-based flush failed — retried next tick"); }
                        catch (Exception) { /* the line is lost; the loop is not */ }
                    }
                }
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception)
            {
                // The wait itself failed: a blocked pause, with nothing to allocate, then round again.
                Thread.Sleep((int)Math.Min(maxAge.TotalMilliseconds, 1000));
            }
        }
    }

    /// <summary>Test seam: runs before each age flush; throwing from it is a flush that failed.</summary>
    internal Action? _beforeAgeFlushForTest;

    /// <summary>A loop's wait for its timer's next tick, <see cref="_beforeLoopWaitForTest"/> first.</summary>
    private ValueTask<bool> NextTick(PeriodicTimer timer, string loop, CancellationToken ct)
    {
        _beforeLoopWaitForTest?.Invoke(loop);
        return timer.WaitForNextTickAsync(ct);
    }

    /// <summary>
    /// Test seam: runs before each wait of the WAL ("wal"), age ("age") and maintenance ("maintenance") loops, with
    /// the loop's name; throwing from it is a wait that could not be set up — the failure only a loop's outer
    /// catch-all handles (round-5 L-3; round-6 review).
    /// </summary>
    internal Action<string>? _beforeLoopWaitForTest;

    // ── Flush ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Fire-and-forget a parallel flush, tracked so shutdown can await it — the swap a write asks
    /// for: it swaps only while its reason still holds (<see cref="SwapWanted"/>), and a request
    /// that finds the swap lock held is asked again when the lock is released
    /// (<see cref="ReleaseFlushLock"/>).
    /// </summary>
    private void ScheduleFlush()
    {
        // After shutdown shut the write path there is nothing a new flush may swap.
        if (Volatile.Read(ref _writesClosed) != 0) return;

        var t = Task.Run(() => TryFlushAsync(onlyIfStillWanted: true));
        _inFlightFlushes[t] = 0;
        _ = t.ContinueWith(
            static (x, s) => ((ConcurrentDictionary<Task, byte>)s!).TryRemove(x, out _),
            _inFlightFlushes, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <param name="waitDeadline">
    /// 0 for every caller but shutdown's final flush: a busy swap lock or an exhausted slot budget
    /// means someone else is flushing, so the call drops out. The final flush instead WAITS for
    /// both until this <see cref="Environment.TickCount64"/> deadline — dropping out there left
    /// the live tier unflushed whenever a racing flush held the lock.
    /// </param>
    /// <param name="onlyIfStillWanted">
    /// True for the swap a write asked for (<see cref="ScheduleFlush"/>): it swaps only while the
    /// reason it was asked for still holds, read under the lock (<see cref="SwapWanted"/>). False —
    /// the age loop, <see cref="FlushHotTierAsync"/>, the final flush — swaps any non-empty tier.
    /// </param>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task TryFlushAsync(CancellationToken ct = default, long waitDeadline = 0, bool onlyIfStillWanted = false)
    {
        // Boxed first, owning nothing. A state machine is boxed at its first real suspension, and that
        // allocation can run out of memory like any other — with every finally of the method skipped,
        // since the compiler guards them with the state the suspension has already set. That first
        // suspension was the heavy phase's await of the flush, which always suspends: its failure was
        // caught as a failed FLUSH while the flush ran on — handed to a retry that flushed the same tier
        // beside it, and the finallys that give back the heavy-phase permit, the slot and the count
        // skipped (with one permit, every later heavy phase waited for ever). Or it was the final
        // flush's wait for the swap lock or a slot, which then stayed taken. Here nothing is owned yet.
        //
        // Its LATER suspensions throw the same way when their continuation cannot be registered (round 7):
        // the final flush's waits for the swap lock and for a slot, and the heavy phase's wait for its
        // permit. Each has a catch that gives back what this frame holds there, as the finally would — the
        // swap lock at the wait for a slot, the slot and the count at the wait for the permit. The flush
        // itself is not awaited (FlushTierByLevel): nothing of it runs on when this method ends.
        await Task.Yield();

        // ── SWAP PHASE — serialised (via _flushLock) and fast. Freezes the current
        //    hot tier, publishes it to the frozen list, installs a fresh hot tier and
        //    rotates the WAL, then releases the lock so the NEXT full tier can be
        //    swapped while this one is still being persisted by the heavy phase.
        HotTierSegment? oldHot     = null;
        WriteAheadLog?  oldWal     = null;
        string?         oldWalPath = null;
        ulong           reservedSegId = 0;

        bool finalFlush = waitDeadline != 0;
        if (!finalFlush && Volatile.Read(ref _writesClosed) != 0) return; // shutdown owns the tiers now

        // Said BEFORE trying the lock, so a holder that is releasing it sees the request and asks
        // again (ReleaseFlushLock): dropping it was safe only for a writer that re-checks, and the
        // swap that ends a spill — asked for once, by the flush that freed a slot — was lost to
        // whichever swap, merge or despill held the lock at that instant, leaving the engine
        // spilling beside an idle slot until the spill file filled or MaxAge came round.
        if (onlyIfStillWanted) Volatile.Write(ref _swapRequested, 1);
        ct.ThrowIfCancellationRequested();
        if (!_flushLock.Wait(0))
        {
            if (!finalFlush) return; // a swap is already in progress — and its release asks again for this one
            // The final flush waits its turn, never queued in the lock (OwnerPoll; round-5 M-B).
            bool locked = false;
            for (int pause = 1; !(locked = _flushLock.Wait(0)) && Environment.TickCount64 < waitDeadline; )
                await OwnerPoll(_flushLock, ref pause, waitDeadline, ct).ConfigureAwait(false);
            if (!locked) return;
        }
        bool swapFailed = false, lockReleased = false;
        try
        {
            // Every request made before this line is answered by the state read below.
            Volatile.Write(ref _swapRequested, 0);

            // Again under the lock: shutdown takes this lock after closing, so a flush that got
            // here first either sees the close or swaps before shutdown counts what is running.
            if (!finalFlush && Volatile.Read(ref _writesClosed) != 0) return;

            // A swap that failed a moment ago is not tried again by every write's request: each
            // writer waiting for room asks ten times a second, and each attempt would create a
            // 64 MB WAL on a disk that has just refused one, or allocate a tier that has just failed
            // to be. The failure has asked for its own retry (OnSwapFailed). With no slot free there
            // is nothing to hold back: the spill below may still take the events.
            if (onlyIfStillWanted && SwapBackingOff() && _flushSlots.CurrentCount != 0) return;

            _beforeSwap?.Invoke();

            var oldState = _write;

            // A write's request is answered by the swap it asked for or by one before it, and a
            // request answered already is stale: acted on, it swapped the FRESH tier — a segment
            // of a few events, for nothing, whenever a second slot was free.
            if (onlyIfStillWanted && !SwapWanted(oldState)) return;

            if (oldState.Hot.Count == 0)
            {
                // Nothing to freeze. A spill is entered only past a tier that refused a write, so
                // one beside an empty tier cannot arise — but if it did, it simply ends here.
                if (oldState.Spill is { } idle)
                {
                    InstallWriteState(new WriteState(oldState.Hot, oldState.Wal, oldState.WalSegId));
                    SpillEnded(idle);
                }
                return;
            }

            // The same for the text the frozen tiers hold of their events' own (round-5 H-D): a tier
            // whose freeze would take it past its budget waits as for a slot, and so do its events —
            // until a flush gives text back with its slot (GiveBackSlot), which asks for this swap
            // again. Never past a backlog that holds none, and never for the final flush.
            if (!finalFlush && !FrozenTextHasRoomFor(oldState.Hot))
            {
                if (SwapWanted(oldState)) StopSwapRunClock();   // no swap can be tried until text comes back, with a slot (round-6 review, L-4)
                SpillWithoutSlot(oldState);
                return;
            }

            // Back-pressure gate: if the in-flight tier budget is exhausted, no new tier. The
            // frozen tiers stay within their RAM budget, and the events that the full tier
            // refuses go to a spill file instead (SpillWithoutSlot) — or, with spilling off or
            // the disk at its floor, wait in their requests for a slot to come free.
            // The final flush waits for a slot instead: every holder is a heavy phase or a retry
            // that shutdown's cancellation has already ended, and none of them takes this lock.
            // Never queued in the semaphore (OwnerPoll; round-5 M-B).
            bool slot = TryTakeFlushSlot();
            if (!slot && finalFlush)
            {
                try
                {
                    for (int pause = 1; !(slot = TryTakeFlushSlot()) && Environment.TickCount64 < waitDeadline; )
                        await OwnerPoll(_flushSlots, ref pause, waitDeadline, ct).ConfigureAwait(false);
                }
                catch
                {
                    // The swap lock goes back HERE, as the finally below would give it back (round 7). A pause whose
                    // continuation could not be registered (out of memory) throws into this method with that finally
                    // skipped, and the lock stayed taken for good: shutdown waited its whole budget to take it, then
                    // left every tier allocated. A catch runs on every road.
                    lockReleased = true;
                    ReleaseFlushLock();
                    throw;
                }
            }
            if (!slot)
            {
                if (finalFlush)
                    _logger.LogWarning(
                        "Final hot-tier flush skipped: no flush slot came free within the shutdown budget — " +
                        "the WAL replays the tier on the next start");
                else
                {
                    // A swap the writers wait on found no slot: a live run's clock stops until one comes back (round-6
                    // review, L27's stale count). It stopped as the last slot was taken, wanted or not, and a run of
                    // failures nobody waited on did not age through a quiet spell spent under a despill.
                    if (SwapWanted(oldState)) StopSwapRunClock();
                    SpillWithoutSlot(oldState);
                }
                return;
            }
            WriteState? successor = null;
            try
            {
                // Open the SUCCESSOR first, so the swap installs a complete (tier, WAL)
                // pair in one store: there is never a window in which a writer sees a
                // live tier with no WAL (the old null-then-open order silently skipped
                // the WAL for events accepted during it, once per rotation). Opening the
                // next WAL also reserves the next id block, so the WAL on disk always
                // names the ids ITS events will occupy. The OLD WAL is disposed in the
                // heavy phase, off the swap lock — disposing flushes up to 64 MB of
                // dirty mmap pages to disk, and doing that here stalled every writer
                // (under sustained 100k/s load, long enough to overflow the ingest ring
                // logs then passed through).
                var (newWal, newSegId) = OpenWalCore();
                try { successor = new WriteState(CreateHotTier(), newWal, newSegId); }
                catch { try { newWal.Delete(); } catch { } throw; }

                reservedSegId = oldState.WalSegId;

                // Freeze, count, list as frozen and install the successor in one hold of the
                // writer lock (see InstallSwap for why each of those is where it is). It throws
                // only before the freeze, and it is the LAST step of this try: the catch below
                // means "nothing was swapped", and is wrong about anything that runs after it.
                InstallSwap(successor, oldState.Hot, reservedSegId);
            }
            catch
            {
                // Successor could not be built (disk full creating the WAL, native OOM on
                // the tier), or not installed: nothing was swapped, so the slot must not stay
                // consumed — and a successor built but not installed (InstallSwap throws only
                // before the install) is no one's: its tier is freed and its WAL deleted. It was
                // left behind, an open 64 MB WAL with its mapping and id block and a tier's
                // first chunk, at every attempt a request for the swap made.
                if (successor is not null) DiscardSuccessor(successor);
                ReleaseFlushSlot();   // never throws: the swap's own failure is the one that goes up
                throw;
            }

            // Installed: whatever failed before has cleared. The run's reset under its lock — guarded (round-6 review,
            // the LOW on d9abd2f's audit): a Lock's first contended enter allocates its wait, and a throw here, after the
            // install, skipped the hand-off of the slot and the count to the heavy phase below. The count goes to 0
            // without it.
            Volatile.Write(ref _swapFailedAt, 0);
            Volatile.Write(ref _swapRetryAt, 0);
            try
            {
                lock (_swapRunLock)
                {
                    Volatile.Write(ref _swapFailures, 0);
                    _swapsUntriableSince = 0;
                }
            }
            catch (Exception) { Volatile.Write(ref _swapFailures, 0); /* the clock's mark stays; it only ages a run */ }

            // Frozen: its events' own text is the frozen backlog's until its slot goes back. Allocates
            // nothing, so nothing stands between the slot and the heavy phase below.
            ChargeFrozenText(oldState.Hot);

            // ── SWAPPED. The heavy phase below owns the slot and the count from here, and nothing
            //    may stand between them and it. Ending a spill used to sit inside the try above —
            //    a Task.Run, a dictionary insert, a log line — so an out-of-memory there gave the
            //    slot back and left the frozen tier unflushed, unfreed and counted, with shutdown
            //    waiting its whole budget for a heavy phase that would never end.
            oldHot     = oldState.Hot;
            oldWal     = oldState.Wal;
            oldWalPath = oldWal?.FilePath;
            _spillFloorReported = false;   // a swap that had a slot ends any episode at the floor too

            // A spill ends with the swap that had a slot for a fresh tier: the full tier it
            // spilled beside is the one just frozen, and its block goes to the despill.
            if (oldState.Spill is { } last)
            {
                try { SpillEnded(last); }
                catch (Exception ex)
                {
                    // CloseSpill closes the block inline when it cannot queue the close, so what is
                    // lost here is at most the line that says the spill ended.
                    try { _logger.LogError(ex, "Ending the spill into {File} failed after the swap", last.Path); }
                    catch { /* the swap stands; the heavy phase below must still run */ }
                }
            }
        }
        catch when (!finalFlush)
        {
            // Nothing was swapped: everything that can throw above runs before the install, and
            // nothing after it throws (the spill's end is guarded). Shutdown's final flush is not
            // asked again — its WAL replays the tier.
            swapFailed = true;
            throw;
        }
        finally
        {
            // The failure first: the release below re-asks for a swap a write requested meanwhile,
            // and that request is held back like every other after a failure. Released first, it
            // went round at once — a second attempt at what had failed a moment before, and a
            // second count of one failure in the run that decides when the despill may take the slot.
            // And the release whatever the failure's bookkeeping does: OnSwapFailed throws nothing
            // now, but it once did — its retry's closure was allocated before its try — and a throw
            // here left the swap lock held for good: no swap, spill end, despill or merge ever again,
            // every request answered 503 until a restart, and shutdown without its final flush.
            try { if (swapFailed) OnSwapFailed(); }
            finally { if (!lockReleased) ReleaseFlushLock(); }
        }

        if (oldHot is null) return; // hot tier was empty — nothing swapped (no slot taken)

        // ── HEAVY PHASE — parallel, bounded by _flushConcurrency. Builds the inverted/
        //    trigram/bloom indexes, compresses and writes the cold segment. Runs off the
        //    swap lock so several segments persist at once on otherwise idle cores. The
        //    back-pressure slot (taken at swap) is held until the tier is fully persisted,
        //    and so is the heavy-phase count; a retry that takes the slot over takes both.
        bool slotTransferred = false;
        try
        {
            // Nobody writes to the old WAL any more (writers see the new _wal) — close its
            // handles before the flush so File.Delete below succeeds afterwards. Inside the
            // try, so a WAL that throws on close still hands back the slot and the count.
            oldWal?.Dispose();
            NoteKeptFlushFailures(oldWal);   // its last fsyncs: it is not ticked again (round-6 review)

            bool permit = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                // Never queued in it (OwnerPoll; round-5 M-B). The final flush waits only until its deadline (ultra
                // review #7): it polled with none, and with a token nothing cancelled, so a permit another heavy phase
                // held past the shutdown budget — a slow disk, a large tier — held DisposeAsync for good, and the
                // service's stop timed out.
                for (int pause = 1; !(permit = _flushConcurrency.Wait(0)) && (!finalFlush || Environment.TickCount64 < waitDeadline); )
                    await OwnerPoll(_flushConcurrency, ref pause, finalFlush ? waitDeadline : 0, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Out of memory waiting for the permit, the tier unread: a retry flushes it (and owns the
                // slot and the count from here). It used to stay listed, unflushed, until shutdown.
                //
                // And when no retry can start, the slot and the count go back HERE (ultra review #3). This
                // catch runs on every road; the finally below does not when the pause's continuation could
                // not be registered (round 7): that skips it, and the slot and the count were held for good —
                // one slot fewer, and shutdown waited its whole budget for a heavy phase that would never end.
                if (!HandFailedFlushToRetry(ex, oldHot, oldWalPath, reservedSegId)) GiveBackSlot(endHeavyPhase: true, oldHot);
                slotTransferred = true;   // given up either way, by the retry or just now: not the finally's
                return;
            }
            if (!permit)
            {
                // The final flush's budget ran out with no permit. Its tier stays listed and unread, its WAL on disk
                // for the next start's replay; the slot and the count go back (the finally below), so shutdown frees
                // it: nothing reads it.
                try
                {
                    _logger.LogWarning(
                        "Final hot-tier flush skipped: no heavy-phase permit came free within the shutdown budget — " +
                        "the WAL replays the tier on the next start");
                }
                catch (Exception) { /* the line is lost */ }
                return;
            }
            // The flush runs in this frame (FlushTierByLevel): a throw here is the flush's own, and nothing of it
            // runs on — the tier goes to a retry. The flush was awaited, and a registration of that await's
            // continuation that ran out of memory threw here with the flush running on and the finally that gave
            // the permit back skipped — c42b5d4's filter let that throw out of the method — so the permit never
            // came back, and at width 1 no flush, despill or merge ran again (R6-M6). It goes back by plain code
            // and in the catches now, not in a finally: the compiler guards EVERY finally of an async method with
            // its state, one whose try holds no await too, and one left after a catch that took such a throw is
            // skipped until a suspension resumes (round 7; ReleaseHeavyPermit never throws).
            List<SegmentInfo> written;
            try { written = FlushTierByLevel(oldHot, reservedSegId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                slotTransferred = HandFailedFlushToRetry(ex, oldHot, oldWalPath, reservedSegId);   // never throws
                ReleaseHeavyPermit();
                return;
            }
            catch
            {
                ReleaseHeavyPermit();
                throw;
            }
            ReleaseHeavyPermit();

            // Published all or nothing (PublishFlushedTier): one that failed registered nothing, and its
            // tier goes to a retry as a failed flush's does. Left to the finally, the tier stayed listed
            // until shutdown beside whatever the failed registration had got in.
            try { PublishFlushedTier(written, oldHot, oldWalPath, reservedSegId); }
            catch (Exception ex) { slotTransferred = HandFailedFlushToRetry(ex, oldHot, oldWalPath, reservedSegId); }
        }
        finally
        {
            if (!slotTransferred)
                GiveBackSlot(endHeavyPhase: true, oldHot);
        }
    }

    /// <summary>
    /// Whether <paramref name="tier"/> may be frozen beside the frozen tiers' text of their events' own
    /// (<see cref="_frozenTextBytes"/>): yes when it holds none, when they hold none, or when both fit
    /// <see cref="_frozenTextBudgetBytes"/>.
    /// </summary>
    private bool FrozenTextHasRoomFor(HotTierSegment tier) => FrozenTextHasRoomFor(tier.ManagedBytes);

    /// <summary>As <see cref="FrozenTextHasRoomFor(HotTierSegment)"/>, for <paramref name="adding"/> bytes of a tier's own text.</summary>
    private bool FrozenTextHasRoomFor(long adding)
    {
        if (adding <= 0) return true;
        long frozen = Volatile.Read(ref _frozenTextBytes);
        return frozen == 0 || frozen + adding <= _frozenTextBudgetBytes;
    }

    /// <summary>Counts a tier just frozen against the frozen tiers' text, on the tier as well. Never throws.</summary>
    private void ChargeFrozenText(HotTierSegment tier) => ChargeFrozenText(tier, tier.ManagedBytes);

    /// <summary>
    /// Counts <paramref name="bytes"/> of <paramref name="tier"/>'s own text against the frozen tiers' — a despilled tier's,
    /// which the tier does not count itself (R5-M11) — on the tier as well, so its slot gives it back. Never throws.
    /// </summary>
    private void ChargeFrozenText(HotTierSegment tier, long bytes)
    {
        if (bytes <= 0) return;
        tier.ChargeFrozenText(bytes);
        Interlocked.Add(ref _frozenTextBytes, bytes);
    }

    /// <summary>
    /// A swapped tier whose flush — or whose publishing — failed goes to a background retry, which
    /// takes its slot and heavy-phase count over. True when it did; false when no retry could be
    /// started, and the caller still owns all three. Never throws.
    ///
    /// <para>A failed flush used to be TERMINAL: the tier stayed frozen in RAM with no retry for the
    /// life of the process, while its back-pressure slot was released — so under a full disk the
    /// engine leaked one native tier per interval, unboundedly, precisely when a log store must ride
    /// the pressure out. The retry (bounded RAM: slot exhaustion skips further swaps → spill, or
    /// ingest waits) re-attempts until the disk recovers or the engine shuts down — in which case the
    /// tier's WAL replays it on the next start. Nothing in here may throw past the hand-over: the line
    /// below used to be unguarded, and a throw from it left the tier listed and never flushed while
    /// the caller gave its slot and heavy phase back.</para>
    /// </summary>
    private bool HandFailedFlushToRetry(Exception ex, HotTierSegment oldHot, string? oldWalPath, ulong reservedSegId)
    {
        try
        {
            _logger.LogError(ex,
                "Segment flush failed — tier stays frozen and queryable; retrying in background every {Delay}s",
                FlushRetryDelay.TotalSeconds);
        }
        catch (Exception) { /* the line is lost; the hand-over below is not */ }
        if (TryScheduleFlushRetry(oldHot, oldWalPath, reservedSegId)) return true;

        // No retry could be started (out of memory): the tier stays listed, and queries go on serving
        // it, until shutdown frees it — under the kept tiers' cap (round-6 review R6-M7), past which it is
        // let go, unlisted and retired, its events unserved until then; its WAL stays on disk either way
        // and the next start replays it, skipping the levels the failed attempt got out. Its slot and heavy
        // phase go back — holding them for a tier nothing will flush would wedge ingest behind it.
        bool kept = TryKeepTier();
        if (!kept) LetGoOfTier(oldHot);
        try
        {
            if (kept)
                _logger.LogError(
                    "No flush retry could be started for block {Block}: its tier stays in memory, queryable, " +
                    "until shutdown, and its WAL replays it at the next start", reservedSegId);
            else
                _logger.LogError(
                    "No flush retry could be started for block {Block}: with the most tiers kept in memory so already, its " +
                    "tier is let go — its events are unserved until the next start replays its WAL", reservedSegId);
        }
        catch (Exception) { /* the line is lost */ }
        return false;
    }

    /// <summary>
    /// Frees a successor the swap built and did not install: no writer and no reader ever saw it.
    /// Never throws — it runs in the catch that gives the slot back.
    /// </summary>
    private void DiscardSuccessor(WriteState successor)
    {
        try { successor.Hot.Dispose(); }
        catch (Exception) { /* its native memory is lost; the slot still goes back */ }
        try { successor.Wal?.Delete(); }
        catch (Exception) { /* an empty WAL the next start deletes */ }
    }

    /// <summary>
    /// 1 while a swap a write asked for (<see cref="ScheduleFlush"/>) may be waiting on
    /// <see cref="_flushLock"/>'s holder: set by the request before it tries the lock, cleared by
    /// the swap that takes the lock, and turned into a fresh request by
    /// <see cref="ReleaseFlushLock"/> when it is still set there.
    /// </summary>
    private int _swapRequested;

    /// <summary>Test hook: a write's request for a swap is waiting on <see cref="_flushLock"/>'s holder.</summary>
    internal bool SwapRequestedForTest => Volatile.Read(ref _swapRequested) != 0;

    /// <summary>Failed swaps in a row, as the last failure counted them (<see cref="_swapFailures"/>).</summary>
    internal int SwapFailuresInARowForTest => Volatile.Read(ref _swapFailures);

    /// <summary>Whether a run's clock is stopped (<see cref="_swapsUntriableSince"/>).</summary>
    internal bool SwapRunClockStoppedForTest
    {
        get { lock (_swapRunLock) return _swapsUntriableSince != 0; }
    }

    // ── A swap that fails ─────────────────────────────────────────────────────
    //
    // The successor's WAL could not be created (an NTFS volume too full for the next 64 MB file),
    // or its tier not allocated. Nothing was swapped and the slot went back — and that used to be
    // all: nothing asked for the swap again but a writer that came back to find the tier still
    // refusing, the despill went on yielding its slot to the live tier for as long as the tier
    // refused, and a spill that the failed swap was to end went on beside an idle slot. With the
    // writers gone (answered 503), the backlog that would have freed the disk was never despilled.

    /// <summary><see cref="Environment.TickCount64"/> of the last swap that failed; 0 once one installs, or a slot comes free.</summary>
    private long _swapFailedAt;

    /// <summary><see cref="Environment.TickCount64"/> before which a write's request does not try a swap again; 0 for none.</summary>
    private long _swapRetryAt;

    /// <summary>1 while the retry a failed swap asked for is waiting to ask (<see cref="OnSwapFailed"/>).</summary>
    private int _swapRetryPending;

    /// <summary>The longest pause after a failed swap before it is tried again. Internal so a test can change it.</summary>
    internal TimeSpan _swapRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Swaps failed in a row: 0 once one installs, and counted from 1 again by a failure more than
    /// <see cref="SwapFailureStreakGapMs"/> after the one before. A slot coming free does not reset it.
    /// </summary>
    private int _swapFailures;

    /// <summary>
    /// <see cref="Environment.TickCount64"/> of the last failed swap, moved on by the time no swap could be tried
    /// since (<see cref="RestartSwapRunClockLocked"/>); nothing clears it. Under <see cref="_swapRunLock"/>.
    /// </summary>
    private long _lastSwapFailureAt;

    /// <summary>
    /// Since when a swap the writers wait on could not be tried while a run of failed swaps was live — no flush slot
    /// free, or the frozen tiers' text at its budget — as <see cref="Environment.TickCount64"/>; 0 from the next slot's
    /// release, or while no run is live. Under <see cref="_swapRunLock"/>.
    /// </summary>
    private long _swapsUntriableSince;

    /// <summary>
    /// Guards a run's clock — <see cref="_lastSwapFailureAt"/>, <see cref="_swapsUntriableSince"/> and the count's
    /// reset — across the slot's takers and givers, which hold different locks or none (a heavy phase gives its slot
    /// back off the swap lock). The slot's take and release run under it, so a release and the take that follows it
    /// are seen in order. Held for a few instructions; never across a wait.
    /// </summary>
    private readonly Lock _swapRunLock = new();

    /// <summary>
    /// How long after a failed swap the next failure still counts as one in a row: ten of the longest
    /// pauses between tries (round-4 L27), of the time a swap could have been tried — a slot free, the
    /// frozen tiers with room for a tier's text (see "A run's clock" below; round-5 L-4, round-6 review).
    /// A swap that is wanted and keeps failing is tried again
    /// within <see cref="_swapRetryDelay"/> — by its own retry, sooner by a slot coming free — so a
    /// longer silence means nothing asked for it: the failures before it were of swaps no writer was
    /// waiting on (the age loop's, an explicit flush's, whose retries find nothing to swap). Their
    /// count used to stand for good, and one transient failure hours later, the first of a busy
    /// spell, was the third "in a row": the despill took the slot at once, for a whole block, with
    /// spilling off the writers were answered 503 though the swap installed at its next try (R4-3's
    /// case again), and the hold-back started at its long end.
    ///
    /// <para>A slot coming free does not reset the count, deliberately. It says nothing of the cause —
    /// the flush that ended freed what it held, which may or may not be what the swap failed on, and
    /// the release already lets the swap try first — and the count is what carries a failure that
    /// persists across the flushes ending around it: the first failure after a release is then the
    /// third or later, and hands the slot to the backlog's despill at once, the backlog whose despill
    /// frees the disk the swap fails on (M4). Reset there, a run of flushes ending would hold that
    /// despill back after each of them.</para>
    /// </summary>
    private long SwapFailureStreakGapMs => 10 * (long)_swapRetryDelay.TotalMilliseconds;

    /// <summary>Failed swaps in a row after which the despill takes a free slot even with no spill to take the writers.</summary>
    private const int SwapFailuresBeforeDespillTakesTheSlot = 3;

    // ── A run's clock (round-5 review L-4; round-6 review) ────────────────────
    //
    // The gap that ends a run (SwapFailureStreakGapMs) counts the time a swap could have been tried: a slot was free,
    // and the frozen tiers had room for a tier's text. Not the time a despill or a flush held the last slot — a
    // despill longer than the gap restarted the count at the first failure after it, and the despill then yielded
    // the slot again (the "a release does not reset" decision, undone; L-4) — nor the time the text budget held the
    // swaps. L-4 kept the run's clock going by stamping the last failure anew whenever a swap the writers waited on
    // found no slot: a run that had already aged out with a slot free was revived by that stamp, and the first
    // failure after it was the third "in a row" (round-4 L27's stale count, back: the despill took the slot for a
    // whole block while the writers, spilling off, waited out BackPressureWait). The clock stops instead when a swap
    // the writers wait on (SwapWanted) finds no slot, or the text budget full, while a run is live, and starts again
    // — the last failure moved on by the time it stood — when a slot comes back. Stopping it never revives a run: the
    // time before the stop still counts. It stopped at every take of the last slot, wanted or not, and so a run of
    // failures nobody waited on did not age through a quiet spell spent under a despill (round-6 review: L27's stale
    // count, back). A failure leaves a stop as it is (OnSwapFailed).

    /// <summary>
    /// Takes a flush slot if one is free — never queued (round-5 M-B). Under the run's lock, so a release and the take
    /// that follows it are seen in order. The take of the last slot no longer stops a run's clock: the swap the writers
    /// wait on that then finds none does (see "A run's clock").
    /// </summary>
    private bool TryTakeFlushSlot()
    {
        lock (_swapRunLock) return _flushSlots.Wait(0);
    }

    /// <summary>
    /// Gives a flush slot back, starting a stopped run's clock again first (<see cref="RestartSwapRunClockLocked"/>).
    /// Never throws: it ends the finally blocks and catches that own the slot.
    /// </summary>
    private void ReleaseFlushSlot()
    {
        // The lock's enter can throw — a Lock's first contended enter allocates its wait — and this must not (round-6
        // review, the LOW on d9abd2f's audit): without the lock the clock's restart is lost, and the slot goes back.
        bool locked = false;
        try
        {
            try
            {
                _releaseSlotLockForTest?.Invoke();
                _swapRunLock.Enter();
                locked = true;
            }
            catch (Exception) { /* below, without the clock */ }
            if (locked) RestartSwapRunClockLocked();
            try { _flushSlots.Release(); }
            catch (Exception) { /* ObjectDisposedException; or out of memory waking a waiter, which has the slot */ }
        }
        finally { if (locked) _swapRunLock.Exit(); }
    }

    /// <summary>Test seam: runs as a slot's release enters the run's lock; throwing from it is that enter running out of memory.</summary>
    internal Action? _releaseSlotLockForTest;

    /// <summary>
    /// A swap the writers wait on found no slot, or the frozen tiers' text at its budget, and was not tried: a live run's
    /// clock stops until a slot (with its text) comes back. Never throws: a Lock's first contended enter allocates its
    /// wait, and the swap goes on to its spill; the clock then runs on, which only ages a run.
    /// </summary>
    private void StopSwapRunClock()
    {
        try
        {
            lock (_swapRunLock) StopSwapRunClockLocked();
        }
        catch (Exception) { /* the clock runs on */ }
    }

    /// <summary>Stops a live run's clock now, unless it is stopped already. Under <see cref="_swapRunLock"/>.</summary>
    private void StopSwapRunClockLocked()
    {
        long now = Environment.TickCount64;
        if (_swapsUntriableSince == 0 && Volatile.Read(ref _swapFailures) > 0 && now - _lastSwapFailureAt <= SwapFailureStreakGapMs)
            _swapsUntriableSince = now;
    }

    /// <summary>Starts a stopped run's clock again: the last failure is moved on by the time it stood. Under <see cref="_swapRunLock"/>.</summary>
    private void RestartSwapRunClockLocked()
    {
        long since = _swapsUntriableSince;
        if (since == 0) return;
        _swapsUntriableSince  = 0;
        _lastSwapFailureAt   += Environment.TickCount64 - since;
    }

    /// <summary>
    /// The despill may take a free slot from a live tier whose swap cannot install (see
    /// RunDespillLoopAsync): the last swap attempt failed, no slot has come free since — and either
    /// the failures persist (<see cref="SwapFailuresBeforeDespillTakesTheSlot"/> in a row), or a
    /// spill can take the writers meanwhile (<see cref="SpillCanTakeTheWriters"/>). It used to take
    /// the slot at the first failure, for a whole block: one transient failure, and with spilling off
    /// the writers were answered 503 while the swap would have installed at its next try.
    /// </summary>
    private bool SwapFailing =>
        Volatile.Read(ref _swapFailedAt) != 0
        && (Volatile.Read(ref _swapFailures) >= SwapFailuresBeforeDespillTakesTheSlot || SpillCanTakeTheWriters);

    /// <summary>
    /// The pause after the <paramref name="failures"/>-th failed swap in a row: from the writers'
    /// re-check interval, doubling, up to <see cref="_swapRetryDelay"/>. It was a fixed second from
    /// the first failure, which held a transient one's writers back that long.
    /// </summary>
    private long SwapRetryDelayMs(int failures) =>
        Math.Min((long)_roomRecheckMs << Math.Clamp(failures - 1, 0, 16), (long)_swapRetryDelay.TotalMilliseconds);

    /// <summary>Whether a write's request for a swap is held back after a failure (see TryFlushAsync).</summary>
    private bool SwapBackingOff()
    {
        long at = Volatile.Read(ref _swapRetryAt);
        return at != 0 && Environment.TickCount64 < at;
    }

    /// <summary>
    /// A swap failed before it installed anything; called with the swap lock still held, by the
    /// finally that releases it. Asks for the swap again itself, after <see cref="SwapRetryDelayMs"/>
    /// — one retry waiting at a time — and wakes the despill, which may now take the slot the swap
    /// could not use. Never throws, and allocates nothing outside its try: the retry's closure is
    /// built in <see cref="StartSwapRetry"/>. Captured by a lambda here, the delay was hoisted into a
    /// closure allocated on entry, before any of this ran, and an out-of-memory there left the swap
    /// lock held for good.
    /// </summary>
    private void OnSwapFailed()
    {
        try
        {
            _onSwapFailedForTest?.Invoke();
            long now = Environment.TickCount64;
            long delay;
            lock (_swapRunLock)
            {
                // A stopped clock stays stopped (round-6 review): only a slot coming back starts it again. This failure
                // restarted it, and a slot the despill took between this swap's release and here was then held with the
                // clock running — L-4's hole. The time it stood is left out of the gap all the same, and the stop is
                // moved on to this failure, which is the run's last now.
                long since = _swapsUntriableSince;
                long last  = since == 0 ? _lastSwapFailureAt : _lastSwapFailureAt + (now - since);
                if (now - last > SwapFailureStreakGapMs) Volatile.Write(ref _swapFailures, 0);   // not in a row
                _lastSwapFailureAt = now;
                if (since != 0) _swapsUntriableSince = now;
                delay = SwapRetryDelayMs(Interlocked.Increment(ref _swapFailures));
            }
            Volatile.Write(ref _swapFailedAt, Math.Max(1, now));
            Volatile.Write(ref _swapRetryAt, now + delay);
            if (Interlocked.Exchange(ref _swapRetryPending, 1) == 0)
            {
                try { StartSwapRetry(delay); }
                catch (Exception)
                {
                    // No retry of its own: the writers' requests, a released slot and the age loop
                    // still ask, and the hold-back above lets them once its time is up.
                    Volatile.Write(ref _swapRetryPending, 0);
                }
            }
        }
        catch (Exception) { /* the bookkeeping is lost; the swap lock is released all the same */ }
        WakeDespill();
    }

    /// <summary>
    /// Starts the retry a failed swap asks for, <paramref name="delay"/> ms from now. Its own method
    /// so the closure over the delay is allocated in here, inside <see cref="OnSwapFailed"/>'s try.
    /// </summary>
    private void StartSwapRetry(long delay)
    {
        _swapRetryClosureForTest?.Invoke();
        var t = Task.Run(async () =>
        {
            try { await Task.Delay(TimeSpan.FromMilliseconds(delay), _cts.Token).ConfigureAwait(false); }
            catch (Exception) { Volatile.Write(ref _swapRetryPending, 0); return; }   // shutdown
            Volatile.Write(ref _swapRetryPending, 0);
            // The wait is over, whatever the two clocks say: the request below is not held back.
            Volatile.Write(ref _swapRetryAt, 0);
            ScheduleFlush();
        });
        _inFlightFlushes[t] = 0;
        _ = t.ContinueWith(
            static (x, s) => ((ConcurrentDictionary<Task, byte>)s!).TryRemove(x, out _),
            _inFlightFlushes, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Test seam: runs where a failed swap's retry allocates its closure; throwing from it is that allocation failing.</summary>
    internal Action? _swapRetryClosureForTest;

    /// <summary>Test seam: runs as a failed swap's bookkeeping starts, inside its try; a test stretches the bookkeeping with it.</summary>
    internal Action? _onSwapFailedForTest;

    /// <summary>
    /// Releases <see cref="_flushLock"/> and, if a write's request for a swap found it held in the
    /// meantime, asks again — so that request is answered by the next holder, not dropped. Every
    /// holder but shutdown's (which keeps the lock) releases through here: the swap, a merge
    /// reserving its id, a despill registering its tier. Never throws: it runs in finally blocks
    /// whose callers own a flush slot or a heavy phase.
    /// </summary>
    private void ReleaseFlushLock()
    {
        _flushLock.Release();
        if (Interlocked.Exchange(ref _swapRequested, 0) == 0) return;
        try { ScheduleFlush(); }
        catch (Exception) { Volatile.Write(ref _swapRequested, 1); /* the next release asks again */ }
    }

    /// <summary>
    /// Whether the swap a write asked for still has its reason: a spill is installed (its block is
    /// full, or a slot has come free to end it), the tier has refused a write (full, wedged on a
    /// chunk, its WAL faulted) or has reached its limit. What every <see cref="ScheduleFlush"/>
    /// caller asks from; read under <see cref="_flushLock"/>.
    /// </summary>
    private static bool SwapWanted(WriteState s) =>
        s.Spill is not null || Volatile.Read(ref s.HotRefused) || s.Hot.IsFull;

    /// <summary>Ends one counted heavy phase and wakes shutdown if it was the last.</summary>
    private void EndHeavyPhase()
    {
        if (Interlocked.Decrement(ref _heavyPhases) == 0)
            Volatile.Read(ref _heavyPhasesDrained)?.TrySetResult();
    }

    /// <summary>Time left until a <see cref="Environment.TickCount64"/> deadline, never negative.</summary>
    private static TimeSpan Until(long deadline) =>
        TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64));

    /// <summary>
    /// Registers a persisted tier's cold segments, unlists the frozen tier, deletes its WAL
    /// (authorised by the completion marker) and retires the native memory. Shared by the
    /// normal heavy phase and the failure-retry task.
    /// </summary>
    private void PublishFlushedTier(List<SegmentInfo> written, HotTierSegment oldHot, string? oldWalPath, ulong reservedSegId)
    {
        // Register the cold segments AND drop oldHot from the frozen list atomically — under the lock,
        // and all or nothing. A registration that ran out of memory part way (a dictionary node, the
        // displaced-segment line) left the levels before it registered while its caller took the
        // throw for "not published": the flush retry's next attempt then unlinked their files as
        // leftovers — registered segments, gone from disk under the catalog. What a failed attempt
        // registered is taken back now, allocating nothing, so the throw means what its caller takes
        // it for; the entries each registration displaced (null for none) are kept here first, for
        // that. A loop, not RemoveAll(lambda): the lambda was allocated after the segments were
        // registered.
        var displaced = new SegmentInfo?[written.Count];
        lock (_frozenLock)
        {
            int registered = 0;
            try
            {
                for (; registered < written.Count; registered++)
                {
                    _beforeSegmentPublishForTest?.Invoke(written[registered]);
                    displaced[registered] = PublishLocalSegment(written[registered]);
                }
            }
            catch
            {
                for (int i = registered - 1; i >= 0; i--) UnpublishLocalSegment(written[i], displaced[i]);
                throw;
            }
            for (int i = _frozenHot.Count - 1; i >= 0; i--)
                if (ReferenceEquals(_frozenHot[i].Tier, oldHot)) _frozenHot.RemoveAt(i);
        }

        // PUBLISHED. Nothing below throws: a caller takes a throw for "not published", and the flush
        // retry then went round again — unlinking the level files just registered and flushing a
        // tier handed to be freed. Each step is best-effort and says so when it fails.
        try
        {
            long events = 0;
            foreach (var w in written) events += w.EventCount;
            _logger.LogInformation("Flushed {Segments} level segment(s), {Count} events total", written.Count, events);
        }
        catch (Exception) { /* the line is lost */ }

        foreach (var w in written)
        {
            try { SegmentFlushed?.Invoke(w); }
            catch (Exception ex)
            {
                try { _logger.LogWarning(ex, "A subscriber to SegmentFlushed failed for {File}", w.FilePath); }
                catch (Exception) { /* the line is lost */ }
            }
        }

        if (oldWalPath is not null) DeleteLogAndMarker(oldWalPath, reservedSegId);

        try { RetireHotTier(oldHot); }
        catch (Exception) { /* out of memory growing the retire list: the tier's native memory is lost, never freed under a reader */ }
    }

    /// <summary>
    /// Deletes a flushed block's log — a WAL, or a spill file — with its pool, and then its
    /// completion marker, but only once the log is gone.
    ///
    /// <para>The marker is what AUTHORISES the delete, so it outlives it: dropping it first would
    /// leave a log that recovery has to replay to find out its levels are all published. A crash in
    /// between leaves a marker with no log, which the startup sweep clears. And it outlives a delete
    /// that FAILED — a scanner holding the file on Windows, say: the marker used to go regardless,
    /// and the next start then found the log with no marker and wrote its block again, where a merge
    /// may since have taken a level into another segment — the same events twice, for good. With
    /// the marker kept, that start finds the block published and only deletes the log.</para>
    /// </summary>
    private void DeleteLogAndMarker(string logPath, ulong segId)
    {
        // Never throws: it runs after a block was published (PublishFlushedTier).
        bool gone = true;
        try { _deleteWalFile(logPath); }
        catch (Exception ex)
        {
            gone = Look(logPath) == Presence.Gone;   // a log that cannot be looked at is not gone (L-18)
            if (!gone)
                try { _logger.LogWarning(ex, "Failed to delete {Path} — its completion marker is kept, and the next start deletes both", logPath); }
                catch (Exception) { /* the line is lost; the marker is kept all the same */ }
        }
        try { _deleteWalFile(logPath + ".pool"); } catch { /* best-effort */ }
        if (gone)
            try { File.Delete(FlushMarkerPath(segId)); } catch { /* swept at startup */ }
    }

    /// <summary>Test seam: deletes a flushed block's log file and its pool. <see cref="File.Delete"/> in production.</summary>
    internal Action<string> _deleteWalFile = File.Delete;

    /// <summary>
    /// Background retry for a frozen tier whose flush failed. Owns the tier's back-pressure
    /// slot AND its heavy-phase count until the tier is persisted or the engine shuts down
    /// (then both are released and the tier's WAL replays it on the next start). Tracked in
    /// <see cref="_inFlightFlushes"/> as well, so DisposeAsync awaits it after cancelling.
    /// </summary>
    /// <param name="onPublished">
    /// Called with the segments once the retry has published the tier — how a despill's retry
    /// counts its events and takes its block out of the spill queue. It used to do neither.
    /// </param>
    /// <param name="publishedLevels">
    /// A despill's levels an earlier run published (see <c>FlushTierByLevelAsync</c>): kept on disk
    /// and not written again. The retry used to unlink them as leftovers and rewrite every level.
    /// </param>
    /// <param name="onAbandoned">
    /// Called, at most once, if the retry ends without giving its owners back itself — it could not be
    /// queued, or one of its suspensions ran out of memory (its box at the first; the registration of its
    /// continuation at a later one, round 7), which skips its finally — before the slot and the count go
    /// back: how a despill's retry gives its tier up and queues its block again, as the despill does when
    /// no retry starts. Nothing of the retry runs then (see <c>FlushRetryOwners</c>). A swap's tier stays
    /// listed, served, until shutdown frees it, and its WAL replays it at the next start.
    /// </param>
    /// <returns>
    /// True once the retry is handed the tier: from then on it — or, if it ends without giving them
    /// back, its continuation — owns the tier, its slot and its heavy-phase count, and nothing here
    /// throws. False when nothing was handed over (out of memory before the start): nothing of it
    /// runs, and the caller still owns all three — exactly one of the two gives them up. Never throws.
    /// </returns>
    private bool TryScheduleFlushRetry(HotTierSegment oldHot, string? oldWalPath, ulong reservedSegId,
                                       Action<List<SegmentInfo>>? onPublished = null, byte publishedLevels = 0,
                                       Action? onAbandoned = null)
    {
        // Everything the retry needs is allocated BEFORE it starts: its task, the promise DisposeAsync
        // awaits, its owners and the continuation that gives them back if the retry cannot (and
        // forgets it), and its entry in _inFlightFlushes. Task.Run allocated its promise after
        // queueing the work, and the bookkeeping came after that: an out-of-memory there reached the
        // caller as "not started" while the retry was running, and the caller freed the tier the
        // retry went on to flush.
        Task<Task> start;
        Task?      retry = null;
        try
        {
            _beforeFlushRetryStartForTest?.Invoke();
            var owners = new FlushRetryOwners(this, reservedSegId, onAbandoned, oldHot);
            start = NewFlushRetryTask(oldHot, oldWalPath, reservedSegId, onPublished, publishedLevels, owners);
            retry = start.Unwrap();
            _ = retry.ContinueWith(
                static (x, s) => ((FlushRetryOwners)s!).RetryEnded(x),
                owners, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            _inFlightFlushes[retry] = 0;
        }
        catch (Exception)
        {
            // Not started. An entry the dictionary took before it threw must not outlive this:
            // DisposeAsync awaits every entry, and this one would never complete.
            if (retry is not null) _inFlightFlushes.TryRemove(retry, out _);
            return false;
        }

        // The hand-over. From here the retry owns the tier, its slot and its count — or, when it ends
        // without giving them back, the continuation above does. Start throws only when the work could
        // not be queued: the task is then faulted and never runs, and its continuation, run as the
        // fault completes it, has already given the owners back (onAbandoned) — so that is handed over
        // too. It used to be the caller's to give up as well, and with the continuation that was twice.
        try { start.Start(_flushRetrySchedulerForTest ?? TaskScheduler.Default); }
        catch (Exception)
        {
            if (!start.IsCompleted)
            {
                // Not even faulted (out of memory recording why it was not queued): it never runs and
                // its continuation never comes, so the owners are still the caller's.
                _inFlightFlushes.TryRemove(retry, out _);
                return false;
            }
        }

        // Anything here runs after the hand-over and must not undo it.
        try { _afterFlushRetryStartForTest?.Invoke(); }
        catch (Exception) { /* the retry has the tier, its slot and its count */ }
        return true;
    }

    /// <summary>Test seam: runs before a flush retry is set up; throwing from it is a retry that could not be started.</summary>
    internal Action? _beforeFlushRetryStartForTest;

    /// <summary>
    /// Test seam: runs right after a flush retry has started, where Task.Run's promise and the
    /// bookkeeping used to allocate; throwing from it must not undo the hand-over.
    /// </summary>
    internal Action? _afterFlushRetryStartForTest;

    /// <summary>Test seam: the scheduler a flush retry is started on; one that refuses the task is a start that failed.</summary>
    internal TaskScheduler? _flushRetrySchedulerForTest;

    /// <summary>Test seam: runs as a flush retry begins an attempt, before it touches the tier.</summary>
    internal Action? _beforeFlushRetryAttemptForTest;

    /// <summary>
    /// The retry's task, not started. Its own method so the closure over the arguments is allocated
    /// in here, inside the caller's try — captured by a lambda in the caller, they were allocated
    /// on entry, before any of its code ran.
    /// </summary>
    private Task<Task> NewFlushRetryTask(HotTierSegment oldHot, string? oldWalPath, ulong reservedSegId,
                                         Action<List<SegmentInfo>>? onPublished, byte publishedLevels,
                                         FlushRetryOwners owners) =>
        new(() => FlushRetryLoopAsync(oldHot, oldWalPath, reservedSegId, onPublished, publishedLevels, owners));

    /// <summary>
    /// What a started flush retry owns — its tier's flush slot and heavy-phase count — given back
    /// exactly once: by the retry itself as it ends, or, when it ended without, by the continuation
    /// that sees the retry's task end (registered before the retry started). The retry's finally does
    /// not run when one of its suspensions runs out of memory — the first, where its state machine is
    /// boxed, or a later one, whose continuation's registration fails (round 7): the compiler guards it
    /// with the state the suspension has already set. The slot and the count were then held for good,
    /// and the tier never flushed.
    ///
    /// <para>A retry that ended that way has nothing of it running (round 7): the attempt's flush runs
    /// in the loop's own frame, so its suspensions are pauses — the wait before an attempt, the wait for
    /// the permit — and no flush runs across one. c42b5d4's audit, and 788264c's, said the opposite road
    /// left the phase counted; it did not: the loop awaited its attempt's flush, a registration that
    /// failed there ended it with the flush running on, and this gave the slot, the count and the text
    /// back and gave a despill's tier up under the flush (round-6 review R6-H3).</para>
    /// </summary>
    private sealed class FlushRetryOwners(StorageEngine engine, ulong block, Action? onAbandoned, HotTierSegment tier)
    {
        private int _givenBack;

        /// <summary>The retry's finally: it ended — published, or shut down — and gives them back.</summary>
        internal void GiveBack()
        {
            if (Interlocked.Exchange(ref _givenBack, 1) == 0) engine.ReleaseFlushRetryOwners(tier);
        }

        /// <summary>The retry's task ended. Never throws: it runs as that task's continuation.</summary>
        internal void RetryEnded(Task retry)
        {
            try { engine._inFlightFlushes.TryRemove(retry, out _); }
            catch (Exception) { /* DisposeAsync's wait for it is bounded */ }
            if (Interlocked.Exchange(ref _givenBack, 1) != 0) return;
            // Ended without giving them back: nothing of it runs now, so its tier is given up as when
            // no retry starts — a swap's left listed until shutdown (its WAL replays it), a despill's
            // unlisted and its block queued again (onAbandoned).
            try { engine._logger.LogError("The flush retry of block {Block} ended without finishing; its slot is given back", block); }
            catch (Exception) { /* the line is lost */ }
            try { onAbandoned?.Invoke(); }
            catch (Exception) { /* each step of it is guarded */ }
            // A swap's tier is kept under the kept tiers' cap, or let go past it (round-6 review R6-M7; its WAL replays it).
            if (onAbandoned is null && !engine.TryKeepTier()) engine.LetGoOfTier(tier);
            engine.ReleaseFlushRetryOwners(tier);
        }
    }

    // ── Waiting for an owner semaphore (round-5 review M-B) ────────────────────
    //
    // SemaphoreSlim.WaitAsync with a token or a timeout links its waiter into the semaphore's queue and
    // only then allocates — WaitUntilCountOrTimeoutAsync's box, the registration, the timer, the
    // promise. An out of memory there faulted the wait with its waiter still queued, and the next
    // Release granted the permit, or the swap lock, to that waiter, which nobody would ever give back:
    // with one heavy-phase permit no flush, merge or despill ran again; with the swap lock no swap, and
    // every request was answered 503 until a restart. The owner semaphores (_flushLock, _flushSlots,
    // _flushConcurrency) are never waited on that way. A contended take tries Wait(0), which never
    // queues, and pauses between tries with a Task.Delay, whose allocations own nothing: an out of
    // memory there is a failed wait and no more. The pause carries the cancellation and the deadline.
    // (WaitAsync with neither returns its queued waiter itself, allocating nothing after the link, but
    // a cancellation or a deadline would still need a way to take a waiter out of the queue.)
    //
    // The cost, stated (round-6 review). The waiters are not ordered, and the order is against the one that has
    // waited longest: a taker that comes as the semaphore is let go takes it with its first try, while a poller's
    // next try is up to a pause away. Under a stream of takers each arriving within a timer tick of the release
    // before it — fresh heavy phases under sustained overload on a width-1 host — a merge or the oldest tier's
    // heavy phase polling for the permit is passed by every one of them until the stream breaks (a synthetic
    // chain of 200 ms holders, successors 1-8 ms after each release: passed by 25 of 25 in 4-5 trials of 6, at
    // an 8 ms pause as at 16 — the pause below does not change it;
    // the round-5 review measured merges about halving on such a host, with no cost in throughput, 503s,
    // shutdown or idle CPU). And a contended take is up to a pause late: Windows rounds every pause up to its
    // 15.6 ms timer tick, so a pause of 16 ms was two ticks (31 ms measured, p50 and max alike), 8 ms is one
    // (16 ms) — hence OwnerPollMaxMs; elsewhere the timer is ~1 ms, and a waiter polls at most 125 times a
    // second, one Task.Delay each. A ticket would order the waiters, but one that dies with its turn — an out
    // of memory at its pause — would hold every waiter behind it: M-B's failure, which polling rules out.

    /// <summary>
    /// The longest pause between two tries at an owner semaphore: under one tick of the Windows timer (15.6 ms),
    /// which rounds a pause up to a whole tick — at 16 ms two (round-6 review).
    /// </summary>
    private const int OwnerPollMaxMs = 8;

    /// <summary>
    /// The pause before the next try at <paramref name="semaphore"/>: <paramref name="pauseMs"/>, which
    /// doubles up to <see cref="OwnerPollMaxMs"/>, cut to <paramref name="deadline"/>
    /// (<see cref="Environment.TickCount64"/>; 0 for none). Not an async method: the caller awaits the
    /// delay itself and takes the semaphore in its own frame, so nothing takes it on behalf of a caller
    /// whose await has failed.
    /// </summary>
    private Task OwnerPoll(SemaphoreSlim semaphore, ref int pauseMs, long deadline, CancellationToken ct)
    {
        _beforeOwnerPollForTest?.Invoke(semaphore);
        int pause = NextOwnerPollPause(ref pauseMs);
        if (deadline != 0) pause = (int)Math.Clamp(deadline - Environment.TickCount64, 0, pause);
        return Task.Delay(pause, ct);
    }

    /// <summary>The pause before a contended take's next try, from 1 ms, and the one after it: doubled, up to <see cref="OwnerPollMaxMs"/>.</summary>
    internal static int NextOwnerPollPause(ref int pauseMs)
    {
        int pause = pauseMs;
        pauseMs = Math.Min(2 * pause, OwnerPollMaxMs);
        return pause;
    }

    /// <summary>
    /// Test seam: runs before each pause of a contended take of an owner semaphore, with the semaphore;
    /// throwing from it is an out of memory while waiting for it.
    /// </summary>
    internal Action<SemaphoreSlim>? _beforeOwnerPollForTest;

    /// <summary>
    /// Test hook: on the calling thread, whether it holds the writer lock or the frozen-tier list's, and whether the swap
    /// lock (a semaphore, held by no thread in particular) is taken — what a flush in its owner's frame must find (round 7).
    /// </summary>
    internal (bool WriterLockHeld, bool FrozenLockHeld, bool SwapLockTaken) LocksAsSeenHereForTest =>
        (_writerLock.IsHeldByCurrentThread, Monitor.IsEntered(_frozenLock), _flushLock.CurrentCount == 0);

    /// <summary>Test hooks: the owner semaphores, for a seam to tell apart and a test to count.</summary>
    internal SemaphoreSlim FlushLockForTest        => _flushLock;
    internal SemaphoreSlim FlushConcurrencyForTest => _flushConcurrency;
    internal SemaphoreSlim FlushSlotsForTest       => _flushSlots;

    /// <summary>Gives a flush retry's slot, its tier's frozen text and its heavy-phase count back. Never throws.</summary>
    private void ReleaseFlushRetryOwners(HotTierSegment tier) => GiveBackSlot(endHeavyPhase: true, tier);

    /// <summary>
    /// Gives a heavy-phase permit (<see cref="_flushConcurrency"/>) back. Never throws: a release that
    /// fails waking a parked waiter has handed that waiter the permit, and a throw out of the finally
    /// it ends skipped the publish or the slot's release after it.
    /// </summary>
    private void ReleaseHeavyPermit()
    {
        try { _flushConcurrency.Release(); }
        catch (Exception) { /* the waiter has it */ }
    }

    /// <summary>
    /// Gives a flush slot back — and the heavy-phase count with it when <paramref name="endHeavyPhase"/>,
    /// and the frozen text <paramref name="tier"/> was charged with at its swap, or as its despill listed
    /// it (round-6 R5-M11) — then says the slot is free. Each step on its own: the slot's release
    /// allocates when it wakes a parked async waiter, and a throw from it skipped the count's end,
    /// which shutdown then waited for its whole budget. The text goes first, so the swap the free slot
    /// asks for finds it gone. Never throws; it ends the finally blocks that own all three.
    /// </summary>
    private void GiveBackSlot(bool endHeavyPhase, HotTierSegment? tier = null)
    {
        if (tier is not null)
        {
            long text = tier.TakeFrozenTextCharge();
            if (text != 0) Interlocked.Add(ref _frozenTextBytes, -text);
        }
        ReleaseFlushSlot();   // and a run's clock, stopped while no swap could be tried, goes on (L-4; round-6 review)
        if (endHeavyPhase)
        {
            try { EndHeavyPhase(); }
            catch (Exception) { /* the count fell; only shutdown's wake is lost, and its wait is bounded */ }
        }
        OnFlushSlotReleased();
    }

    /// <summary>The flush retry itself (see <see cref="TryScheduleFlushRetry"/>).</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task FlushRetryLoopAsync(HotTierSegment oldHot, string? oldWalPath, ulong reservedSegId,
                                           Action<List<SegmentInfo>>? onPublished, byte publishedLevels,
                                           FlushRetryOwners owners)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_flushRetryDelay, _cts.Token).ConfigureAwait(false);
                List<SegmentInfo> written;
                try
                {
                    _beforeFlushRetryAttemptForTest?.Invoke();
                    _cts.Token.ThrowIfCancellationRequested();
                    for (int pause = 1; !_flushConcurrency.Wait(0); )   // never queued in it (OwnerPoll; round-5 M-B)
                        await OwnerPoll(_flushConcurrency, ref pause, 0, _cts.Token).ConfigureAwait(false);
                    try
                    {
                        // The failed attempt may have MOVED some level files into place
                        // without registering them (the publish block never ran, so no
                        // query, merge or replication can hold them). Delete the
                        // leftovers and rewrite the whole block — simpler to prove
                        // correct than resuming, and the block's ids are reserved to
                        // this WAL so nothing else can have produced these files. Save
                        // a despill's levels an EARLIER run published: those are
                        // registered segments, and are kept and not rewritten.
                        DeleteUnpublishedLevelFiles(reservedSegId, publishedLevels);
                        // In this frame, not awaited (see FlushTierByLevel): when an attempt ends, nothing of it runs.
                        written = FlushTierByLevel(oldHot, reservedSegId, _cts.Token, publishedLevels: publishedLevels);
                    }
                    catch
                    {
                        ReleaseHeavyPermit();
                        throw;
                    }
                    // By plain code and the catch, as at every heavy phase's end (R6-M6; see TryFlushAsync's): a finally
                    // is guarded by the compiler's state, which an attempt that caught a failed registration leaves set
                    // until a suspension resumes — or until the loop re-enters this attempt's try, whose dispatch resumes
                    // the failed wait (round 7). Plain code does not depend on which.
                    ReleaseHeavyPermit();

                    PublishFlushedTier(written, oldHot, oldWalPath, reservedSegId);
                }
                catch (OperationCanceledException) { throw; }
                // The attempt failed, and nothing of it runs on: its flush ran in this frame. It was awaited, and a
                // registration of that await's continuation that ran out of memory left it running: the next attempt
                // voided the marker and unlinked the levels it was writing (21eb088's LOW), and c42b5d4's filter,
                // which let such a throw out of the loop, handed the loop's end to RetryEnded with every finally
                // skipped — the slot, the count and the text given back, and a despill's tier freed, its levels
                // unlinked and its block queued again, all under the running flush (round-6 review R6-H3; c42b5d4's
                // audit and 788264c said the phase stayed counted: it did not).
                catch (Exception ex)
                {
                    try
                    {
                        _logger.LogError(ex,
                            "Frozen-tier flush retry failed for block {Block} — next attempt in {Delay}s",
                            reservedSegId, FlushRetryDelay.TotalSeconds);
                    }
                    catch (Exception) { /* the line is lost; the next attempt is not */ }
                    continue;
                }

                // Published: the block is registered and the tier retired. Nothing from here goes
                // round again — the success line used to sit inside the attempt, and a throw from it
                // sent the loop into a second attempt, which unlinked the level files just
                // published (registered segments) and flushed a tier already handed to be freed.
                try { _logger.LogInformation("Frozen-tier flush retry succeeded for block {Block}", reservedSegId); }
                catch (Exception) { /* the line is lost */ }
                try { onPublished?.Invoke(written); }
                catch (Exception ex)
                {
                    try { _logger.LogWarning(ex, "Bookkeeping after the retry of block {Block} failed", reservedSegId); }
                    catch (Exception) { /* the line is lost */ }
                }
                // Given back here, by plain code, and in the catches below; the finally only backs them up (round 7).
                // An attempt whose pause for the permit failed at its registration is caught above, and the loop goes
                // round with the compiler's state still that suspension's: a finally is skipped until a suspension
                // resumes, or until the next attempt's try resets the state as it re-enters (its dispatch resumes the
                // failed wait). Had neither happened, the loop would have returned through a skipped finally, and
                // RetryEnded taken that for a retry that ended unfinished — for a despill, a give-up that unlinks the
                // levels just published. Plain code does not depend on the dispatch.
                owners.GiveBack();
                return;
            }
        }
        catch (OperationCanceledException) { owners.GiveBack(); /* shutdown — WAL replays the tier next start */ }
        catch (ObjectDisposedException)    { owners.GiveBack(); /* raced DisposeAsync's CTS teardown — same outcome */ }
        finally { owners.GiveBack(); }   // once: GiveBack gives them back only the first time
    }

    /// <summary>
    /// Removes level files of a reserved block that were moved into place by a flush attempt that
    /// failed before publishing. internal so a test can run it under the boot scan.
    ///
    /// <para>The block's completion marker goes first, durably, or nothing does (round-5 H-A; see
    /// <see cref="RemoveFlushMarkerDurably"/>): an attempt whose flush completed and whose publish
    /// failed left one, and a level unlinked under it was a level the next start, or the block's next
    /// despill, took for written — and deleted the only other copy of. Throws when the marker may
    /// still be there.</para>
    /// </summary>
    /// <param name="keepLevels">
    /// Levels an EARLIER run published (a despill's; see <c>FlushTierByLevelAsync</c>): the boot
    /// scan registered their files as ordinary segments, and unlinking them left the catalog naming
    /// files that were gone, for a merge or a query to trip over.
    /// </param>
    internal void DeleteUnpublishedLevelFiles(ulong firstSegId, byte keepLevels = 0)
    {
        RemoveFlushMarkerDurably(firstSegId);
        for (ulong s = 0; s < (ulong)LevelSegmentSlots; s++)
        {
            if ((keepLevels & (1 << (int)s)) != 0) continue;
            foreach (var f in Directory.EnumerateFiles(_segDir, $"{_options.NodeId.Value}-{firstSegId + s}-*.seg"))
            {
                // Recorded for a running catalog scan before the unlink, as every other delete of a
                // segment is (#119 review, note 1). This runs 15 s after a failed flush and a boot
                // scan of a large catalog runs for minutes, so a level the failed attempt moved into
                // place before the scan listed the directory met the scan's open as a file gone with
                // no delete of ours: left unread, the store Degraded until a restart, over our own
                // unlink. The record makes it the delete it is: skipped at Debug.
                //
                // And unregistered, if the scan got there first (round-5 H-C). The scan runs beside
                // the startup replay and beside every flush of its first minutes, and may have
                // registered the file already: the entry outlived the unlink, naming a path the
                // despill or the retry later filled again with the same level, and a merge that took
                // it while that file was there stored the level's events a second time once the block
                // was published. Only the scan registers an unpublished level, and only under this
                // gate: a scan that comes later finds the record and skips the file; one that came
                // earlier left the entry that goes here — the same step as a delete of a segment.
                lock (_importLock)
                lock (_scanDeleteGate)
                {
                    _deletedDuringCatalogScan?.Add(f);
                    UnregisterScannedLevel(f);
                }
                try { File.Delete(f); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete unpublished level file {File}", f); }
            }
        }
    }

    /// <summary>
    /// Takes out of the catalog the entry the boot scan registered for an unpublished level file that is
    /// about to be unlinked (see <see cref="DeleteUnpublishedLevelFiles"/>), if there is one: the entry under
    /// the file's key whose path is the file. The caller holds <c>_importLock</c> and
    /// <see cref="_scanDeleteGate"/>, as for every removal (<see cref="ForgetRemovedSegment"/>).
    /// </summary>
    private void UnregisterScannedLevel(string file)
    {
        var key = KeyOfSegmentFileName(file);
        if (key.Equals(default(SegmentKey)) || !_segments.TryGetValue(key, out var entry)) return;
        if (!string.Equals(entry.FilePath, file, StringComparison.OrdinalIgnoreCase)) return;
        if (_segments.TryRemove(new KeyValuePair<SegmentKey, SegmentInfo>(key, entry)))
            ForgetRemovedSegment(key, file);
    }

    /// <summary>
    /// Frees a flushed hot tier once no query can still be reading it. Any query holding
    /// a reference snapshotted it (and incremented <see cref="_activeReaders"/>) under
    /// <see cref="_frozenLock"/> before it was removed from <see cref="_frozenHot"/>, so
    /// <c>_activeReaders == 0</c> proves no reader holds this — or any earlier-retired —
    /// tier. A list (not one slot) because parallel flushes retire tiers concurrently.
    /// </summary>
    private void RetireHotTier(HotTierSegment tier)
    {
        lock (_retireLock)
        {
            _retired.Add(tier);
            if (Volatile.Read(ref _activeReaders) == 0)
            {
                foreach (var t in _retired) t.Dispose();
                _retired.Clear();
            }
        }
    }

    /// <summary>Disposes retired tiers once the last concurrent reader finishes.</summary>
    private void DrainRetired()
    {
        lock (_retireLock)
        {
            if (_retired.Count == 0 || Volatile.Read(ref _activeReaders) != 0) return;
            foreach (var t in _retired) t.Dispose();
            _retired.Clear();
        }
    }

    // ── Compaction: SIZE-TIERED RUNS INSIDE AN (EXPIRY BUCKET, LEVEL) ─────────
    //
    // The goal is a catalog whose file count is proportional to the RETENTION WINDOW, not to
    // uptime, at a WRITE AMPLIFICATION that stops climbing. Level purity comes from the flush
    // (one segment per level) and is what keeps expiry exact; the bucket bounds how far a merge
    // may move a row's deadline; the size tier bounds how often a byte is rewritten.
    //
    // Buckets are ALIGNED, not sliding, and a segment's bucket is floor(MaxTimestamp / width).
    // MAX, not Min, because Max is the only timestamp retention reads: expiry is
    // MaxTimestamp + Ttl(MinLevel), so grouping by Max makes the merge's effect on retention
    // exact — every source's deadline moves by less than one bucket width, by construction.
    // Bucketing by MIN could not say that, and it had no home for a segment whose Min and Max
    // fall either side of a boundary: measured, 6 such segments produced 0 merges and kept a
    // 32.2-day span against a 7-day bound, because the span guard discarded every partner they
    // could have had. Under Max bucketing they land with the data they were flushed beside and
    // compact normally.
    //
    // Inside a bucket the planner takes a TIME-CONTIGUOUS RUN OF SIMILARLY-SIZED FILES. Both
    // halves are load-bearing:
    //   - similarly sized (within MergeRunSizeRatio, and the run's largest no more than
    //     MergeGrowthFactor of its total) is what makes a straggler cost the straggler. The
    //     previous rule dropped the size guard entirely for a sealed bucket, so one late row and
    //     the bucket's collapsed file were admissible together: measured, five one-event flushes
    //     into a collapsed bucket cost five merges and 7151 KB of writes, and the cost never
    //     decayed because the rewritten file was still under the maximal threshold.
    //   - time-contiguous is what makes the pieces of an over-large bucket partition it rather
    //     than interleave it (see MergeTargetPayloadBytes), and it is why the run BREAKS at the
    //     first file it cannot take instead of skipping past it.
    //
    // Requiring BOTH of a single run, however, is what left a bucket with no terminal state at
    // all: a file whose time-neighbours are all more than MergeRunSizeRatio away in size can
    // never join anything, not even a file of its own exact size elsewhere in the bucket,
    // because the run would have to step over the neighbour. Measured on the shape a bursty
    // producer makes on its own — 240 flushes alternating 200 and 40 events into a bucket that
    // sealed 30 days ago — 240 files and ZERO merges, at fixpoint, forever. So the run planner
    // gets a SECOND source of candidates, tried only when the first finds nothing anywhere:
    // the bucket's files GROUPED BY SIZE TIER (floor(log_ratio(payload))), each tier still taken
    // as a time-contiguous run of its own members. Same three conditions, a strictly smaller
    // input, and same-size files therefore always find each other. The same 240 flushes leave
    // 2 files. The cost is that two files of a bucket may overlap in time — which is why it is
    // a FALLBACK: overlap costs a query one extra open file, where the alternative costs it one
    // open file per flush that ever landed in the window.
    //
    // The tiers are also what bounds the terminal state, and the bound is a property of the
    // geometry rather than of the workload: at fixpoint a tier holds fewer files than the
    // fanout (three same-tier files always satisfy the growth rule, since the largest is under
    // MergeRunSizeRatio of the smallest), so a bucket holds at most
    // fanout × log_ratio(maximal / flush size) files whatever the size distribution.

    /// <summary>
    /// Uncompressed payload one merged file aims for.
    ///
    /// <para>This is a POLICY number now, not a memory one — the streaming merge holds one
    /// block per source plus one index group, so peak is flat in the merged size. It has to be
    /// at least ONE DAY of the busiest level, or the (day, level) bucket the whole design
    /// targets cannot land in a single file: the sandbox stand's entire log corpus is ~370 MB
    /// of payload per day across all six levels, Information dominant, so 512 MB leaves the
    /// dominant level roughly 1.7× headroom. Above that the return diminishes — per-file index
    /// and catalog overhead has already vanished — while the unit an expiry deletes, and the
    /// work a single interrupted pass throws away, keep growing.</para>
    /// </summary>
    private const long MergeTargetPayloadBytes = 512L * 1024 * 1024;

    /// <summary>
    /// A segment at or past this is MAXIMAL: never a merge source again, whatever else lands in
    /// its bucket. It is the TOP RUNG of the size ladder, and having a reachable one is what
    /// makes write amplification a constant rather than a function of how long the server has
    /// been running — a byte is rewritten log(maximal / flush-segment size) times and then never
    /// again. Measured with the top rung out of reach (a 64 MB target against 69 KB segments):
    /// 2.06x at 80 flushes, 3.20x at 160, 3.34x at 400, still climbing. Half the target, so two
    /// eligible files can always be combined without overshooting.
    /// </summary>
    private const long MergeSealedSourceBytes = MergeTargetPayloadBytes / 2;

    /// <summary>
    /// A merge batch may not mix sizes further apart than this ratio — in an open bucket AND in
    /// a sealed one.
    ///
    /// <para>This, with <see cref="MergeGrowthFactor"/>, is the whole answer to write
    /// amplification. A byte enters at flush-segment size and leaves the policy at
    /// <see cref="MergeSealedSourceBytes"/>; a run of <see cref="MergeMinSources"/> same-size
    /// files multiplies it by that fanout each time it is rewritten, so a byte is rewritten
    /// about log₄(maximal / flush size) times.</para>
    ///
    /// <para>THAT IS A FUNCTION OF THE DEPLOYMENT'S GEOMETRY, NOT A CONSTANT OF THE POLICY, and
    /// the published figure has to be read that way. Measured over 6000 flushes with stragglers
    /// at maximal/flush ≈ 235 — the marginal cost of each stretch, which is the only reading
    /// that says whether the policy has settled, since the cumulative one is a running average
    /// and lags: 1.80x, 1.80x, 3.13x, 2.81x, 3.05x, 2.98x, 3.05x per stretch at 80 / 160 / 400 /
    /// 1000 / 2000 / 3000 / 4000 / 6000 flushes. A BAND of 2.81–3.13, flat over 15× the data,
    /// not a staircase and not a point. A quieter server with 20 KB flush segments has two more
    /// rungs on the same ladder and pays for them. The figure also counts REWRITES ONLY — the
    /// device sees 1 + that per ingested byte.</para>
    ///
    /// <para>It is STRICTLY BELOW <see cref="MergeMinSources"/>, and that inequality is the
    /// point. At ratio 8 with a fanout of 8, a merge's own output is exactly 8× its sources and
    /// therefore admissible beside the very next batch of flush segments — so the freshly
    /// written file is rewritten again for the next 8 arrivals, at double the cost, forever.
    /// MEASURED over 1000 flushes with stragglers: 3.34x steady state at ratio 8 against 2.81x
    /// at ratio 4, for the same fanout and the same data.</para>
    ///
    /// <para>Dropping it for sealed buckets — the previous rule — is what made a one-row
    /// straggler cost a full bucket rewrite. It is kept for sealed buckets now; what a sealed
    /// bucket relaxes is only the FANOUT (see <see cref="MergeSealedMinSources"/>).</para>
    ///
    /// <para>It is also the base of the SIZE TIER (see <see cref="SizeTier"/>), which is why it
    /// is expressed as a shift: two files are in the same tier exactly when neither is more than
    /// this ratio from the tier's own floor, so a tier's members satisfy the spread rule by
    /// construction and the fallback planner needs no separate check.</para>
    /// </summary>
    private const int MergeRunSizeShift = 2;
    internal const int MergeRunSizeRatio = 1 << MergeRunSizeShift;

    /// <summary>
    /// Which rung of the size ladder a file is on: <c>floor(log₍ratio₎ payload)</c>, computed as
    /// a shift of its bit length so the planner can bucket by it without a division or a
    /// floating-point log.
    ///
    /// <para>The tier is what lets same-sized files find each other when time-contiguity keeps
    /// them apart, and its rigidity is deliberate: two files either side of a rung boundary are
    /// within 1× of each other and still never merge DIRECTLY — but each coalesces with its own
    /// tier and climbs, so the pair costs at most one extra file, never a stall.</para>
    /// </summary>
    internal static int SizeTier(long payload) =>
        BitOperations.Log2((ulong)Math.Max(1, payload)) / MergeRunSizeShift;

    /// <summary>
    /// A merge must grow its largest source by at least this factor, expressed as the fraction
    /// of that source the REST of the batch has to add up to (1/2 ⇒ the output is ≥ 1.5× the
    /// largest input).
    ///
    /// <para><see cref="MergeRunSizeRatio"/> alone does not bound amplification once a bucket
    /// holds one big file and a trickle of small ones: at a ratio of 8 the big file becomes
    /// admissible again as soon as the trickle reaches an eighth of it, so it is rewritten once
    /// per (size/8) bytes of new data — an amplification of 8 that grows with the file. This
    /// says instead that a merge is only worth doing when the data it is ADDING is a real
    /// fraction of the data it is rewriting, which caps that per-rewrite cost at 3× and, being
    /// a multiplicative floor on file growth, also caps the number of rewrites a byte can ever
    /// see at log₁.₅(maximal / flush size).</para>
    /// </summary>
    private const int MergeGrowthFactor = 2;

    /// <summary>
    /// A bucket is SEALED this long after its window ends — capped at one bucket width. Sealing
    /// only lowers the FANOUT a batch needs (<see cref="MergeSealedMinSources"/>); it no longer
    /// lifts the size guard, so there is nothing left that has to happen exactly once and the
    /// grace can be short.
    ///
    /// <para>Capping at the width is what keeps the arithmetic sane for a short-TTL level: at a
    /// flat 48 h, Debug — whose entire TTL is 3 days — spent two thirds of its data's life
    /// waiting for stragglers that a 6 h bucket has no room for anyway.</para>
    /// </summary>
    private const long MergeBucketGraceTicks = 48L * TimeSpan.TicksPerHour;

    private static long MergeSealGraceTicks(long bucketWidthTicks) =>
        Math.Min(MergeBucketGraceTicks, bucketWidthTicks);

    /// <summary>
    /// A bucket covers at most <c>Ttl(level) / 12</c>, so a merge moves no row's expiry by more
    /// than 8.3 % of that row's own TTL.
    ///
    /// <para>Expiry is <c>MaxTimestamp + Ttl(MinLevel)</c>, so the bucket width is exactly how
    /// much extra retention compaction can buy a row. A flat 24 h reads as the safe choice and
    /// is, for a busy level — but for a RARE level it is the reason the catalog fills with
    /// near-empty files: a service that logs four Fatals a week gets one file per day
    /// regardless, each carrying a full index and catalog entry for a handful of rows. One
    /// twelfth is chosen because 8.3 % is smaller than the error already baked into a retention
    /// policy expressed in whole days, and it buys a 7× reduction in file count at the default
    /// 90-day TTLs.</para>
    ///
    /// <para>It is a CEILING, and for busy levels it is not the binding one:
    /// <see cref="MergeTargetPayloadBytes"/> stops a batch long before 7 days of Information
    /// have accumulated, so the dominant level's files still span about a day and over-retain
    /// by ~1 %. The fraction only bites where there is too little data to fill a file, which is
    /// exactly where it should.</para>
    ///
    /// <para>The 8.3 % holds for any TTL at or above 12 MINUTES; below that the grid's own
    /// one-minute floor binds and over-retention is <c>1 min / Ttl</c> instead (see
    /// <see cref="MergeBucketTicks"/>). It is stated because TTLs are settable at runtime, not
    /// because any shipped default is near it — the smallest is Debug's 3 days.</para>
    /// </summary>
    private const int MergeSpanTtlDivisor = 12;

    /// <summary>
    /// Sources an OPEN bucket needs before a merge is worth doing. This is the fanout: the run
    /// it gates is what multiplies a file's size by ~<see cref="MergeRunSizeRatio"/>, and the
    /// number of rewrites a byte sees is log of the size range in that multiplier. Eight trades
    /// ~2.5 rewrites per byte at the stand's geometry against holding up to eight uncompacted
    /// flush segments per level in the catalog.
    /// </summary>
    internal const int MergeMinSources = 8;

    /// <summary>
    /// Sources a SEALED bucket needs. Two, because a quiet day leaves a handful of tiny segments
    /// that a fanout of eight would strand forever (observed live: ~1,000 files parked that
    /// way), and because a low fanout is no longer dangerous — <see cref="MergeGrowthFactor"/>
    /// is what stops a pair being "the bucket's big file plus one straggler", which is the shape
    /// that used to make this number costly.
    ///
    /// <para>What a fanout of two does cost is a MERGE RATE, and the rate is per arriving FLUSH,
    /// not per late row: measured, 200 one-row stragglers into a collapsed 1430 KB bucket cost
    /// 148 merges — 701 B rewritten each, so the bytes are bounded, but each is still a manifest
    /// write-through, an index build, a segment write and fsync, two unlinks and a
    /// <c>_flushConcurrency</c> slot. There is no byte floor guarding it deliberately: a floor
    /// would strand exactly the files this fanout exists to rescue (a service logging four Fatals
    /// a week produces genuinely tiny segments, and they never grow). The rate is bounded instead
    /// by the two things that already bound it — one flush emits at most one segment per level
    /// however many late rows it carries, and the maintenance pass runs on its own timer, so
    /// stragglers that arrive between two passes coalesce in a single merge of their size tier
    /// rather than pairwise. The measured 148 is the pathological reading taken by compacting to
    /// exhaustion after every single flush.</para>
    /// </summary>
    internal const int MergeSealedMinSources = 2;
    // Each source contributes one open reader and one decompressed block (~64 KB) for the
    // length of the merge — the k-way merge's only per-source cost, ~36 MB at this cap.
    private const int MergeMaxSources = 512;
    /// <summary>
    /// Events per merged file. Interruptibility is handled by the writer's per-block
    /// cancellation check, so this exists only to keep one file's block index and group
    /// directory a sane size for workloads whose events are far smaller than the stand's ~2 KB.
    /// </summary>
    private const int MergeMaxEvents = 4_000_000;
    private const int MergeWindowAttempts = 4;  // bucket re-selections per pass after an anchor skip

    /// <summary>
    /// Widths a sub-day bucket may take. Every one DIVIDES a day, which is the property that
    /// matters: ticks run from a midnight, so a width that divides a day puts a boundary on
    /// every UTC midnight and the grid stays aligned with the whole-day widths above it.
    /// </summary>
    private static readonly long[] SubDayBucketWidths =
    [
        1 * TimeSpan.TicksPerMinute,  2 * TimeSpan.TicksPerMinute,  3 * TimeSpan.TicksPerMinute,
        4 * TimeSpan.TicksPerMinute,  5 * TimeSpan.TicksPerMinute,  6 * TimeSpan.TicksPerMinute,
        10 * TimeSpan.TicksPerMinute, 12 * TimeSpan.TicksPerMinute, 15 * TimeSpan.TicksPerMinute,
        20 * TimeSpan.TicksPerMinute, 30 * TimeSpan.TicksPerMinute,
        1 * TimeSpan.TicksPerHour,  2 * TimeSpan.TicksPerHour,  3 * TimeSpan.TicksPerHour,
        4 * TimeSpan.TicksPerHour,  6 * TimeSpan.TicksPerHour,  8 * TimeSpan.TicksPerHour,
        12 * TimeSpan.TicksPerHour,
    ];

    /// <summary>
    /// Width of the expiry bucket for a level with this TTL: the largest aligned width at or
    /// below <c>Ttl / <see cref="MergeSpanTtlDivisor"/></c>.
    ///
    /// <para>The old whole-day floor made the divisor a claim the code did not keep. Debug's TTL
    /// is 3 days, so its share is 6 h — floored to a day, its rows lived 4 days instead of 3,
    /// i.e. 33 % of over-retention advertised as 8.3 %, on the level that is usually the largest
    /// on disk. Sub-day widths that divide a day give Debug its 6 h and leave every 90-day level
    /// exactly where it was (7 days, 7.8 %).</para>
    ///
    /// <para>The ladder runs down to ONE MINUTE, not to one hour. TTLs are settable at runtime,
    /// and a 1 h floor was the same hidden floor one order of magnitude down: it over-retained a
    /// 3 h level by 33 %, a 1 h level by 100 % and a 30 min level by 200 %, all while the
    /// divisor's doc comment said 8.3 %. The minute floor keeps the guarantee down to a 12-minute
    /// TTL, which is below anything a retention policy is written to mean.</para>
    /// </summary>
    internal static long MergeBucketTicks(TimeSpan ttl)
    {
        long budget = ttl.Ticks / MergeSpanTtlDivisor;
        if (budget >= TimeSpan.TicksPerDay)
            return budget / TimeSpan.TicksPerDay * TimeSpan.TicksPerDay;

        long width = SubDayBucketWidths[0];
        foreach (long candidate in SubDayBucketWidths)
            if (candidate <= budget) width = candidate;
        return width;
    }

    /// <summary>
    /// What a segment costs a merge: its uncompressed payload, which is what the target budget
    /// and the index build both scale with. Falls back to the file size for a catalog entry
    /// opened cheaply (the reader only walks the blocks when asked to).
    /// </summary>
    private static long SegmentPayloadBytes(SegmentInfo s) =>
        Math.Max(s.UncompressedBytes, s.CompressedBytes);

    /// <summary>
    /// The segment ids of the levels a flush still owns, or null when there are none: every level of a
    /// frozen tier's block (swapped, with or without its retry), and of a queued spill's (a spill file, a
    /// WAL a crash cut short, a WAL whose replay failed; a despilled tier's block stays queued until it is
    /// published). The merge planner leaves these entries alone (see <see cref="SelectMergeBatch"/>). Read
    /// under each list's lock, one at a time; off every hot path.
    ///
    /// <para>The levels an earlier run published (<see cref="QueuedSpill.PublishedLevels"/>) are owned too
    /// (round-6 review R5-M2). They are registered segments the despill never writes, and were left to
    /// merges: one that took such a level before the block's despill, followed by a stop before that despill
    /// finished, made the next start find the level gone from disk and write it again — its events twice,
    /// 30 for 20 (the round-5 reviewer's R5-5). They are served as before, and merged once the block is
    /// published, when it leaves the queue.</para>
    /// </summary>
    private HashSet<ulong>? LevelIdsAFlushOwns()
    {
        HashSet<ulong>? ids = null;
        lock (_spillQueueLock)
            foreach (var (block, _) in _spillQueue)
                AddLevels(ref ids, block);
        lock (_frozenLock)
            foreach (var (_, block) in _frozenHot)
                AddLevels(ref ids, block);   // a despilled tier's block is queued too: a set, so twice is once
        // And a block a failed startup replay left for the next start (round-6 review R5-M1): its levels
        // are the next start's to read, whatever the boot scan registered of them meanwhile.
        lock (_blocksLeftByReplay)
            foreach (var block in _blocksLeftByReplay)
                AddLevels(ref ids, block);
        return ids;

        static void AddLevels(ref HashSet<ulong>? ids, ulong block)
        {
            for (int lvl = 0; lvl < LevelSegmentSlots; lvl++)
                (ids ??= new HashSet<ulong>()).Add(block + (ulong)lvl);
        }
    }

    /// <summary>
    /// Picks the next batch: the oldest (level, expiry bucket) group that holds a mergeable run,
    /// and as many of that run's segments as one merged file affords. Null when nothing is worth
    /// merging — which is the steady state, not a failure: every bucket has either reached
    /// <see cref="MergeSealedSourceBytes"/> or holds only files no run can legally combine.
    ///
    /// <para>Two candidate sources, in strict order. A TIME-CONTIGUOUS run
    /// (<see cref="SelectMergeRun"/>) everywhere it can be found, because its output never
    /// overlaps a file it left behind; and only when that finds nothing in the whole catalog, a
    /// run inside one SIZE TIER (<see cref="SelectMergeTierRun"/>), which may overlap and is
    /// what gives a bucket of unevenly sized files a terminal state at all.</para>
    ///
    /// <para>Chosen from CATALOG METADATA alone; no file is opened, let alone decoded, until
    /// the merge itself streams it.</para>
    /// </summary>
    private List<SegmentInfo>? SelectMergeBatch()
    {
        var  policy  = _retentionStore.GetPolicy();
        long now     = DateTimeOffset.UtcNow.UtcTicks;
        long target  = _mergeTargetPayloadBytes;
        long maximal = target / 2;   // MergeSealedSourceBytes — scaled with the target, not fixed

        // Group by (level, aligned bucket start). Grouping by LEVEL rather than by TTL class
        // matters even though same-level implies same TTL: Information and Error share the
        // 90-day class, and merging them would hand the merged file back the mixed-level shape
        // whose retention the level-split flush exists to make exact.
        var  buckets  = new Dictionary<(Ameto.Core.LogLevel Level, long Start), List<SegmentInfo>>();
        bool anyKept  = !_outputsWithKeptManifest.IsEmpty;
        bool anyWait  = !_undecidedMergeOutputs.IsEmpty;
        // The catalog's snapshot first, then the blocks a flush owns: an entry a publish registered is
        // in the snapshot only once that publish holds _frozenLock, and the owners are read under it —
        // after a commit (the block unlisted, the entry final) or a rollback (the block still listed).
        var  catalog  = _segments.Values;
        var  owned    = LevelIdsAFlushOwns();
        foreach (var s in catalog)
        {
            if (_mergeSkip.Contains(SegmentKey.Of(s)) || _mergePassDeferred.Contains(SegmentKey.Of(s))) continue;
            // Not a level a flush still owns (round-5 H-C, L-19): of a frozen tier's block, swapped or
            // despilled, with or without its retry, or a queued spill's — save the levels an earlier run
            // published, which no despill writes. Such an entry is not the block's publication — the
            // boot scan registered a level a failed attempt had moved into place, or a publish is being
            // rolled back — and the block's own flush writes that level again: merged meanwhile, its
            // events were stored twice, once in the merged file.
            if (owned is not null && s.NodeId.Value == _options.NodeId.Value && owned.Contains(s.Id.Value)) continue;
            // Not while its manifest waits for a held source: see _outputsWithKeptManifest.
            if (anyKept && _outputsWithKeptManifest.ContainsKey(s.FilePath)) continue;
            // Nor inside the span of an output whose verdict is not carried out yet: see _undecidedMergeOutputs.
            if (anyWait && OverlapsUndecidedMergeOutput(s)) continue;
            // A replicated peer's segment is a merge candidate here, the same as a local one, and
            // MergeToCold stamps its output with THIS node's id — so merging one drops the
            // provenance that SegmentInfo.NodeId carried, and a later re-push of the same (node, id)
            // is no longer recognised as already held: its events land a second time, permanently,
            // since nothing on this node can ever match the re-pushed pair against the merged copy.
            //
            // Wholly independent of the catalog key, and measured that way: a fixture with no
            // local segment at all — hence no collision to win or lose — reproduces it identically
            // on the single-keyspace build, at 12 events where 8 exist. EVERY replicated segment
            // is exposed, not only one whose id happens to clash, so an id-keyed catalog does not
            // narrow it and this key does not widen it.
            //
            // Left as-is deliberately: excluding foreign segments would strand a peer's small
            // files uncompacted on this node forever, and the honest repair is a durable
            // consumed-(node, id) record that ImportSegment consults — which needs a lifetime
            // rule of its own (when may a pair be forgotten? retention deletes the merged output
            // eventually, and a re-push after that is legitimate again), so it belongs to how
            // cluster mode is meant to work overall rather than to a rider on the key change.

            // A maximal segment is done — it is the OUTPUT of this policy, not an input to it.
            if (SegmentPayloadBytes(s) >= maximal) continue;

            long width = MergeBucketTicks(policy.GetTtl(s.MinLevel));
            long start = s.MaxTimestampTicks / width * width;

            var key = (Level: s.MinLevel, Start: start);
            if (!buckets.TryGetValue(key, out var list)) buckets[key] = list = new List<SegmentInfo>(8);
            list.Add(s);
        }
        if (buckets.Count == 0) return null;

        // Oldest bucket first, so the settled past consolidates and then stays consolidated.
        var keys = new List<(Ameto.Core.LogLevel Level, long Start)>(buckets.Keys);
        keys.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : ((byte)a.Level).CompareTo((byte)b.Level));

        foreach (var key in keys)
        {
            var  list  = buckets[key];
            if (list.Count < 2) continue;

            // Oldest first, so a run is a time-contiguous slice of the bucket. A bucket too big
            // for one file has to be cut somehow, and cutting it by time is what makes the
            // pieces useful: files that partition their bucket prune by window and expire in
            // sequence, where files that interleave it all span the whole bucket, are all opened
            // by every query into it, and all carry the bucket's newest timestamp — so its
            // oldest events over-retain by the full bucket width instead of by one file's share
            // of it. Measured on the stand shape at 1/16 (see DayBucketCompactionProbe): 5.72 d
            // of span per Information file when the batch was picked smallest-first, 1.6 d when
            // picked oldest-first.
            list.Sort(static (a, b) => a.MinTimestampTicks.CompareTo(b.MinTimestampTicks));

            var run = SelectMergeRun(list, MinSourcesFor(key, policy, now), target, maximal);
            if (run is not null) return run;
        }

        // NOTHING in the whole catalog can be merged without stepping over a source. Only now is
        // the overlap worth it: group each bucket by size tier and take a run inside one tier.
        // Second loop rather than second branch, so a bucket that can still be compacted
        // cleanly is ALWAYS preferred over one that cannot — the fallback fires at what would
        // otherwise be a permanent fixpoint, which is the only place its cost is the lesser one.
        foreach (var key in keys)
        {
            var list = buckets[key];        // already sorted by Min above
            if (list.Count < 2) continue;

            var run = SelectMergeTierRun(list, MinSourcesFor(key, policy, now), target, maximal);
            if (run is not null) return run;
        }
        return null;

        // A bucket past its window plus a grace needs only a pair: nothing more is coming that
        // could make a bigger batch, so waiting for the open fanout would strand what is there.
        static int MinSourcesFor((Ameto.Core.LogLevel Level, long Start) key, RetentionPolicy policy, long now)
        {
            long width = MergeBucketTicks(policy.GetTtl(key.Level));
            return now - (key.Start + width) >= MergeSealGraceTicks(width)
                ? MergeSealedMinSources
                : MergeMinSources;
        }
    }

    /// <summary>
    /// The first time-contiguous run in <paramref name="byTime"/> that is worth rewriting, or
    /// null if the bucket holds none.
    ///
    /// <para>A run is grown from each start in turn and STOPS at the first file it cannot take —
    /// it never steps over one. Skipping was the previous behaviour and it broke the property
    /// the oldest-first ordering exists to give: the merged file spanned right across the source
    /// it had skipped, so the two overlapped and every query into that window opened both.</para>
    ///
    /// <para>Three conditions decide whether the run is worth it, and each answers a measured
    /// failure:</para>
    /// <list type="bullet">
    /// <item>SIZE SPREAD — the run's largest may be at most <see cref="MergeRunSizeRatio"/>×
    ///       its smallest. Without it a single late row was admissible beside the bucket's
    ///       collapsed file (5 stragglers ⇒ 5 merges, 7151 KB written, cost never decaying).</item>
    /// <item>GROWTH — the rest of the run must add up to at least
    ///       1/<see cref="MergeGrowthFactor"/> of its largest member, so a merge always makes
    ///       real progress up the size ladder and a big file is only rewritten when a comparable
    ///       amount of new data has arrived to pay for it.</item>
    /// <item>FANOUT — <paramref name="minSources"/> files, OR a payload that already fills the
    ///       target. The fallback is not a loophole, it is the fix for a stall: the count used to
    ///       be tested AFTER the payload budget had truncated the batch, so an open bucket whose
    ///       files had grown past target/8 could never assemble a legal batch again (measured: 40
    ///       segments, 0 merges). A run that fills the target produces a MAXIMAL file, which is
    ///       the last rewrite those bytes will ever get — always worth doing.</item>
    /// </list>
    /// </summary>
    internal static List<SegmentInfo>? SelectMergeRun(
        List<SegmentInfo> byTime, int minSources, long target, long maximal)
    {
        // ONE scratch list for the whole scan. Every start index has to be tried — a run that
        // stops at j says nothing about the starts inside (start, j): with payloads [1, 4, 16]
        // the run from 0 is [1, 4] because 16 > 1 × ratio, while the run from 1 is the legal
        // [4, 16] — so the O(n²) walk is load-bearing and stays. Allocating a list per attempt
        // made it O(n²) GARBAGE as well: measured 5.5 MB and 2.4 ms per planner pass at 1600
        // files in one bucket, every pass returning null. The list escapes on exactly one path,
        // and the method allocates a fresh one per call, so the caller owns what it gets.
        //
        // The n that O(n²) is quadratic in is BOUNDED, which is why it needs no memoisation on
        // top: a bucket only survives a pass with files left over if every tier of it holds
        // fewer than minSources (3 same-tier files always satisfy growth), so at fixpoint a
        // (level, bucket) group holds under minSources × 32 files whatever arrives — 224 in an
        // open bucket, 64 in a sealed one. Thousands of stuck files in one group was a symptom
        // of the stranding bug, not a state the planner can now reach.
        var run = new List<SegmentInfo>(Math.Min(byTime.Count, MergeMaxSources));

        for (int start = 0; start + 1 < byTime.Count; start++)
        {
            run.Clear();
            long payload = 0, events = 0, runMin = long.MaxValue, runMax = 0;

            for (int i = start; i < byTime.Count && run.Count < MergeMaxSources; i++)
            {
                var  s = byTime[i];
                long p = Math.Max(1, SegmentPayloadBytes(s));
                long lo = Math.Min(runMin, p), hi = Math.Max(runMax, p);
                if (run.Count > 0 && (hi > lo * MergeRunSizeRatio ||
                                      payload + p > target ||
                                      events + s.EventCount > MergeMaxEvents)) break;

                run.Add(s);
                payload += p;
                events  += s.EventCount;
                runMin = lo; runMax = hi;
            }

            if (run.Count < 2) continue;
            if (payload - runMax < runMax / MergeGrowthFactor) continue;
            if (run.Count < minSources && payload < maximal) continue;
            return run;
        }
        return null;
    }

    /// <summary>
    /// The fallback: the first run worth rewriting among the files of ONE SIZE TIER, or null.
    ///
    /// <para>Time-contiguity across the whole bucket is what
    /// <see cref="SelectMergeRun"/> gives up here, and only here. A file whose time-neighbours
    /// are all more than <see cref="MergeRunSizeRatio"/> away in size is unmergeable under the
    /// contiguous rule — it cannot even reach a file of its own exact size, because the run
    /// would have to step over the neighbour — and a producer whose volume swings between
    /// adjacent flushes builds that shape by itself. MEASURED at 30b0d93: 240 flushes
    /// alternating 200 and 40 events into a bucket sealed 30 days ago left 240 files and 0
    /// merges, at fixpoint; six byte-identical 172 B files in one bucket refused to coalesce
    /// because a 244 KB file sat between each pair in time order.</para>
    ///
    /// <para>Grouping by tier restores the property the size rule was supposed to have: files
    /// of a size merge with files of that size. The three conditions are unchanged — the tier
    /// simply satisfies the spread one by construction — and the run inside a tier is still
    /// time-contiguous WITHIN the tier, so the pieces of an over-large tier still partition it.
    /// Smallest tier first: it is the cheapest progress per file removed, and it is what lets a
    /// straggler ladder coalesce among itself while the bucket's collapsed file, several tiers
    /// up, is never a partner for it.</para>
    /// </summary>
    internal static List<SegmentInfo>? SelectMergeTierRun(
        List<SegmentInfo> byTime, int minSources, long target, long maximal)
    {
        int lowest = int.MaxValue, highest = int.MinValue;
        foreach (var s in byTime)
        {
            int t = SizeTier(SegmentPayloadBytes(s));
            if (t < lowest)  lowest  = t;
            if (t > highest) highest = t;
        }
        if (lowest == highest) return null;   // one tier ⇒ SelectMergeRun already saw this list

        var tier = new List<SegmentInfo>(byTime.Count);
        for (int t = lowest; t <= highest; t++)
        {
            tier.Clear();
            foreach (var s in byTime)
                if (SizeTier(SegmentPayloadBytes(s)) == t) tier.Add(s);
            if (tier.Count < 2) continue;

            // byTime is ordered by Min, so tier is too: the run is still oldest-first.
            var run = SelectMergeRun(tier, minSources, target, maximal);
            if (run is not null) return run;
        }
        return null;
    }

    /// <summary>
    /// Merges one batch of small, time-adjacent cold segments into a single large segment by
    /// STREAMING them: the sources are read as sorted event streams, merged with a heap on
    /// (timestamp, id) and written straight through <see cref="SegmentWriter"/>, preserving
    /// event ids, timestamps and raw property/exception payloads.
    ///
    /// <para>Nothing is materialised. The previous shape — read every source with
    /// <c>ReadAllRaw</c>, copy the batch into a <see cref="HotTierSegment"/>, index it whole —
    /// peaked at ~3× the batch, which is why the batch had to be capped at 32 MB and why the
    /// tier's fixed chunk geometry excluded dense segments from compaction entirely.</para>
    ///
    /// <para>The batch comes from <see cref="SelectMergeBatch"/>: a time-contiguous run of
    /// similarly-sized files inside one (level, expiry bucket) group. Level purity keeps expiry
    /// exact — expiry is <c>MaxTimestamp + Ttl(MinLevel)</c>, and merging a 3-day Debug segment
    /// into a 90-day one would either delete its neighbours early or keep the Debug rows 30×
    /// longer — while the size run is what lets the sweep FINISH: every merge multiplies its
    /// sources' size, so a file reaches <see cref="MergeSealedSourceBytes"/> after a bounded
    /// number of rewrites and then leaves the candidate set for good.</para>
    ///
    /// <para>Crash-safe, and the ORDER is the proof. A manifest listing the source files is
    /// written first; the merged file is built at <c>.seg.tmp</c> (which the startup scan
    /// deletes) and only then moved to a name the catalog can see; after that the catalog swaps
    /// it in for the sources in one step and the source files are deleted
    /// (<see cref="CommitMerge"/>); the manifest is dropped only once every one of them is
    /// confirmed gone. So a merged file never exists beside its un-deleted sources without a
    /// manifest naming them,
    /// and a manifest never names sources that are not already duplicated. Recovery reads both
    /// halves: merged file present ⇒ finish deleting, absent ⇒ the merge never committed.</para>
    ///
    /// <para>One at a time, under the merge gate (<see cref="_mergeGate"/>): a call that finds a
    /// merge or a maintenance pass running merges nothing and returns
    /// <see cref="MergeOutcome.Busy"/>, since it would pick the very batch the running one is
    /// merging — and so does a call made before the boot catalog scan has finished.</para>
    /// </summary>
    internal Task<MergeOutcome> MergeSmallSegmentsOnceAsync(CancellationToken ct) =>
        TryEnterMergeGate() ? MergeUnderGateAsync(ct) : BusyOutcome;

    /// <summary>
    /// <see cref="MergeSmallSegmentsOnceAsync"/> for a caller that only asks whether a batch was
    /// merged. False folds "nothing to merge" and <see cref="MergeOutcome.Busy"/> together, so a
    /// caller that runs merges to a fixpoint, or reads false as "the pass ran", asks for the
    /// outcome instead.
    ///
    /// <para>It waits for the boot catalog scan first (a fault counts as finished), rather than
    /// answer false for a load still running: a caller asking only "merged?" cannot act on Busy,
    /// and the tests that call it — seventy-odd sites — merge straight after building an engine,
    /// where Busy would be a race against the engine's own background scan.</para>
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder<>))]
    internal async Task<bool> TryMergeSmallSegmentsOnceAsync(CancellationToken ct)
    {
        await _catalogLoad.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return await MergeSmallSegmentsOnceAsync(ct).ConfigureAwait(false) == MergeOutcome.Merged;
    }

    /// <summary>
    /// One merge batch, entered with the merge gate taken; lets go of it when the batch ends, however it ends.
    ///
    /// <para>Boxed first (round-5 review L-16). Its first real suspension was its await of the batch, and a
    /// box that could not be allocated there skipped the finally that lets go of the gate — while the batch
    /// ran on: the gate stayed taken for the life of the process, every later pass and merge Busy, and
    /// compaction stopped without a word. A failure at the yield runs its catch, which lets go of the gate
    /// before any batch has begun.</para>
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder<>))]
    private async Task<MergeOutcome> MergeUnderGateAsync(CancellationToken ct)
    {
        try { await Task.Yield(); }
        catch
        {
            Volatile.Write(ref _mergeGate, 0);
            throw;
        }
        try { return await MergeOneBatchAsync(ct).ConfigureAwait(false) ? MergeOutcome.Merged : MergeOutcome.NothingToMerge; }
        finally { Volatile.Write(ref _mergeGate, 0); }
    }

    /// <summary>
    /// The body of <see cref="MergeSmallSegmentsOnceAsync"/>: true when a batch was merged; the caller holds the merge gate.
    ///
    /// <para>Its waits are the two polls (round 7): the manifest is written and the merge streamed in this frame, and
    /// each poll's catch gives back what the frame holds there. Built with the owner builder, whose registrations on a
    /// task are made again when they run out of memory.</para>
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder<>))]
    private async Task<bool> MergeOneBatchAsync(CancellationToken ct)
    {
        // Never produce index-less segments: the builder is wired by a hosted
        // service shortly after startup — if it isn't there yet, just wait.
        if (IndexSinkFactory is null && !_allowIndexlessMerge) return false;

        // A skipped bucket used to burn the whole maintenance pause (600 s) on a
        // single discarded anchor. Skips are rare — what remains is unreadable or
        // empty segments — so when one happens, re-select immediately. Bounded and
        // livelock-free: every failed attempt either quarantines (corruption) or defers its
        // anchor for the rest of THIS pass, so the candidate set strictly shrinks within the
        // window loop either way. The deferral set is cleared at the top of the pass.
        _mergePassDeferred.Clear();

        // Prune bookkeeping for segments that no longer exist. Retention deletes catalog
        // entries from its own threads, so the delete site cannot touch these two non-
        // thread-safe collections; this is the one place that runs on the maintenance
        // thread alone. Without it, a segment that expired carrying strikes — or sitting
        // in the skip-list — left its key there for the life of the process. _segments is
        // a ConcurrentDictionary, safe to read from any thread; Dictionary and HashSet
        // both permit Remove during their own enumeration.
        foreach (var stale in _mergeDeferStrikes)
            if (!_segments.ContainsKey(stale.Key))
                _mergeDeferStrikes.Remove(stale.Key);
        foreach (var stale in _mergeSkip)
            if (!_segments.ContainsKey(stale))
                _mergeSkip.Remove(stale);

        List<SegmentInfo>?   consumed = null;
        List<SegmentReader>? readers  = null;
        for (int attempt = 0; attempt < MergeWindowAttempts && consumed is null; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            // Recomputed per attempt: _mergeSkip may have grown.
            var sources = SelectMergeBatch();
            if (sources is null) return false;

            // Open every source BEFORE anything is written. An unreadable file is skip-listed
            // individually — a persistently corrupt segment would otherwise be re-selected by
            // every future pass — and the batch continues with what opened, exactly as the
            // read-everything planner did. Discovering it after the manifest is on disk would
            // mean unwinding published state instead of simply choosing a different window.
            var opened = new List<SegmentReader>(sources.Count);
            var usable = new List<SegmentInfo>(sources.Count);
            long usableEvents = 0;
            foreach (var seg in sources)
            {
                try
                {
                    opened.Add(SegmentReader.Open(seg.FilePath));
                    usable.Add(seg);
                    usableEvents += seg.EventCount;
                }
                catch (Exception ex)
                {
                    // Quarantine is for corruption -- a property of the bytes, which will not
                    // heal. Anything else is circumstance: a file mid-rename inside an import's
                    // publish window, a share violation from a concurrent reader. Those keep
                    // their place and are retried next pass -- the same rule the streaming merge
                    // applies to a source that fails mid-stream.
                    if (IsSourceCorruption(ex))
                    {
                        _mergeSkip.Add(SegmentKey.Of(seg));
                        _logger.LogWarning(ex, "Merge: quarantining corrupt segment {File}", seg.FilePath);
                    }
                    else
                        // Debug, not Warning: this repeats every pass until the circumstance
                        // clears, and the maintenance loop walks every 15 seconds -- the old
                        // line warned exactly once because the skip-list also stopped the
                        // reselection, and a Warning that fires forever drowns what it carries.
                        // There is no retry limit, deliberately: the skip-list is the only
                        // permanent exclusion state, and it is reserved for what will not heal.
                        _logger.LogDebug(ex, "Merge: segment {File} failed to open -- kept for the next pass", seg.FilePath);
                }
            }

            // Anti-stall: a bucket whose anchor can't produce even a 2-segment batch would be
            // re-selected forever — defer the anchor for the pass, and escalate to the
            // skip-list after MergeDeferEscalationPasses (the branch below tells the story).
            // Debug, not Warning: this is the planner's EXPECTED outcome whenever there is
            // simply nothing to merge (a day's log carried 54 of these, every anchor
            // different) — at WRN it drowns the signal it was meant to be.
            if (usable.Count < 2 || usableEvents == 0)
            {
                foreach (var r in opened) r.Dispose();
                // Deferred for the PASS, with an escalation counter. Deferral alone fixed one
                // broken bucket and moved the stall to the window threshold: each broken bucket
                // still ate a re-selection attempt every pass, so MergeWindowAttempts of them
                // starved everything behind. A bucket deferred MergeDeferEscalationPasses
                // passes in a row is not blinking -- it joins the skip-list, stops costing
                // attempts, and says so at Warning once. (Its first replacement, a batch-wide
                // "was anything transient" flag, excluded nothing on FileNotFound and one
                // operator-deleted file stalled the whole catalog; permanent quarantine before
                // that made a mid-rename blink permanent. This is the middle both rounds were
                // reaching for.) Corruption is already in the skip-list from the loop above.
                var anchorKey = SegmentKey.Of(sources[0]);
                int strikes = _mergeDeferStrikes.GetValueOrDefault(anchorKey) + 1;
                if (strikes >= MergeDeferEscalationPasses)
                {
                    _mergeDeferStrikes.Remove(anchorKey);
                    _mergeSkip.Add(anchorKey);
                    _logger.LogWarning(
                        "Merge: bucket anchored at {File} has failed to assemble a batch for {Passes} passes — " +
                        "anchor skip-listed until restart so it stops costing re-selection attempts",
                        Path.GetFileName(sources[0].FilePath), strikes);
                }
                else
                    _mergeDeferStrikes[anchorKey] = strikes;
                _mergePassDeferred.Add(anchorKey);
                _logger.LogDebug("Merge: bucket anchored at {File} yields no usable batch — anchor skipped",
                    Path.GetFileName(sources[0].FilePath));
                continue;
            }
            consumed = usable;
            readers  = opened;
        }
        if (consumed is null || readers is null) return false;

        // Reserve a segment id from the same allocator the flush path uses. Safe now only
        // because the live WAL holds a RESERVED block (see _walSegId): the allocator is
        // already past it, so a merged file can never be handed the id a WAL is named from.
        //
        // The flush lock is no longer what makes the reservation atomic — AllocateSegmentId
        // holds _segIdLock for that, and has to, because the import path cannot take a
        // SemaphoreSlim. It is still taken here because this await is the one cancellable step
        // between opening the sources and taking ownership of them, and losing that would leak
        // mapped views on shutdown (see the catch).
        ulong reserved;
        try
        {
            // Never queued in the lock (OwnerPoll; round-5 M-B): a queued waiter whose wait ran out of
            // memory after it was linked was granted the lock by the next release — no swap, despill or
            // merge ever again.
            ct.ThrowIfCancellationRequested();
            for (int pause = 1; !_flushLock.Wait(0); )
                await OwnerPoll(_flushLock, ref pause, 0, ct).ConfigureAwait(false);
        }
        catch
        {
            // Unguarded, shutdown left up to MergeMaxSources mapped views alive for the life of
            // the process — and on Windows a mapped file cannot be unlinked, so those segments
            // could then be neither compacted nor expired.
            foreach (var r in readers) r.Dispose();
            throw;
        }
        try { reserved = AllocateSegmentId(); }
        finally { ReleaseFlushLock(); }

        var  segId        = new SegmentId(reserved);
        long expectEvents = 0, minTs = long.MaxValue, maxTs = long.MinValue;
        foreach (var s in consumed)
        {
            expectEvents += s.EventCount;
            if (s.MinTimestampTicks < minTs) minTs = s.MinTimestampTicks;
            if (s.MaxTimestampTicks > maxTs) maxTs = s.MaxTimestampTicks;
        }
        var segPath = Path.Combine(_segDir, $"{_options.NodeId.Value}-{segId.Value}-{minTs}-{maxTs}.seg");
        string manifestPath = segPath + ".mergemanifest";

        // ── MANIFEST FIRST. The merged segment only becomes visible to the catalog when it
        //    is MOVED to segPath, and that move happens after this line — so at no instant
        //    does a .seg exist on disk whose sources are still there without a manifest
        //    naming them. Recovery reads it both ways: manifest without the merged file =
        //    a merge that never committed (drop the manifest, the sources are untouched);
        //    manifest WITH it = the sources are already duplicated (finish deleting them).
        //    Writing it after publication, as this did before, left a window where a crash
        //    resurrected every source alongside the merged file — duplicate events, forever.
        //    Written THROUGH to the platter, for the same reason the merged file is: the whole
        //    protocol is an ordering between this file and a set of unlinks, and an ordering
        //    only the page cache observes does not survive a power loss.
        //    Written in this frame (round 7): its writes were awaited, and a registration of one of those awaits
        //    that ran out of memory skipped the usings' disposal — the manifest held open, so its delete below failed.
        try
        {
            using (var mf = new FileStream(manifestPath, FileMode.Create, FileAccess.Write, FileShare.None,
                                           4096, FileOptions.WriteThrough))
            using (var mw = new StreamWriter(mf))
            {
                foreach (var s in consumed) mw.WriteLine(Path.GetFileName(s.FilePath));
                mw.Flush();
                mf.Flush(flushToDisk: true);
            }
        }
        catch
        {
            // The readers were opened by the planner; MergeToCold takes ownership of them
            // and it is never reached from here.
            foreach (var r in readers) r.Dispose();
            try { File.Delete(manifestPath); } catch { }
            throw;
        }

        // Take a flush slot for the heavy phase: a merge runs the SAME index build +
        // compress + write pipeline as an ingest flush. Running it outside _flushConcurrency
        // meant the ceiling logged at startup (width × per-flush managed) was not the
        // ceiling actually enforced. _flushSlots is deliberately NOT taken — that gate is
        // the ingest back-pressure signal, and parking compaction behind it would let
        // sustained ingest starve the sweep that keeps the segment count down.
        SegmentInfo info;
        try
        {
            ct.ThrowIfCancellationRequested();
            for (int pause = 1; !_flushConcurrency.Wait(0); )   // never queued in it (OwnerPoll; round-5 M-B)
                await OwnerPoll(_flushConcurrency, ref pause, 0, ct).ConfigureAwait(false);
        }
        catch
        {
            foreach (var r in readers) r.Dispose();
            try { File.Delete(manifestPath); } catch { }
            throw;
        }
        // The merge runs in this frame (MergeToCold), and the permit goes back by plain code and in the catches, not in
        // a finally (round 7; see TryFlushAsync's heavy phase): nothing of the merge runs on when this method goes on.
        try
        {
            _beforeMergeStream?.Invoke();
            info = MergeToCold(readers, segId, segPath, expectEvents, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ReleaseHeavyPermit();
            // Shutdown is not a verdict on the batch. Swept up with everything else it logged a
            // WARNING on every single stop, swallowed the cancellation the maintenance loop
            // stops on, and quarantined the window — so the segments a clean restart had every
            // reason to merge first were the ones it then refused to look at.
            foreach (var r in readers) r.Dispose();
            try { File.Delete(manifestPath); } catch { /* recovery drops it anyway */ }
            throw;
        }
        catch (Exception ex)
        {
            ReleaseHeavyPermit();
            // Nothing has been deleted and the merged file never reached segPath, so the only
            // state to undo is the manifest.
            //
            // Skip-listing is QUARANTINE and it lasts until the process restarts, so it belongs
            // to a batch that CANNOT be merged, not to one that could not be merged now. Corrupt
            // sources are the first kind: the stream fails the same way on every future pass,
            // and because the merge reads all of them interleaved there is no telling which file
            // is the bad one, so the window goes as a whole. A disk that filled up or a network
            // volume that blinked is the second: retiring up to MergeMaxSources segments over a
            // condition that clears itself would end compaction for that bucket for the life of
            // the process, and the small-file backlog those segments form is the exact thing the
            // sweep exists to remove. Left in the candidate set, the next pass simply retries.
            //
            // Disposing here as well as in the merge is deliberate, and it is the same discipline
            // the two waits above follow: every exit from this method that does not publish closes
            // them. Dispose is idempotent, and MergeToCold has ended by now: it runs in this frame.
            foreach (var r in readers) r.Dispose();
            if (IsSourceCorruption(ex))
            {
                foreach (var s in consumed) _mergeSkip.Add(SegmentKey.Of(s));
                _logger.LogWarning(ex,
                    "Merge: {Count} source(s) unreadable while streaming — sources left intact, batch skip-listed until restart",
                    consumed.Count);
            }
            else
            {
                // Debug for the same reason the planner's open loop speaks at Debug on a retry:
                // this repeats every maintenance pass until the circumstance clears, and there
                // is no retry limit here -- the skip-list is the only PERMANENT exclusion
                // state, reserved for corruption and for anchors that struck out (see
                // _mergeDeferStrikes). A Warning here fired on every pass, which is the exact
                // noise this change-set claims to have removed.
                _logger.LogDebug(ex,
                    "Merge: aborted while streaming {Count} source(s) — sources left intact, batch retried next pass",
                    consumed.Count);
            }
            try { File.Delete(manifestPath); } catch { /* recovery drops it anyway */ }
            return false;
        }
        ReleaseHeavyPermit();

        var outputKey  = SegmentKey.Of(info);
        var sourceKeys = new SegmentKey[consumed.Count];
        for (int i = 0; i < sourceKeys.Length; i++)
        {
            sourceKeys[i] = SegmentKey.Of(consumed[i]);
            _mergeDeferStrikes.Remove(sourceKeys[i]);
            // Every source BEFORE the swap takes any of them out, so a header scan that finds an
            // entry gone finds its record too, and calls the count it gives a floor rather than
            // presenting it as complete: the source's events are in the output, which a scan
            // already running does not list. Retention deletes are not recorded; their events
            // are gone.
            RecordMergedAwaySegment(sourceKeys[i], outputKey);
        }
        _beforeMergeSwap?.Invoke();
        CommitMerge(info, sourceKeys);

        // Drop the manifest only when every source file is confirmed gone. A
        // source held open by an in-flight query survives File.Delete — the
        // manifest then stays behind and the recovery sweep (each maintenance
        // iteration + startup) finishes the deletion once the reader closes.
        // Deleting it unconditionally would resurrect those files as
        // duplicate segments after a restart.
        //
        // Information, not Warning: it is not a fault. A query pins every segment of its window
        // for its whole run (#114), so on Windows a merge that lands under a query over its
        // window ALWAYS finds sources held, on a perfectly healthy server; the parked retry
        // deletes them once the query ends, and is what warns if one outlives its window.
        //
        // Gone as the file system says it (Look; round-6 review R5-M6's class): File.Exists answered false
        // for a source it could not look at as well, and the manifest went while that source was still on
        // disk — the next start served it beside the output, its events twice.
        int notGone = 0;
        foreach (var s in consumed)
            if (Look(s.FilePath) != Presence.Gone) notGone++;
        if (notGone == 0)
            try { File.Delete(manifestPath); } catch { /* re-processed harmlessly later */ }
        else
        {
            // Out of the planner while the manifest waits, or a merge of this output would leave
            // the manifest naming an output that is gone (see _outputsWithKeptManifest).
            _outputsWithKeptManifest.TryAdd(segPath, 0);
            _logger.LogInformation(
                "Merge: {Count} source file(s) still held open, or not to be looked at — manifest kept for the recovery sweep",
                notGone);
        }

        _logger.LogInformation(
            "Merged {Sources} small segments ({Events} events) into {File} ({Mb:F1} MB)",
            consumed.Count, info.EventCount, Path.GetFileName(segPath), info.CompressedBytes / 1048576.0);
        return true;
    }

    /// <summary>
    /// A merge's commit: the output goes into the catalog and its sources come out of it as ONE
    /// catalog generation (<see cref="SegmentCatalog.Swap"/>), and only then are the source files
    /// unlinked.
    ///
    /// <para>The order it replaces — publish the output, then delete the sources one by one —
    /// left the catalog holding the output AND its sources from the publish until the last
    /// delete, and every reader that listed it there counted the batch twice: every query, the
    /// live tail, <c>/api/events/counts</c>, <c>ListSegments</c> (#85). A file on disk that no
    /// entry names is served by nobody, so the unlinks can come after the swap.</para>
    ///
    /// <para>The swap is made under <c>_importLock</c> and <see cref="_scanDeleteGate"/>, the two
    /// locks <see cref="DeleteSegmentAsync"/> takes, and for the same reasons: an import publishes
    /// its entry before it lands its file, and the boot catalog scan must find each source either
    /// still named, or gone from the catalog with its path recorded for it or parked. So each
    /// removed source is recorded AND PARKED in the same hold, whatever the pending-delete cap
    /// says (<see cref="ParkMergeSourceGuards"/>): the park is what keeps a scan that starts after
    /// the hold off a file still on disk (its own merge recovery leaves a parked source to its
    /// retry).</para>
    ///
    /// <para>The unlinks come after, outside that hold, one file per take of <c>_importLock</c>
    /// (<see cref="SettleMergedSources"/>). Held across all of them, the commit made every import
    /// (a replication POST), every retention delete and every header scan that met a missing file
    /// (<see cref="OpenForHeaderScan"/>) wait for up to <see cref="MergeMaxSources"/> unlinks —
    /// seconds on NTFS with an on-access scanner, every 15 s while a backlog drains.</para>
    ///
    /// <para>A source the swap finds already gone (retention removed it after the planner read
    /// the catalog) is left alone: its file is the remover's, unlinked or parked by it.</para>
    /// </summary>
    private void CommitMerge(SegmentInfo output, SegmentKey[] sources)
    {
        var          removed = new SegmentInfo?[sources.Length];
        var          paths   = new string?[sources.Length];
        var          guarded = new bool[sources.Length];
        SegmentInfo? displaced;

        lock (_importLock)
        lock (_scanDeleteGate)
        {
            displaced = _segments.Swap(output, sources, removed);
            PublishMergedAwayMark();

            for (int i = 0; i < removed.Length; i++)
            {
                if (removed[i] is not { } gone) continue;
                ForgetRemovedSegment(sources[i], gone.FilePath);
                paths[i] = gone.FilePath;
            }
            ParkMergeSourceGuards(sources, paths, guarded);
        }

        try
        {
            if (displaced is not null && !IsTheSameSegment(displaced, output))
                LogDisplacedLocalSegment(output, displaced);

            _afterMergeSwap?.Invoke();

            SettleMergedSources(sources, paths, guarded);
        }
        finally
        {
            // Whatever was not tried stays parked as an ordinary parked delete, retried by the
            // background loop, the passes and shutdown, and from here on counts toward the cap.
            ReleaseUntriedMergeGuards(guarded);
        }
    }

    /// <summary>
    /// Parks each path in <paramref name="paths"/> (null: nothing to park) under its key, as the
    /// catalog scan's guard until <see cref="SettleMergedSources"/> tries its unlink, and marks in
    /// <paramref name="guarded"/> the parks it made. For a merge's commit and for merge recovery
    /// (<see cref="RecoverInterruptedMerges"/>); the caller holds <c>_importLock</c> and
    /// <see cref="_scanDeleteGate"/>, as every add to the set does.
    ///
    /// <para>Past <see cref="PendingSegmentDeleteCap"/> too: such a park is not a failed delete
    /// waiting for a retry but the scan's guard until the unlink, and the cap is applied to what
    /// is still parked once that has been tried. Until then the parks are counted out of the cap
    /// check a failed delete meets (<see cref="ParkSegmentDelete"/>): a retention delete landing
    /// between two of the unlinks must not find the set "full" of guards and give up on its
    /// file.</para>
    /// </summary>
    private void ParkMergeSourceGuards(SegmentKey[] keys, string?[] paths, bool[] guarded)
    {
        long parkedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        int  guards   = 0;
        for (int i = 0; i < paths.Length; i++)
        {
            if (paths[i] is not { } path) continue;
            if (_pendingSegmentDeletes.TryAdd(path, new PendingSegmentDelete(keys[i], parkedAt)))
            {
                guarded[i] = true;
                guards++;
            }
        }
        Interlocked.Add(ref _mergeGuardParks, guards);
    }

    /// <summary>
    /// Takes the guards <see cref="SettleMergedSources"/> never got to — a commit or a recovery
    /// that threw before its unlinks — out of <see cref="_mergeGuardParks"/>. They stay parked as
    /// ordinary parked deletes, and count toward the cap from here on.
    /// </summary>
    private void ReleaseUntriedMergeGuards(bool[] guarded)
    {
        int untried = 0;
        foreach (bool g in guarded)
            if (g) untried++;
        if (untried != 0) Interlocked.Add(ref _mergeGuardParks, -untried);
    }

    /// <summary>
    /// Guard parks (<see cref="ParkMergeSourceGuards"/>) whose unlink has not been tried yet.
    /// Merges and merge recovery do not overlap — a pass runs its recovery under the merge gate,
    /// and the catalog scan runs its own before the gate opens — so they are one batch's.
    /// <see cref="ParkSegmentDelete"/> leaves them out of its cap check. Raised under
    /// <c>_importLock</c> and <see cref="_scanDeleteGate"/> with the parks, lowered without them as
    /// each is tried, and by exactly the guards a holder made, so a scan a test runs by hand inside
    /// a commit cannot clobber the commit's count: read between an attempt's unpark and its
    /// decrement, the check is lenient by one — the cap is a bound on retries, not a count
    /// anything depends on.
    /// </summary>
    private int _mergeGuardParks;

    /// <summary>
    /// Unlinks the sources <see cref="ParkMergeSourceGuards"/> parked — a merge's commit, or merge
    /// recovery for a crashed merge — each through <see cref="TryCompletePendingSegmentDelete"/>:
    /// under <c>_importLock</c> for that one file, re-checking that no entry names the path again
    /// (a re-push of a replicated source may have landed there since), and recording the path for
    /// a running catalog scan before it leaves the park. <paramref name="paths"/> is cleared for
    /// each path this settles; what is left in it was not unlinked: still parked, or let go past
    /// the cap.
    ///
    /// <para>A source that cannot be unlinked yet — on Windows, a query still maps it — stays
    /// parked for the background retry, as a failed delete does, and the manifest keeps it for
    /// the recovery sweep as well. Only up to <see cref="PendingSegmentDeleteCap"/>: past it, a
    /// path is let go as a failed delete past the cap is (logged, left on disk, the park's record
    /// handed to a running scan), and the recovery sweep retries it from the manifest. The park
    /// went past the cap only for the moment between its hold and this attempt, and those
    /// guard parks do not count against a failed delete's park in the meantime
    /// (<see cref="_mergeGuardParks"/>).</para>
    /// </summary>
    private void SettleMergedSources(SegmentKey[] keys, string?[] paths, bool[] guarded)
    {
        bool anyLeft = false;
        for (int i = 0; i < paths.Length; i++)
        {
            if (paths[i] is not { } path) continue;
            if (TryCompletePendingSegmentDelete(path)) paths[i] = null;
            else anyLeft = true;
            if (guarded[i])
            {
                guarded[i] = false;
                Interlocked.Decrement(ref _mergeGuardParks);
            }
        }
        if (!anyLeft) return;

        lock (_importLock)
        lock (_scanDeleteGate)
        {
            for (int i = 0; i < paths.Length && _pendingSegmentDeletes.Count > PendingSegmentDeleteCap; i++)
            {
                if (paths[i] is not { } path) continue;
                if (!_pendingSegmentDeletes.TryGetValue(path, out var pending) || pending.Key != keys[i]) continue;
                _deletedDuringCatalogScan?.Add(path);
                Unpark(path);
                LogNotRetried(path, error: null);
            }
        }
        EnsureSegmentDeleteRetryLoop();
    }

    /// <summary>
    /// Tells a batch that will never merge from one that merely did not merge this time.
    ///
    /// <para><see cref="InvalidDataException"/> is what every structural check throws — footer
    /// and header magic, an unsupported version, a block whose stored length does not match its
    /// frame, a file too short to hold a footer, and the merge's own event-count verification.
    /// All properties of the bytes on disk, still true on the next pass. Everything else — no
    /// space left, an I/O error, a file momentarily locked or mid-rename — is the machine's
    /// condition rather than the segment's, and gets another attempt.
    /// <see cref="EndOfStreamException"/> is thrown by the MessagePack decoder on a truncated
    /// exception column — corruption that <c>SegmentReader.Open</c> PASSES, because the file's
    /// structure (header, footer, block index, LZ4 frames) is intact and only the column's
    /// payload is torn. It was removed from this list once on the strength of a grep over src/,
    /// which does not see into dependencies; the streaming merge then retried such a file
    /// forever, warning every pass.</para>
    ///
    /// <para>The list is <see cref="FileBounds.DescribesContent"/>, because those two were not the
    /// whole of it and the retry had since gone quiet. MessagePack answers a count of 2^31 or more
    /// with <see cref="OverflowException"/> (a checked uint→int conversion), a flipped column
    /// offset slices with <see cref="ArgumentOutOfRangeException"/>, and both come out of the
    /// writer on a source that opened cleanly. Classified as circumstance, such a batch was
    /// logged at Debug and picked again by the next pass — the planner is deterministic, oldest
    /// bucket first — so compaction for that bucket and every younger one stopped without a
    /// Warning until retention removed the source. Nothing in the shared list is a condition of
    /// the machine: an I/O error, a full disk, a sharing violation or a missing file is none of
    /// them, and still gets another attempt. A writer BUG throwing one of them on healthy bytes
    /// is quarantined too, at Warning and until restart, which is the louder of the two
    /// outcomes.</para>
    /// </summary>
    private static bool IsSourceCorruption(Exception ex) => FileBounds.DescribesContent(ex);

    /// <summary>
    /// Streams the sources through a k-way merge straight into a new segment file.
    ///
    /// <para>Nothing between the source blocks and the output block is retained: the writer
    /// pulls one event at a time, copies it into the open block and pushes it into the open
    /// index group's sink. Peak is one decompressed block per source plus one index group —
    /// flat in the merged segment's size, which is the whole point.</para>
    /// </summary>
    /// <param name="expectEvents">
    /// Sum of the sources' header event counts. Verified while the merged file is still at
    /// <c>.seg.tmp</c> — BEFORE the move that makes it catalog-visible, because recovery decides
    /// on <c>File.Exists</c> alone: a crash between a move and a later check would commit an
    /// unverified merge and recovery would then finish deleting its sources for it.
    /// </param>
    /// <remarks>
    /// <para><b>Synchronous, in its caller's frame</b> (round 7, the registration class; see
    /// <see cref="FlushTierByLevel"/>). It was a Task.Run its caller awaited: a registration of that
    /// await's continuation that ran out of memory threw into <see cref="MergeOneBatchAsync"/> with the
    /// merge reading on — its catch closed the readers under it (mapped views), its finally gave the
    /// heavy-phase permit back early, and its return let the planner's state go while the merge still
    /// used it. With no await there is nothing left running when the caller goes on.</para>
    /// Internal rather than private so its reader-ownership contract can be tested where it is
    /// actually made. Driven through <see cref="TryMergeSmallSegmentsOnceAsync"/> the contract is
    /// invisible: that method's own abort paths close the readers too, deliberately, so a test
    /// that cancels a whole merge pass cannot tell which of the two did it — and passes just as
    /// well when this one does nothing at all.
    /// </remarks>
    internal SegmentInfo MergeToCold(
        List<SegmentReader> readers, SegmentId segId, string segPath, long expectEvents, CancellationToken ct)
    {
        // The .tmp suffix is load-bearing: the catalog scan deletes leftover *.seg.tmp at
        // startup, so a crash any time before the Move leaves nothing to recover from.
        string tmpPath = segPath + ".tmp";
        MergingSegmentEventSource? source = null;
        try
        {
            // Cancellation is observed HERE, inside the try whose finally closes the readers this
            // method took ownership of. It was a Task.Run, and a Task.Run whose token was already
            // signalled went straight to Canceled without running its delegate — up to
            // MergeMaxSources mapped views alive for the life of the process, which on Windows can
            // be neither compacted nor unlinked by retention. A method in its caller's frame always
            // enters its body.
            ct.ThrowIfCancellationRequested();

            SegmentInfo info;
            source = new MergingSegmentEventSource(readers);
            // HC HAPPENS HERE, and only here. A merge already rewrites every block it reads,
            // it is off the ingest path, and its output is the long-lived file — so the extra
            // encode is paid once, on a background pass, against a file that is read and kept
            // until retention deletes it. The flush path stays on the fast level: its output
            // is short-lived and this merge is what rewrites it.
            //
            // MEASURED (MergeCompressionProbe, 48k trace-carrying prop-dense events): the
            // blocks shrink 12.8 % (26.5 % on body-logging events), the FILE shrinks 2.8 %
            // because index sections are 78-90 % of it, and the merge costs ~18 % more wall
            // clock — on the stand's volume, seconds of one core a day.
            using (var writer = new SegmentWriter(tmpPath, _groupPayloadBudgetBytes, SegmentCompression.High)
                                { WritesCountsSummary = _segmentsCarryCounts })
            {
                writer.WriteEvents(source, IndexSinkFactory, ct);
                info = writer.Finalise(_options.NodeId, segId);
            }
            // Close the readers BEFORE the caller starts deleting sources: on Windows a
            // mapped file cannot be unlinked, and a leaked view would leave the merge
            // permanently stuck in its "sources still held open" recovery path.
            source.Dispose();
            source = null;
            foreach (var r in readers) r.Dispose();

            // Refuse to publish unless every source event is in the merged file. Counts come
            // from file headers on both sides, so a mismatch means the stream lost or
            // duplicated rows. Throwing here leaves the file at .seg.tmp — invisible to the
            // catalog, deleted by the startup sweep — and the caller drops the manifest, so
            // the pre-merge state is restored exactly.
            if (info.EventCount != expectEvents)
                throw new InvalidDataException(
                    $"merge wrote {info.EventCount} events but its sources hold {expectEvents}");

            ct.ThrowIfCancellationRequested();
            File.Move(tmpPath, segPath, overwrite: false);
            return new SegmentInfo
            {
                Id                = info.Id,
                NodeId            = info.NodeId,
                FilePath          = segPath,
                MinTimestampTicks = info.MinTimestampTicks,
                MaxTimestampTicks = info.MaxTimestampTicks,
                EventCount        = info.EventCount,
                MinLevel          = info.MinLevel,
                CompressedBytes   = info.CompressedBytes,
                UncompressedBytes = info.UncompressedBytes,
            };
        }
        catch
        {
            try { File.Delete(tmpPath); } catch { /* best-effort cleanup */ }
            throw;
        }
        finally
        {
            source?.Dispose();
            foreach (var r in readers) r.Dispose();   // idempotent — safe after the happy path
        }
    }

    /// <summary>
    /// Finishes the merges a crash, or a source its commit could not unlink, left behind. A merge
    /// writes <c>{output}.mergemanifest</c> before anything else, listing its sources by file name,
    /// and drops it only once every one of them is gone (<see cref="MergeSmallSegmentsOnceAsync"/>).
    ///
    /// <para>COMMITTED is decided on the output alone. The manifest is written through before the
    /// output exists anywhere but at <c>.seg.tmp</c>, and the output reaches its final name only by
    /// the rename that follows the writer's fsync and its event-count check
    /// (<see cref="MergeToCold"/>). So a manifest without its output is a merge that never
    /// committed — killed while streaming, or before the rename: its sources are the only copy and
    /// stay in service, the constructor has swept the <c>.seg.tmp</c>, and the manifest goes. With
    /// its output, every source still on disk is a duplicate of events the output holds.</para>
    ///
    /// <para>A duplicate goes the way a merge's commit sends its sources
    /// (<see cref="ParkMergeSourceGuards"/>, then <see cref="SettleMergedSources"/>): parked under
    /// <c>_importLock</c> and <see cref="_scanDeleteGate"/>, then unlinked one file at a time
    /// through <see cref="TryCompletePendingSegmentDelete"/>, which records the path for a running
    /// catalog scan before the park goes. One that cannot be unlinked — on Windows a scanner or a
    /// backup agent holding it, or a query's pin; anywhere, a volume that refuses — STAYS PARKED:
    /// the catalog scan skips it, the background retry and every maintenance and retention pass try
    /// it again, and the manifest stays until it is gone. It used to be warned about and left
    /// where it was, and the scan behind this sweep then registered it beside the output: its
    /// events counted twice, until a pass unlinked the file out from under its entry. And the bare
    /// File.Delete it got otherwise, outside the gate, recorded nothing, so a scan already running
    /// could register a source this sweep had just deleted (#98).</para>
    ///
    /// <para>A listed file still PARKED is not this sweep's to unlink: it has an owner, the retry it
    /// was parked for, which deletes it once nothing holds it, under <c>_importLock</c> and against
    /// the catalog, and says so at Warning once its window is spent. Tried here as well it failed
    /// again on every pass, at Warning per source: a query pins every segment of its window for its
    /// whole run (#114), so a merge under a long query leaves every source it reached parked on
    /// Windows, and each 15 s pass logged up to <see cref="MergeMaxSources"/> Warnings for deletes
    /// already being retried. Left to the park, the manifest waits a pass longer. One the catalog
    /// names again — its peer pushed the replica again, and the import found the old file in place
    /// — is still taken out of the catalog, as below: skipped, it stayed in service, the retry let
    /// the park go for the path being named again, and the next merge took it into a second
    /// output, 1 080 events for 1 020.</para>
    ///
    /// <para>A listed file the catalog NAMES is a source served beside the output that holds its
    /// events: a catalog scan registered it because no sweep before it could settle this manifest
    /// (it could not read it, or the output's verdict waited), or its peer pushed the replica again
    /// after the merge took it. It is taken out as a commit takes out its sources: the entry removed
    /// and recorded for a running scan under both locks, the file parked and unlinked, the entry
    /// first so no entry is left naming a file that is gone. A replica name used to be left in
    /// service as "pushed again" and the manifest dropped: that kept its events counted twice for
    /// good, 660 for 600 whichever way it had come back.</para>
    ///
    /// <para>A DIFFERENT segment can be served at a listed path too: a merge that takes a replica
    /// frees its key, and a peer reinstalled with the same NodeId (its segment ids restarted) or a
    /// second node configured with one can push a new segment under it. Taken out, its events were
    /// gone without a word. Every source the merge read lies inside the time span its output's
    /// name carries, built from theirs, so an entry outside it is left in service, the manifest no
    /// longer waits for it, and an Error names it (<see cref="LogForeignListedSegments"/>). A start's
    /// sweep, which runs before its scan names anything, tests a listed file on disk by its own
    /// header instead (<see cref="ListedFileOutsideSpan"/>). One written inside that span is still
    /// taken out: telling it apart would take each source's header fields in the manifest.</para>
    ///
    /// <para>Deciding on the output alone holds only while the output stays where its manifest
    /// expects it, so the output of a manifest this sweep meets committed is kept out of the merge
    /// planner until the manifest goes (<see cref="_outputsWithKeptManifest"/>). Merged again first,
    /// it left before its held source did, read here as never committed, and its manifest went
    /// while the source still waited.</para>
    ///
    /// <para>What none of this tells apart is a crash from a merge in flight: both are a manifest
    /// beside an output at its final name, or beside none yet. The merge gate keeps them apart: a
    /// pass runs this sweep under it, and the catalog scan runs it before the gate opens
    /// (<see cref="TryEnterMergeGate"/>).</para>
    ///
    /// <para>An output at its final name is proved whole before its manifest is acted on, unless the
    /// catalog serves it — published by this process's own commit, which wrote and checked it, or by
    /// a scan whose sweep proved it at the start (<see cref="ReadMergeOutput"/>). No crash of this
    /// process leaves a torn output at its final name, but a restored backup, or storage that lost
    /// a flushed write in a power cut, can; read as committed, its sources — the batch's only
    /// readable copy — were deleted. A torn output is taken out of service instead: the sources
    /// still on disk stay, and the output is quarantined here, not left to the scan, which only
    /// refuses what it cannot frame; sources already gone are reported (<see cref="RecoverTornMerge"/>).
    /// That verdict, once reached, holds. An output nobody has been able to read (a holder that
    /// shares nothing) is neither: its verdict waits, the output out of service and its sources in
    /// (<see cref="DeferMergeVerdict"/>), and a pass that reads it commits it there.</para>
    ///
    /// <para><paramref name="stop"/> is the boot catalog scan's: shutdown stops its sweep between two
    /// manifests, never inside one — a manifest begun is recovered to its end, and one not reached
    /// is the next start's, as after a crash. A maintenance pass gives none; the teardown waits for
    /// its loop.</para>
    /// </summary>
    private void RecoverInterruptedMerges(CancellationToken stop = default)
    {
        foreach (var manifest in Directory.EnumerateFiles(_segDir, "*.mergemanifest"))
        {
            stop.ThrowIfCancellationRequested();
            // Per manifest, so one that cannot be read does not strand the others behind it. One that
            // throws keeps its span pinned (see RecoverInterruptedMerge).
            try { RecoverInterruptedMerge(manifest); }
            catch (Exception ex)
            {
                // Said by whether the pin still holds: a throw after the verdict let it go (the delete
                // of a manifest whose output never landed, a torn verdict's move, a commit's unlinks)
                // keeps nothing out of merges.
                if (_undecidedMergeOutputs.ContainsKey(manifest[..^".mergemanifest".Length]))
                    _logger.LogWarning(ex,
                        "Merge recovery failed for {Manifest}; the segments in its span are kept out of merges until a " +
                        "sweep finishes it", manifest);
                else
                    _logger.LogWarning(ex, "Merge recovery failed for {Manifest}; the next sweep tries it again", manifest);
            }
        }
    }

    /// <summary>
    /// One manifest of <see cref="RecoverInterruptedMerges"/>. The output's span is pinned out of the
    /// merge planner's way (<see cref="_undecidedMergeOutputs"/>) from the moment a sweep meets the
    /// manifest until one has carried its verdict out: the output committed with every source out of
    /// the catalog, or set aside. A verdict that waits keeps it, and so does a sweep that throws on
    /// the way. Until then the sources the manifest lists may be in the catalog — a scan registered
    /// them, or the verdict waits — and merged they put its events in a second output, which this
    /// manifest's own verdict then served beside it or called lost. The pin used to be let go on
    /// reaching the verdict, before the manifest was read: a pass that could read the waiting output
    /// but not its manifest merged the ten sources it had just failed to settle, and the next pass
    /// committed the output beside that merge, 1 200 events for 600 for good; torn, it called them
    /// already deleted, at Error. And a start that could not read a manifest pinned nothing at all.
    /// Two verdicts need no pin and let it go at once: a merge whose output never landed, whose
    /// sources are the only copy of its events, and a torn verdict already recorded.
    /// </summary>
    private void RecoverInterruptedMerge(string manifest)
    {
        string output = manifest[..^".mergemanifest".Length];
        _undecidedMergeOutputs.TryAdd(output, SpanOfMergeOutputName(output));

        // A verdict not to serve the output holds. The manifest RecoverTornMerge emptied when it could
        // not move the output aside — torn, or a newer format rolled back — is never decided by a read
        // again: a holder that lets nothing read the file answers any read with a failure that says
        // nothing about the bytes. Recorded with what it costs already counted (and the list set
        // aside), so the sources it listed are free to merge. An output that cannot be looked at goes on
        // to ReadMergeOutput, whose look then defers the verdict (round-6 review R5-M6).
        if (Look(output) == Presence.There && new FileInfo(manifest).Length == 0)
        {
            LetGoOfMergeOutput(output);
            RecoverTornMerge(manifest, output, SetAsideReason.EarlierVerdict);
            return;
        }

        switch (ReadMergeOutput(output, out var proved, out var unreadable))
        {
            case MergeOutputState.Absent:
                // Never committed (or gone since): the sources are the only copy, free to merge.
                LetGoOfMergeOutput(output);
                _deleteMergeManifest(manifest);
                _outputsWithKeptManifest.TryRemove(output, out _);
                ForgetMergeOutputWarnings(output);
                return;
            case MergeOutputState.Torn:
                RecoverTornMerge(manifest, output, SetAsideReason.Torn);
                LetGoOfMergeOutput(output);
                return;
            case MergeOutputState.Unknown:
                DeferMergeVerdict(manifest, output, unreadable!, newer: false);
                return;
            case MergeOutputState.Newer:
                // A file in a format this release cannot read (#119): written by a newer release and met
                // after a rollback to this one, or a version field a bit flip pushed past the newest.
                // While every source is still on disk the merge can be rolled back whole, and is: the
                // sources stay in service, the output goes aside. With one already unlinked, the merge
                // did commit and that source's events live only in this output, which a release that
                // reads it can still commit: it waits, kept.
                if (EveryListedSourceOnDisk(manifest, output))
                {
                    _logger.LogWarning(unreadable,
                        "Merge recovery: the output {File} of an interrupted merge is in a segment format newer than " +
                        "this release reads, and every source it lists is still on disk — the merge is rolled back: the " +
                        "sources stay in service and the output is set aside as .corrupt", Path.GetFileName(output));
                    RecoverTornMerge(manifest, output, SetAsideReason.NewerRolledBack);
                    LetGoOfMergeOutput(output);
                }
                else DeferMergeVerdict(manifest, output, unreadable!, newer: true);
                return;
        }
        // Whole. The pin stays until every source is out of the catalog, below.

        // Out of the planner until this manifest goes, from before it is even read: one this
        // sweep fails to finish keeps its output out too (see _outputsWithKeptManifest).
        _outputsWithKeptManifest.TryAdd(output, 0);

        var sources = new List<string>();
        foreach (var name in _readMergeManifest(manifest))
        {
            // One plain *.seg file name a line, and never the output's, is all a merge writes here.
            // Anything else names nothing this sweep may unlink: a blank line, parked, would retry
            // unlinking the directory itself for the life of the process.
            if (!IsListedSourceName(name)) continue;
            string path = Path.Combine(_segDir, name);
            if (!string.Equals(path, output, StringComparison.OrdinalIgnoreCase)) sources.Add(path);
        }

        var keys    = new SegmentKey[sources.Count];
        var unlink  = new string?[sources.Count];   // what this sweep parks; what settling leaves was not unlinked
        var guarded = new bool[sources.Count];
        var foreign = new bool[sources.Count];      // a different segment at a listed path: not this manifest's
        var span    = SpanOfMergeOutputName(output);
        for (int i = 0; i < keys.Length; i++) keys[i] = KeyOfSegmentFileName(sources[i]);

        // A listed file on disk that the catalog does not name — every one, at a start, whose sweep
        // runs before its scan — is tested by its own header, as a named one is by its entry below:
        // a different segment registered under a merged replica's key in an earlier run was otherwise
        // unlinked by the next start. Read before the locks, which an import waits on; a file the
        // catalog names by the time they are taken is tested by its entry instead.
        var outsideOnDisk = new bool[sources.Count];
        for (int i = 0; i < sources.Count; i++)
        {
            if (_pendingSegmentDeletes.ContainsKey(sources[i])) continue;
            if (_segments.TryGetValue(keys[i], out var named0)
                && string.Equals(named0.FilePath, sources[i], StringComparison.OrdinalIgnoreCase)) continue;
            outsideOnDisk[i] = ListedFileOutsideSpan(sources[i], span);
        }

        SegmentInfo? displaced = null;
        bool         committed = false;
        lock (_importLock)
        lock (_scanDeleteGate)
        {
            List<(int Index, SegmentInfo Entry)>? named = null;
            for (int i = 0; i < unlink.Length; i++)
            {
                // The catalog first, then the park: a replica its peer pushed again while the merge's
                // unlink of it was parked is named at the parked path. Skipped as parked, it stayed in
                // service, the park's retry let it go for being named again, and the next merge took
                // it into a second output.
                bool parked = _pendingSegmentDeletes.ContainsKey(sources[i]);
                if (_segments.TryGetValue(keys[i], out var entry)
                    && string.Equals(entry.FilePath, sources[i], StringComparison.OrdinalIgnoreCase))
                {
                    // Not the segment the merge read: every source it took lies inside the span its
                    // output's name carries, built from theirs. A merge that takes a replica frees its
                    // key, and a peer reinstalled with the same NodeId (its segment ids restarted) or a
                    // second node configured with one can push a different segment under it. That one
                    // stays in service, and the manifest no longer waits for it (see
                    // RecoverInterruptedMerges).
                    if (entry.MinTimestampTicks < span.Min || entry.MaxTimestampTicks > span.Max)
                    {
                        foreign[i] = true;
                        continue;
                    }
                    // In the catalog beside its output: a catalog scan registered it because no sweep
                    // before it could settle this manifest, or its peer pushed a replica again. Either
                    // way its events are the output's, and it is taken out as a commit takes out its
                    // sources, entry first (see RecoverInterruptedMerges). One still parked stays its
                    // park's to unlink, once no entry names it.
                    (named ??= []).Add((i, entry));
                }
                else if (outsideOnDisk[i])
                {
                    foreign[i] = true;
                    continue;
                }
                if (!parked) unlink[i] = sources[i];
            }

            // An output proved here and not served, with no catalog scan running to register it: a
            // verdict that waited (see DeferMergeVerdict). It goes in as a merge's commit puts its
            // output in, with the sources' entries coming out in the same catalog generation, each
            // recorded as merged away first for a header scan running across the swap.
            if (proved is not null && _catalogScansRunning == 0)
            {
                var outKey  = SegmentKey.Of(proved);
                var remove  = new SegmentKey[named?.Count ?? 0];
                var removed = new SegmentInfo?[remove.Length];
                for (int j = 0; j < remove.Length; j++)
                {
                    remove[j] = keys[named![j].Index];
                    RecordMergedAwaySegment(remove[j], outKey);
                }
                displaced = _segments.Swap(proved, remove, removed);
                PublishMergedAwayMark();
                for (int j = 0; j < remove.Length; j++)
                {
                    if (removed[j] is { } gone) ForgetRemovedSegment(remove[j], gone.FilePath);
                    else unlink[named![j].Index] = null;   // gone some other way first: its remover's
                }
                committed = true;
            }
            else if (named is not null)
            {
                foreach (var (i, entry) in named)
                {
                    if (_segments.TryRemove(new KeyValuePair<SegmentKey, SegmentInfo>(keys[i], entry)))
                        ForgetRemovedSegment(keys[i], sources[i]);
                    else unlink[i] = null;
                }
            }
            ParkMergeSourceGuards(keys, unlink, guarded);
        }
        // The verdict carried out: every source the manifest lists is out of the catalog — taken out,
        // parked or gone; a different segment at a listed path is not one — so none of them can be
        // merged any more, and the span is let go.
        LetGoOfMergeOutput(output);
        if (committed)
        {
            if (displaced is not null && !IsTheSameSegment(displaced, proved!)) LogDisplacedLocalSegment(proved!, displaced);
            _logger.LogInformation(
                "Merge recovery: the output {File} of an interrupted merge, unread until now, is whole — committed: in " +
                "service, and the sources it lists out", Path.GetFileName(output));
        }
        LogForeignListedSegments(output, sources, foreign);
        try     { SettleMergedSources(keys, unlink, guarded); }
        finally { ReleaseUntriedMergeGuards(guarded); }

        // The manifest goes once nothing it lists is left to it: no source parked, none on disk.
        // A look, the merge's own test for the same decision — gone only as the file system says it
        // (round-6 review R5-M6): File.Exists answered false for a source it could not look at as well,
        // and the manifest went with that source still on disk, served beside the output after the next
        // start. A different segment served at a listed path is not the merge's to wait for.
        bool anyLeft = false;
        for (int i = 0; i < sources.Count && !anyLeft; i++)
            anyLeft = !foreign[i] && (_pendingSegmentDeletes.ContainsKey(sources[i]) || Look(sources[i]) != Presence.Gone);
        if (!anyLeft)
        {
            _deleteMergeManifest(manifest);
            _outputsWithKeptManifest.TryRemove(output, out _);
            ForgetMergeOutputWarnings(output);
            _logger.LogInformation("Merge recovery: completed interrupted merge for {File}", Path.GetFileName(output));
            return;
        }

        // Only for what this sweep tried: a source an earlier park still holds is that park's to report.
        int held = 0;
        foreach (var path in unlink)
            if (path is not null) held++;
        if (held != 0)
            _logger.LogInformation(
                "Merge recovery: {Count} source file(s) of {File} could not be deleted yet — kept out of the catalog and " +
                "retried; the manifest stays until they are gone",
                held, Path.GetFileName(output));
    }

    /// <summary>
    /// Whether the segment file at a listed path lies outside the time span of the merge that listed
    /// it, read from its own header: a different segment under a source's name (see
    /// <see cref="RecoverInterruptedMerge"/>). False when there is no span to test against, and when
    /// the file is gone or cannot be read — a torn source still goes as a source did.
    /// </summary>
    private static bool ListedFileOutsideSpan(string path, (long Min, long Max) span)
    {
        if (span == (long.MinValue, long.MaxValue) || !File.Exists(path)) return false;
        try
        {
            using var reader = SegmentReader.Open(path);
            return reader.Info.MinTimestampTicks < span.Min || reader.Info.MaxTimestampTicks > span.Max;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Says, once per output and at Error, which listed paths hold a segment the merge never read
    /// (see <see cref="RecoverInterruptedMerge"/>): two segments were written under
    /// one node id and segment id, the deployment error <see cref="LogDisplacedLocalSegment"/> names
    /// for an import. A duplicate NodeId writing inside the merge's own time span is not told apart
    /// here: that would take each source's header fields in the manifest.
    /// </summary>
    private void LogForeignListedSegments(string output, List<string> sources, bool[] foreign)
    {
        List<string>? names = null;
        for (int i = 0; i < foreign.Length; i++)
            if (foreign[i]) (names ??= []).Add(Path.GetFileName(sources[i]));
        if (names is null || !FirstMergeOutputWarning("foreign", output)) return;
        _logger.LogError(
            "Merge recovery: the manifest of {Output} lists {Files}, and a different segment is there under that " +
            "name — its time span lies outside the one the merge read. Two segments were written under one node id " +
            "and segment id: a node reinstalled with its NodeId and its segment ids restarted, or two nodes " +
            "configured with one NodeId. It is left in service, and the manifest no longer waits for it",
            Path.GetFileName(output), string.Join(", ", names));
    }

    /// <summary>What a sweep finds at a manifest's output name (<see cref="ReadMergeOutput"/>).</summary>
    private enum MergeOutputState : byte { Absent, Whole, Torn, Unknown, Newer }

    /// <summary>
    /// Whether a manifest's merge committed (see <see cref="RecoverInterruptedMerges"/>): its output
    /// is absent, whole, torn, or not known — read by nobody yet.
    ///
    /// <para>Proved by reading (<see cref="ProveWholeMergeOutput"/>) unless the catalog serves the
    /// output, or served it until a delete parked its path: then this process's own commit wrote
    /// and checked it, or the sweep that let a scan register it proved it. An output no catalog serves
    /// is proved by every sweep that meets it: at a start every one, at a pass one whose verdict
    /// waits. <paramref name="proved"/> is its entry when proved here, for the commit to put in.</para>
    ///
    /// <para>One that cannot be read for a reason that is not its bytes — a scanner or a backup agent
    /// holding it without sharing — is <see cref="MergeOutputState.Unknown"/>, never whole. It used
    /// to be taken as committed, the rename being the proof of a whole file; but this proof exists
    /// because a restored backup or a lost write tears the file after the rename, and an output
    /// nobody has read may be that one. Taken as committed, every source was unlinked against it:
    /// 0 of 600 events served when it was torn, at a start and at a pass alike.</para>
    ///
    /// <para>One in a segment format newer than this release reads (#119's
    /// <see cref="NewerSegmentFormatException"/>) is <see cref="MergeOutputState.Newer"/>: written
    /// by a newer release and met after a rollback to this one, or a version field a bit flip
    /// pushed past the newest. It went down the same "taken as committed" road.
    /// <see cref="RecoverInterruptedMerge"/> rolls such a merge back while every source is on disk,
    /// and otherwise keeps the output waiting for a release that reads it.</para>
    /// </summary>
    private MergeOutputState ReadMergeOutput(string output, out SegmentInfo? proved, out Exception? unreadable)
    {
        proved     = null;
        unreadable = null;
        // Absent only as the file system says it (round-6 review R5-M6): File.Exists answered false for an
        // output it could not look at as well, and Absent lets the sources go free and deletes the
        // manifest — the output, still on disk and whole, then served beside its own sources after the
        // next start. One that cannot be looked at waits for its verdict, as one that cannot be read does.
        switch (Look(output))
        {
            case Presence.Gone:
                return MergeOutputState.Absent;
            case Presence.Unknown:
                unreadable = new IOException($"The merge output {output} could not be looked at");
                return MergeOutputState.Unknown;
        }
        if ((_segments.TryGetValue(KeyOfSegmentFileName(output), out var entry)
             && string.Equals(entry.FilePath, output, StringComparison.OrdinalIgnoreCase))
            || _pendingSegmentDeletes.ContainsKey(output))
            return MergeOutputState.Whole;
        try
        {
            proved = _proveMergeOutput(output);
            return MergeOutputState.Whole;
        }
        catch (Exception ex) when (FileBounds.DescribesContent(ex))
        {
            _logger.LogWarning(ex,
                "Merge recovery: the output {File} of an interrupted merge is not a whole segment — it is quarantined, " +
                "and the sources it lists that are still on disk stay in service",
                Path.GetFileName(output));
            return MergeOutputState.Torn;
        }
        catch (FileNotFoundException) { return MergeOutputState.Absent; }   // gone since the probe above
        catch (NewerSegmentFormatException ex)
        {
            unreadable = ex;
            return MergeOutputState.Newer;
        }
        catch (Exception ex)
        {
            unreadable = ex;
            return MergeOutputState.Unknown;
        }
    }

    /// <summary>Whether every source <paramref name="manifest"/> lists is still on disk (see <see cref="IsListedSourceName"/>).</summary>
    private bool EveryListedSourceOnDisk(string manifest, string output)
    {
        foreach (var name in _readMergeManifest(manifest))
        {
            if (!IsListedSourceName(name)) continue;
            string path = Path.Combine(_segDir, name);
            if (!string.Equals(path, output, StringComparison.OrdinalIgnoreCase) && !File.Exists(path)) return false;
        }
        return true;
    }

    /// <summary>
    /// Merge outputs whose manifest no sweep has finished, by path, with the time span their file
    /// names carry (<c>{node}-{id}-{minTs}-{maxTs}.seg</c>, every source inside it): one no sweep has
    /// been able to read, or one a sweep threw on (see <see cref="RecoverInterruptedMerge"/>). While
    /// one is here, <see cref="SelectMergeBatch"/> takes no segment overlapping that span: a source
    /// merged before the verdict is carried out would put its events in a new output, and the
    /// verdict would then serve them a second time or call them lost. Written by the sweeps, under
    /// the merge gate or before it opens; concurrent for the same reason as
    /// <see cref="_outputsWithKeptManifest"/>.
    /// </summary>
    private readonly ConcurrentDictionary<string, (long Min, long Max)> _undecidedMergeOutputs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Waiting merge outputs that hold the only copy of some events: nobody could read the output
    /// for a reason that is not its bytes, and the merge had committed and unlinked some of the
    /// sources it lists before it was interrupted (L1's "served by nobody"). While one is here the
    /// store is <see cref="QueryAvailability.Degraded"/> (<see cref="Availability"/>), as after a scan
    /// that left a segment unread for such a reason — the same short catalog, which the scan never
    /// sees because the sweep records the output as deleted for it. Not for an output in a newer
    /// format, kept for a release that reads it: what the disk holds for this build (#119's rule).
    /// Added by the sweep that defers the verdict, at a start before the scan's task completes, and
    /// taken out with the pin when the verdict is carried out (<see cref="LetGoOfMergeOutput"/>).
    /// <see cref="_unservedMergeOutputCount"/> is what <see cref="Availability"/> reads.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _unservedMergeOutputs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The size of <see cref="_unservedMergeOutputs"/>, for <see cref="Availability"/>'s lock-free read.</summary>
    private int _unservedMergeOutputCount;

    /// <summary>Lets go of a merge output whose verdict is carried out: its pin, and its mark as unserved.</summary>
    private void LetGoOfMergeOutput(string output)
    {
        _undecidedMergeOutputs.TryRemove(output, out _);
        if (_unservedMergeOutputs.TryRemove(output, out _)) Interlocked.Decrement(ref _unservedMergeOutputCount);
    }

    /// <summary>
    /// Reads a merge manifest for the recovery sweep: File.ReadAllLines, except in a test that swaps
    /// in the refusal of a holder that shares nothing, which only Windows' share modes produce on
    /// disk. With <see cref="_deleteMergeManifest"/> and <see cref="_proveMergeOutput"/>, it lets
    /// the roads a holder opens run on every platform. Costs production one field read.
    /// </summary>
    internal Func<string, string[]> _readMergeManifest = File.ReadAllLines;

    /// <summary>Deletes a merge manifest the recovery sweep is done with: File.Delete, or a test's refusal.</summary>
    internal Action<string> _deleteMergeManifest = File.Delete;

    /// <summary>
    /// Proves an unserved merge output whole for the recovery sweep (<see cref="ProveWholeMergeOutput"/>),
    /// or, in a test, refuses as a holder that shares nothing does: the road to a verdict that waits.
    /// </summary>
    internal Func<string, SegmentInfo> _proveMergeOutput = ProveWholeMergeOutput;

    /// <summary>
    /// The verdict on an output no sweep could read waits for one that can. Until then, the output
    /// is kept out of this run's catalog, recorded for a running scan as a delete is. The sources
    /// it lists that are on disk stay in service, out of the merge planner's way (the sweep's pin
    /// on the span stays, see <see cref="_undecidedMergeOutputs"/>), and the manifest stays as it
    /// is. The next pass proves the output again: whole, it is committed there; torn, it is
    /// quarantined. A start decides it the same way from the start. <paramref name="newer"/>: the
    /// output is in a format this release does not read, so only a release that does can decide it.
    ///
    /// <para>Said once at Warning, with what the wait costs: the events of a listed source already
    /// gone (the merge committed and unlinked it before it was interrupted) exist only in this output,
    /// and nobody serves them until it is committed. Unless the output is in a newer format, the store
    /// is Degraded meanwhile (<see cref="_unservedMergeOutputs"/>).</para>
    /// </summary>
    private void DeferMergeVerdict(string manifest, string output, Exception unreadable, bool newer)
    {
        lock (_scanDeleteGate) _deletedDuringCatalogScan?.Add(output);
        if (!FirstMergeOutputWarning("wait", output))
        {
            _logger.LogDebug(unreadable, "Merge recovery: the output {File} still waits for its verdict", Path.GetFileName(output));
            return;
        }

        string until = newer ? "a release that reads its format commits the merge" : "a sweep can read it";
        var (listed, missing) = CountListedSources(manifest, output);
        if (missing > 0 && !newer && _unservedMergeOutputs.TryAdd(output, 0))
            Interlocked.Increment(ref _unservedMergeOutputCount);   // Degraded until it is committed
        if (missing > 0)
            _logger.LogWarning(unreadable,
                "Merge recovery: the output {File} of an interrupted merge cannot be read here; it stays out of service " +
                "until {Until}. {Missing} of the {Listed} sources it lists are already gone, and their events are served " +
                "by nobody until then; the other sources stay in service", Path.GetFileName(output), until, missing, listed);
        else
            _logger.LogWarning(unreadable,
                "Merge recovery: the output {File} of an interrupted merge cannot be read here; it stays out of service, " +
                "and the sources it lists that are on disk stay in, until {Until}", Path.GetFileName(output), until);
    }

    /// <summary>
    /// How many sources a manifest lists and how many of those are not on disk, for a log line;
    /// (0, 0) when it cannot be read.
    /// </summary>
    private (int Listed, int Missing) CountListedSources(string manifest, string output)
    {
        try
        {
            int listed = 0, missing = 0;
            foreach (var name in _readMergeManifest(manifest))
            {
                if (!IsListedSourceName(name)) continue;
                string path = Path.Combine(_segDir, name);
                if (string.Equals(path, output, StringComparison.OrdinalIgnoreCase)) continue;
                listed++;
                if (!File.Exists(path)) missing++;
            }
            return (listed, missing);
        }
        catch (Exception) { return (0, 0); }   // said without the count
    }

    /// <summary>
    /// What a sweep has said at Warning or Error about a merge output, by kind and path: that its
    /// verdict waits, that it is torn and cannot be set aside, that a listed path serves a different
    /// segment. A held file is met by every pass while it is
    /// held, and the same Warning from each was noise; the repeats go to Debug. The pin used to tell
    /// the first sweep from the rest, being added only by it; every sweep that meets a manifest pins
    /// its span now. Cleared for an output when its manifest goes.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _mergeOutputWarnings = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True the first time <paramref name="kind"/> is said about <paramref name="output"/> (see <see cref="_mergeOutputWarnings"/>).</summary>
    private bool FirstMergeOutputWarning(string kind, string output) => _mergeOutputWarnings.TryAdd(kind + "|" + output, 0);

    /// <summary>Lets <see cref="_mergeOutputWarnings"/> say again about an output whose manifest has gone.</summary>
    private void ForgetMergeOutputWarnings(string output)
    {
        _mergeOutputWarnings.TryRemove("wait|" + output, out _);
        _mergeOutputWarnings.TryRemove("torn|" + output, out _);
        _mergeOutputWarnings.TryRemove("foreign|" + output, out _);
    }

    /// <summary>
    /// The time span a merge output's NAME carries, <c>{node}-{id}-{minTs}-{maxTs}.seg</c>, which
    /// holds every source the merge took; all of time for a name of another shape.
    /// </summary>
    private static (long Min, long Max) SpanOfMergeOutputName(string path)
    {
        ReadOnlySpan<char> stem  = Path.GetFileNameWithoutExtension(path.AsSpan());
        Span<Range>        parts = stackalloc Range[5];
        if (stem.Split(parts, '-') == 4
            && long.TryParse(stem[parts[2]], System.Globalization.NumberStyles.None,
                             System.Globalization.CultureInfo.InvariantCulture, out long min)
            && long.TryParse(stem[parts[3]], System.Globalization.NumberStyles.None,
                             System.Globalization.CultureInfo.InvariantCulture, out long max))
            return (min, max);
        return (long.MinValue, long.MaxValue);
    }

    /// <summary>Whether <paramref name="s"/> overlaps the span of an output whose verdict is not carried out yet (see <see cref="_undecidedMergeOutputs"/>).</summary>
    private bool OverlapsUndecidedMergeOutput(SegmentInfo s)
    {
        foreach (var (_, span) in _undecidedMergeOutputs)
            if (s.MaxTimestampTicks >= span.Min && s.MinTimestampTicks <= span.Max) return true;
        return false;
    }

    /// <summary>
    /// A merge whose output is torn: the sources it lists that are still on disk stay in service,
    /// and the output goes aside here as the catalog scan quarantines an unreadable segment, to
    /// <c>{output}.corrupt</c>. Not left to the scan: the scan refuses only what it cannot frame, and
    /// a torn output it can frame — a block-index count read as 0, a block whose payload was lost —
    /// it registered beside the sources it had replaced, counting their events twice (every header
    /// count; every row a block still held). Recorded for a running scan first, so that one does
    /// not register it whatever fails below; when the move fails, the manifest stays, and the next
    /// sweep, which finds the output unserved, proves it again and retries the move.
    ///
    /// <para>A listed source missing from disk means the merge DID commit and had unlinked it before
    /// the output was damaged: its events now exist only in the quarantined file. That is said at
    /// Error, with how many, and the manifest is kept aside as <c>{output}.corrupt.sources</c> — a
    /// name no sweep lists — as the record of which served sources a salvage of the
    /// <c>.corrupt</c> file would duplicate. It used to be logged as "the sources stay in service"
    /// and the manifest deleted. Decided once, at the first verdict: when the move fails, the
    /// manifest is emptied after the list is set aside, and stays only to keep the output out of
    /// service, since the sources it listed are in service and later merges may take them.</para>
    ///
    /// <para>The emptied manifest is the verdict, kept: every later sweep comes straight here and
    /// only retries the move (<see cref="RecoverInterruptedMerge"/>). Proved again, the output
    /// would be read by whoever holds it last: one held without sharing failed the read, and that
    /// failure was taken for "committed" — the marker dropped, and the next start served the torn
    /// output beside what its sources had been merged into, 1 200 events for 600. A newer-format
    /// output whose merge is rolled back comes here too, and leaves the same marker, so a sweep that
    /// takes the verdict from one says only that the output is not to be served
    /// (<see cref="SetAsideReason.EarlierVerdict"/>). Whichever sweep fails the move first says why,
    /// once, at Warning; the repeats go to Debug.</para>
    /// </summary>
    private void RecoverTornMerge(string manifest, string output, SetAsideReason reason)
    {
        lock (_scanDeleteGate) _deletedDuringCatalogScan?.Add(output);

        int listed = 0, missing = 0;
        foreach (var name in _readMergeManifest(manifest))
        {
            if (!IsListedSourceName(name)) continue;
            string path = Path.Combine(_segDir, name);
            if (string.Equals(path, output, StringComparison.OrdinalIgnoreCase)) continue;
            listed++;
            if (!File.Exists(path)) missing++;
        }
        string setAside = output + ".corrupt.sources";
        if (missing != 0)
        {
            File.Copy(manifest, setAside, overwrite: true);
            _logger.LogError(
                "Merge recovery: {Missing} of {Listed} sources of the torn merge output {File} were already deleted; " +
                "their events exist only in the quarantined {Corrupt}. The sources it lists are kept in {Sources}",
                missing, listed, Path.GetFileName(output), Path.GetFileName(output) + ".corrupt", Path.GetFileName(setAside));
        }

        try { File.Move(output, output + ".corrupt", overwrite: true); }
        catch (Exception ex)
        {
            if (listed != 0) File.WriteAllBytes(manifest, []);
            // One Warning per output, with why the move failed, whichever sweep says it first.
            if (FirstMergeOutputWarning("torn", output))
                _logger.LogWarning(ex, reason switch
                {
                    SetAsideReason.Torn =>
                        "Merge recovery: the torn output {File} could not be moved aside — kept out of the catalog, and " +
                        "the manifest kept until a sweep moves it",
                    SetAsideReason.NewerRolledBack =>
                        "Merge recovery: the newer-format output {File} of the rolled-back merge could not be moved " +
                        "aside — kept out of the catalog, and the manifest kept until a sweep moves it",
                    _ =>
                        "Merge recovery: the manifest of {File} is empty — an earlier sweep decided the output is not to " +
                        "be served (torn, or a newer format rolled back) and could not set it aside; it still cannot be " +
                        "moved, so it stays out of the catalog until it can, and the sources still on disk stay in service",
                }, Path.GetFileName(output));
            else
                _logger.LogDebug(ex, "Merge recovery: the output {File} still cannot be moved aside", Path.GetFileName(output));
            return;
        }
        if (reason == SetAsideReason.EarlierVerdict)
        {
            // An emptied manifest taken as the verdict says so once, at Warning, unless this process
            // already said why it could not set the output aside.
            if (FirstMergeOutputWarning("torn", output))
                _logger.LogWarning(
                    "Merge recovery: the manifest of {File} is empty — an earlier sweep decided the output is not to be " +
                    "served (torn, or a newer format rolled back) and could not set it aside; it is set aside now as " +
                    ".corrupt, and the sources still on disk stay in service", Path.GetFileName(output));
            else
                _logger.LogInformation("Merge recovery: the output {File} is set aside now as .corrupt", Path.GetFileName(output));
        }
        _deleteMergeManifest(manifest);
        _outputsWithKeptManifest.TryRemove(output, out _);
        ForgetMergeOutputWarnings(output);
    }

    /// <summary>Why <see cref="RecoverTornMerge"/> sets a merge output aside, for what it says.</summary>
    private enum SetAsideReason : byte
    {
        /// <summary>This sweep proved it torn.</summary>
        Torn,
        /// <summary>A newer segment format, its merge rolled back while every source is on disk.</summary>
        NewerRolledBack,
        /// <summary>An emptied manifest: either of the two, decided by an earlier sweep that could not move it.</summary>
        EarlierVerdict,
    }

    /// <summary>
    /// Reads a merge output for <see cref="ReadMergeOutput"/>: opened as the catalog scan
    /// opens it (header, footer, block index, every block frame), then every row of every block
    /// decoded as a merge reads its sources, and the rows counted against the event count its
    /// header claims. Throws <see cref="InvalidDataException"/> when the two disagree; returns the
    /// entry the scan would register for it.
    ///
    /// <para>The open alone proves framing, not content. A block whose bytes were lost still frames,
    /// and was taken for a whole output: every source was unlinked against a file that cannot serve
    /// their events. The decode costs one read of the whole file, paid only for an output no catalog
    /// serves: a manifest that survived to a start (normally none).</para>
    /// </summary>
    private static SegmentInfo ProveWholeMergeOutput(string output)
    {
        var  reader   = SegmentReader.Open(output, computeUncompressedBytes: true);
        var  info     = reader.Info;
        long rows     = 0;
        using (var cursor = new SegmentEventCursor(reader, new Dictionary<string, string>(Utf8StringComparer.Instance)))
        {
            while (cursor.MoveNext())
            {
                _ = cursor.Current;   // every column of the row, as a merge or a query reads it
                rows++;
            }
        }
        if (rows != info.EventCount)
            throw new InvalidDataException(
                $"Segment {output} holds {rows} events in its blocks, but its header says {info.EventCount}");
        return info;
    }

    /// <summary>
    /// A manifest line that can name a source: a plain <c>*.seg</c> file name. A line that cannot —
    /// one a torn or hand-edited manifest holds — would otherwise be parked, fail its unlink on
    /// every retry and keep the manifest for good.
    /// </summary>
    private static bool IsListedSourceName(string name) =>
        name.Length > ".seg".Length
        && name.EndsWith(".seg", StringComparison.OrdinalIgnoreCase)
        && name.AsSpan().IndexOfAny(InvalidFileNameChars) < 0
        && string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal);

    private static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());

    /// <summary>
    /// The key a segment file's NAME carries — <c>{node}-{id}-{minTs}-{maxTs}.seg</c> as this node
    /// writes one, <c>{node}-{id}.seg</c> as a replica lands — for a source merge recovery parks with
    /// no catalog entry to take it from. It is what the park's retry checks the catalog for before
    /// its unlink (<see cref="TryCompletePendingSegmentDelete"/>), and what any registration of that
    /// path carries: a replica is pushed to the name of its key, and every other writer names its
    /// file after the key it writes. <c>default</c>, which no segment carries (ids start at 1), for
    /// a name of neither shape: only the catalog scan registers such a file, and it skips a parked
    /// path.
    /// </summary>
    private static SegmentKey KeyOfSegmentFileName(string path)
    {
        ReadOnlySpan<char> stem = Path.GetFileNameWithoutExtension(path.AsSpan());
        int dash = stem.IndexOf('-');
        if (dash > 0 && uint.TryParse(stem[..dash], System.Globalization.NumberStyles.None,
                                      System.Globalization.CultureInfo.InvariantCulture, out uint node))
        {
            var rest = stem[(dash + 1)..];
            int end  = rest.IndexOf('-');
            if (ulong.TryParse(end < 0 ? rest : rest[..end], System.Globalization.NumberStyles.None,
                               System.Globalization.CultureInfo.InvariantCulture, out ulong id))
                return new SegmentKey(new NodeId(node), new SegmentId(id));
        }
        return default;
    }

    /// <summary>
    /// Writes a frozen tier as ONE SEGMENT PER LOG LEVEL, so every segment holds a single
    /// level and its retention deadline is exact rather than governed by whichever level
    /// happened to have the lowest enum value inside it.
    ///
    /// <para>The tier is sorted once; the order is then partitioned by level, which keeps
    /// each level's subsequence sorted by (ts, id) — everything downstream (block order,
    /// the query k-way merge, cursor pagination) is unaffected. Levels absent from the
    /// tier produce no file. The level's id is <c>firstSegId + (byte)level</c>, matching
    /// the block of ids reserved at freeze so a concurrent query skips them all.</para>
    ///
    /// <para>CRASH-SAFE VIA A COMPLETION MARKER, and like the merge protocol the ORDER is the
    /// proof. Each level is built at <c>.seg.tmp</c> and moved into place one at a time, so
    /// between the first move and the last the directory holds a PARTIAL set — and the WAL that
    /// still holds every one of those events is only deleted afterwards. Recovery therefore
    /// cannot read "some segment of this block exists" as "the flush finished": that predicate
    /// answers true for a set of one, and the WAL it then deletes is the only copy of the levels
    /// that never got published. So the last thing this method does, after every move, is write
    /// and FSYNC <c>{nodeId}-{firstSegId}.flushed</c>. A present marker — nothing else — means
    /// the block is complete, and it is dropped together with the WAL it authorises.</para>
    /// </summary>
    /// <param name="skipPublishedLevels">
    /// Recovery only. A level is published by ONE move of ONE whole file, so a segment already
    /// sitting at <c>firstSegId + level</c> means that level is fully persisted and its rows must
    /// not be written a second time — the replayed tier fills in the missing levels and nothing
    /// else. This is what makes replaying a markerless WAL idempotent, which in turn is what lets
    /// a data directory written by the previous build (complete flush, no marker anywhere) be
    /// replayed without producing a single duplicate.
    /// </param>
    /// <param name="publishedLevels">
    /// A despill's: the levels of the block an earlier run published, as found when this run
    /// STARTED (bit <c>1 &lt;&lt; level</c>; see <c>DiscoverSpillFiles</c>). Skipped whether or not
    /// their file is still there — a merge or retention pass may have taken it since, and asking
    /// the disk now would write those events a second time.
    /// </param>
    /// <remarks>
    /// <para><b>Synchronous, on the caller's thread</b> (round-7, the registration class). Every caller — the swap's
    /// heavy phase, a despill, a flush retry, the startup replay — runs on a pool thread of its own and runs this in
    /// its own frame, so nothing awaits a flush while the flush reads the tier. It was an async method that queued
    /// each level's write (a Task.Run) and awaited it, and its callers awaited it in turn: an await whose
    /// continuation could not be registered (out of memory under the TPL event source or async debugging, or a task
    /// completed meanwhile queued to a pool queue that must grow) threw into the awaiting method with every finally
    /// skipped while the flush ran on. Round 5 boxed this method first (H-B) and round 6 filtered its callers'
    /// catches (c42b5d4), but a LATER suspension's registration was the same road: the retry loop's task faulted
    /// and its RetryEnded gave the slot, the count and the text back and freed a despill's tier, unlinking its
    /// levels, under the running flush (R6-H3); the heavy phase's permit was never given back, so at width 1 no
    /// flush, despill or merge ran again (R6-M6); this method's own await of a level write faulted it while the
    /// write read on, and the startup replay's <c>using</c> or a despill whose retry could not start freed the tier
    /// under the write. With no await there is no orphan to free anything under: the method returns, or throws,
    /// once nothing of it runs. The thread a level's write used to run on is the caller's now: the same one
    /// blocked thread per flush, one hop fewer.</para>
    /// </remarks>
    private List<SegmentInfo> FlushTierByLevel(
        HotTierSegment hot, ulong firstSegId, CancellationToken ct, bool skipPublishedLevels = false, byte publishedLevels = 0)
    {
        int[] order = SegmentWriter.ComputeSortOrder(hot);

        var perLevel = new int[LevelSegmentSlots][];
        var counts   = new int[LevelSegmentSlots];
        var written  = new List<SegmentInfo>(LevelSegmentSlots);
        try
        {
            SplitOrderByLevel(hot, order, perLevel, counts);

            for (int lvl = 0; lvl < LevelSegmentSlots; lvl++)
            {
                int n = counts[lvl];
                if (n == 0) continue;

                var segId = new SegmentId(firstSegId + (ulong)lvl);
                if ((publishedLevels & (1 << lvl)) != 0)
                {
                    _logger.LogInformation(
                        "Despill: level {Level} of block {Block} was published by an earlier run — {Count} event(s) not rewritten",
                        (Ameto.Core.LogLevel)lvl, firstSegId, n);
                    continue;
                }
                if (skipPublishedLevels && SegmentFileExists(segId.Value))
                {
                    _logger.LogInformation(
                        "WAL recovery: level {Level} is already published as segment {Id} — {Count} event(s) not rewritten",
                        (Ameto.Core.LogLevel)lvl, segId.Value, n);
                    continue;
                }

                _beforeLevelWriteForTest?.Invoke(lvl);

                // A RENTED array is longer than its level's event count, so every consumer
                // below is told how much of it is real. The writer would otherwise stage the
                // rent's tail — stale tier indices from a previous flush — as events.
                var subset  = perLevel[lvl];
                var segPath = BuildSegmentPath(segId, hot, subset, n);
                // Where the level's Task.Run took its token: a level not begun is not begun after a cancellation.
                ct.ThrowIfCancellationRequested();
                written.Add(FlushToCold(hot, segId, segPath, subset, n));
                _afterLevelPublished?.Invoke(lvl);
            }
        }
        finally
        {
            // Returned only here: each level's array is read by the write it was handed to,
            // and that write runs inside the loop, so nothing below still holds one.
            for (int lvl = 0; lvl < LevelSegmentSlots; lvl++)
                if (perLevel[lvl] is { } a) ArrayPool<int>.Shared.Return(a);
        }

        // ── MARKER LAST. Every level is on disk and fsynced (SegmentWriter.Finalise flushes to
        //    the platter before the move), so this file is the durable "the block is complete"
        //    record the WAL delete keys off. Written THROUGH for the same reason the merge
        //    manifest is: the protocol is an ordering between these files and an unlink, and an
        //    ordering only the page cache observes does not survive a power loss.
        WriteFlushCompletionMarker(firstSegId, written);
        return written;
    }

    /// <summary>
    /// Partitions a tier's sort order by log level: <paramref name="perLevel"/>[l] comes back
    /// holding <paramref name="counts"/>[l] tier indices, still ascending by (timestamp, id).
    ///
    /// <para>COUNT, THEN FILL, into POOLED arrays. The straightforward
    /// <c>(perLevel[lvl] ??= new List&lt;int&gt;()).Add(…)</c> followed by <c>ToArray()</c> cost
    /// the dominant level three large-object copies per flush: the list doubling its way up to
    /// ~800 KB — every step past 85 KB an LOH allocation of immediately-dead bytes — and then
    /// one more full-size copy to hand the writer an array. Counting first costs one extra pass
    /// over a rented BYTE array, which is where the first pass parks each event's level, so the
    /// expensive part (a random <c>GetHeader</c> into a ~12.5 MB header set) still happens
    /// exactly once per event.</para>
    ///
    /// <para>The arrays come from <see cref="ArrayPool{T}"/> and are therefore LONGER than their
    /// level's count — every consumer must be told how much of one is real, or it stages the
    /// rent's tail (stale tier indices from an earlier flush) as events. The caller returns them.</para>
    /// </summary>
    internal static void SplitOrderByLevel(HotTierSegment hot, int[] order, int[]?[] perLevel, int[] counts)
    {
        var levels = ArrayPool<byte>.Shared.Rent(order.Length);
        try
        {
            for (int oi = 0; oi < order.Length; oi++)
            {
                int lvl = (int)hot.GetHeader(order[oi]).Level;
                if ((uint)lvl >= LevelSegmentSlots) lvl = (int)Ameto.Core.LogLevel.Information;   // defensive
                levels[oi] = (byte)lvl;
                counts[lvl]++;
            }

            for (int lvl = 0; lvl < LevelSegmentSlots; lvl++)
                if (counts[lvl] > 0) perLevel[lvl] = ArrayPool<int>.Shared.Rent(counts[lvl]);

            Span<int> fill = stackalloc int[LevelSegmentSlots];
            for (int oi = 0; oi < order.Length; oi++)
            {
                int lvl = levels[oi];
                perLevel[lvl]![fill[lvl]++] = order[oi];
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(levels);
        }
    }

    /// <summary>True when a segment file carrying <paramref name="segId"/> is on disk.</summary>
    private bool SegmentFileExists(ulong segId)
    {
        foreach (var _ in Directory.EnumerateFiles(_segDir, $"{_options.NodeId.Value}-{segId}-*.seg"))
            return true;
        return false;
    }

    /// <summary>
    /// Path of the record that a tier's whole level block reached disk. It lives beside the WAL
    /// it certifies rather than among the segments: its lifetime is exactly that WAL's — created
    /// after the last level is published, deleted immediately after the WAL — and the segment
    /// directory is enumerated by the catalog load, the merge planner and every retention pass.
    /// </summary>
    private string FlushMarkerPath(ulong firstSegId) =>
        Path.Combine(_walDir, $"{_options.NodeId.Value}-{firstSegId}.flushed");

    /// <summary>
    /// Writes and fsyncs the completion marker for a level block. Failure to write it is NOT
    /// fatal to the flush — the segments are already durable — it only costs a re-flush of the
    /// levels the next restart cannot prove were published, so it is logged and swallowed.
    /// </summary>
    private void WriteFlushCompletionMarker(ulong firstSegId, List<SegmentInfo> written)
    {
        string path = FlushMarkerPath(firstSegId);
        try
        {
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None,
                                          4096, FileOptions.WriteThrough);
            using (var w = new StreamWriter(fs, leaveOpen: true))
            {
                // The names are for diagnostics only — recovery decides on the file's EXISTENCE,
                // exactly as merge recovery decides on the manifest's.
                for (int i = 0; i < written.Count; i++) w.WriteLine(Path.GetFileName(written[i].FilePath));
                w.Flush();
            }
            fs.Flush(flushToDisk: true);
        }
        catch (Exception ex)
        {
            // Never throws (round-6 review R5-M7): the marker is the flush's last step, so a flush that
            // failed has written none of its own — what a despill's give-up relies on to give up without
            // a removal (AbandonDespilledTier) — and a throw from this line was a failed flush with one.
            try { _logger.LogWarning(ex, "Failed to write flush completion marker {Path} — the WAL will be replayed on restart", path); }
            catch (Exception) { /* the line is lost */ }
        }
    }

    /// <summary>
    /// Round-5 H-A. Removes a block's completion marker so that no power loss brings it back, before
    /// anything its presence would make wrong: the unlink of a level it vouches for. The marker is
    /// written last in <see cref="FlushTierByLevelAsync"/>, BEFORE the publish, so a publish that failed
    /// left a marker over levels nobody registered; the retry and the despill's give-up then unlinked
    /// those levels under it, and the next start's replay ("already flushed"), or the block's next
    /// despill, deleted the WAL or the spill file unread — the whole block lost. Throws when it cannot
    /// say the marker is gone for good; the caller then unlinks nothing.
    ///
    /// <para>Durable, because recovery reads the marker's NAME and nothing else. Elsewhere than Windows
    /// an unlink and an fsync of the directory; on Windows, where a delete is committed lazily, a
    /// write-through move to a name nothing reads (<see cref="VoidedMarkerPath"/>) and then a plain
    /// delete of that, which the next start sweeps if it is lost.</para>
    ///
    /// <para>A marker that is not there — gone, as the file system says it (<see cref="Look"/>) — is the
    /// common case, a give-up whose flush never wrote one, and needs neither (round-6 review, the LOW of
    /// two reviewers): the directory was fsynced, and a failed fsync thrown, for a marker that never was,
    /// so on a mount whose directory fsync fails every retry failed for good at its first step, every
    /// despill give-up parked and every failed-replay hand-off threw. A look that fails is not "gone":
    /// the removal is tried, and made durable, as for a marker that is there.</para>
    ///
    /// <para><paramref name="marker"/> and <paramref name="voided"/>, when the caller has them: made
    /// before the despill whose give-up runs this in an out of memory (round-6 review R5-M7).</para>
    /// </summary>
    private void RemoveFlushMarkerDurably(ulong firstSegId, string? marker = null, string? voided = null)
    {
        _removeFlushMarkerForTest?.Invoke(firstSegId);
        marker ??= FlushMarkerPath(firstSegId);
        if (Look(marker) == Presence.Gone) return;
        if (OperatingSystem.IsWindows())
        {
            voided ??= VoidedMarkerPath(firstSegId);
            try { DurableFile.Replace(marker, voided); }
            catch (IOException ex) when (ex.HResult == unchecked((int)0x80070002)) { return; }   // ERROR_FILE_NOT_FOUND: gone since the look
            try { File.Delete(voided); }
            catch (Exception) { /* a name nothing reads; swept at the next start */ }
            return;
        }

        File.Delete(marker);   // a file that is not there is no error; anything else throws
        if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && !SyncWalDirectory())
            throw new IOException($"The removal of {marker} could not be made durable: the fsync of {_walDir} failed");
    }

    /// <summary>fsync of the WAL directory (<see cref="DurableFile.SyncDirectory"/>), or the test's answer.</summary>
    private bool SyncWalDirectory() => _syncWalDirectoryForTest?.Invoke() ?? DurableFile.SyncDirectory(_walDir);

    /// <summary>Test seam: answers the WAL directory's fsync (false: it failed). Null in production.</summary>
    internal Func<bool>? _syncWalDirectoryForTest;

    /// <summary>Where <see cref="RemoveFlushMarkerDurably"/> moves a marker on Windows: a name no recovery reads, swept at the start.</summary>
    private string VoidedMarkerPath(ulong firstSegId) =>
        Path.Combine(_walDir, $"{_options.NodeId.Value}-{firstSegId}{VoidedMarkerExtension}");

    /// <summary>The extension of a completion marker a retry or a give-up voided (see <see cref="RemoveFlushMarkerDurably"/>).</summary>
    private const string VoidedMarkerExtension = ".voided";

    /// <summary>Test seam: runs as a block's marker is about to be removed; throwing from it is a marker that cannot be. Null in production.</summary>
    internal Action<ulong>? _removeFlushMarkerForTest;

    /// <summary>
    /// Test seam: called with the tier as a level write begins, on its thread, before it reads anything
    /// — how a test holds a write and sees whether its tier is freed or written again beside it. An
    /// <see cref="AsyncLocal{T}"/>: the startup replay's flush runs in the constructor. Null in production.
    /// </summary>
    internal static readonly AsyncLocal<Action<HotTierSegment>?> LevelWriteStartingForTest = new();

    /// <summary>
    /// Writes one level of a frozen tier into its segment, on the calling thread (see <see cref="FlushTierByLevel"/>:
    /// it was a Task.Run its caller awaited, and a failed registration of that await left it reading the tier for
    /// nobody).
    /// </summary>
    /// <param name="orderCount">
    /// How many of <paramref name="order_"/>'s entries are this segment's, or -1 for all of it.
    /// A level-split flush hands over a POOLED array, which is longer than the level it holds.
    /// </param>
    private SegmentInfo FlushToCold(HotTierSegment hot, SegmentId segId, string segPath, int[]? order_ = null, int orderCount = -1)
    {
        LevelWriteStartingForTest.Value?.Invoke(hot);
        // One sort order shared by the index build and the block writer: posting-list
        // offsets become file ordinals, which the reader maps back to blocks/rows.
        // A caller-supplied order may be a SUBSET of the tier (level-split flush).
        int[] order = order_ ?? SegmentWriter.ComputeSortOrder(hot);
        int   count = orderCount >= 0 ? orderCount : order.Length;

        // The writer drives the index build now, one INDEX GROUP at a time: it knows
        // where the group's payload budget falls, and only it can interleave a group's
        // sections between its own blocks. Building the whole file up front is what
        // made index memory scale with segment size — the ceiling that kept segments
        // small in the first place.

        // Write to a temp file first; rename to final path only after Finalise()
        // succeeds. This prevents corrupt .seg files when the process is killed mid-flush.
        string tmpPath = segPath + ".tmp";
        try
        {
            SegmentInfo info;
            using (var writer = new SegmentWriter(tmpPath, _groupPayloadBudgetBytes)
                                { WritesCountsSummary = _segmentsCarryCounts })
            {
                writer.WriteEvents(new HotTierEventSource(hot, TemplatePool, order, 0, count), IndexSinkFactory);
                info = writer.Finalise(_options.NodeId, segId);
            } // FileStream closed here before Move
            File.Move(tmpPath, segPath, overwrite: false);
            // SegmentWriter captured tmpPath as FilePath; rewrite it to
            // point at the final segment file so subsequent queries can
            // open it. Without this, queries silently fail (file not
            // found) until the next restart re-scans the segment dir.
            return new SegmentInfo
            {
                Id                = info.Id,
                NodeId            = info.NodeId,
                FilePath          = segPath,
                MinTimestampTicks = info.MinTimestampTicks,
                MaxTimestampTicks = info.MaxTimestampTicks,
                EventCount        = info.EventCount,
                MinLevel          = info.MinLevel,
                CompressedBytes   = info.CompressedBytes,
                UncompressedBytes = info.UncompressedBytes,
            };
        }
        catch
        {
            try { File.Delete(tmpPath); } catch { /* best-effort cleanup */ }
            throw;
        }
    }

    // ── Retention ─────────────────────────────────────────────────────────────

    public async Task<RetentionRunResult> EnforceRetentionAsync(CancellationToken ct = default)
    {
        // Files an earlier pass could not unlink because a query held them open.
        RetryPendingSegmentDeletes();

        var now     = DateTimeOffset.UtcNow;
        var policy  = _retentionStore.GetPolicy();
        var expired = _segments.Values
            .Where(s => s.IsExpired(policy, now))
            .ToList();

        foreach (var seg in expired)
        {
            await DeleteSegmentAsync(SegmentKey.Of(seg), ct);
            _logger.LogInformation("Retention: deleted segment {Id} (expires {Max})", seg.Id, seg.MaxTimestamp);
        }

        return new RetentionRunResult(expired.Count, expired.Sum(s => s.CompressedBytes), 0, 0, now);
    }

    // ── Startup recovery ──────────────────────────────────────────────────────

    /// <summary>
    /// Seeds <see cref="_nextSegmentId"/> from segment file NAMES only — must run
    /// synchronously before the first flush so new segments never reuse an id,
    /// while the expensive per-file catalog load happens in the background.
    ///
    /// <para>Counts EVERY node's files, replicas included, which is deliberate rather than
    /// left over. Since the catalog is keyed by <see cref="SegmentKey"/> a peer's id is no
    /// longer something the local counter has to avoid, but <see cref="ImportSegment"/> raises
    /// the floor past an imported id at run time, and a restart that did not would let the
    /// allocator fall back behind ids it had already skipped.</para>
    /// </summary>
    private void InitNextSegmentIdFromFileNames()
    {
        foreach (var file in Directory.EnumerateFiles(_segDir, "*.seg"))
        {
            // {nodeId}-{segId}-{minTs}-{maxTs}.seg, or {nodeId}-{segId}.seg for a replica
            var parts = Path.GetFileNameWithoutExtension(file).Split('-');
            // An id near the end of the id space is no file this store wrote, and would wrap the floor
            // (see ReserveWalBlock): the catalog scan decides what the file is; the allocator ignores it.
            if (parts.Length >= 2 && ulong.TryParse(parts[1], out var segId) && IsUsableBlockId(segId))
                AdvanceSegmentIdFloor(segId + 1);
        }
    }

    /// <summary>
    /// Deletes temp files left behind by an interrupted flush, merge or re-compression.
    /// Called ONCE, from the constructor, before the background catalog scan is started and
    /// before any endpoint can stage a body -- see the constructor comment for why running
    /// this any later races the two live writers whose files match these masks.
    /// </summary>
    private void SweepLeftoverTempFiles()
    {
        foreach (var pattern in new[] { "*.seg.tmp", "*.hctmp" })
            foreach (var tmp in Directory.EnumerateFiles(_segDir, pattern))
            {
                try { File.Delete(tmp); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete leftover temp segment {File}", tmp); }
            }
    }

    /// <summary>
    /// The boot scan of a test engine built to hold it (see the constructor's <c>bootScanHeldUntil</c>).
    /// The hold ends with the engine: shutdown cancels the wait, the scan never starts, and this task
    /// ends Canceled like a scan stopped on its way (see <see cref="_catalogLoad"/>).
    ///
    /// <para>Canceled for SHUTDOWN alone, as <c>Task.Run</c> keeps it for the constructor's own
    /// scan. An async method ends Canceled for any cancellation that leaves it — a hold that was
    /// itself cancelled, one a seam threw out of the scan — and a store whose scan never ran
    /// would then read Loading for good, a merge Busy for good. Such a scan failed: it faults.</para>
    /// </summary>
    private async Task LoadSegmentCatalogOnceReleasedAsync(Task release)
    {
        try
        {
            await release.WaitAsync(_shutdown).ConfigureAwait(false);
            LoadSegmentCatalog();
        }
        catch (OperationCanceledException ex) when (!_shutdown.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                "The boot catalog scan was cancelled, and not by the engine's shutdown: it did not run to its end", ex);
        }
    }

    /// <summary>
    /// Rebuilds the catalog from the segments directory. Started by the constructor as a
    /// BACKGROUND task, so it runs with ingest and the HTTP endpoints already up.
    ///
    /// <para>internal, not private, so a test can put it under contention with an import
    /// directly — the same reason the segment-id allocator's three entry points are internal.
    /// Through the constructor there is nothing to time against: the scan is a task nobody can
    /// step, and by the time a test holds the engine it has usually finished.</para>
    ///
    /// <para><b>Shutdown stops it</b>, between two files (see <see cref="LoadSegmentCatalogCore"/>):
    /// it then throws <see cref="OperationCanceledException"/> for the engine's shutdown token —
    /// which is what ends the constructor's task Canceled — having said so once, at Information.
    /// Not the Error of a scan that failed: nothing is wrong with the directory, and the next start
    /// reads it whole.</para>
    /// </summary>
    internal void LoadSegmentCatalog()
    {
        // From before the directory is listed until the scan ends, every delete records its path
        // for it (see _deletedDuringCatalogScan). A delete before this line either unlinked its
        // file before the listing or parked it, and the scan sees both.
        lock (_scanDeleteGate)
        {
            _catalogScansRunning++;
            _deletedDuringCatalogScan ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        try
        {
            _beforeCatalogScanForTest?.Invoke();
            LoadSegmentCatalogCore(_shutdown);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Stopped, not failed. Guarded: a line that throws from here would replace the
            // cancellation, the task would end Faulted, and a store on its way down read Degraded.
            try { StorageEngineLog.CatalogScanStopped(_logger, _segDir, _segments.Count); }
            catch (Exception) { /* the line is lost; the stop is not */ }
            throw;
        }
        catch (Exception ex)
        {
            // Rethrown: CatalogLoaded faults as it always has. Logged here, where the failure is, and
            // not by whoever awaits the task — the maintenance loop's warning says only that it goes
            // on, and a test's await says nothing to an operator.
            StorageEngineLog.CatalogScanFailed(_logger, ex, _segDir);
            throw;
        }
        finally
        {
            // Recording stops with the last scan, and what it recorded goes with it.
            lock (_scanDeleteGate)
            {
                if (--_catalogScansRunning == 0) _deletedDuringCatalogScan = null;
            }
        }
    }

    /// <summary>
    /// The scan itself. <paramref name="stop"/> is the engine's shutdown token, and the scan asks it
    /// BETWEEN FILES: before the sweep's first manifest and between two of them, between the sweep
    /// and the listing of the directory, before each listed segment, and before another attempt at
    /// one that would not open. A segment read whole is registered as on any other day, and a
    /// manifest begun is recovered to its end. It asks once more before it acts on a read that
    /// FAILED: a failure met once shutdown has begun is left for the next start to judge — nothing
    /// is set aside for it and nothing counted against the store (a file the scan had begun to set
    /// aside before the stop, it finishes). So a shutdown waits for one unit of the scan at most —
    /// one segment's read, the listing, or one manifest's recovery, which can be the read of a whole
    /// merge output — not for the thousands of files a large store lists (tens of seconds of scan),
    /// and what the scan leaves behind is what a crash at the same point would: files the next
    /// start reads.
    ///
    /// <para>It used to run on after <see cref="DisposeAsync"/> had returned — opening segments
    /// (a handle and a mapping each, which on Windows keep a file from being deleted), registering
    /// them, finishing interrupted merges, renaming torn files aside, and logging — in an engine
    /// whose host believed storage was down, and beside the scan of a new engine opened on the same
    /// directory.</para>
    /// </summary>
    private void LoadSegmentCatalogCore(CancellationToken stop)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // A scan released, or run by hand, once shutdown has begun does nothing at all.
        stop.ThrowIfCancellationRequested();

        // Finish merges interrupted between publishing the merged segment and
        // deleting its sources — otherwise those events would be served twice. Before the
        // listing and inside this scan's recording window: a source it cannot unlink is parked
        // and one it unlinks is recorded, so the enumeration below skips it either way (#98).
        RecoverInterruptedMerges(stop);

        // And between the sweep and the listing: a stop that came while the sweep was in its last
        // manifest. Without this the directory was still listed and sorted — a store with no segment
        // in it then read as scanned to its end — and a listing is not always harmless once the
        // engine is gone: of a directory its host has removed by then, it is a scan that FAILED.
        stop.ThrowIfCancellationRequested();

        // Sorted, and a key is claimed once. The assignment this replaces was unconditional and
        // ran in Directory.EnumerateFiles order, so a directory already holding two files under
        // one key dropped one of them from the catalog at every start — silently, and not
        // necessarily the same one twice. Leaving the catalog is leaving queries, retention and
        // the merge planner at once, since all three read it rather than the directory, so the
        // dropped file was served by nobody, expired by nothing and compacted by no merge while
        // holding its bytes for the life of the install. That is bug #43 in full, reached without
        // any import running: an install upgraded from a build that registered the intruder, an
        // endpoint whose unlink of a refused body failed, a restore from backup, an operator copy.
        //
        // One arrangement can produce it — a locally written {node}-{id}-{min}-{max}.seg and a
        // replica {node}-{id}.seg — because two files can share the replica name only by being
        // the same file. Ordinal order puts the local one first ('-' sorts below '.'), and that
        // is the file this node cannot get back: a replica's owner still holds it and can push it
        // again. It is also the same rule the import applies while running, which is what makes a
        // refusal survive the restart that follows it — the segment already held keeps the key.
        //
        // The loser is not deleted. Which of two files is the wrong one is not this node's to
        // decide, and the cost of being wrong is unrecoverable; the cost of keeping it is disk
        // and an error at every start, which is how an operator finds out at all.
        var files = Directory.GetFiles(_segDir, "*.seg");
        Array.Sort(files, StringComparer.Ordinal);
        long retryTicksLeft = CatalogReadRetryBudget.Ticks;
        foreach (var file in files)
        {
            // Where shutdown stops the scan: no file is opened once it has begun.
            stop.ThrowIfCancellationRequested();
            try
            {
                // Closed before the gate: nothing below reads the file, and on Windows a mapping
                // held while waiting for the gate is what made a delete of this very file fail
                // its unlink and park. Retried there if the failure may clear by itself (#119).
                SegmentInfo info = ReadCatalogSegmentInfo(file, ref retryTicksLeft, stop);
                var key = SegmentKey.Of(info);

                _beforeScanRegistersSegment?.Invoke(file);

                // Retention runs while this scan is still walking the directory, so a segment the
                // catalog has already let go can reach this line in two states, and neither may
                // be registered again:
                // - PARKED: the delete removed the entry, but its unlink failed because a query,
                //   or this scan while reading the file, held it open. Registering it put the
                //   expired segment back in service, and the parked retry then found the catalog
                //   naming its path, took that for a re-import and dropped the delete, until the
                //   next retention pass.
                // - DELETED: the delete ran while this scan was running, and recorded the path
                //   in _deletedDuringCatalogScan whatever its unlink did. Typically the unlink
                //   succeeded after this scan opened the file (Linux unlinks a mapped file;
                //   everywhere, once the reader above is closed), so nothing was parked, and
                //   registering it added an entry for a file that no longer exists: every header
                //   count over its window was Partial and every merge that picked it failed,
                //   until the next retention pass removed the entry. The record, not File.Exists,
                //   is what tells: File.Exists also says false when NFS or SMB fails the probe,
                //   and a live segment skipped on that stayed unserved until the next restart.
                //
                // Under _scanDeleteGate, which DeleteSegmentAsync holds across removing the entry,
                // recording the path, unlinking the file and parking a failed unlink, and a merge's
                // commit across removing its sources' entries, recording their paths and parking
                // every one of them until its unlink (see CommitMerge). What that
                // gives is atomicity against a delete, not a fresh reading: the info above was
                // read before the gate and says nothing about a delete since. A delete of this key
                // is instead either wholly before these checks -- and left a park or a record,
                // both seen here -- or wholly after the add, and removes the entry the add made.
                // A delete from before the scan began recorded nothing: its unlink either
                // succeeded before the directory was listed, or was parked, and a retry that
                // settles the parked path during the scan records it before unparking it (see
                // TryCompletePendingSegmentDelete). What that does not
                // cover is such a delete whose unlink failed and was NOT parked (past
                // PendingSegmentDeleteCap, or an exception no retry fixes): the file is still on
                // disk, is registered again, and the next retention pass deletes it again. (The
                // same failure during the scan is recorded, so the file stays on disk unserved
                // until the next start, as it does when no scan runs.) Not under _importLock,
                // which an import holds across its publish while this scan must still be able to
                // land (see ImportSegment).
                ScanSkip skip;
                bool     added;
                lock (_scanDeleteGate)
                {
                    skip  = ScanSkipUnderGate(file);
                    added = skip == ScanSkip.None && _segments.TryAdd(key, info);
                }
                if (LogScanSkip(skip, file, error: null)) continue;
                if (added) continue;

                // A live flush or import may have registered this very file while the scan was
                // running — the scan is a background task, not a barrier — so only a genuinely
                // different segment under the key is the collision being reported.
                if (_segments.TryGetValue(key, out var kept))
                {
                    if (!IsTheSameSegment(kept, info))
                        _logger.LogError(
                            "Segment {File} carries {Key}, which is already held by {Existing}. Two nodes " +
                            "are configured as NodeId {Node}, or a file was copied in from another node. " +
                            "The first is served, retained and merged; this one is NOT, and holds its disk " +
                            "until one of the two is removed or the nodes are renumbered.",
                            file, key, kept.FilePath, info.NodeId);
                    else
                        // The same FILE: an import or a flush publication beat the scan to the
                        // key, and the five-field comparison includes the path, so two DISTINCT
                        // files can never land here -- they differ in path and take the error
                        // branch above. Debug, because this is the expected overlap of a
                        // background scan with a live writer, and nothing is lost or unserved.
                        _logger.LogDebug(
                            "Segment {File} was already registered under {Key} before the scan reached it.",
                            file, key);
                }
            }
            catch (Exception ex)
            {
                // Shutdown first: the stop itself, thrown from between two attempts at this file —
                // and a failure met once shutdown has begun, which is nobody's verdict. Nothing is
                // set aside, called unreachable or counted against the store by a scan that is
                // ending anyway; the next start reads the file and decides.
                if (stop.IsCancellationRequested)
                {
                    // Not dropped without a word, though. Guarded: a throw from here would leave as
                    // the scan failing as a whole — its Error, and a store Degraded on its way down.
                    if (ex is not OperationCanceledException)
                    {
                        try
                        {
                            _logger.LogDebug(ex,
                                "Segment {File} could not be read while the engine was shutting down; the catalog scan " +
                                "stops here, and the next start reads the file and decides what it is", file);
                        }
                        catch (Exception) { /* the line is lost; the stop is not */ }
                    }
                    stop.ThrowIfCancellationRequested();
                }

                // Not unreadable: a delete got there first. Retention runs beside this scan, so a
                // delete can reach a file between the listing above and the open, unlink it
                // (always on Linux; on Windows whenever no query holds it) and record it, or park
                // it. The open then throws, FileNotFoundException for the unlinked file, and this
                // branch used to quarantine it: an Error calling a segment "served by nobody" that
                // the delete had just meant to serve nobody, then a Warning when the rename found no
                // file. One false pair per expired file on a big catalog whose retention starts
                // right after boot. The park and the record decide it, read under the same gate as
                // the registration above and by the same rule. Not FileNotFoundException, and not
                // File.Exists: a file that vanished with no delete of ours, or a probe a failing NFS
                // or SMB mount answers false for a live segment, would then be skipped at Debug and
                // nobody told. The record says what a delete did and nothing else.
                ScanSkip skip;
                lock (_scanDeleteGate) skip = ScanSkipUnderGate(file);
                if (LogScanSkip(skip, file, ex)) continue;

                // A NEWER FORMAT IS NEITHER (#119 review F2): not torn bytes to set aside — .seg.corrupt
                // is enumerated by nothing, so a build that reads the file would never see it again —
                // and not a load left unfinished, since no restart of THIS build reads it. Kept under
                // its name and out of the catalog, one Error naming its version, the store not
                // Degraded; its id stays reserved, the allocator counting file names.
                if (ex is NewerSegmentFormatException newer)
                {
                    StorageEngineLog.CatalogSegmentNewerFormat(_logger, ex, file, newer.Version);
                    continue;
                }

                // NOT ABOUT THE BYTES: LEFT WHERE IT IS (#119 review — #108's rule for metrics and
                // traces). This branch set aside whatever the open threw: a segment an antivirus or
                // a backup agent held for a moment, one on a share that blinked, one a process out
                // of handles could not open — every byte of it good, renamed .seg.corrupt and served
                // by nobody until an operator renamed it back. ReadCatalogSegmentInfo has retried
                // such a failure; one that outlasted the retries is the LAST attempt's, and it leaves
                // the file under its name, out of this run's catalog, for the next start to read:
                // the store is Degraded until then, its alert rules not evaluated on the part it
                // holds. That includes a file gone with no delete of ours recorded — skipped quietly
                // it would be the case the comment above refuses: a probe a failing mount answers
                // "not there" for a live segment. Quarantine stays for what the BYTES say
                // (FileBounds.DescribesContent): a torn frame, a file too short for a footer, a torn
                // merge output (#98) — the reader names every one of those as content, an offset or
                // a count the file cannot hold included (SegmentReader.RequireOffsetWithin,
                // RequireCountFits): a tear that surfaced as an ArgumentException or an
                // OutOfMemoryException would be kept here, the store Degraded, at every start.
                if (!FileBounds.DescribesContent(ex))
                {
                    // Recorded as UNREAD, before the scan's task completes: a level of a half-flushed block
                    // among such files has no word from the scan, and the despill keeps its block for the
                    // next start (LevelsWithoutTheScansWord).
                    if (TryParseLocalSegmentId(file, out ulong unread))
                        lock (_bootUnread) _bootUnread.Add(unread);
                    Volatile.Write(ref _catalogScanShort, 1);   // before the scan's task completes
                    StorageEngineLog.CatalogSegmentUnreachable(_logger, ex, file);
                    continue;
                }

                // Renamed aside, NOT deleted. The delete was written when "unreadable" meant a
                // header or footer that nothing could ever parse; the reader now also throws on
                // one torn block FRAME -- four bad bytes in a file whose every other block is
                // readable -- and an unlink here turned that into losing the whole segment at
                // the next start. Error, not Warning: an operator must decide what a
                // .seg.corrupt file is worth, and nothing else will ever mention it again --
                // the catalog scan, the merge planner and retention all enumerate *.seg.
                // A level of a half-flushed block among them — a spill file's, or a WAL's a crash cut
                // short (ReplayOrphanedWal) — is written again by its despill (LevelsTheScanKept),
                // which waits for this scan before it decides. Recorded as REJECTED, before the
                // rename is tried: it used to be recorded only once the rename had worked, and a
                // torn level the rename could not move (held by another process, on Windows) stayed
                // in the mask, was skipped, and its events were in no segment anyone serves.
                if (TryParseLocalSegmentId(file, out ulong torn))
                    lock (_bootQuarantined) _bootQuarantined.Add(torn);
                _logger.LogError(ex, "Quarantining unreadable segment {File} as .corrupt — kept on disk, served by nobody", file);
                try
                {
                    string aside = file + ".corrupt";
                    if (File.Exists(aside)) File.Delete(aside);   // keep one generation of quarantine
                    _beforeQuarantineMoveForTest?.Invoke(file);
                    File.Move(file, aside);
                }
                catch (Exception mvEx) { _logger.LogWarning(mvEx, "Failed to quarantine corrupt segment {File}", file); }
            }
        }
        _logger.LogInformation("Loaded {Count} segments from {Dir} in {Ms} ms", _segments.Count, _segDir, sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// The pauses between the catalog scan's attempts at a segment it could not open for a reason
    /// that is not its bytes: six attempts over ~0.8 s — the metric WAL upgrade's schedule (#105),
    /// which the metric and trace cold scans also follow (#108, #119 review).
    /// </summary>
    private static readonly TimeSpan[] CatalogReadRetryDelays =
    [
        TimeSpan.FromMilliseconds(25), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(400),
    ];

    /// <summary>
    /// What one scan may spend waiting on such segments, IN ALL — the other scans' figure: forty
    /// files a backup agent holds must not keep every log alert in Loading for half a minute. Past
    /// it, a segment that cannot be opened gets one attempt.
    /// </summary>
    private static readonly TimeSpan CatalogReadRetryBudget = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Test seam: the pause between the catalog scan's attempts at a segment, in place of
    /// <see cref="Thread.Sleep(TimeSpan)"/>. Set it on an engine built with its boot scan held. Null
    /// in production.
    /// </summary>
    internal Action<TimeSpan>? _catalogScanWaitForTest;

    /// <summary>
    /// One listed segment's info, the reader closed again — or the failure of the LAST attempt,
    /// rethrown for the scan's catch to classify (#119 review). A failure that may clear by itself
    /// is retried after each of <see cref="CatalogReadRetryDelays"/> while
    /// <paramref name="retryTicksLeft"/> lasts: one that says nothing about the bytes
    /// (<see cref="FileBounds.DescribesContent"/>), for a file no delete has let go. Content is not
    /// retried — the same bytes fail the same way — and a file parked for deletion, or deleted
    /// while the scan runs, is the delete's (see <see cref="ScanSkipUnderGate"/>), whatever a wait
    /// would show. No lock is held across a pause.
    ///
    /// <para>Shutdown (<paramref name="stop"/>) ends a pause at once, and no attempt follows it: the
    /// scan's stop is thrown from here, for the caller to pass on.</para>
    /// </summary>
    private SegmentInfo ReadCatalogSegmentInfo(string file, ref long retryTicksLeft, CancellationToken stop)
    {
        for (int attempt = 1; ; attempt++)
        {
            Exception fault;
            try
            {
                _beforeScanOpensSegment?.Invoke(file);
                using var reader = SegmentReader.Open(file, computeUncompressedBytes: true);
                _whileScanHoldsSegmentOpen?.Invoke(file);
                if (attempt > 1)
                    _logger.LogWarning("Segment {File} could not be read at first and was read on attempt {Attempt}",
                                       file, attempt);
                return reader.Info;
            }
            catch (Exception ex) { fault = ex; }

            bool letGo;
            lock (_scanDeleteGate) letGo = ScanSkipUnderGate(file) != ScanSkip.None;
            if (letGo || FileBounds.DescribesContent(fault) || fault is NewerSegmentFormatException
                || attempt > CatalogReadRetryDelays.Length || retryTicksLeft <= 0)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(fault);

            long wait = Math.Min(CatalogReadRetryDelays[attempt - 1].Ticks, retryTicksLeft);
            retryTicksLeft -= wait;
            if (_catalogScanWaitForTest is { } pause) pause(TimeSpan.FromTicks(wait));
            else                                      SleepUnlessStopped(TimeSpan.FromTicks(wait), stop);
            stop.ThrowIfCancellationRequested();   // the pause was cut short, or shutdown began during it: no next attempt
        }
    }

    /// <summary>How long the catalog scan's pause sleeps between two looks at whether shutdown has begun.</summary>
    private const int CatalogScanPauseSliceMs = 20;

    /// <summary>
    /// The catalog scan's pause before another attempt at a segment: <paramref name="wait"/>, or until
    /// shutdown begins. Slept in slices and asked in between, where a wait on the token's handle
    /// would be woken at once: that handle belongs to a source the teardown disposes, and a scan
    /// that reaches for it afterwards — it can outlast the shutdown budget — gets a throw. A pause
    /// is 400 ms at its longest and a scan spends two seconds on them in all, so the slices cost a
    /// handful of wake-ups, and shutdown waits one slice for a scan that is in one. Internal for
    /// its test.
    /// </summary>
    internal static void SleepUnlessStopped(TimeSpan wait, CancellationToken stop)
    {
        long until = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        for (long left; !stop.IsCancellationRequested && (left = until - Environment.TickCount64) > 0; )
            Thread.Sleep((int)Math.Min(left, CatalogScanPauseSliceMs));
    }

    /// <summary>Why the catalog scan leaves a file alone, if it does.</summary>
    private enum ScanSkip : byte { None, Parked, Deleted }

    /// <summary>
    /// The catalog scan's one rule for a file the catalog has let go of, whether the scan read the
    /// file or failed to: its delete is parked, or a delete removed it while the scan was running
    /// (see <see cref="_deletedDuringCatalogScan"/>). The caller holds <see cref="_scanDeleteGate"/>.
    /// </summary>
    private ScanSkip ScanSkipUnderGate(string file) =>
        _pendingSegmentDeletes.ContainsKey(file)            ? ScanSkip.Parked
        : _deletedDuringCatalogScan?.Contains(file) == true ? ScanSkip.Deleted
        : ScanSkip.None;

    /// <summary>Says at Debug why the scan skips <paramref name="file"/>; false when it does not.</summary>
    private bool LogScanSkip(ScanSkip skip, string file, Exception? error)
    {
        switch (skip)
        {
            case ScanSkip.Parked:
                _logger.LogDebug(error, "Segment {File} is waiting for its delete to complete; the catalog scan skips it", file);
                return true;
            case ScanSkip.Deleted:
                _logger.LogDebug(error, "Segment {File} was deleted while the catalog scan was running; the scan skips it", file);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Test seam: called with each orphaned WAL's path just before the startup replay reads it —
    /// throwing from it is a read that failed. An <see cref="AsyncLocal{T}"/>, as
    /// <see cref="HoldCatalogScanForTest"/> is: the replay runs in the constructor, before a test
    /// could set anything on the instance. Null in production.
    /// </summary>
    internal static readonly AsyncLocal<Action<string>?> BeforeWalReplayReadForTest = new();

    /// <summary>
    /// Test seam: called in the constructor, after the replay and the spill discovery and right before
    /// the boot log is opened — the window a crash used to leave no log in (#131). Throwing from it is
    /// that crash. An <see cref="AsyncLocal{T}"/>, like <see cref="BeforeWalReplayReadForTest"/>: it runs
    /// in the constructor — and only there, not in <see cref="OpenWalCore"/>, which every swap calls too:
    /// a value set around a constructor flows into the loops it starts. Null in production.
    /// </summary>
    internal static readonly AsyncLocal<Action?> BeforeBootWalOpenForTest = new();

    /// <summary>
    /// The logs <see cref="ReplayOrphanedWal"/> read nothing from — empty, or a header it could not
    /// read — with their pools and completion markers, waiting for the boot log to exist before they go.
    /// Filled by the replay, emptied by <see cref="DeleteLogsSpentBeforeBootWal"/>, both in the constructor.
    /// </summary>
    private readonly List<string> _logsSpentBeforeBootWal = new();

    /// <summary>
    /// Deletes what <see cref="_logsSpentBeforeBootWal"/> holds. Called once the boot log is open and
    /// so is the record on disk of the last block handed out (#131). Best-effort: a file that will not
    /// go is one the next start's replay spends again and the sweeps in <see cref="ReplayOrphanedWals"/>
    /// take once its log is gone.
    /// </summary>
    private void DeleteLogsSpentBeforeBootWal(WriteAheadLog bootWal)
    {
        foreach (var path in _logsSpentBeforeBootWal)
        {
            // Never the boot log itself: at the very end of the id space, where the allocator is not
            // raised past a log's block (AdvanceSegmentIdFloor), a spent log can be the very file
            // OpenWalCore reopened, and this would unlink the live log and its pool.
            if (path.Equals(bootWal.FilePath, StringComparison.OrdinalIgnoreCase)
                || path.Equals(bootWal.PoolPath, StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(path); }
            catch (Exception) { /* the next start takes it */ }
        }
        _logsSpentBeforeBootWal.Clear();
    }

    /// <summary>
    /// A spent log's NAME and header are the mark (#131) and stay until the boot log exists; its blocks —
    /// a whole log's pre-size, 64 MiB by default, which a live log keeps at close — go back to the volume
    /// now, before the boot log reserves its own. Deleted here, as it was before #131, the spent log was
    /// where a start on a nearly full volume found the room for its boot log: kept whole, a start that
    /// used to come up refused its boot log, and a restart loop repeated that until someone freed a whole
    /// log's room by hand — likelier the very throw the deferral guards the mark against. The next start
    /// reads a 32-byte log as it reads an empty one: the header names the block, nothing is readable, and
    /// the name has reserved the block before either is looked at. Best-effort: a log that cannot be cut
    /// is kept whole and deleted with the rest.
    /// </summary>
    private static void CutSpentLogToHeader(string walFile)
    {
        try
        {
            using var fs = new FileStream(walFile, FileMode.Open, FileAccess.Write, FileShare.Read);
            if (fs.Length > WriteAheadLog.FileHeaderBytes) fs.SetLength(WriteAheadLog.FileHeaderBytes);
        }
        catch (Exception) { /* kept whole: deleted after the boot log, with the rest */ }
    }

    /// <summary>
    /// Test seam: called with the WAL's path once the startup replay has read every entry into its
    /// recovery tier, before the tier is flushed — on the thread that read them, as
    /// <see cref="BeforeWalReplayReadForTest"/> is, so the two bracket the read. Null in production.
    /// </summary>
    internal static readonly AsyncLocal<Action<string>?> AfterWalReplayReadForTest = new();

    /// <summary>
    /// Replays every WAL left behind by a previous process, one at a time, then clears markers
    /// whose WAL is already gone.
    ///
    /// <para>A WAL is dropped only against a COMPLETION MARKER. It used to be dropped against
    /// "some segment inside its reserved block exists", which was exact only while a tier
    /// flushed to a single file. It now flushes to one file per level, published one move at a
    /// time, so that predicate answers true the instant the FIRST level lands — and the WAL it
    /// then deleted was the only copy of every level that had not been published yet. A crash,
    /// or an exception on one level, between the first move and the last was silent, total loss
    /// of the rest of the tier.</para>
    /// </summary>
    private void ReplayOrphanedWals()
    {
        // Listed first, so the set a failed hand-off adds its block to has room for every one of them
        // before any replay runs: the add then allocates nothing (round-6 review R5-M1).
        var walFiles = Directory.GetFiles(_walDir, "*.wal");
        lock (_blocksLeftByReplay) _blocksLeftByReplay.EnsureCapacity(walFiles.Length);
        foreach (var walFile in walFiles)
        {
            // Per WAL, so one unreadable log cannot strand the others behind it.
            ulong flushing = 0;
            try { ReplayOrphanedWal(walFile, ref flushing); }
            catch (Exception ex)
            {
                // Read again in THIS process, by the despill, with its backoff — not left for the next
                // start, its events served by nobody until a restart however soon the cause cleared
                // (a read the heap could not hold, a file a scanner held, a flush the disk refused).
                bool retried = false;
                try { retried = HandFailedReplayToDespill(walFile, flushing); }
                catch (Exception) { /* left for the next start */ }
                try
                {
                    _logger.LogError(ex, retried
                        ? "WAL recovery failed for {File} — the log is kept and read again in the background, backing off while it fails, until its events are in segments"
                        : "WAL recovery failed for {File} — the log is kept for the next start",
                        walFile);
                }
                catch (Exception) { /* the line is lost; the log is not */ }
            }
        }

        // Markers whose WAL is gone: the delete pair is WAL-then-marker, so a crash between
        // them leaves this. Harmless but unbounded if never collected. A spilled block's marker
        // sits beside its .spill rather than a .wal, and is the despill's to read: it says the
        // block is in segments already.
        foreach (var marker in Directory.EnumerateFiles(_walDir, "*.flushed"))
        {
            string stem = marker[..^".flushed".Length];
            if (Look(stem + ".wal") != Presence.Gone || Look(stem + SpillExtension) != Presence.Gone) continue;
            try { File.Delete(marker); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete stale flush marker {File}", marker); }
        }

        // Markers a retry or a give-up voided whose delete was lost (RemoveFlushMarkerDurably, on
        // Windows): a name no recovery reads, so nothing hangs on them; they only take a directory entry.
        foreach (var voided in Directory.EnumerateFiles(_walDir, "*" + VoidedMarkerExtension))
        {
            try { File.Delete(voided); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete voided flush marker {File}", voided); }
        }

        // Pool files whose log is gone (round-4 L18). A log's pool goes with it (DeleteLogAndMarker),
        // but that delete is best-effort, and on Windows it fails while any handle to the file is
        // open: the tick fsyncs a pool off the pool's lock, a log disposed meanwhile closes its stream
        // while that fsync still holds the handle, and the delete right behind met a sharing
        // violation. The .pool then stayed for good — nothing else lists them. Swept here, for the
        // logs and the spill files alike: nothing writes a log yet (the first opens after this), and a
        // log is created before its pool, so a pool without its log is never one being written.
        foreach (var pool in Directory.EnumerateFiles(_walDir, "*.pool"))
        {
            string log = pool[..^".pool".Length];
            if (!log.EndsWith(".wal", StringComparison.OrdinalIgnoreCase)
                && !log.EndsWith(SpillExtension, StringComparison.OrdinalIgnoreCase)) continue;
            if (Look(log) != Presence.Gone) continue;
            try { File.Delete(pool); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete pool file {File}, whose log is gone", pool); }
        }
    }

    /// <summary>What a look at a path found (<see cref="Look"/>).</summary>
    private enum Presence { There, Gone, Unknown }

    /// <summary>
    /// Whether <paramref name="path"/> is there (round-5 review L-18). <see cref="File.Exists"/> answers
    /// false for a file it could not look at as well as for one that is gone, and the sweeps that delete
    /// what a gone log leaves — its pool, its completion marker — took a failure to look (a share that
    /// did not answer, an access check) for the log's absence: a live log's pool deleted, its templates
    /// lost to its replay. <see cref="Presence.Gone"/> only when the file system says so. Every check in
    /// the log engine that decides from a file's presence whether a log, a marker or a merge's file is
    /// gone goes through here (round-6 review R5-M6), and the recovery reads open their file the same way
    /// (<see cref="WriteAheadLog.OpenForRecovery"/>).
    /// </summary>
    private static Presence Look(string path)
    {
        if (LookFailsForTest.Value is { } fails && fails(path)) return Presence.Unknown;
        // The one look every engine uses now (#138 item 7); this enum stays for the many readers in this file.
        return FileLook.Of(path) switch
        {
            FilePresence.There => Presence.There,
            FilePresence.Gone  => Presence.Gone,
            _                  => Presence.Unknown,
        };
    }

    /// <summary>Test seam: true for a path whose look fails (<see cref="Presence.Unknown"/>). A static
    /// AsyncLocal, so it reaches the constructor's startup sweeps, and only the test's flows.</summary>
    internal static readonly AsyncLocal<Func<string, bool>?> LookFailsForTest = new();

    /// <summary>
    /// Round-4 L14: hands a WAL whose startup replay failed to the despill, which reads it again in
    /// this process — with its backoff (M5) — until its events are in segments, as it does a spill
    /// file or a WAL whose flush a crash cut short. It was left for the next start: its events served
    /// by nobody until a restart, however soon the cause cleared. Counted in
    /// <see cref="SpillFilesPending"/> meanwhile, which is what a rollback waits on.
    ///
    /// <para>False — left for the next start, as before — for a file the despill cannot take: one whose
    /// name carries no block, or a block past the last usable id; and for one whose flush completed,
    /// its marker beside it: the next start removes it, and the levels it wrote are the boot scan's.</para>
    ///
    /// <para>The levels on disk. A replay that failed before it looked (<paramref name="flushingBlock"/>
    /// 0) may have found levels an EARLIER run published: they are kept, as the branch that despills a
    /// crash-cut WAL keeps them. One that failed while reading or flushing a block with none
    /// (<paramref name="flushingBlock"/> set) wrote any there are itself — moved into place, registered
    /// by nobody — and they are deleted (recorded for a running boot scan, as every such delete is):
    /// the despill writes the whole block again, and never moves a level over a file that is there. A
    /// delete that fails is done again by the despill's own failure path, which runs whenever such a
    /// file stops its flush.</para>
    /// </summary>
    private bool HandFailedReplayToDespill(string walFile, ulong flushingBlock)
    {
        ulong segId = flushingBlock;
        if (segId == 0 && (!TryParseBlockId(walFile, out segId) || !IsUsableBlockId(segId))) return false;   // allocates nothing

        // Out of merges from here, before anything below can throw (round-6 review R5-M1): the boot
        // scan may have registered levels the failed replay moved into place, and a hand-off that
        // throws — the marker's removal allocates, and on Linux fsyncs — left the WAL for the next start
        // with those entries owned by nobody: a merge took one, and the next start wrote it again, its
        // events twice (30 for 20). In the set the merge planner skips (LevelIdsAFlushOwns), sized for
        // every WAL of the start before the first replay, so the add allocates nothing. A block that is
        // handed over leaves it below, the despill queue owning it from there; one that is not stays.
        // Before the looks too (round-7): the marker's path and the looks allocate, and an out of memory
        // there was the same hole.
        lock (_blocksLeftByReplay) _blocksLeftByReplay.Add(segId);

        // Looks, not File.Exists (round-6 review R5-M6): a log that cannot be looked at is handed over
        // (the despill reads it with its backoff), and so is one whose marker cannot be (the despill's
        // own check waits for that look to answer); only a log that is gone, or one whose marker is
        // there, is not — and its levels are the boot scan's.
        if (Look(walFile) == Presence.Gone || Look(FlushMarkerPath(segId)) == Presence.There)
        {
            lock (_blocksLeftByReplay) _blocksLeftByReplay.Remove(segId);
            return false;
        }

        BeforeFailedReplayHandOffForTest.Value?.Invoke(walFile);
        byte published = 0;
        if (flushingBlock != 0)
            DeleteUnpublishedLevelFiles(segId);
        else
            for (int lvl = 0; lvl < LevelSegmentSlots; lvl++)
                if (SegmentFileExists(segId + (ulong)lvl)) published |= (byte)(1 << lvl);

        ReserveWalBlock(segId);
        lock (_spillQueueLock)
        {
            if (!_spillQueue.ContainsKey(segId)) _spillQueue[segId] = new QueuedSpill(walFile, published);
        }
        lock (_blocksLeftByReplay) _blocksLeftByReplay.Remove(segId);   // queued: the queue owns it now
        WakeDespill();
        return true;
    }

    /// <summary>
    /// Blocks a failed startup replay left for the next start because their hand-off to the despill threw
    /// (see <see cref="HandFailedReplayToDespill"/>): their levels are owned — the merge planner skips them
    /// (<see cref="LevelIdsAFlushOwns"/>) — for the life of the process. At most one per WAL the start
    /// found: <see cref="ReplayOrphanedWals"/> sizes the set for all of them before the first replay
    /// (round-6 review R5-M1). Under its own lock.
    /// </summary>
    private readonly HashSet<ulong> _blocksLeftByReplay = new();

    /// <summary>Test hook: the blocks a failed replay left for the next start (<see cref="_blocksLeftByReplay"/>).</summary>
    internal int BlocksLeftByReplayForTest { get { lock (_blocksLeftByReplay) return _blocksLeftByReplay.Count; } }

    /// <summary>
    /// Test seam: called with the WAL's path as a failed startup replay is about to be handed to the
    /// despill — before it deletes the levels the replay moved into place. An <see cref="AsyncLocal{T}"/>:
    /// the replay runs in the constructor. Null in production.
    /// </summary>
    internal static readonly AsyncLocal<Action<string>?> BeforeFailedReplayHandOffForTest = new();

    /// <param name="flushing">
    /// Set to the block once the replay is past the check for levels an earlier run published, and so
    /// reads and flushes a block with no level on disk: a failure from there on leaves only level files
    /// of its own (see <see cref="HandFailedReplayToDespill"/>). Left 0 before that.
    /// </param>
    private void ReplayOrphanedWal(string walFile, ref ulong flushing)
    {
        // The block the file is NAMED after is spent before a byte of it is read. It used to be
        // reserved only once a read had worked (from the header, below — still done), so a read that
        // failed — out of memory, the file held by a scanner — left it free: the first WAL this run
        // opened could be handed that block, and with it the same file name. It reopened the file,
        // appended after the entries no replay had read, and its own flush deleted them:
        // acknowledged events lost. The file is now left for the next start whatever happens here.
        if (TryParseBlockId(walFile, out ulong namedBlock)) ReserveWalBlock(namedBlock);
        BeforeWalReplayReadForTest.Value?.Invoke(walFile);

        string poolPath = walFile + ".pool";
        // Read where it lies, one entry at a time, straight into the tier below: the replay used to
        // collect every entry first, payloads copied into the heap, and held the log twice — that
        // list beside the tier it filled. Disposed (unmapped) before the file is deleted: on Windows
        // a mapped file cannot be.
        using var reader = WriteAheadLog.RecoveryReader.Open(walFile);
        ulong  segId          = reader.SegmentId;
        ushort version        = reader.Version;
        bool   recordsEntries = reader.HeaderRecordsEntries;

        // A block past the last usable id, by its name or its header: its levels' ids would wrap past
        // zero onto other blocks. Not this store's — left in place, not replayed, never deleted.
        if ((namedBlock != 0 && !IsUsableBlockId(namedBlock)) || !IsUsableBlockId(segId))
        {
            _logger.LogError(
                "WAL {File} names block {Block}, past the last block id this store can use: left in place, not replayed",
                walFile, IsUsableBlockId(segId) ? namedBlock : segId);
            return;
        }

        // Written by a LATER release, in a format this one cannot read — a rollback is how one gets
        // here. Cleaning it up as the branch below does with what it cannot read is what every
        // release before log WAL v5 does to a v5 log, and it throws away every acknowledged event
        // the log holds. Left in place, the release that wrote it replays it when it starts again.
        // Its block is reserved all the same, so nothing written meanwhile takes the ids that
        // replay will write into; and this runs again at every start for as long as it stays.
        //
        // Kept whether or not its header records entries — this release cannot read the rest of it —
        // but only a log that may hold events is an Error. The other kind is what the most common
        // rollback leaves: the empty log of a clean stop. Reported as holding events, it raised an
        // Error at every start, for a preallocated file nobody could tell was empty.
        if (version > WriteAheadLog.FormatVersion)
        {
            ReserveWalBlock(segId);
            if (recordsEntries)
                _logger.LogError(
                    "WAL {File} is format v{Version}, newer than this release reads (v{Current}): left in place, not " +
                    "replayed. Its events come back when the release that wrote it starts again; delete the file and " +
                    "its .pool only to give them up.",
                    walFile, version, WriteAheadLog.FormatVersion);
            else
                _logger.LogInformation(
                    "WAL {File} is format v{Version}, newer than this release reads (v{Current}); its header records " +
                    "no entries — the log a clean stop of that release leaves. Left in place for the release that wrote it.",
                    walFile, version, WriteAheadLog.FormatVersion);
            return;
        }

        // The block this WAL names is spent whatever happens next — its levels are either
        // already on disk or about to be written below. Burning it here stops a later flush or
        // merge being handed an id that already carries a file: the allocator is seeded from
        // segment file NAMES, and a block whose flush never produced one leaves it behind.
        if (segId != 0) ReserveWalBlock(segId);

        // The flush of this WAL completed — every level reached disk before the marker did.
        // Read off the FILESYSTEM, not off _segments: the catalog load runs in the background
        // (it opens every file), so a catalog lookup here races the enumeration that would
        // answer it, and losing that race replays a WAL whose events are already cold. Asked
        // before the log is read at all: a flushed log needs nothing from its entries. It was asked
        // after the first one was read, and a first entry that could not be read — an
        // out-of-memory decoding its exception — failed, at every start, the replay of a log that
        // only had to be deleted.
        //
        // Asked as a look (round-6 review R5-M6): File.Exists answered false for a marker it could not
        // look at as well, and the log was replayed — every level of a flushed block written a second
        // time. A marker that cannot be looked at answers neither way: the log is read again, by the
        // despill, whose own check waits for the look to answer (the catch hands it over).
        if (segId != 0)
        {
            switch (Look(FlushMarkerPath(segId)))
            {
                case Presence.There:
                    reader.Dispose();
                    _logger.LogInformation("WAL {File} already flushed — removing", walFile);
                    DeleteLogAndMarker(walFile, segId);   // the marker stays while the WAL does
                    return;
                case Presence.Unknown:
                    throw new IOException(
                        $"Whether the flush of WAL {walFile} completed cannot be told: its completion marker could not be looked at");
            }
        }

        // Empty or corrupt WAL — spent, and cleaned up once the boot log exists.
        //
        // NOT DELETED HERE (#131). The empty log a clean stop leaves is the only record on disk of the
        // last block that run handed out: the allocator seeds itself from segment file NAMES, of which
        // a run that flushed nothing left none, and from the logs' names and headers. The boot log
        // that takes this one's place is created in OpenWalCore, after every orphan has been replayed
        // and the spill files discovered — seconds to minutes with a large orphan ahead in the
        // listing. A crash between this delete and that create, or a throw (a boot log the full
        // volume refuses, DiscoverSpillFiles failing), left no log on disk at all, and the next start
        // handed the same block out again: a replica holding a segment of that (node, id) answered 409
        // different-segment, and the segment written under the old id could meet a log not yet
        // replayed. So the file, its pool and its completion marker wait on a list the constructor
        // empties right after the boot log is open (DeleteLogsSpentBeforeBootWal). Until then the
        // sweeps in ReplayOrphanedWals leave the pool and the marker alone: their log is still there.
        bool any = reader.TryReadNext(out var record);
        if (segId == 0 || !any)
        {
            reader.Dispose();   // unmapped first: on Windows a mapped file can be neither cut nor deleted
            CutSpentLogToHeader(walFile);
            _logsSpentBeforeBootWal.Add(walFile);
            _logsSpentBeforeBootWal.Add(poolPath);
            if (segId != 0) _logsSpentBeforeBootWal.Add(FlushMarkerPath(segId));
            return;
        }

        // Some of the block's levels reached disk before the crash cut the flush short. Which of them
        // are whole is the boot scan's to say, and it runs in the background: trusting their presence,
        // the replay skipped a level the scan then set aside as torn, and its events were in no
        // segment anyone serves. Such a WAL is despilled instead, as a half-written spill file an
        // earlier run left is: once the scan has run, keeping only the levels it accepted, its
        // strings interned by their text (the live pool is in use by then).
        byte published = 0;
        for (int lvl = 0; lvl < LevelSegmentSlots; lvl++)
            if (SegmentFileExists(segId + (ulong)lvl)) published |= (byte)(1 << lvl);
        if (published != 0)
        {
            reader.Dispose();
            lock (_spillQueueLock) _spillQueue[segId] = new QueuedSpill(walFile, published);
            _logger.LogInformation(
                "WAL {File}: its flush got some levels out before the process stopped; the rest are written by the " +
                "despill once the boot scan has read the ones on disk", walFile);
            return;
        }

        // No level of the block is on disk: every one this replay writes is its own (HandFailedReplayToDespill).
        flushing = segId;

        // Load template pool. An empty pool used to discard the ENTIRE WAL — dropping events
        // whose payloads DID reach disk because their template strings did not. Replay them
        // template-less instead: timestamp, level, properties and exception all survive,
        // only @mt is lost, and the index below must not alias a live pool entry.
        //
        // Empty has TWO causes. Pool writes are only fsynced periodically, so power loss can zero
        // the file, or keep only part of it — that is the one this started as, and the warning
        // below counts the events whose rows it lost. But since the template pool stopped writing a
        // row for an event it could not intern, a WAL every one of whose events arrived past a
        // SATURATED pool writes no rows either, and its .pool file stays at 0 bytes with nothing
        // wrong: those entries are unpooled, need no row, and are not counted.
        var pool = WriteAheadLog.LoadPool(poolPath, version);   // which rows a zero-fill can be told from (R5-M5)

        // Restore templates into TemplatePool
        foreach (var (idx, tmpl) in pool)
            TemplatePool.ForceIntern(idx, tmpl);

        // Replay entries into a hot tier of this WAL's own — one WAL per tier, so the recovered
        // events flush into the block the WAL is NAMED from and recovery obeys exactly the same
        // marker protocol as the live flush. Pooling several WALs into one tier could not: their
        // events would land in some other block, no marker would ever be written for the WAL's
        // own, and a crash before the WAL was unlinked would replay it into duplicates.
        //
        // Sized from the WAL, not only from today's HotTier.MaxSizeBytes: a restart that lowered
        // the setting used to replay into a tier that refused the WAL's tail, and a refused event
        // was simply not counted as replayed — lost without a word. From its bytes, which bound
        // its payloads and its entries: the tier allocates its chunks as events arrive, so the
        // bound costs nothing the events themselves do not.
        using var recoveredHot = CreateRecoveryTier(reader.DataBytes);
        int count = 0, replayed = 0, withoutTemplate = 0, cut = 0;
        Dictionary<string, string>? cutRows = null;   // see CutToLimits: the events of a pool row share one cut of it
        var undecoded = new UndecodedExceptions();
        do
        {
            count++;
            undecoded.Note(in record);
            // Unpooled: the event's template had no pool row when it was logged. Its index field
            // is 0 and names nothing — resolving the 0 attached index 0's template to it. A v6
            // entry carries the text itself (InlineTemplate), attached here with no pool index —
            // claiming one could take a slot a later WAL's rows are force-interned into — and an
            // older entry never stored it, so that event replays with no template.
            //
            // Pooled: its index's row in THIS log's pool file, and only there — as the service is
            // (ServiceIndexIn). A row the file lost (a power loss before the pool was fsynced, a
            // torn tail) used to be resolved through the LIVE pool, whose slot holds whatever is
            // there — another orphaned log's row, force-interned by the replay before this one — and
            // the event was stamped with that template, in its segment, for good. It replays with
            // none (-1, persisted as an empty @mt) and is counted below.
            string? rowTemplate = null;
            bool    fromRow     = !record.Unpooled && pool.TryGetValue(record.TemplateIndex, out rowTemplate);
            if (!record.Unpooled && !fromRow) withoutTemplate++;
            var header = new LogEventHeader
            {
                Id                       = _idGen.Next(record.TimestampTicks),
                TimestampUtcTicks        = record.TimestampTicks,
                Level                    = record.Level,
                // Without its row the stored index points at whatever the LIVE pool holds at that
                // slot — resolving it would stamp another template onto the recovered event.
                // -1 = "no template", persisted as an empty @mt.
                MessageTemplatePoolIndex = fromRow ? record.TemplateIndex : -1,
                // The service the event was logged with (WAL v5): its pool index, whose text
                // is one of the rows force-interned above — templates and services share the
                // pool — so the flush below resolves it to the string a normal flush would
                // have written, in the @svc column every @service filter, index bucket and
                // event JSON reads. -1 when there is none to give back: the event had no
                // service, the entry is older than v5, or this WAL's pool file lost the row
                // (then the slot holds whatever the live pool has there, so it is not read).
                //
                // Never left unset: the field is a plain int on a struct, and its default of 0
                // is a VALID pool index, not the sentinel every reader tests for
                // (`ServiceNamePoolIndex >= 0`). Slot 0 is ordinarily this WAL's first
                // template, and that is what every recovered event was once stamped with,
                // permanently, in its segment's @svc column.
                ServiceNamePoolIndex     = record.ServiceIndexIn(pool),
                // WAL v6 keeps the trace context; an older entry has none to give back, and an
                // event replayed out of one comes back unlinked from its trace, as it always did.
                TraceIdHi                = record.TraceIdHi,
                TraceIdLo                = record.TraceIdLo,
                SpanId                   = record.SpanId,
            };
            // The template's text — the entry's own, or its row, the string force-interned above —
            // attached to the hot tier so the recovery flush persists @mt correctly.
            string? tmpl = record.Template ?? rowTemplate ?? string.Empty;
            // A text past the limits in force is cut to them, as the door cuts one (CutToLimits): this log
            // may have been written under other limits, or by a release that had none. One no cut can read
            // stays as it is: the replay's tier takes it in a block of its own.
            ReadOnlySpan<byte> exception = record.Exception;
            byte[]? rented = null;
            bool    wasCut = false;
            if (exception.Length > _maxExceptionBytes || MessageTooLong(tmpl))
            {
                // A row's text is one string for every entry that names the row, and so is its cut.
                var shared = record.Template is null ? cutRows ??= new Dictionary<string, string>(ReferenceEqualityComparer.Instance) : null;
                CutToLimits(ref header, ref tmpl, ref exception, out rented, out int messageWas, out int exceptionWas, shared);
                wasCut = (messageWas | exceptionWas) != 0;
            }
            try
            {
                // A service logged outside a full pool comes back by the text its entry carries, kept
                // beside the event with no pool index — as the unpooled template is, and for the same reason.
                if (recoveredHot.TryWrite(header, record.Payload, tmpl, exception, record.Service))
                {
                    replayed++;
                    if (wasCut) cut++;   // counted as it is kept, not as it is cut
                }
            }
            finally
            {
                if (rented is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
        }
        while (reader.TryReadNext(out record));
        AfterWalReplayReadForTest.Value?.Invoke(walFile);
        reader.Dispose();   // the tier holds its own copy now; the mapping goes before the flush
        undecoded.Report(_logger, walFile);
        ReportCut(walFile, cut);

        // Counted, not assumed: a v6 log carries the text of every template no row can hold — one
        // outside a saturated pool, one too long for a row — and those events replay with it. Only
        // the pooled ones whose rows the pool file lost come back without one. (The line used to say
        // every event replayed without its template, which a log of nothing but such events made
        // false for every one of them; and it was said only when the file held no row at all.)
        if (withoutTemplate > 0)
            _logger.LogWarning(
                "Orphaned WAL {File}: its pool file holds {Rows} template row(s), and not the rows of some of its "
              + "events — a power loss before the pool was fsynced, or a torn tail. {Without} of its {Count} "
              + "event(s) replay without a template",
                walFile, pool.Count, withoutTemplate, count);
        if (replayed < count)
            _logger.LogError("WAL recovery: {Refused} of {Count} event(s) in {File} did not fit the recovery tier and were not replayed",
                count - replayed, count, walFile);
        _logger.LogInformation("WAL recovery: replayed {Count} events from {File}", replayed, walFile);

        // Flush recovered events to cold segments (no index — acceptable for crash recovery),
        // ONE PER LEVEL like the live flush path. Writing the recovered tier as a single
        // mixed-level segment reopened the data loss the level split exists to prevent:
        // expiry is Ttl(MinLevel), TTL is not monotonic in the level's value, so a
        // recovered tier holding one Debug event put every Error beside it on a 3-day
        // deadline. Crash recovery is exactly when that is least acceptable.
        //
        // skipPublishedLevels: the interrupted flush may have got some levels out. Those files
        // are whole — a level is one move of one file — so they are kept and only the missing
        // levels are written. That is what makes this replay idempotent, and it is also the
        // answer for a data directory written by the PREVIOUS build, which carries no marker at
        // all: its complete flush replays to zero new segments and the WAL is simply dropped.
        if (recoveredHot.Count > 0)
        {
            // In this frame (see FlushTierByLevel): the `using` above frees the tier only once nothing reads it.
            var written = FlushTierByLevel(recoveredHot, segId, CancellationToken.None, skipPublishedLevels: true);
            long recovered = 0;
            for (int i = 0; i < written.Count; i++)
            {
                PublishLocalSegment(written[i]);
                recovered += written[i].EventCount;
            }
            _logger.LogInformation("WAL recovery: wrote {Segments} level segment(s), {Count} events",
                written.Count, recovered);
        }
        // A tier that accepted nothing needs no marker: replaying it again writes nothing again.

        DeleteLogAndMarker(walFile, segId);   // the marker stays while the WAL does
    }

    // ── Segment-id allocator ──────────────────────────────────────────────────
    //
    // The three entry points below are the ONLY code allowed to read or write
    // _nextSegmentId. They exist because the field had four writers on three thread models —
    // startup recovery, the flush swap, the merge planner and the replication import — and
    // only the middle two were synchronised with each other. See ImportSegment.
    //
    // internal, not private, so SegmentIdAllocatorTests can put them under contention directly.
    // Driving the race through ImportSegment does not reproduce it: that path opens and reads a
    // segment file before it touches the counter, which is thousands of times longer than the
    // read-modify-write it has to land inside, so an end-to-end test passes with or without the
    // lock. The property is real regardless of whether a test can hit it by luck, so it is
    // asserted where it can be hit on purpose.

    /// <summary>Reserves ONE id — the merge path's unit.</summary>
    internal ulong AllocateSegmentId()
    {
        lock (_segIdLock) return _nextSegmentId++;
    }

    /// <summary>
    /// Reserves a whole level block and returns its first id — the flush path's unit, since a
    /// tier writes one segment per level at <c>first + (byte)level</c>.
    /// </summary>
    internal ulong AllocateSegmentIdBlock()
    {
        lock (_segIdLock)
        {
            ulong first = _nextSegmentId;
            _nextSegmentId += LevelSegmentSlots;
            return first;
        }
    }

    /// <summary>
    /// Raises the allocator to at least <paramref name="floor"/>, for the callers that learn an id
    /// is spent from somewhere other than the allocator — a file name on disk, a WAL's reserved
    /// block, a segment received from a peer. Monotonic: it can only ever move forward, so a
    /// caller arriving with stale information cannot hand out an id twice.
    ///
    /// <para>Never past <see cref="MaxAllocatorFloor"/> (round-4 L12): such a floor is refused, and
    /// the first refusal logged. Every caller checked the id it came from against the last usable
    /// block id, but not what the raise did next: a WAL at <c>long.MaxValue − 2</c> raised the floor
    /// past that bound, the live WAL was named after a block past it, and the next start left that
    /// log alone — after a crash, its events were in no segment (the review's probe: 1 of 101 served).
    /// Below the ceiling the allocator would need 2^32 more ids to reach the bound: one a flush, no
    /// store gets there. An id that high was not handed out by this allocator — a copied or edited
    /// file, or another system's segment — and nothing it names can be handed out again before then.</para>
    /// </summary>
    internal void AdvanceSegmentIdFloor(ulong floor)
    {
        if (floor > MaxAllocatorFloor)
        {
            RefuseSegmentIdFloor(floor);
            return;
        }
        lock (_segIdLock)
        {
            if (floor > _nextSegmentId) _nextSegmentId = floor;
        }
    }

    /// <summary>
    /// The highest floor <see cref="AdvanceSegmentIdFloor"/> takes: <see cref="MaxUsableBlockId"/>
    /// less 2^32 ids, so that every block the allocator hands out after it is one a replay reads back.
    /// </summary>
    internal const ulong MaxAllocatorFloor = MaxUsableBlockId - (1UL << 32);

    private int _segmentIdFloorRefused;

    /// <summary>Says, once per engine, that a floor past <see cref="MaxAllocatorFloor"/> was refused.</summary>
    private void RefuseSegmentIdFloor(ulong floor)
    {
        if (Interlocked.Exchange(ref _segmentIdFloorRefused, 1) != 0) return;
        try
        {
            _logger.LogError(
                "A segment id floor of {Floor} — from a segment file's name, a log's header or a replicated segment — is past " +
                "the highest the id allocator is raised to ({Ceiling}): the allocator stays where it is. Raised there, the blocks " +
                "it handed out next would pass the last block id a log is replayed from, and their events would be lost to the " +
                "first crash. Ids grow by one block per flush, so no store reaches this; the id was not handed out here — a " +
                "copied or edited file, or another system's segment. Logged once",
                floor, MaxAllocatorFloor);
        }
        catch (Exception) { /* the line is lost; the allocator is unchanged either way */ }
    }

    /// <summary>Test seam: the id the allocator hands out next.</summary>
    internal ulong NextSegmentIdForTest { get { lock (_segIdLock) return _nextSegmentId; } }

    /// <summary>
    /// Claims <paramref name="id"/> for a segment that arrived carrying THIS node's own NodeId,
    /// i.e. from a peer misconfigured with our identity — the one case
    /// <see cref="SegmentKey"/> cannot separate. Answers false when the allocator has already
    /// handed that id out or passed it, and raises the floor past it when it has not.
    ///
    /// <para>The test and the raise are one critical section because separating them is the
    /// window itself: probe, and a flush swap takes a block containing the id before the raise
    /// lands. Together they give the property the import path claimed from the floor alone and
    /// never had — that the ids this node publishes under and the ids it accepts under its own
    /// NodeId are DISJOINT, forever. The raise closes the future (nothing is handed out at or
    /// below the imported id afterwards); the test closes the past (nothing already handed out
    /// can be imported over).</para>
    ///
    /// <para>"Already handed out" is deliberately coarser than "still outstanding". An id below
    /// the counter may be published, reserved by the live WAL's block, reserved by a frozen tier
    /// mid-flush, reserved by a merge that is still streaming, or merely burnt — a level that
    /// produced no file. Only the first of those is visible in the catalog, and tracking the
    /// other four would mean a release site on every flush, merge and recovery exit, each miss
    /// leaving a permanent phantom. The counter already separates them from what has never been
    /// handed out, and refusing the whole span costs nothing a correct deployment can notice: a
    /// peer with its OWN NodeId never reaches this method, and one wearing ours is the
    /// deployment error the 409 exists to report.</para>
    ///
    /// <para>At or past <see cref="MaxAllocatorFloor"/> the raise that claims an id, <c>id + 1</c>, cannot be
    /// made: it wrapped the floor past zero for an id at the end of the id space (the blocks handed out next
    /// were ids already used), as a log's name did (see <see cref="ReserveWalBlock"/>), and below the end it
    /// left the allocator handing out blocks no replay reads back (see <see cref="AdvanceSegmentIdFloor"/>).
    /// So an id there that the allocator can still reach — up to <see cref="MaxUsableBlockId"/> — is refused,
    /// whether it has been handed out or not (round-5 review L-2; round-6, its rest): the floor itself may sit
    /// at the ceiling and the allocator hand out blocks past it, and an id claimed there without a raise
    /// stayed the allocator's to hand out — an import wearing this node's id was registered, answered 204,
    /// and displaced by the local flush of the block handed out next (or at once, when that block was the
    /// live WAL's). No store reaches the ceiling by flushing: such an id under this node's NodeId is the
    /// deployment error the refusal reports, or a copied file. Past the last usable block id the allocator
    /// never reaches it: taken with no raise, as before (round-3 R2-2).</para>
    /// </summary>
    private bool TryClaimLocalSegmentId(ulong id)
    {
        lock (_segIdLock)
        {
            if (id < _nextSegmentId) return false;
            if (id < MaxAllocatorFloor)
            {
                _nextSegmentId = id + 1;
                return true;
            }
        }
        if (id <= MaxUsableBlockId) return false;
        RefuseSegmentIdFloor(id < ulong.MaxValue ? id + 1 : id);
        return true;
    }

    /// <summary>Pushes the id allocator past a WAL's reserved level block so it is never reused.</summary>
    private void ReserveWalBlock(ulong walSegId)
    {
        // A block near the end of the id space cannot be one this store wrote: reserving one at
        // ulong.MaxValue - 2 wrapped the floor to 3, and the next blocks were handed out again; one
        // a little lower left the allocator to wrap at its next block instead.
        if (!IsUsableBlockId(walSegId)) return;
        AdvanceSegmentIdFloor(walSegId + LevelSegmentSlots);
    }

    /// <summary>
    /// The highest block id this store takes from a name or a header: <see cref="long.MaxValue"/>.
    /// Ids grow by one block a flush, so a store reaches it in no lifetime; past it, a block's levels
    /// — or the blocks the allocator hands out after it — would wrap past zero onto other blocks.
    /// </summary>
    private const ulong MaxUsableBlockId = long.MaxValue;

    /// <summary>
    /// Whether a block id, from a log's name or header, is one this store can have written: one past
    /// <see cref="MaxUsableBlockId"/> is not, and its log is left alone, with an Error, by the replay
    /// and the despill.
    /// </summary>
    private static bool IsUsableBlockId(ulong segId) => segId <= MaxUsableBlockId;

    /// <summary>
    /// Registers a segment file received from a peer, taking ownership of it. The file is STAGED
    /// at <paramref name="stagedPath"/> and moves to <paramref name="finalPath"/> only once it
    /// has been accepted; on any other outcome nothing on disk is touched and the staged file is
    /// still the caller's to unlink. <see cref="ImportSegment(string)"/> is this same call for a
    /// file that already sits where it belongs.
    ///
    /// <para>That the move is on THIS side of the verdict is the reason for the two paths. The
    /// receiving endpoint derives the final name from the ROUTE — <c>{nodeId}-{segmentId}.seg</c>
    /// — so two peers misconfigured with one NodeId push two different segments to one path. While
    /// the endpoint moved first and asked afterwards, the second push had already overwritten the
    /// first peer's bytes before anything compared anything, and the comparison then found a path
    /// equal to itself: a re-push, refresh the entry, 204. Both senders recorded a successful
    /// push, the receiver logged nothing, and the first peer's events existed nowhere.</para>
    ///
    /// <para>Which is also why a re-push is not recognised BY its path. Under a duplicated NodeId
    /// a path says nothing about who sent it, so the file already held and the file arriving are
    /// compared as segments: the same key, at the same path, over the same time span, with the
    /// same event count and the same minimum level. A sender re-pushing its own segment matches
    /// all of that and refreshes the entry — its bytes may still differ, since a re-compression
    /// rewrites a file without changing what is in it — while a stranger's segment differs in the
    /// span or the count and is refused, the incumbent untouched in the catalog and on disk. Two
    /// distinct segments would have to agree on their first and last event to 100 ns and on how
    /// many events lie between to be taken for one, and that outcome is the overwrite this method
    /// already performs for a genuine re-push.</para>
    ///
    /// <para>Runs on a request thread, concurrently with everything: the flush swap reserving a
    /// level block, the merge planner reserving a single id, another import. The allocator update
    /// below therefore goes through <see cref="AdvanceSegmentIdFloor"/> like every other one — it
    /// used to be a bare read-compare-write on a field whose other writers hold <c>_flushLock</c>,
    /// which is not a lock this path can take.</para>
    ///
    /// <para>An imported id landing on one this node has already used is no longer a collision:
    /// the catalog is keyed by <see cref="SegmentKey"/>, so the peer's segment and the local one
    /// occupy separate slots and both stay queryable, expirable and mergeable. It used to evict
    /// the local entry — the file surviving on disk (the names cannot collide) but leaving
    /// queries, retention and the merge planner at once, since all three read the catalog rather
    /// than the directory, and a restart re-ran the same race in directory order.</para>
    ///
    /// <para>The allocator is load-bearing here rather than tidy, and in two different ways
    /// depending on whose NodeId is in the header. For a peer with its own id, raising the floor
    /// costs nothing and keeps the directory readable to a human. For a peer wearing OURS it is
    /// the verdict: <see cref="TryClaimLocalSegmentId"/> refuses an id the allocator has already
    /// handed out. The floor by itself never gave that. It is monotonic, so it cannot retract a
    /// reservation already made — <c>OpenWal</c> takes a block of six ids the moment a WAL opens
    /// and the flush publishes into that block much later, a merge takes an id and publishes
    /// after streaming towards a 512 MB target — and an import is not HANDED an id by the
    /// allocator, it arrives carrying one. So "the floor stops a local flush being handed an id
    /// an import occupies" was true only of ids handed out after the import; the reserved-but-
    /// unpublished ones were exactly the window bug #43 came back through. It also still matters
    /// for <c>SegmentFileExists</c> and the WAL block probe — both of which match
    /// <c>{localNode}-{id}-*.seg</c> — which would otherwise be looking at somebody else's
    /// file.</para>
    /// </summary>
    /// <returns>
    /// What happened to the file, so the caller that WROTE it can act: see
    /// <see cref="SegmentImportOutcome"/>.
    /// </returns>
    public SegmentImportOutcome ImportSegment(string stagedPath, string finalPath)
    {
        SegmentInfo staged;
        try
        {
            using var reader = SegmentReader.Open(stagedPath, computeUncompressedBytes: true);
            staged = reader.Info;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to import replicated segment {File}", stagedPath);
            return SegmentImportOutcome.Unreadable;
        }

        var key = SegmentKey.Of(staged);

        // Before the catalog, and outside _importLock so that the only lock ordering in this
        // method is no ordering at all.
        //
        // A segment from a peer with its own NodeId can never share a key with a local one, so
        // the floor is raised for it and nothing else: monotonic, so an import that is about to
        // be refused for some other reason can only ever move it forward, and it keeps the
        // directory readable to a human.
        //
        // Our OWN NodeId on an incoming segment is the case the key cannot separate, and there
        // the floor is not a note — it is the decision. See TryClaimLocalSegmentId: an id the
        // allocator has already handed out belongs to a local segment that is published, or to
        // one of the reserved blocks a flush, a merge or WAL recovery is about to publish into,
        // and none of those three can refuse a key. Accepting such an id put the peer's entry in
        // the catalog for exactly as long as it took the local writer to reach its own
        // publication, which is bug #43 with the sender told 204.
        bool claimed = true;
        if (staged.NodeId.Value == _options.NodeId.Value)
            claimed = TryClaimLocalSegmentId(staged.Id.Value);
        else if (IsUsableBlockId(staged.Id.Value))   // an id near the end would wrap the floor (see ReserveWalBlock)
            AdvanceSegmentIdFloor(staged.Id.Value + 1);

        bool inPlace = string.Equals(stagedPath, finalPath, StringComparison.OrdinalIgnoreCase);
        var  info    = inPlace ? staged : AtPath(staged, finalPath);

        // First segment under a key keeps it. The assignment this replaces warned about the clash
        // and then performed it anyway, which is the same eviction the key change removed, in the
        // one case the key cannot separate — two nodes carrying the same NodeId. Leaving the
        // catalog is leaving queries, retention and the merge planner at once, so the refused file
        // held disk for the life of the install, never served, never expired, never compacted.
        //
        // The lock is NOT what makes the decision safe, and the compare-and-swap below is not
        // redundant with it. _importLock is taken here, in DeleteSegmentAsync and in a merge's
        // commit, while three other writers reach this dictionary knowing nothing about it: flush
        // publication (under _frozenLock), the boot catalog scan and WAL recovery. A probe
        // followed by a store therefore decides on a value that another writer can replace in
        // between — and the
        // catalog scan is a BACKGROUND task, so a replication POST is live while it is still
        // walking the directory. The import finds the key free because the scan has not reached
        // the local {node}-{id}-{min}-{max}.seg yet; the scan then adds it; the store overwrites
        // it. That is bug #43 again — the local segment out of queries, retention and the merge
        // planner at once with its file still on disk — and silently, because the conflict branch
        // never fired and the scan's error branch had already been passed.
        //
        // So the WRITE decides: TryAdd when the key looked free, TryUpdate against the exact
        // instance that was read when it did not. Losing the exchange means somebody landed in
        // the window, and the loop re-reads and judges again rather than assuming the worst — the
        // interleaving is not always a conflict. A peer re-pushing a segment this node already
        // holds on disk, while the boot scan registers that very file, loses the exchange to an
        // entry describing the same segment, and answering 409 there would tell a healthy sender
        // that two nodes share its id.
        //
        // The lock stays, and the rename stays under it, but the rename now happens only AFTER
        // the exchange is won. It is the irreversible half of this method — overwrite: true — and
        // deciding it on the stale probe is what let a refusal arrive with the other peer's bytes
        // already destroyed. Registering first opens a window in the other direction, where the
        // entry names a path the file has not reached. For the two QUERY consumers that is
        // harmless -- QueryExecutor yields nothing for an unreadable path, and the header
        // aggregation waits for this lock on a missing file and opens it again (see
        // OpenForHeaderScan), so it neither drops the segment nor calls its count partial --
        // but retention and the merge planner act on the ENTRY, not the file:
        // retention could remove it and orphan the file the move then lands, and the planner
        // could quarantine the not-yet-arrived path until restart. Both are held off explicitly
        // instead of argued away: DeleteSegmentAsync takes this same lock, and the planner
        // quarantines only corruption, never a file that failed to open.
        SegmentInfo? refreshEntryOutsideLock = null;
        try
        {
        lock (_importLock)
        {
            while (true)
            {
                // The bool is redundant: a null value is never stored, so "absent" and "null"
                // are the same state, and one variable then carries both the answer and the
                // value the exchange below has to be made against.
                _segments.TryGetValue(key, out var existing);

                if (existing is not null && !IsTheSameSegment(existing, info))
                {
                    _logger.LogError(
                        "Refused replicated segment {File}: {Key} is already held by {Existing}, which " +
                        "carries the same node id AND the same segment id. Two nodes appear to be " +
                        "configured as NodeId {Node} — a deployment error no id space can resolve. The " +
                        "segment already being served was kept and the incoming one was NOT registered.",
                        staged.FilePath, key, existing.FilePath, info.NodeId);
                    return SegmentImportOutcome.ConflictDifferentSegment;
                }

                if (existing is not null)
                {
                    // Same segment, by the header five-tuple. The old path refreshed the bytes
                    // here with File.Move(overwrite: true) -- betting the file already being
                    // served on a heuristic its own docstring calls uncertain: the header
                    // carries no digest, and under a duplicated NodeId the path comes from the
                    // route, so five coinciding fields were licence to destroy the one copy
                    // this node serves. A re-push needs no refresh -- the entry and the bytes
                    // already held stay, the staged body is dropped, and the sender hears
                    // success, which for an idempotent push it is. If the five fields coincided
                    // on genuinely DIFFERENT segments, the incoming one is not stored and the
                    // line below is the only trace -- keeping the served file is the safe side
                    // of a bet this method cannot avoid making.
                    if (!inPlace)
                        try { File.Delete(stagedPath); }
                        catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete staged body {File}", stagedPath); }
                    _logger.LogInformation(
                        "Re-push of {Key} matched the segment already held ({File}) by its header " +
                        "fields; existing bytes kept, staged body discarded.",
                        key, existing.FilePath);
                    return SegmentImportOutcome.Registered;
                }

                // A free key is not the same thing as an available one. The claim above failed,
                // so this id is inside the span the local allocator has already handed out — the
                // entry that will occupy this key has not been written yet, or its file has been
                // written and not yet published, and either way the writer holding it cannot
                // stand down for us. Registering here would be answered 204 and then stored over.
                //
                // Below the equality test on purpose: a re-push of a segment this node has
                // already accepted fails the claim too — the first push raised the floor past it
                // — and that is ordinary traffic, so the incumbent decides it. Only a key with
                // nothing under it is refused on the claim alone.
                if (!claimed)
                {
                    _logger.LogError(
                        "Refused replicated segment {File}: {Key} names a segment id this node has " +
                        "already allocated for itself, or one past the highest it can reserve, so a local " +
                        "flush, merge or WAL replay holds it or may publish under it — and none of those can " +
                        "give a key back. Two nodes appear to be configured as NodeId {Node}. Nothing was " +
                        "registered and the body was left where it was staged.",
                        staged.FilePath, key, info.NodeId);
                    return SegmentImportOutcome.ConflictAllocatedLocally;
                }

                _beforeImportPublish?.Invoke();

                // Only a FREE key reaches this line -- both occupied outcomes returned above --
                // so the publication is a plain TryAdd. Losing it means somebody landed in the
                // window; the loop re-reads and judges again rather than assuming the worst.
                if (!_segments.TryAdd(key, info)) continue;

                break;
            }

            _afterImportPublish?.Invoke();

            if (!inPlace)
            {
                // No overwrite: a free KEY is a statement about the catalog, and the catalog is
                // still being built while the boot scan runs -- a file can sit at the final path
                // with no entry naming it yet. overwrite: true here was a bet that a free key
                // means a free path, and losing that bet destroyed a peer's bytes with the only
                // trace a Debug line whose text says nothing was lost. The move now refuses, and
                // an incumbent ON DISK is judged exactly as an incumbent in the catalog is.
                try { File.Move(stagedPath, finalPath); }
                catch (IOException) when (File.Exists(finalPath))
                {
                    SegmentInfo onDisk;
                    try
                    {
                        // No block walk here: this runs under _importLock with retention and the
                        // merge cleanup queued behind it, and the comparison below reads none of
                        // what the walk computes. The entry stored for the incumbent then carries
                        // the file size as its uncompressed size -- conservative until the next
                        // start's scan reads the honest value.
                        using var incumbent = SegmentReader.Open(finalPath);
                        onDisk = incumbent.Info;
                    }
                    catch (Exception ex)
                    {
                        // Unreadable incumbent: refuse rather than replace -- and SAY that,
                        // rather than a diagnosis this branch just failed to make. It used to
                        // return ConflictDifferentSegment here, and the endpoint then told the
                        // sender "already held by a different file... two nodes appear to be
                        // configured with NodeId {N}" -- claims nothing established, quoted at
                        // Error by the sender and marked permanent by the contract, when the
                        // real cause is local and clears with the file.
                        _segments.TryRemove(new KeyValuePair<SegmentKey, SegmentInfo>(key, info));
                        _logger.LogError(ex,
                            "Refused replicated segment {File}: the final path {Final} is occupied by a " +
                            "file that could not be read, and a push does not adjudicate that. Nothing " +
                            "was registered and the file on disk was kept.",
                            stagedPath, finalPath);
                        return SegmentImportOutcome.ConflictUnreadableIncumbent;
                    }

                    if (IsTheSameSegment(onDisk, info))
                    {
                        // A re-push landing after a restart, before the scan reached this file:
                        // the same segment already sits at the final path, so the body is
                        // dropped -- and the entry is exchanged for one describing the file that
                        // SURVIVED. The published info was built from the staged body, and this
                        // branch exists precisely because the two may differ in bytes (a
                        // re-compression), so leaving info in place kept a catalog entry whose
                        // sizes belonged to a file this same branch just deleted.
                        //
                        // onDisk was read without the block walk (this is under the import
                        // lock), so its UncompressedBytes is the file size -- an UNDERSTATED
                        // value, and understatement here is the harmful direction: the merge
                        // planner takes max(Uncompressed, Compressed) into its batch budget, so
                        // a shrunken entry lets a batch overfill. The honest value is re-read
                        // below, outside the lock, and swapped in.
                        _segments.TryUpdate(key, onDisk, info);
                        try { File.Delete(stagedPath); }
                        catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete staged body {File}", stagedPath); }
                        _logger.LogInformation(
                            "Re-push of {Key} matched the file already at {Final}; existing bytes kept, " +
                            "staged body discarded.",
                            key, finalPath);
                        refreshEntryOutsideLock = onDisk;
                        return SegmentImportOutcome.Registered;
                    }

                    _segments.TryRemove(new KeyValuePair<SegmentKey, SegmentInfo>(key, info));
                    _logger.LogError(
                        "Refused replicated segment {File}: {Key} was free in the catalog but {Final} is " +
                        "occupied by a different segment the boot scan has not reached yet. Two nodes " +
                        "appear to be configured as NodeId {Node}. The file on disk was kept and nothing " +
                        "was registered.",
                        stagedPath, key, finalPath, info.NodeId);
                    return SegmentImportOutcome.ConflictDifferentSegment;
                }
                catch
                {
                    // The entry is already published and names a file that never arrived. Nothing
                    // else would ever take it back — the catalog is not rebuilt until the next
                    // start — so a disk error here would leave a permanent entry for a path
                    // holding either nothing or the previous segment. Conditional both ways: only
                    // an entry that is still OURS is withdrawn.
                    _segments.TryRemove(new KeyValuePair<SegmentKey, SegmentInfo>(key, info));
                    throw;
                }
            }
        }

        _logger.LogInformation("Imported replicated segment {Key} ({Events} events)", key, info.EventCount);
        return SegmentImportOutcome.Registered;
        }
        finally
        {
            // The honest uncompressed size, computed off the lock: the block walk pages in a
            // slice of every block and has no business inside a section retention queues on.
            // Conditional swap -- if retention deleted the entry in between, it stays deleted.
            if (refreshEntryOutsideLock is { } placeholder)
            {
                try
                {
                    using var honest = SegmentReader.Open(placeholder.FilePath, computeUncompressedBytes: true);
                    _segments.TryUpdate(key, honest.Info, placeholder);
                }
                catch { /* the file may already be gone again; the placeholder stays conservative */ }
            }
        }
    }

    /// <summary>
    /// Registers a segment file that already sits at its final path in the segments directory.
    /// </summary>
    public SegmentImportOutcome ImportSegment(string filePath) => ImportSegment(filePath, filePath);

    /// <summary>
    /// Whether two catalog entries describe ONE segment rather than two that collided on a key.
    /// Deliberately not a byte comparison: a segment re-pushed after a re-compression is the same
    /// segment carrying different bytes, and the header holds no digest to compare instead.
    /// </summary>
    private static bool IsTheSameSegment(SegmentInfo a, SegmentInfo b) =>
        string.Equals(a.FilePath, b.FilePath, StringComparison.OrdinalIgnoreCase) &&
        a.MinTimestampTicks == b.MinTimestampTicks &&
        a.MaxTimestampTicks == b.MaxTimestampTicks &&
        a.EventCount        == b.EventCount        &&
        a.MinLevel          == b.MinLevel;

    /// <summary>
    /// Publishes a segment THIS node produced — a flush's level segment, a merged segment, a
    /// segment rebuilt by WAL recovery. The three of them are the writers into the catalog that
    /// <see cref="ImportSegment"/> cannot be: their events exist in no other file, so refusing a
    /// key is not something they are able to do, and this method always ends with the entry
    /// theirs.
    ///
    /// <para>What it does not do any more is get there in SILENCE. All three used to be a bare
    /// <c>_segments[key] = w</c>, which is why making the import decide by compare-and-swap
    /// closed bug #43 in one direction only: an import that found the key free, WON its exchange,
    /// was answered <c>Registered</c> and told its peer 204 could still have its entry stored
    /// over by any of them a moment later. The peer's <c>.seg</c> then sat in the segments
    /// directory in no catalog — never served by a query, never expired by retention, never
    /// picked by the merge planner — with a successful push recorded at the other end and not one
    /// line logged at this one. That is the whole of #43, reached through the one route the
    /// compare-and-swap does not cover, and it needed no race at all: an import into the block a
    /// live WAL had already reserved, then an ordinary flush.</para>
    ///
    /// <para><see cref="TryClaimLocalSegmentId"/> is what now stops that arrangement arising —
    /// an import may not take an id this node has already been handed. This method is the
    /// backstop for what the claim cannot see, which is the catalog scan: it runs as a background
    /// task while <see cref="ReplayOrphanedWals"/> is still publishing, so a peer file already in
    /// the directory under <c>{localNode}-{id}.seg</c> can be registered by the scan and then
    /// displaced by a recovered level segment carrying that id.</para>
    ///
    /// <para>So the displacement stays possible and stops being invisible. Which file left the
    /// catalog is the only remedy this node has for two peers wearing one NodeId — it cannot
    /// renumber either of them — so it is logged with both paths, and the file itself is left
    /// alone: its owner still holds it and can push it again once the ids are fixed.</para>
    /// </summary>
    /// <returns>The entry it displaced under the key, or null when it added one (see <see cref="UnpublishLocalSegment"/>).</returns>
    private SegmentInfo? PublishLocalSegment(SegmentInfo written)
    {
        var key = SegmentKey.Of(written);

        while (true)
        {
            if (_segments.TryAdd(key, written)) return null;

            // TryAdd lost, so somebody holds the key — read WHO, and exchange against that exact
            // reference. A plain store would decide on a value another writer can replace in
            // between, which is the defect this method exists to end rather than to repeat.
            if (!_segments.TryGetValue(key, out var existing)) continue;   // removed under us

            if (!IsTheSameSegment(existing, written))
                LogDisplacedLocalSegment(written, existing);

            if (_segments.TryUpdate(key, written, existing)) return existing;
        }
    }

    /// <summary>
    /// Takes back what <see cref="PublishLocalSegment"/> registered — the entry it displaced put back,
    /// or its own removed — while it is still the one under the key. Allocates nothing: a reference
    /// value is updated in place, and a removal unlinks a node.
    /// </summary>
    private void UnpublishLocalSegment(SegmentInfo written, SegmentInfo? displaced)
    {
        var key = SegmentKey.Of(written);
        if (displaced is not null) _segments.TryUpdate(key, displaced, written);
        else                       _segments.TryRemove(new KeyValuePair<SegmentKey, SegmentInfo>(key, written));
    }

    /// <summary>Test seam: runs as a flushed tier's segment is about to be registered; throwing from it is that registration failing.</summary>
    internal Action<SegmentInfo>? _beforeSegmentPublishForTest;

    /// <summary>
    /// Says, at Error, that registering a segment this node wrote displaced a different one under
    /// the same key (see <see cref="PublishLocalSegment"/>; a merge's commit reports the same).
    /// </summary>
    private void LogDisplacedLocalSegment(SegmentInfo written, SegmentInfo existing) =>
        // One placeholder per argument: a repeated name in a structured template is a
        // second positional slot, not a second rendering of the first.
        _logger.LogError(
            "Registering {File} under {Key} displaced {Existing}, which carries the same node id " +
            "AND the same segment id. Two nodes appear to be configured as NodeId {Node} — a " +
            "deployment error no id space can resolve. This node wrote the incoming file itself " +
            "and its events are in no other file, so it MUST be registered; the displaced one is " +
            "no longer served, expired or merged, and its bytes stay on disk until it is " +
            "re-pushed by its owner or removed.",
            written.FilePath, SegmentKey.Of(written), existing.FilePath, written.NodeId);

    /// <summary>The same segment, described at the path it is about to occupy.</summary>
    private static SegmentInfo AtPath(SegmentInfo info, string filePath) => new()
    {
        Id                = info.Id,
        NodeId            = info.NodeId,
        FilePath          = filePath,
        MinTimestampTicks = info.MinTimestampTicks,
        MaxTimestampTicks = info.MaxTimestampTicks,
        EventCount        = info.EventCount,
        MinLevel          = info.MinLevel,
        CompressedBytes   = info.CompressedBytes,
        UncompressedBytes = info.UncompressedBytes,
    };

    // ── Helpers ───────────────────────────────────────────────────────────────

    private HotTierSegment CreateHotTier()
    {
        long payloadCapacity = _options.HotTier.MaxSizeBytes;
        // Event cap derived from the chunk geometry rather than a flat 2,000,000: chunks
        // are allocated whole, so a payload-only bound let a "64 MB" tier reach 1.1 GB
        // resident on small events (see HotTierSegment.ChunksFor). Both limits now cap the
        // same chunk count, making MaxSizeBytes a genuine ceiling on native memory. Its events' own
        // text is bounded by the heap's share for it where that is less (TierTextBudget).
        return new HotTierSegment(HotTierSegment.EventCapacityFor(payloadCapacity), payloadCapacity, _tierTextBytes);
    }

    /// <summary>
    /// Opens the next WAL, RESERVING the block of segment ids its events will flush into.
    /// The reservation is what keeps the WAL's name meaningful: nothing else — no merge, no
    /// recovery segment — can subsequently be HANDED an id inside it.
    ///
    /// <para>Handed is the exact word, and for a while it was the whole of the guarantee. A
    /// replicated segment does not ask the allocator for an id, it arrives with one, so a peer
    /// misconfigured with this node's NodeId could push straight into this block and be
    /// registered — for as long as it took the flush to reach its own publication, which is the
    /// entire life of the current hot tier. <see cref="TryClaimLocalSegmentId"/> is what closes
    /// that half, by refusing an arriving id the allocator has already passed.</para>
    /// </summary>
    private (WriteAheadLog Wal, ulong SegId) OpenWalCore()
    {
        ulong walSegId = AllocateSegmentIdBlock();

        var segId   = new SegmentId(walSegId);
        var walPath = Path.Combine(_walDir, $"{_options.NodeId.Value}-{segId.Value}.wal");
        return (WriteAheadLog.Open(walPath, _options.NodeId, segId), walSegId);
    }

    /// <summary>
    /// Periodic WAL msync. Appends land in the OS page cache; without this the engine's
    /// real durability contract was "whenever the OS writes back" — a power loss silently
    /// forfeited up to a whole hot tier (5 minutes / 64 MB) of ACKNOWLEDGED events. One
    /// msync per interval bounds that loss window at the interval, Elasticsearch-translog
    /// style, without an fsync per event.
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task RunWalFlushLoopAsync(CancellationToken ct)
    {
        var interval = _options.HotTier.WalFlushInterval;
        if (interval <= TimeSpan.Zero) return; // explicitly disabled

        using var timer = new PeriodicTimer(interval);
        // Round again whatever fails (round-5 review L-3): the line that says a flush failed allocates,
        // and so does the wait, and a throw out of either ended the loop for good — no live WAL was
        // msynced again until a restart, and shutdown's await of the loop threw before its final flush.
        while (true)
        {
            try
            {
                while (await NextTick(timer, "wal", ct))
                {
                    // The live tier's WAL and, while the engine spills, the spill target's: both hold
                    // acknowledged events, and the window this loop bounds is the same for both.
                    var w = _write;
                    try { _beforePeriodicWalFlushForTest?.Invoke(); w.Wal?.Flush(); }
                    catch (ObjectDisposedException) { /* raced a rotation — next tick hits the new WAL */ }
                    catch (Exception ex)
                    {
                        try { _logger.LogWarning(ex, "Periodic WAL flush failed"); }
                        catch (Exception) { /* the line is lost; the loop is not */ }
                    }
                    NoteKeptFlushFailures(w.Wal);
                    try { w.Spill?.Wal.Flush(); }
                    catch (ObjectDisposedException) { /* raced a rotation; its close writes it back */ }
                    catch (Exception ex)
                    {
                        try { _logger.LogWarning(ex, "Periodic spill flush failed"); }
                        catch (Exception) { /* the line is lost; the loop is not */ }
                    }
                    NoteKeptFlushFailures(w.Spill?.Wal);
                    RefreshSpillFreeMeasure();   // the floor check's measurement, fresh with nothing spilling (L-5; round-6 review)
                }
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception)
            {
                // The wait itself failed (out of memory setting it up): a blocked pause, with nothing
                // to allocate — a second at the most, so shutdown is not kept waiting — then round again.
                Thread.Sleep((int)Math.Min(interval.TotalMilliseconds, 1000));
            }
        }
    }

    /// <summary>Test seam: runs before each periodic flush of the live WAL; throwing from it is a flush that failed.</summary>
    internal Action? _beforePeriodicWalFlushForTest;

    /// <summary>
    /// Takes the fsync failures a write-ahead log kept to itself (<see cref="WriteAheadLog.TakeKeptFlushFailures"/>: its
    /// pool's on a tick, which it tries again on the next, and either file's at its close) and says them, at most once a
    /// minute, or now with <paramref name="sayNow"/> (round-4 L19; round-6 review): they were silent for as long as they
    /// went on, while events acknowledged since the last fsync that held were not crash-durable. Taken from the WAL at
    /// every call, so a closed WAL's are not lost with it; held between lines as one count, the last failure and its
    /// log. Called by the WAL loop for the live WAL and the spill file each tick, after each close of either, and at
    /// shutdown with <paramref name="sayNow"/>. Never throws.
    /// </summary>
    private void NoteKeptFlushFailures(WriteAheadLog? wal, bool sayNow = false)
    {
        try
        {
            int        count = 0;
            Exception? last  = null;
            string?    path  = null;
            if (wal is not null && (count = wal.TakeKeptFlushFailures(out last)) > 0) path = wal.FilePath;
            lock (_keptFlushLock)
            {
                if (count > 0)
                {
                    _keptFlushUnsaid += count;
                    _keptFlushLast    = last;
                    _keptFlushPath    = path;
                }
                long now = Environment.TickCount64;
                if (_keptFlushUnsaid == 0 || (!sayNow && now < _keptFlushSayFrom)) return;
                _keptFlushSayFrom = now + _keptFlushSayIntervalMs;
                (count, last, path) = (_keptFlushUnsaid, _keptFlushLast, _keptFlushPath);
                _keptFlushUnsaid    = 0;
                _keptFlushLast      = null;
            }
            _logger.LogWarning(last,
                "{Count} fsync(s) of the write-ahead logs failed since this was last said, the last on {Wal}; a template pool's " +
                "is tried again every flush interval, one at a close is not. Until one holds, events acknowledged since the last " +
                "that did may not survive a power loss, or may come back without their message templates",
                count, path);
        }
        catch (Exception) { /* the line is lost; the loop is not */ }
    }

    /// <summary>
    /// <see cref="NoteKeptFlushFailures"/>'s state: the failures taken and not yet said, the last of them and its log,
    /// and when the next line may be. Under <see cref="_keptFlushLock"/>: the WAL loop, a rotation's close and a spill's
    /// close each note.
    /// </summary>
    private readonly Lock _keptFlushLock = new();
    private int        _keptFlushUnsaid;
    private Exception? _keptFlushLast;
    private string?    _keptFlushPath;
    private long       _keptFlushSayFrom;

    /// <summary>The shortest gap between two of <see cref="NoteKeptFlushFailures"/>'s lines, but for one at shutdown.</summary>
    private long _keptFlushSayIntervalMs = 60_000;

    /// <summary>Test seam: <see cref="_keptFlushSayIntervalMs"/>.</summary>
    internal TimeSpan KeptFlushSayIntervalForTest { set => _keptFlushSayIntervalMs = (long)value.TotalMilliseconds; }

    /// <summary>
    /// The teardown's join of a background loop threw something other than the loop's cancellation, and the teardown
    /// goes on to its final flush either way. Two roads:
    /// <list type="bullet">
    /// <item>The loop had FAILED: its task faulted, and the join rethrew that failure.</item>
    /// <item>The join itself could not be set up: the registration of its continuation ran out of memory past the owner
    /// builder's tries (<see cref="OwnerTaskMethodBuilder"/>). The loop, told to stop, was still running then — or the
    /// join would not have suspended — and may be still: it is waited for here instead — polled, which allocates
    /// nothing — but, unlike the join, only within the budget the teardown's waits share. A loop left running is not only
    /// a matter of locks: a merge of the maintenance loop writes and deletes segment files, and nothing else in the
    /// teardown waits for it. Past the budget the teardown goes on without the loop, which may then still run after
    /// <see cref="DisposeAsync"/> has returned. Going on leaves nothing locked: the teardown takes its locks only in
    /// methods of their own (see <see cref="DisposeCoreAsync"/>).</item>
    /// <item>The cancellation reached nobody (<paramref name="told"/> false): no join was set up, the loop was polled for
    /// within the budget (<see cref="EndedByItself"/>), and it had not ended. It was never woken, and the line says that,
    /// not that a wait failed.</item>
    /// </list>
    /// Said at Error, told apart by how the loop's task ended: failed (with the loop's own failure, which the join's
    /// registration may have hidden), ended, or still running. The line used to blame the loop on every road; a sink
    /// that throws on it loses the line, not the teardown.
    ///
    /// <para>The poll blocks the teardown's thread: the thread the join's registration failed on, the caller's when the
    /// join was the teardown's first suspension. Under a single-threaded synchronization context that can also be where
    /// the loop's own continuation is posted, and the poll then waits out the budget and says the loop had not ended: what
    /// a loop stuck in its round costs, and no more. Left so (#178, item 4): it takes an engine CONSTRUCTED on such a
    /// context — the loops capture it there — and an ASP.NET Core host has none; loops that captured nothing would change
    /// the ordinary road for it.</para>
    /// </summary>
    private void LoopNotJoinedAtShutdown(Exception ex, Task loop, string name, long deadline, bool told)
    {
        PollAtShutdown(loop, name, deadline);
        try
        {
            if (loop.IsFaulted)
            {
                // Read apart: Task.Exception builds a new AggregateException at every read, and one that ran out of
                // memory here took the whole line with it.
                Exception own = ex;
                try { own = loop.Exception?.InnerException ?? ex; }
                catch (Exception) { /* said with the join's failure */ }
                // Where the cancellation reached nobody no wait was set up: what threw beside the loop's own failure was
                // the poll that gave up on it before it failed (EndedByItself), and that is not a failure of its own.
                if (ReferenceEquals(own, ex) || !told)
                    _logger.LogError(own, "The {Loop} loop had failed — the teardown goes on", name);
                else
                    _logger.LogError(own, "The {Loop} loop had failed — the teardown goes on. Shutdown could not set up its wait " +
                                          "for the loop either: {JoinFailure}", name, ex.Message);
            }
            else if (!told)
            {
                // No wait was set up on this road (EndedByItself polls instead): the loop was not woken, and is said so.
                if (loop.IsCompleted)
                    _logger.LogError(ex,
                        "The cancellation did not reach the {Loop} loop; the loop has ended since, and the teardown goes on", name);
                else
                    _logger.LogError(ex,
                        "The cancellation did not reach the {Loop} loop, and the loop had not ended after {Budget}s. The teardown " +
                        "goes on without it: the loop ends at its next check, maybe after the teardown has returned",
                        name, _shutdownWaitBudget.TotalSeconds);
            }
            else if (loop.IsCompleted)
                _logger.LogError(ex,
                    "Shutdown could not set up its wait for the {Loop} loop; the loop, told to stop, has ended since, and the " +
                    "teardown goes on", name);
            else
                _logger.LogError(ex,
                    "Shutdown could not set up its wait for the {Loop} loop, and the loop, told to stop, had not ended after " +
                    "{Budget}s. The teardown goes on without it: the loop ends at its next check, maybe after the teardown has " +
                    "returned", name, _shutdownWaitBudget.TotalSeconds);
        }
        catch (Exception) { /* the line is lost; the teardown is not */ }
    }

    /// <summary>
    /// The teardown's wait for the boot catalog scan did not see it end, and the teardown goes on (#178, item 2). Two roads:
    /// <list type="bullet">
    /// <item>The budget ran out (<paramref name="notSetUp"/> null): the scan is inside one call that has not returned.</item>
    /// <item>The wait itself could not be set up — out of memory, <paramref name="notSetUp"/>: the scan is polled for
    /// instead, within the budget, as a loop whose join failed the same way is
    /// (<see cref="LoopNotJoinedAtShutdown"/>). The scan runs on the pool and posts nothing to the caller's context.</item>
    /// </list>
    /// Said at Error, apart by whether the scan then ended; how it ended is its own line
    /// (<see cref="LoadSegmentCatalog"/>). The line may not end the teardown: a sink that threw on it did, before the final
    /// flush, the write path never closed and the log and counts.db left open.
    /// </summary>
    private void ScanNotWaitedForAtShutdown(Exception? notSetUp, long deadline)
    {
        const string LeftBehind =
            "had not ended after {Budget}s. It has been told to stop, " +
            "and does at its next check: it is inside one file (a read that has not returned, the recovery of " +
            "one interrupted merge), in the listing of the directory, or has not been given a thread yet. " +
            "Until it ends it may hold a segment open. The rest of the teardown goes on without it";

        if (notSetUp is not null) PollAtShutdown(_catalogLoad, "boot catalog scan", deadline);
        try
        {
            if (notSetUp is null)
                _logger.LogError("Shutdown: the boot catalog scan of {Dir} " + LeftBehind, _segDir, _shutdownWaitBudget.TotalSeconds);
            else if (_catalogLoad.IsCompleted)
                _logger.LogError(notSetUp,
                    "Shutdown could not set up its wait for the boot catalog scan of {Dir}; the scan, told to stop, has ended " +
                    "since, and the teardown goes on", _segDir);
            else
                _logger.LogError(notSetUp,
                    "Shutdown could not set up its wait for the boot catalog scan of {Dir}, and the scan " + LeftBehind,
                    _segDir, _shutdownWaitBudget.TotalSeconds);
        }
        catch (Exception) { /* the line is lost; the teardown is not */ }
    }

    /// <summary>
    /// Waits for a task of this engine whose awaited wait could not be set up at shutdown: on the teardown's thread, in
    /// pauses that allocate nothing, until it has ended or the <see cref="Environment.TickCount64"/>
    /// <paramref name="deadline"/> of the budget the teardown's waits share.
    /// </summary>
    private void PollAtShutdown(Task task, string name, long deadline)
    {
        if (task.IsCompleted) return;
        _onPollingAtShutdownForTest?.Invoke(name, deadline);
        while (!task.IsCompleted && Environment.TickCount64 < deadline)
        {
            _onPollPauseAtShutdownForTest?.Invoke(name);
            Thread.Sleep(10);
        }
    }

    /// <summary>The same wait for a count — of heavy phases, of open readers — to fall to zero. Whether it did.</summary>
    private bool PollAtShutdown(ref int count, string name, long deadline)
    {
        if (Volatile.Read(ref count) == 0) return true;
        _onPollingAtShutdownForTest?.Invoke(name, deadline);
        while (Volatile.Read(ref count) != 0 && Environment.TickCount64 < deadline)
        {
            _onPollPauseAtShutdownForTest?.Invoke(name);
            Thread.Sleep(10);
        }
        return Volatile.Read(ref count) == 0;
    }

    /// <summary>
    /// The loop to join where the cancellation may have reached nobody (<see cref="DisposeCoreAsync"/>): it is told to stop
    /// all the same, and ends at its next look at the token — after the rest of its sleep, which may be longer than a
    /// shutdown waits. So it is polled for within the budget, and one that has not ended then is said and left
    /// (<see cref="LoopNotJoinedAtShutdown"/>).
    /// </summary>
    private Task EndedByItself(Task loop, string name, long deadline)
    {
        PollAtShutdown(loop, name, deadline);
        return loop.IsCompleted ? loop : throw new TimeoutException("the cancellation did not reach it");
    }

    /// <summary>The shutdown's cancellation failed. Said, and the teardown goes on: the line may not end it, nor what it says.</summary>
    private void NotToldAtShutdown(Exception ex)
    {
        try
        {
            _logger.LogError(ex, "Shutdown could not cancel the background work in full. The teardown goes on, and gives the " +
                                 "background loops {Budget}s in all to see it by themselves", _shutdownWaitBudget.TotalSeconds);
        }
        catch (Exception) { /* the line is lost; the teardown is not */ }
    }

    /// <summary>
    /// Test hook: called by the teardown, with a name and the budget's deadline (on
    /// <see cref="Environment.TickCount64"/>), when its wait for a background loop, for the boot scan, for the heavy phases or
    /// for the readers could not be set up and what it waits for is still running — just before it polls for it instead
    /// (<see cref="PollAtShutdown(Task, string, long)"/>). Null in production.
    /// </summary>
    internal Action<string, long>? _onPollingAtShutdownForTest;

    /// <summary>
    /// Test hook: called, with the same name, before each pause of that poll — the teardown's own mark of a poll that
    /// goes on, for a test to tell one that ends at the shared deadline from one that does not, with no clock of its
    /// own (#178, item 5). Null in production.
    /// </summary>
    internal Action<string>? _onPollPauseAtShutdownForTest;

    /// <param name="order">
    /// Tier indices this segment will contain; null = the whole tier. The file name
    /// carries the range, and retention reads MaxTimestamp out of it, so a level-split
    /// segment must be named from ITS OWN events rather than the tier's.
    /// </param>
    /// <param name="orderCount">
    /// How many of <paramref name="order"/>'s entries belong to this segment, or -1 for all of
    /// it. A level-split flush passes a POOLED array whose tail is another flush's leftovers.
    /// </param>
    private string BuildSegmentPath(SegmentId segId, HotTierSegment hot, int[]? order = null, int orderCount = -1)
    {
        long minTs = long.MaxValue, maxTs = long.MinValue;
        int n = order is null ? hot.Count : (orderCount >= 0 ? orderCount : order.Length);
        for (int k = 0; k < n; k++)
        {
            int i = order?[k] ?? k;
            ref var h = ref hot.GetHeader(i);
            if (h.TimestampUtcTicks < minTs) minTs = h.TimestampUtcTicks;
            if (h.TimestampUtcTicks > maxTs) maxTs = h.TimestampUtcTicks;
        }
        if (minTs == long.MaxValue) minTs = DateTimeOffset.UtcNow.UtcTicks;
        if (maxTs == long.MinValue) maxTs = minTs;

        return Path.Combine(_segDir,
            $"{_options.NodeId.Value}-{segId.Value}-{minTs}-{maxTs}.seg");
    }

    private int _disposed;

    /// <summary>
    /// The teardown's own task, handed over by the <see cref="DisposeAsync"/> call that began it, as soon as it has
    /// first suspended or ended. A later caller awaits it: host shutdown can dispose this engine from two chains at
    /// once, and the one that returned on the exchange used to let the process — or a test fixture deleting the data
    /// directory — run on top of a flush still writing.
    /// </summary>
    private readonly TaskCompletionSource<Task> _teardown =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The first call runs the teardown (<see cref="DisposeCoreAsync"/>); every later one waits for it to end, and does
    /// not hear how it ended.
    ///
    /// <para>NOT an async method (#178, item 1; a fact holds it to that). It was one — <c>try { await the teardown; }
    /// finally { complete the source later callers await; }</c> — and an async method's finally is skipped when the await
    /// inside it cannot be set up (<see cref="OwnerAsync"/>'s remarks): out of memory there, the first caller got the
    /// exception, the teardown ran on to its end, and every later caller waited for good. Here nothing is awaited and the
    /// finally is an ordinary one: the first caller is handed the teardown's task itself, and so are the later ones, so
    /// that what a caller's own await does to that caller is no other's.</para>
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return new ValueTask(TeardownEndedAsync());

        Task? teardown = null;
        try { return new ValueTask(teardown = DisposeCoreAsync()); }
        // A teardown with no task to hand over threw out of its own start: ended, for whoever waits.
        finally { _teardown.TrySetResult(teardown ?? Task.CompletedTask); }
    }

    /// <summary>Completes once the teardown a first <see cref="DisposeAsync"/> began has ended, however it ended.</summary>
    private async Task TeardownEndedAsync()
    {
        Task teardown = await _teardown.Task.ConfigureAwait(false);
        await teardown.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>
    /// The teardown, in the order the tier-lifetime invariant needs (see <see cref="_writesClosed"/>):
    /// stop the background loops and the boot catalog scan → final flush, waiting its turn → close
    /// the write path → take the swap lock for good → fence the writer → wait for every heavy phase
    /// → close reader snapshots → wait for readers → free. Each wait shares one budget, and running
    /// out of it leaves the tier that might still be in use allocated, with an Error, rather than
    /// freeing it — and a scan that has not ended running, with an Error, rather than waited for.
    ///
    /// <para>No lock, using or other finally in this method's own body (a fact holds it to that). Any
    /// of its awaits can throw into it with the compiler's state still that suspension's — a
    /// registration that runs out of memory past the owner builder's tries
    /// (<see cref="OwnerTaskMethodBuilder"/>) — and from there every finally of the method is skipped
    /// until an await suspends and resumes. Every one of them takes such a failure and goes on — the cancellation, the
    /// joins of the loops, the wait for the scan, the best-effort waits, and the waits for the swap lock, the heavy phases
    /// and the readers, which are polled for instead — in this method's own state, also when the await
    /// that failed was its first suspension and had made its box already (the builder lets go of that
    /// box; #178). The writer fence and the two lock sections used to be in here: on an idle
    /// engine nothing resumed the method, the teardown reported the store closed, and a write after it
    /// blocked for good. They are methods of their own (<see cref="FenceWritersAtShutdown"/>,
    /// <see cref="CloseSnapshotsAtShutdown"/>, <see cref="RetireTiersAtShutdown"/>), whose exits are
    /// real finallys — the despill loop's remedy (<see cref="RunDespillLoopAsync"/>).</para>
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task DisposeCoreAsync()
    {
        long deadline = Environment.TickCount64 + (long)_shutdownWaitBudget.TotalMilliseconds;

        // Told to stop. This await can fail as the joins below do — its registration out of memory, or the task the
        // cancellation would have run on never started, and then nothing has woken a loop that sleeps out its interval.
        bool told = true;
        try { await _cts.CancelAsync(); }
        catch (Exception ex) { told = false; NotToldAtShutdown(ex); }
        // A loop that died of anything else must not stop the teardown here, before the final flush
        // (round-5 review L-3: the WAL loop's own warning, thrown, ended it, and this await rethrew it).
        // Nor a join that could not be set up — its registration out of memory, the loop still in its
        // round: the loop is polled for instead, within the budget, the line tells the roads apart
        // (LoopNotJoinedAtShutdown), and the teardown goes on.
        try { await (told ? _flushLoop : EndedByItself(_flushLoop, "hot-tier age", deadline)); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { LoopNotJoinedAtShutdown(ex, _flushLoop, "hot-tier age", deadline, told); }
        try { await (told ? _walFlushLoop : EndedByItself(_walFlushLoop, "WAL flush", deadline)); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { LoopNotJoinedAtShutdown(ex, _walFlushLoop, "WAL flush", deadline, told); }
        try { await (told ? _maintenanceLoop : EndedByItself(_maintenanceLoop, "maintenance", deadline)); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { LoopNotJoinedAtShutdown(ex, _maintenanceLoop, "maintenance", deadline, told); }
        // The despill loop: cancellation ends its wait at once. A despill in its heavy phase is
        // counted like a flush and waited for below; one that had not reached it leaves its file
        // for the next start, as a loop that died anyway (it survives its own failures now) leaves
        // its blocks.
        try { await (told ? _despillLoop : EndedByItself(_despillLoop, "despill", deadline)); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { LoopNotJoinedAtShutdown(ex, _despillLoop, "despill", deadline, told); }
        // The boot catalog scan. The cancellation above stops it at its next file — or ends the hold
        // of one a test never released — and it is waited for here: once this teardown has returned,
        // no task of this engine reads the segments directory, so a host may remove it, or open a
        // new engine on it, at once. (It used to run on after the engine was gone; see
        // LoadSegmentCatalogCore.) Before the last attempts at the parked deletes below, which a
        // segment the scan still had open would refuse. Within the budget the waits below share: a
        // scan that does not come back from a file — a volume that has stopped answering — is left
        // behind with an Error, and stops as soon as that one call returns.
        if (!_catalogLoad.IsCompleted)
        {
            _onWaitingForCatalogScan?.Invoke();
            // However the scan ends — stopped, failed, or not within the budget — the wait does not throw
            // for it: what it did is read off its task below. What throws here is the wait's own setup
            // running out of memory, and that does not end the teardown either (#178): the scan is polled
            // for instead, like a loop whose join failed the same way. It used to end it here — the write
            // path never closed, the log and counts.db left open, and a second DisposeAsync returning at
            // once — for a reason that has gone: the lock sections below, whose exits it would have
            // skipped, are methods of their own (see the summary).
            Exception? notSetUp = null;
            try { await _catalogLoad.WaitAsync(Until(deadline)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
            catch (Exception ex) { notSetUp = ex; }
            if (notSetUp is not null || !_catalogLoad.IsCompleted) ScanNotWaitedForAtShutdown(notSetUp, deadline);
        }
        // Deferred segment deletes: cancellation ends the retry loop's delay at once, so this
        // waits out at most one pass in progress, never a backoff. Then one last attempt each;
        // what is still held stays on disk and the next start's retention pass expires it again.
        // A cancellation that reached nobody leaves the loop asleep in its backoff, up to
        // SegmentDeleteRetryMaxDelay: it is polled for within the budget, and when it wakes it finds
        // the token and ends without a pass. Said like the loops above when it has not ended.
        Task retries = Volatile.Read(ref _segmentDeleteRetryLoop);
        try { await (told ? retries : EndedByItself(retries, "segment delete retry", deadline)); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { LoopNotJoinedAtShutdown(ex, retries, "segment delete retry", deadline, told); }
        try { RetryPendingSegmentDeletes(); } catch { /* best-effort */ }

        // Flushes scheduled before shutdown. Not the guarantee (see _inFlightFlushes) — only a
        // way to let them finish before the final flush competes with them for the lock. Within the
        // budget: an entry whose task never started cannot hold shutdown for good.
        try { await CompletesBy(Task.WhenAll(_inFlightFlushes.Keys.ToArray()), deadline).ConfigureAwait(false); }
        catch { /* best-effort */ }

        // ── Final flush. Waits for its turn at the lock and for a slot rather than dropping out
        //    when a racing flush holds either: dropping out left the live tier to the WAL replay.
        //
        //    Its WAITS are within the budget (ultra review #7): the swap lock, a slot and the heavy-phase permit
        //    are each polled until the deadline, and past it the final flush gives the tier up to the WAL's
        //    replay. The permit was polled with no deadline, and a permit another heavy phase held past the
        //    budget held this await for good. The flush itself runs in its own frame (FlushTierByLevel) to its
        //    end, as the level's Task.Run it awaited did: a level begun is written. One level's write is
        //    bounded by the tier — at most MaxSizeBytes of its events and their index, written in sequence to
        //    a local file, waiting on no thread and no lock but the disk — and only a disk that stops
        //    answering holds it, as it held that Task.Run.
        if (_write.Hot.Count > 0)
        {
            try { await TryFlushAsync(waitDeadline: deadline); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Final hot-tier flush failed — the WAL replays the tier on the next start");
            }
        }

        // ── Close the write path. A full fence, because the other half of this handshake is a
        //    lock-free read: ScheduleFlush loads the flag, and a store that sank below those loads
        //    could let a flush swap a tier after shutdown stopped counting. Writers read it under
        //    the writer lock, and the fence below takes that lock. Writers waiting for room are
        //    woken to find it closed rather than sit out their wait.
        Interlocked.Exchange(ref _writesClosed, 1);
        Interlocked.MemoryBarrier();
        SignalRoom();

        // Spill files a swap closed off its lock: closed and on disk before the teardown goes on,
        // for the next start to despill. One the final flush ended is among them.
        try { await Task.WhenAll(_spillCloses.Keys.ToArray()); } catch { /* best-effort */ }

        // ── Take the swap lock and KEEP it. A flush that holds it now finishes its swap (and is
        //    counted) first; every later one finds the close, or the lock taken, and swaps nothing.
        //    Never queued in the lock (OwnerPoll; round-5 M-B).
        bool swapLockTaken = _flushLock.Wait(0);
        if (!swapLockTaken)
        {
            _onWaitingForFlushLock?.Invoke();
            for (int pause = 1; !(swapLockTaken = _flushLock.Wait(0)) && Environment.TickCount64 < deadline; )
            {
                // A pause that could not be set up — out of memory — is slept out on this thread, and the poll goes on.
                try { await OwnerPoll(_flushLock, ref pause, deadline, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { Thread.Sleep(pause); }
            }
        }
        if (!swapLockTaken)
        {
            _logger.LogError(
                "Shutdown could not take the hot-tier swap lock within {Budget}s — every hot tier is left " +
                "allocated rather than freed under a flush that may still be swapping it",
                _shutdownWaitBudget.TotalSeconds);
            return;
        }

        // ── Fence the writers. Every write checks the close under the writer lock, so once this
        //    hold has the lock no write is in progress and none can start: a write that passed the
        //    check before the close finished first — in the live tier AND its WAL, or in a spill
        //    file, so the next start replays it — and every later one found the path closed.
        WriteState live = FenceWritersAtShutdown();

        // ── Wait for every heavy phase: the ones scheduled after the snapshot above, the inline
        //    FlushHotTierAsync one, the retries shutdown's cancellation is ending. Only the swap
        //    increments the count, under the lock now held, so it can only fall.
        //    A wait that could not be set up — out of memory — is a poll of the count (PollAtShutdown), and so is the
        //    readers' below: a teardown that ended here left the WALs and counts.db open behind it.
        bool flushesEnded;
        try
        {
            Task? drained = DrainOf(ref _heavyPhases, ref _heavyPhasesDrained);
            if (drained is not null) _onWaitingForHeavyPhases?.Invoke();
            flushesEnded = drained is null || await CompletesBy(drained, deadline).ConfigureAwait(false);
        }
        catch (Exception) { flushesEnded = PollAtShutdown(ref _heavyPhases, "heavy phases", deadline); }

        // ── Collect what to free and close reader snapshots in the same step, under the lock
        //    snapshots are taken under. From here _activeReaders only falls.
        var (tiers, leftFrozen) = CloseSnapshotsAtShutdown(live.Hot, flushesEnded);
        if (!flushesEnded)
            _logger.LogError(
                "Shutdown: {Running} hot-tier flush(es) still running after {Budget}s — {Frozen} frozen tier(s) " +
                "are left allocated rather than freed under them",
                Volatile.Read(ref _heavyPhases), _shutdownWaitBudget.TotalSeconds, leftFrozen);

        // ── Wait for open readers (queries still scanning a snapshot).
        bool readersClosed;
        try
        {
            Task? drained = DrainOf(ref _activeReaders, ref _readersDrained);
            if (drained is not null) _onWaitingForReaders?.Invoke();
            readersClosed = drained is null || await CompletesBy(drained, deadline).ConfigureAwait(false);
        }
        catch (Exception) { readersClosed = PollAtShutdown(ref _activeReaders, "readers", deadline); }
        if (!readersClosed)
            _logger.LogError(
                "Shutdown: {Readers} hot-tier reader(s) still open after {Budget}s — {Tiers} tier(s) stay " +
                "allocated until the last of them closes",
                Volatile.Read(ref _activeReaders), _shutdownWaitBudget.TotalSeconds, tiers.Count);

        _beforeTiersFreed?.Invoke();

        // ── Free, by the retire list's rule: now if no reader is open, otherwise when the last
        //    one closes (OnReaderDisposed → DrainRetired). Tiers retired before shutdown too.
        RetireTiersAtShutdown(tiers);

        live.Wal?.Dispose();
        // A spill still open — the final flush found no slot to end it with — stays on disk for
        // the next start's despill, like the WAL beside it.
        try { live.Spill?.Wal.Dispose(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Closing the open spill file failed at shutdown"); }
        // Their last fsyncs, and any failure not said yet: now, as there is no next tick (round-6 review).
        NoteKeptFlushFailures(live.Wal);
        NoteKeptFlushFailures(live.Spill?.Wal, sayNow: true);

        // The three semaphores are deliberately NOT disposed. A SemaphoreSlim holds nothing to
        // release unless its wait handle was asked for, and disposing one turns a late
        // Release — a flush left running past the budget, a WaitAsync that read the close flag
        // just before it was set — into an ObjectDisposedException on a pool thread.
        _cts.Dispose();
        // Last: a counting request that outlived the teardown finds a closed store and counts
        // without it; the store's own lock makes that a miss, not a fault.
        _countsStore?.Dispose();
    }

    // ── The teardown's lock sections, each a method of its own (see DisposeCoreAsync's summary):
    //    here a lock's exit is a real finally, which no await of the teardown can skip.

    /// <summary>
    /// The teardown's writer fence (see <see cref="DisposeCoreAsync"/>): takes the writer lock — no write is in
    /// progress then and none can start — and freezes the live tier under it. Returns the write state it froze.
    /// </summary>
    private WriteState FenceWritersAtShutdown()
    {
        EnterWriterLock();
        try
        {
            var live = _write;
            live.Hot.Freeze();
            return live;
        }
        finally { _writerLock.Exit(); }
    }

    /// <summary>
    /// Closes reader snapshots and collects the teardown's tiers in the same step, under the lock snapshots are taken
    /// under (see <see cref="DisposeCoreAsync"/>): the live tier, and the frozen ones when every flush has ended —
    /// otherwise none of them, and how many it left.
    /// </summary>
    private (List<HotTierSegment> Tiers, int LeftFrozen) CloseSnapshotsAtShutdown(HotTierSegment liveTier, bool flushesEnded)
    {
        lock (_frozenLock)
        {
            _snapshotsClosed = true;
            var tiers = new List<HotTierSegment>(1 + _frozenHot.Count) { liveTier };
            int leftFrozen = 0;
            if (flushesEnded)
            {
                foreach (var (tier, _) in _frozenHot) tiers.Add(tier);
                _frozenHot.Clear();
            }
            else
            {
                // Which of them a still-running flush reads cannot be told apart, so none is
                // freed here. A flush that finishes later retires its own tier the usual way.
                leftFrozen = _frozenHot.Count;
            }
            return (tiers, leftFrozen);
        }
    }

    /// <summary>
    /// Frees the teardown's tiers by the retire list's rule, as <see cref="RetireHotTier"/> frees one: now if no reader
    /// is open, otherwise when the last one closes (<see cref="DrainRetired"/>). Tiers retired before shutdown too.
    /// </summary>
    private void RetireTiersAtShutdown(List<HotTierSegment> tiers)
    {
        lock (_retireLock)
        {
            _retired.AddRange(tiers);
            if (Volatile.Read(ref _activeReaders) == 0)
            {
                foreach (var t in _retired) t.Dispose();
                _retired.Clear();
            }
        }
    }

    /// <summary>
    /// What to wait on for <paramref name="count"/> to fall to zero — a task that whoever brings it there completes, through
    /// <paramref name="source"/> — or null when it is zero already.
    /// </summary>
    private static Task? DrainOf(ref int count, ref TaskCompletionSource? source)
    {
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref source, drained);
        Interlocked.MemoryBarrier();   // the decrement's read of the source must see it, or this read must see the zero
        return Volatile.Read(ref count) == 0 ? null : drained.Task;
    }

    /// <summary>True if <paramref name="task"/> completes by the <see cref="Environment.TickCount64"/> deadline.</summary>
    private static async Task<bool> CompletesBy(Task task, long deadline)
    {
        try
        {
            await task.WaitAsync(Until(deadline)).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) { return false; }
    }
}
