using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Tracing;
using Ameto.Tracing.Ingestion;
using Ameto.Tracing.Storage;

namespace Ameto.Integration.Tests;

/// <summary>
/// AN EXCEPTION FROM THE SENDER TO THE PAGE, over the wire at both ends: what a span is sent with to <c>/v1/traces</c> besides its attributes comes with the
/// answer about its trace in brief, and whole from <c>GET /api/traces/{traceId}/spans/{spanId}/events</c>.
///
/// <para>Its own host, as <see cref="TraceReadWholeEndpointTests"/> says why.</para>
/// </summary>
public sealed class SpanEventsEndpointTests : IClassFixture<AmetoWebAppFactory>
{
    /// <summary>Ten minutes ago: what comes over the wire may not say it is from the future (<see cref="A_span_from_the_future_is_found_under_the_time_it_came"/>).</summary>
    private static readonly long Start = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds() * 1_000_000_000L;

    private const string Header = TraceQueryEndpointMapper.TraceIncompleteHeader;

    private readonly HttpClient         _client;
    private readonly TraceStorageEngine _traces;

    public SpanEventsEndpointTests(AmetoWebAppFactory factory)
    {
        _client = factory.CreateClient();
        _traces = factory.Services.GetRequiredService<TraceStorageEngine>();
        _traces.ColdLoadCompleted.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
    }

    private async Task<(HttpStatusCode Status, string? Said, string Body)> Get(string url)
    {
        using var response = await _client.GetAsync(url);
        return (response.StatusCode, response.Headers.TryGetValues(Header, out var said) ? Assert.Single(said) : null, await response.Content.ReadAsStringAsync());
    }

    private const string Stack = "   at Shop.Bank.ChargeAsync()\\n   at Shop.Orders.PayAsync()";

    [Fact]
    public async Task What_a_span_is_sent_with_is_in_the_answers()
    {
        const string trace = "0e0000000000000000000000000000a1";
        string sent = $$$"""
        {"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"orders"}}]},"scopeSpans":[{"spans":[
          {"traceId":"{{{trace}}}","spanId":"00000000000000b1","name":"POST /pay","kind":2,"startTimeUnixNano":"{{{Start}}}","endTimeUnixNano":"{{{Start + 300_000_000}}}",
           "status":{"code":2,"message":"The bank did not answer"},"droppedEventsCount":12,
           "events":[{"timeUnixNano":"{{{Start + 8_100_000}}}","name":"retry.scheduled","attributes":[{"key":"retry.attempt","value":{"intValue":"1"}}]},
                     {"timeUnixNano":"{{{Start + 291_300_000}}}","name":"exception","attributes":[{"key":"exception.type","value":{"stringValue":"System.TimeoutException"}},
                       {"key":"exception.message","value":{"stringValue":"The bank did not answer"}},{"key":"exception.stacktrace","value":{"stringValue":"{{{Stack}}}"}}]}],
           "links":[{"traceId":"0102030405060708090a0b0c0d0e0f10","spanId":"0102030405060708"}]},
          {"traceId":"{{{trace}}}","spanId":"00000000000000b2","parentSpanId":"00000000000000b1","name":"SELECT","kind":3,"startTimeUnixNano":"{{{Start + 1_000_000}}}","endTimeUnixNano":"{{{Start + 2_000_000}}}"}
        ]}]}]}
        """;
        using (var content = new StringContent(sent, Encoding.UTF8, new MediaTypeHeaderValue("application/json")))
            Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync("/v1/traces", content)).StatusCode);
        Assert.True(SpinWait.SpinUntil(() => _traces.HotSpansForTest.Count(static s => s.SpanId.RawValue is 0xB1 or 0xB2) == 2, TimeSpan.FromSeconds(30)));

        await AssertAnswers("in memory");
        _traces.FlushHotTier();
        _traces.WaitForFlushForTest();
        await AssertAnswers("in a file");

        // Whom nobody knows, and what is no id.
        Assert.Equal((HttpStatusCode.NotFound, null, ""), await Get($"/api/traces/{trace}/spans/00000000000000b3/events"));
        Assert.Equal((HttpStatusCode.NotFound, null, ""), await Get($"/api/traces/0e0000000000000000000000000000a2/spans/00000000000000b1/events"));
        Assert.Equal((HttpStatusCode.NotFound, null, ""), await Get($"/api/traces/{trace}/spans/0000000000000000/events"));
        Assert.Equal(HttpStatusCode.BadRequest, (await Get($"/api/traces/{trace}/spans/b1/events")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Get("/api/traces/a1/spans/00000000000000b1/events")).Status);

        async Task AssertAnswers(string where)
        {
            var (status, said, body) = await Get($"/api/traces/{trace}/spans/00000000000000b1/events");
            Assert.True((HttpStatusCode.OK, null) == (status, said), where);
            Assert.Equal("""{"statusMessage":"The bank did not answer","events":[{"name":"retry.scheduled","at":8100000,"attributes":{"retry.attempt":"1"}},"""
                       + """{"name":"exception","at":291300000,"attributes":{"exception.type":"System.TimeoutException","exception.message":"The bank did not answer","exception.stacktrace":" """[..^1]
                       + Stack + """ "}}],"links":[{"traceId":"0102030405060708090a0b0c0d0e0f10","spanId":"0102030405060708","attributes":{}}],"droppedEvents":12,"droppedLinks":0,"leftOutEvents":0,"leftOutLinks":0}"""[1..], body);

            // The span that has nothing answers that, and the trace has a member for none of it.
            (status, said, body) = await Get($"/api/traces/{trace}/spans/00000000000000b2/events");
            Assert.Equal((HttpStatusCode.OK, null, """{"statusMessage":null,"events":[],"links":[],"droppedEvents":0,"droppedLinks":0,"leftOutEvents":0,"leftOutLinks":0}"""), (status, said, body));
            var spans = JsonSerializer.Deserialize<JsonElement>((await Get($"/api/traces/{trace}")).Body);
            Assert.Equal(2, spans.GetArrayLength());
            Assert.EndsWith(""","attributes":{},"statusMessage":"The bank did not answer","eventCount":2,"events":[{"name":"retry.scheduled","at":8100000},{"name":"exception","at":291300000}],"""
                          + """ "exception":{"type":"System.TimeoutException","message":"The bank did not answer"},"linkCount":1}"""[1..], spans[0].GetRawText());
            Assert.EndsWith(""","attributes":{}}""", spans[1].GetRawText());

            // Two traces to compare are two flame graphs: nothing of it is in them, nor in the answer that has one.
            string both = (await Get($"/api/traces/compare?a={trace}&b={trace}")).Body, flames = (await Get($"/api/traces/{trace}/flamegraph")).Body;
            Assert.Equal((4, 2), (Regex.Count(both, "\"spanId\""), Regex.Count(flames, "\"spanId\"")));
            Assert.All(new[] { both, flames }, static answer => Assert.DoesNotMatch("statusMessage|eventCount|\"events\"|\"exception\"|linkCount", answer));

            // And a search finds the trace by any of it.
            foreach (var (filter, found) in new[]
                     {
                         ("event.exception.type = \"system.timeoutexception\"", true), ("event.exception.message =~ \".*did not.*\"", true), ("event:name = retry.scheduled && event.retry.attempt < 2", true),
                         ("statusMessage = \"The bank did not answer\"", true), ("event.exception.stacktrace =~ \"(?s).*Orders.PayAsync.*\"", true), ("event.exception.type != nil && status = error", true),
                         ("event.exception.type = \"System.IO.IOException\"", false), ("event.exception.type != \"System.TimeoutException\"", false), ("statusMessage = nil && status = error", false), (".exception.type != nil", false),
                     })
                Assert.True(found == (await Traces("{ service = orders && " + filter + " }")).Contains(trace), $"{where}: {filter}");
        }
    }

    /// <summary>The traces a TraceQL query lists of the last hour.</summary>
    private async Task<string?[]> Traces(string query)
    {
        using var response = await _client.PostAsJsonAsync("/api/traces/query", new { query, from = DateTimeOffset.UtcNow.AddHours(-1).ToString("O"), to = DateTimeOffset.UtcNow.ToString("O"), limit = 100 });
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        return [.. JsonSerializer.Deserialize<JsonElement>(body).EnumerateArray().Select(static row => row.GetProperty("traceId").GetString())];
    }

    [Fact]
    public async Task What_cannot_be_asked_of_an_event_is_refused_in_words()
    {
        using var response = await _client.PostAsJsonAsync("/api/traces/query", new { query = "{ event:timeSinceStart > 1s }" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("event:name is its name, and an attribute of it is written with a dot, as in event.exception.type", await response.Content.ReadAsStringAsync());
    }

    /// <summary>A span whose events are all gone says that it had some: who sent it dropped them, or they were bytes nobody can read.</summary>
    [Fact]
    public async Task A_span_none_of_whose_events_is_here_says_that_it_had_some()
    {
        const string trace = "0e0000000000000000000000000000c1";
        string sent = $$$"""
        {"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"orders"}}]},"scopeSpans":[{"spans":[
          {"traceId":"{{{trace}}}","spanId":"00000000000000c1","name":"POST /pay","kind":2,"startTimeUnixNano":"{{{Start}}}","endTimeUnixNano":"{{{Start + 300_000_000}}}","droppedEventsCount":12,"links":[{"traceId":"01"}]}
        ]}]}]}
        """;
        using (var content = new StringContent(sent, Encoding.UTF8, new MediaTypeHeaderValue("application/json")))
            Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync("/v1/traces", content)).StatusCode);
        Assert.True(SpinWait.SpinUntil(() => _traces.HotSpansForTest.Any(static s => s.SpanId.RawValue == 0xC1), TimeSpan.FromSeconds(30)));
        Assert.EndsWith(""","attributes":{},"eventCount":0,"events":[],"linkCount":0}]""", (await Get($"/api/traces/{trace}")).Body);
        Assert.Equal("""{"statusMessage":null,"events":[],"links":[],"droppedEvents":12,"droppedLinks":0,"leftOutEvents":0,"leftOutLinks":1}""", (await Get($"/api/traces/{trace}/spans/00000000000000c1/events")).Body);
    }

    /// <summary>
    /// A sender whose clock is two days ahead. Its span is among the newest traces, at the time it was, and not where no window reaches; how long it took and when its events were is what
    /// was sent, and so is the start it says, in an attribute.
    /// </summary>
    [Fact]
    public async Task A_span_from_the_future_is_found_under_the_time_it_came()
    {
        const string trace = "0e0000000000000000000000000000d1";
        long   was   = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 2) * 1_000_000_000 + 7, start = was + 2 * 86_400_000_000_000L;
        string sent = $$$"""
        {"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"clock-ahead"}}]},"scopeSpans":[{"spans":[
          {"traceId":"{{{trace}}}","spanId":"00000000000000d1","name":"POST /pay","kind":2,"startTimeUnixNano":"{{{start}}}","endTimeUnixNano":"{{{start + 300_000_000}}}",
           "attributes":[{"key":"order.id","value":{"stringValue":"o-1"}}],"events":[{"timeUnixNano":"{{{start + 8_100_000}}}","name":"retry.scheduled"}]}
        ]}]}]}
        """;
        using (var content = new StringContent(sent, Encoding.UTF8, new MediaTypeHeaderValue("application/json")))
            Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync("/v1/traces", content)).StatusCode);
        Assert.True(SpinWait.SpinUntil(() => _traces.HotSpansForTest.Any(static s => s.SpanId.RawValue == 0xD1), TimeSpan.FromSeconds(30)));

        string window = $"from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O"))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(5).ToString("O"))}";
        var row = Assert.Single(JsonSerializer.Deserialize<JsonElement>((await Get("/api/traces?service=clock-ahead&" + window)).Body).EnumerateArray().ToArray());
        Assert.Equal(trace, row.GetProperty("traceId").GetString());
        var span = Assert.Single(JsonSerializer.Deserialize<JsonElement>((await Get($"/api/traces/{trace}")).Body).EnumerateArray().ToArray());
        foreach (var said in new[] { row, span })
        {
            Assert.Equal(was, said.GetProperty("startTimeUnixNano").GetInt64());
            Assert.Equal(300_000_000, said.GetProperty("durationNanos").GetInt64());
        }
        string saidStart = DateTime.UnixEpoch.AddSeconds(start / 1_000_000_000).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + ".000000007Z";
        Assert.Equal($$"""{"order.id":"o-1","ameto.start_clamped":"{{saidStart}}"}""", span.GetProperty("attributes").GetRawText());
        Assert.Equal("""[{"name":"retry.scheduled","at":8100000}]""", span.GetProperty("events").GetRawText());
    }

    /// <summary>A span that is in no file that can be read is not found, and the answer says that this is no proof that there is none.</summary>
    [Fact]
    public async Task A_span_of_a_file_that_cannot_be_read_is_not_found_and_the_answer_says_so()
    {
        var id = new TraceId(0xE100, 1);
        _traces.WriteSpan(new SpanIngestItem { TraceId = id, SpanId = new SpanId(1), StartTimeUnixNano = Start + 86_400_000_000_000L * 40, DurationNanos = 5, Name = "op", ServiceName = "orders" });
        _traces.FlushHotTier();
        _traces.WaitForFlushForTest();
        foreach (var file in _traces.ColdSegmentsForTest) file.ReadingForTest = static _ => throw new IOException("not now");
        try { Assert.Equal((HttpStatusCode.NotFound, "retry", ""), await Get($"/api/traces/{id}/spans/0000000000000001/events")); }
        finally { foreach (var file in _traces.ColdSegmentsForTest) file.ReadingForTest = null; }
        Assert.Equal(HttpStatusCode.OK, (await Get($"/api/traces/{id}/spans/0000000000000001/events")).Status);
    }
}
