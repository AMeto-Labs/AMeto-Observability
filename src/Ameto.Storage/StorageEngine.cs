using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Storage.Columnar;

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
    /// O(group) rather than O(segment) — what a sink holds goes at the boundary.</para>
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
    /// What a merge may hold beyond its writer's part (<see cref="MergeSourcesBudget"/>), which the
    /// planner takes no run above. Set once, by the constructor; a test lowers it to meet the
    /// bound with small files.
    /// </summary>
    internal long _mergeSourcesBudgetBytes = long.MaxValue;
    /// <summary>
    /// The longest message template and the longest exception an event is admitted with
    /// (<see cref="MaxMessageBytes"/>, <see cref="MaxExceptionBytes"/>). A live event with a longer one is
    /// refused as one whose properties do not fit a chunk is; a replay of a log written under a
    /// higher limit is taken as it is.
    /// </summary>
    private readonly int _maxMessageBytes, _maxExceptionBytes;
    /// <summary>The largest page the limits in force admit (<see cref="LargestPageBytes"/>): what every flush is priced for.</summary>
    private readonly long _largestPageBytes;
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
    /// Managed bytes one flush's build is priced at whatever its tier's rows are
    /// (<see cref="FlushBuildBytes"/>): 20 MB, and <see cref="FlushBuildBytesPerEvent"/> bytes for
    /// every event the tier can hold — 22 MB for the default 64 MB tier of 131 072 events.
    ///
    /// <para>MEASURED (<c>tests/Ameto.Perf/BuildStateProbe</c>: what a flush has in use while it
    /// writes, apart from the buffers the array pool keeps idle). What a flush holds is a PAGE's
    /// and a group's, not a tier's: the columns of the page being put together, the three sets
    /// of entries the page index keeps of it, the filters of the group's pages and the lists of
    /// its buckets and names. A tier of ordinary rows has 4 MB in use; one of a wide schema, two
    /// thousand columns a page, 15 MB; one whose every row brings property names no other row
    /// has, 13 MB; one of text in which nothing repeats, 10 MB. Beside that a flush keeps its
    /// events in order, 9 to 14 bytes an event: where the tier is 256 MB the same rows have 7 and
    /// 18 MB.</para>
    ///
    /// <para>The price was 1 400 bytes an event, 175 MB for the default tier: what the index that
    /// named rows held, and it stood for as long as a large value was bounded by nothing — a tier
    /// with one event of 15 MB had 135 MB in use. A large value is bounded now and priced by
    /// itself (<see cref="LargePageBuildBytes"/>).</para>
    /// </summary>
    private const long FlushBuildBaseBytes = 20L * 1024 * 1024;

    /// <summary>What a flush is priced at for keeping one event of its tier in order: see <see cref="FlushBuildBaseBytes"/>.</summary>
    private const int FlushBuildBytesPerEvent = 16;

    /// <summary>
    /// Managed bytes a build's writer is priced at, more, for a PAGE LARGER THAN PAGES ARE CUT,
    /// per byte of it past <see cref="LargePageFreeBytes"/> (<see cref="LargePageBuildBytes"/>).
    ///
    /// <para>A page that is one large row holds it four times while it is put together: in the
    /// set of its column's values, in the column's encoded stream, in what the compressor gives
    /// back, and in the page. Each is an array of the pool, which has arrays of powers of two, so
    /// a value just over one size takes twice its length in each: eight times its length at the
    /// most. MEASURED, in use: an exception of 8 MB and a byte, 53 MB (6.6 times); a property of
    /// 4 MB, 31 MB; of 7.5 MB, 36 MB; a property and an exception of 7.5 MB each, 60 MB.</para>
    ///
    /// <para>The page index holds nothing by the row's length: a text longer than a window is
    /// folded and cut a window at a time, and the entries a page's filters are made of are
    /// bounded (<c>PageIndexBuilder.TextWindow</c>, <c>PageIndexBuilder.PageEntries</c>). Before
    /// that it held a text eleven to twenty-two times over, and a property of 7.5 MB cost a flush
    /// 115 MB.</para>
    /// </summary>
    private const int LargePageBuildBytesPerByte = 8;

    /// <summary>
    /// The page a build's base price covers whatever is in it: twice the size pages are cut at.
    /// A flush cuts a page at <see cref="PageBuilder.DefaultMaxBytes"/> and a merge may write one
    /// half as large again, to end where a page of a source ends; a page of 1 MB that is one
    /// value has 12 MB in use.
    /// </summary>
    private const long LargePageFreeBytes = 2L * PageBuilder.DefaultMaxBytes;

    /// <summary>
    /// What a build's writer is priced at, more, for a page of <paramref name="pageBytes"/> staged
    /// bytes: nothing for a page the base price covers (<see cref="LargePageFreeBytes"/>), and
    /// <see cref="LargePageBuildBytesPerByte"/> bytes for each byte past that. Only a page that is
    /// one row is as large: a row that does not fit the page in hand is a page of its own.
    /// </summary>
    internal static long LargePageBuildBytes(long pageBytes) =>
        LargePageBuildBytesPerByte * Math.Max(0L, pageBytes - LargePageFreeBytes);

    /// <summary>The most either text limit of an event may be set to: what a block of a tier's exception arena holds, 8 MB.</summary>
    internal const int MaxEventTextBytes = HotTierSegment.ExceptionBlockBytes;

    /// <summary>The longest message template an event is admitted with: <c>Ingestion.MaxEventMessageBytes</c>, at most <see cref="MaxEventTextBytes"/>.</summary>
    internal static int MaxMessageBytes(IngestionOptions ingestion) => TextLimit(ingestion.MaxEventMessageBytes);

    /// <summary>The longest exception an event is admitted with: <c>Ingestion.MaxEventExceptionBytes</c>, at most <see cref="MaxEventTextBytes"/>.</summary>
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

    /// <summary>What a row is counted as beside its properties, template and exception: its fixed columns, and a service name of the longest ingestion keeps (1 KB).</summary>
    private const int RowOverheadBytes = 2 * 1024;

    /// <summary>
    /// The largest page the limits admit, which is the largest ROW they admit: its properties
    /// (<c>Ingestion.MaxEventPayloadBytes</c>, at most a chunk of a tier), its message template
    /// (<see cref="MaxMessageBytes"/>), its exception (<see cref="MaxExceptionBytes"/>), and the
    /// little every row has (<see cref="RowOverheadBytes"/>). No less than the size pages are cut
    /// at.
    ///
    /// <para>The properties' limit is the endpoint's: it drops a larger event before its batch
    /// comes to the engine, whose own door holds properties to a chunk. So this is the largest
    /// row of a client's; a caller that writes to the engine itself is priced as if it kept to
    /// the setting (the server's own writers do: an audit line is a few hundred bytes).</para>
    /// </summary>
    internal static long LargestPageBytes(IngestionOptions ingestion) =>
        Math.Max(
            PageBuilder.DefaultMaxBytes,
            RowOverheadBytes
            + Math.Min(Math.Max(0L, ingestion.MaxEventPayloadBytes), HotTierSegment.ChunkPayloadBytes)
            + MaxMessageBytes(ingestion)
            + MaxExceptionBytes(ingestion));

    /// <summary>
    /// What one flush's build is priced at for a tier of <paramref name="tierBytes"/>
    /// (<c>HotTier.MaxSizeBytes</c>) whose largest page may be <paramref name="largestPageBytes"/>
    /// (<see cref="LargestPageBytes"/>): <see cref="FlushBuildBaseBytes"/>, the events' order, and
    /// <see cref="LargePageBuildBytes"/>. A flush cannot know what its tier will bring, so it is
    /// priced for the largest row the limits admit; a merge is planned by the largest page its
    /// sources have (<see cref="MergeRunBytes"/>).
    /// </summary>
    internal static long FlushBuildBytes(long tierBytes, long largestPageBytes) =>
        FlushBuildBaseBytes
        + (long)HotTierSegment.EventCapacityFor(Math.Max(1, tierBytes)) * FlushBuildBytesPerEvent
        + LargePageBuildBytes(largestPageBytes);

    /// <summary>
    /// Managed bytes ONE MERGE's build is priced at, at the least: its writer's part and a
    /// group's worth for its sources — 96 MB for the default 64 MB group.
    ///
    /// <para>A merge takes the same flush slot as an ingest flush (see <c>MergeToCold</c>) but is
    /// not sized by the tier, and it has two parts. Its WRITER holds what a flush's does — a
    /// page's columns and the page index's sets, a group's filters and lists — and seals a group
    /// at the group payload budget (<see cref="MergeWriterBytes"/>). Its SOURCES hold a page each
    /// of the files whose rows lie around the row in hand. The planner takes no run that would
    /// hold more than a merge is given beyond its writer's part
    /// (<see cref="MergeSourcesBudget"/>): a group's worth at the least.</para>
    ///
    /// <para>MEASURED (<c>tests/Ameto.Perf/BuildStateProbe</c>, 64 MB groups, in use): the writer
    /// has 5 MB of ordinary rows and 16 to 18 MB of a wide schema, or of rows that each bring
    /// property names no other row has. That is a page's, whatever the group: half a group's
    /// budget prices it where groups are 64 MB, and on a small host, where they are 24 MB or 8,
    /// the floor does (<see cref="FlushBuildBaseBytes"/>; it was 12 MB there, under what a wide
    /// schema's writer holds). A PAGE THAT IS ONE LARGE ROW is priced by the run that has it
    /// (<see cref="MergeRunBytes"/>): its writer holds the row as a flush's does.</para>
    /// </summary>
    internal static long MergeBuildBytes(long groupPayloadBudgetBytes) =>
        MergeWriterBytes(groupPayloadBudgetBytes) + Math.Max(1L, groupPayloadBudgetBytes);

    /// <summary>
    /// What one merge's build is priced at on a node whose limits admit a page of
    /// <paramref name="largestPageBytes"/> (<see cref="LargestPageBytes"/>): no less than
    /// <see cref="MergeBuildBytes(long)"/>, and enough to take a file that has such a page — a
    /// page of it in hand, as wide as a page can be, and what the writer holds more for it
    /// (<see cref="MergeAloneBytes"/>). So that what a flush is let write, a merge can read
    /// again: the file would otherwise stay as its flush wrote it for good.
    ///
    /// <para>The constructor gives a merge no more than the managed build share where the share
    /// is less than this. The planner then leaves such a file as it is, and says so
    /// (<see cref="SelectMergeRun"/>): a merge never holds what it was not given.</para>
    /// </summary>
    internal static long MergeBuildBytes(long groupPayloadBudgetBytes, long largestPageBytes) =>
        MergeWriterBytes(groupPayloadBudgetBytes)
        + Math.Max(
            Math.Max(1L, groupPayloadBudgetBytes),
            MergeSourceBytes(largestPageBytes, PageBuilder.MaxChunks) + LargePageBuildBytes(largestPageBytes));

    /// <summary>The writer's part of <see cref="MergeBuildBytes(long)"/>: half a group's payload budget, and no less than a flush's base.</summary>
    internal static long MergeWriterBytes(long groupPayloadBudgetBytes) =>
        Math.Max(FlushBuildBaseBytes, groupPayloadBudgetBytes / 2);

    /// <summary>
    /// What a merge may hold beyond its writer's part on this node — its SOURCES, and what its
    /// writer holds more for a page larger than pages are cut (<see cref="MergeRunBytes"/>).
    ///
    /// <para>ONE merge runs at a time, under one permit of the flush width, and the builds beside
    /// it are flushes: a tier's, a retried one, a despill. A permit stands for the dearer of a
    /// flush and a merge (<paramref name="perBuildManaged"/>), so what the permits stand for
    /// together, less what the flushes beside a merge are priced at
    /// (<paramref name="perFlushManaged"/> each), is the merge's — and the ceiling the width was
    /// sized for still holds. With a width of one that is one permit's worth. With more, and a
    /// merge dearer than a flush, it is more: on a host with room, as the limits ship, six
    /// permits of 96 MB less five flushes of 30.5 MB.</para>
    ///
    /// <para>Where the whole managed build share (<paramref name="managedBuildBytes"/>) is less
    /// than a build is priced at, the share is the bound: the width is one there, and a merge
    /// has the share to itself. Where the width was SET past what the share has room for
    /// (<c>HotTier.FlushConcurrency</c>), a merge has one permit's worth and no more. Never less
    /// than a merge's least price, which the group budget was scaled to fit.</para>
    /// </summary>
    internal static long MergeSourcesBudget(long perBuildManaged, long perFlushManaged, int width,
                                            long managedBuildBytes, long groupPayloadBudgetBytes)
    {
        long mine = Math.Min(perBuildManaged, managedBuildBytes);
        if (width > 1 && width * perBuildManaged <= managedBuildBytes)
            mine = width * perBuildManaged - (width - 1) * Math.Min(perFlushManaged, perBuildManaged);
        long permit = Math.Max(MergeBuildBytes(groupPayloadBudgetBytes), mine);
        return permit - MergeWriterBytes(groupPayloadBudgetBytes);
    }

    /// <summary>
    /// What a merge holds of ONE source while it has a page of that file in hand: the page as it
    /// is stored, and what it is unpacked into. A source holds that from the reading of its first
    /// block until its last row is passed (<see cref="SegmentEventCursor"/>), so a merge holds it
    /// of the files whose rows lie over one another in time, not of every file it has.
    ///
    /// <para>MEASURED (<c>BuildStateProbe.WhatASourceHolds</c>, in use). Pages of ordinary rows:
    /// 0.9 of what the page stands for, 0.45 MB of a full one. A page that is one property value:
    /// 4.5 times — the block as stored, the buffer it is unpacked through, the column and the row
    /// put together again, each an array of the pool's next size up. One that is one exception:
    /// 2.5 times. And beside the values 1.1 to 1.8 KB a column, 4.2 MB of a page of 2 048.</para>
    ///
    /// <para>The price is the worst of each: five times the file's largest page, 2 KB a chunk of
    /// its widest, and the 64 KB of buffers a page reader starts with. The worst and not the usual
    /// because a file says how large its largest page is and not what is in it: a page of ordinary
    /// rows with one long text column is unpacked the way one large value is. A file that does not
    /// say (<see cref="SegmentInfo.LargestPageStagedBytes"/> zero) is priced here as a full page
    /// of the usual size, and the engine does not plan it until it says
    /// (<see cref="SelectMergeBatch"/>): every way a file enters the catalog has it say, but for
    /// an import that finds its file already in place and registers it ahead of the walk.</para>
    /// </summary>
    internal static long MergeSourceBytes(SegmentInfo source) =>
        MergeSourceBytes(
            source.LargestPageStagedBytes > 0 ? source.LargestPageStagedBytes : PageBuilder.DefaultMaxBytes,
            source.WidestPageChunks);

    /// <summary><see cref="MergeSourceBytes(SegmentInfo)"/> of a file whose largest page is <paramref name="largestPageBytes"/> staged and whose widest has <paramref name="widestPageChunks"/> chunks.</summary>
    internal static long MergeSourceBytes(long largestPageBytes, int widestPageChunks) =>
        MergeSourceBaseBytes
        + MergeSourceBytesPerPageByte * largestPageBytes
        + (long)MergeSourceBytesPerChunk * widestPageChunks;

    private const int MergeSourceBaseBytes        = 64 * 1024;
    private const int MergeSourceBytesPerPageByte = 5;
    private const int MergeSourceBytesPerChunk    = 2 * 1024;

    /// <summary>
    /// Share of the managed build budget one merge's GROUP may be worth — a quarter, so that a
    /// merge at its least price (<see cref="MergeBuildBytes(long)"/>: its group, and its writer's
    /// part) costs under half the budget and stays inside the slot the admission arithmetic
    /// priced. The default 64 MB group is the ceiling, so a host with room merges exactly as it
    /// always did.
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
    /// The most builds a node runs at a time when it is not told a width
    /// (<c>HotTier.FlushConcurrency</c>). Three is what a host with room ran while a flush was
    /// priced at 175 MB (640 MB of builds). A build priced by measurement is a quarter of that,
    /// and the price alone would have doubled the width.
    ///
    /// <para>MEASURED, three against six on a host of 20 cores: a burst of six million dense events
    /// taken as fast as eight connections carry them, timed until all of it was in segments, in
    /// three interleaved pairs. Six wrote 4.4 % and 11.1 % faster in two pairs and 6.7 % slower in
    /// the third, for 67–137 MB more working set and 14–21 % more CPU; nothing was refused at
    /// either width. The process used about three cores at six and 2.4 at three: what bounds the
    /// write of a burst is not the number of builds. So three stays; a node that wants more is
    /// told so (<c>HotTier.FlushConcurrency</c>).</para>
    /// </summary>
    internal const int MaxDerivedFlushWidth = 3;

    /// <summary>
    /// The width a node gives itself: half its cores; no more builds than its managed share has
    /// room for at the price of the dearer build; no more than it has NATIVE room for frozen
    /// tiers; and no more than <see cref="MaxDerivedFlushWidth"/>. Never under one: a flush must
    /// always be able to run.
    ///
    /// <para>The native bound is here because the slots are floored at the width, so that every
    /// flush in flight can hold its tier: a width past what the native share has room for
    /// raises the slots, and the native ceiling, with it. A 512 MB container with a 64 MB tier
    /// has 128 MB for frozen tiers of 72 MB each — one — and 96 MB for builds of 44: two by the
    /// managed share alone, which is two tiers, 144 MB, in the room for one.</para>
    /// </summary>
    internal static int DerivedFlushWidth(int cores, long managedShare, long perBuild, long nativeShare, long tierFootprint)
    {
        long byMemory = managedShare / Math.Max(1, perBuild);
        long byNative = nativeShare / Math.Max(1, tierFootprint);
        return (int)Math.Clamp(Math.Min(Math.Min(cores / 2, byMemory), byNative), 1, MaxDerivedFlushWidth);
    }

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
    /// <para>Not a tier a replay or a despill reads its log into (<see cref="CreateRecoveryTier"/>): the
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
    /// Files the planner found it cannot merge, as pairs — with the file beside them, or with
    /// themselves, for one that does not fit alone: what a pass's selection reports
    /// (<see cref="SelectMergeBatch"/>, <see cref="SelectMergeRun"/>), and the files a Warning has
    /// named, so that each is named once in the life of the process. Both are touched only
    /// under the merge gate, as <see cref="_mergeDeferStrikes"/> is.
    /// </summary>
    private readonly List<SegmentInfo>   _mergeUnfit       = new();
    internal readonly HashSet<SegmentKey> _mergeUnfitWarned = new();   // internal for its test, as _mergeSkip is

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
    internal readonly SegmentCatalog _segments = new();   // internal for the test of an entry registered ahead of its walk, as _mergeSkip is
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

    /// <summary>
    /// When each message template was first seen (<see cref="TemplateJournal"/>): told by the door
    /// that takes events in, asked by a read that says which messages are new. Saved on the age
    /// loop's tick and when the engine closes.
    /// </summary>
    public TemplateJournal Templates { get; }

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
    /// the engine a 512 MB container would get on a machine that is not one — and, for the same
    /// reason, the cores (<paramref name="cores"/>; 0 = this machine's). Not public: the DI
    /// container only sees the constructor above.
    /// </summary>
    internal StorageEngine(
        IOptions<ServerOptions> options, RetentionStore retentionStore, ILogger<StorageEngine> logger,
        MemoryBudgets budgets, TimeSpan? maintenanceStartDelay = null, Task? bootScanHeldUntil = null,
        TimeSpan indexSinkWait = default, int cores = 0)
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
        //   managed — the build: the pages being put together and the page index of the group
        //             being written. Priced at the worst rows measured, and for the largest
        //             event the limits admit (FlushBuildBytes; tests/Ameto.Perf/BuildStateProbe).
        //             One of these is live per CONCURRENT flush, so it scales with
        //             _flushConcurrency.
        //   native  — the frozen tier itself, held until its cold segment is written.
        //             Scales with _flushSlots.
        //
        // Sizing the width off Environment.ProcessorCount alone (the old
        // ProcessorCount / 2, capped 8) ignored the managed half entirely: on a 20-core
        // host that is 8 concurrent builds, i.e. 8 × ~150 MB of index state on top of the
        // frozen tiers — the observed ~1 GB sawtooth, at ~40 % CPU for the length of the
        // burst. The width is now the smaller of the core-based figure and what the
        // managed budget affords — and of what the NATIVE budget affords, and of three
        // (DerivedFlushWidth): a build priced by measurement costs a quarter of what it was
        // priced at, and by the managed budget alone a 512 MB container would run two builds
        // where it ran one, holding two frozen tiers in the native room for one.
        long tierFootprint  = HotTierSegment.NativeBytesFor(Math.Max(1, _options.HotTier.MaxSizeBytes));
        int  eventCapacity  = HotTierSegment.EventCapacityFor(Math.Max(1, _options.HotTier.MaxSizeBytes));
        long largestPage      = LargestPageBytes(_options.Ingestion);
        _largestPageBytes     = largestPage;
        long largePageManaged = LargePageBuildBytes(largestPage);
        long perFlushManaged  = FlushBuildBytes(_options.HotTier.MaxSizeBytes, largestPage);
        _maxMessageBytes      = MaxMessageBytes(_options.Ingestion);
        _maxExceptionBytes    = MaxExceptionBytes(_options.Ingestion);
        WarnOfATextLimitNotAsSet("Ingestion.MaxEventMessageBytes", _options.Ingestion.MaxEventMessageBytes, _maxMessageBytes);
        WarnOfATextLimitNotAsSet("Ingestion.MaxEventExceptionBytes", _options.Ingestion.MaxEventExceptionBytes, _maxExceptionBytes);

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
        // A merge is priced to take a file with the largest page the limits admit, and for no
        // more than the whole share: where the share is less, the planner leaves such a file
        // as it is (SelectMergeRun), and a merge still holds no more than it was given.
        long perMergeManaged = Math.Min(
            MergeBuildBytes(_groupPayloadBudgetBytes, largestPage),
            Math.Max(MergeBuildBytes(_groupPayloadBudgetBytes), _budgets.ManagedBuildBytes));
        long perBuildManaged = Math.Max(perFlushManaged, perMergeManaged);

        // A width the node is told is taken as it is. The one it gives itself is bounded on
        // every side.
        int flushWidth = _options.HotTier.FlushConcurrency > 0
            ? Math.Min(_options.HotTier.FlushConcurrency, 64)
            : DerivedFlushWidth(cores > 0 ? cores : ProcessLimits.ProcessorCount,
                                _budgets.ManagedBuildBytes, perBuildManaged, _budgets.NativeTierBytes, tierFootprint);
        _flushConcurrency = new SemaphoreSlim(flushWidth);
        // One merge at a time, beside flushes: what the permits stand for together, less the
        // flushes beside it, is the merge's (MergeSourcesBudget).
        _mergeSourcesBudgetBytes = MergeSourcesBudget(perBuildManaged, perFlushManaged, flushWidth,
                                                      _budgets.ManagedBuildBytes, _groupPayloadBudgetBytes);
        long mergeMost = _mergeSourcesBudgetBytes + MergeWriterBytes(_groupPayloadBudgetBytes);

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

        // Report the ceilings these settings actually produce, not just the inputs — an
        // explicit HotTier.FlushConcurrency override raises them, and that should be
        // visible in the journal rather than inferred.
        long managedCeiling = (long)flushWidth * perBuildManaged;
        long nativeCeiling  = (long)flushSlots * tierFootprint;

        _logger.LogInformation(
            "Flush budgets: width={Width} (×{PerBuild} MB managed = {ManagedCeiling} MB; " +
            "a flush holds {PerFlush} MB, {LargePage} MB of it for the largest event the limits admit ({LargestEvent} KB), " +
            "a merge {PerMerge} MB in {GroupBudget} MB groups and {MergeMost} MB at the most), " +
            "slots={Slots} (×{Tier} MB native = {NativeCeiling} MB), frozen text≤{FrozenText} MB, tier={Events} events / {Payload} MB payload / {TierText} MB of its events' own text; " +
            "derived from a {ManagedLimit} MB managed-heap limit and {PhysicalLimit} MB physical: " +
            "managed≤{ManagedBudget} MB, native≤{NativeBudget} MB ({Source})",
            flushWidth, perBuildManaged / 1048576, managedCeiling / 1048576,
            perFlushManaged / 1048576, largePageManaged / 1048576, largestPage / 1024,
            perMergeManaged / 1048576, _groupPayloadBudgetBytes / 1048576, mergeMost / 1048576,
            flushSlots, tierFootprint / 1048576, nativeCeiling / 1048576, _frozenTextBudgetBytes / 1048576,
            eventCapacity, _options.HotTier.MaxSizeBytes / 1048576, _tierTextBytes / 1048576,
            _budgets.ManagedLimitBytes / 1048576,
            _budgets.PhysicalLimitBytes / 1048576,
            _budgets.ManagedBuildBytes / 1048576,
            _budgets.NativeTierBytes / 1048576,
            _budgets.IsConstrained ? "host-constrained" : "fixed ceilings");

        // Both clamps are floored so at least one flush can always proceed. That floor
        // WINS over the budget: at a large MaxSizeBytes a single tier no longer fits, and
        // the engine quietly runs above the ceiling rather than refusing to start. The
        // budget is a target, not a guarantee — say so instead of letting the line above
        // read like one.
        if (perBuildManaged > _budgets.ManagedBuildBytes || tierFootprint > _budgets.NativeTierBytes)
            _logger.LogWarning(
                "A single build of a {Payload} MB tier ({PerBuild} MB managed + {Tier} MB native) does not fit " +
                "the flush budget ({ManagedBudget} MB managed / {NativeBudget} MB native). One flush must always " +
                "be allowed to run, so these budgets cannot be honoured — peak RAM will exceed them. Of the " +
                "managed part {LargePage} MB is for the largest event the limits admit ({Properties} KB of " +
                "properties, {Message} KB of message template, {Exception} KB of exception): lower " +
                "Ingestion.MaxEventMessageBytes, Ingestion.MaxEventExceptionBytes or Ingestion.MaxEventPayloadBytes " +
                "to bring that down, and HotTier.MaxSizeBytes for the native part.",
                _options.HotTier.MaxSizeBytes / 1048576, perBuildManaged / 1048576, tierFootprint / 1048576,
                _budgets.ManagedBuildBytes / 1048576, _budgets.NativeTierBytes / 1048576,
                largePageManaged / 1048576,
                Math.Min(Math.Max(0L, _options.Ingestion.MaxEventPayloadBytes), HotTierSegment.ChunkPayloadBytes) / 1024,
                _maxMessageBytes / 1024, _maxExceptionBytes / 1024);
        _idGen    = new EventIdGenerator(_options.NodeId);
        _dataDir  = _options.DataDirectory;
        _walDir   = Path.Combine(_dataDir, "wal");
        _segDir   = Path.Combine(_dataDir, "segments");

        Directory.CreateDirectory(_walDir);
        Directory.CreateDirectory(_segDir);
        Templates = TemplateJournal.Open(_dataDir, logger, poolSize: TemplatePool.MaxPoolSize);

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
                corrupt.Length, BytesStillOnDisk(corrupt), _segDir);
        // Files of an older format, set aside by an earlier start's catalog scan, wait here to be
        // written again in this build's format (MigrateOldFormatOnceAsync), or for retention
        // (DeleteExpiredOldFormatFiles). Said once per start too, at Information: nothing is wrong
        // with them and nothing is asked of the operator, but they hold disk that no catalog
        // figure counts, and this line is the answer to where it went.
        var old = Directory.GetFiles(_segDir, "*.seg" + OldFormatMark);
        if (old.Length > 0)
            _logger.LogInformation(
                "Segments of an older format present: {Count} file(s), {Bytes:N0} bytes in {Dir} — set aside as " +
                ".seg.old at an earlier start and not served yet; {Next}, and retention removes a file that is not " +
                "when the period of its own events has passed.",
                old.Length, BytesStillOnDisk(old), _segDir,
                _options.LogMigration.Enabled
                    ? "they are written again in this build's format in the background"
                    : "writing them again is turned off (Ameto:LogMigration:Enabled)");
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

    // ── Helpers ───────────────────────────────────────────────────────────────

    private HotTierSegment CreateHotTier()
    {
        long payloadCapacity = _options.HotTier.MaxSizeBytes;
        // Event cap derived from the chunk geometry rather than a flat 2,000,000: chunks
        // are allocated whole, so a payload-only bound let a "64 MB" tier reach 1.1 GB
        // resident on small events (see HotTierSegment.ChunksFor). Both limits now cap the
        // same chunk count, making MaxSizeBytes a genuine ceiling on native memory.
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
    /// The bytes of the files a listing named, for a line of the log. One that has gone since the
    /// listing — an operator removing set-aside files while the server starts — counts as none: the
    /// sum used to ask each file's length unguarded, and a file gone in between was a
    /// FileNotFoundException out of the constructor, a server that did not start over a log line.
    /// </summary>
    internal static long BytesStillOnDisk(string[] files)
    {
        long total = 0;
        foreach (var file in files)
        {
            try { total += new FileInfo(file).Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* gone, or not to be looked at */ }
        }
        return total;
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
}
