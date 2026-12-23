using System.Buffers;
using System.Text;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;

namespace Ameto.Indexing.Tests;

/// <summary>
/// A page's filter is sized for no more than <see cref="PageIndexBuilder.PageEntries"/> entries,
/// and a builder keeps no more of them to count. A page with more — one row of megabytes, as a
/// rule — gets every entry into a filter of that size: what the builder holds for a page is
/// bounded, the page is never denied a row it has, and it is passed more often by a question it
/// has no row for.
/// </summary>
public sealed class PageIndexOverfullPageTests
{
    /// <summary>
    /// The bound is exact, in each of the three filters. At 64 bits an entry a filter is eight
    /// bytes an entry, so the size of a page's filter is the count of its entries: a builder that
    /// keeps that many makes the page as one that keeps them all, and a builder that keeps one
    /// fewer makes that filter one entry smaller — and says the page was overfull.
    /// </summary>
    [Fact]
    public void APageIsOverfullWithOneEntryMoreThanAFilterIsSizedFor_AndNotWithAsMany()
    {
        var exact = new PageIndexOptions { TermBits = 64, TrigramBits = 64, GramBits = 64 };
        var rng   = new Random(7);
        Row[][] pages = [[.. Enumerable.Range(0, 40).Select(i => new Row(Props(("Id", Letters(rng, 30)), ("N", i))))]];

        byte[] whole = Build(pages, exact, int.MaxValue, out int overfull);
        Assert.Equal(0, overfull);
        var (terms, trigrams, grams) = Sizes(whole, 1, 0);
        int[] counts = [terms / 8, trigrams / 8, grams / 8];
        Assert.All(counts, n => Assert.True(n > 40, $"a filter of {n} entries: the page was to have more in each"));

        // As many as the fullest of the three has: nothing is past the bound.
        byte[] asMany = Build(pages, exact, counts.Max(), out overfull);
        Assert.Equal(0, overfull);
        Assert.True(whole.AsSpan().SequenceEqual(asMany));

        for (int filter = 0; filter < 3; filter++)
        {
            byte[] oneFewer = Build(pages, exact, counts[filter] - 1, out overfull);
            Assert.Equal(1, overfull);
            var sizes = Sizes(oneFewer, 1, 0);
            int[] now = [sizes.Terms / 8, sizes.Trigrams / 8, sizes.Grams / 8];
            for (int other = 0; other < 3; other++)
                Assert.Equal(Math.Min(counts[other], counts[filter] - 1), now[other]);
        }
    }

    /// <summary>
    /// A page with several times the entries its filters are sized for, between two pages of the
    /// usual kind. Its three filters are the size the bound gives. Every value and every text of
    /// its rows still finds it. The pages on either side are byte for byte what they are in an
    /// index that kept every entry: what a page was given past the bound stays in that page.
    /// </summary>
    [Fact]
    public void AnOverfullPageIsNeverDeniedARowItHas_AndThePagesBesideItAreAsTheyWere()
    {
        const int Most = 200;
        var rng = new Random(11);
        var ids = Enumerable.Range(0, 600).Select(_ => Letters(rng, 24)).ToArray();
        Row[][] pages =
        [
            [.. Enumerable.Range(0, 5).Select(i => new Row(Props(("Id", "before-" + i), ("N", 1_000_000 + i))))],
            [.. ids.Select((id, i) => new Row(Props(("Id", id), ("N", i))))],
            [.. Enumerable.Range(0, 5).Select(i => new Row(Props(("Id", "after-" + i), ("N", 2_000_000 + i))))],
        ];
        var options = PageIndexOptions.Default;

        byte[] whole   = Build(pages, options, int.MaxValue, out _);
        byte[] bounded = Build(pages, options, Most, out int overfull);
        Assert.Equal(1, overfull);

        Assert.Equal((PageIndexFormat.FilterBytes(Most, options.TermBits),
                      PageIndexFormat.FilterBytes(Most, options.TrigramBits),
                      PageIndexFormat.FilterBytes(Most, options.GramBits)), Sizes(bounded, 3, 1));
        foreach (int beside in (int[])[0, 2])
            Assert.True(Filters(whole, 3, beside).SequenceEqual(Filters(bounded, 3, beside)), $"page {beside} is not what it was");

        Assert.True(PageIndexSection.TryOpen(bounded, 3, out var index));
        for (int i = 0; i < ids.Length; i++)
        {
            Assert.Contains(1, Held(index, 3, equal: [("Id", ids[i])]));
            Assert.Contains(1, Held(index, 3, equal: [("Id", ids[i].ToUpperInvariant())]));
            Assert.Contains(1, Held(index, 3, equal: [("N", i)]));
            Assert.Contains(1, Held(index, 3, text: ids[i].Substring(i % 8, 14)));
            Assert.Contains(1, Held(index, 3, text: ids[i].Substring(i % 20, 3)));
        }
        // And the pages beside it answer for themselves as before. (The overfull page may be passed
        // by a question it has no row for: that is what it pays.)
        Assert.Equal([0], Held(index, 3, equal: [("Id", "before-3")]).Where(p => p != 1));
        Assert.Equal([2], Held(index, 3, equal: [("N", 2_000_004)]).Where(p => p != 1));
    }

    /// <summary>
    /// An overfull filter is a filter still, not a page that says yes to everything: with twice
    /// the entries it was sized for, at twelve bits an entry, it passes about one question in
    /// twelve that it should refuse. (All of them would pass a filter that had given up.)
    /// </summary>
    [Fact]
    public void AnOverfullFilterStillRefusesMostOfWhatThePageDoesNotHold()
    {
        var rng = new Random(13);
        Row[][] pages = [[.. Enumerable.Range(0, 2_000).Select(i => new Row(Props(("Id", "held-" + Letters(rng, 12)))))]];

        // The page's terms, counted in a filter of eight bytes an entry.
        int terms = Sizes(Build(pages, new PageIndexOptions { TermBits = 64, TrigramBits = 0, GramBits = 0 }, int.MaxValue, out _), 1, 0).Terms / 8;
        Assert.InRange(terms, 2_000, 2_010);

        // The filter of an overfull page is an array of the pool's, and the pool hands out what
        // was given back to it as it was: here, with every bit set.
        var options = new PageIndexOptions { TrigramBits = 0, GramBits = 0 };
        byte[] used = ArrayPool<byte>.Shared.Rent(PageIndexFormat.FilterBytes(terms / 2, options.TermBits));
        used.AsSpan().Fill(0xFF);
        ArrayPool<byte>.Shared.Return(used);

        byte[] bounded = Build(pages, options, terms / 2, out int overfull);
        Assert.Equal(1, overfull);
        Assert.True(PageIndexSection.TryOpen(bounded, 1, out var index));

        int passed = 0;
        for (int i = 0; i < 2_000; i++)
            passed += Held(index, 1, equal: [("Id", "absent-" + Letters(rng, 12))]).Count;
        Assert.InRange(passed, 40, 400);   // 173 by the arithmetic of a filter twice as full as it was sized for
    }

    /// <summary>
    /// The two filters of text, each three times as full as it is sized for: past the bound, and
    /// not so full that it says yes to everything, so what is asked of it is answered by its
    /// bits. Every text of the page's rows finds the page, and of texts no row has, few do. (In
    /// the test above the filters of text are sixty times overfull and would pass anything.)
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATextFilterPastItsBoundFindsEveryTextOfItsRows_AndRefusesMostOthers(bool trigrams)
    {
        var rng   = new Random(23);
        var texts = Enumerable.Range(0, 400).Select(_ => Signs(rng, 60)).ToArray();
        Row[][] pages = [[.. texts.Select(t => new Row(Props(("Body", t))))]];

        // The entries of the one filter, counted in a filter of eight bytes an entry.
        var counted = trigrams ? new PageIndexOptions { TrigramBits = 64, GramBits = 0 } : new PageIndexOptions { TrigramBits = 0, GramBits = 64 };
        var sizes   = Sizes(Build(pages, counted, int.MaxValue, out _), 1, 0);
        int entries = (trigrams ? sizes.Trigrams : sizes.Grams) / 8;
        Assert.True(entries > 3_000, $"{entries} entries: the page was to have thousands");

        var options = trigrams ? new PageIndexOptions { GramBits = 0 } : new PageIndexOptions { TrigramBits = 0 };
        int most    = entries / 3;
        byte[] bounded = Build(pages, options, most, out int overfull);
        Assert.Equal(1, overfull);
        sizes = Sizes(bounded, 1, 0);
        Assert.Equal(PageIndexFormat.FilterBytes(most, trigrams ? options.TrigramBits : options.GramBits), trigrams ? sizes.Trigrams : sizes.Grams);

        Assert.True(PageIndexSection.TryOpen(bounded, 1, out var index));
        for (int i = 0; i < texts.Length; i++)
            Assert.Equal([0], Held(index, 1, text: texts[i].Substring(i % 20, 40)));

        int passed = 0;
        for (int i = 0; i < 400; i++) passed += Held(index, 1, text: Signs(rng, 40)).Count;
        Assert.True(passed < 40, $"{passed} of 400 texts no row has passed a filter three times overfull: it refuses next to nothing");
    }

    /// <summary>
    /// The bound as a build has it, on the two rows that had no bound before: a body of two
    /// megabytes of text that does not repeat itself, and an array of two hundred thousand
    /// numbers. The filters of their pages are the size 131 072 entries have — some 160 KB and
    /// 190 KB, where the entries themselves made them 580 KB and 290 KB — and the last of the
    /// text and any of the numbers still find their page, and only it.
    /// </summary>
    [Fact]
    public void TheFiltersOfAPageAreBoundedWhateverItsRows()
    {
        var rng = new Random(17);
        string body = Letters(rng, 2 * 1024 * 1024);
        Row[][] pages =
        [
            [new Row(Props(("Body", body)))],
            [new Row(Props(("Numbers", Numbers(200_000))))],
            [new Row(Props(("Body", "an ordinary row"), ("Numbers", Numbers(3))))],
        ];
        var options = PageIndexOptions.Default;

        using var builder = new PageIndexBuilder();
        Fill(builder, pages);
        byte[] section = builder.Serialise();
        Assert.Equal(2, builder.OverfullPages);

        Assert.Equal(PageIndexFormat.FilterBytes(PageIndexBuilder.PageEntries, options.GramBits), Sizes(section, 3, 0).Grams);
        Assert.Equal(PageIndexFormat.FilterBytes(PageIndexBuilder.PageEntries, options.TermBits), Sizes(section, 3, 1).Terms);
        for (int page = 0; page < 3; page++)
        {
            var sizes = Sizes(section, 3, page);
            Assert.True(sizes.Terms    <= PageIndexFormat.FilterBytes(PageIndexBuilder.PageEntries, options.TermBits));
            Assert.True(sizes.Trigrams <= PageIndexFormat.FilterBytes(PageIndexBuilder.PageEntries, options.TrigramBits));
            Assert.True(sizes.Grams    <= PageIndexFormat.FilterBytes(PageIndexBuilder.PageEntries, options.GramBits));
        }

        Assert.True(PageIndexSection.TryOpen(section, 3, out var index));
        Assert.Equal([0], Held(index, 3, text: body[^60..]));
        Assert.Equal([0], Held(index, 3, text: body.Substring(1_000_000, 40)));
        Assert.Equal([0], Held(index, 3, text: body.Substring(1_000, 40)));   // kept exactly before the bound, and carried into the filter
        Assert.Equal([0], Held(index, 3, text: body[..60]));
        Assert.Equal([1], Held(index, 3, equal: [("Numbers", 1_000_000 + 199_999)]));
        Assert.Equal([1], Held(index, 3, equal: [("Numbers", 1_000_000 + 150_000)]));
        Assert.Equal([1, 2], Held(index, 3, equal: [("Numbers", 1_000_000 + 2)]));
    }

    /// <summary>
    /// An overfull page a merge takes whole goes into its new group as it is: the filter is what
    /// a builder would make of the page's rows again, and it is not counted as a page this
    /// builder made.
    /// </summary>
    [Fact]
    public void AnOverfullPageIsTakenByAnotherGroupAsItIs()
    {
        var rng = new Random(19);
        Row[][] pages = [[.. Enumerable.Range(0, 300).Select(i => new Row(Props(("Id", Letters(rng, 24)))))]];
        byte[] from = Build(pages, PageIndexOptions.Default, 100, out int overfull);
        Assert.Equal(1, overfull);

        using var builder = new PageIndexBuilder { MaxPageEntries = 100 };
        Assert.True(builder.Accepts(from, 1));
        builder.AddPage(from, 1, 0);
        byte[] taken = builder.Serialise();

        Assert.Equal(0, builder.OverfullPages);
        Assert.True(Filters(from, 1, 0).SequenceEqual(Filters(taken, 1, 0)));

        // Which is what a builder makes of the page's rows again.
        byte[] again = Build(pages, PageIndexOptions.Default, 100, out overfull);
        Assert.Equal(1, overfull);
        Assert.True(Filters(again, 1, 0).SequenceEqual(Filters(taken, 1, 0)));
    }

    // ── Fixture ──────────────────────────────────────────────────────────────

    private sealed record Row(byte[] Props);

    private static byte[] Props(params (string Key, object? Value)[] fields) => ExceptionShapes.MapBytes(fields);

    private static void Fill(PageIndexBuilder builder, Row[][] pages)
    {
        uint ordinal = 0;
        foreach (var page in pages)
        {
            foreach (var row in page)
            {
                var ev = new SegmentEventRef(new EventId(0u, ordinal).RawValue, 1_000 + ordinal, LogLevel.Information, 0, 0, 0,
                                             "request handled", null, row.Props);
                builder.Add(ordinal++, in ev);
            }
            builder.EndPage();
        }
    }

    private static byte[] Build(Row[][] pages, PageIndexOptions options, int most, out int overfull)
    {
        using var builder = new PageIndexBuilder(options: options) { MaxPageEntries = most };
        Fill(builder, pages);
        byte[] section = builder.Serialise();
        overfull = builder.OverfullPages;
        return section;
    }

    private static (int Terms, int Trigrams, int Grams) Sizes(byte[] section, int pages, int page)
    {
        Assert.True(PageIndexSection.TryOpen(section, pages, out var index));
        return index.FilterBytes(page);
    }

    private static byte[] Filters(byte[] section, int pages, int page)
    {
        Assert.True(PageIndexSection.TryOpen(section, pages, out var index));
        return index.FiltersOf(page, out _, out _, out _).ToArray();
    }

    private static List<int> Held(PageIndexSection index, int pages, (string, object?)[]? equal = null, string? text = null)
    {
        var question = PageIndexQuestion.Build(index.Shape, equal ?? [], false, null, null,
                                               text is null ? [] : [(string.Empty, text)], null);
        Assert.False(question.AsksNothing);
        var bits = new ulong[1];
        index.Narrow(question, bits);
        var held = new List<int>();
        for (int p = 0; p < pages; p++) if ((bits[0] & (1UL << p)) != 0) held.Add(p);
        return held;
    }

    private static string Letters(Random rng, int length)
    {
        var text = new StringBuilder(length);
        while (text.Length < length) text.Append((char)('a' + rng.Next(26)));
        return text.ToString();
    }

    /// <summary>Signs of a script with thousands of them: no trigram and no gram of such a text is met twice.</summary>
    private static string Signs(Random rng, int length)
    {
        var text = new StringBuilder(length);
        while (text.Length < length) text.Append((char)(0x4E00 + rng.Next(4096)));
        return text.ToString();
    }

    /// <summary>A msgpack array of <paramref name="count"/> numbers, no two alike: 1 000 000 and up.</summary>
    private static byte[] Numbers(int count)
    {
        var buf = new ArrayBufferWriter<byte>(count * 5 + 8);
        var w   = new MessagePackWriter(buf);
        w.WriteArrayHeader(count);
        for (int i = 0; i < count; i++) w.Write(1_000_000 + i);
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }
}
