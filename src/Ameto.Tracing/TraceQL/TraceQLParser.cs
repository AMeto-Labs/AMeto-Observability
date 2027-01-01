namespace Ameto.Tracing.TraceQL;

/// <summary>
/// Recursive-descent parser for TraceQL span-set filter expressions.
///
/// <para>Grammar:</para>
/// <code>
///   query      ::= '{' expr? '}'
///   expr       ::= or_expr
///   or_expr    ::= and_expr ( '||' and_expr )*
///   and_expr   ::= unary    ( '&&' unary    )*
///   unary      ::= '!' unary | primary
///   primary    ::= '(' expr ')' | attr_pred | intrinsic_pred
///   attr_pred  ::= ATTR op scalar        -- .key op value; .http.status_code, .http.response.status_code: the span's own field
///   intrinsic  ::= IDENT op scalar       -- duration/status/service/name/kind/nestedSetParent, statusMessage/event:name/event.key; any other word, an attribute
///   op         ::= '=' | '!=' | '<' | '<=' | '>' | '>=' | '=~' | '!~'
///   scalar     ::= STRING | NUMBER | DURATION | IDENT
/// </code>
/// <para><c>=~</c> and <c>!~</c> take a regular expression (<see cref="RegexPredicate"/>) when the
/// value is a quoted string with a metacharacter in it, and mean <c>=</c> and <c>!=</c> otherwise —
/// see <c>IsPattern</c>. <c>nestedSetParent</c> is the root test (<see cref="RootSpanPredicate"/>), and the text of a
/// span's status and its events are asked by <see cref="SpanMorePredicate"/>.</para>
/// </summary>
public static class TraceQLParser
{
    /// <summary>
    /// The longest query text this parser will look at.
    ///
    /// <para>A ceiling on the LEXER, which the depth counter below cannot bound: tokenising is
    /// iterative and safe at any length, but it materialises one <c>Token</c> — a kind, a string
    /// and a double — per symbol, so a 30 MB <c>POST /api/traces/query</c> body is hundreds of
    /// megabytes of token list before the parser is handed anything to refuse. On the 512 MB box
    /// this branch exists to keep alive that is the whole machine.</para>
    ///
    /// <para>8 KB is far past any real filter — the longest one in this repo's tests is under
    /// 200 characters — and it is roughly what Kestrel's default 8192-byte request line already
    /// imposes on the <c>?ql=</c> form. This makes the POST form obey the same bound rather than
    /// inheriting a 30 MB one.</para>
    /// </summary>
    public const int MaxQueryChars = 8 * 1024;

    /// <exception cref="TraceQLException">On syntax error.</exception>
    public static SpanPredicate Parse(string query)
    {
        if (query.Length > MaxQueryChars)
            throw new TraceQLException(
                $"Query is {query.Length} characters; the limit is {MaxQueryChars}");

        var tokens = TraceQLLexer.Tokenize(query.AsSpan());
        var p = new ParserState(tokens);
        p.Expect(TokenKind.LBrace);

        if (p.Peek().Kind == TokenKind.RBrace)
        {
            p.Consume();
            return TruePredicate.Instance;
        }

        var pred = p.ParseExpr();
        p.Expect(TokenKind.RBrace);
        return pred;
    }

    /// <summary>
    /// The names of what a span has besides its attributes, in any case: <c>statusMessage</c>, <c>event:name</c>, and <c>event.</c> with the
    /// key of an event's attribute behind it, whose case is its own. <c>event.name</c> is the event's name as well, as <c>span.name</c> is the
    /// span's.
    /// </summary>
    /// <param name="key">The key of the attribute; for the others what a filter calls them.</param>
    /// <returns>False for any other word.</returns>
    /// <exception cref="TraceQLException">It names something of an event that cannot be asked for.</exception>
    internal static bool TryReadMoreField(string word, out SpanMoreField field, out string key)
    {
        string lower = word.ToLowerInvariant();
        (field, key) = lower switch
        {
            "statusmessage"              => (SpanMoreField.StatusText, "statusMessage"),
            "event:name" or "event.name" => (SpanMoreField.EventName, "event:name"),
            _ when lower.StartsWith("event.", StringComparison.Ordinal) => (SpanMoreField.EventAttribute, word["event.".Length..]),
            _ when lower.StartsWith("event:", StringComparison.Ordinal) => throw new TraceQLException(
                $"'{word}' cannot be asked of an event: event:name is its name, and an attribute of it is written with a dot, as in event.exception.type"),
            _                            => (default, string.Empty),
        };
        return key.Length > 0;
    }

    // ── Internal parser state ──────────────────────────────────────────────────

    private sealed class ParserState
    {
        /// <summary>
        /// How deeply the grammar may nest before the query is refused.
        ///
        /// <para>THIS IS NOT A TASTE LIMIT, IT IS THE ONLY THING BETWEEN A QUERY STRING AND THE
        /// PROCESS. <c>StackOverflowException</c> cannot be caught in .NET: the runtime kills the
        /// whole process, taking every other in-flight request, the ingest pipeline and every
        /// unwritten WAL buffer with it. Measured against the parent commit: <c>{((((…))))}</c>
        /// survives 1500 levels and dies at 1700 — <b>a 3406-character query</b>, which fits
        /// comfortably inside Kestrel's default 8192-byte request line, so one
        /// <c>GET /api/traces/query/stream?ql=</c> from a browser address bar was enough. The
        /// <c>!</c> form needs ~20 000 characters and so is only reachable through the POST body,
        /// which this bounds too.</para>
        ///
        /// <para>64 against a real query's 2 or 3. Anything deeper is not a filter somebody wrote;
        /// and the refusal is a <see cref="TraceQLException"/>, which both entry points already
        /// turn into a 400 (or a <c>query-error</c> frame on the stream), so a mistake here costs a
        /// message and not a connection.</para>
        /// </summary>
        private const int MaxDepth = 64;

        private readonly List<Token> _tokens;
        private int _pos;
        private int _depth;

        public ParserState(List<Token> tokens) => _tokens = tokens;

        public Token Peek() => _pos < _tokens.Count ? _tokens[_pos] : new Token(TokenKind.Eof, "");

        public Token Consume()
        {
            var t = Peek();
            _pos++;
            return t;
        }

        public Token Expect(TokenKind kind)
        {
            var t = Peek();
            if (t.Kind != kind)
                throw new TraceQLException($"Expected {kind} but got {t.Kind}('{t.Text}') at position {_pos}");
            return Consume();
        }

        // expr = or_expr
        public SpanPredicate ParseExpr() => ParseOr();

        // or_expr = and_expr ( '||' and_expr )*
        private SpanPredicate ParseOr()
        {
            var left = ParseAnd();
            while (Peek().Kind == TokenKind.Or)
            {
                Consume();
                left = new OrPredicate(left, ParseAnd());
            }
            return left;
        }

        // and_expr = unary ( '&&' unary )*
        private SpanPredicate ParseAnd()
        {
            var left = ParseUnary();
            while (Peek().Kind == TokenKind.And)
            {
                Consume();
                left = new AndPredicate(left, ParseUnary());
            }
            return left;
        }

        // unary = '!' unary | primary
        //
        // THE ONE CHOKE POINT, which is why the counter lives here and nowhere else. Every
        // recursive edge in this grammar passes through this method exactly once per level of
        // nesting: '!' recurses straight back into it, and '(' goes ParsePrimary → ParseExpr →
        // ParseOr → ParseAnd → here. A counter in each recursive method would be three places to
        // keep in step; this is one, and a rule added later inherits the bound as long as it
        // reaches its operand through unary — which every operand in this grammar does.
        //
        // The decrement is in a `finally` because SIBLINGS ARE NOT NESTING. `{(a=1) && (b=2) &&
        // …}` opens and closes one level at a time; without the restore a flat query of 65 terms
        // would be refused as if it were 65 deep, which is a working query rejected in the name of
        // a crash it cannot cause.
        private SpanPredicate ParseUnary()
        {
            if (++_depth > MaxDepth)
                throw new TraceQLException(
                    $"Query nests more than {MaxDepth} levels deep at position {_pos}");
            try
            {
                if (Peek().Kind == TokenKind.Not)
                {
                    Consume();
                    return new NotPredicate(ParseUnary());
                }
                return ParsePrimary();
            }
            finally { _depth--; }
        }

        // primary = '(' expr ')' | attr_pred | intrinsic_pred
        private SpanPredicate ParsePrimary()
        {
            var t = Peek();

            if (t.Kind == TokenKind.LParen)
            {
                Consume();
                var inner = ParseExpr();
                Expect(TokenKind.RParen);
                return inner;
            }

            if (t.Kind == TokenKind.Attr)
            {
                Consume();
                string key        = t.Text;
                var (op, negated) = ParseOp();
                var val           = ParseScalar();
                if (negated is not null) RefuseBackspace(val);
                return negated is { } neg && IsPattern(val)
                    ? new RegexPredicate(RegexTarget.Attribute, key, val.StringVal!, neg)
                    : BuildAttrPredicate(key, op, val);
            }

            if (t.Kind == TokenKind.Ident)
            {
                Consume();
                var (op, negated) = ParseOp();
                string literal    = Peek().Text;
                var val           = ParseScalar();
                return BuildIntrinsicPredicate(t.Text, op, negated, val, literal);
            }

            throw new TraceQLException($"Unexpected token {t.Kind}('{t.Text}')");
        }

        /// <summary>
        /// The comparison, and whether it was written as a regular expression: <c>Regex</c> is null
        /// for the six operators, false for <c>=~</c> and true for <c>!~</c>. <c>=~</c> and <c>!~</c>
        /// come with the operator they mean when the value is no pattern — <c>=</c> and <c>!=</c>;
        /// see <see cref="IsPattern"/>.
        /// </summary>
        private (TraceQLOp Op, bool? Regex) ParseOp()
        {
            return Consume().Kind switch
            {
                TokenKind.Eq       => (TraceQLOp.Eq,  null),
                TokenKind.Neq      => (TraceQLOp.Neq, null),
                TokenKind.Lt       => (TraceQLOp.Lt,  null),
                TokenKind.Lte      => (TraceQLOp.Lte, null),
                TokenKind.Gt       => (TraceQLOp.Gt,  null),
                TokenKind.Gte      => (TraceQLOp.Gte, null),
                TokenKind.RegexEq  => (TraceQLOp.Eq,  false),
                TokenKind.RegexNeq => (TraceQLOp.Neq, true),
                var k => throw new TraceQLException($"Expected comparison operator, got {k}"),
            };
        }

        /// <summary>
        /// Whether a value compared by <c>=~</c> or <c>!~</c> is a regular expression: a QUOTED string
        /// with at least one character a regular expression gives a meaning to.
        ///
        /// <para>ANY OTHER VALUE IS COMPARED AS <c>=</c> AND <c>!=</c> COMPARE IT — a string without
        /// one, a bare word (<c>status =~ error</c>), a number, a duration, <c>nil</c>. That is what
        /// <c>=~</c> meant before it was a regular expression, and for such a value it is the same
        /// question: a pattern with no metacharacter, anchored, matches only itself. Built as
        /// equality, it keeps everything <c>=</c> has — the case folding (a regular expression folds a
        /// few letters differently: see <see cref="RegexPredicate"/>), the service hint, the alerts'
        /// road by statistics for <c>service =~ "checkout"</c> — so a query written with <c>=~</c>
        /// before this release answers as it did unless its string holds one of these characters.</para>
        /// </summary>
        private static bool IsPattern(in TraceQLValue v) =>
            !v.IsNumber && !v.IsIdent && v.StringVal is { } s && s.AsSpan().ContainsAny(RegexMetacharacters);

        /// <summary>
        /// <c>\b</c> IN QUOTES IS A BACKSPACE, not a word boundary: <c>=~ ".*\bpay\b.*"</c> would ask for a
        /// name with two backspaces in it and find nothing, without a word. Every other escape of a regular
        /// expression — <c>\d</c>, <c>\w</c>, <c>\.</c> — is no escape of a string, and refused by the lexer.
        /// </summary>
        private static void RefuseBackspace(in TraceQLValue v)
        {
            if (!v.IsNumber && !v.IsIdent && v.StringVal is { } s && s.Contains('\b'))
                throw new TraceQLException(
                    @"The value of =~ and !~ has a backspace in it, which is what \b spells in quotes: "
                  + @"a word boundary is written \\b, or \b with the string in backticks");
        }

        /// <summary>The characters a regular expression reads as more than themselves — whitespace and <c>#</c> only under <c>(?x)</c>, which needs a <c>(</c>.</summary>
        private static readonly System.Buffers.SearchValues<char> RegexMetacharacters =
            System.Buffers.SearchValues.Create(@"\.*+?|()[]{}^$");

        private TraceQLValue ParseScalar()
        {
            var t = Consume();
            return t.Kind switch
            {
                TokenKind.String   => TraceQLValue.FromString(t.Text),
                TokenKind.Number   => TraceQLValue.FromNumber(t.Number),
                TokenKind.Duration => TraceQLValue.FromDuration(t.Number),
                TokenKind.Ident    => TraceQLValue.FromIdent(t.Text),
                _ => throw new TraceQLException($"Expected scalar value, got {t.Kind}('{t.Text}')"),
            };
        }

        // ── Predicate builders ──────────────────────────────────────────────────

        private static SpanPredicate BuildAttrPredicate(string key, TraceQLOp op, TraceQLValue val)
        {
            if (TryBuildPresence(key, op, val) is { } presence) return presence;

            // Optimise: if key is a promoted field, use the fast predicate
            if (key is "http.status_code" or "http.response.status_code" && val.IsNumber)
                return new HttpStatusCodePredicate(op, (short)val.Number);

            return new AttributePredicate(key, op, val);
        }

        /// <summary>
        /// Builds the presence test for <c>= nil</c> / <c>!= nil</c>, or null when the value is not
        /// the bare word <c>nil</c>.
        ///
        /// <para>THE ONLY WAY LEFT TO ASK ABOUT ABSENCE, and that is a consequence of three-valued
        /// logic rather than a convenience. Once an absent attribute answers "unknown" to every
        /// comparison, no comparison can find one — so without this spelling "which spans are
        /// missing a tenant id" has no answer at all.</para>
        ///
        /// <para>Ordering operators are refused rather than quietly accepted: <c>&lt; nil</c> has no
        /// meaning, and letting it through as a string comparison against the text "nil" is the
        /// kind of silent wrong answer this whole area has been paying for.</para>
        /// </summary>
        private static SpanPredicate? TryBuildPresence(string key, TraceQLOp op, TraceQLValue val)
        {
            if (PresenceAsked(key, op, val) is not { } present) return null;

            // The promoted field is its own storage, so presence has to be read from the same place
            // HttpStatusCodePredicate reads absence — see HttpStatusPresencePredicate.
            return key is "http.status_code" or "http.response.status_code"
                ? new HttpStatusPresencePredicate(present)
                : new AttributePresencePredicate(key, present);
        }

        /// <summary>Whether <paramref name="key"/> is to be there, for <c>!= nil</c>, or not, for <c>= nil</c>; null when the value is not nil.</summary>
        private static bool? PresenceAsked(string key, TraceQLOp op, TraceQLValue val)
        {
            if (!val.IsIdent || !string.Equals(val.StringVal, "nil", StringComparison.OrdinalIgnoreCase))
                return null;

            if (op is not (TraceQLOp.Eq or TraceQLOp.Neq))
                throw new TraceQLException(
                    $"nil supports only = and != (got {op}); ask '{key} = nil' for absent or "
                  + $"'{key} != nil' for present");

            return op == TraceQLOp.Neq;
        }

        /// <param name="literal">The value as it was written: what a duration is read from, and what a refusal quotes.</param>
        private static SpanPredicate BuildIntrinsicPredicate(
            string name, TraceQLOp op, bool? negated, TraceQLValue val, string literal)
        {
            string lower = name.ToLowerInvariant();

            if (lower == "nestedsetparent") return BuildRootPredicate(op, negated, val);

            if (negated is not null) RefuseBackspace(val);
            if (TryReadMoreField(name, out var field, out string key))
                return new SpanMorePredicate(field, negated is { } not && IsPattern(val) ? new RegexPredicate(RegexTarget.Attribute, key, val.StringVal!, not)
                                                  : PresenceAsked(name, op, val) is { } present ? new AttributePresencePredicate(key, present)
                                                  : new AttributePredicate(key, op, val));
            if (negated is { } neg && IsPattern(val))
            {
                return lower switch
                {
                    "service" or "service.name" => new RegexPredicate(RegexTarget.Service, null, val.StringVal!, neg),
                    "name" or "span.name"       => new RegexPredicate(RegexTarget.Name,    null, val.StringVal!, neg),
                    "duration" or "status" or "kind" or "span.kind" => throw new TraceQLException(
                        $"'{lower}' is not text, so a regular expression cannot compare it: =~ and !~ take a "
                      + "name, a service or an attribute"),
                    // An unknown intrinsic is an attribute, as it is for = below.
                    _ => new RegexPredicate(RegexTarget.Attribute, name, val.StringVal!, neg),
                };
            }

            // NIL AGAINST AN INTRINSIC IS REFUSED, because every intrinsic is on every span and so
            // the question has no content. Refused rather than ignored: falling through would build
            // a ServicePredicate comparing the service name to the TEXT "nil", which matches almost
            // nothing and says so to nobody — the same silent-wrong-answer shape this whole area
            // has been paying for.
            if (val.IsIdent
                && string.Equals(val.StringVal, "nil", StringComparison.OrdinalIgnoreCase)
                && lower is "duration" or "status" or "service" or "service.name"
                         or "name" or "span.name" or "kind" or "span.kind")
                throw new TraceQLException(
                    $"'{lower}' is present on every span, so comparing it to nil asks nothing; "
                  + "nil tests the presence of an attribute, as in '.tenant = nil'");

            switch (lower)
            {
                case "duration":
                    if (!val.IsNumber)
                        throw new TraceQLException("duration requires a number or duration literal");
                    return BuildDurationPredicate(op, literal);

                case "status":
                    return new StatusPredicate(EqualityOf(lower, op), ParseStatus(literal));

                case "service" or "service.name":
                    return new ServicePredicate(op, val.StringVal ?? val.Number.ToString());

                case "name" or "span.name":
                    return new NamePredicate(op, val.StringVal ?? val.Number.ToString());

                case "kind" or "span.kind":
                    return new KindPredicate(EqualityOf("kind", op), ParseKind(literal));

                default:
                    // Treat unknown intrinsic as attribute lookup — including `foo = nil`, which
                    // has to mean the same thing here as `.foo = nil` does above.
                    return TryBuildPresence(name, op, val) ?? new AttributePredicate(name, op, val);
            }
        }

        /// <summary>
        /// The span's own duration against a literal, or a bare number of nanoseconds, read exactly
        /// (#209). A span lasts a whole number of nanoseconds, so a literal with a part of one is
        /// rounded by its operator, the way that keeps the condition the one asked: <c>&gt;=</c> and
        /// <c>&lt;</c> take the next whole one up, <c>&gt;</c> and <c>&lt;=</c> the one below.
        /// <c>=</c> is both of its ends, at least 2 ns and at most 1 for <c>1.5ns</c>, which no span is,
        /// and <c>!=</c> either of the other two, which every span is — the plain answer to what was
        /// asked, and no reason to refuse it.
        ///
        /// <para>A NEGATIVE DURATION IS REFUSED, not compared: no span lasts -1ms, so
        /// <c>duration &gt; -1ms</c> would select everything and <c>duration &lt; -1ms</c> nothing, each
        /// without a word. Only for this intrinsic: an attribute can hold a negative duration
        /// (<c>.clock.skew &lt; -5ms</c>). So is one past the longest a span can last, which used to
        /// be cut to it.</para>
        /// </summary>
        private static SpanPredicate BuildDurationPredicate(TraceQLOp op, string literal)
        {
            switch (DurationLiteral.Read(literal, out long atLeast, out long atMost))
            {
                case DurationBound.Reading.Negative:
                    throw new TraceQLException($"A span's duration cannot be negative, and {literal} is");
                case DurationBound.Reading.TooLarge:
                    throw new TraceQLException(
                        $"{literal} is above {long.MaxValue} ns, the longest a span's duration can be");
                case DurationBound.Reading.NotANumber:   // the lexer read one: there is no such literal
                    throw new TraceQLException($"'{literal}' is not a duration");
            }

            if (atLeast == atMost) return new DurationPredicate(op, atLeast);
            return op switch
            {
                TraceQLOp.Gte or TraceQLOp.Lt => new DurationPredicate(op, atLeast),
                TraceQLOp.Gt or TraceQLOp.Lte => new DurationPredicate(op, atMost),
                TraceQLOp.Eq => new AndPredicate(new DurationPredicate(TraceQLOp.Gte, atLeast), new DurationPredicate(TraceQLOp.Lte, atMost)),
                _            => new OrPredicate(new DurationPredicate(TraceQLOp.Lt, atLeast), new DurationPredicate(TraceQLOp.Gt, atMost)),
            };
        }

        /// <summary>
        /// <c>nestedSetParent</c>, read as Grafana's Traces Drilldown writes it: the root test. Only
        /// the comparisons that say one thing are taken — <c>&lt; 0</c>, <c>= -1</c>, <c>&lt;= -1</c>
        /// for a root span; <c>&gt;= 0</c>, <c>&gt; -1</c>, <c>!= -1</c> for any other.
        ///
        /// <para>EVERY OTHER FORM IS REFUSED — <c>&gt; 3</c>, <c>= nil</c>, a string, a duration, a
        /// regular expression: this store keeps no nested-set numbering to answer them with. The bare
        /// word used to be an attribute's name, so <c>{ nestedSetParent &lt; 0 }</c> asked for an
        /// attribute no span carries and answered nothing, without a word. <c>.nestedSetParent</c>,
        /// with its dot, is still an attribute.</para>
        /// </summary>
        private static RootSpanPredicate BuildRootPredicate(TraceQLOp op, bool? negated, TraceQLValue val)
        {
            if (negated is null && val.IsNumber && !val.IsDuration)
            {
                bool? root = (op, val.Number) switch
                {
                    (TraceQLOp.Lt,  0) or (TraceQLOp.Eq, -1) or (TraceQLOp.Lte, -1) => true,
                    (TraceQLOp.Gte, 0) or (TraceQLOp.Gt, -1) or (TraceQLOp.Neq, -1) => false,
                    _ => null,
                };
                if (root is { } r) return new RootSpanPredicate(r);
            }
            throw new TraceQLException(
                "nestedSetParent is read only as the root test: 'nestedSetParent < 0' is a root span, "
              + "'nestedSetParent >= 0' any other");
        }

        /// <summary>
        /// The status a word names, in any case; any other text is refused (#216). It used to be read
        /// as <c>unset</c>, so <c>{ status = eror }</c> answered with every span whose status was never
        /// set — most of a store — and nothing said that it was not the question.
        /// </summary>
        private static SpanStatusCode ParseStatus(string s) => s.ToLowerInvariant() switch
        {
            "error" or "err" => SpanStatusCode.Error,
            "ok"             => SpanStatusCode.Ok,
            "unset"          => SpanStatusCode.Unset,
            _                => throw new TraceQLException($"'{s}' is not a status: a span's status is error, ok or unset"),
        };

        /// <summary>The kind a word names, in any case; any other text is refused, as for a status: it was read as <c>unspecified</c>.</summary>
        private static SpanKind ParseKind(string s) => s.ToLowerInvariant() switch
        {
            "server"      => SpanKind.Server,
            "client"      => SpanKind.Client,
            "producer"    => SpanKind.Producer,
            "consumer"    => SpanKind.Consumer,
            "internal"    => SpanKind.Internal,
            "unspecified" => SpanKind.Unspecified,
            _             => throw new TraceQLException(
                $"'{s}' is not a span's kind: it is server, client, producer, consumer, internal or unspecified"),
        };

        /// <summary>
        /// The operator of a status or a kind, which are words with no order: only <c>=</c> and <c>!=</c>, as in
        /// Tempo. <c>{ status &gt; error }</c> matched no span, and did not say that it could not.
        /// </summary>
        private static TraceQLOp EqualityOf(string field, TraceQLOp op) => op is TraceQLOp.Eq or TraceQLOp.Neq
            ? op
            : throw new TraceQLException($"A span's {field} has no order: compare it with = or !=");
    }
}

public sealed class TraceQLException(string message) : Exception(message);
