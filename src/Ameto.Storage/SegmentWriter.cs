using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using MessagePack;
using Ameto.Columnar;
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
    // v7: INDEX GROUPS. The index is no longer one per file; the file is cut into groups of
    // blocks, each carrying its own index section and its own time bounds. This decouples INDEX
    // granularity from FILE granularity, which is what makes a day-scale segment possible at
    // all: what a build holds for an index grows with what the index covers, and one index over
    // a day of one level would be held whole while the day is written.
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
    /// The most ONE ROW may be staged at, and so the most a page may: a row that does not fit the
    /// page in hand is a page of its own, whatever its size. It is what the engine's door admits
    /// at its most — the properties a hot-tier chunk holds, and a message template and an
    /// exception of a block of the exception arena each (<c>StorageEngine.MaxEventTextBytes</c>)
    /// — and <see cref="MaxPageBytes"/> over that for the little else a row has: its fixed columns
    /// and the name of its service. 28 MB.
    ///
    /// <para>A reader holds a page's frame to this (<c>SegmentReader.ValidatePageFrame</c>), so a
    /// row past it must not reach a writer: a page no reader opens takes its file with it at
    /// the next start, and every other event of the file. The door refuses such an event, and a
    /// replay of a log an older release wrote leaves it out and says so
    /// (<c>StorageEngine.FitsARow</c>).</para>
    /// </summary>
    internal const long MaxRowBytes = MaxPageBytes + HotTierSegment.ChunkPayloadBytes + 2L * HotTierSegment.ExceptionBlockBytes;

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
    /// <para>Set to the default hot-tier size deliberately. What a build holds for its index is a
    /// GROUP's — the filters of the group's pages and the lists of the buckets and names its rows
    /// have — and all of it goes when the group is sealed. Sealing at a tier's worth means a
    /// DAY-scale segment's build holds for its index what one flush of a full tier does, which is
    /// what <c>StorageEngine</c> prices a flush slot by (<c>StorageEngine.FlushBuildBytes</c>). A
    /// larger group would hold more than that price; a smaller one costs a section more for every
    /// cut, and a query a section more to open.</para>
    /// </summary>
    public const long DefaultGroupPayloadBudgetBytes = 64L * 1024 * 1024;

    /// <summary>
    /// The page index a group is sealed at, whatever payload it has: 7.5 MB of its pages' filters
    /// (<see cref="ISegmentIndexSink.HeldBytes"/>).
    ///
    /// <para>A group's index is kept whole until the group is sealed, and a search reads it whole.
    /// For ordinary rows it is a twentieth of the rows' size and a group is sealed by its payload
    /// long before. For text in which nothing repeats — encoded bodies, lists of ids — a page's
    /// filters are nearly the size of the page, so a 64 MB group held up to 60 MB of them, in a
    /// buffer that grew by doubling: three times what a flush is priced at, whatever the events'
    /// size. Sealed here, a group's filters fit the 8 MB array the pool has (the bound leaves
    /// room for the last page's, 480 KB at the most), in the builder and in a search alike; such
    /// a file has more groups, each with a section of its own, and the same index in all.</para>
    /// </summary>
    public const long DefaultGroupIndexBudgetBytes = 7L * 1024 * 1024 + 512 * 1024;

    /// <summary><see cref="DefaultGroupIndexBudgetBytes"/>, or what a test sets in its place to meet the bound with small files.</summary>
    internal long GroupIndexBudgetBytes { get; init; } = DefaultGroupIndexBudgetBytes;

    /// <summary>
    /// Bytes ONE row is counted as before a single byte of that row's CONTENT: what the v7 block
    /// spent on it uncompressed — the fixed-width columns (@t 8, @l 1, @i 8, trace 16, span 8) plus
    /// one uint32 offset in each of the four string columns (@mt, @x, props, @svc). A page stores
    /// a row in far less, but the count is kept: it is the unit budgets were tuned in.
    ///
    /// <para>It is the base of a row's counted cost: a page is cut, and a group's budget spent, in
    /// these bytes plus the row's content. <c>SegmentBlockGeometryTests</c> holds the writer's
    /// count of the thinnest row to it.</para>
    /// </summary>
    internal const long FixedRowCostBytes = 8 + 1 + 8 + 16 + 8 + 4 * 4;   // 57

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
    // ordinal (file-order position, 0-based) of the block's first event, which says where
    // in the file's order a block's rows stand; the
    // timestamp lets it skip whole blocks outside a query window without decompressing.
    // Blocks are written in (ts, id) order, so MinTs is non-decreasing across the index.
    private readonly List<(long Offset, long MinTs, uint FirstOrdinal)> _blockIndex = new();
    private int _eventsFlushed;

    // ── Index groups ──────────────────────────────────────────────────────────
    // A group is a run of consecutive blocks plus the index sections built over exactly
    // those blocks' events. The ordinals a sink is handed stay FILE ordinals (see the ordinal
    // contract on WriteEvents).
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
    // The largest of the pages put into the file, built here or moved, and the widest: see SegmentInfo.
    private int      _largestPageStaged, _widestPageChunks;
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
    /// <para>ORDINAL CONTRACT (v7): the ordinal an index sink is handed with a row is the row's
    /// place in the FILE, even though the indexes are per group — the block index maps the same
    /// ordinals to blocks, and a group's first ordinal is in its directory entry.</para>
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
        var order = Identity(count);
        if (count > 1 && !IsAscending(hot, count)) Sort(hot, order);
        return order;
    }

    // A level split can enumerate an already ordered tier directly. Avoid a temporary
    // int per event (an LOH allocation for large tiers) while keeping the public API dense.
    internal static int[]? OrderForSplit(HotTierSegment hot)
    {
        int count = hot.Count;
        if (count <= 1 || IsAscending(hot, count)) return null;
        var order = Identity(count);
        Sort(hot, order);
        return order;
    }

    private static int[] Identity(int count)
    {
        var order = new int[count];
        for (int i = 0; i < count; i++) order[i] = i;
        return order;
    }

    private static void Sort(HotTierSegment hot, int[] order)
    {
        int count = order.Length;

        SortKey[] keys = LargeArrayPool<SortKey>.Shared.Rent(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                ref readonly LogEventHeader h = ref hot.GetHeader(i);
                keys[i] = new SortKey(h.TimestampUtcTicks, h.Id);
            }

            order.AsSpan().Sort(new SortKeyComparer(keys));
        }
        finally
        {
            LargeArrayPool<SortKey>.Shared.Return(keys);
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
        _sinkFactory = indexSink;
        if (WritesCountsSummary) _counts ??= new SegmentCountsBuilder();

        var pages = CopiesReadyPages ? source as IReadyPageSource : null;
        while (true)
        {
            // A whole page ahead is taken as it is where it can be; where it cannot, its rows
            // come one at a time below, and the question is not asked again until the next page.
            if (pages is not null && pages.TryPeekPage(out PageAhead ahead) &&
                TryCopyPage(pages, in ahead, ct))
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
            // distinct string per event, and a merge's table of strings EMPTIES itself when it
            // is full and keeps no long text (Utf8StringTable), so a merge whose vocabulary
            // exceeds it hands out fresh instances for values it had already collapsed.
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
                // index stays a single flat array, untouched by grouping.
                if (_sinkFactory is not null && GroupIsFull())
                    SealGroup();
            }

            // Push BEFORE staging, while the source's spans are still guaranteed valid. The
            // ordinal is the file ordinal (see the contract above) and groups always start on
            // a block boundary, so a group's rows never straddle the sink that owns them.
            EnsureSink()?.Add((uint)_eventsWritten, in ev);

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
    private bool TryCopyPage(IReadyPageSource pages, in PageAhead ahead, CancellationToken ct)
    {
        if (_packsHard && !ahead.PackedHard) return false;
        if (!FullEnough(ahead.Rows, ahead.StagedBytes)) return false;

        IReadyPageSink? ready = null;
        if (_sinkFactory is not null)
        {
            ready = EnsureSink() as IReadyPageSink;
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
                ready = EnsureSink() as IReadyPageSink;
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

        NotePage(page.StagedBytes, page.Stored);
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
    /// Opens the group's index sink on its first event, or on the first page moved into it. A
    /// fresh one for every group: what a sink holds while it is fed goes at the group's boundary.
    /// </summary>
    private ISegmentIndexSink? EnsureSink()
    {
        if (_sinkFactory is null) return null;
        return _sink ??= _sinkFactory();
    }

    /// <summary>
    /// Is the open group finished: is its payload budget spent, or does its index hold as much
    /// as a group's may (<see cref="DefaultGroupIndexBudgetBytes"/>)? Asked between two pages.
    /// </summary>
    private bool GroupIsFull() =>
        _groupPayloadBytes >= _groupBudget || (_sink is { } sink && sink.HeldBytes >= GroupIndexBudgetBytes);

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
            }
            _sink.Dispose();
            _sink = null;
        }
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
            _bw.Write(firstOrdinal);   // the file ordinal of the block's first row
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
            LargestPageStagedBytes = _largestPageStaged,
            WidestPageChunks       = _widestPageChunks,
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
    /// <summary>Test seam: what the memo of a row's template holds of buffer now (<see cref="Utf8Memo"/>).</summary>
    internal int TemplateMemoBytes => _tmplUtf8.BufferBytes;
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

    private void NotePage(int stagedBytes, ReadOnlySpan<byte> stored)
    {
        if (stagedBytes > _largestPageStaged) _largestPageStaged = stagedBytes;
        int chunks = PageFormat.ChunkCountOf(stored);
        if (chunks > _widestPageChunks) _widestPageChunks = chunks;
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
        // index-build memory tracks, not the packed size — which varies by an order of
        // magnitude with content.
        _groupEventCount   += (uint)n;
        _groupPayloadBytes += _stagedBytes;
        if (_blockMinTs < _groupMinTs) _groupMinTs = _blockMinTs;
        if (_blockMaxTs > _groupMaxTs) _groupMaxTs = _blockMaxTs;

        NotePage(_stagedBytes, _pageBytes.Written);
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
    ///
    /// <para>A LONG text (<see cref="PageBuilder.LongTextChars"/>) is a message of megabytes, and
    /// the memo holds no more of it than its bytes while its row is staged: it is counted before
    /// it is encoded (room for the worst spelling is three bytes a character — 24 MB held for a
    /// template of 8 MB for as long as the writer lived), the string itself is not remembered
    /// (in a merge nothing else holds it once its row is passed), and its buffer goes with the
    /// next text that is not long.</para>
    /// </summary>
    private sealed class Utf8Memo
    {
        private string? _value;
        private byte[]  _bytes = [];
        private int     _length;

        /// <summary>The size of the buffer held now.</summary>
        public int BufferBytes => _bytes.Length;

        /// <summary>The bytes a buffer may keep between texts: room for the longest text that is not long.</summary>
        private static readonly int KeptBytes = Encoding.UTF8.GetMaxByteCount(PageBuilder.LongTextChars);

        public ReadOnlySpan<byte> Encode(string? value)
        {
            if (string.IsNullOrEmpty(value)) return default;
            if (ReferenceEquals(value, _value)) return _bytes.AsSpan(0, _length);

            bool  isLong = value.Length > PageBuilder.LongTextChars;
            int   room   = isLong ? Encoding.UTF8.GetByteCount(value) : Encoding.UTF8.GetMaxByteCount(value.Length);
            if (_bytes.Length < room || (!isLong && _bytes.Length > KeptBytes))
                _bytes = new byte[Math.Max(room, 256)];
            _length = Encoding.UTF8.GetBytes(value.AsSpan(), _bytes);
            _value  = isLong ? null : value;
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
        // An abandoned write (source threw mid-stream) still owns the open group's sink, and
        // what it rented goes back only through its Dispose.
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
