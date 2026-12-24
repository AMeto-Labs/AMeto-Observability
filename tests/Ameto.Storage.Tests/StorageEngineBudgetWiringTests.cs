using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Storage;
using Ameto.Testing;
using Xunit;

namespace Ameto.Storage.Tests;

/// <summary>
/// MemoryBudgetTests checks the arithmetic; this checks that the ENGINE uses it. The behaviour
/// that matters on a small host — fewer frozen-tier slots and a narrower flush width — lives in
/// the constructor's flush semaphores, and nothing looked at them: putting the old flat
/// 640 MB / 512 MB constants back left the whole suite green.
///
/// <para>The tier is the console stand's 16 MB: two 9 MB chunks (1 MB of 64-byte headers + 8 MB of
/// payload) = 18 MB native per frozen tier, and 32,768 events x 1,400 B = 43.75 MB of managed
/// index-build state per flush.</para>
/// </summary>
public sealed class StorageEngineBudgetWiringTests : IDisposable
{
    private const long MB = 1024 * 1024;
    private const long GB = 1024 * MB;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "Ameto-budgetwiring-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private StorageEngine NewEngine(
        MemoryBudgets budgets,
        QueryOptions? query = null,
        Microsoft.Extensions.Logging.ILogger<StorageEngine>? logger = null,
        long tierBytes = 16 * MB)
    {
        string dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var opts = new ServerOptions
        {
            DataDirectory = dir,
            HotTier       = new HotTierOptions { MaxSizeBytes = tierBytes },
            Query         = query ?? new QueryOptions(),
        };
        return new StorageEngine(
            Options.Create(opts),
            new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            logger ?? NullLogger<StorageEngine>.Instance,
            budgets);
    }

    /// <summary>Keeps the formatted messages, so the one startup line an operator reads can be read back.</summary>
    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<StorageEngine>
    {
        public readonly List<string> Lines = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add(formatter(state, exception));
        }
    }

    /// <summary>
    /// THE ONE LINE AN OPERATOR READS to verify the memory plan reported the DERIVED index-cache
    /// ceiling, never the configured one — and the cache is the only one of the three that is
    /// configurable. A 512 MB stand told to hold 48 MB was told it would hold 57; a big host told
    /// to hold 4 GB was told 256 MB, which is the direction that ends in an OOM kill. The
    /// diagnostics endpoint was given exactly this treatment in this same round — it reports what
    /// the cache was BUILT with, pinned by DiagnosticsIndexCacheBudgetTests, because a fresh
    /// derivation "could disagree with the budget the cache was actually built with". The startup
    /// line was not.
    /// </summary>
    [Fact]
    public async Task The_startup_line_reports_the_index_cache_that_will_be_enforced()
    {
        var log = new CapturingLogger();
        // Derives 57 MB; configured to 48 MB. The two must not be confusable.
        await using var engine = NewEngine(
            MemoryBudgets.Derive(managedLimitBytes: 384 * MB, physicalLimitBytes: 512 * MB),
            new QueryOptions { IndexCacheBytes = 48 * MB },
            log);

        string line = Assert.Single(log.Lines, l => l.Contains("Flush budgets:", StringComparison.Ordinal));

        Assert.Contains("index cache≤48 MB (configured)", line, StringComparison.Ordinal);
        Assert.DoesNotContain("index cache≤57 MB", line, StringComparison.Ordinal);
        // The eviction that is on by default for every install appears in no document and no
        // other log line; an operator reading this one should not have to infer it.
        Assert.Contains("idle evict 00:10:00", line, StringComparison.Ordinal);
    }

    /// <summary>
    /// The cache's NATIVE ceiling is on that line too. It became operator-influenced — a configured
    /// IndexCacheBytes raises it, clamped to a share of the host — and it bounds the one part of the
    /// cache the GC cannot see and RAM pressure cannot reclaim, so the line that exists to be read
    /// off a constrained host's log must not leave it to GET /api/diagnostics on a running server.
    /// </summary>
    [Fact]
    public async Task The_startup_line_reports_the_index_caches_native_ceiling_too()
    {
        var log   = new CapturingLogger();
        var query = new QueryOptions { IndexCacheBytes = 48 * MB };
        await using var engine = NewEngine(
            MemoryBudgets.Derive(managedLimitBytes: 384 * MB, physicalLimitBytes: 512 * MB), query, log);

        string line = Assert.Single(log.Lines, l => l.Contains("Flush budgets:", StringComparison.Ordinal));

        // The figure AddAmetoQuery hands the cache, resolved the same way the line resolves it —
        // both read this process's budgets, so the assertion holds on a host of any size.
        long native = query.EffectiveIndexCacheNativeBytes / MB;
        Assert.True(native > 0);
        Assert.Contains($"index cache≤48 MB (configured), native≤{native} MB", line, StringComparison.Ordinal);
    }

    /// <summary>
    /// With nothing configured the same line says so, and prints the derived figure.
    ///
    /// <para>The figure is THIS PROCESS's derivation, not the budgets injected above: an unset
    /// Query.IndexCacheBytes resolves through MemoryBudgets.Current(), which is also what
    /// AddAmetoQuery passes to the cache — so the line reports exactly what will be enforced,
    /// which is the whole point. In production the two sources are the same call anyway.</para>
    /// </summary>
    [Fact]
    public async Task An_unconfigured_index_cache_is_reported_as_derived()
    {
        var log = new CapturingLogger();
        await using var engine = NewEngine(
            MemoryBudgets.Derive(managedLimitBytes: 384 * MB, physicalLimitBytes: 512 * MB), query: null, log);

        string line = Assert.Single(log.Lines, l => l.Contains("Flush budgets:", StringComparison.Ordinal));

        long willEnforce = new QueryOptions().EffectiveIndexCacheBytes / MB;
        Assert.Contains($"index cache≤{willEnforce} MB (derived)", line, StringComparison.Ordinal);
    }

    /// <summary>What the core-count half of the width formula allows, given what memory allows.</summary>
    private static int WidthFor(int widthByMemory) =>
        Math.Clamp(Math.Min(Environment.ProcessorCount / 2, widthByMemory), 1, 8);

    /// <summary>
    /// The stand as its container presents it: 384 MB heap limit, 512 MB physical. Native budget
    /// 128 MB / 18 MB = 7 slots (the flat 512 MB allowed 28 — half a gigabyte of frozen tiers on a
    /// 512 MB host); managed budget 115 MB / 43.75 MB = 2 concurrent builds (the flat 640 MB allowed 14).
    /// </summary>
    [Fact]
    public async Task In_a_512_mb_container_a_16_mb_tier_gets_seven_slots_and_at_most_two_builds()
    {
        await using var engine = NewEngine(MemoryBudgets.Derive(managedLimitBytes: 384 * MB, physicalLimitBytes: 512 * MB));

        Assert.Equal(7, engine.FlushSlots);
        Assert.Equal(WidthFor(widthByMemory: 2), engine.FlushWidth);
        Assert.True(engine.FlushWidth <= 2, $"width {engine.FlushWidth} exceeds what 115 MB of builds affords");
    }

    /// <summary>
    /// A host with room keeps the native ceiling it always had — 512 MB / 18 MB = 28 slots — and
    /// prices the width on the HEAVIER of the two builds the same semaphore admits. With a 16 MB
    /// tier a flush build is 43.75 MB, but a MERGE build of a full 64 MB group is ~96 MB, so the
    /// width that bounds concurrent builds is 640 / 96 = 6 rather than the 640 / 43.75 = 14 the
    /// tier alone suggested. That is the correction: the old figure let eight concurrent builds
    /// of ~96 MB be admitted against a 640 MB budget.
    /// </summary>
    [Fact]
    public async Task On_a_64_gb_host_the_width_is_priced_on_the_heavier_build()
    {
        await using var engine = NewEngine(MemoryBudgets.Derive(64 * GB));

        Assert.Equal(28, engine.FlushSlots);
        Assert.Equal(WidthFor(widthByMemory: 6), engine.FlushWidth);
    }

    /// <summary>
    /// THE ASYMMETRY. Compaction takes the same _flushConcurrency slot as an ingest flush — the
    /// comment there says so, and says it is what makes the logged ceiling the enforced one — but
    /// a merge's index build is sized by the GROUP PAYLOAD BUDGET, not by the tier: its source
    /// hint is every source segment's event count, so the tier-shaped forecast never clamps it.
    /// At the 64 MB default that is four times the stand's whole 16 MB tier, and the round's own
    /// probe measures the difference at 30 MB held for 16 MB groups against 90 MB for 64 MB ones.
    /// So on a constrained host the group budget follows the managed build budget, and a host
    /// with room merges in exactly the groups it always did.
    /// </summary>
    [Fact]
    public async Task A_constrained_host_merges_in_smaller_groups_than_the_default()
    {
        var budgets = MemoryBudgets.Derive(managedLimitBytes: 384 * MB, physicalLimitBytes: 512 * MB);
        await using var stand = NewEngine(budgets);

        Assert.Equal(budgets.ManagedBuildBytes / 4, stand._groupPayloadBudgetBytes);
        Assert.True(stand._groupPayloadBudgetBytes < SegmentWriter.DefaultGroupPayloadBudgetBytes,
            $"a 512 MB container still merges in {stand._groupPayloadBudgetBytes / MB} MB groups");

        await using var big = NewEngine(MemoryBudgets.Derive(64 * GB));
        Assert.Equal(SegmentWriter.DefaultGroupPayloadBudgetBytes, big._groupPayloadBudgetBytes);
    }

    // ── The text a tier's events carry of their own ─────────────────────────

    /// <summary>
    /// In a 512 MB container with its heap at 60 % a tier of 64 MB holds 18 MB of its events' own
    /// text — the heap's share for it, not its own size — and the frozen tiers as much: one build of
    /// such a tier is larger than the builds' whole share there, so one flush runs at a time and the
    /// frozen tiers have its one tier's worth. The two are 0.12 of the heap. The startup line says
    /// the bound.
    /// </summary>
    [Fact]
    public async Task In_a_512_mb_container_a_tier_holds_the_heaps_share_of_its_events_own_text_and_the_frozen_tiers_as_much()
    {
        long heap    = (long)(512 * MB * 0.6);
        var  budgets = MemoryBudgets.Derive(managedLimitBytes: heap, physicalLimitBytes: 512 * MB);
        var  log     = new CapturingLogger();
        try
        {
            await using var engine = NewEngine(budgets, logger: log, tierBytes: 64 * MB);

            Assert.Equal(budgets.LogOwnTextBytes, engine.TierTextBytesForTest);
            Assert.Equal(18, engine.TierTextBytesForTest / MB);
            Assert.Equal(1, engine.FlushWidth);
            Assert.Equal(1, engine.FlushSlots);
            Assert.Equal(engine.TierTextBytesForTest, engine.FrozenTextBudgetForTest);

            string line = Assert.Single(log.Lines, l => l.Contains("Flush budgets:", StringComparison.Ordinal));
            Assert.Contains("frozen text≤18 MB, tier=131072 events / 64 MB payload / 18 MB of its events' own text;", line, StringComparison.Ordinal);

            // The one build is past the builds' share, so nothing of it is left for the frozen tiers' text: they have the floor.
            var perBuild = System.Text.RegularExpressions.Regex.Match(line, @"width=1 \(×(\d+) MB managed");
            Assert.True(perBuild.Success, line);
            long buildMb = long.Parse(perBuild.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(buildMb * MB > budgets.ManagedBuildBytes,
                $"setup: a build of {buildMb} MB fits the builds' {budgets.ManagedBuildBytes / MB} MB, so the frozen tiers' text is not the floor");
        }
        finally { TestDataDirectory.Delete(_root); }   // the engine is disposed: what it opened there is closed
    }

    /// <summary>
    /// The bound is the tier's size or the heap's share, whichever is less: a tier as it ships keeps
    /// its size from a heap limit of 1 067 MB up, a tier smaller than the share keeps its own, a heap
    /// under 134 MB leaves a tier 8 MB, and a limit nobody knows bounds nothing.
    /// </summary>
    [Theory]
    [InlineData(64, 1067, 64 * 1024 * 1024L)]
    [InlineData(64, 1066, 67_066_920L)]              // 6 % of 1 066 MB: 63.96 MB
    [InlineData(64, 64, 8 * 1024 * 1024L)]
    [InlineData(4, 64, 4 * 1024 * 1024L)]
    [InlineData(64, 0, 64 * 1024 * 1024L)]
    [InlineData(16, 307, 16 * 1024 * 1024L)]
    public void A_tiers_bound_for_its_events_own_text_is_its_size_or_the_heaps_share(long tierMb, long heapMb, long expected)
    {
        var budgets = MemoryBudgets.Derive(managedLimitBytes: heapMb * MB, physicalLimitBytes: Math.Max(heapMb, 512) * MB);
        Assert.Equal(expected, StorageEngine.TierTextBudget(tierMb * MB, in budgets));
    }

    /// <summary>
    /// A host with room keeps the bound it always had — the tier's size — for every tier up to 64 MB,
    /// so the frozen tiers' budget, counted in tiers of that bound, keeps its figure too: the stand's
    /// 16 MB tier has its 16 MB of text under a 384 MB heap limit, as before the share.
    /// </summary>
    [Fact]
    public async Task On_the_stand_and_on_a_large_host_a_tier_keeps_its_size_as_its_bound_for_its_events_own_text()
    {
        try
        {
            await using (var stand = NewEngine(MemoryBudgets.Derive(managedLimitBytes: 384 * MB, physicalLimitBytes: 512 * MB)))
                Assert.Equal(16 * MB, stand.TierTextBytesForTest);
            await using (var big = NewEngine(MemoryBudgets.Derive(64 * GB), tierBytes: 64 * MB))
                Assert.Equal(64 * MB, big.TierTextBytesForTest);
        }
        finally { TestDataDirectory.Delete(_root); }   // both engines are disposed: what they opened there is closed
    }
}
