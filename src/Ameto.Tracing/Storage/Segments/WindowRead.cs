using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// WHAT THE FILES SAY OF A WINDOW, with hardly a span read for it: the figures of its services and
/// of the calls between them, and how many traces there were at what time.
///
/// <para>Exact at both ends. A file that lies in the window says its figures at once, and of one the
/// window cuts the pages do; only a page that is itself cut is opened, and its spans counted.</para>
/// </summary>
internal static class WindowRead
{
    private const int WholeFile = -1, LateCallsOfFile = -2;

    /// <summary>The cells of a month: a volume of more makes room as it goes.</summary>
    private const int MostExpected = 31 * 8640;

    /// <summary>Adds to <paramref name="figures"/> the spans that started from <paramref name="from"/> to <paramref name="to"/>, both inclusive.</summary>
    /// <param name="files">In any order, held by the caller.</param>
    /// <param name="withCalls">All calls too that did. Without it those between spans of one page are there, and they alone.</param>
    /// <param name="unread">Told of what could not be read, which is then not counted. The read goes on.</param>
    public static void AddFigures(IReadOnlyList<SpanSegment> files, long from, long to, bool withCalls, SpanFigures figures, SpanReadSession read,
                                  Action<SpanSegment, Exception> unread, CancellationToken ct = default)
    {
        using var late = new LateCalls();
        foreach (var file in files)
        {
            // The calls on its list may have been made long before its own spans, or after them.
            if (!file.Facts.Reach.Overlaps(from, to)) continue;
            ct.ThrowIfCancellationRequested();
            if (file.Facts.Starts.IsInside(from, to)) Count(file, WholeFile);
            else
                for (int page = 0; page < file.Pages.Length; page++)
                    if (file.Pages[page].Starts.Overlaps(from, to)) Count(file, page);
            if (withCalls) Count(file, LateCallsOfFile);
        }

        // Each of these is read to its end before the first figure of it is added: it counts whole or not at all.
        void Count(SpanSegment file, int what)
        {
            try
            {
                if (what == WholeFile)
                {
                    if (file.TryOpen(SegmentPart.Figures, read, out var all)) figures.Add(all);
                }
                else if (what == LateCallsOfFile)
                {
                    if (!file.TryOpen(SegmentPart.LateCalls, read, out var calls)) return;
                    late.Clear();
                    late.Add(calls);
                    late.CountInto(figures, from, to);
                }
                else if (file.Pages[what].Starts.IsInside(from, to)) file.AddPageFigures(what, figures, read);
                else figures.AddPage(file.OpenPage(what, read), from, to);
            }
            catch (Exception ex) when (SpanSegment.IsReadFault(ex))
            {
                unread(file, ex);
            }
        }
    }

    /// <summary>Adds to <paramref name="grid"/> what every file says of the cells of the window.</summary>
    public static void AddTraces(IReadOnlyList<SpanSegment> files, long from, long to, TraceGrid grid, SpanReadSession read,
                                 Action<SpanSegment, Exception> unread, CancellationToken ct = default)
    {
        long first = TraceGrid.CellOf(from), last = TraceGrid.CellOf(to), most = 0;
        foreach (var file in files)
        {
            var reach = file.Facts.Reach;
            // A trace counts in one cell of a file, and may be taken back from another.
            if (reach.Overlaps(from, to)) most += Math.Min(2L * file.Facts.Spans, Math.Min(last, TraceGrid.CellOf(reach.To)) - Math.Max(first, TraceGrid.CellOf(reach.From)) + 1);
        }
        grid.Expect((int)Math.Min(most, Math.Min(last - first + 1, MostExpected)));

        foreach (var file in files)
        {
            if (!file.Facts.Reach.Overlaps(from, to)) continue;
            ct.ThrowIfCancellationRequested();
            try
            {
                if (file.TryOpen(SegmentPart.Grid, read, out var cells)) grid.Add(cells, first, last);
            }
            catch (Exception ex) when (SpanSegment.IsReadFault(ex))
            {
                unread(file, ex);
            }
        }
    }
}

/// <summary>The traces of a window spread over the columns of a chart.</summary>
internal sealed class VolumeColumns
{
    private readonly long     _from, _to;
    private readonly double[] _traces, _failed;
    private long _allTraces, _allFailed;

    /// <param name="to">Inclusive.</param>
    public VolumeColumns(long from, long to, int columns)
    {
        _from   = from;
        _to     = to;
        _traces = new double[Math.Max(1, columns)];
        _failed = new double[_traces.Length];
    }

    /// <summary>Adds traces whose rows are at <paramref name="at"/>, when that is in the window.</summary>
    public void Add(long at, long traces, long failed)
    {
        if (at < _from || at > _to) return;
        // In 128 bits: a quarter of a year in nanoseconds times two thousand columns is past 64.
        int column = (int)Int128.Min(((Int128)at - _from) * _traces.Length / Int128.Max(1, (Int128)_to - _from), _traces.Length - 1);
        _traces[column] += traces;
        _failed[column] += failed;
        _allTraces      += traces;
        _allFailed      += failed;
    }

    /// <summary>
    /// Adds the cells of a grid, each at its middle: a cell the window cuts is in it when its middle
    /// is. To be the sum of all there is to say: what is still below nothing then is the correction of
    /// a trace whose file went with its term, and is dropped.
    /// </summary>
    public void Add(TraceGrid grid)
    {
        foreach (var (cell, (traces, failed)) in grid)
            if (traces > 0) Add(TraceGrid.MiddleOf(cell), traces, Math.Clamp(failed, 0, traces));
    }

    public TraceVolume ToVolume() => new()
    {
        TotalTraces    = (int)Math.Min(_allTraces, int.MaxValue),
        ErrorTraces    = (int)Math.Min(_allFailed, int.MaxValue),
        TotalSparkline = _traces,
        ErrorSparkline = _failed,
    };
}
