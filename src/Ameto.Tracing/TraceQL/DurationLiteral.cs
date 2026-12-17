using System.Globalization;

namespace Ameto.Tracing.TraceQL;

/// <summary>
/// A duration literal of TraceQL — <c>1.5ms</c>, <c>-5us</c>, <c>2h</c> — read as the nanoseconds it
/// spells, with no floating point on the way (#209). <c>0.000249ms</c> is 249 ns; as a
/// <c>double</c>, <c>0.000249 × 10⁶</c> is <c>248.99999999999997</c>, and the query asked about 248.
///
/// <para>The digits are <see cref="DurationBound"/>'s, as a bound of the trace list is read; a unit is
/// a factor and a power of ten, so that a minute and an hour are as exact as a millisecond.</para>
/// </summary>
internal static class DurationLiteral
{
    /// <summary>
    /// The unit <paramref name="text"/> starts with, as <paramref name="factor"/> × 10^<paramref name="power"/>
    /// nanoseconds, and how many characters spell it; false when it starts with none. A unit of one
    /// letter is one only when no letter follows it: <c>5service</c> holds no seconds.
    /// </summary>
    internal static bool TryReadUnit(ReadOnlySpan<char> text, out int length, out int factor, out int power)
    {
        (length, factor, power) = text switch
        {
            ['m', 's', ..] => (2, 1, 6),
            ['u', 's', ..] => (2, 1, 3),
            ['n', 's', ..] => (2, 1, 0),
            ['s', ..] when Ends(text) => (1, 1, 9),
            ['m', ..] when Ends(text) => (1, 6, 10),
            ['h', ..] when Ends(text) => (1, 36, 11),
            _ => default,
        };
        return length > 0;

        static bool Ends(ReadOnlySpan<char> t) => t.Length < 2 || !char.IsLetter(t[1]);
    }

    /// <summary>
    /// A literal as the lexer took it — its number and its unit, or a number alone, which is
    /// nanoseconds — as the whole nanoseconds around it: the least at or above its value and the
    /// greatest at or below it, the same when it spells a whole number of them.
    /// </summary>
    internal static DurationBound.Reading Read(ReadOnlySpan<char> literal, out long atLeastNanos, out long atMostNanos)
    {
        // No unit holds a digit or a point, and the lexer's number ends with one or the other.
        int end = literal.LastIndexOfAny(NumberEnds) + 1;
        if (!TryReadUnit(literal[end..], out _, out int factor, out int power)) (factor, power) = (1, 0);
        return DurationBound.ReadNanos(literal[..end], factor, power, out atLeastNanos, out atMostNanos);
    }

    private static readonly System.Buffers.SearchValues<char> NumberEnds = System.Buffers.SearchValues.Create("0123456789.");

    /// <summary>
    /// The nanoseconds of <paramref name="number"/> units as a number an attribute is compared with:
    /// the <c>double</c> nearest to what the literal spells, rounded once, as <c>double.Parse</c>
    /// rounds a number without a unit. The sign is kept: <c>.clock.skew &lt; -5ms</c> is asked of an
    /// attribute, and only a span's own duration cannot be negative. Infinite past a double's range.
    /// </summary>
    /// <param name="number">A number <c>double.Parse</c> reads, with nothing around it.</param>
    internal static double ToNanos(ReadOnlySpan<char> number, int factor, int power)
    {
        bool negative = number[0] == '-';
        if (number[0] is '-' or '+') number = number[1..];

        // A whole number of nanoseconds inside a long, as nearly every literal is: the conversion
        // itself is the one rounding.
        double nanos = DurationBound.ReadNanos(number, factor, power, out long atLeast, out long atMost) == DurationBound.Reading.Read
                       && atLeast == atMost
            ? atLeast
            : ParseScaled(number, factor, power);
        return negative ? -nanos : nanos;
    }

    /// <summary>
    /// The digits of <paramref name="number"/> times <paramref name="factor"/> written out, its
    /// exponent moved by <paramref name="power"/>, and that text parsed: one rounding, of the exact value.
    /// </summary>
    private static double ParseScaled(ReadOnlySpan<char> number, int factor, int power)
    {
        int e = number.IndexOfAny('e', 'E');
        var mantissa = e < 0 ? number : number[..e];
        // An exponent past an int is of a number that is 0 or infinite with or without the unit.
        int exponent = e < 0 ? 0
            : int.TryParse(number[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int written)
                ? written : number[e + 1] == '-' ? -ExponentOut : ExponentOut;
        int point  = mantissa.IndexOf('.');
        int scale  = Math.Clamp(exponent, -ExponentOut, ExponentOut) + power - (point < 0 ? 0 : mantissa.Length - 1 - point);

        // Two places more: the factor is below 100. Cold — a literal of a part of a nanosecond, or
        // of more than a long of them, once a query.
        var digits = new char[mantissa.Length + 2];
        int at = digits.Length, carry = 0;
        for (int i = mantissa.Length - 1; i >= 0; i--)
        {
            if (mantissa[i] == '.') continue;
            int place = (mantissa[i] - '0') * factor + carry;
            digits[--at] = (char)('0' + place % 10);
            carry = place / 10;
        }
        for (; carry > 0; carry /= 10) digits[--at] = (char)('0' + carry % 10);

        return double.Parse(string.Create(CultureInfo.InvariantCulture, $"{digits.AsSpan(at)}e{scale}"),
                            NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    /// <summary>Past any exponent that leaves a query's digits (<see cref="TraceQLParser.MaxQueryChars"/>) between 0 and infinity.</summary>
    private const int ExponentOut = 100_000;
}
