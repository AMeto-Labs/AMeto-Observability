using System.Globalization;
using System.Numerics;
using Ameto.Tracing;
using Ameto.Tracing.TraceQL;
using MessagePack;

namespace Ameto.Storage.Tests;

/// <summary>
/// A TRACEQL VALUE IS READ AS IT IS WRITTEN, OR REFUSED (#209, #216).
///
/// <para>A duration went through a <c>double</c> and was then cut to whole nanoseconds whatever the
/// operator: <c>0.000249ms</c> asked about 248 ns, and <c>duration &gt;= 1.5ns</c> selected a span of
/// 1 ns. A status that is no status was read as <c>unset</c>. Both answered, and answered another
/// question.</para>
/// </summary>
public sealed class TraceQLExactValueTests
{
    private static SpanRecord Lasting(long nanos) => new()
    {
        TraceId = new TraceId(1, 2), SpanId = new SpanId(3), Name = "op", ServiceName = "svc", DurationNanos = nanos,
    };

    private static SpanRecord Carrying(object value, bool blob) => blob
        ? new SpanRecord
        {
            TraceId = new TraceId(1, 2), SpanId = new SpanId(3), Name = "op", ServiceName = "svc",
            AttributesBytes = MessagePackSerializer.Serialize(new Dictionary<string, object?> { ["x"] = value }),
        }
        : new SpanRecord
        {
            TraceId = new TraceId(1, 2), SpanId = new SpanId(3), Name = "op", ServiceName = "svc",
            Attributes = new Dictionary<string, object?> { ["x"] = value },
        };

    private static long[] Selected(string query, params long[] durations)
    {
        var pred = TraceQLParser.Parse(query);
        return durations.Where(d => pred.Evaluate(Lasting(d)) == true).ToArray();
    }

    // ── The duration intrinsic ────────────────────────────────────────────────

    /// <summary>249 ns, which <c>0.000249 × 10⁶</c> is not in a double: it was read as 248 under every operator.</summary>
    [Theory]
    [InlineData(">=", new long[] { 249, 250 })]
    [InlineData(">",  new long[] { 250 })]
    [InlineData("<",  new long[] { 248 })]
    [InlineData("<=", new long[] { 248, 249 })]
    [InlineData("=",  new long[] { 249 })]
    [InlineData("!=", new long[] { 248, 250 })]
    public void A_decimal_literal_is_the_nanoseconds_it_spells(string op, long[] selected) =>
        Assert.Equal(selected, Selected($"{{ duration {op} 0.000249ms }}", 248, 249, 250));

    /// <summary>A part of a nanosecond is rounded by the operator; no span lasts 1.5 ns, and every one lasts something else.</summary>
    [Theory]
    [InlineData(">=", new long[] { 2, 3 })]
    [InlineData(">",  new long[] { 2, 3 })]
    [InlineData("<",  new long[] { 0, 1 })]
    [InlineData("<=", new long[] { 0, 1 })]
    [InlineData("=",  new long[0])]
    [InlineData("!=", new long[] { 0, 1, 2, 3 })]
    public void A_part_of_a_nanosecond_is_rounded_by_the_operator(string op, long[] selected)
    {
        Assert.Equal(selected, Selected($"{{ duration {op} 1.5ns }}", 0, 1, 2, 3));
        Assert.Equal(selected, Selected($"{{ duration {op} 1.5 }}",   0, 1, 2, 3));   // a bare number is nanoseconds
        Assert.Equal(new long[] { 0, 1, 2, 3 }.Except(selected), Selected($"{{ !(duration {op} 1.5ns) }}", 0, 1, 2, 3));
    }

    /// <summary>
    /// The two halves of <c>=</c> with a part of a nanosecond bound the scan as any two bounds do: a
    /// least above its most, so it reads no span to answer that there is none.
    /// </summary>
    [Fact]
    public void Equal_to_a_part_of_a_nanosecond_gives_the_scan_bounds_no_span_meets()
    {
        var hints = TraceQLExecutor.ExtractHints(TraceQLParser.Parse("{ service = \"a\" && duration = 1.5ns }"));
        Assert.Equal((2L, 1L), (hints.MinDurationNanos, hints.MaxDurationNanos));
        Assert.Equal("a", hints.ServiceName);

        hints = TraceQLExecutor.ExtractHints(TraceQLParser.Parse("{ duration != 1.5ns }"));
        Assert.Equal((null, null), (hints.MinDurationNanos, hints.MaxDurationNanos));
    }

    [Theory]
    [InlineData("1e-3ms",                   1_000L)]
    [InlineData("0.5us",                    500L)]
    [InlineData("1.5s",                     1_500_000_000L)]
    [InlineData("5.ms",                     5_000_000L)]
    [InlineData("+3ms",                     3_000_000L)]
    [InlineData("-0ms",                     0L)]
    [InlineData("0e400h",                   0L)]
    [InlineData("2.5E+2ns",                 250L)]
    [InlineData("250",                      250L)]
    [InlineData("1.1m",                     66_000_000_000L)]             // 66000000000.000008 as doubles multiply
    [InlineData("0.00000000025m",           15L)]                         // a factor that carries into the whole
    [InlineData("0.0000000000025h",         9L)]
    [InlineData("2.5h",                     9_000_000_000_000L)]
    [InlineData("0.000000000000277777777777777777777777777777777777777777777777777777777777777778h", null)]  // 1 ns and a bit, 60 places on
    // the top of a long
    [InlineData("9223372036854775807ns",    long.MaxValue)]
    [InlineData("9223372036854775807",      long.MaxValue)]
    [InlineData("9223372036.854775807s",    long.MaxValue)]
    [InlineData("153722867.28091293m",      9_223_372_036_854_775_800L)]
    [InlineData("2562047.78801521h",        9_223_372_036_854_756_000L)]
    public void A_literal_is_read_exactly_in_every_unit(string literal, long? nanos)
    {
        var pred = TraceQLParser.Parse($"{{ duration = {literal} }}");
        if (nanos is { } whole)
        {
            var duration = Assert.IsType<DurationPredicate>(pred);
            Assert.Equal((TraceQLOp.Eq, whole), (duration.Op, duration.Nanos));
        }
        else
        {
            Assert.IsType<AndPredicate>(pred);
            Assert.Equal([2L], Selected($"{{ duration > {literal} }}", 0, 1, 2));
        }
    }

    /// <summary>
    /// A unit of one letter is one only where no letter follows: <c>5service</c> is a number and a word,
    /// which the parser refuses by the word — not five seconds and <c>ervice</c>.
    /// </summary>
    [Theory]
    [InlineData("5service", "service")]
    [InlineData("5minutes", "minutes")]
    [InlineData("5hours",   "hours")]
    public void A_letter_of_a_word_is_not_a_unit(string text, string word)
    {
        var tokens = TraceQLLexer.Tokenize(text.AsSpan());
        Assert.Equal([(TokenKind.Number, "5"), (TokenKind.Ident, word)], tokens.Take(2).Select(t => (t.Kind, t.Text)));
    }

    /// <summary>A negative one is refused as it was — one too small for a double to keep its sign included.</summary>
    [Theory]
    [InlineData("-1ms")]
    [InlineData("-5")]
    [InlineData("-0.5ns")]
    [InlineData("-1e-400ns")]
    [InlineData("-10000000h")]
    public void A_negative_duration_is_refused_in_its_own_words(string literal)
    {
        var ex = Assert.Throws<TraceQLException>(() => TraceQLParser.Parse($"{{ duration > {literal} }}"));
        Assert.Equal($"A span's duration cannot be negative, and {literal} is", ex.Message);
    }

    /// <summary>One past a long of nanoseconds is refused; it was cut to the longest, so <c>=</c> found that.</summary>
    [Theory]
    [InlineData("9223372036854775808ns")]
    [InlineData("9223372036854775807.5ns")]       // its floor is a long, its ceiling is not
    [InlineData("9223372036.854775808s")]
    [InlineData("153722867.280912931m")]
    [InlineData("2562047.788015216h")]
    [InlineData("3074457345618258603m")]          // 19 digits before the factor
    [InlineData("10000000h")]
    [InlineData("1e300ms")]
    public void A_duration_past_the_longest_is_refused(string literal)
    {
        var ex = Assert.Throws<TraceQLException>(() => TraceQLParser.Parse($"{{ duration < {literal} }}"));
        Assert.Equal($"{literal} is above 9223372036854775807 ns, the longest a span's duration can be", ex.Message);
    }

    // ── An attribute compared with a duration ─────────────────────────────────

    [Theory]
    [InlineData("= 0.000249ms",    249L,         true)]     // was 248.99999999999997
    [InlineData("< 0.000249ms",    248L,         true)]
    [InlineData(">= 0.000249ms",   249L,         true)]
    [InlineData("= -0.000249ms",  -249L,         true)]
    [InlineData("= 0.000249ms",    249.0,        true)]
    [InlineData("= 0.000249ms",    "249",        true)]
    [InlineData("= 1.1m",          66_000_000_000L, true)]
    [InlineData("< -5ms",         -5_000_001L,   true)]
    [InlineData("< -5ms",         -5_000_000L,   false)]
    [InlineData("= 0.25ns",        0.25,         true)]     // an attribute may hold a part of a nanosecond…
    [InlineData("= 1.5ns",         1L,           false)]
    [InlineData("> 1.5ns",         2L,           true)]
    [InlineData("= 0.0000000000001m", 0.006,     true)]     // …and is compared with the double nearest to it
    [InlineData("= 1e10h",         3.6e22,       true)]     // an attribute has no longest
    [InlineData("= 1e-400ns",      0L,           true)]
    public void An_attribute_is_compared_with_the_nanoseconds_the_literal_spells(string comparison, object value, bool expected)
    {
        var pred = TraceQLParser.Parse($"{{ .x {comparison} }}");
        Assert.Equal(expected, pred.Evaluate(Carrying(value, blob: false)));
        Assert.Equal(expected, pred.Evaluate(Carrying(value, blob: true)));
    }

    /// <summary>A number of nanoseconds a double cannot hold is refused as <c>1e999</c> is, not compared as infinity.</summary>
    [Theory]
    [InlineData("1e305s")]
    [InlineData("-1e305s")]
    [InlineData("1e300h")]
    public void A_duration_no_number_holds_is_refused(string literal)
    {
        var ex = Assert.Throws<TraceQLException>(() => TraceQLParser.Parse($"{{ .x < {literal} }}"));
        Assert.Equal($"'{literal}' at position 7 is more nanoseconds than a number can hold", ex.Message);
    }

    // ── Any literal, against arithmetic without rounding ──────────────────────

    private static readonly (string Suffix, BigInteger Nanos)[] Units =
    [
        ("ns", 1), ("us", 1_000), ("ms", 1_000_000), ("s", 1_000_000_000), ("m", 60_000_000_000), ("h", 3_600_000_000_000), ("", 1),
    ];

    /// <summary>
    /// Four thousand literals — up to 24 digits, a point anywhere, an exponent, every unit — against
    /// the same value as a fraction of two whole numbers: the bounds are its ceiling and its floor,
    /// and the number an attribute is compared with is the nearest double to it.
    /// </summary>
    [Fact]
    public void Every_literal_agrees_with_arithmetic_without_rounding()
    {
        var random = new Random(20_261_217);
        int parts = 0, tooLarge = 0, past = 0;
        for (int n = 0; n < 4_000; n++)
        {
            int length = random.Next(1, 25), point = random.Next(0, length + 1), exponent = random.Next(-22, 12);
            string digits = string.Concat(Enumerable.Range(0, length).Select(_ => (char)('0' + (random.Next(3) == 0 ? 0 : random.Next(10)))));
            var (suffix, unit) = Units[random.Next(Units.Length)];
            bool written = random.Next(2) == 0;
            string literal = (point == 0 ? "0." : digits[..point] + ".") + digits[point..] + (written ? $"e{exponent}" : "") + suffix;
            if (!written) exponent = 0;

            int scale = exponent - (length - point);
            var top    = BigInteger.Parse(digits, CultureInfo.InvariantCulture) * unit * BigInteger.Pow(10, Math.Max(scale, 0));
            var bottom = BigInteger.Pow(10, Math.Max(-scale, 0));
            var floor  = BigInteger.DivRem(top, bottom, out var rest);
            var ceiling = rest.IsZero ? floor : floor + 1;

            var reading = DurationLiteral.Read(literal, out long atLeast, out long atMost);
            if (ceiling > long.MaxValue)
            {
                Assert.Equal((literal, DurationBound.Reading.TooLarge), (literal, reading));
                tooLarge++;
            }
            else
            {
                Assert.Equal((literal, DurationBound.Reading.Read, (long)ceiling, (long)floor), (literal, reading, atLeast, atMost));
                if (!rest.IsZero) parts++;
            }

            if (suffix.Length == 0) continue;   // a number without a unit is double.Parse's own
            var value = Assert.IsType<AttributePredicate>(TraceQLParser.Parse($"{{ .x = {literal} }}")).Value;
            Assert.True(value.IsDuration);
            AssertNearest(top, bottom, value.Number, literal);
            if (ceiling > long.MaxValue) past++;
        }
        // The three roads are each taken many times: a range that met one of them alone proves less.
        Assert.True(parts > 500 && tooLarge > 500 && past > 300, $"{parts} parts, {tooLarge} too large, {past} past a long");
    }

    /// <summary>No double is nearer to top / bottom than <paramref name="read"/>: not the one above it, nor the one below.</summary>
    private static void AssertNearest(BigInteger top, BigInteger bottom, double read, string literal)
    {
        var off = Off(read);
        Assert.True(off <= Off(Math.BitIncrement(read)) && (read == 0 || off <= Off(Math.BitDecrement(read))),
                    $"{literal} was read as {read:R}, and a double beside it is nearer");

        // |value - top/bottom| as a number of 1 / (bottom × 2^1074): a double is a whole number of 2^-1074.
        BigInteger Off(double value)
        {
            long bits = BitConverter.DoubleToInt64Bits(value);
            int  e    = (int)(bits >> 52 & 0x7FF);
            BigInteger m = bits & 0xF_FFFF_FFFF_FFFF;
            if (e > 0) { m += 1L << 52; e--; }
            return BigInteger.Abs((m << e) * bottom - (top << 1074));
        }
    }

    // ── A status is one of three ──────────────────────────────────────────────

    [Theory]
    [InlineData("error",     SpanStatusCode.Error)]
    [InlineData("err",       SpanStatusCode.Error)]
    [InlineData("ERROR",     SpanStatusCode.Error)]
    [InlineData("\"Error\"", SpanStatusCode.Error)]
    [InlineData("ok",        SpanStatusCode.Ok)]
    [InlineData("unset",     SpanStatusCode.Unset)]
    public void A_status_is_read_in_any_case(string word, SpanStatusCode status)
    {
        var pred = Assert.IsType<StatusPredicate>(TraceQLParser.Parse($"{{ status = {word} }}"));
        Assert.Equal(status, pred.Value);
    }

    /// <summary>
    /// Read as <c>unset</c> before: <c>{ status = eror }</c> selected every span whose status was never
    /// set. Refused under every spelling that says "this status" — and <c>=~</c> on a word is <c>=</c>.
    /// </summary>
    [Theory]
    [InlineData("status = abc",        "abc")]
    [InlineData("status != Eror",      "Eror")]
    [InlineData("status = \"abc\"",    "abc")]
    [InlineData("status = \"\"",       "")]
    [InlineData("status =~ \"abc\"",   "abc")]
    [InlineData("status = 2",          "2")]      // the number OTLP gives Error: the list refuses it too
    [InlineData("status = 2ms",        "2ms")]
    [InlineData("service = \"a\" && !(status = abc)", "abc")]
    public void A_status_that_is_none_of_them_is_refused(string filter, string quoted)
    {
        var ex = Assert.Throws<TraceQLException>(() => TraceQLParser.Parse($"{{ {filter} }}"));
        Assert.Equal($"'{quoted}' is not a status: a span's status is error, ok or unset", ex.Message);
    }
}
