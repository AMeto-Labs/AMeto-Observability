using System.Buffers.Binary;
using Ameto.Core;
using Ameto.Storage;

namespace Ameto.Query.Tests;

/// <summary>
/// <see cref="SegmentReader.ReadGroupsAsync"/>: a segment read one index group at a time, each
/// group by the answer its plan gives when the read gets there — none of it, all of it, or some
/// of its pages.
///
/// <para>The query's scan reads every prefiltered segment this way, so what is pinned here is
/// what a query's rows rest on: walking the groups is walking the file (the same rows, in the
/// same order, as <see cref="SegmentReader.ReadEventsAsync"/> gives), each group gets its own
/// answer and no other's, and a group is asked about only when the read reaches it. Over the
/// multi-group segment the other suites of this fixture assert on, with plans written by hand:
/// the narrowing that produces a real one is <c>PageNarrowedAnswersTests</c>'.</para>
/// </summary>
public sealed class SegmentGroupReadTests : IAsyncLifetime
{
    private const int Events = QuerySegmentFixtures.GroupedEvents;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-groupread-" + Guid.NewGuid().ToString("N"));
    private StorageEngine _engine  = null!;
    private QueryExecutor _query   = null!;
    private string        _segPath = null!;
    private long          _baseTicks;

    public async Task InitializeAsync() =>
        (_engine, _query, _segPath, _baseTicks) = await QuerySegmentFixtures.GroupedSegmentAsync(_dir);

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        QuerySegmentFixtures.DeleteDataDirectory(_dir);
    }

    /// <summary>A plan given as a function, which notes the groups it was asked about, in order.</summary>
    private sealed class Plan(Func<int, GroupRead> read) : ISegmentGroupPlan
    {
        public List<int> Asked { get; } = [];

        public GroupRead Read(int group)
        {
            Asked.Add(group);
            return read(group);
        }
    }

    /// <summary>The fixture writes event <c>i</c> at second <c>i</c>, so its file ordinal is <c>i</c>.</summary>
    private static int OrdinalOf(LogEvent ev) =>
        int.Parse(QuerySegmentFixtures.OrderIdOf(ev).AsSpan("order-".Length), System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<List<int>> ReadAsync(IAsyncEnumerable<LogEvent> events)
    {
        var ordinals = new List<int>();
        await foreach (var ev in events) ordinals.Add(OrdinalOf(ev));
        return ordinals;
    }

    // ── Walking the groups is walking the file ───────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryGroupReadWhole_IsTheFile_InItsOrder(bool reversed)
    {
        using var reader = SegmentReader.Open(_segPath);
        int groups = reader.Groups.Length;
        Assert.True(groups >= 4, $"fixture produced {groups} group(s)");
        Assert.True(reader.GroupsCoverBlocks);

        var plan   = new Plan(static _ => GroupRead.Whole);
        var byPlan = await ReadAsync(reader.ReadGroupsAsync(plan, null, null, reversed));
        var byFile = await ReadAsync(reader.ReadEventsAsync(null, null, reversed));

        Assert.Equal(Events, byFile.Count);
        Assert.Equal(byFile, byPlan);
        Assert.Equal(reversed ? Enumerable.Range(0, groups).Reverse() : Enumerable.Range(0, groups), plan.Asked);
    }

    /// <summary>
    /// Three kinds of group in one read, in turn: skipped, whole, and read by every other of its
    /// pages. Each group reads what its own answer says, and the rows come out in file order, or
    /// its reverse.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachGroupReadsWhatItsOwnAnswerSays(bool reversed)
    {
        using var reader = SegmentReader.Open(_segPath);
        var groups = reader.Groups.ToArray();

        // Bit i of a group's set is its i-th page: the even ones.
        ulong[] EvenPages(int g)
        {
            var bits = new ulong[(groups[g].BlockCount + 63) >> 6];
            for (int b = 0; b < groups[g].BlockCount; b += 2) bits[b >> 6] |= 1UL << (b & 63);
            return bits;
        }

        var owed = new List<int>();
        var plan = new Plan(g => (g % 3) switch
        {
            0 => GroupRead.Skip,
            1 => GroupRead.Whole,
            _ => GroupRead.OnlyPages(EvenPages(g)),
        });
        bool paged = false;
        for (int g = 0; g < groups.Length; g++)
        {
            int first = (int)groups[g].FirstOrdinal, count = (int)groups[g].EventCount;
            if (g % 3 == 1) owed.AddRange(Enumerable.Range(first, count));
            if (g % 3 != 2) continue;

            for (int b = 0; b < groups[g].BlockCount; b += 2)
            {
                int block = groups[g].FirstBlock + b;
                int from  = (int)reader.FirstOrdinalOfBlock(block);
                int to    = block + 1 < reader.BlockCount ? (int)reader.FirstOrdinalOfBlock(block + 1) : Events;
                owed.AddRange(Enumerable.Range(from, to - from));
            }
            paged |= groups[g].BlockCount > 1;
        }
        Assert.True(paged, "no group read by its pages has more than one: the set names all of it");
        if (reversed) owed.Reverse();

        Assert.Equal(owed, await ReadAsync(reader.ReadGroupsAsync(plan, null, null, reversed)));
    }

    /// <summary>The window is the reader's to apply, group by group, as it is block by block.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWindowCutsTheSameRows_WhicheverWayTheFileIsWalked(bool reversed)
    {
        using var reader = SegmentReader.Open(_segPath);
        var from = new DateTimeOffset(_baseTicks + 1_234 * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        var to   = new DateTimeOffset(_baseTicks + 4_321 * TimeSpan.TicksPerSecond, TimeSpan.Zero);

        var byPlan = await ReadAsync(reader.ReadGroupsAsync(new Plan(static _ => GroupRead.Whole), from, to, reversed));
        var byFile = await ReadAsync(reader.ReadEventsAsync(from, to, reversed));

        Assert.Equal(4_321 - 1_234 + 1, byFile.Count);
        Assert.Equal(byFile, byPlan);
    }

    // ── A group is asked about when the read reaches it ──────────────────────

    /// <summary>
    /// The reason the plan is an interface and not a list: a read that stops early has asked
    /// only about the groups it got to. One row off the newest end asks about the last group;
    /// one off the oldest, about the first — and a group the plan skips is passed on the way
    /// to the next, having been asked.
    /// </summary>
    [Fact]
    public async Task AReadThatStopsEarly_HasAskedOnlyAboutTheGroupsItReached()
    {
        using var reader = SegmentReader.Open(_segPath);
        int last = reader.Groups.Length - 1;

        var newest = new Plan(static _ => GroupRead.Whole);
        Assert.Equal(Events - 1, await FirstAsync(reader.ReadGroupsAsync(newest, null, null, reversed: true)));
        Assert.Equal([last], newest.Asked);

        var oldest = new Plan(static _ => GroupRead.Whole);
        Assert.Equal(0, await FirstAsync(reader.ReadGroupsAsync(oldest, null, null)));
        Assert.Equal([0], oldest.Asked);

        // The last two groups skipped: the first row comes from the third from the end.
        var skipping = new Plan(g => g >= last - 1 ? GroupRead.Skip : GroupRead.Whole);
        int firstRow = await FirstAsync(reader.ReadGroupsAsync(skipping, null, null, reversed: true));
        Assert.Equal((int)(reader.Groups[last - 1].FirstOrdinal - 1), firstRow);
        Assert.Equal([last, last - 1, last - 2], skipping.Asked);

        static async Task<int> FirstAsync(IAsyncEnumerable<LogEvent> events)
        {
            await foreach (var ev in events) return OrdinalOf(ev);
            throw new InvalidOperationException("the read returned no row");
        }
    }

    // ── No page named ────────────────────────────────────────────────

    /// <summary>
    /// A group read by its pages whose set names none reads nothing — it does not fall back to
    /// "no set, so all of it".
    /// </summary>
    [Fact]
    public async Task AGroupNoPageOfWhichIsNamed_ReadsNothing()
    {
        using var reader = SegmentReader.Open(_segPath);

        Assert.Empty(await ReadAsync(reader.ReadGroupsAsync(new Plan(static _ => GroupRead.OnlyPages(default)), null, null)));
        Assert.Empty(await ReadAsync(reader.ReadGroupsAsync(new Plan(static _ => GroupRead.Skip), null, null)));
        Assert.True(default(GroupRead).IsSkip);
    }

    // ── The premise ──────────────────────────────────────────────────────────

    /// <summary>
    /// Walking the groups reads the file only where the groups ARE the file: consecutive, from
    /// the first block to the last. The writer lays every file out that way; a directory that
    /// leaves a block out, counts one twice or runs past the end is not read by its groups.
    /// </summary>
    [Fact]
    public void GroupsCoverTheBlocks_OnlyWhenTheyRunFromTheFirstToTheLast_WithoutAGapOrAnOverlap()
    {
        static SegmentIndexGroup G(int firstBlock, int blocks) => new(firstBlock, blocks, 0, 0, 0, 0, 0, 0, 0);

        Assert.True(SegmentReader.CoverBlocks([G(0, 3), G(3, 1), G(4, 6)], 10));
        Assert.True(SegmentReader.CoverBlocks([G(0, 10)], 10));
        Assert.True(SegmentReader.CoverBlocks([G(0, 0)], 0));                    // an empty segment's one entry
        Assert.True(SegmentReader.CoverBlocks([], 0));

        Assert.False(SegmentReader.CoverBlocks([], 10));                         // blocks no group owns
        Assert.False(SegmentReader.CoverBlocks([G(0, 3), G(4, 6)], 10));         // a gap
        Assert.False(SegmentReader.CoverBlocks([G(0, 3), G(2, 8)], 10));         // an overlap
        Assert.False(SegmentReader.CoverBlocks([G(1, 9)], 10));                  // does not start at the first
        Assert.False(SegmentReader.CoverBlocks([G(0, 3), G(3, 6)], 10));         // stops short
        Assert.False(SegmentReader.CoverBlocks([G(0, 3), G(3, 8)], 10));         // runs past the end
        Assert.False(SegmentReader.CoverBlocks([G(0, -1), G(-1, 11)], 10));      // a torn count
    }

    /// <summary>
    /// And a query asks nothing of the index of a file whose groups are not the file. The last
    /// group's entry is cut off the directory here, and the row asked for lies in that group's
    /// blocks: every group that is left rules the value out, each rightly of its own rows, and
    /// a query that took their word for the file would pass it over with the row in it.
    /// </summary>
    [Fact]
    public async Task AFileWhoseDirectoryLeavesBlocksOut_IsReadByItsBlocks()
    {
        string filter = $"OrderId = 'order-{Events - 1}'";
        Assert.Equal([Events - 1], (await QuerySegmentFixtures.RunAsync(_query, filter, int.MaxValue)).ConvertAll(OrdinalOf));

        int groups;
        using (var whole = SegmentReader.Open(_segPath))
        {
            groups = whole.Groups.Length;
            Assert.True(groups >= 4, $"fixture produced {groups} group(s)");
            Assert.True(whole.GroupsCoverBlocks);
        }

        CutTheLastGroupOffTheDirectory(_segPath, groups);

        using (var cut = SegmentReader.Open(_segPath))
        {
            Assert.Equal(groups - 1, cut.Groups.Length);
            Assert.False(cut.GroupsCoverBlocks);
        }

        Assert.Equal([Events - 1], (await QuerySegmentFixtures.RunAsync(_query, filter, int.MaxValue)).ConvertAll(OrdinalOf));
    }

    /// <summary>
    /// Writes one less into the directory's count. The footer's first slot says where the
    /// directory lies (the footer is 44 bytes), and the directory begins with its count.
    /// </summary>
    private static void CutTheLastGroupOffTheDirectory(string path, int groups)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        Span<byte> word = stackalloc byte[8];
        file.Position = file.Length - 44;
        file.ReadExactly(word);
        long directory = BinaryPrimitives.ReadInt64LittleEndian(word);

        file.Position = directory;
        file.ReadExactly(word[..4]);
        Assert.Equal(groups, BinaryPrimitives.ReadInt32LittleEndian(word));

        BinaryPrimitives.WriteInt32LittleEndian(word, groups - 1);
        file.Position = directory;
        file.Write(word[..4]);
    }
}
