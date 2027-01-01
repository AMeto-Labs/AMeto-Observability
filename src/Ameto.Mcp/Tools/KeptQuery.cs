using System.Text;
using System.Text.Json;
using Ameto.Mcp.Masking;
using Ameto.Query.Filtering;
using ConditionPlaces = Ameto.Query.Filtering.AggregationParser.ConditionPlaces;

namespace Ameto.Mcp.Tools;

/// <summary>
/// The text of a query the AI keeps for people (<c>queries_save</c>), and the same text as the AI reads it back
/// (<c>queries_list</c>).
///
/// <para><b>It is judged as one that runs</b> (<see cref="QueryGuard"/>): whatever <c>logs_query</c> would refuse is refused
/// here in the same words. People run it with their own rights and see the values, so a token in it, which means nothing on
/// the Query page, is replaced by its value — where a search would do so, and nowhere else — and the services a limited
/// profile reads are written into it.</para>
///
/// <para><b>Only a condition is ever changed.</b> The rest is the text as it was written, name for name and line for line. A
/// condition that has to be another is written out from its judged tree, as one that runs is, and the whole text is read back:
/// it has to be the query that was judged.</para>
/// </summary>
internal static class KeptQuery
{
    /// <summary>A longer one could not be run from the page, where it goes in an address.</summary>
    public const int MaxChars = 8_000;

    /// <param name="Reads">What it reads, its subqueries too: what whoever runs it has to be allowed.</param>
    internal sealed record Kept(string? Text, QuerySource Reads, string? Error = null, RefusalKind Kind = RefusalKind.None)
    {
        /// <summary>Whether the profile's services were written into it.</summary>
        public bool Narrowed { get; init; }
    }

    private sealed class RefusedException(string why, RefusalKind kind) : Exception(why)
    {
        public RefusalKind Kind { get; } = kind;
    }

    /// <param name="traces">The traces rules, for a profile that may read spans.</param>
    public static Kept Keep(string? text, MaskingPolicy logs, MaskingPolicy? traces, TokenVault vault, McpProfile profile)
    {
        text = text?.Trim();
        var judged = QueryGuard.Prepare(text, logs, vault, profile, SelectQuery.MaxLimit, traces: traces);
        if (judged.Statement is not { } runs) return new Kept(null, 0, judged.Error, judged.Kind);

        bool narrowed = false;
        FilterNode? Confined(FilterNode? condition)
        {
            var confined = ServiceScope.Confine(condition, profile);
            narrowed |= !ReferenceEquals(confined, condition);
            return confined;
        }

        var policy = QueryGuard.PolicyOf(runs.Source, logs, traces);
        var terms  = QueryGuard.TermsOf(runs.Source, policy, logs, traces, vault, profile, (condition, _) => Confined(condition));
        try
        {
            var (kept, asJudged) = Rewrite(text!, static aside => aside, (condition, isClause) =>
            {
                int words    = 0;   // counted already, all of the query's together
                var prepared = FilterGuard.Prepare(condition, runs.Source, isClause ? terms : terms with { Within = null }, ref words);
                if (prepared.Error is not null) throw new RefusedException(prepared.Error, prepared.Kind);
                if (ServiceScope.FirstUnseen(prepared.Node, profile) is { } service)
                    throw new RefusedException(ServiceScope.Refusal(profile, service, "query"), RefusalKind.Scope);
                return isClause ? Confined(prepared.Node) : prepared.Node;
            });
            if (kept.Length > MaxChars)
                // Not how long it came out: that tells the length of a value a token stood for.
                return new Kept(null, 0, $"The query is too long to be kept: with its tokens as values and the services of this profile written in, it may have at most {MaxChars} characters.", RefusalKind.Input);

            var back = AggregationParser.ParseStatement(kept);
            if (Describe(back, (condition, _) => FilterGuard.Describe(FilterGuard.Read(condition, back.Source))) != asJudged) return NotExact;
            return new Kept(kept, runs.Reads) { Narrowed = narrowed };
        }
        catch (RefusedException refused)                                          { return new Kept(null, 0, refused.Message, refused.Kind); }
        catch (Exception e) when (e is FormatException or InvalidOperationException) { return NotExact; }
    }

    private static readonly Kept NotExact =
        new(null, 0, "The query holds something this server cannot keep exactly as it was asked. Write it more simply.", RefusalKind.Input);

    /// <summary>
    /// A kept query as its profile may read it now: with its values hidden, or null and why it is not shown. The profile may
    /// see less than it did when it was kept.
    /// </summary>
    public static (string? Text, string? Why) Show(string kept, MaskingPolicy logs, MaskingPolicy? traces, McpProfile profile, MaskStats stats)
    {
        try
        {
            var query = AggregationParser.ParseStatement(kept);
            if (traces is null && (query.Reads & QuerySource.Spans) != 0) return (null, "it reads spans, and this profile does not");

            var table = QueryGuard.PolicyOf(query.Source, logs, traces);
            var mask  = new FilterMask(source => source == query.Source ? table : QueryGuard.PolicyOf(source, logs, traces), profile.Services, stats);
            var (text, _) = Rewrite(kept, aside => table.MaskText(aside, stats), (condition, _) =>
            {
                if (condition is null) return null;
                var node = FilterGuard.Read(condition, query.Source);
                return ServiceScope.FirstUnseen(node, profile) is null
                    ? mask.Hide(node, query.Source)
                    : throw new RefusedException("it asks for a service this profile does not see", RefusalKind.Scope);
            });
            return (text, null);
        }
        catch (RefusedException refused) { return (null, refused.Message); }
        catch (Exception e) when (e is not OutOfMemoryException) { return (null, "it cannot be read any more"); }
    }

    /// <summary>
    /// The query with the conditions <paramref name="change"/> gives in the place of its own, and what it says with them
    /// (<see cref="Describe"/>). It is asked of each condition by its text, and — with null — of a <c>where</c> that is not
    /// there; whether it is of that clause, and not inside an aggregate, is the second argument. A condition that says what it
    /// said stays as it was written; the text beside the conditions goes through <paramref name="aside"/>.
    /// </summary>
    private static (string Text, string Says) Rewrite(string text, Func<string, string> aside, Func<string?, bool, FilterNode?> change)
    {
        var query  = AggregationParser.ParseStatement(text, out var places);
        var said   = new Dictionary<(string, bool), string>();
        var sb     = new StringBuilder(text.Length + 80);
        int from   = 0;

        var all = places.InAggregates.ConvertAll(static place => (Place: place, IsClause: false));
        all.Add((places.Where ?? new ConditionPlaces.Condition(places.WhereGoes, ""), true));
        foreach (var (place, isClause) in all.OrderBy(static one => one.Place.At))
        {
            sb.Append(aside(text[from..place.At]));
            from = place.At + place.Text.Length;
            if (place.Text.Length == 0)
            {
                if (change(null, isClause) is not { } added) continue;
                said[("", isClause)] = FilterGuard.Describe(added);
                // On a line of its own where the clauses are.
                char between = text.Contains('\n') ? '\n' : ' ';
                if (sb.Length > 0 && !char.IsWhiteSpace(sb[^1])) sb.Append(between);
                sb.Append("where ").Append(FilterGuard.Write(added, query.Source));
                if (place.At < text.Length) sb.Append(between);
                continue;
            }
            var    was     = FilterGuard.Read(place.Text, query.Source);
            var    now     = change(place.Text, isClause) ?? was;
            string nowSays = said[(place.Text, isClause)] = FilterGuard.Describe(now);
            if (FilterGuard.Describe(was) == nowSays) sb.Append(text, place.At, place.Text.Length);
            else sb.Append(FilterGuard.Write(now, query.Source));
        }
        sb.Append(aside(text[from..]));
        return (sb.ToString(), Describe(query, (condition, isClause) => said[(condition, isClause)], said.GetValueOrDefault(("", true))));
    }

    /// <summary>
    /// All that a query says, as one text: two queries are the same when theirs are. Left out is the name of an aggregate with
    /// a condition in it, which where it was given none is its own text.
    /// </summary>
    /// <param name="said">What a condition says, by its text and by whether it is the one of the <c>where</c> clause.</param>
    /// <param name="added">What a <c>where</c> says that is not in the query yet.</param>
    private static string Describe(QueryStatement query, Func<string, bool, string> said, string? added = null) => JsonSerializer.Serialize(new
    {
        query.Source, query.Reads,
        Where = query.FilterText is { } filter ? said(filter, true) : added,
        Rows = query.Rows is not { } rows ? null : new
        {
            Columns = rows.Columns.Select(Column),
            Order   = rows.OrderBy.Select(static key => new { Of = Column(key.Column), key.Descending }),
            rows.Limit,
        },
        Groups = query.Groups is not { } groups ? null : new
        {
            Keys   = groups.Keys.Select(Column),
            Values = groups.Values.Select(value => new
            {
                value.Kind, Of = value.Field is null ? null : Column(value.Field),
                Where = value.Where is { Expression: { } condition } ? said(condition, false) : null,
                Alias = value.Where is null ? value.Alias : null,
            }),
            Columns = groups.Columns.Select(static column => new { column.IsKey, column.Index }),
            Order   = groups.OrderBy.Select(static key => new { key.Column, key.Descending }),
            groups.Limit,
        },
        Aggregation = query.Aggregation is not { } aggregation ? null : new
        {
            Values  = aggregation.Aggregates.Select(static value => new { value.Kind, value.Property, value.Alias }),
            Keys    = aggregation.Keys.Select(static key => new { key.Property, key.Alias }),
            Columns = query.AggregationColumns.Select(static column => new { column.IsKey, column.Index }),
            aggregation.Limit,
        },
    });

    private static object Column(SelectColumn column) => new { column.Kind, column.Property, column.JsonPath, column.XPath, column.Alias };
}
