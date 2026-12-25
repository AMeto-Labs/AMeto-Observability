using Ameto.Core;
using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using K4os.Compression.LZ4;
using MessagePack;

namespace Ameto.Tracing.Storage;

/// <summary>
/// Reads span records from <c>.trc</c> files written by <see cref="SpanWriter"/> —
/// both the current v3 format (positional arrays, block-local delta timestamps,
/// inline attributes) and the legacy v2 format (string-keyed maps, absolute
/// timestamps, nested attribute blobs).
/// </summary>
internal static partial class SpanReader
{
    private const uint Magic       = 0x52_44_54_43; // "RDTC"

    /// <summary>Highest .trc format this build can read. Anything above it is the future, not damage.</summary>
    internal const ushort MaxKnownVersion = 4;
    private const uint FooterMagic = 0x52_44_54_46; // "RDTF"

    /// <summary>
    /// Anti-corruption bound on ONE block's compressed and decompressed size. Its only job is
    /// to stop a garbage length prefix from being handed straight to <c>ArrayPool.Rent</c> —
    /// which is its own way to run a server out of memory — so it is set where nothing real
    /// can reach it, not where a typical block sits.
    ///
    /// <para>Deliberately NOT <see cref="ReadAll"/>'s 10 MB. A block is
    /// <see cref="V3BlockSpans"/> = 4096 spans and nothing truncates attribute values on
    /// ingest, so a service that puts a 4 KB SQL statement on every span writes blocks past
    /// 10 MB legitimately. At 64 MB the bound is 16 KB per span — corruption, not data.</para>
    ///
    /// <para>WHAT THE TWO BOUNDS TOGETHER MEAN, said plainly, because "compaction already
    /// refuses those files" is not a justification — it is the problem. <see cref="ReadAll"/>
    /// refuses a &gt;10 MB block by THROWING <see cref="InvalidDataException"/> mid-merge, and
    /// its only caller is <c>TraceStorageEngine.CompactOnePass</c>, which logs the failure and
    /// leaves the file alone. So a segment with one fat block is a segment every compaction pass
    /// keeps failing on, for ever: it never merges, never migrates, and never shrinks. Search
    /// deliberately keeps it QUERYABLE anyway — a file that will not merge is a bad day, a file
    /// that cannot be read is a data-loss report — but the two bounds are not a designed pair,
    /// they are a known asymmetry. <c>SpanSearchFatBlockTests</c> pins both halves so neither can
    /// drift without the other being noticed.</para>
    /// </summary>
    /// <summary>What COMPACTION will buffer for one block — tighter than a search, because a merge
    /// rewrites the whole file rather than streaming past it.</summary>
    private const int MergeBlockBytes = 10_000_000;

    private const int MaxBlockBytes = 64 * 1024 * 1024;

    /// <summary>
    /// Spans per block, as <c>SpanWriter.BlockSize</c> writes them: every block but the last
    /// holds exactly this many. <see cref="ReadTraceAsync"/> uses it to turn a global span
    /// offset into (block, index) arithmetic — and CHECKS the result rather than trusting it,
    /// so a file written to any other geometry still resolves, just more slowly.
    /// </summary>
    private const int V3BlockSpans = 4096;

    /// <summary>
    /// Ceiling on a LIST CAPACITY taken from a count the file supplied, where the exact bound is
    /// known but large — <see cref="ReadAll"/>'s <c>Math.Min(spanCount, 100_000)</c>, applied to
    /// the two other places a count reaches a constructor. It bounds only the PRE-ALLOCATION: the
    /// list still grows if the file honestly holds more, so an honest file is read out in full and
    /// pays one or two doublings for it.
    /// </summary>
    private const int MaxListPrealloc = 100_000;

    /// <summary>
    /// How far past a segment file's own last-write time its header is allowed to claim its
    /// newest span sits before <see cref="ReadSegmentInfo"/> stops believing it. Generous on
    /// purpose: producers backdate and clocks skew, and the only thing this has to catch is a
    /// value no clock produced at all.
    /// </summary>

    /// <summary>
    /// Test seam: called once per block <see cref="ReadTraceAsync"/> actually DECODES, with that
    /// block still being decoded — inside the method that decodes it, before its frame is gone.
    /// A trace read holds no
    /// reference the caller can
    /// suspend on — the walk runs to completion before the first span is yielded — so this is the
    /// only place a test can sample the live set WHILE the walk is in it, which is the whole
    /// difference between a reader that costs a block and one that costs a segment. Never
    /// assigned in production; null-checked on a path that already does file I/O.
    ///
    /// <para>Process-wide, and its one consumer samples <c>GC.GetTotalMemory</c> — so it is only
    /// sound because <c>Ameto.Storage.Tests</c> disables class parallelisation (see that project's
    /// AssemblyInfo, which does it for exactly this hazard). A second suite sampling the heap
    /// beside it would be reading someone else's allocations.</para>
    /// </summary>
    internal static Action? _afterTraceBlockForTest;

    // ── Segment info ───────────────────────────────────────────────────────────

    public static SpanSegmentInfo ReadSegmentInfo(string filePath)
    {
        using var fs = OpenRead(filePath);
        using var br = new BinaryReader(fs);

        uint magic = br.ReadUInt32();
        if (magic != Magic) throw new InvalidDataException($"Invalid .trc magic in {filePath}");

        ushort version = br.ReadUInt16();
        // The FUTURE is not damage, and it is decided HERE, by the read that met it (#119 review N1):
        // a version above the newest this build reads gets its own exception, so the cold scan keeps
        // the file without opening it a second time to ask — a second open answered "not newer"
        // whenever it merely failed, and the damage path then deleted the newer segment.
        if (version > MaxKnownVersion) throw new NewerSpanFormatException(filePath, version);
        if (version < 2) throw new InvalidDataException($"Unsupported .trc version {version} in {filePath}");
        uint spanCount = br.ReadUInt32();
        long minNano   = br.ReadInt64();
        long maxNano   = br.ReadInt64();

        var (_, svcIdxOffset, _) = ReadFooter(fs, br, version);
        var services = ReadServicesFromIndex(fs, br, svcIdxOffset);

        // THE RANGE IS READ RAW, AND THAT IS A DECISION.
        //
        // An earlier version of this branch "repaired" a header whose range looked impossible,
        // clamping Max down to the file's own mtime plus a day of clock slack. It hid readable
        // data. These two fields decide which segments a walk OPENS, so a value invented at load
        // time can only ever close a door the spans are behind — and the walk skips on
        // `seg.MaxStartNano < fromNano` with no fault, no floor and no region, which is a clean,
        // complete, EMPTY answer over a file that reads perfectly. Measured both ways: 20 spans
        // written an hour ago with their mtime set five days back (rsync -at, tar -xp, cp -p, a
        // restored snapshot) returned 0 rows for every range under a week; 20 spans from a
        // producer clocked 25 h ahead returned 20 rows before a restart and 0 after it.
        //
        // A torn header is still a real hazard — it is what makes a file immortal against
        // retention, and what handed `long.MaxValue` to the vanished-region memory and poisoned
        // every window on the install. That hazard is bounded where the damage is done:
        // `VanishedRegionLog.Record` clamps what it accepts. Bounding it HERE, where the value
        // decides what gets read, trades a loud fault for a silent gap.
        return new SpanSegmentInfo
        {
            FilePath       = filePath,
            MinStartNano   = minNano,
            MaxStartNano   = maxNano,
            SpanCount      = (int)spanCount,
            Services       = services,
            FormatVersion  = version,
            // Captured HERE because this is the last moment it exists: once a segment vanishes,
            // its file and its write time are gone together. Read by HeaderRangeSuspect below to
            // tell a header claiming a time later than its own file from an honest one.
            //
            // NOT a ceiling for VanishedRegionLog any more — that took the mtime for three
            // versions and every one of them clamped a recorded region off real loss in some
            // ordinary case. Record bounds by the clock alone now, and the reasoning is in its
            // body rather than here.
            LastWriteNano  = LastWriteNanos(filePath),
            // OBSERVED, never acted on. The range is believed as written because it decides what
            // gets opened; this only lets the engine name the file for an operator.
            //
            // THE THIRD TEST IS THE ONE THAT MATTERS. Negative and inverted were the easy two, and
            // between them they miss the only tear this whole change is about: a maxNano torn to
            // long.MaxValue is neither. Measured before it was added — a segment written an hour
            // ago with the eight bytes at offset 18 overwritten came back
            // max=9223372036854775807 against a write time of 1788324033349000000, a claim 86 054
            // days later than the file itself, and the flag was FALSE. The warning that exists to
            // name the volume never fired for the fault that motivated it.
            //
            // A file is written after the spans in it arrived, so its own last-write time is an
            // upper bound on what it can honestly claim. Compared with slack, because a producer
            // whose clock runs ahead is ordinary and is not what this is looking for.
            HeaderRangeSuspect = minNano < 0
                              || maxNano < minNano
                              || maxNano > LastWriteNanos(filePath) + SuspectFutureSlackNanos,
        };
    }

    /// <summary>
    /// The declared time range of a segment whose FULL read has already failed — the last thing
    /// worth asking a file that is about to be destroyed.
    ///
    /// <para>WHY IT IS NOT <see cref="ReadSegmentInfo"/>. That method answers "can this segment be
    /// served?", and everything it reads after the header — the footer magic, the service index —
    /// is part of that answer. This one answers a different and much smaller question: "what band
    /// of time am I about to delete?", and the only bytes that bear on it are the two fields at
    /// offsets 10 and 18. A v1 file fails <c>ReadSegmentInfo</c> at the VERSION CHECK, four bytes
    /// before it would have read them, which is exactly the case that mattered — the caller was
    /// deleting v1 segments with no idea what they held.</para>
    ///
    /// <para>Version is deliberately not checked. The 27-byte header has had this layout in every
    /// version this engine has ever written (v1 differed in the footer), so the range is readable
    /// from a file whose version this build refuses to serve — which is the point. The magic IS
    /// checked: without it there is no reason to believe offset 10 is a timestamp at all, and a
    /// range invented from arbitrary bytes is worse than admitting ignorance.</para>
    /// </summary>
    /// <returns>
    /// False when the file cannot be read, is too short, or is not a <c>.trc</c> at all — the
    /// caller must then treat the loss as unquantifiable, NOT as nothing.
    /// </returns>
    public static bool TryReadHeaderRange(string filePath, out long minNano, out long maxNano) =>
        TryReadHeaderRange(filePath, out minNano, out maxNano, out _);

    /// <summary>
    /// The same, with the header's version, which <see cref="TryReadHeaderRange(string, out long, out long)"/>
    /// deliberately ignores. A caller that will KEEP the file and narrow a claim with the range wants it:
    /// offsets 10 and 18 are a timestamp only in a layout this build knows, and a newer one may have moved
    /// them (<c>UnreadableRegionLog.TryClaimedRange</c>).
    /// </summary>
    public static bool TryReadHeaderRange(string filePath, out long minNano, out long maxNano, out ushort version)
    {
        minNano = maxNano = 0;
        version = 0;
        try
        {
            using var fs = OpenRead(filePath);
            Span<byte> head = stackalloc byte[26];   // magic..maxNano; flags is not needed
            fs.ReadExactly(head);

            if (BinaryPrimitives.ReadUInt32LittleEndian(head) != Magic) return false;

            version = BinaryPrimitives.ReadUInt16LittleEndian(head[4..]);
            minNano = BinaryPrimitives.ReadInt64LittleEndian(head[10..]);
            maxNano = BinaryPrimitives.ReadInt64LittleEndian(head[18..]);
            return true;
        }
        catch
        {
            // Every reason this can fail — gone, locked, truncated, not a segment — means the same
            // thing to the caller, and it is the caller that decides what to do about it.
            return false;
        }
    }

    /// <summary>
    /// How far past a file's own write time a header may claim before it is called suspect. A day
    /// absorbs an exporter clocked ahead and a host that drifted; it is nowhere near the 86 054
    /// days a torn field produces.
    /// </summary>
    private const long SuspectFutureSlackNanos = 24L * 3600 * 1_000_000_000;

    /// <summary>
    /// The file's last-write time in Unix nanoseconds, never later than now, falling back to now
    /// when it cannot be read. A segment is written after the spans in it arrived, so this is a
    /// real upper bound on what it could have held — used ONLY as the ceiling for the
    /// vanished-region record, never to correct the header range a walk decides on.
    /// </summary>
    private static long LastWriteNanos(string filePath)
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long ms    = nowMs;
        try
        {
            long writeMs = new DateTimeOffset(File.GetLastWriteTimeUtc(filePath)).ToUnixTimeMilliseconds();
            if (writeMs < ms) ms = writeMs;
        }
        catch { /* best effort — now is already a sound ceiling */ }

        // Unix ms → nanos overflows Int64 past the year 2262; an absurd mtime lands here rather
        // than wrapping into a ceiling that would admit anything.
        if (ms < 0 || ms > long.MaxValue / 1_000_000L) ms = nowMs;
        return ms * 1_000_000L;
    }

    // ── Trace lookup ───────────────────────────────────────────────────────────

    /// <summary>
    /// The spans of ONE trace, in file order (which is start-time order — the writer sorts).
    ///
    /// <para>COSTS THE TRACE, NOT THE FILE. This used to open with
    /// <c>ReadSpansFromFile(filePath)</c> — every span of the segment materialised into a
    /// <c>List</c> — purely so the trace index's GLOBAL SPAN OFFSETS could be used as list
    /// indices. Measured on the fixture in <c>SpanTraceReadBoundTests</c>: opening a ONE-SPAN
    /// trace out of a 50 000-span segment allocated the whole segment, and a compacted segment
    /// (<c>MaxSpansPerPass</c> = 200 000) is four times that — so the trace-detail page and the
    /// flamegraph carried exactly the OOM the span search had just had removed. The stream
    /// returned the row and opening the row killed the box.</para>
    ///
    /// <para>WHY IT IS NOT A PLAIN SEEK. The offsets are indices into the file's span sequence,
    /// not byte positions, and a v3 block's timestamps are a DELTA CHAIN off the block's first
    /// span — so the spans before the wanted one inside its block still have to be walked. They
    /// are walked, not BUILT: <see cref="SkipSpanV3"/> reads the Δ that keeps the chain honest
    /// and steps over everything else, so a skipped span costs no strings, no dictionary and no
    /// record. Blocks are independent (the chain restarts), so blocks holding none of the wanted
    /// offsets are seeked past without an LZ4 touch at all.</para>
    ///
    /// <para>THE PEAK OF ONE CALL is one block plus the trace, and a block is
    /// <see cref="V3BlockSpans"/> spans.</para>
    ///
    /// <para>THE PEAK OF ONE LOOKUP IS NOT, and the factor has to be named or the sentence above
    /// is read as a bound on the request. A trace id carries no time bounds, so
    /// <c>TraceStorageEngine.GetTraceAsync</c> must consult EVERY cold segment and fans this
    /// method out across a <c>SemaphoreSlim(Clamp(ProcessorCount / 2, 2, 8))</c> — up to EIGHT of
    /// these walks decoding a block each at the same instant. So the honest figure is up to eight
    /// blocks plus the trace: still O(1) in segment size, still bounded by a constant this file
    /// controls, and still the difference between that and eight copies of the whole-file read
    /// this replaced (measured at 164.97 MB per call on a 100 000-span segment).</para>
    /// </summary>
    public static IAsyncEnumerable<SpanRecord> ReadTraceAsync(
        string filePath, TraceId traceId, CancellationToken ct)
        => ReadTraceCoreAsync(filePath, traceId, knownOffsets: null, int.MaxValue, null, ct);

    /// <summary>
    /// The same walk under a limit: the first <paramref name="maxSpans"/> of the trace's spans in this file — the
    /// earliest, in a file written in start order — and <see cref="TraceReadGaps.Limit"/> in
    /// <paramref name="report"/> when it holds more. The positions past the limit are dropped before a span is
    /// built. <paramref name="offsets"/> as for <see cref="ReadTraceAtAsync"/>; null — found in the file.
    /// </summary>
    public static IAsyncEnumerable<SpanRecord> ReadTraceAsync(
        string filePath, TraceId traceId, List<uint>? offsets, int maxSpans, TraceReadReport report, CancellationToken ct)
        => ReadTraceCoreAsync(filePath, traceId, offsets, maxSpans, report, ct);

    /// <summary>
    /// The same walk, told where to look instead of finding out.
    ///
    /// <para>The offsets come from the trace-id index, which is the entire point of having one:
    /// <see cref="ReadTraceOffsets"/> reads and inflates the segment's WHOLE trace index — 38% of
    /// the file — to answer one question, and this skips it. What it does not skip is the
    /// verification. The index keys on the first eight bytes of the trace id, so a hit can be a
    /// collision; the walk below still builds each span and checks its FULL id, and a mismatch
    /// makes the geometry pass return null exactly as a bad block-size assumption does. A wrong
    /// hint therefore costs a read and yields nothing — it can never yield another trace's
    /// spans.</para>
    /// </summary>
    public static IAsyncEnumerable<SpanRecord> ReadTraceAtAsync(
        string filePath, TraceId traceId, List<uint> offsets, CancellationToken ct)
        => ReadTraceCoreAsync(filePath, traceId, offsets, int.MaxValue, null, ct);

    private static async IAsyncEnumerable<SpanRecord> ReadTraceCoreAsync(
        string     filePath,
        TraceId    traceId,
        List<uint>? knownOffsets,
        int        maxSpans,
        TraceReadReport? report,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var offsets = knownOffsets ?? ReadTraceOffsets(filePath, traceId);
        if (offsets.Count == 0) yield break;

        // Ascending, which is also file order: the writer appends each offset as it writes the
        // span. Sorted anyway — the walk consumes them in one pass and an index written in any
        // other order would silently lose spans rather than merely cost a seek.
        offsets.Sort();

        // DEDUPLICATED, AND NOT ONLY OUT OF TIDINESS. The walk below advances its cursor only on
        // an exact match against a position it has not passed, so a repeated offset freezes it:
        // the duplicate never matches again, every later offset is behind the cursor, and the
        // walk returns a PREFIX of the trace as though it were the whole thing. The geometry pass
        // then fails its own completeness check, falls back to the exact walk, and reproduces the
        // same short answer — decoding the segment twice to get it wrong.
        //
        // Duplicates are not hypothetical since the offsets started coming from outside: index
        // compaction deliberately keeps the merged run and its inputs open at the same time, and
        // AddRaw copies entries verbatim, so one lookup returns two hits with the SAME segment id
        // and byte-identical offsets. The engine concatenates them.
        int uniq = 0;
        for (int i = 0; i < offsets.Count; i++)
            if (i == 0 || offsets[i] != offsets[i - 1]) offsets[uniq++] = offsets[i];
        if (uniq < offsets.Count) offsets.RemoveRange(uniq, offsets.Count - uniq);

        // The geometry pass first — it skips whole blocks. It returns null the moment anything
        // disagrees with SpanWriter's fixed block size (a span at the computed position carrying
        // the wrong trace id, or an offset it could not place), and then the exact walk, which
        // counts every block's spans instead of assuming them, is authoritative.
        var spans = WalkTraceOffsets(filePath, traceId, offsets, maxSpans, report, useBlockGeometry: true, ct)
                 ?? WalkTraceOffsets(filePath, traceId, offsets, maxSpans, report, useBlockGeometry: false, ct)
                 ?? [];

        foreach (var s in spans)
        {
            ct.ThrowIfCancellationRequested();
            yield return s;
        }
    }

    /// <summary>
    /// Materialises the spans at <paramref name="offsets"/> and nothing else.
    ///
    /// <para>Two modes over one walk. With <paramref name="useBlockGeometry"/> the block a global
    /// offset lives in is <c>offset / V3BlockSpans</c>, so blocks with nothing wanted in them are
    /// seeked past unread — and every span it does build is checked against
    /// <paramref name="traceId"/>, so the assumption cannot silently return another trace's
    /// spans. Without it, each block's span count is read from its own array header and carried
    /// forward, which needs the block decompressed but still decodes no span the trace does not
    /// own. v2 files always take the second mode: nothing fixes their block size.</para>
    ///
    /// <para><paramref name="maxSpans"/> counts spans of the trace, not offsets: the index names a key — half of the
    /// id — and in a store of 64-bit ids the first thousand offsets of it are of a thousand other traces. The walk ends
    /// at the first span past the limit, and says so in <paramref name="report"/>.</para>
    /// </summary>
    /// <returns>
    /// The spans found, or NULL in geometry mode when the geometry was disproved — which is the
    /// caller's signal to redo the walk exactly. Never null when
    /// <paramref name="useBlockGeometry"/> is false.
    /// </returns>
    private static List<SpanRecord>? WalkTraceOffsets(
        string filePath, TraceId traceId, List<uint> offsets, int maxSpans, TraceReadReport? report, bool useBlockGeometry,
        CancellationToken ct)
    {
        using var fs = OpenRead(filePath);
        using var br = new BinaryReader(fs);

        br.ReadUInt32();                 // magic
        ushort version = br.ReadUInt16();
        br.ReadUInt32();                 // spanCount — deliberately unused: nothing is sized by it
        br.ReadInt64();                  // minNano
        br.ReadInt64();                  // maxNano
        br.ReadByte();                   // flags

        // v2 blocks carry no promise about their size, so the geometry pass has nothing to stand
        // on. Refusing it here rather than discovering it span by span keeps the fallback free.
        if (useBlockGeometry && version < 3) return null;

        var (traceIdxOffset, _, _) = ReadFooter(fs, br, version);
        fs.Seek(27, SeekOrigin.Begin);   // reset to after header

        // Capacity, not a limit: the list still grows past MaxListPrealloc if the trace really is
        // that big. `offsets` is now bounded by the index block it came from (MaxBlockBytes / 4 =
        // 16 777 216 entries, so 134 MB of empty references), which is a bound but not a small
        // one — and a trace with more spans than ReadAll's own 100 000 in ONE segment is not a
        // trace, it is a count that has been believed too far.
        var  result     = new List<SpanRecord>(Math.Min(offsets.Count, MaxListPrealloc));
        int  want       = 0;             // next index into `offsets`
        long blockFirst = 0;             // global offset of this block's first span
        uint blockIdx   = 0;

        while (fs.Position < traceIdxOffset && want < offsets.Count)
        {
            ct.ThrowIfCancellationRequested();

            uint uncompSize = br.ReadUInt32();
            uint compSize   = br.ReadUInt32();

            // BEFORE THE FORK, NOT AFTER IT, and that placement is the whole guard. compSize is the
            // stride of BOTH exits from this header: the read below rents it, and the skip below
            // SEEKS it. Checked only on the read path, a torn compSize in a block the geometry pass
            // steps over lands the position past the end of the file or in the middle of a
            // neighbour — the `fs.Position < traceIdxOffset` test then ends the walk early and the
            // caller gets a SHORT ANSWER reported as a whole one, which is the silent-loss shape
            // this file has been closing all along, arrived at through the one door that skips.
            // One check above the fork also cannot be walked around by a branch added later.
            //
            // AGAINST THE FILE, NOT AGAINST A CONSTANT. MaxBlockBytes stopped a garbage prefix from
            // asking for gigabytes; it did nothing about a 3.5 KB file asking for 64 MB, which one
            // flipped byte inside a real compSize produces. This shape sits on the trace lookup, the
            // detail view and the SSE list, and GetTraceAsync fans it eight ways — half a gigabyte
            // from one click on the 512 MB box this branch exists to keep alive. The bytes actually
            // left in the file are the bound the file cannot forge.
            FileBounds.RequireLengthFits(compSize, fs.Length - fs.Position, $"Block {blockIdx}", filePath);

            if (useBlockGeometry)
            {
                blockFirst = (long)blockIdx * V3BlockSpans;
                if (offsets[want] >= blockFirst + V3BlockSpans)
                {
                    fs.Seek(compSize, SeekOrigin.Current);   // nothing wanted here — pure seek
                    blockIdx++;
                    continue;
                }
                if (offsets[want] < blockFirst) return null; // an offset no block can hold
            }

            // Stays on the read path: nothing on disk bounds what a payload decompresses to, so this
            // one needs the constant — and a block nobody decompresses cannot spend that memory.
            FileBounds.RequireLengthFits(uncompSize, MaxBlockBytes, $"Block {blockIdx} uncompressed", filePath);

            byte[]  comp   = ArrayPool<byte>.Shared.Rent((int)compSize);
            byte[]? rawBuf = null;
            int     spansInBlock;
            bool    more;
            try
            {
                fs.ReadExactly(comp, 0, (int)compSize);
                int rawLen = LZ4Pickler.UnpickledSize(comp.AsSpan(0, (int)compSize));
                if (rawLen > MaxBlockBytes)
                    throw new InvalidDataException(
                        $"Block {blockIdx} decompresses to {rawLen} bytes in {filePath}");

                rawBuf = ArrayPool<byte>.Shared.Rent(rawLen);
                LZ4Pickler.Unpickle(comp.AsSpan(0, (int)compSize), rawBuf.AsSpan(0, rawLen));

                spansInBlock = PickTraceSpansFromBlock(
                    rawBuf.AsMemory(0, rawLen), version, traceId, offsets, blockFirst,
                    strict: useBlockGeometry, ref want, result, maxSpans, out more);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(comp);
                if (rawBuf is not null) ArrayPool<byte>.Shared.Return(rawBuf);
            }

            if (spansInBlock < 0) return null;               // a span was not the trace's — geometry wrong
            if (more) { report?.Missed(TraceReadGaps.Limit); return result; }
            if (!useBlockGeometry) blockFirst += spansInBlock;
            blockIdx++;
        }

        // Every offset the index promised has to have been placed. Anything less means the block
        // size this pass assumed is not the one the file was written with.
        if (useBlockGeometry && result.Count != offsets.Count) return null;
        return result;
    }

    /// <summary>
    /// Decodes one block far enough to build the spans <paramref name="offsets"/> asks for,
    /// skipping the rest. Returns the block's span count, or -1 when a wanted position held a
    /// span belonging to another trace and <paramref name="strict"/> is set. <paramref name="more"/>: it stopped at a
    /// span of the trace past <paramref name="maxSpans"/>.
    /// </summary>
    private static int PickTraceSpansFromBlock(
        ReadOnlyMemory<byte> raw, ushort version, TraceId traceId,
        List<uint> offsets, long blockFirst, bool strict, ref int want, List<SpanRecord> into, int maxSpans, out bool more)
    {
        more = false;
        var reader = new MessagePackReader(raw);
        int cnt    = reader.ReadArrayHeader();
        if (cnt > 50_000) // same per-block sanity bound ReadAll enforces
            throw new InvalidDataException($"Block contains too many spans: {cnt}");

        long prevTs = 0;
        for (int i = 0; i < cnt; i++)
        {
            // Nothing left in THIS block: stop decoding it. The block's span count came from the
            // array header, not from walking to the end, so the tail costs nothing.
            if (want >= offsets.Count || offsets[want] >= blockFirst + cnt) break;

            if (offsets[want] == blockFirst + i)
            {
                var rec = version >= 3
                    ? DeserializeSpanV3(ref reader, i == 0, ref prevTs, SpanFilter.MatchAll)
                    : DeserializeSpan(ref reader, SpanFilter.MatchAll);

                if (rec is null || !rec.TraceId.Equals(traceId))
                {
                    // The index pointed at a span this trace does not own. In the geometry pass
                    // that disproves the assumed block size; in the exact walk the index itself
                    // is wrong, and returning another trace's span would be worse than a gap.
                    if (strict) return -1;
                }
                else if (into.Count < maxSpans) into.Add(rec);
                else { more = true; break; }

                // ADVANCE PAST EVERY COPY OF THIS POSITION. The caller deduplicates, but this
                // walk must not depend on that: it is the only place that knows the cursor can
                // only move forward, and a duplicate slipping in from a future caller would stop
                // it dead rather than cost a wasted compare.
                while (want < offsets.Count && offsets[want] == blockFirst + i) want++;
                continue;
            }

            // Consumed, never built. The Δts chain belongs to the block, so it still has to run
            // through this span; its strings, its attribute map and its record do not.
            if (version >= 3) SkipSpanV3(ref reader, i == 0, ref prevTs);
            else              SkipSpanV2(ref reader);
        }

        // SAMPLED HERE, AND NOWHERE ELSE WILL DO. This decodes the block, so anything a defective
        // version of this method materialised is alive only while this frame is. Two earlier
        // placements missed by exactly that much: after the pool return, and then inside the
        // caller after this method had already RETURNED. Both reported 0.08 MB — the same number
        // in three review rounds — because a forced full collection at either point reclaims
        // whatever this frame was holding before the probe reads the heap. Measured with the
        // defect present at the correct placement: 9.29 MB.
        _afterTraceBlockForTest?.Invoke();

        return cnt;
    }

    /// <summary>
    /// Steps the reader over one v3 span, carrying the block's Δts chain through it — the one
    /// field a skipped span still has to be read for.
    /// </summary>
    private static void SkipSpanV3(ref MessagePackReader r, bool first, ref long prevTs)
    {
        int n = r.ReadArrayHeader();
        if (n < 4) { for (int i = 0; i < n; i++) r.Skip(); return; }

        r.Skip();  // tid
        r.Skip();  // sid
        r.Skip();  // pid | nil
        prevTs = first ? r.ReadInt64() : prevTs + r.ReadInt64();
        for (int i = 4; i < n; i++) r.Skip();
    }

    /// <summary>
    /// Reads ONLY the trace id out of one v3+ span and steps over everything else.
    ///
    /// <para>The difference between this and deserialising is the difference between a scan that
    /// works and one that does not. A v4 segment with no index run is answered by walking its
    /// spans, and an earlier version of that walk built a full <see cref="SpanRecord"/> per span —
    /// strings, attribute dictionary, the lot — and kept the id. Measured by
    /// <c>SpanTraceReadBoundTests</c>: opening a ONE-SPAN trace allocated 81.45 MB against the
    /// 80.94 MB of reading the whole 50 000-span segment, which is to say the recovery path had
    /// quietly reinstated the whole-file materialisation this branch removed.</para>
    ///
    /// <para>The delta chain still has to be run — <c>Δts</c> of one span is defined against the
    /// previous — so the timestamp is decoded and thrown away rather than skipped.</para>
    /// </summary>
    private static TraceId ReadTraceIdAndSkipV3(ref MessagePackReader r, bool first, ref long prevTs)
    {
        int n = r.ReadArrayHeader();
        if (n < 4) { for (int i = 0; i < n; i++) r.Skip(); return default; }

        TraceId tid = default;
        var seq = r.ReadBytes();
        if (seq is { } tidSeq) { Span<byte> b = stackalloc byte[16]; CopyFixed(tidSeq, b); tid = TraceId.Parse(b); }
        r.Skip();  // sid
        r.Skip();  // pid | nil
        prevTs = first ? r.ReadInt64() : prevTs + r.ReadInt64();
        for (int i = 4; i < n; i++) r.Skip();
        return tid;
    }

    /// <summary>Steps the reader over one v2 span. Absolute timestamps — nothing to carry.</summary>
    private static void SkipSpanV2(ref MessagePackReader r)
    {
        int fields = r.ReadMapHeader();
        for (int i = 0; i < fields; i++) { r.Skip(); r.Skip(); }
    }

    // ── Search with service-index block skip ───────────────────────────────────

    /// <summary>
    /// The non-attribute half of a search predicate, in the form the block decoder can apply
    /// to a span it has half-read.
    ///
    /// <para>It exists so that the decision "this span is not in the answer" can be taken
    /// BEFORE the attribute map is turned into a <c>Dictionary</c>. In the v3 positional
    /// layout the attribute map is the last field, so every scalar the predicate needs is
    /// already in hand by the time the reader reaches it: a rejected span costs one
    /// <c>Skip</c> over the map instead of a dictionary, its keys and its boxed values —
    /// which is where the bytes actually are (~1.5 KB of a ~1.7 KB span with eight ordinary
    /// OTel attributes).</para>
    ///
    /// <para>Attribute PREDICATES are not here. TraceQL evaluates those on the records this
    /// reader hands back, and the hints reach the reader only as per-block bloom skips, so a
    /// span that survives the scalars still has to carry its attributes out.</para>
    /// </summary>
    private readonly struct SpanFilter
    {
        public static readonly SpanFilter MatchAll = new(long.MinValue, long.MaxValue,
            null, null, null, null, null, null);

        private readonly long            _fromNano;
        private readonly long            _toNano;
        private readonly string?         _serviceName;
        private readonly string?         _spanName;
        private readonly SpanStatusCode? _status;
        private readonly short?          _httpStatusCode;
        private readonly long?           _minDurationNanos;
        private readonly long?           _maxDurationNanos;
        private readonly bool            _rootOnly;

        /// <summary>The window's lower bound, inclusive.</summary>
        public long FromNano => _fromNano;

        /// <summary>The window's upper bound, inclusive.</summary>
        public long ToNano => _toNano;

        /// <summary>
        /// Only a span with no parent can match (TraceQL's <c>nestedSetParent &lt; 0</c>): the v3 row
        /// is turned away on its parent id, its third field, before its name and service are read.
        /// </summary>
        public bool RootOnly => _rootOnly;

        public SpanFilter(
            long fromNano, long toNano, string? serviceName, string? spanName,
            SpanStatusCode? status, short? httpStatusCode,
            long? minDurationNanos, long? maxDurationNanos, bool rootOnly = false)
        {
            _fromNano         = fromNano;
            _toNano           = toNano;
            _serviceName      = serviceName;
            _spanName         = spanName;
            _status           = status;
            _httpStatusCode   = httpStatusCode;
            _minDurationNanos = minDurationNanos;
            _maxDurationNanos = maxDurationNanos;
            _rootOnly         = rootOnly;
        }

        /// <remarks>
        /// Predicate-for-predicate the same comparisons the post-materialisation filter loop
        /// in <c>SearchAsync</c> used to run, in the same order — the set of spans a search
        /// returns must not depend on where the test is applied.
        /// </remarks>
        public bool Matches(long ts, long dur, string name, string svc, SpanStatusCode status, short httpSC)
        {
            if (ts < _fromNano || ts > _toNano) return false;
            if (_serviceName      is not null && !svc.Equals(_serviceName, StringComparison.OrdinalIgnoreCase))  return false;
            if (_spanName         is not null && !name.Contains(_spanName, StringComparison.OrdinalIgnoreCase))  return false;
            if (_status           is not null && status != _status.Value)                                        return false;
            if (_httpStatusCode   is not null && httpSC != _httpStatusCode.Value)                                return false;
            if (_minDurationNanos is not null && dur < _minDurationNanos.Value)                                  return false;
            if (_maxDurationNanos is not null && dur > _maxDurationNanos.Value)                                  return false;
            return true;
        }
    }

    public static IAsyncEnumerable<SpanRecord> SearchAsync(
        string           filePath,
        long             fromNano,
        long             toNano,
        string?          serviceName,
        string?          spanName,
        SpanStatusCode?  status,
        short?           httpStatusCode,
        long?            minDurationNanos,
        long?            maxDurationNanos,
        IReadOnlyList<AttrHint>? attrHints,
        CancellationToken ct) =>
        SearchAsync(filePath, fromNano, toNano, serviceName, spanName, status, httpStatusCode,
                    minDurationNanos, maxDurationNanos, attrHints, rootOnly: false, ct);

    /// <param name="rootOnly">Only root spans — no parent id — are handed over; see <see cref="SpanFilter.RootOnly"/>.</param>
    public static async IAsyncEnumerable<SpanRecord> SearchAsync(
        string           filePath,
        long             fromNano,
        long             toNano,
        string?          serviceName,
        string?          spanName,
        SpanStatusCode?  status,
        short?           httpStatusCode,
        long?            minDurationNanos,
        long?            maxDurationNanos,
        IReadOnlyList<AttrHint>? attrHints,
        bool             rootOnly,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // Use service index to skip blocks that cannot contain the target service.
        HashSet<uint>? allowedBlocks = null;
        if (serviceName is not null)
        {
            // Null means "the index could not tell me" — read every block rather than answer a
            // filtered search with a confident zero.
            allowedBlocks = ReadServiceBlockIndices(filePath, serviceName);
            if (allowedBlocks is { Count: 0 }) yield break;
        }

        // v3 per-block attribute blooms: drop blocks that cannot satisfy every
        // required attribute predicate (key presence / string equality).
        if (attrHints is { Count: > 0 })
        {
            var bloomAllowed = BloomFilterBlocks(filePath, attrHints);
            if (bloomAllowed is not null)
            {
                if (allowedBlocks is null) allowedBlocks = bloomAllowed;
                else allowedBlocks.IntersectWith(bloomAllowed);
                if (allowedBlocks.Count == 0) yield break;
            }
        }

        // ONE BLOCK AT A TIME, NOT ONE FILE AT A TIME.
        //
        // This used to open by materialising every span of every admitted block into a List and
        // filtering that. The block skipping was already here, so the FILTER was cheap — but
        // every span of every ADMITTED block was materialised before the first predicate ran,
        // and the list stayed rooted by this iterator's state machine for the whole
        // admit/drain/yield cycle above it. The caller's bounded heap therefore capped what a
        // search RETAINED ACROSS segments while the peak INSIDE one segment stayed the
        // segment's whole span count.
        //
        // That is not a rounding error at this engine's segment sizes. SpanSearchBoundTests
        // measures 607 bytes per span for an ordinary eight-attribute OTel span — it measured
        // 1,749 B while the decoder inflated the attribute map into a dictionary here — so an
        // ordinary flushed segment (HotFlushThreshold = 50,000) is ~29 MB and a compacted one
        // (MaxSpansPerPass = 200,000) ~116 MB, live all at once. The query this bound was
        // written for, { .db.system = "mssql" && duration > 1s } over a month on a 512 MB
        // server, died on a single compacted segment even at the old figure, and the bound is
        // what keeps the new one from being a reason to stop streaming.
        //
        // A block is 4096 spans, so the peak is now one block plus the caller's page instead of
        // one segment: decode a block, filter it, hand the survivors over, drop it, take the
        // next. Measured on the same fixture: 83.4 MB -> 8.8 MB, and 8.8 MB is the block, not
        // the file. Bloom and service-index skipping are untouched — a block that was seeked
        // past before is still seeked past — and the order is still the file's, which is what
        // the caller's newest-first heap expects.
        var filter = new SpanFilter(fromNano, toNano, serviceName, spanName,
                                    status, httpStatusCode, minDurationNanos, maxDurationNanos, rootOnly);

        foreach (var s in StreamMatchingSpans(filePath, allowedBlocks, filter, ct))
            yield return s;
    }

    // ── Stats sidecar ──────────────────────────────────────────────────────────

    /// <summary>
    /// Reads per-service stats from the companion <c>.stats</c> file.
    /// Returns empty list if sidecar is absent (older segments).
    /// </summary>
    public static List<ServiceSegmentStats> ReadStats(string trcFilePath)
    {
        var statsPath = Path.ChangeExtension(trcFilePath, ".stats");
        if (!File.Exists(statsPath)) return [];

        const uint StatsMagic = 0x52_44_54_53; // "RDTS"

        try
        {
            using var fs = new FileStream(statsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096);
            using var br = new BinaryReader(fs);

            if (br.ReadUInt32() != StatsMagic) return [];
            br.ReadUInt16(); // version
            uint count = br.ReadUInt32();

            // THE SAME SHAPE ONE FILE OVER: a count straight out of an unvalidated header, handed
            // to a constructor as a capacity. Measured on a 10-byte .stats whose count field says
            // 500 000 000: 4 000 005 640 bytes allocated, and only then an EOF the catch below
            // turns into an empty list — so the sidecar reported "no stats" and the box reported
            // four gigabytes. Every entry costs at least this many bytes, so a count past what the
            // file can hold describes entries that are not there.
            int minEntryBytes = 2 + 4 + 4 + 8 + 8 + 4 * HistogramBuckets.Count;
            FileBounds.RequireCountFits(count, fs.Length - fs.Position,
                fileBytesPerElement: minEntryBytes,
                "Stats sidecar", statsPath);

            var result = new List<ServiceSegmentStats>((int)count);
            for (uint i = 0; i < count; i++)
            {
                ushort nameLen  = br.ReadUInt16();
                string name     = Encoding.UTF8.GetString(br.ReadBytes(nameLen));
                uint   spans    = br.ReadUInt32();
                uint   errors   = br.ReadUInt32();
                long   minDur   = br.ReadInt64();
                long   maxDur   = br.ReadInt64();
                var    buckets  = new uint[HistogramBuckets.Count];
                for (int b = 0; b < HistogramBuckets.Count; b++)
                    buckets[b] = br.ReadUInt32();

                result.Add(new ServiceSegmentStats
                {
                    ServiceName      = name,
                    SpanCount        = spans,
                    ErrorCount       = errors,
                    MinDurationNanos = minDur,
                    MaxDurationNanos = maxDur,
                    Buckets          = buckets,
                });
            }
            return result;
        }
        catch
        {
            return [];
        }
    }

    // ── Span statistics from the spans (the .stats section's cut blocks and rebuild) ─

    /// <summary>
    /// What a statistics walk is handed for each span: start, duration, service and status, and
    /// nothing else of it built.
    /// </summary>
    internal interface IScalarSpanSink
    {
        /// <summary>Whether the span starting at <paramref name="startNano"/> is wanted; its service is decoded only if so.</summary>
        bool Wants(long startNano);

        void Span(long startNano, long durationNanos, ReadOnlySpan<char> service, SpanStatusCode status);
    }

    /// <summary>
    /// Walks a decompressed v3-or-later block reading only what span statistics need and stepping over
    /// the rest: no record, no string, no attribute map — a service name is decoded into a stack (or,
    /// past 256 characters, rented) buffer, and only for a span the sink wants. Every span's service is
    /// still read as a string, wanted or not, so a walk that wants nothing checks the same bytes a walk
    /// that wants everything reads.
    /// </summary>
    /// <returns>The spans the block holds.</returns>
    private static int WalkScalars<TSink>(ReadOnlyMemory<byte> raw, ref TSink sink)
        where TSink : struct, IScalarSpanSink
    {
        var r   = new MessagePackReader(raw);
        int cnt = r.ReadArrayHeader();
        if (cnt > 50_000) // the per-block sanity bound the other block walks enforce
            throw new InvalidDataException($"Block contains too many spans: {cnt}");

        Span<char> stack  = stackalloc char[256];
        char[]?    rented = null;
        try
        {
            long prevTs = 0;
            for (int i = 0; i < cnt; i++)
            {
                int n = r.ReadArrayHeader();
                if (n < 11) throw new InvalidDataException($"A span row holds {n} fields, not 11");
                r.Skip();                                          // trace id
                r.Skip();                                          // span id
                r.Skip();                                          // parent id or nil
                long ts = i == 0 ? r.ReadInt64() : prevTs + r.ReadInt64();
                prevTs  = ts;
                long dur = r.ReadInt64();
                r.Skip();                                          // name

                bool wanted = sink.Wants(ts);
                scoped ReadOnlySpan<char> service = default;
                if (!r.TryReadNil())
                {
                    var utf8 = r.ReadStringSequence() ?? default;
                    if (wanted)
                    {
                        int max = Encoding.UTF8.GetMaxCharCount((int)utf8.Length);
                        Span<char> chars = max <= stack.Length ? stack : RentChars(ref rented, max);
                        service = chars[..Encoding.UTF8.GetChars(utf8, chars)];
                    }
                }
                r.ReadByte();                                      // kind
                var status = (SpanStatusCode)r.ReadByte();
                r.ReadInt16();                                     // http status code
                r.Skip();                                          // attributes or nil
                for (int k = 11; k < n; k++) r.Skip();             // fields a later revision may append

                if (wanted) sink.Span(ts, dur, service, status);
            }
        }
        finally
        {
            if (rented is not null) ArrayPool<char>.Shared.Return(rented);
        }
        return cnt;

        static Span<char> RentChars(ref char[]? rented, int length)
        {
            if (rented is null || rented.Length < length)
            {
                if (rented is not null) ArrayPool<char>.Shared.Return(rented);
                rented = ArrayPool<char>.Shared.Rent(length);
            }
            return rented;
        }
    }

    private readonly struct WindowSink(StatsSidecar.WindowStats into) : IScalarSpanSink
    {
        public bool Wants(long startNano) => startNano >= into.FromNano && startNano <= into.ToNano;

        public void Span(long startNano, long durationNanos, ReadOnlySpan<char> service, SpanStatusCode status) =>
            StatsSidecar.WindowStats.AddSpan(into.For(service), durationNanos, status);
    }

    private readonly struct BuilderSink(StatsSidecar.Builder into) : IScalarSpanSink
    {
        public bool Wants(long startNano) => true;

        public void Span(long startNano, long durationNanos, ReadOnlySpan<char> service, SpanStatusCode status) =>
            into.Add(service, startNano, durationNanos, status);
    }

    /// <summary>The most an LZ4 frame can expand: a match's length runs on at one byte per 255 it repeats.</summary>
    private const int MaxLz4Expansion = 255;

    /// <summary>
    /// <paramref name="into"/> from <paramref name="offset"/>, whole: false only where the file ends
    /// first. One positional read may return less than was asked without the file ending — a
    /// network volume, a filter driver — and taken as the end it would call a sound block torn.
    /// </summary>
    private static bool ReadFullyAt(Microsoft.Win32.SafeHandles.SafeFileHandle handle, Span<byte> into, long offset)
    {
        while (!into.IsEmpty)
        {
            int n = RandomAccess.Read(handle, into, offset);
            if (n <= 0) return false;
            into    = into[n..];
            offset += n;
        }
        return true;
    }

    /// <summary>
    /// Reads the block at <paramref name="offset"/> of an open <c>.trc</c> — the 8-byte length pair and
    /// its frame — into rented buffers, decompressed. Bounded against the file and the block ceiling
    /// before anything is rented, as every block read here is.
    /// </summary>
    private static byte[] ReadBlockAt(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle, long fileLength, long offset, string filePath, out int rawLength)
    {
        if (offset < 27 || offset > fileLength - 8)
            throw new InvalidDataException($"A block offset of {offset} lies outside {filePath}");
        Span<byte> head = stackalloc byte[8];
        if (!ReadFullyAt(handle, head, offset))
            throw new EndOfStreamException($"A block header is cut short in {filePath}");
        uint compSize = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
        FileBounds.RequireLengthFits(compSize, fileLength - offset - head.Length, "Block", filePath);
        FileBounds.RequireLengthFits(compSize, MaxBlockBytes, "Block", filePath);

        byte[]  comp   = ArrayPool<byte>.Shared.Rent((int)compSize);
        byte[]? rawBuf = null;
        try
        {
            if (!ReadFullyAt(handle, comp.AsSpan(0, (int)compSize), offset + head.Length))
                throw new EndOfStreamException($"A block is cut short in {filePath}");
            var frame = comp.AsSpan(0, (int)compSize);
            try
            {
                _unpickleForTest?.Invoke(filePath);
                rawLength = LZ4Pickler.UnpickledSize(frame);
                // No LZ4 frame expands past 255 to 1 (a run of matches costs a byte per 255 bytes it
                // repeats): a header that claims more is torn, and is refused before it sizes a buffer.
                if (rawLength < 0 || rawLength > MaxBlockBytes || rawLength > (long)compSize * MaxLz4Expansion + 64)
                    throw new InvalidDataException($"A block of {compSize} bytes claims to decompress to {rawLength} in {filePath}");
                rawBuf = ArrayPool<byte>.Shared.Rent(rawLength);
                LZ4Pickler.Unpickle(frame, rawBuf.AsSpan(0, rawLength));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException
                                       && !FileBounds.DescribesContent(ex))
            {
                // The codec's word for a frame it cannot decode: the file's bytes, as every other
                // fault of a block's content is said here.
                throw new InvalidDataException($"A block does not decompress in {filePath}", ex);
            }
            var result = rawBuf;
            rawBuf = null;
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(comp);
            if (rawBuf is not null) ArrayPool<byte>.Shared.Return(rawBuf);
        }
    }

    /// <summary>
    /// Adds the spans of ONE block whose start lies in the window of <paramref name="into"/> — the block
    /// a window edge cuts, found by its file offset in the <c>.stats</c> section. ALL OR NOTHING: the
    /// block is walked once to prove it whole and to hold it to what its own section entries say of it
    /// (<paramref name="proof"/>: per service its spans, errors, buckets, sum and shortest and longest
    /// duration, and the range of its starts — the very range that made it a block an edge cuts), and
    /// only then walked again to add.
    /// </summary>
    /// <returns>False, having added nothing, when its spans are not the ones its entries describe.</returns>
    /// <exception cref="InvalidDataException">The block does not read; nothing was added.</exception>
    internal static bool AddBlockWindow(
        Microsoft.Win32.SafeHandles.SafeFileHandle trc, long trcLength, long offset, ref StatsSidecar.CutProof proof,
        StatsSidecar.WindowStats into, string filePath)
    {
        byte[] raw = ReadBlockAt(trc, trcLength, offset, filePath, out int rawLength);
        try
        {
            var block = raw.AsMemory(0, rawLength);
            WalkScalars(block, ref proof);
            if (!proof.Holds()) return false;

            var sink = new WindowSink(into);
            WalkScalars(block, ref sink);
            _statsBlockReadForTest?.Invoke(filePath, offset);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(raw);
        }
    }

    /// <summary>
    /// A <c>.stats</c> for <paramref name="trcPath"/> from its spans: every block walked once, as the
    /// writer walked them, so the result is the bytes the writer wrote — same service order, same
    /// blocks. For a segment whose sidecar is missing, damaged or an older release's; the caller
    /// writes it (<see cref="StatsSidecar.Builder.WriteTo"/>) and owns it.
    /// </summary>
    /// <exception cref="NotSupportedException">A v2 segment: its spans are maps, and compaction rewrites it.</exception>
    /// <exception cref="InvalidDataException">The blocks do not hold the spans the header counts.</exception>
    internal static StatsSidecar.Builder RebuildStats(string trcPath, CancellationToken ct)
    {
        using var fs = new FileStream(trcPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                                      4096, FileOptions.RandomAccess);
        using var br = new BinaryReader(fs);
        if (fs.Length < 27 || br.ReadUInt32() != Magic)
            throw new InvalidDataException($"{trcPath} is not a .trc segment");
        ushort version = br.ReadUInt16();
        if (version > MaxKnownVersion) throw new NewerSpanFormatException(trcPath, version);
        if (version < 3)
            throw new NotSupportedException($"{trcPath} is .trc format v{version}; its statistics come back when compaction rewrites it");
        uint declared = br.ReadUInt32();
        var (blocksEnd, _, _) = ReadFooter(fs, br, version);
        if (blocksEnd < 27 || blocksEnd > fs.Length)
            throw new InvalidDataException($"{trcPath} declares its blocks end at {blocksEnd}, outside the file");

        var  handle  = fs.SafeFileHandle;
        long length  = fs.Length;
        var  builder = new StatsSidecar.Builder();
        try
        {
            long pos = 27, spans = 0;
            Span<byte> head = stackalloc byte[8];
            while (pos < blocksEnd)
            {
                ct.ThrowIfCancellationRequested();
                byte[] raw = ReadBlockAt(handle, length, pos, trcPath, out int rawLength);
                try
                {
                    builder.BeginBlock(pos);
                    var sink = new BuilderSink(builder);
                    spans += WalkScalars(raw.AsMemory(0, rawLength), ref sink);
                    builder.EndBlock();
                }
                finally { ArrayPool<byte>.Shared.Return(raw); }

                if (!ReadFullyAt(handle, head, pos))
                    throw new EndOfStreamException($"A block header is cut short in {trcPath}");
                pos += head.Length + BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
            }
            if (pos != blocksEnd || spans != declared)
                throw new InvalidDataException(
                    $"{trcPath}: its blocks hold {spans} spans and end at {pos}; its header says {declared} and its footer {blocksEnd}");
            return builder;
        }
        catch
        {
            builder.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Test seam: called with the segment and the offset of every block the window statistics read
    /// SPANS of — the blocks an edge cuts. Process-wide, like the other reader seams; never assigned in
    /// production.
    /// </summary>
    internal static Action<string, long>? _statsBlockReadForTest;

    /// <summary>
    /// Test seam: called with the segment each time a block's frame is about to be decoded, inside the
    /// catch that turns the codec's own exceptions into the file's — so a test can make the codec
    /// throw as it does on a frame it cannot decode. Process-wide; never assigned in production.
    /// </summary>
    internal static Action<string>? _unpickleForTest;

    // ── ReadAll (compaction) ───────────────────────────────────────────────────

    /// <summary>
    /// What <see cref="ReadAll"/> throws when a block runs the process out of memory: an
    /// <see cref="InvalidDataException"/> CARRYING the <see cref="OutOfMemoryException"/>. The type
    /// says "this file", the inner exception says "this machine" — and the inner one is the truth: a
    /// block's lengths are bounded against the file before anything is rented, so what is left to run
    /// out is the heap. A caller deciding between "damaged" and "ask me again" reads the inner one
    /// (the compaction pass does — see <c>TraceStorageEngine.CompactOnePass</c>).
    /// </summary>
    internal static InvalidDataException OutOfMemoryReading(uint blockIdx, uint compSize, OutOfMemoryException ex) =>
        new($"Out of memory while processing block {blockIdx} (size: {compSize} bytes)", ex);

    /// <summary>
    /// Every span of a segment that started in <c>[fromNano, toNano]</c>, in the file's order, one block
    /// decoded at a time — for a caller that looks at each span once and keeps none of them, such as the
    /// start comparing an uncatalogued segment with a catalogued one
    /// (<c>TraceStorageEngine.SetAsideRedundantSegments</c>).
    /// </summary>
    internal static IEnumerable<SpanRecord> ReadSpansBetween(string filePath, long fromNano, long toNano, CancellationToken ct) =>
        StreamMatchingSpans(filePath, allowedBlocks: null,
                            new SpanFilter(fromNano, toNano, null, null, null, null, null, null), ct);

    internal static List<SpanRecord> ReadAll(string filePath)
    {
        const long MaxTotalBytes = 500_000_000; // 500MB limit for safety
        var totalBytesRead = 0L;
        using var fs = OpenRead(filePath);
        using var br = new BinaryReader(fs);

        br.ReadUInt32(); // magic
        ushort version = br.ReadUInt16();
        int spanCount = (int)br.ReadUInt32();
        br.ReadInt64();  // minNano
        br.ReadInt64();  // maxNano
        br.ReadByte();   // flags

        var (traceIdxOffset, _, _) = ReadFooter(fs, br, version);
        fs.Seek(27, SeekOrigin.Begin);

        var result = new List<SpanRecord>(Math.Min(spanCount, 100_000));
        uint blockIdx = 0;

        while (fs.Position < traceIdxOffset && totalBytesRead < MaxTotalBytes)
        {
            uint uncompSize = br.ReadUInt32();
            uint compSize = br.ReadUInt32();

            // AGAINST THE FILE, NOT AGAINST A CONSTANT. MaxBlockBytes stopped a garbage prefix from
            // asking for gigabytes; it did nothing about a 3.5 KB file asking for 64 MB, which one
            // flipped byte inside a real compSize produces. This shape sits on the trace lookup, the
            // detail view and the SSE list, and GetTraceAsync fans it eight ways — half a gigabyte
            // from one click on the 512 MB box this branch exists to keep alive. The bytes actually
            // left in the file are the bound the file cannot forge; the uncompressed size still
            // needs the constant, because nothing on disk bounds what a payload decompresses to.
            // ReadAll keeps its OWN, tighter budget on top of the file bound, and the asymmetry is
            // deliberate: compaction rewrites whole files, so a block search will happily stream
            // past is one compaction must refuse rather than buffer. Losing that limit here made a
            // 16 MB block merge silently.
            FileBounds.RequireLengthFits(compSize, Math.Min(fs.Length - fs.Position, MergeBlockBytes),
                                         $"Block {blockIdx}", filePath);
            FileBounds.RequireLengthFits(uncompSize, MergeBlockBytes, $"Block {blockIdx} uncompressed", filePath);

            if (totalBytesRead + compSize > MaxTotalBytes)
                throw new InvalidDataException($"Total data exceeds {MaxTotalBytes} bytes limit");

            totalBytesRead += compSize;

            // Pooled block buffers — see StreamMatchingSpans; compaction reads whole files,
            // so unpooled blocks here were pure LOH churn on every merge pass.
            byte[]  comp   = ArrayPool<byte>.Shared.Rent((int)compSize);
            byte[]? rawBuf = null;
            try
            {
                fs.ReadExactly(comp, 0, (int)compSize);
                // The third of the three places this length is taken, and the one the sweep missed
                // even though the reason was already written down two methods away: the size lives
                // INSIDE the compressed payload, so the compSize test above never saw it and a short,
                // well-formed block can still ask for gigabytes. A negative value is worse than a
                // large one — Rent throws ArgumentOutOfRangeException, which sails straight past the
                // OutOfMemoryException catch this method relies on.
                int rawLen = LZ4Pickler.UnpickledSize(comp.AsSpan(0, (int)compSize));
                if (rawLen is < 0 or > MaxBlockBytes)
                    throw new InvalidDataException(
                        $"A block decompresses to {rawLen} bytes in {filePath}");
                rawBuf = ArrayPool<byte>.Shared.Rent(rawLen);
                LZ4Pickler.Unpickle(comp.AsSpan(0, (int)compSize), rawBuf.AsSpan(0, rawLen));

                var reader = new MessagePackReader(rawBuf.AsMemory(0, rawLen));
                int cnt = reader.ReadArrayHeader();
                if (cnt > 50_000) // Safety limit for spans per block
                    throw new InvalidDataException($"Block {blockIdx} contains too many spans: {cnt}");

                long prevTs = 0;
                for (int i = 0; i < cnt; i++)
                {
                    if (result.Count >= 1_000_000) // Total span limit
                        throw new InvalidDataException($"Total span count exceeds 1,000,000");
                    result.Add((version >= 3
                        ? DeserializeSpanV3(ref reader, i == 0, ref prevTs, SpanFilter.MatchAll)
                        : DeserializeSpan(ref reader, SpanFilter.MatchAll))!);
                }
            }
            catch (OutOfMemoryException ex)
            {
                throw OutOfMemoryReading(blockIdx, compSize, ex);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(comp);
                if (rawBuf is not null) ArrayPool<byte>.Shared.Return(rawBuf);
            }
            blockIdx++;
        }
        return result;
    }

    // ── Block cursor (streaming merge) ─────────────────────────────────────────

    /// <summary>
    /// ONE SEGMENT'S SPANS, ONE BLOCK AT A TIME, in file order — what a streaming merge reads from
    /// each of its sources (<see cref="SpanWriter.WriteMerged"/>).
    ///
    /// <para><see cref="ReadAll"/> is the shape this replaces on the merge path: every span of every
    /// source in one list, ~607 B each, so a pass could only ever be as large as the heap it was
    /// allowed — on the 512 MB stand that was 1.2 hot tiers, and a full flush was never merged at all.
    /// A cursor holds one decoded block (≤ 4 096 records) and the file handle, whatever the segment's
    /// size, so what a merge holds no longer grows with what it merges.</para>
    ///
    /// <para>THE SAME BOUNDS AS <see cref="ReadAll"/>, block for block: the compressed length against
    /// the bytes left in the file and the merge's own <see cref="MergeBlockBytes"/>, the uncompressed
    /// one against the same, the size inside the LZ4 payload against <see cref="MaxBlockBytes"/>, and
    /// the per-block span count. A merge rewrites whole files, so a block a search would stream past is
    /// one a merge refuses rather than buffers — exactly as before. Running out of memory is reported
    /// the way <see cref="ReadAll"/> reports it (<see cref="OutOfMemoryReading"/>), so the caller can
    /// still tell the machine from the file.</para>
    ///
    /// <para><b>ORDER IS CHECKED, NOT ASSUMED.</b> A merge emits the smallest head of its sources, so a
    /// source whose spans go backwards would put the merged file out of order — and every reader that
    /// walks a segment as sorted (the start index, the Δts chain, the newest-first heaps) would then be
    /// wrong about it. The writer sorts every segment it writes, so this never fires on a file this
    /// engine produced; when it does, the cursor throws <see cref="InvalidDataException"/> and the pass
    /// is abandoned with nothing published.</para>
    /// </summary>
    internal sealed class BlockCursor : IDisposable
    {
        private readonly FileStream       _fs;
        private readonly BinaryReader     _br;
        private readonly ushort           _version;
        private readonly long             _blocksEnd;
        private readonly List<SpanRecord> _block = new(V3BlockSpans);
        private int  _pos = -1;
        private uint _blockIdx;
        private long _lastStart = long.MinValue;

        public BlockCursor(string filePath)
        {
            FilePath = filePath;
            _fs = OpenRead(filePath);
            try
            {
                _br = new BinaryReader(_fs);
                if (_br.ReadUInt32() != Magic) throw new InvalidDataException($"Invalid .trc magic in {filePath}");
                _version = _br.ReadUInt16();
                if (_version > MaxKnownVersion) throw new NewerSpanFormatException(filePath, _version);
                if (_version < 3)
                    throw new InvalidDataException($".trc v{_version} in {filePath} is read by the materialising merge, not a cursor");
                _br.ReadUInt32();   // spanCount — nothing here is sized by it
                _br.ReadInt64();    // minNano
                _br.ReadInt64();    // maxNano
                _br.ReadByte();     // flags

                (_blocksEnd, _, _) = ReadFooter(_fs, _br, _version);
                if (_blocksEnd < 27 || _blocksEnd > _fs.Length)
                    throw new InvalidDataException($"Trace-index offset {_blocksEnd} lies outside {filePath}");
                _fs.Seek(27, SeekOrigin.Begin);
            }
            catch
            {
                _fs.Dispose();
                throw;
            }
        }

        /// <summary>The segment this cursor reads.</summary>
        public string FilePath { get; }

        /// <summary>Spans this cursor has handed out so far.</summary>
        public long Yielded { get; private set; }

        /// <summary>The span the last successful <see cref="MoveNext"/> landed on.</summary>
        public SpanRecord Current => _block[_pos];

        /// <summary>
        /// Advances to the next span, decoding the next block when this one is spent. False once the
        /// span blocks end. Throws on content the merge must not copy — see the class remarks.
        /// </summary>
        public bool MoveNext()
        {
            while (++_pos >= _block.Count)
            {
                if (!ReadNextBlock()) { _pos = _block.Count; return false; }
            }

            var s = _block[_pos];
            if (s.StartTimeUnixNano < _lastStart)
                throw SegmentOrderException.OutOfStartOrder(
                    $"{FilePath} is not sorted by start time: a span at {s.StartTimeUnixNano} follows one at {_lastStart}");
            _lastStart = s.StartTimeUnixNano;
            Yielded++;
            return true;
        }

        private bool ReadNextBlock()
        {
            _block.Clear();
            _pos = -1;
            if (_fs.Position >= _blocksEnd) return false;

            uint uncompSize = _br.ReadUInt32();
            uint compSize   = _br.ReadUInt32();
            FileBounds.RequireLengthFits(compSize, Math.Min(_blocksEnd - _fs.Position, MergeBlockBytes),
                                         $"Block {_blockIdx}", FilePath);
            FileBounds.RequireLengthFits(uncompSize, MergeBlockBytes, $"Block {_blockIdx} uncompressed", FilePath);

            byte[]  comp   = ArrayPool<byte>.Shared.Rent((int)compSize);
            byte[]? rawBuf = null;
            try
            {
                _fs.ReadExactly(comp, 0, (int)compSize);
                int rawLen = LZ4Pickler.UnpickledSize(comp.AsSpan(0, (int)compSize));
                if (rawLen is < 0 or > MaxBlockBytes)
                    throw new InvalidDataException($"A block decompresses to {rawLen} bytes in {FilePath}");
                rawBuf = ArrayPool<byte>.Shared.Rent(rawLen);
                LZ4Pickler.Unpickle(comp.AsSpan(0, (int)compSize), rawBuf.AsSpan(0, rawLen));
                DecodeBlockInto(rawBuf.AsMemory(0, rawLen), _version, SpanFilter.MatchAll, _block);
            }
            catch (OutOfMemoryException ex)
            {
                throw OutOfMemoryReading(_blockIdx, compSize, ex);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(comp);
                if (rawBuf is not null) ArrayPool<byte>.Shared.Return(rawBuf);
            }

            _blockIdx++;
            // An empty block is legal on disk (a zero-count array); the loop in MoveNext reads past it.
            return true;
        }

        public void Dispose()
        {
            _block.Clear();
            _br.Dispose();
            _fs.Dispose();
        }
    }

    // ── Streaming block reader (search path) ───────────────────────────────────

    /// <summary>
    /// Walks the span blocks of a <c>.trc</c> in file order, yielding only the records that
    /// satisfy <paramref name="filter"/> and holding at most ONE block's survivors at a time.
    ///
    /// <para>Synchronous on purpose: there is no I/O here that is not a buffered
    /// <c>FileStream</c> read, and a sync iterator is what lets the file handle, the block
    /// buffers and the current block's records live in one scope that is released the moment
    /// the caller stops enumerating — <c>await using</c> on the async iterator above disposes
    /// this one.</para>
    ///
    /// <para>The decode cannot be pushed all the way down to one record at a time:
    /// <c>MessagePackReader</c> is a ref struct and cannot survive a <c>yield return</c>. One
    /// block is the floor, and one block is 4096 spans.</para>
    /// </summary>
    /// <param name="allowedBlocks">
    /// When non-null, only blocks whose 0-based index is in this set are decompressed —
    /// exactly as before; the others are seeked past without an LZ4 or msgpack touch.
    /// </param>
    private static IEnumerable<SpanRecord> StreamMatchingSpans(
        string         filePath,
        HashSet<uint>? allowedBlocks,
        SpanFilter     filter,
        CancellationToken ct)
    {
        using var fs = OpenRead(filePath);
        using var br = new BinaryReader(fs);

        br.ReadUInt32(); // magic
        ushort version = br.ReadUInt16();
        br.ReadUInt32(); // spanCount — deliberately unused: nothing here is sized by it any more
        long minNano = br.ReadInt64();
        br.ReadInt64();  // maxNano
        byte flags = br.ReadByte();

        var (traceIdxOffset, _, _) = ReadFooter(fs, br, version);

        // A WINDOW NEED NOT READ THE WHOLE FILE — WHEN THE FILE SAYS ITS ORDER CAN BE TRUSTED.
        // Spans are written in start order, so the blocks of a segment cover ascending, abutting
        // ranges, and a window that starts inside the file has nothing to find in the blocks before
        // the one it starts in, nor in any block after one that already ran past its end. That is
        // worth nothing on a four-minute flush and most of the read on a merged segment of an hour
        // or more, which is what streaming compaction makes. ONLY ON THE FLAG: a writer that
        // checked the order of every span it wrote sets SortedByStartFlag — the streaming merge, and
        // since Д1 a flush — and a file without it is read whole, exactly as before.
        bool sorted = version >= 3 && (flags & SpanWriter.SortedByStartFlag) != 0;
        long firstOffset = 27;   // right after the header
        uint blockIdx    = 0;
        if (sorted && filter.FromNano > minNano)
            (firstOffset, blockIdx) = FirstBlockReaching(fs, filePath, traceIdxOffset, filter.FromNano);
        fs.Seek(firstOffset, SeekOrigin.Begin);

        // The one buffer this walk keeps. Cleared — not reallocated — per block, so its
        // backing array settles at the largest single block's match count and stays there.
        var batch = new List<SpanRecord>(1024);

        while (fs.Position < traceIdxOffset)
        {
            ct.ThrowIfCancellationRequested();

            uint uncompSize = br.ReadUInt32();
            uint compSize   = br.ReadUInt32();

            // BEFORE THE FORK, NOT AFTER IT — see the twin loop above for the argument in full.
            // The skip is not the cheap path here, it is the MAIN path: `allowedBlocks` is what the
            // bloom filter produces, so on a selective TraceQL search almost every block goes past
            // the seek and almost none go past the read. A bound that only stands on the read path
            // is therefore a bound on the rare case; the filtered search this whole index exists
            // for ran unchecked.
            //
            // AGAINST THE FILE, NOT AGAINST A CONSTANT. MaxBlockBytes stopped a garbage prefix from
            // asking for gigabytes; it did nothing about a 3.5 KB file asking for 64 MB, which one
            // flipped byte inside a real compSize produces. This shape sits on the trace lookup, the
            // detail view and the SSE list, and GetTraceAsync fans it eight ways — half a gigabyte
            // from one click on the 512 MB box this branch exists to keep alive. The bytes actually
            // left in the file are the bound the file cannot forge.
            FileBounds.RequireLengthFits(compSize, fs.Length - fs.Position, $"Block {blockIdx}", filePath);

            if (allowedBlocks is not null && !allowedBlocks.Contains(blockIdx))
            {
                // Skip decompression + deserialization — pure seek, O(1).
                // Safe for v3 too: the Δts chain restarts on every block.
                fs.Seek(compSize, SeekOrigin.Current);
                blockIdx++;
                continue;
            }

            // Stays on the read path: nothing on disk bounds what a payload decompresses to, so this
            // one needs the constant — and a block nobody decompresses cannot spend that memory.
            FileBounds.RequireLengthFits(uncompSize, MaxBlockBytes, $"Block {blockIdx} uncompressed", filePath);

            // Cleared BEFORE the decode, so the previous block's records are unrooted while
            // this one is being built rather than on top of it.
            batch.Clear();

            // Pooled compressed + decompressed block buffers — every decoded value is
            // copied out by the span deserialisers, so nothing outlives the loop turn.
            byte[]  comp   = ArrayPool<byte>.Shared.Rent((int)compSize);
            byte[]? rawBuf = null;
            long    lastTs;
            try
            {
                fs.ReadExactly(comp, 0, (int)compSize);
                int rawLen = LZ4Pickler.UnpickledSize(comp.AsSpan(0, (int)compSize));
                if (rawLen > MaxBlockBytes)
                    throw new InvalidDataException(
                        $"Block {blockIdx} decompresses to {rawLen} bytes in {filePath}");

                rawBuf = ArrayPool<byte>.Shared.Rent(rawLen);
                LZ4Pickler.Unpickle(comp.AsSpan(0, (int)compSize), rawBuf.AsSpan(0, rawLen));
                lastTs = DecodeBlockInto(rawBuf.AsMemory(0, rawLen), version, filter, batch);
                _searchBlockDecodedForTest?.Invoke(blockIdx);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(comp);
                if (rawBuf is not null) ArrayPool<byte>.Shared.Return(rawBuf);
            }

            // Yielded outside the buffer scope: the pooled arrays are back in the pool before
            // the caller is given anything, so a caller that suspends here holds one block's
            // RECORDS and no block BUFFERS.
            foreach (var s in batch)
            {
                ct.ThrowIfCancellationRequested();
                yield return s;
            }

            blockIdx++;

            // Past the window's end: every later block starts at or after this one's last span.
            if (sorted && lastTs > filter.ToNano) yield break;
        }
    }

    /// <summary>
    /// Test seam: called with the index of every block a search DECODES (not the ones it seeks past).
    /// Process-wide, like the other reader seams; never assigned in production.
    /// </summary>
    internal static Action<uint>? _searchBlockDecodedForTest;

    /// <summary>
    /// Where a window that starts at <paramref name="fromNano"/> has to start reading a segment whose
    /// spans are in start order across blocks (see <see cref="SpanWriter.SortedByStartFlag"/>): the
    /// LAST block whose first span starts strictly before <paramref name="fromNano"/>. Strictly,
    /// because spans with equal starts can straddle a block boundary: the block before one that starts
    /// exactly AT the window may end with spans at that instant too.
    ///
    /// <para>The block headers are walked with positional reads (eight bytes each, no buffer churn),
    /// then a binary search decompresses at most ⌈log₂ blocks⌉ of them to read one timestamp each —
    /// six blocks for a quarter-million-span segment, against all sixty-two.</para>
    /// </summary>
    private static (long Offset, uint Block) FirstBlockReaching(FileStream fs, string filePath, long blocksEnd, long fromNano)
    {
        var handle = fs.SafeFileHandle;
        Span<byte> head = stackalloc byte[8];
        var offsets = new List<long>(64);
        long pos = 27;
        while (pos < blocksEnd)
        {
            if (RandomAccess.Read(handle, head, pos) != head.Length)
                throw new EndOfStreamException($"Block {offsets.Count} header is cut short in {filePath}");
            uint comp = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
            FileBounds.RequireLengthFits(comp, blocksEnd - pos - head.Length, $"Block {offsets.Count}", filePath);
            offsets.Add(pos);
            pos += head.Length + comp;
        }
        if (offsets.Count <= 2) return (27, 0);

        // Block 0 starts at the header's minimum, which the caller has already found below the window.
        int lo = 0, hi = offsets.Count - 1;
        while (lo < hi)
        {
            int mid = (int)(((uint)lo + (uint)hi + 1) >> 1);
            if (FirstStartOf(handle, offsets[mid], filePath) < fromNano) lo = mid;
            else                                                         hi = mid - 1;
        }
        return (offsets[lo], (uint)lo);
    }

    /// <summary>The start time of a block's first span — its one absolute timestamp.</summary>
    private static long FirstStartOf(Microsoft.Win32.SafeHandles.SafeFileHandle handle, long offset, string filePath)
    {
        Span<byte> head = stackalloc byte[8];
        if (RandomAccess.Read(handle, head, offset) != head.Length)
            throw new EndOfStreamException($"A block header is cut short in {filePath}");
        uint compSize = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
        FileBounds.RequireLengthFits(compSize, MaxBlockBytes, "Block", filePath);

        byte[]  comp   = ArrayPool<byte>.Shared.Rent((int)compSize);
        byte[]? rawBuf = null;
        try
        {
            if (RandomAccess.Read(handle, comp.AsSpan(0, (int)compSize), offset + head.Length) != compSize)
                throw new EndOfStreamException($"A block is cut short in {filePath}");
            int rawLen = LZ4Pickler.UnpickledSize(comp.AsSpan(0, (int)compSize));
            if (rawLen is < 0 or > MaxBlockBytes)
                throw new InvalidDataException($"A block decompresses to {rawLen} bytes in {filePath}");
            rawBuf = ArrayPool<byte>.Shared.Rent(rawLen);
            LZ4Pickler.Unpickle(comp.AsSpan(0, (int)compSize), rawBuf.AsSpan(0, rawLen));

            var r = new MessagePackReader(rawBuf.AsMemory(0, rawLen));
            if (r.ReadArrayHeader() == 0) return long.MaxValue;   // an empty block holds nothing to start before anything
            r.ReadArrayHeader();
            r.Skip();                                              // trace id
            r.Skip();                                              // span id
            r.Skip();                                              // parent id or nil
            return r.ReadInt64();                                  // the block's first Δts is absolute
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(comp);
            if (rawBuf is not null) ArrayPool<byte>.Shared.Return(rawBuf);
        }
    }

    /// <summary>
    /// Decodes one decompressed block, appending the records that pass <paramref name="filter"/>
    /// to <paramref name="into"/>. Rejected spans are still fully CONSUMED — the Δts chain and
    /// the msgpack cursor both run through them — they are just never built.
    /// </summary>
    /// <returns>The start time of the block's last span (v3+), or <see cref="long.MinValue"/> when it
    /// has none or the format does not chain timestamps.</returns>
    private static long DecodeBlockInto(
        ReadOnlyMemory<byte> raw, ushort version, in SpanFilter filter, List<SpanRecord> into)
    {
        var reader = new MessagePackReader(raw);
        int cnt    = reader.ReadArrayHeader();
        if (cnt > 50_000) // same per-block sanity bound ReadAll enforces
            throw new InvalidDataException($"Block contains too many spans: {cnt}");

        long prevTs = 0;
        for (int i = 0; i < cnt; i++)
        {
            var rec = version >= 3
                ? DeserializeSpanV3(ref reader, i == 0, ref prevTs, filter)
                : DeserializeSpan(ref reader, filter);
            if (rec is not null) into.Add(rec);
        }
        return version >= 3 && cnt > 0 ? prevTs : long.MinValue;
    }

    // ── Index readers ──────────────────────────────────────────────────────────

    /// <summary>
    /// The segment's ENTIRE trace index: every trace it holds and where. For the backfill, which
    /// builds a <c>.tix</c> for a segment written before the index existed.
    ///
    /// <para>This is the expensive read the index exists to abolish — the whole index block, read
    /// and inflated — and doing it here is the point rather than an oversight: paid ONCE per
    /// segment, in the background, it stops being paid on every lookup of every trace for the rest
    /// of that segment's life. Only v3 segments carry an index this can read; v2 returns empty and
    /// the segment simply stays uncovered until compaction migrates it.</para>
    /// </summary>
    /// <summary>Test hook: the same map, so a test can compare v3's index with v4's scan.</summary>
    internal static Dictionary<TraceId, List<uint>>? ReadTraceIndexForTest(string filePath)
        => ReadTraceIndex(filePath);

    /// <summary>
    /// NULL MEANS "I CANNOT VOUCH FOR THIS", and it is not the same answer as an empty map.
    ///
    /// <para>Every walk in this file ends at <c>traceIdxOffset</c>, read from the footer. A footer
    /// torn by a crash between the block writes and the final fsync can hold an offset that is
    /// merely SMALLER than the truth — it still lands inside the file, still points at something
    /// that decodes, and the walk simply stops early. Nothing throws. The map that comes back looks
    /// perfectly well-formed and is missing every span past the truncation.</para>
    ///
    /// <para>That is harmless for a reader — a short answer is a slow answer, and the caller falls
    /// back to scanning — and it is NOT harmless for the backfill, which turns this map into a run
    /// and then claims COVERAGE for the segment. A covered segment is one the lookup is allowed to
    /// skip, so the missing spans stop being slow to find and start being absent.</para>
    ///
    /// <para>So the count is checked against the header's <c>spanCount</c>: exactly one index
    /// offset exists per span, and that number is written at the FRONT of the file, so the two
    /// agree or the file is not whole. The check lives here and not in <c>ReadFooter</c>
    /// deliberately — throwing there would reach the cold-tier scan, which reads a throwing footer
    /// as corruption and DELETES the segment. Losing the index costs speed; losing the segment
    /// costs the spans.</para>
    /// </summary>
    public static Dictionary<TraceId, List<uint>>? ReadTraceIndex(string filePath)
    {
        var  map    = new Dictionary<TraceId, List<uint>>();
        long placed = 0;

        using var fs = OpenRead(filePath);
        using var br = new BinaryReader(fs);

        fs.Seek(6, SeekOrigin.Begin);
        uint   headerSpanCount = br.ReadUInt32();
        ushort version         = ReadVersion(fs, br);
        if (version < 3) return map;

        // v4 carries no trace index of its own — that block is what v4 removed. The map is built
        // by walking the spans instead: one pass over the segment, which is what the backfill is
        // for and is why it runs one segment at a time in the background. This is also the path
        // that heals a v4 segment whose run was lost.
        if (version >= 4) return BuildTraceIndexByScan(filePath, headerSpanCount);

        var (traceIdxOffset, _, _) = ReadFooter(fs, br, version);
        fs.Seek(traceIdxOffset, SeekOrigin.Begin);

        uint uncompSize = br.ReadUInt32();
        uint compSize   = br.ReadUInt32();
        FileBounds.RequireLengthFits(compSize, fs.Length - fs.Position, "Trace index", filePath);
        FileBounds.RequireLengthFits(uncompSize, MaxBlockBytes, "Trace index uncompressed", filePath);

        byte[]  comp   = ArrayPool<byte>.Shared.Rent((int)compSize);
        byte[]? rawBuf = null;
        try
        {
            fs.ReadExactly(comp, 0, (int)compSize);
            int rawLen = LZ4Pickler.UnpickledSize(comp.AsSpan(0, (int)compSize));
            if (rawLen > MaxBlockBytes)
                throw new InvalidDataException($"Trace index decompresses to {rawLen} bytes in {filePath}");

            rawBuf = ArrayPool<byte>.Shared.Rent(rawLen);
            LZ4Pickler.Unpickle(comp.AsSpan(0, (int)compSize), rawBuf.AsSpan(0, rawLen));
            ReadOnlySpan<byte> raw = rawBuf.AsSpan(0, rawLen);

            int pos = 0;
            uint traceCount = BinaryPrimitives.ReadUInt32LittleEndian(raw[pos..]); pos += 4;
            // A trace costs 16 bytes of id plus a 4-byte count at the very least, so the block
            // cannot honestly describe more than it has room for.
            FileBounds.RequireCountFits(traceCount, raw.Length - pos, 20, "Trace index", filePath);

            for (uint i = 0; i < traceCount; i++)
            {
                var candidate = TraceId.Parse(raw.Slice(pos, 16)); pos += 16;
                uint offsetCnt = BinaryPrimitives.ReadUInt32LittleEndian(raw[pos..]); pos += 4;
                FileBounds.RequireCountFits(offsetCnt, raw.Length - pos, 4, "Trace index", filePath);

                var offsets = new List<uint>(FileBounds.PreallocFor(offsetCnt, sizeof(uint)));
                for (uint j = 0; j < offsetCnt; j++)
                {
                    offsets.Add(BinaryPrimitives.ReadUInt32LittleEndian(raw[pos..]));
                    pos += 4;
                }
                // A trace id repeated in one index is not expected, but merging rather than
                // overwriting is the only version that cannot lose spans if it ever happens.
                if (map.TryGetValue(candidate, out var already)) already.AddRange(offsets);
                else map[candidate] = offsets;
                placed += offsetCnt;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(comp);
            if (rawBuf is not null) ArrayPool<byte>.Shared.Return(rawBuf);
        }

        return placed == headerSpanCount ? map : null;
    }

    /// <summary>
    /// Every trace in the segment and where, built by decoding every span block.
    ///
    /// <para>The expensive way, and the only way for a v4 segment: it has no trace index to read.
    /// Used by the backfill, which pays it once per segment, and as the recovery path when a v4
    /// segment's run is missing — the run gets rebuilt from exactly this, so the degraded state
    /// heals rather than persisting.</para>
    /// </summary>
    private static Dictionary<TraceId, List<uint>>? BuildTraceIndexByScan(string filePath, uint expectedSpans)
    {
        var map = new Dictionary<TraceId, List<uint>>();
        uint offset = 0;
        foreach (var (traceId, _) in EnumerateTraceIdsInOrder(filePath))
        {
            if (!map.TryGetValue(traceId, out var list)) map[traceId] = list = new List<uint>(4);
            list.Add(offset);
            offset++;
        }
        // This walk ends at traceIdxOffset like every other one, so a truncated footer offset ends
        // it early and silently. See ReadTraceIndex for why that must not turn into coverage.
        return offset == expectedSpans ? map : null;
    }

    /// <summary>
    /// The trace id of every span, in file order — which is to say indexed by the same global
    /// offsets the trace index used to record.
    ///
    /// <para>Decodes the blocks and reads nothing but the id out of each span, so a scan costs the
    /// decompression and none of the string, attribute or record building a full read would.</para>
    /// </summary>
    private static IEnumerable<(TraceId TraceId, uint Offset)> EnumerateTraceIdsInOrder(string filePath)
    {
        using var fs = OpenRead(filePath);
        using var br = new BinaryReader(fs);

        br.ReadUInt32();                 // magic
        ushort version = br.ReadUInt16();
        br.ReadUInt32();                 // spanCount
        br.ReadInt64();                  // minNano
        br.ReadInt64();                  // maxNano
        br.ReadByte();                   // flags

        var (traceIdxOffset, _, _) = ReadFooter(fs, br, version);
        fs.Seek(27, SeekOrigin.Begin);

        uint offset = 0;
        while (fs.Position < traceIdxOffset)
        {
            uint uncompSize = br.ReadUInt32();
            uint compSize   = br.ReadUInt32();
            FileBounds.RequireLengthFits(compSize, fs.Length - fs.Position, "Block", filePath);
            FileBounds.RequireLengthFits(uncompSize, MaxBlockBytes, "Block uncompressed", filePath);

            byte[]  comp   = ArrayPool<byte>.Shared.Rent((int)compSize);
            byte[]? rawBuf = null;
            List<TraceId> ids;
            try
            {
                fs.ReadExactly(comp, 0, (int)compSize);
                int rawLen = LZ4Pickler.UnpickledSize(comp.AsSpan(0, (int)compSize));
                if (rawLen > MaxBlockBytes)
                    throw new InvalidDataException($"Block decompresses to {rawLen} bytes in {filePath}");

                rawBuf = ArrayPool<byte>.Shared.Rent(rawLen);
                LZ4Pickler.Unpickle(comp.AsSpan(0, (int)compSize), rawBuf.AsSpan(0, rawLen));

                var reader = new MessagePackReader(rawBuf.AsMemory(0, rawLen));
                int cnt    = reader.ReadArrayHeader();
                if (cnt > 50_000)
                    throw new InvalidDataException($"Block contains too many spans: {cnt} in {filePath}");

                ids = new List<TraceId>(FileBounds.PreallocFor(cnt, 16));
                long prevTs = 0;
                for (int i = 0; i < cnt; i++)
                {
                    // THE ID, AND NOTHING ELSE BUILT. Deserialising here materialised the
                    // whole segment to answer a one-span question — measured at 81.45 MB
                    // against the 80.94 MB of reading the entire file.
                    ids.Add(version >= 3
                        ? ReadTraceIdAndSkipV3(ref reader, i == 0, ref prevTs)
                        : DeserializeSpan(ref reader, SpanFilter.MatchAll)?.TraceId ?? default);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(comp);
                if (rawBuf is not null) ArrayPool<byte>.Shared.Return(rawBuf);
            }

            foreach (var id in ids) yield return (id, offset++);
        }
    }

    private static List<uint> ReadTraceOffsets(string filePath, TraceId traceId)
    {
        using var fs = OpenRead(filePath);
        using var br = new BinaryReader(fs);

        ushort version = ReadVersion(fs, br);
        {
            if (version >= 4)
            {
                // A v4 SEGMENT REACHING HERE IS THE DEGRADED PATH, and it has to be slow rather
                // than wrong. v4 dropped the per-segment trace index — 38% of the file — because
                // the trace-id index answers the same question globally; a lookup only lands here
                // when that index could not (no run, an unopenable one, coverage withdrawn). The
                // spans themselves still carry their trace ids, so the answer is recoverable by
                // scanning, and the backfill rebuilds the run from the same scan afterwards, so
                // this state heals instead of persisting.
                // ONE OPEN, NOT TWO. This used to probe the version through its own FileStream and
                // then reopen — 64 KB of buffer each, per segment, fanned out across every
                // uncovered segment of a still-migrating install.
                var found = new List<uint>(4);
                foreach (var (id, offset) in EnumerateTraceIdsInOrder(filePath))
                    if (id.Equals(traceId)) found.Add(offset);
                return found;
            }
        }

        var (traceIdxOffset, _, _) = ReadFooter(fs, br, version);
        fs.Seek(traceIdxOffset, SeekOrigin.Begin);

        if (version >= 3)
        {
            // v3: the index is one LZ4 block — decompress, then scan.
            uint uncompSize = br.ReadUInt32();
            uint compSize   = br.ReadUInt32();

            // THE SAME LENGTH TEST THE BLOCK READERS DO, at the one call site the rationale for
            // MaxBlockBytes had not been applied to. Both Rents below take a length straight out
            // of the file, and its stated job is to stop a garbage length prefix being handed to
            // ArrayPool.Rent. What made this one easy to miss is that it DEGRADES rather than
            // crashes: a compSize past int.MaxValue casts negative and Rent throws
            // ArgumentOutOfRange, which the engine catches and logs as a skipped segment. The
            // values in between are the problem — a corrupt prefix of a few hundred MB is a
            // few hundred MB actually rented, per lookup, on a box the rest of this file exists
            // to keep inside one block.
            // AGAINST THE FILE, NOT AGAINST A CONSTANT. MaxBlockBytes stopped a garbage prefix from
            // asking for gigabytes; it did nothing about a 3.5 KB file asking for 64 MB, which one
            // flipped byte inside a real compSize produces. This shape sits on the trace lookup, the
            // detail view and the SSE list, and GetTraceAsync fans it eight ways — half a gigabyte
            // from one click on the 512 MB box this branch exists to keep alive. The bytes actually
            // left in the file are the bound the file cannot forge; the uncompressed size still
            // needs the constant, because nothing on disk bounds what a payload decompresses to.
            FileBounds.RequireLengthFits(compSize, fs.Length - fs.Position, $"Trace index", filePath);
            FileBounds.RequireLengthFits(uncompSize, MaxBlockBytes, $"Trace index" + " uncompressed", filePath);

            // Pooled on both sides of the decompress. This runs once per file on EVERY
            // trace lookup, and both arrays are index-of-the-whole-file sized (hundreds
            // of KB — straight into the LOH). The previous ReadBytes+Unpickle pair
            // allocated both fresh each call: ~470 MB of LOH churn in a 7-minute
            // allocation trace, and the fragmentation that kept forcing compacting GCs.
            byte[]  comp   = ArrayPool<byte>.Shared.Rent((int)compSize);
            byte[]? rawBuf = null;
            try
            {
                fs.ReadExactly(comp, 0, (int)compSize);
                int rawLen = LZ4Pickler.UnpickledSize(comp.AsSpan(0, (int)compSize));

                // The length INSIDE the compressed payload, which the test above never saw: LZ4's
                // header carries the decompressed size, so a short, well-formed block can still
                // ask for gigabytes. Same bound, same reason.
                if (rawLen > MaxBlockBytes)
                    throw new InvalidDataException(
                        $"Trace index decompresses to {rawLen} bytes in {filePath}");

                rawBuf = ArrayPool<byte>.Shared.Rent(rawLen);
                LZ4Pickler.Unpickle(comp.AsSpan(0, (int)compSize), rawBuf.AsSpan(0, rawLen));
                ReadOnlySpan<byte> raw = rawBuf.AsSpan(0, rawLen);

                int pos = 0;
                uint traceCount = BinaryPrimitives.ReadUInt32LittleEndian(raw[pos..]); pos += 4;
                for (uint i = 0; i < traceCount; i++)
                {
                    var candidate = TraceId.Parse(raw.Slice(pos, 16)); pos += 16;
                    uint offsetCnt = BinaryPrimitives.ReadUInt32LittleEndian(raw[pos..]); pos += 4;

                    // THE FOURTH LENGTH IN THIS BLOCK, AND THE ONLY ONE WITHOUT A BOUND. The three
                    // above are ArrayPool.Rent arguments and each got a MaxBlockBytes guard and a
                    // test; this one is a List<uint> CAPACITY four lines later, which is not a Rent
                    // and so was not looked at — although it is read out of the same untrusted
                    // block, on the path that runs FIRST on every single trace lookup. Measured on
                    // a 94-byte file with these four bytes overwritten: offsetCnt = 1 073 741 823
                    // allocated 4 295 035 576 bytes before failing, and 50 000 000 allocated
                    // 200 082 712 — on the 512 MB box the rest of this file exists to keep inside
                    // one block, from one click.
                    //
                    // The bound is exact and free, and the guards' own rationale already names it:
                    // every offset is four bytes of a payload that is itself capped at
                    // MaxBlockBytes, so a count past what is LEFT of this block describes a file
                    // that cannot exist. It also removes the int overflow in the skip below, where
                    // `(int)offsetCnt * 4` wraps negative for a large count.
                        FileBounds.RequireCountFits(offsetCnt, raw.Length - pos,
                            fileBytesPerElement: 4, "Trace index", filePath);

                    if (candidate.Equals(traceId))
                    {
                        var offsets = new List<uint>((int)offsetCnt);
                        for (uint j = 0; j < offsetCnt; j++)
                        {
                            offsets.Add(BinaryPrimitives.ReadUInt32LittleEndian(raw[pos..]));
                            pos += 4;
                        }
                        return offsets;
                    }
                    pos += (int)offsetCnt * 4;
                }
                return [];
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(comp);
                if (rawBuf is not null) ArrayPool<byte>.Shared.Return(rawBuf);
            }
        }

        uint count = br.ReadUInt32();
        var  idBuf = new byte[16];

        for (uint i = 0; i < count; i++)
        {
            br.Read(idBuf, 0, 16);
            var candidate  = TraceId.Parse(idBuf);
            uint offsetCnt = br.ReadUInt32();

            // The same count, in the uncompressed v2 index, bounded against the same evidence —
            // here the bytes left in the FILE rather than in a decompressed block. A v2 segment is
            // read by exactly the same lookup and would otherwise keep the hole open for every
            // install that has not finished migrating.
            long leftInFile = fs.Length - fs.Position;
            FileBounds.RequireCountFits(offsetCnt, leftInFile,
                fileBytesPerElement: 4, "Trace index", filePath);

            if (candidate.Equals(traceId))
            {
                var offsets = new List<uint>((int)offsetCnt);
                for (uint j = 0; j < offsetCnt; j++) offsets.Add(br.ReadUInt32());
                return offsets;
            }
            fs.Seek(offsetCnt * 4L, SeekOrigin.Current);
        }
        return [];
    }

    /// <summary>
    /// Blocks whose attribute bloom may satisfy every hint, or null when the file
    /// has no usable bloom index (v2 file / empty blooms) — null means "no skip".
    /// </summary>
    private static HashSet<uint>? BloomFilterBlocks(string filePath, IReadOnlyList<AttrHint> hints)
    {
        using var fs = OpenRead(filePath);
        using var br = new BinaryReader(fs);

        ushort version = ReadVersion(fs, br);
        if (version < 3) return null;
        var (_, svcIdxOffset, bloomIdxOffset) = ReadFooter(fs, br, version);
        // null here means "this file has no usable bloom index", which the caller treats as "skip
        // nothing" — the safe direction, and why this one may answer rather than throw. The offset
        // still has to be inside the file, because every bound below is measured from where it
        // lands: a torn offset makes "the bytes that remain" a number the file never limited.
        if (bloomIdxOffset <= 0 || bloomIdxOffset >= fs.Length) return null;

        // AND AFTER ITS NEIGHBOUR, for the reason the service index already documents. "Inside the
        // file" is not decidable enough: a small flip lands the offset back inside a section, where
        // a length prefix reads as a plausible block count and the bitsets that follow are
        // arbitrary bytes — so blocks fail the bloom that would have passed it, and an
        // attribute-filtered query answers fewer rows than an unfiltered one. Same silent shape as
        // the service index, one section over. The layout is fixed — trace index, service index,
        // bloom index, footer — so the ordering is a fact of the format, not a heuristic.
        if (bloomIdxOffset <= svcIdxOffset) return null;

        long footerAt = fs.Length - (version >= 3 ? 28 : 20);
        fs.Seek(bloomIdxOffset, SeekOrigin.Begin);

        // Pre-hash the hints for the LEGACY half now; the canonical hashes wait for the fingerprint
        // (see the section's two halves below) — which hash the bits were built with is only known
        // once the legacy slots have been read.
        //
        // A LEGACY bloom (pre-#86) hashed `value.ToString()` in the WRITER's culture and lowercased
        // with the WRITER host's casing; where a literal's text could have come out differently —
        // a number's text, or any character outside ASCII — its value probe degrades to the key
        // alone, which the old bloom holds exactly. That costs those queries the value skip on old
        // segments until retention replaces them; it costs no query a row. See
        // SpanBloom.LegacyValueProbeIsExact.
        int nHints = Math.Min(hints.Count, 16);
        Span<ulong> legacy = stackalloc ulong[16];
        for (int i = 0; i < nHints; i++)
        {
            var h = hints[i];
            legacy[i] = h.LowerValue is not null && SpanBloom.LegacyValueProbeIsExact(h.LowerValue)
                ? SpanBloom.LegacyHashKeyValue(h.Key, h.LowerValue)
                : SpanBloom.LegacyHashKey(h.Key);
        }

        // BOUNDED BY THE BYTES THAT COULD HOLD IT. This runs on every TraceQL query carrying an
        // attribute hint — that is, on { .db.system = "mssql" }, the query this branch exists for —
        // and a HashSet<uint> of capacity N costs 16N bytes, so one flipped high byte turning 12
        // into 0x4000000C asks for about seventeen gigabytes. Each block writes at least its own
        // four-byte length, so more blocks than a quarter of what is left is a torn count.
        // FOUR BYTES ON DISK, ABOUT SIXTEEN IN A HashSet<uint> — which is why the bound takes both
        // and uses the larger. Dividing the remaining bytes by four permitted four times the file:
        // measured at 5.17x on a 361 KB segment whose bloom offset was torn to a value still inside
        // the file, so the offset check above cannot see it.
        uint blockCount = br.ReadUInt32();
        FileBounds.RequireCountFits(blockCount, fs.Length - fs.Position,
            fileBytesPerElement: 4, "Bloom index", filePath);

        var allowed = new HashSet<uint>(FileBounds.PreallocFor(blockCount, heapBytesPerElement: 16));
        bool legacySlotsEmpty = ProbeBlooms(br, fs, blockCount, legacy[..nHints], allowed, filePath);

        // THE SECTION HAS AN EXACT END, and it is the check the offset cannot forge. The bloom
        // index is the last thing before the footer, so a parse that started in the right place
        // finishes exactly there; one that started 32 bytes early finishes 32 bytes early, however
        // plausible every field it read looked on the way. Null, not a throw: "I cannot tell you
        // which blocks" costs a full scan of the segment, and this method's whole contract is that
        // losing the index costs speed, never rows.
        //
        // Ending there after the legacy slots is a segment written before #86: its blooms ARE the
        // slots, probed above with the legacy hashes.
        if (fs.Position == footerAt) return allowed;

        // THE CANONICAL HALF (#86): every legacy slot empty, then the marker and the fingerprint of
        // the fold table that built the bits, then one bloom per block, and then — exactly — the
        // footer. Anything else is a section this build did not write, and the answer is the same
        // null as any other unrecognised index.
        if (!legacySlotsEmpty || footerAt - fs.Position < 12) return null;
        if (br.ReadUInt32() != SpanBloom.CanonicalMarker) return null;

        // A value probe is trusted only where the segment's fold and this host's comparer both
        // agree with this build's table; otherwise the hint probes its key alone. See
        // SpanBloom.CanonicalValueProbeIsExact and SpanBloomFold.
        bool sameFold = br.ReadUInt64() == SpanBloomFold.Fingerprint;
        Span<ulong> canonical = stackalloc ulong[16];
        for (int i = 0; i < nHints; i++)
        {
            var h = hints[i];
            canonical[i] = h.LowerValue is not null && SpanBloom.CanonicalValueProbeIsExact(h.LowerValue, sameFold)
                ? SpanBloom.HashKeyValue(h.Key, h.LowerValue)
                : SpanBloom.HashKey(h.Key);
        }

        allowed.Clear();
        ProbeBlooms(br, fs, blockCount, canonical[..nHints], allowed, filePath);
        if (fs.Position != footerAt) return null;
        return allowed;
    }

    /// <summary>
    /// One run of <paramref name="blockCount"/> per-block bitsets: adds every block whose bloom may
    /// contain all of <paramref name="hashes"/>, and says whether every bitset was empty.
    /// </summary>
    private static bool ProbeBlooms(BinaryReader br, FileStream fs, uint blockCount,
                                    ReadOnlySpan<ulong> hashes, HashSet<uint> allowed, string filePath)
    {
        bool allEmpty = true;
        for (uint b = 0; b < blockCount; b++)
        {
            uint len = br.ReadUInt32();
            FileBounds.RequireLengthFits(len, fs.Length - fs.Position, $"Bloom bitset for block {b}", filePath);
            if (len != 0) allEmpty = false;
            var bitset = len > 0 ? br.ReadBytes((int)len) : [];
            bool pass = true;
            for (int i = 0; i < hashes.Length && pass; i++)
                pass = SpanBloom.MayContain(bitset, hashes[i]);
            if (pass) allowed.Add(b);
        }
        return allEmpty;
    }

    /// <returns>0-based block indices containing at least one span from <paramref name="serviceName"/>.</returns>
    private static HashSet<uint>? ReadServiceBlockIndices(string filePath, string serviceName)
    {
        using var fs = OpenRead(filePath);
        using var br = new BinaryReader(fs);

        ushort version = ReadVersion(fs, br);
        var (traceIdxOffset, svcIdxOffset, bloomIdxOffset) = ReadFooter(fs, br, version);

        // WHERE IT MUST BE, NOT MERELY SOMEWHERE IN THE FILE. The footer names all three section
        // offsets and the format lays them out in order, so the service index has to start after
        // the trace index and end before the bloom index. "Inside the file" was the only test, and
        // it lets a torn offset land in the span blocks — where four bytes of compressed payload
        // read as a plausible service count and a name that matches nothing, producing an EMPTY
        // allowed-block set. The caller reads that as "skip this segment", so a service-filtered
        // search answers zero spans while an unfiltered one answers all of them.
        //
        // Found when the v4 layout shifted the file: the same bit flip that used to land in dead
        // space started landing in a block. It was never a v3 property — only a v3 accident — and
        // the offsets around it are what make it decidable rather than lucky.
        // NULL, NOT A THROW: the caller reads null as "I cannot tell you which blocks" and opens
        // all of them. Losing the index costs SPEED, never rows — the same contract the
        // not-found case below states. A throw would retire the segment from this search and
        // answer a service-filtered query with zero spans, which is the quiet loss this whole
        // method is written to avoid.
        if (svcIdxOffset <= traceIdxOffset || (bloomIdxOffset > 0 && svcIdxOffset >= bloomIdxOffset))
            return null;

        // THROWN, NOT ANSWERED WITH AN EMPTY SET, and the difference is the whole finding. An empty
        // set here does NOT mean "no service index"; the caller reads it as the list of blocks worth
        // opening, so [] means SKIP THE WHOLE SEGMENT. Returning it on a torn offset turned four
        // shapes of corruption — past EOF, at EOF, zero, negative — from loud exceptions that
        // reached the classifier and raised a banner into a service-filtered search that quietly
        // answered zero spans while an unfiltered one returned all forty. That is silent data loss
        // manufactured by a bounds check, which is worse than the unbounded read it replaced.
        //
        // The empty return in ReadServicesFromIndex is correct for the opposite reason: there it
        // means "I do not know which services are here" and the caller degrades openly, testing
        // Services.Length > 0 before it skips anything. Same literal, opposite meaning, one file.
        if (svcIdxOffset <= 0 || svcIdxOffset >= fs.Length)
            throw new InvalidDataException(
                $"Service index offset {svcIdxOffset} is outside {filePath} ({fs.Length} bytes)");
        fs.Seek(svcIdxOffset, SeekOrigin.Begin);

        // Same rule as the bloom index: a service costs at least six bytes here (its length prefix
        // and its block count), and a block index costs four.
        uint svcCount = br.ReadUInt32();
        FileBounds.RequireCountFits(svcCount, fs.Length - fs.Position,
            fileBytesPerElement: 6, "Service index", filePath);

        HashSet<uint>? found = null;
        for (uint i = 0; i < svcCount; i++)
        {
            ushort nameLen = br.ReadUInt16();
            var    name    = Encoding.UTF8.GetString(br.ReadBytes(nameLen));
            uint   blkCnt  = br.ReadUInt32();
            // Same asymmetry as the bloom index: the set costs far more than the four bytes each
            // index occupies on disk.
            FileBounds.RequireCountFits(blkCnt, fs.Length - fs.Position,
                fileBytesPerElement: 4, $"Service '{name}'", filePath);

            if (name.Equals(serviceName, StringComparison.OrdinalIgnoreCase))
            {
                found = new HashSet<uint>(FileBounds.PreallocFor(blkCnt, heapBytesPerElement: 16));
                for (uint b = 0; b < blkCnt; b++) found.Add(br.ReadUInt32());
                continue;   // keep parsing: the answer is only trustworthy if the WHOLE index parses
            }
            fs.Seek(blkCnt * 4L, SeekOrigin.Current);
        }

        // THE SECTION HAS AN EXACT END, AND THAT IS THE CHECK THE OFFSET CANNOT FORGE. The footer
        // says the bloom index begins at bloomIdxOffset, and the service index runs up to it with
        // nothing in between — so a parse that starts at the right place finishes exactly there.
        // One that starts 32 bytes early finishes 32 bytes early, however plausible every field it
        // read looked on the way.
        //
        // This is what the earlier "is it inside the file" test could not do. A small flip lands
        // back inside the section, mid-record, where a length prefix reads as a name, the real
        // service name sits a few bytes further on and MATCHES, and its block count reads as zero —
        // an empty allowed-block set, which the caller takes as "skip this segment". Measured with
        // flip 32 under the v4 layout: unfiltered 100 spans, service-filtered 0, no fault raised.
        if (bloomIdxOffset > 0 && fs.Position != bloomIdxOffset) return null;

        if (found is not null) return found;

        // NOT FOUND IS NOT ABSENCE, and the empty set said both. A one-bit flip of the index offset
        // that lands INSIDE the file is quiet by construction: the read succeeds, a small service
        // count comes back, no name matches, and an empty set told the caller "no block here holds
        // this service" — a positive statement about the data, made from a number the file no
        // longer agrees with. Measured: 2 of the 40 single-bit flips of this field (real=90762,
        // ^16, ^32) answered a service-filtered search with zero spans, Unreadable=False, over a
        // hundred the unfiltered search returned.
        //
        // Null is the honest answer, and it costs nothing on healthy data: a segment that really
        // lacks the service is dropped one level up, where the engine tests SpanSegmentInfo.Services
        // (TraceStorageEngine:1038, :2077). Reaching this method at all means the service is
        // believed present or unknown — so failing to find it here is evidence about the INDEX, and
        // the index is an optimisation. Skipping nothing is slower and completely correct, which is
        // the same trade ReadServicesFromIndex and BloomFilterBlocks already make.
        return null;
    }

    /// <summary>
    /// The service names a segment declares, or an EMPTY LIST if the index cannot be believed.
    ///
    /// <para>Empty rather than an exception, and that is the whole point of this method's shape.
    /// It is called from <see cref="ReadSegmentInfo"/>, which runs for every .trc at startup —
    /// and whose caller answers ANY throw with <c>DeleteSegmentFiles(file)</c>. So a torn
    /// four-byte count here used to cost two things at once: 1 600 074 528 bytes allocated by
    /// <c>new string[count]</c> from a 517-byte file, measured, and then the destruction of a
    /// perfectly readable segment along with its .stats, .svcgraph and .tracesum.</para>
    ///
    /// <para>Neither is necessary. This index is an OPTIMISATION — it lets a search skip segments
    /// and blocks that cannot hold the service it wants. Without it every block is read, which is
    /// slower and completely correct. Degrading to "I do not know which services are in here" is
    /// therefore the honest answer to a damaged index, and the spans behind it stay queryable.
    /// <c>SpanSegmentInfo.Services</c> is already documented as advisory: an empty array means no
    /// segment-level service skip, never "this segment has no services".</para>
    /// </summary>
    private static string[] ReadServicesFromIndex(FileStream fs, BinaryReader br, long svcIdxOffset)
    {
        try
        {
            if (svcIdxOffset <= 0 || svcIdxOffset >= fs.Length) return [];
            fs.Seek(svcIdxOffset, SeekOrigin.Begin);

            // A service costs at least six bytes here: a two-byte name length and a four-byte
            // block count. More than that many is a number no writer produced.
            uint count = br.ReadUInt32();
            if (count > FileBounds.MaxCountThatFits(fs.Length - fs.Position, 6)) return [];

            var services = new string[count];
            for (uint i = 0; i < count; i++)
            {
                ushort nameLen = br.ReadUInt16();
                if (nameLen > fs.Length - fs.Position) return [];
                services[i] = Encoding.UTF8.GetString(br.ReadBytes(nameLen));

                uint blkCnt = br.ReadUInt32();
                if (blkCnt > (fs.Length - fs.Position) / 4) return [];
                fs.Seek(blkCnt * 4L, SeekOrigin.Current);
            }
            return services;
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or InvalidDataException
                                      or ArgumentException or OutOfMemoryException)
        {
            return [];
        }
    }

    // ── Footer (v2: 20 bytes, v3: 28 bytes — extra bloom-index offset) ────────

    private static (long traceIdxOffset, long svcIdxOffset, long bloomIdxOffset) ReadFooter(
        FileStream fs, BinaryReader br, ushort version)
    {
        int size = version >= 3 ? 28 : 20;
        // A file too short to hold the 26-byte header AND this footer is torn bytes, and is named so
        // (#119 review F1): the seek below threw IOException on it ("the parameter is incorrect"),
        // which no classifier counts as content — the cold scan retried it and left the trace store
        // Degraded at every start over a file no restart can read.
        if (fs.Length < 26 + size)
            throw new InvalidDataException(
                $".trc {fs.Name} is {fs.Length} bytes — too short for its header and a {size}-byte footer; a torn file");
        fs.Seek(-size, SeekOrigin.End);
        long traceIdx = (long)br.ReadUInt64();
        long svcIdx   = (long)br.ReadUInt64();
        long bloomIdx = version >= 3 ? (long)br.ReadUInt64() : 0;
        uint magic    = br.ReadUInt32();
        if (magic != FooterMagic) throw new InvalidDataException($"Invalid .trc footer magic in {fs.Name}");
        return (traceIdx, svcIdx, bloomIdx);
    }

    /// <summary>Reads just the format version from the header of an open stream, restoring position.</summary>
    private static ushort ReadVersion(FileStream fs, BinaryReader br)
    {
        long pos = fs.Position;
        fs.Seek(4, SeekOrigin.Begin);
        ushort v = br.ReadUInt16();
        fs.Seek(pos, SeekOrigin.Begin);
        return v;
    }

    // ── Span deserialisation ───────────────────────────────────────────────────

    /// <summary>
    /// v3 positional span:
    /// [ tid, sid, pid|nil, Δts, dur, name, svc, kind, status, hsc, attrs|nil ].
    /// <paramref name="prevTs"/> carries the Δts chain across the block.
    ///
    /// <para>Returns null when <paramref name="filter"/> rejects the span. The reader is
    /// advanced past it either way — the Δts chain and the msgpack cursor are the block's,
    /// not the span's — but a rejected span's ATTRIBUTE MAP is skipped rather than decoded.
    /// It used to be decoded unconditionally, which is what made every span of an admitted
    /// block cost ~1.5 KB whether or not the search would ever look at it.</para>
    /// </summary>
    private static SpanRecord? DeserializeSpanV3(
        ref MessagePackReader r, bool first, ref long prevTs, in SpanFilter filter)
    {
        int n = r.ReadArrayHeader(); // 11 fields

        TraceId traceId = default;
        SpanId  spanId  = default;
        SpanId  parentId = default;

        var seq = r.ReadBytes();
        if (seq is { } tidSeq) { Span<byte> b = stackalloc byte[16]; CopyFixed(tidSeq, b); traceId = TraceId.Parse(b); }
        seq = r.ReadBytes();
        if (seq is { } sidSeq) { Span<byte> b = stackalloc byte[8]; CopyFixed(sidSeq, b); spanId = SpanId.Parse(b); }
        if (r.TryReadNil())
        {
            // root span — no parent
        }
        else
        {
            seq = r.ReadBytes();
            if (seq is { } pidSeq) { Span<byte> b = stackalloc byte[8]; CopyFixed(pidSeq, b); parentId = SpanId.Parse(b); }
        }

        long ts = first ? r.ReadInt64() : prevTs + r.ReadInt64();
        prevTs = ts;

        // NOT A ROOT, AND ONLY ROOTS ASKED FOR: turned away here, on the third field, before the
        // name and the service are read into strings — most spans of a trace are not its root.
        // The start is read first all the same: the next row's start is a delta from it.
        if (filter.RootOnly && !parentId.IsEmpty)
        {
            for (int i = 4; i < n; i++) r.Skip(); // dur, name, svc, kind, status, hsc, attrs, any appended
            return null;
        }

        long   dur    = r.ReadInt64();
        string name   = r.ReadString() ?? string.Empty;
        string svc    = r.ReadString() ?? string.Empty;
        var    kind   = (SpanKind)r.ReadByte();
        var    status = (SpanStatusCode)r.ReadByte();
        short  httpSC = r.ReadInt16();

        // Decided BEFORE the attribute map, which is the whole reason the map is the last
        // positional field. Everything the scalar predicate needs is already in hand.
        bool keep = filter.Matches(ts, dur, name, svc, status, httpSC);

        // THE MAP IS TAKEN AS BYTES, NOT AS A DICTIONARY. Inflating it here cost 1 749 B of
        // retained heap per span, which is what made ReadAll of one 50 000-span segment 83 MB and
        // a MaxSpansPerPass compaction 199 MB — for a merge that copies the attributes straight
        // back out again, and for TraceQL predicates that read one key. SpanRecord.Attributes
        // decodes on demand for the callers that really do want a map.
        ReadOnlyMemory<byte> attrBlob = default;
        if (r.TryReadNil())
        {
            // no attributes
        }
        else if (!keep)
        {
            // Rejected: step over the map whole. No copy, no keys, no boxed values.
            r.Skip();
        }
        else
        {
            // COPIED, NOT SLICED, and that is the reviewer's line: the block buffer these bytes
            // live in is ArrayPool-rented and returned as soon as the block is drained, so a slice
            // of it handed to a record that outlives the block is a use-after-return. 375 B against
            // 1 749 B is still 4,7x, and it is 4,7x that cannot alias a recycled buffer.
            var start = r.Position;
            r.Skip();
            attrBlob = System.Buffers.BuffersExtensions.ToArray(r.Sequence.Slice(start, r.Position));
        }

        // Consume any fields a future minor revision might append.
        for (int i = 11; i < n; i++) r.Skip();

        if (!keep) return null;

        return new SpanRecord
        {
            TraceId           = traceId,
            SpanId            = spanId,
            ParentSpanId      = parentId,
            StartTimeUnixNano = ts,
            DurationNanos     = dur,
            Name              = name,
            ServiceName       = svc,
            Kind              = kind,
            Status            = status,
            HttpStatusCode    = httpSC,
            AttributesBytes   = attrBlob,
        };
    }

    private static void CopyFixed(in System.Buffers.ReadOnlySequence<byte> seq, Span<byte> dest)
    {
        int pos = 0;
        foreach (var seg in seq)
        {
            int take = Math.Min(seg.Length, dest.Length - pos);
            if (take <= 0) break;
            seg.Span[..take].CopyTo(dest[pos..]);
            pos += take;
        }
    }

    /// <summary>
    /// Legacy v2 span: a string-keyed map, so nothing can be decided until every field is
    /// read — the attribute BLOB is still copied out for a span the filter rejects, but it is
    /// not turned into a dictionary. Returns null on rejection, as the v3 path does.
    /// </summary>
    private static SpanRecord? DeserializeSpan(ref MessagePackReader r, in SpanFilter filter)
    {
        int fields = r.ReadMapHeader();
        TraceId        traceId   = default;
        SpanId         spanId    = default;
        SpanId         parentId  = default;
        long           ts        = 0;
        long           dur       = 0;
        string         name      = string.Empty;
        string         svc       = string.Empty;
        SpanKind       kind      = SpanKind.Unspecified;
        SpanStatusCode status    = SpanStatusCode.Unset;
        short          httpSC    = 0;
        byte[]?        attrBytes = null;

        for (int i = 0; i < fields; i++)
        {
            var key = r.ReadString();
            switch (key)
            {
                case "tid":  { var b = ReadBytesFixed(ref r, 16); traceId  = TraceId.Parse(b); break; }
                case "sid":  { var b = ReadBytesFixed(ref r,  8); spanId   = SpanId.Parse(b);  break; }
                case "pid":  { var b = ReadBytesFixed(ref r,  8); parentId = SpanId.Parse(b);  break; }
                case "ts":   ts     = r.ReadInt64();                 break;
                case "dur":  dur    = r.ReadInt64();                 break;
                case "n":    name   = r.ReadString() ?? string.Empty; break;
                case "svc":  svc    = r.ReadString() ?? string.Empty; break;
                case "k":    kind   = (SpanKind)r.ReadByte();         break;
                case "st":   status = (SpanStatusCode)r.ReadByte();   break;
                case "hsc":  httpSC = r.ReadInt16();                  break;
                case "attr":
                {
                    var seq = r.ReadBytes();
                    if (seq.HasValue) attrBytes = System.Buffers.BuffersExtensions.ToArray(seq.Value);
                    break;
                }
                default: r.Skip(); break;
            }
        }

        if (filter.RootOnly && !parentId.IsEmpty) return null; // a v2 root's "pid" is eight zero bytes
        if (!filter.Matches(ts, dur, name, svc, status, httpSC)) return null;

        return new SpanRecord
        {
            TraceId           = traceId,
            SpanId            = spanId,
            ParentSpanId      = parentId,
            StartTimeUnixNano = ts,
            DurationNanos     = dur,
            Name              = name,
            ServiceName       = svc,
            Kind              = kind,
            Status            = status,
            HttpStatusCode    = httpSC,
            AttributesBytes   = attrBytes,
        };
    }

    private static byte[] ReadBytesFixed(ref MessagePackReader r, int expectedLen)
    {
        var seq = r.ReadBytes();
        if (seq is null) return new byte[expectedLen];

        long totalLen = 0;
        foreach (var seg in seq.Value)
            totalLen += seg.Length;

        if (totalLen > 1024) // 1KB limit for trace/span IDs
            throw new InvalidDataException($"Byte array too large: {totalLen} bytes (expected {expectedLen})");

        var arr = new byte[(int)totalLen];
        long pos = 0;
        foreach (var seg in seq.Value)
        {
            seg.Span.CopyTo(arr.AsSpan((int)pos));
            pos += seg.Length;
        }
        return arr;
    }

    /// <summary>
    /// A segment's <c>.trc</c>, opened for reading — DELETE SHARED, as the statistics read opens it
    /// (<see cref="StatsSidecar.AddWindow"/>). Every reader of a <c>.trc</c> here comes through this.
    ///
    /// <para>A MERGE OR RETENTION DELETING A SEGMENT WHILE A READ HOLDS IT went through on Linux, which
    /// unlinks an open file, and was REFUSED on Windows, where a handle that does not share delete keeps
    /// its file. That delete is best effort and says nothing (<c>TraceStorageEngine.DeleteSegmentFiles</c>):
    /// the <c>.trc</c> stayed, its sidecars went, and the next start took it in again — a merge's source
    /// beside the merged segment that holds the same spans, counted twice by every read that adds segments
    /// up, until retention reached its window. Any read could do it — a search, a trace by id, a span
    /// scan, which keeps several segments open for a whole pass — if it held the file at that instant.</para>
    ///
    /// <para>Delete shared, Windows lets the file go as Linux does, and the handles already open read on:
    /// the name goes at once (or, without POSIX delete semantics, when the last handle closes — an open
    /// of it meanwhile is refused, access denied, which every read here takes as a passing failure, "ask
    /// again", not as damage). A delete between two opens of one file is met as a file gone, as it always
    /// could be, on every system. The scan cursor opens the service index, the blooms and the rows one
    /// after another, each closed first. One reader opens a segment a second time while it still holds
    /// it: <see cref="ReadTraceOffsets"/> on a v4 segment, the trace lookup's slow path when the trace-id
    /// index cannot answer — and the lookup takes a failure there as a segment that went away, and reads
    /// the one that replaced it.</para>
    /// </summary>
    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, FileOptions.SequentialScan);
}

/// <summary>
/// The MARK on a <c>.trc</c> whose spans are not in the start order a streaming merge reads them in —
/// out of order inside the file, or starting before its header's minimum. Damage of a kind a REWRITE
/// repairs: the materialising merge sorts what it reads, so such a file is handed to it rather than
/// quarantined. Never thrown on its own: it rides as the inner exception of the
/// <see cref="InvalidDataException"/> <see cref="OutOfStartOrder"/> builds (that type is sealed), so
/// every classifier that knows nothing of it still reads the fault as content.
/// </summary>
internal sealed class SegmentOrderException(string message) : Exception(message)
{
    /// <summary>The content fault a reader throws for a file out of start order.</summary>
    public static InvalidDataException OutOfStartOrder(string message) => new(message, new SegmentOrderException(message));

    /// <summary>Whether <paramref name="ex"/> is that fault.</summary>
    public static bool Is(Exception? ex) => ex is InvalidDataException { InnerException: SegmentOrderException };
}

/// <summary>
/// A <c>.trc</c> whose header says it was written in a format NEWER than this build reads — the file a
/// rollback meets, not a damaged one. Damage is a reason to delete; the future is not: a newer file is
/// perfectly good, and only this build cannot read it.
///
/// <para>It used to be an <see cref="InvalidDataException"/> like real damage, and the cold scan then
/// asked a second open whether the file was newer (#119 review N1) — an open that answered "not newer"
/// whenever it failed. Its own type now, deliberately not an InvalidDataException, so no classifier
/// of read failures can take it for damage, and the scan decides from the read that met it.</para>
/// </summary>
internal sealed class NewerSpanFormatException(string filePath, ushort version)
    : NotSupportedException(
        $"{filePath} is .trc format v{version}, newer than this build reads (v{SpanReader.MaxKnownVersion} at most)")
{
    /// <summary>The format version the file's header declares.</summary>
    public ushort Version { get; } = version;
}
