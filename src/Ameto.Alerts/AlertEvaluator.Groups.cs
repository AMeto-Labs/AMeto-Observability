using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Ameto.Core;
using Ameto.Query;
using Ameto.Query.Filtering;

namespace Ameto.Alerts;

/// <summary>
/// Measures and groups: a log rule read as the Logs page's <c>select</c>, a rule split into one
/// incident per group, and the history check that replays a rule over past windows.
/// </summary>
public sealed partial class AlertEvaluator
{
    // ── The log rule's query ─────────────────────────────────────────────────────

    /// <summary>A log rule's query, built once per definition: the parsed select, its text, or why it cannot be built.</summary>
    private sealed record BuiltLogQuery(AggregationQuery? Query, string Text, string? Error);

    /// <summary>Bounded like <see cref="_headerShapes"/>: keyed by caller-supplied text, and the preview mints new keys.</summary>
    private readonly ConcurrentDictionary<string, BuiltLogQuery> _logQueries = new();

    /// <summary>
    /// The rule's query: for a plain count, only whether its filter compiles; for a measure or a
    /// group-by, the <c>select</c> the Logs page would run (<see cref="AlertLogQuery.TryBuild"/>).
    /// </summary>
    private BuiltLogQuery LogQueryOf(AlertRule rule)
    {
        if (_logQueries.Count >= MaxCachedShapes) _logQueries.Clear();
        return _logQueries.GetOrAdd(GroupDefinition(rule), static (_, r) => BuildLogQuery(r), rule);
    }

    private static BuiltLogQuery BuildLogQuery(AlertRule rule)
    {
        if (rule.IsPlainLogCount)
        {
            if (string.IsNullOrWhiteSpace(rule.Filter)) return new BuiltLogQuery(null, "", null);
            return AlertLogQuery.FilterCompiles(rule.Filter, out var compileError)
                ? new BuiltLogQuery(null, "", null)
                : new BuiltLogQuery(null, "", compileError);
        }

        return AlertLogQuery.TryBuild(rule.Filter, rule.Measure, rule.GroupBy, out var text, out var query, out var error, out _)
            ? new BuiltLogQuery(query, text, null)
            : new BuiltLogQuery(null, text, error);
    }

    /// <summary>Why a log rule cannot be read — its filter, measure or keys do not parse — or null when it can.</summary>
    private string? LogQueryError(AlertRule rule) => LogQueryOf(rule).Error;

    /// <summary>
    /// The rule's definition as far as its groups are concerned — what it reads, what it computes
    /// and what it groups by: a log rule's filter, measure and keys; a TraceQL rule's filter, measure
    /// and keys; a metric rule's metric (in any case: the engine finds a metric by its name in any
    /// case), aggregation (and its quantile, for a quantile — the engine reads it for no other),
    /// label filter and keys, as the engine reads them. Groups tracked under one definition mean
    /// nothing under another (see <see cref="EvaluateGroups"/>).
    /// </summary>
    private static string GroupDefinition(AlertRule rule) => GroupDefinition(rule, rule.Filter);

    /// <summary>The same, of the rule with <paramref name="filter"/>: a restart asks for the text the rule's filter had (<see cref="AlertRule.FilterBeforeEscapes"/>).</summary>
    private static string GroupDefinition(AlertRule rule, string? filter)
    {
        var m = rule.EffectiveMeasure;
        string keys = string.Join('\u0002', rule.GroupBy ?? []);
        return rule.Source switch
        {
            AlertSource.Metric => string.Join('\u0001',
                "metric", (rule.Metric ?? "").ToUpperInvariant(), AggregationOf(rule).ToString(),
                AggregationOf(rule) == Ameto.Metrics.MetricAggregation.Quantile
                    ? rule.Quantile?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? "" : "",
                string.Join('\u0002', (rule.Labels ?? []).OrderBy(l => l.Key, StringComparer.Ordinal).Select(l => l.Key + "=" + l.Value)),
                keys),
            AlertSource.Trace => string.Join('\u0001',
                rule.IsTraceQuery ? "traceql" : "trace", filter ?? "", m.Kind.ToString(), keys),
            _ => string.Join('\u0001',
                rule.IsPlainLogCount ? "count" : "select",
                filter ?? "", m.Kind.ToString(), m.Property ?? "", keys),
        };
    }

    /// <summary>
    /// The events a log rule's <c>select</c> may scan: the Logs page's cap,
    /// <see cref="AggregationExecutor.MaxScanned"/>. Internal and settable for tests only, as the
    /// executor's own budget is: a read cut short by it is partial and keeps the values of what it
    /// read — the one such read of a rule with no keys short of writing two million events.
    /// </summary>
    internal int LogScanBudget { get; set; } = AggregationExecutor.MaxScanned;

    /// <summary>
    /// A measure or a group-by: the rule's <c>select</c>, run by the Logs page's own executor —
    /// the same index hints, header road, caps and partial answers as <c>GET /api/events/aggregate</c>
    /// — under the rule's budget. Values come back worst first.
    /// </summary>
    private async Task<AlertReading> LogAggregationAsync(
        AlertRule rule, DateTimeOffset from, DateTimeOffset to, CancellationToken ct, bool preview, CompiledFilter? filter,
        Func<object, bool>? admits)
    {
        var built = LogQueryOf(rule);
        if (built.Query is not { } query) return AlertReading.Failed(built.Error ?? "The rule's query could not be built.");
        if (admits is not null)
            query = new AggregationQuery
            {
                Aggregates = query.Aggregates, Keys = query.Keys, FilterText = query.FilterText, Limit = query.Limit,
                Admits     = (_, value) => admits(value),
            };

        using var budget = StartRuleBudget(ct);
        var result = await new AggregationExecutor(_logQuery, LogScanBudget, headerScan: _storage)
            .ExecuteAsync(query, filter, from, to, budget.Token).ConfigureAwait(false);

        var values = new List<AlertGroupValue>(result.Rows.Count);
        foreach (var row in result.Rows)
            values.Add(new AlertGroupValue(
                AlertGroup.Of(row.Key),
                row.Values.Length > 0 && row.Values[0] is { } v ? v : double.NaN));
        SortWorstFirst(values, rule);
        KeepWorstOfEachId(values);

        if (result.Partial && !preview) WarnPartialRead(rule, result.PartialReason, sampled: false);
        return new AlertReading
        {
            Values        = values,
            Partial       = result.Partial,
            PartialReason = result.PartialReason,
            Scanned       = result.Scanned,
            GroupsFound   = values.Count,   // every group the read kept is in its rows (LogQueryOf), and one id is one group
        };
    }

    /// <summary>
    /// Worst first — the largest for a rule that fires above its threshold, the smallest below — and
    /// no value last. Every road names a group once: a log or a metric group by the hash of its whole
    /// key (<see cref="AlertGroup.Of"/>; a log's two under one hash, <see cref="KeepWorstOfEachId"/>),
    /// a trace group by its figures summed before they are measured.
    /// </summary>
    private static void SortWorstFirst(List<AlertGroupValue> values, AlertRule rule)
    {
        bool above = rule.FiresAbove;
        values.Sort((a, b) =>
        {
            bool na = !double.IsFinite(a.Value), nb = !double.IsFinite(b.Value);
            if (na || nb) return na == nb ? 0 : na ? 1 : -1;
            return above ? b.Value.CompareTo(a.Value) : a.Value.CompareTo(b.Value);
        });
    }

    /// <summary>
    /// Leaves one value for each id, the worst of them, in values that are worst first. The id is the
    /// hash of a key's parts with a control character between them and another for an absent one
    /// (<see cref="AlertGroup.Of"/>), and rows and receivers go by it, so it stays as it is — while the
    /// aggregation tells apart every two keys, those too that differ by such a character in a value.
    /// Two of them under one id are still two keys: each is judged by its own events, nothing of them
    /// is summed, and the quieter must not hide the one past the threshold. One the window no longer
    /// holds is not missed while the other is there.
    /// </summary>
    private static void KeepWorstOfEachId(List<AlertGroupValue> values)
    {
        if (values.Count < 2) return;
        var seen = new HashSet<string>(values.Count, StringComparer.Ordinal);
        values.RemoveAll(v => !seen.Add(v.Group.Id));
    }

    /// <summary>
    /// The value a preview shows for a rule: what a check would compare (<see cref="ValueOf"/>) —
    /// for a rule split by groups, the worst group's. NaN: no verdict.
    /// </summary>
    public static double RuleValue(AlertRule rule, AlertReading reading) => ValueOf(rule, reading);

    /// <summary>
    /// The value a preview shows for one group the window held: what a check acts on for it
    /// (<see cref="GroupValue"/>) — NaN where a partial read cannot decide, as <see cref="RuleValue"/>
    /// is for the rule: a count's floor that proves nothing, or any measure of a log read cut short.
    /// A group's p95 over the newest spans of a window that held more is that much of the window's
    /// p95, and is shown, as a check acts on it.
    /// </summary>
    public static double GroupCheckValue(AlertRule rule, AlertReading reading, double read) =>
        GroupValue(rule, reading, rule.CountsEvents, here: true, read);

    /// <summary>
    /// The one value a rule that is not split compares: the legacy roads' only value, or the worst
    /// group of a reading by groups (<see cref="AlertRule.ReadsGroups"/>). NaN when there is nothing
    /// to decide on — no finite value, or a partial read that cannot decide the rule
    /// (<see cref="UsableOnPartial"/>). One rule for partial reads on every road: a plain count's scan
    /// cut short is a floor too, and a floor of 0 no more proves "no event" for a dead-man's switch
    /// than it does for a select.
    /// </summary>
    private static double ValueOf(AlertRule rule, AlertReading reading)
    {
        bool isCount = rule.CountsEvents;
        if (!rule.ReadsGroups)
        {
            double value = reading.Values.Count > 0 ? reading.Values[0].Value : double.NaN;
            return reading.Partial && !UsableOnPartial(rule, reading, isCount, value) ? double.NaN : value;
        }

        double worst = reading.Worst(rule);
        // A count by groups whose window held no group at all held no event: the count is zero.
        if (double.IsNaN(worst) && isCount && reading.Values.Count == 0) worst = 0;
        // A statistics read that could not place every span it counted holds no value for a group
        // whose threshold lies within what those spans allow; one that could not read part of the
        // window holds none for a group the span read placed in it, none of whose spans it may have
        // counted there. Unless a group with a value is past the threshold, the one it left without a
        // value may be. This is the statistics' own: a span read in part decides by the spans it
        // read, and a group of none of them is not in its reading.
        if ((reading.OutsideAtMost > 0 || reading.Road == AlertReadRoad.Stats && reading.UnreadData)
            && reading.Values.Any(static v => double.IsNaN(v.Value))
            && !(double.IsFinite(worst) && Compare(worst, rule.EffectiveComparator, rule.EffectiveThreshold)))
            return double.NaN;
        if (!reading.Partial) return worst;

        // The smallest count a partial read holds is no floor on the window's smallest — a span read
        // that stopped at its limit, or a log read cut short: the group with the fewest events is the
        // one least likely to be among those read, so the group that would be worst under "<" may be
        // the one the read missed, and no recovery is proven by the rest — unless no group the window
        // holds can be past the threshold: a group is there by its events, so a count of it is at
        // least 1, and under "count < 1" a group the read missed is no more past it than one it read.
        // A count of the events that carry a property can be 0 in a group of events.
        if (isCount && !rule.FiresAbove && rule.GroupBy is { Length: > 0 }
            && Compare(LeastGroupCount(rule), rule.EffectiveComparator, rule.EffectiveThreshold))
            return double.NaN;
        return UsableOnPartial(rule, reading, isCount, worst) ? worst : double.NaN;
    }

    /// <summary>The least count a group the window holds can have: 1 event — 0 of a property's (<c>count(P)</c>).</summary>
    private static double LeastGroupCount(AlertRule rule) =>
        rule.EffectiveMeasure.Kind == AlertMeasureKind.CountOf ? 0 : 1;

    /// <summary>
    /// What a partial read may decide.
    /// <list type="bullet">
    /// <item>A count read in part is a FLOOR: the true count is at least it. So a floor past a
    /// "&gt;" threshold proves the breach and may fire, and a floor at or above a "&lt;" threshold
    /// proves there is none and may resolve — while the opposite verdicts would rest on events
    /// nobody read, and wait for a whole read.</item>
    /// <item>Any other measure decides, both ways, over a sample (<see cref="AlertReading.Sampled"/>):
    /// a span read that stopped at its limit read every span of the window after the point it
    /// stopped at, so its p95 is the p95 of that newest part of the window — what the note on the
    /// value says. Over a log read cut short it is no bound on the whole, and decides nothing.</item>
    /// <item>Save over a sample that cannot reach the threshold of a rule on span durations
    /// (<see cref="SampleCannotReach"/>): no span it holds can have run that long, so a value short
    /// of the threshold says nothing of the window's spans that started earlier and ran longer, and
    /// decides nothing; a value past it fires, as on a whole read. A rule that fires below such a
    /// threshold is decided by no value: every span the sample holds is below it.</item>
    /// </list>
    /// </summary>
    private static bool UsableOnPartial(AlertRule rule, AlertReading reading, bool isCount, double value) =>
        double.IsFinite(value) && (isCount
            ? rule.FiresAbove == Compare(value, rule.EffectiveComparator, rule.EffectiveThreshold)
            : reading.Sampled && (!SampleCannotReach(rule, reading)
                || rule.FiresAbove && Compare(value, rule.EffectiveComparator, rule.EffectiveThreshold)));

    /// <summary>
    /// A sample that cannot show a rule on span durations past its threshold: the read stopped at its
    /// span limit, and the threshold is at least <see cref="AlertReading.SampleLongestMs"/>. Every span
    /// read started at or after the point the read stopped at — at it only when the read cut that
    /// instant (the engine's <c>InstantCut</c>) — and had ended by the read, so none ran longer than
    /// that bound: the sample's p95, max or mean stays at or under it whatever the window's earlier
    /// spans did, and says nothing of them. A threshold equal to the bound is the one edge: a span of
    /// a cut instant may have run exactly that long, and reach a "≥" threshold — that value fires, as
    /// any value past the threshold does (<see cref="UsableOnPartial"/>) — or resolve a "&lt;" one.
    /// Exact there would turn on the comparator, not on one sign: a "&gt;" threshold equal to the bound
    /// cannot be reached at all. So at the edge the check decides less than it could — a "≥" rule waits
    /// to resolve, a "&lt;" rule is decided by no value — and never what the sample does not show. A
    /// history point's bound runs to the replay, not to its window's end: its window is in the past,
    /// and its long spans have had time to end and be read.
    /// </summary>
    public static bool SampleCannotReach(AlertRule rule, AlertReading reading) =>
        reading.SampleLongestMs is { } longest && MeasuresSpanTime(rule) && rule.EffectiveThreshold >= longest;

    /// <summary>A trace rule whose value is a span duration, in ms: a percentile, the longest, the mean.</summary>
    private static bool MeasuresSpanTime(AlertRule rule) =>
        rule.Source == AlertSource.Trace && (rule.Measure is { } m
            ? m.Kind is AlertMeasureKind.P50 or AlertMeasureKind.P95 or AlertMeasureKind.P99 or AlertMeasureKind.Max or AlertMeasureKind.Avg
            : rule.TraceMetric is TraceMetricKind.P50Ms or TraceMetricKind.P95Ms or TraceMetricKind.P99Ms or TraceMetricKind.AvgDurationMs);

    // ── Groups ───────────────────────────────────────────────────────────────────

    /// <summary>A group of a <see cref="AlertRule.IsPerGroup"/> rule, with the same state machine a rule has.</summary>
    private sealed class GroupState(AlertGroup group)
    {
        /// <summary>The group, its parts cut (<see cref="AlertGroup.Tracked"/>).</summary>
        public AlertGroup     Group { get; } = group.Tracked;
        public MutableState   State { get; init; } = new();
        /// <summary>
        /// The key the group's row is written with until a check's write of it has gone through: its
        /// values whole (<see cref="AlertGroup.Whole"/>) for a log or a metric group with a part cut,
        /// which a restart hashes back to its id; null once the row holds it — a row's key is written
        /// once, when the row is (<see cref="AlertPersistence.SaveGroupStates"/>) — and for any other
        /// group, whose row holds <see cref="AlertGroup.Parts"/>.
        /// </summary>
        public IReadOnlyList<string?>? WrittenKey { get; set; } = group.Whole;
        /// <summary>
        /// Restored from a row that no longer stands for a group of the rule as it is now, and held
        /// under the row's id: its key does not give the id it was tracked by — the rule's keys, or
        /// the way they fold, changed while the server was down — or it was tracked under another
        /// definition (<see cref="DefinitionHash"/>) — an edit no check saw before the stop. The
        /// rule's first check closes it ("rule changed") and drops its row.
        /// </summary>
        public bool           Stale { get; init; }
        /// <summary>
        /// The hash of the definition the group is tracked under (<see cref="RuleGroups.DefinitionHash"/>),
        /// written with its row, so a restart that finds the rule's definition another knows it was
        /// edited while no check saw it. A stale group keeps the one its row had; a row an earlier
        /// build wrote has none, and its group is taken as tracked under the rule as it is stored at
        /// the restart — the hash the rule's first check writes into its row (<see cref="Unwritten"/>).
        /// </summary>
        public string?        DefinitionHash { get; init; }
        /// <summary>
        /// The last check whose window surely held the group — not one of statistics that may hold
        /// none of its spans in the window (<see cref="AlertGroupValue.MayBeMissing"/>). None for a
        /// group no check has seen so.
        /// </summary>
        public DateTimeOffset? LastSeen;
        /// <summary>The <see cref="LastSeen"/> last written — see <see cref="SeenDue"/>.</summary>
        public DateTimeOffset? PersistedSeen;
        /// <summary>
        /// The first check of THIS process that looked for the group. A group restored after a
        /// restart was not looked for while the server was down: its absence is counted from here,
        /// not from its last sighting before the restart (see <see cref="UnseenSince"/>). Moved on
        /// past the time no check could see the group in: a check that could not show it gone
        /// (<see cref="HoldAbsence"/>), and the cycles that passed the rule by (<see cref="EvaluateGroups"/>).
        /// </summary>
        public DateTimeOffset? WatchedSince;
        /// <summary>Whether the last check had a value for it — false for a measure whose group held no event.</summary>
        public bool            Valued;
        /// <summary>
        /// Its row may not hold its state, and the rule's next check writes it whole. Admitted and not
        /// written yet: a group's row is written when it is admitted, not only when its state changes —
        /// a group that is always Ok had no row, and after a restart a split dead-man's switch no
        /// longer knew a service it should miss. Or a write of it did not go through — a check's, whose
        /// change of state would otherwise reach the disk only with the group's next change, or an
        /// acknowledgement's. Or a restart found its row without a definition's hash, written by an
        /// earlier build (<see cref="DefinitionHash"/>).
        /// </summary>
        public bool            Unwritten;
    }

    /// <summary>The note a group's resolve carries when it ended because the rule did, not its value.</summary>
    private const string RuleChanged = "rule changed";

    /// <summary>The note of the resolve a rule disabled sends for its firing state, or for each firing group of it (#180).</summary>
    private const string RuleDisabled = "rule disabled";

    /// <summary>The note of the resolve a rule deleted sends for its firing state, or for each firing group of it (#180).</summary>
    private const string RuleDeleted = "rule deleted";

    /// <summary>
    /// The note of the resolve of a firing group an operator forgot (#202), with no login known; with
    /// one, <see cref="GroupForgottenBy"/> and the login.
    /// </summary>
    private const string GroupForgotten = "group forgotten";

    private const string GroupForgottenBy = GroupForgotten + " by ";

    /// <summary>The note of a forgotten group's resolve: "group forgotten by aigerim", or "group forgotten" with no login.</summary>
    private static string ForgetNote(string? by) => string.IsNullOrEmpty(by) ? GroupForgotten : GroupForgottenBy + by;

    /// <summary>
    /// Whether a note is that of a close an operator's act made — a group forgotten, the rule
    /// changed, disabled or deleted — not one a check decided ("no data since …"): the resolves that
    /// keep their note in the history (<see cref="HistoryNote"/>).
    /// </summary>
    private static bool IsActNote(string? note) =>
        note is RuleChanged or RuleDisabled or RuleDeleted or GroupForgotten
        || note is not null && note.StartsWith(GroupForgottenBy, StringComparison.Ordinal);

    /// <summary>The note a resolve keeps in the history: an operator's act's (<see cref="IsActNote"/>); none for a close a check decided.</summary>
    private static string? HistoryNote(string? note) => IsActNote(note) ? note : null;

    /// <summary>
    /// Since when a group has been missing, as far as the checks know: its last sighting, or — when
    /// that came before this process began looking — the first check that looked. A restart adds no
    /// time to a group's absence, as it adds none to a Pending rule's <c>For</c> (#94): the windows
    /// nobody read are not windows the group was missing from. Nor do the cycles that passed the
    /// rule by, nor a check that could not show it gone: they move the watch's start on
    /// (<see cref="GroupState.WatchedSince"/>).
    /// </summary>
    private static DateTimeOffset UnseenSince(GroupState gs)
    {
        var watched = gs.WatchedSince ?? DateTimeOffset.MinValue;
        return gs.LastSeen is { } seen && seen > watched ? seen : watched;
    }

    /// <summary>
    /// A check that cannot show a group gone — a sample no span of which can be as long as the
    /// threshold, a log read cut short, statistics that hold the group but may hold none of its spans
    /// in the window (<see cref="AlertGroupValue.MayBeMissing"/>) — adds no time to its absence: the
    /// start of the absence moves on by this check's stretch of time — the time since the check
    /// before it, or since the absence
    /// began when that is later (a watch that began at this check holds nothing) — as
    /// <see cref="HeldPastUnobservedTicks"/> moves a Pending rule's start past a tick that did not
    /// see it. The time the checks that could see it have counted stays counted; set to now instead,
    /// a read cut short every other check would keep a firing group that is gone from ever closing.
    /// </summary>
    private static void HoldAbsence(GroupState gs, DateTimeOffset now, DateTimeOffset previousTick)
    {
        var since = UnseenSince(gs);
        var from  = previousTick > since ? previousTick : since;   // this check's own stretch
        if (now > from) gs.WatchedSince = since + (now - from);
    }

    /// <summary>
    /// The most one check adds to a group's absence: the time its window covers — or the check
    /// interval, when the window is shorter, so that checks that follow each other count in full. A
    /// check that does not find a group shows that it had no event over the check's window, not over
    /// all the time since the check before: after a pause of the process — a virtual machine paused,
    /// a host asleep, a cycle as long as <see cref="GroupGoneAfter"/> — the stretch no window
    /// covered is not counted, as the time the server was down is not (<see cref="UnseenSince"/>)
    /// and the cycles that passed the rule by are not. A history check's points are a window or more
    /// apart, and it passes its step: each point adds what it always did.
    /// </summary>
    private static TimeSpan AbsenceCap(AlertRule rule, TimeSpan interval) =>
        rule.Window > interval ? rule.Window : interval;

    /// <summary>
    /// A check that may show a group gone adds no more than <paramref name="cap"/> to its absence
    /// (<see cref="AbsenceCap"/>): what its own stretch of time — since the check before it, or since
    /// the absence began when that is later — holds past the cap moves the absence's start on, as
    /// <see cref="HoldAbsence"/> moves it by all of it.
    /// </summary>
    private static void CapAbsence(GroupState gs, DateTimeOffset now, DateTimeOffset previousTick, TimeSpan cap)
    {
        var since = UnseenSince(gs);
        var from  = previousTick > since ? previousTick : since;   // this check's own stretch
        var over  = now - from - cap;
        if (over > TimeSpan.Zero) gs.WatchedSince = since + over;
    }

    /// <summary>How often a firing group's last sighting is written while it is seen.</summary>
    private static readonly TimeSpan SeenPersistInterval = TimeSpan.FromMinutes(1);

    private static bool SeenDue(GroupState gs, DateTimeOffset now) =>
        gs.PersistedSeen is not { } last || now - last >= SeenPersistInterval || now < last;

    /// <summary>
    /// The groups one rule tracks. Mutated by the check under <see cref="Gate"/>, which the API's
    /// readers take too; the rule's rows are written under <see cref="SaveGate"/>.
    /// </summary>
    private sealed class RuleGroups
    {
        /// <summary>
        /// One writer of the rule's rows at a time, held from the rows it takes to the end of their
        /// write: a check (<see cref="TransitionGroups"/>), an acknowledgement or its withdrawal
        /// (<see cref="ChangeGroups"/>), an operator's forget of one group (<see cref="ForgetGroup"/>),
        /// the drop of them all (<see cref="DropGroupsOf"/>, <see cref="CloseGroupsOf"/>). So the
        /// writes reach the disk in the order their rows were
        /// taken: an acknowledgement taken while a check writes is not overwritten by the check's
        /// older row, and one taken before a check that forgets its group does not bring the group's
        /// row back after the check deleted it. Taken before <see cref="Gate"/>, never after it.
        /// The delete of a dropped rule's rows done again at the end of a cycle
        /// (<see cref="RetryDrops"/>) does not take it: the rule's groups are gone from
        /// <see cref="_groups"/> then, so no writer of them is left — its groups tracked anew are a
        /// new <see cref="RuleGroups"/>, whose first write deletes the rows itself (<see cref="DropPending"/>).
        /// </summary>
        public readonly Lock SaveGate = new();
        public readonly Lock Gate = new();
        public readonly Dictionary<string, GroupState> Groups = new(StringComparer.Ordinal);
        /// <summary>
        /// The <see cref="GroupDefinition"/> the groups are tracked under: the rule's as the store
        /// holds it at a restart, or as its first check reads it (<see cref="SetDefinition"/>).
        /// </summary>
        public string?        Definition { get; private set; }
        /// <summary>The hash of <see cref="Definition"/>, written with each group's row (<see cref="GroupState.DefinitionHash"/>).</summary>
        public string?        DefinitionHash { get; private set; }
        public int            OverLimit;
        public int            NotTracked;
        public DateTimeOffset EvaluatedAt;
        /// <summary>
        /// Rows a check deleted in a write that did not go through — groups it forgot, rows it
        /// replaced — and the rows of the groups an operator forgot, marked (<see cref="ForgetGroup"/>):
        /// the next check deletes them with its own write. No more than
        /// <see cref="UndeletedLimit"/> of them: past it the rows are swept instead (<see cref="Sweep"/>),
        /// and only the ones of groups the rule still tracks are kept here. Under <see cref="SaveGate"/>.
        /// </summary>
        public readonly HashSet<string> Undeleted = new(StringComparer.Ordinal);
        /// <summary>
        /// More rows were left to delete than <see cref="UndeletedLimit"/> — a store that refused the
        /// writes for long while groups came and went: the next write that goes through deletes every
        /// row of the rule but the ones of the groups it tracks and the ones a restart could not read
        /// (<see cref="Unreadable"/>). Under <see cref="SaveGate"/>.
        /// </summary>
        public bool Sweep;
        /// <summary>
        /// The groups whose row a restart could not read (<see cref="AlertPersistence.LoadGroupStates"/>):
        /// a check that takes one in again replaces its row whole, key and all — the row a write
        /// updates keeps its key. Under <see cref="Gate"/>.
        /// </summary>
        public readonly HashSet<string> Unreadable = new(StringComparer.Ordinal);
        /// <summary>
        /// The rule's rows were dropped while its groups were tracked anew before that write went
        /// through (<see cref="_undroppedRules"/>): its first write that goes through deletes every
        /// row of the rule first. Under <see cref="SaveGate"/>.
        /// </summary>
        public bool           DropPending;
        /// <summary>
        /// The groups were dropped (<see cref="DropGroupsOf"/>, <see cref="CloseGroupsOf"/>): nothing
        /// of them is written any more. Under <see cref="SaveGate"/>.
        /// </summary>
        public bool           Dropped;
        /// <summary>
        /// The closes of the firing groups an operator forgot (#202, <see cref="ForgetGroup"/>) that no
        /// check has sent yet, by group id: the group's last state as it was forgotten, or as its marked
        /// row gave it back after a restart (<see cref="LoadFromDb"/>). The rule's next check that
        /// reads its window sends them (<see cref="EvaluateGroups"/>) — each leaves the queue once it
        /// is in that check's outbox, so a check that fails before then leaves it to the next one
        /// (<see cref="TransitionGroups"/>) — or the close of all its groups does
        /// (<see cref="CloseGroupsOf"/>). Under <see cref="Gate"/>, written under <see cref="SaveGate"/> too.
        /// </summary>
        public readonly Dictionary<string, AlertGroupNotice> ForgottenCloses = new(StringComparer.Ordinal);

        public void SetDefinition(string definition)
        {
            Definition     = definition;
            DefinitionHash = AlertGroup.IdOf(definition);
        }

        /// <summary>Acknowledges firing groups — one, or all — and gives them back. Under <see cref="Gate"/>.</summary>
        public List<GroupState> Acknowledge(string? groupId, DateTimeOffset at, string? by)
        {
            var changed = new List<GroupState>();
            foreach (var g in Groups.Values)
            {
                if (groupId is not null && g.Group.Id != groupId) continue;
                if (g.State.State != AlertState.Firing) continue;
                g.State.AckedAt = at;
                g.State.AckedBy = by;
                changed.Add(g);
            }
            return changed;
        }

        /// <summary>Withdraws acknowledgements — of one group, or all — and gives the groups back. Under <see cref="Gate"/>.</summary>
        public List<GroupState> Unacknowledge(string? groupId)
        {
            var changed = new List<GroupState>();
            foreach (var g in Groups.Values)
            {
                if (groupId is not null && g.Group.Id != groupId) continue;
                if (g.State.AckedAt is null) continue;
                g.State.AckedAt = null;
                g.State.AckedBy = null;
                changed.Add(g);
            }
            return changed;
        }

        public string? Label(string groupId)
        {
            lock (Gate) return Groups.TryGetValue(groupId, out var g) ? g.Group.Label : null;
        }
    }

    /// <summary>What one check did to a rule's groups: the notices it owes, the rows to write, the groups to forget.</summary>
    private sealed class GroupStep
    {
        /// <summary>What was muted when the check began (<see cref="MutingOf"/>); null for a history check, which sends nothing.</summary>
        public Muting? Muting;
        public readonly List<AlertGroupNotice>   Fired      = [];
        public readonly List<AlertGroupNotice>   Resolved   = [];
        public readonly List<AlertGroupNotice>   Renotified = [];
        public readonly List<AlertGroupNotice>   Escalated  = [];
        /// <summary>
        /// The closes of forgotten groups the check took from the queue (<see cref="RuleGroups.ForgottenCloses"/>),
        /// in <see cref="Resolved"/> too: they leave the queue once they are in the check's outbox
        /// (<see cref="TransitionGroups"/>).
        /// </summary>
        public readonly List<AlertGroupNotice>   Queued     = [];
        /// <summary>The rows of the groups the check keeps and wrote — none of one it forgot.</summary>
        public readonly List<AlertGroupStateRow> Rows       = [];
        /// <summary>The groups <see cref="Rows"/> are of, in the same order: settled by the write (<see cref="WriteStep"/>).</summary>
        public readonly List<GroupState>         Written    = [];
        public readonly List<string>             Forgotten  = [];
        /// <summary>
        /// Groups the check closed — "rule changed", or an operator's "group forgotten" — and took
        /// again under the same id, pending or firing — a rule changed with its keys kept, a group
        /// forgotten that is back: the incident a receiver holds under that id goes on, so the close
        /// keeps to a silence, as what the check decided for the group does (<see cref="PassesSilence"/>),
        /// and the group has the incident open in its turn (<see cref="MutableState.GoesOnFrom"/>).
        /// Null when there are none.
        /// </summary>
        public HashSet<string>? GoOn;
        /// <summary>Groups taken in again whose row a restart could not read (<see cref="RuleGroups.Unreadable"/>): the row is replaced whole.</summary>
        public readonly List<string>             Replaced   = [];
        /// <summary>Groups firing after the check.</summary>
        public int Firing;
        /// <summary>Groups the check had a value for — 0 on a partial read that decided none (<c>skipped: partial</c>).</summary>
        public int Decided;
        /// <summary>Tracked groups a partial read left with no value, and kept: said in <c>skipped: partial</c> beside the ones decided.</summary>
        public int Undecided;
        public int OverLimit;
        /// <summary>Groups the window held that the rule does not track — past the threshold or not.</summary>
        public int NotTracked;
    }

    /// <summary>A group of a measure (avg, max…) with no event for this long is gone: a firing one resolves, "no data".</summary>
    private static TimeSpan GroupGoneAfter(AlertRule rule) =>
        TimeSpan.FromTicks(Math.Max(2 * rule.Window.Ticks, TimeSpan.FromMinutes(10).Ticks));

    /// <summary>A quiet group of a count that has not been seen for this long is forgotten: services come and go.</summary>
    private static readonly TimeSpan ForgetQuietGroupAfter = TimeSpan.FromHours(24);

    /// <summary>
    /// A rule split by groups, at one check: the reading's groups admitted, every tracked group
    /// stepped through the rule's own state machine, the notifications batched. Returns the groups
    /// the check had a value for, and the tracked groups a partial read left with none.
    /// </summary>
    /// <param name="outbox">What this check sends, in this order (<see cref="Send"/>): the resolves
    /// first, so a group resolved and fired again by one check — a rule changed, its keys kept, no
    /// <c>For</c> — reaches each receiver closed before it is opened again.</param>
    private (int Decided, int Undecided) TransitionGroups(AlertRule rule, AlertReading reading, DateTimeOffset now, List<AlertFiredEvent> outbox)
    {
        var rg = _groups.GetOrAdd(rule.Id,
            static (id, undropped) => new RuleGroups { DropPending = undropped.ContainsKey(id) }, _undroppedRules);
        GroupStep step;
        // One writer of the rule's rows from the rows taken to the end of their write (SaveGate): an
        // acknowledgement is written before this check takes its rows, or after its write.
        _onCheckAtGateForTest?.Invoke(rule.Id);
        lock (rg.SaveGate)
        {
            var muting = MutingOf(rule, now);
            lock (rg.Gate) step = EvaluateGroups(rule, rg, reading, now, PreviousTick(now), _evalInterval, muting, _onCheckClosesTakenForTest);
            _onCheckRowsTakenForTest?.Invoke(rule.Id);
            WriteStep(rule.Id, rg, step);
        }
        _onCheckRowsWrittenForTest?.Invoke(rule.Id);

        // Outside the locks: the history and the channels.
        foreach (var n in step.Resolved) if (n.WasFiring) Record(rule, AlertState.Ok, n.Value, now, n.Id, n.Label, HistoryNote(n.Note));
        foreach (var n in step.Fired)    Record(rule, AlertState.Firing, n.Value, now, n.Id, n.Label);

        var muted = step.Muting!;
        DispatchGroups(outbox, rule, AlertState.Ok,     Audible(muted, AlertState.Ok, step.Resolved, step.GoOn), now, step.Firing, step.OverLimit, readNote: reading.ReadNote);
        // The forgotten groups' closes are in the outbox, sent with it however this check ends: they
        // leave the queue now, and not before — a check that failed earlier left them to the next.
        if (step.Queued.Count > 0) Dequeue(rg, step.Queued);
        DispatchGroups(outbox, rule, AlertState.Firing, Audible(muted, AlertState.Firing, step.Fired),      now, step.Firing, step.OverLimit, readNote: reading.ReadNote);
        DispatchGroups(outbox, rule, AlertState.Firing, Audible(muted, AlertState.Firing, step.Renotified), now, step.Firing, step.OverLimit, readNote: reading.ReadNote);
        DispatchGroups(outbox, rule, AlertState.Firing, Audible(muted, AlertState.Firing, step.Escalated),  now, step.Firing, step.OverLimit, escalation: true, readNote: reading.ReadNote);
        return (step.Decided, step.Undecided);
    }

    /// <summary>
    /// Writes what one check did to a rule's rows, as one transaction
    /// (<see cref="AlertPersistence.ApplyGroupStates"/>): the rows of the groups it forgot go — with
    /// the ones a write that did not go through left (<see cref="RuleGroups.Undeleted"/>), and the
    /// unreadable ones it replaces — and then every row it took is written. A write that does not go
    /// through leaves every one of its groups to be written again, whole, and its deletes to be done,
    /// by the next check: a change of state that did not reach the disk is not left to the group's
    /// next change, and a restart after the next check neither fires a group again nor resolves it
    /// twice. Under <see cref="RuleGroups.SaveGate"/>.
    /// </summary>
    private void WriteStep(string ruleId, RuleGroups rg, GroupStep step)
    {
        var deletes = new HashSet<string>(rg.Undeleted, StringComparer.Ordinal);
        deletes.UnionWith(step.Forgotten);
        deletes.UnionWith(step.Replaced);
        bool dropAll = rg.DropPending;
        HashSet<string>? keep = null;
        if (rg.Sweep && !dropAll)
            lock (rg.Gate)
            {
                keep = new HashSet<string>(rg.Groups.Keys, StringComparer.Ordinal);
                keep.UnionWith(rg.Unreadable);
            }
        Exception? error = null;
        bool saved = (deletes.Count == 0 && step.Rows.Count == 0 && !dropAll && keep is null)
                  || _persist.ApplyGroupStates(ruleId, deletes, step.Rows, dropAll, keep, out error);
        lock (rg.Gate)
            foreach (var gs in step.Written)
            {
                // A row holds the key it was first written with: a group's whole key is let go once
                // its row holds it.
                if (saved) gs.WrittenKey = null;
                else       gs.Unwritten  = true;
            }
        if (!saved)
        {
            rg.Undeleted.UnionWith(deletes);
            if (rg.Sweep || rg.Undeleted.Count > UndeletedLimit)
            {
                rg.Sweep = true;
                lock (rg.Gate) rg.Undeleted.IntersectWith(rg.Groups.Keys);   // the rest go with the sweep
            }
            WarnUnwritten(ruleId,
                "a check's write of its groups' rows did not go through; its next check writes them again, whole, and deletes "
              + "the rows this one was to delete", error);
            return;
        }
        rg.Undeleted.Clear();
        rg.Sweep = false;
        if (dropAll)
        {
            rg.DropPending = false;
            _undroppedRules.TryRemove(ruleId, out _);
        }
    }

    /// <summary>
    /// The groups' part of a check, with no write, record or send of its own — the live check
    /// applies what it returns, the history check counts it. Called under <see cref="RuleGroups.Gate"/>.
    ///
    /// <list type="bullet">
    /// <item><b>Admission.</b> The reading's groups come worst first; a new one takes a free slot
    /// up to <see cref="AlertRule.MaxGroups"/>, and once there is none, a new group past the
    /// threshold takes the slot of the quietest group that is Ok and not past it. What still finds
    /// no slot is counted in <see cref="GroupStep.OverLimit"/>. Firing and pending groups are
    /// never pushed out.</item>
    /// <item><b>A group the window did not hold.</b> A count is 0 — the truth, and what makes
    /// "fewer than 1 event per service" fire for a service that went quiet. Any other measure has
    /// no value: the group keeps its state and earns no <c>For</c> credit, as a rule over a store
    /// that cannot answer; after <see cref="GroupGoneAfter"/> it is gone — a firing one resolves,
    /// "no data since …" — and forgotten.</item>
    /// <item><b>A group a partial read did not hold</b> has no value: a count is no longer known to
    /// be 0. Over a sample — a span read that stopped at its limit, or met trace data it could not
    /// read — it is gone after <see cref="GroupGoneAfter"/> as above, for a measure and for a count
    /// under "&gt;"; a count under "&lt;" waits for a whole read (<see cref="MayBeGone"/>). Every
    /// tracked group a partial read leaves with no value and keeps is counted
    /// (<see cref="GroupStep.Undecided"/>), and the rule's state says how many (<c>skipped: partial</c>).
    /// A read that cannot show a group gone — a sample no span of which can be as long as the
    /// threshold, a log read cut short — adds no time to its absence (<see cref="HoldAbsence"/>), nor
    /// do the cycles that passed the rule by since its last check, nor the time the server was down
    /// (<see cref="UnseenSince"/>): the checks that could have seen it are the ones its absence is
    /// counted over. And one check adds no more than its window covers (<see cref="AbsenceCap"/>): a
    /// pause of the process between two checks is not counted either.</item>
    /// <item><b>A new definition.</b> When the rule's filter, measure or keys change, the groups it
    /// tracked meant something else: a firing one is resolved — "rule changed" — so the incident a
    /// receiver holds open under its id (PagerDuty's dedup key) is closed, and all are forgotten.</item>
    /// <item><b>A group restored from a row that no longer stands for a group of the rule</b>
    /// (<see cref="GroupState.Stale"/>) — its key does not give its id, or it was tracked under a
    /// definition edited while no check saw it — is closed the same way by the rule's first check: a
    /// firing one is resolved — "rule changed" — and its row is dropped, whatever its state.</item>
    /// </list>
    ///
    /// <para>The rows it gives are those of the groups it keeps: a group forgotten after a change of
    /// it — quiet for a day after its resolve — has its row deleted, not written back.</para>
    /// </summary>
    /// <param name="interval">How far apart the checks are meant to be: the live check's interval, a
    /// history check's step (<see cref="AbsenceCap"/>).</param>
    /// <param name="muting">What is muted at this check, which decides what the receivers hold after it
    /// (<see cref="NoteHeard"/>); null for a history check, which sends nothing.</param>
    /// <param name="onClosesTaken">Test seam: the check has taken its forgotten groups' closes and
    /// decided nothing else yet (<see cref="_onCheckClosesTakenForTest"/>); null for a history check.</param>
    private static GroupStep EvaluateGroups(
        AlertRule rule, RuleGroups rg, AlertReading reading, DateTimeOffset now, DateTimeOffset previousTick, TimeSpan interval,
        Muting? muting = null, Action<string>? onClosesTaken = null)
    {
        var step = new GroupStep { Muting = muting };

        // The groups an operator forgot since the rule's last check (#202): their closes go with this
        // one, the first to read the window since, and their rows — marked, with the group's last
        // state — with its write (RuleGroups.Undeleted). A close is decided here, not when the group
        // was forgotten, so that it is decided by a check that knows whether the group is back: one
        // this check takes again under the same id, pending or firing, goes on at the receivers (GoOn).
        // It stays in the queue until it is in this check's outbox (TransitionGroups): a check that
        // fails before then leaves it to the next one.
        step.Queued.AddRange(rg.ForgottenCloses.Values);
        step.Resolved.AddRange(step.Queued);
        onClosesTaken?.Invoke(rule.Id);

        string definition = GroupDefinition(rule);
        if (rg.Definition is null) rg.SetDefinition(definition);
        else if (rg.Definition != definition)
        {
            foreach (var gs in rg.Groups.Values)
                if (gs.State.ToClose) step.Resolved.Add(Close(gs, RuleChanged));
            step.Forgotten.AddRange(rg.Groups.Keys);
            rg.Groups.Clear();
            rg.SetDefinition(definition);
        }
        foreach (var gs in rg.Groups.Values.Where(static g => g.Stale).ToList())
        {
            if (gs.State.ToClose) step.Resolved.Add(Close(gs, RuleChanged));
            rg.Groups.Remove(gs.Group.Id);
            step.Forgotten.Add(gs.Group.Id);
        }
        // The cycles that passed the rule by since its last check — its store not answering, no
        // search slot, a span read out of its budget, a filter that no longer parses, a check that
        // failed — saw nothing of its groups, and add no time to their absence, as the time the
        // server was down adds none (UnseenSince): the stretch from the rule's last check to the
        // cycle before this one moves every group's absence on, as HeldPastUnobservedTicks moves a
        // Pending rule's start. Consecutive checks move nothing: the last check WAS the cycle before.
        if (rg.EvaluatedAt != default && previousTick > rg.EvaluatedAt)
        {
            var passedBy = previousTick - rg.EvaluatedAt;
            foreach (var gs in rg.Groups.Values)
                if (gs.WatchedSince is not null) gs.WatchedSince = UnseenSince(gs) + passedBy;
        }
        rg.EvaluatedAt = now;

        bool isCount = rule.CountsEvents;
        var present  = new Dictionary<string, double>(reading.Values.Count, StringComparer.Ordinal);
        var unsure   = new HashSet<string>(StringComparer.Ordinal);   // in the reading, perhaps not in the window
        foreach (var v in reading.Values)
        {
            present[v.Group.Id] = v.Value;
            if (v.MayBeMissing) unsure.Add(v.Group.Id);
        }

        foreach (var v in reading.Values)
        {
            if (rg.Groups.ContainsKey(v.Group.Id)) continue;
            if (rg.Groups.Count < rule.MaxGroups)
            {
                Admit(v.Group, seen: !v.MayBeMissing);
                continue;
            }
            // Past the threshold by the value the step would act on — a partial read's floor
            // that cannot decide the newcomer does not push anyone out either.
            double newcomer = GroupValue(rule, reading, isCount, true, v.Value);
            if (!double.IsFinite(newcomer) || !Compare(newcomer, rule.EffectiveComparator, rule.EffectiveThreshold))
            {
                step.NotTracked++;   // seen, quiet, and no slot for it
                continue;
            }
            var victim = QuietestOk(rule, rg, reading, present, isCount);
            if (victim is null) { step.OverLimit++; step.NotTracked++; continue; }
            rg.Groups.Remove(victim.Group.Id);
            step.Forgotten.Add(victim.Group.Id);
            Admit(v.Group, seen: !v.MayBeMissing);
        }
        rg.OverLimit   = step.OverLimit;
        rg.NotTracked  = step.NotTracked;

        var goneAfter = GroupGoneAfter(rule);
        var absenceCap = AbsenceCap(rule, interval);
        bool canGo    = CanGoUnseen(rule, isCount);
        bool tells    = MayBeGone(rule, reading, isCount);
        var toWrite   = new List<GroupState>();
        foreach (var gs in rg.Groups.Values.ToList())
        {
            var st = gs.State;
            gs.WatchedSince ??= now;
            bool here = present.TryGetValue(gs.Group.Id, out var read);
            // A group the reading holds that the window may hold none of — statistics that counted its
            // spans, every one of which may have started outside it — is neither seen nor missed: its
            // last sighting stays, and the check adds no time to its absence, as one that cannot show
            // it gone adds none.
            bool seen = here && !unsure.Contains(gs.Group.Id);
            if (seen) gs.LastSeen = now;
            else if (here) HoldAbsence(gs, now, previousTick);
            double value = GroupValue(rule, reading, isCount, here, read);
            gs.Valued = !double.IsNaN(value);
            // A firing group that can be gone for its absence resolves "… since …" once it is, and the
            // time is its last sighting: written once a minute while it is seen — with a value or with
            // none, as a count's floor that proves nothing — so a restart restores it.
            bool seenDue = seen && canGo && st.State == AlertState.Firing && SeenDue(gs, now);

            if (!gs.Valued)
            {
                // What this check adds to the absence is what its window covers, at most: a pause
                // of the process between two checks is not a time the group was seen missing.
                if (!here && tells) CapAbsence(gs, now, previousTick, absenceCap);
                bool gone = !here && tells && now - UnseenSince(gs) >= goneAfter;
                if (gone)
                {
                    // On a sample the group was not among the spans read, which is not "no span at all";
                    // and they are the newest only when the read stopped at its limit (SpansRead): one
                    // that met data it could not read read the rest of the window, old and new.
                    string unseen = !reading.Sampled ? "no data"
                        : reading.SpansRead is not null ? "not among the newest spans read" : "not among the spans read";
                    if (st.ToClose)
                        step.Resolved.Add(Close(gs, gs.LastSeen is { } at ? $"{unseen} since {at:HH:mm} UTC" : unseen));
                    rg.Groups.Remove(gs.Group.Id);
                    step.Forgotten.Add(gs.Group.Id);
                    continue;
                }
                // A read that cannot show the group gone — a sample that holds no span as long as the
                // threshold, a log read cut short — adds no time to its absence, as a restart adds none
                // (UnseenSince).
                if (!here && canGo && !tells) HoldAbsence(gs, now, previousTick);
                // Undecided too: a group a statistics read holds with no value — its threshold within
                // what the spans it may have counted from outside the window allow, or every one of
                // them may have, and the window hold none. One it does not hold is not in the window —
                // they count more than the window, never less.
                if (reading.Partial || here && reading.OutsideAtMost > 0) step.Undecided++;
                // A group just admitted is written with no value too: a restart must know it.
                if (seenDue || gs.Unwritten) Write(gs);
                continue;
            }
            step.Decided++;

            var o = Step(rule, st, value, now, previousTick);
            if (o.Resolved || o.ClosesOpen) step.Resolved.Add(Notice(gs, value) with { WasFiring = o.Resolved });
            if (o.Fired)    step.Fired.Add(Notice(gs, value));
            if (o.Renotify) step.Renotified.Add(Notice(gs, value));
            if (o.Escalate) step.Escalated.Add(Notice(gs, value));

            // Written too: a group just admitted (a restart must know it), and an escalation (a restart
            // must not escalate it again).
            if (o.StateChanged || gs.Unwritten || o.Escalate
                || (st.State == AlertState.Pending && EvaluationDue(st, now)) || seenDue)
                Write(gs);

            if (!here && isCount && st.State == AlertState.Ok && now - UnseenSince(gs) >= ForgetQuietGroupAfter)
            {
                rg.Groups.Remove(gs.Group.Id);
                step.Forgotten.Add(gs.Group.Id);
            }
        }

        foreach (var gs in rg.Groups.Values)
            if (gs.State.State == AlertState.Firing) step.Firing++;

        // A group closed by this check that it took again under the same id, pending or firing: its
        // incident goes on at the receivers (GoOn) — a rule changed with its keys kept, a group an
        // operator forgot that is back. A close of a group the check resolved or forgot leaves it
        // quiet, or gone.
        foreach (var n in step.Resolved)
            if (rg.Groups.TryGetValue(n.Id, out var again) && again.State.State is AlertState.Pending or AlertState.Firing)
                (step.GoOn ??= new HashSet<string>(StringComparer.Ordinal)).Add(n.Id);

        if (muting is not null)
            foreach (var gs in NoteHeard(rule, rg, step, muting))
                if (!toWrite.Contains(gs)) Write(gs);

        // The rows are those of the groups the check keeps: a group forgotten after it was changed —
        // quiet for a day after its resolve — has its row deleted, and not written back after the
        // delete with its key cut.
        foreach (var gs in toWrite)
        {
            if (!rg.Groups.TryGetValue(gs.Group.Id, out var kept) || !ReferenceEquals(kept, gs)) continue;
            step.Rows.Add(Row(gs));
            step.Written.Add(gs);
            gs.State.PersistedEvaluatedAt = gs.State.EvaluatedAt == default ? null : gs.State.EvaluatedAt;
            gs.PersistedSeen = gs.LastSeen;
            gs.Unwritten = false;
        }
        return step;

        void Write(GroupState gs) => toWrite.Add(gs);

        // A group the rule now tracks, under its definition, to be written: a restart must know it.
        // One whose row a restart could not read gets a row of its own, key and all. Seen, unless the
        // window may hold none of it.
        void Admit(AlertGroup group, bool seen)
        {
            rg.Groups[group.Id] = new GroupState(group) { LastSeen = seen ? now : null, Unwritten = true, DefinitionHash = rg.DefinitionHash };
            if (rg.Unreadable.Remove(group.Id)) step.Replaced.Add(group.Id);
        }
    }

    /// <summary>
    /// What the receivers hold of each group after a check's notices, in the order they are sent — a
    /// close, then a trigger, a re-send, an escalation (<see cref="TransitionGroups"/>) — decided with
    /// the rows, before they are sent, from the same reading of what is muted. Gives the groups it
    /// changed, whose rows say so. Under <see cref="RuleGroups.Gate"/>.
    /// </summary>
    private static HashSet<GroupState> NoteHeard(AlertRule rule, RuleGroups rg, GroupStep step, Muting muting)
    {
        var changed = new HashSet<GroupState>();
        foreach (var n in Audible(muting, AlertState.Ok, step.Resolved, step.GoOn))
            if (rg.Groups.TryGetValue(n.Id, out var gs) && gs.State.Closed()) changed.Add(gs);
        // A close a silence muted, of a group the check took again: the incident is the new group's.
        if (step.GoOn is not null)
            foreach (var n in step.Resolved)
                if (step.GoOn.Contains(n.Id) && muting.Mutes(n.Id) && rg.Groups[n.Id] is var again && again.State.GoesOnFrom(n)) changed.Add(again);
        Note(step.Fired, escalation: false);
        Note(step.Renotified, escalation: false);
        Note(step.Escalated, escalation: true);
        return changed;

        void Note(List<AlertGroupNotice> sent, bool escalation)
        {
            if (sent.Count == 0) return;
            var to = AlertDispatcher.ReceiversOf(rule, escalation);
            foreach (var n in Audible(muting, AlertState.Firing, sent))
                if (rg.Groups.TryGetValue(n.Id, out var gs) && gs.State.Handed(to)) changed.Add(gs);
        }
    }

    /// <summary>
    /// Whether a group of this rule can be gone for its absence on some read (<see cref="MayBeGone"/>):
    /// a measure's, or a count's under "&gt;" of a trace rule, which is gone from samples. A count's
    /// under "&lt;" never is, and a log count's is at 0 on a whole read and undecided on any other.
    /// </summary>
    private static bool CanGoUnseen(AlertRule rule, bool isCount) =>
        !isCount || rule.FiresAbove && rule.Source == AlertSource.Trace;

    /// <summary>
    /// The value a check acts on for one group: what the window held for it; for a group it did not
    /// hold, 0 for a count — the truth — and no value for any other measure; and no value where a
    /// partial read cannot decide (<see cref="UsableOnPartial"/>). The step, the admission of a new
    /// group and the choice of whom it pushes out all read a group by this one rule.
    /// </summary>
    private static double GroupValue(AlertRule rule, AlertReading reading, bool isCount, bool here, double read)
    {
        double value = here ? read : isCount ? 0 : double.NaN;
        if (!double.IsFinite(value)) return double.NaN;
        return reading.Partial && !UsableOnPartial(rule, reading, isCount, value) ? double.NaN : value;
    }

    /// <summary>
    /// Whether a group the reading did not hold may be gone, once unseen for <see cref="GroupGoneAfter"/>.
    /// <list type="bullet">
    /// <item>A measure's group, on a whole read — and on a sample, which is the window as measured:
    /// a group with no span among the newest for two windows has nothing left that could keep it
    /// firing, and on a server whose every read is a sample it would otherwise never close.</item>
    /// <item>A count's group under "&gt;", on a sample only: on a whole read it is at 0, and decided.</item>
    /// <item>Never a count's group under "&lt;": its absence is what the rule watches for, and only a
    /// whole read can show it. Nor any group of a log read cut short, which may have missed it; nor
    /// one of a sample that cannot reach the threshold (<see cref="SampleCannotReach"/>), which holds
    /// no span as long as it, and so none of a group whose spans all run that long.</item>
    /// </list>
    /// </summary>
    private static bool MayBeGone(AlertRule rule, AlertReading reading, bool isCount) =>
        isCount ? reading.Sampled && rule.FiresAbove : !reading.Partial || reading.Sampled && !SampleCannotReach(rule, reading);

    /// <summary>
    /// The Ok group furthest from the threshold that is not past it now — a group with no value
    /// first — read by <see cref="GroupValue"/>, as the step reads it: a count's group the window
    /// did not hold is at 0, and under "count &lt; N" that is past the threshold, not quiet.
    /// </summary>
    private static GroupState? QuietestOk(
        AlertRule rule, RuleGroups rg, AlertReading reading, Dictionary<string, double> present, bool isCount)
    {
        GroupState? best = null;
        double bestKey = 0;
        foreach (var gs in rg.Groups.Values)
        {
            if (gs.State.State != AlertState.Ok) continue;
            bool here = present.TryGetValue(gs.Group.Id, out var read);
            double v = GroupValue(rule, reading, isCount, here, read);
            if (!double.IsNaN(v) && Compare(v, rule.EffectiveComparator, rule.EffectiveThreshold)) continue;
            double key = double.IsNaN(v) ? double.NegativeInfinity : rule.FiresAbove ? v : -v;
            if (best is null || key < bestKey) { best = gs; bestKey = key; }
        }
        return best;
    }

    /// <summary>The same spacing <see cref="PersistEvaluationIfDue"/> keeps for a rule.</summary>
    private static bool EvaluationDue(MutableState st, DateTimeOffset now) =>
        st.PersistedEvaluatedAt is not { } last || now - last >= EvaluationPersistInterval || now < last;

    private static AlertGroupStateRow Row(GroupState gs) => new(
        gs.Group.Id, gs.WrittenKey ?? gs.Group.Parts, gs.State.State, gs.State.LastValue, gs.State.PendingSince,
        gs.State.LastFiredAt, gs.State.EvaluatedAt == default ? null : gs.State.EvaluatedAt,
        gs.State.FiringSince, gs.LastSeen, gs.State.AckedAt, gs.State.AckedBy, gs.State.Escalated, gs.DefinitionHash,
        Open: gs.State.Open, Missed: gs.State.Missed, Reached: gs.State.Reached);

    /// <summary>
    /// An acknowledgement, or its withdrawal, of a rule's groups (<paramref name="change"/>, under
    /// <see cref="RuleGroups.Gate"/>), written at once so a restart keeps it — under
    /// <see cref="RuleGroups.SaveGate"/> from the rows taken to the end of their write, so no check's
    /// write of the same groups lands between them. A write that does not go through leaves the
    /// change in effect and its groups to the rule's next check, which writes them whole; the log
    /// says that a restart before then loses it. False when no group changed: none firing, none
    /// acknowledged — or the rule's groups dropped meanwhile.
    /// </summary>
    private bool ChangeGroups(string ruleId, RuleGroups rg, string what, Func<RuleGroups, List<GroupState>> change)
    {
        _onAckGroupsFoundForTest?.Invoke(ruleId);
        lock (rg.SaveGate)
        {
            if (rg.Dropped) return false;
            List<GroupState> changed;
            var rows = new List<AlertGroupStateRow>();
            lock (rg.Gate)
            {
                changed = change(rg);
                foreach (var gs in changed) rows.Add(Row(gs));
            }
            if (changed.Count == 0) return false;
            _onAckRowsTakenForTest?.Invoke(ruleId);
            if (_persist.SaveGroupStates(ruleId, rows, out var error)) return true;

            lock (rg.Gate)
                foreach (var gs in changed) gs.Unwritten = true;
            _logger.LogWarning(error,
                "Alert rule {Rule}: the {What} of {Groups} group(s) could not be written. It is in effect; the rule's next "
              + "check writes it, and a restart before then loses it", ruleId, what, changed.Count);
            return true;
        }
    }

    /// <summary>
    /// AN OPERATOR FORGETS ONE GROUP OF A RULE SPLIT BY GROUPS (#202) — a group gone for good, a
    /// retired service under <c>count &lt; 1</c>, which fires until it is silenced and holds one of the
    /// rule's places. The group leaves the rule at once: its place is free for the next check, its
    /// acknowledgement goes with it, the rule's state no longer shows it, and a later read that holds
    /// it again tracks it as a new group. Its silences stay.
    ///
    /// <para>Its row is not deleted here: it is written with the group's last state and marked
    /// forgotten (<see cref="AlertGroupStateRow.ForgottenBy"/>), so a restart does not take the group
    /// back. Nor is a firing group's close sent here — "group forgotten by &lt;by&gt;": the rule's next
    /// check that reads its window sends it and records it, and its write deletes the row
    /// (<see cref="EvaluateGroups"/>), or the close of all the rule's groups does — the rule disabled,
    /// deleted or no longer split before then (<see cref="CloseGroupsOf"/>). So the close is decided by
    /// a check that knows whether the group is back: one it takes again under the same id, pending or
    /// firing, goes on at the receivers, and its close keeps to a silence with what the check decided
    /// for the group; any other goes through a silence and a maintenance window when a receiver has the
    /// incident open, as nothing after it would close it (<see cref="PassesSilence"/>). A pending or Ok
    /// group has nothing open at the receivers, and nothing is sent for it — but for a pending one
    /// whose incident a silence kept open (<see cref="MutableState.Open"/>), closed as a firing one is.</para>
    ///
    /// <para>Under the rule's <see cref="RuleGroups.SaveGate"/>, as every writer of its rows is: a
    /// check that took its rows before writes them first, and one after finds the group gone. A mark
    /// that is not written leaves the group forgotten and its row to the rule's next check, which
    /// deletes it; a restart before then takes the group back, with nothing sent — said in the log
    /// each time, as every forget is: who forgot which group, and in what state.</para>
    /// </summary>
    /// <param name="by">Who forgot it: the note says it, as an acknowledgement says who made it.</param>
    public AlertForgetResult ForgetGroup(string ruleId, string groupId, string? by)
    {
        if (_store.GetById(ruleId) is null || !_groups.TryGetValue(ruleId, out var rg)) return AlertForgetResult.NotTracked;
        _onForgetGroupFoundForTest?.Invoke(ruleId);
        AlertState state;
        bool closes, marked;
        Exception? error;
        lock (rg.SaveGate)
        {
            if (rg.Dropped) return AlertForgetResult.NotTracked;
            AlertGroupStateRow row;
            lock (rg.Gate)
            {
                if (!rg.Groups.Remove(groupId, out var gs)) return AlertForgetResult.NotTracked;
                state = gs.State.State;
                closes = gs.State.ToClose;
                if (closes) rg.ForgottenCloses[groupId] = Close(gs, ForgetNote(by));
                row = Row(gs) with { ForgottenBy = by ?? "" };
            }
            rg.Undeleted.Add(groupId);   // the next check's write deletes the row
            _onForgetRowTakenForTest?.Invoke(ruleId);
            marked = _persist.SaveGroupStates(ruleId, [row], out error);
        }

        // An operator's act, said each time — not once a minute, as a store's refusals are: who
        // forgot which group, in what state, and what goes out for it.
        string who = string.IsNullOrEmpty(by) ? "an operator whose login is not known" : by;
        if (closes)
            _logger.LogInformation(
                "Alert rule {Rule}: group {Group} ({State}) was forgotten by {By}; its close goes with the rule's next check that "
              + "reads its window", ruleId, groupId, state, who);
        else
            _logger.LogInformation(
                "Alert rule {Rule}: group {Group} ({State}) was forgotten by {By}; it had nothing open at the receivers, and "
              + "nothing is sent for it", ruleId, groupId, state, who);
        if (!marked)
            _logger.LogWarning(error,
                "Alert rule {Rule}: the mark of group {Group}, forgotten by {By}, did not reach its row. The group is forgotten, "
              + "and the rule's next check deletes the row and sends its close if it fired; a restart before then takes the "
              + "group back, with nothing sent", ruleId, groupId, who);
        return AlertForgetResult.Forgotten;
    }

    /// <summary>
    /// Test seam: a forget of a group has found the rule's groups and not taken the rule's
    /// <see cref="RuleGroups.SaveGate"/> yet — on the caller's thread. Null in production.
    /// </summary>
    internal Action<string>? _onForgetGroupFoundForTest;

    /// <summary>
    /// Test seam: a forget of a group has taken the group and not written its mark yet — under the
    /// rule's <see cref="RuleGroups.SaveGate"/>, on the caller's thread. Null in production.
    /// </summary>
    internal Action<string>? _onForgetRowTakenForTest;

    /// <summary>
    /// Test seam: an acknowledgement, or its withdrawal, has found the rule's groups and not taken the
    /// rule's <see cref="RuleGroups.SaveGate"/> yet — on the caller's thread. Null in production.
    /// </summary>
    internal Action<string>? _onAckGroupsFoundForTest;

    /// <summary>
    /// Test seam: an acknowledgement, or its withdrawal, has taken its rows and not written them yet
    /// — under the rule's <see cref="RuleGroups.SaveGate"/>, on the caller's thread. Null in production.
    /// </summary>
    internal Action<string>? _onAckRowsTakenForTest;

    /// <summary>
    /// Test seam: a check of a rule split by groups is about to take the rule's
    /// <see cref="RuleGroups.SaveGate"/> — on the evaluating thread, which takes it next. Null in production.
    /// </summary>
    internal Action<string>? _onCheckAtGateForTest;

    /// <summary>
    /// Test seam: a check of a rule split by groups has taken its rows and not written them yet —
    /// under the rule's <see cref="RuleGroups.SaveGate"/>, on the evaluating thread. Null in production.
    /// </summary>
    internal Action<string>? _onCheckRowsTakenForTest;

    /// <summary>
    /// Test seam: a check of a rule split by groups has taken the closes of its forgotten groups
    /// (<see cref="GroupStep.Queued"/>) and decided nothing else yet — in <see cref="EvaluateGroups"/>,
    /// under the rule's <see cref="RuleGroups.SaveGate"/> and <see cref="RuleGroups.Gate"/>, on the
    /// evaluating thread. Null in production.
    /// </summary>
    internal Action<string>? _onCheckClosesTakenForTest;

    /// <summary>
    /// Test seam: a check of a rule split by groups has written its rows, and recorded and sent nothing
    /// yet — outside the rule's locks, on the evaluating thread. Null in production.
    /// </summary>
    internal Action<string>? _onCheckRowsWrittenForTest;

    /// <summary>
    /// The closes of forgotten groups a check took (<see cref="GroupStep.Queued"/>) leave the queue
    /// once they are in its outbox: each as the check took it — not one a forget of the group, taken
    /// again by this check, queued since under the same id, which the next check sends.
    /// </summary>
    private static void Dequeue(RuleGroups rg, List<AlertGroupNotice> taken)
    {
        lock (rg.SaveGate)
        {
            lock (rg.Gate)
                foreach (var n in taken)
                    if (rg.ForgottenCloses.TryGetValue(n.Id, out var queued) && ReferenceEquals(queued, n))
                        rg.ForgottenCloses.Remove(n.Id);
        }
    }

    private static AlertGroupNotice Notice(GroupState gs, double value, string? note = null) => new()
    {
        Id = gs.Group.Id, Key = gs.Group.Parts, Label = gs.Group.Label, Value = value, Note = note,
        Open = gs.State.Open, Missed = gs.State.Missed, Reached = gs.State.Reached,
    };

    /// <summary>The close of a group that ends as it stands, for <paramref name="note"/>, not for its value.</summary>
    private static AlertGroupNotice Close(GroupState gs, string note) =>
        Notice(gs, gs.State.LastValue, note) with { WasFiring = gs.State.State == AlertState.Firing };

    /// <summary>
    /// Forgets a rule's groups — in memory and on disk — without a word: the groups of a rule this
    /// run never read, whose channels are not known (<see cref="DropUnknownRule"/>). Nothing to do
    /// for a rule that has none.
    /// </summary>
    private void DropGroupsOf(string ruleId)
    {
        if (!_groups.TryRemove(ruleId, out var rg)) return;
        lock (rg.SaveGate) DropRows(ruleId, rg);
    }

    /// <summary>
    /// A rule's groups go — in memory and on disk — and a firing one is resolved, with
    /// <paramref name="note"/>, in the history and at the receivers, so the incident opened under its
    /// id is closed where it was opened: the rule no longer split by groups ("rule changed"),
    /// disabled ("rule disabled") or deleted ("rule deleted", as the cycles last read it — #180).
    /// The closes of the groups an operator forgot that no check has sent yet go with them, each
    /// with its own note (#202): no check is left to take such a group again. Nothing to do for a
    /// rule that has none.
    /// </summary>
    private void CloseGroupsOf(AlertRule rule, DateTimeOffset now, List<AlertFiredEvent> outbox, string note)
    {
        if (!_groups.TryRemove(rule.Id, out var rg)) return;
        var muting = MutingOf(rule, now);
        var closed = new List<AlertGroupNotice>();
        lock (rg.SaveGate)
        {
            lock (rg.Gate)
            {
                foreach (var gs in rg.Groups.Values)
                    if (gs.State.ToClose) closed.Add(Close(gs, note));
                closed.AddRange(rg.ForgottenCloses.Values);
                rg.ForgottenCloses.Clear();
            }
            DropRows(rule.Id, rg);
        }
        foreach (var n in closed) if (n.WasFiring) Record(rule, AlertState.Ok, n.Value, now, n.Id, n.Label, HistoryNote(n.Note));
        DispatchGroups(outbox, rule, AlertState.Ok, Audible(muting, AlertState.Ok, closed), now, firing: 0, overLimit: 0);
    }

    /// <summary>
    /// Every row of a rule whose groups were dropped goes, and nothing of the groups is written after
    /// it (<see cref="RuleGroups.Dropped"/>). A delete that does not go through is done again: at the
    /// end of every cycle while the rule tracks no groups (<see cref="RetryDrops"/>), or by the first
    /// write of the groups it tracks anew (<see cref="RuleGroups.DropPending"/>). A restart before
    /// then takes the rows back as the rule's groups (<see cref="LoadFromDb"/>): a rule still disabled
    /// closes the firing ones again ("rule disabled"); one deleted before the restart is not known to
    /// it, and drops them with nothing sent (<see cref="DropUnknownRule"/>); one no longer split closes the
    /// firing ones again ("rule changed"); one enabled again keeps them as its groups — a firing one
    /// as notified, though the disable resolved it at its receivers: a re-send opens it there again,
    /// and its resolve closes it once more — unless its definition is another now, which its first
    /// check closes. Under <see cref="RuleGroups.SaveGate"/>.
    /// </summary>
    private void DropRows(string ruleId, RuleGroups rg)
    {
        rg.Dropped = true;
        if (_persist.DeleteGroupStates(ruleId, null, out var error)) { _undroppedRules.TryRemove(ruleId, out _); return; }
        _undroppedRules[ruleId] = 0;
        WarnUnwritten(ruleId, DropNotDone, error);
    }

    private const string DropNotDone =
        "the delete of its groups' rows did not go through; it is done again at the end of every cycle while the rule tracks "
      + "no groups, or by the first write of the groups it tracks anew";

    /// <summary>The rules whose rows a drop could not delete (<see cref="DropRows"/>), by id. Read and written by the evaluating thread.</summary>
    private readonly ConcurrentDictionary<string, byte> _undroppedRules = new();

    /// <summary>
    /// Once a cycle: the rows a drop could not delete are deleted again — for a rule that tracks no
    /// groups now; one that tracks them anew deletes them with its first write that goes through.
    /// </summary>
    private void RetryDrops()
    {
        foreach (var ruleId in _undroppedRules.Keys)
        {
            if (_groups.ContainsKey(ruleId)) continue;
            if (_persist.DeleteGroupStates(ruleId, null, out var error)) _undroppedRules.TryRemove(ruleId, out _);
            else                                                          WarnUnwritten(ruleId, DropNotDone, error);
        }
    }

    /// <summary>
    /// The most rows a rule keeps to delete one by one after its writes failed
    /// (<see cref="RuleGroups.Undeleted"/>); past it they are swept (<see cref="RuleGroups.Sweep"/>).
    /// Internal and settable for tests.
    /// </summary>
    internal int UndeletedLimit { get; set; } = 1000;

    /// <summary>Test seam: how many rows a rule keeps to delete one by one (<see cref="RuleGroups.Undeleted"/>).</summary>
    internal int UndeletedCountForTest(string ruleId)
    {
        if (!_groups.TryGetValue(ruleId, out var rg)) return 0;
        lock (rg.SaveGate) return rg.Undeleted.Count;
    }

    /// <summary>Test seam: whether a rule's next write that goes through sweeps its rows (<see cref="RuleGroups.Sweep"/>).</summary>
    internal bool SweepForTest(string ruleId)
    {
        if (!_groups.TryGetValue(ruleId, out var rg)) return false;
        lock (rg.SaveGate) return rg.Sweep;
    }

    /// <summary>
    /// A rule's own state goes — in memory and on disk — and a firing one is resolved, with
    /// <paramref name="note"/>, in the history and at the receivers: the rule now split by groups
    /// ("rule changed", so undoing the split does not bring the state back), disabled
    /// ("rule disabled") or deleted ("rule deleted", as the cycles last read it — #180). Under the
    /// state, as every write of it is: an acknowledgement that found it before writes nothing after
    /// (<see cref="MutableState.Dropped"/>), and one written before is deleted with it. Nothing to do
    /// for a rule that has none.
    /// </summary>
    private void CloseRuleState(AlertRule rule, DateTimeOffset now, List<AlertFiredEvent> outbox, string note)
    {
        if (!_states.TryGetValue(rule.Id, out var st)) return;
        _onCheckStateAtGateForTest?.Invoke(rule.Id);
        lock (st)
        {
            if (st.State == AlertState.Firing)
            {
                Record(rule, AlertState.Ok, st.LastValue, now, note: HistoryNote(note));
                Dispatch(outbox, rule, st, AlertState.Ok, st.LastValue, now, MutingOf(rule, now).Mutes(), note: note);
            }
            DeleteRuleState(rule.Id, st, note switch
            {
                RuleChanged  => SplitStateNotDeleted,
                RuleDisabled => DisabledStateNotDeleted,
                _            => DeletedStateNotDeleted,
            });
        }
    }

    /// <summary>
    /// Deletes a rule's own state, closed, in memory and on disk: nothing writes it after
    /// (<see cref="MutableState.Dropped"/>). A delete that does not go through is done again with
    /// nothing more sent: the state stays in memory, closed — afresh, Ok — so the next close of it
    /// deletes its row and resolves nothing, and a check of the rule before then — no longer split,
    /// enabled again — writes that state over the row (<see cref="MutableState.Unsaved"/>). A restart
    /// before then finds the row: a rule still split or disabled closes it again; one deleted is not
    /// known to it, and drops it with nothing sent (<see cref="DropUnknownRule"/>). Under the state.
    /// </summary>
    private void DeleteRuleState(string ruleId, MutableState st, string notDeleted)
    {
        st.Dropped = true;
        if (_persist.DeleteState(ruleId, out var error)) { _states.TryRemove(KeyValuePair.Create(ruleId, st)); return; }
        _states[ruleId] = new MutableState { Unsaved = true };
        WarnUnwritten(ruleId, notDeleted, error);
    }

    private const string SplitStateNotDeleted =
        "the delete of the state it had as a whole, now that it is split, did not go through; its next check deletes it";
    private const string DisabledStateNotDeleted =
        "the delete of its state, now that it is disabled, did not go through; every cycle does it again while it is disabled, "
      + "and its first check writes its state over the row if it is enabled again before then";
    private const string DeletedStateNotDeleted =
        "the delete of its state, now that it is deleted, did not go through; every cycle does it again, with nothing sent "
      + "again, and a restart before then, which does not know the rule, drops the row with nothing sent";

    /// <summary>The state endpoint's row for a rule split by groups: the worst group stands for the rule.</summary>
    private static AlertStateSnapshot GroupSummary(AlertRule rule, RuleGroups? rg, string? error, AlertSkip? skipped)
    {
        if (rg is null)
            return new AlertStateSnapshot
            {
                RuleId = rule.Id, State = AlertState.Ok, LastValue = 0, EvaluatedAt = DateTimeOffset.MinValue,
                Groups = [], Error = error, Skipped = skipped,
            };

        lock (rg.Gate)
        {
            var groups = new List<AlertGroupStateSnapshot>(rg.Groups.Count);
            foreach (var gs in rg.Groups.Values)
            {
                var st = gs.State;
                groups.Add(new AlertGroupStateSnapshot
                {
                    Id = gs.Group.Id, Key = gs.Group.Parts, Label = gs.Group.Label, State = st.State,
                    Value = gs.Valued ? st.LastValue : null,
                    PendingSince = st.PendingSince, FiringSince = st.FiringSince, LastFiredAt = st.LastFiredAt,
                    LastSeen = gs.LastSeen, AckedAt = st.AckedAt, AckedBy = st.AckedBy,
                });
            }
            groups.Sort((a, b) =>
            {
                int byState = Rank(a.State).CompareTo(Rank(b.State));
                if (byState != 0) return byState;
                double va = a.Value ?? double.NaN, vb = b.Value ?? double.NaN;
                bool na = double.IsNaN(va), nb = double.IsNaN(vb);
                if (na || nb) return na == nb ? string.CompareOrdinal(a.Label, b.Label) : na ? 1 : -1;
                int byValue = rule.FiresAbove ? vb.CompareTo(va) : va.CompareTo(vb);
                return byValue != 0 ? byValue : string.CompareOrdinal(a.Label, b.Label);
            });

            var firing  = groups.Where(g => g.State == AlertState.Firing).ToList();
            var pending = groups.Where(g => g.State == AlertState.Pending).ToList();
            var acked   = firing.Count > 0 && firing.All(g => g.AckedAt is not null)
                ? firing.MaxBy(g => g.AckedAt) : null;

            return new AlertStateSnapshot
            {
                RuleId       = rule.Id,
                State        = firing.Count > 0 ? AlertState.Firing : pending.Count > 0 ? AlertState.Pending : AlertState.Ok,
                LastValue    = groups.FirstOrDefault(g => g.Value is not null)?.Value ?? 0,
                PendingSince = pending.Select(g => g.PendingSince).Min(),
                LastFiredAt  = groups.Select(g => g.LastFiredAt).Max(),
                EvaluatedAt  = rg.EvaluatedAt == default ? DateTimeOffset.MinValue : rg.EvaluatedAt,
                AckedAt      = acked?.AckedAt,
                AckedBy      = acked?.AckedBy,
                Groups       = groups,
                GroupsOverLimit = rg.OverLimit,
                GroupsNotTracked = rg.NotTracked,
                GroupsTotal   = groups.Count,
                GroupsFiring  = firing.Count,
                GroupsPending = pending.Count,
                Error        = error,
                Skipped      = skipped,
            };
        }

        static int Rank(AlertState s) => s switch { AlertState.Firing => 0, AlertState.Pending => 1, _ => 2 };
    }

    // ── Errors and skips, said once ─────────────────────────────────────────────

    /// <summary>Keeps why a rule is not evaluated, and says so once per message — not on every check.</summary>
    private void NoteRuleError(AlertRule rule, string error)
    {
        if (_ruleErrors.TryGetValue(rule.Id, out var known) && known == error) return;
        _ruleErrors[rule.Id] = error;
        _logger.LogWarning(
            "Alert rule {Rule} is not evaluated: its filter does not parse — {Error}. It keeps its state "
          + "and cannot fire until it is edited. Said once",
            rule.Id, error);
    }

    private void ClearRuleError(string ruleId) => _ruleErrors.TryRemove(ruleId, out _);

    /// <summary>
    /// Keeps that a check passed a rule by, and why — shown in its state, not only in the log once a
    /// minute. The time is the first skip of the run: a rule blind for an hour says an hour, whatever
    /// the reason was at each check. The rest is the last check's: its reason, how many groups it left
    /// undecided, and the words of the filter's fault that failed it (<see cref="AlertSkip.Error"/>) —
    /// kept with the filter the check ran, so a rule saved with another is not shown them (<see cref="GetStates"/>).
    /// </summary>
    private void NoteSkipped(AlertRule rule, string reason, DateTimeOffset now, int? groups = null, string? error = null) =>
        _skipped.AddOrUpdate(rule.Id, static (_, a) => (a.Skip, a.Source, a.Filter),
            static (_, old, a) => (a.Skip with { Since = old.Skip.Since }, a.Source, a.Filter),
            (Skip: new AlertSkip(reason, now, groups, error), rule.Source, rule.Filter));

    /// <summary>
    /// After a check that read the rule: no longer skipped — unless the read was partial, or a
    /// statistics read that could not place every span it counted (<see cref="AlertReading.OutsideAtMost"/>),
    /// and left the rule, or any of its tracked groups, with no verdict. That is a check passed by, as
    /// one with no slot or no time is: <c>skipped: partial</c>, since its first such check, with the
    /// number of groups left undecided when others were decided (<paramref name="undecided"/>). A
    /// count's floor below a "&gt;" threshold and any floor under "&lt;" decide nothing, so a firing
    /// "count &gt; N" over a window that is always read in part stays firing until a whole read —
    /// and says so here. A whole read with nothing to compute from is no skip: it read the window.
    /// </summary>
    private void NoteChecked(AlertRule rule, AlertReading reading, bool decided, DateTimeOffset now, int undecided = 0)
    {
        if ((reading.Partial || reading.OutsideAtMost > 0) && (!decided || undecided > 0))
            NoteSkipped(rule, "partial", now, decided ? undecided : null);
        else
            _skipped.TryRemove(rule.Id, out _);
    }

    private int     _busySkipped;
    private long    _busyWarnedAt;
    private string? _busyLastRule;

    /// <summary>Counts a rule skipped for want of a search slot; <see cref="FlushBusyWarning"/> says it.</summary>
    private void WarnBusy(AlertRule rule)
    {
        Interlocked.Increment(ref _busySkipped);
        Volatile.Write(ref _busyLastRule, rule.Id);
    }

    /// <summary>Once a tick, at most once a minute: the rules skipped because every search slot was busy.</summary>
    private void FlushBusyWarning()
    {
        if (Volatile.Read(ref _busySkipped) == 0) return;
        long now  = _time.GetTimestamp();
        long last = Volatile.Read(ref _busyWarnedAt);
        if (last != 0 && _time.GetElapsedTime(last, now) < UnavailableWarnInterval) return;
        Volatile.Write(ref _busyWarnedAt, now);
        int skipped = Interlocked.Exchange(ref _busySkipped, 0);
        _logger.LogWarning(
            "Alert rule {Rule} was not evaluated: every search slot of the server was busy (Ameto:Query:MaxConcurrent), "
          + "so the alert check could not read the log store — {Skipped} rule evaluation(s) skipped for this reason "
          + "since the last such line. Rules keep their state and nothing is sent. Said at most once a minute",
            Volatile.Read(ref _busyLastRule), skipped);
    }

    /// <summary>Says once a minute per rule that a read covered only part of its window.</summary>
    private void WarnPartialRead(AlertRule rule, string? why, bool sampled)
    {
        if (!PartialWarnDue(rule)) return;
        if (sampled)
            _logger.LogWarning(
                "Alert rule {Rule} read only part of its window — {Why}. A count read so is a floor and decides only "
              + "what a floor can; an error rate, percentile, max or average is that of the spans read, and decides",
                rule.Id, why);
        else
            _logger.LogWarning(
                "Alert rule {Rule} read only part of its window — {Why}. A count read so is a floor and decides only "
              + "what a floor can; any other measure is left undecided at that check",
                rule.Id, why);
    }

    // ── History check ────────────────────────────────────────────────────────────

    /// <summary>The most windows one history check reads.</summary>
    public const int MaxHistoryPoints = 144;

    /// <summary>
    /// Replays a rule over <paramref name="range"/>: reads its window at points <see cref="AlertBacktest.Step"/>
    /// apart — the window itself, or wider when the range holds more than <see cref="MaxHistoryPoints"/>
    /// of them — with <see cref="ReadAsync"/>, exactly as a check reads, and steps the rule's own state
    /// machine over them: "would have fired N times" is what the live rule would have done had its
    /// checks fallen on those points.
    ///
    /// <para>One search slot at a time, given back every few windows for others to take
    /// (<see cref="AlertSearchSlot.LetOthersInAsync"/>), and one budget — the server's search budget —
    /// for the whole replay. Windows are read newest first, so a budget that runs out leaves the most
    /// recent part covered, and says how much.</para>
    /// </summary>
    /// <param name="ct">The caller has gone: nobody is answered.</param>
    /// <param name="admits">See <see cref="PreviewReadingAsync"/>.</param>
    /// <param name="budget">The caller's own budget, which it began before this: once it is cancelled the
    /// replay stops as where its own runs out, and answers with what it has read.</param>
    public async Task<AlertBacktest> BacktestAsync(
        AlertRule rule, TimeSpan range, CancellationToken ct = default, Func<object, bool>? admits = null, CancellationToken budget = default)
    {
        using var slot     = new AlertSearchSlot(_gate);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, budget);
        if (slot.Budget > TimeSpan.Zero) deadline.CancelAfter(slot.Budget);

        var now  = DateTimeOffset.UtcNow;
        var step = TimeSpan.FromTicks(Math.Max(rule.Window.Ticks, range.Ticks / MaxHistoryPoints));
        int n    = (int)Math.Max(1, range.Ticks / step.Ticks);

        var readings = new List<(DateTimeOffset At, AlertReading Reading)>(n);
        string? stopped = null;
        // A log rule's filter compiled once for all its windows, not once a window: up to 144 compiles, each building
        // its regexes anew where the cache has let them go. Null for any other rule, and where it does not compile.
        var filter = rule.Source == AlertSource.Log && LogQueryError(rule) is null ? FilterOf(rule, preview: true) : null;
        for (int i = 0; i < n; i++)
        {
            if (deadline.IsCancellationRequested) { stopped = BudgetRanOut; break; }
            var at = now - step * i;
            AlertReading r;
            try
            {
                await slot.LetOthersInAsync(deadline.Token).ConfigureAwait(false);
                r = await ReadAsync(rule, at - rule.Window, at, slot, deadline.Token, preview: true, readAt: now, filter, admits).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { stopped = BudgetRanOut; break; }

            if (r.Error is not null)
            {
                // A filter that does not parse fails the newest point: nothing to replay. One that fails
                // on the data — a pattern past its clock on a value of an older window, its matches past
                // their 5 s there — keeps the newer points it read, as a busy slot or a store that
                // stopped answering does, and says where it stopped and why, in the error's own words.
                if (readings.Count == 0) return new AlertBacktest { Range = range, Step = step, Error = r.Error };
                stopped = FilterFailed + r.Error;
                break;
            }
            if (r.Busy)
            {
                if (readings.Count == 0) return new AlertBacktest { Range = range, Step = step, Busy = true };
                stopped = "the server's search slots were busy";
                break;
            }
            // One window's span read ran out of the rule's budget: nothing to replay from there on.
            if (r.OutOfTime) { stopped = BudgetRanOut; break; }
            if (r.Availability != QueryAvailability.Available)
            {
                if (readings.Count == 0) return new AlertBacktest { Range = range, Step = step, Availability = r.Availability };
                stopped = "the store stopped answering";
                break;
            }
            // A read the deadline cut short is not a whole point: what came before it is the coverage.
            if (r.Partial && deadline.IsCancellationRequested) { stopped = BudgetRanOut; break; }
            readings.Add((at, r));
        }
        ct.ThrowIfCancellationRequested();
        readings.Reverse();   // oldest first: the state machine moves forward in time

        return Replay(rule, range, step, readings, stopped);
    }

    private const string BudgetRanOut = "the search budget ran out";

    /// <summary>Where a history stopped at a window its filter failed on, before the error's own words — whole, as the history's reason is shown.</summary>
    internal const string FilterFailed = "the filter failed on an older window: ";

    private static AlertBacktest Replay(
        AlertRule rule, TimeSpan range, TimeSpan step, List<(DateTimeOffset At, AlertReading Reading)> readings, string? stopped)
    {
        bool isCount = rule.CountsEvents;
        int firings = 0, firingPoints = 0;
        var worst   = new double[readings.Count];
        var byGroup = new Dictionary<string, (AlertGroup Group, double Peak)>(StringComparer.Ordinal);
        string? partialReason = null;   // why the first point read in part was
        long    outside       = 0;      // the most spans a point's statistics could not place

        var rg = new RuleGroups();
        var st = new MutableState();
        DateTimeOffset? previous = null;
        for (int i = 0; i < readings.Count; i++)
        {
            var (at, r) = readings[i];
            if (r.Partial) partialReason ??= r.PartialReason;
            outside = Math.Max(outside, r.OutsideAtMost);

            // What a check would have compared, as the preview's "now": a read that stopped at its
            // limit draws a count's floor where the floor decides and its other measures as read, and
            // nothing where it cannot decide — no line, no peak, no part of the median or of the
            // threshold suggested from it.
            worst[i] = ValueOf(rule, r);

            foreach (var v in r.Values)
            {
                double value = GroupValue(rule, r, isCount, here: true, v.Value);
                if (!double.IsFinite(value)) continue;
                if (!byGroup.TryGetValue(v.Group.Id, out var known)
                    || (rule.FiresAbove ? value > known.Peak : value < known.Peak))
                    byGroup[v.Group.Id] = (v.Group, value);
            }

            if (rule.IsPerGroup)
            {
                var g = EvaluateGroups(rule, rg, r, at, previous ?? at, step);
                firings += g.Fired.Count;
                if (g.Firing > 0) firingPoints++;
            }
            else
            {
                double value = worst[i];
                if (!double.IsNaN(value))
                {
                    var o = Step(rule, st, value, at, previous ?? at);
                    if (o.Fired) firings++;
                }
                if (st.State == AlertState.Firing) firingPoints++;
            }
            previous = at;
        }

        // The groups drawn: up to five, the furthest past the threshold at their peak.
        var drawn = byGroup.Values
            .Where(g => !g.Group.Equals(AlertGroup.None))
            .OrderBy(g => rule.FiresAbove ? -g.Peak : g.Peak)
            .Take(5).Select(g => g.Group).ToList();

        var points = new List<AlertBacktestPoint>(readings.Count);
        for (int i = 0; i < readings.Count; i++)
        {
            var (at, r) = readings[i];
            var values = new double?[drawn.Count];
            for (int k = 0; k < drawn.Count; k++)
            {
                bool here = false;
                double read = double.NaN;
                foreach (var gv in r.Values)
                    if (gv.Group.Id == drawn[k].Id) { here = true; read = gv.Value; break; }
                // As a check reads the group: one the window did not hold is at 0 for a count read
                // whole, and has no value where a partial read cannot decide.
                double value = GroupValue(rule, r, isCount, here, read);
                values[k] = double.IsFinite(value) ? value : null;
            }
            points.Add(new AlertBacktestPoint
            {
                At     = at,
                Value  = double.IsFinite(worst[i]) ? worst[i] : null,
                Groups = values,
            });
        }

        // Every reason there is, as a check's note says both of its own: where the history stopped,
        // why a point was read in part, how many spans a point's statistics could not place.
        string? reason = Both(Both(stopped, partialReason), outside > 0 ? AlertReading.OutsideReason(outside) : null);
        var finite = worst.Where(double.IsFinite).Order().ToArray();
        return new AlertBacktest
        {
            Range         = range,
            Step          = step,
            Points        = points,
            Groups        = drawn.Select(g => new AlertBacktestGroup { Id = g.Id, Label = g.Label }).ToList(),
            Firings       = firings,
            FiringTime    = step * firingPoints,
            Covered       = step * readings.Count,
            Partial       = reason is not null,
            PartialReason = reason,
            Median        = finite.Length > 0 ? finite[finite.Length / 2] : null,
            P95           = finite.Length > 0 ? finite[Math.Min(finite.Length - 1, (int)Math.Ceiling(0.95 * finite.Length) - 1)] : null,
            Peak          = finite.Length > 0 ? (rule.FiresAbove ? finite[^1] : finite[0]) : null,
        };

        static string? Both(string? a, string? b) => a is null ? b : b is null ? a : $"{a}; {b}";
    }
}

/// <summary>A history check: the rule's value at points across a range, and what the rule would have done.</summary>
public sealed class AlertBacktest
{
    public TimeSpan Range { get; init; }
    /// <summary>How far apart the points are: the rule's window, or wider when the range holds more than <see cref="AlertEvaluator.MaxHistoryPoints"/> windows.</summary>
    public TimeSpan Step  { get; init; }
    /// <summary>Oldest first.</summary>
    public IReadOnlyList<AlertBacktestPoint> Points { get; init; } = [];
    /// <summary>The groups drawn, up to five — <see cref="AlertBacktestPoint.Groups"/> is in this order.</summary>
    public IReadOnlyList<AlertBacktestGroup> Groups { get; init; } = [];
    /// <summary>How many times the rule — or a group of it — would have fired at these points.</summary>
    public int      Firings    { get; init; }
    /// <summary>About how long it would have been firing: the points it was firing at, times <see cref="Step"/>.</summary>
    public TimeSpan FiringTime { get; init; }
    /// <summary>How much of the range was read: all of it, unless the budget ran out (the most recent part is the part read).</summary>
    public TimeSpan Covered    { get; init; }
    public bool     Partial       { get; init; }
    /// <summary>
    /// Every reason the history is not a whole read, joined by "; " as a check's note joins its own:
    /// why it stopped short of the range, why the first point read in part was, and how many spans,
    /// at most, a point's statistics could not place in its window.
    /// </summary>
    public string?  PartialReason { get; init; }
    /// <summary>No search slot was free: nothing was read.</summary>
    public bool     Busy          { get; init; }
    public QueryAvailability Availability { get; init; } = QueryAvailability.Available;
    public string?  Error         { get; init; }
    /// <summary>Of the value at the points — what a threshold can be chosen from.</summary>
    public double?  Median        { get; init; }
    public double?  P95           { get; init; }
    public double?  Peak          { get; init; }
}

public sealed class AlertBacktestPoint
{
    public DateTimeOffset          At     { get; init; }
    /// <summary>The rule's value — the worst group's — or null where the window held none.</summary>
    public double?                 Value  { get; init; }
    public IReadOnlyList<double?>  Groups { get; init; } = [];
}

public sealed class AlertBacktestGroup
{
    public required string Id    { get; init; }
    public required string Label { get; init; }
}

/// <summary>What <see cref="AlertEvaluator.ForgetGroup"/> did.</summary>
public enum AlertForgetResult
{
    /// <summary>The group is forgotten; a firing one's close goes with the rule's next check.</summary>
    Forgotten,
    /// <summary>The rule does not track that group: no such rule, not split by groups, forgotten already, or gone on its own.</summary>
    NotTracked,
}
