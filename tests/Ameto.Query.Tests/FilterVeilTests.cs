using Ameto.Core;
using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>
/// The veil of a deletion by a filter: the events the filter matches inside a range. A filter a
/// deletion takes is one that can be asked of an event alone and answers the same whenever it is
/// asked — after a restart, by the rewrite as by the reader.
/// </summary>
public sealed class FilterVeilTests
{
    private static readonly DateTimeOffset From = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To   = new(2026, 12, 13, 14, 30, 0, TimeSpan.Zero);

    private static LogEvent Event(DateTimeOffset at, string service) => new()
    {
        Id              = new EventId(1u, 1u),
        Timestamp       = at,
        Level           = LogLevel.Information,
        MessageTemplate = "HTTP GET /healthz responded 200",
        ServiceName     = service,
    };

    [Fact]
    public void It_hides_what_the_filter_matches_inside_the_range_both_ends_included()
    {
        var veil = FilterVeil.Of("@service = 'gateway'", From.UtcTicks, To.UtcTicks);

        Assert.True(veil.Hides(Event(From, "gateway")));
        Assert.True(veil.Hides(Event(To, "gateway")));
        Assert.True(veil.Hides(Event(From.AddHours(30), "gateway")));
        Assert.False(veil.Hides(Event(From.AddTicks(-1), "gateway")));
        Assert.False(veil.Hides(Event(To.AddTicks(1), "gateway")));
        Assert.False(veil.Hides(Event(From.AddHours(30), "billing")));
        Assert.Equal("@service = 'gateway'", veil.Filter.Expression);
    }

    [Fact]
    public void The_storage_layers_compiler_makes_the_same_veil()
    {
        IEventVeilCompiler compiler = new FilterVeilCompiler();

        var veil = Assert.IsType<FilterVeil>(compiler.Compile("@l = 'Information' and @service = 'gateway'", From.UtcTicks, To.UtcTicks));

        Assert.True(veil.Hides(Event(From, "gateway")));
        Assert.False(veil.Hides(Event(From, "billing")));
        Assert.Throws<FormatException>(() => compiler.Compile("@service = ", From.UtcTicks, To.UtcTicks));
    }

    [Theory]
    [InlineData(null, "A deletion needs a filter: the events to remove are the ones it matches.")]
    [InlineData("", "A deletion needs a filter: the events to remove are the ones it matches.")]
    [InlineData("   ", "A deletion needs a filter: the events to remove are the ones it matches.")]
    [InlineData("*", "A deletion needs a filter: the events to remove are the ones it matches.")]
    [InlineData("%", "A deletion needs a filter: the events to remove are the ones it matches.")]
    [InlineData("\"\"", "A deletion needs a filter: the events to remove are the ones it matches.")]
    [InlineData("@t > '2026-12-12'", "A filter that compares the time cannot be used to delete events: the range says when.")]
    [InlineData("@service = 'gateway' and not (@t < '10:00')", "A filter that compares the time cannot be used to delete events: the range says when.")]
    [InlineData("now() > 0", "A filter that compares the time cannot be used to delete events: the range says when.")]
    [InlineData("@service = 'gateway' or not (now() > 0)", "A filter that compares the time cannot be used to delete events: the range says when.")]
    [InlineData("@tr in (select @tr where @l = 'Error')", "A filter with a subquery cannot be used to delete events: what it matches changes as events are removed.")]
    [InlineData("select count(*) group by @service", "A statement cannot be used to delete events: write the filter alone.")]
    public void A_filter_a_deletion_does_not_take_is_refused_with_its_reason(string? filter, string reason)
    {
        var refused = Assert.Throws<FormatException>(() => FilterVeil.Of(filter, From.UtcTicks, To.UtcTicks));
        Assert.Equal(reason, refused.Message);
    }

    [Fact]
    public void A_filter_that_does_not_parse_is_refused_as_the_parser_says()
    {
        var parsers = Assert.Throws<FormatException>(() => CompiledFilter.Compile("@service = "));
        var refused = Assert.Throws<FormatException>(() => FilterVeil.Of("@service = ", From.UtcTicks, To.UtcTicks));
        Assert.Equal(parsers.Message, refused.Message);
    }

    [Fact]
    public void A_range_that_ends_before_it_begins_is_refused()
    {
        var refused = Assert.Throws<FormatException>(() => FilterVeil.Of("@service = 'gateway'", To.UtcTicks, From.UtcTicks));
        Assert.Equal("The range ends before it begins.", refused.Message);
        // One instant is a range.
        Assert.True(FilterVeil.Of("@service = 'gateway'", From.UtcTicks, From.UtcTicks).Hides(Event(From, "gateway")));
    }

    [Theory]
    [InlineData("now() > 0", true)]
    [InlineData("@l = 'Error' and now() > 0", true)]
    [InlineData("@l = 'Error' or (Elapsed > 3 and not (now() > 0))", true)]
    [InlineData("now() > 0 and @l = 'Error'", true)]
    [InlineData("now() > 0 or @l = 'Error'", true)]
    [InlineData("@l = 'Error' or now() > 0", true)]
    [InlineData("not (now() > 0)", true)]
    [InlineData("@l = 'Error' and not (Elapsed > 3)", false)]
    [InlineData("@l = 'Error'", false)]
    [InlineData("@t > '2026-12-12'", false)]
    [InlineData("", false)]
    public void A_filter_says_whether_it_asks_what_time_it_is(string filter, bool reads)
    {
        var compiled = CompiledFilter.Compile(filter);
        Assert.Equal(reads, compiled.ReadsTheClock);
        // A filter worked out again for a shallower index says the same.
        Assert.Equal(reads, compiled.ForIndexDepth(1).ReadsTheClock);
    }
}
