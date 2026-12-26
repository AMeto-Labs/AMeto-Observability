using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Ameto.Integration.Tests;

/// <summary>
/// A search that cannot run has to say so. Both stream endpoints used to set the SSE
/// headers and flush BEFORE parsing anything, so a malformed date or a filter with a
/// syntax error arrived as 200 OK followed by a stream that stopped — indistinguishable
/// from "no results" — while the parser's own diagnostic was right there. Everything that
/// can be rejected is now checked before the response is committed.
/// </summary>
public sealed class QueryValidationTests : IClassFixture<AmetoWebAppFactory>
{
    private readonly HttpClient _client;

    public QueryValidationTests(AmetoWebAppFactory factory) => _client = factory.CreateClient();

    private static async Task<string> ErrorOf(HttpResponseMessage resp)
    {
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("error").GetString() ?? "";
    }

    /// <summary>An unclosed group — the parser's own <c>Expected RParen</c>.</summary>
    private const string BadFilter = "(@l = 'Error'";

    [Fact]
    public async Task A_filter_with_a_syntax_error_is_400_with_the_parser_message()
    {
        var resp = await _client.GetAsync("/api/events?filter=" + Uri.EscapeDataString(BadFilter));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("Invalid filter", await ErrorOf(resp), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_invalid_regex_is_reported_as_a_filter_error_not_a_dead_stream()
    {
        var resp = await _client.GetAsync(
            "/api/events?filter=" + Uri.EscapeDataString("regexMatch(Region, '([unclosed')"));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("Invalid filter", await ErrorOf(resp), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("from=not-a-date", "from")]
    [InlineData("to=yesterday",    "to")]
    public async Task A_malformed_timestamp_names_the_parameter(string query, string expectedName)
    {
        var resp = await _client.GetAsync($"/api/events?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains(expectedName, await ErrorOf(resp), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_inverted_window_is_rejected_rather_than_silently_returning_nothing()
    {
        var resp = await _client.GetAsync(
            "/api/events?from=2026-08-02T00:00:00Z&to=2026-08-01T00:00:00Z");

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("later than", await ErrorOf(resp), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_live_tail_validates_before_it_opens_the_stream()
    {
        var resp = await _client.GetAsync("/api/events/live?filter=" + Uri.EscapeDataString(BadFilter));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("Invalid filter", await ErrorOf(resp), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // The parser used to stop reading at the first thing it did not understand and run what
    // it had. Each of these was a 200 with results — for a query nobody wrote.
    [InlineData("@l = 'Error' Region = 'eu'", "and")]           // two clauses, no 'and'
    [InlineData("Level = ", "Expected a value")]                // became "Level is absent"
    [InlineData("@l in [Error, Fatal]", "property name")]       // unquoted items became nulls
    [InlineData("sum(Elapsed) > 5", "Unknown function")]        // searched the text for "sum"
    public async Task A_filter_the_parser_can_only_guess_at_is_refused(string filter, string expected)
    {
        var resp = await _client.GetAsync("/api/events?filter=" + Uri.EscapeDataString(filter));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains(expected, await ErrorOf(resp), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_level_selectors_own_filter_is_accepted()
    {
        // `@l <> 'Debug'` is what the events page writes when five of six levels are
        // selected. There was no <> operator, so the server read it as an is-absent test on
        // @l and answered with nothing — a blank page from a click in the level list.
        var resp = await _client.GetAsync(
            "/api/events?count=1&filter=" + Uri.EscapeDataString("@l <> 'Debug'"));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Theory]
    // The filter box is also the search box, and the documented contract is that anything
    // which is not an expression is free text. Refusing a half-written EXPRESSION must not
    // turn into refusing a paste.
    [InlineData("GET /api/orders/123")]
    [InlineData("NullReferenceException: Object reference not set")]
    [InlineData("could not connect to host")]
    [InlineData("Error timeout")]
    [InlineData("at Ameto.Query.FilterParser.Parse(String filter)")]
    // `select` is not a keyword either. Claiming every query that starts with the word for the
    // aggregation grammar would turn an ordinary search into a parse error — only `select`
    // followed by an aggregate name and its parenthesis is unmistakable enough to claim.
    [InlineData("select the cheapest plan")]
    [InlineData("select count")]
    public async Task Pasted_text_is_searched_for_rather_than_refused(string filter)
    {
        var resp = await _client.GetAsync("/api/events?count=1&filter=" + Uri.EscapeDataString(filter));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task An_alert_rule_cannot_be_saved_with_a_filter_that_will_not_compile()
    {
        // It used to be stored happily and then fail on every tick for ever after: the
        // evaluator logs a warning per rule and moves on, so a rule that can never fire looks
        // exactly like one that has not fired.
        var resp = await _client.PostAsJsonAsync("/api/alerts", new
        {
            name      = "unparseable",
            source    = "Log",
            threshold = 1.0,
            filter    = "@l = 'Error' Region = 'eu'",
            channels  = Array.Empty<object>(),
        });

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("Invalid filter", await ErrorOf(resp), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_alert_rule_cannot_count_an_aggregation()
    {
        // A rule counts events against a threshold; an aggregation is a table. The evaluator
        // would read this as free text, match nothing, and leave a rule that can never fire —
        // which looks exactly like one that has not fired yet.
        var resp = await _client.PostAsJsonAsync("/api/alerts", new
        {
            name      = "aggregating-rule",
            source    = "Log",
            threshold = 1.0,
            filter    = "select count(*) group by ['service.name']",
            channels  = Array.Empty<object>(),
        });

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("aggregation", await ErrorOf(resp), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_valid_query_still_streams()
    {
        var resp = await _client.GetAsync("/api/events?count=1&filter=" + Uri.EscapeDataString("@l = 'Error'"));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("text/event-stream", resp.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task The_counts_chart_rejects_an_inverted_window_like_every_other_endpoint()
    {
        // It used to swap them silently, answering a different question than the one asked.
        var resp = await _client.GetAsync(
            "/api/events/counts?from=2026-08-02T00:00:00Z&to=2026-08-01T00:00:00Z");

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("later than", await ErrorOf(resp), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("/api/spans/00000000000000ff/logs?from=not-a-date")]
    [InlineData("/api/traces/000000000000000000000000000000ff/logs?to=whenever")]
    [InlineData("/api/events/counts?from=nope")]
    public async Task Every_query_endpoint_names_a_malformed_timestamp(string url)
    {
        var resp = await _client.GetAsync(url);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("ISO-8601", await ErrorOf(resp), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Diagnostics_reports_what_ingest_accepted_and_why_it_dropped()
    {
        // Overload used to be invisible server-side: a client saw its own "dropped" count
        // and nobody could see the ring filling, let alone which limit was hit.
        var resp = await _client.GetAsync("/api/diagnostics");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        foreach (var field in new[]
                 {
                     "ingestAcceptedTotal", "ingestDroppedOversized",
                     // What a request gave up on for want of room, how often one had to wait, an
                     // event no tier can hold, and a WAL that refused an append.
                     "ingestNotWritten", "ingestNotWrittenCancelled", "ingestRoomWaits", "ingestRefusedTooLarge", "ingestTruncated", "ingestWalAppendFailures",
                     "ingestWriteFaults",
                     // The spill: its backlog on disk, and its traffic (whether ingest is in it, below).
                     "logsSpillFilesPending", "logsSpillFilesOpened",
                     "logsSpilledEvents", "logsDespilledEvents",
                     // Request bodies parked by IngestBufferPool, and the budget that caps them.
                     "ingestBufferPooledBytes", "ingestBufferBudgetBytes",
                     // Index build: rows written without their @x.* terms.
                     "indexMalformedExceptionPayloads",
                     // Pages whose rows had more entries than a page's filters are sized for, and groups whose lists were cut.
                     "indexOverfullPages", "indexGroupsWithCutLists",
                     // Inside logsStorageBytes, and the one part of it retention will never free.
                     "logsQuarantinedBytes",
                     // Inside it too: logs of an older segment format, which retention frees by itself.
                     "logsOldFormatBytes",
                     // And the old files kept as copies once they are written again; the counters of that work.
                     "logsMigratedCopyBytes", "logsMigrationWaitingFiles", "logsMigrationWaitingBytes", "logsMigrationLeftFiles",
                     "logsMigratedFiles", "logsMigratedEvents", "logsMigrationLeftOutEvents",
                 })
        {
            Assert.True(json.TryGetProperty(field, out var value), $"missing '{field}'");
            Assert.True(value.GetInt64() >= 0, $"'{field}' should be a non-negative counter");
        }

        // Whether ingest is spilling right now: a flag, and not on a server nothing is overloading.
        Assert.False(json.GetProperty("logsSpilling").GetBoolean());

        // The migration of older-format log files: on by default, and with none here it waits for nothing.
        Assert.Contains(json.GetProperty("logsMigrationState").GetString(), new[] { "idle", "waiting" });
        Assert.Equal(0, json.GetProperty("logsMigrationWaitingFiles").GetInt64());
        Assert.Equal(0, json.GetProperty("logsMigratedFiles").GetInt64());

        // The cache of decoded segment indexes went with the index that named rows, and the
        // pools of its builder with it: their figures are absent, not zero (docs/API.md says so).
        foreach (var gone in new[]
                 {
                     "indexCacheEntries", "indexCacheBytes", "indexCacheBudgetBytes", "indexCacheHits", "indexCacheMisses",
                     "indexCacheIdleEvicted", "indexCacheNativeBytes", "indexCacheNativeBudgetBytes",
                     "indexCacheShedEvicted", "indexCacheNativeEvicted", "indexCacheStaleReplaced",
                     "indexBuildPooledBytes",
                 })
            Assert.False(json.TryGetProperty(gone, out _), $"'{gone}' describes the removed index cache");

        // The log ingest ring is gone, and so are the figures that described it.
        foreach (var gone in new[] { "ingestPending", "ingestCapacity", "ingestSlabCapacity", "ingestDroppedNoSlab", "ingestArenaBytes" })
            Assert.False(json.TryGetProperty(gone, out _), $"'{gone}' describes the removed ingest ring");
    }

    // ── The validation endpoint the browser falls back to ─────────────────────
    // EventSource cannot read the body of a non-200, so the UI asks here when a stream
    // dies before delivering anything.

    [Fact]
    public async Task Validate_reports_ok_for_a_usable_query()
    {
        var resp = await _client.GetAsync(
            "/api/events/validate?filter=" + Uri.EscapeDataString("@l = 'Error' and contains(@mt, 'x')"));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task Validate_returns_the_same_diagnostic_the_stream_refused_with()
    {
        string bad = Uri.EscapeDataString(BadFilter);
        var stream   = await _client.GetAsync($"/api/events?filter={bad}");
        var validate = await _client.GetAsync($"/api/events/validate?filter={bad}");

        Assert.Equal(HttpStatusCode.BadRequest, stream.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, validate.StatusCode);
        Assert.Equal(await ErrorOf(stream), await ErrorOf(validate));
    }
}
