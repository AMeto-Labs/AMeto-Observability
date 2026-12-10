using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using K4os.Compression.LZ4;
using MessagePack;

namespace Ameto.Tracing.Storage;

/// <summary>
/// Writes a batch of <see cref="SpanRecord"/> objects to a <c>.trc</c> columnar file
/// and a companion <c>.stats</c> sidecar with per-service duration histograms — per segment and,
/// from sidecar format 2, per block (see <see cref="StatsSidecar"/>).
///
/// <para>File format v4 — "RDTC":</para>
/// <code>
///   [Header — 27 bytes]
///     0   Magic        : uint32  "RDTC"
///     4   Version      : uint16  4
///     6   SpanCount    : uint32
///    10   MinStartNano : int64
///    18   MaxStartNano : int64
///    26   Flags        : byte   bit 0 = spans in start order across blocks (SortedByStartFlag)
///
///   [Span Blocks]
///     N × { uncompSize uint32 | compSize uint32 | LZ4 msgpack bytes (FlushLevel or MergeLevel) }
///     span: positional 11-element array
///       [ tid bin16, sid bin8, pid bin8|nil, Δts, dur, name, svc, kind, status, hsc, attrs map|nil ]
///       Δts: first span of a block = absolute unix nanos, the rest = varint delta
///       to the previous span (spans are sorted by start time, so deltas stay tiny).
///       Blocks decompress independently — the delta chain restarts per block.
///       attrs are written inline (typed msgpack values), not as a nested blob.
///
///   [TraceId Index — one LZ4 block; EMPTY from v4, traceCount = 0]
///     uncompSize uint32 | compSize uint32 | LZ4 bytes of:
///       traceCount uint32
///       per trace: traceId 16B | offsetCount uint32 | offsets uint32[]   (v2/v3 only)
///
///   [Service Index]
///     serviceCount uint32
///     per service: nameLen uint16 | name UTF-8 | blockCount uint32 | blockIndices uint32[]
///
///   [Bloom Index — per-block attribute blooms, see SpanBloom]
///     blockCount uint32
///     per block: byteLen uint32 | bitset bytes (0 bytes ⇒ no bloom, never skip)
///       — the LEGACY slots. Written EMPTY since the canonical hash (#86): 0 per block.
///     marker     uint32  "RDB3" (SpanBloom.CanonicalMarker)
///     foldPrint  uint64  SpanBloomFold.Fingerprint — which case-fold table built the blooms
///     per block: byteLen uint32 | bitset bytes   — the CANONICAL blooms
///     A file without the marker ends at the legacy slots and was hashed the pre-#86 way.
///
///   [Footer — 28 bytes]
///     traceIdxOffset uint64
///     svcIdxOffset   uint64
///     bloomIdxOffset uint64
///     footerMagic    uint32  "RDTF"
/// </code>
/// <para>
/// v3 versus v2: positional arrays replace string-keyed maps (~40 B of repeated
/// key strings per span gone), timestamps are block-local deltas instead of
/// 9-byte absolutes, attributes serialize inline (no per-span nested buffer),
/// root spans store nil instead of an 8-byte zero parent id, blocks are LZ4-HC (FlushLevel on a flush, the deeper MergeLevel on a merge),
/// the trace index is compressed, and per-block attribute blooms let TraceQL
/// skip blocks. v2 files remain readable (see <see cref="SpanReader"/>) and
/// migrate to v3 through the background compaction in <see cref="TraceStorageEngine"/>.
/// </para>
/// <para>
/// v4 versus v3: the TraceId index block is written EMPTY. It was 38% of every file and it
/// answered one question — where in this segment is trace X — that the global trace-id index
/// (<see cref="TraceIndexFile"/>) now answers for one 4 KB read instead of reading and
/// inflating all of it, per segment, on every lookup. The block and its OFFSET remain because
/// three block walks use that offset as the boundary where span blocks end; only the payload
/// is gone. A v4 segment with no usable index run is still readable: the spans carry their
/// trace ids, so <c>SpanReader</c> falls back to scanning, and the backfill rebuilds the run
/// from the same scan — slow, correct, and self-healing. v3 files are never rewritten for this
/// reason alone; they keep their index and are read exactly as before.
/// </para>
/// </summary>
internal static class SpanWriter
{
    private const uint   Magic       = 0x52_44_54_43; // "RDTC"
    private const uint   FooterMagic = 0x52_44_54_46; // "RDTF"
    /// <summary>
    /// The format a flush writes. THREE, NOT FOUR, AND THAT IS A ROLLOUT DECISION RATHER THAN A
    /// TECHNICAL ONE.
    ///
    /// <para>v4 is finished and read everywhere in this build. What is not finished is the fleet: a
    /// binary that predates it answers an unknown version with a content-shaped exception, its
    /// startup classifies that as corruption, and it DELETES the segment together with its three
    /// sidecars. So the day after an upgrade, rolling the binary back — one container command on
    /// this deployment — costs every trace written since, unrecoverably, and the log calls it
    /// "likely format v1". This build no longer does that (see
    /// <c>NewerSpanFormatException</c>), but the builds already out there do, and a format
    /// bump is only safe once every binary that might read the files tolerates it.</para>
    ///
    /// <para>Hence two phases. This release READS v4 and refuses to destroy it; a later one, once
    /// this build is everywhere, flips the default. An operator who knows their fleet can flip it
    /// today with <c>Ameto:Traces:SegmentFormatV4</c> — a one-way door, and labelled as one.</para>
    /// </summary>
    internal const ushort DefaultVersion = 3;

    /// <summary>The newest format this writer can produce — see <see cref="DefaultVersion"/>.</summary>
    internal const ushort NewestVersion  = 4;

    /// <summary>
    /// The start-time range a segment's FILE NAME declares: <c>spans-{min}-{max}-{count}-{nonce}.trc</c>,
    /// as a flush and a merge name it, or <c>spans-{min}-{max}-{count}.trc</c>, as the first builds did
    /// (the nonce came in June 2026). Either bound may be negative — a start time is whatever the
    /// producer sent — and the nonce is letters and digits.
    ///
    /// <para>WHAT IT IS FOR: the window of a file this build CANNOT read — a newer format, damage, a
    /// handle someone else holds — so that a read over another window can still be called whole
    /// (<c>UnreadableRegionLog</c>). The name is written from the same two values as the header, and
    /// unlike the header no format change can move it.</para>
    ///
    /// <para>STRICT, because the answer narrows a claim of completeness: anything else — an operator's
    /// copy, a name with two numbers — answers false, and the caller treats the file's window as
    /// unknown, which is every window.</para>
    /// </summary>
    internal static bool TryParseSegmentName(string trcPath, out long minNano, out long maxNano)
    {
        minNano = maxNano = 0;
        ReadOnlySpan<char> name = Path.GetFileName(trcPath.AsSpan());
        if (!name.StartsWith("spans-", StringComparison.OrdinalIgnoreCase)
         || !name.EndsWith(".trc", StringComparison.OrdinalIgnoreCase)) return false;
        name = name["spans-".Length..^".trc".Length];

        if (!TakeNumber(ref name, signed: true, out long min) || !TakeDash(ref name)
         || !TakeNumber(ref name, signed: true, out long max) || !TakeDash(ref name)
         || !TakeNumber(ref name, signed: false, out _)) return false;

        if (!name.IsEmpty)
        {
            if (!TakeDash(ref name) || name.IsEmpty) return false;
            foreach (char c in name)
                if (!char.IsAsciiLetterOrDigit(c)) return false;
        }

        minNano = min;
        maxNano = max;
        return true;

        static bool TakeDash(ref ReadOnlySpan<char> s)
        {
            if (s.IsEmpty || s[0] != '-') return false;
            s = s[1..];
            return true;
        }

        static bool TakeNumber(ref ReadOnlySpan<char> s, bool signed, out long value)
        {
            value = 0;
            int i = signed && !s.IsEmpty && s[0] == '-' ? 1 : 0;
            int digits = i;
            while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
            if (i == digits) return false;
            if (!long.TryParse(s[..i], System.Globalization.NumberStyles.AllowLeadingSign,
                               System.Globalization.CultureInfo.InvariantCulture, out value)) return false;
            s = s[i..];
            return true;
        }
    }

    /// <summary>
    /// Header flag (byte 26), bit 0: every span in the file is in start order ACROSS blocks, checked
    /// span by span by the writer that set it. The streaming merge sets it (<see cref="WriteMerged"/>
    /// refuses to publish a file it could not keep in order), and since Д1 so does a flush or a materialising
    /// merge (<see cref="Write"/>, which sorts its batch) when its order checks out.
    /// A reader that sees it may skip the blocks before a time window and stop after it
    /// (<c>SpanReader.StreamMatchingSpans</c>). Every reader that predates it reads the byte and
    /// ignores it, so the flag changes no file for them.
    /// </summary>
    internal const byte SortedByStartFlag = 0x01;

    /// <summary>Spans per block: every block but a file's last holds exactly this many.</summary>
    internal const int BlockSize = 4096;

    /// <summary>
    /// The LZ4 level a FLUSH writes its span blocks (and a v3 trace-index block) at — unless the
    /// engine knows the flush will never be merged, in which case it writes at <see cref="MergeLevel"/>
    /// (<c>TraceStorageEngine.FlushLevelFor</c>). L03_HC, not the L09_HC every block used to get.
    /// Measured on the writer's own bytes (TraceFlushProbe.Lz4_level_of_the_flush_blocks_measured):
    /// the compressor alone at L09_HC against L03_HC, per span — golden corpus 1,6 → 0,7 µs, varied
    /// 5,7 → 2,8 µs, resource-shaped 1,9 → 0,7 µs; on the golden 12 000-span flush L09_HC was ~1,6 of
    /// the flush's ~3,6 µs a span, so roughly 45 % of it. The file grows +1,9 % (golden), +1,2 %
    /// (varied) and +7,1 % (resource-shaped). A flush the planner can merge keeps that for an hour
    /// or two — the streaming merge takes a segment only past its one-hour minimum age — and the
    /// merge rewrites it at <see cref="MergeLevel"/>; a flush left standing by a merge backlog, or
    /// one the planner cannot place (compaction off, a 24 h window it does not fit), keeps L03_HC
    /// until retention. L00_FAST would be 4–8× cheaper again, but at +16–28 % on every such file, so
    /// it is not the default. A reader does not care which level wrote a block: the pickled frame is
    /// the same format at every level. Re-take the decision in the probe, on numbers.
    /// </summary>
    internal const LZ4Level FlushLevel = LZ4Level.L03_HC;

    /// <summary>
    /// The LZ4 level a MERGE — streaming or materialising — writes at, and the level a flush that
    /// will never be merged is written at. A merged file is read until retention deletes it, and a
    /// merged file below half a pass is merged again as flushes accumulate (hourly on a quiet host),
    /// each time at this level, so it keeps the deepest HC search: the same ladder puts L06_HC at
    /// +0,04–1,2 % of L09_HC's size (the most on the resource-shaped corpus, the realistic one) for
    /// 1,2–1,5× its encode rate — a few percent of an hourly merge's CPU against a percent of disk
    /// for the life of the file, which is not a trade worth making. Named so the two paths cannot
    /// drift apart silently: <see cref="Write"/> picks it for a merge (<c>recoverable: false</c>)
    /// unless told otherwise, and <see cref="WriteMerged"/> uses nothing else.
    /// </summary>
    internal const LZ4Level MergeLevel = LZ4Level.L09_HC;

    /// <param name="recoverable">
    /// True for a hot-tier flush, whose temp file the engine constructor may rename into
    /// place if a crash lost the rename — the spans exist nowhere else. FALSE for a
    /// compaction merge: its inputs are still on disk until it finishes, so resurrecting a
    /// merge temp would publish a second copy of everything it merged. Merge temps carry a
    /// distinct suffix and are always swept.
    /// </param>
    /// <param name="onNamed">
    /// Invoked with the final .trc path as soon as the name exists, BEFORE any file is created.
    /// The caller needs the name before the rename, not after: the rename is what makes the
    /// segment visible to the background cold scan, and a guard published afterwards leaves a
    /// window in which the scan adopts the segment while the flushing tier still holds the same
    /// spans — counting them twice in the stats, service graph and volume paths.
    /// </param>
    /// <param name="onTraceIndex">
    /// Invoked with the trace-to-offsets map this method already built, AFTER the .trc is
    /// published and only if it was. The trace-id index needs exactly this map, and building it
    /// here rather than reading it back out of the finished file is not merely cheaper: an index
    /// derived from a second, independent pass is an index that can disagree with the segment it
    /// describes. Handing over the writer's own is the only version that cannot. The map is a
    /// <see cref="TraceIndexPairs"/> whose array the callee now OWNS and must
    /// <see cref="TraceIndexPairs.Release"/>.
    /// </param>
    /// <param name="scratch">
    /// The engine's own scratch arrays (#90), or null for the shared pool. See
    /// <see cref="SpanWriteScratch"/>: a thread-pool flush otherwise missed the pool slot its last
    /// flush left on another thread, and allocated its biggest arrays on the LOH again.
    /// </param>
    /// <param name="level">
    /// The LZ4 level of the span blocks and the v3 trace-index block. Null picks the level from the
    /// path: <see cref="FlushLevel"/> for a flush (<paramref name="recoverable"/> true),
    /// <see cref="MergeLevel"/> for a merge (false) — so a caller cannot write a merge at the flush
    /// level by forgetting an argument. The engine passes <see cref="MergeLevel"/> explicitly for a
    /// flush it knows will never be merged (<c>TraceStorageEngine.FlushLevelFor</c>); the format tests
    /// pass <c>L09_HC</c> to compare layouts at one level.
    /// </param>
    public static SpanSegmentInfo Write(string dataDir, IList<SpanRecord> spans, bool recoverable = true,
                                        Action<string>? onNamed = null,
                                        Action<TraceIndexPairs>? onTraceIndex = null,
                                        ushort version = DefaultVersion,
                                        SpanWriteScratch? scratch = null,
                                        LZ4Level? level = null)
    {
        int count = spans.Count;
        if (count == 0) throw new InvalidOperationException("Cannot write empty span batch.");

        // ── Flush order, without a second copy of the batch ────────────────────────
        //
        // Sort by start time: keeps the per-block Δts encoding tiny and gives the trace/service
        // indices better block locality. What is sorted is a PERMUTATION, not the spans.
        //
        // THE CALLER'S LIST IS NOT OURS TO TOUCH, and the plan's note that "CompleteFlush hands
        // over a detached snapshot" is only half true. It is detached from the HOT TIER —
        // TakeSnapshotLocked swaps a fresh list in — but TraceStorageEngine then parks the same
        // reference in `_flushingSpans` for the whole of this call (cleared at :1870, after the
        // publish), and two read paths walk it while we run: the by-trace lookup at :656 and
        // `UnflushedSpansLocked` at :1930, which the trace list, the volume sparkline, the
        // per-service stats and the service graph all go through. They hold the ENGINE read lock;
        // this method holds nothing. A List<T>.Sort under them bumps the list's version stamp and
        // faults every live enumerator with "Collection was modified", and the ones that survived
        // would read a half-permuted tier. So: sort indices, leave the batch alone.
        //
        // The old shape copied 50 000 references into a fresh List first — 400 KB straight onto
        // the LOH, per flush, to be thrown away at the end of it. The permutation is an int per
        // span and the keys a long per span, both RENTED, so a steady flush loop allocates neither.
        //
        // BYTE-IDENTICAL, AND THIS IS THE ONE PLACE IT IS SUBTLE. Introsort is unstable, so ties —
        // and a real tier is full of them — are resolved by the algorithm's swap sequence rather
        // than by the data. Sorting `order` with a comparison that reads `keys[i]` performs
        // EXACTLY the comparisons the old code performed on the records, in the same sequence, and
        // Span<T>.Sort(Comparison<T>) is the very entry point List<T>.Sort(Comparison<T>) calls
        // (ArraySortHelper<T>.Sort → IntrospectiveSort), whose behaviour depends on nothing but
        // those comparison results. The permutation is therefore the same one, and
        // TraceFlushProbe's corpus — 12 000 spans over 500 start times, 24 ties apiece — is what
        // holds that claim to the byte.
        int[]  order = scratch?.RentOrder(count) ?? ArrayPool<int>.Shared.Rent(count);
        long[] keys  = scratch?.RentKeys(count)  ?? ArrayPool<long>.Shared.Rent(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                order[i] = i;
                keys[i]  = spans[i].StartTimeUnixNano;
            }
            order.AsSpan(0, count).Sort((a, b) => keys[a].CompareTo(keys[b]));

            var batch = new OrderedSpans(spans, order, count);
            return WriteOrdered(dataDir, in batch, recoverable, onNamed, onTraceIndex, version, scratch, level ?? (recoverable ? FlushLevel : MergeLevel));
        }
        finally
        {
            if (scratch is not null) { scratch.Return(keys); scratch.Return(order); }
            else
            {
                ArrayPool<long>.Shared.Return(keys);
                ArrayPool<int>.Shared.Return(order);
            }
        }
    }

    /// <summary>Whether every span of <paramref name="spans"/> starts at or after the one before it.</summary>
    private static bool InStartOrder(in OrderedSpans spans)
    {
        long prev = long.MinValue;
        for (int i = 0; i < spans.Count; i++)
        {
            long start = spans[i].StartTimeUnixNano;
            if (start < prev) return false;
            prev = start;
        }
        return true;
    }

    /// <summary>
    /// Test hook: <see cref="Write"/> in the order given, NOT sorted — the file a writer that skipped its sort
    /// would leave, for the test that such a file is not flagged as in start order. The first and the last span
    /// of <paramref name="order"/> are the header's range, as for <see cref="Write"/>.
    /// </summary>
    internal static SpanSegmentInfo WriteInGivenOrderForTest(string dataDir, IList<SpanRecord> spans, int[] order,
                                                             ushort version = DefaultVersion)
    {
        var batch = new OrderedSpans(spans, order, spans.Count);
        return WriteOrdered(dataDir, in batch, recoverable: true, onNamed: null, onTraceIndex: null, version, scratch: null, FlushLevel);
    }

    /// <summary>
    /// The body of <see cref="Write"/>, once the flush order is known. Split out so the rented
    /// permutation has exactly one <c>finally</c> guarding it, however this method leaves.
    /// </summary>
    private static SpanSegmentInfo WriteOrdered(string dataDir, in OrderedSpans spans, bool recoverable,
                                                Action<string>? onNamed,
                                                Action<TraceIndexPairs>? onTraceIndex,
                                                ushort version, SpanWriteScratch? scratch, LZ4Level level)
    {
        int  count   = spans.Count;
        long minNano = spans[0].StartTimeUnixNano;
        long maxNano = spans[count - 1].StartTimeUnixNano;

        // SAID, NOT ONLY DONE (Д1). Write sorts the batch by start, so every flush is in start order across
        // its blocks — and said nothing of it, so every reader read it whole. The flag is what lets a span scan
        // read a segment from its newest block down and stop where nothing older can make its cut. Checked span
        // by span all the same, as the merge checks it: a file out of order is not flagged, and is read whole.
        byte flags = version >= 3 && InStartOrder(in spans) ? SortedByStartFlag : (byte)0;

        // Nonce keeps the name unique across a v2→v3 rewrite of the same span
        // batch (same min/max/count → same name) — otherwise two flushes would
        // collide on one path. Sidecars share this base so they stay grouped. The
        // name is parsed back in ONE place, TryParseSegmentName: the window of a
        // file this build cannot read, which keeps the shape below a contract.
        string nonce    = Guid.NewGuid().ToString("N").Substring(0, 8);
        string baseName = $"spans-{minNano}-{maxNano}-{count}-{nonce}";
        string trcPath  = Path.Combine(dataDir, baseName + ".trc");
        onNamed?.Invoke(trcPath);

        // TEMP-NAME PROTOCOL. All four files are built at .tmp names, fsynced, and only
        // then renamed into place — sidecars first, the .trc LAST: its appearance is the
        // commit the background cold scan keys on. Building at the final path had three
        // failure modes, all closed here: a power loss after the caller's WAL reset left
        // a truncated .trc as the only copy of the flush (the next start deleted it as
        // unreadable, and the WAL had nothing to replay — ~50k spans gone); the cold
        // scan could open a half-written file and, failing on the missing footer,
        // DELETE it — on Linux even under the writer's live handle; and a failed
        // sidecar left a complete-looking .trc behind while the flush reported failure,
        // so every span of it replayed as a duplicate from the next restart. Leftover
        // .tmp files are swept by the TraceStorageEngine constructor, where no writer
        // can be live.
        string trcTmp        = trcPath + (recoverable ? ".tmp" : ".mrg.tmp");
        string statsFinal    = Path.Combine(dataDir, baseName + ".stats");
        string svcgraphFinal = Path.ChangeExtension(trcPath, ".svcgraph");
        string tracesumFinal = Path.ChangeExtension(trcPath, ".tracesum");

        // Accumulate service→block mapping and stats in a single pass through WriteBlock.
        //
        // THE TRACE INDEX IS ONE (trace, offset) PER SPAN, SORTED AFTER THE BLOCKS (TS#7(c)), not a
        // Dictionary<TraceId, List<uint>> with a List per trace and its growth arrays. Needed by the
        // v3 index block and by the caller's run; a v4 file with no caller needs neither.
        bool wantTraceIndex = version < 4 || onTraceIndex is not null;
        TraceSpanRef[]? traceRefs = wantTraceIndex
            ? scratch?.RentPairs(count) ?? ArrayPool<TraceSpanRef>.Shared.Rent(count)
            : null;
        int traceCount = 0;
        // A LIST WITH A LAST-BLOCK GUARD, NOT A SET. Block indices are handed to WriteBlock in
        // ascending order and are constant within a block, so "have I already recorded this block
        // for this service" is answered by looking at the last element — one comparison against a
        // red-black tree insertion per SPAN. The SortedSet was paying for an ordering the walk
        // already guaranteed, in a node per block per service.
        var svcBlockMap = new Dictionary<string, List<uint>>(StringComparer.Ordinal);
        // span → service, built HERE because the block pass is already holding both. It is what
        // .svcgraph needs to resolve a parent's service, and building it there cost a second full
        // walk of the batch (6,3 ms and a 50 000-entry dictionary per flush, measured). Same walk
        // order, same last-writer-wins for a duplicated span id, so the same map.
        var spanSvc     = new Dictionary<SpanId, string>(count);
        // The .stats sidecar, fed block by block as the blocks go out — see StatsSidecar.
        var stats       = new StatsSidecar.Builder();

        // Finals already renamed, for rollback if a later step of the publish fails.
        var published = new List<string>(3);

        // The LZ4 frames of every block and of the index, pickled into one rented buffer — the
        // engine's between flushes — instead of a fresh LOH array per block (PooledLz4Pickler).
        var pickler = new PooledLz4Pickler(scratch);

        try
        {
            using (var fs = new FileStream(trcTmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            using (var bw = new BinaryWriter(fs))
            {
                // ── Header ─────────────────────────────────────────────────────
                bw.Write(Magic);
                bw.Write(version);
                bw.Write((uint)count);
                bw.Write(minNano);
                bw.Write(maxNano);
                bw.Write(flags);

                // ── Span blocks ────────────────────────────────────────────────
                // One block buffer for the whole file, reset (not reallocated) per block.
                // The old shape allocated a fresh 1 MB ArrayBufferWriter per block, grew it
                // by Array.Resize under large attributes, then copied the whole thing again
                // with WrittenSpan.ToArray() — three LOH-sized allocations per 4096 spans,
                // ~145 MB of flush-path LOH churn in a 7-minute allocation trace.
                int written  = 0;
                var blockBuf = new ArrayBufferWriter<byte>(1024 * 1024);
                var blooms   = new List<byte[]>();
                // One bloom-hash set for the whole file, cleared per block — see WriteBlock.
                var bloomHashes = new HashSet<ulong>();

                while (written < count)
                {
                    int batchCount = Math.Min(BlockSize, count - written);
                    uint blockIdx  = (uint)(written / BlockSize);
                    WriteBlock(bw, in spans, written, batchCount, written, blockBuf, blockIdx,
                               traceRefs, svcBlockMap, spanSvc, bloomHashes, stats, blooms, pickler, level);
                    written += batchCount;
                }

                // One run per trace, offsets ascending inside it. The order is total (an offset is
                // one span's), so the result does not depend on the sort being stable.
                if (traceRefs is not null)
                {
                    var refs = traceRefs.AsSpan(0, count);
                    refs.Sort(new ByTraceThenOffset());
                    traceCount = CountTraces(refs);
                }

                // ── TraceId index ──────────────────────────────────────────────
                //
                // EMPTY FROM v4, AND THAT IS THE POINT OF v4. This block was 38% of every .trc,
                // and it existed to answer one question — "where in this file is trace X" — that
                // the trace-id index now answers globally, for one 4 KB read instead of reading
                // and inflating all of it, per segment, on every lookup.
                //
                // The OFFSET stays, and it is not vestigial: three block walks use it as the
                // boundary where span blocks end (`while (fs.Position < traceIdxOffset)`). What
                // goes is the payload. An empty block keeps the file's shape identical, so every
                // reader that only wants that boundary is untouched.
                //
                // A v4 segment whose .tix is missing is therefore not indexable by any cheap
                // route, and the reader answers that with a full span scan — expensive, correct,
                // self-healing (the backfill rebuilds the run from the same scan). See
                // SpanReader.ReadTraceOffsets.
                long traceIdxOffset = fs.Position;
                {
                    var idxBuf = new MemoryStream(version >= 4 ? 8 : traceCount * 32);
                    var idxBw  = new BinaryWriter(idxBuf);
                    if (version >= 4)
                    {
                        idxBw.Write(0u);                       // zero traces: the block is a stub
                    }
                    else
                    {
                        idxBw.Write((uint)traceCount);
                        WriteV3TraceIndex(idxBw, in spans, traceRefs.AsSpan(0, count));
                    }
                    // Compress from the stream's own backing array — ToArray() duplicated the
                    // whole index (LOH-sized on a busy segment) for nothing.
                    var raw        = idxBuf.GetBuffer().AsSpan(0, (int)idxBuf.Length);
                    var compressed = pickler.Pickle(raw, level);
                    bw.Write((uint)raw.Length);
                    bw.Write((uint)compressed.Length);
                    bw.Write(compressed);
                }

                WriteTail(bw, fs, traceIdxOffset, svcBlockMap, blooms);

                bw.Flush();
                // To the platter, not the page cache: the caller resets the WAL on our
                // success, so from that moment these bytes are the only copy.
                fs.Flush(flushToDisk: true);
            }

            // The frames are written: the buffer — up to 4 MiB, the engine's — goes back now rather
            // than after the sidecars, their fsyncs and the renames below (#144 review 3), so a merge
            // that starts in that window finds it in the slot instead of renting its own. The
            // finally's Return is then a no-op.
            pickler.Return();

            // ── Sidecars, at temp names (each fsyncs itself). Some legitimately write
            //    nothing — an empty stats/edge set produces no file at all.
            stats.WriteTo(statsFinal + ".tmp");
            ServiceGraphSidecar.WriteOrdered(trcPath, in spans, svcgraphFinal + ".tmp", spanSvc);
            TraceSummarySidecar.WriteOrdered(trcPath, in spans, tracesumFinal + ".tmp", scratch);

            // ── Publish: sidecars first, the .trc last — a visible .trc implies its
            //    sidecars are complete.
            if (MoveIntoPlaceIfWritten(statsFinal))    published.Add(statsFinal);
            if (MoveIntoPlaceIfWritten(svcgraphFinal)) published.Add(svcgraphFinal);
            if (MoveIntoPlaceIfWritten(tracesumFinal)) published.Add(tracesumFinal);
            File.Move(trcTmp, trcPath);
        }
        catch
        {
            // The .trc rename is last, so the segment itself was never published — but a
            // sidecar rename that succeeded before the failure left a file at its FINAL
            // name that nothing would ever collect (the sweep only walks .tmp). Roll those
            // back too, so a failed flush leaves the directory exactly as it found it.
            foreach (var f in published) TryDelete(f);
            TryDelete(trcTmp);
            TryDelete(statsFinal + ".tmp");
            TryDelete(svcgraphFinal + ".tmp");
            TryDelete(tracesumFinal + ".tmp");
            if (traceRefs is not null) new TraceIndexPairs(traceRefs, 0, 0, scratch).Release();
            throw;
        }
        finally
        {
            pickler.Return();
            stats.Dispose();
        }

        // After the publish, so a map only ever describes a segment that exists on disk. The
        // callee owns the array from here; without one, it goes back now.
        if (traceRefs is not null)
        {
            var pairs = new TraceIndexPairs(traceRefs, count, traceCount, scratch);
            if (onTraceIndex is not null) onTraceIndex(pairs);
            else                          pairs.Release();
        }

        var services = new string[svcBlockMap.Count];
        svcBlockMap.Keys.CopyTo(services, 0);

        return new SpanSegmentInfo
        {
            FilePath      = trcPath,
            MinStartNano  = minNano,
            MaxStartNano  = maxNano,
            SpanCount     = count,
            Services      = services,
            FormatVersion = version,
            // The file was published a moment ago, so its write time is now — and it has to be
            // carried like the reader carries it, or a segment that is flushed and then lost in
            // the same process has no ceiling for the region it hands to VanishedRegionLog and
            // the whole claim is clamped away.
            LastWriteNano = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L,
        };
    }

    /// <summary>
    /// Everything after the trace-index block — the service index, the bloom index and the footer —
    /// written the same way by a flush and by a merge.
    /// </summary>
    private static void WriteTail(BinaryWriter bw, FileStream fs, long traceIdxOffset,
                                  Dictionary<string, List<uint>> svcBlockMap, List<byte[]> blooms)
    {
        // ── Service index ──────────────────────────────────────────────
        long svcIdxOffset = fs.Position;
        bw.Write((uint)svcBlockMap.Count);
        foreach (var (svcName, blocks) in svcBlockMap)
        {
            var nameBytes = Encoding.UTF8.GetBytes(svcName);
            bw.Write((ushort)nameBytes.Length);
            bw.Write(nameBytes);
            bw.Write((uint)blocks.Count);
            foreach (var b in blocks) bw.Write(b);
        }

        // ── Bloom index ────────────────────────────────────────────────
        //
        // THE LEGACY SLOTS FIRST, EVERY ONE EMPTY, AND THEN THE REAL BLOOMS BEHIND A MARKER.
        // The bits below are hashed the canonical way (SpanBloom, #86), and a binary that
        // predates it would probe them with the old culture-formatted hash — a
        // false-negative source on exactly the values #86 is about, and builds before
        // 36c0c81 do not even check that the section ends at the footer. An empty slot is
        // "no bloom, never skip" to every reader that has ever existed, so an older binary
        // reads this segment in full: slower, and complete. This build sees the marker and
        // probes the canonical blooms, trusting a value probe only if the fold table that
        // built them (the fingerprint) is its own. Cost: four bytes a block, twelve per file.
        long bloomIdxOffset = fs.Position;
        bw.Write((uint)blooms.Count);
        for (int b = 0; b < blooms.Count; b++) bw.Write(0u);
        bw.Write(SpanBloom.CanonicalMarker);
        bw.Write(SpanBloomFold.Fingerprint);
        foreach (var b in blooms)
        {
            bw.Write((uint)b.Length);
            bw.Write(b);
        }

        // ── Footer (28 bytes) ──────────────────────────────────────────
        bw.Write((ulong)traceIdxOffset);
        bw.Write((ulong)svcIdxOffset);
        bw.Write((ulong)bloomIdxOffset);
        bw.Write(FooterMagic);
    }

    // ── Streaming merge ────────────────────────────────────────────────────────

    /// <summary>
    /// The bounds a streaming merge keeps its side state within — see <see cref="WriteMerged"/>.
    /// </summary>
    /// <param name="WindowNanos">How far apart in start time two spans may be and still be put
    /// together by the merge's sidecars (one trace's row, one cross-source edge).</param>
    /// <param name="MaxActiveTraces">Traces the <c>.tracesum</c> builder holds open at once.</param>
    /// <param name="MaxWindowSpans">Span ids the <c>.svcgraph</c> builder holds for pairing.</param>
    internal readonly record struct MergeLimits(long WindowNanos, int MaxActiveTraces, int MaxWindowSpans);

    /// <summary>What a streaming merge wrote, and what it took to write it.</summary>
    /// <param name="Info">The merged segment, published and weighed.</param>
    /// <param name="SummaryRows">Rows in its <c>.tracesum</c>.</param>
    /// <param name="CrossSourceCalls">Service-graph calls found between spans of different sources.</param>
    /// <param name="MaxOpenSources">The most sources the merge read at once — the size of its read side.</param>
    internal readonly record struct MergeResult(SpanSegmentInfo Info, uint SummaryRows, int CrossSourceCalls, int MaxOpenSources);

    /// <summary>
    /// MERGES SEGMENTS WITHOUT HOLDING THEM: a k-way merge of the sources by start time, written block
    /// by block, so what a merge holds is a block per source it is reading and a block being written —
    /// not the spans of every source, which is all <see cref="Write"/> can take and why a compaction
    /// pass could only ever be as large as the heap allowed.
    ///
    /// <para><b>THE SOURCES ARE OPENED LAZILY.</b> Each starts in the queue at its header's
    /// <c>MinStartNano</c> and is opened only when the merge reaches it; a source is closed the moment
    /// its last span is written. Flushes follow one another in time, so the read side is the handful of
    /// sources whose ranges overlap at any one instant, not the batch. A source whose first span sits
    /// below its header's minimum would break that order, and is refused.</para>
    ///
    /// <para><b>THE SAME FILE A FLUSH WOULD WRITE</b> for these spans, block for block: the same
    /// positional rows, bloom, service index, trace index (v3 in the file, the refs for the caller's
    /// <c>.tix</c> either way) and <c>.stats</c>, each derived from the spans as they pass. Two sidecars
    /// differ in how they are derived, because deriving them the flush's way means a map of the whole
    /// output: <c>.tracesum</c> rows are built over a bounded window (see
    /// <see cref="TraceSummarySidecar.MergeBuilder"/>) and <c>.svcgraph</c> is the sources' own edges
    /// plus the cross-source pairs a window finds (see <see cref="ServiceGraphSidecar.MergeEdges"/>).
    /// Ties in start time are broken by source order and then by file order, so the output is stable
    /// where <see cref="Write"/>'s sort is not.</para>
    ///
    /// <para><b>THE PUBLISH IS THE FLUSH'S.</b> Everything is built at temp names — the <c>.trc</c> at a
    /// merge temp (<c>.mrg.tmp</c>), which the engine sweeps and never resurrects, because the sources
    /// are still on disk until the caller retires them — fsynced, and renamed sidecars first, the
    /// <c>.trc</c> last. A failure anywhere leaves the directory as it was found.</para>
    /// </summary>
    /// <param name="sources">The segments to merge — v3 or later, with readable sidecars.</param>
    /// <param name="beforeSourceRead">Test seam: called as each source is opened.</param>
    /// <exception cref="MergeSourceException">A source could not be read; names it, wraps the cause.</exception>
    /// <exception cref="MergeSidecarException">A source's sidecar exists and will not read.</exception>
    public static MergeResult WriteMerged(string dataDir, IReadOnlyList<SpanSegmentInfo> sources, MergeLimits limits,
                                          Action<TraceIndexPairs>? onTraceIndex = null,
                                          ushort version = DefaultVersion,
                                          SpanWriteScratch? scratch = null,
                                          Action<SpanSegmentInfo>? beforeSourceRead = null)
    {
        int n = sources.Count;
        if (n == 0) throw new InvalidOperationException("Cannot merge an empty set of segments.");

        // A source's edges are summed as they are, so a sidecar that will not read stops the merge
        // here — before a byte is written — rather than costing that source's edges for good.
        var edges = new ServiceGraphSidecar.MergeEdges(limits.WindowNanos, limits.MaxWindowSpans);
        var seedServices = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long planned = 0;
        for (int i = 0; i < n; i++)
        {
            List<ServiceEdgeRecord> recorded;
            bool readable;
            try { readable = ServiceGraphSidecar.TryReadEdges(sources[i].FilePath, out recorded); }
            catch (Exception ex) { throw new MergeSourceException(sources[i].FilePath, ex); }   // a lock, a vanished file
            if (!readable) throw new MergeSidecarException(sources[i].FilePath, ".svcgraph");
            edges.AddRecorded(recorded);
            foreach (var svc in sources[i].Services) if (seen.Add(svc)) seedServices.Add(svc);
            planned += Math.Max(0, sources[i].SpanCount);
        }

        bool wantTraceIndex = version < 4 || onTraceIndex is not null;
        int  refsCapacity   = (int)Math.Clamp(planned, 1, int.MaxValue);
        TraceSpanRef[]? traceRefs = wantTraceIndex
            ? scratch?.RentPairs(refsCapacity) ?? ArrayPool<TraceSpanRef>.Shared.Rent(refsCapacity)
            : null;

        string nonce  = Guid.NewGuid().ToString("N").Substring(0, 8);
        string trcTmp = Path.Combine(dataDir, $"spans-merge-{nonce}.trc.mrg.tmp");
        string? statsFinal = null, svcgraphFinal = null, tracesumFinal = null;
        var published = new List<string>(3);

        var cursors = new SpanReader.BlockCursor?[n];
        var opened  = new bool[n];
        var queue   = new PriorityQueue<int, (long Start, int Source)>(n);
        for (int i = 0; i < n; i++) queue.Enqueue(i, (sources[i].MinStartNano, i));

        var svcBlockMap = new Dictionary<string, List<uint>>(StringComparer.Ordinal);
        var stats       = new StatsSidecar.Builder();             // counts the OUTPUT's blocks: nothing merges sidecars
        var blooms      = new List<byte[]>();
        var bloomHashes = new HashSet<ulong>();
        var blockBuf    = new ArrayBufferWriter<byte>(1024 * 1024);
        var block       = new List<SpanRecord>(BlockSize);
        var pickler     = new PooledLz4Pickler(scratch);          // one frame buffer for every block, see the flush

        int  count = 0, traceCount = 0, open = 0, maxOpen = 0;
        long minNano = 0, maxNano = long.MinValue, weight = 0;
        uint summaryRows = 0;
        string trcPath = string.Empty;

        using var summary = new TraceSummarySidecar.MergeBuilder(seedServices, limits.WindowNanos,
                                                                 limits.MaxActiveTraces, scratch);
        try
        {
            using (var fs = new FileStream(trcTmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            using (var bw = new BinaryWriter(fs))
            {
                // ── Header — count and range are patched in once the merge knows them ──
                bw.Write(Magic);
                bw.Write(version);
                bw.Write(0u);
                bw.Write(0L);
                bw.Write(0L);
                bw.Write(SortedByStartFlag);   // flags: the merge keeps every span in order, and checks it

                // ── The k-way merge ────────────────────────────────────────────
                while (queue.TryDequeue(out int i, out _))
                {
                    var src = sources[i];
                    if (!opened[i])
                    {
                        opened[i] = true;
                        var c = cursors[i] = OpenSource(src, beforeSourceRead);
                        maxOpen = Math.Max(maxOpen, ++open);
                        if (!AdvanceSource(c, src))
                        {
                            // A source that claims spans and yields none has a damaged footer; merging
                            // it away would delete whatever a repair could still recover.
                            if (src.SpanCount > 0)
                                throw new MergeSourceException(src.FilePath,
                                    new InvalidDataException($"{src.FilePath} claims {src.SpanCount} spans and reads back none"));
                            CloseSource(cursors, i, ref open);
                            continue;
                        }
                        if (c.Current.StartTimeUnixNano < src.MinStartNano)
                            throw new MergeSourceException(src.FilePath, SegmentOrderException.OutOfStartOrder(
                                $"{src.FilePath} holds a span at {c.Current.StartTimeUnixNano}, before the {src.MinStartNano} its header starts at"));
                        queue.Enqueue(i, (c.Current.StartTimeUnixNano, i));
                        continue;
                    }

                    var cur = cursors[i]!;
                    var s   = cur.Current;
                    if (s.StartTimeUnixNano < maxNano)
                        throw new InvalidDataException(
                            $"Merge order broken at {s.StartTimeUnixNano} after {maxNano} — nothing was published");
                    if (count == 0) minNano = s.StartTimeUnixNano;
                    maxNano = s.StartTimeUnixNano;

                    block.Add(s);
                    summary.Add(s);
                    edges.Add(s, i);
                    weight += TraceStorageEngine.ReadBackSpanBytes(s.AttributesBytes.Length);
                    count++;
                    if (block.Count == BlockSize) WriteMergedBlock(bw);

                    if (AdvanceSource(cur, src)) queue.Enqueue(i, (cur.Current.StartTimeUnixNano, i));
                    else                         CloseSource(cursors, i, ref open);
                }
                if (block.Count > 0) WriteMergedBlock(bw);
                if (count == 0) throw new InvalidOperationException("The segments to merge hold no spans.");

                // ── Trace index ────────────────────────────────────────────────
                if (traceRefs is not null)
                {
                    var refs = traceRefs.AsSpan(0, count);
                    refs.Sort(new ByTraceThenOffset());
                    traceCount = CountTraces(refs);
                }

                long traceIdxOffset = fs.Position;
                {
                    var idxBuf = new MemoryStream(version >= 4 ? 8 : traceCount * 24 + count * 4 + 8);
                    var idxBw  = new BinaryWriter(idxBuf);
                    if (version >= 4) idxBw.Write(0u);
                    else
                    {
                        idxBw.Write((uint)traceCount);
                        WriteV3TraceIndexFromRefs(idxBw, traceRefs.AsSpan(0, count), traceCount);
                    }
                    var raw        = idxBuf.GetBuffer().AsSpan(0, (int)idxBuf.Length);
                    var compressed = pickler.Pickle(raw, MergeLevel);
                    bw.Write((uint)raw.Length);
                    bw.Write((uint)compressed.Length);
                    bw.Write(compressed);
                }

                WriteTail(bw, fs, traceIdxOffset, svcBlockMap, blooms);

                // ── The header, now that the merge knows what it holds ─────────
                bw.Flush();
                fs.Seek(6, SeekOrigin.Begin);
                bw.Write((uint)count);
                bw.Write(minNano);
                bw.Write(maxNano);
                bw.Flush();
                fs.Flush(flushToDisk: true);
            }

            // The frames are written: the buffer goes back before the sidecars and the renames, as in
            // WriteOrdered (#144 review 3) — a flush starting now finds the engine's in the slot.
            pickler.Return();

            // ── Sidecars, at temp names beside the final one ───────────────────
            string baseName = $"spans-{minNano}-{maxNano}-{count}-{nonce}";
            trcPath       = Path.Combine(dataDir, baseName + ".trc");
            statsFinal    = Path.Combine(dataDir, baseName + ".stats");
            svcgraphFinal = Path.ChangeExtension(trcPath, ".svcgraph");
            tracesumFinal = Path.ChangeExtension(trcPath, ".tracesum");

            stats.WriteTo(statsFinal + ".tmp");
            edges.Write(svcgraphFinal + ".tmp");
            summary.Write(tracesumFinal + ".tmp");
            summaryRows = summary.Rows;

            // ── Publish: sidecars first, the .trc last ─────────────────────────
            if (MoveIntoPlaceIfWritten(statsFinal))    published.Add(statsFinal);
            if (MoveIntoPlaceIfWritten(svcgraphFinal)) published.Add(svcgraphFinal);
            if (MoveIntoPlaceIfWritten(tracesumFinal)) published.Add(tracesumFinal);
            File.Move(trcTmp, trcPath);
        }
        catch
        {
            foreach (var f in published) TryDelete(f);
            TryDelete(trcTmp);
            if (statsFinal    is not null) TryDelete(statsFinal + ".tmp");
            if (svcgraphFinal is not null) TryDelete(svcgraphFinal + ".tmp");
            if (tracesumFinal is not null) TryDelete(tracesumFinal + ".tmp");
            if (traceRefs is not null) new TraceIndexPairs(traceRefs, 0, 0, scratch).Release();
            throw;
        }
        finally
        {
            for (int i = 0; i < n; i++) cursors[i]?.Dispose();
            pickler.Return();
            stats.Dispose();
        }

        if (traceRefs is not null)
        {
            var pairs = new TraceIndexPairs(traceRefs, count, traceCount, scratch);
            if (onTraceIndex is not null) onTraceIndex(pairs);
            else                          pairs.Release();
        }

        var services = new string[svcBlockMap.Count];
        svcBlockMap.Keys.CopyTo(services, 0);
        var info = new SpanSegmentInfo
        {
            FilePath      = trcPath,
            MinStartNano  = minNano,
            MaxStartNano  = maxNano,
            SpanCount     = count,
            Services      = services,
            FormatVersion = version,
            LastWriteNano = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L,
        }.WithWeight(weight);
        return new MergeResult(info, summaryRows, edges.CrossSourceCalls, maxOpen);

        // One output block: the spans gathered since the last, at their global offsets.
        void WriteMergedBlock(BinaryWriter bw)
        {
            if (traceRefs is not null && count > traceRefs.Length)
                traceRefs = GrowRefs(traceRefs, count, scratch);
            int  first    = count - block.Count;
            uint blockIdx = (uint)(first / BlockSize);
            var  batch    = new OrderedSpans(block);
            WriteBlock(bw, in batch, 0, block.Count, first, blockBuf, blockIdx,
                       traceRefs, svcBlockMap, spanSvc: null, bloomHashes, stats, blooms, pickler, MergeLevel);
            block.Clear();
            _afterMergedBlockForTest?.Invoke(count);
        }
    }

    /// <summary>
    /// Test seam: called after each block a streaming merge writes, with the spans written so far —
    /// the one place a test can sample what the merge holds WHILE it runs. Process-wide, like
    /// <c>SpanReader._afterTraceBlockForTest</c>, and sound for the same reason (the storage suite
    /// does not run classes in parallel). Never assigned in production.
    /// </summary>
    internal static Action<int>? _afterMergedBlockForTest;

    /// <summary>
    /// A rental of at least <paramref name="needed"/> refs with every ref of <paramref name="refs"/>
    /// carried over; the old one goes back. Reached only when a source holds more spans than its
    /// header counts, since the first rental is the sources' total.
    /// </summary>
    private static TraceSpanRef[] GrowRefs(TraceSpanRef[] refs, int needed, SpanWriteScratch? scratch)
    {
        var next = ArrayPool<TraceSpanRef>.Shared.Rent(Math.Max(needed, refs.Length * 2));
        refs.AsSpan().CopyTo(next);
        if (scratch is not null) scratch.Return(refs);
        else                     ArrayPool<TraceSpanRef>.Shared.Return(refs);
        return next;
    }

    /// <summary>Opens a merge source, naming it in whatever its open throws.</summary>
    private static SpanReader.BlockCursor OpenSource(SpanSegmentInfo src, Action<SpanSegmentInfo>? beforeSourceRead)
    {
        try
        {
            beforeSourceRead?.Invoke(src);
            return new SpanReader.BlockCursor(src.FilePath);
        }
        catch (Exception ex) when (ex is not MergeSourceException)
        {
            throw new MergeSourceException(src.FilePath, ex);
        }
    }

    /// <summary>Advances a merge source, naming it in whatever its read throws.</summary>
    private static bool AdvanceSource(SpanReader.BlockCursor cursor, SpanSegmentInfo src)
    {
        try { return cursor.MoveNext(); }
        catch (Exception ex) { throw new MergeSourceException(src.FilePath, ex); }
    }

    private static void CloseSource(SpanReader.BlockCursor?[] cursors, int i, ref int open)
    {
        cursors[i]?.Dispose();
        cursors[i] = null;
        open--;
    }

    /// <summary>
    /// The v3 trace-index payload after its count, from the refs alone — for a merge, which no longer
    /// has the spans to walk. Each trace's run, in FIRST-SEEN order: the order of each run's first
    /// offset, which is the span order <see cref="WriteV3TraceIndex"/> walks, so the payload is the
    /// one that method would write for the same spans.
    /// </summary>
    private static void WriteV3TraceIndexFromRefs(BinaryWriter w, ReadOnlySpan<TraceSpanRef> sorted, int traceCount)
    {
        int[]  starts = ArrayPool<int>.Shared.Rent(Math.Max(1, traceCount));
        uint[] firsts = ArrayPool<uint>.Shared.Rent(Math.Max(1, traceCount));
        try
        {
            int k = 0;
            for (int i = 0; i < sorted.Length; i++)
            {
                if (i != 0 && sorted[i].TraceId.Equals(sorted[i - 1].TraceId)) continue;
                starts[k] = i;
                firsts[k] = sorted[i].Offset;          // ascending within the run: its first is its smallest
                k++;
            }
            Array.Sort(firsts, starts, 0, k);           // offsets are unique, so the order is total

            Span<byte> idBuf = stackalloc byte[16];
            for (int r = 0; r < k; r++)
            {
                int start = starts[r];
                var id    = sorted[start].TraceId;
                int end   = start + 1;
                while (end < sorted.Length && sorted[end].TraceId.Equals(id)) end++;

                id.WriteTo(idBuf);
                w.Write(idBuf);
                w.Write((uint)(end - start));
                for (int j = start; j < end; j++) w.Write(sorted[j].Offset);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(starts);
            ArrayPool<uint>.Shared.Return(firsts);
        }
    }
    private static bool MoveIntoPlaceIfWritten(string finalPath)
    {
        // The move itself says whether the file was written: File.Exists answered false for a .tmp it could
        // not look at as well as for one never written, and the sidecar then stayed unpublished, swept at
        // the next start (#138 item 7). Any failure of the move but "not there" is still the caller's.
        string tmp = finalPath + ".tmp";
        try { File.Move(tmp, finalPath); }
        catch (FileNotFoundException)      { return false; }
        catch (DirectoryNotFoundException) { return false; }
        return true;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* constructor sweep collects it */ }
    }

    // ── The trace index, from the sorted refs ──────────────────────────────────

    /// <summary>How many distinct traces: runs of one id in refs sorted by <see cref="ByTraceThenOffset"/>.</summary>
    private static int CountTraces(ReadOnlySpan<TraceSpanRef> sorted)
    {
        int traces = 0;
        for (int i = 0; i < sorted.Length; i++)
            if (i == 0 || !sorted[i].TraceId.Equals(sorted[i - 1].TraceId)) traces++;
        return traces;
    }

    /// <summary>
    /// The v3 trace-index payload after its count: per trace, the id, the span count and the
    /// offsets — IN FIRST-SEEN ORDER, the order the <c>Dictionary</c> it replaces enumerated in
    /// (insertion order: nothing was ever removed). The golden v3 <c>.trc</c> bytes pin that order
    /// (TraceFlushProbe). So the walk is the SPAN order again: at each span that is its trace's
    /// first — the run for its id, found by binary search in the id-sorted refs, starts at its own
    /// offset — the whole run is written. Offsets are ascending within a run, as the list appended
    /// them. No second array: one search per span, of a run that is already in memory.
    /// </summary>
    private static void WriteV3TraceIndex(BinaryWriter w, in OrderedSpans spans, ReadOnlySpan<TraceSpanRef> sorted)
    {
        Span<byte> idBuf = stackalloc byte[16];
        for (int i = 0; i < sorted.Length; i++)
        {
            var id    = spans[i].TraceId;
            int start = FirstOf(sorted, id);
            if (sorted[start].Offset != (uint)i) continue;       // not this trace's first span

            int end = start + 1;
            while (end < sorted.Length && sorted[end].TraceId.Equals(id)) end++;

            id.WriteTo(idBuf);
            w.Write(idBuf);
            w.Write((uint)(end - start));
            for (int k = start; k < end; k++) w.Write(sorted[k].Offset);
        }
    }

    /// <summary>The index of the first ref of <paramref name="id"/> in id-sorted refs that hold it.</summary>
    private static int FirstOf(ReadOnlySpan<TraceSpanRef> sorted, TraceId id)
    {
        int lo = 0, hi = sorted.Length - 1;
        while (lo < hi)
        {
            int mid = (int)(((uint)lo + (uint)hi) >> 1);
            if (sorted[mid].TraceId.CompareTo(id) < 0) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    // ── Block serialisation ────────────────────────────────────────────────────

    /// <param name="offset">Where in <paramref name="spans"/> this block's spans begin.</param>
    /// <param name="globalFirst">The segment-wide offset of this block's first span — the trace
    /// index's unit. Equal to <paramref name="offset"/> for a flush, which hands over the whole batch;
    /// a merge hands over one block at a time.</param>
    /// <param name="spanSvc">span → service for <c>.svcgraph</c>, or null when the caller derives its
    /// edges another way (the merge — see <see cref="ServiceGraphSidecar.MergeEdges"/>).</param>
    /// <param name="bw">The segment, positioned at the block: its two lengths and its frame are written here.</param>
    /// <param name="stats">The <c>.stats</c> sidecar: this block's totals, keyed by where the block starts in the file.</param>
    /// <param name="pickler">The frame buffer every block of the file shares — see <see cref="PooledLz4Pickler"/>.</param>
    private static void WriteBlock(
        BinaryWriter                             bw,
        in OrderedSpans                          spans,
        int                                      offset,
        int                                      count,
        int                                      globalFirst,
        ArrayBufferWriter<byte>                  bufWriter,
        uint                                     blockIdx,
        TraceSpanRef[]?                          traceRefs,
        Dictionary<string, List<uint>>           svcBlockMap,
        Dictionary<SpanId, string>?              spanSvc,
        HashSet<ulong>                           bloomHashes,
        StatsSidecar.Builder                     stats,
        List<byte[]>                             blooms,
        PooledLz4Pickler                         pickler,
        LZ4Level                                 level)
    {
        // The FileStream's position counts what it still buffers, so this is where the block's
        // length pair will land — the offset a window's cut block is read back from.
        stats.BeginBlock(bw.BaseStream.Position);

        // Caller-owned buffer, reused across blocks: reset the index without
        // clearing the backing array (Clear() would memset the full capacity).
        bufWriter.ResetWrittenCount();
        var writer = new MessagePackWriter(bufWriter);
        writer.WriteArrayHeader(count);

        Span<byte> idBuf = stackalloc byte[16];
        long prevTs = 0;
        // Caller-owned and CLEARED, not reallocated: a fresh HashSet per block threw away its
        // whole bucket array every 4096 spans, and the set for an eight-attribute block holds
        // ~8 000 hashes. Clear() keeps the capacity, so after the first block the set is free.
        // The bloom it feeds is an OR of bit positions, so neither the set's iteration order nor
        // its internal layout can reach the bytes — only its contents and its Count can, and both
        // are exactly what a fresh set would have held.
        bloomHashes.Clear();

        for (int i = 0; i < count; i++)
        {
            var s = spans[offset + i];
            uint globalOffset = (uint)(globalFirst + i);

            // ── TraceId index ────────────────────────────────────────────────
            if (traceRefs is not null) traceRefs[globalOffset] = new TraceSpanRef(s.TraceId, globalOffset);   // sorted after the blocks

            // ── Service block map ────────────────────────────────────────────
            if (!svcBlockMap.TryGetValue(s.ServiceName, out var blocks))
            {
                blocks = new List<uint>(4);
                svcBlockMap[s.ServiceName] = blocks;
            }
            // Ascending and distinct by construction — see the map's declaration.
            if (blocks.Count == 0 || blocks[^1] != blockIdx) blocks.Add(blockIdx);

            // ── span → service, for .svcgraph ────────────────────────────────
            if (spanSvc is not null) spanSvc[s.SpanId] = s.ServiceName;

            // ── Per-service stats, this block's ──────────────────────────────
            stats.Add(s.ServiceName, s.StartTimeUnixNano, s.DurationNanos, s.Status);

            // ── Positional span array ────────────────────────────────────────
            writer.WriteArrayHeader(11);

            s.TraceId.WriteTo(idBuf);
            writer.Write((ReadOnlySpan<byte>)idBuf);

            BinaryPrimitives.WriteUInt64BigEndian(idBuf, s.SpanId.RawValue);
            writer.Write((ReadOnlySpan<byte>)idBuf[..8]);

            if (s.ParentSpanId.IsEmpty)
            {
                writer.WriteNil(); // root span — no parent
            }
            else
            {
                BinaryPrimitives.WriteUInt64BigEndian(idBuf, s.ParentSpanId.RawValue);
                writer.Write((ReadOnlySpan<byte>)idBuf[..8]);
            }

            // First span of the block: absolute nanos; the rest: delta.
            writer.Write(i == 0 ? s.StartTimeUnixNano : s.StartTimeUnixNano - prevTs);
            prevTs = s.StartTimeUnixNano;

            writer.Write(s.DurationNanos);
            writer.Write(s.Name);
            writer.Write(s.ServiceName);
            writer.Write((byte)s.Kind);
            writer.Write((byte)s.Status);
            writer.Write(s.HttpStatusCode);

            // THE BYTES THE MAPPER PRODUCED, COPIED THROUGH. The span arrived as one msgpack map
            // and leaves as the same one: no decode on the way in, no type-switched re-encode on
            // the way out. The one pass that remains is the bloom's, and it doubles as the
            // validation — SpanBloom.TryAddBlob returns false unless the blob is exactly one
            // well-formed map with nothing after it, because a verbatim copy of anything else
            // would corrupt the span array around it. A blob that fails that test falls back to
            // the dictionary path below, which is also where a record built from a dictionary
            // (no blob at all — every test fixture, and SpanReader's legacy v2 path) goes.
            //
            // THE BLOOM IS FED FROM THE BYTES (TS#12): keys hashed as stored, string values folded
            // straight off their UTF-8, numbers formatted into the stack — no key string, no box,
            // no number text per attribute. That became possible once the hash stopped being
            // `value.ToString()` in the process culture (#86); see SpanBloom.
            var attrBlob = s.AttributesBytes;
            if (!attrBlob.IsEmpty && SpanBloom.TryAddBlob(bloomHashes, attrBlob))
            {
                writer.WriteRaw(attrBlob.Span);
            }
            else if (s.Attributes is { Count: > 0 } attrs)
            {
                WriteAttributes(ref writer, attrs);
                foreach (var (k, v) in attrs)
                    SpanBloom.AddAttr(bloomHashes, k, v);
            }
            else
            {
                writer.WriteNil();
            }
        }

        blooms.Add(SpanBloom.Build(bloomHashes));

        writer.Flush();
        // Pickled straight from the written span into the file's one frame buffer, at the level the
        // caller writes at (FlushLevel for a flush, MergeLevel for a merge — see both). The frame used
        // to come back from LZ4Pickler.Pickle in a fresh array per block — 140 KB to half a megabyte,
        // on the LOH, three to fourteen times a flush; the same bytes without the array, see
        // PooledLz4Pickler. Written out here, before the next block overwrites it.
        var raw        = bufWriter.WrittenSpan;
        var compressed = pickler.Pickle(raw, level);
        bw.Write((uint)raw.Length);
        bw.Write((uint)compressed.Length);
        bw.Write(compressed);
        stats.EndBlock();
    }

    /// <summary>Inline typed attribute map — no nested serializer, no per-span buffers.</summary>
    internal static void WriteAttributes(ref MessagePackWriter w, IReadOnlyDictionary<string, object?> attrs)
    {
        w.WriteMapHeader(attrs.Count);
        foreach (var (k, v) in attrs)
        {
            w.Write(k);
            switch (v)
            {
                case null:       w.WriteNil();               break;
                case string str: w.Write(str);               break;
                case bool b:     w.Write(b);                 break;
                case long l:     w.Write(l);                 break;
                case int n:      w.Write((long)n);           break;
                case short sh:   w.Write((long)sh);          break;
                case byte by:    w.Write((long)by);          break;
                case double d:   w.Write(d);                 break;
                case float f:    w.Write((double)f);         break;
                default:         w.Write(SpanAttributeBlob.InvariantText(v)); break;   // invariant, F2
            }
        }
    }
}

/// <summary>
/// A streaming merge could not read one of its sources. <see cref="FilePath"/> names it; the inner
/// exception is what the read threw, so a caller can still tell a damaged file
/// (<c>FileBounds.DescribesContent</c>) from a machine that ran out of memory or a locked file.
/// </summary>
internal sealed class MergeSourceException(string filePath, Exception inner)
    : Exception($"Merge source {filePath} could not be read: {inner.Message}", inner)
{
    public string FilePath { get; } = filePath;
}

/// <summary>
/// A streaming merge refused a source whose <paramref name="sidecar"/> exists and will not read: its
/// contents would be summed into the output, and the source deleted after it. Thrown before anything
/// is written; the source belongs to the merge that rebuilds sidecars from spans.
/// </summary>
internal sealed class MergeSidecarException(string filePath, string sidecar)
    : Exception($"The {sidecar} sidecar of {filePath} will not read")
{
    public string FilePath { get; } = filePath;
}

/// <summary>
/// A SPAN BATCH IN FLUSH ORDER, WITHOUT A COPY OF IT — the caller's list plus the permutation
/// <see cref="SpanWriter.Write"/> sorted, read through one indexer.
///
/// <para>It exists because the flush order is needed by four consumers — the block writer, the
/// service index, <c>.svcgraph</c> and <c>.tracesum</c> — and the obvious way to give it to them
/// was a sorted copy of the batch: 50 000 references, 400 KB of LOH per flush, thrown away at the
/// end of it. Worse, the list a flush is handed is still live: <c>TraceStorageEngine</c> keeps it
/// in <c>_flushingSpans</c> and serves trace lookups, the trace list and every aggregate from it
/// for the whole of the write, so it cannot be reordered in place either.</para>
///
/// <para>A <c>readonly struct</c> passed by <c>in</c>: no allocation at all, and no defensive copy
/// at the call sites, which matters because the indexer is on the per-span path of every one of
/// those four consumers.</para>
///
/// <para>A null <see cref="_order"/> is the IDENTITY permutation, which is what the sidecars'
/// public entry points hand themselves when a caller (every test fixture, and anything outside
/// this writer) gives them a plain list that is already in the order it wants.</para>
/// </summary>
internal readonly struct OrderedSpans
{
    private readonly IList<SpanRecord> _spans;
    private readonly int[]?            _order;

    /// <summary>The batch as it stands, in its own order.</summary>
    public OrderedSpans(IList<SpanRecord> spans)
    {
        _spans = spans;
        _order = null;
        Count  = spans.Count;
    }

    /// <param name="order">
    /// A permutation of <c>[0, count)</c>. May be longer than <paramref name="count"/> — it is
    /// rented — so the count is carried separately rather than read off the array.
    /// </param>
    public OrderedSpans(IList<SpanRecord> spans, int[] order, int count)
    {
        _spans = spans;
        _order = order;
        Count  = count;
    }

    public int Count { get; }

    public SpanRecord this[int i] => _spans[_order is null ? i : _order[i]];
}
