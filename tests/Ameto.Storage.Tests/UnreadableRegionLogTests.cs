using Ameto.Tracing.Storage;

namespace Ameto.Storage.Tests;

/// <summary>What is remembered of the times of files that cannot be read.</summary>
public class UnreadableRegionLogTests
{
    [Fact]
    public void A_claim_only_ever_grows_and_goes_by_its_path()
    {
        var log = new UnreadableRegionLog();
        Assert.False(log.Overlaps(long.MinValue, long.MaxValue));

        log.Record("a", 100, 200);
        log.Record("b", 500, 400);                              // reversed: ordered, not dropped
        log.Record("c", 1_000, 1_100);
        log.Record("a", 150, 160);                              // a narrower second claim for the same file
        Assert.Equal(3, log.Count);

        Assert.True(log.Overlaps(100, 100));                    // bounds inclusive, at both ends
        Assert.True(log.Overlaps(200, 300));
        Assert.True(log.Overlaps(195, 205));                    // still the first claim's upper end
        Assert.False(log.Overlaps(201, 399));                   // the gap
        Assert.True(log.Overlaps(450, 450));
        Assert.False(log.Overlaps(501, 999));
        Assert.True(log.Overlaps(0, long.MaxValue));
        Assert.False(log.Overlaps(1_101, long.MaxValue));

        log.Record("d", 180, 450);                              // joins a and b into one range
        Assert.True(log.Overlaps(300, 300));
        var before = log.Capture();
        log.Remove("d");
        Assert.False(log.Overlaps(300, 300));                   // that file's alone
        Assert.True(log.Overlaps(450, 450));
        Assert.True(before.Overlaps(300, 300));                 // who asks of a moment gets the answer of that moment
        Assert.Equal(3, log.Count);
        foreach (string path in new[] { "a", "b", "c" }) log.Remove(path);
        Assert.False(log.Overlaps(long.MinValue, long.MaxValue));
    }

    [Theory]
    [InlineData(0, 99, null)]
    [InlineData(0, 100, 100L)]
    [InlineData(0, 150, 150L)]                                  // it reaches past the window
    [InlineData(0, 300, 200L)]
    [InlineData(0, 450, 450L)]                                  // the highest of two
    [InlineData(0, 2_000, 500L)]
    [InlineData(250, 390, null)]                                // between them
    [InlineData(200, 390, 200L)]
    [InlineData(501, 2_000, null)]
    public void The_highest_loss_of_a_window_ends_in_it(long from, long to, long? expected)
    {
        var log = new UnreadableRegionLog();
        log.Record("a", 100, 200);
        log.Record("b", 400, 500);
        Assert.Equal(expected, log.HighestOverlap(from, to));
    }

    /// <summary>Every change makes the ranges anew that are asked. A batch does so once, when it ends, and what it recorded is not seen until then.</summary>
    [Fact]
    public void A_batch_is_one_change()
    {
        var log   = new UnreadableRegionLog();
        int start = log.PublishesForTest;
        using (log.Batch())
        {
            log.Record("a", 100, 200);
            log.Record("b", 300, 400);
            using (log.Batch()) log.Record("c", 500, 600);      // nested: the outer one decides
            Assert.Equal(start, log.PublishesForTest);
            Assert.False(log.Overlaps(0, long.MaxValue));
            Assert.Equal(3, log.Count);
        }
        Assert.Equal(start + 1, log.PublishesForTest);
        Assert.True(log.Overlaps(150, 150));
        Assert.True(log.Overlaps(550, 550));

        using (log.Batch()) { }                                 // nothing changed: nothing is made anew
        log.Remove("nobody's");
        Assert.Equal(start + 1, log.PublishesForTest);
    }
}
