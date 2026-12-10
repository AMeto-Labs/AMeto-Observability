using Ameto.Testing;

namespace Ameto.Storage.Tests;

/// <summary>
/// THE WINDOWS, HELD TO WHAT THEY PROMISE (<see cref="AllocationWindows"/>). Two ways to break the
/// helper would go unnoticed by the allocation tests that use it:
/// <list type="bullet">
///   <item>One that read a single window would pass all of them, until a collection fell into that
///   window again.</item>
///   <item>One that answered with a reading the call cannot be held to would pass a call that
///   allocates.</item>
/// </list>
/// <para>So these tests fix the promises:</para>
/// <list type="bullet">
///   <item>A window that read more than the call allocates is not the answer while another window
///   reads less.</item>
///   <item>A call that allocates in every window is read in all five, and what it allocates is the
///   answer.</item>
///   <item>A call that allocates nothing ends the windows early.</item>
/// </list>
/// <para>A collection's move only adds to a reading, so none of these can fail by one.</para>
/// </summary>
public sealed class AllocationWindowsTests
{
    /// <summary>Kept so that no allocation of these tests can be elided or put on the stack.</summary>
    private static byte[]? s_kept;

    [Fact]
    public void A_window_that_read_more_than_the_call_allocates_is_not_the_answer()
    {
        // The first window reads 8 KB, as a window a collection fell into does; the call allocates nothing after it.
        var read = AllocationWindows.Measure(below: 1024, window => { if (window == 0) s_kept = new byte[8 * 1024]; });

        Assert.True(read.Count >= 2, $"the first window was the answer: {read}");
        Assert.True(read[0] >= 8 * 1024, $"the first window did not count the 8 KB: {read}");
        Assert.True(read.Fewest < 1024, $"the fewest was not the answer: {read}");
    }

    [Fact]
    public void A_call_that_allocates_in_every_window_is_read_in_all_five_and_its_allocation_is_the_answer()
    {
        var read = AllocationWindows.Measure(below: 1024, _ => s_kept = new byte[2 * 1024]);

        Assert.Equal(AllocationWindows.Most, read.Count);
        Assert.True(read.Fewest >= 2 * 1024, $"the 2 KB of every window was not the answer: {read}");
    }

    [Fact]
    public void A_call_that_allocates_nothing_ends_the_windows_early()
    {
        var read = AllocationWindows.Measure(below: 1024, static _ => { });

        Assert.Equal(0, read.Fewest);
        Assert.True(read.Count < AllocationWindows.Most, $"a call that allocates nothing took every window: {read}");
    }
}
