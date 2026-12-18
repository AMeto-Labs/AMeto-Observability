using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using MessagePack;
using Ameto.Core;
using Ameto.Storage.Columnar;

namespace Ameto.Storage;

/// <summary>
/// Writes a cold-tier .seg file (v8, columnar pages) from an <see cref="ISegmentEventSource"/>.
///
/// File layout — see ARCHITECTURE.md for full spec.
///
/// A block is one columnar page — see <see cref="PageFormat"/> — of up to <see cref="PageRows"/>
/// events or <see cref="PageBytesCut"/> staged bytes: the events pulled apart into columns, their
/// properties included (a column per key and type), each column packed by its own codec and then
/// by zstd. A page carries its own dictionaries and key table, so it reads without the rest of the
/// file, and an event comes back from it byte for byte.
///
/// Block outer frame: uint32 stagedBytes, uint32 pageLength, bytes[pageLength]. The first is what
/// the page's rows cost before packing (<see cref="FixedRowCostBytes"/> and their content): the
/// unit of <c>SegmentInfo.UncompressedBytes</c> and of the group budget, as the uncompressed size
/// of an LZ4 block was up to v7.
///
/// File layout (v7 and v8):
///   header (46 B)
///   group 0: blocks… | inverted | trigram | bloom
///   group 1: blocks… | inverted | trigram | bloom
///   …
///   counts section (optional; footer slot 1, 0 = absent): event counts per
///     (15-minute slot, service, level) — format in SegmentCountsSummary
///   group directory: uint32 count + entries[56 B]
///     { uint32 firstBlock, blockCount, firstOrdinal, eventCount;
///       int64 minTs, maxTs, invertedOff, trigramOff, bloomOff }   (offset 0 = absent)
///   block index: uint32 count + entries[20 B]                     (unchanged since v6)
///   footer (44 B)
///
/// <para>STREAMING: the writer holds exactly ONE BLOCK of staged rows plus the open index
/// group's accumulators. It never sees the segment. That is what decouples a segment's size
/// from RAM: compaction merges k sorted .seg files straight into a new one, where before it had
/// to materialise the whole batch into a <see cref="HotTierSegment"/> first (~3× the batch,
/// which is why merge budgets were 32 MB / 100k events).</para>
/// </summary>
public sealed class SegmentWriter : IDisposable
{
    private const uint   MagicHeader = 0x52_44_4C_47; // "RDLG"
    private const uint   MagicFooter = 0x52_44_46_54; // "RDFT"
    // v7: INDEX GROUPS. The three index sections are no longer one-per-file; the file is cut
    // into groups of blocks, each carrying its own inverted/trigram/bloom section and its own
    // time bounds. This decouples INDEX granularity from FILE granularity, which is what makes
    // a day-scale segment possible at all: the trigram accumulator costs ~7.6 B per posting and
    // scales with indexed text bytes, so one day of one level would need ~610 MB of managed
    // build state, and one bloom over 24 h is saturated enough to prune nothing.
    // v6: the block index carries the block's MIN TIMESTAMP in the slot v5 spent on
    // FirstEventId — which was written by every flush and read by nothing. That makes the
    // block index a time zone map, so a windowed query seeks to its blocks instead of
    // decompressing the file. Without it a segment's own Min/MaxTimestamp is the ONLY time
    // index there is, which is why segments have to stay small to be queryable.
    // v8: a block is a COLUMNAR PAGE (Columnar/PageFormat) and no longer an LZ4 frame of nine
    // columns with the properties as one opaque blob. The file around the blocks — groups, index
    // sections, counts, block index, footer — is v7's, byte for byte.
    private const ushort SegVersion  = 8;             // v6: block-index MinTs zone map; v5: FirstOrdinal; v4: + TraceId/SpanId/ServiceName columns

    /// <summary>
    /// Rows a page holds at most; <see cref="PageBytesCut"/> usually ends it first, and this is
    /// the limit for thin rows, which would otherwise make a page of tens of thousands.
    ///
    /// <para>WHAT THE SIZE IS CHOSEN BY. A larger page packs better, a little — MEASURED
    /// (<c>Ameto.Perf pages</c> at zstd 1, bytes per event on the generated corpus / on real
    /// logs):</para>
    /// <code>
    ///   cut at 256 KB of staged rows     20.2 / 34.1
    ///   cut at 512 KB                    19.5 / 32.7     the default
    ///   cut at   1 MB                    19.0 / 32.0
    ///   cut at   4 MB and 8,192 rows     18.9 / 32.0
    ///   cut at 1,024 rows                20.6 / 32.6
    ///   cut at   256 rows                27.1 / 37.9
    /// </code>
    /// <para>and what it costs is memory, and the work of a read that wants a few rows: every
    /// column a read touches is unpacked for the whole page, and a merge holds one unpacked page
    /// for every source and the one it is building. Cut at 4 MB, a merge of 96,000 events held
    /// 17.7 MB beside its index build, where the 64 KB blocks before v8 held about one; cut at
    /// half a megabyte it holds 0.1 to 4.3 MB (<c>StreamingMergeMemoryProbe</c>). The default
    /// gives up two or three percent of the size for that. PROVISIONAL until the queries are
    /// timed at each size on a quiet machine (<c>Ameto.Perf baseline --page-rows --page-bytes</c>).</para>
    /// </summary>
    internal int PageRows
    {
        get => _pageRows;
        init => _pageRows = Math.Clamp(value, 1, PageFormat.MaxRows);
    }
    private readonly int _pageRows = Math.Clamp(DefaultPageRows, 1, PageFormat.MaxRows);

    /// <summary>
    /// The most staged bytes a writer may be told to cut its pages at, and with one row's slack
    /// what a reader holds a page's frame to. A limit of the FORMAT, apart from the size this
    /// build happens to write, so that changing that size never turns older files into torn ones.
    /// </summary>
    internal const int MaxPageBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Staged bytes at which this writer cuts a page before it has <see cref="PageRows"/> rows.
    /// See <see cref="PageRows"/>: of the two, this is the one that bounds memory.
    /// </summary>
    internal int PageBytesCut
    {
        get => _pageBytesCut;
        init => _pageBytesCut = Math.Clamp(value, 1, MaxPageBytes);
    }
    private readonly int _pageBytesCut = Math.Clamp(DefaultPageBytesCut, 1, MaxPageBytes);

    /// <summary>
    /// What <see cref="PageRows"/> and <see cref="PageBytesCut"/> start as, for the writers nobody
    /// constructs by hand — the engine's. Two callers set them, each once and before any writer
    /// exists: the measuring harness, which tries page sizes through one engine, and the test
    /// assemblies, which keep the blocks at the 64 KB the suite's fixtures were sized for (see
    /// <c>tests/Shared/TestPageSize.cs</c>). Nothing in the server does.
    /// </summary>
    internal static int DefaultPageRows = PageBuilder.DefaultMaxRows, DefaultPageBytesCut = PageBuilder.DefaultMaxBytes;

    /// <summary>
    /// Test seam: what every writer of the process makes of the index its caller asked for — it
    /// is handed the caller's factory and gives the one the writer uses. A caller that asked for
    /// NO index still gets none — what such a file stands for is a group without sections. It
    /// lets a test assembly whose fixtures ask for one kind of index run as it is against another
    /// (see <c>tests/Shared/TestIndexKind.cs</c>); nothing in the server sets it.
    /// </summary>
    internal static Func<SegmentIndexSinkFactory, SegmentIndexSinkFactory>? SinkFactoryOverride;

    /// <summary>
    /// Whether a merge moves a source's page into this file AS IT IS STORED where it can, in place
    /// of building its rows and packing them again. On unless a caller turns it off.
    ///
    /// <para>WHY. A byte is merged several times on its way up the size ladder, and from the
    /// second time on its page already is what this writer would make of it: the same rows, cut
    /// the same way, packed at the same level. Files of one level that follow one another in time
    /// do not interleave, so a merge of them is their pages one after another — and a page that
    /// is moved costs a checksum and a write, where one that is built again costs unpacking every
    /// column, rebuilding every row's properties, pulling them apart again, indexing them and
    /// packing at the merge's level.</para>
    ///
    /// <para>WHICH PAGE IS MOVED. One whose rows all come before the next row of every other
    /// source (the source says so: <see cref="IReadyPageSource.TryPeekPage"/>); from a file packed
    /// at a merge's level when this writer packs at it (<see cref="FlagHighCompression"/>) — a
    /// flushed page is packed again, since this is where it gets its lasting form; at least half
    /// full by rows or by bytes (<see cref="FullEnough"/>) — the short pages of small files are
    /// what a merge is there to make full ones of; and described by an index section this
    /// writer's sink can take as it is (<see cref="IReadyPageSink"/>), where an index is written.
    /// Any other page comes through row by row, as every page did.</para>
    ///
    /// <para>THE ROWS WAITING IN THE OPEN PAGE go out first, and what happens to them is the one
    /// choice here. Enough of them to be a page (half full, as above) end their page early. Fewer
    /// are not left as a stub in the middle of the file: the page ahead is built again WITH them,
    /// as one page up to half as large again as a page is cut at, which ends where the source's
    /// page ended — so the page after it can be moved (<see cref="PagesStretched"/>). Without
    /// that, a few leftover rows would stay ahead of every following page, each one cut again a
    /// few rows off its source's cut, and nothing would be moved for the rest of the file.</para>
    /// </summary>
    internal bool CopiesReadyPages { get; init; } = DefaultCopiesReadyPages;

    /// <summary>What <see cref="CopiesReadyPages"/> starts as: for the measuring harness, which merges both ways.</summary>
    internal static bool DefaultCopiesReadyPages = true;

    /// <summary>
    /// Pages this process's writers moved from a source as they were stored, and pages they built
    /// larger than their cut to end where a source's page ended. For a test and a measurement to
    /// say what a merge did.
    /// </summary>
    internal static long PagesCopied, PagesStretched;

    /// <summary>
    /// Test seam: the streams of every page stored as they are, with no zstd over them (see
    /// <see cref="ZstdCodec.StoredOnly"/>) — the file the golden format test hashes.
    /// </summary>
    internal bool StoresPagesUnpacked
    {
        init
        {
            if (!value) return;
            _page.Dispose();
            _page = new PageBuilder(PageFormat.MaxRows, long.MaxValue, ZstdCodec.StoredOnly);
        }
    }

    /// <summary>
    /// Uncompressed block bytes a group accumulates before it is sealed and its indexes built.
    ///
    /// <para>Set to the default hot-tier size deliberately. <c>StorageEngine</c> budgets
    /// <c>IndexBuildBytesPerEvent = 1400</c> managed bytes per in-flight event and sizes flush
    /// concurrency so that a 64 MB tier (~131 k events ⇒ ~184 MB of accumulators) fits three
    /// deep inside <c>FlushManagedBudgetBytes</c>. Sealing on the same quantity means the peak
    /// index-build state of a DAY-scale segment equals that of one of today's flushes — the
    /// budget that is already measured and already enforced. A larger group would silently
    /// break that ceiling; a smaller one would only cost extra sections and per-group bloom
    /// overhead for no reduction the flush path can spend.</para>
    ///
    /// <para>The bloom section a full group carries is NOT a fixed share of this budget, and it
    /// used to be documented as though it were ("~10.5 MB for a full 64 MB group"). It is
    /// ~1.25 bytes per bloom TERM, so what a group costs depends entirely on how many terms its
    /// events hold per byte of payload — the same 64 MB is 203 729 prop-dense events at 21.1
    /// terms each (~5.4 MB of filter at the design's 10 bits/term) or 445 079 thin ones at 7.0
    /// (~3.7 MB). The old figure was true only at ~488 bytes per event, and the forecast that
    /// produced it assumed a fixed 64 terms/event, which at this budget divided by
    /// <see cref="FixedRowCostBytes"/> — the most events a 64 MB group can be forecast to hold,
    /// 1 177 348 — reached 89.8 MiB for one group. Sizing is measured now (see
    /// <see cref="EnsureSink"/>), bounded absolutely by <c>SegmentBloomFilter</c>'s filter
    /// ceiling, and a group that fills its filter early is sealed early (see
    /// <see cref="GroupIsFull"/>) rather than allowed to overrun it.</para>
    /// </summary>
    public const long DefaultGroupPayloadBudgetBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Bytes ONE row is counted as before a single byte of that row's CONTENT: what the v7 block
    /// spent on it uncompressed — the fixed-width columns (@t 8, @l 1, @i 8, trace 16, span 8) plus
    /// one uint32 offset in each of the four string columns (@mt, @x, props, @svc). A page stores
    /// a row in far less, but the count is kept: it is the unit budgets and forecasts were tuned in.
    ///
    /// <para>It is both the base of a row's cost estimate and the FLOOR on the divisor that turns
    /// a group's payload budget into an event forecast, and those are the same number on purpose:
    /// no row and no file average can come in under it, so the floor is an invariant of the
    /// format rather than a guess. It used to be a guessed 32, which no row could reach either —
    /// leaving the divisor floored by something unreachable, and the worst case documented
    /// against it overstated by 1.8x. <c>SegmentBlockGeometryTests</c> pins it against what a
    /// written segment actually costs, so a format change that lowers the fixed cost fails there
    /// rather than silently making a paragraph elsewhere true.</para>
    /// </summary>
    internal const long FixedRowCostBytes = 8 + 1 + 8 + 16 + 8 + 4 * 4;   // 57

    /// <summary>
    /// Row cost the group budget's documented bloom figure is expressed in — a full 64 MB group
    /// at ~10.5 MB of filter is 512 B a row.
    ///
    /// <para>Used as a FLOOR on the first group's forecast, so an unrepresentative first row can
    /// only make the filter bigger, never smaller. The forecast is made at the group's first
    /// event and cannot be revised, and one row is not a measurement: MEASURED on the flush path,
    /// a single 120 KB first row forecast 558 events for a 20,000-event segment — a 36× under-size
    /// — and through a merge it drove one group's false-positive rate to 75 %, which is the
    /// prefilter not filtering. Over-forecasting is the benign direction (it wastes bloom bits),
    /// and this bounds even that: the first group can be over-sized to at most the budget the
    /// group was designed for.</para>
    /// </summary>
    private const long AssumedRowCostBytes = 512;

    /// <summary>Group-directory entry size on disk (4×uint32 + 2×int64 bounds + 3×int64 offsets).</summary>
    internal const int GroupEntrySize = 56;

    public  const byte   FlagCompressed = 0x01;

    /// <summary>
    /// Header flag: this segment's blocks are packed hard — <see cref="MergeQuality"/> in a v8
    /// file, LZ4-HC up to v7 — and not at the flush level.
    ///
    /// <para>Same bit the deleted background re-compressor set, and deliberately so: on disk
    /// 0x02 has always meant "these blocks are HC", and a v4/v5 file that sweep already
    /// rewrote on an older build keeps saying exactly that. No read consults it — a block reads
    /// the same whatever level packed it, LZ4 or zstd — so "is my cold data actually compressed
    /// hard?" is answerable from the file rather than from a log line. A merge does consult it:
    /// a page of a file that carries the flag has its lasting form already, and may be moved
    /// into the merge's output as it is stored (<see cref="CopiesReadyPages"/>).</para>
    /// </summary>
    public  const byte   FlagHighCompression = 0x02;

    /// <summary>
    /// zstd level of a flushed page, and of a merged one.
    ///
    /// <para>MEASURED (<c>Ameto.Perf pages</c>; bytes per event of the events alone, on the
    /// generated corpus and on real logs, and the time to build and pack a page against level 1;
    /// the times are from a machine that was not idle, so read them as a ratio and no finer):</para>
    /// <code>
    ///   level   generated   real    time
    ///     1       18.9      32.0    1
    ///     3       19.1      33.0    1 to 1.2
    ///     6       19.4      31.6    1 to 1.3
    ///    12       19.2      31.0    2 to 3
    ///    15       18.2      28.4    3.5 to 5.5
    ///    19       18.2      27.5    9 to 13
    /// </code>
    /// <para>The levels do not line up by size until 15: the columns are small and already regular
    /// when zstd sees them, so its fastest strategy finds what there is, and the levels between
    /// buy nothing for their time. A flush therefore writes at 1, which is both the smallest of
    /// the cheap levels and the fastest. A merge writes at 15: its file is kept until retention
    /// deletes it, and 15 is where a harder search first pays, 4 % on generated events and 11 % on
    /// real ones, whose weight is the text of their properties. 19 doubles that time again for one
    /// more percent or three.</para>
    /// </summary>
    internal const int FlushQuality = PageBuilder.DefaultQuality, MergeQuality = 15;

    private readonly string       _filePath;
    private readonly FileStream   _fs;
    private readonly BinaryWriter _bw;
    private readonly long         _groupBudget;
    private readonly byte         _compressionFlag;
    private readonly bool         _packsHard;

    // v6 block-index entry: byte offset of the block, the block's MIN timestamp, and the
    // ordinal (file-order position, 0-based) of the block's first event. Index posting
    // lists store those ordinals, so the reader can map candidates → block → row; the
    // timestamp lets it skip whole blocks outside a query window without decompressing.
    // Blocks are written in (ts, id) order, so MinTs is non-decreasing across the index.
    private readonly List<(long Offset, long MinTs, uint FirstOrdinal)> _blockIndex = new();
    private int _eventsFlushed;

    // ── Index groups ──────────────────────────────────────────────────────────
    // A group is a run of consecutive blocks plus the three index sections built over
    // exactly those blocks' events. Posting offsets stay FILE ordinals (see the ordinal
    // contract on WriteEvents), so the reader needs no translation and the block index —
    // which already maps file ordinal → block — keeps working unchanged.
    private readonly List<GroupEntry> _groups = new();
    private int  _groupFirstBlock;
    private uint _groupFirstOrdinal;
    private uint _groupEventCount;
    private long _groupMinTs = long.MaxValue;
    private long _groupMaxTs = long.MinValue;
    private long _groupPayloadBytes;

    /// <summary>Index sink for the OPEN group, created on its first event and dropped when sealed.</summary>
    private SegmentIndexSinkFactory? _sinkFactory;
    private ISegmentIndexSink?       _sink;

    // Offsets of the CURRENT (open) group's sections; folded into its directory entry when
    // the group closes and reset to 0 (= section absent) for the next one.
    private long _invertedIndexOffset;
    private long _trigramIndexOffset;
    private long _bloomFilterOffset;
    private long _blockIndexOffset;
    private long _groupDirectoryOffset;

    private int      _eventsWritten;
    // Sum of the blocks' uncompressed sizes (the uint32 each block frame starts
    // with). This is the HONEST UncompressedBytes for SegmentInfo — before this,
    // it was set to the compressed file size, which made the merge planner blind
    // to prop-dense segments whose payload re-packs to far more than their file
    // size (the compaction poison-anchor bug).
    private long     _uncompressedBytes;
    private long     _minTimestamp = long.MaxValue;
    private long     _maxTimestamp = long.MinValue;
    private LogLevel _minLevel     = LogLevel.Fatal;

    /// <summary>
    /// The segment's event counts per (15-minute slot, service, level), built as rows are staged
    /// and written by <see cref="Finalise"/> as the counts section (see
    /// <see cref="SegmentCountsSummary"/>). Null until the first <see cref="WriteEvents"/>, and when
    /// <see cref="WritesCountsSummary"/> is off.
    /// </summary>
    private SegmentCountsBuilder? _counts;
    private long _countsSectionOffset;

    /// <summary>
    /// Whether the file carries a counts section. On by default; off reproduces the bytes this
    /// writer produced before the section existed, which is what the golden format test pins and
    /// what the tests that need a pre-summary segment write.
    /// </summary>
    internal bool WritesCountsSummary { get; init; } = true;

    public SegmentWriter(string filePath) : this(filePath, DefaultGroupPayloadBudgetBytes) { }

    public SegmentWriter(string filePath, long groupPayloadBudgetBytes)
        : this(filePath, groupPayloadBudgetBytes, SegmentCompression.Fast) { }

    /// <param name="groupPayloadBudgetBytes">
    /// Uncompressed block bytes per index group — see <see cref="DefaultGroupPayloadBudgetBytes"/>.
    /// Only honoured when a <see cref="SegmentIndexSinkFactory"/> is supplied; a caller that
    /// writes sections itself always produces exactly one group.
    /// </param>
    /// <param name="compression">
    /// How hard the pages are packed — see <see cref="SegmentCompression"/>. The choice is per
    /// FILE and costs the reader nothing: a page reads the same whichever level wrote it.
    /// </param>
    public SegmentWriter(string filePath, long groupPayloadBudgetBytes, SegmentCompression compression)
    {
        _filePath    = filePath;
        _groupBudget = Math.Max(1, groupPayloadBudgetBytes);
        bool hard    = compression == SegmentCompression.High;
        _packsHard   = hard;
        _page        = new PageBuilder(PageFormat.MaxRows, long.MaxValue, hard ? MergeQuality : FlushQuality);
        _compressionFlag = hard ? (byte)(FlagCompressed | FlagHighCompression) : FlagCompressed;
        _fs          = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.SequentialScan);
        _bw          = new BinaryWriter(_fs);
    }

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// File write order: event indices sorted ascending by (TimestampUtcTicks, EventId).
    ///
    /// <para>ORDINAL CONTRACT (v7): posting offsets are FILE-GLOBAL ordinals even though the
    /// indexes are now per group. Group-local offsets would buy nothing — the codec is
    /// delta-encoded, so absolute magnitude costs no bytes — and would force every candidate
    /// array to be rebased on the way out, adding a group-boundary off-by-one to the one path
    /// where a mistake silently drops rows. File-global keeps the block index (which already
    /// maps file ordinal → block) as the single translation table for candidates.</para>
    /// </summary>
    /// <remarks>
    /// ONE SEQUENTIAL PASS over the headers, then a sort against the extracted keys — not a
    /// delegate introsort over the tier. <c>Array.Sort(int[], Comparison&lt;int&gt;)</c> called
    /// back into a closure ~n·log n times and every call did TWO random <c>GetHeader</c> reads
    /// (div/mod, chunk-arena load, a 64 B header out of a ~12.5 MB header set): ~3.5M
    /// comparisons and ~7M cache-missing reads for a 200 k tier. Here each header is read once,
    /// in address order, into a flat 16-byte key; the sort then compares inside that array with
    /// a STRUCT comparer, which the JIT devirtualises — no delegate, no arena indirection.
    ///
    /// <para>It is the INDICES that are sorted, not the keys, which is not an implementation
    /// detail: the indices are what the caller wants and they are 4 bytes, so the ~1.7 M element
    /// moves an introsort makes move 4 bytes each instead of a 16-byte key. Sorting the keys
    /// themselves and reading the order out afterwards MEASURED SLOWER than the delegate version
    /// it replaced (50 ms against 33 on a jittered 200 k tier) for exactly that reason.</para>
    ///
    /// <para>IDENTITY FAST PATH, AND IT ALLOCATES NOTHING. The first pass only ASKS whether the
    /// tier is already ascending — which it very nearly always is, since a tier is filled in
    /// arrival order and timestamps are stamped on arrival — and on the way out it has touched
    /// no buffer but the caller's result array. The keys are extracted in a second pass, on the
    /// unsorted path only. Extracting them during the first pass looked cheaper (one pass over
    /// the headers rather than two) and was the wrong trade: it rents 16 bytes an event whatever
    /// the answer turns out to be, so a 1 M-event tier parks a 16 MB array in the shared pool —
    /// per concurrent flush — to answer a question that did not need it. The second header pass
    /// costs the rare unsorted tier one more sequential read of memory it has just walked.</para>
    ///
    /// <para>The tie-break on the tier index makes the result STABLE, which matters only because
    /// this is a public function over an arbitrary tier: THE ENGINE CANNOT PRODUCE A TIE. Ids are
    /// assigned by <c>StorageEngine.TryWrite</c> from a generator that clamps to <c>prevMs+1</c>,
    /// so they are strictly monotonic per node and no two events of one tier share one. What the
    /// tie-break buys is that the two routes below cannot disagree about an input neither of them
    /// should ever see: the identity path keeps tied rows in tier order, and the introsort — which
    /// is not stable — would otherwise put them in whatever order partitioning left them.
    /// <c>SegmentSortOrderTests.TiedKeys_KeepTierOrder_OnBothRoutes</c> pins it.</para>
    /// </remarks>
    public static int[] ComputeSortOrder(HotTierSegment hot)
    {
        int count = hot.Count;
        var order = new int[count];
        if (count <= 1)
        {
            if (count == 1) order[0] = 0;
            return order;
        }

        for (int i = 0; i < count; i++) order[i] = i;
        if (IsAscending(hot, count)) return order;

        SortKey[] keys = ArrayPool<SortKey>.Shared.Rent(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                ref readonly LogEventHeader h = ref hot.GetHeader(i);
                keys[i] = new SortKey(h.TimestampUtcTicks, h.Id);
            }

            order.AsSpan().Sort(new SortKeyComparer(keys));
            return order;
        }
        finally
        {
            ArrayPool<SortKey>.Shared.Return(keys);
        }
    }

    /// <summary>Is the tier already in (timestamp, id) order — i.e. is the identity permutation
    /// the answer? One sequential pass, no buffer of any kind.</summary>
    private static bool IsAscending(HotTierSegment hot, int count)
    {
        ref readonly LogEventHeader first = ref hot.GetHeader(0);
        long  prevTs = first.TimestampUtcTicks;
        ulong prevId = first.Id;
        for (int i = 1; i < count; i++)
        {
            ref readonly LogEventHeader h = ref hot.GetHeader(i);
            long  ts = h.TimestampUtcTicks;
            ulong id = h.Id;
            if (ts < prevTs || (ts == prevTs && id < prevId)) return false;
            prevTs = ts;
            prevId = id;
        }
        return true;
    }

    /// <summary>The sort key of one tier event: what the order is decided on, and nothing else.</summary>
    private readonly struct SortKey(long ticks, ulong id)
    {
        public readonly long  Ticks = ticks;
        public readonly ulong Id    = id;
    }

    /// <summary>
    /// Orders tier indices by their extracted key. A STRUCT, so the sort specialises on it and
    /// inlines the comparison rather than calling through a <c>Comparison&lt;int&gt;</c>.
    /// </summary>
    private readonly struct SortKeyComparer(SortKey[] keys) : IComparer<int>
    {
        private readonly SortKey[] _keys = keys;

        public int Compare(int a, int b)
        {
            ref SortKey ka = ref _keys[a];
            ref SortKey kb = ref _keys[b];
            if (ka.Ticks != kb.Ticks) return ka.Ticks < kb.Ticks ? -1 : 1;
            if (ka.Id    != kb.Id)    return ka.Id    < kb.Id    ? -1 : 1;
            return a.CompareTo(b);          // stable: equal keys keep tier order
        }
    }

    public void WriteEvents(HotTierSegment hot, StringInternPool templatePool)
        => WriteEvents(hot, templatePool, ComputeSortOrder(hot));

    public void WriteEvents(HotTierSegment hot, StringInternPool templatePool, int[] order)
        => WriteEvents(hot, templatePool, order, null);

    /// <param name="order">
    /// Tier indices to write, in output order. It need NOT cover the whole tier: a subset
    /// lets one tier be written as several segments, which is how a flush is split by log
    /// level so that a segment holds exactly one level.
    /// </param>
    public void WriteEvents(HotTierSegment hot, StringInternPool templatePool, int[] order,
                            SegmentIndexSinkFactory? indexSink)
        => WriteEvents(new HotTierEventSource(hot, templatePool, order), indexSink);

    /// <param name="source">
    /// Events in file write order — ascending (timestamp, id). Read once, forward only; each
    /// event's payload is copied into the open block before the next is pulled, so a source may
    /// hand out spans over a buffer it reuses.
    /// </param>
    /// <param name="indexSink">
    /// When supplied, the file is cut into index groups: the writer pushes every event into the
    /// open group's sink as it stages it, and every time the blocks written since the last cut
    /// exceed the group budget it seals the sink and writes the three sections it returns right
    /// there, between the group's last block and the next group's first.
    ///
    /// <para>This is the whole point of v7 — a fresh sink per group means the accumulators die
    /// at the boundary, so peak index-build memory is O(group) instead of O(file). Passing null
    /// keeps the pre-v7 shape: one implicit group covering the file, with sections written by
    /// the caller via <see cref="WriteInvertedIndex"/> and friends.</para>
    /// </param>
    /// <param name="ct">
    /// Checked once per emitted block (a page), which is free next to the work of filling one. A merged file can now be 512 MB / 4M events, so an un-cancellable write loop
    /// would mean shutdown waiting tens of seconds for a pass whose output is thrown away
    /// anyway: the file is still at <c>.seg.tmp</c> and no source has been touched, so throwing
    /// out of here unwinds to exactly the pre-merge state.
    /// </param>
    public void WriteEvents(ISegmentEventSource source, SegmentIndexSinkFactory? indexSink,
                            CancellationToken ct = default)
    {
        _fs.Seek(SegmentFileHeader.Size, SeekOrigin.Begin);
        _sinkFactory = indexSink is null ? null : SinkFactoryOverride is { } over ? over(indexSink) : indexSink;
        if (WritesCountsSummary) _counts ??= new SegmentCountsBuilder();

        var pages = CopiesReadyPages ? source as IReadyPageSource : null;
        while (true)
        {
            // A whole page ahead is taken as it is where it can be; where it cannot, its rows
            // come one at a time below, and the question is not asked again until the next page.
            if (pages is not null && pages.TryPeekPage(out PageAhead ahead) &&
                TryCopyPage(pages, in ahead, source.RemainingEventHint, ct))
                continue;
            if (!source.TryReadNext(out var ev)) break;

            // ENCODED ONCE, not counted and then encoded. Both of these are low-cardinality by
            // construction — the tier hands out an interned instance per distinct template and
            // service, and the merge's dedup table does the same across source files — so the
            // memo turns the transcode into a reference check and a memcpy for every event after
            // the first of its kind. What it replaced ran Encoding.UTF8.GetByteCount over the
            // template HERE and Encoding.UTF8.GetBytes over the same string again in StageEvent.
            //
            // A MISS IS ALWAYS POSSIBLE and costs only what the old code paid unconditionally
            // (one transcode), which is why the memo needs no fallback. Two sources of misses
            // are expected rather than pathological: a template built by interpolation is a
            // distinct string per event, and MergingSegmentEventSource's dedup table EMPTIES
            // itself at 65 536 entries (see MaxDedupEntries), so a merge whose vocabulary
            // exceeds that hands out fresh instances for values it had already collapsed.
            ReadOnlySpan<byte> tmplUtf8 = _tmplUtf8.Encode(ev.MessageTemplate);
            ReadOnlySpan<byte> svcUtf8  = _svcUtf8.Encode(ev.ServiceName);
            // Exact for the exception too: its bytes are copied straight through on every path.
            int rowCost   = (int)FixedRowCostBytes
                          + tmplUtf8.Length + svcUtf8.Length + ev.Properties.Length + ev.ExceptionPayload.Length;

            if (_stagedCount > 0 && PageIsFull(rowCost))
            {
                ct.ThrowIfCancellationRequested();
                EmitBlock();

                // Cut only on a block boundary: a group owns whole blocks, so the block
                // index stays a single flat array and candidate → block resolution is
                // untouched by grouping.
                if (_sinkFactory is not null && GroupIsFull())
                    SealGroup();
            }

            // Push BEFORE staging, while the source's spans are still guaranteed valid. The
            // ordinal is the file ordinal (see the contract above) and groups always start on
            // a block boundary, so a group's postings never straddle the sink that owns them.
            EnsureSink(rowCost, source.RemainingEventHint)?.Add((uint)_eventsWritten, in ev);

            StageEvent(in ev, tmplUtf8, svcUtf8, rowCost);
            // The column's own bytes and level byte, so the summary and a later header scan of
            // this file see the same thing. The interned name makes a repeat a reference check.
            _counts?.Add(ev.TimestampUtcTicks, (byte)ev.Level, svcUtf8, ev.ServiceName);
            _eventsWritten++;
        }

        if (_stagedCount > 0) EmitBlock();
        if (_sinkFactory is not null) SealGroup();
    }

    /// <summary>
    /// Is the open page finished before the next row, which costs <paramref name="rowCost"/>, goes
    /// into it? A group's budget is not asked: a group owns whole pages and is sealed between two,
    /// as it was between two blocks, so it may run up to a page past its budget — under one percent
    /// of the default budget at the default page — and a budget smaller than a page gives a group
    /// to every page, not a page to every row.
    /// </summary>
    private bool PageIsFull(int rowCost) =>
        _cutAtRows > 0
            ? _stagedCount >= _cutAtRows || _stagedBytes + rowCost > MaxPageBytes
            : _stagedCount >= _pageRows || _stagedBytes + rowCost > _pageBytesCut;

    /// <summary>
    /// Where the open page ends when it is being built to end with a source's page: its row count
    /// then, in place of the two cuts. Zero for a page cut the usual way. See <see cref="CopiesReadyPages"/>.
    /// </summary>
    private int _cutAtRows;

    /// <summary>Whether so many rows, of so many staged bytes, are a page worth keeping as it is: half of either cut.</summary>
    private bool FullEnough(int rows, long stagedBytes) =>
        rows >= _pageRows / 2 || stagedBytes >= _pageBytesCut / 2;

    /// <summary>
    /// Moves the page <paramref name="ahead"/> into the file as it is stored, if it is one to move
    /// (<see cref="CopiesReadyPages"/>). False leaves the source where it was: the page's rows are
    /// then pulled like any others.
    /// </summary>
    private bool TryCopyPage(IReadyPageSource pages, in PageAhead ahead, long remainingHint, CancellationToken ct)
    {
        if (_packsHard && !ahead.PackedHard) return false;
        if (!FullEnough(ahead.Rows, ahead.StagedBytes)) return false;

        IReadyPageSink? ready = null;
        if (_sinkFactory is not null)
        {
            ready = EnsureSink(ahead.StagedBytes / ahead.Rows, remainingHint) as IReadyPageSink;
            if (ready is null || !pages.IndexGoesTo(ready)) return false;
        }

        if (_stagedCount > 0)
        {
            if (!FullEnough(_stagedCount, _stagedBytes))
            {
                // Too few rows wait to be a page of their own. This page is built with them and
                // ends where it ended in its source, so that the page after it finds none waiting.
                long rows  = (long)_stagedCount + ahead.Rows;
                long bytes = (long)_stagedBytes + ahead.StagedBytes;
                // A page and a half of either cut, and never past what a page can hold at all.
                if (_cutAtRows == 0 &&
                    rows  <= Math.Min((long)_pageRows + _pageRows / 2, PageFormat.MaxRows) &&
                    bytes <= Math.Min((long)_pageBytesCut + _pageBytesCut / 2, MaxPageBytes))
                {
                    _cutAtRows = (int)rows;
                    Interlocked.Increment(ref PagesStretched);
                }
                return false;
            }

            ct.ThrowIfCancellationRequested();
            EmitBlock();
            if (_sinkFactory is not null && GroupIsFull())
            {
                SealGroup();
                ready = EnsureSink(ahead.StagedBytes / ahead.Rows, remainingHint) as IReadyPageSink;
                if (ready is null) return false;
            }
        }

        ct.ThrowIfCancellationRequested();
        ReadyPage page = pages.TakePage(ready, _counts);

        if (page.MinTimestamp < _minTimestamp) _minTimestamp = page.MinTimestamp;
        if (page.MaxTimestamp > _maxTimestamp) _maxTimestamp = page.MaxTimestamp;
        if (page.MinLevel < _minLevel) _minLevel = page.MinLevel;

        // What EmitBlock records of a page it packed, of one it did not.
        _blockIndex.Add((_fs.Position, page.MinTimestamp, (uint)_eventsFlushed));
        _eventsFlushed     += page.Rows;
        _eventsWritten     += page.Rows;
        _uncompressedBytes += page.StagedBytes;

        _groupEventCount   += (uint)page.Rows;
        _groupPayloadBytes += page.StagedBytes;
        if (page.MinTimestamp < _groupMinTs) _groupMinTs = page.MinTimestamp;
        if (page.MaxTimestamp > _groupMaxTs) _groupMaxTs = page.MaxTimestamp;

        _bw.Write((uint)page.StagedBytes);
        _bw.Write((uint)page.Stored.Length);
        _bw.Write(page.Stored);
        Interlocked.Increment(ref PagesCopied);

        if (_sinkFactory is not null && GroupIsFull()) SealGroup();
        return true;
    }

    // ── Test seam ─────────────────────────────────────────────────────────────
    // The three section writers below are how tests and probes write sections they built by
    // hand. Production never calls them: SealGroup has the sink stream its sections straight
    // into the file (ISegmentIndexSink.WriteSections), with exactly this framing.

    public void WriteInvertedIndex(ReadOnlySpan<byte> indexBytes)
    {
        _invertedIndexOffset = _fs.Position;
        _bw.Write((uint)indexBytes.Length);
        _bw.Write(indexBytes);
    }

    public void WriteTrigramIndex(ReadOnlySpan<byte> indexBytes)
    {
        _trigramIndexOffset = _fs.Position;
        _bw.Write((uint)indexBytes.Length);
        _bw.Write(indexBytes);
    }

    public void WriteBloomFilter(ReadOnlySpan<byte> filterBytes)
    {
        _bloomFilterOffset = _fs.Position;
        _bw.Write((uint)filterBytes.Length);
        _bw.Write(filterBytes);
    }

    /// <summary>
    /// Opens the group's index sink on its first event.
    ///
    /// <para>The bloom filter is allocated up front and cannot be resized, so the sink needs a
    /// forecast the moment the group starts, in two parts: how many EVENTS the group will hold,
    /// and how many bloom TERMS each of them contributes. The section's size is their product.</para>
    ///
    /// <para>EVENTS: two bounds, whichever is tighter — what the source says is left, and what the
    /// group's PAYLOAD budget affords at the average row cost. From the second group on the row
    /// cost is the file's own measured average, over however many events have already been
    /// written. The FIRST group has only this one event, which is a sample of one — so it is used
    /// only where it makes the forecast LARGER, floored at <see cref="AssumedRowCostBytes"/>. See
    /// that constant for what a fat first row used to do to the whole file's filter.</para>
    ///
    /// <para>TERMS: measured, from the groups this file has already sealed. See
    /// <see cref="BloomTermHeadroom"/>.</para>
    /// </summary>
    private ISegmentIndexSink? EnsureSink(int rowCost, long remainingHint)
    {
        if (_sinkFactory is null) return null;
        if (_sink is not null)    return _sink;

        long byBudget = _eventsFlushed > 0
            ? _groupBudget / Math.Max(FixedRowCostBytes, _uncompressedBytes / _eventsFlushed)
            : Math.Max(_groupBudget / Math.Max(FixedRowCostBytes, rowCost),
                       _groupBudget / AssumedRowCostBytes);
        long estimate = Math.Clamp(Math.Min(remainingHint, Math.Max(1, byBudget)), 1, int.MaxValue);
        return _sink = _sinkFactory((int)estimate, EstimateTermsPerEvent());
    }

    /// <summary>
    /// Is the open group finished — either its payload budget is spent, or its bloom filter has
    /// no room left for the terms the next block would add?
    ///
    /// <para>The SECOND condition is what keeps a forecast from becoming a saturated filter. A
    /// filter is allocated at the group's first event and cannot be resized, so a group that
    /// turns out denser than the groups it was forecast from has exactly two possible endings:
    /// keep adding terms to bits that are already spent, or stop the group. Stopping it is the
    /// graceful one — a short group costs one extra set of index sections, a saturated one costs
    /// the query prefilter its whole reason to exist. MEASURED (<c>BloomStepSizingProbe</c>, a
    /// merge whose events go from two long properties to twenty-four short ones): without this,
    /// the group the change lands in runs at 3.2 bits per term against a 10-bit design point.</para>
    ///
    /// <para>Sealed BEFORE the capacity is passed, not after: the check runs at a block boundary,
    /// so the next block's terms are already committed by the time it could run again. The last
    /// block's own term count is the estimate of the next one's — blocks within a group hold the
    /// same events, and this only has to be right to about a block.</para>
    ///
    /// <para>A sink that reports no capacity (0) leaves this exactly as it was: payload alone.</para>
    /// </summary>
    private bool GroupIsFull()
    {
        long groupTerms = _sink?.BloomTermsAdded ?? 0;
        long blockTerms = groupTerms - _groupTermsAtLastBlock;
        _groupTermsAtLastBlock = groupTerms;

        if (_groupPayloadBytes >= _groupBudget) return true;

        long capacity = _sink?.BloomTermCapacity ?? 0;
        return capacity > 0 && groupTerms + blockTerms >= capacity;
    }

    /// <summary>
    /// Headroom on the measured terms-per-event carried into the next group.
    ///
    /// <para>The measurement is of groups already written; the group being sized has not happened
    /// yet, and a burst of property-heavy events can make it denser than anything before it. The
    /// two directions are not symmetric — over-sizing wastes bits at 1.25 bytes a term, while
    /// under-sizing saturates the filter and the query's phase-1 gate stops rejecting — so the
    /// forecast is deliberately doubled. A group would have to hold twice the terms per event of
    /// the group before it, all at once, before its filter fell below the ~10 bits/term design
    /// point — and <see cref="GroupIsFull"/> catches even that, by ending the group.</para>
    /// </summary>
    private const long BloomTermHeadroom = 2;

    /// <summary>
    /// Floor on the forecast terms-per-event, so a degenerate opening group cannot starve the
    /// rest of the file's filters. Three terms are structural on any event carrying them at all
    /// (level, message template, service name) and two short properties add four more, so the
    /// thinnest shape measured contributes seven; a whole group averaging below that has almost
    /// nothing for a filter to be selective about. Applied AFTER the headroom multiplier, so it
    /// binds only when the measurement is genuinely degenerate rather than merely thin.
    ///
    /// <para>What it buys, now that <see cref="GroupIsFull"/> ends a group rather than letting it
    /// overrun its filter, is a bound on FRAGMENTATION: a forecast taken from a group holding one
    /// or two terms an event would have the seal cut the first normal group after it to a sliver,
    /// and every sliver carries its own inverted and trigram sections. Reachable — a level and a
    /// message template are two terms, which doubled is four — and reached by
    /// <c>BloomStepSizingProbe</c>, which is what stops this from becoming another constant that
    /// documents a case nothing produces.</para>
    /// </summary>
    internal const long MinBloomTermsPerEvent = 8;

    // Bloom terms the sealed groups of this file actually added, and the events that produced
    // them: the whole file, and separately the group that sealed last. Read off each sink at
    // SealGroup, which is the only moment both numbers are final.
    private long _bloomTermsSealed;
    private long _bloomTermEventsSealed;
    private long _bloomTermsLastGroup;
    private long _bloomEventsLastGroup;

    // Terms the open group's filter held at the previous block boundary, so the last block's
    // contribution can be read off as a delta. See GroupIsFull.
    private long _groupTermsAtLastBlock;

    /// <summary>
    /// Terms per event to size the next group's filter for.
    ///
    /// <para>MEASURED rather than assumed, which is the whole point: the assumption was a fixed
    /// 64, and the shapes a log store actually holds are nowhere near it. <c>BloomSizingProbe</c>
    /// merges eight sources of each shape and reads the filters back out of the file — thin
    /// events (level, template, service, two short properties) contribute 7.0 terms each and
    /// prop-dense ones (trace ids, eight properties, an exception on one in twenty) 21.1. At 64
    /// the thin file's filter ran 91 bits per term against a 10-bit design point, i.e. eight of
    /// every nine bloom bytes it wrote bought nothing.</para>
    ///
    /// <para>The LAST group and the whole file, whichever is denser. A file average alone is what
    /// this used to be, and it cannot follow a step change: it moves by 1/n, so a file whose
    /// events start carrying more structured context — an ordinary thing for a merge to read,
    /// since sources arrive in timestamp order — has its density change absorbed over tens of
    /// groups rather than one. MEASURED (<c>BloomStepSizingProbe</c>): after fifteen thin groups,
    /// a step to twenty-four short properties left the file average forecasting 7 terms/event
    /// against the 51 the groups were holding, and ten consecutive groups came out below the
    /// design point, recovering by about half a bit per group. The last group alone follows the
    /// step in one; keeping the file average as a FLOOR is what stops an alternating file from
    /// forecasting each group from the opposite shape.</para>
    ///
    /// <para>Nothing sealed yet ⇒ 0, which the sink reads as "use your own assumption". Only the
    /// first group of a file is ever in that position.</para>
    /// </summary>
    private int EstimateTermsPerEvent()
    {
        long fromFile = _bloomTermEventsSealed > 0
            ? BloomTermHeadroom * _bloomTermsSealed / _bloomTermEventsSealed : 0;
        long fromLast = _bloomEventsLastGroup > 0
            ? BloomTermHeadroom * _bloomTermsLastGroup / _bloomEventsLastGroup : 0;

        long perEvent = Math.Max(fromFile, fromLast);
        if (perEvent <= 0) return 0;
        return (int)Math.Clamp(perEvent, MinBloomTermsPerEvent, int.MaxValue);
    }

    /// <summary>Serialises the open group's index sections, writes them, then closes the group.</summary>
    private void SealGroup()
    {
        if (_sink is not null)
        {
            if (_groupEventCount > 0)
            {
                // The sink writes its three sections straight into the file (same framing as
                // WriteInvertedIndex / WriteTrigramIndex / WriteBloomFilter) instead of
                // handing back three blobs to copy: those were 70-110 MB of immediately dead
                // LOH per group. BinaryWriter holds nothing back, but flushing it first keeps
                // the file position the sink reads honest by construction, not by knowledge
                // of BinaryWriter's internals.
                _bw.Flush();
                _sink.WriteSections(_fs, out _invertedIndexOffset, out _trigramIndexOffset, out _bloomFilterOffset);

                // What this group cost, banked for the next one's forecast. Here and not in
                // CloseGroup because this is the last moment the sink is in hand and the group's
                // event count is final — every block of it has been emitted.
                long terms = _sink.BloomTermsAdded;
                if (terms > 0)
                {
                    _bloomTermsSealed      += terms;
                    _bloomTermEventsSealed += _groupEventCount;
                    _bloomTermsLastGroup    = terms;
                    _bloomEventsLastGroup   = _groupEventCount;
                }
            }
            _sink.Dispose();
            _sink = null;
        }
        _groupTermsAtLastBlock = 0;
        if (_groupEventCount == 0) return;
        CloseGroup();
    }

    /// <summary>
    /// Folds the open group's accumulators into a directory entry and starts the next one.
    /// The section offsets are reset to 0, which the reader reads as "absent".
    /// </summary>
    private void CloseGroup()
    {
        _groups.Add(new GroupEntry
        {
            FirstBlock     = (uint)_groupFirstBlock,
            BlockCount     = (uint)(_blockIndex.Count - _groupFirstBlock),
            FirstOrdinal   = _groupFirstOrdinal,
            EventCount     = _groupEventCount,
            MinTs          = _groupMinTs == long.MaxValue ? 0 : _groupMinTs,
            MaxTs          = _groupMaxTs == long.MinValue ? 0 : _groupMaxTs,
            InvertedOffset = _invertedIndexOffset,
            TrigramOffset  = _trigramIndexOffset,
            BloomOffset    = _bloomFilterOffset,
        });

        _groupFirstBlock     = _blockIndex.Count;
        _groupFirstOrdinal   = (uint)_eventsFlushed;
        _groupEventCount     = 0;
        _groupMinTs          = long.MaxValue;
        _groupMaxTs          = long.MinValue;
        _groupPayloadBytes   = 0;
        _invertedIndexOffset = 0;
        _trigramIndexOffset  = 0;
        _bloomFilterOffset   = 0;
    }

    public SegmentInfo Finalise(NodeId nodeId, SegmentId segmentId)
    {
        // A caller that wrote its own sections (or none) leaves one open group covering the
        // whole file — the pre-v7 shape, expressed as a one-entry directory. An empty
        // segment still gets that entry so the directory is never zero-length.
        if (_groupEventCount > 0 || _groups.Count == 0)
            CloseGroup();

        // The counts section sits between the last group's sections and the group directory and
        // is named by footer slot 1 — a slot v7 zeroed and every v7 reader ignores, so a reader
        // that predates the section reads this file exactly as before. A builder that gave up,
        // or saw something other than what the header records, leaves the slot 0: no summary.
        if (_counts?.Build((uint)_eventsWritten,
                           _minTimestamp == long.MaxValue ? 0 : _minTimestamp,
                           _maxTimestamp == long.MinValue ? 0 : _maxTimestamp) is { } summary)
        {
            // Not needed for the bytes (BinaryWriter holds none between writes, and the section
            // goes through the same FileStream buffer); kept as SealGroup keeps it before its
            // sections, so the offset read here is honest by construction.
            _bw.Flush();
            _countsSectionOffset = _fs.Position;
            summary.WriteSection(_fs);
        }

        _groupDirectoryOffset = _fs.Position;
        _bw.Write((uint)_groups.Count);
        foreach (var g in _groups)
        {
            _bw.Write(g.FirstBlock);
            _bw.Write(g.BlockCount);
            _bw.Write(g.FirstOrdinal);
            _bw.Write(g.EventCount);
            _bw.Write(g.MinTs);
            _bw.Write(g.MaxTs);
            _bw.Write(g.InvertedOffset);
            _bw.Write(g.TrigramOffset);
            _bw.Write(g.BloomOffset);
        }

        _blockIndexOffset = _fs.Position;
        _bw.Write((uint)_blockIndex.Count);
        foreach (var (offset, minTs, firstOrdinal) in _blockIndex)
        {
            _bw.Write(offset);
            _bw.Write(minTs);          // v6: time zone map (v5 wrote FirstEventId here)
            _bw.Write(firstOrdinal);   // maps index posting-list offsets → block
        }

        // Footer stays 44 B — the reader parses it BEFORE it knows the version, so its SIZE
        // is load-bearing across every format. v7 reinterprets slot 0 (v4-v6: the file-level
        // inverted-index offset) as the GROUP DIRECTORY offset; slots 1 and 2, which held the
        // file-level trigram/bloom offsets, no longer name anything file-wide. Slot 1 now names
        // the counts section (0 = none); slot 2 stays zero.
        long footerOffset = _fs.Position;
        _bw.Write(_groupDirectoryOffset);
        _bw.Write(_countsSectionOffset);
        _bw.Write(0L);
        _bw.Write(_blockIndexOffset);
        _bw.Write(footerOffset);
        _bw.Write(MagicFooter);

        long totalSize = _fs.Position;
        _fs.Seek(0, SeekOrigin.Begin);

        var hdr = new SegmentFileHeader
        {
            Magic              = MagicHeader,
            Version            = SegVersion,
            NodeIdValue        = nodeId.Value,
            SegmentIdValue     = segmentId.Value,
            MinTimestampTicks  = _minTimestamp == long.MaxValue ? 0 : _minTimestamp,
            MaxTimestampTicks  = _maxTimestamp == long.MinValue ? 0 : _maxTimestamp,
            EventCount         = (uint)_eventsWritten,
            MinLevelValue      = (byte)_minLevel,
            Flags              = _compressionFlag,
        };
        WriteFileHeader(hdr);

        _bw.Flush();
        // To the PLATTER, not just to the OS. Both callers delete their sources as soon as this
        // returns — a flush unlinks the WAL that still holds the events, a merge unlinks up to
        // MergeMaxSources whole segments — and NTFS journals those unlinks independently of
        // lazily-written file data, so the two halves can reach disk out of order. Without this
        // the manifest-first ordering is an in-process ordering only: a host loses power, the
        // deletions are durable and the segment that replaced them is still in page cache.
        _fs.Flush(flushToDisk: true);

        return new SegmentInfo
        {
            Id                = segmentId,
            NodeId            = nodeId,
            FilePath          = _filePath,
            MinTimestampTicks = hdr.MinTimestampTicks,
            MaxTimestampTicks = hdr.MaxTimestampTicks,
            EventCount        = (uint)_eventsWritten,
            MinLevel          = _minLevel,
            CompressedBytes   = totalSize,
            UncompressedBytes = _uncompressedBytes,
        };
    }

    // ── Page staging ──────────────────────────────────────────────────────────
    //
    // The open block is a page under construction: each event is pulled apart into the builder's
    // columns as the source yields it, and the page is packed when it is cut. The writer still
    // holds exactly one block of staged rows and never sees the segment, as when a block was
    // 64 KB of LZ4.
    private readonly PageBuilder _page;
    private readonly PooledBytes _pageBytes = new(64 * 1024);

    // UTF-8 of the last distinct template / service name — see the call site in WriteEvents.
    private readonly Utf8Memo _tmplUtf8 = new();
    private readonly Utf8Memo _svcUtf8  = new();

    private int  _stagedCount;
    private int  _stagedBytes;
    private long _blockMinTs = long.MaxValue;
    private long _blockMaxTs = long.MinValue;

    /// <summary>Appends one event to the open page.</summary>
    private void StageEvent(in SegmentEventRef ev, ReadOnlySpan<byte> tmplUtf8, ReadOnlySpan<byte> svcUtf8, int rowCost)
    {
        long ts = ev.TimestampUtcTicks;
        if (ts < _minTimestamp) _minTimestamp = ts;
        if (ts > _maxTimestamp) _maxTimestamp = ts;
        if (ev.Level < _minLevel) _minLevel = ev.Level;
        if (ts < _blockMinTs)   _blockMinTs = ts;
        if (ts > _blockMaxTs)   _blockMaxTs = ts;

        // The bytes as the producer holds them — the hot tier's arena on a flush, a source file's
        // page on a merge. Nothing is decoded into objects on the way: the builder reads the
        // property map where it lies and files each value under its column.
        _page.Add(in ev, tmplUtf8, svcUtf8);

        _stagedCount++;
        _stagedBytes += rowCost;
    }

    /// <summary>Packs the staged page, frames and writes it, then resets staging.</summary>
    private void EmitBlock()
    {
        int n = _stagedCount;
        if (n == 0) return;

        _pageBytes.Clear();
        int pageLength = _page.WriteTo(_pageBytes);

        long blockOffset = _fs.Position;
        _blockIndex.Add((blockOffset, _blockMinTs, (uint)_eventsFlushed));
        _eventsFlushed     += n;
        _uncompressedBytes += _stagedBytes;

        // Group accumulators. The budget is measured in STAGED bytes because that is what
        // index-build memory tracks (postings scale with indexed text bytes), not the packed
        // size — which varies by an order of magnitude with content.
        _groupEventCount   += (uint)n;
        _groupPayloadBytes += _stagedBytes;
        if (_blockMinTs < _groupMinTs) _groupMinTs = _blockMinTs;
        if (_blockMaxTs > _groupMaxTs) _groupMaxTs = _blockMaxTs;

        _bw.Write((uint)_stagedBytes);
        _bw.Write((uint)pageLength);
        _bw.Write(_pageBytes.Written);

        // Every row of this block has been handed to the group's sink, and none of the next:
        // a row goes to the sink before it is staged (WriteEvents).
        _sink?.EndPage();

        _stagedCount = 0;
        _stagedBytes = 0;
        _cutAtRows   = 0;
        _blockMinTs  = long.MaxValue;
        _blockMaxTs  = long.MinValue;
    }

    /// <summary>
    /// The UTF-8 spelling of the last string this column was given, keyed by REFERENCE.
    ///
    /// <para>A one-entry memo is the right size because of who fills these columns: the hot tier
    /// hands out one interned instance per distinct template and per distinct service name, and
    /// the merge's dedup table does the same across its source files, so consecutive events
    /// overwhelmingly carry the same instance. A miss costs one transcode — what the caller paid
    /// unconditionally before, twice over, since it counted the bytes and then encoded them.</para>
    /// </summary>
    private sealed class Utf8Memo
    {
        private string? _value;
        private byte[]  _bytes = [];
        private int     _length;

        public ReadOnlySpan<byte> Encode(string? value)
        {
            if (string.IsNullOrEmpty(value)) return default;
            if (ReferenceEquals(value, _value)) return _bytes.AsSpan(0, _length);

            int max = Encoding.UTF8.GetMaxByteCount(value.Length);
            if (_bytes.Length < max) _bytes = new byte[Math.Max(max, 256)];
            _length = Encoding.UTF8.GetBytes(value.AsSpan(), _bytes);
            _value  = value;
            return _bytes.AsSpan(0, _length);
        }
    }

    private void WriteFileHeader(in SegmentFileHeader h)
    {
        _bw.Write(h.Magic);
        _bw.Write(h.Version);
        _bw.Write(h.NodeIdValue);
        _bw.Write(h.SegmentIdValue);
        _bw.Write(h.MinTimestampTicks);
        _bw.Write(h.MaxTimestampTicks);
        _bw.Write(h.EventCount);
        _bw.Write(h.MinLevelValue);
        _bw.Write(h.Flags);
        _bw.Write((byte)0);
        _bw.Write((byte)0);
    }

    public void Dispose()
    {
        // An abandoned write (source threw mid-stream) still owns the open group's
        // accumulators — the bloom filter is NativeMemory, so leaking it leaks off-heap.
        _sink?.Dispose();
        _sink = null;
        _page.Dispose();
        _pageBytes.Dispose();
        _bw.Dispose();
        _fs.Dispose();
    }

    /// <summary>One group-directory entry — <see cref="GroupEntrySize"/> bytes on disk.</summary>
    private struct GroupEntry
    {
        public uint FirstBlock;
        public uint BlockCount;
        public uint FirstOrdinal;
        public uint EventCount;
        public long MinTs;
        public long MaxTs;
        public long InvertedOffset;
        public long TrigramOffset;
        public long BloomOffset;
    }

    private struct SegmentFileHeader
    {
        public const int Size = 46;

        public uint    Magic;
        public ushort  Version;
        public uint    NodeIdValue;
        public ulong   SegmentIdValue;
        public long    MinTimestampTicks;
        public long    MaxTimestampTicks;
        public uint    EventCount;
        public byte    MinLevelValue;
        public byte    Flags;
    }
}
