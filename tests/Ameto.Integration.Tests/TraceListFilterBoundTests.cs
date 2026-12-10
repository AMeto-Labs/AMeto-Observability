using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Tracing;
using Ameto.Tracing.Storage;

namespace Ameto.Integration.Tests;

/// <summary>
/// THE TRACE LIST APPLIES ITS DURATION BOUNDS AND STATUS AS WRITTEN, OR SAYS WHY NOT (D7).
///
/// <para><c>GET /api/traces</c> and <c>/api/traces/stream</c> used to drop, without a word, a
/// bound that was not a whole number above 0 and a status <c>Enum.TryParse</c> could not read: the
/// search ran wider than the one asked. The Traces page sends a fractional bound as it is typed, so
/// "at most 0.5 ms" listed every trace. Now a bound is applied exactly — 0 and a part of a
/// millisecond included — and what cannot be applied is refused, naming the parameter: a 400 with
/// the sentence on REST, a <c>query-error</c> frame on a 200 on the stream, which the page shows in
/// its banner (EventSource never exposes the body of a non-200).</para>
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
                               SpanStatusCode status = SpanStatusCode.Ok)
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
          "No span lasts at least 0.0000013 ms and at most 0.0000017 ms: both fall inside one nanosecond, and a span lasts a whole number of nanoseconds" },
        { "status=Eror", "status \"Eror\" is none of Unset, Ok and Error" },
        // Enum.TryParse read a number as the status it numbers, and "Ok, Error" as one no span has
        { "status=2",    "status \"2\" is none of Unset, Ok and Error" },
    };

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
