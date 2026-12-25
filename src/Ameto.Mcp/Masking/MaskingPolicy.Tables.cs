using Ameto.Query.Filtering;

namespace Ameto.Mcp.Masking;

/// <summary>
/// The rules for a table made of spans, or of events and spans together (<c>logs_query</c>).
///
/// <para>What is ASKED of a field — a condition, an order, a sum — is asked of the rows of both, so it is judged by the rules
/// of every signal the table reads, and the strictest of the answers holds: it is hidden when the logs rules or the traces
/// rules hide it, and kept as stored when both keep it. The answers are joined and not the rules: with those in one list a
/// token could be compared with a field that the traces rules hide and a <c>keep</c> of the logs shows.</para>
///
/// <para>What is SHOWN is judged by the rules for the row it is of, as a search of its source shows it
/// (<see cref="Ameto.Mcp.Tools.QueryGuard"/>, <see cref="RowKinds"/>).</para>
/// </summary>
public sealed partial class MaskingPolicy
{
    /// <summary>In the policy of a table, the policies of the signals it reads; otherwise none.</summary>
    private readonly (MaskingPolicy Policy, bool OfSpans)[] _parts = [];

    /// <summary>
    /// The policy of a table that reads <paramref name="source"/>. Its paths are those a query spells: <c>@name</c> is the
    /// name of a span, and in the events beside it the property that is called so.
    /// </summary>
    internal static MaskingPolicy ForTable(QuerySource source, MaskingPolicy logs, MaskingPolicy traces) => source switch
    {
        QuerySource.Events => logs,
        QuerySource.Spans  => new MaskingPolicy([(traces, true)]),
        _                  => new MaskingPolicy([(logs, false), (traces, true)]),
    };

    private MaskingPolicy((MaskingPolicy Policy, bool OfSpans)[] parts)
    {
        var (first, _) = parts[0];
        _parts     = parts;
        Mode       = first.Mode;
        _detectors = first._detectors;
        _secret    = first._secret;
        _vault     = first._vault;
        foreach (var (policy, _) in parts) Signal |= policy.Signal;

        // All the rules there are, for what is not asked path by path: a document that does not read to its end, and how much
        // of the search through documents a path takes.
        _rules        = [.. parts.SelectMany(static part => part.Policy._rules.Select(rule => part.OfSpans ? rule with { OfSpans = true } : rule))];
        _nameRules    = [];
        _hides        = Array.Exists(parts, static part => part.Policy._hides);
        _starred      = parts.Sum(static part => part.Policy._starred);
        _serviceKinds = [.. parts.SelectMany(static part => part.Policy._serviceKinds).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>A field of a span that no rule is about, sent as it is stored.</summary>
    private static readonly Verdict Shown = new(Decision.None, null, KeptEverywhere: true, HiddenWholeEverywhere: false, ShownSomewhere: true);

    private Verdict JudgeTable(string path, IReadOnlyList<string>? services)
    {
        // Of the rows of such a table no event carries a property called so (FilterGuard.ScopeOf).
        if (SpanFields.IsOwn(path)) return Array.Find(_parts, static part => part.OfSpans).Policy.JudgeOfSpan(path, services);

        Verdict? all = null;
        foreach (var (policy, ofSpans) in _parts)
        {
            var one = ofSpans ? policy.JudgeOfSpan(path, services) : policy.JudgeAlone(path, services);
            all = all is { } before ? Strictest(before, one) : one;
        }
        return all!.Value;
    }

    /// <summary>What the traces rules do to a field of a span: one of its own, or an attribute.</summary>
    private Verdict JudgeOfSpan(string path, IReadOnlyList<string>? services)
    {
        if (path == SpanFields.Name) return JudgeAlone(path, services);
        if (SpanFields.IsOwn(path))  return Shown;
        var attribute = JudgeAlone(AttributePath(path), services);
        // Inside a document the name may be, or of an attribute that is called "@name" too: the path does not say which.
        return path.StartsWith(SpanFields.Name + ".", StringComparison.Ordinal) ? Strictest(JudgeAlone(SpanFields.Name, services), attribute) : attribute;
    }

    private static Verdict Strictest(Verdict a, Verdict b)
    {
        // Of two that do the same the rule is named, and not Strict mode, as in JudgeAlone.
        var worst = b.Hides > a.Hides || b.Hides == a.Hides && a.RuleId is null ? b : a;
        return new Verdict(
            worst.Hides, worst.RuleId,
            a.KeptEverywhere        && b.KeptEverywhere,
            a.HiddenWholeEverywhere && b.HiddenWholeEverywhere,
            a.ShownSomewhere        || b.ShownSomewhere,
            a.LooseSomewhere        || b.LooseSomewhere,
            a.Unread                || b.Unread,
            a.RuledSomewhere        || b.RuledSomewhere);
    }
}
