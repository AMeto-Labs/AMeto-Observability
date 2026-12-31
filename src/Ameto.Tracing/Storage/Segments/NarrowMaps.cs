using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// The attribute maps of a page's spans with no pairs but those of a few keys (<see cref="SpanAttributeKeys"/>),
/// for a reader that looks at no others: a span costs its few pairs, however many it has beside them. The values of
/// a key are read as one column of the page; when the reader asks for few of its spans, each is read by itself, for a
/// column is unpacked for all of them.
///
/// <para>Where the columns do not say what a span has under a key (a list, a nested map, a name that is there
/// twice, a map no page can pull apart) the map is written whole. Of a span read by itself that is only the last of these.</para>
///
/// <para>For one reader, and for one page after another (<see cref="Start"/>).</para>
/// </summary>
internal sealed class NarrowMaps : IDisposable
{
    private sealed class Column(byte[] key)
    {
        public readonly byte[] Key = key, Token = TokenOf(key);
        public readonly Pooled<PageValueKind> Kinds  = new();
        public readonly Pooled<long>          Values = new();
        public int Text;

        private static byte[] TokenOf(byte[] key)
        {
            using var token = new PooledBytes(key.Length + 5);
            MsgPackCanon.WriteString(token, key);
            return token.Written.ToArray();
        }
    }

    /// <summary>The pairs of a resource that are under one of the keys, and where they lie in <see cref="_pairs"/>.</summary>
    private readonly record struct Shared(int Count, int Start, int Length);

    private const int NotLookedAt = -1, Unreadable = -2;

    private readonly Column[]       _columns;
    private readonly Pooled<Shared> _shared = new();   // of each resource of the page
    private readonly PooledBytes    _pairs  = new();
    private readonly PooledBytes    _own    = new(0);  // those of a span that is read by itself
    private SpanPage? _page;
    private bool      _loaded, _byRow;

    public NarrowMaps(SpanAttributeKeys keys)
    {
        Keys     = keys;
        _columns = Array.ConvertAll(keys.Utf8, static key => new Column(key));
    }

    public SpanAttributeKeys Keys { get; }

    /// <summary>The rows are of <paramref name="page"/> from now on. Nothing of it is read before a row's map is asked for.</summary>
    /// <param name="rows">How many of them may be asked for.</param>
    public void Start(SpanPage page, int rows)
    {
        _page   = page;
        _loaded = false;
        _byRow  = AreFew(rows, page.RowCount);
    }

    /// <summary>
    /// Whether so many of a page's rows are so few that each is read by itself. Measured over pages of some seven thousand rows: with
    /// one key 400 of them take as long by themselves as by its column, with three keys 1000 do, with seven 2000.
    /// </summary>
    internal static bool AreFew(int rows, int all) => rows <= all / 16;

    private void Load(SpanPage page)
    {
        if (!_byRow)
            foreach (var column in _columns)
                page.ReadValues(column.Key, column.Kinds.Resize(page.RowCount), column.Values.Resize(page.RowCount), out column.Text);
        page.Unpacked(SpanPage.ResourceText);
        _shared.Resize(page.TextSlots(SpanPage.ResourceText)).Fill(new Shared(NotLookedAt, 0, 0));
        _pairs.Clear();
        _loaded = true;
    }

    /// <summary>
    /// Appends the map of the span in <paramref name="row"/> to <paramref name="dst"/>, its resource's pairs
    /// first; nothing for a span that has none of the keys. Returns how many of the bytes behind the map's
    /// header are the resource's, as <see cref="SpanPage.WriteAttributes"/> does.
    /// </summary>
    public int Write(int row, PooledBytes dst)
    {
        var page = _page ?? throw new InvalidOperationException("A row was asked for before its page.");
        if (_columns.Length == 0) return 0;
        if (!_loaded) Load(page);

        int slot = page.SlotsOf(SpanPage.ResourceText)[row];
        if (_shared[slot].Count == NotLookedAt) _shared[slot] = LookInto(page.Resource(slot).Span);
        var shared = _shared[slot];
        if (shared.Count == Unreadable) return page.WriteAttributes(row, dst);
        if (_byRow) return WriteOne(page, row, in shared, dst);

        int pairs = shared.Count;
        foreach (var column in _columns)
        {
            var kind = column.Kinds[row];
            if (kind == PageValueKind.Other) return page.WriteAttributes(row, dst);
            if (kind != PageValueKind.Absent) pairs++;
        }
        if (pairs == 0) return 0;

        MsgPackCanon.WriteMapHeader(dst, pairs);
        dst.Write(_pairs.Written.Slice(shared.Start, shared.Length));
        foreach (var column in _columns)
        {
            var kind = column.Kinds[row];
            if (kind == PageValueKind.Absent) continue;
            dst.Write(column.Token);
            long value = column.Values[row];
            switch (kind)
            {
                case PageValueKind.Text:    MsgPackCanon.WriteString(dst, page.Text(column.Text, (int)value)); break;
                case PageValueKind.Integer: MsgPackCanon.WriteInt(dst, value); break;
                case PageValueKind.Double:  MsgPackCanon.WriteDoubleBits(dst, value); break;
                case PageValueKind.True:    dst.WriteByte(MsgPackCanon.True); break;
                case PageValueKind.False:   dst.WriteByte(MsgPackCanon.False); break;
                default:                    dst.WriteByte(MsgPackCanon.Nil); break;
            }
        }
        return shared.Length;
    }

    /// <summary>The same for a row by itself.</summary>
    private int WriteOne(SpanPage page, int row, in Shared shared, PooledBytes dst)
    {
        _own.Clear();
        int own = page.WritePairs(row, Keys.Utf8, _own);
        if (own < 0) return page.WriteAttributes(row, dst);
        if (shared.Count + own == 0) return 0;

        MsgPackCanon.WriteMapHeader(dst, shared.Count + own);
        dst.Write(_pairs.Written.Slice(shared.Start, shared.Length));
        dst.Write(_own.Written);
        return shared.Length;
    }

    /// <summary>
    /// Takes the pairs under the keys out of a resource's map, every copy of a key that is there twice. A map
    /// that does not read to its end by names and values says nothing of any key here: that is for a reader of the whole.
    /// </summary>
    private Shared LookInto(ReadOnlySpan<byte> map)
    {
        int start = _pairs.Length, count = 0, at = 0;
        if (!MsgPackCanon.TryReadMapHeader(map, ref at, out int entries)) return new Shared(Unreadable, 0, 0);
        for (int i = 0; i < entries; i++)
        {
            int pair = at;
            if (!MsgPackCanon.TryReadString(map, ref at, out int key, out int length) || !MsgPackCanon.TrySkip(map, ref at))
                return new Shared(Unreadable, 0, 0);
            if (!Keys.Has(map.Slice(key, length))) continue;
            _pairs.Write(map[pair..at]);
            count++;
        }
        return at == map.Length ? new Shared(count, start, _pairs.Length - start) : new Shared(Unreadable, 0, 0);
    }

    public void Dispose()
    {
        foreach (var column in _columns)
        {
            column.Kinds.Dispose();
            column.Values.Dispose();
        }
        _shared.Dispose();
        _pairs.Dispose();
        _own.Dispose();
    }
}
