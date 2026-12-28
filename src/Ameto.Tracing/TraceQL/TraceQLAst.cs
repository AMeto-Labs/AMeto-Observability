using System.Text.RegularExpressions;

namespace Ameto.Tracing.TraceQL;

public enum TraceQLOp { Eq, Neq, Lt, Lte, Gt, Gte }

/// <summary>
/// Scalar value from a TraceQL literal (string, number, or pre-converted duration nanos).
/// </summary>
public readonly struct TraceQLValue
{
    public readonly string? StringVal;
    public readonly double  Number;
    public readonly bool    IsNumber;
    public readonly bool    IsDuration; // Number holds nanoseconds

    /// <summary>
    /// The value was a bare word, not a quoted string — <c>nil</c> and <c>error</c> rather than
    /// <c>"nil"</c>. Kept apart because <c>{ .foo = nil }</c> asks about presence while
    /// <c>{ .foo = "nil" }</c> asks about a span whose attribute is literally the text "nil", and
    /// without this flag the two arrive here as the same value.
    /// </summary>
    public readonly bool    IsIdent;

    private TraceQLValue(string? s, double n, bool isNum, bool isDur, bool isIdent = false)
    { StringVal = s; Number = n; IsNumber = isNum; IsDuration = isDur; IsIdent = isIdent; }

    public static TraceQLValue FromString(string s)   => new(s,    0,   false, false);
    public static TraceQLValue FromNumber(double n)   => new(null, n,   true,  false);
    /// <summary>Nanoseconds as the literal spelled them, a part of one and the sign included: the double nearest to them.</summary>
    public static TraceQLValue FromDuration(double ns) => new(null, ns, true,  true);
    public static TraceQLValue FromIdent(string s)    => new(s,    0,   false, false, isIdent: true);

    public override string ToString() =>
        IsNumber ? (IsDuration ? $"{Number}ns" : Number.ToString()) : StringVal ?? "";
}

/// <summary>
/// A predicate evaluated against a single <see cref="SpanRecord"/>.
///
/// <para>THREE-VALUED, BECAUSE A SPAN CAN FAIL TO ANSWER. <c>true</c> is a match, <c>false</c> is a
/// definite non-match, and <c>null</c> is UNKNOWN: the field or attribute this predicate asks about
/// is not on this span, so it has no answer to give rather than a negative one. Only <c>true</c>
/// selects a span — see <c>TraceQLExecutor</c> — so an unknown behaves like a non-match at the top
/// level, which is what makes this a refinement of the old <c>bool</c> rather than a change of
/// meaning for any query that never meets an absent field.</para>
///
/// <para>WHAT IT BUYS IS THAT NEGATION STOPS LYING. With two values an absent field had to be
/// folded into <c>false</c>, and <c>!</c> then turned that into <c>true</c> — so
/// <c>{ .http.status_code != 200 }</c> excluded a span with no HTTP while
/// <c>{ !(.http.status_code = 200) }</c> included it, though a reader takes the two for the same
/// question. That was issue #74, and the half of it that reached users was #66: "everything that is
/// not a 200" answered with the whole application's traffic.</para>
///
/// <para>AND IT CANNOT BE DONE LOCALLY, which is why this is on the base class and not inside the
/// one predicate that has an absent state. Teaching <see cref="NotPredicate"/> to ask its inner
/// predicate "do you apply here?" breaks on composition: with <c>A</c> unknown and <c>B</c> false,
/// <c>A AND B</c> is FALSE — the conjunction is decided even though an operand is not — so
/// <c>NOT (A AND B)</c> is <c>true</c>, not unknown. Unknownness is a property of each connective's
/// truth table, not something inherited from the operands, so every connective has to carry it.</para>
/// </summary>
public abstract class SpanPredicate
{
    /// <summary>True = matches, false = does not, null = the span cannot answer (absent field).</summary>
    public abstract bool? Evaluate(SpanRecord span);

    /// <summary>
    /// The attributes <see cref="Evaluate"/> looks at: a store may ask it of a span that is without the others. Null, any
    /// of them. A predicate the store knows, as all of TraceQL's are, is not asked: the store reads for it what it needs.
    /// </summary>
    public virtual SpanAttributeKeys? AttributesRead => null;
}

/// <summary>Always-true placeholder (empty filter body <c>{ }</c>).</summary>
public sealed class TruePredicate : SpanPredicate
{
    public static readonly TruePredicate Instance = new();
    public override bool? Evaluate(SpanRecord _) => true;
}

/// <summary>
/// Three-valued conjunction: false wins over unknown, because one false operand decides the
/// conjunction whether or not the other could answer.
/// </summary>
public sealed class AndPredicate(SpanPredicate left, SpanPredicate right) : SpanPredicate
{
    public SpanPredicate Left  = left;
    public SpanPredicate Right = right;

    public override bool? Evaluate(SpanRecord s)
    {
        bool? l = Left.Evaluate(s);
        if (l == false) return false;          // short-circuits, and decides even if Right is unknown
        bool? r = Right.Evaluate(s);
        if (r == false) return false;
        return l is null || r is null ? null : true;
    }
}

/// <summary>
/// Three-valued disjunction: true wins over unknown, for the mirror reason — one true operand
/// decides the disjunction on its own.
/// </summary>
public sealed class OrPredicate(SpanPredicate left, SpanPredicate right) : SpanPredicate
{
    public SpanPredicate Left  = left;
    public SpanPredicate Right = right;

    public override bool? Evaluate(SpanRecord s)
    {
        bool? l = Left.Evaluate(s);
        if (l == true) return true;            // short-circuits, and decides even if Right is unknown
        bool? r = Right.Evaluate(s);
        if (r == true) return true;
        return l is null || r is null ? null : false;
    }
}

/// <summary>
/// Three-valued negation: unknown negates to unknown. This is the line the whole change exists for
/// — a span that cannot answer a question cannot answer its opposite either.
/// </summary>
public sealed class NotPredicate(SpanPredicate inner) : SpanPredicate
{
    public SpanPredicate Inner = inner;
    public override bool? Evaluate(SpanRecord s) => Inner.Evaluate(s) switch
    {
        true  => false,
        false => true,
        null  => null,
    };
}

/// <summary>Matches a span attribute by key — falls back to attributes dict (may deserialise msgpack).</summary>
public sealed class AttributePredicate(string key, TraceQLOp op, TraceQLValue value) : SpanPredicate
{
    public readonly string       Key   = key;
    public readonly TraceQLOp    Op    = op;
    public readonly TraceQLValue Value = value;

    /// <summary>
    /// UNKNOWN WHEN THE ATTRIBUTE IS NOT THERE. This is the general case of the same shape #66
    /// reported on the promoted HTTP status: a span that never carried <c>.foo</c> has no answer to
    /// <c>.foo = "bar"</c>, and folding that into <c>false</c> made <c>{ !(.foo = "bar") }</c>
    /// select every span in the system that had never heard of <c>.foo</c>.
    ///
    /// <para>PRESENT BUT INCOMPARABLE IS UNKNOWN TOO — issue #76, decided. A numeric comparison
    /// met by a value that is not a number (<c>{ .tenant &gt; 5 }</c> where <c>.tenant</c> is
    /// "bananas", a boolean, or a double that is NaN) is a question that does not apply to this
    /// span, which is exactly what <c>null</c> means here. Answering <c>false</c> instead left the
    /// #66 shape standing on type mismatch alone: <c>{ !(.tenant &gt; 5) }</c> selected every span
    /// whose tenant was text, which nobody writing that query wants. One consequence to know when
    /// reading it: a span now needs a COMPARABLE value, not merely the key, to be selected by
    /// either a comparison or its negation.</para>
    ///
    /// <para>A DELIBERATE DEVIATION FROM TEMPO, whose TraceQL answers a type mismatch with false
    /// (and so selects the span under <c>!</c>). The TraceQL reference page says so. A string
    /// QUERY met by a number is NOT a mismatch: it compares the number's text, and always has.</para>
    /// </summary>
    /// <summary>
    /// The key as UTF-8, encoded ONCE per parsed query rather than once per span. A TraceQL page
    /// scans up to <c>limit*10</c> spans and this predicate is the reason the scan is happening,
    /// so the per-span cost of it is the query's cost.
    /// </summary>
    private readonly byte[] _keyUtf8 = System.Text.Encoding.UTF8.GetBytes(key);

    /// <summary>
    /// The bytes <see cref="Evaluate"/> looks the key up by — and the ones
    /// <see cref="SpanPredicateEvaluator"/> hands its shared walk, so that walk compares exactly
    /// what this predicate's own walk compares.
    /// </summary>
    internal byte[] KeyUtf8 => _keyUtf8;

    public override bool? Evaluate(SpanRecord s)
    {
        // THE BLOB IS SCANNED, NOT DECODED. A predicate reads ONE key; building the whole
        // dictionary to read it cost 913 B per span SCANNED, for a page that returns 200 rows.
        // Absent and unreadable both answer null, which is the same null the dictionary path
        // answers for them — see the class docstring for why that has to be null and not false.
        var blob = s.AttributesBytes;
        if (!blob.IsEmpty)
            return SpanAttributeBlob.TryFind(blob, _keyUtf8, out var v)
                 ? CompareAttr(in v, Op, in Value)
                 : null;

        if (s.Attributes is null) return null;
        s.Attributes.TryGetValue(Key, out var raw);
        return CompareAttr(raw, Op, Value);
    }

    /// <summary>
    /// The blob-side twin of <see cref="CompareAttr(object?, TraceQLOp, in TraceQLValue)"/>, and it
    /// has to give the same answer for every value either of them can see — a span in the hot tier
    /// and the same span read back out of a segment are asked the same question by the same page.
    ///
    /// <para>Nothing here allocates. A string attribute is compared as UTF-8 decoded into the
    /// stack; a number met by a string query is formatted into the stack with the same INVARIANT
    /// text the boxed path uses and the block bloom hashes (#86); and a value no dictionary could
    /// hold answers null exactly as the boxed path's <c>null</c> does.</para>
    /// </summary>
    internal static bool? CompareAttr(in SpanAttrValue v, TraceQLOp op, in TraceQLValue qv)
    {
        // Missing, msgpack-nil, and anything the decoder boxes as null (array, nested map, bin,
        // ext) are the three shapes that reach the boxed path as `raw is null`.
        if (v.Kind is SpanAttrKind.Missing or SpanAttrKind.Null or SpanAttrKind.Other) return null;

        if (qv.IsNumber)
        {
            double attrNum = v.Kind switch
            {
                SpanAttrKind.Integer    => v.Integer,
                SpanAttrKind.Float      => v.Float,
                SpanAttrKind.Utf8String => double.TryParse(v.Utf8.Span,
                    System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : double.NaN,
                _                       => double.NaN,   // Boolean: present but incomparable
            };
            // Unknown, not false — issue #76; see the class docstring. NaN covers all three ways
            // in: a string that does not parse, a boolean, and a double that IS NaN (which no
            // ordering can place either).
            if (double.IsNaN(attrNum)) return null;
            return CompareOp(attrNum, op, qv.Number);
        }

        int cmp = CompareToQueryString(in v, qv.StringVal ?? string.Empty);
        return op switch
        {
            TraceQLOp.Eq  => cmp == 0,
            TraceQLOp.Neq => cmp != 0,
            TraceQLOp.Lt  => cmp <  0,
            TraceQLOp.Lte => cmp <= 0,
            TraceQLOp.Gt  => cmp >  0,
            TraceQLOp.Gte => cmp >= 0,
            _             => false,
        };
    }

    private static int CompareToQueryString(in SpanAttrValue v, string queryText)
    {
        // UTF-8 never decodes to more chars than it has bytes, so the byte length is the bound.
        Span<char> stack = stackalloc char[256];

        if (v.Kind == SpanAttrKind.Utf8String)
        {
            var utf8 = v.Utf8.Span;
            char[]? rented = utf8.Length > stack.Length
                ? System.Buffers.ArrayPool<char>.Shared.Rent(utf8.Length)
                : null;
            try
            {
                Span<char> buf = rented is null ? stack : rented.AsSpan();
                int n = System.Text.Encoding.UTF8.GetChars(utf8, buf);
                return MemoryExtensions.CompareTo((ReadOnlySpan<char>)buf[..n],
                                                  queryText.AsSpan(), StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                if (rented is not null) System.Buffers.ArrayPool<char>.Shared.Return(rented);
            }
        }

        if (v.Kind == SpanAttrKind.Boolean)
            return string.Compare(v.Boolean ? bool.TrueString : bool.FalseString,
                                  queryText, StringComparison.OrdinalIgnoreCase);

        // THE INVARIANT TEXT, NOT THE AMBIENT CULTURE'S — issue #86. `{ .ratio = "0.375" }` has one
        // answer whatever locale the server was started under, and it is the answer the block
        // bloom promises (SpanBloom hashes exactly this text): under ru-KZ the culture's text was
        // "0,375", so the evaluator and a bloom written on another box disagreed, and a server that
        // moved between locales answered the same query differently for fresh and flushed spans.
        // The same text the boxed path below produces, written into the stack instead of the heap.
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        bool ok = v.Kind == SpanAttrKind.Integer
            ? v.Integer.TryFormat(stack, out int len, default, inv)
            : v.Float.TryFormat(stack, out len, default, inv);
        if (!ok) return string.Compare(v.Kind == SpanAttrKind.Integer
                                           ? v.Integer.ToString(inv)
                                           : v.Float.ToString(inv),
                                       queryText, StringComparison.OrdinalIgnoreCase);

        return MemoryExtensions.CompareTo((ReadOnlySpan<char>)stack[..len],
                                          queryText.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The dictionary path — a record built from a dictionary (every fixture, the v2 migration), or
    /// one whose blob would not decode.
    ///
    /// <para>ASKED AS A FLUSH WILL STORE IT, because the same span is asked the same question before
    /// and after its flush. <c>SpanWriter.WriteAttributes</c> writes <c>int</c>/<c>short</c>/<c>byte</c>
    /// as a msgpack integer, <c>float</c> as a double, and every type msgpack has no encoding for
    /// (<c>sbyte</c>, <c>uint</c>, <c>ulong</c>, <c>decimal</c>, <c>DateTime</c>…) as its invariant text
    /// (<see cref="SpanAttributeBlob.InvariantText"/>); the reader then boxes back only long, double,
    /// bool and string. So this maps the boxed value onto exactly that shape and asks the blob twin
    /// above (or, for text, the same string rules the blob twin applies to UTF-8). Answering from the
    /// boxed type instead made <c>{ .x = "0.1" }</c> match a <c>0.1f</c> in the hot tier and not once
    /// it was flushed as 0.10000000149011612, and <c>{ .retry = 3 }</c> unknown for a <c>short</c> in
    /// the hot tier and true once it was a long (review F-C of #86).</para>
    /// </summary>
    internal static bool? CompareAttr(object? raw, TraceQLOp op, in TraceQLValue qv)
    {
        if (raw is null) return null;

        SpanAttrValue v = default;
        switch (raw)
        {
            case string s: return CompareStoredText(s, op, in qv);
            case bool b:   v.Kind = SpanAttrKind.Boolean; v.Boolean = b;  break;
            case long l:   v.Kind = SpanAttrKind.Integer; v.Integer = l;  break;
            case int n:    v.Kind = SpanAttrKind.Integer; v.Integer = n;  break;
            case short sh: v.Kind = SpanAttrKind.Integer; v.Integer = sh; break;
            case byte by:  v.Kind = SpanAttrKind.Integer; v.Integer = by; break;
            case double d: v.Kind = SpanAttrKind.Float;   v.Float   = d;  break;
            case float f:  v.Kind = SpanAttrKind.Float;   v.Float   = f;  break;
            default:       return CompareStoredText(SpanAttributeBlob.InvariantText(raw), op, in qv);
        }
        return CompareAttr(in v, op, in qv);
    }

    /// <summary>
    /// A text attribute — what the blob twin does with <see cref="SpanAttrKind.Utf8String"/>, on a
    /// string: a numeric query parses it (invariant, unknown when it does not parse — #76), a string
    /// query compares it ignoring case.
    /// </summary>
    private static bool? CompareStoredText(string attrStr, TraceQLOp op, in TraceQLValue qv)
    {
        if (qv.IsNumber)
        {
            if (!double.TryParse(attrStr, System.Globalization.NumberStyles.Any,
                                 System.Globalization.CultureInfo.InvariantCulture, out double attrNum)
                || double.IsNaN(attrNum))
                return null;   // present but incomparable: unknown (#76)
            return CompareOp(attrNum, op, qv.Number);
        }

        return CompareText(attrStr, op, qv.StringVal);
    }

    /// <summary>
    /// Two texts by the one order this TraceQL has, ordinal and blind to case: an attribute's, and a span's
    /// name and service (#214), for which <c>&lt;</c> and <c>&gt;</c> used to match nothing. Tempo orders
    /// strings too, by their bytes.
    /// </summary>
    internal static bool CompareText(string text, TraceQLOp op, string? value)
    {
        int cmp = string.Compare(text, value, StringComparison.OrdinalIgnoreCase);
        return op switch
        {
            TraceQLOp.Eq  => cmp == 0,
            TraceQLOp.Neq => cmp != 0,
            TraceQLOp.Lt  => cmp < 0,
            TraceQLOp.Lte => cmp <= 0,
            TraceQLOp.Gt  => cmp > 0,
            TraceQLOp.Gte => cmp >= 0,
            _             => false,
        };
    }

    private static bool CompareOp(double a, TraceQLOp op, double b) => op switch
    {
        TraceQLOp.Eq  => a == b,
        TraceQLOp.Neq => a != b,
        TraceQLOp.Lt  => a < b,
        TraceQLOp.Lte => a <= b,
        TraceQLOp.Gt  => a > b,
        TraceQLOp.Gte => a >= b,
        _             => false,
    };
}

/// <summary>Matches duration in nanoseconds. Query value holds nanos.</summary>
public sealed class DurationPredicate(TraceQLOp op, long nanos) : SpanPredicate
{
    public readonly TraceQLOp Op    = op;
    public readonly long      Nanos = nanos;

    public override bool? Evaluate(SpanRecord s)
    {
        long d = s.DurationNanos;
        return Op switch
        {
            TraceQLOp.Eq  => d == Nanos,
            TraceQLOp.Neq => d != Nanos,
            TraceQLOp.Lt  => d <  Nanos,
            TraceQLOp.Lte => d <= Nanos,
            TraceQLOp.Gt  => d >  Nanos,
            TraceQLOp.Gte => d >= Nanos,
            _             => false,
        };
    }
}

/// <summary>Matches <see cref="SpanRecord.Status"/>.</summary>
public sealed class StatusPredicate(TraceQLOp op, SpanStatusCode value) : SpanPredicate
{
    public readonly TraceQLOp      Op    = op;
    public readonly SpanStatusCode Value = value;

    public override bool? Evaluate(SpanRecord s) => Op switch
    {
        TraceQLOp.Eq  => s.Status == Value,
        TraceQLOp.Neq => s.Status != Value,
        _             => false,
    };
}

/// <summary>Matches <see cref="SpanRecord.ServiceName"/>.</summary>
public sealed class ServicePredicate(TraceQLOp op, string value) : SpanPredicate
{
    public readonly TraceQLOp Op    = op;
    public readonly string    Value = value;

    public override bool? Evaluate(SpanRecord s) => AttributePredicate.CompareText(s.ServiceName, Op, Value);
}

/// <summary>Matches <see cref="SpanRecord.Name"/>, the whole of it.</summary>
public sealed class NamePredicate(TraceQLOp op, string value) : SpanPredicate
{
    public readonly TraceQLOp Op    = op;
    public readonly string    Value = value;

    public override bool? Evaluate(SpanRecord s) => AttributePredicate.CompareText(s.Name, Op, Value);
}

/// <summary>Matches <see cref="SpanRecord.Kind"/>.</summary>
public sealed class KindPredicate(TraceQLOp op, SpanKind kind) : SpanPredicate
{
    public readonly TraceQLOp Op   = op;
    public readonly SpanKind  Kind = kind;

    public override bool? Evaluate(SpanRecord s) => Op switch
    {
        TraceQLOp.Eq  => s.Kind == Kind,
        TraceQLOp.Neq => s.Kind != Kind,
        _             => false,
    };
}

/// <summary>
/// Matches promoted <see cref="SpanRecord.HttpStatusCode"/>.
///
/// <para>NO STATUS IS NOT STATUS ZERO. The field is a plain <c>short</c>, so it is 0 on every span
/// that carries no HTTP at all — a database call, a queue consumer, an internal operation — and
/// comparing it straight made <c>&lt; 500</c>, <c>&lt;= 404</c> and <c>!= 200</c> true for all of
/// them. A user asking for "everything that is not a 200" was handed the whole application's
/// traffic, with no error and nothing in the log to say so.</para>
///
/// <para>THE ABSENT FIELD SATISFIES NO COMPARISON, which is the same answer a presence flag would
/// give without one: 0 is not a valid HTTP status — the range is 100-599, and the hint path in
/// <c>TraceQLExecutor</c> already bounds it to 100-999 — so on this field 0 can only mean absent.
/// Deciding it here rather than in <see cref="SpanRecord"/> is also what makes the fix reach data
/// already on disk: the segment format persists this field, so every <c>.trc</c> ever written
/// records "no HTTP" and "status 0" as the same byte, and no new flag can tell them apart
/// afterwards.</para>
///
/// <para>ABSENT ANSWERS UNKNOWN, NOT FALSE — issue #74, and the reason <see cref="NotPredicate"/>
/// now agrees with <c>!=</c>. The first version of this fix folded absence into <c>false</c>,
/// which closed <c>{ .http.status_code != 200 }</c> and left <c>{ !(.http.status_code = 200) }</c>
/// selecting the whole non-HTTP half of the traffic. Returning <c>null</c> puts the decision in the
/// connectives, where negation can carry it: SQL has no such gap because <c>NOT (x = 200)</c> with
/// <c>x IS NULL</c> does not match either.</para>
///
/// <para>Asking for the spans that have no HTTP status is <c>{ .http.status_code = nil }</c> — see
/// <see cref="HttpStatusPresencePredicate"/>. Before #74 that question had no spelling at all;
/// before #73 it was answered by <c>{ .http.status_code = 0 }</c>, by accident and as a side
/// effect of the defect.</para>
/// </summary>
public sealed class HttpStatusCodePredicate(TraceQLOp op, short code) : SpanPredicate
{
    public readonly TraceQLOp Op   = op;
    public readonly short     Code = code;

    public override bool? Evaluate(SpanRecord s)
    {
        if (s.HttpStatusCode == 0) return null;

        return Op switch
        {
            TraceQLOp.Eq  => s.HttpStatusCode == Code,
            TraceQLOp.Neq => s.HttpStatusCode != Code,
            TraceQLOp.Lt  => s.HttpStatusCode <  Code,
            TraceQLOp.Lte => s.HttpStatusCode <= Code,
            TraceQLOp.Gt  => s.HttpStatusCode >  Code,
            TraceQLOp.Gte => s.HttpStatusCode >= Code,
            _             => false,
        };
    }
}

/// <summary>
/// Tests whether a span carries an attribute at all: <c>{ .foo != nil }</c> for present,
/// <c>{ .foo = nil }</c> for absent.
///
/// <para>THE QUESTION THREE-VALUED LOGIC MAKES NECESSARY. Once an absent attribute answers
/// <c>null</c> to every comparison, no comparison can be used to find one — that is the point of
/// <c>null</c>, and it is why "give me the spans missing a tenant id" stopped being expressible the
/// moment <see cref="AttributePredicate"/> stopped lying about absence. This predicate is the
/// spelling that replaces the accident: it asks about presence directly and so is itself always
/// answerable, never <c>null</c>.</para>
/// </summary>
public sealed class AttributePresencePredicate(string key, bool present) : SpanPredicate
{
    public readonly string Key     = key;
    /// <summary>True for <c>!= nil</c> (must be present), false for <c>= nil</c> (must be absent).</summary>
    public readonly bool   Present = present;

    private readonly byte[] _keyUtf8 = System.Text.Encoding.UTF8.GetBytes(key);

    /// <summary>The bytes <see cref="Evaluate"/> looks the key up by; see <see cref="AttributePredicate.KeyUtf8"/>.</summary>
    internal byte[] KeyUtf8 => _keyUtf8;

    /// <summary>
    /// PRESENT MEANS "PRESENT WITH A VALUE THE DICTIONARY PATH WOULD HAVE HELD", which is why an
    /// array or a nested map counts as absent here: the boxed path decodes both to <c>null</c> and
    /// then reads <c>raw is not null</c> as absence. Answering "present" off the blob for a value
    /// the dictionary calls absent would make <c>{ .foo != nil }</c> mean one thing for a hot span
    /// and another for a flushed one.
    /// </summary>
    public override bool? Evaluate(SpanRecord s)
    {
        var blob = s.AttributesBytes;
        bool has = blob.IsEmpty
            ? s.Attributes is not null
                && s.Attributes.TryGetValue(Key, out var raw)
                && raw is not null
            : SpanAttributeBlob.TryFind(blob, _keyUtf8, out var v)
                && v.Kind is not (SpanAttrKind.Null or SpanAttrKind.Other);
        return has == Present;
    }
}

/// <summary>
/// Presence of the promoted <see cref="SpanRecord.HttpStatusCode"/>: <c>{ .http.status_code = nil }</c>.
///
/// <para>DECIDED FROM THE PROMOTED FIELD, NOT FROM THE ATTRIBUTE MAP, and that has to be said
/// because the two are different storage. <see cref="HttpStatusCodePredicate"/> reads absence as
/// <c>HttpStatusCode == 0</c>; if presence were answered out of the attributes dictionary instead,
/// the two would disagree on any span whose status was promoted out of the map — the query
/// <c>{ .http.status_code = nil }</c> would return spans that <c>{ .http.status_code = 200 }</c>
/// also returns. One field, one source of truth.</para>
/// </summary>
public sealed class HttpStatusPresencePredicate(bool present) : SpanPredicate
{
    /// <summary>True for <c>!= nil</c> (must be present), false for <c>= nil</c> (must be absent).</summary>
    public readonly bool Present = present;

    public override bool? Evaluate(SpanRecord s) => (s.HttpStatusCode != 0) == Present;
}

/// <summary>
/// The root test: <c>{ nestedSetParent &lt; 0 }</c> for a root span, <c>{ nestedSetParent &gt;= 0 }</c>
/// for any other — the spelling Grafana's Traces Drilldown and Tempo's own benchmarks use for "root
/// spans" (Tempo's root is the span whose nested-set parent is -1). This store keeps no nested-set
/// numbering, so the parser takes only the comparisons that say one of these two things.
///
/// <para>A ROOT IS A SPAN WITH NO PARENT: <see cref="SpanRecord.ParentSpanId"/> empty — written as nil
/// by a v3 segment and as eight zero bytes by a v2 one, both read back empty, as the trace list reads
/// them. A trace has one root, so a count of the spans this selects is a count of traces, placed by
/// their roots' start; a trace whose root never arrived is not among them.</para>
///
/// <para>NEVER UNKNOWN: every span either has a parent or has not. It reads only the span's own
/// parent id, so a guard may allow it where it allows the other intrinsics.</para>
/// </summary>
public sealed class RootSpanPredicate(bool root) : SpanPredicate
{
    /// <summary>True for a root span (<c>nestedSetParent &lt; 0</c>), false for any other (<c>&gt;= 0</c>).</summary>
    public readonly bool Root = root;

    public override bool? Evaluate(SpanRecord s) => s.ParentSpanId.IsEmpty == Root;
}

/// <summary>What a <see cref="RegexPredicate"/> compares: the span's name, its service, or an attribute.</summary>
public enum RegexTarget { Name, Service, Attribute }

/// <summary>
/// <c>=~</c> and <c>!~</c> with a regular expression: <c>{ name =~ ".*checkout.*" }</c>.
///
/// <para><b>ANCHORED AT BOTH ENDS</b>, as Tempo's are: <c>=~ "ab"</c> finds "ab" and not "xaby", and
/// "contains" is written <c>".*ab.*"</c>. Anchored by <c>\A</c> and <c>\z</c>, not <c>^</c> and
/// <c>$</c>: <c>$</c> also matches before a last line break, so <c>^ab$</c> finds "ab\n". The end is
/// written <c>\Z\z</c>, which means what <c>\z</c> means and is read by another loop (<see cref="Anchored"/>).</para>
///
/// <para><b>CASE IS IGNORED</b>, as every string comparison of this TraceQL ignores it (Tempo's
/// regular expressions do not, and the TraceQL reference says so) — by the rules of .NET's regular
/// expressions, which for a few letters differ from <c>=</c>'s: the Kelvin and Angstrom signs match
/// k and å and ẞ matches ß, where <c>=</c> keeps them apart, while final sigma and the micro sign do
/// not match σ and μ, which <c>=</c> folds together. A pattern with no metacharacter never gets
/// here: the parser compares it as <c>=</c> does, so it answers exactly as <c>=~</c> answered
/// before it was a regular expression.</para>
///
/// <para><b>LINEAR TIME</b>: built with <see cref="RegexOptions.NonBacktracking"/>, so no pattern and
/// no value make a match backtrack — <c>(a+)+b</c> on a hundred thousand a's answers at once. The
/// price is what that engine does not have — lookarounds, backreferences, atomic groups,
/// conditionals, <c>\G</c> — refused, as RE2, Tempo's engine, refuses them.</para>
///
/// <para><b>AND A CLOCK ON EVERY MATCH</b>, because linear is not cheap. The engine builds its
/// automaton as it reads, and a counted repetition inside another one makes the first steps of that
/// costly: measured, <c>(\w{0,99}){10}x</c> took 6 to 13 seconds on its first value, whatever the
/// value's length, and <c>(.{0,30}){30}x</c> 3 to 5 — from a pattern of a dozen characters, on every
/// query, since each query builds its own. Past the automaton's state cap a match walks every
/// state at every character: <c>.*a.{0,800}zz.*</c> takes 7 ms on a 10 KB value it does not match
/// and 30 to 40 on a 50 KB one, per span, after a first match of 120 to 250 ms. So a match that runs
/// past <see cref="MatchTimeout"/> ends the query with a <see cref="TraceQLException"/> that names
/// the pattern — not an unknown: a span answered unknown after its clock ran out would leave the next
/// span to run it out again, and the query would still take all night. The clock stops the first-value build too (measured: 200 ms, not 13 s).
/// Ordinary patterns are thousands of times inside it: a scan of 100 KB costs a fraction of a
/// millisecond.</para>
///
/// <para><b>AND A SECOND ENGINE WHERE THAT CLOCK CUTS AN ANSWER</b>. Past its state cap .NET 10's
/// engine walks a value a thousand characters at a time when it has a clock to look at, and takes the
/// end of the first thousand for the end of the value: "no match", whatever follows. A filter over
/// statements longer than that lost spans under <c>=~</c> and found the same ones under <c>!~</c> —
/// measured, <c>.*a.{0,100}zz.*</c> answered 282 of 300 statements wrong, all past the 18th. Such a
/// "no" is asked again of the backtracking engine, under the same clock (<see cref="IsMatch"/>): the
/// answer is right, or the query ends in words.</para>
///
/// <para><b>AND ONE ON THE QUERY</b>: a pattern inside its clock can still be slow — 7 ms a value is
/// over a minute for the ten thousand spans a page reads — so each match is also timed against its
/// query's <see cref="TraceQLMatchBudget"/>, <see cref="TraceQLMatchBudget.Limit"/> for all of them
/// together, when an evaluator runs it (every query does).</para>
///
/// <para><b>THREE-VALUED, as every comparison</b> (#74): an attribute the span does not carry, or
/// carries with a value nothing can compare (an array, a map, nil), answers unknown to <c>=~</c>
/// AND to <c>!~</c>, so <c>{ .tenant !~ "a.*" }</c> does not select a span without a tenant. A
/// number or a boolean is matched by the text <c>=</c> compares a quoted string with: the number's
/// invariant text (#86), "True" or "False".</para>
///
/// <para><b>NOTHING ALLOCATED PER SPAN</b>: the name and the service are matched as they are, an
/// attribute's UTF-8 decoded into the stack (a pooled buffer past 256 bytes) and a number formatted
/// there, as <see cref="AttributePredicate"/> does; the expression's state is built once per query.</para>
///
/// <para><b>NOT FOR THE MCP GUARD BY DEFAULT</b>: over a hidden or tokenised value a regular
/// expression is an oracle — the value is found a few questions at a time. The node carries its
/// target and key in the open, so that a rule for it can be written.</para>
/// </summary>
public sealed class RegexPredicate : SpanPredicate
{
    /// <summary>
    /// The longest pattern taken, in characters. Far past any filter a person writes, and short enough
    /// that its nesting — at most half of it — stays shallow for the parser and the automaton.
    /// </summary>
    public const int MaxPatternChars = 1024;

    /// <summary>
    /// How long one match may run — one name, one service, one attribute's value — before the query
    /// is ended with a <see cref="TraceQLException"/>. A wall clock: a GC pause inside a match counts.
    /// </summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private const RegexOptions Options =
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public readonly RegexTarget Target;

    /// <summary>The attribute's key for <see cref="RegexTarget.Attribute"/>; null for the name and the service.</summary>
    public readonly string? Key;

    /// <summary>The pattern as written between the quotes, its backslashes its own.</summary>
    public readonly string Pattern;

    /// <summary>True for <c>!~</c>.</summary>
    public readonly bool Negated;

    private readonly Regex   _regex;
    private readonly byte[]? _keyUtf8;

    /// <summary>
    /// The run of a value the engine walks between two looks at its clock once it is past its state
    /// cap, in characters: a value no longer than this is walked whole.
    /// </summary>
    private const int ClockedRun = 1_000;

    /// <summary>
    /// What <see cref="_ofLong"/>'s matches may allocate with its automaton surely under the engine's
    /// state cap: 125 000 nodes, each an object of its own with its entry in the engine's cache, so no
    /// less than a hundred bytes — measured over nine patterns, 41 to 70 MB when the cap is reached. An
    /// ordinary pattern's matches allocate 2 to 110 KB in all. FAR ABOVE THAT, NOT JUST ABOVE: the count
    /// of an alert rule's predicate lives as long as the process does, and a collection that runs during
    /// a match adds up to some 8 KB that the match did not allocate.
    /// </summary>
    private const long SmallAutomatonBytes = 8 << 20;

    /// <summary>
    /// What the matches of an automaton that has BLOWN UP have allocated by the time the clock stops one. By
    /// bytes, because they tell the patterns apart and hardly depend on the machine: measured on .NET 11 under
    /// clocks of 250, 60 and 15 ms, counted repetitions inside one another (<c>(\w{0,99}){10}x</c>,
    /// <c>(.{0,30}){30}x</c>) had 225 to 318 MB, and patterns that are only large (<c>.*a.{0,100}[^z]</c>,
    /// <c>.*a.{0,800}zz.*</c>) 45 to 104 MB. One larger yet is taken for blown up (<c>.*a.{0,1000}[^z]</c> on
    /// 50 KB, 211 MB): where its first match is past the clock, so is every one after.
    /// </summary>
    private const long BlownUpAutomatonBytes = 160L << 20;

    /// <summary>
    /// Held for a match of a linear-time expression, so that what it allocated is counted before another's
    /// answer is judged by the count. Uncontended but for an alert rule, whose check and preview
    /// may run one predicate at a time.
    /// </summary>
    private readonly Lock _counted = new();
    private long   _automatonBytes;   // what _ofLong's matches have allocated

    /// <summary>
    /// <see cref="_regex"/> again, for values longer than <see cref="ClockedRun"/>: an automaton of their own. Built
    /// with the first of them, and anew when it has blown up; read and written under <see cref="_counted"/>.
    /// </summary>
    private Regex? _ofLong;
    private Regex? _backtracking;

    /// <exception cref="TraceQLException">The pattern is not one this TraceQL runs — and nothing else:
    /// the alerts parse a saved filter when a check first meets its rule's shape, keep it for the checks
    /// after (<c>AlertEvaluator.TraceQueryOf</c>), and catch only this.</exception>
    public RegexPredicate(RegexTarget target, string? key, string pattern, bool negated)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (target == RegexTarget.Attribute) ArgumentNullException.ThrowIfNull(key);

        Target   = target;
        Key      = target == RegexTarget.Attribute ? key : null;
        Pattern  = pattern;
        Negated  = negated;
        _regex   = Compile(pattern);
        _keyUtf8 = Key is null ? null : System.Text.Encoding.UTF8.GetBytes(Key);
    }

    /// <summary>The attribute's key as UTF-8, once per query; see <see cref="AttributePredicate.KeyUtf8"/>.</summary>
    internal byte[]? KeyUtf8 => _keyUtf8;

    /// <summary>Test hook: the expression the pattern became.</summary>
    internal Regex RegexForTest => _regex;

    /// <summary>Test hook: the lock a match is made under, for a test to stand in for another query's match.</summary>
    internal Lock MatchLockForTest => _counted;

    /// <summary>Test hook: whether an answer was asked of the second engine.</summary>
    internal bool AskedAgainForTest => _backtracking is not null;

    /// <summary>
    /// The anchored, case-blind, linear-time expression of <paramref name="pattern"/>, or a
    /// <see cref="TraceQLException"/> saying why there is none.
    /// </summary>
    private static Regex Compile(string pattern)
    {
        if (pattern.Length > MaxPatternChars)
            throw new TraceQLException(
                $"The regular expression is {pattern.Length} characters long; the limit is {MaxPatternChars}");

        // THE PATTERN ALONE FIRST. Wrapped unread, a ')' it does not open — "a)|(b" — closes the
        // anchoring group, and "\A(?:a)|(b)\z" is a valid expression that asks another question:
        // each end unanchored. Read alone, the pattern is refused. The interpreter's parse: no
        // automaton is built for it.
        try { _ = new Regex(pattern, RegexOptions.CultureInvariant); }
        catch (ArgumentException ex)   // RegexParseException, which names the offset
        {
            throw new TraceQLException($"\"{pattern}\" is not a regular expression: {ex.Message}");
        }

        try { return new Regex(Anchored(pattern), Options, MatchTimeout); }
        catch (NotSupportedException ex)
        {
            throw new TraceQLException(
                $"\"{pattern}\" needs what a linear-time regular expression does not have — a lookaround, a "
              + $"backreference, an atomic group, a conditional, \\G — or repeats more than one can hold: {ex.Message}");
        }
        catch (ArgumentException ex)
        {
            // Read alone it parsed, so its parentheses close: what is left is a '#' comment under
            // (?x), which runs to the end of the pattern and takes the anchoring group's close along.
            throw new TraceQLException(
                $"\"{pattern}\" does not end where it is written — a '#' comment under (?x) runs to its end: {ex.Message}");
        }
    }

    /// <summary>
    /// The answer for one text: matched, flipped for <c>!~</c> — or the query ended, past
    /// <see cref="MatchTimeout"/>, or past its <see cref="TraceQLMatchBudget"/> once this match's time
    /// is added to it.
    /// </summary>
    private bool Answer(ReadOnlySpan<char> text)
    {
        var  budget = TraceQLMatchBudget.Current;
        long started;
        bool matches;
        try { matches = IsMatch(text, budget, out started); }
        catch (RegexMatchTimeoutException) { throw TooSlow(text.Length); }
        budget?.Charge(started, this, text.Length);
        return matches != Negated;
    }

    /// <summary>
    /// Whether the pattern matches the whole of <paramref name="text"/>. "Yes" is always right; "no"
    /// is, unless the engine had its state cap behind it and more than <see cref="ClockedRun"/>
    /// characters before it — then it may have stopped short of the value's end. The engine does not
    /// say that it is past the cap, but it cannot be before it has allocated
    /// <see cref="SmallAutomatonBytes"/>, and an ordinary pattern never does: its answers are asked once.
    ///
    /// <para>THE SECOND ENGINE IS THE BACKTRACKING ONE, which reads the same patterns to the same
    /// answers, needs no automaton, and looks at its clock however long the value. What it can be is
    /// slow, and then the query ends as it does for any match past its clock.</para>
    ///
    /// <para>A LONG VALUE STARTS FROM AN AUTOMATON THAT HAS NOT BLOWN UP, or it has no clock: the engine looks at
    /// it as the automaton comes to its state cap and then once in <see cref="ClockedRun"/> characters, each a walk
    /// of every state. <c>(\w{0,99}){10}x</c> on 2 000 characters stopped at 0.3 s from a new automaton, and ran 17
    /// to 27 s from one that such a value, or a name of 35 characters, had brought to the cap. A query ends at its
    /// first match past the clock, but an alert rule keeps its predicate from check to check. So long values have
    /// an automaton of their own, dropped when a match past the clock leaves it blown up
    /// (<see cref="BlownUpAutomatonBytes"/>); one that is only large is kept, and the next match, which need not
    /// build it again, is inside the clock. A short value keeps the automaton it has whatever it has grown to: its
    /// walk is short, and what it built is there for the next.</para>
    ///
    /// <para>NOT THE BACKTRACKING ENGINE FROM THERE ON: it runs past its clock with such a pattern on a name of 35
    /// characters, and a rule that met one long value would fail at every check after.</para>
    ///
    /// <para><paramref name="started"/> IS READ INSIDE THE LOCK. An alert rule's check and preview match one
    /// predicate, and the wait for the other's match is not this query's matching: charged, it could end a check
    /// that had matched for a moment.</para>
    /// </summary>
    private bool IsMatch(ReadOnlySpan<char> text, TraceQLMatchBudget? budget, out long started)
    {
        lock (_counted)
        {
            started = budget?.Started() ?? 0;
            if (text.Length <= ClockedRun) return _regex.IsMatch(text);

            long before = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                if ((_ofLong ??= new Regex(Anchored(Pattern), Options, MatchTimeout)).IsMatch(text)) return true;
            }
            catch (RegexMatchTimeoutException)
                when (_automatonBytes + GC.GetAllocatedBytesForCurrentThread() - before >= BlownUpAutomatonBytes)
            {
                _ofLong         = null;
                _automatonBytes = 0;
                before          = GC.GetAllocatedBytesForCurrentThread();
                throw;
            }
            finally { _automatonBytes += GC.GetAllocatedBytesForCurrentThread() - before; }
            if (_automatonBytes < SmallAutomatonBytes) return false;
        }
        return (_backtracking ??= new Regex(Anchored(Pattern), Options & ~RegexOptions.NonBacktracking, MatchTimeout)).IsMatch(text);
    }

    /// <summary>
    /// The pattern held to the whole value. <c>\Z\z</c> IS <c>\z</c> — the end, and not before a last line
    /// break — AND IT IS NOT REDUNDANT: .NET 10 reads a pattern without <c>\Z</c> by a faster loop that is
    /// wrong in two places, and one with it by the general loop, which is right in both.
    /// <list type="bullet">
    /// <item>It looks at the clock every hundred thousand characters, having taken the step already, and
    /// reads the character it stopped at twice (dotnet/runtime#134653). Of a value longer than that,
    /// <c>.*TimeoutException.*</c> lost the one that lay there, and <c>.*\d{4}.*</c> found three digits.</item>
    /// <item>Its automaton at the state cap, a value whose last character needs a new state is answered
    /// without that character, at any length.</item>
    /// </list>
    /// Measured on ordinary patterns, the general loop takes 1 to 1.4 times as long: 0.27 ms for a value of
    /// 100 KB against 0.23. When .NET has both right, <c>\z</c> alone will do.
    /// </summary>
    private static string Anchored(string pattern) => @"\A(?:" + pattern + @")\Z\z";

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private TraceQLException TooSlow(int chars) => new(
        $"The regular expression \"{Pattern}\" ran longer than {MatchTimeout.TotalMilliseconds:0} ms on one value of "
      + $"{chars} characters, and the query was stopped. A counted repetition inside another one — (.{{0,30}}){{30}} — "
      + "or a long one after .* makes a pattern slow; write it without them");

    public override bool? Evaluate(SpanRecord s)
    {
        switch (Target)
        {
            case RegexTarget.Name:    return Answer(s.Name);
            case RegexTarget.Service: return Answer(s.ServiceName);
        }

        var blob = s.AttributesBytes;
        if (!blob.IsEmpty)
            return SpanAttributeBlob.TryFind(blob, _keyUtf8!, out var v) ? Match(in v) : null;

        if (s.Attributes is null) return null;
        s.Attributes.TryGetValue(Key!, out var raw);
        return Match(raw);
    }

    /// <summary>
    /// An attribute's value, as the blob walk found it: unknown for the kinds
    /// <see cref="AttributePredicate.CompareAttr(in SpanAttrValue, TraceQLOp, in TraceQLValue)"/> calls
    /// unknown, otherwise the match of the text a quoted string is compared with.
    /// </summary>
    internal bool? Match(in SpanAttrValue v)
    {
        if (v.Kind is SpanAttrKind.Missing or SpanAttrKind.Null or SpanAttrKind.Other) return null;

        // UTF-8 never decodes to more chars than it has bytes, so the byte length is the bound.
        Span<char> stack = stackalloc char[256];

        if (v.Kind == SpanAttrKind.Utf8String)
        {
            var utf8 = v.Utf8.Span;
            char[]? rented = utf8.Length > stack.Length
                ? System.Buffers.ArrayPool<char>.Shared.Rent(utf8.Length)
                : null;
            try
            {
                Span<char> buf = rented is null ? stack : rented.AsSpan();
                int n = System.Text.Encoding.UTF8.GetChars(utf8, buf);
                return Answer(buf[..n]);
            }
            finally
            {
                if (rented is not null) System.Buffers.ArrayPool<char>.Shared.Return(rented);
            }
        }

        if (v.Kind == SpanAttrKind.Boolean)
            return Answer(v.Boolean ? bool.TrueString : bool.FalseString);

        // The INVARIANT text (#86), the one = compares a quoted string with and the block bloom hashes.
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        bool ok = v.Kind == SpanAttrKind.Integer
            ? v.Integer.TryFormat(stack, out int len, default, inv)
            : v.Float.TryFormat(stack, out len, default, inv);
        if (!ok)
            return Answer(v.Kind == SpanAttrKind.Integer ? v.Integer.ToString(inv) : v.Float.ToString(inv));
        return Answer(stack[..len]);
    }

    /// <summary>
    /// The dictionary path, asked as a flush will store the value — the same mapping
    /// <see cref="AttributePredicate.CompareAttr(object?, TraceQLOp, in TraceQLValue)"/> makes, so a hot
    /// span and the same span read back from a segment get one answer.
    /// </summary>
    internal bool? Match(object? raw)
    {
        if (raw is null) return null;

        SpanAttrValue v = default;
        switch (raw)
        {
            case string text: return Answer(text);
            case bool b:      v.Kind = SpanAttrKind.Boolean; v.Boolean = b;  break;
            case long l:      v.Kind = SpanAttrKind.Integer; v.Integer = l;  break;
            case int n:       v.Kind = SpanAttrKind.Integer; v.Integer = n;  break;
            case short sh:    v.Kind = SpanAttrKind.Integer; v.Integer = sh; break;
            case byte by:     v.Kind = SpanAttrKind.Integer; v.Integer = by; break;
            case double d:    v.Kind = SpanAttrKind.Float;   v.Float   = d;  break;
            case float f:     v.Kind = SpanAttrKind.Float;   v.Float   = f;  break;
            default:          return Answer(SpanAttributeBlob.InvariantText(raw));
        }
        return Match(in v);
    }
}
