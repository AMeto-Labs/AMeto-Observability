using System.Text.Json.Serialization;
using Ameto.Core;

namespace Ameto.Alerts;

// ── Enums ───────────────────────────────────────────────────────────────────────
// Serialized by name (not ordinal) so API responses match the client's string unions.

/// <summary>What signal the rule evaluates.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AlertSource { Log, Metric, Trace }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AlertSeverity { Info, Warning, Critical }

/// <summary>How the evaluated value is compared to the threshold.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AlertComparator { GreaterThan, GreaterOrEqual, LessThan, LessOrEqual }

/// <summary>Lifecycle state of a rule.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AlertState { Ok, Pending, Firing, NoData }

/// <summary>For trace rules — which quantity to evaluate per service.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TraceMetricKind { ErrorRatePct, P50Ms, P95Ms, P99Ms, AvgDurationMs, SpanCount }

/// <summary>
/// What a rule computes over its window. A log rule's are the aggregates of <c>select</c> on the
/// Logs page, and no others — a function the alert has is a function the page has: <see cref="Count"/>,
/// <see cref="CountOf"/>, <see cref="Sum"/>, <see cref="Min"/>, <see cref="Max"/>, <see cref="Avg"/>.
/// A trace rule's are over its spans' durations, as the Traces page's latency figures: <see cref="Count"/>,
/// <see cref="ErrorRate"/>, <see cref="P50"/>, <see cref="P95"/>, <see cref="P99"/>, <see cref="Max"/>,
/// <see cref="Avg"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AlertMeasureKind
{
    /// <summary><c>count(*)</c>: the events — or spans — the filter matches.</summary>
    Count,
    /// <summary><c>count(P)</c>: the matching events that carry <see cref="AlertMeasure.Property"/>.</summary>
    CountOf,
    Sum,
    Min,
    /// <summary>The largest value of the property — of a trace rule, the longest span, in ms.</summary>
    Max,
    /// <summary>The mean of the property — of a trace rule, of the spans' durations, in ms.</summary>
    Avg,
    /// <summary>A trace rule's: of the matching spans, the percentage whose status is error.</summary>
    ErrorRate,
    /// <summary>A trace rule's: the spans' duration percentiles, in ms, from the duration histogram (<c>HistogramBuckets</c>).</summary>
    P50,
    P95,
    P99,
}

/// <summary>The value a rule compares with its threshold. Null on a log rule means <see cref="AlertMeasureKind.Count"/>.</summary>
public sealed class AlertMeasure
{
    public AlertMeasureKind Kind     { get; init; } = AlertMeasureKind.Count;

    /// <summary>
    /// The property it reads, spelled as on the Logs page (<c>Elapsed</c>, <c>Headers['X-Id']</c>).
    /// Null for <see cref="AlertMeasureKind.Count"/>, required for every other kind of a log rule;
    /// always null on a trace rule, whose measures read the spans' durations.
    /// </summary>
    public string?          Property { get; init; }

    /// <summary>A measure a trace rule may have.</summary>
    [JsonIgnore]
    public bool IsTraceMeasure => Kind is AlertMeasureKind.Count or AlertMeasureKind.ErrorRate
        or AlertMeasureKind.P50 or AlertMeasureKind.P95 or AlertMeasureKind.P99 or AlertMeasureKind.Max or AlertMeasureKind.Avg;

    /// <summary>A measure a log rule may have — a <c>select</c> aggregate of the Logs page.</summary>
    [JsonIgnore]
    public bool IsLogMeasure => Kind is AlertMeasureKind.Count or AlertMeasureKind.CountOf or AlertMeasureKind.Sum
        or AlertMeasureKind.Min or AlertMeasureKind.Max or AlertMeasureKind.Avg;

    /// <summary>
    /// A count, for which a group the window holds no event of IS a value — 0 — rather than no
    /// value. True for <see cref="AlertMeasureKind.Count"/> and <see cref="AlertMeasureKind.CountOf"/>.
    /// </summary>
    [JsonIgnore]
    public bool IsCount => Kind is AlertMeasureKind.Count or AlertMeasureKind.CountOf;
}

// ── Alert rule model (v2 — unified log/metric/trace) ────────────────────────────

/// <summary>
/// A unified alerting rule. The evaluator periodically computes a single numeric
/// <em>value</em> from the chosen <see cref="Source"/> over <see cref="Window"/>,
/// compares it to <see cref="Threshold"/> via <see cref="Comparator"/>, and drives a
/// state machine (OK → Pending → Firing → resolved) honouring <see cref="For"/>.
/// </summary>
public sealed class AlertRule
{
    public required string        Id       { get; init; }
    public required string        Name     { get; init; }
    public bool                   Enabled  { get; init; } = true;
    public AlertSeverity          Severity { get; init; } = AlertSeverity.Warning;
    public AlertSource            Source   { get; init; } = AlertSource.Log;

    // ── Condition ───────────────────────────────────────────────────────────────
    public AlertComparator        Comparator { get; init; } = AlertComparator.GreaterOrEqual;
    public double                 Threshold  { get; init; } = 1;
    /// <summary>Rolling evaluation window.</summary>
    public TimeSpan               Window     { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Condition must hold this long before firing (anti-flap). Zero = fire immediately.</summary>
    public TimeSpan               For        { get; init; } = TimeSpan.Zero;
    /// <summary>Minimum gap between repeated firings.</summary>
    public TimeSpan               Cooldown   { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>While a rule stays firing, re-send the notification this often. Zero = notify once until resolved.</summary>
    public TimeSpan               RepeatInterval { get; init; } = TimeSpan.Zero;
    /// <summary>If still firing and un-acknowledged after this long, notify the escalation-only channels. Zero = never.</summary>
    public TimeSpan               EscalateAfter  { get; init; } = TimeSpan.Zero;

    // ── Log source ────────────────────────────────────────────────────────────
    /// <summary>
    /// A log rule's: the Logs page's filter expression; value = count of matching events in the
    /// window, or <see cref="Measure"/>. A trace rule's, with a <see cref="Measure"/>: the Traces
    /// page's TraceQL filter, <c>{ status = error &amp;&amp; .http.route = "/pay" }</c>.
    /// </summary>
    public string?                Filter     { get; init; }
    /// <summary>
    /// The text this rule's TraceQL filter had before strings had escapes (#214), where the store read it in
    /// other words that ask the same (<c>TraceQLString.FromBeforeEscapes</c>). Null otherwise.
    ///
    /// <para>KEPT WHEN THE RULE IS SAVED, and through a restart: a client that read the rule before — a page
    /// left open over the upgrade, a script that puts the whole rule — sends this text and means it as it was
    /// read then, and a group's row may still say it was tracked under it. Gone once the same text is saved
    /// by a client that knows the escapes: it is the filter then, and says what it says now.</para>
    /// </summary>
    [JsonIgnore]
    public string?                FilterBeforeEscapes { get; init; }
    /// <summary>
    /// When true, the rule fires on the ABSENCE of matching events (dead-man's switch): its
    /// condition is <c>count &lt; 1</c>, whatever <see cref="Comparator"/> and
    /// <see cref="Threshold"/> were saved beside it (see <see cref="EffectiveComparator"/>).
    /// </summary>
    public bool                   NoData     { get; init; }

    /// <summary>
    /// What the rule computes. On a log rule null is <see cref="AlertMeasureKind.Count"/> — the rule
    /// as every rule was before measures existed. On a trace rule a measure makes it a TraceQL rule
    /// (<see cref="IsTraceQuery"/>); null is the rule every trace rule was before: <see cref="Service"/>
    /// and <see cref="TraceMetric"/>.
    /// </summary>
    public AlertMeasure?          Measure    { get; init; }

    /// <summary>
    /// With <see cref="GroupBy"/>: one incident per group — its own state, notification,
    /// acknowledgement and silence. False: one value for the rule, the worst group's (what a
    /// metric rule with a group-by has always done).
    /// </summary>
    public bool                   PerGroup   { get; init; }

    /// <summary>How many groups a <see cref="PerGroup"/> rule tracks at most; see <see cref="MaxGroupsLimit"/>.</summary>
    public int                    MaxGroups  { get; init; } = DefaultMaxGroups;

    public const int DefaultMaxGroups = 20;
    /// <summary>The most groups any rule may track: a bound on the states, and on the notifications one check can send.</summary>
    public const int MaxGroupsLimit   = 100;

    // ── Metric source ───────────────────────────────────────────────────────────
    public string?                Metric      { get; init; }
    /// <summary>rate|increase|avg|min|max|last|sum|quantile.</summary>
    public string?                Aggregation { get; init; }
    public double?                Quantile    { get; init; }
    /// <summary>
    /// Metric rules: label keys the series are grouped by. Log rules: properties, as in
    /// <c>group by</c> on the Logs page. TraceQL rules: span fields and attributes, as TraceQL
    /// names them — <c>service</c>, <c>name</c>, <c>kind</c>, <c>status</c>, <c>.http.route</c>.
    /// </summary>
    public string[]?              GroupBy     { get; init; }
    /// <summary>
    /// Metric rules: the label filter, as on the Metrics page — label → value, or <c>a|b</c> for
    /// either; compared by the metric engine (<c>MetricReader.LabelValueMatches</c>).
    /// </summary>
    public Dictionary<string,string>? Labels  { get; init; }

    // ── Trace source ──────────────────────────────────────────────────────────
    public string?                Service     { get; init; }
    public TraceMetricKind        TraceMetric { get; init; } = TraceMetricKind.ErrorRatePct;
    /// <summary>
    /// A search of the Traces page's Filter mode: the rule counts the traces the page lists for it, every one of them
    /// (<see cref="IsTraceCount"/>). Null on any other rule.
    ///
    /// <para>SUCH A RULE HAS A <see cref="Filter"/> AND A <see cref="Measure"/> TOO, which nothing reads here: the near search
    /// in TraceQL (<see cref="AlertTraceSearch.NearQuery"/>) and a count. They are for a release that does not know this field
    /// — one that is gone back to, a page that was open over the upgrade — which then counts the spans it always counted for
    /// such a search.</para>
    /// </summary>
    public AlertTraceSearch?      TraceSearch { get; init; }

    // ── Notification ────────────────────────────────────────────────────────────
    public IReadOnlyList<AlertChannel> Channels { get; init; } = [];
    /// <summary>
    /// Optional message template; placeholders {{name}} {{value}} {{severity}} {{state}} {{threshold}}
    /// {{source}}, and for a rule split by groups {{groups}} {{group}} {{count}}.
    /// </summary>
    public string?                Template { get; init; }

    // ── Derived ─────────────────────────────────────────────────────────────────

    /// <summary>A log rule with the dead-man's switch on: its condition is <c>count &lt; 1</c>.</summary>
    [JsonIgnore]
    public bool IsSilenceRule => NoData && Source == AlertSource.Log;

    /// <summary>The comparison the rule makes — <see cref="Comparator"/>, or <c>&lt;</c> for a <see cref="IsSilenceRule"/>.</summary>
    [JsonIgnore]
    public AlertComparator EffectiveComparator => IsSilenceRule ? AlertComparator.LessThan : Comparator;

    /// <summary>The threshold the rule compares with — <see cref="Threshold"/>, or 1 for a <see cref="IsSilenceRule"/>.</summary>
    [JsonIgnore]
    public double EffectiveThreshold => IsSilenceRule ? 1 : Threshold;

    /// <summary>True when the rule fires above its threshold, so its worst value is the largest.</summary>
    [JsonIgnore]
    public bool FiresAbove => EffectiveComparator is AlertComparator.GreaterThan or AlertComparator.GreaterOrEqual;

    /// <summary>
    /// A log rule that counts, with no groups: read by the road every log rule took before
    /// measures and groups existed — the header count or the event scan — and so evaluated
    /// exactly as it was.
    ///
    /// <para>A group-by alone does not make groups. Before measures existed a log rule's
    /// <see cref="GroupBy"/> was stored and never read (the API took it, the page never sent it),
    /// so a rule saved with one and no measure still counts its filter as a whole. Groups come
    /// with a <see cref="Measure"/> — <c>{ kind: Count }</c> for the worst group's count — or with
    /// <see cref="PerGroup"/>, which no rule had before.</para>
    /// </summary>
    [JsonIgnore]
    public bool IsPlainLogCount =>
        Source == AlertSource.Log
        && (Measure is null || (Measure.Kind == AlertMeasureKind.Count && string.IsNullOrEmpty(Measure.Property)))
        && (GroupBy is null || GroupBy.Length == 0 || (Measure is null && !PerGroup));

    /// <summary>A log rule read as a <c>select</c> (a measure, or a group-by), not as a plain count.</summary>
    [JsonIgnore]
    public bool IsLogAggregation => Source == AlertSource.Log && !IsPlainLogCount;

    /// <summary>
    /// A trace rule set by a TraceQL <see cref="Filter"/> and a <see cref="Measure"/>, as the Traces
    /// page filters. A trace rule without a measure is the rule every trace rule was before —
    /// <see cref="Service"/> and <see cref="TraceMetric"/>, read from the window's per-service
    /// statistics — and its <see cref="Filter"/> and <see cref="GroupBy"/>, which nothing read then,
    /// are not read now either.
    /// </summary>
    [JsonIgnore]
    public bool IsTraceQuery => Source == AlertSource.Trace && Measure is not null && TraceSearch is null;

    /// <summary>A trace rule that counts traces, by the fields the Traces page lists them by (<see cref="TraceSearch"/>).</summary>
    [JsonIgnore]
    public bool IsTraceCount => Source == AlertSource.Trace && TraceSearch is not null;

    /// <summary>A rule with one incident per group: a log rule read as a select, a TraceQL rule, or a metric rule, split by its keys.</summary>
    [JsonIgnore]
    public bool IsPerGroup => PerGroup && GroupBy is { Length: > 0 }
        && (IsLogAggregation || IsTraceQuery || Source == AlertSource.Metric);

    /// <summary>
    /// The reading's values are groups, and the rule compares the worst of them: a log select, a
    /// TraceQL rule, or any rule split by groups. Every other rule reads one value, as it always has.
    /// </summary>
    [JsonIgnore]
    public bool ReadsGroups => IsLogAggregation || IsTraceQuery || IsPerGroup;

    /// <summary>
    /// The rule's value is a count of what the window holds — events, spans, traces — so a group the window
    /// holds none of is at 0, and a count read in part is a floor. A metric's value never is.
    /// </summary>
    [JsonIgnore]
    public bool CountsEvents => Source switch
    {
        AlertSource.Log   => EffectiveMeasure.IsCount,
        AlertSource.Trace => Measure is { } m ? m.Kind == AlertMeasureKind.Count : TraceMetric == TraceMetricKind.SpanCount,
        _                 => false,
    };

    /// <summary>The measure, defaulted: what the rule computes.</summary>
    [JsonIgnore]
    public AlertMeasure EffectiveMeasure => Measure ?? CountMeasure;

    private static readonly AlertMeasure CountMeasure = new();
}

// ── Notification channels ─────────────────────────────────────────────────────

public abstract class AlertChannel
{
    public string Type { get; init; } = "";

    /// <summary>
    /// On a response only: the channel's place in the stored rule. A client sends it back with the
    /// channel, and a hidden secret is kept from THAT stored channel — not from whichever stood at
    /// the same position, which is a different one once a channel before it was removed. Never stored.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Ref { get; set; }

    /// <summary>
    /// On a response only, and only of a channel that has any: its secrets the server cannot read, as
    /// <see cref="FindUnreadableSecrets"/> names them. Never stored.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnreadableSecrets { get; set; }

    /// <summary>When true, this channel only fires on escalation (not on the initial notification).</summary>
    public bool   EscalationOnly { get; set; }
    /// <summary>When set, this channel only fires if the rule's severity is at least this. Null = any severity.</summary>
    public AlertSeverity? MinSeverity { get; set; }

    /// <summary>
    /// The secrets the channel needs and the server cannot read — encrypted with another master key, or
    /// damaged — each by the name of its field, or of its header or its variable. Empty: all can be read.
    ///
    /// <para>Such a secret is in the rule as it is in the database, encrypted
    /// (<see cref="AlertRuleStore"/>), so a rule that is saved keeps it. It is no value to send anyone:
    /// nothing is sent to a channel that has one (<see cref="AlertDispatcher"/>).</para>
    /// </summary>
    public IReadOnlyList<string> FindUnreadableSecrets()
    {
        IEnumerable<(string Name, string? Value)> secrets = this switch
        {
            TelegramChannel t  => [("botToken", t.BotToken)],
            // A mail server that is given no user name is not given the password either.
            SmtpChannel s      => string.IsNullOrEmpty(s.Username) ? [] : [("password", s.Password)],
            WebhookChannel w   => (w.Headers ?? []).Select(static h => (h.Key, (string?)h.Value)),
            SlackChannel s     => [("webhookUrl", s.WebhookUrl)],
            DiscordChannel d   => [("webhookUrl", d.WebhookUrl)],
            TeamsChannel t     => [("webhookUrl", t.WebhookUrl)],
            PagerDutyChannel p => [("routingKey", p.RoutingKey)],
            HttpFlowChannel f  => f.Secrets.Select(static s => (s.Key, (string?)s.Value)),
            _                  => [],
        };
        return [.. secrets.Where(static s => s.Value?.StartsWith(AesGcmSecretProtector.Prefix, StringComparison.Ordinal) ?? false)
                          .Select(static s => s.Name)];
    }
}

/// <summary>POST JSON payload to an HTTP endpoint.</summary>
public sealed class WebhookChannel : AlertChannel
{
    public WebhookChannel() => Type = "webhook";
    public required string Url { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
}

/// <summary>Send an email via SMTP.</summary>
public sealed class SmtpChannel : AlertChannel
{
    public SmtpChannel() => Type = "smtp";
    public required string Host     { get; init; }
    public int             Port     { get; init; } = 587;
    public bool            UseSsl   { get; init; } = true;
    public string?         Username { get; init; }
    public string?         Password { get; init; }
    public required string From     { get; init; }
    public required string To       { get; init; }
}

/// <summary>Send a message via the Telegram Bot API.</summary>
public sealed class TelegramChannel : AlertChannel
{
    public TelegramChannel() => Type = "telegram";
    public required string BotToken { get; init; }
    public required string ChatId   { get; init; }
}

/// <summary>Post to a Slack incoming webhook. The URL is a capability secret.</summary>
public sealed class SlackChannel : AlertChannel
{
    public SlackChannel() => Type = "slack";
    public required string WebhookUrl { get; init; }
}

/// <summary>Post to a Discord webhook. The URL is a capability secret.</summary>
public sealed class DiscordChannel : AlertChannel
{
    public DiscordChannel() => Type = "discord";
    public required string WebhookUrl { get; init; }
}

/// <summary>Post a MessageCard to a Microsoft Teams incoming webhook. The URL is a capability secret.</summary>
public sealed class TeamsChannel : AlertChannel
{
    public TeamsChannel() => Type = "teams";
    public required string WebhookUrl { get; init; }
}

/// <summary>Trigger/resolve a PagerDuty incident via the Events API v2. The routing key is a secret.</summary>
public sealed class PagerDutyChannel : AlertChannel
{
    public PagerDutyChannel() => Type = "pagerduty";
    public required string RoutingKey { get; init; }
}

/// <summary>
/// A multi-step HTTP workflow (Postman-style). Steps run sequentially; a value can be
/// extracted from a response into a variable, and variables (<c>{{name}}</c>) substitute
/// anywhere — URL, header key/value, or body. Secret values live in <see cref="Secrets"/>
/// (encrypted at rest) and are referenced as <c>{{secret.name}}</c>.
/// </summary>
public sealed class HttpFlowChannel : AlertChannel
{
    public HttpFlowChannel() => Type = "httpflow";
    public List<HttpFlowStep>          Steps   { get; init; } = [];
    /// <summary>Secret variables — encrypted at rest, referenced as <c>{{secret.name}}</c>.</summary>
    public Dictionary<string, string>  Secrets { get; init; } = [];
}

public sealed class HttpFlowStep
{
    public string            Name     { get; init; } = "";
    public string            Method   { get; init; } = "POST";      // GET/POST/PUT/PATCH/DELETE
    public string            Url      { get; init; } = "";
    public List<HttpHeader>  Headers  { get; init; } = [];
    public string            BodyType { get; init; } = "none";      // none|json|text|form|xml
    public string?           Body     { get; init; }                // raw template with {{vars}}
    /// <summary>Response values to capture into variables for later steps.</summary>
    public List<HttpExtract> Extracts { get; init; } = [];
}

public sealed class HttpHeader
{
    public string Key   { get; init; } = "";
    public string Value { get; init; } = "";
}

public sealed class HttpExtract
{
    public string Var    { get; init; } = "";       // variable name to set
    public string Source { get; init; } = "json";   // json | xml | header | regex | status
    public string Expr   { get; init; } = "";       // JSONPath / XPath / header name / regex pattern
}

// ── Runtime state + history + silences ──────────────────────────────────────────

/// <summary>Live evaluation state of a rule (not persisted with the rule itself).</summary>
public sealed class AlertStateSnapshot
{
    public required string         RuleId      { get; init; }
    public AlertState              State       { get; init; }
    public double                  LastValue   { get; init; }
    public DateTimeOffset?         PendingSince { get; init; }
    public DateTimeOffset?         LastFiredAt  { get; init; }
    public DateTimeOffset          EvaluatedAt  { get; init; }
    /// <summary>When the current firing incident was acknowledged (mutes re-notify). Null = not acked.</summary>
    public DateTimeOffset?         AckedAt      { get; init; }
    public string?                 AckedBy      { get; init; }

    /// <summary>For a rule split by groups: the groups it tracks, worst first. Null for any other rule.</summary>
    public IReadOnlyList<AlertGroupStateSnapshot>? Groups { get; init; }

    /// <summary>Groups past the threshold that the rule did not track at its last check: <see cref="AlertRule.MaxGroups"/> was reached.</summary>
    public int                     GroupsOverLimit { get; init; }

    /// <summary>
    /// Every group the last check's window held that the rule does not track — past the threshold
    /// (<see cref="GroupsOverLimit"/>) or not. Under "count &lt; N" a quiet group not tracked is one
    /// the rule will not miss when it goes silent: this says how many there are.
    /// </summary>
    public int                     GroupsNotTracked { get; init; }

    /// <summary>
    /// How many groups the rule tracks, and how many of them fire and wait — counts a caller sees
    /// even when <see cref="Groups"/> is withheld from it (a group's key is data from the rule's
    /// source, and only a user who may view that source sees it).
    /// </summary>
    public int                     GroupsTotal   { get; init; }
    public int                     GroupsFiring  { get; init; }
    public int                     GroupsPending { get; init; }

    /// <summary>Why the rule is not evaluated — its filter no longer parses. Null while it is.</summary>
    public string?                 Error        { get; init; }

    /// <summary>
    /// The checks have been passing the rule by — no search slot was free, its store could not
    /// answer, its span read ran out of time, a check of it failed, or a read of part of its window
    /// decided nothing — and since when; null once a check reads it and decides. Said here, and not only in the server log
    /// once a minute: a rule that is not checked cannot fire, and that is the operator's to know.
    /// </summary>
    public AlertSkip?              Skipped      { get; init; }
}

/// <summary>
/// Why the checks pass a rule by — <c>busy</c>, <c>budget</c>, <c>partial</c>, <c>failed</c>,
/// <c>loading</c>, <c>degraded</c>, <c>closed</c> — and since when. <paramref name="Groups"/>: of a
/// rule split by groups, <c>partial</c> for some of them — how many tracked groups the last check left
/// with no verdict while it decided the others; null when it decided none, or the rule is not split.
/// </summary>
/// <param name="Error">
/// For <c>failed</c> by the filter's own fault, met while it ran (#208) — a pattern past its clock on
/// a value, the matches of a read past theirs: the last check's words for it, which name the pattern
/// and say what to change. Null for any other failure: a store's or the server's own may carry a path
/// or an internal of the server, so those stay in its log. The words are about the rule's filter and
/// the length of a value it met — data of the rule's source, for a reader who may view that source.
/// A rule saved with another filter, or over another source, shows no skip with words until its next check.
/// </param>
public sealed record AlertSkip(string Reason, DateTimeOffset Since, int? Groups = null, string? Error = null);

/// <summary>One group of a rule split by groups, as the state endpoint shows it.</summary>
public sealed class AlertGroupStateSnapshot
{
    /// <summary>The group's stable id: what an acknowledgement or a silence of this one group names.</summary>
    public required string                  Id    { get; init; }
    /// <summary>The group's values in <see cref="AlertRule.GroupBy"/> order; null where an event did not carry the key.</summary>
    public required IReadOnlyList<string?>  Key   { get; init; }
    public required string                  Label { get; init; }
    public AlertState                       State { get; init; }
    /// <summary>The value at the last check, or null when the window held nothing to compute it from.</summary>
    public double?                          Value { get; init; }
    public DateTimeOffset?                  PendingSince { get; init; }
    public DateTimeOffset?                  FiringSince  { get; init; }
    public DateTimeOffset?                  LastFiredAt  { get; init; }
    /// <summary>The last check whose window held the group.</summary>
    public DateTimeOffset?                  LastSeen     { get; init; }
    public DateTimeOffset?                  AckedAt      { get; init; }
    public string?                          AckedBy      { get; init; }
}

/// <summary>A persisted state-transition record for the history timeline.</summary>
public sealed class AlertHistoryEntry
{
    public required string         RuleId    { get; init; }
    public required string         RuleName  { get; init; }
    public AlertSeverity           Severity  { get; init; }
    public AlertState              State     { get; init; } // Firing or Ok (resolved)
    public double                  Value     { get; init; }
    public double                  Threshold { get; init; }
    public required DateTimeOffset At        { get; init; }
    /// <summary>The group the transition belongs to — its id and label — for a rule split by groups; null otherwise.</summary>
    public string?                 GroupId   { get; init; }
    public string?                 Group     { get; init; }
    /// <summary>
    /// Why a resolve that the rule's own check did not decide happened — an operator's act: the group
    /// forgotten ("group forgotten by X"), the rule changed, disabled or deleted (#202). Null otherwise.
    /// </summary>
    public string?                 Note      { get; init; }
}

/// <summary>Temporarily mutes a rule's notifications — or one group's — until <see cref="Until"/>.</summary>
public sealed class AlertSilence
{
    public required string         Id     { get; init; }
    public required string         RuleId { get; init; }
    public string?                 Reason { get; init; }
    public required DateTimeOffset Until  { get; init; }
    public DateTimeOffset          CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    /// <summary>The one group it mutes, by id, with its label for display; null mutes the whole rule.</summary>
    public string?                 GroupId { get; init; }
    public string?                 Group   { get; init; }
}

/// <summary>
/// A recurring maintenance window that suppresses alert notifications on a daily schedule
/// (e.g. nightly deploys). While active it mutes matching rules — like a silence, but
/// scheduled and repeating rather than one-off.
/// </summary>
public sealed class MaintenanceWindow
{
    public required string  Id      { get; init; }
    public required string  Name    { get; init; }
    public bool             Enabled { get; init; } = true;
    /// <summary>Days the window is active. Bit 0 = Sunday … bit 6 = Saturday. 127 = every day.</summary>
    public int              DaysOfWeek     { get; init; } = 127;
    /// <summary>Start time as minutes from midnight UTC (0–1439).</summary>
    public int              StartMinuteUtc { get; init; }
    /// <summary>Window length in minutes (may cross midnight).</summary>
    public int              DurationMinutes { get; init; } = 60;
    /// <summary>When set, only suppresses rules at this severity or below (null = all severities).</summary>
    public AlertSeverity?   MaxSeverity    { get; init; }

    /// <summary>True if the window covers <paramref name="nowUtc"/> (handles cross-midnight spill).</summary>
    public bool IsActiveAt(DateTimeOffset nowUtc)
    {
        if (!Enabled || DurationMinutes <= 0) return false;
        int nowMin = nowUtc.Hour * 60 + nowUtc.Minute;
        int nowDow = (int)nowUtc.DayOfWeek; // 0 = Sunday
        // A window active now may have started today (offset 0) or yesterday (offset 1, crossing midnight).
        for (int offset = 0; offset <= 1; offset++)
        {
            int startDow = (nowDow - offset + 7) % 7;
            if ((DaysOfWeek & (1 << startDow)) == 0) continue;
            int elapsed = nowMin + offset * 1440 - StartMinuteUtc;
            if (elapsed >= 0 && elapsed < DurationMinutes) return true;
        }
        return false;
    }

    public bool Matches(AlertSeverity severity) => MaxSeverity is null || severity <= MaxSeverity.Value;
}

// ── Firing event ──────────────────────────────────────────────────────────────

/// <summary>Payload passed to channel dispatchers on a state transition.</summary>
public sealed record AlertFiredEvent
{
    public required AlertRule      Rule    { get; init; }
    public required AlertState     State   { get; init; } // Firing or Ok (resolved)
    public required double         Value   { get; init; }
    public required DateTimeOffset At      { get; init; }
    /// <summary>True for a manual "send test" — rendered with a TEST marker, not tied to state.</summary>
    public bool                    IsTest  { get; init; }
    /// <summary>True when this is an escalation notification (routed to escalation-only channels).</summary>
    public bool                    IsEscalation { get; init; }
    /// <summary>Representative sample events (log source only), up to 5.</summary>
    public IReadOnlyList<Ameto.Core.LogEvent> SampleEvents { get; init; } = [];

    /// <summary>
    /// For a rule split by groups: the groups this notification is about — the ones that fired,
    /// resolved, were re-sent or escalated at this check, worst first. Empty for any other rule.
    /// <see cref="Value"/> is then the worst of them, so a receiver that knows nothing of groups
    /// still reads a value that crossed the threshold.
    /// </summary>
    public IReadOnlyList<AlertGroupNotice> Groups { get; init; } = [];

    /// <summary>Groups still firing that this notification is not about.</summary>
    public int                     OtherFiring { get; init; }

    /// <summary>Groups past the threshold the rule does not track (<see cref="AlertRule.MaxGroups"/>).</summary>
    public int                     GroupsOverLimit { get; init; }

    /// <summary>
    /// Why a rule as a whole resolved other than by its value — "rule changed", when it was split
    /// into groups and its own incident closed. Null otherwise; a group's reason is its own
    /// (<see cref="AlertGroupNotice.Note"/>).
    /// </summary>
    public string?                 Note { get; init; }

    /// <summary>
    /// The value was read from part of the window — "by the newest 10,000 spans of the window": a
    /// count is then a floor, and an error rate, percentile, max or average is that of the spans
    /// read. Null when the read was whole.
    /// </summary>
    public string?                 ReadNote { get; init; }

    /// <summary>
    /// For a rule's own resolve that goes through a silence (#204): the rule's receivers known to have
    /// been handed nothing of the incident (<see cref="AlertDispatcher.ReceiverIdOf"/>), which do not
    /// get its resolve. Null on every other notification — a resolve no silence mutes goes to every
    /// receiver. A group's are its own (<see cref="AlertGroupNotice.Missed"/>).
    /// </summary>
    internal IReadOnlySet<string>? Missed { get; init; }

    /// <summary>
    /// The receivers known to have been handed something of a rule's own incident, null when none is known:
    /// they get its resolve whatever the rule's severity is by then (<see cref="ForReached"/>) — a trigger,
    /// a re-send and an escalation go by the severity alone. A group's are its own (<see cref="AlertGroupNotice.Reached"/>).
    /// </summary>
    internal IReadOnlySet<string>? Reached { get; init; }

    /// <summary>
    /// What of this notification one receiver is to get: all of it, but for the resolves of incidents
    /// it was handed nothing of (<see cref="Missed"/>). Null when that leaves nothing.
    /// </summary>
    internal AlertFiredEvent? For(string receiverId) =>
        Missed?.Contains(receiverId) == true ? null : Only(g => g.Missed?.Contains(receiverId) != true);

    /// <summary>
    /// What of this resolve a receiver is to get that no severity lets it reach: the resolves of the
    /// incidents it was handed something of (<see cref="Reached"/>). Null when there are none.
    /// </summary>
    internal AlertFiredEvent? ForReached(string receiverId) =>
        Groups.Count == 0 ? (Reached?.Contains(receiverId) == true ? this : null) : Only(g => g.Reached?.Contains(receiverId) == true);

    /// <summary>This notification with those of its groups <paramref name="its"/> picks; null when it has groups and none is picked.</summary>
    private AlertFiredEvent? Only(Func<AlertGroupNotice, bool> its)
    {
        var picked = Groups.Where(its).ToList();
        if (picked.Count == Groups.Count) return this;
        return picked.Count == 0 ? null : this with { Groups = picked, Value = picked[0].Value };
    }
}

/// <summary>One group in a notification.</summary>
public sealed record AlertGroupNotice
{
    public required string                 Id    { get; init; }
    public required IReadOnlyList<string?> Key   { get; init; }
    public required string                 Label { get; init; }
    public double                          Value { get; init; }
    /// <summary>Why a resolve happened other than by its value — "no data since 13:40". Null otherwise.</summary>
    public string?                         Note  { get; init; }

    /// <summary>For a resolve: whether a receiver has the group's incident open (#204) — what lets it through a silence.</summary>
    internal bool                          Open   { get; init; }
    /// <summary>For a resolve: the rule's receivers known to have been handed nothing of that incident; null when there are none.</summary>
    internal IReadOnlySet<string>?         Missed { get; init; }
    /// <summary>For a resolve: the receivers known to have been handed something of that incident; null when none is known.</summary>
    internal IReadOnlySet<string>?         Reached { get; init; }
    /// <summary>
    /// For a resolve: whether the group was firing, so the history records it. One of a group that is
    /// not — pending, its incident still open at a receiver from before a silence — is only sent: the
    /// history has that incident's resolve already, and nothing fired since.
    /// </summary>
    internal bool                          WasFiring { get; init; }
}
