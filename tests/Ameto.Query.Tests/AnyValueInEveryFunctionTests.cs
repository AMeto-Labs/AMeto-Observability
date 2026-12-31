using System.Buffers;
using System.Text;
using Ameto.Core;
using Ameto.Core.Serialization;
using Ameto.Query.Filtering;
using MessagePack;

namespace Ameto.Query.Tests;

/// <summary>
/// A predicate answers for whatever a property holds. One that throws ends the whole search at that event, and every list
/// the event is in: <c>toIsoString</c> did on an integer past the calendar, <c>datePart</c> and <c>timeOfDay</c> on an
/// instant whose clock elsewhere is.
/// </summary>
public sealed class AnyValueInEveryFunctionTests
{
    private const int Deep = 10 * LogEventSerializer.MaxValueNesting;

    /// <summary>One or more of each predicate. They read <c>p</c>, or an element of it.</summary>
    private static readonly string[] Filters =
    [
        "p = 5", "p <> 'x'", "p < 2.5", "p = null", "p = q", "q >= p", "p = true", "p.k = 5", "p[0] = 5", "p[4][0] <> 5",
        "@t > '2026-01-01'", "@tr = '0123456789abcdef0123456789abcdef'", "@l = 'Error'",
        "p like '%a_b%'", "p like 'a%'", "startsWith(p, 'a')", "ci_startsWith(p, 'a')", "contains(p, 'a')", "ci_contains(p, 'a')",
        "endsWith(p, 'a')", "ci_endsWith(p, 'a')", "length(p) > 1",
        "toJson(p) = '1'", "fromJson(p) = '1'", "fromJson(p).a = 1", "fromJson(p).a[0] <> 1", "fromJson(p).a like '%x%'",
        "fromJson(p).a in ['x', 5]", "has(fromJson(p).a)", "contains(fromJson(p).a, 'x')",
        "coalesce(p, q) = 5", "toLower(p) = 'a'", "toUpper(p) = 'A'", "toNumber(p) > 5", "substring(p, 1) = 'a'", "substring(p, 1, 2) = 'a'",
        "indexOf(p, 'a') = 1", "lastIndexOf(p, 'a') = 1", "replace(p, 'a', 'b') = 'b'", "concat(p, 'a') = 'a'", "typeOf(p) = 'number'",
        "elementAt(p, 0) = 5", "elementAt(p, 'k') = 5", "keys(p) = 'k'", "keys(p) <> 'k'", "values(p) = 5", "values(p) <> 5", "round(p, 2) = 5",
        "now() > 0", "dateTime(p) > 0", "toIsoString(p) = 'x'", "toIsoString(p, 14) = 'x'", "toIsoString(p, -14) = 'x'",
        "datePart(p, 'year') = 2026", "datePart(p, 'hour', 14) = 5", "datePart(p, 'weekday', -14) = 5", "timeOfDay(p, 14) > 0", "timeOfDay(p, -14) > 0",
        "timeSpan(p) > 0", "totalMilliseconds(p) > 0", "toTimeString(p) = 'x'", "toHexString(p) = '0x5'", "bucket(p, 0.1) = 5",
        "offsetIn('UTC', p) = 0", "arrived(p) > 0", "isDefined(p)", "has(p)", "has(p.k.k)", "p in [5, 'NaN', null]", "p not in [5]", "some text",
        "fromXml(p, '//a') = 'x'", "fromXml(p, 'string(/a)') = 'x'", "fromXml(p, 'count(//a)') = 1", "fromXml(p, '/') = 'x'",
        "fromBase64(p) = 'x'", "toBase64(p) = 'x'", "regexMatch(p, '(a+)+b')", "regexExtract(p, '(a)(b)?', 2) = 'x'",
    ];

    private static readonly object?[] Values =
    [
        null, true, 0L, 5L, -1L, long.MaxValue, long.MinValue, ulong.MaxValue,
        DateTimeOffset.MaxValue.Ticks, DateTimeOffset.MaxValue.Ticks + 1, DateTimeOffset.MaxValue.Ticks - TimeSpan.TicksPerHour, TimeSpan.TicksPerHour,
        0.0, -0.0, 0.1, double.Epsilon, double.MaxValue, double.MinValue, double.NaN, double.PositiveInfinity, double.NegativeInfinity,
        "", " ", "a", "aab", "NaN", "Infinity", "1e999", "true", "{", "{\"a\":[1,{\"a\":null}]}", "[[1]]", "\"", "=====", "YWFh", "�\0￾",
        "0001-01-01T00:00:00Z", "0001-01-01", "9999-12-31T23:59:59.9999999Z", "9999-12-31T23:59:59-14:00", "9999-12-31", "0000-00-00",
        "-10675199.02:48:05.4775808", "10675199.02:48:05.4775807", "99999999.00:00:00",
        "<a>x</a>", "<a", "<a/><a/>", "<!DOCTYPE a [<!ENTITY e 'x'>]><a>&e;</a>", "<a xmlns='u' xmlns:b='v' b:c='d'>x<!-- y --><?z w?><![CDATA[v]]></a>",
        Nested("<a>", "x", "</a>"), Nested("[", "1", "]"), Nested("{\"a\":", "1", "}"), Nested("(", "", ")"),
        new byte[] { 0xFF, 0, 1 }, Array.Empty<object?>(), new object?[] { null, 5L, double.NaN, "<a>x</a>", new object?[] { new object?[] { 1L } } },
        new Dictionary<string, object?>(), new Dictionary<string, object?> { ["k"] = new Dictionary<string, object?> { ["k"] = double.NaN }, [""] = null, ["\0\"'"] = new byte[] { 1 } },
    ];

    private static string Nested(string open, string inside, string close) =>
        string.Concat(Enumerable.Repeat(open, Deep)) + inside + string.Concat(Enumerable.Repeat(close, Deep));

    [Fact]
    public void No_value_makes_a_predicate_throw()
    {
        var events = Values.Select(static v => Event(v)).ToList();
        var thrown = new List<string>();
        foreach (string text in Filters)
        {
            var filter = CompiledFilter.Compile(text);
            for (int i = 0; i < events.Count; i++)
            {
                try { filter.Matches(events[i]); }
                catch (Exception ex) { thrown.Add($"{text} on {Show(Values[i])}: {ex.GetType().Name}: {ex.Message}"); }
            }
        }
        Assert.True(thrown.Count == 0, string.Join("\n", thrown));
    }

    /// <summary>
    /// The set a subquery leaves in its place has no text of its own, so it is asked here: on any value it answers what
    /// the same values written out as a list answer.
    /// </summary>
    [Fact]
    public void A_set_answers_what_the_written_list_answers()
    {
        string[] values  = ["x", "a", "5", "-1", "0", "0.1", "true", "NaN", "Infinity", "<a>x</a>", "k"];
        var      written = CompiledFilter.Compile($"p in [{string.Join(", ", values.Select(static v => $"'{v}'"))}]");
        var      set     = CompiledFilter.OfTree("p in (select p)", new InSetNode("p", values));

        var apart = Values.Where(v => written.Matches(Event(v)) != set.Matches(Event(v))).Select(Show).ToList();

        Assert.True(apart.Count == 0, string.Join("\n", apart));
        Assert.Contains(Values, v => set.Matches(Event(v)));
    }

    /// <summary>
    /// A filter says which properties it looks at (<see cref="CompiledFilter.PropertiesRead"/>), and is asked of spans that may have no
    /// others. Of such a one it answers what it answers of the whole.
    /// </summary>
    [Fact]
    public void A_filter_looks_at_no_property_but_those_it_names()
    {
        var apart = new List<string>();
        int held  = 0;
        foreach (string text in (string[])[.. Filters, "p.k = 'one name'", "p.k.k = 'one name'", "p[%].k = 5", "other = 'some text' and p = 5", "concat(q, r) = 'xy'"])
        {
            var filter = CompiledFilter.Compile(text);
            foreach (object? value in Values)
            {
                var  whole = Span(("p", "before"), ("other", "some text"), ("p", value), ("p.k", "one name"), ("q", "x"), ("p.k.k", "one name"), ("r", "y"));
                bool holds = filter.Matches(whole);
                if (holds) held++;
                if (holds != filter.Matches(NarrowedSpan.To(whole, filter.PropertiesRead))) apart.Add($"{text} on {Show(value)}: {holds} of the whole");
            }
        }
        Assert.True(apart.Count == 0, string.Join("\n", apart));
        Assert.True(held > 500, $"only {held} held");
    }

    private static SpanEvent Span(params (string Key, object? Value)[] attributes)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        var w      = new MessagePackWriter(buffer);
        w.WriteMapHeader(attributes.Length);
        foreach (var (key, value) in attributes) { w.Write(key); Write(ref w, value); }
        w.Flush();
        return new SpanEvent().Fill(1, 2, 3, 4, 1_788_000_000_000_000_000, 5_000_000, "GET /orders", "shop", "Ok", "Server", buffer.WrittenMemory);
    }

    /// <summary>The list above has every predicate of a property there is: one added to the language is one to add to it.</summary>
    [Fact]
    public void Every_predicate_is_asked()
    {
        Type[] ofNoProperty = [typeof(AndNode), typeof(OrNode), typeof(NotNode), typeof(MatchAllNode), typeof(LevelNode), typeof(TimeCompareNode), typeof(TraceIdCompareNode)];
        // A subquery is answered before any event is asked; the set that takes its place has a test of its own above.
        Type[] ofSubqueries = [typeof(InSubqueryNode), typeof(InSetNode)];
        var asked = Filters.SelectMany(static f => Types(FilterParser.Parse(f))).ToHashSet();
        var left  = typeof(FilterNode).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(FilterNode)) && !asked.Contains(t) && !ofNoProperty.Contains(t) && !ofSubqueries.Contains(t));
        Assert.Equal([], left.Select(static t => t.Name));

        static IEnumerable<Type> Types(FilterNode node) => node switch
        {
            AndNode and => Types(and.Left).Concat(Types(and.Right)),
            OrNode or   => Types(or.Left).Concat(Types(or.Right)),
            NotNode not => Types(not.Operand),
            _           => [node.GetType()],
        };
    }

    [Theory]
    [InlineData("toIsoString(p) = '9999-12-31T23:59:59.9999999+00:00'",     true)]
    [InlineData("toIsoString(p, -1) = '9999-12-31T22:59:59.9999999-01:00'", true)]
    [InlineData("toIsoString(p, 1) <> 'x'",                                 false)]
    [InlineData("datePart(p, 'hour') = 23",                                 true)]
    [InlineData("datePart(p, 'hour', -1) = 22",                             true)]
    [InlineData("datePart(p, 'hour', 1) >= 0",                              false)]
    [InlineData("timeOfDay(p, -1) > 0",                                     true)]
    [InlineData("timeOfDay(p, 1) >= 0",                                     false)]
    public void An_instant_is_read_on_a_clock_as_far_as_the_calendar_goes(string filter, bool expected)
    {
        Assert.Equal(expected, CompiledFilter.Compile(filter).Matches(Event(DateTimeOffset.MaxValue.Ticks)));
        Assert.Equal(expected, CompiledFilter.Compile(filter).Matches(Event("9999-12-31T23:59:59.9999999Z")));
    }

    /// <summary>The first day of the calendar is an instant a clock west of UTC has not reached.</summary>
    [Fact]
    public void The_first_instant_has_no_place_on_a_clock_behind_it()
    {
        Assert.True(CompiledFilter.Compile("datePart(p, 'year', 1) = 1").Matches(Event(0L)));
        Assert.False(CompiledFilter.Compile("datePart(p, 'year', -1) >= 0").Matches(Event(0L)));
        Assert.False(CompiledFilter.Compile("toIsoString(p) <> 'x'").Matches(Event(-1L)));
    }

    // ── fromXml ───────────────────────────────────────────────────────────────

    private static string Elements(int depth) =>
        string.Concat(Enumerable.Repeat("<a>", depth)) + "x" + string.Concat(Enumerable.Repeat("</a>", depth));

    /// <summary>
    /// A document is read as deep as a property's own maps and arrays are; one nested further is not read, as one that is
    /// not well formed is not, whatever the expression asks of it.
    /// </summary>
    [Theory]
    [InlineData("fromXml({0}, '//a') = 'x'")]
    [InlineData("fromXml({0}, 'string(/a)') = 'x'")]
    [InlineData("fromXml({0}, 'count(//a)') > 0")]
    [InlineData("fromXml({0}, '/a') <> 'y'")]
    public void Elements_are_read_as_deep_as_a_property_is(string filter)
    {
        foreach (var (depth, read) in new[] { (1, true), (DepthBoundXmlReader.MaxDepth, true), (DepthBoundXmlReader.MaxDepth + 1, false), (Deep, false) })
        {
            Assert.Equal(read, CompiledFilter.Compile(string.Format(filter, "p")).Matches(Event(Elements(depth))));

            var thrown = Event(null, new ExceptionInfo { Type = "E", Message = Elements(depth) });
            Assert.Equal(read, CompiledFilter.Compile(string.Format(filter, "@x.message")).Matches(thrown));
        }
    }

    /// <summary>Everything the bound does not refuse is the document <c>XDocument.Parse</c> makes of the text.</summary>
    [Theory]
    [InlineData("<a/>")]
    [InlineData("<?xml version='1.0' encoding='utf-16'?>\r\n<a b='1' c='&lt;&#x41;&amp;'>  <b> x\r\ny </b>\r\n  <b/> </a>")]
    [InlineData("<s:E xmlns:s='urn:s' xmlns='urn:d'><s:B id='1' s:id='2'><x xmlns=''>1</x><y xml:space='preserve'>  </y></s:B></s:E>")]
    [InlineData("<!-- before --><a>t<![CDATA[<raw> & ]]>u<!-- in --><?p i?></a><!-- after --><?q?>")]
    [InlineData("<a b='one\ttwo\nthree'>\u0416\u0435\u043B\u0435\u0437\u043E \uD83D\uDCB3</a>")]
    public void A_document_is_the_one_XDocument_parses(string xml)
    {
        using var reader = new DepthBoundXmlReader(xml);
        var read   = System.Xml.Linq.XDocument.Load(reader);
        var parsed = System.Xml.Linq.XDocument.Parse(xml);
        Assert.True(System.Xml.Linq.XNode.DeepEquals(parsed, read), $"{read} should be {parsed}");
        Assert.Equal(parsed.Declaration?.ToString(), read.Declaration?.ToString());
    }

    /// <summary>A DOCTYPE is passed over: the document is read, an entity it declares is not.</summary>
    [Fact]
    public void A_document_type_is_passed_over()
    {
        Assert.True(CompiledFilter.Compile("fromXml(p, '/a') = 'x'").Matches(Event("<!DOCTYPE a [<!ENTITY e 'y'>]><a>x</a>")));
        Assert.False(CompiledFilter.Compile("fromXml(p, '/a') <> 'x'").Matches(Event("<!DOCTYPE a [<!ENTITY e 'y'>]><a>&e;</a>")));
        Assert.False(CompiledFilter.Compile("fromXml(p, '/a') <> 'x'").Matches(Event("<a>not closed")));
    }

    private static string Show(object? value) => value switch
    {
        null       => "null",
        string s   => $"'{(s.Length > 40 ? s[..40] + "…" : s)}'",
        _          => $"{value} ({value.GetType().Name})",
    };

    private static LogEvent Event(object? value, ExceptionInfo? exception = null)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        var w      = new MessagePackWriter(buffer);
        w.WriteMapHeader(2);
        w.Write("p"); Write(ref w, value);
        w.Write("q"); w.Write("x");
        w.Flush();
        return new LogEvent
        {
            Id              = new EventId(0u, 1u),
            Timestamp       = new DateTimeOffset(2026, 9, 15, 10, 0, 0, TimeSpan.Zero),
            Level           = LogLevel.Information,
            MessageTemplate = "request handled",
            RawProperties   = buffer.WrittenMemory,
            Exception       = exception,
        };
    }

    private static void Write(ref MessagePackWriter w, object? value)
    {
        switch (value)
        {
            case null:      w.WriteNil();  break;
            case bool b:    w.Write(b);    break;
            case long l:    w.Write(l);    break;
            case ulong u:   w.Write(u);    break;
            case double d:  w.Write(d);    break;
            case string s:  w.Write(s);    break;
            case byte[] b:  w.Write(b);    break;
            case object?[] a:
                w.WriteArrayHeader(a.Length);
                foreach (object? x in a) Write(ref w, x);
                break;
            case Dictionary<string, object?> m:
                w.WriteMapHeader(m.Count);
                foreach (var (k, x) in m) { w.Write(k); Write(ref w, x); }
                break;
            default: throw new ArgumentException(value.GetType().Name);
        }
    }
}
