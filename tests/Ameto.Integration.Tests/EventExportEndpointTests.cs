using System.Buffers;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Core;
using Ameto.Server;
using Ameto.Storage;
using LogLevel = Ameto.Core.LogLevel;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>GET /api/events/{id}</c> and <c>POST /api/events/export</c>: events found by id and time, in
/// each format, and the refusals. The test server refuses synchronous writes as Kestrel does, so an
/// export longer than a writer's buffer covers that as well.
/// </summary>
public sealed class EventExportEndpointTests : IClassFixture<AmetoWebAppFactory>
{
    private const int    Seeded   = 40;
    private const string Template = "=cmd \"quoted\", and a comma";

    private readonly AmetoWebAppFactory _factory;
    private readonly HttpClient _client;

    public EventExportEndpointTests(AmetoWebAppFactory factory)
    {
        _factory = factory;
        _client  = factory.CreateClient();
    }

    private sealed record Ref(string Id, string T);

    private static readonly SemaphoreSlim SeedGate = new(1, 1);
    private static List<Ref>? _refs;

    /// <summary>The seeded events, newest first, a second apart: written once for the class.</summary>
    private async Task<List<Ref>> RefsAsync()
    {
        await SeedGate.WaitAsync();
        try
        {
            if (_refs is not null) return _refs;
            var engine = _factory.Services.GetRequiredService<StorageEngine>();
            var buf    = new ArrayBufferWriter<byte>(128);
            for (int i = 0; i < Seeded; i++)
            {
                buf.ResetWrittenCount();
                var w = new MessagePackWriter(buf);
                w.WriteMapHeader(1);
                w.Write("Items");
                w.WriteArrayHeader(2);
                w.Write("a\"b");
                w.Write(i);
                w.Flush();
                Assert.True(engine.TryWrite(new LogEventHeader
                {
                    TimestampUtcTicks        = DateTimeOffset.UtcNow.UtcTicks - (Seeded - i) * TimeSpan.TicksPerSecond,
                    Level                    = LogLevel.Information,
                    MessageTemplatePoolIndex = engine.TemplatePool.Intern(Template),
                    ServiceNamePoolIndex     = engine.TemplatePool.Intern("export"),
                }, buf.WrittenSpan, Template));
            }

            var refs     = new List<Ref>();
            var executor = _factory.Services.GetRequiredService<IQueryExecutor>();
            await foreach (var ev in executor.ExecuteAsync(new QueryRequest { Filter = "@service = 'export'", Count = 1000 }))
                refs.Add(new Ref(ev.Id.RawValue.ToString(), ev.Timestamp.ToString("O")));
            Assert.Equal(Seeded, refs.Count);
            return _refs = refs;
        }
        finally { SeedGate.Release(); }
    }

    private Task<HttpResponseMessage> ExportAsync(IEnumerable<Ref> refs, string? format) =>
        _client.PostAsJsonAsync("/api/events/export", new { events = refs.Select(r => new { id = r.Id, t = r.T }), format });

    [Fact]
    public async Task Json_is_an_array_of_the_selected_events_and_no_others()
    {
        var picked = (await RefsAsync()).Where((_, i) => i % 3 == 0).ToList();
        var resp   = await ExportAsync(picked, "json");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(picked.Select(r => r.Id), json.EnumerateArray().Select(e => e.GetProperty("id").GetString()!));
    }

    [Fact]
    public async Task Jsonl_is_one_document_a_line()
    {
        var refs = await RefsAsync();
        var resp = await ExportAsync(refs, "jsonl");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var lines = (await resp.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(refs.Select(r => r.Id), lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("id").GetString()!));
    }

    [Fact]
    public async Task Csv_quotes_its_cells_disarms_formulas_and_keeps_nested_values()
    {
        var refs = await RefsAsync();
        var resp = await ExportAsync(refs, "csv");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var lines = (await resp.Content.ReadAsStringAsync()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(Seeded + 1, lines.Length);
        Assert.All(lines.Skip(1), l => Assert.Contains("\"'=cmd \"\"quoted\"\", and a comma\"", l));
        Assert.Contains("\"{\"\"Items\"\":[\"\"a\\\"\"b\"\",39]}\"", lines[1]);
    }

    [Theory]
    [InlineData("plain", "\"plain\"")]
    [InlineData("-12.5", "\"-12.5\"")]
    [InlineData("-1+1", "\"'-1+1\"")]
    [InlineData("@SUM(A1)", "\"'@SUM(A1)\"")]
    [InlineData(null, "\"\"")]
    public void A_cell_is_disarmed_unless_it_is_a_number(string? value, string cell) =>
        Assert.Equal(cell, EventExportEndpointMapper.CsvField(value));

    [Fact]
    public async Task A_repeated_event_is_exported_once()
    {
        var one  = (await RefsAsync())[0];
        var json = await (await ExportAsync([one, one], null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, json.GetArrayLength());
    }

    /// <summary>Events deleted since they were listed are not in the file, and the answer says how many are.</summary>
    [Theory]
    [InlineData("json")]
    [InlineData("jsonl")]
    [InlineData("csv")]
    public async Task An_export_says_how_many_of_the_selected_events_it_holds(string format)
    {
        var refs = await RefsAsync();
        var resp = await ExportAsync([refs[0], refs[1], refs[2] with { Id = "1" }], format);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(["2"], resp.Headers.GetValues(EventExportEndpointMapper.ExportedHeader));
    }

    /// <summary>Written in pieces, a long export is the same file.</summary>
    [Theory]
    [InlineData("json")]
    [InlineData("jsonl")]
    public async Task An_export_longer_than_one_piece_is_whole(string format)
    {
        const string service = "long-export";
        var engine = _factory.Services.GetRequiredService<StorageEngine>();
        string text = new('x', 9_000);
        if (!await AnyAsync(service))
            for (int i = 0; i < 50; i++)
                Assert.True(engine.TryWrite(new LogEventHeader
                {
                    TimestampUtcTicks        = DateTimeOffset.UtcNow.UtcTicks - (100 + i) * TimeSpan.TicksPerSecond,
                    Level                    = LogLevel.Information,
                    MessageTemplatePoolIndex = engine.TemplatePool.Intern(text),
                    ServiceNamePoolIndex     = engine.TemplatePool.Intern(service),
                }, [0x80], text));

        var refs     = new List<Ref>();
        var executor = _factory.Services.GetRequiredService<IQueryExecutor>();
        await foreach (var ev in executor.ExecuteAsync(new QueryRequest { Filter = $"@service = '{service}'", Count = 1000 }))
            refs.Add(new Ref(ev.Id.RawValue.ToString(), ev.Timestamp.ToString("O")));
        Assert.Equal(50, refs.Count);

        string body = await (await ExportAsync(refs, format)).Content.ReadAsStringAsync();
        var events = format == "json"
            ? JsonDocument.Parse(body).RootElement.EnumerateArray().ToList()
            : body.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Assert.Equal(refs.Select(r => r.Id), events.Select(e => e.GetProperty("id").GetString()!));
        Assert.All(events, e => Assert.Equal(text, e.GetProperty("@mt").GetString()));
    }

    private sealed class SlotsFactory(int slots) : AmetoWebAppFactory
    {
        protected override QueryOptions ConfiguredQuery => new() { MaxConcurrent = slots, QueueWait = TimeSpan.FromMilliseconds(150) };
    }

    /// <summary>
    /// An export is sent with no search slot held: while clients take theirs in slowly, a search goes on.
    /// How many there are at once has a bound of its own, no larger than that of the searches, and one that ends
    /// makes room for another.
    /// </summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(4, 4)]
    [InlineData(16, 4)]
    [InlineData(-1, 4)]   // searches without a limit
    public async Task A_slow_download_holds_no_search_slot_and_there_are_only_so_many_at_once(int slots, int atOnce)
    {
        await using var factory = new SlotsFactory(slots);
        using var client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<StorageEngine>();
        string text = new('y', 9_000);
        for (int i = 0; i < 100; i++)
            Assert.True(engine.TryWrite(new LogEventHeader
            {
                TimestampUtcTicks        = DateTimeOffset.UtcNow.UtcTicks - (100 + i) * TimeSpan.TicksPerSecond,
                Level                    = LogLevel.Information,
                MessageTemplatePoolIndex = engine.TemplatePool.Intern(text),
                ServiceNamePoolIndex     = engine.TemplatePool.Intern("slow"),
            }, [0x80], text));
        var refs = new List<object>();
        await foreach (var ev in factory.Services.GetRequiredService<IQueryExecutor>().ExecuteAsync(new QueryRequest { Filter = "@service = 'slow'", Count = 1000 }))
            refs.Add(new { id = ev.Id.RawValue.ToString(), t = ev.Timestamp.ToString("O") });
        Assert.Equal(100, refs.Count);

        Task<HttpResponseMessage> StartAsync() => client.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, "/api/events/export") { Content = JsonContent.Create(new { events = refs, format = "json" }) },
            HttpCompletionOption.ResponseHeadersRead);

        var unread = new List<HttpResponseMessage>();
        try
        {
            for (int i = 0; i < atOnce; i++)
            {
                unread.Add(await StartAsync());
                Assert.Equal(HttpStatusCode.OK, unread[i].StatusCode);
            }
            using (var search = await client.GetAsync("/api/events/groups")) Assert.Equal(HttpStatusCode.OK, search.StatusCode);
            using (var another = await StartAsync()) Assert.Equal(HttpStatusCode.ServiceUnavailable, another.StatusCode);

            // Read to its end, one makes room.
            Assert.Equal(100, JsonDocument.Parse(await unread[0].Content.ReadAsStringAsync()).RootElement.GetArrayLength());
            for (int tries = 0; ; tries++)
            {
                using var next = await StartAsync();
                if (next.StatusCode == HttpStatusCode.OK) { await next.Content.ReadAsStringAsync(); break; }
                Assert.True(tries < 100, "an export that ended made no room");
                await Task.Delay(50);
            }
        }
        finally { foreach (var r in unread) r.Dispose(); }
    }

    /// <summary>How many exports there are is a server's own count: two servers in one process do not take each other's places.</summary>
    [Fact]
    public void Each_server_counts_its_own_exports()
    {
        static QueryGuard Guard(int slots) =>
            new(Microsoft.Extensions.Options.Options.Create(new ServerOptions { Query = new QueryOptions { MaxConcurrent = slots } }));
        QueryGuard one = Guard(1), other = Guard(1);

        Assert.True(one.TryEnterExport());
        Assert.False(one.TryEnterExport());
        Assert.True(other.TryEnterExport());

        one.LeaveExport();   // one place was taken, and the refused one owes nothing
        Assert.True(one.TryEnterExport());
        Assert.False(one.TryEnterExport());
    }

    private async Task<bool> AnyAsync(string service)
    {
        var executor = _factory.Services.GetRequiredService<IQueryExecutor>();
        await foreach (var _ in executor.ExecuteAsync(new QueryRequest { Filter = $"@service = '{service}'", Count = 1 })) return true;
        return false;
    }

    [Fact]
    public async Task What_cannot_be_exported_is_refused()
    {
        var one = (await RefsAsync())[0];

        Assert.Equal(HttpStatusCode.BadRequest, (await ExportAsync([], "json")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ExportAsync([one], "xml")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ExportAsync([one, one with { Id = "nope" }], "json")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await ExportAsync(Enumerable.Repeat(one, EventExportEndpointMapper.MaxEvents + 1), "json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ExportAsync([one with { Id = "1" }], "json")).StatusCode);
    }

    [Fact]
    public async Task One_event_is_read_by_its_id_and_time()
    {
        var one = (await RefsAsync())[5];
        string t = "?t=" + Uri.EscapeDataString(one.T);

        var json = await _client.GetFromJsonAsync<JsonElement>($"/api/events/{one.Id}{t}");
        Assert.Equal(one.Id, json.GetProperty("id").GetString());

        Assert.Equal(HttpStatusCode.NotFound,   (await _client.GetAsync($"/api/events/1{t}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync($"/api/events/{one.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync($"/api/events/nope{t}")).StatusCode);
    }
}
