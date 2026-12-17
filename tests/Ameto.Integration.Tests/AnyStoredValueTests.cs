using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Core.Serialization;
using Ameto.Storage;
using MessagePack;

namespace Ameto.Integration.Tests;

/// <summary>
/// An event the ingest answers 200 for can be read, whatever its properties hold, and so can its neighbours. Two kinds of
/// value broke that: a NaN, which ended the list it was on with a <c>query-error</c>, and a value nested thousands of
/// levels deep — 10 KB of msgpack arrays — which overflowed the stack and ended the process: at the first filter that
/// read the property, or at the flush that indexed it. Read here from the hot tier and, after a flush, from a segment.
/// </summary>
public sealed class AnyStoredValueTests(AmetoWebAppFactory factory) : IClassFixture<AmetoWebAppFactory>
{
    private const string Service = "any-stored-value";

    private readonly HttpClient _client = factory.CreateClient();

    private static string Nested(string open, string inside, string close) =>
        string.Concat(Enumerable.Repeat(open, LogEventSerializer.MaxValueNesting)) + inside + string.Concat(Enumerable.Repeat(close, LogEventSerializer.MaxValueNesting));

    /// <summary>Each event by its template, and the properties it is listed with.</summary>
    private static readonly (string Template, Pack Value, string Props)[] Events =
    [
        ("nan",         static (ref MessagePackWriter w) => w.Write(double.NaN), """{"p":"NaN","q":"kept"}"""),
        ("infinity",    static (ref MessagePackWriter w) => { w.WriteMapHeader(1); w.Write("k"); w.Write(double.NegativeInfinity); }, """{"p":{"k":"-Infinity"},"q":"kept"}"""),
        ("deep arrays", static (ref MessagePackWriter w) => { for (int i = 0; i < 60_000; i++) w.WriteArrayHeader(1); w.Write(1); }, $$"""{"p":{{Nested("[", "\"\\u003Cnull\\u003E\"", "]")}},"q":"kept"}"""),
        ("deep maps",   static (ref MessagePackWriter w) => { for (int i = 0; i < 20_000; i++) { w.WriteMapHeader(1); w.Write("m"); } w.Write(1); }, $$"""{"p":{{Nested("{\"m\":", "null", "}")}},"q":"kept"}"""),
        ("ordinary",    static (ref MessagePackWriter w) => w.Write(1), """{"p":1,"q":"kept"}"""),
    ];

    /// <summary>What each filter selects. Every one of them reads <c>p</c>, or its text, off every event.</summary>
    private static readonly (string Filter, string[] Templates)[] Filters =
    [
        ("q = 'kept'",                      ["nan", "infinity", "deep arrays", "deep maps", "ordinary"]),
        ("p = 1",                           ["ordinary"]),
        ("has(p.k)",                        ["infinity"]),
        ("has(p.m.m)",                      ["deep maps"]),
        ("'no such text'",                  []),
        ("toJson(p) = '\"NaN\"'",           ["nan"]),
        ("toJson(p) = '{\"k\":\"-Infinity\"}'", ["infinity"]),
        ("keys(p) = 'nothing'",             []),
        ("values(p) = 'nothing'",           []),
    ];

    [Fact]
    public async Task Every_accepted_event_is_read_whatever_its_values()
    {
        var buffer = new ArrayBufferWriter<byte>(1 << 18);
        Write(buffer);
        using var content = new ByteArrayContent(buffer.WrittenSpan.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-msgpack");
        using var response = await _client.PostAsync("/api/events", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Events.Length, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ingested").GetInt32());

        await ReadAsync("hot tier");

        var engine = factory.Services.GetRequiredService<StorageEngine>();
        await engine.FlushHotTierAsync();
        Assert.Equal(0, engine.LiveHotTier.Count);
        await ReadAsync("flushed segment");
    }

    private async Task ReadAsync(string where)
    {
        foreach (var (filter, templates) in Filters)
        {
            var rows = await ListAsync($"@service = '{Service}' and {filter}");
            Assert.True(templates.Order().SequenceEqual(rows.Select(r => r.Template).Order()),
                        $"{where}: `{filter}` should select [{string.Join(", ", templates)}], selected [{string.Join(", ", rows.Select(r => r.Template))}]");
        }

        foreach (var (template, props) in await ListAsync($"@service = '{Service}'"))
            Assert.Equal(Events.Single(e => e.Template == template).Props, props);

        string group = "/api/events/aggregate?filter=" + Uri.EscapeDataString($"select count(*) where @service = '{Service}' group by p");
        using var table = await _client.GetAsync(group);
        Assert.True(table.StatusCode == HttpStatusCode.OK, $"{where}: grouping by the property answered {table.StatusCode}");
        Assert.Contains("\"NaN\"", await table.Content.ReadAsStringAsync());

        using var names = await _client.GetAsync("/api/events/props");
        Assert.True(names.StatusCode == HttpStatusCode.OK, $"{where}: the property names answered {names.StatusCode}");
    }

    /// <summary>The rows of a list, read to the <c>done</c> that ends it: an error ends it too, on the same 200.</summary>
    private async Task<List<(string Template, string Props)>> ListAsync(string filter)
    {
        string body = await _client.GetStringAsync(TestHelpers.EventsUrl(filter: filter));
        Assert.True(body.Contains("event: done") && !body.Contains("event: query-error"), $"`{filter}` ended in: {body[^Math.Min(body.Length, 300)..]}");

        var rows = new List<(string, string)>();
        foreach (string line in body.Split('\n'))
        {
            if (!line.StartsWith("data: {\"@t\"", StringComparison.Ordinal)) continue;
            using var row = JsonDocument.Parse(line.AsMemory("data: ".Length), new JsonDocumentOptions { MaxDepth = 256 });
            rows.Add((row.RootElement.GetProperty("@mt").GetString()!, row.RootElement.GetProperty("props").GetRawText()));
        }
        return rows;
    }

    private static void Write(IBufferWriter<byte> buffer)
    {
        var now = DateTimeOffset.UtcNow;
        var w   = new MessagePackWriter(buffer);
        w.WriteArrayHeader(Events.Length);
        for (int i = 0; i < Events.Length; i++)
        {
            w.WriteMapHeader(5);
            w.Write("@t");       w.Write(now.AddMilliseconds(i).ToString("O"));
            w.Write("@mt");      w.Write(Events[i].Template);
            w.Write("@service"); w.Write(Service);
            w.Write("p");        Events[i].Value(ref w);
            w.Write("q");        w.Write("kept");
        }
        w.Flush();
    }

    private delegate void Pack(ref MessagePackWriter writer);
}
