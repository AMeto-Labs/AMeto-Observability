namespace Ameto.Query.Filtering;

// ── Abstract base ─────────────────────────────────────────────────────────────

/// <summary>Base class for all filter expression AST nodes.</summary>
public abstract class FilterNode
{
    /// <summary>
    /// Dispatch tag for <see cref="FilterEvaluator.Matches"/>, resolved from the concrete type
    /// once per node — that is, once per filter compile. See <see cref="NodeKind"/> for why the
    /// evaluator reads a tag instead of running a chain of type tests per event, and why a node
    /// type absent from the map still evaluates correctly.
    ///
    /// <para>Named <c>DispatchKind</c> rather than <c>Kind</c> because a node already has one:
    /// <see cref="FromJsonPathStringPredicateNode.Kind"/> says WHICH string predicate it is.
    /// A base member called <c>Kind</c> was hidden by it (CS0108), which is not only a warning
    /// — it is a trap, because <c>switch (node.Kind)</c> written against a derived-typed
    /// variable would silently compile against the wrong member.</para>
    /// </summary>
    internal readonly NodeKind DispatchKind;

    protected FilterNode() => DispatchKind = NodeKinds.Of(GetType());
}

// ── Logical ───────────────────────────────────────────────────────────────────

public sealed class AndNode : FilterNode
{
    public FilterNode Left  { get; }
    public FilterNode Right { get; }
    public AndNode(FilterNode left, FilterNode right) { Left = left; Right = right; }
}

public sealed class OrNode : FilterNode
{
    public FilterNode Left  { get; }
    public FilterNode Right { get; }
    public OrNode(FilterNode left, FilterNode right) { Left = left; Right = right; }
}

public sealed class NotNode : FilterNode
{
    public FilterNode Operand { get; }
    public NotNode(FilterNode operand) => Operand = operand;
}

// ── Comparisons ───────────────────────────────────────────────────────────────

public enum CompareOp { Eq, Ne, Lt, Le, Gt, Ge }

/// <summary>property op value  e.g. Level = 'Error'</summary>
public sealed class CompareNode : FilterNode
{
    public string     Property { get; }
    public CompareOp  Op       { get; }
    public object?    Value    { get; }

    /// <summary>
    /// Set when the right operand is a PROPERTY rather than a literal, e.g. <c>Region =
    /// Fallback</c>. <see cref="Value"/> is then null and meaningless — the right side is read
    /// off the event, per event, like the left one.
    ///
    /// <para>The parser used to read this name and throw it away, so <c>A = B</c> silently
    /// became <c>A = null</c>: an is-absent test wearing the syntax of a comparison. It could
    /// never match two properties that were equal, and it matched every event carrying
    /// neither.</para>
    ///
    /// <para>Both hint builders in <c>CompiledFilter</c> skip these nodes. The right side is
    /// not known until the event is read, so there is no value to look up — and per the
    /// standing rule, no hint is the answer, never a hint that matches nothing.</para>
    /// </summary>
    public string?    RightProperty { get; }

    /// <summary>The property has a <c>[%]</c>: the predicate holds when it holds at some element (read once, here).</summary>
    internal bool     AnyElement { get; }

    /// <summary>
    /// What the evaluator finds the property's value under in the bytes of a row (<see cref="FilterEvaluator.KeyOf"/>), for a
    /// comparison it makes there: with a text, a number or null. Null for any other.
    /// </summary>
    internal string? Key { get; }

    /// <summary>The text a string is compared with (<see cref="FilterEvaluator.LiteralText"/>), made here and not for each row.</summary>
    internal string Text { get; }

    public CompareNode(string property, CompareOp op, object? value, string? rightProperty = null)
    {
        Property      = property;
        Key           = rightProperty is null && (value is null or string || FilterEvaluator.IsNumeric(value)) ? FilterEvaluator.KeyOf(property) : null;
        Text          = FilterEvaluator.LiteralText(value);
        Op            = op;
        Value         = value;
        RightProperty = rightProperty;
        AnyElement    = PropertyPath.HasAnyElement(property);
    }
}

/// <summary>
/// A <c>@t op literal</c> comparison whose literal parsed as a date — rewritten from
/// <see cref="CompareNode"/> at compile time (see <c>CompiledFilter</c>) so the literal
/// is parsed ONCE and the evaluator compares ticks instead of rendering every event's
/// timestamp to an ISO string and comparing ordinally. Ordinal comparison was also
/// subtly wrong: a user literal ending in <c>Z</c> against the event's <c>+00:00</c>
/// rendering ordered by the format bytes, not by time. A literal that does not parse
/// as a date keeps its CompareNode and the old string semantics.
/// </summary>
public sealed class TimeCompareNode : FilterNode
{
    public CompareOp Op    { get; }
    public long      Ticks { get; }
    public TimeCompareNode(CompareOp op, long ticks) { Op = op; Ticks = ticks; }
}

/// <summary>
/// <c>@tr = 'hex32'</c> / <c>@sp = 'hex16'</c> (and <c>!=</c>) whose literal is exactly the
/// hex spelling the event would render — rewritten from <see cref="CompareNode"/> at compile
/// time (see <c>CompiledFilter</c>) so the literal is parsed ONCE and the evaluator compares
/// the stored integers, instead of formatting every scanned event's id to a 32-character
/// string for an ordinal-ignore-case compare. Same answer: the rendering is lowercase hex of
/// fixed width and null when the id is absent, so equality holds exactly when the ids are
/// equal and the event has one; <c>!=</c> is that negated (an absent id is "not equal").
/// A literal of any other shape keeps its CompareNode and the string semantics.
/// </summary>
public sealed class TraceIdCompareNode : FilterNode
{
    /// <summary>Only <see cref="CompareOp.Eq"/> and <see cref="CompareOp.Ne"/> are rewritten.</summary>
    public CompareOp Op     { get; }
    /// <summary>True for <c>@sp</c> (64-bit, held in <see cref="Lo"/>); false for <c>@tr</c>.</summary>
    public bool      IsSpan { get; }
    public ulong     Hi     { get; }
    public ulong     Lo     { get; }

    /// <summary>
    /// The property spelling of the <see cref="CompareNode"/> this replaced and the
    /// CANONICAL rendering of its literal (lowercase hex, the spelling
    /// <c>IndexWalk</c> files under), so the index-hint builders emit the value the index
    /// actually holds — the cold prefilter still narrows by the <c>@tr</c> bucket, whatever
    /// case the user typed.
    /// </summary>
    public string    Property  { get; }
    public string    Canonical { get; }

    public TraceIdCompareNode(CompareOp op, bool isSpan, ulong hi, ulong lo, string property)
    {
        Op        = op;
        IsSpan    = isSpan;
        Hi        = hi;
        Lo        = lo;
        Property  = property;
        Canonical = isSpan
            ? Ameto.Core.TraceIdHelper.FormatSpanId(lo) ?? new string('0', 16)
            : Ameto.Core.TraceIdHelper.FormatTraceId(hi, lo) ?? new string('0', 32);
    }
}

// ── String predicates ─────────────────────────────────────────────────────────

/// <summary>@mt like '%hello%'  or  Prop like 'prefix%'</summary>
public sealed class LikeNode : FilterNode
{
    public string Property { get; }
    public string Pattern  { get; }

    // Pre-computed at parse time to avoid per-event allocations in hot path:
    internal readonly string PatternLower; // ToLowerInvariant once, not per event
    internal readonly bool   IsMatchAll;   // pattern == "%"
    internal readonly bool   IsLiteral;    // no % or _ wildcards — plain equality

    /// <summary>Which vectorisable shape the pattern reduced to, or <c>None</c>.</summary>
    internal readonly LikeShape Shape;

    /// <summary>The literal between the leading/trailing <c>%</c>, already lowercased.</summary>
    internal readonly string Affix;

    /// <summary>
    /// Whether <see cref="Affix"/> is pure ASCII. Only then may the evaluator answer with
    /// <c>Contains/StartsWith/EndsWith(OrdinalIgnoreCase)</c>: over ASCII the two foldings
    /// agree exactly (A–Z ↔ a–z and nothing else), so the fast answer is the same answer.
    /// Outside ASCII they do NOT agree — <c>OrdinalIgnoreCase</c> leaves the Kelvin sign
    /// unequal to <c>k</c> while <c>ToLowerInvariant</c>, which lowered this pattern, folds
    /// them together — so anything non-ASCII on either side keeps the folding matcher.
    ///
    /// <para>Note this is computed from the LOWERED pattern, not the one the user typed: a
    /// non-ASCII character can lower to an ASCII one (U+0130 → <c>i</c>), and it is the
    /// lowered form the comparison actually uses.</para>
    /// </summary>
    internal readonly bool AffixAscii;

    /// <summary>The property has a <c>[%]</c>: the predicate holds when it holds at some element (read once, here).</summary>
    internal bool AnyElement { get; }

    /// <summary>What the evaluator finds the property's value under in the bytes of a row (<see cref="FilterEvaluator.KeyOf"/>).</summary>
    internal string? Key { get; }

    public LikeNode(string property, string pattern)
    {
        Property     = property;
        Key          = FilterEvaluator.KeyOf(property);
        AnyElement   = PropertyPath.HasAnyElement(property);
        Pattern      = pattern;
        PatternLower = pattern.ToLowerInvariant();
        IsMatchAll   = PatternLower == "%";
        IsLiteral    = !IsMatchAll && !PatternLower.Contains('%') && !PatternLower.Contains('_');

        (Shape, Affix) = Classify(PatternLower, IsMatchAll);
        AffixAscii     = System.Text.Ascii.IsValid(Affix);
    }

    /// <summary>
    /// Reduces <c>%lit%</c> / <c>lit%</c> / <c>%lit</c> / <c>lit</c> to a shape plus its
    /// literal. Anything with a wildcard left INSIDE the literal — <c>%a%b%</c>, <c>%a_b%</c> —
    /// is <see cref="LikeShape.None"/> and keeps the general matcher; there is no escape
    /// character in this dialect, so a <c>_</c> in the middle is always a wildcard.
    /// </summary>
    private static (LikeShape Shape, string Affix) Classify(string patternLower, bool isMatchAll)
    {
        if (isMatchAll) return (LikeShape.None, string.Empty);

        bool lead  = patternLower.Length > 0 && patternLower[0]  == '%';
        bool trail = patternLower.Length > 1 && patternLower[^1] == '%';

        int start = lead  ? 1 : 0;
        int end   = trail ? patternLower.Length - 1 : patternLower.Length;
        if (end < start) return (LikeShape.None, string.Empty);

        var core = patternLower.AsSpan(start, end - start);
        if (core.IndexOfAny('%', '_') >= 0) return (LikeShape.None, string.Empty);

        string affix = core.ToString();
        return (lead, trail) switch
        {
            (true,  true)  => (LikeShape.Contains,   affix),
            (false, true)  => (LikeShape.StartsWith, affix),
            (true,  false) => (LikeShape.EndsWith,   affix),
            _              => (LikeShape.Equals,     affix),
        };
    }
}

/// <summary>
/// The shape a LIKE pattern reduced to at compile time. <c>None</c> means "it has wildcards
/// the span operations cannot express" and sends the value to the general matcher.
/// </summary>
internal enum LikeShape : byte
{
    None = 0,
    Equals,
    StartsWith,
    EndsWith,
    Contains,
}

/// <summary>@mt ci_startsWith 'Hello'  (case-insensitive prefix)</summary>
public sealed class StartsWithNode : FilterNode
{
    public string  Property        { get; }
    public string  Prefix          { get; }
    public bool    CaseInsensitive { get; }
    /// <summary>The property has a <c>[%]</c>: the predicate holds when it holds at some element (read once, here).</summary>
    internal bool AnyElement { get; }
    /// <summary>What the evaluator finds the property's value under in the bytes of a row (<see cref="FilterEvaluator.KeyOf"/>).</summary>
    internal string? Key { get; }
    public StartsWithNode(string property, string prefix, bool ci = true)
    {
        Property        = property;
        Key             = FilterEvaluator.KeyOf(property);
        AnyElement      = PropertyPath.HasAnyElement(property);
        Prefix          = prefix;
        CaseInsensitive = ci;
    }
}

/// <summary>@mt ci_contains 'hello'  (case-insensitive contains)</summary>
public sealed class ContainsNode : FilterNode
{
    public string Property        { get; }
    public string Text            { get; }
    public bool   CaseInsensitive { get; }
    /// <summary>The property has a <c>[%]</c>: the predicate holds when it holds at some element (read once, here).</summary>
    internal bool AnyElement { get; }
    /// <summary>What the evaluator finds the property's value under in the bytes of a row (<see cref="FilterEvaluator.KeyOf"/>).</summary>
    internal string? Key { get; }
    public ContainsNode(string property, string text, bool ci = true)
    {
        Property        = property;
        Key             = FilterEvaluator.KeyOf(property);
        AnyElement      = PropertyPath.HasAnyElement(property);
        Text            = text;
        CaseInsensitive = ci;
    }
}

/// <summary>@mt endsWith 'done'  or  ci_endsWith equivalent via CaseInsensitive=true.</summary>
public sealed class EndsWithNode : FilterNode
{
    public string Property        { get; }
    public string Suffix          { get; }
    public bool   CaseInsensitive { get; }
    /// <summary>The property has a <c>[%]</c>: the predicate holds when it holds at some element (read once, here).</summary>
    internal bool AnyElement { get; }
    /// <summary>What the evaluator finds the property's value under in the bytes of a row (<see cref="FilterEvaluator.KeyOf"/>).</summary>
    internal string? Key { get; }
    public EndsWithNode(string property, string suffix, bool ci = false)
    {
        Property        = property;
        Key             = FilterEvaluator.KeyOf(property);
        AnyElement      = PropertyPath.HasAnyElement(property);
        Suffix          = suffix;
        CaseInsensitive = ci;
    }
}

// ── Scalar function compare nodes ───────────────────────────────────────────

public abstract class CoalesceArgNode { }

public sealed class CoalescePropertyArgNode : CoalesceArgNode
{
    public string Property { get; }
    public CoalescePropertyArgNode(string property) => Property = property;
}

public sealed class CoalesceLiteralArgNode : CoalesceArgNode
{
    public object? Value { get; }
    public CoalesceLiteralArgNode(object? value) => Value = value;
}

public sealed class LengthCompareNode : FilterNode
{
    public string    Property { get; }
    public CompareOp Op       { get; }
    public object?   Value    { get; }
    public LengthCompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op       = op;
        Value    = value;
    }
}

public sealed class ToJsonCompareNode : FilterNode
{
    public string    Property { get; }
    public CompareOp Op       { get; }
    public object?   Value    { get; }
    public ToJsonCompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op       = op;
        Value    = value;
    }
}

public sealed class FromJsonCompareNode : FilterNode
{
    public string    Property { get; }
    public CompareOp Op       { get; }
    public object?   Value    { get; }
    public FromJsonCompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op       = op;
        Value    = value;
    }
}

/// <summary>fromJson(Prop).path = value  — direct comparison after path navigation.</summary>
public sealed class FromJsonPathCompareNode : FilterNode
{
    public string    Property { get; }
    public string[]  Path     { get; }
    public CompareOp Op       { get; }
    public object?   Value    { get; }
    public FromJsonPathCompareNode(string property, string[] path, CompareOp op, object? value)
    {
        Property = property;
        Path     = path;
        Op       = op;
        Value    = value;
    }
}

/// <summary>fromJson(Prop).path like 'pattern%'</summary>
public sealed class FromJsonPathLikeNode : FilterNode
{
    public string   Property { get; }
    public string[] Path     { get; }
    public string   Pattern  { get; }
    public FromJsonPathLikeNode(string property, string[] path, string pattern)
    {
        Property = property;
        Path     = path;
        Pattern  = pattern;
    }
}

/// <summary>fromJson(Prop).path in ['a','b']</summary>
public sealed class FromJsonPathInNode : FilterNode
{
    public string    Property { get; }
    public string[]  Path     { get; }
    public object?[] Values   { get; }
    public FromJsonPathInNode(string property, string[] path, object?[] values)
    {
        Property = property;
        Path     = path;
        Values   = values;
    }
}

/// <summary>has(fromJson(Prop).path)  — field existence check inside parsed JSON.</summary>
public sealed class FromJsonPathHasNode : FilterNode
{
    public string   Property { get; }
    public string[] Path     { get; }
    public FromJsonPathHasNode(string property, string[] path)
    {
        Property = property;
        Path     = path;
    }
}

public enum FromJsonPathPredicateKind { StartsWith, Contains, EndsWith }

/// <summary>startsWith/contains/endsWith on a navigated fromJson path field.</summary>
public sealed class FromJsonPathStringPredicateNode : FilterNode
{
    public string                    Property        { get; }
    public string[]                  Path            { get; }
    public string                    Arg             { get; }
    public bool                      CaseInsensitive { get; }
    public FromJsonPathPredicateKind Kind            { get; }
    public FromJsonPathStringPredicateNode(string property, string[] path, string arg, bool ci, FromJsonPathPredicateKind kind)
    {
        Property        = property;
        Path            = path;
        Arg             = arg;
        CaseInsensitive = ci;
        Kind            = kind;
    }
}

public sealed class CoalesceCompareNode : FilterNode
{
    public IReadOnlyList<CoalesceArgNode> Args { get; }
    public CompareOp                       Op   { get; }
    public object?                         Value { get; }
    public CoalesceCompareNode(IReadOnlyList<CoalesceArgNode> args, CompareOp op, object? value)
    {
        Args  = args;
        Op    = op;
        Value = value;
    }
}

public sealed class ToLowerCompareNode : FilterNode
{
    public string Property { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public ToLowerCompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op       = op;
        Value    = value;
    }
}

public sealed class ToUpperCompareNode : FilterNode
{
    public string Property { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public ToUpperCompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op       = op;
        Value    = value;
    }
}

public sealed class ToNumberCompareNode : FilterNode
{
    public string Property { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public ToNumberCompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op       = op;
        Value    = value;
    }
}

public sealed class SubstringCompareNode : FilterNode
{
    public string Property { get; }
    public int Start       { get; }
    public int? Length     { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public SubstringCompareNode(string property, int start, int? length, CompareOp op, object? value)
    {
        Property = property;
        Start    = start;
        Length   = length;
        Op       = op;
        Value    = value;
    }
}

public sealed class IndexOfCompareNode : FilterNode
{
    public string Property  { get; }
    public string Substring { get; }
    public bool LastIndex   { get; }
    public CompareOp Op     { get; }
    public object? Value    { get; }
    public IndexOfCompareNode(string property, string substring, bool lastIndex, CompareOp op, object? value)
    {
        Property  = property;
        Substring = substring;
        LastIndex = lastIndex;
        Op        = op;
        Value     = value;
    }
}

public sealed class ReplaceCompareNode : FilterNode
{
    public string Property    { get; }
    public string Substring   { get; }
    public string Replacement { get; }
    public CompareOp Op       { get; }
    public object? Value      { get; }
    public ReplaceCompareNode(string property, string substring, string replacement, CompareOp op, object? value)
    {
        Property    = property;
        Substring   = substring;
        Replacement = replacement;
        Op          = op;
        Value       = value;
    }
}

public abstract class ConcatArgNode { }

public sealed class ConcatPropertyArgNode : ConcatArgNode
{
    public string Property { get; }
    public ConcatPropertyArgNode(string property) => Property = property;
}

public sealed class ConcatLiteralArgNode : ConcatArgNode
{
    public object? Value { get; }
    public ConcatLiteralArgNode(object? value) => Value = value;
}

public sealed class ConcatCompareNode : FilterNode
{
    public IReadOnlyList<ConcatArgNode> Args { get; }
    public CompareOp Op                      { get; }
    public object? Value                     { get; }
    public ConcatCompareNode(IReadOnlyList<ConcatArgNode> args, CompareOp op, object? value)
    {
        Args  = args;
        Op    = op;
        Value = value;
    }
}

public sealed class TypeOfCompareNode : FilterNode
{
    public string Property { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public TypeOfCompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op       = op;
        Value    = value;
    }
}

public sealed class ElementAtCompareNode : FilterNode
{
    public string Property { get; }
    public object? Index   { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public ElementAtCompareNode(string property, object? index, CompareOp op, object? value)
    {
        Property = property;
        Index    = index;
        Op       = op;
        Value    = value;
    }
}

public sealed class KeysCompareNode : FilterNode
{
    public string Property { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public KeysCompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op       = op;
        Value    = value;
    }
}

public sealed class ValuesCompareNode : FilterNode
{
    public string Property { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public ValuesCompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op       = op;
        Value    = value;
    }
}

public sealed class RoundCompareNode : FilterNode
{
    public string Property { get; }
    public int Places      { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public RoundCompareNode(string property, int places, CompareOp op, object? value)
    {
        Property = property;
        Places   = places;
        Op       = op;
        Value    = value;
    }
}

public sealed class NowCompareNode : FilterNode
{
    public CompareOp Op  { get; }
    public object? Value { get; }
    public NowCompareNode(CompareOp op, object? value)
    {
        Op    = op;
        Value = value;
    }
}

public sealed class DateTimeCompareNode : FilterNode
{
    public string Property { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public DateTimeCompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op       = op;
        Value    = value;
    }
}

public sealed class ToIsoStringCompareNode : FilterNode
{
    public string Property { get; }
    public int? OffsetHours { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public ToIsoStringCompareNode(string property, int? offsetHours, CompareOp op, object? value)
    {
        Property = property;
        OffsetHours = offsetHours;
        Op       = op;
        Value    = value;
    }
}

/// <summary>The parts <c>datePart()</c> reads; any other is refused where the filter is read.</summary>
public enum DatePart : byte { Year, Month, Day, Hour, Minute, Second, Weekday }

public sealed class DatePartCompareNode : FilterNode
{
    public string Property { get; }
    /// <summary>The part as the filter writes it.</summary>
    public string Part     { get; }
    /// <summary>The part read once, by the parser: no text is compared per event.</summary>
    public DatePart Kind   { get; }
    public int? OffsetHours { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public DatePartCompareNode(string property, string part, DatePart kind, int? offsetHours, CompareOp op, object? value)
    {
        Property = property;
        Part = part;
        Kind = kind;
        OffsetHours = offsetHours;
        Op = op;
        Value = value;
    }
}

public sealed class TimeOfDayCompareNode : FilterNode
{
    public string Property { get; }
    public int OffsetHours { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public TimeOfDayCompareNode(string property, int offsetHours, CompareOp op, object? value)
    {
        Property = property;
        OffsetHours = offsetHours;
        Op = op;
        Value = value;
    }
}

public sealed class TimeSpanCompareNode : FilterNode
{
    public string Property { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public TimeSpanCompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op = op;
        Value = value;
    }
}

public sealed class TotalMillisecondsCompareNode : FilterNode
{
    public string Property { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public TotalMillisecondsCompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op = op;
        Value = value;
    }
}

public sealed class ToTimeStringCompareNode : FilterNode
{
    public string Property { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public ToTimeStringCompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op = op;
        Value = value;
    }
}

public sealed class ToHexStringCompareNode : FilterNode
{
    public string Property { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public ToHexStringCompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op = op;
        Value = value;
    }
}

public sealed class BucketCompareNode : FilterNode
{
    public string Property { get; }
    public double Error    { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public BucketCompareNode(string property, double error, CompareOp op, object? value)
    {
        Property = property;
        Error = error;
        Op = op;
        Value = value;
    }
}

public sealed class OffsetInCompareNode : FilterNode
{
    public string TimeZoneId { get; }
    public string InstantProperty { get; }
    public CompareOp Op      { get; }
    public object? Value     { get; }
    public OffsetInCompareNode(string timeZoneId, string instantProperty, CompareOp op, object? value)
    {
        TimeZoneId = timeZoneId;
        InstantProperty = instantProperty;
        Op = op;
        Value = value;
    }
}

public sealed class ArrivedCompareNode : FilterNode
{
    public string Property { get; }
    public CompareOp Op    { get; }
    public object? Value   { get; }
    public ArrivedCompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op = op;
        Value = value;
    }
}

// ── Level shorthand ───────────────────────────────────────────────────────────

/// <summary>@l = 'Error'  (sugar — resolved by parser from bare level names)</summary>
public sealed class LevelNode : FilterNode
{
    public Ameto.Core.LogLevel Level { get; }
    public LevelNode(Ameto.Core.LogLevel level) => Level = level;
}

// ── Existence ─────────────────────────────────────────────────────────────────

/// <summary>IsDefined(PropName)</summary>
public sealed class IsDefinedNode : FilterNode
{
    public string Property { get; }
    /// <summary>The property has a <c>[%]</c>: the predicate holds when it holds at some element (read once, here).</summary>
    internal bool AnyElement { get; }
    /// <summary>What the evaluator finds the property's value under in the bytes of a row (<see cref="FilterEvaluator.KeyOf"/>).</summary>
    internal string? Key { get; }
    public IsDefinedNode(string property)
    {
        Property   = property;
        AnyElement = PropertyPath.HasAnyElement(property);
        Key        = FilterEvaluator.KeyOf(property);
    }
}

/// <summary>Has(PropName)  — alias for IsDefined</summary>
public sealed class HasNode : FilterNode
{
    public string Property { get; }
    /// <summary>The property has a <c>[%]</c>: the predicate holds when it holds at some element (read once, here).</summary>
    internal bool AnyElement { get; }
    /// <summary>What the evaluator finds the property's value under in the bytes of a row (<see cref="FilterEvaluator.KeyOf"/>).</summary>
    internal string? Key { get; }
    public HasNode(string property)
    {
        Property   = property;
        AnyElement = PropertyPath.HasAnyElement(property);
        Key        = FilterEvaluator.KeyOf(property);
    }
}

// ── In list ───────────────────────────────────────────────────────────────────

/// <summary>Level in ['Error', 'Fatal']</summary>
public sealed class InNode : FilterNode
{
    public string    Property { get; }
    public object?[] Values   { get; }
    /// <summary>The property has a <c>[%]</c>: the predicate holds when it holds at some element (read once, here).</summary>
    internal bool AnyElement { get; }
    /// <summary>What the evaluator finds the property's value under in the bytes of a row (<see cref="FilterEvaluator.KeyOf"/>).</summary>
    internal string? Key { get; }
    /// <summary>The texts the values are matched as (<see cref="FilterEvaluator.InItemText"/>), made here and not for each row.</summary>
    internal string[] Texts { get; }
    public InNode(string property, object?[] values)
    {
        Property   = property;
        Key        = FilterEvaluator.KeyOf(property);
        Values     = values;
        Texts      = Array.ConvertAll(values, FilterEvaluator.InItemText);
        AnyElement = PropertyPath.HasAnyElement(property);
    }
}

// ── Wildcard ──────────────────────────────────────────────────────────────────

/// <summary>Match-all — returned when filter string is null/empty.</summary>
public sealed class MatchAllNode : FilterNode { }

// ── Free-text search ──────────────────────────────────────────────────────────

/// <summary>
/// Bare free-text search — produced by the parser when the user types plain words
/// into the filter box (e.g. <c>balance</c> or <c>user balance</c>) rather than a
/// structured expression. Matches when EVERY term is found, case-insensitively and
/// as a substring, in one of the event's trigram-indexed text fields: the message
/// template, the exception type/message, or any (recursively flattened) string
/// property value.
///
/// Terms of 3+ characters are surfaced as trigram hints
/// (<see cref="CompiledFilter.GetTrigramHints"/>), so cold-tier segments are skipped
/// via the index instead of decompressed and scanned — that is what keeps the search
/// fast. The matched field set is deliberately kept identical to what
/// <c>IndexWalk</c> hands the index as text, so index-accelerated
/// (cold-tier) and full-scan (hot-tier) queries always return the same events.
/// </summary>
public sealed class FreeTextNode : FilterNode
{
    /// <summary>Search terms — AND semantics, all must match. Original case preserved.</summary>
    public string[] Terms { get; }
    public FreeTextNode(string[] terms) => Terms = terms;
}

// ── New scalar nodes ──────────────────────────────────────────────────────────

/// <summary>fromXml(Prop, 'xpath') op value — extract value via XPath from XML string property.</summary>
public sealed class FromXmlCompareNode : FilterNode
{
    public string    Property { get; }
    public string    XPath    { get; }
    public CompareOp Op       { get; }
    public object?   Value    { get; }
    public FromXmlCompareNode(string property, string xpath, CompareOp op, object? value)
    {
        Property = property;
        XPath    = xpath;
        Op       = op;
        Value    = value;
    }
}

/// <summary>fromBase64(Prop) op value — decode Base64 string then compare.</summary>
public sealed class FromBase64CompareNode : FilterNode
{
    public string    Property { get; }
    public CompareOp Op       { get; }
    public object?   Value    { get; }
    public FromBase64CompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op       = op;
        Value    = value;
    }
}

/// <summary>toBase64(Prop) op value — encode property value as Base64 then compare.</summary>
public sealed class ToBase64CompareNode : FilterNode
{
    public string    Property { get; }
    public CompareOp Op       { get; }
    public object?   Value    { get; }
    public ToBase64CompareNode(string property, CompareOp op, object? value)
    {
        Property = property;
        Op       = op;
        Value    = value;
    }
}

/// <summary>regexMatch(Prop, '/pattern/') — returns true when the property matches.</summary>
public sealed class RegexMatchNode : FilterNode
{
    public string Property { get; }
    public string Pattern  { get; }
    public bool   IgnoreCase { get; }

    /// <summary>Compiled once here rather than per event — see <see cref="FilterRegex"/>.</summary>
    public System.Text.RegularExpressions.Regex Compiled { get; }

    /// <summary>The property has a <c>[%]</c>: the predicate holds when it holds at some element (read once, here).</summary>
    internal bool AnyElement { get; }
    public RegexMatchNode(string property, string pattern, bool ignoreCase = false)
    {
        Property   = property;
        AnyElement = PropertyPath.HasAnyElement(property);
        Pattern    = pattern;
        IgnoreCase = ignoreCase;
        Compiled   = FilterRegex.Compile(pattern, ignoreCase);
    }
}

/// <summary>regexExtract(Prop, '/pattern/', group?) op value — extract a regex capture group then compare.</summary>
public sealed class RegexExtractCompareNode : FilterNode
{
    public string    Property { get; }
    public string    Pattern  { get; }
    public int       Group    { get; }
    public bool      IgnoreCase { get; }
    public CompareOp Op       { get; }
    public object?   Value    { get; }

    /// <summary>Compiled once here rather than per event — see <see cref="FilterRegex"/>.</summary>
    public System.Text.RegularExpressions.Regex Compiled { get; }

    public RegexExtractCompareNode(string property, string pattern, int group, bool ignoreCase, CompareOp op, object? value)
    {
        Property   = property;
        Pattern    = pattern;
        Group      = group;
        IgnoreCase = ignoreCase;
        Op         = op;
        Value      = value;
        Compiled   = FilterRegex.Compile(pattern, ignoreCase);
    }
}
