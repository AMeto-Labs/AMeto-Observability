using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using static Ameto.Integration.Tests.McpTraceScanTests;

namespace Ameto.Integration.Tests;

/// <summary>
/// traces_search, and the preview as a profile, over stored files as the engine reads them. A page
/// reads the newest spans of its window up to its limit, the hot tier's first, and stops above the
/// stored files it did not open: at the top of the first of them, however far under that top the
/// spans it read lie. A match in such a file, under more spans than the largest page reads, is
/// reached by a page asked over a narrower band of the window, whose bottom holds as a floor; once
/// a band is read, the next is wider again. Its own host: a flush takes the whole hot tier, so each
/// test first writes out what the one before left there — a file of other services, which a search
/// narrowed to its own service does not open.
/// </summary>
public sealed class McpTraceBandTests(Host host) : IClassFixture<Host>
{
    private const long Sec = 1_000 * Ms;

    /// <summary>
    /// The match at T, alone in a stored file, and 12 001 spans of its service that do not match, a
    /// millisecond apart from 10 s under T to 2 s above it — in the hot tier, or in a second stored
    /// file whose range covers T, as a replay or a backfill writes one: 10 001 at T or under it, more
    /// than the largest page reads. Every page asked up to T fills its scan with them before it opens
    /// the match's file, and stops at that file's top: at T, where it was asked from. A match lies
    /// among the others above T and one under the band T is read in, and one half an hour under;
    /// two a call. So the first call ends on the last row of a band the engine read out, and the
    /// second goes on from under that band to half an hour down.
    /// </summary>
    [Theory]
    [InlineData(false, 200)]
    [InlineData(true, 400)]
    public async Task AMatchInAStoredFileUnderMoreSpansThanTheLargestPageReads_IsReadByANarrowerBand_AndEveryRowComesOnceInOrder(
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
        if (othersStored) engine.FlushHotTier();

        var (_, key) = await McpTraceTesting.ProfileAsync(admin, "under a crowd", [service]);
        await using var client = await McpTesting.ConnectAsync(host, key);
        var answers = await ReadOutAsync(client,
            [("from", Iso(t - 7_200 * Sec)), ("to", Iso(t + 60 * Sec)), ("filter", "{ name = \"match\" }"), ("limit", 2)],
            static answer => Assert.True(!answer.Contains("note:", StringComparison.Ordinal), answer), calls: 4);
        Assert.Equal([.. new[] { above, atT, under, far }.Select(static s => s.Trace.ToString())], answers.SelectMany(Refs));
        Assert.EndsWith("\nend of results\n", answers[^1]);

        // A band that settled nothing is asked a quarter as wide, and a band read is widened again:
        // the pages are a few dozen, not one a few seconds of a two-hour window.
        var asked = host.Engine.AskedFor(service);
        Assert.True(asked.Count <= 40, $"{asked.Count} pages");
        // And the crowd was there to pass: a page was asked at the largest size, and over a band
        // narrower than the window — not only pages a store with fewer spans would read through.
        Assert.Contains(asked, static a => a.Limit == 10_000);
        Assert.Contains(asked, a => a.From > asked[0].From);
    }

    /// <summary>
    /// The match at T in a stored file that also holds a span an hour from now — a clock ahead, as
    /// the engine meets one —, and the 12 001 others in the hot tier around T. A page whose scan
    /// fills before that file stops at its top, held to the page's own: the first page stops at
    /// the top of the window, where it was asked from. The same on a store that lost a part of its
    /// files, which says every page is unreadable, with no floor of its own: whether a file or a
    /// crowd held a page's floor, the page does not say, and it is asked narrower all the same.
    /// </summary>
    [Theory]
    [InlineData(false, 600)]
    [InlineData(true, 700)]
    public async Task AStoredFileReachingAboveTheWindow_UnderMoreSpansThanTheLargestPageReads_DoesNotStopTheSearchAtItsTop(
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
        Assert.True(asked.Count <= 40, $"{asked.Count} pages");
        // And the crowd was there to pass: a page was asked at the largest size, and over a band
        // narrower than the window — not only pages a store with fewer spans would read through.
        Assert.Contains(asked, static a => a.Limit == 10_000);
        Assert.Contains(asked, a => a.From > asked[0].From);
    }

    /// <summary>
    /// The preview as a profile looks for the newest match of the day the same way: the match in a
    /// stored file that reaches past now, under the 12 001 others of its service in the hot tier.
    /// </summary>
    [Fact]
    public async Task ThePreviewAsAProfile_FindsAMatchInAStoredFileReachingPastNow_UnderMoreSpansThanTheLargestPageReads()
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

        var (profileId, _) = await McpTraceTesting.ProfileAsync(admin, "the preview's crowd", [service]);
        using var response = await admin.PostAsJsonAsync("/api/mcp/preview", new { signal = "traces", query = "name = \"match\"", profileId });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var preview = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(preview.GetProperty("found").GetBoolean(), preview.ToString());
        Assert.False(preview.GetProperty("partial").GetBoolean(), preview.ToString());
        Assert.Equal(atT.Trace.ToString(), preview.GetProperty("traceId").GetString());
        var asked = host.Engine.AskedFor(service);
        Assert.True(asked.Count <= 40, $"{asked.Count} pages");
        // And the crowd was there to pass: a page was asked at the largest size, and over a band
        // narrower than the window — not only pages a store with fewer spans would read through.
        Assert.Contains(asked, static a => a.Limit == 10_000);
        Assert.Contains(asked, a => a.From > asked[0].From);
    }
}
