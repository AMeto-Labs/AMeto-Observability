using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Storage;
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
        IngestionOptions? ingestion = null, long tierBytes = 16 * MB)
    {
        string dir = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var opts = new ServerOptions
        {
            DataDirectory = dir,
            HotTier       = new HotTierOptions { MaxSizeBytes = tierBytes },
            Ingestion     = ingestion ?? new IngestionOptions(),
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

    /// <summary>What the core-count half of the width formula allows, given what memory allows.</summary>
    private static int WidthFor(int widthByMemory) =>
        Math.Clamp(Math.Min(Environment.ProcessorCount / 2, widthByMemory), 1, 8);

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
    /// width that bounds concurrent builds is 640 / 96 = 6 rather than the 640 / 29 = 22 the
    /// tier alone suggests. That is the correction: the old figure let eight concurrent builds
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
