using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Ameto.Core;
using Ameto.Metrics;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;

// Two LogLevels are in scope (ours and the logging framework's); in this file the level of
// a LOG EVENT is the one that matters.
using LogLevel = Ameto.Core.LogLevel;

namespace Ameto.Alerts;

/// <summary>
/// Periodic, unified evaluator for log / metric / trace alert rules.
///
/// Every <see cref="EvalInterval"/> it computes one numeric value per enabled rule,
/// compares it to the threshold, and drives a state machine:
/// OK → (condition true) → Pending → (held for <c>For</c>) → Firing → (condition false) → OK.
/// Firing/resolve transitions are dispatched to channels (unless silenced) and recorded
/// in the in-memory history ring.
/// </summary>
public sealed partial class AlertEvaluator : IAsyncDisposable
{
    private static readonly TimeSpan EvalInterval = TimeSpan.FromSeconds(15);
    private const int HistoryCapacity = 2_000;

    /// <summary>
    /// Test seam: the loop's interval for an evaluator constructed while this is set — the production
    /// <see cref="EvalInterval"/> is fifteen seconds, which no test that watches the loop go round can
    /// wait for. An <see cref="AsyncLocal{T}"/>, read in the constructor; null in production.
    /// </summary>
    internal static readonly AsyncLocal<TimeSpan?> EvalIntervalForTest = new();

    private readonly TimeSpan _evalInterval;

    private readonly AlertRuleStore        _store;
    private readonly AlertDispatcher       _dispatcher;
    private readonly AlertPersistence      _persist;
    private readonly IQueryExecutor        _logQuery;
    /// <summary>For the header-only count path — see <see cref="HeaderCountAsync"/>.</summary>
    private readonly StorageEngine         _storage;
    private readonly IMetricAggregator     _metrics;
    private readonly ITraceStatsProvider   _traceStats;
    /// <summary>The span store a TraceQL rule reads; null only for a host without one (a test).</summary>
    private readonly ITraceProvider?       _traces;
    private readonly ITraceSummaryProvider? _traceLists;
    private readonly ILogger<AlertEvaluator> _logger;

    /// <summary>
    /// The clock the unavailable-store warning is rate-limited on. A seam, so that "a second line
    /// after a minute" is a test that advances a clock rather than one that waits a minute.
    /// </summary>
    private readonly TimeProvider _time;

    /// <summary><see cref="AlertEvaluatorOptions.EvaluateOnDegradedStore"/>: whether a Degraded store's answers are acted on.</summary>
    private readonly bool _evaluateOnDegraded;

    /// <summary>The server's search slots (QueryGuard), which every read of the log store takes; null = no limit.</summary>
    private readonly IAlertSearchGate? _gate;

    /// <summary>
    /// The rules' own states — of the rules not split by groups — by rule id. A state's row is
    /// written by one writer at a time, under the state itself (<see cref="MutableState.Dropped"/>).
    /// </summary>
    private readonly ConcurrentDictionary<string, MutableState> _states = new();

    /// <summary>
    /// Each rule as the cycles last read it, by id — the store's at the start for a rule no cycle has
    /// read yet: a rule deleted since is closed with it, its channels among it
    /// (<see cref="CloseDeletedRules"/>). Read and written by the evaluating thread.
    /// </summary>
    private readonly ConcurrentDictionary<string, AlertRule> _rulesSeen = new();

    /// <summary>The groups of the rules split by groups, by rule id. See <see cref="RuleGroups"/>.</summary>
    private readonly ConcurrentDictionary<string, RuleGroups> _groups = new();

    /// <summary>Why a rule is not evaluated — its filter no longer parses — by rule id.</summary>
    private readonly ConcurrentDictionary<string, string> _ruleErrors = new();

    /// <summary>The rules the checks have been passing by, why and since when, by rule id (see <see cref="AlertStateSnapshot.Skipped"/>).</summary>
    private readonly ConcurrentDictionary<string, (AlertSkip Skip, AlertSource Source, string? Filter)> _skipped = new();
    private readonly ConcurrentDictionary<string, AlertSilence> _silences = new();
    private readonly ConcurrentDictionary<string, MaintenanceWindow> _maintenance = new();

    /// <summary>
    /// Each saved log rule's filter, compiled once and kept between its checks, by rule id (<see cref="FilterOf"/>); its
    /// <see cref="CompiledFilter.Expression"/> is the text it was compiled from. A check that finds the same text runs it
    /// as it is, so the regexes in it are not built and grown again, however the filters' regex cache has let them go.
    /// Not kept for a filter that compares <c>@t</c> to a literal (<see cref="FilterOf"/>). Replaced when the text
    /// changes; gone when the rule is disabled, deleted, or no longer a log rule (<see cref="ForgetDeletedRules"/>).
    /// Written by the checks alone, never by a preview or a history check: they read a draft, and the editor's draft
    /// carries the saved rule's id with a filter that is not saved.
    /// </summary>
    private readonly ConcurrentDictionary<string, CompiledFilter> _ruleFilters = new();

    /// <summary>Test hook: the filter a saved rule keeps between its checks (<see cref="_ruleFilters"/>), or null.</summary>
    internal CompiledFilter? RuleFilterForTest(string ruleId) => _ruleFilters.GetValueOrDefault(ruleId);
    private readonly AlertHistoryEntry[]   _history = new AlertHistoryEntry[HistoryCapacity];
    private readonly object                _histLock = new();
    private int _histCount, _histHead;

    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    // 0 = live, 1 = disposed. Guards against the multiple DisposeAsync calls at
    // host shutdown (see DisposeAsync).
    private int _disposed;

    /// <summary>The one teardown; every later DisposeAsync waits for it.</summary>
    private readonly SharedTeardown _teardown = new();

    /// <summary>
    /// 1 once the host has begun stopping (<see cref="StopEvaluating"/>) or this evaluator is being
    /// disposed. From then on no cycle starts and — the half that matters — no value already being
    /// computed is APPLIED: the engines behind it are about to answer empty, and an empty answer is
    /// a 0 that resolves every firing "&gt;" rule. See <see cref="EvaluateAllAsync"/>.
    /// </summary>
    private int _stopping;

    private bool IsStopping => Volatile.Read(ref _stopping) != 0;

    /// <param name="searchGate">The server's search slots; a rule's read of the log store takes one
    /// (a check cycle holds one for all of its rules). Null — a test, or a host without a query
    /// guard — reads without a limit.</param>
    /// <param name="traces">The span store TraceQL rules read. Null: <paramref name="traceStats"/>, when it is one.</param>
    public AlertEvaluator(
        AlertRuleStore store, AlertDispatcher dispatcher, AlertPersistence persist,
        IQueryExecutor logQuery, StorageEngine storage,
        IMetricAggregator metrics, ITraceStatsProvider traceStats,
        ILogger<AlertEvaluator> logger, TimeProvider? time = null, AlertEvaluatorOptions? options = null,
        IAlertSearchGate? searchGate = null, ITraceProvider? traces = null, ITraceSummaryProvider? traceLists = null)
    {
        _store = store; _dispatcher = dispatcher; _persist = persist;
        _logQuery = logQuery; _storage = storage; _metrics = metrics; _traceStats = traceStats;
        _traces = traces ?? traceStats as ITraceProvider;
        _traceLists = traceLists ?? traceStats as ITraceSummaryProvider;
        _logger = logger;
        _time   = time ?? TimeProvider.System;
        _evaluateOnDegraded = options?.EvaluateOnDegradedStore ?? false;
        _gate   = searchGate;
        _evalInterval = EvalIntervalForTest.Value ?? EvalInterval;
        LoadFromDb();
        _loop = Task.Run(EvalLoopAsync);
    }

    /// <summary>Restore silences, per-rule state, and recent history from SQLite on startup.</summary>
    private void LoadFromDb()
    {
        foreach (var s in _persist.LoadSilences())
            if (s.Until > DateTimeOffset.UtcNow) _silences[s.Id] = s;

        foreach (var m in _persist.LoadMaintenance())
            _maintenance[m.Id] = m;

        // A rule's own state, and its incident with it — when it began firing, its acknowledgement, its
        // escalation (#180) — so an acknowledged rule is not re-sent after a restart, an escalated one
        // is not escalated again, and an escalation is counted from when the incident began, not from
        // the restart. They are taken back only with the incident they were written with: a build
        // before this one writes its rows without them and leaves them as they were, so a rollback and
        // an upgrade again can leave a row with one incident's acknowledgement beside the next one's
        // state. An incident begins to fire no sooner than its condition began to hold (Pending, kept
        // while it fires), and the next one's condition begins after the last one ended: a row whose
        // incident began to fire before its condition held is another incident's, and is taken as a
        // row of that build is — not acknowledged, not escalated.
        //
        // Such an incident, and one a build before this one began, whose row says nothing of when it
        // began, is taken as begun at this start — and written so (Unsaved): by the rule's first check
        // that decides it, or by an acknowledgement before then, which writes the state whole. So the
        // next restart counts its escalation from this one, not from itself, and keeps an
        // acknowledgement made before that check, which a row with no beginning would not give back.
        // On the clock of the checks and the acknowledgements, not the rate limits' (_time). Every
        // release since the unified engine keeps a firing row's Pending, which the guard reads.
        //
        // Whether a receiver has the incident open (#204) is not known of a row an earlier build wrote:
        // a firing one is taken as open, at every receiver — wrong, it costs one "resolved" of an
        // incident a silence muted whole; the other way, an incident nobody closes — and any other as
        // not, as it was before.
        var startedAt = DateTimeOffset.UtcNow;
        foreach (var row in _persist.LoadStates())
        {
            bool itsIncident = row.State == AlertState.Firing
                && row.FiringSince is { } since && row.Pending is { } held && since >= held;
            bool carried = row.State == AlertState.Firing && !itsIncident;
            _states[row.RuleId] = new MutableState
            {
                State = row.State, LastValue = row.LastValue, PendingSince = row.Pending,
                LastFiredAt = row.Fired, Notified = row.State == AlertState.Firing,
                // When it was last evaluated, so a Pending rule's For credit survives the restart (#94).
                EvaluatedAt = row.Evaluated ?? default, PersistedEvaluatedAt = row.Evaluated,
                FiringSince = itsIncident ? row.FiringSince : carried ? startedAt : null,
                AckedAt     = itsIncident ? row.AckedAt : null,
                AckedBy     = itsIncident ? row.AckedBy : null,
                Escalated   = itsIncident && row.Escalated,
                Open        = row.Open ?? row.State == AlertState.Firing,
                Missed      = row.Missed,
                Reached     = row.Reached,
                Unsaved     = carried,
            };
        }

        // The rules as the store holds them at the start: what a rule deleted before the first cycle
        // closes with (CloseDeletedRules), as the cycles keep it for one deleted later.
        foreach (var rule in _store.GetAll()) _rulesSeen[rule.Id] = rule;

        var hist = _persist.LoadHistory(HistoryCapacity);
        // LoadHistory returns newest-first; fill ring oldest-first so newest-first read works.
        for (int i = hist.Count - 1; i >= 0; i--)
        {
            _history[_histHead] = hist[i];
            _histHead = (_histHead + 1) % HistoryCapacity;
            if (_histCount < HistoryCapacity) _histCount++;
        }

        // The groups of rules split by groups, restored the way a rule's own state is: a Pending
        // group keeps the For credit it was seen to earn before the restart (#94), a Firing one is
        // taken as notified. The rule's definition as the store holds it now is the one they are
        // tracked under (RuleGroups.Definition), so an edit after the restart is a new definition,
        // as any edit is, even one made before a check reads the rule, which a filter that no longer
        // parses keeps every check from doing. A row says the definition it was tracked under, by
        // its hash (GroupState.DefinitionHash): one tracked under another — the rule edited after its
        // last check before the stop — no longer stands for a group of the rule. Nor does a row whose
        // key does not give back the id it was tracked by, as the rule's kind hashes a key (KeyOf): a
        // log or a metric group's whole, as every release writes it; a trace group's as its read cuts
        // and folds it — the service, kept as it was read, hashed in upper case; which part is the
        // service, the keys alone say, so a rule whose filter no longer parses keeps its groups too —
        // the rule's keys changed while the server was down. Such a row is held under its id, and
        // the first check that reads the rule's window closes it (GroupState.Stale). A row an earlier
        // build wrote says no definition: its group is taken as tracked under the rule as it is now,
        // and the rule's first check writes that hash into its row (GroupState.Unwritten) — a quiet
        // group's row is written by nothing else, and without it an edit made later and seen by no
        // check before a restart would go unseen at that restart, and at every one after it.
        //
        // The hash is of GroupDefinition's text: a release that changes how that text is made closes
        // every split rule's groups ("rule changed") at its first check after the upgrade. A filter the
        // store read in other words that ask the same (AlertRule.FilterBeforeEscapes, #214) is no such
        // change: a row with the hash of the text the filter had is taken as one that says no definition, and
        // the rule's first check writes the hash of the words now. So it is of a rule saved since, before any
        // check — the store keeps that text — unless the save gave it a filter that asks something else.
        //
        // A row whose key cannot be read is skipped, and said with its rule and group; the check that
        // takes its group in again replaces it whole (RuleGroups.Unreadable). It is not deleted here:
        // a row a later build wrote is read again by that build after a rollback.
        var kinds = new Dictionary<string, (bool Trace, bool[] Folded)>(StringComparer.Ordinal);
        var reworded = new Dictionary<string, string>(StringComparer.Ordinal);
        var stale = new Dictionary<string, (int Rows, int Firing, int Edited)>(StringComparer.Ordinal);
        var unreadable = new List<(string RuleId, string GroupId)>();
        foreach (var (ruleId, row) in _persist.LoadGroupStates(unreadable))
        {
            var rg = _groups.GetOrAdd(ruleId, static _ => new RuleGroups());
            if (!kinds.TryGetValue(ruleId, out var kind))
            {
                var rule = _store.GetById(ruleId);
                kinds[ruleId] = kind = KeyOf(rule);
                if (rg.Definition is null && rule is not null) rg.SetDefinition(GroupDefinition(rule));
                if (rule?.FilterBeforeEscapes is { } written && TraceQLString.FromBeforeEscapes(written) == rule.Filter)
                    reworded[ruleId] = AlertGroup.IdOf(GroupDefinition(rule, written));
            }
            // A group an operator forgot (#202) whose close no check sent before the stop: not taken
            // back as a group. The close of one that fired, or is open at a receiver, waits for the
            // rule's next check that reads its window, as it waited before the stop — the group's last
            // state, as its row keeps it, under the row's id — and the row goes with that check's write.
            bool open = row.Open ?? row.State == AlertState.Firing;
            if (row.ForgottenBy is { } forgottenBy)
            {
                if (row.State == AlertState.Firing || open)
                {
                    var lastKey = AlertGroup.Held(row.GroupId, row.Key);
                    rg.ForgottenCloses[row.GroupId] = new AlertGroupNotice
                    {
                        Id = row.GroupId, Key = lastKey.Parts, Label = lastKey.Label, Value = row.LastValue, Note = ForgetNote(forgottenBy),
                        Open = open, Missed = row.Missed, Reached = row.Reached, WasFiring = row.State == AlertState.Firing,
                    };
                }
                rg.Undeleted.Add(row.GroupId);
                continue;
            }
            var group = kind.Trace ? AlertGroup.OfTrace(row.Key, kind.Folded) : AlertGroup.Of(row.Key);
            string? definition = row.Definition == reworded.GetValueOrDefault(ruleId) ? null : row.Definition;
            bool edited = definition is { } was && rg.DefinitionHash is { } current && was != current;
            bool held = edited || group.Id != row.GroupId;
            if (held)
            {
                group = AlertGroup.Held(row.GroupId, row.Key);
                stale.TryGetValue(ruleId, out var n);
                stale[ruleId] = (n.Rows + 1, n.Firing + (row.State == AlertState.Firing ? 1 : 0), n.Edited + (edited ? 1 : 0));
            }
            rg.Groups[group.Id] = new GroupState(group)
            {
                WrittenKey = null,   // the row is there, with its key
                Stale      = held,
                DefinitionHash = definition ?? rg.DefinitionHash,
                Unwritten      = !held && definition is null && rg.DefinitionHash is not null,
                State = new MutableState
                {
                    State = row.State, LastValue = row.LastValue, PendingSince = row.PendingSince,
                    LastFiredAt = row.LastFiredAt, Notified = row.State == AlertState.Firing,
                    EvaluatedAt = row.EvaluatedAt ?? default, PersistedEvaluatedAt = row.EvaluatedAt,
                    FiringSince = row.FiringSince,
                    // Kept with the row: an acknowledged group is not re-sent after a restart, and an
                    // escalated one is not escalated again by the first check (its FiringSince is kept too).
                    AckedAt = row.AckedAt, AckedBy = row.AckedBy, Escalated = row.Escalated,
                    Open = open, Missed = row.Missed, Reached = row.Reached,
                },
                LastSeen      = row.LastSeen,
                PersistedSeen = row.LastSeen,
            };
        }
        // A rule the store does not hold is not checked: one deleted is dropped (DropUnknownRule), one it
        // could not read kept (KeepUnread), and each says so — not that its first check closes them.
        foreach (var (ruleId, n) in stale)
            if (_store.GetById(ruleId) is not null)
                _logger.LogWarning(
                    "Alert rule {Rule}: {Rows} group(s), {Firing} of them firing, restored from rows that no longer stand for a group "
                  + "of the rule as it is now — {Edited} tracked under its definition before an edit no check saw, the rest with a key "
                  + "that does not give the id they were tracked by under its keys as they are now; the rule's first check that "
                  + "reads its window resolves the firing ones (\"rule changed\") and drops them all — a rule disabled since "
                  + "resolves them (\"rule disabled\") as it does any group of its own", ruleId, n.Rows, n.Firing, n.Edited);
        foreach (var (ruleId, groupId) in unreadable)
            _groups.GetOrAdd(ruleId, static _ => new RuleGroups()).Unreadable.Add(groupId);
    }

    /// <summary>
    /// How a restart hashes a rule's stored keys back to their ids: by the rule's source — a trace
    /// rule's cut and folded as its read folds them (<see cref="AlertGroup.OfTrace"/>), by its keys
    /// alone, a key that does not parse folding nothing (<see cref="AlertTraceQuery.FoldedOf(string[])"/>,
    /// which does not throw); any other's whole (<see cref="AlertGroup.Of"/>), a rule that is gone's too.
    /// </summary>
    private static (bool Trace, bool[] Folded) KeyOf(AlertRule? rule) =>
        rule is { Source: AlertSource.Trace }
            ? (true, rule.IsTraceQuery ? AlertTraceQuery.FoldedOf(rule.GroupBy) : [])
            : (false, []);

    // ── Public API (read by endpoints) ─────────────────────────────────────────

    public IReadOnlyList<AlertStateSnapshot> GetStates()
    {
        var rules = _store.GetAll();
        var list = new List<AlertStateSnapshot>(rules.Count);
        foreach (var r in rules)
        {
            string? error = _ruleErrors.GetValueOrDefault(r.Id);
            var (skipped, source, filter) = _skipped.GetValueOrDefault(r.Id);
            // A filter's own fault goes with that filter and its source: a rule saved since with another is
            // not said to be stopped by it, until its next check — nor are its words, data of that source,
            // shown to who may view the other one.
            if (skipped?.Error is not null && (r.Source != source || r.Filter != filter)) skipped = null;
            if (r.IsPerGroup)
            {
                list.Add(GroupSummary(r, _groups.GetValueOrDefault(r.Id), error, skipped));
                continue;
            }
            var s = _states.GetValueOrDefault(r.Id);
            list.Add(new AlertStateSnapshot
            {
                RuleId = r.Id,
                State = s?.State ?? AlertState.Ok,
                LastValue = s?.LastValue ?? 0,
                PendingSince = s?.PendingSince,
                LastFiredAt = s?.LastFiredAt,
                EvaluatedAt = s?.EvaluatedAt ?? DateTimeOffset.MinValue,
                AckedAt = s?.AckedAt,
                AckedBy = s?.AckedBy,
                Error = error,
                Skipped = skipped,
            });
        }
        return list;
    }

    public IReadOnlyList<AlertHistoryEntry> GetHistory(int limit = 200)
    {
        lock (_histLock)
        {
            int n = Math.Min(limit, _histCount);
            var outArr = new AlertHistoryEntry[n];
            for (int i = 0; i < n; i++)            // newest first
                outArr[i] = _history[(_histHead - 1 - i + HistoryCapacity) % HistoryCapacity];
            return outArr;
        }
    }

    public IReadOnlyList<AlertSilence> GetSilences()
    {
        PurgeExpiredSilences();
        return _silences.Values.OrderByDescending(s => s.Until).ToList();
    }

    /// <summary>
    /// Acknowledge a currently-firing rule: mutes re-notify until it resolves. No-op if not firing.
    /// For a rule split by groups: the one group <paramref name="groupId"/> names, or — with none
    /// named — every group of it that is firing; each stays acknowledged until it resolves.
    /// </summary>
    public bool Acknowledge(string ruleId, string? by, string? groupId = null)
    {
        if (_groups.TryGetValue(ruleId, out var rg))
        {
            var at = DateTimeOffset.UtcNow;
            return ChangeGroups(ruleId, rg, "acknowledgement", g => g.Acknowledge(groupId, at, by));
        }
        if (groupId is not null) return false;
        if (!_states.TryGetValue(ruleId, out var st)) return false;
        var ackedAt = DateTimeOffset.UtcNow;
        return ChangeRuleState(ruleId, st, "acknowledgement", s =>
        {
            if (s.State != AlertState.Firing) return false;
            s.AckedAt = ackedAt;
            s.AckedBy = by;
            return true;
        });
    }

    /// <summary>Clear an acknowledgement (re-notify resumes on the next repeat interval) — of one group, or of the rule and all its groups.</summary>
    public bool Unacknowledge(string ruleId, string? groupId = null)
    {
        if (_groups.TryGetValue(ruleId, out var rg))
            return ChangeGroups(ruleId, rg, "withdrawn acknowledgement", g => g.Unacknowledge(groupId));
        if (groupId is not null) return false;
        if (!_states.TryGetValue(ruleId, out var st)) return false;
        return ChangeRuleState(ruleId, st, "withdrawn acknowledgement", static s =>
        {
            if (s.AckedAt is null) return false;
            s.AckedAt = null;
            s.AckedBy = null;
            return true;
        });
    }

    /// <summary>
    /// An acknowledgement, or its withdrawal, of a rule's own state (<paramref name="change"/>),
    /// written at once so a restart keeps it (#180) — under the state, from the change to the end of
    /// its write, so no check's write of the state lands between them: a check that took the state
    /// before it writes it before the change, one that comes after it waits and writes the state
    /// changed. A write that does not go through leaves the change in effect and the state to the
    /// rule's next check, which writes it though it does not change it then; the log says that a
    /// restart before then loses it. False when nothing changed: the rule not firing, not
    /// acknowledged — or its state closed meanwhile (<see cref="MutableState.Dropped"/>), whose row
    /// is not written again.
    /// </summary>
    private bool ChangeRuleState(string ruleId, MutableState st, string what, Func<MutableState, bool> change)
    {
        _onAckStateFoundForTest?.Invoke(ruleId);
        lock (st)
        {
            if (st.Dropped || !change(st)) return false;
            if (WriteState(ruleId, st, out var error)) return true;
            _logger.LogWarning(error,
                "Alert rule {Rule}: the {What} could not be written. It is in effect; the rule's next check writes it, and a "
              + "restart before then loses it", ruleId, what);
            return true;
        }
    }

    /// <summary>
    /// Test seam: an acknowledgement, or its withdrawal, has found the rule's own state and not taken
    /// it yet — on the caller's thread. Null in production.
    /// </summary>
    internal Action<string>? _onAckStateFoundForTest;

    /// <summary>The label of a tracked group of a rule, for a silence's display; null when the rule tracks no such group.</summary>
    public string? GroupLabel(string ruleId, string groupId) =>
        _groups.TryGetValue(ruleId, out var rg) ? rg.Label(groupId) : null;

    public AlertSilence AddSilence(AlertSilence s) { _silences[s.Id] = s; _persist.UpsertSilence(s); return s; }
    public bool RemoveSilence(string id)
    {
        bool ok = _silences.TryRemove(id, out _);
        if (ok) _persist.DeleteSilence(id);
        return ok;
    }

    // ── Maintenance windows ─────────────────────────────────────────────────────

    public IReadOnlyList<MaintenanceWindow> GetMaintenance() => _maintenance.Values.OrderBy(m => m.Name).ToList();

    public MaintenanceWindow UpsertMaintenance(MaintenanceWindow w)
    {
        _maintenance[w.Id] = w;
        _persist.UpsertMaintenance(w);
        return w;
    }

    public bool RemoveMaintenance(string id)
    {
        bool ok = _maintenance.TryRemove(id, out _);
        if (ok) _persist.DeleteMaintenance(id);
        return ok;
    }

    private bool IsInMaintenance(AlertRule rule, DateTimeOffset now)
    {
        foreach (var w in _maintenance.Values)
            if (w.IsActiveAt(now) && w.Matches(rule.Severity)) return true;
        return false;
    }

    /// <summary>
    /// Evaluate a rule's value right now without affecting state (for the editor preview). The
    /// same answer a tick would act on — including "the store cannot say" (#95), which a tick skips
    /// and the preview endpoint turns into a 503 rather than a 0 that "would not fire"; and an
    /// available NaN, a metric window with points and not one finite (#92), which a tick also skips
    /// and the endpoint answers as <c>value: null, wouldFire: false</c> — never a verdict the
    /// evaluator would not reach. An EMPTY window is 0, as the evaluator reads it. A preview logs no
    /// non-finite warning (see <see cref="WarnNonFinite"/>).
    /// </summary>
    public async ValueTask<AlertValue> PreviewAsync(AlertRule rule, CancellationToken ct = default)
    {
        var reading = await PreviewReadingAsync(rule, ct);
        if (reading.Availability != QueryAvailability.Available) return AlertValue.Unavailable(reading.Availability);
        // No slot, or a filter that does not parse: no value, so no verdict — never a 0 that "would not fire".
        return AlertValue.Of(reading.IsAvailable ? ValueOf(rule, reading) : double.NaN);
    }

    /// <summary>
    /// The editor's preview as the whole reading — every group, the partial flag, the cost — read
    /// by <see cref="ReadAsync"/> exactly as a check reads it, under a search slot of its own.
    /// </summary>
    /// <param name="admits">Which stored values a log rule's sum, min, max or avg is made of
    /// (<see cref="AggregationQuery.Admits"/>); null for all of them, as a check takes them.</param>
    public async ValueTask<AlertReading> PreviewReadingAsync(
        AlertRule rule, CancellationToken ct = default, Func<object, bool>? admits = null)
    {
        using var slot = new AlertSearchSlot(_gate);
        var now = DateTimeOffset.UtcNow;
        return await ReadAsync(rule, now - rule.Window, now, slot, ct, preview: true, admits: admits);
    }

    /// <summary>
    /// Dispatches a one-off TEST notification through the rule's channels — bypasses the
    /// state machine, cooldown and silences so the user can verify channel delivery.
    /// </summary>
    public Task SendTestAsync(AlertRule rule, CancellationToken ct = default)
    {
        var fired = new AlertFiredEvent
        {
            Rule = rule, State = AlertState.Firing, Value = rule.EffectiveThreshold,
            At = DateTimeOffset.UtcNow, IsTest = true,
        };
        return _dispatcher.DispatchAsync(fired);
    }

    // ── Eval loop ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Test seam: an evaluator constructed while this is true never runs its timed loop, so the only
    /// ticks it sees are the ones a test drives through <see cref="EvaluateOnceAsync(DateTimeOffset, CancellationToken)"/>
    /// — a real tick fifteen seconds in would move the cycle clock under a test that sets it. An
    /// <see cref="AsyncLocal{T}"/>, which the constructor's <c>Task.Run</c> carries into the loop, so it
    /// reaches only the evaluators the setting test constructs. False in production.
    /// </summary>
    internal static readonly AsyncLocal<bool> NoTimedLoopForTest = new();

    private async Task EvalLoopAsync()
    {
        if (NoTimedLoopForTest.Value) return;
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                try { await Task.Delay(_evalInterval, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }

                try { await EvaluateAllAsync(ct); }
                catch (Exception ex)
                {
                    try { _logger.LogError(ex, "Alert evaluation cycle failed"); }
                    catch (Exception) { /* the line is lost; the loop is not */ }
                }
            }
            catch (Exception ex)
            {
                // A FAILURE OUTSIDE THE CYCLE — the error line above running out of memory, a delay
                // that could not be set up — used to end the loop: alerts then silently stopped being
                // evaluated for the life of the process, and DisposeAsync rethrew the fault (#137; the
                // log engine's e6fe109). Said, if the logger can; one blocked second, which allocates
                // nothing; and the loop goes on — the shutdown flag is read at the top.
                try { _logger.LogError(ex, "The alert evaluation loop failed outside a cycle; it goes on"); }
                catch (Exception) { /* the line is lost; the loop is not */ }
                Thread.Sleep(1000);
            }
        }
    }

    /// <summary>
    /// Test hook: one evaluation cycle, now, instead of after <see cref="EvalInterval"/>. It is the
    /// method the loop calls, so what a test observes is what the loop does.
    /// </summary>
    internal Task EvaluateOnceAsync(CancellationToken ct = default) => EvaluateAllAsync(ct);

    /// <summary>
    /// Test hook: one evaluation cycle as if it began at <paramref name="at"/> — the tick's time, which
    /// every rule of the cycle is evaluated at and which <c>For</c> is measured on.
    /// </summary>
    internal Task EvaluateOnceAsync(DateTimeOffset at, CancellationToken ct = default) => EvaluateAllAsync(ct, at);

    /// <summary>Test hook: true once the eval loop has ended — no further tick can land.</summary>
    internal bool LoopEndedForTest => _loop.IsCompleted;

    /// <summary>
    /// The host is stopping: finish nothing, start nothing. Called from
    /// <see cref="Microsoft.Extensions.Hosting.IHostApplicationLifetime.ApplicationStopping"/>,
    /// which fires before any hosted service — so before any engine this reads — begins to stop.
    /// The loop is cancelled too, but cancelling it is not enough on its own: a cycle already past
    /// its delay runs to the end, and the trace path ignores the token.
    /// </summary>
    internal void StopEvaluating()
    {
        Interlocked.Exchange(ref _stopping, 1);
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { /* already disposed: the loop is gone */ }
    }

    private async Task EvaluateAllAsync(CancellationToken ct, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.UtcNow;
        _previousCycleAt = _cycleAt;   // see HeldPastUnobservedTicks
        _cycleAt         = now;

        // ONE search slot for the cycle's scanning reads of the log store: taken at the first rule
        // that scans it, given back right after the last one — not held while the metric and trace
        // rules after it are read. The evaluator is one more client of the store, queued with the
        // Logs page's searches, not a client per rule — so a busy server costs a cycle one wait for
        // a slot, not a wait per rule.
        // It waits for the slot as long as one rule may take, not as long as a person at the page
        // would: a background check keeps nobody waiting.
        using var slot = new AlertSearchSlot(_gate, RuleEvaluationBudget);
        var rules    = _store.GetAll();
        int lastScan = LastScanningRule(rules);
        foreach (var rule in rules) _rulesSeen[rule.Id] = rule;   // what a rule deleted from now on closes with

        for (int i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            if (IsStopping) return;
            if (i > lastScan) slot.Release();   // no read after this one scans: the slot goes back
            // What this rule's check sends, kept in the order it is decided and sent as one (Send).
            var outbox = new List<AlertFiredEvent>();
            try
            {
                // A RULE DISABLED CLOSES WHAT IT HAD OPEN (#180): its firing state, or each firing group
                // of it, is resolved — "rule disabled" — in the history and at its channels, so the
                // incident a receiver opened under it (PagerDuty's dedup key, a ticket) is closed where
                // it was opened; its state and its groups go, in memory and on disk. Once: a later
                // cycle finds nothing to close — only a delete that did not go through, done again.
                if (!rule.Enabled)
                {
                    _skipped.TryRemove(rule.Id, out _);
                    CloseRuleState(rule, now, outbox, RuleDisabled);
                    CloseGroupsOf(rule, now, outbox, RuleDisabled);
                    continue;
                }

                var reading = await ReadAsync(rule, now - rule.Window, now, slot, ct, preview: false);

                // CHECKED AFTER THE VALUE, NOT ONLY BEFORE THE CYCLE. An engine closes only after
                // _stopping is set (ApplicationStopping, or this evaluator's own disposal, precedes
                // every engine's StopAsync), so a value read out of a closed engine is always seen
                // here with the flag up. Checking only at the top of the cycle left the case that
                // matters: a tick that began while the host was running and read its 0 after.
                if (IsStopping) return;

                // THE SAME CASE WITHOUT A HOST STOP (#95). The flag above covers an engine closed by
                // the host's own shutdown; this covers every other way a store can stop answering
                // truly — closed by something else, still loading its cold tier, or degraded: done
                // loading without having reached everything on disk (#94) — because the store says
                // so itself. Nothing about the rule changes: not its state, not its last value, not
                // its evaluation time. A skipped tick is a tick that did not happen, so it adds
                // nothing to a Pending rule's For either (see HeldPastUnobservedTicks), nor to the
                // absence of a split rule's groups (EvaluateGroups).
                if (reading.Availability != QueryAvailability.Available)
                {
                    WarnUnavailable(rule, reading.Availability);
                    NoteSkipped(rule, reading.Availability.ToString().ToLowerInvariant(), now);
                    continue;
                }

                // A FILTER THAT NO LONGER PARSES — saved under a build whose parser accepted it. The
                // rule is not evaluated and keeps its state, as before; what changed is that it says
                // so in its own state, where the list and the editor show it, and in the log ONCE,
                // rather than with a warning and a stack trace on every check for as long as it lives.
                if (reading.Error is { } error)
                {
                    NoteRuleError(rule, error);
                    continue;
                }
                ClearRuleError(rule.Id);

                // No search slot this cycle: the server is at its search limit. The rule is skipped
                // exactly like one whose store cannot answer — state, value and evaluation time
                // untouched, no For credit — and the skips are said once a minute.
                if (reading.Busy)
                {
                    WarnBusy(rule);
                    NoteSkipped(rule, "busy", now);
                    continue;
                }

                // A span read that ran out of the rule's budget (WarnOutOfTime has said so): passed by
                // the same way — nothing was read to act on.
                if (reading.OutOfTime)
                {
                    NoteSkipped(rule, "budget", now);
                    continue;
                }

                if (rule.IsPerGroup)
                {
                    CloseRuleState(rule, now, outbox, RuleChanged);   // split now: the state it had as a whole is closed
                    var (decided, undecided) = TransitionGroups(rule, reading, now, outbox);
                    NoteChecked(rule, reading, decided > 0, now, undecided);
                    continue;
                }
                CloseGroupsOf(rule, now, outbox, RuleChanged);   // no longer split: its groups are closed

                double value = ValueOf(rule, reading);

                // Available, and still no value to compare (#92): a metric window whose every point
                // is NaN or infinite (MetricValueAsync has said so in the log) — or a measure with
                // nothing to compute from, or a partial read that cannot decide the rule. The rule
                // keeps its state: a comparison against NaN is false, and "not breached" would
                // resolve it. A SEPARATE test from the ones above — NaN is never the availability test.
                bool hasValue = !double.IsNaN(value);
                NoteChecked(rule, reading, hasValue, now);
                if (!hasValue) continue;

                Transition(rule, value, now, outbox, reading.ReadNote);
            }
            catch (OperationCanceledException) when (IsStopping)
            {
                return;   // a scan cut short by the stop, not a failing rule
            }
            catch (Exception ex)
            {
                // A check that fails is a check that passed the rule by, as one with no slot or no
                // time: said in the rule's state, and in the log once a minute — not with a stack at
                // every cycle for as long as it fails. The filter's own fault is said in its words
                // (#208): the operator's to fix, and no more than the rule and a value's length. Any
                // other failure is said as one, its words left to the log: they may hold a path or an
                // internal of the server.
                NoteSkipped(rule, "failed", now, error: (ex as TraceQLException)?.Message);
                WarnFailed(rule, ex);
            }
            finally
            {
                // What was decided is sent, as each notice was the moment it was decided before.
                SendDecided(rule, outbox);
            }
        }

        // After the tick's last rule, so a line counts every rule the tick skipped (a cycle cut
        // short by the host stopping returns above and says nothing).
        FlushUnavailableWarnings();
        FlushBusyWarning();
        CloseDeletedRules(now);
        ForgetDeletedRules();
        RetryDrops();
    }

    /// <summary>
    /// A RULE DELETED CLOSES WHAT IT HAD OPEN (#180), as a disabled one does: its firing state, or
    /// each firing group of it, is resolved — "rule deleted" — in the history and at its channels,
    /// with the rule as the cycles last read it (<see cref="_rulesSeen"/>), so the incident a receiver
    /// opened under it is closed where it was opened; its state and its groups go, in memory and on
    /// disk. Once a cycle, after its last rule: a rule deleted while the cycle checked it is closed by
    /// that cycle, and one deleted after this scan by the next — the rule as last read is kept while
    /// anything of it is. A delete of its rows that does not go through is done again at every cycle,
    /// with nothing sent again. The resolve goes through a silence or a maintenance window when the
    /// incident's trigger went out (<see cref="PassesSilence"/>). A rule this run never read — the store did not hold it at the start: it was
    /// deleted after the last check before the stop, or under an earlier release, which left its
    /// state on disk — is not known any more, its channels with it: what it had is dropped with
    /// nothing sent (<see cref="DropUnknownRule"/>); unless the store could not read it, which is not
    /// deleted (<see cref="KeepUnread"/>).
    /// </summary>
    private void CloseDeletedRules(DateTimeOffset now)
    {
        HashSet<string>? gone = null;
        foreach (var id in _states.Keys)
            if (_store.GetById(id) is null) (gone ??= new(StringComparer.Ordinal)).Add(id);
        foreach (var id in _groups.Keys)
            if (_store.GetById(id) is null) (gone ??= new(StringComparer.Ordinal)).Add(id);
        if (gone is not null)
            foreach (var id in gone)
            {
                if (!_rulesSeen.TryGetValue(id, out var rule)) { DropUnknownRule(id); continue; }
                var outbox = new List<AlertFiredEvent>();
                try
                {
                    CloseRuleState(rule, now, outbox, RuleDeleted);
                    CloseGroupsOf(rule, now, outbox, RuleDeleted);
                }
                finally { SendDecided(rule, outbox); }
            }
        _onDeletedRulesClosedForTest?.Invoke();

        // A deleted rule is kept while anything of it is left: its state, closed, waiting for the
        // delete of its row, which the next cycle does again with it — and a state or groups the scan
        // above did not see, the rule deleted after it, which the next cycle closes through it.
        foreach (var id in _rulesSeen.Keys)
            if (_store.GetById(id) is null && !_states.ContainsKey(id) && !_groups.ContainsKey(id))
                _rulesSeen.TryRemove(id, out _);
    }

    /// <summary>
    /// Test seam: the end of a cycle has closed the deleted rules it found, and not yet let go of the
    /// rules it read that are deleted — on the evaluating thread. Null in production.
    /// </summary>
    internal Action? _onDeletedRulesClosedForTest;

    /// <summary>
    /// The state and the groups of a rule this run never read (<see cref="CloseDeletedRules"/>): gone,
    /// in memory and on disk, with nothing sent — its channels are not known. The log says so when one
    /// of them was firing, or open at a receiver (<see cref="MutableState.Open"/>): an incident a receiver opened under it stays open until it is closed there,
    /// unless its close went out before the stop — a rule closed, deleted, whose rows a delete that did
    /// not go through left behind, which nothing on disk tells apart. A rule the store could not read
    /// is not taken as deleted (<see cref="KeepUnread"/>).
    /// </summary>
    private void DropUnknownRule(string ruleId)
    {
        if (_store.MayHoldUnread(ruleId)) { KeepUnread(ruleId); return; }
        int firing = 0;
        if (_states.TryGetValue(ruleId, out var st))
            lock (st)
            {
                if (st.ToClose) firing++;
                DeleteRuleState(ruleId, st, DeletedStateNotDeleted);
            }
        if (_groups.TryGetValue(ruleId, out var rg))
        {
            // A group an operator forgot whose close was not sent counts too: its incident is open.
            lock (rg.Gate) firing += rg.Groups.Values.Count(static g => g.State.ToClose) + rg.ForgottenCloses.Count;
            DropGroupsOf(ruleId);
        }
        if (firing > 0)
            _logger.LogWarning(
                "Alert rule {Rule} is deleted, and {Firing} incident(s) of it were firing, or open at a receiver, in the state the server started with — "
              + "it was deleted after the last check before a stop, or under an earlier release, which left its state behind, or "
              + "it was closed before the stop and the delete of its rows did not go through: its channels are not known any "
              + "more, so nothing is sent from here; an incident a receiver opened under it is closed only if that close went "
              + "out before the stop — see the receiver", ruleId, firing);
    }

    /// <summary>
    /// The state and the groups of a rule the store could not read (<see cref="AlertRuleStore.MayHoldUnread"/>
    /// — a rule a later build wrote, a damaged row, or a read of the rules that failed): not deleted.
    /// This run lets go of them in memory, as it does not check the rule, and keeps their rows as they
    /// are, for a build that reads the rule; nothing is sent. Said once, when there was something.
    /// </summary>
    private void KeepUnread(string ruleId)
    {
        bool had = _states.TryRemove(ruleId, out _);
        had |= _groups.TryRemove(ruleId, out _);
        if (had)
            _logger.LogWarning(
                "Alert rule {Rule} has a state on disk, and is not among the rules this server could read — its row did not "
              + "parse (a rule a later build wrote, or a damaged row), or the read of the rules failed: it is not taken as "
              + "deleted. Its state and its groups are kept on disk as they are, nothing is sent, and this run does not check "
              + "it", ruleId);
    }

    /// <summary>
    /// Hands what was decided for a rule to its channels (<see cref="Send"/>). A failure to hand it
    /// over is said, and does not end the tick: the rules after this one are still checked.
    /// </summary>
    private void SendDecided(AlertRule rule, List<AlertFiredEvent> outbox)
    {
        try { Send(rule, outbox); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Alert rule {Rule}: what its check decided to send could not be handed to its channels", rule.Id);
        }
    }

    /// <summary>
    /// Drops the once-only non-finite warnings of rules that no longer exist — a rule deleted, or
    /// replaced under a new id — so the set holds at most the saved rules' entries (two each). Once a
    /// tick, and only when the set is not empty. A deleted rule's filter error goes too; its state
    /// and its groups are closed before (<see cref="CloseDeletedRules"/>).
    /// </summary>
    private void ForgetDeletedRules()
    {
        foreach (var id in _ruleErrors.Keys)
            if (_store.GetById(id) is null) _ruleErrors.TryRemove(id, out _);
        foreach (var id in _skipped.Keys)
            if (_store.GetById(id) is null) _skipped.TryRemove(id, out _);
        foreach (var id in _failedWarned.Keys)
            if (_store.GetById(id) is null) _failedWarned.TryRemove(id, out _);
        // A kept filter goes with the rule, and with what made it a log rule that is checked: disabled, it goes here,
        // at the end of the cycle that passed it by.
        foreach (var id in _ruleFilters.Keys)
            if (_store.GetById(id) is not { Enabled: true, Source: AlertSource.Log }) _ruleFilters.TryRemove(id, out _);
        foreach (var key in _orderWarned.Keys)
            if (_store.GetById(key.Rule) is null) _orderWarned.TryRemove(key, out _);
        // Kept while the rows of a deleted rule wait to be deleted — its groups' or its own state's:
        // said once a minute.
        foreach (var id in _unwrittenWarned.Keys)
            if (_store.GetById(id) is null && !_undroppedRules.ContainsKey(id) && !_states.ContainsKey(id))
                _unwrittenWarned.TryRemove(id, out _);
        ForgetSentChains();

        if (_nonFiniteWarned.IsEmpty) return;
        foreach (var entry in _nonFiniteWarned)
            if (_store.GetById(entry.Key.RuleId) is null) _nonFiniteWarned.TryRemove(entry.Key, out _);
    }

    /// <summary>Test hook: how many once-only non-finite warnings are remembered.</summary>
    internal int NonFiniteWarnedCountForTest => _nonFiniteWarned.Count;

    /// <summary>Test hook: whether a rule's writes that did not go through are remembered (<see cref="WarnUnwritten"/>).</summary>
    internal bool UnwrittenWarnedForTest(string ruleId) => _unwrittenWarned.ContainsKey(ruleId);

    // ── State machine ───────────────────────────────────────────────────────────

    /// <summary>When the cycle before the current one began, and the current one; null until there was one.</summary>
    private DateTimeOffset? _previousCycleAt, _cycleAt;

    /// <summary>
    /// A Pending rule's <see cref="MutableState.PendingSince"/>, moved forward past the ticks that did not
    /// evaluate it (#94). <c>For</c> is how long the condition has been SEEN to hold, and a tick that
    /// skipped the rule saw nothing: its evaluation threw, its value was not a number, its store was
    /// loading, degraded or closed (the skips #92, #95 and #94 add), or the process was not running. Counted as
    /// time held, those ticks let a rule that went Pending just before a long outage fire on the
    /// first tick after it, on one observation.
    ///
    /// <para>So each evaluated tick adds the interval since the tick before it, as it always did, and
    /// a skipped tick adds nothing: the span from this rule's last evaluation to the cycle before
    /// this one is added to <c>PendingSince</c>. Consecutive ticks move nothing — the last evaluation
    /// WAS the previous cycle. The comparison is to the previous cycle's time, not to a fixed
    /// interval, so a slow cycle costs no rule its credit.</para>
    ///
    /// <para><b>Across a restart, the same rule.</b> A Pending state is persisted with the time the rule
    /// was last evaluated (<c>alert_state.evaluated_ticks</c>, written on every Pending tick — see
    /// <see cref="PersistEvaluationIfDue"/>), and restored with it, so a restart is a run of skipped
    /// ticks like any other: the downtime adds nothing, the credit seen before it is kept, and the
    /// first tick after it that sees the breach resumes the count. Resetting instead — the rule
    /// between 1d8d777 and this — meant a server restarting more often than <c>For</c> never fired a
    /// Pending rule at all (#106 review F1); counting the downtime, as main did before #94, fired a
    /// rule pending a minute before a ten-minute restart on the first tick after it.</para>
    ///
    /// <para>When the last evaluation is NOT known — a row written before the column existed, or one an
    /// older build rewrote without it, which then reads as older than <c>PendingSince</c> — nothing
    /// after <c>PendingSince</c> is known to have been seen, and the clock restarts at this tick:
    /// later by at most <c>For</c>, never earlier.</para>
    /// </summary>
    /// <param name="previousTick">When the tick before this one began — the live clock's previous
    /// cycle (<see cref="PreviousTick"/>), or the previous point of a history check.</param>
    private static DateTimeOffset HeldPastUnobservedTicks(
        DateTimeOffset since, DateTimeOffset lastEvaluated, DateTimeOffset now, DateTimeOffset previousTick)
    {
        if (lastEvaluated == default || lastEvaluated < since) return now;
        return previousTick > lastEvaluated ? since + (previousTick - lastEvaluated) : since;
    }

    /// <summary>The live clock's previous tick: the cycle before this one — or this one, when there was none yet in this process.</summary>
    private DateTimeOffset PreviousTick(DateTimeOffset now) => _previousCycleAt ?? now;

    /// <summary>
    /// The least time between two writes of a Pending rule's evaluation time (<see cref="PersistEvaluationIfDue"/>):
    /// ticks are fifteen seconds apart, so in practice this is one write per Pending rule per tick, and
    /// only a cycle driven twice within a second (a test, a manual re-run) is coalesced.
    /// </summary>
    private static readonly TimeSpan EvaluationPersistInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Writes a Pending rule's state with its evaluation time when the last write of it is at least
    /// <see cref="EvaluationPersistInterval"/> old — what a restart restores its <c>For</c> credit from
    /// (see <see cref="HeldPastUnobservedTicks"/>). Only Pending rules: an Ok or Firing rule's
    /// evaluation time changes nothing a restart decides, and a state change is written anyway.
    /// </summary>
    private void PersistEvaluationIfDue(string ruleId, MutableState st, DateTimeOffset now)
    {
        if (st.State != AlertState.Pending) return;
        if (st.PersistedEvaluatedAt is { } last && now - last < EvaluationPersistInterval && now >= last) return;
        PersistState(ruleId, st);
    }

    /// <param name="outbox">What this check sends (<see cref="Send"/>).</param>
    /// <param name="readNote">The reading's <see cref="AlertReading.ReadNote"/>: said in what this check sends.</param>
    private void Transition(AlertRule rule, double value, DateTimeOffset now, List<AlertFiredEvent> outbox, string? readNote = null)
    {
        var st = _states.GetOrAdd(rule.Id, _ => new MutableState());
        // One writer of the rule's row at a time, from the step to the end of its write (the state
        // itself, as an acknowledgement takes it): an acknowledgement is written before this check
        // steps the state, or after this check's write — which does not overwrite it with a row
        // taken before it.
        _onCheckStateAtGateForTest?.Invoke(rule.Id);
        lock (st)
        {
            var o = Step(rule, st, value, now, PreviousTick(now));
            bool muted = MutingOf(rule, now).Mutes();

            // In the order the state machine has always acted in: a resolve, or a first notification;
            // then a re-send; then an escalation; then the write.
            bool heard = false;   // what the receivers hold of the incident changed
            if (o.Resolved) { Record(rule, AlertState.Ok, value, now); heard |= Dispatch(outbox, rule, st, AlertState.Ok, value, now, muted, readNote: readNote); }
            if (o.Fired)    { Record(rule, AlertState.Firing, value, now); heard |= Dispatch(outbox, rule, st, AlertState.Firing, value, now, muted, readNote: readNote); }
            if (o.Renotify) heard |= Dispatch(outbox, rule, st, AlertState.Firing, value, now, muted, readNote: readNote);
            if (o.Escalate) heard |= Dispatch(outbox, rule, st, AlertState.Firing, value, now, muted, escalation: true, readNote: readNote);

            // Written too: an escalation, so a restart does not escalate the incident again (#180), and
            // what the receivers hold of it — the first re-send heard after a silence changes nothing else.
            if (o.StateChanged || o.Escalate || heard || st.Unsaved) PersistState(rule.Id, st);
            else                                                     PersistEvaluationIfDue(rule.Id, st, now);   // the For credit a restart restores (#94)
        }
    }

    /// <summary>
    /// Test seam: a check of a rule not split by groups is about to take the rule's own state — on
    /// the evaluating thread, which takes it next. Null in production.
    /// </summary>
    internal Action<string>? _onCheckStateAtGateForTest;

    /// <summary>
    /// Test seam: a write of a rule's own state has taken its row and not written it yet — under the
    /// state, on the writing thread: a check's (the evaluating thread) or an acknowledgement's (the
    /// caller's). Null in production.
    /// </summary>
    internal Action<string>? _onStateRowTakenForTest;

    /// <summary>What one step of the state machine decided: the transition, and what it owes the channels.</summary>
    private struct StepOutcome
    {
        public bool Resolved, Fired, Renotify, Escalate, StateChanged;
        /// <summary>
        /// Quiet, and it was not firing, but a receiver has its incident open (<see cref="MutableState.Open"/>):
        /// a close to send, with nothing to record. A group's only: a rule's own incident never goes on
        /// past its close.
        /// </summary>
        public bool ClosesOpen;
    }

    /// <summary>
    /// ONE step of the state machine, and nothing else: it moves <paramref name="st"/> and says what
    /// to record and send, and records, sends and writes nothing itself. A rule's own state, each
    /// group of a rule split by groups, and a history check's scratch states all take this one step
    /// — so a group, and a history check, decide exactly as a rule always has.
    /// </summary>
    /// <param name="previousTick">When the tick before this one began: see <see cref="HeldPastUnobservedTicks"/>.</param>
    private static StepOutcome Step(AlertRule rule, MutableState st, double value, DateTimeOffset now, DateTimeOffset previousTick)
    {
        var o = new StepOutcome();
        var lastEvaluated = st.EvaluatedAt;   // before this tick; default: never (or not known, restored from an older row)
        st.LastValue   = value;
        st.EvaluatedAt = now;
        var prevState  = st.State;

        bool breached = Compare(value, rule.EffectiveComparator, rule.EffectiveThreshold);

        if (!breached)
        {
            // Resolve if we were firing
            if (st.State == AlertState.Firing)
            {
                st.State = AlertState.Ok;
                st.PendingSince = null;
                st.AckedAt = null;   // clear ack — the incident is over
                st.AckedBy = null;
                st.FiringSince = null;
                st.Escalated = false;
                // The incident is over, and so is its announcement: the next one is announced. Left
                // set, a rule with For = 0 — which goes from Ok to Firing without passing Pending, the
                // only other place this is cleared — announced its first incident and never another
                // until a restart (in main too).
                st.Notified = false;
                o.Resolved = true;
            }
            else
            {
                o.ClosesOpen = st.Open;
                st.State = AlertState.Ok;
                st.PendingSince = null;
            }
            o.StateChanged = st.State != prevState;
            return o;
        }

        // breached
        if (st.State is AlertState.Ok or AlertState.NoData)
        {
            st.PendingSince = now;
            st.State = rule.For <= TimeSpan.Zero ? AlertState.Firing : AlertState.Pending;
        }
        else if (st.State == AlertState.Pending && st.PendingSince is { } held)
        {
            st.PendingSince = HeldPastUnobservedTicks(held, lastEvaluated, now, previousTick);
        }

        if (st.State == AlertState.Pending && st.PendingSince is { } since && now - since >= rule.For)
            st.State = AlertState.Firing;

        if (st.State == AlertState.Firing)
        {
            st.FiringSince ??= now;   // mark the start of this firing incident

            // Cooldown gate on the first firing notification.
            bool cooled = st.LastFiredAt is null || now - st.LastFiredAt >= rule.Cooldown;
            if (cooled && !st.Notified)
            {
                st.LastFiredAt = now;
                st.Notified = true;
                o.Fired = true;
            }
            // Re-notify: while still firing (and not acknowledged), re-send every RepeatInterval.
            else if (st.Notified && st.AckedAt is null && rule.RepeatInterval > TimeSpan.Zero
                     && st.LastFiredAt is { } last && now - last >= rule.RepeatInterval)
            {
                st.LastFiredAt = now;
                o.Renotify = true;
            }

            // Escalation: unacknowledged past EscalateAfter → notify the escalation-only channels once.
            if (rule.EscalateAfter > TimeSpan.Zero && !st.Escalated && st.AckedAt is null
                && st.FiringSince is { } fs && now - fs >= rule.EscalateAfter)
            {
                st.Escalated = true;
                o.Escalate = true;
            }
        }

        if (st.State != AlertState.Firing) { st.Notified = false; st.FiringSince = null; st.Escalated = false; }

        o.StateChanged = st.State != prevState;
        return o;
    }

    /// <summary>
    /// A check's write of a rule's own state. A write that does not go through leaves the state to be
    /// written again by the rule's next check that decides it (<see cref="MutableState.Unsaved"/>),
    /// whether or not its state changes then: a Firing rule is written by nothing else, and a restart
    /// that found the row it had before — Pending — would fire it a second time, or resolve it twice.
    /// Under the state.
    /// </summary>
    private void PersistState(string ruleId, MutableState st)
    {
        if (!WriteState(ruleId, st, out var error))
            WarnUnwritten(ruleId, "the write of its state did not go through; its next check that decides it writes it again", error);
    }

    /// <summary>
    /// One write of a rule's own state, whole — its incident's beginning, acknowledgement and
    /// escalation with the rest (<see cref="AlertStateRow"/>) — so whatever wrote last, a check or an
    /// acknowledgement, leaves the row the state as it stands. False, with the error, when it did not
    /// go through: the state is left <see cref="MutableState.Unsaved"/>. Under the state.
    /// </summary>
    private bool WriteState(string ruleId, MutableState st, out Exception? error)
    {
        DateTimeOffset? evaluated = st.EvaluatedAt == default ? null : st.EvaluatedAt;
        var row = new AlertStateRow(ruleId, st.State, st.LastValue, st.PendingSince, st.LastFiredAt, evaluated,
            st.FiringSince, st.AckedAt, st.AckedBy, st.Escalated, st.Open, st.Missed, st.Reached);
        _onStateRowTakenForTest?.Invoke(ruleId);
        if (!_persist.SaveState(row, out error))
        {
            st.Unsaved = true;
            return false;
        }
        st.Unsaved = false;
        st.PersistedEvaluatedAt = evaluated;
        return true;
    }

    /// <summary>
    /// THE ONE PLACE THAT DECIDES WHICH CLOSE GOES THROUGH A SILENCE (#203, #204). A silence of the rule
    /// or of a group, and a maintenance window, mute what the rule's checks send: a trigger, a re-send,
    /// an escalation, and a close. A close goes through them when a receiver has the incident open
    /// (<see cref="MutableState.Open"/>) — a trigger, a re-send or an escalation of it was handed to a
    /// channel before the silence, and no close since: nothing after it would close that incident. One
    /// rule for every close, whatever made it: the condition no longer met, a group gone, the rule
    /// changed, disabled or deleted, a group forgotten (#202). An incident a silence muted whole opened
    /// nothing at a receiver, and its close keeps to the silence. "Handed" is put in the channel's turn
    /// to send, not answered: a receiver may have taken a trigger whose answer was lost.
    ///
    /// <para>But for a group the same check took again under the same id, pending or firing — a rule
    /// changed with its keys kept, a group forgotten that is back at the rule's next check, which
    /// sends its close (<see cref="GroupStep.GoOn"/>): the incident a receiver holds under that id
    /// goes on, so its close keeps to the silence with what the check decided for the group. The group
    /// taken again inherits the open incident, and its own close, once it is quiet, goes through.</para>
    ///
    /// <para><see cref="Dispatch"/> and <see cref="Audible"/> ask it of every notice a silence mutes, the
    /// rule's and each group's, and nothing else decides. To whom a close that goes through is sent: every
    /// receiver but those known to have been handed nothing of the incident
    /// (<see cref="MutableState.Missed"/>, <see cref="AlertFiredEvent.For"/>). Which of those the rule's
    /// severity leaves is the dispatcher's, with a silence or without (<see cref="AlertDispatcher.PartsOf"/>).</para>
    /// </summary>
    /// <param name="state">What the notice says: <see cref="AlertState.Ok"/> for a close.</param>
    /// <param name="goesOn">Whether the incident it closes goes on under the same id: the same check
    /// took the group again, pending or firing. Never for a rule's own state, whose incident is under
    /// the rule's id: a rule split now opens its groups under theirs.</param>
    /// <param name="open">Whether a receiver has the incident it closes open.</param>
    internal static bool PassesSilence(AlertState state, bool goesOn, bool open) =>
        state == AlertState.Ok && !goesOn && open;

    /// <summary>
    /// What of a rule is muted at one check: the rule whole — by a silence of it or a maintenance window —
    /// or the groups silenced on their own. Read once a check (<see cref="MutingOf"/>) and used for all of
    /// it, so a silence made while the check runs does not part what a row says the receivers hold
    /// from what was sent.
    /// </summary>
    private sealed record Muting(bool Whole, IReadOnlySet<string>? Groups)
    {
        /// <summary>Whether the rule's own notice is muted — or, with <paramref name="groupId"/>, that group's.</summary>
        public bool Mutes(string? groupId = null) => Whole || groupId is not null && Groups?.Contains(groupId) == true;
    }

    /// <summary>What is muted of a rule now: a silence of the whole rule mutes every group, a silence of one group that group only.</summary>
    private Muting MutingOf(AlertRule rule, DateTimeOffset now)
    {
        if (IsInMaintenance(rule, now)) return new Muting(true, null);
        PurgeExpiredSilences();
        HashSet<string>? groups = null;
        foreach (var s in _silences.Values)
        {
            if (s.RuleId != rule.Id || s.Until <= DateTimeOffset.UtcNow) continue;
            if (s.GroupId is null) return new Muting(true, null);
            (groups ??= new(StringComparer.Ordinal)).Add(s.GroupId);
        }
        return new Muting(false, groups);
    }

    /// <summary>
    /// Puts one notice of a rule's own state in its check's outbox, unless it is muted and does not go
    /// through (<see cref="PassesSilence"/>). True when it changed what the receivers hold of the rule's
    /// incident, for the caller to write. Under the state.
    /// </summary>
    /// <param name="muted">Whether the rule is muted at this check (<see cref="MutingOf"/>).</param>
    private bool Dispatch(List<AlertFiredEvent> outbox, AlertRule rule, MutableState st, AlertState state, double value, DateTimeOffset now,
        bool muted, bool escalation = false, string? note = null, string? readNote = null)
    {
        if (muted && !PassesSilence(state, goesOn: false, st.Open)) return false;
        var fired = new AlertFiredEvent
        {
            Rule = rule, State = state, Value = value, At = now, IsEscalation = escalation, Note = note, ReadNote = readNote,
            Missed = muted ? st.Missed : null, Reached = st.Reached,
        };
        _onDispatchForTest?.Invoke(fired);
        outbox.Add(fired);
        return state == AlertState.Ok ? st.Closed() : st.Handed(AlertDispatcher.ReceiversOf(rule, escalation));
    }

    /// <summary>
    /// Hands what one check of one rule decided to send to the channels as one, off the evaluating
    /// thread: each receiver gets it in the order it was decided — the rule's or its groups' close,
    /// then resolves, first notifications, re-sends, escalations
    /// (<see cref="AlertDispatcher.PartsOf"/>). Each went out on its own before, so a resolve and a
    /// trigger of one group could reach a receiver either way round.
    ///
    /// <para><b>One check after another, at each receiver.</b> A receiver's part of a rule's check
    /// goes when its part of the rule's check before has ended — answered, or given up at its own time
    /// limit — so a slow receiver cannot get a group's resolve of one check before the trigger of the
    /// check before it, which would leave PagerDuty an incident nobody closes. The rule's other
    /// receivers do not wait for it: each has its own chain (<see cref="SendChain"/>), so a receiver
    /// that does not answer holds back only its own notifications, as it did when each went on its
    /// own. Past <see cref="MaxWaitingBatches"/> parts waiting at one receiver, the oldest of them
    /// goes at once, beside the part it waited for, and the new one takes its place at the end: no
    /// part overtakes one decided before it that still waits, only the answer of the one on the wire
    /// is not waited for, and the log says so (<see cref="WarnOrderNotKept"/>).</para>
    ///
    /// <para>A receiver is known by where it sends (<see cref="AlertDispatcher.ReceiverOf"/>), not by
    /// its place in the rule: an edit that keeps a channel's receiver — its tier, its least severity,
    /// its place among the channels changed — keeps the order of what that receiver is sent across
    /// the edit; one that changes where it sends starts a chain of its own, as the receiver is a
    /// new one, and the old receiver's chain ends with what it was handed.</para>
    /// </summary>
    private void Send(AlertRule rule, List<AlertFiredEvent> outbox)
    {
        if (outbox.Count == 0) return;
        var batch = outbox.ToArray();
        _onSendForTest?.Invoke(batch);
        _dispatcher.LogEvents(batch);
        var parts = AlertDispatcher.PartsOf(batch);
        if (parts.Count == 0) return;

        var sends = new Task[parts.Count];
        List<AlertDispatcher.ReceiverPart>? unordered = null;
        lock (_chainLock)
            for (int i = 0; i < parts.Count; i++)
                sends[i] = Chain(rule.Id, parts[i], ref unordered);
        if (unordered is not null)
            foreach (var part in unordered) WarnOrderNotKept(rule, part);

        var sending = sends.Length == 1 ? sends[0] : Task.WhenAll(sends);
        _sending.TryAdd(sending, rule.Id);
        _ = sending.ContinueWith(
            static (t, all) => ((ConcurrentDictionary<Task, string>)all!).TryRemove(t, out _), _sending,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Puts one receiver's part of a rule's check in its turn (<see cref="Send"/>): at once when the
    /// receiver's part of the rule's check before has ended, else after it — or, past
    /// <see cref="MaxWaitingBatches"/> parts waiting, the oldest waiting goes now and this one waits at
    /// the end, added to <paramref name="unordered"/>. Under <see cref="_chainLock"/>.
    /// </summary>
    private Task Chain(string ruleId, AlertDispatcher.ReceiverPart part, ref List<AlertDispatcher.ReceiverPart>? unordered)
    {
        var key = (ruleId, part.Receiver);
        if (!_chains.TryGetValue(key, out var chain) || chain.Tail.IsCompleted)
        {
            var now = Task.Run(() => _dispatcher.SendPartAsync(part));
            _chains[key] = new SendChain { Tail = now };
            return now;
        }
        if (chain.Waiting.Count >= MaxWaitingBatches)
        {
            var oldest = chain.Waiting.First!;
            chain.Waiting.RemoveFirst();
            oldest.Value.TrySetResult();
            (unordered ??= []).Add(part);
        }
        var turn   = chain.Waiting.AddLast(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var before = chain.Tail;
        var sending = Task.Run(() => SendInTurnAsync(chain, turn, before, part));
        chain.Tail = sending;
        return sending;
    }

    /// <summary>
    /// A part that waits its turn: it goes once the part before it has ended — or at once, let go as
    /// the oldest waiting past <see cref="MaxWaitingBatches"/> — and is no longer counted as waiting.
    /// </summary>
    private async Task SendInTurnAsync(SendChain chain, LinkedListNode<TaskCompletionSource> turn, Task before, AlertDispatcher.ReceiverPart part)
    {
        await Task.WhenAny(before, turn.Value.Task).ConfigureAwait(false);
        lock (_chainLock)
            if (turn.List is not null) chain.Waiting.Remove(turn);
        await _dispatcher.SendPartAsync(part).ConfigureAwait(false);
    }

    /// <summary>
    /// One receiver's parts of a rule's checks in flight (<see cref="Chain"/>): the last one handed
    /// over, which the next waits for, and the ones waiting their turn, oldest first — each let go by
    /// its node when it goes. Under <see cref="_chainLock"/>.
    /// </summary>
    private sealed class SendChain
    {
        public required Task Tail;
        public readonly LinkedList<TaskCompletionSource> Waiting = new();
    }

    /// <summary>Test seam: how many of a rule's checks' parts wait their turn at a channel's receiver (<see cref="Chain"/>).</summary>
    internal int WaitingForTest(string ruleId, AlertChannel channel)
    {
        lock (_chainLock)
            return _chains.TryGetValue((ruleId, AlertDispatcher.ReceiverOf(channel)), out var chain) ? chain.Waiting.Count : 0;
    }

    /// <summary>Test seam: how many checks' batches are handed to the channels and not all answered (<see cref="_sending"/>).</summary>
    internal int SendingCountForTest => _sending.Count;

    private readonly Lock _chainLock = new();
    /// <summary>
    /// By rule id and receiver (<see cref="AlertDispatcher.ReceiverOf"/>); under <see cref="_chainLock"/>.
    /// A chain that has ended is dropped once a cycle (<see cref="ForgetSentChains"/>).
    /// </summary>
    private readonly Dictionary<(string Rule, string Receiver), SendChain> _chains = new();

    /// <summary>
    /// How many of a rule's checks' parts may wait at one receiver for the one before them. Each send
    /// has a time limit of its own — 15 s for a request, PagerDuty's retries within a budget of their
    /// own, 30 s for an email — so a part ends; a receiver that takes its limit at every send holds
    /// the rule's next ones that long, and past these the oldest waiting stops waiting for the answer
    /// of the one on the wire. Internal and settable for tests.
    /// </summary>
    internal int MaxWaitingBatches { get; set; } = 4;

    private void ForgetSentChains()
    {
        lock (_chainLock)
        {
            List<(string, string)>? ended = null;
            foreach (var (key, chain) in _chains)
                if (chain.Tail.IsCompleted) (ended ??= []).Add(key);
            if (ended is not null) foreach (var key in ended) _chains.Remove(key);
        }
    }

    /// <summary>
    /// Says, once a minute per rule and receiver, that the oldest of a receiver's waiting parts went
    /// without waiting for the answer of the one before it. The receiver is named by its channel's
    /// place in the rule and its type: its hook or key is a secret.
    /// </summary>
    private void WarnOrderNotKept(AlertRule rule, AlertDispatcher.ReceiverPart part)
    {
        long now = _time.GetTimestamp();
        var key = (rule.Id, part.Receiver);
        if (_orderWarned.TryGetValue(key, out var last) && _time.GetElapsedTime(last, now) < UnavailableWarnInterval) return;
        _orderWarned[key] = now;
        _logger.LogWarning(
            "Alert rule {Rule}: {Waiting} of its checks' notifications already wait for its channel {Position} ({Type}), which "
          + "has not answered the one before them, so the oldest of them went without waiting for that answer — that receiver "
          + "may get them out of the order they were decided in. The rule's other channels keep theirs. Said at most once a "
          + "minute per channel", rule.Id, MaxWaitingBatches, part.Position, part.First.Type);
    }

    /// <summary>When the order of a rule's receiver was last said not kept (<see cref="WarnOrderNotKept"/>), by rule id and receiver.</summary>
    private readonly ConcurrentDictionary<(string Rule, string Receiver), long> _orderWarned = new();

    /// <summary>
    /// What the checks have handed to the channels and the channels have not all answered yet, with
    /// the rule each is of (<see cref="Send"/>) — a batch waiting its turn too.
    /// </summary>
    private readonly ConcurrentDictionary<Task, string> _sending = new();

    // ── A check that fails ───────────────────────────────────────────────────

    /// <summary>When each rule's failure was last said, and how many of its checks failed since; see <see cref="WarnFailed"/>.</summary>
    private readonly ConcurrentDictionary<string, (long At, int Since)> _failedWarned = new();

    /// <summary>
    /// Says a rule's failed check with its stack, at most once a minute per rule, with how many of its
    /// checks failed since the last such line — not at every cycle, 5 760 lines a day for a rule that
    /// always fails. A line that cannot be said is tried again at the next failure.
    /// </summary>
    private void WarnFailed(AlertRule rule, Exception ex)
    {
        long now = _time.GetTimestamp();
        var (last, since) = _failedWarned.GetValueOrDefault(rule.Id);
        if (last != 0 && _time.GetElapsedTime(last, now) < UnavailableWarnInterval)
        {
            _failedWarned[rule.Id] = (last, since + 1);
            return;
        }
        _logger.LogWarning(ex,
            "Failed to evaluate alert rule {Rule}: it was passed by (skipped: failed). {Since} more of its checks failed since "
          + "the last such line. Said at most once a minute per rule", rule.Id, since);
        _failedWarned[rule.Id] = (now, 0);
    }

    /// <summary>When each rule's write that did not go through was last said, and how many failed since; see <see cref="WarnUnwritten"/>.</summary>
    private readonly ConcurrentDictionary<string, (long At, int Since)> _unwrittenWarned = new();

    /// <summary>
    /// Says a rule's write to the alert store that did not go through — its state, its groups' rows,
    /// their delete — and what writes it again (<paramref name="what"/>), with the error and its stack,
    /// at most once a minute per rule, with how many of its writes failed since the last such line: a
    /// store that refuses every write would otherwise say so at every check of every rule, each with
    /// all its groups to write again, and at every cycle for a rule whose rows wait to be deleted.
    /// </summary>
    private void WarnUnwritten(string ruleId, string what, Exception? error)
    {
        long now = _time.GetTimestamp();
        var (last, since) = _unwrittenWarned.GetValueOrDefault(ruleId);
        if (last != 0 && _time.GetElapsedTime(last, now) < UnavailableWarnInterval)
        {
            _unwrittenWarned[ruleId] = (last, since + 1);
            return;
        }
        _logger.LogError(error,
            "Alert rule {Rule}: {What}. {Since} more of its writes to the alert store failed since the last such line. Said at "
          + "most once a minute per rule", ruleId, what, since);
        _unwrittenWarned[ruleId] = (now, 0);
    }

    /// <summary>
    /// How long a stop waits for what the last checks handed to the channels (<see cref="DisposeAsync"/>):
    /// a resolve cut off by the stop leaves an incident open at its receiver. Short — a channel that
    /// does not answer must not hold the server's stop, whose whole budget is the host's.
    /// </summary>
    internal TimeSpan SendDrainLimit { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Test seam: run as the stop's drain of the notifications begins, before it takes their list — where a test throws
    /// what that list's allocation, or the wait's over it, would throw out of memory. Null in production.
    /// </summary>
    internal Action? _onSendDrainForTest;

    /// <summary>
    /// Test seam: what one check of one rule hands to the channels as one (<see cref="Send"/>), on the
    /// evaluating thread. Null in production.
    /// </summary>
    internal Action<IReadOnlyList<AlertFiredEvent>>? _onSendForTest;

    /// <summary>
    /// The notices of a check's groups that are heard: those not muted, and the closes that go through
    /// (<see cref="PassesSilence"/>), each of these with the receivers it does not go to.
    /// </summary>
    /// <param name="goOn">The groups whose incident goes on (<see cref="GroupStep.GoOn"/>).</param>
    private static List<AlertGroupNotice> Audible(
        Muting muting, AlertState state, List<AlertGroupNotice> groups, IReadOnlySet<string>? goOn = null)
    {
        var audible = new List<AlertGroupNotice>(groups.Count);
        foreach (var g in groups)
            if (!muting.Mutes(g.Id)) audible.Add(g with { Missed = null });
            else if (PassesSilence(state, goOn?.Contains(g.Id) == true, g.Open)) audible.Add(g);
        return audible;
    }

    /// <summary>
    /// ONE notification for the groups of a rule that did the same thing at this check — fired,
    /// resolved, were re-sent or escalated together — rather than one per group: a rule over a
    /// hundred services must not send a hundred messages in one breath.
    /// </summary>
    /// <param name="audible">The groups heard (<see cref="Audible"/>).</param>
    private void DispatchGroups(
        List<AlertFiredEvent> outbox, AlertRule rule, AlertState state, List<AlertGroupNotice> audible, DateTimeOffset now,
        int firing, int overLimit, bool escalation = false, string? readNote = null)
    {
        if (audible.Count == 0) return;
        audible.Sort((a, b) => rule.FiresAbove ? b.Value.CompareTo(a.Value) : a.Value.CompareTo(b.Value));

        var fired = new AlertFiredEvent
        {
            Rule = rule, State = state, Value = audible[0].Value, At = now, IsEscalation = escalation,
            Groups = audible,
            OtherFiring = Math.Max(0, firing - (state == AlertState.Ok ? 0 : audible.Count)),
            GroupsOverLimit = overLimit,
            ReadNote = readNote,
        };
        _onDispatchForTest?.Invoke(fired);
        outbox.Add(fired);
    }

    /// <summary>
    /// Test seam: every notification the state machine decides to send, on the evaluating thread,
    /// BEFORE it is handed to the pool — so "nothing was dispatched" is a count a test reads when the
    /// tick returns, not a fire-and-forget it has to wait out. Null in production.
    /// </summary>
    internal Action<AlertFiredEvent>? _onDispatchForTest;

    /// <param name="note">Why a resolve the rule's own check did not decide happened (<see cref="HistoryNote"/>).</param>
    private void Record(AlertRule rule, AlertState state, double value, DateTimeOffset now,
        string? groupId = null, string? groupLabel = null, string? note = null)
    {
        var entry = new AlertHistoryEntry
        {
            RuleId = rule.Id, RuleName = rule.Name, Severity = rule.Severity,
            State = state, Value = value, Threshold = rule.EffectiveThreshold, At = now,
            GroupId = groupId, Group = groupLabel, Note = note,
        };
        lock (_histLock)
        {
            _history[_histHead] = entry;
            _histHead = (_histHead + 1) % HistoryCapacity;
            if (_histCount < HistoryCapacity) _histCount++;
        }
        _persist.AppendHistory(entry);
    }

    private void PurgeExpiredSilences()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, s) in _silences)
            if (s.Until <= now) _silences.TryRemove(id, out _);
    }

    // ── Value computation per source ────────────────────────────────────────────

    /// <summary>
    /// The rule's value — or, when the store behind it could not answer truly, which way it could
    /// not (#95). A store that has closed answers EMPTY, and one still loading — or degraded, done
    /// loading without having reached everything on disk (#94) — answers a PART; either, taken as a
    /// number, is a 0 (or a low count) that resolves every firing "&gt;" rule and fires every "&lt;"
    /// one. The store is asked instead of the answer being guessed at. A degraded store's answer is
    /// acted on only when <see cref="AlertEvaluatorOptions.EvaluateOnDegradedStore"/> says so.
    ///
    /// <para><b>Asked twice, around the read, and each question catches one state.</b> The partial
    /// states are a prefix of a store's life — Loading, then Degraded from the end of its load or
    /// never; a trace store's Degraded can end in Available once its background retries have read or
    /// settled what its load could not (#183), a log store's once its maintenance has decided the
    /// interrupted merge's output that was all it waited for — committed it whole, set it aside torn,
    /// or found it gone — and nothing goes back to a partial state — so:</para>
    /// <list type="bullet">
    /// <item>BEFORE the read catches <see cref="QueryAvailability.Loading"/> and
    /// <see cref="QueryAvailability.Degraded"/>. A read that ran while the store was partial began
    /// while it was, so this question, asked earlier still, saw it too. Asked only AFTER, it would
    /// miss a load — or a trace store's retry — that finished during the read: the read's snapshot
    /// of the cold tier was taken before it.</item>
    /// <item>AFTER the read catches <see cref="QueryAvailability.Closed"/>. A read that met a closed
    /// door is followed by this question, which sees the same door. Asked only BEFORE, it misses the
    /// tick that began open and read after the close — the race #84 closed for the host stop.</item>
    /// </list>
    ///
    /// <para><b>The log store differs in one way: closed, it THROWS.</b> Once its teardown has
    /// collected its hot tiers, its reader snapshot raises <see cref="ObjectDisposedException"/>
    /// instead of answering. The rule was never resolved by that, but every rule over it logged a
    /// failure with a stack trace on every tick. A read the store's own close cut short is now the
    /// Closed answer it is: skipped, and said once a minute. An ObjectDisposedException from a store
    /// that is NOT closed is still a failure, and still reported as one.</para>
    ///
    /// <para>An AVAILABLE value can still be NaN (#92): a metric window with points and not one
    /// finite. The caller tests <see cref="AlertReading.Availability"/> first and NaN second.</para>
    ///
    /// <para><b>One reading for the check, the preview and the history check.</b> All three call this
    /// with the window they want, so the number the editor shows is the number a check acts on.
    /// A log read that scans the store takes the search slot it is handed (<see cref="AlertSearchSlot"/>,
    /// <see cref="ScansLogStore"/>): the cycle's one, or the preview's own; a slot refused is a
    /// <see cref="AlertReading.Busy"/> reading that read nothing. The header count takes none. A log rule whose filter does not parse reads nothing either: its reading
    /// carries the parser's message (<see cref="AlertReading.Error"/>).</para>
    /// </summary>
    /// <param name="preview">The editor's preview, not an evaluation: says nothing in the log (see
    /// <see cref="WarnNonFinite"/>).</param>
    /// <param name="readAt">When the read is made — <paramref name="to"/> for a check and a preview, the
    /// moment of the replay for a history point. A span read that stops at its limit holds no span
    /// longer than from where it stopped to this (<see cref="AlertReading.SampleLongestMs"/>).</param>
    /// <param name="filter">A log rule's filter compiled by the caller for all its reads — a history check's, for its
    /// windows (<see cref="FilterOf"/>).</param>
    /// <param name="admits">A preview's: see <see cref="PreviewReadingAsync"/>.</param>
    internal async ValueTask<AlertReading> ReadAsync(
        AlertRule rule, DateTimeOffset from, DateTimeOffset to, AlertSearchSlot slot, CancellationToken ct, bool preview = false,
        DateTimeOffset? readAt = null, CompiledFilter? filter = null, Func<object, bool>? admits = null)
    {
        IQueryAvailability? store = rule.Source switch
        {
            AlertSource.Metric => _metrics,
            AlertSource.Trace  => rule.IsTraceCount ? _traceLists : _traceStats,
            _                  => _storage,
        };

        var before = store?.Availability ?? QueryAvailability.Available;
        if (!CanActOn(before)) return AlertReading.Unavailable(before);

        if (rule.Source == AlertSource.Log)
        {
            if (LogQueryError(rule) is { } error) return AlertReading.Failed(error);
            // Compiled once for the whole read: the header shape, and the scan or the select.
            filter = FilterOf(rule, preview, filter);
            // A slot only for a read that SCANS the store. The header count reads the catalog and
            // the events' headers — milliseconds, no budget — and never queued behind the Logs
            // page's searches: a "volume over the window" rule is checked even when every slot is
            // taken, as it was before slots were asked for.
            if (ScansLogStore(rule, filter) && !await slot.EnsureAsync(ct).ConfigureAwait(false)) return AlertReading.Refused();
        }

        AlertReading reading;
        try
        {
            reading = rule.Source switch
            {
                AlertSource.Metric when rule.IsPerGroup => await MetricGroupsAsync(rule, from, to, ct, preview),
                AlertSource.Metric           => AlertReading.Single(await MetricValueAsync(rule, from, to, ct, preview)),
                AlertSource.Trace            => await TraceReadingAsync(rule, from, to, readAt ?? to, ct, preview),
                _ when rule.IsLogAggregation => await LogAggregationAsync(rule, from, to, ct, preview, filter, admits),
                _                            => await LogCountAsync(rule, from, to, ct, preview, filter),
            };
        }
        catch (ObjectDisposedException) when (store?.Availability == QueryAvailability.Closed)
        {
            return AlertReading.Unavailable(QueryAvailability.Closed);
        }

        var after = store?.Availability ?? QueryAvailability.Available;
        if (!CanActOn(after)) return AlertReading.Unavailable(after);

        return reading;
    }

    /// <summary>
    /// Whether a store's answer may be acted on in <paramref name="availability"/>: an Available
    /// store's always, a Degraded one's only when the operator has chosen rules over its partial data
    /// to rules that wait for a restart (<see cref="AlertEvaluatorOptions.EvaluateOnDegradedStore"/>).
    /// </summary>
    private bool CanActOn(QueryAvailability availability) =>
        availability == QueryAvailability.Available
        || (availability == QueryAvailability.Degraded && _evaluateOnDegraded);

    /// <summary>
    /// Records that a rule was left as it was because its store cannot answer. Nothing is logged
    /// here: the tick's skips are counted per (source, Loading, Degraded or Closed) and said once, by
    /// <see cref="FlushUnavailableWarnings"/> after the tick's last rule — so a line counts the
    /// whole tick, not the first rule of it.
    /// </summary>
    private void WarnUnavailable(AlertRule rule, QueryAvailability why)
    {
        int i = ((int)rule.Source % SourceCount) * StatesPerSource + SlotOf(why);
        Interlocked.Increment(ref _unavailableSkipped[i]);
        Volatile.Write(ref _unavailableLastRule[i], rule.Id);
    }

    /// <summary>
    /// Says, once a tick and at most once a minute per SOURCE AND STATE, that rules are being left
    /// as they were because their store cannot answer. Not per rule: a closed store skips every
    /// rule that reads it, on every tick, and a line per rule per tick would bury the log for as
    /// long as the store stays down. Loading, Degraded and Closed have a slot each, so a store that
    /// finishes loading and then closes within the minute is still reported closed at once — and a
    /// store whose load ends Degraded is reported Degraded at once, not a minute after its Loading
    /// line; and each line counts every evaluation its slot skipped since its last line — the ticks
    /// it was held back included — so the rules it does not name are accounted for.
    ///
    /// <para>A Degraded line says what Loading's need not: how it ends — a metric store's at a restart;
    /// a log store's at a restart too, unless all it waits for is an interrupted merge's output, which
    /// its maintenance decides once it can read it — commits it whole, or sets it aside torn — or finds
    /// it gone; a trace store's once its background retries have read or settled what its load could
    /// not (#183) — and the setting that evaluates the rules anyway. A trace file settled as damaged
    /// or gone is not read: the window it claims is read in part from then on, and said so
    /// (<see cref="AlertReading.UnreadData"/>), so the line does not call the store whole. The trace
    /// store's line is in the past tense: held for up to a minute, it can be said after the store has
    /// become Available.</para>
    /// </summary>
    private void FlushUnavailableWarnings()
    {
        long now = _time.GetTimestamp();
        for (int i = 0; i < _unavailableSkipped.Length; i++)
        {
            if (Volatile.Read(ref _unavailableSkipped[i]) == 0) continue;

            long last = Volatile.Read(ref _unavailableWarnedAt[i]);
            if (last != 0 && _time.GetElapsedTime(last, now) < UnavailableWarnInterval) continue;   // held: it keeps counting
            if (Interlocked.CompareExchange(ref _unavailableWarnedAt[i], now, last) != last) continue;

            int skipped = Interlocked.Exchange(ref _unavailableSkipped[i], 0);
            var why     = StateOfSlot(i % StatesPerSource);
            var source  = (AlertSource)(i / StatesPerSource);
            string? rule = Volatile.Read(ref _unavailableLastRule[i]);
            if (why == QueryAvailability.Degraded && source == AlertSource.Trace)
                _logger.LogWarning(
                    "Alert rule {Rule} was not evaluated: the {Source} store was {Availability} (its startup "
                  + "read did not reach everything on disk. What it could not read it tries again in the "
                  + "background, and once nothing is left to try its rules are evaluated again, with no "
                  + "restart — a window that held a file it settled as damaged or gone is read in part from "
                  + "then on, and said so), so its "
                  + "answer would have been {Answer}, not a value — {Skipped} rule evaluation(s) skipped for "
                  + "this reason since the last such line. Rules keep their state and nothing is sent; set "
                  + "Ameto:Alerts:EvaluateOnDegradedStore to evaluate them on what the store has instead. "
                  + "Said at most once a minute per source and state",
                    rule, source, why, "partial", skipped);
            else if (why == QueryAvailability.Degraded && source == AlertSource.Log)
                _logger.LogWarning(
                    "Alert rule {Rule} was not evaluated: the {Source} store is {Availability} (it could not "
                  + "load everything on disk at startup, and stays partial until a restart — unless all it "
                  + "waits for is the output of an interrupted merge it could not read, which its maintenance "
                  + "decides once it can — commits it whole, or sets it aside torn — or finds it gone), so its "
                  + "answer would be {Answer}, not a value — {Skipped} rule "
                  + "evaluation(s) skipped for this reason since the last such line. Rules keep their state "
                  + "and nothing is sent; set Ameto:Alerts:EvaluateOnDegradedStore to evaluate them on what "
                  + "the store has instead. Said at most once a minute per source and state",
                    rule, source, why, "partial", skipped);
            else if (why == QueryAvailability.Degraded)
                _logger.LogWarning(
                    "Alert rule {Rule} was not evaluated: the {Source} store is {Availability} (it could not "
                  + "load everything on disk at startup, and stays partial until a restart), so its answer "
                  + "would be {Answer}, not a value — {Skipped} rule evaluation(s) skipped for this reason "
                  + "since the last such line. Rules keep their state and nothing is sent; set "
                  + "Ameto:Alerts:EvaluateOnDegradedStore to evaluate them on what the store has instead. "
                  + "Said at most once a minute per source and state",
                    rule, source, why, "partial", skipped);
            else
                _logger.LogWarning(
                    "Alert rule {Rule} was not evaluated: the {Source} store is {Availability}, so its answer "
                  + "would be {Answer}, not a value — {Skipped} rule evaluation(s) skipped for this reason "
                  + "since the last such line. Rules keep their state and nothing is sent. Said at most once "
                  + "a minute per source and state",
                    rule, source, why, why == QueryAvailability.Loading ? "partial" : "empty", skipped);
        }
    }

    private static readonly TimeSpan UnavailableWarnInterval = TimeSpan.FromMinutes(1);

    /// <summary>The <see cref="AlertSource"/> values: Log, Metric, Trace.</summary>
    private const int SourceCount = 3;

    /// <summary>The states a rule is skipped for, a warning slot each per source: Loading, Degraded, Closed.</summary>
    private const int StatesPerSource = 3;

    private static int SlotOf(QueryAvailability why) => why switch
    {
        QueryAvailability.Loading  => 0,
        QueryAvailability.Degraded => 1,
        _                          => 2,   // Closed
    };

    private static QueryAvailability StateOfSlot(int slot) => slot switch
    {
        0 => QueryAvailability.Loading,
        1 => QueryAvailability.Degraded,
        _ => QueryAvailability.Closed,
    };

    /// <summary>
    /// Last <see cref="_time"/> timestamp a warning was logged, per (<see cref="AlertSource"/>,
    /// state) — index <c>source * StatesPerSource + SlotOf(state)</c>; 0 = never.
    /// </summary>
    private readonly long[] _unavailableWarnedAt = new long[SourceCount * StatesPerSource];

    /// <summary>Evaluations skipped per slot of <see cref="_unavailableWarnedAt"/> since its last line.</summary>
    private readonly int[] _unavailableSkipped = new int[SourceCount * StatesPerSource];

    /// <summary>The most recent rule skipped per slot — the one a line names.</summary>
    private readonly string?[] _unavailableLastRule = new string?[SourceCount * StatesPerSource];
    /// <summary>
    /// Safety bound for the scanning fallback. It replaces a hard 10 000 that was NOT a
    /// safety bound but a silent ceiling: a rule counting more than that reported exactly
    /// 10 000, so "more than 20 000 errors" could never fire, and every firing rule
    /// reported a value that was not the count. Reaching this one is logged.
    /// </summary>
    private const int MaxScannedForCount = 1_000_000;

    /// <summary>The index of the cycle's last rule whose read scans the log store; -1 when none does.</summary>
    private int LastScanningRule(IReadOnlyList<AlertRule> rules)
    {
        for (int i = rules.Count - 1; i >= 0; i--)
            if (rules[i].Enabled && rules[i].Source == AlertSource.Log && ScansLogStore(rules[i])) return i;
        return -1;
    }

    /// <summary>
    /// Whether reading this log rule scans the store, and so takes a search slot: a <c>select</c>
    /// always (it runs the Logs page's executor), a plain count unless it is the header count —
    /// the shape <see cref="LogValueAsync"/> answers from headers alone.
    /// </summary>
    private bool ScansLogStore(AlertRule rule, CompiledFilter? filter = null) =>
        rule.IsLogAggregation || !(TryHeaderShape(rule.Filter, filter, out var levels, out _) && levels is null);

    /// <summary>
    /// A plain count: the header count, or the scan. A scan cut short — its budget, or the cap —
    /// is a FLOOR, and the reading says so (<see cref="AlertReading.Partial"/>); a check acts on it
    /// as it always has (a floor past a "&gt;" threshold still fires), and a preview or a history
    /// check shows it as partial.
    /// </summary>
    /// <param name="preview">The editor's preview or a history check, not an evaluation: a read it
    /// cut short is said in its own answer, not in the log as if a check had been.</param>
    private async Task<AlertReading> LogCountAsync(
        AlertRule rule, DateTimeOffset from, DateTimeOffset to, CancellationToken ct, bool preview, CompiledFilter? own)
    {
        var (count, cutShort) = await LogValueAsync(rule, from, to, ct, preview, own);
        var reading = AlertReading.Single(count);
        return cutShort is null ? reading : new AlertReading
        {
            Values = reading.Values, GroupsFound = reading.GroupsFound, Partial = true, PartialReason = cutShort,
        };
    }

    private async Task<(double Count, string? CutShort)> LogValueAsync(
        AlertRule rule, DateTimeOffset from, DateTimeOffset to, CancellationToken ct, bool preview, CompiledFilter? own)
    {
        // FAST PATH — and only where it is actually fast. The header aggregator reads three
        // columns instead of materialising events, but it consults NO index: it decompresses
        // every block of every segment in the window. The scan does the opposite — for a
        // named level it gets an exact index hint, and flushes write level-pure segments, so
        // it touches almost nothing. So the aggregator is used exactly when the scan has
        // nothing to narrow with: when the rule constrains no level at all ("volume over the
        // last five minutes", optionally for one service), where the scan would otherwise
        // materialise every event it counts.
        //
        // That case is now much cheaper still: with no service filter a cold segment lying
        // entirely inside the window is counted from its catalog entry alone, so a 24-hour
        // rule over 500 segments opens the two boundary segments instead of all 500, every
        // 15 seconds. See the totalsOnly parameter on AggregateLogVolumeAsync.
        if (TryHeaderShape(rule.Filter, own, out var levels, out var service) && levels is null)
            return (await HeaderCountAsync(from, to, service, ct), null);

        var req = new QueryRequest
        {
            Filter    = rule.Filter,
            Prepared  = own,
            FromUtc   = from,
            ToUtc     = to,
            Count     = MaxScannedForCount,
            Direction = QueryDirection.Backward,
        };

        // A budget per rule. The cap alone bounds the RESULT, not the work: a filter that
        // matches nothing still walks the catalog, and the evaluation loop runs rules one
        // after another, so one slow rule delays every rule behind it — and the loop waits
        // its interval AFTER the cycle, so the delay compounds.
        using var budget = StartRuleBudget(ct);

        const string expired = "its evaluation budget expired";
        int count = 0;
        try
        {
            await foreach (var _ in _logQuery.ExecuteAsync(req, budget.Token))
            {
                if (++count >= MaxScannedForCount) break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (!preview) WarnPartialCount(rule, count, expired);
            return (count, expired);
        }

        // The executor ENDS its stream when its token is cancelled — it does not throw — so a
        // budget that ran out is seen here, not only in the catch above: what was counted is a floor.
        // Whoever's budget it was: the CALLER's — a history's, a call's — cut the window short as well, and
        // the count so far, often a 0, passed for the whole window's.
        if (budget.IsCancellationRequested)
        {
            if (!preview && !ct.IsCancellationRequested) WarnPartialCount(rule, count, expired);
            return (count, expired);
        }

        if (count < MaxScannedForCount)
        {
            // Read to its end, and events may be missing all the same: the filter's pattern ran out of time on them.
            string? ranOut = own?.PartialReason;
            if (ranOut is not null && !preview) WarnPartialCount(rule, count, ranOut);
            return (count, ranOut);
        }
        const string capped = "the scan cap was reached";
        if (!preview) WarnPartialCount(rule, count, capped);
        return (count, capped);
    }

    /// <summary>
    /// Says once a minute per rule that a value is a FLOOR rather than a count — the
    /// distinction matters for the number that reaches history and the notification, and
    /// repeating it every tick for the life of a saturating rule would bury the log.
    /// </summary>
    private void WarnPartialCount(AlertRule rule, int count, string why)
    {
        if (!PartialWarnDue(rule)) return;
        _logger.LogWarning(
            "Alert rule {Rule} matched at least {Count} events — {Why}, so the value is a floor, not a count",
            rule.Id, count, why);
    }

    /// <summary>
    /// Whether a line about how a rule's window was read is due: at most one a minute per rule, of
    /// every kind together, timed by the evaluator's clock (<see cref="_time"/>) as its other
    /// once-a-minute lines are.
    /// </summary>
    private bool PartialWarnDue(AlertRule rule)
    {
        long now = _time.GetTimestamp();
        if (_partialWarned.TryGetValue(rule.Id, out var last) && _time.GetElapsedTime(last, now) < PartialWarnInterval) return false;
        _partialWarned[rule.Id] = now;
        return true;
    }

    private static readonly TimeSpan PartialWarnInterval = TimeSpan.FromMinutes(1);

    /// <summary>Last <see cref="_time"/> timestamp a line about a rule's read was logged, per rule (<see cref="PartialWarnDue"/>).</summary>
    private readonly ConcurrentDictionary<string, long> _partialWarned = new();

    /// <summary>
    /// Wall-clock a single rule may spend SCANNING (the header-count path has no budget — see
    /// <see cref="HeaderCountAsync"/>). Comfortably inside <see cref="EvalInterval"/> so a cycle
    /// of several slow rules still finishes before the next one is due.
    ///
    /// <para>Internal and settable for tests only. Zero or negative means "already expired": the
    /// budget token is cancelled before the rule starts, which is the only way to make expiry
    /// deterministic — a timer of 1 ms races whatever it is meant to interrupt.</para>
    /// </summary>
    internal TimeSpan RuleEvaluationBudget { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>A token source that is cancelled when this rule's evaluation budget runs out.</summary>
    private CancellationTokenSource StartRuleBudget(CancellationToken ct)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (RuleEvaluationBudget <= TimeSpan.Zero) budget.Cancel();
        else                                       budget.CancelAfter(RuleEvaluationBudget);
        return budget;
    }

    /// <summary>
    /// Counts straight from event headers over the whole window. <paramref name="service"/>
    /// null means every service; no level is constrained on this path (see the caller).
    /// </summary>
    private async Task<double> HeaderCountAsync(
        DateTimeOffset from, DateTimeOffset to, string? service, CancellationToken ct)
    {
        // The aggregator's axis is (bucket, service, level) and the alert wants one number,
        // so the axis collapses to a single column spanning the window. Total already has the
        // service filter applied, and no level is constrained here, so it is the answer.
        int bucketSeconds = (int)Math.Max(1, Math.Ceiling((to - from).TotalSeconds));
        long minBucket    = from.ToUnixTimeSeconds() / bucketSeconds;

        // The catalog shortcut answers Total and nothing else, and cannot attribute a segment's
        // events to one service — so it is available exactly when no service is filtered.
        bool totalsOnly = service is null;

        // NO per-rule budget on this path, deliberately, unlike the scan below. The scan has a
        // floor to report when its budget expires — the events it counted so far — so a rule
        // that is slow to count can still fire. This aggregation has nothing: cancelled, it
        // returns no number at all, and a rule that always takes longer than the budget would
        // never be evaluated, never change state and never fire, every cycle, for as long as
        // its window is that expensive. A late alert is a smaller failure than a missing one.
        //
        // What the budget protected is the rules behind this one, and the shortcut above is
        // what protects them now: with no service filter a 24-hour window costs the two
        // boundary segments, not the day. A service-filtered rule still decodes the window,
        // exactly as it did before the budget was added here.
        var counts = await _storage.AggregateLogVolumeAsync(
            from, to, minBucket, bucketSeconds, nBuckets: 1,
            serviceFilter: service, ct, totalsOnly);

        return counts.Total;
    }

    /// <summary>
    /// Analyses a rule's filter once and remembers the answer: the filter text of a rule
    /// changes only when someone edits the rule, while this question is asked of every
    /// rule on every tick.
    /// </summary>
    private bool TryHeaderShape(string? filter, CompiledFilter? readFilter, out HashSet<LogLevel>? levels, out string? service)
    {
        // Bounded: the key is caller-supplied filter text, and POST /api/alerts/preview
        // lets a client mint a new one per request. Cleared wholesale rather than evicted
        // one by one — the population that matters is the set of saved rules, which is
        // small, and re-analysing a filter costs one parse.
        if (_headerShapes.Count >= MaxCachedShapes) _headerShapes.Clear();

        // Of the filter the read compiled, when it is this text's: a shape is not worth another compile.
        var shape = _headerShapes.GetOrAdd(filter ?? string.Empty, static (f, own) =>
        {
            try
            {
                var compiled = own is not null && string.Equals(own.Expression ?? string.Empty, f, StringComparison.Ordinal)
                    ? own
                    : CompiledFilter.Compile(f);
                return compiled.TryGetHeaderOnlyShape(out var lv, out var svc)
                    ? new HeaderShape(true, lv, svc)
                    : new HeaderShape(false, null, null);
            }
            catch
            {
                // A filter that will not compile is the scan path's problem to report.
                return new HeaderShape(false, null, null);
            }
        }, readFilter);

        // A COPY of the level set: the caller must not be able to mutate the cached shape.
        levels  = shape.Levels is null ? null : new HashSet<LogLevel>(shape.Levels);
        service = shape.Service;
        return shape.HeaderOnly;
    }

    private readonly ConcurrentDictionary<string, HeaderShape> _headerShapes = new();
    private const int MaxCachedShapes = 512;

    /// <summary>
    /// The filter a log rule's read runs, compiled from the text it runs (<see cref="LogFilterText"/>): the one the
    /// caller compiled for all its reads (<paramref name="own"/>) when it is of that text; a saved rule's own, kept
    /// between checks (<see cref="_ruleFilters"/>); else compiled here — and kept, for a check, unless it compares
    /// <c>@t</c> to a literal: that literal was read for the day it was compiled on
    /// (<see cref="CompiledFilter.ComparesTheTimeToALiteral"/>), so such a rule compiles its filter at every check, as
    /// every rule did. Null where the text does not compile: the read then compiles it and says why, as it did.
    ///
    /// <para>What is kept, by a caller or here, is read by <see cref="CompiledFilter.ForOneRead()"/> of it, so that a value
    /// a pattern ran out of time on leaves that one read partial and no other.</para>
    /// </summary>
    /// <param name="preview">A preview or a history check: reads a draft, which may carry a saved rule's id with
    /// another filter, so keeps nothing.</param>
    private CompiledFilter? FilterOf(AlertRule rule, bool preview, CompiledFilter? own = null)
    {
        string? text = LogFilterText(rule);
        if (own is not null && string.Equals(own.Expression, text, StringComparison.Ordinal)) return own.ForPartOfARead();
        if (!preview && _ruleFilters.TryGetValue(rule.Id, out var kept) && string.Equals(kept.Expression, text, StringComparison.Ordinal))
            return kept.ForOneRead();

        CompiledFilter? compiled;
        try { compiled = CompiledFilter.Compile(text); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { compiled = null; }
        if (preview) return compiled;
        if (compiled is { ComparesTheTimeToALiteral: false }) _ruleFilters[rule.Id] = compiled;
        else                                                   _ruleFilters.TryRemove(rule.Id, out _);
        return compiled;
    }

    /// <summary>
    /// The filter text a log rule's read runs: its own for a count; for a measure or a group-by, the select's —
    /// the rule's trimmed, or none for a blank one (<see cref="AlertLogQuery.TryBuild"/>).
    /// </summary>
    private string? LogFilterText(AlertRule rule) =>
        rule.IsLogAggregation ? LogQueryOf(rule).Query?.FilterText : rule.Filter;

    private readonly record struct HeaderShape(bool HeaderOnly, HashSet<LogLevel>? Levels, string? Service);

    /// <summary>
    /// A metric rule's aggregation as the engine reads it — one it does not know is <c>last</c>, as it
    /// always was: the request, the groups' definition and the notification all read it here.
    /// </summary>
    internal static MetricAggregation AggregationOf(AlertRule rule) =>
        Enum.TryParse<MetricAggregation>(rule.Aggregation, true, out var a) ? a : MetricAggregation.Last;

    /// <summary>The metric engine's query for a rule: its metric, aggregation, label filter and keys.</summary>
    private static MetricQueryRequest MetricRequest(AlertRule rule, DateTimeOffset from, DateTimeOffset to) => new()
    {
        Metric = rule.Metric!,
        From = from, To = to,
        Aggregation = AggregationOf(rule),
        Quantile = rule.Quantile,
        GroupBy = rule.GroupBy,
        Filters = rule.Labels,
    };

    private async Task<double> MetricValueAsync(AlertRule rule, DateTimeOffset from, DateTimeOffset to, CancellationToken ct, bool preview)
    {
        if (string.IsNullOrWhiteSpace(rule.Metric)) return 0;
        var series = await _metrics.QueryAsync(MetricRequest(rule, from, to), ct);

        // Reduce over the whole window (not just the last point — a quiet final
        // interval would read 0 and miss the spike). For ">" thresholds take the
        // peak; for "<" thresholds take the trough.
        double acc = double.NaN;
        int skipped = 0;
        foreach (var s in series) acc = Fold(acc, s.Points, rule.FiresAbove, ref skipped);

        if (skipped > 0 && !preview) WarnNonFinite(rule, skipped, undetermined: double.IsNaN(acc));

        // Points, and not one of them finite: there is no value to compare, and 0 — the answer for
        // an empty window — would decide the rule on data that says nothing. NaN tells the caller
        // to leave the rule's state as it is (see EvaluateAllAsync).
        if (double.IsNaN(acc)) return skipped > 0 ? double.NaN : 0;
        return acc;
    }

    /// <summary>
    /// Folds a series' points into <paramref name="acc"/>: the peak for a rule that fires above its
    /// threshold, the trough below — over the whole window, not its last point.
    ///
    /// <para>A NaN or ±Infinity point is SKIPPED (#92): it is no measurement — an exporter's division
    /// by zero, an empty histogram's mean — and the panel shows it as a gap (the JSON writes it as
    /// null). Folded in, it did damage both ways: Math.Max(acc, NaN) is NaN, which reset the reduction
    /// and dropped the peak before it, and a NaN last in the window came out as 0 — resolving a firing
    /// "&gt;" rule, or firing a "&lt;" rule, with nothing in the log.</para>
    /// </summary>
    private static double Fold(double acc, IReadOnlyList<MetricDataPoint> points, bool wantMax, ref int skipped)
    {
        foreach (var p in points)
        {
            if (!double.IsFinite(p.Value)) { skipped++; continue; }
            if (double.IsNaN(acc)) acc = p.Value;
            else acc = wantMax ? Math.Max(acc, p.Value) : Math.Min(acc, p.Value);
        }
        return acc;
    }

    /// <summary>
    /// A metric rule split by its label keys: the metric engine groups the series itself
    /// (<see cref="MetricQueryRequest.GroupBy"/> — one series per combination of the keys' values,
    /// the label filter applied first), and each group's series is folded over the window as a rule
    /// that is not split folds them all (<see cref="Fold"/>). A group whose every point is NaN or
    /// infinite has no value; a group the window holds no series of is not in the reading — no value,
    /// as for any measure that is not a count.
    /// </summary>
    private async Task<AlertReading> MetricGroupsAsync(
        AlertRule rule, DateTimeOffset from, DateTimeOffset to, CancellationToken ct, bool preview)
    {
        if (string.IsNullOrWhiteSpace(rule.Metric)) return new AlertReading();
        var series = await _metrics.QueryAsync(MetricRequest(rule, from, to), ct);

        var keys    = rule.GroupBy!;
        var byGroup = new Dictionary<string, AlertGroupValue>(series.Count, StringComparer.Ordinal);
        int skipped = 0;
        foreach (var s in series)
        {
            var group = AlertGroup.Of(LabelValues(s.Labels, keys));
            double acc = byGroup.TryGetValue(group.Id, out var known) ? known.Value : double.NaN;
            byGroup[group.Id] = new AlertGroupValue(group, Fold(acc, s.Points, rule.FiresAbove, ref skipped));
        }

        var values = byGroup.Values.ToList();
        if (skipped > 0 && !preview) WarnNonFinite(rule, skipped, undetermined: values.TrueForAll(v => double.IsNaN(v.Value)));
        SortWorstFirst(values, rule);
        return new AlertReading { Values = values, GroupsFound = values.Count };
    }

    /// <summary>A series' values of <paramref name="keys"/>, in order — null for a key it does not carry.</summary>
    private static string?[] LabelValues(LabelSet labels, string[] keys)
    {
        var parts = new string?[keys.Length];
        foreach (var (key, value) in labels)
        {
            int i = Array.IndexOf(keys, key);
            if (i >= 0) parts[i] = value;
        }
        return parts;
    }

    /// <summary>
    /// Says ONCE per rule — per kind: some points skipped, or no value at all — that a metric rule
    /// met non-finite values. Once, because an exporter that sends NaN sends it every interval, and a
    /// line every 15 s for the life of the rule would bury the log; the operator needs to learn it
    /// happens, and which rule it touches.
    ///
    /// <para>Evaluations only, never the editor's preview: a preview of an UNSAVED rule gets a fresh
    /// random id on every click, so each one used to add a permanent entry here, and a preview of a
    /// saved rule spent that rule's only warning on something that decided nothing — and logged "the
    /// rule was not evaluated and keeps its state" for it. Entries of deleted rules are dropped each
    /// tick (<see cref="ForgetDeletedRules"/>), and the set is bounded besides, as
    /// <see cref="_headerShapes"/> is: past <see cref="MaxNonFiniteWarned"/> it is cleared wholesale
    /// (a rule may then say it once more).</para>
    /// </summary>
    private void WarnNonFinite(AlertRule rule, int skipped, bool undetermined)
    {
        if (_nonFiniteWarned.Count >= MaxNonFiniteWarned) _nonFiniteWarned.Clear();
        if (!_nonFiniteWarned.TryAdd((rule.Id, undetermined), 0)) return;
        if (undetermined)
            _logger.LogWarning(
                "Alert rule {Rule}: every point of metric {Metric} in the window is NaN or infinite ({Skipped} point(s)), "
              + "so the rule was not evaluated and keeps its state. Said once per rule",
                rule.Id, rule.Metric, skipped);
        else
            _logger.LogWarning(
                "Alert rule {Rule}: skipped {Skipped} NaN or infinite point(s) of metric {Metric}; the rule is evaluated "
              + "on the finite ones. Said once per rule",
                rule.Id, skipped, rule.Metric);
    }

    private readonly ConcurrentDictionary<(string RuleId, bool Undetermined), byte> _nonFiniteWarned = new();
    private const int MaxNonFiniteWarned = 512;

    private static bool Compare(double value, AlertComparator cmp, double threshold) => cmp switch
    {
        AlertComparator.GreaterThan    => value >  threshold,
        AlertComparator.GreaterOrEqual => value >= threshold,
        AlertComparator.LessThan       => value <  threshold,
        AlertComparator.LessOrEqual    => value <= threshold,
        _                              => false,
    };

    public ValueTask DisposeAsync()
    {
        // Idempotent: AlertsHostedService disposes this from both StopAsync and
        // its own DisposeAsync, and the DI container disposes the singleton too.
        // Cancelling/disposing the CTS twice throws ObjectDisposedException.
        //
        // The later callers WAIT for the first rather than returning on the exchange. Returning
        // let a second stopper (app.Run()'s chain beside the host's own, say) walk on to the
        // engines' teardown while the first was still awaiting a cycle in flight here.
        return _teardown.Run(ref _disposed, DisposeCoreAsync);
    }

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task DisposeCoreAsync()
    {
        StopEvaluating();

        // The wait does not throw for how the loop ended. What it can throw is its own setup running out of memory, and
        // a check is then still reading the stores the host tears down next: it is polled for instead.
        Exception? notSetUp = null;
        try { await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
        catch (Exception ex) { notSetUp = ex; }
        if (notSetUp is not null)
        {
            SharedTeardown.Poll(_loop);
            try { _logger.LogError(notSetUp, "Shutdown could not set up its wait for the alert evaluation loop; the loop has ended since, and the teardown goes on"); }
            catch (Exception) { /* the line is lost; the teardown is not */ }
        }

        if (_loop.Exception?.InnerException is { } fault)
        {
            // A loop that had ended in a fault before shutdown: said, and the teardown goes on —
            // it used to rethrow out of here and skip the source's disposal (#137).
            try { _logger.LogError(fault, "The alert evaluation loop had failed before shutdown — the teardown goes on"); }
            catch (Exception) { /* the line is lost; the teardown is not */ }
        }
        _cts.Dispose();

        // How the drain ended is read off its task. Its await throws only when it cannot be set up (out of memory): the
        // drain, which has a limit of its own, is then polled for, and said. A drain that failed before its own wait — the
        // list of the sends, or the wait over them, could not be made — waited for nothing, and the stop returned with
        // notifications on the wire and no line: the sends are polled for instead, on the same limit and clock, and that
        // is said too.
        long drainBegan = _time.GetTimestamp();
        Exception? notStarted = null;
        Task? drain = null;
        try
        {
            drain = DrainSendsAsync();
            await drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        catch (Exception ex)
        {
            if (drain is null) notStarted = ex;   // the poll below stands in for it, and its line says this
            else
            {
                SharedTeardown.Poll(drain);
                try { _logger.LogError(ex, "Shutdown could not set up its wait for the drain of the alert notifications; it has ended since, and the teardown goes on"); }
                catch (Exception) { /* the line is lost; the teardown is not */ }
            }
        }
        if (drain is not { IsCompletedSuccessfully: true })
            WaitSendsOutByPolling(drainBegan, notStarted ?? drain?.Exception?.InnerException);
    }

    /// <summary>
    /// The drain's stand-in when it waited for nothing (<see cref="DisposeCoreAsync"/>): what is still being sent is polled
    /// for with nothing allocated, up to the drain's limit on the drain's clock, and what is still unanswered then is said
    /// as the drain says it.
    /// </summary>
    private void WaitSendsOutByPolling(long began, Exception? failure)
    {
        while (!_sending.IsEmpty && _time.GetElapsedTime(began) < SendDrainLimit) Thread.Sleep(10);
        try
        {
            _logger.LogError(failure, "Shutdown could not take the list of the alert notifications still being sent; it polled "
                + "for them, up to {Limit}s, and the teardown goes on", SendDrainLimit.TotalSeconds);
        }
        catch (Exception) { /* the line is lost; the teardown is not */ }
        WarnSendsNotWaitedFor(_sending);
    }

    /// <summary>
    /// Waits, up to <see cref="SendDrainLimit"/>, for what the checks handed to the channels before
    /// the stop: the loop has ended, so nothing more is handed over. A part waiting its turn at its
    /// receiver goes only when the part before it there ends (<see cref="Send"/>): behind a receiver
    /// that does not answer, it does not go in that time, and the receivers that answer are not held
    /// by it. What is still unanswered then is said in the log, and left — each send logs its own failure.
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task DrainSendsAsync()
    {
        _onSendDrainForTest?.Invoke();
        var sending = _sending.ToArray();
        if (sending.Length == 0) return;
        // How the wait ended is read off its task. The await throws only when it cannot be set up (out of memory), and the
        // wait is then polled for, and said: before, that was taken for a send's failure, and the stop went on at once.
        Task wait = Task.WhenAll(sending.Select(static s => s.Key)).WaitAsync(SendDrainLimit, _time);
        try { await wait.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
        catch (Exception ex)
        {
            SharedTeardown.Poll(wait);
            try { _logger.LogError(ex, "Shutdown could not set up its wait for the alert notifications still being sent; it polled for them, up to its limit, and the teardown goes on"); }
            catch (Exception) { /* the line is lost; the teardown is not */ }
        }
        if (wait.Exception?.InnerException is TimeoutException) WarnSendsNotWaitedFor(sending);   // a send's own failure it logs itself
    }

    /// <summary>Says which of <paramref name="sends"/> are still unanswered at the drain's limit, and of which rules; nothing when none is.</summary>
    private void WarnSendsNotWaitedFor(IEnumerable<KeyValuePair<Task, string>> sends)
    {
        try
        {
            var left = sends.Where(static s => !s.Key.IsCompleted).ToList();
            if (left.Count == 0) return;
            var rules = left.Select(static s => s.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            _logger.LogWarning("Alert notifications still being sent at the stop were not waited for past {Limit}s — "
                + "{Batches} batch(es), one per check, with a part on the wire or waiting its turn at its receiver, of {RuleCount} "
                + "rule(s): {Rules}. A receiver may not have got them", SendDrainLimit.TotalSeconds, left.Count, rules.Count, string.Join(", ", rules));
        }
        catch (Exception) { /* the line is lost; the teardown is not */ }
    }

    private sealed class MutableState
    {
        public AlertState      State;
        public double          LastValue;
        public DateTimeOffset? PendingSince;
        public DateTimeOffset? LastFiredAt;
        public DateTimeOffset  EvaluatedAt;
        /// <summary>The evaluation time last written to <c>alert_state</c>; see <c>PersistEvaluationIfDue</c>.</summary>
        public DateTimeOffset? PersistedEvaluatedAt;
        public bool            Notified;
        public DateTimeOffset? AckedAt;
        public string?         AckedBy;
        public DateTimeOffset? FiringSince;
        public bool            Escalated;
        /// <summary>
        /// Whether a receiver has this incident open (#204): a trigger, a re-send or an escalation of it
        /// was handed to a channel that takes it, and no close since. Not <see cref="Notified"/>, which a
        /// trigger a silence muted sets too. A pending group has one open when a silence muted the close
        /// of the incident it goes on from (<see cref="GroupStep.GoOn"/>); an Ok one never.
        /// </summary>
        public bool            Open;
        /// <summary>
        /// While <see cref="Open"/>: the rule's receivers known to have been handed nothing of the
        /// incident (<see cref="AlertDispatcher.ReceiverIdOf"/>) — an escalation-only channel's of one not
        /// escalated. Null when there are none. A receiver the rule was given since is not among them: it
        /// cannot be told from one whose address was changed, which may have the incident open. Replaced,
        /// never changed: a notice holds it.
        /// </summary>
        public IReadOnlySet<string>? Missed;
        /// <summary>
        /// While <see cref="Open"/>: the receivers known to have been handed something of the incident, which
        /// get its close whatever the rule's severity, or their channels' least one, is by then
        /// (<see cref="AlertDispatcher.PartsOf"/>). Null when none is known: a row an earlier build wrote says
        /// nothing of them, and the severity decides. One the rule has no longer is forgotten when another is
        /// told, so the channels of an incident of months, changed over and over, leave no more receivers here
        /// than the rule had at once. Replaced, never changed, as <see cref="Missed"/>.
        /// </summary>
        public IReadOnlySet<string>? Reached;

        /// <summary>Whether there is something to close: the state fires, or a receiver has its incident open.</summary>
        public bool ToClose => State == AlertState.Firing || Open;

        /// <summary>A trigger, a re-send or an escalation went to the receivers that take it. True when that changed what they hold.</summary>
        public bool Handed((IReadOnlySet<string> Handed, IReadOnlySet<string> Missed) to)
        {
            if (to.Handed.Count == 0) return false;
            if (!Open)
            {
                Open    = true;
                Missed  = to.Missed.Count > 0 ? to.Missed : null;
                Reached = to.Handed;
                return true;
            }
            bool changed = false;
            if (Missed is not null && Missed.Overlaps(to.Handed))
            {
                var left = new HashSet<string>(Missed, StringComparer.Ordinal);
                left.ExceptWith(to.Handed);
                Missed  = left.Count > 0 ? left : null;
                changed = true;
            }
            if (Reached is null || !Reached.IsSupersetOf(to.Handed))
            {
                var all = new HashSet<string>(to.Handed, StringComparer.Ordinal);
                if (Reached is not null) all.UnionWith(Reached.Where(to.Missed.Contains));   // those the rule still has
                Reached = all;
                changed = true;
            }
            return changed;
        }

        /// <summary>The incident's close went out. True when a receiver had it open.</summary>
        public bool Closed()
        {
            if (!Open) return false;
            Open    = false;
            Missed  = null;
            Reached = null;
            return true;
        }

        /// <summary>
        /// A silence muted the close of an incident that goes on as this one: what the receivers hold of it
        /// is this one's. True when they hold something.
        /// </summary>
        public bool GoesOnFrom(AlertGroupNotice closed)
        {
            if (!closed.Open) return false;
            Open    = true;
            Missed  = closed.Missed;
            Reached = closed.Reached;
            return true;
        }

        /// <summary>A rule's own state whose last write did not go through: its next check that decides it writes it (<see cref="PersistState"/>).</summary>
        public bool            Unsaved;
        /// <summary>
        /// A rule's own state that was closed — the rule disabled, deleted, or split by groups — and
        /// whose row is deleted, or waits to be: nothing writes it any more, so an acknowledgement
        /// that found it before the close does not bring the row back (<see cref="ChangeRuleState"/>).
        /// A rule's own state is written by one writer at a time, under the state itself: a check
        /// (<see cref="Transition"/>), an acknowledgement or its withdrawal, its close
        /// (<see cref="CloseRuleState"/>). A group's state is not: its rule's rows are written under
        /// <see cref="RuleGroups.SaveGate"/>.
        /// </summary>
        public bool            Dropped;
    }
}

/// <summary>
/// A rule's condition value, or the statement that the store behind it could not give one (#95).
///
/// <para>An explicit result rather than an exception: a closed store is not an error in the rule,
/// and the evaluator meets it on every tick for as long as the store stays down — a throw per rule
/// per tick is a cost and a log line nobody needs.</para>
///
/// <para><see cref="Value"/> is NaN when <see cref="IsAvailable"/> is false, so it can never pass
/// for a measured 0 in a log line or a preview. It is NOT a safe value to act on: NaN compares
/// false against every threshold, and the state machine reads "not breached" as a resolve. A caller
/// asks <see cref="IsAvailable"/>.</para>
///
/// <para><b>NaN also means "available, but no finite point"</b> (#92): a metric window whose every
/// point is NaN or infinite answers <c>Of(NaN)</c> — the store answered truly, and the answer holds
/// no value. So NaN is NEVER the availability test: a caller asks <see cref="IsAvailable"/> first
/// (a store that cannot say: skip, #95), then <c>double.IsNaN(Value)</c> (no value to compare:
/// skip, #92), and acts on <see cref="Value"/> only after both.</para>
/// </summary>
public readonly record struct AlertValue(double Value, QueryAvailability Availability)
{
    /// <summary>
    /// True when <see cref="Value"/> may be acted on: the store's whole, true answer — or a Degraded
    /// store's partial one, when <see cref="AlertEvaluatorOptions.EvaluateOnDegradedStore"/> asks for it.
    /// </summary>
    public bool IsAvailable => Availability == QueryAvailability.Available;

    internal static AlertValue Of(double value) => new(value, QueryAvailability.Available);

    internal static AlertValue Unavailable(QueryAvailability why) => new(double.NaN, why);
}
