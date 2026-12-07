using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Alerts;

namespace Ameto.Integration.Tests;

/// <summary>
/// What each channel is sent, read off the wire: a split rule's group lines, a group's label — data
/// from the logs — escaped for each chat's markup, the template's placeholders, the webhook's fields,
/// and PagerDuty's incident per group.
/// </summary>
public sealed class AlertDispatcherTests
{
    /// <summary>What a client could put into a property the rule is split by — a path, a user agent.</summary>
    private const string Hostile = "<!channel> [x](http://evil.invalid) @everyone";

    private static AlertRule SplitRule(string? template = null) => new()
    {
        Id = "split", Name = "Errors by path", Source = AlertSource.Log, Filter = "@l = 'Error'",
        GroupBy = ["RequestPath"], PerGroup = true, Threshold = 3, Window = TimeSpan.FromMinutes(5), Template = template,
        Channels =
        [
            new SlackChannel     { WebhookUrl = "https://slack.invalid/hook" },
            new DiscordChannel   { WebhookUrl = "https://discord.invalid/hook" },
            new TeamsChannel     { WebhookUrl = "https://teams.invalid/hook" },
            new PagerDutyChannel { RoutingKey = "rk" },
            new WebhookChannel   { Url = "https://hooks.invalid/x" },
        ],
    };

    private static AlertFiredEvent Fired(AlertRule rule, AlertState state = AlertState.Firing) => new()
    {
        Rule = rule, State = state, Value = 9, At = DateTimeOffset.UtcNow,
        Groups =
        [
            new AlertGroupNotice { Id = "g1", Key = [Hostile], Label = Hostile, Value = 9 },
            new AlertGroupNotice { Id = "g2", Key = ["/pay"], Label = "/pay", Value = 4, Note = "no data since 10:00 UTC" },
        ],
    };

    private static async Task<Dictionary<string, List<JsonElement>>> SendAsync(AlertFiredEvent fired)
    {
        var wire = new Recorder();
        await new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire).DispatchAsync(fired);
        return wire.Sent.GroupBy(s => s.Host).ToDictionary(g => g.Key, g => g.Select(s => s.Body).ToList());
    }

    [Fact]
    public async Task A_groups_label_is_escaped_for_each_chats_markup()
    {
        var sent = await SendAsync(Fired(SplitRule()));

        string slack = sent["slack.invalid"][0].GetProperty("attachments")[0].GetProperty("text").GetString()!;
        Assert.Contains("&lt;!channel&gt;", slack);
        Assert.DoesNotContain("<!channel>", slack);

        var discord = sent["discord.invalid"][0];
        string embed = discord.GetProperty("embeds")[0].GetProperty("description").GetString()!;
        Assert.Contains(@"\[x\]\(http://evil.invalid\)", embed);
        Assert.Contains("@​everyone", embed);
        Assert.Equal(0, discord.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength());

        string teams = sent["teams.invalid"][0].GetProperty("text").GetString()!;
        Assert.Contains("&lt;!channel&gt;", teams);
        Assert.Contains(@"\[x\]\(http://evil.invalid\)", teams);

        // The webhook's JSON carries the label as it is: JSON is no markup.
        var hook = sent["hooks.invalid"][0];
        Assert.Equal(Hostile, hook.GetProperty("groups")[0].GetProperty("label").GetString());
    }

    [Fact]
    public async Task A_split_rules_message_lists_its_groups_with_their_values_and_notes()
    {
        var sent = await SendAsync(Fired(SplitRule(), AlertState.Ok));
        string text = sent["hooks.invalid"][0].GetProperty("message").GetString()!;
        Assert.StartsWith("✅ RESOLVED — Errors by path", text);
        Assert.Contains("2 groups · count ≥ 3 in 300s", text);
        Assert.Contains("• /pay — 4 (no data since 10:00 UTC)", text);
        Assert.Contains("by: RequestPath", text);
    }

    [Fact]
    public async Task The_groups_placeholders_are_a_split_rules_and_stay_as_written_in_any_other()
    {
        var split = await SendAsync(Fired(SplitRule("{{count}} groups: {{group}}")));
        Assert.Equal($"2 groups: {Hostile}", split["hooks.invalid"][0].GetProperty("message").GetString());

        var plain = new AlertRule
        {
            Id = "plain", Name = "plain", Source = AlertSource.Log, Filter = "@l = 'Error'", Threshold = 3,
            Template = "{{name}}: {{value}} ({{count}} {{groups}})",
            Channels = [new WebhookChannel { Url = "https://hooks.invalid/x" }],
        };
        var sent = await SendAsync(new AlertFiredEvent { Rule = plain, State = AlertState.Firing, Value = 7, At = DateTimeOffset.UtcNow });
        Assert.Equal("plain: 7 ({{count}} {{groups}})", sent["hooks.invalid"][0].GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_webhook_gets_the_fields_of_a_split_rule_beside_the_ones_it_always_had()
    {
        var sent = await SendAsync(Fired(SplitRule()));
        var hook = sent["hooks.invalid"][0];
        Assert.Equal(("Errors by path", "firing", 9d), (hook.GetProperty("alert").GetString(), hook.GetProperty("state").GetString(), hook.GetProperty("value").GetDouble()));
        Assert.Equal("split", hook.GetProperty("rule").GetProperty("id").GetString());
        Assert.Equal("RequestPath", hook.GetProperty("rule").GetProperty("groupBy")[0].GetString());
        var g2 = hook.GetProperty("groups")[1];
        Assert.Equal(("g2", "/pay", "no data since 10:00 UTC"), (g2.GetProperty("id").GetString(), g2.GetProperty("label").GetString(), g2.GetProperty("note").GetString()));
        Assert.Equal("/pay", g2.GetProperty("key").GetProperty("RequestPath").GetString());
        Assert.Equal(JsonValueKind.Null, hook.GetProperty("note").ValueKind);
    }

    [Fact]
    public async Task PagerDuty_opens_and_closes_an_incident_per_group()
    {
        var fired = await SendAsync(Fired(SplitRule()));
        Assert.Equal(new[] { "ameto-split-g1", "ameto-split-g2" },
            fired["events.pagerduty.com"].Select(e => e.GetProperty("dedup_key").GetString()).Order());   // side by side: in any order
        Assert.All(fired["events.pagerduty.com"], e => Assert.Equal("trigger", e.GetProperty("event_action").GetString()));

        var resolved = await SendAsync(Fired(SplitRule(), AlertState.Ok));
        Assert.All(resolved["events.pagerduty.com"], e => Assert.Equal("resolve", e.GetProperty("event_action").GetString()));
    }

    [Fact]
    public async Task An_http_flow_gets_a_groups_label_and_the_message_as_text_of_its_json_body()
    {
        var rule = new AlertRule
        {
            Id = "split", Name = "Errors by path", Source = AlertSource.Log, Filter = "@l = 'Error'",
            GroupBy = ["RequestPath"], PerGroup = true, Threshold = 3, Window = TimeSpan.FromMinutes(5),
            Channels =
            [
                new HttpFlowChannel { Steps =
                [
                    new HttpFlowStep { Method = "POST", Url = "https://flow.invalid/x", BodyType = "json",
                        Body = "{\"group\":\"{{alert.group}}\",\"groups\":\"{{alert.groups}}\",\"text\":\"{{alert.message}}\"}" },
                ] },
            ],
        };
        var label = "\"}, \"injected\": {\"a\": \"" + Hostile;
        var fired = new AlertFiredEvent
        {
            Rule = rule, State = AlertState.Firing, Value = 9, At = DateTimeOffset.UtcNow,
            Groups = [ new AlertGroupNotice { Id = "g1", Key = [label], Label = label, Value = 9 } ],
        };

        var sent = await SendAsync(fired);

        // The body parses (the recorder reads it as JSON) and holds the template's three fields, the
        // label in each as it was — the multi-line message too, which no JSON string could hold before.
        var body = Assert.Single(sent["flow.invalid"]);
        Assert.Equal(["group", "groups", "text"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(label, body.GetProperty("group").GetString());
        Assert.Contains("• " + label + " — 9", body.GetProperty("groups").GetString());
        Assert.Contains("• " + label + " — 9\n", body.GetProperty("text").GetString()!.ReplaceLineEndings("\n"));
    }

    /// <summary>
    /// What one check sends reaches each channel in the order the check decided it: PagerDuty gets
    /// a group's trigger only once the resolve before it has been answered — held here by the
    /// handler until the test lets it go, not by a clock — while the webhook, a channel of its own,
    /// gets both meanwhile: no channel waits for another.
    /// </summary>
    [Fact]
    public async Task One_checks_notifications_reach_each_channel_in_order_and_no_channel_waits_for_another()
    {
        var rule = new AlertRule
        {
            Id = "split", Name = "Errors by path", Source = AlertSource.Log, Filter = "@l = 'Error'",
            GroupBy = ["RequestPath"], PerGroup = true, Threshold = 3, Window = TimeSpan.FromMinutes(5),
            Channels = [new PagerDutyChannel { RoutingKey = "rk" }, new WebhookChannel { Url = "https://hooks.invalid/x" }],
        };
        AlertGroupNotice Pay(string? note = null) => new() { Id = "g1", Key = ["/pay"], Label = "/pay", Value = 9, Note = note };
        var resolve = new AlertFiredEvent { Rule = rule, State = AlertState.Ok,     Value = 9, At = DateTimeOffset.UtcNow, Groups = [Pay("rule changed")] };
        var trigger = new AlertFiredEvent { Rule = rule, State = AlertState.Firing, Value = 9, At = DateTimeOffset.UtcNow, Groups = [Pay()] };

        var wire = new HeldResolve();
        var dispatch = new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire).DispatchAsync([resolve, trigger]);

        await wire.ResolveIn.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await wire.WebhookHasBoth.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { "resolve" }, wire.PagerDuty.ToArray());   // the trigger waits for the resolve's answer

        wire.Release.SetResult();
        await dispatch.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { "resolve", "trigger" }, wire.PagerDuty.ToArray());
        Assert.True(wire.TriggerCameAfterTheResolvesAnswer);
        Assert.Equal(new[] { "resolved", "firing" }, wire.Webhook.ToArray());
    }

    private static AlertRule PagerDutyRule() => new()
    {
        Id = "split", Name = "Errors by path", Source = AlertSource.Log, Filter = "@l = 'Error'",
        GroupBy = ["RequestPath"], PerGroup = true, Threshold = 3, Window = TimeSpan.FromMinutes(5),
        Channels = [new PagerDutyChannel { RoutingKey = "rk" }],
    };

    private static AlertGroupNotice Group(int i) => new() { Id = "g" + i, Key = ["/p" + i], Label = "/p" + i, Value = 9 };

    /// <summary>
    /// PagerDuty gets each group's event on its own: one that fails — the receiver out of reach for
    /// it, at every try until its time is up — keeps no other group of the notification from its
    /// own, before it or after it.
    /// </summary>
    [Fact]
    public async Task PagerDuty_gets_each_groups_event_on_its_own_and_one_that_fails_keeps_no_other_from_its_own()
    {
        var fired = new AlertFiredEvent
        {
            Rule = PagerDutyRule(), State = AlertState.Firing, Value = 9, At = DateTimeOffset.UtcNow,
            Groups = [.. Enumerable.Range(1, 6).Select(Group)],
        };
        var wire = new FailsFor("ameto-split-g2");

        var dispatcher = new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire)
        {
            PagerDutyBudget = TimeSpan.FromMilliseconds(500), PagerDutyRetryDelay = TimeSpan.FromMilliseconds(10),
        };
        await dispatcher.DispatchAsync([fired]).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(new[] { "ameto-split-g1", "ameto-split-g3", "ameto-split-g4", "ameto-split-g5", "ameto-split-g6" }, wire.Answered.Order());
        Assert.NotEmpty(wire.Failed);
        Assert.All(wire.Failed, key => Assert.Equal("ameto-split-g2", key));
    }

    /// <summary>
    /// PagerDuty gets a notification's groups four at a time — incidents apart, so none waits for
    /// another's answer, and the receiver is not flooded — and the next notification only once every
    /// group of this one has been answered: a group's trigger never overtakes its resolve.
    /// </summary>
    [Fact]
    public async Task PagerDuty_gets_a_notifications_groups_four_at_a_time_and_the_next_notification_after_all_of_them()
    {
        var rule = PagerDutyRule();
        var resolve = new AlertFiredEvent { Rule = rule, State = AlertState.Ok, Value = 9, At = DateTimeOffset.UtcNow, Groups = [.. Enumerable.Range(1, 8).Select(Group)] };
        var trigger = new AlertFiredEvent { Rule = rule, State = AlertState.Firing, Value = 9, At = DateTimeOffset.UtcNow, Groups = [Group(1)] };
        var wire = new FourAtOnce();

        await new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire).DispatchAsync([resolve, trigger]).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(4, AlertDispatcher.PagerDutyGroupsAtOnce);
        Assert.Equal(4, wire.MostAtOnce);
        var answered = wire.Answered.ToArray();
        Assert.Equal(9, answered.Length);
        Assert.All(answered[..8], e => Assert.Equal("resolve", e.Action));
        Assert.Equal(Enumerable.Range(1, 8).Select(i => "ameto-split-g" + i), answered[..8].Select(e => e.Key).Order());
        Assert.Equal(("trigger", "ameto-split-g1"), answered[8]);
    }

    /// <summary>
    /// PagerDuty's answer decides a retry: an event it may take later — 429, a 5xx — is sent again,
    /// and taken then, with nothing in the log; one it refused — any other 4xx — is not sent again,
    /// and the log says so: the rule, the group's id, PagerDuty's answer.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable,  true)]
    [InlineData(HttpStatusCode.TooManyRequests,     true)]
    [InlineData(HttpStatusCode.BadRequest,          false)]
    [InlineData(HttpStatusCode.NotFound,            false)]
    public async Task PagerDuty_gets_again_an_event_it_may_take_later_and_not_one_it_refused(HttpStatusCode first, bool again)
    {
        var log = new Lines();
        var wire = new PagerDutyAnswers(first, HttpStatusCode.Accepted);
        var dispatcher = new AlertDispatcher(log, wire) { PagerDutyRetryDelay = TimeSpan.FromMilliseconds(10) };
        var fired = new AlertFiredEvent { Rule = PagerDutyRule(), State = AlertState.Firing, Value = 9, At = DateTimeOffset.UtcNow, Groups = [Group(1)] };

        await dispatcher.DispatchAsync([fired]).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(again ? 2 : 1, wire.Asked);
        if (again) Assert.Empty(log.Said);
        else Assert.Equal($"PagerDuty did not take the event for rule Errors by path, group g1: {(int)first} ({first}), after 1 attempt(s)", Assert.Single(log.Said));
    }

    /// <summary>
    /// An event PagerDuty keeps answering 500 is sent again until its time is up, then given up, and
    /// the log says so: the rule, the group's id — not its label, data from the source — PagerDuty's
    /// answer, and how many times it was sent.
    /// </summary>
    [Fact]
    public async Task PagerDuty_gives_an_event_up_when_its_time_is_up_and_the_log_says_so()
    {
        var log = new Lines();
        var wire = new PagerDutyAnswers(HttpStatusCode.InternalServerError);
        var dispatcher = new AlertDispatcher(log, wire)
        {
            PagerDutyBudget = TimeSpan.FromMilliseconds(500), PagerDutyRetryDelay = TimeSpan.FromMilliseconds(10),
        };
        var fired = new AlertFiredEvent { Rule = PagerDutyRule(), State = AlertState.Firing, Value = 9, At = DateTimeOffset.UtcNow, Groups = [Group(1)] };

        await dispatcher.DispatchAsync([fired]).WaitAsync(TimeSpan.FromSeconds(30));

        string line = Assert.Single(log.Said);
        Assert.StartsWith("PagerDuty did not take the event for rule Errors by path, group g1: 500 (InternalServerError)", line);
        var attempts = System.Text.RegularExpressions.Regex.Match(line, @"after (\d+) attempt\(s\)$");
        Assert.True(attempts.Success && int.Parse(attempts.Groups[1].Value) >= 2, line);
        Assert.True(wire.Asked >= 2);
        Assert.DoesNotContain("/p1", line);
    }

    /// <summary>
    /// PagerDuty takes a summary of 1 024 characters at most, and refuses an event with a longer one:
    /// a group's label long enough to pass it is cut — with an ellipsis, not inside a surrogate pair —
    /// and the value and threshold after it are kept.
    /// </summary>
    [Fact]
    public async Task PagerDuty_gets_a_summary_cut_to_its_limit_with_the_value_kept()
    {
        // "Errors by path · " is 17 characters and ": 9 ≥ 3" 7, so the cut falls at the label's 999th:
        // the emoji's low half, which goes with its high half.
        string label = new string('x', 998) + "\uD83D\uDE00" + new string('y', 50);
        var wire = new Recorder();
        var fired = new AlertFiredEvent
        {
            Rule = PagerDutyRule(), State = AlertState.Firing, Value = 9, At = DateTimeOffset.UtcNow,
            Groups = [new AlertGroupNotice { Id = "g1", Key = [label], Label = label, Value = 9 }],
        };

        await new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire).DispatchAsync([fired]);

        string summary = Assert.Single(wire.Sent).Body.GetProperty("payload").GetProperty("summary").GetString()!;
        Assert.InRange(summary.Length, 1, AlertDispatcher.PagerDutySummaryLimit);
        Assert.StartsWith("Errors by path · xxx", summary);
        Assert.EndsWith("x…: 9 ≥ 3", summary);
        Assert.DoesNotContain(summary, char.IsSurrogate);
    }

    /// <summary>
    /// A mail server that takes the connection and never answers holds an email no longer than its
    /// limit: the email is given up, and the log says so.
    /// </summary>
    [Fact]
    public async Task An_email_to_a_mail_server_that_does_not_answer_is_given_up_at_its_limit()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var log = new Lines();
            var dispatcher = new AlertDispatcher(log) { SmtpTimeout = TimeSpan.FromMilliseconds(300) };
            var rule = new AlertRule
            {
                Id = "mail", Name = "mail", Source = AlertSource.Log, Filter = "@l = 'Error'", Threshold = 1,
                Channels = [new SmtpChannel { Host = "127.0.0.1", Port = port, UseSsl = false, From = "ameto@example.invalid", To = "ops@example.invalid" }],
            };

            await dispatcher.DispatchAsync(new AlertFiredEvent { Rule = rule, State = AlertState.Firing, Value = 1, At = DateTimeOffset.UtcNow })
                .WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal("SMTP dispatch to ops@example.invalid for rule mail was given up: the mail server did not take the email within 0.3 s",
                Assert.Single(log.Said));
        }
        finally { listener.Stop(); }
    }

    /// <summary>
    /// A channel that answers one of a check's notifications with an error still gets the ones after
    /// it, in their order: the second of three answered 500, the third is sent.
    /// </summary>
    [Fact]
    public async Task A_channel_that_answers_one_notification_with_an_error_still_gets_the_ones_after_it()
    {
        var rule = new AlertRule
        {
            Id = "split", Name = "Errors by path", Source = AlertSource.Log, Filter = "@l = 'Error'",
            GroupBy = ["RequestPath"], PerGroup = true, Threshold = 3, Window = TimeSpan.FromMinutes(5),
            Channels = [new WebhookChannel { Url = "https://hooks.invalid/x" }],
        };
        AlertFiredEvent Notice(AlertState state, int group) =>
            new() { Rule = rule, State = state, Value = 9, At = DateTimeOffset.UtcNow, Groups = [Group(group)] };
        var wire = new AnswersWith(second: HttpStatusCode.InternalServerError);

        await new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire)
            .DispatchAsync([Notice(AlertState.Ok, 1), Notice(AlertState.Firing, 2), Notice(AlertState.Firing, 3)]).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(new[] { ("resolved", "g1"), ("firing", "g2"), ("firing", "g3") }, wire.Got.ToArray());
    }

    /// <summary>
    /// Which channel takes a notification: a test, every channel; any other, a channel whose least
    /// severity the rule's meets, and of its tier — an escalation goes to the escalation channels, a
    /// first notification or a re-send to the others, a resolve to both.
    /// </summary>
    [Theory]
    //          escalation channel, its least severity,  the rule's,             state,             escalation, test,  taken
    [InlineData(false, null,                      AlertSeverity.Info,     AlertState.Firing, false, false, true)]
    [InlineData(false, null,                      AlertSeverity.Info,     AlertState.Firing, true,  false, false)]
    [InlineData(true,  null,                      AlertSeverity.Info,     AlertState.Firing, false, false, false)]
    [InlineData(true,  null,                      AlertSeverity.Info,     AlertState.Firing, true,  false, true)]
    [InlineData(true,  null,                      AlertSeverity.Info,     AlertState.Ok,     false, false, true)]
    [InlineData(false, null,                      AlertSeverity.Info,     AlertState.Ok,     false, false, true)]
    [InlineData(false, AlertSeverity.Warning,     AlertSeverity.Info,     AlertState.Firing, false, false, false)]
    [InlineData(false, AlertSeverity.Warning,     AlertSeverity.Warning,  AlertState.Firing, false, false, true)]
    [InlineData(false, AlertSeverity.Warning,     AlertSeverity.Critical, AlertState.Firing, false, false, true)]
    [InlineData(true,  AlertSeverity.Critical,    AlertSeverity.Warning,  AlertState.Firing, true,  false, false)]
    [InlineData(true,  AlertSeverity.Critical,    AlertSeverity.Warning,  AlertState.Ok,     false, false, false)]
    [InlineData(true,  AlertSeverity.Critical,    AlertSeverity.Info,     AlertState.Firing, false, true,  true)]
    public async Task A_channel_takes_a_notification_by_its_tier_and_its_least_severity(
        bool escalationOnly, AlertSeverity? least, AlertSeverity severity, AlertState state, bool escalation, bool test, bool taken)
    {
        var rule = new AlertRule
        {
            Id = "r", Name = "r", Source = AlertSource.Log, Filter = "@l = 'Error'", Threshold = 1, Severity = severity,
            Channels = [new WebhookChannel { Url = "https://hooks.invalid/x", EscalationOnly = escalationOnly, MinSeverity = least }],
        };
        var fired = new AlertFiredEvent { Rule = rule, State = state, Value = 1, At = DateTimeOffset.UtcNow, IsEscalation = escalation, IsTest = test };

        foreach (bool batch in new[] { false, true })   // one notification on its own, and a check's
        {
            var wire = new Recorder();
            var dispatcher = new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire);
            await (batch ? dispatcher.DispatchAsync([fired]) : dispatcher.DispatchAsync(fired));
            Assert.Equal(taken ? 1 : 0, wire.Sent.Count);
        }
    }

    /// <summary>Throws for PagerDuty's event of one dedup key, as an unreachable receiver does; holds the others a moment, then answers 200.</summary>
    private sealed class FailsFor(string failing) : HttpMessageHandler
    {
        public readonly ConcurrentQueue<string> Answered = new();
        public readonly ConcurrentQueue<string> Failed   = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string key = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("dedup_key").GetString()!;
            if (key == failing) { Failed.Enqueue(key); throw new HttpRequestException("unreachable"); }
            await Task.Delay(200, ct);   // the failure comes while the others are on the wire
            Answered.Enqueue(key);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>
    /// Answers PagerDuty's requests once four are on the wire at once, and keeps the most it saw at
    /// once. A dispatcher that sends fewer at a time gets no answer — each request ends at the
    /// dispatcher's own limit — and the test fails at its time limit: no clock of the handler's races
    /// a slow machine.
    /// </summary>
    private sealed class FourAtOnce : HttpMessageHandler
    {
        private int _onTheWire, _most;
        private readonly TaskCompletionSource _four = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int MostAtOnce => Volatile.Read(ref _most);
        public readonly ConcurrentQueue<(string Action, string Key)> Answered = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            int now = Interlocked.Increment(ref _onTheWire);
            for (int most = Volatile.Read(ref _most); now > most; most = Volatile.Read(ref _most))
                if (Interlocked.CompareExchange(ref _most, now, most) == most) break;
            if (now >= 4) _four.TrySetResult();
            await _four.Task.WaitAsync(ct);
            Answered.Enqueue((body.GetProperty("event_action").GetString()!, body.GetProperty("dedup_key").GetString()!));
            Interlocked.Decrement(ref _onTheWire);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>Answers a webhook's second request with <paramref name="second"/>, every other 200, and keeps each one's state and group, in order.</summary>
    private sealed class AnswersWith(HttpStatusCode second) : HttpMessageHandler
    {
        public readonly ConcurrentQueue<(string State, string Group)> Got = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            Got.Enqueue((body.GetProperty("state").GetString()!, body.GetProperty("groups")[0].GetProperty("id").GetString()!));
            return new HttpResponseMessage(Got.Count == 2 ? second : HttpStatusCode.OK);
        }
    }

    /// <summary>Holds PagerDuty's resolve until <see cref="Release"/>; answers everything else at once, 200.</summary>
    private sealed class HeldResolve : HttpMessageHandler
    {
        public readonly TaskCompletionSource ResolveIn      = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource WebhookHasBoth = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release        = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConcurrentQueue<string> PagerDuty   = new();
        public readonly ConcurrentQueue<string> Webhook     = new();
        public bool TriggerCameAfterTheResolvesAnswer { get; private set; }
        private volatile bool _resolveAnswered;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            if (request.RequestUri!.Host == "events.pagerduty.com")
            {
                string action = body.GetProperty("event_action").GetString()!;
                PagerDuty.Enqueue(action);
                if (action == "resolve")
                {
                    ResolveIn.SetResult();
                    await Release.Task;
                    _resolveAnswered = true;
                }
                else TriggerCameAfterTheResolvesAnswer = _resolveAnswered;
            }
            else
            {
                Webhook.Enqueue(body.GetProperty("state").GetString()!);
                if (Webhook.Count == 2) WebhookHasBoth.SetResult();
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>Answers PagerDuty's requests in the order given — the last answer to every request after them — and counts them.</summary>
    private sealed class PagerDutyAnswers(params HttpStatusCode[] answers) : HttpMessageHandler
    {
        private int _asked;
        public int Asked => Volatile.Read(ref _asked);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            int i = Interlocked.Increment(ref _asked) - 1;
            return Task.FromResult(new HttpResponseMessage(answers[Math.Min(i, answers.Length - 1)]));
        }
    }

    /// <summary>The dispatcher's errors, in order — not the notification lines it logs as warnings.</summary>
    private sealed class Lines : Microsoft.Extensions.Logging.ILogger<AlertDispatcher>
    {
        public readonly ConcurrentQueue<string> Said = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Error) Said.Enqueue(formatter(state, exception));
        }
    }

    /// <summary>Answers every request 200 and keeps its host and JSON body.</summary>
    private sealed class Recorder : HttpMessageHandler
    {
        public readonly ConcurrentQueue<(string Host, JsonElement Body)> Sent = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(ct);
            Sent.Enqueue((request.RequestUri!.Host, JsonDocument.Parse(body).RootElement.Clone()));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
