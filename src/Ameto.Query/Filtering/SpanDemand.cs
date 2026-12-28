using System.Text.Unicode;
using Ameto.Indexing;

namespace Ameto.Query.Filtering;

/// <summary>
/// WHAT A FILTER REQUIRES OF EVERY SPAN IT MATCHES, as far as a store can use it to pass over the others unread: a span that
/// does not meet it is one the filter does not match. The other way round nothing is said: one that does is still the
/// filter's to judge.
///
/// <para>Put together as the filter puts its conditions together. A condition nothing is known of is left out of an
/// <c>and</c>, whose other parts are required all the same; an <c>or</c> it leaves with no demand, for a span may match through
/// it alone. A <c>not</c> has none.</para>
/// </summary>
public abstract record SpanDemand
{
    private SpanDemand() { }

    public sealed record All(IReadOnlyList<SpanDemand> Parts) : SpanDemand;

    public sealed record Any(IReadOnlyList<SpanDemand> Parts) : SpanDemand;

    /// <summary>There is no such span: the filter asks for a value in a field that only an event has.</summary>
    public sealed record Impossible : SpanDemand;

    /// <summary>The span's name, whatever the case.</summary>
    public sealed record Named(string Name) : SpanDemand;

    /// <summary>Its service, whatever the case.</summary>
    public sealed record InService(string Service) : SpanDemand;

    /// <summary>As the filter spells it; it may be no status at all, and then there is no such span.</summary>
    public sealed record OfStatus(string Status) : SpanDemand;

    /// <summary>The same of its kind.</summary>
    public sealed record OfKind(string Kind) : SpanDemand;

    /// <summary>
    /// How long it took, in nanoseconds, and null where the filter does not say. A little under what it says at one end and a
    /// little over at the other, for its milliseconds are not whole nanoseconds.
    /// </summary>
    public sealed record Lasting(long? Least, long? Greatest) : SpanDemand;

    /// <summary>The first span of a trace, which has no parent.</summary>
    public sealed record First : SpanDemand;

    /// <summary>
    /// A value that is not nil under the attribute <paramref name="Key"/>, or a list or a nested map under <paramref name="Within"/>
    /// with the value somewhere in it; either is null where the name cannot be read so.
    /// </summary>
    /// <param name="Value">The value as a text, whatever its case, a number and a bool as they are written; null when it can be another. A list has it among its elements.</param>
    /// <param name="Least">Of a value that is a number, which neither a NaN nor a bool is then. A text is ordered by its letters, and can be any.</param>
    /// <param name="Greatest">The same.</param>
    public sealed record WithAttribute(
        string? Key, string? Within, string? Value = null, double Least = double.NegativeInfinity, double Greatest = double.PositiveInfinity) : SpanDemand;

    // ── Out of a filter ───────────────────────────────────────────────────

    /// <summary>The one trace the spans are of, when the filter names one.</summary>
    public static (ulong Hi, ulong Lo)? OneTrace(CompiledFilter filter)
    {
        foreach (var part in Chain(filter.Root, and: true))
            if (part is TraceIdCompareNode { IsSpan: false, Op: CompareOp.Eq } trace) return (trace.Hi, trace.Lo);
        return null;
    }

    /// <summary>What <paramref name="filter"/> requires; null when nothing is known of it.</summary>
    public static SpanDemand? Of(CompiledFilter filter) => Of(filter.Root);

    private static SpanDemand? Of(FilterNode node)
    {
        switch (node)
        {
            case AndNode:
            {
                var parts = new List<SpanDemand>();
                foreach (var part in Chain(node, and: true))
                    if (Of(part) is { } demand) parts.Add(demand);
                return parts.Count switch { 0 => null, 1 => parts[0], _ => new All(parts) };
            }

            case OrNode:
            {
                var branches = Chain(node, and: false);
                var demands  = new SpanDemand[branches.Count];
                if (branches.Count > CompiledFilter.MaxAlternatives) return null;
                for (int i = 0; i < demands.Length; i++)
                    if (Of(branches[i]) is { } demand) demands[i] = demand;
                    else return null;
                return new Any(demands);
            }

            case CompareNode { RightProperty: null } compare: return OfCompare(compare);
            case InNode list:                                 return OfList(list);
            case HasNode { Property: var property }:          return OfPresence(property);
            case IsDefinedNode { Property: var property }:    return OfPresence(property);
            case LikeNode { Property: var property }:         return OfPresence(property);
            case StartsWithNode { Property: var property }:   return OfPresence(property);
            case ContainsNode { Property: var property }:     return OfPresence(property);
            case EndsWithNode { Property: var property }:     return OfPresence(property);
            case LevelNode:                                   return new Impossible();
            case NotNode { Operand: HasNode { Property: SpanFields.Parent } }: return new First();
            default:                                          return null;
        }
    }

    /// <summary>The operands of a chain of one connective, left to right. Without recursion: a chain is as long as the filter.</summary>
    private static List<FilterNode> Chain(FilterNode node, bool and)
    {
        var operands = new List<FilterNode>();
        var left     = new Stack<FilterNode>();
        left.Push(node);
        while (left.TryPop(out var next))
            switch (next)
            {
                case AndNode both when and:   left.Push(both.Right);   left.Push(both.Left);   break;
                case OrNode either when !and: left.Push(either.Right); left.Push(either.Left); break;
                default:                      operands.Add(next); break;
            }
        return operands;
    }

    private static SpanDemand? OfCompare(CompareNode compare)
    {
        // Not there is null: `= null` finds it, `!= null` what is there, and `!=` anything else both.
        if (compare.Value is not { } value)
            return compare.Op switch
            {
                CompareOp.Ne                                     => OfPresence(compare.Property),
                CompareOp.Eq when compare.Property is SpanFields.Parent => new First(),
                _                                                => null,
            };
        if (compare.Op is CompareOp.Ne) return compare.AnyElement ? OfPresence(compare.Property) : null;
        if (compare.Op is CompareOp.Eq) return OfEqual(compare.Property, value);

        if (compare.Property is SpanFields.Duration) return OfDuration(compare.Op, value);
        if (!IndexValueForms.TryDoubleBounds(value, out double floor, out double ceiling)
            || OfPresence(compare.Property) is not WithAttribute { Key: not null } there) return OfPresence(compare.Property);
        return compare.Op switch
        {
            CompareOp.Gt => there with { Least = Math.Abs(floor) < ExactInDouble ? Math.BitIncrement(floor) : floor },
            CompareOp.Ge => there with { Least = floor },
            CompareOp.Lt => there with { Greatest = Math.Abs(ceiling) < ExactInDouble ? Math.BitDecrement(ceiling) : ceiling },
            _            => there with { Greatest = ceiling },
        };
    }

    /// <summary>
    /// Up to here a double holds every integer, so a number greater than another is a greater double too: <c>a > 0</c> is not
    /// true of a page of noughts. Past it an integer may be kept as the very double it is compared with.
    /// </summary>
    private const double ExactInDouble = 1L << 53;

    /// <summary>One value of a list, as the equality with that value would find it.</summary>
    private static SpanDemand? OfList(InNode list)
    {
        if (OfPresence(list.Property) is (Impossible or WithAttribute { Key: null }) and { } only) return only;
        bool isService = IsService(list.Property);
        if (list.Values.Length == 0 || (list.Values.Length > CompiledFilter.MaxAlternatives && !isService)) return null;

        var each = new SpanDemand[list.Values.Length];
        for (int i = 0; i < each.Length; i++)
            if (list.Values[i] is { } value && OfEqual(list.Property, value) is { } demand) each[i] = demand;
            else return null;
        return each.Length == 1 ? each[0] : new Any(each);
    }

    /// <summary>The property is <paramref name="value"/>, which is no null.</summary>
    private static SpanDemand? OfEqual(string property, object value)
    {
        switch (property)
        {
            case SpanFields.Name:     return new Named(FilterEvaluator.LiteralText(value));
            case SpanFields.Status:   return new OfStatus(FilterEvaluator.LiteralText(value));
            case SpanFields.Kind:     return new OfKind(FilterEvaluator.LiteralText(value));
            case SpanFields.Duration: return OfDuration(CompareOp.Eq, value);
        }
        if (IsService(property)) return new InService(FilterEvaluator.LiteralText(value));

        // A number of another type than the grammar makes is one whose text may read as its neighbour.
        return OfPresence(property) is WithAttribute { Key: not null } there && value is string or bool or long or double
            ? there with { Value = FilterEvaluator.LiteralText(value) }
            : OfPresence(property);
    }

    private static Lasting? OfDuration(CompareOp op, object value)
    {
        if (value is not (long or double)) return null;
        double nanos = Convert.ToDouble(value) * 1e6;
        if (!double.IsFinite(nanos)) return null;
        double slack = 1 + Math.Abs(nanos) * 1e-12;
        return new Lasting(op is CompareOp.Lt or CompareOp.Le ? null : (long)(nanos - slack),
                           op is CompareOp.Gt or CompareOp.Ge ? null : (long)(nanos + slack));
    }

    /// <summary>
    /// The property is there. Null of a field that a span always has, or may lack where nothing here says so, and of a path whose
    /// last part is empty; <see cref="Impossible"/> of a field it never has.
    /// </summary>
    private static SpanDemand? OfPresence(string property)
    {
        if (BuiltinFields.TryResolve(property, out var field)) return SpanFields.Shares(field) ? null : new Impossible();
        if (SpanFields.IsOwn(property)) return null;
        if (property.EndsWith(PropertyPath.Separator)) return null;   // read as what is before it, whatever that is: a['']

        // A dotted name is read two ways: a walk that begins at its first segment, else one key with the dots in it.
        int     first  = property.IndexOf(PropertyPath.Separator);
        string? key    = first < 0 ? property : PropertyPath.MayBeFlatKey(property) ? property.Replace(PropertyPath.Separator, '.') : null;
        string? within = first < 0 || PropertyPath.IsIndexSegment(property) ? null : property[..first];
        if ((key ?? within) is null || !IsKey(key) || !IsKey(within)) return null;
        return new WithAttribute(key, within);

        // A name that is empty, or that decoding has changed, stands for others than the one it is spelled as.
        static bool IsKey(string? name) => name is null || (name.Length > 0 && !name.Contains('\uFFFD') && Utf16.IsValid(name));
    }

    private static bool IsService(string property) => BuiltinFields.TryResolve(property, out var field) && field == BuiltinField.ServiceName;
}
