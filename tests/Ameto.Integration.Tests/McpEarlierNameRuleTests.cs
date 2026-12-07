using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Mcp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Integration.Tests;

/// <summary>
/// A rule on <c>@name</c> an earlier build wrote — there the path of a log property — edited through
/// the rules API of a host started on that build's database. Settings sends a rule back as
/// <c>GET</c> gave it: that must be neither refused nor read as a choice that opens the log property
/// the rule hid. A host of its own: it starts on the earlier build's tables.
/// </summary>
public sealed class McpEarlierNameRuleTests(McpEarlierNameRuleTests.Host host) : IClassFixture<McpEarlierNameRuleTests.Host>
{
    /// <summary>A host whose data directory holds the AI section's tables as the earlier build left them before it starts.</summary>
    public sealed class Host : AmetoWebAppFactory
    {
        public string DataDirectory { get; private set; } = "";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            DataDirectory = builder.GetSetting("Ameto:DataDirectory")!;
            McpEarlierBuild.Write(DataDirectory);
            // And a keep on @name, which that build read as a keep for the log property of that name.
            McpEarlierBuild.Execute(DataDirectory,
                "INSERT INTO mcp_mask_rules (id, field, services, action, created_at) VALUES ('r-name-keep', '@name', '[\"kiosk\"]', @action, @at)",
                ("@action", (int)MaskAction.Keep), ("@at", McpEarlierBuild.Now));
        }
    }

    private static string[] Signals(JsonElement rule) =>
        [.. rule.GetProperty("signals").EnumerateArray().Select(static s => s.GetString()!)];

    private static async Task<JsonElement> RuleAsync(HttpClient admin, string id) =>
        (await admin.GetFromJsonAsync<JsonElement>("/api/mcp/rules")).EnumerateArray().Single(r => r.GetProperty("id").GetString() == id);

    private static async Task<JsonElement> PutAsync(HttpClient admin, string id, object body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var put = await admin.PutAsJsonAsync($"/api/mcp/rules/{id}", body);
        Assert.Equal(expected, put.StatusCode);
        return await put.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task ARuleOnNameAnEarlierBuildWrote_SentBackWithTheSignalsGetGaveIt_IsSavedAsOneSentWithout()
    {
        using var admin = await host.CreateReadyClientAsync();
        var store = host.Services.GetRequiredService<McpStore>();
        bool HidesTheLogProperty() => store.Current.Policy(McpMaskingMode.Standard, McpSignals.Logs).HidesField("@name", []);
        bool HidesTheSpanName()    => store.Current.Policy(McpMaskingMode.Standard, McpSignals.Traces).HidesField(McpMaskRule.SpanName, []);
        bool TheEarlierBuildReads(MaskAction action, string id = "r-name") =>
            McpEarlierBuild.Rules(host.DataDirectory).Any(r => r.Id == id && r.Field == "@name" && r.Action == action);

        // As GET gives it: a hash, so for every signal, as every rule that build wrote is read.
        var got = await RuleAsync(admin, "r-name");
        Assert.Equal("hash", got.GetProperty("action").GetString());
        Assert.Equal(["logs", "traces", "metrics"], Signals(got));
        Assert.True(HidesTheLogProperty());

        // Sent back as it came, the whole body: no change. The same rule, the log property still
        // hidden, and the earlier build still reads it.
        Assert.Equal(got.GetRawText(), (await PutAsync(admin, "r-name", got)).GetRawText());
        Assert.Equal(got.GetRawText(), (await RuleAsync(admin, "r-name")).GetRawText());
        Assert.True(HidesTheLogProperty());
        Assert.True(HidesTheSpanName());
        Assert.True(TheEarlierBuildReads(MaskAction.Hash));

        // Another action that hides, with the signals GET gave: still no choice of signals. Saved as
        // a PUT without them is — the span's name and the log property both hidden.
        var removed = await PutAsync(admin, "r-name", new { field = "@name", action = "remove", services = Array.Empty<string>(), signals = Signals(got) });
        Assert.Equal("remove", removed.GetProperty("action").GetString());
        Assert.Equal(["logs", "traces"], Signals(removed));
        Assert.True(HidesTheLogProperty());
        Assert.True(HidesTheSpanName());
        Assert.True(TheEarlierBuildReads(MaskAction.Remove));

        // And sent back as GET now gives it, it stays so.
        var gotRemoved = await RuleAsync(admin, "r-name");
        Assert.Equal(removed.GetRawText(), gotRemoved.GetRawText());
        Assert.Equal(removed.GetRawText(), (await PutAsync(admin, "r-name", gotRemoved)).GetRawText());
        Assert.True(HidesTheLogProperty());

        // A keep that build wrote is a keep for its log property: sent back, it stays one — not one
        // that shows a span's name in Strict mode — and the earlier build still reads it.
        var keep = await RuleAsync(admin, "r-name-keep");
        Assert.Equal(["logs"], Signals(keep));
        Assert.Equal(keep.GetRawText(), (await PutAsync(admin, "r-name-keep", keep)).GetRawText());
        Assert.True(TheEarlierBuildReads(MaskAction.Keep, "r-name-keep"));

        // Signals that are neither the saved ones nor traces are refused, as for any rule on @name…
        var forLogs = await PutAsync(admin, "r-name", new { field = "@name", action = "remove", signals = new[] { "logs" } }, HttpStatusCode.BadRequest);
        Assert.Contains("applies to traces only", forLogs.GetProperty("error").GetString());
        Assert.Equal(gotRemoved.GetRawText(), (await RuleAsync(admin, "r-name")).GetRawText());

        // …and traces are a choice: the rule is then one for the span's name alone, the log property
        // is no longer hidden by it, and the signals it had are no longer its own to send back.
        Assert.Equal(["traces"], Signals(await PutAsync(admin, "r-name", new { field = "@name", action = "remove", signals = new[] { "traces" } })));
        Assert.False(HidesTheLogProperty());
        Assert.True(HidesTheSpanName());
        Assert.False(TheEarlierBuildReads(MaskAction.Remove));
        await PutAsync(admin, "r-name", gotRemoved, HttpStatusCode.BadRequest);

        // With nothing else on that log property now, the keep sent back above is seen to keep it.
        Assert.True(store.Current.Policy(McpMaskingMode.Strict, McpSignals.Logs).KeepsEverywhere("@name", ["kiosk"]));
    }
}
