using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Ameto.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>/api/retention/services</c> on a server that could not read the table of terms when it
/// started: the page is told so, and a save made over what it was shown — an empty table — is
/// refused once the table reads, because the terms that are there were never seen by whoever saved.
/// </summary>
public sealed class ServiceTermsEndpointUnreadableTests
{
    private const string Url = "/api/retention/services";

    /// <summary>A server whose database holds, at its start, a table of the terms' name that is not theirs — and theirs beside it.</summary>
    private sealed class Factory : AmetoWebAppFactory
    {
        private string _dataDirectory = "";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                // Before anything is made of these services: no store has opened the database yet.
                var options = (ServerOptions)services.Last(static d => d.ServiceType == typeof(ServerOptions) && d.ImplementationInstance is not null).ImplementationInstance!;
                _dataDirectory = options.DataDirectory;
                Directory.CreateDirectory(_dataDirectory);
                Sql("""
                    CREATE TABLE kept (service TEXT PRIMARY KEY, position INTEGER NOT NULL, verbose INTEGER, debug INTEGER,
                                       information INTEGER, warning INTEGER, error INTEGER, fatal INTEGER);
                    INSERT INTO kept (service, position, information) VALUES ('payments-api', 0, 365);
                    CREATE TABLE service_terms (service TEXT PRIMARY KEY);
                    """);
            });
        }

        public void Sql(string sql)
        {
            using var conn = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = Path.Combine(_dataDirectory, "Ameto.db"), Pooling = false }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
    }

    [Fact]
    public async Task A_save_over_a_table_that_reads_again_is_refused_and_the_table_is_shown()
    {
        using var factory = new Factory();
        var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, "admin");

        var shown = await admin.GetFromJsonAsync<JsonElement>(Url);
        Assert.True(shown.GetProperty("unreadable").GetBoolean());
        Assert.Equal(0, shown.GetProperty("services").GetArrayLength());

        // What stopped the read is gone.
        factory.Sql("DROP TABLE service_terms; ALTER TABLE kept RENAME TO service_terms;");

        var refused = await admin.PutAsync(Url, new StringContent(
            """{"services":[{"service":"gateway","informationDays":7}]}""", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("can be read again", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());

        var now = await admin.GetFromJsonAsync<JsonElement>(Url);
        Assert.False(now.GetProperty("unreadable").GetBoolean());
        var row = Assert.Single(now.GetProperty("services").EnumerateArray());
        Assert.Equal("payments-api", row.GetProperty("service").GetString());
        Assert.Equal(365, row.GetProperty("informationDays").GetInt32());
    }

    [Fact]
    public async Task A_save_over_a_table_that_still_cannot_be_read_writes_it_anew()
    {
        using var factory = new Factory();
        var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, "admin");
        Assert.True((await admin.GetFromJsonAsync<JsonElement>(Url)).GetProperty("unreadable").GetBoolean());

        var saved = await admin.PutAsync(Url, new StringContent(
            """{"services":[{"service":"gateway","informationDays":7}]}""", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var now = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(now.GetProperty("unreadable").GetBoolean());
        Assert.Equal("gateway", Assert.Single(now.GetProperty("services").EnumerateArray()).GetProperty("service").GetString());
    }
}
