using System.Runtime.InteropServices;
using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// The order spans lie in a file: a trace's together, the traces by their first span's start, and
/// within a trace by start, the longer first where two start at once, so that a span comes before
/// those it caused. Those that are equal in all that are in the order of their ids, however they
/// came: which of two roots is the first is the same in every file. Copies keep the order they came in.
///
/// <para>LONG TRACES COME LAST, those with more than a day between two of their spans: a sender's clock
/// was wrong for some of them, or it calls all it ever does one trace. A page is looked into for every
/// time between its first span and its last, so with one such trace on it it would be for all; they have
/// pages of their own (<see cref="FirstLong"/>).</para>
/// </summary>
internal sealed class SpanOrder : IDisposable
{
    private const ulong Day = 24UL * 3600 * 1_000_000_000;

    private readonly Dictionary<TraceId, int> _traceOf = [];
    private readonly Pooled<int>  _trace = new(), _count = new(), _place = new(), _rows = new(), _begin = new();
    private readonly Pooled<(bool IsLong, long Start, int Trace)> _byStart = new();
    private readonly Pooled<long> _last = new();

    /// <summary>How many traces the spans are of.</summary>
    public int TraceCount => _byStart.Count;

    /// <summary>The first of the long traces; the count of all when there are none.</summary>
    public int FirstLong { get; private set; }

    /// <summary>The spans sorted last, in the order they lie.</summary>
    public ReadOnlySpan<int> Rows => _rows.Span;

    /// <summary>Which of the spans sorted last are the <paramref name="trace"/>-th trace's, in the order they lie.</summary>
    public ReadOnlySpan<int> RowsOf(int trace) => _rows.Span[_begin[trace].._begin[trace + 1]];

    public void Sort(IReadOnlyList<SpanRecord> spans)
    {
        _traceOf.Clear();
        _byStart.Clear();
        _count.Clear();
        _last.Clear();
        var trace = _trace.Resize(spans.Count);
        for (int i = 0; i < trace.Length; i++)
        {
            var span = spans[i];
            ref int known = ref CollectionsMarshal.GetValueRefOrAddDefault(_traceOf, span.TraceId, out bool seen);
            if (!seen)
            {
                known = _byStart.Count;
                _byStart.Add((false, span.StartTimeUnixNano, known));
                _count.Add(0);
                _last.Add(span.StartTimeUnixNano);
            }
            trace[i] = known;
            _count[known]++;
            ref var first = ref _byStart[known];
            if (span.StartTimeUnixNano < first.Start) first.Start = span.StartTimeUnixNano;
            if (span.StartTimeUnixNano > _last[known]) _last[known] = span.StartTimeUnixNano;
        }
        FirstLong = _byStart.Count;
        foreach (ref var one in _byStart.Span)
        {
            one.IsLong = unchecked((ulong)_last[one.Trace] - (ulong)one.Start) > Day;
            if (one.IsLong) FirstLong--;
        }
        _byStart.Span.Sort(static (a, b) =>
            a.IsLong != b.IsLong ? a.IsLong.CompareTo(b.IsLong) : a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Trace.CompareTo(b.Trace));

        // Where each trace's rows begin, first by its place in the order and then, to fill them in,
        // by the number it was given above.
        int traces = _byStart.Count, at = 0;
        var begin  = _begin.Resize(traces + 1);
        var place  = _place.Resize(traces);
        for (int t = 0; t < traces; t++)
        {
            int number = _byStart[t].Trace;
            begin[t] = place[number] = at;
            at += _count[number];
        }
        begin[traces] = at;

        var rows = _rows.Resize(spans.Count);
        for (int i = 0; i < trace.Length; i++) rows[place[trace[i]]++] = i;
        for (int t = 0; t < traces; t++) SortWithin(rows[begin[t]..begin[t + 1]], spans);
    }

    private static void SortWithin(Span<int> rows, IReadOnlyList<SpanRecord> spans)
    {
        if (rows.Length > 32)
        {
            rows.Sort((a, b) => Compare(spans[a], spans[b]) is int order and not 0 ? order : a.CompareTo(b));
            return;
        }
        for (int i = 1; i < rows.Length; i++)
        {
            int row = rows[i], to = i;
            for (; to > 0 && Compare(spans[rows[to - 1]], spans[row]) > 0; to--) rows[to] = rows[to - 1];
            rows[to] = row;
        }
    }

    private static int Compare(SpanRecord a, SpanRecord b) =>
        a.StartTimeUnixNano != b.StartTimeUnixNano ? a.StartTimeUnixNano.CompareTo(b.StartTimeUnixNano)
        : a.DurationNanos != b.DurationNanos       ? b.DurationNanos.CompareTo(a.DurationNanos)
                                                   : a.SpanId.RawValue.CompareTo(b.SpanId.RawValue);

    public void Dispose()
    {
        _trace.Dispose();
        _count.Dispose();
        _place.Dispose();
        _rows.Dispose();
        _begin.Dispose();
        _byStart.Dispose();
        _last.Dispose();
    }
}
