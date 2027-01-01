using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Alerts;
using Ameto.Tracing;
using Ameto.Tracing.Storage;

namespace Ameto.Integration.Tests;

/// <summary>
/// The API of a rule that counts traces: what of its search is taken, how it is stored and given back, and what becomes of it
/// when one who does not know of such rules puts the rule again. That it counts what the list shows is held by
/// <see cref="AlertFromTracesMatchTests"/>.
/// </summary>
public sealed class AlertTraceCountApiTests(AmetoWebAppFactory factory) : IClassFixture<AmetoWebAppFactory>
{
    private const string Near = """{ service = "checkout" && status = error && name =~ ".*pay.*" && duration >= 200ms && .http.status_code >= 500 && .http.status_code < 600 }""";

    private HttpClient Admin()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, "admin");
        return client;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Answer(Task<HttpResponseMessage> asked)
    {
        using var response = await asked;
        string text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static object Search(string? status = "error", object? min = null) => new
    {
        service = "checkout", name = "pay", status, minDurationMs = min ?? 200, httpStatus = " 5XX ", maxDurationMs = (double?)null,
    };

    private async Task<JsonElement> Stored(HttpClient client, string id)
    {
        var (status, rules) = await Answer(client.GetAsync("/api/alerts"));
        Assert.Equal(HttpStatusCode.OK, status);
        return rules.EnumerateArray().Single(r => r.GetProperty("id").GetString() == id);
    }

    private async Task<string> Save(HttpClient client, object rule)
    {
        var (status, body) = await Answer(client.PostAsJsonAsync("/api/alerts", rule));
        Assert.True(status is HttpStatusCode.OK or HttpStatusCode.Created, $"{status} {body}");
        return body.GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task A_search_is_saved_in_one_spelling_with_the_query_an_earlier_release_reads()
    {
        using var admin = Admin();
        string id = await Save(admin, new { name = "pay", source = "Trace", traceSearch = Search(), threshold = 10, windowSeconds = 300 });

        var rule = await Stored(admin, id);
        Assert.Equal("""{"service":"checkout","name":"pay","status":"Error","minDurationMs":200,"maxDurationMs":null,"httpStatus":"5xx"}""",
            rule.GetProperty("traceSearch").GetRawText());
        Assert.Equal((Near, "Count"), (rule.GetProperty("filter").GetString(), rule.GetProperty("measure").GetProperty("kind").GetString()));

        // One of no field is of every trace, and is not the same as none.
        string all = await Save(admin, new { name = "all", source = "Trace", traceSearch = new { service = " " }, threshold = 10 });
        rule = await Stored(admin, all);
        Assert.Equal((JsonValueKind.Object, ""), (rule.GetProperty("traceSearch").ValueKind, rule.GetProperty("filter").GetString()));

        // The list looks for a service with the spaces it was asked with, and so does the rule.
        string spaced = await Save(admin, new { name = "spaced", source = "Trace", traceSearch = new { service = " pay " }, threshold = 10 });
        Assert.Equal(" pay ", (await Stored(admin, spaced)).GetProperty("traceSearch").GetProperty("service").GetString());
    }

    /// <summary>
    /// A search is held to what the page's own is, and refused in the same words; the rule's other parts may not ask for
    /// something else.
    /// </summary>
    [Fact]
    public async Task A_search_that_the_page_would_refuse_is_refused_and_so_is_what_a_count_of_traces_cannot_have()
    {
        using var admin = Admin();
        async Task<(string? Field, string? Error)> Refused(object rule)
        {
            var validated = await Answer(admin.PostAsJsonAsync("/api/alerts/validate", rule));
            var saved     = await Answer(admin.PostAsJsonAsync("/api/alerts", rule));
            if (validated.Status == HttpStatusCode.OK && saved.Status == HttpStatusCode.Created) return default;
            Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.BadRequest), (validated.Status, saved.Status));
            Assert.Equal(validated.Body.GetProperty("error").GetString(), saved.Body.GetProperty("error").GetString());
            return (validated.Body.GetProperty("field").GetString(), validated.Body.GetProperty("error").GetString());
        }
        const string TheFields = "A traceSearch has the fields of the Traces page and no other: service, name, status, minDurationMs, maxDurationMs "
                               + "and httpStatus, the durations in numbers and the rest in text.";

        Assert.Equal(("traceSearch", "status \"slow\" is none of Unset, Ok and Error"), await Refused(new { source = "Trace", traceSearch = Search("slow") }));
        Assert.Equal(("traceSearch", "minDurationMs \"-1\" is negative, and a span's duration cannot be"), await Refused(new { source = "Trace", traceSearch = Search(min: -1) }));
        Assert.Equal(("traceSearch", TheFields), await Refused(new { source = "Trace", traceSearch = Search(min: "long") }));
        Assert.Equal(("traceSearch", TheFields), await Refused(new { source = "Trace", traceSearch = new { service = "checkout", operation = "pay" } }));
        Assert.Equal(("traceSearch", TheFields), await Refused(new { source = "Trace", traceSearch = "checkout" }));
        Assert.Equal(("traceSearch", "Only a rule on traces has a traceSearch."), await Refused(new { source = "Log", traceSearch = Search() }));
        Assert.Equal(("measure", "A rule with a traceSearch counts traces: it has no other measure."),
            await Refused(new { source = "Trace", traceSearch = Search(), measure = new { kind = "p95" } }));
        Assert.Equal(("groupBy", "A rule that counts traces is not split by groups."),
            await Refused(new { source = "Trace", traceSearch = Search(), groupBy = new[] { "service" } }));
        Assert.Equal(("groupBy", "A rule that counts traces is not split by groups."), await Refused(new { source = "Trace", traceSearch = Search(), perGroup = true }));
        Assert.Equal(("filter", "A rule on traces has a filter or a traceSearch, not both."),
            await Refused(new { source = "Trace", traceSearch = Search(), filter = "{ status = error }" }));

        // As the page sends one, and with the query that is the search's own, as a script that reads a rule and puts it does.
        Assert.Equal(default, await Refused(new { source = "Trace", traceSearch = Search(), filter = "", measure = new { kind = "count" }, groupBy = Array.Empty<string>() }));
        Assert.Equal(default, await Refused(new { source = "Trace", traceSearch = Search(), filter = Near }));
        Assert.Equal(default, await Refused(new { source = "Log", traceSearch = (object?)null, filter = "@l = 'Error'" }));
    }

    /// <summary>
    /// ONE THAT DOES NOT KNOW OF SUCH RULES PUTS THE WHOLE OF ONE — a page left open over the upgrade, a script — to turn it
    /// off, say: the rule goes on counting traces. What makes it another rule is another filter, measure or split; or
    /// <c>null</c>, by which one that knows of them says so.
    /// </summary>
    [Fact]
    public async Task A_rule_put_again_without_a_word_of_its_search_keeps_it()
    {
        using var admin = Admin();
        string id = await Save(admin, new { name = "kept", source = "Trace", traceSearch = Search(), threshold = 10 });
        async Task<(JsonValueKind Search, string? Filter, bool Enabled)> Put(Action<JsonObject> change)
        {
            var rule = JsonNode.Parse((await Stored(admin, id)).GetRawText())!.AsObject();
            rule.Remove("traceSearch");
            change(rule);
            var (status, body) = await Answer(admin.PutAsJsonAsync($"/api/alerts/{id}", rule));
            Assert.True(status == HttpStatusCode.OK, $"{status} {body}");
            var now = await Stored(admin, id);
            return (now.TryGetProperty("traceSearch", out var search) ? search.ValueKind : JsonValueKind.Null, now.GetProperty("filter").GetString(), now.GetProperty("enabled").GetBoolean());
        }
        async Task CountTracesAgain() => Assert.Equal(JsonValueKind.Object, (await Put(r => { r["traceSearch"] = JsonSerializer.SerializeToNode(Search()); r["filter"] = ""; r["measure"] = null; r["groupBy"] = null; r["perGroup"] = false; })).Search);

        Assert.Equal((JsonValueKind.Object, Near, false), await Put(r => { r["enabled"] = false; r["threshold"] = 12; }));
        Assert.Equal((JsonValueKind.Null, Near, false), await Put(r => r["traceSearch"] = null));
        await CountTracesAgain();
        Assert.Equal((JsonValueKind.Null, "{ status = error }", false), await Put(r => r["filter"] = "{ status = error }"));
        await CountTracesAgain();
        Assert.Equal(JsonValueKind.Null, (await Put(r => r["measure"]!["kind"] = "p95")).Search);
        await CountTracesAgain();
        Assert.Equal(JsonValueKind.Null, (await Put(r => r["groupBy"] = new JsonArray("service"))).Search);
        await CountTracesAgain();
        Assert.Equal(JsonValueKind.Null, (await Put(r => r["perGroup"] = true)).Search);
        await CountTracesAgain();
        Assert.Equal(JsonValueKind.Null, (await Put(r => { r["source"] = "Log"; r["filter"] = "@l = 'Error'"; })).Search);
    }

    /// <summary>
    /// Who changes the search of a rule as it was read sends the query of the search before beside it. That is no filter of its
    /// own: the one of the new search takes its place.
    /// </summary>
    [Fact]
    public async Task A_search_that_changes_may_come_with_the_filter_of_the_one_before()
    {
        using var admin = Admin();
        string id = await Save(admin, new { name = "changed", source = "Trace", traceSearch = Search(), threshold = 10 });
        var rule = JsonNode.Parse((await Stored(admin, id)).GetRawText())!.AsObject();
        rule["traceSearch"]!["service"] = "billing";
        Assert.Equal(HttpStatusCode.OK, (await Answer(admin.PutAsJsonAsync($"/api/alerts/{id}", rule))).Status);

        var now = await Stored(admin, id);
        Assert.Equal(("billing", Near.Replace("checkout", "billing")),
            (now.GetProperty("traceSearch").GetProperty("service").GetString(), now.GetProperty("filter").GetString()));

        // That was the filter of the search before, and is none of this rule's any more.
        rule["traceSearch"]!["service"] = "shipping";
        Assert.Equal(HttpStatusCode.BadRequest, (await Answer(admin.PutAsJsonAsync($"/api/alerts/{id}", rule))).Status);
    }

    /// <summary>What is stored beside a search of every trace is an empty filter, and to send none is to send that one.</summary>
    [Fact]
    public async Task A_rule_on_every_trace_is_kept_by_one_that_sends_no_filter()
    {
        using var admin = Admin();
        string id = await Save(admin, new { name = "every", source = "Trace", traceSearch = new { }, threshold = 10 });
        foreach (Action<JsonObject> leave in new Action<JsonObject>[] { static r => r["filter"] = "", static r => r["filter"] = null, static r => r.Remove("filter") })
        {
            var rule = JsonNode.Parse((await Stored(admin, id)).GetRawText())!.AsObject();
            rule.Remove("traceSearch");
            leave(rule);
            Assert.Equal(HttpStatusCode.OK, (await Answer(admin.PutAsJsonAsync($"/api/alerts/{id}", rule))).Status);
            Assert.Equal(JsonValueKind.Object, (await Stored(admin, id)).GetProperty("traceSearch").ValueKind);
        }

        // On logs an empty filter is every event, and nothing is left of the search.
        var onLogs = JsonNode.Parse((await Stored(admin, id)).GetRawText())!.AsObject();
        onLogs.Remove("traceSearch");
        onLogs["source"] = "Log";
        Assert.Equal(HttpStatusCode.OK, (await Answer(admin.PutAsJsonAsync($"/api/alerts/{id}", onLogs))).Status);
        var now = await Stored(admin, id);
        Assert.Equal("Log", now.GetProperty("source").GetString());
        Assert.False(now.TryGetProperty("traceSearch", out var search) && search.ValueKind != JsonValueKind.Null);
    }

    /// <summary>Whatever JSON stands in its place, it is read, or refused as the part of the rule it is: it is no fault of the server.</summary>
    [Theory]
    [InlineData("[]",                                 false)]
    [InlineData("5",                                  false)]
    [InlineData("true",                               false)]
    [InlineData("""{"service":["checkout"]}""",       false)]
    [InlineData("""{"minDurationMs":1e400}""",        false)]
    [InlineData("""{"name":"\ud800"}""",              false)]
    [InlineData("""{"name":"pay","name":"refund"}""", true)]
    [InlineData("""{"minDurationMs":-0}""",           true)]
    [InlineData("""{"minDurationMs":"200"}""",        true)]    // as a threshold of the rule is
    [InlineData("""{"status":""}""",                  true)]
    public async Task Any_json_in_its_place_is_read_or_refused(string search, bool isRead)
    {
        using var admin = Admin();
        foreach (string path in new[] { "/api/alerts/validate", "/api/alerts/preview", "/api/alerts" })
        {
            using var rule = new StringContent($$"""{"name":"odd","source":"Trace","threshold":1,"windowSeconds":60,"traceSearch":{{search}}}""", Encoding.UTF8, "application/json");
            var (status, body) = await Answer(admin.PostAsync(path, rule));
            if (isRead) Assert.True(status is HttpStatusCode.OK or HttpStatusCode.Created, $"{path}: {status} {body}");
            else Assert.Equal((HttpStatusCode.BadRequest, "traceSearch"), (status, body.GetProperty("field").GetString()));
        }
    }

    /// <summary>One that this build refuses is turned off as it is, and a change of it is not taken.</summary>
    [Fact]
    public async Task A_stored_search_that_is_refused_now_can_still_be_turned_off()
    {
        using var admin = Admin();
        factory.Services.GetRequiredService<AlertRuleStore>().Upsert(new AlertRule
        {
            Id = "later", Name = "later", Source = AlertSource.Trace, TraceSearch = new AlertTraceSearch { Status = "Slow" }, Filter = "{ status = slow }", Measure = new AlertMeasure(),
        });
        var rule = JsonNode.Parse((await Stored(admin, "later")).GetRawText())!.AsObject();
        rule["enabled"] = false;
        Assert.Equal(HttpStatusCode.OK, (await Answer(admin.PutAsJsonAsync("/api/alerts/later", rule))).Status);
        Assert.Equal((false, "Slow"), ((await Stored(admin, "later")).GetProperty("enabled").GetBoolean(), (await Stored(admin, "later")).GetProperty("traceSearch").GetProperty("status").GetString()));
        rule["traceSearch"]!["name"] = "pay";
        Assert.Equal(HttpStatusCode.BadRequest, (await Answer(admin.PutAsJsonAsync("/api/alerts/later", rule))).Status);
    }

    [Fact]
    public async Task The_editor_is_told_that_traces_are_counted_and_how_many_there_are_at_least()
    {
        using var admin = Admin();
        var engine = factory.Services.GetRequiredService<TraceStorageEngine>();
        await engine.ColdLoadCompleted.WaitAsync(TimeSpan.FromSeconds(60));
        Seed(engine, 3);
        engine.FlushHotTier();
        engine.WaitForFlushForTest();
        Seed(engine, 2);
        object Rule(double threshold) => new { source = "Trace", traceSearch = new { service = "counted" }, threshold, windowSeconds = 300, range = "1h" };

        var (_, validated) = await Answer(admin.PostAsJsonAsync("/api/alerts/validate", Rule(4)));
        Assert.Equal((true, "traces"), (validated.GetProperty("ok").GetBoolean(), validated.GetProperty("road").GetString()));

        var (status, whole) = await Answer(admin.PostAsJsonAsync("/api/alerts/preview", Rule(4)));
        Assert.Equal((HttpStatusCode.OK, 5d, true, "traces"),
            (status, whole.GetProperty("value").GetDouble(), whole.GetProperty("wouldFire").GetBoolean(), whole.GetProperty("road").GetString()));
        Assert.False(whole.TryGetProperty("atLeast", out _) || whole.TryGetProperty("partial", out _) || whole.TryGetProperty("scanned", out _) || whole.TryGetProperty("groups", out _));
        Assert.Equal(5, whole.GetProperty("history").GetProperty("peak").GetDouble());

        // With no time for what the file has, those in memory are all that were counted.
        var evaluator = factory.Services.GetRequiredService<AlertEvaluator>();
        var budget    = evaluator.RuleEvaluationBudget;
        evaluator.RuleEvaluationBudget = TimeSpan.Zero;
        try
        {
            foreach (var (threshold, value, fires) in new[] { (4, (double?)null, false), (2, 2d, true) })
            {
                var (_, part) = await Answer(admin.PostAsJsonAsync("/api/alerts/preview", Rule(threshold)));
                Assert.Equal((value, fires, 2d, true, "its evaluation budget expired"),
                    (part.GetProperty("value").Deserialize<double?>(), part.GetProperty("wouldFire").GetBoolean(), part.GetProperty("atLeast").GetDouble(),
                     part.GetProperty("partial").GetBoolean(), part.GetProperty("partialReason").GetString()));
            }
        }
        finally { evaluator.RuleEvaluationBudget = budget; }
    }

    private static ulong _id = 90_000;

    private static void Seed(TraceStorageEngine engine, int count)
    {
        long start = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 60_000L) * 1_000_000L;
        for (int i = 0; i < count; i++)
        {
            ulong id = Interlocked.Increment(ref _id);
            Assert.True(engine.WriteSpan(new SpanIngestItem
            {
                TraceId = new TraceId(0, id), SpanId = new SpanId(id), StartTimeUnixNano = start - i * 1_000_000L, DurationNanos = 1_000_000L,
                Name = "GET /x", ServiceName = "counted", Kind = SpanKind.Server, Status = SpanStatusCode.Ok,
            }));
        }
    }
}
