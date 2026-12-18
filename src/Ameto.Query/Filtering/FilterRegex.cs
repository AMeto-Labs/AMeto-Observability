using System.Collections.Concurrent;
using System.Reflection;
using System.Text.RegularExpressions;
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
    /// path — where live tail re-compiles the same filter four times a second, per client.
    /// Bounded and cleared wholesale rather than evicted: the population is the set of
    /// distinct patterns a deployment actually searches with, and it is small.
    /// </summary>
    private static readonly ConcurrentDictionary<(string Pattern, bool IgnoreCase), Regex> Cache = new();
    private const int MaxCached = 256;

    /// <summary>The regex of <see cref="Build"/>, built once per pattern and kept in <see cref="Cache"/>.</summary>
    /// <exception cref="FormatException">As <see cref="Build"/>.</exception>
    public static Regex Compile(string pattern, bool ignoreCase)
    {
        var key = (pattern, ignoreCase);
        if (Cache.TryGetValue(key, out var cached)) return cached;

        var built = Build(pattern, ignoreCase);
        if (Cache.Count >= MaxCached) Cache.Clear();
        Cache[key] = built;
        return built;
    }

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
    /// 500 wrong, and the pattern stays in <see cref="Cache"/> until a restart.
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
