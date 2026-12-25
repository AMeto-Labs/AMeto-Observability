using System.Buffers;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Ameto.Core;
using Ameto.Storage;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using LogLevel = Ameto.Core.LogLevel;

namespace Ameto.Integration.Tests;

/// <summary>
/// An event past its service's own term is in no answer from the moment the term runs out —
/// though the file still holds it until the pass that writes the file again, a day later. Here no
/// pass has taken it: the events are a day and a half old under a term of one day, which is past
/// the term and not yet a day past it, so the page of terms still counts them as stored.
/// </summary>
public sealed class ServiceTermsEndpointVeilTests : IClassFixture<AmetoWebAppFactory>
{
    private readonly AmetoWebAppFactory _factory;
    public ServiceTermsEndpointVeilTests(AmetoWebAppFactory factory) => _factory = factory;

    private const string Terms = "/api/retention/services";
    private const string Short = "svc-veil-short", Other = "svc-veil-other";
    private const int ShortEvents = 40, OtherEvents = 25;

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
    private static string Iso(DateTimeOffset t) => Uri.EscapeDataString(t.ToString("O"));

    private static byte[] Props(int i)
    {
        var buf = new ArrayBufferWriter<byte>(64);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(2);
        w.Write("n"); w.Write((long)i);
        w.Write("word"); w.Write("veil-" + i.ToString("D5", System.Globalization.CultureInfo.InvariantCulture));
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    private static void Write(StorageEngine storage, string service, int n, DateTimeOffset at, string template) =>
        Assert.True(storage.TryWrite(new LogEventHeader
        {
            Id                       = new Ameto.Core.EventId(0u, 7_300_000u + (uint)n).RawValue,
            TimestampUtcTicks        = at.UtcTicks,
            Level                    = LogLevel.Information,
            MessageTemplatePoolIndex = storage.TemplatePool.Intern(template),
            ServiceNamePoolIndex     = storage.TemplatePool.Intern(service),
        }, Props(n)));

    private static async Task<int> SearchAsync(HttpClient client, DateTimeOffset from, DateTimeOffset to, string? filter)
    {
        string url = $"/api/events?from={Iso(from)}&to={Iso(to)}&count=1000" + (filter is null ? "" : "&filter=" + Uri.EscapeDataString(filter));
        var list = await TestHelpers.CaptureSseAsync(client, url);
        Assert.Equal(HttpStatusCode.OK, list.Status);
        return list.Rows.Count;
    }

    /// <summary>The chart as the log page asks it: the stream, which counts a filter's matches too.</summary>
    private static async Task<long> ChartAsync(HttpClient client, DateTimeOffset from, DateTimeOffset to, string? filter)
    {
        string url = $"/api/events/counts/stream?from={Iso(from)}&to={Iso(to)}&bucket=900" + (filter is null ? "" : "&filter=" + Uri.EscapeDataString(filter));
        var sse = await TestHelpers.CaptureSseAsync(client, url);
        Assert.Equal(HttpStatusCode.OK, sse.Status);
        return sse.Rows[^1].GetProperty("total").GetInt64();
    }

    /// <summary>The chart as the dashboards ask it: everything, or one service.</summary>
    private static async Task<long> CountsAsync(HttpClient client, DateTimeOffset from, DateTimeOffset to, string? service)
    {
        string url = $"/api/events/counts?from={Iso(from)}&to={Iso(to)}&bucket=900" + (service is null ? "" : "&service=" + service);
        return (await client.GetFromJsonAsync<JsonElement>(url)).GetProperty("total").GetInt64();
    }

    private static async Task<(long Total, string?[] Templates)> GroupsAsync(HttpClient client, DateTimeOffset from, DateTimeOffset to)
    {
        var answer = await client.GetFromJsonAsync<JsonElement>($"/api/events/groups?from={Iso(from)}&to={Iso(to)}");
        return (answer.GetProperty("total").GetInt64(),
                [.. answer.GetProperty("rows").EnumerateArray().Select(static r => r.GetProperty("template").GetString())]);
    }

    [Fact]
    public async Task An_event_past_its_services_term_is_in_no_answer_though_its_file_still_holds_it()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, "admin");
        var storage = _factory.Services.GetRequiredService<StorageEngine>();
        var at   = DateTimeOffset.UtcNow.AddHours(-36);
        var from = at.AddMinutes(-20);
        var to   = at.AddHours(1);
        try
        {
            for (int i = 0; i < ShortEvents; i++) Write(storage, Short, i, at.AddSeconds(i), "veil short {n}");
            for (int i = 0; i < OtherEvents; i++) Write(storage, Other, 1_000 + i, at.AddSeconds(i), "veil other {n}");
            await storage.FlushHotTierAsync();
            Assert.Equal(ShortEvents + OtherEvents, await SearchAsync(client, from, to, null));

            var saved = await client.PutAsync(Terms, Json($$"""{"services":[{"service":"{{Short}}","informationDays":1}]}"""));
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

            // No pass has taken them from the file: the page of terms counts them as stored —
            Assert.Equal(ShortEvents, (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("services")[0].GetProperty("storedEvents").GetInt64());

            // — and no answer has them. The search:
            Assert.Equal(0, await SearchAsync(client, from, to, $"@service = '{Short}'"));
            Assert.Equal(OtherEvents, await SearchAsync(client, from, to, null));
            // the chart, of everything, of a filter and of the service:
            Assert.Equal(OtherEvents, await ChartAsync(client, from, to, null));
            Assert.Equal(0, await ChartAsync(client, from, to, $"@service = '{Short}'"));
            Assert.Equal(OtherEvents, await ChartAsync(client, from, to, "n >= 0"));
            Assert.Equal(OtherEvents, await CountsAsync(client, from, to, null));
            Assert.Equal(0, await CountsAsync(client, from, to, Short));
            // the groups:
            var groups = await GroupsAsync(client, from, to);
            Assert.Equal(OtherEvents, groups.Total);
            Assert.Equal(["veil other {n}"], groups.Templates);

            // Still stored, after all those reads.
            Assert.Equal(ShortEvents, (await client.GetFromJsonAsync<JsonElement>(Terms)).GetProperty("services")[0].GetProperty("storedEvents").GetInt64());

            // Hidden, not removed: with the term taken away they are answered again.
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsync(Terms, Json("""{"services":[]}"""))).StatusCode);
            Assert.Equal(ShortEvents + OtherEvents, await SearchAsync(client, from, to, null));
            Assert.Equal(ShortEvents, await ChartAsync(client, from, to, $"@service = '{Short}'"));
            Assert.Equal(ShortEvents + OtherEvents, (await GroupsAsync(client, from, to)).Total);
        }
        finally { await client.PutAsync(Terms, Json("""{"services":[]}""")); }
    }

    /// <summary>
    /// The pass that takes the events out writes the file again with its indexes — the server's
    /// own, which the storage tests' engine does not have. What is left is found by them as before:
    /// by a number, by a piece of a text, by the service, and counted by the chart.
    /// </summary>
    [Fact]
    public async Task A_file_written_again_for_a_term_is_searched_by_its_indexes_as_before()
    {
        const string gone = "svc-veil-rewritten", stays = "svc-veil-stays";
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, "admin");
        var storage = _factory.Services.GetRequiredService<StorageEngine>();
        var at   = DateTimeOffset.UtcNow.AddHours(-80);   // past a term of one day by more than the day a rewrite waits
        var from = at.AddMinutes(-20);
        var to   = at.AddHours(1);
        try
        {
            for (int i = 0; i < ShortEvents; i++) Write(storage, gone, 2_000 + i, at.AddSeconds(i), "veil rewritten {n}");
            for (int i = 0; i < OtherEvents; i++) Write(storage, stays, 3_000 + i, at.AddSeconds(i), "veil stays {n}");
            await storage.FlushHotTierAsync();
            Assert.Equal(1, await SearchAsync(client, from, to, "n = 3007"));
            Assert.Equal(1, await SearchAsync(client, from, to, "n = 2007"));

            var saved = await client.PutAsync(Terms, Json($$"""{"services":[{"service":"{{gone}}","informationDays":1}]}"""));
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

            var pass = await storage.EnforceServiceTermsAsync();
            Assert.True(pass.RewrittenFiles >= 1, $"rewritten {pass.RewrittenFiles}, put off {pass.PutOff}");
            Assert.True(pass.RemovedEvents >= ShortEvents, $"removed {pass.RemovedEvents}");
            Assert.Equal(0, (await client.GetFromJsonAsync<JsonElement>(Terms)).GetProperty("services")[0].GetProperty("storedEvents").GetInt64());

            // What stays, by each road a search takes to it.
            Assert.Equal(OtherEvents, await SearchAsync(client, from, to, null));
            Assert.Equal(OtherEvents, await SearchAsync(client, from, to, $"@service = '{stays}'"));
            Assert.Equal(1, await SearchAsync(client, from, to, "n = 3007"));
            Assert.Equal(1, await SearchAsync(client, from, to, "word like '%il-03012'"));
            Assert.Equal(10, await SearchAsync(client, from, to, "word like 'veil-0301%'"));
            Assert.Equal(OtherEvents, await ChartAsync(client, from, to, "n >= 0"));
            Assert.Equal(OtherEvents, await CountsAsync(client, from, to, null));
            // What went, by the same roads.
            Assert.Equal(0, await SearchAsync(client, from, to, $"@service = '{gone}'"));
            Assert.Equal(0, await SearchAsync(client, from, to, "n = 2007"));
            Assert.Equal(0, await SearchAsync(client, from, to, "word like 'veil-0200%'"));

            // With the term taken away nothing comes back: removed, not hidden.
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsync(Terms, Json("""{"services":[]}"""))).StatusCode);
            Assert.Equal(OtherEvents, await SearchAsync(client, from, to, null));
        }
        finally { await client.PutAsync(Terms, Json("""{"services":[]}""")); }
    }
}
