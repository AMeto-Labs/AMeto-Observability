using Ameto.Columnar;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;

namespace Ameto.Tracing;

/// <summary>
/// A trace store that SHOWS a reader every span of a window and hands none of them over. A table that counts, adds up or
/// takes the greatest has to see a million spans and keeps a few numbers; a scan
/// (<see cref="ITraceProvider.ScanSpansAsync"/>) makes each of them an object of its own, puts them in order and holds a
/// page of them, all for a reader that throws them away.
/// </summary>
public interface ISpanFold
{
    /// <summary>
    /// Shows <paramref name="take"/> the spans of the window that <see cref="SpanFold.Predicate"/> selects, one after
    /// another, until it answers false: those no file has yet, then the pages of the files, and of either the newest first.
    /// That goes by the blocks and the pages they lie in, and by the traces of a page: they come in about the order of their
    /// time, so that a reader that ends early, or has room for some of them only, has seen the newest.
    /// <paramref name="report"/> says, when this returns, what of the window could not be read, and whether
    /// <see cref="SpanFold.Stop"/> ended it, or the most spans that may be known again (<see cref="SpanCopies.Most"/>).
    /// </summary>
    /// <param name="ct">The caller's end, an <see cref="OperationCanceledException"/>. The soft stop is <see cref="SpanFold.Stop"/>.</param>
    void FoldSpans(SpanFold fold, SpanTake take, TraceReadReport report, CancellationToken ct = default);
}

/// <summary>Takes a span off a store that shows it (<see cref="ISpanFold"/>).</summary>
/// <param name="span">One and the same record for one span after another, its attributes in a buffer that is used again: what is to outlive the call is copied out of it.</param>
/// <param name="copies">
/// Null of a span the store has once. It may hold one twice, having been sent it twice, and shows both: of those a reader WANTS
/// it takes one, and asks here which it has (<see cref="SpanCopies.Has"/>). Two that differ may be a span it wants and one it does
/// not, which the store cannot know.
/// </param>
/// <returns>False when the reader has seen enough.</returns>
public delegate bool SpanTake(SpanRecord span, SpanCopies? copies);

/// <summary>What a reader is to be shown (<see cref="ISpanFold"/>).</summary>
public sealed class SpanFold
{
    /// <summary>The window's lower bound, a span's start in nanoseconds, INCLUSIVE.</summary>
    public required long FromNano { get; init; }

    /// <summary>The window's upper bound, a span's start in nanoseconds, INCLUSIVE.</summary>
    public required long ToNano { get; init; }

    /// <summary>A span is shown when this answers TRUE. The pages of which no span can be are passed over unread.</summary>
    public required SpanPredicate Predicate { get; init; }

    /// <summary>The attributes the reader looks at; a span may come without the others. Null, any of them.</summary>
    public SpanAttributeKeys? AttributesRead { get; init; }

    /// <summary>A SOFT stop: cancelled, the reading ends where it is and says so (<see cref="TraceReadReport.Stopped"/>).</summary>
    public CancellationToken Stop { get; init; }
}

/// <summary>
/// The spans a reader has taken of those the store may show it twice (<see cref="SpanTake"/>). A span is known again by its
/// trace and its id, as in every read that drops copies; one without an id is never a copy.
///
/// <para>A span is remembered for as long as a copy of it may come. The two start at one instant, and the store shows the newest
/// first, a page at a time: when all that is still to come lies below that instant, there is none.</para>
/// </summary>
public sealed class SpanCopies : IDisposable
{
    /// <summary>
    /// The most spans remembered at one time, in 25 megabytes: more than the two million a query reads, whose own limit ends it
    /// before this one does. So many are asked about only of traces that go on for as long as the window. The reading of
    /// another reader ends with them (<see cref="TraceReadGaps.Limit"/>).
    /// </summary>
    public const int Most = MostPlaces / 32 * 31;

    private const int MostPlaces = 1 << 21, FirstPlaces = 1 << 10;

    /// <summary>An instant is kept as 32 bits, in steps of four seconds.</summary>
    private const int StartShift = 32;

    // A span is 64 bits of its trace and its id here, at the first free place from where they point to. That two of the most
    // spans there can be here have the same is less likely than one in ten million.
    private Pooled<ulong> _keys   = new();
    private Pooled<int>   _starts = new();
    private readonly int  _first, _most;
    private int _count;

    internal SpanCopies(int first = FirstPlaces, int most = MostPlaces) => (_first, _most) = (first, most);

    /// <summary>The latest start a span to come may have, in nanoseconds.</summary>
    internal long LatestToCome { get; set; } = long.MaxValue;

    /// <summary>There was no room for a span that was asked about last. It was not to be taken, and nor is one after it.</summary>
    internal bool IsFull { get; private set; }

    /// <summary>Whether the reader has taken this span before, and is not to take it again. If not, it is taken note of.</summary>
    public bool Has(SpanRecord span)
    {
        if (span.SpanId.IsEmpty) return false;
        ulong key = Math.Max(LateCalls.KeyOf(span.TraceId, span.SpanId.RawValue), 1);   // 0 is a free place
        if (_count > 0 && Find(key, out _)) return true;
        if (_count >= RoomIn(_keys.Count) && !MakeRoom()) return IsFull = true;
        Put(key, (int)(span.StartTimeUnixNano >> StartShift));
        _count++;
        return false;
    }

    /// <summary>
    /// How many spans so many places are for: three to four, for then each is found within a few looks. When there are to be no
    /// more places they are filled up. The last of two million take some hundred looks each, a tenth of a second for all.
    /// </summary>
    private int RoomIn(int places) => (int)(places < _most ? 3L * places / 4 : 31L * places / 32);

    private bool Find(ulong key, out int at)
    {
        var keys = _keys.Span;
        int last = keys.Length - 1;
        for (at = (int)key & last; keys[at] != 0; at = (at + 1) & last)
            if (keys[at] == key) return true;
        return false;
    }

    private void Put(ulong key, int start)
    {
        Find(key, out int at);
        _keys[at]   = key;
        _starts[at] = start;
    }

    /// <summary>Forgets the spans no copy of which can come. When those are few, takes twice the room; false when that is not to be had either.</summary>
    private bool MakeRoom()
    {
        int latest = (int)(LatestToCome >> StartShift), done = 0, places = _keys.Count;
        for (int i = 0; i < places; i++)
            if (_keys[i] != 0 && _starts[i] > latest) done++;

        // It looks at every place, which one in sixteen has to make worth it.
        bool canGrow = places < _most;
        if (done > (canGrow ? _count / 2 : _count / 16)) Forget(latest);
        else if (canGrow) Grow(latest);
        else return false;
        return true;
    }

    /// <summary>In place: from a free one on, round to it, each is taken out and put back where it is now found first.</summary>
    private void Forget(int latest)
    {
        int places = _keys.Count, free = _keys.Span.IndexOf(0ul);
        for (int i = 1; i < places; i++)
        {
            int   at  = (free + i) & (places - 1);
            ulong key = _keys[at];
            if (key == 0) continue;
            _keys[at] = 0;
            if (_starts[at] > latest) _count--;
            else Put(key, _starts[at]);
        }
    }

    private void Grow(int latest)
    {
        using var keys   = _keys;
        using var starts = _starts;
        (_keys, _starts) = (new Pooled<ulong>(), new Pooled<int>());
        int places = Math.Max(_first, 2 * keys.Count);
        _keys.Resize(places).Clear();
        _starts.Resize(places);
        _count = 0;
        for (int i = 0; i < keys.Count; i++)
        {
            if (keys[i] == 0 || starts[i] > latest) continue;
            Put(keys[i], starts[i]);
            _count++;
        }
    }

    public void Dispose()
    {
        _keys.Dispose();
        _starts.Dispose();
        _count = 0;
    }
}
