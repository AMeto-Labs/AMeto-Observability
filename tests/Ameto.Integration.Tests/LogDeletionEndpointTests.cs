using System.Buffers;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Ameto.Core;
using Ameto.Server;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using LogLevel = Ameto.Core.LogLevel;

namespace Ameto.Integration.Tests;

/// <summary>
/// Deleting events by a filter, over the API: a preview that counts and holds, a confirmation that
/// repeats the count, and a history. From the confirmation on the events are in no answer — the
/// search, the chart, the groups — though no file has been written again yet; the pass that writes
/// the files again is kept waiting here for as long as that is being looked at.
/// </summary>
public sealed class LogDeletionEndpointTests : IClassFixture<AmetoWebAppFactory>
{
    private readonly AmetoWebAppFactory _factory;
    public LogDeletionEndpointTests(AmetoWebAppFactory factory) => _factory = factory;

    private const string Preview = "/api/events/deletions/preview", Deletions = "/api/events/deletions";

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
    private static string Iso(DateTimeOffset t) => Uri.EscapeDataString(t.ToString("O"));
    private static string Body(string filter, DateTimeOffset from, DateTimeOffset to) =>
        JsonSerializer.Serialize(new { filter, from, to });

    private HttpClient Client(string role = "admin")
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, role);
        return client;
    }

    private StorageEngine Storage => _factory.Services.GetRequiredService<StorageEngine>();

    private static byte[] Props(int i)
    {
        var buf = new ArrayBufferWriter<byte>(64);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(2);
        w.Write("n"); w.Write((long)i);
        w.Write("word"); w.Write("del-" + i.ToString("D5", System.Globalization.CultureInfo.InvariantCulture));
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    private static void Write(StorageEngine storage, string service, int n, DateTimeOffset at, string template, LogLevel level = LogLevel.Information) =>
        Assert.True(storage.TryWrite(new LogEventHeader
        {
            Id                       = new Ameto.Core.EventId(0u, 7_500_000u + (uint)n).RawValue,
            TimestampUtcTicks        = at.UtcTicks,
            Level                    = level,
            MessageTemplatePoolIndex = storage.TemplatePool.Intern(template),
            ServiceNamePoolIndex     = storage.TemplatePool.Intern(service),
        }, Props(n)));

    private static async Task<int> SearchAsync(HttpClient client, DateTimeOffset from, DateTimeOffset to, string? filter)
    {
        string url = $"/api/events?from={Iso(from)}&to={Iso(to)}&count=1000" + (filter is null ? "" : "&filter=" + Uri.EscapeDataString(filter));
        var list = await TestHelpers.CaptureSseAsync(client, url);
        Assert.Equal(HttpStatusCode.OK, list.Status);
        return list.Rows.Count;
    }

    /// <summary>The chart as the log page asks it: the stream, which counts a filter's matches too.</summary>
    private static async Task<long> ChartAsync(HttpClient client, DateTimeOffset from, DateTimeOffset to, string? filter)
    {
        string url = $"/api/events/counts/stream?from={Iso(from)}&to={Iso(to)}&bucket=900" + (filter is null ? "" : "&filter=" + Uri.EscapeDataString(filter));
        var sse = await TestHelpers.CaptureSseAsync(client, url);
        Assert.Equal(HttpStatusCode.OK, sse.Status);
        return sse.Rows[^1].GetProperty("total").GetInt64();
    }

    /// <summary>The chart as the dashboards ask it — the answer the server keeps for twenty seconds.</summary>
    private static async Task<long> CountsAsync(HttpClient client, DateTimeOffset from, DateTimeOffset to, string? service)
    {
        string url = $"/api/events/counts?from={Iso(from)}&to={Iso(to)}&bucket=900" + (service is null ? "" : "&service=" + service);
        return (await client.GetFromJsonAsync<JsonElement>(url)).GetProperty("total").GetInt64();
    }

    private static async Task<(long Total, string?[] Templates)> GroupsAsync(HttpClient client, DateTimeOffset from, DateTimeOffset to, string? filter = null)
    {
        string url = $"/api/events/groups?from={Iso(from)}&to={Iso(to)}" + (filter is null ? "" : "&filter=" + Uri.EscapeDataString(filter));
        var answer = await client.GetFromJsonAsync<JsonElement>(url);
        return (answer.GetProperty("total").GetInt64(),
                [.. answer.GetProperty("rows").EnumerateArray().Select(static r => r.GetProperty("template").GetString())]);
    }

    /// <summary>An aggregation, <c>select count(*)</c> of a filter: the one number it answers.</summary>
    private static async Task<long> AggregateCountAsync(HttpClient client, DateTimeOffset from, DateTimeOffset to, string where)
    {
        string url = $"/api/events/aggregate?filter={Uri.EscapeDataString("select count(*) where " + where)}&from={Iso(from)}&to={Iso(to)}";
        var answer = await client.GetFromJsonAsync<JsonElement>(url);
        return (long)answer.GetProperty("rows")[0].GetProperty("values")[0].GetDouble();
    }

    /// <summary>A statement of the query language: its rows, each as it is written.</summary>
    private static async Task<string[]> QueryRowsAsync(HttpClient client, DateTimeOffset from, DateTimeOffset to, string statement)
    {
        string url  = $"/api/query?q={Uri.EscapeDataString(statement)}&from={Iso(from)}&to={Iso(to)}";
        var answer  = await client.GetAsync(url);
        string body = await answer.Content.ReadAsStringAsync();
        Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{(int)answer.StatusCode}: {body}");
        return [.. JsonDocument.Parse(body).RootElement.GetProperty("rows").EnumerateArray().Select(static r => r.GetRawText())];
    }

    private static async Task<JsonElement> PreviewAsync(HttpClient client, string body)
    {
        var answer = await client.PostAsync(Preview, Json(body));
        string text = await answer.Content.ReadAsStringAsync();
        Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{(int)answer.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(HttpClient client, string url, string body)
    {
        var answer = await client.PostAsync(url, Json(body));
        string text = await answer.Content.ReadAsStringAsync();
        return (answer.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement);
    }

    private static Task<(HttpStatusCode Status, JsonElement Body)> ConfirmAsync(HttpClient client, long preview, long events) =>
        PostAsync(client, Deletions, JsonSerializer.Serialize(new { preview, events }));

    private static async Task<JsonElement> RowAsync(HttpClient client, long id)
    {
        var list = await client.GetFromJsonAsync<JsonElement>(Deletions);
        return list.GetProperty("deletions").EnumerateArray().Single(d => d.GetProperty("id").GetInt64() == id);
    }

    /// <summary>Waits for a deletion to end: the pass is the server's own, begun by the confirmation.</summary>
    private static async Task<JsonElement> EndedAsync(HttpClient client, long id)
    {
        var until = DateTime.UtcNow.AddSeconds(150);   // a file put off is tried again a minute later
        while (true)
        {
            var row = await RowAsync(client, id);
            if (row.GetProperty("state").GetString() != "running") return row;
            Assert.True(DateTime.UtcNow < until, "the deletion is still running: " + row.GetRawText());
            await Task.Delay(100);
        }
    }

    /// <summary>
    /// Keeps the pass from writing any file again until disposed: it waits where it has taken the
    /// store and has not looked at its file yet.
    /// </summary>
    private sealed class PassHeld : IDisposable
    {
        private readonly StorageEngine _storage;
        private readonly ManualResetEventSlim _go = new(false);
        public PassHeld(StorageEngine storage)
        {
            _storage = storage;
            storage._afterDeletionGate = () => _go.Wait(TimeSpan.FromMinutes(2));
        }
        public void Dispose()
        {
            _storage._afterDeletionGate = null;
            _go.Set();
        }
    }

    // ── The whole of it ──────────────────────────────────────────────────────

    [Fact]
    public async Task A_deletion_is_previewed_confirmed_by_its_count_hidden_at_once_and_then_removed()
    {
        const string goes = "svc-del-goes", stays = "svc-del-stays";
        const int goesEvents = 120, staysEvents = 45;
        var client  = Client();
        var storage = Storage;
        var at   = DateTimeOffset.UtcNow.AddHours(-30);
        var from = at.AddMinutes(-20);
        var to   = at.AddHours(1);
        string filter = $"@service = '{goes}'";

        // Not flushed: a preview counts what the server has taken, in memory or in files.
        for (int i = 0; i < goesEvents; i++) Write(storage, goes, i, at.AddSeconds(i), "del goes {n}");
        for (int i = 0; i < staysEvents; i++) Write(storage, stays, 1_000 + i, at.AddSeconds(i), "del stays {n}");

        var preview = await PreviewAsync(client, Body(filter, from, to));

        Assert.Equal(goesEvents, preview.GetProperty("events").GetInt64());
        Assert.Equal(1, preview.GetProperty("services").GetInt32());
        Assert.Equal(filter, preview.GetProperty("filter").GetString());
        Assert.False(preview.GetProperty("allStored").GetBoolean());
        Assert.Equal(from, preview.GetProperty("from").GetDateTimeOffset());
        Assert.Equal(to, preview.GetProperty("to").GetDateTimeOffset());
        Assert.Equal(at, preview.GetProperty("firstEvent").GetDateTimeOffset());
        Assert.Equal(at.AddSeconds(goesEvents - 1), preview.GetProperty("lastEvent").GetDateTimeOffset());
        int files = preview.GetProperty("files").GetInt32();
        Assert.InRange(files, 1, 4);
        // The files that hold a match, as stored, and a rough time to write them again at 8 MiB a second.
        long bytes = preview.GetProperty("bytes").GetInt64();
        Assert.InRange(bytes, 1, storage.GetSegments(from, to).Sum(static seg => seg.CompressedBytes));
        Assert.Equal(Math.Max(1, bytes / (8L << 20) + files / 2), preview.GetProperty("seconds").GetInt64());
        // The chart: sixty bars over what is stored of the range, every match in the bar of its time.
        long[] bars = [.. preview.GetProperty("counts").EnumerateArray().Select(static b => b.GetInt64())];
        Assert.Equal(60, bars.Length);
        var chartFrom = preview.GetProperty("chartFrom").GetDateTimeOffset();
        Assert.InRange(chartFrom, from, at);
        long bucket = (long)Math.Round(preview.GetProperty("bucketSeconds").GetDouble() * TimeSpan.TicksPerSecond);
        Assert.True(bucket > 0);
        var expected = new long[60];
        for (int i = 0; i < goesEvents; i++) expected[Math.Clamp((at.AddSeconds(i).UtcTicks - chartFrom.UtcTicks) / bucket, 0, 59)]++;
        Assert.Equal(expected, bars);
        // The sample: the four newest.
        var samples = preview.GetProperty("samples").EnumerateArray().ToArray();
        Assert.Equal(["del-00119", "del-00118", "del-00117", "del-00116"],
                     samples.Select(static s => s.GetProperty("props").GetProperty("word").GetString()));
        Assert.All(samples, s => Assert.Equal(goes, s.GetProperty("@service").GetString()));

        // Shown and counted, and nothing is hidden yet.
        long token = preview.GetProperty("preview").GetInt64();
        Assert.Equal(goesEvents + staysEvents, await SearchAsync(client, from, to, null));
        Assert.Equal(goesEvents + staysEvents, await CountsAsync(client, from, to, null));   // and the server keeps this answer
        Assert.Equal(goesEvents + staysEvents, await AggregateCountAsync(client, from, to, "@service like 'svc-del-%'"));
        Assert.Equal([$"[{goesEvents + staysEvents}]"], await QueryRowsAsync(client, from, to, "select count(*) from events where @service like 'svc-del-%'"));

        // A confirmation says the count it was shown.
        var wrong = await ConfirmAsync(client, token, goesEvents + 1);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.Status);
        Assert.Equal("The count does not match the preview: 120 events.", wrong.Body.GetProperty("error").GetString());
        Assert.Equal("events", wrong.Body.GetProperty("field").GetString());
        Assert.Equal(goesEvents, await SearchAsync(client, from, to, filter));

        long id;
        using (new PassHeld(storage))
        {
            var confirmed = await ConfirmAsync(client, token, goesEvents);
            Assert.Equal(HttpStatusCode.OK, confirmed.Status);
            id = confirmed.Body.GetProperty("id").GetInt64();
            Assert.Equal("running", confirmed.Body.GetProperty("state").GetString());
            Assert.Equal(files, confirmed.Body.GetProperty("filesTotal").GetInt32());
            Assert.Equal(0, confirmed.Body.GetProperty("filesDone").GetInt32());

            // No file has been written again: every one the preview counted is still there —
            var row = await RowAsync(client, id);
            Assert.Equal((files, 0, 0), (row.GetProperty("filesTotal").GetInt32(), row.GetProperty("filesDone").GetInt32(), row.GetProperty("filesLeft").GetInt32()));
            Assert.Equal("running", row.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("finishedAt").ValueKind);
            Assert.Equal("integration-test-admin", row.GetProperty("user").GetString());
            Assert.Equal(filter, row.GetProperty("filter").GetString());
            Assert.Equal(goesEvents, row.GetProperty("events").GetInt64());
            Assert.Equal(from, row.GetProperty("from").GetDateTimeOffset());
            Assert.Equal(to, row.GetProperty("to").GetDateTimeOffset());
            Assert.False(row.GetProperty("allStored").GetBoolean());
            Assert.True(storage.DeletionRunning);

            // — and no answer has the events. The search:
            Assert.Equal(0, await SearchAsync(client, from, to, filter));
            Assert.Equal(0, await SearchAsync(client, from, to, "n = 7"));
            Assert.Equal(0, await SearchAsync(client, from, to, "word like 'del-0011%'"));
            Assert.Equal(staysEvents, await SearchAsync(client, from, to, null));
            // the chart, of everything, of a filter, and the answer that was kept a moment ago:
            Assert.Equal(staysEvents, await ChartAsync(client, from, to, null));
            Assert.Equal(0, await ChartAsync(client, from, to, filter));
            Assert.Equal(staysEvents, await ChartAsync(client, from, to, "n >= 0"));
            Assert.Equal(staysEvents, await CountsAsync(client, from, to, null));
            Assert.Equal(0, await CountsAsync(client, from, to, goes));
            // the groups:
            var groups = await GroupsAsync(client, from, to);
            Assert.Equal(staysEvents, groups.Total);
            Assert.Equal(["del stays {n}"], groups.Templates);
            Assert.Equal(0, (await GroupsAsync(client, from, to, filter)).Total);
            // an aggregation, and a statement of the query language:
            Assert.Equal(staysEvents, await AggregateCountAsync(client, from, to, "@service like 'svc-del-%'"));
            Assert.Equal([$"[{staysEvents}]"], await QueryRowsAsync(client, from, to, "select count(*) from events where @service like 'svc-del-%'"));
            Assert.Equal([$"[\"{stays}\",{staysEvents}]"], await QueryRowsAsync(client, from, to, "select @service as service, count(*) as n from events where @service like 'svc-del-%' group by @service"));

            // While it runs there is no other: a preview is refused, and so is the same confirmation again.
            var second = await PostAsync(client, Preview, Body($"@service = '{stays}'", from, to));
            Assert.Equal(HttpStatusCode.Conflict, second.Status);
            Assert.Equal("Another deletion is still running. Wait until it is done.", second.Body.GetProperty("error").GetString());
            var again = await ConfirmAsync(client, token, goesEvents);
            Assert.Equal(HttpStatusCode.Conflict, again.Status);
            Assert.Equal("The preview is no longer kept. Preview again.", again.Body.GetProperty("error").GetString());

            // Still as it was after all those reads.
            Assert.Equal(0, (await RowAsync(client, id)).GetProperty("filesDone").GetInt32());
        }

        // The pass goes on: the files are written again, and the deletion is done.
        var done = await EndedAsync(client, id);
        Assert.Equal("done", done.GetProperty("state").GetString());
        Assert.Equal((files, files, 0), (done.GetProperty("filesTotal").GetInt32(), done.GetProperty("filesDone").GetInt32(), done.GetProperty("filesLeft").GetInt32()));
        Assert.NotEqual(JsonValueKind.Null, done.GetProperty("finishedAt").ValueKind);
        Assert.False(storage.DeletionRunning);

        // Removed, not hidden: nothing is hidden of any file of the range now, and the events are in no answer.
        Assert.Null(storage.VeilsOf(storage.GetSegments(from, to)));
        Assert.Equal(0, await SearchAsync(client, from, to, filter));
        Assert.Equal(0, await SearchAsync(client, from, to, "n = 7"));
        Assert.Equal(0, await ChartAsync(client, from, to, filter));
        Assert.Equal(0, await CountsAsync(client, from, to, goes));
        // What stays is found as before, by each road a search takes to it.
        Assert.Equal(staysEvents, await SearchAsync(client, from, to, null));
        Assert.Equal(1, await SearchAsync(client, from, to, "n = 1007"));
        Assert.Equal(1, await SearchAsync(client, from, to, "word like '%el-01012'"));
        Assert.Equal(10, await SearchAsync(client, from, to, "word like 'del-0101%'"));
        Assert.Equal(staysEvents, await ChartAsync(client, from, to, "n >= 0"));
        Assert.Equal(staysEvents, (await GroupsAsync(client, from, to)).Total);
    }

    [Fact]
    public async Task What_arrives_after_the_preview_stays_whatever_it_matches()
    {
        const string service = "svc-del-late";
        var client  = Client();
        var storage = Storage;
        var at   = DateTimeOffset.UtcNow.AddHours(-40);
        var from = at.AddMinutes(-20);
        var to   = at.AddHours(1);
        string filter = $"@service = '{service}'";
        for (int i = 0; i < 30; i++) Write(storage, service, 2_000 + i, at.AddSeconds(i), "del early {n}");

        var preview = await PreviewAsync(client, Body(filter, from, to));
        Assert.Equal(30, preview.GetProperty("events").GetInt64());

        // The same service, the same range — after the count.
        for (int i = 0; i < 12; i++) Write(storage, service, 2_500 + i, at.AddSeconds(100 + i), "del late {n}");
        await storage.FlushHotTierAsync();

        var confirmed = await ConfirmAsync(client, preview.GetProperty("preview").GetInt64(), 30);
        Assert.Equal(HttpStatusCode.OK, confirmed.Status);
        var done = await EndedAsync(client, confirmed.Body.GetProperty("id").GetInt64());
        Assert.Equal("done", done.GetProperty("state").GetString());

        Assert.Equal(12, await SearchAsync(client, from, to, filter));
        Assert.Equal(["del late {n}"], (await GroupsAsync(client, from, to, filter)).Templates);
    }

    [Fact]
    public async Task Everything_stored_is_a_range_and_an_event_a_services_term_hides_already_goes_with_its_file_uncounted()
    {
        const string shown = "svc-del-all-shown", hidden = "svc-del-all-hidden";
        var client  = Client();
        var storage = Storage;
        var at   = DateTimeOffset.UtcNow.AddHours(-36);
        var from = at.AddMinutes(-20);
        var to   = at.AddHours(1);
        const string terms = "/api/retention/services";
        try
        {
            for (int i = 0; i < 25; i++) Write(storage, shown, 3_000 + i, at.AddSeconds(i), "del all {n}");
            for (int i = 0; i < 15; i++) Write(storage, hidden, 3_500 + i, at.AddSeconds(i), "del all {n}");
            await storage.FlushHotTierAsync();
            // The second service's events are a day and a half old under a term of one day: past it, hidden, and still in the file.
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsync(terms, Json($$"""{"services":[{"service":"{{hidden}}","informationDays":1}]}"""))).StatusCode);
            Assert.Equal(25, await SearchAsync(client, from, to, "word like 'del-03%'"));

            var preview = await PreviewAsync(client, """{"filter":"word like 'del-03%'","allStored":true}""");

            // The count is of what a reader is shown.
            Assert.Equal(25, preview.GetProperty("events").GetInt64());
            Assert.Equal(1, preview.GetProperty("services").GetInt32());
            Assert.True(preview.GetProperty("allStored").GetBoolean());
            Assert.Equal(DateTimeOffset.MinValue, preview.GetProperty("from").GetDateTimeOffset());
            Assert.Equal(25, preview.GetProperty("counts").EnumerateArray().Sum(static b => b.GetInt64()));
            Assert.True(preview.GetProperty("chartFrom").GetDateTimeOffset() > at.AddDays(-400));

            var confirmed = await ConfirmAsync(client, preview.GetProperty("preview").GetInt64(), 25);
            Assert.Equal(HttpStatusCode.OK, confirmed.Status);
            Assert.True(confirmed.Body.GetProperty("allStored").GetBoolean());
            var done = await EndedAsync(client, confirmed.Body.GetProperty("id").GetInt64());
            Assert.Equal("done", done.GetProperty("state").GetString());
            Assert.Equal(0, done.GetProperty("filesLeft").GetInt32());

            // The file was written again without every event the filter matches: with the term taken away none comes back.
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsync(terms, Json("""{"services":[]}"""))).StatusCode);
            Assert.Equal(0, await SearchAsync(client, from, to, "word like 'del-03%'"));
            Assert.Equal(0, await SearchAsync(client, from, to, $"@service = '{hidden}'"));
        }
        finally { await client.PutAsync(terms, Json("""{"services":[]}""")); }
    }

    [Fact]
    public async Task A_deletion_whose_file_cannot_be_written_again_ends_incomplete_with_its_events_hidden()
    {
        const string service = "svc-del-left";
        var client  = Client();
        var storage = Storage;
        var at   = DateTimeOffset.UtcNow.AddHours(-54);
        var from = at.AddMinutes(-20);
        var to   = at.AddHours(1);
        string filter = $"@service = '{service}'";
        for (int i = 0; i < 20; i++) Write(storage, service, 5_000 + i, at.AddSeconds(i), "del left {n}");
        var preview = await PreviewAsync(client, Body(filter, from, to));
        Assert.Equal(20, preview.GetProperty("events").GetInt64());

        long budget = storage._mergeSourcesBudgetBytes;
        storage._mergeSourcesBudgetBytes = 1;   // no file fits the memory a rewrite may take
        try
        {
            var confirmed = await ConfirmAsync(client, preview.GetProperty("preview").GetInt64(), 20);
            Assert.Equal(HttpStatusCode.OK, confirmed.Status);
            var ended = await EndedAsync(client, confirmed.Body.GetProperty("id").GetInt64());

            Assert.Equal("incomplete", ended.GetProperty("state").GetString());
            Assert.Equal((1, 0, 1), (ended.GetProperty("filesTotal").GetInt32(), ended.GetProperty("filesDone").GetInt32(), ended.GetProperty("filesLeft").GetInt32()));
            Assert.NotEqual(JsonValueKind.Null, ended.GetProperty("finishedAt").ValueKind);
        }
        finally { storage._mergeSourcesBudgetBytes = budget; }

        // Not removed, and in no answer.
        Assert.Equal(0, await SearchAsync(client, from, to, filter));
        Assert.Equal(0, await ChartAsync(client, from, to, filter));
        Assert.Equal(0, (await GroupsAsync(client, from, to, filter)).Total);
        Assert.NotNull(storage.VeilsOf(storage.GetSegments(from, to)));
        // It is not running: the next deletion may be previewed.
        Assert.Equal(0, (await PreviewAsync(client, Body(filter, from, to))).GetProperty("events").GetInt64());
    }

    [Fact]
    public void The_server_gives_its_store_what_a_deletion_goes_on_with_after_a_restart()
    {
        Assert.NotNull(Storage.DeletionStore);
        Assert.IsType<Ameto.Query.FilterVeilCompiler>(Storage.VeilCompiler);
        Assert.Contains(_factory.Services.GetServices<IHostedService>(), static s => s is LogDeletionBackgroundService);
    }

    // ── What is refused ──────────────────────────────────────────────────────

    /// <summary>
    /// A server that has just started lists its files one by one. A preview counted over the ones
    /// listed so far would be confirmed as the count of them all, so it is asked for a moment later.
    /// </summary>
    [Fact]
    public async Task A_preview_is_refused_while_the_server_is_still_reading_its_files_after_a_start()
    {
        var scan = new TaskCompletionSource();
        using var factory = new AmetoWebAppFactory();
        HttpClient client;
        StorageEngine.HoldCatalogScanForTest.Value = scan.Task;
        try
        {
            client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, "admin");
            _ = factory.Services.GetRequiredService<StorageEngine>();
        }
        finally { StorageEngine.HoldCatalogScanForTest.Value = null; }
        var storage = factory.Services.GetRequiredService<StorageEngine>();
        try
        {
            Assert.Equal(QueryAvailability.Loading, storage.Availability);
            var at = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);

            var early = await PostAsync(client, Preview, Body("@service = 'svc-early'", at, at.AddMinutes(1)));

            Assert.Equal(HttpStatusCode.ServiceUnavailable, early.Status);
            Assert.Equal("The server is still reading its log files after a start. Try again in a moment.",
                early.Body.GetProperty("error").GetString());
        }
        finally { scan.SetResult(); }

        await storage.CatalogLoaded;
        var later = await PostAsync(client, Preview, Body("@service = 'svc-early'", new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 4, 0, 1, 0, TimeSpan.Zero)));
        Assert.Equal(HttpStatusCode.OK, later.Status);
        Assert.Equal(0, later.Body.GetProperty("events").GetInt64());
    }

    [Fact]
    public async Task A_preview_is_refused_while_what_the_server_holds_in_memory_is_not_in_files()
    {
        const string service = "svc-del-in-memory";
        var client  = Client();
        var storage = Storage;
        var at      = DateTimeOffset.UtcNow.AddHours(-60);
        string body = Body($"@service = '{service}'", at.AddMinutes(-1), at.AddMinutes(1));
        for (int i = 0; i < 5; i++) Write(storage, service, 6_100 + i, at.AddSeconds(i), "del memory {n}");

        // A flush has the store and does not end: the events stay in memory for as long as the preview waits for them.
        using var inside = new ManualResetEventSlim();
        using var go     = new ManualResetEventSlim();
        var wait = storage.PreviewDrainWait;
        storage._beforeSwap = () => { inside.Set(); go.Wait(TimeSpan.FromSeconds(60)); };
        var flush = Task.Run(() => storage.FlushHotTierAsync());
        try
        {
            Assert.True(inside.Wait(TimeSpan.FromSeconds(30)));
            storage._beforeSwap = null;
            storage.PreviewDrainWait = TimeSpan.FromMilliseconds(100);

            var busy = await PostAsync(client, Preview, body);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.Status);
            Assert.Equal("The server is busy writing the events it holds in memory to files. Try again in a moment.",
                busy.Body.GetProperty("error").GetString());
            Assert.DoesNotContain(storage.Holds(), static hold => hold.Deletion is null);
        }
        finally
        {
            storage._beforeSwap = null;
            storage.PreviewDrainWait = wait;
            go.Set();
            await flush;
        }

        // In files, they are counted — and the refusal left no count in progress.
        Assert.Equal(5, (await PreviewAsync(client, body)).GetProperty("events").GetInt64());
    }

    [Fact]
    public void An_answer_the_chart_counted_before_its_cache_was_cleared_is_not_kept()
    {
        var cache  = new LogVolumeCountsCache();
        var key    = new CountsCacheKey(MinBucket: 10, MaxBucket: 20, BucketSeconds: 900, Service: null);
        var answer = new EventCountsResponse { Total = 7 };

        // A count begins; a deletion is confirmed and clears the cache; the count ends with what is now hidden in it.
        int counting = cache.Generation;
        cache.Clear();
        cache.Set(key, answer, counting);
        Assert.False(cache.TryGet(key, out _));

        // One counted after the clearing is kept as any other.
        cache.Set(key, answer, cache.Generation);
        Assert.True(cache.TryGet(key, out var kept));
        Assert.Same(answer, kept);
    }

    /// <summary>A page that asks every few seconds asks for another window each time: what it was told before is not kept for ever.</summary>
    [Fact]
    public void An_answer_past_its_time_is_let_go_with_the_next_one()
    {
        var clock = new ManualTimeProvider();
        var cache = new LogVolumeCountsCache(clock);
        for (int i = 0; i < 100; i++)
        {
            cache.Set(new CountsCacheKey(MinBucket: i, MaxBucket: i + 10, BucketSeconds: 900, Service: null), new EventCountsResponse { Total = i }, cache.Generation);
            clock.Advance(TimeSpan.FromSeconds(5));
        }
        Assert.InRange(cache.Count, 1, 9);   // twenty seconds of answers, and as many again until the next look
        Assert.True(cache.TryGet(new CountsCacheKey(MinBucket: 97, MaxBucket: 107, BucketSeconds: 900, Service: null), out var fresh));
        Assert.Equal(97, fresh.Total);
    }

    [Fact]
    public async Task One_preview_is_counted_at_a_time()
    {
        var client   = Client();
        var previews = _factory.Services.GetRequiredService<LogDeletionPreviews>();
        var at       = DateTimeOffset.UtcNow.AddHours(-1);
        string body  = Body("@service = 'svc-del-two-at-once'", at, at.AddMinutes(1));

        Assert.True(previews.TryBegin());   // as a preview that is still counting
        try
        {
            var busy = await PostAsync(client, Preview, body);
            Assert.Equal(HttpStatusCode.Conflict, busy.Status);
            Assert.Equal("Another preview is being counted. Wait until it is done.", busy.Body.GetProperty("error").GetString());
            Assert.False(previews.TryBegin());   // and the refusal did not end the count it was refused for
        }
        finally { previews.End(); }

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, Preview, body)).Status);
    }

    [Fact]
    public async Task A_preview_that_counts_for_too_long_is_ended_and_holds_nothing()
    {
        const string service = "svc-del-slow";
        var client  = Client();
        var storage = Storage;
        var at      = DateTimeOffset.UtcNow.AddHours(-58);
        string body = Body($"@service = '{service}'", at.AddMinutes(-1), at.AddMinutes(1));
        for (int i = 0; i < 5; i++) Write(storage, service, 6_000 + i, at.AddSeconds(i), "del slow {n}");
        await storage.FlushHotTierAsync();

        var was = LogDeletionEndpointMapper.PreviewTimeout;
        LogDeletionEndpointMapper.PreviewTimeout = TimeSpan.Zero;
        try
        {
            var late = await PostAsync(client, Preview, body);
            Assert.Equal(HttpStatusCode.GatewayTimeout, late.Status);
            Assert.Equal("The preview took longer than 0 minutes. Narrow the range or the filter.", late.Body.GetProperty("error").GetString());
        }
        finally { LogDeletionEndpointMapper.PreviewTimeout = was; }

        // Nothing is kept of it — no file held, no count in progress: the next one is counted.
        Assert.DoesNotContain(storage.Holds(), static hold => hold.Deletion is null);
        Assert.Equal(5, (await PreviewAsync(client, body)).GetProperty("events").GetInt64());
    }

    [Theory]
    [InlineData("viewer")]
    [InlineData("manager")]
    public async Task Only_an_administrator_previews_confirms_or_reads_the_history(string role)
    {
        var client = Client(role);
        var at = DateTimeOffset.UtcNow.AddHours(-1);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(Preview, Json(Body("@l = 'Error'", at, at.AddMinutes(1))))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(Deletions, Json("""{"preview":1,"events":1}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Deletions)).StatusCode);
    }

    [Fact]
    public async Task Nobody_signed_in_is_asked_to()
    {
        var client = Client(TestAuthHandler.AnonymousRole);
        var at = DateTimeOffset.UtcNow.AddHours(-1);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(Preview, Json(Body("@l = 'Error'", at, at.AddMinutes(1))))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(Deletions, Json("""{"preview":1,"events":1}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Deletions)).StatusCode);
    }

    [Theory]
    [InlineData("", "A deletion needs a filter: the events to remove are the ones it matches.")]
    [InlineData("   ", "A deletion needs a filter: the events to remove are the ones it matches.")]
    [InlineData("@t > '2026-12-12'", "A filter that compares the time cannot be used to delete events: the range says when.")]
    [InlineData("now() > 0", "A filter that compares the time cannot be used to delete events: the range says when.")]
    [InlineData("@tr in (select @tr where @l = 'Error')", "A filter with a subquery cannot be used to delete events: what it matches changes as events are removed.")]
    [InlineData("select count(*) group by @service", "A statement cannot be used to delete events: write the filter alone.")]
    public async Task A_filter_a_deletion_does_not_take_is_refused_with_its_reason(string filter, string reason)
    {
        var at = DateTimeOffset.UtcNow.AddHours(-1);

        var refused = await PostAsync(Client(), Preview, Body(filter, at, at.AddMinutes(1)));

        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Equal(reason, refused.Body.GetProperty("error").GetString());
        Assert.Equal("filter", refused.Body.GetProperty("field").GetString());
    }

    [Fact]
    public async Task A_filter_that_does_not_parse_and_a_body_without_one_are_refused()
    {
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var client = Client();

        var unparsed = await PostAsync(client, Preview, Body("@service = ", at, at.AddMinutes(1)));
        Assert.Equal(HttpStatusCode.BadRequest, unparsed.Status);
        Assert.Equal("filter", unparsed.Body.GetProperty("field").GetString());
        Assert.False(string.IsNullOrWhiteSpace(unparsed.Body.GetProperty("error").GetString()));

        var none = await PostAsync(client, Preview, JsonSerializer.Serialize(new { from = at, to = at.AddMinutes(1) }));
        Assert.Equal(HttpStatusCode.BadRequest, none.Status);
        Assert.Equal("A deletion needs a filter: the events to remove are the ones it matches.", none.Body.GetProperty("error").GetString());

        // As long as a saved query may be, and no longer.
        string longest = "@service = '" + new string('x', 8000 - "@service = ''".Length) + "'";
        Assert.Equal(8000, longest.Length);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, Preview, Body(longest, at, at.AddMinutes(1)))).Status);
        var tooLong = await PostAsync(client, Preview, Body(longest + " ", at, at.AddMinutes(1)));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.Status);
        Assert.Equal("A filter has at most 8000 characters.", tooLong.Body.GetProperty("error").GetString());
        Assert.Equal("filter", tooLong.Body.GetProperty("field").GetString());

        // A member the server does not know is not passed over: a misspelt "allStored" is not a range of two ends.
        var unknown = await client.PostAsync(Preview, Json("""{"filter":"@l = 'Error'","all":true}"""));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task A_range_is_its_two_ends_or_everything_stored()
    {
        var client = Client();
        var now = DateTimeOffset.UtcNow;
        async Task RefusedAsync(object body, string reason)
        {
            var refused = await PostAsync(client, Preview, JsonSerializer.Serialize(body));
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
            Assert.Equal(reason, refused.Body.GetProperty("error").GetString());
            Assert.Equal("range", refused.Body.GetProperty("field").GetString());
        }
        const string filter = "@service = 'svc-del-range'";

        await RefusedAsync(new { filter, from = now.AddHours(-1), to = now, allStored = true }, "A range is its two ends or everything stored, not both.");
        await RefusedAsync(new { filter, to = now, allStored = true }, "A range is its two ends or everything stored, not both.");
        await RefusedAsync(new { filter }, "A range needs both its ends, 'from' and 'to'.");
        await RefusedAsync(new { filter, from = now.AddHours(-1) }, "A range needs both its ends, 'from' and 'to'.");
        await RefusedAsync(new { filter, to = now, allStored = false }, "A range needs both its ends, 'from' and 'to'.");
        await RefusedAsync(new { filter, from = now, to = now.AddHours(-1) }, "'from' is later than 'to'.");
        await RefusedAsync(new { filter, from = now.AddHours(1), to = now.AddHours(2) }, "The range has not begun yet.");

        // An end past now is now: what has not arrived is not deleted ahead of time.
        var ahead = await PreviewAsync(client, JsonSerializer.Serialize(new { filter, from = now.AddHours(-1), to = now.AddDays(1) }));
        Assert.InRange(ahead.GetProperty("to").GetDateTimeOffset(), now, DateTimeOffset.UtcNow);
        Assert.Equal(0, ahead.GetProperty("events").GetInt64());
    }

    /// <summary>
    /// What a preview says of the files: the ones that hold a match — not every file of the range —
    /// their sizes added up, and the time to write that many again. Its sample is the newest four
    /// of all of them, whichever files they are in.
    /// </summary>
    [Fact]
    public async Task A_preview_counts_the_files_that_hold_a_match_their_size_and_the_time_to_write_them()
    {
        const string goes = "svc-del-files", other = "svc-del-files-other";
        LogLevel[] levels = [LogLevel.Debug, LogLevel.Information, LogLevel.Warning, LogLevel.Error];
        var client  = Client();
        var storage = Storage;
        var at   = DateTimeOffset.UtcNow.AddHours(-20);
        var from = at.AddMinutes(-5);
        var to   = at.AddMinutes(5);

        // A file a level: four that hold the service's events, each in its turn — and one, of another service, that holds none.
        for (int i = 0; i < 48; i++) Write(storage, goes, 20_000 + i, at.AddSeconds(i), "del files {n}", levels[i % levels.Length]);
        for (int i = 0; i < 10; i++) Write(storage, other, 20_100 + i, at.AddSeconds(i), "del files other {n}", LogLevel.Fatal);

        var preview = await PreviewAsync(client, Body($"@service = '{goes}'", from, to));

        Assert.Equal(48, preview.GetProperty("events").GetInt64());
        var inRange = storage.GetSegments(from, to);
        var held    = inRange.Where(storage.IsHeld).ToArray();
        Assert.Contains(inRange, static seg => seg.MinLevel == LogLevel.Fatal);
        Assert.Equal(levels, held.Select(static seg => seg.MinLevel).Distinct().Order());
        int files = preview.GetProperty("files").GetInt32();
        Assert.Equal(held.Length, files);
        Assert.Equal(held.Sum(static seg => seg.CompressedBytes), preview.GetProperty("bytes").GetInt64());
        // Half a second a file on top of its bytes at 8 MiB a second: these are small, so it is the files that count.
        Assert.InRange(files, 4, 15);
        Assert.Equal(files / 2, preview.GetProperty("seconds").GetInt64());
        // The newest four are in four files.
        Assert.Equal(["del-20047", "del-20046", "del-20045", "del-20044"],
                     preview.GetProperty("samples").EnumerateArray().Select(static s => s.GetProperty("props").GetProperty("word").GetString()));
    }

    [Fact]
    public async Task A_previews_chart_is_of_the_range_where_its_files_reach_past_both_ends()
    {
        const string service = "svc-del-chart";
        var client  = Client();
        var storage = Storage;
        var at   = DateTimeOffset.UtcNow.AddHours(-16);
        var from = at.AddMinutes(10);
        var to   = at.AddMinutes(20);

        // One file with events before the range, in it and after it.
        for (int i = 0; i < 30; i++) Write(storage, service, 21_000 + i, at.AddMinutes(i), "del chart {n}");

        var preview = await PreviewAsync(client, Body($"@service = '{service}'", from, to));

        Assert.Equal(11, preview.GetProperty("events").GetInt64());   // both ends are in the range
        Assert.Equal(from, preview.GetProperty("firstEvent").GetDateTimeOffset());
        Assert.Equal(to, preview.GetProperty("lastEvent").GetDateTimeOffset());
        Assert.Equal(from, preview.GetProperty("chartFrom").GetDateTimeOffset());
        long bucket = (to.UtcTicks - from.UtcTicks) / 60 + 1;
        Assert.Equal(bucket / (double)TimeSpan.TicksPerSecond, preview.GetProperty("bucketSeconds").GetDouble());
        long[] bars = [.. preview.GetProperty("counts").EnumerateArray().Select(static b => b.GetInt64())];
        Assert.Equal(11, bars.Sum());
        Assert.Equal((1, 1), (bars[0], bars[59]));
    }

    [Fact]
    public async Task Events_of_no_service_are_one_service_of_a_preview()
    {
        var client  = Client();
        var storage = Storage;
        var at = DateTimeOffset.UtcNow.AddHours(-12);

        for (int i = 0; i < 6; i++) Write(storage, "", 22_000 + i, at.AddSeconds(i), "del unnamed {n}");
        for (int i = 6; i < 10; i++) Write(storage, "svc-del-named", 22_000 + i, at.AddSeconds(i), "del unnamed {n}");

        var preview = await PreviewAsync(client, Body("n >= 22000 and n < 22010", at.AddMinutes(-1), at.AddMinutes(1)));

        Assert.Equal(10, preview.GetProperty("events").GetInt64());
        Assert.Equal(2, preview.GetProperty("services").GetInt32());
    }

    [Fact]
    public async Task A_preview_of_nothing_says_so_and_is_nothing_to_confirm()
    {
        var client = Client();
        var at = DateTimeOffset.UtcNow.AddHours(-50);

        var preview = await PreviewAsync(client, Body("@service = 'svc-del-nobody'", at, at.AddHours(1)));

        Assert.Equal(0, preview.GetProperty("events").GetInt64());
        Assert.Equal(0, preview.GetProperty("services").GetInt32());
        Assert.Equal(0, preview.GetProperty("files").GetInt32());
        Assert.Equal(0, preview.GetProperty("bytes").GetInt64());
        Assert.Equal(0, preview.GetProperty("seconds").GetInt64());
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("firstEvent").ValueKind);
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("lastEvent").ValueKind);
        Assert.Empty(preview.GetProperty("samples").EnumerateArray());
        Assert.Equal(60, preview.GetProperty("counts").GetArrayLength());
        // Nothing to confirm holds nothing, not even for the time a preview is kept.
        Assert.DoesNotContain(Storage.Holds(), static hold => hold.Deletion is null);

        var refused = await ConfirmAsync(client, preview.GetProperty("preview").GetInt64(), 0);
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Equal("The preview matched no events: there is nothing to delete.", refused.Body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_confirmation_names_the_last_preview()
    {
        const string service = "svc-del-last";
        var client  = Client();
        var storage = Storage;
        var at   = DateTimeOffset.UtcNow.AddHours(-44);
        var from = at.AddMinutes(-20);
        var to   = at.AddHours(1);
        for (int i = 0; i < 20; i++) Write(storage, service, 4_000 + i, at.AddSeconds(i), "del last {n}", i < 8 ? LogLevel.Warning : LogLevel.Information);

        // A preview nobody made.
        var unknown = await ConfirmAsync(client, 987_654_321, 20);
        Assert.Equal(HttpStatusCode.Conflict, unknown.Status);
        Assert.Equal("The preview is no longer kept. Preview again.", unknown.Body.GetProperty("error").GetString());

        // The one before the last.
        var first  = await PreviewAsync(client, Body($"@service = '{service}'", from, to));
        var second = await PreviewAsync(client, Body($"@service = '{service}' and @l = 'Warning'", from, to));
        Assert.Equal(20, first.GetProperty("events").GetInt64());
        Assert.Equal(8, second.GetProperty("events").GetInt64());
        Assert.NotEqual(first.GetProperty("preview").GetInt64(), second.GetProperty("preview").GetInt64());
        var stale = await ConfirmAsync(client, first.GetProperty("preview").GetInt64(), 20);
        Assert.Equal(HttpStatusCode.Conflict, stale.Status);
        Assert.Equal(20, await SearchAsync(client, from, to, $"@service = '{service}'"));

        // The last: what it showed is what goes, not what the one before did.
        var confirmed = await ConfirmAsync(client, second.GetProperty("preview").GetInt64(), 8);
        Assert.Equal(HttpStatusCode.OK, confirmed.Status);
        Assert.Equal($"@service = '{service}' and @l = 'Warning'", confirmed.Body.GetProperty("filter").GetString());
        Assert.Equal("done", (await EndedAsync(client, confirmed.Body.GetProperty("id").GetInt64())).GetProperty("state").GetString());
        Assert.Equal(12, await SearchAsync(client, from, to, $"@service = '{service}'"));
        Assert.Equal(0, await SearchAsync(client, from, to, $"@service = '{service}' and @l = 'Warning'"));

        // The history has it first: the newest.
        var newest = (await client.GetFromJsonAsync<JsonElement>(Deletions)).GetProperty("deletions")[0];
        Assert.Equal(confirmed.Body.GetProperty("id").GetInt64(), newest.GetProperty("id").GetInt64());
        Assert.Equal(8, newest.GetProperty("events").GetInt64());
    }
}
