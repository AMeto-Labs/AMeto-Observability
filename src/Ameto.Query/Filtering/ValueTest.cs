using Ameto.Indexing;

namespace Ameto.Query.Filtering;

/// <summary>
/// One predicate over one property — a comparison with a literal, <c>in</c>, <c>like</c>,
/// <c>startsWith</c>, <c>contains</c>, <c>endsWith</c>, <c>has</c> — as a question about a VALUE
/// rather than about an event: for a reader that knows what the property holds without building
/// the event, which is a page of a segment reading the property's column
/// (<see cref="PageFilter"/>).
///
/// <para>Every answer is the evaluator's. <see cref="FilterEvaluator.HoldsFor"/> is what the
/// evaluator answers for an event whose property reads as a given value, and the answers for
/// nothing, false and true are taken from it once, when the test is built. The answers for a
/// number and for text are needed for every row of a column, with no box and no string made, so
/// they are written out below, each from the member the evaluator itself answers with:
/// <see cref="FilterEvaluator.IntegerHolds"/> and <see cref="FilterEvaluator.DoubleHolds"/> for a
/// number compared, <see cref="FilterEvaluator.TextHolds"/> for text compared,
/// <see cref="FilterEvaluator.InItemHolds"/> for a list, <see cref="FilterEvaluator.LikeMatchFast"/>
/// for a pattern, and the text of a number that <see cref="IndexValueForms.PlainText"/> gives.
/// <c>ValueTestTests</c> holds each of them to <see cref="FilterEvaluator.HoldsFor"/> of the same
/// value, boxed.</para>
/// </summary>
internal sealed class ValueTest
{
    private readonly FilterNode _node;

    // What the node carries, read once: the text of a literal is a string made for every call
    // when the literal is a number, and so is the text of a list's item.
    private readonly object?   _literal;       // a comparison's right side
    private readonly string    _literalText = string.Empty;
    private readonly CompareOp _op;
    private readonly string[]  _items = [];    // an in-list's items, as they are matched

    /// <summary>The answer for a property that is not there, or is nil.</summary>
    public readonly bool ForNothing;

    /// <summary>The answer for a property that is the bool false.</summary>
    public readonly bool ForFalse;

    /// <summary>The answer for a property that is the bool true.</summary>
    public readonly bool ForTrue;

    private static readonly object BoxedTrue = true, BoxedFalse = false;

    private ValueTest(FilterNode node)
    {
        _node      = node;
        ForNothing = FilterEvaluator.HoldsFor(node, null);
        ForFalse   = FilterEvaluator.HoldsFor(node, BoxedFalse);
        ForTrue    = FilterEvaluator.HoldsFor(node, BoxedTrue);

        switch (node)
        {
            case CompareNode cmp:
                _literal     = cmp.Value;
                _literalText = FilterEvaluator.LiteralText(cmp.Value);
                _op          = cmp.Op;
                break;

            case InNode inNode:
                _items = new string[inNode.Values.Length];
                for (int i = 0; i < _items.Length; i++) _items[i] = FilterEvaluator.InItemText(inNode.Values[i]);
                break;
        }
    }

    /// <summary>
    /// The test <paramref name="node"/> makes of one property, and the property; null when the
    /// node is not such a predicate, or compares with something a value cannot be judged against
    /// here: another property, or a literal that is a list.
    /// </summary>
    public static ValueTest? TryBuild(FilterNode node, out string property)
    {
        property = string.Empty;
        if (!FilterEvaluator.IsValueTest(node, out string? name)) return null;

        // A comparison's literal is nothing, a string, a bool or a number. Against anything else
        // (a list, should the grammar grow one) a number is compared structurally and not as a
        // number, which the two numeric answers below do not do.
        if (node is CompareNode { Value: { } literal } && literal is not (string or bool) && !FilterEvaluator.IsNumeric(literal))
            return null;

        property = name;
        return new ValueTest(node);
    }

    /// <summary>The answer for a property that is the integer <paramref name="value"/>.</summary>
    public bool ForInteger(long value)
    {
        switch (_node)
        {
            // Against nothing, every value differs and no more is true of it; against a literal,
            // a number compares as the number it is whatever the literal — text included, which
            // is read as a number or orders with none.
            case CompareNode:
                return _literal is null ? _op is CompareOp.Ne : FilterEvaluator.IntegerHolds(value, _literal, _op);

            case HasNode or IsDefinedNode:
                return true;

            default:
                Span<char> text = stackalloc char[IndexValueForms.MaxNumberTextChars];
                return ForTextOfAValue(text[..IndexValueForms.WritePlainText(value, text)]);
        }
    }

    /// <summary>The answer for a property that is the float <paramref name="value"/>.</summary>
    public bool ForDouble(double value)
    {
        switch (_node)
        {
            case CompareNode:
                return _literal is null ? _op is CompareOp.Ne : FilterEvaluator.DoubleHolds(value, _literal, _op);

            case HasNode or IsDefinedNode:
                return true;

            default:
                Span<char> text = stackalloc char[IndexValueForms.MaxNumberTextChars];
                return ForTextOfAValue(text[..IndexValueForms.WritePlainText(value, text)]);
        }
    }

    /// <summary>The answer for a property that is the string <paramref name="value"/>.</summary>
    public bool ForText(ReadOnlySpan<char> value) => _node switch
    {
        CompareNode              => _literal is null ? _op is CompareOp.Ne : FilterEvaluator.TextHolds(value, _literalText, _op),
        HasNode or IsDefinedNode => true,
        _                        => ForTextOfAValue(value),
    };

    /// <summary>
    /// The predicates that read whatever the property holds as its text — a string as itself, a
    /// number as <see cref="IndexValueForms.PlainText"/> — and judge the text.
    /// </summary>
    private bool ForTextOfAValue(ReadOnlySpan<char> text)
    {
        switch (_node)
        {
            case InNode:
                foreach (string item in _items)
                    if (FilterEvaluator.InItemHolds(text, item)) return true;
                return false;

            case LikeNode like:
                return FilterEvaluator.LikeMatchFast(text, like);

            case StartsWithNode sw:
                return text.StartsWith(sw.Prefix, sw.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

            case ContainsNode ct:
                return text.Contains(ct.Text, ct.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

            case EndsWithNode ew:
                return text.EndsWith(ew.Suffix, ew.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

            default:
                throw new InvalidOperationException($"{_node.GetType().Name} does not judge a value by its text.");
        }
    }
}
