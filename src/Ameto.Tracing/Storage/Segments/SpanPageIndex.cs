using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Ameto.Columnar;
using Ameto.Core;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// What a page index is asked: a value under a name, as one 64-bit number. The name is an attribute's
/// key, or one of the columns every span has; the value is a number or a text.
///
/// <para>A VALUE HAS ONE ENTRY, and it is the number when the value can be read as one. A filter
/// compares by the kind of the QUESTION: <c>.x = 5</c> reads a text as a number, <c>.x = "5"</c>
/// writes a number as text, so a value of either kind can be what either question means. A text is
/// therefore filed as the number it reads as (<see cref="TryNumber"/>), and only a text that is no
/// number by its own letters, their case folded. A question goes the same way: <c>"05"</c> asks
/// for the number 5. It then finds pages where nobody spelled it so, which a filter may do; it
/// never misses one, because two texts equal but for their case read as the same number or both as
/// none.</para>
///
/// <para>WHAT HAS NO ENTRY IS SAID. TraceQL has no use for a list or a nested map, and an index files
/// none; the query language looks into both. So a key with such a value on the page has a mark
/// (<see cref="Unfiled"/>), and so has a page with a map that does not read (<see cref="Unread"/>): a
/// reader that can find more than TraceQL asks for these first (<see cref="SpanPageIndex.Disowns"/>),
/// and takes no "no" where it finds one.</para>
///
/// <para>WHAT A SPAN HAS BESIDES ITS ATTRIBUTES (<see cref="SpanMore"/>) is filed in the same way, under names of its own: the text of
/// its status, the names of its events, and an attribute of them under its key (<see cref="EventKey"/>). A long text there has the
/// mark for no entry instead (<see cref="SpanPageIndex.LongestFiled"/>): a stack trace is no value anybody asks for whole.</para>
///
/// <para>PART OF THE FORMAT. Whatever changes a number here for the same value is a new version of
/// the page index (<see cref="SpanPageIndex.Version"/>).</para>
/// </summary>
internal static class SpanTerms
{
    // The columns a span has beside its attributes. No attribute can have one of these numbers but
    // by the accident of two hashes being equal: their seeds differ.
    public static readonly ulong Name    = Own("name"u8);
    public static readonly ulong Service = Own("service"u8);
    public static readonly ulong Kind    = Own("kind"u8);
    public static readonly ulong Status  = Own("status"u8);
    public static readonly ulong Http    = Own("http"u8);

    // And what it may have besides them: the bare entry of each says that some span of the page has one.
    public static readonly ulong StatusText = Own("status text"u8);
    public static readonly ulong EventName  = Own("event name"u8);

    /// <summary>
    /// A mark: under any key there may be a value with no entry. A map of the page does not read to its end, or there are more
    /// keys to mark than <see cref="SpanPageIndex.MostMarks"/>.
    /// </summary>
    public static readonly ulong Unread = Own("unread"u8);

    private const ulong OwnSeed = 0x7370616E636F6C31UL, KeySeed = 0x7370616E61747431UL, TextSeed = 0x7370616E74787431UL, NumberSeed = 0x7370616E6E756D31UL;
    private const ulong UnfiledSeed = 0x7370616E756E6631UL, TextsSeed = 0x7370616E74787331UL, EventSeed = 0x7370616E65767431UL;

    private static ulong Own(ReadOnlySpan<byte> column) => FilterBits.Hash(column, OwnSeed);

    /// <summary>An attribute's key, which is also the entry that says some span of the page has it.</summary>
    public static ulong Key(ReadOnlySpan<byte> keyUtf8) => FilterBits.Hash(keyUtf8, KeySeed);

    /// <summary>The same of an attribute of the spans' events.</summary>
    public static ulong EventKey(ReadOnlySpan<byte> keyUtf8) => FilterBits.Hash(keyUtf8, EventSeed);

    /// <summary>
    /// A mark: under this key the page has a value with no entry of its own, a list, a nested map, bytes, an integer past a <c>long</c>; or,
    /// of what spans have besides their attributes, a long text.
    /// </summary>
    public static ulong Unfiled(ulong bucket) => FilterBits.Term(bucket, UnfiledSeed);

    /// <summary>
    /// A mark: under this key the page has a text, and a range of the numbers beside it. The range covers the texts that read as
    /// numbers, as TraceQL compares them; the query language compares a text by its letters whatever it reads as.
    /// </summary>
    public static ulong TextsBesideRange(ulong bucket) => FilterBits.Term(bucket, TextsSeed);

    /// <summary>A number under <paramref name="bucket"/>. A filter finds -0 equal to 0, and writes every NaN the same.</summary>
    public static ulong Number(ulong bucket, double value)
    {
        ulong bits = value == 0 ? 0 : double.IsNaN(value) ? 0x7FF8_0000_0000_0000UL : BitConverter.DoubleToUInt64Bits(value);
        return FilterBits.Term(bucket, FilterBits.Mix(bits ^ NumberSeed));
    }

    /// <summary>A text under <paramref name="bucket"/>, blind to case. <paramref name="room"/> is where it is folded.</summary>
    public static ulong Text(ulong bucket, ReadOnlySpan<byte> utf8, PooledBytes room) =>
        FilterBits.Term(bucket, FilterBits.Hash(Folded(utf8, room), TextSeed));

    /// <summary>
    /// The text with every letter of a case class as the same one (<see cref="CaseFold"/>), UTF-8.
    /// Texts a filter finds equal come out as the same bytes, whatever each is made of: an
    /// ill-formed sequence folds to what a filter's decoding makes of it.
    /// </summary>
    private static ReadOnlySpan<byte> Folded(ReadOnlySpan<byte> utf8, PooledBytes room)
    {
        room.Clear();
        var bytes = room.GetSpan(utf8.Length);
        if (Ascii.ToUpper(utf8, bytes, out int done) == OperationStatus.Done) return bytes.Slice(0, done);

        char[] units = LargeArrayPool<char>.Shared.Rent(utf8.Length);
        int count = CaseFold.FoldUtf8(utf8, units);
        bytes = room.GetSpan(Encoding.UTF8.GetMaxByteCount(count));
        int length = Encoding.UTF8.GetBytes(units.AsSpan(0, count), bytes);
        LargeArrayPool<char>.Shared.Return(units);
        return bytes.Slice(0, length);
    }

    /// <summary>
    /// The number a filter reads the text as: any spelling of one the invariant culture knows. The
    /// same call for a value filed and for a value asked.
    /// </summary>
    public static bool TryNumber(ReadOnlySpan<byte> utf8, out double value)
    {
        value = 0;
        if (utf8.IsEmpty) return false;
        // Most texts begin with a letter, and no number begins with one but Infinity and NaN.
        int first = utf8[0] | 0x20;
        if (first is >= 'a' and <= 'z' and not ('i' or 'n')) return false;
        return double.TryParse(utf8, NumberStyles.Any, CultureInfo.InvariantCulture, out value);
    }
}

/// <summary>
/// Makes the index of one page after another: a Bloom filter over what the spans of the page say
/// (<see cref="SpanTerms"/>), and for the keys many of them have a number under, the least and the
/// greatest.
/// </summary>
internal sealed class SpanPageIndexBuilder : IDisposable
{
    /// <summary>
    /// A key gets a range when at least one span in this many has it, and numbers under it. The
    /// range costs 24 bytes a page, and a key fewer spans have is one its own entry already keeps
    /// most pages out by.
    /// </summary>
    private const int RangeRows = 64;

    // The distinct entries of the page in hand: open addressing, 0 for an empty place.
    private ulong[] _set = LargeArrayPool<ulong>.Shared.Rent(4096);
    private int _mask = 4095, _count;

    private readonly Pooled<ulong>  _rangeKeys   = new();
    private readonly Pooled<double> _rangeBounds = new();      // the least and the greatest of each
    private readonly Pooled<ulong>  _shared      = new();      // the keys a resource of the page has a number under
    private readonly Pooled<ulong>  _sharedTexts = new();      // and those it has a text under
    private readonly Pooled<ulong>  _marks       = new();
    private readonly PooledBytes    _room = new(), _map = new(), _filter = new();

    public SpanPageIndexBuilder() => _set.AsSpan(0, _mask + 1).Clear();

    private void Add(ulong entry)
    {
        if (entry == 0) entry = 1;
        int at = (int)(entry >> 32) & _mask;
        for (; _set[at] != 0; at = (at + 1) & _mask)
            if (_set[at] == entry) return;
        _set[at] = entry;
        if (++_count * 2 > _mask) Grow();
    }

    /// <summary>
    /// Says that the page has a value with no entry, as one of the marks of <see cref="SpanTerms"/>. They are kept as they are and not
    /// among the entries: there are few, and one more entry to ask of every page is one more to be wrong about.
    /// </summary>
    private void Disown(ulong mark)
    {
        var marks = _marks.Span;
        if (marks.Contains(mark) || marks.Contains(SpanTerms.Unread)) return;
        if (mark == SpanTerms.Unread || marks.Length == SpanPageIndex.MostMarks)
        {
            _marks.Clear();
            mark = SpanTerms.Unread;
        }
        _marks.Add(mark);
    }

    private void Grow()
    {
        int     size = checked((_mask + 1) * 2);
        ulong[] old  = _set, grown = LargeArrayPool<ulong>.Shared.Rent(size);
        grown.AsSpan(0, size).Clear();
        int mask = size - 1;
        foreach (ulong entry in old.AsSpan(0, _mask + 1))
        {
            if (entry == 0) continue;
            int at = (int)(entry >> 32) & mask;
            while (grown[at] != 0) at = (at + 1) & mask;
            grown[at] = entry;
        }
        (_set, _mask) = (grown, mask);
        LargeArrayPool<ulong>.Shared.Return(old);
    }

    /// <summary>Appends to <paramref name="output"/> the index of the page <paramref name="page"/> holds and has not written yet. Returns its length.</summary>
    public int Write(SpanPageBuilder page, PageAssembler table, PooledBytes output)
    {
        var names = page.Names.Texts;
        for (int i = 0; i < names.Count; i++) Add(SpanTerms.Text(SpanTerms.Name, names[i], _room));
        var services = page.Services.Texts;
        for (int i = 0; i < services.Count; i++) Add(SpanTerms.Text(SpanTerms.Service, services[i], _room));
        AddSmall(SpanTerms.Kind, page.Kinds);
        AddSmall(SpanTerms.Status, page.Statuses);

        for (int i = 0; i < page.ResourceCount; i++)
        {
            _map.Clear();
            page.WriteResource(i, _map);
            AddMap();
        }
        var walk = new Walk(this, page.RowCount);
        page.Attributes.Visit(ref walk);
        walk.EndName();
        AddStatuses(page.HttpStatuses);
        foreach (var more in page.More) AddMore(more);

        int length = WriteTo(table, output);
        Clear();
        return length;
    }

    private void AddSmall(ulong bucket, ReadOnlySpan<int> values)
    {
        ulong seen = 0;
        foreach (int value in values) seen |= 1UL << (value & 63);
        for (; seen != 0; seen &= seen - 1) Add(SpanTerms.Number(bucket, BitOperations.TrailingZeroCount(seen)));
    }

    /// <summary>
    /// The HTTP statuses the spans were given, and the bare entry that says some span has one. None
    /// is none: 0 is not a status, and no comparison is true of it.
    /// </summary>
    private void AddStatuses(ReadOnlySpan<long> statuses)
    {
        long last = 0, min = long.MaxValue, max = long.MinValue;
        foreach (long status in statuses)
        {
            if (status == 0 || status == last) continue;
            last = status;
            min  = Math.Min(min, status);
            max  = Math.Max(max, status);
            Add(SpanTerms.Number(SpanTerms.Http, status));
        }
        if (max < min) return;
        Add(SpanTerms.Http);
        AddRange(SpanTerms.Http, min, max);
    }

    private void AddRange(ulong bucket, double min, double max)
    {
        _rangeKeys.Add(bucket);
        _rangeBounds.Add(min);
        _rangeBounds.Add(max);
    }

    /// <summary>
    /// The pairs of the one whole map in <see cref="_map"/>, each as a filter finds it. For the maps
    /// there are few of: the resources, and the rows a page could not pull apart.
    /// </summary>
    private void AddMap()
    {
        var pairs = new SpanAttributeBlob.Pairs(_map.WrittenMemory);
        if (!pairs.AreRead) Disown(SpanTerms.Unread);
        while (pairs.TryNext(out var key, out var value))
        {
            ulong bucket = SpanTerms.Key(key);
            Add(bucket);
            if (AddValue(bucket, in value, out _)) _shared.Add(bucket);
            if (value.Kind == SpanAttrKind.Utf8String) _sharedTexts.Add(bucket);
        }
    }

    /// <summary>What a span has besides its attributes, as a filter finds it. One whose bytes do not read has nothing, to a filter as well.</summary>
    private void AddMore(ReadOnlySpan<byte> more)
    {
        var reader = SpanMoreReader.OfThisThread;
        if (!reader.TryRead(more)) return;
        _map.Clear();
        _map.Write(more);
        var bytes = _map.WrittenMemory;

        if (!reader.StatusText.IsEmpty) AddOf(SpanTerms.StatusText, new() { Kind = SpanAttrKind.Utf8String, Utf8 = reader.StatusText.In(bytes) });
        foreach (ref readonly var e in reader.Events)
        {
            AddOf(SpanTerms.EventName, new() { Kind = SpanAttrKind.Utf8String, Utf8 = e.Name.In(bytes) });
            var pairs = new SpanAttributeBlob.Pairs(e.Attributes.In(bytes));
            while (pairs.TryNext(out var key, out var value)) AddOf(SpanTerms.EventKey(key), in value);
        }

        void AddOf(ulong bucket, in SpanAttrValue value)
        {
            Add(bucket);
            if (value.Kind == SpanAttrKind.Utf8String && value.Utf8.Length > SpanPageIndex.LongestFiled) Disown(SpanTerms.Unfiled(bucket));
            else AddValue(bucket, in value, out _);
        }
    }

    /// <summary>
    /// One value as a filter finds it, or the mark that it has none. True when it compares as a number, which is then
    /// <paramref name="number"/>.
    /// </summary>
    private bool AddValue(ulong bucket, in SpanAttrValue value, out double number)
    {
        number = 0;
        switch (value.Kind)
        {
            case SpanAttrKind.Integer: number = value.Integer; break;
            case SpanAttrKind.Float:   number = value.Float; break;
            case SpanAttrKind.Boolean:
                Add(SpanTerms.Text(bucket, value.Boolean ? "True"u8 : "False"u8, _room));
                return false;
            case SpanAttrKind.Utf8String:
                if (SpanTerms.TryNumber(value.Utf8.Span, out number)) break;
                Add(SpanTerms.Text(bucket, value.Utf8.Span, _room));
                return false;
            case SpanAttrKind.Null:
                return false;
            default:
                Disown(SpanTerms.Unfiled(bucket));
                return false;
        }
        Add(SpanTerms.Number(bucket, number));
        return true;
    }

    /// <summary>Files the attributes that are columns of the page, a key at a time.</summary>
    private struct Walk(SpanPageIndexBuilder index, int rows) : IPropertyVisitor
    {
        private ulong  _bucket;
        private bool   _open, _texts;
        private long   _numbers;
        private double _min, _max;

        public void Name(ReadOnlySpan<byte> name)
        {
            EndName();
            _open    = true;
            _texts   = false;
            _bucket  = SpanTerms.Key(name);
            _numbers = 0;
            _min     = double.PositiveInfinity;
            _max     = double.NegativeInfinity;
            index.Add(_bucket);
        }

        public void EndName()
        {
            // A range that leaves out a number some span has says "no" to it, and those of the
            // resources are not in this one.
            if (_open && _numbers * RangeRows >= rows && _min <= _max && !index._shared.Span.Contains(_bucket))
            {
                index.AddRange(_bucket, _min, _max);
                if (_texts || index._sharedTexts.Span.Contains(_bucket)) index.Disown(SpanTerms.TextsBesideRange(_bucket));
            }
            _open = false;
        }

        public void Nested() => index.Disown(SpanTerms.Unfiled(_bucket));

        private void Number(double value)
        {
            index.Add(SpanTerms.Number(_bucket, value));
            Cover(value);
        }

        private void Cover(double value)
        {
            if (value < _min) _min = value;
            if (value > _max) _max = value;
        }

        public void Integers(ReadOnlySpan<long> values)
        {
            _numbers += values.Length;
            for (int i = 0; i < values.Length; i++)
                if (i == 0 || values[i] != values[i - 1]) Number(values[i]);
        }

        public void Doubles(ReadOnlySpan<long> bits)
        {
            _numbers += bits.Length;
            for (int i = 0; i < bits.Length; i++)
                if (i == 0 || bits[i] != bits[i - 1]) Number(BitConverter.Int64BitsToDouble(bits[i]));
        }

        public void Flags(ReadOnlySpan<byte> flags)
        {
            if (flags.ContainsAnyExcept((byte)0)) index.Add(SpanTerms.Text(_bucket, "True"u8, index._room));
            if (flags.Contains((byte)0)) index.Add(SpanTerms.Text(_bucket, "False"u8, index._room));
        }

        public void Texts(StringColumnBuilder texts)
        {
            bool numbers = false;
            _texts = true;
            foreach (var text in texts)
            {
                if (SpanTerms.TryNumber(text, out double number))
                {
                    numbers = true;
                    Number(number);
                }
                else index.Add(SpanTerms.Text(_bucket, text, index._room));
            }
            // How many of the spans have the texts that are numbers is not asked: as many as have texts at most.
            if (numbers) _numbers += texts.Count;
        }

        // One of these may still be a number or a text to a filter, in a spelling the page keeps as
        // its bytes. The key alone would then answer "no" for its value, so it is read as a filter does.
        public void Bytes(StringColumnBuilder values)
        {
            foreach (var value in values)
            {
                byte head = value[0];
                if (head is (>= 0x80 and <= 0x9f) or (>= 0xc4 and <= 0xc6) or (>= 0xdc and <= 0xdf))   // a map, a list, bytes
                {
                    index.Disown(SpanTerms.Unfiled(_bucket));
                    continue;
                }
                index._map.Clear();
                index._map.Write([0x81, 0xA0]);          // the value as the one pair of a map, under ""
                index._map.Write(value);
                var pair = new SpanAttributeBlob.Pairs(index._map.WrittenMemory);
                pair.TryNext(out _, out var found);      // of a value that does not read nothing is found, which is filed as such
                bool number = index.AddValue(_bucket, in found, out double read);
                if (found.Kind == SpanAttrKind.Utf8String) _texts = true;
                if (!number) continue;
                _numbers++;
                Cover(read);
            }
        }

        public void WholeMaps(StringColumnBuilder maps)
        {
            EndName();
            // Their numbers are in no range either, and which names those are is not known yet.
            index._rangeKeys.Clear();
            index._rangeBounds.Clear();
            foreach (var map in maps)
            {
                index._map.Clear();
                index._map.Write(map);
                index.AddMap();
            }
        }
    }

    private int WriteTo(PageAssembler table, PooledBytes output)
    {
        _filter.Clear();
        int bytes  = FilterBits.Bytes(_count, SpanPageIndex.BitsPerEntry);
        var filter = _filter.GetSpan(bytes).Slice(0, bytes);
        filter.Clear();
        foreach (ulong entry in _set.AsSpan(0, _mask + 1))
            if (entry != 0) FilterBits.Set(filter, entry, SpanPageIndex.Probes);
        _filter.Advance(bytes);

        table.Begin();
        table.IntChunk(ChunkKind.TableColumn, SpanPageIndex.About, [SpanPageIndex.Version, unchecked((long)CaseFold.Fingerprint)], tryDelta: false);
        table.OpaqueChunk(ChunkKind.TableColumn, SpanPageIndex.Filter, bytes, _filter.Written);
        if (_rangeKeys.Count > 0)
        {
            table.OpaqueChunk(ChunkKind.TableColumn, SpanPageIndex.RangeKeys, _rangeKeys.Count, MemoryMarshal.AsBytes(_rangeKeys.Span));
            table.OpaqueChunk(ChunkKind.TableColumn, SpanPageIndex.RangeBounds, _rangeBounds.Count, MemoryMarshal.AsBytes(_rangeBounds.Span));
        }
        if (_marks.Count > 0) table.OpaqueChunk(ChunkKind.TableColumn, SpanPageIndex.Marks, _marks.Count, MemoryMarshal.AsBytes(_marks.Span));
        table.IntChunk(ChunkKind.TableColumn, SpanPageIndex.More, [SpanPageIndex.MoreVersion], tryDelta: false);
        return table.Finish(1, 0, 0, output);
    }

    private void Clear()
    {
        _set.AsSpan(0, _mask + 1).Clear();
        _count = 0;
        _rangeKeys.Clear();
        _rangeBounds.Clear();
        _shared.Clear();
        _sharedTexts.Clear();
        _marks.Clear();
    }

    public void Dispose()
    {
        ulong[] old = _set;
        _set = [];
        if (old.Length > 0) LargeArrayPool<ulong>.Shared.Return(old);
        _rangeKeys.Dispose();
        _rangeBounds.Dispose();
        _shared.Dispose();
        _sharedTexts.Dispose();
        _marks.Dispose();
        _room.Dispose();
        _map.Dispose();
        _filter.Dispose();
    }
}

/// <summary>
/// The index of one page, read: what the page cannot hold.
///
/// <para>NEVER A FALSE "NO". A question it answers "no" is one no span of the page answers "yes" to;
/// a page it lets through is read, and its spans judged by the filter itself.</para>
/// </summary>
internal sealed class SpanPageIndex : IDisposable
{
    /// <summary>Goes up when a page of the same spans would get other entries: an index of another version answers nothing.</summary>
    public const int Version = 1;

    /// <summary>Ten bits an entry and seven of them set: wrong about a page once in a hundred and twenty.</summary>
    public const int BitsPerEntry = 10;
    public static readonly int Probes = FilterBits.Probes(BitsPerEntry);

    /// <summary>A page with more marks than this has the one that stands for them all: a list in it as long as the page would be read for nothing.</summary>
    public const int MostMarks = 256;

    /// <summary>The longest text, in bytes, that has an entry among what spans have besides their attributes.</summary>
    public const int LongestFiled = 1024;

    /// <summary>
    /// The same as <see cref="Version"/> of what spans have besides their attributes, which was not filed at first: an index that does not
    /// say so answers nothing about it.
    /// </summary>
    public const int MoreVersion = 1;

    // The columns of its table.
    public const int About = 0, Filter = 1, RangeKeys = 2, RangeBounds = 3, Marks = 4, More = 5;

    private readonly SpanTable      _table  = new();
    private readonly PooledBytes    _filter = new(), _keys = new(), _bounds = new(), _marks = new();
    private readonly Pooled<long>   _about  = new();
    private bool _known, _disownsAll;

    public void Open(ReadOnlyMemory<byte> block)
    {
        _table.Open(block);
        _known = _table.Ints(About, 2, _about)[0] == Version;
        SameFold = _known && unchecked((ulong)_about[1]) == CaseFold.Fingerprint;
        _table.Fixed(Filter, _table.Count(Filter), 1, _filter);
        if ((_filter.Length & 7) != 0) throw new InvalidDataException("The filter of a page index is not whole words.");
        int ranges = _table.Count(RangeKeys);
        _keys.Clear();
        _bounds.Clear();
        if (ranges > 0)
        {
            _table.Fixed(RangeKeys, ranges, sizeof(ulong), _keys);
            _table.Fixed(RangeBounds, ranges * 2, sizeof(double), _bounds);
        }
        _marks.Clear();
        if (_table.Count(Marks) is > 0 and var marks) _table.Fixed(Marks, marks, sizeof(ulong), _marks);
        _disownsAll = !_known || HasMark(SpanTerms.Unread);
        KnowsMore   = _known && _table.Count(More) > 0 && _table.One(More) == MoreVersion;
    }

    private bool HasMark(ulong mark) => MemoryMarshal.Cast<byte, ulong>(_marks.Written).Contains(mark);

    /// <summary>Whether what the spans have besides their attributes is filed. Where it is not, the index has no "no" for a question about it.</summary>
    public bool KnowsMore { get; private set; }

    /// <summary>
    /// Whether the texts of the page were folded with the table this build folds a question with.
    /// Where they were not, only a text of ASCII letters may be asked for: those fold the same under
    /// every table there has been.
    /// </summary>
    public bool SameFold { get; private set; }

    /// <summary>False when no span of the page has <paramref name="entry"/>, one of <see cref="SpanTerms"/>.</summary>
    public bool MayHold(ulong entry) => !_known || FilterBits.MayHold(_filter.Written, entry == 0 ? 1 : entry, Probes);

    /// <summary>
    /// Whether the index says of itself that it has no entry for what <paramref name="mark"/> is about, one of the marks of
    /// <see cref="SpanTerms"/>. This it knows for sure, either way.
    /// </summary>
    public bool Disowns(ulong mark) => _disownsAll || HasMark(mark);

    /// <summary>
    /// The numbers the page has under <paramref name="bucket"/> lie from <paramref name="min"/> to
    /// <paramref name="max"/>. False when the page does not say: that is no statement about them.
    /// </summary>
    public bool TryRange(ulong bucket, out double min, out double max)
    {
        min = max = 0;
        if (!_known) return false;
        int at = MemoryMarshal.Cast<byte, ulong>(_keys.Written).IndexOf(bucket);
        if (at < 0) return false;
        min = BinaryPrimitives.ReadDoubleLittleEndian(_bounds.Written.Slice(at * 16));
        max = BinaryPrimitives.ReadDoubleLittleEndian(_bounds.Written.Slice(at * 16 + 8));
        return true;
    }

    /// <summary>Gives the buffers up, to be rented again when an index is next opened.</summary>
    public void Release()
    {
        _table.Release();
        _filter.Dispose();
        _keys.Dispose();
        _bounds.Dispose();
        _marks.Dispose();
        _about.Dispose();
    }

    public void Dispose()
    {
        Release();
        _table.Dispose();
    }
}
