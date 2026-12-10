using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ameto.Core;
using Ameto.Mcp;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using EventId = Microsoft.Extensions.Logging.EventId;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Integration.Tests;

/// <summary>
/// What the tests of a filter the engine stopped share: a TraceQL filter that parsed and could not
/// be run to its end (Д4.1) — a regular expression past its clock on one value, or a page's matches
/// past their budget.
/// </summary>
internal static class McpStoppedFilter
{
    /// <summary>
    /// A counted repetition inside another: its automaton takes longer than the 250 ms clock to build
    /// over a value of two thousand word characters, and a few milliseconds over a short one.
    /// </summary>
    public const string Slow = @"(\w{0,99}){10}x";

    /// <summary>A span name the slow pattern is stopped on.</summary>
    public static readonly string LongName = new('a', 2_000);

    /// <summary>A span name starting so is left out of every scan of <see cref="SkippingTraces"/>.</summary>
    public const string Unscanned = "unscanned";

    /// <summary>A read by id of <see cref="SkippingTraces"/> waits after it hands over a span whose name starts so.</summary>
    public const string ThenWait = "then_wait";

    /// <summary>The calls the activity log holds for a profile.</summary>
    public static async Task<List<JsonElement>> CallsAsync(HttpClient admin, string profileId)
    {
        var activity = await admin.GetFromJsonAsync<JsonElement>($"/api/mcp/activity?profile={profileId}");
        return [.. activity.GetProperty("calls").EnumerateArray()];
    }
}

/// <summary>
/// The trace store, with two marks a test sets by a span's name. A span named
/// <see cref="McpStoppedFilter.Unscanned"/>… is left out of every scan, so only a read of its trace
/// by id finds it — as a span past where a page stopped is. A read by id that has handed over a
/// span named <see cref="McpStoppedFilter.ThenWait"/>… waits <see cref="Wait"/> before the next,
/// whatever the call's time: the engine gathers a trace before it hands over the first span, and
/// asks nothing after.
/// </summary>
internal sealed class SkippingTraces(ITraceProvider inner) : ITraceProvider
{
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(4);

    public QueryAvailability Availability => inner.Availability;

    public async IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var span in inner.GetTraceAsync(traceId, ct))
        {
            bool wait = span.Name.StartsWith(McpStoppedFilter.ThenWait, StringComparison.Ordinal);
            yield return span;
            if (wait) await Task.Delay(Wait, CancellationToken.None);
        }
    }

    public async IAsyncEnumerable<SpanRecord> SearchSpansAsync(
        DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null,
        SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null, short? httpStatusCode = null,
        int limit = 200, IReadOnlyList<AttrHint>? attrHints = null, bool rootOnly = false, SpanScanFloor? scanFloor = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var span in inner.SearchSpansAsync(
                           from, to, serviceName, spanName, status, minDurationNanos, maxDurationNanos, httpStatusCode,
                           limit, attrHints, rootOnly, scanFloor, ct))
            if (!span.Name.StartsWith(McpStoppedFilter.Unscanned, StringComparison.Ordinal)) yield return span;
    }
}

/// <summary>
/// The errors a host logs that a stopped filter would have made: the failure of a tool, which the
/// MCP host logs, and any error that carries a <see cref="TraceQLException"/> — a 500 the server
/// would have logged for the preview. A filter's own fault is no failure of the server's.
/// </summary>
internal sealed class CapturedErrors : ILoggerProvider
{
    private readonly ConcurrentQueue<(string Category, string Message, Exception? Exception)> _entries = new();

    public IReadOnlyList<string> OfAStoppedFilter() =>
        [.. _entries.Where(static e => e.Category == typeof(McpToolHost).FullName || e.Exception is TraceQLException)
                    .Select(static e => $"{e.Category}: {e.Message} ({e.Exception?.GetType().Name})")];

    public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);
    public void Dispose() { }

    private sealed class Sink(CapturedErrors log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                                Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error) log._entries.Enqueue((category, formatter(state, exception), exception));
        }
    }
}

/// <summary>
/// Every match made slow in real time, the same on any machine, for the length of a test: the clock
/// of every <see cref="TraceQLMatchBudget"/> made meanwhile sleeps at each reading, two readings a
/// match, and its limit is an hour, so nothing but the call's own time stops a page. Put back on
/// <see cref="Dispose"/>; the integration tests run one at a time (AssemblyInfo). A real pattern
/// slow on every value yet inside its 250 ms clock is not to be had here: the automaton's first
/// build past its state cap — <c>.*a.{0,800}b.*</c>, 12 ms a value after it — takes 250–300 ms on
/// its first value, and ends the query there.
/// </summary>
internal sealed class SlowMatchesForTest : IDisposable
{
    private readonly TimeSpan     _limit = TraceQLMatchBudget.DefaultLimit;
    private readonly TimeProvider _clock = TraceQLMatchBudget.DefaultClock;

    public SlowMatchesForTest(TimeSpan nap)
    {
        TraceQLMatchBudget.DefaultLimit = TimeSpan.FromHours(1);
        TraceQLMatchBudget.DefaultClock = new SleepingClock(nap);
    }

    public void Dispose()
    {
        TraceQLMatchBudget.DefaultLimit = _limit;
        TraceQLMatchBudget.DefaultClock = _clock;
    }

    private sealed class SleepingClock(TimeSpan nap) : TimeProvider
    {
        public override long GetTimestamp()
        {
            Thread.Sleep(nap);
            return base.GetTimestamp();
        }
    }
}

/// <summary>
/// A filter the engine stopped — a regular expression past its clock on one value, or a page's
/// matches past their budget — is the filter's own fault: refused in the engine's words, which name
/// the AI's own pattern, recorded as refused, and not logged as a failure of the server's; wherever
/// the tool evaluates it, in a page of the executor or in the read of a whole trace. The span
/// preview says it at its query, as a 400.
/// </summary>
public sealed class McpTraceStoppedFilterTests(McpTraceStoppedFilterTests.Host host) : IClassFixture<McpTraceStoppedFilterTests.Host>
{
    public sealed class Host : AmetoWebAppFactory
    {
        internal CapturedErrors Errors { get; } = new();

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(Errors));
            // Registered last: the ITraceProvider the trace tools and the preview are given.
            builder.ConfigureTestServices(static services =>
                services.AddSingleton<ITraceProvider>(static sp => new SkippingTraces(sp.GetRequiredService<TraceStorageEngine>())));
        }
    }

    /// <summary>The call, recorded as refused for its input, with the filter as the AI wrote it; no failure logged.</summary>
    private async Task AssertRefusedForItsFilter(HttpClient admin, string profileId, string filter)
    {
        var call = Assert.Single(await McpStoppedFilter.CallsAsync(admin, profileId));
        Assert.Equal("Refused", call.GetProperty("status").GetString());
        Assert.Equal("input", call.GetProperty("refusalKind").GetString());
        Assert.Equal(filter, call.GetProperty("filter").GetString());
        Assert.Empty(host.Errors.OfAStoppedFilter());
    }

    [Fact]
    public async Task APatternPastItsClock_IsRefusedInTheEnginesWords_AndNotLoggedAsAFailure()
    {
        await McpTraceTesting.ReadyAsync(host);
        string service = McpTesting.NewService();
        McpTraceTesting.Write(host, new McpTraceTesting.Span(
            McpTraceTesting.NewTraceId(), McpTraceTesting.NewSpanId(), service, McpStoppedFilter.LongName,
            McpTraceTesting.Ago(TimeSpan.FromMinutes(2))));
        var admin = host.CreateClient();
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "slow pattern", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        string filter = $"{{ name =~ \"{McpStoppedFilter.Slow}\" }}";
        var (text, isError) = await McpTraceTesting.Call(client, "traces_search", ("filter", filter));
        Assert.True(isError, text);
        Assert.StartsWith(
            $"The filter could not be run to its end: The regular expression \"{McpStoppedFilter.Slow}\" ran longer than 250 ms " +
            "on one value of 2000 characters, and the query was stopped.", text);
        Assert.EndsWith("write it without them.", text);
        await AssertRefusedForItsFilter(admin, profileId, filter);
    }

    [Fact]
    public async Task APagesMatchesPastTheirBudget_AreRefusedInTheBudgetsWords()
    {
        await McpTraceTesting.ReadyAsync(host);
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(5));
        McpTraceTesting.Write(host, [.. Enumerable.Range(0, 20).Select(i => new McpTraceTesting.Span(
            McpTraceTesting.NewTraceId(), McpTraceTesting.NewSpanId(), service, "GET /" + i, t0 + i * McpTraceTesting.Ms))]);
        var admin = host.CreateClient();
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "match budget", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        // Ten milliseconds a match on the budget's clock, fifty in all: the page's sixth match ends it.
        string filter = "{ name =~ \"GET /.*\" }";
        (string Text, bool IsError) answer;
        using (new MatchBudgetForTest(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(10)))
            answer = await McpTraceTesting.Call(client, "traces_search", ("filter", filter));
        Assert.True(answer.IsError, answer.Text);
        Assert.StartsWith(
            "The filter could not be run to its end: The regular expressions of this query ran longer than 50 ms in all, over ",
            answer.Text);
        Assert.Contains("was \"GET /.*\" on a value of", answer.Text);
        await AssertRefusedForItsFilter(admin, profileId, filter);
    }

    [Fact]
    public async Task APatternPastItsClock_InTheReadOfAWholeTrace_IsRefusedAsInAPage()
    {
        // The page meets the trace by its root; the read of the whole trace meets a span the page's
        // scan left out (SkippingTraces), whose name the pattern is stopped on.
        await McpTraceTesting.ReadyAsync(host);
        string service = McpTesting.NewService();
        var trace = McpTraceTesting.NewTraceId();
        var root  = McpTraceTesting.NewSpanId();
        long t0   = McpTraceTesting.Ago(TimeSpan.FromMinutes(2));
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(trace, root, service, "scanned_okx", t0),
            new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, McpStoppedFilter.Unscanned + McpStoppedFilter.LongName,
                                     t0 + McpTraceTesting.Ms) { Parent = root });
        var admin = host.CreateClient();
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "slow in the read", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        string filter = $"{{ name =~ \"{McpStoppedFilter.Slow}\" }}";
        var (text, isError) = await McpTraceTesting.Call(client, "traces_search", ("filter", filter));
        Assert.True(isError, text);
        Assert.StartsWith(
            $"The filter could not be run to its end: The regular expression \"{McpStoppedFilter.Slow}\" ran longer than 250 ms " +
            "on one value of 2009 characters", text);
        Assert.DoesNotContain(trace.ToString(), text);
        await AssertRefusedForItsFilter(admin, profileId, filter);
    }

    [Fact]
    public async Task ThePreviewOfASpanByAQueryWhosePatternRunsPastItsClock_IsA400AtTheQuery()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        McpTraceTesting.Write(host, new McpTraceTesting.Span(
            McpTraceTesting.NewTraceId(), McpTraceTesting.NewSpanId(), service, McpStoppedFilter.LongName,
            McpTraceTesting.Ago(TimeSpan.FromMinutes(2))));
        var (profileId, _) = await McpTraceTesting.ProfileAsync(admin, "preview slow", [service]);

        // As the admin wrote it, and joined to a profile's scope: the engine's words, at the query.
        foreach (object body in new object[]
        {
            new { signal = "traces", query = $"service = \"{service}\" && name =~ \"{McpStoppedFilter.Slow}\"" },
            new { signal = "traces", profileId, query = $"name =~ \"{McpStoppedFilter.Slow}\"" },
        })
        {
            using var response = await admin.PostAsJsonAsync("/api/mcp/preview", body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var refusal = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.StartsWith(
                $"TraceQL error: The regular expression \"{McpStoppedFilter.Slow}\" ran longer than 250 ms on one value of 2000 characters",
                refusal.GetProperty("error").GetString());
            Assert.Equal("query", refusal.GetProperty("field").GetString());
        }
        Assert.Empty(host.Errors.OfAStoppedFilter());
    }
}

/// <summary>
/// A call whose time runs out while its filter's patterns match is a call out of time — not a
/// refusal, not a failure: in a page of the executor, which asks the time at every span, and in the
/// read of a whole trace, which asks it at every span too, before the span's match.
/// </summary>
public sealed class McpTraceStoppedFilterOutOfTimeTests(McpTraceStoppedFilterOutOfTimeTests.Host host)
    : IClassFixture<McpTraceStoppedFilterOutOfTimeTests.Host>
{
    public sealed class Host : AmetoWebAppFactory
    {
        internal CapturedErrors Errors { get; } = new();

        /// <summary>Short, and shorter than the wait of <see cref="SkippingTraces"/>; long enough for a page to meet a trace.</summary>
        protected override QueryOptions ConfiguredQuery => new() { Timeout = TimeSpan.FromSeconds(2) };

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(Errors));
            builder.ConfigureTestServices(static services =>
                services.AddSingleton<ITraceProvider>(static sp => new SkippingTraces(sp.GetRequiredService<TraceStorageEngine>())));
        }
    }

    [Fact]
    public async Task ACallWhoseTimeRunsOutWhileItsPatternsMatch_IsOutOfTime_NotRefused_NorLogged()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(5));
        McpTraceTesting.Write(host, [.. Enumerable.Range(0, 400).Select(i => new McpTraceTesting.Span(
            McpTraceTesting.NewTraceId(), McpTraceTesting.NewSpanId(), service, "GET /" + i, t0 + i * McpTraceTesting.Ms))]);
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "slow matches", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        // Ten milliseconds and more a match, four hundred spans: only the call's two seconds stop the
        // page, at the next span the executor asks the time at.
        (string Text, bool IsError) answer;
        using (new SlowMatchesForTest(TimeSpan.FromMilliseconds(5)))
            answer = await McpTraceTesting.Call(client, "traces_search", ("filter", "{ name =~ \"GET /.*\" }"));
        Assert.Contains("note: the search ran out of its time budget", answer.Text);
        Assert.Contains("The search did not get far enough to go on from; narrow the window or the filter.", answer.Text);
        Assert.DoesNotContain("could not be run to its end", answer.Text);

        var call = Assert.Single(await McpStoppedFilter.CallsAsync(admin, profileId));
        Assert.Equal("Timed out", call.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, call.GetProperty("refusalKind").ValueKind);
        Assert.Empty(host.Errors.OfAStoppedFilter());
    }

    [Fact]
    public async Task ACallWhoseTimeRunsOutWhileATraceIsReadWhole_StopsBeforeTheNextSpansMatch_AndNamesTheTrace()
    {
        // The page meets the trace by its root. Its read by id hands the root over, waits past the
        // call's time, and hands over the span the page's scan left out — one the pattern would be
        // stopped on, and the call refused, were it matched. It is not: the read asks the time first.
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var trace = McpTraceTesting.NewTraceId();
        var root  = McpTraceTesting.NewSpanId();
        long t0   = McpTraceTesting.Ago(TimeSpan.FromMinutes(2));
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(trace, root, service, McpStoppedFilter.ThenWait + "_okx", t0),
            new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, McpStoppedFilter.Unscanned + McpStoppedFilter.LongName,
                                     t0 + McpTraceTesting.Ms) { Parent = root });
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "cut read", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        var (text, _) = await McpTraceTesting.Call(client, "traces_search", ("filter", $"{{ name =~ \"{McpStoppedFilter.Slow}\" }}"));
        Assert.Contains($"the time budget ran out while trace {trace} was read whole", text);
        Assert.DoesNotContain("could not be run to its end", text);

        var call = Assert.Single(await McpStoppedFilter.CallsAsync(admin, profileId));
        Assert.Equal("Timed out", call.GetProperty("status").GetString());
        Assert.Empty(host.Errors.OfAStoppedFilter());
    }
}
