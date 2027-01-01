using System.Globalization;
using System.Text;
using Ameto.Alerts;
using Ameto.Core;
using Ameto.Mcp.Masking;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Mcp.Tools;

/// <summary>
/// The tools about alerts: <c>alerts_list</c> and <c>alerts_history</c>, which read the rules and what came of them;
/// <c>alerts_preview</c>, which tries a rule out; and <c>alerts_create</c>, which writes one down as a draft
/// (<see cref="AlertDraftStore"/>) for an admin to approve.
///
/// <para>What of a rule a profile may read is <see cref="RuleView"/>'s to say, and what it may propose <see cref="KeptRule"/>'s. No
/// channel is ever named but by its kind, and a proposed rule has none.</para>
/// </summary>
internal sealed class AlertTools(IServiceProvider services, McpStore store, MetricTools metrics)
{
    private const int MaxName = 120, MaxWhy = 500;

    private const string Stamp = "yyyy-MM-dd HH:mm";

    private readonly AlertRuleStore?  _rules     = services.GetService<AlertRuleStore>();
    private readonly AlertEvaluator?  _evaluator = services.GetService<AlertEvaluator>();
    private readonly AlertDraftStore? _drafts    = services.GetService<AlertDraftStore>();

    /// <summary>False on a server with the alerts switched off.</summary>
    public bool Enabled => _rules is not null && _evaluator is not null && _drafts is not null;

    public async Task<ToolResult> RunAsync(string tool, ToolCall call, CancellationToken ct) => tool switch
    {
        BuiltInTools.AlertsList    => List(call),
        BuiltInTools.AlertsHistory => History(call),
        BuiltInTools.AlertsPreview => await PreviewAsync(call, ct).ConfigureAwait(false),
        BuiltInTools.AlertsCreate  => Create(call),
        _                          => ToolResult.Refused(RefusalKind.Input, $"There is no tool named '{tool}'."),
    };

    /// <summary>What is not in an answer about rules, said of every one alike: a word about a rule that is left out would be a word about it.</summary>
    private static string Leaves(ToolCall call)
    {
        var without = new List<string>(3);
        if (!call.ReadsLogs)     without.Add("logs");
        if (!call.MayQuerySpans) without.Add("traces");
        if (!call.ReadsMetrics)  without.Add("metrics");
        string text = without.Count == 0 ? "" : $"note: rules over {string.Join(" and ", without)} are not listed: this profile has no tool that reads them.\n";
        if (call.Profile.Services.Count > 0)
            text += $"note: this profile reads {ServiceScope.Names(call.Profile)}. A rule that may be of other services too is not listed.\n";
        return text;
    }

    private static string At(DateTimeOffset at) => at.UtcDateTime.ToString(Stamp, CultureInfo.InvariantCulture) + " UTC";

    private static string WordsOf(string text, ToolCall call, MaskStats stats) => EventTable.OneLine(FilterMask.Text(text, call.Policy, stats), MaxWhy);

    // ── alerts_list ───────────────────────────────────────────────────────────

    private ToolResult List(ToolCall call)
    {
        string? only   = call.Str("rule");
        bool    firing = call.Bool("firing") ?? false;
        var     states = States();
        var     silent = _evaluator!.GetSilences().ToLookup(static silence => silence.RuleId, StringComparer.Ordinal);
        var     stats  = new MaskStats();

        var rules = new List<(RuleView View, AlertStateSnapshot? State)>();
        foreach (var rule in _rules!.GetAll())
        {
            if (only is not null && !rule.Id.Equals(only, StringComparison.OrdinalIgnoreCase)) continue;
            var state = states.GetValueOrDefault(rule.Id);
            if (firing && !IsFiring(rule, state)) continue;
            if (RuleView.Of(rule, call, store.Vault, stats) is { } view) rules.Add((view, state));
        }
        rules.Sort(static (a, b) =>
        {
            int byState = IsFiring(b.View.Rule, b.State).CompareTo(IsFiring(a.View.Rule, a.State));
            return byState != 0 ? byState : string.Compare(a.View.Name, b.View.Name, StringComparison.OrdinalIgnoreCase);
        });

        var sb    = new StringBuilder();
        int shown = 0;
        foreach (var (view, state) in rules)
        {
            int start = sb.Length;
            Describe(sb, view, state, silent[view.Rule.Id], call, stats, groups: only is null ? 5 : 50);
            if (shown > 0 && sb.Length > call.BudgetChars) { sb.Length = start; break; }
            shown++;
        }

        var drafts = firing || only is not null && shown > 0 ? [] : _drafts!.Of(call.Profile.Id).Where(draft => only is null || draft.Id == only).ToList();
        if (only is not null && rules.Count == 0 && drafts.Count == 0)
            return ToolResult.Refused(RefusalKind.Input, $"There is no rule with the id '{EventTable.OneLine(only, 40)}' among those this profile reads. {BuiltInTools.AlertsList} without 'rule' lists them.");
        int draftsShown = 0;
        if (drafts.Count > 0) sb.Append("\nDrafts of this profile that wait for an admin: ").Append(drafts.Count).Append(" of at most ").Append(AlertDraftStore.MaxPerProfile).Append('\n');
        foreach (var draft in drafts)
        {
            int start = sb.Length;
            sb.Append("\n[").Append(draft.Id).Append("] ").Append(WordsOf(draft.Rule.Name, call, stats)).Append(" · ").Append(draft.Rule.Severity.ToString().ToLowerInvariant())
              .Append(" · saved ").Append(At(draft.SavedAt)).Append('\n');
            if (RuleView.Of(draft.Asked, call, store.Vault, stats, isOwn: true) is { } view) Define(sb, view);
            else sb.Append("  (not shown: it is over what this profile does not read any more)\n");
            sb.Append("  why: ").Append(WordsOf(draft.Why, call, stats)).Append('\n');
            if (shown + draftsShown > 0 && sb.Length > call.BudgetChars) { sb.Length = start; break; }
            draftsShown++;
        }

        bool   whole = shown == rules.Count && draftsShown == drafts.Count;
        string head  = only is not null ? "" : rules.Count == 0 ? (firing ? "No rule is firing.\n" : "There are no rules.\n")
            : $"{rules.Count} {(rules.Count == 1 ? "rule" : "rules")}{(firing ? " firing" : $", {rules.Count(one => IsFiring(one.View.Rule, one.State))} firing")}\n";
        if (only is null) head += Leaves(call);
        if (!whole) head += $"note: the answer reached its size budget after {shown} rules and {draftsShown} drafts, those that fire first. Ask for one by its id with 'rule'.\n";
        return new ToolResult { Text = head + sb, Events = shown + draftsShown, Stats = stats, Status = whole ? ToolResult.Ok : ToolResult.Trimmed };
    }

    /// <summary>
    /// What the last check found, of the rules that were checked since they were last saved. Until then the state is that of the
    /// rule as it was: of another filter it may be, another service, or keys that the rules hide and the new ones are not.
    /// </summary>
    private Dictionary<string, AlertStateSnapshot> States() =>
        _evaluator!.GetStates().Where(state => _rules!.SavedAt(state.RuleId) is { } saved && state.EvaluatedAt >= saved)
                   .ToDictionary(static state => state.RuleId, StringComparer.Ordinal);

    private static bool IsFiring(AlertRule rule, AlertStateSnapshot? state) => rule.Enabled && state?.State == AlertState.Firing;

    /// <summary>When a firing rule was last sent, as the rule it is now: one that goes on firing when it is changed was sent before as the rule it was.</summary>
    private DateTimeOffset? LastSent(AlertStateSnapshot state) =>
        state is { State: AlertState.Firing, LastFiredAt: { } fired } && fired >= _rules!.SavedAt(state.RuleId) ? fired : null;

    private static void Define(StringBuilder sb, RuleView view) =>
        sb.Append("  ").Append(EventTable.OneLine(view.Reads, KeptQuery.MaxChars + 100)).Append('\n')
          .Append("  ").Append(view.Measure).Append('\n')
          .Append("  fires when: ").Append(view.Condition).Append('\n');

    private void Describe(
        StringBuilder sb, RuleView view, AlertStateSnapshot? state, IEnumerable<AlertSilence> silences, ToolCall call, MaskStats stats, int groups)
    {
        var rule = view.Rule;
        sb.Append("\n[").Append(rule.Id).Append("] ").Append(EventTable.OneLine(view.Name, 200)).Append(" · ").Append(rule.Severity.ToString().ToLowerInvariant())
          .Append(" · ").Append(!rule.Enabled ? "off" : state?.State switch
          {
              AlertState.Firing => "FIRING", AlertState.Pending => "past the threshold, not yet for long enough", AlertState.NoData => "no data",
              null => "not checked since it was last saved", _ => "ok",
          }).Append('\n');
        Define(sb, view);

        if (rule.Enabled && state is not null)
        {
            sb.Append("  now: ");
            sb.Append(view.Number(state.LastValue)).Append(" at ").Append(At(state.EvaluatedAt));
            if (LastSent(state) is { } sent) sb.Append(" · last sent ").Append(At(sent));
            if (state.AckedAt is not null) sb.Append(" · acknowledged");
            // The words of a fault tell of a value it met, and those of the server of the server.
            if (state.Skipped is { } skip) sb.Append(" · the checks have passed it by since ").Append(At(skip.Since)).Append(" (").Append(skip.Reason).Append(')');
            else if (state.Error is not null) sb.Append(" · it is not sent: something is wrong with the rule, and the Alerts page says what");
            sb.Append('\n');

            if (state.Groups is { Count: > 0 } all)
            {
                sb.Append("  groups: ").Append(state.GroupsFiring).Append(" firing of ").Append(state.GroupsTotal).Append('\n');
                foreach (var (group, label) in view.Pick(all, groups, static group => group.Key, static group => group.Value ?? double.NaN,
                                                         static group => group.State switch { AlertState.Firing => 0, AlertState.Pending => 1, _ => 2 }))
                    sb.Append("    ").Append(label).Append("  ").Append(group.Value is { } value ? view.Number(value) : "no data")
                      .Append(group.State switch { AlertState.Firing => "  FIRING" + (group.FiringSince is { } since ? " since " + At(since) : ""), AlertState.Pending => "  past the threshold", _ => "" })
                      .Append(group.AckedAt is not null ? ", acknowledged" : "").Append('\n');
                if (all.Count > groups) sb.Append("    … ").Append(all.Count - groups).Append(" more\n");
            }
        }

        foreach (var silence in silences)
        {
            sb.Append("  silenced until ").Append(At(silence.Until));
            if (silence.GroupId is { } id) sb.Append(" for ").Append(LabelOf(view, state, id));
            if (!string.IsNullOrWhiteSpace(silence.Reason)) sb.Append(": ").Append(WordsOf(silence.Reason, call, stats));
            sb.Append('\n');
        }
        var kinds = rule.Channels.GroupBy(static channel => channel.Type).Select(static kind => kind.Count() == 1 ? kind.Key : $"{kind.Key} ×{kind.Count()}").ToList();
        sb.Append("  sent by: ").Append(kinds.Count == 0 ? "nothing: it fires on the Alerts page only" : string.Join(", ", kinds)).Append('\n');
    }

    /// <summary>The label of a group the rule tracks. One it does not is known by its text alone, and not by the parts of its key, which the rules are for.</summary>
    private static string LabelOf(RuleView view, AlertStateSnapshot? state, string id) =>
        state?.Groups?.FirstOrDefault(group => group.Id == id) is { } tracked ? view.Group(tracked.Key) : "a group it no longer tracks";

    // ── alerts_history ────────────────────────────────────────────────────────

    private ToolResult History(ToolCall call)
    {
        if (!TimeWindow.TryResolve(call.Str("from"), call.Str("to"), call.Now, call.MaxWindow, TimeSpan.FromDays(1), out var from, out var to, out string? note, out string? error))
            return ToolResult.Refused(RefusalKind.Input, error!);
        int     limit = Math.Clamp(call.Int("limit") ?? 50, 1, call.MaxEvents);
        string? only  = call.Str("rule");
        var     stats = new MaskStats();

        var states = States();
        var views  = new Dictionary<string, RuleView?>(StringComparer.Ordinal);
        RuleView? ViewOf(string id)
        {
            if (!views.TryGetValue(id, out var view))
                views[id] = view = _rules!.GetById(id) is { } rule ? RuleView.Of(rule, call, store.Vault, stats) : null;
            return view;
        }
        if (only is not null && ViewOf(only) is null)
            return ToolResult.Refused(RefusalKind.Input, $"There is no rule with the id '{EventTable.OneLine(only, 40)}' among those this profile reads. {BuiltInTools.AlertsList} lists them.");

        var  sb    = new StringBuilder();
        int  shown = 0;
        bool more  = false;
        foreach (var entry in _evaluator!.GetHistory(int.MaxValue))
        {
            if (entry.At < from || entry.At > to || only is not null && entry.RuleId != only || ViewOf(entry.RuleId) is not { } view) continue;
            // Before it was last saved the rule may have been another, over what this profile does not read.
            bool isOfAnother = _rules!.SavedAt(entry.RuleId) is not { } saved || entry.At < saved;
            if (isOfAnother && call.Profile.Services.Count > 0) continue;
            if (shown == limit || shown > 0 && sb.Length > call.BudgetChars) { more = true; break; }

            sb.Append(At(entry.At)).Append("  ").Append(entry.State == AlertState.Firing ? "FIRED   " : "resolved").Append("  [").Append(entry.RuleId).Append("] ")
              .Append(EventTable.OneLine(view.Name, 120));
            if (entry.GroupId is { } group) sb.Append(" · ").Append(LabelOf(view, states.GetValueOrDefault(entry.RuleId), group));
            if (isOfAnother) sb.Append("  (before the rule was last changed)");
            else if (entry.State == AlertState.Firing) sb.Append("  ").Append(view.Number(entry.Value)).Append(", threshold ").Append(view.Threshold(entry.Threshold));
            sb.Append('\n');
            shown++;
        }

        string head = $"{shown} {(shown == 1 ? "entry" : "entries")} · {At(from)} … {At(to)} · newest first\n";
        if (note is not null) head += $"note: {note}\n";
        head += Leaves(call).Replace("listed", "in this answer", StringComparison.Ordinal);
        if (call.Profile.Services.Count > 0) head += "note: a rule's entries begin where it was last changed.\n";
        if (more) head += "note: there are more, older ones. Ask with an earlier 'to'.\n";
        return new ToolResult { Text = head + "\n" + sb, Events = shown, Stats = stats, Status = more ? ToolResult.Trimmed : ToolResult.Ok };
    }

    // ── alerts_preview ────────────────────────────────────────────────────────

    private async Task<ToolResult> PreviewAsync(ToolCall call, CancellationToken ct)
    {
        if (KeptRule.Read(call, store.Vault, "preview", "preview", metrics, out var refusal) is not { } kept) return refusal!;
        TimeSpan? range = null;
        if (call.Str("range") is { } asked)
        {
            if (!KeptRule.TryParseSpan(asked, out var span) || span < kept.Rule.Window || span > TimeSpan.FromDays(7))
                return Refuse("range: how far back to try the rule: between its window and 7d, written as 6h or 1d.");
            if (span > call.MaxWindow) return Refuse($"range: this profile reads at most {RuleView.Span(call.MaxWindow)} at once.");
            range = span;
        }

        var stats   = new MaskStats();
        var view    = RuleView.Of(kept.Asked, call, store.Vault, stats, isOwn: true)!;
        var reading = await _evaluator!.PreviewReadingAsync(kept.Rule, ct, kept.Admits).ConfigureAwait(false);
        if (reading.Availability != QueryAvailability.Available)
            return ToolResult.Refused(RefusalKind.Unavailable, $"What the rule reads cannot be read now: its store is {reading.Availability.ToString().ToLowerInvariant()}. Try again later.", call.Str("filter"));
        if (reading.Busy)      return ToolResult.Refused(RefusalKind.Limit, "Too many searches are running on the server. Try again in a moment.", call.Str("filter"));
        if (reading.OutOfTime) return Refuse("Reading the rule's spans took longer than a check may spend on one rule. A narrower filter or a shorter window reads fewer spans.");
        if (reading.Error is { } failed) return Refuse("The rule could not be read: " + FilterMask.Text(failed, call.Policy, stats));

        var  rule = kept.Rule;
        bool Past(double value) => double.IsFinite(value) && rule.EffectiveComparator switch
        {
            AlertComparator.GreaterThan => value > rule.EffectiveThreshold, AlertComparator.LessThan => value < rule.EffectiveThreshold,
            AlertComparator.LessOrEqual => value <= rule.EffectiveThreshold, _ => value >= rule.EffectiveThreshold,
        };

        double value = AlertEvaluator.RuleValue(rule, reading);
        var    sb    = new StringBuilder();
        sb.Append("Nothing was saved.\n");
        Define(sb, view);
        sb.Append("\nnow: ").Append(view.Number(value)).Append(Past(value) ? " — past the threshold" : double.IsNaN(value) ? " — no verdict" : " — not past the threshold").Append('\n');
        if (reading.Partial) sb.Append("note: PARTIAL — ").Append(reading.PartialReason is { } part ? FilterMask.Text(part, call.Policy, stats) : "the read stopped early").Append(".\n");
        LogTools.AppendLeftOut(sb, kept.LeftOut);
        stats.Merge(kept.LeftOut);
        if (rule.ReadsGroups && rule.GroupBy is { Length: > 0 })
        {
            var acted = reading.Values.Select(group => (group.Group.Parts, Value: AlertEvaluator.GroupCheckValue(rule, reading, group.Value))).ToList();
            sb.Append("groups: ").Append(acted.Count(one => Past(one.Value))).Append(" past the threshold of ").Append(reading.GroupsFound).Append('\n');
            foreach (var (group, label) in view.Pick(acted, AlertRule.DefaultMaxGroups, static one => one.Parts, static one => one.Value))
                sb.Append("  ").Append(label).Append("  ").Append(view.Number(group.Value)).Append(Past(group.Value) ? "  past" : "").Append('\n');
        }

        bool whole  = !reading.Partial;
        int  values = 1 + (rule.ReadsGroups ? Math.Min(reading.Values.Count, AlertRule.DefaultMaxGroups) : 0);
        if (range is { } back)
        {
            // The time of the call is the history's too, and is half gone: what was read by its end is answered.
            var past = await _evaluator.BacktestAsync(rule, back, call.Gone, kept.Admits, budget: ct).ConfigureAwait(false);
            sb.Append("\nover the last ").Append(RuleView.Span(back)).Append(": ");
            if (past.Error is not null || past.Busy || past.Availability != QueryAvailability.Available || past.Points.Count == 0)
            {
                whole = false;
                sb.Append("could not be read").Append(past.Busy ? ": the server is busy, try again in a moment"
                    : (past.Error ?? past.PartialReason) is { } why ? ": " + FilterMask.Text(why, call.Policy, stats) : "").Append(".\n");
            }
            else
            {
                whole &= !past.Partial;
                sb.Append("it would have fired ").Append(past.Firings).Append(past.Firings == 1 ? " time" : " times").Append(", for ").Append(AlertReading.Duration(past.FiringTime)).Append(" in all");
                if (past is { Median: { } median, P95: { } p95, Peak: { } peak })
                    sb.Append(" · median ").Append(view.Number(median)).Append(", p95 ").Append(view.Number(p95)).Append(", peak ").Append(view.Number(peak));
                sb.Append('\n');
                if (past.Partial) sb.Append("note: PARTIAL — ").Append(AlertReading.Duration(past.Covered)).Append(" of it were read").Append(past.PartialReason is { } cut ? ": " + FilterMask.Text(cut, call.Policy, stats) : "").Append(".\n");
                sb.Append("value every ").Append(AlertReading.Duration(past.Step)).Append(", oldest first:\n");
                string? day = null;
                values += past.Points.Count;
                foreach (var point in past.Points)
                {
                    string date = point.At.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (date != day) { sb.Append(day is null ? "" : "\n").Append(date); day = date; }
                    sb.Append("  ").Append(point.At.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture)).Append('=').Append(point.Value is { } one ? view.Number(one) : "-");
                }
                sb.Append('\n');
            }
        }
        if (kept.Narrowed) sb.Append("\nIt was limited to what this profile reads: ").Append(ServiceScope.Names(call.Profile)).Append(".\n");
        return new ToolResult
        {
            Text = sb.ToString(), Stats = stats, Filter = call.Str("filter"), Events = values,
            Status = call.TimedOut() ? ToolResult.TimedOut : whole ? ToolResult.Ok : ToolResult.Trimmed,
        };

        ToolResult Refuse(string why) => ToolResult.Refused(RefusalKind.Input, why, call.Str("filter"));
    }

    // ── alerts_create ─────────────────────────────────────────────────────────

    private ToolResult Create(ToolCall call)
    {
        string? filter = call.Str("filter");
        if (SavedQueryTools.ReadName(call.Str("name"), "name", "rule", MaxName, out string name) is { } badName) return ToolResult.Refused(RefusalKind.Input, badName, filter);
        if (SavedQueryTools.ReadName(call.Str("why"), "why", "rule", MaxWhy, out string why) is { } badWhy) return ToolResult.Refused(RefusalKind.Input, badWhy, filter);

        string? replaces = call.Str("draft");
        string  id       = replaces ?? Guid.NewGuid().ToString("N")[..8];
        if (KeptRule.Read(call, store.Vault, id, name, metrics, out var refusal) is not { } kept)
            return refusal!;

        switch (_drafts!.Save(call.Profile.Id, call.Profile.Name, kept.Rule, kept.Asked, why, replaces is not null, call.Now))
        {
            case AlertDraftStore.Outcome.TooMany:
                return ToolResult.Refused(RefusalKind.Limit,
                    $"The rule was not saved: {AlertDraftStore.MaxPerProfile} drafts of this profile wait for an admin, the most that may. Replace one of them with 'draft' ({BuiltInTools.AlertsList} lists them), " +
                    "or ask the person to have an admin look through them on the Alerts page.", filter);
            case AlertDraftStore.Outcome.Gone:
                return ToolResult.Refused(RefusalKind.Input,
                    $"draft: no draft of this profile waits under the id '{EventTable.OneLine(replaces!, 40)}': it may have been approved or rejected. Leave 'draft' out to propose a new rule.", filter);
            case var outcome:
                var sb = new StringBuilder(300);
                sb.Append(outcome == AlertDraftStore.Outcome.Replaced ? "Written anew, the draft “" : "Saved as a draft: “").Append(name).Append("” [").Append(id)
                  .Append("]. Nothing is checked or sent yet: an admin finds it on the Alerts page, chooses where it is sent and approves it, or rejects it.");
                if (kept.Narrowed) sb.Append(" It was limited to what this profile reads: ").Append(ServiceScope.Names(call.Profile)).Append('.');
                return new ToolResult { Text = sb.ToString(), Filter = filter, Events = 1, Saved = $"draft “{name}”" };
        }
    }
}
