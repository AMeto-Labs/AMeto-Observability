using Ameto.Testing;
using Ameto.Tracing.TraceQL;

namespace Ameto.Integration.Tests;

/// <summary>
/// A TraceQL match budget turned down for the length of a test: every <see cref="TraceQLMatchBudget"/>
/// made meanwhile — the server's, an alert check's — takes <paramref name="limit"/> and a clock that moves
/// <paramref name="step"/> at every reading, so each match costs exactly one step on any machine. Put back
/// on <see cref="Dispose"/>. The integration tests run one at a time (AssemblyInfo), so no other test's
/// query sees it.
/// </summary>
internal sealed class MatchBudgetForTest : IDisposable
{
    private readonly TimeSpan     _limit = TraceQLMatchBudget.DefaultLimit;
    private readonly TimeProvider _clock = TraceQLMatchBudget.DefaultClock;

    public MatchBudgetForTest(TimeSpan limit, TimeSpan step)
    {
        TraceQLMatchBudget.DefaultLimit = limit;
        TraceQLMatchBudget.DefaultClock = new TickingClock(step);
    }

    public void Dispose()
    {
        TraceQLMatchBudget.DefaultLimit = _limit;
        TraceQLMatchBudget.DefaultClock = _clock;
    }

    /// <summary>
    /// A clock that moves one step at every reading on the thread that reads it: a match, timed by two
    /// readings on its own thread (the budget's Started, then its Charge, in one synchronous match), costs
    /// one step, whatever budgets on other threads read meanwhile — another request's, an alert check's.
    /// </summary>
    private sealed class TickingClock(TimeSpan step) : TimeProvider
    {
        [ThreadStatic] private static long t_now;
        private readonly long _stamps = step.Ticks * (ManualTimeProvider.NanosecondFrequency / TimeSpan.TicksPerSecond);

        public override long TimestampFrequency => ManualTimeProvider.NanosecondFrequency;
        public override long GetTimestamp() => t_now += _stamps;
    }
}
