using System.Collections.Concurrent;
using System.Text.RegularExpressions;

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
/// <para><b>The linear engine's patterns have an end that matches nothing</b>
/// (<see cref="ReadByTheGeneralLoop"/>): without it .NET 10 answers some values without their last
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

    /// <exception cref="FormatException">
    /// The pattern is not a valid regex. Thrown as the parser's own error type so a bad
    /// pattern is reported the same way as any other filter syntax error — and at parse
    /// time, rather than from the middle of a result stream, which is where the static
    /// per-event call used to throw it.
    /// </exception>
    public static Regex Compile(string pattern, bool ignoreCase)
    {
        var key = (pattern, ignoreCase);
        if (Cache.TryGetValue(key, out var cached)) return cached;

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

        if (Cache.Count >= MaxCached) Cache.Clear();
        Cache[key] = built;
        return built;
    }

    /// <summary>
    /// The pattern with <c>(?:|\Z[^\n])</c> after it: nothing, or a character past the end, which no value has. It matches
    /// what the pattern alone does, its groups the same — AND IT IS NOT REDUNDANT. .NET 10 reads a pattern with a
    /// <c>\Z</c> in it by its general loop, and one without by a faster one, which is wrong where the automaton has grown to
    /// its cap: a value whose last character needs a state the automaton does not have is answered without that character.
    /// Measured, <c>a.{0,100}z</c> after 300 KB of text answered 500 values of 500 wrong, and the pattern stays in
    /// <see cref="Cache"/> until a restart.
    ///
    /// <para>After the pattern and not beside it: the engine still finds where a match may start by the pattern's own first
    /// characters. Measured over values of 80 B to 100 KB, ordinary patterns take what they took.</para>
    /// </summary>
    private static Regex ReadByTheGeneralLoop(string pattern, RegexOptions options)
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
}
