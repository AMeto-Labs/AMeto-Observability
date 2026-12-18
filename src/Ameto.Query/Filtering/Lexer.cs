namespace Ameto.Query.Filtering;

// ── Token types ───────────────────────────────────────────────────────────────

internal enum TokenKind
{
    // Literals
    String, Number, True, False, Null,

    // Identifiers / keywords
    Ident,
    And, Or, Not,
    Like, In, Has, IsDefined, StartsWith, Contains,
    CiStartsWith, CiContains,
    CiEndsWith,
    EndsWith, Length, Coalesce, FromJson, ToJson,
    ToLower, ToUpper, ToNumber, Substring, IndexOf, LastIndexOf, Replace, Concat,
    TypeOf, ElementAt, Keys, Values, Round, Now, DateTime, ToIsoString,
    DatePart, TimeOfDay, TimeSpan, TotalMilliseconds, ToTimeString, ToHexString, Bucket, OffsetIn, Arrived,
    FromXml, FromBase64, ToBase64, RegexMatch, RegexExtract,

    // Operators
    Eq, Ne, Lt, Le, Gt, Ge,

    // Punctuation
    LParen, RParen, LBracket, RBracket, Comma, Dot,

    /// <summary>The <c>%</c> of <c>[%]</c>, any element of a list; a <c>%</c> anywhere else is no token.</summary>
    AnyElement,

    // Special
    Eof
}

internal readonly struct Token
{
    public readonly TokenKind Kind;
    public readonly string    Raw;    // original source text (unescaped for string literals)
    public readonly int       Pos;    // char offset in source

    public Token(TokenKind kind, string raw, int pos) { Kind = kind; Raw = raw; Pos = pos; }
    public override string ToString() => $"{Kind}({Raw}) @{Pos}";
}

// ── Lexer ─────────────────────────────────────────────────────────────────────

/// <summary>
/// Tokenises a Seq filter expression string.
///
/// Supported tokens:
///   - Single-quoted string literals: 'hello \'world\''
///   - Integer and decimal number literals
///   - Identifiers (including dotted paths like @t, @mt, Props.Inner)
///   - Keywords: and, or, not, like, in, has, isDefined, startsWith, contains,
///               ci_startsWith, ci_contains, endsWith, length, coalesce,
///               fromJson, toJson, toLower, toUpper, toNumber, substring,
///               indexOf, lastIndexOf, replace, concat, typeOf, elementAt,
///               keys, values, round, now, dateTime, toIsoString,
///               datePart, timeOfDay, timeSpan, totalMilliseconds, toTimeString,
///               toHexString, bucket, offsetIn, arrived,
///               ci_endsWith, true, false, null
///   - Comparison operators: =, !=, &lt;, &lt;=, &gt;, &gt;=
///   - Brackets, parens, comma, and the % of [%]
/// </summary>
internal sealed class Lexer
{
    private readonly string _src;
    private int _pos;

    public Lexer(string source) { _src = source; _pos = 0; }

    public List<Token> Tokenise()
    {
        var tokens = new List<Token>(32);
        while (true)
        {
            SkipWhitespace();
            if (_pos >= _src.Length)
            {
                tokens.Add(new Token(TokenKind.Eof, "", _pos));
                break;
            }

            char c = _src[_pos];

            if (c == '\'')      { tokens.Add(ReadString());     continue; }
            if (c == '(' )      { tokens.Add(Punct(TokenKind.LParen));  continue; }
            if (c == ')' )      { tokens.Add(Punct(TokenKind.RParen));  continue; }
            if (c == '[' )      { tokens.Add(Punct(TokenKind.LBracket)); continue; }
            if (c == ']' )      { tokens.Add(Punct(TokenKind.RBracket)); continue; }
            // [%], any element. Only there: elsewhere a % is punctuation around words, skipped below, and so is it in
            // what is read as free text after all.
            if (c == '%' && Peek(1) == ']' && tokens.Count > 0 && tokens[^1].Kind == TokenKind.LBracket && tokens[^1].Pos == _pos - 1)
                                { tokens.Add(Punct(TokenKind.AnyElement)); continue; }
            if (c == ',' )      { tokens.Add(Punct(TokenKind.Comma));   continue; }
            if (c == '.' && (_pos + 1 >= _src.Length || !char.IsDigit(_src[_pos+1])))
                                { tokens.Add(Punct(TokenKind.Dot));     continue; }

            if (c == '=' )      { tokens.Add(Punct(TokenKind.Eq));      continue; }
            if (c == '!' && Peek(1) == '=')
                                { _pos += 2; tokens.Add(new Token(TokenKind.Ne, "!=", _pos-2)); continue; }
            if (c == '<' && Peek(1) == '=')
                                { _pos += 2; tokens.Add(new Token(TokenKind.Le, "<=", _pos-2)); continue; }
            // The SQL spelling of !=. Its absence was not a missing convenience: the events
            // page writes `@l <> 'Debug'` itself whenever five of six levels are selected,
            // and without this the parser read `<` then `>`, ending with an is-absent test on
            // @l that matches no event at all — deselect one level and the page went blank.
            if (c == '<' && Peek(1) == '>')
                                { _pos += 2; tokens.Add(new Token(TokenKind.Ne, "<>", _pos-2)); continue; }
            if (c == '<' )      { tokens.Add(Punct(TokenKind.Lt));      continue; }
            if (c == '>' && Peek(1) == '=')
                                { _pos += 2; tokens.Add(new Token(TokenKind.Ge, ">=", _pos-2)); continue; }
            if (c == '>' )      { tokens.Add(Punct(TokenKind.Gt));      continue; }

            if (c == '-' || char.IsDigit(c) || (c == '.' && _pos + 1 < _src.Length && char.IsDigit(_src[_pos+1])))
                                { tokens.Add(ReadNumber());              continue; }

            if (c == '@' || c == '_' || char.IsLetter(c))
                                { tokens.Add(ReadIdent());               continue; }

            // A character the language has no meaning for, skipped. This looks like the same
            // silent tolerance the parser no longer practises, and it is deliberate: this box
            // is also the search box, and the documented contract is that anything which is
            // not an expression is free text. People paste `GET /api/orders/123`, a stack
            // frame, a Windows path, `{"orderId":42}` — all of which are punctuation around
            // words, and all of which searched correctly by being split here. Refusing them
            // broke the more common of the box's two jobs. FilterParser decides which job it
            // is looking at (see StructuralTokenPresent) and only then refuses.
            _pos++;
        }
        return tokens;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private void SkipWhitespace()
    {
        while (_pos < _src.Length && char.IsWhiteSpace(_src[_pos])) _pos++;
    }

    private char Peek(int offset) =>
        (_pos + offset < _src.Length) ? _src[_pos + offset] : '\0';

    private Token Punct(TokenKind kind)
    {
        int start = _pos++;
        return new Token(kind, _src[start].ToString(), start);
    }

    private Token ReadString()
    {
        int start = _pos++;
        var sb    = new System.Text.StringBuilder();
        while (_pos < _src.Length)
        {
            char c = _src[_pos];
            if (c == '\\' && _pos + 1 < _src.Length)
            {
                _pos++;
                sb.Append(_src[_pos++]);
                continue;
            }
            // '' is one quote, the SQL spelling — and the one the client actually writes.
            // json-viewer.actions.ts doubles quotes when it builds "filter by this value", so
            // a value carrying an apostrophe (`can't connect`, an O'Brien, half of Italian)
            // closed the string early: the predicate compared against the text up to the
            // apostrophe and the remainder was dropped. Both escapes are accepted, so filters
            // already saved either way keep working.
            if (c == '\'' && Peek(1) == '\'') { sb.Append('\''); _pos += 2; continue; }
            if (c == '\'') { _pos++; break; }
            sb.Append(c);
            _pos++;
        }
        return new Token(TokenKind.String, sb.ToString(), start);
    }

    private Token ReadNumber()
    {
        int start = _pos;
        if (_src[_pos] == '-') _pos++;
        while (_pos < _src.Length && (char.IsDigit(_src[_pos]) || _src[_pos] == '.')) _pos++;
        return new Token(TokenKind.Number, _src[start.._pos], start);
    }

    private Token ReadIdent()
    {
        int start = _pos;
        // Allow @, letters, digits, underscore, dots (for path like Foo.Bar)
        while (_pos < _src.Length &&
               (_src[_pos] == '@' || _src[_pos] == '_' || char.IsLetterOrDigit(_src[_pos]) || _src[_pos] == '.'))
            _pos++;

        string raw = _src[start.._pos];

        TokenKind kind = raw.ToLowerInvariant() switch
        {
            "and"           => TokenKind.And,
            "or"            => TokenKind.Or,
            "not"           => TokenKind.Not,
            "like"          => TokenKind.Like,
            "in"            => TokenKind.In,
            "has"           => TokenKind.Has,
            "isdefined"     => TokenKind.IsDefined,
            "startswith"    => TokenKind.StartsWith,
            "contains"      => TokenKind.Contains,
            "ci_startswith" => TokenKind.CiStartsWith,
            "ci_contains"   => TokenKind.CiContains,
            "ci_endswith"   => TokenKind.CiEndsWith,
            "endswith"      => TokenKind.EndsWith,
            "length"        => TokenKind.Length,
            "coalesce"      => TokenKind.Coalesce,
            "fromjson"      => TokenKind.FromJson,
            "tojson"        => TokenKind.ToJson,
            "tolower"       => TokenKind.ToLower,
            "toupper"       => TokenKind.ToUpper,
            "tonumber"      => TokenKind.ToNumber,
            "substring"     => TokenKind.Substring,
            "indexof"       => TokenKind.IndexOf,
            "lastindexof"   => TokenKind.LastIndexOf,
            "replace"       => TokenKind.Replace,
            "concat"        => TokenKind.Concat,
            "typeof"        => TokenKind.TypeOf,
            "elementat"     => TokenKind.ElementAt,
            "keys"          => TokenKind.Keys,
            "values"        => TokenKind.Values,
            "round"         => TokenKind.Round,
            "now"           => TokenKind.Now,
            "datetime"      => TokenKind.DateTime,
            "toisostring"   => TokenKind.ToIsoString,
            "datepart"      => TokenKind.DatePart,
            "timeofday"      => TokenKind.TimeOfDay,
            "timespan"       => TokenKind.TimeSpan,
            "totalmilliseconds" => TokenKind.TotalMilliseconds,
            "totimestring"   => TokenKind.ToTimeString,
            "tohexstring"    => TokenKind.ToHexString,
            "bucket"         => TokenKind.Bucket,
            "offsetin"       => TokenKind.OffsetIn,
            "arrived"        => TokenKind.Arrived,
            "fromxml"        => TokenKind.FromXml,
            "frombase64"     => TokenKind.FromBase64,
            "tobase64"       => TokenKind.ToBase64,
            "regexmatch"     => TokenKind.RegexMatch,
            "regexextract"   => TokenKind.RegexExtract,
            "true"           => TokenKind.True,
            "false"         => TokenKind.False,
            "null"          => TokenKind.Null,
            _               => TokenKind.Ident,
        };

        return new Token(kind, raw, start);
    }
}
