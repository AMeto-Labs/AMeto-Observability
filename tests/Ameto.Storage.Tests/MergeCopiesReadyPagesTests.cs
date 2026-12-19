using System.Buffers;
using System.Buffers.Binary;
using Ameto.Core;
using Ameto.Testing;
using MessagePack;
using Xunit;

namespace Ameto.Storage.Tests;

/// <summary>
/// A MERGE MOVES A PAGE AS IT IS STORED WHERE IT CAN (<see cref="SegmentWriter.CopiesReadyPages"/>),
/// and what it writes holds the rows a merge of rows writes, in the same order.
///
/// <para>Every case here merges the same sources twice — pages moved, and every row built again —
/// and holds the two files against each other: the rows with every field and payload, what the
/// header says of them, and the counts summary. What differs between the two is where the pages
/// are cut, and that is asserted on its own, page by page: which were moved, which were built to
/// end where a source's page ended, and which are the short ones a merge is there to gather.</para>
///
/// <para>The pages are cut at a hundred rows and never by bytes, so a page's size is its rows and
/// the shapes below can be counted by hand. The counters are process-wide, which is why this
/// depends on the assembly's <c>DisableTestParallelization</c>.</para>
/// </summary>
public sealed class MergeCopiesReadyPagesTests : IDisposable
{
    private const int PageRows = 100;

    private static readonly long Origin = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-copypages-" + Guid.NewGuid().ToString("N"));
    private ulong _nextId = 1;

    public MergeCopiesReadyPagesTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => TestDataDirectory.Delete(_dir);

    // ── Files that follow one another ───────────────────────────────────────

    /// <summary>
    /// Three files, one after another in time, each three full pages and thirty rows over. The
    /// full pages are moved. The thirty rows are too few to be a page of their own, so the page
    /// after them is built with them, and from there the pages are moved again.
    /// </summary>
    [Fact]
    public void PagesOfFilesThatFollowOneAnotherAreMoved()
    {
        string a = Write("a.seg", Run(0, 330)), b = Write("b.seg", Run(1_000, 330)), c = Write("c.seg", Run(2_000, 330));

        var moved = Merge("moved.seg", [a, b, c]);
        var built = Merge("built.seg", [a, b, c], copies: false);

        Assert.Equal(7, moved.Copied);
        Assert.Equal(2, moved.Stretched);
        Assert.Equal([100, 100, 100, 130, 100, 100, 130, 100, 100, 30], PagesOf(moved.Path));

        Assert.Equal(0, built.Copied);
        Assert.Equal(0, built.Stretched);
        Assert.Equal([100, 100, 100, 100, 100, 100, 100, 100, 100, 90], PagesOf(built.Path));

        AssertSameRows(built, moved);
    }

    /// <summary>
    /// What a merge wrote is merged again: its pages are full ones, the stretched ones among them,
    /// and all but the short last page of each file are moved.
    /// </summary>
    [Fact]
    public void WhatAMergeWroteIsMovedByTheNext()
    {
        string[] first  = [Write("a.seg", Run(0, 330)), Write("b.seg", Run(1_000, 330)), Write("c.seg", Run(2_000, 330))];
        string[] second = [Write("d.seg", Run(3_000, 330)), Write("e.seg", Run(4_000, 330)), Write("f.seg", Run(5_000, 330))];
        string m1 = Merge("m1.seg", first).Path, m2 = Merge("m2.seg", second).Path;

        var moved = Merge("moved.seg", [m1, m2]);
        var built = Merge("built.seg", [.. first, .. second], copies: false);

        Assert.Equal(17, moved.Copied);
        Assert.Equal(1, moved.Stretched);
        Assert.Equal([100, 100, 100, 130, 100, 100, 130, 100, 100, 130, 100, 100, 130, 100, 100, 130, 100, 100, 30],
                     PagesOf(moved.Path));
        AssertSameRows(built, moved);
    }

    // ── Which page is moved ─────────────────────────────────────────────────

    /// <summary>
    /// A page is moved only where every row of it comes before the next row of every other source.
    /// Two files that overlap in the middle: the pages before the overlap and after it are moved,
    /// the rows inside it are merged one at a time.
    /// </summary>
    [Fact]
    public void APageIsMovedOnlyWhereNoOtherSourceHasARowBeforeItsEnd()
    {
        // a: rows at 0, 10, ... 3990 ticks; b: 2505, 2515, ... 6495. They run into each other from
        // a's third page to b's second.
        string a = Write("a.seg", Run(0, 400, stepTicks: 10)), b = Write("b.seg", Run(0, 400, stepTicks: 10, firstTick: 2_505));

        var moved = Merge("moved.seg", [a, b]);
        var built = Merge("built.seg", [a, b], copies: false);

        Assert.Equal(4, moved.Copied);
        Assert.Equal(0, moved.Stretched);
        Assert.Equal([100, 100, 100, 100, 100, 100, 100, 100], PagesOf(moved.Path));
        AssertSameRows(built, moved);
    }

    /// <summary>
    /// With three sources a page has to stand clear of both of the others, whichever of them the
    /// merge would turn to first. One file runs into the first file's second and third pages, one
    /// lies far after both: asked in either order, the first file's first page is moved, its other
    /// two are not, and the far file's three are.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APageStandsClearOfEveryOtherSource(bool overlapSecond)
    {
        string a       = Write("a.seg", Run(0, 300));
        string overlap = Write("o.seg", Run(150, 100, firstTick: 5));
        string far     = Write("f.seg", Run(10_000, 300));
        string[] sources = overlapSecond ? [a, overlap, far] : [a, far, overlap];

        var moved = Merge("moved.seg", sources);

        Assert.Equal(4, moved.Copied);
        Assert.Equal(0, moved.Stretched);
        Assert.Equal([100, 100, 100, 100, 100, 100, 100], PagesOf(moved.Path));
        AssertSameRows(Merge("built.seg", sources, copies: false), moved);
    }

    /// <summary>Two files whose rows alternate have no page that stands clear of the other: none is moved.</summary>
    [Fact]
    public void FilesWhoseRowsAlternateAreMergedRowByRow()
    {
        string a = Write("a.seg", Run(0, 300, stepTicks: 10)), b = Write("b.seg", Run(0, 300, stepTicks: 10, firstTick: 5));

        var moved = Merge("moved.seg", [a, b]);
        var built = Merge("built.seg", [a, b], copies: false);

        Assert.Equal(0, moved.Copied);
        Assert.Equal(PagesOf(built.Path), PagesOf(moved.Path));
        AssertSameRows(built, moved);
    }

    /// <summary>
    /// The last row of one file and the first of the next carry the same timestamp, and the order
    /// between them is the ids'. With the page's row first the page stands clear and is moved; with
    /// the other file's row first it does not, and that row goes in before the page's last.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATieAtAPagesEndIsSettledByTheIds(bool pageFirst)
    {
        long tie = Origin + 99 * TimeSpan.TicksPerSecond;
        var first  = Run(0, 100);                                       // ends at the tie
        var second = Run(99, 100);                                      // begins at it
        Assert.Equal(tie, first[^1].Ts);
        Assert.Equal(tie, second[0].Ts);
        first[^1]  = first[^1] with { Id = pageFirst ? 1_000_000UL : 1_000_001UL };
        second[0]  = second[0] with { Id = pageFirst ? 1_000_001UL : 1_000_000UL };

        string a = Write("a.seg", first), b = Write("b.seg", second);
        var moved = Merge("moved.seg", [a, b]);
        var built = Merge("built.seg", [a, b], copies: false);

        Assert.Equal(pageFirst ? 2 : 0, moved.Copied);
        AssertSameRows(built, moved);
        // The second file is read while the first still has its page in hand: its first row's id
        // is what settles the tie.
        Assert.Equal(2, moved.Held);
    }

    /// <summary>
    /// Timestamp and id both the same — which the engine does not write, and a merge still has an
    /// order for: the source named first goes first. A page whose last row ties with the first row
    /// of a source named after it stands clear; one that ties with a source named before it does
    /// not, and that source's row goes in before the page's last, as it does row by row.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFullTieIsSettledByTheOrderOfTheSources(bool pageSourceFirst)
    {
        var first  = Run(0, 100);
        var second = Run(99, 100);
        Assert.Equal(first[^1].Ts, second[0].Ts);
        first[^1] = first[^1] with { Id = 1_000_000UL };
        second[0] = second[0] with { Id = 1_000_000UL };
        Assert.NotEqual(first[^1].Props, second[0].Props);              // the two rows can be told apart

        string a = Write("a.seg", first), b = Write("b.seg", second);
        string[] sources = pageSourceFirst ? [a, b] : [b, a];
        var moved = Merge("moved.seg", sources);
        var built = Merge("built.seg", sources, copies: false);

        Assert.Equal(pageSourceFirst ? 2 : 0, moved.Copied);
        AssertSameRows(built, moved);
    }

    /// <summary>
    /// A flushed page is packed again by a merge that packs harder: this is where a page gets the
    /// form it keeps. A writer that packs no harder than the page was packed moves it.
    /// </summary>
    [Theory]
    [InlineData(SegmentCompression.Fast, SegmentCompression.High, 0)]
    [InlineData(SegmentCompression.Fast, SegmentCompression.Fast, 6)]
    [InlineData(SegmentCompression.High, SegmentCompression.High, 6)]
    [InlineData(SegmentCompression.High, SegmentCompression.Fast, 6)]
    public void APageIsMovedWhenItIsPackedAsHardAsTheMergePacks(SegmentCompression sources, SegmentCompression merge, int copied)
    {
        string a = Write("a.seg", Run(0, 300), sources), b = Write("b.seg", Run(1_000, 300), sources);

        var moved = Merge("moved.seg", [a, b], packed: merge);
        var built = Merge("built.seg", [a, b], copies: false, packed: merge);

        Assert.Equal(copied, moved.Copied);
        AssertSameRows(built, moved);

        using var reader = SegmentReader.Open(moved.Path);
        Assert.Equal(merge == SegmentCompression.High, reader.PackedHard);
    }

    /// <summary>
    /// The short pages of small files are built again, together: eight files of thirty rows become
    /// two full pages and the rest, where moving them would have left eight stubs.
    /// </summary>
    [Fact]
    public void ShortPagesAreGatheredIntoFullOnes()
    {
        var sources = new string[8];
        for (int i = 0; i < sources.Length; i++) sources[i] = Write($"s{i}.seg", Run(i * 100, 30));

        var moved = Merge("moved.seg", sources);

        Assert.Equal(0, moved.Copied);
        Assert.Equal(0, moved.Stretched);
        Assert.Equal([100, 100, 40], PagesOf(moved.Path));
        AssertSameRows(Merge("built.seg", sources, copies: false), moved);
    }

    /// <summary>
    /// Half a page is the line: a last page of fifty rows is a page worth keeping and is moved as
    /// it is; one of forty-nine is built into the page that follows it.
    /// </summary>
    [Theory]
    [InlineData(50, 4, 0, new[] { 100, 50, 100, 100 })]
    [InlineData(49, 2, 1, new[] { 100, 149, 100 })]
    public void HalfAPageIsAPage(int tail, int copied, int stretched, int[] pages)
    {
        string a = Write("a.seg", Run(0, 100 + tail)), b = Write("b.seg", Run(1_000, 200));

        var moved = Merge("moved.seg", [a, b]);

        Assert.Equal(copied, moved.Copied);
        Assert.Equal(stretched, moved.Stretched);
        Assert.Equal(pages, PagesOf(moved.Path));
        AssertSameRows(Merge("built.seg", [a, b], copies: false), moved);
    }

    /// <summary>
    /// A page is cut at a count of rows or at a count of bytes, whichever comes first, and half of
    /// either makes it a page worth keeping. Two pages far short of half the rows: with half the
    /// byte cut in each they are moved, one byte short of it they are gathered into one.
    /// </summary>
    [Theory]
    [InlineData(true, 2, new[] { 60, 60 })]
    [InlineData(false, 0, new[] { 120 })]
    public void HalfThePageBytesIsAPageToo(bool half, int copied, int[] pages)
    {
        string a = Write("a.seg", Run(0, 60)), b = Write("b.seg", Run(1_000, 60));
        int stagedA, stagedB;
        using (var reader = SegmentReader.Open(a)) stagedA = reader.StagedBytesOfBlock(0);
        using (var reader = SegmentReader.Open(b)) stagedB = reader.StagedBytesOfBlock(0);

        // Half of the cut is the smaller page's bytes exactly, or one more than the larger's.
        int cut = half ? 2 * Math.Min(stagedA, stagedB) : 2 * Math.Max(stagedA, stagedB) + 2;

        var moved = Merge("moved.seg", [a, b], pageRows: 100_000, pageBytes: cut);

        Assert.Equal(copied, moved.Copied);
        Assert.Equal(0, moved.Stretched);
        Assert.Equal(pages, PagesOf(moved.Path));
        AssertSameRows(Merge("built.seg", [a, b], copies: false, pageRows: 100_000, pageBytes: cut), moved);
    }

    // ── The rows that wait ──────────────────────────────────────────────────

    /// <summary>
    /// Rows that came one at a time wait in the open page when a page to move comes up. Sixty of
    /// them are a page of their own and end early; thirty are built into one page with the page
    /// ahead. Either way the pages after that are moved.
    /// </summary>
    [Theory]
    [InlineData(160, 2, 0, new[] { 100, 60, 100, 100 })]
    [InlineData(130, 1, 1, new[] { 100, 130, 100 })]
    public void RowsThatWaitEndTheirPageOrAreBuiltIntoTheNext(int flushed, int copied, int stretched, int[] pages)
    {
        // A flushed file's pages are never moved by a merge that packs harder: its rows come one at a time.
        string a = Write("a.seg", Run(0, flushed), SegmentCompression.Fast), b = Write("b.seg", Run(1_000, 200));

        var moved = Merge("moved.seg", [a, b]);

        Assert.Equal(copied, moved.Copied);
        Assert.Equal(stretched, moved.Stretched);
        Assert.Equal(pages, PagesOf(moved.Path));
        AssertSameRows(Merge("built.seg", [a, b], copies: false), moved);
    }

    /// <summary>
    /// A page is built with the rows that wait only while the two make no more than a page and a
    /// half. Past that the rows are cut the usual way — and what is then left waiting is enough
    /// for a page of its own, so the page after is moved all the same.
    /// </summary>
    [Fact]
    public void APageTooLargeToTakeTheWaitingRowsIsCutTheUsualWay()
    {
        string a = Write("a.seg", Run(0, 20), SegmentCompression.Fast);
        string b = Write("b.seg", Run(1_000, 298), pageRows: 149);
        Assert.Equal([149, 149], PagesOf(b));

        var moved = Merge("moved.seg", [a, b]);

        Assert.Equal(1, moved.Copied);
        Assert.Equal(0, moved.Stretched);
        Assert.Equal([100, 69, 149], PagesOf(moved.Path));
        AssertSameRows(Merge("built.seg", [a, b], copies: false), moved);
    }

    /// <summary>
    /// The page built with the rows that wait is held to a page and a half in bytes as in rows,
    /// and within that it is not cut at the usual count of bytes: it ends where its source's page
    /// ended. Twenty rows wait before a page of sixty. Where the two fit in a page and a half they
    /// are one page, larger than the cut; where they do not, the rows are cut the usual way.
    /// Either way the page after is moved.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APageBuiltLongIsHeldToAPageAndAHalfOfBytes(bool fits)
    {
        string a = Write("a.seg", Run(0, 20), SegmentCompression.Fast);
        string b = Write("b.seg", Run(1_000, 60)), c = Write("c.seg", Run(2_000, 60));
        int waiting, page, after;
        using (var reader = SegmentReader.Open(a)) waiting = reader.StagedBytesOfBlock(0);
        using (var reader = SegmentReader.Open(b)) page    = reader.StagedBytesOfBlock(0);
        using (var reader = SegmentReader.Open(c)) after   = reader.StagedBytesOfBlock(0);

        // The cut in bytes; rows never cut a page here. The waiting rows are under half of it, the
        // pages of b and c are over half, and the waiting rows with b's page are more than the cut:
        // within a page and a half of it in the one case, past that in the other.
        int cut = fits ? page + waiting / 2 : page * 4 / 5;
        Assert.True(waiting < cut / 2 && page >= cut / 2 && after >= cut / 2);
        Assert.True(waiting + page > cut);
        Assert.Equal(fits, waiting + page <= cut + cut / 2);

        var moved = Merge("moved.seg", [a, b, c], pageRows: 100_000, pageBytes: cut);
        int[] pages = PagesOf(moved.Path);

        Assert.Equal(1, moved.Copied);
        Assert.Equal(fits ? 1 : 0, moved.Stretched);
        if (fits) Assert.Equal([80, 60], pages);
        else
        {
            // b's page is larger than the cut, so the eighty rows are two pages: one cut at the
            // count of bytes, and the rest — enough to be a page — ended before c's is moved.
            Assert.Equal(3, pages.Length);
            Assert.Equal(80, pages[0] + pages[1]);
            Assert.Equal(60, pages[2]);
        }
        AssertSameRows(Merge("built.seg", [a, b, c], copies: false, pageRows: 100_000, pageBytes: cut), moved);
    }

    // ── The index of a moved page ───────────────────────────────────────────

    /// <summary>
    /// A sink that takes pages whole is given a moved page by its place in its source group's
    /// section, between two pages of rows and never inside one, and the section it writes counts
    /// the pages its group has. The source's section is asked about once a group.
    /// </summary>
    [Fact]
    public void ASinkThatTakesPagesIsGivenTheSourceGroupsSection()
    {
        var writing = new Journal();
        string a = Write("a.seg", Run(0, 330), sink: writing.Factory), b = Write("b.seg", Run(1_000, 330), sink: writing.Factory);

        var journal = new Journal();
        var moved   = Merge("moved.seg", [a, b], sink: journal.Factory);

        Assert.Equal(5, moved.Copied);
        Assert.Equal(1, moved.Stretched);
        // a's three full pages; then b's first is built with a's thirty rows, and its second and third moved.
        Assert.Equal([(4, 0), (4, 1), (4, 2), (4, 1), (4, 2)], journal.Taken);
        Assert.Equal(2, journal.Asked);
        Assert.Equal(30 + 100 + 30, journal.Rows);

        using var reader = SegmentReader.Open(moved.Path);
        Assert.Equal([100, 100, 100, 130, 100, 100, 30], PagesOf(moved.Path));
        int pages = 0;
        for (int g = 0; g < reader.Groups.Length; g++)
        {
            Assert.Equal(reader.Groups[g].BlockCount, PagesASectionCounts(reader.ReadInvertedIndexBytes(g)));
            pages += reader.Groups[g].BlockCount;
        }
        Assert.Equal(reader.BlockCount, pages);
        AssertSameRows(Merge("built.seg", [a, b], copies: false, sink: new Journal().Factory), moved);
    }

    /// <summary>
    /// A group is sealed between two moved pages as between two built ones: with a budget of a few
    /// pages the merged file has many groups, each with a section for exactly its own pages, and
    /// a moved page is found in the group it went to, which its rows bound in time.
    /// </summary>
    [Fact]
    public void GroupsAreSealedBetweenMovedPages()
    {
        var writing = new Journal();
        string a = Write("a.seg", Run(0, 1_000), sink: writing.Factory), b = Write("b.seg", Run(2_000, 1_000), sink: writing.Factory);
        long budget;
        using (var reader = SegmentReader.Open(a)) budget = 3L * reader.StagedBytesOfBlock(0) - 1;

        var moved = Merge("moved.seg", [a, b], sink: new Journal().Factory, budget: budget);

        Assert.Equal(20, moved.Copied);
        var stored = RowsOf(moved.Path);
        using (var reader = SegmentReader.Open(moved.Path))
        {
            Assert.True(reader.GroupsCoverBlocks);
            Assert.True(reader.Groups.Length >= 5, $"{reader.Groups.Length} group(s): the budget was meant to seal one every few pages");
            uint rows = 0;
            for (int g = 0; g < reader.Groups.Length; g++)
            {
                var group = reader.Groups[g];
                Assert.Equal(group.BlockCount, PagesASectionCounts(reader.ReadInvertedIndexBytes(g)));
                Assert.Equal(rows, group.FirstOrdinal);
                Assert.Equal(reader.FirstOrdinalOfBlock(group.FirstBlock), group.FirstOrdinal);
                // What a windowed query drops a group by: the times of its first row and its last.
                Assert.Equal(stored[(int)group.FirstOrdinal].Ts, group.MinTs);
                Assert.Equal(stored[(int)(group.FirstOrdinal + group.EventCount) - 1].Ts, group.MaxTs);
                rows += group.EventCount;
            }
            Assert.Equal(2_000u, rows);
        }
        AssertSameRows(Merge("built.seg", [a, b], copies: false, sink: new Journal().Factory, budget: budget), moved);
    }

    /// <summary>
    /// The rows that wait end their page before a page is moved, and that page may be the one
    /// that fills its group: the group is sealed there, and the moved page begins the next. With
    /// a budget every page fills, each page is a group of its own.
    /// </summary>
    [Fact]
    public void AGroupTheWaitingRowsFilledIsSealedBeforeThePage()
    {
        var writing = new Journal();
        string a = Write("a.seg", Run(0, 60), SegmentCompression.Fast, writing.Factory);
        string b = Write("b.seg", Run(1_000, 300), sink: writing.Factory);

        var journal = new Journal();
        var moved   = Merge("moved.seg", [a, b], sink: journal.Factory, budget: 1);

        Assert.Equal(3, moved.Copied);
        Assert.Equal([(3, 0), (3, 1), (3, 2)], journal.Taken);
        Assert.Equal([60, 100, 100, 100], PagesOf(moved.Path));

        using var reader = SegmentReader.Open(moved.Path);
        Assert.Equal(4, reader.Groups.Length);
        for (int g = 0; g < reader.Groups.Length; g++)
        {
            Assert.Equal(g, reader.Groups[g].FirstBlock);
            Assert.Equal(1, reader.Groups[g].BlockCount);
            Assert.Equal(1, PagesASectionCounts(reader.ReadInvertedIndexBytes(g)));
        }
    }

    /// <summary>
    /// A sink that does not take the source's section — it was made otherwise, or does not match
    /// its checksum — is given the rows, every one, and no page is moved.
    /// </summary>
    [Fact]
    public void ASectionTheSinkDoesNotTakeLeavesThePagesToTheirRows()
    {
        var writing = new Journal();
        string a = Write("a.seg", Run(0, 300), sink: writing.Factory), b = Write("b.seg", Run(1_000, 300), sink: writing.Factory);

        var journal = new Journal { Takes = false };
        var moved   = Merge("moved.seg", [a, b], sink: journal.Factory);

        Assert.Equal(0, moved.Copied);
        Assert.Empty(journal.Taken);
        Assert.Equal(600, journal.Rows);
        Assert.Equal(2, journal.Asked);
        AssertSameRows(Merge("built.seg", [a, b], copies: false, sink: new Journal().Factory), moved);
    }

    /// <summary>A source written with no index has no section to give: a merge that writes one builds its pages again.</summary>
    [Fact]
    public void ASourceWithNoIndexIsMergedRowByRowIntoAFileThatHasOne()
    {
        string a = Write("a.seg", Run(0, 300)), b = Write("b.seg", Run(1_000, 300));

        var journal = new Journal();
        var moved   = Merge("moved.seg", [a, b], sink: journal.Factory);

        Assert.Equal(0, moved.Copied);
        Assert.Equal(600, journal.Rows);
        Assert.Equal(0, journal.Asked);
    }

    /// <summary>A sink that takes no ready page cannot be given a page it has not seen the rows of: every row goes to it.</summary>
    [Fact]
    public void ASinkThatTakesNoReadyPageIsGivenEveryRow()
    {
        var writing = new Journal();
        string a = Write("a.seg", Run(0, 300), sink: writing.Factory), b = Write("b.seg", Run(1_000, 300), sink: writing.Factory);

        int added = 0;
        var moved = Merge("moved.seg", [a, b], sink: () => new RowSink(() => added++));

        Assert.Equal(0, moved.Copied);
        Assert.Equal(600, added);
        AssertSameRows(Merge("built.seg", [a, b], copies: false), moved);
    }

    // ── What stops a merge ──────────────────────────────────────────────────

    /// <summary>
    /// A moved page is not unpacked, so it is checked against its checksums instead: a byte lost
    /// in a page stops the merge, and the error names the file and the block, as it does where
    /// the rows are built.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADamagedPageStopsTheMerge_AndIsNamed(bool copies)
    {
        string a = Write("a.seg", Run(0, 300)), b = Write("b.seg", Run(1_000, 300));

        // The last byte of b's second page: inside the last stream it holds.
        long frame = BlockOffsets(b)[1];
        int length = BinaryPrimitives.ReadInt32LittleEndian(ReadAt(b, frame + 4, 4));
        byte last  = ReadAt(b, frame + 8 + length - 1, 1)[0];
        Patch(b, frame + 8 + length - 1, [(byte)(last ^ 0x40)]);

        var thrown = Assert.Throws<InvalidDataException>(() => Merge("moved.seg", [a, b], copies: copies));
        Assert.Contains($"Block 1 of {b}", thrown.Message);
    }

    /// <summary>A merge that is cancelled stops before the next page it would have moved.</summary>
    [Fact]
    public void ACancelledMergeMovesNoFurtherPage()
    {
        string a = Write("a.seg", Run(0, 300)), b = Write("b.seg", Run(1_000, 300));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        long copied = SegmentWriter.PagesCopied;
        Assert.ThrowsAny<OperationCanceledException>(() => Merge("moved.seg", [a, b], ct: cts.Token));
        Assert.Equal(copied, SegmentWriter.PagesCopied);
    }

    // ── A source is read when the merge comes to it ─────────────────────────
    //
    // A merge of many files does not hold a page of each. Where a block starts is in its file's
    // block index, so a source waits unread until every row before that has gone, and gives back
    // what it held when its last row is passed. What a merge holds is then a page of each file
    // whose rows lie around the row in hand — and that number, not the number of files, is what
    // the engine plans a merge's memory by (StorageEngine.MergeSourceBytes).

    /// <summary>
    /// Six files one after another are merged with one of them in hand, whether their pages are
    /// moved or every row is built again, and in whatever order the files are named.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void FilesThatFollowOneAnotherAreHeldOneAtATime(bool copies, bool namedBackwards)
    {
        var sources = new string[6];
        for (int s = 0; s < sources.Length; s++) sources[s] = Write($"s{s}.seg", Run(s * 1_000, 330));
        var built = Merge("built.seg", sources, copies: false);
        if (namedBackwards) Array.Reverse(sources);

        var merged = Merge("merged.seg", sources, copies);

        Assert.Equal(1, merged.Held);
        Assert.Equal(6u * 330, merged.Info.EventCount);
        AssertSameRows(built, merged);
        AssertInOrder(merged.Path);
    }

    /// <summary>
    /// Six files, each running into the next and into no other: two are held at a time, the one
    /// that is ending and the one that has begun. A file whose last row has gone is not held
    /// while the third is read.
    /// </summary>
    [Fact]
    public void OfFilesThatRunIntoOneAnotherOnlyThoseStillBeingReadAreHeld()
    {
        // File k has rows from second 200k to 200k + 299: the next begins a hundred seconds
        // before it ends, the one after that a hundred seconds after.
        var sources = new string[6];
        for (int s = 0; s < sources.Length; s++) sources[s] = Write($"s{s}.seg", Run(s * 200, 300, firstTick: s));

        var merged = Merge("merged.seg", sources);

        Assert.Equal(2, merged.Held);
        AssertSameRows(Merge("built.seg", sources, copies: false), merged);
        Assert.Equal(6 * 300, AssertInOrder(merged.Path).Count);
    }

    /// <summary>Files whose rows all lie over one another are all held: there is no row of one that the others' rows are not around.</summary>
    [Fact]
    public void FilesThatAllLieOverOneAnotherAreAllHeld()
    {
        var sources = new string[5];
        for (int s = 0; s < sources.Length; s++) sources[s] = Write($"s{s}.seg", Run(0, 250, firstTick: s));

        var merged = Merge("merged.seg", sources);

        Assert.Equal(5, merged.Held);
        Assert.Equal(0, merged.Copied);
        Assert.Equal(5u * 250, merged.Info.EventCount);
        Assert.Equal(5 * 250, AssertInOrder(merged.Path).Count);
    }

    /// <summary>
    /// A source waits under a key that is only where its block starts, with the smallest id
    /// there is, and that key is what brings it to the top. Its first row may belong further
    /// down: another source has a row at that very tick with a smaller id. Read, the source
    /// goes where the row belongs, and the other's row is handed out first — at a file's first
    /// block, and at a block in the middle of one, against a row in the middle of a page.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASourceReadWhenItsTurnComesGoesWhereItsFirstRowBelongs(bool copies)
    {
        // a and b begin at the same tick, and a, named first, has the larger id there.
        var a = Run(0, 250);
        var b = Run(0, 100);
        // c has a row in the middle of its first page at the tick a's SECOND block begins, and
        // there too a has the larger id.
        var c = Run(50, 250, firstTick: 0);
        Assert.Equal(a[0].Ts, b[0].Ts);
        Assert.Equal(a[PageRows].Ts, c[50].Ts);
        a[0]        = a[0] with { Id = 5_000_000UL };
        a[PageRows] = a[PageRows] with { Id = 5_000_001UL };

        var merged = Merge("merged.seg", [Write("a.seg", a), Write("b.seg", b), Write("c.seg", c)], copies);

        var rows = AssertInOrder(merged.Path);
        Assert.Equal(600, rows.Count);

        // The two rows that were given the large ids are the second at their ticks.
        int first = rows.FindIndex(r => r.Id == 5_000_000UL), second = rows.FindIndex(r => r.Id == 5_000_001UL);
        Assert.Equal(b[0].Id, rows[first - 1].Id);
        Assert.Equal(c[50].Id, rows[second - 1].Id);
    }

    /// <summary>
    /// What a file says of its pages — the largest, by its staged rows, and the widest, by its
    /// chunks — is what a merge of it is planned by, and a file says it of the pages it took as
    /// they were as it does of those it built: here every page of the merged file is a moved
    /// one.
    /// </summary>
    [Fact]
    public void AFileOfMovedPagesSaysWhatItsPagesAre()
    {
        // Whole pages and nothing else: every page of the merged file is one it took.
        string a = Write("a.seg", Run(0, 300)), b = Write("b.seg", Run(1_000, 200));
        var moved = Merge("moved.seg", [a, b]);
        Assert.Equal(5, moved.Copied);
        Assert.Equal([100, 100, 100, 100, 100], PagesOf(moved.Path));

        int largest = 0, widest = 0;
        foreach (string source in (string[])[a, b])
        {
            using var reader = SegmentReader.Open(source, computeUncompressedBytes: true);
            largest = Math.Max(largest, reader.Info.LargestPageStagedBytes);
            widest  = Math.Max(widest, reader.Info.WidestPageChunks);
        }
        Assert.True(largest > 0 && widest > 0);
        Assert.Equal(largest, moved.Info.LargestPageStagedBytes);
        Assert.Equal(widest, moved.Info.WidestPageChunks);

        using var walked = SegmentReader.Open(moved.Path, computeUncompressedBytes: true);
        Assert.Equal(largest, walked.Info.LargestPageStagedBytes);
        Assert.Equal(widest, walked.Info.WidestPageChunks);
    }

    /// <summary>
    /// The cursor of one file, step by step. Before its first block is read it holds nothing and
    /// its key is where the block index says the block starts, with the smallest id there is.
    /// Reading the block makes the key its first row's. At a page's end it stands before the
    /// next block, unread, and keeps what it has for it. After the last row it holds nothing.
    /// </summary>
    [Fact]
    public void ASourceHoldsNothingBeforeItsFirstBlockIsReadAndNothingAfterItsLastRow()
    {
        var rows = Run(0, 250);                       // pages of 100, 100 and 50
        using var cursor = new SegmentEventCursor(
            SegmentReader.Open(Write("a.seg", rows)), new Dictionary<string, string>(Utf8StringComparer.Instance));

        Assert.True(cursor.Start());
        int[] pages = [100, 100, 50];
        int   at    = 0;
        for (int p = 0; p < pages.Length; p++)
        {
            Assert.False(cursor.Opened);
            Assert.Equal(p > 0, cursor.Holds);
            Assert.Equal(rows[at].Ts, cursor.TsTicks);
            Assert.Equal(0UL, cursor.Id);

            cursor.Open();
            for (int r = 0; r < pages[p]; r++, at++)
            {
                Assert.True(cursor.Opened);
                Assert.True(cursor.Holds);
                Assert.Equal(rows[at].Ts, cursor.TsTicks);
                Assert.Equal(rows[at].Id, cursor.Id);
                Assert.Equal(rows[at].Id, cursor.Current.Id);
                Assert.Equal(at + 1 < rows.Count, cursor.Step());
            }
        }
        Assert.Equal(rows.Count, at);
        Assert.False(cursor.Opened);
        Assert.False(cursor.Holds);
        Assert.False(cursor.MoveNext());
    }

    /// <summary>
    /// A block that does not read is found when the merge comes to it, not when the merge is
    /// opened: every row before it has been handed out by then. (The engine treats the two
    /// alike: nothing is published, and the sources stay as they are.)
    /// </summary>
    [Fact]
    public void ABlockThatDoesNotReadIsFoundWhenTheMergeComesToIt()
    {
        string a = Write("a.seg", Run(0, 250)), b = Write("b.seg", Run(1_000, 250));
        long first = BlockOffsets(b)[0];
        Patch(b, first + 8, [0xFF, 0xFF, 0xFF, 0xFF]);           // the page's mark

        using var source = MergingSegmentEventSource.Open([b, a]);
        int read = 0;
        var thrown = Assert.Throws<InvalidDataException>(() =>
        {
            while (source.TryReadNext(out _)) read++;
        });
        Assert.Equal(250, read);
        Assert.Contains("b.seg", thrown.Message);
        Assert.Equal(1, source.MostSourcesHeldAtOnce);
    }

    /// <summary>
    /// A source waits where its block index says its next block starts. An index that puts a
    /// block later than its first row would have that row handed out after rows it belongs
    /// before, so such a file is refused as damaged the moment the block is read.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ABlockThatStartsBeforeItsIndexSaysIsRefused(int block)
    {
        var    rows = Run(0, 250);
        string a    = Write("a.seg", rows), other = Write("o.seg", Run(0, 250, firstTick: 5));

        // One tick later than the block's first row is enough.
        var later = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(later, rows[block * PageRows].Ts + 1);
        Patch(a, BlockIndexOffset(a) + 4 + block * 20 + 8, later);

        using var source = MergingSegmentEventSource.Open([a, other]);
        var thrown = Assert.Throws<InvalidDataException>(() =>
        {
            while (source.TryReadNext(out _)) { }
        });
        Assert.Contains("block index", thrown.Message);
        Assert.Contains("a.seg", thrown.Message);

        // Refused, the block is not read: the cursor still stands before it, and asked again it
        // refuses again — it has not taken the row's time for the time it waited under.
        using (var cursor = new SegmentEventCursor(SegmentReader.Open(a), new Dictionary<string, string>(Utf8StringComparer.Instance)))
        {
            for (int i = 0; i < block * PageRows; i++) Assert.True(cursor.MoveNext());
            Assert.Throws<InvalidDataException>(() => cursor.MoveNext());
            Assert.False(cursor.Opened);
            Assert.Throws<InvalidDataException>(() => cursor.MoveNext());
            Assert.False(cursor.Opened);
        }

        // And one that puts it EARLIER only has the file read sooner than it had to be: merged
        // with the other file, the rows are the same and in the same order.
        string early = Write("e.seg", rows);
        BinaryPrimitives.WriteInt64LittleEndian(later, rows[block * PageRows].Ts - TimeSpan.TicksPerHour);
        Patch(early, BlockIndexOffset(early) + 4 + block * 20 + 8, later);

        var want = AssertInOrder(Merge("want.seg", [Write("whole.seg", rows), other], copies: false).Path);
        var got  = Merge("got.seg", [early, other], copies: false);
        Assert.Equal(500, want.Count);
        Assert.Equal(want, AssertInOrder(got.Path));
        Assert.Equal(2, got.Held);
    }

    /// <summary>
    /// What a file says of its widest page is read from the pages' headers ahead of their
    /// checksums. A torn count is held to what a page may have: taken as it stands it would
    /// price the file out of every merge (65 535 chunks are 128 MB), and it is a merge, reading
    /// the page, that finds the file damaged.
    /// </summary>
    [Fact]
    public void ATornChunkCountIsNotTakenForAPageWiderThanPagesAre()
    {
        string a = Write("a.seg", Run(0, 250));
        int honest;
        using (var reader = SegmentReader.Open(a, computeUncompressedBytes: true)) honest = reader.Info.WidestPageChunks;
        Assert.InRange(honest, 1, 64);

        Patch(a, BlockOffsets(a)[1] + 8 + Columnar.PageFormat.ChunkCountOffset, [0xFF, 0xFF]);

        using (var reader = SegmentReader.Open(a, computeUncompressedBytes: true))
            Assert.Equal(Columnar.PageFormat.MaxChunks, reader.Info.WidestPageChunks);
        Assert.Equal(14 + 2_048, Columnar.PageFormat.MaxChunks);
        Assert.Throws<InvalidDataException>(() => RowsOf(a));
    }

    /// <summary>Where a file's block index begins: a count, then twenty bytes a block (its offset, its first timestamp, its first row's ordinal).</summary>
    private static long BlockIndexOffset(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var br = new BinaryReader(fs);
        fs.Seek(-44, SeekOrigin.End);
        br.ReadInt64(); br.ReadInt64(); br.ReadInt64();
        return br.ReadInt64();
    }

    // ── Fixture ─────────────────────────────────────────────────────────────

    private sealed record Row(
        ulong Id, long Ts, LogLevel Level, ulong TraceHi, ulong TraceLo, ulong Span,
        string Template, string? Service, byte[] Props, byte[] Exception);

    private sealed record Stored(
        ulong Id, long Ts, LogLevel Level, ulong TraceHi, ulong TraceLo, ulong Span,
        string Template, string? Service, string Props, string Exception);

    private static readonly string[] Templates = ["Order {n} placed by {who}", "Order {n} shipped", "Stock of {who} is low"];
    private static readonly string?[] Services = ["Svc.Orders", "Svc.Stock", null];

    /// <summary>
    /// <paramref name="count"/> rows in time order, <paramref name="stepTicks"/> apart (a second
    /// by default, so a file spans several slots of the counts summary), the first at
    /// <paramref name="firstSecond"/> seconds and <paramref name="firstTick"/> ticks past the
    /// origin. Levels, services, templates, trace ids and exceptions vary from row to row.
    /// </summary>
    private List<Row> Run(int firstSecond, int count, long stepTicks = 0, long firstTick = 0)
    {
        if (stepTicks == 0) stepTicks = TimeSpan.TicksPerSecond;
        var rows = new List<Row>(count);
        for (int i = 0; i < count; i++)
        {
            ulong id = _nextId++;
            int   n  = (int)id;

            var buf = new ArrayBufferWriter<byte>(96);
            var w   = new MessagePackWriter(buf);
            w.WriteMapHeader(3);
            w.Write("n");    w.Write(n);
            w.Write("who");  w.Write("user-" + n % 17);
            w.Write("blob"); w.Write(string.Create(24, n, static (span, seed) =>
            {
                var rng = new Random(seed);
                for (int c = 0; c < span.Length; c++) span[c] = (char)('a' + rng.Next(26));
            }));
            w.Flush();

            rows.Add(new Row(
                id, Origin + firstSecond * TimeSpan.TicksPerSecond + firstTick + i * stepTicks,
                n % 7 == 0 ? LogLevel.Warning : n % 31 == 0 ? LogLevel.Debug : LogLevel.Information,
                n % 5 == 0 ? (ulong)n * 0x9E3779B97F4A7C15UL : 0, n % 5 == 0 ? (ulong)n : 0, n % 4 == 0 ? (ulong)n + 7 : 0,
                Templates[n % Templates.Length], Services[n % Services.Length],
                buf.WrittenSpan.ToArray(),
                n % 13 == 0 ? new ExceptionInfo { Type = "System.TimeoutException", Message = "took " + n }.ToBytes() : []));
        }
        return rows;
    }

    private sealed class ListSource(List<Row> rows) : ISegmentEventSource
    {
        private int _at;

        public bool TryReadNext(out SegmentEventRef ev)
        {
            if (_at >= rows.Count) { ev = default; return false; }
            var r = rows[_at++];
            ev = new SegmentEventRef(r.Id, r.Ts, r.Level, r.TraceHi, r.TraceLo, r.Span, r.Template, r.Service, r.Props, r.Exception);
            return true;
        }
    }

    private string Write(string name, List<Row> rows, SegmentCompression packed = SegmentCompression.High,
                         SegmentIndexSinkFactory? sink = null, int pageRows = PageRows)
    {
        string path = Path.Combine(_dir, name);
        using var writer = new SegmentWriter(path, SegmentWriter.DefaultGroupPayloadBudgetBytes, packed)
        {
            PageRows = pageRows, PageBytesCut = SegmentWriter.MaxPageBytes,
        };
        writer.WriteEvents(new ListSource(rows), sink);
        writer.Finalise(new NodeId(0), new SegmentId(_nextId++));
        return path;
    }

    /// <param name="Held">The most sources the merge held a page of at one time.</param>
    private sealed record Merged(string Path, SegmentInfo Info, long Copied, long Stretched, int Held);

    private Merged Merge(string name, string[] sources, bool copies = true, SegmentCompression packed = SegmentCompression.High,
                         SegmentIndexSinkFactory? sink = null, long budget = SegmentWriter.DefaultGroupPayloadBudgetBytes,
                         CancellationToken ct = default, int pageRows = PageRows, int pageBytes = SegmentWriter.MaxPageBytes)
    {
        string path = Path.Combine(_dir, name);
        long copied = SegmentWriter.PagesCopied, stretched = SegmentWriter.PagesStretched;

        using var source = MergingSegmentEventSource.Open(sources);
        using var writer = new SegmentWriter(path, budget, packed)
        {
            PageRows = pageRows, PageBytesCut = pageBytes, CopiesReadyPages = copies,
        };
        writer.WriteEvents(source, sink, ct);
        var info = writer.Finalise(new NodeId(0), new SegmentId(_nextId++));
        return new Merged(path, info, SegmentWriter.PagesCopied - copied, SegmentWriter.PagesStretched - stretched,
                          source.MostSourcesHeldAtOnce);
    }

    private static List<Stored> RowsOf(string path)
    {
        var rows = new List<Stored>();
        using var source = MergingSegmentEventSource.Open([path]);
        while (source.TryReadNext(out var ev))
            rows.Add(new Stored(ev.Id, ev.TimestampUtcTicks, ev.Level, ev.TraceIdHi, ev.TraceIdLo, ev.SpanId,
                                ev.MessageTemplate, ev.ServiceName,
                                Convert.ToHexString(ev.Properties), Convert.ToHexString(ev.ExceptionPayload)));
        return rows;
    }

    /// <summary>Rows of each page of a file, in order.</summary>
    private static int[] PagesOf(string path)
    {
        using var reader = SegmentReader.Open(path);
        var pages = new int[reader.BlockCount];
        for (int i = 0; i < pages.Length; i++)
        {
            uint next = i + 1 < pages.Length ? reader.FirstOrdinalOfBlock(i + 1) : reader.Info.EventCount;
            pages[i] = (int)(next - reader.FirstOrdinalOfBlock(i));
        }
        return pages;
    }

    /// <summary>
    /// The two files hold the same rows in the same order, with every field and payload; their
    /// headers say the same of them; and their counts summaries are the same bytes.
    /// </summary>
    /// <summary>The rows of <paramref name="path"/>, after seeing that each sorts after the one before it by time and then by id.</summary>
    private static List<Stored> AssertInOrder(string path)
    {
        var rows = RowsOf(path);
        for (int i = 1; i < rows.Count; i++)
            Assert.True(rows[i - 1].Ts < rows[i].Ts || (rows[i - 1].Ts == rows[i].Ts && rows[i - 1].Id < rows[i].Id),
                        $"row {i} ({rows[i].Ts}, {rows[i].Id}) comes after ({rows[i - 1].Ts}, {rows[i - 1].Id})");
        return rows;
    }

    private static void AssertSameRows(Merged built, Merged moved)
    {
        var want = RowsOf(built.Path);
        var got  = RowsOf(moved.Path);
        Assert.Equal(want.Count, got.Count);
        for (int i = 0; i < want.Count; i++)
            if (want[i] != got[i]) Assert.Fail($"row {i} differs:\n  built {want[i]}\n  moved {got[i]}");

        Assert.Equal(built.Info.EventCount,        moved.Info.EventCount);
        Assert.Equal(built.Info.MinTimestampTicks, moved.Info.MinTimestampTicks);
        Assert.Equal(built.Info.MaxTimestampTicks, moved.Info.MaxTimestampTicks);
        Assert.Equal(built.Info.MinLevel,          moved.Info.MinLevel);
        Assert.Equal(built.Info.UncompressedBytes, moved.Info.UncompressedBytes);

        var builtCounts = SegmentCountsSummary.Read(built.Path, built.Info);
        var movedCounts = SegmentCountsSummary.Read(moved.Path, moved.Info);
        Assert.NotNull(builtCounts);
        Assert.NotNull(movedCounts);
        Assert.Equal(builtCounts.ToStoreBytes(), movedCounts.ToStoreBytes());
    }

    // A section of the sinks below: a mark, and the pages of its group.
    private const uint SectionMark = 0x4B4E5354;

    private static int PagesASectionCounts(byte[] section)
    {
        Assert.Equal(8, section.Length);
        Assert.Equal(SectionMark, BinaryPrimitives.ReadUInt32LittleEndian(section));
        return BinaryPrimitives.ReadInt32LittleEndian(section.AsSpan(4));
    }

    /// <summary>What the sinks of one writer were given, all its groups together.</summary>
    private sealed class Journal
    {
        public bool Takes = true;
        public int  Rows, Asked;
        public readonly List<(int Pages, int Page)> Taken = [];

        public SegmentIndexSinkFactory Factory => () => new PageSink(this);
    }

    /// <summary>
    /// A sink that takes pages whole, and holds the writer to the order it promises: a page is
    /// taken only when no row waits for the end of its own.
    /// </summary>
    private sealed class PageSink(Journal journal) : ISegmentIndexSink, IReadyPageSink
    {
        private int _waiting, _pages;

        public void Add(uint fileOrdinal, in SegmentEventRef ev)
        {
            _waiting++;
            journal.Rows++;
        }

        public void EndPage()
        {
            if (_waiting == 0) return;
            _waiting = 0;
            _pages++;
        }

        public bool Accepts(ReadOnlySpan<byte> section, int pages)
        {
            journal.Asked++;
            return journal.Takes && section.Length == 8 &&
                   BinaryPrimitives.ReadUInt32LittleEndian(section) == SectionMark &&
                   BinaryPrimitives.ReadInt32LittleEndian(section[4..]) == pages;
        }

        public void AddPage(ReadOnlySpan<byte> section, int pages, int page)
        {
            Assert.Equal(0, _waiting);
            Assert.Equal(pages, BinaryPrimitives.ReadInt32LittleEndian(section[4..]));
            Assert.InRange(page, 0, pages - 1);
            journal.Taken.Add((pages, page));
            _pages++;
        }

        public void WriteSections(Stream destination, out long invertedOffset, out long trigramOffset, out long bloomOffset)
        {
            Assert.Equal(0, _waiting);
            Span<byte> section = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(section, SectionMark);
            BinaryPrimitives.WriteInt32LittleEndian(section[4..], _pages);
            invertedOffset = ISegmentIndexSink.WriteFramed(destination, section);
            trigramOffset  = 0;
            bloomOffset    = 0;
        }

        public void Dispose() { }
    }

    /// <summary>A sink that is given rows and nothing else.</summary>
    private sealed class RowSink(Action onRow) : ISegmentIndexSink
    {
        public void Add(uint fileOrdinal, in SegmentEventRef ev) => onRow();

        public void WriteSections(Stream destination, out long invertedOffset, out long trigramOffset, out long bloomOffset)
        {
            invertedOffset = ISegmentIndexSink.WriteFramed(destination, [1, 2, 3, 4]);
            trigramOffset  = 0;
            bloomOffset    = 0;
        }

        public void Dispose() { }
    }

    /// <summary>Where each block's frame begins, read from the file's own block index.</summary>
    private static long[] BlockOffsets(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var br = new BinaryReader(fs);
        fs.Seek(-44, SeekOrigin.End);                       // the footer: three offsets, then the block index's
        br.ReadInt64(); br.ReadInt64(); br.ReadInt64();
        fs.Seek(br.ReadInt64(), SeekOrigin.Begin);

        var offsets = new long[br.ReadUInt32()];
        for (int i = 0; i < offsets.Length; i++)
        {
            offsets[i] = br.ReadInt64();
            br.ReadInt64();                                 // the block's first timestamp
            br.ReadUInt32();                                // and its first row's ordinal
        }
        return offsets;
    }

    private static byte[] ReadAt(string path, long offset, int count)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        fs.Seek(offset, SeekOrigin.Begin);
        var bytes = new byte[count];
        fs.ReadExactly(bytes);
        return bytes;
    }

    private static void Patch(string path, long offset, ReadOnlySpan<byte> bytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
        fs.Seek(offset, SeekOrigin.Begin);
        fs.Write(bytes);
    }
}
