using Ameto.Alerts;
using Ameto.Query.Filtering;

namespace Ameto.Mcp.Tools;

/// <summary>
/// The services a filter names, held against those a profile reads. A filter that runs for the AI needs none of this: the
/// profile's scope is joined to it (<see cref="FilterGuard.Compose"/>) and what it asks of another service finds nothing. One
/// that is KEPT — a query for people, a rule — goes on working where no profile is asked, so it says what it is of, and one
/// that could only be of a service the profile does not see is refused with a word about why.
/// </summary>
internal static class ServiceScope
{
    /// <summary>
    /// True when the condition by itself lets through only what the profile sees: one of the conditions that must all hold
    /// names services, and each of them is the profile's.
    /// </summary>
    public static bool IsConfined(FilterNode condition, McpProfile profile) => condition switch
    {
        AndNode                                              => FilterGuard.Members(condition).Exists(member => IsConfined(member, profile)),
        OrNode                                               => FilterGuard.Members(condition).TrueForAll(member => IsConfined(member, profile)),
        CompareNode { Op: CompareOp.Eq, RightProperty: null } one => IsService(one.Property) && Sees(profile, one.Value),
        InNode list                                          => IsService(list.Property) && list.Values.Length > 0 && Array.TrueForAll(list.Values, value => Sees(profile, value)),
        _                                                    => false,
    };

    /// <summary>The same of a condition and of every subquery in it: that nothing it reads is of a service the profile does not see.</summary>
    public static bool IsConfinedThroughout(FilterNode? condition, McpProfile profile) =>
        profile.Services.Count == 0 || condition is not null && IsConfined(condition, profile) && HasConfinedSubqueries(condition, profile);

    private static bool HasConfinedSubqueries(FilterNode condition, McpProfile profile) => condition switch
    {
        AndNode or OrNode       => FilterGuard.Members(condition).TrueForAll(member => HasConfinedSubqueries(member, profile)),
        NotNode not             => HasConfinedSubqueries(not.Operand, profile),
        InSubqueryNode subquery => IsConfinedThroughout(subquery.Where, profile),
        _                       => true,
    };

    /// <summary>A condition, or none, that lets through only what the profile sees. One that does as it is comes back as it is.</summary>
    public static FilterNode? Confine(FilterNode? condition, McpProfile profile)
    {
        if (profile.Services.Count == 0 || condition is not null && IsConfined(condition, profile)) return condition;
        return condition is null ? Clause(profile) : new AndNode(condition, Clause(profile));
    }

    /// <summary>
    /// The condition of a rule, which its profile reads the value of for as long as it is there: of what the profile sees, and,
    /// for one that sees every service, not of the record of the AI's own calls, which no answer is made of.
    /// </summary>
    public static FilterNode ConfineRule(FilterNode? condition, McpProfile profile)
    {
        if (profile.Services.Count > 0) return Confine(condition, profile)!;
        if (condition is null) return FilterGuard.ScopeOf(profile);
        return IsConfined(condition, profile) ? condition : new AndNode(condition, FilterGuard.ScopeOf(profile));
    }

    /// <summary>The services of a limited profile, as a condition.</summary>
    public static FilterNode Clause(McpProfile profile) => profile.Services.Count == 1
        ? FilterGuard.Equal("@service", profile.Services[0])
        : new InNode("@service", [.. profile.Services]);

    /// <summary>The first service the condition asks for that the profile does not see, in a subquery too; null where there is none.</summary>
    public static string? FirstUnseen(FilterNode? condition, McpProfile profile)
    {
        if (condition is null) return null;
        switch (condition)
        {
            case AndNode or OrNode:
                var members = FilterGuard.Members(condition);
                for (int i = members.Count - 1; i >= 0; i--)
                    if (FirstUnseen(members[i], profile) is { } unseen) return unseen;
                return null;
            case CompareNode { Op: CompareOp.Eq, RightProperty: null, Value: string service } one when IsService(one.Property):
                return Sees(profile, service) ? null : service;
            case InNode list when IsService(list.Property):
                return list.Values.OfType<string>().FirstOrDefault(service => !Sees(profile, service));
            case InSubqueryNode subquery:
                return FirstUnseen(subquery.Where, profile);
            default:
                return null;   // a 'not' asks for the others, and a pattern names none
        }
    }

    /// <summary>
    /// Whether the condition names, in any way, a service a limited profile does not see: <c>@service != 'x'</c> lets nothing of x
    /// through, and says that there is an x.
    /// </summary>
    public static bool MentionsUnseen(FilterNode condition, McpProfile profile) => profile.Services.Count > 0 && condition switch
    {
        AndNode or OrNode     => FilterGuard.Members(condition).Exists(member => MentionsUnseen(member, profile)),
        NotNode not           => MentionsUnseen(not.Operand, profile),
        InSubqueryNode one    => MentionsUnseen(one.Where, profile),
        CompareNode one       => IsService(one.Property) && one.RightProperty is null && !Sees(profile, one.Value),
        InNode list           => IsService(list.Property) && !Array.TrueForAll(list.Values, value => Sees(profile, value)),
        LikeNode one          => IsService(one.Property),
        StartsWithNode one    => IsService(one.Property),
        ContainsNode one      => IsService(one.Property),
        EndsWithNode one      => IsService(one.Property),
        RegexMatchNode one    => IsService(one.Property),
        _                     => false,
    };

    /// <summary>
    /// Whether a rule is there to watch the AI's own calls though it does not name their service, as <c>RefusalKind = 'masking'</c>
    /// does not: known by the words of the record in it. A profile that does not see the record is not told of such a rule, or it
    /// would read there how near it is to being noticed, and what the other profiles do.
    /// </summary>
    public static bool WatchesTheCalls(AlertRule rule, FilterNode? condition, McpProfile profile)
    {
        if (FilterGuard.MaySee(profile, FilterGuard.AuditService) || profile.Services.Count > 0 || condition is not null && LeavesOutTheCalls(condition)) return false;
        // In whatever function or spelling: these words are in no other log.
        if (rule.Filter is { } text && new[] { "AI call", McpAudit.Fields.RefusalKind, McpAudit.Fields.MaskedBy, McpAudit.Fields.ProfileId, McpAudit.Fields.ToolId }
                                           .Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase))) return true;
        IEnumerable<string> fields = [.. condition is null ? [] : FieldsOf(condition), .. rule.GroupBy ?? [], .. rule.EffectiveMeasure.Property is { } property ? [property] : (string[])[]];
        return fields.Any(static field => OfTheCallsAlone.Contains(FilterGuard.RulePath(field).Split('.')[0]));

        bool LeavesOutTheCalls(FilterNode one) => one switch
        {
            AndNode => FilterGuard.Members(one).Exists(LeavesOutTheCalls),
            OrNode  => FilterGuard.Members(one).TrueForAll(LeavesOutTheCalls),
            CompareNode { Op: CompareOp.Ne, RightProperty: null, Value: string service } named =>
                IsService(named.Property) && service.Equals(FilterGuard.AuditService, StringComparison.OrdinalIgnoreCase),
            _       => IsConfined(one, profile),
        };
    }

    /// <summary>The fields of a recorded call that little else has. Its <c>Status</c>, <c>ElapsedMs</c>, <c>Events</c> and the like are fields of anything.</summary>
    private static readonly HashSet<string> OfTheCallsAlone = new(StringComparer.OrdinalIgnoreCase)
    {
        McpAudit.Fields.Refusal, McpAudit.Fields.RefusalKind, McpAudit.Fields.Repeats, McpAudit.Fields.Masked, McpAudit.Fields.MaskedBy,
        McpAudit.Fields.Tool,    McpAudit.Fields.ToolId,      McpAudit.Fields.Profile, McpAudit.Fields.ProfileId,
    };

    private static IEnumerable<string> FieldsOf(FilterNode condition) => condition switch
    {
        AndNode or OrNode                                 => FilterGuard.Members(condition).SelectMany(FieldsOf),
        NotNode not                                       => FieldsOf(not.Operand),
        CompareNode { RightProperty: { } right } one      => [one.Property, right],
        CompareNode one                                   => [one.Property],
        InNode one                                        => [one.Property],
        LikeNode one                                      => [one.Property],
        StartsWithNode one                                => [one.Property],
        ContainsNode one                                  => [one.Property],
        EndsWithNode one                                  => [one.Property],
        RegexMatchNode one                                => [one.Property],
        LengthCompareNode one                             => [one.Property],
        IsDefinedNode one                                 => [one.Property],
        HasNode one                                       => [one.Property],
        InSubqueryNode one                                => FieldsOf(one.Where).Prepend(one.Property),
        // A function no search here takes: the rule is shown without its filter and its values.
        _                                                 => [],
    };

    /// <summary>What a profile is told whose <paramref name="what"/> asks for a service it does not see.</summary>
    /// <param name="field">What the service is called there.</param>
    public static string Refusal(McpProfile profile, string service, string what, string field = "@service") => profile.Services.Count == 0
        ? $"{FilterGuard.AuditService} is the record of the calls of AI profiles, which is for the people who watch them: no {what} here reads it."
        : $"This profile reads {Names(profile)}, and the {what} asks for {field} = {FilterGuard.Quote(service)}. " +
          (profile.Services.Count == 1 ? $"Ask for that one, or leave {field} out." : $"Ask for one of those, or leave {field} out.");

    /// <summary>The services of a limited profile in a sentence.</summary>
    public static string Names(McpProfile profile)
    {
        const int Most = 8;
        var services = profile.Services;
        return services.Count switch
        {
            1       => services[0],
            <= Most => $"{string.Join(", ", services.Take(services.Count - 1))} and {services[^1]}",
            _       => $"{string.Join(", ", services.Take(Most))} and {services.Count - Most} more services",
        };
    }

    private static bool IsService(string path) => BuiltinFields.TryResolve(path, out var field) && field == BuiltinField.ServiceName;

    private static bool Sees(McpProfile profile, object? service) => service is string name && FilterGuard.MaySee(profile, name);
}
