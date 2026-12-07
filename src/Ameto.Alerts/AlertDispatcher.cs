using System.Globalization;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Ameto.Alerts;

/// <summary>
/// Dispatches an alert state-transition (firing or resolved) to every channel on the rule.
/// Channels run concurrently; a channel failure is logged and does not affect the others. What one
/// check sends reaches each channel in the order the check decided it.
/// </summary>
public sealed class AlertDispatcher
{
    private readonly ILogger<AlertDispatcher> _logger;
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly HttpClient _http;
    private static readonly JsonSerializerOptions _json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public AlertDispatcher(ILogger<AlertDispatcher> logger) : this(logger, null) { }

    /// <summary>Test seam: every request goes through <paramref name="handler"/> — a test reads what each channel was sent.</summary>
    internal AlertDispatcher(ILogger<AlertDispatcher> logger, HttpMessageHandler? handler)
    {
        _logger = logger;
        _http   = handler is null ? SharedHttp : new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
    }

    public async Task DispatchAsync(AlertFiredEvent fired)
    {
        LogEvent(fired);
        await Task.WhenAll(fired.Rule.Channels.Where(ch => Takes(ch, fired)).Select(ch => DispatchOneAsync(ch, fired)));
    }

    /// <summary>
    /// What one check of one rule sends, in the order it decided it — a resolve before a trigger,
    /// then a re-send, then an escalation — sent to each channel one after another, in that order.
    /// A receiver that keeps an incident by an id (PagerDuty's dedup key, a webhook's
    /// <c>groups[].id</c>) must not get a group's trigger before the resolve that came first, or it
    /// closes what fires; and a chat must not end on "resolved" for a group that fires. The channels
    /// run side by side, as for one notification: a channel that does not answer holds back only
    /// its own.
    /// </summary>
    /// <param name="events">One rule's: the channels are the first event's rule's.</param>
    public async Task DispatchAsync(IReadOnlyList<AlertFiredEvent> events)
    {
        if (events.Count == 0) return;
        foreach (var e in events) LogEvent(e);

        var sends = new List<Task>();
        foreach (var channel in events[0].Rule.Channels)
        {
            List<AlertFiredEvent>? mine = null;
            foreach (var e in events)
                if (Takes(channel, e)) (mine ??= []).Add(e);
            if (mine is not null) sends.Add(SendInOrderAsync(channel, mine));
        }
        await Task.WhenAll(sends);
    }

    /// <summary>
    /// One channel's part of a check: each send waits for the one before it. A send logs its own
    /// failure; one that throws all the same is said here, and the sends after it still go.
    /// </summary>
    private async Task SendInOrderAsync(AlertChannel channel, List<AlertFiredEvent> events)
    {
        foreach (var e in events)
        {
            try { await DispatchOneAsync(channel, e); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Alert dispatch to a {Channel} channel failed for rule {Rule}; the notifications after it still go",
                    channel.GetType().Name, e.Rule.Name);
            }
        }
    }

    private void LogEvent(AlertFiredEvent fired)
    {
        bool resolved = fired.State == AlertState.Ok;
        _logger.Log(resolved && !fired.IsTest ? LogLevel.Information : LogLevel.Warning,
            "Alert {State}: [{Rule}] value={Value} threshold={Threshold} at {At:O}",
            fired.IsTest ? "TEST" : fired.IsEscalation ? "ESCALATED" : resolved ? "RESOLVED" : "FIRING",
            fired.Rule.Name, fired.Value, fired.Rule.EffectiveThreshold, fired.At);
    }

    /// <summary>
    /// Whether a channel takes an event: a test hits every channel; otherwise a channel must pass
    /// its severity gate, and the tier must match (escalation events → escalation-only channels;
    /// the initial firing → non-escalation channels; a resolve → all matching channels).
    /// </summary>
    private static bool Takes(AlertChannel c, AlertFiredEvent f) =>
        f.IsTest || SeverityAllows(c, f.Rule.Severity) && (f.State == AlertState.Ok || c.EscalationOnly == f.IsEscalation);

    private static bool SeverityAllows(AlertChannel c, AlertSeverity ruleSeverity) =>
        c.MinSeverity is null || ruleSeverity >= c.MinSeverity.Value;

    private Task DispatchOneAsync(AlertChannel channel, AlertFiredEvent fired) => channel switch
    {
        WebhookChannel   wh => SendWebhookAsync(wh, fired),
        SmtpChannel      sm => SendSmtpAsync(sm, fired),
        TelegramChannel  tg => SendTelegramAsync(tg, fired),
        SlackChannel     sl => SendSlackAsync(sl, fired),
        DiscordChannel   dc => SendDiscordAsync(dc, fired),
        TeamsChannel     tm => SendTeamsAsync(tm, fired),
        PagerDutyChannel pd => SendPagerDutyAsync(pd, fired),
        HttpFlowChannel  hf => SendHttpFlowAsync(hf, fired),
        _                   => Task.CompletedTask,
    };

    // ── HTTP flow (multi-step, Postman-style) ───────────────────────────────────

    private async Task SendHttpFlowAsync(HttpFlowChannel ch, AlertFiredEvent fired)
    {
        try { await HttpFlowExecutor.RunAsync(ch, BuildFlowVars(fired), _http, _logger, CancellationToken.None); }
        catch (Exception ex) { _logger.LogError(ex, "HTTP flow dispatch failed for rule {Rule}", fired.Rule.Name); }
    }

    private static Dictionary<string, string> BuildFlowVars(AlertFiredEvent fired)
    {
        var r = fired.Rule;
        bool resolved = fired.State == AlertState.Ok;
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["alert.name"]      = r.Name,
            ["alert.value"]     = Fmt(fired.Value),
            ["alert.threshold"] = Fmt(r.EffectiveThreshold),
            ["alert.severity"]  = r.Severity.ToString().ToLowerInvariant(),
            ["alert.state"]     = fired.IsTest ? "test" : resolved ? "resolved" : "firing",
            ["alert.source"]    = r.Source.ToString().ToLowerInvariant(),
            ["alert.message"]   = RenderMessage(fired),
            ["alert.at"]        = fired.At.ToString("O"),
            ["alert.groups"]    = GroupLines(fired),
            ["alert.group"]     = fired.Groups.Count > 0 ? fired.Groups[0].Label : "",
            ["alert.count"]     = fired.Groups.Count.ToString(CultureInfo.InvariantCulture),
        };
    }

    // ── Message rendering ───────────────────────────────────────────────────────

    /// <summary>The most groups a message lists by name; the rest are counted.</summary>
    private const int ListedGroups = 5;

    /// <summary>
    /// Renders the notification text — custom template or a sensible default.
    ///
    /// <para><b>A group's label is data from the logs</b> — a request path, a user agent — set by
    /// whoever sends the requests. A chat channel reads its text as markup: in Slack <c>&lt;!channel&gt;</c>
    /// pings a channel and <c>&lt;https://…|text&gt;</c> is a link, in Discord and Teams <c>[text](url)</c>
    /// is one. So the labels and notes of groups pass through <paramref name="escape"/>, the channel's
    /// own escaping; plain-text channels (Telegram without a parse mode, e-mail) take them as they are.</para>
    /// </summary>
    private static string RenderMessage(AlertFiredEvent fired, Func<string, string>? escape = null)
    {
        var r = fired.Rule;
        escape ??= static s => s;
        bool resolved = fired.State == AlertState.Ok;
        string status = fired.IsTest       ? "🧪 TEST"
                      : fired.IsEscalation ? "⏫ ESCALATED"
                      : resolved           ? "✅ RESOLVED"
                                           : Icon(r.Severity) + " FIRING";

        if (!string.IsNullOrWhiteSpace(r.Template))
        {
            var text = r.Template
                .Replace("{{name}}",      r.Name)
                .Replace("{{value}}",     Fmt(fired.Value))
                .Replace("{{threshold}}", Fmt(r.EffectiveThreshold))
                .Replace("{{severity}}",  r.Severity.ToString().ToLowerInvariant())
                .Replace("{{state}}",     resolved ? "resolved" : "firing")
                .Replace("{{source}}",    r.Source.ToString().ToLowerInvariant());
            // The groups' placeholders are a split rule's: in any other rule's template they are text
            // that was written before they existed, and stay as written ("{{count}}" is not a 0).
            if (fired.Groups.Count > 0 || r.IsPerGroup)
                text = text
                    .Replace("{{groups}}", GroupLines(fired, escape))
                    .Replace("{{group}}",  fired.Groups.Count > 0 ? escape(fired.Groups[0].Label) : "")
                    .Replace("{{count}}",  fired.Groups.Count.ToString(CultureInfo.InvariantCulture));
            return text;
        }

        var sb = new StringBuilder();
        if (fired.Groups.Count > 0)
        {
            // A rule split by groups: what crossed, group by group, then what the rule is.
            sb.AppendLine($"{status} — {r.Name}");
            sb.AppendLine($"{Plural(fired.Groups.Count, "group")} · {Measure(r)} {Op(r.EffectiveComparator)} {Fmt(r.EffectiveThreshold)} "
                        + $"in {(int)r.Window.TotalSeconds}s · {r.Severity.ToString().ToLowerInvariant()}");
            sb.Append(GroupLines(fired, escape));
            if (fired.OtherFiring > 0)
                sb.AppendLine($"{Plural(fired.OtherFiring, "other group")} still firing");
            if (fired.GroupsOverLimit > 0)
                sb.AppendLine($"+{Plural(fired.GroupsOverLimit, "group")} past the threshold not tracked (limit {r.MaxGroups})");
            if (fired.ReadNote is not null) sb.AppendLine($"({fired.ReadNote})");
            AppendWhat(sb, r);
            if (r.GroupBy is { Length: > 0 }) sb.AppendLine($"by: {string.Join(", ", r.GroupBy)}");
            sb.AppendLine($"at {fired.At:yyyy-MM-dd HH:mm:ss} UTC");
            return sb.ToString();
        }

        sb.AppendLine($"{status} — {r.Name}");
        if (fired.Note is not null) sb.AppendLine($"({fired.Note})");
        sb.AppendLine($"severity: {r.Severity.ToString().ToLowerInvariant()} · source: {r.Source.ToString().ToLowerInvariant()}");
        sb.AppendLine($"value {Fmt(fired.Value)} {Op(r.EffectiveComparator)} {Fmt(r.EffectiveThreshold)} (window {(int)r.Window.TotalSeconds}s)");
        if (fired.ReadNote is not null) sb.AppendLine($"({fired.ReadNote})");
        if (r.IsLogAggregation || r.IsTraceQuery)
            sb.AppendLine($"measure: {Measure(r)}{(r.GroupBy is { Length: > 0 } g ? " · worst of " + string.Join(", ", g) : "")}");
        AppendWhat(sb, r);
        if (r.Source == AlertSource.Metric && r.GroupBy is { Length: > 0 } mg) sb.AppendLine($"worst of: {string.Join(", ", mg)}");
        if (r.Source == AlertSource.Trace && !r.IsTraceQuery && !string.IsNullOrEmpty(r.Service)) sb.AppendLine($"service: {r.Service} · {r.TraceMetric}");
        sb.AppendLine($"at {fired.At:yyyy-MM-dd HH:mm:ss} UTC");
        return sb.ToString();
    }

    /// <summary>
    /// What the rule reads, as its author wrote it: a log or TraceQL rule's filter; a metric rule's
    /// metric, aggregation and label filter. The rule's own text, not data from the window — so not
    /// escaped, as a log rule's filter never was.
    /// </summary>
    private static void AppendWhat(StringBuilder sb, AlertRule r)
    {
        if (r.Source == AlertSource.Metric)
        {
            if (!string.IsNullOrEmpty(r.Metric)) sb.AppendLine($"metric: {r.Metric}");
            if (r.Labels is { Count: > 0 } labels)
                sb.AppendLine($"labels: {string.Join(", ", labels.OrderBy(l => l.Key, StringComparer.Ordinal).Select(l => $"{l.Key}={l.Value}"))}");
            return;
        }
        if ((r.Source == AlertSource.Log || r.IsTraceQuery) && !string.IsNullOrEmpty(r.Filter)) sb.AppendLine($"filter: {r.Filter}");
    }

    /// <summary>One line per group — "• payments-api — 96", with a resolve's note — the first <see cref="ListedGroups"/>, then a count of the rest.</summary>
    private static string GroupLines(AlertFiredEvent fired, Func<string, string>? escape = null)
    {
        if (fired.Groups.Count == 0) return "";
        escape ??= static s => s;
        var sb = new StringBuilder();
        for (int i = 0; i < fired.Groups.Count && i < ListedGroups; i++)
        {
            var g = fired.Groups[i];
            sb.Append("• ").Append(escape(g.Label)).Append(" — ").Append(Fmt(g.Value));
            if (g.Note is not null) sb.Append(" (").Append(escape(g.Note)).Append(')');
            sb.AppendLine();
        }
        if (fired.Groups.Count > ListedGroups) sb.AppendLine($"(+{fired.Groups.Count - ListedGroups} more)");
        return sb.ToString();
    }

    // ── Each chat channel's escaping of text from the logs ──────────────────────

    /// <summary>
    /// Slack's mrkdwn: <c>&amp;</c>, <c>&lt;</c> and <c>&gt;</c> are its control characters — every link,
    /// mention and <c>&lt;!channel&gt;</c> is written between angle brackets — so escaping these three,
    /// as Slack asks, leaves a label nothing to link or ping with.
    /// </summary>
    internal static string EscapeSlack(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static readonly System.Buffers.SearchValues<char> MarkdownSpecials = System.Buffers.SearchValues.Create("\\`*_~|>[]()#<");

    /// <summary>
    /// Discord's markdown: a backslash before every character its markdown reads — so <c>[x](http://…)</c>
    /// stays text, not a link — and <c>@</c> followed by a zero-width space, so <c>@everyone</c> is no mention.
    /// </summary>
    internal static string EscapeDiscord(string s) => EscapeMarkdown(s).Replace("@", "@​");

    /// <summary>
    /// Teams' card text: markdown, and some HTML. A backslash before the markdown characters, and the
    /// HTML ones as entities.
    /// </summary>
    internal static string EscapeTeams(string s) =>
        EscapeMarkdown(s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;"));

    private static string EscapeMarkdown(string s)
    {
        if (s.AsSpan().IndexOfAny(MarkdownSpecials) < 0) return s;
        var sb = new StringBuilder(s.Length + 8);
        foreach (char c in s)
        {
            if (MarkdownSpecials.Contains(c)) sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// What a rule computes: a log rule's as the Logs page would write it — <c>count</c>,
    /// <c>avg(Elapsed)</c>; a trace rule's over its spans — <c>count</c>, <c>error rate %</c>,
    /// <c>p95(duration)</c>, in ms; a metric rule's as its aggregation of the metric — <c>rate(http_requests_total)</c>.
    /// </summary>
    private static string Measure(AlertRule r)
    {
        if (r.Source == AlertSource.Metric)
        {
            // As the engine reads it (AlertEvaluator.MetricRequest): an aggregation it does not know is "last".
            string agg = AlertEvaluator.AggregationOf(r).ToString().ToLowerInvariant();
            if (agg == "quantile" && r.Quantile is { } q) agg = $"quantile {q.ToString("0.###", CultureInfo.InvariantCulture)}";
            return $"{agg}({r.Metric})";
        }
        var m = r.EffectiveMeasure;
        if (r.Source == AlertSource.Trace)
            return m.Kind switch
            {
                AlertMeasureKind.Count     => "count",
                AlertMeasureKind.ErrorRate => "error rate %",
                _                          => $"{m.Kind.ToString().ToLowerInvariant()}(duration)",   // p50 … p99, max, avg: ms
            };
        return m.Kind switch
        {
            AlertMeasureKind.Count   => "count",
            AlertMeasureKind.CountOf => $"count({m.Property})",
            _                        => $"{m.Kind.ToString().ToLowerInvariant()}({m.Property})",
        };
    }

    private static string Plural(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    private static string Icon(AlertSeverity s) => s switch
    {
        AlertSeverity.Critical => "🔴",
        AlertSeverity.Warning  => "🟠",
        _                      => "🔵",
    };
    private static string Op(AlertComparator c) => c switch
    {
        AlertComparator.GreaterThan => ">", AlertComparator.GreaterOrEqual => "≥",
        AlertComparator.LessThan => "<", AlertComparator.LessOrEqual => "≤", _ => "?",
    };
    private static string Fmt(double v) => v == Math.Floor(v) ? ((long)v).ToString() : v.ToString("0.##");

    // ── Telegram ────────────────────────────────────────────────────────────────

    private async Task SendTelegramAsync(TelegramChannel ch, AlertFiredEvent fired)
    {
        try
        {
            var url = $"https://api.telegram.org/bot{ch.BotToken}/sendMessage";
            var payload = new { chat_id = ch.ChatId, text = RenderMessage(fired), disable_web_page_preview = true };
            var content = new StringContent(JsonSerializer.Serialize(payload, _json), Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(url, content);
            if (!resp.IsSuccessStatusCode)
                _logger.LogWarning("Telegram sendMessage returned {Status} for chat {Chat}", resp.StatusCode, ch.ChatId);
        }
        catch (Exception ex) { _logger.LogError(ex, "Telegram dispatch to {Chat} failed", ch.ChatId); }
    }

    // ── Slack / Discord / Teams (incoming webhooks) ─────────────────────────────

    private async Task SendSlackAsync(SlackChannel ch, AlertFiredEvent fired)
    {
        try
        {
            var payload = new { attachments = new[] { new
            {
                color    = ColorHex(fired),
                fallback = fired.Rule.Name,
                text     = RenderMessage(fired, EscapeSlack),
            } } };
            await PostJsonAsync(ch.WebhookUrl, payload, "Slack");
        }
        catch (Exception ex) { _logger.LogError(ex, "Slack dispatch failed for rule {Rule}", fired.Rule.Name); }
    }

    private async Task SendDiscordAsync(DiscordChannel ch, AlertFiredEvent fired)
    {
        try
        {
            bool resolved = fired.State == AlertState.Ok;
            // No mention of any kind may ping, whatever the text holds.
            var payload = new
            {
                embeds = new[] { new
                {
                    title       = (resolved ? "✅ RESOLVED — " : Icon(fired.Rule.Severity) + " FIRING — ") + fired.Rule.Name,
                    description = RenderMessage(fired, EscapeDiscord),
                    color       = ColorInt(fired),
                } },
                allowed_mentions = new { parse = Array.Empty<string>() },
            };
            await PostJsonAsync(ch.WebhookUrl, payload, "Discord");
        }
        catch (Exception ex) { _logger.LogError(ex, "Discord dispatch failed for rule {Rule}", fired.Rule.Name); }
    }

    private async Task SendTeamsAsync(TeamsChannel ch, AlertFiredEvent fired)
    {
        try
        {
            bool resolved = fired.State == AlertState.Ok;
            // MessageCard uses '@'-prefixed keys → build via dictionary.
            var payload = new Dictionary<string, object>
            {
                ["@type"]      = "MessageCard",
                ["@context"]   = "http://schema.org/extensions",
                ["themeColor"] = ColorHex(fired).TrimStart('#'),
                ["summary"]    = fired.Rule.Name,
                ["title"]      = (resolved ? "RESOLVED — " : "FIRING — ") + fired.Rule.Name,
                ["text"]       = RenderMessage(fired, EscapeTeams).Replace("\n", "  \n"), // Teams needs 2 spaces for a line break
            };
            await PostJsonAsync(ch.WebhookUrl, payload, "Teams");
        }
        catch (Exception ex) { _logger.LogError(ex, "Teams dispatch failed for rule {Rule}", fired.Rule.Name); }
    }

    // ── PagerDuty (Events API v2) ───────────────────────────────────────────────

    /// <summary>How many of one notification's groups go to PagerDuty at once.</summary>
    internal const int PagerDutyGroupsAtOnce = 4;

    /// <summary>
    /// A rule split by groups opens an incident per group, so each closes on its own: one event per
    /// group, its dedup key the rule's and the group's id. The groups are incidents apart, so they go
    /// <see cref="PagerDutyGroupsAtOnce"/> at a time, each on its own — one that fails, or takes its
    /// <see cref="PagerDutyBudget"/>, keeps no other from its own. The notification after this one
    /// waits for all of them (<see cref="SendInOrderAsync"/>): a group's resolve is answered before
    /// its trigger.
    /// </summary>
    private async Task SendPagerDutyAsync(PagerDutyChannel ch, AlertFiredEvent fired)
    {
        if (fired.Groups.Count > 0)
        {
            await Parallel.ForEachAsync(fired.Groups, new ParallelOptions { MaxDegreeOfParallelism = PagerDutyGroupsAtOnce },
                async (g, _) => await PostPagerDutyAsync(ch, fired, "ameto-" + fired.Rule.Id + "-" + g.Id, g.Value, g.Label, g.Id));
            return;
        }
        // dedup_key ties trigger↔resolve to the same incident.
        await PostPagerDutyAsync(ch, fired, "ameto-" + fired.Rule.Id, fired.Value, null, null);
    }

    /// <summary>The Events API v2 endpoint every PagerDuty event goes to.</summary>
    private const string PagerDutyEventsUrl = "https://events.pagerduty.com/v2/enqueue";

    /// <summary>
    /// How long one PagerDuty event may take, its retries included: a request's own limit, 15 s.
    /// Internal and settable for tests.
    /// </summary>
    internal TimeSpan PagerDutyBudget { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The wait before a PagerDuty event's first retry, doubled before each one after. Internal and settable for tests.</summary>
    internal TimeSpan PagerDutyRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// One PagerDuty event. PagerDuty takes it with a 2xx (202); an event it did not take is a failure
    /// like a request that threw. One it may take later — 429, too many events; a 5xx; no answer — is
    /// sent again while its <see cref="PagerDutyBudget"/> lasts, a wait that doubles between tries;
    /// one it refused — any other 4xx: the body or the routing key — is not, as a retry gets the same
    /// answer. An event that does not go is logged with the rule, the group's id — never its label,
    /// data from the source — PagerDuty's last answer, and what the last try came to when it was not
    /// that answer: "500 (InternalServerError), then no answer within 15 s".
    /// </summary>
    private async Task PostPagerDutyAsync(PagerDutyChannel ch, AlertFiredEvent fired, string dedupKey, double value, string? group, string? groupId)
    {
        string body = JsonSerializer.Serialize(PagerDutyBody(ch, fired, dedupKey, value, group), _json);
        using var budget = new CancellationTokenSource(PagerDutyBudget);
        var wait = PagerDutyRetryDelay;
        int attempts = 0;
        string? said = null;   // PagerDuty's last answer
        string answer;         // what the last try came to
        Exception? error = null;
        while (true)
        {
            attempts++;
            try
            {
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var resp = await _http.PostAsync(PagerDutyEventsUrl, content, budget.Token);
                if (resp.IsSuccessStatusCode) return;
                int status = (int)resp.StatusCode;
                said = answer = $"{status} ({resp.StatusCode})";
                error  = null;
                if (status != 429 && status < 500) break;   // refused: sent again, it is refused again
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                answer = $"no answer within {PagerDutyBudget.TotalSeconds:0.#} s";
                break;
            }
            catch (Exception ex)
            {
                answer = "the request failed";
                error  = ex;
            }
            try { await Task.Delay(wait, budget.Token); }
            catch (OperationCanceledException) { break; }   // no time left for another try
            wait *= 2;
        }

        string told = said is null || said == answer ? answer : said + ", then " + answer;
        if (groupId is null)
            _logger.LogError(error, "PagerDuty did not take the event for rule {Rule}: {Answer}, after {Attempts} attempt(s)",
                fired.Rule.Name, told, attempts);
        else
            _logger.LogError(error, "PagerDuty did not take the event for rule {Rule}, group {Group}: {Answer}, after {Attempts} attempt(s)",
                fired.Rule.Name, groupId, told, attempts);
    }

    /// <summary>
    /// The longest <c>payload.summary</c> PagerDuty takes: 1024 characters (Events API v2). An event
    /// with a longer one is refused, and the incident is never opened.
    /// </summary>
    internal const int PagerDutySummaryLimit = 1024;

    /// <summary>
    /// The incident's title: the rule's name, the group's label, and the value against the threshold.
    /// A name or a label long enough to pass <see cref="PagerDutySummaryLimit"/> is cut with an
    /// ellipsis — not in a surrogate pair — and the value and threshold are kept.
    /// </summary>
    internal static string PagerDutySummary(AlertFiredEvent fired, string? group, double value)
    {
        string head = group is null ? fired.Rule.Name : fired.Rule.Name + " · " + group;
        string tail = $": {Fmt(value)} {Op(fired.Rule.EffectiveComparator)} {Fmt(fired.Rule.EffectiveThreshold)}";
        if (head.Length + tail.Length <= PagerDutySummaryLimit) return head + tail;
        int keep = Math.Max(0, PagerDutySummaryLimit - tail.Length - 1);
        if (keep > 0 && char.IsHighSurrogate(head[keep - 1])) keep--;
        return string.Concat(head.AsSpan(0, keep), "…", tail);
    }

    private static Dictionary<string, object> PagerDutyBody(
        PagerDutyChannel ch, AlertFiredEvent fired, string dedupKey, double value, string? group)
    {
        bool resolved = fired.State == AlertState.Ok;
        var body = new Dictionary<string, object>
        {
            ["routing_key"]  = ch.RoutingKey,
            ["event_action"] = resolved ? "resolve" : "trigger",
            ["dedup_key"]    = dedupKey,
        };
        if (!resolved)
            body["payload"] = new
            {
                summary  = PagerDutySummary(fired, group, value),
                source   = "ameto",
                severity = fired.Rule.Severity switch
                {
                    AlertSeverity.Critical => "critical",
                    AlertSeverity.Warning  => "warning",
                    _                      => "info",
                },
            };
        return body;
    }

    // ── Shared helpers ──────────────────────────────────────────────────────────

    /// <summary>POSTs a JSON payload; logs status without ever logging the (secret) URL.</summary>
    private async Task PostJsonAsync(string url, object payload, string name)
    {
        var content = new StringContent(JsonSerializer.Serialize(payload, _json), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(url, content);
        if (!resp.IsSuccessStatusCode)
            _logger.LogWarning("{Name} webhook returned {Status}", name, resp.StatusCode);
    }

    /// <summary>A group's key as an object — <c>{"@service": "payments-api"}</c> — by the rule's group-by names.</summary>
    private static Dictionary<string, string?> KeyObject(string[]? names, IReadOnlyList<string?> parts)
    {
        var key = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (int i = 0; i < parts.Count; i++)
            key[names is not null && i < names.Length ? names[i] : "key" + i] = parts[i];
        return key;
    }

    private static string ColorHex(AlertFiredEvent f) =>
        f.State == AlertState.Ok ? "#22c55e"
        : f.Rule.Severity switch { AlertSeverity.Critical => "#ef4444", AlertSeverity.Warning => "#f59e0b", _ => "#3b82f6" };

    private static int ColorInt(AlertFiredEvent f) => Convert.ToInt32(ColorHex(f).TrimStart('#'), 16);

    // ── Webhook ───────────────────────────────────────────────────────────────

    private async Task SendWebhookAsync(WebhookChannel ch, AlertFiredEvent fired)
    {
        try
        {
            // Fields added for rules split by groups come after the ones receivers already read:
            // `value` stays the one value that crossed — for a split rule, the worst group's.
            var payload = new
            {
                alert     = fired.Rule.Name,
                state     = fired.IsTest ? "test" : fired.State == AlertState.Ok ? "resolved" : "firing",
                severity  = fired.Rule.Severity.ToString().ToLowerInvariant(),
                source    = fired.Rule.Source.ToString().ToLowerInvariant(),
                value     = fired.Value,
                threshold = fired.Rule.EffectiveThreshold,
                window    = (int)fired.Rule.Window.TotalSeconds,
                at        = fired.At.ToString("O"),
                message   = RenderMessage(fired),
                rule      = new
                {
                    id = fired.Rule.Id,
                    measure = fired.Rule.IsLogAggregation || fired.Rule.IsTraceQuery || fired.Rule.Source == AlertSource.Metric ? Measure(fired.Rule) : null,
                    groupBy = fired.Rule.GroupBy,
                },
                groups    = fired.Groups.Select(g => new
                {
                    id    = g.Id,
                    key   = KeyObject(fired.Rule.GroupBy, g.Key),
                    label = g.Label,
                    value = g.Value,
                    note  = g.Note,
                }).ToArray(),
                otherFiring     = fired.OtherFiring,
                groupsOverLimit = fired.GroupsOverLimit,
                note            = fired.Note,
                readNote        = fired.ReadNote,
            };
            var content = new StringContent(JsonSerializer.Serialize(payload, _json), Encoding.UTF8, "application/json");

            using var req = new HttpRequestMessage(HttpMethod.Post, ch.Url) { Content = content };
            if (ch.Headers is not null)
                foreach (var (k, v) in ch.Headers) req.Headers.TryAddWithoutValidation(k, v);

            using var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
                _logger.LogWarning("Webhook {Url} returned {Status}", ch.Url, resp.StatusCode);
        }
        catch (Exception ex) { _logger.LogError(ex, "Webhook dispatch to {Url} failed", ch.Url); }
    }

    // ── SMTP ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// How long one email may take to hand to its mail server, connection included; past it, it is
    /// given up and said. A mail server that does not answer would otherwise hold every notification
    /// after it — the check's next ones on this channel, and the rule's next checks behind them.
    /// Internal and settable for tests.
    /// </summary>
    internal TimeSpan SmtpTimeout { get; set; } = TimeSpan.FromSeconds(30);

    private async Task SendSmtpAsync(SmtpChannel ch, AlertFiredEvent fired)
    {
        using var limit = new CancellationTokenSource(SmtpTimeout);
        try
        {
            bool resolved = fired.State == AlertState.Ok;
            var subject = $"[Ameto {(fired.IsTest ? "TEST" : resolved ? "RESOLVED" : "ALERT")}] {fired.Rule.Name}";
            using var client = new SmtpClient(ch.Host, ch.Port)
            {
                EnableSsl = ch.UseSsl, DeliveryMethod = SmtpDeliveryMethod.Network, UseDefaultCredentials = false,
            };
            if (!string.IsNullOrEmpty(ch.Username))
                client.Credentials = new System.Net.NetworkCredential(ch.Username, ch.Password);

            using var msg = new MailMessage(ch.From, ch.To, subject, RenderMessage(fired)) { IsBodyHtml = false };
            await client.SendMailAsync(msg, limit.Token);
        }
        catch (Exception) when (limit.IsCancellationRequested)
        {
            _logger.LogError("SMTP dispatch to {To} for rule {Rule} was given up: the mail server did not take the email within {Limit} s",
                ch.To, fired.Rule.Name, SmtpTimeout.TotalSeconds);
        }
        catch (Exception ex) { _logger.LogError(ex, "SMTP dispatch to {To} for rule {Rule} failed", ch.To, fired.Rule.Name); }
    }
}
