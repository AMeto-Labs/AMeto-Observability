using Ameto.Testing;
using Ameto.Tracing;

namespace Ameto.Storage.Tests;

/// <summary>
/// THE TRACE LIST'S DURATION BOUNDS ARE READ AS THE NANOSECONDS THEY SPELL (D7).
///
/// <para><c>minDurationMs</c> / <c>maxDurationMs</c> used to be read as a whole number above 0, and
/// anything else was dropped without a word: "at most 0.5 ms" and "at most 0 ms" listed every trace.
/// <see cref="DurationBound.Read"/> reads a decimal number of milliseconds exactly — no
/// <c>double</c>, no <c>decimal</c>, see the rows marked so — and rounds a part of a nanosecond the
/// way that keeps the condition the one asked: up as a minimum, down as a maximum.</para>
/// </summary>
public sealed class DurationBoundTests
{
    [Theory]
    // what the Traces page sends: String(n) of the field's number
    [InlineData("250",                 250_000_000L,          250_000_000L)]
    [InlineData("0.5",                 500_000L,              500_000L)]
    [InlineData("0",                   0L,                    0L)]
    [InlineData("1e-7",                1L,                    0L)]          // String(0.0000001)
    // other spellings of the invariant form
    [InlineData(".5",                  500_000L,              500_000L)]
    [InlineData("5.",                  5_000_000L,            5_000_000L)]
    [InlineData("-0",                  0L,                    0L)]
    [InlineData("0e999999999999",      0L,                    0L)]
    [InlineData("1e-3",                1_000L,                1_000L)]
    [InlineData("2.5E+2",              250_000_000L,          250_000_000L)]
    [InlineData("12e3",                12_000_000_000L,       12_000_000_000L)]
    [InlineData("+3",                  3_000_000L,            3_000_000L)]
    [InlineData("0012.50",             12_500_000L,           12_500_000L)]
    [InlineData(" \t7\r\n",            7_000_000L,            7_000_000L)]
    [InlineData("\u00A05\u2003",       5_000_000L,            5_000_000L)]   // any white space, as the endpoint trims it
    // a part of a nanosecond: up as a minimum, down as a maximum
    [InlineData("0.000001",            1L,                    1L)]
    [InlineData("0.0000015",           2L,                    1L)]
    [InlineData("1e-30",               1L,                    0L)]          // decimal reads it as 0
    [InlineData("0.0000010000000000000000000000001", 2L,      1L)]          // decimal keeps 28 places: 1 and 1
    [InlineData("1e-99999999999999999999", 1L,                0L)]          // an exponent past a long
    [InlineData("1e-10000000000000000000", 1L,                0L)]          // 10^19: a long would wrap it to below 0
    [InlineData("0.000123",            123L,                  123L)]        // double: 123.00000000000001
    // the top of a long
    [InlineData("9223372036854.775807",  long.MaxValue,       long.MaxValue)]
    [InlineData("9223372036854.7758069", long.MaxValue,       long.MaxValue - 1)]
    public void A_bound_is_read_as_the_nanoseconds_it_spells(string text, long atLeast, long atMost)
    {
        Assert.Equal("Read", DurationBound.Read(text, out long readAtLeast, out long readAtMost).ToString());
        Assert.Equal((atLeast, atMost), (readAtLeast, readAtMost));
    }

    [Theory]
    [InlineData("-1",                      "Negative")]
    [InlineData("-0.5",                    "Negative")]
    [InlineData("-1e-30",                  "Negative")]
    [InlineData("9223372036854.7758071",   "TooLarge")]     // its floor is long.MaxValue, its ceiling past it
    [InlineData("9223372036854.775808",    "TooLarge")]
    [InlineData("9999999999999.999999",    "TooLarge")]     // 19 digits: past a long, inside a ulong
    [InlineData("99999999999999.99999",    "TooLarge")]     // 20 digits: past a ulong too
    [InlineData("1e20",                    "TooLarge")]
    [InlineData("1e+21",                   "TooLarge")]     // String(1e21)
    [InlineData("1e99999999999999999999",  "TooLarge")]
    [InlineData("1e10000000000000000000",  "TooLarge")]     // 10^19: a long would wrap it to below 0
    [InlineData("abc",                     "NotANumber")]
    [InlineData("",                        "NotANumber")]
    [InlineData(" ",                       "NotANumber")]
    [InlineData(".",                       "NotANumber")]
    [InlineData("1.2.3",                   "NotANumber")]
    [InlineData("1e",                      "NotANumber")]
    [InlineData("1e+",                     "NotANumber")]
    [InlineData("e5",                      "NotANumber")]
    [InlineData("1,5",                     "NotANumber")]
    [InlineData("1 000",                   "NotANumber")]
    [InlineData("1_000",                   "NotANumber")]
    [InlineData("5ms",                     "NotANumber")]
    [InlineData("0x10",                    "NotANumber")]
    [InlineData("--1",                     "NotANumber")]
    [InlineData("+-1",                     "NotANumber")]
    [InlineData("NaN",                     "NotANumber")]
    [InlineData("Infinity",                "NotANumber")]
    [InlineData("∞",                  "NotANumber")]   // ∞
    [InlineData("١",                  "NotANumber")]   // ARABIC-INDIC DIGIT ONE: a digit, not an ASCII one
    [InlineData("５",                  "NotANumber")]   // FULLWIDTH DIGIT FIVE
    public void A_bound_that_cannot_be_applied_says_why(string text, string why)
    {
        Assert.Equal(why, DurationBound.Read(text, out long atLeast, out long atMost).ToString());
        Assert.Equal((0L, 0L), (atLeast, atMost));
    }

    /// <summary>
    /// The reading is allocation-free, as its home, <c>Ameto.Tracing</c>, asks: a thousand of them
    /// in a window read less than one string would.
    /// </summary>
    [Fact]
    public void Reading_a_bound_allocates_nothing()
    {
        DurationBound.Read(" 0.0000015 ", out _, out _);
        var read = AllocationWindows.Measure(below: 1024, static window =>
        {
            for (int i = 0; i < 1_000; i++)
                DurationBound.Read(" 0.0000015 ", out _, out _);
        });
        Assert.True(read.Fewest < 1024, $"a thousand readings allocated {read.Fewest} B");
    }
}
