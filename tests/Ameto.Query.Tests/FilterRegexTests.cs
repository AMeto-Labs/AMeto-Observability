using System.Text.RegularExpressions;
using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>
/// The expression a filter's pattern becomes matches what the pattern does, with the groups it has. .NET's linear engine
/// alone does not: past the size its automaton may grow to, it answers a value without its last character.
/// </summary>
public sealed class FilterRegexTests
{
    private static string Text(Random random, int length, string letters) =>
        string.Create(length, (random, letters), static (span, s) => { for (int i = 0; i < span.Length; i++) span[i] = s.letters[s.random.Next(s.letters.Length)]; });

    [Fact]
    public void The_last_character_counts_whatever_was_read_before()
    {
        // No other test has this pattern: the expression lives in a cache the whole process shares.
        const string Pattern = "(a.{0,100}z)";
        var regex  = FilterRegex.Compile(Pattern, ignoreCase: false);
        var random = new Random(1);
        string first = Text(random, 1_000, "abcd ");
        Assert.False(regex.IsMatch(first));                                           // its states are in the automaton
        for (int i = 0; i < 60; i++) regex.IsMatch(Text(random, 5_000, "abcd "));     // and the automaton is as large as it gets

        int wrong = 0;
        for (int length = 200; length < 700; length++)
        {
            string value = first[..length] + "z";
            var    want  = Regex.Match(value, Pattern);
            var    got   = regex.Match(value);
            if (regex.IsMatch(value) != want.Success || got.Groups[1].Value != want.Groups[1].Value) wrong++;
        }
        Assert.Equal(0, wrong);
    }

    /// <summary>The end added to a pattern is neither a match nor a group of it, however the pattern ends.</summary>
    [Theory]
    [InlineData("timeout",                 "a timeout here",  "timeout")]
    [InlineData("a|ab",                    "xab",             "a")]
    [InlineData("^(\\d+) ms$",             "125 ms",          "125 ms,125")]
    [InlineData("(?<n>a)(b)?",             "ac",              "a,-,a")]
    [InlineData("(a|b)\\s\\z",             "b\n",             "b\n,b")]          // the group was lost
    [InlineData("b\\Z",                    "b\n",             "b")]
    [InlineData("b\\z",                    "b\n",             null)]
    [InlineData("",                        "x",               "")]
    [InlineData("z\\Z[^\\n]",              "z",               null)]
    [InlineData("(?x) (a) b # to the end", "ab",              "ab,a")]
    [InlineData("(?x) (a) b#",             "ab",              "ab,a")]
    [InlineData("(?i)ERR(or)",             "Error",           "Error,or")]
    [InlineData("(a)(?=b)",                "ab",              "a,a")]            // the other engine's
    public void A_pattern_matches_what_it_says(string pattern, string value, string? groups)
    {
        var regex = FilterRegex.Compile(pattern, ignoreCase: false);
        var match = regex.Match(value);
        Assert.Equal(groups is not null, regex.IsMatch(value));
        Assert.Equal(groups, match.Success ? string.Join(",", match.Groups.Cast<Group>().Select(static g => g.Success ? g.Value : "-")) : null);
    }

    /// <summary>Read inside a group, this one would be two patterns side by side.</summary>
    [Theory]
    [InlineData("a)|(b")]
    [InlineData("[a")]
    [InlineData("a\\")]
    [InlineData("*")]
    public void A_pattern_that_is_none_is_refused(string pattern)
    {
        var ex = Assert.Throws<FormatException>(() => FilterRegex.Compile(pattern, ignoreCase: true));
        Assert.Contains($"'{pattern}'", ex.Message);
    }

    /// <summary>Patterns and values from a seed, against the engine that backtracks. (What that engine calls the first match the linear one now and then does not, with or without the end.)</summary>
    [Fact]
    public void Any_pattern_finds_what_the_backtracking_engine_finds()
    {
        string[] atoms = ["a", "b", "[ab]", ".", "\\w", "\\d", "\\s", "(a|b)", "(?:a|bc)", "\\b", "^", "$", "\\A", "\\z", "\\Z", "\n", "(b)?", "c", "(?i:B)", ""];
        string[] times = ["", "", "", "*", "+", "?", "{1,3}", "*?", "{2}"];
        var random = new Random(7);
        int asked  = 0, found = 0;
        for (int i = 0; i < 2_000; i++)
        {
            string pattern = "";
            for (int n = random.Next(1, 6); n > 0; n--) pattern += atoms[random.Next(atoms.Length)] + times[random.Next(times.Length)] + (random.Next(12) == 0 ? "|" : "");
            Regex other;
            try { other = new Regex(pattern, RegexOptions.CultureInvariant); } catch (ArgumentException) { continue; }
            var regex = FilterRegex.Compile(pattern, ignoreCase: false);
            for (int n = 0; n < 6; n++, asked++)
            {
                string value = Text(random, random.Next(0, 12), "aabbcABx1 \n\n");
                bool   want  = other.IsMatch(value);
                if (want) found++;
                Assert.True(regex.IsMatch(value) == want, $"{Regex.Escape(pattern)} on {Regex.Escape(value)} is {want}");
            }
        }
        Assert.True(asked > 5_000 && found > 1_000 && found < asked - 1_000, $"setup: {found} of {asked} found");
    }

    /// <summary>
    /// Where the match is and what each group holds, from a seed, against the pattern alone on the same engine: regexExtract
    /// reads the groups. On values this short the pattern's automaton stays small, so the pattern alone answers them right,
    /// and the end added after it must change nothing. (Not against the engine that backtracks: the first match of the two
    /// engines differs now and then, see above.)
    /// </summary>
    [Fact]
    public void Any_pattern_has_the_match_and_the_groups_the_pattern_alone_has()
    {
        string[] atoms = ["a", "b", "[ab]", ".", "\\w", "\\d", "\\s", "(a|b)", "(?:a|bc)", "\\b", "^", "$", "\\A", "\\z", "\\Z", "\n", "(b)?", "c", "(?i:B)", "", "(?<n>a+)", "((a)|b)"];
        string[] times = ["", "", "", "*", "+", "?", "{1,3}", "*?", "{2}"];
        var random = new Random(11);
        int asked  = 0, found = 0, grouped = 0;
        for (int i = 0; i < 2_000; i++)
        {
            string pattern = "";
            for (int n = random.Next(1, 6); n > 0; n--) pattern += atoms[random.Next(atoms.Length)] + times[random.Next(times.Length)] + (random.Next(12) == 0 ? "|" : "");
            Regex alone;
            try { alone = new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking); }
            catch (ArgumentException) { continue; }
            var regex = FilterRegex.Compile(pattern, ignoreCase: false);
            Assert.True(regex.Options.HasFlag(RegexOptions.NonBacktracking), $"setup: {Regex.Escape(pattern)} took the other engine");
            for (int n = 0; n < 6; n++, asked++)
            {
                string value = Text(random, random.Next(0, 12), "aabbcABx1 \n\n");
                var want = alone.Match(value);
                var got  = regex.Match(value);
                Assert.True(Shape(got) == Shape(want), $"{Regex.Escape(pattern)} on {Regex.Escape(value)}: {Shape(got)}, alone {Shape(want)}");
                if (want.Success) found++;
                if (want.Success && want.Groups.Count > 1) grouped++;
            }
        }
        Assert.True(asked > 5_000 && found > 1_000 && grouped > 500, $"setup: {found} of {asked} found, {grouped} with groups");

        // Each group by its number: whether it took part, where, and how long. The name is the number's, from the pattern.
        static string Shape(Match m) => !m.Success ? "none" : string.Join(" ", m.Groups.Cast<Group>().Select(static g => g.Success ? $"{g.Index}+{g.Length}" : "-"));
    }
}
