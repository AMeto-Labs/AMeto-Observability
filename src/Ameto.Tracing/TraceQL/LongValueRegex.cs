using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Ameto.Tracing.TraceQL;

/// <summary>
/// ONE PATTERN'S LINEAR-TIME ENGINE FOR LONG VALUES, held to a clock the engine itself reads too seldom.
///
/// <para><b>The gap.</b> .NET's engine looks at its clock when its automaton comes to the state cap, and after that once
/// in <see cref="RegexPredicate.ClockedRun"/> characters. Past the cap a character costs a walk of every state the value
/// may be in: next to nothing for most patterns, 15 to 28 ms where counted repetitions stand inside one another
/// (<c>(\w{0,99}){10}x</c>). Such a pattern comes to the cap in 230 to 270 ms on a fast machine, so whether a clock of
/// 250 ms had run out by then was chance, and where it had not, one value ran for 15 s.</para>
///
/// <para><b>So the first clock is a short one</b> (<see cref="FirstClock"/>), under what such a pattern needs for the
/// one character that brings it to the cap, however near it was before. Running out it is a question, not an answer: has
/// the automaton blown up, or is it only large? THE COST OF A FEW CHARACTERS TELLS (<see cref="BlowsUp"/>), not the size,
/// which is 45 to 315 MB for the ones and 225 to 318 for the others.</para>
/// <list type="bullet">
/// <item>Only large: the value is asked under the whole clock, and the automaton is KEPT. Building it can take longer
/// than the clock, and every match after is short. Dropped for its size, it was built anew at every check of an alert
/// rule, past the clock each time, and the rule never got an answer.</item>
/// <item>Blown up: the automaton is dropped, so that the next long value starts from one whose clock works.</item>
/// </list>
///
/// <para><b>Not the backtracking engine from there on</b>, though a "no" is asked of it (<see cref="Said"/>): it takes
/// a time that grows with the square or the cube of the value where a pattern has several <c>.*</c>, and
/// <c>.*select .*from .*where .{0,30}timeout.*</c>, whose "yes" is a walk of 0.03 ms here, ran past the clock on it.</para>
///
/// <para>NOT A PROOF. A pattern that first blows up tens of thousands of characters into a value is not told in time,
/// and is taken for a large one: asked under the whole clock, such a value may run on unread, as any could before. What
/// it leaves is looked at again or thrown away, so that the next value does not (<see cref="IsMatch"/>).</para>
///
/// <para>NOT FOR TWO THREADS AT ONCE: <see cref="RegexPredicate"/> asks under its lock.</para>
/// </summary>
internal sealed class LongValueRegex(string anchored, RegexOptions options, TimeSpan clock)
{
    /// <summary>
    /// What matches may allocate with the automaton surely under the engine's state cap: 125 000 nodes, each an object
    /// of its own with its entry in the engine's cache, so no less than a hundred bytes — measured over nine patterns,
    /// 41 to 70 MB when the cap is reached. An ordinary pattern's matches allocate 2 to 110 KB in all. FAR ABOVE THAT,
    /// NOT JUST ABOVE: the count of an alert rule's predicate lives as long as the process does, and a collection that
    /// runs during a match adds up to some 8 KB that the match did not allocate.
    /// </summary>
    private const long SmallAutomatonBytes = 8 << 20;

    /// <summary>
    /// What a piece of a value allocates in an automaton that has blown up, and not in one that is only large: measured
    /// over sixteen patterns, 22 MB and more against 5 MB at most. In bytes, because they do not depend on the machine.
    /// </summary>
    private const long BlownUpBytes = 10 << 20;

    /// <summary>
    /// What a match has allocated when it is one of an automaton that may have blown up, where reading the value piece by
    /// piece has not told: such ones had 225 MB and more at the cap.
    /// </summary>
    private const long MayHaveBlownUpBytes = 160 << 20;

    /// <summary>What no one match allocates unless its automaton blew up with the clock unread: 320 MB at the cap, 21 GB in such a match.</summary>
    private const long RunawayBytes = 1L << 30;

    /// <summary>
    /// Measured on a fast machine, patterns that blow up need 13 to 25 ms for the character that brings them to the cap,
    /// from an automaton as near it as one can be, and 200 and more from a new one.
    /// </summary>
    private static readonly TimeSpan FirstClock = TimeSpan.FromMilliseconds(5);

    /// <summary>
    /// How long the second look may take, on a value that has run out the whole clock: enough for a large automaton to be
    /// read over some 50 000 characters. Once for a pattern it can tell; over a longer value it may not, and then every
    /// one that runs out the clock is looked at so long.
    /// </summary>
    private static readonly TimeSpan SecondLook = TimeSpan.FromSeconds(2);

    private Regex? _regex;
    private bool   _large;     // found to be only large: under the whole clock, and kept
    private bool   _blewUp;    // has blown up on some value: never taken for a large one again
    private long   _bytes;     // what _regex's matches have allocated

    /// <summary>
    /// Whether the pattern matches the whole of <paramref name="text"/>; null when this engine cannot say: its "no" may
    /// have stopped short of the value's end, or the automaton has blown up.
    /// </summary>
    /// <exception cref="RegexMatchTimeoutException">Past the whole clock.</exception>
    public bool? IsMatch(ReadOnlySpan<char> text)
    {
        if (!_large)
        {
            try { return Said(Match(text)); }
            catch (RegexMatchTimeoutException)
            {
                // Nowhere near the cap: the value is a very long one, and that is all.
                if (_bytes < SmallAutomatonBytes) return Said(Match(new Regex(anchored, options, clock), text));

                _blewUp = _blewUp || BlowsUp(text, clock) == true;
                StartAnew(large: !_blewUp);
                if (_blewUp) return null;
            }
        }

        long before = _bytes;
        try { return Said(Match(text)); }
        catch (RegexMatchTimeoutException)
        {
            // A large automaton that took longer than the clock to build, or one that has blown up after all. Kept, the
            // second would run on unread over the next value.
            long allocated = _bytes - before;
            bool? blownUp  = BlowsUp(text, SecondLook);
            _blewUp |= blownUp == true;
            if (blownUp ?? allocated >= MayHaveBlownUpBytes) StartAnew(large: false);
            throw;
        }
        finally
        {
            if (_bytes - before >= RunawayBytes) { _blewUp = true; StartAnew(large: false); }
        }
    }

    /// <summary>
    /// "Yes" is always right. "No" is, unless the engine had its state cap behind it: then it takes the end of a thousand
    /// characters for the end of the value. It does not say so, but it cannot before it has allocated
    /// <see cref="SmallAutomatonBytes"/>, and an ordinary pattern never does.
    /// </summary>
    private bool? Said(bool matched) => matched ? true : _bytes < SmallAutomatonBytes ? false : null;

    private bool Match(ReadOnlySpan<char> text) =>
        Match(_regex ??= new Regex(anchored, options, _large ? clock : FirstClock), text);

    private bool Match(Regex regex, ReadOnlySpan<char> text)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        try     { return regex.IsMatch(text); }
        finally { _bytes += GC.GetAllocatedBytesForCurrentThread() - before; }
    }

    private void StartAnew(bool large)
    {
        _regex = null;
        _large = large;
        _bytes = 0;
    }

    /// <summary>
    /// Whether <paramref name="text"/> costs what it does in an automaton that has blown up; null when it was not read to
    /// its end in <paramref name="within"/>. It is read from its start in pieces, each a little longer than the last: what
    /// the last had is built already, so a piece costs its new characters, and no more than thirty-two of the dear ones
    /// are read, a second of them at most, and not a thousand.
    /// </summary>
    private bool? BlowsUp(ReadOnlySpan<char> text, TimeSpan within)
    {
        long started = Stopwatch.GetTimestamp();
        for (int next = 32; ; next += Math.Clamp(next / 64, 8, 32))
        {
            next = Math.Min(next, text.Length);
            long before  = _bytes;
            bool stopped = false;
            try { Match(text[..next]); }
            catch (RegexMatchTimeoutException) { stopped = true; }

            if (_bytes - before >= BlownUpBytes) return true;
            if (next == text.Length && !stopped) return false;
            if (stopped || Stopwatch.GetElapsedTime(started) >= within) return null;
        }
    }
}
