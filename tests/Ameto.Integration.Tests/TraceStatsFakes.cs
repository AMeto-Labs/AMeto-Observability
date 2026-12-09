using Ameto.Core;
using Ameto.Tracing;
using Ameto.Tracing.Storage;

namespace Ameto.Integration.Tests;

/// <summary>
/// What a test's trace statistics answer for a window: every span they count started in it, and
/// the whole window was read. Without it, a fake that has only whole totals answers through the
/// interface's default — every span possibly outside the window — and a rule decides only where
/// its threshold lies outside what those spans allow.
/// </summary>
internal static class ExactTraceStats
{
    public static TraceStatsRead Of(IReadOnlyList<ServiceSegmentStats> services, DateTimeOffset from, DateTimeOffset to) =>
        new(services, from.ToUnixTimeMilliseconds() * 1_000_000L, to.ToUnixTimeMilliseconds() * 1_000_000L, OutsideAtMost: 0, Unreadable: false);
}

/// <summary>
/// A store's statistics that cannot vouch for the window: the same figures, but up to
/// <paramref name="outside"/> of each service's spans — of <paramref name="service"/>'s alone, when
/// it is given, in any case — may have started outside it, or (<paramref name="unreadable"/>) part
/// of it could not be read. <see cref="Off"/>: the store's own answer. A rule they can answer reads
/// its spans when they cannot vouch for its window, from the span store its evaluator was handed.
/// </summary>
internal sealed class DoubtingTraceStats(
    ITraceStatsProvider store, uint outside = 1, bool unreadable = false, string? service = null) : ITraceStatsProvider
{
    public bool Off { get; set; }

    public QueryAvailability Availability => store.Availability;

    public Task<IReadOnlyList<ServiceSegmentStats>> GetAggregateStatsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
        => store.GetAggregateStatsAsync(from, to, ct);

    public async Task<TraceStatsRead> GetWindowStatsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        var read = await store.GetWindowStatsAsync(from, to, ct);
        if (Off) return read;
        var  services = new ServiceSegmentStats[read.Services.Count];
        long total    = read.OutsideAtMost;
        for (int i = 0; i < services.Length; i++)
        {
            var  s    = read.Services[i];
            uint more = service is null || s.ServiceName.Equals(service, StringComparison.OrdinalIgnoreCase)
                ? Math.Min(outside, s.SpanCount - Math.Min(s.OutsideAtMost, s.SpanCount))
                : 0;
            services[i] = new ServiceSegmentStats
            {
                ServiceName = s.ServiceName, SpanCount = s.SpanCount, ErrorCount = s.ErrorCount,
                MinDurationNanos = s.MinDurationNanos, MaxDurationNanos = s.MaxDurationNanos, Buckets = s.Buckets,
                OutsideAtMost = s.OutsideAtMost + more, DurationSumNanos = s.DurationSumNanos,
            };
            total += more;
        }
        return new TraceStatsRead(services, read.CoveredFromNano, read.CoveredToNano, total, read.Unreadable || unreadable);
    }
}
