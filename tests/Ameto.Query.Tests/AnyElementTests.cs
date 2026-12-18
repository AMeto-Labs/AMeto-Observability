using System.Buffers;
using System.Text.RegularExpressions;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;

namespace Ameto.Query.Tests;

/// <summary>
/// <c>[%]</c>, any element of a list: <c>Items[%].Sku = 'A-1'</c> holds when <c>Items[N].Sku = 'A-1'</c> holds for some
/// position N the list has. Held here to that sentence — against the reading of positions, on both of an event's roads
/// (the payload probed as it is, and the map built), and through the index — with where it is refused, and the words.
/// </summary>
public sealed class AnyElementTests
{
    // ── The rule ──────────────────────────────────────────────────────────────

    private static readonly string[] TextForms =
    [
        "{0} = 'A-1'", "{0} <> 'A-1'", "{0} > 'B'", "{0} <= 'B-2'", "{0} = null", "{0} <> null",
        "{0} in ['A-1', 'C-3']", "{0} like 'a%'", "{0} like '%2'",
        "contains({0}, '-')", "ci_contains({0}, 'b')", "startsWith({0}, 'C')", "ci_startsWith({0}, 'c')",
        "endsWith({0}, '1')", "ci_endsWith({0}, '-1')", "regexMatch({0}, '^[AB]-')", "has({0})", "isDefined({0})",
        "{0} = PrimarySku", "{0} <> PrimarySku", "'A-1' = {0}", "'B' < {0}",
    ];

    private static readonly string[] NumberForms =
    [
        "{0} = 2", "{0} <> 2", "{0} >= 3", "{0} < 2", "{0} in [1, 3]", "{0} = '2'", "has({0})", "{0} like '4%'",
    ];

    /// <summary>Paths and the forms asked of them: names, positions and [%] mixed, one level and two.</summary>
    private static readonly (string Path, string[] Forms)[] Asked =
    [
        ("Items[%].Sku",           TextForms),
        ("Items[%].Qty",           NumberForms),
        ("Items[%].Tags",          TextForms),
        ("Items[%].Tags[%]",       TextForms),
        ("Orders[%].Lines[%].Sku", TextForms),
        ("Orders[%].Lines[%].Qty", NumberForms),
        ("Orders[%].Lines[0].Sku", TextForms),
        ("Orders[1].Lines[%].Qty", NumberForms),
        ("Codes[%]",               NumberForms),
        ("Codes[%]",               TextForms),
    ];

    [Fact]
    public void Any_element_holds_where_some_position_the_list_has_holds()
    {
        var random    = new Random(54);
        var byText    = new Dictionary<string, CompiledFilter>();
        CompiledFilter Of(string text) => byText.TryGetValue(text, out var f) ? f : byText[text] = CompiledFilter.Compile(text);

        int held = 0, failed = 0, noElement = 0;
        for (int round = 0; round < 300; round++)
        {
            var props = RandomProps(random);
            byte[] payload = Payload(props);

            foreach (var (path, forms) in Asked)
            {
                var positions = Positions(path, props);
                if (positions.Count == 0) noElement++;

                foreach (string form in forms)
                {
                    string filter = string.Format(form, path);
                    var    any    = Of(filter);
                    var    not    = Of($"not ({filter})");
                    foreach (bool raw in (bool[])[true, false])
                    {
                        bool expected = positions.Exists(at => Of(string.Format(form, at)).Matches(Road(props, payload, raw)));
                        var  ev       = Road(props, payload, raw);
                        bool actual   = any.Matches(ev);

                        Assert.True(expected == actual,
                            $"`{filter}` on the {(raw ? "payload" : "map")} of {Show(props)}: {actual}, its positions {expected}");
                        Assert.Equal(!actual, not.Matches(Road(props, payload, raw)));
                        // `not in` and `not like` are negations, as they are of a list: no element is in, none is like.
                        if (Negated(filter) is { } negated)
                            Assert.Equal(!actual, Of(negated).Matches(Road(props, payload, raw)));
                        if (actual) held++; else failed++;
                    }
                }
            }
        }

        // The corpus asks the question both ways, and of events with no element to ask about.
        Assert.True(held > 5_000 && failed > 5_000 && noElement > 300, $"held {held}, failed {failed}, no element {noElement}");
    }

    private static string? Negated(string filter) =>
        filter.Contains(" in [") ? filter.Replace(" in [", " not in [") : filter.Contains(" like '") ? filter.Replace(" like '", " not like '") : null;

    /// <summary>
    /// A name with dots in it, as an OTLP attribute has, as the help says: found by its dotted spelling without a position,
    /// and with one only in brackets. Spelled with dots, the name reads as four names, one inside the other, and with a
    /// position after them finds nothing, [%] as [0].
    /// </summary>
    [Fact]
    public void A_name_with_dots_takes_a_position_in_brackets()
    {
        var accepts = Props(("http.request.header.accept", ListOf("text/html", "json")), ("http.request.method", "GET"));
        Assert.True(Holds("http.request.method = 'GET'", accepts));
        Assert.True(Holds("['http.request.header.accept'][%] = 'json'", accepts));
        Assert.True(Holds("['http.request.header.accept'][1] = 'json'", accepts));
        Assert.False(Holds("http.request.header.accept[%] = 'json'", accepts));
        Assert.False(Holds("http.request.header.accept[1] = 'json'", accepts));
    }

    [Fact]
    public void An_element_is_read_as_its_position_reads_it()
    {
        var noSku = Props(("Items", ListOf(Map(("Qty", 1L)))));
        Assert.True(Holds("Items[%].Sku <> 'A-1'", noSku));    // as Items[0].Sku <> 'A-1' does
        Assert.True(Holds("Items[0].Sku <> 'A-1'", noSku));
        Assert.True(Holds("Items[%].Sku = null", noSku));
        Assert.False(Holds("Items[%].Sku = 'A-1'", noSku));
        Assert.False(Holds("has(Items[%].Sku)", noSku));

        var nullSku = Props(("Items", ListOf(Map(("Sku", null)), Map(("Sku", "B-2")))));
        Assert.True(Holds("has(Items[%].Sku)", nullSku));
        Assert.False(Holds("has(Items[0].Sku)", nullSku));
        Assert.True(Holds("has(Items[1].Sku)", nullSku));
    }

    [Fact]
    public void With_no_element_nothing_holds_and_its_negation_does()
    {
        foreach (var none in (Dictionary<string, object?>[])
                 [
                     Props(), Props(("Items", null)), Props(("Items", ListOf())), Props(("Items", Map(("Sku", "B-2")))),
                     Props(("Items", "B-2")), Props(("Items", 7L)),
                 ])
        {
            foreach (string filter in (string[])["Items[%].Sku <> 'A-1'", "Items[%].Sku = null", "Items[%] <> 'x'", "has(Items[%].Sku)"])
                Assert.False(Holds(filter, none), $"`{filter}` on {Show(none)}");
            foreach (string filter in (string[])["not (Items[%].Sku = 'A-1')", "Items[%].Sku not in ['A-1']", "Items[%].Sku not like 'A%'"])
                Assert.True(Holds(filter, none), $"`{filter}` on {Show(none)}");
        }

        // An order without lines has no line to be any of, whatever is asked of its lines.
        Assert.False(Holds("Orders[%].Lines[%].Qty <> 10", Props(("Orders", ListOf(Map(("Id", 1L)))))));
    }

    [Fact]
    public void Not_in_and_not_like_are_about_every_element_as_they_are_about_a_list()
    {
        var two = Props(("Items", ListOf(Map(("Sku", "A-1")), Map(("Sku", "B-2")))));
        Assert.True(Holds("Items[%].Sku <> 'A-1'", two));            // some item has another
        Assert.False(Holds("Items[%].Sku not in ['A-1']", two));     // but one is in the list
        Assert.False(Holds("Items[%].Sku not like 'a%'", two));
        Assert.True(Holds("Items[%].Sku not in ['C-3']", two));

        var tags = Props(("Tags", ListOf("A-1", "B-2")));               // the same words of a list itself
        Assert.True(Holds("Tags <> 'A-1'", tags));
        Assert.False(Holds("Tags not in ['A-1']", tags));
    }

    [Fact]
    public void Each_condition_finds_its_own_element()
    {
        var two = Props(("Items", ListOf(Map(("Sku", "A-1"), ("Qty", 1L)), Map(("Sku", "B-2"), ("Qty", 5L)))));
        Assert.True(Holds("Items[%].Sku = 'A-1' and Items[%].Qty > 1", two));
        Assert.False(Holds("Items[0].Sku = 'A-1' and Items[0].Qty > 1", two));
        Assert.False(Holds("Items[1].Sku = 'A-1' and Items[1].Qty > 1", two));
    }

    [Fact]
    public void A_list_of_lists_is_walked_a_level_per_any_element()
    {
        var grid = Props(("Rows", ListOf(ListOf(1L, 2L), ListOf(3L, ListOf(4L)))));
        Assert.True(Holds("Rows[%][%] = 3", grid));
        Assert.True(Holds("Rows[%] = 2", grid));            // the row is a list: any of its values, as Rows[0] = 2 reads
        Assert.True(Holds("Rows[%][%] = 4", grid));         // the last value is a list again, read as any of its values
        Assert.False(Holds("Rows[%][%][%] = 3", grid));     // 3 is no list
        Assert.True(Holds("Rows[%][%][%] = 4", grid));
    }

    [Fact]
    public void A_key_named_percent_is_a_name_and_not_any_element()
    {
        var keyed = Props(("Items", Map(("%", "A-1"))));
        Assert.True(Holds("Items['%'] = 'A-1'", keyed));
        Assert.False(Holds("Items[%] = 'A-1'", keyed));
        Assert.True(Holds("Items[%] = 'A-1'", Props(("Items", ListOf("A-1")))));
        Assert.False(Holds("Items['%'] = 'A-1'", Props(("Items", ListOf("A-1")))));

        // A property with no name holds a list as any other does.
        Assert.True(Holds("[''][%].Sku = 'A-1'", Props(("", ListOf(Map(("Sku", "A-1")))))));
        Assert.False(Holds("[''][%].Sku = 'A-1'", Props(("Items", ListOf(Map(("Sku", "A-1")))))));
    }

    [Fact]
    public void An_aggregation_takes_any_element_in_its_filter() =>
        Assert.NotNull(AggregationParser.Parse("select count(*) where Items[%].Sku = 'A-1' group by Region"));

    // ── Refused, and the words ────────────────────────────────────────────────

    private const string Elsewhere =
        ": [%] is any element only in the property a condition tests, as in items[%].id = 5 or has(items[%].id)";

    [Theory]
    [InlineData("[%].Sku = 1",
                "Expected a property name before [%] at pos 0: [%] is any element of the list a property holds, as in items[%].id")]
    [InlineData("A = Items[%].Sku",
                "Expected a property without [%] on the right of the comparison at pos 9: [%] is any element of the property the condition tests, on the left")]
    [InlineData("length(Items[%].Sku) > 1",          "Expected a property without [%] at pos 12" + Elsewhere)]
    [InlineData("elementAt(Items[%], 0) = 1",        "Expected a property without [%] at pos 15" + Elsewhere)]
    [InlineData("elementAt(Items, Pos[%]) = 1",      "Expected a property without [%] at pos 20" + Elsewhere)]
    [InlineData("coalesce(Items[%].Sku, 'x') = 'x'", "Expected a property without [%] at pos 14" + Elsewhere)]
    [InlineData("toJson(Items[%]) = '[]'",           "Expected a property without [%] at pos 12" + Elsewhere)]
    [InlineData("round(Items[%].Qty, 1) = 1",        "Expected a property without [%] at pos 11" + Elsewhere)]
    [InlineData("length(Name) = Items[%].Qty",       "Expected a property without [%] at pos 20" + Elsewhere)]
    [InlineData("fromJson(Body).items[%] = 1",       "Expected string key or numeric index at pos 21, not [%]: a fromJson() path takes no [%]; " +
                                                     "[%] stands in a property of the event, as in items[%].id = 5 or has(items[%].id)")]
    [InlineData("Items[true].Sku = 1",               "Expected quoted segment, numeric index or % at pos 6")]
    [InlineData("Items[%].Sku and A = 1",            "Expected a condition after the property with [%] at pos 13, as in items[%].id = 5")]
    [InlineData("A = 1 and Items[%].Sku",            "Expected a condition after the property with [%] at pos 22, as in items[%].id = 5")]
    [InlineData("Items[%].Sku and A in ['x']",       "Expected a condition after the property with [%] at pos 13, as in items[%].id = 5")]
    [InlineData("Items[%].Sku and has(A)",           "Expected a condition after the property with [%] at pos 13, as in items[%].id = 5")]
    public void Any_element_where_no_condition_tests_it_is_refused(string filter, string words) =>
        Assert.Equal(words, Assert.Throws<FormatException>(() => CompiledFilter.Compile(filter)).Message);

    [Theory]
    [InlineData("select count(*) group by Items[%].Sku", 30)]
    [InlineData("select sum(Items[%].Qty) group by Region", 16)]
    public void Any_element_is_refused_in_what_is_counted_or_grouped_by(string query, int pos) =>
        Assert.Equal(
            $"Expected a property without [%] at pos {pos}: [%] is any element in a filter's condition, not in what is counted or grouped by",
            Assert.Throws<FormatException>(() => AggregationParser.Parse(query)).Message);

    /// <summary>The % outside [%] is the punctuation it was, and words that are no filter are the words they were.</summary>
    [Theory]
    [InlineData("Items[%]", "Items[]")]
    [InlineData("Items[%].Sku timeout", "Items[].Sku timeout")]
    [InlineData("Items[%].Sku and A=1", "Items[].Sku and A=1")]
    [InlineData("50% done", "50 done")]
    [InlineData("[%]", "[]")]
    [InlineData("progress [50%]", "progress [50]")]
    public void Words_with_a_percent_read_as_they_did(string text, string asBefore)
    {
        var words  = Assert.IsType<FreeTextNode>(FilterParser.Parse(text));
        var before = Assert.IsType<FreeTextNode>(FilterParser.Parse(asBefore));
        Assert.Equal(before.Terms, words.Terms);
    }

    // ── The index ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The index files every element of a list under the path without positions, so a hint for <c>Items[%].Sku</c> is
    /// the hint <c>Items[0].Sku</c> gets and its rows are a superset of the answer; past the depth the index walks, no
    /// hint at all. Either way the rows through the index are the rows of a scan.
    /// </summary>
    [Fact]
    public void Through_the_index_any_element_finds_what_a_scan_finds()
    {
        using var hot  = new HotTierSegment(64, 256 * 1024);
        var       pool = new StringInternPool();
        var random     = new Random(5454);
        for (uint id = 1; id <= 40; id++)
        {
            var props = RandomProps(random);
            // Seven map levels below the first segment: deeper than the index walks.
            var line = ListOf(Map(("G", id % 8 == 0 ? "A-1" : "B-2")));
            if (id % 4 == 0)
                props["Deep"] = Map(("A", Map(("B", Map(("C", Map(("D", Map(("E", Map(("F", line))))))))))));
            var header = new LogEventHeader
            {
                Id                       = id,
                TimestampUtcTicks        = new DateTimeOffset(2026, 12, 18, 10, 0, (int)id, TimeSpan.Zero).UtcTicks,
                MessageTemplatePoolIndex = pool.Intern("order {Id}"),
                ServiceNamePoolIndex     = pool.Intern("shop"),
                Level                    = LogLevel.Information,
            };
            Assert.True(hot.TryWrite(header, Payload(props), "order {Id}"));
        }
        hot.Freeze();
        List<LogEvent> events = [.. hot.ReadAll(pool)];

        var builder = new SegmentIndexBuilder(hot.Count);
        builder.Build(hot, pool);
        using var index = SegmentIndexView.OverSections(null, "any.seg", 0,
            builder.SerialisedInvertedIndex, builder.SerialisedTrigramIndex, builder.SerialisedBloomFilter);

        int narrowed = 0;
        foreach (string text in (string[])
                 [
                     "Items[%].Sku = 'A-1'", "Items[%].Sku in ['C-3']", "has(Items[%].Sku)", "Items[%].Qty = 3",
                     "Items[%].Tags = 'x'", "contains(Items[%].Sku, '-1')", "Items[%].Sku like '%2'",
                     "Orders[%].Lines[%].Sku = 'B-2'", "Codes[%] = 404", "Items[%].Sku <> 'A-1'",
                     "not (Items[%].Sku = 'A-1')", "Deep.A.B.C.D.E.F[%].G = 'A-1'", "Deep.A.B[%].C = 'A-1'",
                     .. Trigrammed, "Deep.A.B.C.D.E.F[%].G like 'A-1%'",
                 ])
        {
            var filter = CompiledFilter.Compile(text);
            // Text of three characters or more, on a path the index walks: the trigram index is asked, as for [0].
            Assert.True(Trigrammed.Contains(text) == filter.GetTrigramHints().Count > 0, $"`{text}`: trigram hints {filter.GetTrigramHints().Count}");
            var scan   = new List<ulong>();
            var seen   = new List<ulong>();
            for (int i = 0; i < events.Count; i++)
                if (filter.Matches(events[i])) scan.Add(events[i].Id.RawValue);

            bool kept = true;
            uint[]? candidates = null;
            bool hint = !filter.IsMatchAll && filter.TryGetIndexHint(out _, out _);
            if (hint || filter.GetInvertedHints().Count > 0 || filter.GetTrigramHints().Count > 0)
            {
                kept = (!hint || QueryExecutor.PassesBloomGate(filter, index)) && QueryExecutor.TryNarrowWithIndex(filter, index, out candidates);
                if (candidates is not null) narrowed++;
            }
            if (kept)
                for (int i = 0; i < events.Count; i++)
                    if ((candidates is null || Array.IndexOf(candidates, (uint)i) >= 0) && filter.Matches(events[i]))
                        seen.Add(events[i].Id.RawValue);

            Assert.True(scan.SequenceEqual(seen), $"`{text}`: scan [{string.Join(",", scan)}], index [{string.Join(",", seen)}]");
        }
        Assert.True(narrowed >= 3 + Trigrammed.Length, $"the index narrowed {narrowed} of the filters");   // it was asked, not only bypassed
    }

    private static readonly string[] Trigrammed =
        ["contains(Items[%].Sku, 'A-1')", "Items[%].Sku like 'B-2%'", "startsWith(Items[%].Sku, 'C-3')", "Orders[%].Lines[%].Sku like '%a-2'"];

    // ── What it costs ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Items[%].Sku = 'C-3'")]
    [InlineData("Items[%].Qty > 3")]
    [InlineData("Items[%].Sku in ['x', 'C-3']")]
    [InlineData("Items[%].Sku like 'c%'")]
    [InlineData("startsWith(Items[%].Sku, 'C')")]
    [InlineData("has(Items[%].Discount)")]
    [InlineData("Orders[%].Lines[%].Sku = 'C-3'")]
    public void Any_element_allocates_nothing_per_event(string filter)
    {
        var line = Map(("Sku", "C-3"), ("Qty", 4L));
        var ev   = Road(Props(("Items", ListOf(Map(("Sku", "A-1"), ("Qty", 1L)), Map(("Sku", "B-2")), line)),
                              ("Orders", ListOf(Map(("Lines", ListOf(Map(("Sku", "A-1"))))), Map(("Lines", ListOf(line)))))), null, raw: false);
        var compiled = CompiledFilter.Compile(filter);
        for (int i = 0; i < 100; i++) compiled.Matches(ev);

        // Read in up to five windows, the fewest held to nothing (AllocationWindows).
        var evaluating = AllocationWindows.Measure(below: 1, _ => { for (int i = 0; i < 1_000; i++) compiled.Matches(ev); });
        Assert.True(evaluating.Fewest == 0, $"expected zero allocation over 1000 evaluations of `{filter}`, saw {evaluating}");
    }

    // ── Corpus ────────────────────────────────────────────────────────────────

    private static readonly string?[] Skus = ["A-1", "B-2", "C-3", "a-2", null];

    private static Dictionary<string, object?> RandomProps(Random r)
    {
        var props = new Dictionary<string, object?>();
        object? Shape(Func<object?> element) => r.Next(7) switch
        {
            0 => null,                     // no list: left out below
            1 => ListOf(),
            2 => element(),                // one element, not in a list
            3 => "A-1",
            _ => Elements(r, element),
        };

        props["Items"] = Shape(() => Item(r));
        if (r.Next(3) > 0) props["Orders"] = Shape(() => r.Next(5) == 0 ? (object?)"order" : Map(("Lines", Shape(() => Item(r)))));
        if (r.Next(3) > 0) props["Codes"] = Shape(() => r.Next(3) switch { 0 => (object?)404L, 1 => "404", _ => (long)r.Next(1, 5) });
        if (r.Next(2) == 0) props["PrimarySku"] = Skus[r.Next(Skus.Length)];
        if (r.Next(5) == 0) props.Remove("Items");   // absent, besides nil
        return props;
    }

    private static List<object?> Elements(Random r, Func<object?> element)
    {
        var list = new List<object?>();
        for (int n = r.Next(1, 4); n > 0; n--) list.Add(r.Next(9) == 0 ? null : element());
        return list;
    }

    private static Dictionary<string, object?> Item(Random r)
    {
        var item = new Dictionary<string, object?>();
        if (r.Next(4) > 0) item["Sku"] = Skus[r.Next(Skus.Length)];
        if (r.Next(3) > 0) item["Qty"] = (long)r.Next(1, 5);
        if (r.Next(3) == 0)
        {
            var tags = new List<object?>();
            for (int n = r.Next(0, 3); n > 0; n--) tags.Add(r.Next(3) switch { 0 => "x", 1 => "y", _ => "A-1" });
            item["Tags"] = r.Next(4) == 0 ? (object?)"x" : tags;
        }
        return item;
    }

    /// <summary>
    /// The path with each <c>[%]</c> written as a position the list there has, every way — none where there is no list.
    /// Past the last <c>[%]</c> the names are written whatever the event holds: an element without the name is a
    /// position, and its reading is the position's to give.
    /// </summary>
    private static List<string> Positions(string path, Dictionary<string, object?> props)
    {
        var segments = Regex.Matches(path, @"\[%\]|\[\d+\]|\w+").Select(m => m.Value).ToArray();
        var into     = new List<string>();
        Walk(0, props, "");
        return into;

        void Walk(int at, object? current, string written)
        {
            if (at == segments.Length) { into.Add(written); return; }
            string segment = segments[at];
            if (segment == "[%]")
            {
                if (current is not List<object?> list) return;
                for (int i = 0; i < list.Count; i++) Walk(at + 1, list[i], $"{written}[{i}]");
                return;
            }
            if (segment[0] == '[')
            {
                int n = int.Parse(segment[1..^1]);
                Walk(at + 1, current is List<object?> list && n < list.Count ? list[n] : null, written + segment);
                return;
            }
            Walk(at + 1, current is Dictionary<string, object?> map && map.TryGetValue(segment, out var v) ? v : null,
                 written.Length == 0 ? segment : $"{written}.{segment}");
        }
    }

    /// <summary>The filter's answer on both roads of the event, which must agree.</summary>
    private static bool Holds(string filter, Dictionary<string, object?> props)
    {
        var compiled = CompiledFilter.Compile(filter);
        byte[] payload = Payload(props);
        bool onPayload = compiled.Matches(Road(props, payload, raw: true));
        bool onMap     = compiled.Matches(Road(props, payload, raw: false));
        Assert.True(onPayload == onMap, $"`{filter}` on {Show(props)}: {onPayload} on the payload, {onMap} on the map");
        return onMap;
    }

    /// <summary>A fresh event each time: reading a nested path builds the map, and the payload road is the one without it.</summary>
    private static LogEvent Road(Dictionary<string, object?> props, byte[]? payload, bool raw)
    {
        var ev = raw
            ? new LogEvent
            {
                Id = new EventId(0u, 1u), Timestamp = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero),
                Level = LogLevel.Information, MessageTemplate = "order {Id}", RawProperties = payload,
            }
            : new LogEvent
            {
                Id = new EventId(0u, 1u), Timestamp = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero),
                Level = LogLevel.Information, MessageTemplate = "order {Id}", Properties = props,
            };
        if (raw) Assert.False(ev.PropertiesMaterialised);
        return ev;
    }

    private static byte[] Payload(Dictionary<string, object?> props)
    {
        var buf = new ArrayBufferWriter<byte>(256);
        var w   = new MessagePackWriter(buf);
        Write(ref w, props);
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    private static void Write(ref MessagePackWriter w, object? value)
    {
        switch (value)
        {
            case null:     w.WriteNil(); break;
            case string s: w.Write(s); break;
            case long l:   w.Write(l); break;
            case List<object?> list:
                w.WriteArrayHeader(list.Count);
                foreach (var item in list) Write(ref w, item);
                break;
            case Dictionary<string, object?> map:
                w.WriteMapHeader(map.Count);
                foreach (var (k, v) in map) { w.Write(k); Write(ref w, v); }
                break;
            default: throw new NotSupportedException(value.GetType().Name);
        }
    }

    private static Dictionary<string, object?> Props(params (string Key, object? Value)[] pairs) => Map(pairs);

    private static Dictionary<string, object?> Map(params (string Key, object? Value)[] pairs)
    {
        var map = new Dictionary<string, object?>(pairs.Length);
        foreach (var (k, v) in pairs) map[k] = v;
        return map;
    }

    private static List<object?> ListOf(params object?[] items) => [.. items];

    private static string Show(object? value) => value switch
    {
        null                            => "null",
        string s                        => $"'{s}'",
        List<object?> list              => $"[{string.Join(", ", list.Select(Show))}]",
        Dictionary<string, object?> map => $"{{{string.Join(", ", map.Select(p => $"{p.Key}: {Show(p.Value)}"))}}}",
        _                               => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "",
    };
}
