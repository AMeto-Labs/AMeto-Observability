using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using MessagePack;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Alerts;
using Ameto.Core;
using Ameto.Metrics;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;

namespace Ameto.Integration.Tests;

/// <summary>
/// Trace rules — TraceQL with a measure and groups, and the rules saved before measures existed —
/// over a real trace store, and metric rules split by a label over a metric engine that answers
/// what a test sets. Each test writes its spans in the minutes before <see cref="_now"/> and drives
/// checks at that moment through <see cref="AlertEvaluator.EvaluateOnceAsync(DateTimeOffset, CancellationToken)"/>;
/// no timed loop runs.
/// </summary>
public sealed class AlertTraceRuleTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Ameto-alerttrace-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<AlertFiredEvent> _sent = new();
    private readonly WarningLog _log = new();
    private readonly LabelledMetrics _metrics = new();

    /// <summary>Every check runs at this moment; the spans start in the minute before it.</summary>
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private ulong _nextId;

    private TraceStorageEngine _traces    = null!;
    private AlertRuleStore     _store     = null!;
    private AlertPersistence   _persist   = null!;
    private AlertEvaluator     _evaluator = null!;
    private readonly List<AlertEvaluator> _more = [];

    public Task InitializeAsync()
    {
        string alertDir = Path.Combine(_root, "alerts");
        Directory.CreateDirectory(alertDir);
        _traces = new TraceStorageEngine(Path.Combine(_root, "traces"), NullLogger<TraceStorageEngine>.Instance);
        _traces.LoadColdSegments();
        _store     = new AlertRuleStore(alertDir, new NoopProtector(), NullLogger<AlertRuleStore>.Instance);
        _persist   = new AlertPersistence(alertDir, NullLogger<AlertPersistence>.Instance);
        _evaluator = NewEvaluator();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var e in _more) await e.DisposeAsync();
        await _evaluator.DisposeAsync();
        await _traces.DisposeAsync();
        TestDataDirectory.Delete(_root);   // clears the pool the alert stores' connections to Ameto.db are parked in
    }

    private AlertEvaluator NewEvaluator(IAlertSearchGate? gate = null)
    {
        AlertEvaluator.NoTimedLoopForTest.Value = true;
        var ev = new AlertEvaluator(
            _store, new AlertDispatcher(NullLogger<AlertDispatcher>.Instance), _persist,
            AlertHeaderCountTests.ThrowingProxy.For<IQueryExecutor>(),
            null!,   // the log engine: no rule here reads it
            _metrics, _traces, _log, searchGate: gate);
        ev._onDispatchForTest = _sent.Enqueue;
        return ev;
    }

    // ── TraceQL rules ───────────────────────────────────────────────────────────

    [Fact]
    public async Task A_TraceQL_rule_split_by_an_attribute_fires_for_the_group_past_its_threshold()
    {
        Spans(6, status: SpanStatusCode.Error, attrs: [("http.route", "/pay")]);
        Spans(2, status: SpanStatusCode.Error, attrs: [("http.route", "/cart")]);
        Spans(9, status: SpanStatusCode.Ok,    attrs: [("http.route", "/cart")]);
        TraceRule("split", "{ status = error }", AlertMeasureKind.Count, 5, groupBy: [".http.route"], perGroup: true);

        await Check();

        var fired = Assert.Single(_sent);
        Assert.Equal(AlertState.Firing, fired.State);
        Assert.Equal("/pay", Assert.Single(fired.Groups).Label);
        Assert.Equal(6, fired.Value);
        Assert.Null(fired.ReadNote);
        Assert.Equal(AlertState.Firing, State("split").State);
    }

    [Fact]
    public async Task A_rule_split_by_service_reads_each_services_statistics()
    {
        Spans(8, service: "checkout", status: SpanStatusCode.Error);
        Spans(2, service: "checkout");
        Spans(1, service: "billing", status: SpanStatusCode.Error);
        Spans(9, service: "billing");
        var rule = TraceRule("by-service", "{}", AlertMeasureKind.ErrorRate, 50, groupBy: ["service"], perGroup: true);

        var reading = await Read(rule);
        Assert.Equal(AlertReadRoad.Stats, reading.Road);
        Assert.Equal(80, reading.Values.Single(v => v.Group.Label == "checkout").Value, 9);
        Assert.Equal(10, reading.Values.Single(v => v.Group.Label == "billing").Value, 9);

        await Check();
        Assert.Equal("checkout", Assert.Single(Assert.Single(_sent).Groups).Label);
    }

    [Fact]
    public async Task One_service_reads_the_statistics_a_span_filter_reads_the_spans_and_both_give_one_answer()
    {
        Spans(30, service: "checkout", status: SpanStatusCode.Error, durationMs: 120);
        Spans(70, service: "checkout", status: SpanStatusCode.Ok,    durationMs: 15);
        Spans(50, service: "billing",  status: SpanStatusCode.Error, durationMs: 900);

        foreach (var kind in new[] { AlertMeasureKind.Count, AlertMeasureKind.ErrorRate, AlertMeasureKind.P50,
                                     AlertMeasureKind.P95, AlertMeasureKind.P99, AlertMeasureKind.Max })
        {
            var stats = await Read(TraceRule("s-" + kind, "{ service = \"checkout\" }", kind, 1));
            var spans = await Read(TraceRule("p-" + kind, "{ service = \"checkout\" && name = \"GET /pay\" }", kind, 1));
            Assert.Equal(AlertReadRoad.Stats, stats.Road);
            Assert.Equal(AlertReadRoad.Spans, spans.Road);
            Assert.Equal(stats.Values.Single().Value, spans.Values.Single().Value, 9);
        }

        Assert.Equal(100, ValueOf(TraceRule("count", "{ service = \"checkout\" }", AlertMeasureKind.Count, 1), await Read(_store.GetById("count")!)));
        Assert.Equal(30, await ValueAsync(TraceRule("rate", "{ service = \"checkout\" }", AlertMeasureKind.ErrorRate, 1)), 9);
        Assert.Equal(120, await ValueAsync(TraceRule("max", "{ service = \"checkout\" }", AlertMeasureKind.Max, 1)), 9);

        // A mean is a sum the statistics do not keep: the spans are read for it, whatever the filter.
        var avg = TraceRule("avg", "{ service = \"checkout\" }", AlertMeasureKind.Avg, 1);
        Assert.Equal(AlertReadRoad.Spans, (await Read(avg)).Road);
        Assert.Equal((30 * 120 + 70 * 15) / 100.0, await ValueAsync(avg), 9);
    }

    [Fact]
    public async Task A_read_that_stops_at_its_span_limit_decides_only_what_a_floor_can_and_says_so()
    {
        Spans(AlertEvaluator.MaxTraceSpans + 50, name: "GET /x", status: SpanStatusCode.Error);
        TraceRule("floor", "{ name = \"GET /x\" }", AlertMeasureKind.Count, 5_000);
        TraceRule("below", "{ name = \"GET /x\" }", AlertMeasureKind.Count, 20_000, cmp: AlertComparator.LessThan);
        var rate = TraceRule("rate", "{ name = \"GET /x\" }", AlertMeasureKind.ErrorRate, 50);

        await Check();

        // A floor of 10 000 is past 5 000; it proves nothing about "below 20 000", nor does an error
        // rate of the newest spans say what the window's is.
        var fired = Assert.Single(_sent);
        Assert.Equal("floor", fired.Rule.Id);
        Assert.Equal("by the newest 10,000 spans of the window", fired.ReadNote);
        Assert.Equal(AlertState.Ok, State("below").State);
        Assert.Equal(AlertState.Ok, State("rate").State);

        var reading = await Read(rate);
        Assert.True(reading.Partial);
        Assert.Equal(AlertEvaluator.MaxTraceSpans, reading.SpansRead);
        Assert.Equal(100, reading.Values.Single().Value);                     // the number is there,
        Assert.True(double.IsNaN(AlertEvaluator.RuleValue(rate, reading)));   // and decides nothing

        // The message and the webhook say it too.
        var wire = new Recorder();
        await new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire).DispatchAsync(
            new AlertFiredEvent { Rule = WithWebhook(fired.Rule), State = fired.State, Value = fired.Value, At = fired.At, ReadNote = fired.ReadNote });
        var body = Assert.Single(wire.Sent).Body;
        Assert.Equal("by the newest 10,000 spans of the window", body.GetProperty("readNote").GetString());
        Assert.Contains("(by the newest 10,000 spans of the window)", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_filter_or_key_saved_under_another_build_that_does_not_parse_is_an_error_in_the_rules_state()
    {
        Spans(5, status: SpanStatusCode.Error);
        TraceRule("bad-filter", "{ status = }", AlertMeasureKind.Count, 1);
        TraceRule("bad-key", "{}", AlertMeasureKind.Count, 1, groupBy: ["duration"]);

        await Check();

        Assert.Empty(_sent);
        Assert.False(string.IsNullOrEmpty(State("bad-filter").Error));
        Assert.Contains("duration", State("bad-key").Error);
        Assert.Equal(AlertState.Ok, State("bad-filter").State);
    }

    [Fact]
    public async Task A_trace_rule_takes_no_search_slot()
    {
        var gate = new RefusingGate();
        var ev = NewEvaluator(gate);
        _more.Add(ev);
        Spans(5, status: SpanStatusCode.Error);
        TraceRule("spans", "{ status = error && name = \"GET /pay\" }", AlertMeasureKind.Count, 5);
        TraceRule("stats", "{}", AlertMeasureKind.Count, 5);

        await ev.EvaluateOnceAsync(_now);

        Assert.Equal(0, gate.Asked);
        Assert.All(ev.GetStates(), s => Assert.Equal(AlertState.Firing, s.State));
    }

    [Fact]
    public async Task A_span_read_past_the_rules_budget_passes_the_rule_by_and_its_state_says_so()
    {
        Spans(5, status: SpanStatusCode.Error);
        TraceRule("slow",  "{ name = \"GET /pay\" }", AlertMeasureKind.Count, 1);
        TraceRule("stats", "{}", AlertMeasureKind.Count, 1);   // the statistics: no span read to run out of time
        _evaluator.RuleEvaluationBudget = TimeSpan.Zero;

        await Check();

        var slow = State("slow");
        Assert.Equal("budget", slow.Skipped?.Reason);
        Assert.Equal(AlertState.Ok, slow.State);
        Assert.Equal(AlertState.Firing, State("stats").State);
        Assert.Contains(_log.Lines, l => l.Contains("slow") && l.Contains("took longer"));
    }

    [Fact]
    public async Task A_trace_rules_groups_survive_a_restart_and_close_when_its_definition_changes()
    {
        Spans(6, status: SpanStatusCode.Error, attrs: [("http.route", "/pay")]);
        var rule = TraceRule("restart", "{ status = error }", AlertMeasureKind.Count, 5, groupBy: [".http.route"], perGroup: true);
        await Check();
        var group = Assert.Single(State("restart").Groups!);
        Assert.True(_evaluator.Acknowledge("restart", "tester", group.Id));

        await _evaluator.DisposeAsync();
        _evaluator = NewEvaluator();
        _sent.Clear();
        await Check();

        Assert.Empty(_sent);   // still firing and acknowledged: nothing to say
        var after = Assert.Single(State("restart").Groups!);
        Assert.Equal(AlertState.Firing, after.State);
        Assert.Equal("tester", after.AckedBy);

        // Another filter is another definition: the group it tracked is closed, and a new one opens.
        Save(new AlertRule
        {
            Id = rule.Id, Name = rule.Name, Source = AlertSource.Trace, Filter = "{ status = error && kind = server }",
            Measure = rule.Measure, GroupBy = rule.GroupBy, PerGroup = true, Threshold = rule.Threshold,
            Window = rule.Window, Cooldown = TimeSpan.Zero,
        });
        await Check();
        var closed = Assert.Single(_sent, f => f.State == AlertState.Ok);
        Assert.Equal("/pay", Assert.Single(closed.Groups).Label);
        Assert.Single(_sent, f => f.State == AlertState.Firing);
    }

    [Fact]
    public async Task A_value_from_a_span_reaches_a_chat_as_text_and_a_webhook_as_it_is()
    {
        const string hostile = "<!channel> *x* [link](http://example.invalid)";
        Spans(3, status: SpanStatusCode.Error, attrs: [("user", hostile)]);
        TraceRule("esc", "{ status = error }", AlertMeasureKind.Count, 1, groupBy: [".user"], perGroup: true);
        await Check();
        var fired = Assert.Single(_sent);
        Assert.Equal(hostile, Assert.Single(fired.Groups).Label);

        var rule = new AlertRule
        {
            Id = fired.Rule.Id, Name = fired.Rule.Name, Source = AlertSource.Trace, Filter = fired.Rule.Filter,
            Measure = fired.Rule.Measure, GroupBy = fired.Rule.GroupBy, PerGroup = true,
            Channels =
            [
                new SlackChannel   { WebhookUrl = "https://slack.invalid/hook" },
                new DiscordChannel { WebhookUrl = "https://discord.invalid/hook" },
                new WebhookChannel { Url = "https://webhook.invalid/hook" },
            ],
        };
        var wire = new Recorder();
        await new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire).DispatchAsync(new AlertFiredEvent
        {
            Rule = rule, State = fired.State, Value = fired.Value, At = fired.At, Groups = fired.Groups,
        });

        string slack = Strings(wire.Sent.Single(s => s.Host == "slack.invalid").Body);
        Assert.Contains("&lt;!channel&gt;", slack);
        Assert.DoesNotContain("<!channel>", slack);
        string discord = Strings(wire.Sent.Single(s => s.Host == "discord.invalid").Body);
        Assert.Contains("\\[link\\]\\(http://example.invalid\\)", discord);
        var hook = wire.Sent.Single(s => s.Host == "webhook.invalid").Body;
        Assert.Equal(hostile, hook.GetProperty("groups")[0].GetProperty("label").GetString());
    }

    /// <summary>
    /// A notification names what a trace rule measures over its spans' duration, and a metric
    /// rule's aggregation as the engine reads it — an aggregation it does not know is <c>last</c>.
    /// </summary>
    [Fact]
    public async Task A_notification_names_a_trace_measure_by_the_spans_duration_and_a_metric_one_as_the_engine_reads_it()
    {
        async Task<(string? Measure, string Message)> Sent(AlertRule rule)
        {
            var wire = new Recorder();
            await new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire).DispatchAsync(
                new AlertFiredEvent { Rule = rule, State = AlertState.Firing, Value = 1, At = _now });
            var body = Assert.Single(wire.Sent).Body;
            return (body.GetProperty("rule").GetProperty("measure").GetString(), body.GetProperty("message").GetString()!);
        }
        AlertRule Trace(AlertMeasureKind kind) => new()
        {
            Id = "t", Name = "t", Source = AlertSource.Trace, Filter = "{ status = error }", Measure = new AlertMeasure { Kind = kind },
            Channels = [new WebhookChannel { Url = "https://webhook.invalid/hook" }],
        };
        AlertRule Metric(string aggregation, double? quantile = null) => new()
        {
            Id = "m", Name = "m", Source = AlertSource.Metric, Metric = "http_latency", Aggregation = aggregation, Quantile = quantile,
            Channels = [new WebhookChannel { Url = "https://webhook.invalid/hook" }],
        };

        var p95 = await Sent(Trace(AlertMeasureKind.P95));
        Assert.Equal("p95(duration)", p95.Measure);
        Assert.Contains("measure: p95(duration)", p95.Message);
        Assert.Equal("max(duration)", (await Sent(Trace(AlertMeasureKind.Max))).Measure);
        Assert.Equal("avg(duration)", (await Sent(Trace(AlertMeasureKind.Avg))).Measure);
        Assert.Equal("error rate %", (await Sent(Trace(AlertMeasureKind.ErrorRate))).Measure);
        Assert.Equal("count", (await Sent(Trace(AlertMeasureKind.Count))).Measure);

        Assert.Equal("quantile 0.99(http_latency)", (await Sent(Metric("Quantile", 0.99))).Measure);
        Assert.Equal("max(http_latency)", (await Sent(Metric("MAX", 0.99))).Measure);
        Assert.Equal("last(http_latency)", (await Sent(Metric("median"))).Measure);
    }

    /// <summary>
    /// A rule that fires below its threshold has its smallest groups for its worst: the span read
    /// drops none of them — its group limit is its span limit — and the rule picks the worst itself.
    /// </summary>
    [Fact]
    public async Task A_rule_that_fires_below_its_threshold_finds_its_smallest_group()
    {
        Spans(5, attrs: [("http.route", "/pay")]);
        Spans(3, attrs: [("http.route", "/cart")]);
        Spans(1, attrs: [("http.route", "/rare")]);
        TraceRule("below", "{}", AlertMeasureKind.Count, 2, groupBy: [".http.route"], perGroup: true, cmp: AlertComparator.LessThan);
        var worst = TraceRule("below-worst", "{}", AlertMeasureKind.Count, 2, groupBy: [".http.route"], cmp: AlertComparator.LessThan);

        await Check();

        var fired = Assert.Single(_sent, f => f.Rule.Id == "below");
        Assert.Equal("/rare", Assert.Single(fired.Groups).Label);
        Assert.Equal(1, fired.Value);
        Assert.Equal(1, ValueOf(worst, await Read(worst)));
    }

    /// <summary>
    /// A service in any case is one group on either road — the statistics key it so, and so does the
    /// span read — so a rule split by service finds the same groups whether its filter sends it to
    /// the spans or not. The span read names it by the least of its spellings, in ordinal order.
    /// </summary>
    [Fact]
    public async Task A_service_in_two_spellings_is_one_group_on_either_road()
    {
        Spans(4, service: "checkout", attrs: [("tenant", "a")]);
        Spans(2, service: "Checkout", attrs: [("tenant", "a")]);
        Spans(3, service: "billing",  attrs: [("tenant", "a")]);

        var stats = await Read(TraceRule("by-service-stats", "{}", AlertMeasureKind.Count, 1, groupBy: ["service"], perGroup: true));
        var spans = await Read(TraceRule("by-service-spans", "{ .tenant = \"a\" }", AlertMeasureKind.Count, 1, groupBy: ["service"], perGroup: true));

        Assert.Equal(AlertReadRoad.Stats, stats.Road);
        Assert.Equal(AlertReadRoad.Spans, spans.Road);
        static string[] Groups(AlertReading r) =>
            [.. r.Values.Select(v => $"{v.Group.Label.ToLowerInvariant()}={v.Value}").Order(StringComparer.Ordinal)];
        Assert.Equal(new[] { "billing=3", "checkout=6" }, Groups(stats));
        Assert.Equal(Groups(stats), Groups(spans));
        Assert.Equal(2, spans.GroupsFound);
        Assert.Equal("Checkout", spans.Values.Single(v => v.Value == 6).Group.Label);
    }

    // ── Rules saved before measures existed ─────────────────────────────────────

    [Fact]
    public async Task A_rule_saved_before_measures_reads_every_service_when_it_names_none()
    {
        Spans(3, service: "alpha");
        Spans(4, service: "beta", status: SpanStatusCode.Error);

        // The first service the statistics listed — alpha: 3 spans, no error — is what these read before.
        Assert.Equal(7, await ValueAsync(LegacyRule("count", null, TraceMetricKind.SpanCount, 7)));
        Assert.Equal(400.0 / 7, await ValueAsync(LegacyRule("rate", null, TraceMetricKind.ErrorRatePct, 50)), 9);

        await Check();
        Assert.Equal(new[] { "count", "rate" }, _sent.Select(f => f.Rule.Id).Order().ToArray());
    }

    [Fact]
    public async Task A_rule_saved_before_measures_reads_its_service_as_it_always_did()
    {
        Spans(10, service: "checkout", status: SpanStatusCode.Error, durationMs: 300);
        Spans(30, service: "checkout", durationMs: 4);
        Spans(5,  service: "other", durationMs: 2_000);
        var stats = (await _traces.GetAggregateStatsAsync(_now - TimeSpan.FromMinutes(10), _now)).Single(s => s.ServiceName == "checkout");

        var expected = new (TraceMetricKind Metric, double Value)[]
        {
            (TraceMetricKind.SpanCount,    40),
            (TraceMetricKind.ErrorRatePct, 25),
            (TraceMetricKind.P50Ms,        HistogramBuckets.Percentile(stats.Buckets, 0.50)),
            (TraceMetricKind.P95Ms,        HistogramBuckets.Percentile(stats.Buckets, 0.95)),
            (TraceMetricKind.P99Ms,        HistogramBuckets.Percentile(stats.Buckets, 0.99)),
        };
        foreach (var (metric, value) in expected)
        {
            // Named in another case, as it always matched.
            var rule = LegacyRule("l-" + metric, "CHECKOUT", metric, 1);
            Assert.Equal(value, await ValueAsync(rule), 9);
            Assert.Equal(AlertReadRoad.Stats, (await Read(rule)).Road);
        }

        // A window with no span of the service is 0 for every statistic, as it always was.
        foreach (var metric in Enum.GetValues<TraceMetricKind>())
            Assert.Equal(0, await ValueAsync(LegacyRule("none-" + metric, "nobody", metric, 1)));
    }

    [Fact]
    public async Task AvgDurationMs_is_the_mean_of_the_spans_not_their_median()
    {
        Spans(3, service: "checkout", durationMs: 1);
        Spans(1, service: "checkout", durationMs: 100);
        var avg = LegacyRule("avg", "checkout", TraceMetricKind.AvgDurationMs, 20);

        Assert.Equal(25.75, await ValueAsync(avg), 9);   // the median it read was about 1 ms: never past 20
        Assert.Equal(AlertReadRoad.Spans, (await Read(avg)).Road);
        await Check();
        Assert.Equal("avg", Assert.Single(_sent).Rule.Id);
    }

    [Fact]
    public async Task A_span_without_the_key_and_one_whose_key_is_an_array_are_one_group_with_no_value()
    {
        Spans(3, status: SpanStatusCode.Error);                                 // no attribute at all
        Spans(2, status: SpanStatusCode.Error, attrs: [("other", "x")]);        // attributes, not the key
        Spans(4, status: SpanStatusCode.Error, blob: ArrayValued("http.route")); // the key, as an array
        Spans(1, status: SpanStatusCode.Error, attrs: [("http.route", "/pay")]);
        var rule = TraceRule("absent", "{ status = error }", AlertMeasureKind.Count, 1, groupBy: [".http.route"]);

        var reading = await Read(rule);

        // As in a log group: a key with no value — missing, or an array or a map — is one group, "(none)".
        Assert.Equal(2, reading.GroupsFound);
        var none = reading.Values.Single(v => v.Group.Parts[0] is null);
        Assert.Equal((9d, "(none)"), (none.Value, none.Group.Label));
        Assert.Equal(1, reading.Values.Single(v => v.Group.Label == "/pay").Value);
    }

    // ── Metric rules split by a label ───────────────────────────────────────────

    [Fact]
    public async Task A_metric_rule_split_by_a_label_fires_per_series_and_leaves_its_label_filter_to_the_engine()
    {
        _metrics.Series = [Series(10, ("route", "/a")), Series(90, ("route", "/b"))];
        var rule = MetricRule("m", labels: new() { ["env"] = "prod|staging" });

        await Check();

        var fired = Assert.Single(_sent);
        Assert.Equal("/b", Assert.Single(fired.Groups).Label);
        Assert.Equal(90, fired.Value);
        Assert.Equal(new Dictionary<string, string> { ["env"] = "prod|staging" }, _metrics.LastRequest!.Filters);
        Assert.Equal(new[] { "route" }, _metrics.LastRequest.GroupBy);
        Assert.Equal(MetricAggregation.Max, _metrics.LastRequest.Aggregation);

        // Another label filter is another definition: the group it tracked closes.
        _sent.Clear();
        MetricRule("m", labels: new() { ["env"] = "prod" });
        await Check();
        var closed = Assert.Single(_sent, f => f.State == AlertState.Ok);
        Assert.Equal("/b", Assert.Single(closed.Groups).Label);
    }

    [Fact]
    public async Task A_metric_series_without_the_key_is_its_own_group_and_one_key_twice_is_one_group()
    {
        _metrics.Series = [Series(70, ("route", "/a"), ("pod", "1")), Series(80, ("route", "/a"), ("pod", "2")), Series(60, ("pod", "3"))];
        MetricRule("m2");

        var reading = await Read(_store.GetById("m2")!);

        Assert.Equal(2, reading.GroupsFound);
        Assert.Equal(80, reading.Values.Single(v => v.Group.Label == "/a").Value);   // the worst of its series
        Assert.Equal(60, reading.Values.Single(v => v.Group.Parts[0] is null).Value);
    }

    /// <summary>
    /// A metric rule's groups belong to the rule as the engine reads it: an edit it does not read —
    /// a quantile kept on a rule that is not a quantile, the aggregation's letter case — closes
    /// nothing; another aggregation, or another quantile of a quantile rule, closes them.
    /// </summary>
    [Fact]
    public async Task A_metric_rules_groups_stay_through_an_edit_the_engine_does_not_read_and_close_on_one_it_does()
    {
        _metrics.Series = [Series(90, ("route", "/b"))];
        var rule = MetricRule("edit");
        AlertRule Edited(string aggregation, double? quantile) => Save(new AlertRule
        {
            Id = rule.Id, Name = rule.Name, Source = AlertSource.Metric, Metric = rule.Metric, Aggregation = aggregation, Quantile = quantile,
            GroupBy = rule.GroupBy, PerGroup = true, Labels = rule.Labels, Threshold = rule.Threshold,
            Window = rule.Window, For = rule.For, Cooldown = rule.Cooldown,
        });
        await Check();
        Assert.Single(_sent, f => f.State == AlertState.Firing);

        _sent.Clear();
        Edited("MAX", 0.99);
        await Check();
        Assert.Empty(_sent);
        Assert.Equal(AlertState.Firing, Assert.Single(State("edit").Groups!).State);

        Edited("quantile", 0.99);
        await Check();
        Assert.Equal("/b", Assert.Single(Assert.Single(_sent, f => f.State == AlertState.Ok).Groups).Label);

        _sent.Clear();
        Edited("quantile", 0.5);
        await Check();
        Assert.Equal("/b", Assert.Single(Assert.Single(_sent, f => f.State == AlertState.Ok).Groups).Label);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private Task Check() => _evaluator.EvaluateOnceAsync(_now);

    private AlertStateSnapshot State(string id) => _evaluator.GetStates().Single(s => s.RuleId == id);

    private async Task<AlertReading> Read(AlertRule rule)
    {
        using var slot = new AlertSearchSlot(null);
        return await _evaluator.ReadAsync(rule, _now - rule.Window, _now, slot, CancellationToken.None, preview: true);
    }

    private static double ValueOf(AlertRule rule, AlertReading reading) => AlertEvaluator.RuleValue(rule, reading);

    private async Task<double> ValueAsync(AlertRule rule) => AlertEvaluator.RuleValue(rule, await Read(rule));

    private AlertRule Save(AlertRule rule) { _store.Upsert(rule); return rule; }

    private AlertRule TraceRule(
        string id, string? filter, AlertMeasureKind kind, double threshold, string[]? groupBy = null, bool perGroup = false,
        AlertComparator cmp = AlertComparator.GreaterOrEqual) => Save(new AlertRule
    {
        Id = id, Name = id, Source = AlertSource.Trace, Filter = filter, Measure = new AlertMeasure { Kind = kind },
        GroupBy = groupBy, PerGroup = perGroup, Comparator = cmp, Threshold = threshold,
        Window = TimeSpan.FromMinutes(10), For = TimeSpan.Zero, Cooldown = TimeSpan.Zero,
    });

    private AlertRule LegacyRule(string id, string? service, TraceMetricKind metric, double threshold) => Save(new AlertRule
    {
        Id = id, Name = id, Source = AlertSource.Trace, Service = service, TraceMetric = metric, Threshold = threshold,
        Window = TimeSpan.FromMinutes(10), For = TimeSpan.Zero, Cooldown = TimeSpan.Zero,
    });

    private AlertRule MetricRule(string id, Dictionary<string, string>? labels = null) => Save(new AlertRule
    {
        Id = id, Name = id, Source = AlertSource.Metric, Metric = "http_latency", Aggregation = "max",
        GroupBy = ["route"], PerGroup = true, Labels = labels, Threshold = 50,
        Window = TimeSpan.FromMinutes(10), For = TimeSpan.Zero, Cooldown = TimeSpan.Zero,
    });

    private static AlertRule WithWebhook(AlertRule r) => new()
    {
        Id = r.Id, Name = r.Name, Source = r.Source, Filter = r.Filter, Measure = r.Measure, Threshold = r.Threshold,
        Channels = [new WebhookChannel { Url = "https://webhook.invalid/hook" }],
    };

    /// <summary><paramref name="count"/> spans a millisecond apart, starting a minute before <see cref="_now"/>.</summary>
    private void Spans(
        int count, string service = "checkout", string name = "GET /pay", SpanStatusCode status = SpanStatusCode.Unset,
        int durationMs = 5, (string Key, string Value)[]? attrs = null, byte[]? blob = null)
    {
        blob ??= attrs is null ? [] : Blob(attrs);
        long start = (_now.ToUnixTimeMilliseconds() - 60_000L) * 1_000_000L;
        for (int i = 0; i < count; i++)
        {
            ulong id = ++_nextId;
            Assert.True(_traces.WriteSpan(new SpanIngestItem
            {
                TraceId = new TraceId(0, id), SpanId = new SpanId(id),
                StartTimeUnixNano = start - (long)id * 1_000_000L,
                DurationNanos = durationMs * 1_000_000L,
                Name = name, ServiceName = service, Kind = SpanKind.Server, Status = status,
                AttributesBytes = blob,
            }));
        }
    }

    /// <summary>An attribute map of one key whose value is an array: no text a group could carry.</summary>
    private static byte[] ArrayValued(string key)
    {
        var buf = new ArrayBufferWriter<byte>();
        var w = new MessagePackWriter(buf);
        w.WriteMapHeader(1);
        w.Write(key);
        w.WriteArrayHeader(2);
        w.Write("/a");
        w.Write("/b");
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    private static byte[] Blob((string Key, string Value)[] attrs)
    {
        var buf = new ArrayBufferWriter<byte>();
        var w = new MessagePackWriter(buf);
        w.WriteMapHeader(attrs.Length);
        foreach (var (k, v) in attrs) { w.Write(k); w.Write(v); }
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    private static MetricSeries Series(double value, params (string Key, string Value)[] labels) => new()
    {
        Name = "http_latency", Kind = MetricKind.Gauge,
        Labels = new LabelSet(labels.Select(l => new KeyValuePair<string, string>(l.Key, l.Value))),
        Points = [new MetricDataPoint { TimestampUnixNano = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L, Value = value }],
    };

    /// <summary>Every string in a JSON document, joined: what a chat would show of it.</summary>
    private static string Strings(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString()!,
        JsonValueKind.Object => string.Join("\n", e.EnumerateObject().Select(p => Strings(p.Value))),
        JsonValueKind.Array  => string.Join("\n", e.EnumerateArray().Select(Strings)),
        _                    => "",
    };

    /// <summary>A metric engine that answers the series a test sets, and keeps the last request.</summary>
    private sealed class LabelledMetrics : IMetricAggregator
    {
        public MetricSeries[] Series = [];
        public MetricQueryRequest? LastRequest;

        public Task<IReadOnlyList<MetricSeries>> QueryAsync(MetricQueryRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            return Task.FromResult<IReadOnlyList<MetricSeries>>(Series);
        }

        public Task<MetricSeries> EvalExprAsync(MetricExprRequest request, CancellationToken ct = default) =>
            throw new InvalidOperationException("not expected");

        public Task<HeatmapResult> HeatmapAsync(string metricName, DateTimeOffset? from, DateTimeOffset? to, TimeSpan? step,
            IReadOnlyDictionary<string, string>? filters, CancellationToken ct = default) =>
            throw new InvalidOperationException("not expected");
    }

    private sealed class RefusingGate : IAlertSearchGate
    {
        public int Asked;
        public TimeSpan Budget => TimeSpan.Zero;
        public ValueTask<IDisposable?> TryEnterAsync(TimeSpan wait, CancellationToken ct)
        {
            Interlocked.Increment(ref Asked);
            return new((IDisposable?)null);
        }
    }

    private sealed class Recorder : HttpMessageHandler
    {
        public readonly ConcurrentQueue<(string Host, JsonElement Body)> Sent = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(ct);
            Sent.Enqueue((request.RequestUri!.Host, JsonDocument.Parse(body).RootElement.Clone()));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class WarningLog : ILogger<AlertEvaluator>
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning) Lines.Enqueue(formatter(state, exception));
        }
    }

    private sealed class NoopProtector : ISecretProtector
    {
        public string Protect(string? plaintext) => plaintext ?? "";
        public string Unprotect(string? value)   => value ?? "";
        public bool   IsProtected(string? value) => false;
    }
}
