using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using MessagePack;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Alerts;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Ameto.Testing;
using LogLevel = Ameto.Core.LogLevel;

namespace Ameto.Integration.Tests;

/// <summary>
/// Log rules with a measure and with groups — read as the Logs page's <c>select</c>, one incident
/// per group — over a real log store. Each test writes its own events at fixed times and drives
/// checks at chosen moments through <see cref="AlertEvaluator.EvaluateOnceAsync(DateTimeOffset, CancellationToken)"/>;
/// no timed loop runs.
/// </summary>
public sealed partial class AlertSmartRuleTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Ameto-alertsmart-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<AlertFiredEvent> _sent = new();
    private readonly WarningLog _log = new();

    /// <summary>Where every test writes its events: half an hour ago, so its checks run in the past.</summary>
    private readonly DateTimeOffset _t0 = DateTimeOffset.UtcNow.AddMinutes(-30);

    private StorageEngine    _engine    = null!;
    private QueryExecutor    _query     = null!;
    private AlertRuleStore   _store     = null!;
    private AlertPersistence _persist   = null!;
    private AlertEvaluator   _evaluator = null!;
    private readonly List<AlertEvaluator> _more = [];

    public async Task InitializeAsync()
    {
        string alertDir = Path.Combine(_root, "alerts");
        Directory.CreateDirectory(alertDir);

        OpenEngine();
        await _engine.CatalogLoaded.WaitAsync(TimeSpan.FromSeconds(60));

        _store     = new AlertRuleStore(alertDir, new NoopProtector(), NullLogger<AlertRuleStore>.Instance);
        _persist   = new AlertPersistence(alertDir, _log);
        _evaluator = NewEvaluator();
    }

    public async Task DisposeAsync()
    {
        foreach (var e in _more) await e.DisposeAsync();
        await _evaluator.DisposeAsync();
        await _engine.DisposeAsync();
        TestDataDirectory.Delete(_root);   // clears the pool the alert stores' connections to Ameto.db are parked in
    }

    /// <summary>
    /// The log store over the test's data directory, and the executor over it — at the start, and again
    /// for a test that stops the store and starts it over what the first one left on disk.
    /// </summary>
    private void OpenEngine()
    {
        string dataDir = Path.Combine(_root, "data");
        Directory.CreateDirectory(dataDir);
        var opts = new ServerOptions { DataDirectory = dataDir };
        _engine = new StorageEngine(
            Options.Create(opts),
            new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        _engine.IndexSinkFactory = static () => new PageIndexBuilder();
        _query = new QueryExecutor(_engine, NullLogger<QueryExecutor>.Instance);
    }

    private AlertEvaluator NewEvaluator(
        IAlertSearchGate? gate = null, Ameto.Tracing.ITraceStatsProvider? traces = null, AlertDispatcher? dispatcher = null,
        TimeProvider? time = null)
    {
        AlertEvaluator.NoTimedLoopForTest.Value = true;
        var ev = new AlertEvaluator(
            _store, dispatcher ?? new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, new GatedWebhook()), _persist, _query, _engine,
            AlertHeaderCountTests.ThrowingProxy.For<Ameto.Metrics.IMetricAggregator>(),
            traces ?? AlertHeaderCountTests.ThrowingProxy.For<Ameto.Tracing.ITraceStatsProvider>(),
            _log, time: time, options: null, searchGate: gate);
        ev._onDispatchForTest = _sent.Enqueue;
        return ev;
    }

    // ── Events ───────────────────────────────────────────────────────────────────

    private readonly ArrayBufferWriter<byte> _buf = new(64);

    private void Write(DateTimeOffset at, string? service, LogLevel level = LogLevel.Error, double? elapsed = null)
    {
        _buf.ResetWrittenCount();
        var w = new MessagePackWriter(_buf);
        if (elapsed is { } e) { w.WriteMapHeader(1); w.Write("Elapsed"); w.Write(e); }
        else                    w.WriteMapHeader(0);
        w.Flush();
        Assert.True(_engine.TryWrite(new LogEventHeader
        {
            TimestampUtcTicks        = at.UtcTicks,
            Level                    = level,
            MessageTemplatePoolIndex = _engine.TemplatePool.Intern("request {Elapsed}"),
            ServiceNamePoolIndex     = service is null ? -1 : _engine.TemplatePool.Intern(service),
        }, _buf.WrittenSpan, "request {Elapsed}"));
    }

    private void Write(DateTimeOffset at, string? service, int count)
    {
        for (int i = 0; i < count; i++) Write(at.AddMilliseconds(i * 10), service);
    }

    private AlertRule Save(AlertRule rule) { _store.Upsert(rule); return rule; }

    private static AlertRule SplitRule(string id, double threshold, Action<AlertRuleBuilder>? tweak = null)
    {
        var b = new AlertRuleBuilder { Id = id, Threshold = threshold };
        tweak?.Invoke(b);
        return b.Build();
    }

    /// <summary>The fields a test varies; the rest are a split count of errors by service, firing at once, sent to one webhook.</summary>
    private sealed class AlertRuleBuilder
    {
        public required string Id;
        public bool            Enabled    = true;
        public double          Threshold;
        public string?         Filter     = "@l = 'Error'";
        public AlertMeasure?   Measure;
        public string[]?       GroupBy    = ["@service"];
        public bool            PerGroup   = true;
        public int             MaxGroups  = AlertRule.DefaultMaxGroups;
        public bool            NoData;
        public AlertComparator Comparator = AlertComparator.GreaterOrEqual;
        public TimeSpan        Window     = TimeSpan.FromMinutes(5);
        public TimeSpan        Repeat     = TimeSpan.Zero;
        public TimeSpan        For        = TimeSpan.Zero;
        public TimeSpan        Cooldown   = TimeSpan.Zero;
        public TimeSpan        Escalate   = TimeSpan.Zero;
        public AlertSeverity   Severity   = AlertSeverity.Warning;
        public IReadOnlyList<AlertChannel> Channels = [Hook(Main)];

        public AlertRule Build() => new()
        {
            Id = Id, Name = Id, Enabled = Enabled, Source = AlertSource.Log, Filter = Filter, Measure = Measure, GroupBy = GroupBy,
            PerGroup = PerGroup, MaxGroups = MaxGroups, NoData = NoData, Comparator = Comparator, Threshold = Threshold,
            Window = Window, For = For, Cooldown = Cooldown, RepeatInterval = Repeat, EscalateAfter = Escalate, Severity = Severity, Channels = Channels,
        };
    }

    private AlertStateSnapshot StateOf(AlertRule rule) => _evaluator.GetStates().Single(s => s.RuleId == rule.Id);

    private static Dictionary<string, AlertGroupStateSnapshot> GroupsOf(AlertStateSnapshot s) =>
        s.Groups!.ToDictionary(g => g.Label);

    // ── Groups ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// The heart of it: a count of errors split by service fires for each service past the
    /// threshold, leaves the others Ok with their own values, and says so in ONE notification
    /// that names the groups — worst first, its value the worst group's.
    /// </summary>
    [Fact]
    public async Task A_rule_split_by_service_fires_per_group_in_one_notification()
    {
        Write(_t0, "payments", 5);
        Write(_t0, "checkout", 3);
        Write(_t0, "auth", 1);
        Write(_t0, "payments", LogLevel.Information);
        var rule = Save(SplitRule("split", 3));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));

        var s = StateOf(rule);
        Assert.Equal(AlertState.Firing, s.State);
        Assert.Equal(5, s.LastValue);
        Assert.Equal(3, s.GroupsTotal);
        Assert.Equal(2, s.GroupsFiring);
        var groups = GroupsOf(s);
        Assert.Equal((AlertState.Firing, 5d), (groups["payments"].State, groups["payments"].Value!.Value));
        Assert.Equal((AlertState.Firing, 3d), (groups["checkout"].State, groups["checkout"].Value!.Value));
        Assert.Equal((AlertState.Ok, 1d),     (groups["auth"].State, groups["auth"].Value!.Value));

        var sent = Assert.Single(_sent);
        Assert.Equal(AlertState.Firing, sent.State);
        Assert.Equal(new[] { "payments", "checkout" }, sent.Groups.Select(g => g.Label));
        Assert.Equal(5, sent.Value);

        var history = _evaluator.GetHistory();
        Assert.Equal(new[] { "checkout", "payments" }, history.Select(h => h.Group!).Order());
        Assert.All(history, h => Assert.Equal(AlertState.Firing, h.State));
    }

    /// <summary>
    /// A service called by the character that stands for no service in a group's id has the id of the events of no
    /// service. The worse of the two is what the rule goes by, whichever way it compares: one quiet event under that
    /// name does not keep the others from firing.
    /// </summary>
    [Theory]
    [InlineData(AlertComparator.GreaterThan, 5, 1, 5)]
    [InlineData(AlertComparator.GreaterThan, 1, 5, 5)]
    [InlineData(AlertComparator.LessThan,    5, 1, 1)]
    [InlineData(AlertComparator.LessThan,    1, 5, 1)]
    public async Task Of_two_groups_under_one_id_the_rule_goes_by_the_worse(AlertComparator comparator, int ofNone, int ofTheMark, double value)
    {
        Write(_t0, null, ofNone);
        Write(_t0, "\u0002", ofTheMark);
        Write(_t0, "checkout", 3);
        var rule = Save(SplitRule("one-id", 3, b => b.Comparator = comparator));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));

        var groups = StateOf(rule).Groups!;
        Assert.Equal(2, groups.Count);
        var firing = Assert.Single(groups, static g => g.State == AlertState.Firing);
        Assert.Equal(AlertGroup.IdOf("\u0002"), firing.Id);
        Assert.Equal(value, firing.Value);
        Assert.Equal(firing.Id, Assert.Single(Assert.Single(_sent).Groups).Id);
    }

    /// <summary>And a preview shows the two as the one group it is, and counts no other beside it.</summary>
    [Fact]
    public async Task Of_two_groups_under_one_id_a_preview_shows_and_counts_one()
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        Write(at, null, 5);
        Write(at, "\u0002", 1);

        var reading = await _evaluator.PreviewReadingAsync(SplitRule("one-id-preview", 3));

        Assert.Equal(5, Assert.Single(reading.Values).Value);
        Assert.Equal(1, reading.GroupsFound);
    }

    /// <summary>
    /// An acknowledgement and a silence can each name one group; a silence of the whole rule mutes
    /// them all. The re-sends of the repeat interval show which groups each one reached.
    /// </summary>
    [Fact]
    public async Task Ack_and_silence_reach_one_group_and_a_silence_of_the_rule_reaches_all()
    {
        Write(_t0, "payments", 5);
        Write(_t0, "checkout", 4);
        var rule = Save(SplitRule("acks", 3, b => b.Repeat = TimeSpan.FromMinutes(1)));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Single(_sent);
        _sent.Clear();
        var ids = GroupsOf(StateOf(rule)).ToDictionary(kv => kv.Key, kv => kv.Value.Id);

        Assert.True(_evaluator.Acknowledge(rule.Id, "ops", ids["payments"]));
        var acked = GroupsOf(StateOf(rule));
        Assert.Equal("ops", acked["payments"].AckedBy);
        Assert.Null(acked["checkout"].AckedBy);
        Assert.Null(StateOf(rule).AckedBy);   // the rule is not acknowledged while a group of it is not

        // A re-send is due for both: payments is acknowledged, checkout is silenced.
        _evaluator.AddSilence(new AlertSilence
        {
            Id = "s-checkout", RuleId = rule.Id, GroupId = ids["checkout"], Group = "checkout",
            Until = DateTimeOffset.UtcNow.AddHours(1),
        });
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.Empty(_sent);

        // The group's silence gone, the next re-send reaches checkout alone.
        Assert.True(_evaluator.RemoveSilence("s-checkout"));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(4.5));
        var resent = Assert.Single(_sent);
        Assert.Equal(new[] { "checkout" }, resent.Groups.Select(g => g.Label));
        _sent.Clear();

        // A silence of the rule mutes every group.
        Assert.True(_evaluator.Unacknowledge(rule.Id, ids["payments"]));
        _evaluator.AddSilence(new AlertSilence { Id = "s-rule", RuleId = rule.Id, Until = DateTimeOffset.UtcNow.AddHours(1) });
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(4.9));
        Assert.Empty(_sent);
    }

    /// <summary>
    /// A group the window holds no event of counts 0 — so the dead-man's switch split by service
    /// fires for the one service that went quiet, while the one still talking stays Ok.
    /// </summary>
    [Fact]
    public async Task A_service_that_goes_quiet_counts_zero_and_fires_a_split_dead_mans_switch()
    {
        Write(_t0, "orders", 1);
        Write(_t0, "billing", 1);
        Write(_t0.AddMinutes(10), "billing", 1);
        var rule = Save(SplitRule("quiet", 1, b => { b.Filter = null; b.NoData = true; }));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.All(StateOf(rule).Groups!, g => Assert.Equal(AlertState.Ok, g.State));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(12));   // window [t0+7m, t0+12m]: billing only
        var groups = GroupsOf(StateOf(rule));
        Assert.Equal((AlertState.Firing, 0d), (groups["orders"].State, groups["orders"].Value!.Value));
        Assert.Equal(AlertState.Ok, groups["billing"].State);

        var sent = Assert.Single(_sent);
        Assert.Equal("orders", Assert.Single(sent.Groups).Label);
        Assert.Equal(0, sent.Value);
    }

    /// <summary>
    /// THE DEAD-MAN'S SWITCH WORKS (decision Р6). The flag was stored and never read: a rule with it
    /// on and the comparator left at its default fired when events DID arrive. It now means
    /// "count &lt; 1", whatever comparator and threshold were saved beside it.
    /// </summary>
    [Fact]
    public async Task The_dead_mans_switch_fires_when_no_event_arrives_and_resolves_when_one_does()
    {
        var rule = Save(new AlertRule
        {
            Id = "deadman", Name = "billing silent", Source = AlertSource.Log, Filter = "@service = 'billing'",
            NoData = true, Comparator = AlertComparator.GreaterOrEqual, Threshold = 1,
            Window = TimeSpan.FromMinutes(5), Cooldown = TimeSpan.Zero,
        });

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Equal((AlertState.Firing, 0d), (StateOf(rule).State, StateOf(rule).LastValue));

        Write(_t0.AddMinutes(20), "billing", 1);
        await _engine.FlushHotTierAsync();
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(21));
        Assert.Equal((AlertState.Ok, 1d), (StateOf(rule).State, StateOf(rule).LastValue));

        var history = _evaluator.GetHistory();
        Assert.Equal(new[] { AlertState.Ok, AlertState.Firing }, history.Select(h => h.State));
        Assert.All(history, h => Assert.Equal(1, h.Threshold));
    }

    /// <summary>
    /// A measure is the value of the Logs page's own select: the average the rule compares is the
    /// number <c>select avg(Elapsed) where …</c> gives over the same window.
    /// </summary>
    [Fact]
    public async Task A_measure_is_the_value_of_the_logs_page_select()
    {
        Write(_t0, "checkout", LogLevel.Information, 100);
        Write(_t0.AddSeconds(1), "checkout", LogLevel.Information, 200);
        Write(_t0.AddSeconds(2), "checkout", LogLevel.Information, 600);
        Write(_t0.AddSeconds(3), "orders", LogLevel.Information, 5000);
        var rule = Save(new AlertRule
        {
            Id = "avg", Name = "slow checkout", Source = AlertSource.Log, Filter = "@service = 'checkout'",
            Measure = new AlertMeasure { Kind = AlertMeasureKind.Avg, Property = "Elapsed" },
            Comparator = AlertComparator.GreaterThan, Threshold = 250, Window = TimeSpan.FromMinutes(5), Cooldown = TimeSpan.Zero,
        });
        var at = _t0.AddMinutes(1);

        var page = await new AggregationExecutor(_query, headerScan: _engine).ExecuteAsync(
            AggregationParser.Parse("select avg(Elapsed) where @service = 'checkout'"), at - rule.Window, at);
        Assert.Equal(300, Assert.Single(page.Rows).Values[0]);

        await _evaluator.EvaluateOnceAsync(at);
        Assert.Equal((AlertState.Firing, 300d), (StateOf(rule).State, StateOf(rule).LastValue));
    }

    /// <summary>
    /// The preview, the check and the history check read one value: the same reading of the same
    /// window, whichever of the three asks.
    /// </summary>
    [Fact]
    public async Task The_preview_the_check_and_the_history_check_read_the_same_values()
    {
        var at = DateTimeOffset.UtcNow;
        Write(at.AddMinutes(-20), "payments", 6);
        Write(at.AddMinutes(-20), "checkout", 2);
        var rule = Save(SplitRule("same", 3, b => b.Window = TimeSpan.FromHours(1)));

        var preview = await _evaluator.PreviewReadingAsync(rule);
        await _evaluator.EvaluateOnceAsync(at);
        var history = await _evaluator.BacktestAsync(rule, TimeSpan.FromHours(1));

        var fromPreview = preview.Values.ToDictionary(v => v.Group.Label, v => v.Value);
        var fromCheck   = GroupsOf(StateOf(rule)).ToDictionary(kv => kv.Key, kv => kv.Value.Value!.Value);
        Assert.Equal(new Dictionary<string, double> { ["payments"] = 6, ["checkout"] = 2 }, fromPreview);
        Assert.Equal(fromPreview, fromCheck);

        var last = history.Points[^1];
        Assert.Equal(6, last.Value);
        Assert.Equal(new[] { "payments", "checkout" }, history.Groups.Select(g => g.Label));
        Assert.Equal(new[] { 6d, 2d }, last.Groups.Select(v => v!.Value));
        Assert.Equal(1, history.Firings);
    }

    /// <summary>
    /// A rule saved under a parser that accepted its filter, which this one refuses, says so in its
    /// state — the list and the editor show it — and in the log once, not on every check. It keeps
    /// its state and is not evaluated.
    /// </summary>
    [Fact]
    public async Task A_filter_that_no_longer_parses_is_said_once_and_kept_in_the_state()
    {
        var rule = Save(new AlertRule
        {
            Id = "broken", Name = "broken", Source = AlertSource.Log, Filter = "@l = 'Error' and (Elapsed > )",
            Threshold = 1, Window = TimeSpan.FromMinutes(5),
        });

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));

        var s = StateOf(rule);
        Assert.False(string.IsNullOrEmpty(s.Error));
        Assert.Equal(DateTimeOffset.MinValue, s.EvaluatedAt);
        Assert.Single(_log.Lines, l => l.Contains("does not parse", StringComparison.Ordinal));
    }

    // ── Cost ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// One search slot serves a whole cycle — a plain count, a measure and a split rule take it once
    /// — and a server whose slots are all busy gets a cycle that reads nothing: the rules keep
    /// their state and nothing is sent, as with a store that cannot answer.
    /// </summary>
    [Fact]
    public async Task One_search_slot_serves_a_cycle_and_a_busy_server_skips_the_log_rules()
    {
        Write(_t0, "payments", 5);
        Save(new AlertRule { Id = "plain", Name = "plain", Source = AlertSource.Log, Filter = "@l = 'Error'", Threshold = 1 });
        Save(new AlertRule
        {
            Id = "measure", Name = "measure", Source = AlertSource.Log, Filter = "@l = 'Error'",
            Measure = new AlertMeasure { Kind = AlertMeasureKind.CountOf, Property = "Elapsed" }, Threshold = 1,
        });
        var split = Save(SplitRule("split", 3));

        var open = new CountingGate(grant: true);
        var granted = NewEvaluator(open);
        _more.Add(granted);
        await granted.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Equal((1, 1), (open.Entered, open.Released));
        Assert.All(granted.GetStates(), s => Assert.NotEqual(DateTimeOffset.MinValue, s.EvaluatedAt));

        // A second evaluator over the same database — it restores what the first one wrote — whose
        // server has no slot to give: its check changes nothing it restored.
        var shut = new CountingGate(grant: false);
        var refused = NewEvaluator(shut);
        _more.Add(refused);
        _sent.Clear();
        var before = refused.GetStates().ToDictionary(s => s.RuleId, s => (s.State, s.LastValue, s.EvaluatedAt));
        await refused.EvaluateOnceAsync(_t0.AddMinutes(2));
        var after = refused.GetStates().ToDictionary(s => s.RuleId, s => (s.State, s.LastValue, s.EvaluatedAt));

        Assert.Equal(1, shut.Entered);   // asked once for the cycle, not once per rule
        Assert.Equal(before, after);
        Assert.Equal(DateTimeOffset.MinValue, after[split.Id].EvaluatedAt);
        Assert.Empty(_sent);
        Assert.Contains(_log.Lines, l => l.Contains("search slot", StringComparison.Ordinal));
    }

    /// <summary>
    /// A rule tracks at most its <see cref="AlertRule.MaxGroups"/>: the worst groups take the slots,
    /// the rest past the threshold are counted — in the state and in the notification.
    /// </summary>
    [Fact]
    public async Task Groups_past_the_limit_are_counted_not_tracked()
    {
        Write(_t0, "a", 9);
        Write(_t0, "b", 8);
        Write(_t0, "c", 7);
        Write(_t0, "d", 6);
        var rule = Save(SplitRule("limit", 3, b => b.MaxGroups = 2));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));

        var s = StateOf(rule);
        Assert.Equal(new[] { "a", "b" }, s.Groups!.Select(g => g.Label));
        Assert.Equal(2, s.GroupsOverLimit);
        Assert.Equal(2, Assert.Single(_sent).GroupsOverLimit);
    }

    // ── Groups that change ───────────────────────────────────────────────────────

    /// <summary>
    /// A group of a measure that has no event has no value: it keeps its state for a while, and
    /// once it has been gone long enough a firing one resolves — "no data since …" — and is forgotten.
    /// </summary>
    [Fact]
    public async Task A_group_of_a_measure_that_goes_away_resolves_with_no_data()
    {
        Write(_t0, "payments", LogLevel.Information, 900);
        var rule = Save(SplitRule("gone", 500, b =>
        {
            b.Filter = null;
            b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Max, Property = "Elapsed" };
            b.Comparator = AlertComparator.GreaterThan;
        }));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Equal(AlertState.Firing, GroupsOf(StateOf(rule))["payments"].State);
        _sent.Clear();

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(8));    // no event, not gone yet: kept as it was
        var kept = GroupsOf(StateOf(rule))["payments"];
        Assert.Equal(AlertState.Firing, kept.State);
        Assert.Null(kept.Value);
        Assert.Empty(_sent);

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(20));   // a window counted at each check: ten minutes, gone
        Assert.Empty(StateOf(rule).Groups!);
        var resolved = Assert.Single(_sent);
        Assert.Equal(AlertState.Ok, resolved.State);
        Assert.StartsWith("no data since", Assert.Single(resolved.Groups).Note);
    }

    /// <summary>
    /// A new filter, measure or group-by means new groups: the old ones are forgotten, and a firing
    /// one is resolved — "rule changed" — in the history and at the channels, so the incident a
    /// receiver opened under its id is closed where it was opened.
    /// </summary>
    [Fact]
    public async Task Changing_the_group_by_resolves_the_firing_groups_and_forgets_them()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("regroup", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Equal(AlertState.Firing, StateOf(rule).State);
        _sent.Clear();

        Save(SplitRule("regroup", 3, b => b.GroupBy = ["@l"]));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));

        Assert.Equal(new[] { "Error" }, StateOf(rule).Groups!.Select(g => g.Label));
        var sent = _sent.ToArray();
        Assert.Equal(2, sent.Length);
        var closed = Assert.Single(sent[0].Groups);
        Assert.Equal((AlertState.Ok, "payments", "rule changed"), (sent[0].State, closed.Label, closed.Note));
        Assert.Equal((AlertState.Firing, "Error"), (sent[1].State, Assert.Single(sent[1].Groups).Label));
        Assert.Contains(_evaluator.GetHistory(), h => h.State == AlertState.Ok && h.Group == "payments");
    }

    /// <summary>A rule no longer split by groups closes its firing groups — "rule changed" — and goes on as one rule.</summary>
    [Fact]
    public async Task A_rule_that_stops_being_split_closes_its_firing_groups()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("unsplit", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        _sent.Clear();

        // The worst group's count now: one value for the rule, no incident per group.
        Save(SplitRule("unsplit", 3, b => { b.PerGroup = false; b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Count }; }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));

        var sent = _sent.ToArray();
        var closed = Assert.Single(sent, e => e.State == AlertState.Ok);
        Assert.Equal(("payments", "rule changed"), (Assert.Single(closed.Groups).Label, closed.Groups[0].Note));
        Assert.Contains(sent, e => e.State == AlertState.Firing && e.Groups.Count == 0);
        Assert.Null(StateOf(rule).Groups);
    }

    /// <summary>
    /// A rule split into groups closes the state it had as a whole — "rule changed" — and forgets
    /// it on disk too: undone, even after a restart, the rule starts afresh and says so, rather than
    /// taking up a firing state whose incident it had closed.
    /// </summary>
    [Fact]
    public async Task A_rule_that_becomes_split_closes_its_state_as_a_whole_and_it_does_not_come_back()
    {
        Write(_t0, "payments", 5);
        var whole = Save(SplitRule("whole", 3, b => { b.GroupBy = null; b.PerGroup = false; }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Equal(AlertState.Firing, StateOf(whole).State);
        _sent.Clear();

        Save(SplitRule("whole", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));
        var sent = _sent.ToArray();
        Assert.Equal(2, sent.Length);
        Assert.Equal((AlertState.Ok, "rule changed"), (sent[0].State, sent[0].Note));
        Assert.Empty(sent[0].Groups);
        Assert.Equal((AlertState.Firing, "payments"), (sent[1].State, Assert.Single(sent[1].Groups).Label));

        var restarted = NewEvaluator();
        _more.Add(restarted);
        _sent.Clear();
        Save(SplitRule("whole", 3, b => { b.GroupBy = null; b.PerGroup = false; }));
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(3));

        sent = _sent.ToArray();
        Assert.Contains(sent, e => e.State == AlertState.Ok && e.Groups.Count == 1 && e.Groups[0].Note == "rule changed");
        Assert.Contains(sent, e => e.State == AlertState.Firing && e.Groups.Count == 0);
    }

    /// <summary>
    /// A rule now split whose state as a whole could not be deleted deletes it with its next check,
    /// with no second resolve: a restart after that check does not take up the firing state the split
    /// closed, and resolve it again. The log says the delete did not go through.
    /// </summary>
    [Fact]
    public async Task A_rule_now_split_whose_state_as_a_whole_could_not_be_deleted_deletes_it_with_its_next_check()
    {
        Write(_t0, "payments", 5);
        var whole = Save(SplitRule("whole-kept", 3, b => { b.GroupBy = null; b.PerGroup = false; }));
        bool Stored() => _persist.LoadStates().Any(s => s.RuleId == whole.Id);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires as a whole: written
        Assert.True(Stored());
        _sent.Clear();

        Save(SplitRule("whole-kept", 3));
        RenameTable("alert_state", "alert_state_away");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // split now: its state as a whole resolved, its delete fails
        RenameTable("alert_state_away", "alert_state");
        var closed = Assert.Single(_sent, e => e.Groups.Count == 0);
        Assert.Equal((AlertState.Ok, "rule changed"), (closed.State, closed.Note));
        Assert.True(Stored());
        Assert.Single(_log.Lines, l => l.StartsWith(
            "Alert rule whole-kept: the delete of the state it had as a whole, now that it is split, did not go through; its next "
          + "check deletes it. 0 more of its writes", StringComparison.Ordinal));
        _sent.Clear();

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));   // deleted now, with nothing sent again
        Assert.DoesNotContain(_sent, e => e.Groups.Count == 0);
        Assert.False(Stored());

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(4));
        Assert.DoesNotContain(_sent, e => e.Groups.Count == 0);
        Assert.Equal(AlertState.Firing, restarted.GetStates().Single(s => s.RuleId == whole.Id).State);   // its group, restored
    }

    /// <summary>
    /// A split undone before the delete of the rule's state as a whole went through: the rule takes up
    /// that state closed — Ok, afresh — and its first check writes it over the row, though it does not
    /// change then. A restart after that check finds the rule Ok, and does not resolve it a second time.
    /// </summary>
    [Fact]
    public async Task A_split_undone_before_the_old_states_delete_went_through_writes_the_state_over_its_row()
    {
        Write(_t0, "payments", 5);
        var whole = Save(SplitRule("split-undone", 3, b => { b.GroupBy = null; b.PerGroup = false; }));
        AlertState? Stored() => _persist.LoadStates().Where(s => s.RuleId == whole.Id).Select(s => (AlertState?)s.State).SingleOrDefault();
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires as a whole: written
        Assert.Equal(AlertState.Firing, Stored());

        Save(SplitRule("split-undone", 3));
        RenameTable("alert_state", "alert_state_away");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // split now: resolved, its delete fails
        RenameTable("alert_state_away", "alert_state");
        Assert.Equal(AlertState.Firing, Stored());

        Save(SplitRule("split-undone", 3, b => { b.GroupBy = null; b.PerGroup = false; }));   // undone before the next check
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));   // the window holds nothing: Ok as it was taken up — written all the same
        Assert.Equal(AlertState.Ok, Stored());
        _sent.Clear();

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(8));
        Assert.DoesNotContain(_sent, e => e.Groups.Count == 0);
    }

    /// <summary>
    /// Saved before measures existed, a log rule could carry a group-by the API took and never read.
    /// It still counts its filter as a whole: a group-by makes groups only with a measure or a split.
    /// </summary>
    [Fact]
    public async Task A_log_rule_saved_with_a_group_by_and_no_measure_still_counts_its_filter_as_a_whole()
    {
        Write(_t0, "a", 3);
        Write(_t0, "b", 3);
        var legacy = Save(new AlertRule
        {
            Id = "legacy", Name = "legacy", Source = AlertSource.Log, Filter = "@l = 'Error'", GroupBy = ["@service"],
            Comparator = AlertComparator.GreaterOrEqual, Threshold = 5, Window = TimeSpan.FromMinutes(5),
            For = TimeSpan.Zero, Cooldown = TimeSpan.Zero,
        });
        Assert.True(legacy.IsPlainLogCount);

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));

        var s = StateOf(legacy);
        Assert.Equal((AlertState.Firing, 6d), (s.State, s.LastValue));   // 3 + 3, not the worst service's 3
        Assert.Null(s.Groups);
    }

    // ── Admission ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Under "count &lt; N" a service the window did not hold is at 0 — past the threshold, not the
    /// quietest group there is. A newcomer past the threshold takes the slot of a group that is not
    /// past it, never of the one that just went silent: that one fires.
    /// </summary>
    [Fact]
    public async Task A_count_group_the_window_did_not_hold_keeps_its_slot_under_a_less_than_rule()
    {
        Write(_t0, "a", 150);
        Write(_t0, "b", 150);
        var rule = Save(SplitRule("quiet", 100, b => { b.Comparator = AlertComparator.LessThan; b.MaxGroups = 2; }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.All(StateOf(rule).Groups!, g => Assert.Equal(AlertState.Ok, g.State));

        Write(_t0.AddMinutes(6), "b", 150);
        Write(_t0.AddMinutes(6), "x", 5);
        _sent.Clear();
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(8));   // "a" silent, "b" as before, "x" new with 5

        var groups = GroupsOf(StateOf(rule));
        Assert.Equal(AlertState.Firing, groups["a"].State);
        Assert.Equal(AlertState.Firing, groups["x"].State);
        Assert.False(groups.ContainsKey("b"));                     // Ok and not past the threshold: the one pushed out
        Assert.Equal(new[] { "a", "x" }, Assert.Single(_sent).Groups.Select(g => g.Label).Order());
    }

    // ── Restarts ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// A firing group of a measure is gone after ten minutes of checks that did not see it — and the
    /// time the server was down is not such time: after a restart the clock starts at the first check.
    /// Its note names its last sighting, which is written while it is seen.
    /// </summary>
    [Fact]
    public async Task A_restart_adds_no_time_to_a_groups_absence()
    {
        Write(_t0, "payments", LogLevel.Information, 900);
        var rule = Save(SplitRule("seen", 500, b =>
        {
            b.Filter = null;
            b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Max, Property = "Elapsed" };
            b.Comparator = AlertComparator.GreaterThan;
        }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));   // still seen
        _sent.Clear();

        var restarted = NewEvaluator();
        _more.Add(restarted);
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(20));   // seventeen minutes since it was seen, all of them down
        Assert.Equal(AlertState.Firing, restarted.GetStates().Single(s => s.RuleId == rule.Id).Groups!.Single().State);
        Assert.Empty(_sent);

        await restarted.EvaluateOnceAsync(_t0.AddMinutes(25));   // five minutes of checks that did not see it
        Assert.Empty(_sent);
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(30));   // ten
        var resolved = Assert.Single(_sent);
        Assert.Equal($"no data since {_t0.AddMinutes(3):HH:mm} UTC", Assert.Single(resolved.Groups).Note);
    }

    /// <summary>
    /// A read cut short may have missed a group, as the time a server was down may: its check adds no
    /// time to the group's absence. Whole reads after it, at 10 and at 14 — nine minutes since it,
    /// thirteen since the group was seen — keep the group; the one at 15, ten minutes after it,
    /// resolves it, "no data since" its last sighting.
    /// </summary>
    [Fact]
    public async Task A_read_cut_short_adds_no_time_to_a_groups_absence()
    {
        Write(_t0, "payments", LogLevel.Information, 900);
        var rule = Save(SplitRule("cut", 500, b =>
        {
            b.Filter = null;
            b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Max, Property = "Elapsed" };
            b.Comparator = AlertComparator.GreaterThan;
        }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        Assert.Equal(AlertState.Firing, GroupsOf(StateOf(rule))["payments"].State);
        _sent.Clear();

        var budget = _evaluator.RuleEvaluationBudget;
        _evaluator.RuleEvaluationBudget = TimeSpan.Zero;          // cut short at once
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(5));
        Assert.Equal("partial", StateOf(rule).Skipped?.Reason);
        _evaluator.RuleEvaluationBudget = budget;

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(10));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(14));
        Assert.Equal(AlertState.Firing, GroupsOf(StateOf(rule))["payments"].State);
        Assert.Empty(_sent);

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(15));
        var resolved = Assert.Single(_sent);
        Assert.Equal($"no data since {_t0.AddMinutes(1):HH:mm} UTC", Assert.Single(resolved.Groups).Note);
    }

    /// <summary>
    /// A read cut short stops the clock of a group's absence, and does not set it back: the time the
    /// checks that could see the group counted stays counted. Every other check cut short, two
    /// minutes apart: five minutes at the first whole read, two more at each one after — nine at the
    /// third, eleven at the fourth, and the group is gone. Set back at each read cut short, it was
    /// never gone.
    /// </summary>
    [Fact]
    public async Task Reads_cut_short_between_whole_ones_stop_a_groups_absence_and_do_not_set_it_back()
    {
        Write(_t0, "payments", LogLevel.Information, 900);
        var rule = Save(SplitRule("every-other", 500, b =>
        {
            b.Filter = null;
            b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Max, Property = "Elapsed" };
            b.Comparator = AlertComparator.GreaterThan;
        }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: seen for the last time
        _sent.Clear();

        var budget = _evaluator.RuleEvaluationBudget;
        for (int m = 6; m <= 16; m += 2)
        {
            bool whole = m % 4 == 2;   // 6, 10, 14 read whole; 8, 12, 16 are cut short
            _evaluator.RuleEvaluationBudget = whole ? budget : TimeSpan.Zero;
            await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(m));
            Assert.Equal(whole ? null : "partial", StateOf(rule).Skipped?.Reason);
        }
        _evaluator.RuleEvaluationBudget = budget;
        Assert.Empty(_sent);   // 5 + 2 + 2 = 9 minutes of checks that could see it
        Assert.Equal(AlertState.Firing, GroupsOf(StateOf(rule))["payments"].State);

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(18));   // 11
        var resolved = Assert.Single(_sent);
        Assert.Equal($"no data since {_t0.AddMinutes(1):HH:mm} UTC", Assert.Single(resolved.Groups).Note);
    }

    /// <summary>
    /// Checks that pass a rule by — no search slot here; a store that does not answer, a span read
    /// out of its budget, a filter that no longer parses and a check that failed pass it by the same
    /// way — add no time to a group's absence, as the time the server was down adds none. Seen at 1
    /// and at 4, passed by from 6 to 14, read whole at 15: one minute of checks that could see it, not
    /// eleven — kept; six at 20, nine at 23 — kept; ten at 24 — gone, "no data since" its last
    /// sighting. Counted, the run closed it at 15, the first check after it; moved on from the first
    /// sighting, at 23; held for the check at 15 too, it was still kept at 24.
    /// </summary>
    [Fact]
    public async Task Checks_that_pass_a_rule_by_add_no_time_to_a_groups_absence()
    {
        Write(_t0, "payments", LogLevel.Information, 900);
        Write(_t0.AddMinutes(3), "payments", LogLevel.Information, 900);
        var gate = new CountingGate(grant: true);
        var ev = NewEvaluator(gate);
        _more.Add(ev);
        var rule = Save(SplitRule("passed-by", 500, b =>
        {
            b.Filter = null;
            b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Max, Property = "Elapsed" };
            b.Comparator = AlertComparator.GreaterThan;
        }));
        AlertStateSnapshot State() => ev.GetStates().Single(s => s.RuleId == rule.Id);

        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        Assert.Equal(AlertState.Firing, GroupsOf(State())["payments"].State);
        await ev.EvaluateOnceAsync(_t0.AddMinutes(4));   // seen for the last time
        _sent.Clear();

        gate.Grant = false;                                // no slot: each check passes the rule by
        foreach (int m in new[] { 6, 9, 12, 14 })
            await ev.EvaluateOnceAsync(_t0.AddMinutes(m));
        Assert.Equal(new AlertSkip("busy", _t0.AddMinutes(6)), State().Skipped);
        gate.Grant = true;

        await ev.EvaluateOnceAsync(_t0.AddMinutes(15));   // read whole: one minute
        Assert.Null(State().Skipped);
        Assert.Empty(_sent);
        await ev.EvaluateOnceAsync(_t0.AddMinutes(20));   // six
        await ev.EvaluateOnceAsync(_t0.AddMinutes(23));   // nine
        Assert.Empty(_sent);
        Assert.Equal(AlertState.Firing, GroupsOf(State())["payments"].State);

        await ev.EvaluateOnceAsync(_t0.AddMinutes(24));   // ten
        var resolved = Assert.Single(_sent);
        Assert.Equal($"no data since {_t0.AddMinutes(4):HH:mm} UTC", Assert.Single(resolved.Groups).Note);
    }

    /// <summary>
    /// A quiet count group — Ok, and no longer in the window — is forgotten a day after it was last
    /// seen, the reads cut short in that day counted: a log count's absence is a 0 that a whole read
    /// decides, not an absence a read cut short could hide (CanGoUnseen), so such a read does not hold
    /// the day back as it holds back the absence of a measure's group.
    /// </summary>
    [Fact]
    public async Task A_quiet_count_group_is_forgotten_a_day_after_it_was_last_seen_reads_cut_short_counted()
    {
        Write(_t0, "payments", 5);
        Write(_t0, "orders", 1);
        var rule = Save(SplitRule("quiet", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // both seen: payments fires, orders is Ok
        Assert.Equal(AlertState.Ok, GroupsOf(StateOf(rule))["orders"].State);

        var budget = _evaluator.RuleEvaluationBudget;
        _evaluator.RuleEvaluationBudget = TimeSpan.Zero;          // half a day on, a read cut short
        await _evaluator.EvaluateOnceAsync(_t0.AddHours(12));
        Assert.Equal("partial", StateOf(rule).Skipped?.Reason);
        _evaluator.RuleEvaluationBudget = budget;

        await _evaluator.EvaluateOnceAsync(_t0.AddHours(24));    // a day less a minute since it was seen
        Assert.Contains("orders", GroupsOf(StateOf(rule)).Keys);
        await _evaluator.EvaluateOnceAsync(_t0.AddHours(24).AddMinutes(2));
        Assert.DoesNotContain("orders", GroupsOf(StateOf(rule)).Keys);
    }

    /// <summary>
    /// A check that could not see a group holds its absence for the check's own stretch only — the
    /// time since the check before it, but no earlier than the watch began. After a restart the
    /// first check passes the rule by (no search slot), and the next is cut short: the watch begins
    /// there, at 22, and nothing is held — not the two minutes since the check before, which the
    /// watch did not yet hold. Gone after ten minutes of checks that could see it: kept at 27 and at
    /// 31, gone at 33, "no data since" its last sighting.
    /// </summary>
    [Fact]
    public async Task A_restored_group_first_read_by_a_check_cut_short_is_gone_ten_minutes_after_it()
    {
        Write(_t0, "payments", LogLevel.Information, 900);
        var rule = Save(SplitRule("late", 500, b =>
        {
            b.Filter = null;
            b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Max, Property = "Elapsed" };
            b.Comparator = AlertComparator.GreaterThan;
        }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: seen for the last time
        _sent.Clear();

        var gate = new CountingGate(grant: false);
        var restarted = NewEvaluator(gate);
        _more.Add(restarted);
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(20));   // no slot: the rule is passed by
        Assert.Equal(DateTimeOffset.MinValue, restarted.GetStates().Single(s => s.RuleId == rule.Id).EvaluatedAt);

        gate.Grant = true;
        var budget = restarted.RuleEvaluationBudget;
        restarted.RuleEvaluationBudget = TimeSpan.Zero;          // read, cut short at once
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(22));
        Assert.Equal("partial", restarted.GetStates().Single(s => s.RuleId == rule.Id).Skipped?.Reason);
        restarted.RuleEvaluationBudget = budget;

        await restarted.EvaluateOnceAsync(_t0.AddMinutes(27));   // five minutes since 22
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(31));   // nine
        Assert.Empty(_sent);

        await restarted.EvaluateOnceAsync(_t0.AddMinutes(33));   // eleven
        var resolved = Assert.Single(_sent);
        Assert.Equal($"no data since {_t0.AddMinutes(1):HH:mm} UTC", Assert.Single(resolved.Groups).Note);
    }

    /// <summary>
    /// One check adds no more than its window to a group's absence: a pause of the process — here
    /// the ten minutes that make a group gone, between two checks — counts as the five its window
    /// covers, and the group is kept. The checks after it count their stretches in full: nine
    /// minutes at 15 — kept; ten at 16 — gone, "no data since" its last sighting.
    /// </summary>
    [Fact]
    public async Task A_pause_between_two_checks_adds_no_more_than_a_window_to_a_groups_absence()
    {
        Write(_t0, "payments", LogLevel.Information, 900);
        var rule = Save(SplitRule("paused", 500, b =>
        {
            b.Filter = null;
            b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Max, Property = "Elapsed" };
            b.Comparator = AlertComparator.GreaterThan;
        }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));    // fires: seen for the last time
        _sent.Clear();

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(11));   // ten minutes on in one step: five counted
        Assert.Equal(AlertState.Firing, GroupsOf(StateOf(rule))["payments"].State);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(15));   // nine
        Assert.Empty(_sent);

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(16));   // ten
        var resolved = Assert.Single(_sent);
        Assert.Equal($"no data since {_t0.AddMinutes(1):HH:mm} UTC", Assert.Single(resolved.Groups).Note);
    }

    /// <summary>
    /// Checks that follow each other count their stretches in full, however much longer than the
    /// window the time between them is: with checks eleven minutes apart and a window of five, the
    /// check after the group's last sighting counts all eleven — gone, "no data since" that sighting —
    /// not only the five its window covers, which would keep the group one more check, twenty-two
    /// minutes in all.
    /// </summary>
    [Fact]
    public async Task Checks_further_apart_than_the_window_count_their_whole_stretch_to_a_groups_absence()
    {
        AlertEvaluator ev;
        AlertEvaluator.EvalIntervalForTest.Value = TimeSpan.FromMinutes(11);
        try { ev = NewEvaluator(); }
        finally { AlertEvaluator.EvalIntervalForTest.Value = null; }
        _more.Add(ev);
        Write(_t0, "payments", LogLevel.Information, 900);
        var rule = Save(SplitRule("sparse", 500, b =>
        {
            b.Filter = null;
            b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Max, Property = "Elapsed" };
            b.Comparator = AlertComparator.GreaterThan;
        }));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));    // fires: seen for the last time
        _sent.Clear();

        await ev.EvaluateOnceAsync(_t0.AddMinutes(12));   // the next check, eleven minutes on: eleven counted
        var resolved = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, $"no data since {_t0.AddMinutes(1):HH:mm} UTC"), (resolved.State, Assert.Single(resolved.Groups).Note));
        Assert.Empty(ev.GetStates().Single(s => s.RuleId == rule.Id).Groups!);
    }

    // ── Rows ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// An acknowledgement made while a check writes the rule's rows waits for that write and goes
    /// after it: the check's row of the group, taken before the acknowledgement, does not overwrite
    /// it, and a restart finds the group acknowledged.
    /// </summary>
    [Fact]
    public async Task An_acknowledgement_made_while_a_check_writes_is_written_after_it()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("ack-in-check", 3, b => b.For = TimeSpan.FromMinutes(1)));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // Pending
        var pending = GroupsOf(StateOf(rule))["payments"];
        Assert.Equal(AlertState.Pending, pending.State);

        Task<bool>? ack = null;
        Thread? acking = null;
        _evaluator._onAckGroupsFoundForTest = _ => Volatile.Write(ref acking, Thread.CurrentThread);
        _evaluator._onCheckRowsTakenForTest = _ =>
        {
            _evaluator._onCheckRowsTakenForTest = null;
            ack = Task.Run(() => _evaluator.Acknowledge(rule.Id, "ops", pending.Id));
            UntilParkedOrDone(ack, () => Volatile.Read(ref acking));   // one not held back writes its row now, before the check's
        };
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // Firing: its row taken, and it is acknowledged
        _evaluator._onAckGroupsFoundForTest = null;
        Assert.True(await ack!.WaitAsync(TimeSpan.FromSeconds(10)));

        var restarted = NewEvaluator();
        _more.Add(restarted);
        var group = Assert.Single(restarted.GetStates().Single(s => s.RuleId == rule.Id).Groups!);
        Assert.Equal((AlertState.Firing, "ops"), (group.State, group.AckedBy));
    }

    /// <summary>
    /// A check that comes while an acknowledgement writes waits for it: the check — the rule edited
    /// so that its window no longer holds the group — resolves the group "rule changed" and deletes
    /// its row after the acknowledgement wrote it. No row brings the group back after a restart, and
    /// nothing closes it a second time.
    /// </summary>
    [Fact]
    public async Task A_check_that_comes_while_an_acknowledgement_writes_deletes_the_row_after_it()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("ack-then-close", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        string id = GroupsOf(StateOf(rule))["payments"].Id;
        _sent.Clear();

        Save(SplitRule("ack-then-close", 3, b => b.Filter = "@l = 'Error' and @service = 'nowhere'"));
        Task? check = null;
        Thread? checking = null;
        _evaluator._onCheckAtGateForTest = _ => Volatile.Write(ref checking, Thread.CurrentThread);
        _evaluator._onAckRowsTakenForTest = _ =>
        {
            check = Task.Run(() => _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2)));
            UntilParkedOrDone(check, () => Volatile.Read(ref checking));   // one not held back deletes the row now, before the acknowledgement writes it
        };
        Assert.True(_evaluator.Acknowledge(rule.Id, "ops", id));
        _evaluator._onAckRowsTakenForTest = null;
        await check!.WaitAsync(TimeSpan.FromSeconds(10));
        _evaluator._onCheckAtGateForTest = null;

        var closed = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, "rule changed"), (closed.State, Assert.Single(closed.Groups).Note));
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
        _sent.Clear();

        var restarted = NewEvaluator();
        _more.Add(restarted);
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.Empty(_sent);
        Assert.Empty(restarted.GetStates().Single(s => s.RuleId == rule.Id).Groups!);
    }

    /// <summary>
    /// An acknowledgement that found the rule's groups before a cycle dropped them — the rule
    /// disabled — and comes to write after the drop writes nothing: it answers that there was
    /// nothing to acknowledge, and no row of the disabled rule comes back.
    /// </summary>
    [Fact]
    public async Task An_acknowledgement_that_comes_after_the_rules_groups_were_dropped_writes_nothing()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("ack-after-drop", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        string id = GroupsOf(StateOf(rule))["payments"].Id;

        Save(SplitRule("ack-after-drop", 3, b => b.Enabled = false));
        _evaluator._onAckGroupsFoundForTest = _ =>
        {
            _evaluator._onAckGroupsFoundForTest = null;
            // The cycle runs on another thread and this one waits for it: it drops the groups and
            // deletes their rows before the acknowledgement takes the rule's writer's turn.
            Assert.True(Task.Run(() => _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2))).Wait(TimeSpan.FromSeconds(10)));
        };
        Assert.False(_evaluator.Acknowledge(rule.Id, "ops", id));
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
    }

    /// <summary>
    /// An acknowledgement whose write did not go through is in effect all the same — it answers as
    /// one that was written — and the log says that a restart before the rule's next check loses
    /// it. That check writes the group whole, its state unchanged, and a restart after it finds the
    /// group acknowledged.
    /// </summary>
    [Fact]
    public async Task An_acknowledgement_whose_write_failed_is_written_by_the_next_check()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("ack-unwritten", 3));
        AlertGroupStateRow StoredRow() => Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id).Row;
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        string id = GroupsOf(StateOf(rule))["payments"].Id;

        RenameTable("alert_group_state", "alert_group_state_away");
        Assert.True(_evaluator.Acknowledge(rule.Id, "ops", id));   // its write cannot go through
        RenameTable("alert_group_state_away", "alert_group_state");
        Assert.Single(_log.Lines, l => l.StartsWith(
            $"Alert rule {rule.Id}: the acknowledgement of 1 group(s) could not be written. It is in effect; the rule's next "
          + "check writes it, and a restart before then loses it", StringComparison.Ordinal));
        Assert.Equal("ops", GroupsOf(StateOf(rule))["payments"].AckedBy);
        Assert.Null(StoredRow().AckedBy);

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // no change of state: written all the same
        Assert.Equal("ops", StoredRow().AckedBy);

        var restarted = NewEvaluator();
        _more.Add(restarted);
        Assert.Equal("ops", Assert.Single(restarted.GetStates().Single(s => s.RuleId == rule.Id).Groups!).AckedBy);
    }

    /// <summary>
    /// A check's write that did not go through is written again by the next check — every group it
    /// wrote, not only one whose row was not there yet: a group gone from Pending to Firing, whose
    /// row still says Pending, is written Firing by the next check, and a restart after it does not
    /// fire the group again.
    /// </summary>
    [Fact]
    public async Task A_change_of_state_whose_write_failed_is_written_by_the_next_check()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("rewritten", 3, b => b.For = TimeSpan.FromMinutes(1)));
        AlertGroupStateRow StoredRow() => Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id).Row;
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // Pending: its row written
        Assert.Equal(AlertState.Pending, StoredRow().State);

        RenameTable("alert_group_state", "alert_group_state_away");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // Firing; its row cannot be written
        RenameTable("alert_group_state_away", "alert_group_state");
        Assert.Equal(AlertState.Firing, Assert.Single(_sent).State);
        Assert.Equal(AlertState.Pending, StoredRow().State);

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));   // no change of state: written all the same
        Assert.Equal(AlertState.Firing, StoredRow().State);
        _sent.Clear();

        var restarted = NewEvaluator();
        _more.Add(restarted);
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(4));
        Assert.Empty(_sent);
        Assert.Equal(AlertState.Firing, Assert.Single(restarted.GetStates().Single(s => s.RuleId == rule.Id).Groups!).State);
    }

    /// <summary>
    /// A delete that did not go through is done by the next check: the row of a group an edit of the
    /// rule closed while the store refused the write goes with the next check, which has nothing of
    /// its own to write, and a restart after it does not close the group a second time.
    /// </summary>
    [Fact]
    public async Task A_delete_whose_write_failed_is_done_by_the_next_check()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("undeleted", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        _sent.Clear();

        Save(SplitRule("undeleted", 3, b => b.Filter = "@l = 'Error' and @service = 'nowhere'"));
        RenameTable("alert_group_state", "alert_group_state_away");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // closed, "rule changed"; its row cannot be deleted
        RenameTable("alert_group_state_away", "alert_group_state");
        Assert.Equal("rule changed", Assert.Single(Assert.Single(_sent).Groups).Note);
        Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
        _sent.Clear();

        var restarted = NewEvaluator();
        _more.Add(restarted);
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(4));
        Assert.Empty(_sent);
    }

    /// <summary>
    /// A group a check writes and forgets — a count group resolved by the check that finds it quiet
    /// for a day — leaves no row: the check deletes it and does not write it back, its key short or
    /// longer than 256 characters.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_group_resolved_and_forgotten_by_one_check_leaves_no_row(bool longKey)
    {
        string service = longKey ? "svc-" + new string('x', 300) : "payments";
        Write(_t0, service, 5);
        var rule = Save(SplitRule("resolved-and-forgotten", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
        _sent.Clear();

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1).AddHours(24));   // 0, and quiet for a day: resolved and forgotten
        Assert.Equal(AlertState.Ok, Assert.Single(_sent).State);
        Assert.Empty(StateOf(rule).Groups!);
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
    }

    /// <summary>
    /// An edit of a rule no check saw before a restart is not taken for the definition its groups
    /// were tracked under: each row says its own, and the restart holds the groups of another — and
    /// says so — for the first check to close: the firing one resolved "rule changed", the quiet one
    /// dropped too, and no row is left of either.
    /// </summary>
    [Fact]
    public async Task An_edit_no_check_saw_before_a_restart_closes_the_groups_tracked_before_it()
    {
        Write(_t0, "payments", 5);
        Write(_t0, "orders", 1);
        var rule = Save(SplitRule("edited-while-down", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // payments fires, orders is Ok: both written
        Assert.Equal(2, _persist.LoadGroupStates().Count(r => r.RuleId == rule.Id));
        _sent.Clear();

        Save(SplitRule("edited-while-down", 3, b => b.Filter = "@l = 'Error' and @service = 'nowhere'"));
        var restarted = NewEvaluator();
        _more.Add(restarted);
        Assert.Single(_log.Lines, l => l.Contains("edited-while-down: 2 group(s), 1 of them firing", StringComparison.Ordinal)
                                    && l.Contains("2 tracked under its definition before an edit no check saw", StringComparison.Ordinal));

        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));
        var closed = Assert.Single(_sent);
        var group = Assert.Single(closed.Groups);
        Assert.Equal((AlertState.Ok, "payments", "rule changed"), (closed.State, group.Label, group.Note));
        Assert.Empty(restarted.GetStates().Single(s => s.RuleId == rule.Id).Groups!);
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
    }

    /// <summary>
    /// A row whose key cannot be read is skipped by the restart, which names its rule and group, and
    /// left on disk; the check that takes the group in again — firing again, its state unknown —
    /// replaces the row whole, key and all, and a restart after it restores the group from it.
    /// </summary>
    [Fact]
    public async Task A_row_whose_key_cannot_be_read_is_said_and_replaced_by_the_groups_next_write()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("unreadable-key", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        string id = IdBefore("payments");
        SetKeyJson(rule.Id, id, "{not json");
        _sent.Clear();

        var restarted = NewEvaluator();
        _more.Add(restarted);
        Assert.Single(_log.Lines, l => l.Contains($"Alert rule unreadable-key: the stored state of its group {id} cannot be read", StringComparison.Ordinal));

        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));
        var fired = Assert.Single(_sent);
        Assert.Equal((AlertState.Firing, id), (fired.State, Assert.Single(fired.Groups).Id));
        var row = Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id).Row;
        Assert.Equal((id, AlertState.Firing), (row.GroupId, row.State));
        Assert.Equal(new[] { "payments" }, row.Key);
        _sent.Clear();

        var again = NewEvaluator();
        _more.Add(again);
        await again.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.Empty(_sent);
        Assert.Equal(id, Assert.Single(again.GetStates().Single(s => s.RuleId == rule.Id).Groups!).Id);
    }

    /// <summary>
    /// A rule disabled while the store refuses the delete of its groups' rows has them deleted by
    /// the next cycle.
    /// </summary>
    [Fact]
    public async Task The_rows_a_disabled_rule_could_not_delete_go_with_the_next_cycle()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("disabled", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        Save(SplitRule("disabled", 3, b => b.Enabled = false));

        RenameTable("alert_group_state", "alert_group_state_away");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // its groups dropped; their rows cannot be deleted
        RenameTable("alert_group_state_away", "alert_group_state");
        Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
    }

    /// <summary>
    /// A deleted rule whose rows the store refuses to delete: the refusal is said once a minute,
    /// counting every try since — the drop's own, and the retry at the end of each cycle — and the
    /// retry deletes them once the store takes it. The rule is forgotten then, a cycle later: not
    /// before, or a rule whose rows wait would be said at every cycle.
    /// </summary>
    [Fact]
    public async Task A_deleted_rules_rows_the_store_refuses_to_delete_are_said_once_a_minute_and_the_rule_forgotten_once_they_go()
    {
        var time = new ManualTimeProvider();
        var ev = NewEvaluator(time: time);
        _more.Add(ev);
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("gone", 3));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        _store.Delete(rule.Id);
        List<string> Said() => [.. _log.Lines.Where(l => l.StartsWith("Alert rule gone: the delete of its groups' rows did not go through", StringComparison.Ordinal))];

        RenameTable("alert_group_state", "alert_group_state_away");
        try
        {
            await ev.EvaluateOnceAsync(_t0.AddMinutes(2));   // its groups dropped: the delete fails, and so does the cycle's retry
            await ev.EvaluateOnceAsync(_t0.AddMinutes(3));   // the retry fails again, within the minute
            Assert.Equal(
                "Alert rule gone: the delete of its groups' rows did not go through; it is done again at the end of every cycle while "
              + "the rule tracks no groups, or by the first write of the groups it tracks anew. 0 more of its writes to the alert "
              + "store failed since the last such line. Said at most once a minute per rule", Assert.Single(Said()));

            time.Advance(TimeSpan.FromMinutes(1));
            await ev.EvaluateOnceAsync(_t0.AddMinutes(4));
            Assert.Equal(2, Said().Count);
            Assert.Contains(". 2 more of its writes", Said()[1]);   // the retries of the two cycles before
        }
        finally { RenameTable("alert_group_state_away", "alert_group_state"); }
        Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
        Assert.True(ev.UnwrittenWarnedForTest(rule.Id));

        await ev.EvaluateOnceAsync(_t0.AddMinutes(5));   // the retry goes through
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
        await ev.EvaluateOnceAsync(_t0.AddMinutes(6));   // and the rule, its rows gone, is forgotten
        Assert.False(ev.UnwrittenWarnedForTest(rule.Id));
        Assert.Equal(2, Said().Count);
    }

    /// <summary>
    /// A rule enabled again — under another filter — before a refused delete of its rows went
    /// through: the first write of the groups it tracks anew deletes every old row first, so only
    /// the groups it tracks now have rows, and a restart closes none of the old ones.
    /// </summary>
    [Fact]
    public async Task A_rule_enabled_again_before_its_rows_could_be_deleted_drops_them_with_its_first_write()
    {
        Write(_t0, "payments", 5);
        Write(_t0, "orders", 5);
        var rule = Save(SplitRule("re-enabled", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // both fire: two rows
        Save(SplitRule("re-enabled", 3, b => b.Enabled = false));
        RenameTable("alert_group_state", "alert_group_state_away");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // dropped; the delete fails
        RenameTable("alert_group_state_away", "alert_group_state");

        Save(SplitRule("re-enabled", 3, b => b.Filter = "@l = 'Error' and @service = 'payments'"));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));   // payments, tracked anew: its write drops the old rows first
        Assert.Equal(IdBefore("payments"), Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id).Row.GroupId);
        _sent.Clear();

        var restarted = NewEvaluator();
        _more.Add(restarted);
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(4));
        Assert.Empty(_sent);
    }

    /// <summary>
    /// A row whose key cannot be read is replaced whole by its group's next write even when the store
    /// refuses the first write that replaces it: the next check deletes the row and writes it again,
    /// key and all — not only its state over the key that cannot be read — and a restart after it
    /// restores the group, with nothing to say of its key.
    /// </summary>
    [Fact]
    public async Task A_row_whose_key_cannot_be_read_is_replaced_whole_after_the_write_that_was_to_replace_it_failed()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("unreadable-twice", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        string id = IdBefore("payments");
        SetKeyJson(rule.Id, id, "{not json");
        bool Unreadable() => _log.Lines.Any(l => l.Contains($"the stored state of its group {id} cannot be read", StringComparison.Ordinal));

        var restarted = Restart();
        Assert.True(Unreadable());
        _log.Lines.Clear();
        RenameTable("alert_group_state", "alert_group_state_away");
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));   // taken in again, firing: its replacing write fails
        RenameTable("alert_group_state_away", "alert_group_state");
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(3));   // written again: the row replaced whole
        Assert.Equal(new[] { "payments" }, Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id).Row.Key);
        _sent.Clear();

        var again = Restart();
        Assert.False(Unreadable());
        await again.EvaluateOnceAsync(_t0.AddMinutes(4));
        Assert.Empty(_sent);
        Assert.Equal(id, Assert.Single(again.GetStates().Single(s => s.RuleId == rule.Id).Groups!).Id);
    }

    /// <summary>
    /// A rule enabled again whose old rows could not be deleted drops them with its first write — and
    /// when the store refuses that write too, with the next: the old rows go before the groups it
    /// tracks anew are written, only those have rows, and a restart closes none of the old ones.
    /// </summary>
    [Fact]
    public async Task A_rule_enabled_again_drops_its_old_rows_with_the_first_write_that_goes_through()
    {
        Write(_t0, "payments", 5);
        Write(_t0, "orders", 5);
        var rule = Save(SplitRule("re-enabled-twice", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // both fire: two rows
        Save(SplitRule("re-enabled-twice", 3, b => b.Enabled = false));
        RenameTable("alert_group_state", "alert_group_state_away");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // dropped; the delete fails

        Save(SplitRule("re-enabled-twice", 3, b => b.Filter = "@l = 'Error' and @service = 'payments'"));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));   // payments, tracked anew: its write, which drops the old rows, fails
        RenameTable("alert_group_state_away", "alert_group_state");
        Assert.Equal(2, _persist.LoadGroupStates().Count(r => r.RuleId == rule.Id));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(4));   // the next write drops them first
        Assert.Equal(IdBefore("payments"), Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id).Row.GroupId);
        _sent.Clear();

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(5));
        Assert.Empty(_sent);
    }

    /// <summary>
    /// A rule keeps no more than so many rows to delete one by one while the store refuses its writes
    /// (UndeletedLimit): past them its next write that goes through deletes every row of the rule but
    /// the ones of the groups it tracks — one sweep, not a list that grows with every group forgotten.
    /// </summary>
    [Fact]
    public async Task Past_the_rows_a_rule_keeps_to_delete_its_next_write_deletes_every_row_but_its_groups()
    {
        _evaluator.UndeletedLimit = 1;
        Write(_t0, "payments", 5);
        Write(_t0, "orders", 5);
        Write(_t0, "billing", 5);
        var rule = Save(SplitRule("sweep", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // three fire: three rows
        Assert.Equal(3, _persist.LoadGroupStates().Count(r => r.RuleId == rule.Id));

        // Another filter: the three are closed, "rule changed", and forgotten; billing is tracked anew.
        Save(SplitRule("sweep", 3, b => b.Filter = "@l = 'Error' and @service = 'billing'"));
        RenameTable("alert_group_state", "alert_group_state_away");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // its write fails: three rows to delete, past one
        RenameTable("alert_group_state_away", "alert_group_state");
        Assert.Equal(1, _evaluator.UndeletedCountForTest(rule.Id));   // billing's old row only, which its write replaces

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));   // the sweep: only billing's row is left
        var row = Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id).Row;
        Assert.Equal((IdBefore("billing"), AlertState.Firing), (row.GroupId, row.State));
        Assert.Equal(0, _evaluator.UndeletedCountForTest(rule.Id));
    }

    /// <summary>
    /// A sweep leaves the rows a restart could not read: after a rollback, the build that wrote one
    /// reads it again. Only the rows of the groups the rule forgot go, and the sweep is done once —
    /// the writes after it delete row by row again.
    /// </summary>
    [Fact]
    public async Task A_sweep_leaves_the_rows_a_restart_could_not_read_and_is_done_once()
    {
        Write(_t0, "payments", 5);
        Write(_t0, "orders", 5);
        Write(_t0, "billing", 5);
        var rule = Save(SplitRule("sweep-unread", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // three fire: three rows
        string unread = IdBefore("orders");
        SetKeyJson(rule.Id, unread, "{not json");

        var restarted = Restart();   // orders' row cannot be read: left on disk, not a group
        restarted.UndeletedLimit = 1;
        Save(SplitRule("sweep-unread", 3, b => b.Filter = "@l = 'Error' and @service = 'billing'"));
        RenameTable("alert_group_state", "alert_group_state_away");
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));   // payments and billing closed and forgotten, billing tracked anew: the write fails
        RenameTable("alert_group_state_away", "alert_group_state");
        Assert.True(restarted.SweepForTest(rule.Id));

        await restarted.EvaluateOnceAsync(_t0.AddMinutes(3));   // the sweep: payments' row goes, orders' is left
        var unreadable = new List<(string RuleId, string GroupId)>();
        Assert.Equal(IdBefore("billing"), Assert.Single(_persist.LoadGroupStates(unreadable), r => r.RuleId == rule.Id).Row.GroupId);
        Assert.Equal((rule.Id, unread), Assert.Single(unreadable));
        Assert.False(restarted.SweepForTest(rule.Id));
    }

    /// <summary>
    /// A store that refuses a rule's writes is said once a minute for the rule, with the rule's name
    /// and how many of its writes failed since the last such line — not at every check — and the
    /// count starts over at each line.
    /// </summary>
    [Fact]
    public async Task A_store_that_refuses_a_rules_writes_is_said_once_a_minute_with_how_many_failed_since()
    {
        var time = new ManualTimeProvider();
        var ev = NewEvaluator(time: time);
        _more.Add(ev);
        Write(_t0, "payments", 5);
        Save(SplitRule("refused", 3, b => b.For = TimeSpan.FromMinutes(10)));
        List<string> Said() => [.. _log.Lines.Where(l => l.StartsWith("Alert rule refused: a check's write of its groups' rows did not go through", StringComparison.Ordinal))];

        RenameTable("alert_group_state", "alert_group_state_away");
        try
        {
            for (int i = 1; i <= 3; i++) await ev.EvaluateOnceAsync(_t0.AddMinutes(i));   // Pending: each check writes, and fails
            Assert.Equal(
                "Alert rule refused: a check's write of its groups' rows did not go through; its next check writes them again, whole, "
              + "and deletes the rows this one was to delete. 0 more of its writes to the alert store failed since the last such line. "
              + "Said at most once a minute per rule", Assert.Single(Said()));

            time.Advance(TimeSpan.FromMinutes(1));
            await ev.EvaluateOnceAsync(_t0.AddMinutes(4));
            Assert.Equal(2, Said().Count);
            Assert.Contains(". 2 more of its writes", Said()[1]);

            time.Advance(TimeSpan.FromMinutes(1));
            await ev.EvaluateOnceAsync(_t0.AddMinutes(5));
            Assert.Contains(". 0 more of its writes", Said()[2]);
        }
        finally { RenameTable("alert_group_state_away", "alert_group_state"); }
        Assert.DoesNotContain(_log.Lines, l => l.StartsWith("Failed to persist", StringComparison.Ordinal));
    }

    /// <summary>
    /// A rule not split whose firing could not be written — its row still says Pending — is written
    /// by its next check, though its state does not change then: a restart after that check finds it
    /// firing and does not fire it a second time. The log says the write did not go through.
    /// </summary>
    [Fact]
    public async Task A_rules_own_firing_whose_write_failed_is_written_by_its_next_check()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("plain-fire", 3, b => { b.GroupBy = null; b.PerGroup = false; b.For = TimeSpan.FromMinutes(1); }));
        AlertState Stored() => _persist.LoadStates().Single(s => s.RuleId == rule.Id).State;
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // Pending: written
        Assert.Equal(AlertState.Pending, Stored());

        RenameTable("alert_state", "alert_state_away");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // Firing: its write fails
        RenameTable("alert_state_away", "alert_state");
        Assert.Equal(AlertState.Firing, Assert.Single(_sent).State);
        Assert.Equal(AlertState.Pending, Stored());
        Assert.Single(_log.Lines, l => l.StartsWith(
            "Alert rule plain-fire: the write of its state did not go through; its next check that decides it writes it again. "
          + "0 more of its writes", StringComparison.Ordinal));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));   // firing as it was: written all the same
        Assert.Equal(AlertState.Firing, Stored());
        _sent.Clear();

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(4));
        Assert.Empty(_sent);
        Assert.Equal(AlertState.Firing, restarted.GetStates().Single(s => s.RuleId == rule.Id).State);
    }

    /// <summary>
    /// The same for a resolve: a rule not split whose resolve could not be written is written Ok by its
    /// next check, and a restart after it does not resolve the rule a second time.
    /// </summary>
    [Fact]
    public async Task A_rules_own_resolve_whose_write_failed_is_written_by_its_next_check()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("plain-ok", 3, b => { b.GroupBy = null; b.PerGroup = false; }));
        AlertState Stored() => _persist.LoadStates().Single(s => s.RuleId == rule.Id).State;
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: written
        Assert.Equal(AlertState.Firing, Stored());
        _sent.Clear();

        RenameTable("alert_state", "alert_state_away");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));   // the window holds nothing: resolved, its write fails
        RenameTable("alert_state_away", "alert_state");
        Assert.Equal(AlertState.Ok, Assert.Single(_sent).State);
        Assert.Equal(AlertState.Firing, Stored());

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(8));   // Ok as it was: written all the same
        Assert.Equal(AlertState.Ok, Stored());
        _sent.Clear();

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(9));
        Assert.Empty(_sent);
    }

    /// <summary>
    /// A row an earlier build wrote says no definition: a restart takes its group as tracked under the
    /// rule as it is, and the rule's first check writes that definition's hash into the row — even
    /// for a group that check does not change, a log count firing as it was, whose row nothing else
    /// writes. So an edit seen by no check before a later restart closes the group then, "rule
    /// changed", as it closes a group this build wrote.
    /// </summary>
    [Fact]
    public async Task A_row_without_a_definitions_hash_gets_it_from_the_first_check_and_a_later_unseen_edit_closes_its_group()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("hashless", 3));
        string? HashInRow() => Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id).Row.Definition;
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written, with its definition's hash
        ForgetDefinitionHashes(rule.Id);                         // as a build before the hash wrote it
        Assert.Null(HashInRow());
        _sent.Clear();

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));    // firing as it was: nothing to send, the row written all the same
        Assert.Empty(_sent);
        Assert.NotNull(HashInRow());

        Save(SplitRule("hashless", 3, b => b.Filter = "@l = 'Error' and @service = 'payments'"));   // seen by no check before the restart
        var again = Restart();
        await again.EvaluateOnceAsync(_t0.AddMinutes(3));
        var closed = Assert.Single(Assert.Single(_sent, e => e.State == AlertState.Ok).Groups);
        Assert.Equal(("payments", "rule changed"), (closed.Label, closed.Note));
    }

    /// <summary>
    /// A restart as the server makes one reads the rules again from the store — not the objects a
    /// test saved: the log rule read back — its filter, its measure, its keys — gives the definition
    /// its groups' rows were written under, so they go on under their ids, firing, with nothing to
    /// send, and none is "rule changed".
    /// </summary>
    [Fact]
    public async Task A_log_rules_groups_go_on_after_a_restart_that_reads_the_rule_again()
    {
        Write(_t0, "payments", LogLevel.Error, 900);
        Write(_t0, "orders", LogLevel.Error, 700);
        var rule = Save(SplitRule("reread", 500, b =>
        {
            b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Max, Property = "Elapsed" };
            b.Comparator = AlertComparator.GreaterThan;
        }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // both fire
        var before = GroupsOf(StateOf(rule));
        Assert.Equal(2, before.Count);
        _sent.Clear();

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));

        Assert.Empty(_sent);
        var after = restarted.GetStates().Single(s => s.RuleId == rule.Id).Groups!.ToDictionary(g => g.Label);
        foreach (var label in new[] { "payments", "orders" })
            Assert.Equal((before[label].Id, AlertState.Firing), (after[label].Id, after[label].State));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("no longer stand for a group", StringComparison.Ordinal));
    }

    // ── A rule disabled or deleted (#180) ────────────────────────────────────────

    /// <summary>
    /// A rule not split, disabled while it fires: the next cycle resolves it — "rule disabled" — in
    /// the history and at its channels, and forgets its state, its row with it. The cycles after it
    /// find nothing to close, a restart neither, and the rule enabled again starts afresh: its first
    /// check that sees the breach announces it.
    /// </summary>
    [Fact]
    public async Task A_rule_disabled_while_it_fires_is_resolved_rule_disabled_once_and_forgotten()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("off", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        Assert.NotNull(StoredState(rule));
        _sent.Clear();

        Save(WholeRule("off", 3, b => b.Enabled = false));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));
        var closed = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, "rule disabled", 5d, 0), (closed.State, closed.Note, closed.Value, closed.Groups.Count));
        var history = _evaluator.GetHistory();
        Assert.Equal((rule.Id, AlertState.Ok), (history[0].RuleId, history[0].State));
        Assert.Null(StoredState(rule));
        Assert.Equal(AlertState.Ok, StateOf(rule).State);
        _sent.Clear();

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));
        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.Empty(_sent);

        Save(WholeRule("off", 3));   // enabled again
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(4));
        Assert.Equal(AlertState.Firing, Assert.Single(_sent).State);
    }

    /// <summary>
    /// A rule split by groups, disabled while two of its groups fire: one notification resolves both
    /// — "rule disabled" each — the history says so per group, and their rows go.
    /// </summary>
    [Fact]
    public async Task A_split_rule_disabled_resolves_each_firing_group_rule_disabled()
    {
        Write(_t0, "payments", 5);
        Write(_t0, "orders", 4);
        Write(_t0, "auth", 1);
        var rule = Save(SplitRule("off-split", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // payments and orders fire
        _sent.Clear();

        Save(SplitRule("off-split", 3, b => b.Enabled = false));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));
        var closed = Assert.Single(_sent);
        Assert.Equal(AlertState.Ok, closed.State);
        Assert.Equal(new[] { ("orders", "rule disabled"), ("payments", "rule disabled") },
            closed.Groups.Select(g => (g.Label, g.Note!)).Order());
        Assert.Equal(new[] { "orders", "payments" },
            _evaluator.GetHistory().Where(h => h.State == AlertState.Ok).Select(h => h.Group!).Order());
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
    }

    /// <summary>
    /// A rule not split, deleted while it fires — saved after the evaluator started, so only the
    /// cycles read it: the next cycle resolves it — "rule deleted" — through the rule as the last
    /// check read it, which the store no longer holds, and its row goes. Nothing is sent after.
    /// </summary>
    [Fact]
    public async Task A_rule_deleted_while_it_fires_is_resolved_rule_deleted_as_the_last_check_read_it()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("gone-whole", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        _sent.Clear();

        Assert.True(_store.Delete(rule.Id));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));
        var closed = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, "rule deleted", rule.Id), (closed.State, closed.Note, closed.Rule.Id));
        Assert.Equal((rule.Id, AlertState.Ok), (_evaluator.GetHistory()[0].RuleId, _evaluator.GetHistory()[0].State));
        Assert.Null(StoredState(rule));
        _sent.Clear();

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.Empty(_sent);
    }

    /// <summary>A rule split by groups, deleted while a group fires: the group is resolved, "rule deleted", and its row goes.</summary>
    [Fact]
    public async Task A_split_rule_deleted_resolves_each_firing_group_rule_deleted()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("gone-split", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // payments fires
        _sent.Clear();

        Assert.True(_store.Delete(rule.Id));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));
        var closed = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, "payments", "rule deleted"), (closed.State, Assert.Single(closed.Groups).Label, closed.Groups[0].Note));
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
    }

    /// <summary>
    /// A rule deleted after a restart, before the first cycle: it is closed with the rule as the
    /// store held it at the start — no cycle has read it yet.
    /// </summary>
    [Fact]
    public async Task A_rule_deleted_before_the_first_cycle_after_a_restart_is_closed_as_the_store_held_it_then()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("gone-early", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        var restarted = Restart();
        Assert.True(_store.Delete(rule.Id));
        _sent.Clear();

        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));
        var closed = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, "rule deleted"), (closed.State, closed.Note));
        Assert.Null(StoredState(rule));
    }

    /// <summary>
    /// A rule deleted after the last check before a stop: the restart does not know it — its channels
    /// are gone with it — so its firing state is dropped with nothing sent, its row with it, and the
    /// log names the rule and says its receivers' incident stays open.
    /// </summary>
    [Fact]
    public async Task A_rule_deleted_before_a_stop_no_check_saw_is_dropped_with_nothing_sent_and_said()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("gone-unseen", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        Assert.True(_store.Delete(rule.Id));   // and the server stops before the next cycle
        _sent.Clear();

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Empty(_sent);
        Assert.Null(StoredState(rule));
        Assert.Single(_log.Lines, l => l.StartsWith(
            "Alert rule gone-unseen is deleted, and 1 incident(s) of it were firing, or open at a receiver, in the state the server started with", StringComparison.Ordinal));

        await restarted.EvaluateOnceAsync(_t0.AddMinutes(3));   // said once
        Assert.Single(_log.Lines, l => l.StartsWith("Alert rule gone-unseen is deleted", StringComparison.Ordinal));
    }

    /// <summary>
    /// A rule disabled while the store refuses the delete of its state: it is resolved once, the log
    /// says the delete did not go through, and the next cycle deletes the row with nothing sent again.
    /// </summary>
    [Fact]
    public async Task A_disabled_rule_whose_state_could_not_be_deleted_deletes_it_at_the_next_cycle_with_nothing_sent_again()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("off-kept", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        _sent.Clear();

        Save(WholeRule("off-kept", 3, b => b.Enabled = false));
        RenameTable("alert_state", "alert_state_away");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // resolved; the delete of its row fails
        RenameTable("alert_state_away", "alert_state");
        Assert.Equal((AlertState.Ok, "rule disabled"), (Assert.Single(_sent).State, _sent.Single().Note));
        Assert.NotNull(StoredState(rule));
        Assert.Single(_log.Lines, l => l.StartsWith(
            "Alert rule off-kept: the delete of its state, now that it is disabled, did not go through; every cycle does it again "
          + "while it is disabled, and its first check writes its state over the row if it is enabled again before then. "
          + "0 more of its writes", StringComparison.Ordinal));
        _sent.Clear();

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.Empty(_sent);
        Assert.Null(StoredState(rule));
    }

    /// <summary>
    /// A rule disabled while it fires, and the server stopped before a cycle saw it — as at the
    /// upgrade from a release that kept a disabled rule's state on disk: the restart takes the state
    /// back, and its first cycle resolves it, "rule disabled", and deletes its row.
    /// </summary>
    [Fact]
    public async Task A_rule_disabled_before_a_stop_no_check_saw_is_resolved_rule_disabled_after_the_restart()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("off-unseen", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        Save(WholeRule("off-unseen", 3, b => b.Enabled = false));   // and the server stops before the next cycle
        _sent.Clear();

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));
        var closed = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, "rule disabled", 5d), (closed.State, closed.Note, closed.Value));
        Assert.Null(StoredState(rule));
    }

    /// <summary>The same for a rule split by groups: its firing group is resolved after the restart, "rule disabled", and its rows go.</summary>
    [Fact]
    public async Task A_split_rule_disabled_before_a_stop_no_check_saw_resolves_its_firing_group_after_the_restart()
    {
        Write(_t0, "payments", 5);
        Write(_t0, "auth", 1);
        var rule = Save(SplitRule("off-split-unseen", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // payments fires, auth is tracked: their rows written
        Save(SplitRule("off-split-unseen", 3, b => b.Enabled = false));
        _sent.Clear();

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));
        var closed = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, "payments", "rule disabled"), (closed.State, Assert.Single(closed.Groups).Label, closed.Groups[0].Note));
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
    }

    /// <summary>
    /// A rule deleted while the store refuses the delete of its state: it is resolved once, "rule
    /// deleted", the log says the delete did not go through, and the next cycle deletes the row —
    /// through the rule as last read, kept while its state is — with nothing sent again.
    /// </summary>
    [Fact]
    public async Task A_deleted_rule_whose_state_could_not_be_deleted_deletes_it_at_the_next_cycle_with_nothing_sent_again()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("gone-kept", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        _sent.Clear();

        Assert.True(_store.Delete(rule.Id));
        RenameTable("alert_state", "alert_state_away");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // resolved; the delete of its row fails
        RenameTable("alert_state_away", "alert_state");
        Assert.Equal((AlertState.Ok, "rule deleted"), (Assert.Single(_sent).State, _sent.Single().Note));
        Assert.Equal(AlertState.Firing, StoredState(rule)!.State);
        Assert.Single(_log.Lines, l => l.StartsWith(
            "Alert rule gone-kept: the delete of its state, now that it is deleted, did not go through; every cycle does it again, "
          + "with nothing sent again, and a restart before then, which does not know the rule, drops the row with nothing sent. "
          + "0 more of its writes", StringComparison.Ordinal));
        _sent.Clear();

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.Empty(_sent);
        Assert.Null(StoredState(rule));
        Assert.DoesNotContain(_log.Lines, l => l.StartsWith("Alert rule gone-kept is deleted", StringComparison.Ordinal));
    }

    /// <summary>
    /// A rule enabled again before the delete of its state went through: the state left in memory —
    /// closed, Ok — is written over the row by its first check, though that check changes nothing,
    /// so no restart takes back the incident the disable resolved.
    /// </summary>
    [Fact]
    public async Task A_rule_enabled_again_before_its_states_delete_went_through_writes_its_state_over_the_row()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("off-on", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written

        Save(WholeRule("off-on", 3, b => b.Enabled = false));
        RenameTable("alert_state", "alert_state_away");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // resolved, "rule disabled"; the delete of its row fails
        RenameTable("alert_state_away", "alert_state");
        Assert.Equal(AlertState.Firing, StoredState(rule)!.State);
        _sent.Clear();

        Save(WholeRule("off-on", 3));   // enabled again, the errors over
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));   // Ok, as the state left in memory: written all the same
        Assert.Empty(_sent);
        Assert.Equal(AlertState.Ok, StoredState(rule)!.State);

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(8));
        Assert.Empty(_sent);   // no firing row taken back, so nothing resolved again
    }

    /// <summary>
    /// A split rule deleted while the end of a cycle closes the deleted rules — after it looked for
    /// them, before it let go of the rules it read that are gone: that cycle does not see it, and the
    /// next one closes it, "rule deleted", through the rule as the checks last read it — not as a rule
    /// this run never read, with nothing sent.
    /// </summary>
    [Fact]
    public async Task A_rule_deleted_while_a_cycle_closes_the_deleted_ones_is_closed_by_the_next_cycle()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("gone-late", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // payments fires
        _sent.Clear();

        _evaluator._onDeletedRulesClosedForTest = () =>
        {
            _evaluator._onDeletedRulesClosedForTest = null;
            Assert.True(_store.Delete(rule.Id));
        };
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // checked; deleted after the cycle looked for deleted rules
        Assert.Empty(_sent);

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));
        var closed = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, "payments", "rule deleted"), (closed.State, Assert.Single(closed.Groups).Label, closed.Groups[0].Note));
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
        Assert.DoesNotContain(_log.Lines, l => l.StartsWith("Alert rule gone-late is deleted", StringComparison.Ordinal));
    }

    // ── A rule the store could not read (#203) ───────────────────────────────────

    /// <summary>
    /// A rule whose row this build cannot read — one a later build wrote, or a damaged row, or one
    /// that reads as no rule — is not taken as deleted: its firing state stays on disk as it is,
    /// nothing is sent, and the log names the rule once. A build that reads the rule again takes its
    /// incident back.
    /// </summary>
    [Theory]
    [InlineData("damaged")]
    [InlineData("null")]
    public async Task A_rule_whose_row_does_not_parse_is_not_taken_as_deleted_its_state_is_kept_and_nothing_sent(string unreadable)
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("unread", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        var row = StoredState(rule);
        var data = DamageRuleRow(rule.Id, unreadable);
        _sent.Clear();

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.Empty(_sent);
        AssertSameRow(row, StoredState(rule));
        Assert.Single(_log.Lines, l => l.StartsWith(
            "Alert rule unread has a state on disk, and is not among the rules this server could read", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Lines, l => l.StartsWith("Alert rule unread is deleted", StringComparison.Ordinal));

        WriteRuleRow(rule.Id, data);   // a build that reads it again
        var again = Restart();
        Assert.Equal(AlertState.Firing, again.GetStates().Single(s => s.RuleId == rule.Id).State);
    }

    /// <summary>
    /// When the read of the rules fails at the start — here at a row with no id, ahead of every other
    /// — no rule it did not reach is taken as deleted: the firing group of a split rule keeps its row,
    /// nothing is sent, and the log names the rule once.
    /// </summary>
    [Fact]
    public async Task A_rule_the_failed_read_of_the_rules_did_not_reach_is_not_taken_as_deleted()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("unreached", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // payments fires: its row written
        var rows = GroupRowsOf(rule);
        Assert.Single(rows);
        BreakTheReadOfRules();
        _sent.Clear();

        var restarted = Restart();
        Assert.Empty(_store.GetAll());
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.Empty(_sent);
        Assert.Equal(rows, GroupRowsOf(rule));
        Assert.Single(_log.Lines, l => l.StartsWith(
            "Alert rule unreached has a state on disk, and is not among the rules this server could read", StringComparison.Ordinal));
    }

    /// <summary>
    /// A rule whose row did not parse, deleted by its id after the start, is deleted: what it had goes
    /// at the next cycle with nothing sent — its channels are not known — as what a deleted rule this
    /// run never read had goes, and the log names it.
    /// </summary>
    [Fact]
    public async Task A_rule_whose_row_did_not_parse_deleted_by_its_id_is_dropped_as_a_deleted_one()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("unread-gone", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written
        DamageRuleRow(rule.Id);
        var restarted = Restart();
        Assert.True(_store.Delete(rule.Id));
        _sent.Clear();

        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Empty(_sent);
        Assert.Null(StoredState(rule));
        Assert.Single(_log.Lines, l => l.StartsWith("Alert rule unread-gone is deleted, and 1 incident(s)", StringComparison.Ordinal));
    }

    /// <summary>
    /// A rule the store could not read keeps no other from being taken as deleted: with the read of
    /// the rules whole, a rule deleted after the last check before the stop is dropped, said and with
    /// nothing sent, beside the one whose row did not parse, which is kept as it was.
    /// </summary>
    [Fact]
    public async Task A_rule_deleted_before_a_stop_is_dropped_beside_one_the_store_could_not_read()
    {
        Write(_t0, "payments", 5);
        var gone = Save(WholeRule("gone-beside", 3));
        var unread = Save(WholeRule("unread-beside", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // both fire
        Assert.True(_store.Delete(gone.Id));                      // after the last check before the stop
        DamageRuleRow(unread.Id);
        var kept = StoredState(unread);
        _sent.Clear();

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));

        Assert.Empty(_sent);
        Assert.Null(StoredState(gone));
        Assert.Single(_log.Lines, l => l.Contains("Alert rule gone-beside is deleted, and 1 incident(s) of it were firing", StringComparison.Ordinal));
        AssertSameRow(kept, StoredState(unread));
        Assert.Single(_log.Lines, l => l.Contains("Alert rule unread-beside has a state on disk", StringComparison.Ordinal));
    }

    // ── What closes an incident under a silence (#203, #204) ─────────────────────

    /// <summary>
    /// The resolve of an incident whose trigger went out goes out under a silence of the rule and under
    /// a maintenance window, whatever made it — the rule disabled, deleted, or split now, which closes
    /// the state it had as a whole, or a check, the errors over: nothing after it would close the
    /// incident a receiver opened. It is in the history. What the silence muted whole:
    /// <see cref="A_close_goes_through_a_silence_when_something_of_its_incident_was_heard"/>.
    /// </summary>
    [Theory]
    [InlineData("disable", "rule")]
    [InlineData("disable", "maintenance")]
    [InlineData("delete", "rule")]
    [InlineData("delete", "maintenance")]
    [InlineData("split", "rule")]
    [InlineData("split", "maintenance")]
    [InlineData("check", "rule")]
    [InlineData("check", "maintenance")]
    public async Task A_rules_close_goes_out_under_a_silence_its_trigger_went_out_before(string act, string mute)
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("muted-whole", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: announced
        _sent.Clear();
        Mute(rule, mute);

        switch (act)
        {
            case "disable": Save(WholeRule("muted-whole", 3, b => b.Enabled = false)); break;
            case "delete":  Assert.True(_store.Delete(rule.Id)); break;
            case "split":   Save(SplitRule("muted-whole", 3)); break;   // the state it had as a whole is closed; payments fires, muted
        }
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(act == "check" ? 7 : 2));   // "check": the errors are over

        Assert.Contains(_evaluator.GetHistory(), h => h.RuleId == rule.Id && h.Group is null && h.State == AlertState.Ok);
        var closed = Assert.Single(_sent);
        string? note = act switch { "disable" => "rule disabled", "delete" => "rule deleted", "check" => null, _ => "rule changed" };
        Assert.Equal((AlertState.Ok, note, 0), (closed.State, closed.Note, closed.Groups.Count));
    }

    /// <summary>
    /// The same for a rule split by groups, under a silence of the rule, a silence of the firing group
    /// alone, and a maintenance window: its firing group is resolved by the act — the rule disabled,
    /// deleted, no longer split, or given a new filter, which closes the groups tracked under the old
    /// one, whether a check saw the edit before a restart or the first check after it, which finds the
    /// group's row tracked under the old one (stale); a filter that no longer takes the group, so the
    /// incident is not going on (one that takes it again: below) — or by a check, the errors over.
    /// </summary>
    [Theory]
    [InlineData("disable", "rule")]
    [InlineData("disable", "group")]
    [InlineData("disable", "maintenance")]
    [InlineData("delete", "rule")]
    [InlineData("delete", "group")]
    [InlineData("delete", "maintenance")]
    [InlineData("unsplit", "rule")]
    [InlineData("unsplit", "group")]
    [InlineData("unsplit", "maintenance")]
    [InlineData("edit", "rule")]
    [InlineData("edit", "group")]
    [InlineData("edit", "maintenance")]
    [InlineData("edit-unseen", "rule")]
    [InlineData("edit-unseen", "group")]
    [InlineData("edit-unseen", "maintenance")]
    [InlineData("check", "rule")]
    [InlineData("check", "group")]
    [InlineData("check", "maintenance")]
    public async Task A_groups_close_goes_out_under_a_silence_its_trigger_went_out_before(string act, string mute)
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("muted-split", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // payments fires: announced
        _sent.Clear();
        Mute(rule, mute, GroupsOf(StateOf(rule))["payments"].Id);   // kept on disk, as the silences and the windows are

        var ev = _evaluator;
        switch (act)
        {
            case "disable": Save(SplitRule("muted-split", 3, b => b.Enabled = false)); break;
            case "delete":  Assert.True(_store.Delete(rule.Id)); break;
            case "unsplit": Save(WholeRule("muted-split", 3)); break;                 // its groups are closed; it fires as a whole
            case "edit":    Save(SplitRule("muted-split", 3, b => b.Filter = Elsewhere)); break;   // the groups tracked under the old filter are closed
            case "edit-unseen":                                                       // a stop before any check saw the edit
                Save(SplitRule("muted-split", 3, b => b.Filter = Elsewhere));
                ev = Restart();
                Assert.Single(_log.Lines, l => l.Contains("muted-split: 1 group(s), 1 of them firing", StringComparison.Ordinal)
                                            && l.Contains("1 tracked under its definition before an edit no check saw", StringComparison.Ordinal));
                break;
        }
        await ev.EvaluateOnceAsync(_t0.AddMinutes(act == "check" ? 7 : 2));   // "check": the errors are over

        Assert.Contains(ev.GetHistory(), h => h.RuleId == rule.Id && h.Group == "payments" && h.State == AlertState.Ok);
        var closed = Assert.Single(_sent, e => e.State == AlertState.Ok);
        string? note = act switch { "disable" => "rule disabled", "delete" => "rule deleted", "check" => null, _ => "rule changed" };
        Assert.Equal(("payments", note), (Assert.Single(closed.Groups).Label, closed.Groups[0].Note));
    }

    /// <summary>A filter that takes no group the tests write: an edit to it closes every group, and takes none again.</summary>
    private const string Elsewhere = "@l = 'Error' and @service = 'nowhere'";

    /// <summary>
    /// A rule split by groups given a new filter with its keys kept: its firing group is closed, "rule
    /// changed", and the same check takes it again under the same id. Taken again pending or firing,
    /// its incident goes on at the receivers: under a silence of the rule or of the group, or a
    /// maintenance window, the close keeps to it with the new trigger, and nothing is sent — the
    /// incident stays open, as the group is — and the group's own resolve closes it, one taken again
    /// pending that goes back to normal before it fires too (#204), as it would under the silence
    /// (<see cref="A_pending_group_that_has_an_incident_open_closes_it_under_the_silence_however_it_ends"/>).
    /// Taken again quiet, the close goes through: its trigger went out. With no silence the
    /// close goes, then the new trigger. The same for an edit no check saw before a restart, whose
    /// group the first check after it finds stale.
    /// </summary>
    [Theory]
    [MemberData(nameof(KeysKeptCases))]
    public async Task A_rule_changed_with_its_keys_kept_keeps_the_incident_of_a_group_taken_again_under_a_silence(string mute, bool unseen, string taken)
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("keys-kept", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // payments fires: announced
        _sent.Clear();
        if (mute != "none") Mute(rule, mute, GroupsOf(StateOf(rule))["payments"].Id);   // kept on disk

        // A new filter, the same keys: payments is taken again firing, pending (For), or quiet (a threshold above it).
        Save(SplitRule("keys-kept", taken == "quiet" ? 10 : 3, b =>
        {
            b.Filter = null;
            if (taken == "pending") b.For = TimeSpan.FromMinutes(5);
        }));
        var ev = _evaluator;
        if (unseen)
        {
            ev = Restart();
            Assert.Single(_log.Lines, l => l.Contains("keys-kept: 1 group(s), 1 of them firing", StringComparison.Ordinal)
                                        && l.Contains("1 tracked under its definition before an edit no check saw", StringComparison.Ordinal));
        }
        await ev.EvaluateOnceAsync(_t0.AddMinutes(2));

        var again = Assert.Single(ev.GetStates().Single(s => s.RuleId == rule.Id).Groups!);
        Assert.Equal(("payments", taken switch { "firing" => AlertState.Firing, "pending" => AlertState.Pending, _ => AlertState.Ok }),
                     (again.Label, again.State));
        Assert.Contains(ev.GetHistory(), h => h.RuleId == rule.Id && h.Group == "payments" && h.State == AlertState.Ok);   // the close, heard or not
        (AlertState, string?)[] heard = (mute, taken) switch
        {
            ("none", "firing") => [(AlertState.Ok, "rule changed"), (AlertState.Firing, null)],
            ("none", _) or (_, "quiet") => [(AlertState.Ok, "rule changed")],
            _ => [],
        };
        Assert.Equal(heard, _sent.Select(e => (e.State, Assert.Single(e.Groups).Note)));

        _sent.Clear();
        Unmute(ev, mute);
        await ev.EvaluateOnceAsync(_t0.AddMinutes(7));   // the errors are over
        if (taken == "firing" || taken == "pending" && mute != "none")
        {
            var resolved = Assert.Single(_sent);   // the group's own resolve closes the incident that went on
            Assert.Equal((AlertState.Ok, "payments", (string?)null), (resolved.State, Assert.Single(resolved.Groups).Label, resolved.Groups[0].Note));
        }
        else Assert.Empty(_sent);   // closed by the edit already: pending, with no silence, or quiet
    }

    public static TheoryData<string, bool, string> KeysKeptCases()
    {
        var data = new TheoryData<string, bool, string>();
        foreach (var mute in new[] { "none", "rule", "group", "maintenance" })
            foreach (bool unseen in new[] { false, true })
                foreach (var taken in new[] { "firing", "pending", "quiet" })
                    data.Add(mute, unseen, taken);
        return data;
    }

    /// <summary>
    /// What one check closes goes to the channels as one notice, and each group in it is heard or not
    /// on its own: under a silence of the rule, the close of a group whose trigger went out before it —
    /// restored stale, its row's id no longer given by its key — goes through, and the resolve of
    /// another, which fired under the silence, at the same check, keeps to it.
    /// </summary>
    [Fact]
    public async Task One_checks_closes_under_a_silence_are_heard_each_on_its_own()
    {
        Write(_t0, "payments", 5);
        Write(_t0.AddMinutes(1.5), "orders", 5);
        var rule = Save(SplitRule("one-notice", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // payments fires: announced
        var ids = GroupsOf(StateOf(rule)).ToDictionary(kv => kv.Key, kv => kv.Value.Id);
        Mute(rule, "rule");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // orders fires: muted
        SetGroupRowId(rule.Id, ids["payments"], "0123456789abcdef");   // its key no longer gives the id it is tracked by
        _sent.Clear();

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(7));   // the errors are over: payments is closed stale, orders resolves

        var closed = Assert.Single(_sent);
        Assert.Equal(AlertState.Ok, closed.State);
        var heard = Assert.Single(closed.Groups);
        Assert.Equal(("0123456789abcdef", "payments", "rule changed"), (heard.Id, heard.Label, heard.Note));
        Assert.Contains(restarted.GetHistory(), h => h.RuleId == rule.Id && h.Group == "orders" && h.State == AlertState.Ok);
    }

    /// <summary>
    /// The one place that decides what goes through a silence (#203, #204): the close of an incident a
    /// receiver has open and that does not go on under the same id, and nothing else — not a trigger, a
    /// re-send or an escalation.
    /// </summary>
    [Theory]
    [InlineData(AlertState.Ok, false, true, true)]
    [InlineData(AlertState.Ok, false, false, false)]
    [InlineData(AlertState.Ok, true, true, false)]
    [InlineData(AlertState.Ok, true, false, false)]
    [InlineData(AlertState.Firing, false, true, false)]
    [InlineData(AlertState.Firing, false, false, false)]
    [InlineData(AlertState.Pending, false, true, false)]
    public void Only_the_close_of_an_incident_a_receiver_has_open_goes_through_a_silence(AlertState state, bool goesOn, bool open, bool passes) =>
        Assert.Equal(passes, AlertEvaluator.PassesSilence(state, goesOn, open));

    // ── A rule's own incident across a restart (#180) ────────────────────────────

    /// <summary>
    /// A rule not split keeps its acknowledgement across a restart: the row has it as soon as it is
    /// made, the restarted rule shows it, and the check after the restart neither re-sends the rule
    /// nor escalates it, though both are due.
    /// </summary>
    [Fact]
    public async Task A_rules_acknowledgement_survives_a_restart_and_keeps_it_from_being_resent_or_escalated()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("acked", 3, b => { b.Repeat = TimeSpan.FromMinutes(1); b.Escalate = TimeSpan.FromMinutes(2); }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        Assert.True(_evaluator.Acknowledge(rule.Id, "ops"));
        Assert.Equal("ops", StoredState(rule)!.AckedBy);
        _sent.Clear();

        var restarted = Restart();
        var state = restarted.GetStates().Single(s => s.RuleId == rule.Id);
        Assert.Equal((AlertState.Firing, "ops"), (state.State, state.AckedBy));
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(4));   // a re-send and the escalation due: neither, acknowledged
        Assert.Empty(_sent);
    }

    /// <summary>
    /// An acknowledgement withdrawn is withdrawn on disk too: after a restart the rule is not
    /// acknowledged, and its re-send goes.
    /// </summary>
    [Fact]
    public async Task A_rules_withdrawn_acknowledgement_stays_withdrawn_after_a_restart()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("unacked", 3, b => b.Repeat = TimeSpan.FromMinutes(1)));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        Assert.True(_evaluator.Acknowledge(rule.Id, "ops"));
        Assert.True(_evaluator.Unacknowledge(rule.Id));
        Assert.Null(StoredState(rule)!.AckedBy);
        _sent.Clear();

        var restarted = Restart();
        Assert.Null(restarted.GetStates().Single(s => s.RuleId == rule.Id).AckedBy);
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.False(Assert.Single(_sent).IsEscalation);   // the re-send
    }

    /// <summary>
    /// A rule's escalation is counted from when it began firing, across a restart — not from the
    /// restart — and an escalated rule is not escalated again after one.
    /// </summary>
    [Fact]
    public async Task A_rules_escalation_is_counted_from_when_it_began_firing_and_not_repeated_after_a_restart()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("escalated", 3, b => b.Escalate = TimeSpan.FromMinutes(2)));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: firing since minute 1
        _sent.Clear();

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(3));   // two minutes firing, one since the restart
        Assert.True(Assert.Single(_sent).IsEscalation);
        _sent.Clear();

        var again = Restart();
        await again.EvaluateOnceAsync(_t0.AddMinutes(4));
        Assert.Empty(_sent);
    }

    /// <summary>
    /// A row whose incident began to fire before its condition began to hold holds another
    /// incident's acknowledgement — an earlier release, rolled back to, wrote the state of the next
    /// incident over the row and left the columns it does not know as they were — so it is taken as
    /// that release's row: not acknowledged, and its re-send goes.
    /// </summary>
    [Fact]
    public async Task A_rows_acknowledgement_of_an_earlier_incident_is_not_taken_as_the_one_of_the_incident_it_holds()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("rolled-back", 3, b => b.Repeat = TimeSpan.FromMinutes(1)));
        Assert.True(_persist.SaveState(new AlertStateRow(rule.Id, AlertState.Firing, 5,
            Pending: _t0.AddMinutes(3), Fired: _t0.AddMinutes(3), Evaluated: _t0.AddMinutes(3),
            FiringSince: _t0, AckedAt: _t0.AddMinutes(1), AckedBy: "ops", Escalated: true), out _));

        var restarted = Restart();
        Assert.Null(restarted.GetStates().Single(s => s.RuleId == rule.Id).AckedBy);
        _sent.Clear();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(4));
        Assert.False(Assert.Single(_sent).IsEscalation);   // the re-send, not held back
    }

    /// <summary>
    /// A firing row that says nothing of when its incident began — a release before #180 wrote it — is
    /// taken as begun at the restart that reads it, and the rule's first check writes that, though its
    /// state does not change: the next restart takes the incident back with that beginning — the one
    /// its escalation is counted from — and does not begin it again.
    /// </summary>
    [Fact]
    public async Task An_incident_an_earlier_release_began_is_taken_as_begun_at_the_restart_and_the_first_check_writes_that()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("carried", 3, b => b.Escalate = TimeSpan.FromHours(2)));
        Assert.True(_persist.SaveState(new AlertStateRow(rule.Id, AlertState.Firing, 5,
            Pending: _t0, Fired: _t0, Evaluated: _t0, FiringSince: null, AckedAt: null, AckedBy: null, Escalated: false), out _));

        var before = DateTimeOffset.UtcNow;
        var first = Restart();
        var after = DateTimeOffset.UtcNow;
        await first.EvaluateOnceAsync(_t0.AddMinutes(1));   // no change of state, nothing due: written all the same
        Assert.Empty(_sent);
        var begun = StoredState(rule)!.FiringSince;
        Assert.NotNull(begun);
        Assert.InRange(begun.Value, before, after);

        var second = Restart();
        await second.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Equal(begun, StoredState(rule)!.FiringSince);   // its incident, as written: not begun again
    }

    /// <summary>
    /// A rule resolved before a restart is taken back as it is — no incident, so no beginning — and
    /// the escalation of its next incident is counted from when that one began, not from the restart.
    /// (A cooldown of a minute: the store reads a cooldown of 0 back as its default, 15 minutes.)
    /// </summary>
    [Fact]
    public async Task A_rule_resolved_before_a_restart_counts_its_next_incidents_escalation_from_when_it_began()
    {
        Write(_t0, "payments", 5);
        Write(_t0.AddMinutes(8), "payments", 5);
        var rule = Save(WholeRule("again-later", 3, b => { b.Escalate = TimeSpan.FromMinutes(1); b.Cooldown = TimeSpan.FromMinutes(1); }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));   // the errors over: resolved, its row Ok
        Assert.Equal(AlertState.Ok, StoredState(rule)!.State);

        var restarted = Restart();
        _sent.Clear();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(9));    // fires again: begun now
        Assert.False(Assert.Single(_sent).IsEscalation);
        _sent.Clear();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(10));   // a minute since it began: escalated
        Assert.True(Assert.Single(_sent).IsEscalation);
    }

    /// <summary>
    /// An acknowledgement of such an incident, made after the restart and before the rule's first
    /// check, is written with the incident's beginning — an acknowledgement writes the state whole —
    /// and so survives the next restart: the re-send due after it is held back.
    /// </summary>
    [Fact]
    public async Task An_acknowledgement_of_an_incident_an_earlier_release_began_made_before_the_first_check_survives_a_restart()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("carried-acked", 3, b => b.Repeat = TimeSpan.FromMinutes(1)));
        Assert.True(_persist.SaveState(new AlertStateRow(rule.Id, AlertState.Firing, 5,
            Pending: _t0, Fired: _t0, Evaluated: _t0, FiringSince: null, AckedAt: null, AckedBy: null, Escalated: false), out _));

        var first = Restart();
        Assert.True(first.Acknowledge(rule.Id, "ops"));   // before any check
        Assert.NotNull(StoredState(rule)!.FiringSince);

        var second = Restart();
        Assert.Equal("ops", second.GetStates().Single(s => s.RuleId == rule.Id).AckedBy);
        await second.EvaluateOnceAsync(_t0.AddMinutes(2));   // a re-send due: held back, acknowledged
        Assert.Empty(_sent);
    }

    // ── One writer of a rule's own state (#180) ──────────────────────────────────

    /// <summary>
    /// An acknowledgement made while a check writes the rule's state waits for that write and goes
    /// after it: the check's row, taken before the acknowledgement, does not overwrite it, and a
    /// restart finds the rule acknowledged.
    /// </summary>
    [Fact]
    public async Task An_acknowledgement_of_a_rule_made_while_a_check_writes_its_state_is_written_after_it()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("ack-in-check-whole", 3, b => b.For = TimeSpan.FromMinutes(1)));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // Pending
        Assert.Equal(AlertState.Pending, StateOf(rule).State);

        Task<bool>? ack = null;
        Thread? acking = null;
        _evaluator._onAckStateFoundForTest = _ => Volatile.Write(ref acking, Thread.CurrentThread);
        _evaluator._onStateRowTakenForTest = _ =>
        {
            _evaluator._onStateRowTakenForTest = null;
            ack = Task.Run(() => _evaluator.Acknowledge(rule.Id, "ops"));
            UntilParkedOrDone(ack, () => Volatile.Read(ref acking));   // one not held back writes its row now, before the check's
        };
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // Firing: its row taken, and it is acknowledged
        _evaluator._onAckStateFoundForTest = null;
        Assert.True(await ack!.WaitAsync(TimeSpan.FromSeconds(10)));

        var restarted = Restart();
        var state = restarted.GetStates().Single(s => s.RuleId == rule.Id);
        Assert.Equal((AlertState.Firing, "ops"), (state.State, state.AckedBy));
    }

    /// <summary>
    /// A cycle that comes while an acknowledgement writes — the rule disabled — waits for it: it
    /// resolves the rule, "rule disabled", and deletes its row after the acknowledgement wrote it. No
    /// row brings the rule back after a restart, and nothing resolves it a second time.
    /// </summary>
    [Fact]
    public async Task A_close_that_comes_while_an_acknowledgement_writes_deletes_the_row_after_it()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("ack-then-off", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires
        _sent.Clear();

        Save(WholeRule("ack-then-off", 3, b => b.Enabled = false));
        Task? check = null;
        Thread? checking = null;
        _evaluator._onCheckStateAtGateForTest = _ => Volatile.Write(ref checking, Thread.CurrentThread);
        _evaluator._onStateRowTakenForTest = _ =>
        {
            _evaluator._onStateRowTakenForTest = null;
            check = Task.Run(() => _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2)));
            UntilParkedOrDone(check, () => Volatile.Read(ref checking));   // one not held back deletes the row now, before the acknowledgement writes it
        };
        Assert.True(_evaluator.Acknowledge(rule.Id, "ops"));
        await check!.WaitAsync(TimeSpan.FromSeconds(10));
        _evaluator._onCheckStateAtGateForTest = null;

        Assert.Equal((AlertState.Ok, "rule disabled"), (Assert.Single(_sent).State, _sent.Single().Note));
        Assert.Null(StoredState(rule));
        _sent.Clear();

        var restarted = Restart();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.Empty(_sent);
    }

    /// <summary>
    /// An acknowledgement that found the rule's state before a cycle closed it — the rule disabled —
    /// and comes to write after the close writes nothing: it answers that there was nothing to
    /// acknowledge, and no row of the disabled rule comes back.
    /// </summary>
    [Fact]
    public async Task An_acknowledgement_that_comes_after_the_rules_state_was_closed_writes_nothing()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("ack-after-off", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written

        Save(WholeRule("ack-after-off", 3, b => b.Enabled = false));
        _evaluator._onAckStateFoundForTest = _ =>
        {
            _evaluator._onAckStateFoundForTest = null;
            // The cycle runs on another thread and this one waits for it: it closes the state and
            // deletes its row before the acknowledgement takes the state.
            Assert.True(Task.Run(() => _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2))).Wait(TimeSpan.FromSeconds(10)));
        };
        Assert.False(_evaluator.Acknowledge(rule.Id, "ops"));
        Assert.Null(StoredState(rule));
    }

    /// <summary>
    /// An acknowledgement of a rule whose write did not go through is in effect all the same — it
    /// answers as one that was written — and the log says that a restart before the rule's next
    /// check loses it. That check writes the state, unchanged, and a restart after it finds the rule
    /// acknowledged.
    /// </summary>
    [Fact]
    public async Task An_acknowledgement_of_a_rule_whose_write_failed_is_written_by_the_next_check()
    {
        Write(_t0, "payments", 5);
        var rule = Save(WholeRule("ack-unwritten-whole", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: its row written

        RenameTable("alert_state", "alert_state_away");
        Assert.True(_evaluator.Acknowledge(rule.Id, "ops"));   // its write cannot go through
        RenameTable("alert_state_away", "alert_state");
        Assert.Single(_log.Lines, l => l.StartsWith(
            $"Alert rule {rule.Id}: the acknowledgement could not be written. It is in effect; the rule's next check writes it, "
          + "and a restart before then loses it", StringComparison.Ordinal));
        Assert.Equal("ops", StateOf(rule).AckedBy);
        Assert.Null(StoredState(rule)!.AckedBy);

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // no change of state: written all the same
        Assert.Equal("ops", StoredState(rule)!.AckedBy);

        var restarted = Restart();
        Assert.Equal("ops", restarted.GetStates().Single(s => s.RuleId == rule.Id).AckedBy);
    }

    /// <summary>A rule not split: the split rule's fields with no group-by and one incident.</summary>
    private static AlertRule WholeRule(string id, double threshold, Action<AlertRuleBuilder>? tweak = null) =>
        SplitRule(id, threshold, b => { b.GroupBy = null; b.PerGroup = false; tweak?.Invoke(b); });

    /// <summary>A rule's own row in <c>alert_state</c>; null when it has none.</summary>
    private AlertStateRow? StoredState(AlertRule rule) => _persist.LoadStates().SingleOrDefault(s => s.RuleId == rule.Id);

    /// <summary>The same row, its sets of receivers by what they hold: a record compares them as references.</summary>
    private static void AssertSameRow(AlertStateRow? expected, AlertStateRow? actual)
    {
        Assert.NotNull(expected);
        Assert.Equal(expected with { Missed = null, Reached = null }, actual! with { Missed = null, Reached = null });
        Assert.Equal(expected.Missed?.Order(), actual.Missed?.Order());
        Assert.Equal(expected.Reached?.Order(), actual.Reached?.Order());
    }

    // ── Search slots ─────────────────────────────────────────────────────────────

    /// <summary>
    /// A count read from event headers — volume over the window, no level named — scans nothing and
    /// takes no search slot: it is checked when every slot is busy, as it was before slots were asked
    /// for, while a rule that scans is skipped.
    /// </summary>
    [Fact]
    public async Task A_count_read_from_event_headers_takes_no_search_slot()
    {
        Write(_t0, "payments", 3);
        var volume = Save(new AlertRule { Id = "volume", Name = "volume", Source = AlertSource.Log, Threshold = 2 });
        var shut = new CountingGate(grant: false);
        var ev = NewEvaluator(shut);
        _more.Add(ev);

        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Equal(0, shut.Entered);
        var s = ev.GetStates().Single(x => x.RuleId == volume.Id);
        Assert.Equal((AlertState.Firing, 3d), (s.State, s.LastValue));

        var errors = Save(new AlertRule { Id = "errors", Name = "errors", Source = AlertSource.Log, Filter = "@l = 'Error'", Threshold = 2 });
        await ev.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Equal(1, shut.Entered);
        Assert.Equal(DateTimeOffset.MinValue, ev.GetStates().Single(x => x.RuleId == errors.Id).EvaluatedAt);   // no slot: skipped
        Assert.Equal(_t0.AddMinutes(2), ev.GetStates().Single(x => x.RuleId == volume.Id).EvaluatedAt);      // checked all the same
    }

    /// <summary>
    /// A rule the checks pass by says so in its state — why, and since the first check that passed it
    /// by — and stops saying it at the first check that reads it. And a check waits for a slot as long
    /// as one rule may take, not the server's wait for a person at the Logs page; a preview, which a
    /// person is waiting on, keeps that one.
    /// </summary>
    [Fact]
    public async Task A_rule_the_checks_pass_by_says_why_and_since_when_in_its_state()
    {
        Write(_t0, "payments", 3);
        var errors = Save(new AlertRule { Id = "errors", Name = "errors", Source = AlertSource.Log, Filter = "@l = 'Error'", Threshold = 2 });
        var shut = new CountingGate(grant: false);
        var ev = NewEvaluator(shut);
        _more.Add(ev);

        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Equal(new AlertSkip("busy", _t0.AddMinutes(1)), ev.GetStates().Single(s => s.RuleId == errors.Id).Skipped);
        Assert.Equal(ev.RuleEvaluationBudget, shut.LastWait);

        await ev.PreviewReadingAsync(errors);
        Assert.Equal(TimeSpan.Zero, shut.LastWait);   // the server's own wait: zero asks for it

        shut.Grant = true;                            // a slot is free again
        await ev.EvaluateOnceAsync(_t0.AddMinutes(3));
        var s = ev.GetStates().Single(x => x.RuleId == errors.Id);
        Assert.Null(s.Skipped);
        Assert.Equal(_t0.AddMinutes(3), s.EvaluatedAt);
    }

    /// <summary>
    /// A history check whose request is cancelled — the editor read again, or left — stops reading and
    /// gives its search slot back: the editor's abandoned reads do not hold the server's slots.
    /// </summary>
    [Fact]
    public async Task A_cancelled_history_check_stops_and_gives_its_slot_back()
    {
        Write(_t0, "payments", 3);
        var rule = Save(SplitRule("cancelled", 1));
        var gate = new CountingGate(grant: true);
        var ev = NewEvaluator(gate);
        _more.Add(ev);

        // Cancelled the moment it has its slot: the request is gone while the history is being read.
        using var cancelled = new CancellationTokenSource();
        gate.OnEnter = cancelled.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ev.BacktestAsync(rule, TimeSpan.FromDays(7), cancelled.Token));
        Assert.Equal((1, 1), (gate.Entered, gate.Released));    // the slot it took is back
    }

    /// <summary>The cycle's slot goes back after its last scanning log rule — not held while the rules after it are read.</summary>
    [Fact]
    public async Task The_search_slot_goes_back_after_the_last_scanning_log_rule()
    {
        Write(_t0, "payments", 2);
        Save(new AlertRule { Id = "errors", Name = "errors", Source = AlertSource.Log, Filter = "@l = 'Error'", Threshold = 1 });
        Save(new AlertRule { Id = "trace", Name = "trace", Source = AlertSource.Trace, Service = "checkout", Threshold = 1 });

        var gate   = new CountingGate(grant: true);
        var traces = new TraceStatsProbe(gate);
        var ev = NewEvaluator(gate, traces);
        _more.Add(ev);
        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));

        Assert.Equal((1, 1), (gate.Entered, gate.Released));
        Assert.Equal(0, traces.SlotsHeldWhenRead);
    }

    /// <summary>
    /// A preview or a history check cut short says so in its own answer — partial — and not in the
    /// server log, which is for checks: a check cut short still says it there.
    /// </summary>
    [Fact]
    public async Task A_preview_cut_short_says_so_in_its_answer_not_in_the_log()
    {
        Write(DateTimeOffset.UtcNow.AddMinutes(-1), "payments", 3);   // in the preview's window: there is something to cut short
        Write(_t0, "payments", 3);                                    // and in the check's
        var rule = Save(new AlertRule { Id = "floor", Name = "floor", Source = AlertSource.Log, Filter = "@l = 'Error'", Threshold = 1 });
        _evaluator.RuleEvaluationBudget = TimeSpan.Zero;   // expired before the read starts

        var preview = await _evaluator.PreviewReadingAsync(rule);
        Assert.True(preview.Partial);
        Assert.Equal("its evaluation budget expired", preview.PartialReason);
        await _evaluator.BacktestAsync(rule, TimeSpan.FromHours(1));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("a floor", StringComparison.Ordinal));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Contains(_log.Lines, l => l.Contains("a floor", StringComparison.Ordinal));
    }

    /// <summary>
    /// A group's state survives a restart as a rule's does: still firing, and not announced again
    /// by the first check after it.
    /// </summary>
    [Fact]
    public async Task Group_states_survive_a_restart_without_a_second_notification()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("restart", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        _sent.Clear();

        var restarted = NewEvaluator();
        _more.Add(restarted);
        Assert.Equal(AlertState.Firing, restarted.GetStates().Single(s => s.RuleId == rule.Id).State);

        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Equal(AlertState.Firing, restarted.GetStates().Single(s => s.RuleId == rule.Id).State);
        Assert.Empty(_sent);
    }

    /// <summary>
    /// §19′, a store <c>42f09136</c> wrote: a group whose key holds a value longer than 256
    /// characters, under the id of its whole key — the id every release gives it — with its whole key
    /// in its row, firing, acknowledged, and silenced on its own. This build goes on under that id:
    /// firing and acknowledged, shown with its key cut, and nothing is sent. Once its value resolves
    /// it — sent through the silence: that row does not say whether its trigger went out (#204) — the
    /// check writes its row, which keeps the whole key: a row's key is written once. The definition the group is tracked under, which a
    /// row 42f09136 wrote does not say, is written with it.
    /// </summary>
    [Fact]
    public async Task A_group_42f09136_tracked_under_a_long_key_goes_on_under_its_id_acknowledged_and_silenced()
    {
        string service = "svc-" + new string('x', 300);
        Write(_t0, service, 5);
        var rule = Save(SplitRule("long-key-main", 3, b => b.Repeat = TimeSpan.FromMinutes(1)));
        string oldId = IdBefore(service);
        _persist.SaveGroupStates(rule.Id,
        [
            new AlertGroupStateRow(oldId, [service], AlertState.Firing, 5,
                PendingSince: null, LastFiredAt: _t0, EvaluatedAt: _t0, FiringSince: _t0, LastSeen: _t0,
                AckedAt: _t0, AckedBy: "ops"),
        ]);

        var upgraded = NewEvaluator();
        _more.Add(upgraded);
        upgraded.AddSilence(new AlertSilence
        {
            Id = "mute-long-main", RuleId = rule.Id, GroupId = oldId, Until = DateTimeOffset.UtcNow.AddHours(1),
        });
        var restored = Assert.Single(upgraded.GetStates().Single(s => s.RuleId == rule.Id).Groups!);
        Assert.Equal((oldId, AlertState.Firing, "ops"), (restored.Id, restored.State, restored.AckedBy));
        Assert.Equal(AlertGroup.Shorten(service), Assert.Single(restored.Key));

        await upgraded.EvaluateOnceAsync(_t0.AddMinutes(1));   // past the threshold still, a re-send due
        Assert.Empty(_sent);
        var group = Assert.Single(upgraded.GetStates().Single(s => s.RuleId == rule.Id).Groups!);
        Assert.Equal((oldId, AlertState.Firing, "ops", (double?)5), (group.Id, group.State, group.AckedBy, group.Value));

        // Past the window: 0, resolved — through the silence, as a row that does not say whether its trigger
        // went out is taken as one whose did (#204).
        await upgraded.EvaluateOnceAsync(_t0.AddMinutes(7));
        Assert.Equal(oldId, Assert.Single(Assert.Single(_sent, e => e.State == AlertState.Ok).Groups).Id);
        var row = Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id).Row;
        Assert.Equal((oldId, AlertState.Ok), (row.GroupId, row.State));
        Assert.Equal(new[] { service }, row.Key);
        Assert.NotNull(row.Definition);
    }

    /// <summary>
    /// A group whose key holds a value longer than 256 characters goes on under the id of its whole
    /// key: shown with its key cut, firing as it was, with nothing to send. Its row keeps the whole
    /// key, so a restart restores it again; and once the value is back under the threshold it
    /// resolves under the id the incident was opened by.
    /// </summary>
    [Fact]
    public async Task A_group_tracked_under_a_long_key_written_whole_goes_on_under_its_id_without_a_word()
    {
        string service = "svc-" + new string('x', 300);
        Write(_t0, service, 5);
        var rule = Save(SplitRule("long-key", 3));
        string oldId = IdBefore(service);
        _persist.SaveGroupStates(rule.Id,
        [
            new AlertGroupStateRow(oldId, [service], AlertState.Firing, 5,
                PendingSince: null, LastFiredAt: _t0, EvaluatedAt: _t0, FiringSince: _t0, LastSeen: _t0),
        ]);

        var upgraded = NewEvaluator();
        _more.Add(upgraded);
        var restored = Assert.Single(upgraded.GetStates().Single(s => s.RuleId == rule.Id).Groups!);
        Assert.Equal((oldId, AlertState.Firing), (restored.Id, restored.State));
        Assert.Equal(219, restored.Label.Length);   // shown cut

        await upgraded.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Empty(_sent);
        var group = Assert.Single(upgraded.GetStates().Single(s => s.RuleId == rule.Id).Groups!);
        Assert.Equal((oldId, AlertState.Firing, (double?)5, (DateTimeOffset?)_t0), (group.Id, group.State, group.Value, group.FiringSince));
        Assert.Equal(AlertGroup.Shorten(service), Assert.Single(group.Key));
        var row = Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id).Row;
        Assert.Equal((oldId, service), (row.GroupId, row.Key[0]));

        var again = NewEvaluator();
        _more.Add(again);
        await again.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Empty(_sent);
        Assert.Equal(oldId, Assert.Single(again.GetStates().Single(s => s.RuleId == rule.Id).Groups!).Id);

        // Past the window the count is 0: it resolves, under the id the incident was opened by.
        await again.EvaluateOnceAsync(_t0.AddMinutes(7));
        var resolved = Assert.Single(_sent);
        var closed = Assert.Single(resolved.Groups);
        Assert.Equal((AlertState.Ok, oldId, (string?)null), (resolved.State, closed.Id, closed.Note));
        Assert.Equal(restored.Label, closed.Label);
        Assert.Equal(service, Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id).Row.Key[0]);
    }

    /// <summary>
    /// A group first seen with a long value is written with its whole key — the key its id is the
    /// hash of — when its row is first written, and the key is written with the row and not again.
    /// A first write that failed leaves the key to the next one: the next check writes the row, with
    /// that key, and a restart finds the group under its id.
    /// </summary>
    [Fact]
    public async Task A_groups_row_is_first_written_with_its_whole_key_even_after_that_write_failed()
    {
        string service = "svc-" + new string('x', 300);
        Write(_t0, service, 5);
        var rule = Save(SplitRule("first-write", 3));
        string id = IdBefore(service);

        RenameTable("alert_group_state", "alert_group_state_away");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // it fires; its row cannot be written
        RenameTable("alert_group_state_away", "alert_group_state");
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id);
        var fired = Assert.Single(_sent);
        Assert.Equal((AlertState.Firing, id), (fired.State, Assert.Single(fired.Groups).Id));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));   // firing still: the row is written now
        var row = Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id).Row;
        Assert.Equal((id, AlertState.Firing), (row.GroupId, row.State));
        Assert.Equal(new[] { service }, row.Key);

        _sent.Clear();
        var restarted = NewEvaluator();
        _more.Add(restarted);
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.Empty(_sent);
        var group = Assert.Single(restarted.GetStates().Single(s => s.RuleId == rule.Id).Groups!);
        Assert.Equal((id, AlertState.Firing), (group.Id, group.State));
    }

    /// <summary>
    /// A restart between a first write that failed and the next one: no row stands for the group, so
    /// nothing closes it "rule changed". The restarted server takes it in as it reads it — under the
    /// id of its whole key, firing again, as any group whose state was never written is (its trigger
    /// goes again, as in 42f09136) — and writes its row with the whole key.
    /// </summary>
    [Fact]
    public async Task A_restart_after_a_failed_first_write_takes_the_group_in_again_under_its_id()
    {
        string service = "svc-" + new string('x', 300);
        Write(_t0, service, 5);
        var rule = Save(SplitRule("first-write-restart", 3));
        string id = IdBefore(service);

        RenameTable("alert_group_state", "alert_group_state_away");
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // it fires; its row cannot be written
        RenameTable("alert_group_state_away", "alert_group_state");
        Assert.Equal(id, Assert.Single(Assert.Single(_sent).Groups).Id);
        _sent.Clear();

        var restarted = NewEvaluator();
        _more.Add(restarted);
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));
        var again = Assert.Single(_sent);
        var g = Assert.Single(again.Groups);
        Assert.Equal((AlertState.Firing, id, (string?)null), (again.State, g.Id, g.Note));
        var row = Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id).Row;
        Assert.Equal((id, AlertState.Firing), (row.GroupId, row.State));
        Assert.Equal(new[] { service }, row.Key);
    }

    /// <summary>
    /// The group keeps what was said of it under its id: an acknowledgement — made before any check,
    /// and kept by a restart, its row keeping the whole key it was written with — mutes its re-sends;
    /// a silence of that one group mutes it when it fires.
    /// </summary>
    [Fact]
    public async Task A_group_written_whole_keeps_its_acknowledgement_and_its_silence()
    {
        string acked = "svc-a-" + new string('x', 300), muted = "svc-m-" + new string('x', 300);
        Write(_t0, acked, 5);
        Write(_t0, muted, 5);
        var rule = Save(SplitRule("long-key-kept", 3, b => b.Repeat = TimeSpan.FromMinutes(1)));
        string ackedId = IdBefore(acked), mutedId = IdBefore(muted);
        _persist.SaveGroupStates(rule.Id,
        [
            new AlertGroupStateRow(ackedId, [acked], AlertState.Firing, 5,
                PendingSince: null, LastFiredAt: _t0, EvaluatedAt: _t0, FiringSince: _t0, LastSeen: _t0),
            new AlertGroupStateRow(mutedId, [muted], AlertState.Ok, 1,
                PendingSince: null, LastFiredAt: null, EvaluatedAt: _t0, FiringSince: null, LastSeen: _t0),
        ]);

        var upgraded = NewEvaluator();
        _more.Add(upgraded);
        Assert.True(upgraded.Acknowledge(rule.Id, "ops", ackedId));
        upgraded.AddSilence(new AlertSilence
        {
            Id = "mute-long", RuleId = rule.Id, GroupId = mutedId, Until = DateTimeOffset.UtcNow.AddHours(1),
        });
        var row = Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == rule.Id && r.Row.GroupId == ackedId).Row;
        Assert.Equal((acked, "ops"), (row.Key[0], row.AckedBy));

        var restarted = NewEvaluator();
        _more.Add(restarted);
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(1));   // a re-send due, and the muted group past the threshold

        Assert.Empty(_sent);
        var groups = restarted.GetStates().Single(s => s.RuleId == rule.Id).Groups!.ToDictionary(g => g.Id);
        Assert.Equal(new[] { ackedId, mutedId }.Order(), groups.Keys.Order());
        Assert.Equal((AlertState.Firing, "ops"), (groups[ackedId].State, groups[ackedId].AckedBy));
        Assert.Equal(AlertState.Firing, groups[mutedId].State);
    }

    /// <summary>
    /// A split dead-man's switch — "fewer than 3 errors per service" — keeps watching a group with a
    /// long key whose value the window no longer holds: at 0 it fires, or goes on firing, under the id
    /// it was tracked by, and a restart finds it as the check left it.
    /// </summary>
    [Theory]
    [InlineData(AlertState.Ok)]
    [InlineData(AlertState.Firing)]
    public async Task A_dead_mans_switch_keeps_watching_a_group_written_whole_whose_value_is_gone(AlertState state)
    {
        string service = "svc-" + new string('x', 300);
        var rule = Save(SplitRule("dead-man-" + state, 3, b => b.Comparator = AlertComparator.LessThan));
        string oldId = IdBefore(service);
        bool firing = state == AlertState.Firing;
        _persist.SaveGroupStates(rule.Id,
        [
            new AlertGroupStateRow(oldId, [service], state, firing ? 0 : 5,
                PendingSince: firing ? _t0 : null, LastFiredAt: firing ? _t0 : null, EvaluatedAt: _t0,
                FiringSince: firing ? _t0 : null, LastSeen: _t0),
        ]);

        var upgraded = NewEvaluator();
        _more.Add(upgraded);
        await upgraded.EvaluateOnceAsync(_t0.AddMinutes(1));   // the window holds no event of it

        if (firing) Assert.Empty(_sent);
        else
        {
            var fired = Assert.Single(_sent);
            Assert.Equal((AlertState.Firing, oldId), (fired.State, Assert.Single(fired.Groups).Id));
        }
        var group = Assert.Single(upgraded.GetStates().Single(s => s.RuleId == rule.Id).Groups!);
        Assert.Equal((oldId, AlertState.Firing, (double?)0), (group.Id, group.State, group.Value));

        _sent.Clear();
        var restarted = NewEvaluator();
        _more.Add(restarted);
        var restored = Assert.Single(restarted.GetStates().Single(s => s.RuleId == rule.Id).Groups!);
        Assert.Equal((oldId, AlertState.Firing), (restored.Id, restored.State));
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Empty(_sent);
        Assert.Equal(AlertState.Firing, Assert.Single(restarted.GetStates().Single(s => s.RuleId == rule.Id).Groups!).State);
    }

    /// <summary>
    /// A Pending group with a long key keeps the time it was seen past the threshold, as any Pending
    /// group does across a restart (#94): seen three minutes of its five before the upgrade, it fires
    /// at the third check after it — not five minutes on, as a group opened anew would.
    /// </summary>
    [Fact]
    public async Task A_pending_group_written_whole_keeps_its_for()
    {
        string service = "svc-" + new string('x', 300);
        Write(_t0, service, 5);
        var rule = Save(SplitRule("long-key-for", 3, b => b.For = TimeSpan.FromMinutes(5)));
        string oldId = IdBefore(service);
        _persist.SaveGroupStates(rule.Id,
        [
            new AlertGroupStateRow(oldId, [service], AlertState.Pending, 5,
                PendingSince: _t0.AddMinutes(-3), LastFiredAt: null, EvaluatedAt: _t0, FiringSince: null, LastSeen: _t0),
        ]);

        var upgraded = NewEvaluator();
        _more.Add(upgraded);
        await upgraded.EvaluateOnceAsync(_t0.AddMinutes(1));
        await upgraded.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Empty(_sent);
        var pending = Assert.Single(upgraded.GetStates().Single(s => s.RuleId == rule.Id).Groups!);
        Assert.Equal((oldId, AlertState.Pending), (pending.Id, pending.State));

        await upgraded.EvaluateOnceAsync(_t0.AddMinutes(3));
        var fired = Assert.Single(_sent);
        Assert.Equal((AlertState.Firing, oldId), (fired.State, Assert.Single(fired.Groups).Id));
    }

    /// <summary>
    /// A group tracked under a long key holds one of its rule's slots: the read names it by the id it
    /// was tracked by, so the rule's last slot is left to a group new to it.
    /// </summary>
    [Fact]
    public async Task A_group_written_whole_holds_one_slot_and_leaves_the_last_to_a_new_group()
    {
        string service = "svc-" + new string('x', 300);
        Write(_t0, service, 5);
        Write(_t0, "auth", 1);
        var rule = Save(SplitRule("one-slot", 10, b => b.MaxGroups = 2));
        string oldId = IdBefore(service);
        _persist.SaveGroupStates(rule.Id,
        [
            new AlertGroupStateRow(oldId, [service], AlertState.Ok, 5,
                PendingSince: null, LastFiredAt: null, EvaluatedAt: _t0, FiringSince: null, LastSeen: _t0),
        ]);

        var upgraded = NewEvaluator();
        _more.Add(upgraded);
        await upgraded.EvaluateOnceAsync(_t0.AddMinutes(1));

        var state = upgraded.GetStates().Single(s => s.RuleId == rule.Id);
        Assert.Equal(new[] { AlertGroup.Of(["auth"]).Id, oldId }.Order(), state.Groups!.Select(g => g.Id).Order());
        Assert.Equal(0, state.GroupsNotTracked);
        Assert.Empty(_sent);
    }

    /// <summary>
    /// A value over 256 characters and one that is its cut form, written as it is, are two groups
    /// shown alike: each under its own key's id, with its own count. The preview's reading holds both;
    /// the check fires the long value's alone.
    /// </summary>
    [Fact]
    public async Task A_value_and_its_cut_form_are_two_groups_shown_alike()
    {
        string service = "svc-" + new string('x', 300);
        string cut = AlertGroup.Shorten(service)!;
        Write(_t0, service, 5);
        Write(_t0.AddSeconds(1), cut, 1);
        var rule = Save(SplitRule("two-keys", 3, b => b.Window = TimeSpan.FromHours(1)));

        var preview = await _evaluator.PreviewReadingAsync(rule);
        Assert.Equal(2, preview.GroupsFound);
        Assert.Equal(new[] { (IdBefore(service), 5d), (IdBefore(cut), 1d) }, preview.Values.Select(v => (v.Group.Id, v.Value)));
        Assert.Equal(preview.Values[0].Group.Label, preview.Values[1].Group.Label);

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));

        var fired = Assert.Single(_sent);
        var group = Assert.Single(fired.Groups);
        Assert.Equal((AlertState.Firing, IdBefore(service), 5d), (fired.State, group.Id, group.Value));
    }

    /// <summary>
    /// A dead-man's switch on a long value is not kept quiet by the cut form of that value: the long
    /// value gone quiet fires at 0, while a sender of its cut form, under the label they share, goes on.
    /// </summary>
    [Fact]
    public async Task A_dead_mans_switch_is_not_kept_quiet_by_the_cut_form_of_the_value_it_watches()
    {
        string service = "svc-" + new string('x', 300);
        string cut = AlertGroup.Shorten(service)!;
        var rule = Save(SplitRule("dead-man-cut", 3, b => b.Comparator = AlertComparator.LessThan));
        Write(_t0, service, 5);
        Write(_t0, cut, 5);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // both seen, Ok
        Assert.Empty(_sent);
        Assert.Equal(2, StateOf(rule).Groups!.Count);

        Write(_t0.AddMinutes(6), cut, 5);   // the cut form goes on; the long value has gone quiet
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));

        var fired = Assert.Single(_sent);
        var group = Assert.Single(fired.Groups);
        Assert.Equal((AlertState.Firing, IdBefore(service), 0d), (fired.State, group.Id, group.Value));
    }

    /// <summary>The id <c>42f09136</c> gives a key: SHA-256 of the whole composite's UTF-8, 16 hex digits.</summary>
    private static string IdBefore(params string?[] parts) =>
        AlertGroup.IdOf(string.Join('\u0001', parts.Select(p => p ?? "\u0002")));

    /// <summary>Overwrites the key of one group's row in the alert store, as a damaged row has it.</summary>
    private void SetKeyJson(string ruleId, string groupId, string keyJson)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, "alerts", "Ameto.db")}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE alert_group_state SET key_json = $key WHERE rule_id = $rule AND group_id = $group";
        cmd.Parameters.AddWithValue("$key", keyJson);
        cmd.Parameters.AddWithValue("$rule", ruleId);
        cmd.Parameters.AddWithValue("$group", groupId);
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    /// <summary>
    /// A restart as the server makes one: the rules read again from the store's database by a store of
    /// their own — not the objects the test saved — and an evaluator over them and the alert state.
    /// </summary>
    private AlertEvaluator Restart(TimeProvider? time = null)
    {
        _store = new AlertRuleStore(Path.Combine(_root, "alerts"), new NoopProtector(), NullLogger<AlertRuleStore>.Instance);
        var ev = NewEvaluator(time: time);
        _more.Add(ev);
        return ev;
    }

    /// <summary>
    /// Clears the definition a rule's rows were written under, as a build before the definition hash
    /// wrote them: each is taken as tracked under the rule as the store holds it.
    /// </summary>
    private void ForgetDefinitionHashes(string ruleId)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, "alerts", "Ameto.db")}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE alert_group_state SET definition_hash = NULL WHERE rule_id = $rule";
        cmd.Parameters.AddWithValue("$rule", ruleId);
        Assert.True(cmd.ExecuteNonQuery() > 0);
    }

    /// <summary>Waits until <paramref name="done"/> holds — what a send on another thread brings about — and fails after 10 s.</summary>
    private static async Task Until(Func<bool> done, string what)
    {
        var waited = Stopwatch.StartNew();
        while (!done())
        {
            if (waited.Elapsed > TimeSpan.FromSeconds(10)) Assert.Fail("waited 10 s for " + what);
            await Task.Delay(1);
        }
    }

    /// <summary>
    /// Comes back once <paramref name="work"/> has ended, or the thread that came to the rule's
    /// writer's gate for it (<paramref name="atGate"/>) waits there — held back. Nothing is timed: a
    /// writer that is not held back runs to its end, and one that is is seen waiting, however slow
    /// the machine.
    /// </summary>
    private static void UntilParkedOrDone(Task work, Func<Thread?> atGate) =>
        Assert.True(SpinWait.SpinUntil(
            () => work.IsCompleted || atGate() is { } t && (t.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0,
            TimeSpan.FromSeconds(10)), "the writer neither ended nor waited at the gate");

    /// <summary>Renames a table of the alert store under the evaluator: a write to the old name then fails.</summary>
    private void RenameTable(string from, string to)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, "alerts", "Ameto.db")}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"ALTER TABLE {from} RENAME TO {to}";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Writes over a rule's row what this build cannot read — as a rule a later build wrote, or a
    /// damaged row, reads to it — and gives back what the row held.
    /// </summary>
    private string DamageRuleRow(string ruleId, string unreadable = "damaged")
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, "alerts", "Ameto.db")}");
        conn.Open();
        using var read = conn.CreateCommand();
        read.CommandText = "SELECT data FROM alert_rules WHERE id = $id";
        read.Parameters.AddWithValue("$id", ruleId);
        var data = Assert.IsType<string>(read.ExecuteScalar());
        WriteRuleRow(ruleId, unreadable);
        return data;
    }

    /// <summary>Writes <paramref name="data"/> as a rule's row, as it is stored.</summary>
    private void WriteRuleRow(string ruleId, string data)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, "alerts", "Ameto.db")}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE alert_rules SET data = $data WHERE id = $id";
        cmd.Parameters.AddWithValue("$data", data);
        cmd.Parameters.AddWithValue("$id", ruleId);
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    /// <summary>
    /// Puts ahead of every rule's row one the read of the rules cannot get past — its id NULL, which
    /// SQLite lets a TEXT primary key hold: the store's read at its start fails there, and reads none.
    /// </summary>
    private void BreakTheReadOfRules()
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, "alerts", "Ameto.db")}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO alert_rules (rowid, id, data, updated_at) VALUES (0, NULL, '{}', '')";
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    /// <summary>A rule's group rows as they are on disk, by group: what a test compares before and after.</summary>
    private List<(string GroupId, AlertState State, double LastValue, DateTimeOffset? LastFiredAt, DateTimeOffset? FiringSince, string? Definition)>
        GroupRowsOf(AlertRule rule) =>
        [.. _persist.LoadGroupStates().Where(r => r.RuleId == rule.Id)
            .Select(r => (r.Row.GroupId, r.Row.State, r.Row.LastValue, r.Row.LastFiredAt, r.Row.FiringSince, r.Row.Definition))
            .OrderBy(r => r.GroupId, StringComparer.Ordinal)];

    /// <summary>Mutes a rule as an operator does: a silence of it, of one group of it, or a maintenance window over every rule, all day.</summary>
    private void Mute(AlertRule rule, string how, string? groupId = null)
    {
        switch (how)
        {
            case "rule":
                _evaluator.AddSilence(new AlertSilence { Id = "s-rule", RuleId = rule.Id, Until = DateTimeOffset.UtcNow.AddHours(1) });
                break;
            case "group":
                _evaluator.AddSilence(new AlertSilence
                {
                    Id = "s-group", RuleId = rule.Id, GroupId = groupId, Group = "payments", Until = DateTimeOffset.UtcNow.AddHours(1),
                });
                break;
            case "maintenance":
                _evaluator.UpsertMaintenance(new MaintenanceWindow { Id = "m-all-day", Name = "all day", StartMinuteUtc = 0, DurationMinutes = 1440 });
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(how), how, null);
        }
    }

    /// <summary>Ends what <see cref="Mute"/> began, at the evaluator that reads it now; "none" ends nothing.</summary>
    private static void Unmute(AlertEvaluator ev, string how)
    {
        switch (how)
        {
            case "rule":        Assert.True(ev.RemoveSilence("s-rule")); break;
            case "group":       Assert.True(ev.RemoveSilence("s-group")); break;
            case "maintenance": Assert.True(ev.RemoveMaintenance("m-all-day")); break;
            case "none":        break;
            default:            throw new ArgumentOutOfRangeException(nameof(how), how, null);
        }
    }

    /// <summary>Gives a group's row another id, one its key does not give: a restart holds the group under it, stale.</summary>
    private void SetGroupRowId(string ruleId, string groupId, string id)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, "alerts", "Ameto.db")}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE alert_group_state SET group_id = $id WHERE rule_id = $rule AND group_id = $group";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$rule", ruleId);
        cmd.Parameters.AddWithValue("$group", groupId);
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    /// <summary>
    /// A rule changed while a group fires, its keys kept and no <c>For</c>: one check closes the
    /// group — "rule changed" — and opens it again under the same id, and hands both to the channels
    /// as one, the resolve first. Each channel sends them in that order (AlertDispatcherTests), so
    /// PagerDuty, which keys an incident by the rule's and the group's id, does not have the
    /// incident the trigger opens closed by the resolve that came before it.
    /// </summary>
    [Fact]
    public async Task A_check_that_resolves_a_group_and_fires_it_again_sends_both_as_one_the_resolve_first()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("changed", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        var batches = new ConcurrentQueue<IReadOnlyList<AlertFiredEvent>>();
        _evaluator._onSendForTest = batches.Enqueue;

        Save(SplitRule("changed", 3, b => b.Filter = "@l = 'Error' and @service = 'payments'"));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));

        var batch = Assert.Single(batches);
        Assert.Equal(new[] { AlertState.Ok, AlertState.Firing }, batch.Select(e => e.State));
        var closed = Assert.Single(batch[0].Groups);
        Assert.Equal(("payments", "rule changed"), (closed.Label, closed.Note));
        Assert.Equal(closed.Id, Assert.Single(batch[1].Groups).Id);
        Assert.Equal(AlertState.Firing, StateOf(rule).State);
    }

    /// <summary>
    /// The same, through the channels for real: a webhook gets the group's first trigger, then — from
    /// the check that changed the rule — its resolve, "rule changed", and its trigger again, in that
    /// order, the trigger sent once the resolve was answered.
    /// </summary>
    [Fact]
    public async Task A_check_that_resolves_a_group_and_fires_it_again_reaches_a_webhook_resolve_first()
    {
        var wire = new GatedWebhook("hooks.invalid");
        var ev = NewEvaluator(dispatcher: new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire));
        _more.Add(ev);
        AlertChannel[] hook = [new WebhookChannel { Url = "https://hooks.invalid/x" }];
        Write(_t0, "payments", 5);
        Save(SplitRule("changed", 3, b => b.Channels = hook));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));
        await Until(() => wire.Of("hooks.invalid").Count == 1, "the first trigger");
        wire.Let("hooks.invalid", 0);

        Save(SplitRule("changed", 3, b => { b.Filter = "@l = 'Error' and @service = 'payments'"; b.Channels = hook; }));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(2));
        await Until(() => wire.Of("hooks.invalid").Count == 2, "the resolve");   // held: the trigger after it waits for its answer
        wire.Let("hooks.invalid", 1);
        await Until(() => wire.Of("hooks.invalid").Count == 3, "the trigger again");
        wire.Free("hooks.invalid");

        Assert.Equal(new[] { ("firing", (string?)null), ("resolved", "rule changed"), ("firing", null) },
            wire.Of("hooks.invalid").Select(r => (r.State, r.Note)));
        Assert.True(wire.InTurn("hooks.invalid"), "the trigger went out before the resolve before it was answered");
    }

    /// <summary>
    /// A rule's notifications go one check after another at a channel: the resolve a check decides
    /// does not overtake, at a receiver slow to answer, the trigger of the check before it — it waits
    /// its turn, and is sent once that trigger was answered. The receiver holds the trigger until the
    /// test lets it go: no clock decides the order.
    /// </summary>
    [Fact]
    public async Task A_checks_notifications_go_after_the_ones_of_the_check_before_it()
    {
        var wire = new GatedWebhook("hooks.invalid");
        var ev = NewEvaluator(dispatcher: new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire));
        _more.Add(ev);
        AlertChannel hook = new WebhookChannel { Url = "https://hooks.invalid/x" };
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("in-turn", 3, b => b.Channels = [hook]));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));   // fires: the receiver holds the trigger
        await Until(() => wire.Of("hooks.invalid").Count == 1, "the trigger");

        Save(SplitRule("in-turn", 3, b => { b.Filter = "@l = 'Error' and @service = 'nowhere'"; b.Channels = [hook]; }));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(2));   // closed, "rule changed", while the trigger is held: it waits its turn
        Assert.Equal(1, ev.WaitingForTest(rule.Id, hook));
        Assert.Single(wire.Of("hooks.invalid"));

        wire.Let("hooks.invalid", 0);
        await Until(() => wire.Of("hooks.invalid").Count == 2, "the resolve");
        wire.Free("hooks.invalid");
        Assert.Equal(new[] { ("firing", (string?)null), ("resolved", "rule changed") }, wire.Of("hooks.invalid").Select(r => (r.State, r.Note)));
        Assert.True(wire.InTurn("hooks.invalid"), "the resolve went out before the trigger before it was answered");
    }

    /// <summary>
    /// A channel slow to answer holds back its own notifications only: the rule's other channel gets
    /// check 2's at once, while the slow one gets them once it answered check 1's — each in the order
    /// decided. A part that has gone no longer counts as waiting: check 3's waits behind check 2's
    /// with no word of a ceiling, though one may wait at most.
    /// </summary>
    [Fact]
    public async Task A_slow_channel_holds_back_its_own_notifications_only_each_in_turn()
    {
        var wire = new GatedWebhook("slow.invalid");
        var ev = NewEvaluator(dispatcher: new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire));
        _more.Add(ev);
        ev.MaxWaitingBatches = 1;
        AlertChannel slow = new WebhookChannel { Url = "https://slow.invalid/x" };
        AlertChannel fast = new WebhookChannel { Url = "https://fast.invalid/x" };
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("two-channels", 3, b => { b.Repeat = TimeSpan.FromMinutes(1); b.Channels = [slow, fast]; }));
        DateTimeOffset Check(int k) => _t0.AddMinutes(k);

        await ev.EvaluateOnceAsync(Check(1));   // fires: the slow channel holds it
        await Until(() => wire.Of("slow.invalid").Count == 1 && wire.Of("fast.invalid").Count == 1, "check 1 at both channels");
        await ev.EvaluateOnceAsync(Check(2));   // sent again: at the fast channel at once, at the slow one in its turn
        await Until(() => wire.Of("fast.invalid").Count == 2, "check 2 at the fast channel");
        Assert.Equal(1, ev.WaitingForTest(rule.Id, slow));
        Assert.Single(wire.Of("slow.invalid"));

        wire.Let("slow.invalid", 0);
        await Until(() => wire.Of("slow.invalid").Count == 2, "check 2 at the slow channel");
        Assert.Equal(0, ev.WaitingForTest(rule.Id, slow));   // gone: no longer counted as waiting
        await ev.EvaluateOnceAsync(Check(3));   // behind check 2's, held: the one that may wait
        await Until(() => wire.Of("fast.invalid").Count == 3, "check 3 at the fast channel");
        Assert.Equal(1, ev.WaitingForTest(rule.Id, slow));

        wire.Free("slow.invalid");
        await Until(() => wire.Of("slow.invalid").Count == 3 && wire.AllAnswered("slow.invalid"), "check 3 at the slow channel");
        foreach (var host in new[] { "slow.invalid", "fast.invalid" })
        {
            Assert.Equal([Check(1), Check(2), Check(3)], wire.Ats(host));
            Assert.True(wire.InTurn(host), "a check's notification reached " + host + " before the one before it was answered");
        }
        Assert.DoesNotContain(_log.Lines, l => l.Contains("already wait", StringComparison.Ordinal));
    }

    /// <summary>
    /// Past the parts that may wait at a channel (MaxWaitingBatches), the oldest waiting goes at once,
    /// beside the one the receiver has not answered, and the newest waits at the end: none overtakes
    /// one decided before it. The log names the channel — its place in the rule, its type — at most
    /// once a minute; the rule's other channel never waits.
    /// </summary>
    [Fact]
    public async Task Past_the_parts_that_may_wait_at_a_channel_the_oldest_goes_and_none_overtakes_an_older_one()
    {
        var time = new ManualTimeProvider();
        var wire = new GatedWebhook("slow.invalid");
        var ev = NewEvaluator(dispatcher: new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire), time: time);
        _more.Add(ev);
        ev.MaxWaitingBatches = 2;
        AlertChannel fast = new WebhookChannel { Url = "https://fast.invalid/x" };
        AlertChannel slow = new WebhookChannel { Url = "https://slow.invalid/x" };
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("ceiling", 3, b => { b.Repeat = TimeSpan.FromMinutes(1); b.Channels = [fast, slow]; }));
        DateTimeOffset Check(int k) => _t0.AddMinutes(k);
        List<string> Said() => [.. _log.Lines.Where(l => l.Contains("already wait", StringComparison.Ordinal))];

        for (int k = 1; k <= 3; k++)
        {
            await ev.EvaluateOnceAsync(Check(k));   // 1 held at the slow channel; 2 and 3 wait there
            await Until(() => wire.Of("fast.invalid").Count == k, $"check {k} at the fast channel");
        }
        Assert.Single(wire.Of("slow.invalid"));
        Assert.Equal(2, ev.WaitingForTest(rule.Id, slow));
        Assert.Empty(Said());

        await ev.EvaluateOnceAsync(Check(4));   // past the ceiling: 2 goes now, beside 1; 4 waits behind 3
        await Until(() => wire.Of("slow.invalid").Count == 2 && wire.Of("fast.invalid").Count == 4, "the oldest waiting");
        Assert.Equal([Check(1), Check(2)], wire.Ats("slow.invalid"));
        Assert.Equal(2, ev.WaitingForTest(rule.Id, slow));
        Assert.Equal(
            "Alert rule ceiling: 2 of its checks' notifications already wait for its channel 2 (webhook), which has not answered "
          + "the one before them, so the oldest of them went without waiting for that answer — that receiver may get them out of "
          + "the order they were decided in. The rule's other channels keep theirs. Said at most once a minute per channel",
            Assert.Single(Said()));

        await ev.EvaluateOnceAsync(Check(5));   // again within the minute: 3 goes, 5 waits — not said again
        await Until(() => wire.Of("slow.invalid").Count == 3 && wire.Of("fast.invalid").Count == 5, "check 3 at the slow channel");
        Assert.Single(Said());
        time.Advance(TimeSpan.FromMinutes(1));
        await ev.EvaluateOnceAsync(Check(6));   // a minute on: 4 goes, 6 waits — said again
        await Until(() => wire.Of("slow.invalid").Count == 4 && wire.Of("fast.invalid").Count == 6, "check 4 at the slow channel");
        Assert.Equal(2, Said().Count);

        wire.Free("slow.invalid");
        await Until(() => wire.Of("slow.invalid").Count == 6 && wire.AllAnswered("slow.invalid"), "every check at the slow channel");
        Assert.Equal(Enumerable.Range(1, 6).Select(Check), wire.Ats("slow.invalid"));
        var got = wire.Of("slow.invalid");
        Assert.True(got[4].Came >= got[3].Answered && got[5].Came >= got[4].Answered, "5 or 6 went before the one before it was answered");
        await Until(() => wire.Of("fast.invalid").Count == 6, "every check at the fast channel");
        Assert.Equal(Enumerable.Range(1, 6).Select(Check), wire.Ats("fast.invalid"));
        Assert.True(wire.InTurn("fast.invalid"));
        Assert.All(Said(), l => Assert.Contains("its channel 2 (webhook)", l));
    }

    /// <summary>
    /// A rule whose check's notifications cannot be handed to its channels is said in the log, and
    /// the tick goes on: the rule checked after it hands its own over.
    /// </summary>
    [Fact]
    public async Task A_rule_whose_notifications_cannot_be_handed_over_does_not_end_the_tick()
    {
        Write(_t0, "payments", 5);
        Save(SplitRule("first", 3));
        Save(SplitRule("second", 3));
        var handed = new ConcurrentQueue<string>();
        int batches = 0;
        _evaluator._onSendForTest = batch =>
        {
            if (Interlocked.Increment(ref batches) == 1) throw new InvalidOperationException("the hand-over failed");
            handed.Enqueue(batch[0].Rule.Id);
        };

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));

        Assert.Equal(2, batches);
        string other  = Assert.Single(handed);
        string failed = other == "first" ? "second" : "first";
        Assert.Single(_log.Lines, l => l.Contains("could not be handed to its channels", StringComparison.Ordinal)
                                    && l.Contains(failed, StringComparison.Ordinal));
    }

    /// <summary>
    /// A rule whose check fails is passed by — its state says "failed", since the first failure —
    /// and said in the log at most once a minute, with how many of its checks failed since the last
    /// such line.
    /// </summary>
    [Fact]
    public async Task A_rule_whose_check_fails_is_passed_by_and_said_at_most_once_a_minute()
    {
        var time = new ManualTimeProvider();
        var ev = NewEvaluator(time: time);
        _more.Add(ev);
        var rule = Save(new AlertRule
        {
            Id = "throws", Name = "throws", Source = AlertSource.Metric, Metric = "m", Threshold = 1,
            Window = TimeSpan.FromMinutes(5),
        });
        List<string> Said() => [.. _log.Lines.Where(l => l.StartsWith("Failed to evaluate alert rule throws", StringComparison.Ordinal))];

        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));   // the metric store throws
        await ev.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Contains("(skipped: failed). 0 more of its checks failed", Assert.Single(Said()));
        Assert.Equal(new AlertSkip("failed", _t0.AddMinutes(1)), ev.GetStates().Single(s => s.RuleId == rule.Id).Skipped);

        time.Advance(TimeSpan.FromMinutes(1));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(3));
        Assert.Equal(2, Said().Count);
        Assert.Contains("(skipped: failed). 1 more of its checks failed", Said()[1]);

        time.Advance(TimeSpan.FromMinutes(1));   // the count starts over at each line
        await ev.EvaluateOnceAsync(_t0.AddMinutes(4));
        Assert.Equal(3, Said().Count);
        Assert.Contains("(skipped: failed). 0 more of its checks failed", Said()[2]);

        // A restart knows nothing of the failures before it: the rule is not passed by until a check fails again.
        var restarted = Restart();
        Assert.Null(restarted.GetStates().Single(s => s.RuleId == rule.Id).Skipped);
    }

    /// <summary>
    /// A stop waits for what the last check handed to the channels: a notification still on the wire
    /// when the stop comes reaches its receiver — the stop ends with its answer, no time passed on
    /// its clock.
    /// </summary>
    [Fact]
    public async Task A_stop_waits_for_the_notifications_the_last_check_handed_over()
    {
        var time = new ManualTimeProvider();
        var wire = new GatedWebhook("hooks.invalid");
        var ev = NewEvaluator(dispatcher: new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire), time: time);
        _more.Add(ev);
        Write(_t0, "payments", 5);
        Save(SplitRule("stop", 3, b => b.Channels = [new WebhookChannel { Url = "https://hooks.invalid/x" }]));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));
        await Until(() => wire.Of("hooks.invalid").Count == 1, "the notification on the wire");

        var stop = ev.DisposeAsync().AsTask();
        await Until(() => time.ActiveTimers > 0, "the stop waiting on its clock");
        Assert.False(stop.IsCompleted);
        wire.Let("hooks.invalid", 0);
        await stop.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(wire.AllAnswered("hooks.invalid"));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("not waited for", StringComparison.Ordinal));
    }

    /// <summary>
    /// And when that wait cannot be set up — out of memory at the await (AlertShutdownTests has the wait for the loop):
    /// the stop still returns only after they are answered. The teardown's await of the drain, or the drain's own await.
    /// </summary>
    [Theory]
    [InlineData("<DisposeCoreAsync>", "Shutdown could not set up its wait for the drain of the alert notifications")]
    [InlineData("<DrainSendsAsync>", "Shutdown could not set up its wait for the alert notifications still being sent")]
    public async Task A_stop_that_cannot_set_up_its_wait_still_waits_for_the_notifications(string failedIn, string line)
    {
        var time = new ManualTimeProvider();
        var wire = new GatedWebhook("hooks.invalid");
        var ev = NewEvaluator(dispatcher: new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire), time: time);
        _more.Add(ev);
        Write(_t0, "payments", 5);
        Save(SplitRule("stop", 3, b => b.Channels = [new WebhookChannel { Url = "https://hooks.invalid/x" }]));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));
        await Until(() => wire.Of("hooks.invalid").Count == 1, "the notification on the wire");
        await Until(() => ev.LoopEndedForTest, "the loop, which this evaluator never runs, to end");   // so the wait failed is the second

        int failed = 0;
        bool Fails(Type stateMachine)
        {
            if (stateMachine.DeclaringType != typeof(AlertEvaluator) || !stateMachine.Name.Contains(failedIn, StringComparison.Ordinal)) return false;
            Interlocked.Increment(ref failed);
            return true;
        }

        var stop = Task.Run(() =>
        {
            Ameto.Core.OwnerAsync.FirstSuspensionFailsForTest.Value = Fails;
            Ameto.Core.OwnerAsync.LaterSuspensionFailsForTest.Value = (t, _) => Fails(t);
            return ev.DisposeAsync().AsTask();
        });
        await Until(() => Volatile.Read(ref failed) > 0, "the wait for the notifications to fail");
        bool left = stop.Wait(200);   // a pause that can only give a stop that does not wait the time to return
        wire.Let("hooks.invalid", 0);
        await stop.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(left, "the stop returned with a notification still on the wire");
        Assert.True(wire.AllAnswered("hooks.invalid"));
        Assert.Single(_log.Lines, l => l.StartsWith(line, StringComparison.Ordinal));   // said: nothing did before
        // The drain itself was polled for, and ended: not the fallback for a drain that never began, nor its line.
        Assert.DoesNotContain(_log.Lines, static l => l.StartsWith("Shutdown could not take the list", StringComparison.Ordinal));
    }

    /// <summary>
    /// And when the drain fails before its own wait — its list of the sends, or the wait over them, cannot be made (out of
    /// memory, at their allocation): the stop still waits for what is on the wire, polled for on the same limit and clock,
    /// says how it waited, and says what was still unanswered at the limit. It used to return at once, with no line.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stop_whose_list_of_the_sends_cannot_be_made_still_waits_for_them(bool answered)
    {
        var time = new ManualTimeProvider();
        var wire = new GatedWebhook("hooks.invalid");
        var ev = NewEvaluator(dispatcher: new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire), time: time);
        _more.Add(ev);
        Write(_t0, "payments", 5);
        Save(SplitRule("stop", 3, b => b.Channels = [new WebhookChannel { Url = "https://hooks.invalid/x" }]));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));
        await Until(() => wire.Of("hooks.invalid").Count == 1, "the notification on the wire");

        int drains = 0;
        ev._onSendDrainForTest = () =>
        {
            Interlocked.Increment(ref drains);
            throw new OutOfMemoryException("test: the list of the sends could not be allocated");
        };
        // On a thread of its own: the poll that stands in for the wait is made on the caller's.
        var stop = Task.Run(() => ev.DisposeAsync().AsTask());
        await Until(() => Volatile.Read(ref drains) > 0, "the drain to begin");
        time.Advance(ev.SendDrainLimit - TimeSpan.FromTicks(1));
        await Task.WhenAny(stop, Task.Delay(200));   // a pause that can only give a stop that does not wait the time to return
        bool left = stop.IsCompleted;
        if (answered) wire.Let("hooks.invalid", 0);
        else          time.Advance(TimeSpan.FromMilliseconds(1));   // past the limit: the poll reads it in doubles
        await stop.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(left, "the stop returned with a notification still on the wire, inside its limit");
        Assert.Equal(1, Volatile.Read(ref drains));
        Assert.Single(_log.Lines, l => l.StartsWith(
            "Shutdown could not take the list of the alert notifications still being sent; it polled for them, up to 5s", StringComparison.Ordinal));
        if (answered)
        {
            Assert.True(wire.AllAnswered("hooks.invalid"));
            Assert.DoesNotContain(_log.Lines, l => l.Contains("not waited for", StringComparison.Ordinal));
        }
        else
        {
            Assert.Single(_log.Lines, l => l.Contains(
                "not waited for past 5s — 1 batch(es), one per check, with a part on the wire or waiting its turn at its receiver, "
              + "of 1 rule(s): stop. A receiver may not have got them", StringComparison.Ordinal));
            wire.Free("hooks.invalid");
        }
    }

    /// <summary>
    /// A receiver that does not answer holds the stop for its limit, on the clock, and no longer; the
    /// log says what was not waited for — the batches still unanswered when the limit came, of which
    /// rules: not one answered while the stop waited.
    /// </summary>
    [Fact]
    public async Task A_stop_waits_for_a_receiver_that_does_not_answer_no_longer_than_its_limit()
    {
        var time = new ManualTimeProvider();
        var wire = new GatedWebhook("stuck.invalid", "late.invalid");
        var ev = NewEvaluator(dispatcher: new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire), time: time);
        _more.Add(ev);
        Write(_t0, "payments", 5);
        Save(SplitRule("stuck", 3, b => b.Channels = [new WebhookChannel { Url = "https://stuck.invalid/x" }]));
        Save(SplitRule("late",  3, b => b.Channels = [new WebhookChannel { Url = "https://late.invalid/x" }]));
        await ev.EvaluateOnceAsync(_t0.AddMinutes(1));
        await Until(() => wire.Of("stuck.invalid").Count == 1 && wire.Of("late.invalid").Count == 1, "both on the wire");

        var stop = ev.DisposeAsync().AsTask();
        await Until(() => time.ActiveTimers > 0, "the stop waiting on its clock");
        wire.Let("late.invalid", 0);   // answered while the stop waits
        await Until(() => ev.SendingCountForTest == 1, "the late rule's batch to end");
        time.Advance(ev.SendDrainLimit - TimeSpan.FromTicks(1));
        Assert.False(stop.IsCompleted);
        time.Advance(TimeSpan.FromTicks(1));
        await stop.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(wire.Of("stuck.invalid").Where(r => r.Answered != 0));
        Assert.Single(_log.Lines, l => l.Contains(
            "not waited for past 5s — 1 batch(es), one per check, with a part on the wire or waiting its turn at its receiver, "
          + "of 1 rule(s): stuck. A receiver may not have got them", StringComparison.Ordinal));
        wire.Free("stuck.invalid");
    }

    /// <summary>
    /// A read that ran out of its budget is partial, and a partial count is a floor: it may keep a
    /// "≥" group firing, never resolve it. Here the second check reads nothing at all — every group
    /// absent, a 0 that would have resolved them — and the groups stay as they were.
    /// </summary>
    [Fact]
    public async Task A_partial_read_does_not_resolve_a_firing_group()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("partial", 3));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        _sent.Clear();

        _evaluator.RuleEvaluationBudget = TimeSpan.Zero;   // expired before the read starts
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));

        Assert.Equal(AlertState.Firing, GroupsOf(StateOf(rule))["payments"].State);
        Assert.Empty(_sent);
        // Read, partial — not a read that threw, which would leave the group as it was too.
        Assert.Equal(_t0.AddMinutes(2), StateOf(rule).EvaluatedAt);
        Assert.DoesNotContain(_log.Lines, l => l.Contains("Failed to evaluate", StringComparison.Ordinal));
    }

    // ── Incidents, one after another ─────────────────────────────────────────────

    /// <summary>
    /// A rule that fires at once (For = 0) announces every incident, not only its first: fired,
    /// resolved, past the threshold again — announced and in the history again. In main the second
    /// incident went unannounced until a restart. Within the cooldown the announcement waits, and goes
    /// out when the cooldown is over.
    /// </summary>
    [Fact]
    public async Task Every_incident_is_announced_not_only_the_first()
    {
        Write(_t0, "payments", 5);
        Write(_t0.AddMinutes(20), "payments", 5);
        var plain = Save(new AlertRule
        {
            Id = "again", Name = "again", Source = AlertSource.Log, Filter = "@l = 'Error'", Threshold = 3,
            Window = TimeSpan.FromMinutes(5), For = TimeSpan.Zero, Cooldown = TimeSpan.Zero,
        });
        var split = Save(SplitRule("again-split", 3));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));      // first incident
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(10));     // resolved
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(21));     // second incident

        foreach (var rule in new[] { plain, split })
        {
            var sent = _sent.Where(e => e.Rule.Id == rule.Id).Select(e => e.State);
            Assert.Equal(new[] { AlertState.Firing, AlertState.Ok, AlertState.Firing }, sent);
            Assert.Equal(2, _evaluator.GetHistory().Count(h => h.RuleId == rule.Id && h.State == AlertState.Firing));
        }
    }

    [Fact]
    public async Task An_incident_within_the_cooldown_is_announced_when_the_cooldown_is_over()
    {
        Write(_t0, "payments", 5);
        Write(_t0.AddMinutes(8), "payments", 5);
        Write(_t0.AddMinutes(14), "payments", 5);
        Save(new AlertRule
        {
            Id = "cool", Name = "cool", Source = AlertSource.Log, Filter = "@l = 'Error'", Threshold = 3,
            Window = TimeSpan.FromMinutes(5), For = TimeSpan.Zero, Cooldown = TimeSpan.FromMinutes(15),
        });

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));      // fires: announced
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(7));      // resolved
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(9));      // past it again, eight minutes in: inside the cooldown
        Assert.Equal(new[] { AlertState.Firing, AlertState.Ok }, _sent.Select(e => e.State));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(16));     // still past it, the cooldown over: announced now
        Assert.Equal(new[] { AlertState.Firing, AlertState.Ok, AlertState.Firing }, _sent.Select(e => e.State));
    }

    // ── A dead-man's switch ─────────────────────────────────────────────────────

    /// <summary>
    /// A plain dead-man's switch whose scan ran out of its budget read a floor of 0 — no proof that no
    /// event came — and fired "no event" over a window nobody read. One rule for a partial read on
    /// every log road now: the floor decides only what a floor can, and this rule is left as it was.
    /// </summary>
    [Fact]
    public async Task A_dead_mans_switch_does_not_fire_on_a_scan_cut_short()
    {
        Write(_t0, "billing", 3);
        var rule = Save(new AlertRule
        {
            Id = "dm", Name = "dm", Source = AlertSource.Log, Filter = "@l = 'Error'", NoData = true,
            Window = TimeSpan.FromMinutes(5), Cooldown = TimeSpan.Zero,
        });

        _evaluator.RuleEvaluationBudget = TimeSpan.Zero;
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Equal(AlertState.Ok, StateOf(rule).State);
        Assert.Empty(_sent);

        _evaluator.RuleEvaluationBudget = TimeSpan.FromSeconds(10);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));
        Assert.Equal((AlertState.Ok, 3d), (StateOf(rule).State, StateOf(rule).LastValue));
    }

    /// <summary>The switch's condition is count &lt; 1, whatever threshold was stored beside it.</summary>
    [Fact]
    public async Task A_dead_mans_switch_compares_with_1_not_the_stored_threshold()
    {
        Write(_t0, "billing", 3);
        var rule = Save(new AlertRule
        {
            Id = "dm5", Name = "dm5", Source = AlertSource.Log, Filter = "@l = 'Error'", NoData = true,
            Comparator = AlertComparator.LessThan, Threshold = 5, Window = TimeSpan.FromMinutes(5), Cooldown = TimeSpan.Zero,
        });

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));      // 3 events: "< 5" would fire, "< 1" does not
        Assert.Equal((AlertState.Ok, 3d), (StateOf(rule).State, StateOf(rule).LastValue));
    }

    /// <summary>
    /// A split dead-man's switch knows its healthy groups after a restart too — each group's row is
    /// written when it is admitted, not only when its state changes — so a service that goes quiet
    /// before it is seen again fires, as it does for an evaluator that kept running.
    /// </summary>
    [Fact]
    public async Task A_split_dead_mans_switch_keeps_its_healthy_groups_across_a_restart()
    {
        Write(_t0, "orders", 1);
        Write(_t0, "billing", 1);
        Write(_t0.AddMinutes(10), "billing", 1);
        var rule = Save(SplitRule("quiet", 1, b => { b.Filter = null; b.NoData = true; }));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Equal(2, StateOf(rule).GroupsTotal);

        var restarted = NewEvaluator();
        _more.Add(restarted);
        Assert.Equal(2, restarted.GetStates().Single(s => s.RuleId == rule.Id).GroupsTotal);

        await restarted.EvaluateOnceAsync(_t0.AddMinutes(12));      // window [t0+7m, t0+12m]: billing only
        Assert.Equal("orders", Assert.Single(Assert.Single(_sent).Groups).Label);
    }

    /// <summary>A rule at its limit counts the groups it saw and does not track — quiet ones too — in its state.</summary>
    [Fact]
    public async Task A_rule_at_its_limit_counts_the_groups_it_does_not_track()
    {
        Write(_t0, "a", 9);
        Write(_t0, "b", 8);
        Write(_t0, "c", 1);
        Write(_t0, "d", 7);
        var rule = Save(SplitRule("count-untracked", 5, b => b.MaxGroups = 2));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));

        var s = StateOf(rule);
        Assert.Equal(new[] { "a", "b" }, s.Groups!.Select(g => g.Label));
        Assert.Equal(1, s.GroupsOverLimit);     // d: past the threshold, no slot
        Assert.Equal(2, s.GroupsNotTracked);    // d, and c — quiet, no slot either
    }

    /// <summary>
    /// A select and a split rule over a log store that cannot answer keep what they had, as a plain
    /// count does (#94, #95). Both fire; the store stops and starts again over the same directory with
    /// its catalog still loading — the first checks after a restart — then loads, then closes outside
    /// any host stop. While it cannot answer, the rule and its firing group stay firing, nothing is
    /// sent or resolved, and each rule says why it is not checked; once it can, both are read again.
    /// </summary>
    [Fact]
    public async Task A_select_and_a_split_rule_keep_their_state_over_a_loading_or_closed_store()
    {
        for (int i = 0; i < 3; i++) Write(_t0.AddSeconds(i), "payments", elapsed: 900);
        Write(_t0, "checkout", 1);
        var split  = Save(SplitRule("held-split", 2));
        var select = Save(SplitRule("held-select", 500, b =>
        {
            b.GroupBy = null; b.PerGroup = false; b.Comparator = AlertComparator.GreaterThan;
            b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Avg, Property = "Elapsed" };
        }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Equal((AlertState.Firing, AlertState.Firing), (StateOf(split).State, StateOf(select).State));
        int sent = _sent.Count;

        await _engine.DisposeAsync();   // its last flush puts the events in cold segments
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        StorageEngine.HoldCatalogScanForTest.Value = hold.Task;
        try { OpenEngine(); }
        finally { StorageEngine.HoldCatalogScanForTest.Value = null; }

        try
        {
            Assert.Equal(QueryAvailability.Loading, _engine.Availability);
            var restarted = NewEvaluator();
            _more.Add(restarted);
            AlertStateSnapshot Of(AlertRule r) => restarted.GetStates().Single(s => s.RuleId == r.Id);
            void AssertHeld(string why)
            {
                Assert.Equal((AlertState.Firing, why), (Of(split).State, Of(split).Skipped?.Reason));
                Assert.Equal((AlertState.Firing, why), (Of(select).State, Of(select).Skipped?.Reason));
                Assert.Equal(AlertState.Firing, Of(split).Groups!.Single(g => g.Label == "payments").State);
                Assert.Equal(sent, _sent.Count);
            }

            await restarted.EvaluateOnceAsync(_t0.AddMinutes(2));
            AssertHeld("loading");

            hold.SetResult();
            await _engine.CatalogLoaded.WaitAsync(TimeSpan.FromSeconds(60));
            await restarted.EvaluateOnceAsync(_t0.AddMinutes(3));
            Assert.Null(Of(split).Skipped);
            Assert.Null(Of(select).Skipped);
            Assert.Equal((AlertState.Firing, 900d), (Of(select).State, Of(select).LastValue));
            Assert.Equal(sent, _sent.Count);   // read again, still firing: nothing new to say

            await _engine.DisposeAsync();      // closed, and no host is stopping
            await restarted.EvaluateOnceAsync(_t0.AddMinutes(4));
            AssertHeld("closed");
            Assert.DoesNotContain(restarted.GetHistory(), h => h.State == AlertState.Ok);
        }
        finally { hold.TrySetResult(); }
    }

    // ── Across a restart ────────────────────────────────────────────────────────

    /// <summary>
    /// A group's acknowledgement and escalation are kept across a restart: an acknowledged group is not
    /// re-sent, and an escalated one not escalated again, by the first check after it.
    /// </summary>
    [Fact]
    public async Task A_groups_acknowledgement_and_escalation_survive_a_restart()
    {
        Write(_t0, "payments", 5);
        Write(_t0, "checkout", 5);
        var rule = Save(SplitRule("esc", 3, b => { b.Repeat = TimeSpan.FromMinutes(1); b.Escalate = TimeSpan.FromMinutes(2); }));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));      // both fire
        var ids = GroupsOf(StateOf(rule));
        Assert.True(_evaluator.Acknowledge(rule.Id, "ops", ids["payments"].Id));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(4));      // checkout: re-sent and escalated; payments: neither
        Assert.Contains(_sent, e => e.IsEscalation && e.Groups.Single().Label == "checkout");
        _sent.Clear();

        var restarted = NewEvaluator();
        _more.Add(restarted);
        var payments = restarted.GetStates().Single(s => s.RuleId == rule.Id).Groups!.Single(g => g.Label == "payments");
        Assert.Equal("ops", payments.AckedBy);

        await restarted.EvaluateOnceAsync(_t0.AddMinutes(4.5));
        Assert.DoesNotContain(_sent, e => e.IsEscalation);                                   // checkout was escalated already
        Assert.DoesNotContain(_sent, e => e.Groups.Any(g => g.Label == "payments"));          // payments is acknowledged
    }

    /// <summary>A silence of one group is still one group's silence after a restart.</summary>
    [Fact]
    public async Task A_groups_silence_stays_the_groups_across_a_restart()
    {
        Write(_t0, "payments", 5);
        Write(_t0, "checkout", 5);
        var rule = Save(SplitRule("hush", 3));
        string payments = IdBefore("payments");
        _evaluator.AddSilence(new AlertSilence
        {
            Id = "s1", RuleId = rule.Id, GroupId = payments, Group = "payments", Until = DateTimeOffset.UtcNow.AddHours(1),
        });
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // both fire, payments muted
        Assert.Equal("checkout", Assert.Single(Assert.Single(_sent).Groups).Label);

        var restarted = NewEvaluator();
        _more.Add(restarted);
        var silence = Assert.Single(restarted.GetSilences());
        Assert.Equal((payments, "payments"), (silence.GroupId, silence.Group));

        _sent.Clear();
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(8));       // nothing in the window: both resolve — payments silenced, checkout said
        Assert.Equal("checkout", Assert.Single(Assert.Single(_sent).Groups).Label);
    }

    /// <summary>A Pending group keeps the For credit it was seen to earn across a restart, as a rule does (#94).</summary>
    [Fact]
    public async Task A_pending_groups_for_credit_survives_a_restart()
    {
        Write(_t0, "payments", 5);
        Write(_t0.AddMinutes(2), "payments", 5);
        var rule = Save(SplitRule("pending", 3, b => b.For = TimeSpan.FromMinutes(2)));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));      // pending
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(2));      // a minute of credit
        Assert.Equal(AlertState.Pending, GroupsOf(StateOf(rule))["payments"].State);

        var restarted = NewEvaluator();
        _more.Add(restarted);
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(4));       // restarted at once: the minute down adds nothing
        Assert.Equal(AlertState.Pending, restarted.GetStates().Single(s => s.RuleId == rule.Id).Groups!.Single().State);
        await restarted.EvaluateOnceAsync(_t0.AddMinutes(5));       // a second minute seen: past For
        Assert.Equal(AlertState.Firing, restarted.GetStates().Single(s => s.RuleId == rule.Id).Groups!.Single().State);
    }

    // ── Worst group, history ─────────────────────────────────────────────────────

    /// <summary>A rule grouped but not split compares its worst group: the largest above, the smallest below.</summary>
    [Fact]
    public async Task A_rule_grouped_but_not_split_compares_its_worst_group()
    {
        Write(_t0, "payments", 5);
        Write(_t0, "checkout", 3);
        var above = Save(SplitRule("worst-above", 4, b => { b.PerGroup = false; b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Count }; }));
        var below = Save(SplitRule("worst-below", 4, b =>
        {
            b.PerGroup = false; b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Count }; b.Comparator = AlertComparator.LessThan;
        }));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));

        Assert.Equal((AlertState.Firing, 5d), (StateOf(above).State, StateOf(above).LastValue));
        Assert.Equal((AlertState.Firing, 3d), (StateOf(below).State, StateOf(below).LastValue));
        Assert.All(_sent, e => Assert.Empty(e.Groups));
    }

    /// <summary>A rule grouped but not split decides nothing on a read cut short that a floor cannot decide.</summary>
    [Fact]
    public async Task A_rule_grouped_but_not_split_decides_nothing_on_a_read_cut_short()
    {
        Write(_t0, "payments", 5);
        var rule = Save(SplitRule("worst-partial", 4, b => { b.PerGroup = false; b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Count }; }));
        _evaluator.RuleEvaluationBudget = TimeSpan.Zero;
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Equal((AlertState.Ok, DateTimeOffset.MinValue), (StateOf(rule).State, StateOf(rule).EvaluatedAt));
        Assert.Equal(new AlertSkip("partial", _t0.AddMinutes(1)), StateOf(rule).Skipped);   // and says so
    }

    /// <summary>
    /// A rule by its smallest count decides nothing on a read cut short: the group with the fewest
    /// events is the one a read is least likely to reach, so the groups it reached prove no recovery.
    /// Here the read stops at the aggregation's cap on distinct groups — 10 000 services of two
    /// errors each, newer than the one error of "auth", which a newest-first read never reaches — and
    /// the rule stays firing, where the smallest count read (2, not below 2) would have resolved it.
    /// </summary>
    [Fact]
    public async Task A_rule_by_its_smallest_count_decides_nothing_on_a_read_that_missed_groups()
    {
        Write(_t0, "auth", 1);
        var rule = Save(SplitRule("fewest", 2, b =>
        {
            b.PerGroup = false; b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Count }; b.Comparator = AlertComparator.LessThan;
        }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));
        Assert.Equal((AlertState.Firing, 1d), (StateOf(rule).State, StateOf(rule).LastValue));
        _sent.Clear();

        for (int i = 0; i < AggregationParser.MaxGroups; i++) Write(_t0.AddMinutes(2).AddMilliseconds(i), $"svc-{i}", 2);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));

        Assert.Equal((AlertState.Firing, 1d), (StateOf(rule).State, StateOf(rule).LastValue));
        Assert.Empty(_sent);
        Assert.Equal(new AlertSkip("partial", _t0.AddMinutes(3)), StateOf(rule).Skipped);
    }

    /// <summary>
    /// A count read in part is a floor, and decides a "&lt;" rule where no event the read missed can
    /// be below the threshold. Cut short here by the scan budget, with a value for what it read: a
    /// count with no keys is the window's one count, so a floor at the threshold resolves it; by its
    /// fewest group under "count &lt; 1" a floor resolves too — a group is in the window by its
    /// events, so one the read missed has at least 1 — and under "count(P) &lt; 1" it waits: a group
    /// may hold no event with P, and be one the read missed.
    /// </summary>
    [Fact]
    public async Task A_count_read_in_part_resolves_a_less_than_rule_only_where_no_group_it_missed_can_be_below()
    {
        var count = new AlertMeasure { Kind = AlertMeasureKind.Count };
        var ofP   = new AlertMeasure { Kind = AlertMeasureKind.CountOf, Property = "Elapsed" };
        var whole = Save(SplitRule("of-p-whole", 5, b =>
        {
            b.GroupBy = null; b.PerGroup = false; b.Measure = ofP; b.Comparator = AlertComparator.LessThan;
        }));
        var fewest = Save(SplitRule("fewest-under-1", 1, b =>
        {
            b.PerGroup = false; b.Measure = count; b.Comparator = AlertComparator.LessThan;
        }));
        var fewestOfP = Save(SplitRule("of-p-under-1", 1, b =>
        {
            b.PerGroup = false; b.Measure = ofP; b.Comparator = AlertComparator.LessThan;
        }));
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));   // no event: every count is 0
        Assert.All(new[] { whole, fewest, fewestOfP }, r => Assert.Equal(AlertState.Firing, StateOf(r).State));

        for (int i = 0; i < 8; i++) Write(_t0.AddMinutes(2).AddSeconds(i), "payments", elapsed: 10);
        _evaluator.LogScanBudget = 5;
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(3));

        Assert.Equal((AlertState.Ok, 5d, (AlertSkip?)null), (StateOf(whole).State, StateOf(whole).LastValue, StateOf(whole).Skipped));
        Assert.Equal((AlertState.Ok, 5d, (AlertSkip?)null), (StateOf(fewest).State, StateOf(fewest).LastValue, StateOf(fewest).Skipped));
        Assert.Equal(AlertState.Firing, StateOf(fewestOfP).State);
        Assert.Equal(new AlertSkip("partial", _t0.AddMinutes(3)), StateOf(fewestOfP).Skipped);
    }

    /// <summary>
    /// A log read cut short is no sample of its window, as a trace rule's span read is: an average of
    /// the events it reached decides nothing — on a rule split by groups or not — and the state says
    /// the check decided nothing. Cut short here by the aggregation's cap on distinct groups, with a
    /// value for every group it kept, each past the threshold. A whole read clears that.
    /// </summary>
    [Fact]
    public async Task A_log_measure_read_in_part_decides_nothing_and_the_state_says_so()
    {
        // One service more than an aggregation keeps groups for: the read is partial, and has values.
        for (int i = 0; i <= AggregationParser.MaxGroups; i++) Write(_t0.AddMilliseconds(i), $"svc-{i}", elapsed: 900);
        var split = Save(SplitRule("avg-split", 100, b => b.Measure = new AlertMeasure { Kind = AlertMeasureKind.Avg, Property = "Elapsed" }));
        var worst = Save(SplitRule("avg-worst", 100, b =>
        {
            b.PerGroup = false;
            b.Measure  = new AlertMeasure { Kind = AlertMeasureKind.Avg, Property = "Elapsed" };
        }));

        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(1));

        Assert.Empty(_sent);
        foreach (var rule in new[] { split, worst })
        {
            Assert.Equal(AlertState.Ok, StateOf(rule).State);
            Assert.Equal(new AlertSkip("partial", _t0.AddMinutes(1)), StateOf(rule).Skipped);
        }

        // A window past those events, with one service in it: read whole, decided, no longer skipped.
        for (int i = 0; i < 5; i++) Write(_t0.AddMinutes(9).AddSeconds(i), "payments", elapsed: 900);
        await _evaluator.EvaluateOnceAsync(_t0.AddMinutes(10));
        Assert.All(new[] { split, worst }, rule =>
        {
            Assert.Equal(AlertState.Firing, StateOf(rule).State);
            Assert.Null(StateOf(rule).Skipped);
        });
    }

    /// <summary>
    /// The history check replays a range oldest first, every incident counted — two here, apart — and
    /// takes at most 144 points, widening its step to cover a long range.
    /// </summary>
    [Fact]
    public async Task The_history_check_replays_oldest_first_and_takes_at_most_144_points()
    {
        var now = DateTimeOffset.UtcNow;
        Write(now.AddMinutes(-32.5), "a", 4);
        Write(now.AddMinutes(-12.5), "a", 4);
        var plain = Save(new AlertRule
        {
            Id = "hist", Name = "hist", Source = AlertSource.Log, Filter = "@l = 'Error'", Threshold = 3,
            Window = TimeSpan.FromMinutes(5), Cooldown = TimeSpan.Zero,
        });

        var h = await _evaluator.BacktestAsync(plain, TimeSpan.FromHours(1));
        Assert.Equal(12, h.Points.Count);
        for (int i = 1; i < h.Points.Count; i++) Assert.True(h.Points[i].At > h.Points[i - 1].At);
        Assert.Equal(new double?[] { 0, 0, 0, 0, 0, 4, 0, 0, 0, 4, 0, 0 }, h.Points.Select(p => p.Value).ToArray());
        Assert.Equal(2, h.Firings);
        Assert.Equal(TimeSpan.FromMinutes(10), h.FiringTime);

        var minute = Save(new AlertRule
        {
            Id = "hist-1m", Name = "hist-1m", Source = AlertSource.Log, Filter = "@l = 'Error'", Threshold = 3,
            Window = TimeSpan.FromMinutes(1), Cooldown = TimeSpan.Zero,
        });
        var week = await _evaluator.BacktestAsync(minute, TimeSpan.FromDays(7));
        Assert.Equal(AlertEvaluator.MaxHistoryPoints, week.Points.Count);
        Assert.Equal(TimeSpan.FromMinutes(70), week.Step);
    }

    // ── Stand-ins ────────────────────────────────────────────────────────────────

    private sealed class CountingGate(bool grant) : IAlertSearchGate
    {
        public int Entered, Released;
        /// <summary>Whether a slot is given; a test may change it between checks.</summary>
        public bool Grant = grant;
        /// <summary>Called as a slot is asked for — a test's hook into "while it holds one".</summary>
        public Action? OnEnter;
        public TimeSpan Budget => TimeSpan.Zero;

        /// <summary>How long the last caller was ready to wait.</summary>
        public TimeSpan LastWait;

        public ValueTask<IDisposable?> TryEnterAsync(TimeSpan wait, CancellationToken ct)
        {
            LastWait = wait;
            OnEnter?.Invoke();
            Interlocked.Increment(ref Entered);
            return new(Grant ? new Lease(this) : null);
        }

        private sealed class Lease(CountingGate gate) : IDisposable
        {
            public void Dispose() => Interlocked.Increment(ref gate.Released);
        }
    }

    /// <summary>A trace store with nothing in it, which notes how many search slots were held when it was read.</summary>
    private sealed class TraceStatsProbe(CountingGate gate) : Ameto.Tracing.ITraceStatsProvider
    {
        public int SlotsHeldWhenRead = -1;

        public Task<IReadOnlyList<Ameto.Tracing.Storage.ServiceSegmentStats>> GetAggregateStatsAsync(
            DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
        {
            SlotsHeldWhenRead = Volatile.Read(ref gate.Entered) - Volatile.Read(ref gate.Released);
            return Task.FromResult<IReadOnlyList<Ameto.Tracing.Storage.ServiceSegmentStats>>([]);
        }
    }

    /// <summary>
    /// Webhooks by host: a held host answers a request only once the test lets it go (<see cref="Let"/>,
    /// <see cref="Free"/>), any other at once — 200 either way. Keeps each host's requests in the order
    /// they came: the check's time and the state each carried, its first group's note, and when it
    /// came and was answered. Nothing here is timed.
    /// </summary>
    private sealed class GatedWebhook(params string[] held) : HttpMessageHandler
    {
        public sealed class Request
        {
            public required DateTimeOffset At;
            public required string State;
            public string? Note;
            public long Came, Answered;
            public readonly TaskCompletionSource Go = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly Dictionary<string, List<Request>> _hosts = new(StringComparer.Ordinal);
        private readonly HashSet<string> _held = new(held, StringComparer.Ordinal);

        /// <summary>The requests that came to <paramref name="host"/>, in the order they came.</summary>
        public List<Request> Of(string host) { lock (_hosts) return _hosts.TryGetValue(host, out var l) ? [.. l] : []; }

        public DateTimeOffset[] Ats(string host) => [.. Of(host).Select(static r => r.At)];

        public bool AllAnswered(string host) => Of(host).All(static r => Volatile.Read(ref r.Answered) != 0);

        /// <summary>Whether each request to <paramref name="host"/> came after the one before it was answered.</summary>
        public bool InTurn(string host)
        {
            var got = Of(host);
            for (int i = 1; i < got.Count; i++)
            {
                long answered = Volatile.Read(ref got[i - 1].Answered);
                if (answered == 0 || got[i].Came < answered) return false;
            }
            return true;
        }

        /// <summary>Lets request <paramref name="i"/> (from 0) to <paramref name="host"/> be answered.</summary>
        public void Let(string host, int i) => Of(host)[i].Go.TrySetResult();

        /// <summary>Answers every request to <paramref name="host"/> at once from now on, and lets the held ones go.</summary>
        public void Free(string host)
        {
            lock (_hosts) _held.Remove(host);
            foreach (var r in Of(host)) r.Go.TrySetResult();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string host = request.RequestUri!.Host;
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            var groups = body.GetProperty("groups");
            var r = new Request
            {
                At    = DateTimeOffset.Parse(body.GetProperty("at").GetString()!, System.Globalization.CultureInfo.InvariantCulture),
                State = body.GetProperty("state").GetString()!,
                Note  = groups.GetArrayLength() > 0 ? groups[0].GetProperty("note").GetString() : null,
                Came  = Stopwatch.GetTimestamp(),
            };
            bool hold;
            lock (_hosts)
            {
                if (!_hosts.TryGetValue(host, out var list)) _hosts[host] = list = [];
                list.Add(r);
                hold = _held.Contains(host);
            }
            if (hold) await r.Go.Task.WaitAsync(ct);
            Volatile.Write(ref r.Answered, Stopwatch.GetTimestamp());
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>The warnings and errors of the evaluator and of its store, in order; their Information lines apart.</summary>
    private sealed class WarningLog : ILogger<AlertEvaluator>, ILogger<AlertPersistence>
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public readonly ConcurrentQueue<string> Infos = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning) Lines.Enqueue(formatter(state, exception));
            else if (logLevel == Microsoft.Extensions.Logging.LogLevel.Information) Infos.Enqueue(formatter(state, exception));
        }
    }

    private sealed class NoopProtector : ISecretProtector
    {
        public string Protect(string? plaintext) => plaintext ?? "";
        public string Unprotect(string? value)   => value ?? "";
        public bool   IsProtected(string? value) => false;
    }
}
