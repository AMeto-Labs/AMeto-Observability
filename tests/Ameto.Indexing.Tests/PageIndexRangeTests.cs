using System.Buffers.Binary;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;

namespace Ameto.Indexing.Tests;

/// <summary>
/// THE NUMBERS OF A PAGE LIE IN A RANGE (<see cref="PageIndexFormat"/>): an ordering against a
/// number — <c>Elapsed &gt; 30</c> — leaves the pages whose numbers under the property may meet
/// it, and no page of a group that holds no number there. It never turns down a page that holds
/// a row for it: a number a double cannot hold is rounded away from, on the page and in the
/// question, and a group that filed a TEXT under the property — which is compared with the
/// number as text — is asked no range at all.
/// </summary>
public sealed class PageIndexRangeTests
{
    private static byte[] Props(params (string Key, object? Value)[] fields) => ExceptionShapes.Pack((ref MessagePackWriter w) =>
    {
        w.WriteMapHeader(fields.Length);
        foreach (var (key, value) in fields)
        {
            w.Write(key);
            Write(ref w, value);
        }
    });

    /// <summary>A byte array is a value already written — a map; <see cref="Binary"/> is a value of bytes.</summary>
    private static void Write(ref MessagePackWriter w, object? value)
    {
        switch (value)
        {
            case null:          w.WriteNil(); break;
            case string s:      w.Write(s); break;
            case bool b:        w.Write(b); break;
            case int i:         w.Write(i); break;
            case long l:        w.Write(l); break;
            case ulong u:       w.Write(u); break;
            case double d:      w.Write(d); break;
            case float f:       w.Write(f); break;
            case Binary:        w.Write(new byte[] { 1, 2, 3 }.AsSpan()); break;
            case byte[] raw:    w.WriteRaw(raw); break;
            case object?[] list:
                w.WriteArrayHeader(list.Length);
                foreach (object? element in list) Write(ref w, element);
                break;
            default: throw new InvalidOperationException(value.GetType().Name);
        }
    }

    private sealed class Binary;

    private static byte[] Row(string property, object? value) => Props((property, value));

    private static byte[] Build(byte[][][] pages, int? maxPageRanges = null)
    {
        using var builder = maxPageRanges is { } most
            ? new PageIndexBuilder(IndexingOptions.DefaultMaxPropertyFlattenDepth, null) { MaxPageRanges = most }
            : new PageIndexBuilder(IndexingOptions.DefaultMaxPropertyFlattenDepth, null);
        uint ordinal = 0;
        foreach (byte[][] page in pages)
        {
            foreach (byte[] row in page) Add(builder, ordinal++, row);
            builder.EndPage();
        }
        return builder.Serialise();
    }

    private static void Add(PageIndexBuilder builder, uint ordinal, byte[] properties)
    {
        var ev = new SegmentEventRef(new EventId(0u, ordinal).RawValue, 1_000 + ordinal, LogLevel.Information, 0, 0, 0,
                                     "request handled", null, properties, default);
        builder.Add(ordinal, in ev);
    }

    private delegate PageIndexQuestion.Demand? Asking(PageIndexQuestion.Maker maker);

    private static int[] Pages(byte[] section, int pages, Asking ask, bool checksum = true)
    {
        Assert.True(PageIndexSection.TryOpen(section, pages, out var index, checksum));
        var maker    = new PageIndexQuestion.Maker(index.Shape);
        var question = maker.Ask(ask(maker));
        var bits     = new ulong[(pages + 63) / 64];
        int left     = index.Narrow(question, bits);

        var held = new List<int>();
        for (int p = 0; p < bits.Length * 64; p++)
            if ((bits[p >> 6] & (1UL << (p & 63))) != 0) held.Add(p);
        Assert.Equal(left, held.Count);
        Assert.All(held, p => Assert.InRange(p, 0, pages - 1));
        return [.. held];
    }

    /// <summary>The ordering <paramref name="op"/> — <c>&gt;</c>, <c>&gt;=</c>, <c>&lt;</c>, <c>&lt;=</c> — of a property of the event's own map.</summary>
    private static PageIndexQuestion.Demand? Ordering(PageIndexQuestion.Maker m, string property, string op, object? literal) =>
        m.Range(property, literal, above: op[0] == '>', inclusive: op.Length == 2, [property]);

    private static int[] Left(byte[] section, int pages, string property, string op, object? literal) =>
        Pages(section, pages, m => Ordering(m, property, op, literal));

    private static int[] All(int pages) => [.. Enumerable.Range(0, pages)];

    /// <summary>The ranges a page lists, in the order they lie there.</summary>
    private static (ulong Bucket, double Floor, double Ceiling)[] Ranges(byte[] section, int pages, int page, out bool cut)
    {
        Assert.True(PageIndexSection.TryOpen(section, pages, out var index));
        var bytes = index.RangesOf(page, out cut);
        Assert.Equal(bytes.Length, index.RangeBytes(page));
        Assert.Equal(0, bytes.Length % PageIndexFormat.RangeEntry);

        var ranges = new (ulong, double, double)[bytes.Length / PageIndexFormat.RangeEntry];
        for (int i = 0; i < ranges.Length; i++)
        {
            var entry = bytes.Slice(i * PageIndexFormat.RangeEntry, PageIndexFormat.RangeEntry);
            ranges[i] = (BinaryPrimitives.ReadUInt64LittleEndian(entry),
                         BinaryPrimitives.ReadDoubleLittleEndian(entry[8..]),
                         BinaryPrimitives.ReadDoubleLittleEndian(entry[16..]));
        }
        return ranges;
    }

    // ── A page and an ordering ────────────────────────────────────────────────

    /// <summary>10 on the first page, 20 and 30 on the second, 40.5 on the third, and a page with another property.</summary>
    private static readonly byte[] Plain = Build(
    [
        [Row("Elapsed", 10)],
        [Row("Elapsed", 20), Row("Elapsed", 30)],
        [Row("Elapsed", 40.5)],
        [Row("Other", 1)],
    ]);

    [Fact]
    public void A_page_keeps_the_least_and_the_greatest_of_its_numbers_under_a_property()
    {
        var first = Assert.Single(Ranges(Plain, 4, 0, out bool cut));
        Assert.False(cut);
        Assert.Equal((10d, 10d), (first.Floor, first.Ceiling));

        var second = Assert.Single(Ranges(Plain, 4, 1, out _));
        Assert.Equal((20d, 30d), (second.Floor, second.Ceiling));
        Assert.Equal(first.Bucket, second.Bucket);

        var third = Assert.Single(Ranges(Plain, 4, 2, out _));
        Assert.Equal((40.5, 40.5), (third.Floor, third.Ceiling));

        // The other property has a range of its own, under its own bucket.
        var other = Assert.Single(Ranges(Plain, 4, 3, out _));
        Assert.Equal((1d, 1d), (other.Floor, other.Ceiling));
        Assert.NotEqual(first.Bucket, other.Bucket);
    }

    [Fact]
    public void An_ordering_leaves_the_pages_whose_numbers_may_meet_it()
    {
        Assert.Equal([2], Left(Plain, 4, "Elapsed", ">", 30L));
        Assert.Equal([1, 2], Left(Plain, 4, "Elapsed", ">=", 30L));
        Assert.Equal([0], Left(Plain, 4, "Elapsed", "<", 20L));
        Assert.Equal([0, 1], Left(Plain, 4, "Elapsed", "<=", 20L));

        Assert.Empty(Left(Plain, 4, "Elapsed", ">", 40.5));
        Assert.Equal([2], Left(Plain, 4, "Elapsed", ">=", 40.5));
        Assert.Empty(Left(Plain, 4, "Elapsed", "<", 10L));
        Assert.Equal([0], Left(Plain, 4, "Elapsed", "<=", 10L));

        Assert.Equal([0, 1, 2], Left(Plain, 4, "Elapsed", ">", 5L));
        Assert.Equal([0, 1, 2], Left(Plain, 4, "Elapsed", "<", 100L));
        Assert.Equal([1, 2], Left(Plain, 4, "Elapsed", ">", 29.5));
        Assert.Equal([0], Left(Plain, 4, "Elapsed", "<", 10.5));
        Assert.Empty(Left(Plain, 4, "Elapsed", ">", 41L));

        // The page of the other property holds a number, under another bucket.
        Assert.Equal([3], Left(Plain, 4, "Other", ">=", 1L));
        Assert.Empty(Left(Plain, 4, "Other", ">", 1L));
    }

    [Theory]
    [InlineData(30)]
    [InlineData((short)30)]
    [InlineData((byte)30)]
    [InlineData((sbyte)30)]
    [InlineData((uint)30)]
    [InlineData((ushort)30)]
    [InlineData(30UL)]
    [InlineData(30f)]
    [InlineData(30d)]
    public void A_literal_is_a_number_by_its_own_type(object literal)
    {
        Assert.Equal([2], Left(Plain, 4, "Elapsed", ">", literal));
        Assert.Equal([1, 2], Left(Plain, 4, "Elapsed", ">=", literal));
        Assert.Equal([0, 1], Left(Plain, 4, "Elapsed", "<", literal));
        Assert.Equal([0, 1], Left(Plain, 4, "Elapsed", "<=", literal));
    }

    [Fact]
    public void What_is_no_number_by_its_own_type_is_asked_no_range()
    {
        Assert.True(PageIndexSection.TryOpen(Plain, 4, out var index));
        var maker = new PageIndexQuestion.Maker(index.Shape);

        // Text that reads as a number is compared as text; a NaN orders with nothing.
        Assert.Null(maker.Range("Elapsed", "30", above: true, inclusive: false, ["Elapsed"]));
        Assert.Null(maker.Range("Elapsed", double.NaN, above: true, inclusive: false, ["Elapsed"]));
        Assert.Null(maker.Range("Elapsed", float.NaN, above: true, inclusive: false, ["Elapsed"]));
        Assert.Null(maker.Range("Elapsed", true, above: true, inclusive: false, ["Elapsed"]));
        Assert.Null(maker.Range("Elapsed", null, above: true, inclusive: false, ["Elapsed"]));
        Assert.NotNull(maker.Range("Elapsed", 30L, above: true, inclusive: false, ["Elapsed"]));

        // A number has no case to fold: a section built with another folding is asked as any other.
        var foreign = new PageIndexQuestion.Maker(index.Shape with { FoldFingerprint = index.Shape.FoldFingerprint ^ 1 });
        Assert.NotNull(foreign.Range("Elapsed", 30L, above: true, inclusive: false, ["Elapsed"]));
        Assert.Null(foreign.Equal("Elapsed", ["été"], ["Elapsed"]));

        Assert.Equal(All(4), Left(Plain, 4, "Elapsed", ">", "30"));
        Assert.Equal(All(4), Left(Plain, 4, "Elapsed", ">", double.NaN));
    }

    [Fact]
    public void A_property_no_row_has_leaves_no_page()
    {
        Assert.Empty(Left(Plain, 4, "Missing", ">", 0L));
        Assert.Empty(Left(Plain, 4, "Missing", "<=", 0L));
    }

    // ── Numbers a double does not hold ────────────────────────────────────────

    private const long TwoTo53 = 1L << 53;

    /// <summary>2^53+3, 2^53, the greatest ulong, -5, the double 2^53+4 and the least long: a page each.</summary>
    private static readonly byte[] Wide = Build(
    [
        [Row("N", TwoTo53 + 3)],
        [Row("N", TwoTo53)],
        [Row("N", ulong.MaxValue)],
        [Row("N", -5)],
        [Row("N", (double)(TwoTo53 + 4))],
        [Row("N", long.MinValue)],
    ]);

    [Fact]
    public void An_integer_a_double_cannot_hold_lies_between_the_two_doubles_next_to_it()
    {
        var odd = Assert.Single(Ranges(Wide, 6, 0, out _));
        Assert.Equal(((double)(TwoTo53 + 2), (double)(TwoTo53 + 4)), (odd.Floor, odd.Ceiling));

        var exact = Assert.Single(Ranges(Wide, 6, 1, out _));
        Assert.Equal(((double)TwoTo53, (double)TwoTo53), (exact.Floor, exact.Ceiling));

        var greatest = Assert.Single(Ranges(Wide, 6, 2, out _));
        Assert.Equal((Math.BitDecrement(18446744073709551616d), 18446744073709551616d), (greatest.Floor, greatest.Ceiling));

        var least = Assert.Single(Ranges(Wide, 6, 5, out _));
        Assert.Equal((-9223372036854775808d, -9223372036854775808d), (least.Floor, least.Ceiling));
    }

    [Fact]
    public void A_page_is_not_turned_down_for_a_number_rounded_on_its_way_to_a_double()
    {
        // 2^53+3 is greater than 2^53+2 and less than 2^53+4, the doubles it lies between.
        Assert.Equal([0, 2, 4], Left(Wide, 6, "N", ">", TwoTo53 + 2));
        Assert.Equal([0, 1, 3, 5], Left(Wide, 6, "N", "<", TwoTo53 + 4));

        // The literal is rounded away from the side asked for: 2^53+5 is read as the double
        // 2^53+4 against the double the fifth page holds, and that double is not less than it.
        Assert.Equal([0, 2, 4], Left(Wide, 6, "N", ">=", TwoTo53 + 5));
        Assert.Equal([0, 1, 3, 5], Left(Wide, 6, "N", "<=", TwoTo53 + 1));
        Assert.Equal([0, 1, 3, 4, 5], Left(Wide, 6, "N", "<=", TwoTo53 + 3));

        // The greatest ulong is above the double below it, and the page says so.
        Assert.Equal([2], Left(Wide, 6, "N", ">", 18446744073709549568UL));
        Assert.Equal([2], Left(Wide, 6, "N", ">=", ulong.MaxValue));
        Assert.Empty(Left(Wide, 6, "N", ">", 1e30));

        Assert.Equal([3, 5], Left(Wide, 6, "N", "<", -4L));
        Assert.Equal([5], Left(Wide, 6, "N", "<", -5L));
        Assert.Equal([3, 5], Left(Wide, 6, "N", "<=", -5L));
        Assert.Empty(Left(Wide, 6, "N", "<", long.MinValue));
        Assert.Equal([5], Left(Wide, 6, "N", "<=", long.MinValue));
        Assert.Empty(Left(Wide, 6, "N", "<", -1e30));

        Assert.Empty(Left(Wide, 6, "N", ">", double.PositiveInfinity));
        Assert.Empty(Left(Wide, 6, "N", "<", double.NegativeInfinity));
        Assert.Equal(All(6), Left(Wide, 6, "N", ">=", double.NegativeInfinity));
        Assert.Equal(All(6), Left(Wide, 6, "N", "<=", double.PositiveInfinity));
    }

    /// <summary>
    /// A decimal is read as the double nearest it against a double and exactly against an
    /// integer: 2^53 is greater than 2^53 - 0.5, whose nearest double is 2^53 itself.
    /// </summary>
    [Fact]
    public void A_decimal_gives_way_a_step_each_side()
    {
        Assert.Equal([0, 1, 2, 4], Left(Wide, 6, "N", ">", 9007199254740991.5m));
        Assert.Equal([1, 3, 5], Left(Wide, 6, "N", "<", 9007199254740992.5m));
        Assert.Equal([1, 2], Left(Plain, 4, "Elapsed", ">", 30m));
        Assert.Equal([0, 1], Left(Plain, 4, "Elapsed", "<", 30m));
    }

    // ── Zero, NaN, infinity, a float ──────────────────────────────────────────

    /// <summary>-0.0; a NaN alone; a NaN beside 5; an infinity; the float 1.5; the float 0.1.</summary>
    private static readonly byte[] Odd = Build(
    [
        [Row("Z", -0.0)],
        [Row("Z", double.NaN)],
        [Row("Z", double.NaN), Row("Z", 5)],
        [Row("Z", double.PositiveInfinity)],
        [Row("Z", 1.5f)],
        [Row("Z", 0.1f)],
    ]);

    [Fact]
    public void A_NaN_widens_no_range_and_a_float_is_the_double_it_reads_as()
    {
        Assert.Empty(Ranges(Odd, 6, 1, out bool cut));
        Assert.False(cut);

        var beside = Assert.Single(Ranges(Odd, 6, 2, out _));
        Assert.Equal((5d, 5d), (beside.Floor, beside.Ceiling));

        var tenth = Assert.Single(Ranges(Odd, 6, 5, out _));
        Assert.Equal(((double)0.1f, (double)0.1f), (tenth.Floor, tenth.Ceiling));

        // -0.0 is 0 to an ordering; the page of the NaN alone is left by none.
        Assert.Equal([0, 2, 3, 4, 5], Left(Odd, 6, "Z", ">=", 0L));
        Assert.Equal([2, 3, 4, 5], Left(Odd, 6, "Z", ">", 0L));
        Assert.Empty(Left(Odd, 6, "Z", "<", 0L));
        Assert.Equal([0], Left(Odd, 6, "Z", "<=", 0L));
        Assert.Equal([0], Left(Odd, 6, "Z", "<=", -0.0));
        Assert.Equal([3], Left(Odd, 6, "Z", ">", 1e308));

        // The float 0.1 is a little above the double 0.1.
        Assert.Equal([0], Left(Odd, 6, "Z", "<", 0.1));
        Assert.Equal([0], Left(Odd, 6, "Z", "<=", 0.1));
        Assert.Equal([2, 3, 4, 5], Left(Odd, 6, "Z", ">", 0.1));
        Assert.Equal([0, 5], Left(Odd, 6, "Z", "<=", 0.1f));
    }

    // ── What else a property holds ────────────────────────────────────────────

    /// <summary>A list of 1 and 20, a list of 30, a 7, a bool, a nil and an empty list: no text among them.</summary>
    private static readonly byte[][][] Kinds =
    [
        [Row("L", new object?[] { 1, 20 })],
        [Row("L", new object?[] { 30 })],
        [Row("L", 7)],
        [Row("L", true)],
        [Row("L", null)],
        [Row("L", Array.Empty<object?>())],
    ];

    [Fact]
    public void An_element_of_a_list_is_a_number_of_its_page_and_a_bool_or_a_nil_is_none()
    {
        byte[] section = Build(Kinds);

        var list = Assert.Single(Ranges(section, 6, 0, out _));
        Assert.Equal((1d, 20d), (list.Floor, list.Ceiling));
        Assert.Empty(Ranges(section, 6, 3, out _));
        Assert.Empty(Ranges(section, 6, 4, out _));
        Assert.Empty(Ranges(section, 6, 5, out _));

        Assert.Equal([0, 1, 2], Left(section, 6, "L", ">", 5L));
        Assert.Equal([1], Left(section, 6, "L", ">", 20L));
        Assert.Equal([0], Left(section, 6, "L", "<", 7L));
        Assert.Empty(Left(section, 6, "L", "<", 1L));
    }

    /// <summary>
    /// Two orderings of one property are two questions: a list of 1 and 20 has an element above
    /// 5 and an element below 10, though none between them.
    /// </summary>
    [Fact]
    public void Two_orderings_of_one_property_are_not_one_interval()
    {
        byte[] section = Build(Kinds);
        Assert.Equal([0, 2], Pages(section, 6, static m => m.All([Ordering(m, "L", ">", 5L), Ordering(m, "L", "<", 10L)])));
        Assert.Equal([0, 1, 2], Pages(section, 6, static m => m.Any([Ordering(m, "L", ">", 25L), Ordering(m, "L", "<", 10L)])));
        Assert.Equal([1], Pages(section, 6, static m => m.All([Ordering(m, "L", ">", 5L), m.Equal("L", [30L], ["L"])])));
        Assert.Equal([1, 2], Pages(section, 6, static m => m.Any([Ordering(m, "L", ">", 25L), m.Equal("L", [7L], ["L"])])));
    }

    /// <summary>
    /// A text under the property is compared with the number as text, and a range of numbers
    /// says nothing of it: where one row of the group holds a text there — a string, the nil
    /// element of a list (read as <c>&lt;null&gt;</c>), a value of bytes — every page is left, the
    /// one without the property included. An equality is asked as ever.
    /// </summary>
    [Theory]
    [InlineData("string")]
    [InlineData("nil element")]
    [InlineData("bytes")]
    [InlineData("number as text")]
    public void A_text_under_the_property_leaves_every_page_to_be_read(string kind)
    {
        object? text = kind switch
        {
            "string"         => "slow",
            "nil element"    => new object?[] { 3, null },
            "bytes"          => new Binary(),
            _                => "12",
        };
        byte[] section = Build([.. Kinds, [Row("L", text)], [Row("Other", 1)]]);

        Assert.True(PageIndexSection.TryOpen(section, 8, out var index));
        Assert.True(index.ListsEveryText);
        Assert.Equal(PageIndexFormat.TextEntry, index.TextList.Length);

        Assert.Equal(All(8), Left(section, 8, "L", ">", 1000L));
        Assert.Equal(All(8), Left(section, 8, "L", "<=", -1000L));
        Assert.Equal([2], Pages(section, 8, static m => m.Equal("L", [7L], ["L"])));

        // The other property holds numbers alone, and is asked as ever.
        Assert.Empty(Left(section, 8, "Other", ">", 1L));
        Assert.Equal([7], Left(section, 8, "Other", ">=", 1L));
    }

    [Fact]
    public void A_group_without_a_text_lists_none()
    {
        Assert.True(PageIndexSection.TryOpen(Build(Kinds), 6, out var index));
        Assert.True(index.ListsEveryText);
        Assert.True(index.TextList.IsEmpty);
    }

    /// <summary>
    /// The buckets a string was filed in are listed ascending, whatever order the rows brought
    /// them in — the list is searched as one — and a bucket that holds numbers only is not among them.
    /// </summary>
    [Fact]
    public void The_texts_of_a_group_are_listed_ascending_and_each_is_found()
    {
        string[] texts   = [.. Enumerable.Range(0, 60).Select(static i => "Text" + i)];
        string[] numbers = [.. Enumerable.Range(0, 60).Select(static i => "Number" + i)];
        byte[] section = Build(
        [
            [Props([.. texts.Take(30).Select(static t => (t, (object?)"a"))]), Props([.. numbers.Select(static n => (n, (object?)1))])],
            [Props([.. texts.Skip(30).Select(static t => (t, (object?)"b"))])],
        ]);
        Assert.True(PageIndexSection.TryOpen(section, 2, out var index));
        Assert.True(index.ListsEveryText);

        var listed = new List<ulong>();
        var list   = index.TextList;
        for (int i = 0; i < list.Length; i += PageIndexFormat.TextEntry) listed.Add(BinaryPrimitives.ReadUInt64LittleEndian(list[i..]));
        Assert.Equal(60, listed.Count);
        Assert.Equal(listed.Order(), listed);

        foreach (string text in texts)
            Assert.True(index.HasText(PageIndexFormat.Bucket(System.Text.Encoding.UTF8.GetBytes(text))), text);
        foreach (string number in numbers)
            Assert.False(index.HasText(PageIndexFormat.Bucket(System.Text.Encoding.UTF8.GetBytes(number))), number);
    }

    /// <summary>
    /// What a builder holds of the pages it ended is their filters AND their ranges
    /// (<see cref="PageIndexBuilder.HeldBytes"/>): a group is sealed by it, and a page of many
    /// numeric properties holds 24 bytes for each.
    /// </summary>
    [Fact]
    public void The_ranges_of_the_pages_ended_are_counted_among_what_a_builder_holds()
    {
        using var builder = new PageIndexBuilder(IndexingOptions.DefaultMaxPropertyFlattenDepth, null);
        Assert.Equal(0, builder.HeldBytes);

        uint ordinal = 0;
        Add(builder, ordinal++, Props([.. Enumerable.Range(0, 200).Select(static i => ("N" + i, (object?)i))]));
        builder.EndPage();
        Add(builder, ordinal++, Props(("Only", 1)));
        builder.EndPage();
        long held = builder.HeldBytes;

        Assert.True(PageIndexSection.TryOpen(builder.Serialise(), 2, out var index));
        long filters = 0, ranges = 0;
        for (int p = 0; p < 2; p++)
        {
            filters += index.FiltersOf(p, out _, out _, out _).Length;
            ranges  += index.RangeBytes(p);
        }
        Assert.Equal(201 * PageIndexFormat.RangeEntry, ranges);
        Assert.Equal(filters + ranges, held);
    }

    /// <summary>
    /// A map is read through its key and nothing is filed under it: the group does not know the
    /// bucket and has the name, so it says nothing — as for an equality.
    /// </summary>
    [Fact]
    public void A_property_that_is_a_map_leaves_its_group_to_be_read()
    {
        byte[] section = Build([[Row("M", Props(("a", 1)))], [Row("Other", 1)]]);
        Assert.Equal([0, 1], Left(section, 2, "M", ">", 0L));
        Assert.Empty(Left(section, 2, "Missing", ">", 0L));
    }

    /// <summary>
    /// A dotted path is read through a map — <c>http</c>, then <c>status</c> — and through ONE key
    /// of that name as well: a number is asked for under both, and a text under either leaves
    /// every page to be read.
    /// </summary>
    [Fact]
    public void A_dotted_name_is_asked_under_the_map_and_under_the_one_key()
    {
        string path = $"http{ClefFields.PropertyPathSeparator}status";
        int[] Dotted(byte[] section, int pages, string op, object literal) =>
            Pages(section, pages, m => m.Range(path, literal, above: op[0] == '>', inclusive: op.Length == 2, ["http", "http.status"]));

        byte[] numbers = Build(
        [
            [Row("http", Props(("status", 200)))],
            [Row("http.status", 500)],
            [Row("http", Props(("status", 404)))],
            [Row("Other", 1)],
        ]);
        Assert.Equal([1, 2], Dotted(numbers, 4, ">", 400L));
        Assert.Equal([1], Dotted(numbers, 4, ">", 404L));
        Assert.Equal([0], Dotted(numbers, 4, "<", 404L));
        Assert.Equal([0, 2], Dotted(numbers, 4, "<=", 404L));
        Assert.Empty(Dotted(numbers, 4, ">", 500L));

        byte[] textUnderTheKey = Build([[Row("http", Props(("status", 200)))], [Row("http.status", "teapot")], [Row("Other", 1)]]);
        Assert.Equal(All(3), Dotted(textUnderTheKey, 3, ">", 1000L));

        byte[] textUnderTheMap = Build([[Row("http", Props(("status", "teapot")))], [Row("http.status", 500)], [Row("Other", 1)]]);
        Assert.Equal(All(3), Dotted(textUnderTheMap, 3, ">", 1000L));
    }

    // ── More numeric properties than a page lists ─────────────────────────────

    [Fact]
    public void A_page_of_more_numeric_properties_than_its_list_holds_says_so()
    {
        byte[][][] pages = [[Props(("A", 1), ("B", 2), ("C", 3))], [Row("A", 100)]];
        byte[] cut   = Build(pages, maxPageRanges: 2);
        byte[] whole = Build(pages);

        Assert.Equal(2, Ranges(cut, 2, 0, out bool wasCut).Length);
        Assert.True(wasCut);
        Assert.Single(Ranges(cut, 2, 1, out wasCut));
        Assert.False(wasCut);
        Assert.Equal(3, Ranges(whole, 2, 0, out wasCut).Length);
        Assert.False(wasCut);

        // Each range is listed ascending by its bucket.
        var listed = Ranges(whole, 2, 0, out _);
        Assert.True(listed[0].Bucket < listed[1].Bucket && listed[1].Bucket < listed[2].Bucket);

        // None of the three is above 50. The whole list says so of each; the cut one of the two
        // it holds, and nothing of the third.
        string[] properties = ["A", "B", "C"];
        Assert.Equal(0, properties.Count(p => Left(whole, 2, p, ">", 50L).Contains(0)));
        Assert.Equal(3, properties.Count(p => Left(whole, 2, p, ">", 0L).Contains(0)));
        Assert.Equal(1, properties.Count(p => Left(cut, 2, p, ">", 50L).Contains(0)));

        // What the cut list holds is asked as ever, and the page that was not cut answers for itself.
        Assert.Equal(3, properties.Count(p => Left(cut, 2, p, ">", 0L).Contains(0)));
        Assert.Equal([1], Left(cut, 2, "A", ">", 50L).Where(static p => p == 1));
        Assert.DoesNotContain(1, Left(cut, 2, "B", ">", 0L));
        Assert.DoesNotContain(1, Left(cut, 2, "C", ">", 0L));
    }

    [Fact]
    public void The_table_of_a_page_grows_and_is_written_by_its_buckets()
    {
        var table  = new PageIndexBuilder.RangeTable(4);
        var random = new Random(20261225);
        var truth  = new SortedDictionary<ulong, (double Floor, double Ceiling)>();

        for (int i = 0; i < 5_000; i++)
        {
            ulong  bucket = (ulong)random.Next(1, 700) * 0x9E3779B97F4A7C15UL;
            double a = random.Next(-1000, 1000), b = a + random.Next(0, 50);
            table.Note(bucket, a, b, limit: 600);

            if (truth.TryGetValue(bucket, out var held)) truth[bucket] = (Math.Min(held.Floor, a), Math.Max(held.Ceiling, b));
            else if (truth.Count < 600) truth[bucket] = (a, b);
        }

        Assert.Equal(600, table.Count);
        Assert.True(table.Cut);

        var bytes = new byte[table.Count * PageIndexFormat.RangeEntry];
        table.WriteTo(bytes);
        int at = 0;
        foreach (var (bucket, (floor, ceiling)) in truth)
        {
            var entry = bytes.AsSpan(at, PageIndexFormat.RangeEntry);
            Assert.Equal(bucket, BinaryPrimitives.ReadUInt64LittleEndian(entry));
            Assert.Equal(floor, BinaryPrimitives.ReadDoubleLittleEndian(entry[8..]));
            Assert.Equal(ceiling, BinaryPrimitives.ReadDoubleLittleEndian(entry[16..]));
            at += PageIndexFormat.RangeEntry;
        }

        // The next page starts with nothing, and is not cut until it is.
        table.Clear();
        Assert.Equal(0, table.Count);
        Assert.False(table.Cut);
        table.Note(7, 1, 2, limit: 1);
        table.Note(7, 0, 1, limit: 1);
        Assert.False(table.Cut);
        table.Note(8, 1, 2, limit: 1);
        Assert.True(table.Cut);
        Assert.Equal(1, table.Count);

        var one = new byte[PageIndexFormat.RangeEntry];
        table.WriteTo(one);
        Assert.Equal(7UL, BinaryPrimitives.ReadUInt64LittleEndian(one));
        Assert.Equal(0d, BinaryPrimitives.ReadDoubleLittleEndian(one.AsSpan(8)));
        Assert.Equal(2d, BinaryPrimitives.ReadDoubleLittleEndian(one.AsSpan(16)));
    }

    // ── A page taken from another group ───────────────────────────────────────

    [Fact]
    public void A_page_taken_from_another_group_brings_its_ranges()
    {
        using var builder = new PageIndexBuilder(IndexingOptions.DefaultMaxPropertyFlattenDepth, null);
        builder.AddPage(Plain, 4, 1);
        builder.AddPage(Plain, 4, 2);
        Add(builder, 0, Row("Elapsed", 99));
        builder.EndPage();
        byte[] taken = builder.Serialise();

        Assert.Equal(Ranges(Plain, 4, 1, out _), Ranges(taken, 3, 0, out _));
        Assert.Equal(Ranges(Plain, 4, 2, out _), Ranges(taken, 3, 1, out _));

        Assert.Equal([1, 2], Left(taken, 3, "Elapsed", ">", 30L));
        Assert.Equal([0, 1, 2], Left(taken, 3, "Elapsed", ">=", 30L));
        Assert.Equal([0], Left(taken, 3, "Elapsed", "<", 40L));
        Assert.Equal([2], Left(taken, 3, "Elapsed", ">", 50L));

        Assert.True(PageIndexSection.TryOpen(taken, 3, out var index));
        Assert.True(index.ListsEveryText);
        Assert.True(index.TextList.IsEmpty);
    }

    [Fact]
    public void A_page_taken_from_another_group_brings_the_texts_of_that_group()
    {
        byte[] text = Build([[Row("Elapsed", "slow")]]);

        using var builder = new PageIndexBuilder(IndexingOptions.DefaultMaxPropertyFlattenDepth, null);
        builder.AddPage(Plain, 4, 0);
        builder.AddPage(text, 1, 0);
        byte[] taken = builder.Serialise();

        Assert.True(PageIndexSection.TryOpen(taken, 2, out var index));
        Assert.Equal(PageIndexFormat.TextEntry, index.TextList.Length);
        Assert.Equal(All(2), Left(taken, 2, "Elapsed", ">", 1000L));
        Assert.Equal([1], Pages(taken, 2, static m => m.Equal("Elapsed", ["slow"], ["Elapsed"])));
    }

    [Fact]
    public void A_page_taken_from_another_group_brings_what_its_lists_were_cut_by()
    {
        // A page whose list of ranges was cut is cut where it goes.
        byte[] cut = Build([[Props(("A", 1), ("B", 2), ("C", 3))]], maxPageRanges: 2);
        using (var builder = new PageIndexBuilder(IndexingOptions.DefaultMaxPropertyFlattenDepth, null))
        {
            builder.AddPage(cut, 1, 0);
            byte[] taken = builder.Serialise();
            Assert.Equal(Ranges(cut, 1, 0, out _), Ranges(taken, 1, 0, out bool wasCut));
            Assert.True(wasCut);
        }

        // A group whose list of texts was cut short may hold a text anywhere: so may the group its page goes to.
        byte[] unsure = (byte[])Plain.Clone();
        unsure[11] |= PageIndexFormat.TextsCut;
        using (var builder = new PageIndexBuilder(IndexingOptions.DefaultMaxPropertyFlattenDepth, null))
        {
            builder.AddPage(Plain, 4, 0);
            builder.AddPage(unsure, 4, 1);
            byte[] taken = builder.Serialise();

            Assert.True(PageIndexSection.TryOpen(taken, 2, out var index));
            Assert.False(index.ListsEveryText);
            Assert.True(index.ListsEveryBucket);
            Assert.Equal(All(2), Left(taken, 2, "Elapsed", ">", 1000L));
            Assert.Empty(Left(taken, 2, "Missing", ">", 1000L));
        }
    }

    /// <summary>
    /// The list of texts is bounded like the other two, and a group of more text properties than
    /// it holds says so: a range is then asked of no page, of whatever property.
    /// </summary>
    [Fact]
    public void A_group_of_more_text_properties_than_a_list_holds_asks_no_range()
    {
        var rows = new byte[PageIndexFormat.MaxListed + 1][];
        for (int r = 0; r < rows.Length; r++) rows[r] = Row("P" + r, "v");
        byte[] section = Build([[Row("Elapsed", 10)], rows]);

        Assert.True(PageIndexSection.TryOpen(section, 2, out var index));
        Assert.False(index.ListsEveryText);
        Assert.Equal(PageIndexFormat.MaxListed * PageIndexFormat.TextEntry, index.TextList.Length);

        // Elapsed is a bucket the group lists, with numbers alone under it — but the list of texts cannot say so.
        Assert.Equal([0, 1], Left(section, 2, "Elapsed", ">", 1000L));
    }

    // ── A section that does not add up ────────────────────────────────────────

    [Fact]
    public void A_section_of_the_layout_before_ranges_is_not_used()
    {
        byte[] section = (byte[])Plain.Clone();
        Assert.Equal(3, PageIndexFormat.Version);
        section[4] = 2;
        Assert.False(PageIndexSection.TryOpen(section, 4, out _, checksum: false));
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(24u)]
    [InlineData(unchecked((uint)-24))]
    public void A_section_whose_ranges_do_not_add_up_is_not_used(uint more)
    {
        byte[] section = (byte[])Plain.Clone();
        var field = section.AsSpan(PageIndexFormat.HeaderSize + 2 * PageIndexFormat.DirectoryEntry + 12, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(field, BinaryPrimitives.ReadUInt32LittleEndian(field) + more);
        Assert.False(PageIndexSection.TryOpen(section, 4, out _, checksum: false));
        Assert.True(PageIndexSection.TryOpen(Plain, 4, out _, checksum: false));
    }

    /// <summary>The sizes add up, and the ranges of two pages are no whole entries: a byte of one counted with the other.</summary>
    [Fact]
    public void A_section_whose_ranges_are_no_whole_entries_is_not_used()
    {
        byte[] section = (byte[])Plain.Clone();
        var first  = section.AsSpan(PageIndexFormat.HeaderSize + 12, 4);
        var second = section.AsSpan(PageIndexFormat.HeaderSize + PageIndexFormat.DirectoryEntry + 12, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(first, BinaryPrimitives.ReadUInt32LittleEndian(first) + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(second, BinaryPrimitives.ReadUInt32LittleEndian(second) - 1);
        Assert.False(PageIndexSection.TryOpen(section, 4, out _, checksum: false));
    }

    /// <summary>The top bit of a page's fourth field is no part of a size: the page says its list was cut, and answers for what it holds.</summary>
    [Fact]
    public void A_page_marked_as_cut_says_nothing_of_a_bucket_it_does_not_list()
    {
        byte[] section = (byte[])Plain.Clone();
        var field = section.AsSpan(PageIndexFormat.HeaderSize + 3 * PageIndexFormat.DirectoryEntry + 12, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(field, BinaryPrimitives.ReadUInt32LittleEndian(field) | PageIndexFormat.RangesCut);

        Assert.Equal([3], Pages(section, 4, static m => Ordering(m, "Elapsed", ">", 1000L), checksum: false));
        Assert.Equal([2, 3], Pages(section, 4, static m => Ordering(m, "Elapsed", ">", 30L), checksum: false));
        Assert.Empty(Pages(section, 4, static m => Ordering(m, "Other", ">", 1L), checksum: false));
    }

    // ── Never a page turned down wrongly ──────────────────────────────────────

    private static readonly object[] Pool =
    [
        0L, 1L, -1L, 7L, -7L, 100L, TwoTo53 - 1, TwoTo53, TwoTo53 + 1, TwoTo53 + 2, TwoTo53 + 3, -TwoTo53 - 1, -TwoTo53 - 3,
        long.MaxValue, long.MaxValue - 1, long.MinValue, long.MinValue + 1, (1L << 62) + 1,
        ulong.MaxValue, ulong.MaxValue - 1, (ulong)long.MaxValue + 1, (ulong)long.MaxValue + 2,
        0.5, -0.5, 7.25, 1e-300, -1e300, 1e300, (double)TwoTo53, (double)TwoTo53 + 2, 9223372036854775808d, 18446744073709551616d,
        -0.0, double.PositiveInfinity, double.NegativeInfinity, double.NaN, double.Epsilon,
        0.1f, 7f, 16777217f, float.MaxValue,
    ];

    private static readonly object[] Literals =
    [
        .. Pool,
        7, (short)-7, (byte)100, (sbyte)-1, 7u, (ushort)7, 0.5m, 7m, 9007199254740992.5m, 9007199254740991.5m, -9007199254740993m,
        18446744073709551615m, 79228162514264337593543950335m, -79228162514264337593543950335m, 0.1m,
    ];

    private static bool Holds(IndexValueForms.NumberOrder order, string op) => op switch
    {
        ">"  => order == IndexValueForms.NumberOrder.Greater,
        ">=" => order is IndexValueForms.NumberOrder.Greater or IndexValueForms.NumberOrder.Equal,
        "<"  => order == IndexValueForms.NumberOrder.Less,
        _    => order is IndexValueForms.NumberOrder.Less or IndexValueForms.NumberOrder.Equal,
    };

    /// <summary>What the reader of a row hands the comparison: a float as the double it reads as.</summary>
    private static object Read(object stored) => stored is float f ? (double)f : stored;

    /// <summary>
    /// Pages of numbers of every kind, each ordering against each literal: a page that holds a
    /// number the scan's comparison (<see cref="IndexValueForms.CompareNumber"/>) takes for the
    /// ordering is left. And most pages that hold none are turned down — the question is no "every page".
    /// </summary>
    [Fact]
    public void A_page_that_holds_a_number_for_the_ordering_is_never_turned_down()
    {
        var random = new Random(20261225);
        string[] ops = [">", ">=", "<", "<="];
        int asked = 0, held = 0, left = 0;

        for (int round = 0; round < 60; round++)
        {
            const int pageCount = 24;
            var values = new object[pageCount][];
            var pages  = new byte[pageCount][][];
            for (int p = 0; p < pageCount; p++)
            {
                values[p] = new object[random.Next(0, 4)];
                for (int v = 0; v < values[p].Length; v++) values[p][v] = Pool[random.Next(Pool.Length)];
                pages[p] = values[p].Length == 0 ? [Row("Other", 1)] : [.. values[p].Select(static v => Row("V", v))];
            }
            byte[] section = Build(pages);

            foreach (object literal in Literals)
            {
                foreach (string op in ops)
                {
                    int[] kept = Left(section, pageCount, "V", op, literal);
                    for (int p = 0; p < pageCount; p++)
                    {
                        bool holds = values[p].Any(v => Holds(IndexValueForms.CompareNumber(Read(v), literal), op));
                        if (holds && !kept.Contains(p))
                            Assert.Fail($"round {round}: page {p} holds [{string.Join(", ", values[p])}] for V {op} {literal} ({literal.GetType().Name}) and was turned down");
                        asked++;
                        if (holds) held++;
                    }
                    left += kept.Length;
                }
            }
        }

        // A NaN literal asks nothing and leaves every page; the rest turn down most of what holds nothing for them.
        Assert.True(held <= left);
        Assert.True(left - held < (asked - held) / 4, $"asked {asked}, held {held}, left {left}");
    }

    /// <summary>Among numbers a double holds, a page is left by an ordering if and only if it holds a number for it.</summary>
    [Fact]
    public void Among_numbers_a_double_holds_a_page_is_left_exactly_when_it_holds_one_for_the_ordering()
    {
        var random = new Random(7);
        string[] ops = [">", ">=", "<", "<="];
        for (int round = 0; round < 40; round++)
        {
            const int pageCount = 16;
            var values = new object[pageCount][];
            var pages  = new byte[pageCount][][];
            for (int p = 0; p < pageCount; p++)
            {
                values[p] = new object[random.Next(0, 3)];
                for (int v = 0; v < values[p].Length; v++)
                    values[p][v] = random.Next(2) == 0 ? (long)random.Next(-20, 20) : random.Next(-80, 80) / 4d;
                pages[p] = values[p].Length == 0 ? [Row("Other", 1)] : [.. values[p].Select(static v => Row("V", v))];
            }
            byte[] section = Build(pages);

            for (int q = 0; q < 60; q++)
            {
                object literal = random.Next(2) == 0 ? (long)random.Next(-21, 21) : random.Next(-84, 84) / 4d;
                string op      = ops[random.Next(ops.Length)];

                // A page of at most two numbers: its least and its greatest ARE its numbers, so the answer is exact.
                var expected = new List<int>();
                for (int p = 0; p < pageCount; p++)
                    if (values[p].Any(v => Holds(IndexValueForms.CompareNumber(v, literal), op))) expected.Add(p);

                Assert.Equal(expected, Left(section, pageCount, "V", op, literal));
            }
        }
    }

    // ── The doubles a number lies between ─────────────────────────────────────

    public static TheoryData<string> Integers() =>
    [
        "0", "1", "-1", "9007199254740991", "9007199254740992", "9007199254740993", "9007199254740994", "9007199254740995",
        "-9007199254740992", "-9007199254740993", "-9007199254740995", "4611686018427387905",
        "9223372036854775807", "9223372036854775806", "-9223372036854775808", "-9223372036854775807",
        "9223372036854775808", "18446744073709551615", "18446744073709551614", "18446744073709549568",
        "170141183460469231731687303715884105727", "-170141183460469231731687303715884105728", "170141183460469231731687303715884105000",
    ];

    [Theory]
    [MemberData(nameof(Integers))]
    public void An_integer_lies_between_its_two_doubles_and_they_are_next_to_each_other(string text)
    {
        var integer = Int128.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        IndexValueForms.DoubleBounds(integer, out double floor, out double ceiling);

        var exact = new System.Numerics.BigInteger(floor);
        Assert.True(exact <= (System.Numerics.BigInteger)integer, $"floor {floor:R} is above {text}");
        Assert.True(new System.Numerics.BigInteger(ceiling) >= (System.Numerics.BigInteger)integer, $"ceiling {ceiling:R} is below {text}");

        // The integer itself where a double holds it — up to 2^127, past which nothing is converted back — and the two doubles around it otherwise.
        bool heldByADouble = new System.Numerics.BigInteger((double)integer) == (System.Numerics.BigInteger)integer;
        if (heldByADouble && Math.Abs((double)integer) < 170141183460469231731687303715884105728d)
            Assert.Equal(floor, ceiling);
        else
            Assert.True(ceiling == Math.BitIncrement(floor) || ceiling == Math.BitIncrement(Math.BitIncrement(floor)), $"{floor:R} .. {ceiling:R}");

        if (integer >= long.MinValue && integer <= long.MaxValue)
        {
            IndexValueForms.DoubleBounds((long)integer, out double longFloor, out double longCeiling);
            Assert.Equal((floor, ceiling), (longFloor, longCeiling));
        }
    }

    [Fact]
    public void A_literal_lies_between_the_doubles_it_is_put_to_a_range_as()
    {
        Assert.True(IndexValueForms.TryDoubleBounds(7.25, out double floor, out double ceiling));
        Assert.Equal((7.25, 7.25), (floor, ceiling));
        Assert.True(IndexValueForms.TryDoubleBounds(0.1f, out floor, out ceiling));
        Assert.Equal(((double)0.1f, (double)0.1f), (floor, ceiling));
        Assert.True(IndexValueForms.TryDoubleBounds(TwoTo53 + 1, out floor, out ceiling));
        Assert.Equal(((double)TwoTo53, (double)TwoTo53 + 2), (floor, ceiling));
        Assert.True(IndexValueForms.TryDoubleBounds(ulong.MaxValue, out floor, out ceiling));
        Assert.Equal((Math.BitDecrement(18446744073709551616d), 18446744073709551616d), (floor, ceiling));
        Assert.True(IndexValueForms.TryDoubleBounds(7m, out floor, out ceiling));
        Assert.Equal((Math.BitDecrement(7d), Math.BitIncrement(7d)), (floor, ceiling));
        Assert.True(IndexValueForms.TryDoubleBounds(double.PositiveInfinity, out floor, out ceiling));
        Assert.Equal((double.PositiveInfinity, double.PositiveInfinity), (floor, ceiling));

        foreach (object? none in new object?[] { null, "7", true, double.NaN, float.NaN, 'c', new object(), DateTime.UnixEpoch })
        {
            Assert.False(IndexValueForms.TryDoubleBounds(none, out floor, out ceiling));
            Assert.True(double.IsNaN(floor) && double.IsNaN(ceiling));
        }
    }

    // ── A question of too many terms ──────────────────────────────────────────

    /// <summary>
    /// A list and an <c>or</c> are bounded each on its own, not what they come to together: past
    /// <see cref="PageIndexQuestion.MaxTerms"/> terms the question asks nothing, and every page is read.
    /// </summary>
    [Fact]
    public void A_question_of_more_terms_than_it_may_ask_asks_nothing()
    {
        Assert.True(PageIndexSection.TryOpen(Plain, 4, out var index));
        var shape = index.Shape;

        PageIndexQuestion Of(int values, int more)
        {
            var maker = new PageIndexQuestion.Maker(shape);
            var parts = new List<PageIndexQuestion.Demand?>
            {
                maker.Equal("Elapsed", [.. Enumerable.Range(0, values).Select(static v => (object?)("v" + v))], ["Elapsed"]),
            };
            if (more > 0) parts.Add(maker.Equal("Other", [.. Enumerable.Range(0, more).Select(static v => (object?)("w" + v))], ["Other"]));
            parts.Add(maker.Range("Elapsed", 1000L, above: true, inclusive: false, ["Elapsed"]));
            return maker.Ask(maker.Any([.. parts]));
        }

        // A string is one term under its property; a range is none.
        var most = Of(PageIndexQuestion.MaxTerms, 0);
        Assert.False(most.AsksNothing);
        Assert.Equal(2, most.Size.Equalities);

        // One range in two places of a tree is one demand of the question: a group answers for it once.
        var twice  = new PageIndexQuestion.Maker(shape);
        var range  = twice.Range("Elapsed", 1000L, above: true, inclusive: false, ["Elapsed"]);
        var shared = twice.Ask(twice.Any(
        [
            twice.All([range, twice.Equal("Other", ["a"], ["Other"])]),
            twice.All([range, twice.Equal("Other", ["b"], ["Other"])]),
        ]));
        Assert.Equal(3, shared.Size.Equalities);

        Assert.True(Of(PageIndexQuestion.MaxTerms + 1, 0).AsksNothing);
        Assert.True(Of(PageIndexQuestion.MaxTerms, 1).AsksNothing);
        Assert.False(Of(PageIndexQuestion.MaxTerms - 1, 1).AsksNothing);

        var bits = new ulong[1];
        Assert.Equal(4, index.Narrow(Of(PageIndexQuestion.MaxTerms + 1, 0), bits));
        Assert.Equal(0b1111UL, bits[0]);
    }
}
