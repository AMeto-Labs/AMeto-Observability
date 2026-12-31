using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Tracing;
using static Ameto.Integration.Tests.McpTraceScanTests;

namespace Ameto.Integration.Tests;

/// <summary>
/// traces_search, and the preview as a profile, over stored files as the engine reads them (Д1). A
/// page's scan reads its window from the top down, the newest first, the hot tier and the stored
/// files in one walk — a file opened when the walk reaches its top —, hands over only the spans the
/// filter selects, and asks the filter about at most some 100 000 spans of the service it reads:
/// here 1 000, of 12 001 that do not match. Each page stops at its budget among them, at the top of
/// the next part of the store it would read, and the next goes on from there: a match in a stored
/// file under the crowd is reached, and every row comes once, in order. Its own host: a flush takes
/// the whole hot tier, so each test first writes out what the one before left there — a file of
/// other services, which a search narrowed to its own service does not open.
/// </summary>
public sealed class McpTraceBandTests(Host host) : IClassFixture<Host>
{
    private const long Sec = 1_000 * Ms;

    /// <summary>
    /// The match at T, alone in a stored file, and 12 001 spans of its service that do not match, a
    /// millisecond apart from 10 s under T to 2 s above it — in the hot tier, or in a second stored
    /// file whose range covers T, as a replay or a backfill writes one: 10 001 at T or under it, far
    /// more than a page asks its filter about. A match lies among the others above T and one under
    /// T, 8 s down, and one half an hour under; two a call. So the first call ends on the match at T,
    /// and the second goes on from it to half an hour down, a page at a time.
    /// <para>The file is of pages of its own, a part of a second each, and a page of the search is as
    /// many of those as its budget takes. It is asked for what is not called "noise": which of its
    /// pages have a "match" the file says itself, and none of the others would be read.</para>
    /// </summary>
    [Theory]
    [InlineData(false, 200)]
    [InlineData(true, 400)]
    public async Task AMatchInAStoredFileUnderMoreSpansThanAPageTests_IsReadByThePagesThatGoOn_AndEveryRowComesOnceInOrder(
        bool othersStored, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin  = host.CreateClient();
        var engine = McpTraceTesting.Engine(host);
        engine.FlushHotTier();
        string service = McpTesting.NewService();
        long t = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));

        var atT = One(service, "match", t);
        McpTraceTesting.Write(host, atT);
        engine.FlushHotTier();

        var above = One(service, "match", t + 1_500 * Ms + Ms / 2);
        var under = One(service, "match", t - 8_000 * Ms - Ms / 2);
        var far   = One(service, "match", t - 1_800 * Sec);
        McpTraceTesting.Write(host, [.. Noise(service, t - 10 * Sec, 12_001), above, under, far]);
        if (othersStored)
        {
            var size = engine.StoreForTest.PageSize;
            engine.StoreForTest.PageSize = size with { Rows = 500 };
            try     { engine.FlushHotTier(); }
            finally { engine.StoreForTest.PageSize = size; }
        }

        host.Engine.Budget(service, 1_000);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "under a crowd", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var answers = await ReadOutAsync(client,
            [("from", Iso(t - 7_200 * Sec)), ("to", Iso(t + 60 * Sec)), ("filter", othersStored ? "{ name != \"noise\" }" : "{ name = \"match\" }"), ("limit", 2)],
            static answer => Assert.True(!answer.Contains("note:", StringComparison.Ordinal), answer), calls: 4);
        Assert.Equal([.. new[] { above, atT, under, far }.Select(static s => s.Trace.ToString())], answers.SelectMany(Refs));
        Assert.EndsWith("\nend of results\n", answers[^1]);

        // A page a thousand of the others or so: a dozen pages, none asked larger — the budget is
        // the same at every size —, each from the floor of the one before.
        var asked = host.Engine.AskedFor(service);
        Assert.InRange(asked.Count, 10, 40);
        Assert.All(asked, static a => Assert.Equal(500, a.Limit));
        // And the crowd was there to pass: pages stopped at their budget among the others, not
        // only pages a store with fewer spans would read through.
        Assert.True(asked.Count(static a => a.StoppedBy == SpanScanStop.Budget) >= 8, $"{asked.Count} pages");
    }

    /// <summary>
    /// The match at T in a stored file that also holds a span an hour from now — a clock ahead, as
    /// the engine meets one —, and the 12 001 others in the hot tier around T. The file's top is
    /// above every page's window: the walk opens it at the page's top, reads it down to the match
    /// as it reaches T, and no page stops at the file's top. The same on a store that lost a part of
    /// its files, which says every page is unreadable, with no floor of its own.
    /// </summary>
    [Theory]
    [InlineData(false, 600)]
    [InlineData(true, 700)]
    public async Task AStoredFileReachingAboveTheWindow_UnderMoreSpansThanAPageTests_DoesNotStopTheSearchAtItsTop(
        bool partLost, int minutesAgo)
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin  = host.CreateClient();
        var engine = McpTraceTesting.Engine(host);
        engine.FlushHotTier();
        string service = McpTesting.NewService();
        long t = McpTraceTesting.Ago(TimeSpan.FromMinutes(minutesAgo));

        var atT = One(service, "match", t);
        McpTraceTesting.Write(host, atT, One(service, "ahead", McpTraceTesting.Ago(TimeSpan.FromHours(-1))));
        engine.FlushHotTier();
        McpTraceTesting.Write(host, Noise(service, t - 10 * Sec, 12_001));
        if (partLost) host.Engine.LoseRegion(service);
        host.Engine.Budget(service, 1_000);

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "a clock ahead", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var (answer, error) = await McpTraceTesting.Call(client, "traces_search",
            ("from", Iso(t - 7_200 * Sec)), ("to", Iso(t + 60 * Sec)), ("filter", "{ name = \"match\" }"));
        Assert.False(error, answer);
        Assert.True(Refs(answer).SequenceEqual([atT.Trace.ToString()]), answer);
        if (partLost)
        {
            Assert.Contains("\nnote: a part of the window is stored in files that could not be read; traces in it are missing from these results.\n", answer);
            Assert.DoesNotContain("could not move past", answer);
        }
        else
            Assert.DoesNotContain("note:", answer);
        Assert.EndsWith("\nend of results\n", answer);
        var asked = host.Engine.AskedFor(service);
        Assert.InRange(asked.Count, 10, 40);
        Assert.All(asked, static a => Assert.Equal(500, a.Limit));
        // And the crowd was there to pass: pages stopped at their budget among the others.
        Assert.True(asked.Count(static a => a.StoppedBy == SpanScanStop.Budget) >= 8, $"{asked.Count} pages");
    }

    /// <summary>
    /// The preview as a profile looks for the newest match of the day the same way: the match in a
    /// stored file that reaches past now, under the 12 001 others of its service in the hot tier —
    /// 2 000 of them above it, two pages' worth.
    /// </summary>
    [Fact]
    public async Task ThePreviewAsAProfile_FindsAMatchInAStoredFileReachingPastNow_UnderMoreSpansThanAPageTests()
    {
        await McpTraceTesting.ReadyAsync(host);
        var admin  = host.CreateClient();
        var engine = McpTraceTesting.Engine(host);
        engine.FlushHotTier();
        string service = McpTesting.NewService();
        long t = McpTraceTesting.Ago(TimeSpan.FromMinutes(800));

        var atT = One(service, "match", t);
        McpTraceTesting.Write(host, atT, One(service, "ahead", McpTraceTesting.Ago(TimeSpan.FromHours(-1))));
        engine.FlushHotTier();
        McpTraceTesting.Write(host, Noise(service, t - 10 * Sec, 12_001));
        host.Engine.Budget(service, 1_000);

        var (profileId, _) = await McpTraceTesting.ProfileAsync(admin, "the preview's crowd", [service]);
        using var response = await admin.PostAsJsonAsync("/api/mcp/preview", new { signal = "traces", query = "name = \"match\"", profileId });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var preview = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(preview.GetProperty("found").GetBoolean(), preview.ToString());
        Assert.False(preview.GetProperty("partial").GetBoolean(), preview.ToString());
        Assert.Equal(atT.Trace.ToString(), preview.GetProperty("traceId").GetString());
        // The pages above the match stopped at their budget among the others, with no row, and
        // the one after them found it: none asked larger.
        var asked = host.Engine.AskedFor(service);
        Assert.InRange(asked.Count, 2, 4);
        Assert.All(asked, static a => Assert.Equal(2_000, a.Limit));
        Assert.All(asked.SkipLast(1), static a => Assert.Equal(SpanScanStop.Budget, a.StoppedBy));
    }
}
