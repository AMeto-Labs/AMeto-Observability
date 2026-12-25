using System.Buffers;
using System.Text;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;

namespace Ameto.Indexing.Tests;

/// <summary>
/// A text longer than a window (<see cref="PageIndexBuilder.TextWindow"/>) is folded, hashed and
/// cut into grams a window at a time. What the page is left with must be what the text would
/// have left whole — a term, a trigram or a kept gram that differed would be a row a filter
/// loses — and what the builder holds for it must be a window's worth, not the text's.
/// </summary>
public sealed class PageIndexLargeTextTests
{
    // ── The hash of bytes given in parts ─────────────────────────────────────

    /// <summary>
    /// Every length around the eight bytes the hash takes at a time, parted every way a text can
    /// be: into single bytes, into parts that end inside a word, with empty parts between.
    /// </summary>
    [Fact]
    public void BytesGivenInPartsHashAsTheSameBytesGivenWhole()
    {
        var rng = new Random(20261219);
        for (int length = 0; length <= 200; length++)
        {
            byte[] bytes = new byte[length];
            rng.NextBytes(bytes);
            ulong whole = PageIndexFormat.Value(bytes);

            for (int round = 0; round < 12; round++)
            {
                var hash = PageIndexFormat.ValueOf(length);
                int most = round == 0 ? 1 : 1 + rng.Next(20);
                for (int at = 0; at < length;)
                {
                    int take = Math.Min(length - at, rng.Next(most + 1));   // an empty part now and then
                    hash.Append(bytes.AsSpan(at, take));
                    at += take;
                }
                Assert.True(whole == hash.Finish(), $"{length} bytes in parts of {most} at most hash otherwise than whole");
            }
        }

        // A length that is announced is part of the hash: the same bytes announced one longer differ.
        byte[] one = [1, 2, 3, 4, 5, 6, 7, 8, 9];
        var announced = PageIndexFormat.ValueOf(one.Length + 1);
        announced.Append(one);
        Assert.NotEqual(PageIndexFormat.Value(one), announced.Finish());
    }

    // ── The windows leave what the whole text would ──────────────────────────

    /// <summary>
    /// The same rows indexed with a window no text reaches, and with windows small enough that
    /// every long text is parted many times: the two sections are the same bytes. The rows hold
    /// every road a long text takes into the index — a property's value (asked whole and searched
    /// in), an exception's type and message, a template, a service — in ASCII, in text whose
    /// scalars take two, three and four bytes so that a window's end falls inside them, and in
    /// bytes that are not UTF-8 at all. The gram shapes are the default and the two ends of what
    /// the format allows, the widest run of grams being most of a small window.
    /// </summary>
    [Theory]
    [InlineData(128, 5,  8)]
    [InlineData(129, 5,  8)]
    [InlineData(130, 5,  8)]
    [InlineData(131, 5,  8)]
    [InlineData(257, 5,  8)]
    [InlineData(999, 5,  8)]
    [InlineData(128, 8, 64)]
    [InlineData(200, 8, 64)]
    [InlineData(128, 4,  1)]
    public void ALongTextLeavesInThePageWhatItWouldHaveLeftWhole(int window, int gramLength, int gramWindow)
    {
        var options = new PageIndexOptions { GramLength = gramLength, GramWindow = gramWindow };
        var pages   = LongTexts(new Random(window * 31 + gramWindow));

        byte[] whole  = Build(pages, options, int.MaxValue);
        byte[] parted = Build(pages, options, window);

        Assert.True(whole.AsSpan().SequenceEqual(parted),
                    $"a window of {window} left another section than the texts whole ({parted.Length} B against {whole.Length} B)");
    }

    /// <summary>
    /// The lengths at which a text first has a second window, and the second first has more than
    /// what the first left it (<c>GramWindow + GramLength - 2</c> characters): every length from
    /// two under a window to three past that, and the same around two windows. A page a row,
    /// so that a text's entries are a filter of their own; one byte a character and two, a
    /// value, an exception's message and a template.
    /// </summary>
    [Theory]
    [InlineData(128, 5,  8)]
    [InlineData(128, 8, 64)]
    [InlineData(128, 4,  1)]
    public void ATextJustLongerThanAWindowLeavesWhatItWouldHaveLeftWhole(int window, int gramLength, int gramWindow)
    {
        var options = new PageIndexOptions { GramLength = gramLength, GramWindow = gramWindow };
        int overlap = gramWindow + gramLength - 2;
        var rng     = new Random(window + gramWindow);
        var pages   = new List<Row[]>();
        foreach (int windows in (int[])[1, 2])
            for (int length = windows * window - 2; length <= windows * window + overlap + 3; length++)
            {
                pages.Add([new Row(Props(("Body", Letters(rng, length))))]);
                pages.Add([new Row(Props(("Body", Cyrillic(rng, (length + 1) / 2))))]);   // as many bytes, or one more
                pages.Add([new Row(Exception: ExceptionShapes.MapBytes(("type", "T"), ("msg", Letters(rng, length))))]);
                pages.Add([new Row(Template: Letters(rng, length))]);
            }

        byte[] whole  = Build([.. pages], options, int.MaxValue);
        byte[] parted = Build([.. pages], options, window);
        Assert.True(PageIndexSection.TryOpen(whole, pages.Count, out var a));
        Assert.True(PageIndexSection.TryOpen(parted, pages.Count, out var b));
        for (int p = 0; p < pages.Count; p++)
            Assert.True(a.FiltersOf(p, out _, out _, out _).SequenceEqual(b.FiltersOf(p, out _, out _, out _)),
                        $"page {p} (a text of about {(p / 4 < overlap + 6 ? window : 2 * window) - 2 + p / 4 % (overlap + 6)}): a window of {window} left other filters than the text whole");
        Assert.True(whole.AsSpan().SequenceEqual(parted));
    }

    /// <summary>
    /// And what it leaves answers a question: a text that lies across the end of a window is found
    /// in its page and in no other, and a long value asked for whole is found by its hash.
    /// </summary>
    [Fact]
    public void ATextAcrossTheEndOfAWindowIsFound_AndALongValueIsFoundWhole()
    {
        const int Window = 128;
        var rng  = new Random(5);
        string a = Letters(rng, 3_000), b = Letters(rng, 3_000);
        string across = a.Substring(Window - 10, 24);   // 14 units into the second window
        Assert.DoesNotContain(across, b, StringComparison.OrdinalIgnoreCase);

        using var builder = new PageIndexBuilder { Window = Window };
        Add(builder, 0, new Row(Props(("Body", a))));
        builder.EndPage();
        Add(builder, 1, new Row(Props(("Body", b))));
        builder.EndPage();
        byte[] section = builder.Serialise();

        Assert.True(PageIndexSection.TryOpen(section, 2, out var index));
        Assert.Equal([0], Held(index, PageIndexQuestion.Build(index.Shape, [], false, null, null, [(string.Empty, across)], null)));
        Assert.Equal([0], Held(index, PageIndexQuestion.Build(index.Shape, [("Body", a)], false, null, null, [], null)));
        Assert.Equal([1], Held(index, PageIndexQuestion.Build(index.Shape, [("Body", b.ToLowerInvariant())], false, null, null, [], null)));
    }

    /// <summary>
    /// An exception's type that is not UTF-8 is filed as the type an event reads: U+FFFD for every
    /// invalid sequence. Nothing transcodes it on the way — the fold a term is hashed from reads
    /// ill-formed bytes by the same rule — so rows that bring the bytes and rows that bring the
    /// text they decode to leave the same section, and a question about the decoded type finds
    /// its page. Short types and types of several windows, outer and inner.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    [InlineData(700)]
    [InlineData(40_000)]
    public void AnIllFormedExceptionTypeIsFiledAsTheTypeAnEventReads(int length)
    {
        var rng = new Random(length);
        for (int round = 0; round < 20; round++)
        {
            byte[] raw   = IllFormed(rng, length + round), inner = IllFormed(rng, length / 2 + 1 + round);
            string reads = Encoding.UTF8.GetString(raw), innerReads = Encoding.UTF8.GetString(inner);

            Row[][] asSent = [[new Row(Exception: ExceptionShapes.MapBytes(("type", Str(raw)), ("msg", "m"), ("inner", ExceptionShapes.MapBytes(("type", Str(inner))))))], [new Row()]];
            Row[][] asRead = [[new Row(Exception: ExceptionShapes.MapBytes(("type", reads), ("msg", "m"), ("inner", ExceptionShapes.MapBytes(("type", innerReads)))))], [new Row()]];

            byte[] section = Build(asSent, PageIndexOptions.Default, PageIndexBuilder.TextWindow);
            Assert.True(section.AsSpan().SequenceEqual(Build(asRead, PageIndexOptions.Default, PageIndexBuilder.TextWindow)),
                        $"a type of {raw.Length} ill-formed bytes is filed otherwise than the text it reads as");

            Assert.True(PageIndexSection.TryOpen(section, 2, out var index));
            Assert.Equal([0], Held(index, PageIndexQuestion.Build(index.Shape, [("@x.type", reads)], false, null, null, [], null)));
            Assert.Equal([0], Held(index, PageIndexQuestion.Build(index.Shape, [("@x.inner.type", innerReads)], false, null, null, [], null)));
        }
    }

    // ── What the builder holds for a long text ───────────────────────────────

    /// <summary>
    /// What indexing one long text may allocate: the builder's own tables and a window's scratch,
    /// whatever the text's length. Read at 250 to 340 KB for the texts below; a scratch that
    /// grew with the text would be megabytes — a quarter of the shortest of them is 1 MB.
    /// </summary>
    private const int WindowScratch = 768 * 1024;

    /// <summary>
    /// A text of megabytes is indexed in scratch of a window. Folding and cutting it whole took a
    /// unit a character and eight bytes a gram — eleven times the text allocated for one value,
    /// and twice that when the next was a byte longer. The text repeats itself, so the page's own
    /// sets of grams stay small and what is read is the scratch.
    /// </summary>
    [Theory]
    [InlineData("the quick brown fox jumps over the lazy dog ")]
    [InlineData("съешь же ещё этих мягких французских булок ")]
    public void ALongValueIsIndexedInScratchOfAWindow(string sentence)
    {
        const int Bytes = 4 * 1024 * 1024;
        var text = new StringBuilder(Bytes);
        while (Encoding.UTF8.GetByteCount(sentence) * (text.Length / sentence.Length) < Bytes) text.Append(sentence);
        byte[] props = Props(("Body", text.ToString()));
        byte[] error = ExceptionShapes.MapBytes(("type", "System.InvalidOperationException"), ("msg", text.ToString()));
        Assert.True(props.Length >= Bytes);

        Index(props, error);   // the JIT, and the pools' first arrays

        var readings = AllocationWindows.Measure(WindowScratch, _ => Index(props, error));
        Assert.True(readings.Fewest < WindowScratch,
                    $"indexing a value and an exception message of {props.Length:N0} bytes allocated {readings}: more than a window's scratch");

        static void Index(byte[] props, byte[] error)
        {
            using var builder = new PageIndexBuilder();
            var ev = new SegmentEventRef(1, 1, LogLevel.Error, 0, 0, 0, "request failed", null, props, error);
            builder.Add(0, in ev);
            builder.EndPage();
        }
    }

    /// <summary>A template of megabytes, likewise: it is a string already, and is not folded into another of its length.</summary>
    [Fact]
    public void ALongTemplateIsIndexedInScratchOfAWindow()
    {
        const int Units = 2 * 1024 * 1024;
        var text = new StringBuilder(Units);
        while (text.Length < Units) text.Append("order {OrderId} shipped to {City} 🚚 ");
        string template = text.ToString();

        Index(template);

        var readings = AllocationWindows.Measure(WindowScratch, _ => Index(template));
        Assert.True(readings.Fewest < WindowScratch,
                    $"indexing a template of {template.Length:N0} units allocated {readings}: more than a window's scratch");

        static void Index(string template)
        {
            using var builder = new PageIndexBuilder();
            var ev = new SegmentEventRef(1, 1, LogLevel.Information, 0, 0, 0, template, null, EmptyMap);
            builder.Add(0, in ev);
            builder.EndPage();
        }
    }

    // ── Fixture ──────────────────────────────────────────────────────────────

    private sealed record Row(byte[]? Props = null, string Template = "request handled", string? Service = null, byte[]? Exception = null);

    private static readonly byte[] EmptyMap = [0x80];

    private static byte[] Props(params (string Key, object? Value)[] fields) => ExceptionShapes.MapBytes(fields);

    private static void Add(PageIndexBuilder builder, uint ordinal, Row row)
    {
        var ev = new SegmentEventRef(new EventId(0u, ordinal).RawValue, 1_000 + ordinal, LogLevel.Warning, 0, 0, 0,
                                     row.Template, row.Service, row.Props ?? EmptyMap, row.Exception ?? default);
        builder.Add(ordinal, in ev);
    }

    private static byte[] Build(Row[][] pages, PageIndexOptions options, int window)
    {
        using var builder = new PageIndexBuilder(options: options) { Window = window };
        uint ordinal = 0;
        foreach (var page in pages)
        {
            foreach (var row in page) Add(builder, ordinal++, row);
            builder.EndPage();
        }
        return builder.Serialise();
    }

    private static List<int> Held(PageIndexSection index, PageIndexQuestion question)
    {
        var bits = new ulong[1];
        index.Narrow(question, bits);
        var held = new List<int>();
        for (int p = 0; p < 64; p++) if ((bits[0] & (1UL << p)) != 0) held.Add(p);
        return held;
    }

    /// <summary>Four pages of rows whose texts are long, every kind of text on every road.</summary>
    private static Row[][] LongTexts(Random rng)
    {
        var pages = new Row[4][];
        for (int p = 0; p < pages.Length; p++)
        {
            var rows = new List<Row>();
            for (int r = 0; r < 6; r++)
            {
                int length = 100 + rng.Next(4_000) + r;   // every remainder of eight, and texts under a window among the long
                rows.Add(new Row(Props(("Body", Letters(rng, length)), ("Short", Letters(rng, 20)))));
                rows.Add(new Row(Props(("Body", Mixed(rng, length)))));
                rows.Add(new Row(Props(("Body", Str(IllFormed(rng, length))), ("n", r))));
                rows.Add(new Row(Exception: ExceptionShapes.MapBytes(("type", Mixed(rng, 300 + r)), ("msg", Mixed(rng, length)),
                                                                     ("inner", ExceptionShapes.MapBytes(("type", Letters(rng, 400 + r)))))));
                rows.Add(new Row(Exception: ExceptionShapes.MapBytes(("type", Str(IllFormed(rng, 500 + r))), ("msg", Str(IllFormed(rng, length))))));
                rows.Add(new Row(Template: Units(rng, length), Service: Mixed(rng, 700 + r)));
            }
            pages[p] = [.. rows];
        }
        return pages;
    }

    private static string Letters(Random rng, int length)
    {
        var text = new StringBuilder(length);
        while (text.Length < length) text.Append((char)(rng.Next(8) == 0 ? ' ' : (rng.Next(2) == 0 ? 'a' : 'A') + rng.Next(26)));
        return text.ToString();
    }

    /// <summary>Letters of two bytes each.</summary>
    private static string Cyrillic(Random rng, int length)
    {
        var text = new StringBuilder(length);
        while (text.Length < length) text.Append((char)('а' + rng.Next(32)));
        return text.ToString();
    }

    /// <summary>Scalars of one, two, three and four bytes, so that a window of bytes ends at every place inside them.</summary>
    private static string Mixed(Random rng, int scalars)
    {
        string[] alphabet = ["a", "Z", " ", "é", "Ж", "ә", "Қ", "ß", "İ", "ı", "中", "文", "€", "�", "😀", "🚚", "𝒳"];
        var text = new StringBuilder(scalars * 2);
        for (int i = 0; i < scalars; i++) text.Append(alphabet[rng.Next(alphabet.Length)]);
        return text.ToString();
    }

    /// <summary>UTF-16 as a template may hold it: pairs, and surrogates that are half of none.</summary>
    private static string Units(Random rng, int length)
    {
        var text = new StringBuilder(length + 2);
        while (text.Length < length)
        {
            switch (rng.Next(12))
            {
                case 0:  text.Append("😀"); break;
                case 1:  text.Append('\uD83D'); break;            // a high surrogate alone
                case 2:  text.Append('\uDE00'); break;            // a low one alone
                case 3:  text.Append('Ж'); break;
                case 4:  text.Append('{').Append((char)('A' + rng.Next(26))).Append('}'); break;
                default: text.Append((char)('a' + rng.Next(26))); break;
            }
        }
        return text.ToString();
    }

    /// <summary>
    /// Bytes that are not UTF-8: sequences cut short, bytes no sequence begins with, and runs of
    /// continuation bytes longer than any sequence has, between well-formed text of every width.
    /// </summary>
    private static byte[] IllFormed(Random rng, int length)
    {
        byte[][] pieces =
        [
            "a"u8.ToArray(), "Q"u8.ToArray(), " "u8.ToArray(), "Ж"u8.ToArray(), "中"u8.ToArray(), "😀"u8.ToArray(),
            [0xC3], [0xE2, 0x82], [0xF0, 0x9F], [0xF0, 0x9F, 0x98], [0xC0], [0xFF], [0xF8, 0x88],
            [0x80], [0x80, 0x81], [0x80, 0x81, 0x82], [0x80, 0x81, 0x82, 0x83], [0x80, 0x81, 0x82, 0x83, 0x84, 0x85, 0x86],
            [0xE0, 0x80], [0xED, 0xA0, 0x80],
        ];
        var bytes = new List<byte>(length + 8);
        while (bytes.Count < length) bytes.AddRange(pieces[rng.Next(pieces.Length)]);
        return [.. bytes];
    }

    /// <summary>A msgpack string of bytes as they are, well-formed or not.</summary>
    private static byte[] Str(byte[] text)
    {
        var buf = new ArrayBufferWriter<byte>(text.Length + 8);
        var w   = new MessagePackWriter(buf);
        w.WriteStringHeader(text.Length);
        w.WriteRaw(text);
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }
}
