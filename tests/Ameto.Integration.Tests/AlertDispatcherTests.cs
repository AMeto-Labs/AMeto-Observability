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
            fired["events.pagerduty.com"].Select(e => e.GetProperty("dedup_key").GetString()));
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
