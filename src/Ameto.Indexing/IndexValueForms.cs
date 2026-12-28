using System.Globalization;
using System.Runtime.CompilerServices;

namespace Ameto.Indexing;

/// <summary>
/// The one place that knows what a VALUE is called inside a segment index — the sibling of
/// <c>BuiltinFields</c>, which knows what a property is called — and, since the two have to agree,
/// what a value MEANS to the scan that the index stands in front of: the text a scalar reads as
/// (<see cref="PlainText"/>) and how its number compares (<see cref="CompareNumber"/>).
/// <c>FilterEvaluator</c> reads values through both, so the index and the scan cannot come to
/// disagree about them again.
///
/// <para>Two encodings live here because the index uses both. Under its property's bucket a
/// value is filed in a TYPE-TAGGED form (<see cref="Serialise"/>: <c>\0l5</c>, <c>\0d5</c>,
/// <c>\0true</c>, bare text for a string) so two properties with the same digits but different
/// msgpack types stay apart. Among a page's texts it is filed as PLAIN text
/// (<see cref="PlainText"/>): those filters are keyless and only ever asked "did any value in
/// this page look like this".</para>
///
/// <para>The query side has neither luxury: it knows only what the user typed, and
/// <c>FilterEvaluator</c>'s property comparison is deliberately coercing — a stored number by
/// value, in its own terms, against any literal that reads as one; a stored bool against the text
/// <c>'true'</c> or <c>'false'</c>; a stored string against a number's text — so ONE literal can
/// legitimately match several stored encodings. <see cref="Serialised"/> and <see cref="Plain"/> enumerate
/// them. Probing only the exact encoding let the index answer "absent" for a value the scan
/// matches, and both gates read absence as proof, so the segment was dropped unread.</para>
///
/// <para>Every rule the scan has here must be one the forms can follow with a short list. An
/// index that covers more than the scan costs a re-check, never a row; but "every double within
/// 1e-15" and "every integer that rounds to this double" cannot be listed at all, and "a stored
/// false equals every literal but 'true'" could only be followed by asking for <c>false</c> on
/// behalf of every literal — which every page holding a false answers yes to. The scan no
/// longer has those three rules.</para>
///
/// <para>Numbers are formatted INVARIANTLY. The grammar parses <c>2.5</c> with
/// <c>CultureInfo.InvariantCulture</c> (<c>FilterParser.ParseValue</c>, <see cref="TryReadDouble"/>)
/// while the index used to write it with <c>CurrentCulture</c>: on a <c>ru-KZ</c> host the index
/// held <c>2,5</c> and every quoted decimal literal missed it. Worse, the on-disk index silently
/// depended on the host locale, so changing a container's <c>LANG</c> would have orphaned every
/// numeric bucket already written. Segments written by an earlier build under such a locale are
/// still readable: the read-side form lists below add the current-culture spelling whenever it
/// differs. The scan renders numbers invariantly too (<see cref="PlainText"/>), so a filter means
/// the same thing on every host.</para>
/// </summary>
public static class IndexValueForms
{
    /// <summary>Room for the encodings one literal can match: the exact form, the plain text, an
    /// integer's tags, a double's and a float's — twice for zero, which also has a negative
    /// spelling — the culture variants of a double, and one bool bucket. A zero literal on a host
    /// whose culture spells numbers differently is the longest list, at eight; the rest is margin,
    /// since running out throws.</summary>
    public const int MaxForms = 12;

    /// <summary>Stack scratch for the form lists: managed references cannot be
    /// <c>stackalloc</c>ed, and asking a question should not allocate.</summary>
    [InlineArray(MaxForms)]
    public struct Buffer { private string? _element0; }

    // ── Write side: the single encoding a stored value gets ───────────────────

    /// <summary>The type-tagged form a value is filed under in its property's bucket.</summary>
    public static string Serialise(object? value) => value switch
    {
        null     => "\0null",
        bool b   => b ? "\0true" : "\0false",
        int i    => "\0i" + i.ToString(CultureInfo.InvariantCulture),
        long l   => "\0l" + l.ToString(CultureInfo.InvariantCulture),
        double d => "\0d" + d.ToString("R", CultureInfo.InvariantCulture),
        float f  => "\0f" + f.ToString("R", CultureInfo.InvariantCulture),
        string s => s,
        _        => value.ToString() ?? string.Empty,
    };

    /// <summary>
    /// The untagged text of a value: what <c>IndexWalk</c> files for it as text — and the text
    /// the scan reads a non-string scalar as, for <c>contains</c>, <c>like</c>, <c>in</c> and every
    /// other comparison of text. Invariant, so a filter means the same on every host: <c>12.5</c>,
    /// never <c>12,5</c>, and a minus that is <c>-</c>, never U+2212.
    /// </summary>
    public static string PlainText(object? value) => value switch
    {
        null      => string.Empty,
        bool b    => b ? "True" : "False",
        string s  => s,
        int i     => i.ToString(CultureInfo.InvariantCulture),
        long l    => l.ToString(CultureInfo.InvariantCulture),
        ulong u   => u.ToString(CultureInfo.InvariantCulture),
        short s16 => s16.ToString(CultureInfo.InvariantCulture),
        byte bt   => bt.ToString(CultureInfo.InvariantCulture),
        double d  => d.ToString("R", CultureInfo.InvariantCulture),
        float f   => f.ToString("R", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _         => value.ToString() ?? string.Empty,
    };

    /// <summary>The most characters <see cref="WritePlainText(long, Span{char})"/> or its twin for a double writes.</summary>
    public const int MaxNumberTextChars = 32;

    /// <summary>
    /// <see cref="PlainText"/> of an integer, written into <paramref name="destination"/> (at least
    /// <see cref="MaxNumberTextChars"/>) and not allocated: for a reader that compares a number as
    /// text for every row of a column. Returns the characters written.
    /// </summary>
    public static int WritePlainText(long value, Span<char> destination) =>
        value.TryFormat(destination, out int written, default, CultureInfo.InvariantCulture)
            ? written
            : throw new ArgumentException("The destination is shorter than a number's text.", nameof(destination));

    /// <summary><see cref="PlainText"/> of a double, written and not allocated; see the twin for an integer.</summary>
    public static int WritePlainText(double value, Span<char> destination) =>
        value.TryFormat(destination, out int written, "R", CultureInfo.InvariantCulture)
            ? written
            : throw new ArgumentException("The destination is shorter than a number's text.", nameof(destination));

    // ── What number a value is ────────────────────────────────────────────────
    //
    // A property is compared in its OWN terms, which the value it was written with decides:
    //
    // - an INTEGER property (a msgpack integer: long, or ulong past long.MaxValue) exactly, as the
    //   integer it is. What it is compared with must denote an integer exactly to equal it — a
    //   long literal, an integral double, text such as '1234567890123456789', '1e3' or '5.0'.
    //   Through a double, as the scan used to, every integer that rounds to the same double was
    //   "equal": order 1234567890123456789 was order …790 as well, and no index can list that band.
    // - a FLOATING-POINT property (a msgpack float) as a double, by IEEE equality: the literal is
    //   read as the double nearest it — the reading that gives back the stored double from its own
    //   text, or from the shortest digits a browser shows for it — so -0.0 equals 0 and nothing
    //   else is within a tolerance. The scan's old 1e-15 tolerance was a band no index can list.
    //
    // Either way ONE literal names one integer and one double, which is what makes the forms below
    // a short list.

    /// <summary>2^127: every integral double below it in magnitude converts to <see cref="Int128"/> exactly.</summary>
    private const double TwoTo127 = 170141183460469231731687303715884105728d;

    /// <summary>
    /// The integer <paramref name="value"/> denotes EXACTLY, if it denotes one: any integer type, an
    /// integral double (-0.0 is 0), or numeric text that parses as an integer with
    /// <c>NumberStyles.Any</c> in the invariant culture — <c>'1234567890123456789'</c>, <c>'1e3'</c>,
    /// <c>'5.0'</c>, but not <c>'2.5'</c> and not <c>'1e400'</c>.
    /// </summary>
    public static bool TryReadInteger(object? value, out Int128 integer)
    {
        switch (value)
        {
            case long l:    integer = l;   return true;
            case ulong u:   integer = u;   return true;
            case int i:     integer = i;   return true;
            case uint ui:   integer = ui;  return true;
            case short s16: integer = s16; return true;
            case ushort u16:integer = u16; return true;
            case byte b:    integer = b;   return true;
            case sbyte sb:  integer = sb;  return true;
            case double d:  return TryIntegral(d, out integer);
            case float f:   return TryIntegral(f, out integer);
            case decimal m when decimal.Truncate(m) == m:
                integer = (Int128)m;
                return true;
            case string s:
                return Int128.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out integer);
        }
        integer = 0;
        return false;
    }

    /// <summary>The same of a double, unboxed.</summary>
    public static bool TryIntegral(double d, out Int128 integer)
    {
        if (double.IsInteger(d) && Math.Abs(d) < TwoTo127)
        {
            integer = (Int128)d;
            return true;
        }
        integer = 0;
        return false;
    }

    /// <summary>
    /// The double <paramref name="value"/> reads as: a number converted (the nearest double), numeric
    /// text parsed with <c>NumberStyles.Any</c> in the invariant culture, as the grammar parses a
    /// literal. NaN is a double too — <c>'NaN'</c> parses — and compares by its name alone (<see cref="CompareDouble"/>).
    /// </summary>
    public static bool TryReadDouble(object? value, out double d)
    {
        switch (value)
        {
            case double x:  d = x;   return true;
            case float f:   d = f;   return true;
            case long l:    d = l;   return true;
            case ulong u:   d = u;   return true;
            case int i:     d = i;   return true;
            case uint ui:   d = ui;  return true;
            case short s16: d = s16; return true;
            case ushort u16:d = u16; return true;
            case byte b:    d = b;   return true;
            case sbyte sb:  d = sb;  return true;
            case decimal m: d = (double)m; return true;
            case string s:
                return double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out d);
        }
        d = double.NaN;
        return false;
    }

    /// <summary>How two numbers compare — which is what <c>=</c>, <c>!=</c> and the orderings ask.</summary>
    public enum NumberOrder : sbyte
    {
        /// <summary>Nothing holds, not even "unequal": a side is NaN (but see <see cref="CompareDouble"/>), or reads as no number of its kind.</summary>
        Unordered = -2,
        Less      = -1,
        Equal     = 0,
        Greater   = 1,
        /// <summary>They differ, and no reading at hand can say which is greater.</summary>
        Unequal   = 2,
    }

    /// <summary>
    /// A property's number, <paramref name="value"/>, against what a filter compares it with,
    /// <paramref name="other"/> — a literal — in the property's own terms (see above). Unordered when
    /// <paramref name="value"/> is no number.
    /// </summary>
    public static NumberOrder CompareNumber(object? value, object? other) => value switch
    {
        double d => CompareDouble(d, other),
        float f  => CompareDouble(f, other),
        long or ulong or int or uint or short or ushort or byte or sbyte
                 => TryReadInteger(value, out Int128 integer) ? CompareInteger(integer, other) : NumberOrder.Unordered,
        _        => NumberOrder.Unordered,
    };

    /// <summary>
    /// An INTEGER property's value against <paramref name="other"/>: exactly against what denotes an
    /// integer; against anything else through the double it reads as, which orders the two exactly
    /// whenever it orders them at all. Unboxed, for the scan's numeric road.
    /// </summary>
    public static NumberOrder CompareInteger(Int128 value, object? other)
    {
        if (TryReadInteger(other, out Int128 exact)) return Order(value.CompareTo(exact));
        if (!TryReadDouble(other, out double real)) return NumberOrder.Unordered;
        if (double.IsNaN(real)) return other is string ? NumberOrder.Unequal : NumberOrder.Unordered;

        int c = CompareIntegerWithReal(value, real);
        if (c != 0) return Order(c);

        // Not an integer, so not equal — but its double met this integer's: past 2^52 every double
        // is an integer, and text such as '1234567890123456789.5' rounds onto one. The decimal it
        // reads as is exact to 28 digits, and rounding is monotonic, so a strict answer there is the
        // true one; failing that, the two differ and nothing says which way.
        if (value >= MinDecimal && value <= MaxDecimal
            && (other is decimal m || other is string s && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out m)))
        {
            int dc = ((decimal)value).CompareTo(m);
            if (dc != 0) return Order(dc);
        }
        return NumberOrder.Unequal;
    }

    /// <summary>
    /// A DOUBLE property's value against <paramref name="other"/>, read as the double nearest it:
    /// IEEE order, so -0.0 equals 0. Unboxed, for the scan's numeric road.
    ///
    /// <para>A NaN equals no number, itself included, and differs from none. Its NAME is another matter: an event's JSON
    /// has <c>"NaN"</c> where the value is one, and <c>P = 'NaN'</c> is what "filter by this value" asks for it — true of
    /// a NaN, as <c>P in ['NaN']</c> always was, and <c>P != 'NaN'</c> true of every other number.</para>
    /// </summary>
    public static NumberOrder CompareDouble(double value, object? other)
    {
        if (!TryReadDouble(other, out double o)) return NumberOrder.Unordered;
        if (double.IsNaN(o) && other is string) return double.IsNaN(value) ? NumberOrder.Equal : NumberOrder.Unequal;
        return double.IsNaN(value) || double.IsNaN(o) ? NumberOrder.Unordered
             : Order(value.CompareTo(o));         // -0.0 and 0.0 are equal to CompareTo, as to ==
    }

    /// <summary>
    /// Two PROPERTIES compared with each other (<c>A = B</c>): when both hold numbers, by the exact
    /// numbers they hold, so that <c>A = B</c> and <c>B = A</c> agree whatever their types — an
    /// integer and a double meet only where the double is that very integer. Against anything else
    /// <paramref name="b"/> is read in <paramref name="a"/>'s terms, as a literal would be.
    /// </summary>
    public static NumberOrder CompareProperties(object? a, object? b)
    {
        bool aReal = a is double or float, bReal = b is double or float;
        if (IsIntegerType(a) && bReal)  return CompareIntegerWithDouble(a!, b!);
        if (aReal && IsIntegerType(b))  return Flip(CompareIntegerWithDouble(b!, a!));
        return CompareNumber(a, b);
    }

    private static NumberOrder CompareIntegerWithDouble(object integerValue, object doubleValue)
    {
        TryReadInteger(integerValue, out Int128 integer);
        TryReadDouble(doubleValue, out double d);
        if (double.IsNaN(d)) return NumberOrder.Unordered;
        if (TryIntegral(d, out Int128 whole)) return Order(integer.CompareTo(whole));
        return Order(CompareIntegerWithReal(integer, d));   // a fraction, an infinity, or past 2^127: never 0
    }

    private static bool IsIntegerType(object? value) =>
        value is long or ulong or int or uint or short or ushort or byte or sbyte;

    private static NumberOrder Order(int c) => c < 0 ? NumberOrder.Less : c > 0 ? NumberOrder.Greater : NumberOrder.Equal;

    private static NumberOrder Flip(NumberOrder o) => o switch
    {
        NumberOrder.Less    => NumberOrder.Greater,
        NumberOrder.Greater => NumberOrder.Less,
        _                   => o,
    };

    private static readonly Int128 MinDecimal = (Int128)decimal.MinValue, MaxDecimal = (Int128)decimal.MaxValue;

    /// <summary>
    /// An integer against a double, exactly whenever the answer is not 0. Past 2^127, infinities
    /// included, the double is beyond every integer and its sign decides. Below that, converting the
    /// integer to a double is monotonic, so a strict answer is the true one; 0 means the two doubles
    /// met, which a fraction (always short of 2^52) never does with an integer.
    /// </summary>
    private static int CompareIntegerWithReal(Int128 integer, double real)
        => Math.Abs(real) >= TwoTo127 ? (real > 0 ? -1 : 1) : ((double)integer).CompareTo(real);

    // ── The doubles a number lies between ──────────────────────────────────────

    /// <summary>Up to here, and down to its negative, a double holds every integer.</summary>
    private const long ExactInDouble = 1L << 53;

    /// <summary>
    /// The doubles an integer lies between: the greatest not above it and the least not below it —
    /// the integer itself twice wherever a double holds it. What a page's range of numbers is
    /// kept in (<c>PageIndexFormat</c>) and what a literal is put to it as: each rounded AWAY from
    /// the number, so that a range never loses a number it holds, and a literal never one it
    /// compares with.
    /// </summary>
    public static void DoubleBounds(Int128 integer, out double floor, out double ceiling)
    {
        double nearest = (double)integer;
        if (integer >= -ExactInDouble && integer <= ExactInDouble)
        {
            floor = ceiling = nearest;
            return;
        }
        if (Math.Abs(nearest) >= TwoTo127)   // nothing to convert back into: a step each way holds it
        {
            floor   = Math.BitDecrement(nearest);
            ceiling = Math.BitIncrement(nearest);
            return;
        }

        // Past 2^53 a double is an integer, so converting it back is exact, and tells which side
        // of the integer the conversion fell on.
        var back = (Int128)nearest;
        floor   = back > integer ? Math.BitDecrement(nearest) : nearest;
        ceiling = back < integer ? Math.BitIncrement(nearest) : nearest;
    }

    /// <summary><see cref="DoubleBounds(Int128, out double, out double)"/> of a long: nothing wider than a long for the ones a double holds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void DoubleBounds(long integer, out double floor, out double ceiling)
    {
        if (integer is >= -ExactInDouble and <= ExactInDouble) floor = ceiling = integer;
        else DoubleBounds((Int128)integer, out floor, out ceiling);
    }

    /// <summary>
    /// The doubles a filter's numeric literal lies between; false for what a range cannot be
    /// asked about — a NaN, and whatever is not a number by its own type: text that reads as a
    /// number is compared otherwise (<see cref="CompareNumber"/>).
    /// </summary>
    public static bool TryDoubleBounds(object? literal, out double floor, out double ceiling)
    {
        switch (literal)
        {
            case double d when !double.IsNaN(d):
                floor = ceiling = d;
                return true;

            case float f when !float.IsNaN(f):
                floor = ceiling = f;
                return true;

            case decimal m:
                // Against a double it is read as the double nearest it, against an integer
                // exactly: a step each way holds both readings.
                double nearest = (double)m;
                floor   = Math.BitDecrement(nearest);
                ceiling = Math.BitIncrement(nearest);
                return true;

            case long or ulong or int or uint or short or ushort or byte or sbyte:
                TryReadInteger(literal, out Int128 integer);
                DoubleBounds(integer, out floor, out ceiling);
                return true;

            default:
                floor = ceiling = double.NaN;
                return false;
        }
    }

    // ── Read side: every encoding one literal may legitimately match ──────────

    /// <summary>
    /// Every type-tagged encoding a STORED value can have that the scan's property comparison
    /// (<c>FilterEvaluator</c>'s <c>=</c>) would consider equal to <paramref name="value"/> —
    /// which also covers <c>in</c>, whose textual match is a subset of it. Returns the count
    /// written into <paramref name="forms"/>.
    /// </summary>
    public static int Serialised(object? value, Span<string?> forms)
    {
        // `X = null` matches a MISSING property, which no bucket records, so the literal nil
        // is the only encoding worth probing — Compare short-circuits every cross-type case
        // the moment either side is null.
        if (value is null) { forms[0] = "\0null"; return 1; }

        int n = 0;
        Append(forms, ref n, Serialise(value));

        // A stored STRING is compared against the literal's text, case ignored, so the untagged,
        // invariant spelling always qualifies.
        string text = PlainText(value);
        Append(forms, ref n, text);

        // A stored INTEGER equals the one integer the literal denotes exactly, if it denotes one:
        // its digits, under the tag the builder files an integer of that size with — "\0l" for a
        // long (and "\0i" for an int, an earlier build's tag), bare digits for a uint64 past
        // long.MaxValue. At any magnitude: 2^53 is a double's limit, not a long's.
        if (TryReadInteger(value, out Int128 integer))
        {
            string digits = integer.ToString(CultureInfo.InvariantCulture);
            if (integer >= long.MinValue && integer <= long.MaxValue)
            {
                Append(forms, ref n, "\0l" + digits);
                if (integer >= int.MinValue && integer <= int.MaxValue) Append(forms, ref n, "\0i" + digits);

                // Back-compat: a pre-invariant build wrote the host's minus sign (U+2212 on sv-SE).
                if (integer < 0 && !CultureInfo.CurrentCulture.Equals(CultureInfo.InvariantCulture))
                    Append(forms, ref n, "\0l" + integer.ToString(CultureInfo.CurrentCulture));
            }
            else if (integer > long.MaxValue && integer <= ulong.MaxValue)
            {
                Append(forms, ref n, digits);
            }
        }

        // A stored DOUBLE equals the one double the literal reads as. Zero is two of them: -0.0
        // equals 0, and the builder files it under its own spelling, "-0". A stored NaN is equal to
        // the text that names it, and reads "NaN" to `in`.
        if (TryReadDouble(value, out double d))
        {
            AppendDouble(forms, ref n, d);
            if (d == 0) AppendDouble(forms, ref n, -d);
        }

        // A stored BOOL equals a non-bool literal only when the literal's text names it: 'true'
        // or 'false', in any case. Every other literal equals no bool, so names no bool bucket.
        if (value is not bool)
        {
            if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase))       Append(forms, ref n, "\0true");
            else if (string.Equals(text, "false", StringComparison.OrdinalIgnoreCase)) Append(forms, ref n, "\0false");
        }

        return n;
    }

    /// <summary>A stored double's bucket, a stored float's (an earlier build's tag) when the float
    /// holds the same number, and the bucket a pre-invariant build filed the double under.</summary>
    private static void AppendDouble(Span<string?> forms, ref int n, double d)
    {
        Append(forms, ref n, "\0d" + d.ToString("R", CultureInfo.InvariantCulture));
        float f = (float)d;
        if ((double)f == d)
            Append(forms, ref n, "\0f" + f.ToString("R", CultureInfo.InvariantCulture));

        // Back-compat: a pre-invariant build wrote the host's decimal separator and minus sign.
        if (!CultureInfo.CurrentCulture.Equals(CultureInfo.InvariantCulture))
            Append(forms, ref n, "\0d" + d.ToString("R", CultureInfo.CurrentCulture));
    }

    /// <summary>
    /// Every PLAIN text an index could be holding for a value the scan would accept, where the
    /// value is filed under no bucket and asked for by its text alone — the message template.
    /// </summary>
    public static int Plain(object? value, Span<string?> forms)
    {
        int n = 0;
        string text = PlainText(value);
        Append(forms, ref n, text);

        // A stored integer's digits, and a stored double's round-trip text (both zeros for 0).
        if (TryReadInteger(value, out Int128 integer))
        {
            Append(forms, ref n, integer.ToString(CultureInfo.InvariantCulture));
            if (integer < 0 && !CultureInfo.CurrentCulture.Equals(CultureInfo.InvariantCulture))
                Append(forms, ref n, integer.ToString(CultureInfo.CurrentCulture));   // a pre-invariant build's minus
        }
        if (TryReadDouble(value, out double d))
        {
            AppendDoubleText(forms, ref n, d);
            if (d == 0) AppendDoubleText(forms, ref n, -d);
        }

        // A stored bool is filed as "true"/"false" (folded). The only non-bool literals that
        // equal one are those texts, which the filter finds through the literal's own text above,
        // since it folds case. Nothing else is asked for here, and that is deliberate: a "false"
        // asked on behalf of every literal would pass every page holding a false — see the bool
        // rule in FilterEvaluator.Compare.
        return n;
    }

    private static void AppendDoubleText(Span<string?> forms, ref int n, double d)
    {
        Append(forms, ref n, d.ToString("R", CultureInfo.InvariantCulture));
        if (!CultureInfo.CurrentCulture.Equals(CultureInfo.InvariantCulture))
            Append(forms, ref n, d.ToString("R", CultureInfo.CurrentCulture));
    }

    private static void Append(Span<string?> forms, ref int n, string form)
    {
        for (int i = 0; i < n; i++)
            if (string.Equals(forms[i], form, StringComparison.Ordinal)) return;

        // A form dropped here would be a row lost without a trace, so running out of room throws —
        // the query fails and says so. MaxForms counts the longest list the methods above build,
        // and ValueFormsCoverTheScanTests pins it.
        if (n == forms.Length)
            throw new InvalidOperationException($"IndexValueForms: more than {forms.Length} forms for one value.");
        forms[n++] = form;
    }
}
