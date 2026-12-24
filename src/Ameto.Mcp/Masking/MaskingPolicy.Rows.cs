namespace Ameto.Mcp.Masking;

/// <summary>Whose rules a value of a table is judged by (<see cref="MaskingPolicy.RulesFor"/>).</summary>
/// <param name="Services">By those for any of these services; none named is every service.</param>
/// <param name="Keepers">Where there are any, a <c>keep</c> on the value's path counts only when it holds for all of these.</param>
internal readonly record struct RowRules(IReadOnlyList<string> Services, IReadOnlyList<string>? Keepers = null);

/// <summary>A value of a table that says which event it is of: judged as a search over that event judges it.</summary>
public sealed partial class MaskingPolicy
{
    /// <summary>
    /// The service as far as the rules tell it from others: itself where one of them is limited to it, and else the empty
    /// name, which no rule is limited to.
    /// </summary>
    internal string KindOf(string? service)
    {
        if (service is not null)
            foreach (string? kind in _serviceKinds)
                if (string.Equals(kind, service, StringComparison.OrdinalIgnoreCase)) return kind!;
        return "";
    }

    /// <summary>The services as far as the rules tell them apart; none named is every service there is.</summary>
    internal string[] KindsOf(IReadOnlyList<string> services) =>
        [.. (services.Count == 0 ? _serviceKinds.Select(static kind => kind ?? "") : services.Select(KindOf)).Distinct()];

    /// <summary>
    /// The rules for a value of an event of <paramref name="service"/>, in a table over <paramref name="services"/>: those
    /// for that service, where the rules tell the services of the table apart at all.
    ///
    /// <para>Of a value a query found inside a document — <paramref name="document"/> is the path of the property that holds
    /// it — a search shows no more than the document's text, and the table is held to that. A <c>keep</c> on a place in a
    /// document does not keep the detectors from its text; and where the text is hidden whole, nothing in it is shown. So
    /// there it is as it is for a question: such a <c>keep</c>, or in the other case any rule, counts for what it is in all
    /// the services together.</para>
    /// </summary>
    internal RowRules RulesFor(string? service, string? document, IReadOnlyList<string> services)
    {
        if (KindsOf(services).Length < 2) return new RowRules(services);
        string[] own = [KindOf(service)];
        if (document is null) return new RowRules(own);
        Verdict whole = Judge(document, own);
        return whole.KeptEverywhere         ? new RowRules(own)
             : whole.Hides != Decision.None ? new RowRules(services)
             : new RowRules(own, Keepers: services);
    }

    /// <summary>
    /// The rules that have a say in how the value at a path is shown in an event of the service: those on the path or above it,
    /// however it is read, and with <paramref name="within"/>, for a value that holds others, those that may be about one of
    /// these. Where they are the same for two services, so is all that is shown of the value, by itself, in what it stands in
    /// and of what stands in it.
    /// </summary>
    internal string RulesAbout(string path, string service, bool within)
    {
        var readings = Readings(path);
        return string.Join('\n', _rules
            .Where(rule => (rule.Services.Length == 0 || InScope(rule.Services, service))
                           && (readings is null || readings.Exists(reading => IsNamedBy(rule, reading) || within && MayNameUnder(rule, reading))))
            .Select(static rule => $"{rule.Decision} {rule.Pattern}").Distinct().Order(StringComparer.Ordinal));
    }

    /// <summary>Whether a rule hides the value at the path in events of the service, however the path is read, and with it all that stands in the value.</summary>
    internal bool IsHiddenByRule(string path, string service) =>
        Readings(path) is { } readings && readings.TrueForAll(reading => Decide(reading, service, out _) > Decision.Keep);

    private static bool IsNamedBy(Rule rule, string path) => Decide([rule with { Services = [] }], path, null, out _) != Decision.None;

    /// <summary>Whether a rule may be about something under the path. One without a dot is, at any depth, and a star stands for any names.</summary>
    private static bool MayNameUnder(Rule rule, string path)
    {
        if (rule.LeafToo) return true;
        string under = path + ".", first = rule.Pattern.Split('*')[0];
        return first.StartsWith(under, StringComparison.OrdinalIgnoreCase)
            || first.Length < rule.Pattern.Length && under.StartsWith(first, StringComparison.OrdinalIgnoreCase);
    }

    private Verdict Judge(string path, in RowRules rules)
    {
        Verdict own = Judge(path, rules.Services);
        return rules.Keepers is not null && own.KeptEverywhere && !Judge(path, rules.Keepers).KeptEverywhere
            ? own with { KeptEverywhere = false, ShownSomewhere = false, LooseSomewhere = true }
            : own;
    }

    /// <summary>
    /// The same policy for values that are hidden but not sent: their tokens are not remembered. The vault holds those of the
    /// latest answers, and a scan of a hundred thousand values would leave none of them in it.
    /// </summary>
    internal MaskingPolicy Unremembering()
    {
        var copy = (MaskingPolicy)MemberwiseClone();
        copy._vault = null;
        return copy;
    }
}
