using System.Buffers;
using System.Globalization;
using MessagePack;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Query.Tests;

/// <summary>
/// The law the segment index lives by — it may cost a query its acceleration, never its rows —
/// asked of every pairing of a stored value and a literal at once, rather than of the few a bug
/// report happened to name.
///
/// <para>For each stored value one event is indexed by the real <see cref="PageIndexBuilder"/>,
/// as a page of its own. For each literal, whenever the scan pairs the two — <c>P = literal</c>
/// or <c>P in [literal]</c>, through the evaluator's own comparison — the question the literal
/// makes (<see cref="PageIndexQuestion.Build"/>) has to leave that page to read. And the scan
/// has to give the same answers on every host culture, because the index's bytes do not depend
/// on one — which is held here too, section by section.</para>
///
/// <para>The values are the ones that broke it: integers past 2^53 and past long.MaxValue, a
/// double's noise, both zeros, infinities and NaN, bools against text and numbers, and numerals
/// spelled every way the grammar accepts.</para>
/// </summary>
public sealed class ValueFormsCoverTheScanTests
{
    /// <summary>What a property can hold once decoded: msgpack integers arrive as long (or ulong
    /// past long.MaxValue), floats as double.</summary>
    private static readonly object?[] Stored =
    [
        0L, 5L, -5L, 42L, 12345L, 9007199254740991L, 9007199254740992L, 9007199254740993L,
        1234567890123456789L, 1234567890123456790L, long.MaxValue, long.MinValue,
        9223372036854775808UL, ulong.MaxValue - 1, ulong.MaxValue,
        0.0, -0.0, 0.3, 0.1 + 0.2, 12.5, -2.5, -3.25, 5.0, 0.75, 1e20, 1.2345678901234568E18,
        Math.Pow(2, 60), 9007199254740992.0, double.Epsilon, 1e300,
        double.PositiveInfinity, double.NegativeInfinity, double.NaN,
        true, false,
        "5", "05", "12.5", "12,5", "2.5", "-5", "true", "TRUE", "false", "banana", "", "0", "-0",
        "1234567890123456789", "Infinity", "NaN", "1e3", "True",
    ];

    /// <summary>What a filter literal can be: the parser makes a long, a double (when the token
    /// has a point), a bool, or text — a quoted value, or a numeral too big for a long.</summary>
    private static readonly object[] Literals =
    [
        0L, 5L, -5L, 1L, 42L, 12345L, 9007199254740992L, 9007199254740993L,
        1234567890123456789L, 1234567890123456790L, 1234567890123456800L, long.MaxValue, long.MinValue,
        0.0, -0.0, 0.3, 0.30000000000000004, 12.5, -2.5, 5.0, 2.5, 1234567890123456768.0, 1e20,
        true, false,
        "5", "05", " 5 ", "5.0", "+5", "(5)", "1e3", "1,000", "12.5", "12,5", "2.5", "-2.5", "-5",
        "0", "-0", "0.0", "true", "TRUE", "True", "false", "False", " false", "no", "banana", "",
        "1234567890123456789", "1234567890123456789.0", "1.2345678901234568E+18",
        "9223372036854775808", "18446744073709551614", "18446744073709551615",
        "9007199254740993", "0.3", "0.30000000000000004", "Infinity", "-Infinity", "NaN", "1e300",
        "nan", "infinity", "-infinity", "1234567890123456789.5",
    ];

    private static readonly string[] Cultures = ["", "ru-KZ", "sv-SE", "de-DE", "en-US"];

    [Fact]
    public void Every_value_the_scan_pairs_with_a_literal_is_found_by_the_index()
    {
        var misses = new List<string>();
        int asked  = 0;
        foreach (object? stored in Stored)
        {
            byte[] section = InCulture("", () => SectionOf(stored));
            Assert.True(PageIndexSection.TryOpen(section, 1, out var index), "the section does not open");
            var shape = index.Shape;

            foreach (object literal in Literals)
            {
                // The answer the scan gives on an invariant host; the next test holds every other
                // host to the same answer, so the index (written invariantly) owes only this one.
                var (eq, ne, inList) = InCulture("", () => Scan(stored, literal));
                Assert.False(eq && ne, $"{Show(stored)} is both = and != {Show(literal)}");
                if (!eq && !inList) continue;

                // The question is built on the host the query runs on, and a host may spell a
                // number its own way: on every one of them the page has to be left to read.
                foreach (string culture in Cultures)
                {
                    // "P" twice over: the bucket the value is filed in, and the key of the event's
                    // own map it is read through — which lets the section rule a page out for not
                    // having the property at all, and so has to be right as well.
                    var question = InCulture(culture, () => PageIndexQuestion.Build(
                        shape, [("P", literal)], false, null, null, [], [["P"]]));
                    if (question.AsksNothing)
                    {
                        // Asked nothing, the page is read: no row is lost. On an invariant host
                        // every spelling here is one the index can be asked for.
                        if (culture.Length == 0 && !CaseFold.HostDisagreesOnAscii)
                            misses.Add($"{Show(stored)} {(eq ? "=" : "in")} {Show(literal)}: asks the index nothing");
                        continue;
                    }

                    asked++;
                    ulong kept = 0;
                    int left = PageIndexSection.TryOpen(section, 1, out var opened)
                        ? opened.Narrow(question, new Span<ulong>(ref kept))
                        : -1;
                    if (left != 1 || kept != 1)
                        misses.Add($"{Show(stored)} {(eq ? "=" : "in")} {Show(literal)} under '{culture}': the page was ruled out");
                }
            }
        }
        Assert.True(misses.Count == 0, "the index lost rows the scan matches:\n" + string.Join("\n", misses));
        Assert.True(CaseFold.HostDisagreesOnAscii || asked > Stored.Length, $"only {asked} questions were asked of a page");
    }

    /// <summary>
    /// …and the question is not one that keeps every page whatever it holds: of the literals the
    /// scan pairs with NO stored value of a page, the filter rules most out. A filter errs
    /// towards reading, so it is most and not all.
    /// </summary>
    [Fact]
    public void A_literal_the_scan_pairs_with_nothing_is_mostly_ruled_out()
    {
        if (CaseFold.HostDisagreesOnAscii) return;      // such a host asks the index nothing at all

        int unpaired = 0, ruledOut = 0;
        foreach (object? stored in Stored)
        {
            byte[] section = InCulture("", () => SectionOf(stored));
            foreach (object literal in Literals)
            {
                var (eq, _, inList) = InCulture("", () => Scan(stored, literal));
                if (eq || inList) continue;

                unpaired++;
                if (InCulture("", () => PageSectionProbe.PagesHolding(section, 1, "P", literal)).Length == 0) ruledOut++;
            }
        }
        Assert.True(ruledOut * 10 >= unpaired * 9, $"{ruledOut} of {unpaired} literals no row matches were ruled out");
    }

    /// <summary>
    /// The section's bytes are the same on every host: a number is filed by one spelling,
    /// whatever the culture of the server that wrote it — so a question may be built on another.
    /// </summary>
    [Fact]
    public void The_section_is_the_same_bytes_on_every_host()
    {
        foreach (object? stored in Stored)
        {
            byte[] invariant = InCulture("", () => SectionOf(stored));
            foreach (string culture in Cultures)
                Assert.True(invariant.AsSpan().SequenceEqual(InCulture(culture, () => SectionOf(stored))),
                    $"the section of {Show(stored)} differs under '{culture}'");
        }
    }

    /// <summary>
    /// <c>A = B</c> and <c>B = A</c> agree for every pair of stored numbers: two properties compare
    /// by the numbers they hold, whatever their types.
    /// </summary>
    [Fact]
    public void Two_stored_numbers_compare_the_same_either_way_round()
    {
        var odd = new List<string>();
        foreach (object? a in Stored)
            foreach (object? b in Stored)
            {
                if (a is string or bool || b is string or bool) continue;    // the text and bool roads come first
                var ab = IndexValueForms.CompareProperties(a, b);
                var ba = IndexValueForms.CompareProperties(b, a);
                var flipped = ba switch
                {
                    IndexValueForms.NumberOrder.Less    => IndexValueForms.NumberOrder.Greater,
                    IndexValueForms.NumberOrder.Greater => IndexValueForms.NumberOrder.Less,
                    _                                   => ba,
                };
                if (ab != flipped) odd.Add($"{Show(a)} vs {Show(b)}: {ab}, the other way round {ba}");
            }
        Assert.True(odd.Count == 0, string.Join("\n", odd));
    }

    [Fact]
    public void The_scan_gives_the_same_answer_on_every_host()
    {
        var differ = new List<string>();
        foreach (object? stored in Stored)
            foreach (object literal in Literals)
            {
                var invariant = InCulture("", () => Scan(stored, literal));
                foreach (string culture in Cultures)
                {
                    var here = InCulture(culture, () => Scan(stored, literal));
                    if (here != invariant)
                        differ.Add($"{Show(stored)} vs {Show(literal)} under {culture}: (=, !=, in) {here}, invariant {invariant}");
                }
            }
        Assert.True(differ.Count == 0, string.Join("\n", differ));
    }

    /// <summary>
    /// A stored scalar's text — what <c>contains</c>, <c>like</c> and <c>in</c> read — is the text
    /// the index cut into trigrams, on every host: asked for by that text, its page is left to read.
    /// </summary>
    [Fact]
    public void A_stored_scalar_reads_as_the_text_the_index_holds()
    {
        int asked = 0;
        foreach (string culture in Cultures)
            InCulture(culture, () =>
            {
                foreach (object? stored in Stored)
                {
                    if (stored is null) continue;
                    string text = IndexValueForms.PlainText(stored);
                    Assert.True(FilterEvaluator.InValues(stored, [text]), $"{Show(stored)} does not read as \"{text}\" under '{culture}'");

                    if (text.Length < 3 || stored is string) continue;
                    byte[] section = SectionOf(stored);
                    Assert.True(PageIndexSection.TryOpen(section, 1, out var index), "the section does not open");
                    var question = PageIndexQuestion.Build(index.Shape, [], false, null, null, [("P", text)]);
                    if (question.AsksNothing) continue;         // the page is read: nothing to lose

                    asked++;
                    ulong kept = 0;
                    Assert.True(index.Narrow(question, new Span<ulong>(ref kept)) == 1 && kept == 1,
                        $"the page index has no \"{text}\" for {Show(stored)} under '{culture}'");
                }
                return 0;
            });
        Assert.True(CaseFold.HostDisagreesOnAscii || asked > 0, "no text was asked of a page");
    }

    /// <summary>
    /// The form lists stay inside <see cref="IndexValueForms.MaxForms"/> — running out throws —
    /// with the margin its comment claims, in the cultures that add spellings.
    /// </summary>
    [Fact]
    public void The_form_lists_fit_their_buffer()
    {
        int most = 0, mostPlain = 0;
        foreach (string culture in Cultures)
            InCulture(culture, () =>
            {
                foreach (object literal in Literals)
                {
                    IndexValueForms.Buffer buf = default;
                    most      = Math.Max(most, IndexValueForms.Serialised(literal, buf));
                    mostPlain = Math.Max(mostPlain, IndexValueForms.Plain(literal, buf));
                }
                return 0;
            });
        Assert.Equal(8, most);       // a zero literal where the culture spells -0 its own way
        Assert.True(mostPlain <= 4, $"Plain built {mostPlain} forms");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static (bool Eq, bool Ne, bool In) Scan(object? stored, object literal) =>
        (FilterEvaluator.CompareValues(stored, literal, CompareOp.Eq),
         FilterEvaluator.CompareValues(stored, literal, CompareOp.Ne),
         FilterEvaluator.InValues(stored, [literal]));

    private static T InCulture<T>(string culture, Func<T> body)
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try { return body(); }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    private static string Show(object? v) => v switch
    {
        null     => "null",
        string s => $"'{s}'",
        double d => d.ToString("R", CultureInfo.InvariantCulture) + "d",
        _        => $"{v} ({v.GetType().Name})",
    };

    /// <summary>
    /// The page section over one event carrying <c>P</c> = <paramref name="value"/>: a group of
    /// one page, written the way a flush writes one.
    /// </summary>
    private static byte[] SectionOf(object? value)
    {
        var buf = new ArrayBufferWriter<byte>(64);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(1);
        w.Write("P");
        switch (value)
        {
            case null:     w.WriteNil(); break;
            case long l:   w.Write(l);   break;
            case ulong u:  w.Write(u);   break;
            case double d: w.Write(d);   break;
            case bool b:   w.Write(b);   break;
            case string s: w.Write(s);   break;
            default: throw new ArgumentException(value.GetType().Name);
        }
        w.Flush();

        var pool = new StringInternPool();
        using var hot = new HotTierSegment(4, 1024 * 1024);
        Assert.True(hot.TryWrite(new LogEventHeader
        {
            Id                       = new EventId(0u, 0u).RawValue,
            TimestampUtcTicks        = new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.Zero).UtcTicks,
            Level                    = LogLevel.Warning,
            MessageTemplatePoolIndex = pool.Intern("settle"),
            ServiceNamePoolIndex     = pool.Intern("Ledger.API"),
        }, buf.WrittenSpan, "settle", default));

        return PageSectionProbe.OneRowAPage(hot, pool);
    }
}
