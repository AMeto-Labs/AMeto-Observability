using System.Buffers;
using System.Globalization;
using System.Text;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;
using MessagePack;

namespace Ameto.Query.Tests;

/// <summary>
/// What a filter asks an index, as a tree (<see cref="CompiledFilter.IndexDemand"/>): an
/// <c>and</c> requires what each of its parts requires, an <c>or</c> what one branch or another
/// does — and nothing at all when a branch requires nothing an index holds, since a row may match
/// through that branch alone.
///
/// <para>The trees are written out as text: <c>P=[v|w]</c> for an equality on one of the values
/// (<c>=[…]</c> with no name is the message template, a <c>!</c> after it the mark of an
/// exception's presence), <c>P&gt;5</c> for an ordering against a number, <c>P~run</c> for a run
/// of text (<c>~run</c> for free text), <c>All(…)</c>, <c>Any(…)</c>, and <c>-</c> for no demand.</para>
/// </summary>
public sealed class IndexDemandTests
{
    private static string Written(IndexDemand? demand)
    {
        switch (demand)
        {
            case null:
                return "-";

            case IndexDemand.Equal equal:
            {
                var values = equal.Values.Select(static v => Convert.ToString(v, CultureInfo.InvariantCulture));
                return $"{equal.Key}=[{string.Join('|', values)}]{(equal.Marker ? "!" : "")}";
            }

            // A text's property is the filter's own spelling of the path; written here with its dots and its [%].
            case IndexDemand.Text text:
                return $"{text.Property.Replace($"{PropertyPath.Separator}{PropertyPath.IndexMarker}%", "[%]").Replace(PropertyPath.Separator, '.')}~{text.Run}";

            case IndexDemand.Range range:
            {
                string op = range.Op switch { CompareOp.Gt => ">", CompareOp.Ge => ">=", CompareOp.Lt => "<", CompareOp.Le => "<=", _ => "?" };
                return $"{range.Key.Replace(PropertyPath.Separator, '.')}{op}{Convert.ToString(range.Literal, CultureInfo.InvariantCulture)}";
            }

            case IndexDemand.All all:
                return $"All({string.Join(", ", all.Parts.Select(Written))})";

            case IndexDemand.Any any:
                return $"Any({string.Join(", ", any.Parts.Select(Written))})";

            default:
                throw new InvalidOperationException(demand.GetType().Name);
        }
    }

    private static string DemandOf(string filter) => Written(CompiledFilter.Compile(filter).IndexDemand);

    // ── One branch or another ──────────────────────────────────────────────────

    [Theory]
    [InlineData("A = 1 or B = 2", "Any(A=[1], B=[2])")]
    [InlineData("A = 1 or B = 2 or C = 'x' or D = true", "Any(A=[1], B=[2], C=[x], D=[True])")]
    [InlineData("A = 1 or (B = 2 or (C = 3 or D = 4))", "Any(A=[1], B=[2], C=[3], D=[4])")]
    [InlineData("A = 'x' or A = 'y'", "Any(A=[x], A=[y])")]
    [InlineData("A = 1 or contains(B, 'needle')", "Any(A=[1], B~needle)")]
    [InlineData("A = 1 or needle", "Any(A=[1], ~needle)")]
    [InlineData("A = 1 or @l = 'Error'", "Any(A=[1], @l=[Error])")]
    [InlineData("A = 1 or has(@x)", "Any(A=[1], @x.exists=[true]!)")]
    [InlineData("A = 1 or @mt = 'done {X}'", "Any(A=[1], =[done {X}])")]
    [InlineData("A = 1 or @tr = '0123456789abcdef0123456789abcdef'", "Any(A=[1], @tr=[0123456789abcdef0123456789abcdef])")]
    public void An_or_requires_one_branch_or_another(string filter, string demand) =>
        Assert.Equal(demand, DemandOf(filter));

    [Theory]
    [InlineData("A = 1 or B > 'b'")]
    [InlineData("B > 'b' or A = 1")]
    [InlineData("A = 1 or B = 2 or C > 'c'")]
    [InlineData("A = 1 or B > C")]
    [InlineData("A = 1 or not (B = 2)")]
    [InlineData("A = 1 or B != 2")]
    [InlineData("A = 1 or B = null")]
    [InlineData("A = 1 or B = C")]
    [InlineData("A = 1 or contains(B, 'ab')")]
    [InlineData("A = 1 or contains(@tr, 'abcdef')")]
    [InlineData("A = 1 or @mt = ''")]
    [InlineData("A = 1 or @service = ''")]
    [InlineData("A = 1 or @x.message = 'boom'")]
    [InlineData("A = 1 or @x.exists = false")]
    [InlineData("A = 1 or @id = 5")]
    [InlineData("A = 1 or (B = 2 and C > 'c') or D > 'd'")]
    public void An_or_with_a_branch_an_index_holds_nothing_for_requires_nothing(string filter)
    {
        var compiled = CompiledFilter.Compile(filter);
        Assert.Null(compiled.IndexDemand);
        Assert.Empty(compiled.GetInvertedHints());
        Assert.Empty(compiled.GetTrigramHints());
        Assert.False(compiled.TryGetIndexHint(out _, out _));
    }

    [Theory]
    // A branch that is an "and" requires all it can, and one part with a demand is enough of it.
    [InlineData("(A = 1 and B = 2) or C = 3", "Any(All(A=[1], B=[2]), C=[3])")]
    [InlineData("(A = 1 and B > 'b') or C = 3", "Any(A=[1], C=[3])")]
    [InlineData("(A > 'a' and B > 'b') or C = 3", "-")]
    // An "or" among the parts of an "and" is one part more, or none.
    [InlineData("A = 1 and (B = 2 or C = 3)", "All(A=[1], Any(B=[2], C=[3]))")]
    [InlineData("A = 1 and (B = 2 or C > 'c')", "A=[1]")]
    [InlineData("A > 'a' and (B = 2 or C = 3)", "Any(B=[2], C=[3])")]
    [InlineData("A > 'a' and (B = 2 or C > 'c')", "-")]
    [InlineData("(A = 1 or B = 2) and (C = 3 or D = 4)", "All(Any(A=[1], B=[2]), Any(C=[3], D=[4]))")]
    [InlineData("(A = 1 or B = 2) and (C = 3 or D > 'd')", "Any(A=[1], B=[2])")]
    [InlineData("((A = 1 and B = 2) or C = 3) and D = 4", "All(Any(All(A=[1], B=[2]), C=[3]), D=[4])")]
    // A not has no demand, whatever is under it.
    [InlineData("not (A = 1)", "-")]
    [InlineData("not (A = 1 or B = 2)", "-")]
    [InlineData("not (A = 1) and B = 2", "B=[2]")]
    [InlineData("not (A = 1) or B = 2", "-")]
    public void A_tree_requires_what_its_shape_lets_it(string filter, string demand) =>
        Assert.Equal(demand, DemandOf(filter));

    /// <summary>A level's name standing alone as a clause is the level, and is asked for as <c>@l = '…'</c> is.</summary>
    [Theory]
    [InlineData("Error", "@l=[Error]")]
    [InlineData("fatal", "@l=[Fatal]")]
    [InlineData("Error and A = 1", "All(@l=[Error], A=[1])")]
    [InlineData("A = 1 or warning", "Any(A=[1], @l=[Warning])")]
    [InlineData("A = 1 or (error and B = 2)", "Any(A=[1], All(@l=[Error], B=[2]))")]
    [InlineData("not error", "-")]
    public void A_level_keyword_requires_its_level(string filter, string demand) =>
        Assert.Equal(demand, DemandOf(filter));

    // ── One of several values ─────────────────────────────────────────────────

    [Theory]
    [InlineData("A in [1, 2, 3]", "A=[1|2|3]")]
    [InlineData("A in ['x', 2, true]", "A=[x|2|True]")]
    [InlineData("A in ['x']", "A=[x]")]
    [InlineData("A in ['', 'x']", "A=[|x]")]
    [InlineData("@l in ['Error', 'Fatal']", "@l=[Error|Fatal]")]
    [InlineData("@service in ['a', 'b']", "@service=[a|b]")]
    [InlineData("@mt in ['one {A}', 'two {B}']", "=[one {A}|two {B}]")]
    [InlineData("@x.type in ['A', 'B']", "@x.type=[A|B]")]
    [InlineData("Tags[%] in ['a', 'b']", "Tags=[a|b]")]
    [InlineData("A in [1, 2] and B = 3", "All(A=[1|2], B=[3])")]
    [InlineData("A in [1, 2] or B = 3", "Any(A=[1|2], B=[3])")]
    public void A_list_requires_one_of_its_values(string filter, string demand) =>
        Assert.Equal(demand, DemandOf(filter));

    [Theory]
    [InlineData("A in [1, null]")]            // no value an index files reads as null
    [InlineData("A in [null]")]
    [InlineData("@service in ['a', '']")]     // a header field's empty text is under no bucket
    [InlineData("@mt in ['one', '']")]
    [InlineData("@x.message in ['a', 'b']")]  // its value is not filed
    [InlineData("@id in [1, 2]")]
    [InlineData("A.0 in [1, 2]")]             // a key that may be a position in a list
    public void A_list_with_a_value_an_index_does_not_hold_requires_nothing(string filter) =>
        Assert.Equal("-", DemandOf(filter));

    /// <summary>The lists read off the tree are of ONE value each, as they were: a list of several is in the tree alone.</summary>
    [Fact]
    public void A_list_of_several_is_no_equality_of_the_chain()
    {
        var several = CompiledFilter.Compile("A in [1, 2] and B = 3");
        Assert.Equal([("B", (object?)3L)], several.GetInvertedHints());
        Assert.True(several.TryGetIndexHint(out string key, out object? value));
        Assert.Equal(("B", (object?)3L), (key, value));

        var one = CompiledFilter.Compile("A in [1] and B = 3");
        Assert.Equal([("A", (object?)1L), ("B", (object?)3L)], one.GetInvertedHints());
        Assert.True(one.TryGetIndexHint(out key, out value));
        Assert.Equal(("A", (object?)1L), (key, value));
    }

    // ── An ordering against a number ───────────────────────────────────────────

    [Theory]
    [InlineData("A > 5", "A>5")]
    [InlineData("A >= 5", "A>=5")]
    [InlineData("A < 5", "A<5")]
    [InlineData("A <= 5", "A<=5")]
    [InlineData("A > 2.5", "A>2.5")]
    [InlineData("A < -3", "A<-3")]
    [InlineData("A.B > 5", "A.B>5")]
    [InlineData("Items[%].Price >= 100", "Items.Price>=100")]
    [InlineData("Tags[0] < 5", "Tags<5")]
    [InlineData("A > 5 and A < 10", "All(A>5, A<10)")]
    [InlineData("A > 5 and B = 1", "All(A>5, B=[1])")]
    [InlineData("A > 5 or B = 1", "Any(A>5, B=[1])")]
    [InlineData("A > 5 or B < 1", "Any(A>5, B<1)")]
    [InlineData("A > 5 or (B < 1 and contains(C, 'needle'))", "Any(A>5, All(B<1, C~needle))")]
    [InlineData("not (A = 1) and B > 2", "B>2")]
    public void An_ordering_against_a_number_requires_a_number_on_its_side(string filter, string demand) =>
        Assert.Equal(demand, DemandOf(filter));

    [Theory]
    [InlineData("A > '5'")]                   // text, though it reads as a number: compared as text
    [InlineData("A > 'x'")]
    [InlineData("A > B")]                     // two properties
    [InlineData("A != 5")]
    [InlineData("not (A > 5)")]
    [InlineData("A > 5 or not (B > 1)")]
    [InlineData("@id > 5")]                   // a field of the header is no number
    [InlineData("@service > 5")]
    [InlineData("@x.message > 5")]
    [InlineData("@l > 3")]
    [InlineData("A.0 > 5")]                   // a key that may be a position in a list
    public void An_ordering_an_index_holds_no_range_for_requires_nothing(string filter) =>
        Assert.Equal("-", DemandOf(filter));

    /// <summary>The lists read off the tree are equalities and texts, as they were: an ordering is in the tree alone.</summary>
    [Fact]
    public void An_ordering_is_no_equality_of_the_chain()
    {
        var both = CompiledFilter.Compile("A > 5 and B = 3 and contains(C, 'needle')");
        Assert.Equal("All(A>5, B=[3], C~needle)", Written(both.IndexDemand));
        Assert.Equal([("B", (object?)3L)], both.GetInvertedHints());
        Assert.Equal([("C", "needle")], both.GetTrigramHints());
        Assert.True(both.TryGetIndexHint(out string key, out object? value));
        Assert.Equal(("B", (object?)3L), (key, value));

        var alone = CompiledFilter.Compile("A > 5");
        Assert.NotNull(alone.IndexDemand);
        Assert.Empty(alone.GetInvertedHints());
        Assert.Empty(alone.GetTrigramHints());
        Assert.False(alone.TryGetIndexHint(out _, out _));

        // An index that walked less deep than the path holds no range for it.
        var deep = CompiledFilter.Compile("a.b.c > 5");
        Assert.Equal("a.b.c>5", Written(deep.IndexDemand));
        Assert.Equal("a.b.c>5", Written(deep.ForIndexDepth(2).IndexDemand));
        Assert.Equal("-", Written(deep.ForIndexDepth(1).IndexDemand));
    }

    // ── The end of a value ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("endsWith(A, 'abc')", "A~abc")]
    [InlineData("ci_endsWith(A, 'ABC')", "A~ABC")]
    [InlineData("endsWith(@mt, 'done')", "@mt~done")]
    [InlineData("endsWith(@x.type, 'Exception')", "@x.type~Exception")]
    [InlineData("endsWith(@x.message, 'refused')", "@x.message~refused")]
    [InlineData("endsWith(Tags[%], 'eta')", "Tags[%]~eta")]
    [InlineData("endsWith(A, 'abc') and B = 1", "All(A~abc, B=[1])")]
    [InlineData("endsWith(A, 'abc') or B = 1", "Any(A~abc, B=[1])")]
    [InlineData("startsWith(A, 'abc') and endsWith(A, 'xyz')", "All(A~abc, A~xyz)")]
    // Too short for a trigram, and fields whose text an index is never given.
    [InlineData("endsWith(A, 'ab')", "-")]
    [InlineData("endsWith(@tr, 'abcdef')", "-")]
    [InlineData("endsWith(@sp, 'abcdef')", "-")]
    [InlineData("endsWith(@l, 'tion')", "-")]
    [InlineData("endsWith(@service, 'Api')", "-")]
    [InlineData("endsWith(@x.stack, 'line 5')", "-")]
    [InlineData("endsWith(@id, '123')", "-")]
    public void The_end_of_a_value_is_a_run_of_its_text(string filter, string demand) =>
        Assert.Equal(demand, DemandOf(filter));

    [Fact]
    public void The_end_of_a_value_is_a_text_of_the_chain()
    {
        var compiled = CompiledFilter.Compile("endsWith(A, 'abc') and B = 1");
        Assert.Equal([("A", "abc")], compiled.GetTrigramHints());
        Assert.Equal([("B", (object?)1L)], compiled.GetInvertedHints());
    }

    // ── Runs and terms ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("A like '%abc%def%' and B = 1", "All(A~abc, A~def, B=[1])")]
    [InlineData("A like '%abc%de%'", "A~abc")]
    [InlineData("A like '%ab%'", "-")]
    [InlineData("needle haystack", "All(~needle, ~haystack)")]
    [InlineData("needle haystack and B = 1", "All(~needle, ~haystack, B=[1])")]
    [InlineData("needle haystack or B = 1", "Any(All(~needle, ~haystack), B=[1])")]
    [InlineData("A like '%abc%def%' or B = 1", "Any(All(A~abc, A~def), B=[1])")]
    [InlineData("ab or B = 1", "-")]
    public void The_runs_of_one_predicate_are_required_together(string filter, string demand) =>
        Assert.Equal(demand, DemandOf(filter));

    // ── How many alternatives ───────────────────────────────────────────────────

    private static string Chain(string op, int n, Func<int, string> part) =>
        string.Join($" {op} ", Enumerable.Range(0, n).Select(part));

    [Fact]
    public void An_or_of_more_branches_than_a_page_is_asked_for_requires_nothing()
    {
        int most = CompiledFilter.MaxAlternatives;

        var at = CompiledFilter.Compile(Chain("or", most, static i => $"A = {i}")).IndexDemand;
        var any = Assert.IsType<IndexDemand.Any>(at);
        Assert.Equal(most, any.Parts.Length);
        Assert.Equal("A=[0]", Written(any.Parts[0]));
        Assert.Equal($"A=[{most - 1}]", Written(any.Parts[^1]));

        Assert.Null(CompiledFilter.Compile(Chain("or", most + 1, static i => $"A = {i}")).IndexDemand);
        // And what requires it with something else goes on with the something else.
        Assert.Equal("B=[1]", DemandOf($"B = 1 and ({Chain("or", most + 1, static i => $"A = {i}")})"));
    }

    [Fact]
    public void A_list_of_more_values_than_a_page_is_asked_for_requires_nothing()
    {
        int most = CompiledFilter.MaxAlternatives;
        string List(int n) => "A in [" + string.Join(", ", Enumerable.Range(0, n)) + "]";

        var at = Assert.IsType<IndexDemand.Equal>(CompiledFilter.Compile(List(most)).IndexDemand);
        Assert.Equal(most, at.Values.Length);

        Assert.Null(CompiledFilter.Compile(List(most + 1)).IndexDemand);
        Assert.Equal("B=[1]", DemandOf($"B = 1 and {List(most + 1)}"));
    }

    /// <summary>A long "and" is flat however the parser nested it, and in the order it was written.</summary>
    [Fact]
    public void A_long_and_is_one_list_in_the_order_written()
    {
        var all = Assert.IsType<IndexDemand.All>(CompiledFilter.Compile(Chain("and", 300, static i => $"P{i} = {i}")).IndexDemand);
        Assert.Equal(300, all.Parts.Length);
        for (int i = 0; i < 300; i++) Assert.Equal($"P{i}=[{i}]", Written(all.Parts[i]));
    }

    // ── The depth of the index ────────────────────────────────────────────────────

    /// <summary>
    /// A section that flattened less is asked for less, and an "or" with a branch it holds nothing
    /// for is not asked at all — not asked for the branches it does hold.
    /// </summary>
    [Fact]
    public void A_shallower_index_is_asked_for_what_it_holds()
    {
        var compiled = CompiledFilter.Compile("a.b.c = 1 or d = 2");
        string sep = ClefFields.PropertyPathSeparator.ToString();

        Assert.Equal($"Any(a{sep}b{sep}c=[1], d=[2])", Written(compiled.IndexDemand));
        Assert.Equal($"Any(a{sep}b{sep}c=[1], d=[2])", Written(compiled.ForIndexDepth(2).IndexDemand));
        Assert.Equal("-", Written(compiled.ForIndexDepth(1).IndexDemand));

        var and = CompiledFilter.Compile("a.b.c = 1 and (d = 2 or needle)");
        Assert.Equal($"All(a{sep}b{sep}c=[1], Any(d=[2], ~needle))", Written(and.IndexDemand));
        // Free text is searched deeper than a shallow index walked: its branch has no demand there, and the "or" none.
        Assert.Equal($"a{sep}b{sep}c=[1]", Written(and.ForIndexDepth(2).IndexDemand));
        Assert.Equal("-", Written(and.ForIndexDepth(1).IndexDemand));
    }

    // ── The tree, put to a section ─────────────────────────────────────────────────

    private static readonly (string Template, LogLevel Level, string User, int? Nameless)[] PageRows =
    [
        ("42",           LogLevel.Information, "alice", null),
        ("true",         LogLevel.Error,       "bob",   null),
        ("request done", LogLevel.Warning,     "bob",   null),
        ("request done", LogLevel.Error,       "carol", null),
        ("something",    LogLevel.Debug,       "dave",  42),
    ];

    private static byte[] PropertiesOf(string user, int? nameless, int took)
    {
        var body = new ArrayBufferWriter<byte>(32);
        var w    = new MessagePackWriter(body);
        w.WriteMapHeader(nameless is null ? 2 : 3);
        w.Write("User");
        w.Write(user);
        w.Write("Took");
        w.Write(took);
        if (nameless is { } number)
        {
            w.Write("");
            w.Write(number);
        }
        w.Flush();
        return body.WrittenSpan.ToArray();
    }

    /// <summary>
    /// One page a row: a template, a level and a user each, a <c>Took</c> of 10, 20, 30, 40 and 50,
    /// and in the last a number under a property of no name.
    /// </summary>
    private static byte[] SectionOfPages()
    {
        using var builder = new PageIndexBuilder();
        for (uint p = 0; p < PageRows.Length; p++)
        {
            var row = PageRows[p];
            var ev  = new SegmentEventRef(new EventId(0u, p).RawValue, 1_000 + p, row.Level, 0, 0, 0,
                                          row.Template, null, PropertiesOf(row.User, row.Nameless, ((int)p + 1) * 10), default);
            builder.Add(p, in ev);
            builder.EndPage();
        }
        return builder.Serialise();
    }

    /// <summary>The pages a filter and a level set leave of <see cref="SectionOfPages"/>, as the executor asks for them.</summary>
    private static int[] PagesLeft(string filter, params LogLevel[] levels)
    {
        byte[] section = SectionOfPages();
        Assert.True(PageIndexSection.TryOpen(section, PageRows.Length, out var index));

        (string, object?)[][]? hints = levels.Length == 0
            ? null
            : [.. levels.Select(static level => new (string, object?)[] { (ClefFields.Level, level.ToSeqString()) })];
        var question = new QueryExecutor.PageQuestions(CompiledFilter.Compile(filter), hints).For(index.Shape);

        var bits = new ulong[1];
        int left = index.Narrow(question, bits);
        int[] pages = [.. Enumerable.Range(0, PageRows.Length).Where(p => (bits[0] & (1UL << p)) != 0)];
        Assert.Equal(left, pages.Length);
        return pages;
    }

    /// <summary>
    /// The template is asked for by its TEXT, whatever the literal is: <c>@mt = 42</c> holds for
    /// the template "42", and a page is asked for that text — not for the number 42 as a
    /// property's value is filed, which is what the last page holds under a property of no name
    /// (the template's own bucket).
    /// </summary>
    [Fact]
    public void A_template_is_asked_for_by_the_text_of_the_literal()
    {
        Assert.True(FilterEvaluator.CompareValues("42", 42L, CompareOp.Eq));
        Assert.True(FilterEvaluator.CompareValues("true", true, CompareOp.Eq));

        Assert.Equal([0], PagesLeft("@mt = 42"));
        Assert.Equal([0], PagesLeft("@mt = '42'"));
        Assert.Equal([1], PagesLeft("@mt = true"));
        Assert.Equal([0, 2, 3], PagesLeft("@mt in [42, 'request done']"));
        Assert.Equal([0, 1], PagesLeft("@mt = 42 or User = 'bob' and @mt = true"));
        Assert.Empty(PagesLeft("@mt = 43"));
        Assert.Equal([4], PagesLeft("@mt = 'something'"));
    }

    /// <summary>A level set is one demand more, met together with the filter's: a page of one of the levels AND of the filter.</summary>
    [Fact]
    public void A_level_set_is_asked_with_the_filter()
    {
        Assert.Equal([1, 3], PagesLeft("", LogLevel.Error));
        Assert.Equal([1, 2, 3], PagesLeft("", LogLevel.Error, LogLevel.Warning));
        Assert.Empty(PagesLeft("", LogLevel.Fatal));

        Assert.Equal([1, 2], PagesLeft("User = 'bob'"));
        Assert.Equal([1], PagesLeft("User = 'bob'", LogLevel.Error));
        Assert.Equal([2], PagesLeft("User = 'bob'", LogLevel.Warning, LogLevel.Fatal));
        Assert.Empty(PagesLeft("User = 'alice'", LogLevel.Error));
        Assert.Equal([1, 3], PagesLeft("User = 'bob' or User = 'carol'", LogLevel.Error));

        // A filter with nothing to ask leaves the level set to be asked alone.
        Assert.Equal([1, 3], PagesLeft("User != 'x'", LogLevel.Error));
    }

    /// <summary>
    /// An ordering against a number is put to the pages with the rest of the filter: a page is
    /// asked for a number on the asked side of the literal, under the property's bucket.
    /// </summary>
    [Fact]
    public void An_ordering_is_asked_with_the_filter()
    {
        Assert.Equal([3, 4], PagesLeft("Took > 30"));
        Assert.Equal([2, 3, 4], PagesLeft("Took >= 30"));
        Assert.Equal([0], PagesLeft("Took < 20"));
        Assert.Equal([0, 1], PagesLeft("Took <= 20"));
        Assert.Equal([2, 3, 4], PagesLeft("Took > 25.5"));
        Assert.Empty(PagesLeft("Took > 50"));
        Assert.Empty(PagesLeft("Took < 10"));

        Assert.Equal([1, 2], PagesLeft("Took > 10 and User = 'bob'"));
        Assert.Empty(PagesLeft("Took > 30 and User = 'bob'"));
        Assert.Equal([0, 4], PagesLeft("Took > 40 or User = 'alice'"));
        Assert.Equal([2], PagesLeft("Took > 20 and Took < 40"));
        Assert.Equal([3], PagesLeft("Took > 30", LogLevel.Error));

        // No row has the property: no page. And what is no ordering against a number asks nothing.
        Assert.Empty(PagesLeft("Missing > 0"));
        Assert.Equal([0, 1, 2, 3, 4], PagesLeft("Took > '30'"));
        Assert.Equal([0, 1, 2, 3, 4], PagesLeft("not (Took > 30)"));

        // The property of no name holds a number on the last page — under the template's bucket,
        // which every group knows. It is not asked a range.
        Assert.Equal([0, 1, 2, 3, 4], PagesLeft("[''] > 0"));
    }
}
