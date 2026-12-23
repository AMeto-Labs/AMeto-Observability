using Ameto.Indexing;
using Xunit;

namespace Ameto.Indexing.Tests;

/// <summary>
/// The entries of a page are kept in a table where zero marks an empty slot, so an entry whose
/// hash IS zero is kept apart, by a flag. One hash in 2^64 takes that road, and nothing a test
/// writes into a row reaches it — so it is asked here of the table itself: a zero is held, counted
/// once, bounded and written into the filter like any other entry. A filter that left it out
/// would deny a row its page has.
/// </summary>
public sealed class PageIndexEntriesTests
{
    private const ulong A = 0x9E37_79B9_7F4A_7C15, B = 0xC2B2_AE3D_27D4_EB4F;
    private const int Probes = 8;

    [Fact]
    public void AHashThatIsZeroIsHeldCountedOnceAndWritten()
    {
        var set = new PageIndexBuilder.Set64(16);
        try
        {
            set.Add(0);
            set.Add(0);
            Assert.Equal(1, set.Count);

            // Alone in its filter: what the filter holds is the zero and nothing else.
            byte[] bits = new byte[PageIndexFormat.FilterBytes(set.Count, 64)];
            Assert.False(PageIndexFormat.MayHold(bits, 0, Probes));
            set.WriteTo(bits, Probes);
            Assert.True(PageIndexFormat.MayHold(bits, 0, Probes));

            set.Add(A);
            Assert.Equal(2, set.Count);
            var held = new ulong[2];
            set.CopyTo(held);
            Array.Sort(held);
            Assert.Equal([0UL, A], held);

            // And it goes with the rest when the page ends.
            set.Clear();
            Assert.Equal(0, set.Count);
            bits.AsSpan().Clear();
            set.WriteTo(bits, Probes);
            Assert.All(bits, b => Assert.Equal(0, b));
        }
        finally { set.Release(); }
    }

    [Fact]
    public void AZeroHashCountsTowardsTheBound_AndIsNotRefusedOnceItIsHeld()
    {
        var set = new PageIndexBuilder.Set64(16);
        try
        {
            Assert.True(set.TryAdd(A, 2));
            Assert.True(set.TryAdd(0, 2));
            Assert.Equal(2, set.Count);
            Assert.False(set.TryAdd(B, 2));   // the zero took the second place
            Assert.True(set.TryAdd(0, 2));    // held already: nothing to refuse
            Assert.True(set.TryAdd(A, 2));
            Assert.Equal(2, set.Count);

            set.Clear();
            Assert.True(set.TryAdd(A, 2));
            Assert.True(set.TryAdd(B, 2));
            Assert.False(set.TryAdd(0, 2));   // no room for it, and the set is as it was
            Assert.Equal(2, set.Count);
            var held = new ulong[2];
            set.CopyTo(held);
            Array.Sort(held);
            Assert.Equal([A, B], held);
        }
        finally { set.Release(); }
    }

    /// <summary>
    /// Past the bound the entries are no longer kept and the filter is made at once. A zero kept
    /// before that is carried into it; a zero that comes after is set in it as it comes. Either
    /// way the filter is, bit for bit, the one the three hashes make.
    /// </summary>
    [Theory]
    [InlineData(0UL, A, B)]   // kept, then carried over
    [InlineData(A, 0UL, B)]
    [InlineData(A, B, 0UL)]   // the entry past the bound
    public void AZeroHashIsInTheFilterOfAnOverfullPage(ulong first, ulong second, ulong third)
    {
        const int Most = 2, Bits = 64;
        var entries = new PageIndexBuilder.Entries(16);
        try
        {
            entries.Add(first, Most, Bits, Probes);
            entries.Add(second, Most, Bits, Probes);
            Assert.False(entries.Overfull);
            entries.Add(third, Most, Bits, Probes);
            Assert.True(entries.Overfull);

            int bytes = entries.FilterBytes(Bits);
            Assert.Equal(PageIndexFormat.FilterBytes(Most, Bits), bytes);
            byte[] bits = new byte[bytes], owed = new byte[bytes];
            entries.WriteTo(bits, Probes);
            foreach (ulong hash in (ulong[])[0, A, B]) PageIndexFormat.Set(owed, hash, Probes);
            Assert.Equal(owed, bits);
            Assert.True(PageIndexFormat.MayHold(bits, 0, Probes));
        }
        finally { entries.Release(); }
    }
}
