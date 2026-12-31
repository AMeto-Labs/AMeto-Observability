using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ameto.Core;
using Ameto.Server;
using EventId = Microsoft.Extensions.Logging.EventId;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Integration.Tests;

/// <summary>
/// A SETTING THE SERVER NO LONGER READS IS STILL IN SOMEBODY'S FILE. <c>Query:IndexCacheBytes</c>
/// and <c>Query:IndexCacheIdleEvict</c> went with the index whose cache they configured, the
/// settings of the earlier trace files with those files, and docs/CONFIGURATION.md tells an
/// operator that a configuration which still sets them "starts as before: the keys are ignored". That holds only while the options are bound
/// leniently — <c>Program.cs</c> binds the whole <c>Ameto</c> section in one call, and a binder
/// told to refuse unknown keys would stop every such install at its first start after the upgrade.
/// They are named in a Warning at the start: who set one of them may count on it.
/// </summary>
public sealed class RemovedSettingsTests : IClassFixture<RemovedSettingsTests.Factory>
{
    private static readonly KeyValuePair<string, string?>[] Removed =
    [
        new("Ameto:Query:IndexCacheBytes",     "50331648"),
        new("Ameto:Query:IndexCacheIdleEvict", "00:10:00"),
        new("Ameto:Traces:IndexEnabled",        "true"),
        new("Ameto:Traces:IndexBackfill",       "true"),
        new("Ameto:Traces:SegmentFormatV4",     "true"),
        new("Ameto:Traces:StreamingCompaction", "true"),
        new("Ameto:Traces:MergeBudgetBytes",    "33554432"),
        new("Ameto:Traces:CompactionMinAge",    "01:00:00"),
    ];

    public sealed class Factory : AmetoWebAppFactory
    {
        internal readonly Warnings Said = new();

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            foreach (var (key, value) in Removed) builder.UseSetting(key, value);
            base.ConfigureWebHost(builder);
            builder.ConfigureLogging(logging => logging.AddProvider(Said));
        }
    }

    internal sealed class Warnings : ILoggerProvider, ILogger
    {
        public readonly ConcurrentQueue<string> Lines = new();

        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level == LogLevel.Warning;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? fault, Func<TState, Exception?, string> format)
        {
            if (level == LogLevel.Warning) Lines.Enqueue(format(state, fault));
        }
    }

    private readonly Factory    _factory;
    private readonly HttpClient _client;

    public RemovedSettingsTests(Factory factory)
    {
        _factory = factory;
        _client  = factory.CreateClient();
    }

    /// <summary>
    /// The binder as it is by default, which is what <c>Program.cs</c> rests on: the removed
    /// keys are passed over and the settings beside them in the same section take their values.
    /// That the server itself still binds this way is the next test's to say.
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
                new("Ameto:Traces:HotTierMaxBytes",           "23456789"),
            ])
            .Build();

        var options = configuration.GetSection("Ameto").Get<ServerOptions>();

        Assert.NotNull(options);
        Assert.Equal(TimeSpan.FromSeconds(42), options.Query.Timeout);
        Assert.Equal(12_345_678, options.Query.RegexCacheBytes);
        Assert.Equal(23_456_789, options.Traces.HotTierMaxBytes);
    }

    /// <summary>
    /// The whole server, started with the keys set: they reach the configuration it binds its
    /// options from, and it comes up and answers.
    /// </summary>
    [Fact]
    public async Task A_server_configured_with_them_starts_and_answers()
    {
        var configuration = _factory.Services.GetRequiredService<IConfiguration>();
        foreach (var (key, value) in Removed) Assert.Equal(value, configuration[key]);

        var response = await _client.GetAsync("/api/diagnostics");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.TryGetProperty("indexMalformedExceptionPayloads", out var counted));
        Assert.Equal(0, counted.GetInt64());

        // It has said so before it answered anybody, once and of all of them.
        string said = Assert.Single(_factory.Said.Lines, static l => l.Contains("settings of earlier releases"));
        foreach (var (key, _) in Removed) Assert.Contains(key, said);
    }

    [Fact]
    public void Those_that_are_set_are_named_and_no_others()
    {
        Assert.Equal(Removed.Select(static r => r.Key).Order(), Of(Removed).Order());
        Assert.Equal(["Ameto:Traces:MergeBudgetBytes"], Of([new("Ameto:Traces:MergeBudgetBytes", ""), new("Ameto:Traces:HotTierMaxBytes", "1"), new("Traces:IndexEnabled", "true"), new("Ameto:IndexEnabled", "true")]));
        Assert.Empty(Of([new("Ameto:Query:Timeout", "00:00:42")]));
        Assert.Empty(Of([]));

        static List<string> Of(IEnumerable<KeyValuePair<string, string?>> settings) =>
            RemovedSettings.StillIn(new ConfigurationBuilder().AddInMemoryCollection(settings).Build().GetSection("Ameto"));
    }
}
