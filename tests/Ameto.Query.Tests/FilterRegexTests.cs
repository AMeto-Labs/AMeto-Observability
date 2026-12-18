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
        // Built, not compiled: an automaton at its cap holds some 26 MB, and the cache would keep it for the whole run.
        const string Pattern = "(a.{0,100}z)";
        var regex  = FilterRegex.Build(Pattern, ignoreCase: false);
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

    /// <summary>
    /// The end is added exactly where .NET alone answers wrong past its automaton's cap: where it does not read the pattern
    /// by its general loop. Not by the text: the last two end in a <c>$</c> that .NET drops with a branch matching nothing.
    /// (Built, not compiled, as above: twenty-six automata at their cap would hold some 700 MB for the whole run.)
    /// </summary>
    [Theory]
    [InlineData("(c.{0,100}z)$",           false)]
    [InlineData("(c.{0,100}z)\\Z",         false)]
    [InlineData("((c.{0,100}z)$)",         false)]
    [InlineData("(?i)(c.{0,100}z)$",       false)]
    [InlineData("(?s)(c.{0,100}z)$",       false)]
    [InlineData("(?-m)(c.{0,100}z)$",      false)]
    [InlineData("(?x)(c.{0,100}z) $",      false)]
    [InlineData("x$|(c.{0,100}z)",         false)]
    [InlineData("(c.{0,100}z)|$",          false)]
    [InlineData("(c.{0,100}z)(?:x|$)",     false)]
    [InlineData("(c.{0,100}z)(?#c)$",      false)]
    [InlineData("(c.{0,100}z)|x{0}$",      false)]
    [InlineData("(c.{0,100}z)\\\\?$",      false)]
    [InlineData("(c.{0,100}z)",            true)]
    [InlineData("(c.{0,100}z)\\z",         true)]
    [InlineData("(c.{0,100}z)$?",          true)]
    [InlineData("(c.{0,100}z)(?:$)?",      true)]
    [InlineData("(?m)(c.{0,100}z)$",       true)]
    [InlineData("(?m:(c.{0,100}z)$)",      true)]
    [InlineData("(c.{0,100}z)(?#c$)",      true)]
    [InlineData("(?x)(c.{0,100}z) #$",     true)]
    [InlineData("(c.{0,100}z)[$]?",        true)]
    [InlineData("(c.{0,100}z)\\$?",        true)]
    [InlineData("(c.{0,100}z)\\b",         true)]
    [InlineData("(c.{0,100}z)|[^\\s\\S]$", true)]
    [InlineData("(c.{0,100}z)|(?!)$",      true)]
    public void The_end_is_added_where_dotnet_alone_answers_wrong(string pattern, bool needsTheEnd)
    {
        var alone = new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        var built = FilterRegex.Build(pattern, ignoreCase: false);

        Assert.Equal(needsTheEnd, WrongPastTheCap(alone, pattern) > 0);
        Assert.Equal(needsTheEnd, built.ToString() != pattern);
        Assert.Equal(0, WrongPastTheCap(built, pattern));
    }

    /// <summary>What <see cref="FilterRegex.Build"/> builds is what <see cref="FilterRegex.Compile"/> keeps, built anew each time.</summary>
    [Theory]
    [InlineData("built (\\d+) ms$", false)]
    [InlineData("built (\\d+) ms",  true)]
    [InlineData("(?x) built #$",    false)]
    [InlineData("built (a)\\1",     false)]          // the other engine's
    public void Build_is_what_Compile_keeps(string pattern, bool ignoreCase)
    {
        var kept  = FilterRegex.Compile(pattern, ignoreCase);
        var built = FilterRegex.Build(pattern, ignoreCase);

        Assert.Same(kept, FilterRegex.Compile(pattern, ignoreCase));
        Assert.NotSame(built, FilterRegex.Build(pattern, ignoreCase));
        Assert.Equal(kept.ToString(), built.ToString());
        Assert.Equal(kept.Options, built.Options);
        Assert.Equal(kept.MatchTimeout, built.MatchTimeout);
    }

    /// <summary>
    /// This .NET says which loop reads a pattern, and a pattern that ends in <c>$</c> is read as it is. When another .NET
    /// stops saying, every pattern gets the end, that one is slower, and the server writes it down once; this test says so
    /// first.
    /// </summary>
    [Fact]
    public void This_dotnet_says_which_loop_reads_a_pattern()
    {
        Assert.True(FilterRegex.TheLoopIsKnown, $".NET {Environment.Version} keeps it elsewhere: see FilterRegex.ReadsByTheGeneralLoop");
        Assert.Equal("took \\d+ ms$", FilterRegex.Compile("took \\d+ ms$", ignoreCase: false).ToString());
    }

    [Fact]
    public void A_dotnet_that_does_not_say_is_written_down_once()
    {
        var logger = new CountingLogger();
        int warned = 0;
        Assert.False(FilterRegex.WarnOnce(logger, loopIsKnown: true, ref warned));
        Assert.True(FilterRegex.WarnOnce(logger, loopIsKnown: false, ref warned));
        Assert.False(FilterRegex.WarnOnce(logger, loopIsKnown: false, ref warned));
        Assert.Equal(1, logger.Warnings);
    }

    /// <summary>
    /// How many of 500 values the regex answers otherwise than the backtracking engine once its automaton is as large as it
    /// gets: each value is a stretch of the same text with a "z" after it.
    /// </summary>
    private static int WrongPastTheCap(Regex regex, string pattern)
    {
        var random = new Random(1);
        string first = Text(random, 1_000, "abcd ");
        regex.IsMatch(first);
        for (int i = 0; i < 60; i++) regex.IsMatch(Text(random, 5_000, "abcd "));

        int wrong = 0;
        for (int length = 200; length < 700; length++)
        {
            string value = first[..length] + "z";
            if (regex.IsMatch(value) != Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant)) wrong++;
        }
        return wrong;
    }

    private sealed class CountingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public int Warnings;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
                                Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning) Warnings++;
        }
    }
}
