using System.Text;
using Ameto.Tracing.TraceQL;

namespace Ameto.Storage.Tests;

/// <summary>
/// STRINGS ARE READ AS TEMPO READS THEM (#214): by Go's rules, a backslash beginning an escape in quotes and
/// standing for itself in backticks. It used to stand for itself everywhere and to keep the character after
/// it from ending the string, so no query could spell a value with a quote in it, and a pattern copied from
/// Tempo, <c>"\\d+"</c>, asked for a backslash.
/// </summary>
public sealed class TraceQLStringTests
{
    /// <summary>The value the one string of <c>{ .a = … }</c> is read as.</summary>
    private static string Read(string literal) =>
        Assert.IsType<AttributePredicate>(TraceQLParser.Parse("{ .a = " + literal + " }")).Value.StringVal!;

    private static string Refusal(string literal) =>
        Assert.Throws<TraceQLException>(() => TraceQLParser.Parse("{ .a = " + literal + " }")).Message;

    /// <summary>
    /// Go's own table, <c>unquotetests</c> of <c>strconv/quote_test.go</c>, less what is no text
    /// (<c>"\xFF"</c>) and Go's character literals, which single quotes are not here.
    /// </summary>
    [Theory]
    [InlineData(@"""""",                        "")]
    [InlineData(@"""a""",                       "a")]
    [InlineData(@"""☺""",                       "☺")]
    [InlineData(@"""hello world""",             "hello world")]
    [InlineData(@"""\u1234""",                  "\u1234")]
    [InlineData(@"""\U00010111""",              "\U00010111")]
    [InlineData(@"""\U0001011111""",            "\U0001011111")]
    [InlineData(@"""\a\b\f\n\r\t\v\\\""""",     "\a\b\f\n\r\t\v\\\"")]
    [InlineData(@"""'""",                       "'")]
    [InlineData(@"'\''",                        "'")]
    [InlineData(@"'""'",                        "\"")]
    [InlineData("``",                           "")]
    [InlineData("`abc`",                        "abc")]
    [InlineData(@"`\xFF`",                      @"\xFF")]
    [InlineData(@"`\377`",                      @"\377")]
    [InlineData(@"`\`",                         @"\")]
    [InlineData("`\n`",                         "\n")]
    [InlineData("`\t`",                         "\t")]
    [InlineData("`a\rb`",                       "ab")]
    public void A_string_is_what_Go_reads(string literal, string value) => Assert.Equal(value, Read(literal));

    /// <summary>Go's <c>misquoted</c>, those that are one string and no more: each is refused here too.</summary>
    [Theory]
    [InlineData(@"""\9""")]
    [InlineData(@"""\19""")]
    [InlineData(@"""\129""")]
    [InlineData(@"'\9'")]
    [InlineData(@"""\x1!""")]
    [InlineData(@"""\U12345678""")]
    [InlineData(@"""\z""")]
    [InlineData(@"""\'""")]
    [InlineData(@"'\""'")]
    [InlineData("\"\n\"")]
    [InlineData("\"\\n\n\"")]
    [InlineData("'\n'")]
    [InlineData(@"""\udead""")]
    [InlineData(@"""\ud83d\ude4f""")]
    [InlineData(@"""\400""")]
    [InlineData(@"""\x""")]
    [InlineData(@"""\u12""")]
    public void What_Go_refuses_is_refused(string literal) => Assert.Contains("The string opened at position 7", Refusal(literal));

    /// <summary>Bytes are read together, as UTF-8, whichever way each is written; a byte below 128 is a character of its own.</summary>
    [Theory]
    [InlineData(@"""caf\xc3\xa9""",          "café")]
    [InlineData(@"""caf\303\251""",          "café")]
    [InlineData(@"""\xc3\251!""",            "é!")]
    [InlineData(@"""\xf0\x9f\x98\x80\x41""", "\U0001f600A")]
    [InlineData(@"""\x41\102C""",            "ABC")]
    [InlineData(@"'\x7f\x00'",               "\x7f\0")]
    public void Bytes_are_read_as_UTF8(string literal, string value) => Assert.Equal(value, Read(literal));

    /// <summary>The message says where: the string, and the escape in it.</summary>
    [Theory]
    [InlineData(@"""ab\d""",         @"has an unknown escape \d at position 10: a backslash is written \\, or the string in backticks")]
    [InlineData("\"ab\\\U0001f600\"", "has an unknown escape \\\U0001f600 at position 10")]
    [InlineData(@"""ab\x4""",        @"has an unreadable escape \x at position 10: \x takes two hexadecimal digits")]
    [InlineData(@"""ab\x41\12""",    @"has an unreadable escape \1 at position 14: a byte in octal takes three digits")]
    [InlineData(@"""ab\777""",       @"has an unreadable escape \7 at position 10: the last byte in octal is \377")]
    [InlineData(@"""ab\u00e""",      @"has an unreadable escape \u at position 10: \u takes 4 hexadecimal digits")]
    [InlineData(@"""ab\ud83d""",     "has no character at position 10: U+D83D is half of a surrogate pair")]
    [InlineData(@"""ab\U00110000""", "has no character at position 10: U+110000 is past U+10FFFF")]
    [InlineData(@"""ab\xc3é""",      @"has bytes at position 10 that are not UTF-8 text: \xc3")]
    [InlineData(@"""ab\xff\xfe""",   @"has bytes at position 10 that are not UTF-8 text: \xff\xfe")]
    [InlineData("\"ab\n\"",          "has a line break at position 10")]
    public void A_refusal_names_the_place(string literal, string words) => Assert.Contains(words, Refusal(literal));

    /// <summary>A query cut short inside a string, after a backslash too.</summary>
    [Theory]
    [InlineData(@"{ .a = ""ab")]
    [InlineData(@"{ .a = ""ab\")]
    [InlineData(@"{ .a = 'ab")]
    [InlineData(@"{ .a = `ab")]
    public void A_string_the_query_ends_in_is_not_closed(string query) =>
        Assert.Contains("The string opened at position 7 is not closed", Assert.Throws<TraceQLException>(() => TraceQLParser.Parse(query)).Message);

    /// <summary>In quotes an escaped quote does not end the string, and an escaped backslash does not escape the quote after it.</summary>
    [Fact]
    public void Where_a_string_ends()
    {
        var and = Assert.IsType<AndPredicate>(TraceQLParser.Parse(@"{ .a = ""x\""y\\"" && .b = `\` }"));
        Assert.Equal(@"x""y\", Assert.IsType<AttributePredicate>(and.Left).Value.StringVal);
        Assert.Equal(@"\",     Assert.IsType<AttributePredicate>(and.Right).Value.StringVal);
    }

    /// <summary>Patterns as Tempo's documentation and tests write them.</summary>
    [Theory]
    [InlineData(@"{ name =~ "".*\\.js"" }",     "app.js",    true)]
    [InlineData(@"{ name =~ "".*\\.js"" }",     "appxjs",    false)]
    [InlineData(@"{ name =~ `GET /\d+` }",      "GET /42",   true)]
    [InlineData(@"{ name =~ ""GET /\\d+"" }",   "GET /42",   true)]
    [InlineData(@"{ name =~ ""GET /\\d+"" }",   @"GET /\dd", false)]
    [InlineData(@"{ name =~ `.*\bpay\b.*` }",   "to pay it", true)]
    [InlineData(@"{ name =~ "".*\\bpay\\b.*"" }", "to pay it", true)]
    public void A_pattern_is_the_one_Tempo_reads(string query, string name, bool matches) =>
        Assert.Equal(matches, TraceQLParser.Parse(query).Evaluate(Named(name)));

    /// <summary><c>\b</c> in quotes is a backspace: as a pattern it would find nothing, without a word. Under <c>=</c> it is a value like any other.</summary>
    [Theory]
    [InlineData(@"{ name =~ "".*\bpay\b.*"" }")]
    [InlineData(@"{ name =~ ""\bpay\b"" }")]        // no other metacharacter: = would read it
    [InlineData(@"{ service !~ ""\bpay\b"" }")]
    [InlineData(@"{ .a !~ ""\bpay.*"" }")]
    public void A_backspace_in_a_pattern_is_refused(string query) =>
        Assert.Contains(@"a word boundary is written \\b, or \b with the string in backticks",
                        Assert.Throws<TraceQLException>(() => TraceQLParser.Parse(query)).Message);

    [Fact]
    public void A_backspace_in_a_value_is_one() => Assert.Equal("\bx", Read(@"""\bx"""));

    private static Ameto.Tracing.SpanRecord Named(string name) => new()
    {
        TraceId = new(0, 1), SpanId = new(1), Name = name, ServiceName = "shop", StartTimeUnixNano = 1, DurationNanos = 1,
    };

    // ── Text written before ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(@"{ name = ""GET /a"" && .b > 5 }",    @"{ name = ""GET /a"" && .b > 5 }")]      // nothing to change
    [InlineData(@"{ name =~ ""/\d+"" }",               "{ name =~ `/\\d+` }")]                   // a class of characters
    [InlineData(@"{ name =~ ""a\\.b"" || .c = 'd\e' }", "{ name =~ `a\\\\.b` || .c = `d\\e` }")]
    [InlineData(@"{ .a = ""say \""hi\"""" }",          "{ .a = `say \\\"hi\\\"` }")]             // it asked for the backslashes
    [InlineData("{ .a = \"two\nlines\" }",             "{ .a = `two\nlines` }")]
    [InlineData(@"{ .a = `\d+` }",                     @"{ .a = `\d+` }")]                       // already in backticks
    [InlineData(@"{ .a = ""C:\tmp\`x`"" }",            @"{ .a = ""C:\\tmp\\`x`"" }")]            // backticks cannot hold one
    [InlineData(@"{ .a = `x\`y` }",                    @"{ .a = ""x\\`y"" }")]
    [InlineData("{ .a = `x\ry` }",                     @"{ .a = ""x\ry"" }")]
    [InlineData("{ .a = \"b\"\r\n  && .c = 1 }",       "{ .a = \"b\"\r\n  && .c = 1 }")]         // a line break between strings is none in one
    [InlineData(@"{ .a = ""\d }",                      @"{ .a = ""\d }")]                        // refused then, so left
    [InlineData(@"{ .a = ""\d"" && .b = 'x",           @"{ .a = ""\d"" && .b = 'x")]
    [InlineData(@"{ kind = abc && name = ""C:\new"" }", @"{ kind = abc && name = `C:\new` }")] // taken then and refused now, for what is no string
    [InlineData(@"{ status > error && .a =~ ""\d"" }",  @"{ status > error && .a =~ `\d` }")]
    public void Text_written_before_asks_the_same(string before, string now) => Assert.Equal(now, TraceQLString.FromBeforeEscapes(before));

    [Fact]
    public void Text_with_nothing_to_change_is_the_same_instance()
    {
        foreach (string query in new[] { @"{ name = ""a"" }", @"{ .a = `\d+` }", "{ .a = \"b\"\n}" })
            Assert.Same(query, TraceQLString.FromBeforeEscapes(query));
    }

    /// <summary>
    /// Any strings at all: the rewritten text's are read now as the old one's were then, and nothing between
    /// them changes. And where every value is held by backticks, the release before reads the rewritten text
    /// so too, and it does not change again.
    /// </summary>
    [Fact]
    public void Any_text_written_before_is_read_as_it_was()
    {
        var random = new Random(214);
        string[] parts = ["a", "\\", "\\\\", "\\\"", "\\'", "\\`", "\\d", "\\n", "\\x41", "\\u00e9", "\\101", "\"", "'", "`", "\n", "\r", "é", "\U0001f600", " ", "{", ".*"];
        int rewritten = 0, kept = 0;
        for (int round = 0; round < 20_000; round++)
        {
            var before = new StringBuilder("{ ");
            int count = random.Next(1, 4);
            for (int i = 0; i < count; i++)
            {
                char quote = "\"'`"[random.Next(3)];
                before.Append(i == 0 ? ".k = " : " && .k = ").Append(quote);
                for (int n = random.Next(6); n > 0; n--) before.Append(parts[random.Next(parts.Length)]);
                before.Append(quote);
            }
            string text = before.Append(" }").ToString();

            if (Parts(text, ReadThen) is not { } then) { Assert.Same(text, TraceQLString.FromBeforeEscapes(text)); continue; }

            string now = TraceQLString.FromBeforeEscapes(text);
            string told = $"round {round}: {text} became {now}";
            Assert.True(then.SequenceEqual(Parts(now, ReadNow)!), told);
            if (ReferenceEquals(now, text)) kept++;
            else rewritten++;
            if (then.TrueForAll(p => !p.IsString || !p.Text.AsSpan().ContainsAny('`', '\r')))
            {
                Assert.True(then.SequenceEqual(Parts(now, ReadThen)!), told);
                Assert.Same(now, TraceQLString.FromBeforeEscapes(now));
            }
        }
        Assert.True(rewritten > 2_000 && kept > 2_000, $"{rewritten} rewritten, {kept} kept");
    }

    private delegate string? StringReader(string text, ref int pos);

    /// <summary>A query's strings, as <paramref name="read"/> reads them, and what is between them; null when one is not closed.</summary>
    private static List<(bool IsString, string Text)>? Parts(string text, StringReader read)
    {
        var parts = new List<(bool, string)>();
        for (int pos = 0; pos < text.Length;)
        {
            int open = text.AsSpan(pos).IndexOfAny('"', '\'', '`');
            parts.Add((false, open < 0 ? text[pos..] : text.Substring(pos, open)));
            if (open < 0) break;
            pos += open;
            if (read(text, ref pos) is not { } value) return null;
            parts.Add((true, value));
        }
        return parts;
    }

    private static string? ReadNow(string text, ref int pos) => TraceQLString.Read(text, ref pos);

    /// <summary>A string as the release before read it: to the next quote like its first that no backslash stands before, as written.</summary>
    private static string? ReadThen(string text, ref int pos)
    {
        var whole = System.Text.RegularExpressions.Regex.Match(text[pos..], @"\A([""'`])((?:\\.|(?!\1)[^\\])*)\1", System.Text.RegularExpressions.RegexOptions.Singleline);
        if (!whole.Success) return null;
        pos += whole.Length;
        return whole.Groups[2].Value;
    }

    /// <summary>The literal of a text. The client writes the same ones: <c>tqlString</c>, traceql.spec.ts.</summary>
    [Theory]
    [InlineData("plain",              @"""plain""")]
    [InlineData("",                   @"""""")]
    [InlineData("say \"hi\"",         @"""say \""hi\""""")]
    [InlineData("it's `x`",           @"""it's `x`""")]
    [InlineData("C:\\new",            @"""C:\\new""")]
    [InlineData("a\\",                @"""a\\""")]
    [InlineData("a\\\"b",             @"""a\\\""b""")]
    [InlineData("one\r\n\ttwo",       @"""one\r\n\ttwo""")]
    [InlineData("\0\u0007\u001f\u007f", @"""\x00\x07\x1f\x7f""")]
    [InlineData("café 😀",            @"""café 😀""")]
    public void The_literal_of_a_text(string text, string literal)
    {
        Assert.Equal(literal, TraceQLString.Quote(text));
        Assert.Equal(text, Read(literal));
    }

    /// <summary>Any text has a literal, and it is read back as that text.</summary>
    [Fact]
    public void Any_text_can_be_quoted()
    {
        var random = new Random(2140);
        for (int round = 0; round < 5_000; round++)
        {
            var text = new StringBuilder();
            for (int n = random.Next(12); n > 0; n--)
                text.Append(random.Next(3) switch { 0 => (char)random.Next(0x80), 1 => "\"\\'`"[random.Next(4)], _ => (char)random.Next(0xA0, 0xD800) });
            Assert.Equal(text.ToString(), Read(TraceQLString.Quote(text.ToString())));
        }
    }

    // ── The order of names ──────────────────────────────────────────────────────

    /// <summary>
    /// A name and a service have the order an attribute has, blind to case: <c>&lt;</c> and <c>&gt;</c> matched no
    /// span. Asked of the node and of the shared walk.
    /// </summary>
    [Theory]
    [InlineData("<",  true,  false, false)]
    [InlineData("<=", true,  true,  false)]
    [InlineData(">",  false, false, true)]
    [InlineData(">=", false, true,  true)]
    [InlineData("=",  false, true,  false)]
    [InlineData("!=", true,  false, true)]
    public void Names_are_ordered_as_attributes_are(string op, bool below, bool same, bool above)
    {
        foreach (string field in new[] { "name", "service", ".k" })
        {
            var query = TraceQLParser.Parse($"{{ {field} {op} \"Pay\" }}");
            var walk  = new SpanPredicateEvaluator(query);
            foreach (var (text, matches) in new[] { ("CART", below), ("pa", below), ("pay", same), ("PAY", same), ("pay2", above), ("ship", above) })
            {
                var span = new Ameto.Tracing.SpanRecord
                {
                    TraceId = new(0, 1), SpanId = new(1), StartTimeUnixNano = 1, DurationNanos = 1, Name = text, ServiceName = text,
                    Attributes = new Dictionary<string, object?> { ["k"] = text },
                };
                Assert.Equal((field, text, matches), (field, text, query.Evaluate(span)));
                Assert.Equal((field, text, matches), (field, text, walk.Evaluate(span)));
            }
        }
    }

    // ── Kinds and statuses ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("{ kind = abc }",        "'abc' is not a span's kind: it is server, client, producer, consumer, internal or unspecified")]
    [InlineData("{ span.kind != \"\" }", "'' is not a span's kind")]
    [InlineData("{ kind = 2 }",          "'2' is not a span's kind")]
    [InlineData("{ kind > server }",     "A span's kind has no order: compare it with = or !=")]
    [InlineData("{ status >= error }",   "A span's status has no order: compare it with = or !=")]
    public void A_kind_that_is_none_and_an_order_there_is_none_of_are_refused(string query, string words) =>
        Assert.Contains(words, Assert.Throws<TraceQLException>(() => TraceQLParser.Parse(query)).Message);

    [Theory]
    [InlineData("server")] [InlineData("Client")] [InlineData("producer")] [InlineData("consumer")] [InlineData("INTERNAL")] [InlineData("unspecified")]
    public void Every_kind_has_its_word(string word) =>
        Assert.Equal(Enum.Parse<Ameto.Tracing.SpanKind>(word, ignoreCase: true),
                     Assert.IsType<KindPredicate>(TraceQLParser.Parse($"{{ kind = {word} }}")).Kind);
}
