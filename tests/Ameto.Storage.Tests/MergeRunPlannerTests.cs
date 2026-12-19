using Ameto.Core;

namespace Ameto.Storage.Tests;

/// <summary>
/// The run planner on its own, against synthetic catalog metadata — which is all it ever reads.
/// The engine-level probes measure what a WORKLOAD converges to; these pin the three decisions
/// the planner makes, at the sizes that make each one visible, without writing a byte.
///
/// <para>The end-to-end tests cannot separate the two candidate sources any more: once the
/// contiguous planner is exhausted the tier fallback merges the same files, so a bucket compacted
/// to exhaustion reaches the same terminal state whether the contiguous run stops at an
/// unmergeable neighbour or steps over it. That difference is still real — it decides whether the
/// FIRST merge overlaps — and this is where it stays observable.</para>
/// </summary>
public sealed class MergeRunPlannerTests
{
    private const long Target  = 512L * 1024 * 1024;
    private const long Maximal = Target / 2;

    /// <summary>A catalog entry with nothing filled in but the two fields the planner reads.</summary>
    private static SegmentInfo Seg(int ordinal, long payloadBytes) => new()
    {
        Id                = new SegmentId((ulong)ordinal),
        NodeId            = new NodeId(0),
        FilePath          = $"seg-{ordinal}",
        MinTimestampTicks = ordinal * TimeSpan.TicksPerHour,
        MaxTimestampTicks = ordinal * TimeSpan.TicksPerHour + TimeSpan.TicksPerMinute,
        EventCount        = 1,
        MinLevel          = LogLevel.Information,
        CompressedBytes   = payloadBytes,
        UncompressedBytes = payloadBytes,
    };

    private static List<SegmentInfo> Bucket(params long[] payloads)
    {
        var list = new List<SegmentInfo>(payloads.Length);
        for (int i = 0; i < payloads.Length; i++) list.Add(Seg(i, payloads[i]));
        return list;
    }

    // ── Contiguity ────────────────────────────────────────────────────────────

    /// <summary>
    /// THE ORIGINAL FINDING. The span guard <c>continue</c>d past a source it could not take, so
    /// the "contiguous oldest-first run" was not contiguous and the merged file spanned right
    /// across the skipped source — every query into that window then opened both.
    ///
    /// <para>A run STOPS at the first file it cannot take. With a 20× outlier at index 2 the run
    /// from index 0 is exactly {0,1}: it may not reach {3,4} however well those would fit.</para>
    /// </summary>
    [Fact]
    public void AContiguousRunStopsAtTheFirstFileItCannotTake()
    {
        var run = StorageEngine.SelectMergeRun(
            Bucket(1000, 1000, 20_000, 1000, 1000),
            StorageEngine.MergeSealedMinSources, Target, Maximal);

        Assert.NotNull(run);
        Assert.Equal([0ul, 1ul], run!.Select(s => s.Id.Value).ToArray());
    }

    /// <summary>
    /// And the walk does not advance past the stop: a run that ends at index j says nothing about
    /// the starts inside it. Here the file at 0 is too small to sit beside either of the others,
    /// so the only legal run begins at 1 — which a planner that skipped ahead to j would miss.
    /// This is why the scan is O(n²) and why that is not a bug to optimise away.
    /// </summary>
    [Fact]
    public void EveryStartIsTriedEvenAfterARunHasBeenCutShort()
    {
        var run = StorageEngine.SelectMergeRun(
            Bucket(100, 100_000, 100_000),
            StorageEngine.MergeSealedMinSources, Target, Maximal);

        Assert.NotNull(run);
        Assert.Equal([1ul, 2ul], run!.Select(s => s.Id.Value).ToArray());
    }

    // ── The three conditions ──────────────────────────────────────────────────

    /// <summary>
    /// GROWTH. A run has to add up to real progress up the size ladder, or a bucket's collapsed
    /// file is re-absorbed for every trickle that reaches size/ratio. Three files at the ratio
    /// bound still fail it; four clear it.
    /// </summary>
    [Fact]
    public void AStragglerIsNeverALegalPartnerForAFileItCannotGrow()
    {
        Assert.Null(StorageEngine.SelectMergeRun(
            Bucket(1_000_000, 300_000), StorageEngine.MergeSealedMinSources, Target, Maximal));

        var run = StorageEngine.SelectMergeRun(
            Bucket(1_000_000, 300_000, 300_000), StorageEngine.MergeSealedMinSources, Target, Maximal);
        Assert.Equal(3, run?.Count);
    }

    /// <summary>
    /// FANOUT, and its fallback. An open bucket needs <see cref="StorageEngine.MergeMinSources"/>
    /// files — unless the run already fills the target, in which case the file it produces is
    /// maximal and leaves the candidate set for good, so it is the last rewrite those bytes will
    /// ever get. Testing the count AFTER the payload budget had truncated the batch is what once
    /// stalled an open bucket at 40 segments and 0 merges.
    /// </summary>
    [Fact]
    public void AMaximalOutputIsWorthMergingHoweverFewSourcesItTook()
    {
        long half = Maximal / 2 + 1;
        Assert.Null(StorageEngine.SelectMergeRun(
            Bucket(1000, 1000, 1000), StorageEngine.MergeMinSources, Target, Maximal));

        var run = StorageEngine.SelectMergeRun(
            Bucket(half, half), StorageEngine.MergeMinSources, Target, Maximal);
        Assert.Equal(2, run?.Count);
    }

    // ── The tier fallback ─────────────────────────────────────────────────────

    /// <summary>
    /// THE BLOCKER BOTH REVIEWS FOUND. Contiguity and the size ratio together left a file whose
    /// time-neighbours are all more than the ratio away in size with no partner at all — it could
    /// not even reach a file of its own exact size, because the run would have to step over the
    /// neighbour. Alternating flush volumes build that shape by themselves, and the catalog then
    /// grew one file per flush forever, in sealed buckets as well as open ones.
    ///
    /// <para>Grouped by size tier, the three 1 KB files are a run whatever sits between them.</para>
    /// </summary>
    [Fact]
    public void SameSizedFilesFindEachOtherAcrossATimeNeighbourNeitherCanTake()
    {
        var bucket = Bucket(1000, 400_000, 1000, 400_000, 1000);
        Assert.Null(StorageEngine.SelectMergeRun(bucket, StorageEngine.MergeSealedMinSources, Target, Maximal));

        var run = StorageEngine.SelectMergeTierRun(bucket, StorageEngine.MergeSealedMinSources, Target, Maximal);
        Assert.NotNull(run);
        Assert.Equal([0ul, 2ul, 4ul], run!.Select(s => s.Id.Value).ToArray());
    }

    /// <summary>
    /// The fallback is a fallback. It declines a bucket whose files are all one tier — there the
    /// contiguous planner has already seen the identical list and its answer is the one that does
    /// not overlap — and it takes the SMALLEST tier first, which is both the cheapest progress per
    /// file removed and what keeps a straggler ladder away from the bucket's collapsed file.
    /// </summary>
    [Fact]
    public void TheFallbackDeclinesASingleTierAndOtherwiseTakesTheSmallest()
    {
        Assert.Null(StorageEngine.SelectMergeTierRun(
            Bucket(1100, 2000, 3000, 1500), StorageEngine.MergeSealedMinSources, Target, Maximal));

        // A collapsed 4 MB file and a ladder of stragglers beside it: the stragglers coalesce,
        // the collapsed file is not touched.
        var run = StorageEngine.SelectMergeTierRun(
            Bucket(4_000_000, 600, 700, 800), StorageEngine.MergeSealedMinSources, Target, Maximal);
        Assert.NotNull(run);
        Assert.DoesNotContain(run!, s => s.UncompressedBytes == 4_000_000);
    }

    /// <summary>
    /// The tier is <c>floor(log₍ratio₎ payload)</c>, so a tier's members satisfy the size-spread
    /// rule by construction — which is why the fallback needs no separate check for it.
    /// </summary>
    [Fact]
    public void ATiersMembersAreWithinTheSizeRatioByConstruction()
    {
        for (long p = 1; p < 1L << 34; p = p * 3 / 2 + 1)
        {
            int t = StorageEngine.SizeTier(p);
            long floor = 1L << (t * 2), ceiling = floor * StorageEngine.MergeRunSizeRatio;
            Assert.True(p >= floor && p < ceiling, $"{p} B is tier {t}, outside [{floor}, {ceiling})");
        }
    }
    // ── What a merge's sources hold ─────────────────────────────────────────
    //
    // A merge has a page in hand of each file whose rows lie around the row being merged, and the
    // planner takes no run that would hold more than a merge is given (StorageEngine.
    // MergeSourceBytes, _mergeSourcesBudgetBytes). The files below are all of one size and one
    // price; what differs is how they lie in time, which is what the bound is counted over.

    private const int Page = 512 * 1024;

    /// <summary>A file of 1 MB whose rows run from <paramref name="first"/> to <paramref name="last"/> minutes, with pages of <paramref name="pageBytes"/> at the most.</summary>
    private static SegmentInfo Lying(int ordinal, int first, int last, int pageBytes = Page, int chunks = 20) => new()
    {
        Id                     = new SegmentId((ulong)ordinal),
        NodeId                 = new NodeId(0),
        FilePath               = $"seg-{ordinal}",
        MinTimestampTicks      = first * TimeSpan.TicksPerMinute,
        MaxTimestampTicks      = last * TimeSpan.TicksPerMinute,
        EventCount             = 1,
        MinLevel               = LogLevel.Information,
        CompressedBytes        = 1 << 20,
        UncompressedBytes      = 1 << 20,
        LargestPageStagedBytes = pageBytes,
        WidestPageChunks       = chunks,
    };

    private static readonly long One = StorageEngine.MergeSourceBytes(Lying(0, 0, 1));

    private static ulong[] Ids(List<SegmentInfo>? run) => run is null ? [] : [.. run.Select(s => s.Id.Value)];

    /// <summary>
    /// THE PRICE. Five times the file's largest page, 2 KB a chunk of its widest and 64 KB: the
    /// worst a source was measured to hold of each (BuildStateProbe.WhatASourceHolds). A file
    /// that does not say what its pages are is priced as a full page of the usual size.
    /// </summary>
    [Fact]
    public void ASourceIsPricedByItsLargestPageAndItsWidest()
    {
        Assert.Equal(64 * 1024 + 5L * Page + 2 * 1024 * 20, One);
        Assert.Equal(64 * 1024 + 5L * (8 << 20) + 2 * 1024 * 2_060,
                     StorageEngine.MergeSourceBytes(Lying(0, 0, 1, pageBytes: 8 << 20, chunks: 2_060)));
        Assert.Equal(64 * 1024 + 5L * Page, StorageEngine.MergeSourceBytes(Seg(0, 1 << 20)));
    }

    /// <summary>
    /// Ten files that follow one another, and a merge that may hold ONE of them: all ten are one
    /// run. However many files there are and however heavy, one is in hand at a time.
    /// </summary>
    [Fact]
    public void FilesThatFollowOneAnotherAreNeverStoppedByWhatTheyHold()
    {
        var bucket = new List<SegmentInfo>();
        for (int i = 0; i < 10; i++) bucket.Add(Lying(i, i * 10, i * 10 + 5));

        var unfit = new List<SegmentInfo>();
        var run   = StorageEngine.SelectMergeRun(bucket, StorageEngine.MergeMinSources, Target, Maximal, One, unfit);

        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7, 8, 9], Ids(run));
        Assert.Empty(unfit);
        Assert.Equal(One, StorageEngine.MergeRunSourceBytes(bucket));
    }

    /// <summary>
    /// Ten files whose rows all lie over one another, and a merge that may hold three: the run
    /// stops at the fourth and is merged though it is BELOW the fanout of eight — more files
    /// would not make it larger, the next being the one it cannot hold. With room for all ten it
    /// is all ten; and three files that are simply all there is are no run in an open bucket, as
    /// before.
    /// </summary>
    [Fact]
    public void ARunStopsAtTheFileItCannotBeHeldWith_AndIsMergedBelowTheFanout()
    {
        var bucket = new List<SegmentInfo>();
        for (int i = 0; i < 10; i++) bucket.Add(Lying(i, i, 100));

        Assert.Equal([0, 1, 2], Ids(StorageEngine.SelectMergeRun(bucket, StorageEngine.MergeMinSources, Target, Maximal, 3 * One)));
        Assert.Equal([0, 1, 2], Ids(StorageEngine.SelectMergeRun(bucket, StorageEngine.MergeMinSources, Target, Maximal, 4 * One - 1)));
        Assert.Equal([0, 1, 2, 3], Ids(StorageEngine.SelectMergeRun(bucket, StorageEngine.MergeMinSources, Target, Maximal, 4 * One)));
        Assert.Equal(10, StorageEngine.SelectMergeRun(bucket, StorageEngine.MergeMinSources, Target, Maximal, 10 * One)!.Count);
        Assert.Equal(10, StorageEngine.SelectMergeRun(bucket, StorageEngine.MergeMinSources, Target, Maximal)!.Count);
        Assert.Equal(10 * One, StorageEngine.MergeRunSourceBytes(bucket));

        var three = bucket.GetRange(0, 3);
        Assert.Null(StorageEngine.SelectMergeRun(three, StorageEngine.MergeMinSources, Target, Maximal, 3 * One));
        Assert.Null(StorageEngine.SelectMergeRun(three, StorageEngine.MergeMinSources, Target, Maximal));
    }

    /// <summary>
    /// Ten files, each running into the next and into no other, and a merge that may hold two:
    /// all ten are one run. A file whose last row has gone is not held while the third is read —
    /// though held all at once the ten would be five times what a merge may hold.
    /// </summary>
    [Fact]
    public void OnlyTheFilesStillBeingReadAreCountedWithTheNext()
    {
        var bucket = new List<SegmentInfo>();
        for (int i = 0; i < 10; i++) bucket.Add(Lying(i, i * 10, i * 10 + 15));

        Assert.Equal(10, StorageEngine.SelectMergeRun(bucket, StorageEngine.MergeMinSources, Target, Maximal, 2 * One)!.Count);
        Assert.Equal(2 * One, StorageEngine.MergeRunSourceBytes(bucket));

        // One that runs on past the next two is held with both.
        bucket[3] = Lying(3, 30, 55);
        Assert.Equal(3 * One, StorageEngine.MergeRunSourceBytes(bucket));
        Assert.Equal([0, 1, 2, 3, 4], Ids(StorageEngine.SelectMergeRun(bucket, StorageEngine.MergeMinSources, Target, Maximal, 2 * One)));
    }

    /// <summary>
    /// A file that ends at the very tick the next begins is held with it: its last row may sort
    /// after the other's first. One tick apart, they follow one another.
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void AFileThatEndsWhereTheNextBeginsIsHeldWithIt(int ticksApart, bool merged)
    {
        var a = Lying(0, 0, 10);
        var b = new SegmentInfo
        {
            Id = new SegmentId(1), NodeId = new NodeId(0), FilePath = "seg-1", EventCount = 1, MinLevel = LogLevel.Information,
            MinTimestampTicks = a.MaxTimestampTicks + ticksApart, MaxTimestampTicks = a.MaxTimestampTicks + TimeSpan.TicksPerMinute,
            CompressedBytes = 1 << 20, UncompressedBytes = 1 << 20, LargestPageStagedBytes = Page, WidestPageChunks = 20,
        };
        List<SegmentInfo> bucket = [a, b];

        Assert.Equal(merged ? [0UL, 1UL] : [], Ids(StorageEngine.SelectMergeRun(bucket, StorageEngine.MergeSealedMinSources, Target, Maximal, 2 * One - 1)));
        Assert.Equal(merged ? One : 2 * One, StorageEngine.MergeRunSourceBytes(bucket));
    }

    /// <summary>
    /// Two files that cannot be held together are no run — here, where the run is chosen, so the
    /// pass spends nothing on them — and the pair is reported. So is a file a merge could not
    /// hold by itself, as a pair with itself. Files that can be merged report nothing.
    /// </summary>
    [Fact]
    public void FilesThatCannotBeHeldTogetherAreNoRun_AndAreReported()
    {
        List<SegmentInfo> pair = [Lying(0, 0, 100), Lying(1, 50, 150)];
        var unfit = new List<SegmentInfo>();

        Assert.Null(StorageEngine.SelectMergeRun(pair, StorageEngine.MergeSealedMinSources, Target, Maximal, 2 * One - 1, unfit));
        Assert.Equal([0UL, 1UL], unfit.Select(s => s.Id.Value));

        unfit.Clear();
        Assert.NotNull(StorageEngine.SelectMergeRun(pair, StorageEngine.MergeSealedMinSources, Target, Maximal, 2 * One, unfit));
        Assert.Empty(unfit);

        Assert.Null(StorageEngine.SelectMergeRun(pair, StorageEngine.MergeSealedMinSources, Target, Maximal, One - 1, unfit));
        Assert.Equal([0UL, 0UL], unfit.Select(s => s.Id.Value));

        // Three that lie over one another where two may be held: the first two are a run, and
        // nothing is reported of the third — it fits, only not with these two.
        List<SegmentInfo> three = [Lying(0, 0, 100), Lying(1, 10, 100), Lying(2, 20, 100)];
        unfit.Clear();
        Assert.Equal([0, 1], Ids(StorageEngine.SelectMergeRun(three, StorageEngine.MergeSealedMinSources, Target, Maximal, 2 * One, unfit)));
        Assert.Empty(unfit);
    }

    /// <summary>
    /// A file a merge could not hold even by itself is reported BY ITSELF, whatever stands
    /// before it: not as a pair with the file before it, which it does not lie over and which
    /// has no part in it. After a run of two as after a run of one; the run of two is merged.
    /// </summary>
    [Fact]
    public void AFileTooHeavyByItselfIsReportedByItself_NotWithTheFileBeforeIt()
    {
        var unfit = new List<SegmentInfo>();

        // One ordinary file, then the heavy one an hour later.
        List<SegmentInfo> apart = [Lying(0, 0, 10), Lying(1, 60, 120, pageBytes: 4 * Page)];
        Assert.True(StorageEngine.MergeSourceBytes(apart[1]) > 2 * One);
        Assert.Null(StorageEngine.SelectMergeRun(apart, StorageEngine.MergeSealedMinSources, Target, Maximal, 2 * One, unfit));
        Assert.Equal([1UL, 1UL], unfit.Select(s => s.Id.Value));

        // Two ordinary files that lie over one another, the heavy one over both, another after.
        List<SegmentInfo> mixed = [Lying(0, 0, 100), Lying(1, 10, 100), Lying(2, 20, 100, pageBytes: 4 * Page), Lying(3, 30, 100)];
        unfit.Clear();
        Assert.Equal([0, 1], Ids(StorageEngine.SelectMergeRun(mixed, StorageEngine.MergeSealedMinSources, Target, Maximal, 2 * One, unfit)));
        Assert.Equal([2UL, 2UL], unfit.Select(s => s.Id.Value));
    }

    /// <summary>
    /// The files are counted by what each holds, not by how many there are: a file whose largest
    /// page is four times another's takes the room of four.
    /// </summary>
    [Fact]
    public void AHeavierFileTakesMoreOfWhatAMergeMayHold()
    {
        var  heavy  = Lying(0, 0, 100, pageBytes: 4 * Page);
        long budget = StorageEngine.MergeSourceBytes(heavy) + 2 * One;
        List<SegmentInfo> bucket = [heavy, Lying(1, 10, 100), Lying(2, 20, 100), Lying(3, 30, 100)];

        Assert.Equal([0, 1, 2], Ids(StorageEngine.SelectMergeRun(bucket, StorageEngine.MergeMinSources, Target, Maximal, budget)));
        Assert.Equal(StorageEngine.MergeSourceBytes(heavy) + 3 * One, StorageEngine.MergeRunSourceBytes(bucket));
    }

    /// <summary>
    /// The other three rules stand for a run that was stopped: one whose rest does not add up to
    /// its largest file's share is still not worth the rewrite.
    /// </summary>
    [Fact]
    public void ARunThatWasStoppedStillHasToGrow()
    {
        var big = new SegmentInfo
        {
            Id = new SegmentId(0), NodeId = new NodeId(0), FilePath = "seg-0", EventCount = 1, MinLevel = LogLevel.Information,
            MinTimestampTicks = 0, MaxTimestampTicks = 100 * TimeSpan.TicksPerMinute,
            CompressedBytes = 3 << 20, UncompressedBytes = 3 << 20, LargestPageStagedBytes = Page, WidestPageChunks = 20,
        };
        List<SegmentInfo> bucket = [big, Lying(1, 10, 100), Lying(2, 20, 100), Lying(3, 30, 100)];

        // Stopped after the big file and one small one: 1 MB beside 3 MB is not growth, and the
        // run that begins at the next file is taken instead.
        Assert.Equal([1, 2], Ids(StorageEngine.SelectMergeRun(bucket, StorageEngine.MergeMinSources, Target, Maximal, 2 * One)));
    }

    /// <summary>The run inside one size tier is bounded the same way, and reports the same.</summary>
    [Fact]
    public void ARunInsideASizeTierIsBoundedTheSameWay()
    {
        // Small and large by turns, so that no two neighbours in time may share a run and only the
        // tier fallback finds one: the four small files, all lying over one another.
        var bucket = new List<SegmentInfo>();
        for (int i = 0; i < 8; i++)
        {
            long payload = (i & 1) == 0 ? 1 << 20 : 64L << 20;
            bucket.Add(new SegmentInfo
            {
                Id = new SegmentId((ulong)i), NodeId = new NodeId(0), FilePath = $"seg-{i}", EventCount = 1, MinLevel = LogLevel.Information,
                MinTimestampTicks = i * TimeSpan.TicksPerMinute, MaxTimestampTicks = 100 * TimeSpan.TicksPerMinute,
                CompressedBytes = payload, UncompressedBytes = payload, LargestPageStagedBytes = Page, WidestPageChunks = 20,
            });
        }
        Assert.Null(StorageEngine.SelectMergeRun(bucket, StorageEngine.MergeSealedMinSources, Target, Maximal));

        Assert.Equal([0, 2, 4, 6], Ids(StorageEngine.SelectMergeTierRun(bucket, StorageEngine.MergeSealedMinSources, Target, Maximal)));
        Assert.Equal([0, 2, 4], Ids(StorageEngine.SelectMergeTierRun(bucket, StorageEngine.MergeSealedMinSources, Target, Maximal, 3 * One)));

        var unfit = new List<SegmentInfo>();
        Assert.Null(StorageEngine.SelectMergeTierRun(bucket, StorageEngine.MergeSealedMinSources, Target, Maximal, 2 * One - 1, unfit));
        Assert.Contains(unfit, s => s.Id.Value == 0);
    }

    /// <summary>
    /// What a merge may hold of its sources is what one build permit stands for, less the writer's
    /// part: the dearer of a flush and a merge where the managed build share has room for it, the
    /// share where it has not, and never less than a merge's own price leaves.
    /// </summary>
    [Fact]
    public void WhatAMergeMayHoldOfItsSourcesIsWhatAPermitStandsForLessTheWriter()
    {
        const long Mb = 1L << 20, Group = 64 * Mb;
        Assert.Equal(96 * Mb, StorageEngine.MergeBuildBytes(Group));
        Assert.Equal(32 * Mb, StorageEngine.MergeWriterBytes(Group));

        // A permit of 175 MB (a flush of the default tier), on a host with room: 175 less 32.
        Assert.Equal(143 * Mb, StorageEngine.MergeSourcesBudget(175 * Mb, 640 * Mb, Group));
        // The same permit where the whole share is 96 MB, in groups of 24 MB: 96 less 12.
        Assert.Equal(84 * Mb, StorageEngine.MergeSourcesBudget(175 * Mb, 96 * Mb, 24 * Mb));
        // A small tier, whose flush is cheaper than a merge: the merge's own 96 less 32.
        Assert.Equal(64 * Mb, StorageEngine.MergeSourcesBudget(96 * Mb, 640 * Mb, Group));
        // And a share smaller than a merge of the smallest group: that merge's 12 less 4.
        Assert.Equal(8 * Mb, StorageEngine.MergeSourcesBudget(44 * Mb, 6 * Mb, 8 * Mb));
    }
}