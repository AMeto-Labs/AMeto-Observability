using System.Numerics;
using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// THE PAGES OF THE FILES AS ITEMS OF A SCAN (<see cref="SpanScanRun"/>): each has a height, the
/// latest start a span of it has, and the one that reaches highest is read next. The scan goes from
/// the newest span down, and where its limit is met everything below is left alone; a page that has
/// no span the filter selects, by the table of its file or by its index, is passed by unread.
///
/// <para>A page is read whole: of the rows the filter is asked about those it selects are found by
/// columns, and offered to the scan the newest first. Only what the scan keeps is made a span.</para>
///
/// <para>The files are the caller's, held for as long as this lives.</para>
/// </summary>
internal sealed class PageScan : IDisposable
{
    private static readonly Comparer<long> HighestFirst = Comparer<long>.Create(static (a, b) => b.CompareTo(a));

    private readonly IReadOnlyList<SpanSegment> _files;
    private readonly SpanScanRun      _run;
    private readonly SpanColumnFilter _filter;
    private readonly SpanStringPools? _pools;
    private readonly NarrowMaps?      _maps;
    private readonly SpanReadSession  _read  = SpanReadSession.Rent();
    private readonly PageRows         _rows  = new();
    private readonly PriorityQueue<(SpanSegment File, int Page), long> _pages = new(HighestFirst);
    private int _nextFile;

    /// <param name="files">By the start of their last span, the latest first.</param>
    /// <param name="pools">The names the hot tier has, to be handed out again and not made anew.</param>
    public PageScan(IReadOnlyList<SpanSegment> files, SpanScanRun run, SpanStringPools? pools)
    {
        _files  = files;
        _run    = run;
        _pools  = pools;
        _filter = new SpanColumnFilter(run.Evaluator.Predicate, run.Evaluator.Budget, pools);
        _maps   = run.AttributesRead is { } keys ? new NarrowMaps(keys) : null;
    }

    /// <summary>The file of the page read last: whose the fault is when it could not be.</summary>
    public SpanSegment? Reading { get; private set; }

    /// <summary>The latest start any page not read yet can give, within the window. False when none is left.</summary>
    public bool TryPeek(out long top)
    {
        while (true)
        {
            bool have = _pages.TryPeek(out _, out top);
            while (_nextFile < _files.Count && !_files[_nextFile].Facts.Starts.Overlaps(_run.FromNano, _run.ToNano)) _nextFile++;
            if (_nextFile == _files.Count) return have;

            // A file is looked into when the scan gets down to where it begins.
            var file = _files[_nextFile];
            if (have && file.Facts.Starts.To < top) return true;
            _nextFile++;
            for (int page = 0; page < file.Pages.Length; page++)
            {
                ref readonly var entry = ref file.Pages[page];
                if (entry.Starts.Overlaps(_run.FromNano, _run.ToNano) && _filter.May(in entry))
                    _pages.Enqueue((file, page), Math.Min(entry.Starts.To, _run.ToNano));
            }
        }
    }

    /// <summary>Reads the page <see cref="TryPeek"/> found. When that throws, the page is behind the scan all the same.</summary>
    public void ReadNext()
    {
        var (file, number) = _pages.Dequeue();
        Reading = file;
        ref readonly var entry = ref file.Pages[number];
        if (!_rows.MayHave(_filter, file, number, _read)) return;

        _run.PageRead?.Invoke(number);
        var page = file.OpenPage(number, _read);
        var rows = _rows.All(page.RowCount);
        PageRows.KeepAsked(page, in entry, _run, _pools, rows);
        int asked = RowBits.Count(rows);
        if (asked == 0) return;
        _run.Examined += asked;
        _filter.Narrow(page, rows);
        int selected = RowBits.Count(rows);
        _run.Selected += selected;

        _maps?.Start(page, selected);
        var ids    = page.Ids;
        var traces = page.TraceIds;
        foreach (int row in _rows.NewestFirst(page.Starts, rows))
        {
            int  trace   = PageRows.TraceOf(page, row);
            long start   = page.Starts[row];
            var  verdict = _run.Judge(traces[trace], new SpanId(ids[row]), start);
            if (verdict == SpanScanRun.Verdict.TurnedAway) return;      // and so would be all the older ones
            if (verdict == SpanScanRun.Verdict.Copy) continue;
            _run.Add(page.ReadSpan(row, trace, _pools, _run.WantsAttributes(traces[trace], new SpanId(page.ParentIds[row]), start), _maps));
        }
    }

    public void Dispose()
    {
        _filter.Dispose();
        _maps?.Dispose();
        _rows.Dispose();
        SpanReadSession.Return(_read);
    }
}

/// <summary>Which rows of a page a read is about: the sets it keeps them in, and what is the same for every read.</summary>
internal sealed class PageRows : IDisposable
{
    private readonly Pooled<ulong> _set  = new();
    private readonly Pooled<long>  _keys = new();
    private readonly Pooled<int>   _rows = new();

    /// <summary>All rows of a page. One set, for one page after another.</summary>
    public Span<ulong> All(int rows)
    {
        var set = _set.Resize(RowBits.Words(rows));
        RowBits.SetAll(set, rows);
        return set;
    }

    /// <summary>No row of a page, to add some to.</summary>
    public Span<ulong> None(int rows)
    {
        var set = _set.Resize(RowBits.Words(rows));
        set.Clear();
        return set;
    }

    /// <summary>Whether the page may have a row the filter selects, its index asked. An index that is damaged says nothing: the page is read.</summary>
    public bool MayHave(SpanColumnFilter filter, SpanSegment file, int page, SpanReadSession read)
    {
        if (!filter.AsksIndex) return true;
        try { return filter.May(in file.Pages[page], file.OpenIndex(page, read)); }
        catch (InvalidDataException) { return true; }
    }

    /// <summary>
    /// Takes out of <paramref name="rows"/> what the filter of <paramref name="run"/> is not asked about:
    /// spans outside its window, of a service it cannot select, or past its hints. The rest is what
    /// its budget counts.
    /// </summary>
    public static void KeepAsked(SpanPage page, in PageEntry entry, SpanScanRun run, SpanStringPools? pools, Span<ulong> rows)
    {
        if (!entry.Starts.IsInside(run.FromNano, run.ToNano)) RowBits.Keep(page.Starts, new Interval(run.FromNano, run.ToNano), rows);

        var hints = run.Hints;
        if (hints.RootOnly) RowBits.Keep(page.Parents, new Interval(0, 0), rows);
        if (hints.Status is { } status) RowBits.Keep(page.Statuses, new Interval((int)status, (int)status), rows);
        if (hints.HttpStatusCode is { } http) RowBits.Keep(page.HttpStatuses, new Interval(http, http), rows);
        if (hints.MinDurationNanos is { } min) RowBits.Keep(page.Durations, Interval.Of(TraceQL.TraceQLOp.Gte, min), rows);
        if (hints.MaxDurationNanos is { } max) RowBits.Keep(page.Durations, Interval.Of(TraceQL.TraceQLOp.Lte, max), rows);

        if (run.Services.IsAny) return;
        var  slots    = page.SlotsOf(SpanPage.ServiceText);
        int  services = page.TextSlots(SpanPage.ServiceText);
        Span<bool> admitted = services <= 256 ? stackalloc bool[services] : new bool[services];
        bool every = true;
        for (int i = 0; i < services; i++) every &= admitted[i] = run.Services.Admits(page.ServiceAt(i, pools));
        if (every) return;
        for (int w = 0; w < rows.Length; w++)
            for (ulong left = rows[w]; left != 0; left &= left - 1)
                if (!admitted[slots[(w << 6) + BitOperations.TrailingZeroCount(left)]]) rows[w] &= ~(left & (0 - left));
    }

    /// <summary>The rows of a set, those that started last first. Good until the next ones are asked for.</summary>
    public ReadOnlySpan<int> NewestFirst(ReadOnlySpan<long> starts, ReadOnlySpan<ulong> set)
    {
        int count = RowBits.Count(set), at = 0;
        var keys  = _keys.Resize(count);
        var rows  = _rows.Resize(count);
        for (int w = 0; w < set.Length; w++)
            for (ulong left = set[w]; left != 0; left &= left - 1)
            {
                int row    = (w << 6) + BitOperations.TrailingZeroCount(left);
                keys[at]   = ~starts[row];                                  // the latest is the least, and no start overflows
                rows[at++] = row;
            }
        keys.Sort(rows);
        return rows;
    }

    /// <summary>Which trace of the page a row is of.</summary>
    public static int TraceOf(SpanPage page, int row)
    {
        int at = page.FirstRows.BinarySearch(row);
        return at >= 0 ? at : ~at - 1;
    }

    public void Dispose()
    {
        _set.Dispose();
        _keys.Dispose();
        _rows.Dispose();
    }
}
