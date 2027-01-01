using System.Text;
using System.Text.Json;
using Ameto.Mcp.Masking;
using Ameto.Query.Filtering;
using ConditionPlaces = Ameto.Query.Filtering.AggregationParser.ConditionPlaces;

namespace Ameto.Mcp.Tools;

/// <summary>
/// The text of a query the AI keeps for people (<c>queries_save</c>), and the same with its tokens in it, as the AI reads it
/// back (<c>queries_list</c>).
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
    /// <summary>
    /// A longer one could not be run from the page: it goes in an address, whose line the server cuts off at 8 KB. So it is
    /// counted as it stands there, where a quote takes three characters and a Cyrillic letter six. A token is counted as the
    /// longest value one stands for: a refusal that came of the values would tell how long they are. A value of many letters
    /// that are not Latin may take more, and then the page says that the query is too long to send.
    /// </summary>
    public const int MaxChars = 8_000;

    /// <param name="Text">What people run.</param>
    /// <param name="Asked">The same with the tokens it was asked with, and not their values.</param>
    /// <param name="Reads">What it reads, its subqueries too: what whoever runs it has to be allowed.</param>
    internal sealed record Kept(string? Text, string? Asked, QuerySource Reads, string? Error = null, RefusalKind Kind = RefusalKind.None)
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
        if (judged.Statement is not { } runs) return Refused(judged.Error!, judged.Kind);
        if (HoldsHidden(text!)) return Refused(HiddenIsNoValue, RefusalKind.Input);

        bool narrowed = false;
        FilterNode? Confined(FilterNode? condition)
        {
            var confined = ServiceScope.Confine(condition, profile);
            narrowed |= !ReferenceEquals(confined, condition);
            return confined;
        }

        var policy = QueryGuard.PolicyOf(runs.Source, logs, traces);
        var terms  = QueryGuard.TermsOf(runs.Source, policy, logs, traces, vault, profile, (condition, _) => Confined(condition));

        // Written as it was judged, and read back: null where the text that came of it is not the query that was judged.
        string? Written(FilterGuard.Terms by)
        {
            var (written, asJudged) = Rewrite(text!, static aside => aside, (condition, isClause) =>
            {
                int words    = 0;   // counted already, all of the query's together
                var prepared = FilterGuard.Prepare(condition, runs.Source, isClause ? by : by with { Within = null }, ref words);
                if (prepared.Error is not null) throw new RefusedException(prepared.Error, prepared.Kind);
                if (ServiceScope.FirstUnseen(prepared.Node, profile) is { } service)
                    throw new RefusedException(ServiceScope.Refusal(profile, service, "query"), RefusalKind.Scope);
                return isClause ? Confined(prepared.Node) : prepared.Node;
            });
            var back = AggregationParser.ParseStatement(written);
            return Describe(back, (condition, _) => FilterGuard.Describe(FilterGuard.Read(condition, back.Source))) == asJudged ? written : null;
        }

        try
        {
            if (Written(terms with { LeavesTokens = true }) is not { } asked) return NotExact;
            if (InAddress(asked) is > MaxChars and int length)
                return Refused(
                    $"The query is too long to be kept. People run it by an address, where a space, a quote or a bracket takes three characters and a letter that is not Latin six or more. Written so, " +
                    $"with the services of this profile in it and each token counted as the {TokenVault.MaxValueLength} characters its value may have, it has {length} characters, and it may have at most {MaxChars}.",
                    RefusalKind.Input);
            return Written(terms) is { } kept ? new Kept(kept, asked, runs.Reads) { Narrowed = narrowed } : NotExact;
        }
        catch (RefusedException refused)                                          { return Refused(refused.Message, refused.Kind); }
        catch (Exception e) when (e is FormatException or InvalidOperationException) { return NotExact; }
    }

    /// <summary>
    /// The filter of a rule over events, as <see cref="Keep"/> has a query: judged as one that runs, its tokens made the values
    /// they stand for, and by itself of nothing its profile does not see (<see cref="ServiceScope.ConfineRule"/>).
    /// </summary>
    public static Kept KeepFilter(string? filter, MaskingPolicy logs, MaskingPolicy? traces, TokenVault vault, McpProfile profile)
    {
        bool narrowed = false;
        var  terms    = QueryGuard.TermsOf(QuerySource.Events, logs, logs, traces, vault, profile, (condition, _) => ServiceScope.Confine(condition, profile));

        string Written(FilterGuard.Terms by)
        {
            int words    = 0;
            var prepared = FilterGuard.Prepare(filter, QuerySource.Events, by, ref words);
            if (prepared.Error is not null) throw new RefusedException(prepared.Error, prepared.Kind);
            if (ServiceScope.FirstUnseen(prepared.Node, profile) is { } service)
                throw new RefusedException(ServiceScope.Refusal(profile, service, "filter"), RefusalKind.Scope);
            var node = ServiceScope.ConfineRule(prepared.Node, profile);
            narrowed = profile.Services.Count > 0 && !ReferenceEquals(node, prepared.Node);
            return prepared.Node is not null && FilterGuard.Describe(FilterGuard.Read(filter!, QuerySource.Events)) == FilterGuard.Describe(node)
                ? filter!.Trim() : FilterGuard.Write(node);
        }

        try
        {
            string asked = Written(terms with { LeavesTokens = true });
            if (filter is not null && HoldsHidden(filter)) return Refused(HiddenIsNoValue, RefusalKind.Input);
            return TooLong(asked) ?? new Kept(Written(terms), asked, QuerySource.Events) { Narrowed = narrowed };
        }
        catch (RefusedException refused)                                          { return Refused(refused.Message, refused.Kind); }
        catch (Exception e) when (e is FormatException or InvalidOperationException) { return NotExact; }
    }

    internal static Kept Refused(string why, RefusalKind kind) => new(null, null, 0, why, kind);

    internal static readonly Kept NotExact =
        Refused("It holds something this server cannot keep exactly as it was asked. Write it more simply.", RefusalKind.Input);

    /// <summary>A rule's filter that is too long; null for one that is not. A rule works where it is kept and goes in no address: its characters are counted as they are.</summary>
    internal static Kept? TooLong(string asked) =>
        asked.Length + Tokens(asked) * (TokenVault.MaxValueLength - MaskToken.Length) <= MaxChars ? null : Refused(
            $"It is too long to be kept: with the services of this profile written in, and each token counted as the {TokenVault.MaxValueLength} characters its value may have, " +
            $"it may have at most {MaxChars} characters.", RefusalKind.Input);

    /// <summary>
    /// What is said of a query written back as <see cref="Show"/> gave it. The word in it is no value: kept, it would be looked
    /// for itself, and the query that had the value may be the one it replaces.
    /// </summary>
    internal const string HiddenIsNoValue =
        $"{FilterMask.Hidden} is not a value: it stands where this profile may not read one. Kept like this, it would be looked for as that very word, and the value would be lost. " +
        "Write in its place the value the person gave you, or the token (h:…) an answer shows for it; if you have neither, leave what is kept as it is.";

    /// <summary>Whether a string in the query holds what stands for a hidden value. A property may be called that: <c>has(hidden)</c>.</summary>
    private static bool HoldsHidden(string text) =>
        new Lexer(text).Tokenise().Exists(static token => token.Kind == TokenKind.String && token.Raw.Contains(FilterMask.Hidden, StringComparison.Ordinal));

    /// <summary>How long the query is in an address, each of its tokens as the longest value.</summary>
    private static int InAddress(string asked) =>
        Uri.EscapeDataString(asked).Length + Tokens(asked) * (TokenVault.MaxValueLength - Uri.EscapeDataString(MaskToken.Prefix).Length - (MaskToken.Length - MaskToken.Prefix.Length));

    private static int Tokens(string text)
    {
        int tokens = 0;
        for (int at = text.IndexOf(MaskToken.Prefix, StringComparison.Ordinal); at >= 0; at = text.IndexOf(MaskToken.Prefix, at + 1, StringComparison.Ordinal))
            if (at + MaskToken.Length <= text.Length && MaskToken.TryParse(text.AsSpan(at, MaskToken.Length), out _)) tokens++;
        return tokens;
    }

    /// <summary>
    /// A query its profile kept, as the profile may read it now: with the tokens it was asked with, and hidden in it what an
    /// answer would hide (<see cref="FilterMask"/>); or null and why it is not shown. The profile may see less than it did when
    /// the query was kept: one that reads past what it sees now is not shown.
    /// </summary>
    /// <param name="asked">The query as <see cref="Kept.Asked"/> has it.</param>
    /// <param name="logs">The logs rules; null for a profile that does not read the logs.</param>
    /// <param name="traces">The traces rules, for a profile that may read spans.</param>
    public static (string? Text, string? Why) Show(
        string asked, MaskingPolicy? logs, MaskingPolicy? traces, McpProfile profile, MaskStats stats)
    {
        try
        {
            var query = AggregationParser.ParseStatement(asked);
            if (traces is null && (query.Reads & QuerySource.Spans) != 0) return (null, "it reads spans, and this profile does not");
            if (logs is null && (query.Reads & QuerySource.Events) != 0)  return (null, "it reads log events, and this profile does not");
            if (!ServiceScope.IsConfinedThroughout(query.FilterText is { } filter ? FilterGuard.Read(filter, query.Source) : null, profile))
                return (null, "it reads services this profile does not see");

            MaskingPolicy Of(QuerySource source) => source == QuerySource.Spans ? traces! : QueryGuard.PolicyOf(source, logs!, traces);
            var table = Of(query.Source);
            var mask  = new FilterMask(source => source == query.Source ? table : Of(source), profile.Services, stats);
            var (text, _) = Rewrite(asked, aside => FilterMask.Text(aside, table, stats), (condition, _) =>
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
            else
            {
                // Written anew it begins and ends with a word, where there may have been a bracket: where(A = 1)group by B.
                if (sb.Length > 0 && !char.IsWhiteSpace(sb[^1])) sb.Append(' ');
                sb.Append(FilterGuard.Write(now, query.Source));
                if (from < text.Length && !char.IsWhiteSpace(text[from]) && text[from] != ')') sb.Append(' ');
            }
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
