using Ameto.Core;

namespace Ameto.Query.Filtering;

/// <summary>
/// Recursive-descent parser for Seq Filter Expressions.
///
/// Grammar (simplified, operator precedence low→high):
///
///   expr     := or_expr
///   or_expr  := and_expr  ('or'  and_expr)*
///   and_expr := not_expr  ('and' not_expr)*
///   not_expr := 'not' not_expr  |  atom
///   atom     := '(' expr ')'
///             | func_call
///             | comparison
///             | property 'not'? 'in' '[' value_list ']'
///             | property 'not'? 'like' string
///   func_call := ('has' | 'isDefined' | 'startsWith' | 'contains' | 'endsWith'
///                | 'ci_startsWith' | 'ci_contains' | 'ci_endsWith') '(' property ',' value ')'
///             | ('has' | 'isDefined') '(' property ')'
///             | scalar_compare
///   scalar_compare := ('length' | 'toJson' | 'fromJson' | 'toLower' | 'toUpper' | 'toNumber') '(' property ')' op value
///                  | 'substring' '(' property ',' number (',' number)? ')' op value
///                  | ('indexOf' | 'lastIndexOf') '(' property ',' string ')' op value
///                  | 'replace' '(' property ',' string ',' string ')' op value
///                  | 'concat' '(' value (',' value)+ ')' op value
///                  | 'typeOf' '(' property ')' op value
///                  | 'elementAt' '(' property ',' value ')' op value
///                  | ('keys' | 'values') '(' property ')' op value
///                  | 'round' '(' property ',' number ')' op value
///                  | 'now' '(' ')' op value
///                  | 'dateTime' '(' property ')' op value
///                  | 'toIsoString' '(' property (',' number)? ')' op value
///                  | 'datePart' '(' property ',' string (',' number)? ')' op value
///                  | 'timeOfDay' '(' property ',' number ')' op value
///                  | 'timeSpan' '(' property ')' op value
///                  | 'totalMilliseconds' '(' property ')' op value
///                  | 'toTimeString' '(' property ')' op value
///                  | 'toHexString' '(' property ')' op value
///                  | 'bucket' '(' property ',' number ')' op value
///                  | 'offsetIn' '(' string ',' property ')' op value
///                  | 'arrived' '(' property ')' op value
///                  | 'coalesce' '(' value (',' value)+ ')' op value
///   comparison := value  op  value
///   value    := property | string | number | 'true' | 'false' | 'null'
///   property := (ident | bracket_seg) ('.' ident | bracket_seg)*
///   bracket_seg := '[' (string | number | '%') ']'     -- '%': any element of the list, only in the property a condition tests
///   op       := '=' | '!=' | '<>' | '<' | '<=' | '>' | '>='
///
/// The parser reads the WHOLE expression or refuses it. Every diagnostic is a
/// <see cref="FormatException"/>, which both stream endpoints turn into a 400 carrying the
/// message — so a filter that cannot be read says why, instead of being silently truncated
/// to the part that happened to parse and answering a different question.
///
/// Internally property paths are stored as their segments joined by
/// <see cref="PropertyPath.Separator"/> (U+0001), so segments may contain
/// arbitrary characters including '.' and '-' when written with the bracket
/// form, e.g. <c>Headers['Api-Request-MerchantId']</c>.
/// </summary>
public sealed class FilterParser
{
    /// <summary>
    /// How deep a filter may nest. Every parenthesised group and every <c>not</c> is one level;
    /// the level after this one is refused with a <see cref="FormatException"/>.
    ///
    /// <para>The parser descends by recursion, a level at a time, and a filter is text from
    /// outside: the search box, a saved filter, an alert rule. Without a limit the text decides
    /// how much stack is used, and a stack overflow cannot be caught — it ends the process.
    /// Measured before this limit existed, on Windows, where a thread's stack is 1.5 MB:
    /// 187 nested parentheses parsed in a Debug build and 188 ended the process. A Release
    /// server went 270 deep when the filter was the first it parsed and 580 once the JIT had
    /// optimised the parser. They need not even be closed, so that is a filter of two to six
    /// hundred characters, from anyone who may search, where a request line holds eight
    /// thousand.</para>
    ///
    /// <para>A filter written by hand nests a handful deep. One grown by CLICKING nests once per
    /// click: the events page adds a condition as <c>(current filter) and X</c>, so the hundredth
    /// "exclude these" is a hundred parentheses. 100 leaves room for that, and is what a
    /// request line holds of such clicks when each excludes a message template of ordinary
    /// length. What it costs is small: since <see cref="ParseAtom"/> was split from
    /// <see cref="ParsePredicate"/> a level takes some 500 bytes of stack rather than several
    /// kilobytes, so the deepest filter allowed uses about 50 KB of it, and that no longer
    /// grows with the number of functions the language has.</para>
    ///
    /// <para>The limit bounds what RECURSES here. A long <c>a and b and c …</c> is read by a
    /// loop and is not nesting; what keeps such a chain from being walked one stack frame per
    /// clause afterwards is <see cref="ChainBalancer"/>.</para>
    /// </summary>
    public const int MaxNestingDepth = 100;

    private readonly List<Token> _tokens;
    private int _pos;

    /// <summary>Groups and <c>not</c>s currently open around the cursor.</summary>
    private int _depth;

    /// <summary>
    /// Set when the nesting limit refused the filter. <see cref="Parse"/> reads it so that this
    /// one refusal is never mistaken for prose and handed to the free-text fallback.
    /// </summary>
    private bool _nestingRefused;

    /// <summary>What the filter is asked of. Of spans alone, a field only an event has is refused (<see cref="SpanFields.WhyNot"/>).</summary>
    private QuerySource _source = QuerySource.Events;

    /// <summary>Such a field was refused, which is not for the free-text fallback either.</summary>
    private bool _fieldRefused;

    private FilterParser(List<Token> tokens) => _tokens = tokens;

    public static FilterNode Parse(string? filter) => Parse(filter, subqueries: false);

    /// <summary>
    /// <see cref="Parse(string?)"/> for a condition inside a query, which is no query itself and is not
    /// looked at as one. A filter is, by reading its aggregates with their conditions: did each of those
    /// look again, they would nest as deep as the text is long.
    /// </summary>
    internal static FilterNode ParseCondition(string condition, QuerySource source = QuerySource.Events) =>
        Parse(condition, subqueries: false, isCondition: true, source);

    /// <param name="isStatement">The filter is the <c>where</c> of a whole query, where what looks like a subquery is one.</param>
    private static FilterNode Parse(
        string? filter, bool subqueries, bool isCondition = false, QuerySource source = QuerySource.Events, bool isStatement = false)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return new MatchAllNode();

        var tokens = new Lexer(filter).Tokenise();

        // `from events where …` is the filter after it. What only a whole query can say is refused
        // here, before anything can be read as words.
        bool isQuery = !isCondition && AggregationParser.TakeSourceOffFilter(tokens, filter);

        // THIS BOX IS ALSO THE SEARCH BOX. The documented contract is that anything which is
        // not an expression is free text, and people lean on it: they paste
        // `GET /api/orders/123`, a stack frame, a Windows path, and they type phrases like
        // `user not found`. So the refusals below apply only where somebody was demonstrably
        // writing an expression — where the input contains a comparison, a set or pattern
        // test, or a bracket. Without one of those, whatever the parser could not use becomes
        // search terms, exactly as before.
        bool structural = StructuralTokenPresent(tokens, filter!);
        var  words      = tokens;
        bool holdsSubquery = HoldsSubquery(tokens);
        structural |= isStatement && holdsSubquery;
        if (structural || isQuery || holdsSubquery) tokens = AggregationParser.ReadNullTests(tokens);
        // After `from events where` such a test is one, so a mistake beside it is named and not searched for.
        structural |= isQuery && !ReferenceEquals(tokens, words);

        var parser = new FilterParser(tokens) { _subqueries = subqueries, _source = source };
        try
        {
            var root   = parser.ParseExpr();
            if (parser.PeekKind() == TokenKind.Eof)
                return root;

            // THE WHOLE FILTER, or none of it. ParseOr stops at the first token it cannot use
            // and Parse used to return whatever it had built, so everything past that point
            // vanished without a word: `@l = 'Error' and` searched for errors, `Region = 'x'
            // Country = 'y'` applied only the first clause, and a typo after a valid prefix
            // silently WIDENED the result set.
            if (!structural && !parser._subqueryRead)
                return AllTermsAsFreeText(words);

            var t = parser.Peek();
            throw new FormatException(
                $"Unexpected '{Describe(t)}' at pos {t.Pos} — the filter was already complete here. " +
                "Join clauses with 'and' / 'or'.");
        }
        catch (FormatException) when (!structural && !parser._nestingRefused && !parser._subqueryRead && !parser._fieldRefused)
        {
            // Prose that happens to trip a grammar rule — a trailing `not`, a word the lexer
            // knows as a keyword. Still just words.
            //
            // The nesting limit is the one refusal that does not come here, structural or not.
            // Parentheses alone are not "structural" (a stack frame is full of them), so a
            // filter the parser had followed a hundred groups down would otherwise come back
            // as a text search for its own parentheses, with no word about why.
            //
            // It is a refusal of what the parser DESCENDED into, not of parentheses as such:
            // `timeout ((((…` stops at "unknown function 'timeout'" before any group opens,
            // is prose by the rule above, and is searched for as it always was.
            return AllTermsAsFreeText(words);
        }
    }


    /// <summary>
    /// Was somebody demonstrably writing an EXPRESSION? This decides one thing only: whether an
    /// input the parser cannot read to the end is refused, or falls back to a text search. A
    /// filter that parses cleanly is honoured either way, which is what lets this be strict.
    ///
    /// <para>Three signals, each narrowed by what people paste:</para>
    /// <list type="bullet">
    /// <item>A comparison operator <b>with whitespace on both sides</b>. Bare punctuation is not
    /// enough — a pasted URL carries <c>?status=active</c>, a logfmt line carries
    /// <c>retries=3</c>, a stack frame carries <c>List&lt;String&gt;</c>, and refusing those
    /// would break the search box for exactly the text people most often paste into it.
    /// <c>Elapsed&gt;5</c> is unaffected: it parses, so it never reaches this question.</item>
    /// <item>A <c>[</c> <b>immediately after <c>in</c></b> — the shape of a set test, where a
    /// missing pair of quotes is worth naming. A bracket on its own is just JSON:
    /// <c>{"tags":["eu"]}</c>.</item>
    /// <item>A <c>(</c> after a function name the language knows. <c>regexMatch(</c> cannot be an
    /// accident; a bare parenthesis is what a stack frame is full of.</item>
    /// </list>
    /// <c>and</c>, <c>or</c>, <c>not</c>, <c>in</c> and <c>like</c> never count on their own —
    /// they are ordinary English inside the phrases people search for.
    /// </summary>
    private static bool StructuralTokenPresent(List<Token> tokens, string source)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            switch (t.Kind)
            {
                case TokenKind.Eq or TokenKind.Ne or TokenKind.Lt or TokenKind.Le
                  or TokenKind.Gt or TokenKind.Ge:
                    if (SpacedInSource(source, t)) return true;
                    break;

                case TokenKind.LBracket:
                    if (i > 0 && tokens[i - 1].Kind == TokenKind.In) return true;
                    break;

                default:
                    if (IsFunctionKeyword(t.Kind) && i + 1 < tokens.Count
                        && tokens[i + 1].Kind == TokenKind.LParen)
                        return true;
                    break;
            }
        }
        return false;
    }

    private static bool HoldsSubquery(List<Token> tokens)
    {
        for (int i = 0; i + 2 < tokens.Count; i++)
            if (tokens[i].Kind == TokenKind.In && tokens[i + 1].Kind == TokenKind.LParen
                && tokens[i + 2].Kind == TokenKind.Ident && tokens[i + 2].Raw.Equals("select", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// True when the operator has whitespace on both sides in the ORIGINAL text — the difference
    /// between <c>@l = 'Error'</c> and the <c>=</c> inside a pasted query string.
    /// </summary>
    private static bool SpacedInSource(string source, Token t)
    {
        int start = t.Pos;
        int end   = start + Math.Max(t.Raw.Length, 1);
        if (start <= 0 || !char.IsWhiteSpace(source[start - 1])) return false;

        // End of input counts as the space after it: an operator with nothing following is a
        // half-written comparison, never prose — `where Level =` has to keep being refused.
        return end >= source.Length || char.IsWhiteSpace(source[end]);
    }

    /// <summary>One of the named functions — i.e. every keyword kind that is not a connective,
    /// a set/pattern test, a literal, an operator or punctuation.</summary>
    private static bool IsFunctionKeyword(TokenKind k) => k is not (
        TokenKind.Ident or TokenKind.String or TokenKind.Number
        or TokenKind.True or TokenKind.False or TokenKind.Null
        or TokenKind.And or TokenKind.Or or TokenKind.Not or TokenKind.In or TokenKind.Like
        or TokenKind.Eq or TokenKind.Ne or TokenKind.Lt or TokenKind.Le or TokenKind.Gt or TokenKind.Ge
        or TokenKind.LParen or TokenKind.RParen or TokenKind.LBracket or TokenKind.RBracket
        or TokenKind.Comma or TokenKind.Dot or TokenKind.AnyElement or TokenKind.Eof);

    /// <summary>
    /// Every token as a search term, keywords included — reached only when the input holds
    /// nothing structural, so <c>not</c> here is the word, not the operator.
    /// </summary>
    private static FilterNode AllTermsAsFreeText(List<Token> tokens)
    {
        var terms = new List<string>(tokens.Count);
        foreach (var t in tokens)
            // The % of [%] is a token for the grammar only: as words it is still the punctuation the lexer skips.
            if (t.Kind is not (TokenKind.Eof or TokenKind.AnyElement) && t.Raw.Length > 0)
                terms.Add(t.Raw);

        return terms.Count == 0 ? new MatchAllNode() : new FreeTextNode(terms.ToArray());
    }

    /// <summary>A token as the person who typed it would recognise it.</summary>
    private static string Describe(Token t) => t.Kind switch
    {
        TokenKind.Eof    => "end of filter",
        TokenKind.String => $"'{t.Raw}'",
        _                => t.Raw.Length > 0 ? t.Raw : t.Kind.ToString(),
    };

    // ── Grammar rules ─────────────────────────────────────────────────────────

    private FilterNode ParseExpr() => ParseOr();

    private FilterNode ParseOr()
    {
        var left = ParseAnd();
        while (PeekKind() == TokenKind.Or)
        {
            Consume(TokenKind.Or);
            var right = ParseAnd();
            left = new OrNode(left, right);
        }
        return left;
    }

    private FilterNode ParseAnd()
    {
        var left = ParseNot();
        while (PeekKind() == TokenKind.And)
        {
            Consume(TokenKind.And);
            var right = ParseNot();
            left = new AndNode(left, right);
        }
        return left;
    }

    private FilterNode ParseNot()
    {
        if (PeekKind() == TokenKind.Not)
        {
            EnterLevel(Peek());
            Consume(TokenKind.Not);
            var operand = ParseNot();
            _depth--;
            return new NotNode(operand);
        }
        return ParseAtom();
    }

    /// <summary>
    /// A parenthesised group, or one predicate.
    ///
    /// <para>The group is where the grammar re-enters itself from the top (the other recursion,
    /// <c>not</c>, is <see cref="ParseNot"/> calling itself), and it is kept apart from
    /// <see cref="ParsePredicate"/> on purpose. Every frame of this method sits on the stack once
    /// per open parenthesis; while the group lived at the top of the method that reads the
    /// predicates — forty-odd functions, each with its own locals — one level of nesting cost
    /// 7.9 KB of stack in a Debug build, and in a Release one 5.5 KB until the JIT had
    /// optimised the method and about 2.5 KB after.</para>
    /// </summary>
    private FilterNode ParseAtom()
    {
        var t = Peek();
        if (t.Kind != TokenKind.LParen)
            return ParsePredicate();

        // Grouped: ( expr )
        EnterLevel(t);
        Consume(TokenKind.LParen);
        var inner = ParseExpr();
        Consume(TokenKind.RParen);
        _depth--;
        return inner;
    }

    /// <summary>
    /// One more level of nesting — a group or a <c>not</c> — opening at <paramref name="at"/>,
    /// or the refusal once there are more than <see cref="MaxNestingDepth"/>.
    /// The matching <c>_depth--</c> sits after the level's last token; a parse that throws
    /// never reaches it, and never needs to: nothing here backtracks.
    /// </summary>
    private void EnterLevel(Token at)
    {
        if (++_depth <= MaxNestingDepth) return;

        _nestingRefused = true;
        throw new FormatException(
            $"The filter nests more than {MaxNestingDepth} levels deep at pos {at.Pos} — " +
            "each '(' and each 'not' is a level. Simplify the grouping.");
    }

    /// <summary>
    /// One predicate: a function call, a comparison, a set or pattern test, a bare level, or a
    /// run of free text. Never re-enters the expression grammar — a function's arguments are
    /// properties and literals — so however large this method grows, it is on the stack once.
    /// Never inlined, by its size alone; the attribute says that it must not be, because
    /// folded back into <see cref="ParseAtom"/> its locals are on the stack once per level again.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private FilterNode ParsePredicate()
    {
        var t    = Peek();
        int head = _pos;

        // Function calls: has(), isDefined(), startsWith(), contains(), ci_*
        if (t.Kind is TokenKind.Has or TokenKind.IsDefined)
        {
            var kind = t.Kind;
            _pos++;
            Consume(TokenKind.LParen);
            // has(fromJson(Body).field)  — existence check inside JSON
            var fjHas = TryParseFromJsonSource();
            if (fjHas is { } fh)
            {
                Consume(TokenKind.RParen);
                return fh.path.Length > 0
                    ? new FromJsonPathHasNode(fh.prop, fh.path)
                    : new HasNode(fh.prop);
            }
            string prop = ReadTestedProperty();
            Consume(TokenKind.RParen);
            return kind == TokenKind.Has ? new HasNode(prop) : new IsDefinedNode(prop);
        }

        if (t.Kind is TokenKind.StartsWith or TokenKind.CiStartsWith)
        {
            bool ci = t.Kind == TokenKind.CiStartsWith;
            _pos++;
            Consume(TokenKind.LParen);
            var fjSw = TryParseFromJsonSource();
            if (fjSw is { } fj1 && fj1.path.Length > 0)
            {
                Consume(TokenKind.Comma);
                string pfx = ConsumeString();
                Consume(TokenKind.RParen);
                return new FromJsonPathStringPredicateNode(fj1.prop, fj1.path, pfx, ci, FromJsonPathPredicateKind.StartsWith);
            }
            string prop   = fjSw is { } fj1b ? fj1b.prop : ReadTestedProperty();
            Consume(TokenKind.Comma);
            string prefix = ConsumeString();
            Consume(TokenKind.RParen);
            return new StartsWithNode(prop, prefix, ci);
        }

        if (t.Kind is TokenKind.Contains or TokenKind.CiContains)
        {
            bool ci = t.Kind == TokenKind.CiContains;
            _pos++;
            Consume(TokenKind.LParen);
            var fjCt = TryParseFromJsonSource();
            if (fjCt is { } fj2 && fj2.path.Length > 0)
            {
                Consume(TokenKind.Comma);
                string txt = ConsumeString();
                Consume(TokenKind.RParen);
                return new FromJsonPathStringPredicateNode(fj2.prop, fj2.path, txt, ci, FromJsonPathPredicateKind.Contains);
            }
            string prop = fjCt is { } fj2b ? fj2b.prop : ReadTestedProperty();
            Consume(TokenKind.Comma);
            string text = ConsumeString();
            Consume(TokenKind.RParen);
            return new ContainsNode(prop, text, ci);
        }

        if (t.Kind is TokenKind.EndsWith or TokenKind.CiEndsWith)
        {
            bool ci = t.Kind == TokenKind.CiEndsWith;
            _pos++;
            Consume(TokenKind.LParen);
            var fjEw = TryParseFromJsonSource();
            if (fjEw is { } fj3 && fj3.path.Length > 0)
            {
                Consume(TokenKind.Comma);
                string sfx = ConsumeString();
                Consume(TokenKind.RParen);
                return new FromJsonPathStringPredicateNode(fj3.prop, fj3.path, sfx, ci, FromJsonPathPredicateKind.EndsWith);
            }
            string prop   = fjEw is { } fj3b ? fj3b.prop : ReadTestedProperty();
            Consume(TokenKind.Comma);
            string suffix = ConsumeString();
            Consume(TokenKind.RParen);
            return new EndsWithNode(prop, suffix, ci);
        }

        if (t.Kind is TokenKind.Length or TokenKind.ToJson or TokenKind.FromJson)
        {
            var fn = t.Kind;
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.RParen);

            // fromJson(Prop).field.sub = value  — path navigation into parsed JSON
            if (fn == TokenKind.FromJson && (PeekKind() is TokenKind.Dot or TokenKind.LBracket))
            {
                var jsonPath = ReadJsonPath();

                // like operator
                if (PeekKind() == TokenKind.Like)
                {
                    Consume(TokenKind.Like);
                    return new FromJsonPathLikeNode(prop, jsonPath, ConsumeString());
                }

                // in operator
                if (PeekKind() == TokenKind.In)
                {
                    Consume(TokenKind.In);
                    Consume(TokenKind.LBracket);
                    return new FromJsonPathInNode(prop, jsonPath, ReadValueList());
                }

                if (!TryConsumeOp(out var pathOp))
                    throw new FormatException($"Expected comparison operator after fromJson().<path> at pos {Peek().Pos}");
                object? pathRhs = ParseValue(out _);
                return new FromJsonPathCompareNode(prop, jsonPath, pathOp, pathRhs);
            }

            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after {fn}() at pos {Peek().Pos}");

            object? rhs = ParseValue(out _);
            return fn switch
            {
                TokenKind.Length   => new LengthCompareNode(prop, cmpOp, rhs),
                TokenKind.ToJson   => new ToJsonCompareNode(prop, cmpOp, rhs),
                TokenKind.FromJson => new FromJsonCompareNode(prop, cmpOp, rhs),
                _                  => new MatchAllNode(),
            };
        }

        if (t.Kind is TokenKind.ToLower or TokenKind.ToUpper or TokenKind.ToNumber)
        {
            var fn = t.Kind;
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.RParen);

            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after {fn}() at pos {Peek().Pos}");

            object? rhs = ParseValue(out _);
            return fn switch
            {
                TokenKind.ToLower  => new ToLowerCompareNode(prop, cmpOp, rhs),
                TokenKind.ToUpper  => new ToUpperCompareNode(prop, cmpOp, rhs),
                TokenKind.ToNumber => new ToNumberCompareNode(prop, cmpOp, rhs),
                _                  => new MatchAllNode(),
            };
        }

        if (t.Kind == TokenKind.Substring)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.Comma);
            int start = ConsumeInt();
            int? length = null;
            if (PeekKind() == TokenKind.Comma)
            {
                Consume(TokenKind.Comma);
                length = ConsumeInt();
            }
            Consume(TokenKind.RParen);

            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after substring() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new SubstringCompareNode(prop, start, length, cmpOp, rhs);
        }

        if (t.Kind is TokenKind.IndexOf or TokenKind.LastIndexOf)
        {
            bool isLast = t.Kind == TokenKind.LastIndexOf;
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.Comma);
            string needle = ConsumeString();
            Consume(TokenKind.RParen);

            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after {(isLast ? "lastIndexOf" : "indexOf")}() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new IndexOfCompareNode(prop, needle, isLast, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.Replace)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.Comma);
            int    findPos = Peek().Pos;
            string find    = ConsumeString();
            if (find.Length == 0)
                throw new FormatException($"Expected the text to replace in replace() at pos {findPos}, not an empty string");
            Consume(TokenKind.Comma);
            string repl = ConsumeString();
            Consume(TokenKind.RParen);

            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after replace() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new ReplaceCompareNode(prop, find, repl, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.Concat)
        {
            _pos++;
            Consume(TokenKind.LParen);
            var args = new List<ConcatArgNode>();
            while (true)
            {
                object? argVal = ParseValue(out string? argProp);
                if (argProp is not null) args.Add(new ConcatPropertyArgNode(argProp));
                else args.Add(new ConcatLiteralArgNode(argVal));

                if (PeekKind() == TokenKind.Comma)
                {
                    Consume(TokenKind.Comma);
                    continue;
                }
                break;
            }
            Consume(TokenKind.RParen);

            if (args.Count < 2)
                throw new FormatException("concat() requires at least 2 arguments");
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after concat() at pos {Peek().Pos}");

            object? rhs = ParseValue(out _);
            return new ConcatCompareNode(args, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.TypeOf)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after typeOf() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new TypeOfCompareNode(prop, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.ElementAt)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.Comma);
            object? idx = ParseValue(out string? idxProp);
            if (idxProp is not null) idx = idxProp;
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after elementAt() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new ElementAtCompareNode(prop, idx, cmpOp, rhs);
        }

        if (t.Kind is TokenKind.Keys or TokenKind.Values)
        {
            bool keys = t.Kind == TokenKind.Keys;
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after {(keys ? "keys" : "values")}() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return keys
                ? new KeysCompareNode(prop, cmpOp, rhs)
                : new ValuesCompareNode(prop, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.Round)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.Comma);
            int placesPos = Peek().Pos;
            int places    = ConsumeInt();
            if (places is < 0 or > 15)   // the decimal places a double has, and Math.Round takes
                throw new FormatException($"Expected 0 to 15 decimal places in round() at pos {placesPos}, not {places}");
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after round() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new RoundCompareNode(prop, places, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.Now)
        {
            _pos++;
            Consume(TokenKind.LParen);
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after now() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new NowCompareNode(cmpOp, rhs);
        }

        if (t.Kind == TokenKind.DateTime)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after dateTime() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new DateTimeCompareNode(prop, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.ToIsoString)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            int? offset = null;
            if (PeekKind() == TokenKind.Comma)
            {
                Consume(TokenKind.Comma);
                offset = ConsumeOffsetHours("toIsoString");
            }
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after toIsoString() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new ToIsoStringCompareNode(prop, offset, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.DatePart)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.Comma);
            int    partPos = Peek().Pos;
            string part    = ConsumeString();
            // In any case, as the evaluator read it per event before: 'Hour' is the hour. Another part matched nothing, so
            // `not (datePart(p, 'foo') = 1)` held of every event.
            DatePart kind = part.ToLowerInvariant() switch
            {
                "year"    => DatePart.Year,
                "month"   => DatePart.Month,
                "day"     => DatePart.Day,
                "hour"    => DatePart.Hour,
                "minute"  => DatePart.Minute,
                "second"  => DatePart.Second,
                "weekday" => DatePart.Weekday,
                _ => throw new FormatException(
                    $"Expected year, month, day, hour, minute, second or weekday in datePart() at pos {partPos}, not '{part}'"),
            };
            int? offset = null;
            if (PeekKind() == TokenKind.Comma)
            {
                Consume(TokenKind.Comma);
                offset = ConsumeOffsetHours("datePart");
            }
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after datePart() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new DatePartCompareNode(prop, part, kind, offset, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.TimeOfDay)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.Comma);
            int offset = ConsumeOffsetHours("timeOfDay");
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after timeOfDay() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new TimeOfDayCompareNode(prop, offset, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.TimeSpan)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after timeSpan() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new TimeSpanCompareNode(prop, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.TotalMilliseconds)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after totalMilliseconds() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new TotalMillisecondsCompareNode(prop, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.ToTimeString)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after toTimeString() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new ToTimeStringCompareNode(prop, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.ToHexString)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after toHexString() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new ToHexStringCompareNode(prop, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.Bucket)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.Comma);
            double err = ConsumeDouble();
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after bucket() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new BucketCompareNode(prop, err, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.OffsetIn)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string tz = ConsumeString();
            Consume(TokenKind.Comma);
            string instantProp = ReadProperty();
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after offsetIn() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new OffsetInCompareNode(tz, instantProp, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.Arrived)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after arrived() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new ArrivedCompareNode(prop, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.FromXml)
        {
            var (prop, xpath) = ReadXmlSource();
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after fromXml() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new FromXmlCompareNode(prop, xpath, cmpOp, rhs);
        }

        if (t.Kind is TokenKind.FromBase64 or TokenKind.ToBase64)
        {
            var fn = t.Kind;
            _pos++;
            Consume(TokenKind.LParen);
            string prop = ReadProperty();
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after {fn}() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return fn == TokenKind.FromBase64
                ? new FromBase64CompareNode(prop, cmpOp, rhs)
                : new ToBase64CompareNode(prop, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.RegexMatch)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop    = ReadTestedProperty();
            Consume(TokenKind.Comma);
            string pattern = ConsumeRegexOrString(out bool ignoreCase);
            Consume(TokenKind.RParen);
            return new RegexMatchNode(prop, pattern, ignoreCase);
        }

        if (t.Kind == TokenKind.RegexExtract)
        {
            _pos++;
            Consume(TokenKind.LParen);
            string prop    = ReadProperty();
            Consume(TokenKind.Comma);
            string pattern = ConsumeRegexOrString(out bool ignoreCase);
            int group = 1;
            if (PeekKind() == TokenKind.Comma)
            {
                Consume(TokenKind.Comma);
                group = ConsumeInt();
            }
            Consume(TokenKind.RParen);
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after regexExtract() at pos {Peek().Pos}");
            object? rhs = ParseValue(out _);
            return new RegexExtractCompareNode(prop, pattern, group, ignoreCase, cmpOp, rhs);
        }

        if (t.Kind == TokenKind.Coalesce)
        {
            _pos++;
            Consume(TokenKind.LParen);
            var args = new List<CoalesceArgNode>();
            while (true)
            {
                object? argVal = ParseValue(out string? argProp);
                if (argProp is not null) args.Add(new CoalescePropertyArgNode(argProp));
                else args.Add(new CoalesceLiteralArgNode(argVal));

                if (PeekKind() == TokenKind.Comma)
                {
                    Consume(TokenKind.Comma);
                    continue;
                }
                break;
            }
            Consume(TokenKind.RParen);

            if (args.Count < 2)
                throw new FormatException("coalesce() requires at least 2 arguments");
            if (!TryConsumeOp(out var cmpOp))
                throw new FormatException($"Expected comparison operator after coalesce() at pos {Peek().Pos}");

            object? rhs = ParseValue(out _);
            return new CoalesceCompareNode(args, cmpOp, rhs);
        }

        // `@Properties` with no name after it and no condition is a word, as any name is.
        if (t.Kind == TokenKind.Ident && PropertyPath.IsPropertiesWord(t.Raw)
            && PeekKind(1) is TokenKind.Eof or TokenKind.And or TokenKind.Or or TokenKind.RParen
                           or TokenKind.Ident or TokenKind.Number or TokenKind.String)
        {
            _pos++;
            var run = new List<string>(2) { t.Raw };
            CollectFreeTextRun(run);
            return new FreeTextNode(run.ToArray());
        }

        // Comparison or 'in' expression
        // Parse the left-hand value first. Its [%] is any element when a condition follows (in, like, a comparison);
        // a path with one and nothing after it is refused below.
        object? lhv   = ParseValue(out string? lhProp, anyElement: true);
        int     lhAny = _anyElementAt;
        bool    named = t.Kind == TokenKind.Ident && StartsWithPropertiesWord(t.Raw);

        // `not in` / `not like`: the infix negation. Only 'not (X in [...])' existed, and the
        // form everyone reaches for first fell through to the free-text branch — `@l not in
        // ['Debug']` searched the message text for "@l" and threw the list away.
        // A 'not' in this position can only be one of those two: a leading 'not' is consumed
        // by ParseNot before an atom is ever reached, so reaching here means the value is
        // already read and the negation belongs to what follows it.
        bool negated = false;
        if (PeekKind() == TokenKind.Not)
        {
            Consume(TokenKind.Not);
            negated = true;
            if (PeekKind() is not (TokenKind.In or TokenKind.Like))
                throw new FormatException($"Expected 'in' or 'like' after 'not' at pos {Peek().Pos}.");
        }

        // Check for 'in'
        if (PeekKind() == TokenKind.In)
        {
            Consume(TokenKind.In);
            if (AtSubquery())
            {
                if (lhProp is null)
                    throw new FormatException(
                        $"'in' needs a property on its left at pos {t.Pos}, not {Describe(t)}.");
                if (lhAny >= 0)
                    throw new FormatException(
                        $"Expected a property without [%] on the left of 'in (select …)' at pos {lhAny}.");
                var subquery = ReadSubquery(lhProp);
                return negated ? new NotNode(subquery) : subquery;
            }
            Consume(TokenKind.LBracket);
            var items = ReadValueList();
            // Was `lhProp ?? "@l"`. A literal on the left is a mistake, not a request to
            // filter on the level: `'Error' in ['a','b']` silently became `@l in ['a','b']`.
            if (lhProp is null)
                throw new FormatException(
                    $"'in' needs a property on its left at pos {t.Pos}, not {Describe(t)}.");
            var inNode = new InNode(lhProp, items);
            return negated ? new NotNode(inNode) : inNode;
        }

        // 'like'
        if (PeekKind() == TokenKind.Like)
        {
            Consume(TokenKind.Like);
            string pattern = ConsumeString();
            // Was `lhProp ?? string.Empty` — a pattern matched against a property with no
            // name, which resolves to nothing on every event.
            if (lhProp is null)
                throw new FormatException(
                    $"'like' needs a property on its left at pos {t.Pos}, not {Describe(t)}.");
            var likeNode = new LikeNode(lhProp, pattern);
            return negated ? new NotNode(likeNode) : likeNode;
        }

        // An identifier the lexer did not recognise as a function, applied like one. It used
        // to become a free-text search for the function's OWN NAME with the arguments thrown
        // away: `sum(Elapsed) > 5` searched the text for "sum".
        if (lhProp is not null && PeekKind() == TokenKind.LParen)
            throw new FormatException(
                $"Unknown function '{lhProp.Replace(ClefFields.PropertyPathSeparator, '.')}' at pos {t.Pos}.");

        // Comparison operator
        if (TryConsumeOp(out var op))
        {
            // A [%] on the right is the tested property when the left is a literal (`5 = items[%].id` is
            // `items[%].id = 5`); against another property it is refused: the condition tests the left one.
            object? rhv = ParseValue(out string? rhProp, anyElement: true);
            if (lhProp is not null && _anyElementAt >= 0)
                throw new FormatException(
                    $"Expected a property without [%] on the right of the comparison at pos {_anyElementAt}: [%] is any " +
                    "element of the property the condition tests, on the left");

            // Property on the left. If the right side is also a property, keep its NAME —
            // dropping it turned `Region = Fallback` into `Region = null`, an is-absent test
            // wearing the syntax of a comparison: it could never match two equal properties
            // and it matched every event carrying neither. `Region = urgent` (quotes
            // forgotten) is the same shape, and reading it as "compare with the property
            // named urgent" is at least the thing the grammar says.
            if (lhProp is not null)
                return rhProp is not null
                    ? new CompareNode(lhProp, op, null, rhProp)
                    : new CompareNode(lhProp, op, rhv);

            // Literal on the left: the property is the RIGHT operand, so swap the operands
            // and flip the operator. The right-hand property name used to be discarded, which
            // built CompareNode(<the literal's text>, op, null) — a predicate whose "property"
            // was the literal, resolving to null against every event. `'x' = @x` then compared
            // null to null and matched EVERY event in the scan, while the hint went out under
            // that same nonsense name and dropped every indexed segment. One predicate, the
            // opposite error in each tier.
            if (rhProp is not null)
                return new CompareNode(rhProp, FlipOp(op), lhv);

            // Two literals — there is no property to filter on, so there is no question here
            // to answer. It used to be kept on the theory that it was "simply false", which is
            // only true of '='; Compare() answers `op is Ne` when an operand resolves to
            // nothing, so `'a' != 'b'` and `'Error' <> 'Debug'` matched EVERY event in the
            // window. A filter cannot be allowed to mean "everything" by accident.
            throw new FormatException(
                $"Comparison at pos {t.Pos} has a value on both sides and no property to test. " +
                "Did you mean to leave one of them unquoted?");
        }

        // `items[%].id` with no condition after it: no word to search for, and no question about the elements asked.
        if (lhAny >= 0)
            throw new FormatException(
                $"Expected a condition after the property with [%] at pos {Peek().Pos}, as in items[%].id = 5");

        // `@Properties.Error` alone is the word it was typed as, and never the level: it names a property. One in brackets
        // is no word at all.
        if (named && _pos != head + 1)
            throw new FormatException(
                $"Expected a condition after the property at pos {Peek().Pos}, as in {PropertyPath.PropertiesWord}['1'].Id = 5");

        // Bare level keyword: Error, Fatal, etc. → level filter — but only when the word
        // stands alone as the whole clause. It used to win over the free-text run on sight,
        // consuming one token and abandoning the rest, so `Error timeout` filtered by level
        // and threw "timeout" away; most of the vocabulary a log search STARTS with is a
        // level name (error, warn, info, fatal, debug). A following bare term means the user
        // is typing a phrase, and the run below is the correct reading of it.
        if (lhProp is not null && !named
            && PeekKind() is not (TokenKind.Ident or TokenKind.Number or TokenKind.String)
            && _source != QuerySource.Spans   // which have no level: the word is one of a name
            && LogLevelExtensions.TryParse(lhProp.AsSpan(), out var level))
            return new LevelNode(level);

        // Bare word / quoted string / number with no operator → free-text search.
        // Greedily collects a run of adjacent bare terms (implicit AND) so `user balance`
        // searches for events containing both words. Structured clauses are unaffected:
        // the run stops at any keyword/operator, so `foo and @l = 'Error'` still parses
        // as And(FreeText 'foo', @l = 'Error'). (Replaces the old bare-property HasNode
        // fallback — an explicit has()/isDefined() is still available for existence.)
        if (lhProp is not null || lhv is string || lhv is long || lhv is double)
        {
            string first = named ? t.Raw
                : lhProp is not null
                ? lhProp.Replace(ClefFields.PropertyPathSeparator, '.')
                : System.Convert.ToString(lhv, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
            var terms = new List<string>(2) { first };
            CollectFreeTextRun(terms);
            return new FreeTextNode(terms.ToArray());
        }

        return new MatchAllNode();
    }

    // ── Free-text run ─────────────────────────────────────────────────────────

    /// <summary>
    /// After an initial bare term, greedily consumes following bare terms
    /// (identifiers, quoted strings, numbers) as additional free-text search terms.
    /// Stops at anything that begins a structured clause — a comparison operator,
    /// <c>in</c>/<c>like</c>, a parenthesis/bracket, or a term immediately followed by
    /// an operator (the LHS of a comparison) — so mixing free text with explicit
    /// clauses (<c>foo and @l = 'Error'</c>) still parses correctly.
    /// </summary>
    private void CollectFreeTextRun(List<string> terms)
    {
        while (true)
        {
            var k = PeekKind();
            // A quoted string is always taken as a free-text term.
            if (k == TokenKind.String)
            {
                terms.Add(Peek().Raw);
                _pos++;
                continue;
            }
            // A bare word/number is a term unless it starts a structured clause (`bar = 1`, `bar.x`).
            if ((k == TokenKind.Ident || k == TokenKind.Number) && !StartsStructuredClause(PeekKind(1)))
            {
                terms.Add(Peek().Raw);
                _pos++;
                continue;
            }
            return;
        }
    }

    /// <summary>True when <paramref name="k"/> begins a comparison / path / list clause.</summary>
    private static bool StartsStructuredClause(TokenKind k) => k is
        TokenKind.Eq or TokenKind.Ne or TokenKind.Lt or TokenKind.Le or TokenKind.Gt or TokenKind.Ge
        or TokenKind.In or TokenKind.Like or TokenKind.LParen or TokenKind.Dot or TokenKind.LBracket;

    // ── Value reading ─────────────────────────────────────────────────────────

    /// <summary>
    /// Reads the next token as a value.
    /// <paramref name="propertyName"/> is set if the token is an identifier (property path).
    /// Returns the literal object for non-identifier tokens.
    /// </summary>
    /// <param name="anyElement">
    /// A property read may have <c>[%]</c>: the caller sees where in <see cref="_anyElementAt"/> and decides. Otherwise a
    /// <c>[%]</c> is refused here, for a function's argument and the value a function's answer is compared with.
    /// </param>
    private object? ParseValue(out string? propertyName, bool anyElement = false)
    {
        var t = Peek();
        propertyName  = null;
        _anyElementAt = -1;

        switch (t.Kind)
        {
            case TokenKind.Ident:
            case TokenKind.LBracket:
                propertyName = ReadPropertyPath();
                if (!anyElement) RefuseAnyElement();
                return null;

            case TokenKind.String:
                _pos++;
                return t.Raw;

            case TokenKind.Number:
                _pos++;
                if (t.Raw.Contains('.') && double.TryParse(t.Raw, System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out double d))
                    return d;
                if (long.TryParse(t.Raw, out long l)) return l;
                return t.Raw;

            case TokenKind.True:  _pos++; return true;
            case TokenKind.False: _pos++; return false;
            case TokenKind.Null:  _pos++; return null;

            default:
                // Was `_pos++; return null;` — a shrug that produced a node meaning something
                // else entirely. `Level = ` became CompareNode("Level", Eq, null), which the
                // evaluator reads as "Level is absent" and which therefore matches nothing;
                // the user saw an empty page, not a half-typed query.
                throw new FormatException(
                    $"Expected a value at pos {t.Pos} but found {Describe(t)}.");
        }
    }

    /// <summary>
    /// The <c>[ … ]</c> of an <c>in</c> test, up to and including the closing bracket.
    ///
    /// <para>The old loop threw away what <see cref="ParseValue"/> had already produced and
    /// re-read the token through <c>ParseLiteral</c>, which has no identifier case and
    /// answered null for every bare word — so <c>@l in [Error, Fatal]</c> compiled to a list
    /// of two nulls. It matched no Error and no Fatal, and, because a null item stringifies
    /// to the empty string, it DID match anything whose property was empty. Quotes are the
    /// difference between a value and a property name, so a missing pair is now said out
    /// loud. Reusing ParseValue's own result also fixes decimals: ParseLiteral only tried
    /// long, so <c>1.5</c> entered the list as the string "1.5" and never equalled 1.5.</para>
    /// </summary>
    private object?[] ReadValueList()
    {
        var items = new List<object?>();
        while (PeekKind() != TokenKind.RBracket && PeekKind() != TokenKind.Eof)
        {
            var tok   = Peek();
            object? v = ParseValue(out string? asProperty);
            if (asProperty is not null)
                throw new FormatException(
                    $"'{tok.Raw}' at pos {tok.Pos} is read as a property name. " +
                    $"Quote it — '{tok.Raw}' — to use it as a value.");
            items.Add(v);

            if (PeekKind() == TokenKind.Comma) { Consume(TokenKind.Comma); continue; }
            break;   // no separator: the bracket below reports whatever is actually here
        }
        Consume(TokenKind.RBracket);
        return items.ToArray();
    }

    private object? ParseLiteral(Token t) => t.Kind switch
    {
        TokenKind.String => t.Raw,
        TokenKind.Number => long.TryParse(t.Raw, out long l) ? l : (object?)t.Raw,
        TokenKind.True   => true,
        TokenKind.False  => false,
        _                => null,
    };

    /// <summary>
    /// Reads one property path out of an already-lexed stream, advancing <paramref name="pos"/>.
    /// Exists so the aggregation grammar spells a property EXACTLY as a predicate does —
    /// dot-splitting, bracket segments, index markers and all — instead of growing a second
    /// reading of the same syntax that would drift from this one.
    /// </summary>
    internal static string ReadPathAt(List<Token> tokens, ref int pos, QuerySource source = QuerySource.Events)
    {
        var p = new FilterParser(tokens) { _pos = pos, _source = source };
        string path = p.ReadPropertyPath();
        if (p._anyElementAt >= 0)
            throw new FormatException(
                $"Expected a property without [%] at pos {p._anyElementAt}: [%] is any element in a filter's condition, " +
                "not in what is counted or grouped by");
        pos = p._pos;
        return path;
    }

    // ── in (select …) ─────────────────────────────────────────────────────────

    /// <summary>Subqueries one filter may have, those inside one another counted too: each is a scan of its own.</summary>
    private const int MaxSubqueries = 8;

    /// <summary>Whether this parse may answer with an <see cref="InSubqueryNode"/> (see <see cref="ParseWithSubqueries"/>).</summary>
    private bool _subqueries;
    private int  _subqueryCount;

    /// <summary>
    /// The text has <c>in (select P where</c> or <c>in (select P from events</c> in it, which nobody writes by accident:
    /// from there on what cannot be read is refused, and not searched for as words.
    /// </summary>
    private bool _subqueryRead;

    /// <summary>
    /// <see cref="Parse(string?)"/> for a caller that runs subqueries before it asks the filter of any
    /// event (<see cref="FilterScan"/>).
    /// </summary>
    internal static FilterNode ParseWithSubqueries(string? filter, QuerySource source = QuerySource.Events, bool isStatement = false) =>
        Parse(filter, subqueries: true, isCondition: false, source, isStatement);

    /// <summary>At <c>(select</c>, as words here as everywhere: a property may be called Select.</summary>
    private bool AtSubquery() =>
        PeekKind() == TokenKind.LParen && IsWordAt(1, "select");

    private bool IsWordAt(int ahead, string word) =>
        _pos + ahead < _tokens.Count
        && _tokens[_pos + ahead] is { Kind: TokenKind.Ident } t
        && string.Equals(t.Raw, word, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <c>(select P [from events] [where …])</c>, from its parenthesis on. Without a <c>from</c> it reads what the query around
    /// it does, and has to say <c>where</c>: <c>error in (select statement)</c> is words.
    /// </summary>
    private InSubqueryNode ReadSubquery(string property)
    {
        int at = Peek().Pos;
        _pos += 2;
        int    field    = _pos;
        string selected = ReadPathAt(_tokens, ref _pos);
        var    outer    = _source;
        bool   named    = IsWordAt(0, "from");
        if (named)
        {
            _pos++;
            _source = QuerySources.Read(_tokens, ref _pos);
        }
        bool ofAll = named && PeekKind() == TokenKind.RParen;
        if (!ofAll)
        {
            if (!IsWordAt(0, "where"))
                throw new FormatException(
                    $"Expected 'where' at pos {Peek().Pos}: 'in (select {PropertyPath.ToDisplay(selected)} where …)' says which " +
                    $"{QuerySources.NameOf(_source)} to take the values from.");
            _pos++;
        }

        _subqueryRead = true;
        // Read once more, now that it is known what of.
        if (_source == QuerySource.Spans) ReadPathAt(_tokens, ref field, _source);
        if (!_subqueries)
            throw new FormatException(
                $"'in (select …)' at pos {at} needs a query of its own to be answered first. A search and a query can do that; " +
                "a live tail, an alert rule and a plain aggregation cannot.");
        if (++_subqueryCount > MaxSubqueries)
            throw new FormatException($"A filter may have at most {MaxSubqueries} subqueries.");
        if (!ofAll && PeekKind() == TokenKind.RParen)
            throw new FormatException("'where' needs a filter expression after it.");

        var where = ofAll ? new MatchAllNode() : ParseExpr();
        if (PeekKind() != TokenKind.RParen)
            throw new FormatException($"Expected ')' at the end of 'in (select …)' at pos {Peek().Pos}.");
        _pos++;
        var source = _source;
        _source    = outer;
        return new InSubqueryNode(property, selected, where, source);
    }

    /// <summary>
    /// Reads <c>fromJson(P)</c> with the path after it, if any, for a query that selects the value:
    /// spelled there as a predicate spells it, for the reason <see cref="ReadPathAt"/> gives.
    /// </summary>
    internal static (string Property, string[] Path) ReadJsonSourceAt(
        List<Token> tokens, ref int pos, QuerySource source = QuerySource.Events)
    {
        var p        = new FilterParser(tokens) { _pos = pos, _source = source };
        var document = p.TryParseFromJsonSource()
                       ?? throw new FormatException($"Expected fromJson() at pos {p.Peek().Pos}");
        pos = p._pos;
        return document;
    }

    /// <summary><see cref="ReadJsonSourceAt"/> for <c>fromXml(P, 'xpath')</c>.</summary>
    internal static (string Property, string XPath) ReadXmlSourceAt(
        List<Token> tokens, ref int pos, QuerySource source = QuerySource.Events)
    {
        var p        = new FilterParser(tokens) { _pos = pos, _source = source };
        var document = p.ReadXmlSource();
        pos = p._pos;
        return document;
    }

    /// <summary>
    /// Where the last path read put its first <c>[%]</c> (the bracket's pos), or -1. Read right after the path: the next
    /// path read sets it again.
    /// </summary>
    private int _anyElementAt = -1;

    /// <summary>
    /// A property a function takes whole: no <c>[%]</c>. <c>length(items[%].name)</c> reads two ways — the length of a
    /// name or the number of names — so it is refused until one is chosen; refused, it can be given either meaning later
    /// without changing an answer.
    /// </summary>
    private string ReadProperty()
    {
        string path = ReadPropertyPath();
        RefuseAnyElement();
        return path;
    }

    /// <summary>The property a condition tests: <c>[%]</c> is any element (see <c>AnyElement</c> in the evaluator).</summary>
    private string ReadTestedProperty() => ReadPropertyPath();

    private void RefuseAnyElement()
    {
        if (_anyElementAt >= 0)
            throw new FormatException(
                $"Expected a property without [%] at pos {_anyElementAt}: [%] is any element only in the property a condition " +
                "tests, as in items[%].id = 5 or has(items[%].id)");
    }

    /// <summary>
    /// Parses <c>(ident | '[' string ']') ('.' ident | '[' (string | number | %) ']')*</c> and
    /// returns the canonical encoded form (segments joined by
    /// <see cref="PropertyPath.Separator"/>). The initial identifier may itself
    /// contain dots (the lexer merges <c>Foo.Bar</c> into a single token); those
    /// are also treated as segment separators. A path may also start with a
    /// bracket-quoted segment, e.g. <c>['1']['$type']</c>, which is necessary
    /// when the top-level property name is not a valid identifier, or with
    /// <see cref="PropertyPath.PropertiesWord"/>, whose brackets take a bare name as well: <c>@Properties[Elapsed]</c>.
    /// A <c>[%]</c> is any element of the list there (<see cref="PropertyPath.AnyElement"/>); where one may stand is
    /// for the caller to say (<see cref="RefuseAnyElement"/>), and the first one's place is left in <c>_anyElementAt</c>.
    /// </summary>
    private string ReadPropertyPath()
    {
        var t    = Peek();
        var segs = new List<string>(4);
        _anyElementAt = -1;

        bool byName = t.Kind == TokenKind.Ident && StartsWithPropertiesWord(t.Raw);
        if (byName)
        {
            _pos++;
            if (t.Raw.Length > PropertyPath.PropertiesWord.Length + 1)
                foreach (var s in t.Raw[(PropertyPath.PropertiesWord.Length + 1)..].Split('.')) segs.Add(s);
            else if (t.Raw.Length == PropertyPath.PropertiesWord.Length && PeekKind() == TokenKind.LBracket)
            {
                if (PeekKind(1) == TokenKind.AnyElement) throw NoElementBeforeAName(Peek().Pos);
                // The event is a map, so a number here is a name too: @Properties[1] is the property called 1.
                string name = ReadNamedSegment();
                segs.Add(PropertyPath.IsIndexSegment(name) ? name[1..] : name);
            }
            else
                throw new FormatException(
                    $"Expected the name of a property after {t.Raw} at pos {t.Pos}, as in {PropertyPath.PropertiesWord}['1'].Id or {PropertyPath.PropertiesWord}[Elapsed]");
        }
        else if (t.Kind == TokenKind.Ident)
        {
            _pos++;
            foreach (var s in t.Raw.Split('.')) segs.Add(s);
        }
        else if (t.Kind == TokenKind.LBracket)
        {
            // An event is a map, not a list: before the first name there is no element to be any of.
            if (PeekKind(1) == TokenKind.AnyElement) throw NoElementBeforeAName(t.Pos);
            _pos++;
            segs.Add(ReadBracketSegment());
            Consume(TokenKind.RBracket);
        }
        else
        {
            throw new FormatException($"Expected property name at pos {t.Pos}");
        }

        while (true)
        {
            if (PeekKind() == TokenKind.LBracket)
            {
                int bracketPos = Peek().Pos;
                string seg;
                if (byName) seg = ReadNamedSegment();
                else
                {
                    _pos++;
                    seg = ReadBracketSegment();
                    Consume(TokenKind.RBracket);
                }
                if (_anyElementAt < 0 && seg == PropertyPath.AnyElement) _anyElementAt = bracketPos;
                segs.Add(seg);
            }
            else if (PeekKind() == TokenKind.Dot)
            {
                _pos++;
                var nxt = Peek();
                if (nxt.Kind != TokenKind.Ident)
                    throw new FormatException($"Expected property segment at pos {nxt.Pos}");
                _pos++;
                foreach (var s in nxt.Raw.Split('.')) segs.Add(s);
            }
            else break;
        }
        string path = string.Join(PropertyPath.Separator, segs);

        // The event's own fields answer to plain names too (Level, Message, Id), and a path has no way to say "the
        // property and not the field". Read as the field, this would be a quiet wrong answer to a question that names
        // a property outright; refused, it can be given its meaning later without changing an answer.
        if (byName && BuiltinFields.TryResolve(path, out _))
            throw new FormatException(
                $"{PropertyPath.ToDisplay(path)} at pos {t.Pos} is the name of the event's own field, and a property of that name " +
                $"cannot be asked for with {PropertyPath.PropertiesWord}: for the field, write {PropertyPath.ToDisplay(path)} alone");
        if (_source == QuerySource.Spans && SpanFields.WhyNot(path, byName) is { } why)
        {
            _fieldRefused = true;
            throw new FormatException($"{PropertyPath.ToDisplay(path)} at pos {t.Pos} {why}.");
        }
        return path;
    }

    /// <summary>Whether an identifier is the word, or the word and names after a dot: the lexer takes both as one.</summary>
    private static bool StartsWithPropertiesWord(string ident)
    {
        int dot = ident.IndexOf('.');
        return PropertyPath.IsPropertiesWord(dot < 0 ? ident : ident.AsSpan(0, dot));
    }

    private static FormatException NoElementBeforeAName(int pos) => new(
        $"Expected a property name before [%] at pos {pos}: [%] is any element of the list a property holds, as in items[%].id");

    /// <summary>
    /// A bracket of a path that starts with <see cref="PropertyPath.PropertiesWord"/>, both its ends included: what any bracket takes,
    /// or a bare name, which reads as it does outside of brackets. The lexer drops a character it has no meaning for, so
    /// <c>[$type]</c> comes here as <c>[type]</c>: a name that does not fill its brackets is refused, not read as another.
    /// </summary>
    private string ReadNamedSegment()
    {
        int open = Peek().Pos;
        _pos++;
        var t = Peek();
        if (t.Kind is TokenKind.String or TokenKind.AnyElement)
        {
            string quoted = ReadBracketSegment();
            Consume(TokenKind.RBracket);
            return quoted;
        }

        bool number = t.Kind == TokenKind.Number;
        bool name   = t.Raw.Length > 0 && (char.IsLetter(t.Raw[0]) || t.Raw[0] is '_' or '@');
        if (!number && !name || t.Pos != open + 1 || PeekKind(1) != TokenKind.RBracket || _tokens[_pos + 1].Pos != t.Pos + t.Raw.Length)
            throw new FormatException(
                $"Expected a name in the brackets at pos {open}: one that is not a letter or _ and then letters, digits and _ goes in quotes, " +
                $"as in {PropertyPath.PropertiesWord}['user-id']");
        _pos += 2;
        return number ? PropertyPath.IndexMarker + t.Raw : t.Raw.Replace('.', PropertyPath.Separator);
    }

    /// <summary>
    /// Reads the contents of a bracket segment (the <c>'foo'</c> or <c>0</c> part
    /// between <c>[</c> and <c>]</c>). String literals are returned verbatim;
    /// numeric literals are returned prefixed with <see cref="PropertyPath.IndexMarker"/>
    /// so the evaluator can perform list-indexed lookups against array-valued
    /// properties. A <c>%</c> is returned as <see cref="PropertyPath.AnyElement"/>.
    /// </summary>
    private string ReadBracketSegment()
    {
        var t = Peek();
        if (t.Kind == TokenKind.String)
        {
            _pos++;
            return t.Raw;
        }
        if (t.Kind == TokenKind.Number)
        {
            _pos++;
            return PropertyPath.IndexMarker + t.Raw;
        }
        if (t.Kind == TokenKind.AnyElement)
        {
            _pos++;
            return PropertyPath.AnyElement;
        }
        throw new FormatException($"Expected quoted segment, numeric index or % at pos {t.Pos}");
    }

    private string ConsumeString()
    {
        var t = Peek();
        if (t.Kind == TokenKind.String) { _pos++; return t.Raw; }
        throw new FormatException($"Expected string literal at pos {t.Pos}");
    }

    private int ConsumeInt()
    {
        var t = Peek();
        if (t.Kind != TokenKind.Number)
            throw new FormatException($"Expected numeric literal at pos {t.Pos}");
        _pos++;
        if (!int.TryParse(t.Raw, out int value))
            throw new FormatException($"Expected integer literal at pos {t.Pos}");
        return value;
    }

    /// <summary>
    /// The hours of a function's offset from UTC: 14 either way, which is as far as a clock goes and as far as
    /// <see cref="DateTimeOffset"/> takes one. Refused here, where the filter is read, and not at the first event with the
    /// property.
    /// </summary>
    private int ConsumeOffsetHours(string function)
    {
        int pos   = Peek().Pos;
        int hours = ConsumeInt();
        if (hours is < -14 or > 14)
            throw new FormatException($"Expected an offset of -14 to 14 hours in {function}() at pos {pos}, not {hours}");
        return hours;
    }

    /// <summary><c>fromXml(P, 'xpath')</c>, the name included: the property and the XPath asked of its text.</summary>
    private (string Property, string XPath) ReadXmlSource()
    {
        Consume(TokenKind.FromXml);
        Consume(TokenKind.LParen);
        string prop = ReadProperty();
        Consume(TokenKind.Comma);
        int    pos   = Peek().Pos;
        string xpath = ConsumeString();
        RefuseXPathNoDocumentAnswers(xpath, pos);
        Consume(TokenKind.RParen);
        return (prop, xpath);
    }

    /// <summary>
    /// The XPath of <c>fromXml()</c>, refused here when no document can answer it. Each value used to read it, throw, and
    /// match nothing, the same for every event. Two ways: one that does not read as XPath 1.0 (the compile throws), and
    /// one that reads but needs a context XSLT would give — a prefix, a variable, a function of its own — which .NET finds
    /// only when it evaluates, as it finds an id() no document read here answers. So it is evaluated once, on an empty
    /// document: what then depends on the document (not well formed, nested too deep) still matches nothing for that
    /// value alone. An id() inside a step the empty document never reaches is found by the text (<see cref="CallsId"/>).
    /// </summary>
    private static void RefuseXPathNoDocumentAnswers(string xpath, int pos)
    {
        try { _ = System.Xml.XPath.XPathExpression.Compile(xpath); }
        catch (System.Xml.XPath.XPathException)
        {
            throw new FormatException($"Expected an XPath 1.0 expression in fromXml() at pos {pos}, not '{xpath}'");
        }
        try { _ = System.Xml.XPath.Extensions.XPathEvaluate(new System.Xml.Linq.XDocument(), xpath); }
        catch (System.Xml.XPath.XPathException)
        {
            throw new FormatException(
                $"Expected an XPath 1.0 expression without prefixes, variables or functions of its own in fromXml() at pos {pos}, " +
                $"not '{xpath}'; a name in a namespace is matched as //*[local-name()='a']");
        }
        // id() is XPath 1.0, and the document read from a value declares no IDs: .NET's navigator over it says so by
        // throwing, not with an empty set.
        catch (NotSupportedException) { throw NoId(xpath, pos); }
        if (CallsId(xpath)) throw NoId(xpath, pos);
    }

    private static FormatException NoId(string xpath, int pos) => new(
        $"Expected an XPath 1.0 expression without id() in fromXml() at pos {pos}, not '{xpath}'; " +
        "a document read here has no IDs, and an element is found by its attribute as //*[@id='x']");

    /// <summary>
    /// Whether the XPath calls id(), read by XPath 1.0's own lexical rules (3.7): outside a literal ('...' or "...", which
    /// escape nothing), a name with a '(' after it, spaces between allowed, is a function's or a node type's and never an
    /// element's; and <c>id</c> is one unless a prefix's ':', a variable's '$' or an attribute's '@' is right before it.
    /// Asked of an XPath that compiled and ran on an empty document, so every other name before a '(' is a function of
    /// XPath 1.0's: a name read short here could only be one of those, and none ends in id.
    /// </summary>
    internal static bool CallsId(ReadOnlySpan<char> xpath)
    {
        for (int i = 0; i < xpath.Length;)
        {
            char c = xpath[i];
            if (c is '\'' or '"')
            {
                int close = xpath[(i + 1)..].IndexOf(c);
                if (close < 0) return false;
                i += close + 2;
                continue;
            }
            if (!char.IsLetter(c) && c != '_') { i++; continue; }

            int start = i;
            while (i < xpath.Length && (char.IsLetterOrDigit(xpath[i]) || xpath[i] is '.' or '-' or '_')) i++;
            if (xpath[start..i] is not "id" || start > 0 && xpath[start - 1] is ':' or '$' or '@') continue;
            int next = i;
            while (next < xpath.Length && xpath[next] is ' ' or '\t' or '\r' or '\n') next++;
            if (next < xpath.Length && xpath[next] == '(') return true;
        }
        return false;
    }

    /// <summary>
    /// Reads either a plain quoted string or a /pattern/flags regex literal.
    /// Sets <paramref name="ignoreCase"/> = true when the 'i' flag is present.
    /// Returns the inner pattern string without the surrounding slashes.
    /// </summary>
    private string ConsumeRegexOrString(out bool ignoreCase)
    {
        ignoreCase = false;
        var t = Peek();
        if (t.Kind == TokenKind.String)
        {
            _pos++;
            return t.Raw;
        }
        // Allow /pattern/i syntax — lexer will tokenise it as Ident starting with '/'
        // but since '/' is not an ident char it falls through as separate tokens.
        // Simplest approach: treat quoted strings as the regex pattern.
        throw new FormatException($"Expected regex pattern (quoted string) at pos {t.Pos}");
    }

    private double ConsumeDouble()
    {
        var t = Peek();
        if (t.Kind != TokenKind.Number)
            throw new FormatException($"Expected numeric literal at pos {t.Pos}");
        _pos++;
        if (!double.TryParse(t.Raw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double value))
            throw new FormatException($"Expected numeric literal at pos {t.Pos}");
        return value;
    }

    /// <summary>
    /// Peeks at the current position: if a <c>fromJson(property)</c> call is next,
    /// consumes it (plus an optional path suffix) and returns the source property + path.
    /// Returns null without consuming anything if the next token is not <c>fromJson</c>.
    /// </summary>
    private (string prop, string[] path)? TryParseFromJsonSource()
    {
        if (PeekKind() != TokenKind.FromJson) return null;
        _pos++; // consume 'fromJson'
        Consume(TokenKind.LParen);
        string prop = ReadProperty();
        Consume(TokenKind.RParen);
        // Optional path
        if (PeekKind() is TokenKind.Dot or TokenKind.LBracket)
            return (prop, ReadJsonPath());
        return (prop, Array.Empty<string>());
    }

    /// <summary>
    /// Reads a property-path suffix after a scalar function call, e.g.
    /// <c>.user.balance</c>, <c>['key']</c>, <c>[0]</c> or any combination.
    /// Returns an array of string segments (numeric strings = array index).
    /// </summary>
    private string[] ReadJsonPath()
    {
        var segs = new List<string>(4);
        while (PeekKind() is TokenKind.Dot or TokenKind.LBracket)
        {
            if (PeekKind() == TokenKind.Dot)
            {
                Consume(TokenKind.Dot);
                var nxt = Peek();
                if (nxt.Kind != TokenKind.Ident)
                    throw new FormatException($"Expected field name after '.' at pos {nxt.Pos}");
                _pos++;
                // The lexer merges dotted idents like 'foo.bar' into one token
                foreach (var s in nxt.Raw.Split('.'))
                    if (!string.IsNullOrEmpty(s)) segs.Add(s);
            }
            else // LBracket
            {
                Consume(TokenKind.LBracket);
                var seg = Peek();
                if (seg.Kind == TokenKind.String)
                {
                    _pos++;
                    segs.Add(seg.Raw);
                }
                else if (seg.Kind == TokenKind.Number)
                {
                    _pos++;
                    segs.Add(seg.Raw); // numeric string — evaluator treats as array index
                }
                else if (seg.Kind == TokenKind.AnyElement)
                    throw new FormatException(
                        $"Expected string key or numeric index at pos {seg.Pos}, not [%]: a fromJson() path takes no [%]; [%] stands " +
                        "in a property of the event, as in items[%].id = 5 or has(items[%].id)");
                else
                    throw new FormatException($"Expected string key or numeric index at pos {seg.Pos}");
                Consume(TokenKind.RBracket);
            }
        }
        if (segs.Count == 0)
            throw new FormatException("fromJson() path navigation requires at least one segment");
        return segs.ToArray();
    }

    // ── Token helpers ─────────────────────────────────────────────────────────

    private Token Peek() =>
        _pos < _tokens.Count ? _tokens[_pos] : new Token(TokenKind.Eof, "", -1);

    private TokenKind PeekKind() => Peek().Kind;

    /// <summary>Look-ahead: kind of the token <paramref name="ahead"/> positions past the cursor.</summary>
    private TokenKind PeekKind(int ahead) =>
        _pos + ahead < _tokens.Count ? _tokens[_pos + ahead].Kind : TokenKind.Eof;

    private void Consume(TokenKind kind)
    {
        if (PeekKind() != kind)
            throw new FormatException($"Expected {kind} but got {Peek()} at pos {Peek().Pos}");
        _pos++;
    }

    private bool TryConsumeOp(out CompareOp op)
    {
        op = PeekKind() switch
        {
            TokenKind.Eq => CompareOp.Eq,
            TokenKind.Ne => CompareOp.Ne,
            TokenKind.Lt => CompareOp.Lt,
            TokenKind.Le => CompareOp.Le,
            TokenKind.Gt => CompareOp.Gt,
            TokenKind.Ge => CompareOp.Ge,
            _            => (CompareOp)(-1),
        };
        if ((int)op < 0) return false;
        _pos++;
        return true;
    }

    private static CompareOp FlipOp(CompareOp op) => op switch
    {
        CompareOp.Lt => CompareOp.Gt,
        CompareOp.Le => CompareOp.Ge,
        CompareOp.Gt => CompareOp.Lt,
        CompareOp.Ge => CompareOp.Le,
        _            => op,
    };
}
