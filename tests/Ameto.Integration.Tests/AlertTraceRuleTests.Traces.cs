using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Alerts;
using Ameto.Core;
using Ameto.Tracing;

namespace Ameto.Integration.Tests;

/// <summary>
/// Rules that count TRACES: a search of the Traces page's Filter mode, with a threshold on how many it lists. That the number
/// is the list's own, whatever the fields, is held by <see cref="AlertFromTracesMatchTests"/>, over the server; here is what a
/// check does with it.
/// </summary>
public sealed partial class AlertTraceRuleTests
{
    private const string Unread = "part of the window's trace data could not be read";
    private const string Late   = "its evaluation budget expired";

    [Fact]
    public async Task A_rule_that_counts_traces_fires_on_their_number_and_not_on_that_of_their_spans()
    {
        for (int i = 0; i < 3; i++) WholeTrace("GET /pay", failed: 4);
        WholeTrace("GET /cart", failed: 4);
        WholeTrace("GET /pay", failed: 0);
        // The name is the root's, the service and the error are of the spans under it: no one span has all three.
        var search = new AlertTraceSearch { Name = "pay", Service = "payments", Status = "Error" };
        CountRule("three", search, 3);
        CountRule("four", search, 4);

        for (int files = 0; files < 2; files++)
        {
            Assert.Equal((3, 3), (await ValueAsync(_store.GetById("three")!), await ValueAsync(_store.GetById("four")!)));
            Assert.Equal(0, await ValueAsync(TraceRule("spans", search.NearQuery(), AlertMeasureKind.Count, 1)));
            _store.Delete("spans");
            _traces.FlushHotTier();
            _traces.WaitForFlushForTest();
        }

        await Check();
        var fired = Assert.Single(_sent);
        Assert.Equal(("three", 3, null), (fired.Rule.Id, fired.Value, fired.ReadNote));
        Assert.Equal((AlertState.Firing, AlertState.Ok), (State("three").State, State("four").State));
    }

    /// <summary>More traces than a rule on spans may read: there is no newest part of them it decides by.</summary>
    [Fact]
    public async Task A_count_of_traces_has_no_limit()
    {
        Spans(AlertEvaluator.MaxTraceSpans + 50);
        var reading = await Read(CountRule("all", new AlertTraceSearch { Name = "pay" }, 1));
        Assert.Equal((AlertReadRoad.Traces, false, null), (reading.Road, reading.Partial, reading.ReadNote));
        Assert.Equal(AlertEvaluator.MaxTraceSpans + 50, reading.Values.Single().Value);
    }

    [Fact]
    public async Task A_count_that_was_not_whole_is_asked_for_again_if_that_may_help_and_the_better_answer_is_taken()
    {
        static TraceCount Whole(long n) => new(n);
        static TraceCount Cut(long n)   => new(n, Stopped: true);
        static TraceCount Later(long n) => new(n, AskAgain: true);
        static TraceCount Lost(long n)  => new(n, Unreadable: true);
        var rule = CountRule("r", new AlertTraceSearch(), 1);

        foreach (var (asks, traces, why) in new (TraceCount[], long, string?)[]
                 {
                     ([Whole(7)],                        7,  null),
                     ([Later(7), Whole(10)],             10, null),
                     ([Later(7), Whole(5)],              5,  null),
                     ([Later(7), Later(9)],              9,  Unread),
                     ([Later(7), Later(5)],              7,  Unread),
                     ([Later(7), Cut(5)],                7,  Unread),
                     ([Later(7), Cut(9)],                9,  Late),
                     ([Lost(7)],                         7,  Unread),            // no read will have it
                     ([Cut(7)],                          7,  Late),              // there is no time for another
                     ([Cut(7) with { AskAgain = true }], 7,  Late + "; " + Unread),
                 })
        {
            var lists   = new PlannedCounts(asks);
            var reading = await Read(rule, Over(lists));
            Assert.Equal((asks.Length, traces, why), (lists.Asked, (long)reading.Values.Single().Value, reading.PartialReason));
            Assert.Equal((why is not null, why?.Contains(Unread) ?? false), (reading.Partial, reading.UnreadData));
            Assert.Equal(why is null ? null : why.Contains(Unread) ? why : "part of the window: " + why, reading.ReadNote);
        }
    }

    [Fact]
    public async Task A_second_count_that_fails_leaves_the_first_one_standing_and_is_said_in_the_log()
    {
        var rule = CountRule("r", new AlertTraceSearch(), 5);
        var ev   = Over(new PlannedCounts(new TraceCount(7, AskAgain: true)));   // and no answer for the second ask

        Assert.Equal(7, ValueOf(rule, await Read(rule, ev)));
        Assert.Empty(_log.Lines);   // a preview says it in its answer

        ev = Over(new PlannedCounts(new TraceCount(7, AskAgain: true)));
        await ev.EvaluateOnceAsync(_now);
        Assert.Equal((7, Unread), (Assert.Single(_sent).Value, _sent.Single().ReadNote));
        Assert.Single(_log.Lines, l => l.Contains("the second read failed", StringComparison.Ordinal));
    }

    /// <summary>
    /// WHAT WAS COUNTED OF A WINDOW IS THE LEAST THERE CAN BE. Past the threshold it is past it whatever the rest holds; short
    /// of it the rest may hold what is missing, so the rule keeps the state it had.
    /// </summary>
    [Theory]
    [InlineData(AlertComparator.GreaterOrEqual, 7, AlertState.Firing, AlertState.Firing, null)]
    [InlineData(AlertComparator.GreaterOrEqual, 8, AlertState.Firing, AlertState.Ok, "partial")]
    [InlineData(AlertComparator.LessThan,       7, AlertState.Ok,     AlertState.Ok, null)]
    [InlineData(AlertComparator.LessThan,       8, AlertState.Ok,     AlertState.Firing, "partial")]
    public async Task A_count_that_is_not_whole_decides_what_the_least_can(
        AlertComparator cmp, double threshold, AlertState before, AlertState whole, string? skipped)
    {
        CountRule("r", new AlertTraceSearch(), threshold, cmp);
        var ev = Over(new PlannedCounts(new TraceCount(9), new TraceCount(7, Unreadable: true), new TraceCount(7)));

        await ev.EvaluateOnceAsync(_now);
        Assert.Equal((before, null), Of(ev));
        await ev.EvaluateOnceAsync(_now.AddSeconds(15));
        Assert.Equal((before, skipped), Of(ev));
        await ev.EvaluateOnceAsync(_now.AddSeconds(30));
        Assert.Equal((whole, null), Of(ev));
    }

    [Fact]
    public async Task A_count_ends_when_the_rules_budget_does_and_says_that_it_did()
    {
        Spans(3);
        _traces.FlushHotTier();
        _traces.WaitForFlushForTest();
        Spans(2);   // these are in memory, and no time is asked for them
        var rule = CountRule("r", new AlertTraceSearch(), 3);
        Assert.Equal(5, await ValueAsync(rule));
        _evaluator.RuleEvaluationBudget = TimeSpan.Zero;

        var reading = await Read(rule);
        Assert.Equal((2, Late, false), (reading.Values.Single().Value, reading.PartialReason, reading.OutOfTime));
        Assert.Equal(double.NaN, ValueOf(rule, reading));

        await Check();
        Assert.Empty(_sent);
        Assert.Equal((AlertState.Ok, "partial"), Of(_evaluator));
        Assert.Single(_log.Lines, l => l.Contains(Late, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(QueryAvailability.Loading)]
    [InlineData(QueryAvailability.Degraded)]
    [InlineData(QueryAvailability.Closed)]
    public async Task A_rule_that_counts_traces_is_passed_by_while_their_list_cannot_answer(QueryAvailability now)
    {
        CountRule("r", new AlertTraceSearch(), 1);
        var ev = Over(new PlannedCounts { Availability = now });
        await ev.EvaluateOnceAsync(_now);
        Assert.Equal((AlertState.Ok, now.ToString().ToLowerInvariant()), Of(ev));
    }

    /// <summary>A search this build refuses may be there: saved by a later one, before a rollback.</summary>
    [Fact]
    public async Task A_search_that_is_refused_is_said_in_the_rules_state_and_counts_nothing()
    {
        Spans(3);
        var rule = CountRule("r", new AlertTraceSearch { Status = "Slow" }, 0);
        const string Refusal = "status \"Slow\" is none of Unset, Ok and Error";
        Assert.Equal(Refusal, (await Read(rule)).Error);
        await Check();
        Assert.Empty(_sent);
        Assert.Equal(Refusal, State("r").Error);
    }

    [Fact]
    public async Task A_history_counts_the_traces_of_each_of_its_windows()
    {
        Spans(3);
        Spans(2, agoMs: 35 * 60_000);
        var b = await _evaluator.BacktestAsync(CountRule("r", new AlertTraceSearch { Service = "checkout" }, 2), TimeSpan.FromHours(1));
        Assert.Equal((TimeSpan.FromMinutes(10), false, null), (b.Step, b.Partial, b.Error));
        Assert.Equal([0d, 0d, 2d, 0d, 0d, 3d], b.Points.OrderBy(p => p.At).Select(p => p.Value));
        Assert.Equal(2, b.Firings);
    }

    [Fact]
    public async Task A_rule_that_counts_traces_goes_on_after_a_restart()
    {
        Spans(3);
        CountRule("r", new AlertTraceSearch { Name = "pay", MinDurationMs = 0.5 }, 3);
        await Check();
        Assert.Single(_sent);
        await RestartReadingTheRules();
        await Check();
        Assert.Single(_sent);
        Assert.Equal((AlertState.Firing, 3), (State("r").State, State("r").LastValue));
    }

    /// <summary>
    /// A notification says what is counted in the words of the list of rules, and nothing of the query an earlier release would
    /// read.
    /// </summary>
    [Theory]
    [InlineData(false, "traces: “pay” · checkout · Error · 200–500 ms · 5xx")]
    [InlineData(true,  "traces")]
    public async Task A_notification_of_a_count_of_traces_says_which(bool isOfAll, string said)
    {
        var search = isOfAll ? new AlertTraceSearch() : new AlertTraceSearch
        {
            Name = "pay", Service = "checkout", Status = "Error", MinDurationMs = 200, MaxDurationMs = 500, HttpStatus = "5xx",
        };
        var wire = new Recorder();
        await new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire).DispatchAsync(new AlertFiredEvent
        {
            Rule = new AlertRule
            {
                Id = "r", Name = "r", Source = AlertSource.Trace, Service = "checkout", TraceSearch = search, Filter = search.NearQuery(),
                Measure = new AlertMeasure(), Channels = [new WebhookChannel { Url = "https://webhook.invalid/hook" }],
            },
            State = AlertState.Firing, Value = 12, At = _now,
        });
        var body    = Assert.Single(wire.Sent).Body;
        var message = body.GetProperty("message").GetString()!.ReplaceLineEndings("\n").Split('\n');
        Assert.Equal("traces", body.GetProperty("rule").GetProperty("measure").GetString());
        Assert.Single(message, said);
        Assert.DoesNotContain(message, l => l.StartsWith("filter:", StringComparison.Ordinal) || l.StartsWith("service:", StringComparison.Ordinal));
    }

    private AlertRule CountRule(string id, AlertTraceSearch search, double threshold, AlertComparator cmp = AlertComparator.GreaterOrEqual) => Save(new AlertRule
    {
        Id = id, Name = id, Source = AlertSource.Trace, TraceSearch = search, Filter = search.NearQuery(), Measure = new AlertMeasure(),
        Comparator = cmp, Threshold = threshold, Window = TimeSpan.FromMinutes(10), For = TimeSpan.Zero, Cooldown = TimeSpan.Zero,
    });

    /// <summary>The state of the one rule there is, and why its last check passed it by.</summary>
    private static (AlertState State, string? Skipped) Of(AlertEvaluator ev) => (ev.GetStates().Single().State, ev.GetStates().Single().Skipped?.Reason);

    private AlertEvaluator Over(ITraceSummaryProvider lists)
    {
        var ev = NewEvaluator(lists: lists);
        _more.Add(ev);
        return ev;
    }

    /// <summary>
    /// A trace a minute old: a root of <c>web</c> that did not fail, and under it as many spans of <c>payments</c> as
    /// <paramref name="failed"/> says, which did.
    /// </summary>
    private void WholeTrace(string name, int failed)
    {
        ulong root  = ++_nextId;
        long  start = (_now.ToUnixTimeMilliseconds() - 60_000L - (long)root) * 1_000_000L;
        Write(root, default, name, "web", SpanStatusCode.Ok);
        for (int i = 0; i < failed; i++) Write(++_nextId, new SpanId(root), "charge", "payments", SpanStatusCode.Error);

        void Write(ulong id, SpanId parent, string spanName, string service, SpanStatusCode status) => Assert.True(_traces.WriteSpan(new SpanIngestItem
        {
            TraceId = new TraceId(0, root), SpanId = new SpanId(id), ParentSpanId = parent, StartTimeUnixNano = start, DurationNanos = 5_000_000L,
            Name = spanName, ServiceName = service, Kind = SpanKind.Server, Status = status,
        }));
    }

    /// <summary>A list of traces that counts them as a test says, ask by ask, and fails at the one after.</summary>
    private sealed class PlannedCounts(params TraceCount[] counts) : ITraceSummaryProvider
    {
        public int Asked;
        public QueryAvailability Availability { get; init; } = QueryAvailability.Available;

        public Task<TraceCount> CountTracesAsync(
            TraceListFilter filter, DateTimeOffset from, DateTimeOffset to, CancellationToken soon = default, CancellationToken ct = default) =>
            Asked < counts.Length ? Task.FromResult(counts[Asked++]) : Task.FromException<TraceCount>(new IOException($"ask {++Asked} failed"));

        public Task<TraceListPage> GetTraceListAsync(
            DateTimeOffset from, DateTimeOffset to, string? serviceName, string? spanName, SpanStatusCode? status, long? minDurationNanos,
            long? maxDurationNanos, int limit, HttpStatusRange? httpStatus = null, CancellationToken soon = default, CancellationToken ct = default) =>
            throw new InvalidOperationException("not expected");

        public Task<TraceVolume> GetTraceVolumeAsync(DateTimeOffset from, DateTimeOffset to, int buckets, CancellationToken ct = default) =>
            throw new InvalidOperationException("not expected");
    }
}
