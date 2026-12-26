using System.Buffers;
using System.Text;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using MessagePack;
using Xunit.Abstractions;

namespace Ameto.Indexing.Tests;

/// <summary>
/// THE LOG INDEX FOLDS THE WAY THE SCAN COMPARES — and where a section on disk was folded some
/// other way, it does not pretend otherwise.
///
/// <para>The scan has two equivalences: <see cref="StringComparison.OrdinalIgnoreCase"/> for
/// <c>=</c>, <c>in</c>, free text and the <c>ci</c> functions, and lowercase char by char for LIKE.
/// A page's filters may only answer "not here" where every text either one
/// would accept was stored under the key asked. What is proved here, over every code point
/// rather than a list of letters:</para>
/// <list type="bullet">
///   <item>the canonical fold (<see cref="CaseFold"/>) gives every pair either relation calls equal
///     ONE key, so a section this build writes is exact for every literal;</item>
///   <item>a host that compares a character differently from the table costs pruning and never rows;</item>
///   <item>the fold itself: one unit per scalar, the same from UTF-16 and from UTF-8, ASCII upper.</item>
/// </list>
/// </summary>
public sealed class LogIndexCaseFoldTests
{
    private readonly ITestOutputHelper _out;

    public LogIndexCaseFoldTests(ITestOutputHelper output) => _out = output;

    // ── The fold ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Every segment of logs and of spans carries the fingerprint of the table that folded its index.
    /// Another one makes this build read all of them as folded by another table: it changes only
    /// with the table, deliberately.
    /// </summary>
    [Fact]
    public void The_fingerprint_is_the_one_segments_already_carry() =>
        Assert.Equal(0xE8EC90FE163C9514UL, CaseFold.Fingerprint);

    [Fact]
    public void Over_ASCII_the_fold_is_ASCII_upper_case()
    {
        for (int c = 0; c < 128; c++)
            Assert.Equal(char.ToUpperInvariant((char)c), CaseFold.Bmp((char)c));
    }

    /// <summary>
    /// <see cref="CaseFold.FoldUtf16"/> is the table applied one scalar at a time — a pair, and a
    /// surrogate that is half of none, each one <see cref="CaseFold.Collapsed"/> — whatever mix of
    /// ASCII (the vectorised prefix), BMP, pairs and lone halves it is handed.
    /// </summary>
    [Fact]
    public void FoldUtf16_is_the_table_one_scalar_at_a_time()
    {
        var rng = new Random(160);
        string[] pieces = ["a", "Z", "0", " ", "ς", "Σ", "µ", "μ", "ᲀ", "K", "ẞ", "ſ", "ı", "İ", "ж", "Ω",
                           "\U0001F525", "\U00010D50", "\U00010428", "\uD83D", "\uDE00", "�", "ǅ"];
        for (int round = 0; round < 5_000; round++)
        {
            var sb = new StringBuilder();
            int n = rng.Next(0, 24);
            for (int i = 0; i < n; i++) sb.Append(pieces[rng.Next(pieces.Length)]);
            string text = sb.ToString();

            var expected = new StringBuilder();
            for (int i = 0; i < text.Length; )
            {
                Rune.DecodeFromUtf16(text.AsSpan(i), out Rune r, out int used);
                expected.Append(CaseFold.Scalar(r));
                i += used;
            }

            var dest = new char[text.Length];
            int written = CaseFold.FoldUtf16(text, dest);
            Assert.Equal(expected.ToString(), new string(dest, 0, written));
        }
    }

    /// <summary>
    /// Folding the UTF-8 the builder reads gives what folding the text the SCAN decodes from those
    /// bytes gives — ill-formed sequences included, one U+FFFD per maximal invalid subsequence on
    /// both sides.
    /// </summary>
    [Fact]
    public void FoldUtf8_folds_the_text_the_scan_decodes()
    {
        var rng = new Random(161);
        byte[][] pieces = [.. new[] { "a", "Z", "ς", "µ", "ᲀ", "\U0001F525", "\U00010D50", "ж" }.Select(Encoding.UTF8.GetBytes),
                          [0xFF], [0xC0], [0xE2, 0x82], [0xED, 0xA0, 0x80], [0xF4, 0x90, 0x80, 0x80], [0x80]];
        for (int round = 0; round < 5_000; round++)
        {
            var bytes = new List<byte>();
            int n = rng.Next(0, 20);
            for (int i = 0; i < n; i++) bytes.AddRange(pieces[rng.Next(pieces.Length)]);
            byte[] utf8 = [.. bytes];

            string decoded = Encoding.UTF8.GetString(utf8);
            var viaText = new char[decoded.Length];
            int expected = CaseFold.FoldUtf16(decoded, viaText);

            var viaBytes = new char[utf8.Length];
            int written = CaseFold.FoldUtf8(utf8, viaBytes);
            Assert.Equal(new string(viaText, 0, expected), new string(viaBytes, 0, written));
        }
    }

    // ── The scan's equivalences, over every code point ────────────────────────

    /// <summary>
    /// Every pair of scalars the SCAN can call equal, found through the comparers themselves: every
    /// scalar is bucketed by <c>string.GetHashCode(s, OrdinalIgnoreCase)</c> (equal under a comparer
    /// ⇒ equal hash) and every pair in a bucket the comparer calls equal is kept; and every scalar is
    /// paired with any other that lowercases to the same thing, which is LIKE's equivalence.
    /// </summary>
    private static List<(string A, string B, bool Ordinal)> ScanPairs() => s_scanPairs.Value;

    /// <summary>Computed once: it walks every code point twice, and five tests ask.</summary>
    private static readonly Lazy<List<(string A, string B, bool Ordinal)>> s_scanPairs = new(ComputeScanPairs);

    private static List<(string A, string B, bool Ordinal)> ComputeScanPairs()
    {
        var pairs = new List<(string, string, bool)>();
        Span<char> u16 = stackalloc char[2];

        var keyed = new List<ulong>(1_112_064);
        for (int cp = 0; cp <= 0x10FFFF; cp++)
        {
            if (cp is >= 0xD800 and <= 0xDFFF) continue;
            int n = new Rune(cp).EncodeToUtf16(u16);
            keyed.Add(((ulong)(uint)string.GetHashCode(u16[..n], StringComparison.OrdinalIgnoreCase) << 32) | (uint)cp);
        }
        keyed.Sort();
        for (int i = 0; i < keyed.Count; )
        {
            int j = i + 1;
            while (j < keyed.Count && keyed[j] >> 32 == keyed[i] >> 32) j++;
            for (int a = i; a < j; a++)
            for (int b = a + 1; b < j; b++)
            {
                string sa = char.ConvertFromUtf32((int)(uint)keyed[a]), sb = char.ConvertFromUtf32((int)(uint)keyed[b]);
                if (string.Equals(sa, sb, StringComparison.OrdinalIgnoreCase)) pairs.Add((sa, sb, true));
            }
            i = j;
        }

        var byLower = new Dictionary<int, List<int>>();
        for (int cp = 0; cp <= 0x10FFFF; cp++)
        {
            if (cp is >= 0xD800 and <= 0xDFFF) continue;
            int lower = Rune.ToLowerInvariant(new Rune(cp)).Value;
            if (lower == cp && !byLower.ContainsKey(cp)) continue;
            if (!byLower.TryGetValue(lower, out var list)) byLower[lower] = list = [lower];
            if (lower != cp) list.Add(cp);
        }
        foreach (var members in byLower.Values)
            for (int a = 0; a < members.Count; a++)
            for (int b = a + 1; b < members.Count; b++)
                pairs.Add((char.ConvertFromUtf32(members[a]), char.ConvertFromUtf32(members[b]), false));
        return pairs;
    }

    private static string Fold(string s)
    {
        var d = new char[s.Length];
        return new string(d, 0, CaseFold.FoldUtf16(s, d));
    }

    /// <summary>
    /// THE CORE CLAIM. Every pair the scan calls equal folds to one key, both ways round. Make the
    /// fold a lowercase again and this fails on ς/σ first.
    ///
    /// <para>No pair is excused for the host comparing a character differently from the table
    /// (<see cref="CaseFold.HostDisagrees"/>), although the readers would then refuse to trust it
    /// and lose no row: that set is computed AGAINST the table, so a wrong table marks its own
    /// mistakes and an excuse here would hide every one of them. A host newer than the table fails
    /// here by name — the day to regenerate it, exactly as
    /// <c>CaseFoldTests.The_embedded_fold_is_the_runtimes_invariant_fold</c> says.</para>
    /// </summary>
    [Fact]
    public void Every_pair_the_scan_calls_equal_folds_to_one_key()
    {
        var pairs = ScanPairs();
        int ordinal = 0, like = 0;
        var failures = new List<string>();
        foreach (var (a, b, isOrdinal) in pairs)
        {
            if (isOrdinal) ordinal++; else like++;
            if (Fold(a) == Fold(b)) continue;
            failures.Add($"{(isOrdinal ? "OrdinalIgnoreCase" : "lowercase")}: U+{char.ConvertToUtf32(a, 0):X4} / U+{char.ConvertToUtf32(b, 0):X4}"
                       + (Disagrees(a) || Disagrees(b) ? " — this host compares it differently from the table" : ""));
        }

        _out.WriteLine($"{ordinal:N0} OrdinalIgnoreCase pairs, {like:N0} lowercase pairs, "
                     + $"{CaseFold.HostDisagreementCount} characters this host folds differently from the table");
        foreach (var f in failures.Take(40)) _out.WriteLine(f);
        Assert.True(ordinal > 1_200, $"only {ordinal} OrdinalIgnoreCase pairs — the bucketing stopped seeing them");
        Assert.True(like > 1_200, $"only {like} lowercase pairs");
        Assert.Empty(failures);

        static bool Disagrees(string s) => s.Length == 1 && CaseFold.HostDisagrees(s[0]);
    }

    // ── The page index ────────────────────────────────────────────────────────

    /// <summary>
    /// Every pair EITHER relation calls equal — OrdinalIgnoreCase for <c>=</c>, free text and
    /// <c>contains</c>, lowercase for LIKE — is one key in a page's filters: a page that holds
    /// one spelling is left to read by a search for the other, as a text and as a whole value.
    /// A page a pair, so that the page asked for is the pair's own.
    /// </summary>
    [Fact]
    public void A_page_section_finds_every_spelling_the_scan_accepts()
    {
        var pairs = ScanPairs();
        byte[] section = PagesOf([.. pairs.Select(static p => "q" + p.A + "z")]);

        int asked = 0;
        long kept = 0;
        for (int i = 0; i < pairs.Count; i++)
        {
            string search = "Q" + pairs[i].B + "Z";
            string pair   = $"{(pairs[i].Ordinal ? "OrdinalIgnoreCase" : "lowercase")} pair U+{char.ConvertToUtf32(pairs[i].A, 0):X4} / U+{char.ConvertToUtf32(pairs[i].B, 0):X4}";

            int[]? byText = Left(section, pairs.Count, text: search);
            Assert.True(byText is null || Array.IndexOf(byText, i) >= 0, "as a text: " + pair);
            if (byText is not null) { asked++; kept += byText.Length; }

            // The whole value is compared OrdinalIgnoreCase, so only those pairs are owed it.
            if (!pairs[i].Ordinal) continue;
            int[]? byValue = Left(section, pairs.Count, note: search);
            Assert.True(byValue is null || Array.IndexOf(byValue, i) >= 0, "as a value: " + pair);
        }

        // Not vacuously: most searches were asked of the pages, and each left few of them.
        Assert.True(CaseFold.HostDisagreesOnAscii || asked * 2 > pairs.Count, $"only {asked} of {pairs.Count} texts were asked of a page");
        Assert.True(asked == 0 || kept < (long)asked * pairs.Count / 10, $"{asked} texts left {kept} pages of {pairs.Count} each");
    }

    /// <summary>
    /// LIKE MEETS THE PAGES WITH THE PATTERN AS TYPED. On a host whose casing is newer than the
    /// table, a typed character can share its host lowercase with a stored one the table does
    /// not fold it with — here a build whose table predates the Ohm sign's lowercase (U+2126 → ω):
    /// LIKE takes a typed Ω (U+03A9) and a stored Ohm sign both to ω. The host-drift set marked
    /// the Ohm sign and ω, but not Ω, so <c>'%Ωyz%'</c> asked (Ω, Y, Z) of a group that stored
    /// (U+2126, Y, Z) and dropped it. Ω is now marked through its lowercase (review of #168).
    /// </summary>
    [Fact]
    public void A_pattern_typed_in_capitals_is_not_trusted_where_the_host_lowercases_what_the_table_does_not_fold()
    {
        // The two look alike in any font, so they are written by number: the Ohm sign U+2126,
        // which is what the page stores, and the Greek capital U+03A9, which is what is typed.
        const char Ohm = '\u2126', Omega = '\u03A9', Small = '\u03C9';
        Assert.True(char.ToLowerInvariant(Ohm) == Small, "this host does not lowercase the Ohm sign — the premise is gone");

        var table = CaseFold.CopyOfTable();
        table[Ohm] = Ohm;
        using var fold  = CaseFold.UseTableForTest(table);
        using var drift = CaseFold.UseHostDriftAgainstTableForTest(table);
        Assert.True(CaseFold.HostDisagrees(Ohm));
        Assert.True(CaseFold.HostDisagrees(Small));
        Assert.True(CaseFold.HostDisagrees(Omega), "the typed capital is not marked through its lowercase");

        byte[] section = PagesOf([$"x{Ohm}yz", "abcdefgh"]);
        foreach (string search in new[] { $"{Omega}yz", $"{Small}yz", $"{Ohm}yz", $"x{Omega}y" })
        {
            int[]? left = Left(section, 2, text: search);
            Assert.True(left is null || Array.IndexOf(left, 0) >= 0, $"'{search}' ruled out the row LIKE matches");
        }

        // Not because nothing is asked under these scopes: a text of no doubted character is.
        Assert.Equal([1], Left(section, 2, text: "cdefg"));
        Assert.Equal([],  Left(section, 2, text: "nowhere"));
    }

    /// <summary>
    /// A surrogate that is half of a pair in the stored text is half of the same collapsed scalar in
    /// the search: a substring that starts or ends inside a pair still finds its page.
    /// </summary>
    [Fact]
    public void A_search_that_cuts_a_surrogate_pair_still_finds_its_page()
    {
        byte[] section = PagesOf(["ab\U0001F600cd", "abcd", "zzzz"]);

        Assert.Equal([0], Left(section, 3, text: "AB\U0001F600CD"));
        foreach (string cut in new[] { "ab\uD83D", "\uDE00cd" })            // ends inside the pair; starts inside it
        {
            int[]? left = Left(section, 3, text: cut);
            Assert.True(left is null || Array.IndexOf(left, 0) >= 0, "a text cut inside a pair ruled its page out");
            Assert.True(left is null || Array.IndexOf(left, 2) < 0, "a text cut inside a pair was asked as nothing at all");
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>A page-index section of one page a text: each the <c>Note</c> of its page's one row.</summary>
    private static byte[] PagesOf(IReadOnlyList<string> notes)
    {
        using var builder = new PageIndexBuilder();
        var buf = new ArrayBufferWriter<byte>(64);
        for (int i = 0; i < notes.Count; i++)
        {
            buf.ResetWrittenCount();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(1);
            w.Write("Note"); w.Write(notes[i]);
            w.Flush();

            var ev = new SegmentEventRef(new EventId(0u, (uint)i).RawValue, 1_000 + i, LogLevel.Information,
                                         0, 0, 0, "note", null, buf.WrittenSpan.ToArray());
            builder.Add((uint)i, in ev);
            builder.EndPage();
        }
        return builder.Serialise();
    }

    /// <summary>
    /// The pages a search leaves to read — for a text, or for a whole value of <c>Note</c> — and
    /// null when the question asks the section nothing, which reads them all.
    /// </summary>
    private static int[]? Left(byte[] section, int pages, string? text = null, string? note = null)
    {
        Assert.True(PageIndexSection.TryOpen(section, pages, out var index), "the section does not open");
        var question = PageIndexQuestion.Build(
            index.Shape, note is null ? [] : [("Note", note)], false, null, null, text is null ? [] : [("Note", text)]);
        if (question.AsksNothing) return null;

        var bits = new ulong[(pages + 63) >> 6];
        int left = index.Narrow(question, bits);
        var held = new List<int>(left);
        for (int p = 0; p < pages; p++)
            if ((bits[p >> 6] & (1UL << (p & 63))) != 0) held.Add(p);
        return [.. held];
    }
}
