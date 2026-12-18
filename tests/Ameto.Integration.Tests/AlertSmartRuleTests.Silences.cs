using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Alerts;

namespace Ameto.Integration.Tests;

/// <summary>
/// What goes through a silence (#204): the close of an incident a receiver has open — its trigger, a
/// re-send or an escalation was handed to a channel before the silence — and to the receivers that were
/// handed something of it; nothing of an incident the silence muted whole.
/// </summary>
public sealed partial class AlertSmartRuleTests
{
    private const string Main = "https://hooks.invalid/main", Tier2 = "https://hooks.invalid/tier2", Other = "https://hooks.invalid/other";

    private static WebhookChannel Hook(string url, bool escalation = false, AlertSeverity? least = null) =>
        new() { Url = url, EscalationOnly = escalation, MinSeverity = least };

    /// <summary>A rule that counts errors as a whole, or — <paramref name="split"/> — by service.</summary>
    private static AlertRule CountRule(bool split, string id, Action<AlertRuleBuilder>? tweak = null) =>
        split ? SplitRule(id, 3, tweak) : WholeRule(id, 3, tweak);

    /// <summary>What was decided to be sent since the last look, each with its escalation and its note.</summary>
    private List<(AlertState State, bool Escalation, string? Note)> Heard()
    {
        var heard = new List<(AlertState, bool, string?)>();
        while (_sent.TryDequeue(out var e)) heard.Add((e.State, e.IsEscalation, e.Groups.Count > 0 ? Assert.Single(e.Groups).Note : e.Note));
        return heard;
    }

    private static readonly (AlertState, bool, string?) Trigger = (AlertState.Firing, false, null), Escalated = (AlertState.Firing, true, null);
    private static (AlertState, bool, string?) Closed(string? note = null) => (AlertState.Ok, false, note);

    /// <summary>
    /// What a check handed each receiver, by <see cref="AlertDispatcher.PartsOf"/> — the same parts the
    /// channels are sent from — with no wire and no clock: the last part of the URL, the state, and the groups.
    /// </summary>
    private static ConcurrentQueue<string> Handed(AlertEvaluator ev)
    {
        var handed = new ConcurrentQueue<string>();
        ev._onSendForTest = batch =>
        {
            foreach (var part in AlertDispatcher.PartsOf(batch))
                foreach (var (channel, e) in part.Sends)
                    handed.Enqueue($"{((WebhookChannel)channel).Url.Split('/')[^1]}: {(e.State == AlertState.Ok ? "resolved" : e.IsEscalation ? "escalation" : "firing")}"
                                 + (e.Groups.Count == 0 ? "" : $" {string.Join('+', e.Groups.Select(g => g.Label))} at {e.Value}"));
        };
        return handed;
    }

    private static string[] Take(ConcurrentQueue<string> handed)
    {
        var got = new List<string>();
        while (handed.TryDequeue(out var h)) got.Add(h);
        return [.. got.Order(StringComparer.Ordinal)];
    }

    /// <summary>Whether a receiver has the incident open, as the rule's row — or its group's — has it on disk.</summary>
    private bool? OpenOnDisk(AlertRule rule, bool split) =>
        split ? RowOf(rule, IdBefore("payments"))?.Open : StoredState(rule)?.Open;

    public static TheoryData<bool, string, string, bool> StoryCases()
    {
        var data = new TheoryData<bool, string, string, bool>();
        foreach (bool split in new[] { false, true })
            foreach (var mute in split ? new[] { "rule", "group", "maintenance" } : ["rule", "maintenance"])
                foreach (var story in new[] { "before", "under", "under all", "ended", "re-send", "escalation" })
                    foreach (bool restart in new[] { false, true })
                        data.Add(split, mute, story, restart);
        return data;
    }

    /// <summary>
    /// The close a check decides, the errors over, by what of the incident was heard. Its trigger went
    /// out before the silence: the close goes through it. All of it was muted — the trigger, or the
    /// re-sends and the escalation with it: nothing is sent, as nothing was opened; but once the silence
    /// is over the close goes out, as any does. Its trigger was muted and a re-send, or the escalation,
    /// was heard between two silences: the close goes through the second. The same after a restart
    /// between the incident and its end: the row has what was heard. The history has every one.
    /// </summary>
    [Theory]
    [MemberData(nameof(StoryCases))]
    public async Task A_close_goes_through_a_silence_when_something_of_its_incident_was_heard(bool split, string mute, string story, bool restart)
    {
        string group = IdBefore("payments");
        Write(_t0, "payments", 5);
        var rule = Save(CountRule(split, "story", b =>
        {
            if (story is "re-send" or "under all") b.Repeat = TimeSpan.FromMinutes(1);
            if (story is "escalation" or "under all") b.Escalate = TimeSpan.FromMinutes(2);
            b.Channels = [Hook(Main), Hook(Tier2, escalation: true)];
        }));
        if (story != "before") Mute(rule, mute, group);

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        Assert.Equal(story == "before" ? [Trigger] : [], Heard());
        Assert.Equal(story == "before", OpenOnDisk(rule, split));
        switch (story)
        {
            case "before": Mute(rule, mute, group); break;
            case "under all":
                await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2.5));   // a re-send due: muted
                await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(4));     // the escalation, and a re-send: muted
                Assert.Empty(Heard());
                Assert.False(OpenOnDisk(rule, split));
                break;
            case "ended": Unmute(_evaluator, mute); break;
            case "re-send" or "escalation":
                Unmute(_evaluator, mute);
                await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3.5));
                Assert.Equal([story == "re-send" ? Trigger : Escalated], Heard());
                Assert.True(OpenOnDisk(rule, split));
                Mute(rule, mute, group);
                break;
        }

        var ev = restart ? Restart() : _evaluator;
        await ev.EvaluateOnceAsync(_t0.AddMinutes(7));   // the errors are over

        Assert.Equal(story is "under" or "under all" ? [] : [Closed()], Heard());
        Assert.False(OpenOnDisk(rule, split));
        Assert.Equal([AlertState.Firing, AlertState.Ok], ev.GetHistory().Where(h => h.RuleId == rule.Id).OrderBy(h => h.At).Select(h => h.State));
    }

    /// <summary>An incident closed through a silence is closed: the next one, whole under it, sends nothing — not even its close.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_next_incident_under_the_silence_its_close_went_through_sends_nothing(bool split)
    {
        Write(_t0, "payments", 5);
        Write(_t0.AddMinutes(8), "payments", 5);
        var rule = Save(CountRule(split, "next"));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Mute(rule, "rule");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));
        Assert.Equal([Trigger, Closed()], Heard());

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(9));    // fires again: muted
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(15));   // and is over

        Assert.Empty(Heard());
        Assert.Equal(4, _evaluator.GetHistory().Count(h => h.RuleId == rule.Id));
    }

    public static TheoryData<string, string, bool> PendingCases()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var mute in new[] { "rule", "group", "maintenance" })
            foreach (var end in new[] { "quiet", "fires", "gone", "edit", "disable", "delete", "unsplit", "forget", "forget then restart" })
                foreach (bool restart in new[] { false, true })
                    data.Add(mute, end, restart);
        return data;
    }

    /// <summary>
    /// The case #204 began with. A rule changed under a silence, its keys kept: the close of its firing
    /// group is muted, as the incident goes on in the group the check takes again — pending, with the
    /// incident open. Whatever ends it then closes that incident, under the silence, once: the group
    /// back to normal before it fires, or after; gone from a measure; the rule changed again, disabled,
    /// deleted or no longer split; the group forgotten, with a restart before the next check or without.
    /// The history has the resolve from the first edit, and no other for a group that did not fire
    /// again. The same after a restart that finds the group pending.
    /// </summary>
    [Theory]
    [MemberData(nameof(PendingCases))]
    public async Task A_pending_group_that_has_an_incident_open_closes_it_under_the_silence_however_it_ends(string mute, string end, bool restart)
    {
        string id = IdBefore("payments");
        for (int i = 0; i < 5; i++) Write(_t0.AddMilliseconds(i * 10), "payments", elapsed: 900);
        var rule = Save(SplitRule("pending", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: announced
        Mute(rule, mute, id);
        AlertRule Edited(Action<AlertRuleBuilder>? tweak = null) => SplitRule("pending", 3, b =>
        {
            b.Filter = null;
            b.For    = TimeSpan.FromMinutes(end == "fires" ? 1.5 : 25);
            if (end == "gone") b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Max, Property = "Elapsed" };
            tweak?.Invoke(b);
        });
        Save(Edited());
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Equal([Trigger], Heard());   // the close, "rule changed", keeps to the silence
        Assert.Equal((AlertState.Pending, true), (RowOf(rule, id)!.State, RowOf(rule, id)!.Open));

        var ev = restart ? Restart() : _evaluator;
        string? note = null;
        double then = 7;   // the errors are over
        switch (end)
        {
            case "fires":
                await ev.EvaluateOnceAsync(_t0.AddMinutes(3));
                await ev.EvaluateOnceAsync(_t0.AddMinutes(4));
                await ev.EvaluateOnceAsync(_t0.AddMinutes(4.9));
                Assert.Equal(AlertState.Firing, Assert.Single(GroupsNow(ev, rule)).State);
                break;
            case "gone":       then = 24; break;   // a window counted at each check, from the restart on: ten minutes, gone
            case "edit":       Save(Edited(b => b.Filter = Elsewhere)); (note, then) = ("rule changed", 3); break;
            case "disable":    Save(Edited(b => b.Enabled = false)); (note, then) = ("rule disabled", 3); break;
            case "delete":     Assert.True(_store.Delete(rule.Id)); (note, then) = ("rule deleted", 3); break;
            case "unsplit":    Save(Edited(b => { b.GroupBy = null; b.PerGroup = false; })); (note, then) = ("rule changed", 3); break;
            case "forget" or "forget then restart":
                Assert.Equal(AlertForgetResult.Forgotten, ev.ForgetGroup(rule.Id, id, "aigerim"));
                note = ForgotNote;
                if (end != "forget") ev = Restart();
                break;
        }
        if (end == "gone") foreach (int at in new[] { 8, 12, 16, 20 }) await ev.EvaluateOnceAsync(_t0.AddMinutes(at));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(then));

        var closed = Assert.Single(Heard());
        Assert.Equal(AlertState.Ok, closed.State);
        if (end == "gone") Assert.StartsWith("no data since", closed.Note); else Assert.Equal(note, closed.Note);
        Assert.NotEqual(true, RowOf(rule, id)?.Open);
        var resolves = ev.GetHistory().Where(h => h.RuleId == rule.Id && h.State == AlertState.Ok).OrderBy(h => h.At).Select(h => h.Note);
        Assert.Equal(end == "fires" ? ["rule changed", null] : ["rule changed"], resolves);

        await ev.EvaluateOnceAsync(_t0.AddMinutes(then + 1));
        Assert.Empty(Heard());
    }

    /// <summary>
    /// The same edit of a rule whose incident was muted whole: the group the check takes again, pending
    /// or firing, goes on from an incident no receiver has open, so neither has it. Back to normal under
    /// the silence it sends nothing, and after a restart too.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_group_that_goes_on_from_an_incident_muted_whole_sends_nothing_under_the_silence(bool pending, bool restart)
    {
        string id = IdBefore("payments");
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("goes-on-muted", 3));
        Mute(rule, "rule");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: muted
        Save(SplitRule("goes-on-muted", 3, b => { b.Filter = null; if (pending) b.For = TimeSpan.FromMinutes(25); }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Equal((pending ? AlertState.Pending : AlertState.Firing, false), (RowOf(rule, id)!.State, RowOf(rule, id)!.Open));

        var ev = restart ? Restart() : _evaluator;
        await ev.EvaluateOnceAsync(_t0.AddMinutes(7));   // the errors are over

        Assert.Empty(Heard());
        Assert.NotEqual(true, RowOf(rule, id)?.Open);
        var resolves = ev.GetHistory().Where(h => h.RuleId == rule.Id && h.State == AlertState.Ok).OrderBy(h => h.At).Select(h => h.Note);
        Assert.Equal(pending ? ["rule changed"] : ["rule changed", null], resolves);
    }

    /// <summary>
    /// The rule changed again, its keys kept or not, and the server restarted before a check saw the edit: the
    /// pending group's row no longer stands for a group of the rule, and the first check closes the incident it
    /// has open, under the silence, once.
    /// </summary>
    [Theory]
    [InlineData("filter")]
    [InlineData("keys")]
    public async Task A_pending_groups_open_incident_is_closed_by_an_edit_no_check_saw_before_a_restart(string edit)
    {
        string id = IdBefore("payments");
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("pending-stale", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Mute(rule, "rule");
        Save(SplitRule("pending-stale", 3, b => { b.Filter = null; b.For = TimeSpan.FromMinutes(25); }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Equal((AlertState.Pending, true), (RowOf(rule, id)!.State, RowOf(rule, id)!.Open));
        Save(SplitRule("pending-stale", 3, b =>
        {
            b.For = TimeSpan.FromMinutes(25);
            if (edit == "filter") b.Filter = Elsewhere; else (b.Filter, b.GroupBy) = (null, ["Region"]);
        }));
        Heard();

        var ev = Restart();
        await ev.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.Equal([Closed("rule changed")], Heard());
        Assert.Null(RowOf(rule, id));

        await ev.EvaluateOnceAsync(_t0.AddMinutes(8));
        Assert.Empty(Heard());
    }

    /// <summary>
    /// A rule deleted while the server was down, a group of it pending with an incident open: its
    /// channels are not known, so nothing is sent, and the log counts the incident.
    /// </summary>
    [Fact]
    public async Task A_rule_deleted_while_down_counts_the_incident_its_pending_group_has_open()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("pending-gone", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Mute(rule, "rule");
        Save(SplitRule("pending-gone", 3, b => { b.Filter = null; b.For = TimeSpan.FromMinutes(25); }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Equal(AlertState.Pending, RowOf(rule, IdBefore("payments"))!.State);
        Assert.True(_store.Delete(rule.Id));   // no check of this run sees it
        Heard();

        await Restart().EvaluateOnceAsync(_t0.AddMinutes(3));

        Assert.Empty(Heard());
        Assert.Single(_log.Lines, l => l.Contains("Alert rule pending-gone is deleted, and 1 incident(s) of it were firing, or open at a receiver", StringComparison.Ordinal));
    }

    // ── A row that does not say ──────────────────────────────────────────────────

    /// <summary>
    /// A row an earlier build wrote does not say what was heard, nor does one it wrote over this
    /// build's: it names none of the columns, and its write moves the row's evaluation time from the one
    /// they were written with. A firing one is taken as heard, and its close goes through a silence —
    /// wrong, it is one "resolved" too many; the other way, an incident nobody closes — and to every
    /// receiver; a pending one as not heard, as it was before. What this build wrote is taken as it says.
    /// </summary>
    [Theory]
    [InlineData(false, "this build's",   "firing",  false)]
    [InlineData(false, "an earlier one", "firing",  true)]
    [InlineData(false, "written over",   "firing",  true)]
    [InlineData(true,  "this build's",   "firing",  false)]
    [InlineData(true,  "an earlier one", "firing",  true)]
    [InlineData(true,  "written over",   "firing",  true)]
    [InlineData(true,  "this build's",   "pending", true)]
    [InlineData(true,  "an earlier one", "pending", false)]
    [InlineData(true,  "written over",   "pending", false)]
    public async Task A_row_that_does_not_say_what_was_heard_is_taken_as_heard_when_it_fires(bool split, string row, string state, bool closes)
    {
        Write(_t0, "payments", 5);
        AlertChannel[] channels = [Hook(Main), Hook(Tier2, escalation: true)];
        var rule = Save(CountRule(split, "row", b => b.Channels = channels));
        if (state == "firing") Mute(rule, "rule");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: muted, or — to be pending with it open — heard
        if (state == "pending")
        {
            Mute(rule, "rule");
            Save(SplitRule("row", 3, b => { b.Filter = null; b.For = TimeSpan.FromMinutes(25); b.Channels = channels; }));
            await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));
        }
        Heard();
        string table = split ? "alert_group_state" : "alert_state";
        Assert.Equal(state == "pending", OpenOnDisk(rule, split));
        if (row == "an earlier one") AlertStoreSql($"UPDATE {table} SET receiver_open = NULL, receivers_missed = NULL, receiver_open_at_ticks = NULL");
        if (row == "written over")   AlertStoreSql($"UPDATE {table} SET evaluated_ticks = evaluated_ticks + 10000000");   // what an earlier build's write leaves of it
        if (row != "this build's") Assert.Null(OpenOnDisk(rule, split));

        var ev = Restart();
        var handed = Handed(ev);
        await ev.EvaluateOnceAsync(_t0.AddMinutes(7));

        string groups = split ? " payments at 0" : "";
        Assert.Equal(!closes ? [] : state == "pending" ? [$"main: resolved{groups}"] : [$"main: resolved{groups}", $"tier2: resolved{groups}"], Take(handed));
    }

    private void AlertStoreSql(string sql)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, "alerts", "Ameto.db")}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    /// <summary>
    /// A silence is one rule's, or one group's of one rule: another rule over the same events, whose group has
    /// the same id, is announced.
    /// </summary>
    [Theory]
    [InlineData(false, "rule")]
    [InlineData(true, "rule")]
    [InlineData(true, "group")]
    public async Task A_silence_of_one_rule_mutes_no_other(bool split, string mute)
    {
        Write(_t0, "payments", 5);
        var muted = Save(CountRule(split, "muted", b => b.Channels = [Hook(Main)]));
        var loud  = Save(CountRule(split, "loud", b => b.Channels = [Hook(Main)]));
        Mute(muted, mute, IdBefore("payments"));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));

        Assert.Equal(loud.Id, Assert.Single(_sent).Rule.Id);
        Assert.Equal((false, true), (OpenOnDisk(muted, split), OpenOnDisk(loud, split)));
    }

    /// <summary>
    /// A silence made, or ended, between a check's rows and its sends changes neither: the row says the
    /// receivers have the incident open exactly when its trigger was sent, and its close follows that.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_silence_that_changes_in_the_middle_of_a_check_does_not_part_the_row_from_what_was_sent(bool made)
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("midway", 3));
        if (!made) Mute(rule, "rule");
        _evaluator._onCheckRowsTakenForTest = _ =>
        {
            _evaluator._onCheckRowsTakenForTest = null;
            if (made) Mute(rule, "rule"); else Unmute(_evaluator, "rule");
        };

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));

        Assert.Equal(made ? [Trigger] : [], Heard());
        Assert.Equal(made, OpenOnDisk(rule, split: true));
        if (!made) Mute(rule, "rule");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));
        Assert.Equal(made ? [Closed()] : [], Heard());
    }

    // ── Which receivers ──────────────────────────────────────────────────────────

    public static TheoryData<bool, string, bool> ReceiverCases()
    {
        var data = new TheoryData<bool, string, bool>();
        foreach (bool split in new[] { false, true })
            foreach (var story in new[] { "trigger", "trigger and escalation", "escalation", "escalation and re-send", "no silence" })
                foreach (bool restart in new[] { false, true })
                    data.Add(split, story, restart);
        return data;
    }

    /// <summary>
    /// A close that goes through a silence goes to the receivers that were handed something of the
    /// incident: an escalation channel gets that of an incident that was escalated, and the rule's
    /// channel that of one whose trigger was muted once a re-send reached it. With no silence every
    /// receiver gets the close, as ever. The same after a restart.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReceiverCases))]
    public async Task A_close_through_a_silence_goes_to_the_receivers_that_heard_of_the_incident(bool split, string story, bool restart)
    {
        string g = split ? " payments at " : "";
        string At(string said, int value) => said + (split ? g + value : "");
        Write(_t0, "payments", 5);
        var rule = Save(CountRule(split, "receivers", b =>
        {
            b.Channels = [Hook(Main), Hook(Tier2, escalation: true)];
            if (story.Contains("escalation")) b.Escalate = TimeSpan.FromMinutes(2);
            if (story.Contains("re-send"))    b.Repeat   = TimeSpan.FromMinutes(3);
        }));
        var handed = Handed(_evaluator);
        bool muted = story.StartsWith("escalation", StringComparison.Ordinal);
        if (muted) Mute(rule, "rule");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Equal(muted ? [] : [At("main: firing", 5)], Take(handed));
        if (muted) Unmute(_evaluator, "rule");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3.5));
        Assert.Equal(story.Contains("escalation") ? [At("tier2: escalation", 5)] : [], Take(handed));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(4.5));
        Assert.Equal(story.Contains("re-send") ? [At("main: firing", 5)] : [], Take(handed));
        if (story != "no silence") Mute(rule, "rule");

        var ev = restart ? Restart() : _evaluator;
        handed = Handed(ev);
        await ev.EvaluateOnceAsync(_t0.AddMinutes(7));

        string main = At("main: resolved", 0), tier2 = At("tier2: resolved", 0);
        Assert.Equal(story switch { "trigger" => [main], "escalation" => [tier2], _ => [main, tier2] }, Take(handed));
    }

    /// <summary>
    /// A channel the rule was given, or whose address was changed, after the trigger gets the close
    /// through a silence: a new receiver cannot be told from an old one's new address. So does one made
    /// an escalation channel since, which had the trigger, and one whose two tiers share an address.
    /// </summary>
    [Theory]
    [InlineData(false, "added")]
    [InlineData(false, "moved")]
    [InlineData(false, "tier changed")]
    [InlineData(false, "one address")]
    [InlineData(true, "added")]
    [InlineData(true, "moved")]
    [InlineData(true, "tier changed")]
    [InlineData(true, "one address")]
    public async Task A_receiver_that_may_have_heard_of_the_incident_gets_its_close_through_a_silence(bool split, string how)
    {
        Write(_t0, "payments", 5);
        var rule = Save(CountRule(split, "since", b => b.Channels = how == "one address" ? [Hook(Main, escalation: true), Hook(Main)] : [Hook(Main)]));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Mute(rule, "rule");
        if (how != "one address")
            Save(CountRule(split, "since", b => b.Channels = how switch
            {
                "added" => [Hook(Main), Hook(Other)],
                "moved" => [Hook(Other)],
                _       => [Hook(Main, escalation: true)],
            }));
        var handed = Handed(_evaluator);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));

        string g = split ? " payments at 0" : "";
        Assert.Equal(how switch
        {
            "added"       => [$"main: resolved{g}", $"other: resolved{g}"],
            "moved"       => [$"other: resolved{g}"],
            "one address" => [$"main: resolved{g}", $"main: resolved{g}"],   // by each of its channels, as with no silence
            _             => [$"main: resolved{g}"],
        }, Take(handed));
    }

    /// <summary>
    /// Groups closed by one check, one escalated and one not: each receiver gets one message, with the
    /// groups it was handed something of, its value that of the worst of them. A group the silence muted
    /// whole is in neither.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_checks_closes_reach_each_receiver_as_one_message_with_its_own_groups(bool restart)
    {
        Write(_t0, "payments", 5);
        Write(_t0.AddMinutes(2), "orders", 7);
        Write(_t0.AddMinutes(4.1), "auth", 4);
        var rule = Save(SplitRule("own-groups", 3, b =>
        {
            b.Escalate = TimeSpan.FromMinutes(2);
            b.Channels = [Hook(Main), Hook(Tier2, escalation: true)];
        }));
        var handed = Handed(_evaluator);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));     // payments fires
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2.5));   // orders fires
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(4));     // payments escalated
        Assert.Equal(["main: firing orders at 7", "main: firing payments at 5", "tier2: escalation payments at 5"], Take(handed));
        Mute(rule, "rule");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(4.3));   // auth fires: muted
        Save(SplitRule("own-groups", 3, b => { b.Enabled = false; b.Channels = [Hook(Main), Hook(Tier2, escalation: true)]; }));

        var ev = restart ? Restart() : _evaluator;
        handed = Handed(ev);
        await ev.EvaluateOnceAsync(_t0.AddMinutes(5));   // closed together, each at its last value

        Assert.Equal(["main: resolved orders+payments at 7", "tier2: resolved payments at 5"], Take(handed));
        Assert.Equal(3, ev.GetHistory().Count(h => h.RuleId == rule.Id && h.State == AlertState.Ok));
    }

    /// <summary>The incident a pending group goes on with is open at the receivers that heard of it, and closed at those.</summary>
    [Fact]
    public async Task A_pending_groups_open_incident_is_closed_at_the_receivers_that_heard_of_it()
    {
        Write(_t0, "payments", 5);
        AlertChannel[] channels = [Hook(Main), Hook(Tier2, escalation: true)];
        var rule = Save(SplitRule("pending-receivers", 3, b => b.Channels = channels));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Mute(rule, "rule");
        Save(SplitRule("pending-receivers", 3, b => { b.Filter = null; b.For = TimeSpan.FromMinutes(25); b.Channels = channels; }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));

        var handed = Handed(_evaluator);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));

        Assert.Equal(["main: resolved payments at 0"], Take(handed));
    }

    /// <summary>
    /// "Went out" is handed to the channel, not taken by it: a receiver that answered the trigger with an
    /// error may have opened the incident all the same, and gets its close through a silence.
    /// </summary>
    [Fact]
    public async Task A_receiver_that_answered_the_trigger_with_an_error_gets_the_close_through_a_silence()
    {
        var wire = new FailsFirst();
        var ev = NewEvaluator(dispatcher: new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire));
        _more.Add(ev);
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("refused", 3, b => b.Channels = [Hook(Main)]));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));
        await Until(() => wire.Got.Count == 1, "the trigger");
        ev.AddSilence(new AlertSilence { Id = "s-refused", RuleId = rule.Id, Until = DateTimeOffset.UtcNow.AddHours(1) });

        await ev.EvaluateOnceAsync(_t0.AddMinutes(7));

        await Until(() => wire.Got.Count == 2, "the resolve");
        Assert.Equal(["firing", "resolved"], wire.Got);
    }

    private sealed class FailsFirst : HttpMessageHandler
    {
        public readonly ConcurrentQueue<string> Got = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Got.Enqueue(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("state").GetString()!);
            return new HttpResponseMessage(Got.Count == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);
        }
    }

    // ── What an operator's act closes ────────────────────────────────────────────

    /// <summary>
    /// A rule with no channel that takes its notifications — none at all, or each of a higher least
    /// severity — opens nothing: the trigger, the re-send and the escalation go to nobody, and the close
    /// keeps to a silence, a check's or an operator's.
    /// </summary>
    [Theory]
    [InlineData(false, "none", "check")]
    [InlineData(false, "none", "disable")]
    [InlineData(false, "severity", "check")]
    [InlineData(false, "severity", "disable")]
    [InlineData(true, "none", "check")]
    [InlineData(true, "none", "disable")]
    [InlineData(true, "severity", "check")]
    [InlineData(true, "severity", "disable")]
    public async Task An_incident_no_channel_takes_opens_nothing(bool split, string channels, string end)
    {
        Write(_t0, "payments", 5);
        AlertRule Rule(bool enabled) => CountRule(split, "nobody", b =>
        {
            b.Enabled  = enabled;
            b.Repeat   = TimeSpan.FromMinutes(1);
            b.Escalate = TimeSpan.FromMinutes(2);
            b.Channels = channels == "none" ? [] : [Hook(Main, least: AlertSeverity.Critical), Hook(Tier2, escalation: true, least: AlertSeverity.Critical)];
        });
        var rule = Save(Rule(enabled: true));
        var handed = Handed(_evaluator);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3.5));
        Assert.Empty(Take(handed));
        Assert.False(OpenOnDisk(rule, split));
        Heard();
        Mute(rule, "rule");
        if (end == "disable") Save(Rule(enabled: false));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(end == "check" ? 7 : 4));

        Assert.Empty(Heard());
        Assert.Contains(_evaluator.GetHistory(), h => h.RuleId == rule.Id && h.State == AlertState.Ok);
    }

    /// <summary>
    /// A rule disabled under a silence its trigger went out before, then enabled again, quiet: its
    /// incident is closed once, by the disabling, and nothing of it is left open.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_rule_disabled_under_a_silence_and_enabled_again_closes_its_incident_once(bool split, bool restart)
    {
        Write(_t0, "payments", 5);
        var rule = Save(CountRule(split, "off-and-on"));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Mute(rule, "rule");
        Save(CountRule(split, "off-and-on", b => b.Enabled = false));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Equal([Trigger, Closed("rule disabled")], Heard());

        Save(CountRule(split, "off-and-on"));
        var ev = restart ? Restart() : _evaluator;
        await ev.EvaluateOnceAsync(_t0.AddMinutes(7));   // the errors are over
        Unmute(ev, "rule");
        await ev.EvaluateOnceAsync(_t0.AddMinutes(8));

        Assert.Empty(Heard());
        Assert.NotEqual(true, OpenOnDisk(rule, split));
        Assert.Single(ev.GetHistory(), h => h.RuleId == rule.Id && h.State == AlertState.Ok);
    }

    public static TheoryData<bool, string, bool> MutedWholeCases()
    {
        var data = new TheoryData<bool, string, bool>();
        foreach (bool split in new[] { false, true })
            foreach (var act in split ? new[] { "disable", "delete", "unsplit", "edit", "forget" } : ["disable", "delete", "split"])
                foreach (bool silent in new[] { true, false })
                    data.Add(split, act, silent);
        return data;
    }

    /// <summary>
    /// An incident muted whole, then ended by an operator's act: under the silence nothing is sent — no
    /// receiver has it open — and it is in the history with the act's note. With the silence over, the
    /// close goes out, as any does.
    /// </summary>
    [Theory]
    [MemberData(nameof(MutedWholeCases))]
    public async Task An_operators_act_on_an_incident_muted_whole_sends_nothing_under_the_silence(bool split, string act, bool silent)
    {
        Write(_t0, "payments", 5);
        var rule = Save(CountRule(split, "muted-whole-act"));
        Mute(rule, "rule");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: muted
        if (!silent) Unmute(_evaluator, "rule");
        switch (act)
        {
            case "disable": Save(CountRule(split, rule.Id, b => b.Enabled = false)); break;
            case "delete":  Assert.True(_store.Delete(rule.Id)); break;
            case "unsplit": Save(WholeRule(rule.Id, 10)); break;   // quiet as a whole
            case "split":   Save(SplitRule(rule.Id, 10)); break;   // quiet by groups
            case "edit":    Save(SplitRule(rule.Id, 3, b => b.Filter = Elsewhere)); break;
            case "forget":  Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, IdBefore("payments"), "aigerim")); break;
        }
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(act == "forget" ? 7 : 2));

        string note = act switch { "disable" => "rule disabled", "delete" => "rule deleted", "forget" => ForgotNote, _ => "rule changed" };
        Assert.Equal(silent ? [] : [Closed(note)], Heard());
        Assert.Equal(note, Assert.Single(_evaluator.GetHistory(), h => h.RuleId == rule.Id && h.State == AlertState.Ok).Note);
    }
}
