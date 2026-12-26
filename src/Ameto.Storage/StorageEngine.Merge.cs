using System.Numerics;
using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Storage;

public sealed partial class StorageEngine
{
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
    // A bound on the COUNT alone: each source is an open reader, a mapped view and its block
    // index, for the length of the merge. What the sources hold of their pages is bounded apart
    // (SelectMergeRun, _mergeSourcesBudgetBytes): a source has a page in hand only while its rows
    // lie around the row being merged, so 512 files that follow one another hold one page.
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
    ///
    /// <para><paramref name="sourcesBudget"/> is what a merge may hold of its sources and
    /// <paramref name="unfit"/> takes the files that cannot be merged for it, as
    /// <see cref="SelectMergeRun"/> has them. The engine passes its own
    /// (<see cref="_mergeSourcesBudgetBytes"/>); they are arguments so that a probe can ask what
    /// would be merged without the bound, and see that on its shape the answer is the same.</para>
    /// </summary>
    internal List<SegmentInfo>? SelectMergeBatch(long sourcesBudget, List<SegmentInfo>? unfit)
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
            // Not a file a deletion by a filter holds, or its preview: merged, its rows would be in a
            // file nothing holds, shown again and never removed (see StorageEngine.Deletions).
            if (IsHeld(s)) continue;
            // Nor one that serves the events of an older-format file still on disk under its key: merged,
            // nothing would say that file's events are served, and it would be written again (HasOldFormatTwin).
            if (HasOldFormatTwin(SegmentKey.Of(s))) continue;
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

            // Nor is a file whose pages nobody has walked: what a merge would hold of it is not
            // known. An import that finds its file already in place registers it ahead of that
            // walk (ImportSegment), and the entry says so by a zero; it is planned once it says.
            if (s.LargestPageStagedBytes == 0) continue;

            // Nor one a merge could not hold even by itself. It is left as it is, said once, and
            // — as with a maximal file — it is not among the candidates rather than a wall between
            // them: the files on either side of it are merged as if it were not there.
            if (MergeAloneBytes(s) > sourcesBudget)
            {
                unfit?.Add(s);
                unfit?.Add(s);
                continue;
            }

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

            var run = SelectMergeRun(list, MinSourcesFor(key, policy, now), target, maximal, sourcesBudget, unfit);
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

            var run = SelectMergeTierRun(list, MinSourcesFor(key, policy, now), target, maximal, sourcesBudget, unfit);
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
    ///
    /// <para>WHAT THE SOURCES HOLD bounds a run as well (<paramref name="sourcesBudget"/>,
    /// <see cref="MergeSourceBytes"/>). A merge has a page in hand of each file whose rows lie
    /// around the row being merged: of a file from its first row to its last. So a run stops at
    /// the first file whose rows begin while files already in it, holding more together with it
    /// than a merge may, have not ended. Files that follow one another never stop a run this way,
    /// however many and however heavy. A run stopped so is merged BELOW the fanout: more files
    /// would not make it larger, the next one being the one it cannot hold. Two files that
    /// cannot be held together are no run at all, here, at selection, where it costs the pass
    /// nothing; they are reported in <paramref name="unfit"/>, a pair at a time, for the engine
    /// to say so once. A file that does not fit even by itself is reported as a pair with
    /// itself, whatever stood before it; the engine does not offer such a file at all
    /// (<see cref="SelectMergeBatch"/>), so that it is not in the way of the files around it.</para>
    /// </summary>
    internal static List<SegmentInfo>? SelectMergeRun(
        List<SegmentInfo> byTime, int minSources, long target, long maximal,
        long sourcesBudget = long.MaxValue, List<SegmentInfo>? unfit = null)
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
            long held    = 0;       // what the run's sources hold, were every one of them held at once
            long most    = -1;      // what they hold at the most at one time: worked out from the first file that needs it
            int  page    = 0;       // the largest page among them, which the writer holds more for
            bool stopped = false;   // at a file the run cannot be held with

            for (int i = start; i < byTime.Count && run.Count < MergeMaxSources; i++)
            {
                var  s = byTime[i];
                long p = Math.Max(1, SegmentPayloadBytes(s));
                long lo = Math.Min(runMin, p), hi = Math.Max(runMax, p);
                if (run.Count > 0 && (hi > lo * MergeRunSizeRatio ||
                                      payload + p > target ||
                                      events + s.EventCount > MergeMaxEvents)) break;

                // Every source at once, with what the writer holds more for the run's largest
                // page (MergeRunBytes), is the most a run can hold, and where that fits nothing
                // more is asked. Where it does not, the sources are counted as they are held:
                // with a file, only the files still being read when its rows begin.
                long own  = MergeSourceBytes(s);
                long more = LargePageBuildBytes(Math.Max(page, s.LargestPageStagedBytes));
                bool fits = held + own + more <= sourcesBudget;
                if (!fits || most >= 0)
                {
                    if (most < 0) most = MergeRunSourceBytes(run);
                    long together = Math.Max(most, HeldWhenItBegins(run, run.Count, s));
                    fits = together + more <= sourcesBudget;
                    if (fits) most = together;
                }
                if (!fits)
                {
                    stopped = run.Count > 0;
                    if (unfit is not null)
                    {
                        // Said of the file the bound is about. One a merge could not take even by
                        // itself, whatever the run before it is; or, of a run of one, the two that
                        // cannot be merged together — the second would have fitted by itself. A
                        // run of two or more that stops here is merged.
                        if (MergeAloneBytes(s) > sourcesBudget) { unfit.Add(s);      unfit.Add(s); }
                        else if (run.Count == 1)                { unfit.Add(run[0]); unfit.Add(s); }
                    }
                    break;
                }

                run.Add(s);
                payload += p;
                events  += s.EventCount;
                held    += own;
                page     = Math.Max(page, s.LargestPageStagedBytes);
                runMin = lo; runMax = hi;
            }

            if (run.Count < 2) continue;
            if (payload - runMax < runMax / MergeGrowthFactor) continue;
            if (run.Count < minSources && payload < maximal && !stopped) continue;
            return run;
        }
        return null;
    }

    /// <summary>
    /// Says, once a file in the life of the process, which files the selection just made found it
    /// cannot merge with the file beside them (<see cref="_mergeUnfit"/>). Such files are not a
    /// fault and nothing is wrong with them: they are served and expire as every file does, and
    /// stay as many as they are. An operator who sees the file count of a level not coming down
    /// has the reason here, and what would change it.
    /// </summary>
    private void WarnOfFilesNotMergedTogether()
    {
        for (int i = 0; i + 1 < _mergeUnfit.Count; i += 2)
        {
            var a = _mergeUnfit[i];
            var b = _mergeUnfit[i + 1];
            // Neither has been named: a file that stays is so named once, though the file
            // beside it be a new one after every merge.
            SegmentKey ka = SegmentKey.Of(a), kb = SegmentKey.Of(b);
            if (_mergeUnfitWarned.Contains(ka) || _mergeUnfitWarned.Contains(kb)) continue;
            _mergeUnfitWarned.Add(ka);
            _mergeUnfitWarned.Add(kb);

            const double Mb = 1024 * 1024;
            if (ReferenceEquals(a, b))
                _logger.LogWarning(
                    "Merge: {File} is left as it is. A merge would hold {Need:F0} MB for it at a time (its largest page stands for " +
                    "{Page:F1} MB of rows, its widest has {Chunks} columns), and may hold {Budget:F0} MB beyond its writer's own " +
                    "part on this node. The file is served and expires as any other; a larger memory limit lets it merge.",
                    Path.GetFileName(a.FilePath), MergeAloneBytes(a) / Mb, a.LargestPageStagedBytes / Mb, a.WidestPageChunks,
                    _mergeSourcesBudgetBytes / Mb);
            else
                _logger.LogWarning(
                    "Merge: {File} is not merged with {Other}. A merge would hold {Need:F0} MB for the two (their largest pages " +
                    "stand for {Page:F1} MB and {OtherPage:F1} MB of rows, their widest have {Chunks} and {OtherChunks} columns), " +
                    "and may hold {Budget:F0} MB beyond its writer's own part on this node. " +
                    "Both are served and expire as any other file; a larger memory limit lets them merge.",
                    Path.GetFileName(a.FilePath), Path.GetFileName(b.FilePath),
                    MergeRunBytes([a, b]) / Mb, a.LargestPageStagedBytes / Mb, b.LargestPageStagedBytes / Mb,
                    a.WidestPageChunks, b.WidestPageChunks, _mergeSourcesBudgetBytes / Mb);
        }
        _mergeUnfit.Clear();
    }

    /// <summary>
    /// What the sources of <paramref name="run"/> hold when the rows of <paramref name="next"/>
    /// begin, <paramref name="next"/> with them: the price of each whose rows have not ended by
    /// then. A file that ends at the very tick the next begins counts: its last row may sort
    /// after the other's first. <paramref name="run"/> is in the order of its files' first rows
    /// (its first <paramref name="count"/> are looked at), and <paramref name="next"/> begins no
    /// earlier than any of them — which is what makes the files still being read then the only
    /// ones ever held together with it.
    /// </summary>
    private static long HeldWhenItBegins(List<SegmentInfo> run, int count, SegmentInfo next)
    {
        long held = MergeSourceBytes(next);
        for (int k = 0; k < count; k++)
            if (run[k].MaxTimestampTicks >= next.MinTimestampTicks) held += MergeSourceBytes(run[k]);
        return held;
    }

    /// <summary>
    /// What the sources of a merge of <paramref name="byTime"/> hold at the most at one time, by
    /// <see cref="MergeSourceBytes(SegmentInfo)"/>: the files in the order of their first rows, as
    /// the planner has them. The sources held together are the most when some file's rows begin,
    /// so it is looked for there.
    /// </summary>
    internal static long MergeRunSourceBytes(List<SegmentInfo> byTime)
    {
        long most = 0;
        for (int i = 0; i < byTime.Count; i++)
            most = Math.Max(most, HeldWhenItBegins(byTime, i, byTime[i]));
        return most;
    }

    /// <summary>
    /// What a merge needs beyond its writer's part to take <paramref name="source"/> at all: a
    /// page of it in hand, and what its writer holds more for the file's largest page
    /// (<see cref="LargePageBuildBytes"/>).
    /// </summary>
    internal static long MergeAloneBytes(SegmentInfo source) =>
        MergeSourceBytes(source) + LargePageBuildBytes(source.LargestPageStagedBytes);

    /// <summary>
    /// What a merge of <paramref name="byTime"/> — the files in the order of their first rows —
    /// holds at the most beyond its writer's part: its sources at the time they hold the most
    /// (<see cref="MergeRunSourceBytes"/>), and what its writer holds more for the largest page
    /// among them (<see cref="LargePageBuildBytes"/>). What <see cref="SelectMergeRun"/> keeps
    /// within its budget, said of a whole run.
    ///
    /// <para>The two are added though they need not fall together: a writer has a large row in
    /// hand from the moment its source gives it until the page it made is written, and by then
    /// that source may be done and the next begun. So the largest page is the run's, not that
    /// of the files being read at one time.</para>
    /// </summary>
    internal static long MergeRunBytes(List<SegmentInfo> byTime)
    {
        int page = 0;
        foreach (var s in byTime) page = Math.Max(page, s.LargestPageStagedBytes);
        return MergeRunSourceBytes(byTime) + LargePageBuildBytes(page);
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
        List<SegmentInfo> byTime, int minSources, long target, long maximal,
        long sourcesBudget = long.MaxValue, List<SegmentInfo>? unfit = null)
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
            var run = SelectMergeRun(tier, minSources, target, maximal, sourcesBudget, unfit);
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
    /// The planner picks the batch (<see cref="TryOpenMergeBatch"/>) and the merge is <see cref="MergeSourcesAsync"/>'s.
    /// </summary>
    private Task<bool> MergeOneBatchAsync(CancellationToken ct) =>
        TryOpenMergeBatch(ct, out var consumed, out var readers)
            ? MergeSourcesAsync(consumed, readers, drop: null, result: null, ct)
            : NothingMerged;

    private static readonly Task<bool> NothingMerged = Task.FromResult(false);

    /// <summary>
    /// The planner's half of a merge pass: picks a batch and opens its sources. It awaits nothing, so
    /// it runs in its caller's frame. False when there is nothing to merge; true hands the readers on,
    /// and whoever takes them closes them.
    /// </summary>
    private bool TryOpenMergeBatch(
        CancellationToken ct,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out List<SegmentInfo>? consumed,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out List<SegmentReader>? readers)
    {
        consumed = null;
        readers  = null;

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
        foreach (var stale in _mergeUnfitWarned)
            if (!_segments.ContainsKey(stale))
                _mergeUnfitWarned.Remove(stale);

        for (int attempt = 0; attempt < MergeWindowAttempts && consumed is null; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            // Recomputed per attempt: _mergeSkip may have grown.
            _mergeUnfit.Clear();
            var sources = SelectMergeBatch(_mergeSourcesBudgetBytes, _mergeUnfit);
            WarnOfFilesNotMergedTogether();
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
        return consumed is not null && readers is not null;
    }

    /// <summary>What a merge that leaves rows out ended as, beside the true or false of <see cref="MergeSourcesAsync"/>.</summary>
    internal sealed class MergeResult
    {
        /// <summary>The file it published in its sources' place.</summary>
        public SegmentInfo? Output;
        /// <summary>It left every row out: nothing was published, and its sources are as they were.</summary>
        public bool NothingLeft;
        /// <summary>It left no row out: nothing was published, and its sources are as they were.</summary>
        public bool NothingDropped;
        /// <summary>It stopped at a source that is damaged: nothing was published, and its sources are as they were.</summary>
        public bool SourcesDamaged;
        /// <summary>
        /// It would have left out another number of rows than its drop was told to expect: nothing was
        /// published, and its sources are as they were. The two numbers, in words.
        /// </summary>
        public string? Refused;
    }

    /// <summary>
    /// Merges <paramref name="consumed"/>, whose opened <paramref name="readers"/> it takes and closes, into one new
    /// file and puts it in their place: true when it did. The caller holds the merge gate.
    ///
    /// <para>With a <paramref name="drop"/> the output is its sources less the rows that names — one source then: a
    /// file written again without some of its events. The steps are the same, so a stop at any of them leaves what a
    /// merge leaves: the sources as they were, or the output in their place.</para>
    ///
    /// <para>Its waits are the two polls (round 7): the manifest is written and the merge streamed in this frame, and
    /// each poll's catch gives back what the frame holds there. Built with the owner builder, whose registrations on a
    /// task are made again when they run out of memory.</para>
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder<>))]
    private async Task<bool> MergeSourcesAsync(
        List<SegmentInfo> consumed, List<SegmentReader> readers, MergeRowDrop? drop, MergeResult? result, CancellationToken ct)
    {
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
        SegmentInfo? written;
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
            written = MergeToCold(readers, segId, segPath, expectEvents, drop, ct);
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
        catch (RewriteRefusedException ex)
        {
            // Not damage and not the moment: the source reads, and holds another number of rows to
            // leave out than was counted. Nothing reached segPath; the caller says what becomes of it.
            ReleaseHeavyPermit();
            foreach (var r in readers) r.Dispose();
            if (result is not null) result.Refused = ex.Message;
            try { File.Delete(manifestPath); } catch { /* recovery drops it anyway */ }
            return false;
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
                if (result is not null) result.SourcesDamaged = true;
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

        if (written is not { } info)
        {
            // Every row was left out, or none: nothing was moved into place, the sources are as they
            // were, and the manifest names an output that will not come.
            try { File.Delete(manifestPath); } catch { /* recovery drops it: its output is not there */ }
            if (result is not null)
            {
                result.NothingDropped = drop is { Dropped: 0 };
                result.NothingLeft    = !result.NothingDropped;
            }
            return false;
        }
        if (result is not null) result.Output = info;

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

        if (drop is null)   // a rewrite is said by who asked for it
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
    /// index group's sink. Peak is one unpacked page of each source whose rows lie around the
    /// row in hand, plus one index group — flat in the merged segment's size, which is the
    /// whole point, and bounded by the planner where the sources lie over one another
    /// (<see cref="MergeSourceBytes"/>).</para>
    ///
    /// <para>A page that needs no merging is not pulled apart at all
    /// (<see cref="SegmentWriter.CopiesReadyPages"/>): one that a merge packed before, full
    /// enough, with no row of another source before its end, goes into the new file as the bytes
    /// it is, and its part of the page index goes with it. The first merge of flushed files still
    /// builds every page — that is where a page is packed for keeps; the merges after it, whose
    /// sources follow one another in time, mostly move.</para>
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
        List<SegmentReader> readers, SegmentId segId, string segPath, long expectEvents, CancellationToken ct) =>
        MergeToCold(readers, segId, segPath, expectEvents, drop: null, ct)!;

    /// <summary>
    /// <see cref="MergeToCold(List{SegmentReader}, SegmentId, string, long, CancellationToken)"/>, less the rows
    /// <paramref name="drop"/> names. What it wrote and what it left out must add up to what its sources hold, or
    /// nothing is published. Null — and nothing at <paramref name="segPath"/> — when it left every row out, or none:
    /// there is no file to put in the sources' place, or none that differs from them.
    /// </summary>
    internal SegmentInfo? MergeToCold(
        List<SegmentReader> readers, SegmentId segId, string segPath, long expectEvents, MergeRowDrop? drop, CancellationToken ct)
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
            // HC HAPPENS HERE, and only here. A merge is off the ingest path, and its output is
            // the long-lived file — so the extra encode is paid once, on a background pass,
            // against a file that is read and kept until retention deletes it. ONCE: a page an
            // earlier merge packed this way is moved as it is by the next, not packed again
            // (SegmentWriter.CopiesReadyPages). The flush path stays on the fast level: its
            // output is short-lived and this merge is what rewrites it.
            //
            // MEASURED (MergeCompressionProbe, 48k trace-carrying prop-dense events): the
            // blocks shrink 12.8 % (26.5 % on body-logging events), the FILE shrinks 2.8 %
            // because index sections are 78-90 % of it, and the merge costs ~18 % more wall
            // clock — on the stand's volume, seconds of one core a day.
            using (var writer = new SegmentWriter(tmpPath, _groupPayloadBudgetBytes, SegmentCompression.High)
                                { WritesCountsSummary = _segmentsCarryCounts })
            {
                ISegmentEventSource rows = drop is null ? source : new RowsLeftSource(source, drop);
                writer.WriteEvents(rows, IndexSinkFactory, ct);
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
            long leftOut = drop?.Dropped ?? 0;
            if (info.EventCount + leftOut != expectEvents)
                throw new InvalidDataException(drop is null
                    ? $"merge wrote {info.EventCount} events but its sources hold {expectEvents}"
                    : $"rewrite wrote {info.EventCount} events and left out {leftOut} but its source holds {expectEvents}");
            // A drop that was told how many rows it would leave out leaves out that many, or nothing
            // is published: the number came from another reading of the file, and the two not agreeing
            // means one of them is wrong about which events these are.
            if (drop is { Expected: long counted } && leftOut != counted)
                throw new RewriteRefusedException($"it holds {leftOut} event(s) to leave out, and {counted} were counted");
            if (drop is not null && (info.EventCount == 0 || leftOut == 0))
            {
                File.Delete(tmpPath);
                return null;
            }

            ct.ThrowIfCancellationRequested();
            File.Move(tmpPath, segPath, overwrite: false);
            return info.At(segPath);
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
}
