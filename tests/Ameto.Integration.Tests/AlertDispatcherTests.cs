using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Alerts;
using Ameto.Testing;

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

    /// <summary>A trigger of <paramref name="groups"/> groups of <see cref="PagerDutyRule"/>, g1 on.</summary>
    private static AlertFiredEvent PagerDutyEvent(int groups = 1) => new()
    {
        Rule = PagerDutyRule(), State = AlertState.Firing, Value = 9, At = DateTimeOffset.UtcNow,
        Groups = [.. Enumerable.Range(1, groups).Select(Group)],
    };

    /// <summary>What the log says of an event not sent again because another of its notification's found PagerDuty down.</summary>
    private const string NotSentAgain = "; not sent again: another of the check's events was not taken within its 15 s";

    /// <summary>
    /// PagerDuty gets each group's event on its own: one that fails — the receiver out of reach for
    /// it, at every try until its time is up — keeps no other group of the notification from its
    /// own, before it or after it. On the dispatcher's clock: its tries at 0, 1, 3 and 7 s, then given
    /// up, as the wait after them, 8 s, would end past its 15 s.
    /// </summary>
    [Fact]
    public async Task PagerDuty_gets_each_groups_event_on_its_own_and_one_that_fails_keeps_no_other_from_its_own()
    {
        var clock = new NotingClock();
        var log = new Lines();
        var wire = new PagerDutyTries((key, _, _) =>
            key == "ameto-split-g2" ? throw new HttpRequestException("unreachable") : PagerDutyTries.Status(HttpStatusCode.Accepted));
        var dispatch = new AlertDispatcher(log, wire) { Time = clock }.DispatchAsync([PagerDutyEvent(6)]);

        foreach (var at in new[] { 1, 3, 7 }) await clock.Advance(at);
        await dispatch.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(new[] { "ameto-split-g1", "ameto-split-g3", "ameto-split-g4", "ameto-split-g5", "ameto-split-g6" }, wire.Taken.Order());
        Assert.Equal(4, wire.Keys.Count(k => k == "ameto-split-g2"));
        Assert.Equal("PagerDuty did not take the event for rule Errors by path, group g2: the request failed, after 4 attempt(s)",
            Assert.Single(log.Said));
        Assert.Equal(TimeSpan.FromSeconds(7), clock.Now);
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
    /// PagerDuty's answer decides a retry: an event it may take later — 429, a 5xx — is sent again
    /// after a wait of 1 s on the dispatcher's clock, and taken then, with nothing in the log; one it
    /// refused — any other 4xx — is not sent again, and the log says so: the rule, the group's id,
    /// PagerDuty's answer.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable,  true)]
    [InlineData(HttpStatusCode.TooManyRequests,     true)]
    [InlineData(HttpStatusCode.BadRequest,          false)]
    [InlineData(HttpStatusCode.NotFound,            false)]
    public async Task PagerDuty_gets_again_an_event_it_may_take_later_and_not_one_it_refused(HttpStatusCode first, bool again)
    {
        var clock = new NotingClock();
        var log = new Lines();
        var wire = new PagerDutyTries((_, i, _) => PagerDutyTries.Status(i == 0 ? first : HttpStatusCode.Accepted));
        var dispatch = new AlertDispatcher(log, wire) { Time = clock }.DispatchAsync([PagerDutyEvent()]);

        if (again) await clock.Advance(1);
        await dispatch.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(again ? 2 : 1, wire.Asked);
        Assert.Equal(TimeSpan.FromSeconds(again ? 1 : 0), clock.Now);
        if (again) Assert.Empty(log.Said);
        else Assert.Equal($"PagerDuty did not take the event for rule Errors by path, group g1: {(int)first} ({first}), after 1 attempt(s)", Assert.Single(log.Said));
    }

    /// <summary>
    /// An event PagerDuty answers 503 at once is sent again after 1, 2 and 4 s, and given up at its
    /// fourth try, at 7 s: the wait after it, 8 s, would end past its 15 s, so it is not begun. The
    /// log says so: the rule, the group's id — not its label, data from the source — PagerDuty's
    /// answer, and how many times it was sent.
    /// </summary>
    [Fact]
    public async Task PagerDuty_gives_an_event_up_at_the_try_after_which_no_wait_fits_its_time()
    {
        var clock = new NotingClock();
        var log = new Lines();
        var wire = new PagerDutyTries((_, _, _) => PagerDutyTries.Status(HttpStatusCode.ServiceUnavailable));
        var dispatch = new AlertDispatcher(log, wire) { Time = clock }.DispatchAsync([PagerDutyEvent()]);

        foreach (var at in new[] { 1, 3, 7 }) await clock.Advance(at);
        await dispatch.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(4, wire.Asked);
        string line = Assert.Single(log.Said);
        Assert.Equal("PagerDuty did not take the event for rule Errors by path, group g1: 503 (ServiceUnavailable), after 4 attempt(s)", line);
        Assert.DoesNotContain("/p1", line);
        Assert.Equal(TimeSpan.FromSeconds(7), clock.Now);
    }

    /// <summary>
    /// An event PagerDuty does not answer is sent again at each try's limit, 5 s, while its 15 s last
    /// — a request lost on the way is not its last — and given up when they are up: tries at 0, 6 and
    /// 13 s, the last one cut at 15 s, and the log says the time that try had.
    /// </summary>
    [Fact]
    public async Task PagerDuty_sends_again_an_event_it_did_not_answer_and_gives_it_up_at_its_time()
    {
        var clock = new NotingClock();
        var log = new Lines();
        var wire = new PagerDutyTries((_, _, ct) => PagerDutyTries.Silence(ct));
        var dispatch = new AlertDispatcher(log, wire) { Time = clock }.DispatchAsync([PagerDutyEvent()]);

        await clock.Advance(5);            // the first try's limit
        await clock.Advance(6);            // the wait of 1 s
        await clock.Advance(11);           // the second try's limit
        await clock.Advance(13);           // the wait of 2 s
        await clock.Advance(18, to: 15);   // the third try on the wire, cut by the event's 15 s
        await dispatch.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(3, wire.Asked);
        Assert.Equal("PagerDuty did not take the event for rule Errors by path, group g1: no answer within 2 s, after 3 attempt(s)",
            Assert.Single(log.Said));
        Assert.Equal(TimeSpan.FromSeconds(15), clock.Now);
    }

    /// <summary>
    /// The log says PagerDuty's last answer, and what the last try came to when that was not its
    /// answer: a 500, then tries it did not answer, each cut at its limit — "500
    /// (InternalServerError), then no answer within 5 s", the time the last try had.
    /// </summary>
    [Fact]
    public async Task PagerDutys_last_answer_and_what_the_last_try_came_to_are_both_said()
    {
        var clock = new NotingClock();
        var log = new Lines();
        var wire = new PagerDutyTries((_, i, ct) => i == 0 ? PagerDutyTries.Status(HttpStatusCode.InternalServerError) : PagerDutyTries.Silence(ct));
        var dispatch = new AlertDispatcher(log, wire) { Time = clock }.DispatchAsync([PagerDutyEvent()]);

        await clock.Advance(1);    // the wait of 1 s
        await clock.Advance(6);    // the second try's limit
        await clock.Advance(8);    // the wait of 2 s
        await clock.Advance(13);   // the third try's limit: the wait after it, 4 s, would end past 15 s
        await dispatch.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(3, wire.Asked);
        Assert.Equal(
            "PagerDuty did not take the event for rule Errors by path, group g1: 500 (InternalServerError), then no answer within 5 s, after 3 attempt(s)",
            Assert.Single(log.Said));
        Assert.Equal(TimeSpan.FromSeconds(13), clock.Now);
    }

    /// <summary>A request that failed — the receiver out of reach for a moment — is sent again after its wait, and an event taken then is not said.</summary>
    [Fact]
    public async Task PagerDuty_gets_again_an_event_whose_request_failed()
    {
        var clock = new NotingClock();
        var log = new Lines();
        var wire = new PagerDutyTries((_, i, _) => i == 0 ? throw new HttpRequestException("unreachable") : PagerDutyTries.Status(HttpStatusCode.Accepted));
        var dispatch = new AlertDispatcher(log, wire) { Time = clock }.DispatchAsync([PagerDutyEvent()]);

        await clock.Advance(1);
        await dispatch.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2, wire.Asked);
        Assert.Empty(log.Said);
    }

    /// <summary>
    /// A request cut by the client's own time limit — a TaskCanceledException over a TimeoutException,
    /// which neither the try's limit nor the event's time caused — is a try PagerDuty did not answer,
    /// not a request that failed: sent again, and said as no answer within the time the try had.
    /// </summary>
    [Fact]
    public async Task A_request_cut_by_the_clients_own_time_limit_is_a_try_with_no_answer()
    {
        var clock = new NotingClock();
        var log = new Lines();
        var wire = new PagerDutyTries(async (_, _, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3), clock, ct);
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout elapsing.", new TimeoutException());
        });
        var dispatch = new AlertDispatcher(log, wire) { Time = clock }.DispatchAsync([PagerDutyEvent()]);

        await clock.Advance(3);            // the first try cut
        await clock.Advance(4);            // the wait of 1 s
        await clock.Advance(7);            // the second try cut
        await clock.Advance(9, made: 2);   // the wait of 2 s — not the second try's limit, due then too
        await clock.Advance(12);           // the third try cut: the wait after it, 4 s, would end past 15 s
        await dispatch.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(3, wire.Asked);
        Assert.Equal("PagerDuty did not take the event for rule Errors by path, group g1: no answer within 3 s, after 3 attempt(s)",
            Assert.Single(log.Said));
        Assert.Equal(TimeSpan.FromSeconds(12), clock.Now);
    }

    /// <summary>A rule not split sends one event, keyed by the rule: one PagerDuty refused is said with the rule alone.</summary>
    [Fact]
    public async Task PagerDutys_refusal_of_a_rules_own_event_is_said_with_the_rule_alone()
    {
        var log = new Lines();
        var wire = new PagerDutyTries((_, _, _) => PagerDutyTries.Status(HttpStatusCode.BadRequest));
        var rule = new AlertRule
        {
            Id = "split", Name = "Errors by path", Source = AlertSource.Log, Filter = "@l = 'Error'", Threshold = 3,
            Window = TimeSpan.FromMinutes(5), Channels = [new PagerDutyChannel { RoutingKey = "rk" }],
        };

        await new AlertDispatcher(log, wire).DispatchAsync([new AlertFiredEvent { Rule = rule, State = AlertState.Firing, Value = 9, At = DateTimeOffset.UtcNow }])
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("ameto-split", Assert.Single(wire.Keys));
        Assert.Equal("PagerDuty did not take the event for rule Errors by path: 400 (BadRequest), after 1 attempt(s)", Assert.Single(log.Said));
    }

    /// <summary>
    /// PagerDuty found down by one of a notification's events is down for the rest of it: a hundred
    /// groups it answers 503 at once end at 7 s — the first four given up at their fourth try, each of
    /// the others tried once — not at a time per four groups. The log says each group's event, and
    /// why the ones after the first four were not sent again.
    /// </summary>
    [Fact]
    public async Task PagerDuty_found_down_by_an_event_gets_each_other_event_of_the_notification_once()
    {
        var clock = new NotingClock();
        var log = new Lines();
        var wire = new PagerDutyTries((_, _, _) => PagerDutyTries.Status(HttpStatusCode.ServiceUnavailable));
        var dispatch = new AlertDispatcher(log, wire) { Time = clock }.DispatchAsync([PagerDutyEvent(100)]);

        foreach (var at in new[] { 1, 3, 7 }) await clock.Advance(at, count: 4);   // the first four groups, side by side
        await dispatch.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(TimeSpan.FromSeconds(7), clock.Now);
        Assert.Equal(4 * 4 + 96, wire.Asked);
        var expected = Enumerable.Range(1, 100).Select(i => i <= 4
            ? $"PagerDuty did not take the event for rule Errors by path, group g{i}: 503 (ServiceUnavailable), after 4 attempt(s)"
            : $"PagerDuty did not take the event for rule Errors by path, group g{i}: 503 (ServiceUnavailable){NotSentAgain}, after 1 attempt(s)");
        Assert.Equal(expected.Order(StringComparer.Ordinal), log.Said.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// The same for a PagerDuty that does not answer: the first four groups take their 15 s, each of
    /// the other 96 one try's limit, 5 s, four at a time — 2 min 15 s for the notification, the bound
    /// API.md names — not 15 s per four groups, 6 min 15 s.
    /// </summary>
    [Fact]
    public async Task PagerDuty_that_does_not_answer_holds_a_notification_of_a_hundred_groups_no_longer_than_its_bound()
    {
        var clock = new NotingClock();
        var log = new Lines();
        var wire = new PagerDutyTries((_, _, ct) => PagerDutyTries.Silence(ct));
        var dispatch = new AlertDispatcher(log, wire) { Time = clock }.DispatchAsync([PagerDutyEvent(100)]);

        await clock.Advance(5, count: 4);
        await clock.Advance(6, count: 4);
        await clock.Advance(11, count: 4);
        await clock.Advance(13, count: 4);
        await clock.Advance(18, count: 4, to: 15);   // the first four cut at their 15 s: PagerDuty is down
        for (int at = 20; at <= 135; at += 5) await clock.Advance(at, count: 4);   // the others, four at a time, one try each
        await dispatch.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(TimeSpan.FromSeconds(135), clock.Now);
        Assert.Equal(4 * 3 + 96, wire.Asked);
        var expected = Enumerable.Range(1, 100).Select(i => i <= 4
            ? $"PagerDuty did not take the event for rule Errors by path, group g{i}: no answer within 2 s, after 3 attempt(s)"
            : $"PagerDuty did not take the event for rule Errors by path, group g{i}: no answer within 5 s{NotSentAgain}, after 1 attempt(s)");
        Assert.Equal(expected.Order(StringComparer.Ordinal), log.Said.Order(StringComparer.Ordinal));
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
    /// limit, 30 s on the dispatcher's clock: the email is given up, and the log says so.
    /// </summary>
    [Fact]
    public async Task An_email_to_a_mail_server_that_does_not_answer_is_given_up_at_its_limit()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var clock = new NotingClock();
            var log = new Lines();
            var dispatcher = new AlertDispatcher(log) { Time = clock };
            var dispatch = dispatcher.DispatchAsync(MailEvent("127.0.0.1", port));

            using var taken = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));   // and never answered
            await clock.Advance(30);
            await dispatch.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal("SMTP dispatch to ops@example.invalid for rule mail was given up: the mail server did not take the email within 30 s",
                Assert.Single(log.Said));
        }
        finally { listener.Stop(); }
    }

    /// <summary>
    /// An email whose sending does not end on its token — a connection still being made, which
    /// SmtpClient does not cut: 21 s on Windows until the system gave it up, about two minutes on
    /// Linux — is given up at the limit all the same: the dispatcher waits for it no longer than its
    /// own 30 s.
    /// </summary>
    [Fact]
    public async Task An_email_whose_sending_does_not_end_on_its_token_is_given_up_at_the_limit_all_the_same()
    {
        var clock = new NotingClock();
        var log = new Lines();
        var dispatcher = new AlertDispatcher(log) { Time = clock, SendMail = static (_, _, _) => new TaskCompletionSource().Task };
        var dispatch = dispatcher.DispatchAsync(MailEvent("mail.invalid", 25));

        await clock.Advance(30);
        await dispatch.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("SMTP dispatch to ops@example.invalid for rule mail was given up: the mail server did not take the email within 30 s",
            Assert.Single(log.Said));
    }

    private static AlertFiredEvent MailEvent(string host, int port) => new()
    {
        Rule = new AlertRule
        {
            Id = "mail", Name = "mail", Source = AlertSource.Log, Filter = "@l = 'Error'", Threshold = 1,
            Channels = [new SmtpChannel { Host = host, Port = port, UseSsl = false, From = "ameto@example.invalid", To = "ops@example.invalid" }],
        },
        State = AlertState.Firing, Value = 1, At = DateTimeOffset.UtcNow,
    };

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

    /// <summary>
    /// Answers PagerDuty's requests as <paramref name="answer"/> says — by the event's dedup key and
    /// the request's place among all of them, from 0 — and keeps the dedup key of each request, and of
    /// each it answered with a 2xx.
    /// </summary>
    private sealed class PagerDutyTries(Func<string, int, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        private int _asked;
        public int Asked => Volatile.Read(ref _asked);
        public readonly ConcurrentQueue<string> Keys  = new();
        public readonly ConcurrentQueue<string> Taken = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string key = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("dedup_key").GetString()!;
            Keys.Enqueue(key);
            var resp = await answer(key, Interlocked.Increment(ref _asked) - 1, ct);
            if (resp.IsSuccessStatusCode) Taken.Enqueue(key);
            return resp;
        }

        public static Task<HttpResponseMessage> Status(HttpStatusCode code) => Task.FromResult(new HttpResponseMessage(code));

        /// <summary>No answer: the request waits until it is cancelled — at its try's limit, or its event's time.</summary>
        public static async Task<HttpResponseMessage> Silence(CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);   // ends only by the request's cancellation, which throws
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    /// <summary>
    /// The test's clock, which moves only when the test moves it (<see cref="ManualTimeProvider"/>),
    /// noting each timer made on it — when it is due, counted from the clock's start, how long it was
    /// made for, and whether it has fired or was disposed — so the test moves it only once the code it
    /// drives waits on it for what the test expects next: no real time decides what happens.
    /// </summary>
    private sealed class NotingClock : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();
        private readonly List<Noted> _timers = [];
        private readonly long _start;

        public NotingClock() => _start = _clock.GetTimestamp();

        public override long TimestampFrequency => _clock.TimestampFrequency;
        public override long GetTimestamp() => _clock.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();

        /// <summary>The time since the clock was made.</summary>
        public TimeSpan Now => _clock.GetElapsedTime(_start);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var noted = new Noted(this);
            lock (_timers)
            {
                noted.Set(dueTime);
                noted.Timer = _clock.CreateTimer(s => { noted.Fired = true; callback(s); }, state, dueTime, period);
                _timers.Add(noted);
            }
            return noted;
        }

        /// <summary>How many timers due at <paramref name="at"/> — made for <paramref name="made"/>, when given — wait to fire.</summary>
        private int Waiting(TimeSpan at, TimeSpan? made)
        {
            lock (_timers) return _timers.Count(t => t.Due == at && (made is null || t.Made == made) && !t.Fired && !t.Disposed);
        }

        /// <summary>
        /// Moves the clock to <paramref name="to"/> seconds from its start — <paramref name="at"/> unless
        /// said — once <paramref name="count"/> timers due at <paramref name="at"/>, made for
        /// <paramref name="made"/> seconds when given, wait to fire: the code driven waits for that time.
        /// Fails after 10 s of waiting.
        /// </summary>
        public async Task Advance(double at, int count = 1, double? to = null, double? made = null)
        {
            var due = TimeSpan.FromSeconds(at);
            TimeSpan? length = made is { } m ? TimeSpan.FromSeconds(m) : null;
            var waited = global::System.Diagnostics.Stopwatch.StartNew();   // "System" in a TimeProvider is its clock
            while (Waiting(due, length) < count)
            {
                if (waited.Elapsed > TimeSpan.FromSeconds(10))
                    Assert.Fail($"waited 10 s for {count} timer(s) due at {at} s; the clock is at {Now.TotalSeconds} s");
                await Task.Delay(1);
            }
            _clock.Advance(TimeSpan.FromSeconds(to ?? at) - Now);
        }

        private sealed class Noted(NotingClock owner) : ITimer
        {
            public TimeSpan Due, Made;
            public ITimer Timer = null!;
            public volatile bool Fired, Disposed;

            /// <summary>Under the owner's lock.</summary>
            public void Set(TimeSpan dueTime)
            {
                Made = dueTime;
                Due  = dueTime == Timeout.InfiniteTimeSpan ? TimeSpan.MaxValue : owner.Now + dueTime;
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._timers)
                {
                    Set(dueTime);
                    Fired = false;
                    return Timer.Change(dueTime, period);
                }
            }

            public void Dispose()
            {
                Disposed = true;
                Timer.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return default;
            }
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
