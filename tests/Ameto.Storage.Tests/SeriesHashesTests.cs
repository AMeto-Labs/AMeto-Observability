using Ameto.Metrics.Storage;

namespace Ameto.Storage.Tests;

/// <summary>The set the metric catalog counts its series with (<see cref="SeriesHashes"/>).</summary>
public sealed class SeriesHashesTests
{
    [Fact]
    public void It_holds_what_a_hash_set_holds()
    {
        var random = new Random(7);
        var model  = new HashSet<int>();
        var set    = new SeriesHashes();
        Assert.False(set.Contains(0));
        Assert.False(set.Contains(5));
        for (int i = 0; i < 20_000; i++)
        {
            // Small ones repeat and run side by side, large ones differ in their high bits alone: both pile up in a careless table.
            int hash = random.Next(4) switch { 0 => random.Next(-50, 50), 1 => i, 2 => random.Next(4_000) << 20, _ => random.Next(int.MinValue, int.MaxValue) };
            Assert.Equal(model.Contains(hash), set.Contains(hash));
            Assert.Equal(model.Add(hash), set.Add(hash, int.MaxValue));
            Assert.True(set.Contains(hash));
            Assert.Equal(model.Count, set.Count);
        }
        Assert.Contains(0, model);
        Assert.All(model, hash => Assert.True(set.Contains(hash)));
    }

    [Fact]
    public void It_takes_no_more_than_it_is_told_to()
    {
        var set = new SeriesHashes();
        for (int i = 1; i <= 10; i++) Assert.Equal(i <= 6, set.Add(i, most: 6));
        Assert.Equal(6, set.Count);
        Assert.False(set.Contains(7));
        Assert.False(set.Add(0, most: 6));
    }

    [Fact]
    public void Threads_that_add_the_same_hashes_count_each_once()
    {
        var set = new SeriesHashes();
        int added = 0;
        Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, worker =>
        {
            for (int i = 0; i < 30_000; i++)
            {
                int hash = (i * 7 + worker) % 20_000 * 65_537;
                if (!set.Contains(hash) && set.Add(hash, int.MaxValue)) Interlocked.Increment(ref added);
                Assert.True(set.Contains(hash));
            }
        });
        Assert.Equal(20_000, added);
        Assert.Equal(20_000, set.Count);
    }

    /// <summary>What it is for: 65 bytes a series in the dictionary it replaced, here less than eleven however many there are.</summary>
    [Fact]
    public void A_series_takes_a_few_bytes()
    {
        const int Series = 100_000;
        long least = long.MaxValue;
        for (int run = 0; run < 5; run++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var set = new SeriesHashes();
            for (int i = 1; i <= Series; i++) set.Add(i * 31, int.MaxValue);
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Equal(Series, set.Count);
        }
        // All the tables it went through on the way, each half the next: twice the last one at most.
        Assert.InRange(least, 4L * Series, 24L * Series);
    }
}
