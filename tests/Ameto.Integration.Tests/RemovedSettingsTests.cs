using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Ameto.Core;

namespace Ameto.Integration.Tests;

/// <summary>
/// A SETTING THE SERVER NO LONGER READS IS STILL IN SOMEBODY'S FILE. <c>Query:IndexCacheBytes</c>,
/// <c>Query:IndexCacheIdleEvict</c> and <c>Indexing:PageIndex</c> went with the index they
/// configured, and docs/CONFIGURATION.md tells an operator that a configuration which still sets
/// them "starts as before: the keys are ignored". That holds only while the options are bound
/// leniently — <c>Program.cs</c> binds the whole <c>Ameto</c> section in one call, and a binder
/// told to refuse unknown keys would stop every such install at its first start after the upgrade.
/// </summary>
public sealed class RemovedSettingsTests : IClassFixture<RemovedSettingsTests.Factory>
{
    private static readonly KeyValuePair<string, string?>[] Removed =
    [
        new("Ameto:Query:IndexCacheBytes",     "50331648"),
        new("Ameto:Query:IndexCacheIdleEvict", "00:10:00"),
        new("Ameto:Indexing:PageIndex",        "false"),
    ];

    public sealed class Factory : AmetoWebAppFactory
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            foreach (var (key, value) in Removed) builder.UseSetting(key, value);
            base.ConfigureWebHost(builder);
        }
    }

    private readonly HttpClient _client;

    public RemovedSettingsTests(Factory factory) => _client = factory.CreateClient();

    /// <summary>
    /// The binding itself, as <c>Program.cs</c> does it: the removed keys are passed over and
    /// the settings beside them in the same sections take their values.
    /// </summary>
    [Fact]
    public void A_configuration_that_still_sets_them_binds_the_settings_beside_them()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(Removed)
            .AddInMemoryCollection(
            [
                new("Ameto:Query:Timeout",                    "00:00:42"),
                new("Ameto:Query:RegexCacheBytes",            "12345678"),
                new("Ameto:Indexing:MaxPropertyFlattenDepth", "3"),
            ])
            .Build();

        var options = configuration.GetSection("Ameto").Get<ServerOptions>();

        Assert.NotNull(options);
        Assert.Equal(TimeSpan.FromSeconds(42), options.Query.Timeout);
        Assert.Equal(12_345_678, options.Query.RegexCacheBytes);
        Assert.Equal(3, options.Indexing.MaxPropertyFlattenDepth);
    }

    /// <summary>The whole server, started with the keys set: it comes up and answers.</summary>
    [Fact]
    public async Task A_server_configured_with_them_starts_and_answers()
    {
        var response = await _client.GetAsync("/api/diagnostics");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.TryGetProperty("indexMalformedExceptionPayloads", out var counted));
        Assert.Equal(0, counted.GetInt64());
    }
}
