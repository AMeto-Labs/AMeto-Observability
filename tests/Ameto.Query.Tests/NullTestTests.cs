using Ameto.Core;
using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>
/// SQL's <c>is null</c> and <c>is not null</c> in a query. Read as a filter alone, <c>UserId is not null</c> is four words
/// to search for, and the query answered with no rows and no reason.
/// </summary>
public sealed class NullTestTests
{
    private static LogEvent Event(params (string Key, object? Value)[] props) => new()
    {
        Id              = new EventId(0u, 1u),
        Timestamp       = new DateTimeOffset(2026, 8, 24, 12, 0, 0, TimeSpan.Zero),
        Level           = LogLevel.Information,
        MessageTemplate = "evt",
        Properties      = props.ToDictionary(p => p.Key, p => p.Value),
    };

    private static readonly LogEvent With    = Event(("UserId", "u-1"), ("Body", "<R><Code>7</Code></R>"), ("Payload", """{"id":5}"""), ("Order", new Dictionary<string, object?> { ["is"] = "x" }));
    private static readonly LogEvent Without = Event(("Other", "x"), ("Body", "<R/>"), ("Payload", "{}"));

    private static string Where(string condition) =>
        AggregationParser.ParseStatement($"select @t from events where {condition}").Rows!.FilterText!;

    [Theory]
    [InlineData("UserId is not null", true)]
    [InlineData("UserId IS NOT NULL", true)]
    [InlineData("UserId  is   not\nnull", true)]
    [InlineData("UserId is null", false)]
    [InlineData("not UserId is null", true)]
    [InlineData("(UserId is null)", false)]
    [InlineData("@Properties['UserId'] is not null", true)]
    [InlineData("['UserId'] is not null", true)]
    [InlineData("fromXml(Body, '/R/Code') is not null", true)]
    [InlineData("fromXml(Body, '/R/Code') is null", false)]
    [InlineData("fromJson(Payload).id is not null", true)]
    [InlineData("Order.is is not null", true)]
    [InlineData("Order.is is null", false)]
    [InlineData("UserId is not null and @l = 'Information'", true)]
    [InlineData("Other is null and UserId is not null", true)]
    public void It_is_the_test_a_filter_writes_with_an_operator(string condition, bool with)
    {
        var filter = CompiledFilter.Compile(Where(condition));

        Assert.Equal(with, filter.Matches(With));
        Assert.Equal(!with, filter.Matches(Without));
    }

    [Fact]
    public void The_text_after_it_keeps_its_place()
    {
        Assert.Equal("UserId !=     null and Region = 'is null'", Where("UserId is not null and Region = 'is null'"));
        Assert.Equal("UserId =  null", Where("UserId is null"));

        var error = Assert.Throws<FormatException>(() => Where("UserId is not null and Region = "));
        var same  = Assert.Throws<FormatException>(() => Where("UserId !=     null and Region = "));
        Assert.Equal(same.Message, error.Message);
    }

    [Fact]
    public void It_stands_in_every_condition_of_a_query()
    {
        var groups = AggregationParser.ParseStatement(
            "select @l, first(Body where UserId is not null) as body from events where UserId is not null group by @l").Groups!;
        Assert.Equal("UserId !=     null", groups.FilterText);
        var body = Assert.Single(groups.Values, v => v.Kind == GroupValueKind.First);
        Assert.True(body.Where!.Matches(With));
        Assert.False(body.Where!.Matches(Without));

        // Without it the refusal says the subquery does not end where it should.
        Assert.Contains("needs a query of its own", Assert.Throws<FormatException>(
            () => FilterParser.Parse("@tr in (select @tr where UserId is not null)")).Message);
        Assert.NotNull(FilterParser.ParseWithSubqueries("@tr in (select @tr where UserId is not null)"));
    }

    [Theory]
    [InlineData("from events where UserId is not null")]
    [InlineData("@l = 'Information' and UserId is not null")]
    public void A_filter_that_is_certainly_an_expression_may_say_it(string filter)
    {
        Assert.True(CompiledFilter.Compile(filter).Matches(With));
        Assert.False(CompiledFilter.Compile(filter).Matches(Without));
    }

    /// <summary>The search box is where people paste an exception's message.</summary>
    [Theory]
    [InlineData("value is null")]
    [InlineData("Parameter is not null")]
    [InlineData("the reference is null here")]
    public void In_the_search_box_they_are_words(string text)
    {
        var words = Assert.IsType<FreeTextNode>(FilterParser.Parse(text));
        Assert.Equal(text.Split(' '), words.Terms);
    }
}
