using Ameto.Core;
using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>
/// <c>@Properties['1'].ServiceId</c>: the event's properties said by name, for a name that cannot stand bare. It is the
/// same path as without the word, wherever a path is read, and a name it cannot reach is refused and not read as another.
/// </summary>
public sealed class PropertiesWordTests
{
    [Theory]
    [InlineData("@Properties['1'].ServiceId",         "['1'].ServiceId")]
    [InlineData("@Properties[1].ServiceId",           "['1'].ServiceId")]
    [InlineData("@Properties.1.ServiceId",            "['1'].ServiceId")]
    [InlineData("@Properties['0']",                   "['0']")]
    [InlineData("@Properties[0]",                     "['0']")]
    [InlineData("@properties['0']",                   "['0']")]
    [InlineData("@Properties['1']['$type']",          "['1']['$type']")]
    [InlineData("@Properties['user-id']",             "['user-id']")]
    [InlineData("@Properties[Elapsed]",               "Elapsed")]
    [InlineData("@Properties['Elapsed']",             "Elapsed")]
    [InlineData("@Properties.Elapsed",                "Elapsed")]
    [InlineData("@Properties[Order].Amount",          "Order.Amount")]
    [InlineData("@Properties[Order][Amount]",         "Order.Amount")]
    [InlineData("@Properties[Order.Amount]",          "Order.Amount")]
    [InlineData("@Properties['http.request.method']", "['http.request.method']")]
    [InlineData("@Properties[Items][0].Sku",          "Items[0].Sku")]
    [InlineData("@Properties['1'][0].Sku",            "['1'][0].Sku")]
    [InlineData("@Properties[Сумма]",                 "Сумма")]
    // A name the language has a word of its own for stands bare in these brackets.
    [InlineData("@Properties[Values]",                "['Values']")]
    [InlineData("@Properties[In]",                    "['In']")]
    [InlineData("@Properties[Limit]",                 "['Limit']")]
    [InlineData("@Properties[where].from",            "['where'].from")]
    // A property that is itself called so is reached by its name, as any other.
    [InlineData("@Properties['@Properties'].X",       "['@Properties'].X")]
    // Not the word: a longer name that begins with it.
    [InlineData("['@PropertiesOf']",                  "@PropertiesOf")]
    public void It_is_the_path_without_the_word(string said, string plain)
    {
        Assert.Equal(PathOf(plain), PathOf(said));

        // Read in a filter, in a function, on the right of a comparison, in a subquery, and in each clause of a query.
        foreach (string form in (string[])
                 ["{0} = 9", "has({0}) and not {0} in ['a', 'b']", "startsWith({0}, 'a')", "A = {0}", "fromJson({0}).a = 1", "fromXml({0}, '/a') = '1'"])
            Assert.Equal(Tree(FilterParser.Parse(string.Format(form, plain))), Tree(FilterParser.Parse(string.Format(form, said))));

        string inner = "@tr in (select {0} where {0} = 9)";
        Assert.Equal(Tree(FilterParser.ParseWithSubqueries(string.Format(inner, plain))), Tree(FilterParser.ParseWithSubqueries(string.Format(inner, said))));

        string query = "select {0}, first({0} where {0} = 9) as f from events where {0} = 9 group by {0}";
        var a = AggregationParser.ParseStatement(string.Format(query, plain)).Groups!;
        var b = AggregationParser.ParseStatement(string.Format(query, said)).Groups!;
        Assert.Equal(a.Keys[0].Property, b.Keys[0].Property);
        Assert.Equal(a.Values[0].Field!.Property, b.Values[0].Field!.Property);
        Assert.Equal(PathOf(plain), a.Keys[0].Property);
    }

    [Fact]
    public void An_event_answers_it()
    {
        var ev = Event(new()
        {
            ["0"] = "pay", ["1"] = new Dictionary<string, object?> { ["ServiceId"] = 9L, ["Tags"] = new object?[] { "a", "b" } },
            ["user-id"] = "u-1", ["Values"] = 5L, ["Message"] = "its own",
        });

        Assert.True(Holds("@Properties['0'] = 'pay' and @Properties['1'].ServiceId = 9", ev));
        Assert.True(Holds("@Properties[1].ServiceId = 9 and @Properties['user-id'] = 'u-1'", ev));
        Assert.True(Holds("@Properties[Values] = 5", ev));
        Assert.True(Holds("@Properties['1'].Tags[%] = 'b' and @Properties['1'].Tags[0] = 'a'", ev));
        Assert.False(Holds("@Properties['1'].ServiceId = 8", ev));
        Assert.False(Holds("has(@Properties['2'])", ev));
    }

    /// <summary>
    /// The lexer drops a character it has no meaning for, so <c>[$type]</c> reaches the parser as <c>[type]</c>. Read so,
    /// it would answer about another property without a word.
    /// </summary>
    [Theory]
    [InlineData("@Properties[$type] = 1")]
    [InlineData("@Properties[type$] = 1")]
    [InlineData("@Properties[$1] = 1")]
    [InlineData("@Properties[user-id] = 1")]
    [InlineData("@Properties[user id] = 1")]
    [InlineData("@Properties[] = 1")]
    [InlineData("@Properties[Order][$type] = 1")]
    public void A_name_that_needs_quotes_is_told_so(string filter)
    {
        var refused = Assert.Throws<FormatException>(() => FilterParser.Parse(filter));
        Assert.Contains("goes in quotes", refused.Message);
        Assert.Contains($"at pos {filter.LastIndexOf('[')}", refused.Message);
    }

    [Theory]
    [InlineData("@Properties = 1")]
    [InlineData("has(@Properties)")]
    [InlineData("@Properties. = 1")]
    [InlineData("@Properties in ['a']")]
    public void The_word_alone_names_no_property(string filter) =>
        Assert.Contains("Expected the name of a property after @Properties", Assert.Throws<FormatException>(() => FilterParser.Parse(filter)).Message);

    [Fact]
    public void An_event_has_no_element_to_be_any_of() =>
        Assert.Contains("Expected a property name before [%]", Assert.Throws<FormatException>(() => FilterParser.Parse("@Properties[%] = 1")).Message);

    /// <summary>
    /// <c>Message</c> is the event's template under one of its names. A property called so cannot be reached yet, and
    /// asked for outright it is refused: answered with the template it would be wrong, and nobody would know.
    /// </summary>
    [Theory]
    [InlineData("@Properties['Message'] = 'x'", "Message")]
    [InlineData("@Properties.Id = 5", "Id")]
    [InlineData("@Properties[Level] = 'x'", "Level")]
    [InlineData("@Properties['@l'] = 'x'", "@l")]
    [InlineData("@Properties['service.name'] = 'x'", "service.name")]
    [InlineData("@Properties.Exception.Type = 'x'", "Exception.Type")]
    public void A_name_of_the_events_own_field_is_not_read_as_the_field(string filter, string name)
    {
        var refused = Assert.Throws<FormatException>(() => FilterParser.Parse(filter));
        Assert.StartsWith($"{name} at pos 0 is the name of the event's own field", refused.Message);
    }

    /// <summary>What follows such a name is under it, and is a property's: <c>Message</c> the field has nothing inside.</summary>
    [Fact]
    public void What_lies_under_such_a_name_is_reached()
    {
        var ev = Event(new() { ["Message"] = new Dictionary<string, object?> { ["Kind"] = "sms" } });
        Assert.True(Holds("@Properties['Message'].Kind = 'sms'", ev));
    }

    /// <summary>The box is a search box too, and a pasted line of code is words, as it was.</summary>
    [Theory]
    [InlineData("@Properties")]
    [InlineData("value of @Properties was empty")]
    [InlineData("render @Properties[$type] failed")]
    public void In_plain_words_it_is_a_word(string text) =>
        Assert.Contains("@Properties", Assert.IsType<FreeTextNode>(FilterParser.Parse(text)).Terms);

    /// <summary>
    /// With no condition after it a name is a word, and this one is the word it was typed as: not the name without
    /// `@Properties`, and never the level of that name.
    /// </summary>
    [Theory]
    [InlineData("@Properties.Error", "@Properties.Error")]
    [InlineData("@Properties.Warning timeout", "@Properties.Warning timeout")]
    [InlineData("@Properties.Count was empty", "@Properties.Count was empty")]
    [InlineData("@Properties[Error]", "@Properties [ Error ]")]
    public void Alone_a_name_is_the_word_as_typed(string text, string terms) =>
        Assert.Equal(terms, string.Join(' ', Assert.IsType<FreeTextNode>(FilterParser.Parse(text)).Terms));

    [Theory]
    [InlineData("@l = 'Error' and @Properties")]
    [InlineData("@l = 'Error' and @Properties.Error")]
    [InlineData("@l = 'Error' and (@Properties.Error)")]
    public void Beside_a_condition_it_is_the_word_too(string text) =>
        Assert.StartsWith("@Properties", Assert.IsType<FreeTextNode>(Assert.IsType<AndNode>(FilterParser.Parse(text)).Right).Terms[0]);

    [Fact]
    public void In_brackets_beside_a_condition_it_needs_one_of_its_own() =>
        Assert.Contains("Expected a condition after the property at pos 35", Assert.Throws<FormatException>(
            () => FilterParser.Parse("@l = 'Error' and @Properties[Error]")).Message);

    /// <summary>What a rule keeps of a property reads back as the same property.</summary>
    [Theory]
    [InlineData("['1'].ServiceId", "@Properties['1'].ServiceId")]
    [InlineData("Order['user-id'][0].Sku", "@Properties.Order['user-id'][0].Sku")]
    [InlineData(@"['a\\b']['it\'s']", @"@Properties['a\\b']['it\'s']")]
    public void The_spelling_that_takes_any_name_reads_back(string path, string named)
    {
        Assert.Equal(named, PropertyPath.ToNamed(PathOf(path)));
        Assert.Equal(PathOf(path), PathOf(named));
    }

    private static string PathOf(string path) =>
        AggregationParser.ParseStatement($"select {path}, Other from events").Rows!.Columns[0].Property;

    /// <summary>The tree with every property of every node.</summary>
    private static string Tree(object? value) => value switch
    {
        null                                   => "null",
        string s                               => $"'{s}'",
        System.Collections.IEnumerable items   => $"[{string.Join(", ", items.Cast<object?>().Select(Tree))}]",
        FilterNode node                        => $"{node.GetType().Name}({string.Join(", ", node.GetType().GetProperties()
            .Select(p => $"{p.Name}: {Tree(p.GetValue(node))}"))})",
        _                                      => value.ToString()!,
    };

    private static bool Holds(string filter, LogEvent ev) => CompiledFilter.Compile(filter).Matches(ev);

    private static LogEvent Event(Dictionary<string, object?> properties) => new()
    {
        Id = new EventId(1_000, 1, 1), Timestamp = DateTimeOffset.UnixEpoch, Level = LogLevel.Information,
        MessageTemplate = "template", Properties = properties,
    };
}
