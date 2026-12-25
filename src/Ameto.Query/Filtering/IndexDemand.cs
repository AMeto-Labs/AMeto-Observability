namespace Ameto.Query.Filtering;

/// <summary>
/// What a filter requires of every row it matches, in the terms an index files: a tree with
/// equalities, orderings against a number and runs of text at its leaves, put together as the
/// filter puts its predicates together (<see cref="CompiledFilter.IndexDemand"/>).
///
/// <para>A predicate an index holds nothing for has no demand. Under an <c>and</c> it is left
/// out — the other parts are still required of every matching row. Under an <c>or</c> it leaves
/// the whole <c>or</c> without one: a row may match through that part alone, and an index asked
/// for the other parts only would deny it.</para>
///
/// <para>The tree depends on the filter and on how deep the index walked
/// (<see cref="CompiledFilter.ForIndexDepth"/>), not on a section: what a section is asked is
/// made from it once the section's shape is known (<c>QueryExecutor.PageQuestions</c>).</para>
/// </summary>
internal abstract class IndexDemand
{
    private IndexDemand() { }

    /// <summary>
    /// The value filed under <see cref="Key"/> is one of <see cref="Values"/>: <c>P = v</c>,
    /// <c>P in [v, w]</c>, a level keyword, a trace id.
    /// </summary>
    internal sealed class Equal(string key, object?[] values, bool marker = false) : IndexDemand
    {
        /// <summary>
        /// The index bucket the property's values are filed under — or EMPTY for the field whose
        /// value is filed under no bucket a filter can name, the message template: it is asked
        /// for by its text alone.
        /// </summary>
        public string Key { get; } = key;

        /// <summary>The values, none of them null; the predicate holds for a row that has one.</summary>
        public object?[] Values { get; } = values;

        /// <summary>
        /// True for the mark of an exception's presence (<see cref="CompiledFilter.ExceptionPresentHint"/>):
        /// a bucket that holds one value and says nothing of any other, so not a value an
        /// equality on the field is hinted by.
        /// </summary>
        public bool Marker { get; } = marker;
    }

    /// <summary>
    /// The property filed under <see cref="Key"/> holds a number on one side of <see cref="Literal"/>:
    /// <c>P &gt; 5</c>, <c>P &gt;= 5</c>, <c>P &lt; 5</c>, <c>P &lt;= 5</c>.
    /// </summary>
    internal sealed class Range(string key, object literal, CompareOp op) : IndexDemand
    {
        /// <summary>The index bucket the property's values are filed under.</summary>
        public string Key { get; } = key;

        /// <summary>The number compared with: a number by its own type, never text that reads as one.</summary>
        public object Literal { get; } = literal;

        /// <summary>The ordering: <see cref="CompareOp.Lt"/>, <see cref="CompareOp.Le"/>, <see cref="CompareOp.Gt"/> or <see cref="CompareOp.Ge"/>.</summary>
        public CompareOp Op { get; } = op;
    }

    /// <summary>The row holds <see cref="Run"/> somewhere in a text the index files: <c>contains</c>, <c>startsWith</c>, <c>endsWith</c>, a run of a <c>like</c>, a term of free text.</summary>
    internal sealed class Text(string property, string run) : IndexDemand
    {
        /// <summary>The property the predicate reads; empty for free text. A filter of text holds text under no property.</summary>
        public string Property { get; } = property;

        public string Run { get; } = run;
    }

    /// <summary>Every part: an <c>and</c>, flattened — no part is itself an <see cref="All"/>.</summary>
    internal sealed class All(IndexDemand[] parts) : IndexDemand
    {
        public IndexDemand[] Parts { get; } = parts;
    }

    /// <summary>One part or another: an <c>or</c>, flattened, every branch of which has a demand.</summary>
    internal sealed class Any(IndexDemand[] parts) : IndexDemand
    {
        public IndexDemand[] Parts { get; } = parts;
    }
}
