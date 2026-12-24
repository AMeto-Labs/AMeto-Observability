namespace Ameto.Query.Filtering;

/// <summary>What a query reads: the words after <c>from</c>, or <see cref="Events"/> when there are none.</summary>
[Flags]
public enum QuerySource
{
    /// <summary>The log events. The default, so a query without a <c>from</c> means what it always did.</summary>
    Events  = 1,
    /// <summary>The spans of the traces.</summary>
    Spans   = 2,
    Metrics = 4,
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
    /// The sources at <paramref name="pos"/>, after the <c>from</c>: <c>events</c>, <c>spans</c>, or both with a comma, which
    /// is one table of the two. A source the language knows and cannot read yet is refused by name: answered from the events
    /// instead, it would be a wrong table that looks like a right one.
    /// </summary>
    public static QuerySource Read(List<Token> tokens, ref int pos)
    {
        QuerySource all = 0;
        while (true)
        {
            var at = tokens[pos];
            if (at.Kind == TokenKind.Eof)
                throw new FormatException($"'{(all == 0 ? "from" : ",")}' needs a source after it: events or spans.");
            if (at.Kind != TokenKind.Ident || !TryResolve(at.Raw, out var one))
                throw new FormatException($"Unknown source '{at.Raw}' at pos {at.Pos}: a query reads from events, from spans, or from both.");
            if (one == QuerySource.Metrics)
                throw new FormatException(
                    $"'{at.Raw}' at pos {at.Pos} cannot be queried yet: a query reads from events or spans. " +
                    "Metrics are read on the Metrics page.");
            all |= one;
            pos++;
            if (tokens[pos].Kind != TokenKind.Comma) return all;
            pos++;
        }
    }

    /// <summary>A source as a query spells it after <c>from</c>.</summary>
    public static string Written(QuerySource source) => source switch
    {
        QuerySource.Events => "events",
        QuerySource.Spans  => "spans",
        _                  => "events, spans",
    };

    /// <summary>What the rows of a source are called where an answer speaks of them.</summary>
    public static string NameOf(QuerySource source) => source switch
    {
        QuerySource.Events => "events",
        QuerySource.Spans  => "spans",
        _                  => "events and spans",
    };
}
