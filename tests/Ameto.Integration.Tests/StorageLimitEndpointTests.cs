using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Core;
using Ameto.Server;
using Ameto.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>/api/storage-limit</c>: any signed-in user may read the limit and what the disk holds; only
/// an administrator may set it, since a smaller limit removes stored events for good; a size no
/// limit can have, or a reserve the disk cannot hold, is refused whole with the field's name.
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
    public async Task A_viewer_reads_the_limit_and_a_disk_bar_that_adds_up()
    {
        var status = await ClientAs("viewer").GetFromJsonAsync<JsonElement>("/api/storage-limit");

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
        long before = (await ClientAs("viewer").GetFromJsonAsync<JsonElement>("/api/storage-limit")).GetProperty("logBytes").GetInt64();
        await File.WriteAllBytesAsync(aside, new byte[3000]);
        try
        {
            var status = await ClientAs("viewer").GetFromJsonAsync<JsonElement>("/api/storage-limit");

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

            var unkept = (await ClientAs("viewer").GetFromJsonAsync<JsonElement>("/api/storage-limit")).GetProperty("unkept");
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
    public async Task Only_an_administrator_sets_the_limit(string role)
    {
        var resp = await ClientAs(role).PutAsJsonAsync("/api/storage-limit",
            new { enabled = true, maxLogBytes = Roomy, minFreeBytes = 0 });

        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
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

            var read = await ClientAs("viewer").GetFromJsonAsync<JsonElement>("/api/storage-limit");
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
