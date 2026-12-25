using Ameto.Core;

namespace Ameto.Storage;

/// <summary>
/// One service's events in one segment file, at one level: how many, and the first and the last
/// quarter-hour slot (<see cref="SegmentCountsSummary.SlotOf"/>) that may hold any.
/// </summary>
internal readonly record struct ServiceRun(string Service, LogLevel Level, int FirstSlot, int LastSlot, uint Count);

/// <summary>
/// What a segment file holds of the services a table of terms lists, by service and level, and
/// whether it holds anything else: read once from its counts summary, and true of those terms for
/// as long as the file exists, since a segment file is never changed.
///
/// <para>Only the listed services are kept apart. A store of ten thousand files that each hold
/// fifty services has half a million (file, service) pairs, and the terms name a handful of the
/// fifty: every other service goes with its file by the level's term, which one flag says.</para>
/// </summary>
internal sealed class SegmentServiceRuns
{
    public SegmentServiceRuns(ServiceRun[] runs, bool hasUnlisted = false)
    {
        Runs        = runs;
        HasUnlisted = hasUnlisted;
    }

    /// <summary>The listed services' events, one run a (service, level).</summary>
    public ServiceRun[] Runs { get; }

    /// <summary>Whether the file holds an event of a service the terms do not list, or of none.</summary>
    public bool HasUnlisted { get; }

    /// <summary>
    /// One run a (listed service, level) of the summary's cells, in the order the summary first
    /// names them. A run's name is the terms' own string for the service.
    /// </summary>
    public static SegmentServiceRuns From(SegmentCountsSummary summary, ServiceTerms terms)
    {
        var services = summary.Services;
        var index    = new Dictionary<int, int>();
        var runs     = new List<ServiceRun>();
        // Which listed service an index of this file's is: looked up once a service, not once a cell.
        var  listed      = new string?[services.Count];
        var  looked      = new bool[services.Count];
        bool hasUnlisted = false;
        // A summary counts by quarter-hours; one in a coarser resolution is taken as covering the
        // whole of each of its cells, which errs towards keeping.
        long perCell = Math.Max(1, summary.ResolutionSeconds / SegmentCountsSummary.SlotSeconds);
        foreach (ref readonly var cell in summary.Cells)
        {
            string? name = null;
            if (cell.Service < services.Count)
            {
                if (!looked[cell.Service])
                {
                    looked[cell.Service] = true;
                    listed[cell.Service] = terms.ListedName(services[cell.Service]);
                }
                name = listed[cell.Service];
            }
            if (name is null)
            {
                hasUnlisted = true;
                continue;
            }

            int first = Slot(cell.Slot * perCell);
            int last  = Slot((cell.Slot + 1L) * perCell - 1);
            int key   = (cell.Service << 8) | cell.Level;
            if (index.TryGetValue(key, out int at))
            {
                var run = runs[at];
                runs[at] = run with
                {
                    FirstSlot = Math.Min(run.FirstSlot, first),
                    LastSlot  = Math.Max(run.LastSlot, last),
                    Count     = run.Count + cell.Count,
                };
            }
            else
            {
                index[key] = runs.Count;
                runs.Add(new ServiceRun(name, (LogLevel)cell.Level, first, last, cell.Count));
            }
        }
        return new SegmentServiceRuns([.. runs], hasUnlisted);

        static int Slot(long slot) => (int)Math.Clamp(slot, int.MinValue, int.MaxValue);
    }
}

/// <summary>What a retention pass does with one segment file.</summary>
internal enum TermVerdict : byte
{
    /// <summary>Nothing in it is due to go.</summary>
    Keep,
    /// <summary>Some of its events are past their term and due to go; the rest stay: the file is written again without them.</summary>
    Rewrite,
    /// <summary>Every event in it is past its term: the file goes whole.</summary>
    Remove,
}

/// <summary>
/// The retention terms as one pass applies them, at one moment: the policy's term a level, and a
/// service's own where it has one.
///
/// <para><b>Two kinds of event in a file.</b> An event of a service with no term of its own at its
/// level goes as it always has: with its file, when the file's newest event has passed the
/// level's term (<see cref="SegmentInfo.IsExpired"/>) — never one by one. An event of a service
/// with its own term goes by its own time: once the quarter-hour it lies in is wholly past the
/// term. A file that holds any of the second kind may therefore outlive, or be outlived by, part
/// of what it holds, and is then written again without that part.</para>
///
/// <para><b>When a file is written again.</b> When it holds an event of a service with its own
/// term that is past the term by <see cref="Grace"/> or more — and then every event past its term
/// goes, whichever term that is, not only those — or when its events of the level's term are due
/// while a longer own term keeps the file. So an event with its own term lives for the term and at
/// most the grace and one pass more, and a file is written again at most once in a grace however
/// many terms run out in it.</para>
///
/// <para>Slots, not ticks, on both sides: what a file's summary counts by is what its rewrite
/// drops by, so the two always agree on which events go.</para>
/// </summary>
internal sealed class ServiceTermRuling
{
    private readonly ServiceTerms    _terms;
    private readonly RetentionPolicy _policy;
    private readonly DateTimeOffset  _now;

    /// <summary>By own days: the first slot that is not wholly past the term, and the first not past it by the grace.</summary>
    private readonly Dictionary<int, (long Horizon, long Overdue)> _slots = [];

    public ServiceTermRuling(ServiceTerms terms, RetentionPolicy policy, DateTimeOffset now, TimeSpan grace)
    {
        _terms  = terms;
        _policy = policy;
        _now    = now;
        Grace   = grace;
    }

    /// <summary>How long past its own term an event may lie before its file is written again for it.</summary>
    public TimeSpan Grace { get; }

    /// <summary>The terms this rule was made of: what a file's runs must have been read for.</summary>
    public ServiceTerms Terms => _terms;

    private (long Horizon, long Overdue) SlotsOf(int days)
    {
        if (_slots.TryGetValue(days, out var slots)) return slots;
        long horizon = _now.UtcTicks - RetentionMath.TtlOf(days).Ticks;
        slots = (SegmentCountsSummary.SlotOf(horizon), SegmentCountsSummary.SlotOf(horizon - Grace.Ticks));
        _slots[days] = slots;
        return slots;
    }

    /// <summary>What to do with a file that holds <paramref name="runs"/>.</summary>
    public TermVerdict Judge(SegmentInfo file, SegmentServiceRuns runs)
    {
        bool byLevel = file.IsExpired(_policy, _now);   // its events of the level's term: all of them, or none
        if (runs.Runs.Length == 0 && !runs.HasUnlisted) return byLevel ? TermVerdict.Remove : TermVerdict.Keep;   // an empty file

        // What the terms do not list goes by the level's term, as a listed service's empty cell does.
        bool keeps = runs.HasUnlisted && !byLevel, due = runs.HasUnlisted && byLevel;
        foreach (ref readonly var run in runs.Runs.AsSpan())
        {
            if (_terms.OwnDays(run.Service, run.Level) is not int days)
            {
                if (byLevel) due = true;
                else keeps = true;
                continue;
            }
            var (horizon, overdue) = SlotsOf(days);
            if (run.LastSlot >= horizon) keeps = true;
            if (run.FirstSlot < overdue) due = true;
        }
        return !keeps ? TermVerdict.Remove : due ? TermVerdict.Rewrite : TermVerdict.Keep;
    }

    /// <summary>Whether the file is past its level's term: the rule with no service's own term in it.</summary>
    public bool ExpiredByLevel(SegmentInfo file) => file.IsExpired(_policy, _now);

    /// <summary>
    /// Whether a file whose services cannot be told may go whole: only once its newest event has
    /// passed the longest term anything of its level could have — the level's, or any service's.
    /// </summary>
    public bool ExpiredWhoeverItHolds(SegmentInfo file) =>
        _now.UtcTicks - file.MaxTimestampTicks > LongestTermOf(file.MinLevel).Ticks;

    /// <summary>The longest term an event of the level can have: the level's, or a service's own.</summary>
    public TimeSpan LongestTermOf(LogLevel level)
    {
        var longest = _policy.GetTtl(level);
        foreach (var row in _terms.Rows)
            if (row.DaysOf(level) is int days && RetentionMath.TtlOf(days) > longest)
                longest = RetentionMath.TtlOf(days);
        return longest;
    }

    /// <summary>
    /// The rule a rewrite of <paramref name="file"/> drops its rows by: the row-by-row form of
    /// <see cref="Judge"/>, over the same slots.
    /// </summary>
    public RowDrop DropFor(SegmentInfo file) => new(this, file.IsExpired(_policy, _now));

    /// <summary>Which rows of one file a rewrite leaves out.</summary>
    internal sealed class RowDrop : MergeRowDrop
    {
        private readonly ServiceTermRuling _ruling;
        private readonly bool              _byLevel;

        // A source hands out one string a service name, so the last row's answer is most rows'.
        private string? _lastService;
        private bool    _lastKnown;
        private readonly long[] _lastHorizon = new long[ServiceTerms.Levels];   // long.MinValue: no own term at that level

        internal RowDrop(ServiceTermRuling ruling, bool byLevel)
        {
            _ruling  = ruling;
            _byLevel = byLevel;
        }

        protected override bool Drops(in SegmentEventRef ev)
        {
            if (!_lastKnown || !(ReferenceEquals(ev.ServiceName, _lastService) || string.Equals(ev.ServiceName, _lastService)))
                Look(ev.ServiceName);

            int  level   = (int)ev.Level;
            long horizon = (uint)level < (uint)_lastHorizon.Length ? _lastHorizon[level] : long.MinValue;
            return horizon == long.MinValue
                ? _byLevel
                : SegmentCountsSummary.SlotOf(ev.TimestampUtcTicks) < horizon;
        }

        private void Look(string? service)
        {
            _lastService = service;
            _lastKnown   = true;
            for (int level = 0; level < _lastHorizon.Length; level++)
                _lastHorizon[level] = _ruling._terms.OwnDays(service, (LogLevel)level) is int days
                    ? _ruling.SlotsOf(days).Horizon
                    : long.MinValue;
        }
    }
}
