using Ameto.Columnar;

namespace Ameto.Tracing.Storage;

/// <summary>A span in memory (<see cref="SpanRows"/>). 80 bytes, and beside them its own attributes and what else it has.</summary>
internal struct SpanRow
{
    public TraceId TraceId;
    public SpanId  SpanId;
    public SpanId  ParentSpanId;
    public long    StartTimeUnixNano;
    public long    DurationNanos;

    /// <summary>The pool's string when it has room for it: then it is one for all spans of the name.</summary>
    public string  Name;

    /// <summary>What sent it: its service, and the attributes it has like all other spans from there.</summary>
    public SpanResource Resource;

    /// <summary>Where its own attributes are, with what it has besides them behind (<see cref="SpanRows.OwnOf"/>, <see cref="SpanRows.MoreOf"/>), and how long that is, as <see cref="SpanTail"/> keeps it.</summary>
    public uint Place;
    public int  TailLength;

    /// <summary>For the index of the traces (<see cref="SpanTier"/>): the span before it in its bucket, its number and one. 0 of the first.</summary>
    public int  Before;

    public short          HttpStatusCode;
    public SpanKind       Kind;
    public SpanStatusCode Status;
}

/// <summary>What sent a span: the service, and the attributes of its resource. One for all spans that came from there.</summary>
/// <param name="pairs">The attributes as they came, name and value after name and value, without the header of a map.</param>
/// <param name="count">How many they are.</param>
internal sealed class SpanResource(string service, byte[] pairs, int count)
{
    public readonly string Service = service;
    public readonly byte[] Pairs   = pairs;
    public readonly int    Count   = count;

    /// <summary>Another with the same hash.</summary>
    public SpanResource? Next { get; init; }

    public bool Is(string service, ReadOnlySpan<byte> pairs) => string.Equals(Service, service, StringComparison.Ordinal) && pairs.SequenceEqual(Pairs);
}

/// <summary>
/// SPANS IN MEMORY, in the order they came: their fields in rows of one size, their attributes as the bytes that came, and what
/// they share with others once. An object for each, with an array of its bytes and its place in a list for each trace, took twice the
/// memory, and the garbage collector's time to walk them all.
///
/// <para><b>WHAT IS THERE DOES NOT MOVE OR CHANGE.</b> One thread adds, and whoever knows a number of spans that are there
/// (<see cref="SpanRun"/>) reads them with no lock, while more are added behind them. The rows and the bytes lie in pieces small enough
/// for the garbage collector to treat as ordinary objects; when one is full another is begun.</para>
/// </summary>
internal sealed class SpanRows
{
    private const int RowBits = 9, RowsEach = 1 << RowBits;

    /// <summary>The bytes of a piece, and from how many on a span's own have an array to themselves.</summary>
    private const int BytesEach = 1 << 16, LongFrom = BytesEach / 4;

    /// <summary>What a span takes beside its attributes, and a resource beside its pairs: itself, the head of its array and its entry in the table.</summary>
    public const int BytesOfRow = 80, BytesOfResource = 120;

    // A reader takes the array of the pieces as it is. When it has to grow, another takes its place.
    private SpanRow[][] _rows  = [];
    private byte[][]    _bytes = [];
    private byte[][]    _long  = [];
    private int _piece = -1, _used = BytesEach, _longs;      // of the bytes: the piece that is being filled, and how far

    private readonly Dictionary<int, SpanResource> _resources = [];
    private SpanResource? _last;

    public int Count { get; private set; }

    /// <summary>
    /// What it all weighs, about, and what is there once is counted once: a row for each span and the attributes that are its own; those of a
    /// resource for all the spans that came from there together. A name or a service is a string of a pool, one for all that have it, and
    /// counts for nothing. One the pool had no room for is the span's alone, and counts for what it is. So does what was left of a piece
    /// when another was begun: a fifth of it at most, of spans with a little over 13 KB each.
    /// <c>TraceHotTierProbe</c> weighs a tier: of ordinary spans, eight attributes in 375 bytes and nothing to share, 455 B each.
    /// </summary>
    public long Bytes { get; private set; }

    public ref readonly SpanRow this[int span] => ref _rows[span >> RowBits][span & (RowsEach - 1)];

    /// <summary>The spans there are now.</summary>
    public SpanRun All => new(this, Count);

    /// <summary>The rows from <paramref name="span"/> on that lie together.</summary>
    public ReadOnlySpan<SpanRow> From(int span) => _rows[span >> RowBits].AsSpan(span & (RowsEach - 1));

    // ── Adding ────────────────────────────────────────────────────────────

    /// <summary>
    /// The first half of adding a span: all that can run out of memory. Nothing that is there changes, so that when it throws, or what
    /// the caller has to do between the two halves does, the span is not in and can be added again.
    /// </summary>
    /// <param name="attributes">Its map, which begins with the attributes of its resource.</param>
    /// <param name="resourceBytes">How many bytes behind the header those are. 0 when nobody has said.</param>
    /// <param name="more">What it has besides them (<see cref="SpanMore"/>), empty when it has nothing.</param>
    /// <returns>What it came from, for <see cref="Add"/>.</returns>
    public SpanResource MakeRoom(string service, bool isServicePooled, ReadOnlySpan<byte> attributes, int resourceBytes, ReadOnlySpan<byte> more)
    {
        var resource = ResourceOf(service, isServicePooled, attributes, resourceBytes);
        if (!Has(_rows, Count >> RowBits)) Put(ref _rows, Count >> RowBits, new SpanRow[RowsEach]);

        int bytes = SpanTail.Bytes(TailLengthOf(attributes, resource, more));
        if (bytes > LongFrom)
        {
            var own = GC.AllocateUninitializedArray<byte>(bytes);
            Write(attributes, resource, more, own);
            Put(ref _long, _longs, own);
        }
        else if (bytes > BytesEach - _used)
        {
            if (_piece == ushort.MaxValue) throw new InvalidOperationException("There are as many attributes as can be told apart by their place.");
            if (!Has(_bytes, _piece + 1)) Put(ref _bytes, _piece + 1, GC.AllocateUninitializedArray<byte>(BytesEach));
            Bytes += BytesEach - _used;
            _piece++;
            _used = 0;
        }
        return resource;
    }

    /// <summary>The second half, after <see cref="MakeRoom"/> with the same attributes. It cannot fail.</summary>
    /// <param name="before"><see cref="SpanRow.Before"/>.</param>
    public void Add(in SpanHeader span, string name, bool isNamePooled, SpanResource resource, ReadOnlySpan<byte> attributes, ReadOnlySpan<byte> more, int before = 0)
    {
        int  length = TailLengthOf(attributes, resource, more);
        int  bytes  = SpanTail.Bytes(length);
        uint place  = 0;
        if (bytes > LongFrom) place = (uint)_longs++;
        else if (bytes > 0)
        {
            Write(attributes, resource, more, _bytes[_piece].AsSpan(_used, bytes));
            place  = (uint)_piece << 16 | (uint)_used;
            _used += bytes;
        }
        _rows[Count >> RowBits][Count & (RowsEach - 1)] = new SpanRow
        {
            TraceId           = span.TraceId,
            SpanId            = span.SpanId,
            ParentSpanId      = span.ParentSpanId,
            StartTimeUnixNano = span.StartTimeUnixNano,
            DurationNanos     = span.DurationNanos,
            Name              = name,
            Resource          = resource,
            Place             = place,
            TailLength        = length,
            Before            = before,
            HttpStatusCode    = span.HttpStatusCode,
            Kind              = span.Kind,
            Status            = span.Status,
        };
        Count++;
        Bytes += BytesOfRow + bytes + (isNamePooled ? 0 : SpanStringPools.UnpooledStringBytes(name));
    }

    private static int TailLengthOf(ReadOnlySpan<byte> attributes, SpanResource resource, ReadOnlySpan<byte> more) =>
        SpanTail.LengthOf(attributes.Length - resource.Pairs.Length, more.Length);

    /// <summary>What is kept of a span beside its row: its map without the pairs of its resource, and what it has besides.</summary>
    private static void Write(ReadOnlySpan<byte> attributes, SpanResource resource, ReadOnlySpan<byte> more, Span<byte> to)
    {
        int header = HeaderOf(attributes, resource);
        var own    = attributes[(header + resource.Pairs.Length)..];
        attributes[..header].CopyTo(to);
        own.CopyTo(to[header..]);
        SpanTail.Write(more, to[(header + own.Length)..]);
    }

    /// <summary>Forgets the spans and keeps the room they took, for more of the same: when nobody has a run of them any more.</summary>
    public void Clear()
    {
        for (int span = 0; span < Count; span += RowsEach) Array.Clear(_rows[span >> RowBits]);
        Array.Clear(_long);
        Count  = _longs = 0;
        _piece = -1;
        _used  = BytesEach;
        Bytes  = 0;
        _resources.Clear();
        _last = null;
    }

    private static bool Has<T>(T[][] pieces, int number) => number < pieces.Length && pieces[number] is not null;

    private static void Put<T>(ref T[][] pieces, int number, T[] one)
    {
        if (number == pieces.Length)
        {
            var more = new T[Math.Max(8, 2 * pieces.Length)][];
            pieces.CopyTo(more, 0);
            pieces = more;
        }
        pieces[number] = one;
    }

    /// <summary>How many bytes the header of a map is that has the pairs of a resource behind it.</summary>
    private static int HeaderOf(ReadOnlySpan<byte> map, SpanResource resource)
    {
        int at = 0;
        if (resource.Count > 0) MsgPackCanon.TryReadMapHeader(map, ref at, out _);
        return at;
    }

    // ── Resources ──────────────────────────────────────────────────────────

    /// <summary>What sent a span with this map. When its pairs do not come apart where it is said, all of them are the span's own.</summary>
    private SpanResource ResourceOf(string service, bool isServicePooled, ReadOnlySpan<byte> map, int resourceBytes)
    {
        int at = 0, all = 0;
        var pairs = resourceBytes > 0 && MsgPackCanon.TryReadMapHeader(map, ref at, out all) && resourceBytes <= map.Length - at
            ? map.Slice(at, resourceBytes) : default;

        if (_last is not null && _last.Is(service, pairs) && _last.Count <= all) return _last;       // as the span before, mostly

        var hash = new HashCode();
        hash.Add(service, StringComparer.Ordinal);
        hash.AddBytes(pairs);
        int key = hash.ToHashCode();
        for (var known = _resources.GetValueOrDefault(key); known is not null; known = known.Next)
            if (known.Is(service, pairs) && known.Count <= all) return _last = known;

        int count = CountOf(pairs);
        if (count > all || (count == 0 && !pairs.IsEmpty)) return ResourceOf(service, isServicePooled, map, 0);

        var resource = new SpanResource(service, pairs.ToArray(), count) { Next = _resources.GetValueOrDefault(key) };
        _resources[key] = resource;
        Bytes += BytesOfResource + pairs.Length + (isServicePooled ? 0 : SpanStringPools.UnpooledStringBytes(service));
        return _last = resource;
    }

    /// <summary>How many pairs some bytes are; 0 when they do not end where a pair does.</summary>
    private static int CountOf(ReadOnlySpan<byte> pairs)
    {
        int count = 0;
        for (int at = 0; at < pairs.Length; count++)
            if (!MsgPackCanon.TrySkip(pairs, ref at) || !MsgPackCanon.TrySkip(pairs, ref at)) return 0;
        return count;
    }

    // ── Reading ───────────────────────────────────────────────────────────

    /// <summary>
    /// The attributes a span does not share: its map as it came, without the pairs of its resource behind the header. The header
    /// counts those too.
    /// </summary>
    public ReadOnlySpan<byte> OwnOf(in SpanRow span) => SpanTail.Attributes(TailOf(in span), span.TailLength);

    /// <summary>What a span has besides its attributes, byte for byte as it came; empty when it has nothing (<see cref="SpanMore"/>).</summary>
    public ReadOnlySpan<byte> MoreOf(in SpanRow span) => span.TailLength >= 0 ? default : SpanTail.More(TailOf(in span), span.TailLength);

    /// <summary>The same as memory of these spans: for a filter, which finds its values in it.</summary>
    public ReadOnlyMemory<byte> MoreMemoryOf(in SpanRow span)
    {
        if (span.TailLength >= 0) return default;
        int bytes = SpanTail.Bytes(span.TailLength);
        var tail  = bytes > LongFrom ? _long[span.Place].AsMemory() : _bytes[span.Place >> 16].AsMemory((int)(span.Place & 0xFFFF), bytes);
        return SpanTail.More(tail, span.TailLength);
    }

    private ReadOnlySpan<byte> TailOf(in SpanRow span) => SpanTail.Bytes(span.TailLength) switch
    {
        0                   => default,
        > LongFrom          => _long[span.Place],
        var bytes           => _bytes[span.Place >> 16].AsSpan((int)(span.Place & 0xFFFF), bytes),
    };

    /// <summary>The span's whole map, byte for byte as it came.</summary>
    public byte[] MapOf(in SpanRow span)
    {
        var own = OwnOf(in span);
        int header = HeaderOf(own, span.Resource);
        return [.. own[..header], .. span.Resource.Pairs, .. own[header..]];
    }

    /// <inheritdoc cref="MapOf"/>
    public void WriteMap(in SpanRow span, PooledBytes to)
    {
        var own = OwnOf(in span);
        int header = HeaderOf(own, span.Resource);
        to.Write(own[..header]);
        to.Write(span.Resource.Pairs);
        to.Write(own[header..]);
    }

    /// <summary>
    /// The same with no pairs but those of a few keys, as a page of a file has it (<see cref="Segments.NarrowMaps"/>): its resource's first, as they
    /// came; nothing for a span that has none. A map that does not come apart is written whole.
    /// </summary>
    /// <returns>How many of the bytes behind the header are the resource's.</returns>
    public int WriteMap(in SpanRow span, SpanAttributeKeys keys, PooledBytes to)
    {
        var own = OwnOf(in span);
        if (own.IsEmpty) return 0;
        var pairs = span.Resource.Pairs.AsSpan();
        int at = 0, count = 0, shared = span.Resource.Count;
        if (!MsgPackCanon.TryReadMapHeader(own, ref at, out int all)
            || !Pick(pairs, shared, keys, null, ref count) || !Pick(own[at..], all - shared, keys, null, ref count))
        {
            WriteMap(in span, to);
            return pairs.Length;
        }
        if (count == 0) return 0;

        MsgPackCanon.WriteMapHeader(to, count);
        int from = to.Length;
        Pick(pairs, shared, keys, to, ref count);
        int length = to.Length - from;
        Pick(own[at..], all - shared, keys, to, ref count);
        return length;
    }

    /// <summary>Counts the pairs that are under one of the keys, and writes them when there is something to write them to. False when they do not come apart.</summary>
    private static bool Pick(ReadOnlySpan<byte> pairs, int all, SpanAttributeKeys keys, PooledBytes? to, ref int count)
    {
        int at = 0;
        for (int i = 0; i < all; i++)
        {
            int pair = at;
            if (!MsgPackCanon.TryReadString(pairs, ref at, out int name, out int length) || !MsgPackCanon.TrySkip(pairs, ref at)) return false;
            if (!keys.Has(pairs.Slice(name, length))) continue;
            to?.Write(pairs[pair..at]);
            count++;
        }
        return at == pairs.Length;
    }

    /// <summary>The span as a record of its own, which is a reader's.</summary>
    /// <param name="attributes">Without them the record says it has none: for a reader that does not look at them.</param>
    /// <param name="keys">Those the reader looks at; null when it may look at any.</param>
    /// <param name="more">How much of what it has besides them (<see cref="SpanRecord.MoreBytes"/>).</param>
    public SpanRecord RecordOf(in SpanRow span, bool attributes = true, SpanAttributeKeys? keys = null, SpanMorePart more = SpanMorePart.None)
    {
        byte[] map = [];
        int shared = 0;
        if (attributes && keys is null) (map, shared) = (MapOf(in span), span.Resource.Pairs.Length);
        else if (attributes)
        {
            using var some = new PooledBytes();
            shared = WriteMap(in span, keys!, some);
            map    = some.Written.ToArray();
        }
        return new()
        {
            TraceId           = span.TraceId,
            SpanId            = span.SpanId,
            ParentSpanId      = span.ParentSpanId,
            StartTimeUnixNano = span.StartTimeUnixNano,
            DurationNanos     = span.DurationNanos,
            Name              = span.Name,
            ServiceName       = span.Resource.Service,
            Kind              = span.Kind,
            Status            = span.Status,
            HttpStatusCode    = span.HttpStatusCode,
            AttributesBytes   = map,
            ResourceBytes     = shared,
            MoreBytes         = SpanMore.Copy(MoreOf(in span), more),
        };
    }
}

/// <summary>The first spans of some <see cref="SpanRows"/>, so many as there were when it was taken. They stay as they are.</summary>
internal readonly struct SpanRun(SpanRows rows, int count)
{
    public int Count => count;

    /// <summary>What they lie in: for their attributes.</summary>
    public SpanRows Rows => rows;

    public ref readonly SpanRow this[int span] => ref rows[span];

    public Enumerator GetEnumerator() => new(rows, count);

    /// <summary>One span after another, in the order they came.</summary>
    public ref struct Enumerator(SpanRows rows, int count)
    {
        private ReadOnlySpan<SpanRow> _piece;
        private int _at = -1, _next;

        public readonly ref readonly SpanRow Current => ref _piece[_at];

        public bool MoveNext()
        {
            if (_next >= count) return false;
            if (++_at >= _piece.Length)
            {
                _piece = rows.From(_next);
                _at    = 0;
            }
            _next++;
            return true;
        }
    }
}

/// <summary>
/// One record that is filled in as one span in memory after another: for a filter, which asks a record, and for a reader that keeps none.
/// What it was before is gone with the next.
/// </summary>
internal sealed class SpanDraft : IDisposable
{
    private readonly SpanRecord  _span = new();
    private readonly PooledBytes _map  = new(0);

    /// <param name="attributes">Without them the record says it has none, and putting them together is spared.</param>
    /// <param name="more">Whether it is to say what the span has besides them (<see cref="SpanRecord.MoreBytes"/>).</param>
    public SpanRecord Of(SpanRows rows, in SpanRow span, bool attributes, bool more)
    {
        _map.Clear();
        if (attributes) rows.WriteMap(in span, _map);
        _span.Redraft(span.TraceId, span.SpanId, span.ParentSpanId, span.StartTimeUnixNano, span.DurationNanos,
                      span.Name, span.Resource.Service, span.Kind, span.Status, span.HttpStatusCode, _map.WrittenMemory,
                      more ? rows.MoreMemoryOf(in span) : default);
        return _span;
    }

    public void Dispose() => _map.Dispose();
}
