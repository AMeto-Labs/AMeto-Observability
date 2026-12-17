using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Core.Serialization;
using Ameto.Ingestion;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;

namespace Ameto.Integration.Tests;

/// <summary>
/// An event the ingest answers 200 for can be read, whatever its properties hold, and so can its neighbours: a NaN, which
/// JSON has no number for and which used to end the list it was on with a <c>query-error</c>, and a value nested past
/// <see cref="LogEventSerializer.MaxValueNesting"/>. Read here from the hot tier and, after a flush, from a segment; and,
/// by a server that starts on a log with such events in it, through the replay, the flush and the merge.
/// </summary>
public sealed class AnyStoredValueTests
{
    private const string Service = "any-stored-value";
    private const int    Far     = 10 * LogEventSerializer.MaxValueNesting;

    private static string Nested(string open, string inside, string close) =>
        string.Concat(Enumerable.Repeat(open, LogEventSerializer.MaxValueNesting)) + inside + string.Concat(Enumerable.Repeat(close, LogEventSerializer.MaxValueNesting));

    /// <summary>Each event by its template, and the properties it is listed with.</summary>
    private static readonly (string Template, Pack Value, string Props)[] Events =
    [
        ("nan",         static (ref MessagePackWriter w) => w.Write(double.NaN), """{"p":"NaN","q":"kept"}"""),
        ("infinity",    static (ref MessagePackWriter w) => { w.WriteMapHeader(1); w.Write("k"); w.Write(double.NegativeInfinity); }, """{"p":{"k":"-Infinity"},"q":"kept"}"""),
        ("deep arrays", static (ref MessagePackWriter w) => { for (int i = 0; i < Far; i++) w.WriteArrayHeader(1); w.Write(1); }, $$"""{"p":{{Nested("[", "\"\\u003Cnull\\u003E\"", "]")}},"q":"kept"}"""),
        ("deep maps",   static (ref MessagePackWriter w) => { for (int i = 0; i < Far; i++) { w.WriteMapHeader(1); w.Write("m"); } w.Write(1); }, $$"""{"p":{{Nested("{\"m\":", "null", "}")}},"q":"kept"}"""),
        ("ordinary",    static (ref MessagePackWriter w) => w.Write(1), """{"p":1,"q":"kept"}"""),
    ];

    /// <summary>What each filter selects. Every one of them reads <c>p</c>, or its text, off every event.</summary>
    private static readonly (string Filter, string[] Templates)[] Filters =
    [
        ("q = 'kept'",                      ["nan", "infinity", "deep arrays", "deep maps", "ordinary"]),
        ("p = 1",                           ["ordinary"]),
        // "Filter by this value" and "Exclude this value" of the screen, which has the value as the event's JSON shows it.
        ("p = 'NaN'",                       ["nan"]),
        ("p <> 'NaN'",                      ["infinity", "deep arrays", "deep maps", "ordinary"]),
        ("p.k = '-Infinity'",               ["infinity"]),
        ("p.k <> '-Infinity'",              ["nan", "deep arrays", "deep maps", "ordinary"]),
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
        using var host   = new AmetoWebAppFactory();
        using var client = host.CreateClient();
        await SendAsync(client, DateTimeOffset.UtcNow);
        await ReadAsync(client, "hot tier", copies: 1);

        var engine = host.Services.GetRequiredService<StorageEngine>();
        await engine.FlushHotTierAsync();
        Assert.Equal(0, engine.LiveHotTier.Count);
        await ReadAsync(client, "flushed segment", copies: 1);
    }

    /// <summary>
    /// The events are in the log of a server that was killed. The next one replays them, flushes them, and merges their
    /// segment with that of the same events sent again.
    /// </summary>
    [Fact]
    public async Task Every_event_of_a_log_is_read_after_the_replay_the_flush_and_the_merge()
    {
        using var host   = new HostOnAKilledServersLog();
        using var client = host.CreateClient();
        var engine = host.Services.GetRequiredService<StorageEngine>();
        await engine.CatalogLoaded;
        await ReadAsync(client, "replayed", copies: 1);

        await engine.FlushHotTierAsync();
        await ReadAsync(client, "replayed and flushed", copies: 1);

        await SendAsync(client, LongAgo);
        await engine.FlushHotTierAsync();
        Assert.Equal(2, engine.ListSegments().Count);
        Assert.Equal(MergeOutcome.Merged, await engine.MergeSmallSegmentsOnceAsync(CancellationToken.None));
        Assert.Single(engine.ListSegments());
        await ReadAsync(client, "merged", copies: 2);
    }

    /// <summary>A month back, at noon: days of a merge's bucket that is closed, and not at its edge.</summary>
    private static readonly DateTimeOffset LongAgo = new(DateTime.UtcNow.Date.AddDays(-30).AddHours(12), TimeSpan.Zero);

    /// <summary>A server whose data directory, before it starts, holds the log of one that ended with its events in nothing else.</summary>
    private sealed class HostOnAKilledServersLog : AmetoWebAppFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            string data = builder.GetSetting("Ameto:DataDirectory")!, first = data + "-first";
            try
            {
                WriteAsync(first, Path.Combine(data, "wal")).GetAwaiter().GetResult();
            }
            finally
            {
                TestDataDirectory.Delete(first);
            }
        }

        private static async Task WriteAsync(string dir, string logTo)
        {
            Directory.CreateDirectory(dir);
            var opts = new ServerOptions { DataDirectory = dir };
            await using var engine = new StorageEngine(Options.Create(opts), new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
                                                       NullLogger<StorageEngine>.Instance);
            var endpoint = new IngestionEndpoint(engine, engine.TemplatePool, opts, NullLogger<IngestionEndpoint>.Instance);
            using (var batch = endpoint.BeginBatch())
            {
                Assert.Equal(Events.Length, LogEventSerializer.StreamBatch(Body(LongAgo), batch, out int dropped));
                Assert.Equal(0, dropped);
                Assert.Equal(Events.Length, (await batch.CommitAsync()).Ingested);
            }

            Directory.CreateDirectory(logTo);                                       // as it is now, before the shutdown flushes it
            foreach (string file in Directory.GetFiles(Path.Combine(dir, "wal")))
            {
                using var from = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var to   = File.Create(Path.Combine(logTo, Path.GetFileName(file)));
                from.CopyTo(to);
            }
        }
    }

    private static async Task SendAsync(HttpClient client, DateTimeOffset at)
    {
        using var content = new ByteArrayContent(Body(at));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-msgpack");
        using var response = await client.PostAsync("/api/events", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Events.Length, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ingested").GetInt32());
    }

    private static async Task ReadAsync(HttpClient client, string where, int copies)
    {
        foreach (var (filter, templates) in Filters)
        {
            var rows = await ListAsync(client, $"@service = '{Service}' and {filter}");
            Assert.True(templates.SelectMany(t => Enumerable.Repeat(t, copies)).Order().SequenceEqual(rows.Select(r => r.Template).Order()),
                        $"{where}: `{filter}` should select [{string.Join(", ", templates)}], each {copies} times, selected [{string.Join(", ", rows.Select(r => r.Template))}]");
        }

        foreach (var list in new[] { await ListAsync(client, $"@service = '{Service}'"), await ListAsync(client, filter: null) })
        {
            Assert.Equal(copies * Events.Length, list.Count);
            foreach (var (template, props) in list) Assert.Equal(Events.Single(e => e.Template == template).Props, props);
        }

        string group = $"/api/events/aggregate?from={Uri.EscapeDataString(LongAgo.AddDays(-1).ToString("O"))}&filter=" + Uri.EscapeDataString($"select count(*) where @service = '{Service}' group by p");
        using var table = await client.GetAsync(group);
        Assert.True(table.StatusCode == HttpStatusCode.OK, $"{where}: grouping by the property answered {table.StatusCode}");
        Assert.Contains("\"NaN\"", await table.Content.ReadAsStringAsync());

        using var names = await client.GetAsync("/api/events/props");
        Assert.True(names.StatusCode == HttpStatusCode.OK, $"{where}: the property names answered {names.StatusCode}");
    }

    /// <summary>The rows of a list, read to the <c>done</c> that ends it: an error ends it too, on the same 200.</summary>
    private static async Task<List<(string Template, string Props)>> ListAsync(HttpClient client, string? filter)
    {
        string body = await client.GetStringAsync(TestHelpers.EventsUrl(filter: filter, from: LongAgo.AddDays(-1).ToString("O")));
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

    private static byte[] Body(DateTimeOffset at)
    {
        var buffer = new ArrayBufferWriter<byte>(1 << 18);
        var w      = new MessagePackWriter(buffer);
        w.WriteArrayHeader(Events.Length);
        for (int i = 0; i < Events.Length; i++)
        {
            w.WriteMapHeader(5);
            w.Write("@t");       w.Write(at.AddMilliseconds(i).ToString("O"));
            w.Write("@mt");      w.Write(Events[i].Template);
            w.Write("@service"); w.Write(Service);
            w.Write("p");        Events[i].Value(ref w);
            w.Write("q");        w.Write("kept");
        }
        w.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private delegate void Pack(ref MessagePackWriter writer);
}
