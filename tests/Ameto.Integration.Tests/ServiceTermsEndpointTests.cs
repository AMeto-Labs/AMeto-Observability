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
/// <c>/api/retention/services</c>: only an administrator reads the terms of services and what each
/// has stored, and only they save the table, since a shorter term removes stored events for good; a
/// table with a cell no term can have is refused whole, with the cell's path.
/// </summary>
public sealed class ServiceTermsEndpointTests : IClassFixture<AmetoWebAppFactory>
{
    private readonly AmetoWebAppFactory _factory;
    public ServiceTermsEndpointTests(AmetoWebAppFactory factory) => _factory = factory;

    private const string Url = "/api/retention/services";

    private HttpClient ClientAs(string role)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, role);
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> ClearAsync(HttpClient admin) => admin.PutAsync(Url, Json("""{"services":[]}"""));

    [Theory]
    [InlineData("viewer")]
    [InlineData("manager")]
    public async Task Only_an_administrator_reads_the_table_or_saves_it(string role)
    {
        var other = ClientAs(role);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(Url)).StatusCode);
        var refused = await other.PutAsync(Url, Json("""{"services":[{"service":"gateway","debugDays":1}]}"""));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        var read = await ClientAs("admin").GetFromJsonAsync<JsonElement>(Url);
        Assert.False(read.GetProperty("unreadable").GetBoolean());
        Assert.Equal(0, read.GetProperty("services").GetArrayLength());
    }

    [Theory]
    [InlineData("""{"services":[{"service":"gateway","warningDay":7}]}""")]                     // a cell misspelt
    [InlineData("""{"services":[],"service":[{"service":"gateway","debugDays":1}]}""")]         // the table misspelt, beside an empty one
    public async Task A_field_the_table_does_not_have_is_refused_and_nothing_is_saved(string body)
    {
        var admin = ClientAs("admin");
        try
        {
            Assert.True((await admin.PutAsync(Url, Json("""{"services":[{"service":"billing","errorDays":30}]}"""))).IsSuccessStatusCode);

            // Read as an empty cell, it would have put the level's term where another was meant.
            var refused = await admin.PutAsync(Url, Json(body));

            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var kept = Assert.Single((await admin.GetFromJsonAsync<JsonElement>(Url)).GetProperty("services").EnumerateArray());
            Assert.Equal("billing", kept.GetProperty("service").GetString());
        }
        finally { await ClearAsync(admin); }
    }

    [Fact]
    public async Task An_administrator_saves_the_table_and_it_is_read_back_in_its_order()
    {
        var admin = ClientAs("admin");
        try
        {
            var resp = await admin.PutAsync(Url, Json("""
                {"services":[
                  {"service":"payments-api","informationDays":365,"warningDays":300,"errorDays":400,"fatalDays":36500},
                  {"service":"gateway","verboseDays":1,"debugDays":2,"informationDays":7},
                  {"service":"listed-with-nothing"}
                ]}
                """));

            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var saved = await resp.Content.ReadFromJsonAsync<JsonElement>();
            var read  = await admin.GetFromJsonAsync<JsonElement>(Url);
            foreach (var answer in new[] { saved, read })
            {
                Assert.False(answer.GetProperty("unreadable").GetBoolean());
                var rows = answer.GetProperty("services");
                Assert.Equal(3, rows.GetArrayLength());

                Assert.Equal("payments-api", rows[0].GetProperty("service").GetString());
                Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("verboseDays").ValueKind);
                Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("debugDays").ValueKind);
                Assert.Equal(365, rows[0].GetProperty("informationDays").GetInt32());
                Assert.Equal(300, rows[0].GetProperty("warningDays").GetInt32());
                Assert.Equal(400, rows[0].GetProperty("errorDays").GetInt32());
                Assert.Equal(36500, rows[0].GetProperty("fatalDays").GetInt32());

                Assert.Equal("gateway", rows[1].GetProperty("service").GetString());
                Assert.Equal(1, rows[1].GetProperty("verboseDays").GetInt32());
                Assert.Equal(2, rows[1].GetProperty("debugDays").GetInt32());
                Assert.Equal(7, rows[1].GetProperty("informationDays").GetInt32());
                Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("warningDays").ValueKind);
                Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("errorDays").ValueKind);
                Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("fatalDays").ValueKind);

                Assert.Equal("listed-with-nothing", rows[2].GetProperty("service").GetString());
                Assert.Equal(0, rows[2].GetProperty("storedEvents").GetInt64());
                Assert.Equal(JsonValueKind.Null, rows[2].GetProperty("oldestEvent").ValueKind);
            }

            // What was saved is what the store's passes go by: the engine reads the same table.
            var inForce = _factory.Services.GetRequiredService<StorageEngine>().ServiceTermsStore!.Get();
            Assert.Equal(7, inForce.OwnDays("gateway", LogLevel.Information));
            Assert.Equal(400, inForce.OwnDays("payments-api", LogLevel.Error));
            Assert.Null(inForce.OwnDays("gateway", LogLevel.Error));

            // A save replaces the table, it does not add to it.
            await admin.PutAsync(Url, Json("""{"services":[{"service":"gateway","debugDays":2}]}"""));
            var replaced = (await admin.GetFromJsonAsync<JsonElement>(Url)).GetProperty("services");
            Assert.Equal(1, replaced.GetArrayLength());
            Assert.Equal(2, replaced[0].GetProperty("debugDays").GetInt32());
            Assert.Equal(JsonValueKind.Null, replaced[0].GetProperty("informationDays").ValueKind);
        }
        finally { await ClearAsync(admin); }
    }

    [Fact]
    public async Task What_a_listed_service_has_in_files_is_answered_with_its_oldest_event()
    {
        var admin   = ClientAs("admin");
        var storage = _factory.Services.GetRequiredService<StorageEngine>();
        var oldest  = DateTimeOffset.UtcNow.AddHours(-30);
        const string service = "svc-terms-stored";
        try
        {
            for (int i = 0; i < 25; i++)
                Assert.True(storage.TryWrite(new LogEventHeader
                {
                    Id                       = new Ameto.Core.EventId(0u, 7_100_000u + (uint)i).RawValue,
                    TimestampUtcTicks        = oldest.AddMinutes(i).UtcTicks,
                    Level                    = LogLevel.Warning,
                    MessageTemplatePoolIndex = storage.TemplatePool.Intern("terms {n}"),
                    ServiceNamePoolIndex     = storage.TemplatePool.Intern(service),
                }, Props(i)));
            await storage.FlushHotTierAsync();

            var resp = await admin.PutAsync(Url, Json($$"""{"services":[{"service":"{{service}}","warningDays":30}]}"""));
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            var row = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("services")[0];
            Assert.Equal(25, row.GetProperty("storedEvents").GetInt64());
            // The quarter-hour the oldest event lies in.
            long quarter = TimeSpan.FromMinutes(15).Ticks;
            Assert.Equal(new DateTimeOffset(oldest.UtcTicks / quarter * quarter, TimeSpan.Zero), row.GetProperty("oldestEvent").GetDateTimeOffset());
        }
        finally { await ClearAsync(admin); }
    }

    private static byte[] Props(int i)
    {
        var buf = new ArrayBufferWriter<byte>(32);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(1);
        w.Write("n"); w.Write((long)i);
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    [Theory]
    [InlineData("""{"services":[{"service":"a","informationDays":0}]}""", "services[0].informationDays", "between 1 and 36500 days, or empty")]
    [InlineData("""{"services":[{"service":"a"},{"service":"b","fatalDays":36501}]}""", "services[1].fatalDays", "fatalDays of 'b'")]
    [InlineData("""{"services":[{"service":"a","verboseDays":-3}]}""", "services[0].verboseDays", "between 1 and 36500 days, or empty")]
    [InlineData("""{"services":[{"service":"a"},{"service":"b"},{"service":"a","debugDays":1}]}""", "services[2].service", "'a' is listed twice")]
    [InlineData("""{"services":[{"service":""}]}""", "services[0].service", "a name of 1 to 1024 bytes")]
    [InlineData("""{"services":[{"service":" padded"}]}""", "services[0].service", "a name of 1 to 1024 bytes")]
    [InlineData("""{"services":[{"debugDays":1}]}""", "services[0].service", "a name of 1 to 1024 bytes")]
    [InlineData("""{"services":[{"service":"a"},null]}""", "services[1]", "must be an object")]
    [InlineData("""{}""", "services", "must be a list")]
    public async Task A_table_that_cannot_be_saved_is_refused_whole_and_the_cell_named(string body, string field, string says)
    {
        var admin = ClientAs("admin");
        try
        {
            await admin.PutAsync(Url, Json("""{"services":[{"service":"kept","errorDays":400}]}"""));

            var resp = await admin.PutAsync(Url, Json(body));

            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            var problem = await resp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(field, problem.GetProperty("field").GetString());
            Assert.Contains(says, problem.GetProperty("error").GetString());

            // Nothing of it was kept: the table is the one before.
            var rows = (await admin.GetFromJsonAsync<JsonElement>(Url)).GetProperty("services");
            Assert.Equal(1, rows.GetArrayLength());
            Assert.Equal("kept", rows[0].GetProperty("service").GetString());
            Assert.Equal(400, rows[0].GetProperty("errorDays").GetInt32());
        }
        finally { await ClearAsync(admin); }
    }

    [Fact]
    public async Task A_table_of_more_services_than_it_may_list_is_refused()
    {
        var admin = ClientAs("admin");
        string Table(int count) =>
            "{\"services\":[" + string.Join(',', Enumerable.Range(0, count).Select(i => $"{{\"service\":\"svc-{i}\"}}")) + "]}";
        try
        {
            var most = await admin.PutAsync(Url, Json(Table(ServiceTerms.MaxServices)));
            Assert.Equal(HttpStatusCode.OK, most.StatusCode);

            var more = await admin.PutAsync(Url, Json(Table(ServiceTerms.MaxServices + 1)));
            Assert.Equal(HttpStatusCode.BadRequest, more.StatusCode);
            var problem = await more.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("services", problem.GetProperty("field").GetString());
            Assert.Contains("at most 1000 services", problem.GetProperty("error").GetString());
            Assert.Equal(ServiceTerms.MaxServices, (await admin.GetFromJsonAsync<JsonElement>(Url)).GetProperty("services").GetArrayLength());
        }
        finally { await ClearAsync(admin); }
    }
}
