using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ameto.Alerts;
using Ameto.Core;
using Ameto.Server;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Integration.Tests;

/// <summary>
/// The history of a rule on a server of two search slots whose store is slow: what a try-out says that ran out of its time, and
/// that it does not keep the slots from everybody else while it runs.
/// </summary>
public sealed class AlertHistoryBudgetTests(AlertHistoryBudgetTests.Host host) : IClassFixture<AlertHistoryBudgetTests.Host>
{
    /// <summary>A filter with this property in it waits before every read of the store.</summary>
    private const string Slow = "IsSlow";

    /// <summary>One with this in it finds what it finds, and then reads on until its time is up.</summary>
    private const string Endless = "IsEndless";

    private static readonly TimeSpan EachRead = TimeSpan.FromMilliseconds(250);

    public sealed class Host : AmetoWebAppFactory
    {
        protected override QueryOptions ConfiguredQuery => new() { Timeout = TimeSpan.FromSeconds(3), MaxConcurrent = 2 };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(static services =>
            {
                var engine = services.Last(static one => one.ServiceType == typeof(IQueryExecutor));
                services.Remove(engine);
                services.AddSingleton<IQueryExecutor>(provider =>
                    new SlowStore((IQueryExecutor)ActivatorUtilities.CreateInstance(provider, engine.ImplementationType!)));
            });
        }
    }

    /// <summary>The store's own search, which waits first. One whose time runs out ends its stream with no word, and so does this.</summary>
    private sealed class SlowStore(IQueryExecutor store) : IQueryExecutor
    {
        public async IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (request.Filter?.Contains(Slow, StringComparison.Ordinal) == true)
            {
                try { await Task.Delay(EachRead, ct); }
                catch (OperationCanceledException) { yield break; }
            }
            await foreach (var one in store.ExecuteAsync(request, ct)) yield return one;
            if (request.Filter?.Contains(Endless, StringComparison.Ordinal) == true)
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { }
            }
        }
    }

    private AlertEvaluator Evaluator => host.Services.GetRequiredService<AlertEvaluator>();

    /// <summary>A service with one slow event in every five minutes of the last two hours.</summary>
    private async Task<string> SteadyAsync()
    {
        string service = McpTesting.NewService();
        var    now     = DateTimeOffset.UtcNow;
        await McpTesting.IngestAsync(host.CreateClient(), [.. Enumerable.Range(0, 24).Select(i =>
            new McpTesting.Event(service, "tick") { At = now.AddMinutes(-2.5 - 5 * i), Properties = { [Slow] = true } })]);
        return service;
    }

    private static AlertRule SlowRule(string service) => new()
    {
        Id = "slow", Name = "slow", Source = AlertSource.Log, Filter = $"@service = '{service}' and {Slow} = true", Threshold = 1, Window = TimeSpan.FromMinutes(5),
    };

    [Fact]
    public async Task ATryOutThatRunsOutOfTime_SaysWhatItHasRead()
    {
        string service = await SteadyAsync();
        var admin = host.CreateClient();
        var (id, key) = await McpTesting.CreateProfileAsync(admin, new { name = "slow " + service, tools = new[] { "logs_search", "alerts_preview" } });
        await using var client = await McpTesting.ConnectAsync(host, key);

        var (text, isError) = await McpTesting.CallAsync(client, "alerts_preview", new()
        {
            ["signal"] = "logs", ["filter"] = SlowRule(service).Filter, ["threshold"] = 1, ["window"] = "5m", ["range"] = "2h",
        });
        Assert.False(isError, text);
        Assert.Contains("now: 1 — past the threshold", text);
        Assert.Contains("over the last 2h: it would have fired 1 time", text);
        Assert.Matches(@"note: PARTIAL — \S+( \S+)? of it were read: the search budget ran out\.", text);
        Assert.DoesNotContain("=0", text);   // a window whose read was cut is not one with no events

        var calls = (await admin.GetFromJsonAsync<JsonElement>($"/api/mcp/activity?profile={id}")).GetProperty("calls");
        Assert.Equal("Timed out", Assert.Single(calls.EnumerateArray()).GetProperty("status").GetString());
    }

    /// <summary>The call has less time than a rule may take, and the value now is not read to its end: what was counted is said to be a part.</summary>
    [Theory]
    [InlineData(1, "now: 1 — past the threshold")]
    [InlineData(2, " — no verdict")]
    public async Task AValueWhoseReadWasCut_IsSaidToBeAPart(int threshold, string now)
    {
        string service = McpTesting.NewService();
        var    admin   = host.CreateClient();
        await McpTesting.IngestAsync(admin, new McpTesting.Event(service, "tick") { Properties = { [Endless] = true } });
        var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "endless " + service, tools = new[] { "logs_search", "alerts_preview" } });
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (text, isError) = await McpTesting.CallAsync(client, "alerts_preview", new()
        {
            ["signal"] = "logs", ["filter"] = $"@service = '{service}' and {Endless} = true", ["threshold"] = threshold, ["window"] = "5m", ["range"] = "2h",
        });
        Assert.False(isError, text);
        Assert.Contains(now, text);
        Assert.Contains("note: PARTIAL — its evaluation budget expired.", text);
        Assert.Contains("over the last 2h: could not be read: the search budget ran out.", text);
    }

    /// <summary>The log search ends its stream when its time is up: what it had counted by then is no count of the window.</summary>
    [Fact]
    public async Task AWindowWhoseReadWasCut_IsNoPointOfTheHistory()
    {
        var past = await Evaluator.BacktestAsync(SlowRule(await SteadyAsync()), TimeSpan.FromHours(2));
        Assert.Equal("the search budget ran out", past.PartialReason);
        Assert.InRange(past.Points.Count, 1, 23);
        Assert.All(past.Points, static point => Assert.Equal(1, point.Value));
        Assert.Equal(past.Step * past.Points.Count, past.Covered);
    }

    [Fact]
    public async Task HistoriesInEverySlot_LetASearchAndACheckIn()
    {
        string service = await SteadyAsync();
        string rule    = "waits-" + service;
        host.Services.GetRequiredService<AlertRuleStore>().Upsert(new AlertRule
        {
            Id = rule, Name = rule, Source = AlertSource.Log, Filter = $"@service = '{service}' and @l = 'Information'", Threshold = 1, Window = TimeSpan.FromHours(3),
        });
        var guard = host.Services.GetRequiredService<QueryGuard>();

        // A search waits five seconds, and the histories are over in three: it has to come in while both are at it.
        Task<AlertBacktest>[] Histories() => [.. Enumerable.Range(0, 2).Select(_ => Task.Run(() => Evaluator.BacktestAsync(SlowRule(service), TimeSpan.FromHours(2))))];
        var histories = Histories();
        await Task.Delay(EachRead);
        using (var search = await guard.TryEnterAsync(CancellationToken.None, out _))
        {
            Assert.NotNull(search);
            Assert.All(histories, static one => Assert.False(one.IsCompleted));
        }
        Assert.All(await Task.WhenAll(histories), static past => Assert.InRange(past.Points.Count, 2, 23));

        histories = Histories();
        await Task.Delay(EachRead);
        await Evaluator.EvaluateOnceAsync();
        Assert.All(histories, static one => Assert.False(one.IsCompleted));
        var state = Evaluator.GetStates().Single(one => one.RuleId == rule);
        Assert.Null(state.Skipped);
        Assert.Equal((AlertState.Firing, 24d), (state.State, state.LastValue));
        await Task.WhenAll(histories);
    }
}
