using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// Finds in the files of a store the traces some new spans go on with, and what the files have of each.
///
/// <para>A trace is cut where a flush falls into it, so what is looked for is mostly in the newest
/// file and there on its last pages. The files' directories say where. The files are asked in the
/// order they were written in, the last first. A trace that was cut before has its outline in the file that cut
/// it last, and AN OUTLINE COUNTS ALL THERE WAS WHEN IT WAS MADE no further than a day from the time it is of: once the
/// files to come are none of them later than that, nothing more is wanted of the trace. (A merged file is as late as the
/// latest thing in it. What else is in it may be older than files that come after it here.) Of a trace without an
/// outline the rows are read, all of them.</para>
///
/// <para>WHICH FILES AT ALL: those that have something of a day about the time of the trace's new spans, and those
/// written in the last day, whatever they are of. What is found there may reach further than the new spans do, and there
/// may be something of the trace near that in its turn. The tables of the files say so (<see cref="LookBeyond"/>).</para>
///
/// <para>PARTS. Two spans of a trace that are a day apart or less are of one part of it, whatever came first. NOTHING IS
/// MISSING FROM THE TIME AN OUTLINE IS OF, from its first span to its last: whoever makes a row of it may pass over all of
/// the trace that lies in there, and what lies outside is another part. Parts further apart mostly know nothing of each
/// other. That two of them are made one now and then does no harm.</para>
///
/// <para>FOR THE CALLS between the two parts pages are read too, those that are read anyway and as many
/// more, the newest first, as make <see cref="MostPages"/>. A call to or from any other is not on the
/// map.</para>
///
/// <para>WHEN AN OUTLINE IS NOT GONE BY. A flush that could not look for its traces wrote none, and what goes by an older one
/// does not know of its spans. It shows by a file that has rows of the trace and no outline, and was written after the one that
/// has it. A flush that could not look everywhere wrote one that says so (<see cref="TraceOutline.Lacks"/>). It is gone by all the
/// same, as nobody else could find more, until something is there again that was away. And there may be another part near, with an
/// outline or without. The outline is made anew of the rows then, of all of them (<see cref="ReadAll"/>).</para>
///
/// <para>WHAT IT HOLDS GOES BY THE NEW SPANS. Of a trace that is in the files a million times there is
/// one outline, whatever is read for it.</para>
/// </summary>
/// <param name="traces">The traces of the new spans.</param>
/// <param name="times">Of each trace, the time of its new spans: from when the first started to when the last ended (<see cref="EndOf"/>).</param>
/// <param name="files">The files, the newest first, held by the caller.</param>
/// <param name="returned">See <see cref="OlderParts.Returned"/>.</param>
/// <param name="unread">Told of a file that could not be read. The join goes on without what it was to have (<see cref="Lacking"/>).</param>
internal sealed class TraceJoin(TraceId[] traces, TimeRange[] times, IReadOnlyList<SpanSegment> files, long returned, SpanReadSession read, SpanStringPools? pools,
                                Action<SpanSegment, Exception>? unread, CancellationToken ct = default)
{
    /// <summary>How far before a trace's new spans, and after them, it is looked for; and how long before the last file one was written that is looked into in any case.</summary>
    public const long WithinNanos = 24L * 3600 * 1_000_000_000;

    /// <summary>A span that lasted longer than this has no true start, or no true end.</summary>
    private const long LongestNanos = 60 * WithinNanos;

    /// <summary>The most pages that are read for calls: some tens of milliseconds of work.</summary>
    public const int MostPages = 64;

    /// <summary>In the place of the file an outline was made for, when there is none.</summary>
    private const long NoOutline = -1;

    /// <summary>Where a trace may be: a page of a file. Those of one page lie together.</summary>
    private readonly List<(int File, int Page, int Trace)> _places = [];

    /// <summary>What the files have of the traces, by the place of a trace among them: the outline of all its spans there.</summary>
    public readonly Dictionary<int, TraceOutline> Older = [];

    /// <summary>
    /// The traces of which some file may have more than <see cref="Older"/> says: the machine did not hand over something of the file that
    /// they were looked for in, and may the next time. Not those of a place that is damaged: there is nothing to come of it.
    /// </summary>
    public readonly HashSet<int> Lacking = [];

    /// <summary>What the files did not hand over, and may the next time.</summary>
    public readonly HashSet<(SpanSegment File, FilePlace Place)> Withheld = [];

    /// <summary>Of each trace, the file its outline was made for.</summary>
    private readonly long[] _known = NoneKnown(traces);

    /// <summary>Which of the traces a file has rows of, and no outline to go by for them.</summary>
    private readonly bool[] _hasRows = new bool[traces.Length];

    /// <summary>Of a trace, the time of the outlines that were met and are not gone by: what they are of belongs together all the same.</summary>
    private readonly Dictionary<int, TimeRange> _met = [];

    /// <summary>The traces whose outline is not gone by, or is not of all that is near.</summary>
    private readonly HashSet<int> _doubtful = [];

    /// <summary>A file that was written since then is looked into whatever it is of.</summary>
    private long _lately;

    // Of one file: the traces its outlines are looked through for, the pages those are on, and which of the traces it has an outline of.
    private readonly Dictionary<TraceId, int> _here = [];
    private readonly List<int>    _pages = [];
    private readonly HashSet<int> _said  = [];

    private static long[] NoneKnown(TraceId[] traces)
    {
        var none = new long[traces.Length];
        none.AsSpan().Fill(NoOutline);
        return none;
    }

    /// <summary>When a span ended, for the time it is of. A job sends its own span last of all, and what it is about was written all the time from its start.</summary>
    public static long EndOf(in SpanRow span) =>
        span.DurationNanos is > 0 and <= LongestNanos ? TraceStorageEngine.EndOf(span.StartTimeUnixNano, span.DurationNanos) : span.StartTimeUnixNano;

    /// <summary>The time about which a trace is looked for that is of <paramref name="time"/>.</summary>
    public static TimeRange About(TimeRange time) => time.Around(WithinNanos);

    /// <summary>The time a trace is of, that of its new spans and of all that was found of it: whatever else the files have of it is further than a day from that.</summary>
    public TimeRange TimeOf(int trace)
    {
        var time = times[trace];
        if (Older.TryGetValue(trace, out var whole)) time.Cover(whole.Starts);
        if (_met.TryGetValue(trace, out var met)) time.Cover(met);
        return time;
    }

    /// <summary>Looks for the traces, and takes the outlines that some file keeps of them.</summary>
    /// <param name="forCalls">Pages are to be read for calls too.</param>
    public void Look(bool forCalls)
    {
        if (files.Count == 0) return;
        var  order = LastWrittenFirst();
        long last  = files[order[0]].Facts.Written;
        _lately    = About(new() { From = last, To = last }).From;
        var all    = new TimeRange();
        var left   = new ulong[traces.Length];                 // the traces that are looked for still
        for (int i = 0; i < left.Length; i++)
        {
            left[i] = Wanted(traces[i], i);
            all.Cover(times[i]);
        }
        left.AsSpan().Sort();

        using var some = new Pooled<ulong>();
        var found      = new List<(int Trace, int Page)>();
        int count      = left.Length, pages = 0;
        foreach (int f in order)
        {
            ct.ThrowIfCancellationRequested();
            var file = files[f];
            if (!(forCalls && pages < MostPages))
            {
                int kept = 0;
                foreach (ulong one in left.AsSpan(0, count))
                    if (_known[(int)(uint)one] < file.Facts.Generation) left[kept++] = one;
                count = kept;
            }
            if (count == 0) return;

            var wanted = left.AsSpan(0, count);
            if (file.Facts.Written < _lately)
            {
                if (!IsNear(file, all)) continue;               // a store has files of weeks, and few spans come as late
                some.Clear();
                foreach (ulong one in wanted)
                    if (IsNear(file, times[(int)(uint)one])) some.Add(one);
                if (some.Count == 0) continue;
                wanted = some.Span;
            }
            Find(file, wanted, found);
            if (found.Count == 0) continue;
            TakeOutlines(file, found);

            // A trace with an outline needs its pages for its calls alone, and the newest are enough of those.
            int counted = -1;
            foreach (var (trace, page) in found)
            {
                if (_known[trace] != NoOutline)
                {
                    if (!forCalls || (page != counted && pages >= MostPages)) continue;
                    if (page != counted) pages++;
                    counted = page;
                }
                _places.Add((f, page, trace));
            }
        }
    }

    /// <summary>The places of the files in the order they were written in, the last first.</summary>
    private int[] LastWrittenFirst()
    {
        var order = new int[files.Count];
        for (int f = 0; f < order.Length; f++) order[f] = f;
        Array.Sort(order, (a, b) =>
        {
            int later = files[b].Facts.Generation.CompareTo(files[a].Facts.Generation);
            return later != 0 ? later : a.CompareTo(b);
        });
        return order;
    }

    private static bool IsNear(SpanSegment file, TimeRange time) => Has(file, About(time));

    /// <summary>Whether a file may have something of a time: spans, or the outline of a trace that was there then, though the spans of that time are in other files.</summary>
    private static bool Has(SpanSegment file, TimeRange time) => file.Times.Overlaps(time.From, time.To);

    /// <summary>What a file's directory is asked for: a trace, and who asks.</summary>
    private static ulong Wanted(TraceId trace, int which) => (ulong)TraceDirectory.HashOf(trace) << 32 | (uint)which;

    /// <summary>The pages of a file that may have rows of the traces asked for, the last page first, and those of one page together.</summary>
    /// <param name="traceOf">Of each that is asked for, which trace it is; null when they are asked for by that.</param>
    private void Find(SpanSegment file, ReadOnlySpan<ulong> wanted, List<(int Which, int Page)> found, int[]? traceOf = null)
    {
        found.Clear();
        try { file.FindPages(wanted, read, found); }
        catch (Exception ex) when (SpanSegment.IsReadFault(ex))          // what was found before that is right
        {
            if (MayCome(file, ex)) foreach (ulong one in wanted) Lacking.Add(traceOf is null ? (int)(uint)one : traceOf[(int)(uint)one]);
        }
        found.Sort(static (a, b) => a.Page != b.Page ? b.Page.CompareTo(a.Page) : a.Which.CompareTo(b.Which));
    }

    /// <summary>Tells of a read that failed. Whether what it was for may be handed over another time: damage stays.</summary>
    private bool MayCome(SpanSegment file, Exception fault)
    {
        unread?.Invoke(file, fault);
        if (fault is InvalidDataException) return false;
        Withheld.Add((file, read.Asked));
        return true;
    }

    /// <summary>
    /// Goes through the outlines a file keeps of the traces in <see cref="_here"/>, all of them: there is one for each part.
    /// An outline is about all spans its file has of the part, so its block meets one of the pages in time.
    /// </summary>
    private void MeetOutlines(SpanSegment file, List<(int Which, int Page)> found, TraceId[] ids, Action<int, OutlinePage, int> each, int[]? traceOf = null)
    {
        _pages.Clear();
        foreach (var (which, page) in found)
            if ((_pages.Count == 0 || _pages[^1] != page) && _here.ContainsKey(ids[which])) _pages.Add(page);
        for (int b = 0; b < file.Outlines.Length; b++)
        {
            var about = file.Outlines[b].Starts;
            if (!_pages.Exists(page => file.Pages[page].Starts.Overlaps(about.From, about.To))) continue;
            ct.ThrowIfCancellationRequested();
            try
            {
                var block = file.OpenOutlines(b, read);
                var those = block.TraceIds;
                for (int i = 0; i < those.Length; i++)
                    if (_here.TryGetValue(those[i], out int which)) each(which, block, i);
            }
            catch (Exception ex) when (SpanSegment.IsReadFault(ex))
            {
                if (MayCome(file, ex)) foreach (int which in _here.Values) Lacking.Add(traceOf is null ? which : traceOf[which]);
            }
        }
    }

    /// <summary>Whether the outline a block has of a trace is gone by, whatever it lacks.</summary>
    private bool IsGoneBy(OutlinePage block, int trace) => (OutlineLacks)block.Lacks[trace] switch
    {
        OutlineLacks.Nothing     => true,
        OutlineLacks.WhatWasAway => block.Generations[trace] > returned,
        _                        => false,
    };

    /// <summary>
    /// Takes the outlines <paramref name="file"/> keeps of the traces <paramref name="found"/> in it, by
    /// their pages, where they are later than what is known.
    ///
    /// <para>Rows the file has of a trace without an outline came first of all, or came when nobody could look for the
    /// others. Those of a file that is later than the outline that is found may be such. And so may those be that an outline is of which is not gone by,
    /// whatever other lies beside it in the file.</para>
    /// </summary>
    private void TakeOutlines(SpanSegment file, List<(int Trace, int Page)> found)
    {
        _here.Clear();
        _said.Clear();
        foreach (var (trace, _) in found)
            if (_known[trace] < file.Facts.Generation) _here[traces[trace]] = trace;     // of the others all is known that the file has
        if (_here.Count == 0) return;
        MeetOutlines(file, found, traces, (trace, block, i) =>
        {
            if (!IsGoneBy(block, i))
            {
                var met = _met.GetValueOrDefault(trace, new TimeRange());
                met.Cover(new TimeRange { From = block.FirstStarts[i], To = block.LastStarts[i] });
                _met[trace] = met;
                HasRows(trace);
                return;
            }
            _said.Add(trace);
            long made = block.Generations[i];
            if (made <= _known[trace]) return;               // of another part, or of this one before it went on
            if (_hasRows[trace]) _doubtful.Add(trace);
            Older[trace]  = block.Outline(i, pools);
            _known[trace] = made;
        });
        foreach (int trace in _here.Values)
            if (!_said.Contains(trace)) HasRows(trace);

        // They count in no outline that is gone by, as far as is known.
        void HasRows(int trace)
        {
            _hasRows[trace] = true;
            if (_known[trace] != NoOutline) _doubtful.Add(trace);
        }
    }

    /// <summary>The traces that some file may have more of, each once.</summary>
    public HashSet<int> Traces()
    {
        var some = new HashSet<int>();
        foreach (var (_, _, trace) in _places) some.Add(trace);
        return some;
    }

    /// <summary>Reads the pages: for the traces that no file keeps an outline of, and for <paramref name="calls"/>, when they are asked for.</summary>
    public void Read(CutCalls? calls)
    {
        // Which pages is settled before any is read: a trace that has parts in two of them is without an
        // outline until the last of them. Those of one page are next to each other.
        var pages = new List<(bool ForCallsAlone, int First)>();
        for (int first = 0; first < _places.Count;)
        {
            bool forCalls = true;
            int  next     = first;
            for (; next < _places.Count && _places[next].File == _places[first].File && _places[next].Page == _places[first].Page; next++)
                forCalls &= Older.ContainsKey(_places[next].Trace);
            pages.Add((forCalls, first));
            first = next;
        }
        pages.Sort();                                   // by their places next, which are the newest first

        for (int i = 0; i < pages.Count; i++)
        {
            if (pages[i].ForCallsAlone && (calls is null || i >= MostPages)) break;
            ct.ThrowIfCancellationRequested();
            var (f, number, _) = _places[pages[i].First];
            try
            {
                var page = files[f].OpenPage(number, read);
                for (int p = pages[i].First; p < _places.Count && _places[p].File == f && _places[p].Page == number; p++)
                {
                    int trace = _places[p].Trace, at = page.FindTrace(traces[trace]);
                    if (at < 0) continue;                    // another trace of the same number
                    calls?.Meet(page, at, pools);
                    if (_known[trace] != NoOutline) continue;
                    var part = new TraceOutline();               // of a page that turns out damaged on the way nothing is taken
                    part.Add(page, at, pools);
                    if (Older.TryGetValue(trace, out var whole)) whole.Add(part);
                    else Older.Add(trace, part);
                }
            }
            catch (Exception ex) when (SpanSegment.IsReadFault(ex))
            {
                if (!MayCome(files[f], ex)) continue;
                for (int p = pages[i].First; p < _places.Count && _places[p].File == f && _places[p].Page == number; p++)
                    if (_known[_places[p].Trace] == NoOutline) Lacking.Add(_places[p].Trace);         // of the others it was asked for their calls
            }
        }

        LookBeyond();
        if (_doubtful.Count > 0) ReadAll([.. _doubtful]);
    }

    // ── What is near of what was found ─────────────────────────────────────────

    /// <summary>A trace, and of which time it is to be known what the files have of it: all of that, when so much of it has been <paramref name="looked"/> through.</summary>
    private readonly struct Reach(int trace, TimeRange looked, TimeRange time)
    {
        public readonly int       Trace  = trace;
        public readonly TimeRange Looked = looked, Time = time;

        /// <summary>Whether what has a span at each end of <paramref name="its"/>, or what has spans between them, may have one of the time that was not looked through.</summary>
        public bool IsBeyond(TimeRange its) =>
            (Time.From < Looked.From && its.From < Looked.From && its.To >= Time.From)
            || (Time.To > Looked.To && its.To > Looked.To && its.From <= Time.To);
    }

    /// <summary>
    /// Asks the files for more of the traces that were found. WHO MADE AN OUTLINE LOOKED ABOUT ALL IT IS OF, in the files there
    /// were then, and nobody has looked about what the new spans add to that; and of what was made of rows here the new spans are
    /// all that it was looked for about. That time is about the first span, or about the last one, of
    /// what is known: mostly no file has anything there but those of a day before, and of those the directory is asked.
    /// </summary>
    private void LookBeyond()
    {
        long latest = NoOutline;                                 // of the files that were looked into for some of the traces alone
        foreach (var file in files)
            if (file.Facts.Written < _lately) latest = Math.Max(latest, file.Facts.Generation);

        var asked      = new List<Reach>();
        var passedOver = new TimeRange();
        foreach (var (trace, whole) in Older)
        {
            if (_doubtful.Contains(trace)) continue;
            var time = About(TimeOf(trace));
            // Of a trace without an outline all rows were read in the files that were looked into, wherever they were.
            var looked = _known[trace] != NoOutline ? About(whole.Starts) : time;
            bool mayBePassedOver = _known[trace] < latest;
            if (mayBePassedOver) passedOver.Cover(time);
            if (mayBePassedOver || !time.IsInside(looked.From, looked.To)) asked.Add(new(trace, looked, time));
        }
        AskFor(asked, passedOver);
    }

    /// <summary>
    /// Which of the traces the files have more of than was found when they were looked for before, and it was found what they
    /// have of them about <paramref name="looked"/>, of each: something about what the new spans add to that. For a join that does nothing else.
    /// </summary>
    public HashSet<int> WithMore(TimeRange[] looked)
    {
        var asked = new List<Reach>(looked.Length);
        for (int i = 0; i < looked.Length; i++) asked.Add(new(i, About(looked[i]), About(times[i])));
        AskFor(asked, passedOver: new());
        return _doubtful;
    }

    /// <summary>Doubts the outline of each trace that some file has more of.</summary>
    /// <param name="passedOver">The time of the traces that were not looked for in every file about them.</param>
    private void AskFor(List<Reach> asked, TimeRange passedOver)
    {
        if (asked.Count == 0) return;
        TimeRange before = new(), after = new();
        foreach (var one in asked)
        {
            if (one.Time.From < one.Looked.From) before.Cover(new TimeRange { From = one.Time.From, To = one.Looked.From });
            if (one.Time.To > one.Looked.To) after.Cover(new TimeRange { From = one.Looked.To, To = one.Time.To });
        }

        using var wanted = new Pooled<ulong>();
        var found   = new List<(int Which, int Page)>();
        var traceOf = new int[asked.Count];
        for (int i = 0; i < traceOf.Length; i++) traceOf[i] = asked[i].Trace;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var starts = file.Facts.Starts;
            if (!before.Overlaps(starts.From, starts.To) && !after.Overlaps(starts.From, starts.To) && !Has(file, passedOver)) continue;
            wanted.Clear();
            for (int i = 0; i < asked.Count; i++)
            {
                var one = asked[i];
                if (_doubtful.Contains(one.Trace)) continue;
                if (IsPassedOver(file, one.Trace) ? Has(file, one.Time) : one.IsBeyond(starts)) wanted.Add(Wanted(traces[one.Trace], i));
            }
            if (wanted.Count == 0) continue;
            wanted.Span.Sort();
            Find(file, wanted.Span, found, traceOf);
            for (int first = 0; first < found.Count;)
            {
                int  number = found[first].Page, p = first;
                bool isNear = false;
                for (; first < found.Count && found[first].Page == number; first++)
                {
                    int i = found[first].Which;
                    if (IsPassedOver(file, traceOf[i])) _doubtful.Add(traceOf[i]);
                    isNear |= !_doubtful.Contains(traceOf[i]) && asked[i].IsBeyond(file.Pages[number].Starts);
                }
                if (isNear) AskPage(file, number, p, first);
            }
        }

        // The page is of a time that the trace need not be of: one sender whose clock is ahead makes it that of days. What it has of the trace itself says.
        void AskPage(SpanSegment file, int number, int first, int next)
        {
            try
            {
                var page   = file.OpenPage(number, read);
                var starts = page.Starts;
                var rows   = page.FirstRows;
                for (int p = first; p < next; p++)
                {
                    int i = found[p].Which, at = page.FindTrace(traces[traceOf[i]]);
                    if (at >= 0 && asked[i].IsBeyond(new TimeRange { From = starts[rows[at]], To = starts[rows[at + 1] - 1] })) _doubtful.Add(traceOf[i]);
                }
            }
            catch (Exception ex) when (SpanSegment.IsReadFault(ex))
            {
                if (MayCome(file, ex)) for (int p = first; p < next; p++) Lacking.Add(traceOf[found[p].Which]);
            }
        }
    }

    /// <summary>Whether a trace was not looked for in a file, which was written after the outline that was found of it: the file has nothing of the time of the new spans.</summary>
    private bool IsPassedOver(SpanSegment file, int trace) =>
        file.Facts.Written < _lately && file.Facts.Generation > _known[trace] && !IsNear(file, times[trace]);

    /// <summary>
    /// Makes the outlines of <paramref name="some"/> of the traces anew, of all their rows. They are looked for about all that is known
    /// of them, and with what comes of it about that, until there is nothing more near.
    /// </summary>
    private void ReadAll(int[] some)
    {
        var ids    = Array.ConvertAll(some, trace => traces[trace]);
        var time   = Array.ConvertAll(some, TimeOf);
        var whole  = new TraceOutline?[some.Length];
        var looked = new BitArray(checked(some.Length * files.Count));
        var order  = LastWrittenFirst();
        bool more  = true;
        using var wanted = new Pooled<ulong>();
        var found  = new List<(int Which, int Page)>();
        while (more)
        {
            more = false;
            foreach (int f in order)
            {
                ct.ThrowIfCancellationRequested();
                var file = files[f];
                wanted.Clear();
                for (int i = 0; i < some.Length; i++)
                {
                    if (looked[f * some.Length + i] || !IsNear(file, time[i])) continue;
                    looked[f * some.Length + i] = true;
                    wanted.Add(Wanted(ids[i], i));
                }
                if (wanted.Count == 0) continue;
                wanted.Span.Sort();
                Find(file, wanted.Span, found, some);
                if (found.Count == 0) continue;
                _here.Clear();
                foreach (var (i, _) in found) _here[ids[i]] = i;
                MeetOutlines(file, found, ids, (i, block, at) => Cover(i, new TimeRange { From = block.FirstStarts[at], To = block.LastStarts[at] }), some);
                for (int first = 0; first < found.Count;)
                {
                    int number = found[first].Page, begin = first;
                    for (; first < found.Count && found[first].Page == number; first++) { }
                    try
                    {
                        var page = file.OpenPage(number, read);
                        for (int p = begin; p < first; p++)
                        {
                            int i = found[p].Which, at = page.FindTrace(ids[i]);
                            if (at < 0) continue;
                            var part = new TraceOutline();
                            part.Add(page, at, pools);
                            (whole[i] ??= new TraceOutline()).Add(part);
                            Cover(i, part.Starts);
                        }
                    }
                    catch (Exception ex) when (SpanSegment.IsReadFault(ex))
                    {
                        if (MayCome(file, ex)) for (int p = begin; p < first; p++) Lacking.Add(some[found[p].Which]);
                    }
                }
            }
        }

        // It says what there is, however much more the outline counts: that has gone with its term. Where something was not handed over, the
        // one that says more stays.
        for (int i = 0; i < some.Length; i++)
            if (whole[i] is { } all && (!Lacking.Contains(some[i]) || !Older.TryGetValue(some[i], out var older) || all.SpanCount > older.SpanCount))
                Older[some[i]] = all;

        // What makes the time longer may be near a file that was passed over before.
        void Cover(int i, TimeRange its)
        {
            if (its.IsInside(time[i].From, time[i].To)) return;
            time[i].Cover(its);
            more = true;
        }
    }
}

/// <summary>
/// THE CALLS OF TRACES THAT ARE CUT, between their new spans and those that files have already. No page can
/// count such a call; the file that is written with the new spans keeps it on its list
/// (<see cref="LateCalls"/>), and until there is one the map is told the same by the same means.
///
/// <para>A new span is looked for as the caller of an older one that had none on its page, and an older
/// one as the caller of a new one. So this holds what the new spans say, however much the files have.</para>
/// </summary>
internal sealed class CutCalls
{
    /// <summary>The most older spans that are kept for a caller of theirs: beyond them a trace has its calls missing on the map.</summary>
    private const int MostCalled = 1 << 17;

    private readonly record struct Called(ulong Caller, ulong Key, long Start, long Duration, bool Failed, string Service);

    /// <summary>The new spans, whose each is, and whether a file has a copy of it: it was sent twice.</summary>
    private readonly Dictionary<ulong, (string Service, bool IsOld)> _new = [];

    /// <summary>The parents of the new spans, and whose each is, when a file was found to have it.</summary>
    private readonly Dictionary<ulong, string?> _callers = [];

    private readonly List<Called> _called = [];

    /// <summary>Adds a new span. All of a trace's are to be added before its pages are met.</summary>
    public void Add(in SpanRow span)
    {
        ulong id = LateCalls.KeyOf(span.TraceId, span.SpanId.RawValue);
        _new.TryAdd(id, (span.Resource.Service, false));
        if (!span.ParentSpanId.IsEmpty) _callers.TryAdd(LateCalls.KeyOf(span.TraceId, span.ParentSpanId.RawValue), null);
    }

    /// <summary>Looks through the rows a page has of a trace.</summary>
    public void Meet(SpanPage page, int trace, SpanStringPools? pools)
    {
        var id       = page.TraceIds[trace];
        var ids      = page.Ids;
        var parents  = page.Parents;
        var services = page.SlotsOf(SpanPage.ServiceText);
        for (int row = page.FirstRows[trace]; row < page.FirstRows[trace + 1]; row++)
        {
            ulong key = LateCalls.KeyOf(id, ids[row]);
            ref string? caller = ref CollectionsMarshal.GetValueRefOrNullRef(_callers, key);
            if (!Unsafe.IsNullRef(ref caller)) caller ??= page.ServiceAt(services[row], pools);
            ref var copy = ref CollectionsMarshal.GetValueRefOrNullRef(_new, key);
            if (!Unsafe.IsNullRef(ref copy)) copy.IsOld = true;

            if (parents[row] != 1 || _called.Count >= MostCalled) continue;
            ulong parent = LateCalls.KeyOf(id, page.ParentIds[row]);
            if (_new.ContainsKey(parent))
                _called.Add(new(parent, key, page.Starts[row], page.Durations[row], page.Statuses[row] == (int)SpanStatusCode.Error, page.ServiceAt(services[row], pools)));
        }
    }

    /// <summary>Whose the parent of a new span is, when some file has it. To be asked when it is not new itself.</summary>
    public string? CallerOf(in SpanRow span) => _callers.GetValueOrDefault(LateCalls.KeyOf(span.TraceId, span.ParentSpanId.RawValue));

    /// <summary>A call: of which span (<see cref="LateCalls.KeyOf"/>), when it started, how long it took, whether it failed, and the two services.</summary>
    public delegate void Call(ulong called, long start, long duration, bool failed, string from, string to);

    /// <summary>Says the calls in which an older span was called for by a new one.</summary>
    public void ForOlder(Call call)
    {
        foreach (var one in _called)
        {
            // Of a caller that some file has a copy of, the call is on a list already: the later of the two files has it.
            var (service, isOld) = _new[one.Caller];
            if (!isOld && !string.Equals(service, one.Service, StringComparison.Ordinal)) call(one.Key, one.Start, one.Duration, one.Failed, service, one.Service);
        }
    }
}
