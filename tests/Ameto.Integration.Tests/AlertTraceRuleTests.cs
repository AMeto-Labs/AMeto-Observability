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
using Ameto.Tracing.Storage.Segments;

namespace Ameto.Integration.Tests;

/// <summary>
/// Trace rules — TraceQL with a measure and groups, and the rules saved before measures existed —
/// over a real trace store, and metric rules split by a label over a metric engine that answers
/// what a test sets. Each test writes its spans in the minutes before <see cref="_now"/> and drives
/// checks at that moment through <see cref="AlertEvaluator.EvaluateOnceAsync(DateTimeOffset, CancellationToken)"/>;
/// no timed loop runs.
/// </summary>
public sealed partial class AlertTraceRuleTests : IAsyncLifetime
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
        foreach (var t in _moreTraces) await t.DisposeAsync();
        await _traces.DisposeAsync();
        TestDataDirectory.Delete(_root);   // clears the pool the alert stores' connections to Ameto.db are parked in
    }

    private readonly List<TraceStorageEngine> _moreTraces = [];

    private AlertEvaluator NewEvaluator(
        IAlertSearchGate? gate = null, ITraceStatsProvider? traces = null, ITraceProvider? spans = null, TimeProvider? time = null,
        ITraceSummaryProvider? lists = null)
    {
        AlertEvaluator.NoTimedLoopForTest.Value = true;
        var ev = new AlertEvaluator(
            _store, new AlertDispatcher(NullLogger<AlertDispatcher>.Instance), _persist,
            AlertHeaderCountTests.ThrowingProxy.For<IQueryExecutor>(),
            null!,   // the log engine: no rule here reads it
            _metrics, traces ?? _traces, _log, time: time, searchGate: gate, traces: spans, traceLists: lists);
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

    /// <summary>A rule may ask about the exceptions of a span, and the text of its status: from memory as from a file.</summary>
    [Fact]
    public async Task A_TraceQL_rule_counts_the_spans_with_an_exception()
    {
        byte[] timeout = new SpanMoreSample { Events = { SpanMoreSample.Exception(5, "System.TimeoutException", "No answer", "at Bank") } }.Bytes();
        byte[] other   = new SpanMoreSample { Events = { SpanMoreSample.Exception(5, "System.IO.IOException",   "Gone",      "at Disk") } }.Bytes();
        Spans(6, status: SpanStatusCode.Error, more: timeout);
        Spans(3, status: SpanStatusCode.Error, more: other);
        Spans(9, service: "billing", status: SpanStatusCode.Error);
        var rule = TraceRule("timeouts", "{ event.exception.type = \"System.TimeoutException\" }", AlertMeasureKind.Count, 5);
        var any  = TraceRule("failed", "{ event:name = exception }", AlertMeasureKind.Count, 50);

        Assert.Equal((6, 9), (await ValueAsync(rule), await ValueAsync(any)));
        _traces.FlushHotTier();
        _traces.WaitForFlushForTest();
        Assert.Equal((6, 9), (await ValueAsync(rule), await ValueAsync(any)));

        await Check();
        Assert.Equal("timeouts", Assert.Single(_sent).Rule.Id);
    }

    [Fact]
    public async Task A_rule_split_by_service_reads_each_services_statistics_and_its_spans_when_they_cannot_vouch_alike()
    {
        Spans(8, service: "checkout", status: SpanStatusCode.Error);
        Spans(2, service: "checkout");
        Spans(1, service: "billing", status: SpanStatusCode.Error);
        Spans(9, service: "billing");
        var rule = TraceRule("by-service", "{}", AlertMeasureKind.ErrorRate, 50, groupBy: ["service"], perGroup: true);

        // The statistics vouch for the window: they answer. When they cannot, twenty spans: one read takes
        // them. A read that stops short of them gives the rule back to the statistics, saying the one span
        // of each service they could not place — 80 % lies past 50 % without it, and 10 % short, so both
        // are decided.
        foreach (var (reading, road, outside) in new[]
                 {
                     (await Read(rule), AlertReadRoad.Stats, 0L),
                     (await Read(rule, Doubted()), AlertReadRoad.Spans, 0L),
                     (await Read(rule, Doubted(spanLimit: 5)), AlertReadRoad.Stats, 2L),
                 })
        {
            Assert.Equal((road, false, outside), (reading.Road, reading.Partial, reading.OutsideAtMost));
            Assert.Equal(80, reading.Values.Single(v => v.Group.Label == "checkout").Value, 9);
            Assert.Equal(10, reading.Values.Single(v => v.Group.Label == "billing").Value, 9);
        }

        await Check();
        Assert.Equal("checkout", Assert.Single(Assert.Single(_sent).Groups).Label);
    }

    [Fact]
    public async Task A_rule_the_statistics_can_answer_reads_them_and_they_and_the_spans_give_one_answer()
    {
        Spans(30, service: "checkout", status: SpanStatusCode.Error, durationMs: 120);
        Spans(70, service: "checkout", status: SpanStatusCode.Ok,    durationMs: 15);
        Spans(50, service: "billing",  status: SpanStatusCode.Error, durationMs: 900);
        var narrow  = Narrow();
        var doubted = Doubted();
        var bounded = Doubted(spanLimit: 5);

        foreach (var kind in new[] { AlertMeasureKind.Count, AlertMeasureKind.ErrorRate, AlertMeasureKind.P50,
                                     AlertMeasureKind.P95, AlertMeasureKind.P99, AlertMeasureKind.Max })
        {
            var rule    = TraceRule("s-" + kind, "{ service = \"checkout\" }", kind, 1);
            var stats   = await Read(rule);            // the statistics vouch for the window
            var limited = await Read(rule, narrow);    // so a span read that would stop at 5 is not made
            var whole   = await Read(rule, doubted);   // they cannot: 100 spans of the service, one read takes them all
            var held    = await Read(rule, bounded);   // nor can a read that stops at 5: the statistics, bounds and all
            var spans   = await Read(TraceRule("p-" + kind, "{ service = \"checkout\" && name = \"GET /pay\" }", kind, 1));
            Assert.Equal((AlertReadRoad.Stats, AlertReadRoad.Stats, AlertReadRoad.Spans, AlertReadRoad.Stats, AlertReadRoad.Spans),
                         (stats.Road, limited.Road, whole.Road, held.Road, spans.Road));
            Assert.False(stats.Partial);   // the statistics hold every span of the window: no sample, no floor
            Assert.Equal((false, 1L), (held.Partial, held.OutsideAtMost));
            foreach (var other in new[] { limited, whole, held, spans })
                Assert.Equal(stats.Values.Single().Value, other.Values.Single().Value, 9);
        }

        Assert.Equal(100, ValueOf(TraceRule("count", "{ service = \"checkout\" }", AlertMeasureKind.Count, 1), await Read(_store.GetById("count")!)));
        Assert.Equal(30, await ValueAsync(TraceRule("rate", "{ service = \"checkout\" }", AlertMeasureKind.ErrorRate, 1)), 9);
        Assert.Equal(120, await ValueAsync(TraceRule("max", "{ service = \"checkout\" }", AlertMeasureKind.Max, 1)), 9);

        // A mean is a sum the statistics do not keep: only the spans answer it — past the limit, a sample.
        var avg = TraceRule("avg", "{ service = \"checkout\" }", AlertMeasureKind.Avg, 1);
        Assert.Equal(AlertReadRoad.Spans, (await Read(avg)).Road);
        var sampled = await Read(avg, narrow);
        Assert.Equal((AlertReadRoad.Spans, true), (sampled.Road, sampled.Sampled));
        Assert.Equal((30 * 120 + 70 * 15) / 100.0, await ValueAsync(avg), 9);
    }

    /// <summary>
    /// A window of more spans than one read takes: a rule the statistics can answer takes their
    /// figures — every span of the window, no floor and no sample, nothing said of a partial read —
    /// and a preview says it read them; a rule they cannot answer decides by the newest 10 000.
    /// </summary>
    [Fact]
    public async Task A_window_past_the_span_limit_is_read_from_the_statistics_by_a_rule_they_can_answer()
    {
        Spans(AlertEvaluator.MaxTraceSpans + 50, service: "busy", status: SpanStatusCode.Error);
        Spans(10, service: "busy", agoMs: 120_000);
        var count  = TraceRule("count", "{ service = \"busy\" }", AlertMeasureKind.Count, 10_055);
        TraceRule("rate",  "{ service = \"busy\" }", AlertMeasureKind.ErrorRate, 99.95, cmp: AlertComparator.LessThan);
        var named  = TraceRule("named", "{ service = \"busy\" && name = \"GET /pay\" }", AlertMeasureKind.ErrorRate, 99.95, cmp: AlertComparator.LessThan);
        var legacy = LegacyRule("legacy", "busy", TraceMetricKind.SpanCount, 10_055);

        var reading = await Read(count);
        Assert.Equal(AlertReadRoad.Stats, reading.Road);
        Assert.False(reading.Partial);
        Assert.Null(reading.SpansRead);
        Assert.Null(reading.ReadNote);
        Assert.Equal(AlertEvaluator.MaxTraceSpans + 60, reading.Values.Single().Value);
        Assert.Equal(AlertReadRoad.Stats, (await Read(legacy)).Road);

        await Check();

        // The window's count, 10 060, is past 10 055 — a floor of 10 000 would decide nothing — and its
        // error rate, 99.9 %, is below 99.95 % — the newest 10 000's, all errors, would not be. No
        // notification says the read was partial.
        Assert.Equal(["count", "legacy", "rate"], _sent.Select(f => f.Rule.Id).Order().ToArray());
        Assert.All(_sent, f => Assert.Null(f.ReadNote));
        Assert.Equal(10_050 * 100.0 / 10_060, _sent.Single(f => f.Rule.Id == "rate").Value, 9);
        // A filter the statistics cannot answer is decided by the newest 10 000: all errors, 100 %.
        Assert.Equal(AlertState.Ok, State("named").State);
        var sample = await Read(named);
        Assert.Equal((AlertReadRoad.Spans, true, 100.0), (sample.Road, sample.Sampled, ValueOf(named, sample)));
    }

    /// <summary>
    /// The evaluator takes its span store as an option. A host with the per-service statistics alone —
    /// a test's — has no spans to turn to when they cannot vouch for the window, and reads a rule they
    /// can answer from them either way: a TraceQL rule as one saved before measures.
    /// </summary>
    [Fact]
    public async Task A_host_with_the_statistics_alone_reads_a_rule_they_can_answer_from_them()
    {
        var ev = NewEvaluator(traces: new StatsAlone([new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 7, ErrorCount = 2 }]));
        _more.Add(ev);
        var count  = TraceRule("count", "{ service = \"checkout\" }", AlertMeasureKind.Count, 5);
        var rate   = TraceRule("rate", "{}", AlertMeasureKind.ErrorRate, 25);
        var legacy = LegacyRule("legacy", "checkout", TraceMetricKind.SpanCount, 5);

        foreach (var (rule, value) in new[] { (count, 7.0), (rate, 2 * 100.0 / 7), (legacy, 7.0) })
        {
            var reading = await Read(rule, ev);
            Assert.Equal((AlertReadRoad.Stats, false), (reading.Road, reading.Partial));
            Assert.Equal(value, ValueOf(rule, reading), 9);
        }
    }

    /// <summary>
    /// A quiet server writes its spans out an hour at a time, and compaction merges such segments
    /// into longer ones: here one stored segment holds the last fifty minutes. The statistics of a
    /// window count the spans that started in it — a block its edge cuts, by that block's own spans —
    /// so a rule they can answer, a TraceQL one or one saved before measures, reads them, exact at both
    /// edges: its count is the window's, and a service with no span in it has none.
    /// </summary>
    [Fact]
    public async Task A_rule_the_statistics_can_answer_counts_only_the_windows_spans_of_a_segment_that_holds_more()
    {
        string dir = Path.Combine(_root, "traces-quiet");
        Directory.CreateDirectory(dir);
        // x: a span a minute, from 49½ to ½ a minute back; gone: from 49½ to 20½ minutes back.
        var stored = new List<SpanRecord>();
        for (int k = 0; k < 50; k++) stored.Add(Record("x", k));
        for (int k = 20; k < 50; k++) stored.Add(Record("gone", k));
        SpanFiles.Write(dir, stored);
        var traces = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        _moreTraces.Add(traces);
        traces.LoadColdSegments();
        var ev = NewEvaluator(traces: traces);
        _more.Add(ev);

        // The segment holds fifty minutes of x and thirty of gone; the last ten minutes, ten spans of x —
        // each placed by its own start.
        var held = await traces.GetWindowStatsAsync(_now - TimeSpan.FromHours(1), _now);
        Assert.Equal((50u, 30u), (held.Services.Single(s => s.ServiceName == "x").SpanCount, held.Services.Single(s => s.ServiceName == "gone").SpanCount));
        var last = await traces.GetWindowStatsAsync(_now - TimeSpan.FromMinutes(10), _now);
        Assert.True(last.Exact);
        Assert.Equal(10u, last.Services.Single(s => s.ServiceName == "x").SpanCount);
        Assert.DoesNotContain(last.Services, s => s.ServiceName == "gone" && s.SpanCount > 0);

        var count  = TraceRule("count", "{ service = \"x\" }", AlertMeasureKind.Count, 20);
        var legacy = LegacyRule("legacy", "x", TraceMetricKind.SpanCount, 20);
        TraceRule("quiet", "{}", AlertMeasureKind.Count, 1, groupBy: ["service"], perGroup: true, cmp: AlertComparator.LessThan);

        // Fifteen minutes back, both services had spans in the window — ten of x, five of gone: none
        // past 20, and the split rule tracks both, neither quiet.
        await ev.EvaluateOnceAsync(_now - TimeSpan.FromMinutes(15));
        Assert.Empty(_sent);
        Assert.Equal(2, ev.GetStates().Single(s => s.RuleId == "quiet").GroupsTotal);

        await ev.EvaluateOnceAsync(_now);

        // x had ten spans in the window — under 20, where the segment's fifty are past it — and gone had
        // none: quiet, and the rule fires for it, where the segment's thirty would keep it Ok.
        var fired = Assert.Single(_sent);
        Assert.Equal(("quiet", "gone"), (fired.Rule.Id, Assert.Single(fired.Groups).Label));
        foreach (var rule in new[] { count, legacy })
        {
            using var slot = new AlertSearchSlot(null);
            var reading = await ev.ReadAsync(rule, _now - rule.Window, _now, slot, CancellationToken.None, preview: true);
            Assert.Equal((AlertReadRoad.Stats, 10.0, (string?)null), (reading.Road, AlertEvaluator.RuleValue(rule, reading), reading.ReadNote));
            Assert.Equal(AlertState.Ok, ev.GetStates().Single(s => s.RuleId == rule.Id).State);
        }
    }

    [Fact]
    public async Task A_read_that_stops_at_its_span_limit_decides_by_the_newest_spans_both_ways_and_says_so()
    {
        Spans(AlertEvaluator.MaxTraceSpans + 50, name: "GET /x", status: SpanStatusCode.Error);
        TraceRule("floor", "{ name = \"GET /x\" }", AlertMeasureKind.Count, 5_000);
        TraceRule("past",  "{ name = \"GET /x\" }", AlertMeasureKind.Count, 20_000);
        TraceRule("below", "{ name = \"GET /x\" }", AlertMeasureKind.Count, 20_000, cmp: AlertComparator.LessThan);
        var rate = TraceRule("rate", "{ name = \"GET /x\" }", AlertMeasureKind.ErrorRate, 50);

        await Check();

        // The newest 10 000 spans are all errors: the rate fires on them, and a floor of 10 000 is past
        // 5 000. The floor proves nothing about "at least 20 000" or "below 20 000": no verdict on
        // either, which their state says — not a rule that looks checked and Ok.
        Assert.Equal(["floor", "rate"], _sent.Select(f => f.Rule.Id).Order().ToArray());
        // The newest 10 000 started 60 s to 70 s before the check: they cover the window's last 1 min 10 s.
        Assert.All(_sent, f => Assert.Equal("by the newest 10,000 spans of the window — its last 1 min 10 s", f.ReadNote));
        var fired = _sent.Single(f => f.Rule.Id == "rate");
        Assert.Equal(100, fired.Value);
        foreach (var id in new[] { "past", "below" })
        {
            Assert.Equal(AlertState.Ok, State(id).State);
            Assert.Equal(new AlertSkip("partial", _now), State(id).Skipped);
        }
        Assert.Null(State("rate").Skipped);
        Assert.Null(State("floor").Skipped);

        var reading = await Read(rate);
        Assert.True(reading.Partial);
        Assert.True(reading.Sampled);
        Assert.Equal(AlertEvaluator.MaxTraceSpans, reading.SpansRead);
        Assert.Equal(100, AlertEvaluator.RuleValue(rate, reading));
        // From where the read stopped — the oldest span read, or the first one not read, started 70 s
        // before the check — to the window's end; a span read can have run no longer, since it ended by the read.
        Assert.InRange(reading.SampleCovers!.Value.TotalMilliseconds, 70_000, 70_002);
        Assert.Equal(reading.SampleCovers.Value.TotalMilliseconds, reading.SampleLongestMs);

        // The message and the webhook say how it was read.
        var wire = new Recorder();
        await new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire).DispatchAsync(
            new AlertFiredEvent { Rule = WithWebhook(fired.Rule), State = fired.State, Value = fired.Value, At = fired.At, ReadNote = fired.ReadNote });
        var body = Assert.Single(wire.Sent).Body;
        Assert.Equal("by the newest 10,000 spans of the window — its last 1 min 10 s", body.GetProperty("readNote").GetString());
        Assert.Contains("(by the newest 10,000 spans of the window — its last 1 min 10 s)", body.GetProperty("message").GetString());

        // Newer spans without an error: the newest 10 000 are theirs now, and the rate resolves on them.
        _sent.Clear();
        Spans(AlertEvaluator.MaxTraceSpans + 50, name: "GET /x", agoMs: 30_000);
        await Check();
        var resolved = Assert.Single(_sent, f => f.Rule.Id == "rate");
        Assert.Equal((AlertState.Ok, 0.0), (resolved.State, resolved.Value));
        Assert.Equal("by the newest 10,000 spans of the window — its last 50 s", resolved.ReadNote);
        Assert.Equal(AlertState.Firing, State("floor").State);
    }

    /// <summary>
    /// THE BUDGET COUNTS ONLY THE SPANS A FILTER IS ASKED ABOUT (Д1, round 2). A quarter of a million spans in the
    /// window, one in 2 500 an error on /pay: a count of <c>status = error</c> — a filter its hints express whole —
    /// reads the window to its end, past the read's budget of 200 000, and fires on the hundred errors, exactly. A
    /// count of the route — a filter its hints do not express, and one no block can be stepped over by, since every
    /// span carries the key — asks about the newest 200 000 and stops there, or at the end of the page of a file they
    /// end in: its read is a sample, its eighty or few more a floor — past 50, and it fires on it, saying how it was
    /// read; proving nothing about 95, and that rule waits. Counted before the hints, the first stopped at the same
    /// 200 000, and never fired.
    /// </summary>
    [Fact]
    public async Task A_count_its_hints_express_reads_past_the_budget_exactly_and_one_they_do_not_is_a_sample()
    {
        const int Window = 250_000, Every = 2_500;
        Assert.True(Ameto.Tracing.TraceQL.TraceQLExecutor.AggregateBudget < Window);
        for (int k = 0; k < Window / Every; k++)
        {
            Spans(Every - 1, attrs: [("http.route", "/cart")]);
            Spans(1, status: SpanStatusCode.Error, attrs: [("http.route", "/pay")]);
        }
        _traces.FlushHotTier();
        TraceRule("errors", "{ status = error }", AlertMeasureKind.Count, 95);
        TraceRule("pay-floor", "{ .http.route != \"/cart\" }", AlertMeasureKind.Count, 50);
        var pay = TraceRule("pay", "{ .http.route != \"/cart\" }", AlertMeasureKind.Count, 95);

        await Check();

        Assert.Equal(["errors", "pay-floor"], _sent.Select(f => f.Rule.Id).Order(StringComparer.Ordinal).ToArray());
        var errors = _sent.Single(f => f.Rule.Id == "errors");
        Assert.Equal((100.0, (string?)null), (errors.Value, errors.ReadNote));
        Assert.Equal(new AlertSkip("partial", _now), State("pay").Skipped);

        var reading = await Read(pay);
        Assert.InRange(reading.Scanned, 200_000, 200_000 + PageSize.Standard.Rows - 1);
        int found = (int)(reading.Scanned / Every);
        Assert.Equal((true, true, (int?)found), (reading.Partial, reading.Sampled, reading.SpansRead));
        Assert.True(double.IsNaN(AlertEvaluator.RuleValue(pay, reading)));   // a floor of 80 proves nothing about 95
        Assert.Equal($"only the newest {found} spans of the window were read", reading.PartialReason);
        // From the first span not asked about: they are a millisecond apart, and the newest started a minute before the check.
        string note = $"by the newest {found} spans of the window — its last 4 min {(reading.Scanned + 60_000) / 1000 - 240} s";
        Assert.Equal(note, reading.ReadNote);
        var floor = _sent.Single(f => f.Rule.Id == "pay-floor");
        Assert.Equal((found, note), (floor.Value, floor.ReadNote));
    }

    /// <summary>
    /// AN INSTANT THE SPAN READ CUTS IS READ AS A SAMPLE (Д1, round 2): thirty errors stamped with one nanosecond,
    /// under a span limit of five — the read keeps the limit and as many again, ten, says it stopped at its limit,
    /// and its count of ten is a floor: past five, it decides that much.
    /// </summary>
    [Fact]
    public async Task An_instant_the_span_read_cuts_is_read_as_a_sample()
    {
        var ev = Narrow();
        long at = (_now.ToUnixTimeMilliseconds() - 60_000) * 1_000_000L;
        for (int i = 0; i < 30; i++)
        {
            ulong id = ++_nextId;
            Assert.True(_traces.WriteSpan(new SpanIngestItem
            {
                TraceId = new TraceId(0, id), SpanId = new SpanId(id), StartTimeUnixNano = at, DurationNanos = 5_000_000L,
                Name = "GET /pay", ServiceName = "checkout", Kind = SpanKind.Server, Status = SpanStatusCode.Error,
                AttributesBytes = [],
            }));
        }
        var rule = TraceRule("cut", "{ status = error }", AlertMeasureKind.Count, 5);

        var reading = await Read(rule, ev);

        Assert.Equal((true, true, (int?)10), (reading.Partial, reading.Sampled, reading.SpansRead));
        Assert.Equal(10, AlertEvaluator.RuleValue(rule, reading));
        Assert.Equal("by the newest 10 spans of the window — its last 1 min", reading.ReadNote);
    }

    /// <summary>
    /// A read cut inside an instant folds up to twice its span limit — the limit, and as many again of
    /// that instant — so it may meet up to twice as many groups. The group limit the evaluator asks for
    /// is the most spans the read can fold (TraceQLExecutor.MostAggregatedSpans), and no group it met is
    /// dropped: a rule split by a key nearly every span has its own finds every group past its threshold.
    /// </summary>
    [Fact]
    public async Task A_read_cut_inside_an_instant_drops_none_of_the_groups_it_met()
    {
        var ev = Narrow();   // a span limit of 5: the read keeps 10 of one instant and cuts it
        long at = (_now.ToUnixTimeMilliseconds() - 60_000) * 1_000_000L;
        for (int i = 0; i < 30; i++)
        {
            ulong id = ++_nextId;
            Assert.True(_traces.WriteSpan(new SpanIngestItem
            {
                TraceId = new TraceId(0, id), SpanId = new SpanId(id), StartTimeUnixNano = at, DurationNanos = 5_000_000L,
                Name = "GET /pay", ServiceName = "checkout", Kind = SpanKind.Server, Status = SpanStatusCode.Error,
                AttributesBytes = Blob([("order", "o-" + i)]),
            }));
        }
        var rule = TraceRule("each", "{ status = error }", AlertMeasureKind.Count, 1, groupBy: [".order"], perGroup: true);

        var reading = await Read(rule, ev);

        // Ten spans read, ten groups of one: each is found, and each past "at least 1".
        Assert.Equal((true, true, (int?)10), (reading.Partial, reading.Sampled, reading.SpansRead));
        Assert.Equal((10, 10), (reading.Values.Count, reading.GroupsFound));
        Assert.All(reading.Values, g => Assert.Equal(1, AlertEvaluator.GroupCheckValue(rule, reading, g.Value)));
    }

    /// <summary>
    /// The one group past its threshold, met at the newest instant, is found when the read cuts an older
    /// one: under a span limit of 5 the read folds ten spans of ten keys, one span each, and a group limit
    /// of 5 would keep the first five keys — ties by key, ordinal — and drop the last: this one.
    /// </summary>
    [Fact]
    public async Task A_read_cut_inside_an_instant_finds_the_one_group_past_its_threshold()
    {
        var ev = Narrow();   // a span limit of 5
        long at = (_now.ToUnixTimeMilliseconds() - 60_000) * 1_000_000L;
        // The newest span, of the key that sorts last and the only one that ran long; below it, 30 at
        // one instant, of which the read keeps nine and cuts the rest.
        WriteError(at + 1_000_000L, 900_000_000L, "z-slow");
        for (int i = 0; i < 30; i++) WriteError(at, 5_000_000L, "o-" + (10 + i));
        var rule = TraceRule("slow", "{ status = error }", AlertMeasureKind.Max, 100, groupBy: [".order"], perGroup: true,
            cmp: AlertComparator.GreaterThan);

        var reading = await Read(rule, ev);

        Assert.Equal((true, true, (int?)10), (reading.Partial, reading.Sampled, reading.SpansRead));
        Assert.Equal((10, 10), (reading.Values.Count, reading.GroupsFound));
        // groupsPast as the preview counts it: the groups whose value, as a check acts on it, is past.
        string[] past = [.. reading.Values
            .Where(g => AlertEvaluator.GroupCheckValue(rule, reading, g.Value) is var v && double.IsFinite(v) && v > 100)
            .Select(g => g.Group.Label)];
        Assert.Equal(["z-slow"], past);

        void WriteError(long startNanos, long durationNanos, string order)
        {
            ulong id = ++_nextId;
            Assert.True(_traces.WriteSpan(new SpanIngestItem
            {
                TraceId = new TraceId(0, id), SpanId = new SpanId(id), StartTimeUnixNano = startNanos, DurationNanos = durationNanos,
                Name = "GET /pay", ServiceName = "checkout", Kind = SpanKind.Server, Status = SpanStatusCode.Error,
                AttributesBytes = Blob([("order", order)]),
            }));
        }
    }

    [Fact]
    public async Task A_store_with_a_segment_it_cannot_read_decides_by_the_spans_it_can_and_says_so()
    {
        // A segment of a newer format in the data directory, five minutes back: this build leaves it on
        // disk, and every read over the window its name declares — the statistics as a span read — says
        // part of the trace data could not be read. The store stays available — a restart would not read
        // it either — so the rules are checked, on what can be read.
        string dir = Path.Combine(_root, "traces-newer");
        Directory.CreateDirectory(dir);
        WriteNewerFormatSegment(dir, _now.AddMinutes(-5));
        var traces = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        _moreTraces.Add(traces);
        traces.LoadColdSegments();
        Assert.Equal(QueryAvailability.Available, traces.Availability);
        Assert.True((await traces.GetWindowStatsAsync(_now - TimeSpan.FromMinutes(10), _now)).Unreadable);
        Assert.False((await traces.GetWindowStatsAsync(_now - TimeSpan.FromMinutes(30), _now - TimeSpan.FromMinutes(20))).Unreadable);

        var ev = NewEvaluator(traces: traces);
        _more.Add(ev);
        Spans(20, durationMs: 300, into: traces);
        TraceRule("slow", "{ name = \"GET /pay\" }", AlertMeasureKind.P95, 100);
        TraceRule("some", "{ name = \"GET /pay\" }", AlertMeasureKind.Count, 10);
        TraceRule("dead", "{ name = \"GET /pay\" }", AlertMeasureKind.Count, 100, cmp: AlertComparator.LessThan);
        TraceRule("whole", "{ service = \"checkout\" }", AlertMeasureKind.Count, 10);

        await ev.EvaluateOnceAsync(_now);

        // The p95 of the spans read fires, and so does a floor of 20 past 10, all saying how they were read:
        // a rule the statistics can answer too — they did not read the segment either, and say so, so its
        // spans were read, met the segment as well, and the statistics' floor is its reading.
        Assert.Equal(["slow", "some", "whole"], _sent.Select(f => f.Rule.Id).Order().ToArray());
        Assert.All(_sent, f => Assert.Equal("part of the window's trace data could not be read", f.ReadNote));
        using (var slot = new AlertSearchSlot(null))
        {
            var whole = _store.GetById("whole")!;
            var reading = await ev.ReadAsync(whole, _now - whole.Window, _now, slot, CancellationToken.None, preview: true);
            Assert.Equal((AlertReadRoad.Stats, true, true, 20.0), (reading.Road, reading.Partial, reading.UnreadData, ValueOf(whole, reading)));
        }
        // "Fewer than 100" is not proven by the 20 that could be read: not decided, and the state says so.
        var dead = ev.GetStates().Single(s => s.RuleId == "dead");
        Assert.Equal(AlertState.Ok, dead.State);
        Assert.Equal("partial", dead.Skipped?.Reason);
    }

    /// <summary>
    /// A scan that stops short at a segment it could not open right now — a compaction handing it
    /// over, a file another process held — is read once more: the store's answer to such a segment
    /// is "ask me again", and the second read takes the whole window.
    /// </summary>
    [Fact]
    public async Task A_span_read_stopped_short_by_a_segment_it_could_not_open_now_is_asked_again()
    {
        var store = new SegmentFaults(_traces, _now, false);   // the first read meets the segment, the second does not
        var ev = NewEvaluator(spans: store);
        _more.Add(ev);
        Spans(7);
        Spans(3, agoMs: SegmentFaults.SegmentAgoMs);
        var count = TraceRule("count", "{ name = \"GET /pay\" }", AlertMeasureKind.Count, 10);

        var reading = await Read(count, ev);

        Assert.Equal(2, store.Reads);
        Assert.False(reading.Partial);
        Assert.Null(reading.ReadNote);
        Assert.Equal(10, ValueOf(count, reading));
    }

    /// <summary>
    /// A segment the scan stops short at on the second ask too: the read is a sample of the window —
    /// the window but that segment, since the scan went on past it to the older ones — said as "part
    /// of the window's trace data could not be read", with no stretch of time and no bound on how long
    /// a span it read ran. A rule the statistics can answer, its spans read because they could not
    /// vouch for the window, takes it as its reading too, not theirs: a segment it could not open is
    /// not one the store cannot read.
    /// </summary>
    [Fact]
    public async Task A_span_read_a_segment_stops_short_on_both_asks_decides_by_the_spans_it_read_and_says_so()
    {
        var store = new SegmentFaults(_traces, _now) { Otherwise = false };   // every read meets it
        var ev = NewEvaluator(traces: new DoubtingTraceStats(_traces), spans: store);
        _more.Add(ev);
        Spans(7, status: SpanStatusCode.Error);
        Spans(3, status: SpanStatusCode.Error, agoMs: SegmentFaults.SegmentAgoMs);
        var some  = TraceRule("some",  "{ name = \"GET /pay\" }", AlertMeasureKind.Count, 5);
        var whole = TraceRule("whole", "{}", AlertMeasureKind.Count, 5);   // one the statistics can answer

        foreach (var rule in new[] { some, whole })
        {
            int before = store.Reads;
            var reading = await Read(rule, ev);
            Assert.Equal(2, store.Reads - before);
            Assert.Equal((AlertReadRoad.Spans, true, true, true), (reading.Road, reading.Partial, reading.Sampled, reading.UnreadData));
            Assert.Equal("part of the window's trace data could not be read", reading.ReadNote);
            Assert.Equal(((int?)null, (TimeSpan?)null, (double?)null), (reading.SpansRead, reading.SampleCovers, reading.SampleLongestMs));
            Assert.Equal(7, ValueOf(rule, reading));
        }

        // A floor of 7 is past 5: both fire, saying how they were read.
        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(["some", "whole"], _sent.Select(f => f.Rule.Id).Order().ToArray());
        Assert.All(_sent, f => Assert.Equal("part of the window's trace data could not be read", f.ReadNote));
    }

    /// <summary>
    /// A second ask that has not answered when the rule's budget runs out leaves the first read
    /// standing: a sample of the window, said as such — not a rule passed by for its budget, and not
    /// the statistics for a rule they can answer, its spans read because they could not vouch for the window.
    /// </summary>
    [Fact]
    public async Task A_second_ask_cut_off_by_the_budget_leaves_the_first_read_standing()
    {
        var store = new SegmentFaults(_traces, _now) { Otherwise = false, Hangs = static read => read % 2 == 0 };
        var ev = NewEvaluator(traces: new DoubtingTraceStats(_traces), spans: store);
        _more.Add(ev);
        ev.RuleEvaluationBudget = TimeSpan.FromSeconds(1);
        Spans(7, status: SpanStatusCode.Error);
        Spans(3, status: SpanStatusCode.Error, agoMs: SegmentFaults.SegmentAgoMs);
        var some  = TraceRule("some",  "{ name = \"GET /pay\" }", AlertMeasureKind.Count, 5);
        var whole = TraceRule("whole", "{}", AlertMeasureKind.Count, 5);   // one the statistics can answer

        foreach (var rule in new[] { some, whole })
        {
            int before = store.Reads;
            var reading = await Read(rule, ev);
            Assert.Equal(2, store.Reads - before);
            Assert.Equal((AlertReadRoad.Spans, false, true, true), (reading.Road, reading.OutOfTime, reading.Partial, reading.UnreadData));
            Assert.Equal(7, ValueOf(rule, reading));
        }

        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(["some", "whole"], _sent.Select(f => f.Rule.Id).Order().ToArray());
        Assert.All(_sent, f => Assert.Equal("part of the window's trace data could not be read", f.ReadNote));
        Assert.Null(ev.GetStates().Single(s => s.RuleId == "some").Skipped);
    }

    /// <summary>
    /// A second ask that fails leaves the first read standing, as one the budget cuts off does — the
    /// rule is decided by the read it has, not failed for the one it asked for on top — and the failure
    /// is said in the log, once for each check that met it.
    /// </summary>
    [Fact]
    public async Task A_second_ask_that_fails_leaves_the_first_read_standing_and_is_said_in_the_log()
    {
        var store = new SegmentFaults(_traces, _now) { Otherwise = false, Throws = static read => read % 2 == 0 };
        var ev = NewEvaluator(spans: store);
        _more.Add(ev);
        Spans(7, status: SpanStatusCode.Error);
        Spans(3, status: SpanStatusCode.Error, agoMs: SegmentFaults.SegmentAgoMs);
        var some = TraceRule("some", "{ name = \"GET /pay\" }", AlertMeasureKind.Count, 5);

        var reading = await Read(some, ev);
        Assert.Equal(2, store.Reads);
        Assert.Equal((AlertReadRoad.Spans, false, true, true), (reading.Road, reading.OutOfTime, reading.Partial, reading.UnreadData));
        Assert.Equal(7, ValueOf(some, reading));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("the second read failed", StringComparison.Ordinal));   // a preview says it in its answer

        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(4, store.Reads);
        var fired = Assert.Single(_sent);
        Assert.Equal(("some", "part of the window's trace data could not be read"), (fired.Rule.Id, fired.ReadNote));
        var state = ev.GetStates().Single(s => s.RuleId == "some");
        Assert.Equal(AlertState.Firing, state.State);
        Assert.Null(state.Error);
        Assert.Null(state.Skipped);
        Assert.Single(_log.Lines, l => l.Contains("some", StringComparison.Ordinal) && l.Contains("the second read failed", StringComparison.Ordinal));
    }

    // ── A filter an earlier parser read as another (#209, #216) ─────────────────

    /// <summary>
    /// A RULE SAVED WITH A STATUS THAT IS NONE — <c>status = eror</c>, which the parser read as
    /// <c>unset</c> until #216 — counted the spans whose status was never set, and stops being checked:
    /// it neither fires on them nor is rewritten to say <c>unset</c>, which nobody asked for. Its state
    /// says why, in the parser's words, the log says it once, and the edit that names a status has it
    /// checked again. So does one by a duration past the longest, which was cut to it.
    /// </summary>
    [Theory]
    [InlineData("{ status = eror }",          "'eror' is not a status: a span's status is error, ok or unset")]
    [InlineData("{ duration < 10000000h }",   "10000000h is above 9223372036854775807 ns, the longest a span's duration can be")]
    public async Task A_rule_whose_filter_is_refused_now_is_not_checked_until_it_is_edited(string filter, string why)
    {
        Spans(6, status: SpanStatusCode.Unset);
        Spans(2, status: SpanStatusCode.Error);
        var rule = TraceRule("typo", filter, AlertMeasureKind.Count, 1);

        await Check();
        await Check();

        var state = State("typo");
        Assert.Equal(why, state.Error);
        Assert.Equal((AlertState.Ok, DateTimeOffset.MinValue), (state.State, state.EvaluatedAt));
        Assert.Empty(_sent);
        Assert.Equal(filter, _store.GetById("typo")!.Filter);   // kept as it was written
        Assert.Single(_log.Lines, l => l.Contains("typo", StringComparison.Ordinal) && l.Contains("does not parse", StringComparison.Ordinal)
                                    && l.Contains(why, StringComparison.Ordinal));

        Save(WithFilter(rule, "{ status = error }"));
        await Check();
        Assert.Null(State("typo").Error);
        Assert.Equal(2, Assert.Single(_sent).Value);
    }

    // ── A filter slow to match (Д4.1, round 2) ──────────────────────────────────

    /// <summary>
    /// A PATTERN PAST ITS CLOCK IS THE FILTER'S FAULT, MET WHILE IT RAN: a preview reads it as a failed
    /// reading, in words that name the pattern — the endpoint's 400 on `filter` — and does not throw it,
    /// which was a 500 with an empty body. A scheduled check passes the rule by, `skipped: failed`, and
    /// does not take it for a filter that does not parse: no error in the rule's state.
    /// </summary>
    [Fact]
    public async Task A_pattern_past_its_clock_fails_a_preview_in_its_words_and_passes_a_check_by()
    {
        const string Slow = @"(\w{0,99}){10}x";
        Spans(1, name: new string('a', 2_000));
        var rule = TraceRule("slow", "{ name =~ `" + Slow + "` }", AlertMeasureKind.Count, 1);

        var reading = await Read(rule);
        Assert.NotNull(reading.Error);
        Assert.StartsWith($"The regular expression \"{Slow}\" ran longer than 250 ms on one value", reading.Error);

        await _evaluator.EvaluateOnceAsync(_now);
        var state = State("slow");
        Assert.Equal("failed", state.Skipped?.Reason);
        Assert.Null(state.Error);
        Assert.Empty(_sent);
    }

    /// <summary>
    /// A read whose matches pass their budget all together (TraceQLMatchBudget) is the same fault: the
    /// preview's reading says the budget's words, and a scheduled check passes the rule by. Ten
    /// milliseconds a match on the test's clock, under 100 ms: the 11th of fifty spans crosses.
    /// </summary>
    [Fact]
    public async Task A_read_whose_matches_pass_their_budget_fails_a_preview_in_its_words_and_passes_a_check_by()
    {
        Spans(50);
        var rule = TraceRule("budget", """{ name =~ "GET.*" }""", AlertMeasureKind.Count, 1);

        using var budget = new MatchBudgetForTest(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(10));
        var reading = await Read(rule);
        Assert.StartsWith(
            "The regular expressions of this query ran longer than 100 ms in all, over 11 matches, and the query was stopped; "
          + "the slowest match, 10 ms, was \"GET.*\" on a value of 8 characters.",
            reading.Error);

        await _evaluator.EvaluateOnceAsync(_now);
        Assert.Equal("failed", State("budget").Skipped?.Reason);
        Assert.Null(State("budget").Error);
    }

    /// <summary>
    /// A CHECK THAT ITS FILTER FAILS SAYS SO IN THE FILTER'S WORDS, in the rule's state (#208) — split by
    /// groups or not: the last check's words, since the first check passed by. A failure of the store's has
    /// none, its message naming what the server read, and neither has a check that read the rule.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_check_its_filter_fails_says_so_in_the_filters_words_and_a_stores_failure_says_none(bool split)
    {
        var store = new SegmentFaults(_traces, _now) { Throws = static read => read == 3 };
        var ev = NewEvaluator(spans: store);
        _more.Add(ev);
        Spans(50);
        TraceRule("words", """{ name =~ "GET.*" }""", AlertMeasureKind.Count, 1, groupBy: split ? ["service"] : null, perGroup: split);
        AlertSkip? Skipped() => ev.GetStates().Single(s => s.RuleId == "words").Skipped;
        static string Words(string limit, int matches) =>
            $"The regular expressions of this query ran longer than {limit} in all, over {matches} matches, and the query was stopped; "
          + "the slowest match, 10 ms, was \"GET.*\" on a value of 8 characters. A long counted repetition after .* — .*a.{0,800}b.* — "
          + "makes a pattern slow on long values: write it without one, or narrow the query with conditions that need no pattern — "
          + "service, name, duration — so that fewer values are matched";

        using (new MatchBudgetForTest(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(10)))
            await ev.EvaluateOnceAsync(_now);
        Assert.Equal(new AlertSkip("failed", _now, Error: Words("100 ms", 11)), Skipped());

        using (new MatchBudgetForTest(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(10)))
            await ev.EvaluateOnceAsync(_now.AddSeconds(15));
        Assert.Equal(new AlertSkip("failed", _now, Error: Words("50 ms", 6)), Skipped());

        await ev.EvaluateOnceAsync(_now.AddSeconds(30));   // "read 3 failed": the store's
        Assert.Equal(new AlertSkip("failed", _now), Skipped());
        TraceRule("words", """{ name =~ "GET.*" || name = "none" }""", AlertMeasureKind.Count, 1, groupBy: split ? ["service"] : null, perGroup: split);
        Assert.Equal(new AlertSkip("failed", _now), Skipped());   // the store's, whatever the filter

        await ev.EvaluateOnceAsync(_now.AddSeconds(45));
        Assert.Null(Skipped());
        Assert.Single(_sent);
    }

    /// <summary>
    /// A filter's fault goes with that filter, and its words are data of the rule's source: a rule saved with
    /// another filter since, or over another source, is not said to be stopped by it — its state would hand the
    /// words to who may view that other source — though no check has read it yet. Saved with the same filter,
    /// it is; and a filter that fails in its turn is, since the first check passed by.
    /// </summary>
    [Fact]
    public async Task A_filters_fault_is_not_shown_for_a_rule_saved_with_another_filter_or_source()
    {
        const string Slow = """{ name =~ "GET.*" }""";
        Spans(50);
        var rule = TraceRule("moved", Slow, AlertMeasureKind.Count, 1);
        async Task Check(double seconds)
        {
            using (new MatchBudgetForTest(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(10)))
                await _evaluator.EvaluateOnceAsync(_now.AddSeconds(seconds));
        }
        await Check(0);
        var skip = State("moved").Skipped;
        Assert.NotNull(skip?.Error);

        TraceRule("moved", Slow, AlertMeasureKind.Count, 2);   // another threshold: the filter still stops it
        Assert.Equal(skip, State("moved").Skipped);

        TraceRule("moved", """{ name =~ "GET.*" || name = "none" }""", AlertMeasureKind.Count, 1);
        Assert.Null(State("moved").Skipped);
        await Check(15);   // the same pattern stops this one too, in the same words
        Assert.Equal(skip, State("moved").Skipped);

        // Not a word of it where the same text is another source's filter.
        Save(new AlertRule { Id = rule.Id, Name = rule.Name, Source = AlertSource.Log, Filter = """{ name =~ "GET.*" || name = "none" }""", Threshold = 1, Window = rule.Window });
        Assert.Null(State("moved").Skipped);
    }

    /// <summary>
    /// A SECOND ASK THAT MEETS THE FILTER'S FAULT SAYS IT, as the first ask would have: the first read stopped
    /// at a segment it could not open, and the second opens it and meets a value the pattern runs past its
    /// clock on. The preview fails in the pattern's words and a check passes the rule by, `failed` — not the
    /// first read standing with that data unread, said in the log as "the second read failed".
    /// </summary>
    [Fact]
    public async Task A_second_ask_that_meets_a_pattern_past_its_clock_fails_as_the_first_ask_would_have()
    {
        const string Slow = @"(\w{0,99}){10}x";
        var store = new SegmentFaults(_traces, _now, false, null, false, null);   // each first ask meets the segment, each second opens it
        var ev = NewEvaluator(spans: store);
        _more.Add(ev);
        Spans(3);
        Spans(1, name: new string('a', 2_000), agoMs: SegmentFaults.SegmentAgoMs);   // in the segment
        var rule = TraceRule("slow-again", "{ name =~ `" + Slow + "` }", AlertMeasureKind.Count, 1);

        var reading = await Read(rule, ev);
        Assert.Equal(2, store.Reads);
        Assert.StartsWith($"The regular expression \"{Slow}\" ran longer than 250 ms on one value", reading.Error);

        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(4, store.Reads);
        var state = ev.GetStates().Single(s => s.RuleId == "slow-again");
        Assert.Equal("failed", state.Skipped?.Reason);
        Assert.Null(state.Error);
        Assert.DoesNotContain(_log.Lines, l => l.Contains("the second read failed", StringComparison.Ordinal));
    }

    /// <summary>
    /// A READ AND ITS SECOND ASK ARE ONE QUERY, MATCHED UNDER ONE BUDGET: ten milliseconds a match on the test's
    /// clock, under 100 ms. One ask of the seven spans matches for 70 ms, inside the budget — as the store that
    /// makes no second ask shows — and the two asks together cross it at the 11th match: the preview fails in
    /// the budget's words, and a check passes the rule by. With a budget each, they would match for 10 s.
    /// </summary>
    [Fact]
    public async Task A_read_and_its_second_ask_are_matched_under_one_budget()
    {
        var store = new SegmentFaults(_traces, _now) { Otherwise = false };   // every ask meets the segment: two asks a read
        var ev = NewEvaluator(spans: store);
        _more.Add(ev);
        Spans(7);
        var rule = TraceRule("one-budget", """{ name =~ "GET.*" }""", AlertMeasureKind.Count, 1);

        using var budget = new MatchBudgetForTest(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(10));
        var once = await Read(rule);   // the store itself: one ask
        Assert.Null(once.Error);
        Assert.Equal(7, ValueOf(rule, once));

        var reading = await Read(rule, ev);
        Assert.Equal(2, store.Reads);
        Assert.StartsWith(
            "The regular expressions of this query ran longer than 100 ms in all, over 11 matches, and the query was stopped; "
          + "the slowest match, 10 ms, was \"GET.*\" on a value of 8 characters.",
            reading.Error);

        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(4, store.Reads);
        Assert.Equal("failed", ev.GetStates().Single(s => s.RuleId == "one-budget").Skipped?.Reason);
    }

    /// <summary>
    /// A QUERY'S MATCHES HAVE 5 S, A RULE 10: a check whose time goes on matching ends in the match budget's
    /// words — `failed`, the filter's fault, the pattern named — before the rule's own clock would pass it by
    /// for its budget, which names nothing. The 5 s is the number docs/API.md and the handbook say.
    /// </summary>
    [Fact]
    public void A_query_s_matches_run_out_before_a_rule_s_budget_does()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), Ameto.Tracing.TraceQL.TraceQLMatchBudget.Limit);
        Assert.True(Ameto.Tracing.TraceQL.TraceQLMatchBudget.Limit < _evaluator.RuleEvaluationBudget);
    }

    /// <summary>
    /// THE RULE'S BUDGET BOUNDS ITS MATCHING, NOT ONLY ITS READING: the span read asks the budget at every
    /// span it matches. Cut short before the rule starts, the read takes one span from a store that does not
    /// ask — not every span of the window, each matched and only then thrown away — and the rule is passed by
    /// for its budget, a preview's reading out of time.
    /// </summary>
    [Fact]
    public async Task A_rule_s_budget_ends_its_read_at_the_next_span_it_would_match()
    {
        var store = new CountingSpans(_traces);
        var ev = NewEvaluator(spans: store);
        _more.Add(ev);
        ev.RuleEvaluationBudget = TimeSpan.Zero;   // already expired before the rule starts
        Spans(300);
        var rule = TraceRule("cut", """{ name =~ "GET.*" }""", AlertMeasureKind.Count, 1);

        var reading = await Read(rule, ev);
        Assert.True(reading.OutOfTime);
        Assert.Equal(1, store.Handed);

        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(2, store.Handed);
        Assert.Equal("budget", ev.GetStates().Single(s => s.RuleId == "cut").Skipped?.Reason);
    }

    /// <summary>
    /// THE SCENARIO, ON THE WALL CLOCK: a rule whose pattern stays inside its 250 ms on each value — a few
    /// milliseconds on 4 KB of a's — over six hundred spans, seconds of matching. Under a rule budget of
    /// 300 ms the check is over in well under a second and passes the rule by for its budget; it used to
    /// match on until the read was done, holding every rule after it in the sequential loop.
    /// <para>The pattern's first match builds its matcher's states, 100 to 280 ms on a busy machine — near
    /// the clock of one match, which this test is not about: a preview of one span warms the parsed filter
    /// the check reads with (<c>TraceQueryOf</c> keeps it by the rule's shape), and tries again if that
    /// match was cut, going on from the states it built.</para>
    /// <para><b>Either ending is the scenario's</b>: the rule's budget — or `failed`, when a pause of the
    /// machine (a collection, the six test assemblies of a CI run on two cores) stretches one match past its
    /// own 250 ms, or no warm-up got through. What is asserted is what the test is about: the check stopped
    /// long before the last span — by the time it took, and by the spans it was handed (a store that does not
    /// ask the token hands no more than the read takes).</para>
    /// </summary>
    [Fact]
    public async Task A_rule_whose_pattern_is_slow_on_its_values_does_not_hold_the_loop_past_its_budget()
    {
        var store = new CountingSpans(_traces);
        var ev = NewEvaluator(spans: store);
        _more.Add(ev);
        var statement = new string('a', 4_096);
        var rule = TraceRule("slowish", """{ .db.statement =~ ".*a.{0,800}b.*" }""", AlertMeasureKind.Count, 1);
        Spans(1, attrs: [("db.statement", statement)]);
        for (int tries = 1; (await Read(rule, ev)).Error is not null && tries < 5; tries++) { }

        Spans(600, attrs: [("db.statement", statement)]);
        ev.RuleEvaluationBudget = TimeSpan.FromMilliseconds(300);
        int before = store.Handed;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await ev.EvaluateOnceAsync(_now);
        sw.Stop();

        var state = ev.GetStates().Single(s => s.RuleId == "slowish");
        Assert.Contains(state.Skipped?.Reason, new[] { "budget", "failed" });
        Assert.True(store.Handed - before < 601, $"{store.Handed - before} of the window's 601 spans handed over");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"the check took {sw.Elapsed}");
    }

    /// <summary>A read that stopped at its span limit is not asked again: the next read would stop there too.</summary>
    [Fact]
    public async Task A_span_read_that_stopped_at_its_limit_is_not_asked_again()
    {
        var store = new SegmentFaults(_traces, _now);   // meets nothing
        var ev = NewEvaluator(spans: store);
        _more.Add(ev);
        ev.TraceSpanLimit = 5;
        Spans(8);
        var count = TraceRule("count", "{ name = \"GET /pay\" }", AlertMeasureKind.Count, 10);

        var reading = await Read(count, ev);

        Assert.Equal(1, store.Reads);
        Assert.Equal((true, (int?)5), (reading.Partial, reading.SpansRead));
    }

    /// <summary>
    /// A group gone from reads that met trace data the store could not read, short of their span
    /// limit, was not among the spans read — which are not the window's newest, but the window save
    /// the data it could not read: its resolve says so, not "newest".
    /// </summary>
    [Fact]
    public async Task A_group_gone_from_reads_short_of_their_limit_is_not_said_to_be_missing_from_the_newest()
    {
        var store = new SegmentFaults(_traces, _now) { Otherwise = true };   // every read meets a segment it cannot read
        var ev = NewEvaluator(spans: store);
        _more.Add(ev);
        Spans(3, durationMs: 900, attrs: [("http.route", "/a")]);
        TraceRule("slow", "{}", AlertMeasureKind.Max, 500, groupBy: [".http.route"], perGroup: true);
        await ev.EvaluateOnceAsync(_now);
        Assert.Equal("/a", Assert.Single(Assert.Single(_sent).Groups).Label);

        await ev.EvaluateOnceAsync(_now.AddMinutes(11));   // a window on: ten minutes of its absence
        var later = _now.AddMinutes(21);
        Spans(3, durationMs: 5, attrs: [("http.route", "/b")], agoMs: -20 * 60_000);
        _sent.Clear();
        await ev.EvaluateOnceAsync(later);

        var closed = Assert.Single(Assert.Single(_sent, f => f.State == AlertState.Ok).Groups);
        Assert.Equal(("/a", $"not among the spans read since {_now:HH:mm} UTC"), (closed.Label, closed.Note));
    }

    /// <summary>
    /// A segment the store cannot read, met by this read short of its span limit: it is not asked
    /// again — the segment will not read next time either — and says only that part of the window's
    /// data could not be read: no "newest N", no stretch of time, and no bound on how long a span it
    /// read ran, so a duration short of the threshold decides as any sample's does.
    /// </summary>
    [Fact]
    public async Task A_span_read_that_meets_a_segment_it_cannot_read_short_of_its_limit_bounds_no_span()
    {
        var store = new SegmentFaults(_traces, _now, true);
        var ev = NewEvaluator(spans: store);
        _more.Add(ev);
        Spans(7, durationMs: 300);
        Spans(3, durationMs: 300, agoMs: SegmentFaults.SegmentAgoMs);
        // Longer than a span that started where the segment stops can have run by the check: a bound
        // taken from that height would leave a p95 short of it undecided.
        var slow = TraceRule("slow", "{ name = \"GET /pay\" }", AlertMeasureKind.P95, 400_000);

        var reading = await Read(slow, ev);

        Assert.Equal(1, store.Reads);
        Assert.Equal((true, true, true), (reading.Partial, reading.Sampled, reading.UnreadData));
        Assert.Equal("part of the window's trace data could not be read", reading.ReadNote);
        Assert.Equal(((int?)null, (TimeSpan?)null, (double?)null), (reading.SpansRead, reading.SampleCovers, reading.SampleLongestMs));
        Assert.False(AlertEvaluator.SampleCannotReach(slow, reading));

        store.Otherwise = true;
        await ev.EvaluateOnceAsync(_now);
        var state = ev.GetStates().Single(s => s.RuleId == "slow");
        Assert.Equal(AlertState.Ok, state.State);
        Assert.Null(state.Skipped);   // decided: the p95 of the spans read is short of it
    }

    /// <summary>
    /// A read that stops at its span limit and is told of a segment the store cannot read below the
    /// point it stopped at says both: "by the newest N spans of the window — its last …", from that
    /// point — the higher of the two — and that part of the window's data could not be read. Today's
    /// trace store does not tell of a segment below its limit stop — its walk ends there (the test
    /// below is what it does tell); this is the reading of a store that would.
    /// </summary>
    [Fact]
    public async Task A_span_read_that_stops_at_its_limit_and_meets_a_segment_it_cannot_read_says_both()
    {
        var store = new SegmentFaults(_traces, _now, true);
        var ev = NewEvaluator(spans: store);
        ev.TraceSpanLimit = 5;
        _more.Add(ev);
        Spans(6, status: SpanStatusCode.Error);   // 60 s back: the limit stops on the sixth
        Spans(2, status: SpanStatusCode.Error, agoMs: SegmentFaults.SegmentAgoMs);
        var rate = TraceRule("rate", "{ name = \"GET /pay\" }", AlertMeasureKind.ErrorRate, 50);

        var reading = await Read(rate, ev);

        Assert.Equal(1, store.Reads);
        Assert.Equal((5, true, true), (reading.SpansRead, reading.Sampled, reading.UnreadData));
        Assert.Equal("by the newest 5 spans of the window — its last 1 min; part of the window's trace data could not be read",
            reading.ReadNote);
        Assert.InRange(reading.SampleLongestMs!.Value, 60_006, 60_007);   // to the sixth span's start, 60 s and 6 ms back: the first not read
        Assert.Equal(100, ValueOf(rate, reading));
    }

    /// <summary>
    /// What the trace store reports of a read that passes a segment it cannot open — above the point
    /// where its limit stops it — and reaches its limit below it: the two apart (Д1). The limit's stop
    /// is where "its last X" counts from — 1 min, as far back as the spans read go — and the segment is
    /// said: one it cannot read for good at once, one it could not open right now once the read, asked
    /// again for it, meets it again.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_span_read_that_passes_a_segment_it_cannot_open_and_stops_at_its_limit_is_said_as_the_store_tells_it(bool permanent)
    {
        var store = new FaultAboveTheLimit(_traces, _now, topAgoMs: 30_000, bottomAgoMs: 40_000, permanent);
        var ev = NewEvaluator(spans: store);
        ev.TraceSpanLimit = 5;
        _more.Add(ev);
        Spans(6, status: SpanStatusCode.Error);                // 60 s back: five read, the limit stops on the sixth
        Spans(2, status: SpanStatusCode.Ok, agoMs: 35_000);    // in the segment the read cannot open
        var rate = TraceRule("rate", "{ name = \"GET /pay\" }", AlertMeasureKind.ErrorRate, 50);

        var reading = await Read(rate, ev);

        Assert.Equal(permanent ? 1 : 2, store.Reads);
        Assert.Equal((5, true, true), (reading.SpansRead, reading.Sampled, reading.UnreadData));
        Assert.Equal("by the newest 5 spans of the window — its last 1 min; part of the window's trace data could not be read",
            reading.ReadNote);
        Assert.InRange(reading.SampleLongestMs!.Value, 60_006, 60_007);   // to the sixth span's start: the first not read
        Assert.Equal(100, ValueOf(rate, reading));   // the segment's two Ok spans are not in it
    }

    /// <summary>A segment of ten spans from <paramref name="at"/> on, its format's version made one this build does not read.</summary>
    private static void WriteNewerFormatSegment(string dir, DateTimeOffset at)
    {
        long start = at.ToUnixTimeMilliseconds() * 1_000_000L;
        var spans = new List<SpanRecord>();
        for (int i = 0; i < 10; i++)
            spans.Add(new SpanRecord
            {
                TraceId = new TraceId(7, (ulong)i + 1), SpanId = new SpanId((ulong)i + 1), ParentSpanId = default,
                StartTimeUnixNano = start + i * 1_000_000L, DurationNanos = 1_000_000L,
                Name = "GET /old", ServiceName = "billing", Kind = SpanKind.Server, Status = SpanStatusCode.Ok,
            });
        string path = SpanFiles.Write(dir, spans);
        byte[] raw = File.ReadAllBytes(path);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(4), 9);
        File.WriteAllBytes(path, raw);
    }

    [Fact]
    public async Task A_sample_proves_no_recovery_of_a_rule_whose_worst_group_is_its_smallest_count()
    {
        // Whole: 5 000 spans of GET /x and 3 of GET /rare — the fewest, 3, is below 5, and it fires.
        Spans(5_000, name: "GET /x");
        Spans(3, name: "GET /rare", agoMs: 120_000);
        TraceRule("fewest", "{}", AlertMeasureKind.Count, 5, groupBy: ["name"], cmp: AlertComparator.LessThan);
        TraceRule("none", "{ name = \"GET /none\" }", AlertMeasureKind.P95, 1);
        await Check();
        Assert.Equal(AlertState.Firing, State("fewest").State);
        Assert.Equal(3, State("fewest").LastValue);
        Assert.Null(State("none").Skipped);   // a whole read with no span to compute from is no skip

        // 5 050 newer spans of GET /x: the read stops at the newest 10 000, and GET /rare is not among
        // them. The smallest count read, 10 000, says nothing of GET /rare's: no recovery, no verdict.
        _sent.Clear();
        Spans(5_050, name: "GET /x", agoMs: 30_000);
        await Check();
        Assert.Empty(_sent);
        Assert.Equal(AlertState.Firing, State("fewest").State);
        Assert.Equal("partial", State("fewest").Skipped?.Reason);
    }

    /// <summary>
    /// "Fewer than 1 span" by its fewest group fires on a window that holds none, and a sample that
    /// holds a group resolves it: a group is in a window by its spans, so one the read missed is no
    /// more past "&lt; 1" than one it read. "Fewer than 2" waits for a whole read: a group of one span
    /// may be the one the read missed.
    /// </summary>
    [Fact]
    public async Task A_rule_by_its_fewest_group_under_one_is_resolved_by_a_sample_and_under_two_is_not()
    {
        TraceRule("none", "{}", AlertMeasureKind.Count, 1, groupBy: ["name"], cmp: AlertComparator.LessThan);
        TraceRule("few",  "{}", AlertMeasureKind.Count, 2, groupBy: ["name"], cmp: AlertComparator.LessThan);
        await Check();   // no group at all: the count is 0
        Assert.Equal(["few", "none"], _sent.Where(f => f.State == AlertState.Firing).Select(f => f.Rule.Id).Order().ToArray());

        _sent.Clear();
        Spans(AlertEvaluator.MaxTraceSpans + 50, name: "GET /x");
        await Check();

        var resolved = Assert.Single(_sent);
        Assert.Equal(("none", AlertState.Ok, 10_000d), (resolved.Rule.Id, resolved.State, resolved.Value));
        Assert.Equal(AlertState.Firing, State("few").State);
        Assert.Equal("partial", State("few").Skipped?.Reason);
    }

    /// <summary>
    /// A count with no keys under "&lt;" is the window's one count, not its fewest group's: a read
    /// that stopped at its limit holds a floor of it, and a floor at the threshold proves "fewer
    /// than" false — it resolves. Waiting for a whole read is for a rule split by keys, whose group
    /// the read missed may be the one past the threshold.
    /// </summary>
    [Fact]
    public async Task A_count_with_no_keys_under_less_than_is_resolved_by_a_floor_at_its_threshold()
    {
        TraceRule("floor", "{ name = \"GET /pay\" }", AlertMeasureKind.Count, 5, cmp: AlertComparator.LessThan);
        await Check();   // no span: the count is 0
        Assert.Equal(AlertState.Firing, Assert.Single(_sent).State);

        _sent.Clear();
        _evaluator.TraceSpanLimit = 5;
        Spans(8);
        await Check();

        var resolved = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, 5d), (resolved.State, resolved.Value));
        Assert.Null(State("floor").Skipped);
    }

    [Fact]
    public async Task On_a_sample_a_group_unseen_for_two_windows_is_gone_unless_its_absence_is_what_the_rule_watches_for()
    {
        // Now: 10 050 error spans of /a, read to the newest 10 000.
        Spans(AlertEvaluator.MaxTraceSpans + 50, status: SpanStatusCode.Error, attrs: [("http.route", "/a")]);
        TraceRule("rate",  "{ status = error }", AlertMeasureKind.ErrorRate, 50, groupBy: [".http.route"], perGroup: true);
        TraceRule("many",  "{ status = error }", AlertMeasureKind.Count, 5_000, groupBy: [".http.route"], perGroup: true);
        TraceRule("quiet", "{ status = error }", AlertMeasureKind.Count, 5, groupBy: [".http.route"], perGroup: true,
            cmp: AlertComparator.LessThan);
        TraceRule("huge",  "{ status = error }", AlertMeasureKind.Count, 20_000, groupBy: [".http.route"], perGroup: true);
        await Check();
        Assert.Equal(AlertState.Firing, Assert.Single(State("rate").Groups!).State);
        Assert.Equal(AlertState.Firing, Assert.Single(State("many").Groups!).State);
        Assert.Equal(AlertState.Ok,     Assert.Single(State("quiet").Groups!).State);   // a floor of 10 000 is not below 5
        // No group of "at least 20 000" decided by a floor of 10 000: the rule says so.
        Assert.Equal("partial", State("huge").Skipped?.Reason);
        Assert.Null(State("rate").Skipped);

        // Eleven minutes on, and ten more — two windows, a check at the end of each — the newest
        // 10 000 spans are all /b's: /a is not among them.
        Spans(AlertEvaluator.MaxTraceSpans + 50, status: SpanStatusCode.Error, attrs: [("http.route", "/b")], agoMs: -10 * 60_000);
        await _evaluator.EvaluateOnceAsync(_now.AddMinutes(11));
        Assert.DoesNotContain(_sent, f => f.State == AlertState.Ok);
        var later = _now.AddMinutes(21);
        Spans(AlertEvaluator.MaxTraceSpans + 50, status: SpanStatusCode.Error, attrs: [("http.route", "/b")], agoMs: -20 * 60_000);
        _sent.Clear();
        await _evaluator.EvaluateOnceAsync(later);

        // Gone, for a measure and for "at least 5 000": each resolves, saying what was not seen.
        foreach (var id in new[] { "rate", "many" })
        {
            var closed = Assert.Single(_sent, f => f.Rule.Id == id && f.State == AlertState.Ok);
            var g = Assert.Single(closed.Groups);
            Assert.Equal("/a", g.Label);
            Assert.Equal($"not among the newest spans read since {_now:HH:mm} UTC", g.Note);
            Assert.DoesNotContain(State(id).Groups!, x => x.Label == "/a");
        }
        // Not for "fewer than 5": /a's absence is what it watches for, and a sample cannot show it.
        var waiting = Assert.Single(State("quiet").Groups!, x => x.Label == "/a");
        Assert.Equal(AlertState.Ok, waiting.State);
        Assert.Null(waiting.Value);
        // Still no verdict on "at least 20 000", since the first check that had none.
        Assert.Equal(new AlertSkip("partial", _now), State("huge").Skipped);
        // "Fewer than 5" decided /b by its floor and left /a without a verdict, since the check at 11:
        // one group of two, said.
        Assert.Equal(new AlertSkip("partial", _now.AddMinutes(11), 1), State("quiet").Skipped);
    }

    /// <summary>
    /// A firing group of a count under "&gt;" — one a sample can show gone — is written as seen once
    /// a minute while a sample holds it, even by a floor that decides nothing: a restart restores its
    /// last sighting, and the check that finds it gone says since when it was not among the spans read.
    /// </summary>
    [Fact]
    public async Task A_firing_count_group_a_sample_holds_without_a_verdict_is_written_as_seen_and_a_restart_keeps_it()
    {
        _evaluator.TraceSpanLimit = 5;
        Spans(5, attrs: [("http.route", "/pay")]);
        Spans(3, attrs: [("http.route", "/cart")], agoMs: 90_000);
        TraceRule("many", "{}", AlertMeasureKind.Count, 5, groupBy: [".http.route"], perGroup: true);

        // The newest five are /pay's: a floor of 5 is past "at least 5", and it fires.
        await Check();
        Assert.Equal("/pay", Assert.Single(Assert.Single(_sent).Groups).Label);

        // Three minutes on, four newer spans of /b: the newest five hold one /pay, a floor that proves
        // nothing of "at least 5". Still firing, and seen now.
        var seen = _now.AddMinutes(3);
        Spans(4, attrs: [("http.route", "/b")], agoMs: -150_000);
        await _evaluator.EvaluateOnceAsync(seen);
        var pay = Assert.Single(State("many").Groups!, g => g.Label == "/pay");
        Assert.Equal((AlertState.Firing, (double?)null, seen), (pay.State, pay.Value, pay.LastSeen));

        await _evaluator.DisposeAsync();
        _evaluator = NewEvaluator();
        _evaluator.TraceSpanLimit = 5;
        Assert.Equal(seen, Assert.Single(State("many").Groups!, g => g.Label == "/pay").LastSeen);

        // Newer spans of /b alone, for two windows: /pay is gone, not among the spans read since it was last seen.
        var watched = _now.AddMinutes(4);
        Spans(5, attrs: [("http.route", "/b")], agoMs: -230_000);
        await _evaluator.EvaluateOnceAsync(watched);
        Spans(6, attrs: [("http.route", "/b")], agoMs: -830_000);
        await _evaluator.EvaluateOnceAsync(watched.AddMinutes(10));
        var gone = watched.AddMinutes(20);
        Spans(6, attrs: [("http.route", "/b")], agoMs: -1_430_000);
        _sent.Clear();
        await _evaluator.EvaluateOnceAsync(gone);
        var closed = Assert.Single(Assert.Single(_sent, f => f.State == AlertState.Ok).Groups);
        Assert.Equal(("/pay", $"not among the newest spans read since {seen:HH:mm} UTC"), (closed.Label, closed.Note));
    }

    /// <summary>
    /// A firing group of a measure is written as seen once a minute while a sample holds it without a
    /// verdict, as a count's is: a duration short of a threshold no span read can have reached decides
    /// nothing, and the group is still seen — so a restart restores that sighting.
    /// </summary>
    [Fact]
    public async Task A_firing_measure_group_a_sample_holds_without_a_verdict_is_written_as_seen_and_a_restart_keeps_it()
    {
        _evaluator.TraceSpanLimit = 5;
        Spans(3, durationMs: 2_000_000, attrs: [("http.route", "/pay")]);   // a minute back, 2 000 s each
        TraceRule("slow", "{}", AlertMeasureKind.Max, 1_000_000, groupBy: [".http.route"], perGroup: true);

        // The window read whole: /pay's longest span is past 1 000 s, and it fires.
        await Check();
        Assert.Equal("/pay", Assert.Single(Assert.Single(_sent).Groups).Label);

        // Three minutes on, a short /pay span and four of /b, newer: the newest five hold that 5 ms
        // span, and the limit stops on an old one four minutes back — no span read can have run 1 000 s,
        // so 5 ms decides nothing. Still firing, with no value, and seen now.
        var seen = _now.AddMinutes(3);
        Spans(1, attrs: [("http.route", "/pay")], agoMs: -120_000);
        Spans(4, attrs: [("http.route", "/b")], agoMs: -150_000);
        await _evaluator.EvaluateOnceAsync(seen);
        var pay = Assert.Single(State("slow").Groups!, g => g.Label == "/pay");
        Assert.Equal((AlertState.Firing, (double?)null, seen), (pay.State, pay.Value, pay.LastSeen));

        await _evaluator.DisposeAsync();
        _evaluator = NewEvaluator();
        Assert.Equal(seen, Assert.Single(State("slow").Groups!, g => g.Label == "/pay").LastSeen);
    }

    /// <summary>
    /// A check that cannot show a group gone — a sample no span of which can have run as long as the
    /// threshold — adds no time to its absence: a check that can, ten minutes after it, finds the group
    /// unseen for those ten minutes, not for the twenty-two since it was last seen, and keeps it.
    /// </summary>
    [Fact]
    public async Task A_sample_that_cannot_reach_the_threshold_adds_no_time_to_a_groups_absence()
    {
        _evaluator.TraceSpanLimit = 5;
        Spans(3, name: "GET /slow", durationMs: 200_000, attrs: [("http.route", "/slow")], agoMs: 300_000);
        TraceRule("slow", "{ name = \"GET /slow\" || name = \"GET /fast\" }", AlertMeasureKind.Max, 100_000,
            groupBy: [".http.route"], perGroup: true);
        await Check();
        Assert.Equal("/slow", Assert.Single(Assert.Single(_sent).Groups).Label);

        // Twelve minutes on, six fast spans started in the last 10 s: the newest five, none of which
        // can have run 100 s. /slow is not among them, which says nothing of it.
        var censored = _now.AddMinutes(12);
        Spans(6, name: "GET /fast", attrs: [("http.route", "/fast")], agoMs: -710_000);
        await _evaluator.EvaluateOnceAsync(censored);
        using (var slot = new AlertSearchSlot(null))
        {
            var rule = _store.GetById("slow")!;
            Assert.True(AlertEvaluator.SampleCannotReach(rule,
                await _evaluator.ReadAsync(rule, censored - rule.Window, censored, slot, CancellationToken.None, preview: true)));
        }

        // Ten minutes after it — 22 since /slow was seen — a whole read of an empty window: unseen for
        // ten minutes of checks that could see it, short of the 20 that make it gone.
        _sent.Clear();
        await _evaluator.EvaluateOnceAsync(censored.AddMinutes(10));
        Assert.Empty(_sent);
        Assert.Equal(AlertState.Firing, Assert.Single(State("slow").Groups!, g => g.Label == "/slow").State);

        // Twenty minutes after the censored check, it is gone.
        await _evaluator.EvaluateOnceAsync(censored.AddMinutes(20));
        var closed = Assert.Single(Assert.Single(_sent, f => f.State == AlertState.Ok).Groups);
        Assert.Equal(("/slow", $"no data since {_now:HH:mm} UTC"), (closed.Label, closed.Note));
    }

    /// <summary>
    /// The checks a store that does not answer passes a rule by add no time to a group's absence, as
    /// the time the server was down adds none: seen at 0, the span store loading from 5 to 19, an
    /// empty window read whole at 20 — one minute of checks that could see it, not twenty: kept;
    /// eleven at 30, nineteen at 38 — kept; twenty at 39 — gone, "no data since" its last sighting.
    /// Counted, the run closed it at 20, the first check after it.
    /// </summary>
    [Fact]
    public async Task Checks_a_store_that_does_not_answer_passes_a_rule_by_add_no_time_to_a_groups_absence()
    {
        var store = new Unanswering(_traces);
        var ev = NewEvaluator(traces: store, spans: _traces);
        _more.Add(ev);
        Spans(3, name: "GET /slow", durationMs: 200_000, attrs: [("http.route", "/slow")], agoMs: 300_000);
        TraceRule("slow", "{ name = \"GET /slow\" }", AlertMeasureKind.Max, 100_000, groupBy: [".http.route"], perGroup: true);
        AlertStateSnapshot Of() => ev.GetStates().Single(s => s.RuleId == "slow");

        await ev.EvaluateOnceAsync(_now);
        Assert.Equal("/slow", Assert.Single(Assert.Single(_sent).Groups).Label);
        _sent.Clear();

        store.Availability = QueryAvailability.Loading;    // each check passes the rule by
        foreach (int m in new[] { 5, 10, 15, 19 })
            await ev.EvaluateOnceAsync(_now.AddMinutes(m));
        Assert.Equal(new AlertSkip("loading", _now.AddMinutes(5)), Of().Skipped);
        store.Availability = QueryAvailability.Available;

        await ev.EvaluateOnceAsync(_now.AddMinutes(20));   // an empty window read whole: one minute
        Assert.Null(Of().Skipped);
        Assert.Empty(_sent);
        await ev.EvaluateOnceAsync(_now.AddMinutes(30));   // eleven
        await ev.EvaluateOnceAsync(_now.AddMinutes(38));   // nineteen
        Assert.Empty(_sent);
        Assert.Equal(AlertState.Firing, Assert.Single(Of().Groups!, g => g.Label == "/slow").State);

        await ev.EvaluateOnceAsync(_now.AddMinutes(39));   // twenty
        var closed = Assert.Single(Assert.Single(_sent).Groups);
        Assert.Equal(("/slow", $"no data since {_now:HH:mm} UTC"), (closed.Label, closed.Note));
    }

    [Fact]
    public async Task A_partial_read_that_decides_some_groups_and_not_others_says_how_many_it_left()
    {
        // Read whole: ten services, ten spans each — "fewer than 1 span per service" is Ok for all ten.
        for (int i = 0; i < 10; i++) Spans(10, service: $"svc-{i}", agoMs: 300_000);
        TraceRule("dead", "{ name = \"GET /pay\" }", AlertMeasureKind.Count, 1, groupBy: ["service"], perGroup: true,
            cmp: AlertComparator.LessThan);
        await Check();
        Assert.Equal(10, State("dead").GroupsTotal);
        Assert.Null(State("dead").Skipped);

        // Newer, 10 053 spans of nine of them: the read stops at the newest 10 000, and svc-9 is not
        // among them. Nine floors of at least 1 decide "not fewer than 1"; svc-9's absence is what the
        // rule watches for, and a sample cannot show it: one group of the ten has no verdict, and the
        // state says so — the rule is not checked whole while one of its groups is not.
        for (int i = 0; i < 9; i++) Spans(1_117, service: $"svc-{i}");
        await Check();
        Assert.Empty(_sent);
        Assert.Equal(new AlertSkip("partial", _now, 1), State("dead").Skipped);
        Assert.Equal(10, State("dead").GroupsTotal);
        Assert.All(State("dead").Groups!, g => Assert.Equal(AlertState.Ok, g.State));

        // Newer still, 1 200 more of svc-0: the newest 10 000 leave out svc-8 as well — two of ten now.
        Spans(1_200, service: "svc-0", agoMs: 30_000);
        await Check();
        Assert.Equal(new AlertSkip("partial", _now, 2), State("dead").Skipped);
    }

    [Fact]
    public async Task A_sample_that_holds_no_span_as_long_as_a_duration_threshold_decides_it_only_by_a_value_past_it()
    {
        // Read whole: 20 spans of 200 s on /slow — the rules on their longest span fire, but the one below.
        Spans(20, name: "GET /slow", durationMs: 200_000, attrs: [("http.route", "/slow")], agoMs: 300_000);
        // A filter on the name: the spans road, which a sample is read by — the statistics are read whole.
        const string both = "{ name = \"GET /slow\" || name = \"GET /fast\" }";
        var longest = TraceRule("long",  both, AlertMeasureKind.Max, 100_000);
        var shorter = TraceRule("short", both, AlertMeasureKind.Max, 10_000);
        TraceRule("fast",   both, AlertMeasureKind.Max, 100_000, cmp: AlertComparator.LessThan);
        TraceRule("routes", both, AlertMeasureKind.Max, 100_000, groupBy: [".http.route"], perGroup: true);
        await Check();
        Assert.Equal(["long", "routes", "short"], _sent.Select(f => f.Rule.Id).Order().ToArray());
        Assert.Equal(AlertState.Ok, State("fast").State);

        // 21 minutes on, the window holds 20 more of them — started 12 minutes on, long ended — and,
        // newer, 10 050 spans of 5 ms on /fast. The read stops at the newest 10 000, all fast: they
        // cover the window's last 1 min 10 s, and none of them can have run longer.
        var later = _now.AddMinutes(21);
        Spans(20, name: "GET /slow", durationMs: 200_000, attrs: [("http.route", "/slow")], agoMs: -12 * 60_000);
        Spans(AlertEvaluator.MaxTraceSpans + 50, name: "GET /fast", attrs: [("http.route", "/fast")], agoMs: -20 * 60_000);
        _sent.Clear();
        await _evaluator.EvaluateOnceAsync(later);

        // Under 10 s the sample decides: its longest span, 5 ms, resolves the rule. At 100 s it cannot:
        // 5 ms says nothing of the slow spans before it — no resolution, and no firing of "below
        // 100 s" either, which every span it holds is. Nor is /slow gone for not being among spans
        // that could not have been as slow: it stays firing, and /fast, short of 100 s, is no verdict.
        var resolved = Assert.Single(_sent);
        Assert.Equal(("short", AlertState.Ok), (resolved.Rule.Id, resolved.State));
        Assert.Equal("by the newest 10,000 spans of the window — its last 1 min 10 s", resolved.ReadNote);
        Assert.Equal(AlertState.Firing, State("long").State);
        Assert.Equal(AlertState.Ok, State("fast").State);
        Assert.Equal(AlertState.Firing, Assert.Single(State("routes").Groups!, g => g.Label == "/slow").State);
        foreach (var id in new[] { "long", "fast", "routes" })
            Assert.Equal(new AlertSkip("partial", later), State(id).Skipped);
        Assert.Null(State("short").Skipped);

        // The bound runs to the read. Read an hour on, the same spans could have run an hour and
        // more, and the same sample decides the same rule.
        using var slot = new AlertSearchSlot(null);
        var live = await _evaluator.ReadAsync(longest, later - longest.Window, later, slot, CancellationToken.None, preview: true);
        Assert.InRange(live.SampleLongestMs!.Value, 70_040, 70_042);
        Assert.True(AlertEvaluator.SampleCannotReach(longest, live));
        Assert.False(AlertEvaluator.SampleCannotReach(shorter, live));
        Assert.True(double.IsNaN(AlertEvaluator.RuleValue(longest, live)));
        var replayed = await _evaluator.ReadAsync(
            longest, later - longest.Window, later, slot, CancellationToken.None, preview: true, readAt: later.AddHours(1));
        Assert.Equal(live.SampleCovers, replayed.SampleCovers);
        Assert.False(AlertEvaluator.SampleCannotReach(longest, replayed));
        Assert.Equal(5, AlertEvaluator.RuleValue(longest, replayed));

        // A span that runs past the check — a client whose clock is ahead of the server's — is among
        // the newest, at 200 s: past the threshold, which fires as on a whole read.
        Spans(1, name: "GET /fast", durationMs: 200_000, attrs: [("http.route", "/fast")], agoMs: -20 * 60_000 - 10_000);
        var skewed = await _evaluator.ReadAsync(longest, later - longest.Window, later, slot, CancellationToken.None, preview: true);
        Assert.True(AlertEvaluator.SampleCannotReach(longest, skewed));
        Assert.Equal(200_000, AlertEvaluator.RuleValue(longest, skewed));
    }

    [Fact]
    public void Only_a_rule_on_span_durations_has_a_threshold_a_sample_can_fall_short_of()
    {
        // 10 000 spans in the last 40 ms: none of them can have run 40 ms or more.
        var sample = new AlertReading
        {
            Partial = true, Sampled = true, SampleLongestMs = 40, Values = [new AlertGroupValue(AlertGroup.None, 20)],
        };
        static AlertRule On(AlertMeasureKind kind, double threshold, AlertSource source = AlertSource.Trace) => new()
        {
            Id = "r", Name = "r", Source = source, Threshold = threshold,
            Measure = new AlertMeasure { Kind = kind, Property = source == AlertSource.Log ? "Elapsed" : null },
        };
        static AlertRule Legacy(TraceMetricKind metric) => new()
        {
            Id = "r", Name = "r", Source = AlertSource.Trace, TraceMetric = metric, Threshold = 50,
        };

        foreach (var kind in new[] { AlertMeasureKind.P50, AlertMeasureKind.P95, AlertMeasureKind.P99, AlertMeasureKind.Max, AlertMeasureKind.Avg })
            Assert.True(AlertEvaluator.SampleCannotReach(On(kind, 50), sample));
        Assert.True(AlertEvaluator.SampleCannotReach(On(AlertMeasureKind.P95, 40), sample));    // at the bound: no span reached it
        Assert.False(AlertEvaluator.SampleCannotReach(On(AlertMeasureKind.P95, 39), sample));   // under it: one may have
        Assert.False(AlertEvaluator.SampleCannotReach(On(AlertMeasureKind.ErrorRate, 50), sample));   // a percentage
        Assert.False(AlertEvaluator.SampleCannotReach(On(AlertMeasureKind.Count, 50), sample));
        Assert.False(AlertEvaluator.SampleCannotReach(On(AlertMeasureKind.Max, 50, AlertSource.Log), sample));
        Assert.True(AlertEvaluator.SampleCannotReach(Legacy(TraceMetricKind.AvgDurationMs), sample));
        Assert.True(AlertEvaluator.SampleCannotReach(Legacy(TraceMetricKind.P95Ms), sample));
        Assert.False(AlertEvaluator.SampleCannotReach(Legacy(TraceMetricKind.ErrorRatePct), sample));
        Assert.False(AlertEvaluator.SampleCannotReach(Legacy(TraceMetricKind.SpanCount), sample));
        // Unreadable data alone covers no time: no bound, and nothing it cannot reach.
        Assert.False(AlertEvaluator.SampleCannotReach(On(AlertMeasureKind.P95, 50), new AlertReading { Partial = true, Sampled = true }));
    }

    [Fact]
    public async Task A_history_point_reads_its_sample_up_to_the_replay_and_decides_what_a_check_then_could_not()
    {
        // Fifteen minutes back, 10 050 spans of 5 ms: the history's point ten minutes back reads its
        // window to the newest 10 000 of them, its last 5 min 10 s. A check at that point could not
        // have held a span of 10 minutes among them; the replay, 15 minutes on, could, and decides.
        Spans(AlertEvaluator.MaxTraceSpans + 50, name: "GET /x", agoMs: 15 * 60_000);
        var rule = TraceRule("ten", "{ name = \"GET /x\" }", AlertMeasureKind.Max, 600_000);
        var b = await _evaluator.BacktestAsync(rule, TimeSpan.FromHours(1));
        Assert.Equal(5, Assert.Single(b.Points, p => p.Value is not null).Value);
        Assert.Equal(0, b.Firings);
    }

    /// <summary>
    /// A HISTORY WHOSE FILTER FAILS ON AN OLDER WINDOW KEEPS THE NEWER POINTS: a pattern past its clock on a
    /// value 35 minutes back stops the replay at the fourth window — the three newer ones are its points, and
    /// where it stopped names the pattern — as a busy slot or a store that stopped answering ends it. The
    /// same fault in the newest window leaves nothing to replay: that is the history's error.
    /// </summary>
    [Fact]
    public async Task A_history_whose_filter_fails_on_an_older_window_keeps_the_newer_points_and_says_why()
    {
        const string Slow = @"(\w{0,99}){10}x";
        Spans(3);
        Spans(1, name: new string('a', 2_000), agoMs: 35 * 60_000);
        var rule = TraceRule("slow-history", "{ name =~ `" + Slow + "` }", AlertMeasureKind.Count, 1);

        var b = await _evaluator.BacktestAsync(rule, TimeSpan.FromHours(1));
        Assert.Null(b.Error);
        Assert.Equal(TimeSpan.FromMinutes(10), b.Step);
        Assert.Equal(3, b.Points.Count);
        Assert.Equal(TimeSpan.FromMinutes(30), b.Covered);
        Assert.True(b.Partial);
        Assert.StartsWith(
            AlertEvaluator.FilterFailed + $"The regular expression \"{Slow}\" ran longer than 250 ms on one value", b.PartialReason);

        Spans(1, name: new string('a', 2_000));
        var newest = await _evaluator.BacktestAsync(rule, TimeSpan.FromHours(1));
        Assert.StartsWith($"The regular expression \"{Slow}\" ran longer than 250 ms on one value", newest.Error);
        Assert.Empty(newest.Points);
        Assert.Null(newest.PartialReason);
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
        // Statistics that cannot vouch for the window send this one to its spans; that read runs out of
        // time too, and the statistics answer it after all: 4 or 5 spans is past 1 either way.
        var stats = TraceRule("stats", "{}", AlertMeasureKind.Count, 1);
        var ev = Doubted();
        ev.RuleEvaluationBudget = TimeSpan.Zero;

        await ev.EvaluateOnceAsync(_now);

        var slow = ev.GetStates().Single(s => s.RuleId == "slow");
        Assert.Equal(("budget", AlertState.Ok), (slow.Skipped?.Reason, slow.State));
        Assert.Contains(_log.Lines, l => l.Contains("slow") && l.Contains("took longer"));
        var answered = ev.GetStates().Single(s => s.RuleId == "stats");
        Assert.Equal((AlertState.Firing, (AlertSkip?)null), (answered.State, answered.Skipped));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("rule stats was not evaluated"));   // the statistics answered it
        Assert.Contains(_log.Lines, l => l.Contains("rule stats read its window from the per-service statistics"));
        Assert.Equal(AlertReadRoad.Stats, (await Read(stats, ev)).Road);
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

    /// <summary>
    /// A group of a rule split by service comes back from a restart under the id its read gives it —
    /// the service kept as it was read, and folded again — firing since the moment it was, and
    /// acknowledged: the first check after the restart has nothing to send.
    /// </summary>
    [Fact]
    public async Task A_service_group_survives_a_restart_under_its_id_firing_and_acknowledged()
    {
        Spans(6, service: "Checkout", status: SpanStatusCode.Error);
        TraceRule("restart", "{ status = error }", AlertMeasureKind.Count, 5, groupBy: ["service"], perGroup: true);
        await Check();
        var before = Assert.Single(State("restart").Groups!);
        Assert.Equal(("Checkout", AlertState.Firing), (before.Label, before.State));
        Assert.NotNull(before.FiringSince);
        Assert.True(_evaluator.Acknowledge("restart", "tester", before.Id));

        await _evaluator.DisposeAsync();
        _evaluator = NewEvaluator();
        var restored = Assert.Single(State("restart").Groups!);   // as the store kept it, before any check
        Assert.Equal((before.Id, "Checkout", AlertState.Firing, before.FiringSince, "tester"),
            (restored.Id, restored.Label, restored.State, restored.FiringSince, restored.AckedBy));

        _sent.Clear();
        await Check();
        Assert.Empty(_sent);
        var after = Assert.Single(State("restart").Groups!);
        Assert.Equal((before.Id, AlertState.Firing, before.FiringSince, "tester"), (after.Id, after.State, after.FiringSince, after.AckedBy));
    }

    /// <summary>
    /// A rule whose filter was saved before TraceQL's strings had escapes (#214) is read in other words
    /// that ask the same, and its groups were tracked under the words it had: they are its groups still —
    /// firing, under their ids, nothing sent — and the first check writes the words it has now into their
    /// rows. The rule's own row keeps its text until the rule is saved, and the groups outlive that too.
    /// </summary>
    /// <remarks>Saved before that first check, see <see cref="A_rule_saved_before_its_first_check_after_the_upgrade_keeps_its_groups"/>.</remarks>
    [Fact]
    public async Task A_group_tracked_under_a_filter_written_before_strings_had_escapes_survives_the_upgrade()
    {
        var group = await FiringUnderAFilterBeforeEscapes();

        for (int start = 0; start < 3; start++)
        {
            if (start == 2) _store.Upsert(_store.GetById("escapes")!);   // saved as it is read: its row has the words now
            await RestartReadingTheRules();
            Assert.Equal((ReadNow, WrittenBefore), (_store.GetById("escapes")!.Filter, _store.GetById("escapes")!.FilterBeforeEscapes));
            await Check();
            Assert.Empty(_sent);
            var after = Assert.Single(State("escapes").Groups!);
            Assert.Equal((group.Id, AlertState.Firing, group.FiringSince), (after.Id, after.State, after.FiringSince));
            Assert.Equal([DefinitionOf(ReadNow)], DefinitionHashes("escapes"));
        }
    }

    /// <summary>
    /// The same rule saved after the upgrade before any check of it — turned off and on, its name changed — and
    /// the server started again: its groups' rows still say the text its filter had, and they are its groups.
    /// Not when the save gave it another filter: they were tracked under another definition then, and the next
    /// check closes them, as after any edit no check saw.
    /// </summary>
    [Theory]
    [InlineData(ReadNow)]
    [InlineData("{ status = error && service = \"checkout\" }")]
    public async Task A_rule_saved_before_its_first_check_after_the_upgrade_keeps_its_groups(string saved)
    {
        var group = await FiringUnderAFilterBeforeEscapes();
        await RestartReadingTheRules();
        var rule = _store.GetById("escapes")!;
        _store.Upsert(new AlertRule
        {
            Id = rule.Id, Name = "renamed", Source = rule.Source, Filter = saved, FilterBeforeEscapes = rule.FilterBeforeEscapes, Measure = rule.Measure,
            GroupBy = rule.GroupBy, PerGroup = rule.PerGroup, Threshold = rule.Threshold, Window = rule.Window, Cooldown = rule.Cooldown,
        });
        await RestartReadingTheRules();
        Assert.Equal([DefinitionOf(WrittenBefore)], DefinitionHashes("escapes"));   // no check has been made since
        await Check();

        var after = Assert.Single(State("escapes").Groups!);
        Assert.Equal((group.Id, AlertState.Firing), (after.Id, after.State));
        Assert.Equal([DefinitionOf(saved)], DefinitionHashes("escapes"));
        if (saved == ReadNow)
        {
            Assert.Empty(_sent);
            Assert.Equal(group.FiringSince, after.FiringSince);
        }
        else Assert.Equal([AlertState.Ok, AlertState.Firing], _sent.Select(f => f.State).Order());
    }

    private const string WrittenBefore = @"{ status = error && service =~ ""Check\w+"" }", ReadNow = @"{ status = error && service =~ `Check\w+` }";

    private static string DefinitionOf(string filter) => AlertGroup.IdOf(string.Join('\u0001', "traceql", filter, "Count", "service"));

    /// <summary>The group "Checkout" of the rule "escapes", firing, as the release before strings had escapes left it.</summary>
    private async Task<AlertGroupStateSnapshot> FiringUnderAFilterBeforeEscapes()
    {
        Spans(6, service: "Checkout", status: SpanStatusCode.Error);
        TraceRule("escapes", ReadNow, AlertMeasureKind.Count, 5, groupBy: ["service"], perGroup: true);
        await Check();
        var group = Assert.Single(State("escapes").Groups!);
        Assert.Equal(("Checkout", AlertState.Firing), (group.Label, group.State));
        Assert.Equal([DefinitionOf(ReadNow)], DefinitionHashes("escapes"));
        SaveAsTheReleaseBefore("escapes", WrittenBefore, DefinitionOf(WrittenBefore));
        _sent.Clear();
        return group;
    }

    /// <summary>A trace rule's row and its groups' rows as the release before wrote them, with <paramref name="filter"/>.</summary>
    private void SaveAsTheReleaseBefore(string ruleId, string filter, string definitionHash)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, "alerts", "Ameto.db")}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT data FROM alert_rules WHERE id = $rule";
        cmd.Parameters.AddWithValue("$rule", ruleId);
        var data = System.Text.Json.Nodes.JsonNode.Parse((string)cmd.ExecuteScalar()!)!;
        data["Filter"] = filter;
        cmd.CommandText = """
            UPDATE alert_rules SET data = $data, filter_go = NULL WHERE id = $rule;
            UPDATE alert_group_state SET definition_hash = $hash WHERE rule_id = $rule;
            """;
        cmd.Parameters.AddWithValue("$data", data.ToJsonString());
        cmd.Parameters.AddWithValue("$hash", definitionHash);
        cmd.ExecuteNonQuery();
    }

    private List<string?> DefinitionHashes(string ruleId)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, "alerts", "Ameto.db")}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT definition_hash FROM alert_group_state WHERE rule_id = $rule";
        cmd.Parameters.AddWithValue("$rule", ruleId);
        using var r = cmd.ExecuteReader();
        var hashes = new List<string?>();
        while (r.Read()) hashes.Add(r.IsDBNull(0) ? null : r.GetString(0));
        return hashes;
    }

    /// <summary>
    /// A rule split by service whose filter no longer parses — saved under a build whose parser took
    /// it — keeps its groups through a restart, under the ids its read gave them, the service folded
    /// as it was: which key is the service, its keys alone say. A row whose key does not give its id
    /// is held under that id, and the log says so, once for the rule. No check reads a filter that
    /// does not parse, so both are kept until the edit that makes it parse — a new definition, which
    /// closes them, "rule changed".
    /// </summary>
    [Fact]
    public async Task A_service_group_of_a_rule_whose_filter_no_longer_parses_survives_a_restart()
    {
        Spans(6, service: "Checkout", status: SpanStatusCode.Error);
        var rule = TraceRule("broken", "{ status = error }", AlertMeasureKind.Count, 5, groupBy: ["service"], perGroup: true);
        await Check();
        var before = Assert.Single(State("broken").Groups!);
        Assert.Equal(("Checkout", AlertState.Firing), (before.Label, before.State));

        Save(WithFilter(rule, "{ status = error && }"));   // as a build whose parser took it saved it
        // A filter that no longer parses is the text the groups were tracked under, read by another
        // parser: its rows say no other definition. Here the text is changed to stand for it, so the
        // row the check wrote is made to say none — as a build before the definition hash wrote it.
        ForgetDefinitionHashes(rule.Id);
        _persist.SaveGroupStates(rule.Id,
        [
            new AlertGroupStateRow("0123456789abcdef", ["Billing"], AlertState.Firing, 9,
                PendingSince: _now, LastFiredAt: _now, EvaluatedAt: _now, FiringSince: _now, LastSeen: _now),
        ]);
        await _evaluator.DisposeAsync();
        _evaluator = NewEvaluator();

        var restored = State("broken").Groups!.ToDictionary(g => g.Id);
        Assert.Equal((before.Id, "Checkout", AlertState.Firing), (restored[before.Id].Id, restored[before.Id].Label, restored[before.Id].State));
        Assert.Equal(("Billing", AlertState.Firing), (restored["0123456789abcdef"].Label, restored["0123456789abcdef"].State));
        // One row held — Billing's: the service's row gives its id by the rule's keys alone, its filter unread.
        Assert.Single(_log.Lines, l => l.Contains("broken", StringComparison.Ordinal) && l.Contains("does not give", StringComparison.Ordinal)
                                    && l.Contains("1 group(s), 1 of them firing", StringComparison.Ordinal));

        _sent.Clear();
        await Check();   // no check of a filter that does not parse
        Assert.Empty(_sent);
        Assert.NotNull(State("broken").Error);
        Assert.Equal(2, State("broken").Groups!.Count);

        Save(WithFilter(rule, "{ status = error && kind = server }"));
        await Check();
        var closed = Assert.Single(_sent, f => f.State == AlertState.Ok).Groups;
        Assert.Equal(new (string, string?)[] { (before.Id, "rule changed"), ("0123456789abcdef", "rule changed") }.Order(),
            closed.Select(g => (g.Id, g.Note)).Order());
    }

    /// <summary>
    /// A rule's keys changed while the server was down — by service, now by route: the row of its
    /// group "Checkout" does not give its id under the keys as they are, and a restart holds it under
    /// that id, firing as it was. The rule's first check resolves it, "rule changed" — the incident a
    /// receiver holds open under that id is closed — and drops its row; the groups of the new keys
    /// open on their own.
    /// </summary>
    [Fact]
    public async Task A_group_whose_row_no_longer_gives_its_id_is_closed_by_the_first_check_after_a_restart()
    {
        Spans(6, service: "Checkout", status: SpanStatusCode.Error);
        var rule = TraceRule("rekeyed", "{ status = error }", AlertMeasureKind.Count, 5, groupBy: ["service"], perGroup: true);
        await Check();
        var before = Assert.Single(State("rekeyed").Groups!);
        Assert.Equal(("Checkout", AlertState.Firing), (before.Label, before.State));

        await _evaluator.DisposeAsync();
        Save(new AlertRule
        {
            Id = rule.Id, Name = rule.Name, Source = AlertSource.Trace, Filter = rule.Filter, Measure = rule.Measure,
            GroupBy = [".http.route"], PerGroup = true, Comparator = rule.Comparator, Threshold = rule.Threshold,
            Window = rule.Window, For = rule.For, Cooldown = rule.Cooldown,
        });
        _evaluator = NewEvaluator();
        var held = Assert.Single(State("rekeyed").Groups!);
        Assert.Equal((before.Id, "Checkout", AlertState.Firing), (held.Id, held.Label, held.State));
        Assert.Single(_log.Lines, l => l.Contains("rekeyed", StringComparison.Ordinal) && l.Contains("1 group(s), 1 of them firing", StringComparison.Ordinal));

        _sent.Clear();
        await Check();

        var closed = Assert.Single(Assert.Single(_sent, f => f.State == AlertState.Ok).Groups);
        Assert.Equal((before.Id, "Checkout", "rule changed"), (closed.Id, closed.Label, closed.Note));
        Assert.DoesNotContain(_persist.LoadGroupStates(), r => r.RuleId == rule.Id && r.Row.GroupId == before.Id);
        var opened = Assert.Single(State("rekeyed").Groups!);   // the spans have no route: one group, "(none)"
        Assert.Equal(("(none)", AlertState.Firing), (opened.Label, opened.State));
    }

    /// <summary>
    /// A trace rule the store could not read at a restart — its row damaged — with a group whose service
    /// is not written upper-case: without the rule its stored keys are not folded as its reads fold
    /// them, and the group's row does not give its id. The restart does not say that the rule's first
    /// check closes it: no check reads a rule the store does not hold, and what is said of it is that
    /// its rows are kept, with nothing sent (#203).
    /// </summary>
    [Fact]
    public async Task A_trace_rule_the_store_could_not_read_is_said_kept_and_not_closed_by_a_first_check()
    {
        Spans(6, service: "Checkout", status: SpanStatusCode.Error);
        var rule = TraceRule("unread-trace", "{ status = error }", AlertMeasureKind.Count, 5, groupBy: ["service"], perGroup: true);
        await Check();
        Assert.Equal(AlertState.Firing, Assert.Single(State("unread-trace").Groups!).State);
        var rows = GroupRows(rule.Id);

        DamageRuleRow(rule.Id);
        await RestartReadingTheRules();
        _sent.Clear();
        await Check();

        Assert.Empty(_sent);
        Assert.DoesNotContain(_log.Lines, l => l.Contains("no longer stand for a group", StringComparison.Ordinal));
        Assert.Single(_log.Lines, l => l.Contains("Alert rule unread-trace has a state on disk", StringComparison.Ordinal));
        Assert.Equal(rows, GroupRows(rule.Id));
    }

    /// <summary>
    /// A restart reads every stored rule's keys as it starts, and a key no parser takes — one stored as
    /// null — throws nothing there: the server starts, the rule's row is held under its id, and its
    /// checks say what is wrong with the rule.
    /// </summary>
    [Fact]
    public async Task A_restart_reads_a_rule_whose_keys_do_not_build_without_a_throw()
    {
        Spans(6, service: "Checkout", status: SpanStatusCode.Error);
        var rule = TraceRule("nullkey", "{ status = error }", AlertMeasureKind.Count, 5, groupBy: ["service"], perGroup: true);
        await Check();
        var before = Assert.Single(State("nullkey").Groups!);

        await _evaluator.DisposeAsync();
        Save(new AlertRule
        {
            Id = rule.Id, Name = rule.Name, Source = AlertSource.Trace, Filter = rule.Filter, Measure = rule.Measure,
            GroupBy = [null!], PerGroup = true, Comparator = rule.Comparator, Threshold = rule.Threshold,
            Window = rule.Window, For = rule.For, Cooldown = rule.Cooldown,
        });
        _evaluator = NewEvaluator();
        Assert.Equal((before.Id, AlertState.Firing), (Assert.Single(State("nullkey").Groups!).Id, Assert.Single(State("nullkey").Groups!).State));

        await Check();
        Assert.NotNull(State("nullkey").Error);
    }

    /// <summary>
    /// A trace group whose key holds a value longer than 256 characters is named by its cut key — no
    /// trace rule was split before keys were cut — and its row holds that key, which gives the id back
    /// after a restart: the group goes on, firing, with nothing to send.
    /// </summary>
    [Fact]
    public async Task A_trace_group_with_a_long_value_survives_a_restart_under_the_id_of_its_cut_key()
    {
        string route = "/pay/" + new string('x', 300);
        Spans(6, status: SpanStatusCode.Error, attrs: [("http.route", route)]);
        TraceRule("long-route", "{ status = error }", AlertMeasureKind.Count, 5, groupBy: [".http.route"], perGroup: true);
        await Check();
        var before = Assert.Single(State("long-route").Groups!);
        string cut = AlertGroup.Shorten(route)!;
        Assert.Equal((AlertGroup.IdOf(cut), AlertState.Firing, cut), (before.Id, before.State, Assert.Single(before.Key)));
        Assert.Equal(new[] { cut }, Assert.Single(_persist.LoadGroupStates(), r => r.RuleId == "long-route").Row.Key);

        await _evaluator.DisposeAsync();
        _evaluator = NewEvaluator();
        _sent.Clear();
        await Check();

        Assert.Empty(_sent);
        var after = Assert.Single(State("long-route").Groups!);
        Assert.Equal((before.Id, AlertState.Firing), (after.Id, after.State));
    }

    /// <summary>
    /// A group a read first meets without a verdict — a split dead-man's switch whose floor of 5 proves
    /// nothing of "fewer than 10" — is written all the same: a restart before a check that decides it
    /// knows the group, and goes on watching it.
    /// </summary>
    [Fact]
    public async Task A_group_first_met_without_a_verdict_is_written_and_a_restart_knows_it()
    {
        _evaluator.TraceSpanLimit = 5;
        Spans(8, attrs: [("http.route", "/pay")]);
        TraceRule("quiet", "{}", AlertMeasureKind.Count, 10, groupBy: [".http.route"], perGroup: true, cmp: AlertComparator.LessThan);
        await Check();
        var met = Assert.Single(State("quiet").Groups!);
        Assert.Equal(("/pay", AlertState.Ok, (double?)null), (met.Label, met.State, met.Value));

        await _evaluator.DisposeAsync();
        _evaluator = NewEvaluator();
        var known = Assert.Single(State("quiet").Groups!);
        Assert.Equal((met.Id, "/pay"), (known.Id, known.Label));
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
    /// span read — under one id, and named by the least of its spellings in ordinal order: the window's
    /// statistics name it so, and so does a span read that met them all.
    /// </summary>
    [Fact]
    public async Task A_service_in_two_spellings_is_one_group_under_one_name_on_either_road()
    {
        // Newest first: checkout ×2, Checkout ×2, checkout ×2 — the first spelling met either way is
        // "checkout" — and billing ×3.
        Spans(2, service: "checkout", attrs: [("tenant", "a")]);
        Spans(2, service: "Checkout", attrs: [("tenant", "a")]);
        Spans(2, service: "checkout", attrs: [("tenant", "a")]);
        Spans(3, service: "billing",  attrs: [("tenant", "a")]);
        var rule = TraceRule("by-service", "{}", AlertMeasureKind.Count, 1, groupBy: ["service"], perGroup: true);

        var stats = await Read(rule);                            // the statistics vouch for the window
        var whole = await Read(rule, Doubted());                 // they cannot: one span read takes the window
        var held  = await Read(rule, Doubted(spanLimit: 5));     // nor can a read of the newest 5: the statistics after all
        var spans = await Read(TraceRule("by-service-spans", "{ .tenant = \"a\" }", AlertMeasureKind.Count, 1, groupBy: ["service"], perGroup: true));

        Assert.Equal((AlertReadRoad.Stats, AlertReadRoad.Spans, AlertReadRoad.Stats, AlertReadRoad.Spans), (stats.Road, whole.Road, held.Road, spans.Road));
        Assert.Equal("Checkout", (await _traces.GetWindowStatsAsync(_now - rule.Window, _now)).Services.Single(s => s.SpanCount == 6).ServiceName);
        static string[] Groups(AlertReading r) => [.. r.Values.Select(v => $"{v.Group.Label}={v.Value}").Order(StringComparer.Ordinal)];
        static string[] Ids(AlertReading r) => [.. r.Values.Select(v => v.Group.Id).Order(StringComparer.Ordinal)];
        Assert.Equal(new[] { "Checkout=6", "billing=3" }, Groups(stats));
        foreach (var other in new[] { whole, held, spans })
        {
            Assert.Equal(Groups(stats), Groups(other));
            Assert.Equal(Ids(stats), Ids(other));
        }
        Assert.Equal(2, spans.GroupsFound);
    }

    /// <summary>
    /// A rule split by route and service folds the service's case and not the route's: two spellings
    /// of the service on one route are one group, and two routes told apart by case alone are two.
    /// Which part folds, the rule's keys say — the second here, not the first.
    /// </summary>
    [Fact]
    public async Task A_rule_split_by_route_and_service_folds_the_service_and_not_the_route()
    {
        Spans(3, service: "Checkout", attrs: [("http.route", "/pay")]);
        Spans(2, service: "CHECKOUT", attrs: [("http.route", "/pay")]);
        Spans(1, service: "Checkout", attrs: [("http.route", "/PAY")]);
        var rule = TraceRule("route-service", "{}", AlertMeasureKind.Count, 1, groupBy: [".http.route", "service"], perGroup: true);

        var read = await Read(rule);

        Assert.Equal(new[] { 1.0, 5.0 }, read.Values.Select(v => v.Value).Order());
        bool[] mask = [false, true];
        Assert.Equal(AlertGroup.OfTrace(["/pay", "checkout"], mask).Id, read.Values.Single(v => v.Value == 5).Group.Id);
        Assert.Equal(AlertGroup.OfTrace(["/PAY", "checkout"], mask).Id, read.Values.Single(v => v.Value == 1).Group.Id);
    }

    /// <summary>
    /// Two services told apart by the long ſ alone are two rows of the statistics — their comparison
    /// keeps ſ apart from s — and one group here, as upper-casing folds ſ to S: the statistics of both
    /// are added up, as the span read adds up its own, so the group is the same, with the same value,
    /// on either road.
    /// </summary>
    [Fact]
    public async Task A_group_the_statistics_hold_in_two_rows_is_their_sum_as_on_the_span_road()
    {
        Spans(4, service: "ſhop");
        Spans(3, service: "shop");
        var rule = TraceRule("long-s", "{}", AlertMeasureKind.Count, 1, groupBy: ["service"], perGroup: true);
        Assert.Equal(2, (await _traces.GetWindowStatsAsync(_now - rule.Window, _now)).Services.Count(s => s.SpanCount > 0));

        var stats = await Read(rule);                          // the statistics vouch for the window: their two rows
        var spans = await Read(rule, Doubted());               // they cannot: one span read takes the window
        var held  = await Read(rule, Doubted(spanLimit: 5));   // nor can a read of the newest 5: the two rows after all

        Assert.Equal((AlertReadRoad.Spans, AlertReadRoad.Stats, AlertReadRoad.Stats), (spans.Road, stats.Road, held.Road));
        var a = Assert.Single(spans.Values);
        Assert.Equal(7, a.Value);
        foreach (var b in new[] { Assert.Single(stats.Values), Assert.Single(held.Values) })
            Assert.Equal((a.Group.Id, 7.0), (b.Group.Id, b.Value));
        Assert.Equal(2, held.OutsideAtMost);   // one of each row's
    }

    /// <summary>
    /// A service's group is one group in any spelling, from one window to the next: a window that
    /// holds <c>Checkout</c> and <c>checkout</c> names it by the least, <c>Checkout</c>; the next holds
    /// <c>checkout</c> alone, and its read is the same group — firing still, with nothing to say: no new
    /// incident, and none closed.
    /// </summary>
    [Fact]
    public async Task A_service_group_is_the_same_group_when_the_window_holds_another_of_its_spellings()
    {
        Spans(2, service: "checkout");
        Spans(2, service: "Checkout", agoMs: 570_000);   // 9.5 minutes before the first check: out of the next one's window
        var rule = TraceRule("spelled", "{}", AlertMeasureKind.Count, 1, groupBy: ["service"], perGroup: true);

        await Check();
        var group = Assert.Single(Assert.Single(_sent).Groups);
        Assert.Equal(("Checkout", 4.0), (group.Label, group.Value));

        var later = _now.AddMinutes(1);
        using (var slot = new AlertSearchSlot(null))
        {
            var reading = await _evaluator.ReadAsync(rule, later - rule.Window, later, slot, CancellationToken.None, preview: true);
            Assert.False(reading.Partial);
            var only = Assert.Single(reading.Values);
            Assert.Equal(("checkout", group.Id, 2.0), (only.Group.Label, only.Group.Id, only.Value));
        }

        _sent.Clear();
        await _evaluator.EvaluateOnceAsync(later);
        Assert.Empty(_sent);
        var tracked = Assert.Single(State("spelled").Groups!);
        Assert.Equal((group.Id, "Checkout", AlertState.Firing, (double?)2), (tracked.Id, tracked.Label, tracked.State, tracked.Value));
    }

    /// <summary>
    /// A service's group is the same group, under the same name, when a check's span read runs out of
    /// the rule's budget and the statistics answer after all: they name a service by the least of its
    /// spellings in the window, as a span read that met them all does.
    /// </summary>
    [Fact]
    public async Task A_service_group_is_the_same_group_when_the_statistics_answer_for_a_span_read_out_of_time()
    {
        // Newest first: checkout ×2, Checkout ×2. Either road names the service by its least spelling, "Checkout".
        Spans(2, service: "checkout");
        Spans(2, service: "Checkout");
        var rule = TraceRule("spelled", "{}", AlertMeasureKind.Count, 1, groupBy: ["service"], perGroup: true);
        Assert.Equal("Checkout", Assert.Single((await _traces.GetWindowStatsAsync(_now - rule.Window, _now)).Services).ServiceName);
        var ev = Doubted();   // the statistics cannot vouch: its spans

        await ev.EvaluateOnceAsync(_now);
        var group = Assert.Single(Assert.Single(_sent).Groups);
        Assert.Equal("Checkout", group.Label);

        ev.RuleEvaluationBudget = TimeSpan.Zero;   // the span read runs out of time: the statistics answer
        var reading = await Read(rule, ev);
        Assert.Equal((AlertReadRoad.Stats, 1L), (reading.Road, reading.OutsideAtMost));
        var stats = Assert.Single(reading.Values);
        Assert.Equal(("Checkout", group.Id, 4.0), (stats.Group.Label, stats.Group.Id, stats.Value));   // 3 or 4 spans: past 1 either way

        _sent.Clear();
        await ev.EvaluateOnceAsync(_now);
        Assert.Empty(_sent);
        var state   = ev.GetStates().Single(s => s.RuleId == "spelled");
        var tracked = Assert.Single(state.Groups!);
        Assert.Equal((group.Id, "Checkout", AlertState.Firing), (tracked.Id, tracked.Label, tracked.State));
        Assert.Null(state.Skipped);
    }

    /// <summary>
    /// A rule whose window outgrows its span read keeps its groups: past the limit it reads the
    /// statistics, which name a service by the least of its spellings in the window — <c>Checkout</c>,
    /// though the newest two spans hold only <c>checkout</c> — under the id the whole read gave it, so
    /// the group a check on the spans tracked goes on.
    /// </summary>
    [Fact]
    public async Task A_rule_whose_window_outgrows_its_span_read_keeps_its_service_groups()
    {
        // The data of A_service_in_two_spellings_is_one_group_under_one_name_on_either_road.
        Spans(2, service: "checkout", attrs: [("tenant", "a")]);
        Spans(2, service: "Checkout", attrs: [("tenant", "a")]);
        Spans(2, service: "checkout", attrs: [("tenant", "a")]);
        Spans(3, service: "billing",  attrs: [("tenant", "a")]);
        var rule = TraceRule("by-service", "{}", AlertMeasureKind.Count, 1, groupBy: ["service"], perGroup: true);
        var ev = Doubted();   // the statistics cannot vouch: its spans, one read the whole window

        await ev.EvaluateOnceAsync(_now);
        var ids = ev.GetStates().Single(s => s.RuleId == "by-service").Groups!.ToDictionary(g => g.Label, g => g.Id);
        Assert.Equal(new[] { "Checkout", "billing" }, ids.Keys.Order(StringComparer.Ordinal).ToArray());

        ev.TraceSpanLimit = 2;   // the newest two spans: "checkout" alone — the statistics after all
        var reading = await Read(rule, ev);
        Assert.Equal(AlertReadRoad.Stats, reading.Road);
        Assert.Equal(new[] { "Checkout=6", "billing=3" },
            reading.Values.Select(v => $"{v.Group.Label}={v.Value}").Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(ids["Checkout"], reading.Values.Single(v => v.Group.Label == "Checkout").Group.Id);
        Assert.Equal(ids["billing"],  reading.Values.Single(v => v.Group.Label == "billing").Group.Id);

        _sent.Clear();
        await ev.EvaluateOnceAsync(_now);
        Assert.Empty(_sent);   // the same two groups, firing still
        var after = ev.GetStates().Single(s => s.RuleId == "by-service").Groups!;
        Assert.Equal(ids.Values.Order(StringComparer.Ordinal).ToArray(), after.Select(g => g.Id).Order(StringComparer.Ordinal).ToArray());
        Assert.All(after, g => Assert.Equal(AlertState.Firing, g.State));
    }

    // ── What the statistics vouch for ──────────────────────────────────────────

    /// <summary>
    /// A rule that changes roads from one check to the next — the statistics, its spans when they
    /// cannot vouch for the window, the statistics again past its span limit — reads one value, so
    /// its state holds and nothing is sent: the road is not news. No span is read while the
    /// statistics vouch for the window.
    /// </summary>
    [Fact]
    public async Task A_rule_that_changes_roads_between_checks_keeps_its_state_and_sends_nothing()
    {
        Spans(6, service: "checkout", status: SpanStatusCode.Error);
        Spans(4, service: "checkout");
        var doubting = new DoubtingTraceStats(_traces) { Off = true };
        var store    = new SegmentFaults(_traces, _now);   // meets nothing: it counts the span reads
        var ev       = NewEvaluator(traces: doubting, spans: store);
        _more.Add(ev);
        TraceRule("rate",  "{ service = \"checkout\" }", AlertMeasureKind.ErrorRate, 50);
        TraceRule("split", "{}", AlertMeasureKind.Count, 5, groupBy: ["service"], perGroup: true);
        LegacyRule("legacy", "checkout", TraceMetricKind.SpanCount, 8);

        await ev.EvaluateOnceAsync(_now);   // the statistics vouch: no span is read
        Assert.Equal(0, store.Reads);
        Assert.Equal(["legacy", "rate", "split"], _sent.Select(f => f.Rule.Id).Order().ToArray());
        Assert.All(_sent, f => Assert.Null(f.ReadNote));
        _sent.Clear();

        doubting.Off = false;               // they cannot: one span read each, the whole window
        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(3, store.Reads);
        ev.TraceSpanLimit = 5;              // nor can a read of the newest 5: the statistics after all, up to one
        await ev.EvaluateOnceAsync(_now);   // span outside — 60 % is past 50 % without it, 10 spans past 5 and 8
        Assert.Equal(6, store.Reads);

        Assert.Empty(_sent);
        foreach (var id in new[] { "legacy", "rate", "split" })
        {
            var state = ev.GetStates().Single(s => s.RuleId == id);
            Assert.Equal((id, AlertState.Firing, (AlertSkip?)null), (state.RuleId, state.State, state.Skipped));
        }
    }

    /// <summary>
    /// Statistics that could not place every span they counted — here up to 4 of a service's 100 —
    /// decide a value only where the threshold lies outside what those spans allow: a count between
    /// 96 and 100, an error rate between 26/96 and 30/96. Within, the rule has no verdict: it keeps its
    /// state, said as skipped for a partial read. The notification, the preview and the log — once a
    /// minute per rule, by the evaluator's clock — say how many spans may lie outside the window.
    /// </summary>
    [Fact]
    public async Task A_statistics_reading_that_cannot_place_every_span_decides_only_outside_its_bounds_and_says_so()
    {
        var time = new ManualTimeProvider();
        var ev = NewEvaluator(
            traces: new StatsAlone([new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 100, ErrorCount = 30, OutsideAtMost = 4 }]),
            time: time);
        _more.Add(ev);
        var many  = TraceRule("many",  "{ service = \"checkout\" }", AlertMeasureKind.Count, 96);       // at least 96 either way
        var near  = TraceRule("near",  "{ service = \"checkout\" }", AlertMeasureKind.Count, 97);       // within
        var rate  = TraceRule("rate",  "{ service = \"checkout\" }", AlertMeasureKind.ErrorRate, 31.5); // short of it either way
        var close = TraceRule("close", "{ service = \"checkout\" }", AlertMeasureKind.ErrorRate, 31);   // within: 30/96 is past it
        var dip   = TraceRule("dip",   "{ service = \"checkout\" }", AlertMeasureKind.ErrorRate, 28);   // within: 26/96 is short of it
        var edge  = TraceRule("edge",  "{ service = \"checkout\" }", AlertMeasureKind.ErrorRate, 27.5); // within: 26/96 is short of it, not 27/97
        const string note = "up to 4 of the spans counted may have started outside the window";

        foreach (var (rule, value) in new[] { (many, 100.0), (near, double.NaN), (rate, 30.0), (close, double.NaN), (dip, double.NaN), (edge, double.NaN) })
        {
            var reading = await Read(rule, ev);
            Assert.Equal((rule.Id, AlertReadRoad.Stats, false, 4L, note), (rule.Id, reading.Road, reading.Partial, reading.OutsideAtMost, reading.ReadNote));
            Assert.Equal(value, ValueOf(rule, reading), 9);
        }
        Assert.DoesNotContain(_log.Lines, l => l.Contains("per-service statistics", StringComparison.Ordinal));   // a preview says it in its answer

        await ev.EvaluateOnceAsync(_now);
        await ev.EvaluateOnceAsync(_now);

        var fired = Assert.Single(_sent);
        Assert.Equal(("many", 100.0, note), (fired.Rule.Id, fired.Value, fired.ReadNote));
        Assert.Null(ev.GetStates().Single(s => s.RuleId == "rate").Skipped);   // decided: short of 31.5 %
        foreach (var id in new[] { "near", "close", "dip", "edge" })
        {
            var state = ev.GetStates().Single(s => s.RuleId == id);
            Assert.Equal((id, AlertState.Ok, "partial"), (state.RuleId, state.State, state.Skipped?.Reason));
        }
        string[] all = ["many", "near", "rate", "close", "dip", "edge"];
        int Said(string id) => _log.Lines.Count(l => l.Contains($"Alert rule {id} read its window from the per-service statistics — {note}.", StringComparison.Ordinal));
        Assert.Equal(all.Select(id => (id, 1)), all.Select(id => (id, Said(id))));
        // A minute on by the evaluator's clock, each says it again.
        time.Advance(TimeSpan.FromMinutes(1));
        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(all.Select(id => (id, 2)), all.Select(id => (id, Said(id))));
    }

    /// <summary>
    /// A percentile or max read from statistics that could not place every span they counted lies
    /// between what removing those spans can make of it — a percentile to the edges of its histogram
    /// buckets. Here 90 spans of 1 to 5 ms and 10 of 250 to 500 ms, the longest 320 ms, up to 4 of
    /// them outside: a p95 between 250 and 500 ms, a max between 250 and 320, a p50 between 1 and 5.
    /// Up to 10 outside, the 90th shortest — the last short one — may be the longest left, and the p95
    /// one of the short ones: a p95 and a max from 1 ms up.
    /// </summary>
    [Fact]
    public async Task A_percentile_or_max_from_statistics_that_cannot_place_every_span_is_decided_outside_its_buckets_edges()
    {
        var buckets = new uint[HistogramBuckets.Count];
        buckets[HistogramBuckets.IndexOf(4_000_000)]   = 90;
        buckets[HistogramBuckets.IndexOf(300_000_000)] = 10;
        var ev = NewEvaluator(traces: new StatsAlone([new ServiceSegmentStats
        {
            ServiceName = "checkout", SpanCount = 100, MinDurationNanos = 4_000_000, MaxDurationNanos = 320_000_000,
            Buckets = buckets, OutsideAtMost = 4,
        }]));
        _more.Add(ev);
        double p95 = HistogramBuckets.Percentile(buckets, 0.95, 4_000_000, 320_000_000), p50 = HistogramBuckets.Percentile(buckets, 0.50, 4_000_000, 320_000_000);
        foreach (var (kind, threshold, value) in new (AlertMeasureKind, double, double)[]
                 {
                     (AlertMeasureKind.P95, 200, p95), (AlertMeasureKind.P95, 250, p95), (AlertMeasureKind.P95, 300, double.NaN), (AlertMeasureKind.P95, 321, p95),
                     (AlertMeasureKind.Max, 250, 320), (AlertMeasureKind.Max, 300, double.NaN), (AlertMeasureKind.Max, 321, 320),
                     (AlertMeasureKind.P50, 4,   p50), (AlertMeasureKind.P50, 4.5, double.NaN), (AlertMeasureKind.P50, 5.1, p50),
                 })
        {
            var rule = TraceRule($"{kind}-{threshold}", "{}", kind, threshold);
            Assert.Equal((rule.Id, Math.Round(value, 9)), (rule.Id, Math.Round(ValueOf(rule, await Read(rule, ev)), 9)));
        }

        var wider = NewEvaluator(traces: new StatsAlone([new ServiceSegmentStats
        {
            ServiceName = "checkout", SpanCount = 100, MinDurationNanos = 4_000_000, MaxDurationNanos = 320_000_000,
            Buckets = buckets, OutsideAtMost = 10,
        }]));
        _more.Add(wider);
        foreach (var kind in new[] { AlertMeasureKind.P95, AlertMeasureKind.Max })
        {
            var rule = TraceRule($"wide-{kind}", "{}", kind, 200);
            Assert.Equal((rule.Id, double.NaN), (rule.Id, ValueOf(rule, await Read(rule, wider))));
        }

        // 95 short spans and 5 long, up to 1 outside: the p95 of 100 is the 95th shortest, the last
        // short one; of 99 it is the 95th too — the first long one, if the one outside is short. A p95
        // of 4 to 5 ms or of 250 to 320: no verdict at 200.
        var edges = new uint[HistogramBuckets.Count];
        edges[HistogramBuckets.IndexOf(4_000_000)]   = 95;
        edges[HistogramBuckets.IndexOf(300_000_000)] = 5;
        var ranked = NewEvaluator(traces: new StatsAlone([new ServiceSegmentStats
        {
            ServiceName = "checkout", SpanCount = 100, MinDurationNanos = 4_000_000, MaxDurationNanos = 320_000_000,
            Buckets = edges, OutsideAtMost = 1,
        }]));
        _more.Add(ranked);
        var rank = TraceRule("rank", "{}", AlertMeasureKind.P95, 200);
        Assert.Equal(double.NaN, ValueOf(rank, await Read(rank, ranked)));
    }

    /// <summary>
    /// THE LAST BUCKET'S BOUND IS THE LONGEST SPAN, not twice the shortest one counted: of a span of 31
    /// minutes and one of a day, the first may be the one outside, and the p50 of what is left is a day.
    /// Reverted (the bucket's own edge): a p50 of at most 62 minutes, and "not past two hours" is said of
    /// a window whose p50 may be a day.
    /// </summary>
    [Fact]
    public async Task In_the_last_bucket_a_percentile_is_decided_past_the_longest_span_alone()
    {
        const long Minute = 60_000_000_000;
        var buckets = new uint[HistogramBuckets.Count];
        buckets[^1] = 2;
        var ev = NewEvaluator(traces: new StatsAlone([new ServiceSegmentStats
        {
            ServiceName = "checkout", SpanCount = 2, MinDurationNanos = 31 * Minute, MaxDurationNanos = 24 * 60 * Minute,
            Buckets = buckets, OutsideAtMost = 1,
        }]));
        _more.Add(ev);
        double p50 = HistogramBuckets.Percentile(buckets, 0.50, 31 * Minute, 24 * 60 * Minute);
        foreach (var (minutes, value) in new[] { (30, p50), (120, double.NaN), (24 * 60 + 1, p50) })
        {
            var rule = TraceRule($"day-{minutes}", "{}", AlertMeasureKind.P50, minutes * 60_000.0);
            Assert.Equal((rule.Id, value), (rule.Id, ValueOf(rule, await Read(rule, ev))));
        }
    }

    /// <summary>
    /// A service whose every counted span may have started outside the window may have none in it:
    /// its value is decided only where a window that holds none of its spans would be decided alike —
    /// a count of none for a rule of no groups; for a group of a count, 0 if the rule tracks it and no
    /// group, not past the threshold, if it does not; and never for another measure, which such a
    /// window has no value of, for a group as for a rule of none.
    /// </summary>
    [Fact]
    public async Task A_service_that_may_have_no_span_in_the_window_is_decided_only_where_none_would_be_decided_alike()
    {
        var ev = NewEvaluator(traces: new StatsAlone(
        [
            new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 50, ErrorCount = 5 },
            new ServiceSegmentStats { ServiceName = "billing",  SpanCount = 3,  ErrorCount = 3, OutsideAtMost = 3 },
        ]));
        _more.Add(ev);
        foreach (var (rule, value) in new[]
                 {
                     // 1 to 3 spans, or none: "at least 1" is not what none is.
                     (TraceRule("some", "{ service = \"billing\" }", AlertMeasureKind.Count, 1), double.NaN),
                     // Below 5 with them or without: 3.
                     (TraceRule("few",  "{ service = \"billing\" }", AlertMeasureKind.Count, 5, cmp: AlertComparator.LessThan), 3.0),
                     // No span, no error rate.
                     (TraceRule("rate", "{ service = \"billing\" }", AlertMeasureKind.ErrorRate, 50), double.NaN),
                 })
            Assert.Equal((rule.Id, value), (rule.Id, ValueOf(rule, await Read(rule, ev))));

        // Split by service: billing is past "fewer than 5" if it is there at all, and at 0 as the group
        // the rule tracks if it is not — no verdict, for a group not tracked is not past it — and short of
        // "at least 10" either way. It is past "at least 1" if it is there, not if it is not; and short of
        // "fewer than 1" if it is there, past it at 0 if it is not: no verdict either.
        var low  = TraceRule("low",  "{}", AlertMeasureKind.Count, 5,  groupBy: ["service"], perGroup: true, cmp: AlertComparator.LessThan);
        var high = TraceRule("high", "{}", AlertMeasureKind.Count, 10, groupBy: ["service"], perGroup: true);
        var any  = TraceRule("any",  "{}", AlertMeasureKind.Count, 1,  groupBy: ["service"], perGroup: true);
        var lone = TraceRule("lone", "{}", AlertMeasureKind.Count, 1,  groupBy: ["service"], perGroup: true, cmp: AlertComparator.LessThan);
        foreach (var (rule, value) in new[] { (low, double.NaN), (high, 3.0), (any, double.NaN), (lone, double.NaN) })
            Assert.Equal((rule.Id, value), (rule.Id, (await Read(rule, ev)).Values.Single(v => v.Group.Label == "billing").Value));
        // A rule saved before measures reads an empty window as 0: 0 to 3 spans, short of 5 either way.
        var old = LegacyRule("old", "billing", TraceMetricKind.SpanCount, 5);
        Assert.Equal(3, ValueOf(old, await Read(old, ev)));

        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(new[] { "any", "few", "high" }, _sent.Select(f => f.Rule.Id).Order().ToArray());
        foreach (var id in new[] { "any", "high" })
            Assert.Equal((id, "checkout"), (id, Assert.Single(_sent.Single(f => f.Rule.Id == id).Groups).Label));
        foreach (var id in new[] { "low", "any", "lone" })
            Assert.Equal((id, new AlertSkip("partial", _now, 1)), (id, ev.GetStates().Single(s => s.RuleId == id).Skipped));
        Assert.Null(ev.GetStates().Single(s => s.RuleId == "high").Skipped);
        foreach (var id in new[] { "some", "rate" })
            Assert.Equal(new AlertSkip("partial", _now), ev.GetStates().Single(s => s.RuleId == id).Skipped);

        // A service with no error among its spans, every one of which may have started outside the window:
        // its error rate is 0 if it is there and none if it is not — and a read that holds none of a
        // group's spans keeps the group's state, as a rule of no groups keeps its own: no verdict, split
        // by service under "at least 50 %" as alone under "below 50 %".
        var calm = NewEvaluator(traces: new StatsAlone([new ServiceSegmentStats { ServiceName = "audit", SpanCount = 3, OutsideAtMost = 3 }]));
        _more.Add(calm);
        var quiet = TraceRule("quiet", "{}", AlertMeasureKind.ErrorRate, 50, groupBy: ["service"], perGroup: true);
        var hush  = TraceRule("hush",  "{ service = \"audit\" }", AlertMeasureKind.ErrorRate, 50, cmp: AlertComparator.LessThan);
        Assert.Equal(double.NaN, Assert.Single((await Read(quiet, calm)).Values).Value);
        Assert.Equal(double.NaN, ValueOf(hush, await Read(hush, calm)));
    }

    /// <summary>
    /// A service gone quiet, split by service under "fewer than 1": its group fires once the window
    /// holds none of its spans, at 0 — and stays firing while the statistics count spans of it every one
    /// of which may have started outside the window, for the window may still hold none. No verdict,
    /// said as skipped for a partial read; no "resolved" until a read places a span of it in the window.
    /// </summary>
    [Fact]
    public async Task A_quiet_service_that_fired_stays_firing_while_the_statistics_cannot_place_its_spans_in_the_window()
    {
        var stats = new StatsAlone(
        [
            new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 50 },
            new ServiceSegmentStats { ServiceName = "billing",  SpanCount = 5 },
        ]);
        var ev = NewEvaluator(traces: stats);
        _more.Add(ev);
        TraceRule("silent", "{}", AlertMeasureKind.Count, 1, groupBy: ["service"], perGroup: true, cmp: AlertComparator.LessThan);
        await ev.EvaluateOnceAsync(_now);
        Assert.Empty(_sent);

        stats.Rows = [new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 50 }];
        await ev.EvaluateOnceAsync(_now.AddMinutes(1));
        var fired = Assert.Single(_sent);
        Assert.Equal((AlertState.Firing, "billing", 0.0), (fired.State, Assert.Single(fired.Groups).Label, fired.Groups[0].Value));

        // Three of its spans come in late, stamped before the window, in a block that reaches into it.
        _sent.Clear();
        stats.Rows =
        [
            new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 50 },
            new ServiceSegmentStats { ServiceName = "billing",  SpanCount = 3, OutsideAtMost = 3 },
        ];
        await ev.EvaluateOnceAsync(_now.AddMinutes(2));
        Assert.Empty(_sent);
        var state = ev.GetStates().Single(s => s.RuleId == "silent");
        Assert.Equal(new AlertSkip("partial", _now.AddMinutes(2), 1), state.Skipped);
        Assert.Equal(AlertState.Firing, state.Groups!.Single(g => g.Label == "billing").State);

        // A read that places one of its spans in the window resolves it.
        stats.Rows =
        [
            new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 50 },
            new ServiceSegmentStats { ServiceName = "billing",  SpanCount = 3, OutsideAtMost = 2 },
        ];
        await ev.EvaluateOnceAsync(_now.AddMinutes(3));
        var resolved = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, "billing"), (resolved.State, Assert.Single(resolved.Groups).Label));
    }

    /// <summary>
    /// A rule by its worst group under "fewer than 1" — no span of any service in the window — that
    /// fired over a window that held none does not resolve on statistics whose every group may have no
    /// span in the window: it may still hold none. A read that surely places a group in it resolves the
    /// rule, though every span of another may have started outside it: that one is no group then.
    /// </summary>
    [Fact]
    public async Task A_rule_by_its_worst_group_under_fewer_than_one_resolves_only_on_a_group_surely_in_the_window()
    {
        var stats = new StatsAlone([]);
        var ev = NewEvaluator(traces: stats);
        _more.Add(ev);
        TraceRule("none", "{}", AlertMeasureKind.Count, 1, groupBy: ["service"], cmp: AlertComparator.LessThan);
        await ev.EvaluateOnceAsync(_now);
        var fired = Assert.Single(_sent);
        Assert.Equal((AlertState.Firing, 0.0), (fired.State, fired.Value));

        _sent.Clear();
        stats.Rows =
        [
            new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 2, OutsideAtMost = 2 },
            new ServiceSegmentStats { ServiceName = "billing",  SpanCount = 3, OutsideAtMost = 3 },
        ];
        await ev.EvaluateOnceAsync(_now.AddMinutes(1));
        Assert.Empty(_sent);
        var state = ev.GetStates().Single(s => s.RuleId == "none");
        Assert.Equal((AlertState.Firing, new AlertSkip("partial", _now.AddMinutes(1))), (state.State, state.Skipped));

        stats.Rows =
        [
            new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 2 },
            new ServiceSegmentStats { ServiceName = "billing",  SpanCount = 3, OutsideAtMost = 3 },
        ];
        await ev.EvaluateOnceAsync(_now.AddMinutes(2));
        var resolved = Assert.Single(_sent);
        Assert.Equal((AlertState.Ok, 2.0), (resolved.State, resolved.Value));
    }

    /// <summary>
    /// A rule by its worst group, of a measure — p95 above 500 ms by service. With no service surely in
    /// the window, it may hold none: no value, no verdict. With one surely there, a service whose every
    /// span may have started outside the window is no group if it is missing, and changes the worst only
    /// where it is past the threshold: the rule is decided where it is not, and undecided where it is.
    /// </summary>
    [Fact]
    public async Task A_rule_by_its_worst_group_is_decided_by_the_groups_surely_in_the_window()
    {
        var stats = new StatsAlone([Timed("checkout", 4, 800)]);
        var ev = NewEvaluator(traces: stats);
        _more.Add(ev);
        TraceRule("slow", "{}", AlertMeasureKind.P95, 500, groupBy: ["service"], cmp: AlertComparator.GreaterThan);
        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(AlertState.Firing, Assert.Single(_sent).State);

        // billing's spans alone, every one perhaps outside the window: it may hold none.
        _sent.Clear();
        stats.Rows = [Timed("billing", 3, 2, outside: 3)];
        await ev.EvaluateOnceAsync(_now.AddMinutes(1));
        Assert.Empty(_sent);
        var state = ev.GetStates().Single(s => s.RuleId == "slow");
        Assert.Equal((AlertState.Firing, new AlertSkip("partial", _now.AddMinutes(1))), (state.State, state.Skipped));

        // checkout surely there, at 100 ms: whether billing is or not, the worst is short of 500 ms.
        stats.Rows = [Timed("checkout", 4, 100), Timed("billing", 3, 2, outside: 3)];
        await ev.EvaluateOnceAsync(_now.AddMinutes(2));
        Assert.Equal(AlertState.Ok, Assert.Single(_sent).State);

        // billing's spans at 2 s: past 500 ms if it is there — no verdict while it may be.
        _sent.Clear();
        stats.Rows = [Timed("checkout", 4, 100), Timed("billing", 3, 2_000, outside: 3)];
        await ev.EvaluateOnceAsync(_now.AddMinutes(3));
        Assert.Empty(_sent);
        state = ev.GetStates().Single(s => s.RuleId == "slow");
        Assert.Equal((AlertState.Ok, new AlertSkip("partial", _now.AddMinutes(3))), (state.State, state.Skipped));
    }

    /// <summary>
    /// A count from statistics that could not read part of the window is a floor, and never below what
    /// the span read that sent the rule to them counted: each span it counted started in the window, of
    /// a group the statistics may not hold at all. Here they count 11 of checkout's spans, up to 10 of
    /// them perhaps outside the window, and none of billing's; the span read, stopped at 10, counted 6
    /// of checkout's and 4 of billing's — of checkout's alone, for a rule of checkout, 10.
    /// </summary>
    [Fact]
    public async Task A_count_from_statistics_that_missed_part_of_the_window_is_never_below_what_the_span_read_counted()
    {
        Spans(6, service: "checkout", agoMs: 30_000);
        Spans(4, service: "billing",  agoMs: 40_000);
        Spans(5, service: "checkout", agoMs: 300_000);   // older than the newest ten
        var ev = NewEvaluator(
            traces: new StatsAlone([new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 11, OutsideAtMost = 10 }], unreadable: true),
            spans: _traces);
        _more.Add(ev);
        ev.TraceSpanLimit = 10;
        var busy = TraceRule("busy", "{}", AlertMeasureKind.Count, 4, groupBy: ["service"], perGroup: true);
        var all  = TraceRule("all",  "{}", AlertMeasureKind.Count, 10);
        var mine = TraceRule("mine", "{ service = \"checkout\" }", AlertMeasureKind.Count, 10);
        var old  = LegacyRule("old", "checkout", TraceMetricKind.SpanCount, 10);

        var split = await Read(busy, ev);
        Assert.Equal((AlertReadRoad.Stats, true), (split.Road, split.Partial));
        Assert.Equal(new[] { ("billing", 4.0), ("checkout", 6.0) }, split.Values.Select(v => (v.Group.Label, v.Value)).OrderBy(v => v.Label));
        foreach (var rule in new[] { all, mine, old })
        {
            var reading = await Read(rule, ev);
            Assert.Equal((rule.Id, AlertReadRoad.Stats, 10.0), (rule.Id, reading.Road, ValueOf(rule, reading)));
        }

        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(new[] { "all", "busy", "mine", "old" }, _sent.Select(f => f.Rule.Id).Order().ToArray());
        Assert.Equal(new[] { "billing", "checkout" }, _sent.Single(f => f.Rule.Id == "busy").Groups.Select(g => g.Label).Order());
    }

    /// <summary>
    /// A group of a measure that statistics which could not read part of the window do not hold, met by
    /// the span read that sent the rule to them: it is in the window, so it is in the reading — with no
    /// value, its state kept, seen — and is not gone for its absence from the statistics, however long
    /// they miss it. Here a failing service fires on statistics read whole; then, check after check for
    /// half an hour, they cannot read the part its spans are in, and the span read stops at 5 of them.
    /// </summary>
    [Fact]
    public async Task A_group_the_span_read_met_stays_in_a_reading_of_statistics_that_could_not_read_its_spans()
    {
        var start = _now.AddMinutes(-30);
        ServiceSegmentStats[] rows = [new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 50 }];
        var stats = new StatsByRead(read => read == 1
            ? ([.. rows, new ServiceSegmentStats { ServiceName = "billing", SpanCount = 6, ErrorCount = 6 }], false)
            : (rows, true));
        var ev = NewEvaluator(traces: stats, spans: _traces);
        _more.Add(ev);
        ev.TraceSpanLimit = 5;
        TraceRule("failing", "{}", AlertMeasureKind.ErrorRate, 50, groupBy: ["service"], perGroup: true);
        // Six failing spans of billing in each minute: the newest of every window a check reads.
        for (int minute = 0; minute <= 30; minute++)
            Spans(6, service: "billing", status: SpanStatusCode.Error, agoMs: (30 - minute) * 60_000L + 30_000);

        await ev.EvaluateOnceAsync(start);
        var fired = Assert.Single(_sent);
        Assert.Equal((AlertState.Firing, "billing"), (fired.State, Assert.Single(fired.Groups).Label));

        _sent.Clear();
        for (int minute = 5; minute <= 30; minute += 5)
            await ev.EvaluateOnceAsync(start.AddMinutes(minute));
        Assert.Empty(_sent);
        var billing = Assert.Single(ev.GetStates().Single(s => s.RuleId == "failing").Groups!, g => g.Label == "billing");
        Assert.Equal((AlertState.Firing, (DateTimeOffset?)_now), (billing.State, billing.LastSeen));
    }

    /// <summary>
    /// Statistics read whole are the window as they read it. A group they do not hold, met by the span
    /// read that sent the rule to them — a span of another service they could not place did — is of
    /// spans stored since, and is left out. Here billing's spans stand for spans stored between the two
    /// reads: a rule split by service under "fewer than 1" neither holds billing nor fires for it at 0.
    /// </summary>
    [Fact]
    public async Task Statistics_read_whole_leave_out_a_group_of_spans_stored_after_them()
    {
        Spans(6, service: "billing", agoMs: 30_000);
        var ev = NewEvaluator(
            traces: new StatsAlone([new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 50, OutsideAtMost = 1 }]),
            spans: _traces);
        _more.Add(ev);
        ev.TraceSpanLimit = 5;
        var lone = TraceRule("lone", "{}", AlertMeasureKind.Count, 1, groupBy: ["service"], perGroup: true, cmp: AlertComparator.LessThan);

        var reading = await Read(lone, ev);
        Assert.Equal((AlertReadRoad.Stats, false), (reading.Road, reading.Partial));
        Assert.Equal(new[] { ("checkout", 50.0) }, reading.Values.Select(v => (v.Group.Label, v.Value)));
        await ev.EvaluateOnceAsync(_now);
        Assert.Empty(_sent);
    }

    /// <summary>
    /// A group the statistics hold, every span of which may have started outside the window, is not
    /// seen by the check: its last sighting stays, and no time is added to its absence. Here billing,
    /// past 500 ms, fires; for ten minutes the statistics count its spans only perhaps in the window;
    /// then they hold none of it, and it resolves once checks that could see it gone have missed it for
    /// twenty minutes — last seen by the check that surely saw it. A service first met so, audit, has
    /// no sighting at all.
    /// </summary>
    [Fact]
    public async Task A_group_the_window_may_hold_none_of_keeps_its_last_sighting_and_adds_nothing_to_its_absence()
    {
        var start = _now.AddMinutes(-30);
        var stats = new StatsAlone([Timed("billing", 4, 800)]);
        var ev = NewEvaluator(traces: stats);
        _more.Add(ev);
        TraceRule("slow", "{}", AlertMeasureKind.P95, 500, groupBy: ["service"], perGroup: true, cmp: AlertComparator.GreaterThan);
        await ev.EvaluateOnceAsync(start);
        Assert.Equal(AlertState.Firing, Assert.Single(_sent).State);

        _sent.Clear();
        stats.Rows = [Timed("billing", 3, 800, outside: 3), Timed("audit", 3, 2, outside: 3)];
        foreach (var minutes in new[] { 5, 10 })
        {
            await ev.EvaluateOnceAsync(start.AddMinutes(minutes));
            var groups = ev.GetStates().Single(s => s.RuleId == "slow").Groups!;
            var billing = groups.Single(g => g.Label == "billing");
            Assert.Equal((minutes, AlertState.Firing, (DateTimeOffset?)start), (minutes, billing.State, billing.LastSeen));
            Assert.Null(groups.Single(g => g.Label == "audit").LastSeen);
        }

        // A whole read that holds none of it: ten minutes of checks that could see it gone are not the
        // twenty that make it so...
        stats.Rows = [];
        foreach (var minutes in new[] { 15, 25 })
            await ev.EvaluateOnceAsync(start.AddMinutes(minutes));
        Assert.Empty(_sent);
        // ...twenty are, and it was last seen by the check that surely saw it.
        await ev.EvaluateOnceAsync(start.AddMinutes(30));
        var closed = Assert.Single(Assert.Single(_sent, f => f.State == AlertState.Ok).Groups);
        Assert.Equal(("billing", $"no data since {start:HH:mm} UTC"), (closed.Label, closed.Note));
    }

    /// <summary>
    /// The spans the span read that sent a rule to the statistics placed in the window are a floor under
    /// a count of statistics read whole too, and show its group in the window, whatever the measure — but
    /// never lift a count above the statistics' own: a span read made after them may count spans stored
    /// since. Here the statistics count 10 of checkout's spans and 3 of billing's, every one perhaps
    /// outside the window; the span read, stopped at 5, placed 5 of checkout's in it.
    /// </summary>
    [Fact]
    public async Task Spans_a_span_read_placed_in_the_window_bound_statistics_read_whole_too()
    {
        Spans(6, service: "checkout", agoMs: 30_000);
        var stats = new StatsAlone([Timed("checkout", 10, 5, outside: 10), Timed("billing", 3, 5, outside: 3)]);
        var ev = NewEvaluator(traces: stats, spans: _traces);
        _more.Add(ev);
        ev.TraceSpanLimit = 5;
        var busy  = TraceRule("busy",  "{ service = \"checkout\" }", AlertMeasureKind.Count, 5);
        var old   = LegacyRule("old", "checkout", TraceMetricKind.SpanCount, 5);
        var split = TraceRule("split", "{}", AlertMeasureKind.Count, 5, groupBy: ["service"], perGroup: true);
        var slow  = TraceRule("slow",  "{}", AlertMeasureKind.P95, 500, groupBy: ["service"], perGroup: true);

        // At least 5 in the window, at most 10: past "at least 5" either way.
        foreach (var rule in new[] { busy, old })
        {
            var reading = await Read(rule, ev);
            Assert.Equal((rule.Id, AlertReadRoad.Stats, 10.0), (rule.Id, reading.Road, ValueOf(rule, reading)));
        }
        // checkout is surely there; billing may not be — 0 if the rule tracks it, short of 5 either way.
        var counts = await Read(split, ev);
        Assert.Equal(new[] { ("billing", 3.0, true), ("checkout", 10.0, false) },
            counts.Values.Select(v => (v.Group.Label, v.Value, v.MayBeMissing)).OrderBy(v => v.Label));
        // checkout, surely in the window, has a p95 within its bounds; billing, which may not be, has none.
        var p95 = (await Read(slow, ev)).Values.ToDictionary(v => v.Group.Label, v => v.Value);
        Assert.True(double.IsFinite(p95["checkout"]));
        Assert.Equal(double.NaN, p95["billing"]);

        // Statistics that count 3 of checkout's spans, every one perhaps outside: the 5 the span read
        // placed in the window came in after them. Their count stands — 3, short of 5.
        stats.Rows = [Timed("checkout", 3, 5, outside: 3)];
        Assert.Equal(3, ValueOf(busy, await Read(busy, ev)));
    }

    /// <summary>
    /// A service the span read that sent a rule to the statistics placed in the window is there. But
    /// when they could not read part of the window, its spans there may all be of that part — none of
    /// them counted — while every span they counted of it may have started outside: no value of the
    /// spans counted is its value there, whatever their bounds say, and nothing is decided by it. Here
    /// billing's p95 above 500 ms fires on statistics read whole. Then they count only spans of it that
    /// may have started outside the window, at 2 ms, while the span read, stopped at 5, places its spans
    /// in it: the rule stays firing, and billing stays seen. It resolves on statistics read whole at
    /// 2 ms, and does not fire when the spans they count perhaps outside the window ran 2 s. Split by
    /// service, by its worst service, of every span and saved before measures alike.
    /// </summary>
    [Fact]
    public async Task A_service_surely_in_the_window_whose_spans_there_the_statistics_may_not_have_counted_has_no_value()
    {
        Spans(6, service: "billing", agoMs: 30_000);
        var stats = new StatsAlone([Timed("billing", 3, 2_000)]);
        var ev = NewEvaluator(traces: stats, spans: _traces);
        _more.Add(ev);
        ev.TraceSpanLimit = 5;
        AlertRule[] rules =
        [
            TraceRule("split", "{}", AlertMeasureKind.P95, 500, groupBy: ["service"], perGroup: true, cmp: AlertComparator.GreaterThan),
            TraceRule("worst", "{}", AlertMeasureKind.P95, 500, groupBy: ["service"], cmp: AlertComparator.GreaterThan),
            TraceRule("all",   "{}", AlertMeasureKind.P95, 500, cmp: AlertComparator.GreaterThan),
            LegacyRule("old", "billing", TraceMetricKind.P95Ms, 500),
        ];
        string[] ids = [.. rules.Select(static r => r.Id).Order()];
        AlertStateSnapshot StateOf(string id) => ev.GetStates().Single(s => s.RuleId == id);

        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(ids, _sent.Where(static f => f.State == AlertState.Firing).Select(static f => f.Rule.Id).Order());

        // billing's spans counted at 2 ms, every one perhaps outside the window, part of it unread.
        _sent.Clear();
        stats.Rows = [Timed("billing", 3, 2, outside: 3)];
        stats.Unreadable = true;
        foreach (var rule in rules)
        {
            var reading = await Read(rule, ev);
            Assert.Equal((rule.Id, AlertReadRoad.Stats, true, double.NaN), (rule.Id, reading.Road, reading.Partial, ValueOf(rule, reading)));
        }
        Assert.False(Assert.Single((await Read(rules[0], ev)).Values).MayBeMissing);
        await ev.EvaluateOnceAsync(_now.AddMinutes(1));
        Assert.Empty(_sent);
        foreach (var id in ids)
            Assert.Equal((id, AlertState.Firing), (id, StateOf(id).State));
        var billing = Assert.Single(StateOf("split").Groups!);
        Assert.Equal(("billing", AlertState.Firing, (DateTimeOffset?)_now.AddMinutes(1)), (billing.Label, billing.State, billing.LastSeen));

        // Read whole at 2 ms, it resolves...
        stats.Rows = [Timed("billing", 3, 2)];
        stats.Unreadable = false;
        await ev.EvaluateOnceAsync(_now.AddMinutes(2));
        Assert.Equal(ids, _sent.Where(static f => f.State == AlertState.Ok).Select(static f => f.Rule.Id).Order());

        // ...and its spans counted at 2 s, every one perhaps outside the window, part of it unread, do
        // not fire it.
        _sent.Clear();
        stats.Rows = [Timed("billing", 3, 2_000, outside: 3)];
        stats.Unreadable = true;
        await ev.EvaluateOnceAsync(_now.AddMinutes(3));
        Assert.Empty(_sent);
        foreach (var id in ids)
            Assert.Equal((id, AlertState.Ok), (id, StateOf(id).State));
    }

    /// <summary>
    /// A rule saved before measures reads 0 for a window that holds no span, as it always did — but a
    /// window the span read that sent it to the statistics placed its service's spans in holds some,
    /// though statistics that could not read part of it count none: it has no value then, and keeps
    /// its state, as a TraceQL rule does for a group they do not hold.
    /// </summary>
    [Fact]
    public async Task A_rule_saved_before_measures_has_no_value_for_a_service_only_the_span_read_placed_in_the_window()
    {
        Spans(6, service: "billing", status: SpanStatusCode.Error, agoMs: 30_000);
        var stats = new StatsAlone([new ServiceSegmentStats { ServiceName = "billing", SpanCount = 6, ErrorCount = 6 }]);
        var ev = NewEvaluator(traces: stats, spans: _traces);
        _more.Add(ev);
        ev.TraceSpanLimit = 5;
        var old = LegacyRule("old", "billing", TraceMetricKind.ErrorRatePct, 50);
        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(AlertState.Firing, Assert.Single(_sent).State);

        _sent.Clear();
        stats.Rows = [new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 50 }];
        stats.Unreadable = true;
        var reading = await Read(old, ev);
        Assert.Equal((AlertReadRoad.Stats, true, double.NaN), (reading.Road, reading.Partial, ValueOf(old, reading)));
        await ev.EvaluateOnceAsync(_now.AddMinutes(1));
        Assert.Empty(_sent);
        Assert.Equal(AlertState.Firing, ev.GetStates().Single(s => s.RuleId == "old").State);
    }

    /// <summary>
    /// A rule by its worst service, of a measure, on statistics that could not read part of the window:
    /// a service the span read placed in the window with no value there — every span counted of it
    /// perhaps outside the window, or none counted at all — may be the worst, so the rule waits for it
    /// unless a service with a value is past the threshold, whether or not any span counted may have
    /// started outside the window. Here billing's p95 above 500 ms fires on statistics read whole; then
    /// checkout, surely in the window at 2 ms, stands beside billing's 3 spans counted at 2 ms, every one
    /// perhaps outside it, and then beside none of billing's counted, while the span read, stopped at 5,
    /// places billing's spans in the window, 2 s each: the rule stays firing. Read whole at 2 ms it
    /// resolves, and checkout surely past 500 ms fires it again, billing still with no value.
    /// </summary>
    [Fact]
    public async Task A_rule_by_its_worst_group_waits_for_a_service_in_the_window_the_statistics_give_no_value()
    {
        Spans(6, service: "billing", durationMs: 2_000, agoMs: 30_000);
        var stats = new StatsAlone([Timed("billing", 3, 2_000)]);
        var ev = NewEvaluator(traces: stats, spans: _traces);
        _more.Add(ev);
        ev.TraceSpanLimit = 5;
        var worst = TraceRule("worst", "{}", AlertMeasureKind.P95, 500, groupBy: ["service"], cmp: AlertComparator.GreaterThan);
        AlertStateSnapshot StateNow() => ev.GetStates().Single(s => s.RuleId == "worst");
        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(AlertState.Firing, Assert.Single(_sent).State);

        _sent.Clear();
        stats.Unreadable = true;
        (string Case, ServiceSegmentStats[] Rows, long Outside)[] cases =
        [
            ("billing's spans counted, perhaps outside", [Timed("checkout", 4, 2), Timed("billing", 3, 2, outside: 3)], 3),
            ("none of billing's counted",                [Timed("checkout", 4, 2)],                                     0),
        ];
        for (int i = 0; i < cases.Length; i++)
        {
            var (name, rows, outside) = cases[i];
            stats.Rows = rows;
            var reading = await Read(worst, ev);
            Assert.Equal((name, true, outside), (name, reading.Partial, reading.OutsideAtMost));
            var values = reading.Values.ToDictionary(static v => v.Group.Label, static v => v.Value);
            Assert.Equal((name, double.NaN, true), (name, values["billing"], double.IsFinite(values["checkout"])));
            Assert.Equal((name, double.NaN), (name, ValueOf(worst, reading)));
            await ev.EvaluateOnceAsync(_now.AddMinutes(i + 1));
            Assert.Empty(_sent);
            Assert.Equal((name, AlertState.Firing), (name, StateNow().State));
        }

        stats.Rows = [Timed("checkout", 4, 2), Timed("billing", 3, 2)];
        stats.Unreadable = false;
        await ev.EvaluateOnceAsync(_now.AddMinutes(3));
        Assert.Equal(AlertState.Ok, Assert.Single(_sent).State);

        _sent.Clear();
        stats.Rows = [Timed("checkout", 4, 2_000)];
        stats.Unreadable = true;
        await ev.EvaluateOnceAsync(_now.AddMinutes(4));
        Assert.Equal(AlertState.Firing, Assert.Single(_sent).State);
    }

    /// <summary>
    /// By its worst service, on statistics read whole, a service the span read that sent the rule to
    /// them placed in the window is surely there by those spans alone, though every span they counted
    /// of it may have started outside: a service that may be missing is no group then, held where it is
    /// not past the threshold. Here checkout's p95 above 500 ms fires; then the statistics count 10 of
    /// checkout's spans and 3 of billing's at 2 ms, every one perhaps outside the window, while the span
    /// read, stopped at 5, places 5 of checkout's in it: the rule resolves.
    /// </summary>
    [Fact]
    public async Task A_rule_by_its_worst_group_takes_a_service_the_span_read_placed_in_the_window_as_surely_there()
    {
        Spans(6, service: "checkout", agoMs: 30_000);
        var stats = new StatsAlone([Timed("checkout", 10, 2_000)]);
        var ev = NewEvaluator(traces: stats, spans: _traces);
        _more.Add(ev);
        ev.TraceSpanLimit = 5;
        var worst = TraceRule("worst", "{}", AlertMeasureKind.P95, 500, groupBy: ["service"], cmp: AlertComparator.GreaterThan);
        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(AlertState.Firing, Assert.Single(_sent).State);

        _sent.Clear();
        stats.Rows = [Timed("checkout", 10, 2, outside: 10), Timed("billing", 3, 2, outside: 3)];
        var reading = await Read(worst, ev);
        Assert.Equal((AlertReadRoad.Stats, false), (reading.Road, reading.Partial));
        Assert.Equal(new[] { ("billing", true), ("checkout", false) },
            reading.Values.Select(static v => (v.Group.Label, v.MayBeMissing)).OrderBy(static v => v.Label));
        Assert.True(double.IsFinite(ValueOf(worst, reading)));
        await ev.EvaluateOnceAsync(_now.AddMinutes(1));
        Assert.Equal(AlertState.Ok, Assert.Single(_sent).State);
    }

    /// <summary>
    /// A history says every reason it is not whole, as a check's note says both of its own: where it
    /// stopped, a point read in part, and the spans a point's statistics could not place in its window —
    /// the most any point could not — though the point read in part came first.
    /// </summary>
    [Fact]
    public async Task A_history_says_both_a_point_read_in_part_and_the_spans_its_statistics_could_not_place()
    {
        static ServiceSegmentStats[] Outside(uint n) => [new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 100, OutsideAtMost = n }];
        var rule = TraceRule("hist", "{}", AlertMeasureKind.Count, 50);

        // An hour of a 10-minute window: six points, read newest first — the sixth read is the oldest point.
        var whole = NewEvaluator(traces: new StatsByRead(read => read switch
        {
            6 => (Outside(2), true),
            3 => (Outside(5), false),
            _ => (Outside(1), false),
        }));
        _more.Add(whole);
        var b = await whole.BacktestAsync(rule, TimeSpan.FromHours(1));
        Assert.Equal((6, true), (b.Points.Count, b.Partial));
        Assert.Equal("part of the window's trace data could not be read; up to 5 of the spans counted may have started outside the window",
            b.PartialReason);

        // The store stops answering after three reads: the newest half hour.
        var cut = NewEvaluator(traces: new StatsByRead(read => read switch
        {
            3 => (Outside(2), true),
            2 => (Outside(4), false),
            _ => (Outside(1), false),
        }, answered: 3));
        _more.Add(cut);
        var c = await cut.BacktestAsync(rule, TimeSpan.FromHours(1));
        Assert.Equal((3, TimeSpan.FromMinutes(30), true), (c.Points.Count, c.Covered, c.Partial));
        Assert.Equal("the store stopped answering; part of the window's trace data could not be read; "
                   + "up to 4 of the spans counted may have started outside the window", c.PartialReason);
    }

    /// <summary>
    /// A rule decided by its worst group, over statistics that leave a group without a verdict: when a
    /// group it can decide is past the threshold, so is the rule, whatever the other's verdict; when none
    /// is, the rule has none — the group it could not decide may be past it.
    /// </summary>
    [Fact]
    public async Task A_rule_by_its_worst_group_is_decided_by_a_group_past_its_threshold_while_another_has_no_verdict()
    {
        static ServiceSegmentStats[] Of(uint checkout) =>
        [
            new ServiceSegmentStats { ServiceName = "billing",  SpanCount = 52, OutsideAtMost = 4 },   // 48 to 52: within 50
            new ServiceSegmentStats { ServiceName = "checkout", SpanCount = checkout },
        ];
        var busy  = NewEvaluator(traces: new StatsAlone(Of(100)));
        var quiet = NewEvaluator(traces: new StatsAlone(Of(10)));
        _more.Add(busy);
        _more.Add(quiet);
        var rule = TraceRule("worst", "{}", AlertMeasureKind.Count, 50, groupBy: ["service"]);

        var past = await Read(rule, busy);
        var open = await Read(rule, quiet);
        Assert.Equal((100.0, 4L), (ValueOf(rule, past), past.OutsideAtMost));   // the spans of every group it read
        Assert.Equal((double.NaN, 4L), (ValueOf(rule, open), open.OutsideAtMost));

        await quiet.EvaluateOnceAsync(_now);
        Assert.Empty(_sent);
        var state = quiet.GetStates().Single(s => s.RuleId == "worst");
        Assert.Equal((AlertState.Ok, "partial"), (state.State, state.Skipped?.Reason));
        await busy.EvaluateOnceAsync(_now);
        var fired = Assert.Single(_sent);
        Assert.Equal(("worst", 100.0), (fired.Rule.Id, fired.Value));
    }

    /// <summary>
    /// A group a statistics reading does not hold has no span in the window — they may count more spans
    /// than the window holds, never fewer — so it is not one they left undecided: a rule split by service
    /// whose groups they hold they decide is decided, not skipped for the group that is gone.
    /// </summary>
    [Fact]
    public async Task A_group_the_statistics_no_longer_hold_is_not_a_group_they_left_undecided()
    {
        var stats = new StatsAlone(
        [
            new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 100, ErrorCount = 60 },
            new ServiceSegmentStats { ServiceName = "billing",  SpanCount = 10,  ErrorCount = 1 },
        ]);
        var ev = NewEvaluator(traces: stats);
        _more.Add(ev);
        TraceRule("rate", "{}", AlertMeasureKind.ErrorRate, 50, groupBy: ["service"], perGroup: true);

        await ev.EvaluateOnceAsync(_now);
        Assert.Equal("checkout", Assert.Single(Assert.Single(_sent).Groups).Label);

        // Billing is gone; up to 4 of checkout's spans may have started outside the window: 56/96 to 60/96, past 50 % either way.
        stats.Rows = [new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 100, ErrorCount = 60, OutsideAtMost = 4 }];
        await ev.EvaluateOnceAsync(_now);
        Assert.Null(ev.GetStates().Single(s => s.RuleId == "rate").Skipped);
    }

    /// <summary>
    /// Statistics vouch for a rule of one service when every span of that service they counted was
    /// placed by its start: another service's spans counted across an edge are no concern of its. A
    /// rule of every service, or split by service, reads its spans then. Part of the window unread may
    /// have held any service's spans: no rule takes the statistics' word for it.
    /// </summary>
    [Fact]
    public async Task Statistics_vouch_for_a_rule_of_one_service_by_that_services_spans_alone()
    {
        Spans(3, service: "checkout", status: SpanStatusCode.Error);
        Spans(5, service: "billing");
        var store = new SegmentFaults(_traces, _now);   // meets nothing: it counts the span reads
        var ev    = NewEvaluator(traces: new DoubtingTraceStats(_traces, outside: 2, service: "billing"), spans: store);
        var blind = NewEvaluator(traces: new DoubtingTraceStats(_traces, outside: 0, unreadable: true), spans: store);
        _more.Add(ev);
        _more.Add(blind);
        var one    = TraceRule("one",   "{ service = \"CHECKOUT\" }", AlertMeasureKind.Count, 1);
        var other  = TraceRule("other", "{ service = \"billing\" }",  AlertMeasureKind.Count, 1);
        var upper  = TraceRule("upper", "{ service = \"BILLING\" }",  AlertMeasureKind.Count, 1);
        var every  = TraceRule("every", "{}", AlertMeasureKind.Count, 1);
        var split  = TraceRule("split", "{}", AlertMeasureKind.Count, 1, groupBy: ["service"], perGroup: true);
        var legacy = LegacyRule("legacy", "checkout", TraceMetricKind.SpanCount, 1);

        foreach (var (rule, by, road, reads) in new[]
                 {
                     (one, ev, AlertReadRoad.Stats, 0), (legacy, ev, AlertReadRoad.Stats, 0),
                     (other, ev, AlertReadRoad.Spans, 1), (upper, ev, AlertReadRoad.Spans, 1), (every, ev, AlertReadRoad.Spans, 1), (split, ev, AlertReadRoad.Spans, 1),
                     (one, blind, AlertReadRoad.Spans, 1), (legacy, blind, AlertReadRoad.Spans, 1),
                 })
        {
            int before  = store.Reads;
            var reading = await Read(rule, by);
            Assert.Equal((rule.Id, by == ev, road, reads), (rule.Id, by == ev, reading.Road, store.Reads - before));
        }
    }

    /// <summary>
    /// Statistics that could not read part of the window, with no span read to turn to: the spans there
    /// are missing, not estimated, so the reading is a sample, as a span read that met such data is. A
    /// count is a floor — less the spans it may have counted from outside the window — and decides only
    /// what a floor can; an error rate decides only outside what those spans allow. Both are said. With
    /// no span counted from outside, the reading is a span read's sample, and said as one.
    /// </summary>
    [Fact]
    public async Task Statistics_that_could_not_read_part_of_the_window_are_a_sample_and_their_count_a_floor()
    {
        var ev = NewEvaluator(traces: new StatsAlone(
            [new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 20, ErrorCount = 15, OutsideAtMost = 4 }], unreadable: true));
        _more.Add(ev);
        var floor = TraceRule("floor", "{ service = \"checkout\" }", AlertMeasureKind.Count, 10);                                // at least 16
        TraceRule("below", "{ service = \"checkout\" }", AlertMeasureKind.Count, 30, cmp: AlertComparator.LessThan);             // a floor proves no "below"
        var rate  = TraceRule("rate",  "{ service = \"checkout\" }", AlertMeasureKind.ErrorRate, 50);                            // 11/16 to 15/16
        const string note = "part of the window's trace data could not be read; up to 4 of the spans counted may have started outside the window";

        var reading = await Read(floor, ev);
        Assert.Equal((AlertReadRoad.Stats, true, true, true, 4L, note),
            (reading.Road, reading.Partial, reading.Sampled, reading.UnreadData, reading.OutsideAtMost, reading.ReadNote));
        Assert.Equal(16, ValueOf(floor, reading));
        Assert.Equal(75, ValueOf(rate, await Read(rate, ev)), 9);

        await ev.EvaluateOnceAsync(_now);
        Assert.Equal(new[] { "floor", "rate" }, _sent.Select(f => f.Rule.Id).Order().ToArray());
        Assert.All(_sent, f => Assert.Equal(note, f.ReadNote));
        Assert.Equal(16, _sent.Single(f => f.Rule.Id == "floor").Value);
        var below = ev.GetStates().Single(s => s.RuleId == "below");
        Assert.Equal((AlertState.Ok, "partial"), (below.State, below.Skipped?.Reason));
        Assert.Single(_log.Lines, l => l.Contains("Alert rule floor read only part of its window from the per-service statistics — " + note, StringComparison.Ordinal));

        // Statistics that only could not read part of the window place every span they counted: no bounds — the
        // spans counted decide as a span read's sample does, and the server log says it as that read's line.
        var unreadOnly = NewEvaluator(traces: new StatsAlone(
            [new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 20, ErrorCount = 15 }], unreadable: true));
        _more.Add(unreadOnly);
        var sample = await Read(floor, unreadOnly);
        Assert.Equal((AlertReadRoad.Stats, true, true, true, 0L, AlertReading.DataUnreadReason),
            (sample.Road, sample.Partial, sample.Sampled, sample.UnreadData, sample.OutsideAtMost, sample.ReadNote));
        Assert.Equal(20, ValueOf(floor, sample));
        Assert.Equal(75, ValueOf(rate, await Read(rate, unreadOnly)), 9);
        await unreadOnly.EvaluateOnceAsync(_now);
        Assert.Single(_log.Lines, l => l.Contains(
            "Alert rule floor read only part of its window — " + AlertReading.DataUnreadReason + ". A count read so is a floor and decides only "
          + "what a floor can; an error rate, percentile, max or average is that of the spans read, and decides", StringComparison.Ordinal));
    }

    /// <summary>
    /// However many files the window's edge cuts, each with a span on either side of it, the store's own
    /// statistics count those inside and place every one. So a rule they can answer reads them, and has
    /// no need of a span read, whatever that one may take.
    /// </summary>
    [Fact]
    public async Task Statistics_of_a_window_whose_edge_cuts_many_files_are_exact_and_decide_the_rule()
    {
        const int Files = 40;
        string dir = Path.Combine(_root, "traces-edges");
        Directory.CreateDirectory(dir);
        // Two spans a file: one started half a minute before the window, one half a minute into it.
        var from = _now - TimeSpan.FromMinutes(10);
        for (int k = 0; k < Files; k++)
            SpanFiles.Write(dir, [RecordAt("edge", from.AddSeconds(-30)), RecordAt("edge", from.AddSeconds(30).AddMilliseconds(k))]);
        var traces = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        _moreTraces.Add(traces);
        traces.LoadColdSegments();
        Assert.Equal(Files, traces.ColdSegmentCountForTest);

        var read = await traces.GetWindowStatsAsync(from, _now);
        Assert.Equal((Files, true), ((int)Assert.Single(read.Services).SpanCount, read.Exact));

        var narrow = NewEvaluator(traces: traces);
        narrow.TraceSpanLimit = 5;
        _more.Add(narrow);
        foreach (int threshold in new[] { Files - 1, Files })
        {
            var rule = TraceRule("edge-" + threshold, "{}", AlertMeasureKind.Count, threshold);
            var held = await Read(rule, narrow);
            Assert.Equal((AlertReadRoad.Stats, (double)Files, 0L, false), (held.Road, ValueOf(rule, held), held.OutsideAtMost, held.Partial));
        }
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
        var stats = (await _traces.GetWindowStatsAsync(_now - TimeSpan.FromMinutes(10), _now)).Services.Single(s => s.ServiceName == "checkout");

        var expected = new (TraceMetricKind Metric, double Value)[]
        {
            (TraceMetricKind.SpanCount,    40),
            (TraceMetricKind.ErrorRatePct, 25),
            (TraceMetricKind.P50Ms,        HistogramBuckets.Percentile(stats.Buckets, 0.50, 4_000_000, 300_000_000)),
            (TraceMetricKind.P95Ms,        HistogramBuckets.Percentile(stats.Buckets, 0.95, 4_000_000, 300_000_000)),
            (TraceMetricKind.P99Ms,        HistogramBuckets.Percentile(stats.Buckets, 0.99, 4_000_000, 300_000_000)),
        };
        var doubted = Doubted();
        var bounded = Doubted(spanLimit: 5);
        foreach (var (metric, value) in expected)
        {
            // Named in another case, as it always matched: from the statistics, alike from its spans when
            // they cannot vouch for the window, and from them after all when a read cannot take it.
            var rule = LegacyRule("l-" + metric, "CHECKOUT", metric, 1);
            Assert.Equal(value, await ValueAsync(rule), 9);
            Assert.Equal(AlertReadRoad.Stats, (await Read(rule)).Road);
            var fromSpans = await Read(rule, doubted);
            Assert.Equal(AlertReadRoad.Spans, fromSpans.Road);
            Assert.Equal(value, ValueOf(rule, fromSpans), 9);
            var held = await Read(rule, bounded);
            Assert.Equal((AlertReadRoad.Stats, 1L), (held.Road, held.OutsideAtMost));
            Assert.Equal(value, ValueOf(rule, held), 9);
        }

        // A window with no span of the service is 0 for every statistic, as it always was.
        foreach (var metric in Enum.GetValues<TraceMetricKind>())
            Assert.Equal(0, await ValueAsync(LegacyRule("none-" + metric, "nobody", metric, 1)));
    }

    /// <summary>
    /// The bounds of a value read from statistics that may count spans from outside the window are drawn in
    /// to the shortest and the longest span counted (#213): a hundred spans of 6 to 8 ms, one of them
    /// perhaps outside, have a p95 and a longest of 6 to 8 ms — decided at 5.5 and at 9, where the bucket's
    /// 5 to 10 left both open. A service with no span counted has no shortest one to draw in to.
    /// </summary>
    [Fact]
    public async Task The_bounds_of_a_doubted_value_are_drawn_in_to_the_spans_counted()
    {
        var buckets = new uint[HistogramBuckets.Count];
        buckets[HistogramBuckets.IndexOf(6_000_000)] = 100;
        var ev = NewEvaluator(traces: new StatsAlone(
        [
            new ServiceSegmentStats { ServiceName = "checkout", SpanCount = 100, MinDurationNanos = 6_000_000, MaxDurationNanos = 8_000_000, Buckets = buckets, OutsideAtMost = 1 },
            new ServiceSegmentStats { ServiceName = "idle" },
        ]));
        _more.Add(ev);
        foreach (var (kind, value) in new[] { (AlertMeasureKind.P50, 7.0), (AlertMeasureKind.P95, 7.9), (AlertMeasureKind.Max, 8.0) })
            foreach (var (threshold, read) in new[] { (5.5, value), (7, double.NaN), (9, value) })
            {
                var rule = TraceRule($"{kind}-{threshold}", "{}", kind, threshold);
                Assert.Equal((rule.Id, read), (rule.Id, Math.Round(ValueOf(rule, await Read(rule, ev)), 9)));
            }
    }

    /// <summary>
    /// A percentile lies between the shortest and the longest span (#213): of spans of 6 ms it is 6 ms,
    /// where it was read off the bucket's edges — a p95 of 9.75 ms, past a threshold no span reached. From
    /// the statistics and from the spans, of a measure and of a rule saved before measures.
    /// </summary>
    [Fact]
    public async Task A_percentile_rule_does_not_fire_at_a_threshold_no_span_reached()
    {
        Spans(100, service: "checkout", durationMs: 6);
        var doubted = Doubted();
        foreach (var kind in new[] { AlertMeasureKind.P50, AlertMeasureKind.P95, AlertMeasureKind.P99 })
        {
            var rule = TraceRule("m-" + kind, "{ service = \"checkout\" }", kind, 8, cmp: AlertComparator.GreaterThan);
            var stats = await Read(rule);
            var spans = await Read(rule, doubted);
            Assert.Equal((AlertReadRoad.Stats, 6.0, AlertReadRoad.Spans, 6.0), (stats.Road, ValueOf(rule, stats), spans.Road, ValueOf(rule, spans)));
        }
        foreach (var metric in new[] { TraceMetricKind.P50Ms, TraceMetricKind.P95Ms, TraceMetricKind.P99Ms })
            Assert.Equal(6, await ValueAsync(LegacyRule("l-" + metric, "checkout", metric, 8)));

        await Check();
        Assert.Empty(_sent);

        TraceRule("reached", "{ service = \"checkout\" }", AlertMeasureKind.P95, 6);   // at least 6: every span did
        await Check();
        Assert.Equal("reached", Assert.Single(_sent).Rule.Id);
    }

    /// <summary>A row of no spans has no shortest one: its 0 is not the shortest of the others, whose percentile it would draw down.</summary>
    [Fact]
    public async Task A_service_of_no_spans_gives_a_percentile_no_lower_end()
    {
        var ev = NewEvaluator(traces: new StatsAlone([Timed("checkout", 100, durationMs: 6), new ServiceSegmentStats { ServiceName = "billing" }]));
        _more.Add(ev);
        foreach (var rule in new[] { TraceRule("all", "{}", AlertMeasureKind.P50, 8), LegacyRule("l-all", null, TraceMetricKind.P50Ms, 8) })
            Assert.Equal((rule.Id, 6.0), (rule.Id, ValueOf(rule, await Read(rule, ev))));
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
    /// a quantile kept on a rule that is not a quantile, the aggregation's letter case, the metric
    /// name's (the engine finds a metric by its name in any case) — closes nothing; another
    /// aggregation, or another quantile of a quantile rule, closes them.
    /// </summary>
    [Fact]
    public async Task A_metric_rules_groups_stay_through_an_edit_the_engine_does_not_read_and_close_on_one_it_does()
    {
        _metrics.Series = [Series(90, ("route", "/b"))];
        var rule = MetricRule("edit");
        AlertRule Edited(string aggregation, double? quantile, string? metric = null) => Save(new AlertRule
        {
            Id = rule.Id, Name = rule.Name, Source = AlertSource.Metric, Metric = metric ?? rule.Metric, Aggregation = aggregation, Quantile = quantile,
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

        Edited("MAX", 0.99, metric: "HTTP_Latency");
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

    /// <summary>
    /// A restart as the server makes one reads the rules again from the store, not the objects a test
    /// saved: a TraceQL rule read back — its query, its measure, its keys — gives the definition its
    /// groups' rows were written under, so they go on under their ids, firing, with nothing to send.
    /// </summary>
    [Fact]
    public async Task A_TraceQL_rules_groups_go_on_after_a_restart_that_reads_the_rule_again()
    {
        Spans(6, status: SpanStatusCode.Error, attrs: [("http.route", "/pay")]);
        Spans(7, status: SpanStatusCode.Error, attrs: [("http.route", "/cart")]);
        TraceRule("reread", "{ status = error && .http.route != \"/health\" }", AlertMeasureKind.Count, 5, groupBy: [".http.route"], perGroup: true);
        await Check();
        var before = State("reread").Groups!.ToDictionary(g => g.Label, g => g.Id);
        Assert.Equal(2, before.Count);

        await RestartReadingTheRules();
        _sent.Clear();
        await Check();

        Assert.Empty(_sent);
        var after = State("reread").Groups!;
        Assert.Equal(before, after.ToDictionary(g => g.Label, g => g.Id));
        Assert.All(after, g => Assert.Equal(AlertState.Firing, g.State));
    }

    /// <summary>
    /// The same for a metric rule read back: its label filters, its quantile and its keys give the
    /// definition its groups' rows were written under.
    /// </summary>
    [Fact]
    public async Task A_metric_rules_groups_go_on_after_a_restart_that_reads_the_rule_again()
    {
        _metrics.Series = [Series(90, ("route", "/b")), Series(70, ("route", "/c"))];
        Save(new AlertRule
        {
            Id = "reread-m", Name = "reread-m", Source = AlertSource.Metric, Metric = "http_latency", Aggregation = "quantile", Quantile = 0.95,
            GroupBy = ["route"], PerGroup = true, Labels = new Dictionary<string, string> { ["region"] = "eu", ["env"] = "prod|staging" },
            Threshold = 50, Window = TimeSpan.FromMinutes(10), For = TimeSpan.Zero, Cooldown = TimeSpan.Zero,
        });
        await Check();
        var before = State("reread-m").Groups!.ToDictionary(g => g.Label, g => g.Id);
        Assert.Equal(2, before.Count);

        await RestartReadingTheRules();
        _sent.Clear();
        await Check();

        Assert.Empty(_sent);
        var after = State("reread-m").Groups!;
        Assert.Equal(before, after.ToDictionary(g => g.Label, g => g.Id));
        Assert.All(after, g => Assert.Equal(AlertState.Firing, g.State));
        Assert.Equal(MetricAggregation.Quantile, _metrics.LastRequest!.Aggregation);
    }

    /// <summary>
    /// A span is counted by its start, and an exporter sends it once it has ended: a span longer than a rule's window
    /// is never counted live, since when it arrives its start is behind the window of every check from then on. The
    /// history replays a window that held its start, and counts it — the rule would have fired, and it never does. A
    /// rule made from a Traces search with a long minimum duration therefore watches twice that minimum (А-В).
    /// </summary>
    [Fact]
    public async Task A_span_longer_than_the_window_is_never_counted_live_and_a_window_twice_as_long_counts_it()
    {
        // Ten minutes long, ended half a minute before the check: it has just arrived.
        Spans(1, durationMs: 600_000, agoMs: 630_000);
        var start = _now - TimeSpan.FromMilliseconds(630_000 + 1);   // the first span's id is 1
        const string Long = "{ duration >= 600000ms }";
        var five   = TraceRule("five",   Long, AlertMeasureKind.Count, 1, window: TimeSpan.FromMinutes(5));
        var twenty = TraceRule("twenty", Long, AlertMeasureKind.Count, 1, window: TimeSpan.FromMinutes(20));

        Assert.Equal(0, await ValueAsync(five));
        Assert.Equal(1, await ValueAsync(twenty));
        // A later check's window starts later still.
        using (var slot = new AlertSearchSlot(null))
            Assert.Equal(0, ValueOf(five, await _evaluator.ReadAsync(five, _now + TimeSpan.FromMinutes(1) - five.Window,
                _now + TimeSpan.FromMinutes(1), slot, CancellationToken.None, preview: true)));
        // The history's point four minutes after the span started: its window held the start.
        var past = start + TimeSpan.FromMinutes(4);
        using (var slot = new AlertSearchSlot(null))
            Assert.Equal(1, ValueOf(five, await _evaluator.ReadAsync(five, past - five.Window, past, slot, CancellationToken.None,
                preview: true, readAt: _now)));

        await Check();
        Assert.Equal("twenty", Assert.Single(_sent).Rule.Id);
        Assert.Equal(AlertState.Ok, State("five").State);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private Task Check() => _evaluator.EvaluateOnceAsync(_now);

    /// <summary>
    /// A restart as the server makes one: the evaluator stopped, the rules read again from the store's
    /// database by a store of their own — not the objects the test saved — and an evaluator over them.
    /// </summary>
    private async Task RestartReadingTheRules()
    {
        await _evaluator.DisposeAsync();
        _store = new AlertRuleStore(Path.Combine(_root, "alerts"), new NoopProtector(), NullLogger<AlertRuleStore>.Instance);
        _evaluator = NewEvaluator();
    }

    private AlertStateSnapshot State(string id) => _evaluator.GetStates().Single(s => s.RuleId == id);

    private async Task<AlertReading> Read(AlertRule rule, AlertEvaluator? by = null)
    {
        using var slot = new AlertSearchSlot(null);
        return await (by ?? _evaluator).ReadAsync(rule, _now - rule.Window, _now, slot, CancellationToken.None, preview: true);
    }

    /// <summary>
    /// An evaluator whose span read stops at 5 spans: a window of a few goes the way a window of more
    /// than 10 000 goes with the real limit. A rule the statistics can answer reads them first, and
    /// they vouch for the store's own windows: no span is read for it.
    /// </summary>
    private AlertEvaluator Narrow()
    {
        var ev = NewEvaluator();
        ev.TraceSpanLimit = 5;
        _more.Add(ev);
        return ev;
    }

    /// <summary>
    /// An evaluator over the store's statistics made unable to vouch for any window — up to one span
    /// of each service may have started outside it (<see cref="DoubtingTraceStats"/>) — and the store's
    /// spans: a rule they can answer reads its spans, and with <paramref name="spanLimit"/> a read that
    /// stops short of the window gives it back to them.
    /// </summary>
    private AlertEvaluator Doubted(int? spanLimit = null)
    {
        var ev = NewEvaluator(traces: new DoubtingTraceStats(_traces), spans: _traces);
        if (spanLimit is { } limit) ev.TraceSpanLimit = limit;
        _more.Add(ev);
        return ev;
    }

    /// <summary>A stored span of <paramref name="service"/>, started half a minute past <paramref name="minutesAgo"/> minutes before <see cref="_now"/>.</summary>
    private SpanRecord Record(string service, int minutesAgo) => RecordAt(service, _now.AddMilliseconds(-(minutesAgo * 60_000L + 30_000L)));

    /// <summary>A stored span of <paramref name="service"/>, started at <paramref name="start"/>.</summary>
    private SpanRecord RecordAt(string service, DateTimeOffset start)
    {
        ulong id = ++_nextId;
        return new SpanRecord
        {
            TraceId = new TraceId(0, id), SpanId = new SpanId(id), ParentSpanId = default,
            StartTimeUnixNano = start.ToUnixTimeMilliseconds() * 1_000_000L,
            DurationNanos = 5_000_000L,
            Name = "GET /pay", ServiceName = service, Kind = SpanKind.Server, Status = SpanStatusCode.Ok,
        };
    }

    /// <summary>
    /// The per-service statistics alone: what a test hands the evaluator in place of a trace store.
    /// They vouch for what their rows say they do: a row's <see cref="ServiceSegmentStats.OutsideAtMost"/>
    /// is how many of its spans may have started outside the window, and <paramref name="unreadable"/>
    /// says part of it could not be read.
    /// </summary>
    private sealed class StatsAlone(ServiceSegmentStats[] stats, bool unreadable = false) : ITraceStatsProvider
    {
        /// <summary>What every read answers; a test may change it between checks.</summary>
        public ServiceSegmentStats[] Rows { get; set; } = stats;

        /// <summary>Whether every read says part of the window could not be read; a test may change it between checks.</summary>
        public bool Unreadable { get; set; } = unreadable;

        public Task<IReadOnlyList<ServiceSegmentStats>> GetAggregateStatsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ServiceSegmentStats>>(Rows);

        public Task<TraceStatsRead> GetWindowStatsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
            => Task.FromResult(new TraceStatsRead(Rows, from.ToUnixTimeMilliseconds() * 1_000_000L, to.ToUnixTimeMilliseconds() * 1_000_000L,
                   Rows.Sum(static r => (long)r.OutsideAtMost), Unreadable));
    }

    /// <summary>
    /// A service's statistics: <paramref name="count"/> spans that ran <paramref name="durationMs"/>
    /// each, up to <paramref name="outside"/> of them perhaps started outside the window.
    /// </summary>
    private static ServiceSegmentStats Timed(string service, uint count, long durationMs, uint outside = 0)
    {
        var buckets = new uint[HistogramBuckets.Count];
        buckets[HistogramBuckets.IndexOf(durationMs * 1_000_000L)] = count;
        return new ServiceSegmentStats
        {
            ServiceName = service, SpanCount = count, MinDurationNanos = durationMs * 1_000_000L,
            MaxDurationNanos = durationMs * 1_000_000L, Buckets = buckets, OutsideAtMost = outside,
        };
    }

    /// <summary>
    /// Statistics that answer each window read as the test says, by the read's number from 1 — the rows
    /// and whether part of the window was unread — every span of every row in the window. A store that
    /// answers <paramref name="answered"/> reads and is closed from the next one on.
    /// </summary>
    private sealed class StatsByRead(Func<int, (ServiceSegmentStats[] Rows, bool Unreadable)> answer, int answered = int.MaxValue)
        : ITraceStatsProvider
    {
        private int _reads;

        public QueryAvailability Availability => Volatile.Read(ref _reads) > answered ? QueryAvailability.Closed : QueryAvailability.Available;

        public Task<IReadOnlyList<ServiceSegmentStats>> GetAggregateStatsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ServiceSegmentStats>>(answer(Math.Max(Volatile.Read(ref _reads), 1)).Rows);

        public Task<TraceStatsRead> GetWindowStatsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
        {
            var (rows, unreadable) = answer(Interlocked.Increment(ref _reads));
            return Task.FromResult(new TraceStatsRead(rows, from.ToUnixTimeMilliseconds() * 1_000_000L, to.ToUnixTimeMilliseconds() * 1_000_000L,
                rows.Sum(static r => (long)r.OutsideAtMost), unreadable));
        }
    }

    /// <summary>The span store's statistics, its availability what the test sets: a store that does not answer.</summary>
    private sealed class Unanswering(ITraceStatsProvider store) : ITraceStatsProvider
    {
        public QueryAvailability Availability { get; set; } = QueryAvailability.Available;

        public Task<IReadOnlyList<ServiceSegmentStats>> GetAggregateStatsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
            => store.GetAggregateStatsAsync(from, to, ct);

        public Task<TraceStatsRead> GetWindowStatsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
            => store.GetWindowStatsAsync(from, to, ct);
    }

    /// <summary>
    /// The span store, but for the reads a test picks: on those, the segment that holds the spans
    /// written <see cref="SegmentAgoMs"/> before the check is not read — the store could not open it
    /// right now (<see cref="SpanScanFloor.StoppedAbove(long, SpanScanStop)"/> with <see cref="SpanScanStop.Fault"/>: ask again), or cannot read it at all
    /// (<see cref="SpanScanFloor.MetUnreadable"/>) — and the scan goes on past it to the
    /// older spans, as the store's own does.
    /// </summary>
    private sealed class SegmentFaults : ITraceProvider
    {
        /// <summary>When the segment's spans start: <c>Spans(…, agoMs: SegmentAgoMs)</c>, and the minute below.</summary>
        public const long SegmentAgoMs = 300_000;

        private readonly ITraceProvider _store;
        private readonly long _top, _bottom;
        private readonly Queue<bool?> _plan;

        /// <param name="plan">What each read meets, in order: null — nothing; false — a segment it
        /// cannot open now; true — one it cannot read. A read past them meets <see cref="Otherwise"/>.</param>
        public SegmentFaults(ITraceProvider store, DateTimeOffset now, params bool?[] plan)
        {
            _store  = store;
            _top    = (now.ToUnixTimeMilliseconds() - SegmentAgoMs) * 1_000_000L;
            _bottom = _top - 60_000L * 1_000_000L;
            _plan   = new Queue<bool?>(plan);
        }

        public bool? Otherwise { get; set; }
        public int   Reads;

        /// <summary>Which reads, by their number from 1, do not answer until they are cancelled.</summary>
        public Func<int, bool>? Hangs { get; init; }

        /// <summary>Which reads, by their number from 1, fail as a broken disk would fail them.</summary>
        public Func<int, bool>? Throws { get; init; }

        public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default) => _store.GetTraceAsync(traceId, ct);

        public async IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null,
            SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null, short? httpStatusCode = null,
            int limit = 200, IReadOnlyList<AttrHint>? attrHints = null, bool rootOnly = false, SpanScanFloor? scanFloor = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            int read = Interlocked.Increment(ref Reads);
            if (Hangs?.Invoke(read) == true) await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            if (Throws?.Invoke(read) == true) throw new IOException($"read {read} failed");
            bool? fault = _plan.TryDequeue(out var next) ? next : Otherwise;
            await foreach (var s in _store.SearchSpansAsync(from, to, serviceName, spanName, status, minDurationNanos,
                               maxDurationNanos, httpStatusCode, limit, attrHints, rootOnly, scanFloor, ct).ConfigureAwait(false))
            {
                if (fault is not null && s.StartTimeUnixNano > _bottom && s.StartTimeUnixNano <= _top) continue;
                yield return s;
            }
            if (fault == true)  scanFloor?.MetUnreadable(_top);
            if (fault == false) scanFloor?.StoppedAbove(_top, SpanScanStop.Fault);
        }
    }

    /// <summary>
    /// The trace store, counting the spans it hands over, and asking no token while it does — so a read
    /// that stops is stopped by its own asking.
    /// </summary>
    private sealed class CountingSpans(ITraceProvider store) : ITraceProvider
    {
        public int Handed;

        public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default) => store.GetTraceAsync(traceId, ct);

        public async IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null,
            SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null,
            short? httpStatusCode = null, int limit = 200, IReadOnlyList<AttrHint>? attrHints = null,
            bool rootOnly = false, SpanScanFloor? scanFloor = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var s in store.SearchSpansAsync(from, to, serviceName, spanName, status, minDurationNanos,
                               maxDurationNanos, httpStatusCode, limit, attrHints, rootOnly, scanFloor,
                               CancellationToken.None).ConfigureAwait(false))
            {
                Interlocked.Increment(ref Handed);
                yield return s;
            }
        }
    }

    /// <summary>
    /// The trace store as it reads a window with a segment it cannot open above the point its limit
    /// stops it (<c>TraceStorageEngine.SearchSpansAsync</c>): the segment's spans are not handed over
    /// and do not count to the limit; the top of the segment is recorded — of one it could open later as
    /// a point the scan stopped at — and the scan goes on to older spans until the limit stops it ON a
    /// span, which is recorded too. The floor keeps the higher.
    /// </summary>
    private sealed class FaultAboveTheLimit(ITraceProvider store, DateTimeOffset now, long topAgoMs, long bottomAgoMs, bool permanent)
        : ITraceProvider
    {
        private readonly long _top    = (now.ToUnixTimeMilliseconds() - topAgoMs) * 1_000_000L;
        private readonly long _bottom = (now.ToUnixTimeMilliseconds() - bottomAgoMs) * 1_000_000L;
        public int Reads;

        public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default) => store.GetTraceAsync(traceId, ct);

        public async IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null,
            SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null, short? httpStatusCode = null,
            int limit = 200, IReadOnlyList<AttrHint>? attrHints = null, bool rootOnly = false, SpanScanFloor? scanFloor = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            Interlocked.Increment(ref Reads);
            int yielded = 0;
            bool metFault = false;
            await foreach (var s in store.SearchSpansAsync(from, to, serviceName, spanName, status, minDurationNanos,
                               maxDurationNanos, httpStatusCode, int.MaxValue, attrHints, rootOnly, new SpanScanFloor(), ct).ConfigureAwait(false))
            {
                if (s.StartTimeUnixNano <= _top && !metFault)
                {
                    metFault = true;
                    if (permanent) scanFloor?.MetUnreadable(_top);
                    else           scanFloor?.StoppedAbove(_top, SpanScanStop.Fault);
                }
                if (s.StartTimeUnixNano > _bottom && s.StartTimeUnixNano <= _top) continue;
                if (yielded >= limit)
                {
                    scanFloor?.StoppedAbove(s.StartTimeUnixNano);   // stopped ON this span
                    yield break;
                }
                yielded++;
                yield return s;
            }
        }
    }

    private static double ValueOf(AlertRule rule, AlertReading reading) => AlertEvaluator.RuleValue(rule, reading);

    private async Task<double> ValueAsync(AlertRule rule) => AlertEvaluator.RuleValue(rule, await Read(rule));

    private AlertRule Save(AlertRule rule) { _store.Upsert(rule); return rule; }

    private AlertRule TraceRule(
        string id, string? filter, AlertMeasureKind kind, double threshold, string[]? groupBy = null, bool perGroup = false,
        AlertComparator cmp = AlertComparator.GreaterOrEqual, TimeSpan? window = null) => Save(new AlertRule
    {
        Id = id, Name = id, Source = AlertSource.Trace, Filter = filter, Measure = new AlertMeasure { Kind = kind },
        GroupBy = groupBy, PerGroup = perGroup, Comparator = cmp, Threshold = threshold,
        Window = window ?? TimeSpan.FromMinutes(10), For = TimeSpan.Zero, Cooldown = TimeSpan.Zero,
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

    /// <summary>The rule with another filter, the rest as it was.</summary>
    private static AlertRule WithFilter(AlertRule r, string filter) => new()
    {
        Id = r.Id, Name = r.Name, Source = r.Source, Filter = filter, Measure = r.Measure, GroupBy = r.GroupBy,
        PerGroup = r.PerGroup, Comparator = r.Comparator, Threshold = r.Threshold, Window = r.Window,
        For = r.For, Cooldown = r.Cooldown,
    };

    /// <summary>
    /// Clears the definition the rule's rows were written under, as a build before the definition
    /// hash wrote them: each is taken as tracked under the rule as the store holds it.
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

    /// <summary>Writes a rule's row as no build reads it: the store's next start does not hold the rule.</summary>
    private void DamageRuleRow(string ruleId)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_root, "alerts", "Ameto.db")}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE alert_rules SET data = 'damaged' WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", ruleId);
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    /// <summary>A rule's group rows as they are on disk, by group: what a test compares before and after.</summary>
    private List<(string GroupId, AlertState State, double LastValue, DateTimeOffset? FiringSince)> GroupRows(string ruleId) =>
        [.. _persist.LoadGroupStates().Where(r => r.RuleId == ruleId)
            .Select(r => (r.Row.GroupId, r.Row.State, r.Row.LastValue, r.Row.FiringSince))
            .OrderBy(r => r.GroupId, StringComparer.Ordinal)];

    private static AlertRule WithWebhook(AlertRule r) => new()
    {
        Id = r.Id, Name = r.Name, Source = r.Source, Filter = r.Filter, Measure = r.Measure, Threshold = r.Threshold,
        Channels = [new WebhookChannel { Url = "https://webhook.invalid/hook" }],
    };

    /// <summary>
    /// <paramref name="count"/> spans a millisecond apart, the newest starting <paramref name="agoMs"/>
    /// before <see cref="_now"/> (a minute) — each call's a little older than the last call's at the same
    /// <paramref name="agoMs"/> — into <see cref="_traces"/> or <paramref name="into"/>.
    /// </summary>
    private void Spans(
        int count, string service = "checkout", string name = "GET /pay", SpanStatusCode status = SpanStatusCode.Unset,
        int durationMs = 5, (string Key, string Value)[]? attrs = null, byte[]? blob = null, long agoMs = 60_000,
        TraceStorageEngine? into = null, byte[]? more = null)
    {
        blob ??= attrs is null ? [] : Blob(attrs);
        long start = (_now.ToUnixTimeMilliseconds() - agoMs) * 1_000_000L;
        for (int i = 0; i < count; i++)
        {
            ulong id = ++_nextId;
            Assert.True((into ?? _traces).WriteSpan(new SpanIngestItem
            {
                TraceId = new TraceId(0, id), SpanId = new SpanId(id),
                StartTimeUnixNano = start - (long)id * 1_000_000L,
                DurationNanos = durationMs * 1_000_000L,
                Name = name, ServiceName = service, Kind = SpanKind.Server, Status = status,
                AttributesBytes = blob, MoreBytes = more ?? [],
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
