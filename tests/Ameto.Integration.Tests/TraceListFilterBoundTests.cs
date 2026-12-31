using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Core;
using Ameto.Tracing;
using Ameto.Tracing.Storage;

namespace Ameto.Integration.Tests;

/// <summary>
/// THE TRACE LIST APPLIES ITS DURATION BOUNDS AND STATUSES AS WRITTEN, OR SAYS WHY NOT (D7, #211).
///
/// <para><c>GET /api/traces</c> and <c>/api/traces/stream</c> used to drop, without a word, a
/// bound that was not a whole number above 0 and a status <c>Enum.TryParse</c> could not read: the
/// search ran wider than the one asked. The Traces page sends a fractional bound as it is typed, so
/// "at most 0.5 ms" listed every trace. Now a bound is applied exactly — 0 and a part of a
/// millisecond included — and what cannot be applied is refused, naming the parameter: a 400 with
/// the sentence on REST, a <c>query-error</c> frame on a 200 on the stream, which the page shows in
/// its banner (EventSource never exposes the body of a non-200). An <c>httpStatus</c> with a typo
/// used to match no trace: an empty list, and not a word.</para>
/// </summary>
public sealed class TraceListFilterBoundTests : IClassFixture<AmetoWebAppFactory>
{
    private readonly HttpClient         _client;
    private readonly TraceStorageEngine _traces;

    public TraceListFilterBoundTests(AmetoWebAppFactory factory)
    {
        _client = factory.CreateClient();
        _traces = factory.Services.GetRequiredService<TraceStorageEngine>();
    }

    private const long Ms = 1_000_000L;

    /// <summary>An arbitrary Unix-nanos anchor, exactly on a millisecond boundary.</summary>
    private const long Anchor = 1_700_000_000_000_000_000L;

    /// <summary>Windows 1000 s apart, so no test can see another's traces.</summary>
    private static long BaseOf(int slot) => Anchor + slot * 1_000_000_000_000L;

    private void WriteRootSpan(ulong id, long startNano, long durationNanos,
                               SpanStatusCode status = SpanStatusCode.Ok, short httpStatus = 0)
        => _traces.WriteSpan(new SpanIngestItem
        {
            TraceId           = new TraceId(0, id),
            SpanId            = new SpanId(id),
            ParentSpanId      = default,          // root: no parent
            StartTimeUnixNano = startNano,
            DurationNanos     = durationNanos,
            Name              = "GET /orders",
            ServiceName       = "duration-bounds",
            Kind              = SpanKind.Server,
            Status            = status,
            HttpStatusCode    = httpStatus,
        });

    /// <summary>
    /// One root span per duration, a millisecond apart from <see cref="BaseOf"/> the slot, trace
    /// ids <c>slot·100 + k</c>; the window that holds them, widened by a second on each side.
    /// </summary>
    private string Write(int slot, params long[] durationsNanos)
    {
        long baseNano = BaseOf(slot);
        for (int k = 0; k < durationsNanos.Length; k++)
            WriteRootSpan(Id(slot, k), baseNano + k * Ms, durationsNanos[k]);

        var from = DateTimeOffset.FromUnixTimeMilliseconds(baseNano / Ms - 1000);
        var to   = DateTimeOffset.FromUnixTimeMilliseconds(baseNano / Ms + durationsNanos.Length + 1000);
        return $"from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}";
    }

    /// <summary>A span under the root <see cref="WriteRootSpan"/> gives <paramref name="trace"/>: a child, its id the trace's plus 10 000.</summary>
    private void WriteChildSpan(ulong trace, long startNano, long durationNanos)
        => _traces.WriteSpan(new SpanIngestItem
        {
            TraceId           = new TraceId(0, trace),
            SpanId            = new SpanId(trace + 10_000),
            ParentSpanId      = new SpanId(trace),
            StartTimeUnixNano = startNano,
            DurationNanos     = durationNanos,
            Name              = "SELECT orders",
            ServiceName       = "duration-bounds",
            Kind              = SpanKind.Client,
            Status            = SpanStatusCode.Ok,
        });

    private static ulong Id(int slot, int k) => (ulong)(slot * 100 + k);

    private static string[] Ids(int slot, params int[] ks) =>
        ks.Select(k => new TraceId(0, Id(slot, k)).ToString()).Order(StringComparer.Ordinal).ToArray();

    /// <summary>The trace ids the REST list and the stream answer for one query, each sorted.</summary>
    private async Task<(string[] FromRest, string[] FromStream)> ListBothAsync(string query)
    {
        using var response = await _client.GetAsync($"/api/traces?{query}&limit=100");
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}");
        using var doc = JsonDocument.Parse(body);
        string[] rest = doc.RootElement.EnumerateArray()
            .Select(r => r.GetProperty("traceId").GetString()!).Order(StringComparer.Ordinal).ToArray();

        var capture = await TestHelpers.CaptureSseAsync(_client, $"/api/traces/stream?{query}&max=100");
        Assert.Equal(HttpStatusCode.OK, capture.Status);
        Assert.True(capture.Terminal == "done", $"the stream ended with {capture.Terminal}: {capture.Error}");
        string[] stream = capture.Rows
            .Select(r => r.GetProperty("traceId").GetString()!).Order(StringComparer.Ordinal).ToArray();
        return (rest, stream);
    }

    private async Task AssertListsAsync(string query, string[] expected)
    {
        var (fromRest, fromStream) = await ListBothAsync(query);
        Assert.Equal(expected, fromRest);
        Assert.Equal(expected, fromStream);
    }

    // ── A bound is applied as written ─────────────────────────────────────────

    /// <summary>
    /// "At most 0.5 ms" used to be dropped — not a whole number — and the list held the 0.6 ms
    /// trace. The bound is inclusive: the 0.5 ms trace stays.
    /// </summary>
    [Fact]
    public async Task A_bound_below_a_millisecond_is_applied()
    {
        string window = Write(1, 400_000, 500_000, 600_000);
        await AssertListsAsync($"maxDurationMs=0.5&{window}", Ids(1, 0, 1));
        await AssertListsAsync($"minDurationMs=0.5&{window}", Ids(1, 1, 2));
    }

    /// <summary>"At most 0 ms" is the traces that took no time; it used to be dropped, as 0 is not above 0.</summary>
    [Fact]
    public async Task Zero_is_a_bound()
    {
        string window = Write(2, 0, 1, 2 * Ms);
        await AssertListsAsync($"maxDurationMs=0&{window}", Ids(2, 0));
        await AssertListsAsync($"minDurationMs=0&{window}", Ids(2, 0, 1, 2));
    }

    /// <summary>
    /// A span lasts a whole number of nanoseconds, so 1.5 ns as a minimum is 2 ns and as a maximum
    /// 1 ns: rounded the same way both times, one of the two lists would hold a trace it excludes.
    /// </summary>
    [Fact]
    public async Task A_part_of_a_nanosecond_rounds_so_the_condition_stays_the_one_asked()
    {
        string window = Write(3, 1, 2);
        await AssertListsAsync($"minDurationMs=0.0000015&{window}", Ids(3, 1));
        await AssertListsAsync($"maxDurationMs=0.0000015&{window}", Ids(3, 0));
        await AssertListsAsync($"minDurationMs=0.000001&maxDurationMs=0.000002&{window}", Ids(3, 0, 1));
    }

    /// <summary>An empty parameter is an absent one, as before; white space around a bound is not part of it.</summary>
    [Fact]
    public async Task An_empty_parameter_is_absent()
    {
        string window = Write(4, 1 * Ms, 2 * Ms);
        await AssertListsAsync($"minDurationMs=&maxDurationMs=%20&status=%20&{window}", Ids(4, 0, 1));
        await AssertListsAsync($"minDurationMs=%201.5%09&{window}", Ids(4, 1));
    }

    /// <summary>
    /// A trace lasts as long as its root, so of a row without one the list does not know how long: it
    /// passes neither bound, and says <c>hasRoot: false</c> (#210). It was carried as 0, which every maximum
    /// let through. The root has not arrived yet: a span is written when it ends, and a root ends last.
    /// <para>One whose root is there and began before <c>from</c> is a trace of that time, and none of this
    /// window's, whatever of it started inside.</para>
    /// </summary>
    [Fact]
    public async Task A_row_without_its_root_passes_no_bound()
    {
        long baseNano = BaseOf(6);
        WriteChildSpan(Id(6, 0), baseNano, 2 * Ms);                     // its root not arrived
        WriteRootSpan(Id(6, 1), baseNano - 5_000 * Ms, 10_000 * Ms);    // its root 4 s before the window,
        WriteChildSpan(Id(6, 1), baseNano + Ms, 2 * Ms);                 // its child inside it
        WriteRootSpan(Id(6, 2), baseNano + 2 * Ms, 3 * Ms);             // a whole trace of 3 ms

        var from = DateTimeOffset.FromUnixTimeMilliseconds(baseNano / Ms - 1000);
        var to   = DateTimeOffset.FromUnixTimeMilliseconds(baseNano / Ms + 1000);
        string window = $"from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}";

        await AssertListsAsync($"maxDurationMs=0&{window}",      []);
        await AssertListsAsync($"maxDurationMs=10000&{window}",  Ids(6, 2));
        await AssertListsAsync($"minDurationMs=0&{window}",      Ids(6, 2));
        await AssertListsAsync($"minDurationMs=0.000001&{window}", Ids(6, 2));
        await AssertListsAsync(window, Ids(6, 0, 2));      // no bound: every one of the window
        string wider = $"from={Uri.EscapeDataString(from.AddSeconds(-5).ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}";
        await AssertListsAsync(wider, Ids(6, 0, 1, 2));
        await AssertListsAsync($"minDurationMs=10000&{wider}", Ids(6, 1));

        var whole = new TraceId(0, Id(6, 2)).ToString();
        foreach (var row in await RowsAsync($"/api/traces?{window}&limit=100", $"/api/traces/stream?{window}&max=100"))
            Assert.Equal(row.GetProperty("traceId").GetString() == whole ? (true, 3 * Ms) : (false, 0L),
                         (row.GetProperty("hasRoot").GetBoolean(), row.GetProperty("durationNanos").GetInt64()));
    }

    /// <summary>The rows of the REST answer and, after them, of the stream's, as they were sent.</summary>
    private async Task<List<JsonElement>> RowsAsync(string rest, string stream, object? post = null)
    {
        using var response = post is null ? await _client.GetAsync(rest) : await _client.PostAsJsonAsync(rest, post);
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}");
        List<JsonElement> rows = [.. JsonDocument.Parse(body).RootElement.EnumerateArray()];
        Assert.NotEmpty(rows);

        var capture = await TestHelpers.CaptureSseAsync(_client, stream);
        Assert.True(capture.Terminal == "done", $"the stream ended with {capture.Terminal}: {capture.Error}");
        Assert.Equal(rows.Count, capture.Rows.Count);
        return [.. rows, .. capture.Rows];
    }

    /// <summary>
    /// A TraceQL row is of the spans that matched, and its duration is one of theirs: known, so never
    /// <c>hasRoot: false</c>, which the page reads as "unknown". <c>null</c> where the root did not match —
    /// the query cannot tell whether the trace has one — and <c>true</c> where it did.
    /// </summary>
    [Fact]
    public async Task A_TraceQL_row_of_a_child_keeps_its_name_and_duration_and_does_not_say_it_has_no_root()
    {
        long baseNano = BaseOf(8);
        WriteRootSpan(Id(8, 0), baseNano, 9 * Ms);
        WriteChildSpan(Id(8, 0), baseNano + Ms, 2 * Ms);
        string from = DateTimeOffset.FromUnixTimeMilliseconds(baseNano / Ms - 1000).ToString("O");
        string to   = DateTimeOffset.FromUnixTimeMilliseconds(baseNano / Ms + 1000).ToString("O");

        foreach (var (ql, name, duration, hasRoot) in new[]
                 {
                     ("{ name = \"SELECT orders\" }",           "SELECT orders", 2 * Ms, JsonValueKind.Null),
                     ("{ service = \"duration-bounds\" }", "GET /orders",   9 * Ms, JsonValueKind.True),
                 })
            foreach (var row in await RowsAsync("/api/traces/query",
                         $"/api/traces/query/stream?ql={Uri.EscapeDataString(ql)}&from={Uri.EscapeDataString(from)}&to={Uri.EscapeDataString(to)}&max=10",
                         post: new { query = ql, from, to, limit = 10 }))
                Assert.Equal((name, duration, hasRoot),
                             (row.GetProperty("name").GetString(), row.GetProperty("durationNanos").GetInt64(), row.GetProperty("hasRoot").ValueKind));
    }

    /// <summary>
    /// A CLOSED STORE AND A BOUND IT CANNOT APPLY — which is said first. The REST list reads its filter
    /// before the store, which it asks only after its read (TraceStoreGate): the bound's 400 comes
    /// first, and a filter it can apply meets the store's 503. The stream asks the store before it
    /// opens: its 503 comes before any frame, the bound's query-error included. Pinned as they are.
    /// </summary>
    [Fact]
    public async Task A_closed_store_is_said_after_the_list_s_refusal_and_before_the_stream_s()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<TraceStorageEngine>();
        await engine.ColdLoadCompleted.WaitAsync(TimeSpan.FromSeconds(60));
        await engine.DisposeAsync();   // the store closes; the host is not stopping
        Assert.Equal(QueryAvailability.Closed, engine.Availability);

        using (var refused = await client.GetAsync("/api/traces?minDurationMs=abc"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("minDurationMs \"abc\" is not a number of milliseconds: write it as 250, 0.5 or 1e-3",
                         await refused.Content.ReadAsStringAsync());
        }
        using (var closed = await client.GetAsync("/api/traces?minDurationMs=1"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, closed.StatusCode);
            Assert.Contains("trace store has shut down", await closed.Content.ReadAsStringAsync());
        }
        using (var stream = await client.GetAsync("/api/traces/stream?minDurationMs=abc&max=10", HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, stream.StatusCode);
            Assert.NotEqual("text/event-stream", stream.Content.Headers.ContentType?.MediaType);
            string body = await stream.Content.ReadAsStringAsync();
            Assert.Contains("trace store has shut down", body);
            Assert.DoesNotContain("query-error", body);
            Assert.DoesNotContain("minDurationMs", body);
        }
    }

    /// <summary>The three status names are read in any case, as before.</summary>
    [Fact]
    public async Task A_status_is_read_in_any_case()
    {
        long baseNano = BaseOf(5);
        WriteRootSpan(Id(5, 0), baseNano,      Ms, SpanStatusCode.Ok);
        WriteRootSpan(Id(5, 1), baseNano + Ms, Ms, SpanStatusCode.Error);
        WriteRootSpan(Id(5, 2), baseNano + 2 * Ms, Ms, SpanStatusCode.Unset);
        var from = DateTimeOffset.FromUnixTimeMilliseconds(baseNano / Ms - 1000);
        var to   = DateTimeOffset.FromUnixTimeMilliseconds(baseNano / Ms + 1000);
        string window = $"from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}";

        await AssertListsAsync($"status=error&{window}", Ids(5, 1));
        await AssertListsAsync($"status=OK&{window}",    Ids(5, 0));
        await AssertListsAsync($"status=Unset&{window}", Ids(5, 2));
    }

    /// <summary>
    /// An <c>httpStatus</c> is a class, in any case, or one code; a trace with no HTTP status is in
    /// none. Both ends of a class are in it, and <c>1xx</c> is one: it used to match nothing.
    /// </summary>
    [Fact]
    public async Task An_http_status_is_a_class_or_a_code()
    {
        short[] codes = [0, 100, 199, 200, 299, 300, 399, 400, 404, 499, 500, 599];
        long baseNano = BaseOf(7);
        for (int k = 0; k < codes.Length; k++)
            WriteRootSpan(Id(7, k), baseNano + k * Ms, Ms, httpStatus: codes[k]);
        var from = DateTimeOffset.FromUnixTimeMilliseconds(baseNano / Ms - 1000);
        var to   = DateTimeOffset.FromUnixTimeMilliseconds(baseNano / Ms + 1000);
        string window = $"from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}";

        await AssertListsAsync($"httpStatus=1xx&{window}", Ids(7, 1, 2));
        await AssertListsAsync($"httpStatus=2xx&{window}", Ids(7, 3, 4));
        await AssertListsAsync($"httpStatus=3Xx&{window}", Ids(7, 5, 6));
        await AssertListsAsync($"httpStatus=4xX&{window}", Ids(7, 7, 8, 9));
        await AssertListsAsync($"httpStatus=5XX&{window}", Ids(7, 10, 11));
        await AssertListsAsync($"httpStatus=404&{window}", Ids(7, 8));
        await AssertListsAsync($"httpStatus=100&{window}", Ids(7, 1));
        await AssertListsAsync($"httpStatus=599&{window}", Ids(7, 11));
        await AssertListsAsync($"httpStatus=201&{window}", []);              // a status no trace has is no typo
        await AssertListsAsync($"httpStatus=%20404%09&{window}", Ids(7, 8));
        // empty is absent, and so is white space: every trace, the one without a status too
        await AssertListsAsync($"httpStatus=&{window}",    Ids(7, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11));
        await AssertListsAsync($"httpStatus=%20&{window}", Ids(7, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11));
    }

    // ── What cannot be applied is refused, naming the parameter ───────────────

    public static TheoryData<string, string> Refusals => new()
    {
        { "minDurationMs=abc",  "minDurationMs \"abc\" is not a number of milliseconds: write it as 250, 0.5 or 1e-3" },
        // the sentence quotes the value without the white space around it
        { "minDurationMs=%20abc%09", "minDurationMs \"abc\" is not a number of milliseconds: write it as 250, 0.5 or 1e-3" },
        { "maxDurationMs=-1",   "maxDurationMs \"-1\" is negative, and a span's duration cannot be" },
        { "minDurationMs=1e20", "minDurationMs \"1e20\" is above 9223372036854.775807 ms, the longest a span's duration can be" },
        { "minDurationMs=5&maxDurationMs=2",
          "No span lasts at least 5 ms and at most 2 ms: minDurationMs is above maxDurationMs" },
        // 1.5 ns and 1 ns: one nanosecond as a floor, but the minimum's ceiling is above the maximum's
        { "minDurationMs=0.0000015&maxDurationMs=0.000001",
          "No span lasts at least 0.0000015 ms and at most 0.000001 ms: minDurationMs is above maxDurationMs" },
        // 2 ns and 1.5 ns: the ceilings are equal, the floors are not
        { "minDurationMs=0.000002&maxDurationMs=0.0000015",
          "No span lasts at least 0.000002 ms and at most 0.0000015 ms: minDurationMs is above maxDurationMs" },
        // 1.3 ns to 1.7 ns: no whole nanosecond lies in it
        { "minDurationMs=0.0000013&maxDurationMs=0.0000017",
          "No span lasts at least 0.0000013 ms and at most 0.0000017 ms: minDurationMs and maxDurationMs both fall inside one nanosecond, and a span lasts a whole number of nanoseconds" },
        { "status=Eror", "status \"Eror\" is none of Unset, Ok and Error" },
        // Enum.TryParse read a number as the status it numbers, and "Ok, Error" as one no span has
        { "status=2",    "status \"2\" is none of Unset, Ok and Error" },
        { "status=Ok,%20Error", "status \"Ok, Error\" is none of Unset, Ok and Error" },
        { "httpStatus=abc",       HttpStatusRefusal("abc") },
        { "httpStatus=0xx",       HttpStatusRefusal("0xx") },
        { "httpStatus=6xx",       HttpStatusRefusal("6xx") },
        { "httpStatus=5x",        HttpStatusRefusal("5x") },
        { "httpStatus=5x5",       HttpStatusRefusal("5x5") },
        { "httpStatus=50x",       HttpStatusRefusal("50x") },
        { "httpStatus=99",        HttpStatusRefusal("99") },
        { "httpStatus=600",       HttpStatusRefusal("600") },
        { "httpStatus=0404",      HttpStatusRefusal("0404") },   // int.TryParse read it as 404
        { "httpStatus=-404",      HttpStatusRefusal("-404") },
        { "httpStatus=404,500",   HttpStatusRefusal("404,500") },
        { "httpStatus=5%D9%A0%D9%A0", HttpStatusRefusal("5\u0660\u0660") },   // ARABIC-INDIC zeros: digits, not ASCII ones
        { "httpStatus=%20abc%09", HttpStatusRefusal("abc") },
    };

    private static string HttpStatusRefusal(string text) =>
        $"httpStatus \"{text}\" is neither a class of HTTP statuses, 1xx to 5xx, nor a status from 100 to 599";

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task The_list_refuses_what_it_cannot_apply_with_a_400_naming_it(string query, string sentence)
    {
        using var response = await _client.GetAsync($"/api/traces?{query}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(sentence, await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// The stream refuses on a 200, in a query-error frame, as the TraceQL stream refuses a parse
    /// error: the page shows the frame's text in its banner, and a 400 would reach it as an
    /// anonymous connection failure.
    /// </summary>
    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task The_stream_refuses_in_a_query_error_frame_naming_it(string query, string sentence)
    {
        // No fixture: a refusal is the only frame, and anything else ends the stream with done.
        var capture = await TestHelpers.CaptureSseAsync(_client, $"/api/traces/stream?{query}&max=10");

        Assert.Equal(HttpStatusCode.OK, capture.Status);
        Assert.Empty(capture.Rows);
        Assert.Equal("query-error", capture.Terminal);
        Assert.Equal(1, capture.TerminalCount);
        Assert.Equal(sentence, capture.Error);
    }
}
