using Ameto.Query;

namespace Ameto.Query.Tests;

/// <summary>What <c>p50</c>, <c>p90</c>, <c>p95</c> and <c>p99</c> are made of: exact of a few numbers, and within a part of <see cref="Percentiles.Width"/> of any count.</summary>
public sealed class PercentilesTests
{
    private static readonly double[] Parts = [0.50, 0.90, 0.95, 0.99];

    private static Percentiles Of(IEnumerable<double> numbers)
    {
        var all = new Percentiles();
        foreach (double n in numbers) all.Add(n);
        return all;
    }

    /// <summary>The number at the percentile, by the definition: the least that a part of them do not exceed.</summary>
    private static double Exact(double[] sorted, double part)
    {
        for (int i = 0; ; i++)
            if ((i + 1) * 100L >= (long)Math.Round(part * 100) * sorted.Length) return sorted[i];
    }

    [Fact]
    public void There_is_none_of_nothing() => Assert.Null(new Percentiles().At(0.5));

    /// <summary>A double has two noughts, equal and not the same in print.</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(100)]
    public void Of_noughts_it_is_nought(int count)
    {
        foreach (int first in new[] { 0, 1 })
        {
            var all = Of(Enumerable.Range(0, count).Select(i => i % 2 == first ? -0.0 : 0.0));
            Assert.All(Parts, part => Assert.False(double.IsNegative(all.At(part)!.Value)));
            Assert.All(Parts, part => Assert.Equal(0, all.At(part)));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(Percentiles.ExactValues)]
    public void Of_a_few_numbers_it_is_exact(int count)
    {
        var random  = new Random(count);
        var numbers = new double[count];
        for (int i = 0; i < count; i++) numbers[i] = Math.Round((random.NextDouble() - 0.3) * 1e4, 3);

        var all = Of(numbers);
        Array.Sort(numbers);
        foreach (double part in Parts) Assert.Equal(Exact(numbers, part), all.At(part));
    }

    public static TheoryData<string> Shapes => ["latencies", "both signs", "mostly below zero", "mostly zeros", "tiny", "huge", "whole", "two humps", "rising", "falling"];

    private static double[] Shape(string name)
    {
        var random  = new Random(7);
        var numbers = new double[20_000];
        for (int i = 0; i < numbers.Length; i++)
            numbers[i] = name switch
            {
                "latencies"    => Math.Exp(random.NextDouble() * 12 - 3),
                "both signs"   => (random.NextDouble() - 0.4) * 1000,
                "mostly below zero" => -Math.Exp(random.NextDouble() * 12 - 3) + (i % 50 == 0 ? 1e6 : 0),
                "mostly zeros" => random.Next(10) < 6 ? 0 : random.NextDouble() * 50,
                "tiny"         => random.NextDouble() * 1e-250,
                "huge"         => random.NextDouble() * 1e300,
                "whole"        => random.Next(1, 500),
                "two humps"    => random.Next(100) < 93 ? 5 + random.NextDouble() : 9000 + random.NextDouble() * 1000,
                "rising"       => 1 + i,
                "falling"      => numbers.Length - i,
                _              => throw new ArgumentOutOfRangeException(nameof(name)),
            };
        return numbers;
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void Of_many_it_is_within_a_part_of_the_exact_one_and_a_number_that_was_there(string shape)
    {
        var numbers = Shape(shape);
        var all     = Of(numbers);
        var there   = numbers.ToHashSet();
        Array.Sort(numbers);

        foreach (double part in Parts)
        {
            double exact = Exact(numbers, part), found = all.At(part)!.Value;
            Assert.Contains(found, there);
            Assert.True(Math.Abs(found - exact) <= Math.Abs(exact) * Percentiles.Width * 1.0001, $"p{part * 100}: {found} for {exact}");
            Assert.True(found >= exact, $"p{part * 100}: {found} for {exact}, and fewer than so many are at or below it");
        }
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void It_is_the_same_in_whatever_order_they_come(string shape)
    {
        var numbers = Shape(shape);
        var all     = Of(numbers);
        for (int seed = 0; seed < 5; seed++)
        {
            new Random(seed).Shuffle(numbers);
            var again = Of(numbers);
            foreach (double part in Parts) Assert.Equal(all.At(part), again.At(part));
        }
    }

    /// <summary>The same numbers in another order: rows read off the columns of a page do not come as events do.</summary>
    [Theory]
    [MemberData(nameof(Shapes))]
    public void They_do_not_depend_on_the_order_the_numbers_come_in(string shape)
    {
        double[] numbers = Shape(shape), sorted = [.. numbers.Order()];
        Percentiles met = Of(numbers), back = Of([.. numbers.Reverse()]), least = Of(sorted);
        foreach (double part in new[] { 0.001, 0.05, 0.3, 0.5, 0.9, 0.95, 0.99, 0.999 })
        {
            Assert.Equal(met.At(part), back.At(part));
            Assert.Equal(met.At(part), least.At(part));
            // What is shown is not exceeded by at least so many of them.
            Assert.True(met.At(part) >= sorted[(int)Math.Ceiling(part * sorted.Length - 1e-9) - 1], $"p{part}");
        }
    }

    /// <summary>Nor does a sum, where adding plainly would.</summary>
    [Fact]
    public void A_sum_does_not_depend_on_it_either()
    {
        static double Sum(IEnumerable<double> numbers)
        {
            var sum = new RunningSum();
            foreach (double n in numbers) sum.Add(n);
            return sum.Value;
        }

        Assert.Equal(0.6, Sum([0.1, 0.2, 0.3]));
        Assert.Equal(0.6, Sum([0.3, 0.2, 0.1]));
        Assert.Equal(2.0, Sum([1.0, 1e100, 1.0, -1e100]));
        double[] numbers = Shape("both signs");
        Assert.Equal(Sum(numbers), Sum(numbers.Reverse()));
        Assert.Equal(Sum(numbers), Sum(numbers.Order()));
        Assert.Equal(double.PositiveInfinity, Sum([double.MaxValue, double.MaxValue, 1]));
    }

    [Fact]
    public void The_ends_are_exact()
    {
        // Of a hundred numbers the 99th is not the greatest, and of ninety-nine it is.
        var numbers = Enumerable.Range(1, 98).Select(static i => (double)i).Append(1000.5).ToArray();
        Assert.Equal(1000.5, Of(numbers).At(0.99));
        Assert.Equal(1000.5, Of([1000.4, .. numbers[..98], 1000.5]).At(1));
        Assert.Equal(-1000.5, Of([.. numbers[..98], -1000.4, -1000.5]).At(0.001));
    }

    [Fact]
    public void What_it_says_it_grew_by_is_what_it_holds()
    {
        var  all  = new Percentiles();
        long said = 4 * sizeof(double);
        foreach (double n in Shape("both signs")) said += all.Add(n);
        Assert.InRange(said, 1_000, 40_000);   // two sides of a few hundred buckets, twelve bytes each

        // A hundred thousand more of the same take no more.
        long before = said;
        foreach (double n in Shape("both signs")) said += all.Add(n);
        Assert.Equal(before, said);
    }
}
