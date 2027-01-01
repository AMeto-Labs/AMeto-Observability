using System.Globalization;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Ameto.Alerts;

/// <summary>
/// Dispatches an alert state-transition (firing or resolved) to every channel on the rule.
/// Receivers run concurrently; a channel failure is logged and does not affect the others. What one
/// check sends reaches each receiver in the order the check decided it.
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

    /// <summary>
    /// The clock of PagerDuty's limits and waits and of an email's limit — not of a request's own
    /// 15 s, which is the client's. Internal and settable for tests.
    /// </summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>The address people open Ameto at (<see cref="Ameto.Core.PublicAddress"/>). Null: no notification has a link.</summary>
    public string? PublicUrl { get; init; }

    /// <summary>One notification — a test's — to every channel of its rule that takes it (<see cref="DispatchAsync(IReadOnlyList{AlertFiredEvent})"/>).</summary>
    public Task DispatchAsync(AlertFiredEvent fired) => DispatchAsync([fired]);

    /// <summary>
    /// What one check of one rule sends, in the order it decided it — a resolve before a trigger,
    /// then a re-send, then an escalation — sent to each receiver one after another, in that order.
    /// A receiver that keeps an incident by an id (PagerDuty's dedup key, a webhook's
    /// <c>groups[].id</c>) must not get a group's trigger before the resolve that came first, or it
    /// closes what fires; and a chat must not end on "resolved" for a group that fires. The
    /// receivers run side by side: one that does not answer holds back only its own
    /// (<see cref="PartsOf"/>).
    /// </summary>
    /// <param name="events">One rule's: the channels are the first event's rule's.</param>
    public async Task DispatchAsync(IReadOnlyList<AlertFiredEvent> events)
    {
        if (events.Count == 0) return;
        LogEvents(events);
        await Task.WhenAll(PartsOf(events).Select(SendPartAsync));
    }

    /// <summary>
    /// One receiver's part of what a check sends: the sends its channels take, in the order the
    /// check decided them. A channel is known by its receiver (<see cref="ReceiverOf"/>), so two
    /// channels of a rule that send to one receiver — the same PagerDuty routing key, one of them for
    /// escalations — make one part, and that receiver gets each notification after the ones decided
    /// before it, whichever of the two sends it.
    /// </summary>
    internal sealed class ReceiverPart
    {
        /// <summary>Where it sends (<see cref="ReceiverOf"/>). Never said: a chat's hook and a routing key are secrets.</summary>
        public required string       Receiver { get; init; }
        /// <summary>The rule's first channel of this receiver — the one the log names, by its type and <see cref="Position"/>.</summary>
        public required AlertChannel First    { get; init; }
        /// <summary>Where <see cref="First"/> stands among the rule's channels, from 1.</summary>
        public required int          Position { get; init; }
        public List<(AlertChannel Channel, AlertFiredEvent Event)> Sends { get; } = [];
    }

    /// <summary>
    /// Who a channel sends to — its type and its destination: a webhook's URL, a mail server's host
    /// and port and the address, a Telegram bot and chat, a Slack, Discord or Teams hook, a PagerDuty
    /// routing key, the methods and URLs of an HTTP flow's steps. What else a channel says — its tier,
    /// its least severity, a webhook's headers, a flow's bodies — does not change who gets its sends:
    /// an edit of the rule that keeps a channel's receiver keeps the order of what the receiver is sent
    /// (<see cref="AlertEvaluator"/>'s chain of a rule's checks, one per receiver).
    /// </summary>
    internal static string ReceiverOf(AlertChannel channel) => channel switch
    {
        WebhookChannel   wh => "webhook\n" + wh.Url,
        SmtpChannel      sm => "smtp\n" + sm.Host + "\n" + sm.Port.ToString(CultureInfo.InvariantCulture) + "\n" + sm.To,
        TelegramChannel  tg => "telegram\n" + tg.BotToken + "\n" + tg.ChatId,
        SlackChannel     sl => "slack\n" + sl.WebhookUrl,
        DiscordChannel   dc => "discord\n" + dc.WebhookUrl,
        TeamsChannel     tm => "teams\n" + tm.WebhookUrl,
        PagerDutyChannel pd => "pagerduty\n" + pd.RoutingKey,
        HttpFlowChannel  hf => "httpflow" + string.Concat(hf.Steps.Select(static s => "\n" + s.Method + " " + s.Url)),
        _                   => channel.Type,
    };

    /// <summary>
    /// A receiver as the state of an incident keeps it (<see cref="AlertGroupNotice.Missed"/>): the hash
    /// of where it sends (<see cref="ReceiverOf"/>), which holds secrets.
    /// </summary>
    internal static string ReceiverIdOf(AlertChannel channel) => AlertGroup.IdOf(ReceiverOf(channel));

    /// <summary>
    /// The receivers of a rule that get its trigger and its re-sends — with <paramref name="escalation"/>,
    /// its escalation — and those that do not, by <see cref="ReceiverIdOf"/>. A receiver two channels send
    /// to gets what either of them takes.
    /// </summary>
    internal static (IReadOnlySet<string> Handed, IReadOnlySet<string> Missed) ReceiversOf(AlertRule rule, bool escalation)
    {
        var handed = new HashSet<string>(StringComparer.Ordinal);
        var missed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in rule.Channels) (TakesFiring(c, rule.Severity, escalation) ? handed : missed).Add(ReceiverIdOf(c));
        missed.ExceptWith(handed);
        return (handed, missed);
    }

    /// <summary>
    /// The parts of a check's sends, one per receiver, in the order the rule's channels name their
    /// receivers; a receiver no send of the check goes to has none. Each part holds, event by event in
    /// the order given, the receiver's channels that take the event (<see cref="Takes"/>), with what of
    /// it the receiver is to get (<see cref="AlertFiredEvent.For"/>).
    ///
    /// <para>A resolve whose severity none of a receiver's channels takes — the rule's lowered since the
    /// trigger, or the channel's least severity raised — still goes to the receiver if it was handed
    /// something of the incident (<see cref="AlertFiredEvent.ForReached"/>), by each of its channels, as a
    /// resolve does: nothing after it would close what the receiver opened.</para>
    /// </summary>
    internal static List<ReceiverPart> PartsOf(IReadOnlyList<AlertFiredEvent> events)
    {
        var parts = new List<ReceiverPart>();
        if (events.Count == 0) return parts;
        var channels = events[0].Rule.Channels;
        var ids      = new string[channels.Count];
        var of       = new ReceiverPart[channels.Count];
        var byKey    = new Dictionary<string, ReceiverPart>(StringComparer.Ordinal);
        var resolves = new HashSet<ReceiverPart>();   // those a resolve goes to at the rule's severity now
        for (int i = 0; i < channels.Count; i++)
        {
            string receiver = ReceiverOf(channels[i]);
            if (!byKey.TryGetValue(receiver, out var part))
            {
                byKey[receiver] = part = new ReceiverPart { Receiver = receiver, First = channels[i], Position = i + 1 };
                parts.Add(part);
            }
            of[i]  = part;
            ids[i] = AlertGroup.IdOf(receiver);
            if (SeverityAllows(channels[i], events[0].Rule.Severity)) resolves.Add(part);
        }
        foreach (var e in events)
            for (int i = 0; i < channels.Count; i++)
            {
                var its = Takes(channels[i], e) ? e.For(ids[i])
                        : e.State == AlertState.Ok && !resolves.Contains(of[i]) ? e.ForReached(ids[i])
                        : null;
                if (its is not null) of[i].Sends.Add((channels[i], its));
            }
        parts.RemoveAll(static p => p.Sends.Count == 0);
        return parts;
    }

    /// <summary>
    /// One receiver's part of a check: each send waits for the one before it. A send logs its own
    /// failure; one that throws all the same is said here, and the sends after it still go. PagerDuty
    /// found down by one of the part's events is tried once by each event after it (<see cref="PagerDutyPart"/>).
    /// </summary>
    internal async Task SendPartAsync(ReceiverPart part)
    {
        var pagerDuty = new PagerDutyPart();
        foreach (var (channel, e) in part.Sends)
        {
            try { await DispatchOneAsync(channel, e, pagerDuty); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Alert dispatch to a {Channel} channel failed for rule {Rule}; the notifications after it still go",
                    channel.GetType().Name, e.Rule.Name);
            }
        }
    }

    /// <summary>Says each of a check's notifications in the log, once, when the check hands them over.</summary>
    internal void LogEvents(IReadOnlyList<AlertFiredEvent> events)
    {
        foreach (var e in events) LogEvent(e);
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
    /// the initial firing → non-escalation channels; a resolve → all matching channels — and the
    /// receivers that have the incident open, whatever the gate, <see cref="PartsOf"/>).
    /// </summary>
    private static bool Takes(AlertChannel c, AlertFiredEvent f) =>
        f.IsTest || (f.State == AlertState.Ok ? SeverityAllows(c, f.Rule.Severity) : TakesFiring(c, f.Rule.Severity, f.IsEscalation));

    /// <summary>Whether a channel takes a rule's trigger or re-send — or, with <paramref name="escalation"/>, its escalation.</summary>
    private static bool TakesFiring(AlertChannel c, AlertSeverity ruleSeverity, bool escalation) =>
        SeverityAllows(c, ruleSeverity) && c.EscalationOnly == escalation;

    private static bool SeverityAllows(AlertChannel c, AlertSeverity ruleSeverity) =>
        c.MinSeverity is null || ruleSeverity >= c.MinSeverity.Value;

    private Task DispatchOneAsync(AlertChannel channel, AlertFiredEvent fired, PagerDutyPart pagerDuty)
    {
        // A secret that cannot be read is in the channel as it is stored: nobody is sent it, and the
        // channel is not tried without it.
        if (channel.FindUnreadableSecrets() is { Count: > 0 } unreadable)
        {
            _logger.LogError(
                "Nothing was sent to a {Channel} channel of rule {Rule}, whose secret cannot be read: {Secrets}. It was encrypted with "
              + "another master key, or it is damaged. Start the server with the old key, or enter it again in the rule",
                channel.Type, fired.Rule.Name, string.Join(", ", unreadable));
            return Task.CompletedTask;
        }
        return channel switch
        {
            WebhookChannel   wh => SendWebhookAsync(wh, fired),
            SmtpChannel      sm => SendSmtpAsync(sm, fired),
            TelegramChannel  tg => SendTelegramAsync(tg, fired),
            SlackChannel     sl => SendSlackAsync(sl, fired),
            DiscordChannel   dc => SendDiscordAsync(dc, fired),
            TeamsChannel     tm => SendTeamsAsync(tm, fired),
            PagerDutyChannel pd => SendPagerDutyAsync(pd, fired, pagerDuty),
            HttpFlowChannel  hf => SendHttpFlowAsync(hf, fired),
            _                   => Task.CompletedTask,
        };
    }

    // ── HTTP flow (multi-step, Postman-style) ───────────────────────────────────

    private async Task SendHttpFlowAsync(HttpFlowChannel ch, AlertFiredEvent fired)
    {
        try { await HttpFlowExecutor.RunAsync(ch, BuildFlowVars(fired), _http, _logger, CancellationToken.None); }
        catch (Exception ex) { _logger.LogError(ex, "HTTP flow dispatch failed for rule {Rule}", fired.Rule.Name); }
    }

    private Dictionary<string, string> BuildFlowVars(AlertFiredEvent fired)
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
            ["alert.link"]      = LinkOf(fired) ?? "",
            ["alert.groups"]    = GroupLines(fired),
            ["alert.group"]     = fired.Groups.Count > 0 ? fired.Groups[0].Label : "",
            ["alert.count"]     = fired.Groups.Count.ToString(CultureInfo.InvariantCulture),
        };
    }

    // ── Message rendering ───────────────────────────────────────────────────────

    /// <summary>The most groups a message lists by name; the rest are counted.</summary>
    private const int ListedGroups = 5;

    /// <summary>
    /// The longest a text may be with a link in it. Telegram and Discord take one of 4 096 characters, and refuse a longer one
    /// whole: a notification is not to be lost for its link.
    /// </summary>
    internal const int LongestWithLink = 4000;

    /// <summary>
    /// Where what a notification says is to be seen: for a rule that counts traces, the Traces page with its search, over the
    /// window that was counted. Null for any other rule.
    /// </summary>
    private string? LinkOf(AlertFiredEvent fired) =>
        PublicUrl is not null && fired.Rule is { IsTraceCount: true, TraceSearch: { } search }
            ? search.LinkOn(PublicUrl, fired.At - fired.Rule.Window, fired.At)
            : null;

    /// <summary>
    /// Renders the notification text — custom template or a sensible default.
    ///
    /// <para><b>A group's label is data from the logs</b> — a request path, a user agent — set by
    /// whoever sends the requests. A chat channel reads its text as markup: in Slack <c>&lt;!channel&gt;</c>
    /// pings a channel and <c>&lt;https://…|text&gt;</c> is a link, in Discord and Teams <c>[text](url)</c>
    /// is one. So the labels and notes of groups pass through <paramref name="escape"/>, the channel's
    /// own escaping; plain-text channels (Telegram without a parse mode, e-mail) take them as they are.</para>
    /// </summary>
    /// <param name="linked">The channel's way to write a link, given its address; by itself in a plain text.</param>
    private string RenderMessage(AlertFiredEvent fired, Func<string, string>? escape = null, Func<string, string>? linked = null)
    {
        var r = fired.Rule;
        escape ??= static s => s;
        string? link = LinkOf(fired) is { } address ? linked?.Invoke(address) ?? address : null;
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
            // So is the link's a placeholder of a rule that counts traces.
            if (r.IsTraceCount)
            {
                string linkedText = text.Replace("{{link}}", link ?? "");
                text = linkedText.Length <= LongestWithLink ? linkedText : text.Replace("{{link}}", "");
            }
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
            AppendWhat(sb, r, escape);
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
        AppendWhat(sb, r, escape);
        if (r.Source == AlertSource.Metric && r.GroupBy is { Length: > 0 } mg) sb.AppendLine($"worst of: {string.Join(", ", mg)}");
        if (r.Source == AlertSource.Trace && !r.IsTraceQuery && !r.IsTraceCount && !string.IsNullOrEmpty(r.Service)) sb.AppendLine($"service: {r.Service} · {r.TraceMetric}");
        sb.AppendLine($"at {fired.At:yyyy-MM-dd HH:mm:ss} UTC");
        if (link is not null && sb.Length + link.Length <= LongestWithLink) sb.AppendLine(linked is null ? $"{LinkWords}: {link}" : link);
        return sb.ToString();
    }

    /// <summary>
    /// What the rule reads, as its author wrote it: a log or TraceQL rule's filter; the search of one that counts traces, in
    /// the words of the list of rules; a metric rule's metric, aggregation and label filter. The rule's own text, not data from
    /// the window — so not escaped, as a log rule's filter never was. A search is: its service is picked from those that sent
    /// traces, and a name of a service or an operation is no markup, with two asterisks in it or not.
    /// </summary>
    private static void AppendWhat(StringBuilder sb, AlertRule r, Func<string, string> escape)
    {
        if (r.Source == AlertSource.Metric)
        {
            if (!string.IsNullOrEmpty(r.Metric)) sb.AppendLine($"metric: {r.Metric}");
            if (r.Labels is { Count: > 0 } labels)
                sb.AppendLine($"labels: {string.Join(", ", labels.OrderBy(l => l.Key, StringComparer.Ordinal).Select(l => $"{l.Key}={l.Value}"))}");
            return;
        }
        if (r.IsTraceCount)
        {
            string words = r.TraceSearch!.Words;
            sb.AppendLine(words.Length == 0 ? "traces" : $"traces: {escape(words)}");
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

    /// <summary>What a link is called, as the rule's own to the same page is in its editor.</summary>
    private const string LinkWords = "Open in Traces";

    /// <summary>A link in Slack's mrkdwn: nothing in it may be one of the three characters that are written as entities there.</summary>
    private static string SlackLink(string address) => $"<{EscapeSlack(address)}|{LinkWords}>";

    /// <summary>A link in markdown, as Discord and Teams read it. The address has no bracket in it: all of the search is percent-encoded.</summary>
    private static string MarkdownLink(string address) => $"[{LinkWords}]({address})";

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
    /// What a rule computes: a log rule's as the Logs page would write it — <c>count</c>, <c>avg(Elapsed)</c>; a trace rule's
    /// over its spans — <c>count</c>, <c>error rate %</c>, <c>p95(duration)</c>, in ms — or <c>traces</c> when it counts these;
    /// a metric rule's as its aggregation of the metric — <c>rate(http_requests_total)</c>.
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
        if (r.IsTraceCount) return "traces";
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
                text     = RenderMessage(fired, EscapeSlack, SlackLink),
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
                    description = RenderMessage(fired, EscapeDiscord, MarkdownLink),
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
                ["text"]       = RenderMessage(fired, EscapeTeams, MarkdownLink).Replace("\n", "  \n"), // Teams needs 2 spaces for a line break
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
    /// waits for all of them (<see cref="SendPartAsync"/>): a group's resolve is answered before
    /// its trigger.
    /// </summary>
    private async Task SendPagerDutyAsync(PagerDutyChannel ch, AlertFiredEvent fired, PagerDutyPart part)
    {
        if (fired.Groups.Count > 0)
        {
            await Parallel.ForEachAsync(fired.Groups, new ParallelOptions { MaxDegreeOfParallelism = PagerDutyGroupsAtOnce },
                async (g, _) => await PostPagerDutyAsync(ch, fired, part, "ameto-" + fired.Rule.Id + "-" + g.Id, g.Value, g.Label, g.Id));
            return;
        }
        // dedup_key ties trigger↔resolve to the same incident.
        await PostPagerDutyAsync(ch, fired, part, "ameto-" + fired.Rule.Id, fired.Value, null, null);
    }

    /// <summary>The Events API v2 endpoint every PagerDuty event goes to.</summary>
    private const string PagerDutyEventsUrl = "https://events.pagerduty.com/v2/enqueue";

    /// <summary>
    /// How long one PagerDuty event may take, its retries included, from its first try: no wait is
    /// begun that would end past it, and a try it finds on the wire is cut. Internal and settable for tests.
    /// </summary>
    internal TimeSpan PagerDutyBudget { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long one try of a PagerDuty event waits for an answer: past it the try has had none, and
    /// the event is sent again while its <see cref="PagerDutyBudget"/> lasts — so a request lost on
    /// the way is not the event's last. Under the request's own 15 s. Internal and settable for tests.
    /// </summary>
    internal TimeSpan PagerDutyAttemptLimit { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The wait before a PagerDuty event's first retry, doubled before each one after. Internal and settable for tests.</summary>
    internal TimeSpan PagerDutyRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// What one receiver's part of a check (<see cref="SendPartAsync"/>) found of PagerDuty: once one of
    /// its events was not taken within its <see cref="PagerDutyBudget"/> — a 429, a 5xx, no answer, a
    /// failed request at every try — PagerDuty is down for the part, and no event of it is sent again
    /// after a try that failed: each one not sent yet is tried once. So a part of a check ends within
    /// one event's budget and then one <see cref="PagerDutyAttemptLimit"/> for each
    /// <see cref="PagerDutyGroupsAtOnce"/> of its other events — 15 s and 2 min for a hundred groups
    /// PagerDuty does not answer — not a budget per four groups.
    /// </summary>
    private sealed class PagerDutyPart
    {
        public volatile bool Down;
    }

    /// <summary>
    /// One PagerDuty event. PagerDuty takes it with a 2xx (202); an event it did not take is a failure
    /// like a request that threw. One it may take later — 429, too many events; a 5xx; no answer
    /// within a try's <see cref="PagerDutyAttemptLimit"/>; a request that failed — is sent again while
    /// its <see cref="PagerDutyBudget"/> lasts, a wait that doubles between tries, and not when the
    /// part it is of found PagerDuty down (<see cref="PagerDutyPart"/>); one it refused — any other
    /// 4xx: the body or the routing key — is not, as a retry gets the same answer. An event that does
    /// not go is logged with the rule, the group's id — never its label, data from the source —
    /// PagerDuty's last answer, and what the last try came to when it was not that answer:
    /// "500 (InternalServerError), then no answer within 5 s" — the time that try had.
    /// </summary>
    private async Task PostPagerDutyAsync(
        PagerDutyChannel ch, AlertFiredEvent fired, PagerDutyPart part, string dedupKey, double value, string? group, string? groupId)
    {
        string body = JsonSerializer.Serialize(PagerDutyBody(ch, fired, dedupKey, value, group, LinkOf(fired)), _json);
        var time  = Time;
        long began = time.GetTimestamp();
        using var budget = new CancellationTokenSource(PagerDutyBudget, time);
        var wait = PagerDutyRetryDelay;
        int attempts = 0;
        string? said = null;   // PagerDuty's last answer
        string answer;         // what the last try came to
        Exception? error = null;
        bool down = false;     // not sent again: the part found PagerDuty down by another event
        while (true)
        {
            attempts++;
            long tried = time.GetTimestamp();
            using (var limit = new CancellationTokenSource(PagerDutyAttemptLimit, time))
            using (var either = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, limit.Token))
            {
                try
                {
                    using var content = new StringContent(body, Encoding.UTF8, "application/json");
                    using var resp = await _http.PostAsync(PagerDutyEventsUrl, content, either.Token);
                    if (resp.IsSuccessStatusCode) return;
                    int status = (int)resp.StatusCode;
                    said = answer = $"{status} ({resp.StatusCode})";
                    error  = null;
                    if (status != 429 && status < 500) break;   // refused: sent again, it is refused again
                }
                catch (OperationCanceledException ex) when (either.IsCancellationRequested || ex.InnerException is TimeoutException)
                {
                    // The try's limit, the event's budget — or the request's own 15 s, should a try be given more.
                    answer = $"no answer within {time.GetElapsedTime(tried).TotalSeconds:0.#} s";
                    error  = null;
                }
                catch (Exception ex)
                {
                    answer = "the request failed";
                    error  = ex;
                }
            }
            // The next try comes after the wait, within the budget: a wait that would end past it is not
            // begun. The event's own budget is asked first, so an event whose time is up says its own
            // answer, whichever of the part's events found PagerDuty down first.
            if (wait >= PagerDutyBudget - time.GetElapsedTime(began)) { part.Down = true; break; }
            if (part.Down) { down = true; break; }   // another of the part's events found PagerDuty down
            try { await Task.Delay(wait, time, budget.Token); }
            catch (OperationCanceledException) { part.Down = true; break; }
            wait *= 2;
        }

        string told = said is null || said == answer ? answer : said + ", then " + answer;
        if (down) told += $"; not sent again: another of the check's events was not taken within its {PagerDutyBudget.TotalSeconds:0.#} s";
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
        PagerDutyChannel ch, AlertFiredEvent fired, string dedupKey, double value, string? group, string? link)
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
        if (!resolved && link is not null) body["links"] = new[] { new { href = link, text = LinkWords } };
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
                    measure = fired.Rule.IsLogAggregation || fired.Rule.IsTraceQuery || fired.Rule.IsTraceCount || fired.Rule.Source == AlertSource.Metric ? Measure(fired.Rule) : null,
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
                link            = LinkOf(fired),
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
    /// after it — the check's next ones to this receiver, and the rule's next checks' behind them.
    /// Internal and settable for tests.
    /// </summary>
    internal TimeSpan SmtpTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Test seam: hands an email to its mail server — <see cref="SmtpClient.SendMailAsync(MailMessage, CancellationToken)"/>.</summary>
    internal Func<SmtpClient, MailMessage, CancellationToken, Task> SendMail { get; set; } =
        static (client, msg, ct) => client.SendMailAsync(msg, ct);

    private async Task SendSmtpAsync(SmtpChannel ch, AlertFiredEvent fired)
    {
        using var limit = new CancellationTokenSource(SmtpTimeout, Time);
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
            // Held to the limit by this wait, not by the token alone: SmtpClient does not end on it a
            // connection still being made — one to an address that takes it nowhere held the email
            // until the system gave the connection up, 21 s later on Windows (.NET 10), about two
            // minutes on Linux. The client's disposal on the way out aborts it.
            var sending = SendMail(client, msg, limit.Token);
            try { await sending.WaitAsync(limit.Token); }
            catch (OperationCanceledException) when (!sending.IsCompleted)
            {
                _ = sending.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
        }
        catch (Exception) when (limit.IsCancellationRequested)
        {
            _logger.LogError("SMTP dispatch to {To} for rule {Rule} was given up: the mail server did not take the email within {Limit} s",
                ch.To, fired.Rule.Name, SmtpTimeout.TotalSeconds);
        }
        catch (Exception ex) { _logger.LogError(ex, "SMTP dispatch to {To} for rule {Rule} failed", ch.To, fired.Rule.Name); }
    }
}
