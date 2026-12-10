using System.Buffers;
using System.Globalization;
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

    /// <summary>The most keys one <see cref="AggregateAsync"/> groups by.</summary>
    public const int MaxAggregateKeys = 4;

    /// <summary>
    /// The window's spans that <paramref name="predicate"/> selects, by group: each group's count,
    /// errors, duration histogram, longest and summed duration.
    ///
    /// <para><b>The road <see cref="ExecuteAsync(ITraceProvider, SpanPredicate, DateTimeOffset, DateTimeOffset, int, CancellationToken)"/>
    /// takes, without its list.</b> The predicate's hints (<see cref="ExtractHints"/>) narrow
    /// <see cref="ITraceProvider.SearchSpansAsync"/>, which hands over the window's newest
    /// <paramref name="spanLimit"/> spans and says where it stopped (<see cref="SpanScanFloor"/>);
    /// a <see cref="SpanPredicateEvaluator"/> keeps only the spans it answers TRUE for — unknown is
    /// no match — and each is folded into its group as it arrives.</para>
    ///
    /// <para><b>Read from the bytes.</b> The attributes a key names are read out of the span's
    /// attribute blob, all of them in one walk (<see cref="SpanAttributeBlob.TryFindValues"/>, the last
    /// copy of a key winning), and the dictionary is never built; a map that will not read whole is
    /// asked key by key (<see cref="SpanAttributeBlob.TryFind"/>), as the evaluator asks it. A key's text
    /// is the text a filter compares: a string as stored, a number and a boolean as
    /// <c>AttributePredicate</c> formats them (<see cref="SpanAttributeBlob.InvariantText"/>). Nothing is
    /// allocated per span but a new group.</para>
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
    /// smaller than the span limit, which drops none, and picks them itself.</para>
    /// </summary>
    /// <param name="groupBy">Up to <see cref="MaxAggregateKeys"/> keys; none for one group of every matching span.</param>
    /// <param name="spanLimit">The most spans read, from the newest: 1 to <see cref="MaxAggregateSpans"/> (taken into that range).</param>
    /// <param name="groupLimit">The most groups returned (at least 1); <see cref="SpanAggregation.GroupsFound"/> says how many there were.</param>
    /// <param name="ct">The caller's time budget, asked between spans as well as by the scan. Cancelled, the
    /// read throws <see cref="OperationCanceledException"/> and answers nothing — not a floor, as a log
    /// count cut short is: a cancelled scan leaves no <see cref="SpanScanFloor"/>, so nothing says how far
    /// down the window it had read.</param>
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
        AggregateAsync(provider, predicate, from, to, groupBy, spanLimit, groupLimit, matches: null, ct);

    /// <summary>
    /// The aggregation above, its matches timed against <paramref name="matches"/>: the one budget of a
    /// query read in more than one ask — an alert rule's read asked again after a segment it could not
    /// open — so that the asks match for its <see cref="TraceQLMatchBudget.Limit"/> together, not for that
    /// long each. Null: a budget of this read's own, as above.
    /// </summary>
    /// <exception cref="TraceQLException">As above; the matches past <paramref name="matches"/> — this
    /// read's together with those of the reads that charged it before.</exception>
    public static async Task<SpanAggregation> AggregateAsync(
        ITraceProvider              provider,
        SpanPredicate               predicate,
        DateTimeOffset              from,
        DateTimeOffset              to,
        IReadOnlyList<SpanGroupKey> groupBy,
        int                         spanLimit,
        int                         groupLimit,
        TraceQLMatchBudget?         matches,
        CancellationToken           ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(groupBy);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(groupBy.Count, MaxAggregateKeys);
        ArgumentOutOfRangeException.ThrowIfLessThan(groupLimit, 1);
        spanLimit = Math.Clamp(spanLimit, 1, MaxAggregateSpans);

        var hints     = ExtractHints(predicate);
        var evaluator = matches is null ? new SpanPredicateEvaluator(predicate) : new SpanPredicateEvaluator(predicate, matches);
        var folder    = new SpanGroupFolder(groupBy);
        var scanFloor = new SpanScanFloor();
        int read = 0, matched = 0;
        try
        {
            await foreach (var s in provider.SearchSpansAsync(
                from, to,
                serviceName      : hints.ServiceName,
                status           : hints.Status,
                minDurationNanos : hints.MinDurationNanos,
                maxDurationNanos : hints.MaxDurationNanos,
                httpStatusCode   : hints.HttpStatusCode,
                limit            : spanLimit,
                attrHints        : hints.AttrHints,
                rootOnly         : hints.RootOnly,
                scanFloor        : scanFloor,
                ct               : ct).ConfigureAwait(false))
            {
                // The caller's budget, asked at every span: a read whose spans are slow to match stops
                // at the next one, not after the last — an alert rule's budget bounds its matching as
                // well as its reading.
                ct.ThrowIfCancellationRequested();
                read++;
                // ONLY TRUE SELECTS, as on every TraceQL road: unknown is no match (#74).
                if (evaluator.Evaluate(s) != true) continue;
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
            folder.Largest(groupLimit), folder.GroupCount, read, matched, scanFloor.FloorNano, scanFloor.Unreadable);
    }
}

/// <summary>
/// One <see cref="TraceQLExecutor.AggregateAsync"/>'s groups: each span's key written into one buffer
/// of the call, looked up without a string, and a group made only for a key not met before.
///
/// <para><b>The composite key.</b> Each part is written as its kind — <c>V</c>, <c>A</c> (absent) or
/// <c>C</c> (complex) — and a value's length before its text, so no value can reach into the next
/// part, whatever characters it holds.</para>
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
    private char[] _buf = ArrayPool<char>.Shared.Rent(256);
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
        for (int i = 0; i < _keys.Length; i++) WritePart(s, i, walked);

        var composite = _buf.AsSpan(0, _len);
        if (!_lookup.TryGetValue(composite, out var g))
        {
            g = new SpanGroupStats(Parts());
            _groups.Add(new string(composite), g);
        }

        g.Count++;
        if (s.Status == SpanStatusCode.Error) g.Errors++;
        long d = s.DurationNanos;
        g.Buckets[HistogramBuckets.IndexOf(d)]++;
        if (d > g.MaxDurationNanos) g.MaxDurationNanos = d;
        g.TotalDurationNanos += d;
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
            if (_keys[k].Field != SpanGroupField.Service || g.Key[k] is not { Kind: SpanKeyKind.Value, Text: { } keyed }) continue;
            if (_serviceNamedAs!.TryGetValue(keyed, out var name) && !string.Equals(name, keyed, StringComparison.Ordinal)) g.Rename(k, name);
        }
    }

    public void Dispose()
    {
        if (_buf.Length == 0) return;
        ArrayPool<char>.Shared.Return(_buf);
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
        var bigger = ArrayPool<char>.Shared.Rent(Math.Max(_buf.Length * 2, _len + more));
        _buf.AsSpan(0, _len).CopyTo(bigger);
        ArrayPool<char>.Shared.Return(_buf);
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
            if (kind != 'V')
            {
                parts[i] = new SpanKeyPart(kind == 'C' ? SpanKeyKind.Complex : SpanKeyKind.Absent, null);
                continue;
            }
            int n = (_buf[p] << 16) | _buf[p + 1];
            p += 2;
            parts[i] = new SpanKeyPart(SpanKeyKind.Value, new string(_buf, p, n));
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
    /// <item><c>duration</c> is refused: it is what a measure reads, not a group.</item>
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
public readonly record struct SpanKeyPart(SpanKeyKind Kind, string? Text);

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

    /// <summary>The matching spans of the group.</summary>
    public long   Count              { get; internal set; }

    /// <summary>Of them, the spans whose status is error.</summary>
    public long   Errors             { get; internal set; }

    /// <summary>
    /// Their durations, counted in the <see cref="HistogramBuckets"/> buckets (<see cref="HistogramBuckets.Count"/>
    /// of them): <c>HistogramBuckets.Percentile(Buckets, 0.95)</c> is the group's p95 in ms, read as the
    /// Latency tab and the per-service statistics read theirs.
    /// </summary>
    public uint[] Buckets            { get; } = new uint[HistogramBuckets.Count];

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
        IReadOnlyList<SpanGroupStats> groups, int groupsFound, int spansRead, int spansMatched,
        long scanFloorNano, bool unreadable)
    {
        Groups = groups; GroupsFound = groupsFound; SpansRead = spansRead; SpansMatched = spansMatched;
        ScanFloorNano = scanFloorNano; Unreadable = unreadable;
    }

    /// <summary>The largest groups by count, first — ties by key, ordinal — at most the group limit asked for.</summary>
    public IReadOnlyList<SpanGroupStats> Groups { get; }

    /// <summary>The distinct groups among the matching spans: <c>GroupsFound - Groups.Count</c> were dropped by the group limit.</summary>
    public int  GroupsFound   { get; }

    /// <summary>The spans the scan handed over, at most the span limit: the N of "by the newest N spans".</summary>
    public int  SpansRead     { get; }

    /// <summary>Of them, the spans the predicate selected — those of the dropped groups included.</summary>
    public int  SpansMatched  { get; }

    /// <summary>
    /// EXCLUSIVE: every matching span that starts in <c>(ScanFloorNano, to]</c> was read.
    /// <c>long.MinValue</c>: the whole window — exactly when <see cref="Truncated"/> is false. From
    /// <see cref="SpanScanFloor"/>, as <see cref="TraceQueryPage.ScanFloorNano"/> is.
    /// </summary>
    public long ScanFloorNano { get; }

    /// <summary>The scan did not read the whole window: the span limit stopped it.</summary>
    public bool Truncated => ScanFloorNano != long.MinValue;

    /// <summary>The window overlaps data the store could not read, as <see cref="TraceListPage.Unreadable"/>.</summary>
    public bool Unreadable    { get; }
}
