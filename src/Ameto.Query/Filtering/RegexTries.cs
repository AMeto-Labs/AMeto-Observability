using System.Text.RegularExpressions;

namespace Ameto.Query.Filtering;

/// <summary>
/// What one read of the events spends on the patterns that may run out of time, and what it could not decide by them.
///
/// <para>Only a pattern of the backtracking engine has a clock (<see cref="FilterRegex"/>), and the clock counts the wall,
/// not the work: on a loaded machine an ordinary value may run out of it. So a value of up to <see cref="ShortText"/>
/// characters is read again, <see cref="Attempts"/> times in all, and a whole query repeats
/// <see cref="RegexRepeats.Most"/> times at most: a pattern that is slow by itself runs out on every value, and repeating
/// each would make the query three times as long. A longer value is not read again: there the pattern itself is slow.</para>
///
/// <para>A value nothing was learned of is neither a match nor a mismatch. The rows it leaves undecided are counted
/// (<see cref="Undecided"/>) and are not shown, and the answer says that it is a part.</para>
///
/// <para>The segments of a read are looked through side by side, so the counts are kept with <see cref="Interlocked"/>.
/// They are touched only after a pattern has run out of time.</para>
/// </summary>
/// <param name="repeats">The repeats of the query this filter is one of the filters of; its own when it is the only one.</param>
internal sealed class RegexTries(RegexRepeats? repeats = null)
{
    /// <summary>How often one value is read before it is given up.</summary>
    internal const int Attempts = 3;

    /// <summary>The longest value, in characters, that is read again.</summary>
    internal const int ShortText = 65_536;

    private long _undecided;

    /// <summary>What is left of the query's repeats: shared with its other filters.</summary>
    public RegexRepeats Repeats { get; } = repeats ?? new RegexRepeats();

    /// <summary>For a test: whether this reading of a value, counted from 1, runs out of time before it begins.</summary>
    internal Func<string, int, bool>? RunsOutForTest { get; set; }

    /// <summary>Events no answer was found for.</summary>
    public long Undecided => Interlocked.Read(ref _undecided);

    /// <summary>Counts an event no answer was found for.</summary>
    public void CountUndecided() => Interlocked.Increment(ref _undecided);

    /// <summary>
    /// Whether the pattern matches the text; null when it ran out of time. Without <paramref name="tries"/> the text is
    /// read once.
    /// </summary>
    public static bool? IsMatch(Regex pattern, string text, RegexTries? tries)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                tries?.RunOutIfAsked(pattern, text, attempt);
                return pattern.IsMatch(text);
            }
            catch (RegexMatchTimeoutException)
            {
                if (tries is null || !tries.MayRepeat(text, attempt)) return null;
            }
        }
    }

    /// <summary>The pattern's first match in the text, as <see cref="IsMatch"/>.</summary>
    public static Match? Match(Regex pattern, string text, RegexTries? tries)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                tries?.RunOutIfAsked(pattern, text, attempt);
                return pattern.Match(text);
            }
            catch (RegexMatchTimeoutException)
            {
                if (tries is null || !tries.MayRepeat(text, attempt)) return null;
            }
        }
    }

    private bool MayRepeat(string text, int attempt) =>
        attempt < Attempts && text.Length <= ShortText && Repeats.TryTake();

    private void RunOutIfAsked(Regex pattern, string text, int attempt)
    {
        if (RunsOutForTest is { } runsOut && runsOut(text, attempt))
            throw new RegexMatchTimeoutException(text, pattern.ToString(), pattern.MatchTimeout);
    }
}

/// <summary>
/// How often a query may read a value again that a pattern ran out of time on: one budget for all its filters — its
/// subqueries', its own, and those of single columns.
/// </summary>
internal sealed class RegexRepeats
{
    internal const int Most = 16;

    private int _taken;

    public bool TryTake() => Interlocked.Increment(ref _taken) <= Most;
}
