using System.Runtime.InteropServices;
using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// What the files have of the traces that go on in spans no file has yet. A trace is looked for once,
/// by the first read that meets it, and what was found is remembered.
///
/// <para>It holds for as long as the files hold the same spans. A merge changes nothing of that. When
/// a flush adds a file, or files go with their term, the store begins another of these. And it holds for spans
/// of the time that is remembered with it. Most traces go on after that time, and it is asked then whether the files
/// have anything about what is new of it (<see cref="TraceJoin.WithMore"/>). They hardly ever do. When they do the trace is looked for again.</para>
/// </summary>
/// <param name="returned"><see cref="Returned"/>.</param>
internal sealed class OlderParts(long returned = 0)
{
    /// <summary>
    /// WHAT IS NOT GONE BY ANY MORE. Something is there again that was away: a file that had not opened, or a place in one that had not
    /// been handed over. An outline made until then that may lack what was away (<see cref="OutlineLacks.WhatWasAway"/>) is to be made anew.
    /// This is the generation (<see cref="SegmentFacts.Generation"/>) of the newest file there was when that happened last; 0 when it has not.
    /// </summary>
    public long Returned => returned;

    /// <summary>So often in a row something may not be handed over before nobody goes on asking for it: the files are read many times a second, and one that is refused may take as long as that.</summary>
    private const int MostVain = 4;

    /// <summary>One read looks at a time, and the others may have what it finds. Who does not want to wait any longer goes.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>What was found of each trace that was looked for, and of what time: all that the files have of it within a day of that.</summary>
    private readonly Dictionary<TraceId, (TimeRange Time, TraceOutline? Part)> _parts = [];
    private bool _lost;
    private int  _vain;

    /// <summary>The outlines of those among <paramref name="traces"/> that the files have a part of. They are shared by all who ask: not to be changed.</summary>
    /// <param name="traces">The traces as far as spans that no file has say what they are.</param>
    /// <param name="files">The newest first, held by the caller.</param>
    /// <param name="unread">Told of a file that could not be read.</param>
    /// <param name="lost">Some of what the files have of them, or of others before them, could not be read.</param>
    public Dictionary<TraceId, TraceOutline> Find(IReadOnlyDictionary<TraceId, TraceOutline> traces, IReadOnlyList<SpanSegment> files, SpanReadSession read,
                                                  SpanStringPools? pools, Action<SpanSegment, Exception> unread, CancellationToken ct, out bool lost)
    {
        var parts = new Dictionary<TraceId, TraceOutline>();
        lost = false;
        if (files.Count == 0) return parts;
        _gate.Wait(ct);
        try
        {
            List<TraceId> missing = [], longer = [];
            foreach (var (id, trace) in traces)
            {
                if (!_parts.TryGetValue(id, out var found)) missing.Add(id);
                else if (!trace.Time.IsInside(found.Time.From, found.Time.To)) longer.Add(id);
                else if (found.Part is not null) parts.Add(id, found.Part);
            }
            lost = _lost;
            if (missing.Count == 0 && longer.Count == 0) return parts;

            // What the machine did not hand over this time is asked for again the next: a few times, and not when a flush has done without it.
            // The next flush asks for that, and another of these begins.
            bool again = false, lasting = false;
            Action<SpanSegment, Exception> met = (file, fault) =>
            {
                bool isNew = fault is not InvalidDataException && _vain < MostVain && !file.Withholds(read.Asked);
                again   |= isNew;
                lasting |= !isNew;
                unread(file, fault);
            };
            if (longer.Count > 0)
            {
                var join = Of(longer);
                var more = join.WithMore([.. longer.Select(id => _parts[id].Time)]);
                for (int i = 0; i < longer.Count; i++)
                {
                    if (more.Contains(i))
                    {
                        missing.Add(longer[i]);
                        continue;
                    }
                    var (time, part) = _parts[longer[i]];
                    if (part is not null) parts.Add(longer[i], part);
                    if (again && join.Lacking.Contains(i)) continue;
                    time.Cover(traces[longer[i]].Time);
                    _parts[longer[i]] = (time, part);
                }
            }
            if (missing.Count > 0)
            {
                var join = Of(missing);
                join.Look(forCalls: false);
                join.Read(calls: null);
                for (int i = 0; i < missing.Count; i++)
                {
                    if (join.Older.TryGetValue(i, out var part)) parts.Add(missing[i], part);
                    if (!again || !join.Lacking.Contains(i)) _parts[missing[i]] = (join.TimeOf(i), part);
                }
            }
            if (again) _vain++;
            else if (_vain < MostVain) _vain = 0;
            lost  |= again || lasting;
            _lost |= lasting;

            TraceJoin Of(List<TraceId> some) => new([.. some], [.. some.Select(id => traces[id].Time)], files, returned, read, pools, met, ct);
        }
        finally { _gate.Release(); }
        return parts;
    }
}

/// <summary>
/// The spans no file has yet as one read sees them: the traces they are of, each in outline and each
/// WHOLE, with what the files have of it; their figures; and the calls between them and older spans.
/// What a flush will write of them (<see cref="SpanFlush"/>) is what this says of them before.
/// </summary>
/// <param name="traces">About how many traces they are of: room made for them at once is half of what it comes to by doubling.</param>
internal sealed class UnflushedSpans(int traces = 0)
{
    private readonly Dictionary<TraceId, TraceOutline> _traces = new(traces);
    private Dictionary<TraceId, TraceOutline> _older = [];

    /// <summary>Of the traces the files have a part of, the time of the spans that no file has.</summary>
    private readonly Dictionary<TraceId, TimeRange> _times = [];
    private long _returned;

    /// <summary>The traces. Of this read alone.</summary>
    public IReadOnlyDictionary<TraceId, TraceOutline> Traces => _traces;

    /// <summary>What the files have of the traces could not all be read: some are not whole, or are two.</summary>
    public bool LacksSome { get; private set; }

    /// <summary>Adds spans, in the order they came.</summary>
    public void Add(SpanRun spans)
    {
        TraceOutline? last = null;                       // a sender's spans come trace by trace
        for (int i = 0; i < spans.Count; i++)
        {
            ref readonly var id = ref spans[i].TraceId;
            if (last is null || !last.Id.Equals(id)) last = CollectionsMarshal.GetValueRefOrAddDefault(_traces, id, out _) ??= new TraceOutline();
            last.Add(spans.Rows, i);
        }
    }

    /// <summary>Puts to the traces what the files have of them. Once, when all spans are added.</summary>
    public void Join(OlderParts older, IReadOnlyList<SpanSegment> files, SpanReadSession read, SpanStringPools? pools, Action<SpanSegment, Exception> unread, CancellationToken ct = default)
    {
        if (_traces.Count == 0) return;
        _older    = older.Find(_traces, files, read, pools, unread, ct, out bool lost);
        _returned = older.Returned;
        LacksSome = lost;
        foreach (var (id, part) in _older)
        {
            var here = _traces[id];
            _times.Add(id, here.Time);
            var whole = new TraceOutline();
            whole.Add(part);
            whole.Add(here);
            _traces[id] = whole;
        }
    }

    /// <summary>Adds the traces to a volume, and takes back from <paramref name="grid"/> those that the files have counted without these spans.</summary>
    public void CountInto(TraceGrid grid, VolumeColumns columns)
    {
        foreach (var part in _older.Values) grid.Count(part.RowStart, part.Failed, sign: -1);
        foreach (var trace in _traces.Values) columns.Add(trace.RowStart, 1, trace.Failed ? 1 : 0);
    }

    /// <summary>Adds the figures of <paramref name="spans"/>, of those that started from <paramref name="from"/> to <paramref name="to"/>, both inclusive. Without their calls.</summary>
    public static void AddFigures(SpanRun spans, long from, long to, SpanFigures figures)
    {
        SpanResource? last    = null;
        int           service = 0;
        foreach (ref readonly var span in spans)
        {
            if (span.StartTimeUnixNano < from || span.StartTimeUnixNano > to) continue;
            if (!ReferenceEquals(span.Resource, last)) service = figures.ServiceOf((last = span.Resource).Service);
            figures.Of(service, service).Add(span.DurationNanos, span.Status == SpanStatusCode.Error);
        }
    }

    /// <summary>
    /// Adds the calls in which one of the spans is the caller or the called one, or both: the called
    /// one started from <paramref name="from"/> to <paramref name="to"/>, both inclusive, and its
    /// caller whenever. To be asked with ALL spans that were added, and when what the files have of
    /// their traces is known (<see cref="Join"/>).
    /// </summary>
    public void AddCalls(SpanRun spans, SpanRun more, long from, long to, SpanFigures figures,
                         IReadOnlyList<SpanSegment> files, SpanReadSession read, SpanStringPools? pools, Action<SpanSegment, Exception> unread, CancellationToken ct = default)
    {
        var services = new Dictionary<ulong, string>(spans.Count + more.Count);
        var older    = new CutCalls();
        Note(spans);
        Note(more);
        if (_older.Count > 0)
        {
            // As the flush does (SpanFlush): of the same pages, so that it changes nothing of what the map says.
            var ids  = _older.Keys.ToArray();
            var join = new TraceJoin(ids, Array.ConvertAll(ids, id => _times[id]), files, _returned, read, pools, unread, ct);
            join.Look(forCalls: true);
            join.Read(older);
        }
        Count(spans);
        Count(more);
        older.ForOlder((_, start, duration, failed, caller, called) =>
        {
            if (start >= from && start <= to) Call(caller, called, duration, failed);
        });

        void Note(SpanRun spans)
        {
            foreach (ref readonly var span in spans)
            {
                services.TryAdd(LateCalls.KeyOf(span.TraceId, span.SpanId.RawValue), span.Resource.Service);
                if (_older.ContainsKey(span.TraceId)) older.Add(in span);
            }
        }

        void Count(SpanRun spans)
        {
            foreach (ref readonly var span in spans)
            {
                if (span.ParentSpanId.IsEmpty || span.StartTimeUnixNano < from || span.StartTimeUnixNano > to) continue;
                string  called = span.Resource.Service;
                string? caller = services.GetValueOrDefault(LateCalls.KeyOf(span.TraceId, span.ParentSpanId.RawValue)) ?? older.CallerOf(in span);
                if (caller is not null && !string.Equals(caller, called, StringComparison.Ordinal))
                    Call(caller, called, span.DurationNanos, span.Status == SpanStatusCode.Error);
            }
        }

        void Call(string caller, string called, long duration, bool failed) => figures.Of(figures.ServiceOf(caller), figures.ServiceOf(called)).Add(duration, failed);
    }
}
