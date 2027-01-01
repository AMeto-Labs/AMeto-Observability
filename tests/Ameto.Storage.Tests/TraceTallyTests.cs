using Ameto.Tracing;
using Ameto.Tracing.Storage.Segments;

namespace Ameto.Storage.Tests;

/// <summary>How many traces some rows are of (<see cref="TraceTally"/>).</summary>
public sealed class TraceTallyTests
{
    private static long Total(IEnumerable<TraceId> rows)
    {
        using var tally = new TraceTally();
        foreach (var id in rows) tally.Add(id);
        return tally.Total();
    }

    [Fact]
    public void A_trace_is_one_however_many_rows_it_has_and_wherever_they_come()
    {
        Assert.Equal(0, Total([]));

        // Ids that share a half, or have the halves of each other, are of different traces.
        const ulong A = 0x1122334455667788, B = 0x99AABBCCDDEEFF00;
        TraceId[] alike = [new(A, B), new(B, A), new(A, A), new(B, B), new(0, 0), new(0, A), new(A, 0), new(0, B), new(B, 0), new(A, B + 1), new(A + 1, B)];
        Assert.Equal(alike.Length, Total(alike));

        var rng = new Random(5);
        for (int round = 0; round < 50; round++)
        {
            var ids = new TraceId[rng.Next(1, 2000)];
            for (int i = 0; i < ids.Length; i++) ids[i] = new TraceId((ulong)rng.NextInt64(), (ulong)rng.NextInt64());
            var rows = Enumerable.Range(0, ids.Length * 3).Select(_ => ids[rng.Next(ids.Length)]).ToArray();
            Assert.Equal(rows.Distinct().Count(), Total(rows));
        }
    }

    [Fact]
    public void Past_what_it_holds_it_goes_on_counting_and_one_on_both_sides_of_that_is_two()
    {
        static TraceId Id(int i) => new(7, (ulong)i);
        const int Most = TraceTally.Most;
        Assert.Equal(1 << 20, Most * sizeof(ulong));

        Assert.Equal(Most,             Total(Enumerable.Range(0, Most).Select(Id)));
        Assert.Equal(Most + 1,         Total(Enumerable.Range(0, Most + 1).Select(Id)));
        Assert.Equal(3L * Most + 100,  Total(Enumerable.Range(0, 3 * Most + 100).Select(Id)));
        Assert.Equal(Most - 1,         Total(Enumerable.Range(0, Most - 1).Append(0).Select(Id)));               // the last there is room for
        Assert.Equal(Most + 1,         Total(Enumerable.Range(0, Most).Append(Most - 1).Select(Id)));            // the one before it, and room for none
        Assert.Equal(Most + 1,         Total(Enumerable.Range(0, Most).Append(-1).Append(-1).Select(Id)));       // both after that
    }
}
