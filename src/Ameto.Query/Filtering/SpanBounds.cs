namespace Ameto.Query.Filtering;

/// <summary>
/// What a filter asks of every span it matches, as far as a store can use it to step over the others without reading them:
/// a span outside any of these is one the filter does not match. The other way round nothing is said — a span within them
/// is still the filter's to judge.
///
/// <para>Taken from the conditions that hold all together, and from no branch of an <c>or</c> or a <c>not</c>. Of the
/// attributes there are none: a store files them by one spelling of a value, and a filter has several equal ones.</para>
/// </summary>
public sealed class SpanBounds
{
    public string? Service { get; private set; }

    /// <summary>One of these: a list the filter has the service in, as the scope of an AI profile is.</summary>
    public IReadOnlyList<string>? Services { get; private set; }

    /// <summary>As the filter spells it; it may be no status at all, and then there is no such span.</summary>
    public string? Status { get; private set; }

    /// <summary>In nanoseconds, and a little under what the filter says, whose milliseconds are not whole nanoseconds.</summary>
    public long? LeastDuration { get; private set; }

    /// <summary>The same, and a little over.</summary>
    public long? GreatestDuration { get; private set; }

    /// <summary>Only the first span of a trace, which has no parent.</summary>
    public bool RootOnly { get; private set; }

    /// <summary>The one trace the spans are of.</summary>
    public (ulong Hi, ulong Lo)? Trace { get; private set; }

    public static SpanBounds Of(CompiledFilter filter)
    {
        var bounds = new SpanBounds();
        var left   = new Stack<FilterNode>();
        left.Push(filter.Root);
        while (left.TryPop(out var node))
            switch (node)
            {
                case AndNode and:
                    left.Push(and.Right);
                    left.Push(and.Left);
                    break;
                case TraceIdCompareNode { IsSpan: false, Op: CompareOp.Eq } trace:
                    bounds.Trace = (trace.Hi, trace.Lo);
                    break;
                case CompareNode { RightProperty: null } compare:
                    bounds.Take(compare);
                    break;
                case InNode { AnyElement: false, Values: { Length: > 0 } values } list
                    when BuiltinFields.TryResolve(list.Property, out var field) && field == BuiltinField.ServiceName
                         && Array.TrueForAll(values, static value => value is string):
                    bounds.Services = Array.ConvertAll(values, static value => (string)value!);
                    break;
                case NotNode { Operand: HasNode { Property: SpanFields.Parent } }:
                    bounds.RootOnly = true;
                    break;
            }
        return bounds;
    }

    private void Take(CompareNode compare)
    {
        switch (compare.Property)
        {
            case SpanFields.Status when compare is { Op: CompareOp.Eq, Value: string status }:
                Status = status;
                break;
            case SpanFields.Parent when compare is { Op: CompareOp.Eq, Value: null }:
                RootOnly = true;
                break;
            case SpanFields.Duration when compare.Value is long or double:
                double nanos = Convert.ToDouble(compare.Value) * 1e6;
                if (!double.IsFinite(nanos)) break;
                double slack = 1 + Math.Abs(nanos) * 1e-12;
                if (compare.Op is CompareOp.Eq or CompareOp.Gt or CompareOp.Ge)
                    LeastDuration = Math.Max(LeastDuration ?? long.MinValue, (long)(nanos - slack));
                if (compare.Op is CompareOp.Eq or CompareOp.Lt or CompareOp.Le)
                    GreatestDuration = Math.Min(GreatestDuration ?? long.MaxValue, (long)(nanos + slack));
                break;
            default:
                if (compare is { Op: CompareOp.Eq, Value: string service }
                    && BuiltinFields.TryResolve(compare.Property, out var field) && field == BuiltinField.ServiceName)
                    Service = service;
                break;
        }
    }
}
