using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Ameto.Core;
using Ameto.Storage.Columnar;

namespace Ameto.Storage;

/// <summary>
/// A cursor over ONE .seg file's events in file order, decoding a single block at a time.
///
/// <para>Owns its <see cref="SegmentReader"/> and, from the reading of its first block until its
/// last row is passed, one pooled block buffer with the page unpacked from it. The current row's
/// properties are handed out as a span into a buffer of the cursor's, so they are valid exactly
/// until the cursor moves — which is the lifetime <see cref="ISegmentEventSource"/> promises.</para>
/// </summary>
internal sealed class SegmentEventCursor : IDisposable
{
    private readonly SegmentReader              _reader;
    private readonly Dictionary<string, string> _stringDedup;
    /// <summary>The dedup table probed by UTF-8 bytes — see <see cref="Dedup"/>.</summary>
    private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<byte>> _dedupByUtf8;

    private byte[]            _block = [];
    private int               _blockLen;
    private int               _blockIndex = -1;
    private int               _row        = -1;
    private int               _rowCount;

    // Whether the block the cursor is at has been read. Until it is, the cursor's key is where
    // the file's block index says the block starts, which no row of the block sorts before.
    private bool              _opened;

    // The block is a page, read through its own reader, and the current row's properties are
    // rebuilt into a buffer that lives as long as the row does. Both are made when the file's
    // first block is read and given back, with the block's buffer, when its last row is passed:
    // a cursor holds nothing of its file before its turn comes, and nothing after.
    private PageReader?  _page;
    private PooledBytes? _props;

    /// <summary>
    /// Sort key of the current row — read eagerly so the heap never materialises a row. Before the
    /// cursor's block is read (<see cref="Opened"/>) it is a key no row of the block sorts before.
    /// </summary>
    public long  TsTicks { get; private set; }
    public ulong Id      { get; private set; }

    public SegmentEventCursor(SegmentReader reader, Dictionary<string, string> stringDedup)
    {
        _reader      = reader;
        _stringDedup = stringDedup;
        _dedupByUtf8 = stringDedup.GetAlternateLookup<ReadOnlySpan<byte>>();
    }

    public string FilePath => _reader.Info.FilePath;

    /// <summary>Advances to the next row, reading blocks as needed. False when the file is drained.</summary>
    public bool MoveNext()
    {
        if (_blockIndex < 0)
        {
            if (!Start()) return false;
        }
        else if (_opened)
        {
            if (!Step()) return false;
        }
        else if (_blockIndex >= _reader.BlockCount) return false;   // drained, and asked again

        if (!_opened) Open();
        return true;
    }

    // ── Read when its turn comes ─────────────────────────────────────────
    //
    // A merge of many files does not read them all at once: a file's rows are not needed until
    // every row before them has gone, and where a block starts is in the file's block index. So
    // a cursor stands BEFORE a block, keyed by that start, until the merge comes to it; only
    // then is the block read, and the key becomes its first row's. What a merge holds is then a
    // page of each file whose rows lie around the row in hand, not a page of every file.

    /// <summary>Whether the block the cursor is at has been read, so that <see cref="TsTicks"/> and <see cref="Id"/> are a row's.</summary>
    public bool Opened => _opened;

    /// <summary>Whether the cursor holds a page of its file: from its first block's reading until its last row is passed.</summary>
    public bool Holds => _page is not null;

    /// <summary>Puts the cursor before its file's first block, which is not read. False for a file with no block.</summary>
    public bool Start()
    {
        if (_reader.BlockCount == 0) return false;
        Before(0);
        return true;
    }

    private void Before(int block)
    {
        _blockIndex = block;
        _opened     = false;
        _row        = -1;
        _rowCount   = 0;
        TsTicks     = _reader.MinTimestampOfBlock(block);
        Id          = 0;
    }

    /// <summary>Reads the block the cursor stands before, and stands on its first row.</summary>
    public void Open()
    {
        _blockLen = _reader.ReadBlockInto(_blockIndex, ref _block);
        _page  ??= new PageReader();
        _props ??= new PooledBytes(4096);
        long  first;
        ulong firstId;
        try
        {
            _page.Open(_block.AsMemory(0, _blockLen));
            first   = _page.Timestamps[0];
            firstId = unchecked((ulong)_page.Ids[0]);
        }
        catch (InvalidDataException e) { throw Damaged(e); }

        // The key the cursor has until now is what placed it among the others. A row before it
        // would have been owed already, and handed out late. Refused before the key is touched:
        // the cursor still stands before the block, and reading it again refuses it again.
        if (first < TsTicks)
            throw new InvalidDataException(
                $"Block {_blockIndex} of {FilePath} has a row at {first}, before {TsTicks}, where the file's block index says the block starts");

        _rowCount = _page.RowCount;
        _row      = 0;
        TsTicks   = first;
        Id        = firstId;
        _opened   = true;
    }

    /// <summary>
    /// Passes the current row. True while the file has more: the cursor is then on the next row of
    /// its page, or before the next block, which is not read (<see cref="Opened"/>). False once the
    /// last row is passed, and what the cursor held of the file is given back.
    /// </summary>
    public bool Step()
    {
        Debug.Assert(_opened, "a row is passed, and no block was read");
        if (_row + 1 < _rowCount)
        {
            _row++;
            try
            {
                TsTicks = _page!.Timestamps[_row];
                Id      = unchecked((ulong)_page.Ids[_row]);
            }
            catch (InvalidDataException e) { throw Damaged(e); }
            return true;
        }
        if (_blockIndex + 1 < _reader.BlockCount)
        {
            Before(_blockIndex + 1);
            return true;
        }
        Release();
        _blockIndex = _reader.BlockCount;   // past the last: there is no block to stand before
        return false;
    }

    /// <summary>Gives back the block's buffer and everything the page was unpacked into.</summary>
    private void Release()
    {
        if (_block.Length > 0) { ArrayPool<byte>.Shared.Return(_block); _block = []; }
        _blockLen = 0;
        _page?.Dispose();  _page  = null;
        _props?.Dispose(); _props = null;
        _opened   = false;
        _row      = -1;
        _rowCount = 0;
    }

    private InvalidDataException Damaged(InvalidDataException inner) =>
        new($"Block {_blockIndex} of {FilePath} does not read: {inner.Message}", inner);

    /// <summary>The current row of a page. Its properties are rebuilt, byte for byte, into this cursor's buffer.</summary>
    private SegmentEventRef CurrentOfPage(PageReader page, PooledBytes props)
    {
        try
        {
            int i = _row;
            page.TryGetTraceId(i, out ulong trHi, out ulong trLo);
            string  template = Dedup(page.Template(i)) ?? string.Empty;
            string? service  = Dedup(page.Service(i));

            props.Clear();
            page.WriteProperties(i, props);
            return new SegmentEventRef(Id, TsTicks, (LogLevel)page.Levels[i], trHi, trLo, page.SpanId(i),
                                       template, service, props.Written, page.ExceptionPayload(i));
        }
        catch (InvalidDataException e) { throw Damaged(e); }
    }

    // ── A page taken whole ────────────────────────────────────────────────

    /// <summary>
    /// Whether the current row is the first of a page that can be handed over as it is stored:
    /// its frame holds the page and nothing after it.
    /// </summary>
    public bool AtPageStart => _opened && _row == 0 && _page!.PageLength == _blockLen;

    /// <summary>Rows of the page the current row is in.</summary>
    public int PageRows => _rowCount;

    /// <summary>What the page stands for in a group's budget: its rows as their writer staged them.</summary>
    public int PageStagedBytes => _reader.StagedBytesOfBlock(_blockIndex);

    /// <summary>Whether the file was packed at a merge's level.</summary>
    public bool PackedHard => _reader.PackedHard;

    /// <summary>Sort key of the page's last row, which is its largest.</summary>
    public long PageLastTs
    {
        get
        {
            try { return _page!.Timestamps[_rowCount - 1]; }
            catch (InvalidDataException e) { throw Damaged(e); }
        }
    }

    /// <inheritdoc cref="PageLastTs"/>
    public ulong PageLastId
    {
        get
        {
            try { return unchecked((ulong)_page!.Ids[_rowCount - 1]); }
            catch (InvalidDataException e) { throw Damaged(e); }
        }
    }

    // The index group the open block lies in: this one or a later one, since blocks are read in
    // order. And the group a sink was last asked about, with what it said.
    private int  _groupAt;
    private int  _askedGroup = -1;
    private bool _askedGoes;

    private int GroupOfPage()
    {
        if (!_reader.GroupsCoverBlocks) return -1;
        var groups = _reader.Groups;
        while (_groupAt < groups.Length && _blockIndex >= groups[_groupAt].FirstBlock + groups[_groupAt].BlockCount)
            _groupAt++;
        return _groupAt < groups.Length && _blockIndex >= groups[_groupAt].FirstBlock ? _groupAt : -1;
    }

    private struct SectionAsk(IReadyPageSink sink, int pages, int page)
    {
        public readonly IReadyPageSink Sink  = sink;
        public readonly int            Pages = pages, Page = page;
    }

    /// <summary>
    /// Whether <paramref name="sink"/> can take the index of the current page as its file has it.
    /// The section is read through once a group: the answer is kept for the group's other pages,
    /// and holds for every sink of one writer, which makes them alike.
    /// </summary>
    public bool IndexGoesTo(IReadyPageSink sink)
    {
        int group = GroupOfPage();
        if (group < 0) return false;
        if (group != _askedGroup)
        {
            var ask = new SectionAsk(sink, _reader.Groups[group].BlockCount, 0);
            _askedGoes = _reader.ReadIndexSection(group, ref ask,
                static (ReadOnlySpan<byte> section, ref SectionAsk a) => !section.IsEmpty && a.Sink.Accepts(section, a.Pages));
            _askedGroup = group;
        }
        return _askedGoes;
    }

    /// <summary>
    /// Hands the current page over as it is stored, checked against its checksums first; its
    /// index goes to <paramref name="sink"/> and its rows are counted into
    /// <paramref name="counts"/>, where there is one. The bytes are this cursor's block buffer:
    /// valid until the cursor moves.
    /// </summary>
    public ReadyPage TakePage(IReadyPageSink? sink, SegmentCountsBuilder? counts)
    {
        var page = _page!;
        try
        {
            page.CheckStreams();

            // The two things a file says of its rows beside holding them: its lowest level, and
            // how many rows each service logged at each level in each stretch of time.
            var levels     = page.Levels;
            var timestamps = page.Timestamps;
            int minLevel   = int.MaxValue;
            for (int i = 0; i < levels.Length; i++)
            {
                int level = levels[i];
                if (level < minLevel) minLevel = level;
                counts?.Add(timestamps[i], (byte)level, page.Service(i));
            }

            if (sink is not null)
            {
                int group = GroupOfPage();
                var g     = _reader.Groups[group];
                var ask   = new SectionAsk(sink, g.BlockCount, _blockIndex - g.FirstBlock);
                _reader.ReadIndexSection(group, ref ask, static (ReadOnlySpan<byte> section, ref SectionAsk a) =>
                {
                    a.Sink.AddPage(section, a.Pages, a.Page);
                    return true;
                });
            }

            return new ReadyPage(_block.AsSpan(0, _blockLen), _rowCount, PageStagedBytes,
                                 page.MinTimestamp, page.MaxTimestamp, (LogLevel)minLevel);
        }
        catch (InvalidDataException e) { throw Damaged(e); }
    }

    /// <summary>Leaves the current page: the next <see cref="MoveNext"/> opens the block after it.</summary>
    public void SkipPage() => _row = _rowCount - 1;

    /// <summary>Materialises the current row. Valid until the next <see cref="MoveNext"/>.</summary>
    public SegmentEventRef Current => CurrentOfPage(_page!, _props!);

    /// <summary>
    /// Entries the shared dedup table may hold before it is emptied. Matches
    /// <see cref="StringInternPool"/>'s ceiling, and for the same reason: past it the values are
    /// not a vocabulary any more.
    /// </summary>
    private const int MaxDedupEntries = 65_536;

    /// <summary>
    /// Collapses repeated template / service strings across blocks AND across the merge's source
    /// files. A day's segments share a handful of templates between them, so a merged file's
    /// distinct vocabulary is a rounding error against its event count.
    ///
    /// <para>The lookup is BY UTF-8, straight off the block where the value already lies. This
    /// used to decode first and deduplicate the result, which ran Encoding.UTF8.GetString for
    /// every string of every event and then handed the fresh instance to the GC the moment the
    /// table produced the one already on the heap — two strings per merged event, eight million
    /// Gen0 strings across a four-million-event file, not one of them ever read. Probing through
    /// an alternate comparer over the byte spelling builds a string once per DISTINCT value,
    /// which is what deduplicating was always supposed to mean.</para>
    ///
    /// <para>BOUNDED, because the table is otherwise the one thing in the merge that is not
    /// O(block + group): it retains an entry per DISTINCT template for the whole merge, and a
    /// template built by interpolation is distinct per event — the shape
    /// <see cref="StringInternPool"/>'s exhaustion warning exists for. At ~240 B an entry that
    /// extrapolates to the better part of a gigabyte across a full-sized merged file, which
    /// would silently reintroduce the memory ceiling the streaming merge removed. Dedup is a
    /// pure allocation optimisation — nothing is correct or incorrect about the result — so the
    /// table is simply emptied at the cap and refills with whatever the merge is seeing now.
    /// The dictionary keeps its buckets; what is released is the strings, which are the bulk.</para>
    /// </summary>
    private string? Dedup(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty) return null;
        if (_dedupByUtf8.TryGetValue(utf8, out var pooled)) return pooled;
        if (_stringDedup.Count >= MaxDedupEntries) _stringDedup.Clear();

        // Inserted through the STRING key, deliberately, so the entry holds one instance.
        // Going in through _dedupByUtf8[utf8] looks like it saves work — the bucket is found
        // by hashing the bytes where they lie — but the alternate lookup has no key to store,
        // so it asks the comparer for one: IAlternateEqualityComparer.Create runs
        // Encoding.UTF8.GetString a SECOND time and the entry ends up as two distinct strings
        // with identical content, the created one as the value and the comparer's as the key.
        // Filling the table to MaxDedupEntries with 44-char interpolated templates measured
        // 18.49 MB retained that way against 10.50 MB this way, and 33.35 MB allocated
        // against 25.35 MB. Per distinct value, not per event — but the table retains every
        // entry until the cap empties it, so the duplicate is retained too.
        //
        // The string key costs one transcode to hash, into the comparer's 512-byte stack
        // scratch — no allocation, and templates and service names sit far inside it. Identity
        // is unaffected: `created` is both what the table keeps and what the caller is handed.
        string created = Encoding.UTF8.GetString(utf8);
        _stringDedup[created] = created;
        return created;
    }

    public void Dispose()
    {
        Release();
        _reader.Dispose();
    }
}

/// <summary>
/// Ordinal string equality with a UTF-8 alternate, so a string-keyed table can be PROBED with the
/// bytes of a segment column and only build a string when the value turns out to be one it has
/// not seen.
///
/// <para>The two sides agree because they hash the same thing — the UTF-8 spelling. The string
/// side pays a transcode into scratch, which happens once per DISTINCT value on insert; the span
/// side, the one running twice per merged event, hashes the block's bytes where they lie.</para>
///
/// <para>Insertion goes through the string key even though the alternate would skip that
/// transcode, because <see cref="Create"/> is how the alternate obtains a key to store and it
/// transcodes as well — into a second heap string the entry then retains. A stack scratch buffer
/// once per distinct value is the cheaper half of that trade; the measurement is on
/// <c>SegmentEventCursor</c>'s <c>_stringDedup</c> insert (18.49 MB retained the other way
/// against 10.50 MB this way), which is a private member and so is named rather than linked.</para>
/// </summary>
internal sealed class Utf8StringComparer : IEqualityComparer<string>,
                                           IAlternateEqualityComparer<ReadOnlySpan<byte>, string>
{
    public static readonly Utf8StringComparer Instance = new();
    private Utf8StringComparer() { }

    /// <summary>Templates and service names sit far inside this; longer values borrow from the pool.</summary>
    private const int StackScratch = 512;

    public bool Equals(string? x, string? y) => string.Equals(x, y, StringComparison.Ordinal);

    public int GetHashCode(string value)
    {
        int needed = Encoding.UTF8.GetByteCount(value);
        byte[]? rented = null;
        Span<byte> scratch = stackalloc byte[StackScratch];
        if (needed > StackScratch) scratch = rented = ArrayPool<byte>.Shared.Rent(needed);
        try
        {
            int written = Encoding.UTF8.GetBytes(value, scratch);
            return HashUtf8(scratch[..written]);
        }
        finally { if (rented is not null) ArrayPool<byte>.Shared.Return(rented); }
    }

    public string Create(ReadOnlySpan<byte> utf8) => Encoding.UTF8.GetString(utf8);

    public int GetHashCode(ReadOnlySpan<byte> utf8) => HashUtf8(utf8);

    public bool Equals(ReadOnlySpan<byte> utf8, string other)
    {
        // A yes here is final, and for the ASCII that a template or a service name almost always
        // is, that settles the comparison against the UTF-16 string with no buffer at all. A no is
        // not an answer — Ascii.Equals also reports false when either side simply is not ASCII —
        // so anything it rejects is decided on the decoded text.
        if (Ascii.Equals(utf8, other.AsSpan())) return true;
        if (other.Length > utf8.Length) return false;   // UTF-8 never spends fewer bytes than UTF-16 units

        char[]? rented = null;
        Span<char> scratch = stackalloc char[StackScratch];
        int needed = Encoding.UTF8.GetMaxCharCount(utf8.Length);
        if (needed > StackScratch) scratch = rented = ArrayPool<char>.Shared.Rent(needed);
        try
        {
            int written = Encoding.UTF8.GetChars(utf8, scratch);
            return other.AsSpan().SequenceEqual(scratch[..written]);
        }
        finally { if (rented is not null) ArrayPool<char>.Shared.Return(rented); }
    }

    private static int HashUtf8(ReadOnlySpan<byte> utf8)
    {
        var hash = new HashCode();
        hash.AddBytes(utf8);
        return hash.ToHashCode();
    }
}

/// <summary>What a merge has ahead of it when the rows to come are one whole page of one source.</summary>
/// <param name="Rows">Rows of the page.</param>
/// <param name="StagedBytes">The page's rows as their writer staged them: the unit of a page's cut and of a group's budget.</param>
/// <param name="PackedHard">Whether the page's file was packed at a merge's level.</param>
internal readonly record struct PageAhead(int Rows, int StagedBytes, bool PackedHard);

/// <summary>
/// A page handed over as its file stores it, with what a writer records of a page it did not
/// build. Valid until the source it came from is asked for anything else.
/// </summary>
internal readonly ref struct ReadyPage(
    ReadOnlySpan<byte> stored, int rows, int stagedBytes, long minTimestamp, long maxTimestamp, LogLevel minLevel)
{
    public readonly ReadOnlySpan<byte> Stored       = stored;
    public readonly int                Rows         = rows;
    public readonly int                StagedBytes  = stagedBytes;
    public readonly long               MinTimestamp = minTimestamp;
    public readonly long               MaxTimestamp = maxTimestamp;
    public readonly LogLevel           MinLevel     = minLevel;
}

/// <summary>
/// An event source that can hand over A WHOLE PAGE where the rows to come are one: a merge, at
/// the places where its sources do not run into each other. A writer asks before each row
/// (<see cref="TryPeekPage"/>), and either takes the page as it is stored or goes on pulling
/// rows — the page's rows then come one at a time like any others.
/// </summary>
internal interface IReadyPageSource
{
    /// <summary>
    /// Whether the rows to come next are exactly one page of one source, none of them read yet
    /// and all of them before the next row of every other source. Nothing is consumed.
    /// </summary>
    bool TryPeekPage(out PageAhead page);

    /// <summary>Whether <paramref name="sink"/> can take the index of the page <see cref="TryPeekPage"/> saw, as its file has it.</summary>
    bool IndexGoesTo(IReadyPageSink sink);

    /// <summary>
    /// Takes the page <see cref="TryPeekPage"/> saw: the source moves past it. Its index goes to
    /// <paramref name="sink"/> and its rows are counted into <paramref name="counts"/>, where
    /// there is one of either.
    /// </summary>
    ReadyPage TakePage(IReadyPageSink? sink, SegmentCountsBuilder? counts);
}

/// <summary>
/// A k-way merge of several .seg files, presented as one <see cref="ISegmentEventSource"/> in
/// (timestamp, id) order.
///
/// <para>This is what makes a merged segment's size a POLICY question instead of a memory one.
/// Compaction used to read every source with <c>ReadAllRaw</c> into a managed
/// <c>List&lt;RawSegmentEvent&gt;</c>, copy that into a <see cref="HotTierSegment"/> and index the
/// result as one batch — peak ≈ 3× the batch, hence the 32 MB / 100k-event caps and the co-fit
/// gate that excluded dense segments from compaction altogether. Here the resident set is one
/// unpacked page of each source WHOSE ROWS LIE AROUND THE ROW IN HAND, plus the writer's own: a
/// source is read when the merge comes to its rows and gives back what it held after its last
/// (<see cref="SegmentEventCursor"/>). What a merge holds is so counted by how many of its files
/// lie over one another in time (<see cref="MostSourcesHeldAtOnce"/>), not by how many there
/// are, and the planner bounds exactly that (<c>StorageEngine.MergeSourceBytes</c>); the merged
/// file can be a day long and nothing grows with it.</para>
///
/// <para>Sources must already be sorted by (timestamp, id) — every .seg is, because
/// <see cref="SegmentWriter"/> only ever writes in that order. The heap therefore produces a
/// globally sorted stream, which the writer needs for the block zone map to stay monotonic.</para>
///
/// <para>Takes ownership of the readers: <see cref="Dispose"/> closes them, which on Windows is
/// what finally allows the source files to be deleted.</para>
/// </summary>
public sealed class MergingSegmentEventSource : ISegmentEventSource, IReadyPageSource, IDisposable
{
    private readonly SegmentEventCursor[] _cursors;
    private readonly int[]                _heap;      // cursor indices, min-heap on (ts, id, index)
    private          int                  _heapCount;
    private          bool                 _advancePending;
    private          bool                 _pageTaken;   // what is pending is a whole page of the top cursor, not one row
    private          int                  _holding, _mostHolding;

    /// <summary>
    /// The most sources that held a page of their file at one time. A source holds one from the
    /// reading of its first block until its last row is passed, so this is how many of the files
    /// lie over one another in time at the most — which is what a merge's memory is counted by,
    /// not how many files it has.
    /// </summary>
    internal int MostSourcesHeldAtOnce => _mostHolding;

    internal MergingSegmentEventSource(IReadOnlyList<SegmentReader> readers)
    {
        // One dedup table for the whole merge: templates and service names repeat across every
        // source file, so sharing it is what keeps string allocation proportional to distinct
        // values instead of to events. Keyed for probing BY UTF-8 (see SegmentEventCursor.Dedup),
        // which is what makes that sentence true rather than merely intended.
        var dedup = new Dictionary<string, string>(Utf8StringComparer.Instance);

        _cursors = new SegmentEventCursor[readers.Count];
        _heap    = new int[readers.Count];
        for (int i = 0; i < readers.Count; i++)
            _cursors[i] = new SegmentEventCursor(readers[i], dedup);

        // No file is read here. Each source stands before its first block, keyed by where its
        // block index says that block starts, and is read when the merge comes to it (Settle).
        for (int i = 0; i < readers.Count; i++)
            if (_cursors[i].Start()) _heap[_heapCount++] = i;
        for (int i = _heapCount / 2 - 1; i >= 0; i--) SiftDown(i);
    }

    /// <summary>
    /// Opens every source file and merges them; throws (having closed whatever it opened) if any
    /// file cannot be opened. The engine's own merge opens its sources during PLANNING instead, so
    /// an unreadable one can be skip-listed before a manifest is written. Opening a file reads
    /// its header and its block index, and none of its blocks: a block that does not read is
    /// found when the merge comes to it.
    /// </summary>
    public static MergingSegmentEventSource Open(IReadOnlyList<string> filePaths)
    {
        var readers = new List<SegmentReader>(filePaths.Count);
        try
        {
            foreach (var path in filePaths) readers.Add(SegmentReader.Open(path));
            return new MergingSegmentEventSource(readers);
        }
        catch
        {
            foreach (var r in readers) r.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Moves the top cursor past what was handed out last, a row or a whole page. The previous
    /// event's properties pointed into that cursor's block buffer, and so do a page's bytes, so
    /// the cursor may only advance once the caller has come back for more.
    /// </summary>
    private void Advance()
    {
        if (!_advancePending) return;
        _advancePending = false;

        var top = _cursors[_heap[0]];
        if (_pageTaken)
        {
            _pageTaken = false;
            top.SkipPage();
        }
        if (top.Step()) SiftDown(0);
        else
        {
            _holding--;
            _heap[0] = _heap[--_heapCount];
            if (_heapCount > 0) SiftDown(0);
        }
        Settle();
    }

    /// <summary>
    /// Reads the block of the source on top, while that source stands before one. Its key was
    /// where the block starts and becomes its first row's, which is that or later, so the source
    /// may sink and leave another on top: until the one on top has a row. The others are not
    /// read: a key that is not after any row of the block is enough to keep a source below.
    /// </summary>
    private void Settle()
    {
        while (_heapCount > 0 && !_cursors[_heap[0]].Opened) Read(0);
    }

    /// <summary>Reads the block the source in <paramref name="slot"/> of the heap stands before, and puts the source where its first row's key belongs.</summary>
    private void Read(int slot)
    {
        var  c    = _cursors[_heap[slot]];
        bool held = c.Holds;
        c.Open();
        if (!held && ++_holding > _mostHolding) _mostHolding = _holding;
        SiftDown(slot);
    }

    bool IReadyPageSource.TryPeekPage(out PageAhead page)
    {
        Advance();
        Settle();
        page = default;
        if (_heapCount == 0) return false;

        int top = _heap[0];
        var c   = _cursors[top];
        if (!c.AtPageStart) return false;

        if (!PageEndsBeforeTheRest(top)) return false;

        page = new PageAhead(c.PageRows, c.PageStagedBytes, c.PackedHard);
        return true;
    }

    /// <summary>
    /// Whether the last row of cursor <paramref name="top"/>'s page sorts before the next row of
    /// every other source, in the order of <see cref="Less"/>. Of a heap, the two under its top
    /// are the smallest of the rest.
    ///
    /// <para>One of them may stand before a block it has not read. Its key is where that block
    /// starts, which is not after its next row: a page that ends before that time ends before
    /// the row, and the source stays unread while the page is moved — which is how sources that
    /// follow one another are merged with one of them in hand. Only a page that ends AT that
    /// time needs the row's id, and the block is read for it.</para>
    /// </summary>
    private bool PageEndsBeforeTheRest(int top)
    {
        var   page = _cursors[top];
        long  ts   = page.PageLastTs;
        for (int slot = 1; slot <= 2 && slot < _heapCount; )
        {
            int b    = _heap[slot];
            var next = _cursors[b];
            if (ts != next.TsTicks)
            {
                if (ts > next.TsTicks) return false;
                slot++;
                continue;
            }
            if (!next.Opened)
            {
                // Its key rises to its first row's, so the two under the top may be others now.
                Read(slot);
                slot = 1;
                continue;
            }
            ulong id = page.PageLastId;
            if (id != next.Id ? id > next.Id : top > b) return false;
            slot++;
        }
        return true;
    }

    bool IReadyPageSource.IndexGoesTo(IReadyPageSink sink) => _cursors[_heap[0]].IndexGoesTo(sink);

    ReadyPage IReadyPageSource.TakePage(IReadyPageSink? sink, SegmentCountsBuilder? counts)
    {
        var page = _cursors[_heap[0]].TakePage(sink, counts);
        _advancePending = true;
        _pageTaken      = true;
        return page;
    }

    public bool TryReadNext(out SegmentEventRef ev)
    {
        Advance();
        Settle();

        if (_heapCount == 0) { ev = default; return false; }

        ev = _cursors[_heap[0]].Current;
        _advancePending = true;
        return true;
    }

    /// <summary>(ts, id, cursor) ordering — the cursor index breaks exact ties deterministically.</summary>
    private bool Less(int a, int b)
    {
        var ca = _cursors[a];
        var cb = _cursors[b];
        if (ca.TsTicks != cb.TsTicks) return ca.TsTicks < cb.TsTicks;
        if (ca.Id      != cb.Id)      return ca.Id      < cb.Id;
        return a < b;
    }

    private void SiftDown(int i)
    {
        while (true)
        {
            int l = 2 * i + 1, r = l + 1, m = i;
            if (l < _heapCount && Less(_heap[l], _heap[m])) m = l;
            if (r < _heapCount && Less(_heap[r], _heap[m])) m = r;
            if (m == i) return;
            (_heap[i], _heap[m]) = (_heap[m], _heap[i]);
            i = m;
        }
    }

    public void Dispose()
    {
        foreach (var c in _cursors) c.Dispose();
    }
}
