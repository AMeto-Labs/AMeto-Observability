using System.Numerics;
using Ameto.Tracing.TraceQL;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>Whole numbers from one to another, both among them, or all the others.</summary>
internal readonly record struct Interval(long From, long To, bool Outside = false)
{
    public static readonly Interval Everything = new(long.MinValue, long.MaxValue);

    /// <summary>The numbers <paramref name="op"/> is true of when it compares them with <paramref name="value"/>.</summary>
    public static Interval Of(TraceQLOp op, long value) => op switch
    {
        TraceQLOp.Eq  => new(value, value),
        TraceQLOp.Neq => new(value, value, Outside: true),
        TraceQLOp.Lt  => new Interval(value, long.MaxValue).Others,
        TraceQLOp.Lte => new(long.MinValue, value),
        TraceQLOp.Gt  => new Interval(long.MinValue, value).Others,
        TraceQLOp.Gte => new(value, long.MaxValue),
        _             => Everything.Others,
    };

    public Interval Others => this with { Outside = !Outside };

    /// <summary>Whether they are one number, <see cref="From"/>.</summary>
    public bool IsOne => !Outside && From == To;

    /// <summary>Whether one of them may lie in <paramref name="range"/>, which has a number at either of its ends.</summary>
    public bool Meets(TimeRange range) =>
        !range.IsEmpty && (Outside ? range.From < From || range.To > To : range.Overlaps(From, To));
}

/// <summary>A set of the rows of a page, a bit a row: 64 of them a word, the first row the lowest bit.</summary>
internal static class RowBits
{
    public static int Words(int rows) => (rows + 63) >> 6;

    public static void SetAll(Span<ulong> set, int rows)
    {
        set.Fill(ulong.MaxValue);
        if ((rows & 63) != 0) set[^1] = (1UL << (rows & 63)) - 1;
    }

    public static bool IsEmpty(ReadOnlySpan<ulong> set) => !set.ContainsAnyExcept(0UL);

    public static int Count(ReadOnlySpan<ulong> set)
    {
        int count = 0;
        foreach (ulong word in set) count += BitOperations.PopCount(word);
        return count;
    }

    /// <summary>Takes out of <paramref name="set"/> every row whose value is not one of <paramref name="wanted"/>.</summary>
    public static void Keep<T>(ReadOnlySpan<T> values, Interval wanted, Span<ulong> set) where T : unmanaged, IBinaryInteger<T>
    {
        ulong width = unchecked((ulong)wanted.To - (ulong)wanted.From);
        ulong flip  = wanted.Outside ? ulong.MaxValue : 0;
        for (int w = 0; w < set.Length; w++)
        {
            if (set[w] == 0) continue;
            var   part   = values.Slice(w << 6, Math.Min(64, values.Length - (w << 6)));
            ulong within = 0;
            for (int i = 0; i < part.Length; i++)
                within |= (unchecked((ulong)(long.CreateTruncating(part[i]) - wanted.From)) <= width ? 1UL : 0UL) << i;
            set[w] &= within ^ flip;
        }
    }
}
