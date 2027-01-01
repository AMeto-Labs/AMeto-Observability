using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Core;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Server;
using Ameto.Storage;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>GET /api/events/groups</c>: the events a filter matches, counted by message template — the
/// Groups view of the log list. Over the real engine in the real host, with the events taken in at
/// the door, where the journal that says which messages are new is told of them.
///
/// <para>WHAT IS HELD: a row is what a reader of every event would count for its template; the
/// rows are the largest groups, and what they leave out is summed; a message is new when the
/// journal first saw it inside the range, and only then; an answer its budget or its limits cut
/// says so and says from where it is whole; and everything that can be refused is refused with a
/// reason.</para>
/// </summary>
public sealed class EventGroupsEndpointTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static string Iso(DateTimeOffset t) => Uri.EscapeDataString(t.ToString("O"));

    private static string Url(DateTimeOffset from, DateTimeOffset to, string? filter = null, string? more = null)
    {
        var sb = new System.Text.StringBuilder("/api/events/groups?from=").Append(Iso(from)).Append("&to=").Append(Iso(to));
        if (filter is not null) sb.Append("&filter=").Append(Uri.EscapeDataString(filter));
        if (more is not null) sb.Append('&').Append(more);
        return sb.ToString();
    }

    /// <summary>An event as a client posts it: its service, when it has one, under the key the door reads it from.</summary>
    private static LogEvent Event(string template, DateTimeOffset at, LogLevel level = LogLevel.Information, string? service = null) => new()
    {
        Id              = new EventId(0, 0),
        Timestamp       = at,
        Level           = level,
        MessageTemplate = template,
        Properties      = service is null ? null : new Dictionary<string, object?> { [ClefFields.ServiceName] = service },
    };

    /// <summary>A whole second a little before now: what is written a few minutes either side of it is inside any range that ends now.</summary>
    private static DateTimeOffset Anchor()
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-30);
        return new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, TimeSpan.Zero);
    }

    private static long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();

    /// <summary>
    /// Error records of <paramref name="service"/> posted over OTLP as a .NET sender does with the
    /// formatted message on: the rendered text in the body, and the template — whose one hole is
    /// <c>{Id}</c> — beside it in <c>{OriginalFormat}</c>.
    /// </summary>
    private static async Task PostOtlpAsync(HttpClient client, string service, string template, params (int Id, DateTimeOffset At)[] records)
    {
        string Record((int Id, DateTimeOffset At) r) =>
            "{\"timeUnixNano\":\"" + (r.At.ToUnixTimeMilliseconds() * 1_000_000L) + "\",\"severityNumber\":17,"
          + "\"body\":{\"stringValue\":\"" + template.Replace("{Id}", r.Id.ToString()) + "\"},"
          + "\"attributes\":[{\"key\":\"Id\",\"value\":{\"intValue\":\"" + r.Id + "\"}},"
          + "{\"key\":\"{OriginalFormat}\",\"value\":{\"stringValue\":\"" + template + "\"}}]}";
        string body =
            "{\"resourceLogs\":[{\"resource\":{\"attributes\":[{\"key\":\"service.name\",\"value\":{\"stringValue\":\"" + service + "\"}}]},"
          + "\"scopeLogs\":[{\"logRecords\":[" + string.Join(",", records.Select(Record)) + "]}]}]}";
        using var response = await client.PostAsync("/v1/logs", new StringContent(body, System.Text.Encoding.UTF8, "application/json")).WaitAsync(Patience);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} — {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url).WaitAsync(Patience);
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} — {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private static Dictionary<string, JsonElement> Rows(JsonElement answer) =>
        answer.GetProperty("rows").EnumerateArray().ToDictionary(static r => r.GetProperty("template").GetString()!);

    private static string[] Templates(JsonElement answer) =>
        [.. answer.GetProperty("rows").EnumerateArray().Select(static r => r.GetProperty("template").GetString()!)];

    private static bool Has(JsonElement row, string name) => row.TryGetProperty(name, out _);

    /// <summary>
    /// Three templates around <paramref name="t0"/>, taken in at the door: forty "payment" events of
    /// two services, twelve "retry" warnings and errors, and three "breaker" errors — and, taken in
    /// first of all, one "payment" event of three days before.
    /// </summary>
    private static async Task SeedAsync(HttpClient client, StorageEngine engine, DateTimeOffset t0)
    {
        await engine.CatalogLoaded.WaitAsync(Patience);

        await TestHelpers.IngestAsync(client, Event("payment {Id} taken", t0.AddDays(-3), service: "payments-api"));

        var batch = new List<LogEvent>();
        for (int i = 0; i < 40; i++)
            batch.Add(Event("payment {Id} taken", t0.AddSeconds(i), service: i % 4 == 0 ? "gateway" : "payments-api"));
        for (int i = 0; i < 12; i++)
            batch.Add(Event("retry {Attempt} of {Id}", t0.AddSeconds(100 + i), i % 3 == 0 ? LogLevel.Error : LogLevel.Warning, "payments-api"));
        await TestHelpers.IngestAsync(client, [.. batch]);

        // Flushed, so that the rest of the answer is put together with rows of the hot tier.
        await engine.FlushHotTierAsync();
        batch.Clear();
        for (int i = 0; i < 3; i++)
            batch.Add(Event("breaker opened for {Upstream}", t0.AddSeconds(200 + i), LogLevel.Error));
        await TestHelpers.IngestAsync(client, [.. batch]);
    }

    // ── The answer ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_rows_are_the_templates_of_the_range_the_largest_first_with_what_the_journal_says_of_each()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<StorageEngine>();
        var t0 = Anchor();
        var started = DateTimeOffset.UtcNow;
        await SeedAsync(client, engine, t0);

        // Fifteen minutes less a tick: twenty-four bars of 37.5 s, and the first event at the first instant of the ninth.
        DateTimeOffset from = t0.AddMinutes(-5), to = t0.AddMinutes(10).AddTicks(-1);
        var answer = await GetAsync(client, Url(from, to));

        Assert.Equal(["payment {Id} taken", "retry {Attempt} of {Id}", "breaker opened for {Upstream}"], Templates(answer));
        Assert.Equal(55, answer.GetProperty("total").GetInt64());
        Assert.Equal(3, answer.GetProperty("groups").GetInt32());
        Assert.Equal(3, answer.GetProperty("allGroups").GetInt32());
        Assert.Equal(0, answer.GetProperty("moreGroups").GetInt32());
        Assert.Equal(0, answer.GetProperty("moreEvents").GetInt64());
        Assert.False(Has(answer, "otherEvents"));
        Assert.False(Has(answer, "partial"));
        Assert.Equal(Ms(from), answer.GetProperty("countedFrom").GetInt64());
        Assert.Equal(from, answer.GetProperty("from").GetDateTimeOffset());
        Assert.Equal(to, answer.GetProperty("to").GetDateTimeOffset());
        // The journal was made with this host, a moment ago.
        Assert.InRange(answer.GetProperty("trackedSince").GetInt64(), Ms(started.AddMinutes(-5)), Ms(DateTimeOffset.UtcNow));

        var rows = Rows(answer);

        // A template the journal first saw three days before the range: it is not new, and it says when.
        var payment = rows["payment {Id} taken"];
        Assert.Equal(40, payment.GetProperty("count").GetInt64());
        Assert.Equal("Information", payment.GetProperty("level").GetString());
        Assert.Equal(["payments-api", "gateway"], payment.GetProperty("services").EnumerateArray().Select(static s => s.GetString()));
        Assert.False(Has(payment, "moreServices"));
        Assert.False(Has(payment, "templateCut"));
        Assert.False(Has(payment, "isNew"));
        Assert.Equal(Ms(t0.AddDays(-3)), payment.GetProperty("firstSeen").GetInt64());
        Assert.Equal(Ms(t0.AddSeconds(39)), payment.GetProperty("lastSeen").GetInt64());

        // One first seen inside the range is new; its level is the one most of its events have.
        var retry = rows["retry {Attempt} of {Id}"];
        Assert.Equal(12, retry.GetProperty("count").GetInt64());
        Assert.Equal("Warning", retry.GetProperty("level").GetString());
        Assert.True(retry.GetProperty("isNew").GetBoolean());
        Assert.Equal(Ms(t0.AddSeconds(100)), retry.GetProperty("firstSeen").GetInt64());
        Assert.Equal(Ms(t0.AddSeconds(111)), retry.GetProperty("lastSeen").GetInt64());

        // An event with no service names none.
        var breaker = rows["breaker opened for {Upstream}"];
        Assert.Equal(3, breaker.GetProperty("count").GetInt64());
        Assert.Equal("Error", breaker.GetProperty("level").GetString());
        Assert.Empty(breaker.GetProperty("services").EnumerateArray());
        Assert.True(breaker.GetProperty("isNew").GetBoolean());

        // The trend is the range in twenty-four bars, the oldest first.
        foreach (var row in rows.Values)
        {
            long[] trend = [.. row.GetProperty("trend").EnumerateArray().Select(static n => n.GetInt64())];
            Assert.Equal(24, trend.Length);
            Assert.Equal(row.GetProperty("count").GetInt64(), trend.Sum());
        }
        long[] paid = [.. payment.GetProperty("trend").EnumerateArray().Select(static n => n.GetInt64())];
        Assert.Equal(38, paid[8]);   // seconds 0…37 of the forty
        Assert.Equal(0, paid[7]);
        Assert.Equal(2, paid[9]);
    }

    [Fact]
    public async Task A_filter_narrows_the_groups_as_it_narrows_the_list()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var t0 = Anchor();
        await SeedAsync(client, factory.Services.GetRequiredService<StorageEngine>(), t0);
        DateTimeOffset from = t0.AddMinutes(-5), to = t0.AddMinutes(10);

        var errors = await GetAsync(client, Url(from, to, "@l = 'Error'"));
        Assert.Equal(["retry {Attempt} of {Id}", "breaker opened for {Upstream}"], Templates(errors));
        Assert.Equal(7, errors.GetProperty("total").GetInt64());
        Assert.Equal(4, Rows(errors)["retry {Attempt} of {Id}"].GetProperty("count").GetInt64());
        Assert.Equal("Error", Rows(errors)["retry {Attempt} of {Id}"].GetProperty("level").GetString());

        var gateway = await GetAsync(client, Url(from, to, "@service = 'gateway'"));
        var only = Assert.Single(gateway.GetProperty("rows").EnumerateArray());
        Assert.Equal(10, only.GetProperty("count").GetInt64());
        Assert.Equal(["gateway"], only.GetProperty("services").EnumerateArray().Select(static s => s.GetString()));

        var none = await GetAsync(client, Url(from, to, "@mt = 'no such message'"));
        Assert.Empty(none.GetProperty("rows").EnumerateArray());
        Assert.Equal(0, none.GetProperty("total").GetInt64());
        Assert.Equal(0, none.GetProperty("groups").GetInt32());
    }

    [Fact]
    public async Task New_only_leaves_the_messages_first_seen_inside_the_range()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var t0 = Anchor();
        await SeedAsync(client, factory.Services.GetRequiredService<StorageEngine>(), t0);
        DateTimeOffset from = t0.AddMinutes(-5), to = t0.AddMinutes(10);

        var fresh = await GetAsync(client, Url(from, to, more: "newOnly=true"));
        Assert.Equal(["retry {Attempt} of {Id}", "breaker opened for {Upstream}"], Templates(fresh));
        Assert.Equal(2, fresh.GetProperty("groups").GetInt32());
        // The total is the range's, of every message: what a row's share is taken of. So is the number of groups.
        Assert.Equal(55, fresh.GetProperty("total").GetInt64());
        Assert.Equal(3, fresh.GetProperty("allGroups").GetInt32());
        Assert.All(fresh.GetProperty("rows").EnumerateArray(), static r => Assert.True(r.GetProperty("isNew").GetBoolean()));

        // A range that begins after a message was first seen does not call it new: here, after "retry" began.
        var later = await GetAsync(client, Url(t0.AddSeconds(105), to, more: "newOnly=true"));
        Assert.Equal(["breaker opened for {Upstream}"], Templates(later));
        // And one that ends before it was first seen has no event of it at all.
        var earlier = await GetAsync(client, Url(from, t0.AddSeconds(50), more: "newOnly=true"));
        Assert.Empty(earlier.GetProperty("rows").EnumerateArray());
        Assert.Equal(40, earlier.GetProperty("total").GetInt64());
        Assert.Equal(0, earlier.GetProperty("groups").GetInt32());
        Assert.Equal(1, earlier.GetProperty("allGroups").GetInt32());

        // The range's own first and last instants are inside it.
        var edge = await GetAsync(client, Url(t0.AddSeconds(100), t0.AddSeconds(200), more: "newOnly=true"));
        Assert.Equal(["retry {Attempt} of {Id}", "breaker opened for {Upstream}"], Templates(edge));
        Assert.Equal(1, Rows(edge)["breaker opened for {Upstream}"].GetProperty("count").GetInt64());
    }

    [Fact]
    public async Task The_rows_past_the_limit_are_summed()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var t0 = Anchor();
        await SeedAsync(client, factory.Services.GetRequiredService<StorageEngine>(), t0);
        DateTimeOffset from = t0.AddMinutes(-5), to = t0.AddMinutes(10);

        var one = await GetAsync(client, Url(from, to, more: "limit=1"));
        Assert.Equal(["payment {Id} taken"], Templates(one));
        Assert.Equal(3, one.GetProperty("groups").GetInt32());
        Assert.Equal(2, one.GetProperty("moreGroups").GetInt32());
        Assert.Equal(15, one.GetProperty("moreEvents").GetInt64());
        Assert.Equal(55, one.GetProperty("total").GetInt64());

        var two = await GetAsync(client, Url(from, to, more: "limit=2"));
        Assert.Equal(["payment {Id} taken", "retry {Attempt} of {Id}"], Templates(two));
        Assert.Equal(1, two.GetProperty("moreGroups").GetInt32());
        Assert.Equal(3, two.GetProperty("moreEvents").GetInt64());

        // A limit of nothing is a limit of one row, and one past the most is the most.
        Assert.Single(Templates(await GetAsync(client, Url(from, to, more: "limit=0"))));
        Assert.Single(Templates(await GetAsync(client, Url(from, to, more: "limit=-5"))));
        Assert.Equal(3, Templates(await GetAsync(client, Url(from, to, more: "limit=100000"))).Length);

        // Of the new ones alone, the rows left out are the new ones left out.
        var fresh = await GetAsync(client, Url(from, to, more: "newOnly=true&limit=1"));
        Assert.Equal(["retry {Attempt} of {Id}"], Templates(fresh));
        Assert.Equal(1, fresh.GetProperty("moreGroups").GetInt32());
        Assert.Equal(3, fresh.GetProperty("moreEvents").GetInt64());
    }

    [Fact]
    public async Task Groups_of_as_many_events_come_in_the_order_of_their_text()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<StorageEngine>();
        await engine.CatalogLoaded.WaitAsync(Patience);
        var t0 = Anchor();

        foreach (string template in new[] { "delta", "alpha", "charlie", "bravo" })
            await TestHelpers.IngestAsync(client, Event(template, t0), Event(template, t0.AddSeconds(1)));
        await TestHelpers.IngestAsync(client, Event("zulu", t0), Event("zulu", t0.AddSeconds(1)), Event("zulu", t0.AddSeconds(2)));

        var answer = await GetAsync(client, Url(t0.AddMinutes(-1), t0.AddMinutes(1)));
        Assert.Equal(["zulu", "alpha", "bravo", "charlie", "delta"], Templates(answer));
    }

    /// <summary>
    /// An event that did not come in at the door — written by the server itself, or there before the
    /// journal was — has a template the journal was not told of: first seen is the earliest event
    /// counted, and the message is not called new.
    /// </summary>
    [Fact]
    public async Task A_template_the_journal_does_not_hold_is_not_new()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<StorageEngine>();
        await engine.CatalogLoaded.WaitAsync(Patience);
        var t0 = Anchor();

        for (int i = 0; i < 5; i++)
            Assert.True(engine.TryWrite(new LogEventHeader
            {
                TimestampUtcTicks        = t0.AddSeconds(i).UtcTicks,
                Level                    = LogLevel.Information,
                MessageTemplatePoolIndex = engine.TemplatePool.Intern("written past the door"),
                ServiceNamePoolIndex     = -1,
            }, ReadOnlySpan<byte>.Empty, "written past the door"));

        var answer = await GetAsync(client, Url(t0.AddMinutes(-1), t0.AddMinutes(1)));
        var row = Assert.Single(answer.GetProperty("rows").EnumerateArray());
        Assert.Equal(5, row.GetProperty("count").GetInt64());
        Assert.False(Has(row, "isNew"));
        Assert.Equal(Ms(t0), row.GetProperty("firstSeen").GetInt64());
        Assert.Equal(Ms(t0.AddSeconds(4)), row.GetProperty("lastSeen").GetInt64());

        Assert.Empty((await GetAsync(client, Url(t0.AddMinutes(-1), t0.AddMinutes(1), more: "newOnly=true"))).GetProperty("rows").EnumerateArray());
    }

    [Fact]
    public async Task The_journal_is_on_disk_when_the_store_closes_and_is_read_by_the_next_one()
    {
        string dir;
        long firstSeen;
        var t0 = Anchor();
        using (var factory = new AmetoWebAppFactory())
        {
            var client = factory.CreateClient();
            var engine = factory.Services.GetRequiredService<StorageEngine>();
            await engine.CatalogLoaded.WaitAsync(Patience);
            await TestHelpers.IngestAsync(client, Event("kept across a restart", t0));

            Assert.True(engine.Templates.TryGetFirstSeen(TemplateJournal.KeyOf("kept across a restart".AsSpan()), out firstSeen));
            Assert.Equal(t0.UtcTicks, firstSeen);

            dir = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ServerOptions>>().Value.DataDirectory;
            await engine.DisposeAsync();
            Assert.True(File.Exists(Path.Combine(dir, TemplateJournal.FileName)));

            // What the next store would read: the same template, first seen then.
            var reopened = TemplateJournal.Open(dir);
            Assert.True(reopened.TryGetFirstSeen(TemplateJournal.KeyOf("kept across a restart".AsSpan()), out long again));
            Assert.Equal(firstSeen, again);
            Assert.Equal(engine.Templates.TrackedSince, reopened.TrackedSince);
        }
    }

    // ── What is refused ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("filter=%40l+%3D", "Invalid filter")]
    [InlineData("filter=select+count(*)+group+by+%40l", "This is an aggregation")]
    [InlineData("from=yesterday", "from")]
    [InlineData("to=never", "to")]
    public async Task A_request_that_cannot_be_answered_is_refused_with_its_reason(string query, string reason)
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/events/groups?" + query).WaitAsync(Patience);
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode} — {body}");
        Assert.Contains(reason, JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_range_that_begins_after_it_ends_is_refused()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var t0 = Anchor();

        using var response = await client.GetAsync(Url(t0, t0.AddTicks(-1))).WaitAsync(Patience);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        // One instant is a range.
        Assert.Equal(0, (await GetAsync(client, Url(t0, t0))).GetProperty("total").GetInt64());
    }

    /// <summary>
    /// The pool takes a service's first 256 texts at once and a later one at its second sight: the
    /// first event of a message that is new — the only one, of a message that comes once — is
    /// stored with its own text. The journal is told of it all the same.
    /// </summary>
    /// <param name="otlp">The first sight comes over OTLP; else as a posted event.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_message_the_pool_turned_away_at_its_first_sight_is_new_all_the_same(bool otlp)
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<StorageEngine>();
        await engine.CatalogLoaded.WaitAsync(Patience);
        var t0 = Anchor();

        // The service's first 256, three days ago, in requests none of which is past its own share of new texts.
        for (int request = 0; request < 4; request++)
            await TestHelpers.IngestAsync(client,
                [.. Enumerable.Range(request * 64, 64).Select(i => Event($"filler {i} of {{Id}}", t0.AddDays(-3).AddSeconds(i), service: "billing"))]);

        if (otlp) await PostOtlpAsync(client, "billing", "ledger {Id} corrupt", (7, t0));
        else      await TestHelpers.IngestAsync(client, Event("ledger {Id} corrupt", t0, LogLevel.Error, "billing"));
        Assert.False(engine.TemplatePool.TryGet("ledger {Id} corrupt", out _, out _), "the pool took the text at its first sight: nothing is staged");

        var answer = await GetAsync(client, Url(t0.AddMinutes(-5), t0.AddMinutes(5), more: "newOnly=true"));
        var row = Assert.Single(answer.GetProperty("rows").EnumerateArray());
        Assert.Equal("ledger {Id} corrupt", row.GetProperty("template").GetString());
        Assert.True(row.GetProperty("isNew").GetBoolean());
        Assert.Equal(Ms(t0), row.GetProperty("firstSeen").GetInt64());

        // Its second sight is the pool's, and the first is still when it was first seen.
        await TestHelpers.IngestAsync(client, Event("ledger {Id} corrupt", t0.AddHours(-20).AddMinutes(-10), LogLevel.Error, "billing"));
        await TestHelpers.IngestAsync(client, Event("ledger {Id} corrupt", t0.AddMinutes(1), LogLevel.Error, "billing"));
        Assert.True(engine.TemplatePool.TryGet("ledger {Id} corrupt", out _, out _));
        row = Assert.Single((await GetAsync(client, Url(t0.AddMinutes(-5), t0.AddMinutes(5)))).GetProperty("rows").EnumerateArray());
        Assert.Equal(2, row.GetProperty("count").GetInt64());
        // The journal was told of an event dated before the range: the message is not new in it.
        Assert.False(Has(row, "isNew"));
        Assert.Equal(Ms(t0.AddHours(-20).AddMinutes(-10)), row.GetProperty("firstSeen").GetInt64());
    }

    /// <summary>The same journal is told at the door of OTLP, where a record's template is its <c>{OriginalFormat}</c>.</summary>
    [Fact]
    public async Task A_message_that_came_over_OTLP_is_counted_under_its_template_and_is_new()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<StorageEngine>();
        await engine.CatalogLoaded.WaitAsync(Patience);
        var t0 = Anchor();

        await PostOtlpAsync(client, "ledger", "ledger {Id} closed", (7, t0), (8, t0.AddSeconds(1)));

        var answer = await GetAsync(client, Url(t0.AddMinutes(-5), t0.AddMinutes(5), more: "newOnly=true"));
        var row = Assert.Single(answer.GetProperty("rows").EnumerateArray());
        Assert.Equal("ledger {Id} closed", row.GetProperty("template").GetString());
        Assert.Equal(2, row.GetProperty("count").GetInt64());
        Assert.Equal("Error", row.GetProperty("level").GetString());
        Assert.Equal(["ledger"], row.GetProperty("services").EnumerateArray().Select(static x => x.GetString()));
        Assert.True(row.GetProperty("isNew").GetBoolean());
        Assert.Equal(Ms(t0), row.GetProperty("firstSeen").GetInt64());
    }

    [Fact]
    public async Task With_no_range_the_answer_is_of_the_last_day()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<StorageEngine>();
        await engine.CatalogLoaded.WaitAsync(Patience);
        var now = DateTimeOffset.UtcNow;
        await TestHelpers.IngestAsync(client,
            Event("two days ago", now.AddDays(-2)), Event("an hour ago", now.AddHours(-1)), Event("an hour ago", now.AddHours(-2)));

        var answer = await GetAsync(client, "/api/events/groups");
        Assert.Equal(["an hour ago"], Templates(answer));
        Assert.Equal(2, answer.GetProperty("total").GetInt64());
        var span = answer.GetProperty("to").GetDateTimeOffset() - answer.GetProperty("from").GetDateTimeOffset();
        Assert.Equal(TimeSpan.FromDays(1), span);

        // The day before an end, where the calendar has one: its first day is a range like any other.
        var first = await GetAsync(client, "/api/events/groups?to=0001-01-01T12:00:00Z");
        Assert.Equal(DateTimeOffset.MinValue, first.GetProperty("from").GetDateTimeOffset());
        Assert.Equal(0, first.GetProperty("total").GetInt64());
        var second = await GetAsync(client, "/api/events/groups?to=0001-01-02T00:00:00Z");
        Assert.Equal(DateTimeOffset.MinValue, second.GetProperty("from").GetDateTimeOffset());
    }

    /// <summary>One search slot, and a queue wait short enough for a refusal to come back within the test.</summary>
    private sealed class OneSlotFactory : AmetoWebAppFactory
    {
        protected override QueryOptions ConfiguredQuery => new() { MaxConcurrent = 1, QueueWait = TimeSpan.FromMilliseconds(150) };
    }

    [Fact]
    public async Task The_groups_take_a_search_slot_and_give_it_back()
    {
        using var factory = new OneSlotFactory();
        var client = factory.CreateClient();
        var t0 = Anchor();
        await SeedAsync(client, factory.Services.GetRequiredService<StorageEngine>(), t0);
        string url = Url(t0.AddMinutes(-5), t0.AddMinutes(10));

        var guard = factory.Services.GetRequiredService<QueryGuard>();
        var held  = await guard.TryEnterAsync(default, out _);
        Assert.NotNull(held);
        try
        {
            using var refused = await client.GetAsync(url).WaitAsync(Patience);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Contains("Too many searches", await refused.Content.ReadAsStringAsync());
        }
        finally { held.Value.Dispose(); }

        // The slot back, the groups are answered — twice: the first gave its own back.
        for (int round = 0; round < 2; round++)
            Assert.Equal(55, (await GetAsync(client, url)).GetProperty("total").GetInt64());
    }

    [Fact]
    public async Task A_closed_log_store_is_refused()
    {
        using var factory = new AmetoWebAppFactory();
        var client  = factory.CreateClient();
        var storage = factory.Services.GetRequiredService<StorageEngine>();
        var t0 = Anchor();
        await SeedAsync(client, storage, t0);

        await storage.DisposeAsync();   // the store closes; the host is not stopping

        using var closed = await client.GetAsync(Url(t0.AddMinutes(-5), t0.AddMinutes(10))).WaitAsync(Patience);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, closed.StatusCode);
        Assert.Contains("log store has shut down", await closed.Content.ReadAsStringAsync());
    }

    // ── An answer its budget stops ────────────────────────────────────────────────────

    private sealed class StallingFactory(EventCountsStreamTests.StallingScan scan) : AmetoWebAppFactory
    {
        // Long enough that the bars answered whole are all in before it fires: they are loops over
        // memory. Short enough to wait out in a test.
        protected override QueryOptions ConfiguredQuery => new() { Timeout = TimeSpan.FromSeconds(3) };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services => services.AddSingleton<IQueryExecutor>(scan));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_answer_its_budget_stops_is_the_bars_read_whole_and_says_from_where(bool throws)
    {
        // Five bars are answered — an Error event at each whole minute — and the sixth reads on until the budget ends.
        var scan = new EventCountsStreamTests.StallingScan { Whole = 5, Throws = throws };
        using var factory = new StallingFactory(scan);
        var client = factory.CreateClient();

        // Four hours on whole minutes: ten minutes a bar, less the range's last tick.
        var to   = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var from = to.AddHours(-4);
        var answer = await GetAsync(client, Url(from, to.AddTicks(-1)));

        Assert.Equal(6, scan.Asked);
        Assert.Equal("The count exceeded its 3s budget — narrow the time range or the filter.", answer.GetProperty("partial").GetString());
        Assert.Equal(Ms(to.AddMinutes(-50)), answer.GetProperty("countedFrom").GetInt64());

        // Ten events a bar in five bars, and not the one the sixth had read.
        var row = Assert.Single(answer.GetProperty("rows").EnumerateArray());
        Assert.Equal("scripted", row.GetProperty("template").GetString());
        Assert.Equal(50, row.GetProperty("count").GetInt64());
        Assert.Equal(50, answer.GetProperty("total").GetInt64());
        long[] trend = [.. row.GetProperty("trend").EnumerateArray().Select(static n => n.GetInt64())];
        Assert.Equal([.. Enumerable.Repeat(0L, 19), .. Enumerable.Repeat(10L, 5)], trend);
        Assert.Equal(Ms(to.AddMinutes(-50)), row.GetProperty("firstSeen").GetInt64());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_budget_that_ends_before_one_bar_is_read_is_the_timeout_of_any_query(bool throws)
    {
        var scan = new EventCountsStreamTests.StallingScan { Whole = 0, Throws = throws };
        using var factory = new StallingFactory(scan);
        var client = factory.CreateClient();

        var to = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        using var response = await client.GetAsync(Url(to.AddHours(-4), to)).WaitAsync(Patience);

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Contains("exceeded its 3s budget", await response.Content.ReadAsStringAsync());
        Assert.Equal(1, scan.Asked);
    }

    // ── How a run ends, said of runs a host cannot be made to have ────────────────────

    /// <summary><paramref name="templates"/> templates in turn, an event a second from the range's start.</summary>
    private sealed class Scripted(int events, int templates) : IQueryExecutor
    {
        public async IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            for (int i = 0; i < events; i++)
            {
                var at = Origin.AddSeconds(i);
                if (at < request.FromUtc || at > request.ToUtc) continue;
                ct.ThrowIfCancellationRequested();
                yield return new LogEvent
                {
                    Id = new EventId(0u, (uint)i), Timestamp = at, Level = LogLevel.Information, MessageTemplate = "template " + i % templates,
                };
            }
        }
    }

    private static readonly DateTimeOffset Origin = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private static async Task<LogGroupScan> RunAsync(IQueryExecutor executor, int events, CancellationToken ct = default,
        int maxGroups = LogGroupScan.MaxGroups, long maxScanned = LogGroupScan.MaxScanned, long stateBudget = LogGroupScan.MaxStateBytes)
    {
        var scan = new LogGroupScan(executor, null, CompiledFilter.Compile(null), Origin, Origin.AddSeconds(events - 1),
            LogGroupScan.DefaultBars, maxGroups, maxScanned, stateBudget);
        await scan.RunAsync(ct);
        return scan;
    }

    [Fact]
    public async Task A_whole_answer_has_no_reason_and_one_that_lacks_groups_says_which_limit()
    {
        var budget = TimeSpan.FromSeconds(30);

        var whole = await RunAsync(new Scripted(240, 6), 240);
        Assert.Equal(EventGroupsEndpointMapper.GroupsEnding.Answer, EventGroupsEndpointMapper.EndingOf(whole, timedOut: false, budget, out string? partial));
        Assert.Null(partial);
        // Whole is whole whether or not the budget ended as the last bar did.
        Assert.Equal(EventGroupsEndpointMapper.GroupsEnding.Answer, EventGroupsEndpointMapper.EndingOf(whole, timedOut: true, budget, out partial));
        Assert.Null(partial);

        var manyGroups = await RunAsync(new Scripted(240, 6), 240, maxGroups: 4);
        Assert.Equal(EventGroupsEndpointMapper.GroupsEnding.Answer, EventGroupsEndpointMapper.EndingOf(manyGroups, false, budget, out partial));
        Assert.Equal("More than 10,000 distinct messages — the rest are counted together.", partial);

        var muchText = await RunAsync(new Scripted(240, 6), 240, stateBudget: 2000);
        Assert.Equal(EventGroupsEndpointMapper.GroupsEnding.Answer, EventGroupsEndpointMapper.EndingOf(muchText, false, budget, out partial));
        Assert.Equal("The messages take more than 16 MB — the rest are counted together.", partial);
    }

    /// <summary>An answer that lacks groups, and whose filter ran out of time on an event as well, says both.</summary>
    [Fact]
    public async Task An_answer_that_lacks_groups_says_too_that_a_pattern_ran_out_of_time()
    {
        const string Text = "regexMatch(@mt, '^(?=a)(a+)+$')";
        var filter = CompiledFilter.Compile(Text);
        Assert.False(filter.Matches(new LogEvent
        {
            Id = new EventId(0u, 1u), Timestamp = Origin, Level = LogLevel.Information, MessageTemplate = new string('a', 40) + "!",
        }));
        var scan = new LogGroupScan(new Scripted(240, 6), Text, filter, Origin, Origin.AddSeconds(239), LogGroupScan.DefaultBars, maxGroups: 4);
        await scan.RunAsync(default);

        EventGroupsEndpointMapper.EndingOf(scan, timedOut: false, TimeSpan.FromSeconds(30), out string? partial);
        Assert.Equal("More than 10,000 distinct messages — the rest are counted together. A pattern ran out of time on some values.", partial);
    }

    [Fact]
    public async Task An_answer_that_stopped_before_the_ranges_start_says_why_or_is_no_answer()
    {
        var budget = TimeSpan.FromSeconds(30);

        // The limit of events: an answer, whoever is or is not there to read it.
        var manyEvents = await RunAsync(new Scripted(240, 6), 240, maxScanned: 25);
        Assert.True(manyEvents.HitScanLimit);
        Assert.Equal(21, manyEvents.CountedFromBar);
        Assert.Equal(EventGroupsEndpointMapper.GroupsEnding.Answer, EventGroupsEndpointMapper.EndingOf(manyEvents, timedOut: false, budget, out string? partial));
        Assert.Equal("More than 2,000,000 events matched — narrow the time range or the filter.", partial);

        // Stopped with bars read: an answer when the budget ended, nobody's when the caller left.
        using var cut = new CancellationTokenSource();
        var stopped = await RunAsync(new CancelsAfter(new Scripted(240, 6), 3, cut), 240, cut.Token);
        Assert.Equal(21, stopped.CountedFromBar);
        Assert.Equal(EventGroupsEndpointMapper.GroupsEnding.Answer, EventGroupsEndpointMapper.EndingOf(stopped, timedOut: true, budget, out partial));
        Assert.Equal("The count exceeded its 30s budget — narrow the time range or the filter.", partial);
        Assert.Equal(EventGroupsEndpointMapper.GroupsEnding.ClientLeft, EventGroupsEndpointMapper.EndingOf(stopped, timedOut: false, budget, out partial));
        Assert.Null(partial);

        // Stopped with none: the timeout of any query, or nobody's.
        using var ended = new CancellationTokenSource();
        ended.Cancel();
        var nothing = await RunAsync(new Scripted(240, 6), 240, ended.Token);
        Assert.Equal(nothing.Bars, nothing.CountedFromBar);
        Assert.Equal(EventGroupsEndpointMapper.GroupsEnding.TimedOut, EventGroupsEndpointMapper.EndingOf(nothing, timedOut: true, budget, out partial));
        Assert.Null(partial);
        Assert.Equal(EventGroupsEndpointMapper.GroupsEnding.ClientLeft, EventGroupsEndpointMapper.EndingOf(nothing, timedOut: false, budget, out partial));
        Assert.Null(partial);
    }

    /// <summary>Answers <paramref name="whole"/> reads and cancels at the start of the next.</summary>
    private sealed class CancelsAfter(IQueryExecutor inner, int whole, CancellationTokenSource cut) : IQueryExecutor
    {
        private int _asked;

        public async IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (_asked++ == whole) { cut.Cancel(); yield break; }
            await foreach (var ev in inner.ExecuteAsync(request, CancellationToken.None)) yield return ev;
        }
    }

    [Fact]
    public async Task The_events_of_the_templates_an_answer_does_not_keep_apart_are_in_it_as_one_number()
    {
        var scan = await RunAsync(new Scripted(240, 6), 240, maxGroups: 4);
        var journal = TemplateJournal.InMemory();

        var answer = EventGroupsEndpointMapper.Answer(scan, journal, Origin, Origin.AddSeconds(239), limit: 3, newOnly: false, partial: "why");

        Assert.Equal(240, answer.Total);
        Assert.Equal(4, answer.Groups);
        Assert.Equal(4, answer.AllGroups);
        Assert.Equal(3, answer.Rows.Length);
        Assert.Equal(1, answer.MoreGroups);
        Assert.Equal(40, answer.MoreEvents);
        Assert.Equal(80, answer.OtherEvents);
        Assert.Equal("why", answer.Partial);
        Assert.Equal(journal.TrackedSince.ToUnixTimeMilliseconds(), answer.TrackedSince);
        Assert.Equal(Origin.ToUnixTimeMilliseconds(), answer.CountedFrom);
    }

    [Fact]
    public async Task First_seen_is_the_earlier_of_what_the_journal_was_told_and_what_was_counted()
    {
        var scan    = await RunAsync(new Scripted(240, 2), 240);
        var journal = TemplateJournal.InMemory();
        // Of "template 0" the journal was told later than its first event here; of "template 1", a day earlier.
        journal.Note(TemplateJournal.KeyOf("template 0".AsSpan()), Origin.AddSeconds(100).UtcTicks);
        journal.Note(TemplateJournal.KeyOf("template 1".AsSpan()), Origin.AddDays(-1).UtcTicks);

        var answer = EventGroupsEndpointMapper.Answer(scan, journal, Origin, Origin.AddSeconds(239), limit: 10, newOnly: false, partial: null);
        var rows   = answer.Rows.ToDictionary(static r => r.Template);

        Assert.Equal(Origin.ToUnixTimeMilliseconds(), rows["template 0"].FirstSeen);
        Assert.True(rows["template 0"].IsNew);
        Assert.Equal(Origin.AddDays(-1).ToUnixTimeMilliseconds(), rows["template 1"].FirstSeen);
        Assert.Null(rows["template 1"].IsNew);
        Assert.Null(answer.OtherEvents);
        Assert.Null(answer.Partial);
    }
}
