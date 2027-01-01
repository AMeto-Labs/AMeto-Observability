using System.Buffers;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Core;
using Ameto.Server;
using Ameto.Storage;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>/api/storage-limit</c>: only an administrator reads the limit and what the disk holds, and
/// only they set it, since a smaller limit removes stored events for good; a size no limit can
/// have, or a reserve the disk cannot hold, is refused whole with the field's name.
/// <c>/api/storage-limit/plan</c> tells an administrator what a limit would remove, in the same
/// refusals, and neither saves the limit nor removes a file.
/// </summary>
public sealed class StorageLimitEndpointTests : IClassFixture<AmetoWebAppFactory>
{
    private readonly AmetoWebAppFactory _factory;
    public StorageLimitEndpointTests(AmetoWebAppFactory factory) => _factory = factory;

    private HttpClient ClientAs(string role)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, role);
        return client;
    }

    /// <summary>A size nothing here comes near: a limit that is on and removes nothing.</summary>
    private const long Roomy = 1L << 50;

    [Fact]
    public async Task The_limit_is_read_with_a_disk_bar_that_adds_up()
    {
        var status = await ClientAs("admin").GetFromJsonAsync<JsonElement>("/api/storage-limit");

        Assert.True(status.GetProperty("maxLogBytes").GetInt64() >= 0);
        Assert.True(status.GetProperty("logBytes").GetInt64() >= 0);
        Assert.Equal(JsonValueKind.Array, status.GetProperty("shortened").ValueKind);

        var disk  = status.GetProperty("disk");
        string dataDirectory = _factory.Services.GetRequiredService<ServerOptions>().DataDirectory;
        Assert.Equal(Path.GetFullPath(dataDirectory), disk.GetProperty("path").GetString());
        long total = disk.GetProperty("totalBytes").GetInt64(), free = disk.GetProperty("freeBytes").GetInt64();
        Assert.True(total > 0, "the disk's size is not known");
        Assert.InRange(free, 0, total);
        Assert.Equal(status.GetProperty("logBytes").GetInt64(), disk.GetProperty("logsBytes").GetInt64());
        Assert.Equal(total,
            disk.GetProperty("logsBytes").GetInt64() + disk.GetProperty("tracesBytes").GetInt64() + disk.GetProperty("metricsBytes").GetInt64()
            + disk.GetProperty("databaseBytes").GetInt64() + disk.GetProperty("otherBytes").GetInt64() + free);

        // "Other" is what is left, so the sum holds whatever the parts say: each part is its own measure.
        var diagnostics = await ClientAs("admin").GetFromJsonAsync<JsonElement>("/api/diagnostics");
        Assert.Equal(_factory.Services.GetRequiredService<StorageEngine>().MeasureLogDisk().Total, disk.GetProperty("logsBytes").GetInt64());
        Assert.Equal(diagnostics.GetProperty("tracesStorageBytes").GetInt64(), disk.GetProperty("tracesBytes").GetInt64());
        Assert.Equal(diagnostics.GetProperty("metricsStorageBytes").GetInt64(), disk.GetProperty("metricsBytes").GetInt64());
        Assert.True(disk.GetProperty("databaseBytes").GetInt64() > 0, "the database is on the disk and takes nothing of it");
    }

    [Fact]
    public async Task The_damaged_files_set_aside_are_said_apart_from_the_logs_they_are_counted_in()
    {
        string aside = Path.Combine(_factory.Services.GetRequiredService<ServerOptions>().DataDirectory, "segments", "0-998-1-2.seg.corrupt");
        long before = (await ClientAs("admin").GetFromJsonAsync<JsonElement>("/api/storage-limit")).GetProperty("logBytes").GetInt64();
        await File.WriteAllBytesAsync(aside, new byte[3000]);
        try
        {
            var status = await ClientAs("admin").GetFromJsonAsync<JsonElement>("/api/storage-limit");

            Assert.Equal(3000, status.GetProperty("quarantinedBytes").GetInt64());
            Assert.Equal(before + 3000, status.GetProperty("logBytes").GetInt64());
        }
        finally { File.Delete(aside); }
    }

    [Fact]
    public async Task What_could_not_be_kept_is_answered_with_what_the_disk_owes_until_the_limit_is_changed()
    {
        var admin = ClientAs("admin");
        var store = _factory.Services.GetRequiredService<StorageLimitStore>();
        try
        {
            await admin.PutAsJsonAsync("/api/storage-limit", new { enabled = true, maxLogBytes = Roomy, minFreeBytes = 4096 });
            var at = new DateTimeOffset(2026, 12, 13, 2, 0, 0, TimeSpan.Zero);
            store.Apply(new StorageLimitRun(
                at, true, 1000, 500, 0, 0, new long[StorageLimitState.Levels], new StorageLimitUnkept(at, false, 231, 40, false, 5_000)));

            var unkept = (await ClientAs("admin").GetFromJsonAsync<JsonElement>("/api/storage-limit")).GetProperty("unkept");
            Assert.Equal(at, unkept.GetProperty("at").GetDateTimeOffset());
            Assert.False(unkept.GetProperty("size").GetBoolean());
            Assert.Equal(231, unkept.GetProperty("leftLogBytes").GetInt64());
            Assert.Equal(40, unkept.GetProperty("freeBytes").GetInt64());
            Assert.False(unkept.GetProperty("onlyLastDay").GetBoolean());
            Assert.Equal(5_000, unkept.GetProperty("unfreedBytes").GetInt64());

            // Another reserve has not been tried: the answer to the save no longer says that it cannot be kept.
            var resp = await admin.PutAsJsonAsync("/api/storage-limit", new { enabled = true, maxLogBytes = Roomy, minFreeBytes = 8192 });
            var saved = await resp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(JsonValueKind.Null, saved.GetProperty("unkept").ValueKind);
        }
        finally
        {
            await admin.PutAsJsonAsync("/api/storage-limit", new { enabled = false, maxLogBytes = 0, minFreeBytes = 0 });
        }
    }

    [Theory]
    [InlineData("viewer")]
    [InlineData("manager")]
    public async Task Only_an_administrator_reads_the_limit_or_sets_it(string role)
    {
        var read = await ClientAs(role).GetAsync("/api/storage-limit");
        var set  = await ClientAs(role).PutAsJsonAsync("/api/storage-limit",
            new { enabled = true, maxLogBytes = Roomy, minFreeBytes = 0 });

        Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, set.StatusCode);
    }

    [Fact]
    public async Task A_saved_limit_is_answered_and_read_back()
    {
        var admin = ClientAs("admin");
        try
        {
            var resp = await admin.PutAsJsonAsync("/api/storage-limit", new { enabled = true, maxLogBytes = Roomy, minFreeBytes = 4096 });

            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var saved = await resp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(saved.GetProperty("enabled").GetBoolean());
            Assert.Equal(Roomy, saved.GetProperty("maxLogBytes").GetInt64());
            Assert.Equal(4096, saved.GetProperty("minFreeBytes").GetInt64());
            Assert.Equal(JsonValueKind.Null, saved.GetProperty("lastRemoval").ValueKind);
            Assert.Equal(JsonValueKind.Null, saved.GetProperty("unkept").ValueKind);

            var read = await ClientAs("admin").GetFromJsonAsync<JsonElement>("/api/storage-limit");
            Assert.True(read.GetProperty("enabled").GetBoolean());
            Assert.Equal(Roomy, read.GetProperty("maxLogBytes").GetInt64());
            Assert.Equal(4096, read.GetProperty("minFreeBytes").GetInt64());
        }
        finally
        {
            await admin.PutAsJsonAsync("/api/storage-limit", new { enabled = false, maxLogBytes = 0, minFreeBytes = 0 });
        }
    }

    [Theory]
    [InlineData(true, -1L, 0L, "maxLogBytes", "between 0 and")]
    [InlineData(true, 1000L, 0L, "maxLogBytes", "at least 1048576 bytes while the limit is on")]
    [InlineData(true, (1L << 50) + 1, 0L, "maxLogBytes", "between 0 and")]
    [InlineData(false, 0L, -5L, "minFreeBytes", "between 0 and")]
    public async Task A_size_no_limit_can_have_is_refused_and_the_field_named(bool enabled, long max, long minFree, string field, string says)
    {
        var admin  = ClientAs("admin");
        var before = Settings(await admin.GetFromJsonAsync<JsonElement>("/api/storage-limit"));

        var resp = await admin.PutAsJsonAsync("/api/storage-limit", new { enabled, maxLogBytes = max, minFreeBytes = minFree });

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var problem = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(field, problem.GetProperty("field").GetString());
        Assert.Contains(says, problem.GetProperty("error").GetString());
        Assert.Equal(before, Settings(await admin.GetFromJsonAsync<JsonElement>("/api/storage-limit")));
    }

    [Fact]
    public async Task A_reserve_as_large_as_the_disk_is_refused()
    {
        var admin  = ClientAs("admin");
        var status = await admin.GetFromJsonAsync<JsonElement>("/api/storage-limit");
        long total = status.GetProperty("disk").GetProperty("totalBytes").GetInt64();
        var before = Settings(status);

        var resp = await admin.PutAsJsonAsync("/api/storage-limit", new { enabled = true, maxLogBytes = Roomy, minFreeBytes = total });

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var problem = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("minFreeBytes", problem.GetProperty("field").GetString());
        Assert.Contains("less than the size of the disk", problem.GetProperty("error").GetString());
        Assert.Equal(before, Settings(await admin.GetFromJsonAsync<JsonElement>("/api/storage-limit")));

        // Kept for later while the limit is off: nothing is removed for a reserve that is not applied.
        try
        {
            var off = await admin.PutAsJsonAsync("/api/storage-limit", new { enabled = false, maxLogBytes = Roomy, minFreeBytes = total });
            Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        }
        finally
        {
            await admin.PutAsJsonAsync("/api/storage-limit", new { enabled = false, maxLogBytes = 0, minFreeBytes = 0 });
        }
    }

    private static (bool, long, long) Settings(JsonElement status) =>
        (status.GetProperty("enabled").GetBoolean(), status.GetProperty("maxLogBytes").GetInt64(), status.GetProperty("minFreeBytes").GetInt64());

    // ── What a limit would remove, asked before it is saved ──────────────────

    private static Task<HttpResponseMessage> PlanAsync(HttpClient client, bool enabled, long max, long minFree) =>
        client.PostAsJsonAsync("/api/storage-limit/plan", new { enabled, maxLogBytes = max, minFreeBytes = minFree });

    /// <summary>
    /// A server that has just started lists its files one by one. A count over the ones listed so
    /// far would answer "nothing more goes" for a limit the whole list is over — and the page would
    /// save it unasked. So the count is refused until the list is whole; a limit the save refuses
    /// is still refused in the save's words first.
    /// </summary>
    [Fact]
    public async Task What_a_limit_would_remove_is_not_counted_while_the_server_is_still_reading_its_files_after_a_start()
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

            var early = await PlanAsync(client, enabled: true, max: 1L << 30, minFree: 0);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, early.StatusCode);
            Assert.Equal("The server is still reading its log files after a start. Try again in a moment.",
                (await early.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());

            var refused = await PlanAsync(client, enabled: true, max: 10, minFree: 0);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
        finally { scan.SetResult(); }

        // And once the list is whole the same question is answered.
        await storage.CatalogLoaded.WaitAsync(TimeSpan.FromSeconds(30));
        var later = await PlanAsync(client, enabled: true, max: 1L << 30, minFree: 0);
        Assert.Equal(HttpStatusCode.OK, later.StatusCode);
    }

    /// <summary>
    /// The newest event of a file of an older format is what its header says, unchecked. A header
    /// that names a moment no date holds does not refuse the count: the date is the nearest there is.
    /// </summary>
    [Theory]
    [InlineData(-1L, 0L)]
    [InlineData(long.MinValue, 0L)]
    [InlineData(0L, 0L)]
    [InlineData(638_000_000_000_000_000L, 638_000_000_000_000_000L)]
    [InlineData(3_155_378_975_999_999_999L, 3_155_378_975_999_999_999L)]
    [InlineData(3_155_378_976_000_000_000L, 3_155_378_975_999_999_999L)]
    [InlineData(long.MaxValue, 3_155_378_975_999_999_999L)]
    public void A_moment_no_date_holds_is_answered_as_the_nearest_date(long ticks, long answered)
    {
        var at = StorageLimitEndpointMapper.NewestAt(ticks);

        Assert.Equal(answered, at.UtcTicks);
        Assert.Equal(TimeSpan.Zero, at.Offset);
    }

    [Theory]
    [InlineData("viewer")]
    [InlineData("manager")]
    public async Task Only_an_administrator_is_told_what_a_limit_would_remove(string role)
    {
        var resp = await PlanAsync(ClientAs(role), true, Roomy, 0);

        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Theory]
    [InlineData(true, -1L, 0L, "maxLogBytes", "between 0 and")]
    [InlineData(true, 1000L, 0L, "maxLogBytes", "at least 1048576 bytes while the limit is on")]
    [InlineData(true, (1L << 50) + 1, 0L, "maxLogBytes", "between 0 and")]
    [InlineData(false, 0L, -5L, "minFreeBytes", "between 0 and")]
    public async Task A_limit_the_save_would_refuse_is_refused_when_asked_about_in_the_same_words(
        bool enabled, long max, long minFree, string field, string says)
    {
        var admin = ClientAs("admin");

        var asked = await PlanAsync(admin, enabled, max, minFree);
        var saved = await admin.PutAsJsonAsync("/api/storage-limit", new { enabled, maxLogBytes = max, minFreeBytes = minFree });

        Assert.Equal(HttpStatusCode.BadRequest, asked.StatusCode);
        var problem = await asked.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(field, problem.GetProperty("field").GetString());
        Assert.Contains(says, problem.GetProperty("error").GetString());
        Assert.Equal(await saved.Content.ReadAsStringAsync(), await asked.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_reserve_as_large_as_the_disk_is_refused_when_asked_about()
    {
        var admin  = ClientAs("admin");
        long total = (await admin.GetFromJsonAsync<JsonElement>("/api/storage-limit")).GetProperty("disk").GetProperty("totalBytes").GetInt64();

        var resp = await PlanAsync(admin, true, Roomy, total);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var problem = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("minFreeBytes", problem.GetProperty("field").GetString());
        Assert.Contains("less than the size of the disk", problem.GetProperty("error").GetString());

        // Off, the reserve is kept for later and removes nothing: asked about, it is nothing to remove.
        Assert.Equal(HttpStatusCode.OK, (await PlanAsync(admin, false, Roomy, total)).StatusCode);
    }

    [Fact]
    public async Task A_limit_that_holds_or_is_off_would_remove_nothing()
    {
        var admin = ClientAs("admin");

        foreach (bool enabled in new[] { true, false })
        {
            var resp = await PlanAsync(admin, enabled, Roomy, 0);

            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var plan = await resp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(0, plan.GetProperty("files").GetInt32());
            Assert.Equal(0, plan.GetProperty("bytes").GetInt64());
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("newestAt").ValueKind);
            Assert.Equal(0, plan.GetProperty("savedFiles").GetInt32());
            Assert.Equal(JsonValueKind.Null, plan.GetProperty("unkept").ValueKind);
        }
    }

    /// <summary>One log file of <paramref name="level"/> whose events end <paramref name="age"/> ago.</summary>
    private static async Task WriteFileAsync(StorageEngine engine, LogLevel level, TimeSpan age)
    {
        var buf = new ArrayBufferWriter<byte>(32);
        long end = (DateTimeOffset.UtcNow - age).UtcTicks;
        for (int i = 0; i < 40; i++)
        {
            buf.ResetWrittenCount();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(1);
            w.Write("n");
            w.Write((long)i);
            w.Flush();

            Assert.True(engine.TryWrite(new LogEventHeader
            {
                TimestampUtcTicks        = end - (39 - i) * TimeSpan.TicksPerSecond,
                Level                    = level,
                MessageTemplatePoolIndex = engine.TemplatePool.Intern("limit plan {n}"),
                ServiceNamePoolIndex     = engine.TemplatePool.Intern("limit-plan"),
            }, buf.WrittenSpan, "limit plan {n}"));
        }
        await engine.FlushHotTierAsync();
    }

    [Fact]
    public async Task What_a_limit_would_remove_is_counted_and_nothing_is_saved_or_removed()
    {
        var admin  = ClientAs("admin");
        var engine = _factory.Services.GetRequiredService<StorageEngine>();
        var before = Settings(await admin.GetFromJsonAsync<JsonElement>("/api/storage-limit"));
        Assert.False(before.Item1, "the limit is on: a pass of its own would take the files this test counts");

        // Of two levels, so that no merge makes one file of them.
        await WriteFileAsync(engine, LogLevel.Warning, TimeSpan.FromDays(9));
        await WriteFileAsync(engine, LogLevel.Information, TimeSpan.FromDays(8));
        long dayAgo = (DateTimeOffset.UtcNow - TimeSpan.FromDays(1)).UtcTicks;
        var old = engine.ListSegments().Where(seg => seg.MaxTimestampTicks <= dayAgo).OrderBy(static seg => seg.MaxTimestampTicks).ToList();
        Assert.True(old.Count >= 2, $"{old.Count} log files older than a day");
        Assert.True(old[0].MaxTimestampTicks < old[1].MaxTimestampTicks);
        long total = engine.MeasureLogDisk().Total, oldBytes = old.Sum(static seg => seg.CompressedBytes);

        // Passed by half of the oldest file: that file goes, and it alone.
        var one = await (await PlanAsync(admin, true, total - old[0].CompressedBytes / 2, 0)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, one.GetProperty("files").GetInt32());
        Assert.Equal(old[0].CompressedBytes, one.GetProperty("bytes").GetInt64());
        Assert.Equal(old[0].MaxTimestampTicks, one.GetProperty("newestAt").GetDateTimeOffset().UtcTicks);
        Assert.Equal(0, one.GetProperty("savedFiles").GetInt32());   // the limit in force is off
        Assert.Equal(JsonValueKind.Null, one.GetProperty("unkept").ValueKind);

        // The least a limit may be: every file older than a day goes, and the rest is still over it.
        Assert.True(total - oldBytes > StorageLimitSettings.MinMaxLogBytes, "the log files of the last day fit under the least limit");
        var all = await (await PlanAsync(admin, true, StorageLimitSettings.MinMaxLogBytes, 0)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(old.Count, all.GetProperty("files").GetInt32());
        Assert.Equal(oldBytes, all.GetProperty("bytes").GetInt64());
        Assert.Equal(old[^1].MaxTimestampTicks, all.GetProperty("newestAt").GetDateTimeOffset().UtcTicks);
        var unkept = all.GetProperty("unkept");
        Assert.True(unkept.GetProperty("size").GetBoolean());
        Assert.Equal(total - oldBytes, unkept.GetProperty("leftLogBytes").GetInt64());
        Assert.True(unkept.GetProperty("freeBytes").GetInt64() > oldBytes, "the free space of the disk with what would be removed");
        Assert.Equal(3, unkept.EnumerateObject().Count());   // the three numbers the page words, and no more

        // Beside a limit in force that takes the oldest file by itself, the stricter one takes them all.
        var beside = StorageLimitEndpointMapper.Plan(
            engine, new StorageLimitSettings(true, StorageLimitSettings.MinMaxLogBytes, 0), new StorageLimitSettings(true, total - 1, 0));
        Assert.Equal((old.Count, 1), (beside.Files, beside.SavedFiles));

        // Asked, not done: the files are there and the limit is the one that was.
        Assert.All(old, seg => Assert.True(File.Exists(seg.FilePath), seg.FilePath));
        Assert.Equal(old.Select(static seg => seg.FilePath), engine.ListSegments().Where(seg => seg.MaxTimestampTicks <= dayAgo)
            .OrderBy(static seg => seg.MaxTimestampTicks).Select(static seg => seg.FilePath));
        Assert.Equal(before, Settings(await admin.GetFromJsonAsync<JsonElement>("/api/storage-limit")));
    }

    // ── What the limit cost: the levels kept for less than their term ────────

    private static readonly DateTimeOffset Now = new(2026, 12, 13, 2, 0, 0, TimeSpan.Zero);

    private static StorageLimitState CutAt(LogLevel level, DateTimeOffset newestRemoved)
    {
        var cuts = new long[StorageLimitState.Levels];
        cuts[(int)level] = newestRemoved.UtcTicks;
        return new StorageLimitState(Now, 6, 3_100_000_000, cuts, null);
    }

    [Fact]
    public void A_level_whose_events_went_before_their_term_is_kept_for_the_days_since_the_newest_removed()
    {
        // Information is kept 90 days; the limit removed a file whose newest event is 87 days and an hour old.
        var state = CutAt(LogLevel.Information, Now.AddDays(-87).AddHours(-1));

        var shortened = StorageLimitEndpointMapper.ShortenedTerms(state, RetentionPolicy.Default, Now);

        Assert.Equal(new StorageLimitEndpointMapper.ShortenedTerm("Information", 87, 90), Assert.Single(shortened));
    }

    [Fact]
    public void Once_what_is_kept_has_grown_back_to_the_term_the_level_is_whole_again()
    {
        var policy = RetentionPolicy.Default;
        long term  = policy.GetTtl(LogLevel.Information).Ticks;

        var atTheTerm = CutAt(LogLevel.Information, Now - TimeSpan.FromTicks(term));
        Assert.Empty(StorageLimitEndpointMapper.ShortenedTerms(atTheTerm, policy, Now));

        // A tick short of the term is still short of it: 89 whole days of 90.
        var aTickShort = CutAt(LogLevel.Information, Now - TimeSpan.FromTicks(term - 1));
        Assert.Equal(new StorageLimitEndpointMapper.ShortenedTerm("Information", 89, 90),
                     Assert.Single(StorageLimitEndpointMapper.ShortenedTerms(aTickShort, policy, Now)));
    }

    [Fact]
    public void Each_level_is_judged_by_its_own_term_and_a_level_the_limit_never_cut_is_not_named()
    {
        // Two days back: inside Debug's 3 days and Error's 90.
        var cuts = new long[StorageLimitState.Levels];
        cuts[(int)LogLevel.Debug] = Now.AddDays(-2).UtcTicks;
        cuts[(int)LogLevel.Error] = Now.AddDays(-2).UtcTicks;
        var state = new StorageLimitState(Now, 2, 10, cuts, null);

        var shortened = StorageLimitEndpointMapper.ShortenedTerms(state, RetentionPolicy.Default, Now);

        Assert.Equal(
            [new StorageLimitEndpointMapper.ShortenedTerm("Debug", 2, 3), new StorageLimitEndpointMapper.ShortenedTerm("Error", 2, 90)],
            shortened);
    }

    [Fact]
    public void A_cut_ahead_of_the_clock_says_nothing()
    {
        // The clock was set back after a removal: the newest removed event lies ahead of now.
        var state = CutAt(LogLevel.Information, Now.AddHours(2));

        Assert.Empty(StorageLimitEndpointMapper.ShortenedTerms(state, RetentionPolicy.Default, Now));
    }

    [Fact]
    public void A_limit_that_has_removed_nothing_shortens_nothing()
    {
        Assert.Empty(StorageLimitEndpointMapper.ShortenedTerms(StorageLimitState.None, RetentionPolicy.Default, Now));
    }
}
