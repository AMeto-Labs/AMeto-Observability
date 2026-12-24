using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>
/// <c>from</c>, a select list of fields, and <c>order by</c>: what a text means, and what it is told
/// when it means nothing.
/// </summary>
public sealed class SelectQueryParserTests
{
    private static SelectQuery Rows(string text) =>
        AggregationParser.ParseStatement(text).Rows ?? throw new Xunit.Sdk.XunitException("not a query of fields: " + text);

    private static AggregationQuery Groups(string text) =>
        AggregationParser.ParseStatement(text).Aggregation ?? throw new Xunit.Sdk.XunitException("not an aggregation: " + text);

    private static string Error(Action parse) => Assert.Throws<FormatException>(parse).Message;

    // ── from ──────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("select count(*) from events where @l = 'Error' group by @service limit 5")]
    [InlineData("select count(*) from stream where @l = 'Error' group by @service limit 5")]
    [InlineData("SELECT count(*) FROM Events WHERE @l = 'Error' GROUP BY @service LIMIT 5")]
    [InlineData("select count(*) where @l = 'Error' group by @service limit 5")]
    public void An_aggregation_reads_the_same_with_and_without_its_source(string text)
    {
        var query = AggregationParser.Parse(text);

        Assert.Equal("@l = 'Error'", query.FilterText);
        Assert.Equal("@service", Assert.Single(query.Keys).Alias);
        Assert.Equal(5, query.Limit);
        Assert.True(AggregationParser.TryParse(text, out _));
    }

    [Theory]
    [InlineData("select count(*) from spans", "'spans' at pos 21 cannot be queried yet")]
    [InlineData("select count(*) from metrics", "'metrics' at pos 21 cannot be queried yet")]
    [InlineData("select count(*) from logs", "Unknown source 'logs' at pos 21")]
    [InlineData("select count(*) from", "'from' needs a source")]
    [InlineData("select count(*) from 5", "Unknown source '5'")]
    [InlineData("from spans", "'spans' at pos 5 cannot be queried yet")]
    public void A_source_that_cannot_be_read_is_named(string text, string expected) =>
        Assert.Contains(expected, Error(() => AggregationParser.ParseStatement(text)));

    [Theory]
    [InlineData("from events where @l = 'Error'")]
    [InlineData("From Stream Where @l = 'Error'")]
    public void A_filter_may_name_its_source(string text)
    {
        var query = Rows(text);
        Assert.True(query.IsStar);
        Assert.Equal("@l = 'Error'", query.FilterText);

        // And in the search box it is the filter after it, hints and all.
        var filter = CompiledFilter.Compile(text);
        Assert.True(filter.TryGetIndexHint(out string property, out object? value));
        Assert.Equal(("@l", "Error"), (property, value));
    }

    [Theory]
    [InlineData("from stream")]                            // "…read past the end from stream…"
    [InlineData("from events")]
    [InlineData("select the cheapest plan")]
    [InlineData("select UserId")]
    [InlineData("select a user from the list")]
    [InlineData("select row from table")]
    [InlineData("order from events where")]
    // The SQL of another database, pasted to find where it was logged.
    [InlineData("SELECT o.Id, COUNT(*) FROM Orders")]
    [InlineData("SELECT Name, SUM(Total) FROM Orders GROUP BY Name")]
    [InlineData("SELECT first(name) of the list")]
    [InlineData("select list(a)")]
    [InlineData("select a, count(b)")]
    public void Ordinary_words_stay_a_search(string text)
    {
        Assert.False(AggregationParser.TryParse(text, out _));
        CompiledFilter.Compile(text);
    }

    [Theory]
    [InlineData("from spans where Name = 'x'", "cannot be queried yet")]
    [InlineData("from events where", "'where' needs a filter expression")]
    [InlineData("from events where A = 1 limit 5", "'limit' at pos 24 is a clause of a query")]
    [InlineData("from events where A = 1 group by B", "'group' at pos 24 is a clause of a query")]
    [InlineData("from events where A = 1 order by B", "'order' at pos 24 is a clause of a query")]
    [InlineData("select A, B from events", "GET /api/query")]
    [InlineData("select * from events", "GET /api/query")]
    [InlineData("select fromJson(P).a from stream where B = 1", "GET /api/query")]
    public void A_query_is_not_searched_for_as_words(string text, string expected) =>
        Assert.Contains(expected, Error(() => CompiledFilter.Compile(text)));

    // ── select … ──────────────────────────────────────────────────────────────

    [Fact]
    public void Fields_are_read_in_every_form_a_predicate_has()
    {
        var query = Rows(
            "select @t, UserId as who, ['1'].Order.Amount, Tags[0], fromJson(Payload).order.items[1]['sku'] as sku, " +
            "fromXml(Body, '/Reply/ErrorCode') as code, fromJson(Payload) from events");

        Assert.Equal(
            ["@t", "who", "1.Order.Amount", "Tags[0]", "sku", "code", "fromJson(Payload)"],
            query.Columns.Select(c => c.Alias));
        Assert.Equal(string.Join(PropertyPath.Separator, "1", "Order", "Amount"), query.Columns[2].Property);
        Assert.Equal((SelectColumnKind.Json, "Payload"), (query.Columns[4].Kind, query.Columns[4].Property));
        Assert.Equal(["order", "items", "1", "sku"], query.Columns[4].JsonPath);
        Assert.Equal((SelectColumnKind.Xml, "Body", "/Reply/ErrorCode"),
                     (query.Columns[5].Kind, query.Columns[5].Property, query.Columns[5].XPath));
        Assert.Empty(query.Columns[6].JsonPath);
        Assert.False(query.IsStar);
        Assert.Equal(SelectQuery.DefaultLimit, query.Limit);
    }

    [Theory]
    [InlineData("select * from events")]
    [InlineData("select*from events")]
    [InlineData("select *")]
    [InlineData("from events")]
    public void A_star_is_every_field(string text) => Assert.True(Rows(text).IsStar);

    [Fact]
    public void An_xpath_may_have_a_star_of_its_own() =>
        Assert.Equal("//*[@id='7']", Rows("select fromXml(Body, '//*[@id=''7'']') as x, A from events").Columns[0].XPath);

    [Fact]
    public void Order_by_takes_names_fields_and_directions()
    {
        var query = Rows(
            "select fromXml(Body, '//code') as code, A as B from events where C > 1 " +
            "order by code desc, B asc, fromJson(P).n, D limit 7");

        Assert.Equal(4, query.OrderBy.Count);
        Assert.Same(query.Columns[0], query.OrderBy[0].Column);
        Assert.Same(query.Columns[1], query.OrderBy[1].Column);     // B is the name the list gave, not the property B
        Assert.Equal(SelectColumnKind.Json, query.OrderBy[2].Column.Kind);
        Assert.Equal("D", query.OrderBy[3].Column.Property);
        Assert.Equal([true, false, false, false], query.OrderBy.Select(o => o.Descending));
        Assert.Equal("C > 1", query.FilterText);
        Assert.Equal(7, query.Limit);
    }

    [Fact]
    public void A_limit_is_held_to_the_most_a_table_may_have() =>
        Assert.Equal(SelectQuery.MaxLimit, Rows("from events limit 99999999").Limit);

    [Theory]
    [InlineData("", "Expected a query")]
    [InlineData("@l = 'Error'", "starts with 'select' or 'from'")]
    [InlineData("select", "Expected a property to select")]
    [InlineData("select A,", "Expected a property to select")]
    [InlineData("select A B from events", "Unexpected 'B' at pos 9 — expected 'from', 'where', 'order by' or 'limit'")]
    [InlineData("select A from events B", "Unexpected 'B' at pos 21 — expected 'where', 'order by' or 'limit'")]
    [InlineData("select *, A from events", "'*' before pos 8 has to stand alone")]
    [InlineData("select A, * from events", "has to stand alone")]
    [InlineData("select Elapsed * 2 from events", "has to stand alone")]
    [InlineData("select 5 from events", "Expected a property to select at pos 7, not '5'")]
    [InlineData("select Values from events", "['Values']")]
    [InlineData("select Tags[%] from events", "[%]")]
    [InlineData("select fromXml(Body, '//[') from events", "")]
    [InlineData("select A from events group by A", "'group by' at pos 21 needs an aggregate")]
    [InlineData("select A from events order A", "Expected 'by' after 'order'")]
    [InlineData("select A from events order by", "Expected a property to order by")]
    [InlineData("select A from events order by A, B, C, D, E", "At most 4 keys")]
    [InlineData("select A from events where", "'where' needs a filter expression")]
    [InlineData("select A from events limit 0", "'limit' needs a positive whole number")]
    public void A_malformed_query_says_what_is_wrong(string text, string expected) =>
        Assert.Contains(expected, Error(() => AggregationParser.ParseStatement(text)));

    /// <summary>A condition is parsed on its own, and a mistake in it is still said to be where it stands in the whole text.</summary>
    [Theory]
    [InlineData("select @t from events\nwhere @l = 'Error' ? = 'eu'")]
    [InlineData("select @t, first(A where @l = 'Error' ? = 'eu') as a from events group by @t")]
    [InlineData("select count(*) from events where @tr in (select @tr where B = 1 ? = 'eu')")]
    public void A_mistake_in_a_condition_is_placed_in_the_whole_query(string text)
    {
        int at = text.IndexOf('?');
        Assert.Contains($"pos {at}", Error(() => AggregationParser.ParseStatement(text.Replace("?", "Region"))));
    }

    [Fact]
    public void A_mistake_in_the_condition_of_an_aggregation_is_placed_too()
    {
        const string text = "select count(*) where @l = 'Error' Region = 'eu' group by @service";
        Assert.Contains($"pos {text.IndexOf("Region", StringComparison.Ordinal)}", Error(() => AggregationParser.Parse(text)));
    }

    [Fact]
    public void A_list_of_fields_has_a_bound() =>
        Assert.Contains("At most 32 fields", Error(() => AggregationParser.ParseStatement(
            "select " + string.Join(", ", Enumerable.Range(0, 33).Select(i => "A" + i)) + " from events")));

    // ── fields beside aggregates ──────────────────────────────────────────────

    [Fact]
    public void A_key_may_be_selected_and_named_there()
    {
        var query = Groups("select @service as service, Level, count(*) as n from events group by @service, @l");

        Assert.Equal(["service", "@l"], query.Keys.Select(k => k.Alias));
        Assert.Equal("n", Assert.Single(query.Aggregates).Alias);
    }

    [Fact]
    public void The_name_a_key_has_where_it_is_grouped_by_stays() =>
        Assert.Equal("svc", Assert.Single(Groups(
            "select @service as service, count(*) group by @service as svc").Keys).Alias);

    [Theory]
    [InlineData("select @service, count(*) from events", "'@service' at pos 7 is neither an aggregate nor")]
    [InlineData("select count(*), A from events group by B", "'A' at pos 17 is neither an aggregate nor")]
    [InlineData("select fromJson(P).a, count(*) group by P", "is neither an aggregate nor")]
    [InlineData("select count(*) from events order by @service", "'@service' at pos 37 is not a column of this table")]
    public void An_aggregation_selects_only_what_a_group_has(string text, string expected) =>
        Assert.Contains(expected, Error(() => AggregationParser.ParseStatement(text)));
}
