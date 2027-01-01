using System.Buffers.Binary;
using System.Globalization;
using Ameto.Core;
using Ameto.Core.Serialization;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;

namespace Ameto.Indexing.Tests;

/// <summary>
/// The index of page granularity (<see cref="PageIndexFormat"/>): what a page is given by its
/// builder is what it says it may hold, a page given nothing of a question is ruled out, and a
/// section that cannot be believed is not used.
///
/// <para>The first claim is the one that costs rows when it fails, so it is put every way a filter
/// can ask: by value under every spelling the scan accepts, by text in any casing, by the header
/// fields, through each filter alone and with the others switched off.</para>
/// </summary>
public sealed class PageIndexTests
{
    private const char Sep = ClefFields.PropertyPathSeparator;

    // ── Fixture ─────────────────────────────────────────────────────────────

    private sealed record Row(
        byte[]? Props = null, LogLevel Level = LogLevel.Information, string Template = "request handled",
        string? Service = null, byte[]? Exception = null, ulong TraceHi = 0, ulong TraceLo = 0, ulong Span = 0);

    private static byte[] Props(params (string Key, object? Value)[] fields) => ExceptionShapes.MapBytes(fields);

    [Fact]
    public void Empty_fixmap_and_empty_map16_produce_identical_indexes_between_populated_rows()
    {
        static byte[] WithMiddle(byte[] map) => Build([[
            new Row(Props(("id", 1))),
            new Row(map, LogLevel.Warning, Service: "worker"),
            new Row(Props(("id", 2), ("path", "/items")))
        ]]);

        Assert.Equal(WithMiddle([0xde, 0, 0]), WithMiddle([0x80]));
    }

    [Fact]
    public void Indexing_a_short_template_does_not_allocate_a_large_memo_per_builder()
    {
        // A text of a property: a template does not go through the memo.
        byte[] props = Props(("User", "alice"));
        void Index()
        {
            using var builder = new PageIndexBuilder();
            var ev = new SegmentEventRef(1, 1000, LogLevel.Information, 0, 0, 0,
                                         "request handled", null, props, default);
            builder.Add(0, in ev);
            builder.EndPage();
        }

        Index(); // Warm the shared pools before measuring a new builder.
        const int budget = 64 * 1024; // The old memo alone used 96 KiB.
        var bytes = AllocationWindows.Measure(budget, _ => Index());
        Assert.True(bytes.Fewest < budget, $"Unexpected allocation for a short page: {bytes}.");
    }

    private static byte[] Build(Row[][] pages, PageIndexOptions? options = null, int depth = IndexingOptions.DefaultMaxPropertyFlattenDepth)
    {
        using var builder = new PageIndexBuilder(depth, options);
        uint ordinal = 0;
        foreach (var page in pages)
        {
            foreach (var row in page)
            {
                var ev = new SegmentEventRef(new EventId(0u, ordinal).RawValue, 1_000 + ordinal, row.Level,
                                             row.TraceHi, row.TraceLo, row.Span, row.Template, row.Service,
                                             row.Props ?? EmptyMap, row.Exception ?? default);
                builder.Add(ordinal++, in ev);
            }
            builder.EndPage();
        }
        return builder.Serialise();
    }

    private static readonly byte[] EmptyMap = [0x80];

    /// <summary>The pages a question leaves, in order; every page when the index has nothing to say.</summary>
    private static int[] Pages(
        byte[] section, int pages,
        (string, object?)[]? equal = null, string[]? texts = null, LogLevel[]? levels = null, object? template = null,
        string[]?[]? through = null)
    {
        Assert.True(PageIndexSection.TryOpen(section, pages, out var index));
        var question = Ask(index.Shape, equal, texts, levels, template, through);

        var bits = new ulong[(pages + 63) >> 6];
        int left = question.AsksNothing ? pages : index.Narrow(question, bits);
        var held = new List<int>();
        for (int p = 0; p < pages; p++)
            if (question.AsksNothing || (bits[p >> 6] & (1UL << (p & 63))) != 0) held.Add(p);
        Assert.Equal(left, held.Count);
        return [.. held];
    }

    private static PageIndexQuestion Ask(
        PageIndexShape shape,
        (string, object?)[]? equal = null, string[]? texts = null, LogLevel[]? levels = null, object? template = null,
        string[]?[]? through = null)
    {
        (string, object?)[][]? levelHints = levels is null
            ? null
            : [.. levels.Select(l => new (string, object?)[] { (ClefFields.Level, l.ToSeqString()) })];
        return PageIndexQuestion.Build(
            shape, equal ?? [], template is not null, template, levelHints,
            [.. (texts ?? []).Select(t => (string.Empty, t))], through);
    }

    private static readonly Row[][] Three =
    [
        [
            new(Props(("User", "alice"), ("Status", 200), ("Path", "/api/orders/12345/items"), ("Cached", true))),
            new(Props(("User", "dave"), ("Status", 201), ("Note", null))),
        ],
        [
            new(Props(("User", "Bob"), ("Status", 404), ("Path", "/health")), Level: LogLevel.Warning,
                Template: "cache miss for {Path}", Service: "Billing"),
        ],
        [
            new(Props(("User", "carol"), ("Status", 200), ("Order", Props(("Total", 15), ("Currency", "KZT")))),
                Level: LogLevel.Error, Template: "Settlement FAILED for {Order}", Service: "Svc.Web",
                Exception: new ExceptionInfo { Type = "System.TimeoutException", Message = "the upstream did not answer in time" }.ToBytes(),
                TraceHi: 0x0123456789abcdefUL, TraceLo: 0xfedcba9876543210UL, Span: 0x00000000000050aaUL),
            new(Props(("Order.Total", 99), ("Cached", false))),
        ],
    ];

    // ── A value, by every spelling the scan accepts ──────────────────────────────

    [Theory]
    [InlineData("User", "alice", new[] { 0 })]
    [InlineData("User", "ALICE", new[] { 0 })]
    [InlineData("User", "bob", new[] { 1 })]
    [InlineData("User", "carol", new[] { 2 })]
    [InlineData("User", "erin", new int[0])]
    [InlineData("Path", "/HEALTH", new[] { 1 })]
    [InlineData("Status", "200", new[] { 0, 2 })]
    [InlineData("Status", "404", new[] { 1 })]
    [InlineData("Status", "500", new int[0])]
    [InlineData("Cached", "true", new[] { 0 })]
    [InlineData("Cached", "FALSE", new[] { 2 })]
    public void A_value_is_found_in_the_pages_that_hold_it_and_in_no_other(string property, string value, int[] pages)
    {
        byte[] section = Build(Three);
        Assert.Equal(pages, Pages(section, 3, equal: [(property, value)]));
    }

    [Fact]
    public void A_number_is_found_by_the_literal_of_any_type_that_equals_it()
    {
        byte[] section = Build(Three);
        Assert.Equal([0, 2], Pages(section, 3, equal: [("Status", 200L)]));
        Assert.Equal([0, 2], Pages(section, 3, equal: [("Status", 200d)]));
        Assert.Equal([0, 2], Pages(section, 3, equal: [("Status", "200")]));
        Assert.Equal([1], Pages(section, 3, equal: [("Status", 404L)]));
        Assert.Equal([], Pages(section, 3, equal: [("Status", 200.5d)]));
        Assert.Equal([0], Pages(section, 3, equal: [("Cached", true)]));
        Assert.Equal([2], Pages(section, 3, equal: [("Cached", false)]));
    }

    [Fact]
    public void A_value_is_asked_for_under_its_own_property_only()
    {
        // 200 is a Status in pages 0 and 2 and nothing else anywhere: the terms are keyed.
        byte[] section = Build(Three);
        Assert.Equal([], Pages(section, 3, equal: [("User", "200")]));
        Assert.Equal([], Pages(section, 3, equal: [("Status", "alice")]));
    }

    [Fact]
    public void Every_required_value_has_to_be_in_the_page()
    {
        byte[] section = Build(Three);
        Assert.Equal([0], Pages(section, 3, equal: [("Status", 200L), ("User", "alice")]));
        Assert.Equal([2], Pages(section, 3, equal: [("Status", 200L), ("User", "carol")]));
        Assert.Equal([], Pages(section, 3, equal: [("Status", 404L), ("User", "carol")]));
    }

    [Fact]
    public void A_nested_value_is_found_by_its_path_and_a_dotted_key_by_the_same_path()
    {
        byte[] section = Build(Three);
        // Page 2 holds Order → Total = 15 nested and a key spelled "Order.Total" = 99.
        Assert.Equal([2], Pages(section, 3, equal: [("Order" + Sep + "Total", 15L)]));
        Assert.Equal([2], Pages(section, 3, equal: [("Order" + Sep + "Total", 99L)]));
        Assert.Equal([2], Pages(section, 3, equal: [("Order" + Sep + "Currency", "kzt")]));
        Assert.Equal([], Pages(section, 3, equal: [("Order" + Sep + "Total", 16L)]));
    }

    [Fact]
    public void A_string_that_spells_a_typed_term_and_the_number_itself_are_both_found()
    {
        byte[] section = Build(
        [
            [new(Props(("P", "\0l5")))],
            [new(Props(("P", 5)))],
            [new(Props(("P", "5")))],
            [new(Props(("P", 6)))],
        ]);
        // The scan accepts the number and the string "5"; the string "\0l5" shares the number's
        // term, which costs a page read and never a row.
        Assert.Equal([0, 1, 2], Pages(section, 4, equal: [("P", 5L)]));
    }

    /// <summary>
    /// The same meeting inside ONE page, where a builder that kept a term the first time it saw
    /// it and not again could take one of the two for a repeat of the other. For every typed
    /// form the walk files — a long, a double, both bools, a nil — beside the string that spells
    /// its term: in rows apart either way round, as the two elements of one array either way
    /// round, and repeated. Asked for by the typed value and by the string, the page is read;
    /// a page that holds neither is not.
    /// </summary>
    [Theory]
    [MemberData(nameof(TypedKindsAndOrders))]
    public void A_string_spelling_a_typed_term_and_the_typed_value_are_both_found_in_one_page(string kind, string order)
    {
        var (spelling, typed, literal) = TypedKinds[kind];
        string[][] rows = order.StartsWith('[') ? [order.Trim('[', ']').Split(',')] : [.. order.Split(',').Select(static v => new[] { v })];

        Row[] mixed =
        [
            .. rows.Select(values => new Row(ExceptionShapes.Pack((ref MessagePackWriter w) =>
            {
                w.WriteMapHeader(1);
                w.Write("P");
                if (values.Length > 1) w.WriteArrayHeader(values.Length);
                foreach (string value in values)
                {
                    if (value == "string") w.Write(spelling);
                    else                   typed(ref w);
                }
            }))),
        ];
        byte[] section = Build([mixed, [new(Props(("P", "neither")))]]);

        Assert.Equal([0], Pages(section, 2, equal: [("P", literal)], through: [["P"]]));
        Assert.Equal([0], Pages(section, 2, equal: [("P", spelling)], through: [["P"]]));
        Assert.Equal([1], Pages(section, 2, equal: [("P", "neither")], through: [["P"]]));
    }

    private delegate void PackValue(ref MessagePackWriter writer);

    private static readonly Dictionary<string, (string Spelling, PackValue Typed, object? Literal)> TypedKinds = new()
    {
        ["long"]   = ("\0l5",    static (ref MessagePackWriter w) => w.Write(5L),    5L),
        ["double"] = ("\0d2.5",  static (ref MessagePackWriter w) => w.Write(2.5d),  2.5d),
        ["true"]   = ("\0true",  static (ref MessagePackWriter w) => w.Write(true),  true),
        ["false"]  = ("\0false", static (ref MessagePackWriter w) => w.Write(false), false),
        ["nil"]    = ("\0null",  static (ref MessagePackWriter w) => w.WriteNil(),   null),
    };

    public static TheoryData<string, string> TypedKindsAndOrders
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (string kind in TypedKinds.Keys)
            foreach (string order in (string[])["string,typed", "typed,string", "[string,typed]", "[typed,string]", "typed,typed,string,typed,string"])
            {
                // A nil INSIDE an array is no typed value there: the reader reads the element as
                // the string "<null>" (LogEventSerializer.ReadArray) and the walk files it so. A
                // nil and the string "\0null" meet as a map's values, in the orders rows apart.
                if (kind == "nil" && order.StartsWith('[')) continue;
                data.Add(kind, order);
            }
            return data;
        }
    }

    /// <summary>
    /// An array or a map nested past <see cref="LogEventSerializer.MaxValueNesting"/> is null to
    /// the reader — a nil, or the string <c>"&lt;null&gt;"</c> as an element — and that is what
    /// the walk files of it, with nothing of what lies below. Arrays add nothing to the flatten
    /// depth, so they need this bound too. What stands beside the deep value, and every property
    /// after it, is filed as ever: the walk does not give the row up.
    /// </summary>
    [Fact]
    public void A_value_nested_past_the_readers_limit_is_filed_as_the_null_the_reader_makes_of_it()
    {
        const int Max = LogEventSerializer.MaxValueNesting;
        static void Arrays(ref MessagePackWriter w, int levels) { for (int i = 0; i < levels; i++) w.WriteArrayHeader(1); }
        static void After(ref MessagePackWriter w) { w.Write("P"); w.Write("after-deep"); }
        static Row Of(ExceptionShapes.PackAction pairs) => new(ExceptionShapes.Pack((ref MessagePackWriter w) => { w.WriteMapHeader(2); pairs(ref w); }));

        Row[][] deep =
        [
            // 0: as deep as the reader goes, and read whole.
            [Of(static (ref MessagePackWriter w) => { w.Write("Deep"); Arrays(ref w, Max); w.Write(7); After(ref w); })],
            // 1: the last array the reader opens holds a string and the one array too many.
            [Of(static (ref MessagePackWriter w) =>
            {
                w.Write("Deep"); Arrays(ref w, Max - 1);
                w.WriteArrayHeader(2); w.Write("beside"); w.WriteArrayHeader(1); w.Write("hidden");
                After(ref w);
            })],
            // 2: arrays to the bottom.
            [Of(static (ref MessagePackWriter w) => { w.Write("Deep"); Arrays(ref w, 10 * Max); w.Write("hidden"); After(ref w); })],
            // 3: maps to the bottom — past the flatten depth long before the reader's bound.
            [Of(static (ref MessagePackWriter w) =>
            {
                w.Write("Maps");
                for (int i = 0; i < 10 * Max; i++) { w.WriteMapHeader(1); w.Write("m"); }
                w.Write("hidden"); After(ref w);
            })],
            // 4: within the flatten depth by its maps, past the reader's bound by its arrays.
            [Of(static (ref MessagePackWriter w) => { w.Write("Deep"); Arrays(ref w, Max); w.WriteMapHeader(1); w.Write("m"); w.Write("hidden"); After(ref w); })],
            // 5: the map around the arrays is a level too.
            [Of(static (ref MessagePackWriter w) => { w.Write("Ctx"); w.WriteMapHeader(1); w.Write("Deep"); Arrays(ref w, Max); w.Write("hidden"); After(ref w); })],
            [new(Props(("P", "other")))],
        ];
        byte[] section = Build(deep);

        Assert.Equal([0], Pages(section, 7, equal: [("Deep", 7L)]));
        Assert.Equal([1, 2, 4], Pages(section, 7, equal: [("Deep", "<null>")]));
        Assert.Equal([1], Pages(section, 7, equal: [("Deep", "beside")]));
        Assert.Equal([5], Pages(section, 7, equal: [("Ctx" + Sep + "Deep", "<null>")]));
        Assert.Equal([0, 1, 2, 3, 4, 5], Pages(section, 7, equal: [("P", "after-deep")]));

        // The text of the null is cut where the null is filed, and nothing of what it hides is.
        Assert.Equal([1, 2, 4, 5], Pages(section, 7, texts: ["<null>"]));
        Assert.Equal([], Pages(section, 7, texts: ["hidden"]));
    }

    // ── The header fields ────────────────────────────────────────────────────

    [Fact]
    public void A_level_set_keeps_the_pages_holding_any_of_its_levels()
    {
        byte[] section = Build(Three);
        Assert.Equal([0, 2], Pages(section, 3, levels: [LogLevel.Information]));
        Assert.Equal([1], Pages(section, 3, levels: [LogLevel.Warning]));
        Assert.Equal([1, 2], Pages(section, 3, levels: [LogLevel.Warning, LogLevel.Error]));
        Assert.Equal([], Pages(section, 3, levels: [LogLevel.Fatal, LogLevel.Debug]));
        Assert.Equal([2], Pages(section, 3, levels: [LogLevel.Information, LogLevel.Error], equal: [("User", "carol")]));
    }

    [Fact]
    public void The_header_fields_are_found_under_their_buckets()
    {
        byte[] section = Build(Three);
        Assert.Equal([1], Pages(section, 3, equal: [(ClefFields.ServiceName, "billing")]));
        Assert.Equal([2], Pages(section, 3, equal: [(ClefFields.ServiceName, "svc.web")]));
        Assert.Equal([], Pages(section, 3, equal: [(ClefFields.ServiceName, "svc.api")]));
        Assert.Equal([2], Pages(section, 3, equal: [(ClefFields.ExceptionType, "system.timeoutexception")]));
        Assert.Equal([2], Pages(section, 3, equal: [(ClefFields.ExceptionExists, "true")]));
        Assert.Equal([2], Pages(section, 3, equal: [(ClefFields.TraceId, "0123456789abcdeffedcba9876543210")]));
        Assert.Equal([], Pages(section, 3, equal: [(ClefFields.TraceId, "0123456789abcdeffedcba9876543211")]));
        Assert.Equal([2], Pages(section, 3, equal: [(ClefFields.SpanId, "00000000000050aa")]));
        Assert.Equal([], Pages(section, 3, equal: [(ClefFields.SpanId, "00000000000050ab")]));
    }

    [Fact]
    public void A_template_is_found_whole_in_any_casing_and_a_property_of_its_text_is_not_it()
    {
        byte[] section = Build(Three);
        Assert.Equal([1], Pages(section, 3, template: "cache miss for {Path}"));
        Assert.Equal([2], Pages(section, 3, template: "SETTLEMENT failed FOR {order}"));
        Assert.Equal([0, 2], Pages(section, 3, template: "request handled"));   // the rows that name no template of their own
        Assert.Equal([], Pages(section, 3, template: "cache miss"));
        // "/health" is a Path's value in page 1 and no page's template.
        Assert.Equal([], Pages(section, 3, template: "/health"));
    }

    // ── Text ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("orders", new[] { 0 })]
    [InlineData("ORDERS", new[] { 0 })]
    [InlineData("ord", new[] { 0, 2 })]
    [InlineData("/api/orders/12345/items", new[] { 0 })]
    [InlineData("api/orders/12345/it", new[] { 0 })]
    [InlineData("api/orders/12346/it", new int[0])]
    [InlineData("health", new[] { 1 })]
    [InlineData("cache miss", new[] { 1 })]
    [InlineData("SETTLEMENT FAILED", new[] { 2 })]
    [InlineData("upstream did not answer", new[] { 2 })]
    [InlineData("TimeoutException", new[] { 2 })]
    [InlineData("404", new[] { 1 })]
    [InlineData("tru", new[] { 0 })]
    [InlineData("fals", new[] { 2 })]
    [InlineData("xyzzy", new int[0])]
    public void A_text_is_found_in_the_pages_whose_values_hold_it(string text, int[] pages)
    {
        byte[] section = Build(Three);
        Assert.Equal(pages, Pages(section, 3, texts: [text]));
    }

    [Fact]
    public void A_text_of_fewer_than_three_characters_asks_nothing()
    {
        byte[] section = Build(Three);
        Assert.True(PageIndexSection.TryOpen(section, 3, out var index));
        Assert.True(Ask(index.Shape, texts: ["ab"]).AsksNothing);
        Assert.Equal([0, 1, 2], Pages(section, 3, texts: ["ab"]));
    }

    [Fact]
    public void Text_other_than_ascii_is_found_in_any_casing()
    {
        byte[] section = Build(
        [
            [new(Props(("City", "Қазақстан Республикасы, Алматы қаласы")))],
            [new(Props(("City", "Привет, мир: журнал событий")), Template: "Ошибка обработки заказа {Id}")],
            [new(Props(("City", "naïve café — déjà vu")))],
        ]);
        Assert.Equal([0], Pages(section, 3, texts: ["қазақстан"]));
        Assert.Equal([0], Pages(section, 3, texts: ["АЛМАТЫ ҚАЛАСЫ"]));
        Assert.Equal([1], Pages(section, 3, texts: ["ЖУРНАЛ СОБЫТИЙ"]));
        Assert.Equal([1], Pages(section, 3, texts: ["обработки заказа"]));
        Assert.Equal([2], Pages(section, 3, texts: ["CAFÉ — DÉJÀ"]));
        Assert.Equal([], Pages(section, 3, texts: ["астана"]));
        Assert.Equal([0], Pages(section, 3, equal: [("City", "ҚАЗАҚСТАН РЕСПУБЛИКАСЫ, АЛМАТЫ ҚАЛАСЫ")]));
        Assert.Equal([1], Pages(section, 3, template: "ошибка ОБРАБОТКИ заказа {id}"));
    }

    /// <summary>
    /// What the longer grams are for. Four thousand identifiers of sixteen hex digits hold every
    /// trigram of that alphabet, so a page of them passes any identifier by its trigrams; the kept
    /// grams still tell its own identifiers from the others.
    /// </summary>
    [Fact]
    public void An_identifier_is_told_from_the_others_of_its_alphabet()
    {
        const int pages = 6, perPage = 3_000;
        var rng  = new Random(20261218);
        var ids  = new string[pages][];
        var rows = new Row[pages][];
        for (int p = 0; p < pages; p++)
        {
            ids[p]  = new string[perPage];
            rows[p] = new Row[perPage];
            for (int i = 0; i < perPage; i++)
            {
                ids[p][i]  = Convert.ToHexStringLower(BitConverter.GetBytes(rng.NextInt64())) + Convert.ToHexStringLower(BitConverter.GetBytes(rng.NextInt64()));
                rows[p][i] = new Row(Props(("RequestId", ids[p][i])));
            }
        }
        byte[] section = Build(rows);

        int byTrigramsAlone = 0, opened = 0;
        byte[] trigramsOnly = Build(rows, new PageIndexOptions { GramBits = 0 });
        for (int p = 0; p < pages; p++)
        {
            for (int i = 0; i < perPage; i += 150)
            {
                string middle = ids[p][i].Substring(7, 18);
                int[] held = Pages(section, pages, texts: [middle]);
                Assert.Contains(p, held);
                opened          += held.Length;
                byTrigramsAlone += Pages(trigramsOnly, pages, texts: [middle]).Length;
            }
        }
        int asked = pages * (perPage / 150);
        Assert.True(byTrigramsAlone >= asked * (pages - 1), $"{byTrigramsAlone} pages by trigrams for {asked} identifiers: the trigrams were expected to say nothing here");
        Assert.True(opened <= asked + asked / 10, $"{opened} pages opened for {asked} identifiers");

        // And an identifier no page holds opens next to none.
        int forNothing = 0;
        for (int i = 0; i < 200; i++)
            forNothing += Pages(section, pages, texts: [Convert.ToHexStringLower(BitConverter.GetBytes(rng.NextInt64())) + "0a"]).Length;
        Assert.True(forNothing <= 20, $"{forNothing} pages opened for 200 identifiers no page holds");

        // By value it is one term, and exact up to the filter's own error.
        Assert.Equal([3], Pages(section, pages, equal: [("RequestId", ids[3][17].ToUpperInvariant())]));
    }

    /// <summary>
    /// The premise the gram filter stands on, apart from any filter: what is kept of a text is
    /// kept of every text that holds it.
    /// </summary>
    [Theory]
    [InlineData(5, 8)]
    [InlineData(4, 5)]
    [InlineData(6, 11)]
    [InlineData(8, 1)]
    public void The_grams_kept_of_a_text_are_kept_of_every_text_that_holds_it(int length, int window)
    {
        var rng = new Random(length * 100 + window);
        const string alphabet = "abab0123456789cdef-_/ ";
        for (int round = 0; round < 3_000; round++)
        {
            var whole = new char[rng.Next(length + window - 1, 200)];
            for (int i = 0; i < whole.Length; i++)
                whole[i] = alphabet[rng.Next(round % 3 == 0 ? 2 : alphabet.Length)];   // every third text is nearly one repeated gram

            int partLength = rng.Next(length + window - 1, whole.Length + 1);
            int partStart  = rng.Next(0, whole.Length - partLength + 1);
            var part       = whole.AsSpan(partStart, partLength);

            var ofWhole = new ulong[whole.Length];
            var ofPart  = new ulong[part.Length];
            int w = PageIndexFormat.KeptGrams(whole, length, window, ofWhole);
            int p = PageIndexFormat.KeptGrams(part, length, window, ofPart);

            Assert.True(p >= 1, "a text of a window's length keeps a gram");
            var kept = new HashSet<ulong>(ofWhole.AsSpan(0, w).ToArray());
            for (int i = 0; i < p; i++)
                Assert.True(kept.Contains(ofPart[i]), $"round {round}: a gram kept of the part is not kept of the whole");
        }
    }

    [Fact]
    public void A_text_shorter_than_a_window_keeps_no_gram()
    {
        var kept = new ulong[64];
        Assert.Equal(0, PageIndexFormat.KeptGrams("abcdefghijk", 5, 8, kept));   // 7 grams, a window is 8
        Assert.True(PageIndexFormat.KeptGrams("abcdefghijkl", 5, 8, kept) >= 1);
    }

    // ── What the builder skips ─────────────────────────────────────────────────

    /// <summary>
    /// The builder does not cut the same text twice in a page, and tells "the same" by the bytes.
    /// Two texts of one length that share its memo's slot must both be cut, however they alternate.
    /// </summary>
    [Fact]
    public void Two_texts_that_share_a_memo_slot_are_both_searchable()
    {
        // Search for two different folded texts of one length whose value hashes agree in the low ten bits.
        var    bySlot = new Dictionary<int, string>();
        string? a = null, b = null;
        for (int i = 0; a is null; i++)
        {
            string text = "PAYLOAD-" + i.ToString("D10", CultureInfo.InvariantCulture) + "-TAIL";
            int    slot = (int)(PageIndexFormat.Value(System.Text.Encoding.UTF8.GetBytes(text)) & 1023);
            if (bySlot.TryGetValue(slot, out string? earlier)) (a, b) = (earlier, text);
            else bySlot[slot] = text;
        }

        byte[] section = Build(
        [
            [new(Props(("A", a))), new(Props(("B", b))), new(Props(("A", a))), new(Props(("B", b)))],
            [new(Props(("B", b))), new(Props(("A", a)))],
            [new(Props(("C", "something else entirely")))],
        ]);
        Assert.Equal([0, 1], Pages(section, 3, texts: [a!.ToLowerInvariant()]));
        Assert.Equal([0, 1], Pages(section, 3, texts: [b!.ToLowerInvariant()]));
    }

    [Fact]
    public void A_text_given_twice_and_a_text_too_long_to_remember_are_searchable_in_every_page()
    {
        string longText = string.Join(' ', Enumerable.Range(0, 60).Select(i => "word" + i.ToString(CultureInfo.InvariantCulture)));
        byte[] section = Build(
        [
            [new(Props(("M", longText))), new(Props(("M", longText))), new(Props(("M", "short text here")))],
            [new(Props(("M", "short text here"))), new(Props(("M", longText)))],
            [new(Props(("M", "nothing of either")))],
        ]);
        Assert.Equal([0, 1], Pages(section, 3, texts: ["word41 word42 word43"]));
        Assert.Equal([0, 1], Pages(section, 3, texts: ["SHORT TEXT HERE"]));
        Assert.Equal([0, 1], Pages(section, 3, equal: [("M", longText.ToUpperInvariant())]));
    }

    [Fact]
    public void A_template_repeated_through_a_page_is_in_the_next_page_too()
    {
        const string template = "payment {Id} was settled by the acquirer";
        byte[] section = Build(
        [
            [new(Template: template), new(Template: template), new(Template: template)],
            [new(Template: "another line of the log")],
            [new(Template: template)],
        ]);
        Assert.Equal([0, 2], Pages(section, 3, template: template));
        Assert.Equal([0, 2], Pages(section, 3, texts: ["settled by the acquirer"]));
        Assert.Equal([1], Pages(section, 3, texts: ["another line"]));
    }

    [Fact]
    public void A_bool_and_an_exception_are_given_to_every_page_that_has_one()
    {
        byte[] exception = new ExceptionInfo { Type = "System.IO.IOException", Message = "disk is full" }.ToBytes();
        byte[] section = Build(
        [
            [new(Props(("Ok", true)), Exception: exception), new(Props(("Ok", true)), Exception: exception)],
            [new(Props(("Ok", false)))],
            [new(Props(("Ok", true)), Exception: exception)],
        ]);
        Assert.Equal([0, 2], Pages(section, 3, equal: [(ClefFields.ExceptionExists, "true")]));
        Assert.Equal([0, 2], Pages(section, 3, equal: [("Ok", true)]));
        Assert.Equal([0, 2], Pages(section, 3, texts: ["true"]));
        Assert.Equal([1], Pages(section, 3, texts: ["false"]));
        Assert.Equal([0, 2], Pages(section, 3, texts: ["disk is full"]));
    }

    // ── What the group knows ─────────────────────────────────────────────────────

    /// <summary>
    /// A value absent from every page proves it absent only under a bucket the group filed
    /// something in. Of a bucket it never filed the index says nothing — the filter may reach its
    /// value by a path the walk files otherwise — and the rest of the question still stands.
    /// </summary>
    [Fact]
    public void A_bucket_no_row_of_the_group_filed_says_nothing()
    {
        byte[] section = Build(Three);
        Assert.Equal([0, 1, 2], Pages(section, 3, equal: [("Tenant", "acme")]));
        Assert.Equal([0, 1, 2], Pages(section, 3, equal: [("Order" + Sep + "Region", "kz")]));
        Assert.Equal([0, 1, 2], Pages(section, 3, equal: [("User" + Sep + "0", "alice")]));
        Assert.Equal([], Pages(section, 3, equal: [("User", "acme")]));

        Assert.Equal([1], Pages(section, 3, equal: [("Tenant", "acme"), ("User", "bob")]));
        Assert.Equal([], Pages(section, 3, equal: [("Tenant", "acme"), ("User", "erin")]));
        Assert.Equal([2], Pages(section, 3, equal: [("Tenant", "acme")], texts: ["settlement failed"]));
        Assert.Equal([1], Pages(section, 3, equal: [("Tenant", "acme")], levels: [LogLevel.Warning]));
    }

    /// <summary>One row is enough for the whole group to know a bucket: the pages without it are then ruled out.</summary>
    [Fact]
    public void A_bucket_filed_in_one_page_is_known_to_all_of_them()
    {
        byte[] section = Build(Three);
        // Order → Currency is in the last page alone, Path in the first two.
        Assert.Equal([2], Pages(section, 3, equal: [("Order" + Sep + "Currency", "KZT")]));
        Assert.Equal([], Pages(section, 3, equal: [("Order" + Sep + "Currency", "USD")]));
        Assert.Equal([1], Pages(section, 3, equal: [("Path", "/health")]));
        Assert.Equal([], Pages(section, 3, equal: [("Path", "/nowhere")]));

        Assert.True(PageIndexSection.TryOpen(section, 3, out var index));
        // The header's eight, and the fixture's: User, Status, Path, Cached, Note, Order → Total,
        // Order → Currency, and the key spelled "Order.Total".
        Assert.Equal(16, index.Buckets);
        // And seven properties: the six keys of the rows' own maps and the one spelled with a dot.
        Assert.Equal(7, index.Names);
        Assert.True(index.Knows(PageIndexFormat.Bucket("User"u8)));
        Assert.True(index.Knows(PageIndexFormat.Bucket("Order\u0001Currency"u8)));
        Assert.True(index.Knows(PageIndexFormat.Bucket("Order.Total"u8)));
        Assert.False(index.Knows(PageIndexFormat.Bucket("Tenant"u8)));
        Assert.False(index.Knows(PageIndexFormat.Bucket("user"u8)));
        Assert.False(index.Knows(PageIndexFormat.Bucket("Order"u8)));
    }

    /// <summary>
    /// A property no row of the group has is in no page. A value is read through a key of the
    /// event's own map, the section lists every such key its rows have, and a question that says
    /// which keys an equality is read through is answered by them where the bucket is unknown.
    /// One that does not say — a field of the header is read off no map — is told nothing, as
    /// before.
    /// </summary>
    [Fact]
    public void A_property_no_row_of_the_group_has_is_in_no_page()
    {
        byte[] section = Build(Three);
        Assert.Equal([], Pages(section, 3, equal: [("Tenant", "acme")], through: [["Tenant"]]));
        Assert.Equal([0, 1, 2], Pages(section, 3, equal: [("Tenant", "acme")], through: [null]));
        Assert.Equal([0, 1, 2], Pages(section, 3, equal: [("Tenant", "acme")], through: [[]]));
        Assert.Equal([0, 1, 2], Pages(section, 3, equal: [("Tenant", "acme")]));

        // One key of an equality's is enough, the first or a later one: Order is a property of
        // the group, and so is the key spelled "Order.Total".
        Assert.Equal([0, 1, 2], Pages(section, 3, equal: [("Order" + Sep + "Region", "kz")], through: [["Order", "Order.Region"]]));
        Assert.Equal([0, 1, 2], Pages(section, 3, equal: [("Region" + Sep + "Code", "kz")], through: [["Region", "Order.Total"]]));
        Assert.Equal([], Pages(section, 3, equal: [("Region" + Sep + "Code", "kz")], through: [["Region", "Region.Code"]]));

        // A name is a key whole and as it is spelled: not a part of one, not another casing, not
        // a key that lies under one.
        Assert.Equal([], Pages(section, 3, equal: [("user", "alice")], through: [["user"]]));
        Assert.Equal([], Pages(section, 3, equal: [("Use", "alice")], through: [["Use"]]));
        Assert.Equal([], Pages(section, 3, equal: [("Total", "15")], through: [["Total"]]));
        Assert.Equal([], Pages(section, 3, equal: [("Currency", "KZT")], through: [["Currency"]]));

        // One equality no row can meet answers for the filter, wherever it stands in it.
        Assert.Equal([], Pages(section, 3, equal: [("User", "bob"), ("Tenant", "acme")], through: [["User"], ["Tenant"]]));
        Assert.Equal([], Pages(section, 3, equal: [("Tenant", "acme"), ("User", "bob")], through: [["Tenant"], ["User"]]));
        Assert.Equal([1], Pages(section, 3, equal: [("User", "bob"), ("Tenant", "acme")], through: [["User"], null]));
        Assert.Equal([], Pages(section, 3, equal: [("Tenant", "acme")], texts: ["settlement failed"], through: [["Tenant"]]));

        // A bucket the group knows is asked as it was: the keys are not looked at.
        Assert.Equal([1], Pages(section, 3, equal: [("User", "bob")], through: [["Nobody"]]));
    }

    /// <summary>One row for each of <paramref name="count"/> properties no other row has: P0, P1, … with the values v0, v1, …</summary>
    private static Row[] RowsOfTheirOwnProperties(int from, int count)
    {
        var rows = new Row[count];
        for (int r = 0; r < count; r++) rows[r] = new Row(Props(("P" + (from + r), "v" + (from + r))));
        return rows;
    }

    /// <summary>
    /// THE TWO LISTS ARE BOUNDED. A group whose rows each bring a property of their own has as
    /// many names as rows; its lists hold the first <see cref="PageIndexFormat.MaxListed"/> and the
    /// section says each was cut short. What a cut list holds is asked as ever. What it does not
    /// hold is not ruled out by it, either way: a property the group has beyond the list is
    /// found, since nothing is known of its bucket and every page is read; and a property no row
    /// has, which a whole list would have answered with no page at all, is no longer one the
    /// group can deny.
    /// </summary>
    [Fact]
    public void A_group_of_more_properties_than_a_list_holds_says_so_and_rules_nothing_out_by_what_it_left_out()
    {
        const int perPage = PageIndexFormat.MaxListed / 2 + 8;   // three pages: one and a half lists' worth
        byte[] section = Build(
        [
            RowsOfTheirOwnProperties(0, perPage), RowsOfTheirOwnProperties(perPage, perPage), RowsOfTheirOwnProperties(2 * perPage, perPage),
        ]);
        Assert.True(PageIndexSection.TryOpen(section, 3, out var index));
        Assert.False(index.ListsEveryBucket);
        Assert.False(index.ListsEveryName);
        Assert.Equal(PageIndexFormat.MaxListed, index.Buckets);
        Assert.Equal(PageIndexFormat.MaxListed, index.Names);

        // A property the lists hold: its bucket is known, and the pages are asked.
        Assert.Equal([0], Pages(section, 3, equal: [("P0", "v0")], through: [["P0"]]));
        Assert.Equal([1], Pages(section, 3, equal: [("P" + perPage, "v" + perPage)], through: [["P" + perPage]]));

        // One the lists left out, in the last page: no page is ruled out, its own least of all.
        string beyond = "P" + (3 * perPage - 1);
        Assert.False(index.Knows(PageIndexFormat.Bucket(System.Text.Encoding.UTF8.GetBytes(beyond))));
        Assert.Equal([0, 1, 2], Pages(section, 3, equal: [(beyond, "v" + (3 * perPage - 1))], through: [[beyond]]));

        // One no row has: a whole list says so and the group is not read; a cut one cannot.
        Assert.Equal([0, 1, 2], Pages(section, 3, equal: [("Tenant", "acme")], through: [["Tenant"]]));
        // Beside an equality the pages can be asked, it takes no page away either.
        Assert.Equal([0], Pages(section, 3, equal: [("P0", "v0"), ("Tenant", "acme")], through: [["P0"], ["Tenant"]]));
    }

    /// <summary>
    /// A list is cut short by the first entry it has no room for, and by nothing before it: a
    /// list exactly full holds everything, and a property met again changes nothing. The bucket
    /// list starts with the eight buckets of the header's fields, so it is full eight properties
    /// before the property list is.
    /// </summary>
    [Theory]
    [InlineData(PageIndexFormat.MaxListed - 8, false, false)]
    [InlineData(PageIndexFormat.MaxListed - 7, true, false)]
    [InlineData(PageIndexFormat.MaxListed, true, false)]
    [InlineData(PageIndexFormat.MaxListed + 1, true, true)]
    public void A_list_is_cut_short_by_the_first_entry_it_has_no_room_for(int properties, bool bucketsCut, bool namesCut)
    {
        // The last row has a property the group has met: the first row's.
        byte[] section = Build([[.. RowsOfTheirOwnProperties(0, properties), new Row(Props(("P0", "v0")))]]);
        Assert.True(PageIndexSection.TryOpen(section, 1, out var index));

        Assert.Equal(!bucketsCut, index.ListsEveryBucket);
        Assert.Equal(!namesCut, index.ListsEveryName);
        Assert.Equal(Math.Min(properties + 8, PageIndexFormat.MaxListed), index.Buckets);
        Assert.Equal(Math.Min(properties, PageIndexFormat.MaxListed), index.Names);

        // A property no row has is denied by a whole property list, whatever became of the bucket list.
        Assert.Equal(namesCut ? [0] : [], Pages(section, 1, equal: [("Tenant", "acme")], through: [["Tenant"]]));
    }

    /// <summary>
    /// A page taken from another group brings that group's lists, and what those lists say of
    /// themselves: taken from a group whose lists were cut short, it makes its new group's cut
    /// short too, though the new group has room — the page's rows may have what was left out.
    /// And lists that were whole are cut short where they no longer fit together.
    /// </summary>
    [Fact]
    public void A_page_taken_from_another_group_brings_what_its_lists_left_out()
    {
        byte[] cut   = Build([RowsOfTheirOwnProperties(0, PageIndexFormat.MaxListed + 1)]);
        byte[] whole = Build([RowsOfTheirOwnProperties(0, PageIndexFormat.MaxListed - 8)]);
        byte[] other = Build([[new Row(Props(("Tenant", "acme")))]]);

        using (var builder = new PageIndexBuilder())
        {
            Assert.True(builder.Accepts(cut, 1));
            builder.AddPage(cut, 1, 0);
            Assert.True(PageIndexSection.TryOpen(builder.Serialise(), 1, out var taken));
            Assert.False(taken.ListsEveryBucket);
            Assert.False(taken.ListsEveryName);
        }

        using (var builder = new PageIndexBuilder())
        {
            builder.AddPage(other, 1, 0);
            builder.AddPage(cut, 1, 0);
            byte[] section = builder.Serialise();
            Assert.True(PageIndexSection.TryOpen(section, 2, out var taken));
            Assert.False(taken.ListsEveryBucket);
            Assert.False(taken.ListsEveryName);
            Assert.Equal(PageIndexFormat.MaxListed, taken.Buckets);
            Assert.Equal(PageIndexFormat.MaxListed, taken.Names);
            // Tenant came first and is listed; a property of the cut group's that is not listed is not denied.
            Assert.Equal([0], Pages(section, 2, equal: [("Tenant", "acme")], through: [["Tenant"]]));
            Assert.Equal([0, 1], Pages(section, 2, equal: [("Nobody", "x")], through: [["Nobody"]]));
        }

        // Two whole lists that do not fit into one: the bucket list is full with the first group's,
        // and the second group's one bucket is the entry it has no room for.
        using (var builder = new PageIndexBuilder())
        {
            builder.AddPage(whole, 1, 0);
            builder.AddPage(other, 1, 0);
            byte[] section = builder.Serialise();
            Assert.True(PageIndexSection.TryOpen(section, 2, out var taken));
            Assert.False(taken.ListsEveryBucket);
            Assert.True(taken.ListsEveryName);
            Assert.Equal(PageIndexFormat.MaxListed, taken.Buckets);
            Assert.Equal(PageIndexFormat.MaxListed - 7, taken.Names);
            // Tenant's bucket is not listed, so its value is not asked of the pages; its name is, so the group is read.
            Assert.Equal([0, 1], Pages(section, 2, equal: [("Tenant", "acme")], through: [["Tenant"]]));
            Assert.Equal([], Pages(section, 2, equal: [("Nobody", "x")], through: [["Nobody"]]));
        }

        // And two whole lists of properties: the second group's sixteen find room for eight. The
        // list was cut short here, by a page that was taken, and by no group it came from; it
        // says so, and not one of the sixteen is denied, listed or left out.
        byte[] more = Build([RowsOfTheirOwnProperties(PageIndexFormat.MaxListed, 16)]);
        using (var builder = new PageIndexBuilder())
        {
            builder.AddPage(whole, 1, 0);
            builder.AddPage(more, 1, 0);
            byte[] section = builder.Serialise();
            Assert.True(PageIndexSection.TryOpen(section, 2, out var taken));
            Assert.False(taken.ListsEveryName);
            Assert.Equal(PageIndexFormat.MaxListed, taken.Names);
            for (int p = PageIndexFormat.MaxListed; p < PageIndexFormat.MaxListed + 16; p++)
                Assert.Equal([0, 1], Pages(section, 2, equal: [("P" + p, "v" + p)], through: [["P" + p]]));
        }
    }

    /// <summary>
    /// A flag this build does not know says the lists mean something it cannot tell: such a
    /// section is not used, and its pages are read. The two it knows are read as they are.
    /// </summary>
    [Theory]
    [InlineData((byte)0, true)]
    [InlineData(PageIndexFormat.BucketsCut, true)]
    [InlineData(PageIndexFormat.NamesCut, true)]
    [InlineData((byte)(PageIndexFormat.BucketsCut | PageIndexFormat.NamesCut), true)]
    [InlineData(PageIndexFormat.TextsCut, true)]
    [InlineData((byte)(PageIndexFormat.BucketsCut | PageIndexFormat.NamesCut | PageIndexFormat.TextsCut), true)]
    [InlineData((byte)8, false)]
    [InlineData((byte)(0x80 | PageIndexFormat.NamesCut), false)]
    public void A_section_with_a_flag_this_build_does_not_know_is_not_used(byte flags, bool used)
    {
        byte[] section = Build(Three);
        section[11] = flags;
        Assert.Equal(used, PageIndexSection.TryOpen(section, 3, out var index, checksum: false));
        if (!used) return;
        Assert.Equal((flags & PageIndexFormat.BucketsCut) == 0, index.ListsEveryBucket);
        Assert.Equal((flags & PageIndexFormat.NamesCut) == 0, index.ListsEveryName);
        Assert.Equal((flags & PageIndexFormat.TextsCut) == 0, index.ListsEveryText);
    }

    /// <summary>
    /// A property is listed whatever is under it. A value of which nothing is filed — an empty
    /// map, a map below the depth the section was flattened to, an empty list, a map whose keys
    /// are numbers — is read through its key like any other, and may be what a filter the walk
    /// does not follow reaches. Its bucket is unknown and its name is not: of such a property
    /// the group says nothing.
    /// </summary>
    [Fact]
    public void A_property_is_listed_whatever_is_under_it()
    {
        byte[] numbered = [0x81, 0x01, 0xA1, (byte)'x'];   // { 1: "x" }
        byte[] none     = [0x90];                          // []
        Row[][] rows =
        [[
            new(Props(("Empty", Props()), ("Deep", Props(("B", Props(("C", "v"))))), ("None", none),
                      ("Numbered", numbered), ("Nil", null), ("Plain", "x"))),
        ]];
        byte[] section = Build(rows, depth: 1);
        Assert.True(PageIndexSection.TryOpen(section, 1, out var index));

        string[] keys = ["Empty", "Deep", "None", "Numbered", "Nil", "Plain"];
        Assert.Equal(keys.Length, index.Names);
        foreach (string key in keys)
            Assert.True(index.Has(PageIndexFormat.Name(System.Text.Encoding.UTF8.GetBytes(key))), key);
        Assert.False(index.Has(PageIndexFormat.Name("B"u8)));
        Assert.False(index.Has(PageIndexFormat.Name("Deep\u0001B"u8)));
        Assert.False(index.Has(PageIndexFormat.Name("plain"u8)));
        Assert.False(index.Has(PageIndexFormat.Name("@service"u8)));

        // Listed is not known: of the six, two filed a value — the nil and the text.
        Assert.Equal(8 + 2, index.Buckets);
        Assert.False(index.Knows(PageIndexFormat.Bucket("Empty"u8)));
        Assert.False(index.Knows(PageIndexFormat.Bucket("Deep"u8)));
        Assert.False(index.Knows(PageIndexFormat.Bucket("Deep\u0001B\u0001C"u8)));

        Assert.Equal([0], Pages(section, 1, equal: [("Deep" + Sep + "B" + Sep + "C", "v")], through: [["Deep", "Deep.B.C"]]));
        Assert.Equal([0], Pages(section, 1, equal: [("Empty" + Sep + "X", "v")], through: [["Empty", "Empty.X"]]));
        Assert.Equal([0], Pages(section, 1, equal: [("None", "v")], through: [["None"]]));
        Assert.Equal([0], Pages(section, 1, equal: [("Numbered" + Sep + "1", "x")], through: [["Numbered", "Numbered.1"]]));
        Assert.Equal([], Pages(section, 1, equal: [("Gone" + Sep + "B", "v")], through: [["Gone", "Gone.B"]]));
    }

    /// <summary>
    /// A key that is not UTF-8 is listed in the spelling a filter can ask for it in — each bad
    /// sequence one U+FFFD, as its bucket is — and a group with no row at all lists none.
    /// </summary>
    [Fact]
    public void A_key_is_listed_as_a_filter_spells_it()
    {
        byte[] props = [0x81, 0xA2, (byte)'a', 0xFF, 0xA1, (byte)'v'];   // { "a\xFF": "v" }
        Row[][] one = [[new(props)]];
        byte[] section = Build(one);
        Assert.True(PageIndexSection.TryOpen(section, 1, out var index));
        Assert.Equal(1, index.Names);
        Assert.True(index.Has(PageIndexFormat.Name("a\uFFFD"u8)));
        Assert.False(index.Has(PageIndexFormat.Name([(byte)'a', 0xFF])));
        Assert.Equal([0], Pages(section, 1, equal: [("a\uFFFD", "v")], through: [["a\uFFFD"]]));
        Assert.Equal([], Pages(section, 1, equal: [("a\uFFFD", "w")], through: [["a\uFFFD"]]));

        Row[][] bare = [[new()]];
        Assert.True(PageIndexSection.TryOpen(Build(bare), 1, out var empty));
        Assert.Equal(0, empty.Names);
        Assert.False(empty.Has(0));
        Assert.Equal([], Pages(Build(bare), 1, equal: [("User", "alice")], through: [["User"]]));
        Assert.Equal([0], Pages(Build(bare), 1, equal: [("User", "alice")]));
    }

    /// <summary>
    /// A property's name is hashed from the bytes the row holds, and a filter names it by the
    /// string those bytes decode to. Two names that are not valid UTF-8 decode alike — each bad
    /// byte to U+FFFD — so they are ONE property to a filter, and the rows of both have to be
    /// found under it: a second name that took the first's place would leave a value of the
    /// first's "known to be absent", and drop a row the scan returns.
    /// </summary>
    [Fact]
    public void Property_names_that_decode_alike_are_one_property()
    {
        Row[][] alike =
        [
            [new([0x81, 0xA2, (byte)'a', 0xFF, 0xA1, (byte)'x'])],      // { "a\xFF": "x" }
            [new([0x81, 0xA2, (byte)'a', 0xFE, 0xA1, (byte)'y'])],      // { "a\xFE": "y" }
            [new([0x81, 0xA2, (byte)'a', 0xFE, 0xA1, (byte)'x'])],      // { "a\xFE": "x" }
            [new(Props(("b", "x")))],
        ];
        byte[] section = Build(alike);
        const string decoded = "a\uFFFD";

        Assert.Equal([0, 2], Pages(section, 4, equal: [(decoded, "x")], through: [[decoded]]));
        Assert.Equal([1],    Pages(section, 4, equal: [(decoded, "y")], through: [[decoded]]));
        Assert.Equal([],     Pages(section, 4, equal: [(decoded, "z")], through: [[decoded]]));

        // One name between them, and the other row's beside it.
        Assert.True(PageIndexSection.TryOpen(section, 4, out var index));
        Assert.Equal(2, index.Names);
    }

    /// <summary>
    /// The header's buckets are known where no row filed anything in them. A row that has a
    /// service, a trace or an exception files it, whatever else it carries, so a group with none
    /// answers "no page" — it does not send a search for exceptions through every page of a
    /// group that has none.
    /// </summary>
    [Fact]
    public void The_headers_buckets_are_known_to_a_group_that_filed_nothing_in_them()
    {
        Row[][] plain = [[new(Props(("User", "alice")))], [new(Props(("User", "bob")))]];
        byte[] section = Build(plain);
        Assert.Equal([], Pages(section, 2, equal: [(ClefFields.ServiceName, "billing")]));
        Assert.Equal([], Pages(section, 2, equal: [(ClefFields.TraceId, "0123456789abcdeffedcba9876543210")]));
        Assert.Equal([], Pages(section, 2, equal: [(ClefFields.SpanId, "00000000000050aa")]));
        Assert.Equal([], Pages(section, 2, equal: [(ClefFields.ExceptionExists, "true")]));
        Assert.Equal([], Pages(section, 2, equal: [(ClefFields.ExceptionType, "system.timeoutexception")]));
        Assert.Equal([], Pages(section, 2, equal: [(ClefFields.ExceptionInnerType, "system.io.ioexception")]));
        Assert.Equal([], Pages(section, 2, levels: [LogLevel.Fatal]));

        Row[][] bare = [[new(Props(("User", "alice")), Template: "")]];
        Assert.Equal([], Pages(Build(bare), 1, template: "request handled"));
    }

    /// <summary>
    /// A section says how deep its properties were flattened, and holds nothing below that: not a
    /// bucket, not a character of text. What a question may ask of it is the caller's to cut to
    /// that depth (<c>CompiledFilter.ForIndexDepth</c>).
    ///
    /// <para>A negative setting walks no property, and its section says that and not a depth: the
    /// header's byte for it, taken for a depth, was the deepest there is, and a question cut to
    /// that was asked of a section that holds nothing. A setting past what the byte holds is
    /// recorded as the last depth below that mark.</para>
    /// </summary>
    [Theory]
    [InlineData(-1,   -1)]
    [InlineData(-7,   -1)]
    [InlineData(0,     0)]
    [InlineData(1,     1)]
    [InlineData(5,     5)]
    [InlineData(254, 254)]
    [InlineData(255, 254)]
    [InlineData(1000, 254)]
    public void A_section_says_how_deep_it_was_flattened_and_holds_nothing_below(int depth, int recorded)
    {
        // A → { B → { C }, Flat }: Flat is one map level below the top, C two.
        byte[] inner = Props(("C", "deepvalue"));
        byte[] outer = Props(("B", inner), ("Flat", "shallowvalue"));
        Row[][] nested = [[new(Props(("A", outer)))]];
        byte[] section = Build(nested, depth: depth);
        Assert.True(PageIndexSection.TryOpen(section, 1, out var index));
        Assert.Equal(recorded, index.Shape.Depth);

        Assert.Equal(depth >= 1, index.Knows(PageIndexFormat.Bucket("A\u0001Flat"u8)));
        Assert.Equal(depth >= 2, index.Knows(PageIndexFormat.Bucket("A\u0001B\u0001C"u8)));
        // Below its depth the section holds no text either: asked all the same, it would deny the row.
        Assert.Equal(depth >= 1 ? [0] : [], Pages(section, 1, texts: ["shallowvalue"]));
        Assert.Equal(depth >= 2 ? [0] : [], Pages(section, 1, texts: ["deepvalue"]));
        // And an equality below it meets a bucket the group does not know.
        Assert.Equal([0], Pages(section, 1, equal: [("A" + Sep + "B" + Sep + "C", "deepvalue")]));
        Assert.Equal(depth >= 2 ? [] : [0], Pages(section, 1, equal: [("A" + Sep + "B" + Sep + "C", "other")]));
    }

    // ── Pages ───────────────────────────────────────────────────────────────

    [Fact]
    public void A_page_is_what_was_added_between_two_ends_and_an_end_with_no_row_adds_none()
    {
        using var builder = new PageIndexBuilder();
        builder.EndPage();
        Assert.Equal(0, builder.Pages);

        var one = new SegmentEventRef(1, 1, LogLevel.Information, 0, 0, 0, "first", null, Props(("K", "one")));
        var two = new SegmentEventRef(2, 2, LogLevel.Information, 0, 0, 0, "second", null, Props(("K", "two")));
        builder.Add(0, in one);
        builder.EndPage();
        builder.EndPage();
        Assert.Equal(1, builder.Pages);

        // Rows left without an end are a page when the section is written.
        builder.Add(1, in two);
        byte[] section = builder.Serialise();
        Assert.Equal(2, builder.Pages);
        Assert.Equal([0], Pages(section, 2, equal: [("K", "one")]));
        Assert.Equal([1], Pages(section, 2, equal: [("K", "two")]));
    }

    [Fact]
    public void The_sink_reports_one_section_where_the_first_of_three_is_expected()
    {
        using var builder = new PageIndexBuilder();
        var ev = new SegmentEventRef(1, 1, LogLevel.Information, 0, 0, 0, "first", null, EmptyMap);
        builder.Add(0, in ev);
        builder.EndPage();

        var file = new MemoryStream();
        file.Write(new byte[100]);
        ((ISegmentIndexSink)builder).WriteSections(file, out long inverted, out long trigram, out long bloom);

        Assert.Equal(100, inverted);
        Assert.Equal(0, trigram);
        Assert.Equal(0, bloom);
        byte[] all    = file.ToArray();
        int    length = (int)BinaryPrimitives.ReadUInt32LittleEndian(all.AsSpan(100));
        Assert.Equal(all.Length, 104 + length);
        Assert.Equal(PageIndexSection.Magic, BinaryPrimitives.ReadUInt32LittleEndian(all.AsSpan(104)));
        Assert.True(PageIndexSection.TryOpen(all.AsSpan(104, length), 1, out _));
    }

    // ── A section that cannot be believed ────────────────────────────────────────

    [Fact]
    public void A_section_with_any_byte_changed_is_not_used()
    {
        byte[] section = Build(Three);
        Assert.True(PageIndexSection.TryOpen(section, 3, out _));

        for (int at = 0; at < section.Length; at += Math.Max(1, section.Length / 300))
        {
            byte[] changed = (byte[])section.Clone();
            changed[at] ^= 0x10;
            Assert.False(PageIndexSection.TryOpen(changed, 3, out _), $"byte {at} of {section.Length}");
        }
    }

    [Fact]
    public void A_section_of_another_length_version_or_page_count_is_not_used()
    {
        byte[] section = Build(Three);
        Assert.False(PageIndexSection.TryOpen(section, 2, out _));
        Assert.False(PageIndexSection.TryOpen(section, 4, out _));
        Assert.False(PageIndexSection.TryOpen(section.AsSpan(0, section.Length - 1), 3, out _));
        Assert.False(PageIndexSection.TryOpen(section.AsSpan(0, 20), 3, out _));
        // Cut inside the directory, and inside the list of buckets after it.
        Assert.False(PageIndexSection.TryOpen(section.AsSpan(0, 24 + 3 * 12 - 2), 3, out _));
        Assert.False(PageIndexSection.TryOpen(section.AsSpan(0, 24 + 3 * 12 + 4 + 5 * 8), 3, out _));
        // And inside the list of properties after that: sixteen buckets, then seven names.
        Assert.False(PageIndexSection.TryOpen(section.AsSpan(0, 24 + 3 * 12 + 4 + 16 * 8 + 2), 3, out _));
        Assert.False(PageIndexSection.TryOpen(section.AsSpan(0, 24 + 3 * 12 + 4 + 16 * 8 + 4 + 3 * 8), 3, out _));
        Assert.False(PageIndexSection.TryOpen(default, 0, out _));
        Assert.False(PageIndexSection.TryOpen([.. section, 0], 3, out _));

        // A later version, with a checksum that is right for it.
        byte[] later = (byte[])section.Clone();
        later[4]++;
        BinaryPrimitives.WriteUInt32LittleEndian(later.AsSpan(later.Length - 4), Crc32c.Append(0, later.AsSpan(0, later.Length - 4)));
        Assert.False(PageIndexSection.TryOpen(later, 3, out _));

        // A section of another kind begins otherwise.
        Assert.False(PageIndexSection.TryOpen([0xFF, 0xFF, 0xFF, 0xFF, .. new byte[60]], 3, out _));
    }

    /// <summary>
    /// A caller that means to ask the checksum itself — once it knows it has a question, or not
    /// at all for bytes found sound a moment ago — opens the section without it. What the bytes
    /// say of their own shape is checked either way; whether they are the builder's is what
    /// <see cref="PageIndexSection.ChecksumHolds()"/> answers.
    /// </summary>
    [Fact]
    public void A_section_opened_without_its_checksum_still_says_whether_it_holds()
    {
        byte[] section = Build(Three);
        Assert.True(PageIndexSection.TryOpen(section, 3, out var sound, checksum: false));
        Assert.True(sound.ChecksumHolds());

        // One bit of the last page's filters, five bytes before the checksum.
        byte[] damaged = (byte[])section.Clone();
        damaged[^9] ^= 0x10;
        Assert.False(PageIndexSection.TryOpen(damaged, 3, out _));
        Assert.True(PageIndexSection.TryOpen(damaged, 3, out var opened, checksum: false));
        Assert.False(opened.ChecksumHolds());
        Assert.Equal(sound.Shape, opened.Shape);

        // One bit of the checksum itself.
        byte[] other = (byte[])section.Clone();
        other[^1] ^= 0x80;
        Assert.False(PageIndexSection.TryOpen(other, 3, out _));
        Assert.True(PageIndexSection.TryOpen(other, 3, out opened, checksum: false));
        Assert.False(opened.ChecksumHolds());

        // The shape is not taken on trust.
        Assert.False(PageIndexSection.TryOpen(section.AsSpan(0, section.Length - 1), 3, out _, checksum: false));
        Assert.False(PageIndexSection.TryOpen([.. section, 0], 3, out _, checksum: false));
        Assert.False(PageIndexSection.TryOpen(section, 4, out _, checksum: false));
        Assert.False(PageIndexSection.TryOpen(default, 0, out _, checksum: false));
    }

    // ── Filters switched off, and questions that cannot be believed ──────────────────

    [Fact]
    public void A_section_without_a_filter_is_not_asked_through_it()
    {
        byte[] noTrigrams = Build(Three, new PageIndexOptions { TrigramBits = 0 });
        byte[] noGrams    = Build(Three, new PageIndexOptions { GramBits = 0 });
        byte[] termsOnly  = Build(Three, new PageIndexOptions { TrigramBits = 0, GramBits = 0 });

        // A short text has only trigrams to be asked through; a long one has both.
        Assert.Equal([0, 1, 2], Pages(noTrigrams, 3, texts: ["orders"]));
        Assert.Equal([0], Pages(noTrigrams, 3, texts: ["/api/orders/12345/items"]));
        Assert.Equal([0], Pages(noGrams, 3, texts: ["orders"]));
        Assert.Equal([0], Pages(noGrams, 3, texts: ["/api/orders/12345/items"]));
        Assert.Equal([0, 1, 2], Pages(termsOnly, 3, texts: ["/api/orders/12345/items"]));

        // The terms answer the same in all of them.
        foreach (byte[] section in new[] { noTrigrams, noGrams, termsOnly })
            Assert.Equal([1], Pages(section, 3, equal: [("User", "bob")]));

        Assert.True(termsOnly.Length < noGrams.Length && noGrams.Length < Build(Three).Length);
    }

    [Fact]
    public void A_literal_this_host_compares_otherwise_than_the_table_is_not_asked_about()
    {
        byte[] section = Build(
        [
            [new(Props(("City", "αθηνα")))],
            [new(Props(("City", "καλη μερα σε ολους")))],
        ]);
        Assert.Equal([], Pages(section, 2, equal: [("City", "ΟΔΟΣ")]));
        Assert.Equal([], Pages(section, 2, texts: ["ΟΔΟΣ ΑΘΗΝΑΣ ΚΑΙ ΠΕΙΡΑΙΩΣ"]));

        using (CaseFold.UseHostDriftForTest("Σσς"))
        {
            // The literal holds a character the host folds its own way: nothing is proved.
            Assert.Equal([0, 1], Pages(section, 2, equal: [("City", "ΟΔΟΣ")]));
            // A text is still asked through the trigrams that do not touch that character.
            Assert.Equal([1], Pages(section, 2, texts: ["ΚΑΛΗ ΜΕΡΑ ΣΕ ΟΛΟΥΣ"]));
            Assert.Equal([], Pages(section, 2, texts: ["ΑΝΤΙΟ ΣΕ ΟΛΟΥΣ"]));
            // And a literal without it is asked as ever.
            Assert.Equal([0], Pages(section, 2, equal: [("City", "ΑΘΗΝΑ")]));
        }
    }

    /// <summary>
    /// A kept gram is the least of a window, and a window with a doubted character in it may keep
    /// another gram on this host than the builder kept. So a text with any doubted character is
    /// not asked through its grams at all — here every gram and every trigram holds one, and the
    /// page stays.
    /// </summary>
    [Fact]
    public void A_text_with_a_doubted_character_is_not_asked_through_its_grams()
    {
        // The table folds ё and е apart; a host that equated them would match this row.
        const string stored = "aёbcёdeёfgёhiёjkёlm", asked = "AЕBCЕDEЕFGЕHIЕJKЕLM";
        byte[] section = Build([[new(Props(("Street", stored)))]]);
        Assert.Equal([], Pages(section, 1, texts: [asked]));

        using (CaseFold.UseHostDriftForTest("ёеЁЕ"))
            Assert.Equal([0], Pages(section, 1, texts: [asked]));
    }

    [Fact]
    public void A_host_that_folds_into_ascii_is_asked_nothing()
    {
        byte[] section = Build(Three);
        using (CaseFold.UseHostDriftForTest("sſ"))
        {
            Assert.True(CaseFold.HostDisagreesOnAscii);
            Assert.Equal([0, 1, 2], Pages(section, 3, equal: [("User", "erin")]));
            Assert.Equal([0, 1, 2], Pages(section, 3, texts: ["xyzzy"]));
        }
    }

    [Fact]
    public void A_section_folded_by_another_table_is_asked_about_ascii_only()
    {
        byte[] section = Build(
        [
            [new(Props(("City", "Алматы"), ("Code", "ALA")))],
            [new(Props(("City", "Астана"), ("Code", "NQZ")))],
        ]);
        // As a build with another table would see it: the same bytes under another fingerprint.
        BinaryPrimitives.WriteUInt64LittleEndian(section.AsSpan(16), CaseFold.Fingerprint + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(section.AsSpan(section.Length - 4), Crc32c.Append(0, section.AsSpan(0, section.Length - 4)));

        Assert.Equal([0], Pages(section, 2, equal: [("Code", "ala")]));
        Assert.Equal([0, 1], Pages(section, 2, equal: [("City", "алматы")]));
        Assert.Equal([0, 1], Pages(section, 2, texts: ["алматы"]));

        // An equality that is not asked takes its keys with it, and the one after it is read
        // through its own: City is a property of the group, Region and Area are not.
        Assert.Equal([0, 1], Pages(section, 2, equal: [("Region", "алматы"), ("City" + Sep + "Name", "x")],
                                   through: [["Region"], ["City", "City.Name"]]));
        Assert.Equal([], Pages(section, 2, equal: [("Region", "алматы"), ("Area" + Sep + "Name", "x")],
                               through: [["City"], ["Area", "Area.Name"]]));
    }

    // ── A filter's bits ──────────────────────────────────────────────────────────

    /// <summary>
    /// Every entry sets as many DIFFERENT bits as it has probes, in a filter of any size — also
    /// an entry whose hash has a small upper half, which a step taken before the scaling left
    /// with all its bits in one place (and then one question in a filter's size was answered by
    /// two bits of it).
    /// </summary>
    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(1_000)]
    [InlineData(65_536)]
    public void An_entry_sets_as_many_different_bits_as_it_has_probes(int bytes)
    {
        ulong[] hashes =
        [
            0, 1, 0x0000_0000_FFFF_FFFFUL, 0x0000_0001_0000_0000UL, 0x0000_00FF_1234_5678UL, 0xFFFF_FFFF_0000_0000UL,
            0xFFFF_FFFF_FFFF_FFFFUL, 0x8000_0000_8000_0000UL, 0x7FFF_FFFF_7FFF_FFFFUL, 0x0123_4567_89AB_CDEFUL,
        ];
        var bits = new byte[bytes];
        foreach (ulong hash in hashes)
        foreach (int probes in (int[])[1, 6, 8, 16])
        {
            Array.Clear(bits);
            Assert.False(PageIndexFormat.MayHold(bits, hash, probes));
            PageIndexFormat.Set(bits, hash, probes);
            Assert.True(PageIndexFormat.MayHold(bits, hash, probes));

            int set = 0;
            foreach (byte b in bits) set += System.Numerics.BitOperations.PopCount(b);
            Assert.True(set == probes, $"hash {hash:x16}, {probes} probes in {bytes} bytes: {set} bits");
        }
    }

    /// <summary>A filter holds what it was given and, sized at twelve bits an entry, little else.</summary>
    [Fact]
    public void A_filter_is_seldom_wrong_about_what_it_was_not_given()
    {
        const int Entries = 4_000, Asked = 200_000;
        var bits = new byte[PageIndexFormat.FilterBytes(Entries, 12)];
        int probes = PageIndexFormat.Probes(12);
        for (int i = 0; i < Entries; i++)
            PageIndexFormat.Set(bits, PageIndexFormat.Value(BitConverter.GetBytes(i)), probes);

        int wrong = 0;
        for (int i = 0; i < Entries; i++)
            Assert.True(PageIndexFormat.MayHold(bits, PageIndexFormat.Value(BitConverter.GetBytes(i)), probes));
        for (int i = Entries; i < Entries + Asked; i++)
            if (PageIndexFormat.MayHold(bits, PageIndexFormat.Value(BitConverter.GetBytes(i)), probes)) wrong++;

        // Twelve bits and eight probes: three in a thousand by the textbook.
        Assert.InRange(wrong, 1, Asked * 6 / 1000);
    }

    // ── Size ────────────────────────────────────────────────────────────────

    [Fact]
    public void A_filter_is_sized_by_what_its_page_holds()
    {
        var big   = Enumerable.Range(0, 2_000).Select(i => new Row(Props(("Id", "id-" + i.ToString(CultureInfo.InvariantCulture))))).ToArray();
        var small = new Row[] { new(Props(("Id", "id-x"))) };
        byte[] section = Build([big, small]);

        Assert.True(PageIndexSection.TryOpen(section, 2, out var index));
        var (bigTerms, _, _)   = index.FilterBytes(0);
        var (smallTerms, _, _) = index.FilterBytes(1);
        // 2,000 identifiers, a level and a template at twelve bits each; three terms in the other.
        Assert.InRange(bigTerms, 2_000 * 12 / 8, 2_100 * 12 / 8);
        Assert.Equal(8, smallTerms);
    }
}
