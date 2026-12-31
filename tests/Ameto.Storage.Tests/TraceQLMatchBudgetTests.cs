using System.Buffers;
using System.Diagnostics;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// THE TIME ONE QUERY MAY SPEND MATCHING REGULAR EXPRESSIONS (<see cref="TraceQLMatchBudget"/>, round 2
/// of Д4.1): every match is inside its own clock, 250 ms, and a pattern can stay inside it and still be
/// slow — <c>.*a.{0,800}b.*</c> takes milliseconds on a value of 4 KB, tens of them on 10 KB — so the sum
/// of a query's matches is bounded too. And the token a query runs under is asked between spans, where a page that is slow to
/// match spends its time, and while the store hands its spans over.
///
/// <para>The sums are read off a <see cref="TickingClock"/>, which moves one step at every reading, so a
/// match — timed by two readings — costs exactly one step on any machine. One test reads the wall clock:
/// the scenario itself, with a pattern that is really slow.</para>
/// </summary>
public sealed class TraceQLMatchBudgetTests
{
    private readonly ITestOutputHelper _out;
    public TraceQLMatchBudgetTests(ITestOutputHelper output) => _out = output;

    private static readonly DateTimeOffset Base     = new(2026, 8, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly long           BaseNano = Base.ToUnixTimeMilliseconds() * 1_000_000L;
    private static readonly DateTimeOffset From     = Base.AddHours(-1);
    private static readonly DateTimeOffset To       = Base.AddHours(1);

    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(10);

    // ── The sum ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// PAST THE LIMIT, ALL TOGETHER, THE QUERY ENDS IN WORDS: the first sum of 10 ms matches past 1 s is
    /// the 101st, and the words say the limit, the values matched, the slowest match and what to change.
    /// The attribute is read by the shared walk of the span's map (<see cref="SpanPredicateEvaluator"/>'s
    /// own node for a pattern). Both clock frequencies: a limit kept in TimeSpan ticks is a limit in
    /// timestamps only where they are the same thing (1e7, Windows), and a hundredth of itself on Linux.
    /// </summary>
    [Theory]
    [InlineData(ManualTimeProvider.NanosecondFrequency)]
    [InlineData(ManualTimeProvider.TickFrequency)]
    public async Task A_query_whose_matches_take_longer_than_its_budget_all_together_is_ended_in_words(long frequency)
    {
        var blob   = Blob(("db.statement", "SELECT id FROM orders"));
        var spans  = new Spans(Many(1_000, i => Span(i, blob)));
        var budget = new TraceQLMatchBudget(TimeSpan.FromSeconds(1), new TickingClock(Step, frequency));
        var walk   = new SpanPredicateEvaluator(TraceQLParser.Parse("""{ .db.statement =~ "SELECT.*" }"""), budget);

        var ex = await Assert.ThrowsAsync<TraceQLException>(() =>
            TraceQLExecutor.ExecuteAsync(spans, walk, From, To, 1_000, CancellationToken.None));

        _out.WriteLine(ex.Message);
        Assert.Equal(101, budget.MatchesForTest);
        Assert.Equal(
            "The regular expressions of this query ran longer than 1 s in all, over 101 matches, and the query was stopped; "
          + "the slowest match, 10 ms, was \"SELECT.*\" on a value of 21 characters. A long counted repetition after .* — "
          + ".*a.{0,800}b.* — makes a pattern slow on long values: write it without one, or narrow the query with "
          + "conditions that need no pattern — service, name, duration — so that fewer values are matched",
            ex.Message);
    }

    /// <summary>
    /// THE SLOWEST MATCH IS NAMED, whichever pattern crossed the line: a query of two patterns, whose
    /// slow one is matched first and the quick one crosses. A limit in milliseconds is said in them.
    /// </summary>
    [Fact]
    public void The_words_name_the_slowest_match_and_not_the_one_that_crossed_the_line()
    {
        var clock  = new SteppedClock();
        var budget = new TraceQLMatchBudget(TimeSpan.FromMilliseconds(250), clock);
        var walk   = new SpanPredicateEvaluator(
            TraceQLParser.Parse("""{ name =~ "GET.*" && service =~ "check.*" }"""), budget);

        clock.Steps.Enqueue(TimeSpan.FromMilliseconds(200));   // the name: 200 ms
        clock.Steps.Enqueue(TimeSpan.FromMilliseconds(30));    // the service: 30 ms — 230 in all
        Assert.Equal(true, walk.Evaluate(Span(1)));
        clock.Steps.Enqueue(TimeSpan.FromMilliseconds(15));    // the name again: 245
        clock.Steps.Enqueue(TimeSpan.FromMilliseconds(40));    // the service: 285, past 250

        var ex = Assert.Throws<TraceQLException>(() => walk.Evaluate(Span(2)));
        _out.WriteLine(ex.Message);
        Assert.StartsWith(
            "The regular expressions of this query ran longer than 250 ms in all, over 4 matches, and the query was stopped; "
          + "the slowest match, 200 ms, was \"GET.*\" on a value of 11 characters.",
            ex.Message);
    }

    /// <summary>
    /// THE WORDS COUNT MATCHES, NOT VALUES, AND A MATCH UNDER A MILLISECOND IS SAID SO: one name matched by
    /// two patterns is two matches, and a slowest match of 0.6 ms is "under 1 ms", not "0 ms" — 5 s spent
    /// by thousands of quick matches. A slowest match of exactly 1 ms is said as one.
    /// </summary>
    [Theory]
    [InlineData(600, "under 1 ms")]
    [InlineData(1_000, "1 ms")]
    public void The_words_count_matches_and_say_a_match_under_a_millisecond_so(int microseconds, string said)
    {
        var clock  = new SteppedClock();
        var budget = new TraceQLMatchBudget(TimeSpan.FromMilliseconds(1), clock);
        var walk   = new SpanPredicateEvaluator(
            TraceQLParser.Parse("""{ name =~ "GET.*" && name =~ ".*orders" }"""), budget);

        clock.Steps.Enqueue(TimeSpan.FromMicroseconds(microseconds));   // "GET.*" on the name: not past 1 ms
        clock.Steps.Enqueue(TimeSpan.FromMicroseconds(600));            // ".*orders" on the same name: past it

        var ex = Assert.Throws<TraceQLException>(() => walk.Evaluate(Span(1)));
        _out.WriteLine(ex.Message);
        Assert.StartsWith(
            "The regular expressions of this query ran longer than 1 ms in all, over 2 matches, and the query was stopped; "
          + $"the slowest match, {said}, was \"GET.*\" on a value of 11 characters.",
            ex.Message);
    }

    /// <summary>
    /// ONE BUDGET PER QUERY, NOT PER PARSED FILTER: the alerts keep a rule's parsed filter from one check
    /// to the next, so two evaluators of one filter each have a budget of their own — unless they are
    /// handed one, as the pages of one TraceQL stream are, and then the sum runs across them.
    /// </summary>
    [Fact]
    public async Task Each_evaluator_of_a_parsed_filter_has_a_budget_of_its_own_unless_it_is_handed_one()
    {
        var filter = TraceQLParser.Parse("""{ name =~ "GET.*" }""");
        var one    = new SpanPredicateEvaluator(filter);
        var two    = new SpanPredicateEvaluator(filter);
        Assert.NotNull(one.Budget);
        Assert.NotNull(two.Budget);
        Assert.NotSame(one.Budget, two.Budget);

        // Pages of 60 spans, each 600 ms of 10 ms matches, under a shared second: the first is read
        // whole, the second ends at the 101st match of the two.
        var spans  = new Spans(Many(60, i => Span(i)));
        var budget = new TraceQLMatchBudget(TimeSpan.FromSeconds(1), new TickingClock(Step));
        var first  = new SpanPredicateEvaluator(filter, budget);
        var second = new SpanPredicateEvaluator(filter, budget);
        Assert.Same(budget, first.Budget);

        var page = await TraceQLExecutor.ExecuteAsync(spans, first, From, To, 100, CancellationToken.None);
        Assert.Equal(60, page.Rows.Count);
        await Assert.ThrowsAsync<TraceQLException>(() =>
            TraceQLExecutor.ExecuteAsync(spans, second, From, To, 100, CancellationToken.None));
        Assert.Equal(101, budget.MatchesForTest);
    }

    /// <summary>
    /// ONE BUDGET FOR A QUERY'S PAGES, HANDED IN FROM OUTSIDE THE ENGINE: the public page in nanoseconds that
    /// takes a <see cref="TraceQLMatchBudget"/> times its matches against it, inside the scan — of a store that
    /// only searches, and of both of the engine's tiers — so a caller paging one query (the MCP trace search)
    /// matches for the budget's limit in all, not for that long a page. Pages of 60 spans, each 600 ms of 10 ms
    /// matches, under a shared second: the first is read whole, the second ends at the 101st match of the two.
    /// Null is a budget of the page's own: two more pages are read whole, and the one handed in before is not
    /// charged.
    /// </summary>
    [Theory]
    [InlineData("search")]    // a store that only searches: the scan over its search
    [InlineData("hot")]       // the engine's spans not yet flushed
    [InlineData("segment")]   // the engine's segment
    public async Task The_pages_of_one_query_handed_one_budget_match_for_its_limit_together(string store)
    {
        string dir = Path.Combine(Path.GetTempPath(), "ameto-matchbudget-" + Guid.NewGuid().ToString("N"));
        TraceStorageEngine? engine = null;
        try
        {
            // Each of a name of its own: a pattern is matched with each text of a page once, and not with each span.
            var spans = Many(60, i => Span(i, name: $"GET /order{i:D2}"));
            ITraceProvider provider = new Spans(spans);
            if (store != "search")
            {
                engine = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
                foreach (var s in spans)
                    Assert.True(engine.WriteSpan(new SpanIngestItem
                    {
                        TraceId = s.TraceId, SpanId = s.SpanId, StartTimeUnixNano = s.StartTimeUnixNano,
                        DurationNanos = s.DurationNanos, Name = s.Name, ServiceName = s.ServiceName,
                        Kind = s.Kind, Status = s.Status,
                    }));
                if (store == "segment")
                {
                    engine.FlushHotTier();
                    engine.WaitForFlushForTest();
                    Assert.Equal(1, engine.ColdSegmentCountForTest);
                }
                provider = engine;
            }

            var  filter = TraceQLParser.Parse("""{ name =~ "GET.*" }""");
            long from   = SpanScan.NanosOf(From);
            long to     = SpanScan.NanosOf(To);
            var  budget = new TraceQLMatchBudget(TimeSpan.FromSeconds(1), new TickingClock(Step));

            var first = await TraceQLExecutor.ExecuteAsync(provider, filter, from, to, 100, default, budget, CancellationToken.None);
            Assert.Equal(60, first.Rows.Count);
            Assert.Equal(60, budget.MatchesForTest);

            var ex = await Assert.ThrowsAsync<TraceQLException>(() =>
                TraceQLExecutor.ExecuteAsync(provider, filter, from, to, 100, default, budget, CancellationToken.None));
            _out.WriteLine(ex.Message);
            Assert.Equal(101, budget.MatchesForTest);
            Assert.StartsWith(
                "The regular expressions of this query ran longer than 1 s in all, over 101 matches, and the query was stopped",
                ex.Message);

            for (int page = 1; page <= 2; page++)
            {
                var own = await TraceQLExecutor.ExecuteAsync(provider, filter, from, to, 100, default, null, CancellationToken.None);
                Assert.Equal(60, own.Rows.Count);
            }
            Assert.Equal(101, budget.MatchesForTest);
        }
        finally
        {
            engine?.Dispose();
            TestDataDirectory.Delete(dir);
        }
    }

    /// <summary>
    /// ONLY A FILTER WITH A PATTERN IS TIMED, wherever under its connectives the pattern stands; a string
    /// with no metacharacter is no pattern, and a filter of none has no budget to set at every span.
    /// </summary>
    [Theory]
    [InlineData("""{ name = "GET /orders" }""",                                      false)]
    [InlineData("""{ name =~ "GET /orders" }""",                                     false)]
    [InlineData("""{ duration > 1ms && (status = error || !(kind = server)) }""",    false)]
    [InlineData("""{ name =~ "GET.*" }""",                                           true)]
    [InlineData("""{ name =~ "GET.*" && duration > 1ms }""",                         true)]
    [InlineData("""{ duration > 1ms && name =~ "GET.*" }""",                         true)]
    [InlineData("""{ duration > 1ms || .db.statement !~ "select.*" }""",             true)]
    [InlineData("""{ .db.statement !~ "select.*" || duration > 1ms }""",             true)]
    [InlineData("""{ !(duration > 1ms || service =~ "check.*") }""",                 true)]
    public void Only_a_filter_with_a_pattern_is_timed(string query, bool timed) =>
        Assert.Equal(timed, new SpanPredicateEvaluator(TraceQLParser.Parse(query)).Budget is not null);

    /// <summary>
    /// A BUDGET IS CURRENT FOR ONE SPAN'S EVALUATION AND NO LONGER — on the way out of a match that ended
    /// the query too — so a pattern evaluated with no evaluator around it is timed by its own clock alone,
    /// and charges no budget a page on the same thread left behind.
    /// </summary>
    [Fact]
    public void A_budget_is_current_for_one_span_and_no_longer()
    {
        var budget = new TraceQLMatchBudget(TimeSpan.FromMilliseconds(25), new TickingClock(Step));
        var filter = TraceQLParser.Parse("""{ name =~ "GET.*" }""");
        var walk   = new SpanPredicateEvaluator(filter, budget);

        Assert.Null(TraceQLMatchBudget.Current);
        Assert.Equal(true, walk.Evaluate(Span(1)));
        Assert.Null(TraceQLMatchBudget.Current);
        Assert.Equal(1, budget.MatchesForTest);

        Assert.Equal(true, filter.Evaluate(Span(1)));   // no evaluator around it
        Assert.Equal(1, budget.MatchesForTest);

        Assert.Equal(true, walk.Evaluate(Span(2)));      // 20 ms
        Assert.Throws<TraceQLException>(() => walk.Evaluate(Span(3)));   // 30 ms, past 25
        Assert.Null(TraceQLMatchBudget.Current);
    }

    /// <summary>
    /// A SPAN A CALLER OUTSIDE THE ENGINE EVALUATES ITSELF IS TIMED AGAINST THE BUDGET IT HOLDS
    /// (<see cref="TraceQLMatchBudget.Evaluate"/>) — the MCP trace search reads each trace it meets
    /// whole, span by span, against the budget its pages charge: the answer is the predicate's, every
    /// match is charged, one past the limit ends the query in the budget's words, and the budget is
    /// current for that span alone — the one current before, a page's on the same thread, is put back,
    /// on the way out of a match that ended the query too, and charged nothing. A filter with no
    /// pattern charges nothing.
    /// </summary>
    [Fact]
    public void A_span_evaluated_against_a_budget_is_charged_to_it_alone_and_the_one_before_is_put_back()
    {
        var budget = new TraceQLMatchBudget(TimeSpan.FromMilliseconds(25), new TickingClock(Step));
        var filter = TraceQLParser.Parse("""{ name =~ "GET.*" }""");

        Assert.Equal(true, budget.Evaluate(filter, Span(1)));
        Assert.Equal(false, budget.Evaluate(TraceQLParser.Parse("""{ name =~ "POST.*" }"""), Span(2)));
        Assert.Null(TraceQLMatchBudget.Current);
        Assert.Equal(2, budget.MatchesForTest);

        var page  = new TraceQLMatchBudget(TimeSpan.FromHours(1), new TickingClock(Step));
        var outer = TraceQLMatchBudget.Enter(page);
        try
        {
            var ex = Assert.Throws<TraceQLException>(() => budget.Evaluate(filter, Span(3)));   // 30 ms, past 25
            _out.WriteLine(ex.Message);
            Assert.StartsWith("The regular expressions of this query ran longer than 25 ms in all, over 3 matches", ex.Message);
            Assert.Same(page, TraceQLMatchBudget.Current);
        }
        finally { TraceQLMatchBudget.Leave(outer); }
        Assert.Null(TraceQLMatchBudget.Current);
        Assert.Equal(0, page.MatchesForTest);
        Assert.Equal(3, budget.MatchesForTest);

        Assert.Equal(true, budget.Evaluate(TraceQLParser.Parse("""{ name = "GET /orders" }"""), Span(4)));
        Assert.Equal(3, budget.MatchesForTest);

        // No span, no predicate: refused before the budget is made current.
        Assert.Throws<ArgumentNullException>("span", () => budget.Evaluate(filter, null!));
        Assert.Throws<ArgumentNullException>("predicate", () => budget.Evaluate(null!, Span(5)));
        Assert.Null(TraceQLMatchBudget.Current);
        Assert.Equal(3, budget.MatchesForTest);
    }

    /// <summary>
    /// THE WAIT FOR ANOTHER QUERY'S MATCH OF THE SAME PREDICATE IS NOT CHARGED. An alert rule's check and its preview
    /// share one, and match one at a time. The other match is the lock held here, for ten seconds of the budget's clock,
    /// while this query stands at it: charged, they would end a query that has matched for no time at all.
    /// </summary>
    [Fact]
    public void The_wait_for_another_querys_match_of_the_same_pattern_is_not_charged()
    {
        var clock   = new ManualTimeProvider();
        var budget  = new TraceQLMatchBudget(TimeSpan.FromSeconds(5), clock);
        var pattern = new RegexPredicate(RegexTarget.Name, null, "GET.*", negated: false);
        var walk    = new SpanPredicateEvaluator(pattern, budget);

        bool?      answer = null;
        Exception? ended  = null;
        var query = new Thread(() =>
        {
            try { answer = walk.Evaluate(Span(1)); }
            catch (Exception ex) { ended = ex; }
        }) { IsBackground = true };
        bool waited;
        using (pattern.MatchLockForTest.EnterScope())
        {
            query.Start();
            waited = SpinWait.SpinUntil(() => (query.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(30));
            clock.Advance(TimeSpan.FromSeconds(10));
        }
        Assert.True(query.Join(TimeSpan.FromSeconds(30)), "the query did not come back from the lock");

        Assert.True(waited, "setup: the query did not come to the lock");
        Assert.Null(ended);
        Assert.Equal(true, answer);
        Assert.Equal((1L, TimeSpan.Zero), (budget.MatchesForTest, budget.SpentForTest));
    }

    /// <summary>
    /// THE SCENARIO, ON THE WALL CLOCK: a pattern well inside its 250 ms on each value — a few
    /// milliseconds on 4 KB of a's — over two thousand spans, seconds of matching. The query is ended once
    /// its matches pass the budget, a fraction of a second here, and not after the last span.
    /// <para>The pattern's first match builds its matcher's states: 100 to 280 ms on a busy machine, near
    /// the clock of one match, which this test is not about. So the parsed filter is warmed first (<see
    /// cref="Warm"/>), and the matches timed are the ones a long query is made of.</para>
    /// <para><b>Either ending is the scenario's</b>: the budget's words — or, when a pause of the machine (a
    /// collection, the six test assemblies of a CI run on two cores) stretches one match past its own
    /// 250 ms, or no warm-up got through, the words of that one match. What is asserted is what the test is
    /// about: the query stopped long before its last span — by the time it took, and by the matches it
    /// made.</para>
    /// </summary>
    [Fact]
    public async Task A_pattern_inside_its_clock_over_many_spans_is_stopped_at_the_budget_not_after_the_last()
    {
        const string Slow = ".*a.{0,800}b.*";
        var blob   = Blob(("db.statement", new string('a', 4_096)));
        var spans  = new Spans(Many(2_000, i => Span(i, blob)));
        var filter = TraceQLParser.Parse("{ .db.statement =~ \"" + Slow + "\" }");
        Warm(filter, Span(0, blob));
        var budget = new TraceQLMatchBudget(TimeSpan.FromMilliseconds(300), TimeProvider.System);
        var walk   = new SpanPredicateEvaluator(filter, budget);

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<TraceQLException>(() =>
            TraceQLExecutor.ExecuteAsync(spans, walk, From, To, 1_000, CancellationToken.None));
        sw.Stop();

        _out.WriteLine($"{budget.MatchesForTest} matches, {budget.SpentForTest.TotalMilliseconds:0} ms of matching, "
                     + $"{sw.ElapsedMilliseconds} ms in all: {ex.Message}");
        Assert.True(
            ex.Message.StartsWith("The regular expressions of this query ran longer than 300 ms in all", StringComparison.Ordinal)
         || ex.Message.StartsWith($"The regular expression \"{Slow}\" ran longer than 250 ms on one value", StringComparison.Ordinal),
            ex.Message);
        Assert.Contains($"\"{Slow}\"", ex.Message);
        Assert.Contains("value of 4096 characters", ex.Message);
        Assert.True(budget.MatchesForTest < spans.Count, $"{budget.MatchesForTest} matches of {spans.Count} spans");
        // The budget, one match past it and the page's own work — generous for a two-core runner: the
        // whole page is two thousand matches, seconds to tens of seconds.
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"the query took {sw.Elapsed}");
    }

    /// <summary>
    /// Runs a parsed filter's first match, which builds its pattern's states, on an evaluator — and so a
    /// budget — of its own. A first match cut by the clock of one match keeps the states it built, and the
    /// next try goes on from them: a few tries at most, on the busiest machine. Past five the test goes on
    /// unwarmed, and takes the ending that may then come — the clock of one match.
    /// </summary>
    private static void Warm(SpanPredicate filter, SpanRecord span)
    {
        for (int tries = 1; tries <= 5; tries++)
        {
            try { new SpanPredicateEvaluator(filter).Evaluate(span); return; }
            catch (TraceQLException) { }
        }
    }

    // ── The token, between spans ─────────────────────────────────────────────────

    /// <summary>
    /// A PAGE ASKS ITS TOKEN AT EVERY SPAN IT MATCHES: the filter is matched inside the scan (Д1), span by span,
    /// and a client that went away part-way through stops the page before its next match — the tenth span is
    /// handed over after the token was cancelled, and is not matched.
    /// </summary>
    [Fact]
    public async Task A_page_asks_its_token_at_every_span_it_matches()
    {
        using var cts = new CancellationTokenSource();
        var spans = new Spans(Many(500, i => Span(i)));
        spans.OnHand = () => { if (spans.Handed == 10) cts.Cancel(); };
        var walk  = new SpanPredicateEvaluator(TraceQLParser.Parse("""{ name =~ "GET.*" }"""));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TraceQLExecutor.ExecuteAsync(spans, walk, From, To, 100, cts.Token));
        Assert.Equal(9, walk.Budget!.MatchesForTest);
    }

    /// <summary>
    /// A SPAN AGGREGATION ASKS ITS TOKEN AT EVERY SPAN — an alert rule's budget is that token: cancelled
    /// as the 11th span is handed over, the read takes no 12th, and does not match the 11th.
    /// </summary>
    [Fact]
    public async Task A_span_aggregation_asks_its_token_at_every_span()
    {
        using var cts = new CancellationTokenSource();
        var spans = new Spans(Many(500, i => Span(i)));
        spans.OnHand = () => { if (spans.Handed == 11) cts.Cancel(); };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TraceQLExecutor.AggregateAsync(
            spans, TraceQLParser.Parse("""{ name =~ "GET.*" }"""), From, To, [], spanLimit: 1_000, groupLimit: 10,
            ct: cts.Token));
        Assert.Equal(11, spans.Handed);
    }

    /// <summary>
    /// THE STORE ASKS TOO, WHILE IT HANDS SPANS OVER — the hot tier, and a segment's matches after the
    /// segment's own look before it is read — every <see cref="TraceStorageEngine.CancelStride"/> spans:
    /// a caller that does not ask, and cancels after the first span, gets no more than that many.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_span_search_asks_its_token_while_it_hands_spans_over(bool flushed)
    {
        string dir = Path.Combine(Path.GetTempPath(), "ameto-matchbudget-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var engine = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
            for (int i = 1; i <= 1_000; i++)
                Assert.True(engine.WriteSpan(new SpanIngestItem
                {
                    TraceId = new TraceId(0xB0D6E7, (ulong)i), SpanId = new SpanId((ulong)i),
                    StartTimeUnixNano = BaseNano + i * 1_000_000L, DurationNanos = 1_000_000L,
                    Name = "GET /orders", ServiceName = "checkout", Kind = SpanKind.Server, Status = SpanStatusCode.Ok,
                }));
            if (flushed)
            {
                engine.FlushHotTier();
                engine.WaitForFlushForTest();
                Assert.Equal(1, engine.ColdSegmentCountForTest);
            }

            using var cts = new CancellationTokenSource();
            int handed = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var _ in engine.SearchSpansAsync(From, To, limit: 5_000, ct: cts.Token))
                    if (++handed == 1) cts.Cancel();
            });
            _out.WriteLine($"{(flushed ? "a segment" : "the hot tier")}: {handed} spans handed over");
            Assert.InRange(handed, 1, TraceStorageEngine.CancelStride);
        }
        finally
        {
            TestDataDirectory.Delete(dir);
        }
    }

    // ── Fixtures ─────────────────────────────────────────────────────────────────

    private static SpanRecord[] Many(int count, Func<ulong, SpanRecord> span)
    {
        var spans = new SpanRecord[count];
        for (int i = 0; i < count; i++) spans[i] = span((ulong)(i + 1));
        return spans;
    }

    private static SpanRecord Span(ulong id, byte[]? blob = null, string name = "GET /orders") => new()
    {
        TraceId           = new TraceId(0xB0D6E7, id),
        SpanId            = new SpanId(id),
        StartTimeUnixNano = BaseNano + (long)id * 1_000_000L,
        DurationNanos     = 5_000_000,
        Name              = name,
        ServiceName       = "checkout",
        Kind              = SpanKind.Server,
        Status            = SpanStatusCode.Ok,
        AttributesBytes   = blob ?? [],
    };

    /// <summary>A span's attribute map of text values, as msgpack.</summary>
    private static byte[] Blob(params (string Key, string Value)[] attrs)
    {
        var buf = new ArrayBufferWriter<byte>(64);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(attrs.Length);
        foreach (var (key, value) in attrs) { w.Write(key); w.Write(value); }
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    /// <summary>A clock that moves one <paramref name="step"/> at every reading: a match, timed by two readings, costs one step.</summary>
    private sealed class TickingClock(TimeSpan step, long frequency = ManualTimeProvider.NanosecondFrequency) : TimeProvider
    {
        private readonly long _stamps = (long)((Int128)step.Ticks * frequency / TimeSpan.TicksPerSecond);
        private long _now;

        public override long TimestampFrequency => frequency;
        public override long GetTimestamp() => Interlocked.Add(ref _now, _stamps);
    }

    /// <summary>A clock whose readings move by the steps queued, one at each match's end: each match costs the step queued for it.</summary>
    private sealed class SteppedClock : TimeProvider
    {
        public readonly Queue<TimeSpan> Steps = new();
        private long _now;
        private bool _inMatch;

        public override long TimestampFrequency => ManualTimeProvider.NanosecondFrequency;

        public override long GetTimestamp()
        {
            if (_inMatch) _now += Steps.Dequeue().Ticks * 100;   // ticks to nanoseconds
            _inMatch = !_inMatch;
            return _now;
        }
    }

    /// <summary>A store of the spans given, handed over in their order, counted; a hook at each.</summary>
    private sealed class Spans(SpanRecord[] spans) : ITraceProvider
    {
        public int     Handed;
        public Action? OnHand;

        public int Count => spans.Length;

        public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null,
            SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null,
            short? httpStatusCode = null, int limit = 200, IReadOnlyList<AttrHint>? attrHints = null,
            bool rootOnly = false, SpanScanFloor? scanFloor = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            foreach (var s in spans)
            {
                Handed++;
                OnHand?.Invoke();
                yield return s;
            }
        }
    }
}
