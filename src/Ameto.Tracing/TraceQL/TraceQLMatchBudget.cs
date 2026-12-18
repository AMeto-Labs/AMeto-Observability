using System.Runtime.CompilerServices;

namespace Ameto.Tracing.TraceQL;

/// <summary>
/// THE TIME ONE QUERY MAY SPEND MATCHING REGULAR EXPRESSIONS, all its matches together. Past
/// <see cref="Limit"/> the query is ended with a <see cref="TraceQLException"/> that says so, names
/// its slowest match, and says what to change.
///
/// <para><b>Why, on top of <see cref="RegexPredicate.MatchTimeout"/>.</b> That clock bounds ONE match,
/// and a pattern can stay inside it and still be slow: past the automaton's state cap,
/// <c>.*a.{0,800}zz.*</c> takes 7 ms on a 10 KB value it does not match. A page reads up to ten
/// thousand spans (<c>limit × 10</c>), so one such query would match for over a minute on a thread of
/// the pool, and nothing would stop it — not even its client going away. What a query spends on its patterns is the sum of its
/// matches' times, so that is what is bounded.</para>
///
/// <para><b>One per query, made by its <see cref="SpanPredicateEvaluator"/></b>, never kept with the
/// parsed query: the alerts keep a rule's parsed query from one check to the next
/// (<c>AlertEvaluator.TraceQueryOf</c>), and a budget kept there would carry one check's spending into
/// the next. A TraceQL stream's pages are one query: the endpoint makes one budget, and each page's
/// evaluator charges it. An alert rule's span read is one query, the second ask of a read that stopped
/// at a segment it could not open included: the rule makes one budget and hands it to both asks
/// (<c>TraceQLExecutor.AggregateAsync</c>, the overload that takes one), so the two match for 5 s
/// together, not for 5 s each. The rule's own budget, 10 s for reading and
/// matching together, bounds them from outside as well. A caller outside the engine that pages one
/// query — such as the MCP trace search — hands every page the same budget the same way
/// (<c>TraceQLExecutor.ExecuteAsync</c>, the overload in nanoseconds that takes one), and the spans it
/// evaluates itself — the search reads each trace it meets whole — it evaluates through
/// <see cref="Evaluate"/>, against the same budget.</para>
///
/// <para><b>Public for that hand-over and for <see cref="Evaluate"/> alone</b>: a caller outside the
/// engine can make one, hand it on and evaluate a span against it; how it is charged, and the clock it
/// reads, are the engine's.</para>
///
/// <para><b>How a match finds it.</b> The evaluator — or <see cref="Evaluate"/> — makes it
/// <see cref="Current"/> for one span's evaluation — synchronous, so a thread-static is that span's and
/// no other's — and <see cref="RegexPredicate"/> times each match against it. A predicate evaluated with
/// neither around it is bounded by its own clock alone.</para>
///
/// <para><b>Not for two threads at once</b>: one query's matches run one after another, page after
/// page, as its evaluators do.</para>
/// </summary>
public sealed class TraceQLMatchBudget
{
    /// <summary>How long all of one query's matches may take together.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Test hook: the limit a budget made with no arguments takes — <see cref="Limit"/> unless a test
    /// turns it down. The integration tests run one at a time (their AssemblyInfo), so a test that
    /// sets it for a request to the server and puts it back in a <c>finally</c> changes no other
    /// test's queries.
    /// </summary>
    internal static TimeSpan DefaultLimit = Limit;

    /// <summary>Test hook: the clock a budget made with no arguments reads — the system's unless a test hands in its own; see <see cref="DefaultLimit"/>.</summary>
    internal static TimeProvider DefaultClock = TimeProvider.System;

    [ThreadStatic] private static TraceQLMatchBudget? t_current;

    private readonly TimeProvider _clock;
    private readonly TimeSpan     _limit;
    private readonly long         _limitStamps;   // _limit in the clock's timestamps

    private long            _spent;               // in the clock's timestamps
    private long            _matches;
    private RegexPredicate? _slowest;
    private long            _slowestStamps;
    private int             _slowestChars;

    public TraceQLMatchBudget() : this(DefaultLimit, DefaultClock) { }

    internal TraceQLMatchBudget(TimeSpan limit, TimeProvider clock)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(clock);
        _clock       = clock;
        _limit       = limit;
        // In timestamps at the clock's own frequency — not TimeSpan ticks, which are timestamps only
        // where the frequency is 1e7 (Windows), and a hundred times too few where it is 1e9 (Linux).
        _limitStamps = (long)((Int128)limit.Ticks * clock.TimestampFrequency / TimeSpan.TicksPerSecond);
    }

    /// <summary>The budget of the span being evaluated on this thread; null outside an evaluator's evaluation.</summary>
    internal static TraceQLMatchBudget? Current => t_current;

    /// <summary>Makes <paramref name="budget"/> current for one span's evaluation; returns the one it replaces, for <see cref="Leave"/>.</summary>
    internal static TraceQLMatchBudget? Enter(TraceQLMatchBudget budget)
    {
        var outer = t_current;
        t_current = budget;
        return outer;
    }

    /// <summary>Puts back what <see cref="Enter"/> replaced.</summary>
    internal static void Leave(TraceQLMatchBudget? outer) => t_current = outer;

    /// <summary>
    /// <see cref="SpanPredicate.Evaluate"/>'s three-valued answer for <paramref name="span"/>, every
    /// match made while answering it timed against this budget — as a page's evaluator times its
    /// spans' — for a caller outside the engine that evaluates spans of a query itself. This budget is
    /// current for the span alone: the one current before is put back, on the way out of a match that
    /// ended the query too.
    /// </summary>
    /// <exception cref="TraceQLException">A regular expression ran past its clock on one of the span's
    /// values, or this budget's matches ran past its limit, all together.</exception>
    public bool? Evaluate(SpanPredicate predicate, SpanRecord span)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(span);
        var outer = Enter(this);
        try     { return predicate.Evaluate(span); }
        finally { Leave(outer); }
    }

    /// <summary>The clock's reading as a match begins: what <see cref="Charge"/> takes the match's time from.</summary>
    internal long Started() => _clock.GetTimestamp();

    /// <summary>
    /// Adds the match of <paramref name="pattern"/> on a value of <paramref name="chars"/> characters,
    /// begun at <paramref name="started"/>. Past the limit, ends the query.
    /// </summary>
    /// <exception cref="TraceQLException">The query's matches have now taken longer than its limit, all together.</exception>
    internal void Charge(long started, RegexPredicate pattern, int chars)
    {
        long took = _clock.GetTimestamp() - started;
        _matches++;
        if (_slowest is null || took > _slowestStamps)
        {
            _slowest       = pattern;
            _slowestStamps = took;
            _slowestChars  = chars;
        }
        _spent += took;
        if (_spent > _limitStamps) throw Spent();
    }

    /// <summary>Test hook: the matches charged so far.</summary>
    internal long MatchesForTest => _matches;

    /// <summary>Test hook: the time charged so far.</summary>
    internal TimeSpan SpentForTest => _clock.GetElapsedTime(0, _spent);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private TraceQLException Spent() => new(
        $"The regular expressions of this query ran longer than {Said(_limit)} in all, over {_matches} matches, and "
      + $"the query was stopped; the slowest match, {SaidOfMatch(_clock.GetElapsedTime(0, _slowestStamps))}, was "
      + $"\"{_slowest!.Pattern}\" on a value of {_slowestChars} characters. A long counted repetition after .* — "
      + ".*a.{0,800}b.* — makes a pattern slow on long values: write it without one, or narrow the query with "
      + "conditions that need no pattern — service, name, duration — so that fewer values are matched");

    /// <summary>Whole seconds as seconds, anything else in whole milliseconds: integers, the same in every culture.</summary>
    private static string Said(TimeSpan t) =>
        t.Ticks >= TimeSpan.TicksPerSecond && t.Ticks % TimeSpan.TicksPerSecond == 0
            ? $"{t.Ticks / TimeSpan.TicksPerSecond} s"
            : $"{t.Ticks / TimeSpan.TicksPerMillisecond} ms";

    /// <summary>
    /// A match's time as <see cref="Said"/> says it — but one under a millisecond as "under 1 ms", not
    /// "0 ms": 5 s spent by eight thousand matches of 0.6 ms each have a slowest match well under one.
    /// </summary>
    private static string SaidOfMatch(TimeSpan t) => t.Ticks < TimeSpan.TicksPerMillisecond ? "under 1 ms" : Said(t);
}
