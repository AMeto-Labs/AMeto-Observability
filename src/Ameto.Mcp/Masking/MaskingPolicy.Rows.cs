using Ameto.Query.Filtering;

namespace Ameto.Mcp.Masking;

/// <summary>Whose rules a value of a table is judged by (<see cref="MaskingPolicy.RulesFor"/>).</summary>
/// <param name="Services">By those for any of these services; none named is every service.</param>
/// <param name="Keepers">Where there are any, a <c>keep</c> on the value's path counts only when it holds for all of these, by <paramref name="Table"/>.</param>
/// <param name="Table">The policy of the whole table. Without <paramref name="Keepers"/> it is the one that judges.</param>
internal readonly record struct RowRules(
    IReadOnlyList<string> Services, IReadOnlyList<string>? Keepers = null, MaskingPolicy? Table = null);

/// <summary>
/// The rows of a table as far as the rules tell them from one another: an event or a span, and of which service.
/// </summary>
/// <param name="table">The policy the questions of the table are judged by.</param>
/// <param name="ofEvents">That of a row that is an event; null where none is.</param>
/// <param name="ofSpans">That of a row that is a span; null where none is.</param>
/// <param name="services">The services the profile reads; none named is every service.</param>
internal sealed class RowKinds(MaskingPolicy table, MaskingPolicy? ofEvents, MaskingPolicy? ofSpans, IReadOnlyList<string> services)
{
    public readonly record struct Kind(bool OfSpan, string Service);

    public IReadOnlyList<Kind> All { get; } =
    [
        .. (ofEvents?.KindsOf(services) ?? []).Select(static service => new Kind(false, service)),
        .. (ofSpans?.KindsOf(services) ?? []).Select(static service => new Kind(true, service)),
    ];

    /// <summary>Whether there is more than one: else a value is shown alike in every row, and none needs its own.</summary>
    public bool AreSeveral => All.Count > 1;

    /// <summary>The kind of a row; of one that does not say, the only one there is.</summary>
    public Kind Of(bool ofSpan, string? service) => AreSeveral ? new Kind(ofSpan, PolicyOf(ofSpan).KindOf(service)) : All[0];

    public MaskingPolicy PolicyOf(bool ofSpan) => (ofSpan ? ofSpans : ofEvents) ?? throw new InvalidOperationException("A table has a row of a source it does not read.");

    /// <inheritdoc cref="MaskingPolicy.RulesFor"/>
    public RowRules RulesFor(Kind kind, string? document) =>
        AreSeveral ? PolicyOf(kind.OfSpan).RulesFor(kind.Service, document, table, services) : new RowRules(services);
}

/// <summary>A value of a table that says which row it is of: judged as a search over that row judges it.</summary>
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
    /// The rules for a value of a row of <paramref name="service"/>, in a table over <paramref name="services"/> whose rows
    /// the rules tell apart: those for that service.
    ///
    /// <para>Of a value a query found inside a document — <paramref name="document"/> is the path of the property that holds
    /// it — a search shows no more than the document's text, and the table is held to that. A <c>keep</c> on a place in a
    /// document does not keep the detectors from its text; and where the text is hidden whole, nothing in it is shown. So
    /// there it is as it is for a question: such a <c>keep</c>, or in the other case any rule, counts for what it is in all
    /// the rows of the table together.</para>
    /// </summary>
    internal RowRules RulesFor(string service, string? document, MaskingPolicy table, IReadOnlyList<string> services)
    {
        string[] own = [service];
        if (document is null) return new RowRules(own);
        Verdict whole = Judge(document, own);
        return whole.KeptEverywhere         ? new RowRules(own)
             : whole.Hides != Decision.None ? new RowRules(services, Table: table)
             : new RowRules(own, Keepers: services, Table: table);
    }

    /// <summary>
    /// The rules that have a say in how the value at a path is shown in a row of the service: those on the path or above it,
    /// however it is read, and with <paramref name="within"/>, for a value that holds others, those that may be about one of
    /// these. Where they are the same for two services, so is all that is shown of the value, by itself, in what it stands in
    /// and of what stands in it.
    ///
    /// <para>A key whose name begins with "@" has one path of an event and another of a span (<see cref="AttributePath"/>),
    /// and one rule may say one thing of the first and another of the second. So the path is said with the rules, and such a
    /// key is the same in both where no rule is about it.</para>
    ///
    /// <para>And it is said whether documents are looked into at all, which they are where any rule hides: of one that is,
    /// more is hidden than the rules name, such as what stands too deep in it.</para>
    /// </summary>
    internal string RulesAbout(string path, string service, bool within)
    {
        if (_parts.Length > 0) return Lists(_parts.Select(part => part.OfSpans ? part.Policy.RulesAboutOfSpan(path, service, within) : part.Policy.RulesAbout(path, service, within)));
        var readings = Readings(path);
        string rules = string.Join('\n', (IsNamePath(path) ? _nameRules : _rules)
            .Where(rule => (rule.Services.Length == 0 || InScope(rule.Services, service))
                           && (readings is null || readings.Exists(reading => IsNamedBy(rule, reading) || within && MayNameUnder(rule, reading))))
            // With the length of the pattern, which may hold any characters: no two sets of rules are one text.
            .Select(static rule => $"{rule.Decision} {rule.Pattern.Length} {rule.Pattern}").Distinct().Order(StringComparer.Ordinal));
        if (rules.Length > 0) rules = $"{path}\n{rules}";
        return within && _hides ? Lists(["looked into", rules]) : rules;
    }

    private static string Lists(IEnumerable<string> lists) => string.Join("\n\n", lists.Where(static list => list.Length > 0));

    /// <summary>See <see cref="JudgeOfSpan"/>.</summary>
    private string RulesAboutOfSpan(string path, string service, bool within)
    {
        string attribute = RulesAbout(AttributePath(path), service, within);
        // What stands in a name that is a document is judged as what stands in an attribute called so.
        if (path == SpanFields.Name) return Lists([RulesAbout(path, service, within: false), within && !IsHiddenByRule(path, service) ? attribute : ""]);
        return path.StartsWith(SpanFields.Name + ".", StringComparison.Ordinal) ? Lists([RulesAbout(SpanFields.Name, service, within: false), attribute]) : attribute;
    }

    /// <summary>Whether a rule hides the value at the path in rows of the service, however the path is read, and with it all that stands in the value.</summary>
    internal bool IsHiddenByRule(string path, string service) => _parts.Length > 0
        ? Array.TrueForAll(_parts, part => part.OfSpans ? !SpanFields.IsOwn(path) && part.Policy.IsHiddenByRule(AttributePath(path), service) : part.Policy.IsHiddenByRule(path, service))
        : Readings(path) is { } readings && readings.TrueForAll(reading => Decide(reading, service, out _) > Decision.Keep);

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
        if (rules is { Table: { } whole, Keepers: null }) return whole.Judge(path, rules.Services);
        Verdict own = Judge(path, rules.Services);
        return rules.Keepers is not null && own.KeptEverywhere && !(rules.Table ?? this).Judge(path, rules.Keepers).KeptEverywhere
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
