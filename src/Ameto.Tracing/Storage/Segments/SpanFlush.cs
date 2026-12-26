using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// The size a page is meant to have at most: so many rows, or so many bytes of attributes however few
/// its rows. It is looked at between two traces. A trace that takes a page to twice either, and would
/// fill one itself, is cut, so twice is what unpacking a page can cost.
/// </summary>
/// <param name="Rows">More rows a page make a smaller file (a page repeats its names, its keys and its distinct values once), and a dearer look at one trace.</param>
internal readonly record struct PageSize(int Rows, int AttributeBytes)
{
    public static readonly PageSize Standard = new(8192, 8 * 1024 * 1024);

    /// <summary>
    /// What fills a page of heavy spans, those with more than a row's share of a page's bytes.
    ///
    /// <para>What makes a span heavy is mostly one long text, so one column of the page has nearly all of its bytes: in a buffer
    /// that doubles until they fit, and as often again where they are packed. 3.5 MB and what the last trace adds lie in 4 MB.
    /// For 8 MB it took buffers of 16 MB, which a host of 256 MB does not have.</para>
    /// </summary>
    public int HeavyBytes => AttributeBytes / 16 * 7;

    /// <summary>With how many bytes of attributes a page is full that has so many of them in so many rows.</summary>
    public int FullAt(long rows, long bytes) => bytes >= rows * (AttributeBytes / Rows) ? HeavyBytes : AttributeBytes;
}

/// <summary>
/// Fills the pages of a segment with spans that come trace by trace, and hands each full page to the
/// writer.
///
/// <para>A page is cut between two traces, so that a trace is read from one page and its calls are
/// counted there. Only a trace that fills a page itself is cut.</para>
/// </summary>
internal sealed class SpanPageCutter : IDisposable
{
    private readonly SpanPageBuilder _page;
    private readonly PageSize _size;
    private readonly Action<SpanPageBuilder> _full;
    private int _target;

    /// <param name="full">Takes a page that is full, and empties it.</param>
    /// <param name="late">See <see cref="SpanPageBuilder(int, LateCalls)"/>.</param>
    public SpanPageCutter(int zstdQuality, PageSize size, Action<SpanPageBuilder> full, LateCalls? late = null)
    {
        _page   = new SpanPageBuilder(zstdQuality, late);
        _size   = size;
        _target = size.Rows;
        _full   = full;
    }

    /// <summary>The pages filled so far, the one being filled not among them.</summary>
    public int Pages { get; private set; }

    /// <summary>
    /// Says how many rows are to come, so that they are spread evenly over the pages they need: the
    /// last page would else be left with whatever is over.
    /// </summary>
    public void Expect(long rows)
    {
        long pages = Math.Max(1, (rows + _size.Rows / 2) / _size.Rows);
        _target = (int)Math.Max(1, (rows + pages - 1) / pages);
    }

    /// <summary>
    /// Adds a trace, its spans in the order they are to lie. When it takes more than one page,
    /// <paramref name="pageOf"/> gets the page each of its spans went to; else it is left empty.
    /// </summary>
    /// <param name="counted">Of spans that were in pages before, which of all the spans lay there with their parent.</param>
    public void Add(TraceId id, ReadOnlySpan<int> rows, IReadOnlyList<SpanRecord> spans, List<int> pageOf, List<bool>? counted = null)
    {
        pageOf.Clear();
        bool cut    = false;
        long before = _page.AttributeBytes;
        _page.BeginTrace(id);
        for (int i = 0; i < rows.Length; i++)
        {
            if (i > 0 && IsTwiceFull(_page.AttributeBytes - before))
            {
                if (!cut) for (int k = 0; k < i; k++) pageOf.Add(Pages);
                cut = true;
                _page.EndTrace();
                Close();
                before = 0;
                _page.BeginTrace(id);
            }
            _page.Add(spans[rows[i]], apart: counted?[rows[i]] == false);
            if (cut) pageOf.Add(Pages);
        }
        _page.EndTrace();
        if (_page.RowCount >= _target || _page.AttributeBytes >= _size.FullAt(_page.RowCount, _page.AttributeBytes)) Close();
    }

    /// <summary>
    /// Whether the trace that has brought so many bytes to the page is to go on in another one. The page may owe what it has to the
    /// traces before: one of light spans that is not full has more than twice what fills one of heavy spans, and a single long text
    /// makes it such a page.
    /// </summary>
    private bool IsTwiceFull(long brought) =>
        _page.RowCount >= 2 * _size.Rows ||
        (brought >= _size.HeavyBytes && _page.AttributeBytes >= 2L * _size.FullAt(_page.RowCount, _page.AttributeBytes));

    private void Close()
    {
        _full(_page);
        Pages++;
    }

    /// <summary>Hands over the page being filled, if it has a row: the last one, or because what comes next is not to lie with it.</summary>
    public void Finish()
    {
        if (_page.RowCount > 0) Close();
    }

    public void Dispose() => _page.Dispose();
}

/// <summary>
/// Writes the spans of one flush as a segment file, and in it what they mean for the traces that the
/// files before it had begun: the outline of each, the calls between its two parts, and a
/// correction of where it is counted (<see cref="TraceGrid"/>).
/// </summary>
internal static class SpanFlush
{
    /// <summary>So often the traces are looked for in the files before it is done without: what is in the way is mostly over in a moment, and what it costs is there to stay.</summary>
    private const int Tries = 3;

    /// <summary>Writes the file and opens it, held once, by the caller.</summary>
    /// <param name="path">The temporary name to write under.</param>
    /// <param name="before">The files of the store, the newest first, held by the caller.</param>
    /// <param name="written">What time it is, in nanoseconds since 1970 (<see cref="SegmentFacts.Written"/>).</param>
    /// <param name="unread">Told of a file the traces could not be looked for in; with no file, that they could not be looked for at all.</param>
    /// <param name="replaced">The names of files that had some of these spans, could not be listed, and are there still: this one stands for them (<see cref="SegmentFooter.Replaces"/>).</param>
    /// <param name="soon">How long to wait before the files are asked again.</param>
    /// <param name="returned">See <see cref="OlderParts.Returned"/>.</param>
    /// <param name="away">When there are files that are not open, whatever keeps them: when the last of them was named, in milliseconds since 1970. Should one be there again, this file is found to be written after it, and what it says of a trace to lack what that one has.</param>
    public static SpanSegment Write(string path, IReadOnlyList<SpanRecord> spans, IReadOnlyList<SpanSegment> before, SpanStringPools? pools,
                                     int zstdQuality, long written = 0, Action<SpanSegment?, Exception>? unread = null, PageSize? pageSize = null,
                                     IEnumerable<string>? replaced = null, TimeSpan soon = default, long returned = 0, long? away = null)
    {
        if (spans.Count == 0) throw new InvalidOperationException("A segment has at least one span.");
        using var order = new SpanOrder();
        order.Sort(spans);
        var (older, calls, lacking) = Join(spans, order, before, returned, pools, unread, soon);

        using var writer = new SpanSegmentWriter(path, zstdQuality) { Generation = Math.Max(0, written / 1_000_000), Written = written };
        foreach (var file in before) writer.Generation = Math.Max(writer.Generation, file.Facts.Generation + 1);
        if (away is { } named) writer.Generation = Math.Max(writer.Generation, named + 1);
        writer.Replaces.AddRange(replaced ?? []);
        using var cutter = new SpanPageCutter(zstdQuality, pageSize ?? PageSize.Standard, writer.Add);
        cutter.Expect(spans.Count);
        var pageOf = new List<int>();
        for (int t = 0; t < order.TraceCount; t++)
        {
            if (t == order.FirstLong) cutter.Finish();
            var rows = order.RowsOf(t);
            cutter.Add(spans[rows[0]].TraceId, rows, spans, pageOf);
            older.TryGetValue(t, out var part);
            if (part is null && pageOf.Count == 0) CountWhole(rows, spans, writer.Grid);
            else CountCut(rows, spans, pageOf, part, calls, mayLack: away is not null || lacking?.Contains(t) != false, writer);
        }
        cutter.Finish();
        calls.ForOlder(writer.Late.Add);
        return writer.Finish();
    }

    /// <summary>
    /// What the files have of the traces, by their place in <paramref name="order"/>, and the calls between that and the new spans. And
    /// the traces of which they may have more (<see cref="TraceJoin.Lacking"/>); null when that is not known of any.
    /// </summary>
    private static (Dictionary<int, TraceOutline> Older, CutCalls Calls, HashSet<int>? Lacking) Join(
        IReadOnlyList<SpanRecord> spans, SpanOrder order, IReadOnlyList<SpanSegment> before, long returned, SpanStringPools? pools, Action<SpanSegment?, Exception>? unread, TimeSpan soon)
    {
        if (before.Count == 0) return ([], new CutCalls(), []);
        for (int tries = 1; ; tries++)
        {
            bool last = tries == Tries, again = false;
            var  read = SpanReadSession.Rent();
            try
            {
                var ids   = new TraceId[order.TraceCount];
                var times = new TimeRange[ids.Length];
                for (int t = 0; t < ids.Length; t++)
                {
                    var rows = order.RowsOf(t);
                    ids[t]   = spans[rows[0]].TraceId;
                    times[t] = new();
                    times[t].Cover(spans[rows[0]].StartTimeUnixNano);
                    foreach (int row in rows) times[t].Cover(TraceJoin.EndOf(spans[row]));
                }
                var join  = new TraceJoin(ids, times, before, returned, read, pools, (file, fault) =>
                {
                    again |= fault is not InvalidDataException && !file.Withholds(read.Asked);      // else it is as it was the last time
                    unread?.Invoke(file, fault);
                });
                var calls = new CutCalls();
                join.Look(forCalls: true);
                foreach (int t in join.Traces())
                    foreach (int row in order.RowsOf(t)) calls.Add(spans[row]);
                join.Read(calls);
                if (!again || last)
                {
                    foreach (var (file, place) in join.Withheld) file.Withhold(place);
                    return (join.Older, calls, join.Lacking);
                }
            }
            catch (OutOfMemoryException fault) when (last)
            {
                // The spans have to get out of the memory above all. Their traces are then two to the volume and the list.
                unread?.Invoke(null, fault);
                return ([], new CutCalls(), null);
            }
            catch (OutOfMemoryException) { }
            finally { SpanReadSession.Return(read); }
            Thread.Sleep(soon);
        }
    }

    /// <summary>A trace that is all in one page: one more in the grid, where its row is.</summary>
    private static void CountWhole(ReadOnlySpan<int> rows, IReadOnlyList<SpanRecord> spans, TraceGrid grid)
    {
        long at = spans[rows[0]].StartTimeUnixNano;
        bool rooted = false, failed = false;
        foreach (int row in rows)
        {
            var span = spans[row];
            failed |= span.Status == SpanStatusCode.Error;
            if (rooted || !span.ParentSpanId.IsEmpty) continue;
            rooted = true;
            at     = span.StartTimeUnixNano;
        }
        grid.Count(at, failed);
    }

    /// <param name="older">What the files have of the trace.</param>
    /// <param name="mayLack">There may be more of it in some file that could not be looked into, or not everywhere.</param>
    private static void CountCut(ReadOnlySpan<int> rows, IReadOnlyList<SpanRecord> spans, List<int> pageOf, TraceOutline? older, CutCalls calls,
                                 bool mayLack, SpanSegmentWriter writer)
    {
        var whole = new TraceOutline { Generation = writer.Generation };
        if (mayLack || older?.Lacks == OutlineLacks.WhatWasAway) whole.Lacks = OutlineLacks.WhatWasAway;
        if (older is not null)
        {
            whole.Add(older);
            writer.Grid.Count(older.RowStart, older.Failed, sign: -1);
        }
        foreach (int row in rows) whole.Add(spans[row]);
        writer.Grid.Count(whole.RowStart, whole.Failed);
        writer.Add(whole);
        AddCalls(rows, spans, pageOf, calls, writer.Late);
    }

    /// <summary>
    /// Adds to <paramref name="late"/> the calls of the spans of a cut trace that no page counts: to
    /// parents in another of its pages, by <paramref name="pageOf"/>, and to those that an older file has.
    /// </summary>
    private static void AddCalls(ReadOnlySpan<int> rows, IReadOnlyList<SpanRecord> spans, List<int> pageOf, CutCalls older, LateCalls late)
    {
        // A span may be here twice, sent again by a sender who had no answer: each copy is a span like
        // any other, and its call is counted by its page when a copy of the caller is on that page.
        var trace    = spans[rows[0]].TraceId;
        var services = new Dictionary<ulong, string>(rows.Length);
        var onPage   = new HashSet<(int Page, ulong Id)>(rows.Length);
        for (int i = 0; i < rows.Length; i++)
        {
            ulong id = spans[rows[i]].SpanId.RawValue;
            services.TryAdd(id, spans[rows[i]].ServiceName);
            onPage.Add((PageOf(i), id));
        }

        for (int i = 0; i < rows.Length; i++)
        {
            var   span   = spans[rows[i]];
            ulong parent = span.ParentSpanId.RawValue;
            if (parent == 0 || onPage.Contains((PageOf(i), parent))) continue;
            string? caller = services.GetValueOrDefault(parent) ?? older.CallerOf(span);
            if (caller is null || string.Equals(caller, span.ServiceName, StringComparison.Ordinal)) continue;
            late.Add(LateCalls.KeyOf(trace, span.SpanId.RawValue), span.StartTimeUnixNano, span.DurationNanos, span.Status == SpanStatusCode.Error, caller, span.ServiceName);
        }

        int PageOf(int i) => pageOf.Count > 0 ? pageOf[i] : 0;
    }
}
