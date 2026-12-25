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
/// payload) = 18 MB native per frozen tier; a flush of it is priced 29 MB of managed build state
/// with the limits as they ship, and a merge 44 MB in the stand's 24 MB groups
/// (<c>StorageEngine.FlushBuildBytes</c>, <c>StorageEngine.MergeBuildBytes</c>).</para>
/// </summary>
public sealed class StorageEngineBudgetWiringTests : IDisposable
{
    private const long MB = 1024 * 1024;
    private const long GB = 1024 * MB;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "Ameto-budgetwiring-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private StorageEngine NewEngine(
        MemoryBudgets budgets,
        Microsoft.Extensions.Logging.ILogger<StorageEngine>? logger = null,
        IngestionOptions? ingestion = null, long tierBytes = 16 * MB, int cores = 0, int width = 0)
    {
        string dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var opts = new ServerOptions
        {
            DataDirectory = dir,
            HotTier       = new HotTierOptions { MaxSizeBytes = tierBytes, FlushConcurrency = width },
            Ingestion     = ingestion ?? new IngestionOptions(),
        };
        return new StorageEngine(
            Options.Create(opts),
            new RetentionStore(opts, NullLogger<RetentionStore>.Instance),
            logger ?? NullLogger<StorageEngine>.Instance,
            budgets, cores: cores);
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
    /// THE ONE LINE AN OPERATOR READS to verify the memory plan: the two ceilings the engine was
    /// built with and whether the host or the constants set them. Read back here for the stand and
    /// for a host with room, so the line cannot come to report a derivation other than the one
    /// the engine enforces.
    /// </summary>
    [Theory]
    [InlineData(384L,     512L,     "managed≤96 MB, native≤128 MB (host-constrained)")]
    [InlineData(65536L,   65536L,   "managed≤640 MB, native≤512 MB (fixed ceilings)")]
    public async Task The_startup_line_reports_the_budgets_the_engine_was_built_with(
        long managedMb, long physicalMb, string expected)
    {
        var log = new CapturingLogger();
        await using var engine = NewEngine(
            MemoryBudgets.Derive(managedLimitBytes: managedMb * MB, physicalLimitBytes: physicalMb * MB), log);

        string line = Assert.Single(log.Lines, l => l.Contains("Flush budgets:", StringComparison.Ordinal));

        Assert.Contains($"derived from a {managedMb} MB managed-heap limit and {physicalMb} MB physical", line, StringComparison.Ordinal);
        Assert.EndsWith(expected, line, StringComparison.Ordinal);
    }

    /// <summary>What this machine's cores allow of the width, given what memory allows: never more than three.</summary>
    private static int WidthFor(int widthByMemory) =>
        Math.Clamp(Math.Min(Environment.ProcessorCount / 2, widthByMemory), 1, 3);

    /// <summary>
    /// THE WIDTH A NODE GIVES ITSELF is the least of four: half its cores, what its managed share
    /// has room for at the price of a build, what its native share has room for of frozen tiers,
    /// and three. Never under one.
    /// </summary>
    [Theory]
    [InlineData(16, 640, 96, 512, 72, 3)]   // a host with room: the cap, where memory has room for six and the cores for eight
    [InlineData(64, 6400, 30, 5120, 18, 3)] // and however much room there is
    [InlineData( 4, 640, 96, 512, 72, 2)]   // half the cores
    [InlineData( 2, 640, 96, 512, 72, 1)]
    [InlineData( 1, 640, 96, 512, 72, 1)]   // never under one
    [InlineData(16,  96, 44, 128, 18, 2)]   // a 512 MB container with a 16 MB tier: two builds of 44 in 96
    [InlineData(16,  96, 44, 128, 72, 1)]   // with a 64 MB tier: one frozen tier of 72 in 128, though two builds fit
    [InlineData(16,  96, 44,  50, 72, 1)]   // no native room for even one: one
    [InlineData(16,  16, 28, 512, 18, 1)]   // no managed room for even one: one
    public void The_width_a_node_gives_itself_is_the_least_of_cores_memory_tiers_and_three(
        int cores, long managedMb, long perBuildMb, long nativeMb, long tierMb, int expected)
    {
        Assert.Equal(expected, StorageEngine.DerivedFlushWidth(cores, managedMb * MB, perBuildMb * MB, nativeMb * MB, tierMb * MB));
        Assert.Equal(3, StorageEngine.MaxDerivedFlushWidth);
    }

    /// <summary>
    /// A 512 MB container with the tier as it ships, 64 MB, on four cores and on eight: ONE build
    /// at a time and one frozen tier. Its managed share has room for two builds (96 MB, a merge
    /// of 44), and by that alone it ran two — and, the slots being floored at the width, held two
    /// frozen tiers of 72 MB in a native share of 128. A width the node is TOLD is taken as it
    /// is, and its slots with it.
    /// </summary>
    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public async Task In_a_512_mb_container_a_64_mb_tier_is_built_one_at_a_time(int cores)
    {
        var container = MemoryBudgets.Derive(managedLimitBytes: 384 * MB, physicalLimitBytes: 512 * MB);
        var log = new CapturingLogger();
        await using (var engine = NewEngine(container, log, tierBytes: 64 * MB, cores: cores))
        {
            Assert.Equal(1, engine.FlushWidth);
            Assert.Equal(1, engine.FlushSlots);
        }
        string line = Assert.Single(log.Lines, l => l.Contains("Flush budgets:", StringComparison.Ordinal));
        Assert.Contains("width=1 (×44 MB managed = 44 MB;", line, StringComparison.Ordinal);
        Assert.Contains("slots=1 (×72 MB native = 72 MB)", line, StringComparison.Ordinal);
        Assert.DoesNotContain(log.Lines, l => l.Contains("does not fit the flush budget", StringComparison.Ordinal));

        await using var told = NewEngine(container, tierBytes: 64 * MB, cores: cores, width: 2);
        Assert.Equal(2, told.FlushWidth);
        Assert.Equal(2, told.FlushSlots);
    }

    /// <summary>
    /// And the line an operator reads says so: three permits of the dearer build, a merge's 96 MB;
    /// what the one merge may hold at the most — the three together less the two flushes beside
    /// it; and the frozen tiers there is native room for.
    /// </summary>
    [Fact]
    public async Task The_startup_line_of_a_host_with_room_says_three_builds_and_what_a_merge_may_hold()
    {
        var log = new CapturingLogger();
        await using var engine = NewEngine(MemoryBudgets.Derive(64 * GB), log, tierBytes: 64 * MB, cores: 16);

        string line = Assert.Single(log.Lines, l => l.Contains("Flush budgets:", StringComparison.Ordinal));
        Assert.Contains("width=3 (×96 MB managed = 288 MB; a flush holds 30 MB,", line, StringComparison.Ordinal);
        Assert.Contains("a merge 96 MB in 64 MB groups and 226 MB at the most), slots=7 (×72 MB native = 504 MB)", line, StringComparison.Ordinal);
        Assert.Equal(3, engine.FlushWidth);
        Assert.Equal(7, engine.FlushSlots);
    }

    /// <summary>
    /// A host with room on sixteen cores runs THREE builds at a time, with the tier as it ships
    /// and with a small one: what it ran while a flush was priced at 175 MB. Its memory has room
    /// for six at today's price, and no node is wider than it was until a measurement says six
    /// is better. On fewer cores it is half of them; told a width, that width.
    /// </summary>
    [Theory]
    [InlineData(16, 64, 3)]
    [InlineData(16, 16, 3)]
    [InlineData( 4, 64, 2)]
    [InlineData( 2, 64, 1)]
    public async Task A_host_with_room_runs_three_builds_at_a_time_and_no_more(int cores, int tierMb, int expected)
    {
        await using var engine = NewEngine(MemoryBudgets.Derive(64 * GB), tierBytes: tierMb * MB, cores: cores);
        Assert.Equal(expected, engine.FlushWidth);
        Assert.True(engine.FlushSlots >= engine.FlushWidth);

        await using var told = NewEngine(MemoryBudgets.Derive(64 * GB), tierBytes: tierMb * MB, cores: cores, width: 6);
        Assert.Equal(6, told.FlushWidth);
    }

    /// <summary>
    /// The stand as its container presents it: 384 MB heap limit, 512 MB physical. Native budget
    /// 128 MB / 18 MB = 7 slots (the flat 512 MB allowed 28 — half a gigabyte of frozen tiers on a
    /// 512 MB host); managed budget 96 MB / 44 MB — a merge, dearer there than a flush's 29 — = 2
    /// concurrent builds (the flat 640 MB allowed 14).
    /// </summary>
    [Fact]
    public async Task In_a_512_mb_container_a_16_mb_tier_gets_seven_slots_and_at_most_two_builds()
    {
        await using var engine = NewEngine(MemoryBudgets.Derive(managedLimitBytes: 384 * MB, physicalLimitBytes: 512 * MB));

        Assert.Equal(7, engine.FlushSlots);
        Assert.Equal(WidthFor(widthByMemory: 2), engine.FlushWidth);
        Assert.True(engine.FlushWidth <= 2, $"width {engine.FlushWidth} exceeds what 96 MB of builds affords");
    }

    /// <summary>
    /// A host with room keeps the native ceiling it always had — 512 MB / 18 MB = 28 slots — and
    /// prices the width on the HEAVIER of the two builds the same semaphore admits. With a 16 MB
    /// tier a flush build is 29 MB, but a MERGE build of a full 64 MB group is 96 MB, so the
    /// width memory has room for is 640 / 96 = 6 rather than the 640 / 29 = 22 the tier alone
    /// suggests. That is the correction: the old figure let eight concurrent builds of ~96 MB
    /// be admitted against a 640 MB budget. (Of the six a node gives itself three:
    /// <c>StorageEngine.MaxDerivedFlushWidth</c>.)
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
    /// text — the heap's share for it, not its own size — and the frozen tiers as much: one tier's
    /// worth, which the one build that runs there leaves of the builds' share. So the two are 0.12
    /// of the heap, and 0.06 beyond the six shares. The startup line says the bound.
    /// </summary>
    [Fact]
    public async Task In_a_512_mb_container_a_tier_holds_the_heaps_share_of_its_events_own_text_and_the_frozen_tiers_as_much()
    {
        long heap    = (long)(512 * MB * 0.6);
        var  budgets = MemoryBudgets.Derive(managedLimitBytes: heap, physicalLimitBytes: 512 * MB);
        var  log     = new CapturingLogger();
        try
        {
            await using var engine = NewEngine(budgets, log, tierBytes: 64 * MB);

            Assert.Equal(budgets.LogOwnTextBytes, engine.TierTextBytesForTest);
            Assert.Equal(18, engine.TierTextBytesForTest / MB);
            Assert.Equal(1, engine.FlushWidth);
            Assert.Equal(1, engine.FlushSlots);
            Assert.Equal(engine.TierTextBytesForTest, engine.FrozenTextBudgetForTest);

            string line = Assert.Single(log.Lines, l => l.Contains("Flush budgets:", StringComparison.Ordinal));
            Assert.Contains("frozen text≤18 MB, tier=131072 events / 64 MB payload / 18 MB of its events' own text;", line, StringComparison.Ordinal);

            // The frozen tiers' text is paid for by the builds' share: the one build and it fit the share.
            var perBuild = System.Text.RegularExpressions.Regex.Match(line, @"width=1 \(×(\d+) MB managed");
            Assert.True(perBuild.Success, line);
            long buildMb = long.Parse(perBuild.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            Assert.True((buildMb + 1) * MB + engine.FrozenTextBudgetForTest <= budgets.ManagedBuildBytes,
                $"a build of {buildMb} MB and {engine.FrozenTextBudgetForTest / MB} MB of frozen text do not fit the builds' {budgets.ManagedBuildBytes / MB} MB");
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

    // ── The largest event the limits admit ──────────────────────────────────

    /// <summary>
    /// The line says what a flush is given and how much of it is for the largest event the limits
    /// admit, so that an operator who raises a limit reads what it costs. As the limits ship that
    /// event is 2 114 KB (64 KB of properties, a megabyte of template, a megabyte of exception) and
    /// costs a flush 8 MB of its 29; with the two text limits at 4 MB it is 8 258 KB and costs 56
    /// of 77, and a merge is then given the whole 96 MB share of the builds.
    /// </summary>
    [Theory]
    [InlineData(1, "a flush holds 29 MB, 8 MB of it for the largest event the limits admit (2114 KB), a merge 44 MB in 24 MB groups")]
    [InlineData(4, "a flush holds 77 MB, 56 MB of it for the largest event the limits admit (8258 KB), a merge 96 MB in 24 MB groups")]
    public async Task The_startup_line_says_what_a_flush_is_given_for_the_largest_event(int textLimitMb, string expected)
    {
        var log = new CapturingLogger();
        await using var engine = NewEngine(
            MemoryBudgets.Derive(managedLimitBytes: 384 * MB, physicalLimitBytes: 512 * MB), log,
            new IngestionOptions { MaxEventMessageBytes = (int)(textLimitMb * MB), MaxEventExceptionBytes = (int)(textLimitMb * MB) });

        string line = Assert.Single(log.Lines, l => l.Contains("Flush budgets:", StringComparison.Ordinal));
        Assert.Contains(expected, line, StringComparison.Ordinal);
    }

    /// <summary>
    /// A share smaller than a merge of the smallest group does not lower the merge's price to the
    /// share. A heap limit of 48 MB leaves the builds their floor, 16 MB; a merge there is still
    /// what one holds, 20 MB for its writer and a group of 8, and the line says that.
    /// </summary>
    [Fact]
    public async Task A_share_under_a_merges_least_price_does_not_lower_the_price()
    {
        var log = new CapturingLogger();
        await using var engine = NewEngine(MemoryBudgets.Derive(managedLimitBytes: 48 * MB, physicalLimitBytes: 64 * MB), log);

        string line = Assert.Single(log.Lines, l => l.Contains("Flush budgets:", StringComparison.Ordinal));
        Assert.Contains("managed≤16 MB", line, StringComparison.Ordinal);
        Assert.Contains("a merge 28 MB in 8 MB groups", line, StringComparison.Ordinal);
    }

    /// <summary>
    /// In a 512 MB container the limits as they ship leave every build inside the share of the
    /// builds — with the stand's 16 MB tier and with the 64 MB tier that ships, which a flush
    /// priced at 175 MB did not fit: the server warned of it at every start. With both text
    /// limits at their most one flush is priced 141 MB against a share of 96, and the server says
    /// so as it starts, with the three limits that make the event and which to lower.
    /// </summary>
    [Fact]
    public async Task In_a_512_mb_container_the_limits_as_they_ship_fit_and_limits_at_their_most_are_said_not_to()
    {
        var container = MemoryBudgets.Derive(managedLimitBytes: 384 * MB, physicalLimitBytes: 512 * MB);

        foreach (long tier in new[] { 16 * MB, 64 * MB })
        {
            var quiet = new CapturingLogger();
            await using var engine = NewEngine(container, quiet, tierBytes: tier);
            Assert.DoesNotContain(quiet.Lines, l => l.Contains("does not fit the flush budget", StringComparison.Ordinal));
        }

        var log = new CapturingLogger();
        await using var most = NewEngine(container, log,
            new IngestionOptions { MaxEventMessageBytes = int.MaxValue, MaxEventExceptionBytes = int.MaxValue });

        string said = Assert.Single(log.Lines, l => l.Contains("does not fit the flush budget", StringComparison.Ordinal));
        Assert.Contains("(141 MB managed + 18 MB native)", said, StringComparison.Ordinal);
        Assert.Contains("120 MB is for the largest event the limits admit (64 KB of properties, 8192 KB of message template, 8192 KB of exception)", said, StringComparison.Ordinal);
        Assert.Contains("lower Ingestion.MaxEventMessageBytes, Ingestion.MaxEventExceptionBytes or Ingestion.MaxEventPayloadBytes", said, StringComparison.Ordinal);
        Assert.Equal(1, most.FlushWidth);
    }
}
