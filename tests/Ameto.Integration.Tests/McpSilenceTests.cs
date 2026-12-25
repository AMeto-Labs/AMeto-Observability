using System.Buffers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ameto.Core;
using Ameto.Mcp;
using Ameto.Mcp.Masking;
using Ameto.Mcp.Tools;
using Ameto.Query;
using Ameto.Storage;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Integration.Tests;

/// <summary>
/// What a query may tell about a hidden value is that it is there and which others equal it, and nothing else. So it is
/// asked here of two services whose events differ in the hidden values alone — other texts, other lengths, in another
/// order —: whatever the query, the two answers are the same, once a token is read as the number of the value behind it.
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

    private static readonly DateTimeOffset Start = DateTimeOffset.UtcNow.AddMinutes(-30);

    // ── The events ────────────────────────────────────────────────────────────

    private static string Text(object value) => value switch
    {
        bool flag => flag ? "true" : "false",
        string s  => s,
        _         => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!,
    };

    private static string InXml(object value) => System.Security.SecurityElement.Escape(Text(value));

    /// <summary>The properties of event <paramref name="i"/>: of two services they are the same but for the hidden values.</summary>
    private static Dictionary<string, object?> Properties(int i, object[] hidden)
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

            for (int i = 0; i < Events; i++)
            {
                for (int s = 0; s < 2; s++)
                {
                    var buffer = new ArrayBufferWriter<byte>(1024);
                    var writer = new MessagePackWriter(buffer);
                    Pack(ref writer, Properties(i, Hidden[s]));
                    writer.Flush();
                    Assert.True(engine.TryWrite(new LogEventHeader
                    {
                        TimestampUtcTicks        = Start.AddSeconds(i * 7 % Events).UtcTicks,
                        Level                    = i % 5 == 0 ? LogLevel.Error : LogLevel.Information,
                        TraceIdHi                = 1, TraceIdLo = (ulong)(i / 4 + 1),
                        MessageTemplatePoolIndex = engine.TemplatePool.Intern("Step " + i % 3),
                        ServiceNamePoolIndex     = engine.TemplatePool.Intern(Services[s]),
                    }, buffer.WrittenSpan.ToArray()));
                }
                if (i == Events / 2) await engine.FlushHotTierAsync();   // one half on disk, one in memory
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

    /// <summary>What holds hidden values beside others: selected, counted and tested for being there, but not read as one text.</summary>
    private static readonly string[] Mixed =
    [
        "Body", "Customer", "Cut", "fromJson(Body)", "fromJson(Body).order", "fromJson(Body).items", "fromJson(Body).items[0]", "fromJson(Body).inner", "fromJson(Body).answer",
        "fromJson(Cut).order", "Body.order", "fromXml(Body, '/Reply')", "fromXml(Body, '/Reply/Holder')", "fromXml(Body, '//*')", "fromXml(Body, '/*/*[2]')", "fromXml(Body, '/Reply/*')",
        "fromXml(Body, '//Holder/@*')",
    ];

    private sealed class Writer(Random random)
    {
        private string Of(params string[] from) => from[random.Next(from.Length)];
        private bool   Once(int inMany) => random.Next(inMany) == 0;

        private string Field() => random.Next(5) switch { 0 or 1 => Of(Closed), 2 => Of(Mixed), _ => Of(Open) };

        /// <summary>None of them is a hidden value: whether one equals what the asker has already is an answer they may have.</summary>
        private string Literal() => Of("'m'", "'s1'", "'E1'", "'n1'", "5", "3", "50000", "null", "'{T0}'", "'{T3}'", "'{T5}'", "'zz'", "'/pay/1'");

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
                string field = Of(joined);
                return $"{field} {Of("", "", "not ")}in (select {(Once(3) ? Of(joined) : field)} {Of("", "from events ")}where {Condition(depth - 1)})";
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
                2      => $"{Of("sum", "min", "max", "avg")}({(Once(3) ? Of(Closed) : Of(Open))}{where})",
                _      => $"{Of("first", "last", "list")}({Field()}{where})",
            };
        }

        public string Query()
        {
            string limit = Once(2) ? " limit " + random.Next(1, 30) : "";
            if (Once(3))
            {
                string[] fields = [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => Field())];
                string order = Once(2) ? $" order by {(Once(4) ? Of(Closed) : Of(Open))}{Of("", " desc")}" : "";
                return $"select {string.Join(", ", fields)} from events{Where(2)}{order}{limit}";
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
            string sort  = Once(3) ? $" order by {Of([.. keys.Where(k => !Mixed.Contains(k)), Of("count(*)", picks[0].Split(" where ")[0].TrimEnd(')') + ")")])}{Of("", " desc")}" : "";
            return $"select {shown}{string.Join(", ", picks)} from events{Where(2)}{by}{sort}{limit}";
        }
    }

    // ── The question ──────────────────────────────────────────────────────────

    /// <summary>
    /// <c>AMETO_SILENCE_QUERIES</c> and <c>AMETO_SILENCE_SEED</c> ask for more of them, and for others.
    /// </summary>
    [Theory]
    [InlineData(McpMaskingMode.Standard)]
    [InlineData(McpMaskingMode.Strict)]
    public async Task TwoServicesThatDifferInHiddenValuesAlone_AreAnsweredAlike(McpMaskingMode mode)
    {
        var engine = host.Services.GetRequiredService<StorageEngine>();
        var store  = host.Services.GetRequiredService<McpStore>();
        await WrittenAsync(engine);
        var tool = new QueryTool(host.Services.GetRequiredService<IQueryExecutor>(), engine, store);
        var ask  = Services.Select(service => new McpProfile { Id = service, Name = service, KeyHash = "", Services = [service], MaskingMode = mode, MaxEvents = 40 }).ToArray();

        async Task<string> Answer(int s, string query)
        {
            for (int attempt = 1; ; attempt++)
            {
                var result = await tool.RunAsync(new ToolCall
                {
                    Profile = ask[s], Snapshot = store.Current, Now = Start.AddMinutes(40), TimedOut = static () => false,
                    Args = new Dictionary<string, JsonElement> { ["query"] = JsonSerializer.SerializeToElement(query) },
                }, CancellationToken.None);
                // A detector's bound is a time by the clock, which a thread that a busy machine stops for as long passes too:
                // a text is then hidden whole, and the answer counts it. That says nothing of the values, and is asked again.
                if (attempt < 5 && result.Stats?.ByDetector.ContainsKey(MaskStats.Unscannable) == true) continue;
                return $"{result.Status} {result.Events} {result.Stats?.Total}\n{result.Text}";
            }
        }

        // The tokens of each service's values, for a query to filter with.
        var tokens = new string[2][];
        for (int s = 0; s < 2; s++)
            tokens[s] = [.. Hidden[s].Select(value => store.Current.Standard.TokenOfText(Text(value), value is int or double))];

        int queries = int.TryParse(Environment.GetEnvironmentVariable("AMETO_SILENCE_QUERIES"), out int n) ? n : 1_500;
        int seed    = int.TryParse(Environment.GetEnvironmentVariable("AMETO_SILENCE_SEED"), out int given) ? given : 24;
        var write   = new Writer(new Random(seed * 2 + (int)mode));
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
                foreach (object value in Hidden[s])
                    if (value is not bool && raw.Contains(Text(value), StringComparison.OrdinalIgnoreCase)) Assert.Fail($"{Text(value)} is shown by\n{mine}\n{raw}");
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
