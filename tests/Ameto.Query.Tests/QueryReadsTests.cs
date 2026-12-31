using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>
/// What a query says it looks at of a span (<see cref="QueryReads"/>), which is all a store has to hand over of it. That
/// it is enough is tested where filters and queries are: every one of <see cref="AnyValueInEveryFunctionTests"/> and
/// <see cref="SpanQueryTests"/> is asked of spans that have no more.
/// </summary>
public sealed class QueryReadsTests
{
    private static string? Attributes(IReadOnlyCollection<string>? properties) =>
        SpanFields.AttributesOf(properties) is { } keys ? string.Join(", ", keys.Order(StringComparer.Ordinal)) : null;

    [Theory]
    [InlineData("cache = 'hit'",                                                  "cache")]
    [InlineData("http.route = '/orders'",                                         "http, http.route")]      // one name, or a map and a name in it
    [InlineData("['http.route'] = '/orders'",                                     "http.route")]
    [InlineData("items[0].id = 5",                                                "items")]
    [InlineData("items[%].id = 5",                                                "items")]
    [InlineData("a = b",                                                          "a, b")]
    [InlineData("not (a > 1 or has(b)) and c in [1, 2] and a < 9",                "a, b, c")]
    [InlineData("coalesce(a, 'x', b) = 5 and concat(c, '-', d) = 'c-d'",          "a, b, c, d")]
    [InlineData("offsetIn('UTC', a) = 0",                                         "a")]
    [InlineData("fromJson(body).a.b = 5",                                         "body")]
    [InlineData("@name = 'GET' and @duration > 5 and @status = 'Error' and @kind = 'Server' and @parent = null", "")]
    [InlineData("@t > '2026-01-01' and @tr = '0123456789abcdef0123456789abcdef' and @sp = '0123456789abcdef' and @service = 'shop'", "")]
    [InlineData("",                                                               "")]
    [InlineData("cache = 'hit' and \"plain words\"",                              null)]
    public void Of_a_filter(string filter, string? attributes) =>
        Assert.Equal(attributes, Attributes(CompiledFilter.Compile(filter).PropertiesRead));

    [Theory]
    [InlineData("select * from spans",                                                                     null)]
    [InlineData("select * from spans order by a",                                                          null)]
    [InlineData("select @name, a, fromJson(b).x, fromXml(c, '/y') from spans where z = 1 order by d",       "a, b, c, d")]
    [InlineData("select count(*) from spans where z = 1",                                                  "")]
    [InlineData("select a, count(*), max(b), p95(c), count(where d = 1 and e = 2) from spans group by a",  "a, b, c, d, e")]
    [InlineData("select @tr, first(a where has(b)) from spans group by @tr",                               "a, b")]
    [InlineData("select a, count(where \"plain words\") from spans group by a",                            null)]
    public void Of_a_query(string text, string? attributes)
    {
        var statement = AggregationParser.ParseStatement(text);
        var reads     = statement.Groups is { } groups ? QueryReads.By(groups) : QueryReads.By(statement.Rows!);
        Assert.Equal(attributes, Attributes(reads));
    }

    /// <summary>What tells rows apart is given the text of a key and the service of the row, and looks at no other property.</summary>
    [Fact]
    public void Of_a_table_whose_rows_are_told_apart_no_more_than_of_any()
    {
        var group = AggregationParser.ParseStatement("select a, count(*) from spans group by a").Groups!;
        var apart = new GroupQuery { Keys = group.Keys, Values = group.Values, Columns = group.Columns, Apart = static (_, _, _, _) => null };
        Assert.Equal("a", Attributes(QueryReads.By(apart)));
    }

    private sealed class SomethingNew : FilterNode;

    [Fact]
    public void Of_a_condition_it_does_not_know_it_says_any() =>
        Assert.Null(QueryReads.By(new AndNode(new HasNode("a"), new NotNode(new SomethingNew()))));

    [Fact]
    public void A_chain_as_long_as_a_filter_may_be_is_walked_without_recursion()
    {
        FilterNode chain = new HasNode("a");
        for (int i = 0; i < 100_000; i++) chain = new OrNode(chain, new HasNode("b"));
        Assert.Equal(["a", "b"], QueryReads.By(chain)!.Order());
    }
}
