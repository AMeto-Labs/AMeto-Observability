using System.Text;
using System.Text.RegularExpressions;
using Ameto.Core;
using Ameto.Mcp;
using Ameto.Mcp.Masking;
using Ameto.Mcp.Tools;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Ameto.Tracing;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Integration.Tests;

/// <summary>
/// What a table of events and spans shows of a row is what a table of its own source shows of it, and that is what the
/// search tools show; and the rows of a group each show the group's key. Asked over rules made up at random:
/// <c>AMETO_TABLE_ROUNDS</c> and <c>AMETO_TABLE_SEED</c> ask for more of them, and for others.
/// </summary>
public sealed class McpSpanTableTests(AmetoWebAppFactory host) : IClassFixture<AmetoWebAppFactory>
{
    private const string A = "table-a", B = "table-b", C = "table-c";
    private static readonly byte[] Secret = Encoding.UTF8.GetBytes("a secret for tests, thirty-two b.");
    private static readonly TraceId Trace = new(7, 77);
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddMinutes(-20).ToUnixTimeMilliseconds());

    /// <param name="Own">An event with a property called as a field of a span: it is in no table of both.</param>
    private sealed record Row(string Id, bool OfSpan, string Service, Dictionary<string, object?> Values, string Name, byte[] Attributes, bool Own);

    private static readonly SemaphoreSlim Once = new(1, 1);
    private static List<Row>? _rows;

    private static readonly string[] Names =
        ["GET /x", "pay ivan", "{\"pin\":\"1234\",\"a\":1}", "call 4111 1111 1111 1111", "<r><pin>77</pin><a>1</a></r>", "{controller=Home}/{pin=Index}", "mail x@example.com", "GET /x"];

    private static Dictionary<string, object?> Values(int i, bool ofSpan)
    {
        object?[] plain = ["ivan.petrov", "anna", "4111 1111 1111 1111", "x@example.com", 42, 42.5, true, "ivan.petrov"];
        object? one = plain[i % 8], two = plain[(i + 3) % 8];
        string text = one switch { string s => s, bool => "true", _ => Convert.ToString(one, System.Globalization.CultureInfo.InvariantCulture)! };
        string Json(object? v) => System.Text.Json.JsonSerializer.Serialize(v);
        var all = new Dictionary<string, object?>
        {
            ["plain"]   = one,
            ["@foo"]    = two,
            ["num"]     = i % 2 == 0 ? 7 : 4111111111111111L,
            ["list"]    = new List<object?> { one, "open", two },
            ["doc"]     = $$$"""{"pin":{{{Json(one)}}},"o":{"pin":{{{Json(two)}}},"open":"o{{{i % 3}}}"},"open":"s{{{i % 2}}}"}""",
            ["xml"]     = $"<r><pin>{text}</pin><open>x{i % 2}</open></r>",
            ["log.pin"] = "p" + i % 2,
            ["@doc"]    = i % 3 == 0 ? "words" : $$"""{"pin":"q{{i % 2}}","open":1}""",
            ["deep"]    = i % 2 == 0 ? string.Concat(Enumerable.Repeat("{\"a\":", 30)) + "\"ivan.petrov\"" + new string('}', 30) : "<!DOCTYPE r [<!ENTITY who \"ivan.petrov\">]><r>1</r>",
            ["@name.x"] = i % 2 == 0 ? "[ivan.petrov] signed in" : two,
            ["@up.@up"] = i % 2 == 0 ? "[ivan.petrov] signed in" : one,
        };
        if (i % 2 == 0) all["a.b"] = one;                                                     // a dotted key
        else            all["a"]   = new Dictionary<string, object?> { ["b"] = "nested " + i % 3, ["pin"] = "np" };   // and an object
        if (i % 3 == 1) all["cut"] = $$"""{"open":1,"pin":"c{{i % 2}}","o":{"x""";
        if (ofSpan && i % 4 == 1) all["@name"] = new List<object?> { "attr-of-name", "ivan.petrov" };
        return all;
    }

    private async Task<List<Row>> WrittenAsync()
    {
        await Once.WaitAsync();
        try
        {
            if (_rows is not null) return _rows;
            await McpTraceTesting.ReadyAsync(host);
            var engine = host.Services.GetRequiredService<StorageEngine>();
            var traces = McpTraceTesting.Engine(host);
            var rows   = new List<Row>();
            ulong id   = 0;
            foreach (string service in new[] { A, B, C })
                for (int i = 0; i < 8; i++)
                    foreach (bool ofSpan in new[] { false, true })
                    {
                        id++;
                        var    at         = Start.AddMilliseconds(id * 37);
                        var    values     = Values(i, ofSpan);
                        bool   own        = !ofSpan && i == 6;
                        if (own) { values["@name"] = "ivan.petrov"; values["@duration"] = 5; }
                        byte[] attributes = McpTraceTesting.Attributes([.. values.Select(static v => (v.Key, v.Value))]);
                        if (ofSpan)
                            Assert.True(traces.WriteSpan(new SpanIngestItem
                            {
                                TraceId = Trace, SpanId = new SpanId(id), StartTimeUnixNano = at.ToUnixTimeMilliseconds() * 1_000_000, DurationNanos = (long)id * 1_000_000,
                                Name = Names[i], ServiceName = service, Kind = SpanKind.Server, Status = SpanStatusCode.Ok, AttributesBytes = attributes,
                            }));
                        else
                            Assert.True(engine.TryWrite(new LogEventHeader
                            {
                                TimestampUtcTicks = at.UtcTicks, Level = LogLevel.Information, TraceIdHi = Trace.High, TraceIdLo = Trace.Low, SpanId = id,
                                MessageTemplatePoolIndex = engine.TemplatePool.Intern("template"), ServiceNamePoolIndex = engine.TemplatePool.Intern(service),
                            }, attributes));
                        rows.Add(new Row(new SpanId(id).ToString(), ofSpan, service, values, Names[i], attributes, own));
                    }
            return _rows = rows;
        }
        finally { Once.Release(); }
    }

    // ── The rules ─────────────────────────────────────────────────────────────

    private static readonly string[] Patterns =
    [
        "plain", "b", "a.b", "a", "doc", "doc.pin", "doc.o.pin", "doc.o", "pin", "*.pin", "o.pin", "*pin*", "@foo", "@@foo", "@name", "@name", "@@name", "xml", "xml.r.pin", "r.pin",
        "num", "list", "log.pin", "log.*", "@doc", "@@doc", "@doc.pin", "@@doc.pin", "cut", "cut.pin", "open", "@name.pin", "controller",
        "@name.x", "@@name.x", "@name*", "@up", "@@up", "@up*", "@up.@up", "@*", "*",
    ];

    private static List<McpMaskRule> Rules(Random random)
    {
        var rules = new List<McpMaskRule>();
        for (int i = random.Next(1, 5); i > 0; i--)
        {
            string field = Patterns[random.Next(random.Next(4) == 0 ? Patterns.Length : Patterns.Length - 1)];
            rules.Add(new McpMaskRule
            {
                Id       = "rule-" + i,
                Field    = field,
                Action   = (MaskAction)random.Next(4),
                Signals  = random.Next(4) switch { 0 => McpSignals.Logs, 1 => McpSignals.Traces, _ => McpSignals.Logs | McpSignals.Traces },
                Services = random.Next(5) switch { 0 => [A], 1 => [B.ToUpperInvariant()], 2 => [A, B], _ => [] },
            });
        }
        return rules;
    }

    private static string Spell(IEnumerable<McpMaskRule> rules) =>
        string.Join("; ", rules.Select(static r => $"{r.Action} '{r.Field}' for {r.Signals} of [{string.Join(",", r.Services)}]"));

    private static readonly string[] Fields =
    [
        "plain", "a.b", "a", "a.pin", "@foo", "num", "list", "list[0]", "list[2]", "doc", "xml", "log.pin", "@doc", "@name.x", "@up.@up", "deep", "cut",
        "fromJson(doc).pin", "fromJson(doc).o.pin", "fromJson(doc).o", "fromJson(doc).open", "fromJson(@doc).pin", "fromXml(xml, '/r/pin/text()')", "fromXml(xml, '/r/pin')", "fromXml(xml, '/r')",
        "@name", "@name[0]", "@duration", "@status",
    ];

    // ── The question ──────────────────────────────────────────────────────────

    private sealed record Answer(List<string> Header, List<string?[]> Rows, string? Refused);

    private async Task<Answer> Ask(string query, MaskingPolicy logs, MaskingPolicy? traces, TokenVault vault, McpProfile profile)
    {
        var prepared = QueryGuard.Prepare(query, logs, vault, profile, 200, new MaskStats(), traces);
        if (prepared.Statement is not { } statement) return new Answer([], [], prepared.Error);
        var executor = new StatementExecutor(host.Services.GetRequiredService<IQueryExecutor>(), host.Services.GetRequiredService<StorageEngine>(), host.Services.GetRequiredService<ISpanSource>());
        var table    = await executor.ExecuteAsync(statement, Start.AddMinutes(-1), Start.AddMinutes(5), CancellationToken.None);
        Assert.Null(table.PartialReason);
        var stats = new MaskStats();
        return new Answer([.. table.Columns.Select(static c => c.Name)], [.. table.Rows.Select(row => row.Select((cell, i) => prepared.Columns[i](cell, stats)).ToArray())], null);
    }

    /// <summary>What was found, by kind: how often, and the shortest of it.</summary>
    private sealed class Findings
    {
        public readonly Dictionary<string, (int Count, string Example)> Of = [];
        public void Add(string kind, string example) => Of[kind] = Of.TryGetValue(kind, out var had) ? (had.Count + 1, had.Example.Length <= example.Length ? had.Example : example) : (1, example);
    }

    private static bool IsHidden(string? cell) => cell is not null && (cell.Contains("h:") || cell.Contains("(hidden)") || cell.Contains("****") || cell.Contains("…"));

    [Theory]
    [InlineData(McpMaskingMode.Standard)]
    [InlineData(McpMaskingMode.Strict)]
    public async Task ATableOfBoth_ShowsOfARow_WhatItsOwnSourceDoes(McpMaskingMode mode)
    {
        var rows   = await WrittenAsync();
        int rounds = int.TryParse(Environment.GetEnvironmentVariable("AMETO_TABLE_ROUNDS"), out int n) ? n : 40;
        int seed   = int.TryParse(Environment.GetEnvironmentVariable("AMETO_TABLE_SEED"), out int s) ? s : 1;
        var random = new Random(seed * 2 + (int)mode);
        var found  = new Findings();
        int compared = 0, joined = 0;

        for (int round = 0; round < rounds; round++)
        {
            var rules  = Rules(random);
            var vault  = new TokenVault();
            var logs   = new MaskingPolicy(mode, rules, MaskDetectors.Default, Secret, vault);
            var traces = new MaskingPolicy(mode, rules, MaskDetectors.Default, Secret, vault, McpSignals.Traces);
            string[] services = random.Next(4) switch { 0 => [A], 1 => [A, B], 2 => [C, B], _ => [] };
            var profile = new McpProfile { Id = "p", Name = "p", KeyHash = "", Services = services, MaskingMode = mode, MaxEvents = 200 };
            string rulesAre = $"{mode}, profile [{string.Join(",", services)}], {Spell(rules)}";
            string where = $"where @tr = '{Trace}'";
            var seen = rows.Where(r => services.Length == 0 || services.Contains(r.Service)).ToList();

            foreach (string field in Fields)
            {
                bool own = field is "@name" or "@duration" or "@status", ofBothAlone = !own && field.Contains('@');   // of spans alone the language has no such field
                bool inDocument = field.StartsWith("from", StringComparison.Ordinal);
                var both   = await Ask($"select @sp, {field} from events, spans {where} limit 200", logs, traces, vault, profile);
                var spans  = ofBothAlone ? null : await Ask($"select @sp, {field} from spans {where} limit 200", logs, traces, vault, profile);
                var events = await Ask($"select @sp, {field} from events {where} limit 200", logs, traces, vault, profile);
                if (both.Refused is not null || spans?.Refused is not null || events.Refused is not null)
                {
                    found.Add("refused " + field, $"{rulesAre}\n{both.Refused} | {spans?.Refused} | {events.Refused}");
                    continue;
                }
                var ofBoth   = both.Rows.ToDictionary(static r => r[0]!, static r => r[1]);
                var ofEvents = events.Rows.ToDictionary(static r => r[0]!, static r => r[1]);
                var ofSpans  = spans?.Rows.ToDictionary(static r => r[0]!, static r => r[1]);
                if (ofBoth.Count != seen.Count(static r => !r.Own)) found.Add("rows of both " + field, $"{rulesAre}\n{ofBoth.Count}");

                var alone = new Dictionary<string, string?>();
                foreach (var row in seen)
                {
                    // Against the search tools: a property or an attribute as a whole, and the name of a span.
                    string? cell = row.OfSpan ? (ofSpans ?? ofBoth)[row.Id] : ofEvents[row.Id];
                    if (!inDocument && !field.Contains('[') && !(row.OfSpan && field is "@duration" or "@status"))
                    {
                        var (has, search) = SearchShows(row, field, logs, traces);
                        // An object that is hidden is hidden whole in a query, a name that is a document is looked into, and
                        // "@name.x" may be a place in it.
                        bool apart = cell == "(hidden)" && (search?[0] is '[' or '{' || Stored(row, field)[0] is '[' or '{') || field == "@name" && IsDocument(row.Name)
                                     || row.OfSpan && field == "@name.x" && IsHidden(cell);
                        if (has && !Same(search, cell) && !apart)
                            found.Add($"{(row.OfSpan ? "spans" : "events")} alone, against the search: {field}", $"{rulesAre}\nstored {Stored(row, field)}\nsearch {search}\nquery  {cell}");
                    }
                    if (row.Own) { if (ofBoth.ContainsKey(row.Id)) found.Add("an event with a span's field", rulesAre); continue; }
                    if (row.OfSpan && ofBothAlone) { alone[row.Id] = ofBoth[row.Id]; continue; }
                    alone[row.Id] = cell;

                    compared++;
                    string? inBoth = ofBoth[row.Id];
                    if (inBoth == cell) continue;
                    // A keep in a document counts when it holds for all the rows, and in a document hidden whole every rule does.
                    if (inDocument && IsHidden(inBoth)) continue;
                    found.Add($"{(IsHidden(cell) && !IsHidden(inBoth) ? "shown in " : "")}both against {(row.OfSpan ? "spans" : "events")}: {field}",
                              $"{rulesAre}\n{row.Service} stored {Stored(row, field)}\nalone {cell}\nboth  {inBoth}");
                }

                // A group is of rows that each show its key.
                if (field.StartsWith("fromXml", StringComparison.Ordinal) && !field.Contains("text()")) continue;
                foreach (string source in ofBothAlone ? new[] { "events, spans" } : ["events, spans", "spans", "events"])
                {
                    var groups = await Ask($"select {field}, count(*) as n, list(@sp) as ids, first({field}) as one from {source} {where} group by {field} limit 200", logs, traces, vault, profile);
                    if (groups.Refused is not null) { found.Add("refused group " + field, $"{rulesAre}\n{groups.Refused}"); continue; }
                    int counted = 0;
                    foreach (var group in groups.Rows)
                    {
                        counted += int.Parse(group[1]!);
                        string[] ids = [.. Regex.Matches(group[2] ?? "", "[0-9a-f]{16}").Select(static m => m.Value)];
                        if (ids.Length > 1) joined++;
                        if (ids.Length.ToString() != group[1]) found.Add("ids of a group", $"{rulesAre}\n{field}: {group[1]} {group[2]}");
                        foreach (string id in ids)
                        {
                            var row = rows.Single(r => r.Id == id);
                            string? cell = source == "events, spans" ? ofBoth[id] : row.OfSpan ? ofSpans![id] : ofEvents[id];
                            if (!SameKey(group[0], cell, row, field))
                                found.Add($"group of {source} by {field}",
                                          $"{rulesAre}\n{row.Service} {(row.OfSpan ? "span" : "event")} stored {Stored(row, field)}\ncell  {cell}\ngroup {group[0]}\n"
                                          + $"ids   {string.Join(",", ids.Select(i => rows.Single(r => r.Id == i)).Select(static r => r.Service + (r.OfSpan ? "/span" : "/event")))}");
                        }
                    }
                    // The same groups, counted by the plain road, and split by service: as many as there are kinds of cells in each.
                    var plainly = await Ask($"select {field}, count(*) as n from {source} {where} group by {field} limit 200", logs, traces, vault, profile);
                    string[] Of(Answer a) => [.. a.Rows.Select(static r => r[0] + " × " + r[1]).Order(StringComparer.Ordinal)];
                    if (plainly.Refused is not null || !Of(plainly).SequenceEqual(Of(groups)))
                        found.Add($"counted plainly: {source} by {field}", $"{rulesAre}\n{plainly.Refused}\n{string.Join("; ", Of(plainly))}\n{string.Join("; ", Of(groups))}");
                    var split = await Ask($"select @service, {field}, count(*) as n, list(@sp) as ids from {source} {where} group by @service, {field} limit 200", logs, traces, vault, profile);
                    foreach (var group in split.Rows)
                        foreach (string id in Regex.Matches(group[3] ?? "", "[0-9a-f]{16}").Select(static m => m.Value))
                        {
                            var row = rows.Single(r => r.Id == id);
                            string? cell = source == "events, spans" ? ofBoth[id] : row.OfSpan ? ofSpans![id] : ofEvents[id];
                            if (group[0] != row.Service || !SameKey(group[1], cell, row, field))
                                found.Add($"split group of {source} by {field}", $"{rulesAre}\n{row.Service} {(row.OfSpan ? "span" : "event")} stored {Stored(row, field)}\ncell  {cell}\ngroup {group[1]}");
                        }
                    // An order by the field is refused, or tells of rows that all show what they are put in order by.
                    var ordered = await Ask($"select @sp, {field} from {source} {where} order by {field} limit 200", logs, traces, vault, profile);
                    if (ordered.Refused is null && !(field == "@name") && !field.StartsWith("fromXml(xml, '/r')", StringComparison.Ordinal))
                        foreach (var row in ordered.Rows)
                            if (row[1] is { } cell && (Regex.IsMatch(cell, "^h:[0-9a-f]{12}$") || cell is "(hidden)" or "****") && !ByDetector(rows.Single(r => r.Id == row[0]), field))
                                found.Add($"order by a hidden {field} of {source}", $"{rulesAre}\n{cell}");
                    int expected = seen.Count(r => source == "events" ? !r.OfSpan : source == "spans" ? r.OfSpan : !r.Own);
                    if (counted != expected) found.Add($"count of groups of {source} by {field}", $"{rulesAre}\n{counted} of {expected}");
                }
            }
        }

        Assert.InRange(compared, rounds * 100, int.MaxValue);
        Assert.InRange(joined, rounds * 100, int.MaxValue);
        Assert.True(found.Of.Count == 0, string.Join("\n\n", found.Of.OrderByDescending(static f => f.Value.Count).Select(static f => $"── {f.Key}: {f.Value.Count}\n{f.Value.Example}")));
    }

    private static bool ByDetector(Row row, string field) => Stored(row, field) is var text && (text.Contains("4111") || text.Contains("x@example.com"));

    private static bool IsDocument(string name) => name[0] is '{' or '<';

    private static string Stored(Row row, string field)
    {
        if (field == "@name" && row.OfSpan) return row.Name;
        string property = Regex.Match(field, @"^from\w+\((@?\w+)") is { Success: true } inside ? inside.Groups[1].Value : field.Split('[')[0];
        return row.Values.TryGetValue(property, out object? value) ? value as string ?? System.Text.Json.JsonSerializer.Serialize(value) : "(none)";
    }

    private static (bool Has, string? Cell) SearchShows(Row row, string field, MaskingPolicy logs, MaskingPolicy traces)
    {
        if (row.OfSpan)
        {
            if (field == "@name") return (true, traces.MaskName(row.Name, row.Service, new MaskStats()));
            if (!row.Values.ContainsKey(field)) return (false, null);
            var entries = new List<SpanAttributeEntry>();
            Assert.True(SpanAttributeReading.TryReadEffective(row.Attributes, entries));
            var cell = traces.MaskAttributes(entries, row.Service, new MaskStats()).Where(a => a.Key == field).Select(static a => a.Value).ToList();
            return (true, cell.Count == 0 ? null : cell[0]);
        }
        if (!row.Values.ContainsKey(field)) return (false, null);
        var masked = logs.Mask(new LogEvent
        {
            Id = new EventId(1_000, 1, 1), Timestamp = Start, Level = LogLevel.Information, MessageTemplate = "template", ServiceName = row.Service,
            RawProperties = row.Attributes,
        }, new MaskStats());
        int at = masked.StoredNames.IndexOf(field);
        return (true, at < 0 ? null : masked.Properties[at].Value);
    }

    /// <summary>A removed value: a search leaves the property out, and a table says it is hidden.</summary>
    private static bool Same(string? search, string? cell) => search == cell || search is null && cell is "(hidden)" or null;

    private static bool SameKey(string? key, string? cell, Row row, string field) => key == cell || key is null && cell is null or "null"
        || cell is "true" or "false" && key!.StartsWith("h:", StringComparison.Ordinal)              // a flag is a text as a key, and hidden as one
        || key is null && (cell is "(hidden)" || cell![0] is '[' or '{');                             // an object or a list is no key
}
