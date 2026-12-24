using System.Buffers;
using System.Text.Json;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Core;
using Ameto.Storage;

namespace Ameto.Integration.Tests;

/// <summary>
/// The events around one event — "Show surrounding events" on the log list — are two ordinary
/// reads of <c>GET /api/events</c> from that event as a cursor, one in each direction, and the
/// event itself put between them by the client. What that leans on is held here, over HTTP:
///
/// <list type="bullet">
///   <item>the cursor is strictly past the event in the direction asked, so the event is in
///   neither read and every other event of the window is in exactly one;</item>
///   <item>events of the same instant are told apart by id, so a burst that shares the anchor's
///   timestamp is split around it, not lost or doubled;</item>
///   <item>each read comes nearest first, so its first rows are the ones next to the event,
///   whatever the page size;</item>
///   <item>the event need not match the filter the reads carry: a service's neighbours can be
///   asked for around another service's event.</item>
/// </list>
///
/// <para>Twenty events, ten flushed and ten in the hot tier; numbers 8 to 12 share one instant,
/// which the flush cuts in two.</para>
/// </summary>
public sealed class EventsAroundAnAnchorTests : IClassFixture<AmetoWebAppFactory>
{
    private const int Events = 20, Cold = 10, TieFirst = 8, TieLast = 12;

    /// <summary>
    /// An hour boundary three hours back. Not a fixed date: the host under test runs its retention
    /// pass a minute after it starts, and a date that has grown older than a level's term would
    /// lose its flushed half to it.
    /// </summary>
    private static readonly DateTimeOffset T0 = RecentHour();

    private static DateTimeOffset RecentHour()
    {
        var now = DateTimeOffset.UtcNow;
        return new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero).AddHours(-3);
    }

    private static readonly Lock SeedGate = new();
    private static bool _seeded;

    private readonly HttpClient _client;

    public EventsAroundAnAnchorTests(AmetoWebAppFactory factory)
    {
        _client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<StorageEngine>();
        engine.CatalogLoaded.Wait(TimeSpan.FromSeconds(60));

        lock (SeedGate)
        {
            if (_seeded) return;
            _seeded = true;

            var buf = new ArrayBufferWriter<byte>(64);
            for (int i = 0; i < Events; i++)
            {
                if (i == Cold) engine.FlushHotTierAsync().GetAwaiter().GetResult();

                buf.ResetWrittenCount();
                var w = new MessagePackWriter(buf);
                w.WriteMapHeader(1);
                w.Write("N");
                w.Write(i);
                w.Flush();

                // One second apart, but for the five that share the ninth second.
                int second = i < TieFirst ? i : i <= TieLast ? TieFirst : i - (TieLast - TieFirst);
                Assert.True(engine.TryWrite(new LogEventHeader
                {
                    Id                       = new EventId(0u, (uint)(100 + i)).RawValue,
                    TimestampUtcTicks        = T0.UtcTicks + second * TimeSpan.TicksPerSecond,
                    Level                    = LogLevel.Information,
                    MessageTemplatePoolIndex = engine.TemplatePool.Intern("n {N}"),
                    ServiceNamePoolIndex     = engine.TemplatePool.Intern(i % 2 == 0 ? "checkout" : "billing"),
                }, buf.WrittenSpan, "n {N}"));
            }
        }
    }

    private static int N(JsonElement row) => row.GetProperty("props").GetProperty("N").GetInt32();

    private async Task<JsonElement> AnchorAsync(int n) =>
        Assert.Single(await TestHelpers.StreamEventsAsync(_client, TestHelpers.EventsUrl(count: 5, filter: $"N = {n}")));

    /// <summary>The events on one side of <paramref name="anchor"/>, in the order the server sends them.</summary>
    private async Task<int[]> SideAsync(JsonElement anchor, bool later, string? filter = null, int count = 100)
    {
        string id = anchor.GetProperty("id").GetString()!;
        long   ts = DateTimeOffset.Parse(anchor.GetProperty("@t").GetString()!).UtcTicks;
        var rows = await TestHelpers.StreamEventsAsync(_client, TestHelpers.EventsUrl(
            count: count, filter: filter, dir: later ? "forward" : "backward", afterId: id, afterTs: ts));
        return [.. rows.Select(N)];
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(8)]     // the first of the burst, flushed
    [InlineData(9)]     // the last flushed event, inside the burst
    [InlineData(10)]    // the first hot event, inside the burst
    [InlineData(12)]    // the last of the burst
    [InlineData(19)]
    public async Task The_two_reads_split_every_other_event_around_the_anchor_nearest_first(int n)
    {
        var anchor = await AnchorAsync(n);

        int[] earlier = await SideAsync(anchor, later: false);
        int[] later   = await SideAsync(anchor, later: true);

        Assert.Equal(Enumerable.Range(0, n).Reverse(), earlier);
        Assert.Equal(Enumerable.Range(n + 1, Events - n - 1), later);
    }

    [Fact]
    public async Task A_page_on_either_side_is_the_events_next_to_the_anchor()
    {
        var anchor = await AnchorAsync(10);

        int[] earlier = await SideAsync(anchor, later: false, count: 3);
        int[] later   = await SideAsync(anchor, later: true, count: 3);

        Assert.Equal(new[] { 9, 8, 7 }, earlier);
        Assert.Equal(new[] { 11, 12, 13 }, later);
    }

    [Theory]
    [InlineData(10)]    // an event of the service asked for
    [InlineData(11)]    // an event of another service: the anchor need not match the filter
    public async Task One_services_neighbours_can_be_read_around_any_event(int n)
    {
        var anchor = await AnchorAsync(n);
        const string filter = "@service = 'checkout'";

        int[] earlier = await SideAsync(anchor, later: false, filter);
        int[] later   = await SideAsync(anchor, later: true, filter);

        Assert.Equal(Enumerable.Range(0, n).Where(static i => i % 2 == 0).Reverse(), earlier);
        Assert.Equal(Enumerable.Range(n + 1, Events - n - 1).Where(static i => i % 2 == 0), later);
    }
}
