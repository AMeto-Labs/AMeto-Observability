using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessagePack;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ameto.Core;
using Ameto.Storage;
using EventId = Microsoft.Extensions.Logging.EventId;
using LogLevel = Ameto.Core.LogLevel;
using LogSeverity = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Integration.Tests;

/// <summary>
/// A filter whose pattern ran out of time on a value, at every address that takes one: the event is not in the answer, by
/// the pattern or by its <c>not</c>, and the answer says that it is a part — and says nothing of the kind where no value
/// ran out. A deletion by such a filter is refused.
///
/// <para>The pattern runs out by its own clock: turning <see cref="Hard"/> down takes 2^40 steps, on any machine.</para>
/// </summary>
public sealed class RegexOutOfTimeEndpointTests(RegexOutOfTimeEndpointTests.Host host) : IClassFixture<RegexOutOfTimeEndpointTests.Host>
{
    public sealed class Host : AmetoWebAppFactory
    {
        internal Warnings Log { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(Log));
        }
    }

    private const string Of      = "regexMatch(Word, '^(?=a)(a+)+$')";
    private const string Reason  = "a pattern ran out of time on some values";
    private const string OnAPage = "A pattern ran out of time on some values.";

    private static readonly string Hard = new string('a', 40) + "!";

    /// <summary>Three that match, two that do not, and between them one nothing is learned of.</summary>
    private static readonly string[] WithAHardOne = ["aaa", "zz", Hard, "a", "aaaa", "zzz"];
    private static readonly string[] WithoutOne   = ["aaa", "zz", "a", "aaaa", "zzz"];

    private static int _windows;

    private static string Iso(DateTimeOffset at) => Uri.EscapeDataString(at.ToString("O"));

    /// <summary>The words as events of their own window, a second apart, the first half of them flushed; K is the word's number.</summary>
    private async Task<(DateTimeOffset From, DateTimeOffset To)> SeedAsync(string[] words)
    {
        var engine = host.Services.GetRequiredService<StorageEngine>();
        await engine.CatalogLoaded.WaitAsync(TimeSpan.FromSeconds(60));
        var from = DateTimeOffset.UtcNow.AddHours(-2 - Interlocked.Increment(ref _windows));
        for (int i = 0; i < words.Length; i++)
        {
            if (i == words.Length / 2) await engine.FlushHotTierAsync();
            Write(engine, words[i], i, from.AddSeconds(i));
        }
        return (from, from.AddMinutes(1));
    }

    private static void Write(StorageEngine engine, string word, int number, DateTimeOffset at)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        var w      = new MessagePackWriter(buffer);
        w.WriteMapHeader(2);
        w.Write("Word"); w.Write(word);
        w.Write("K");    w.Write(number);
        w.Flush();
        Assert.True(engine.TryWrite(new LogEventHeader
        {
            TimestampUtcTicks        = at.UtcTicks,
            Level                    = LogLevel.Information,
            MessageTemplatePoolIndex = engine.TemplatePool.Intern("said {Word}"),
            ServiceNamePoolIndex     = engine.TemplatePool.Intern("speller"),
        }, buffer.WrittenSpan, "said {Word}"));
    }

    private static string Url(string path, string name, string filter, (DateTimeOffset From, DateTimeOffset To) window) =>
        $"{path}?from={Iso(window.From)}&to={Iso(window.To)}&{name}={Uri.EscapeDataString(filter)}";

    [Theory]
    [InlineData(Of, 3)]
    [InlineData("not " + Of, 2)]
    [InlineData("K in (select K where " + Of + ")", 3)]
    public async Task A_search_shows_what_it_decided_and_ends_by_saying_it_is_a_part(string filter, int rows)
    {
        var client = host.CreateClient();

        var part = await TestHelpers.CaptureSseAsync(client, Url("/api/events", "filter", filter, await SeedAsync(WithAHardOne)));
        Assert.Equal(rows, part.Rows.Count);
        Assert.Equal("query-error", part.Terminal);
        Assert.Equal(1, part.TerminalCount);
        Assert.Equal($"Results shown are partial: {Reason}.", part.Error);

        var whole = await TestHelpers.CaptureSseAsync(client, Url("/api/events", "filter", filter, await SeedAsync(WithoutOne)));
        Assert.Equal(rows, whole.Rows.Count);
        Assert.Equal("done", whole.Terminal);
    }

    /// <summary>What the rest of the filter decides without the pattern is a whole answer, though the pattern ran out.</summary>
    [Fact]
    public async Task A_search_the_rest_of_the_filter_decides_is_whole()
    {
        var all = await TestHelpers.CaptureSseAsync(host.CreateClient(),
            Url("/api/events", "filter", $"{Of} or K >= 0", await SeedAsync(WithAHardOne)));
        Assert.Equal(WithAHardOne.Length, all.Rows.Count);
        Assert.Equal("done", all.Terminal);
    }

    [Fact]
    public async Task The_chart_counts_to_its_start_and_its_last_frame_says_it_is_a_part()
    {
        var client = host.CreateClient();

        var part = await TestHelpers.CaptureSseAsync(client, Url("/api/events/counts/stream", "filter", Of, await SeedAsync(WithAHardOne)));
        var last = part.Rows[^1];
        Assert.Equal("done", part.Terminal);
        Assert.Equal(3, last.GetProperty("total").GetInt64());
        Assert.Equal(OnAPage, last.GetProperty("partial").GetString());
        Assert.Equal(last.GetProperty("buckets")[0].GetInt64(), last.GetProperty("countedFrom").GetInt64());

        var whole = await TestHelpers.CaptureSseAsync(client, Url("/api/events/counts/stream", "filter", Of, await SeedAsync(WithoutOne)));
        Assert.Equal(3, whole.Rows[^1].GetProperty("total").GetInt64());
        Assert.False(whole.Rows[^1].TryGetProperty("partial", out _));
    }

    [Fact]
    public async Task The_groups_say_they_are_a_part()
    {
        var client = host.CreateClient();

        var part = await client.GetFromJsonAsync<JsonElement>(Url("/api/events/groups", "filter", Of, await SeedAsync(WithAHardOne)));
        Assert.Equal(3, part.GetProperty("total").GetInt64());
        Assert.Equal(OnAPage, part.GetProperty("partial").GetString());

        var whole = await client.GetFromJsonAsync<JsonElement>(Url("/api/events/groups", "filter", Of, await SeedAsync(WithoutOne)));
        Assert.False(whole.TryGetProperty("partial", out _));
    }

    /// <summary>A host whose searches have four seconds: enough for a few values that run out, not for many.</summary>
    public sealed class Hurried : AmetoWebAppFactory
    {
        protected override QueryOptions ConfiguredQuery => new() { Timeout = TimeSpan.FromSeconds(4) };
    }

    /// <summary>
    /// A count its budget stopped has whole bars from where it got to, but for the events a pattern ran out of time on: it
    /// says both.
    /// </summary>
    [Fact]
    public async Task A_count_stopped_by_its_budget_says_the_pattern_ran_out_too()
    {
        using var hurried = new Hurried();
        using var client  = await hurried.CreateReadyClientAsync();
        var engine = hurried.Services.GetRequiredService<StorageEngine>();
        await engine.CatalogLoaded.WaitAsync(TimeSpan.FromSeconds(60));

        // One in the newest bar, and eight seconds of them ten hours before.
        var to = DateTimeOffset.UtcNow;
        for (int i = 0; i < 80; i++) Write(engine, Hard, i, to.AddHours(-10).AddSeconds(i));
        Write(engine, Hard, 80, to.AddMinutes(-1));
        Write(engine, "aaa", 81, to.AddMinutes(-1));
        var window = (to.AddHours(-12), to);
        const string both = "The count exceeded its 4s budget — narrow the time range or the filter. " + OnAPage;

        var chart = (await TestHelpers.CaptureSseAsync(client, Url("/api/events/counts/stream", "filter", Of, window))).Rows[^1];
        Assert.Equal(both, chart.GetProperty("partial").GetString());
        Assert.Equal(1, chart.GetProperty("total").GetInt64());
        Assert.True(chart.GetProperty("countedFrom").GetInt64() > chart.GetProperty("buckets")[0].GetInt64());

        var groups = await client.GetFromJsonAsync<JsonElement>(Url("/api/events/groups", "filter", Of, window));
        Assert.Equal(both, groups.GetProperty("partial").GetString());
        Assert.Equal(1, groups.GetProperty("total").GetInt64());
    }

    /// <summary>
    /// Every kind of table: a count, rows in time order and sorted, groups, a column's own condition, and a condition in a
    /// subquery.
    /// </summary>
    [Theory]
    [InlineData("/api/events/aggregate", "filter", "select count(*) where " + Of)]
    [InlineData("/api/events/aggregate", "filter", "select count(*) where not " + Of + " group by Word")]
    [InlineData("/api/query", "q", "select count(*) where " + Of)]
    [InlineData("/api/query", "q", "select Word where " + Of)]
    [InlineData("/api/query", "q", "select Word where " + Of + " order by Word")]
    [InlineData("/api/query", "q", "select @service, first(Word) where " + Of + " group by @service")]
    [InlineData("/api/query", "q", "select @service, first(Word where " + Of + ") group by @service")]
    [InlineData("/api/query", "q", "select Word where K in (select K where " + Of + ")")]
    public async Task A_table_says_it_is_a_part(string path, string name, string query)
    {
        var client = host.CreateClient();

        using var answer = await client.GetAsync(Url(path, name, query, await SeedAsync(WithAHardOne)));
        string body = await answer.Content.ReadAsStringAsync();
        Assert.True(answer.StatusCode == HttpStatusCode.OK, body);
        var part = JsonDocument.Parse(body).RootElement;
        Assert.True(part.GetProperty("partial").GetBoolean(), body);
        Assert.Equal(Reason, part.GetProperty("partialReason").GetString());
        Assert.DoesNotContain(Hard, body);

        var whole = await client.GetFromJsonAsync<JsonElement>(Url(path, name, query, await SeedAsync(WithoutOne)));
        Assert.False(whole.GetProperty("partial").GetBoolean());
    }

    /// <summary>Under a <c>not</c> the values a subquery could not decide would add events: nothing is shown instead, and it is said.</summary>
    [Fact]
    public async Task A_subquery_that_ran_out_under_a_not_shows_nothing()
    {
        var part = await TestHelpers.CaptureSseAsync(host.CreateClient(),
            Url("/api/events", "filter", $"K not in (select K where {Of})", await SeedAsync(WithAHardOne)));
        Assert.Empty(part.Rows);
        Assert.Equal($"Results shown are partial: {Reason}.", part.Error);
    }

    [Theory]
    [InlineData(Of)]
    [InlineData("@service = 'speller' and not regexMatch(Word, '(a)\\\\1')")]
    [InlineData("regexExtract(Word, '(?=a)(a)', 1) = 'a'")]
    [InlineData("regexMatch(Word, '(?>a+)b')")]
    [InlineData("regexMatch(Word, '(?(a)ab|c)')")]
    public async Task A_deletion_by_such_a_filter_is_refused(string filter)
    {
        var (from, to) = await SeedAsync(WithoutOne);
        using var refused = await host.CreateClient().PostAsJsonAsync("/api/events/deletions/preview", new { filter, from, to });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var body = await refused.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("filter", body.GetProperty("field").GetString());
        Assert.Equal(
            "A filter whose pattern has a lookaround, a backreference, an atomic group or a condition cannot be used to delete events: whether it matches may depend on the load.",
            body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_deletion_by_an_ordinary_pattern_is_not_refused()
    {
        var (from, to) = await SeedAsync(WithoutOne);
        using var taken = await host.CreateClient().PostAsJsonAsync("/api/events/deletions/preview",
            new { filter = "regexMatch(Word, '^(a+)+$')", from, to });
        Assert.True(taken.StatusCode == HttpStatusCode.OK, await taken.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// The tail goes on past an event it could not decide, and says so in the log once however many there are. The next
    /// connection says it again.
    /// </summary>
    [Fact]
    public async Task A_live_tail_goes_on_and_says_it_once_in_the_log()
    {
        var engine = host.Services.GetRequiredService<StorageEngine>();
        using var client = await host.CreateReadyClientAsync();
        for (int connection = 1; connection <= 2; connection++)
        {
            int before = host.Log.OfATail;
            string tag = "tail" + connection;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/events/live?filter=" + Uri.EscapeDataString(Of));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
            Assert.StartsWith(":", await reader.ReadLineAsync(cts.Token));

            for (int i = 0; i < 3; i++)
            {
                Write(engine, Hard, i, DateTimeOffset.UtcNow);
                Write(engine, "aa", i, DateTimeOffset.UtcNow);
                string? line;
                do line = await reader.ReadLineAsync(cts.Token);
                while (line is not null && !line.StartsWith("data: ", StringComparison.Ordinal));
                Assert.Contains("\"aa\"", line);
            }
            Assert.True(host.Log.OfATail == before + 1, $"{tag}: {host.Log.OfATail - before} lines");
            await cts.CancelAsync();
        }
    }

    /// <summary>
    /// A tail that stands still reads the same events at every poll: the polls repeat a value no more together than one
    /// query may, and each counts for itself what it left undecided. One that has given a row reads other events, by new repeats.
    /// </summary>
    [Fact]
    public void The_polls_of_a_tail_that_stands_still_share_their_repeats()
    {
        var filters = new Ameto.Server.EndpointMapper.TailFilters("regexMatch(@mt, '^(?=a)(a+)+$')");
        var ev = new LogEvent
        {
            Id = new Ameto.Core.EventId(0u, 1u), Timestamp = DateTimeOffset.UtcNow, Level = LogLevel.Information, MessageTemplate = "a word",
        };
        int reads = 0;
        int ReadsOfPollAfter(int rows, bool first = false)
        {
            var own = filters.ForPollAfter(rows);
            if (first) own.Tries!.RunsOutForTest = (_, _) => { reads++; return true; };
            reads = 0;
            Assert.Null(own.PartialReason);
            Assert.False(own.Matches(ev));
            Assert.Equal(1, own.Tries!.Undecided);
            return reads;
        }

        // Two repeats of each poll, until the sixteen are spent.
        Assert.Equal([3, 3, 3, 3, 3, 3, 3, 3, 1, 1], Enumerable.Range(0, 10).Select(i => ReadsOfPollAfter(0, first: i == 0)).ToArray());
        Assert.Equal(3, ReadsOfPollAfter(5, first: true));
        Assert.Equal(3, ReadsOfPollAfter(0));
    }

    /// <summary>The answers the AI tools give, and the preview an administrator is shown for a filter that finds nothing else.</summary>
    [Fact]
    public async Task The_tools_say_they_are_a_part()
    {
        var admin = host.CreateClient();
        var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "patterns" });
        await using var mcp = await McpTesting.ConnectAsync(host, key);

        foreach (var (words, isPart) in new[] { (WithAHardOne, true), (WithoutOne, false) })
        {
            var (from, to) = await SeedAsync(words);
            foreach (var (tool, name, text) in new[]
            {
                ("logs_search",    "filter", Of),
                ("logs_aggregate", "query",  "select count(*) where " + Of),
                ("logs_query",     "query",  "select Word where " + Of),
            })
            {
                var (answer, isError) = await McpTesting.CallAsync(mcp, tool, new Dictionary<string, object?>
                {
                    [name] = text, ["from"] = from.ToString("O"), ["to"] = to.ToString("O"),
                });
                Assert.False(isError, answer);
                Assert.True(isPart == answer.Contains($"note: PARTIAL — {Reason}. ", StringComparison.Ordinal), $"{tool}: {answer}");
            }

            var (none, _) = await McpTesting.CallAsync(mcp, "logs_search", new Dictionary<string, object?>
            {
                ["filter"] = $"{Of} and K = 2 and Word like '%!'", ["from"] = from.ToString("O"), ["to"] = to.ToString("O"),
            });
            Assert.Contains(isPart ? "No events match in the part of the window that was read." : "No events match in this window.", none);
        }
    }

    [Fact]
    public async Task The_masking_preview_says_it_may_have_missed_the_event()
    {
        var engine = host.Services.GetRequiredService<StorageEngine>();
        Write(engine, Hard, 777_001, DateTimeOffset.UtcNow.AddSeconds(-5));
        foreach (var (number, partial) in new[] { (777_001, true), (777_002, false) })
        {
            using var response = await host.CreateClient().PostAsJsonAsync("/api/mcp/preview", new { filter = $"K = {number} and {Of}" });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(body.GetProperty("found").GetBoolean());
            Assert.Equal(partial, body.GetProperty("partial").GetBoolean());
        }
    }

    /// <summary>The lines a live tail wrote of a pattern that ran out of time.</summary>
    internal sealed class Warnings : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public int OfATail => _lines.Count(static l => l.StartsWith("A live tail may leave out events: ", StringComparison.Ordinal)
                                                       && l.Contains(Reason, StringComparison.Ordinal));

        public ILogger CreateLogger(string categoryName) => new Sink(this);
        public void Dispose() { }

        private sealed class Sink(Warnings log) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogSeverity logLevel) => logLevel == LogSeverity.Warning;
            public void Log<TState>(LogSeverity logLevel, EventId eventId, TState state, Exception? exception,
                                    Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogSeverity.Warning) log._lines.Enqueue(formatter(state, exception));
            }
        }
    }
}
