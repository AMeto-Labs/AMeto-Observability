using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using Ameto.Core;
using Ameto.Tracing.Storage;

namespace Ameto.Tracing.TraceQL;

public static partial class TraceQLExecutor
{
    /// <summary>
    /// The most spans one <see cref="AggregateAsync"/> reads: as many as a search on the Traces page
    /// reads at most — its 1 000 traces × 10, the memory one request is known to hold (see
    /// <see cref="ExecuteAsync(ITraceProvider, SpanPredicate, DateTimeOffset, DateTimeOffset, int, CancellationToken)"/>).
    /// A larger limit is taken down to it.
    /// </summary>
    public const int MaxAggregateSpans = 10_000;

    /// <summary>
    /// The most spans one <see cref="AggregateAsync"/> of <paramref name="spanLimit"/> folds: the span limit
    /// as the call takes it (1 to <see cref="MaxAggregateSpans"/>), and the spans of the instant its read
    /// stops at kept beside it (<see cref="SpanScan.MostHandedOver"/>) — up to twice the limit. There are no
    /// more groups than spans folded, so a group limit of this many drops none.
    /// </summary>
    public static int MostAggregatedSpans(int spanLimit) => SpanScan.MostHandedOver(Math.Clamp(spanLimit, 1, MaxAggregateSpans));

    /// <summary>The most keys one <see cref="AggregateAsync"/> groups by.</summary>
    public const int MaxAggregateKeys = 4;

    /// <summary>
    /// The spans one <see cref="AggregateAsync"/> asks its filter about when its caller names no budget
    /// (<see cref="SpanScanLimits.Budget"/> 0 or less): twice a page's (<see cref="SpanScan.DefaultBudget"/>) —
    /// an aggregation keeps no spans, only its groups. A span the filter's hints turn away is not counted
    /// (<see cref="SpanScan.Budget"/>): only a filter they do not express whole — an attribute, an <c>||</c> —
    /// reaches it.
    /// </summary>
    public const int AggregateBudget = 200_000;

    /// <summary>
    /// The window's spans that <paramref name="predicate"/> selects, by group: each group's count,
    /// errors, duration histogram, longest and summed duration.
    ///
    /// <para><b>The scan selects</b> (<see cref="ITraceProvider.ScanSpansAsync"/>): the predicate is asked
    /// inside it — unknown is no match — so its limit, <paramref name="spanLimit"/>, counts the spans it
    /// selects, the newest first, and each is folded into its group as it is handed over. Where it stopped,
    /// and why, is the answer's (<see cref="SpanAggregation.StopFloorNano"/>, <see cref="SpanAggregation.StopCause"/>).</para>
    ///
    /// <para><b>Read from the bytes.</b> The attributes a key names are read out of the span's
    /// attribute blob, all of them in one walk (<see cref="SpanAttributeBlob.TryFindValues"/>, the last
    /// copy of a key winning), and the dictionary is never built; a map that will not read whole is
    /// asked key by key (<see cref="SpanAttributeBlob.TryFind"/>), as the evaluator asks it. A key's text
    /// is the text a filter compares: a string as stored, a number and a boolean as
    /// <c>AttributePredicate</c> formats them (<see cref="SpanAttributeBlob.InvariantText"/>). Nothing is
    /// allocated per span but a new group. A part longer than <see cref="SpanKeyPart.MaxPartLength"/>
    /// is kept shortened, with the hash of the whole (<see cref="SpanKeyPart.Shortened"/>).</para>
    ///
    /// <para><b>A service in any case is one group</b>, as the engine reads a service everywhere —
    /// <c>service = "x"</c> (<see cref="ServicePredicate"/>), the per-service statistics, the graph — so
    /// a rule split by service finds the same groups whether it reads the spans or the statistics. The
    /// group is named by the least of its spellings met, in ordinal order: one of the service's own
    /// spellings, and the same from one call to the next while the window holds the same ones. The
    /// name and the attributes are grouped by their exact text: they are data, told apart as
    /// written.</para>
    ///
    /// <para><b>The largest groups.</b> Every group the read meets is kept until the end — there are
    /// no more of them than spans read — and the <paramref name="groupLimit"/> with the most spans are
    /// returned, so a group first met late is not lost to the early ones. A caller that needs the
    /// smallest — the worst groups of a rule that fires below its threshold — passes a group limit no
    /// smaller than the most spans the read can fold, <see cref="MostAggregatedSpans"/> — twice the span
    /// limit, for a read that stops inside an instant keeps up to as many again of it — which drops none,
    /// and picks them itself.</para>
    /// </summary>
    /// <param name="groupBy">Up to <see cref="MaxAggregateKeys"/> keys; none for one group of every matching span.</param>
    /// <param name="spanLimit">The most spans selected, from the newest: 1 to <see cref="MaxAggregateSpans"/> (taken into that range).</param>
    /// <param name="groupLimit">The most groups returned (at least 1); <see cref="SpanAggregation.GroupsFound"/> says how many there were.</param>
    /// <param name="ct">The host's end, asked by the scan at every span of a service the filter can select. Cancelled, the read
    /// throws <see cref="OperationCanceledException"/> and answers nothing. A caller's own time is
    /// <see cref="SpanScanLimits.Stop"/> — the overload with limits.</param>
    /// <exception cref="TraceQLException">A regular expression of the filter ran past its clock on one
    /// value, or the read's matches past its <see cref="TraceQLMatchBudget"/>: the filter's own fault,
    /// in words that name the pattern.</exception>
    public static Task<SpanAggregation> AggregateAsync(
        ITraceProvider              provider,
        SpanPredicate               predicate,
        DateTimeOffset              from,
        DateTimeOffset              to,
        IReadOnlyList<SpanGroupKey> groupBy,
        int                         spanLimit,
        int                         groupLimit,
        CancellationToken           ct) =>
        AggregateAsync(provider, predicate, from, to, groupBy, spanLimit, groupLimit, limits: default, matches: null, ct);

    /// <summary>
    /// The aggregation above, its matches timed against <paramref name="matches"/>: the one budget of a
    /// query read in more than one ask — an alert rule's read asked again after a segment it could not
    /// open — so that the asks match for its <see cref="TraceQLMatchBudget.Limit"/> together, not for that
    /// long each. Null: a budget of this read's own, as above.
    /// </summary>
    /// <exception cref="TraceQLException">As above; the matches past <paramref name="matches"/> — this
    /// read's together with those of the reads that charged it before.</exception>
    public static Task<SpanAggregation> AggregateAsync(
        ITraceProvider              provider,
        SpanPredicate               predicate,
        DateTimeOffset              from,
        DateTimeOffset              to,
        IReadOnlyList<SpanGroupKey> groupBy,
        int                         spanLimit,
        int                         groupLimit,
        TraceQLMatchBudget?         matches,
        CancellationToken           ct) =>
        AggregateAsync(provider, predicate, from, to, groupBy, spanLimit, groupLimit, limits: default, matches, ct);

    /// <summary>
    /// The same, bounded beside its limit by <paramref name="limits"/>: the most spans its filter is asked
    /// about (<see cref="AggregateBudget"/> when 0 or less) and a SOFT stop — a caller's own time. Cancelled, the
    /// read stops and answers what it read: the groups of <c>(StopFloorNano, to]</c>, with
    /// <see cref="SpanAggregation.StopCause"/> <see cref="SpanScanStop.Time"/>; cancelled before it starts, it
    /// answers no group and the floor at the window's top — not an exception — and, as any read, what the
    /// store already knows it cannot read in the window (<see cref="SpanAggregation.Unreadable"/>).
    /// </summary>
    /// <exception cref="TraceQLException">As for the overload without limits.</exception>
    public static Task<SpanAggregation> AggregateAsync(
        ITraceProvider              provider,
        SpanPredicate               predicate,
        DateTimeOffset              from,
        DateTimeOffset              to,
        IReadOnlyList<SpanGroupKey> groupBy,
        int                         spanLimit,
        int                         groupLimit,
        SpanScanLimits              limits,
        CancellationToken           ct) =>
        AggregateAsync(provider, predicate, from, to, groupBy, spanLimit, groupLimit, limits, matches: null, ct);

    /// <summary>
    /// The two above in one: bounded by <paramref name="limits"/>, its matches timed against
    /// <paramref name="matches"/> — null, a budget of this read's own.
    /// </summary>
    /// <exception cref="TraceQLException">As for the overload with <paramref name="matches"/>.</exception>
    public static async Task<SpanAggregation> AggregateAsync(
        ITraceProvider              provider,
        SpanPredicate               predicate,
        DateTimeOffset              from,
        DateTimeOffset              to,
        IReadOnlyList<SpanGroupKey> groupBy,
        int                         spanLimit,
        int                         groupLimit,
        SpanScanLimits              limits,
        TraceQLMatchBudget?         matches,
        CancellationToken           ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(groupBy);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(groupBy.Count, MaxAggregateKeys);
        ArgumentOutOfRangeException.ThrowIfLessThan(groupLimit, 1);
        spanLimit = Math.Clamp(spanLimit, 1, MaxAggregateSpans);

        // The host's end comes before the caller's own time: both up, the read answers nothing. A caller's time
        // up before the read began is the scan's to answer — nothing read, the floor at the window's top, and
        // what the store already knows it cannot read there, as a read part-way says it: answered here, it said
        // the window was readable whatever the store knew. The host's end alone is asked at every span.
        if (limits.Stop.IsCancellationRequested) ct.ThrowIfCancellationRequested();
        long toNano = SpanScan.NanosOf(to);

        var folder    = new SpanGroupFolder(groupBy);
        var scanFloor = new SpanScanFloor();
        var scan      = new SpanScan
        {
            FromNano       = SpanScan.NanosOf(from),
            ToNano         = toNano,
            Predicate      = predicate,
            Limit          = spanLimit,
            Budget         = limits.Budget > 0 ? limits.Budget : AggregateBudget,
            Stop           = limits.Stop,
            // The filter reads its attributes inside the scan; of a span handed over only the keys are.
            AttributesRead = SpanAttributeKeys.Of([.. groupBy.Where(static k => k.Field == SpanGroupField.Attribute).Select(static k => k.Attribute!)]),
            // A budget shared with the query's other asks; none — the scan makes one of its own.
            Evaluator      = matches is null ? null : new SpanPredicateEvaluator(predicate, matches),
        };
        int matched = 0;
        try
        {
            await foreach (var s in provider.ScanSpansAsync(scan, scanFloor, ct).ConfigureAwait(false))
            {
                matched++;
                folder.Add(s);
            }
        }
        finally
        {
            folder.Dispose();
        }
        ct.ThrowIfCancellationRequested();

        return new SpanAggregation(
            folder.Largest(groupLimit), folder.GroupCount, (int)Math.Min(int.MaxValue, scanFloor.Examined), matched,
            scanFloor.FloorNano, scanFloor.Unreadable,
            scanFloor.StopFloorNano, scanFloor.StopCause, scanFloor.RetryAboveNano, scanFloor.StoppedBy,
            scanFloor.UnreadableAboveNano)
        {
            InstantCut = scanFloor.InstantCut,
        };
    }
}

/// <summary>
/// One <see cref="TraceQLExecutor.AggregateAsync"/>'s groups: each span's key written into one buffer
/// of the call, looked up without a string, and a group made only for a key not met before.
///
/// <para><b>The composite key.</b> Each part is written as its kind — <c>V</c>, <c>A</c> (absent),
/// <c>C</c> (complex) or <c>L</c> (a value longer than <see cref="SpanKeyPart.MaxPartLength"/>, kept
/// shortened) — and a value's length before its text, so no value can reach into the next part,
/// whatever characters it holds; and a value that reads like another's shortened form is still a
/// group of its own.</para>
/// </summary>
internal sealed class SpanGroupFolder : IDisposable
{
    private readonly SpanGroupKey[] _keys;
    /// <summary>The attribute keys among <see cref="_keys"/>, as UTF-8, for one walk of a span's map.</summary>
    private readonly byte[][] _attrKeys;
    /// <summary>For each of <see cref="_keys"/>, its place in <see cref="_attrKeys"/>; -1 for a field.</summary>
    private readonly int[] _attrRank;
    private readonly SpanAttrValue[] _slots;
    /// <summary>
    /// Each spelling of a service met, to the spelling its groups are keyed by — the first met in any
    /// case, as the engine compares a service (<see cref="StringComparer.OrdinalIgnoreCase"/>). Null when
    /// no key is the service.
    /// </summary>
    private readonly Dictionary<string, string>? _serviceKeyedAs;
    /// <summary>For each spelling groups are keyed by, the least spelling of that service met, in ordinal order: the name they are given.</summary>
    private readonly Dictionary<string, string>? _serviceNamedAs;
    private readonly Dictionary<string, SpanGroupStats> _groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SpanGroupStats>.AlternateLookup<ReadOnlySpan<char>> _lookup;
    private char[] _buf = LargeArrayPool<char>.Shared.Rent(256);
    private int _len;

    public SpanGroupFolder(IReadOnlyList<SpanGroupKey> keys)
    {
        _keys     = [.. keys];
        _attrRank = new int[_keys.Length];
        var attrs = new List<byte[]>(_keys.Length);
        for (int i = 0; i < _keys.Length; i++)
        {
            if (_keys[i].Field == SpanGroupField.Attribute)
            {
                _attrRank[i] = attrs.Count;
                attrs.Add(System.Text.Encoding.UTF8.GetBytes(_keys[i].Attribute!));
            }
            else _attrRank[i] = -1;
        }
        _attrKeys = [.. attrs];
        _slots    = new SpanAttrValue[_attrKeys.Length];
        _lookup   = _groups.GetAlternateLookup<ReadOnlySpan<char>>();
        if (Array.Exists(_keys, static k => k.Field == SpanGroupField.Service))
        {
            _serviceKeyedAs = new(StringComparer.OrdinalIgnoreCase);
            _serviceNamedAs = new(StringComparer.Ordinal);
        }
    }

    public int GroupCount => _groups.Count;

    public void Add(SpanRecord s)
    {
        _len = 0;
        bool walked = ReadAttributes(s);
        int shortened = 0;   // a bit per part kept shortened (MaxAggregateKeys of them)
        for (int i = 0; i < _keys.Length; i++)
        {
            int at = _len;
            WritePart(s, i, walked);
            if (ShortenPart(at, fold: _keys[i].Field == SpanGroupField.Service)) shortened |= 1 << i;
        }

        var composite = _buf.AsSpan(0, _len);
        if (!_lookup.TryGetValue(composite, out var g))
        {
            g = new SpanGroupStats(Parts()) { WholeServices = WholeServices(s, shortened) };
            _groups.Add(new string(composite), g);
        }

        g.Count++;
        if (s.Status == SpanStatusCode.Error) g.Errors++;
        long d = s.DurationNanos;
        g.Buckets[HistogramBuckets.IndexOf(d)]++;
        if (d > g.MaxDurationNanos) g.MaxDurationNanos = d;
        if (d < g.MinDurationNanos) g.MinDurationNanos = d;
        g.TotalDurationNanos += d;
    }

    /// <summary>
    /// For a new group whose service part is kept shortened, the spelling the part is keyed by, whole —
    /// what <see cref="NameServices"/> names it from. Null when no service part is shortened.
    /// </summary>
    private string?[]? WholeServices(SpanRecord s, int shortened)
    {
        if (shortened == 0 || _serviceKeyedAs is null) return null;
        string?[]? whole = null;
        for (int i = 0; i < _keys.Length; i++)
            if ((shortened & (1 << i)) != 0 && _keys[i].Field == SpanGroupField.Service)
                (whole ??= new string?[_keys.Length])[i] = _serviceKeyedAs[s.ServiceName];
        return whole;
    }

    /// <summary>The <paramref name="limit"/> groups with the most spans, ties by key, each service part named by <see cref="_serviceNamedAs"/>.</summary>
    public IReadOnlyList<SpanGroupStats> Largest(int limit)
    {
        var all = new List<KeyValuePair<string, SpanGroupStats>>(_groups);
        all.Sort(static (a, b) =>
        {
            int byCount = b.Value.Count.CompareTo(a.Value.Count);
            return byCount != 0 ? byCount : string.CompareOrdinal(a.Key, b.Key);
        });
        int n = Math.Min(limit, all.Count);
        var result = new SpanGroupStats[n];
        for (int i = 0; i < n; i++)
        {
            var g = all[i].Value;
            if (_serviceNamedAs is not null) NameServices(g);
            result[i] = g;
        }
        return result;
    }

    /// <summary>A group's service parts, keyed by the first spelling met, renamed to the least one met.</summary>
    private void NameServices(SpanGroupStats g)
    {
        for (int k = 0; k < _keys.Length; k++)
        {
            if (_keys[k].Field != SpanGroupField.Service || g.Key[k] is not { Kind: SpanKeyKind.Value, Text: { } text } part) continue;
            string keyed = part.Shortened ? g.WholeServices![k]! : text;
            if (!_serviceNamedAs!.TryGetValue(keyed, out var name) || string.Equals(name, keyed, StringComparison.Ordinal)) continue;
            // A shortened name is shortened again from the name it is given: the hash, of the whole in upper
            // case, is the same for every spelling of the group.
            g.Rename(k, part.Shortened ? SpanKeyPart.ShortenedText(name, part.Hash!) : name);
        }
    }

    public void Dispose()
    {
        if (_buf.Length == 0) return;
        LargeArrayPool<char>.Shared.Return(_buf);
        _buf = [];
    }

    // ── Reading a span's key ─────────────────────────────────────────────────────

    /// <summary>
    /// Every attribute the keys name, in one walk of the span's blob. False when the span has no blob
    /// — a record built from a dictionary — or the map would not read whole: the parts then ask one
    /// key at a time (<see cref="AttributePart"/>).
    /// </summary>
    private bool ReadAttributes(SpanRecord s)
    {
        if (_attrKeys.Length == 0 || s.AttributesBytes.IsEmpty) return false;
        Array.Clear(_slots);
        return SpanAttributeBlob.TryFindValues(s.AttributesBytes, _attrKeys, _slots, out _);
    }

    private void WritePart(SpanRecord s, int i, bool walked)
    {
        switch (_keys[i].Field)
        {
            case SpanGroupField.Service: WriteValue(KeyedService(s.ServiceName)); break;
            case SpanGroupField.Name:    WriteValue(s.Name);        break;
            case SpanGroupField.Kind:    WriteValue(KindText(s.Kind));     break;
            case SpanGroupField.Status:  WriteValue(StatusText(s.Status)); break;
            case SpanGroupField.HttpStatus:
                // 0 is "not extracted" (SpanRecord.HttpStatusCode): absent, as HttpStatusCodePredicate reads it.
                if (s.HttpStatusCode == 0) WriteMarker('A');
                else WriteInteger(s.HttpStatusCode);
                break;
            default:
                AttributePart(s, i, walked);
                break;
        }
    }

    /// <summary>
    /// The spelling a span's service is keyed by — the first met of it in any case — noting a spelling
    /// that would name its groups before the one they have. Nothing is allocated for a spelling met
    /// before: the lookups take the span's own string.
    /// </summary>
    private string KeyedService(string service)
    {
        if (!_serviceKeyedAs!.TryGetValue(service, out var keyed))
        {
            _serviceKeyedAs.Add(service, service);
            _serviceNamedAs![service] = service;
            return service;
        }
        if (!string.Equals(service, keyed, StringComparison.Ordinal)
            && string.CompareOrdinal(service, _serviceNamedAs![keyed]) < 0)
            _serviceNamedAs[keyed] = service;
        return keyed;
    }

    private void AttributePart(SpanRecord s, int i, bool walked)
    {
        int rank = _attrRank[i];
        if (walked)
        {
            WriteAttribute(in _slots[rank]);   // TryFindValues kept each slot's kind: Missing, Null, Other or a value
            return;
        }

        if (!s.AttributesBytes.IsEmpty)
        {
            // The map would not read whole: this key alone, as the evaluator then asks it. Not
            // found and unreadable are one answer — absent.
            if (SpanAttributeBlob.TryFind(s.AttributesBytes, _attrKeys[rank], out var v)) WriteAttribute(in v);
            else WriteMarker('A');
            return;
        }

        // A record built from a dictionary — a fixture, the v2 migration — read as a flush would store
        // it, the way AttributePredicate.CompareAttr(object) reads one.
        if (s.Attributes is not { } attrs || !attrs.TryGetValue(_keys[i].Attribute!, out var raw) || raw is null)
        {
            WriteMarker('A');
            return;
        }
        switch (raw)
        {
            case string str: WriteValue(str); break;
            case bool b:     WriteValue(b ? bool.TrueString : bool.FalseString); break;
            case long l:     WriteInteger(l);  break;
            case int n:      WriteInteger(n);  break;
            case short sh:   WriteInteger(sh); break;
            case byte by:    WriteInteger(by); break;
            case double d:   WriteFloat(d);    break;
            case float f:    WriteFloat(f);    break;
            // An array, a map, bytes: complex, as they read back after a flush.
            case System.Collections.IEnumerable: WriteMarker('C'); break;
            default:         WriteValue(SpanAttributeBlob.InvariantText(raw)); break;
        }
    }

    private void WriteAttribute(in SpanAttrValue v)
    {
        switch (v.Kind)
        {
            case SpanAttrKind.Utf8String:
            {
                var utf8 = v.Utf8.Span;
                int at = BeginValue(utf8.Length);   // UTF-8 never decodes to more chars than it has bytes
                int n  = System.Text.Encoding.UTF8.GetChars(utf8, _buf.AsSpan(at));
                EndValue(at, n);
                break;
            }
            case SpanAttrKind.Integer: WriteInteger(v.Integer); break;
            case SpanAttrKind.Float:   WriteFloat(v.Float);     break;
            case SpanAttrKind.Boolean: WriteValue(v.Boolean ? bool.TrueString : bool.FalseString); break;
            case SpanAttrKind.Other:   WriteMarker('C'); break;
            default:                   WriteMarker('A'); break;   // Missing, Null
        }
    }

    // ── A long part ──────────────────────────────────────────────────────────────

    /// <summary>
    /// A value part written at <paramref name="at"/> longer than <see cref="SpanKeyPart.MaxPartLength"/>, kept
    /// as its shortened form (<see cref="SpanKeyPart.ShortenedText"/>) under the kind <c>L</c> — the group of the
    /// whole value, its prefix and the hash of the whole, never its megabytes. True when it was shortened.
    /// </summary>
    private bool ShortenPart(int at, bool fold)
    {
        if (_buf[at] != 'V') return false;
        int n = (_buf[at + 1] << 16) | _buf[at + 2];
        if (n <= SpanKeyPart.MaxPartLength) return false;

        var whole = _buf.AsSpan(at + 3, n);
        Span<char> hash = stackalloc char[16];
        SpanKeyPart.HashOf(whole, fold, hash);

        // The shortened form is shorter than the whole: it is written over it, where the whole was.
        int cut = SpanKeyPart.CutAt(whole);
        var tail = _buf.AsSpan(at + 3 + cut);
        SpanKeyPart.Ellipsis.CopyTo(tail);
        hash.CopyTo(tail[SpanKeyPart.Ellipsis.Length..]);
        int m = cut + SpanKeyPart.Ellipsis.Length + hash.Length;
        _buf[at]     = 'L';
        _buf[at + 1] = (char)(m >> 16);
        _buf[at + 2] = (char)(m & 0xFFFF);
        _len = at + 3 + m;
        return true;
    }

    // ── The buffer ───────────────────────────────────────────────────────────────

    private void WriteMarker(char kind)
    {
        Ensure(1);
        _buf[_len++] = kind;
    }

    private void WriteValue(string text)
    {
        int at = BeginValue(text.Length);
        text.AsSpan().CopyTo(_buf.AsSpan(at));
        EndValue(at, text.Length);
    }

    /// <summary>The integer's text, as <c>AttributePredicate</c> formats it: invariant, default format.</summary>
    private void WriteInteger(long value)
    {
        int at = BeginValue(20);
        value.TryFormat(_buf.AsSpan(at), out int n, default, CultureInfo.InvariantCulture);
        EndValue(at, n);
    }

    /// <summary>
    /// The number's text, as <c>AttributePredicate</c> formats it: invariant, shortest round-trip.
    /// 32 chars always hold it — the longest is 24 (<c>-1.7976931348623157E+308</c>) — so the format
    /// cannot run out of room, and there is no road for one that did.
    /// </summary>
    private void WriteFloat(double value)
    {
        int at = BeginValue(32);
        value.TryFormat(_buf.AsSpan(at), out int n, default, CultureInfo.InvariantCulture);
        EndValue(at, n);
    }

    /// <summary>Opens a value part with room for <paramref name="maxChars"/>; gives where its text goes.</summary>
    private int BeginValue(int maxChars)
    {
        Ensure(3 + maxChars);
        _buf[_len] = 'V';
        return _len + 3;
    }

    /// <summary>Closes a value part: its length (two chars) before its <paramref name="n"/> chars of text.</summary>
    private void EndValue(int at, int n)
    {
        _buf[at - 2] = (char)(n >> 16);
        _buf[at - 1] = (char)(n & 0xFFFF);
        _len = at + n;
    }

    private void Ensure(int more)
    {
        if (_len + more <= _buf.Length) return;
        var bigger = LargeArrayPool<char>.Shared.Rent(Math.Max(_buf.Length * 2, _len + more));
        _buf.AsSpan(0, _len).CopyTo(bigger);
        LargeArrayPool<char>.Shared.Return(_buf);
        _buf = bigger;
    }

    /// <summary>The parts of the key just written — read back from the buffer, once per new group.</summary>
    private SpanKeyPart[] Parts()
    {
        var parts = new SpanKeyPart[_keys.Length];
        int p = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            char kind = _buf[p++];
            if (kind is not ('V' or 'L'))
            {
                parts[i] = new SpanKeyPart(kind == 'C' ? SpanKeyKind.Complex : SpanKeyKind.Absent, null);
                continue;
            }
            int n = (_buf[p] << 16) | _buf[p + 1];
            p += 2;
            var text = new string(_buf, p, n);
            parts[i] = kind == 'V'
                ? new SpanKeyPart(SpanKeyKind.Value, text)
                : new SpanKeyPart(SpanKeyKind.Value, text) { Shortened = true, Hash = text[^16..] };
            p += n;
        }
        return parts;
    }

    private static string KindText(SpanKind kind) => kind switch
    {
        SpanKind.Internal => "internal",
        SpanKind.Server   => "server",
        SpanKind.Client   => "client",
        SpanKind.Producer => "producer",
        SpanKind.Consumer => "consumer",
        _                 => "unspecified",
    };

    private static string StatusText(SpanStatusCode status) => status switch
    {
        SpanStatusCode.Ok    => "ok",
        SpanStatusCode.Error => "error",
        _                    => "unset",
    };
}

/// <summary>What a span aggregation groups by: a field of the span, or one of its attributes.</summary>
public enum SpanGroupField : byte
{
    /// <summary>The span's service, <see cref="SpanRecord.ServiceName"/>.</summary>
    Service,
    /// <summary>The span's name, <see cref="SpanRecord.Name"/>.</summary>
    Name,
    /// <summary>The span's kind, in TraceQL's spelling: <c>server</c>, <c>client</c>, …</summary>
    Kind,
    /// <summary>The span's status, in TraceQL's spelling: <c>unset</c>, <c>ok</c>, <c>error</c>.</summary>
    Status,
    /// <summary>The promoted HTTP status code — the field <c>{ .http.status_code = 500 }</c> compares.</summary>
    HttpStatus,
    /// <summary>One attribute, by its key as stored: <see cref="SpanGroupKey.Attribute"/>.</summary>
    Attribute,
}

/// <summary>
/// One key of a span aggregation, named as TraceQL names it — so a group key and a filter that
/// mention the same thing read the same field of the span.
/// </summary>
public sealed class SpanGroupKey
{
    public SpanGroupField Field     { get; }
    /// <summary>The attribute's key as stored — <c>http.route</c> — when <see cref="Field"/> is <see cref="SpanGroupField.Attribute"/>; null otherwise.</summary>
    public string?        Attribute { get; }
    /// <summary>The key as it was written: <c>service</c>, <c>.http.route</c>.</summary>
    public string         Text      { get; }

    private SpanGroupKey(SpanGroupField field, string? attribute, string text)
    {
        Field = field; Attribute = attribute; Text = text;
    }

    /// <summary>
    /// Reads one key with the TraceQL lexer — one token, and nothing after it — and names it as the
    /// parser names the same word in a filter (<see cref="TraceQLParser"/>):
    /// <list type="bullet">
    /// <item><c>service</c>, <c>service.name</c> → <see cref="SpanGroupField.Service"/>; <c>name</c>,
    /// <c>span.name</c> → <see cref="SpanGroupField.Name"/>; <c>kind</c>, <c>span.kind</c> →
    /// <see cref="SpanGroupField.Kind"/>; <c>status</c> → <see cref="SpanGroupField.Status"/> — in any case,
    /// as the parser reads an intrinsic;</item>
    /// <item><c>.http.status_code</c>, <c>.http.response.status_code</c> → <see cref="SpanGroupField.HttpStatus"/>,
    /// the promoted field the filter compares for them;</item>
    /// <item><c>.key</c>, or any other bare word → <see cref="SpanGroupField.Attribute"/>: the parser reads an
    /// unknown intrinsic as an attribute, and so does this;</item>
    /// <item><c>duration</c> is refused: it is what a measure reads, not a group; and so are the span's events and the text of its
    /// status, which only a filter asks for.</item>
    /// </list>
    /// </summary>
    /// <exception cref="TraceQLException">The text is not one key.</exception>
    public static SpanGroupKey Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string trimmed = text.Trim();
        if (trimmed.Length == 0) throw new TraceQLException("A group key is empty.");
        if (trimmed.Length > TraceQLParser.MaxQueryChars)
            throw new TraceQLException($"A group key is {trimmed.Length} characters; the limit is {TraceQLParser.MaxQueryChars}");

        var tokens = TraceQLLexer.Tokenize(trimmed.AsSpan());
        if (tokens.Count != 2 || tokens[1].Kind != TokenKind.Eof || tokens[0].Kind is not (TokenKind.Attr or TokenKind.Ident))
            throw new TraceQLException(
                $"'{trimmed}' is not one key to group by: write a field — service, name, kind, status — or an attribute, as in .http.route.");

        var token = tokens[0];
        if (token.Kind == TokenKind.Attr)
        {
            if (token.Text.Length == 0) throw new TraceQLException("'.' alone names no attribute: write its key, as in .http.route.");
            return token.Text is "http.status_code" or "http.response.status_code"
                ? new SpanGroupKey(SpanGroupField.HttpStatus, null, trimmed)
                : new SpanGroupKey(SpanGroupField.Attribute, token.Text, trimmed);
        }

        if (TraceQLParser.TryReadMoreField(token.Text, out _, out _))
            throw new TraceQLException($"Spans are not grouped by '{trimmed}': a filter can ask for it, and a key is a field or an attribute of the span.");

        return token.Text.ToLowerInvariant() switch
        {
            "service" or "service.name" => new SpanGroupKey(SpanGroupField.Service, null, trimmed),
            "name" or "span.name"       => new SpanGroupKey(SpanGroupField.Name, null, trimmed),
            "kind" or "span.kind"       => new SpanGroupKey(SpanGroupField.Kind, null, trimmed),
            "status"                    => new SpanGroupKey(SpanGroupField.Status, null, trimmed),
            "duration"                  => throw new TraceQLException(
                "A span's duration is what a measure reads — p95, max, avg — not a key to group by."),
            _                           => new SpanGroupKey(SpanGroupField.Attribute, token.Text, trimmed),
        };
    }

    public override string ToString() => Text;
}

/// <summary>What a part of a group's key holds.</summary>
public enum SpanKeyKind : byte
{
    /// <summary>
    /// A value, as text: a string attribute as stored; a number, a boolean or any other scalar as
    /// <c>SpanAttributeBlob.InvariantText</c> gives it — the text a TraceQL filter compares; a kind
    /// or a status in TraceQL's spelling (<c>server</c>, <c>error</c>); the HTTP status as digits.
    /// </summary>
    Value,
    /// <summary>The span has no such attribute, or it is nil, or it has no HTTP status. The text is null.</summary>
    Absent,
    /// <summary>An array, a map or a binary value. The text is null — never the content.</summary>
    Complex,
}

/// <summary>One part of a group's key: what the span held for one <see cref="SpanGroupKey"/>.</summary>
public readonly record struct SpanKeyPart(SpanKeyKind Kind, string? Text)
{
    /// <summary>The longest value a part keeps whole; a longer one is kept <see cref="Shortened"/>.</summary>
    public const int MaxPartLength = 1_024;

    /// <summary>The characters of a longer value a part keeps, before the hash of the whole (one fewer where the cut would split a surrogate pair).</summary>
    public const int KeptPrefixLength = 1_000;

    /// <summary>
    /// The value was longer than <see cref="MaxPartLength"/>: <see cref="Text"/> is its first
    /// <see cref="KeptPrefixLength"/> characters, <c>"… #"</c> and <see cref="Hash"/>. Spans whose whole values
    /// are equal are one group; two values that share their prefix are two.
    /// </summary>
    public bool Shortened { get; init; }

    /// <summary>
    /// With <see cref="Shortened"/>: 16 lower-case hex digits of the SHA-256 of the WHOLE value's UTF-8 — of the
    /// whole in upper case (<see cref="string.ToUpperInvariant()"/>) for a service, as a service is one group
    /// in any case — the hash an alert's group cuts its own key by. Null otherwise.
    ///
    /// <para>The upper case is the host ICU's, while the services a read keys apart are told apart by the
    /// engine's own comparison (<see cref="StringComparer.OrdinalIgnoreCase"/>), and the two part on a rare few
    /// letters: the long ſ upper-cases to S, which the comparison keeps apart from s, so two services longer
    /// than <see cref="MaxPartLength"/> that differ past their first <see cref="KeptPrefixLength"/> characters
    /// only by ſ and s are one group here; and on a host whose ICU lacks a mapping the comparison's table has —
    /// a few recent letters — a long service's hash could change with the spelling a read meets first.</para>
    /// </summary>
    public string? Hash { get; init; }

    internal const string Ellipsis = "… #";

    /// <summary>Where a long value is cut: <see cref="KeptPrefixLength"/>, or one before it so as not to split a surrogate pair.</summary>
    internal static int CutAt(ReadOnlySpan<char> whole) =>
        char.IsHighSurrogate(whole[KeptPrefixLength - 1]) ? KeptPrefixLength - 1 : KeptPrefixLength;

    /// <summary>The shortened text of <paramref name="whole"/> with its <paramref name="hash"/>.</summary>
    internal static string ShortenedText(string whole, string hash) =>
        string.Concat(whole.AsSpan(0, CutAt(whole)), Ellipsis, hash);

    /// <summary><see cref="Hash"/> of <paramref name="whole"/> into <paramref name="hex"/> (16 chars) — on pooled buffers, nothing kept.</summary>
    internal static void HashOf(ReadOnlySpan<char> whole, bool fold, Span<char> hex)
    {
        char[]? upper = null;
        byte[]  utf8  = LargeArrayPool<byte>.Shared.Rent(System.Text.Encoding.UTF8.GetMaxByteCount(whole.Length));
        try
        {
            ReadOnlySpan<char> text = whole;
            if (fold)
            {
                upper = LargeArrayPool<char>.Shared.Rent(whole.Length);
                int u = whole.ToUpperInvariant(upper);
                text  = upper.AsSpan(0, u);
            }
            int n = System.Text.Encoding.UTF8.GetBytes(text, utf8);
            Span<byte> sha = stackalloc byte[32];
            SHA256.HashData(utf8.AsSpan(0, n), sha);
            Convert.TryToHexStringLower(sha[..8], hex, out _);
        }
        finally
        {
            LargeArrayPool<byte>.Shared.Return(utf8);
            if (upper is not null) LargeArrayPool<char>.Shared.Return(upper);
        }
    }
}

/// <summary>One group of a span aggregation: its key and the matching spans' figures.</summary>
public sealed class SpanGroupStats
{
    private readonly SpanKeyPart[] _key;

    internal SpanGroupStats(SpanKeyPart[] key) => _key = key;

    /// <summary>
    /// One part per group key, in the keys' order; empty when the aggregation has no keys. A service
    /// part is the least of the service's spellings met, in ordinal order (<see cref="TraceQLExecutor.AggregateAsync"/>).
    /// </summary>
    public IReadOnlyList<SpanKeyPart> Key => _key;

    internal void Rename(int part, string text) => _key[part] = _key[part] with { Text = text };

    /// <summary>For a service part kept shortened, the spelling its group was keyed by, whole — what it is named from.</summary>
    internal string?[]? WholeServices { get; init; }

    /// <summary>The matching spans of the group.</summary>
    public long   Count              { get; internal set; }

    /// <summary>Of them, the spans whose status is error.</summary>
    public long   Errors             { get; internal set; }

    /// <summary>
    /// Their durations, counted in the <see cref="HistogramBuckets"/> buckets (<see cref="HistogramBuckets.Count"/>
    /// of them): <c>HistogramBuckets.Percentile(Buckets, 0.95, MinDurationNanos, MaxDurationNanos)</c> is the
    /// group's p95 in ms, read as the Latency tab and the per-service statistics read theirs.
    /// </summary>
    public uint[] Buckets            { get; } = new uint[HistogramBuckets.Count];

    /// <summary>The shortest of them, exactly.</summary>
    public long   MinDurationNanos   { get; internal set; } = long.MaxValue;

    /// <summary>The longest of them, exactly.</summary>
    public long   MaxDurationNanos   { get; internal set; }

    /// <summary>Their durations summed — <c>TotalDurationNanos / Count</c> is the mean.</summary>
    public double TotalDurationNanos { get; internal set; }
}

/// <summary>
/// A span aggregation's answer: the groups, and how much of the window it speaks for.
/// </summary>
public sealed class SpanAggregation
{
    internal SpanAggregation(
        IReadOnlyList<SpanGroupStats> groups, int groupsFound, int spansExamined, int spansMatched,
        long scanFloorNano, bool unreadable,
        long stopFloorNano, SpanScanStop stopCause, long? retryAboveNano, SpanScanStop stoppedBy, long? unreadableAboveNano)
    {
        Groups = groups; GroupsFound = groupsFound; SpansExamined = spansExamined; SpansMatched = spansMatched;
        ScanFloorNano = scanFloorNano; Unreadable = unreadable;
        StopFloorNano = stopFloorNano; StopCause = stopCause; RetryAboveNano = retryAboveNano; StoppedBy = stoppedBy;
        UnreadableAboveNano = unreadableAboveNano;
    }

    /// <summary>The largest groups by count, first — ties by key, ordinal — at most the group limit asked for.</summary>
    public IReadOnlyList<SpanGroupStats> Groups { get; }

    /// <summary>The distinct groups among the matching spans: <c>GroupsFound - Groups.Count</c> were dropped by the group limit.</summary>
    public int  GroupsFound   { get; }

    /// <summary>
    /// The spans the read asked its filter about (<see cref="SpanScanFloor.Examined"/>): in the window, of a service
    /// the filter could select, let through by its hints — status, HTTP status code, duration, a root — whatever
    /// the filter answered: what its budget counts. None of a page whose index rules it out.
    /// </summary>
    public int  SpansExamined { get; }

    /// <summary>
    /// The spans the predicate selected and the read folded — those of the dropped groups included: every
    /// selected span of <c>(StopFloorNano, to]</c>, and, when <see cref="InstantCut"/>, part of the instant at
    /// <see cref="StopFloorNano"/>. At <see cref="StopCause"/> <see cref="SpanScanStop.Limit"/>, the N of "the newest N".
    /// </summary>
    public int  SpansMatched  { get; }

    /// <summary>
    /// EXCLUSIVE: every matching span that starts in <c>(ScanFloorNano, to]</c> was read — the highest of
    /// <see cref="StopFloorNano"/> and <see cref="RetryAboveNano"/>. <c>long.MinValue</c>: the whole window —
    /// exactly when <see cref="Truncated"/> is false. From <see cref="SpanScanFloor"/>, as
    /// <see cref="TraceQueryPage.ScanFloorNano"/> is.
    /// </summary>
    public long ScanFloorNano { get; }

    /// <summary>The read did not speak for the whole window: it stopped (<see cref="StopCause"/>), or a segment did not open (<see cref="RetryAboveNano"/>).</summary>
    public bool Truncated => ScanFloorNano != long.MinValue;

    /// <summary>The window overlaps data the store could not read, as <see cref="TraceListPage.Unreadable"/>.</summary>
    public bool Unreadable    { get; }

    /// <summary>
    /// Where the read's OWN stop left it, exclusive: its limit, its budget or its time (<see cref="StopCause"/>).
    /// <c>long.MinValue</c>: it read to the window's bottom — but for <see cref="RetryAboveNano"/>.
    /// </summary>
    public long StopFloorNano { get; }

    /// <summary>
    /// What set <see cref="StopFloorNano"/>: <see cref="SpanScanStop.Limit"/> — the groups are of the newest
    /// <see cref="SpansMatched"/> matching spans; <see cref="SpanScanStop.Budget"/> or <see cref="SpanScanStop.Time"/>
    /// — of every matching span above the floor; <see cref="SpanScanStop.None"/> — of the whole window.
    /// </summary>
    public SpanScanStop StopCause { get; }

    /// <summary>The top of the highest segment that did not open right now: ask again. It outlives any stop.</summary>
    public long? RetryAboveNano { get; }

    /// <summary>What set <see cref="ScanFloorNano"/>, the highest floor (<see cref="SpanScanFloor.StoppedBy"/>).</summary>
    public SpanScanStop StoppedBy { get; }

    /// <summary>The top of the highest place in the window the store cannot read at all; it holds no floor (<see cref="SpanScanFloor.UnreadableAboveNano"/>).</summary>
    public long? UnreadableAboveNano { get; }

    /// <summary>
    /// The instant at <see cref="StopFloorNano"/> was cut (<see cref="SpanScanFloor.InstantCut"/>): more of its spans
    /// were selected than the read keeps, and part of it is in the groups. <see cref="StopCause"/> is then
    /// <see cref="SpanScanStop.Limit"/> — a sample, as any read the limit stopped.
    /// </summary>
    public bool InstantCut { get; init; }
}
