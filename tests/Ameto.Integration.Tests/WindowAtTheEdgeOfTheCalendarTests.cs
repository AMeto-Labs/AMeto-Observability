using System.Net;
using Ameto.Core;
using Ameto.Server;

namespace Ameto.Integration.Tests;

/// <summary>
/// An endpoint given only the end of its window takes the day before it. On the calendar's first day
/// there is none, and the window starts where the calendar does.
/// </summary>
public sealed class WindowAtTheEdgeOfTheCalendarTests(AmetoWebAppFactory factory) : IClassFixture<AmetoWebAppFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Theory]
    [InlineData("/api/events/aggregate?filter=select%20count(*)&", HttpStatusCode.OK)]
    [InlineData("/api/events/counts?", HttpStatusCode.OK)]
    [InlineData("/api/events/counts/stream?", HttpStatusCode.OK)]
    [InlineData("/api/query?q=select%20count(*)%20from%20events&", HttpStatusCode.OK)]
    [InlineData("/api/events/groups?", HttpStatusCode.OK)]
    [InlineData("/api/metrics/stats?", HttpStatusCode.BadRequest)]   // metrics start in 1970
    public async Task A_window_that_ends_on_the_first_day_is_a_window(string url, HttpStatusCode answer)
    {
        foreach (string to in new[] { "0001-01-01T00:00:00Z", "0001-01-01T12:00:00Z", "0001-01-02T00:00:00Z", "0001-01-01T20:00:00-05:00" })
        {
            using var got = await _client.GetAsync(url + "to=" + to);
            Assert.Equal((to, answer), (to, got.StatusCode));
        }
    }

    [Fact]
    public void The_day_before_is_a_day_wherever_there_is_one()
    {
        var at = new DateTimeOffset(2026, 12, 31, 5, 0, 0, TimeSpan.FromHours(5));
        Assert.Equal(at.AddDays(-1), QueryWindow.DayBefore(at));
        Assert.Equal(DateTimeOffset.MinValue, QueryWindow.DayBefore(DateTimeOffset.MinValue.AddDays(1)));
        // In UTC it is the second day already, and by its own clock the first.
        Assert.Equal(DateTimeOffset.MinValue.AddHours(1), QueryWindow.DayBefore(new DateTimeOffset(1, 1, 1, 20, 0, 0, TimeSpan.FromHours(-5))));
        Assert.Equal(DateTimeOffset.MinValue, QueryWindow.DayBefore(DateTimeOffset.MinValue.AddDays(1).AddTicks(-1)));
    }

    /// <summary>A time without a date is of the day it is read on, so a tail open past midnight cannot keep the filter it began with.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData("@l = 'Error'", true)]
    [InlineData("@l = 'Error' and @t > '10:00'", false)]
    [InlineData("not (@t < '2026-12-31')", false)]
    public void A_tail_keeps_its_filter_unless_it_compares_the_time(string? filter, bool kept)
    {
        var filters = new EndpointMapper.TailFilters(filter);
        Assert.Equal(kept, ReferenceEquals(filters.ForPollAfter(0), filters.ForPollAfter(0)));
    }
}
