namespace Ameto.Query.Filtering;

/// <summary>What a query reads: the word after <c>from</c>, or <see cref="Events"/> when there is none.</summary>
public enum QuerySource
{
    /// <summary>The log events. The default, so a query without a <c>from</c> means what it always did.</summary>
    Events,
    Spans,
    Metrics,
}

/// <summary>
/// The words that may stand after <c>from</c>.
///
/// <para>Not lexer keywords, for the reason none of the clause words is (see
/// <see cref="AggregationParser"/>): <c>events</c> and <c>stream</c> are ordinary names for a
/// property to have. They mean a source only right after a <c>from</c> that heads a clause.</para>
/// </summary>
internal static class QuerySources
{
    /// <summary>
    /// The source a word names, in any case. <c>stream</c> is Seq's own name for its events, so a
    /// query brought over from there reads as it is.
    /// </summary>
    public static bool TryResolve(string word, out QuerySource source)
    {
        switch (word.ToLowerInvariant())
        {
            case "events" or "stream": source = QuerySource.Events;  return true;
            case "spans":              source = QuerySource.Spans;   return true;
            case "metrics":            source = QuerySource.Metrics; return true;
            default:                   source = default;             return false;
        }
    }

    /// <summary>
    /// Refuses a source the language knows and cannot read yet. Said by name, where the query is
    /// read: answered from the events instead, <c>from spans</c> would be a wrong table that looks
    /// like a right one.
    /// </summary>
    public static void RefuseUnreadable(QuerySource source, Token at)
    {
        if (source == QuerySource.Events) return;
        throw new FormatException(
            $"'{at.Raw}' at pos {at.Pos} cannot be queried yet: a query reads from events. " +
            (source == QuerySource.Spans
                ? "Spans are searched on the Traces page."
                : "Metrics are read on the Metrics page."));
    }
}
