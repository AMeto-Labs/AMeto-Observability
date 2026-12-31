namespace Ameto.Core;

/// <summary>The window a request gets when it names only its end.</summary>
public static class QueryWindow
{
    /// <summary>The day before <paramref name="to"/>, in UTC, or the start of the calendar where it has none.</summary>
    public static DateTimeOffset DayBefore(DateTimeOffset to) =>
        to.UtcTicks >= TimeSpan.TicksPerDay ? to.ToUniversalTime().AddDays(-1) : DateTimeOffset.MinValue;
}
