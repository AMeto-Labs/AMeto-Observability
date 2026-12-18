using System.Collections.Concurrent;
using System.Reflection;
using System.Text.RegularExpressions;
using Ameto.Core;
using Microsoft.Extensions.Logging;

namespace Ameto.Query.Filtering;

/// <summary>
/// Builds the <see cref="Regex"/> a filter node runs, ONCE, and keeps it.
///
/// <para>Every regex predicate used to call the static <c>Regex.IsMatch(input, pattern,
/// options)</c> per event: a cache probe keyed on the pattern string for each of possibly
/// millions of values, an interpreted engine, and — the part that matters — <b>no
/// timeout</b>. A pattern like <c>(a+)+$</c> against a long non-matching value is the
/// textbook catastrophic backtrack: one query, one core, indefinitely. A user typing that
/// into the search box is not an attacker, and the server should not fall over either way.</para>
///
/// <para>So patterns compile to the NON-BACKTRACKING engine, which is linear in the input
/// and cannot blow up. It does not implement backreferences or lookaround; those patterns
/// fall back to the backtracking engine, where a match timeout bounds the damage instead.
/// Only the fallback carries that timeout: the linear engine checks the clock too, and a
/// budget there would turn a big value on a loaded box into a silently missing row.</para>
///
/// <para><b>The linear engine reads every pattern by its general loop</b>
/// (<see cref="ReadByTheGeneralLoop"/>): by its faster one, .NET 10 and 11 answer some values without their last
/// character.</para>
/// </summary>
internal static class FilterRegex
{
    /// <summary>
    /// Per-VALUE budget for the fallback (backtracking) engine. Small on purpose: it is a
    /// bound on pathology, not a work allowance — a healthy pattern over a log value
    /// finishes in microseconds.
    /// </summary>
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Compiled patterns, shared across queries. Building a non-backtracking automaton is
    /// not free, and moving the compile out of the per-event path put it on the per-QUERY
    /// path. Bounded twice (<see cref="KeepWithinBudget"/>): by count, and by the memory the
    /// automata hold, which grows with the values a pattern is matched against.
    /// </summary>
    private static readonly ConcurrentDictionary<(string Pattern, bool IgnoreCase), Cached> Cache = new();
    private const int MaxCached = 256;

    /// <summary>A pattern's regex, what building it allocated, and when a filter last asked for it.</summary>
    private sealed class Cached(Regex regex, long builtBytes)
    {
        public readonly Regex Regex      = regex;
        public readonly long  BuiltBytes = builtBytes;
        /// <summary>The cache's count of asks when this was last asked for: the larger, the later. Written without a lock.</summary>
        public long LastAsked;
    }

    private static long _asks;

    /// <summary>The regex of <see cref="Build"/>, built once per pattern and kept in <see cref="Cache"/>.</summary>
    /// <exception cref="FormatException">As <see cref="Build"/>.</exception>
    public static Regex Compile(string pattern, bool ignoreCase)
    {
        var key = (pattern, ignoreCase);
        if (!Cache.TryGetValue(key, out var cached))
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var  built  = Build(pattern, ignoreCase);
            // Stamped before it is in: a compile beside this one that lets patterns go must not take it for the oldest.
            cached = Cache.GetOrAdd(key, new Cached(built, GC.GetAllocatedBytesForCurrentThread() - before)
            {
                LastAsked = Interlocked.Increment(ref _asks),
            });
            Interlocked.Increment(ref _builds);
        }
        Volatile.Write(ref cached.LastAsked, Interlocked.Increment(ref _asks));
        KeepWithinBudget(cached);
        return cached.Regex;
    }

    /// <summary>
    /// What the cache may hold, in weight (<see cref="WeightOf(Regex, long)"/>): <c>Query.RegexCacheBytes</c>, which the
    /// query executor sets; until it does, the share of this process's memory that setting derives when unset
    /// (<see cref="MemoryBudgets.RegexCacheBytes"/>). Zero keeps no pattern but the one asked for, and a value below
    /// zero is taken as zero.
    /// </summary>
    internal static long CacheBudgetBytes
    {
        get
        {
            long budget = Volatile.Read(ref _cacheBudgetBytes);
            if (budget != Unset) return budget;
            Interlocked.CompareExchange(ref _cacheBudgetBytes, MemoryBudgets.Current().RegexCacheBytes, Unset);
            return Volatile.Read(ref _cacheBudgetBytes);
        }
        set => Volatile.Write(ref _cacheBudgetBytes, Math.Max(0, value));   // never Unset, which is below zero
    }
    private const long Unset = long.MinValue;
    private static long _cacheBudgetBytes = Unset;

    /// <summary>
    /// Holds the cache to <see cref="MaxCached"/> patterns and to <see cref="CacheBudgetBytes"/> of weight. Past either,
    /// the patterns asked for longest ago go first — never <paramref name="asked"/>, which a filter is about to run —
    /// until three quarters of what was passed is left, so that the next new pattern does not evict again at once. A
    /// pattern let go stays with the queries running it, and with an alert rule or a live tail that keeps its filter.
    /// Once per pattern a query compiles, never per value: the sum reads each pattern's counts
    /// (<see cref="States"/>), some microseconds for a full cache.
    ///
    /// <para>Two compiles past the budget at once each let go of what they find over it, so the cache may be left with
    /// less than three quarters: patterns are built again sooner, nothing is answered otherwise — a query runs the regex
    /// it was handed.</para>
    /// </summary>
    private static void KeepWithinBudget(Cached asked)
    {
        long budget = CacheBudgetBytes;
        int  count  = 0;
        long total  = 0;
        foreach (var entry in Cache)
        {
            count++;
            total += WeightOf(entry.Value);
        }
        if (count <= MaxCached && total <= budget) return;

        int  keepCount = count > MaxCached ? MaxCached / 4 * 3 : int.MaxValue;
        long keepBytes = total > budget ? (budget > 0 ? budget / 4 * 3 : 0) : long.MaxValue;
        // By when each was last asked for, read once: a stamp another query writes during the sort must not move it.
        var oldestFirst = Cache.ToArray();
        var asks        = new long[oldestFirst.Length];
        for (int i = 0; i < asks.Length; i++) asks[i] = Volatile.Read(ref oldestFirst[i].Value.LastAsked);
        Array.Sort(asks, oldestFirst);
        foreach (var (key, entry) in oldestFirst)
        {
            if (count <= keepCount && total <= keepBytes) break;
            if (ReferenceEquals(entry, asked) || !Cache.TryRemove(KeyValuePair.Create(key, entry))) continue;
            count--;
            total -= WeightOf(entry);
        }
    }

    /// <summary>
    /// A pattern's weight in the cache: what building it allocated, plus what its automaton has grown to — 32 MB once it
    /// is at its cap, below it 6 KB a state of its DFA, up to that. The cap is .NET's own (<see cref="NodesAtTheCap"/>),
    /// read from the nodes its builder has made and not from its NFA: a pattern with groups has NFA states as soon as a
    /// match is asked where its groups are (<c>regexExtract</c>), its DFA far below the cap, and the DFA reaches the cap
    /// at 3 000 states for one pattern and 12 000 for another. Measured on .NET 10 and 11, the weight is about twice what
    /// an ordinary pattern holds — building one allocates that — 1.2 to 1.5 times what one grown near or to its cap holds,
    /// and up to 6.3 times for one of small states. A runtime that does not show the counts weighs the build alone
    /// (<see cref="WarnIfTheSizeIsUnknown"/>).
    /// </summary>
    internal static long WeightOf(Regex regex, long builtBytes)
    {
        var (dfa, _, nodes) = States(regex);
        long grown = nodes >= NodesAtTheCap ? GrownToTheCapBytes : Math.Min(Math.Max(dfa, 0) * BytesAState, GrownToTheCapBytes);
        return builtBytes + grown;
    }

    private static long WeightOf(Cached cached) => WeightOf(cached.Regex, cached.BuiltBytes);

    /// <summary>
    /// .NET's cap on an automaton (<c>NfaNodeCountThreshold</c> in .NET 10 and 11): once its builder has made this many
    /// nodes, the matcher adds no state to its DFA and goes on by its NFA.
    /// </summary>
    internal const int NodesAtTheCap = 125_000;

    /// <summary>The weight of an automaton at its cap: over what one holds there, measured on .NET 10 and 11.</summary>
    internal const long GrownToTheCapBytes = 32L * 1024 * 1024;

    /// <summary>The weight of a state of a DFA below its cap: over what one holds there, measured on .NET 10 and 11.</summary>
    internal const long BytesAState = 6 * 1024;

    /// <summary>For a test: how many patterns the cache holds, and their weight.</summary>
    internal static (int Count, long Weight) CachedForTest()
    {
        int  count = 0;
        long total = 0;
        foreach (var entry in Cache)
        {
            count++;
            total += WeightOf(entry.Value);
        }
        return (count, total);
    }

    /// <summary>For a test: the cache emptied, as a restart leaves it.</summary>
    internal static void ClearCacheForTest() => Cache.Clear();

    /// <summary>For a test: whether the cache holds the pattern, without asking for it.</summary>
    internal static bool CachedForTest(string pattern, bool ignoreCase) => Cache.ContainsKey((pattern, ignoreCase));

    /// <summary>For a test: the weight the cache charges a pattern it holds, without asking for it; null where it holds none.</summary>
    internal static long? WeightForTest(string pattern, bool ignoreCase) =>
        Cache.TryGetValue((pattern, ignoreCase), out var cached) ? WeightOf(cached) : null;

    /// <summary>For a test: how many patterns <see cref="Compile"/> has built since the process started.</summary>
    internal static long BuildsForTest => Interlocked.Read(ref _builds);
    private static long _builds;

    /// <summary>
    /// The regex a filter runs for the pattern, built anew and kept by nothing: what <see cref="Compile"/> keeps. A test
    /// that grows an automaton to its cap builds here, so the tens of MB it holds go with the test.
    /// </summary>
    /// <exception cref="FormatException">
    /// The pattern is not a valid regex. Thrown as the parser's own error type so a bad
    /// pattern is reported the same way as any other filter syntax error — and at parse
    /// time, rather than from the middle of a result stream, which is where the static
    /// per-event call used to throw it.
    /// </exception>
    internal static Regex Build(string pattern, bool ignoreCase)
    {
        var options = RegexOptions.CultureInvariant
                    | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);

        // The pattern ALONE first, by the interpreter, which builds no automaton: "a)|(b" is not a pattern, and is one
        // inside a group.
        try { _ = new Regex(pattern, options); }
        catch (ArgumentException ex)   // RegexParseException derives from this
        {
            throw new FormatException($"Invalid regular expression '{pattern}': {ex.Message}", ex);
        }

        Regex built;
        try
        {
            // No timeout: this engine is linear, so there is nothing to bound, and a clock
            // here would drop rows on a slow box rather than protect anything.
            built = ReadByTheGeneralLoop(pattern, options | RegexOptions.NonBacktracking);
        }
        catch (NotSupportedException)
        {
            // Backreferences, lookaround, atomic groups — the non-backtracking engine
            // refuses them at construction. The timeout is what stands in for it.
            built = new Regex(pattern, options, MatchTimeout);
        }
        return built;
    }

    /// <summary>
    /// The linear engine's regex for the pattern, read by .NET's general loop. .NET reads a pattern with a <c>\Z</c> in it
    /// (or a <c>$</c>, which is one without <c>(?m)</c>) by its general loop, and one without by a faster one, which is
    /// wrong where the automaton has grown to its cap: a value whose last character needs a state the automaton does not
    /// have is answered without that character. Measured, <c>a.{0,100}z</c> after 300 KB of text answered 500 values of
    /// 500 wrong, and the pattern stays in <see cref="Cache"/> while filters ask for it.
    ///
    /// <para>So the pattern alone where .NET says it reads it by the general loop already
    /// (<see cref="ReadsByTheGeneralLoop"/>), and the pattern with an end that matches nothing where it does not
    /// (<see cref="WithAnEndThatMatchesNothing"/>). Not by the pattern's text: <c>x|[^\s\S]$</c> ends in a <c>$</c>, and
    /// .NET drops that branch, which matches nothing, with its <c>$</c> — read alone, it is answered wrong. Alone where it
    /// may be, because the end costs a pattern of fixed length that ends in <c>$</c> the search from the end of the value:
    /// on values of 100 KB, <c>(a|b)c$</c> took 0.072 ms a value with the end and 0.0003 without it, <c>ms$</c> 0.025 and
    /// 0.0003, <c>(?i)error$</c> 0.26 and 0.0003. One of a length that varies (<c>line \d+$</c>) or that ends otherwise
    /// reads the value through either way.</para>
    ///
    /// <para>A pattern with neither <c>$</c> nor <c>Z</c> in its text has no <c>\Z</c> for .NET to find, so it gets the end
    /// without being built alone first.</para>
    /// </summary>
    private static Regex ReadByTheGeneralLoop(string pattern, RegexOptions options)
    {
        if (!MayEndAtTheEnd(pattern)) return WithAnEndThatMatchesNothing(pattern, options);
        var alone = new Regex(pattern, options);
        return KeptAlone(TheLoopIsKnown, ReadsByTheGeneralLoop(alone)) ? alone : WithAnEndThatMatchesNothing(pattern, options);
    }

    /// <summary>Whether the text has a <c>$</c> or a <c>Z</c>: the two ways a <c>\Z</c> gets into a pattern.</summary>
    internal static bool MayEndAtTheEnd(string pattern) => pattern.AsSpan().IndexOfAny('$', 'Z') >= 0;

    /// <summary>
    /// The pattern is kept alone only where this runtime is known to say which loop reads a pattern AND says the general
    /// one for this pattern. A field that is missing (null) or that a later .NET keeps with another meaning gives the end:
    /// the end is right on any .NET, only slower for some patterns.
    /// </summary>
    internal static bool KeptAlone(bool loopIsKnown, bool? readsByTheGeneralLoop) => loopIsKnown && readsByTheGeneralLoop == true;

    /// <summary>
    /// The pattern with <c>(?:|\Z[^\n])</c> after it: nothing, or a character past the end, which no value has. It matches
    /// what the pattern alone does, its groups the same, and has the <c>\Z</c> that puts it in .NET's general loop.
    ///
    /// <para>After the pattern and not beside it: the engine still finds where a match may start by the pattern's own first
    /// characters. Over values of 80 B to 2 KB, <c>timeout</c>, <c>(?i)error</c>, <c>user=\w+</c>, <c>.*Exception.*</c> and
    /// <c>[0-9a-f]{32}</c> took within 5 % of what they take alone; over values of 100 KB within 9 %, but <c>user=\w+</c>,
    /// 0.0144 ms a value against 0.0122. TraceQL measured its end at up to 1.4 times: it holds the pattern to the whole
    /// value, and its automaton reads each character to the end.</para>
    /// </summary>
    private static Regex WithAnEndThatMatchesNothing(string pattern, RegexOptions options)
    {
        const string End = @")(?:|\Z[^\n])";
        try { return new Regex("(?:" + pattern + End, options); }
        catch (ArgumentException)
        {
            // Alone it was read, so a '#' comment under (?x) runs to its end and takes the group's close along. A line
            // break ends the comment, and is nothing else to a pattern under (?x).
            return new Regex("(?:" + pattern + "\n" + End, options);
        }
    }

    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo? RegexFactory = typeof(Regex).GetField("factory", Hidden);

    /// <summary>
    /// Whether .NET reads a linear-engine regex by its general loop, as its own matcher records it (.NET 10 and 11 keep
    /// that in <c>_containsEndZAnchor</c>); null where this runtime keeps it elsewhere, and then the pattern gets the end.
    /// Reflection once per pattern built — never per value.
    /// </summary>
    internal static bool? ReadsByTheGeneralLoop(Regex regex)
    {
        object? factory = RegexFactory?.GetValue(regex);
        object? matcher = factory?.GetType().GetField("_matcher", Hidden)?.GetValue(factory);
        return matcher?.GetType().GetField("_containsEndZAnchor", Hidden)?.GetValue(matcher) as bool?;
    }

    /// <summary>
    /// States of a linear-engine regex's DFA and of its NFA, and the nodes its builder has made, as .NET 10 and 11 count
    /// them (<c>_stateCache</c>, <c>_nfaIdByCoreId</c>, <c>_builder._nodeCache</c>); -1 for a count this runtime does not
    /// show, and for a regex of the backtracking engine, which grows no automaton. The NFA has states once the DFA is at
    /// its cap, and in a pattern with groups once a match is asked where they are. Reflection that allocates nothing: the
    /// fields are looked up once per type. A runtime whose fields do not read as these gives -1 rather than an exception:
    /// the cache then weighs the build alone, and the query executor says so once (<see cref="TheSizeIsKnown"/>).
    /// </summary>
    internal static (int Dfa, int Nfa, int Nodes) States(Regex regex)
    {
        try
        {
            object? factory = RegexFactory?.GetValue(regex);
            if (factory is null) return Unknown;
            object? matcher = MatcherField.GetOrAdd(factory.GetType(), static t => t.GetField("_matcher", Hidden))?.GetValue(factory);
            if (matcher is null) return Unknown;
            var fields = CountFields.GetOrAdd(matcher.GetType(),
                static t => (t.GetField("_stateCache", Hidden), t.GetField("_nfaIdByCoreId", Hidden), t.GetField("_builder", Hidden)));
            object? builder = fields.Builder?.GetValue(matcher);
            FieldInfo? nodes = builder is null ? null : NodesField.GetOrAdd(builder.GetType(), static t => t.GetField("_nodeCache", Hidden));
            return (Count(fields.Dfa?.GetValue(matcher)), Count(fields.Nfa?.GetValue(matcher)), Count(nodes?.GetValue(builder)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Unknown;
        }

        static int Count(object? set) => set is System.Collections.ICollection c ? c.Count : -1;
    }

    private static readonly (int, int, int) Unknown = (-1, -1, -1);
    private static readonly ConcurrentDictionary<Type, FieldInfo?> MatcherField = new();
    private static readonly ConcurrentDictionary<Type, (FieldInfo? Dfa, FieldInfo? Nfa, FieldInfo? Builder)> CountFields = new();
    private static readonly ConcurrentDictionary<Type, FieldInfo?> NodesField = new();

    /// <summary>True when this runtime shows how far an automaton has grown (<see cref="States"/>).</summary>
    internal static bool TheSizeIsKnown =>
        _sizeIsKnown ??= States(new Regex("a", RegexOptions.NonBacktracking)) is (>= 0, >= 0, >= 0);
    private static bool? _sizeIsKnown;
    private static int   _sizeWarned;

    /// <summary>For a test: what <see cref="TheSizeIsKnown"/> is taken to be from here on (null: read it again), and the warning not yet written.</summary>
    internal static void TakeTheSizeAs(bool? sizeIsKnown)
    {
        _sizeIsKnown = sizeIsKnown;
        Volatile.Write(ref _sizeWarned, 0);
    }

    /// <summary>Says once per process that this runtime does not show how far an automaton has grown (<see cref="WarnOnceOfTheSize"/>).</summary>
    internal static void WarnIfTheSizeIsUnknown(ILogger logger) => WarnOnceOfTheSize(logger, TheSizeIsKnown, ref _sizeWarned);

    /// <summary>
    /// The cache then weighs a pattern by its build alone, and may hold more than its budget; nothing else says so.
    /// Returns whether it wrote.
    /// </summary>
    internal static bool WarnOnceOfTheSize(ILogger logger, bool sizeIsKnown, ref int warned)
    {
        if (sizeIsKnown || Interlocked.Exchange(ref warned, 1) != 0) return false;
        logger.LogWarning(
            "This .NET ({Version}) does not say how far its linear regex engine's automata have grown, so the cache of " +
            "the patterns filters run weighs each by what building it took, and may hold more than " +
            "Query:RegexCacheBytes. FilterRegex reads this from .NET 10 and 11.",
            Environment.Version);
        return true;
    }

    /// <summary>True when this runtime says which loop reads a pattern: <c>$</c> by the general one, <c>a</c> by the other.</summary>
    internal static bool TheLoopIsKnown =>
        _loopIsKnown ??= ReadsByTheGeneralLoop(new Regex("$", RegexOptions.NonBacktracking)) == true
                      && ReadsByTheGeneralLoop(new Regex("a", RegexOptions.NonBacktracking)) == false;
    private static bool? _loopIsKnown;
    private static int   _warned;

    /// <summary>
    /// For a test: what <see cref="TheLoopIsKnown"/> is taken to be from here on (null: read it again), and the warning
    /// not yet written. Patterns built meanwhile stay in <see cref="Cache"/> as they were built.
    /// </summary>
    internal static void TakeTheLoopAs(bool? loopIsKnown)
    {
        _loopIsKnown = loopIsKnown;
        Volatile.Write(ref _warned, 0);
    }

    /// <summary>Says once per process that this runtime does not say which loop reads a pattern (<see cref="WarnOnce"/>).</summary>
    internal static void WarnIfTheLoopIsUnknown(ILogger logger) => WarnOnce(logger, TheLoopIsKnown, ref _warned);

    /// <summary>
    /// Every pattern then gets the end, and one .NET would search from the end of a value — of fixed length, ending in
    /// <c>$</c> — is read from its start instead, which is slower; nothing else says so. Returns whether it wrote.
    /// </summary>
    internal static bool WarnOnce(ILogger logger, bool loopIsKnown, ref int warned)
    {
        if (loopIsKnown || Interlocked.Exchange(ref warned, 1) != 0) return false;
        logger.LogWarning(
            "This .NET ({Version}) does not say which loop its linear regex engine reads a pattern by, so every pattern " +
            "of a filter is given an end that keeps the general loop. A pattern of fixed length that ends in $, as ms$, " +
            "is then read from the start of each value rather than searched for from its end, and a search with one is " +
            "slower. FilterRegex reads this from .NET 10 and 11.",
            Environment.Version);
        return true;
    }
}
