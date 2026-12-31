using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// THE PAGES OF THE FILES FOR A READER THAT KEEPS NO SPAN (<see cref="SpanFoldRun"/>): one after another from the newest
/// down, each read whole, and of each the spans the filter selects shown as they lie, from its end: the traces that began last
/// come first. Nothing is put in order, and all spans go through one record.
///
/// <para>The files are the caller's, held for as long as this lives.</para>
/// </summary>
internal sealed class PageFold : IDisposable
{
    /// <summary>In a trace of up to so many spans of a page each id is looked for among those before it.</summary>
    private const int FewSpans = 64;

    private readonly record struct Place(SpanSegment File, int Page, long Top);

    private readonly IReadOnlyList<SpanSegment> _files;
    private readonly SpanFoldRun      _run;
    private readonly SpanColumnFilter _filter;
    private readonly SpanStringPools? _pools;
    private readonly NarrowMaps?      _maps;
    private readonly SpanReadSession  _read  = SpanReadSession.Rent();
    private readonly PageRows         _rows  = new();
    private readonly SpanRecord       _span  = new();
    private readonly PooledBytes      _map   = new(0);
    private readonly HashSet<ulong>   _ids   = [];
    private readonly List<Place>      _pages = [];
    private readonly int              _asksAfter;
    private int  _next;
    private bool _knowsCutTraces;

    /// <param name="pools">The names the hot tier has, to be handed out again and not made anew.</param>
    /// <param name="asksAfter">
    /// Until so many spans are shown each may be a copy, for all this knows. Which traces the files have cut is read out of the
    /// outlines of all of them, and a reader of a few spans does better to know those again.
    /// </param>
    public PageFold(IReadOnlyList<SpanSegment> files, SpanFoldRun run, SpanStringPools? pools, int asksAfter = 4096)
    {
        _files     = files;
        _run       = run;
        _pools     = pools;
        _asksAfter = asksAfter;
        _filter    = new SpanColumnFilter(run.Evaluator.Predicate, run.Evaluator.Budget, pools);
        _maps      = run.AttributesRead is { } keys ? new NarrowMaps(keys) : null;

        foreach (var file in files)
        {
            if (!file.Facts.Starts.Overlaps(run.FromNano, run.ToNano)) continue;
            for (int page = 0; page < file.Pages.Length; page++)
            {
                ref readonly var entry = ref file.Pages[page];
                if (entry.Starts.Overlaps(run.FromNano, run.ToNano) && _filter.May(in entry)) _pages.Add(new Place(file, page, entry.Starts.To));
            }
        }
        _pages.Sort(static (a, b) => b.Top.CompareTo(a.Top));   // a reader that is stopped has seen the newest
    }

    /// <summary>The file of the page read last: whose the fault is when it could not be.</summary>
    public SpanSegment? Reading { get; private set; }

    public bool HasNext => _next < _pages.Count;

    /// <summary>Reads a page and shows what is selected of it. When that throws, the page is behind the reader all the same.</summary>
    public void ReadNext()
    {
        var (file, number, top) = _pages[_next++];
        Reading = file;
        _run.Copies.LatestToCome = top;
        ref readonly var entry = ref file.Pages[number];
        if (!_rows.MayHave(_filter, file, number, _read)) return;

        _run.PageRead?.Invoke(number);
        var page = file.OpenPage(number, _read);
        var rows = _rows.All(page.RowCount);
        PageRows.KeepAsked(page, in entry, _run, _pools, rows);
        if (RowBits.IsEmpty(rows)) return;
        _filter.Narrow(page, rows);
        if (RowBits.IsEmpty(rows)) return;

        bool any = _run.Shown < _asksAfter;
        if (!any) LookForCutTraces();
        _maps?.Start(page, RowBits.Count(rows));
        var traces = page.TraceIds;
        var first  = page.FirstRows;
        var ids    = page.Ids;
        for (int t = traces.Length - 1; t >= 0; t--)
        {
            bool? mayBeCopy = any ? true : null;
            for (int row = first[t + 1] - 1; row >= first[t]; row--)
            {
                if ((rows[row >> 6] >> (row & 63) & 1) == 0) continue;
                mayBeCopy ??= _run.Elsewhere.MayHave(traces[t]) || HasOneTwice(ids[first[t]..first[t + 1]]);
                page.Redraft(_span, row, t, _map, _pools, _maps);
                _run.Show(_span, mayBeCopy.Value);
                if (_run.Done) return;
            }
        }
    }

    /// <summary>
    /// Notes the traces the files have in more than one place. Of such a trace the file that was written last with a part of it
    /// has the outline, and so has the one file that has it on two pages (<see cref="OutlinePage"/>). A flush that could not
    /// look for older parts, three times over, left none: a span sent twice about that moment may be shown as two.
    /// </summary>
    private void LookForCutTraces()
    {
        if (_knowsCutTraces) return;
        _knowsCutTraces = true;
        try
        {
            foreach (var file in _files)
                for (int block = 0; block < file.Outlines.Length; block++)
                {
                    // Two copies in the window are of a trace whose spans reach into it.
                    if (!file.Outlines[block].Starts.Overlaps(_run.FromNano, _run.ToNano)) continue;
                    if (_run.Stop.IsCancellationRequested)
                    {
                        _run.Elsewhere.AddAll();   // for the page at hand, which is the last
                        return;
                    }
                    foreach (var id in file.OpenOutlines(block, _read).TraceIds) _run.Elsewhere.Add(id);
                }
        }
        catch (Exception fault) when (SpanSegment.IsReadFault(fault))
        {
            // No span is lost by it. That the outlines are is for the reads to say that show them.
            _run.Elsewhere.AddAll();
        }
    }

    private bool HasOneTwice(ReadOnlySpan<ulong> ids)
    {
        if (ids.Length <= FewSpans)
        {
            for (int i = 1; i < ids.Length; i++)
                if (ids[i] != 0 && ids[..i].Contains(ids[i])) return true;
            return false;
        }

        _ids.Clear();
        foreach (ulong id in ids)
            if (id != 0 && !_ids.Add(id)) return true;
        return false;
    }

    public void Dispose()
    {
        _filter.Dispose();
        _maps?.Dispose();
        _rows.Dispose();
        _map.Dispose();
        SpanReadSession.Return(_read);
    }
}
