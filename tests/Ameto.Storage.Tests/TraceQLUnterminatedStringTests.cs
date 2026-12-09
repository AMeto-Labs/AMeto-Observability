using Ameto.Tracing.TraceQL;

namespace Ameto.Storage.Tests;

/// <summary>
/// AN UNCLOSED STRING IS A PARSE ERROR. The lexer stepped past an escaping backslash without
/// looking: <c>{ .a = "x\</c> — the text ending right after it — left the read position one past
/// the end, and slicing the string out threw <see cref="ArgumentOutOfRangeException"/>, which no
/// caller expects of a query: an alert rule's save check answered 500. A string the text ends
/// inside is no string the query could mean, with or without the backslash, in any of the three
/// quotes.
/// </summary>
public sealed class TraceQLUnterminatedStringTests
{
    [Theory]
    [InlineData("{ .a = \"x\\", 7)]      // ends right after the escaping backslash: the crash
    [InlineData("{ .a = \"x\\\" }", 7)]  // the escaped quote is no closing one, and the text ends
    [InlineData("{ .a = \"x", 7)]        // ends inside the string
    [InlineData("{ .a = \"", 7)]         // ends right after the opening quote
    [InlineData("{ .a = 'x\\", 7)]
    [InlineData("{ .a = `x\\", 7)]
    [InlineData("{ name = \"GET /a\" && .b = \"y\\", 26)]
    public void An_unclosed_string_is_refused_with_where_it_opened(string query, int opened)
    {
        var ex = Assert.Throws<TraceQLException>(() => TraceQLParser.Parse(query));
        Assert.Contains($"opened at position {opened} is not closed", ex.Message);
    }

    [Theory]
    [InlineData("{ .a = \"x\\\\\" }")]   // an escaped backslash, then the closing quote
    [InlineData("{ .a = \"x\\\"y\" }")]  // an escaped quote inside a closed string
    [InlineData("{ .a = \"\" }")]
    [InlineData("{ .a = 'x' && .b = `y` }")]
    public void A_closed_string_still_parses(string query) => Assert.NotNull(TraceQLParser.Parse(query));
}
