using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;

namespace Ameto.Indexing.Tests;

/// <summary>
/// <see cref="PageIndexChecks"/>: a page index section is read through once, and the queries of
/// the next while take it on that word — for those very bytes, of that group, of that file.
/// </summary>
public sealed class PageIndexChecksTests
{
    /// <summary>A clock that stands until it is moved; its timestamps are ticks.</summary>
    private sealed class Clock : TimeProvider
    {
        private long _now = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public void Advance(TimeSpan by) => _now += by.Ticks;
    }

    private static IndexGroupFingerprint Bytes(long written = 100, uint blockIndexCrc = 7, long fileBytes = 4096) =>
        new(SegmentId: 3, Node: new NodeId(0), FileBytes: fileBytes,
            Group: new SegmentIndexGroup(0, 4, 0, 16_000, 10, 20, 2048, 0, 0),
            LastWriteTicks: written, BlockIndexCrc: blockIndexCrc);

    [Fact]
    public void Nothing_is_sound_until_it_was_found_so()
    {
        var checks = new PageIndexChecks(new Clock());
        var bytes  = Bytes();
        Assert.False(checks.IsSound("a.seg", 0, in bytes));

        checks.FoundSound("a.seg", 0, in bytes);
        Assert.True(checks.IsSound("a.seg", 0, in bytes));
        Assert.True(checks.IsSound("a.seg", 0, in bytes));
    }

    [Fact]
    public void A_proof_is_of_one_group_of_one_file()
    {
        var checks = new PageIndexChecks(new Clock());
        var bytes  = Bytes();
        checks.FoundSound("a.seg", 1, in bytes);

        Assert.False(checks.IsSound("a.seg", 0, in bytes));
        Assert.False(checks.IsSound("a.seg", 2, in bytes));
        Assert.False(checks.IsSound("b.seg", 1, in bytes));
        Assert.True(checks.IsSound("a.seg", 1, in bytes));
    }

    /// <summary>A file replaced under its name is another file: by its time, its length or how its blocks lie.</summary>
    [Fact]
    public void Other_bytes_under_the_same_name_are_not_the_ones_proved()
    {
        var checks = new PageIndexChecks(new Clock());
        var bytes  = Bytes();
        checks.FoundSound("a.seg", 0, in bytes);

        var later = Bytes(written: 101);
        var laid  = Bytes(blockIndexCrc: 8);
        var longer = Bytes(fileBytes: 4097);
        Assert.False(checks.IsSound("a.seg", 0, in later));
        Assert.False(checks.IsSound("a.seg", 0, in laid));
        Assert.False(checks.IsSound("a.seg", 0, in longer));

        // Asking of other bytes forgot nothing; proving them replaces what was proved.
        Assert.True(checks.IsSound("a.seg", 0, in bytes));
        checks.FoundSound("a.seg", 0, in later);
        Assert.True(checks.IsSound("a.seg", 0, in later));
        Assert.False(checks.IsSound("a.seg", 0, in bytes));
    }

    [Fact]
    public void A_proof_is_believed_for_a_while_and_then_made_again()
    {
        var clock  = new Clock();
        var checks = new PageIndexChecks(clock);
        var bytes  = Bytes();
        checks.FoundSound("a.seg", 0, in bytes);

        clock.Advance(PageIndexChecks.Holds - TimeSpan.FromTicks(1));
        Assert.True(checks.IsSound("a.seg", 0, in bytes));

        // Being asked does not renew it: it is as old as the pass that made it.
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.False(checks.IsSound("a.seg", 0, in bytes));
        clock.Advance(TimeSpan.FromHours(3));
        Assert.False(checks.IsSound("a.seg", 0, in bytes));

        checks.FoundSound("a.seg", 0, in bytes);
        Assert.True(checks.IsSound("a.seg", 0, in bytes));
        clock.Advance(PageIndexChecks.Holds);
        Assert.False(checks.IsSound("a.seg", 0, in bytes));
    }

    /// <summary>The table does not grow with the files that came and went: full, it is emptied, and every group proves once more.</summary>
    [Fact]
    public void A_full_table_is_emptied_and_proves_again()
    {
        var checks = new PageIndexChecks(new Clock());
        var bytes  = Bytes();
        for (int i = 0; i < PageIndexChecks.MaxEntries; i++) checks.FoundSound("gone-" + i, 0, in bytes);
        Assert.True(checks.IsSound("gone-0", 0, in bytes));
        Assert.True(checks.IsSound("gone-" + (PageIndexChecks.MaxEntries - 1), 0, in bytes));

        // The next proof, of a group the table knows or of a new one, empties it first.
        checks.FoundSound("gone-0", 0, in bytes);
        Assert.False(checks.IsSound("gone-7", 0, in bytes));
        Assert.True(checks.IsSound("gone-0", 0, in bytes));
    }

    /// <summary>
    /// What is counted: a word taken, by this table; a checksum computed, by the section that
    /// computes it — whoever asks, a remembered proof or none.
    /// </summary>
    [Fact]
    public void A_word_taken_and_a_checksum_computed_are_counted_apart()
    {
        var checks = new PageIndexChecks(new Clock());
        var bytes  = Bytes();
        long computed = PageIndexChecks.Computed, remembered = PageIndexChecks.Remembered;

        Assert.False(checks.IsSound("a.seg", 0, in bytes));
        checks.FoundSound("a.seg", 0, in bytes);
        Assert.Equal((0L, 0L), (PageIndexChecks.Computed - computed, PageIndexChecks.Remembered - remembered));

        Assert.True(checks.IsSound("a.seg", 0, in bytes));
        Assert.True(checks.IsSound("a.seg", 0, in bytes));
        Assert.Equal((0L, 2L), (PageIndexChecks.Computed - computed, PageIndexChecks.Remembered - remembered));

        // A section of no page and no bucket: opened with its checksum, without it, and asked.
        using var builder = new PageIndexBuilder();
        byte[] section = builder.Serialise();
        Assert.True(PageIndexSection.TryOpen(section, 0, out _));
        Assert.Equal(1, PageIndexChecks.Computed - computed);
        Assert.True(PageIndexSection.TryOpen(section, 0, out var opened, checksum: false));
        Assert.Equal(1, PageIndexChecks.Computed - computed);
        Assert.True(opened.ChecksumHolds());
        Assert.Equal((2L, 2L), (PageIndexChecks.Computed - computed, PageIndexChecks.Remembered - remembered));
    }
}
