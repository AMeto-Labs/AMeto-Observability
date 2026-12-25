using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>What a filter lets a store of spans step over (<see cref="SpanBounds"/>): never a span the filter matches.</summary>
public sealed class SpanBoundsTests
{
    private static SpanBounds Of(string filter)
    {
        string? where = AggregationParser.ParseStatement("from spans where " + filter).FilterText;
        return SpanBounds.Of(CompiledFilter.OfTree(where, FilterParser.ParseWithSubqueries(where, QuerySource.Spans)));
    }

    private static string Text(SpanBounds b) => string.Join(" ", new[]
    {
        b.Service is null ? null : "service:" + b.Service,
        b.Services is null ? null : "services:" + string.Join("|", b.Services),
        b.Status is null ? null : "status:" + b.Status,
        b.RootOnly ? "root" : null,
        b.Trace is { } t ? $"trace:{t.Hi:x}-{t.Lo:x}" : null,
        b.LeastDuration is null ? null : "least",
        b.GreatestDuration is null ? null : "most",
    }.Where(static s => s is not null));

    [Theory]
    [InlineData("@service = 'shop'",                                              "service:shop")]
    [InlineData("@status = 'error' and @service = 'shop' and http.route = '/a'",  "service:shop status:error")]
    [InlineData("(http.route = '/a' and @status = 'Error') and @duration > 5",    "status:Error least")]
    [InlineData("@duration >= 5 and @duration < 7.5",                             "least most")]
    [InlineData("@duration = 5",                                                  "least most")]
    [InlineData("@parent = null",                                                 "root")]
    [InlineData("@service in ['shop', 'pay'] and @status = 'Error'",              "services:shop|pay status:Error")]
    [InlineData("@parent is null",                                                "root")]
    [InlineData("not has(@parent)",                                               "root")]
    [InlineData("@tr = '000000000000000a000000000000000b' and @name = 'a'",       "trace:a-b")]
    // No bound of any of these: the filter matches spans on either side of it.
    [InlineData("@service = 'shop' or @status = 'Error'",                         "")]
    [InlineData("not (@service = 'shop' and @status = 'Error')",                  "")]
    [InlineData("not @status = 'Error'",                                          "")]
    [InlineData("@service != 'shop'",                                             "")]
    [InlineData("@status != 'Error'",                                             "")]
    [InlineData("@duration != 5",                                                 "")]
    [InlineData("@parent != null",                                                "")]
    [InlineData("has(@parent)",                                                   "")]
    [InlineData("@tr != '000000000000000a000000000000000b'",                      "")]
    [InlineData("@sp = '000000000000000b'",                                       "")]
    [InlineData("@service like 'sh%'",                                            "")]
    [InlineData("@service in ['shop', null]",                                     "")]     // a span without a service is one of these
    [InlineData("@service in ['shop', 5]",                                        "")]
    [InlineData("not (@service in ['shop', 'pay'])",                              "")]
    [InlineData("@service in ['shop', 'pay'] or @status = 'Error'",               "")]
    [InlineData("service in ['shop', 'pay']",                                     "")]
    [InlineData("@service = http.host",                                           "")]     // of two fields nothing is known beforehand
    [InlineData("@duration > http.server.duration",                               "")]
    [InlineData("@parent = http.parent",                                          "")]
    [InlineData("@duration > '5'",                                                "")]
    [InlineData("service = 'shop' and status = 'Error' and duration > 5 and parent = null", "")]   // attributes of those names
    [InlineData("http.route = '/a'",                                              "")]
    [InlineData("timeout",                                                        "")]
    public void Of_the_conditions_that_hold_all_together(string filter, string expected) => Assert.Equal(expected, Text(Of(filter)));

    [Theory]
    [InlineData("@duration = {0}")]
    [InlineData("@duration >= {0}")]
    [InlineData("@duration <= {0}")]
    [InlineData("@duration >= {0} and @duration <= {0}")]
    public void A_duration_is_never_cut_too_close(string filter)
    {
        foreach (long nanos in new[] { 0, 1, 99, 100, 1_000_000, 1_234_567, 999_999_999, 86_400_000_000_001, 7_777_777_777_777_777, 9_007_199_254_740_993 })
        {
            string ms     = (nanos / 1e6).ToString("F99", System.Globalization.CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
            var    bounds = Of(string.Format(filter, ms));
            Assert.InRange(nanos, bounds.LeastDuration ?? long.MinValue, bounds.GreatestDuration ?? long.MaxValue);
            // And close to it: a bound that lets everything through is none.
            if (bounds.LeastDuration is { } least)       Assert.True(nanos - least    <= 10 + nanos / 1_000_000_000, $"{least} for {nanos}");
            if (bounds.GreatestDuration is { } greatest) Assert.True(greatest - nanos <= 10 + nanos / 1_000_000_000, $"{greatest} for {nanos}");
        }
    }

    [Theory]
    [InlineData("@duration > 5 and @duration > 3 and @duration < 9 and @duration < 20", 5, 9)]
    [InlineData("@duration < 9 and @duration < 7 and @duration > 1 and @duration > 2",  2, 7)]
    public void Of_several_the_closest_holds(string filter, long least, long most)
    {
        var bounds = Of(filter);
        Assert.InRange(bounds.LeastDuration!.Value,    least * 1_000_000 - 5, least * 1_000_000);
        Assert.InRange(bounds.GreatestDuration!.Value, most * 1_000_000,      most * 1_000_000 + 5);
    }

    [Theory]
    [InlineData("@duration < 10000000000000000000000000000000000000000.0", null, long.MaxValue)]
    [InlineData("@duration > -10000000000000000000000000000000000000000.0", long.MinValue, null)]
    public void What_no_duration_reaches_is_the_end_of_them(string filter, long? least, long? most)
    {
        var bounds = Of(filter);
        Assert.Equal((least, most), (bounds.LeastDuration, bounds.GreatestDuration));
    }
}
