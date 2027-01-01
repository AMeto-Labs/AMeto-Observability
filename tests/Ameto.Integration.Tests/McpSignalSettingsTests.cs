using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Tracing;

namespace Ameto.Integration.Tests;

/// <summary>
/// The settings API of signals: what the overview says of each tool, the signals a rule is given
/// or names, the packs of rules, and the preview of a span. A host of its own: the packs and the
/// rules here change what every profile of the host is shown.
/// </summary>
public sealed class McpSignalSettingsTests(McpSignalSettingsTests.Host host) : IClassFixture<McpSignalSettingsTests.Host>
{
    public sealed class Host : AmetoWebAppFactory;

    private static string[] Signals(JsonElement rule) =>
        [.. rule.GetProperty("signals").EnumerateArray().Select(static s => s.GetString()!)];

    private static async Task<JsonElement> PostRuleAsync(HttpClient admin, object rule, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await admin.PostAsJsonAsync("/api/mcp/rules", rule);
        Assert.Equal(expected, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task TheOverview_NamesTheSignalsKept_AndTheSignalOfEachTool()
    {
        var admin = host.CreateClient();
        var overview = await admin.GetFromJsonAsync<JsonElement>("/api/mcp");
        Assert.Equal(["logs", "traces", "metrics"], overview.GetProperty("signals").EnumerateArray().Select(static s => s.GetString()));

        var tools = overview.GetProperty("tools").EnumerateArray().ToDictionary(static t => t.GetProperty("name").GetString()!);
        foreach (string name in (string[])["logs_overview", "logs_search", "logs_aggregate", "logs_query", "logs_context", "logs_fields"])
        {
            Assert.Equal("logs", tools[name].GetProperty("signal").GetString());
            Assert.True(tools[name].GetProperty("defaultOn").GetBoolean());
            Assert.True(tools[name].GetProperty("available").GetBoolean());
        }
        foreach (string name in McpTraceTesting.TraceTools)
        {
            Assert.Equal("traces", tools[name].GetProperty("signal").GetString());
            // Each profile's own choice: a new profile is not given them.
            Assert.False(tools[name].GetProperty("defaultOn").GetBoolean());
            Assert.True(tools[name].GetProperty("available").GetBoolean());
        }
    }

    [Fact]
    public async Task ARule_GetsTheSignalsItNames_OrThoseOfItsKind()
    {
        var admin = host.CreateClient();

        // Named by none: a rule that hides applies to every signal — on the span's name as on any
        // field — a keep to logs alone, and a keep on the span's name to traces alone.
        string[] mine = ["settings-svc"];
        Assert.Equal(["logs", "traces", "metrics"], Signals(await PostRuleAsync(admin, new { field = "settings.secret", action = "hash" })));
        Assert.Equal(["logs"],                       Signals(await PostRuleAsync(admin, new { field = "settings.kept", action = "keep" })));
        Assert.Equal(["logs", "traces", "metrics"], Signals(await PostRuleAsync(admin, new { field = "@name", action = "keepLast4", services = mine })));
        Assert.Equal(["traces"],                     Signals(await PostRuleAsync(admin, new { field = "@name", action = "keep", services = mine })));

        var forTraces = await PostRuleAsync(admin, new { field = "settings.traced", action = "keep", signals = new[] { "traces", "metrics" } });
        Assert.Equal(["traces", "metrics"], Signals(forTraces));

        // What is not a signal and no signal at all are refused, each saying why. A rule on the
        // span's name applies to the signals it names, as any rule does.
        var unknown = await PostRuleAsync(admin, new { field = "settings.x", action = "hash", signals = new[] { "sounds" } }, HttpStatusCode.BadRequest);
        Assert.Contains("'sounds' is not a signal", unknown.GetProperty("error").GetString());
        await PostRuleAsync(admin, new { field = "settings.x", action = "hash", signals = Array.Empty<string>() }, HttpStatusCode.BadRequest);
        Assert.Equal(["logs"],           Signals(await PostRuleAsync(admin, new { field = "@name", action = "hash", services = mine, signals = new[] { "logs" } })));
        Assert.Equal(["logs", "traces"], Signals(await PostRuleAsync(admin, new { field = "@name", action = "keep", services = mine, signals = new[] { "logs", "traces" } })));
        Assert.Equal(["metrics"],        Signals(await PostRuleAsync(admin, new { field = "@NAME", action = "remove", services = mine, signals = new[] { "metrics" } })));

        // A PUT without signals keeps the rule's own while its action stays — a keep for traces
        // saved again must not become a keep for logs — and gives those of the new kind when the
        // action changes.
        string id = forTraces.GetProperty("id").GetString()!;
        async Task<string[]> PutAsync(object rule)
        {
            using var put = await admin.PutAsJsonAsync($"/api/mcp/rules/{id}", rule);
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            return Signals(await put.Content.ReadFromJsonAsync<JsonElement>());
        }
        Assert.Equal(["traces", "metrics"],         await PutAsync(new { field = "settings.traced", action = "keep" }));
        Assert.Equal(["traces", "metrics"],         await PutAsync(new { field = "settings.traced.renamed", action = "keep" }));
        Assert.Equal(["logs", "traces", "metrics"], await PutAsync(new { field = "settings.traced", action = "hash" }));
        Assert.Equal(["logs"],                       await PutAsync(new { field = "settings.traced", action = "keep" }));

        // Moved onto the span's name with signals, it takes them, as any rule does; and while it
        // stays there, a PUT without them keeps them.
        Assert.Equal(["logs"], await PutAsync(new { field = "@name", action = "keep", services = mine, signals = new[] { "logs" } }));
        Assert.Equal(["logs"], await PutAsync(new { field = "@name", action = "keep", services = mine }));

        Assert.Equal(["traces"],                     await PutAsync(new { field = "settings.traced", action = "keep", signals = new[] { "traces" } }));
        Assert.Equal(["traces"],                     await PutAsync(new { field = "settings.traced", action = "keep" }));

        // A keep that moves onto the span's name or off it without them takes those of a keep on
        // its new field — traces there, logs anywhere else: what it showed where it was says
        // nothing of what it should show there.
        Assert.Equal(["traces"], await PutAsync(new { field = "@name", action = "keep", services = mine }));
        Assert.Equal(["logs"],   await PutAsync(new { field = "settings.traced", action = "keep" }));
        Assert.Equal(["traces"], await PutAsync(new { field = "@name", action = "keep", services = mine }));
        Assert.Equal(["traces"], await PutAsync(new { field = "settings.traced", action = "keep", signals = new[] { "traces" } }));

        var listed = (await admin.GetFromJsonAsync<JsonElement>("/api/mcp/rules")).EnumerateArray()
                                                                                .Single(r => r.GetProperty("id").GetString() == id);
        Assert.Equal(["traces"], Signals(listed));
    }

    [Fact]
    public async Task APack_IsListedWithWhatItWouldAdd_AndAddsOnlyThat()
    {
        var admin = host.CreateClient();
        Dictionary<string, JsonElement> packs = (await admin.GetFromJsonAsync<JsonElement>("/api/mcp/rules/packs"))
            .EnumerateArray().ToDictionary(static p => p.GetProperty("id").GetString()!);

        // A new installation starts with the personal-data pack: nothing of it is missing.
        var personal = packs["otel-personal-data"];
        Assert.Empty(personal.GetProperty("missing").EnumerateArray());
        Assert.Equal("hash", personal.GetProperty("action").GetString());
        Assert.Equal(["logs", "traces", "metrics"], Signals(personal));

        // The other is added by its button alone, then once: the second press adds nothing.
        var shown = packs["otel-shown-in-strict"];
        string[] fields = [.. shown.GetProperty("fields").EnumerateArray().Select(static f => f.GetString()!)];
        Assert.Equal(fields, shown.GetProperty("missing").EnumerateArray().Select(static f => f.GetString()!));
        Assert.Equal(["traces", "metrics"], Signals(shown));

        using (var first = await admin.PostAsync("/api/mcp/rules/packs/otel-shown-in-strict", null))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var added = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("added").EnumerateArray().ToList();
            Assert.Equal(fields.Length, added.Count);
            Assert.All(added, static r =>
            {
                Assert.Equal("keep", r.GetProperty("action").GetString());
                Assert.Equal(["traces", "metrics"], Signals(r));
            });
        }
        using (var second = await admin.PostAsync("/api/mcp/rules/packs/otel-shown-in-strict", null))
            Assert.Empty((await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("added").EnumerateArray());

        var again = (await admin.GetFromJsonAsync<JsonElement>("/api/mcp/rules/packs")).EnumerateArray()
                                                                                       .Single(static p => p.GetProperty("id").GetString() == "otel-shown-in-strict");
        Assert.Empty(again.GetProperty("missing").EnumerateArray());

        using var none = await admin.PostAsync("/api/mcp/rules/packs/no-such-pack", null);
        Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
    }

    [Fact]
    public async Task ThePreviewOfASpan_ShowsEachValueStoredAndSent_AndWhatHidIt()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        string accountRule = (await PostRuleAsync(admin, new { field = "preview.account", action = "hash", services = new[] { service } }))
                            .GetProperty("id").GetString()!;
        string nameRule = (await PostRuleAsync(admin, new { field = "@name", action = "hash", services = new[] { service } }))
                          .GetProperty("id").GetString()!;

        var trace = McpTraceTesting.NewTraceId();
        var span  = McpTraceTesting.NewSpanId();
        McpTraceTesting.Write(host, new McpTraceTesting.Span(trace, span, service, "GET /invoice/42", McpTraceTesting.Ago(TimeSpan.FromMinutes(2)))
        {
            Kind = SpanKind.Client, Status = SpanStatusCode.Error, Duration = 37 * McpTraceTesting.Ms,
            Attributes = [("preview.account", "acct-77-value"), ("preview.contact", "anna@example.com"), ("preview.plain", "plain-value"),
                          ("preview.count", 7L), ("preview.password", "hunter2")],
        });
        // A new installation's own rule: *Password* is removed, for every signal.
        string passwordRule = (await admin.GetFromJsonAsync<JsonElement>("/api/mcp/rules")).EnumerateArray()
            .Single(static r => r.GetProperty("field").GetString() == "*Password*").GetProperty("id").GetString()!;

        async Task<JsonElement> Preview(object body)
        {
            using var response = await admin.PostAsJsonAsync("/api/mcp/preview", body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        static JsonElement Attribute(JsonElement preview, string key) =>
            preview.GetProperty("attributes").EnumerateArray().Single(a => a.GetProperty("key").GetString() == key);
        static string[] By(JsonElement element) => [.. element.GetProperty("by").EnumerateArray().Select(static b => b.GetString()!)];
        var stored = (await admin.GetFromJsonAsync<JsonElement>($"/api/traces/{trace}")).EnumerateArray()
                                                                                    .Single(s => s.GetProperty("spanId").GetString() == span.ToString());

        // Found by a TraceQL query, as Settings asks it; and by its ids.
        foreach (object body in (object[])[
                     new { signal = "traces", query = $"service = \"{service}\" && .preview.plain = \"plain-value\"" },
                     new { signal = "traces", trace = trace.ToString(), span = span.ToString() }])
        {
            var preview = await Preview(body);
            Assert.True(preview.GetProperty("found").GetBoolean(), preview.ToString());
            Assert.False(preview.GetProperty("partial").GetBoolean(), preview.ToString());
            Assert.Equal(trace.ToString(), preview.GetProperty("traceId").GetString());
            Assert.Equal(span.ToString(), preview.GetProperty("spanId").GetString());

            // What tells the span apart in its trace while its name is hidden, as the traces API gives it.
            Assert.Equal("Client", preview.GetProperty("kind").GetString());
            Assert.Equal(37 * McpTraceTesting.Ms, preview.GetProperty("durationNanos").GetInt64());
            foreach (string field in (string[])["startTimeUnixNano", "durationNanos", "kind", "status"])
                Assert.Equal(stored.GetProperty(field).GetRawText(), preview.GetProperty(field).GetRawText());

            var name = preview.GetProperty("name");
            Assert.Equal("GET /invoice/42", name.GetProperty("stored").GetString());
            Assert.Matches(McpTesting.Token, name.GetProperty("sent").GetString()!);
            Assert.Equal(["rule:" + nameRule], By(name));

            var account = Attribute(preview, "preview.account");
            Assert.Equal("acct-77-value", account.GetProperty("stored").GetString());
            Assert.Matches(McpTesting.Token, account.GetProperty("sent").GetString()!);
            Assert.Equal(["rule:" + accountRule], By(account));

            var contact = Attribute(preview, "preview.contact");
            Assert.DoesNotContain("anna@example.com", contact.GetProperty("sent").GetString());
            Assert.Equal(["detector:email"], By(contact));

            var plain = Attribute(preview, "preview.plain");
            Assert.Equal("plain-value", plain.GetProperty("sent").GetString());
            Assert.Empty(By(plain));
            Assert.Equal("7", Attribute(preview, "preview.count").GetProperty("stored").GetString());

            // Left out of an answer: no name, no value, and the rule that removed it.
            var password = Attribute(preview, "preview.password");
            Assert.Equal("hunter2", password.GetProperty("stored").GetString());
            Assert.Equal(JsonValueKind.Null, password.GetProperty("name").ValueKind);
            Assert.Equal(JsonValueKind.Null, password.GetProperty("sent").ValueKind);
            Assert.Equal(["rule:" + passwordRule], By(password));
        }

        // Strict: every value not kept for traces is hidden, and said to be hidden by it.
        var strict = await Preview(new { signal = "traces", mode = "strict", trace = trace.ToString(), span = span.ToString() });
        Assert.Equal(["strict"], By(Attribute(strict, "preview.plain")));
        Assert.Matches(McpTesting.Token, Attribute(strict, "preview.plain").GetProperty("sent").GetString()!);

        // As a profile that does not see the service: no span.
        var (other, _) = await McpTraceTesting.ProfileAsync(admin, "preview elsewhere", ["preview-other-" + service]);
        var unseen = await Preview(new { signal = "traces", profileId = other, trace = trace.ToString() });
        Assert.False(unseen.GetProperty("found").GetBoolean());
        Assert.False(unseen.GetProperty("partial").GetBoolean(), unseen.ToString());

        using var metrics = await admin.PostAsJsonAsync("/api/mcp/preview", new { signal = "metrics" });
        Assert.Equal(HttpStatusCode.BadRequest, metrics.StatusCode);

        // A query that does not parse: refused in the parser's own words, as Settings shows them.
        using var unparsable = await admin.PostAsJsonAsync("/api/mcp/preview", new { signal = "traces", query = "{ duration > \"2s\" }" });
        Assert.Equal(HttpStatusCode.BadRequest, unparsable.StatusCode);
        var refusal = await unparsable.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Invalid TraceQL: duration requires a number or duration literal", refusal.GetProperty("error").GetString());
        Assert.Equal("query", refusal.GetProperty("field").GetString());
    }

    [Fact]
    public async Task ThePreviewOfASpanByQuery_ReadsTheDayPageByPage_SoNewerSpansDoNotHideIt()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string one = McpTesting.NewService(), two = McpTesting.NewService();
        string marker = "deep-" + Guid.NewGuid().ToString("N")[..8];
        var trace = McpTraceTesting.NewTraceId();
        var span  = McpTraceTesting.NewSpanId();
        long at   = McpTraceTesting.Ago(TimeSpan.FromMinutes(30));
        McpTraceTesting.Write(host, new McpTraceTesting.Span(trace, span, two, "deep", at) { Attributes = [("deep.marker", marker)] });

        // More newer spans than one page of the search reads (2 000), none of them a match: a page
        // ends without a row, and only a page below it reaches the span.
        var newer = new McpTraceTesting.Span[2_100];
        for (int i = 0; i < newer.Length; i++)
            newer[i] = new(McpTraceTesting.NewTraceId(), McpTraceTesting.NewSpanId(), i % 2 == 0 ? one : two, "newer", at + (i + 1) * McpTraceTesting.Ms)
            {
                Attributes = [("newer.index", (long)i)],
            };
        McpTraceTesting.Write(host, newer);

        async Task<JsonElement> Preview(object body)
        {
            using var response = await admin.PostAsJsonAsync("/api/mcp/preview", body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        // No service named: the store has no index to read an attribute of its newest spans by.
        var byAttribute = await Preview(new { signal = "traces", query = $".deep.marker = \"{marker}\"" });
        Assert.True(byAttribute.GetProperty("found").GetBoolean(), byAttribute.ToString());
        Assert.False(byAttribute.GetProperty("partial").GetBoolean(), byAttribute.ToString());
        Assert.Equal(span.ToString(), byAttribute.GetProperty("spanId").GetString());

        // As a profile of two services: its scope is an OR of the two, which no index answers either.
        var (profileId, _) = await McpTraceTesting.ProfileAsync(admin, "preview of two", [one, two]);
        var asProfile = await Preview(new { signal = "traces", profileId, query = ".deep.marker != nil" });
        Assert.True(asProfile.GetProperty("found").GetBoolean(), asProfile.ToString());
        Assert.Equal(span.ToString(), asProfile.GetProperty("spanId").GetString());

        // A filter no span meets reads the day out: not found, and known not to be there.
        var none = await Preview(new { signal = "traces", query = $".deep.marker = \"absent-{marker}\"" });
        Assert.False(none.GetProperty("found").GetBoolean(), none.ToString());
        Assert.False(none.GetProperty("partial").GetBoolean(), none.ToString());
    }
}
