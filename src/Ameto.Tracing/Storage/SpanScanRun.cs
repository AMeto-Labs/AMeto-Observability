using Ameto.Tracing.TraceQL;

namespace Ameto.Tracing.Storage;

/// <summary>
/// ONE SPAN SCAN AS IT RUNS (Д1): the window, what the filter can select, the counters, and the heap of
/// the newest selected spans — shared by the engine's pass over the unflushed spans and the reader's
/// pass over a segment (<see cref="SpanReader.ScanSegment"/>). One per scan, on the scan's own flow.
///
/// <para><b>An instant is kept whole.</b> The heap holds the newest <see cref="Limit"/> selected spans
/// and, beyond them, every other span that starts at the same nanosecond as the oldest it holds — so the
/// floor it leaves, the highest start it turned away, is always BELOW every span it keeps, and the next
/// page, asked strictly below its oldest instant, loses none of that instant. A heap that kept exactly
/// <see cref="Limit"/> split an instant of more spans than fit, and the pager stood on it for ever or
/// stepped over its rest.</para>
/// </summary>
internal sealed class SpanScanRun
{
    public readonly long   FromNano;
    public readonly long   ToNano;
    public readonly int    Limit;
    public readonly int    Budget;
    public readonly bool   WithAttributes;
    public readonly SpanServiceScope        Services;
    public readonly SearchHints             Hints;
    public readonly SpanPredicateEvaluator  Evaluator;
    public readonly CancellationToken       Stop;
    public readonly CancellationToken       Ct;

    /// <summary>The spans examined: in the window, of a service the filter can select (<see cref="SpanScanFloor.Examined"/>).</summary>
    public long Examined;

    /// <summary>The unflushed spans read, in the window or not — what the hot pass's test seam reports.</summary>
    public int HotRead;

    /// <summary>Test seam: the index of every cold block this scan decodes — a sorted segment's newest first.</summary>
    public Action<uint>? BlockDecoded;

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

    public SpanScanRun(SpanScan scan, SpanPredicateEvaluator evaluator, SpanServiceScope services, SearchHints hints,
                       int budget, CancellationToken ct)
    {
        FromNano       = scan.FromNano;
        ToNano         = scan.ToNano;
        Limit          = scan.Limit;
        Budget         = budget;
        WithAttributes = scan.WithAttributes;
        Services       = services;
        Hints          = hints;
        Evaluator      = evaluator;
        Stop           = scan.Stop;
        Ct             = ct;
    }

    /// <summary>The budget is spent: the scan examines no new instant.</summary>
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

    /// <summary>
    /// What becomes of a span the filter selected, before anything of it is copied:
    /// <see cref="Verdict.Keep"/> — copy it out and <see cref="Add"/> it; <see cref="Verdict.Copy"/> — the
    /// same span is kept already (a re-sent span, a replay, the snapshot beside the tier it came from);
    /// <see cref="Verdict.TurnedAway"/> — older than every span kept, and the heap is full.
    /// </summary>
    public Verdict Judge(TraceId trace, SpanId span, long start)
    {
        if (!span.IsEmpty && _present.Contains((trace, span.RawValue))) return Verdict.Copy;
        if (!Full || start >= Oldest) return Verdict.Keep;
        if (start > _turnedAway) _turnedAway = start;
        return Verdict.TurnedAway;
    }

    /// <summary>Adds a span <see cref="Judge"/> said to keep — pushing out the oldest instant whole once the rest fill the limit without it.</summary>
    public void Add(SpanRecord r)
    {
        long start = r.StartTimeUnixNano;
        if (!r.SpanId.IsEmpty) _present.Add((r.TraceId, r.SpanId.RawValue));
        if (_top.Count < Limit) { _top.Enqueue(r, start); return; }

        long oldest = Oldest;
        if (start == oldest) { _ties.Add(r); return; }   // the oldest instant, kept whole

        // Newer: the oldest span makes room. While others share its instant it stays beside them;
        // once none does, the instant leaves whole — it and the spans that waited beside it.
        var pushed = _top.EnqueueDequeue(r, start);
        if (_top.TryPeek(out _, out long now) && now == oldest) { _ties.Add(pushed); return; }

        Forget(pushed);
        foreach (var t in _ties) Forget(t);
        _ties.Clear();
        if (oldest > _turnedAway) _turnedAway = oldest;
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

    /// <summary>
    /// The scalar hints of the filter — necessary conditions, cheaper than the filter — on a span's own
    /// fields. A span they turn away is examined all the same (<see cref="Examined"/>).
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
