using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Alerts;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Ameto.Testing;

namespace Ameto.Integration.Tests;

/// <summary>
/// A saved log rule compiles its filter once and runs that between its checks, until its filter is edited; the filters'
/// regex cache may let go of a pattern, the rule does not, so a pattern whose automaton has grown is not built and grown
/// again at every check. A filter that compares <c>@t</c> to a literal is the one not kept. What the rule kept goes when
/// it is edited, disabled or deleted. The editor's preview and history check read a draft, which may carry the saved
/// rule's id with a filter that is not saved: they keep nothing, and a history check compiles its filter once for all its
/// windows.
///
/// <para>Each check is seen where it reaches the store: the filter it hands the query executor, which runs a prepared
/// filter compiled from the request's own text as it is.</para>
/// </summary>
public sealed class AlertRuleFilterTests : IAsyncLifetime
{
    private const int    Events = 30;
    private const string Count1 = "@l = 'Error' and regexMatch(@mt, 'e(v)t')";
    private const string Count2 = "@l = 'Error' and regexMatch(@mt, 'ev(t)')";

    /// <summary>With the spaces a select drops: the rule's filter is compiled from the text the select runs.</summary>
    private const string Measured = "regexMatch(@mt, '(ev)t')  ";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "Ameto-alertfilter-" + Guid.NewGuid().ToString("N"));
    private StorageEngine  _engine    = null!;
    private AlertRuleStore _store     = null!;
    private AlertEvaluator _evaluator = null!;
    private Recording      _query     = null!;

    public async Task InitializeAsync()
    {
        string dataDir  = Path.Combine(_root, "data");
        string alertDir = Path.Combine(_root, "alerts");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(alertDir);

        var opts = new ServerOptions { DataDirectory = dataDir };
        _engine = new StorageEngine(
            Options.Create(opts),
            new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance);
        _engine.IndexSinkFactory = static (c, t) => new SegmentIndexBuilder(c, 5, t);
        await _engine.CatalogLoaded.WaitAsync(TimeSpan.FromSeconds(60));

        long baseTicks = DateTimeOffset.UtcNow.AddMinutes(-10).UtcTicks;
        for (int i = 0; i < Events; i++)
        {
            byte[] payload = [0x81, 0xA1, (byte)'k', (byte)i];    // msgpack {"k": i}
            Assert.True(_engine.TryWrite(new LogEventHeader
            {
                TimestampUtcTicks        = baseTicks + i * TimeSpan.TicksPerSecond,
                Level                    = LogLevel.Error,
                MessageTemplatePoolIndex = _engine.TemplatePool.Intern("evt {k}"),
                ServiceNamePoolIndex     = _engine.TemplatePool.Intern("checkout"),
            }, payload));
        }
        await _engine.FlushHotTierAsync();

        _query = new Recording(new QueryExecutor(_engine, new SegmentIndexReaderFactory(), NullLogger<QueryExecutor>.Instance));
        _store = new AlertRuleStore(alertDir, new NoopProtector(), NullLogger<AlertRuleStore>.Instance);
        _evaluator = new AlertEvaluator(
            _store,
            new AlertDispatcher(NullLogger<AlertDispatcher>.Instance),
            new AlertPersistence(alertDir, NullLogger<AlertPersistence>.Instance),
            _query,
            _engine,
            AlertHeaderCountTests.ThrowingProxy.For<Ameto.Metrics.IMetricAggregator>(),
            AlertHeaderCountTests.ThrowingProxy.For<Ameto.Tracing.ITraceStatsProvider>(),
            NullLogger<AlertEvaluator>.Instance);
    }

    public async Task DisposeAsync()
    {
        await _evaluator.DisposeAsync();
        await _engine.DisposeAsync();
        TestDataDirectory.Delete(_root);   // clears the pool the alert stores' connections to Ameto.db are parked in
    }

    /// <summary>
    /// Three rules over five checks: two counts and a measure, which reads by a select. Each check hands the executor the
    /// filter its rule compiled at the first, and the measure's is the one its select runs — the rule's text without the
    /// spaces after it.
    /// </summary>
    [Fact]
    public async Task A_saved_rule_runs_the_filter_it_compiled_at_its_first_check()
    {
        _store.Upsert(Rule("count1", Count1));
        _store.Upsert(Rule("count2", Count2));
        _store.Upsert(Rule("measured", Measured));

        await _evaluator.EvaluateOnceAsync();
        var kept = new[] { Kept("count1"), Kept("count2"), Kept("measured") };
        Assert.Equal("regexMatch(@mt, '(ev)t')", kept[2].Expression);

        for (int check = 2; check <= 5; check++)
        {
            _query.Requests.Clear();
            await _evaluator.EvaluateOnceAsync();

            Assert.Equal(kept, new[] { Kept("count1"), Kept("count2"), Kept("measured") });
            Assert.Equal(3, _query.Requests.Count);
            foreach (var request in _query.Requests)
                Assert.Contains(kept, k => ReferenceEquals(k, request.Prepared) && k.Expression == request.Filter);
        }

        Assert.Equal(Events, StateOf("count1").LastValue);
        Assert.Equal(Events, StateOf("count2").LastValue);
        Assert.Equal(Events - 1, StateOf("measured").LastValue);
    }

    /// <summary>
    /// A rule whose filter compares <c>@t</c> to a literal compiles it at every check and keeps none: a literal without a
    /// date is read for the day it is compiled on, so a filter kept from yesterday would count yesterday's hours. The rule
    /// beside it keeps its own.
    /// </summary>
    [Fact]
    public async Task A_rule_that_compares_the_time_to_a_literal_compiles_its_filter_at_every_check()
    {
        const string Timed = "@l = 'Error' and @t >= '00:00' and regexMatch(@mt, 'e(v)t')";
        _store.Upsert(Rule("timed", Timed));
        _store.Upsert(Rule("count1", Count1));

        var handed = new List<CompiledFilter>();
        for (int check = 1; check <= 2; check++)
        {
            _query.Requests.Clear();
            await _evaluator.EvaluateOnceAsync();
            Assert.Null(_evaluator.RuleFilterForTest("timed"));
            var request = Assert.Single(_query.Requests, static r => r.Filter == Timed);
            handed.Add(Assert.IsType<CompiledFilter>(request.Prepared));
        }

        Assert.NotSame(handed[0], handed[1]);
        Assert.All(handed, static f => Assert.True(f.ComparesTheTimeToALiteral));
        Assert.Same(Kept("count1"), Assert.Single(_query.Requests, static r => r.Filter == Count1).Prepared);
    }

    /// <summary>
    /// What a rule kept goes with what it was kept for: the filter compiled before an edit, once the next check has run
    /// the new one; and the rule's filter, once it is disabled or deleted. Gone means collected, not merely let go of.
    /// </summary>
    [Fact]
    public async Task An_edited_disabled_or_deleted_rule_lets_go_of_the_filter_it_kept()
    {
        _store.Upsert(Rule("count1", Count1));
        await _evaluator.EvaluateOnceAsync();
        var beforeEdit = Weakly("count1");

        const string Edited = "@l = 'Error' and regexMatch(@mt, 'e(v)t ')";
        _store.Upsert(Rule("count1", Edited));
        await _evaluator.EvaluateOnceAsync();
        Assert.Equal(Edited, KeptText("count1"));
        await AssertCollected(beforeEdit, "edited");

        var beforeDisable = Weakly("count1");
        _store.Upsert(Rule("count1", Edited, enabled: false));
        await _evaluator.EvaluateOnceAsync();
        Assert.Null(KeptText("count1"));
        await AssertCollected(beforeDisable, "disabled");

        _store.Upsert(Rule("count1", Edited));
        await _evaluator.EvaluateOnceAsync();
        var beforeDelete = Weakly("count1");
        Assert.True(_store.Delete("count1"));
        await _evaluator.EvaluateOnceAsync();
        Assert.Null(KeptText("count1"));
        await AssertCollected(beforeDelete, "deleted");
    }

    /// <summary>
    /// The editor's preview and history check of a draft with the saved rule's id and another filter read the draft's
    /// filter, and leave the rule's as it was: the next check runs it.
    /// </summary>
    [Fact]
    public async Task A_preview_of_a_draft_with_the_rules_id_leaves_the_rules_filter_be()
    {
        _store.Upsert(Rule("count1", Count1));
        await _evaluator.EvaluateOnceAsync();
        var kept = Kept("count1");

        const string Draft = "@l = 'Error' and regexMatch(@mt, 'nothing (here)')";
        _query.Requests.Clear();
        var preview = await _evaluator.PreviewAsync(Rule("count1", Draft));
        var history = await _evaluator.BacktestAsync(Rule("count1", Draft), TimeSpan.FromHours(1));

        Assert.Equal(0, preview.Value);
        Assert.Null(history.Error);
        Assert.All(_query.Requests, static r => Assert.Equal(Draft, r.Filter));
        Assert.Same(kept, _evaluator.RuleFilterForTest("count1"));

        _query.Requests.Clear();
        await _evaluator.EvaluateOnceAsync();
        Assert.Same(kept, Assert.Single(_query.Requests).Prepared);
    }

    /// <summary>
    /// A history check reads up to 144 windows — twelve here — and compiled the filter at each: every window's read is handed the one
    /// filter the check compiled, of the draft's text.
    /// </summary>
    [Fact]
    public async Task A_history_check_compiles_its_filter_once_for_all_its_windows()
    {
        var history = await _evaluator.BacktestAsync(Rule("count1", Count1), TimeSpan.FromHours(6));

        Assert.Null(history.Error);
        Assert.True(_query.Requests.Count >= 10, $"setup: {_query.Requests.Count} windows read");
        var prepared = _query.Requests.Select(static r => r.Prepared).Distinct(ReferenceEqualityComparer.Instance).ToList();
        var filter = Assert.IsType<CompiledFilter>(Assert.Single(prepared));
        Assert.Equal(Count1, filter.Expression);
        Assert.Null(_evaluator.RuleFilterForTest("count1"));
    }

    private static AlertRule Rule(string id, string filter, bool enabled = true) => new()
    {
        Id         = id,
        Name       = id,
        Enabled    = enabled,
        Source     = AlertSource.Log,
        Filter     = filter,
        Measure    = filter == Measured ? new AlertMeasure { Kind = AlertMeasureKind.Max, Property = "k" } : null,
        Comparator = AlertComparator.GreaterOrEqual,
        Threshold  = 1_000,
        Window     = TimeSpan.FromMinutes(30),
        For        = TimeSpan.Zero,
        Cooldown   = TimeSpan.Zero,
    };

    private CompiledFilter Kept(string id) =>
        _evaluator.RuleFilterForTest(id) ?? throw new InvalidOperationException(id + " keeps no filter");

    // Out of line, so that no frame of the test holds the filter while it is asked whether it was collected.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private string? KeptText(string id) => _evaluator.RuleFilterForTest(id)?.Expression;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference Weakly(string id) => new(Kept(id));

    /// <summary>
    /// Whether the filter was collected. A pool thread that ran the last read may still hold it until it runs other work
    /// — nothing of the server's does: no static and nothing the evaluator holds leads to it — so the pool is given
    /// short work on every thread first, as the next check of any rule would.
    /// </summary>
    private async Task AssertCollected(WeakReference filter, string why)
    {
        _query.Requests.Clear();     // the requests recorded hold the filters they were handed
        await Task.WhenAll(Enumerable.Range(0, Environment.ProcessorCount * 8).Select(static _ => Task.Run(static () => Thread.Sleep(1))));
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Assert.False(filter.IsAlive, $"the filter a rule kept is still held after it was {why}");
    }

    private AlertStateSnapshot StateOf(string id)
    {
        foreach (var s in _evaluator.GetStates())
            if (s.RuleId == id) return s;
        throw new InvalidOperationException(id + " not listed");
    }

    /// <summary>The query executor, with what each read handed it.</summary>
    private sealed class Recording(IQueryExecutor inner) : IQueryExecutor
    {
        public readonly ConcurrentQueue<QueryRequest> Requests = new();

        public IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, CancellationToken ct = default)
        {
            Requests.Enqueue(request);
            return inner.ExecuteAsync(request, ct);
        }
    }

    private sealed class NoopProtector : ISecretProtector
    {
        public string Protect(string? plaintext) => plaintext ?? "";
        public string Unprotect(string? value)   => value ?? "";
        public bool   IsProtected(string? value) => false;
    }
}
