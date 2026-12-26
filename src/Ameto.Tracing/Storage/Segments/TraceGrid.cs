using System.Runtime.InteropServices;
using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// How many traces there were, and how many of them failed, in every ten seconds: what the volume of
/// the trace list is drawn from. A trace counts once, where its row is: at its root's start, or at its
/// first span's while no root is known.
///
/// <para>THE NUMBERS HAVE A SIGN. A file that brings more of a trace another file has already
/// counted says so as a correction: one less where the trace was, one more where it is now, whether
/// it moved or only turned out to have failed. The files of a store then simply add up, and so do
/// two of them that are merged.</para>
/// </summary>
internal sealed class TraceGrid : IDisposable
{
    public const long CellNanos = 10_000_000_000L;

    private readonly Dictionary<long, (long Traces, long Failed)> _cells = [];
    private readonly Pooled<long> _keys = new(), _values = new();

    /// <summary>The cell a time is in: the ten seconds from <c>cell × <see cref="CellNanos"/></c> on.</summary>
    public static long CellOf(long unixNanos) => unixNanos / CellNanos - (unixNanos % CellNanos < 0 ? 1 : 0);

    /// <summary>The first and the last instant of a cell; the cells at the two ends of time are cut short by them.</summary>
    public static TimeRange TimesOf(long cell) => new()
    {
        From = (long)Int128.Max((Int128)cell * CellNanos, long.MinValue),
        To   = (long)Int128.Min((Int128)cell * CellNanos + (CellNanos - 1), long.MaxValue),
    };

    /// <summary>Where the traces of a cell are said to be when only their number is known.</summary>
    public static long MiddleOf(long cell) => TimesOf(cell).From + CellNanos / 2;

    /// <summary>Counts a trace whose row is at <paramref name="rowStart"/>. With <paramref name="sign"/> -1, takes it back.</summary>
    public void Count(long rowStart, bool failed, int sign = 1) => Add(CellOf(rowStart), sign, failed ? sign : 0);

    public void Add(long cell, long traces, long failed)
    {
        ref var at = ref CollectionsMarshal.GetValueRefOrAddDefault(_cells, cell, out _);
        at.Traces += traces;
        at.Failed += failed;
    }

    public void Add(TraceGrid other)
    {
        foreach (var (cell, (traces, failed)) in other._cells) Add(cell, traces, failed);
    }

    /// <summary>The cells in no order, those among them that came to nothing.</summary>
    public Dictionary<long, (long Traces, long Failed)>.Enumerator GetEnumerator() => _cells.GetEnumerator();

    // ── Storing it ───────────────────────────────────────────────────

    private const int Cells = 0, Traces = 1, Failed = 2;

    /// <summary>
    /// Appends the grid to <paramref name="output"/> as a table and returns its length: 0, and nothing
    /// written, when every cell of it came to nothing. The first and the last cell written widen
    /// <paramref name="reach"/>.
    /// </summary>
    public int WriteTo(PageAssembler table, PooledBytes output, ref TimeRange reach)
    {
        _keys.Clear();
        foreach (var (cell, (traces, failed)) in _cells)
            if (traces != 0 || failed != 0) _keys.Add(cell);
        if (_keys.Count == 0) return 0;
        var keys = _keys.Span;
        keys.Sort();
        reach.Cover(TimesOf(keys[0]));
        reach.Cover(TimesOf(keys[^1]));

        table.Begin();
        table.IntChunk(ChunkKind.TableColumn, Cells, keys, tryDelta: true);
        var values = _values.Resize(keys.Length);
        for (int i = 0; i < values.Length; i++) values[i] = _cells[keys[i]].Traces;
        table.IntChunk(ChunkKind.TableColumn, Traces, values, tryDelta: false);
        for (int i = 0; i < values.Length; i++) values[i] = _cells[keys[i]].Failed;
        table.IntChunk(ChunkKind.TableColumn, Failed, values, tryDelta: false);
        return table.Finish(1, 0, 0, output);
    }

    /// <summary>Adds the cells of a table <see cref="WriteTo"/> wrote, all of them or those from <paramref name="first"/> to <paramref name="last"/>.</summary>
    public void Add(SpanTable table, long first = long.MinValue, long last = long.MaxValue)
    {
        int count = table.Count(Cells);
        var cells = table.Ints(Cells, count, _keys);                 // from the earliest to the latest
        int from  = cells.BinarySearch(first), to = cells.BinarySearch(last);
        if (from < 0) from = ~from;
        to = to < 0 ? ~to : to + 1;

        var values = table.Ints(Traces, count, _values);
        for (int i = from; i < to; i++) Add(cells[i], values[i], 0);
        values = table.Ints(Failed, count, _values);
        for (int i = from; i < to; i++) Add(cells[i], 0, values[i]);
    }

    /// <summary>Makes room for so many cells at once: a grid that grows to them takes three times as much on its way.</summary>
    public void Expect(int cells) => _cells.EnsureCapacity(cells);

    public void Clear() => _cells.Clear();

    public void Dispose()
    {
        _keys.Dispose();
        _values.Dispose();
    }
}

/// <summary>A stretch of time, both ends in it, that grows to cover what it is shown.</summary>
internal struct TimeRange()
{
    public long From = long.MaxValue, To = long.MinValue;

    public readonly bool IsEmpty => From > To;

    public void Cover(long at)
    {
        if (at < From) From = at;
        if (at > To) To = at;
    }

    public void Cover(TimeRange other)
    {
        if (other.IsEmpty) return;
        Cover(other.From);
        Cover(other.To);
    }

    public readonly bool Overlaps(long from, long to) => From <= to && To >= from;

    public readonly bool IsInside(long from, long to) => !IsEmpty && From >= from && To <= to;

    /// <summary>Whether there is more between its two ends than <paramref name="nanos"/>, wherever they are.</summary>
    public readonly bool IsLongerThan(long nanos) => !IsEmpty && unchecked((ulong)To - (ulong)From) > (ulong)nanos;

    /// <summary>The range with so much more on either side, as far as there is time.</summary>
    public readonly TimeRange Around(long nanos) => new()
    {
        From = From >= long.MinValue + nanos ? From - nanos : long.MinValue,
        To   = To <= long.MaxValue - nanos ? To + nanos : long.MaxValue,
    };
}
