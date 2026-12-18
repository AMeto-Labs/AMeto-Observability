using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>
/// The cache of the patterns filters run is held to a budget of memory, not to a count alone: what a pattern holds grows
/// with the values it is matched against. Each pattern is charged at its weight — what building it allocated, plus what
/// its automaton has grown to — and past the budget the patterns asked for longest ago go, down to three quarters of it.
///
/// <para>The cache is the process's, so each test empties it first and puts the budget back after. The assembly runs
/// its tests one at a time (AssemblyInfo.cs), so no other test asks it for a pattern meanwhile.</para>
/// </summary>
public sealed class FilterRegexCacheTests
{
    private const string Light   = "timeout";
    private const string Asked   = "user=\\w+";
    private const string Heavy1  = "(c.{0,100}z)";
    private const string Heavy2  = "(a.{0,100}z)";

    /// <summary>
    /// Two patterns grown below their cap, one more than the other, and two light ones; the budget is set so that the
    /// cache is over it, and letting go of the first heavy pattern leaves it within the budget but above three quarters
    /// of it. Asked for again, the light one is later than both heavy ones though it was built before them.
    ///
    /// <para>The heavy pattern asked for longest ago goes first, then the other, as three quarters are not reached
    /// without it; the light ones stay. Letting go of the heaviest first would have kept the first heavy pattern, and
    /// stopping at the budget rather than at three quarters the second; reading the first ask rather than the last, or
    /// letting go of all, the light one.</para>
    /// </summary>
    [Fact]
    public void Past_its_budget_the_cache_lets_go_of_the_patterns_asked_for_longest_ago_down_to_three_quarters()
    {
        long budget = FilterRegex.CacheBudgetBytes;
        FilterRegex.Build("warm (\\d+) ms", ignoreCase: false);        // what every pattern shares, built before
        FilterRegex.ClearCacheForTest();
        try
        {
            FilterRegex.CacheBudgetBytes = long.MaxValue;
            FilterRegex.Compile(Light, ignoreCase: false);
            Grow(FilterRegex.Compile(Heavy1, ignoreCase: false), 600);
            Grow(FilterRegex.Compile(Heavy2, ignoreCase: false), 900);
            var asked = FilterRegex.Compile(Asked, ignoreCase: false);
            FilterRegex.Compile(Light, ignoreCase: false);

            long h1 = Weight(Heavy1), h2 = Weight(Heavy2), light = Weight(Light) + Weight(Asked);
            Assert.True(h1 < h2 && h2 <= 2 * h1 && light < h1,
                $"setup: weights {h1:N0} and {h2:N0} of the heavy patterns, {light:N0} of the light ones");

            // Three quarters of it halfway between what is left without the first heavy pattern and without the second.
            FilterRegex.CacheBudgetBytes = ((h1 + h2) / 2 + light) * 4 / 3;
            Assert.True(h2 + light <= FilterRegex.CacheBudgetBytes, "setup: without the first heavy pattern the cache is within its budget");

            Assert.Same(asked, FilterRegex.Compile(Asked, ignoreCase: false));

            Assert.False(FilterRegex.CachedForTest(Heavy1, ignoreCase: false), "the pattern asked for longest ago is kept");
            Assert.False(FilterRegex.CachedForTest(Heavy2, ignoreCase: false), "the cache stopped above three quarters of its budget");
            Assert.True(FilterRegex.CachedForTest(Light, ignoreCase: false), "a pattern asked for again went by its first ask");
            Assert.True(FilterRegex.CachedForTest(Asked, ignoreCase: false), "the pattern asked for went");
            Assert.True(FilterRegex.CachedForTest().Weight <= FilterRegex.CacheBudgetBytes / 4 * 3);
        }
        finally
        {
            FilterRegex.CacheBudgetBytes = budget;
            FilterRegex.ClearCacheForTest();
        }
    }

    /// <summary>
    /// Past 256 patterns the cache keeps the 192 asked for last, where it used to let go of all of them at once; the
    /// pattern asked for is among them whatever its budget.
    /// </summary>
    [Fact]
    public void Past_256_patterns_the_cache_keeps_the_three_quarters_asked_for_last()
    {
        long budget = FilterRegex.CacheBudgetBytes;
        FilterRegex.ClearCacheForTest();
        try
        {
            FilterRegex.CacheBudgetBytes = long.MaxValue;
            for (int i = 0; i < 256; i++) FilterRegex.Compile($"event {i}", ignoreCase: false);
            Assert.Equal(256, FilterRegex.CachedForTest().Count);

            FilterRegex.Compile("event 256", ignoreCase: false);

            Assert.Equal(192, FilterRegex.CachedForTest().Count);
            for (int i = 0; i <= 256; i++)
                Assert.True(FilterRegex.CachedForTest($"event {i}", ignoreCase: false) == i >= 65, $"event {i}");

            FilterRegex.CacheBudgetBytes = 0;
            var asked = FilterRegex.Compile("event 0", ignoreCase: false);
            Assert.Equal(1, FilterRegex.CachedForTest().Count);
            Assert.Same(asked, FilterRegex.Compile("event 0", ignoreCase: false));
            Assert.Matches(asked, "event 0");
        }
        finally
        {
            FilterRegex.CacheBudgetBytes = budget;
            FilterRegex.ClearCacheForTest();
        }
    }

    /// <summary>
    /// A pattern's weight is at least what it holds, so a cache at its budget holds no more than that, and at most three
    /// times as much, so the budget is not spent on bytes no pattern holds: ordinary patterns, one with groups whose
    /// groups a match was asked for (<c>regexExtract</c>), one grown below its cap, and two grown to it — one of them with
    /// few states of its DFA there. What it holds is measured as the managed heap it keeps alive, the pattern's text and
    /// the values it is fed left out.
    ///
    /// <para>Ordinary patterns are charged about twice what they hold: building one allocates that. A pattern with groups
    /// has states of its NFA once a match is asked where they are, far below its cap, and is charged as an ordinary one.
    /// Below its cap a state of a DFA is charged 6 KB, more than one holds, so a pattern of small states, as
    /// <c>c.{0,100}z</c>'s, is charged up to 6.3 times what it holds — the safe side, and the one bound this test lets
    /// past three, with room over what was measured.</para>
    /// </summary>
    [Theory]
    [InlineData("timeout",                                            0,    50, 3, false)]
    [InlineData("(?i)(connection|socket) (reset|refused|timed out)",  0,    50, 3, false)]
    [InlineData("c(\\w+) (d)",                                        0,    50, 3, true)]
    [InlineData("(\\w+\\s){0,50}z$",                                  80,  500, 3, false)]
    [InlineData("(c.{0,100}z)",                                     1500,   50, 8, false)]
    [InlineData("(c.{100}z)$",                                        -1, 5_000, 3, false)]
    [InlineData("(c.{200}z)$",                                        -1, 5_000, 3, false)]
    public void A_patterns_weight_is_at_least_what_it_holds_and_not_far_past_it(string pattern, int dfaStates, int length, int times, bool groups)
    {
        var values = Values(dfaStates < 0 ? 60 : 3_000, length);
        FilterRegex.Build("warm (\\d+) ms", ignoreCase: false);        // what every pattern shares, built before

        // A collection here may also give back what other tests left — a pool trimmed at gen2 — so a measure outside
        // the bounds is taken again, up to three times: noise does not repeat, a weight that is wrong does.
        var (weight, held, states) = Measure(pattern, values, dfaStates, groups);
        for (int again = 0; again < 2 && !(weight >= held && weight <= times * held); again++)
            (weight, held, states) = Measure(pattern, values, dfaStates, groups);

        var (dfa, nfa, nodes) = states;
        string grown = $"{dfa} states of its DFA, {nfa} of its NFA, {nodes} nodes";
        if (dfaStates < 0) Assert.True(nodes >= FilterRegex.NodesAtTheCap && nfa > 0, $"setup: not at its cap ({grown})");
        else if (groups)   Assert.True(nodes < FilterRegex.NodesAtTheCap && nfa > 0, $"setup: no NFA of its groups ({grown})");
        else               Assert.True(nodes < FilterRegex.NodesAtTheCap && nfa == 0 && dfa >= dfaStates, $"setup: {grown}");
        Assert.True(weight >= held && weight <= times * held, $"weight {weight:N0} for {held:N0} held ({grown})");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (long Weight, long Held, (int Dfa, int Nfa, int Nodes) States) Measure(string pattern, string[] values, int dfaStates, bool groups)
    {
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }   // what gen2 gives back, given back first
        long before    = GC.GetTotalMemory(forceFullCollection: true);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        var  regex     = FilterRegex.Build(pattern, ignoreCase: false);
        long built     = GC.GetAllocatedBytesForCurrentThread() - allocated;
        foreach (var value in values)
        {
            if (dfaStates > 0 && FilterRegex.States(regex).Dfa >= dfaStates) break;
            if (!groups) { regex.IsMatch(value); continue; }
            var match = regex.Match(value);                                // as regexExtract asks: where its groups are
            if (match.Success) GC.KeepAlive(match.Groups[1].Value);
        }
        long held = GC.GetTotalMemory(forceFullCollection: true) - before;
        var states = FilterRegex.States(regex);
        long weight = FilterRegex.WeightOf(regex, built);
        GC.KeepAlive(regex);
        return (weight, held, states);
    }

    /// <summary>This .NET shows how far an automaton has grown; when another stops, the server writes it down once, and this test says so first.</summary>
    [Fact]
    public void This_dotnet_shows_how_far_an_automaton_has_grown()
    {
        Assert.True(FilterRegex.TheSizeIsKnown, $".NET {Environment.Version} keeps it elsewhere: see FilterRegex.States");
        var (dfa, nfa, nodes) = FilterRegex.States(FilterRegex.Build(Light, ignoreCase: false));
        Assert.True(dfa >= 0 && nfa == 0 && nodes > 0, $"{dfa} states of its DFA, {nfa} of its NFA, {nodes} nodes");
        Assert.Equal((-1, -1, -1), FilterRegex.States(FilterRegex.Build("built (a)\\1", ignoreCase: false)));   // the other engine's
    }

    /// <summary>
    /// This .NET's cap is where its builder has made <see cref="FilterRegex.NodesAtTheCap"/> nodes: fed value after value,
    /// a pattern goes on by its NFA from the first value that takes its nodes there, and not before. A .NET that moves
    /// its cap fails this, and the weight with it.
    /// </summary>
    [Fact]
    public void This_dotnet_goes_on_by_its_NFA_once_its_builder_has_made_the_nodes_of_its_cap()
    {
        var regex  = FilterRegex.Build("(c.{100}z)$", ignoreCase: false);
        var before = FilterRegex.States(regex);
        foreach (var value in Values(60, 5_000))
        {
            regex.IsMatch(value);
            var now = FilterRegex.States(regex);
            if (now.Nfa > 0)
            {
                Assert.True(before.Nodes < FilterRegex.NodesAtTheCap && now.Nodes >= FilterRegex.NodesAtTheCap,
                    $"{before.Nodes} nodes before its NFA, {now.Nodes} at it");
                return;
            }
            before = now;
        }
        Assert.Fail($"setup: no NFA after 60 values ({before.Dfa} states of its DFA, {before.Nodes} nodes)");
    }

    [Fact]
    public void A_dotnet_that_does_not_show_the_size_is_written_down_once()
    {
        var logger = new CountingLogger();
        int warned = 0;
        Assert.False(FilterRegex.WarnOnceOfTheSize(logger, sizeIsKnown: true, ref warned));
        Assert.True(FilterRegex.WarnOnceOfTheSize(logger, sizeIsKnown: false, ref warned));
        Assert.False(FilterRegex.WarnOnceOfTheSize(logger, sizeIsKnown: false, ref warned));
        Assert.Equal(1, logger.Warnings);
    }

    [Fact]
    public void A_dotnet_that_does_not_show_the_size_is_written_down_by_the_query_executor()
    {
        var logger = new CountingLogger();
        try
        {
            FilterRegex.TakeTheSizeAs(false);
            _ = new QueryExecutor(new NoSegments(), new SegmentIndexReaderFactory(), logger);
            _ = new QueryExecutor(new NoSegments(), new SegmentIndexReaderFactory(), logger);
            Assert.Equal(1, logger.Warnings);
        }
        finally { FilterRegex.TakeTheSizeAs(null); }
    }

    /// <summary>A budget below zero is taken as zero — the cache keeps the pattern asked for alone — and never as one not set.</summary>
    [Fact]
    public void A_budget_below_zero_is_taken_as_zero()
    {
        long budget = FilterRegex.CacheBudgetBytes;
        try
        {
            FilterRegex.CacheBudgetBytes = long.MinValue;
            Assert.Equal(0, FilterRegex.CacheBudgetBytes);
            FilterRegex.CacheBudgetBytes = -1;
            Assert.Equal(0, FilterRegex.CacheBudgetBytes);
        }
        finally { FilterRegex.CacheBudgetBytes = budget; }
    }

    /// <summary>The budget is <c>Query:RegexCacheBytes</c> where it is set, and the share of memory it derives where it is not.</summary>
    [Fact]
    public void The_query_executor_sets_the_budget_of_the_setting_or_the_one_it_derives()
    {
        long budget = FilterRegex.CacheBudgetBytes;
        try
        {
            _ = new QueryExecutor(new NoSegments(), new SegmentIndexReaderFactory(), NullLogger<QueryExecutor>.Instance,
                options: Options.Create(new ServerOptions { Query = new QueryOptions { RegexCacheBytes = 12_345_678 } }));
            Assert.Equal(12_345_678, FilterRegex.CacheBudgetBytes);

            _ = new QueryExecutor(new NoSegments(), new SegmentIndexReaderFactory(), NullLogger<QueryExecutor>.Instance,
                options: Options.Create(new ServerOptions()));
            Assert.Equal(MemoryBudgets.Current().RegexCacheBytes, FilterRegex.CacheBudgetBytes);
            Assert.InRange(FilterRegex.CacheBudgetBytes, 8L * 1024 * 1024, MemoryBudgets.RegexCacheCapBytes);
        }
        finally { FilterRegex.CacheBudgetBytes = budget; }
    }

    /// <summary>Feeds the pattern values over "abcd " until its DFA has as many states.</summary>
    private static void Grow(Regex regex, int dfaStates)
    {
        foreach (var value in Values(2_000, 50))
        {
            if (FilterRegex.States(regex).Dfa >= dfaStates) break;
            regex.IsMatch(value);
        }
        var (dfa, nfa, nodes) = FilterRegex.States(regex);
        Assert.True(dfa >= dfaStates && nfa == 0 && nodes < FilterRegex.NodesAtTheCap, $"setup: {dfa} states of its DFA, {nfa} of its NFA, {nodes} nodes");
    }

    private static long Weight(string pattern) =>
        FilterRegex.WeightForTest(pattern, ignoreCase: false) ?? throw new InvalidOperationException(pattern + " is not in the cache");

    private static string[] Values(int count, int length)
    {
        var random = new Random(1);
        var values = new string[count];
        for (int i = 0; i < count; i++)
            values[i] = string.Create(length, random, static (span, r) => { for (int j = 0; j < span.Length; j++) span[j] = "abcd "[r.Next(5)]; });
        return values;
    }

    private sealed class NoSegments : ISegmentProvider
    {
        public IReadOnlyList<SegmentInfo> GetSegments(DateTimeOffset? from, DateTimeOffset? to) => [];
        public IHotTierReader OpenHotTierReader() => throw new NotSupportedException("a test of the constructor reads nothing");
    }

    private sealed class CountingLogger : Microsoft.Extensions.Logging.ILogger<QueryExecutor>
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
