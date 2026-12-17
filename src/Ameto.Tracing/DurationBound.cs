namespace Ameto.Tracing;

/// <summary>
/// A duration bound of the trace list's filter — <c>minDurationMs</c> / <c>maxDurationMs</c> — read
/// from its text EXACTLY: a decimal number of milliseconds whose digits are shifted six places into
/// nanoseconds, with no floating point anywhere. A span lasts a whole number of nanoseconds, so a
/// part of one is rounded the way that keeps the condition the one asked: as a minimum a bound
/// takes the next whole nanosecond up, as a maximum the one below — <c>0.0000015</c> (1.5 ns) is
/// "at least 2 ns" and "at most 1 ns".
///
/// <para>NOT <c>decimal</c>: it keeps 28 places and reads <c>1e-30</c> as 0, which as a minimum
/// would let a span of 0 ns through. Nor <c>double</c>, whose <c>0.000123 × 10⁶</c> is
/// <c>123.00000000000001</c>: a minimum of 123 ns would become 124. The spelling is the invariant
/// one — <c>250</c>, <c>0.5</c>, <c>.5</c>, <c>5.</c>, <c>1e-3</c>, <c>2.5E+2</c>, a leading
/// <c>+</c>, white space around it — with no group separator, no unit and no <c>NaN</c> or
/// infinity. Allocation-free: it reads the span it is given.</para>
///
/// <para>A duration literal of TraceQL — a number and its unit — is read by the same digits
/// (<see cref="TraceQL.DurationLiteral"/>): the number is <see cref="ReadNanos"/>'s, its unit a
/// factor and a power of ten.</para>
/// </summary>
internal static class DurationBound
{
    internal enum Reading : byte
    {
        /// <summary>A number of milliseconds, 0 or more, that a span's duration can be compared with.</summary>
        Read,
        NotANumber,
        Negative,
        /// <summary>More than <see cref="MaxMilliseconds"/>: past <see cref="long.MaxValue"/> nanoseconds.</summary>
        TooLarge,
    }

    /// <summary>The largest bound a span's duration can be compared with, <see cref="long.MaxValue"/> ns, in milliseconds.</summary>
    internal const string MaxMilliseconds = "9223372036854.775807";

    /// <summary>
    /// Reads <paramref name="text"/> as a duration bound in milliseconds.
    /// </summary>
    /// <param name="atLeastNanos">As a minimum: the least whole number of nanoseconds at or above the value.</param>
    /// <param name="atMostNanos">As a maximum: the greatest whole number of nanoseconds at or below it.</param>
    /// <returns><see cref="Reading.Read"/>, with both set; otherwise why not, and both 0.</returns>
    /// <remarks>
    /// The white space around it is what char.IsWhiteSpace says it is: the set the endpoint uses
    /// too, where a blank parameter is an absent one and a refusal quotes the text trimmed of it.
    /// One set, so a bound the endpoint would quote as "5" is never "not a number".
    /// </remarks>
    internal static Reading Read(ReadOnlySpan<char> text, out long atLeastNanos, out long atMostNanos) =>
        ReadNanos(text.Trim(), factor: 1, power: 6, out atLeastNanos, out atMostNanos);

    /// <summary>
    /// Reads <paramref name="s"/>, a decimal number and nothing around it, in a unit of
    /// <paramref name="factor"/> × 10^<paramref name="power"/> nanoseconds: 1 and 6 for a
    /// millisecond, 6 and 10 for a minute. The factor is at most 100.
    /// </summary>
    internal static Reading ReadNanos(
        ReadOnlySpan<char> s, int factor, int power, out long atLeastNanos, out long atMostNanos)
    {
        atLeastNanos = atMostNanos = 0;
        int i = 0;
        bool negative = false;
        if (i < s.Length && s[i] is '+' or '-') { negative = s[i] == '-'; i++; }

        // The mantissa: digits around at most one point. Its digits are numbered without the point;
        // `first` and `last` number the first and the last of them that is not 0.
        int mantissa = i, point = -1, digits = 0, first = -1, last = -1;
        for (; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsAsciiDigit(c))
            {
                if (c != '0') { if (first < 0) first = digits; last = digits; }
                digits++;
            }
            else if (c == '.' && point < 0) point = i;
            else break;
        }
        if (digits == 0) return Reading.NotANumber;
        int beforePoint = point < 0 ? digits : point - mantissa;

        long exponent = 0;
        if (i < s.Length && s[i] is 'e' or 'E')
        {
            i++;
            bool down = false;
            if (i < s.Length && s[i] is '+' or '-') { down = s[i] == '-'; i++; }
            int start = i;
            // Held at a billion: past it the value is 0 ns or too large either way, and the sums
            // below stay far inside a long.
            for (; i < s.Length && char.IsAsciiDigit(s[i]); i++)
                exponent = Math.Min(exponent * 10 + (s[i] - '0'), 1_000_000_000);
            if (i == start) return Reading.NotANumber;
            if (down) exponent = -exponent;
        }
        if (i != s.Length) return Reading.NotANumber;

        if (first < 0) return Reading.Read;      // zero — "-0" and "0e9" too — is 0 ns either way
        if (negative) return Reading.Negative;

        // The value is M × 10^E, M the digits from `first` to `last`; in nanoseconds
        // M × factor × 10^k, k = E + power. M splits before its last -k digits: the head, its first
        // m + k of them — all of M followed by k zeros when k ≥ 0 — counts factor whole nanoseconds
        // a unit, and the tail, below 1, less than factor of them in all.
        int  m           = last - first + 1;
        long k           = beforePoint - 1L - last + exponent + power;
        long wholeDigits = m + k;
        if (wholeDigits > 19) return Reading.TooLarge;      // 10^19 ns and more: past long.MaxValue

        ulong head = 0;                                     // 19 digits at most: inside a ulong
        for (long j = 0; j < wholeDigits; j++)
            head = head * 10 + (j < m ? (ulong)(DigitAt(s, mantissa, point, first + (int)j) - '0') : 0UL);

        // The tail times the factor, as by hand, from its last digit up: each place's digit is of a
        // fraction — part of a nanosecond is left when one of them is not 0 — and what is carried
        // past the first place is whole. Past M's first digit the places hold zeros, and the carry,
        // below the factor, is out of them in two.
        int  carry = 0;
        bool part  = false;
        for (long n = m - 1; n >= Math.Max(wholeDigits, 0); n--)
        {
            int at = (DigitAt(s, mantissa, point, first + (int)n) - '0') * factor + carry;
            part  |= at % 10 != 0;
            carry  = at / 10;
        }
        for (long zeros = -wholeDigits; zeros > 0 && carry > 0; zeros--)
        {
            part  |= carry % 10 != 0;
            carry /= 10;
        }

        UInt128 whole = (UInt128)head * (uint)factor + (uint)carry;
        if (whole > long.MaxValue || part && whole == long.MaxValue) return Reading.TooLarge;

        atMostNanos  = (long)whole;
        atLeastNanos = part ? (long)whole + 1 : (long)whole;
        return Reading.Read;
    }

    /// <summary>The mantissa's digit number <paramref name="n"/>, the point not counted.</summary>
    private static char DigitAt(ReadOnlySpan<char> s, int mantissa, int point, int n)
    {
        int at = mantissa + n;
        return point >= 0 && at >= point ? s[at + 1] : s[at];
    }
}
