namespace Ameto.Mcp;

/// <summary>
/// The kinds of telemetry the AI can be given. A built-in tool reads one of them; a field rule
/// applies to any set of them. Beside them, and no kind of its own — no field rule is for it, and
/// <see cref="All"/> does not hold it — are the alert rules, which are over the three.
/// </summary>
[Flags]
public enum McpSignals : byte
{
    None    = 0,
    Logs    = 1,
    Traces  = 2,
    Metrics = 4,
    All     = Logs | Traces | Metrics,
    Alerts  = 8,
}

/// <summary>Names of the signals as the settings API and the record of calls spell them.</summary>
public static class McpSignalNames
{
    public const string Logs = "logs", Traces = "traces", Metrics = "metrics", Alerts = "alerts";

    /// <summary>The name of one signal; empty for none or for more than one.</summary>
    public static string Of(McpSignals signal) => signal switch
    {
        McpSignals.Logs    => Logs,
        McpSignals.Traces  => Traces,
        McpSignals.Metrics => Metrics,
        McpSignals.Alerts  => Alerts,
        _                  => "",
    };

    /// <summary>The names of the signals in a set, in a fixed order.</summary>
    public static string[] List(McpSignals signals)
    {
        var names = new List<string>(3);
        if ((signals & McpSignals.Logs)    != 0) names.Add(Logs);
        if ((signals & McpSignals.Traces)  != 0) names.Add(Traces);
        if ((signals & McpSignals.Metrics) != 0) names.Add(Metrics);
        return [.. names];
    }

    /// <summary>One signal by its name, whatever its case.</summary>
    public static bool TryParse(string? name, out McpSignals signal)
    {
        signal = name?.Trim().ToLowerInvariant() switch
        {
            Logs    => McpSignals.Logs,
            Traces  => McpSignals.Traces,
            Metrics => McpSignals.Metrics,
            _       => McpSignals.None,
        };
        return signal != McpSignals.None;
    }
}

/// <summary>Which tools a profile is offered at all.</summary>
public enum McpToolsMode
{
    /// <summary>The built-in tools and the published ones.</summary>
    BuiltInAndPublished = 0,
    /// <summary>Published tools only: the AI gets no tool that takes a filter of its own.</summary>
    PublishedOnly = 1,
}

/// <summary>What happens to a value no field rule names.</summary>
public enum McpMaskingMode
{
    /// <summary>It goes out as stored, after the value detectors have looked through it.</summary>
    Standard = 0,
    /// <summary>
    /// It is hashed. A <see cref="MaskAction.Keep"/> rule is the way out: the field it names goes
    /// out as stored, and what is under that field goes past the value detectors instead.
    /// </summary>
    Strict = 1,
}

/// <summary>What a field rule does to the value of a field it names.</summary>
public enum MaskAction
{
    /// <summary>Replace the value with its token (<c>h:</c> + 12 hex digits).</summary>
    Hash = 0,
    /// <summary>Leave the property out of the answer.</summary>
    Remove = 1,
    /// <summary>
    /// Show the last four characters of the value as it is written — a text or a number of eight
    /// characters or more — and hide the rest; a shorter value, a true or a false among them, is
    /// hidden whole. Of a list, of each of its elements; an object is hidden whole.
    /// </summary>
    KeepLast4 = 2,
    /// <summary>
    /// Send the value at the rule's own path as stored — the detectors leave it alone. What is
    /// spelled under that path is let through <see cref="McpMaskingMode.Strict"/> and still looked
    /// through by the detectors. The allow-list of Strict mode.
    /// </summary>
    Keep = 3,
}

/// <summary>The value detectors, looked for in every string that no field rule has claimed.</summary>
[Flags]
public enum MaskDetectors
{
    None       = 0,
    CardNumber = 1,
    Email      = 2,
    Phone      = 4,
    /// <summary>Kazakhstan IIN / BIN: twelve digits with a check digit.</summary>
    Iin        = 8,
    /// <summary>JWTs and <c>Bearer …</c> credentials.</summary>
    Secret     = 16,
    Iban       = 32,

    Default = CardNumber | Email | Phone | Iin | Secret,
    All     = Default | Iban,
}

/// <summary>
/// An AI profile: a key and what that key may do. The key itself is never stored — only the
/// SHA-256 of it, as for the ingest keys — and it is accepted on <c>/mcp</c> alone.
/// </summary>
public sealed record McpProfile
{
    public required string Id          { get; init; }
    public required string Name        { get; init; }
    public string          Description { get; init; } = "";

    /// <summary>Lowercase hex of the key's SHA-256.</summary>
    public required string KeyHash     { get; init; }

    public McpToolsMode ToolsMode { get; init; }

    /// <summary>The tools switched on for this profile, by name. A tool not listed is not offered.</summary>
    public IReadOnlyList<string> Tools { get; init; } = [];

    /// <summary>The services whose events the profile sees. Empty: every service.</summary>
    public IReadOnlyList<string> Services { get; init; } = [];

    public McpMaskingMode MaskingMode { get; init; }

    /// <summary>
    /// False withdraws the tools that take a filter or a query written by the AI
    /// (<c>logs_search</c>, <c>logs_aggregate</c>, <c>logs_query</c>, <c>traces_search</c>, <c>queries_save</c>): a filter is a
    /// way to ask about a hidden value.
    /// </summary>
    public bool FreeFilters { get; init; } = true;

    public int MaxEvents        { get; init; } = 200;
    public int MaxWindowMinutes { get; init; } = 24 * 60;
    public int CallsPerMinute   { get; init; } = 30;

    public string         CreatedBy { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Unix milliseconds of the profile's last call; 0 when it has made none.</summary>
    public long LastCallUnixMs { get; init; }

    public bool SeesService(string? service) =>
        Services.Count == 0 || (service is not null && Services.Contains(service, StringComparer.OrdinalIgnoreCase));
}

/// <summary>
/// What an admin sets on a profile; everything else on it is the server's.
///
/// <para><b>A member left null is left as it is.</b> For a new profile that is its default; for
/// an existing one it is the value it has. An update that names only the name changes only the
/// name — it used to reset the services to "all of them" and the masking to Standard, which is
/// the wrong direction for a mistake to go in.</para>
/// </summary>
public sealed record McpProfileInput
{
    public string?                Name             { get; init; }
    public string?                Description      { get; init; }
    public McpToolsMode?          ToolsMode        { get; init; }

    /// <summary>
    /// The built-in tools switched on. Null on a new profile means the ones a new profile is
    /// given (<c>ToolDefinition.DefaultOn</c>: the log tools); the tools of another signal are
    /// switched on by naming them.
    /// </summary>
    public IReadOnlyList<string>? Tools            { get; init; }

    /// <summary>The services the profile sees; the empty list is every service.</summary>
    public IReadOnlyList<string>? Services         { get; init; }
    public McpMaskingMode?        MaskingMode      { get; init; }
    public bool?                  FreeFilters      { get; init; }
    public int?                   MaxEvents        { get; init; }
    public int?                   MaxWindowMinutes { get; init; }
    public int?                   CallsPerMinute   { get; init; }

    /// <summary>
    /// The published tools the profile is granted, by id — the whole list, so that a tool left
    /// out of it is withdrawn. Null leaves the grants as they are. A grant is kept on the tool
    /// (<c>McpPublishedTool.Profiles</c>); this is the same fact, set from the profile's side.
    /// </summary>
    public IReadOnlyList<string>? PublishedTools { get; init; }
}

/// <summary>
/// A field rule. <see cref="Field"/> is a property path as a filter spells it
/// (<c>Customer.Iin</c>), a span attribute's key (<c>db.statement</c>) or a metric label's, with
/// <c>*</c> for any run of characters. A pattern without a dot is also tried against the last
/// segment alone, so <c>CardNumber</c> hides the field at any depth. <see cref="SpanName"/> is the
/// one field that is no attribute: the name of a span.
/// </summary>
public sealed record McpMaskRule
{
    /// <summary>
    /// The field that names a span's name. Only a rule whose field is exactly this — no pattern,
    /// no last segment of another path — touches the name. In logs it is what it always was there,
    /// the path of the property stored under that name: a rule on it judges the span's name in the
    /// traces it applies to, and that property in the logs. An attribute whose key begins with
    /// <c>@</c> is judged by a path with the <c>@</c> doubled, so no attribute is ever judged as
    /// <c>@name</c>.
    /// </summary>
    public const string SpanName = "@name";

    public required string Id    { get; init; }
    public required string Field { get; init; }

    /// <summary>The services the rule applies to. Empty: every service.</summary>
    public IReadOnlyList<string> Services { get; init; } = [];

    public MaskAction Action { get; init; }

    /// <summary>The signals the rule applies to. See <see cref="DefaultSignals"/> for a rule that names none.</summary>
    public McpSignals Signals { get; init; } = McpSignals.All;

    /// <summary>
    /// The signals of a rule that does not name its own: what every rule stored before rules had
    /// signals is read as, and what a request without the field gets. A rule that hides applies to
    /// every signal — the more it hides, the safer — on <see cref="SpanName"/> as on any field. A
    /// <c>keep</c> applies to logs alone: one written for a log property must not send a span
    /// attribute of the same name as stored in Strict mode. A <c>keep</c> on <see cref="SpanName"/>
    /// applies to traces alone: one written for the span's name must not send the log property of
    /// that name as stored in Strict mode either. (A row an earlier build wrote is read without its
    /// field, by <c>McpStore</c>: a <c>keep</c> on @name there was one for that log property.)
    /// </summary>
    public static McpSignals DefaultSignals(MaskAction action, string? field = null) =>
        action != MaskAction.Keep ? McpSignals.All
        : IsSpanName(field) ? McpSignals.Traces : McpSignals.Logs;

    /// <summary>True when <paramref name="field"/> is <see cref="SpanName"/>, whatever its case and the spaces around it.</summary>
    public static bool IsSpanName(string? field) =>
        field is not null && field.AsSpan().Trim().Equals(SpanName, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The section's own settings: the switch, the detectors, and the ceilings no profile can raise.</summary>
public sealed record McpSettings
{
    public bool          Enabled              { get; init; } = true;
    public MaskDetectors Detectors            { get; init; } = MaskDetectors.Default;
    public int           ResponseBudgetTokens { get; init; } = 8_000;
    public int           MaxWindowMinutes     { get; init; } = 7 * 24 * 60;
    public int           MaxEvents            { get; init; } = 500;
    public int           CallsPerMinute       { get; init; } = 60;

    /// <summary>AI searches that may run at once, out of the server's search slots.</summary>
    public int MaxConcurrent { get; init; } = 2;

    /// <summary>Built-in tools switched off for every profile, by name.</summary>
    public IReadOnlyList<string> DisabledTools { get; init; } = [];

    /// <summary>The floors and ceilings a stored or posted value is held to.</summary>
    public McpSettings Clamped() => this with
    {
        ResponseBudgetTokens = Math.Clamp(ResponseBudgetTokens, 1_000, 24_000),
        MaxWindowMinutes     = Math.Clamp(MaxWindowMinutes, 5, 366 * 24 * 60),
        MaxEvents            = Math.Clamp(MaxEvents, 10, 5_000),
        CallsPerMinute       = Math.Clamp(CallsPerMinute, 1, 6_000),
        MaxConcurrent        = Math.Clamp(MaxConcurrent, 1, 16),
        Detectors            = Detectors & MaskDetectors.All,
    };
}
