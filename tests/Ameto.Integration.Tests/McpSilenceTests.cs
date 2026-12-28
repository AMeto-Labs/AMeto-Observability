using System.Buffers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ameto.Core;
using Ameto.Mcp;
using Ameto.Mcp.Tools;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Ameto.Tracing;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Integration.Tests;

/// <summary>
/// What a query may tell about a hidden value is that it is there and which others equal it, and nothing else. So it is
/// asked here of two services whose events and spans differ in the hidden values alone — other texts, other lengths, in
/// another order —: whatever the query, the two answers are the same, once a token is read as the number of the value behind it.
///
/// <para>Some of what is hidden from the events, or from the spans, is in one service equal to what the other of the two shows
/// (<see cref="Twins"/>), and in the other service equal to nothing: an answer that says so is not the same in both.</para>
///
/// <para>The queries are made up, thousands of them, of everything the language has. What is left out of them is the one
/// road the documentation names: the text of a whole property that holds a document, searched or put in order as it is.</para>
/// </summary>
public sealed class McpSilenceTests(McpEndpointTests.Host host) : IClassFixture<McpEndpointTests.Host>
{
    private const int Values = 7;
    private static readonly string[] Services = ["silence-8", "silence-9"];

    /// <summary>The hidden values of each service. Two of a number are a text, a number or a flag alike, and share no order and no length.</summary>
    private static readonly object[][] Hidden =
    [
        ["aa-first-7Q", "Mm 'quoted' <&> 8Q", 70_123, "zz-last-9Q", true,  "kk\"brace}8Q", 80_456.5],
        ["zz-one-7Q-longer-than-that", "Bb <x> ' & 'y' 5Q", 990_001, "cc-4Q", false, "aa{\"8Q\"", 12.25],
    ];

    /// <summary>
    /// Fields that one signal shows and the other hides, by a rule in Standard mode and for want of one in Strict: of the first
    /// service the hidden value is the open one of the other signal, and of the second a text that nothing else is.
    /// </summary>
    private static readonly string[] Twins = ["LogTwin", "SpanTwin"], StrictTwins = ["LogKept", "SpanKept", "EchoKind"];

    private const string Alone = "alone ";

    private static readonly DateTimeOffset Start = DateTimeOffset.UtcNow.AddMinutes(-30);

    // ── The events ────────────────────────────────────────────────────────────

    private static string Text(object value) => value switch
    {
        bool flag => flag ? "true" : "false",
        string s  => s,
        _         => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!,
    };

    private static string InXml(object value) => System.Security.SecurityElement.Escape(Text(value));

    /// <summary>The properties of event <paramref name="i"/>, or the attributes of span: of two services they are the same but for the hidden values.</summary>
    private static Dictionary<string, object?> Properties(int i, object[] hidden, bool ofSpan)
    {
        object one = hidden[i % Values], two = hidden[i * 3 % Values], three = hidden[i / 4 % Values];
        var all = new Dictionary<string, object?> { ["N"] = i % 9, ["Shown"] = "s" + i % 5 };
        if (i % 2 == 0) all["CardNumber"] = one;
        if (i % 3 == 0) all["Customer"] = new Dictionary<string, object?> { ["Iin"] = two, ["Name"] = "name " + i % 4 };
        if (i % 4 == 1) all["Buyer"] = new Dictionary<string, object?> { ["Name"] = three, ["Age"] = one };
        if (i % 4 == 2) all["Pan"] = Text(three) + "-tail" + i % 3;
        if (i % 5 == 0) all["Cards"] = new object?[] { one, "open", two };
        if (i % 6 == 0) all["Rest"] = one;    // under a rule that removes
        if (i % 2 == 1) all["Url"] = "/pay/" + i % 3;
        // Each hidden by the rules of one signal alone: what the other holds under the name is shown, and is the same in both services.
        all["LogPin"]  = ofSpan ? "open-" + i % 4 : two;
        all["SpanPin"] = ofSpan ? three : "open-" + i % 4;
        // The rows of both have the same four values, so that a table of both has each beside its twin.
        string Twin(string value, bool open) => open || ReferenceEquals(hidden, Hidden[0]) ? value : Alone + value;
        all["LogTwin"]  = Twin("twin-" + i % 4, open: ofSpan);
        all["SpanTwin"] = Twin("twin-" + i % 4, open: !ofSpan);
        all["LogKept"]  = Twin("twin-" + i % 4, open: !ofSpan);
        all["SpanKept"] = Twin("twin-" + i % 4, open: ofSpan);
        all["EchoKind"] = Twin(((SpanKind)(i % 6)).ToString(), open: false);

        string json = JsonSerializer.Serialize(new
        {
            id     = i % 6,
            order  = new { note = "n" + i % 4, Pin = one },
            items  = new object[] { new { sku = "k" + i % 2, Pin = two }, new { sku = "z", Pin = (object?)null } },
            Buyer  = new { Name = three, Age = 5 },
            Pan    = Text(two) + "-tail",
        });
        string xml = $"<Reply Pin=\"{InXml(one)}\" id=\"{i % 6}\"><ErrorCode>E{i % 4}</ErrorCode><Holder n=\"1\"><Pin>{InXml(two)}</Pin><Name>open{i % 3}</Name></Holder>" +
                     $"<Buyer><Name>{InXml(three)}</Name></Buyer><s:Pin xmlns:s=\"urn:s\">{InXml(three)}</s:Pin></Reply>";
        switch (i % 7)
        {
            case 0 or 1: all["Body"] = json; break;
            case 2 or 3: all["Body"] = xml; break;
            case 4: all["Body"] = new Dictionary<string, object?> { ["id"] = 3, ["order"] = new Dictionary<string, object?> { ["Pin"] = one, ["note"] = "n9" } }; break;
            case 5: all["Body"] = JsonSerializer.Serialize(new { id = 2, inner = json, answer = xml }); break;
            case 6: all["Body"] = i % 2 == 0 ? "plain words" : 5; break;
        }
        // Cut in the middle: past a hidden value, and inside one.
        if (i % 5 == 1) all["Cut"] = json[..(json.IndexOf("\"items\"", StringComparison.Ordinal) + 4)];
        if (i % 5 == 2) all["Cut"] = json[..(json.IndexOf("\"Pin\"", StringComparison.Ordinal) + 9)];
        if (i % 5 == 3) all["Cut"] = xml[..xml.IndexOf("</Holder>", StringComparison.Ordinal)];
        return all;
    }

    private static void Pack(ref MessagePackWriter writer, object? value)
    {
        switch (value)
        {
            case null:     writer.WriteNil(); break;
            case bool b:   writer.Write(b); break;
            case int n:    writer.Write(n); break;
            case double d: writer.Write(d); break;
            case string s: writer.Write(s); break;
            case object?[] list:
                writer.WriteArrayHeader(list.Length);
                foreach (object? item in list) Pack(ref writer, item);
                break;
            case Dictionary<string, object?> map:
                writer.WriteMapHeader(map.Count);
                foreach (var (name, item) in map) { writer.Write(name); Pack(ref writer, item); }
                break;
            default: throw new InvalidOperationException(value.GetType().Name);
        }
    }

    private static byte[] Packed(Dictionary<string, object?> properties)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        var writer = new MessagePackWriter(buffer);
        Pack(ref writer, properties);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private const int Events = 168;
    private static readonly SemaphoreSlim Once = new(1, 1);
    private static bool _written;

    private async Task WrittenAsync(StorageEngine engine)
    {
        await Once.WaitAsync();
        try
        {
            if (_written) return;
            using var admin = await host.AdminAsync();
            foreach (var rule in new[] { ("Pin", "hash"), ("Buyer", "hash"), ("Cards", "hash"), ("Rest", "remove") })
                (await admin.PostAsJsonAsync("/api/mcp/rules", new { field = rule.Item1, action = rule.Item2 })).EnsureSuccessStatusCode();
            foreach (var rule in new[] { ("LogPin", "hash", "logs"), ("SpanPin", "hash", "traces"), ("LogTwin", "hash", "logs"), ("SpanTwin", "remove", "traces"), ("LogKept", "keep", "logs"), ("SpanKept", "keep", "traces") })
                (await admin.PostAsJsonAsync("/api/mcp/rules", new { field = rule.Item1, action = rule.Item2, signals = new[] { rule.Item3 } })).EnsureSuccessStatusCode();
            await McpTraceTesting.ReadyAsync(host);
            var traces = McpTraceTesting.Engine(host);

            for (int i = 0; i < Events; i++)
            {
                for (int s = 0; s < 2; s++)
                {
                    Assert.True(traces.WriteSpan(new SpanIngestItem
                    {
                        TraceId           = new TraceId(1, (ulong)(i / 4 + 1)),
                        SpanId            = new SpanId((ulong)(i + 1)),   // the same in both services, as everything shown
                        ParentSpanId      = i % 4 == 0 ? default : new SpanId((ulong)(i / 4 * 4 + 1)),
                        StartTimeUnixNano = (Start.AddSeconds(i * 5 % Events).AddMilliseconds(500) - DateTimeOffset.UnixEpoch).Ticks * 100,
                        DurationNanos     = (i * 13 % 29 + 1) * 1_500_000L,
                        Name              = "Step " + i % 3,
                        ServiceName       = Services[s],
                        Kind              = (SpanKind)(i % 6),
                        Status            = (SpanStatusCode)(i % 3),
                        AttributesBytes   = Packed(Properties(i, Hidden[s], ofSpan: true)),
                    }));
                    Assert.True(engine.TryWrite(new LogEventHeader
                    {
                        TimestampUtcTicks        = Start.AddSeconds(i * 7 % Events).UtcTicks,
                        Level                    = i % 5 == 0 ? LogLevel.Error : LogLevel.Information,
                        TraceIdHi                = 1, TraceIdLo = (ulong)(i / 4 + 1),
                        MessageTemplatePoolIndex = engine.TemplatePool.Intern("Step " + i % 3),
                        ServiceNamePoolIndex     = engine.TemplatePool.Intern(Services[s]),
                    }, Packed(Properties(i, Hidden[s], ofSpan: false))));
                }
                if (i != Events / 2) continue;   // one half on disk, one in memory
                await engine.FlushHotTierAsync();
                traces.FlushHotTier();
            }
            _written = true;
        }
        finally { Once.Release(); }
    }

    // ── The queries ───────────────────────────────────────────────────────────

    /// <summary>Fields every answer shows as stored.</summary>
    private static readonly string[] Open =
    [
        "N", "Shown", "Url", "Customer.Name", "@l", "@mt", "@tr", "@service", "fromJson(Body).id", "fromJson(Body).order.note", "fromJson(Body).items[0].sku",
        "fromXml(Body, '/Reply/ErrorCode/text()')", "fromXml(Body, '/Reply/@id')", "fromXml(Body, '/Reply/Holder/Name/text()')",
    ];

    private static readonly string[] Closed =
    [
        "CardNumber", "Customer.Iin", "Pan", "Buyer", "Buyer.Name", "Buyer.Age", "Cards", "Cards[0]", "Rest", "['CardNumber']", "@Properties['Pan']", "Body.order.Pin",
        "fromJson(Body).order.Pin", "fromJson(Body).items[0].Pin", "fromJson(Body).Buyer", "fromJson(Body).Buyer.Name", "fromJson(Body).Pan",
        "fromXml(Body, '/Reply/@Pin')", "fromXml(Body, '/Reply/Holder/Pin/text()')", "fromXml(Body, '/Reply/Buyer/Name/text()')", "fromXml(Body, '//Pin/text()')",
        "fromXml(Body, '//@Pin')", "fromXml(Body, '//*[local-name()=''Pin'']')", "fromXml(Body, '/Reply/Buyer')", "fromXml(Body, '/Reply/*[2]/Pin')", "fromXml(Body, '/Reply/*[4]')",
    ];

    private const QuerySource Both = QuerySource.Events | QuerySource.Spans;

    /// <summary>What a source has beside those. A span's parent is refused to a profile of one service, and so is alike in both.</summary>
    private static readonly Dictionary<QuerySource, (string[] Open, string[] Closed)> Own = new()
    {
        [QuerySource.Events] = (["SpanPin"], ["LogPin"]),
        [QuerySource.Spans]  = (["LogPin", "@name", "@name", "@duration", "@duration", "@status", "@kind", "@parent", "@sp"], ["SpanPin", "SpanPin", "@name[0]"]),
        [Both]               = (["@name", "@duration", "@status", "@kind"], ["LogPin", "SpanPin", "LogPin", "SpanPin", "@duration[0]"]),
    };

    private static readonly Dictionary<QuerySource, string> Written = new()
    {
        [QuerySource.Events] = "events", [QuerySource.Spans] = "spans", [Both] = "events, spans",
    };

    /// <summary>What holds hidden values beside others: selected, counted and tested for being there, but not read as one text.</summary>
    private static readonly string[] Mixed =
    [
        "Body", "Customer", "Cut", "fromJson(Body)", "fromJson(Body).order", "fromJson(Body).items", "fromJson(Body).items[0]", "fromJson(Body).inner", "fromJson(Body).answer",
        "fromJson(Cut).order", "Body.order", "fromXml(Body, '/Reply')", "fromXml(Body, '/Reply/Holder')", "fromXml(Body, '//*')", "fromXml(Body, '/*/*[2]')", "fromXml(Body, '/Reply/*')",
        "fromXml(Body, '//Holder/@*')",
    ];

    /// <param name="spans">Whether the queries read spans too, and one table of both.</param>
    /// <param name="twins">Fields hidden in one of the two, for the queries that read both.</param>
    private sealed class Writer(Random random, bool spans, string[] twins)
    {
        // Of what the condition being written is asked; a field of the events alone is refused to spans.
        private QuerySource _source = QuerySource.Events;

        private string[] Open   => [.. McpSilenceTests.Open.Where(f => _source != QuerySource.Spans || f is not ("@l" or "@mt")), .. spans ? Own[_source].Open : []];
        private string[] Closed => [.. McpSilenceTests.Closed, .. spans ? Own[_source].Closed : [], .. spans ? twins : [], .. spans && _source == Both ? twins : []];

        private QuerySource Source() => !spans ? QuerySource.Events : random.Next(5) switch { 0 => QuerySource.Events, 1 or 2 => QuerySource.Spans, _ => Both };

        private string Of(params string[] from) => from[random.Next(from.Length)];
        private bool   Once(int inMany) => random.Next(inMany) == 0;

        private string Field() => random.Next(5) switch { 0 or 1 => Of(Closed), 2 => Of(Mixed), _ => Of(Open) };

        /// <summary>None of them is a hidden value: whether one equals what the asker has already is an answer they may have.</summary>
        private string Literal() => Of("'m'", "'s1'", "'E1'", "'n1'", "5", "3", "50000", "null", "'{T0}'", "'{T3}'", "'{T5}'", "'zz'", "'/pay/1'", "'Error'", "'Step 1'");

        private string Compared(string field) => random.Next(12) switch
        {
            0 or 1 => $"{field} = {Literal()}",
            2      => $"{field} != {Literal()}",
            3      => $"{field} {Of("<", ">", "<=", ">=")} {Literal()}",
            4      => $"{field} in [{Literal()}, {Literal()}]",
            5      => $"{field} like '{Of("%a%", "m%", "%Q", "s%")}'",
            6      => $"{Of("startsWith", "ci_contains", "endsWith", "contains")}({field}, '{Of("a", "m", "Q", "s1")}')",
            7      => $"length({field}) {Of("<", ">")} {random.Next(3, 20)}",
            8      => $"regexMatch({field}, '{Of("^[a-m]", "Q$")}')",
            9      => $"{field} is {Of("", "not ")}null",
            10     => $"{field} = {Of(Of(Open), Of(Closed))}",
            _      => $"has({field})",
        };

        public string Condition(int depth)
        {
            if (depth > 0 && Once(3)) return $"({Condition(depth - 1)} {Of("and", "or")} {Condition(depth - 1)})";
            if (depth > 0 && Once(9)) return $"not {Condition(depth - 1)}";
            if (depth > 0 && Once(5))
            {
                string[] joined = ["@tr", "@tr", "@tr", "CardNumber", "Customer.Iin", "Shown", "Buyer.Name", "Buyer.Age", "Pan", "Cards[0]", "Rest", "N", "@mt"];
                if (spans) joined = [.. joined.Where(f => _source != QuerySource.Spans || f != "@mt"), "LogPin", "SpanPin", "LogPin", "SpanPin", "@name", "@duration", "@parent", .. twins];
                string field = Of(joined), not = Of("", "", "not ");
                var    outer = _source;
                _source = Source();
                string selected = Once(3) ? Of([.. joined.Where(f => _source != QuerySource.Spans || f != "@mt")]) : field == "@mt" && _source == QuerySource.Spans ? "@name" : field;
                string inner    = $"{field} {not}in (select {selected} {(_source == QuerySource.Events ? Of("", "from events ") : $"from {Written[_source]} ")}where {Condition(depth - 1)})";
                if (spans && Once(4)) inner = $"{field} {not}in (select {selected} from {Written[_source]})";   // of all there is
                _source = outer;
                return inner;
            }
            // Of a document in a property only that it is there: what else it says as one text is the road left out.
            return random.Next(11) switch
            {
                0      => Of("first", "last", "'longer than'", "quoted", "Step", "name"),
                < 5    => Compared(Of(Open)),
                5 or 6 => $"{Of("has", "isDefined")}({Of([.. Mixed.Where(static m => !m.StartsWith("fromXml", StringComparison.Ordinal))])})",
                _      => Compared(Of(Closed)),
            };
        }

        private string Where(int depth) => Once(3) ? "" : " where " + Condition(depth);

        private string Pick()
        {
            string where = Once(3) ? " where " + Condition(1) : "";
            return random.Next(7) switch
            {
                0      => where.Length == 0 ? "count(*)" : $"count({where.Trim()})",
                1      => $"count({Field()}{where})",
                2      => $"{Of(spans ? ["sum", "min", "max", "avg", "p50", "p95"] : ["sum", "min", "max", "avg"])}({(Once(3) ? Of(Closed) : Of(Open))}{where})",
                _      => $"{Of("first", "last", "list")}({Field()}{where})",
            };
        }

        /// <summary>A query of plain properties, which storage answers off its columns: groups of any values, or events in an order of their own.</summary>
        public string PlainQuery()
        {
            string[] shown = ["N", "Shown", "Url", "Customer.Name", "@l", "@mt", "@service", "SpanPin"];
            string[] other = ["CardNumber", "Customer.Iin", "Pan", "Buyer.Name", "Buyer.Age", "Rest", "['CardNumber']", "LogPin", "LogTwin", "Body", "Cards"];
            string Any() => Once(2) ? Of(shown) : Of(other);

            string where = random.Next(3) switch { 0 => "", 1 => $" where {Compared(Any())}", _ => $" where {Compared(Any())} and {Compared(Any())}" };
            if (Once(4))
            {
                string[] fields = [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => Any())];
                return $"select {string.Join(", ", fields)} from events{where} order by {Of("N", "N", "Shown", "Url", Any())}{Of("", " desc")} limit {random.Next(1, 30)}";
            }
            string[] keys  = [.. Enumerable.Range(0, random.Next(0, 3)).Select(_ => Any()).Distinct()];
            string[] picks = [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => random.Next(6) switch
            {
                0 => "count(*)",
                1 => $"count({Any()})",
                2 => $"count(* where {Compared(Any())})",
                3 => $"{Of("first", "last", "list")}({Any()}{(Once(3) ? $" where {Compared(Any())}" : "")})",
                _ => $"{Of("sum", "avg", "min", "max", "p50", "p95")}({(Once(6) ? Of(other) : Of("N", "N", "Shown", "Customer.Name"))})",
            })];
            string by    = keys.Length > 0 ? " group by " + string.Join(", ", keys) : "";
            return $"select {string.Join("", keys.Select(static k => k + ", "))}{string.Join(", ", picks)} from events{where}{by}{(Once(3) ? " limit " + random.Next(1, 6) : "")}";
        }

        public string Query()
        {
            _source = Source();
            string source = Written[_source];
            string limit = Once(2) ? " limit " + random.Next(1, 30) : "";
            if (Once(3))
            {
                string[] fields = [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => Field())];
                string order = Once(2) ? $" order by {(Once(4) ? Of(Closed) : Of(Open))}{Of("", " desc")}" : "";
                return $"select {string.Join(", ", fields)} from {source}{Where(2)}{order}{limit}";
            }
            string[] picks = [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => Pick())];
            string[] keys  = Once(4) ? [] : [.. Enumerable.Range(0, random.Next(1, 3)).Select(_ => random.Next(4) switch
            {
                0 or 1 => Of(Closed),
                2      => Of([.. Mixed.Where(static m => !m.StartsWith("fromXml", StringComparison.Ordinal))]),
                _      => Of(Open),
            }).Distinct()];
            string shown = keys.Length > 0 && !Once(3) ? string.Join(", ", keys) + ", " : "";
            string by    = keys.Length > 0 ? " group by " + string.Join(", ", keys) : "";
            // By a document whole is the road left out: its text would be put in order with the hidden values in it.
            string first = picks[0].Split(" where ")[0].TrimEnd(')') + ")";
            bool   whole = Array.Exists(Mixed, m => first.EndsWith($"({m.TrimEnd(')')})", StringComparison.Ordinal));
            string sort  = Once(3) ? $" order by {Of([.. keys.Where(k => !Mixed.Contains(k)), whole ? "count(*)" : Of("count(*)", first)])}{Of("", " desc")}" : "";
            return $"select {shown}{string.Join(", ", picks)} from {source}{Where(2)}{by}{sort}{limit}";
        }
    }

    // ── The question ──────────────────────────────────────────────────────────

    /// <summary>
    /// <c>AMETO_SILENCE_QUERIES</c> and <c>AMETO_SILENCE_SEED</c> ask for more of them, and for others.
    /// </summary>
    [Theory]
    [InlineData(McpMaskingMode.Standard, false)]
    [InlineData(McpMaskingMode.Strict,   false)]
    [InlineData(McpMaskingMode.Standard, true)]
    [InlineData(McpMaskingMode.Strict,   true)]
    public async Task TwoServicesThatDifferInHiddenValuesAlone_AreAnsweredAlike(McpMaskingMode mode, bool spans)
    {
        var engine = host.Services.GetRequiredService<StorageEngine>();
        var store  = host.Services.GetRequiredService<McpStore>();
        await WrittenAsync(engine);
        var tool = new QueryTool(host.Services.GetRequiredService<IQueryExecutor>(), engine, store,
            host.Services.GetRequiredService<ISpanSource>(), host.Services.GetRequiredService<ITraceProvider>());
        var ask  = Services.Select(service => new McpProfile { Id = service, Name = service, KeyHash = "", Services = [service], MaskingMode = mode, MaxEvents = 40 }).ToArray();

        async Task<string> Answer(int s, string query)
        {
            var result = await tool.RunAsync(new ToolCall
            {
                Profile = ask[s], Snapshot = store.Current, Now = Start.AddMinutes(40), TimedOut = static () => false, MayQuerySpans = spans,
                Args = new Dictionary<string, JsonElement> { ["query"] = JsonSerializer.SerializeToElement(query) },
            }, CancellationToken.None);
            return $"{result.Status} {result.Events} {result.Stats?.Total}\n{result.Text}";
        }

        // The tokens of each service's values, for a query to filter with.
        var tokens = new string[2][];
        for (int s = 0; s < 2; s++)
            tokens[s] = [.. Hidden[s].Select(value => store.Current.Standard.TokenOfText(Text(value), value is int or double))];

        int queries = int.TryParse(Environment.GetEnvironmentVariable("AMETO_SILENCE_QUERIES"), out int n) ? n : 1_500;
        int seed    = int.TryParse(Environment.GetEnvironmentVariable("AMETO_SILENCE_SEED"), out int given) ? given : 24;
        var write   = new Writer(new Random(seed * 2 + (int)mode), spans, mode == McpMaskingMode.Strict ? StrictTwins : Twins);
        int answered = 0, told = 0;
        for (int q = 0; q < queries; q++)
        {
            string query = write.Query();
            var answers = new string[2];
            for (int s = 0; s < 2; s++)
            {
                string mine = query;
                foreach (int value in (int[])[0, 3, 5]) mine = mine.Replace($"{{T{value}}}", tokens[s][value]);
                string raw = await Answer(s, mine);
                // A token may hold the digits of a number that is hidden, by chance: the secret of a host is another one each time.
                string besideTokens = TokenOrItsStart.Replace(raw, "h:");
                foreach (object value in Hidden[s])
                    if (value is not bool && besideTokens.Contains(Text(value), StringComparison.OrdinalIgnoreCase)) Assert.Fail($"{Text(value)} is shown by\n{mine}\n{raw}");
                answers[s] = Read(raw, s, store).Replace(Services[s], "service");
            }
            if (answers[0] != answers[1])
            {
                var (mine, theirs) = (answers[0].Split('\n'), answers[1].Split('\n'));
                int line = Enumerable.Range(0, Math.Max(mine.Length, theirs.Length)).First(i => mine.ElementAtOrDefault(i) != theirs.ElementAtOrDefault(i));
                Assert.Fail($"{mode}, query {q}: {query}\nline {line} of the answers\n{mine.ElementAtOrDefault(line)}\n{theirs.ElementAtOrDefault(line)}");
            }
            if (!answers[0].StartsWith(ToolResult.RefusedStatus, StringComparison.Ordinal)) answered++;
            if (answers[0].Contains('§')) told++;
        }
        // Most of what is made up is a query, and many show a hidden value as its token: else the test has asked nothing.
        Assert.True(answered > queries / 4 && told > queries / 10, $"{answered} answered and {told} with a token, of {queries}");
    }

    /// <summary>An executor that has the stream of events and nothing else.</summary>
    private sealed class EventsOnly(IQueryExecutor inner) : IQueryExecutor
    {
        public IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, CancellationToken ct = default) => inner.ExecuteAsync(request, ct);
    }

    /// <summary>
    /// The numbers of a table may be read off the columns of storage or off events. The answer is the same text both ways, the
    /// order of its rows and its notes too, and so of the two services it is as silent on the one road as on the other.
    /// </summary>
    [Theory]
    [InlineData(McpMaskingMode.Standard)]
    [InlineData(McpMaskingMode.Strict)]
    public async Task NumbersOffColumnsAndOffEvents_AreOneAnswer(McpMaskingMode mode)
    {
        var engine = host.Services.GetRequiredService<StorageEngine>();
        var store  = host.Services.GetRequiredService<McpStore>();
        await WrittenAsync(engine);
        await engine.FlushHotTierAsync();
        var executor = host.Services.GetRequiredService<IQueryExecutor>();
        QueryTool[] roads = [new(executor, engine, store, null, null), new(new EventsOnly(executor), engine, store, null, null)];
        // Each service alone, and the two together, where a key is told apart by the service it is of.
        string[][] profiles = [[Services[0]], [Services[1]], Services];
        var ask = profiles.Select((services, i) => new McpProfile { Id = "roads-" + i, Name = "roads", KeyHash = "", Services = services, MaskingMode = mode, MaxEvents = 40 }).ToArray();

        async Task<string> Answer(QueryTool road, int p, string query)
        {
            var result = await road.RunAsync(new ToolCall
            {
                Profile = ask[p], Snapshot = store.Current, Now = Start.AddMinutes(40), TimedOut = static () => false,
                Args = new Dictionary<string, JsonElement> { ["query"] = JsonSerializer.SerializeToElement(query) },
            }, CancellationToken.None);
            return $"{result.Status} {result.Events} {result.Stats?.Total}\n{result.Text}";
        }

        var write = new Writer(new Random(41 + (int)mode), spans: false, []);
        int answered = 0, told = 0, offColumns = 0;
        for (int q = 0; q < 1000; q++)
        {
            string query = write.PlainQuery();
            var alone = new string[2];
            for (int p = 0; p < ask.Length; p++)
            {
                long before     = SegmentReader.RowsTakenOffColumns;
                string columns  = await Answer(roads[0], p, query);
                if (SegmentReader.RowsTakenOffColumns > before) offColumns++;
                string events   = await Answer(roads[1], p, query);
                Assert.True(columns == events, $"{mode}, {string.Join(" and ", profiles[p])}: {query}\n{columns}\n{events}");
                foreach (object value in p < 2 ? Hidden[p] : [.. Hidden[0], .. Hidden[1]])
                    if (value is not bool) Assert.DoesNotContain(Text(value), TokenOrItsStart.Replace(columns, "h:"), StringComparison.OrdinalIgnoreCase);
                if (p < 2) alone[p] = Read(columns, p, store).Replace(Services[p], "service");
                if (!columns.StartsWith(ToolResult.RefusedStatus, StringComparison.Ordinal)) answered++;
                if (columns.Contains("h:")) told++;
            }
            Assert.True(alone[0] == alone[1], $"{mode}: {query}\n{alone[0]}\n{alone[1]}");
        }
        Assert.True(answered > 400 && told > 150 && offColumns > 300, $"{answered} answered, {told} with a token, {offColumns} off columns");
    }

    /// <summary>A token, or as much of one as a column's heading has room for: that is the query's own text, cut to a width.</summary>
    private static readonly Regex TokenOrItsStart = new("h:[0-9a-f]{12}|h:[0-9a-f]{0,11}…");

    /// <summary>
    /// An answer with each token written as the number of the value it stands for, a token of a whole object as the object
    /// with those in it. A long one, which the server need not remember, is the first, the second… such token of its answer.
    /// </summary>
    private static string Read(string answer, int s, McpStore store)
    {
        var met = new List<string>();
        // A column's heading is the query's own text, cut to a width, and a token in it with it.
        answer = Regex.Replace(answer, "h:[0-9a-f]{0,11}…", "h:…");
        return McpTesting.Token.Replace(answer, token => Read(token.Value, s, store, met));
    }

    private static string Read(string token, int s, McpStore store, List<string> met)
    {
        string? text = store.Vault.TryResolve(Convert.ToUInt64(token[2..], 16), out var entry) ? entry.Text : null;
        if (s == 0 && text is not null && (text.StartsWith("twin-", StringComparison.Ordinal) || Array.IndexOf(Enum.GetNames<SpanKind>(), text) >= 0)) text = "§=" + text;
        if (s == 1 && text is not null && text.StartsWith(Alone, StringComparison.Ordinal)) text = "§=" + text[Alone.Length..];
        foreach (var (value, i) in Hidden[s].Select(static (value, i) => (value, i)).OrderByDescending(static v => Text(v.value).Length))
            foreach (string spelled in new[] { Text(value), InXml(value), JsonSerializer.Serialize(value).Trim('"'), JsonEncodedText.Encode(Text(value)).ToString() }.Distinct())
                text = text?.Replace(spelled, $"§{i}");
        if (text is null || text.Length > 60)
        {
            if (!met.Contains(token)) met.Add(token);
            return $"§long {met.IndexOf(token)}";
        }
        // Of a document cut inside a hidden value a part of that value is left, under the token of the whole.
        return $"<{Regex.Replace(text, "\"Pin\":(?!\"?§|null).*$", "\"Pin\":…")}>";
    }
}
