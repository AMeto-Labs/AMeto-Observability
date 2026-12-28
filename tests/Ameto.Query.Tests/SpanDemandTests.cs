using System.Globalization;
using MessagePack;
using Ameto.Core;
using Ameto.Core.Serialization;
using Ameto.Query.Filtering;
using Ameto.Testing;
using Xunit.Abstractions;

namespace Ameto.Query.Tests;

/// <summary>What a filter lets a store of spans pass over (<see cref="SpanDemand"/>): never a span the filter matches.</summary>
public sealed class SpanDemandTests(ITestOutputHelper log)
{
    private static CompiledFilter Filter(string filter)
    {
        string? where = AggregationParser.ParseStatement("from spans where " + filter).FilterText;
        return CompiledFilter.OfTree(where, FilterParser.ParseWithSubqueries(where, QuerySource.Spans));
    }

    private static SpanDemand? Of(string filter) => SpanDemand.Of(Filter(filter));

    private static string Text(SpanDemand? demand) => demand switch
    {
        null                     => "",
        SpanDemand.All all       => string.Join(" & ", all.Parts.Select(Text)),
        SpanDemand.Any any       => "(" + string.Join(" | ", any.Parts.Select(Text)) + ")",
        SpanDemand.Named d       => "name:" + d.Name,
        SpanDemand.InService d   => "service:" + d.Service,
        SpanDemand.OfStatus d    => "status:" + d.Status,
        SpanDemand.OfKind d      => "kind:" + d.Kind,
        SpanDemand.Lasting d     => (d.Least is null ? "" : "least") + (d.Greatest is null ? "" : "most"),
        SpanDemand.First         => "root",
        SpanDemand.Impossible    => "none",
        SpanDemand.WithAttribute d => $"[{d.Key}]" + (d.Within is null ? "" : $" in {d.Within}") + (d.Value is null ? "" : "=" + d.Value)
                                    + (double.IsNegativeInfinity(d.Least) ? "" : ">=" + d.Least.ToString(CultureInfo.InvariantCulture))
                                    + (double.IsPositiveInfinity(d.Greatest) ? "" : "<=" + d.Greatest.ToString(CultureInfo.InvariantCulture)),
        _ => throw new InvalidOperationException(demand.GetType().Name),
    };

    [Theory]
    [InlineData("@service = 'shop'",                                              "service:shop")]
    [InlineData("service.name = 'shop'",                                          "service:shop")]     // another name of the field
    [InlineData("@name = 'GET /a' and @kind = 'client'",                          "name:GET /a & kind:client")]
    [InlineData("@status = 'error' and @service = 'shop' and http.route = '/a'",  "status:error & service:shop & [http.route] in http=/a")]
    [InlineData("(route = '/a' and @status = 'Error') and @duration > 5",         "[route]=/a & status:Error & least")]
    [InlineData("@duration >= 5 and @duration < 7.5",                             "least & most")]
    [InlineData("@duration = 5",                                                  "leastmost")]
    [InlineData("@parent = null",                                                 "root")]
    [InlineData("@parent is null",                                                "root")]
    [InlineData("not has(@parent)",                                               "root")]
    [InlineData("@service in ['shop', 'pay'] and @status = 'Error'",              "(service:shop | service:pay) & status:Error")]
    [InlineData("@service in ['shop']",                                           "service:shop")]
    [InlineData("@service in ['shop', 5]",                                        "(service:shop | service:5)")]
    [InlineData("@service = 'shop' or @name = 'a'",                               "(service:shop | name:a)")]
    [InlineData("route = 5 or (@service = 'shop' and @name = 'a')",               "([route]=5 | service:shop & name:a)")]
    [InlineData("@tr = '000000000000000a000000000000000b' and @name = 'a'",       "name:a")]
    // An attribute: its value, a number between two, or that it is there at all.
    [InlineData("a = 'x'",              "[a]=x")]
    [InlineData("a = 2.5",              "[a]=2.5")]
    [InlineData("a = true",             "[a]=True")]
    [InlineData("a in ['x', 5, false]", "([a]=x | [a]=5 | [a]=False)")]
    [InlineData("a > 5",                "[a]>=5.000000000000001")]
    [InlineData("a >= 5",               "[a]>=5")]
    [InlineData("a < 5",                "[a]<=4.999999999999999")]
    [InlineData("a <= 5",               "[a]<=5")]
    [InlineData("a > 0",                "[a]>=5E-324")]
    [InlineData("a < 0.0",              "[a]<=-5E-324")]
    [InlineData("a > 9007199254740991", "[a]>=9007199254740992")]
    [InlineData("a > 9007199254740992", "[a]>=9007199254740992")]           // the next integer is kept as this one
    [InlineData("a < -9007199254740992", "[a]<=-9007199254740992")]
    [InlineData("a > 9007199254740993", "[a]>=9007199254740992")]           // of an integer no double holds, the one below it
    [InlineData("a >= 9007199254740993", "[a]>=9007199254740992")]
    [InlineData("a < 9007199254740993", "[a]<=9007199254740994")]
    [InlineData("a > '5'",              "[a]")]
    [InlineData("a > true",             "[a]")]
    [InlineData("a != null",            "[a]")]
    [InlineData("has(a)",               "[a]")]
    [InlineData("isDefined(a)",         "[a]")]
    [InlineData("a like 'x%'",          "[a]")]
    [InlineData("startsWith(a, 'x')",   "[a]")]
    [InlineData("contains(a, 'x')",     "[a]")]
    [InlineData("endsWith(a, 'x')",     "[a]")]
    // A dotted name is one key, or a way into a map; a position and any element lead into a list and are no key.
    [InlineData("a.b.c = 'x'",          "[a.b.c] in a=x")]
    [InlineData("a.b >= 5",             "[a.b] in a>=5")]
    [InlineData("a['b.c'].d = 'x'",     "[a.b.c.d] in a=x")]
    [InlineData("@Properties[0].a = 'x'", "[0.a] in 0=x")]   // the parser makes a name of it: a span is no list
    [InlineData("['a.b'] = 'x'",        "[a.b]=x")]
    [InlineData("a[0] = 'x'",           "[] in a")]
    [InlineData("a.b[0].c = 'x'",       "[] in a")]
    [InlineData("a[%].id = 5",          "[] in a")]
    [InlineData("a[%].id != 5",         "[] in a")]
    [InlineData("a[%].id in [5, 6]",    "[] in a")]
    [InlineData("a[0] > 5",             "[] in a")]                         // the bounds are of a value under the key itself
    [InlineData("a[0].b <= 5",          "[] in a")]
    [InlineData("has(a[%])",            "[] in a")]
    [InlineData("service = 'shop' and duration >= 5 and parent = null", "[service]=shop & [duration]>=5")]  // attributes of those names
    // A name that is spelled as another when it is stored is not looked for.
    [InlineData("['a\uFFFD'] = 'x'",    "")]
    [InlineData("['\uD800'] = 'x'",     "")]
    [InlineData("a['\uD800'] = 'x'",    "")]
    [InlineData("[''] = 'x'",           "")]
    // Nothing is known: the filter matches spans on either side of the condition, or there is none of these on the other.
    [InlineData("@service = 'shop' or not has(a)",                                "")]
    [InlineData("@service = 'shop' or timeout",                                   "")]
    [InlineData("not (@service = 'shop' and @status = 'Error')",                  "")]
    [InlineData("not @status = 'Error'",                                          "")]
    [InlineData("@service != 'shop'",                                             "")]
    [InlineData("@status != 'Error'",                                             "")]
    [InlineData("@duration != 5",                                                 "")]
    [InlineData("a != 5",                                                         "")]
    [InlineData("a = null",                                                       "")]
    [InlineData("not has(a)",                                                     "")]
    [InlineData("a in ['x', null]",                                               "")]
    [InlineData("a in []",                                                        "")]
    [InlineData("@service in [] or @name = 'a'",                                  "")]
    [InlineData("@parent != null",                                                "")]
    [InlineData("has(@parent)",                                                   "")]
    [InlineData("has(@name)",                                                     "")]
    [InlineData("@name like 'a%'",                                                "")]
    [InlineData("@name > 'a'",                                                    "")]
    [InlineData("@tr != '000000000000000a000000000000000b'",                      "")]
    [InlineData("@sp = '000000000000000b'",                                       "")]
    [InlineData("@service like 'sh%'",                                            "")]
    [InlineData("@service in ['shop', null]",                                     "")]
    [InlineData("not (@service in ['shop', 'pay'])",                              "")]
    [InlineData("@service = http.host",                                           "")]     // of two fields nothing is known beforehand
    [InlineData("a = b",                                                          "")]
    [InlineData("@duration > http.server.duration",                               "")]
    [InlineData("@parent = http.parent",                                          "")]
    [InlineData("@duration > '5'",                                                "")]
    [InlineData("length(a) = 5",                                                  "")]
    [InlineData("timeout",                                                        "")]
    public void Of_a_filter(string filter, string expected) => Assert.Equal(expected, Text(Of(filter)));

    /// <summary>Where the events are read too, a filter may ask for what a span has not.</summary>
    [Theory]
    [InlineData("@l = 'Error'",                       "none")]
    [InlineData("@l = 'Error' and @service = 'shop'", "none & service:shop")]
    [InlineData("@l = 'Error' or @status = 'Error'",  "(none | status:Error)")]
    [InlineData("error",                              "none")]                      // a word that is a level, alone in its clause
    [InlineData("verbose and @service = 'shop'",      "none & service:shop")]
    [InlineData("fatal or @status = 'Error'",         "(none | status:Error)")]
    [InlineData("@x.type = 'E'",                      "none")]
    [InlineData("@x.type in ['E', 'F']",              "none")]
    [InlineData("has(@x)",                            "none")]
    [InlineData("@mt like '%a%'",                     "none")]
    [InlineData("@l != 'Error'",                      "")]
    [InlineData("@x.type = null",                     "")]
    [InlineData("not has(@x)",                        "")]
    public void What_only_an_event_has_no_span_does(string filter, string expected)
    {
        var compiled = CompiledFilter.OfTree(filter, FilterParser.ParseWithSubqueries(filter, QuerySource.Events | QuerySource.Spans));
        Assert.Equal(expected, Text(SpanDemand.Of(compiled)));
        if (expected.StartsWith("none", StringComparison.Ordinal)) Assert.False(compiled.Matches(Span(1, "a", "shop", "Ok", "Client", [0x80])));
    }

    [Theory]
    [InlineData("@tr = '000000000000000a000000000000000b'",                    true)]
    [InlineData("@name = 'a' and (@tr = '000000000000000A000000000000000B' and b > 5)", true)]
    [InlineData("@tr = '000000000000000a000000000000000b' or @name = 'a'",     false)]
    [InlineData("not @tr = '000000000000000a000000000000000b'",                false)]
    [InlineData("@tr != '000000000000000a000000000000000b'",                   false)]
    [InlineData("@sp = '000000000000000b'",                                    false)]
    public void One_trace_is_said_to_be_the_only_one(string filter, bool isOne) =>
        Assert.Equal(isOne ? (0xAUL, 0xBUL) : null, SpanDemand.OneTrace(Filter(filter)));

    /// <summary>The store asks a page for each of the alternatives: past a few hundred it is quicker read.</summary>
    [Fact]
    public void Too_many_alternatives_are_none()
    {
        static string List(string name, int count) => $"{name} in [{string.Join(", ", Enumerable.Range(0, count))}]";
        static string Chain(int count) => string.Join(" or ", Enumerable.Range(0, count).Select(static i => "a = " + i));
        Assert.Equal(256, Assert.IsType<SpanDemand.Any>(Of(List("a", 256))).Parts.Count);
        Assert.Equal(256, Assert.IsType<SpanDemand.Any>(Of(Chain(256))).Parts.Count);
        Assert.Null(Of(List("a", 257)));
        Assert.Null(Of(Chain(257)));
        // But for the services, which are a set to the store and no question of a page each.
        Assert.Equal(2_000, Assert.IsType<SpanDemand.Any>(Of(List("@service", 2_000))).Parts.Count);
    }

    /// <summary>A value that is put into a filter by the server itself may be of a type the grammar has no number of, and its text that of another number.</summary>
    [Fact]
    public void A_number_of_a_type_the_grammar_does_not_make_is_not_looked_for_by_its_text()
    {
        foreach (object value in new object[] { 0.1f, 5ul, 5m, (byte)5, 5 })
            Assert.Equal("[a]", Text(SpanDemand.Of(CompiledFilter.OfTree(null, new CompareNode("a", CompareOp.Eq, value)))));
        foreach (object value in new object[] { 5L, 5d })
            Assert.Equal("[a]=5", Text(SpanDemand.Of(CompiledFilter.OfTree(null, new CompareNode("a", CompareOp.Eq, value)))));
    }

    /// <summary>The parser makes no such path. One that is made by hand finds nothing, and names no attribute to look for.</summary>
    [Fact]
    public void A_path_that_begins_at_a_place_in_a_list_demands_nothing() =>
        Assert.Equal("", Text(SpanDemand.Of(CompiledFilter.OfTree(null, new CompareNode($"{PropertyPath.IndexMarker}0{PropertyPath.Separator}a", CompareOp.Eq, "x")))));

    // ── A duration ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("@duration = {0}")]
    [InlineData("@duration >= {0}")]
    [InlineData("@duration <= {0}")]
    [InlineData("@duration in [{0}]")]
    public void A_duration_is_never_cut_too_close(string filter)
    {
        foreach (long nanos in new[] { 0, 1, 99, 100, 1_000_000, 1_234_567, 999_999_999, 86_400_000_000_001, 7_777_777_777_777_777, 9_007_199_254_740_993 })
        {
            string ms = (nanos / 1e6).ToString("F99", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
            var (least, most) = Assert.IsType<SpanDemand.Lasting>(Of(string.Format(filter, ms)));
            Assert.InRange(nanos, least ?? long.MinValue, most ?? long.MaxValue);
            // And close to it: a bound that lets everything through is none.
            if (least is not null) Assert.True(nanos - least <= 10 + nanos / 1_000_000_000, $"{least} for {nanos}");
            if (most is not null)  Assert.True(most - nanos  <= 10 + nanos / 1_000_000_000, $"{most} for {nanos}");
            Assert.True((least ?? most) is not null);
        }
    }

    [Theory]
    [InlineData("@duration < 10000000000000000000000000000000000000000.0", null, long.MaxValue)]
    [InlineData("@duration > -10000000000000000000000000000000000000000.0", long.MinValue, null)]
    public void What_no_duration_reaches_is_the_end_of_them(string filter, long? least, long? most) =>
        Assert.Equal(new SpanDemand.Lasting(least, most), Of(filter));

    // ── Never a span the filter matches ───────────────────────────────────────

    private static SpanEvent Span(ulong id, string name, string service, string status, string kind, byte[] attributes, ulong parent = 0, long nanos = 5_000_000) =>
        new SpanEvent().Fill(1, id, id, parent, 1_790_000_000_000_000_000, nanos, name, service, status, kind, attributes);

    /// <summary>The demand as its own words have it, of one span. <paramref name="map"/> is the span's attributes, read whole.</summary>
    private static bool Meets(SpanDemand demand, SpanEvent span, Dictionary<string, object?> map)
    {
        switch (demand)
        {
            case SpanDemand.All all:      return all.Parts.All(part => Meets(part, span, map));
            case SpanDemand.Any any:      return any.Parts.Any(part => Meets(part, span, map));
            case SpanDemand.Impossible:   return false;
            case SpanDemand.Named d:      return Same(span.MessageTemplate, d.Name);
            case SpanDemand.InService d:  return Same(span.ServiceName ?? "", d.Service);
            case SpanDemand.OfStatus d:   return Same(span.Status, d.Status);
            case SpanDemand.OfKind d:     return Same(span.Kind, d.Kind);
            case SpanDemand.First:        return span.ParentSpanId == 0;
            case SpanDemand.Lasting d:    return span.DurationNanos >= (d.Least ?? long.MinValue) && span.DurationNanos <= (d.Greatest ?? long.MaxValue);
            case SpanDemand.WithAttribute d:
                if (d.Within is not null && map.GetValueOrDefault(d.Within) is Dictionary<string, object?> or object?[]) return true;
                if (d.Key is null || map.GetValueOrDefault(d.Key) is not { } value) return false;
                switch (value)
                {
                    case string text: return d.Value is null || Same(text, d.Value);
                    case bool flag:   return d.Value is { } word ? Same(flag ? "true" : "false", word) : IsAnyNumber(d);
                    case long or double:
                        double number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                        if (d.Value is not null) return double.TryParse(d.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double wanted) && wanted.Equals(number);
                        return IsAnyNumber(d) || (number >= d.Least && number <= d.Greatest);
                    default: return true;       // a list, a map, bytes: whatever may be found in it
                }
            default: throw new InvalidOperationException(demand.GetType().Name);
        }
        static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
        static bool IsAnyNumber(SpanDemand.WithAttribute d) => d is { Least: double.NegativeInfinity, Greatest: double.PositiveInfinity };
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Of_a_span_the_filter_matches_its_demand_is_met(int seed)
    {
        var rng = new Random(seed);
        int matched = 0, withDemand = 0, passedOver = 0;
        for (int i = 0; i < 3_000; i++)
        {
            string text   = RandomSpanFilters.Filter(rng);
            var    filter = Filter(text);
            var    demand = SpanDemand.Of(filter);
            if (demand is null) continue;
            withDemand++;
            for (int s = 0; s < 40; s++)
            {
                byte[] map  = RandomSpanFilters.Attributes(rng);
                var    span = Span((ulong)s + 1, RandomSpanFilters.Name(rng), RandomSpanFilters.Service(rng), rng.Next(2) == 0 ? "Ok" : "Error", rng.Next(2) == 0 ? "Client" : "Server", map, (ulong)rng.Next(2), rng.Next(8) * 1_000_000L);
                bool isMet = Meets(demand, span, LogEventSerializer.DeserializePropertiesMap(map)!);
                if (!isMet) passedOver++;
                if (!filter.Matches(span)) continue;
                matched++;
                Assert.True(isMet, $"{text} matches a span that does not meet {Text(demand)}: {MessagePackSerializer.ConvertToJson(map)}");
            }
        }
        log.WriteLine($"{withDemand} filters with a demand; {matched} spans matched, {passedOver} do not meet it");
        Assert.True(withDemand > 1_500 && matched > 5_000 && passedOver > 20_000);
    }
}
