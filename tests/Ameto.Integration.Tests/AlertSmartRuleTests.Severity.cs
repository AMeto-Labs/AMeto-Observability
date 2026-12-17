using Ameto.Alerts;

namespace Ameto.Integration.Tests;

/// <summary>
/// To whom a close goes when the severity changed under an incident: to every receiver that was handed
/// something of it, though the rule's severity was lowered since, or the channel's least one raised — with
/// a silence and without — and to the others by the severity as it is.
/// </summary>
public sealed partial class AlertSmartRuleTests
{
    private const AlertSeverity Critical = AlertSeverity.Critical;

    /// <summary>A critical rule whose main channel takes nothing less, and its other channel anything.</summary>
    private static Action<AlertRuleBuilder> Announced(Action<AlertRuleBuilder>? tweak = null) => b =>
    {
        b.Severity = Critical;
        b.Channels = [Hook(Main, least: Critical), Hook(Other)];
        tweak?.Invoke(b);
    };

    /// <summary>The same, after the edit that leaves the main channel above the rule's severity.</summary>
    private static Action<AlertRuleBuilder> Lowered(Action<AlertRuleBuilder>? tweak = null) =>
        Announced(b => { b.Severity = AlertSeverity.Warning; tweak?.Invoke(b); });

    private static string Said(bool split, string said, int value, string group = "payments") => split ? $"{said} {group} at {value}" : said;

    public static TheoryData<bool, string, bool, string, bool> LoweredCases()
    {
        var data = new TheoryData<bool, string, bool, string, bool>();
        foreach (bool split in new[] { false, true })
            foreach (var how in new[] { "rule lowered", "channel raised" })
                foreach (bool silent in new[] { false, true })
                    foreach (var end in split ? new[] { "check", "disable", "delete", "edit", "unsplit", "forget" } : ["check", "disable", "delete", "split"])
                        foreach (bool restart in new[] { false, true })
                            if (!(restart && end == "delete")) data.Add(split, how, silent, end, restart);   // deleted before a start: its channels are not known
        return data;
    }

    /// <summary>
    /// A receiver that got the trigger gets the close, whatever ends the incident: the rule lowered under it
    /// or the channel raised, silenced or not, after a restart too.
    /// </summary>
    [Theory]
    [MemberData(nameof(LoweredCases))]
    public async Task A_close_reaches_the_receiver_its_trigger_went_to_though_the_severity_no_longer_does(
        bool split, string how, bool silent, string end, bool restart)
    {
        Action<AlertRuleBuilder> Since(Action<AlertRuleBuilder>? tweak = null) => how == "rule lowered"
            ? Lowered(tweak)
            : b => { b.Channels = [Hook(Main, least: Critical), Hook(Other)]; tweak?.Invoke(b); };
        Write(_t0, "payments", 5);
        var rule = Save(CountRule(split, "lowered", how == "rule lowered" ? Announced() : b => b.Channels = [Hook(Main), Hook(Other)]));
        var handed = Handed(_evaluator);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Equal([Said(split, "main: firing", 5), Said(split, "other: firing", 5)], Take(handed));
        if (silent) Mute(rule, "rule");
        Save(CountRule(split, "lowered", Since()));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // it fires on
        Assert.Empty(Take(handed));

        switch (end)
        {
            case "disable": Save(CountRule(split, "lowered", Since(b => b.Enabled = false))); break;
            case "delete":  Assert.True(_store.Delete(rule.Id)); break;
            case "edit":    Save(SplitRule("lowered", 3, Since(b => b.Filter = Elsewhere))); break;
            case "unsplit": Save(WholeRule("lowered", 10, Since())); break;
            case "split":   Save(SplitRule("lowered", 10, Since())); break;
            case "forget":  Assert.Equal(AlertForgetResult.Forgotten, _evaluator.ForgetGroup(rule.Id, IdBefore("payments"), "aigerim")); break;
        }
        var ev = restart ? Restart() : _evaluator;
        handed = Handed(ev);
        bool quiet = end is "check" or "forget";
        await ev.EvaluateOnceAsync(_t0.AddMinutes(quiet ? 7 : 3));

        int value = end == "check" ? 0 : 5;
        Assert.Equal([Said(split, "main: resolved", value), Said(split, "other: resolved", value)], Take(handed));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(8));
        Assert.Empty(Take(handed));
    }

    /// <summary>
    /// A receiver that was handed nothing of the incident gets its close by the severity, as before: not at
    /// all where the rule was always below it, though the rule's other channel closes.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_receiver_the_severity_kept_from_the_trigger_does_not_get_the_close(bool split, bool restart)
    {
        Write(_t0, "payments", 5);
        Save(CountRule(split, "below", Lowered()));
        var handed = Handed(_evaluator);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Equal([Said(split, "other: firing", 5)], Take(handed));

        var ev = restart ? Restart() : _evaluator;
        handed = Handed(ev);
        await ev.EvaluateOnceAsync(_t0.AddMinutes(7));

        Assert.Equal([Said(split, "other: resolved", 0)], Take(handed));
    }

    /// <summary>
    /// Groups closed by one check, one announced before the rule was lowered and one after: the receiver
    /// above the rule's severity gets the close of the first only, its value that group's.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_receiver_above_the_severity_gets_the_closes_of_the_groups_it_was_told_of(bool restart)
    {
        Write(_t0, "payments", 5);
        Write(_t0.AddMinutes(2), "orders", 7);
        Save(SplitRule("two-groups", 3, Announced()));
        var handed = Handed(_evaluator);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Save(SplitRule("two-groups", 3, Lowered()));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.Equal(["main: firing payments at 5", "other: firing orders at 7", "other: firing payments at 5"], Take(handed));
        Save(SplitRule("two-groups", 3, Lowered(b => b.Enabled = false)));

        var ev = restart ? Restart() : _evaluator;
        handed = Handed(ev);
        await ev.EvaluateOnceAsync(_t0.AddMinutes(4));

        Assert.Equal(["main: resolved payments at 5", "other: resolved orders+payments at 7"], Take(handed));
    }

    /// <summary>
    /// What reaches a receiver later counts too: a re-send after the rule was raised, an escalation; and a
    /// re-send after it was lowered leaves the one it no longer reaches among those told.
    /// </summary>
    [Theory]
    [InlineData(false, "re-send", false)]
    [InlineData(false, "re-send", true)]
    [InlineData(false, "escalation", false)]
    [InlineData(false, "escalation", true)]
    [InlineData(true, "re-send", false)]
    [InlineData(true, "re-send", true)]
    [InlineData(true, "escalation", false)]
    [InlineData(true, "escalation", true)]
    public async Task A_receiver_a_later_notice_reached_gets_the_close_though_the_rule_was_lowered_since(bool split, string by, bool restart)
    {
        AlertRule Rule(AlertSeverity severity) => CountRule(split, "later", b =>
        {
            b.Severity = severity;
            b.Channels = [Hook(Main, escalation: by == "escalation", least: Critical), Hook(Other)];
            b.Repeat   = TimeSpan.FromMinutes(1);
            if (by == "escalation") b.Escalate = TimeSpan.FromMinutes(1.5);
        });
        Write(_t0, "payments", 5);
        Save(Rule(AlertSeverity.Warning));
        var handed = Handed(_evaluator);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Equal([Said(split, "other: firing", 5)], Take(handed));
        Save(Rule(Critical));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2.6));
        Assert.Equal([Said(split, by == "escalation" ? "main: escalation" : "main: firing", 5), Said(split, "other: firing", 5)], Take(handed));
        Save(Rule(AlertSeverity.Warning));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3.8));
        Assert.Equal([Said(split, "other: firing", 5)], Take(handed));

        var ev = restart ? Restart() : _evaluator;
        handed = Handed(ev);
        await ev.EvaluateOnceAsync(_t0.AddMinutes(7));

        Assert.Equal([Said(split, "main: resolved", 0), Said(split, "other: resolved", 0)], Take(handed));
    }

    /// <summary>The trigger to one receiver and the escalation to another, both above the severity since: each gets the close.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_escalation_adds_its_receiver_to_those_the_trigger_told(bool split)
    {
        AlertRule Rule(AlertSeverity severity) => CountRule(split, "both-tiers", b =>
        {
            b.Severity = severity;
            b.Channels = [Hook(Main, least: Critical), Hook(Tier2, escalation: true, least: Critical)];
            b.Escalate = TimeSpan.FromMinutes(1.5);
        });
        Write(_t0, "payments", 5);
        Save(Rule(Critical));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2.6));
        Save(Rule(AlertSeverity.Warning));
        var handed = Handed(_evaluator);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));

        Assert.Equal([Said(split, "main: resolved", 0), Said(split, "tier2: resolved", 0)], Take(handed));
    }

    /// <summary>
    /// A re-send says who was told where the row did not — one an earlier release wrote — and where a channel
    /// was added after the trigger, and the row keeps it across the next restart.
    /// </summary>
    [Theory]
    [InlineData(false, "not said")]
    [InlineData(false, "added since")]
    [InlineData(true, "not said")]
    [InlineData(true, "added since")]
    public async Task A_re_send_alone_tells_a_receiver_and_the_row_keeps_it(bool split, string how)
    {
        AlertRule Rule(AlertSeverity severity, bool all = true) => CountRule(split, "told-later", b =>
        {
            b.Severity = severity;
            b.Repeat   = TimeSpan.FromMinutes(1);
            b.Channels = all ? [Hook(Main, least: Critical), Hook(Other)] : [Hook(Other)];
        });
        Write(_t0, "payments", 5);
        Save(Rule(Critical, all: how == "not said"));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        if (how == "not said")
            AlertStoreSql($"UPDATE {(split ? "alert_group_state" : "alert_state")} SET receivers_reached = NULL, receivers_reached_at_ticks = NULL");
        else Save(Rule(Critical));

        var ev = Restart();
        await ev.EvaluateOnceAsync(_t0.AddMinutes(2.5));   // a re-send, to both
        Save(Rule(AlertSeverity.Warning));
        ev = Restart();
        var handed = Handed(ev);
        await ev.EvaluateOnceAsync(_t0.AddMinutes(7));

        Assert.Equal([Said(split, "main: resolved", 0), Said(split, "other: resolved", 0)], Take(handed));
    }

    private IReadOnlySet<string>? ReachedOnDisk(AlertRule rule, bool split) =>
        split ? RowOf(rule, IdBefore("payments"))?.Reached : StoredState(rule)?.Reached;

    /// <summary>
    /// An incident of months, its channel's address changed before each re-send: the row keeps no more
    /// receivers than the rule has, and the one told last still gets the close.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_receivers_told_of_an_incident_are_no_more_than_the_rule_has(bool split)
    {
        AlertRule Rule(int address, AlertSeverity severity) => CountRule(split, "rotates", b =>
        {
            b.Severity = severity;
            b.Repeat   = TimeSpan.FromSeconds(10);
            b.Channels = [Hook(Main + address, least: Critical), Hook(Other)];
        });
        Write(_t0, "payments", 5);
        AlertRule rule = Rule(0, Critical);
        for (int i = 0; i < 6; i++)
        {
            rule = Save(Rule(i, Critical));
            await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1 + i * 0.5));
            Assert.Equal(new[] { Main + i, Other }.Select(u => AlertDispatcher.ReceiverIdOf(Hook(u))).Order(), ReachedOnDisk(rule, split)!.Order());
        }
        Save(Rule(5, AlertSeverity.Warning));
        var handed = Handed(_evaluator);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));

        Assert.Equal([Said(split, "main5: resolved", 0), Said(split, "other: resolved", 0)], Take(handed));
    }

    /// <summary>
    /// A channel taken out of the rule while its incident is open, and put back: it gets the close, through
    /// the re-sends it was not there for. One another receiver was told after is forgotten, and goes by the
    /// severity when it is back.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_channel_put_back_gets_the_close_unless_another_was_told_meanwhile(bool split, bool another)
    {
        AlertRule Rule(AlertSeverity severity, params AlertChannel[] channels) => CountRule(split, "put-back", b =>
        {
            b.Severity = severity;
            b.Repeat   = TimeSpan.FromMinutes(1);
            b.Channels = channels;
        });
        AlertChannel main = Hook(Main, least: Critical), other = Hook(Other);
        Write(_t0, "payments", 5);
        Save(Rule(Critical, main, other));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Save(another ? Rule(Critical, Hook(Tier2), other) : Rule(Critical, other));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2.5));
        Save(Rule(AlertSeverity.Warning, main, other));
        var handed = Handed(_evaluator);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));

        string there = Said(split, "other: resolved", 0);
        Assert.Equal(another ? [there] : [Said(split, "main: resolved", 0), there], Take(handed));
    }

    /// <summary>
    /// The channel as it is at the close: one taken out of the rule gets nothing; a new address is a receiver
    /// told of nothing, which the severity decides; of two channels of one address the one the severity lets
    /// through sends the close, and both when it lets neither — a resolve goes by each of them.
    /// </summary>
    [Theory]
    [InlineData(false, "taken out")]
    [InlineData(false, "moved")]
    [InlineData(false, "one of two")]
    [InlineData(false, "neither of two")]
    [InlineData(true, "taken out")]
    [InlineData(true, "moved")]
    [InlineData(true, "one of two")]
    [InlineData(true, "neither of two")]
    public async Task A_close_goes_to_the_channels_the_rule_has_then(bool split, string how)
    {
        AlertChannel[] of = how switch
        {
            "one of two"     => [Hook(Main), Hook(Main, escalation: true, least: Critical)],
            "neither of two" => [Hook(Main, least: Critical), Hook(Main, escalation: true, least: Critical)],
            _                => [Hook(Main, least: Critical), Hook(Other)],
        };
        Write(_t0, "payments", 5);
        Save(CountRule(split, "then", Announced(b => b.Channels = of)));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Save(CountRule(split, "then", Lowered(b => b.Channels = how switch
        {
            "taken out" => [Hook(Other)],
            "moved"     => [Hook(Tier2, least: Critical), Hook(Other)],
            _           => of,
        })));
        var handed = Handed(_evaluator);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));

        string main = Said(split, "main: resolved", 0), other = Said(split, "other: resolved", 0);
        Assert.Equal(how switch { "one of two" => [main], "neither of two" => [main, main], _ => [other] }, Take(handed));
    }

    /// <summary>
    /// The close of the group an edit took again under the silence: the incident it goes on with was
    /// announced to the receiver above the severity, which gets the close when the group is quiet.
    /// </summary>
    [Fact]
    public async Task A_group_that_goes_on_with_an_incident_closes_it_at_the_receiver_above_the_severity()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("goes-on", 3, Announced()));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Mute(rule, "rule");
        Save(SplitRule("goes-on", 3, Lowered(b => { b.Filter = null; b.For = TimeSpan.FromMinutes(25); })));
        var handed = Handed(_evaluator);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Empty(Take(handed));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));

        Assert.Equal(["main: resolved payments at 0", "other: resolved payments at 0"], Take(handed));
    }

    /// <summary>
    /// The next incident, announced below the receiver's severity or muted whole, is nothing to it: what the
    /// one before was told to whom went with its close.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task The_next_incident_is_closed_at_its_own_receivers(bool split, bool muted)
    {
        Write(_t0, "payments", 5);
        Write(_t0.AddMinutes(8), "payments", 5);
        Save(CountRule(split, "next", Announced()));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));   // closed at both
        var rule = Save(CountRule(split, "next", Lowered()));
        var handed = Handed(_evaluator);
        if (muted) Mute(rule, "rule");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(9));
        if (muted) Unmute(_evaluator, "rule");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(15));

        Assert.Equal(muted ? [Said(split, "other: resolved", 0)] : [Said(split, "other: firing", 5), Said(split, "other: resolved", 0)], Take(handed));
    }

    /// <summary>
    /// A rollback to the release before this column, under which the incident closes and the next one opens
    /// below the receiver's severity, and the upgrade again: the row still holds whom the first one was told
    /// to, and the next one's close does not go by it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_incident_the_release_before_opened_is_not_closed_at_the_receivers_of_the_one_it_closed(bool split)
    {
        Write(_t0, "payments", 5);
        Write(_t0.AddMinutes(8), "payments", 5);
        var rule = Save(CountRule(split, "rolled-back", Announced()));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        string reached = string.Join(',', ReachedOnDisk(rule, split)!);
        Assert.Contains(AlertDispatcher.ReceiverIdOf(Hook(Main)), reached);

        // That release writes every column but these two.
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));
        Save(CountRule(split, "rolled-back", Lowered()));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(9));
        AlertStoreSql($"UPDATE {(split ? "alert_group_state" : "alert_state")} SET receivers_reached = '{reached}', receivers_reached_at_ticks = {_t0.AddMinutes(1).UtcTicks}");

        var ev = Restart();
        var handed = Handed(ev);
        await ev.EvaluateOnceAsync(_t0.AddMinutes(15));
        Assert.Equal([Said(split, "other: resolved", 0)], Take(handed));
    }

    /// <summary>
    /// A row that does not say who was told — one the release before this column wrote, or wrote over this
    /// build's: it renews the stamp of the columns it knows, not this one's — goes by the severity, as that
    /// release did. One this build wrote is taken as it says.
    /// </summary>
    [Theory]
    [InlineData(false, "this build's", true)]
    [InlineData(false, "an earlier one", false)]
    [InlineData(false, "written over", false)]
    [InlineData(true, "this build's", true)]
    [InlineData(true, "an earlier one", false)]
    [InlineData(true, "written over", false)]
    public async Task A_row_that_does_not_say_who_was_told_goes_by_the_severity(bool split, string row, bool told)
    {
        Write(_t0, "payments", 5);
        Save(CountRule(split, "unsaid", Announced()));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Save(CountRule(split, "unsaid", Lowered()));
        string table = split ? "alert_group_state" : "alert_state";
        if (row == "an earlier one") AlertStoreSql($"UPDATE {table} SET receivers_reached = NULL, receivers_reached_at_ticks = NULL");
        if (row == "written over")
            AlertStoreSql($"UPDATE {table} SET evaluated_ticks = evaluated_ticks + 10000000, receiver_open_at_ticks = evaluated_ticks + 10000000");

        var ev = Restart();
        var handed = Handed(ev);
        await ev.EvaluateOnceAsync(_t0.AddMinutes(7));

        string main = Said(split, "main: resolved", 0), other = Said(split, "other: resolved", 0);
        Assert.Equal(told ? [main, other] : [other], Take(handed));
    }
}
