using System.Numerics;
using System.Runtime.InteropServices;
using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// The earliest spans of a trace, each once, in the order a trace is shown in: by start, the longer
/// first where two start at once, and by id where they last as long too. No more of them are held
/// than were asked for, however many the trace has.
/// </summary>
/// <param name="only">The one that is asked for by its id; empty, any of them.</param>
internal sealed class EarliestSpans(int most, SpanId only = default)
{
    private readonly record struct Place(long Start, long Duration, ulong Id);

    /// <summary>The last of them on top: the one that goes when an earlier one comes.</summary>
    private static readonly Comparer<Place> LastFirst = Comparer<Place>.Create(static (a, b) =>
        a.Start != b.Start ? b.Start.CompareTo(a.Start)
        : a.Duration != b.Duration ? a.Duration.CompareTo(b.Duration)
        : b.Id.CompareTo(a.Id));

    private readonly PriorityQueue<SpanRecord, Place> _spans = new(LastFirst);
    private readonly HashSet<ulong> _ids = [];

    /// <summary>Whether the trace has more spans than were asked for.</summary>
    public bool Cut { get; private set; }

    /// <summary>How much of what a span has besides its attributes it is to come with: all of it when it is the one asked for, and its brief in a whole trace.</summary>
    public SpanMorePart More => only.IsEmpty ? SpanMorePart.Brief : SpanMorePart.Whole;

    /// <summary>The one asked for by its id is here, and there is nothing left to look for.</summary>
    public bool IsFound => !only.IsEmpty && _spans.Count > 0;

    /// <summary>
    /// Whether a span is one of those kept so far; if so it is to be <see cref="Add"/>ed. A copy of one
    /// that is kept is not: a span is sent twice when the answer to the first time was lost. Spans
    /// without an id are never copies of each other.
    /// </summary>
    public bool Takes(SpanId id, long start, long duration)
    {
        if (!only.IsEmpty && !id.Equals(only)) return false;
        if (_ids.Contains(id.RawValue)) return false;
        if (_spans.Count < most) return true;
        Cut = true;
        return _spans.TryPeek(out _, out var last) && LastFirst.Compare(new Place(start, duration, id.RawValue), last) > 0;
    }

    public void Add(SpanRecord span)
    {
        if (!span.SpanId.IsEmpty) _ids.Add(span.SpanId.RawValue);
        var place = new Place(span.StartTimeUnixNano, span.DurationNanos, span.SpanId.RawValue);
        if (_spans.Count < most)
        {
            _spans.Enqueue(span, place);
            return;
        }
        var last = _spans.EnqueueDequeue(span, place);
        _ids.Remove(last.SpanId.RawValue);
    }

    /// <summary>The spans in their order; none are kept.</summary>
    public SpanRecord[] Take()
    {
        var spans = new SpanRecord[_spans.Count];
        for (int i = spans.Length - 1; i >= 0; i--) spans[i] = _spans.Dequeue();
        _ids.Clear();
        return spans;
    }
}

/// <summary>What the files have of the traces a read asks for by their ids: the directories say on which pages.</summary>
internal static class TracePages
{
    /// <summary>Offers <paramref name="into"/> every span the files have of the trace, or as many as it takes to find the one it is for.</summary>
    /// <param name="unread">Called for each part of a file that could not be read. The read goes on without it.</param>
    public static void ReadTrace(TraceId id, IReadOnlyList<SpanSegment> files, EarliestSpans into, SpanReadSession read, SpanStringPools? pools,
                                 Action<SpanSegment, Exception> unread, CancellationToken ct = default)
    {
        ReadOnlySpan<ulong> wanted = [(ulong)TraceDirectory.HashOf(id) << 32];
        var found = new List<(int Which, int Page)>();
        foreach (var file in files)
        {
            if (into.IsFound) return;
            ct.ThrowIfCancellationRequested();
            found.Clear();
            try { file.FindPages(wanted, read, found); }
            catch (Exception ex) when (SpanSegment.IsReadFault(ex)) { unread(file, ex); }
            foreach (var (_, page) in found)
            {
                ct.ThrowIfCancellationRequested();
                try { ReadPage(id, file.OpenPage(page, read), into, pools); }
                catch (Exception ex) when (SpanSegment.IsReadFault(ex)) { unread(file, ex); }
            }
        }
    }

    private static void ReadPage(TraceId id, SpanPage page, EarliestSpans into, SpanStringPools? pools)
    {
        int trace = page.FindTrace(id);
        if (trace < 0) return;                               // another trace of the same number
        var ids       = page.Ids;
        var starts    = page.Starts;
        var durations = page.Durations;
        for (int row = page.FirstRows[trace]; row < page.FirstRows[trace + 1]; row++)
            if (into.Takes(new SpanId(ids[row]), starts[row], durations[row])) into.Add(page.ReadSpan(row, trace, pools, more: into.More));
    }
}

/// <summary>
/// ONE READ OF MANY TRACES out of the files, page after page: of each, the spans the filter of the
/// read selects. The newest file first, and of a file the pages its directory names for the traces.
/// </summary>
internal sealed class TraceBatchPages : IDisposable
{
    private readonly IReadOnlyList<SpanSegment> _files;
    private readonly TraceBatchRun    _run;
    private readonly SpanColumnFilter _filter;
    private readonly SpanStringPools? _pools;
    private readonly Action<SpanSegment, Exception, TraceId[]?> _unread;
    private readonly SpanReadSession  _read = SpanReadSession.Rent();
    private readonly PageRows         _rows = new();
    private readonly ulong[]          _wanted;
    private readonly List<(int Which, int Page)> _found = [];
    private int _nextFile, _next;
    private SpanSegment? _file;

    /// <param name="files">The newest first, held by the caller.</param>
    /// <param name="unread">Called for what could not be read, with the traces it may have spans of; null, for all of them. The read goes on without it.</param>
    public TraceBatchPages(IReadOnlyList<SpanSegment> files, TraceBatchRun run, SpanStringPools? pools, Action<SpanSegment, Exception, TraceId[]?> unread)
    {
        _files  = files;
        _run    = run;
        _pools  = pools;
        _unread = unread;
        _filter = new SpanColumnFilter(run.Evaluator.Predicate, run.Evaluator.Budget, pools);
        _wanted = new ulong[run.Ids.Length];
        for (int i = 0; i < _wanted.Length; i++) _wanted[i] = (ulong)TraceDirectory.HashOf(run.Ids[i]) << 32 | (uint)i;
        _wanted.AsSpan().Sort();
    }

    /// <summary>Whether something is left to look into: a page, or a file that may name one.</summary>
    public bool HasNext()
    {
        if (_next < _found.Count) return true;
        while (_nextFile < _files.Count && !_files[_nextFile].Facts.Starts.Overlaps(_run.FromNano, _run.ToNano)) _nextFile++;
        return _nextFile < _files.Count;
    }

    /// <summary>
    /// One step more: a page, what is selected of it in <see cref="TraceBatchRun.Taken"/>, or the directory of the next file. A store has files of weeks, and
    /// whoever waits is to be asked before each of them whether they still do. False when nothing is left, or no more may be read.
    /// </summary>
    public bool ReadNext()
    {
        if (!HasNext()) return false;
        if (_next == _found.Count)
        {
            FindPages(_file = _files[_nextFile++]);
            return true;
        }
        if (!_run.MayReadMore()) return false;

        // The traces a page was found for are together; most often they are many of the page's.
        int from = _next, number = _found[from].Page;
        while (_next < _found.Count && _found[_next].Page == number) _next++;
        var here = CollectionsMarshal.AsSpan(_found)[from.._next];
        try { Read(_file!, number, here); }
        catch (Exception ex) when (SpanSegment.IsReadFault(ex))
        {
            var ids = new TraceId[here.Length];
            for (int i = 0; i < ids.Length; i++) ids[i] = _run.Ids[here[i].Which];
            _unread(_file!, ex, ids);
        }
        return true;
    }

    private void FindPages(SpanSegment file)
    {
        _found.Clear();
        _next = 0;
        try { file.FindPages(_wanted, _read, _found); }
        catch (Exception ex) when (SpanSegment.IsReadFault(ex)) { _unread(file, ex, null); }      // what was found before that is right
        _found.Sort(static (a, b) => a.Page != b.Page ? a.Page.CompareTo(b.Page) : a.Which.CompareTo(b.Which));
    }

    private void Read(SpanSegment file, int number, ReadOnlySpan<(int Which, int Page)> here)
    {
        ref readonly var entry = ref file.Pages[number];
        if (!entry.Starts.Overlaps(_run.FromNano, _run.ToNano) || !_filter.May(in entry) || !_rows.MayHave(_filter, file, number, _read)) return;

        _run.PageRead?.Invoke(number);
        var page   = file.OpenPage(number, _read);
        var traces = page.TraceIds;
        var rows   = _rows.None(page.RowCount);
        if (here.Length > 8)
        {
            for (int t = 0; t < traces.Length; t++)
                if (_run.Wants(traces[t])) Mark(t, rows);
        }
        else
        {
            foreach (var (which, _) in here)
                if (page.FindTrace(_run.Ids[which]) is >= 0 and int t) Mark(t, rows);
        }

        // Counted as they are gone through, whichever of them the filter selects: what bounds the read.
        _run.CountRows(RowBits.Count(rows));
        PageRows.KeepAsked(page, in entry, _run, _pools, rows);
        _run.Examined += RowBits.Count(rows);
        _filter.Narrow(page, rows);

        var first   = page.FirstRows;
        var ids     = page.Ids;
        var parents = page.ParentIds;
        var starts  = page.Starts;
        int trace   = 0;
        for (int w = 0; w < rows.Length; w++)
            for (ulong left = rows[w]; left != 0; left &= left - 1)
            {
                int row = (w << 6) + BitOperations.TrailingZeroCount(left);
                while (first[trace + 1] <= row) trace++;
                if (_run.Judge(traces[trace], new SpanId(ids[row]), starts[row]) != SpanScanRun.Verdict.Keep)
                {
                    if (_run.Exhausted) return;
                    continue;
                }
                _run.Add(page.ReadSpan(row, trace, _pools, _run.WantsAttributes(traces[trace], new SpanId(parents[row]), starts[row])));
            }

        void Mark(int trace, Span<ulong> rows)
        {
            for (int row = page.FirstRows[trace]; row < page.FirstRows[trace + 1]; row++) rows[row >> 6] |= 1UL << (row & 63);
        }
    }

    public void Dispose()
    {
        _filter.Dispose();
        _rows.Dispose();
        SpanReadSession.Return(_read);
    }
}
