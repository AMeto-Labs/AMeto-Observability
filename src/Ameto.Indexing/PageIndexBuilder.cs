using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using Ameto.Core;
using Ameto.Storage;

namespace Ameto.Indexing;

/// <summary>
/// Builds the page index of ONE INDEX GROUP (<see cref="PageIndexFormat"/>): the writer pushes
/// each event in, says where a page ends (<see cref="EndPage"/>), and asks for the section when
/// the group is sealed.
///
/// <para>What it holds while it works is one page's worth: three sets of 64-bit hashes — the
/// page's distinct terms, trigrams and kept grams — and the filters of the pages already ended.
/// A page that ends turns its sets into three Bloom filters sized for exactly what they hold,
/// and the sets are emptied. So build memory does not grow with the group, and a filter is never
/// asked to hold more than it was sized for: there is no forecast to get wrong. Beside them it
/// keeps the group's buckets and the names of its properties — one hash for every distinct
/// name, not for every row, and no more of them than <see cref="PageIndexFormat.MaxListed"/>:
/// a group whose rows each bring names of their own has as many names as rows, and a list that
/// met a name it had no room for says so in the section instead of growing with them.</para>
///
/// <para>The terms are <see cref="IndexWalk"/>'s. This class
/// only decides what a term becomes: a (bucket, value) under its folded spelling, and — for text a
/// filter may search in — the text's trigrams and kept grams.</para>
/// </summary>
public sealed class PageIndexBuilder : IndexWalk, ISegmentIndexSink, IReadyPageSink
{
    private readonly PageIndexOptions _options;
    private readonly Microsoft.Extensions.Logging.ILogger? _log;
    private readonly IndexCounters? _counters;
    private readonly int _termProbes, _trigramProbes, _gramProbes;

    /// <summary>
    /// The most of a text — bytes of UTF-8, or units of a template — that is folded and cut in
    /// one piece. Folding takes a unit a character and cutting eight bytes a gram, with as much
    /// again while the grams are chosen: scratch of some twenty times the text, which for a body
    /// of megabytes was the largest thing a build held. A longer text goes a window at a time
    /// (<see cref="LargeText(ReadOnlySpan{byte}, bool, bool)"/>) and leaves in the page exactly
    /// what it would have left whole.
    /// </summary>
    internal const int TextWindow = 8 * 1024;

    /// <summary><see cref="TextWindow"/>, or what a test of the windows sets in its place: never under 128.</summary>
    internal int Window { get => _window; init => _window = Math.Max(128, value); }
    private readonly int _window = TextWindow;

    /// <summary>
    /// The units a window is given of the one before it: as many as a run of
    /// <see cref="PageIndexOptions.GramWindow"/> grams that begins in one window may reach into
    /// the next, less one — so that every such run lies whole in some window. That is three at
    /// the least, a gram being four units or more, and a trigram that lies across two windows
    /// needs two.
    /// </summary>
    private readonly int _overlap;

    /// <summary>
    /// The most entries of a page that one of its filters is sized for, and the most a builder
    /// keeps of them to count (<see cref="Entries"/>): 2 MB a filter. A page of the usual size
    /// reaches it in one case only. It is closed at 512 KB of rows; text in which no two grams
    /// are alike keeps two grams in nine, 116 thousand, and text in an alphabet has far fewer
    /// trigrams than letters. The case is text in a script of thousands of signs — Chinese,
    /// Japanese — that does not repeat itself: three bytes a sign, 170 thousand signs in such
    /// a page, and as many trigrams. Every other page past the bound holds one row of megabytes:
    /// an array of a million numbers, a body of text that does not repeat itself. Kept exactly,
    /// its entries took four to eight times the value's own size, and its filters a third of it
    /// in the file.
    ///
    /// <para>Such a page's filter is the size of one with this many entries and is given all the
    /// page has. So it is never wrong about what the page holds, and is wrong more often about
    /// what it does not: with twice the entries a filter of ten bits an entry says yes to one
    /// question in seven it should refuse, with four times to two in three. A search then reads
    /// the page to find out, which is what it did before there was a filter.</para>
    /// </summary>
    internal const int PageEntries = 131_072;

    /// <summary><see cref="PageEntries"/>, or what a test sets in its place: never under 1.</summary>
    internal int MaxPageEntries { get => _maxEntries; init => _maxEntries = Math.Max(1, value); }
    private readonly int _maxEntries = PageEntries;

    /// <summary>The ranges a page lists at most (<see cref="PageIndexFormat.MaxPageRanges"/>), or what a test sets in its place.</summary>
    internal int MaxPageRanges { get; init; } = PageIndexFormat.MaxPageRanges;

    /// <summary>
    /// Pages this builder ended with more entries than a filter is sized for (<see cref="PageEntries"/>):
    /// in any of the three. Counted for the process too (<see cref="IndexCounters.OverfullPages"/>).
    /// </summary>
    public int OverfullPages { get; private set; }

    // The page being filled.
    private Entries _terms, _trigrams, _grams;
    private Set64 _buckets;                    // of the whole group: the buckets values were filed in, as many as a list holds
    private Set64 _names;                      // of the whole group: the keys of the events' own maps, likewise
    private Set64 _texts;                      // of the whole group: those of the buckets a STRING was filed in, likewise
    private bool  _bucketsCut, _namesCut, _textsCut;   // a list met an entry it had no room for: PageIndexFormat.MaxListed
    private RangeTable _ranges;                // of the page being filled: what the numbers under each bucket lie between
    private ulong _topBucket;                  // the key the walk is under, hashed,
    private int   _topLength = -1;             // and its length: see TopLevelKey
    private int   _rows;
    private int   _once;                       // what this page has been given already: see the Once* bits
    private const int OnceException = 1, OnceTrue = 2, OnceFalse = 4;

    // The pages already ended: their filters end to end, their ranges end to end, and four sizes
    // a page — the fourth the bytes of its ranges, with PageIndexFormat.RangesCut where they were cut.
    private byte[] _filters = LargeArrayPool<byte>.Shared.Rent(64 * 1024);
    private int    _filtersLength;
    private byte[] _rangeBlocks = LargeArrayPool<byte>.Shared.Rent(1024);
    private int    _rangeBlocksLength;
    private int[]  _sizes = new int[4 * 64];
    private int    _pages;

    // Scratch, grown on demand — and no further than a window of text needs (TextWindow): a text
    // longer than that is folded, hashed and cut a window at a time.
    private byte[]  _fold  = new byte[256];    // a value's folded text, UTF-8
    private char[]  _units = new char[256];    // the same text, one UTF-16 unit per scalar
    private ulong[] _kept  = new ulong[256];   // the kept grams of one text

    // TEXT ALREADY CUT INTO GRAMS IN THIS PAGE. Most values of a page repeat — a method, a status,
    // a path — and the grams of a text are the same wherever it stands, so a text the page has
    // been given is not cut again. Kept by its bytes, not by a hash of them: a text skipped for
    // another one's sake would be a text the page then denies holding. Direct-mapped and of fixed
    // width, so it costs one comparison and never grows; a longer text is cut every time.
    private const int MemoSlots = 1024, MemoWidth = 96;
    // Rent only when indexing short text. A slot is valid only after its length has
    // been set by this builder; the length table starts empty and is reset per page.
    private byte[]? _memo;
    private readonly byte[]    _memoLength = new byte[MemoSlots];
    private readonly string?[] _templates  = new string?[TemplateSlots];   // by reference: templates are pooled
    private const int TemplateSlots = 256;

    /// <summary>
    /// A template of more characters is not remembered. It is never the same string twice: the
    /// pool a flush reads its templates from takes none longer than a third of this
    /// (<see cref="StringInternPool.DefaultMaxPooledTextChars"/>), and a merge's table of strings
    /// none of more bytes. A slot would only hold its string — two bytes a character of a message
    /// of megabytes — until the page ends, and in a merge nothing else holds it once its row is
    /// staged.
    /// </summary>
    internal const int RememberedTemplateChars = 3 * StringInternPool.DefaultMaxPooledTextChars;
    private bool _memoUsed, _templatesUsed;

    private long _malformedExceptions;
    private uint _firstMalformedOrdinal;
    private int  _firstMalformedBytes;
    private bool _written, _disposed;

    private static readonly ulong LevelBucket    = PageIndexFormat.Bucket("@l"u8);
    private static readonly ulong TemplateBucket = PageIndexFormat.Bucket(PageIndexFormat.TemplateBucket);
    private static readonly ulong ExceptionTerm  = PageIndexFormat.Term(PageIndexFormat.Bucket("@x.exists"u8), PageIndexFormat.Value("TRUE"u8));
    private static readonly ulong TrueValue      = PageIndexFormat.Value("\0TRUE"u8);
    private static readonly ulong FalseValue     = PageIndexFormat.Value("\0FALSE"u8);
    private static readonly ulong NullValue      = PageIndexFormat.Value("\0NULL"u8);

    /// <param name="counters">What the process counts across its builders, or null for a builder
    /// that stands alone; this one's own count is <see cref="MalformedExceptionPayloads"/> either way.</param>
    public PageIndexBuilder(int maxFlattenDepth = IndexingOptions.DefaultMaxPropertyFlattenDepth,
                            PageIndexOptions? options = null,
                            Microsoft.Extensions.Logging.ILogger? log = null,
                            IndexCounters? counters = null)
        : base(maxFlattenDepth)
    {
        _options = options ?? PageIndexOptions.Default;
        _options.Validate();
        _log      = log;
        _counters = counters;

        _termProbes    = PageIndexFormat.Probes(_options.TermBits);
        _trigramProbes = PageIndexFormat.Probes(_options.TrigramBits);
        _gramProbes    = PageIndexFormat.Probes(_options.GramBits);
        _overlap       = _options.GramWindow + _options.GramLength - 2;

        _terms    = new Entries(16 * 1024);
        _trigrams = new Entries(_trigramProbes == 0 ? 16 : 16 * 1024);
        _grams    = new Entries(_gramProbes == 0 ? 16 : 4 * 1024);

        // The header's buckets are known to every group, filed in or not: of them the walk's rule
        // is whole — a row that has the field files it — so "no page holds it" is an answer even
        // where no row of the group had the field at all.
        _buckets = new Set64(256);
        _buckets.Add(LevelBucket);
        _buckets.Add(TemplateBucket);
        _buckets.Add(PageIndexFormat.Bucket("@x.exists"u8));
        _buckets.Add(PageIndexFormat.Bucket("@x.type"u8));
        _buckets.Add(PageIndexFormat.Bucket("@x.inner.type"u8));
        _buckets.Add(PageIndexFormat.Bucket("@tr"u8));
        _buckets.Add(PageIndexFormat.Bucket("@sp"u8));
        _buckets.Add(PageIndexFormat.Bucket("@service"u8));

        _names  = new Set64(64);
        _texts  = new Set64(64);
        _ranges = new RangeTable(64);
    }

    /// <summary>Pages ended so far.</summary>
    public int Pages => _pages;

    /// <summary>Rows whose exception column delivery cannot read (see <see cref="IndexWalk"/>).</summary>
    public long MalformedExceptionPayloads => _malformedExceptions;

    public void Add(uint fileOrdinal, in SegmentEventRef ev)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_written) throw new InvalidOperationException("The section of this group has been written.");
        Walk(fileOrdinal, in ev);
        _rows++;
    }

    /// <summary>
    /// The rows added since the last call are one page of the file, and the next row starts
    /// another. A call with no row since the last one adds no page.
    /// </summary>
    public void EndPage()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_rows == 0) return;

        int terms    = _terms.FilterBytes(_options.TermBits);
        int trigrams = _trigrams.FilterBytes(_options.TrigramBits);
        int grams    = _grams.FilterBytes(_options.GramBits);
        if (_terms.Overfull || _trigrams.Overfull || _grams.Overfull)
        {
            OverfullPages++;
            _counters?.NoteOverfullPage();
        }

        var page = NextPage(terms, trigrams, grams, _ranges.Count * PageIndexFormat.RangeEntry, _ranges.Cut, out var ranges);
        page.Clear();
        _terms.WriteTo(page[..terms], _termProbes);
        _trigrams.WriteTo(page.Slice(terms, trigrams), _trigramProbes);
        _grams.WriteTo(page.Slice(terms + trigrams, grams), _gramProbes);
        _ranges.WriteTo(ranges);

        _terms.Clear();
        _trigrams.Clear();
        _grams.Clear();
        _ranges.Clear();
        _rows = 0;
        _once = 0;
        if (_memoUsed)      { _memoLength.AsSpan().Clear(); _memoUsed = false; }
        if (_templatesUsed) { _templates.AsSpan().Clear();  _templatesUsed = false; }
    }

    /// <summary>
    /// The filters and the ranges of the pages already ended, end to end: the one thing here that
    /// grows with the group's pages (its lists are bounded, <see cref="PageIndexFormat.MaxListed"/>).
    /// A page of ordinary rows adds a twentieth of its rows' size, a page of text in which nothing
    /// repeats nearly its size (<see cref="PageEntries"/> entries a filter, 480 KB together); its
    /// ranges are 24 bytes for each property it holds a number under.
    /// </summary>
    public long HeldBytes => (long)_filtersLength + _rangeBlocksLength;

    /// <summary>
    /// Room for the three filters of the group's next page, which it becomes, and in
    /// <paramref name="rangeBlock"/> for its ranges: their sizes are filed here.
    /// </summary>
    private Span<byte> NextPage(int terms, int trigrams, int grams, int ranges, bool rangesCut, out Span<byte> rangeBlock)
    {
        int length = checked(terms + trigrams + grams);
        int need   = checked(_filtersLength + length);
        if (need > _filters.Length) Grow(ref _filters, _filtersLength, need);

        var page = _filters.AsSpan(_filtersLength, length);
        _filtersLength = need;

        int needRanges = checked(_rangeBlocksLength + ranges);
        if (needRanges > _rangeBlocks.Length) Grow(ref _rangeBlocks, _rangeBlocksLength, needRanges);

        rangeBlock = _rangeBlocks.AsSpan(_rangeBlocksLength, ranges);
        _rangeBlocksLength = needRanges;

        if ((_pages + 1) * 4 > _sizes.Length) Array.Resize(ref _sizes, _sizes.Length * 2);
        _sizes[_pages * 4]     = terms;
        _sizes[_pages * 4 + 1] = trigrams;
        _sizes[_pages * 4 + 2] = grams;
        _sizes[_pages * 4 + 3] = unchecked((int)((uint)ranges | (rangesCut ? PageIndexFormat.RangesCut : 0)));
        _pages++;
        return page;
    }

    /// <summary>A pooled buffer of at least <paramref name="need"/> bytes with the first <paramref name="held"/> of the old one, which goes back to the pool.</summary>
    private static void Grow(ref byte[] buffer, int held, int need)
    {
        byte[] grown = LargeArrayPool<byte>.Shared.Rent(Math.Max(need, buffer.Length * 2));
        buffer.AsSpan(0, held).CopyTo(grown);
        LargeArrayPool<byte>.Shared.Return(buffer);
        buffer = grown;
    }

    private bool MadeAsMine(in PageIndexSection section) =>
        section.MadeAs(_termProbes, _trigramProbes, _gramProbes, _options.GramLength, _options.GramWindow,
                       PageIndexFormat.DepthOf(PageIndexFormat.DepthByte(MaxFlattenDepth)));

    /// <summary>
    /// Whether the pages of <paramref name="section"/> — another group's page index, of
    /// <paramref name="pages"/> pages — can become pages of this one as they are: it opens, its
    /// checksum holds, and its filters were made as this builder makes its own.
    /// </summary>
    public bool Accepts(ReadOnlySpan<byte> section, int pages)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return PageIndexSection.TryOpen(section, pages, out var from) && MadeAsMine(in from);
    }

    /// <summary>
    /// Takes page <paramref name="page"/> of a section <see cref="Accepts"/> said yes to as this
    /// group's next page: its three filters and its ranges as they are, which is what this
    /// builder would make of the page's rows again.
    ///
    /// <para>WITH THE PAGE COME THE LISTS OF THE GROUP IT WAS IN, as far as this group's have room: the buckets that group
    /// knew and the properties its rows had, some of them for the sake of pages that did not come
    /// along. That is more than the rows here account for, and it is safe both ways. A property
    /// listed with no row to show for it only keeps a group from being dropped. A bucket listed
    /// so makes a question of it one the pages are asked — and every answer they give is one they
    /// would give in the group that had all those rows, the page's old neighbours with the rows
    /// here: an index that is right for that group rules out none of its pages wrongly, and the
    /// pages here are some of them, with the same filters. A bucket listed as holding a text
    /// only keeps a range from being asked.</para>
    /// </summary>
    public void AddPage(ReadOnlySpan<byte> section, int pages, int page)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_written) throw new InvalidOperationException("The section of this group has been written.");
        if (_rows != 0) throw new InvalidOperationException("Rows wait for the end of their page: a page is taken whole between two pages, not inside one.");
        if ((uint)page >= (uint)pages ||
            !PageIndexSection.TryOpen(section, pages, out var from, checksum: false) || !MadeAsMine(in from))
            throw new InvalidDataException("An index section does not describe the page taken from its group.");

        var filters = from.FiltersOf(page, out int terms, out int trigrams, out int grams);
        var ranges  = from.RangesOf(page, out bool rangesCut);
        filters.CopyTo(NextPage(terms, trigrams, grams, ranges.Length, rangesCut, out var block));
        ranges.CopyTo(block);

        // A list that was cut short where the page comes from is cut short here: the page's rows
        // may have what it left out.
        _bucketsCut |= !from.ListsEveryBucket;
        _namesCut   |= !from.ListsEveryName;
        _textsCut   |= !from.ListsEveryText;
        var buckets = from.BucketList;
        for (int i = 0; i < buckets.Length; i += PageIndexFormat.BucketEntry)
            Known(BinaryPrimitives.ReadUInt64LittleEndian(buckets[i..]));
        var names = from.NameList;
        for (int i = 0; i < names.Length; i += PageIndexFormat.NameEntry)
            Named(BinaryPrimitives.ReadUInt64LittleEndian(names[i..]));
        var texts = from.TextList;
        for (int i = 0; i < texts.Length; i += PageIndexFormat.TextEntry)
            Texted(BinaryPrimitives.ReadUInt64LittleEndian(texts[i..]));
    }

    /// <summary>
    /// Writes the section where the directory's first offset points, framed as every section is,
    /// and reports no trigram and no bloom section: this index has neither. Rows added since the
    /// last <see cref="EndPage"/> are a page of their own — a writer that ends its pages never
    /// leaves any.
    /// </summary>
    public void WriteSections(Stream destination, out long invertedOffset, out long trigramOffset, out long bloomOffset)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EndPage();
        _written = true;
        if (_bucketsCut || _namesCut || _textsCut) _counters?.NoteCutLists();

        trigramOffset  = 0;
        bloomOffset    = 0;
        invertedOffset = destination.Position;

        int directory = _pages * PageIndexFormat.DirectoryEntry;
        int known     = _buckets.Count;
        int named     = _names.Count;
        int texted    = _texts.Count;
        int buckets   = checked(4 + known * PageIndexFormat.BucketEntry);
        int names     = checked(4 + named * PageIndexFormat.NameEntry);
        int texts     = checked(4 + texted * PageIndexFormat.TextEntry);
        int lead      = checked(4 + PageIndexFormat.HeaderSize + directory + buckets + names + texts);
        int length    = checked(lead - 4 + _filtersLength + _rangeBlocksLength + 4);

        byte[]  head   = LargeArrayPool<byte>.Shared.Rent(lead);
        ulong[] sorted = LargeArrayPool<ulong>.Shared.Rent(Math.Max(1, Math.Max(known, Math.Max(named, texted))));
        try
        {
            var span = head.AsSpan(0, lead);
            BinaryPrimitives.WriteUInt32LittleEndian(span, (uint)length);

            var h = span.Slice(4, PageIndexFormat.HeaderSize);
            BinaryPrimitives.WriteUInt32LittleEndian(h, PageIndexFormat.Magic);
            h[4] = PageIndexFormat.Version;
            h[5] = (byte)_termProbes;
            h[6] = (byte)_trigramProbes;
            h[7] = (byte)_gramProbes;
            h[8] = (byte)_options.GramLength;
            h[9] = (byte)_options.GramWindow;
            h[10] = PageIndexFormat.DepthByte(MaxFlattenDepth);
            h[11] = (byte)((_bucketsCut ? PageIndexFormat.BucketsCut : 0)
                         | (_namesCut ? PageIndexFormat.NamesCut : 0)
                         | (_textsCut ? PageIndexFormat.TextsCut : 0));
            BinaryPrimitives.WriteUInt32LittleEndian(h[12..], (uint)_pages);
            BinaryPrimitives.WriteUInt64LittleEndian(h[16..], CaseFold.Fingerprint);

            var d = span[(4 + PageIndexFormat.HeaderSize)..];
            for (int i = 0; i < _pages * 4; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(d[(i * 4)..], unchecked((uint)_sizes[i]));

            // Each list ascending, for the reader's search.
            var b = d[directory..];
            _buckets.CopyTo(sorted);
            Array.Sort(sorted, 0, known);
            WriteList(b, sorted.AsSpan(0, known));

            var p = b[buckets..];
            _names.CopyTo(sorted);
            Array.Sort(sorted, 0, named);
            WriteList(p, sorted.AsSpan(0, named));

            _texts.CopyTo(sorted);
            Array.Sort(sorted, 0, texted);
            WriteList(p[names..], sorted.AsSpan(0, texted));

            uint crc = Crc32c.Append(0, span[4..]);
            crc = Crc32c.Append(crc, _filters.AsSpan(0, _filtersLength));
            crc = Crc32c.Append(crc, _rangeBlocks.AsSpan(0, _rangeBlocksLength));

            destination.Write(span);
            destination.Write(_filters, 0, _filtersLength);
            destination.Write(_rangeBlocks, 0, _rangeBlocksLength);
            Span<byte> tail = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(tail, crc);
            destination.Write(tail);
        }
        finally
        {
            LargeArrayPool<byte>.Shared.Return(head);
            LargeArrayPool<ulong>.Shared.Return(sorted);
        }

        if (_malformedExceptions > 0 && _log is { } log && log.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Warning))
            LogMalformedExceptions(log, _malformedExceptions, _firstMalformedOrdinal, _firstMalformedBytes, null);
    }

    /// <summary>A list as a section holds one: its count, then its entries, ascending.</summary>
    private static void WriteList(Span<byte> destination, ReadOnlySpan<ulong> ascending)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, (uint)ascending.Length);
        for (int i = 0; i < ascending.Length; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(destination[(4 + i * 8)..], ascending[i]);
    }

    private static readonly Action<Microsoft.Extensions.Logging.ILogger, long, uint, int, Exception?> LogMalformedExceptions =
        Microsoft.Extensions.Logging.LoggerMessage.Define<long, uint, int>(
            Microsoft.Extensions.Logging.LogLevel.Warning,
            new Microsoft.Extensions.Logging.EventId(4712, "PageIndexMalformedException"),
            "{Rows} row(s) of an index group carry an exception column that cannot be read; the first is row {Ordinal} ({Bytes} bytes). The rows are stored; nothing of their exception is indexed.");

    /// <summary>The section alone: a page index has no second and third.</summary>
    (byte[] Inverted, byte[] Trigram, byte[] Bloom) ISegmentIndexSink.Serialise() => (Serialise(), [], []);

    /// <summary>The section's bytes, without the writer's length before them — for tests and probes.</summary>
    public byte[] Serialise()
    {
        var ms = new MemoryStream();
        WriteSections(ms, out _, out _, out _);
        return ms.GetBuffer().AsSpan(4, (int)ms.Length - 4).ToArray();
    }

    // ── What a term becomes ────────────────────────────────────────────────────

    protected override void FileLevel(uint offset, ReadOnlySpan<byte> level) =>
        Term(PageIndexFormat.Term(LevelBucket, Folded(level)));

    /// <summary>
    /// A template is a value to ask for whole (<c>@mt = '…'</c>) and text to search in. One per
    /// page per pooled string: the next row with the same template adds nothing.
    /// </summary>
    protected override void FileTemplate(uint offset, string template)
    {
        int slot = RuntimeHelpers.GetHashCode(template) & (TemplateSlots - 1);
        if (ReferenceEquals(_templates[slot], template)) return;
        if (template.Length <= RememberedTemplateChars)
        {
            _templates[slot] = template;
            _templatesUsed   = true;
        }

        if (template.Length > _window)
        {
            Term(PageIndexFormat.Term(TemplateBucket, LargeText(template.AsSpan())));
            return;
        }

        if (template.Length > _units.Length) _units = new char[Math.Max(template.Length, _units.Length * 2)];
        int n     = CaseFold.FoldUtf16(template, _units);
        var units = _units.AsSpan(0, n);

        Term(PageIndexFormat.Term(TemplateBucket, PageIndexFormat.Value(Utf8Of(units))));
        Cut(units);
    }

    /// <summary>A value filed under a bucket: a term of the page, and a bucket the group knows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Keyed(ulong bucket, ulong value)
    {
        Term(PageIndexFormat.Term(bucket, value));
        Known(bucket);
    }

    /// <summary>
    /// A bucket the group knows, while its list has room. One it has no room for is a bucket the
    /// section will not list though a value was filed there: the list is cut short, and says so.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Known(ulong bucket)
    {
        if (!_buckets.TryAdd(bucket, PageIndexFormat.MaxListed)) _bucketsCut = true;
    }

    /// <summary>
    /// A STRING filed under a bucket: a term of the page, a bucket the group knows, and one it
    /// holds a text in. A text is compared with a number as text, so of such a bucket no page's
    /// range is asked (<see cref="PageIndexFormat"/>).
    ///
    /// <para>The bucket goes to the list of buckets when it first comes to the list of texts, so
    /// a string costs the one probe any value does: a bucket the texts hold has been through
    /// <see cref="Known"/> — or came with a page whose own list of buckets was cut short
    /// (<see cref="AddPage"/>), and then this one is cut short as well.</para>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void KeyedText(ulong bucket, ulong value)
    {
        Term(PageIndexFormat.Term(bucket, value));

        int held = _texts.Count;
        if (!_texts.TryAdd(bucket, PageIndexFormat.MaxListed))
        {
            _textsCut = true;
            Known(bucket);
        }
        else if (_texts.Count != held)
        {
            Known(bucket);
        }
    }

    /// <summary>A bucket the group holds a text in, while its list has room: as <see cref="Known"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Texted(ulong bucket)
    {
        if (!_texts.TryAdd(bucket, PageIndexFormat.MaxListed)) _textsCut = true;
    }

    /// <summary>A property the group has, while its list has room: as <see cref="Known"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Named(ulong name)
    {
        if (!_names.TryAdd(name, PageIndexFormat.MaxListed)) _namesCut = true;
    }

    protected override void FileId(uint offset, ReadOnlySpan<byte> bucket, Span<byte> hex)
    {
        Ascii.ToUpperInPlace(hex, out _);
        Keyed(PageIndexFormat.Bucket(bucket), PageIndexFormat.Value(hex));
    }

    protected override void FileHeaderString(uint offset, ReadOnlySpan<byte> bucket, ReadOnlySpan<byte> value) =>
        Keyed(PageIndexFormat.Bucket(bucket), Folded(value));

    protected override void FileExceptionPresent(uint offset)
    {
        if ((_once & OnceException) != 0) return;
        _once |= OnceException;
        Term(ExceptionTerm);
    }

    protected override void FileText(uint offset, ReadOnlySpan<byte> utf8)
    {
        // With neither text filter there is nothing a text is folded for.
        if ((_trigramProbes | _gramProbes) == 0) return;
        if (utf8.Length > _window)
        {
            LargeText(utf8, hash: false, cut: true);
            return;
        }
        var folded = Fold(utf8, out int units);
        Text(folded, PageIndexFormat.Value(folded), units);
    }

    protected override void NoteMalformedException(uint offset, int bytes)
    {
        _counters?.NoteMalformedException();
        if (_malformedExceptions++ == 0)
        {
            _firstMalformedOrdinal = offset;
            _firstMalformedBytes   = bytes;
        }
    }

    protected override void FileBool(uint offset, ReadOnlySpan<byte> flatKey, bool value)
    {
        Keyed(BucketOf(flatKey), value ? TrueValue : FalseValue);

        // A text predicate reads a bool as "True" or "False": two texts a page is given once each.
        int bit = value ? OnceTrue : OnceFalse;
        if ((_once & bit) != 0) return;
        _once |= bit;
        Cut(value ? "TRUE" : "FALSE");
    }

    protected override void FileString(uint offset, ReadOnlySpan<byte> flatKey, ReadOnlySpan<byte> value)
    {
        if (value.Length > _window)
        {
            KeyedText(BucketOf(flatKey), LargeText(value, hash: true, cut: true));
            return;
        }
        var   folded = Fold(value, out int units);
        ulong hash   = PageIndexFormat.Value(folded);
        KeyedText(BucketOf(flatKey), hash);
        Text(folded, hash, units);
    }

    protected override void FileNil(uint offset, ReadOnlySpan<byte> flatKey) =>
        Keyed(BucketOf(flatKey), NullValue);

    /// <summary>
    /// A number is asked for by its typed spelling (<c>P = 5</c>) and searched in by its digits
    /// (<c>contains(P, '50')</c>): a text predicate stringifies whatever the property holds. An
    /// ordering (<c>P &gt; 5</c>) is answered from the range of the page's numbers under the
    /// bucket, which this one widens; a NaN orders with nothing and widens none.
    /// </summary>
    protected override void FileNumber(uint offset, ReadOnlySpan<byte> flatKey, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> serialised, double floor, double ceiling)
    {
        ulong bucket = BucketOf(flatKey);
        Keyed(bucket, Folded(serialised));
        if (!double.IsNaN(floor)) _ranges.Note(bucket, floor, ceiling, MaxPageRanges);

        var digits = Fold(plain, out int units);
        Text(digits, PageIndexFormat.Value(digits), units);
    }

    /// <summary>
    /// The bucket of a flattened key, hashed as the UTF-8 a filter's spelling of it encodes to. A
    /// key that is not well-formed UTF-8 reaches a filter decoded, each bad sequence one U+FFFD,
    /// and is asked for in that spelling — so that is the spelling hashed here. No client library
    /// writes such a key; the two checks before the slow path are what every other key costs.
    /// </summary>
    private static ulong Hashed(ReadOnlySpan<byte> flatKey)
    {
        if (Ascii.IsValid(flatKey) || Utf8.IsValid(flatKey)) return PageIndexFormat.Bucket(flatKey);
        return PageIndexFormat.Bucket(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(flatKey)));
    }

    /// <summary>
    /// The bucket of a flattened key the walk files a value under. A key of the event's own map
    /// was hashed when the walk came to it (<see cref="TopLevelKey"/>), and a value filed under
    /// that very key — a scalar, or the elements of a list — takes the hash from there.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong BucketOf(ReadOnlySpan<byte> flatKey) =>
        flatKey.Length == _topLength ? _topBucket : Hashed(flatKey);

    /// <summary>
    /// A key of the event's own map: a property the group has, whatever is filed under it
    /// (<see cref="PageIndexFormat.Name"/>). Its hash is kept for <see cref="BucketOf"/>: until
    /// the walk comes to the next such key, a flattened key of this one's length IS this key —
    /// any other lies under it, and is longer by a separator and a key of its own.
    /// </summary>
    protected override void TopLevelKey(ReadOnlySpan<byte> key)
    {
        _topBucket = Hashed(key);
        _topLength = key.Length;
        Named(_topBucket);
    }

    // ── Folding, and cutting text into grams ───────────────────────────────────

    /// <summary>
    /// The UTF-8 of <paramref name="value"/>'s folded text, in scratch that the next call
    /// overwrites. <paramref name="units"/> is -1 for ASCII, whose folded bytes are its units;
    /// otherwise the count of units left in <see cref="_units"/>.
    /// </summary>
    private ReadOnlySpan<byte> Fold(ReadOnlySpan<byte> value, out int units)
    {
        if (value.Length > _fold.Length) _fold = new byte[Math.Max(value.Length, _fold.Length * 2)];
        if (Ascii.ToUpper(value, _fold, out int n) == OperationStatus.Done)
        {
            units = -1;
            return _fold.AsSpan(0, n);
        }

        // One unit per scalar, so never more units than bytes.
        if (value.Length > _units.Length) _units = new char[Math.Max(value.Length, _units.Length * 2)];
        units = CaseFold.FoldUtf8(value, _units);
        return Utf8Of(_units.AsSpan(0, units));
    }

    /// <summary><see cref="PageIndexFormat.Value"/> of a value's folded text, whatever its length.</summary>
    private ulong Folded(ReadOnlySpan<byte> value) =>
        value.Length <= _window ? PageIndexFormat.Value(Fold(value, out _)) : LargeText(value, hash: true, cut: false);

    /// <summary>
    /// A text longer than <see cref="Window"/>: folded a window at a time, hashed as it goes
    /// (<paramref name="hash"/>: the result is <see cref="PageIndexFormat.Value"/> of the whole
    /// folded text, else zero) and cut into grams as it goes (<paramref name="cut"/>). What the
    /// page is left with is what the text would have left whole:
    /// <list type="bullet">
    /// <item>THE FOLD is a scalar's own, so windows that part the bytes between scalars fold to
    ///       the same units end to end (<see cref="Whole"/>).</item>
    /// <item>THE HASH begins with the folded text's length. ASCII folds to as many bytes as it
    ///       has; any other text is folded once more beforehand, only to be counted.</item>
    /// <item>THE GRAMS kept are the smallest of every run of neighbouring grams, a property of
    ///       the run alone (<see cref="PageIndexFormat.KeptGrams"/>), and a window is given the
    ///       last units of the one before it so that every run — and every trigram — lies whole
    ///       in some window. What two windows both cut goes into a set, once.</item>
    /// </list>
    /// </summary>
    private ulong LargeText(ReadOnlySpan<byte> utf8, bool hash, bool cut)
    {
        cut &= (_trigramProbes | _gramProbes) != 0;
        int window = _window;
        if (_units.Length < window + _overlap) _units = new char[window + _overlap];
        if (_fold.Length < window) _fold = new byte[window];

        bool ascii  = Ascii.IsValid(utf8);
        long length = utf8.Length;
        if (hash && !ascii)
        {
            length = 0;
            for (var rest = utf8; !rest.IsEmpty;)
            {
                var part = rest[..Whole(rest, window)];
                length += Encoding.UTF8.GetByteCount(_units.AsSpan(0, CaseFold.FoldUtf8(part, _units)));
                rest    = rest[part.Length..];
            }
        }

        var value = PageIndexFormat.ValueOf(length);
        int held  = 0;   // units of the window before, in front of this one's
        for (var rest = utf8; !rest.IsEmpty;)
        {
            var part = rest[..(ascii ? Math.Min(window, rest.Length) : Whole(rest, window))];
            int n;
            if (ascii)
            {
                Ascii.ToUpper(part, _fold, out n);
                if (hash) value.Append(_fold.AsSpan(0, n));
                if (cut)  Ascii.ToUtf16(_fold.AsSpan(0, n), _units.AsSpan(held), out _);
            }
            else
            {
                n = CaseFold.FoldUtf8(part, _units.AsSpan(held));
                if (hash) value.Append(Utf8Of(_units.AsSpan(held, n)));
            }
            if (cut) held = CutWindow(held + n);
            rest = rest[part.Length..];
        }
        return hash ? value.Finish() : 0;
    }

    /// <summary>
    /// A template longer than <see cref="Window"/>, as <see cref="LargeText(ReadOnlySpan{byte}, bool, bool)"/>
    /// takes a value: hashed and cut. A fold of UTF-16 takes a surrogate pair for one scalar, so
    /// a window does not end between the two.
    /// </summary>
    private ulong LargeText(ReadOnlySpan<char> utf16)
    {
        bool cut    = (_trigramProbes | _gramProbes) != 0;
        int  window = _window;
        if (_units.Length < window + _overlap) _units = new char[window + _overlap];

        long length = 0;
        for (var rest = utf16; !rest.IsEmpty;)
        {
            var part = rest[..Whole(rest, window)];
            length += Encoding.UTF8.GetByteCount(_units.AsSpan(0, CaseFold.FoldUtf16(part, _units)));
            rest    = rest[part.Length..];
        }

        var value = PageIndexFormat.ValueOf(length);
        int held  = 0;
        for (var rest = utf16; !rest.IsEmpty;)
        {
            var part = rest[..Whole(rest, window)];
            int n    = CaseFold.FoldUtf16(part, _units.AsSpan(held));
            value.Append(Utf8Of(_units.AsSpan(held, n)));
            if (cut) held = CutWindow(held + n);
            rest = rest[part.Length..];
        }
        return value.Finish();
    }

    /// <summary>
    /// How many bytes of <paramref name="rest"/> the next window takes: <paramref name="window"/>,
    /// or up to three fewer where that many would part a scalar from its continuation bytes.
    /// The byte a window begins with is then never one a sequence begun before it would take in:
    /// it is no continuation byte — or it is the fourth of four in a row, and no sequence has
    /// more than three, so it stands alone, ill-formed, wherever the text is parted.
    /// </summary>
    private static int Whole(ReadOnlySpan<byte> rest, int window)
    {
        if (rest.Length <= window) return rest.Length;
        int cut = window;
        for (int back = 0; back < 3 && (rest[cut] & 0xC0) == 0x80; back++) cut--;
        return (rest[cut] & 0xC0) == 0x80 ? window : cut;
    }

    /// <summary>As many units of <paramref name="rest"/> as the next window takes: <paramref name="window"/>, or one fewer between the halves of a surrogate pair.</summary>
    private static int Whole(ReadOnlySpan<char> rest, int window)
    {
        if (rest.Length <= window) return rest.Length;
        return char.IsLowSurrogate(rest[window]) && char.IsHighSurrogate(rest[window - 1]) ? window - 1 : window;
    }

    /// <summary>
    /// Cuts the first <paramref name="count"/> units of the scratch — what the window before left
    /// there and this window's own — and moves to its front what the next window is to be given
    /// of them (<see cref="_overlap"/>); returns how many that is.
    /// </summary>
    private int CutWindow(int count)
    {
        Cut(_units.AsSpan(0, count));
        int keep = Math.Min(count, _overlap);
        _units.AsSpan(count - keep, keep).CopyTo(_units);
        return keep;
    }

    /// <summary>Folded units as UTF-8: a fold may change how many bytes a character takes, three at most.</summary>
    private ReadOnlySpan<byte> Utf8Of(ReadOnlySpan<char> units)
    {
        int max = units.Length * 3;
        if (max > _fold.Length) _fold = new byte[Math.Max(max, _fold.Length * 2)];
        return _fold.AsSpan(0, Encoding.UTF8.GetBytes(units, _fold));
    }

    /// <summary>
    /// Text to search in, as <see cref="Fold"/> left it: cut into grams unless this page has cut
    /// the same bytes already.
    /// </summary>
    private void Text(ReadOnlySpan<byte> folded, ulong hash, int units)
    {
        int n = units < 0 ? folded.Length : units;
        if (n < 3 || (_trigramProbes | _gramProbes) == 0) return;

        if (folded.Length <= MemoWidth)
        {
            int slot = (int)(hash & (MemoSlots - 1));
            _memo ??= LargeArrayPool<byte>.Shared.Rent(MemoSlots * MemoWidth);
            var kept = _memo.AsSpan(slot * MemoWidth, MemoWidth);
            if (_memoLength[slot] == folded.Length && kept[..folded.Length].SequenceEqual(folded)) return;
            folded.CopyTo(kept);
            _memoLength[slot] = (byte)folded.Length;
            _memoUsed         = true;
        }

        if (units < 0)
        {
            if (n > _units.Length) _units = new char[Math.Max(n, _units.Length * 2)];
            Ascii.ToUtf16(folded, _units, out _);
        }
        Cut(_units.AsSpan(0, n));
    }

    /// <summary>Every trigram of the folded text, and its kept grams (<see cref="PageIndexFormat.KeptGrams"/>).</summary>
    private void Cut(ReadOnlySpan<char> units)
    {
        if (_trigramProbes != 0)
        {
            int most = _maxEntries, bits = _options.TrigramBits, probes = _trigramProbes;
            for (int i = 0; i + 3 <= units.Length; i++)
                _trigrams.Add(PageIndexFormat.Trigram(units[i], units[i + 1], units[i + 2]), most, bits, probes);
        }

        if (_gramProbes == 0) return;
        int grams = units.Length - _options.GramLength + 1;
        if (grams < _options.GramWindow) return;

        if (grams > _kept.Length) _kept = new ulong[Math.Max(grams, _kept.Length * 2)];
        int kept = PageIndexFormat.KeptGrams(units, _options.GramLength, _options.GramWindow, _kept);
        for (int i = 0; i < kept; i++) _grams.Add(_kept[i], _maxEntries, _options.GramBits, _gramProbes);
    }

    /// <summary>A term of the page being filled: a value under its key, both hashed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Term(ulong term) => _terms.Add(term, _maxEntries, _options.TermBits, _termProbes);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _terms.Release();
        _buckets.Release();
        _names.Release();
        _texts.Release();
        _trigrams.Release();
        _grams.Release();
        LargeArrayPool<byte>.Shared.Return(_filters);
        LargeArrayPool<byte>.Shared.Return(_rangeBlocks);
        if (_memo is not null)
        {
            LargeArrayPool<byte>.Shared.Return(_memo);   // uncleared: a slot counts only by _memoLength, which every builder starts empty
            _memo = null;
        }
        _filters     = [];
        _rangeBlocks = [];
        _templates.AsSpan().Clear();
    }

    /// <summary>
    /// The numbers of the page being filled, by the bucket they were filed in: two doubles all of
    /// a bucket's numbers lie between. It holds as many buckets as a page lists
    /// (<see cref="PageIndexFormat.MaxPageRanges"/>); a number under one more is left out, and
    /// the page says its list was cut. (Internal for its tests.)
    /// </summary>
    internal struct RangeTable
    {
        private int[]    _slots;      // 0: free; otherwise the place of an entry, plus one
        private ulong[]  _buckets;
        private double[] _floors, _ceilings;
        private int[]    _order;      // scratch of WriteTo
        private ulong[]  _sorted;
        private int      _count;

        /// <param name="capacity">The buckets it has room for before it grows: a power of two.</param>
        public RangeTable(int capacity)
        {
            _slots    = new int[capacity * 2];
            _buckets  = new ulong[capacity];
            _floors   = new double[capacity];
            _ceilings = new double[capacity];
            _order    = [];
            _sorted   = [];
            _count    = 0;
            Cut       = false;
        }

        /// <summary>Whether a number came under a bucket the table had no room for.</summary>
        public bool Cut { get; private set; }

        public readonly int Count => _count;

        /// <summary>A number under <paramref name="bucket"/> that lies between the two doubles, neither of them a NaN.</summary>
        public void Note(ulong bucket, double floor, double ceiling, int limit)
        {
            int[] slots = _slots;
            int   mask  = slots.Length - 1;
            int   i     = (int)(bucket >> 32) & mask;
            while (true)
            {
                int at = slots[i] - 1;
                if (at < 0) break;
                if (_buckets[at] == bucket)
                {
                    if (floor   < _floors[at])   _floors[at]   = floor;
                    if (ceiling > _ceilings[at]) _ceilings[at] = ceiling;
                    return;
                }
                i = (i + 1) & mask;
            }

            if (_count >= limit)
            {
                Cut = true;
                return;
            }
            if (_count == _buckets.Length)
            {
                Grow();
                slots = _slots;
                mask  = slots.Length - 1;
                i     = (int)(bucket >> 32) & mask;
                while (slots[i] != 0) i = (i + 1) & mask;
            }

            _buckets[_count]  = bucket;
            _floors[_count]   = floor;
            _ceilings[_count] = ceiling;
            slots[i]          = ++_count;
        }

        private void Grow()
        {
            int capacity = _buckets.Length * 2;
            Array.Resize(ref _buckets, capacity);
            Array.Resize(ref _floors, capacity);
            Array.Resize(ref _ceilings, capacity);

            var slots = new int[capacity * 2];
            int mask  = slots.Length - 1;
            for (int at = 0; at < _count; at++)
            {
                int i = (int)(_buckets[at] >> 32) & mask;
                while (slots[i] != 0) i = (i + 1) & mask;
                slots[i] = at + 1;
            }
            _slots = slots;
        }

        /// <summary>Writes the entries, ascending by bucket, into <paramref name="destination"/>: <see cref="PageIndexFormat.RangeEntry"/> bytes each.</summary>
        public void WriteTo(Span<byte> destination)
        {
            int n = _count;
            if (n == 0) return;
            if (_order.Length < n)
            {
                _order  = new int[_buckets.Length];
                _sorted = new ulong[_buckets.Length];
            }
            for (int i = 0; i < n; i++)
            {
                _order[i]  = i;
                _sorted[i] = _buckets[i];
            }
            Array.Sort(_sorted, _order, 0, n);

            for (int i = 0; i < n; i++)
            {
                var entry = destination.Slice(i * PageIndexFormat.RangeEntry, PageIndexFormat.RangeEntry);
                int at    = _order[i];
                BinaryPrimitives.WriteUInt64LittleEndian(entry, _sorted[i]);
                BinaryPrimitives.WriteDoubleLittleEndian(entry[8..], _floors[at]);
                BinaryPrimitives.WriteDoubleLittleEndian(entry[16..], _ceilings[at]);
            }
        }

        public void Clear()
        {
            if (_count != 0) _slots.AsSpan().Clear();
            _count = 0;
            Cut    = false;
        }
    }

    /// <summary>
    /// What one filter of the page being filled is made of. While the entries are few enough
    /// they are kept exactly (<see cref="Set64"/> says why), and the filter is sized for their
    /// count when the page ends. An entry past <see cref="PageEntries"/> ends the counting: the
    /// filter is made then, in the size that many entries have, the entries kept so far are set
    /// in it, and every later one is set as it comes. So what a page holds for a filter is
    /// bounded whatever its rows are. (Internal for its tests: PageIndexEntriesTests.)
    /// </summary>
    internal struct Entries
    {
        private Set64  _set;
        private byte[] _bits;    // the filter itself, once the entries are no longer kept: pooled
        private int    _bytes;   // its length; 0 while they are

        public Entries(int capacity)
        {
            _set   = new Set64(capacity);
            _bits  = [];
            _bytes = 0;
        }

        /// <summary>The page has more entries than its filter is sized for.</summary>
        public readonly bool Overfull => _bytes != 0;

        /// <param name="most">The entries kept to be counted, and what a filter of more is sized for.</param>
        /// <param name="bitsPerEntry">Of this filter: not 0, a filter that is switched off is given nothing.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(ulong hash, int most, int bitsPerEntry, int probes)
        {
            if (_bytes == 0 && _set.TryAdd(hash, most)) return;
            Past(hash, most, bitsPerEntry, probes);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Past(ulong hash, int most, int bitsPerEntry, int probes)
        {
            if (_bytes == 0)
            {
                int bytes = PageIndexFormat.FilterBytes(most, bitsPerEntry);
                if (bytes == 0) return;
                _bits = LargeArrayPool<byte>.Shared.Rent(bytes);
                _bits.AsSpan(0, bytes).Clear();
                _set.WriteTo(_bits.AsSpan(0, bytes), probes);
                _set.Clear();
                _bytes = bytes;
            }
            PageIndexFormat.Set(_bits.AsSpan(0, _bytes), hash, probes);
        }

        /// <summary>The bytes of the page's filter as it stands.</summary>
        public readonly int FilterBytes(int bitsPerEntry) =>
            _bytes != 0 ? _bytes : PageIndexFormat.FilterBytes(_set.Count, bitsPerEntry);

        /// <summary>The filter, into <paramref name="bits"/>: of <see cref="FilterBytes"/> bytes, and zeroed.</summary>
        public readonly void WriteTo(Span<byte> bits, int probes)
        {
            if (_bytes != 0) _bits.AsSpan(0, _bytes).CopyTo(bits);
            else             _set.WriteTo(bits, probes);
        }

        /// <summary>For the next page: nothing held, and the filter of an overfull page given back.</summary>
        public void Clear()
        {
            _set.Clear();
            if (_bytes == 0) return;
            LargeArrayPool<byte>.Shared.Return(_bits);
            _bits  = [];
            _bytes = 0;
        }

        public void Release()
        {
            Clear();
            _set.Release();
        }
    }

    /// <summary>
    /// The distinct 64-bit hashes of one page: open addressing over a pooled array, zero for an
    /// empty slot (a hash that is zero is kept apart). Kept exactly, where a filter could have
    /// been set as the hashes came, because a filter's size is the count of what it holds — and
    /// that is known only once the page has ended. (Internal for its tests, which ask it of the
    /// one hash nothing written into a row reaches: zero.)
    /// </summary>
    internal struct Set64
    {
        private ulong[] _slots;
        private int     _mask, _count;
        private bool    _zero;

        public Set64(int capacity)
        {
            _slots = LargeArrayPool<ulong>.Shared.Rent(capacity);
            _mask  = capacity - 1;
            _count = 0;
            _zero  = false;
            _slots.AsSpan(0, capacity).Clear();
        }

        public readonly int Count => _count + (_zero ? 1 : 0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(ulong hash)
        {
            if (hash == 0) { _zero = true; return; }

            ulong[] slots = _slots;
            int     mask  = _mask;
            int     i     = (int)(hash >> 32) & mask;
            while (true)
            {
                ulong held = slots[i];
                if (held == hash) return;
                if (held == 0) break;
                i = (i + 1) & mask;
            }
            slots[i] = hash;
            if (++_count * 2 > mask) Grow();
        }

        /// <summary>
        /// As <see cref="Add"/> while the set holds fewer than <paramref name="limit"/>: false for a
        /// hash it neither holds nor has room for, and the set is as it was.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryAdd(ulong hash, int limit)
        {
            if (hash == 0)
            {
                if (!_zero && Count >= limit) return false;
                _zero = true;
                return true;
            }

            ulong[] slots = _slots;
            int     mask  = _mask;
            int     i     = (int)(hash >> 32) & mask;
            while (true)
            {
                ulong held = slots[i];
                if (held == hash) return true;
                if (held == 0) break;
                i = (i + 1) & mask;
            }
            if (Count >= limit) return false;
            slots[i] = hash;
            // Not for the entry that fills the set to its limit: nothing would be put into the room.
            if (++_count * 2 > mask && Count < limit) Grow();
            return true;
        }

        private void Grow()
        {
            ulong[] old      = _slots;
            int     capacity = (_mask + 1) * 2;
            ulong[] grown    = LargeArrayPool<ulong>.Shared.Rent(capacity);
            grown.AsSpan(0, capacity).Clear();

            int mask = capacity - 1;
            for (int s = 0; s <= _mask; s++)
            {
                ulong hash = old[s];
                if (hash == 0) continue;
                int i = (int)(hash >> 32) & mask;
                while (grown[i] != 0) i = (i + 1) & mask;
                grown[i] = hash;
            }
            LargeArrayPool<ulong>.Shared.Return(old);
            _slots = grown;
            _mask  = mask;
        }

        /// <summary>Sets every held hash in <paramref name="bits"/>, which is sized for <see cref="Count"/> and zeroed.</summary>
        public readonly void WriteTo(Span<byte> bits, int probes)
        {
            if (bits.IsEmpty) return;
            if (_zero) PageIndexFormat.Set(bits, 0, probes);
            ulong[] slots = _slots;
            for (int s = 0; s <= _mask; s++)
                if (slots[s] != 0) PageIndexFormat.Set(bits, slots[s], probes);
        }

        /// <summary>Copies every held hash into <paramref name="destination"/>, which has room for <see cref="Count"/>, in no order.</summary>
        public readonly void CopyTo(Span<ulong> destination)
        {
            int n = 0;
            if (_zero) destination[n++] = 0;
            ulong[] slots = _slots;
            for (int s = 0; s <= _mask; s++)
                if (slots[s] != 0) destination[n++] = slots[s];
        }

        public void Clear()
        {
            if (_count != 0) _slots.AsSpan(0, _mask + 1).Clear();
            _count = 0;
            _zero  = false;
        }

        public void Release()
        {
            if (_slots.Length != 0) LargeArrayPool<ulong>.Shared.Return(_slots);
            _slots = [];
            _mask  = -1;
            _count = 0;
        }
    }
}
