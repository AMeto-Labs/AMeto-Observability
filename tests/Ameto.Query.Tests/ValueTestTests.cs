using Ameto.Indexing;
using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>
/// A predicate over one property, asked about a value with no event around it (<c>ValueTest</c>),
/// answers what the evaluator answers for an event whose property is that value
/// (<see cref="FilterEvaluator.HoldsFor"/>). The answers for a number and for text are written a
/// second time there, so that a column of them is judged with no box and no string made; this is
/// what holds the two writings together, value by value.
/// </summary>
public sealed class ValueTestTests
{
    private static readonly string[] Filters =
    [
        "P = 5", "P != 5", "P > 5", "P >= 404", "P < 0.5", "P <= -1", "P = 2.5", "P = 404.0", "P > 9007199254740993", "P = 9223372036854775807",
        "P = '5'", "P != '404'", "P > '4'", "P <= 'b'", "P = ''", "P = '/api/a'", "P != '/API/A'", "P >= '/api/a'", "P = 'NaN'", "P != 'NaN'",
        "P = 'true'", "P = true", "P != false", "P = 'TRUE'", "P > true", "P = '1e3'", "P = '5.0'", "P = '2,5'", "P = 'ünïcödé'",
        "P in [5, 404]", "P in ['5', '/api/a', '']", "P in [2.5, 'NaN', true]", "P in ['TRUE']", "P in ['ÜNÏCÖDÉ', 'k']",
        "P like '4%'", "P like '%4'", "P like '_'", "P like '%'", "P like '/api/_'", "P like '%.5'", "P like 'tr%'", "P like '-%'", "P like 'ünï%'", "P like '%k%'",
        "startsWith(P, '4')", "startsWith(P, '/API')", "ci_startsWith(P, '/API')", "startsWith(P, '')", "startsWith(P, '-')", "ci_startsWith(P, 'tr')",
        "contains(P, '0')", "contains(P, 'pi')", "ci_contains(P, 'PI')", "contains(P, 'E')", "ci_contains(P, 'e')", "contains(P, '.')", "ci_contains(P, 'K')",
        "endsWith(P, '4')", "endsWith(P, 'A')", "ci_endsWith(P, 'A')", "endsWith(P, '.5')", "endsWith(P, 'ue')", "ci_endsWith(P, 'É')",
        "has(P)", "isDefined(P)",
    ];

    private static readonly long[] Integers =
    [
        0, 1, -1, 4, 5, 6, 40, 44, 404, 405, 500, 1000, -5, 2, 3, 9007199254740992, 9007199254740993, 9007199254740994,
        long.MaxValue, long.MinValue, long.MaxValue - 1, 1_000_000_000_000, -404,
    ];

    private static readonly double[] Doubles =
    [
        0.0, -0.0, 0.5, -0.5, 2.5, 5.0, 4.999999999999999, 5.000000000000001, 404.0, 404.5, 1e3, 1e300, -1e300, 9007199254740992.0, 9007199254740994.0,
        9.223372036854775807e18, double.NaN, double.PositiveInfinity, double.NegativeInfinity, double.Epsilon, double.MaxValue, 0.1 + 0.2, 0.3, 1e-7, 123456789.125,
    ];

    private static readonly string[] Texts =
    [
        "", "5", "5.0", "05", " 5", "404", "4", "44", "-1", "2.5", "2,5", "1e3", "NaN", "nan", "true", "True", "TRUE", "false", "a", "b", "B",
        "/api/a", "/API/A", "/api/b", "/api/", "/api/ab", "tr", "ünïcödé", "ÜNÏCÖDÉ", "k", "K", "\u212A", "e", "E", "É", "é", "\uD83D\uDE00", "x.5",
        "9007199254740993", "9223372036854775807", new string('4', 600), new string('x', 600) + "A",
    ];

    public static TheoryData<string> AllFilters()
    {
        var data = new TheoryData<string>();
        foreach (string filter in Filters) data.Add(filter);
        return data;
    }

    [Theory]
    [MemberData(nameof(AllFilters))]
    public void TheAnswerForAValueIsTheEvaluators(string filter)
    {
        FilterNode node = FilterParser.Parse(filter);
        var test = ValueTest.TryBuild(node, out string property);
        Assert.NotNull(test);
        Assert.Equal("P", property);

        Assert.Equal(FilterEvaluator.HoldsFor(node, null),  test.ForNothing);
        Assert.Equal(FilterEvaluator.HoldsFor(node, true),  test.ForTrue);
        Assert.Equal(FilterEvaluator.HoldsFor(node, false), test.ForFalse);

        foreach (long value in Integers)
            Assert.True(FilterEvaluator.HoldsFor(node, value) == test.ForInteger(value), $"{filter}, the integer {value}");
        foreach (double value in Doubles)
            Assert.True(FilterEvaluator.HoldsFor(node, value) == test.ForDouble(value), $"{filter}, the double {value:R}");
        foreach (string value in Texts)
            Assert.True(FilterEvaluator.HoldsFor(node, value) == test.ForText(value), $"{filter}, the text '{value}'");
    }

    /// <summary>
    /// The premise of the theory above: its filters and its values do tell things apart. Every
    /// kind of value is answered both ways by some filter, and most filters answer both ways.
    /// </summary>
    [Fact]
    public void TheFiltersTellTheValuesApart()
    {
        int split = 0;
        bool integerYes = false, integerNo = false, doubleYes = false, doubleNo = false, textYes = false, textNo = false;
        foreach (string filter in Filters)
        {
            FilterNode node = FilterParser.Parse(filter);
            int yes = 0, no = 0;
            foreach (long value in Integers)   { bool holds = FilterEvaluator.HoldsFor(node, value); integerYes |= holds; integerNo |= !holds; if (holds) yes++; else no++; }
            foreach (double value in Doubles)  { bool holds = FilterEvaluator.HoldsFor(node, value); doubleYes  |= holds; doubleNo  |= !holds; if (holds) yes++; else no++; }
            foreach (string value in Texts)    { bool holds = FilterEvaluator.HoldsFor(node, value); textYes    |= holds; textNo    |= !holds; if (holds) yes++; else no++; }
            if (yes > 0 && no > 0) split++;
        }
        Assert.True(integerYes && integerNo && doubleYes && doubleNo && textYes && textNo);
        Assert.True(split >= Filters.Length - 6, $"only {split} of {Filters.Length} filters answer both ways");
    }

    /// <summary>A comparison with another property, and a node that reads no property, are not tests of one value.</summary>
    [Theory]
    [InlineData("P = Q")]
    [InlineData("free text")]
    [InlineData("P > 5 and P < 9")]
    [InlineData("not has(P)")]
    public void WhatIsNotAPredicateOverOneValueIsNotBuilt(string filter) =>
        Assert.Null(ValueTest.TryBuild(FilterParser.Parse(filter), out _));

    /// <summary>
    /// A number's text written without a string is the text <see cref="IndexValueForms.PlainText"/>
    /// makes of it: what <c>in</c>, <c>like</c> and the other text predicates read a number as.
    /// </summary>
    [Fact]
    public void ANumbersTextIsWrittenAsItIsMade()
    {
        Span<char> text = stackalloc char[IndexValueForms.MaxNumberTextChars];
        foreach (long value in Integers)
            Assert.Equal(IndexValueForms.PlainText(value), new string(text[..IndexValueForms.WritePlainText(value, text)]));
        foreach (double value in Doubles)
            Assert.Equal(IndexValueForms.PlainText(value), new string(text[..IndexValueForms.WritePlainText(value, text)]));

        var rng = new Random(20261218);
        for (int i = 0; i < 20_000; i++)
        {
            long   l = rng.NextInt64(long.MinValue, long.MaxValue);
            double d = BitConverter.Int64BitsToDouble(rng.NextInt64(long.MinValue, long.MaxValue));
            Assert.Equal(IndexValueForms.PlainText(l), new string(text[..IndexValueForms.WritePlainText(l, text)]));
            Assert.Equal(IndexValueForms.PlainText(d), new string(text[..IndexValueForms.WritePlainText(d, text)]));
        }
    }
}
