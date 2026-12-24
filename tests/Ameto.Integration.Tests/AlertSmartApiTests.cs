using System.Buffers;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Alerts;
using Ameto.Core;
using Ameto.Storage;
using LogLevel = Ameto.Core.LogLevel;

namespace Ameto.Integration.Tests;

/// <summary>
/// The API of measures and groups: the editor's validate call, the draft from a Logs page query,
/// the refusals, the preview with its history check, and who sees a group's key.
/// </summary>
public sealed class AlertSmartApiTests : IClassFixture<AmetoWebAppFactory>
{
    private readonly AmetoWebAppFactory _factory;
    public AlertSmartApiTests(AmetoWebAppFactory factory) => _factory = factory;

    private HttpClient As(string role = "admin", int? perm = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, role);
        if (perm is { } p) client.DefaultRequestHeaders.Add(TestAuthHandler.PermHeader, p.ToString());
        return client;
    }

    /// <summary>
    /// Errors of the given services, minutes ago, in this host's own log store — once its boot scan of
    /// the catalog is done: a read before it races the scan (the class #177 fixed for the store's tests).
    /// </summary>
    private async Task SeedErrors(params (string Service, int Count)[] services)
    {
        var engine = _factory.Services.GetRequiredService<StorageEngine>();
        await engine.CatalogLoaded.WaitAsync(TimeSpan.FromSeconds(60));
        var buf    = new ArrayBufferWriter<byte>(16);
        var w      = new MessagePackWriter(buf);
        w.WriteMapHeader(0);
        w.Flush();
        long at = DateTimeOffset.UtcNow.AddMinutes(-10).UtcTicks;
        foreach (var (service, count) in services)
            for (int i = 0; i < count; i++)
                Assert.True(engine.TryWrite(new LogEventHeader
                {
                    TimestampUtcTicks        = at + i * TimeSpan.TicksPerMillisecond,
                    Level                    = LogLevel.Error,
                    MessageTemplatePoolIndex = engine.TemplatePool.Intern("failed {n}"),
                    ServiceNamePoolIndex     = engine.TemplatePool.Intern(service),
                }, buf.WrittenSpan, "failed {n}"));
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(HttpClient client, string path, object body)
    {
        var resp = await client.PostAsJsonAsync(path, body);
        var text = await resp.Content.ReadAsStringAsync();
        return (resp.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PutAsync(HttpClient client, string path, object body)
    {
        var resp = await client.PutAsJsonAsync(path, body);
        var text = await resp.Content.ReadAsStringAsync();
        return (resp.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    // ── Validate ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Validate_names_the_part_of_the_rule_at_fault()
    {
        var admin = As();

        async Task<string?> FieldOf(object rule)
        {
            var (status, body) = await PostAsync(admin, "/api/alerts/validate", rule);
            if (status == HttpStatusCode.OK) return null;
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.False(string.IsNullOrEmpty(body.GetProperty("error").GetString()));
            return body.GetProperty("field").GetString();
        }

        Assert.Equal("filter",  await FieldOf(new { source = "Log", filter = "@l = 'Error' and (Elapsed > )" }));
        Assert.Equal("measure", await FieldOf(new { source = "Log", filter = "@l = 'Error'", measure = new { kind = "avg" } }));
        Assert.Equal("measure", await FieldOf(new { source = "Log", measure = new { kind = "median", property = "Elapsed" } }));
        Assert.Equal("groupBy", await FieldOf(new { source = "Log", measure = new { kind = "count" }, groupBy = new[] { "@service", "" } }));
        // Free text whose words end a select's where-clause: refused rather than read differently.
        Assert.Equal("filter",  await FieldOf(new { source = "Log", filter = "rate limit 5 exceeded", measure = new { kind = "count" }, groupBy = new[] { "@service" } }));
        // A key is one property: one the select would read with a clause of its own, or renamed, is refused.
        Assert.Equal("groupBy", await FieldOf(new { source = "Log", measure = new { kind = "count" }, groupBy = new[] { "@service limit 5" } }));
        Assert.Equal("groupBy", await FieldOf(new { source = "Log", perGroup = true, groupBy = new[] { "@service as svc" } }));
        Assert.Equal("groupBy", await FieldOf(new { source = "Log", perGroup = true, groupBy = new[] { "@service", "@l limit 2" } }));
        // A group-by with neither a measure nor a split is the plain count it always was: nothing to refuse.
        Assert.Null(await FieldOf(new { source = "Log", filter = "@l = 'Error'", groupBy = new[] { "@service limit 5" } }));

        var (ok, body) = await PostAsync(admin, "/api/alerts/validate", new
        {
            source = "Log", filter = "@l = 'Error'", measure = new { kind = "avg", property = "Elapsed" }, groupBy = new[] { "@service" },
        });
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Equal("select avg(Elapsed) where @l = 'Error' group by @service", body.GetProperty("query").GetString());
    }

    /// <summary>
    /// A rule may have been saved with words that are SQL's null test in a query. Split into groups it is a `select`, and
    /// there too the filter has to come back word for word: otherwise every check of the rule fails, and it never fires.
    /// </summary>
    [Theory]
    [InlineData("value is null")]
    [InlineData("Object reference is null")]
    [InlineData("Parameter is not null")]
    [InlineData("@l = 'Error' and UserId is null")]
    [InlineData("from events where UserId is not null")]
    public async Task A_filter_with_a_null_test_or_its_words_can_be_measured_and_split(string filter)
    {
        var (status, body) = await PostAsync(As(), "/api/alerts/validate", new
        {
            source = "Log", filter, measure = new { kind = "countOf", property = "Elapsed" }, groupBy = new[] { "@service" },
        });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal($"select count(Elapsed) where {filter} group by @service", body.GetProperty("query").GetString());
    }

    // ── Draft ─────────────────────────────────────────────────────────────────

    /// <summary>A name that cannot stand bare comes into the rule in a spelling the rule reads.</summary>
    [Fact]
    public async Task Draft_spells_a_property_so_that_the_rule_can_read_it()
    {
        var admin = As();
        var (status, draft) = await PostAsync(admin, "/api/alerts/draft",
            new { query = "select sum(['1'].Order.Amount) where @l = 'Error' group by @Properties['1'].ServiceId, Order.Id, Headers['user-id']" });
        Assert.Equal(HttpStatusCode.OK, status);

        string? property = draft.GetProperty("measures")[0].GetProperty("property").GetString();
        var groupBy = draft.GetProperty("groupBy").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal("@Properties['1'].Order.Amount", property);
        Assert.Equal(new[] { "@Properties['1'].ServiceId", "Order.Id", "@Properties.Headers['user-id']" }, groupBy);

        var (ok, _) = await PostAsync(admin, "/api/alerts/validate", new { source = "Log", filter = "@l = 'Error'", measure = new { kind = "sum", property }, groupBy });
        Assert.Equal(HttpStatusCode.OK, ok);
    }

    [Fact]
    public async Task Draft_takes_a_logs_page_select_apart_and_keeps_a_search_whole()
    {
        var admin = As();

        var (status, draft) = await PostAsync(admin, "/api/alerts/draft",
            new { query = "select avg(Elapsed), count(*) where @l = 'Error' group by @service, RequestPath" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("@l = 'Error'", draft.GetProperty("filter").GetString());
        var measures = draft.GetProperty("measures").EnumerateArray().ToArray();
        Assert.Equal(("Avg", "Elapsed"), (measures[0].GetProperty("kind").GetString(), measures[0].GetProperty("property").GetString()));
        Assert.Equal("Count", measures[1].GetProperty("kind").GetString());
        Assert.Equal(new[] { "@service", "RequestPath" }, draft.GetProperty("groupBy").EnumerateArray().Select(e => e.GetString()));

        var (plainStatus, plain) = await PostAsync(admin, "/api/alerts/draft", new { query = "@l = 'Error' and Elapsed > 500" });
        Assert.Equal(HttpStatusCode.OK, plainStatus);
        Assert.Equal("@l = 'Error' and Elapsed > 500", plain.GetProperty("filter").GetString());
        Assert.Empty(plain.GetProperty("measures").EnumerateArray());

        var (bad, _) = await PostAsync(admin, "/api/alerts/draft", new { query = "select avg() where @l = 'Error'" });
        Assert.Equal(HttpStatusCode.BadRequest, bad);
    }

    // ── Refusals and round trips ──────────────────────────────────────────────

    [Fact]
    public async Task A_measure_is_for_log_rules_and_a_dead_mans_switch_counts()
    {
        var admin = As();
        var (metric, _) = await PostAsync(admin, "/api/alerts", new
        {
            name = "metric with a measure", source = "Metric", metric = "m", measure = new { kind = "avg", property = "x" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, metric);

        var (silence, body) = await PostAsync(admin, "/api/alerts", new
        {
            name = "silence of an average", source = "Log", noData = true, measure = new { kind = "avg", property = "Elapsed" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, silence);
        Assert.Equal("measure", body.GetProperty("field").GetString());
    }

    /// <summary>A rule's measure and groups survive a write and a read through the API — the request mapping and the redaction alike.</summary>
    [Fact]
    public async Task A_rules_measure_and_groups_survive_the_api()
    {
        var admin = As();
        var (status, created) = await PostAsync(admin, "/api/alerts", new
        {
            name = "split avg", source = "Log", filter = "@l = 'Error'",
            measure = new { kind = "countOf", property = "Elapsed" }, groupBy = new[] { "@service" }, perGroup = true, maxGroups = 42,
        });
        Assert.Equal(HttpStatusCode.Created, status);
        string id = created.GetProperty("id").GetString()!;

        var back = await admin.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}");
        Assert.Equal("CountOf", back.GetProperty("measure").GetProperty("kind").GetString());
        Assert.Equal("Elapsed", back.GetProperty("measure").GetProperty("property").GetString());
        Assert.True(back.GetProperty("perGroup").GetBoolean());
        Assert.Equal(42, back.GetProperty("maxGroups").GetInt32());
        Assert.Equal("@service", back.GetProperty("groupBy")[0].GetString());
    }

    // ── Preview ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_preview_reads_every_group_and_replays_the_history()
    {
        await SeedErrors(("preview-payments", 4), ("preview-checkout", 1));
        var (status, p) = await PostAsync(As(), "/api/alerts/preview", new
        {
            source = "Log", filter = "@service in ['preview-payments', 'preview-checkout']",
            groupBy = new[] { "@service" }, perGroup = true, threshold = 2.0, windowSeconds = 3600, range = "1h",
        });
        Assert.Equal(HttpStatusCode.OK, status);

        Assert.Equal(4, p.GetProperty("value").GetDouble());
        Assert.True(p.GetProperty("wouldFire").GetBoolean());
        var groups = p.GetProperty("groups").EnumerateArray().ToDictionary(g => g.GetProperty("label").GetString()!);
        Assert.Equal((4d, true),  (groups["preview-payments"].GetProperty("value").GetDouble(), groups["preview-payments"].GetProperty("wouldFire").GetBoolean()));
        Assert.Equal((1d, false), (groups["preview-checkout"].GetProperty("value").GetDouble(), groups["preview-checkout"].GetProperty("wouldFire").GetBoolean()));
        Assert.Equal(1, p.GetProperty("groupsPast").GetInt32());   // of all the groups found, not only the ones listed
        Assert.StartsWith("select count(*) where @service in", p.GetProperty("query").GetString());

        var history = p.GetProperty("history");
        Assert.Equal(1, history.GetProperty("firings").GetInt32());
        Assert.Equal(4, history.GetProperty("points").EnumerateArray().Last().GetProperty("value").GetDouble());
        Assert.False(history.GetProperty("partial").GetBoolean());
    }

    // ── Who sees a group ──────────────────────────────────────────────────────

    /// <summary>
    /// A group's key is data from the rule's source: the state and the history show it to a user
    /// who may view logs, and only counts — no label, no id — to one who may not.
    /// </summary>
    [Fact]
    public async Task Group_keys_are_shown_only_to_a_user_who_may_view_the_source()
    {
        await SeedErrors(("keyed-service", 3));
        var (status, created) = await PostAsync(As(), "/api/alerts", new
        {
            name = "keyed", source = "Log", filter = "@service = 'keyed-service'",
            groupBy = new[] { "@service" }, perGroup = true, threshold = 1.0, windowSeconds = 3600, cooldownSeconds = 1,
        });
        Assert.Equal(HttpStatusCode.Created, status);
        string id = created.GetProperty("id").GetString()!;

        await _factory.Services.GetRequiredService<AlertEvaluator>().EvaluateOnceAsync();

        JsonElement StateOf(JsonElement states) => states.EnumerateArray().Single(s => s.GetProperty("ruleId").GetString() == id);

        var logsViewer = await As("viewer", perm: 1).GetFromJsonAsync<JsonElement>("/api/alerts/state");
        Assert.Equal("keyed-service", StateOf(logsViewer).GetProperty("groups")[0].GetProperty("label").GetString());

        var metricsViewer = await As("viewer", perm: 2).GetFromJsonAsync<JsonElement>("/api/alerts/state");
        var hidden = StateOf(metricsViewer);
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("groups").ValueKind);
        Assert.Equal(1, hidden.GetProperty("groupsFiring").GetInt32());
        Assert.Equal("Firing", hidden.GetProperty("state").GetString());

        var history = await As("viewer", perm: 2).GetFromJsonAsync<JsonElement>("/api/alerts/history");
        var entry = history.EnumerateArray().First(h => h.GetProperty("ruleId").GetString() == id);
        Assert.Equal("", entry.GetProperty("groupId").GetString());
        Assert.Equal("(a group)", entry.GetProperty("group").GetString());
    }

    // ── Hidden secrets ────────────────────────────────────────────────────────

    /// <summary>
    /// A hidden secret is kept from the stored channel the client names by its <c>ref</c>: removing a
    /// channel before it does not hand it another channel's secret. A client that sends no ref is
    /// matched by position as before — and a mask that position cannot account for is refused, where
    /// it used to save the rule without the channel.
    /// </summary>
    [Fact]
    public async Task A_masked_secret_is_kept_from_the_channel_it_belongs_to_or_refused()
    {
        var admin = As();
        async Task<string> CreateAsync()
        {
            var (status, created) = await PostAsync(admin, "/api/alerts", new
            {
                name = "two channels", source = "Log", filter = "@l = 'Error'",
                channels = new object[]
                {
                    new { type = "slack", webhookUrl = "https://hooks.slack.invalid/A" },
                    new { type = "telegram", botToken = "123:real-token", chatId = "42" },
                },
            });
            Assert.Equal(HttpStatusCode.Created, status);
            return created.GetProperty("id").GetString()!;
        }

        string id = await CreateAsync();
        var back = await admin.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}");
        Assert.Equal(new[] { 0, 1 }, back.GetProperty("channels").EnumerateArray().Select(c => c.GetProperty("ref").GetInt32()));

        // The Slack channel removed: the Telegram one goes back with its ref and its token masked — and keeps it.
        var (kept, _) = await PutAsync(admin, $"/api/alerts/{id}", new
        {
            name = "two channels", source = "Log", filter = "@l = 'Error'",
            channels = new object[] { new { type = "telegram", @ref = 1, botToken = "********", chatId = "42" } },
        });
        Assert.Equal(HttpStatusCode.OK, kept);
        var stored = _factory.Services.GetRequiredService<AlertRuleStore>().GetById(id)!;
        Assert.Equal("123:real-token", Assert.IsType<TelegramChannel>(Assert.Single(stored.Channels)).BotToken);

        // The same removal from a client that sends no ref: the mask lands on the Slack channel's place.
        string other = await CreateAsync();
        var (refused, body) = await PutAsync(admin, $"/api/alerts/{other}", new
        {
            name = "two channels", source = "Log", filter = "@l = 'Error'",
            channels = new object[] { new { type = "telegram", botToken = "********", chatId = "42" } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, refused);
        Assert.Equal("channels", body.GetProperty("field").GetString());
        Assert.Equal(2, _factory.Services.GetRequiredService<AlertRuleStore>().GetById(other)!.Channels.Count);   // left as it was
    }

    /// <summary>
    /// A hidden value is kept by its NAME: a webhook header or an HTTP-flow secret renamed while its
    /// value stayed masked has nothing to be kept from, and is refused rather than saved as "********".
    /// </summary>
    [Fact]
    public async Task A_masked_value_under_a_new_name_is_refused()
    {
        var admin = As();
        var step = new { name = "post", method = "POST", url = "https://flow.invalid/hook", headers = Array.Empty<object>(), bodyType = "none" };
        var (status, created) = await PostAsync(admin, "/api/alerts", new
        {
            name = "named secrets", source = "Log", filter = "@l = 'Error'",
            channels = new object[]
            {
                new { type = "webhook", url = "https://hooks.invalid/x", headers = new Dictionary<string, string> { ["Authorisation"] = "Bearer real" } },
                new { type = "httpflow", steps = new[] { step }, secrets = new Dictionary<string, string> { ["TOKEN"] = "abc" } },
            },
        });
        Assert.Equal(HttpStatusCode.Created, status);
        string id = created.GetProperty("id").GetString()!;

        async Task<HttpStatusCode> SaveAsync(Dictionary<string, string> headers, Dictionary<string, string> secrets)
        {
            var (code, body) = await PutAsync(admin, $"/api/alerts/{id}", new
            {
                name = "named secrets", source = "Log", filter = "@l = 'Error'",
                channels = new object[]
                {
                    new { type = "webhook", @ref = 0, url = "https://hooks.invalid/x", headers },
                    new { type = "httpflow", @ref = 1, steps = new[] { step }, secrets },
                },
            });
            if (code == HttpStatusCode.BadRequest) Assert.Equal("channels", body.GetProperty("field").GetString());
            return code;
        }

        var keepAll = new Dictionary<string, string> { ["TOKEN"] = "********" };
        Assert.Equal(HttpStatusCode.BadRequest, await SaveAsync(new() { ["Authorization"] = "********" }, keepAll));
        Assert.Equal(HttpStatusCode.BadRequest, await SaveAsync(new() { ["Authorisation"] = "********" }, new() { ["TOKEN2"] = "********" }));
        Assert.Equal(HttpStatusCode.OK,         await SaveAsync(new() { ["Authorisation"] = "********" }, keepAll));
        Assert.Equal(HttpStatusCode.OK,         await SaveAsync(new() { ["Authorization"] = "Bearer typed again" }, keepAll));
    }

    /// <summary>
    /// Naming one group — to acknowledge or silence it — takes the right to see it. A group's id is a
    /// hash of its key, so a caller who may not see the keys gets the same refusal for an id the rule
    /// tracks and for one it does not; the rule as a whole stays theirs to silence, as before.
    /// </summary>
    [Fact]
    public async Task Naming_a_group_takes_the_right_to_see_it()
    {
        await SeedErrors(("named-service", 3));
        var (status, created) = await PostAsync(As(), "/api/alerts", new
        {
            name = "named", source = "Log", filter = "@service = 'named-service'",
            groupBy = new[] { "@service" }, perGroup = true, threshold = 1.0, windowSeconds = 3600, cooldownSeconds = 1,
        });
        Assert.Equal(HttpStatusCode.Created, status);
        string id = created.GetProperty("id").GetString()!;
        await _factory.Services.GetRequiredService<AlertEvaluator>().EvaluateOnceAsync();

        var states  = await As().GetFromJsonAsync<JsonElement>("/api/alerts/state");
        string group = states.EnumerateArray().Single(s => s.GetProperty("ruleId").GetString() == id)
            .GetProperty("groups")[0].GetProperty("id").GetString()!;
        const string untracked = "0123456789abcdef";

        var blind = As("manager", perm: 2);   // may view metrics, not logs
        foreach (var g in new[] { group, untracked })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(blind, "/api/alerts/silences", new { ruleId = id, minutes = 5, group = g })).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await blind.PostAsync($"/api/alerts/{id}/ack?group={g}", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await blind.DeleteAsync($"/api/alerts/{id}/ack?group={g}")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(blind, "/api/alerts/silences", new { ruleId = id, minutes = 5 })).Status);

        var seeing = As("manager", perm: 1);
        Assert.Equal(HttpStatusCode.OK, (await seeing.PostAsync($"/api/alerts/{id}/ack?group={group}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(seeing, "/api/alerts/silences", new { ruleId = id, minutes = 5, group })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(seeing, "/api/alerts/silences", new { ruleId = id, minutes = 5, group = untracked })).Status);

        // The group's silence, read by someone who may not see the group: an entry about A group.
        var silences = (await blind.GetFromJsonAsync<JsonElement>("/api/alerts/silences")).EnumerateArray()
            .Where(s => s.GetProperty("ruleId").GetString() == id).ToList();
        Assert.Contains(silences, s => s.GetProperty("groupId").GetString() == "" && s.GetProperty("group").GetString() == "(a group)");
        Assert.DoesNotContain(silences, s => s.GetProperty("groupId").GetString() == group);
    }

    /// <summary>An acknowledgement naming one group acknowledges that group, not its neighbours.</summary>
    [Fact]
    public async Task Acknowledging_one_group_leaves_the_others_as_they_were()
    {
        await SeedErrors(("ack-one", 3), ("ack-two", 3));
        var (status, created) = await PostAsync(As(), "/api/alerts", new
        {
            name = "ack one", source = "Log", filter = "@service in ['ack-one', 'ack-two']",
            groupBy = new[] { "@service" }, perGroup = true, threshold = 1.0, windowSeconds = 3600, cooldownSeconds = 1,
        });
        Assert.Equal(HttpStatusCode.Created, status);
        string id = created.GetProperty("id").GetString()!;
        await _factory.Services.GetRequiredService<AlertEvaluator>().EvaluateOnceAsync();

        async Task<JsonElement> GroupsAsync() => (await As().GetFromJsonAsync<JsonElement>("/api/alerts/state")).EnumerateArray()
            .Single(s => s.GetProperty("ruleId").GetString() == id).GetProperty("groups");
        string one = (await GroupsAsync()).EnumerateArray().Single(g => g.GetProperty("label").GetString() == "ack-one").GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.OK, (await As().PostAsync($"/api/alerts/{id}/ack?group={one}", null)).StatusCode);
        var acked = (await GroupsAsync()).EnumerateArray().ToDictionary(g => g.GetProperty("label").GetString()!, g => g.GetProperty("ackedAt").ValueKind);
        Assert.Equal(JsonValueKind.String, acked["ack-one"]);
        Assert.Equal(JsonValueKind.Null, acked["ack-two"]);
    }

    /// <summary>
    /// Forgetting one group (#202): 204 for a group the rule tracks; 404 for one it does not and for
    /// no such rule. Naming the group takes the right to see it, as acknowledging it does: a caller
    /// who may not see the keys gets the same refusal for an id the rule tracks and for one it does
    /// not, and forgets nothing. The close the rule's next check sends — the group back in its window,
    /// taken again — is in the history with the note of who forgot it, which a reader who may not see
    /// the group reads too, the group hidden.
    /// </summary>
    [Fact]
    public async Task Forgetting_a_group_takes_the_right_to_see_it_and_its_close_names_who_forgot_it()
    {
        await SeedErrors(("forget-api", 3));
        var (status, created) = await PostAsync(As(), "/api/alerts", new
        {
            name = "forget api", source = "Log", filter = "@service = 'forget-api'",
            groupBy = new[] { "@service" }, perGroup = true, threshold = 1.0, windowSeconds = 3600, cooldownSeconds = 1,
        });
        Assert.Equal(HttpStatusCode.Created, status);
        string id = created.GetProperty("id").GetString()!;
        var evaluator = _factory.Services.GetRequiredService<AlertEvaluator>();
        await evaluator.EvaluateOnceAsync();

        var states = await As().GetFromJsonAsync<JsonElement>("/api/alerts/state");
        string group = states.EnumerateArray().Single(s => s.GetProperty("ruleId").GetString() == id)
            .GetProperty("groups")[0].GetProperty("id").GetString()!;
        const string untracked = "0123456789abcdef";

        var blind = As("manager", perm: 2);   // may view metrics, not logs
        foreach (var g in new[] { group, untracked })
            Assert.Equal(HttpStatusCode.Forbidden, (await blind.DeleteAsync($"/api/alerts/{id}/groups/{g}")).StatusCode);

        var seeing = As("manager", perm: 1);
        Assert.Equal(HttpStatusCode.NotFound,  (await seeing.DeleteAsync($"/api/alerts/{id}/groups/{untracked}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,  (await seeing.DeleteAsync($"/api/alerts/no-such-rule/groups/{group}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await seeing.DeleteAsync($"/api/alerts/{id}/groups/{group}")).StatusCode);

        await evaluator.EvaluateOnceAsync();   // the close goes with the next check (this one, or a timed one before it)
        foreach (var (reader, label) in new[] { (seeing, "forget-api"), (blind, "(a group)") })
        {
            var closes = (await reader.GetFromJsonAsync<JsonElement>("/api/alerts/history")).EnumerateArray()
                .Where(h => h.GetProperty("ruleId").GetString() == id && h.GetProperty("state").GetString() == "Ok").ToList();
            var closed = Assert.Single(closes);   // one close: the blind caller's refusals forgot nothing
            Assert.Equal((label, "group forgotten by integration-test-manager"),
                         (closed.GetProperty("group").GetString(), closed.GetProperty("note").GetString()));
        }
    }

    // ── What the API keeps (who may call it: AlertAuthorizationTests) ─────────

    [Fact]
    public async Task The_preview_takes_a_range_it_knows_and_refuses_any_other()
    {
        var (status, body) = await PostAsync(As(), "/api/alerts/preview", new { source = "Log", filter = "@l = 'Error'", threshold = 1.0, range = "2h" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("range", body.GetProperty("field").GetString());
    }

    /// <summary>One search slot, and a queue wait short enough for a refusal to come back within the test.</summary>
    private sealed class OneSlotFactory : AmetoWebAppFactory
    {
        protected override QueryOptions ConfiguredQuery => new() { MaxConcurrent = 1, QueueWait = TimeSpan.FromMilliseconds(150) };
    }

    /// <summary>
    /// The preview's read waits in the host's own queue for searches (the gate Program.cs registers):
    /// with the only slot held by a search that has not finished, it is refused as a search is — 503,
    /// come back in five seconds — and with the slot back, answered. Without the gate registered it
    /// would read beside the search, and answer 200 both times.
    /// </summary>
    [Fact]
    public async Task The_preview_waits_for_a_search_slot_like_any_search()
    {
        using var factory = new OneSlotFactory();
        var client = factory.CreateClient();
        await factory.Services.GetRequiredService<StorageEngine>().CatalogLoaded.WaitAsync(TimeSpan.FromSeconds(60));
        var preview = new { source = "Log", filter = "@l = 'Error'", groupBy = new[] { "@service" }, perGroup = true, threshold = 1.0 };

        var guard = factory.Services.GetRequiredService<Ameto.Server.QueryGuard>();
        var held  = await guard.TryEnterAsync(default, out _);
        Assert.NotNull(held);
        try
        {
            using var refused = await client.PostAsJsonAsync("/api/alerts/preview", preview);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Contains("Too many searches", await refused.Content.ReadAsStringAsync());
            Assert.Equal(TimeSpan.FromSeconds(5), refused.Headers.RetryAfter?.Delta);
        }
        finally { held.Value.Dispose(); }

        using var answered = await client.PostAsJsonAsync("/api/alerts/preview", preview);
        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
    }

    /// <summary>
    /// What the API keeps: maxGroups taken into 1…100, and a dead-man's switch stored as what it
    /// means — count &lt; 1 — whatever comparison came with it, so a build that predates the switch,
    /// rolled back to, reads it the same way.
    /// </summary>
    [Fact]
    public async Task The_api_keeps_max_groups_in_bounds_and_a_dead_mans_switch_as_count_below_one()
    {
        var admin = As();
        async Task<JsonElement> RoundTripAsync(object rule)
        {
            var (status, created) = await PostAsync(admin, "/api/alerts", rule);
            Assert.Equal(HttpStatusCode.Created, status);
            return await admin.GetFromJsonAsync<JsonElement>($"/api/alerts/{created.GetProperty("id").GetString()}");
        }

        var many = await RoundTripAsync(new { name = "many", source = "Log", groupBy = new[] { "@service" }, perGroup = true, maxGroups = 500 });
        var none = await RoundTripAsync(new { name = "none", source = "Log", groupBy = new[] { "@service" }, perGroup = true, maxGroups = 0 });
        Assert.Equal((100, 1), (many.GetProperty("maxGroups").GetInt32(), none.GetProperty("maxGroups").GetInt32()));

        var quiet = await RoundTripAsync(new { name = "quiet", source = "Log", filter = "@l = 'Error'", noData = true, comparator = "GreaterThan", threshold = 5.0 });
        Assert.Equal(("LessThan", 1d), (quiet.GetProperty("comparator").GetString(), quiet.GetProperty("threshold").GetDouble()));
    }
}
