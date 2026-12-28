using Ameto.Tracing.TraceQL;

namespace Ameto.Tracing.Storage;

/// <summary>
/// ONE SPAN SCAN AS IT RUNS (Д1): the window, what the filter can select, the counters, and the heap of
/// the newest selected spans — shared by the engine's pass over the unflushed spans and the reader's
/// pass over a segment (<see cref="SpanReader.ScanSegment"/>). One per scan, on the scan's own flow.
///
/// <para><b>An instant is kept whole</b> — up to a bound. The heap holds the newest <see cref="Limit"/>
/// selected spans and, beyond them, the other spans that start at the same nanosecond as the oldest it
/// holds — so the floor it leaves, the highest start it turned away, is BELOW every span it keeps, and the
/// next page, asked strictly below its oldest instant, loses none of that instant. A heap that kept exactly
/// <see cref="Limit"/> split an instant of more spans than fit, and the pager stood on it for ever or
/// stepped over its rest.</para>
///
/// <para><b>An instant of more than twice the limit is CUT</b> (<see cref="CutAt"/>). Beside the limit the
/// heap keeps at most <see cref="MaxTies"/> spans of its oldest instant — the limit again, so a scan holds
/// at most twice what its caller asked for. Unbounded, an exporter that stamps a whole batch with one time
/// had the scan hold every span of it: a million spans, some 600 MB, for one page. Past the bound the
/// instant is cut: the spans kept of it are handed over, the floor is that instant, and the cut is said
/// (<see cref="SpanScanFloor.InstantCut"/>).</para>
/// </summary>
internal class SpanScanRun
{
    public readonly long   FromNano;
    public readonly long   ToNano;
    public readonly int    Limit;
    public readonly int    Budget;
    public readonly bool   WithAttributes;
    public readonly SpanAttributeKeys?      AttributesRead;
    public readonly SpanServiceScope        Services;
    public readonly SearchHints             Hints;
    public readonly SpanPredicateEvaluator  Evaluator;
    public readonly CancellationToken       Stop;
    public readonly CancellationToken       Ct;

    /// <summary>
    /// The spans the filter was asked about: in the window, of a service it can select, past its scalar
    /// hints (<see cref="PassesHints"/>) — what the budget counts (<see cref="SpanScanFloor.Examined"/>).
    /// </summary>
    public long Examined;

    /// <summary>The unflushed spans read, in the window or not — what the hot pass's test seam reports.</summary>
    public int HotRead;

    /// <summary>Test seam: the index of every cold block this scan decodes — a sorted segment's newest first.</summary>
    public Action<uint>? BlockDecoded;

    /// <summary>Test seam: a page of a file is opened — its number in the file.</summary>
    public Action<int>? PageRead;

    /// <summary>
    /// The budget ran out, in the instant <see cref="SpentAt"/>: the scan reads on only what may still hold a
    /// span of that instant — a sorted block down to it, a block read whole whose top is at it or above.
    /// </summary>
    public bool Spent;

    /// <summary>The instant the budget ran out in (<see cref="Spent"/>): a row's start, or the top of what was read whole.</summary>
    public long SpentAt = long.MinValue;

    /// <summary>The one record every row of a segment is read into before the filter is asked (<see cref="SpanRecord.Redraft"/>).</summary>
    public readonly SpanRecord Draft = new();

    /// <summary>The names and services of the rows read, one string each (<see cref="ScanNames"/>).</summary>
    public readonly ScanNames Names = new();

    private readonly PriorityQueue<SpanRecord, long>  _top     = new();
    private readonly List<SpanRecord>                  _ties    = [];
    private readonly HashSet<(TraceId Trace, ulong Span)> _present = [];
    private long _turnedAway = long.MinValue;
    private long _cutAt      = long.MinValue;

    public SpanScanRun(SpanScan scan, SpanPredicateEvaluator evaluator, SpanServiceScope services, SearchHints hints,
                       int budget, CancellationToken ct)
    {
        FromNano       = scan.FromNano;
        ToNano         = scan.ToNano;
        Limit          = scan.Limit;
        Budget         = budget;
        WithAttributes = scan.WithAttributes;
        AttributesRead = scan.WithAttributes ? scan.AttributesRead : SpanAttributeKeys.None;
        Services       = services;
        Hints          = hints;
        Evaluator      = evaluator;
        Stop           = scan.Stop;
        Ct             = ct;
    }

    /// <summary>The budget is spent: the scan asks its filter about no new instant.</summary>
    public bool BudgetSpent => Examined >= Budget;

    /// <summary>Marks the budget spent in the instant <paramref name="at"/> the first time it is.</summary>
    public void NoteSpent(long at)
    {
        if (Spent || Examined < Budget) return;
        Spent   = true;
        SpentAt = at;
    }

    /// <summary>The heap holds <see cref="Limit"/> spans: a span below <see cref="Oldest"/> can no longer get in.</summary>
    public bool Full => _top.Count >= Limit;

    /// <summary>The start of the oldest span kept; <c>long.MinValue</c> while the heap is not full.</summary>
    public long Oldest => Full && _top.TryPeek(out _, out long oldest) ? oldest : long.MinValue;

    /// <summary>The highest start of a selected span turned away or pushed out — the limit's floor; <c>long.MinValue</c> when none was.</summary>
    public long TurnedAway => _turnedAway;

    /// <summary>The spans kept.</summary>
    public int Kept => _top.Count + _ties.Count;

    /// <summary>The most spans kept beside the limit, all of the oldest instant: the limit again (<see cref="SpanScan.TiesBeyond"/>).</summary>
    public int MaxTies => SpanScan.TiesBeyond(Limit);

    /// <summary>
    /// The oldest instant kept, CUT: more of its selected spans were met than fit beside the limit
    /// (<see cref="MaxTies"/>), and the rest of it is not handed over. <c>long.MinValue</c> when no instant
    /// is cut; <see cref="Oldest"/> when one is — an instant that leaves the heap whole is no longer cut.
    /// </summary>
    public long CutAt => _cutAt;

    /// <summary>
    /// No span that starts at <paramref name="start"/> — or below it — can get in any more: the heap is full,
    /// and it is older than every span kept, or of the oldest instant once that is cut.
    /// </summary>
    public bool ClosedAt(long start)
    {
        if (!Full) return false;
        long oldest = Oldest;
        return start < oldest || start == _cutAt;
    }

    /// <summary>
    /// What becomes of a span the filter selected, before anything of it is copied:
    /// <see cref="Verdict.Keep"/> — copy it out and <see cref="Add"/> it; <see cref="Verdict.Copy"/> — the
    /// same span is kept already (a re-sent span, a replay, the snapshot beside the tier it came from);
    /// <see cref="Verdict.TurnedAway"/> — the heap is full, and it is older than every span kept, or of the
    /// oldest instant with no room left beside the limit: that instant is cut (<see cref="CutAt"/>).
    /// </summary>
    public virtual Verdict Judge(TraceId trace, SpanId span, long start)
    {
        if (!span.IsEmpty && _present.Contains((trace, span.RawValue))) return Verdict.Copy;
        if (!Full) return Verdict.Keep;
        long oldest = Oldest;
        if (start > oldest) return Verdict.Keep;
        if (start == oldest)
        {
            if (_ties.Count < MaxTies) return Verdict.Keep;   // beside the limit, while there is room
            _cutAt = start;                                    // none left: the instant is cut
        }
        if (start > _turnedAway) _turnedAway = start;
        return Verdict.TurnedAway;
    }

    /// <summary>
    /// Adds a span <see cref="Judge"/> said to keep — pushing out the oldest instant whole once the rest fill
    /// the limit without it, or cutting a span off it when no room is left beside the limit.
    /// </summary>
    public virtual void Add(SpanRecord r)
    {
        long start = r.StartTimeUnixNano;
        if (!r.SpanId.IsEmpty) _present.Add((r.TraceId, r.SpanId.RawValue));
        if (_top.Count < Limit) { _top.Enqueue(r, start); return; }

        long oldest = Oldest;
        if (start == oldest) { _ties.Add(r); return; }   // the oldest instant, beside the limit: Judge saw room for it

        // Newer: the oldest span makes room. While others share its instant it stays beside them — or, no
        // room left there, is cut off it; once none does, the instant leaves whole — it and the spans that
        // waited beside it.
        var pushed = _top.EnqueueDequeue(r, start);
        if (_top.TryPeek(out _, out long now) && now == oldest)
        {
            if (_ties.Count < MaxTies) { _ties.Add(pushed); return; }
            Forget(pushed);
            _cutAt = oldest;
            if (oldest > _turnedAway) _turnedAway = oldest;
            return;
        }

        Forget(pushed);
        foreach (var t in _ties) Forget(t);
        _ties.Clear();
        if (oldest > _turnedAway) _turnedAway = oldest;
        if (_cutAt == oldest) _cutAt = long.MinValue;   // the cut instant left whole: none of it is handed over
    }

    private void Forget(SpanRecord r)
    {
        if (!r.SpanId.IsEmpty) _present.Remove((r.TraceId, r.SpanId.RawValue));
    }

    /// <summary>The spans kept, newest first: the heap drained, the oldest instant's other spans last.</summary>
    public List<SpanRecord> TakeNewestFirst()
    {
        var all = new List<SpanRecord>(Kept);
        all.AddRange(_ties);
        while (_top.TryDequeue(out var s, out _)) all.Add(s);
        all.Reverse();
        _ties.Clear();
        _present.Clear();
        return all;
    }

    public enum Verdict : byte { Keep, Copy, TurnedAway }

    /// <summary>Whether a span of <paramref name="trace"/> is asked for at all: a scan asks for every trace's, a read by id for its own.</summary>
    public virtual bool Wants(TraceId trace) => true;

    /// <summary>Whether a span about to be kept is copied out with its attributes.</summary>
    public virtual bool WantsAttributes(TraceId trace, SpanId parent, long start) => WithAttributes;

    /// <summary>
    /// The scalar hints of the filter — necessary conditions, cheaper than the filter — on a span's own
    /// fields. A span they turn away is never asked about, and the budget does not count it
    /// (<see cref="Examined"/>), as it does not count a span of another service: under a filter its hints
    /// express whole, the budget counts only the spans the filter selects — as the search before the scan
    /// counted them.
    /// </summary>
    public bool PassesHints(SpanId parent, long duration, SpanStatusCode status, short httpStatusCode)
    {
        var h = Hints;
        if (h.RootOnly && !parent.IsEmpty)                                                   return false;
        if (h.Status           is { } st  && status != st)                                    return false;
        if (h.HttpStatusCode   is { } hsc && httpStatusCode != hsc)                           return false;
        if (h.MinDurationNanos is { } min && duration < min)                                  return false;
        if (h.MaxDurationNanos is { } max && duration > max)                                  return false;
        return true;
    }
}

/// <summary>
/// A scan's strings: each name and service a row holds, as one string for the whole scan — so the rows
/// the filter turns away cost none. Looked up by the row's own UTF-8, decoded on the stack; at most
/// <see cref="MaxEntries"/> of them, past which a new text is a new string, as it always was.
/// </summary>
internal sealed class ScanNames
{
    /// <summary>The most strings a scan keeps.</summary>
    public const int MaxEntries = 4_096;

    /// <summary>The longest text looked up; a longer one is decoded into a string of its own.</summary>
    public const int MaxChars = 256;

    private readonly HashSet<string> _set = new(StringComparer.Ordinal);
    private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _lookup;

    public ScanNames() => _lookup = _set.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>The string of <paramref name="utf8"/>: one met before, or a new one — kept while there is room.</summary>
    public string Of(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty) return string.Empty;
        if (utf8.Length > MaxChars * 3) return System.Text.Encoding.UTF8.GetString(utf8);

        Span<char> chars = stackalloc char[MaxChars * 3];
        int n = System.Text.Encoding.UTF8.GetChars(utf8, chars);
        var text = chars[..n];
        if (n <= MaxChars && _lookup.TryGetValue(text, out var known)) return known;

        var made = new string(text);
        if (n <= MaxChars && _set.Count < MaxEntries) _set.Add(made);
        return made;
    }
}
