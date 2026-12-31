using System.Buffers;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Alerts;
using Ameto.Core;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Ameto.Testing;

namespace Ameto.Integration.Tests;

/// <summary>
/// An alert rule whose filter's pattern ran out of time on an event: the check read a part, so it does not close an
/// incident its floor does not prove over, and fires where the floor is past the threshold by itself. The mark is of that
/// check alone: the next one, of the same kept filter, is whole.
/// </summary>
public sealed class AlertRegexOutOfTimeTests : IAsyncLifetime
{
    private const string Filter = "regexMatch(Word, '^(?=a)(a+)+$')";
    private static readonly string Hard = new string('a', 40) + "!";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "Ameto-alertclock-" + Guid.NewGuid().ToString("N"));
    private readonly Words  _words = new();
    private StorageEngine  _engine    = null!;
    private AlertRuleStore _store     = null!;
    private AlertEvaluator _evaluator = null!;

    public async Task InitializeAsync()
    {
        string dataDir  = Path.Combine(_root, "data");
        string alertDir = Path.Combine(_root, "alerts");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(alertDir);

        var opts = new ServerOptions { DataDirectory = dataDir };
        _engine = new StorageEngine(
            Options.Create(opts), new RetentionStore(opts, NullLogger<RetentionStore>.Instance), NullLogger<StorageEngine>.Instance);
        await _engine.CatalogLoaded.WaitAsync(TimeSpan.FromSeconds(60));

        _store = new AlertRuleStore(alertDir, new NoopProtector(), NullLogger<AlertRuleStore>.Instance);
        _evaluator = new AlertEvaluator(
            _store,
            new AlertDispatcher(NullLogger<AlertDispatcher>.Instance),
            new AlertPersistence(alertDir, NullLogger<AlertPersistence>.Instance),
            _words,
            _engine,
            AlertHeaderCountTests.ThrowingProxy.For<Ameto.Metrics.IMetricAggregator>(),
            AlertHeaderCountTests.ThrowingProxy.For<Ameto.Tracing.ITraceStatsProvider>(),
            NullLogger<AlertEvaluator>.Instance);
    }

    public async Task DisposeAsync()
    {
        await _evaluator.DisposeAsync();
        await _engine.DisposeAsync();
        TestDataDirectory.Delete(_root);
    }

    public enum Kind { Count, Measure }

    [Theory]
    [InlineData(Kind.Count)]
    [InlineData(Kind.Measure)]
    public async Task A_check_that_could_not_decide_an_event_leaves_the_incident_open(Kind kind)
    {
        _store.Upsert(Rule(kind));

        _words.Now = ["aaa", "zz"];
        Assert.Equal(AlertState.Firing, await CheckAsync());

        _words.Now = [Hard, "zz"];
        Assert.Equal(AlertState.Firing, await CheckAsync());

        // The filter the rule keeps is the one it had, and what the check before left undecided is not this one's.
        _words.Now = ["zz"];
        Assert.Equal(AlertState.Ok, await CheckAsync());
    }

    [Fact]
    public async Task A_floor_past_the_threshold_fires()
    {
        _store.Upsert(Rule(Kind.Count));
        _words.Now = [Hard, "aaa"];
        Assert.Equal(AlertState.Firing, await CheckAsync());
    }

    [Fact]
    public async Task A_preview_says_it_is_a_part()
    {
        _words.Now = [Hard, "aaa"];
        var part = await _evaluator.PreviewReadingAsync(Rule(Kind.Count));
        Assert.Equal(1, Assert.Single(part.Values).Value);
        Assert.True(part.Partial);
        Assert.Equal("a pattern ran out of time on some values", part.PartialReason);

        _words.Now = ["zz", "aaa"];
        Assert.False((await _evaluator.PreviewReadingAsync(Rule(Kind.Count))).Partial);
    }

    /// <summary>One filter reads every window of a history check: each is a read of its own, and only the newest here is a part.</summary>
    [Fact]
    public async Task A_history_check_marks_the_window_it_happened_in()
    {
        _words.Now = ["aaa"];
        _words.First = [Hard];
        var history = await _evaluator.BacktestAsync(Rule(Kind.Count), TimeSpan.FromHours(6));

        Assert.Null(history.Error);
        Assert.True(history.Partial);
        Assert.True(_words.Reads >= 10, $"setup: {_words.Reads} windows read");
        Assert.Equal(1, _words.ReadInPart);
    }

    private async Task<AlertState> CheckAsync()
    {
        await _evaluator.EvaluateOnceAsync();
        return Assert.Single(_evaluator.GetStates()).State;
    }

    private static AlertRule Rule(Kind kind) => new()
    {
        Id         = "clock",
        Name       = "clock",
        Enabled    = true,
        Source     = AlertSource.Log,
        Filter     = Filter,
        Measure    = kind == Kind.Measure ? new AlertMeasure { Kind = AlertMeasureKind.CountOf, Property = "Word" } : null,
        Comparator = AlertComparator.GreaterOrEqual,
        Threshold  = 1,
        Window     = TimeSpan.FromMinutes(30),
        For        = TimeSpan.Zero,
        Cooldown   = TimeSpan.Zero,
    };

    /// <summary>A store that holds these words, whatever window it is asked for: each an event put to the filter it is handed.</summary>
    private sealed class Words : IQueryExecutor
    {
        /// <summary>The words of a read, and of the first one where they are others.</summary>
        public string[]  Now = [];
        public string[]? First;
        public int Reads, ReadInPart;

        public async IAsyncEnumerable<LogEvent> ExecuteAsync(
            QueryRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            var filter = Assert.IsType<CompiledFilter>(request.Prepared);
            string[] words = Interlocked.Increment(ref Reads) == 1 && First is not null ? First : Now;
            foreach (string word in words)
            {
                var ev = Event(word);
                if (filter.Matches(ev)) yield return ev;
            }
            if (filter.PartialReason is not null) ReadInPart++;
        }

        private static LogEvent Event(string word)
        {
            var buffer = new ArrayBufferWriter<byte>(64);
            var w = new MessagePackWriter(buffer);
            w.WriteMapHeader(1);
            w.Write("Word"); w.Write(word);
            w.Flush();
            return new LogEvent
            {
                Id = new EventId(0u, 1u), Timestamp = DateTimeOffset.UtcNow.AddMinutes(-1), Level = LogLevel.Error,
                MessageTemplate = "said {Word}", RawProperties = buffer.WrittenMemory,
            };
        }
    }

    private sealed class NoopProtector : ISecretProtector
    {
        public string Protect(string? plaintext) => plaintext ?? "";
        public string Unprotect(string? value)   => value ?? "";
        public bool   IsProtected(string? value) => false;
    }
}
