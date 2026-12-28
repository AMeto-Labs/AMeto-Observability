namespace Ameto.Tracing.TraceQL;

/// <summary>
/// AN ATTRIBUTE THAT A FILTER OF ANOTHER LANGUAGE CANNOT DO WITHOUT: what lets the store pass over a page of a file whose
/// index knows of none such. Of a span nothing is said here, so it is true of every one; the filter itself stands beside it
/// (<see cref="AndPredicate"/>), and selects.
///
/// <para>Every span the filter selects has to have a value under <see cref="Key"/> that is not nil and is as the rest says, or a list
/// or a nested map under <see cref="Within"/>, for the value may be in there. A list, a map or bytes under the key itself
/// are never asked further: that language finds in them what TraceQL does not.</para>
/// </summary>
public sealed class SoughtAttributePredicate : SpanPredicate
{
    /// <summary>The attribute's key. Null when the value can only be inside another one.</summary>
    public string? Key { get; init; }

    /// <summary>The key of the list or the map the value may be in. Null when there is none it could be.</summary>
    public string? Within { get; init; }

    /// <summary>The value as a text, whatever its case: a number or a bool is what the text reads as. Null when it can be another.</summary>
    public string? Value { get; init; }

    /// <summary>
    /// A value that is a number is at least this, when it is given; a NaN is not, nor is a bool. A text can be any, whether
    /// or not it reads as a number.
    /// </summary>
    public double Least { get; init; } = double.NegativeInfinity;

    /// <summary>And at most this.</summary>
    public double Greatest { get; init; } = double.PositiveInfinity;

    public override bool? Evaluate(SpanRecord span) => true;

    public override SpanAttributeKeys? AttributesRead => SpanAttributeKeys.None;
}
