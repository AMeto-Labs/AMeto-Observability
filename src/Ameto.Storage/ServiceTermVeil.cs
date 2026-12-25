using Ameto.Core;

namespace Ameto.Storage;

/// <summary>
/// The terms of services as a reader asks them: for every listed service and level, the first
/// quarter-hour that is not wholly past the term — the slot a rewrite drops below
/// (<see cref="ServiceTermRuling.RowDrop"/>). A term is whole days and a slot is a quarter-hour,
/// so the horizons move only when the clock enters a new slot: one of these is made a slot and
/// answers every read of it. Immutable.
/// </summary>
internal sealed class ServiceTermHorizons
{
    /// <summary>No own term at the level: the event goes with its file, by the level's term.</summary>
    public const long None = long.MinValue;

    private readonly Dictionary<string, long[]> _byService;

    public ServiceTermHorizons(ServiceTerms terms, long nowSlot)
    {
        Terms   = terms;
        NowSlot = nowSlot;
        _byService = new Dictionary<string, long[]>(terms.Rows.Count, StringComparer.Ordinal);
        long latest = None;
        long now    = nowSlot * SegmentCountsSummary.SlotSeconds * SegmentCountsSummary.TicksPerSecond + SegmentCountsSummary.UnixEpochTicks;
        foreach (var row in terms.Rows)
        {
            long[]? own = null;
            for (int level = 0; level < ServiceTerms.Levels; level++)
            {
                if (row.DaysOf((LogLevel)level) is not int days) continue;
                if (own is null)
                {
                    own = new long[ServiceTerms.Levels];
                    own.AsSpan().Fill(None);
                }
                long horizon = SegmentCountsSummary.SlotOf(now - RetentionMath.TtlOf(days).Ticks);
                own[level] = horizon;
                if (horizon > latest) latest = horizon;
            }
            if (own is not null) _byService[row.Service] = own;
        }
        Latest = latest;
    }

    /// <summary>The terms these were made of.</summary>
    public ServiceTerms Terms { get; }

    /// <summary>The quarter-hour of the clock these hold for.</summary>
    public long NowSlot { get; }

    /// <summary>
    /// The latest horizon any service has at any level: an event in this slot or a later one is
    /// past no service's own term, whoever sent it.
    /// </summary>
    public long Latest { get; }

    /// <summary>The service's horizons by level, or null: it has no term of its own.</summary>
    public long[]? Of(string? service) =>
        service is not null && _byService.TryGetValue(service, out var own) ? own : null;

    /// <summary>The same for a name as a segment stores it.</summary>
    public long[]? Of(ReadOnlySpan<byte> serviceUtf8) => Of(Terms.ListedName(serviceUtf8));

    /// <summary>
    /// Whether a file that holds <paramref name="runs"/> has a row to hide; <paramref name="byLevel"/>
    /// says that the file is past its level's term.
    /// </summary>
    public bool HidesAnyOf(SegmentServiceRuns runs, bool byLevel)
    {
        if (runs.HasUnlisted && byLevel) return true;
        foreach (ref readonly var run in runs.Runs.AsSpan())
        {
            long horizon = Of(run.Service) is { } own && (uint)run.Level < (uint)own.Length ? own[(int)run.Level] : None;
            if (horizon == None ? byLevel : run.FirstSlot < horizon) return true;
        }
        return false;
    }
}

/// <summary>
/// The rows of a segment that are past their term and still in the file: what the next rewrite of
/// it will leave out (<see cref="ServiceTermRuling.RowDrop"/> — the same rule over the same
/// slots), hidden from readers meanwhile. An event of a service with its own term at its level is
/// hidden once its quarter-hour is wholly past that term; any other goes with its file, hidden
/// only when the file is past the level's term (<paramref name="byLevel"/>) and something with a
/// longer term keeps it on disk.
/// </summary>
internal sealed class ServiceTermVeil(ServiceTermHorizons horizons, bool byLevel) : EventVeil
{
    public override bool Hides(LogEvent ev) => Hides(ev.Timestamp.UtcTicks, ev.Level, horizons.Of(ev.ServiceName));

    /// <summary>The same for a row read as its header alone; <paramref name="own"/> from <see cref="OwnOf"/>.</summary>
    public bool Hides(long timestampTicks, LogLevel level, long[]? own)
    {
        long horizon = own is not null && (uint)level < (uint)own.Length ? own[(int)level] : ServiceTermHorizons.None;
        return horizon == ServiceTermHorizons.None
            ? byLevel
            : SegmentCountsSummary.SlotOf(timestampTicks) < horizon;
    }

    /// <summary>The horizons of the service a segment names in UTF-8, for <see cref="Hides(long, LogLevel, long[])"/>.</summary>
    public long[]? OwnOf(ReadOnlySpan<byte> serviceUtf8) => horizons.Of(serviceUtf8);
}
