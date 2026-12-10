using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Alerts;
using LogLevel = Ameto.Core.LogLevel;

namespace Ameto.Integration.Tests;

/// <summary>
/// An operator forgets one group of a rule split by groups (#202): the group leaves the rule at
/// once, its row is kept, marked, and a firing one's close — "group forgotten by …" — goes with the
/// rule's next check that reads its window, which knows whether the group is back.
/// </summary>
public sealed partial class AlertSmartRuleTests
{
    private const string ForgotNote = "group forgotten by aigerim";

    /// <summary>The id of a rule's group as <paramref name="ev"/> shows it, by its label.</summary>
    private static string IdOf(AlertEvaluator ev, AlertRule rule, string label) =>
        GroupsNow(ev, rule).Single(g => g.Label == label).Id;

    /// <summary>The groups <paramref name="ev"/> shows for a rule now; none when it tracks none.</summary>
    private static IReadOnlyList<AlertGroupStateSnapshot> GroupsNow(AlertEvaluator ev, AlertRule rule) =>
        ev.GetStates().Single(s => s.RuleId == rule.Id).Groups ?? [];

    /// <summary>A rule's row of one group as it is on disk, its mark too; null when there is none.</summary>
    private AlertGroupStateRow? RowOf(AlertRule rule, string groupId) =>
        _persist.LoadGroupStates().Where(r => r.RuleId == rule.Id && r.Row.GroupId == groupId).Select(r => r.Row).SingleOrDefault();

    /// <summary>
    /// A firing group forgotten: nothing is sent and nothing recorded at the forget — the rule no
    /// longer shows the group, and its row is kept, marked — and the rule's next check, the group
    /// gone from its window, closes it: "group forgotten by aigerim", in the history and at the
    /// receivers, through a silence of the rule, of the group, and a maintenance window, as nothing
    /// after it would close what the group opened. The row goes with that check's write.
    /// </summary>
    [Theory]
    [InlineData("none")]
    [InlineData("rule")]
    [InlineData("group")]
    [InlineData("maintenance")]
    public async Task A_forgotten_groups_close_goes_with_the_rules_next_check_through_a_silence(string mute)
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("forget", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // payments fires: announced
        string id = IdOf(_evaluator, rule, "payments");
        if (mute != "none") Mute(rule, mute, id);
        _sent.Clear();

        Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, id, "aigerim"));

        Assert.Empty(GroupsNow(_evaluator, rule));
        Assert.Empty(_sent);
        Assert.DoesNotContain(_evaluator.GetHistory(), h => h.RuleId == rule.Id && h.State == AlertState.Ok);
        Assert.Equal("aigerim", RowOf(rule, id)?.ForgottenBy);

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));   // the errors are over: payments is not back

        var closed = Assert.Single(_sent);
        Assert.Equal(AlertState.Ok, closed.State);
        var g = Assert.Single(closed.Groups);
        Assert.Equal((id, "payments", 5d, ForgotNote), (g.Id, g.Label, g.Value, g.Note));
        var entry = Assert.Single(_evaluator.GetHistory(), h => h.RuleId == rule.Id && h.State == AlertState.Ok);
        Assert.Equal(("payments", ForgotNote), (entry.Group, entry.Note));
        Assert.Null(RowOf(rule, id));
        Assert.Empty(GroupsNow(_evaluator, rule));
    }

    /// <summary>
    /// A firing group forgotten that the rule's next check takes again under the same id — its key
    /// still in the window. Taken again pending or firing, its incident goes on at the receivers:
    /// under a silence of the rule or of the group, or a maintenance window, the close keeps to it
    /// with what the check decided for the group, and nothing is sent — the incident stays open, as
    /// the group is — and once the silence is over the group's own resolve closes it; one taken
    /// again pending that goes back to normal before it fires sends nothing (#204). Taken again
    /// quiet, the close goes through. With no silence the close goes, then the new trigger. The same
    /// after a restart between the forget and the check: the close waits in the row's mark. The
    /// group's row is its own again, the mark gone.
    /// </summary>
    [Theory]
    [MemberData(nameof(ForgottenBackCases))]
    public async Task A_forgotten_group_back_at_the_next_check_keeps_its_incident_under_a_silence(string mute, bool restart, string taken)
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("forget-back", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // payments fires: announced
        string id = IdOf(_evaluator, rule, "payments");
        if (mute != "none") Mute(rule, mute, id);   // kept on disk
        _sent.Clear();

        Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, id, "aigerim"));
        // Still in the window: taken again firing, pending (For), or quiet (a threshold above it).
        if (taken != "firing")
            Save(SplitRule("forget-back", taken == "quiet" ? 10 : 3, b =>
            {
                if (taken == "pending") b.For = TimeSpan.FromMinutes(5);
            }));
        var ev = restart ? Restart() : _evaluator;
        await ev.EvaluateOnceAsync(_t0.AddMinutes(2));

        var again = Assert.Single(GroupsNow(ev, rule));
        Assert.Equal((id, taken switch { "firing" => AlertState.Firing, "pending" => AlertState.Pending, _ => AlertState.Ok }),
                     (again.Id, again.State));
        Assert.Contains(ev.GetHistory(), h => h.RuleId == rule.Id && h.State == AlertState.Ok && h.Note == ForgotNote);   // heard or not
        (AlertState, string?)[] heard = (mute, taken) switch
        {
            ("none", "firing") => [(AlertState.Ok, ForgotNote), (AlertState.Firing, null)],
            ("none", _) or (_, "quiet") => [(AlertState.Ok, ForgotNote)],
            _ => [],
        };
        Assert.Equal(heard, _sent.Select(e => (e.State, Assert.Single(e.Groups).Note)));
        Assert.Null(RowOf(rule, id)!.ForgottenBy);

        _sent.Clear();
        Unmute(ev, mute);
        await ev.EvaluateOnceAsync(_t0.AddMinutes(7));   // the errors are over
        if (taken == "firing")
        {
            var resolved = Assert.Single(_sent);   // the group's own resolve closes the incident that went on
            Assert.Equal((AlertState.Ok, "payments", (string?)null), (resolved.State, Assert.Single(resolved.Groups).Label, resolved.Groups[0].Note));
        }
        else Assert.Empty(_sent);   // pending: never fired, it sends nothing; quiet: closed by the forget already
    }

    public static TheoryData<string, bool, string> ForgottenBackCases()
    {
        var data = new TheoryData<string, bool, string>();
        foreach (var mute in new[] { "none", "rule", "group", "maintenance" })
            foreach (bool restart in new[] { false, true })
                foreach (var taken in new[] { "firing", "pending", "quiet" })
                    data.Add(mute, restart, taken);
        return data;
    }

    /// <summary>
    /// A pending or quiet group forgotten has nothing open at the receivers: nothing is queued for it,
    /// and nothing is sent or recorded, at the next check or after a restart. Its row is marked with
    /// its state, a restart does not take the group back, and the next check deletes the row.
    /// </summary>
    [Theory]
    [InlineData("pending", false)]
    [InlineData("pending", true)]
    [InlineData("quiet", false)]
    [InlineData("quiet", true)]
    public async Task A_forgotten_pending_or_quiet_group_sends_nothing_and_does_not_come_back(string state, bool restart)
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("forget-quiet", state == "quiet" ? 10 : 3, b =>
        {
            if (state == "pending") b.For = TimeSpan.FromMinutes(10);
        }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        var before = GroupsOf(StateOf(rule))["payments"];
        Assert.Equal(state == "quiet" ? AlertState.Ok : AlertState.Pending, before.State);
        _sent.Clear();

        Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, before.Id, "aigerim"));
        var row = RowOf(rule, before.Id)!;
        Assert.Equal((before.State, "aigerim"), (row.State, row.ForgottenBy));

        var ev = restart ? Restart() : _evaluator;
        Assert.Empty(GroupsNow(ev, rule));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(7));   // the errors are over: payments is not back

        Assert.Empty(_sent);
        Assert.DoesNotContain(ev.GetHistory(), h => h.RuleId == rule.Id);
        Assert.Null(RowOf(rule, before.Id));
        Assert.Empty(GroupsNow(ev, rule));
    }

    /// <summary>
    /// The close the next check sends is the group's last state as it was forgotten — its key, label
    /// and last value: 7, read after it fired at 5 — and so it is after a restart, from the row the
    /// forget marked, which keeps the group's state as the rule held it, its start of firing too.
    /// With no login known the note is "group forgotten".
    /// </summary>
    [Theory]
    [InlineData(false, "aigerim")]
    [InlineData(true, "aigerim")]
    [InlineData(false, null)]
    [InlineData(true, null)]
    public async Task The_close_of_a_forgotten_group_carries_its_last_state_after_a_restart_too(bool restart, string? by)
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("forget-last", 3, b => b.GroupBy = ["@service", "@l"]));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires at 5
        Write(_t0.AddMinutes(1.5), "payments", 2);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // still firing, at 7
        var last = Assert.Single(GroupsNow(_evaluator, rule));
        Assert.Equal((AlertState.Firing, 7d, _t0.AddMinutes(1)), (last.State, last.Value!.Value, last.FiringSince!.Value));
        Assert.Equal(2, last.Key.Count);
        _sent.Clear();

        Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, last.Id, by));
        var row = RowOf(rule, last.Id)!;
        Assert.Equal((AlertState.Firing, 7d, last.FiringSince, by ?? ""), (row.State, row.LastValue, row.FiringSince, row.ForgottenBy));
        Assert.Equal(last.Key, row.Key);

        var ev = restart ? Restart() : _evaluator;
        await ev.EvaluateOnceAsync(_t0.AddMinutes(8));   // the window holds none of it

        var closed = Assert.Single(Assert.Single(_sent).Groups);
        Assert.Equal((last.Id, last.Label, 7d, by is null ? "group forgotten" : "group forgotten by " + by),
                     (closed.Id, closed.Label, closed.Value, closed.Note));
        Assert.Equal(last.Key, closed.Key);
    }

    /// <summary>
    /// PagerDuty keys an incident by the rule's and the group's id: the close of a forgotten group
    /// resolves the incident its trigger opened, under the same key, through a silence of the rule —
    /// the retired service of #202, silenced while it fired.
    /// </summary>
    [Fact]
    public async Task A_forgotten_groups_close_resolves_its_pagerduty_incident()
    {
        var pd = new PagerDutyWire();
        var ev = NewEvaluator(dispatcher: new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, pd));
        _more.Add(ev);
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("pd-forget", 3, b => b.Channels = [new PagerDutyChannel { RoutingKey = "routing" }]));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: the incident opened
        await Until(() => pd.Got.Count == 1, "the trigger");
        string id = IdOf(ev, rule, "payments");
        ev.AddSilence(new AlertSilence { Id = "s-pd", RuleId = rule.Id, Until = DateTimeOffset.UtcNow.AddHours(1) });

        Assert.Equal(AlertForgetResult.Forgotten, ev.ForgetGroup(rule.Id, id, "aigerim"));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(7));
        await Until(() => pd.Got.Count == 2, "the resolve");

        Assert.Equal(new[] { ("trigger", $"ameto-pd-forget-{id}"), ("resolve", $"ameto-pd-forget-{id}") }, pd.Got.ToArray());
    }

    /// <summary>PagerDuty's events API as the dispatcher reaches it: each event's action and key, in the order they came.</summary>
    private sealed class PagerDutyWire : HttpMessageHandler
    {
        public readonly ConcurrentQueue<(string Action, string Key)> Got = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            Got.Enqueue((body.GetProperty("event_action").GetString()!, body.GetProperty("dedup_key").GetString()!));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    /// <summary>
    /// The history keeps why a close an operator's act made happened — the group forgotten, the rule
    /// changed, disabled or deleted — and a restart reads it back from the store; a close a check
    /// decided keeps none.
    /// </summary>
    [Theory]
    [InlineData("forget", ForgotNote)]
    [InlineData("edit", "rule changed")]
    [InlineData("disable", "rule disabled")]
    [InlineData("delete", "rule deleted")]
    [InlineData("check", null)]
    public async Task The_history_keeps_the_note_of_a_close_an_operators_act_made(string act, string? note)
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("noted", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        switch (act)
        {
            case "forget":  Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, IdOf(_evaluator, rule, "payments"), "aigerim")); break;
            case "edit":    Save(SplitRule("noted", 3, b => b.Filter = Elsewhere)); break;
            case "disable": Save(SplitRule("noted", 3, b => b.Enabled = false)); break;
            case "delete":  Assert.True(_store.Delete(rule.Id)); break;
        }
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(act is "check" or "forget" ? 7 : 2));

        var closed = Assert.Single(_evaluator.GetHistory(), h => h.RuleId == rule.Id && h.State == AlertState.Ok);
        Assert.Equal(("payments", note), (closed.Group, closed.Note));
        var read = Assert.Single(Restart().GetHistory(), h => h.RuleId == rule.Id && h.State == AlertState.Ok);
        Assert.Equal(("payments", note), (read.Group, read.Note));
    }

    /// <summary>
    /// A rule not split keeps the note of its own close in the history too: disabled, deleted, or
    /// split now — the state it had as a whole closed "rule changed".
    /// </summary>
    [Theory]
    [InlineData("disable", "rule disabled")]
    [InlineData("delete", "rule deleted")]
    [InlineData("split", "rule changed")]
    public async Task The_history_keeps_the_note_of_a_rules_own_close(string act, string note)
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("noted-whole", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires as a whole
        switch (act)
        {
            case "disable": Save(WholeRule("noted-whole", 3, b => b.Enabled = false)); break;
            case "delete":  Assert.True(_store.Delete(rule.Id)); break;
            case "split":   Save(SplitRule("noted-whole", 3)); break;
        }
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));

        var closed = Assert.Single(_evaluator.GetHistory(), h => h.RuleId == rule.Id && h.Group is null && h.State == AlertState.Ok);
        Assert.Equal(note, closed.Note);
    }

    /// <summary>
    /// A close a check decided keeps no note in the history: its own — a group gone, "no data since
    /// …" — is said at the receivers, as before.
    /// </summary>
    [Fact]
    public async Task The_history_keeps_no_note_of_a_close_a_check_decided()
    {
        Write(_t0, "payments", LogLevel.Information, 900);
        var rule = Save(SplitRule("gone", 500, b =>
        {
            b.Filter = null;
            b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Max, Property = "Elapsed" };
            b.Comparator = AlertComparator.GreaterThan;
        }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        _sent.Clear();
        for (int m = 2; m <= 30 && _sent.IsEmpty; m++)
            await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(m));   // until it is gone

        Assert.StartsWith("no data since", Assert.Single(Assert.Single(_sent).Groups).Note);
        var entry = Assert.Single(_evaluator.GetHistory(), h => h.RuleId == rule.Id && h.State == AlertState.Ok);
        Assert.Null(entry.Note);
    }

    /// <summary>
    /// The case #202 is for: a dead-man's switch by service — count &lt; 1 — whose retired service
    /// fires for good and holds one of the rule's places, so a service seen since is not tracked.
    /// Forgotten, it frees its place: the next check takes the service that did not fit.
    /// </summary>
    [Fact]
    public async Task A_forgotten_group_frees_its_place_for_a_group_that_did_not_fit()
    {
        Write(_t0, "retired", 2);
        Write(_t0.AddMinutes(4), "orders", 2);
        Write(_t0.AddMinutes(7.5), "orders", 2);
        var rule = Save(SplitRule("dead-man", 1, b =>
        {
            b.Comparator = AlertComparator.LessThan;
            b.MaxGroups  = 1;
        }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // retired: seen, Ok
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));   // retired: none in the window, fires; orders: no place
        var s = StateOf(rule);
        var retired = Assert.Single(s.Groups!);
        Assert.Equal(("retired", AlertState.Firing, 1), (retired.Label, retired.State, s.GroupsNotTracked));

        Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, retired.Id, "aigerim"));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(8));

        s = StateOf(rule);
        var orders = Assert.Single(s.Groups!);
        Assert.Equal(("orders", AlertState.Ok, 0), (orders.Label, orders.State, s.GroupsNotTracked));
    }

    /// <summary>
    /// A group forgotten and back in the data is a new group: tracked from the check that sees it,
    /// its start of firing that check's, and not acknowledged — its acknowledgement went with it.
    /// </summary>
    [Fact]
    public async Task A_forgotten_group_back_in_the_data_is_tracked_as_a_new_group()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("forget-new", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        var first = GroupsOf(StateOf(rule))["payments"];
        Assert.True(_evaluator.Acknowledge(rule.Id, "ops", first.Id));
        Assert.Equal(_t0.AddMinutes(1), first.FiringSince);

        Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, first.Id, "aigerim"));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // still in the window

        var again = GroupsOf(StateOf(rule))["payments"];
        Assert.Equal((first.Id, AlertState.Firing, (DateTimeOffset?)_t0.AddMinutes(2), (string?)null, (DateTimeOffset?)null),
                     (again.Id, again.State, again.FiringSince, again.AckedBy, again.AckedAt));
        var row = RowOf(rule, first.Id)!;
        Assert.Equal(((string?)null, (string?)null, (DateTimeOffset?)_t0.AddMinutes(2)), (row.AckedBy, row.ForgottenBy, row.FiringSince));
    }

    /// <summary>
    /// What the rule does not track is not forgotten: no such rule, a rule not split by groups, no
    /// such group, a group forgotten already.
    /// </summary>
    [Fact]
    public async Task Forgetting_what_the_rule_does_not_track_answers_so()
    {
        Write(_t0, "payments", 5);
        var split = Save(SplitRule("forget-what", 3));
        var whole = Save(WholeRule("forget-whole", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        string id = IdOf(_evaluator, split, "payments");

        Assert.Equal(AlertForgetResult.NotTracked, _evaluator.ForgetGroup("no-such-rule", id, "aigerim"));
        Assert.Equal(AlertForgetResult.NotTracked, _evaluator.ForgetGroup(whole.Id, id, "aigerim"));
        Assert.Equal(AlertForgetResult.NotTracked, _evaluator.ForgetGroup(split.Id, "0123456789abcdef", "aigerim"));
        Assert.Equal(AlertForgetResult.Forgotten,  _evaluator.ForgetGroup(split.Id, id, "aigerim"));
        Assert.Equal(AlertForgetResult.NotTracked, _evaluator.ForgetGroup(split.Id, id, "aigerim"));
    }

    /// <summary>
    /// A forget that found the rule's groups before a cycle dropped them — the rule disabled, its
    /// firing group closed "rule disabled" — and comes to write after the drop writes nothing: it
    /// answers that the rule does not track the group, and no row of the disabled rule comes back.
    /// </summary>
    [Fact]
    public async Task A_forget_that_comes_after_the_rules_groups_were_dropped_writes_nothing()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("forget-after-drop", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        string id = IdOf(_evaluator, rule, "payments");
        _sent.Clear();

        Save(SplitRule("forget-after-drop", 3, b => b.Enabled = false));
        _evaluator._onForgetGroupFoundForTest = _ =>
        {
            _evaluator._onForgetGroupFoundForTest = null;
            // The cycle runs on another thread and this one waits for it: it closes the groups and
            // deletes their rows before the forget takes the rule's writer's turn.
            Assert.True(Task.Run(() => _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2))).Wait(TimeSpan.FromSeconds(10)));
        };
        Assert.Equal(AlertForgetResult.NotTracked, _evaluator.ForgetGroup(rule.Id, id, "aigerim"));
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
        var closed = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, "rule disabled"), (closed.State, Assert.Single(closed.Groups).Note));
    }

    /// <summary>
    /// A forget made while a check writes the rule's rows waits for that write and goes after it: the
    /// group it takes is the one the check left — firing, its trigger sent by that check — its mark is
    /// not overwritten by the check's row, and its close goes with the next check, after the trigger.
    /// </summary>
    [Fact]
    public async Task A_forget_made_while_a_check_writes_goes_after_it()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("forget-in-check", 3, b => b.For = TimeSpan.FromMinutes(1)));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // Pending
        string id = IdOf(_evaluator, rule, "payments");

        Task<AlertForgetResult>? forget = null;
        Thread? forgetting = null;
        _evaluator._onForgetGroupFoundForTest = _ => Volatile.Write(ref forgetting, Thread.CurrentThread);
        _evaluator._onCheckRowsTakenForTest = _ =>
        {
            _evaluator._onCheckRowsTakenForTest = null;
            forget = Task.Run(() => _evaluator.ForgetGroup(rule.Id, id, "aigerim"));
            UntilParkedOrDone(forget, () => Volatile.Read(ref forgetting));   // one not held back marks the row now, before the check writes it
        };
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // Firing: its trigger, and the group forgotten after its write
        _evaluator._onForgetGroupFoundForTest = null;
        Assert.Equal(AlertForgetResult.Forgotten, await forget!.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(AlertState.Firing, Assert.Single(_sent).State);
        var row = RowOf(rule, id)!;
        Assert.Equal((AlertState.Firing, "aigerim"), (row.State, row.ForgottenBy));
        _sent.Clear();

        var restarted = Restart();   // the mark holds: the group is not taken back
        Assert.Empty(GroupsNow(restarted, rule));
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(8));
        var closed = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, ForgotNote), (closed.State, Assert.Single(closed.Groups).Note));
        Assert.Null(RowOf(rule, id));
    }

    /// <summary>
    /// A forget whose mark does not reach the row: the group is forgotten all the same, and the log
    /// says what a restart before the rule's next check does — takes the group back, with nothing
    /// sent for the forget; the group's own resolve closes it then. With no restart, the next check
    /// sends the close and deletes the row.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_forget_whose_mark_is_not_written_leaves_the_row_to_the_next_check(bool restart)
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("forget-unmarked", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        string id = IdOf(_evaluator, rule, "payments");
        _sent.Clear();

        RenameTable("alert_group_state", "alert_group_state_away");
        Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, id, "aigerim"));
        RenameTable("alert_group_state_away", "alert_group_state");
        Assert.Single(_log.Lines, l => l.Contains("forget-unmarked", StringComparison.Ordinal)
                                    && l.Contains("did not reach its row", StringComparison.Ordinal));
        Assert.Empty(GroupsNow(_evaluator, rule));
        Assert.Null(RowOf(rule, id)!.ForgottenBy);   // the row as the check wrote it

        if (restart)
        {
            var back = Restart();
            Assert.Equal(AlertState.Firing, Assert.Single(GroupsNow(back, rule)).State);   // taken back
            await back.EvaluateOnceAsync(_t0.AddMinutes(7));   // the errors are over: its own resolve
            Assert.Null(Assert.Single(Assert.Single(_sent).Groups).Note);
            return;
        }
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));
        Assert.Equal(ForgotNote, Assert.Single(Assert.Single(_sent).Groups).Note);
        Assert.Null(RowOf(rule, id));
    }

    /// <summary>
    /// The close of a forgotten group waits for a check that reads the rule's window: one that passes
    /// the rule by — no search slot, as when its store does not answer — sends nothing and records
    /// nothing, and the row stays marked; the first that reads it sends the close and records it.
    /// </summary>
    [Fact]
    public async Task A_forgotten_groups_close_waits_for_a_check_that_reads_the_window()
    {
        var gate = new CountingGate(grant: true);
        var ev = NewEvaluator(gate);
        _more.Add(ev);
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("forget-waits", 3));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        string id = IdOf(ev, rule, "payments");
        _sent.Clear();
        Assert.Equal(AlertForgetResult.Forgotten, ev.ForgetGroup(rule.Id, id, "aigerim"));

        gate.Grant = false;
        await ev.EvaluateOnceAsync(_t0.AddMinutes(7));   // passed by
        Assert.Equal(new AlertSkip("busy", _t0.AddMinutes(7)), ev.GetStates().Single(s => s.RuleId == rule.Id).Skipped);
        Assert.Empty(_sent);
        Assert.DoesNotContain(ev.GetHistory(), h => h.RuleId == rule.Id && h.State == AlertState.Ok);
        Assert.Equal("aigerim", RowOf(rule, id)?.ForgottenBy);

        gate.Grant = true;
        await ev.EvaluateOnceAsync(_t0.AddMinutes(8));
        Assert.Equal(ForgotNote, Assert.Single(Assert.Single(_sent).Groups).Note);
        Assert.Contains(ev.GetHistory(), h => h.RuleId == rule.Id && h.State == AlertState.Ok && h.Note == ForgotNote);
        Assert.Null(RowOf(rule, id));
    }

    /// <summary>
    /// A rule disabled, deleted or no longer split before the check that would send its forgotten
    /// group's close: the close of all its groups sends it, with its own note, beside the close of
    /// the group it still tracked, through a silence of the rule — no check is left to take the
    /// group again.
    /// </summary>
    [Theory]
    [InlineData("disable")]
    [InlineData("delete")]
    [InlineData("unsplit")]
    public async Task A_rule_closed_before_its_next_check_sends_its_forgotten_groups_close(string act)
    {
        Write(_t0, "payments", 5);
        Write(_t0, "orders", 4);
        var rule = Save(SplitRule("forget-closed", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // both fire
        Mute(rule, "rule");
        _sent.Clear();
        Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, IdOf(_evaluator, rule, "payments"), "aigerim"));

        switch (act)
        {
            case "disable": Save(SplitRule("forget-closed", 3, b => b.Enabled = false)); break;
            case "delete":  Assert.True(_store.Delete(rule.Id)); break;
            case "unsplit": Save(WholeRule("forget-closed", 3)); break;   // fires as a whole: muted
        }
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));

        string note = act switch { "disable" => "rule disabled", "delete" => "rule deleted", _ => "rule changed" };
        var closed = Assert.Single(_sent);
        Assert.Equal(AlertState.Ok, closed.State);
        Assert.Equal(new[] { ("orders", note), ("payments", ForgotNote) },
                     closed.Groups.Select(g => (g.Label, g.Note!)).OrderBy(g => g.Label, StringComparer.Ordinal));
        Assert.Contains(_evaluator.GetHistory(), h => h.RuleId == rule.Id && h.Group == "payments" && h.Note == ForgotNote);
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
    }

    /// <summary>
    /// A rule deleted while the server was down, a forgotten group's close not sent before the stop:
    /// the rule's channels are not known any more, so nothing is sent, and the log counts that
    /// group's incident among the ones the start found firing.
    /// </summary>
    [Fact]
    public async Task A_rule_deleted_while_down_counts_its_forgotten_groups_incident()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("forget-gone", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, IdOf(_evaluator, rule, "payments"), "aigerim"));
        Assert.True(_store.Delete(rule.Id));   // no check of this run sees it
        _sent.Clear();

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));

        Assert.Empty(_sent);
        Assert.Single(_log.Lines, l => l.Contains("Alert rule forget-gone is deleted, and 1 incident(s) of it were firing", StringComparison.Ordinal));
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
    }

    /// <summary>
    /// A check that fails after it took a forgotten group's close — in its own step, before it wrote
    /// anything, or after its write and before its history and its channels — leaves the close in the
    /// queue: it sent nothing and recorded nothing, and the next check sends the close and records it,
    /// once, with its note, through a silence of the rule.
    /// </summary>
    [Theory]
    [InlineData("taken")]
    [InlineData("written")]
    public async Task A_check_that_fails_after_taking_a_forgotten_groups_close_leaves_it_to_the_next(string where)
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("forget-failed", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        string id = IdOf(_evaluator, rule, "payments");
        Mute(rule, "rule");
        _sent.Clear();
        Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, id, "aigerim"));

        Action<string> fail = _ => throw new InvalidOperationException("a check that fails");
        if (where == "taken") _evaluator._onCheckClosesTakenForTest = fail;
        else                  _evaluator._onCheckRowsWrittenForTest = fail;
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));   // payments is not back: the check fails
        _evaluator._onCheckClosesTakenForTest = null;
        _evaluator._onCheckRowsWrittenForTest = null;

        Assert.Equal("failed", _evaluator.GetStates().Single(s => s.RuleId == rule.Id).Skipped?.Reason);
        Assert.Empty(_sent);
        Assert.DoesNotContain(_evaluator.GetHistory(), h => h.RuleId == rule.Id && h.State == AlertState.Ok);

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(8));

        var closed = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, id, ForgotNote), (closed.State, Assert.Single(closed.Groups).Id, closed.Groups[0].Note));
        Assert.Single(_evaluator.GetHistory(), h => h.RuleId == rule.Id && h.State == AlertState.Ok && h.Note == ForgotNote);
        Assert.Null(RowOf(rule, id));
    }

    /// <summary>
    /// A forgotten group the next check takes again, firing, forgotten again by an operator after that
    /// check's write and before its sends: the check sends the first close, then the group's new
    /// trigger, and leaves the second close — the same group's id, its own note — to the check after
    /// it, which sends it.
    /// </summary>
    [Fact]
    public async Task A_group_forgotten_again_while_its_first_close_is_sent_keeps_its_second()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("forget-twice", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        string id = IdOf(_evaluator, rule, "payments");
        _sent.Clear();
        Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, id, "aigerim"));

        _evaluator._onCheckRowsWrittenForTest = _ =>
        {
            _evaluator._onCheckRowsWrittenForTest = null;
            Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, id, "aidar"));   // taken again, firing
        };
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // still in the window
        Assert.Equal(new (AlertState, string?)[] { (AlertState.Ok, ForgotNote), (AlertState.Firing, null) },
                     _sent.Select(e => (e.State, Assert.Single(e.Groups).Note)));
        Assert.Empty(GroupsNow(_evaluator, rule));
        _sent.Clear();

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));   // not back

        var closed = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, id, "group forgotten by aidar"), (closed.State, Assert.Single(closed.Groups).Id, closed.Groups[0].Note));
        Assert.Null(RowOf(rule, id));
    }

    /// <summary>
    /// The close of a forgotten group sent by a check whose write did not go through — the row, still
    /// marked, not deleted — and the server restarted before a write that did: the row gives the close
    /// back, and the first check after the restart sends it again. A repeat, not a loss.
    /// </summary>
    [Fact]
    public async Task A_close_sent_by_a_check_whose_write_failed_goes_again_after_a_restart()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("forget-resent", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        string id = IdOf(_evaluator, rule, "payments");
        _sent.Clear();
        Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, id, "aigerim"));

        RenameTable("alert_group_state", "alert_group_state_away");
        try { await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7)); }   // sends the close; its write, the row's delete, fails
        finally { RenameTable("alert_group_state_away", "alert_group_state"); }
        Assert.Equal(ForgotNote, Assert.Single(Assert.Single(_sent).Groups).Note);
        Assert.Equal("aigerim", RowOf(rule, id)?.ForgottenBy);
        _sent.Clear();

        var restarted = Restart();
        Assert.Empty(GroupsNow(restarted, rule));
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(8));

        var again = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, id, ForgotNote), (again.State, Assert.Single(again.Groups).Id, again.Groups[0].Note));
        Assert.Null(RowOf(rule, id));
    }

    /// <summary>
    /// A rule edited between a forget and its next check, still split, its definition another: that
    /// check closes the groups the rule tracked — "rule changed" — and the forgotten group's close goes
    /// with them under its own note, through a silence of the rule.
    /// </summary>
    [Fact]
    public async Task A_rule_edited_after_a_forget_sends_the_forgotten_groups_close_with_its_own_note()
    {
        Write(_t0, "payments", 5);
        Write(_t0, "orders", 4);
        var rule = Save(SplitRule("forget-edit", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // both fire
        Mute(rule, "rule");
        _sent.Clear();
        Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, IdOf(_evaluator, rule, "payments"), "aigerim"));

        Save(SplitRule("forget-edit", 3, b => b.Filter = Elsewhere));   // still split, its definition another
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));

        var closed = Assert.Single(_sent);
        Assert.Equal(AlertState.Ok, closed.State);
        Assert.Equal(new[] { ("orders", "rule changed"), ("payments", ForgotNote) },
                     closed.Groups.Select(g => (g.Label, g.Note!)).OrderBy(g => g.Label, StringComparer.Ordinal));
        Assert.Contains(_evaluator.GetHistory(), h => h.RuleId == rule.Id && h.Group == "payments" && h.Note == ForgotNote);
        Assert.Empty(GroupsNow(_evaluator, rule));
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
    }

    /// <summary>
    /// A forgotten group still in the window when the rule has no place left for it — a group it had
    /// no room for, worse, took the freed one first: the check does not take it again, and its close
    /// goes through a silence of the rule, as nothing of it goes on.
    /// </summary>
    [Fact]
    public async Task A_forgotten_group_back_with_no_place_left_is_closed_through_a_silence()
    {
        Write(_t0, "payments", 5);
        Write(_t0.AddMinutes(1.5), "orders", 8);
        var rule = Save(SplitRule("forget-full", 3, b => b.MaxGroups = 1));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // payments fires: the rule's one place
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // orders, worse: no place for it
        var s = StateOf(rule);
        Assert.Equal(("payments", 1), (Assert.Single(s.Groups!).Label, s.GroupsNotTracked));
        string id = IdOf(_evaluator, rule, "payments");
        Mute(rule, "rule");
        _sent.Clear();

        Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, id, "aigerim"));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));   // both in the window: orders, the worse, takes the place

        s = StateOf(rule);
        var tracked = Assert.Single(s.Groups!);
        Assert.Equal(("orders", AlertState.Firing, 1), (tracked.Label, tracked.State, s.GroupsNotTracked));
        var closed = Assert.Single(_sent);   // orders' trigger is muted by the silence; payments' close goes through it
        Assert.Equal((AlertState.Ok, "payments", ForgotNote), (closed.State, Assert.Single(closed.Groups).Label, closed.Groups[0].Note));
        Assert.Null(RowOf(rule, id));
    }

    /// <summary>
    /// The mark's failure is said each time, as an acknowledgement's is — not once a minute, as a
    /// check's refused write is: a check of the rule that has just said its own failure does not hide
    /// the forgets' after it.
    /// </summary>
    [Fact]
    public async Task A_forget_whose_mark_is_not_written_says_so_after_a_checks_failure_too()
    {
        Write(_t0, "payments", 5);
        Write(_t0, "orders", 4);
        var rule = Save(SplitRule("forget-said", 3, b => b.For = TimeSpan.FromMinutes(10)));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // both pending: each check writes them
        string payments = IdOf(_evaluator, rule, "payments"), orders = IdOf(_evaluator, rule, "orders");

        RenameTable("alert_group_state", "alert_group_state_away");
        try
        {
            await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // its write fails: said, the rule's minute taken
            Assert.Single(_log.Lines, l => l.StartsWith("Alert rule forget-said: a check's write of its groups' rows did not go through", StringComparison.Ordinal));
            Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, payments, "aigerim"));
            Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, orders, null));
        }
        finally { RenameTable("alert_group_state_away", "alert_group_state"); }

        Assert.Equal(
            [
                $"Alert rule forget-said: the mark of group {payments}, forgotten by aigerim, did not reach its row. The group is "
              + "forgotten, and the rule's next check deletes the row and sends its close if it fired; a restart before then takes "
              + "the group back, with nothing sent",
                $"Alert rule forget-said: the mark of group {orders}, forgotten by an operator whose login is not known, did not "
              + "reach its row. The group is forgotten, and the rule's next check deletes the row and sends its close if it fired; "
              + "a restart before then takes the group back, with nothing sent",
            ],
            _log.Lines.Where(l => l.StartsWith("Alert rule forget-said: the mark of group ", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Each forget is said in the log, as Information: the rule, the group's id, who forgot it and the
    /// state it was in — for a firing one, that its close goes with the rule's next check; for a
    /// pending or quiet one, that nothing is sent, as it had nothing open.
    /// </summary>
    [Theory]
    [InlineData("firing", "aigerim")]
    [InlineData("pending", "aigerim")]
    [InlineData("quiet", "aigerim")]
    [InlineData("firing", null)]
    public async Task Each_forget_is_said_in_the_log_with_who_made_it(string state, string? by)
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("forget-told", state == "quiet" ? 10 : 3, b =>
        {
            if (state == "pending") b.For = TimeSpan.FromMinutes(10);
        }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        string id = IdOf(_evaluator, rule, "payments");

        Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, id, by));

        string who = by ?? "an operator whose login is not known";
        Assert.Equal(state switch
        {
            "firing"  => $"Alert rule forget-told: group {id} (Firing) was forgotten by {who}; its close goes with the rule's next check that reads its window",
            "pending" => $"Alert rule forget-told: group {id} (Pending) was forgotten by {who}; it had nothing open at the receivers, and nothing is sent for it",
            _         => $"Alert rule forget-told: group {id} (Ok) was forgotten by {who}; it had nothing open at the receivers, and nothing is sent for it",
        }, Assert.Single(_log.Infos, l => l.StartsWith("Alert rule forget-told:", StringComparison.Ordinal)));
    }
}
