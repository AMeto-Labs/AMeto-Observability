using System.Buffers;
using System.Globalization;
using System.Text;
using Ameto.Columnar;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// WHAT A SPAN SAYS DOES NOT DEPEND ON THE CULTURE OF WHO WROTE IT OR OF WHO ASKS (issue #86).
///
/// <para>A number is compared as its invariant text. Written with the comma of ru-KZ, or with the minus of sv-SE,
/// which is not the hyphen, it was not found by a reader of another culture, nor, once it was flushed, by the
/// writer's own. So a page of the same spans is the same bytes under every culture, its index lets through every
/// question the page has an answer to, and a value a record holds as a boxed object is asked before the flush as it
/// is after it.</para>
///
/// <para>The texts the values are asked by are the framework's invariant ones and not the product's, so that the
/// product is held against something it did not write.</para>
/// </summary>
public sealed class SpanCultureTests(ITestOutputHelper log) : IDisposable
{
    private const int Page = 512;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ameto-culture-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDataDirectory.Delete(_root);

    private static T Under<T>(string culture, Func<T> body)
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try { return body(); }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    private static void Under(string culture, Action body) => Under(culture, () => { body(); return 0; });

    // ── Every value there is ────────────────────────────────────────────────

    /// <summary>
    /// Every value is written into a page under the culture and without one, and asked for by its text as it is, in
    /// capitals and in small letters: the page is the same, its index does not rule it out, and the columns select the
    /// value where the comparison of the span itself does, whether the span has its map or a dictionary.
    /// </summary>
    [Theory]
    [InlineData("ru-KZ")]
    [InlineData("en-US")]
    [InlineData("sv-SE")]
    [InlineData("")]
    public void Every_value_is_found_by_its_invariant_text(string culture)
    {
        int asked = 0, found = 0;
        var values = Values().ToArray();
        foreach (var chunk in values.Chunk(Page))
        {
            var spans = chunk.Select(static (v, i) => new SpanRecord
            {
                TraceId = new TraceId(1, 2), SpanId = new SpanId((ulong)i + 1), Name = "op", ServiceName = "svc", AttributesBytes = One("x", v.Value),
            }).ToArray();
            using var plain = Under("", () => new SpanColumnFilterTests.OnePage(spans));
            using var page  = Under(culture, () => new SpanColumnFilterTests.OnePage(spans));
            Assert.Equal(plain.PageBytes, page.PageBytes);
            Assert.Equal(plain.IndexBytes, page.IndexBytes);

            Under(culture, () =>
            {
                for (int i = 0; i < spans.Length; i++)
                foreach (string literal in new[] { chunk[i].Text, chunk[i].Text.ToUpperInvariant(), chunk[i].Text.ToLowerInvariant() })
                {
                    var  ask     = new AttributePredicate("x", TraceQLOp.Eq, TraceQLValue.FromString(literal));
                    bool matches = ask.Evaluate(spans[i]) == true;
                    string what  = $"{Show(chunk[i].Value)} asked for as \"{literal}\"";
                    Assert.True(matches || !ReferenceEquals(literal, chunk[i].Text), $"{what}: not equal to its own text");
                    Assert.True(matches == (ask.Evaluate(Decoded(spans[i])) == true), $"{what}: the map and the dictionary differ");

                    using var filter = new SpanColumnFilter(ask);
                    Assert.True(!matches || filter.May(in page.Entry, page.Index), $"{what}: its page is ruled out");
                    Assert.True(matches == SpanColumnFilterTests.Kept(filter, page.Page).AsSpan().Contains(i), $"{what}: the columns say {!matches}");
                    asked++;
                    if (matches) found++;
                }
            });
        }
        log.WriteLine($"'{culture}': {values.Length:N0} values, {asked:N0} questions, {found:N0} with an answer");
        Assert.True(values.Length > 10_000);

        static SpanRecord Decoded(SpanRecord s) => new() { TraceId = s.TraceId, SpanId = s.SpanId, Name = s.Name, ServiceName = s.ServiceName, Attributes = SpanAttributeBlob.Decode(s.AttributesBytes) };
    }

    /// <summary>Under ru-KZ <c>{ .ratio = "0,375" }</c> once matched and <c>"0.375"</c> did not; under sv-SE the minus was U+2212.</summary>
    [Fact]
    public void A_number_is_compared_as_its_invariant_text_under_every_culture()
    {
        byte[] ratio = One("ratio", 0.375), skew = One("skew", -3L);
        foreach (string culture in new[] { "ru-KZ", "en-US", "sv-SE", "" })
            Under(culture, () =>
            {
                Assert.True (Matches("{ .ratio = \"0.375\" }", ratio), culture);
                Assert.False(Matches("{ .ratio = \"0,375\" }", ratio), culture);
                Assert.True (Matches("{ .ratio = 0.375 }",     ratio), culture);
                Assert.True (Matches("{ .skew = \"-3\" }",     skew),  culture);
                Assert.False(Matches("{ .skew = \"\u22123\" }", skew), culture);
            });

        static bool? Matches(string query, byte[] map) =>
            TraceQLParser.Parse(query).Evaluate(new SpanRecord { TraceId = new TraceId(1, 2), SpanId = new SpanId(3), Name = "op", ServiceName = "svc", AttributesBytes = map });
    }

    // ── Files ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The issue as it was: written by a server of ru-KZ, asked by others. Three pages, of which the first has what is
    /// asked for: one page is read, and every span is found.
    /// </summary>
    [Theory]
    [InlineData("en-US")]
    [InlineData("sv-SE")]
    [InlineData("ru-KZ")]
    public void A_file_written_under_one_culture_answers_in_full_under_another(string reader)
    {
        using var engine = Written("ru-KZ", i => i % 64 == 7
            // Without a map: a record that has a dictionary is written by what is in it.
            ? Record(i, new() { ["backoff.seconds"] = i < Page ? 0.375f : 0.5f, ["clock.skew"] = i < Page ? -3 : 7 })
            : Record(i, null, One(i < Page
                ? [("sampling.ratio", 0.375), ("clock.skew", -3L), ("jitter", 0.1f), ("backoff.seconds", 0.375), ("db.system", "mssql"), ("place", "ΟΔΌΣ")]
                : [("sampling.ratio", 0.5), ("clock.skew", 7L), ("jitter", 0.5f), ("backoff.seconds", 0.5), ("db.system", "postgresql"), ("place", "Αθήνα")])));
        Under(reader, () =>
        {
            foreach (string query in new[]
                     {
                         "{ .sampling.ratio = \"0.375\" }", "{ .sampling.ratio = 0.375 }", "{ .sampling.ratio < 0.4 }", "{ .clock.skew = \"-3\" }", "{ .clock.skew < 0 }",
                         "{ .jitter = \"0.10000000149011612\" }", "{ .backoff.seconds = \"0.375\" }", "{ .db.system = \"MSSQL\" }", "{ .place = \"οδός\" }",
                     })
                Assert.Equal(1, PagesReadFor(engine, query));
        });
    }

    /// <summary>
    /// A record may hold a value MessagePack has no type for: a date, a decimal, an unsigned number past what a
    /// <c>long</c> holds. It is stored as its invariant text, a <c>float</c> as the double it is, and the record not
    /// yet flushed is asked as it will be stored: the same is true, false and unknown of a span before and after.
    /// </summary>
    [Theory]
    [InlineData("ru-KZ")]
    [InlineData("sv-SE")]
    [InlineData("en-US")]
    public void Every_boxed_value_answers_the_same_before_the_flush_and_after(string culture)
    {
        (string Key, object Asked, object Other)[] values =
        [
            ("f",  0.1f, 0.5f), ("s", (short)3, (short)4), ("b", (byte)7, (byte)8), ("i", 4, 5), ("sb", (sbyte)-5, (sbyte)5), ("u", 9u, 10u), ("ul", ulong.MaxValue, 12UL), ("m", 2.5m, 3.5m),
            ("when", new DateTime(2026, 9, 24, 12, 0, 0, DateTimeKind.Utc), new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc)),
        ];
        string[] queries =
        [
            "{ .f = \"0.10000000149011612\" }", "{ .f = \"0.1\" }", "{ .f > 0.09 }", "{ .f = 0.1 }", "{ .s = 3 }", "{ .s = \"3\" }", "{ .b = 7 }", "{ .b = \"7\" }", "{ .i = 4 }", "{ .i = \"4\" }",
            "{ .sb < 0 }", "{ .sb = \"-5\" }", "{ .u = 9 }", "{ .u = \"9\" }", "{ .ul > 100 }", "{ .ul = \"18446744073709551615\" }", "{ .m = 2.5 }", "{ .m = \"2.5\" }", "{ !(.m = 2.5) }",
            "{ .when = \"" + ((IFormattable)values[^1].Asked).ToString(null, CultureInfo.InvariantCulture) + "\" }",
        ];
        SpanRecord Boxed(int i) => Record(i, values.ToDictionary(static v => v.Key, v => (object?)(i < Page ? v.Asked : v.Other), StringComparer.Ordinal));

        using var engine = Written(culture, Boxed);
        Under(culture, () =>
        {
            var hot     = Enumerable.Range(0, 3 * Page).Select(Boxed).ToArray();
            var flushed = TraceReadStore.Scan(engine, TruePredicate.Instance).ToArray();
            Assert.Equal(hot.Length, flushed.Length);
            foreach (string query in queries)
            {
                var ask = TraceQLParser.Parse(query);
                var (before, after) = (Tally(ask, hot), Tally(ask, flushed));
                Assert.True(before == after, $"{query}: {before} before the flush, {after} after");
                if (before.True > 0) Assert.Equal(before.True / Page, PagesReadFor(engine, query));
            }
        });

        static (int True, int False, int Unknown) Tally(SpanPredicate ask, SpanRecord[] spans) =>
            (spans.Count(s => ask.Evaluate(s) == true), spans.Count(s => ask.Evaluate(s) == false), spans.Count(s => ask.Evaluate(s) is null));
    }

    private static SpanRecord Record(int i, Dictionary<string, object?>? attributes, byte[]? map = null) => new()
    {
        TraceId = new TraceId(0x86, (ulong)i + 1), SpanId = new SpanId((ulong)i + 1), StartTimeUnixNano = TraceReadStore.BaseNano + i * 1_000L,
        DurationNanos = 1_000_000, Name = "op", ServiceName = "svc", Attributes = attributes, AttributesBytes = map,
    };

    /// <summary>A store over one file of three pages, written under <paramref name="culture"/>.</summary>
    private TraceStorageEngine Written(string culture, Func<int, SpanRecord> span)
    {
        string dir = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        Under(culture, () =>
        {
            using var store = new SpanSegmentStore(dir, pools: null, new UnreadableRegionLog(), NullLogger.Instance) { PageSize = new PageSize(Page, 1 << 20) };
            store.Load();
            var file = store.Write(Enumerable.Range(0, 3 * Page).Select(span).ToArray().InMemory());
            store.Add(file);
            Assert.Equal(3, file.Pages.Length);
        });
        var engine = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        engine.LoadColdSegments();
        return engine;
    }

    private int PagesReadFor(TraceStorageEngine engine, string query)
    {
        var (found, truth, pages) = TraceReadStore.Selects(engine, TraceQLParser.Parse(query));
        log.WriteLine($"{CultureInfo.CurrentCulture.Name,-5} {query,-40} {truth} spans, found {found}, {pages} of 3 pages read");
        Assert.True(truth > 0, $"{query}: the file holds no answer");
        Assert.True(found == truth, $"{query}: {truth - found} of {truth} spans are lost");
        return pages;
    }

    // ── The values ────────────────────────────────────────────────────────

    /// <summary>Values of every kind a map holds, each with the text it is equal to. A <c>byte[]</c> is a text that is not UTF-8.</summary>
    private static IEnumerable<(object Value, string Text)> Values()
    {
        var rng = new Random(86);

        long[] longs = [0, 1, -1, -3, 7, 42, 1433, 1_000_000, -1_000_000, int.MinValue, int.MaxValue, long.MinValue, long.MaxValue, long.MinValue + 1];
        foreach (long l in longs.Concat(Enumerable.Range(0, 2_000).Select(_ => rng.NextInt64(long.MinValue, long.MaxValue) >> rng.Next(64))))
            yield return (l, l.ToString(CultureInfo.InvariantCulture));

        double[] doubles =
        [
            0.0, -0.0, 0.375, -0.375, 0.1, 1.0 / 3, 0.5, 2.5, 12.5, 1e21, -1e21, 1e-21, 1e-7, 1e15, 1e16, 123456789.125, 1433.0, double.Epsilon, -double.Epsilon,
            BitConverter.Int64BitsToDouble(0x000F_FFFF_FFFF_FFFF), BitConverter.Int64BitsToDouble(0x0010_0000_0000_0000),       // the largest subnormal, the smallest normal
            double.MaxValue, double.MinValue, double.NaN, double.PositiveInfinity, double.NegativeInfinity,
            BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_0001), BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8_0000_0000_0000)),   // a NaN with a payload, a negative one
            0.1f, 0.25f, float.MaxValue, float.Epsilon,
        ];
        foreach (double d in doubles
                     .Concat(Enumerable.Range(0, 5_000).Select(_ => BitConverter.Int64BitsToDouble(rng.NextInt64(long.MinValue, long.MaxValue))))
                     .Concat(Enumerable.Range(0, 2_000).Select(_ => rng.Next(-1_000_000, 1_000_000) / Math.Pow(10, rng.Next(0, 9)))))
            yield return (d, d.ToString("R", CultureInfo.InvariantCulture));

        yield return (true,  "True");
        yield return (false, "False");

        string[] strings =
        [
            "", "mssql", "MSSQL", "Москва", "МОСКВА", "ΟΔΌΣ", "οδός", "Σίσυφος", "µs", "μs", "12345", "-3", "0,375", "0.375", "\u22123", "NaN", "Infinity", "∞", "Ünïcödé", "日本語", "😀 emoji",
            "İstanbul", "ısı", "ǅemal", "straße", "ﬀ", "\u212A", "ſ", "ᲂ", "\uFFFD", "tab\tnew\nline", "quote\"back\\slash",
        ];
        foreach (string s in strings) yield return (s, s);

        const string letters = "abcXYZ0123456789-.,+eE ёЁжЖщЩоОсСтТвВдДъЪσΣςμµβϐθϑπϖκϰρϱφϕεϵſsSİıiIkKKßẞǄǅǆ";
        string[] astral = ["😀", "𐐀", "𐐨", "𞤀", "𞤢", "𑢠", "𑣀"];
        var text = new StringBuilder();
        for (int i = 0; i < 3_000; i++)
        {
            text.Clear();
            for (int n = rng.Next(16); n > 0; n--)
                if (rng.Next(10) == 0) text.Append(astral[rng.Next(astral.Length)]);
                else text.Append(letters[rng.Next(letters.Length)]);
            yield return (text.ToString(), text.ToString());
        }

        for (int i = 0; i < 1_000; i++)
        {
            var bytes = new byte[rng.Next(1, 12)];
            rng.NextBytes(bytes);
            yield return (bytes, Encoding.UTF8.GetString(bytes));
        }
    }

    private static byte[] One(string key, object value) => One([(key, value)]);

    private static byte[] One((string Key, object Value)[] pairs)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        var writer = new MessagePackWriter(buffer);
        writer.WriteMapHeader(pairs.Length);
        foreach (var (key, value) in pairs)
        {
            writer.Write(key);
            switch (value)
            {
                case long l:     writer.Write(l); break;
                case double d:   writer.Write(d); break;
                case float f:    writer.Write(f); break;
                case bool b:     writer.Write(b); break;
                case string s:   writer.Write(s); break;
                case byte[] raw: writer.WriteString(raw); break;
                default: throw new ArgumentOutOfRangeException(nameof(pairs), value, null);
            }
        }
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static string Show(object value) => value switch
    {
        byte[] bytes => "UTF-8 " + Convert.ToHexString(bytes),
        double d     => $"double {BitConverter.DoubleToInt64Bits(d):X16} ({d.ToString("R", CultureInfo.InvariantCulture)})",
        string s     => $"\"{s}\"",
        _            => $"{value.GetType().Name} {Convert.ToString(value, CultureInfo.InvariantCulture)}",
    };
}
