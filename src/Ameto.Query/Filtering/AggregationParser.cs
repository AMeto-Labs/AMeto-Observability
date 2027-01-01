namespace Ameto.Query.Filtering;

/// <summary>
/// Reads <c>select … [from …] [where …] [group by …] [order by …] [limit n]</c>, and the short form
/// <c>from … [where …] [order by …] [limit n]</c>, which is <c>select *</c>. A select list of
/// aggregates makes an <see cref="AggregationQuery"/> — or a <see cref="GroupQuery"/>, when it asks
/// for more than numbers over plain properties — and one of fields a <see cref="SelectQuery"/>.
///
/// <para>None of <c>select</c>, <c>from</c>, <c>where</c>, <c>group</c>, <c>order</c>, <c>by</c>,
/// <c>asc</c>, <c>desc</c>, <c>limit</c>, <c>as</c> or the names of the aggregates is a lexer
/// keyword, and that is deliberate. The lexer's keyword table is matched on the whole identifier,
/// case-insensitively and in every position, so promoting a word there takes it away as a property name
/// everywhere — which is exactly why <c>Values = 5</c> already cannot be written without the
/// bracket escape. <c>Count</c> and <c>Min</c> are ordinary names for a property to have. So
/// these words are recognised HERE, by position: <c>select</c> only as the first token,
/// <c>from</c>/<c>where</c>/<c>group</c>/<c>order</c>/<c>limit</c> only as clause heads after it,
/// the function names only inside the select list. Anywhere else they stay identifiers.</para>
/// </summary>
public static class AggregationParser
{
    /// <summary>Distinct groups an aggregation may accumulate before it stops adding new ones.</summary>
    public const int MaxGroups = 10_000;

    /// <summary>Columns one aggregation may compute. More than this is a mistake, not a table.</summary>
    public const int MaxAggregates = 16;

    /// <summary>Keys one aggregation may group by.</summary>
    public const int MaxGroupKeys = 4;

    /// <summary>Fields one query may select.</summary>
    public const int MaxFields = 32;

    /// <summary>Keys the rows of a query may be ordered by.</summary>
    public const int MaxOrderKeys = 4;

    /// <summary>What a text that starts with <c>select</c> turns out to be.</summary>
    private enum Shape { None, Aggregation, Rows }

    /// <summary>
    /// Does this text ASK to be an aggregation? True only for <c>select</c> followed by an
    /// aggregate name and its opening parenthesis, or by a list of columns that has one in it and a
    /// clause of the language after it.
    ///
    /// <para>The bar is deliberately higher than the first word. <c>select</c> is not a lexer
    /// keyword and never was, and the search box's contract is that anything which is not an
    /// expression is free text — so <c>select the cheapest plan</c> is a perfectly ordinary
    /// search, and claiming it here would turn it into a parse error. Only the shape that
    /// cannot be anything else is claimed.</para>
    /// </summary>
    public static bool LooksLikeAggregation(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return ShapeOf(new Lexer(text).Tokenise(), text) == Shape.Aggregation;
    }

    /// <summary>
    /// What the text unmistakably is. <c>select count(</c> says so by itself; any other list is
    /// ordinary words until a clause the language knows ends it, so <c>select the cheapest plan</c>
    /// stays a search and <c>select UserId from events</c> does not. Neither does the SQL of another
    /// database, which people paste here to find where it was logged: <c>from Orders</c> is no source.
    /// </summary>
    private static Shape ShapeOf(List<Token> tokens, string source)
    {
        if (tokens.Count < 3 || !IsWord(tokens[0], "select")) return Shape.None;
        if (tokens[1].Kind == TokenKind.Ident && Parser.IsPlainAggregateName(tokens[1].Raw)
            && tokens[2].Kind == TokenKind.LParen)
            return Shape.Aggregation;

        try { return new Parser(tokens, source).ReadShape(); }
        catch (FormatException) { return Shape.None; }   // not a list of columns: words, or a filter's own mistake
    }

    /// <summary>
    /// Parses an aggregation when the text unmistakably is one, for callers whose real job is
    /// something else — the search endpoint deciding where a query belongs, an alert rule
    /// refusing one. Returns false rather than throwing for everything else, so free text stays
    /// free text; once the text HAS claimed to be an aggregation, a mistake inside it is a
    /// <see cref="FormatException"/>.
    /// </summary>
    public static bool TryParse(string? text, out AggregationQuery? query)
    {
        query = null;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var tokens = new Lexer(text).Tokenise();
        if (ShapeOf(tokens, text) != Shape.Aggregation) return false;

        query = new Parser(tokens, text).ParseAggregation();
        return true;
    }

    /// <summary>
    /// Parses text the caller has already decided is a whole query, of either kind: what the query
    /// console sends. Throws <see cref="FormatException"/> for everything that is not one.
    /// </summary>
    public static QueryStatement ParseStatement(string? text) => ParseStatement(text, places: null);

    /// <summary>The same, which also says where in the text the conditions of the query stand.</summary>
    internal static QueryStatement ParseStatement(string? text, out ConditionPlaces places) => ParseStatement(text, places = new ConditionPlaces());

    private static QueryStatement ParseStatement(string? text, ConditionPlaces? places)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new FormatException("Expected a query, for example: " + ExampleQuery);

        var tokens = new Lexer(text).Tokenise();
        if (!IsWord(tokens[0], "select") && !IsWord(tokens[0], "from"))
            throw new FormatException("A query starts with 'select' or 'from', for example: " + ExampleQuery);

        return new Parser(tokens, text, places).ParseStatement();
    }

    /// <summary>
    /// Where the conditions of a query stand in its text, for whoever has to change one of them and leave the rest of the
    /// query as it was written.
    /// </summary>
    internal sealed class ConditionPlaces
    {
        /// <summary>A condition: where it begins, and its text as the query has it (with <c>= null</c> for <c>is null</c>, no longer and no shorter).</summary>
        public readonly record struct Condition(int At, string Text);

        /// <summary>Those inside aggregates, in the order written: of the select list, then of <c>order by</c>.</summary>
        public List<Condition> InAggregates { get; } = [];

        /// <summary>That of the <c>where</c> clause, if there is one.</summary>
        public Condition? Where { get; set; }

        /// <summary>Without a <c>where</c> clause, where one would begin.</summary>
        public int WhereGoes { get; set; }
    }

    private const string ExampleQuery = "select @t, @service, @mt from events where @l = 'Error' limit 20";

    /// <summary>
    /// Takes <c>from events where</c> off the front of a FILTER's tokens: the events are what a
    /// filter is asked of anyway, so the text after it is the same filter. Called by
    /// <see cref="FilterParser"/>, so the search box, the live tail and an alert rule read it alike.
    ///
    /// <para>Only with the <c>where</c>: <c>from stream</c> on its own is a piece of a well-known
    /// exception message, and stays a search for its words. What is a query and not a filter is
    /// refused by name — a clause after the filter, a source that is not the events, a
    /// <c>select</c> of fields. Read as words, each would search for its own keywords and come back
    /// empty.</para>
    /// </summary>
    /// <returns>Whether there was one.</returns>
    internal static bool TakeSourceOffFilter(List<Token> tokens, string source)
    {
        if (IsWord(tokens[0], "from") && EndOfSources(tokens, 1) is > 1 and var where && IsWord(tokens[where], "where"))
        {
            int at = 1;
            if (QuerySources.Read(tokens, ref at) != QuerySource.Events)
                throw new FormatException($"'{Written(tokens, 1, where, source)}' at pos {tokens[1].Pos}: a filter here is asked of the events alone. {AskForSpans}");
            int head = FindClauseHead(tokens, where + 1);
            if (tokens[head].Kind != TokenKind.Eof)
                throw new FormatException(
                    $"'{tokens[head].Raw}' at pos {tokens[head].Pos} is a clause of a query, and this is a filter: " +
                    "it ends with its condition.");
            if (head == where + 1) throw new FormatException("'where' needs a filter expression after it.");
            tokens.RemoveRange(0, where + 1);
            return true;
        }

        if (ShapeOf(tokens, source) == Shape.Rows)
            throw new FormatException(TableOfFields);
        return false;
    }

    /// <summary>
    /// Index of the token after the names of sources, with commas between them, that start at <paramref name="i"/>. A comma
    /// with no source after it is not between two of them: <c>from events, where …</c> is words.
    /// </summary>
    private static int EndOfSources(List<Token> tokens, int i)
    {
        while (IsSource(i))
            if (tokens[++i].Kind == TokenKind.Comma && IsSource(i + 1)) i++;
            else break;
        return i;

        // The end of the text is a token too, so there is one after a comma.
        bool IsSource(int at) => tokens[at].Kind == TokenKind.Ident && QuerySources.TryResolve(tokens[at].Raw, out _);
    }

    private static string Written(List<Token> tokens, int from, int to, string source) =>
        source[tokens[from].Pos..tokens[to].Pos].TrimEnd();

    /// <summary>
    /// Whether SQL's test for a missing value is at <paramref name="i"/>, after what it tests: <c>is null</c>, or
    /// <c>is not null</c>. A filter says it <c>= null</c> and <c>!= null</c>.
    /// </summary>
    private static bool IsNullTest(List<Token> tokens, int i, out bool negated)
    {
        negated = false;
        if (!IsWord(tokens[i], "is")) return false;
        // The end of the text is a token too, so there is one after each of these.
        negated = tokens[i + 1].Kind == TokenKind.Not;
        return tokens[negated ? i + 2 : i + 1].Kind == TokenKind.Null;
    }

    /// <summary>
    /// Puts a filter's own operator in the place of each <c>is null</c> and <c>is not null</c>. Asked only of a text that is
    /// certainly an expression: in the search box <c>value is null</c> is three words people look for.
    /// </summary>
    /// <returns>A list of its own, or the same one when there is no such test in it: a text that turns out to be words is
    /// searched for as it was typed.</returns>
    internal static List<Token> ReadNullTests(List<Token> tokens)
    {
        List<Token>? read = null;
        for (int i = 1; i < tokens.Count; i++)
        {
            if (!IsNullTest(tokens, i, out bool negated))
            {
                read?.Add(tokens[i]);
                continue;
            }
            read ??= tokens.GetRange(0, i);
            read.Add(new Token(negated ? TokenKind.Ne : TokenKind.Eq, tokens[i].Raw, tokens[i].Pos));
            if (negated) i++;
        }
        return read ?? tokens;
    }

    /// <summary>Where the refusals below send the reader. A caller with another door to the same answers puts its own in this place.</summary>
    internal const string AskConsole = "The Query page answers it (GET /api/query).";

    /// <summary>The same for a question about spans, which has other answers too.</summary>
    internal const string AskForSpans = "The Query page reads spans (GET /api/query), and the Traces page searches them.";

    private const string ConsoleAggregation =
        "This aggregation takes more than numbers from plain properties (first, last, list, a percentile, a condition or a " +
        "document inside an aggregate, a subquery, 'order by'). " + AskConsole;

    private const string TableOfFields =
        "This query answers with a table of fields, not with events. " + AskConsole;

    /// <summary>
    /// Parses text the caller has already decided should be an aggregation — the aggregation
    /// endpoint, where anything else is the caller's mistake and deserves to be named. Throws
    /// <see cref="FormatException"/> for everything that is not one, including a <c>select</c>
    /// followed by something that is not an aggregate.
    /// </summary>
    public static AggregationQuery Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new FormatException("Expected an aggregation, for example: select count(*) group by @service.");

        var tokens = new Lexer(text).Tokenise();
        if (tokens.Count == 0 || !IsWord(tokens[0], "select"))
            throw new FormatException(
                "Not an aggregation — it has to start with 'select', for example: " +
                "select count(*) group by @service.");

        if (ShapeOf(tokens, text) == Shape.Rows)
            throw new FormatException(TableOfFields);

        return new Parser(tokens, text).ParseAggregation();
    }

    /// <summary>An identifier spelled <paramref name="word"/>, in any case.</summary>
    private static bool IsWord(Token t, string word) =>
        t.Kind == TokenKind.Ident && string.Equals(t.Raw, word, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Index of the next top-level <c>group by</c>, <c>order by</c> or <c>limit n</c> from
    /// <paramref name="from"/> on, or of the end-of-text token.
    /// </summary>
    private static int FindClauseHead(List<Token> t, int from, bool orderBy = true)
    {
        int depth = 0;
        for (int i = from; i < t.Count; i++)
        {
            switch (t[i].Kind)
            {
                case TokenKind.LParen or TokenKind.LBracket: depth++; continue;
                // Clamped at zero. Unclamped, one closer more than the filter opened drives
                // this permanently negative, every later clause head is skipped, and the
                // whole tail — `group by`, `limit` and all — is handed to the filter as
                // text, where bare words read as free text and nothing errors.
                case TokenKind.RParen or TokenKind.RBracket: if (depth > 0) depth--; continue;
                case TokenKind.Eof: return i;
            }
            if (depth != 0) continue;
            // A clause head only where it can BE one. `limit` is a plausible property name
            // and an ordinary English word, so it heads a clause only in front of a number:
            // `where limit exceeded` and `where Limit = 10` stay filters.
            if (IsWord(t[i], "limit") && t[i + 1].Kind == TokenKind.Number) return i;
            if ((IsWord(t[i], "group") || orderBy && IsWord(t[i], "order")) && IsWord(t[i + 1], "by")) return i;
        }
        return t.Count - 1;
    }

    private sealed class Parser(List<Token> tokens, string source, ConditionPlaces? places = null)
    {
        private readonly List<Token> _t = tokens;
        private int _pos;

        /// <summary>What the query reads. Of spans alone, the fields a span has not are refused where they are read.</summary>
        private QuerySource _source = QuerySource.Events;

        /// <summary>What its subqueries read.</summary>
        private QuerySource _subqueriesRead;

        private Token     Peek(int ahead = 0) => _pos + ahead < _t.Count ? _t[_pos + ahead] : new Token(TokenKind.Eof, "", source.Length);
        private TokenKind Kind(int ahead = 0) => Peek(ahead).Kind;
        private bool      AtWord(string w, int ahead = 0) => IsWord(Peek(ahead), w);

        /// <summary>One entry of the select list: an aggregate, or a field.</summary>
        private readonly record struct Item(GroupValue? Aggregate, SelectColumn? Field, bool Renamed, Token At);

        /// <summary>The list and what follows it, read far enough to know what the text is.</summary>
        public Shape ReadShape()
        {
            _pos = 1;                                // past 'select'
            bool aggregates = false;
            if (!AtStar())
                foreach (var item in ReadSelectList())
                    aggregates |= item.Aggregate is not null;

            bool fromSource = AtWord("from") && Kind(1) == TokenKind.Ident && QuerySources.TryResolve(Peek(1).Raw, out _);
            if (!aggregates) return fromSource ? Shape.Rows : Shape.None;
            return fromSource || AtWord("where") || FindClauseHead(_t, _pos) == _pos && Kind() != TokenKind.Eof
                ? Shape.Aggregation
                : Shape.None;
        }

        public AggregationQuery ParseAggregation() => ParseStatement(aggregatesOnly: true).Aggregation!;

        public QueryStatement ParseStatement(bool aggregatesOnly = false)
        {
            List<Item> items = [];
            int list = _pos + 1;
            if (AtWord("select"))
            {
                _pos++;
                if (!AtStar())
                {
                    items = ReadSelectList();
                    RefuseStrayStar();
                }
                else if (Kind() == TokenKind.Comma) throw StrayStar(Peek());
            }

            int aggregates = items.Count(static i => i.Aggregate is not null);
            if (aggregatesOnly && aggregates == 0)
                throw new FormatException(_t[1].Kind == TokenKind.Ident && TryKind(_t[1].Raw, out _)
                    ? $"'{_t[1].Raw}' needs its argument in parentheses at pos {_t[2].Pos}."
                    : $"Expected count, sum, min, max or avg at pos {_t[1].Pos}, not '{_t[1].Raw}'.");

            bool hasFrom = ReadFrom();
            if (_source != QuerySource.Events)
            {
                if (aggregatesOnly)
                    throw new FormatException($"An aggregation here is of the events alone. {AskForSpans}");
                if (items.Count > 0)
                {
                    // The list stands before the word that says what it is read of: read once more, now that it is known.
                    int after = _pos;
                    _pos  = list;
                    places?.InAggregates.Clear();
                    items = ReadSelectList();
                    _pos  = after;
                }
            }
            string? filterText = ReadWhere(subqueries: !aggregatesOnly);

            if (aggregates == 0)
            {
                if (AtWord("group") && AtWord("by", 1))
                    throw new FormatException(
                        $"'group by' at pos {Peek().Pos} needs an aggregate to select, for example count(*).");
                var fields = items.ConvertAll(static i => i.Field!);
                var order  = ReadOrderBy(fields);
                int rows   = ReadLimit(SelectQuery.DefaultLimit, SelectQuery.MaxLimit);
                ExpectEnd(hasFrom ? "'where', 'order by' or 'limit'" : "'from', 'where', 'order by' or 'limit'");
                return QueryStatement.Of(new SelectQuery
                {
                    Columns = fields, FilterText = filterText, Source = _source, OrderBy = order, Limit = rows,
                }, _subqueriesRead);
            }

            var keys    = ReadGroupBy(items);
            var values  = items.Where(static i => i.Aggregate is not null).Select(static i => i.Aggregate!).ToList();
            var columns = ColumnsOf(items, keys);
            var orderBy = ReadGroupOrder(columns, keys, values);
            int limit   = ReadLimit(AggregationQuery.DefaultLimit, MaxGroups);
            ExpectEnd(hasFrom
                ? "'where', 'group by', 'order by' or 'limit'"
                : "'from', 'where', 'group by', 'order by' or 'limit'");

            // The narrower question where it is one: it has readers and a road of its own. Its least and
            // greatest are of numbers alone, so a table, which has the least text as well, takes the
            // other road for them: 'order by' must not change what a column says.
            var plain = values.ConvertAll(static v => v.AsAggregate());
            if (_source == QuerySource.Events && orderBy.Count == 0 && !plain.Contains(null) && keys.TrueForAll(static k => k.Kind == SelectColumnKind.Property)
                && (aggregatesOnly || !values.Exists(static v => v.Kind is GroupValueKind.Min or GroupValueKind.Max)))
                return QueryStatement.Of(new AggregationQuery
                {
                    Aggregates = plain.ConvertAll(static a => a!),
                    Keys       = keys.ConvertAll(static k => new GroupKeySpec(k.Property, k.Alias)),
                    FilterText = filterText,
                    Limit      = limit,
                }, columns, _subqueriesRead);

            if (aggregatesOnly) throw new FormatException(ConsoleAggregation);
            return QueryStatement.Of(new GroupQuery
            {
                Keys = keys, Values = values, Columns = columns, FilterText = filterText, Source = _source, OrderBy = orderBy, Limit = limit,
            }, _subqueriesRead);
        }

        /// <summary>
        /// The table's columns. A key the list does not name is shown all the same, first: a row that
        /// does not say which group it is answers nothing.
        /// </summary>
        private static List<GroupColumn> ColumnsOf(List<Item> items, List<SelectColumn> keys)
        {
            var columns = new List<GroupColumn>(items.Count + keys.Count);
            var named   = items.ConvertAll(i => i.Field is null ? -1 : KeyOf(i.Field, keys));
            for (int k = 0; k < keys.Count; k++)
                if (!named.Contains(k)) columns.Add(new GroupColumn(IsKey: true, k));
            int value = 0;
            foreach (int key in named)
                columns.Add(key >= 0 ? new GroupColumn(IsKey: true, key) : new GroupColumn(IsKey: false, value++));
            return columns;
        }

        private void ExpectEnd(string clauses)
        {
            if (Kind() != TokenKind.Eof)
                throw new FormatException($"Unexpected '{Peek().Raw}' at pos {Peek().Pos} — expected {clauses}.");
        }

        // ── from / where ──────────────────────────────────────────────────────

        /// <summary>The <c>from</c> clause, when there is one. Without it a query reads the events.</summary>
        private bool ReadFrom()
        {
            if (!AtWord("from")) return false;
            _pos++;
            _source = QuerySources.Read(_t, ref _pos);
            return true;
        }

        /// <summary>
        /// The <c>where</c> clause as written, or null.
        ///
        /// <para>Its end is found BEFORE it is cut out. The filter grammar would otherwise swallow
        /// the clauses after it: a free-text where-clause collects bare words greedily, so
        /// <c>where timeout group by X</c> would search for "group", "by" and "X".</para>
        /// </summary>
        private string? ReadWhere(bool subqueries)
        {
            if (!AtWord("where"))
            {
                places?.WhereGoes = Peek().Pos;
                return null;
            }
            int start = ++_pos;
            _pos = FindClauseHead(_t, start);

            // A plain aggregation has no 'order by', and an alert rule saved before there was one may
            // search for the words: they end the clause only where they cannot be a part of the search.
            if (!subqueries && AtWord("order"))
            {
                int whole = FindClauseHead(_t, start, orderBy: false);
                if (IsFilter(SliceSource(start, whole))) _pos = whole;
            }

            // Nor does it have SQL's null test: the same rule may search for `value is null`, and is checked to be here word
            // for word as it was saved. Beside a comparison the filter's own parser reads the test.
            string text = subqueries ? SliceCondition(start, _pos) : SliceSource(start, _pos);
            if (string.IsNullOrWhiteSpace(text))
                throw new FormatException("'where' needs a filter expression after it.");
            places?.Where = new ConditionPlaces.Condition(_t[start].Pos, text);
            // Report a bad filter here, not mid-scan. A subquery is answered by whoever runs the
            // query, so only a statement run through StatementExecutor may have one.
            string placed = InPlace(text, start);
            if (subqueries)
            {
                var condition = FilterParser.ParseWithSubqueries(placed, _source, isStatement: true);
                CompiledFilter.OfTree(placed, condition);
                _subqueriesRead = FilterScan.SourcesOf(condition);
            }
            else
            {
                // The filter's own refusal says who cannot answer a subquery; here it is known who can.
                try { CompiledFilter.Compile(placed); }
                catch (FormatException) when (HasSubquery(placed)) { throw new FormatException(ConsoleAggregation); }
            }
            return text;
        }

        private static bool HasSubquery(string text)
        {
            try { return FilterScan.HasSubquery(text); }
            catch (FormatException) { return false; }
        }

        private static bool IsFilter(string text)
        {
            try { FilterParser.Parse(text); return true; }
            catch (FormatException) { return false; }
        }

        /// <summary>The original text spanned by a token range — the parser never rewrites the filter.</summary>
        private string SliceSource(int firstToken, int endToken)
        {
            if (firstToken >= _t.Count) return "";
            int start = _t[firstToken].Pos;
            int end   = endToken < _t.Count && _t[endToken].Kind != TokenKind.Eof
                      ? _t[endToken].Pos
                      : source.Length;
            return source[start..Math.Max(start, end)].Trim();
        }

        /// <summary>
        /// A condition as written, but for SQL's <c>is null</c> and <c>is not null</c>, which become a filter's own <c>= null</c>
        /// and <c>!= null</c>. The text goes on to whoever runs the query and is read there as a filter, where the words alone
        /// would be words to search for. Padded, so that a mistake found in it is still where it was written.
        /// </summary>
        private string SliceCondition(int firstToken, int endToken)
        {
            string text = SliceSource(firstToken, endToken);
            char[]? changed = null;
            for (int i = firstToken + 1; i < endToken; i++)
            {
                if (!IsNullTest(_t, i, out bool negated)) continue;
                changed ??= text.ToCharArray();
                int at = _t[i].Pos - _t[firstToken].Pos;
                (changed[at], changed[at + 1]) = negated ? ('!', '=') : ('=', ' ');
                if (negated) changed.AsSpan(_t[i + 1].Pos - _t[firstToken].Pos, "not".Length).Fill(' ');
            }
            return changed is null ? text : new string(changed);
        }

        /// <summary>The condition where it stands in the query, so that a mistake in it is said to be there: a position is
        /// counted from the start of what is parsed.</summary>
        private string InPlace(string condition, int firstToken) => condition.PadLeft(_t[firstToken].Pos + condition.Length);

        // ── select list ───────────────────────────────────────────────────────

        /// <summary>
        /// <c>select *</c>. The lexer has no token for a star — outside a query it is punctuation
        /// around words — so it is looked for in the text between <c>select</c> and what follows, and
        /// there is nothing to step over.
        /// </summary>
        private bool AtStar() => Between(_pos - 1, _pos).Contains('*');

        /// <summary>The source text between the end of one token and the start of the next.</summary>
        private ReadOnlySpan<char> Between(int token, int next)
        {
            int start = _t[token].Pos + _t[token].Raw.Length;
            int end   = _t[next].Pos;
            return start < end ? source.AsSpan(start, end - start) : default;
        }

        /// <summary>
        /// A star anywhere in the select list but alone or in <c>count(* …)</c>. The lexer drops it, so
        /// <c>select Elapsed * 2</c> and <c>select *, UserId</c> would be read as something they do
        /// not say.
        /// </summary>
        private void RefuseStrayStar()
        {
            for (int i = 1; i <= _pos && i < _t.Count; i++)
            {
                if (_t[i - 1].Kind == TokenKind.String) continue;   // its text is not its spelling
                if (!Between(i - 1, i).Contains('*')) continue;
                if (_t[i - 1].Kind == TokenKind.LParen && (_t[i].Kind == TokenKind.RParen || IsWord(_t[i], "where"))) continue;
                throw StrayStar(_t[i]);
            }
        }

        private static FormatException StrayStar(Token after) => new(
            $"'*' before pos {after.Pos} has to stand alone, as in select * from events, or in count(*): " +
            "it is every field there is, and the language has no arithmetic.");

        private List<Item> ReadSelectList()
        {
            var list = new List<Item>(4);
            int aggregates = 0;
            while (true)
            {
                var item = ReadItem();
                list.Add(item);
                // Bounded: every group allocates four arrays sized by the column count, and the
                // group cap is 10 000, so the two multiply. A query string fits about a
                // thousand repetitions of `sum(A),` — enough to commit hundreds of megabytes
                // from one request line.
                if (item.Aggregate is not null && ++aggregates > MaxAggregates)
                    throw new FormatException($"At most {MaxAggregates} columns can be selected.");
                if (list.Count - aggregates > MaxFields)
                    throw new FormatException($"At most {MaxFields} fields can be selected.");
                if (Kind() == TokenKind.Comma) { _pos++; continue; }
                break;
            }
            return list;
        }

        private Item ReadItem()
        {
            var at = Peek();
            if (at.Kind == TokenKind.Ident && Kind(1) == TokenKind.LParen)
            {
                var aggregate = ReadAggregate();
                return new Item(aggregate, null, Renamed: false, at);
            }
            var field = ReadField("select");
            string alias = ReadAlias(field.Alias, out bool renamed);
            return new Item(null, renamed ? Named(field, alias) : field, renamed, at);
        }

        /// <summary>A property, <c>fromJson(P).path</c> or <c>fromXml(P, 'xpath')</c>, under its own spelling.</summary>
        private SelectColumn ReadField(string clause)
        {
            var at    = Peek();
            int start = _pos;
            switch (at.Kind)
            {
                case TokenKind.FromJson:
                {
                    var (property, path) = FilterParser.ReadJsonSourceAt(_t, ref _pos, _source);
                    return new SelectColumn
                    {
                        Kind = SelectColumnKind.Json, Property = property, JsonPath = path, Alias = SliceSource(start, _pos),
                    };
                }
                case TokenKind.FromXml:
                {
                    var (property, xpath) = FilterParser.ReadXmlSourceAt(_t, ref _pos, _source);
                    return new SelectColumn
                    {
                        Kind = SelectColumnKind.Xml, Property = property, XPath = xpath, Alias = SliceSource(start, _pos),
                    };
                }
                case TokenKind.Ident or TokenKind.LBracket:
                {
                    string path = FilterParser.ReadPathAt(_t, ref _pos, _source);
                    return new SelectColumn
                    {
                        Kind = SelectColumnKind.Property, Property = path, Alias = PropertyPath.ToDisplay(path),
                    };
                }
                default:
                    throw NotAProperty(at, clause);
            }
        }

        private static SelectColumn Named(SelectColumn field, string alias) => new()
        {
            Kind = field.Kind, Property = field.Property, JsonPath = field.JsonPath, XPath = field.XPath, Alias = alias,
        };

        /// <summary>
        /// A property named after one of the language's functions — Bucket, Values, Keys, Length,
        /// Replace — lexes as that keyword wherever it appears, which is the same wart that stops
        /// <c>Values = 5</c> being written. The bracket form is the way out of it, and it is worth
        /// naming here rather than leaving the user to discover that their column is unusable.
        /// </summary>
        private static FormatException NotAProperty(Token at, string clause) => new(
            IsFunctionName(at)
                ? $"'{at.Raw}' at pos {at.Pos} is the name of a function in this language. " +
                  $"Write ['{at.Raw}'] to {clause} a property of that name."
                : at.Kind == TokenKind.Eof
                    ? $"Expected a property to {clause} at pos {at.Pos}."
                    : $"Expected a property to {clause} at pos {at.Pos}, not '{at.Raw}'.");

        /// <summary>
        /// One aggregate: a name, and in parentheses what to read and, if it says so, of which events —
        /// <c>first(Body where has(Url))</c>.
        /// </summary>
        private GroupValue ReadAggregate(bool named = true)
        {
            int start   = _pos;
            var nameTok = Peek();
            if (nameTok.Kind != TokenKind.Ident || !TryKind(nameTok.Raw, out var kind))
                throw new FormatException(
                    $"Expected count, sum, min, max or avg at pos {nameTok.Pos}, not '{nameTok.Raw}' " +
                    "(p50, p90, p95 and p99 are percentiles; first, last and list take a value from the events of a group).");
            _pos++;

            if (Kind() != TokenKind.LParen)
                throw new FormatException($"'{nameTok.Raw}' needs its argument in parentheses at pos {Peek().Pos}.");
            _pos++;

            SelectColumn? field = null;
            bool conditional = AtWord("where") && !AtPropertyNamedWhere(kind);
            if (Kind() != TokenKind.RParen && !conditional)
            {
                if (Kind() is TokenKind.FromJson or TokenKind.FromXml && Kind(1) == TokenKind.LParen)
                    field = ReadField(nameTok.Raw);
                else
                {
                    int before = _pos;
                    string property = FilterParser.ReadPathAt(_t, ref _pos, _source);
                    if (_pos == before)
                        throw new FormatException($"Expected a property inside {nameTok.Raw}() at pos {Peek().Pos}.");
                    field = new SelectColumn
                    {
                        Kind = SelectColumnKind.Property, Property = property, Alias = PropertyPath.ToDisplay(property),
                    };
                }
                conditional = AtWord("where");
            }
            // count() and count(*) are the same call: '*' is one of the characters the lexer
            // drops, so by the time we see the token list they are indistinguishable. Both are
            // accepted and mean "every event in the group".
            else if (kind != GroupValueKind.Count)
            {
                throw new FormatException($"{nameTok.Raw}() needs a property to work on, at pos {Peek().Pos}.");
            }

            CompiledFilter? where = null;
            if (conditional)
            {
                int condition = ++_pos;
                _pos = ClosingParenthesis(condition);
                string text = SliceCondition(condition, _pos);
                if (text.Length == 0) throw new FormatException($"'where' inside {nameTok.Raw}() needs a filter expression after it.");
                places?.InAggregates.Add(new ConditionPlaces.Condition(_t[condition].Pos, text));
                where = CompiledFilter.OfTree(text, FilterParser.ParseCondition(InPlace(text, condition), _source));
            }

            if (Kind() != TokenKind.RParen)
                throw new FormatException($"Expected ')' at pos {Peek().Pos}.");
            _pos++;

            string alias = field is null && where is null ? "count"
                : where is null && field!.Kind == SelectColumnKind.Property ? $"{nameTok.Raw.ToLowerInvariant()}({field.Alias})"
                : SliceSource(start, _pos);
            return new GroupValue { Kind = kind, Field = field, Where = where, Alias = named ? ReadAlias(alias, out _) : alias };
        }

        /// <summary>
        /// At a property that is called Where, and not at the word before a condition: what follows it is
        /// the rest of a path and the end of the argument. <c>sum(Where['x'])</c> is one, and
        /// <c>count(where ['1'].ServiceId = 9)</c> is not.
        /// </summary>
        private bool AtPropertyNamedWhere(GroupValueKind kind)
        {
            int end = _pos;
            try { FilterParser.ReadPathAt(_t, ref end); }
            catch (FormatException) { return false; }
            return _t[end].Kind == TokenKind.RParen || kind != GroupValueKind.Count && IsWord(_t[end], "where");
        }

        /// <summary>Index of the parenthesis that closes the one before <paramref name="from"/>, or of the end.</summary>
        private int ClosingParenthesis(int from)
        {
            int depth = 0;
            for (int i = from; i < _t.Count; i++)
                switch (_t[i].Kind)
                {
                    case TokenKind.LParen: depth++; break;
                    case TokenKind.RParen: if (depth-- == 0) return i; break;
                }
            return _t.Count - 1;
        }

        /// <summary>One of the five that no text but a query has before a parenthesis; <c>first(</c> and <c>list(</c> are in any code.</summary>
        internal static bool IsPlainAggregateName(string word) => TryKind(word, out var kind) && kind <= GroupValueKind.Avg;

        /// <summary>A token the LEXER turned into one of the language's function keywords.</summary>
        private static bool IsFunctionName(Token t) => t.Kind is not (
            TokenKind.Ident or TokenKind.String or TokenKind.Number
            or TokenKind.True or TokenKind.False or TokenKind.Null
            or TokenKind.And or TokenKind.Or or TokenKind.Not or TokenKind.In or TokenKind.Like
            or TokenKind.Eq or TokenKind.Ne or TokenKind.Lt or TokenKind.Le or TokenKind.Gt or TokenKind.Ge
            or TokenKind.LParen or TokenKind.RParen or TokenKind.LBracket or TokenKind.RBracket
            or TokenKind.Comma or TokenKind.Dot or TokenKind.AnyElement or TokenKind.Eof);

        private static bool TryKind(string word, out GroupValueKind kind)
        {
            switch (word.ToLowerInvariant())
            {
                case "count": kind = GroupValueKind.Count; return true;
                case "sum":   kind = GroupValueKind.Sum;   return true;
                case "min":   kind = GroupValueKind.Min;   return true;
                case "max":   kind = GroupValueKind.Max;   return true;
                case "avg":   kind = GroupValueKind.Avg;   return true;
                case "p50":   kind = GroupValueKind.P50;   return true;
                case "p90":   kind = GroupValueKind.P90;   return true;
                case "p95":   kind = GroupValueKind.P95;   return true;
                case "p99":   kind = GroupValueKind.P99;   return true;
                case "first": kind = GroupValueKind.First; return true;
                case "last":  kind = GroupValueKind.Last;  return true;
                case "list":  kind = GroupValueKind.List;  return true;
                default:      kind = default;              return false;
            }
        }

        // ── group by ──────────────────────────────────────────────────────────

        /// <summary>
        /// The keys, and with them the fields the select list names beside its aggregates. SQL has
        /// the key written in both places; here it is a column of the answer either way, so naming it
        /// adds nothing but a name for it, and naming anything else is a mistake.
        /// </summary>
        private List<SelectColumn> ReadGroupBy(List<Item> items)
        {
            var keys    = new List<SelectColumn>(2);
            var renamed = new List<bool>(2);
            if (AtWord("group"))
            {
                if (!AtWord("by", 1))
                    throw new FormatException($"Expected 'by' after 'group' at pos {Peek(1).Pos}.");
                _pos += 2;

                while (true)
                {
                    var key = ReadField("group by");
                    // A name the select list gave comes first, as in SQL and as in `order by`.
                    if (key.Kind == SelectColumnKind.Property)
                        key = items.Find(i => i.Renamed && string.Equals(i.Field?.Alias, key.Alias, StringComparison.Ordinal)).Field ?? key;

                    string alias = ReadAlias(key.Alias, out bool named);
                    keys.Add(Named(key, alias));
                    renamed.Add(named);

                    if (keys.Count > MaxGroupKeys)
                        throw new FormatException($"At most {MaxGroupKeys} keys can be grouped by.");
                    if (Kind() == TokenKind.Comma) { _pos++; continue; }
                    break;
                }
            }

            foreach (var item in items)
            {
                if (item.Field is not { } field) continue;
                int key = KeyOf(field, keys);
                if (key < 0)
                    throw new FormatException(
                        $"'{field.Alias}' at pos {item.At.Pos} is neither an aggregate nor a property the query groups by. " +
                        "first(…) takes its value from one event of the group.");
                if (item.Renamed && !renamed[key]) keys[key] = Named(keys[key], field.Alias);
            }
            return keys;
        }

        private static int KeyOf(SelectColumn field, List<SelectColumn> keys) =>
            keys.FindIndex(k => k.ReadsSameAs(field)
                                || k.Kind == SelectColumnKind.Property && field.Kind == SelectColumnKind.Property
                                && IsSameBuiltin(k.Property, field.Property));

        /// <summary>One header field under either spelling: <c>Level</c> is <c>@l</c>.</summary>
        private static bool IsSameBuiltin(string a, string b) =>
            BuiltinFields.TryResolve(a, out var fa) && BuiltinFields.TryResolve(b, out var fb) && fa == fb;

        // ── order by ──────────────────────────────────────────────────────────

        /// <summary>What the rows of a grouped table are ordered by: its columns, by name or as they were written.</summary>
        private List<GroupOrder> ReadGroupOrder(List<GroupColumn> columns, List<SelectColumn> keys, List<GroupValue> values) =>
            ReadOrder(
                () =>
                {
                    var at    = Peek();
                    int start = _pos;
                    int found;
                    if (at.Kind == TokenKind.Ident && Kind(1) == TokenKind.LParen)
                    {
                        var value = ReadAggregate(named: false);
                        found = columns.FindIndex(c => !c.IsKey && values[c.Index].ReadsSameAs(value));
                    }
                    else
                    {
                        var field = ReadField("order by");
                        found = field.Kind != SelectColumnKind.Property ? -1 : columns.FindIndex(c =>
                            string.Equals(c.IsKey ? keys[c.Index].Alias : values[c.Index].Alias, field.Alias, StringComparison.Ordinal));
                        if (found < 0 && KeyOf(field, keys) is >= 0 and var key)
                            found = columns.FindIndex(c => c.IsKey && c.Index == key);
                    }
                    return found >= 0 ? found : throw new FormatException(
                        $"'{SliceSource(start, _pos)}' at pos {at.Pos} is not a column of this table: " +
                        "'order by' takes what the query selects or groups by.");
                },
                static (column, descending) => new GroupOrder(column, descending));

        private List<OrderKeySpec> ReadOrderBy(List<SelectColumn> fields) =>
            ReadOrder(
                () =>
                {
                    var column = ReadField("order by");
                    // A name the select list gave comes first, as in SQL: `… as code … order by code`.
                    return column.Kind != SelectColumnKind.Property ? column
                        : fields.Find(f => string.Equals(f.Alias, column.Alias, StringComparison.Ordinal)) ?? column;
                },
                static (column, descending) => new OrderKeySpec(column, descending));

        private List<TOrder> ReadOrder<TKey, TOrder>(Func<TKey> readKey, Func<TKey, bool, TOrder> make)
        {
            var keys = new List<TOrder>(2);
            if (!AtWord("order")) return keys;
            if (!AtWord("by", 1))
                throw new FormatException($"Expected 'by' after 'order' at pos {Peek(1).Pos}.");
            _pos += 2;

            while (true)
            {
                var  key        = readKey();
                bool descending = AtWord("desc");
                if (descending || AtWord("asc")) _pos++;
                keys.Add(make(key, descending));

                if (keys.Count > MaxOrderKeys)
                    throw new FormatException($"At most {MaxOrderKeys} keys can be ordered by.");
                if (Kind() == TokenKind.Comma) { _pos++; continue; }
                return keys;
            }
        }

        // ── as / limit ────────────────────────────────────────────────────────

        private string ReadAlias(string fallback, out bool renamed)
        {
            renamed = AtWord("as");
            if (!renamed) return fallback;
            _pos++;
            var tok = Peek();
            if (tok.Kind is not (TokenKind.Ident or TokenKind.String))
                throw new FormatException($"Expected a name after 'as' at pos {tok.Pos}.");
            _pos++;
            return tok.Raw;
        }

        private int ReadLimit(int fallback, int max)
        {
            if (!AtWord("limit")) return fallback;
            _pos++;
            var tok = Peek();
            if (tok.Kind != TokenKind.Number || !int.TryParse(tok.Raw, out int n) || n <= 0)
                throw new FormatException($"'limit' needs a positive whole number at pos {tok.Pos}.");
            _pos++;
            return Math.Min(n, max);
        }
    }
}
