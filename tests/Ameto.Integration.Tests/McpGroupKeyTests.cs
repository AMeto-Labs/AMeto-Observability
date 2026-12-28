using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Ameto.Core;
using Ameto.Mcp;
using Ameto.Mcp.Masking;
using Ameto.Mcp.Tools;
using Ameto.Query;
using Ameto.Query.Filtering;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;

namespace Ameto.Integration.Tests;

/// <summary>
/// A table over several services with a rule that is about some of them: a group's key, and every value of one event, is
/// shown by the rules for the service of its events, and events that show the key differently are different groups.
/// </summary>
public sealed class McpGroupKeyTests(McpEndpointTests.Host host) : IClassFixture<McpEndpointTests.Host>
{
    private const string Name = "ivan.petrov", Card = "4111 1111 1111 1111";

    private static readonly string[] Fields = ["buyer.tag", "fromJson(doc).docpin", "fromXml(xml, '/r/docpin/text()')", "doc"];

    private static async Task Rule(HttpClient admin, object rule)
    {
        using var response = await admin.PostAsJsonAsync("/api/mcp/rules", rule);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static Task<(string Text, bool IsError)> Ask(McpClient client, string query)
    {
        // What has no source is the aggregation's own language.
        string tool = query.Contains(" from ") ? "logs_query" : "logs_aggregate";
        return McpTesting.CallAsync(client, tool, new() { ["query"] = query });
    }

    private static async Task<string> Table(McpClient client, string query)
    {
        var (text, isError) = await Ask(client, query);
        Assert.False(isError, query + "\n" + text);
        return text;
    }

    private static async Task<string> Refusal(McpClient client, string query)
    {
        var (text, isError) = await Ask(client, query);
        Assert.True(isError, query + "\n" + text);
        return text;
    }

    /// <summary>The rows: the lines under the header of a grid, or the blocks under their numbers where a value is long.</summary>
    private static string[] Rows(string table) => table.Contains("\n[1]\n") ? Regex.Split(table, @"^\[\d+\]\n", RegexOptions.Multiline)[1..] :
        [.. table[(table.IndexOf("\n\n", StringComparison.Ordinal) + 2)..].Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(static l => l.TrimEnd())];

    private async Task<McpClient> ReaderAsync(HttpClient admin, string[] services, string mode = "standard")
    {
        var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "keys " + Guid.NewGuid().ToString("N"), services, maskingMode = mode });
        return await McpTesting.ConnectAsync(host, key);
    }

    private static McpTesting.Event Event(string service, string value, DateTimeOffset at) => new(service, "an event")
    {
        At = at,
        Properties =
        {
            ["buyer.tag"] = value, ["doc"] = $$"""{"docpin":"{{value}}"}""", ["xml"] = $"<r><docpin>{value}</docpin></r>", ["n"] = 1,
        },
    };

    /// <summary>
    /// Events in storage are counted off its columns, with none of them built, whatever the rules tell apart: and the table is
    /// the one the events gave before they were stored.
    /// </summary>
    [Fact]
    public async Task ATableOffTheColumnsOfStorage_IsTheOneOfItsEvents()
    {
        var admin = await host.AdminAsync();
        string ruled = McpTesting.NewService(), kept = McpTesting.NewService(), free = McpTesting.NewService();
        await Rule(admin, new { field = "buyer.tag", action = "hash",   services = new[] { ruled } });
        await Rule(admin, new { field = "buyer.tag", action = "remove", services = new[] { kept } });
        await Rule(admin, new { field = "*.docpin",  action = "hash",   services = new[] { ruled, kept } });
        await Rule(admin, new { field = "size",      action = "hash",   services = new[] { kept } });
        var at     = DateTimeOffset.UtcNow.AddMinutes(-4);
        var events = Enumerable.Range(0, 60).Select(i =>
        {
            var written = Event(i % 3 == 0 ? ruled : i % 3 == 1 ? kept : free, i % 4 == 0 ? Name : i % 4 == 1 ? Card : "plain" + i % 5, at.AddSeconds(i));
            written.Properties["size"] = i % 2 == 0 ? i % 7 : i % 7 + 0.5;
            written.Properties["paid"] = i % 10 == 3 ? 4111111111111111 : i;     // a number a search would hide
            return written;
        }).ToArray();
        await McpTesting.IngestAsync(admin, events);

        string[] queries =
        [
            "select buyer.tag, count(*) group by buyer.tag", "select doc, count(*), count(n) group by doc", "select size, sum(n) group by size",
            "select @service, buyer.tag, size, count(*) group by @service, buyer.tag, size", "select @l, xml, buyer.tag, count(size) group by @l, xml, buyer.tag",
            "select buyer.tag, count(paid), sum(paid), avg(paid) group by buyer.tag",
        ];
        // The same as a whole query of the Query page's language, which has a road of its own to the columns.
        queries = [.. queries, .. queries.Select(static query => query.Replace(" group by", " from events group by"))];
        await using var client = await ReaderAsync(admin, [ruled, kept, free]);
        // As they come: rows alike are in one order, in storage as before it.
        async Task<string[]> Tables() => [.. (await Task.WhenAll(queries.Select(query => Table(client, query + " limit 200")))).Select(static table => string.Join("\n", Rows(table)))];

        string[] ofEvents = await Tables();
        // A flush asked for while the server is at one of its own does nothing.
        var engine = host.Services.GetRequiredService<Ameto.Storage.StorageEngine>();
        for (int wait = 0; wait < 200 && AnyInMemory(); wait++) { await engine.FlushHotTierAsync(); await Task.Delay(25); }
        Assert.False(AnyInMemory());
        long made = Ameto.Storage.SegmentReader.RowsMaterialised, offColumns = Ameto.Storage.SegmentReader.RowsTakenOffColumns;
        string[] ofColumns = await Tables();

        Assert.Equal(ofEvents, ofColumns);
        // Counters of the whole process: a server that runs may read an event or two for itself.
        Assert.True(Ameto.Storage.SegmentReader.RowsTakenOffColumns - offColumns >= queries.Length * events.Length);
        Assert.InRange(Ameto.Storage.SegmentReader.RowsMaterialised - made, 0, events.Length - 1);
        Assert.Matches(McpTesting.Token, ofColumns[0]);
        Assert.Contains(Name, ofColumns[0]);
        foreach (string paid in new[] { ofColumns[5], ofColumns[11] })
        {
            Assert.DoesNotContain("41111", paid);
            Assert.DoesNotContain("e+", paid, StringComparison.OrdinalIgnoreCase);     // nor in what it adds to the others
        }
        Assert.Contains("left out of sum, min, max", await Table(client, queries[11]));

        bool AnyInMemory()
        {
            using var hot = engine.OpenHotTierReader();
            return hot.ReadAll().Any();
        }
    }

    [Theory]
    [InlineData("hash",      "standard", Name)]
    [InlineData("remove",    "standard", Name)]
    [InlineData("keepLast4", "standard", Name)]
    [InlineData("keep",      "strict",   Name)]
    [InlineData("keep",      "standard", Card)]
    public async Task AKey_IsShownByTheRulesOfTheServiceOfItsEvents(string action, string mode, string value)
    {
        var admin = await host.AdminAsync();
        string ruled = McpTesting.NewService(), free = McpTesting.NewService();
        foreach (string field in new[] { "buyer.tag", "*.docpin" })
            await Rule(admin, new { field, action, services = new[] { ruled.ToUpperInvariant() } });   // a service is one in any case
        var at = DateTimeOffset.UtcNow.AddMinutes(-4);
        await McpTesting.IngestAsync(admin, Event(ruled, value, at), Event(free, value, at.AddSeconds(1)), Event(ruled, value, at.AddSeconds(2)), Event(free, value, at.AddSeconds(3)));
        var (open, hidden) = action == "keep" ? (ruled, free) : (free, ruled);

        foreach (string field in Fields)
        {
            if (field != "buyer.tag" && action == "keep") continue;   // see WhatStandsBesideAKey_IsNoneOfTheOtherServices
            await using var client = await ReaderAsync(admin, [ruled, free], mode);   // a profile has so many calls a minute
            foreach (string query in new[]
                     {
                         $"select @service, {field} from events",
                         $"select @service, count(*) from events group by @service, {field}",
                         $"select @service, {field}, count(*) from events group by @service, {field}",
                         $"select {field}, count(*), first(@service) from events group by {field}",
                         $"select {field}, first(@service), list(@service) from events group by {field} limit 5",
                         $"select @service, first({field}) from events group by @service",
                         $"select @service, last({field}) from events group by @service",
                         $"select @service, list({field}) from events group by @service",
                     })
            {
                string[] rows = Rows(await Table(client, query));
                Assert.Equal(query.Contains("group by") ? 2 : 4, rows.Length);
                foreach (string row in rows)
                {
                    Assert.NotEqual(row.Contains(ruled), row.Contains(free));
                    if (query.Contains("@service, count")) continue;   // the key is not shown
                    Assert.Equal(row.Contains(open), row.Contains(value));
                    if (row.Contains(open)) Assert.DoesNotMatch(McpTesting.Token, row);
                }
            }
            Assert.Contains("2 groups", await Table(client, $"select count(*) from events group by {field}"));

            // One value of all the rows together, each by its own rules.
            string all = await Table(client, $"select list({field}) from events");
            Assert.Equal(2, Regex.Matches(all, Regex.Escape(value)).Count);
        }

        await using var asked = await ReaderAsync(admin, [ruled, free], mode);
        foreach (string source in new[] { "", " from events" })
        {
            string table = await Table(asked, $"select buyer.tag, count(*){source} group by buyer.tag");
            Assert.Contains("2 groups", table);
            string[] rows = Rows(table);
            Assert.Equal(2, rows.Length);
            Assert.Single(rows, row => row.Contains(value));
            Assert.All(rows, static row => Assert.Matches("(^|\\s)2(\\s|$)", row));

            table = await Table(asked, $"select @service, buyer.tag, count(*), count(n){source} group by @service, buyer.tag");
            rows  = Rows(table);
            Assert.Contains(value,       rows.Single(row => row.Contains(open)));
            Assert.DoesNotContain(value, rows.Single(row => row.Contains(hidden)));

            // Whichever of the keys it is that the services show differently.
            foreach (string keys in new[] { "n, buyer.tag", "buyer.tag, n", "@l, n, buyer.tag" })
                foreach (string more in source.Length == 0 ? new[] { "" } : ["", ", first(@service)"])
                {
                    rows = Rows(await Table(asked, $"select {keys}, count(*){more}{source} group by {keys}"));
                    Assert.Equal(2, rows.Length);
                    Assert.Single(rows, row => row.Contains(value));
                }
        }

        // What is asked is judged by all the services together, as before: an order and a least value are of all the rows.
        if (value == Card) return;   // of what a detector alone finds the least may be asked, as in a search
        foreach (string query in new[]
                 {
                     "select min(buyer.tag) from events", "select max(buyer.tag) group by @service", "select buyer.tag from events order by buyer.tag",
                     "select buyer.tag, count(*), first(@t) from events group by buyer.tag order by buyer.tag", "select first(buyer.tag) as f from events group by @service order by f",
                 })
            Assert.Contains("hidden field", await Refusal(asked, query));
    }

    /// <summary>Services with a rule each that say the same: their events are one group, as they were.</summary>
    [Fact]
    public async Task EventsThatShowTheKeyAlike_AreOneGroup()
    {
        var admin = await host.AdminAsync();
        string one = McpTesting.NewService(), two = McpTesting.NewService(), three = McpTesting.NewService();
        await Rule(admin, new { field = "buyer.tag", action = "hash", services = new[] { one, two } });
        var at = DateTimeOffset.UtcNow.AddMinutes(-4);
        await McpTesting.IngestAsync(admin, Event(one, Name, at), Event(two, Name, at.AddSeconds(1)), Event(three, Name, at.AddSeconds(2)), Event(one, "another", at.AddSeconds(3)),
                                     new McpTesting.Event(one, "without") { At = at.AddSeconds(4) }, new McpTesting.Event(three, "without") { At = at.AddSeconds(5) });
        await using var client = await ReaderAsync(admin, [one, two, three]);

        foreach (string query in new[]
                 {
                     "select buyer.tag, count(*) group by buyer.tag", "select buyer.tag, count(*) from events group by buyer.tag",
                     "select buyer.tag, count(*), last(@l) from events group by buyer.tag",
                 })
        {
            string[] rows = Rows(await Table(client, query));
            Assert.Equal(4, rows.Length);
            Assert.Single(rows, static row => McpTesting.Token.IsMatch(row) && Regex.IsMatch(row, "\\s2(\\s|$)"));   // of one and two
            Assert.Single(rows, static row => McpTesting.Token.IsMatch(row) && Regex.IsMatch(row, "\\s1(\\s|$)"));
            Assert.Single(rows, static row => row.Contains(Name) && Regex.IsMatch(row, "\\s1(\\s|$)"));
            Assert.Single(rows, static row => !row.Contains(Name) && !McpTesting.Token.IsMatch(row) && Regex.IsMatch(row, "\\s2(\\s|$)"));   // without the key, whatever the service
        }
    }

    /// <summary>
    /// Two pairs of services that differ in the hidden values alone, which in one pair are the values the other service
    /// shows and in the other pair are not: the tables are the same, once a token is read as the first, the second… of its table.
    /// </summary>
    [Theory]
    [InlineData("hash")]
    [InlineData("remove")]
    public async Task WhatTheRulesHide_ChangesNothingElseInTheTable(string action)
    {
        var admin = await host.AdminAsync();
        var pairs = new (string Ruled, string Free)[2];
        for (int p = 0; p < 2; p++)
        {
            pairs[p] = ("ruled-" + McpTesting.NewService(), "free-" + McpTesting.NewService());   // rows alike in all else come in the order of the names
            foreach (string field in new[] { "buyer.tag", "*.docpin" })
                await Rule(admin, new { field, action, services = new[] { pairs[p].Ruled } });
            var at = DateTimeOffset.UtcNow.AddMinutes(-9);
            // Nine events of each service, of three values: the third the newest and the first the most frequent.
            var events = new List<McpTesting.Event>();
            for (int i = 0; i < 9; i++)
            {
                string value = "name-" + (i < 4 ? 1 : i < 7 ? 2 : 3);
                events.Add(Event(pairs[p].Free, value, at.AddSeconds(2 * i)));
                events.Add(Event(pairs[p].Ruled, p == 0 ? value : "other-" + (9 - value[^1] + '0'), at.AddSeconds(2 * i + 1)));
            }
            await McpTesting.IngestAsync(admin, [.. events]);
        }

        int asked = 0;
        foreach (string field in Fields)
        {
            var clients = new[] { await ReaderAsync(admin, [pairs[0].Ruled, pairs[0].Free]), await ReaderAsync(admin, [pairs[1].Ruled, pairs[1].Free]) };
            string[] queries =
            [
                $"select {field}, count(*) from events group by {field}",
                $"select {field}, count(*) from events group by {field} limit 2",
                $"select count(*) from events group by {field} limit 1",
                $"select count(*), {field}, @service from events group by @service, {field}",
                $"select {field}, count(* where n = 1) as c from events group by {field} order by c",
                $"select {field}, count(* where n = 1) as c, list({field}) from events group by {field} order by c desc limit 3",
                $"select first({field}), last({field}), list({field}), count({field}) from events",
                $"select {field}, max(n), first(@service) from events group by {field}, @l",
                $"select {field}, @service from events limit 7",
                "select buyer.tag, count(*) group by buyer.tag",
                "select buyer.tag, count(*), sum(n) group by buyer.tag, @l limit 2",
                "select count(*), count(buyer.tag) group by @service",
            ];
            foreach (string query in queries)
            {
                string[] tables = [Read(await Table(clients[0], query), pairs[0]), Read(await Table(clients[1], query), pairs[1])];
                Assert.True(tables[0] == tables[1], $"{query}\n{tables[0]}\n{tables[1]}");
                asked++;
            }
            foreach (var client in clients) await client.DisposeAsync();
        }
        Assert.Equal(48, asked);

        static string Read(string table, (string Ruled, string Free) pair)
        {
            var met = new List<string>();
            string read = McpTesting.Token.Replace(table, token =>
            {
                if (!met.Contains(token.Value)) met.Add(token.Value);
                return "§" + met.IndexOf(token.Value);
            });
            // The columns of a table are as wide as what is in them, and the two were not asked in the same second.
            read = read[read.IndexOf(" UTC ", StringComparison.Ordinal)..];
            return Regex.Replace(read.Replace(pair.Ruled, "ruled").Replace(pair.Free, "free"), " {2,}|-{3,}", "  ");
        }
    }

    /// <summary>
    /// Groups of a built-in field that are alike in what they are ordered by come as those of any other field do: the one
    /// with the newest event first. Two services whose events differ in one masked part of a text are answered alike.
    /// </summary>
    [Fact]
    public async Task EqualGroupsOfABuiltInField_ComeInTheOrderOfAnyOther()
    {
        const string Other = "5555 5555 5555 4444";
        var admin = await host.AdminAsync();
        var at    = DateTimeOffset.UtcNow.AddMinutes(-9);
        var tables = new List<string>[2];
        var engine = host.Services.GetRequiredService<Ameto.Storage.StorageEngine>();
        for (int s = 0; s < 2; s++)
        {
            string service = McpTesting.NewService();
            void Said(int n, string card)
            {
                string template = $"said {card} here";
                Assert.True(engine.TryWrite(new Ameto.Core.LogEventHeader
                {
                    TimestampUtcTicks        = at.AddSeconds(n).UtcTicks,
                    Level                    = n == 1 ? LogLevel.Error : LogLevel.Warning,
                    MessageTemplatePoolIndex = engine.TemplatePool.Intern(template),
                    ServiceNamePoolIndex     = engine.TemplatePool.Intern(service),
                }, [0x81, 0xa1, (byte)'n', (byte)n], template, new ExceptionInfo      // { "n": n }
                {
                    Type = "System.InvalidOperationException", Message = $"outer {card} text", StackTrace = $"   at A.B({card})",
                    Inner = new ExceptionInfo { Type = "System.ArgumentException", Message = $"inner {card} text" },
                }.ToBytes()));
            }
            Said(1, s == 0 ? Card : Other);
            Said(2, s == 0 ? Other : Card);

            await using var client = await ReaderAsync(admin, [service]);
            tables[s] = [];
            foreach (string field in new[] { "@mt", "@x.message", "@x.stack", "@x.inner.message" })
                foreach (string query in new[]
                {
                    $"select {field}, count(*), sum(n) group by {field}",
                    $"select {field}, count(*), sum(n) from events group by {field}",
                    $"select {field}, @l, count(*), sum(n) from events group by @l, {field}",
                    $"select {field}, count(* where n > 0), sum(n) from events group by {field}",
                    $"select {field}, count(* where n > 0) as c, sum(n) from events group by {field} order by c",
                })
                {
                    string[] rows = Rows(await Table(client, query));
                    Assert.True(rows.Length == 2, query + "\n" + string.Join("\n", rows));
                    Assert.DoesNotContain(Card, string.Concat(rows));
                    Assert.DoesNotContain(Other, string.Concat(rows));
                    tables[s].Add($"{query}: the first is of event {Regex.Match(rows[0], @"([12])\s*$").Groups[1].Value}");
                }
            var (overview, failed) = await McpTesting.CallAsync(client, "logs_overview", []);
            Assert.False(failed, overview);
            string top = overview[overview.IndexOf("most frequent message templates", StringComparison.Ordinal)..].Split('\n')[2];
            tables[s].Add("logs_overview: the first is of event " + (top.Contains("Warning") ? 2 : top.Contains("Error") ? 1 : 0));
        }
        Assert.Equal(tables[0], tables[1]);
        Assert.All(tables[0], static first => Assert.EndsWith("event 2", first));
    }

    /// <summary>
    /// The server remembers which values the tokens of its answers stand for, of the latest ones: a table of many groups, of
    /// which one is shown, may not push the tokens of the answers before it out.
    /// </summary>
    [Theory]
    [InlineData("select shown.pin, count(*) group by shown.pin limit 1")]
    [InlineData("select shown.pin, count(*) from events group by shown.pin limit 1")]
    [InlineData("select shown.pin, count(*) as n, last(@mt) from events group by shown.pin limit 1")]
    public async Task OnlyTheTokensThatAreShown_AreRemembered(string query)
    {
        var admin = await host.AdminAsync();
        string ruled = McpTesting.NewService(), free = McpTesting.NewService(), tag = Guid.NewGuid().ToString("N")[..8];
        await Rule(admin, new { field = "shown.pin", action = "hash", services = new[] { ruled } });
        string[] values = [.. Enumerable.Range(0, 6).Select(i => "pin-" + i + "-" + tag)];
        var at = DateTimeOffset.UtcNow.AddMinutes(-4);
        await McpTesting.IngestAsync(admin, [.. values.Select((value, i) => new McpTesting.Event(ruled, "an event") { At = at.AddSeconds(i), Properties = { ["shown.pin"] = value } })]);

        await using var client = await ReaderAsync(admin, [ruled, free]);
        Assert.Contains("6 groups", await Table(client, query));
        var store = host.Services.GetRequiredService<McpStore>();
        string[] known = [.. values.Where(value =>
            MaskToken.TryParse(store.Current.Standard.TokenOfText(value, isNumber: false, remember: false), out ulong token) && store.Vault.TryResolve(token, out _))];
        Assert.Equal([values[5]], known);   // the newest, which is the row
    }

    /// <summary>Many documents, each logged by both services and shown alike by both: a group for each, however many there are.</summary>
    [Fact]
    public async Task EachOfManyDocuments_IsOneGroup()
    {
        const int Bodies = 2_600;
        var admin = await host.AdminAsync();
        string ruled = McpTesting.NewService(), free = McpTesting.NewService();
        await Rule(admin, new { field = "*.docpin", action = "hash", services = new[] { ruled } });
        string parts = string.Join(",", Enumerable.Range(0, 30).Select(static k => $"\"deliveryPart{k:00}\":{k}"));
        var at = DateTimeOffset.UtcNow.AddMinutes(-9);
        foreach (string service in new[] { ruled, free })
            foreach (int[] some in Enumerable.Range(0, Bodies).Chunk(500))
                await McpTesting.IngestAsync(admin, [.. some.Select(i => new McpTesting.Event(service, "an event")
                {
                    At = at.AddMilliseconds(i),
                    Properties = { ["body"] = "{\"order\":{\"customer\":{\"delivery\":{\"address\":{\"orderNumber\":" + i + "," + parts + "}}}}}" },
                })]);

        await using var client = await ReaderAsync(admin, [ruled, free]);
        foreach (string query in new[] { "select count(*) group by body limit 1", "select count(*), first(@l) from events group by body limit 1" })
        {
            string table = await Table(client, query);
            Assert.True(table.Contains($"{2 * Bodies} events read · {Bodies} groups"), table);
            Assert.DoesNotContain("PARTIAL", table);
            Assert.True(Regex.IsMatch(table, "\\s2\\s*$", RegexOptions.Multiline), table);
        }
    }

    /// <summary>
    /// What a key is shown as may be the same in two services where a value that is a part of it, or that it is a part of, is
    /// not: a row is of the services that have the same rules about the key.
    /// </summary>
    /// <param name="shown">The rows with the value in the open.</param>
    [Theory]
    // A keep on a place in a document does not keep the document's text from the detectors, nor so, for some of the services, what a query finds there.
    [InlineData("standard", "docpin", "keep", null, null, "doc", "list(fromJson(doc).docpin)", Card, 0)]
    [InlineData("standard", "docpin", "keep", null, null, "xml", "list(fromXml(xml, '/r/docpin/text()'))", Card, 0)]
    [InlineData("strict",   "docpin", "keep", null, null, "doc", "list(fromJson(doc).docpin)", Name, 0)]
    // A document one service shows as stored, with what a rule hides in it.
    [InlineData("standard", "doc", "keep", "*.docpin", "remove", "fromJson(doc).docpin", "list(doc)", Name, 1)]
    [InlineData("standard", "doc", "keep", "*.docpin", "hash",   "fromJson(doc).docpin", "list(doc)", Name, 1)]
    [InlineData("standard", "xml", "keep", "*.docpin", "hash",   "fromXml(xml, '/r/docpin/text()')", "list(xml)", Name, 1)]
    // A document in a document, which one service shows as stored.
    [InlineData("standard", "nest.inner", "keep", "*.docpin", "remove", "fromJson(nest).inner", "list(nest)", Name, 1)]
    [InlineData("standard", "nest.inner", "keep", "*.docpin", "hash",   "fromJson(nest).inner", "list(nest)", Name, 1)]
    [InlineData("standard", "env.r.b",    "keep", "*.docpin", "remove", "fromXml(env, '/r/b/text()')", "list(env)", Name, 1)]
    // Not all that is left out of a document is counted as hidden.
    [InlineData("standard", "goods.items", "keepLast4", null, null, "goods", "list(goods)", Name, 1)]
    [InlineData("standard", "docpin", "remove", null, null, "noted",  "list(noted)",  Name, 1)]
    [InlineData("standard", "docpin", "hash",   null, null, "marked", "list(marked)", Name, 1)]
    // Strict mode hides a flag that is a key and no other.
    [InlineData("strict",   "flag",   "hash", null, null, "flag", "list(flag)", "true", 1)]
    [InlineData("strict",   "flag",   "keepLast4", null, null, "flag", "list(flag)", "true", 1)]
    // A number in a path is a position in a list, which the rules do not name, or a name in an object. A key is hidden by the rules for both; here is a list.
    [InlineData("standard", "goods.items.sku", "hash", "goods.items.0.sku", "hash", "fromJson(goods).items[0].sku", "list(goods)", Name, 1)]
    // Deeper than is looked through.
    [InlineData("standard", "*.deep", "hash", null, null, "far", "list(fromJson(far).a.a.a.a.a.a.a.a.a.a.a.a.a.a.a.a.a.a.a.a.a.a.a.a.a.a.deep)", Name, 1)]
    public async Task WhatStandsBesideAKey_IsNoneOfTheOtherServices(
        string mode, string field, string action, string? alsoField, string? alsoAction, string key, string beside, string value, int shown)
    {
        var admin = await host.AdminAsync();
        string ruled = McpTesting.NewService(), free = McpTesting.NewService(), p = "p" + Guid.NewGuid().ToString("N")[..8];
        // Properties of this case alone: a rule for all the services is one for the other tests' too.
        string Own(string text) => Regex.Replace(text, @"\b(docpin|doc|xml|goods|far|deep|nest|env|noted|marked|flag)\b", m => p + m.Value);
        await Rule(admin, new { field = Own(field), action, services = new[] { ruled } });
        if (alsoField is not null) await Rule(admin, new { field = Own(alsoField), action = alsoAction });
        var at = DateTimeOffset.UtcNow.AddMinutes(-4);
        McpTesting.Event One(string service, int second) => new(service, "an event")
        {
            At = at.AddSeconds(second),
            Properties =
            {
                [p + "doc"]   = "{\"" + p + "docpin\":\"" + value + "\"}",
                [p + "xml"]   = $"<r><{p}docpin>{value}</{p}docpin></r>",
                [p + "goods"] = "{\"items\":[{\"sku\":\"" + value + "\"}]}",
                [p + "nest"]   = "{\"inner\":\"{\\\"" + p + "docpin\\\":\\\"" + value + "\\\"}\"}",
                [p + "env"]    = "<r><b>{\"" + p + "docpin\":\"" + value + "\"}</b></r>",
                [p + "noted"]  = "{\"a\":1 /* \"" + p + "docpin\":\"" + value + "\" */}",
                [p + "marked"] = $"<r><!-- <{p}docpin>{value}</{p}docpin> --><a>1</a></r>",
                [p + "flag"]   = true,
                [p + "far"]   = string.Concat(Enumerable.Repeat("{\"a\":", 26)) + "{\"" + p + "deep\":\"" + value + "\"}" + new string('}', 26),
            },
        };
        await McpTesting.IngestAsync(admin, One(ruled, 0), One(free, 1), One(ruled, 2), One(free, 3));

        await using var client = await ReaderAsync(admin, [ruled, free], mode);
        string table = await Table(client, Own($"select {key}, {beside}, count(*), list(@service) from events group by {key}"));
        Assert.True(table.Contains("2 groups"), table);
        string[] rows = Rows(table);
        Assert.True(2 == rows.Length, table);
        Assert.All(rows, row => Assert.NotEqual(row.Contains(ruled), row.Contains(free)));
        Assert.True(shown == rows.Count(row => row.Contains(value)), table);
        Assert.Contains("2 groups", await Table(client, Own($"select count(*) from events group by {key}")));
        if (key.Contains('(')) return;   // of fields alone, logs_aggregate too
        Assert.Contains("2 groups", await Table(client, Own($"select {key}, count(*) group by {key}")));
    }

    /// <summary>A document in which more is to be searched than is for one answer: from there on it is hidden whole, whatever the rules are.</summary>
    [Fact]
    public void AKeyThatIsNotReadToItsEnd_IsOneOfItsOwnService()
    {
        var policy = new MaskingPolicy(McpMaskingMode.Standard,
            [.. Enumerable.Range(0, 200).Select(static i => new McpMaskRule { Id = "r" + i, Field = "*.docpin" + i, Action = MaskAction.Hash, Services = ["one"] })],
            MaskDetectors.None, new byte[32], new TokenVault());
        var    doc  = KeyForms.For(new RowKinds(policy, policy, null, ["one", "two"]))!.Of("doc");
        string down = string.Concat(Enumerable.Range(0, 11).Select(static i => $"{{\"{new string('n', 150)}{i}\":"));
        string many = string.Concat(Enumerable.Range(0, 400).Select(i => $"\"m{i}\":1,"));
        string text = $$"""{"rest":{{down}}{{{many}}"docpin7":"7788"}{{new string('}', 11)}}}""";
        var    one  = new MaskStats();
        string shown = policy.MaskGroupKey("doc", text, one, ["one"])!;
        Assert.Equal(shown, policy.MaskGroupKey("doc", text, new MaskStats(), ["two"]));   // shown alike
        Assert.Contains(MaskStats.TooDeep, one.ByDetector.Keys);
        Assert.DoesNotContain("h:", shown);       // no token of what may be shown elsewhere
        Assert.DoesNotContain("7788", shown);
        Assert.NotNull(doc.In(false, "one", text));
        Assert.NotNull(doc.In(false, "two", text));
        Assert.NotEqual(doc.In(false, "one", text), doc.In(false, "two", text));
    }

    /// <summary>A path that can be read more ways than are tried is hidden in every service, and may be shown in an object it is in.</summary>
    [Fact]
    public void AKeyOfTooManyPositions_IsOneOfItsOwnService()
    {
        var policy = new MaskingPolicy(McpMaskingMode.Standard,
            [new McpMaskRule { Id = "r", Field = "Items", Action = MaskAction.Hash, Services = ["one"] }], MaskDetectors.None, new byte[32], new TokenVault());
        var key = KeyForms.For(new RowKinds(policy, policy, null, ["one", "two"]))!.Of("Items.0.0.0.0.0.0.0");
        Assert.Equal("(hidden)", policy.MaskGroupKey("Items.0.0.0.0.0.0.0", "x", new MaskStats(), ["two"]));
        Assert.NotNull(key.In(false, "one", "x"));
        Assert.NotNull(key.In(false, "two", "x"));
        Assert.NotEqual(key.In(false, "one", "x"), key.In(false, "two", "x"));
    }

    /// <summary>A key may be stored as the very text a hidden one is shown as.</summary>
    [Fact]
    public void AHiddenKey_IsNotTheSameAsOneStoredLikeIt()
    {
        var policy = new MaskingPolicy(McpMaskingMode.Standard,
            [
                new McpMaskRule { Id = "r", Field = "Tag",  Action = MaskAction.Remove,    Services = ["one"] },
                new McpMaskRule { Id = "l", Field = "Last", Action = MaskAction.KeepLast4, Services = ["one"] },
            ], MaskDetectors.None, new byte[32], new TokenVault());
        var forms = KeyForms.For(new RowKinds(policy, policy, null, ["one", "two"]))!;
        foreach (var (path, text) in new[] { ("Tag", "(hidden)"), ("Last", policy.MaskGroupKey("Last", "0000001234", new MaskStats(), ["one"])!) })
        {
            Assert.Equal(text, policy.MaskGroupKey(path, text, new MaskStats(), ["one"]));
            Assert.NotNull(forms.Of(path).In(false, "one", text));
            Assert.Null(forms.Of(path).In(false, "two", text));
        }
    }

    /// <summary>A key that is hidden is one group in the services that have the same rules about it, and in those alone.</summary>
    [Fact]
    public void AHiddenKey_IsOneOfTheServicesWithTheSameRulesAboutIt()
    {
        static McpMaskRule Of(string field, MaskAction action, params string[] services) => new() { Id = Guid.NewGuid().ToString(), Field = field, Action = action, Services = services };
        string? In(string path, string service, string text, params McpMaskRule[] rules) =>
            KeyForms.For(Kinds(new MaskingPolicy(McpMaskingMode.Standard, rules, MaskDetectors.Default, new byte[32], new TokenVault())))!.Of(path).In(false, service, text);
        static RowKinds Kinds(MaskingPolicy policy) => new(policy, policy, null, ["one", "two", "three"]);
        void Apart(bool apart, string path, string text, params McpMaskRule[] rules)
        {
            string? one = In(path, "one", text, rules), two = In(path, "two", text, rules);
            Assert.True(apart == (one != two), $"{path} {text} {one} {two}");
        }

        var hash = Of("*", MaskAction.Hash);
        foreach (string text in new[] { "x", "{\"a\":1}" })
        {
            // About it, and about what it stands in.
            foreach (string field in new[] { "Buyer.Tag", "buyer.tag", "Tag", "Buyer", "Buyer.*", "*.Tag", "B*" })
                Apart(true, "Buyer.Tag", text, hash, Of(field, MaskAction.Hash, "one"));
            Apart(true,  "Rows.0.Tag", text, hash, Of("Rows.Tag",   MaskAction.Keep, "one"));
            Apart(true,  "Rows.0.Tag", text, hash, Of("Rows.0.Tag", MaskAction.Keep, "one"));
            Apart(false, "Buyer.Tag",  text, hash, Of("Seller.Tag", MaskAction.Hash, "one"), Of("Buyer.Name", MaskAction.Hash, "one"), Of("Buyer.Ta", MaskAction.Hash, "one"));
            // Rules that say the same are the same, whoever they are written for.
            Apart(false, "Buyer.Tag", text, hash, Of("Buyer.Tag", MaskAction.Remove, "one"), Of("Buyer.Tag", MaskAction.Remove, "two"));
            Apart(false, "Buyer.Tag", text, hash, Of("Buyer.Tag", MaskAction.Remove, "one", "two"));
            Apart(true,  "Buyer.Tag", text, hash, Of("Buyer.Tag", MaskAction.Remove, "one"), Of("Buyer.Tag", MaskAction.Hash, "two"));
        }
        // About what stands in it: where it may hold something, and that may be shown.
        var inside = Of("a", MaskAction.Hash);
        string[] documents = ["{\"a\":1}", "[{\"a\":1}]", " <r><a>1</a></r>", "\"{\\\"a\\\":1}\""];
        foreach (string field in new[] { "Buyer.Tag.Pin", "Pin", "*.Pin", "Buyer.*.Pin", "buyer.*.pin", "Buyer.Tag.*", "buyer.tag.pin" })
        {
            foreach (string document in documents)
            {
                Apart(true,  "Buyer.Tag",   document, inside, Of(field, MaskAction.Keep, "one"));
                Apart(true,  "Buyer.0.Tag", document, inside, Of(field, MaskAction.Keep, "one"));
                Apart(false, "Buyer.Tag",   document, inside, Of("Buyer.Tag", MaskAction.Hash), Of(field, MaskAction.Hash, "one"), Of("Buyer.Tag", MaskAction.Remove, "three"));
                Apart(true,  "Buyer.Tag",   document, inside, Of("Buyer.Tag", MaskAction.Hash, "one", "two"), Of(field, MaskAction.Hash, "one"));
            }
            Apart(false, "Buyer.Tag", "x", hash, Of(field, MaskAction.Keep, "one"));
        }
        Apart(true, "Buyer.Tag.0", documents[0], inside, Of("Buyer.Tag", MaskAction.Hash, "three"), Of("Buyer.Tag.0", MaskAction.Hash), Of("Buyer.Tag.Pin", MaskAction.Keep, "one"));
        foreach (string field in new[] { "Buyer.Tags.Pin", "Buyer.Ta", "Buyer.Name.*", "Seller.*", "Other.Pin" })
            foreach (string document in documents) Apart(false, "Buyer.Tag", document, inside, Of(field, MaskAction.Keep, "one"));
        // The name of a field may be any text, and is not read as another rule.
        foreach (string text in new[] { "x", "[b] signed in" })
            foreach (string name in new[] { "Tag\nHash a", "Tag\nHash 1 a", "Tag itself" })
            {
                var policy = new MaskingPolicy(McpMaskingMode.Standard,
                    [Of("Tag", MaskAction.Hash, "one"), Of("a", MaskAction.Hash, "one"), Of(name, MaskAction.Hash, "two")], MaskDetectors.Default, new byte[32], new TokenVault());
                var tag = KeyForms.For(new RowKinds(policy, policy, null, ["one", "two"]))!.Of("Tag");
                Assert.NotNull(tag.In(false, "one", text));
                Assert.Null(tag.In(false, "two", text));   // shown as it is stored
            }
        // Said more than once, and in another order.
        Apart(false, "Buyer.Tag", "x", Of("Buyer.Tag", MaskAction.Hash), Of("Buyer.Tag", MaskAction.Hash, "one"));
        Apart(false, "Buyer.Tag", "x", Of("Buyer.Tag", MaskAction.Hash, "one"), Of("Buyer.T*", MaskAction.Hash), Of("Buyer.Tag", MaskAction.Hash, "two"));
        // One that is shown as it is stored is one key of them all.
        Apart(false, "Buyer.Tag", "x", Of("Buyer.Tag", MaskAction.Keep, "one"));
        Apart(false, "Buyer.Tag", "{\"a\":1}", Of("*.Pin", MaskAction.Hash, "one"));
        Apart(true,  "Buyer.Tag", "{\"Pin\":1}", Of("*.Pin", MaskAction.Hash, "one"));
    }

    /// <summary>A key in a document that is hidden whole is hidden with it, though a rule keeps the key: it is told apart by the rules it is shown by.</summary>
    [Fact]
    public async Task AKeyInAHiddenDocument_IsOneOfItsOwnService()
    {
        var policy = new MaskingPolicy(McpMaskingMode.Strict,
            [
                new McpMaskRule { Id = "p", Field = "doc.pin", Action = MaskAction.Keep, Services = ["one"] },
                new McpMaskRule { Id = "d", Field = "doc",     Action = MaskAction.Keep, Services = ["three"] },
            ], MaskDetectors.Default, new byte[32], new TokenVault());
        string[] services = ["one", "two", "three"];
        var key = KeyForms.For(new RowKinds(policy, policy, null, services))!.Of("doc.pin", "doc");
        Assert.NotNull(key.In(false, "one", Name));
        Assert.Null(key.In(false, "three", Name));

        LogEvent[] events = [.. new[] { "one", "three" }.Select(static (service, i) => new LogEvent
        {
            Id = new EventId(0u, (uint)(9 - i)), Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(9 - i), Level = LogLevel.Information, MessageTemplate = "m", ServiceName = service,
            Properties = new Dictionary<string, object?> { ["doc"] = "{\"pin\":\"" + Name + "\"}" },
        })];
        var query = QueryGuard.Prepare("select fromJson(doc).pin, list(fromJson(doc).pin), list(@service) from events group by fromJson(doc).pin", policy, new TokenVault(),
                                       new McpProfile { Id = "p", Name = "p", KeyHash = "", Services = services }, 50, new MaskStats());
        var table = await new StatementExecutor(new Given(events)).ExecuteAsync(query.Statement!, null, null);
        Assert.Equal(2, table.Rows.Count);
        foreach (var row in table.Rows)
        {
            string?[] cells = [.. row.Select((cell, i) => query.Columns[i](cell, new MaskStats()))];
            Assert.Equal(cells[2] == "[\"three\"]", cells[0] == Name);
            Assert.Equal(cells[0] == Name, cells[1]!.Contains(Name));
        }
        // A value that does not say what event it is of is judged by no rules rather than by another's.
        Assert.Throws<InvalidOperationException>(() => query.Columns[0](Name, new MaskStats()));
    }

    private sealed class Given(IReadOnlyList<LogEvent> events) : IQueryExecutor
    {
        public async IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            foreach (var one in events) yield return one;
        }
    }

    /// <summary>What a value is judged by twice is searched for twice, and what is not read is shown as nothing, a flag too.</summary>
    [Fact]
    public void AValueOfATable_IsJudgedWithinItsBounds()
    {
        var policy = new MaskingPolicy(McpMaskingMode.Standard,
            [
                new McpMaskRule { Id = "k", Field = "doc.pin", Action = MaskAction.Keep, Services = ["one"] },
                new McpMaskRule { Id = "h", Field = "Items",   Action = MaskAction.Hash, Services = ["one"] },
            ], MaskDetectors.None, new byte[32], new TokenVault());
        long Searched(RowRules rules)
        {
            var search = new DocumentSearch();
            policy.MaskValue(policy.PlaceOf("doc", rules, search), "{\"pin\":\"x\",\"rest\":{\"a\":1}}", new MaskStats());
            return search.Done;
        }
        Assert.InRange(Searched(new RowRules(["one"], Keepers: ["one", "two"])), 2 * Searched(new RowRules(["one"])), long.MaxValue);
        Assert.Equal("(hidden)", policy.MaskValue(policy.PlaceOf("Items.0.0.0.0.0.0.0", new RowRules(["two"]), new DocumentSearch()), true, new MaskStats()));
    }

    /// <summary>What the rules do not tell apart is read as it was: by the headers alone where they are enough, and no value with its event.</summary>
    [Fact]
    public async Task GroupsAreToldApart_OnlyWhereTheRulesDifferBetweenTheServicesOfTheProfile()
    {
        var admin = await host.AdminAsync();
        string ruled = McpTesting.NewService(), free = McpTesting.NewService(), other = McpTesting.NewService();
        await Rule(admin, new { field = "buyer.tag", action = "hash", services = new[] { ruled } });
        var store = host.Services.GetRequiredService<McpStore>();

        bool Apart(string query, params string[] services)
        {
            var profile  = new McpProfile { Id = "p", Name = "p", KeyHash = "", Services = services };
            var plain    = FilterGuard.PrepareAggregation(query, store.Current.Standard, store.Vault, profile).Query;
            var prepared = QueryGuard.Prepare(query, store.Current.Standard, store.Vault, profile, maxRows: 50).Statement!;
            Assert.Equal(plain!.Apart is not null, prepared.Aggregation!.Apart is not null);
            return plain.Apart is not null;
        }

        Assert.True(Apart("select count(*) group by buyer.tag", ruled, free));
        Assert.True(Apart("select count(*) group by @l, buyer.tag", ruled, free));
        Assert.True(Apart("select count(*) group by buyer.tag"));                    // every service there is
        Assert.False(Apart("select count(*) group by @l", ruled, free));
        Assert.False(Apart("select count(*)", ruled, free));
        Assert.False(Apart("select count(*) group by buyer.tag", ruled));
        Assert.False(Apart("select count(*) group by buyer.tag", free, other));
        Assert.False(Apart("select count(*) group by buyer.tag", ruled, ruled.ToUpperInvariant()));

        foreach (var (services, apart) in new[] { (new[] { ruled, free }, true), ([free, other], false), ([ruled], false) })
        {
            var profile = new McpProfile { Id = "p", Name = "p", KeyHash = "", Services = services };
            var groups  = QueryGuard.Prepare("select buyer.tag, min(n), list(n), first(@l) from events group by buyer.tag", store.Current.Standard, store.Vault, profile, 50).Statement!.Groups!;
            var rows    = QueryGuard.Prepare("select buyer.tag, n from events", store.Current.Standard, store.Vault, profile, 50).Statement!.Rows!;
            Assert.Equal(apart, groups.Apart is not null);
            Assert.All([.. groups.Keys, .. groups.Values.Take(2).Select(static v => v.Field!), .. rows.Columns], column => Assert.Equal(apart, column.WithRow));
        }
    }

    /// <summary>What is kept of the keys met has a bound, and a key past it is shown as one within it.</summary>
    [Fact]
    public void AKeyIsShownTheSame_HoweverManyWereMetBeforeIt()
    {
        var policy = new MaskingPolicy(McpMaskingMode.Standard,
            [new McpMaskRule { Id = "r", Field = "Tag", Action = MaskAction.Hash, Services = ["one"] }], MaskDetectors.None, new byte[32], new TokenVault());
        var forms = KeyForms.For(new RowKinds(policy, policy, null, ["one", "two"]))!;
        KeyForms.Key tag = forms.Of("Tag"), other = forms.Of("Other");
        string long1 = new('a', 900_000), long2 = new('b', 900_000), long3 = new('c', 900_000);
        foreach (string text in new[] { "x", long1, long2, long3, "y" })
        {
            string hidden = policy.MaskGroupKey("Tag", text, new MaskStats(), ["one"])!;
            for (int again = 0; again < 2; again++)
            {
                Assert.NotEqual(text, hidden);
                Assert.NotNull(tag.In(false, "one", text));
                Assert.Equal(tag.In(false, "one", text), tag.In(false, "ONE", text));
                Assert.Null(tag.In(false, "two", text.Length > 10 ? "z" + text[..5] : text));
                Assert.Null(tag.In(false, null, "z"));
                int held = forms.Held;
                Assert.Null(other.In(false, "one", text));
                Assert.Equal(held, forms.Held);   // no rule tells it apart, and nothing is made of it
                Assert.InRange(held, 1, KeyForms.MostText);
            }
        }
        Assert.True(forms.Held > 1_800_000);
        int full = forms.Held;
        for (int i = 0; i < 50; i++) tag.In(false, "one", i + long1);
        Assert.Equal(full, forms.Held);
        Assert.Null(KeyForms.For(new RowKinds(policy, policy, null, ["two", "three"])));
        Assert.NotNull(KeyForms.For(new RowKinds(policy, policy, null, [])));
    }

    /// <summary>The search through the documents of an answer has a bound. How a key is shown does not hang on how many were met before it.</summary>
    [Fact]
    public void ADocumentIsShownTheSame_HoweverMuchWasSearchedBeforeIt()
    {
        var policy = new MaskingPolicy(McpMaskingMode.Standard,
            [.. Enumerable.Range(0, 20).Select(static i => new McpMaskRule { Id = "r" + i, Field = "*.docpin" + i, Action = MaskAction.Hash, Services = ["one"] })],
            MaskDetectors.None, new byte[32], new TokenVault());
        var    doc   = KeyForms.For(new RowKinds(policy, policy, null, ["one", "two"]))!.Of("doc");
        string down  = string.Concat(Enumerable.Range(0, 12).Select(static i => $"{{\"{new string('n', 150)}{i}\":")), up = new('}', 12);   // a long way down is the most to search
        var    each  = new MaskStats();
        policy.Unremembering().MaskGroupKey("doc", $$"""{"rest":{{down}}5{{up}}}""", each, ["one"]);
        int all = (int)(3 * 200_000_000L / (2 * each.Search.Done));   // three times what is searched for one answer
        Assert.InRange(all, 20, 5_000);
        for (int i = 0; i < all; i++)
        {
            string text = $$"""{"n":{{i}},"docpin7":"7788","rest":{{down}}5{{up}}}""";
            string? one = doc.In(false, "one", text), two = doc.In(false, "two", text);
            Assert.NotNull(one);
            Assert.Null(two);
            Assert.Equal(KeyForms.For(new RowKinds(policy, policy, null, ["one", "two"]))!.Of("doc").In(false, "one", text), one);
        }
    }
}
