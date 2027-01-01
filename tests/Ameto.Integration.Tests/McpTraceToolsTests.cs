using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ameto.Core;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using MessagePack;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;

namespace Ameto.Integration.Tests;

/// <summary>
/// What the trace tests share: spans written straight into the trace engine — attributes of
/// every msgpack type, exactly as the test names them — and profiles offered the trace tools.
/// </summary>
internal static class McpTraceTesting
{
    public const long Ms = 1_000_000L;

    public static readonly string[] TraceTools = ["traces_overview", "traces_search", "traces_get", "traces_fields"];

    public static TraceStorageEngine Engine(AmetoWebAppFactory host) => host.Services.GetRequiredService<TraceStorageEngine>();

    /// <summary>Waits out the trace store's start: an answer while it still reads its disk says so in a note.</summary>
    public static async Task ReadyAsync(AmetoWebAppFactory host)
    {
        var engine  = Engine(host);
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (engine.Availability != QueryAvailability.Available)
        {
            Assert.True(waiting.Elapsed < TimeSpan.FromSeconds(30), $"the trace store is still {engine.Availability}");
            await Task.Delay(20);
        }
    }

    public static TraceId NewTraceId()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        bytes[15] |= 1;
        return TraceId.Parse(bytes);
    }

    public static SpanId NewSpanId() => new(BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)) | 1);

    /// <summary>A start <paramref name="ago"/> before now, on a whole millisecond.</summary>
    public static long Ago(TimeSpan ago) => (DateTimeOffset.UtcNow - ago).ToUnixTimeMilliseconds() * Ms;

    /// <summary>The start as the trace tools write it.</summary>
    public static string Stamp(long nano) =>
        DateTimeOffset.FromUnixTimeMilliseconds(nano / Ms).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    public sealed record Span(TraceId Trace, SpanId Id, string Service, string Name, long Start)
    {
        public SpanId         Parent     { get; init; }
        public long           Duration   { get; init; } = 10 * Ms;
        public SpanStatusCode Status     { get; init; } = SpanStatusCode.Ok;
        public SpanKind       Kind       { get; init; } = SpanKind.Server;
        public short          HttpStatus { get; init; }
        public (string Key, object? Value)[] Attributes { get; init; } = [];
    }

    public static void Write(AmetoWebAppFactory host, params Span[] spans)
    {
        var engine = Engine(host);
        foreach (var s in spans)
            Assert.True(engine.WriteSpan(new SpanIngestItem
            {
                TraceId           = s.Trace,
                SpanId            = s.Id,
                ParentSpanId      = s.Parent,
                StartTimeUnixNano = s.Start,
                DurationNanos     = s.Duration,
                Name              = s.Name,
                ServiceName       = s.Service,
                Kind              = s.Kind,
                Status            = s.Status,
                HttpStatusCode    = s.HttpStatus,
                AttributesBytes   = Attributes(s.Attributes),
            }), "the trace engine did not take the span");
    }

    /// <summary>One msgpack map, each value in the type the test gave it.</summary>
    public static byte[] Attributes(params (string Key, object? Value)[] attributes)
    {
        if (attributes.Length == 0) return [];
        var buffer = new ArrayBufferWriter<byte>();
        var w = new MessagePackWriter(buffer);
        w.WriteMapHeader(attributes.Length);
        foreach (var (key, value) in attributes)
        {
            w.Write(key);
            Value(ref w, value);
        }
        w.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static void Value(ref MessagePackWriter w, object? value)
    {
        switch (value)
        {
            case null:     w.WriteNil(); break;
            case string s: w.Write(s); break;
            case bool b:   w.Write(b); break;
            case int i:    w.Write(i); break;
            case long l:   w.Write(l); break;
            case ulong u:  w.Write(u); break;
            case float f:  w.Write(f); break;
            case double d: w.Write(d); break;
            case byte[] bin: w.Write(bin); break;
            case List<object?> list:
                w.WriteArrayHeader(list.Count);
                foreach (object? item in list) Value(ref w, item);
                break;
            case Dictionary<string, object?> map:
                w.WriteMapHeader(map.Count);
                foreach (var (k, v) in map) { w.Write(k); Value(ref w, v); }
                break;
            default: throw new ArgumentException($"No msgpack form for {value.GetType().Name}");
        }
    }

    /// <summary>A profile offered the four trace tools and logs_search.</summary>
    public static Task<(string Id, string Key)> ProfileAsync(
        HttpClient admin, string name, string[] services, string mode = "standard", string[]? tools = null) =>
        McpTesting.CreateProfileAsync(admin, new { name, services, maskingMode = mode, tools = tools ?? [.. TraceTools, "logs_search"] });

    public static async Task<JsonElement> RuleAsync(HttpClient admin, object rule)
    {
        using var response = await admin.PostAsJsonAsync("/api/mcp/rules", rule);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public static Task<(string Text, bool IsError)> Call(McpClient client, string tool, params (string Key, object? Value)[] args) =>
        McpTesting.CallAsync(client, tool, args.ToDictionary(static a => a.Key, static a => a.Value));

    /// <summary>The token an answer shows for <paramref name="attribute"/>, from a traces_get line.</summary>
    public static string TokenOf(string answer, string attribute)
    {
        var match = Regex.Match(answer, "^\\s+" + Regex.Escape(attribute) + " = (h:[0-9a-f]{12})$", RegexOptions.Multiline);
        Assert.True(match.Success, $"no token for {attribute} in:\n{answer}");
        return match.Groups[1].Value;
    }
}

/// <summary>
/// The trace tools end to end: a profile key, an MCP client, spans in the engine, and what an
/// answer may and may not contain — the rules for traces, the scope of a profile's services
/// down to the numbers an answer is made of, tokens across both tiers, and the cursor.
/// </summary>
public sealed class McpTraceToolsTests(AmetoWebAppFactory host) : IClassFixture<AmetoWebAppFactory>
{
    private static Task<(string Text, bool IsError)> Call(McpClient client, string tool, params (string Key, object? Value)[] args) =>
        McpTraceTesting.Call(client, tool, args);

    // ── Who is offered what ───────────────────────────────────────────────────

    [Theory]
    [InlineData(McpTesting.Stateless)]
    [InlineData(McpTesting.Handshake)]
    public async Task TheTraceTools_AreOfferedWhereNamed_AndTheInstructionsSpeakOfWhatIsOffered(string protocol)
    {
        var admin = host.CreateClient();
        var (_, logsOnly)   = await McpTesting.CreateProfileAsync(admin, new { name = "logs by default " + protocol });
        var (_, both)       = await McpTraceTesting.ProfileAsync(admin, "logs and traces " + protocol, []);
        var (_, tracesOnly) = await McpTesting.CreateProfileAsync(admin, new { name = "traces only " + protocol, tools = McpTraceTesting.TraceTools });

        await using (var client = await McpTesting.ConnectAsync(host, logsOnly, protocol))
        {
            // A profile made without a list of tools is given the log tools, and no other.
            Assert.Equal(
                ["logs_aggregate", "logs_context", "logs_fields", "logs_overview", "logs_query", "logs_search"],
                (await client.ListToolsAsync()).Select(static t => t.Name).Order(StringComparer.Ordinal));
            Assert.Contains("Ameto log tools", client.ServerInstructions);
            Assert.DoesNotContain("traces_", client.ServerInstructions);
        }

        await using (var client = await McpTesting.ConnectAsync(host, both, protocol))
        {
            Assert.Equal(
                McpTraceTesting.TraceTools.Append("logs_search").Order(StringComparer.Ordinal),
                (await client.ListToolsAsync()).Select(static t => t.Name).Order(StringComparer.Ordinal));
            Assert.Contains("Ameto log tools", client.ServerInstructions);
            Assert.Contains("Ameto trace tools", client.ServerInstructions);
        }

        await using (var client = await McpTesting.ConnectAsync(host, tracesOnly, protocol))
        {
            Assert.Equal(
                McpTraceTesting.TraceTools.Order(StringComparer.Ordinal),
                (await client.ListToolsAsync()).Select(static t => t.Name).Order(StringComparer.Ordinal));
            Assert.DoesNotContain("Ameto log tools", client.ServerInstructions);
            Assert.Contains("Ameto trace tools", client.ServerInstructions);
        }
    }

    // ── What an answer contains ───────────────────────────────────────────────

    [Fact]
    public async Task ASearch_ShowsWhatTheRulesLeave_AndATokenFindsItsTrace_InTheHotTierAndInTheCold()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        await McpTraceTesting.RuleAsync(admin, new { field = "shop.customer", action = "hash", services = new[] { service } });
        await McpTraceTesting.RuleAsync(admin, new { field = "shop.amount",   action = "hash", services = new[] { service } });

        var trace = McpTraceTesting.NewTraceId();
        var other = McpTraceTesting.NewTraceId();
        long start = McpTraceTesting.Ago(TimeSpan.FromMinutes(5));
        McpTraceTesting.Write(host,
            new(trace, McpTraceTesting.NewSpanId(), service, "POST /pay", start)
            {
                Attributes = [("http.route", "/pay"), ("shop.customer", "cust-8812"), ("shop.amount", 4111111111111111L), ("shop.note", "card 4111 1111 1111 1111")],
            },
            new(other, McpTraceTesting.NewSpanId(), service, "POST /pay", start + McpTraceTesting.Ms)
            {
                Attributes = [("http.route", "/pay"), ("shop.customer", "cust-0001"), ("shop.amount", 12L)],
            });

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "search", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        var (found, error) = await Call(client, "traces_search", ("filter", "{ .http.route = \"/pay\" }"));
        Assert.False(error, found);
        Assert.Contains("2 traces", found);
        Assert.Contains(trace.ToString(), found);
        Assert.Contains(other.ToString(), found);
        Assert.Contains("end of results", found);

        var (tree, treeError) = await Call(client, "traces_get", ("trace", trace.ToString()));
        Assert.False(treeError, tree);
        foreach (string secret in (string[])["cust-8812", "4111111111111111", "4111 1111 1111 1111"])
            Assert.DoesNotContain(secret, tree);
        Assert.Contains("http.route = /pay", tree);
        string customer = McpTraceTesting.TokenOf(tree, "shop.customer");
        string amount   = McpTraceTesting.TokenOf(tree, "shop.amount");

        // A hidden attribute is not ordered against anything: a few such questions are a binary search.
        var (ordered, orderedError) = await Call(client, "traces_search", ("filter", "{ .shop.amount > 100 }"));
        Assert.True(orderedError, ordered);
        Assert.Contains("hidden", ordered);

        // The token is the value's own: it finds its trace and not the other, read from the hot
        // tier and, once flushed, from the cold — where a number's text must still be the same.
        foreach (bool cold in (bool[])[false, true])
        {
            if (cold) McpTraceTesting.Engine(host).FlushHotTier();
            foreach (string filter in (string[])[$"{{ .shop.customer = \"{customer}\" }}", $"{{ .shop.amount = \"{amount}\" }}"])
            {
                var (byToken, byTokenError) = await Call(client, "traces_search", ("filter", filter));
                Assert.False(byTokenError, byToken);
                Assert.Contains("1 trace ", byToken);
                Assert.Contains(trace.ToString(), byToken);
                Assert.DoesNotContain(other.ToString(), byToken);
            }
        }
    }

    /// <summary>
    /// A number's token stands for the text the engine compares the stored number by: the long's
    /// own digits, the double's shortest round trip — "-0", "1E+20", a float widened to double.
    /// Each value is a trace of its own, beside a decoy one step away, read hot and cold.
    /// </summary>
    [Fact]
    public async Task ANumbersToken_FindsThatNumberAndNoNeighbour_OfEveryNumberType_HotAndCold()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        await McpTraceTesting.RuleAsync(admin, new { field = "n.value", action = "hash", services = new[] { service } });

        (object Value, object Decoy)[] cases =
        [
            (9007199254740993L, 9007199254740992L),                 // past 2^53: a double would make them one
            (4111111111111111L, 4111111111111112L),
            (-5, -6),
            (4111111111111111.0, 4111111111111112.0),               // a whole double with a card's digits
            (1e20, 1.0000000000000002e20),
            (-0.0, 0.0),
            (0.1f, 0.1),                                            // a float32, read widened
            (2.5, 2.25),
            (ulong.MaxValue - 1, ulong.MaxValue),                   // past long: the engine finds no number there
        ];

        long start = McpTraceTesting.Ago(TimeSpan.FromMinutes(20));
        var traces = new List<(TraceId Trace, TraceId Decoy, object Value)>();
        foreach (var (value, decoy) in cases)
        {
            var trace = McpTraceTesting.NewTraceId();
            var twin  = McpTraceTesting.NewTraceId();
            start += 10 * McpTraceTesting.Ms;
            McpTraceTesting.Write(host,
                new(trace, McpTraceTesting.NewSpanId(), service, "measure", start) { Attributes = [("n.value", value)] },
                new(twin,  McpTraceTesting.NewSpanId(), service, "measure", start + McpTraceTesting.Ms) { Attributes = [("n.value", decoy)] });
            traces.Add((trace, twin, value));
        }

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "numbers", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        var tokens = new List<string>();
        foreach (var (trace, _, value) in traces)
        {
            var (tree, error) = await Call(client, "traces_get", ("trace", trace.ToString()));
            Assert.False(error, tree);
            tokens.Add(McpTraceTesting.TokenOf(tree, "n.value"));
        }

        foreach (bool cold in (bool[])[false, true])
        {
            if (cold) McpTraceTesting.Engine(host).FlushHotTier();
            for (int i = 0; i < traces.Count; i++)
            {
                var (trace, decoy, value) = traces[i];
                var (answer, error) = await Call(client, "traces_search", ("filter", $"{{ .n.value = \"{tokens[i]}\" }}"));
                Assert.False(error, answer);
                Assert.DoesNotContain(decoy.ToString(), answer);
                if (value is ulong)
                    // An unsigned past long is no value the engine compares at all: not found, and never another one.
                    Assert.Contains("No traces match", answer);
                else
                    Assert.True(answer.Contains(trace.ToString()), $"{value} ({(cold ? "cold" : "hot")}) not found by its token:\n{answer}");
            }
        }
    }

    // ── A profile's services ──────────────────────────────────────────────────

    [Fact]
    public async Task AProfileOfOneService_IsShownItsOwnSpans_AndNumbersMadeOfThemAlone()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string a = McpTesting.NewService(), b = McpTesting.NewService(), c = McpTesting.NewService();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(7));
        var trace = McpTraceTesting.NewTraceId();
        var onlyB = McpTraceTesting.NewTraceId();
        SpanId sb = McpTraceTesting.NewSpanId(), sa = McpTraceTesting.NewSpanId(), sc = McpTraceTesting.NewSpanId(), sb2 = McpTraceTesting.NewSpanId();

        // B calls A calls C. B starts first, lasts longest and fails; so does C. A alone is ok.
        McpTraceTesting.Write(host,
            new(trace, sb, b, "b-entry-secret", t0) { Duration = 100 * McpTraceTesting.Ms, Status = SpanStatusCode.Error, Attributes = [("b.only.key", "b-value-xyz")] },
            new(trace, sa, a, "a-handler", t0 + 10 * McpTraceTesting.Ms) { Parent = sb, Duration = 20 * McpTraceTesting.Ms, Attributes = [("a.key", "a-value")] },
            new(trace, sc, c, "c-db-secret", t0 + 15 * McpTraceTesting.Ms) { Parent = sa, Duration = 5 * McpTraceTesting.Ms, Status = SpanStatusCode.Error, Kind = SpanKind.Client, Attributes = [("c.only.key", "c-value")] },
            new(onlyB, sb2, b, "b-alone", t0 + 30 * McpTraceTesting.Ms) { Duration = 7 * McpTraceTesting.Ms });

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "one service", [a]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        // Nothing of B's or C's in any answer: names, services, attributes, values, span ids.
        string[] foreign = [b, c, "b-entry-secret", "c-db-secret", "b.only.key", "b-value-xyz", "c.only.key", "c-value", "b-alone",
                            sb.ToString(), sc.ToString(), sb2.ToString(), onlyB.ToString()];
        void NothingForeign(string answer)
        {
            foreach (string marker in foreign) Assert.DoesNotContain(marker, answer);
        }

        var (search, searchError) = await Call(client, "traces_search");
        Assert.False(searchError, search);
        NothingForeign(search);
        // The trace is found by A's span, and its row is A's: one span, 20 ms, ok — not B's 100 ms error.
        string row = search.Split('\n').Single(l => l.StartsWith(trace.ToString(), StringComparison.Ordinal));
        Assert.Matches($@"^{trace}\s+{Regex.Escape(McpTraceTesting.Stamp(t0 + 10 * McpTraceTesting.Ms))}\s+20 ms\s+{a}\s+a-handler\s+ok\s+1\s+{a}$", row);

        var (tree, treeError) = await Call(client, "traces_get", ("trace", trace.ToString()));
        Assert.False(treeError, tree);
        NothingForeign(tree);
        Assert.StartsWith($"trace {trace} · {McpTraceTesting.Stamp(t0 + 10 * McpTraceTesting.Ms)} UTC · 20 ms · 1 span · services: {a}\n", tree);
        Assert.DoesNotContain("error", tree, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("spans of services this profile does not see are not shown", tree);
        Assert.Contains($"[{sa}] {a} server +0 ns 20 ms ok: a-handler", tree);

        // A trace made only of B's spans does not exist for the profile, nor does B's span in A's trace.
        var (none, noneError) = await Call(client, "traces_get", ("trace", onlyB.ToString()));
        Assert.True(noneError, none);
        Assert.Contains("There is no trace with this id", none);
        var (bySpan, bySpanError) = await Call(client, "traces_get", ("trace", trace.ToString()), ("span", sc.ToString()));
        Assert.True(bySpanError, bySpan);
        Assert.Contains("among the spans this profile sees", bySpan);

        // A filter about B finds nothing — the scope is part of the question, not a cut of the answer.
        // Asked for B alone, it is answered at once, as for a service that does not exist.
        foreach (string filter in (string[])[$"{{ service = \"{b}\" }}", $"{{ service = \"{b}\" || name = \"b-alone\" }}"])
        {
            var (byB, byBError) = await Call(client, "traces_search", ("filter", filter));
            Assert.False(byBError, byB);
            Assert.Contains("No traces match", byB);
            Assert.DoesNotContain("b-alone", byB.Replace(filter, "", StringComparison.Ordinal));
        }
        var (errors, errorsError) = await Call(client, "traces_search", ("filter", "{ status = error }"));
        Assert.False(errorsError, errors);
        Assert.DoesNotContain(trace.ToString(), errors);

        var (fields, fieldsError) = await Call(client, "traces_fields");
        Assert.False(fieldsError, fields);
        NothingForeign(fields);
        Assert.Contains("a.key", fields);

        // The overview counts from what the files say of themselves — the per-service numbers and
        // the calls between services — so the spans are flushed to one first. A's numbers are its
        // one span's; no call is shown, since each of them has an end the profile does not see.
        McpTraceTesting.Engine(host).FlushHotTier();
        var (overview, overviewError) = await Call(client, "traces_overview");
        Assert.False(overviewError, overview);
        NothingForeign(overview);
        Assert.Matches($@"(?m)^{a}\s+1\s+0\s+0%\s+20 ms\s+20 ms\s+20 ms$", overview);   // one span of 20 ms: every percentile is its
        Assert.DoesNotContain("calls between services", overview);
        // The counts by service are the window's — a segment an edge cuts is read span by span at
        // the edge — and the answer says what they vouch for: the server here holds other tests'
        // segments, and whether a read placed every span by its own start is the store's to say. No
        // call is shown, and nothing is said of calls.
        Assert.Matches(@"\nnote: (the counts by service are exact: |up to \d+ of the spans counted by service may have started outside the window|a part of the window could not be read )", overview);
        Assert.DoesNotContain("calls from one service to another", overview);
    }

    [Fact]
    public async Task AProfileOfAThousandServices_IsAScopeOfBoundedDepth_ThatStillFindsItsTrace()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string[] services = [.. Enumerable.Range(0, 1000).Select(static i => "many-" + i.ToString("D4", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6])];
        var trace = McpTraceTesting.NewTraceId();
        string foreignService = McpTesting.NewService(), foreignKey = "foreign.key." + Guid.NewGuid().ToString("N")[..8];
        long at = McpTraceTesting.Ago(TimeSpan.FromMinutes(3));
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), services[777], "deep-scope", at) { Attributes = [("deep.key", "deep-value")] },
            // The newest span of the window, of a service the profile does not list.
            new McpTraceTesting.Span(McpTraceTesting.NewTraceId(), McpTraceTesting.NewSpanId(), foreignService, "deep-scope", at + McpTraceTesting.Ms)
            {
                Attributes = [(foreignKey, "foreign-value")],
            });

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "a thousand services", services);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await Call(client, "traces_search", ("filter", "{ name = \"deep-scope\" }"));
        Assert.False(error, answer);
        Assert.Contains(trace.ToString(), answer);
        Assert.Contains("1 trace ", answer);

        // More services than are read one by one: the fields are read across every service and
        // narrowed to the profile's.
        var (fields, fieldsError) = await Call(client, "traces_fields");
        Assert.False(fieldsError, fields);
        Assert.Contains("deep.key", fields);
        Assert.DoesNotContain(foreignKey, fields);
        Assert.DoesNotContain(foreignService, fields);
    }

    // ── The span's name ───────────────────────────────────────────────────────

    [Fact]
    public async Task ARuleOnAtName_HidesTheSpanName_AndItsTokenFindsTheSpan()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var rule = await McpTraceTesting.RuleAsync(admin, new { field = "@name", action = "hash", services = new[] { service } });
        Assert.Equal(["logs", "traces", "metrics"], rule.GetProperty("signals").EnumerateArray().Select(static s => s.GetString()));

        var trace = McpTraceTesting.NewTraceId();
        var other = McpTraceTesting.NewTraceId();
        long start = McpTraceTesting.Ago(TimeSpan.FromMinutes(9));
        McpTraceTesting.Write(host,
            new(trace, McpTraceTesting.NewSpanId(), service, "GET /accounts/77812", start) { Attributes = [("db.name", "ledger")] },
            new(other, McpTraceTesting.NewSpanId(), service, "GET /accounts/10001", start + McpTraceTesting.Ms));

        foreach (string mode in (string[])["standard", "strict"])
        {
            var (_, key) = await McpTraceTesting.ProfileAsync(admin, "span name " + mode, [service], mode);
            await using var client = await McpTesting.ConnectAsync(host, key);

            var (search, error) = await Call(client, "traces_search");
            Assert.False(error, search);
            Assert.DoesNotContain("/accounts/", search);
            var (tree, _) = await Call(client, "traces_get", ("trace", trace.ToString()));
            Assert.DoesNotContain("/accounts/", tree);
            string token = Regex.Match(tree, @"ok: (h:[0-9a-f]{12})").Groups[1].Value;
            Assert.NotEmpty(token);
            // An attribute that ends in "name" is no span name: the rule on @name leaves it alone.
            if (mode == "standard") Assert.Contains("db.name = ledger", tree);

            var (byToken, byTokenError) = await Call(client, "traces_search", ("filter", $"{{ name = \"{token}\" }}"));
            Assert.False(byTokenError, byToken);
            Assert.Contains(trace.ToString(), byToken);
            Assert.DoesNotContain(other.ToString(), byToken);

            var (ordered, orderedError) = await Call(client, "traces_search", ("filter", "{ name > \"GET /accounts/5\" }"));
            Assert.True(orderedError, ordered);
            Assert.Contains("hidden", ordered);

            var (fields, _) = await Call(client, "traces_fields");
            Assert.Contains("span names: hidden", fields);
        }
    }

    [Fact]
    public async Task ARuleOnAtName_HidesTheSpanNameInTraces_AndThePropertyOfThatNameInLogs_AsItsSignalsSay()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        long start = McpTraceTesting.Ago(TimeSpan.FromMinutes(8));

        // A service of its own for each rule on @name that hides: one naming no signals, one for
        // logs alone, one for traces alone. Each service has a span and a log event of that name.
        foreach (var (signals, spanHidden, propertyHidden) in new (string[]? Signals, bool SpanHidden, bool PropertyHidden)[]
                 {
                     (null,         true,  true),
                     (["logs"],     false, true),
                     (["traces"],   true,  false),
                 })
        {
            string service = McpTesting.NewService();
            string label   = string.Join('+', signals ?? ["none"]);
            var rule = await McpTraceTesting.RuleAsync(admin, signals is null
                ? new { field = "@name", action = "hash", services = new[] { service } }
                : (object)new { field = "@name", action = "hash", services = new[] { service }, signals });
            Assert.Equal(signals ?? ["logs", "traces", "metrics"], rule.GetProperty("signals").EnumerateArray().Select(static s => s.GetString()!));

            var trace = McpTraceTesting.NewTraceId();
            McpTraceTesting.Write(host, new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "GET /ledgers/55107", start));
            await McpTesting.IngestAsync(admin, new McpTesting.Event(service, "Ledger {LedgerId} read")
                { Properties = { ["LedgerId"] = "led-55107", ["@name"] = "ledger-owner-55107" } });

            var (_, key) = await McpTraceTesting.ProfileAsync(admin, "the name, " + label, [service]);
            await using var client = await McpTesting.ConnectAsync(host, key);

            var (spans, spansError) = await Call(client, "traces_search");
            Assert.False(spansError, spans);
            Assert.Contains(trace.ToString(), spans);
            Assert.True(spanHidden != spans.Contains("GET /ledgers/55107"), $"{label}: {spans}");

            var (logs, logsError) = await McpTesting.CallAsync(client, "logs_search", new() { ["service"] = service });
            Assert.False(logsError, logs);
            Assert.Contains("led-55107", logs);
            Assert.True(propertyHidden != logs.Contains("ledger-owner-55107"), $"{label}: {logs}");
        }

        // A keep naming none is one for the span's name: in Strict mode the name is shown as stored,
        // past the detectors, while the log property of that name stays hidden, as Strict mode hides
        // every property no keep for logs names.
        string kept = McpTesting.NewService();
        var keep = await McpTraceTesting.RuleAsync(admin, new { field = "@name", action = "keep", services = new[] { kept } });
        Assert.Equal(["traces"], keep.GetProperty("signals").EnumerateArray().Select(static s => s.GetString()!));
        var keptTrace = McpTraceTesting.NewTraceId();
        McpTraceTesting.Write(host, new McpTraceTesting.Span(keptTrace, McpTraceTesting.NewSpanId(), kept, "notify a.serikov@example.com", start));
        await McpTesting.IngestAsync(admin, new McpTesting.Event(kept, "Ledger {LedgerId} read")
            { Properties = { ["LedgerId"] = "led-55108", ["@name"] = "ledger-owner-55108" } });

        var (_, strictKey) = await McpTraceTesting.ProfileAsync(admin, "the name kept", [kept], "strict");
        await using var strict = await McpTesting.ConnectAsync(host, strictKey);
        var (keptSpans, keptSpansError) = await Call(strict, "traces_search");
        Assert.False(keptSpansError, keptSpans);
        Assert.Contains("notify a.serikov@example.com", keptSpans);
        var (keptLogs, keptLogsError) = await McpTesting.CallAsync(strict, "logs_search", new() { ["service"] = kept });
        Assert.False(keptLogsError, keptLogs);
        Assert.Contains("1 event", keptLogs);
        Assert.DoesNotContain("ledger-owner-55108", keptLogs);
    }

    // ── What a filter may ask of a hidden value ───────────────────────────────

    [Fact]
    public async Task AFilter_NeverOrdersAHiddenValue_NorMeetsItsTokenWhereValuesAreShownAsStored()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        await McpTraceTesting.RuleAsync(admin, new { field = "http.response.status_code", action = "hash", services = new[] { service } });
        await McpTraceTesting.RuleAsync(admin, new { field = "guard.customer", action = "hash", services = new[] { service } });

        var trace = McpTraceTesting.NewTraceId();
        McpTraceTesting.Write(host, new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "POST /guarded", McpTraceTesting.Ago(TimeSpan.FromMinutes(11)))
        {
            HttpStatus = 503,
            Attributes = [("http.response.status_code", 503L), ("http.route", "/guarded"), ("guard.customer", "cust-guarded")],
        });

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "guarded", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        // The promoted HTTP status is a copy of the attribute: hidden there, it is not ordered
        // under either of its names — and is still found by the value one already has.
        foreach (string ordered in (string[])["{ .http.response.status_code >= 500 }", "{ .http.status_code > 400 }"])
        {
            var (text, isError) = await Call(client, "traces_search", ("filter", ordered));
            Assert.True(isError, $"{ordered}: {text}");
            Assert.Contains("is hidden", text);
        }
        var (equal, equalError) = await Call(client, "traces_search", ("filter", "{ .http.response.status_code = 503 }"));
        Assert.False(equalError, equal);
        Assert.Contains(trace.ToString(), equal);

        var (tree, _) = await Call(client, "traces_get", ("trace", trace.ToString()));
        Assert.DoesNotContain("cust-guarded", tree);
        McpTraceTesting.TokenOf(tree, "http.response.status_code");
        string token = McpTraceTesting.TokenOf(tree, "guard.customer");

        // A token compared with what an answer shows as stored would find the value in the open:
        // an attribute no rule hides, the span's name, the service.
        foreach (string open in (string[])[$"{{ .http.route = \"{token}\" }}", $"{{ name = \"{token}\" }}"])
        {
            var (text, isError) = await Call(client, "traces_search", ("filter", open));
            Assert.True(isError, $"{open}: {text}");
            Assert.Contains("token for a hidden value", text);
        }
        var (onService, onServiceError) = await Call(client, "traces_search", ("filter", $"{{ service = \"{token}\" }}"));
        Assert.True(onServiceError, onService);
        Assert.Contains("built-in part of a span", onService);

        var (byToken, byTokenError) = await Call(client, "traces_search", ("filter", $"{{ .guard.customer = \"{token}\" }}"));
        Assert.False(byTokenError, byToken);
        Assert.Contains(trace.ToString(), byToken);
    }

    // ── Strict mode, and a keep written for logs ──────────────────────────────

    [Fact]
    public async Task StrictMode_HidesEveryAttributeValue_ButAKeepForTraces_AndAKeepForLogsOpensNothing()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        // A keep that names no signals is a keep for logs, as every keep was before traces.
        var forLogs = await McpTraceTesting.RuleAsync(admin, new { field = "kept.for.logs", action = "keep", services = new[] { service } });
        Assert.Equal(["logs"], forLogs.GetProperty("signals").EnumerateArray().Select(static s => s.GetString()));
        await McpTraceTesting.RuleAsync(admin, new { field = "kept.for.traces", action = "keep", services = new[] { service }, signals = new[] { "traces" } });

        var trace = McpTraceTesting.NewTraceId();
        McpTraceTesting.Write(host, new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "checkout", McpTraceTesting.Ago(TimeSpan.FromMinutes(4)))
        {
            Attributes = [("kept.for.logs", "logs-only-value"), ("kept.for.traces", "traces-value"), ("plain", "plain-value"), ("flag", true), ("nothing", null)],
        });

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "strict", [service], "strict");
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (tree, error) = await Call(client, "traces_get", ("trace", trace.ToString()));
        Assert.False(error, tree);

        Assert.DoesNotContain("logs-only-value", tree);
        Assert.DoesNotContain("plain-value", tree);
        McpTraceTesting.TokenOf(tree, "kept.for.logs");
        McpTraceTesting.TokenOf(tree, "plain");
        Assert.Contains("kept.for.traces = traces-value", tree);
        // The span's name is no attribute: Strict hides it only by a rule on @name.
        Assert.Contains("ok: checkout", tree);

        var (fields, _) = await Call(client, "traces_fields");
        Assert.Matches(@"kept\.for\.logs\s+1\s+string\s+= only", fields);
        Assert.Matches(@"kept\.for\.traces\s+1\s+string\s+traces-value", fields);
    }

    // ── Reading a long result ─────────────────────────────────────────────────

    [Fact]
    public async Task TheCursor_ReadsThroughTracesThatShareAnInstant_AndShowsEachOneSpanTraceOnce()
    {
        // Each trace here is one span; a trace of several comes once as well, as one row of them all
        // (McpTraceScanTests.ATraceWhoseMatchingSpansLieFarApart_ComesOnce_AsOneRowOfThemAll).
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        long start = McpTraceTesting.Ago(TimeSpan.FromMinutes(30));
        var written = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < 12; i++)
        {
            // Five of them start at one instant, the cursor's hardest case.
            long at = i < 5 ? start : start + i * McpTraceTesting.Ms;
            var trace = McpTraceTesting.NewTraceId();
            written.Add(trace.ToString());
            McpTraceTesting.Write(host, new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "page-" + i, at));
        }

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "cursor", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        var seen = new List<string>();
        string? cursor = null;
        for (int call = 0; call < 20; call++)
        {
            (string Key, object? Value)[] args = cursor is null ? [("limit", 2)] : [("limit", 2), ("cursor", cursor)];
            var (page, error) = await Call(client, "traces_search", args);
            Assert.False(error, page);
            seen.AddRange(Regex.Matches(page, "^([0-9a-f]{32}) ", RegexOptions.Multiline).Select(static m => m.Groups[1].Value));
            var more = Regex.Match(page, @"cursor=(\S+)");
            if (!more.Success)
            {
                Assert.Contains("end of results", page);
                break;
            }
            cursor = more.Groups[1].Value;
        }

        Assert.Equal(written.Count, seen.Count);
        Assert.Equal(written, seen.ToHashSet());
    }

    // ── The record of calls ───────────────────────────────────────────────────

    [Fact]
    public async Task ATraceCall_IsRecordedAsOne_AndTheActivityListFiltersBySignal()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "recorded", [service]);
        await using (var client = await McpTesting.ConnectAsync(host, key))
        {
            await Call(client, "traces_search", ("filter", "{ status = error }"));
            await Call(client, "logs_search");
        }

        async Task<List<JsonElement>> Calls(string? signal)
        {
            string query = $"/api/mcp/activity?profile={profileId}" + (signal is null ? "" : "&signal=" + signal);
            var activity = await admin.GetFromJsonAsync<JsonElement>(query);
            return [.. activity.GetProperty("calls").EnumerateArray()];
        }

        var all = await Calls(null);
        Assert.Equal(2, all.Count);
        var traced = Assert.Single(await Calls("traces"));
        Assert.Equal("traces_search", traced.GetProperty("tool").GetString());
        Assert.Equal("traces", traced.GetProperty("signal").GetString());
        // The filter as it was written, TraceQL and all.
        Assert.Equal("{ status = error }", traced.GetProperty("filter").GetString());
        var logged = Assert.Single(await Calls("logs"));
        Assert.Equal("logs_search", logged.GetProperty("tool").GetString());
        Assert.Equal("logs", logged.GetProperty("signal").GetString());

        using (var bad = await admin.GetAsync($"/api/mcp/activity?signal=sounds"))
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var summary = await admin.GetFromJsonAsync<JsonElement>("/api/mcp/summary");
        var signals = summary.GetProperty("signals");
        Assert.True(signals.GetProperty("traces").GetInt64() >= 1);
        Assert.True(signals.GetProperty("logs").GetInt64() >= 1);
    }

    // ── One trace in full ─────────────────────────────────────────────────────

    [Fact]
    public async Task OneTrace_IsATreeOfItsSpans_AndOneSpanIsShownWithEveryAttribute()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var trace = McpTraceTesting.NewTraceId();
        SpanId root = McpTraceTesting.NewSpanId(), child = McpTraceTesting.NewSpanId(), grandchild = McpTraceTesting.NewSpanId();
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(6));
        McpTraceTesting.Write(host,
            new(trace, root, service, "GET /orders", t0) { Duration = 50 * McpTraceTesting.Ms, Attributes = [("http.route", "/orders")] },
            new(trace, child, service, "SELECT orders", t0 + 5 * McpTraceTesting.Ms) { Parent = root, Kind = SpanKind.Client, Duration = 30 * McpTraceTesting.Ms,
                Attributes = [("db.system", "postgresql"), ("rows", 42L), ("tags", new List<object?> { "a", "b" }), ("conn", new Dictionary<string, object?> { ["pool"] = "main", ["size"] = 8L })] },
            new(trace, grandchild, service, "retry", t0 + 6 * McpTraceTesting.Ms) { Parent = child, Kind = SpanKind.Internal, Status = SpanStatusCode.Error, Duration = 2 * McpTraceTesting.Ms });

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "tree", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        var (tree, error) = await Call(client, "traces_get", ("trace", trace.ToString()));
        Assert.False(error, tree);
        Assert.Contains("3 spans (1 with an error)", tree);
        int at(string line) => tree.IndexOf(line, StringComparison.Ordinal);
        string rootLine = $"[{root}] {service} server +0 ns 50 ms ok: GET /orders";
        string childLine = $"  [{child}] {service} client +5 ms 30 ms ok: SELECT orders";
        string grandLine = $"    [{grandchild}] {service} internal +6 ms 2 ms ERROR: retry";
        Assert.True(at(rootLine) >= 0 && at(rootLine) < at(childLine) && at(childLine) < at(grandLine), tree);
        // The logs of the trace, by the filter logs_search takes.
        Assert.Contains($"logs_search with filter @tr = '{trace}'", tree);

        var (none, _) = await Call(client, "traces_get", ("trace", trace.ToString()), ("attributes", "none"));
        Assert.DoesNotContain("db.system", none);
        Assert.Contains(childLine, none);

        var (one, oneError) = await Call(client, "traces_get", ("trace", trace.ToString()), ("span", child.ToString()));
        Assert.False(oneError, one);
        Assert.Contains("db.system = postgresql", one);
        Assert.Contains("rows = 42", one);
        Assert.Contains($"parent {root}", one);
        Assert.Contains("1 child span", one);
        Assert.DoesNotContain("GET /orders", one);

        var (bad, badError) = await Call(client, "traces_get", ("trace", "not-a-trace"));
        Assert.True(badError, bad);
        Assert.Contains("32 hex digits", bad);
    }

    [Fact]
    public async Task TheAttributesOfAService_AreListedWithTheirTypes_AndMarkedAsTheFilterMayUseThem()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        await McpTraceTesting.RuleAsync(admin, new { field = "acct.number", action = "hash", services = new[] { service } });
        long t0 = McpTraceTesting.Ago(TimeSpan.FromMinutes(8));
        for (int i = 0; i < 3; i++)
            McpTraceTesting.Write(host, new McpTraceTesting.Span(McpTraceTesting.NewTraceId(), McpTraceTesting.NewSpanId(), service, "op", t0 + i * McpTraceTesting.Ms)
            {
                Attributes = [("http.route", "/r" + i), ("acct.number", "ACC-" + i), ("retries", (long)i)],
            });

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "fields", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (fields, error) = await Call(client, "traces_fields", ("service", service));
        Assert.False(error, fields);
        Assert.Contains("attributes in 3 spans of " + service, fields);
        Assert.Matches(@"http\.route\s+3\s+string\s+/r\d", fields);
        Assert.Matches(@"retries\s+3\s+number", fields);
        Assert.Matches(@"acct\.number\s+3\s+string\s+= only\s+h:[0-9a-f]{12}", fields);
        Assert.DoesNotContain("ACC-", fields);
        Assert.Contains("TraceQL syntax", fields);

        var (refused, refusedError) = await Call(client, "traces_fields", ("service", "not-" + service));
        Assert.True(refusedError, refused);
        Assert.Contains("does not see the service", refused);
    }
}

/// <summary>A server with tracing switched off offers no trace tool and says so in Settings.</summary>
public sealed class McpWithoutTracingTests(McpWithoutTracingTests.Host host) : IClassFixture<McpWithoutTracingTests.Host>
{
    public sealed class Host : AmetoWebAppFactory
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Ameto:Tracing:Enabled", "false");
        }
    }

    [Fact]
    public async Task NoTraceTool_IsOfferedOrRun_AndSettingsSaySoOfEachOne()
    {
        var admin = host.CreateClient();
        var overview = await admin.GetFromJsonAsync<JsonElement>("/api/mcp");
        Assert.Equal(["logs", "metrics"], overview.GetProperty("signals").EnumerateArray().Select(static s => s.GetString()));
        // The alerts are switched off with the tracing: their rules read all three signals.
        foreach (var tool in overview.GetProperty("tools").EnumerateArray())
            Assert.Equal(tool.GetProperty("signal").GetString() is "logs" or "metrics", tool.GetProperty("available").GetBoolean());

        var (id, key) = await McpTraceTesting.ProfileAsync(admin, "no tracing", []);
        var listed = await admin.GetFromJsonAsync<JsonElement>($"/api/mcp/profiles/{id}/tools");
        Assert.Equal(["logs_search"], listed.GetProperty("tools").EnumerateArray().Select(static t => t.GetProperty("name").GetString()));

        await using var client = await McpTesting.ConnectAsync(host, key);
        Assert.Equal(["logs_search"], (await client.ListToolsAsync()).Select(static t => t.Name));
        Assert.DoesNotContain("traces_", client.ServerInstructions);
        var (text, isError) = await McpTraceTesting.Call(client, "traces_search");
        Assert.True(isError, text);
        Assert.Contains("not offered", text);

        using var preview = await admin.PostAsJsonAsync("/api/mcp/preview", new { signal = "traces" });
        Assert.Equal(HttpStatusCode.BadRequest, preview.StatusCode);
    }
}

/// <summary>
/// The trace tools at the server's limits: one search slot, held by someone else, and the
/// smallest answer budget Settings allows — where a search is cut and goes on, and a trace is
/// cut and says what it left out.
/// </summary>
public sealed class McpTraceLimitsTests(McpTraceLimitsTests.Host host) : IClassFixture<McpTraceLimitsTests.Host>
{
    public sealed class Host : AmetoWebAppFactory
    {
        protected override QueryOptions ConfiguredQuery => new() { MaxConcurrent = 1, QueueWait = TimeSpan.FromMilliseconds(150) };
    }

    private async Task<HttpClient> SmallestBudgetAsync()
    {
        var admin = host.CreateClient();
        using var response = await admin.PutAsJsonAsync("/api/mcp/settings", new { responseBudgetTokens = 1_000 });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return admin;
    }

    [Fact]
    public async Task ATraceCall_TakesNoSearchSlot_ALogCallWaitsForOne()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        string service = McpTesting.NewService();
        var trace = McpTraceTesting.NewTraceId();
        McpTraceTesting.Write(host, new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "slotless", McpTraceTesting.Ago(TimeSpan.FromMinutes(1))));
        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "slotless", [service], tools: [.. McpTraceTesting.TraceTools, "logs_search", "logs_query"]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        const string Spans = "select @name from spans";

        var gate = host.Services.GetRequiredService<Ameto.Mcp.ISearchGate>();
        using (var held = await gate.TryEnterAsync(CancellationToken.None))
        {
            Assert.NotNull(held);   // the server's only slot, held as a search of the Logs page would hold it

            // As the Traces page does, the trace tools read without one.
            var (found, foundError) = await McpTraceTesting.Call(client, "traces_search");
            Assert.False(foundError, found);
            Assert.Contains(trace.ToString(), found);
            var (tree, treeError) = await McpTraceTesting.Call(client, "traces_get", ("trace", trace.ToString()));
            Assert.False(treeError, tree);

            // A query is a search of the logs, whatever it reads.
            foreach (var (busy, busyError) in new[] { await McpTraceTesting.Call(client, "logs_search"), await McpTraceTesting.Call(client, "logs_query", ("query", Spans)) })
            {
                Assert.True(busyError, busy);
                Assert.Contains("Too many searches", busy);
            }
        }
        Assert.Contains("slotless", (await McpTraceTesting.Call(client, "logs_query", ("query", Spans))).Text);
    }

    [Fact]
    public async Task ASearchCutByTheBudget_GoesOnAfterTheLastRowItSent()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = await SmallestBudgetAsync();
        string service = McpTesting.NewService();
        long start = McpTraceTesting.Ago(TimeSpan.FromMinutes(40));
        var written = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < 60; i++)
        {
            // Five traces to an instant, so a cut falls inside a run of them.
            var trace = McpTraceTesting.NewTraceId();
            written.Add(trace.ToString());
            McpTraceTesting.Write(host, new McpTraceTesting.Span(trace, McpTraceTesting.NewSpanId(), service, "cut-" + i, start + i / 5 * McpTraceTesting.Ms));
        }

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "cut searches", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        var seen = new List<string>();
        int cut = 0;
        string? cursor = null;
        for (int call = 0; call < 20; call++)
        {
            (string Key, object? Value)[] args = cursor is null ? [("limit", 60)] : [("limit", 60), ("cursor", cursor)];
            var (page, error) = await McpTraceTesting.Call(client, "traces_search", args);
            Assert.False(error, page);
            seen.AddRange(Regex.Matches(page, "^([0-9a-f]{32}) ", RegexOptions.Multiline).Select(static m => m.Groups[1].Value));
            if (page.Contains("the answer reached its size budget", StringComparison.Ordinal)) cut++;
            var more = Regex.Match(page, @"cursor=(\S+)");
            if (!more.Success)
            {
                Assert.Contains("end of results", page);
                break;
            }
            cursor = more.Groups[1].Value;
        }

        Assert.True(cut >= 2, $"{cut} answers were cut");
        Assert.Equal(written.Count, seen.Count);
        Assert.Equal(written, seen.ToHashSet());
    }

    [Fact]
    public async Task ATraceCutByTheBudget_SaysHowManySpansItLeftOut_AndHowManyOfThemFailed()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = await SmallestBudgetAsync();
        string service = McpTesting.NewService();
        var trace = McpTraceTesting.NewTraceId();
        var root  = McpTraceTesting.NewSpanId();
        long t0   = McpTraceTesting.Ago(TimeSpan.FromMinutes(3));
        var spans = new List<McpTraceTesting.Span>
        {
            new(trace, root, service, "GET /batch", t0) { Duration = 500 * McpTraceTesting.Ms, Attributes = [("batch.size", 120L)] },
        };
        SpanId last = default;
        for (int i = 1; i < 120; i++)
        {
            last = McpTraceTesting.NewSpanId();
            spans.Add(new(trace, last, service, "item-" + i, t0 + i * McpTraceTesting.Ms)
            {
                Parent = root, Kind = SpanKind.Internal, Duration = McpTraceTesting.Ms,
                // The last three fail: they are among the spans the budget leaves out.
                Status = i >= 117 ? SpanStatusCode.Error : SpanStatusCode.Ok,
                Attributes = [("item.index", (long)i)],
            });
        }
        McpTraceTesting.Write(host, [.. spans]);

        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "cut trees", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        var (tree, error) = await McpTraceTesting.Call(client, "traces_get", ("trace", trace.ToString()));
        Assert.False(error, tree);
        Assert.Contains("120 spans (3 with an error)", tree);
        var left = Regex.Match(tree, @"… (\d+) more spans \(3 with an error\): the answer reached its size budget");
        Assert.True(left.Success, tree);
        int shown = Regex.Matches(tree, @"^\s*\[[0-9a-f]{16}\] ", RegexOptions.Multiline).Count;
        Assert.Equal(120, shown + int.Parse(left.Groups[1].Value, CultureInfo.InvariantCulture));
        Assert.True(tree.Length <= 3_000 + 400, $"{tree.Length} characters");

        // The span the budget left out is one call away, with all of its attributes.
        var (one, oneError) = await McpTraceTesting.Call(client, "traces_get", ("trace", trace.ToString()), ("span", last.ToString()));
        Assert.False(oneError, one);
        Assert.Contains("item.index = 119", one);
        Assert.Contains("ERROR: item-119", one);

        var activity = await admin.GetFromJsonAsync<JsonElement>($"/api/mcp/activity?profile={profileId}");
        var calls = activity.GetProperty("calls").EnumerateArray().ToList();
        Assert.Equal("Trimmed", calls[^1].GetProperty("status").GetString());
    }
}

/// <summary>A trace store that has shut down is said to be shut, by the trace tools and the preview; the log tools go on.</summary>
public sealed class McpClosedTraceStoreTests
{
    [Fact]
    public async Task AClosedTraceStore_IsSaidToBeClosed_AndTheLogToolsGoOn()
    {
        using var host = new AmetoWebAppFactory();
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "closed", []);
        await using var client = await McpTesting.ConnectAsync(host, key);

        var (open, openError) = await McpTraceTesting.Call(client, "traces_search");
        Assert.False(openError, open);

        await McpTraceTesting.Engine(host).DisposeAsync();   // the store closes; the host is not stopping
        Assert.Equal(QueryAvailability.Closed, McpTraceTesting.Engine(host).Availability);

        foreach (string tool in McpTraceTesting.TraceTools)
        {
            (string Key, object? Value)[] args = tool == "traces_get" ? [("trace", McpTraceTesting.NewTraceId().ToString())] : [];
            var (text, isError) = await McpTraceTesting.Call(client, tool, args);
            Assert.True(isError, $"{tool}: {text}");
            Assert.Contains("The trace store has shut down", text);
        }

        var (logs, logsError) = await McpTraceTesting.Call(client, "logs_search");
        Assert.False(logsError, logs);

        using var preview = await admin.PostAsJsonAsync("/api/mcp/preview", new { signal = "traces" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, preview.StatusCode);
    }
}

/// <summary>
/// A trace store slower than the call's time budget: what was not read is never said not to be
/// there. traces_get says it ran out of time, not "no such trace"; traces_fields says its list
/// comes from the spans read until then; the preview says it is partial; each call is recorded
/// as timed out, never as refused.
/// </summary>
public sealed class McpStalledTraceStoreTests(McpStalledTraceStoreTests.Host host) : IClassFixture<McpStalledTraceStoreTests.Host>
{
    public sealed class Host : AmetoWebAppFactory
    {
        /// <summary>Short, so a call that waits on the store runs out of it soon; long enough for a trace's first span to come.</summary>
        protected override QueryOptions ConfiguredQuery => new() { Timeout = TimeSpan.FromSeconds(1) };

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            // Registered last: the ITraceProvider the trace tools and the preview are given.
            builder.ConfigureTestServices(static services =>
                services.AddSingleton<ITraceProvider>(static sp => new StallingTraces(sp.GetRequiredService<TraceStorageEngine>())));
        }
    }

    /// <summary>
    /// The store as a busy disk makes it: a trace's first span comes, then nothing more, and a
    /// search finds nothing, until the caller gives up.
    /// </summary>
    private sealed class StallingTraces(ITraceProvider inner) : ITraceProvider
    {
        public QueryAvailability Availability => inner.Availability;

        public async IAsyncEnumerable<SpanRecord> GetTraceAsync(
            TraceId traceId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var span in inner.GetTraceAsync(traceId, ct))
            {
                yield return span;
                break;
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        public async IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null,
            SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null, short? httpStatusCode = null,
            int limit = 200, IReadOnlyList<AttrHint>? attrHints = null, bool rootOnly = false, SpanScanFloor? scanFloor = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            yield break;
        }
    }

    /// <summary>A trace of two spans: the root, which the store hands over, and its child, which it never does.</summary>
    private (TraceId Trace, SpanId Child, string Service) WriteTrace(string name)
    {
        string service = McpTesting.NewService();
        var trace = McpTraceTesting.NewTraceId();
        var root  = McpTraceTesting.NewSpanId();
        var child = McpTraceTesting.NewSpanId();
        long t0   = McpTraceTesting.Ago(TimeSpan.FromMinutes(2));
        McpTraceTesting.Write(host,
            new McpTraceTesting.Span(trace, root, service, name, t0) { Attributes = [("slow.key", "slow-value")] },
            new McpTraceTesting.Span(trace, child, service, "SELECT slow", t0 + McpTraceTesting.Ms) { Parent = root, Kind = SpanKind.Client });
        return (trace, child, service);
    }

    [Fact]
    public async Task ACallWhoseTimeRunsOut_SaysSo_AndNeverThatThereIsNoSuchTrace()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        var (trace, child, service) = WriteTrace("GET /slow");
        var (profileId, key) = await McpTraceTesting.ProfileAsync(admin, "stalled", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        // Not one span before the time ran out: whether the trace is there is not known.
        var (unknown, unknownError) = await McpTraceTesting.Call(client, "traces_get", ("trace", McpTraceTesting.NewTraceId().ToString()));
        Assert.True(unknownError, unknown);
        Assert.Contains("ran out of its time budget before it read a span of this trace", unknown);
        Assert.DoesNotContain("There is no trace", unknown);

        // The root came and the child did not: the tree may be incomplete, and the child is not "not there".
        var (tree, treeError) = await McpTraceTesting.Call(client, "traces_get", ("trace", trace.ToString()));
        Assert.False(treeError, tree);
        Assert.Contains("GET /slow", tree);
        Assert.Contains("the trace above may be incomplete", tree);
        var (bySpan, bySpanError) = await McpTraceTesting.Call(client, "traces_get", ("trace", trace.ToString()), ("span", child.ToString()));
        Assert.True(bySpanError, bySpan);
        Assert.Contains($"before it reached span {child}", bySpan);
        Assert.DoesNotContain("has no span", bySpan);

        // No span read: no attributes to list, and not "no spans in this window".
        var (fields, fieldsError) = await McpTraceTesting.Call(client, "traces_fields");
        Assert.False(fieldsError, fields);
        Assert.Contains("the call ran out of its time budget", fields);
        Assert.Contains("No attributes: no span was read before the time ran out.", fields);
        Assert.DoesNotContain("there are no spans in this window", fields);

        var activity = await admin.GetFromJsonAsync<JsonElement>($"/api/mcp/activity?profile={profileId}");
        var calls = activity.GetProperty("calls").EnumerateArray().ToList();
        Assert.Equal(4, calls.Count);
        Assert.All(calls, static c =>
        {
            Assert.Equal("Timed out", c.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, c.GetProperty("refusalKind").ValueKind);
        });
    }

    [Fact]
    public async Task APreviewWhoseTimeRunsOut_SaysItIsPartial()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin = host.CreateClient();
        var (trace, child, service) = WriteTrace("GET /slow-preview");

        async Task<JsonElement> Preview(object body)
        {
            using var response = await admin.PostAsJsonAsync("/api/mcp/preview", body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        // By a query: the search read nothing before the time ran out, so "not found" is no answer.
        var byQuery = await Preview(new { signal = "traces", query = $"service = \"{service}\"" });
        Assert.False(byQuery.GetProperty("found").GetBoolean(), byQuery.ToString());
        Assert.True(byQuery.GetProperty("partial").GetBoolean(), byQuery.ToString());

        // By its ids: the child never came.
        var byChild = await Preview(new { signal = "traces", trace = trace.ToString(), span = child.ToString() });
        Assert.False(byChild.GetProperty("found").GetBoolean(), byChild.ToString());
        Assert.True(byChild.GetProperty("partial").GetBoolean(), byChild.ToString());

        // The trace's root came, and is shown — from a read that was cut.
        var byTrace = await Preview(new { signal = "traces", trace = trace.ToString() });
        Assert.True(byTrace.GetProperty("found").GetBoolean(), byTrace.ToString());
        Assert.True(byTrace.GetProperty("partial").GetBoolean(), byTrace.ToString());
        Assert.Equal("GET /slow-preview", byTrace.GetProperty("name").GetProperty("stored").GetString());
    }
}
