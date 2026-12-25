using System.Runtime.CompilerServices;
using System.Text;

namespace Ameto.Testing;

/// <summary>
/// WHAT A CALL ALLOCATES, READ IN UP TO FIVE WINDOWS. <see cref="GC.GetAllocatedBytesForCurrentThread"/>,
/// read before and after a call, counts what the call allocated. The exception is a window that a
/// collection's suspension falls into: there this thread's count can move by up to 7.7 KB while the
/// thread allocates nothing at all. A threshold below that, held to one window, fails now and then
/// for no allocation of the call's. This helper measures the call in up to five windows, and what
/// counts is the fewest. Linked into the test projects whose allocation tests use it.
///
/// <para>WHAT WAS MEASURED (the WAL follow-up of #194). The setup:</para>
/// <list type="bullet">
///   <item>.NET 10.0.16, workstation concurrent GC, 20 cores;</item>
///   <item>a probe ran a test's pattern thousands of times;</item>
///   <item>beside it, ten threads allocated, one called <c>GC.Collect</c> every 20–100 ms, and two
///   wrote WALs of their own.</item>
/// </list>
/// <para>What moved the count:</para>
/// <list type="bullet">
///   <item>An append of a 4 MB exception to a WAL allocates nothing, yet its window moved by
///   1 968–3 880 B in 9 of 5 421 windows.</item>
///   <item>A window with no call in it, after the same append, moved by 2 064–3 952 B in 15 of 5 157.
///   It was a wait of 8 ms that allocates nothing.</item>
///   <item>The same empty window after a small allocation of the thread's own (64–127 B) moved by
///   7 384–7 704 B in 514 of 14 196.</item>
/// </list>
/// <para>When it moved:</para>
/// <list type="bullet">
///   <item>Only up: no window of the 538 that moved read less than nothing.</item>
///   <item>Only under a suspension, in the 193 windows that moved in the last three runs. In each, a
///   collection was counted, or the GC's total pause grew with none counted: a background
///   collection's.</item>
///   <item>For a call that allocates nothing, at most once per run of windows: every window of
///   those runs held such a call. Of those 193, 175 were an iteration's first window, 18 its second
///   and none its third. No iteration out of 3 023 had two windows that moved. Of three windows,
///   the fewest read 0 in all 8 258 iterations.</item>
///   <item>For a call that makes a small allocation of its own, in any window, and by up to
///   14 240 B: more than one quantum. Windows of 4 ms with a 64 B allocation in each, beside a
///   collection every 20–100 ms (#196): after a GC.Collect(0) just before each, 854 of 3 000 moved,
///   by 344–8 136 B; with no collection before them, 259 moved, by 7 984–14 240 B. For such a call
///   no window is spared: the fewest of five rests on how rarely a suspension falls into a
///   window.</item>
///   <item>Not by more for more collections (#198). Of the tests' own windows beside one or four
///   threads allocating flat out and a gen0 collection every 5–50 ms, 2 128 had a collection in
///   them, one as many as 1 464. None grew by more than 8 216 B but those that allocated more
///   (arrays rented anew, powers of two in size, or a larger thread snapshot) or had a gen2
///   collection in them, which trims the pools (#200): the index build's own pool of the time
///   kept at each one only as many arrays as were out at once since the one before, and under
///   high memory load the shared array pool drops the arrays it keeps for each thread.</item>
/// </list>
/// <para>Nothing else ran on the thread. One run kept an in-process listener on the runtime's
/// events. It saw no JIT, type load, lock contention, exception or ArrayPool event of the thread
/// within 2 ms of a window that moved.</para>
/// <para>NOT MEASURED, A READING not checked against the runtime's source: the move is the unused
/// rest of the thread's allocation context, an 8 KB quantum. A collection would count that rest as
/// allocated when it takes the context back. That would also explain why a later window does not
/// move again: until the thread allocates, it has nothing left to give back. And why a call that
/// allocates small objects can move in any window, by up to two quanta: its allocation takes a new
/// quantum, so a suspension before the allocation can count the old one and another after it the
/// new. #196 measured what the reading predicts. The windows held an int[200 000], on the large
/// object heap, and nothing small:</para>
/// <list type="bullet">
///   <item>after a GC.Collect(0) just before each, none of 3 000 moved, though 2 122 had a
///   suspension in them;</item>
///   <item>without it, 379 of 3 000 moved;</item>
///   <item>with a 64 B allocation in each window after the collection, 854 of 3 000 moved.</item>
/// </list>
/// <para>A window that can be read only once, FlushSortSplitProbe's cold one, relies on this.</para>
///
/// <para>WHAT IT BROKE. Three readings against a threshold of 1 024 B, none of them the call's:</para>
/// <list type="bullet">
///   <item><c>WriteAheadLogTests</c>, an append of a 4 MB exception: 2 088 B while the append grew
///   the mapping (#190), and 2 104 B with no growth (#194 round 3);</item>
///   <item><c>OtlpMetricPointBudgetTests</c>, the counts of 400 000 points: 7 256 B (#194's Windows
///   CI).</item>
/// </list>
///
/// <para>WHY THE FEWEST HIDES NOTHING THE CALL ALLOCATES. An allocation of the call's own is in
/// every window, and the move only adds to it, so it is in the fewest too. The windows cannot see
/// an allocation made only once: a cache filled on the first call, or a scratch kept for the
/// thread. The call is warmed before the windows for that, and a test that must see such an
/// allocation bounds the warm-up on its own. The windows stop at the first that reads under the
/// threshold. So a call that allocates nothing takes one window, and another only after a window
/// that a collection fell into.</para>
/// </summary>
internal static class AllocationWindows
{
    /// <summary>The most windows one measurement takes.</summary>
    public const int Most = 5;

    /// <summary>
    /// Runs <paramref name="measured"/> in up to <see cref="Most"/> windows. Each window reads this
    /// thread's count of allocated bytes before and after the call. The windows stop after the first
    /// that read fewer than <paramref name="below"/> bytes.
    /// </summary>
    /// <param name="below">The threshold the test holds the call to: a reading under it ends the windows.</param>
    /// <param name="measured">
    /// The call, given the window's number from 0 to 4, for a call that must differ from one window
    /// to the next, such as a WAL entry's timestamp. The delegate is made before the first window, so
    /// a window holds only its call.
    /// </param>
    public static AllocationReadings Measure(long below, Action<int> measured)
    {
        AllocationReadings readings = default;
        for (int window = 0; window < Most; window++)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            measured(window);
            long read = GC.GetAllocatedBytesForCurrentThread() - start;
            readings.Add(read);
            if (read < below)
                break;
        }
        return readings;
    }
}

/// <summary>What the windows of one <see cref="AllocationWindows.Measure"/> read, in order.</summary>
internal struct AllocationReadings
{
    [InlineArray(AllocationWindows.Most)]
    private struct Reads
    {
        private long _first;
    }

    private Reads _reads;

    /// <summary>The windows read: 1 to <see cref="AllocationWindows.Most"/>.</summary>
    public int Count { readonly get; private set; }

    /// <summary>The fewest bytes a window read: what the call allocates, as far as the windows can tell.</summary>
    public readonly long Fewest
    {
        get
        {
            long fewest = long.MaxValue;
            for (int i = 0; i < Count; i++)
                fewest = Math.Min(fewest, _reads[i]);
            return fewest;
        }
    }

    /// <summary>What window <paramref name="window"/> read.</summary>
    public readonly long this[int window] =>
        (uint)window < (uint)Count ? _reads[window] : throw new ArgumentOutOfRangeException(nameof(window));

    internal void Add(long read) => _reads[Count++] = read;

    /// <summary>The readings, for a failure's message: "1,128, 1,128, 1,128, 1,128 and 1,128 B".</summary>
    public override readonly string ToString()
    {
        var text = new StringBuilder();
        for (int i = 0; i < Count; i++)
        {
            if (i > 0)
                text.Append(i == Count - 1 ? " and " : ", ");
            text.Append($"{_reads[i]:N0}");
        }
        return text.Append(" B").ToString();
    }
}
