using System.Runtime.InteropServices;
using Ameto.Columnar;
using Ameto.Tracing.TraceQL;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>Which rows of the trace list are asked for: of traces whose row is from <paramref name="From"/> to <paramref name="To"/>, both inclusive.</summary>
/// <param name="Service">Some span of the trace is of it, its case ignored.</param>
/// <param name="Name">The root's name has it in it, its case ignored.</param>
/// <param name="Status">Of a trace with a failed span, that one's; of any other, its root's.</param>
/// <param name="Shortest">Of the root. A trace without one has no duration, and is in no bounds.</param>
/// <param name="Http">Of the root. A trace without one has none.</param>
internal readonly record struct TraceListAsk(
    long From, long To, string? Service, string? Name, SpanStatusCode? Status, long? Shortest, long? Longest, int Limit, HttpStatusRange? Http = null)
{
    private bool AsksDuration => Shortest is not null || Longest is not null;

    public bool Takes(TraceOutline trace) =>
        trace.RowStart >= From && trace.RowStart <= To
        && (Status is not { } status || trace.Status == status)
        && TakesDuration(trace.Rooted, trace.RootDuration)
        && (Http is not { } http || http.Holds(trace.RootHttpStatus))
        && (Service is null || trace.HasService(Service))
        && (Name is null || trace.RootName.Contains(Name, StringComparison.OrdinalIgnoreCase));

    public bool TakesDuration(bool rooted, long duration) =>
        !AsksDuration || (rooted && duration >= (Shortest ?? long.MinValue) && duration <= (Longest ?? long.MaxValue));

    /// <summary>False when no trace that has all its spans in the page, or all of one part, can be one of these, by what the page table says.</summary>
    public bool May(in PageEntry page) =>
        RowsOf(in page).Overlaps(From, To)
        && (Status != SpanStatusCode.Error || page.Errors > 0)
        && (!AsksDuration || page.RootDurations.Overlaps(Shortest ?? long.MinValue, Longest ?? long.MaxValue));

    /// <summary>Where the traces of a page have their rows. When it is of more than a day there may be two parts of one in it, and the table does not say where the row of each is.</summary>
    public static TimeRange RowsOf(in PageEntry page) => page.Starts.IsLongerThan(TraceJoin.WithinNanos) ? page.Starts : page.RowStarts;
}

/// <summary>
/// THE TRACE LIST: the newest rows of those asked for, found by walking down from the end of the
/// window. The walk ends where one row more is kept than was asked for and nothing left to read
/// reaches as high as that one.
///
/// <para>A trace has one row, made from one of three things. One with spans that no file has yet has
/// it from those and what the files have of it, put together beforehand (<see cref="UnflushedSpans"/>).
/// One that is cut, between files or between pages, has it from its outline, which the last file to
/// meet it keeps (<see cref="OutlinePage"/>): each of its pages has only a part of it, and is passed
/// over. Any other lies whole in one page, and its spans there make it.</para>
///
/// <para>WHICH OF THEM IT IS has to be known before a row is made of a page. The outline of a trace is
/// about the time of each of its spans, and a block of outlines says from when to when its are; so it
/// is in a block that meets the time of the part in hand, and those are read first.</para>
///
/// <para>OF SEVERAL OUTLINES that meet in time the newest is gone by (<see cref="TracePart"/>). It may begin after the window
/// that an older one has its row in. So before that row is made, or one of a page is passed over for it, all blocks are read that may
/// have a newer one, wherever they are (<see cref="IsNewest"/>). What the list says of a trace does not hang on its window then.</para>
///
/// <para>THERE MAY BE MANY OF THEM. Of a trace that is cut the walk remembers its id and its time, until it has
/// come down so far that no page still to come is about that (<see cref="Forget"/>). An
/// outline is made of the rows that go into the list.</para>
///
/// <para>PARTS OF A TRACE THAT KNOW NOTHING OF EACH OTHER came with more than a day between them
/// (<see cref="TraceJoin"/>), and are in time as far apart. What is said of a trace is said of the time it is of, and no
/// longer: a part that lies outside of it is not in it. Such a part has a row of its own, and those that
/// come to be on one page of the list are made one. Two of them may lie in one page of a file: what is there of a trace
/// is passed over row by row then, and those that no outline is of make a row (<see cref="KeepRest"/>).</para>
///
/// <para>HOW MANY ROWS THERE ARE (<see cref="Count"/>) is found by this same walk, all the way down, so that a number never says
/// other than the list does. It keeps no row, and mostly makes none: that a trace is there is known before its outline is.</para>
/// </summary>
internal sealed class TraceListRead : IDisposable
{
    /// <summary>What the walk comes to next: a page of a file, a block of its outlines, or a row of one that was read.</summary>
    private readonly record struct Item(int File, int Number, int Row, TraceId Id = default, TracePart Part = default);

    /// <summary>What <see cref="Item.Row"/> is of a page, and of a block that is to be read.</summary>
    private const int Page = -1, Block = -2;

    /// <summary>
    /// How far below the end of its window a read has come at least when it stops for want of time. Who
    /// goes on from where it stopped knows that height to the nanosecond, and may be able to ask by the
    /// millisecond only: the next read must not stop above where this one did.
    /// </summary>
    private const ulong LeastWay = 1_000_000;

    /// <summary>So many traces that are cut are remembered before it is looked which of them can be forgotten.</summary>
    private const int FewCut = 4096;

    private static readonly Comparer<(long At, bool IsBlock)> HighestFirst = Comparer<(long At, bool IsBlock)>.Create(static (a, b) =>
        a.At != b.At ? b.At.CompareTo(a.At) : b.IsBlock.CompareTo(a.IsBlock));

    private readonly TraceListAsk _ask;
    private readonly IReadOnlyList<SpanSegment> _files;
    private readonly IReadOnlyDictionary<TraceId, TraceOutline> _unflushed;
    private readonly SpanStringPools? _pools;
    private readonly Func<SpanSegment, Exception, bool> _isLost;

    private readonly PriorityQueue<Item, (long At, bool IsBlock)> _items = new(HighestFirst);
    private int  _nextFile;
    private long _at = long.MaxValue;                  // how far down the walk is

    /// <summary>The newest rows, the lowest of them on top. Between rows at one time the greater id counts as the newer.</summary>
    private readonly PriorityQueue<TraceOutline, (long At, ulong High, ulong Low)> _rows = new();

    /// <summary>What the rows go to when they are only counted; then there are none in <see cref="_rows"/>.</summary>
    private TraceTally? _tally;

    /// <summary>
    /// What the outlines read so far are of, by the trace and a number, mostly 0 alone; and whether one has no row, as a newer one meets it, or a span that is in no file. Those that a
    /// newer one is of all the time of are left out.
    /// </summary>
    private readonly Dictionary<(TraceId Id, int Number), (TracePart Part, bool IsOutdated)> _cut = [];
    private int  _mostCut = FewCut;
    private long _pageEnd = long.MinValue;             // when the last span started of the page in hand

    /// <summary>TEST SEAM. How many outlines it remembers.</summary>
    internal int CutForTest => _cut.Count;

    /// <summary>TEST SEAM. What can be forgotten is, after each block that was read.</summary>
    internal bool ForgetsAtOnceForTest { private get; init; }

    /// <summary>The blocks that were not read yet, by file and number, those too that are not of the window; and those of them that meet the page in hand.</summary>
    private readonly HashSet<(int File, int Number)> _unread = [];
    private readonly List<(int File, int Number)> _near = [];
    private (int File, int Number) _openBlock = (-1, -1);

    private readonly SpanReadSession _read     = SpanReadSession.Rent();
    private readonly PageRows        _pageRows = new();

    /// <summary>What some span of a trace has to be for the trace to be asked for, each on its own: a page without a span for one of them has none of those traces.</summary>
    private readonly List<SpanColumnFilter> _needed = [];

    private long _floor = long.MinValue;
    private bool _unreadable;
    private readonly UnreadableRegionLog.Captured _lost;

    /// <param name="files">By the start of their last span, the latest first; held by the caller.</param>
    /// <param name="unflushed">The traces that have spans in no file yet, each whole.</param>
    /// <param name="isLost">Told of what could not be read, and to say whether it never will be.</param>
    /// <param name="lost">The times of what was lost before.</param>
    public TraceListRead(in TraceListAsk ask, IReadOnlyList<SpanSegment> files, IReadOnlyDictionary<TraceId, TraceOutline> unflushed,
                         SpanStringPools? pools, Func<SpanSegment, Exception, bool> isLost, UnreadableRegionLog.Captured lost = default)
    {
        _ask        = ask with { Limit = Math.Max(1, ask.Limit) };
        _files      = files;
        _unflushed  = unflushed;
        _pools      = pools;
        _isLost     = isLost;
        _lost       = lost;
        _unreadable = lost.Overlaps(ask.From, ask.To);
        if (ask.Service is not null) _needed.Add(new SpanColumnFilter(new ServicePredicate(TraceQLOp.Eq, ask.Service)));
        if (ask.Http is { } http)
            _needed.Add(new SpanColumnFilter(new AndPredicate(
                new RootSpanPredicate(true),
                new AndPredicate(new HttpStatusCodePredicate(TraceQLOp.Gte, Code(http.From)), new HttpStatusCodePredicate(TraceQLOp.Lte, Code(http.To))))));

        // No status is outside of a short, so a bound that is asks for no more and no less at the end of it.
        static short Code(int bound) => (short)Math.Clamp(bound, short.MinValue, short.MaxValue);
    }

    /// <param name="soon">
    /// When it is cancelled the walk ends where it is, having come down from the top of the window by
    /// a millisecond at least. The rows above that height are all there are, and none below is given.
    /// </param>
    public TraceListPage Read(CancellationToken soon, CancellationToken ct) => ToPage(Walk(soon, ct));

    /// <summary>How many traces have a row, whatever the limit is that was asked for.</summary>
    /// <param name="soon">When it is cancelled the walk ends where it is, and what it has come by is counted.</param>
    public TraceCount Count(CancellationToken soon, CancellationToken ct)
    {
        using var tally = _tally = new TraceTally();
        bool stopped    = Walk(soon, ct) != long.MinValue;
        return new TraceCount(tally.Total(), stopped, AskAgain: _floor != long.MinValue, _unreadable);
    }

    /// <summary>
    /// Goes down the window for as long as there is something to read, or a row to be kept. Returns where it ended before that
    /// for want of time; else the lowest there is.
    /// </summary>
    private long Walk(CancellationToken soon, CancellationToken ct)
    {
        foreach (var trace in _unflushed.Values)
            if (_ask.Takes(trace)) Keep(trace);
        for (int f = 0; f < _files.Count; f++)
        {
            var file = _files[f];
            // Which of its traces go on in another file cannot be found out any more: some may be here twice.
            _unreadable |= file.IsDirectoryLost && file.Facts.Starts.Overlaps(_ask.From, _ask.To);
            for (int b = 0; b < file.Outlines.Length; b++)
            {
                _unread.Add((f, b));
                var about = file.Outlines[b].Starts;
                if (about.Overlaps(_ask.From, _ask.To)) _items.Enqueue(new Item(f, b, Block), (Math.Min(about.To, _ask.To), true));
            }
        }

        while (TryPeek(out _at))
        {
            if (IsFull && Lowest > _at) break;
            if (soon.IsCancellationRequested && (ulong)(_ask.To - _at) >= LeastWay) return _at;
            ct.ThrowIfCancellationRequested();
            var item = _items.Dequeue();
            if (item.Row == Block)
            {
                ReadBlock(item.File, item.Number);
                continue;
            }
            try
            {
                if (item.Row == Page) ReadPage(_files[item.File], item.Number);
                else if (IsNewest(item.Id, item.Part) && !IsCounted(item.Id)) Keep(OpenBlock(item.File, item.Number).Outline(item.Row, _pools));
            }
            catch (Exception ex) when (SpanSegment.IsReadFault(ex)) { Missed(_files[item.File], ex); }
        }
        return long.MinValue;
    }

    /// <summary>The height of the next item, those of a file added when the walk is down where it begins.</summary>
    private bool TryPeek(out long at)
    {
        while (true)
        {
            bool have = _items.TryPeek(out _, out var next);
            at = next.At;
            while (_nextFile < _files.Count && !_files[_nextFile].Facts.Starts.Overlaps(_ask.From, _ask.To)) _nextFile++;
            if (_nextFile == _files.Count) return have;
            if (have && _files[_nextFile].Facts.Starts.To < at) return true;
            var pages = _files[_nextFile].Pages;
            for (int p = 0; p < pages.Length; p++)
                if (_ask.May(in pages[p])) _items.Enqueue(new Item(_nextFile, p, Page), (Math.Min(TraceListAsk.RowsOf(in pages[p]).To, _ask.To), false));
            _nextFile++;
        }
    }

    /// <summary>
    /// What was not read has rows from where the walk is on, or a say in them. When it may be read another time, the
    /// list is whole above that alone, and a row that starts there may be half of its trace; when it never will,
    /// asking again below is no use, and the list says that some of it is lost.
    /// </summary>
    private void Missed(SpanSegment file, Exception fault)
    {
        if (_isLost(file, fault)) _unreadable = true;
        else _floor = Math.Max(_floor, _at == long.MaxValue ? _at : _at + 1);
    }

    // ── Rows ─────────────────────────────────────────────────────────

    /// <summary>One row more than was asked for is kept: that there is one says the list goes on.</summary>
    private bool IsFull => _rows.Count > _ask.Limit;

    private long Lowest => _rows.TryPeek(out _, out var lowest) ? lowest.At : long.MinValue;

    /// <summary>
    /// Counts a row that nothing is asked of but that it is there. Not when some time was lost: the trace may reach into it,
    /// and its outline says so.
    /// </summary>
    private bool IsCounted(TraceId id)
    {
        if (_tally is null || !_lost.IsEmpty) return false;
        _tally.Add(id);
        return true;
    }

    private void Keep(TraceOutline trace)
    {
        if (_tally is not null)
        {
            _tally.Add(trace.Id);
            _unreadable |= IsLost(trace);
        }
        else if (IsFull) _rows.EnqueueDequeue(trace, PlaceOf(trace));
        else _rows.Enqueue(trace, PlaceOf(trace));
    }

    private TraceListPage ToPage(long stoppedAt)
    {
        bool more = IsFull;
        if (more) _rows.Dequeue();
        var rows = new List<TraceOutline>(_rows.Count);
        while (_rows.TryDequeue(out var row, out _))
            if (stoppedAt == long.MinValue || row.RowStart > stoppedAt) rows.Add(row);
        rows.Reverse();

        long end = stoppedAt == long.MinValue && more ? rows[^1].RowStart : stoppedAt;
        _floor   = Math.Max(_floor, end);
        PutTogether(rows);

        var page = new TraceSummary[rows.Count];
        for (int i = 0; i < page.Length; i++)
        {
            page[i] = rows[i].ToSummary();
            _unreadable |= IsLost(rows[i]);
        }
        return new TraceListPage(page, _floor != long.MinValue, _floor, StopFloorNano: end, Unreadable: _unreadable);
    }

    /// <summary>
    /// Whether some of a trace may be lost. One that starts in the window goes on after it, and what is lost there is of its
    /// row.
    /// </summary>
    private bool IsLost(TraceOutline trace) => _lost.Overlaps(trace.FirstStart, trace.LastKnown);

    /// <summary>
    /// Of a trace that is cut, and no outline says so, each part makes a row: some file could not be read
    /// when its other part was written, or they are days apart. It is in a list once all the same.
    /// </summary>
    private static void PutTogether(List<TraceOutline> rows)
    {
        var first = new Dictionary<TraceId, TraceOutline>(rows.Count);
        int put   = rows.RemoveAll(row =>
        {
            if (first.TryAdd(row.Id, row)) return false;
            first[row.Id].Add(row);
            return true;
        });
        if (put > 0) rows.Sort(static (a, b) => PlaceOf(b).CompareTo(PlaceOf(a)));
    }

    private static (long At, ulong High, ulong Low) PlaceOf(TraceOutline trace) => (trace.RowStart, trace.Id.High, trace.Id.Low);

    // ── Traces that are cut ───────────────────────────────────────────────

    private OutlinePage OpenBlock(int file, int number)
    {
        if (_openBlock == (file, number)) return _read.Outlines;
        _openBlock = (-1, -1);
        var block  = _files[file].OpenOutlines(number, _read);
        _openBlock = (file, number);
        return block;
    }

    private void ReadBlock(int file, int number)
    {
        if (!_unread.Remove((file, number))) return;
        try
        {
            var block  = OpenBlock(file, number);
            var ids    = block.TraceIds;
            var made   = block.Generations;
            var spans  = block.SpanCounts;
            var first  = block.FirstStarts;
            var last   = block.LastStarts;
            var starts = block.RowStarts;
            var asked  = _ask.Service is null ? null : ServicesAsked(block);
            for (int i = 0; i < ids.Length; i++)
            {
                var part = new TracePart(made[i], spans[i], first[i], last[i]);
                if (Remember(ids[i], in part) && Takes(block, i, asked)) _items.Enqueue(new Item(file, number, i, ids[i], part), (starts[i], false));
            }
        }
        catch (Exception ex) when (SpanSegment.IsReadFault(ex)) { Missed(_files[file], ex); }
        if (_cut.Count > _mostCut || ForgetsAtOnceForTest) Forget();
    }

    /// <summary>Remembers what an outline is of. False when it has no row, by what was read before.</summary>
    private bool Remember(TraceId id, in TracePart part)
    {
        int count = 0;
        for (; _cut.TryGetValue((id, count), out var other); count++)
            if (other.Part.IsForAllOf(in part)) return false;

        bool isOutdated = _unflushed.TryGetValue(id, out var whole) && whole.Starts.Overlaps(part.First, part.Last);
        for (int i = count; --i >= 0;)
        {
            ref var other = ref CollectionsMarshal.GetValueRefOrNullRef(_cut, (id, i));
            if (part.IsForAllOf(in other.Part))
            {
                _cut.Remove((id, --count), out var last);             // the numbers go up to the last without a gap
                if (i < count) _cut[(id, i)] = last;
            }
            else if (!other.Part.Meets(part.First, part.Last)) continue;
            else if (part.IsNewerThan(in other.Part)) other.IsOutdated = true;
            else isOutdated = true;
        }
        _cut.Add((id, count), (part, isOutdated));
        return !isOutdated;
    }

    /// <summary>
    /// Forgets the traces that nothing still to come has to do with: they begin above where the walk is, and after the last span of every page it comes to yet. All outlines that meet
    /// one of theirs were read by then, as far as they are of the window; so those of a trace that goes on after the window stay. A trace goes with all its outlines, or none.
    /// </summary>
    private void Forget()
    {
        long end = Math.Max(_at, _pageEnd);
        foreach (var (item, _) in _items.UnorderedItems)
            if (item.Row == Page) end = Math.Max(end, _files[item.File].Pages[item.Number].Starts.To);        // a file whose pages are not among them ends below the walk
        foreach (var ((id, number), _) in _cut)
        {
            if (number != 0) continue;
            int  count = 0;
            bool goes  = true;
            for (; _cut.TryGetValue((id, count), out var known); count++) goes &= known.Part.First > end && known.Part.First <= _ask.To;
            while (goes && --count >= 0) _cut.Remove((id, count));
        }
        _mostCut = Math.Max(FewCut, 2 * _cut.Count);
    }

    /// <summary>
    /// Whether an outline has its row: no newer one meets it. The blocks that may have one are read first, of the files made since. The walk has come by those
    /// that reach up to where it is, as far as they are of the window; so mostly there is none to read.
    /// </summary>
    private bool IsNewest(TraceId id, in TracePart part)
    {
        if (IsOutdated(id, in part)) return false;
        if (part.First >= _at && part.Last <= _ask.To) return true;
        int unread = _unread.Count;
        for (int f = 0; f < _files.Count; f++)
        {
            var file = _files[f];
            if (file.Facts.Generation < part.Made || !file.Times.Overlaps(part.First, part.Last)) continue;
            for (int b = 0; b < file.Outlines.Length; b++)
                if (file.Outlines[b].Starts.Overlaps(part.First, part.Last)) ReadBlock(f, b);
        }
        return unread == _unread.Count || !IsOutdated(id, in part);
    }

    /// <summary>The same by what was read. An outline that is not remembered was left out for a newer one.</summary>
    private bool IsOutdated(TraceId id, in TracePart part)
    {
        for (int i = 0; _cut.TryGetValue((id, i), out var known); i++)
            if (known.Part == part) return known.IsOutdated;
        return true;
    }

    /// <summary><see cref="TraceListAsk.Takes"/> of a trace in a block, by its columns.</summary>
    private bool Takes(OutlinePage block, int trace, bool[]? services)
    {
        long at = block.RowStarts[trace];
        if (at < _ask.From || at > _ask.To || (IsFull && at < Lowest)) return false;
        if (_ask.Status is { } status && (block.Failed[trace] != 0 ? SpanStatusCode.Error : (SpanStatusCode)block.RootStatuses[trace]) != status) return false;
        if (!_ask.TakesDuration(block.Rooted[trace] != 0, block.RootDurations[trace])) return false;
        if (_ask.Http is { } http && !http.Holds((int)block.RootHttpStatuses[trace])) return false;
        if (services is not null)
        {
            bool has = false;
            foreach (int service in block.ServicesOf(trace)) has |= services[service];
            if (!has) return false;
        }
        return _ask.Name is null || block.RootName(trace, _pools).Contains(_ask.Name, StringComparison.OrdinalIgnoreCase);
    }

    private bool[] ServicesAsked(OutlinePage block)
    {
        var asked = new bool[block.ServiceCount];
        for (int i = 0; i < asked.Length; i++) asked[i] = block.ServiceAt(i, _pools).Equals(_ask.Service, StringComparison.OrdinalIgnoreCase);
        return asked;
    }

    /// <summary>Whether a trace that has spans in a page, from <paramref name="from"/> to <paramref name="to"/>, has its row from elsewhere, or some of these have, as far as any file says so.</summary>
    private bool IsCut(TraceId id, long from, long to)
    {
        bool isCut = false;
        if (_unflushed.TryGetValue(id, out var whole))
        {
            if (whole.FirstStart <= from && whole.LastStart >= to) return true;
            isCut = whole.Starts.Overlaps(from, to);
        }
        foreach (var (file, number) in _near)
            if (_files[file].Outlines[number].Starts.Overlaps(from, to)) ReadBlock(file, number);
        for (int i = 0; _cut.TryGetValue((id, i), out var known); i++)
        {
            if (known.IsOutdated || !known.Part.Meets(from, to)) continue;
            int unread = _unread.Count;
            isCut |= IsNewest(id, in known.Part);
            if (unread != _unread.Count) i = -1;             // others of the trace may have been read, and the numbers are others then
        }
        return isCut;
    }

    /// <summary>Whether one other row of a trace is of all the time from <paramref name="from"/> to <paramref name="to"/>, when <see cref="IsCut"/> was asked about that.</summary>
    private bool IsInAnotherRow(TraceId id, long from, long to)
    {
        if (_unflushed.TryGetValue(id, out var whole) && whole.FirstStart <= from && whole.LastStart >= to) return true;
        for (int i = 0; _cut.TryGetValue((id, i), out var known); i++)
            if (!known.IsOutdated && known.Part.IsOfAll(from, to)) return true;
        return false;
    }

    // ── Traces that lie in a page ───────────────────────────────────────────

    private void ReadPage(SpanSegment file, int number)
    {
        foreach (var some in _needed)
            if (!_pageRows.MayHave(some, file, number, _read)) return;

        var about = file.Pages[number].Starts;
        _pageEnd = about.To;
        _near.Clear();
        foreach (var (f, b) in _unread)
            if (_files[f].Outlines[b].Starts.Overlaps(about.From, about.To)) _near.Add((f, b));

        var page     = file.OpenPage(number, _read);
        var first    = page.FirstRows;
        var starts   = page.Starts;
        var parents  = page.Parents;
        var statuses = page.Statuses;
        var services = _ask.Service is null ? default : page.SlotsOf(SpanPage.ServiceText);
        var asked    = _ask.Service is null ? null : ServicesAsked(page);

        // The traces of a page are in the order of their first spans: the newest rows are among the last.
        for (int t = first.Length - 2; t >= 0; t--)
        {
            var  id   = page.TraceIds[t];
            long from = starts[first[t]], to = starts[first[t + 1] - 1];
            if (new TimeRange { From = from, To = to }.IsLongerThan(TraceJoin.WithinNanos))
            {
                KeepRest(page, t);
                continue;
            }

            int  root   = -1;
            bool failed = false, ofService = asked is null;
            for (int row = first[t]; row < first[t + 1]; row++)
            {
                if (root < 0 && parents[row] == 0) root = row;               // the earliest: they lie by their starts
                failed    |= statuses[row] == (int)SpanStatusCode.Error;
                ofService |= asked is not null && asked[services[row]];
            }
            long at = starts[root < 0 ? first[t] : root];
            if (!ofService || at < _ask.From || at > _ask.To || (IsFull && at < Lowest)) continue;
            if (_ask.Status is { } status && (failed ? SpanStatusCode.Error : root < 0 ? default : (SpanStatusCode)statuses[root]) != status) continue;
            if (!_ask.TakesDuration(root >= 0, root < 0 ? 0 : page.Durations[root])) continue;
            if (_ask.Http is { } http && (root < 0 || !http.Holds((int)page.HttpStatuses[root]))) continue;
            if (_ask.Name is not null && !NameOf(page, root).Contains(_ask.Name, StringComparison.OrdinalIgnoreCase)) continue;
            if (IsCut(id, from, to))
            {
                // Spans less than a day apart are of one part, all of them. Only when a flush could not look for the others is it otherwise.
                if (!IsInAnotherRow(id, from, to)) KeepRest(page, t);
                continue;
            }
            if (IsCounted(id)) continue;
            var trace = new TraceOutline();
            trace.Add(page, t, _pools);
            Keep(trace);
        }
    }

    /// <summary>
    /// Keeps a row of those spans a page has of a trace that are in no other, if there are any. It is one row, however far they
    /// are apart: they came together, or nobody knew that they are of one trace.
    /// </summary>
    private void KeepRest(SpanPage page, int trace)
    {
        var id     = page.TraceIds[trace];
        var starts = page.Starts;
        int end    = page.FirstRows[trace + 1];
        TraceOutline? rest = null;
        for (int row = page.FirstRows[trace]; row < end;)
        {
            // Those with more than a day between them are looked for one after another: of the time between nothing need be read, and with a wrong clock it is years.
            int next = row + 1;
            while (next < end && !new TimeRange { From = starts[next - 1], To = starts[next] }.IsLongerThan(TraceJoin.WithinNanos)) next++;
            bool some = IsCut(id, starts[row], starts[next - 1]);
            while (row < next)
            {
                int  begin = row++;
                bool goes  = some && IsInAnotherRow(id, starts[begin], starts[begin]);
                while (row < next && goes == (some && IsInAnotherRow(id, starts[row], starts[row]))) row++;
                if (!goes) (rest ??= new()).Add(page, trace, begin, row, _pools);
            }
        }
        if (rest is not null && _ask.Takes(rest)) Keep(rest);
    }

    private string NameOf(SpanPage page, int root) => root < 0 ? string.Empty : page.NameAt(page.SlotsOf(SpanPage.NameText)[root], _pools);

    /// <summary>Which of the page's services are the one asked for: more than one, when they differ in case.</summary>
    private bool[] ServicesAsked(SpanPage page)
    {
        var asked = new bool[page.TextSlots(SpanPage.ServiceText)];
        for (int i = 0; i < asked.Length; i++) asked[i] = page.ServiceAt(i, _pools).Equals(_ask.Service, StringComparison.OrdinalIgnoreCase);
        return asked;
    }

    public void Dispose()
    {
        foreach (var some in _needed) some.Dispose();
        _pageRows.Dispose();
        SpanReadSession.Return(_read);
    }
}
