using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.TraceQL;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// THE ROOT TEST AND THE REGULAR EXPRESSIONS (Д4.1): <c>{ nestedSetParent &lt; 0 }</c> for a root span,
/// Grafana Tempo's spelling, and <c>=~</c> / <c>!~</c> as anchored, case-blind regular expressions —
/// what "the root's name contains" is written with.
///
/// <para>EVERY ANSWER IS ASKED THREE WAYS (<see cref="Eval"/>): of the predicate, of the evaluator that
/// reads every attribute a filter names in one walk of the span's map (#94), and of the span's map
/// twin — its dictionary written out as msgpack, the shape storage hands a page — so a node the walk
/// compiles on its own (<see cref="RegexPredicate"/> on an attribute) cannot answer differently there
/// without a fact below going red.</para>
///
/// <para>The storage half — the hint that only roots be read, on the hot tier and in v2, v3 and v4
/// segments — is <see cref="TraceRootOnlyScanTests"/>.</para>
/// </summary>
public sealed class TraceQLRootAndRegexTests
{
    private readonly ITestOutputHelper _out;
    public TraceQLRootAndRegexTests(ITestOutputHelper output) => _out = output;

    private static SpanRecord Span(bool root = true, string name = "GET /api/orders", string service = "checkout",
                                   Dictionary<string, object?>? attrs = null) => new()
    {
        TraceId           = new TraceId(1, 2),
        SpanId            = new SpanId(3),
        ParentSpanId      = root ? default : new SpanId(7),
        StartTimeUnixNano = 1_000,
        DurationNanos     = 5_000_000,
        Name              = name,
        ServiceName       = service,
        Kind              = SpanKind.Server,
        Status            = SpanStatusCode.Ok,
        Attributes        = attrs,
    };

    /// <summary><paramref name="span"/> with its dictionary written out as one msgpack map.</summary>
    private static SpanRecord Blobbed(SpanRecord span)
    {
        var attrs = span.Attributes ?? throw new ArgumentException("the span carries no dictionary", nameof(span));
        var buf   = new System.Buffers.ArrayBufferWriter<byte>(64);
        var w     = new MessagePack.MessagePackWriter(buf);
        w.WriteMapHeader(attrs.Count);
        foreach (var (key, value) in attrs)
        {
            w.Write(key);
            switch (value)
            {
                case null:     w.WriteNil(); break;
                case string s: w.Write(s);   break;
                case long l:   w.Write(l);   break;
                case double d: w.Write(d);   break;
                case bool b:   w.Write(b);   break;
                case string[] items:
                    w.WriteArrayHeader(items.Length);
                    foreach (var item in items) w.Write(item);
                    break;
                default: throw new ArgumentException($"no msgpack shape for a {value.GetType()} attribute", nameof(span));
            }
        }
        w.Flush();

        return new SpanRecord
        {
            TraceId           = span.TraceId,
            SpanId            = span.SpanId,
            ParentSpanId      = span.ParentSpanId,
            StartTimeUnixNano = span.StartTimeUnixNano,
            DurationNanos     = span.DurationNanos,
            Name              = span.Name,
            ServiceName       = span.ServiceName,
            Kind              = span.Kind,
            Status            = span.Status,
            HttpStatusCode    = span.HttpStatusCode,
            AttributesBytes   = buf.WrittenSpan.ToArray(),
        };
    }

    /// <summary>
    /// The predicate's answer, asserted equal to the shared walk's — and, for a span with a
    /// dictionary, to both of theirs on its map twin.
    /// </summary>
    private static bool? Eval(string query, SpanRecord span)
    {
        var   pred  = TraceQLParser.Parse(query);
        bool? alone = pred.Evaluate(span);
        Assert.Equal(alone, new SpanPredicateEvaluator(pred).Evaluate(span));

        if (span.Attributes is not null)
        {
            var twin = Blobbed(span);
            Assert.Equal(alone, pred.Evaluate(twin));
            Assert.Equal(alone, new SpanPredicateEvaluator(pred).Evaluate(twin));
        }
        return alone;
    }

    // ── nestedSetParent ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("{ nestedSetParent < 0 }",   true)]
    [InlineData("{ nestedSetParent = -1 }",  true)]
    [InlineData("{ nestedSetParent <= -1 }", true)]
    [InlineData("{ nestedSetParent >= 0 }",  false)]
    [InlineData("{ nestedSetParent > -1 }",  false)]
    [InlineData("{ nestedSetParent != -1 }", false)]
    [InlineData("{ NestedSetParent < 0 }",   true)]    // an intrinsic's name is read without case, as every one is
    public void The_six_forms_of_the_root_test_parse(string query, bool root)
    {
        var node = Assert.IsType<RootSpanPredicate>(TraceQLParser.Parse(query));
        Assert.Equal(root, node.Root);

        Assert.Equal(root,  Eval(query, Span(root: true)));
        Assert.Equal(!root, Eval(query, Span(root: false)));
    }

    /// <summary>
    /// A ROOT IS A SPAN WITH NO PARENT, whatever else it carries: the test reads the parent id and
    /// nothing else, so it is never unknown — not on a span with no map, nor one whose attributes
    /// are not there.
    /// </summary>
    [Fact]
    public void The_root_test_composes_and_is_never_unknown()
    {
        var root  = Span(root: true,  name: "GET /api/orders");
        var child = Span(root: false, name: "SELECT orders");

        Assert.Equal(false, Eval("{ !(nestedSetParent < 0) }", root));
        Assert.Equal(true,  Eval("{ !(nestedSetParent < 0) }", child));
        Assert.Equal(true,  Eval("""{ nestedSetParent < 0 || name = "SELECT orders" }""", child));
        Assert.Equal(false, Eval("""{ nestedSetParent < 0 && name = "SELECT orders" }""", child));

        // false || unknown is unknown, true || unknown is true: the root test is one of the two.
        Assert.Equal(true, Eval("""{ nestedSetParent < 0 || .absent = "x" }""", root));
        Assert.Null(Eval("""{ nestedSetParent >= 0 || .absent = "x" }""", root));
        Assert.Equal(true, Eval("""{ nestedSetParent < 0 || .absent = "x" }""", Span(attrs: new() { ["other"] = "y" })));
    }

    /// <summary>
    /// THIS STORE KEEPS NO NESTED-SET NUMBERING, so nothing but the root test is taken: a form that
    /// asks for a number it does not have is refused rather than answered as a root test it does not
    /// spell. The bare word used to be an attribute's name, and <c>{ nestedSetParent &lt; 0 }</c>
    /// matched nothing, without a word.
    /// </summary>
    [Theory]
    [InlineData("{ nestedSetParent > 3 }")]
    [InlineData("{ nestedSetParent < -1 }")]
    [InlineData("{ nestedSetParent <= 0 }")]
    [InlineData("{ nestedSetParent = 0 }")]
    [InlineData("{ nestedSetParent > 0 }")]
    [InlineData("{ nestedSetParent >= -1 }")]
    [InlineData("{ nestedSetParent < 1 }")]
    [InlineData("{ nestedSetParent < 0.5 }")]
    [InlineData("{ nestedSetParent = nil }")]
    [InlineData("{ nestedSetParent != nil }")]
    [InlineData("""{ nestedSetParent = "-1" }""")]
    [InlineData("{ nestedSetParent < 0ms }")]
    [InlineData("""{ nestedSetParent =~ "-1" }""")]
    [InlineData("""{ nestedSetParent =~ "-.*" }""")]
    [InlineData("""{ nestedSetParent !~ "-1" }""")]
    [InlineData("{ nestedSetParent =~ -1 }")]
    [InlineData("{ nestedSetParent !~ -1 }")]
    public void Every_other_form_of_nestedSetParent_is_refused(string query)
    {
        var ex = Assert.Throws<TraceQLException>(() => TraceQLParser.Parse(query));
        Assert.Contains("nestedSetParent < 0", ex.Message);
    }

    [Fact]
    public void With_its_dot_nestedSetParent_is_still_an_attribute()
    {
        var attr = Assert.IsType<AttributePredicate>(TraceQLParser.Parse("{ .nestedSetParent < 0 }"));
        Assert.Equal("nestedSetParent", attr.Key);
    }

    /// <summary>
    /// ONLY A ROOT TEST THE WHOLE FILTER REQUIRES asks storage for roots alone: one under an <c>||</c>
    /// or a <c>!</c> does not, and neither does the other half, <c>&gt;= 0</c> — almost every span has
    /// a parent, and the scan has nothing cheaper to step over it by.
    /// </summary>
    [Theory]
    [InlineData("{ nestedSetParent < 0 }",                                   true)]
    [InlineData("""{ nestedSetParent = -1 && service = "checkout" }""",      true)]
    [InlineData("{ duration > 1s && (nestedSetParent < 0 && status = error) }", true)]
    [InlineData("{ nestedSetParent >= 0 }",                                  false)]
    [InlineData("""{ nestedSetParent < 0 || name = "x" }""",                 false)]
    [InlineData("{ !(nestedSetParent >= 0) }",                               false)]
    public void Only_a_root_test_in_the_and_chain_asks_for_roots_only(string query, bool rootOnly) =>
        Assert.Equal(rootOnly, TraceQLExecutor.ExtractHints(TraceQLParser.Parse(query)).RootOnly);

    // ── =~ and !~ ────────────────────────────────────────────────────────────────

    [Fact]
    public void The_lexer_reads_both_operators()
    {
        var kinds = TraceQLLexer.Tokenize("=~ !~ != ! =").Select(t => t.Kind).ToArray();
        Assert.Equal(new[] { TokenKind.RegexEq, TokenKind.RegexNeq, TokenKind.Neq, TokenKind.Not, TokenKind.Eq, TokenKind.Eof }, kinds);
    }

    /// <summary>
    /// A VALUE THAT IS NO PATTERN IS COMPARED AS <c>=</c> COMPARES IT: a quoted string without a
    /// metacharacter, a bare word, a number, <c>nil</c>. The node is <c>=</c>'s own, so everything
    /// <c>=</c> has comes with it — its case folding, the service hint, the alerts' road by
    /// statistics — and a query written with <c>=~</c> before this release answers as it did.
    /// </summary>
    [Fact]
    public void A_value_with_no_metacharacter_is_compared_as_equality()
    {
        var name = Assert.IsType<NamePredicate>(TraceQLParser.Parse("""{ name =~ "GET /api/orders" }"""));
        Assert.Equal((TraceQLOp.Eq, "GET /api/orders"), (name.Op, name.Value));

        var service = Assert.IsType<ServicePredicate>(TraceQLParser.Parse("""{ service.name !~ "checkout" }"""));
        Assert.Equal((TraceQLOp.Neq, "checkout"), (service.Op, service.Value));

        var tenant = Assert.IsType<AttributePredicate>(TraceQLParser.Parse("""{ .tenant =~ "acme-co" }"""));   // '-' is no metacharacter
        Assert.Equal((TraceQLOp.Eq, "acme-co"), (tenant.Op, tenant.Value.StringVal));

        var retry = Assert.IsType<AttributePredicate>(TraceQLParser.Parse("{ .retry !~ 3 }"));
        Assert.Equal((TraceQLOp.Neq, true, 3.0), (retry.Op, retry.Value.IsNumber, retry.Value.Number));

        Assert.IsType<StatusPredicate>(TraceQLParser.Parse("{ status =~ error }"));

        // A bare word is no pattern, a dot in it included: the word itself, as `=` compares it.
        var peer = Span(attrs: new() { ["peer"] = "dbXlocal" });
        Assert.Equal(false, Eval("{ .peer =~ db.local }", peer));
        Assert.Equal(true,  Eval("{ .peer =~ \"db.local\" }", peer));
        Assert.False(Assert.IsType<AttributePresencePredicate>(TraceQLParser.Parse("{ .tenant =~ nil }")).Present);
        Assert.True(Assert.IsType<AttributePresencePredicate>(TraceQLParser.Parse("{ .tenant !~ nil }")).Present);

        Assert.Equal("checkout", TraceQLExecutor.ExtractHints(TraceQLParser.Parse("""{ service =~ "checkout" }""")).ServiceName);
    }

    /// <summary>
    /// THE CASE FOLDING OF <c>=</c> STAYS WITH A STRING THAT IS NO PATTERN, and the regular
    /// expression's comes with one that is — and the two differ, which is why the line is where it
    /// is: the Kelvin sign (U+212A) is a k to a regular expression and not to <c>=</c>.
    /// </summary>
    [Fact]
    public void A_string_that_is_no_pattern_keeps_the_folding_of_equality()
    {
        var k = Span(name: "k");
        Assert.Equal(false, Eval("{ name =~ \"K\" }",   k));
        Assert.Equal(true,  Eval("{ name =~ \"(K)\" }", k));
    }

    [Theory]
    [InlineData("""{ name =~ ".*orders.*" }""",           RegexTarget.Name,      null,               false)]
    [InlineData("""{ span.name !~ ".*orders.*" }""",      RegexTarget.Name,      null,               true)]
    [InlineData("""{ service =~ "check.*" }""",           RegexTarget.Service,   null,               false)]
    [InlineData("""{ service.name !~ "check.*" }""",      RegexTarget.Service,   null,               true)]
    [InlineData("""{ .http.route =~ "/api/.*" }""",       RegexTarget.Attribute, "http.route",       false)]
    [InlineData("""{ db.system =~ "ms.*" }""",            RegexTarget.Attribute, "db.system",        false)]
    [InlineData("""{ .http.status_code =~ "5.." }""",     RegexTarget.Attribute, "http.status_code", false)]
    public void A_pattern_builds_a_node_that_names_what_it_compares(string query, RegexTarget target, string? key, bool negated)
    {
        var node = Assert.IsType<RegexPredicate>(TraceQLParser.Parse(query));
        Assert.Equal((target, key, negated), (node.Target, node.Key, node.Negated));
    }

    [Theory]
    [InlineData("""{ status =~ "err.*" }""")]
    [InlineData("""{ kind =~ "serv.*" }""")]
    [InlineData("""{ span.kind !~ "serv.*" }""")]
    [InlineData("""{ duration =~ "1.*" }""")]
    public void A_pattern_against_a_field_that_is_not_text_is_refused(string query) =>
        Assert.Contains("not text", Assert.Throws<TraceQLException>(() => TraceQLParser.Parse(query)).Message);

    /// <summary>
    /// EVERY METACHARACTER MAKES A PATTERN ON ITS OWN — each of the fourteen, alone in its string:
    /// what the string asks is then a pattern's question, or a pattern's error, and no longer whether
    /// the value is that text.
    /// </summary>
    [Theory]
    [InlineData(@"a\d")]
    [InlineData("a.c")]
    [InlineData("ab*")]
    [InlineData("ab+")]
    [InlineData("ab?")]
    [InlineData("a|b")]
    [InlineData("a(")]
    [InlineData("a)")]
    [InlineData("[a")]
    [InlineData("a]")]
    [InlineData("a{")]
    [InlineData("a}")]
    [InlineData("^a")]
    [InlineData("a$")]
    public void Each_metacharacter_alone_makes_a_pattern(string pattern)
    {
        string query = "{ .k =~ `" + pattern + "` }";
        try { Assert.IsType<RegexPredicate>(TraceQLParser.Parse(query)); }
        catch (TraceQLException ex) { Assert.Contains("is not a regular expression", ex.Message); }
    }

    /// <summary>
    /// ANCHORED AT BOTH ENDS, AS TEMPO'S ARE, and by <c>\A</c> and <c>\z</c>: <c>$</c> also matches
    /// before a last line break. Blind to case, as every string comparison here is; <c>(?-i)</c>
    /// turns case back on. <c>.</c> stops at a line break, as RE2's does; <c>(?s)</c> lets it pass.
    /// The backslashes are the pattern's own.
    /// </summary>
    [Fact]
    public void A_pattern_is_anchored_at_both_ends_and_blind_to_case()
    {
        Assert.Equal(false, Eval("""{ name =~ "a.b" }""",     Span(name: "xa-by")));
        Assert.Equal(true,  Eval("""{ name =~ ".*a.b.*" }""", Span(name: "xa-by")));
        Assert.Equal(true,  Eval("""{ name =~ "a.b" }""",     Span(name: "A-B")));
        Assert.Equal(false, Eval("""{ name =~ "a.b" }""",     Span(name: "a-b\n")));
        Assert.Equal(false, Eval("""{ name =~ "(?-i)A.B" }""", Span(name: "a-b")));

        var statement = Span(attrs: new() { ["db.statement"] = "SELECT *\nFROM orders" });
        Assert.Equal(false, Eval("""{ .db.statement =~ "SELECT.*" }""",     statement));
        Assert.Equal(true,  Eval("""{ .db.statement =~ "(?s)SELECT.*" }""", statement));

        Assert.Equal(true,  Eval("""{ name =~ `\d+` }""",  Span(name: "123")));
        Assert.Equal(false, Eval("""{ name =~ `a\.b` }""", Span(name: "axb")));
        Assert.Equal(true,  Eval("""{ name =~ `a\.b` }""", Span(name: "a.b")));
        Assert.Equal(true,  Eval("""{ service =~ "check.*" }""", Span(service: "CHECKOUT")));
    }

    /// <summary>
    /// WITH ITS DOT, AND ONLY WITH IT, <c>http.status_code</c> is the promoted status, which the OTLP
    /// mapper takes from <c>http.response.status_code</c> or <c>http.status_code</c>, whichever the span
    /// was sent with. Without the dot it is an intrinsic this TraceQL does not know, read as the attribute
    /// of that name (<c>TraceQLParser.BuildIntrinsicPredicate</c>): a span of a service that sends
    /// <c>http.response.status_code</c> alone — every .NET 8+ one — does not answer it. So the handbook
    /// writes the dot.
    /// </summary>
    [Fact]
    public void Without_its_dot_http_status_code_is_the_attribute_of_that_name_alone()
    {
        var current = Sent("http.response.status_code");
        Assert.Equal(true, Eval("{ .http.status_code >= 500 }", current));
        Assert.Null(Eval("{ http.status_code >= 500 }", current));

        var legacy = Sent("http.status_code");
        Assert.Equal(true, Eval("{ .http.status_code >= 500 }", legacy));
        Assert.Equal(true, Eval("{ http.status_code >= 500 }", legacy));

        // A span as the mapper builds it: the status promoted, the attribute it came from kept.
        static SpanRecord Sent(string key) => new()
        {
            TraceId           = new TraceId(1, 2),
            SpanId            = new SpanId(3),
            StartTimeUnixNano = 1_000,
            DurationNanos     = 5_000_000,
            Name              = "GET /api/orders",
            ServiceName       = "checkout",
            Kind              = SpanKind.Server,
            Status            = SpanStatusCode.Error,
            HttpStatusCode    = 503,
            Attributes        = new Dictionary<string, object?> { [key] = 503L },
        };
    }

    /// <summary>
    /// A NUMBER OR A BOOLEAN IS MATCHED BY THE TEXT <c>=</c> COMPARES A QUOTED STRING WITH: the
    /// invariant text (#86) — asked under a culture whose decimal separator is a comma, so a
    /// formatting that reads the culture would put <c>0,375</c> where the pattern looks for a dot.
    /// </summary>
    [Fact]
    public void A_number_or_a_boolean_is_matched_by_its_invariant_text()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("ru-KZ");
        try
        {
            var span = Span(attrs: new() { ["http.status_code"] = 503L, ["ratio"] = 0.375, ["cached"] = true });
            Assert.Equal(true,  Eval("""{ .http.status_code =~ "5.." }""", span));
            Assert.Equal(false, Eval("""{ .http.status_code =~ "4.." }""", span));
            Assert.Equal(true,  Eval("""{ .ratio =~ `0\.37.*` }""",          span));
            Assert.Equal(true,  Eval("""{ .cached =~ "t.ue" }""",            span));
            Assert.Equal(true,  Eval("""{ .cached !~ "f.*" }""",             span));
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    /// <summary>
    /// A SPAN THAT CANNOT ANSWER MUST NOT ANSWER "NO" (#74): an attribute the span does not carry, or
    /// carries as nil, is unknown to <c>=~</c> AND to <c>!~</c>, so <c>!~</c> does not select a span
    /// without the attribute — and <c>!(=~)</c>, its other spelling, does not either.
    /// </summary>
    [Fact]
    public void An_attribute_that_is_not_there_matches_neither_operator()
    {
        var none = Span(attrs: new() { ["other"] = "x" });
        Assert.Null(Eval("""{ .tenant =~ "a.*" }""",    none));
        Assert.Null(Eval("""{ .tenant !~ "a.*" }""",    none));
        Assert.Null(Eval("""{ !(.tenant =~ "a.*") }""", none));
        Assert.Null(Eval("""{ .tenant !~ "a.*" }""",    Span(attrs: new() { ["tenant"] = null })));
        Assert.Null(Eval("""{ .tenant !~ "a.*" }""",    Span()));

        var acme = Span(attrs: new() { ["tenant"] = "acme" });
        Assert.Equal(true,  Eval("""{ .tenant =~ "a.*" }""", acme));
        Assert.Equal(false, Eval("""{ .tenant !~ "a.*" }""", acme));
        Assert.Equal(true,  Eval("""{ .tenant !~ "b.*" }""", acme));
    }

    /// <summary>
    /// THE SHARED WALK READS A PATTERN'S ATTRIBUTE ITSELF — a node of its own, over the walk's slot —
    /// and does not hand it back to the AST: were it handed back, every comparison of the two in
    /// this class would compare the AST with itself.
    /// </summary>
    [Fact]
    public void The_shared_walk_reads_the_attribute_a_pattern_names()
    {
        var span = Blobbed(Span(attrs: new() { ["tenant"] = "acme", ["region"] = "eu-west" }));
        var walk = new SpanPredicateEvaluator(TraceQLParser.Parse("""{ .tenant =~ "a.*" && .region !~ "us.*" }"""));

        Assert.Equal(true, walk.Evaluate(span));
        Assert.True(walk.WalksForTest > 0, "the walk never read the span's map: the pattern was answered by the AST");
    }

    /// <summary>An array or a map is no text to match, as it is no value to compare: unknown to both.</summary>
    [Fact]
    public void A_list_is_unknown_to_both_operators()
    {
        var span = Blobbed(Span(attrs: new() { ["tags"] = new[] { "a", "b" } }));
        foreach (var query in new[] { """{ .tags =~ ".*" }""", """{ .tags !~ "x.*" }""" })
        {
            var pred = TraceQLParser.Parse(query);
            Assert.Null(pred.Evaluate(span));
            Assert.Null(new SpanPredicateEvaluator(pred).Evaluate(span));
        }
    }

    /// <summary>A value past the 256 characters the stack holds is read through a pooled buffer, and answers the same.</summary>
    [Fact]
    public void A_long_value_answers_as_a_short_one()
    {
        string tail = new('x', 5_000);
        var span = Span(attrs: new() { ["db.statement"] = "SELECT " + tail + " FROM orders" });
        Assert.Equal(true,  Eval("""{ .db.statement =~ "select x+ from .*" }""", span));
        Assert.Equal(false, Eval("""{ .db.statement =~ "select x+ into .*" }""", span));
    }

    // ── What is refused ──────────────────────────────────────────────────────────

    /// <summary>
    /// A PATTERN THAT DOES NOT PARSE IS A QUERY ERROR — and one that parses only wrapped is one too:
    /// <c>a)|(b</c>, read inside the anchoring group, would close it and ask a valid, unanchored
    /// question of its own.
    /// </summary>
    [Theory]
    [InlineData("a(")]
    [InlineData("a)")]
    [InlineData("[a")]
    [InlineData(@"a\")]
    [InlineData("*a")]
    [InlineData("a{2,1}")]
    [InlineData(@"\p{Nope}")]
    [InlineData("a**")]
    [InlineData("a)|(b")]
    [InlineData("(?x)a #c")]
    public void A_pattern_that_does_not_parse_is_a_query_error(string pattern)
    {
        var ex = Assert.Throws<TraceQLException>(() => new RegexPredicate(RegexTarget.Name, null, pattern, false));
        _out.WriteLine($"{pattern}: {ex.Message}");
        Assert.Contains($"\"{pattern}\"", ex.Message);
    }

    /// <summary>
    /// A PATTERN THAT NEEDS BACKTRACKING IS A QUERY ERROR, as it is to RE2, Tempo's engine — and so is
    /// one that repeats more than a linear-time automaton can hold.
    /// </summary>
    [Theory]
    [InlineData("(?=a)a")]
    [InlineData("(?!a)b")]
    [InlineData("(?<=a)b")]
    [InlineData("(?<!a)b")]
    [InlineData(@"(a)\1")]
    [InlineData(@"(?<n>a)\k<n>")]
    [InlineData("(?>a)")]
    [InlineData("(?(a)b|c)")]
    [InlineData(@"\Ga")]
    [InlineData("a{100000}")]
    public void A_pattern_that_needs_backtracking_is_a_query_error(string pattern)
    {
        var ex = Assert.Throws<TraceQLException>(() => new RegexPredicate(RegexTarget.Name, null, pattern, false));
        _out.WriteLine($"{pattern}: {ex.Message}");
        Assert.Contains($"\"{pattern}\"", ex.Message);
    }

    /// <summary>The refusal reaches the query as a parse error does, naming the pattern.</summary>
    [Fact]
    public void A_refused_pattern_is_a_parse_error_of_the_query()
    {
        var ex = Assert.Throws<TraceQLException>(() => TraceQLParser.Parse("""{ .tenant =~ "(?=a)a" }"""));
        Assert.Contains("\"(?=a)a\"", ex.Message);
    }

    [Fact]
    public void A_pattern_past_1024_characters_is_refused()
    {
        _ = new RegexPredicate(RegexTarget.Name, null, "a" + new string('.', RegexPredicate.MaxPatternChars - 1), false);

        var ex = Assert.Throws<TraceQLException>(() =>
            new RegexPredicate(RegexTarget.Name, null, new string('.', RegexPredicate.MaxPatternChars + 1), false));
        Assert.Contains("1025", ex.Message);
        Assert.Contains("1024", ex.Message);
    }

    // ── Time and memory ──────────────────────────────────────────────────────────

    /// <summary>
    /// LINEAR, NOT BACKTRACKING: <c>(a+)+b</c> on a hundred thousand a's — 2^100 000 steps for a
    /// backtracking engine — answers. Asserted on the engine the expression was built for too: the
    /// match clock would stop a backtracking one, and that is a different failure from this.
    /// </summary>
    [Fact]
    public void A_pattern_that_would_backtrack_answers_in_linear_time()
    {
        var node = new RegexPredicate(RegexTarget.Name, null, "(a+)+b", false);
        Assert.True(node.RegexForTest.Options.HasFlag(RegexOptions.NonBacktracking));
        Assert.Equal(false, node.Evaluate(Span(name: new string('a', 100_000))));
    }

    /// <summary>
    /// LINEAR IS NOT CHEAP, so every match has a clock: the automaton of a counted repetition inside
    /// another costs seconds to build on its first value — measured 6 to 13 s for this pattern, for
    /// one value of any length — and the query is ended at <see cref="RegexPredicate.MatchTimeout"/>
    /// with words that name the pattern. Asked of the node, of the shared walk on an attribute, and
    /// of a page.
    /// </summary>
    [Fact]
    public async Task A_match_past_its_clock_ends_the_query_with_words()
    {
        const string Slow = @"(\w{0,99}){10}x";

        var sw = Stopwatch.StartNew();
        var ex = Assert.Throws<TraceQLException>(() =>
            new RegexPredicate(RegexTarget.Name, null, Slow, false).Evaluate(Span(name: new string('a', 1_000))));
        _out.WriteLine($"stopped after {sw.ElapsedMilliseconds} ms: {ex.Message}");
        Assert.Contains($"\"{Slow}\"", ex.Message);
        Assert.Contains("250 ms", ex.Message);
        Assert.Contains("1000 characters", ex.Message);

        // The build grows with the states a value walks the automaton through — a value of 300
        // characters built this one in under the clock — so these are as long as the first.
        var walk = new SpanPredicateEvaluator(TraceQLParser.Parse("{ .db.statement =~ `" + Slow + "` }"));
        sw.Restart();
        Assert.Throws<TraceQLException>(() =>
            walk.Evaluate(Blobbed(Span(attrs: new() { ["db.statement"] = new string('a', 2_000) }))));
        _out.WriteLine($"the shared walk stopped after {sw.ElapsedMilliseconds} ms");

        var page = TraceQLExecutor.ExecuteAsync(new OneSpan(Span(name: new string('a', 2_000))),
            TraceQLParser.Parse("{ name =~ `" + Slow + "` }"),
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(1), 10, CancellationToken.None);
        await Assert.ThrowsAsync<TraceQLException>(() => page);
    }

    /// <summary>
    /// THE CLOCK HOLDS ON THE SECOND VALUE TOO, and on every one after it: an alert rule keeps its predicate from
    /// check to check. The linear engine went on from the automaton the first match had built and ran 17 to 21 s
    /// here, its clock unread. The bound is far over 250 ms, for a slow machine, and far under that; the first
    /// ask is not held to it, being what it always was.
    ///
    /// <para>AND THE PREDICATE IS NOT SPOILED BY IT: an ordinary name is answered after a long one as before it.
    /// Handed over to the backtracking engine, it ran past its clock on this one, and so would every later check
    /// of a rule that had met one long value. Nor does the name spoil the long value's next turn: with one
    /// automaton for both, the name brought it to its cap and the long value ran 27 s from there.</para>
    /// </summary>
    [Fact]
    public void A_predicate_asked_again_after_its_clock_ran_out_is_stopped_by_it_again()
    {
        var node = new RegexPredicate(RegexTarget.Name, null, @"(\w{0,99}){10}x", negated: false);
        for (int ask = 1; ask <= 3; ask++)
        {
            var sw = Stopwatch.StartNew();
            var ex = Assert.Throws<TraceQLException>(() => node.Evaluate(Span(name: new string('a', 2_000))));
            _out.WriteLine($"ask {ask} stopped after {sw.ElapsedMilliseconds} ms");
            Assert.Contains("ran longer than 250 ms on one value", ex.Message);
            if (ask > 1) Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"ask {ask} ran {sw.Elapsed.TotalSeconds:F1} s");

            // Values shorter than the engine's stride between two looks at its clock: no pause can end them.
            Assert.Equal(false, node.Evaluate(Span(name: "OrderServiceGetByCustomerIdentifier")));
            Assert.Equal(true,  node.Evaluate(Span(name: "aax")));
        }
    }

    /// <summary>Statements of 1.5 to 12.6 KB, each ending in <paramref name="end"/>; the same on every run.</summary>
    private static string[] Statements(int count, string end)
    {
        string[] words = ["select ", "from ", "table_a ", "where ", "a.id ", "= ", "b.ref ", "and ", "join ", "x, ", "y, ", "limit 10 ", "id = 5 "];
        var all = new string[count];
        for (int i = 0; i < count; i++)
        {
            var random = new Random(i);
            var text   = new System.Text.StringBuilder();
            while (text.Length < 1_500 + i * 11_100 / count) text.Append(words[random.Next(words.Length)]);
            all[i] = text.Append(end).ToString();
        }
        return all;
    }

    /// <summary>
    /// The answer, asked up to five times: a pause of the machine can stretch one match past its 250 ms,
    /// and what a match built of the automaton is there for the next.
    /// </summary>
    private static bool? Asked(Func<bool?> answer)
    {
        for (int tries = 1; ; tries++)
        {
            try { return answer(); }
            catch (TraceQLException) when (tries < 5) { }
        }
    }

    /// <summary>
    /// A "NO" THE CLOCK CUT SHORT IS NOT AN ANSWER. Past its state cap .NET 10's linear-time engine,
    /// given a clock, stops a thousand characters on and says "no match" of a value it has not read:
    /// every statement here matches at its very end, and of a hundred the engine alone loses all but
    /// the first twenty or so — under <c>!~</c> it selects them instead. Asked of the node, and of the
    /// shared walk on an attribute. Reverted (<c>IsMatch</c> returning the engine's word): both fail.
    /// </summary>
    [Fact]
    public void A_match_past_the_engine_s_state_cap_is_found_at_the_end_of_a_long_value()
    {
        const string Pattern = ".*a.{0,100}zz.*";
        string[] statements = Statements(100, " a zz");

        var name = new RegexPredicate(RegexTarget.Name, null, Pattern, negated: false);
        int lost = statements.Count(s => Asked(() => name.Evaluate(Span(name: s))) != true);
        Assert.Equal(0, lost);
        Assert.True(name.AskedAgainForTest);

        var walk = new SpanPredicateEvaluator(TraceQLParser.Parse("{ .db.statement !~ \"" + Pattern + "\" }"));
        Assert.DoesNotContain(statements, s => Asked(() => walk.Evaluate(Blobbed(Span(attrs: new() { ["db.statement"] = s })))) != false);
    }

    /// <summary>
    /// EVERY CHARACTER IS READ, AND READ ONCE, in a value longer than the hundred thousand the engine
    /// reads between two looks at its clock: a word that lies across that place is found, and three
    /// digits there are not four. Asked of the node and of the shared walk on an attribute, under
    /// <c>=~</c> and <c>!~</c>. Reverted (the end anchored by <c>\z</c> alone): both answers are wrong.
    /// </summary>
    [Fact]
    public void A_value_longer_than_the_clock_s_stride_is_read_to_the_letter()
    {
        foreach (int at in new[] { 99_999, 100_000, 100_001, 200_000 })
        {
            string before = new('x', at - 2), after = new('y', 60);
            foreach (var (pattern, value, matches) in new[]
                     {
                         (".*TimeoutException.*", before + "TimeoutException" + after, true),
                         (@".*\d{4}.*",          before + "x123" + after,             false),
                         (@".*\d{3}.*",          before + "x123" + after,             true),
                         (".*[^x]",               before + "x",                        false),
                     })
            {
                string told = $"{pattern} at {at}";
                var node = new RegexPredicate(RegexTarget.Name, null, pattern, negated: false);
                Assert.Equal((told, matches), (told, Asked(() => node.Evaluate(Span(name: value)))!.Value));
                var walk = new SpanPredicateEvaluator(TraceQLParser.Parse("{ .db.statement !~ `" + pattern + "` }"));
                Assert.Equal((told, !matches), (told, Asked(() => walk.Evaluate(Blobbed(Span(attrs: new() { ["db.statement"] = value }))))!.Value));
            }
        }
    }

    /// <summary>
    /// THE LAST CHARACTER COUNTS when the automaton is at its state cap: of a value whose last one needs a
    /// state the automaton does not have, the answer was the one for the value without it — a "no" for one
    /// that ends as it must, and a "yes" for one that does not. The values are short: nothing here is asked
    /// of the second engine. Reverted (<c>\z</c> alone): 1183 of the 1700 wrong under the first pattern,
    /// 510 under the second.
    /// </summary>
    [Theory]
    [InlineData(".*a.{0,100}z",    true)]
    [InlineData(".*a.{0,100}[^z]", false)]
    public void Past_the_state_cap_the_last_character_of_a_value_is_read_too(string pattern, bool endsInZ)
    {
        var node = new RegexPredicate(RegexTarget.Name, null, pattern, negated: false);
        string[] statements = Statements(100, "");
        foreach (string s in statements) Asked(() => node.Evaluate(Span(name: s)));   // and the automaton is at its cap

        int wrong = 0;
        foreach (string s in statements[..20])
            for (int n = 110; n < 700; n += 7)
            {
                bool matches = endsInZ && s.LastIndexOf('a', n - 1) >= n - 101;       // a z, and an a at most a hundred before it
                if (Asked(() => node.Evaluate(Span(name: s[..n] + "z"))) != matches) wrong++;
            }
        Assert.Equal(0, wrong);
    }

    /// <summary>
    /// THE SECOND ASKING HAS THE FIRST'S CLOCK: the engine it is asked of backtracks, and
    /// <c>(a+)+b</c> over two thousand a's, which the linear one answers at once, would keep it for
    /// longer than anyone waits. The query ends with the words of any match past its 250 ms.
    /// </summary>
    [Fact]
    public void A_second_asking_past_the_clock_ends_the_query_with_words()
    {
        var node = new RegexPredicate(RegexTarget.Name, null, ".*a.{0,100}zz.*|(a+)+b", negated: false);
        foreach (string s in Statements(5, " a zz")) Asked(() => node.Evaluate(Span(name: s)));

        var ex = Assert.Throws<TraceQLException>(() => node.Evaluate(Span(name: new string('a', 2_000))));
        _out.WriteLine(ex.Message);
        Assert.True(node.AskedAgainForTest);
        Assert.Contains("ran longer than 250 ms on one value", ex.Message);
        Assert.Contains("2000 characters", ex.Message);
    }

    /// <summary>
    /// Asked once where one answer is enough: of an ordinary pattern, whose automaton stays far under
    /// the cap whatever it reads, and of a value the clock cuts nothing from — a thousand characters —
    /// whatever the pattern. A "no" asked twice on every long statement would double a scan's matching.
    /// </summary>
    [Fact]
    public void An_answer_the_clock_could_not_cut_is_asked_once()
    {
        string[] statements = Statements(200, "");
        foreach (string pattern in new[]
                 {
                     ".*checkout.*", ".*(timeout|refused|reset).*", "GET /api/.*", @".*\d{3}-\d{4}zz.*", ".*select.*from.*zz.*where.*",
                     @".*order by \w+ (asc|desc).*zz", "(select|insert|update|delete) .* (from|into) (orders|customers|products|invoices)[^x]*zz.*",
                 })
        {
            var node = new RegexPredicate(RegexTarget.Name, null, pattern, negated: false);
            Assert.DoesNotContain(statements, s => node.Evaluate(Span(name: s)) != false);
            Assert.False(node.AskedAgainForTest, $"{pattern} was asked again");
        }

        // An automaton of a few megabytes is far from the cap as well: what it allocates is not judged
        // by what an ordinary pattern's does. Counted, so that the case stays one of megabytes.
        var middling = new RegexPredicate(RegexTarget.Name, null, @".*select \w+.{0,30}zz.*", negated: false);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        foreach (string s in statements[..20]) Assert.Equal(false, Asked(() => middling.Evaluate(Span(name: s))));
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.InRange(allocated, 2 << 20, 7 << 20);
        Assert.False(middling.AskedAgainForTest, $"an automaton of {allocated:N0} bytes was taken for one at its cap");

        var capped = new RegexPredicate(RegexTarget.Name, null, ".*a.{0,100}zz.*", negated: false);
        foreach (string s in Statements(100, "")) Assert.Equal(false, Asked(() => capped.Evaluate(Span(name: s[..1_000]))));
        Assert.False(capped.AskedAgainForTest, "a value of a thousand characters was asked of twice");
    }

    /// <summary>
    /// NOTHING ALLOCATED PER MATCH once the automata are warm: a name, a short text attribute, a
    /// number formatted on the stack, a value past the stack's 256 characters (a pooled buffer), and
    /// the shared walk over all three — five thousand answers, read in the fewest of five windows
    /// (<see cref="AllocationWindows"/>).
    /// </summary>
    [Fact]
    public void A_match_allocates_nothing_once_warm()
    {
        var span = Blobbed(Span(attrs: new()
        {
            ["tenant"]           = "acme",
            ["http.status_code"] = 503L,
            ["db.statement"]     = "SELECT " + new string('x', 600) + " FROM orders",
        }));
        var name   = TraceQLParser.Parse("""{ name =~ ".*orders.*" }""");
        var tenant = TraceQLParser.Parse("""{ .tenant =~ "ac.*" }""");
        var code   = TraceQLParser.Parse("""{ .http.status_code =~ "5.." }""");
        var stmt   = TraceQLParser.Parse("""{ .db.statement !~ ".*INTO.*" }""");
        var walk   = new SpanPredicateEvaluator(TraceQLParser.Parse(
            """{ .tenant =~ "ac.*" && .http.status_code =~ "5.." && .db.statement !~ ".*INTO.*" }"""));

        void Answer1000()
        {
            for (int i = 0; i < 1_000; i++)
            {
                if (name.Evaluate(span) != true || tenant.Evaluate(span) != true || code.Evaluate(span) != true
                 || stmt.Evaluate(span) != true || walk.Evaluate(span) != true)
                    throw new InvalidOperationException("a match answered other than true");
            }
        }

        Answer1000();   // the automata build their states on the first values
        var read = AllocationWindows.Measure(below: 1_024, _ => Answer1000());
        _out.WriteLine($"5 000 answers: {read}");
        Assert.True(read.Fewest < 1_024, $"5 000 answers allocated {read}");
    }

    /// <summary>A store of one span, for the page that meets the clock.</summary>
    private sealed class OneSpan(SpanRecord span) : ITraceProvider
    {
        public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null,
            SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null,
            short? httpStatusCode = null, int limit = 200, IReadOnlyList<AttrHint>? attrHints = null,
            bool rootOnly = false, SpanScanFloor? scanFloor = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield return span;
        }
    }
}
