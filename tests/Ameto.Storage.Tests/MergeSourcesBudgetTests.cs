using System.Buffers;
using Ameto.Columnar;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Testing;
using MessagePack;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;
using LogLevel = Ameto.Core.LogLevel;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// What a merge holds of its sources, through the engine. A merge has a page in hand of each file
/// whose rows lie around the row being merged, and the engine merges no run that would hold more
/// than a merge is given (<see cref="StorageEngine._mergeSourcesBudgetBytes"/>,
/// <see cref="StorageEngine.MergeSourceBytes"/>).
///
/// <para><c>MergeRunPlannerTests</c> hold the rule to its word on catalog entries made by hand,
/// and <c>MergeCopiesReadyPagesTests</c> the sources to theirs on files. Here the files are the
/// engine's own, flushed and merged by it: what a file says of its pages is in the catalog however
/// the file got there; files that lie over one another are merged as far as a merge can hold them,
/// and a bucket of them does not stand still; and files that cannot be merged at all are left as
/// they are, said once, at no cost to the pass or to the files beside them.</para>
/// </summary>
public sealed class MergeSourcesBudgetTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-mergeheld-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;
    private readonly Lines _lines = new();
    private StorageEngine _engine = null!;
    private int _n;

    public MergeSourcesBudgetTests(ITestOutputHelper o) => _out = o;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _engine = Open();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        TestDataDirectory.Delete(_dir);
    }

    /// <summary>An engine on the test's directory whose own maintenance never runs: every merge here is the test's.</summary>
    private StorageEngine Open()
    {
        var options = new ServerOptions { DataDirectory = _dir };
        return new StorageEngine(
            Options.Create(options),
            new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            _lines,
            Timeout.InfiniteTimeSpan)
        {
            IndexSinkFactory = static () => new PageIndexBuilder(),
        };
    }

    // ── What a merge may hold ──────────────────────────────────────────────

    /// <summary>
    /// What a merge may hold beyond its writer's part is the node's: what one build permit stands
    /// for, less that part. With the limits as they ship a permit is a merge's own price: 96 MB
    /// in the default 64 MB groups on a host with room, 32 of it the writer's; 44 MB in the 24 MB
    /// groups of a 512 MB container, 20 of it the writer's. With both text limits at their most a
    /// flush is priced for an event of 16 MB, and so is the merge that has to read it again: on a
    /// host with room a permit is that merge's, and in the container it is the whole share of the
    /// builds, 96 MB, which no build is given more than. (<c>MergeRunPlannerTests</c> hold the
    /// functions to their word; this is that the engine asks them, with its own figures.)
    ///
    /// <para>And a file with the largest page the limits admit can be merged wherever the share
    /// has room for the merge that takes it: what a flush is let write, a merge can read again.</para>
    /// </summary>
    [Theory]
    [InlineData(64 * 1024, 64 * 1024, 1, 1, 64)]     // one build at a time: a merge's own 96 less its writer's 32
    [InlineData(64 * 1024, 64 * 1024, 1, 6, 391)]    // six: 576 less five flushes of 30.5 less 32
    [InlineData(384, 512, 1, 1, 24)]                 // a 512 MB container: 44 less 20
    [InlineData(384, 512, 1, 2, 37)]                 // two there: 88 less a flush less 20
    [InlineData(384, 512, 1, 8, 24)]                 // a width the share has no room for: one permit's worth
    [InlineData(64 * 1024, 64 * 1024, 8, 1, 204)]    // limits at their most
    [InlineData(64 * 1024, 64 * 1024, 8, 2, 299)]
    [InlineData(384, 512, 8, 1, 76)]                 // where no build fits the share, the share less the writer's part
    [InlineData(384, 512, 8, 2, 76)]
    public async Task WhatAMergeMayHoldBeyondItsWriterIsTheNodes(int heapLimitMb, int hostMb, int textLimitMb, int width, int expectedMb)
    {
        const long Mb = 1L << 20;
        var options = new ServerOptions
        {
            DataDirectory = Path.Combine(_dir, "sized"),
            HotTier       = new HotTierOptions { FlushConcurrency = width },   // not this machine's cores
            Ingestion     = new IngestionOptions
            {
                MaxEventMessageBytes   = (int)(textLimitMb * Mb),
                MaxEventExceptionBytes = (int)(textLimitMb * Mb),
            },
        };
        Directory.CreateDirectory(options.DataDirectory);
        var budgets = MemoryBudgets.Derive(managedLimitBytes: heapLimitMb * Mb, physicalLimitBytes: hostMb * Mb);
        await using var engine = new StorageEngine(
            Options.Create(options),
            new RetentionStore(options, NullLogger<RetentionStore>.Instance),
            NullLogger<StorageEngine>.Instance,
            budgets,
            Timeout.InfiniteTimeSpan);

        long group = engine._groupPayloadBudgetBytes;
        long page  = StorageEngine.LargestPageBytes(options.Ingestion);
        long flush = StorageEngine.FlushBuildBytes(options.HotTier.MaxSizeBytes, page);
        long merge = Math.Min(StorageEngine.MergeBuildBytes(group, page),
                              Math.Max(StorageEngine.MergeBuildBytes(group), budgets.ManagedBuildBytes));

        Assert.Equal(expectedMb, engine._mergeSourcesBudgetBytes / Mb);
        Assert.Equal(width, engine.FlushWidth);
        Assert.Equal(StorageEngine.MergeSourcesBudget(Math.Max(flush, merge), flush, width, budgets.ManagedBuildBytes, group),
                     engine._mergeSourcesBudgetBytes);
        // What the flushes beside a merge and the merge hold together is no more than the builds were given.
        long given = Math.Max(Math.Max(flush, merge), Math.Min(width * Math.Max(flush, merge), budgets.ManagedBuildBytes));
        if (width * Math.Max(flush, merge) <= budgets.ManagedBuildBytes)
            Assert.True((width - 1) * flush + StorageEngine.MergeWriterBytes(group) + engine._mergeSourcesBudgetBytes <= given);

        var largest = new SegmentInfo
        {
            Id = new SegmentId(1), NodeId = new NodeId(0), FilePath = "largest", EventCount = 1, MinLevel = LogLevel.Information,
            MinTimestampTicks = 0, MaxTimestampTicks = 1, CompressedBytes = 1, UncompressedBytes = 1,
            LargestPageStagedBytes = (int)page, WidestPageChunks = Ameto.Storage.Columnar.PageBuilder.MaxChunks,
        };
        bool room = StorageEngine.MergeBuildBytes(group, page) <= budgets.ManagedBuildBytes;
        Assert.Equal(room, StorageEngine.MergeAloneBytes(largest) <= engine._mergeSourcesBudgetBytes);
    }

    // ── What a file says of its pages ──────────────────────────────────────

    /// <summary>
    /// A merge is planned from the catalog alone, so what a file's pages are has to be there
    /// whichever way the file came: written by a flush, written by a merge, found by the scan of
    /// a start, or taken from a peer. Each time it is what the file itself says when its pages
    /// are walked.
    /// </summary>
    [Fact]
    public async Task WhatAFileSaysOfItsPagesIsInTheCatalogHoweverTheFileGotThere()
    {
        long old = MergeBucketGrid.SealedBucketStart(LogLevel.Information);

        // Written by a flush.
        var a = await FlushAsync(old, 1_500, TimeSpan.TicksPerSecond, wide: true);
        var b = await FlushAsync(old + 2_000 * TimeSpan.TicksPerSecond, 1_500, TimeSpan.TicksPerSecond);
        AssertSaysWhatItsFileDoes(a);
        AssertSaysWhatItsFileDoes(b);
        Assert.True(a.WidestPageChunks > b.WidestPageChunks,
                    $"the file of rows with more properties has pages of {a.WidestPageChunks} chunks, the other's have {b.WidestPageChunks}");

        // Written by a merge: the widest of what went in, which is not the page written last —
        // the rows with more properties are the earlier ones.
        Assert.True(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        var merged = Assert.Single(_engine.ListSegments());
        AssertSaysWhatItsFileDoes(merged);
        Assert.Equal(a.WidestPageChunks, merged.WidestPageChunks);
        Assert.True(ChunksOfLastPage(merged) < merged.WidestPageChunks);

        // Taken from a peer.
        string peerPath = Path.Combine(_dir, "segments", "7-1.seg");
        using (var writer = new SegmentWriter(peerPath))
        {
            writer.WriteEvents(new Rows(old + 5_000 * TimeSpan.TicksPerSecond, 900, nodeId: 7), indexSink: null);
            writer.Finalise(new NodeId(7), new SegmentId(1));
        }
        Assert.Equal(SegmentImportOutcome.Registered, _engine.ImportSegment(peerPath));
        var peer = _engine.ListSegments().Single(s => s.NodeId.Value == 7);
        AssertSaysWhatItsFileDoes(peer);

        // Found by the scan of a start.
        await _engine.DisposeAsync();
        _engine = Open();
        await _engine.CatalogLoaded;
        var found = _engine.ListSegments();
        Assert.Equal(2, found.Count);
        foreach (var s in found)
        {
            AssertSaysWhatItsFileDoes(s);
            var was = s.NodeId.Value == 7 ? peer : merged;
            Assert.Equal(was.LargestPageStagedBytes, s.LargestPageStagedBytes);
            Assert.Equal(was.WidestPageChunks, s.WidestPageChunks);
        }
    }

    private static int ChunksOfLastPage(SegmentInfo entry)
    {
        using var reader = SegmentReader.Open(entry.FilePath);
        byte[] block = [];
        try
        {
            int length = reader.ReadBlockInto(reader.BlockCount - 1, ref block);
            return PageFormat.ChunkCountOf(block.AsSpan(0, length));
        }
        finally
        {
            if (block.Length > 0) ArrayPool<byte>.Shared.Return(block);
        }
    }

    private void AssertSaysWhatItsFileDoes(SegmentInfo entry)
    {
        using var reader = SegmentReader.Open(entry.FilePath, computeUncompressedBytes: true);
        int largest = 0, widest = 0;
        byte[] block = [];
        try
        {
            for (int i = 0; i < reader.BlockCount; i++)
            {
                int length = reader.ReadBlockInto(i, ref block);
                largest = Math.Max(largest, reader.StagedBytesOfBlock(i));
                widest  = Math.Max(widest, PageFormat.ChunkCountOf(block.AsSpan(0, length)));
            }
        }
        finally
        {
            if (block.Length > 0) ArrayPool<byte>.Shared.Return(block);
        }
        _out.WriteLine($"{Path.GetFileName(entry.FilePath)}: {reader.BlockCount} pages, the largest of {largest} staged bytes, the widest of {widest} chunks");

        Assert.True(largest > 0 && widest > 0);
        Assert.Equal(largest, entry.LargestPageStagedBytes);
        Assert.Equal(widest, entry.WidestPageChunks);
        Assert.Equal(largest, reader.Info.LargestPageStagedBytes);
        Assert.Equal(widest, reader.Info.WidestPageChunks);
    }

    // ── Files that lie over one another ────────────────────────────────────

    /// <summary>
    /// Six files whose rows all lie over one another — rows that came late, six times over — on
    /// a node where a merge may hold two such files. The bucket does not stand still: it is
    /// merged two files at a time for as long as a merge is worth it by the other rules, no
    /// merge holds more than it may, every row is served once at the end, and nothing is
    /// reported, skipped or deferred on the way, since every pair of these files can be merged.
    /// </summary>
    [Fact]
    public async Task ABucketOfFilesThatLieOverOneAnotherIsMergedAsFarAsAMergeMayHoldThem()
    {
        const int Files = 6, PerFile = 2_000;
        long old = MergeBucketGrid.SealedBucketStart(LogLevel.Information);
        for (int f = 0; f < Files; f++)
            await FlushAsync(old + f * TimeSpan.TicksPerSecond, PerFile, Files * TimeSpan.TicksPerSecond);

        var flushed = _engine.ListSegments();
        Assert.Equal(Files, flushed.Count);
        long price  = flushed.Max(StorageEngine.MergeSourceBytes);
        long budget = 2 * price + price / 2;
        _engine._mergeSourcesBudgetBytes = budget;

        // Without the bound the six are one merge.
        Assert.Equal(Files, _engine.SelectMergeBatch(long.MaxValue, null)!.Count);

        int merges = 0;
        while (_engine.SelectMergeBatch(budget, null) is { } run)
        {
            Assert.True(run.Count >= 2);
            Assert.True(StorageEngine.MergeRunSourceBytes(run) <= budget,
                        $"a run of {run.Count} would hold {StorageEngine.MergeRunSourceBytes(run)} B, and a merge may hold {budget}");

            // What the planner counted on is what reading them does.
            using (var source = MergingSegmentEventSource.Open([.. run.Select(static s => s.FilePath)]))
            {
                while (source.TryReadNext(out _)) { }
                Assert.Equal(2, source.MostSourcesHeldAtOnce);
            }

            var before = _engine.ListSegments();
            Assert.True(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
            var after  = _engine.ListSegments();
            Assert.Equal(before.Count - run.Count + 1, after.Count);
            foreach (var s in run) Assert.DoesNotContain(after, x => x.FilePath == s.FilePath);

            merges++;
            Assert.True(merges < 20, "the bucket is merged without end");
        }
        Assert.False(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));

        var left = _engine.ListSegments();
        _out.WriteLine($"{Files} files -> {left.Count} in {merges} merges, a merge holding two at a time");
        Assert.True(merges >= 3, $"{merges} merge(s)");
        Assert.True(left.Count <= 2, $"{left.Count} files are left");
        Assert.Equal(Files * PerFile, RowsOnceEach(left));

        Assert.DoesNotContain(_lines.Snapshot(), static l => l.Level >= MsLogLevel.Warning);
        Assert.Empty(_engine._mergeUnfitWarned);
        Assert.Empty(_engine._mergeSkip);
        Assert.Empty(_engine._mergeDeferStrikes);
    }

    /// <summary>
    /// The same bound where the engine falls back to a run inside one SIZE TIER. Small files and
    /// large ones by turns, all lying over one another: no two neighbours in time may share a
    /// run, so the only run is the four small files — and on a node where a merge may hold two
    /// of them, it is two.
    /// </summary>
    [Fact]
    public async Task ARunInsideASizeTierIsBoundedByWhatAMergeMayHoldToo()
    {
        const int Small = 300, Large = 3_000, Pairs = 4;
        const long Span = 3_000 * TimeSpan.TicksPerSecond;
        long old = MergeBucketGrid.SealedBucketStart(LogLevel.Information);
        var small = new List<SegmentInfo>();
        for (int k = 0; k < 2 * Pairs; k++)
        {
            int  rows = (k & 1) == 0 ? Small : Large;
            var  file = await FlushAsync(old + k * TimeSpan.TicksPerSecond, rows, Span / rows);
            if ((k & 1) == 0) small.Add(file);
        }

        long price  = _engine.ListSegments().Max(StorageEngine.MergeSourceBytes);
        long budget = 2 * price + price / 2;
        _engine._mergeSourcesBudgetBytes = budget;

        // Without the bound: the four small files, which are not neighbours in time.
        Assert.Equal(small.Select(static s => s.FilePath), _engine.SelectMergeBatch(long.MaxValue, null)!.Select(static s => s.FilePath));
        // With it: the first two of them.
        Assert.Equal(small.Take(2).Select(static s => s.FilePath), _engine.SelectMergeBatch(budget, null)!.Select(static s => s.FilePath));

        int merges = 0;
        while (_engine.SelectMergeBatch(budget, null) is { } run)
        {
            Assert.True(StorageEngine.MergeRunSourceBytes(run) <= budget,
                        $"a run of {run.Count} would hold {StorageEngine.MergeRunSourceBytes(run)} B, and a merge may hold {budget}");
            Assert.True(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
            Assert.True(++merges < 20, "the bucket is merged without end");
        }
        Assert.False(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));

        var left = _engine.ListSegments();
        _out.WriteLine($"{2 * Pairs} files -> {left.Count} in {merges} merges");
        Assert.True(merges >= 2 && left.Count < 2 * Pairs);
        Assert.Equal(Pairs * (Small + Large), RowsOnceEach(left));
        Assert.Empty(_engine._mergeSkip);
        Assert.Empty(_engine._mergeDeferStrikes);
    }

    // ── Files that cannot be merged ────────────────────────────────────────

    /// <summary>
    /// Two files that lie over one another on a node where a merge may hold one of them, in the
    /// oldest bucket, and three that follow one another in the next. The pair is found where the
    /// run is chosen and is no run: the same pass goes on to the next bucket and merges its
    /// three. The pair is said to be left as it is ONCE, however many passes find it again, and
    /// costs the passes nothing — no attempt, no strike, no skip. Given the room, it is merged.
    /// </summary>
    [Fact]
    public async Task FilesThatCannotBeHeldTogetherAreLeftAsTheyAre_SaidOnce_AndTheBucketAfterThemIsMerged()
    {
        long width  = MergeBucketGrid.BucketWidth(LogLevel.Information);
        long first  = MergeBucketGrid.SealedBucketStart(LogLevel.Information, bucketsSpanned: 2);
        long second = first + width;

        var a = await FlushAsync(first + 10 * TimeSpan.TicksPerSecond, 1_500, 2 * TimeSpan.TicksPerSecond);
        var b = await FlushAsync(first + 11 * TimeSpan.TicksPerSecond, 1_500, 2 * TimeSpan.TicksPerSecond);
        for (int f = 0; f < 3; f++)
            await FlushAsync(second + f * 3_000 * TimeSpan.TicksPerSecond, 1_500, TimeSpan.TicksPerSecond);

        long price = _engine.ListSegments().Max(StorageEngine.MergeSourceBytes);
        _engine._mergeSourcesBudgetBytes = price + price / 2;

        // The pass that finds the pair merges the bucket after it.
        Assert.True(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        var after = _engine.ListSegments();
        Assert.Equal(3, after.Count);
        Assert.Contains(after, s => s.FilePath == a.FilePath);
        Assert.Contains(after, s => s.FilePath == b.FilePath);
        Assert.Equal(4_500u, after.Single(s => s.MinTimestampTicks >= second).EventCount);

        string said = Assert.Single(Warnings());
        Assert.Contains("is not merged with", said);
        // The two lie over one another: a merge would have a page of each in hand.
        double together = (StorageEngine.MergeSourceBytes(a) + StorageEngine.MergeSourceBytes(b)) / (1024.0 * 1024);
        Assert.Contains($"A merge would hold {together:F0} MB for the two", said);
        Assert.NotEqual($"{together:F0}", $"{together / 2:F0}");   // or the figure of one file would read the same
        Assert.Contains(Path.GetFileName(a.FilePath), said);
        Assert.Contains(Path.GetFileName(b.FilePath), said);
        _out.WriteLine(said);

        // And the passes after it find the pair again, and say and do nothing.
        for (int pass = 0; pass < 5; pass++)   // more than the passes after which a bucket that keeps being deferred is skipped
            Assert.False(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        Assert.Single(Warnings());
        Assert.Equal(2, _engine._mergeUnfitWarned.Count);
        Assert.Contains(SegmentKey.Of(a), _engine._mergeUnfitWarned);
        Assert.Contains(SegmentKey.Of(b), _engine._mergeUnfitWarned);
        Assert.Empty(_engine._mergeSkip);
        Assert.Empty(_engine._mergeDeferStrikes);
        Assert.Equal(3, _engine.ListSegments().Count);

        // Two more files come late, over both: one beginning before them, one between the two.
        // The first is the first of a pair now, with a file that has been named; the second is
        // the second of a pair with the one named file and the first of a pair with the other.
        // A file that stays is named once, though the file beside it be a new one each time.
        await FlushAsync(first, 1_500, 2 * TimeSpan.TicksPerSecond);
        await FlushAsync(first + 10 * TimeSpan.TicksPerSecond + TimeSpan.TicksPerSecond / 2, 1_500, 2 * TimeSpan.TicksPerSecond);
        Assert.False(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        Assert.Single(Warnings());
        Assert.Equal(5, _engine.ListSegments().Count);

        // Room for the four: they are merged, and the files that were named are forgotten with
        // them.
        _engine._mergeSourcesBudgetBytes = 4 * price + price / 2;
        Assert.True(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        Assert.False(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        var left = _engine.ListSegments();
        Assert.Equal(2, left.Count);
        Assert.Equal(10_500, RowsOnceEach(left));
        Assert.Empty(_engine._mergeUnfitWarned);
        Assert.Single(Warnings());
    }

    /// <summary>
    /// Files a merge could not hold even one at a time — pages larger than the node has room to
    /// merge — are left as they are though they follow one another, each said once.
    /// </summary>
    [Fact]
    public async Task AFileAMergeCouldNotHoldAloneIsLeftAsItIs_SaidOnce()
    {
        long old = MergeBucketGrid.SealedBucketStart(LogLevel.Information);
        var files = new List<SegmentInfo>();
        for (int f = 0; f < 3; f++)
            files.Add(await FlushAsync(old + f * 3_000 * TimeSpan.TicksPerSecond, 1_500, TimeSpan.TicksPerSecond));

        _engine._mergeSourcesBudgetBytes = files.Min(StorageEngine.MergeSourceBytes) - 1;

        for (int pass = 0; pass < 3; pass++)
            Assert.False(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));

        var said = Warnings();
        Assert.Equal(3, said.Count);
        Assert.All(said, static line => Assert.Contains("is left as it is", line));
        foreach (var file in files)
            Assert.Single(said, line => line.Contains(Path.GetFileName(file.FilePath)));
        Assert.Equal(3, _engine._mergeUnfitWarned.Count);
        Assert.Equal(3, _engine.ListSegments().Count);
        Assert.Empty(_engine._mergeSkip);
        Assert.Empty(_engine._mergeDeferStrikes);
    }

    /// <summary>
    /// Such a file is not in the way of the files around it. Two ordinary files with one between
    /// them in time that a merge could not hold: the two are merged as if it were not there, as
    /// they are around a file that is already as large as files get, and it is said once that
    /// the one stays.
    /// </summary>
    [Fact]
    public async Task AFileAMergeCouldNotHoldAloneIsNotInTheWayOfTheFilesAroundIt()
    {
        long old = MergeBucketGrid.SealedBucketStart(LogLevel.Information);
        var x     = await FlushAsync(old, 1_500, TimeSpan.TicksPerSecond);
        var heavy = await FlushAsync(old + 3_000 * TimeSpan.TicksPerSecond, 1_500, TimeSpan.TicksPerSecond, wide: true);
        var y     = await FlushAsync(old + 6_000 * TimeSpan.TicksPerSecond, 1_500, TimeSpan.TicksPerSecond);

        // What a merge may hold being exactly such a file, the three are a run: they follow one
        // another, and it is held alone.
        Assert.Equal(3, _engine.SelectMergeBatch(StorageEngine.MergeSourceBytes(heavy), null)!.Count);

        // Wider pages are dearer, and a merge here may hold just less than one such file.
        long budget = StorageEngine.MergeSourceBytes(heavy) - 1;
        Assert.True(StorageEngine.MergeSourceBytes(x) <= budget && StorageEngine.MergeSourceBytes(y) <= budget);
        _engine._mergeSourcesBudgetBytes = budget;

        Assert.True(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        Assert.False(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));

        var left = _engine.ListSegments();
        Assert.Equal(2, left.Count);
        Assert.Contains(left, s => s.FilePath == heavy.FilePath);
        var merged = left.Single(s => s.FilePath != heavy.FilePath);
        Assert.Equal(3_000u, merged.EventCount);
        Assert.Equal(x.MinTimestampTicks, merged.MinTimestampTicks);
        Assert.Equal(y.MaxTimestampTicks, merged.MaxTimestampTicks);
        Assert.Equal(4_500, RowsOnceEach(left));

        string said = Assert.Single(Warnings());
        Assert.Contains("is left as it is", said);
        Assert.Contains(Path.GetFileName(heavy.FilePath), said);
        Assert.Equal([SegmentKey.Of(heavy)], _engine._mergeUnfitWarned);
    }

    /// <summary>
    /// Nor is a file whose pages a merge could have in hand, and not with what its WRITER holds more
    /// for a page that large (<c>StorageEngine.MergeAloneBytes</c>): one event of 2 MB, a page of
    /// its own, after one ordinary file and before two. It is not among the candidates either:
    /// the three are one run and ONE pass merges them. Were it a candidate, the run that begins
    /// before it would stop at it, a run of one; the pass would merge the two after it, and the
    /// first would wait for a later pass to step over the file between.
    /// </summary>
    [Fact]
    public async Task AFileAMergeCouldReadAndNotWriteIsNotInTheWayEither()
    {
        long old = MergeBucketGrid.SealedBucketStart(LogLevel.Information);
        var x     = await FlushAsync(old, 1_500, TimeSpan.TicksPerSecond);
        var large = await FlushLargeAsync(old + 2_000 * TimeSpan.TicksPerSecond, 2 << 20);
        var y     = await FlushAsync(old + 2_500 * TimeSpan.TicksPerSecond, 1_500, TimeSpan.TicksPerSecond);
        var z     = await FlushAsync(old + 4_500 * TimeSpan.TicksPerSecond, 1_500, TimeSpan.TicksPerSecond);

        Assert.True(large.LargestPageStagedBytes > 2 << 20, $"the file's largest page is {large.LargestPageStagedBytes} B: not the event of 2 MB");
        long budget = StorageEngine.MergeAloneBytes(large) - 1;
        Assert.True(StorageEngine.MergeSourceBytes(large) <= budget, "the file is too heavy to read: the test is of one too heavy to write");
        Assert.True(new[] { x, y, z }.All(f => StorageEngine.MergeSourceBytes(f) <= budget));
        _engine._mergeSourcesBudgetBytes = budget;

        // One pass, and the three are one file.
        Assert.True(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));
        var left = _engine.ListSegments();
        Assert.Equal(2, left.Count);
        Assert.Contains(left, s => s.FilePath == large.FilePath);
        var merged = left.Single(s => s.FilePath != large.FilePath);
        Assert.Equal(4_500u, merged.EventCount);
        Assert.Equal(x.MinTimestampTicks, merged.MinTimestampTicks);
        Assert.Equal(z.MaxTimestampTicks, merged.MaxTimestampTicks);
        Assert.Equal(4_501, RowsOnceEach(left));
        Assert.False(await _engine.TryMergeSmallSegmentsOnceAsync(CancellationToken.None));

        string said = Assert.Single(Warnings());
        Assert.Contains("is left as it is", said);
        Assert.Contains(Path.GetFileName(large.FilePath), said);
        Assert.Equal([SegmentKey.Of(large)], _engine._mergeUnfitWarned);
    }

    /// <summary>
    /// A catalog entry may be there ahead of the walk of its file's pages: an import that finds
    /// its file already in place registers what it read without one, and walks the file
    /// afterwards. Such an entry says nothing of its pages, and is not planned until it does —
    /// what a merge would hold of the file is not known. The files around it are.
    /// </summary>
    [Fact]
    public async Task AnEntryRegisteredAheadOfItsWalkIsNotPlannedUntilItSaysWhatItsPagesAre()
    {
        long old = MergeBucketGrid.SealedBucketStart(LogLevel.Information);
        var files = new List<SegmentInfo>();
        for (int f = 0; f < 3; f++)
            files.Add(await FlushAsync(old + f * 3_000 * TimeSpan.TicksPerSecond, 1_500, TimeSpan.TicksPerSecond));
        Assert.Equal(files.Select(static s => s.FilePath), _engine.SelectMergeBatch(long.MaxValue, null)!.Select(static s => s.FilePath));

        // The middle one, as an import leaves it: everything but what the walk learns.
        var walked = files[1];
        var bare   = new SegmentInfo
        {
            Id = walked.Id, NodeId = walked.NodeId, FilePath = walked.FilePath, EventCount = walked.EventCount, MinLevel = walked.MinLevel,
            MinTimestampTicks = walked.MinTimestampTicks, MaxTimestampTicks = walked.MaxTimestampTicks,
            CompressedBytes = walked.CompressedBytes, UncompressedBytes = walked.CompressedBytes,
        };
        Assert.True(_engine._segments.TryUpdate(SegmentKey.Of(walked), bare, walked));
        Assert.Equal([files[0].FilePath, files[2].FilePath], _engine.SelectMergeBatch(long.MaxValue, null)!.Select(static s => s.FilePath));

        // The walk done, the entry is the file's own again, and planned.
        Assert.True(_engine._segments.TryUpdate(SegmentKey.Of(walked), walked, bare));
        Assert.Equal(files.Select(static s => s.FilePath), _engine.SelectMergeBatch(long.MaxValue, null)!.Select(static s => s.FilePath));
    }

    // ── Fixture ────────────────────────────────────────────────────────────

    /// <summary>Writes <paramref name="count"/> rows, <paramref name="stepTicks"/> apart from <paramref name="firstTicks"/>, and flushes them into one file.</summary>
    private async Task<SegmentInfo> FlushAsync(long firstTicks, int count, long stepTicks, bool wide = false)
    {
        var had  = new HashSet<string>(_engine.ListSegments().Select(static s => s.FilePath));
        int tmpl = _engine.TemplatePool.Intern("order {OrderId} of {Customer}");
        int svc  = _engine.TemplatePool.Intern("Svc.Orders");
        for (int i = 0; i < count; i++)
            Assert.True(_engine.TryWrite(new LogEventHeader
            {
                TimestampUtcTicks        = firstTicks + i * stepTicks,
                Level                    = LogLevel.Information,
                MessageTemplatePoolIndex = tmpl,
                ServiceNamePoolIndex     = svc,
            }, Props(_n++, wide)));
        await _engine.FlushHotTierAsync();
        return _engine.ListSegments().Single(s => !had.Contains(s.FilePath));
    }

    /// <summary>A file of one event whose one property is <paramref name="bytes"/> long: a page of its own, that large.</summary>
    private async Task<SegmentInfo> FlushLargeAsync(long ticks, int bytes)
    {
        var had = new HashSet<string>(_engine.ListSegments().Select(static s => s.FilePath));
        var buf = new ArrayBufferWriter<byte>(bytes + 16);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(1);
        w.Write("Blob"); w.Write(new string('b', bytes));
        w.Flush();
        Assert.True(_engine.TryWrite(new LogEventHeader
        {
            TimestampUtcTicks        = ticks,
            Level                    = LogLevel.Information,
            MessageTemplatePoolIndex = _engine.TemplatePool.Intern("order {OrderId} of {Customer}"),
            ServiceNamePoolIndex     = _engine.TemplatePool.Intern("Svc.Orders"),
        }, buf.WrittenSpan));
        await _engine.FlushHotTierAsync();
        return _engine.ListSegments().Single(s => !had.Contains(s.FilePath));
    }

    private static byte[] Props(int n, bool wide = false)
    {
        var buf = new ArrayBufferWriter<byte>(256);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(wide ? 12 : 4);
        w.Write("OrderId");  w.Write("order-" + n);
        w.Write("Customer"); w.Write("cust-" + n % 40);
        w.Write("Attempt");  w.Write(n % 5);
        w.Write("Note");     w.Write(string.Create(96, n, static (span, seed) =>
        {
            var rng = new Random(seed);
            for (int c = 0; c < span.Length; c++) span[c] = (char)('a' + rng.Next(26));
        }));
        for (int k = 0; wide && k < 8; k++) { w.Write("Extra" + k); w.Write(n * 31 + k); }
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    /// <summary>The rows of <paramref name="files"/>, counted — after seeing that no id is there twice.</summary>
    private static int RowsOnceEach(IReadOnlyList<SegmentInfo> files)
    {
        var ids = new HashSet<ulong>();
        using var source = MergingSegmentEventSource.Open([.. files.Select(static s => s.FilePath)]);
        int rows = 0;
        while (source.TryReadNext(out var ev))
        {
            Assert.True(ids.Add(ev.Id), $"event {ev.Id} is stored twice");
            rows++;
        }
        return rows;
    }

    private List<string> Warnings() =>
        [.. _lines.Snapshot().Where(static l => l.Level >= MsLogLevel.Warning).Select(static l => l.Message)];

    /// <summary>A peer's rows, for a file written by hand.</summary>
    private sealed class Rows(long firstTicks, int count, ushort nodeId) : ISegmentEventSource
    {
        private int _at;

        public bool TryReadNext(out SegmentEventRef ev)
        {
            if (_at >= count) { ev = default; return false; }
            int i = _at++;
            ev = new SegmentEventRef(
                new Ameto.Core.EventId(nodeId, (uint)i).RawValue, firstTicks + i * TimeSpan.TicksPerSecond, LogLevel.Information,
                0, 0, 0, "peer {OrderId}", "Svc.Peer", Props(i), []);
            return true;
        }
    }

    /// <summary>The lines an engine logs, with their level.</summary>
    private sealed class Lines : ILogger<StorageEngine>
    {
        private readonly List<(MsLogLevel Level, string Message)> _lines = [];

        public List<(MsLogLevel Level, string Message)> Snapshot() { lock (_lines) return [.. _lines]; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(MsLogLevel level) => true;

        public void Log<TState>(MsLogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? error,
                                Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add((level, formatter(state, error)));
        }
    }
}
