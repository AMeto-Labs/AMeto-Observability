using System.Globalization;
using System.Text;
using Ameto.Core;
using Ameto.Mcp.Masking;
using Ameto.Query.Filtering;

namespace Ameto.Mcp.Tools;

/// <summary>
/// What stands between a filter the AI wrote and the query engine.
///
/// <para><b>A filter is a question, and a question can be about a hidden value.</b>
/// <c>CardNumber like '4400%'</c> returns no card number — and tells, by whether anything came
/// back, that one starts with 4400; a few hundred such questions spell the number out. So a
/// field whose value never leaves as stored may be tested for equality only (<c>=</c>,
/// <c>!=</c>, <c>in</c>, <c>has()</c>): against a token from an earlier answer, or against a
/// value the person already has.</para>
///
/// <para><b>The filter that runs is written from a tree, never edited as text.</b> A filter is
/// parsed as it was written; the tree is judged; a token is replaced by the value it stands for
/// only where it is the operand of <c>=</c>, <c>!=</c> or <c>in</c>; and the text the engine is
/// given is written out from that tree and read back, and has to come back as the same tree.
/// An earlier version replaced tokens in the text with a regular expression, after the check:
/// a token inside another string moved the quotes, and what ran was a filter nobody had
/// checked. There is no text substitution here any more, and no place for one.</para>
///
/// <para><b>What a filter may be built from is a list, and the list is short.</b> The engine
/// has several dozen functions, and more than one of them reads a value by a road a field rule
/// does not name — <c>toJson(Customer)</c> reads <c>Customer.Iin</c>, <c>elementAt</c> reads a
/// child by a key given as an argument. A construct not on the list is refused rather than
/// guessed at; adding one means deciding which values it reads.</para>
///
/// <para><b>Plain words search the message template and the exception</b>, not the property
/// values. On the Logs page they search everything; here that would make every hidden value
/// answerable one substring at a time.</para>
/// </summary>
internal static class FilterGuard
{
    /// <summary>The service the AI's own calls are logged under; no AI query returns its events unless a profile names it.</summary>
    public const string AuditService = ReservedServices.AiAudit;

    /// <summary>The longest filter or query a call may carry: what the record of calls keeps whole.</summary>
    public const int MaxFilterChars = 4_000;

    /// <summary>
    /// How deep a filter may nest — each parenthesis is a level, and so is each <c>not</c>. The
    /// parser and everything after it walk a filter by recursion, and a filter is text from
    /// outside: without a limit, a few thousand opening parentheses are a stack no thread has.
    /// Far under the engine's own limit (100, counted the same way), so that the text written
    /// for the engine — which can need one level more than was asked, to keep the profile's
    /// scope outside an <c>or</c> — is never the one the engine refuses.
    /// </summary>
    public const int MaxNesting = 32;

    /// <summary>The most plain words one search takes: each is three tests on every event read.</summary>
    public const int MaxWords = 24;

    private const string Service = "@service", Level = "@l", Template = "@mt", TraceId = "@tr";
    private static readonly string ExceptionMessage = "@x" + PropertyPath.Separator + "message";
    private static readonly string ExceptionType    = "@x" + PropertyPath.Separator + "type";

    /// <summary>
    /// A filter as a tree ready to be written out for the engine — tokens resolved, plain words
    /// turned into predicates — or the sentence that says why it will not run. A filter that was
    /// empty is ready and has no tree.
    /// </summary>
    internal sealed record Prepared(FilterNode? Node, string? Error, RefusalKind Kind = RefusalKind.None)
    {
        /// <summary>The filter cannot be read: it does not parse, or it uses what a filter here may not.</summary>
        public static Prepared Unreadable(string error) => new(null, error, RefusalKind.Input);

        /// <summary>The filter reads well and asks what the masking rules do not answer.</summary>
        public static Prepared Hidden(string error) => new(null, error, RefusalKind.Masking);

        /// <summary>The filter asks about what the profile does not see.</summary>
        public static Prepared OutOfScope(string error) => new(null, error, RefusalKind.Scope);

        public static readonly Prepared Nothing = new(null, null);
    }

    /// <summary>
    /// What the conditions of one query are judged by: the rules of the source each is asked of, the services the profile
    /// reads — null or empty for all of them —, and the events and spans it is let through to.
    /// </summary>
    /// <param name="Of">The policy of a source (<see cref="MaskingPolicy.ForTable"/>); null where nothing but the events is asked.</param>
    /// <param name="Within">
    /// The condition of a subquery — null for none — held to what the subquery may be asked of, by what it reads
    /// (<see cref="Narrowed"/>); without it there may be no subquery.
    /// </param>
    internal sealed record Terms(
        MaskingPolicy Policy, TokenVault Vault, IReadOnlyList<string>? Services,
        Func<QuerySource, MaskingPolicy>? Of = null, Func<FilterNode?, QuerySource, FilterNode?>? Within = null)
    {
        /// <summary>A token is judged, and then left as it is written: for the text of a filter that is kept, as the AI is shown it.</summary>
        public bool LeavesTokens { get; init; }

        public MaskingPolicy PolicyOf(QuerySource source) =>
            Of is not null ? Of(source) : source == QuerySource.Events ? Policy : throw new InvalidOperationException("Spans are read here by no rules.");
    }

    /// <summary>A <c>select …</c> query ready to run, or the sentence that says why it will not.</summary>
    internal sealed record PreparedQuery(AggregationQuery? Query, string? Error, RefusalKind Kind = RefusalKind.None);

    // ── Search filters ────────────────────────────────────────────────────────

    /// <summary>
    /// Parses and judges a search filter, and resolves its tokens. An empty filter is ready as it is.
    /// <paramref name="services"/> are the services the asking profile reads — null or empty for
    /// all of them: a token is compared only where its value is hidden in every one of those.
    /// </summary>
    public static Prepared Prepare(string? filter, MaskingPolicy policy, TokenVault vault, IReadOnlyList<string>? services = null)
    {
        int words = 0;
        return Prepare(filter, QuerySource.Events, new Terms(policy, vault, services), ref words);
    }

    /// <summary>
    /// The same for a condition of a whole query (<see cref="QueryGuard"/>), which may be asked of spans. The plain words of
    /// all the conditions of one query are counted together, in <paramref name="words"/>.
    /// </summary>
    internal static Prepared Prepare(string? filter, QuerySource source, Terms terms, ref int words)
    {
        if (string.IsNullOrWhiteSpace(filter)) return Prepared.Nothing;
        filter = filter.Trim();
        if (filter.Length > MaxFilterChars)
            return Prepared.Unreadable($"The filter is {filter.Length} characters long; a call may carry at most {MaxFilterChars}.");
        if (TooDeep(filter))
            return Prepared.Unreadable($"The filter nests parentheses more than {MaxNesting} deep.");

        try
        {
            if (AggregationParser.TryParse(filter, out _))
                return Prepared.Unreadable("This is an aggregation: ask logs_aggregate for it.");
        }
        catch (Exception e)
        {
            return Prepared.Unreadable($"Invalid aggregation: {Said(e)}");
        }

        FilterNode root;
        try { root = Read(filter, source); }
        catch (Exception e)
        {
            return Prepared.Unreadable($"Invalid filter: {Said(e)}");
        }

        if (root is MatchAllNode) return Prepared.Nothing;
        var judged = Judged(root, source, terms, ref words);
        if (judged.Node is not { } ready) return judged;

        // Counted on the tree, where a 'not' can be counted exactly: the parentheses of the
        // text are counted before it is parsed (TooDeep), a 'not' stacks only on the 'not's
        // and groups it stands in, which the text alone does not say.
        if (WrittenDepth(ready) > MaxNesting)
            return Prepared.Unreadable($"The filter nests more than {MaxNesting} levels deep: each parenthesis and each 'not' is a level. Simplify the grouping.");
        return Writable(judged, ready, source);
    }

    /// <summary>
    /// The same of a filter that is kept and has been read, as <see cref="TraceGuard.PrepareParsed"/>: how long it may be and how
    /// deep is asked of what a call carries, and a rule has the services of its profile written into it besides.
    /// </summary>
    internal static Prepared PrepareParsed(FilterNode root, MaskingPolicy policy, TokenVault vault, IReadOnlyList<string>? services)
    {
        if (root is MatchAllNode) return Prepared.Nothing;
        var judged = Judged(root, policy, vault, services);
        return judged.Node is { } ready ? Writable(judged, ready, QuerySource.Events) : judged;
    }

    /// <summary>
    /// Written out once here, so that a filter called ready is one that can be run: a value the language has no spelling for is
    /// found now, and said to the caller, rather than when the answer is being put together.
    /// </summary>
    private static Prepared Writable(Prepared judged, FilterNode ready, QuerySource source)
    {
        try { Write(ready, source); }
        catch (InvalidOperationException)
        {
            return Prepared.Unreadable("The filter holds a name or a value this server cannot pass on exactly as written. Write it more simply.");
        }
        return judged;
    }

    /// <summary>
    /// The judgement of a tree that is already parsed: the tree that may run, or the refusal.
    /// Whatever the tree holds that the guard was not taught is refused — which is what the
    /// tests hold every node type of the language to.
    /// </summary>
    internal static Prepared Judged(FilterNode root, MaskingPolicy policy, TokenVault vault, IReadOnlyList<string>? services = null)
    {
        int words = 0;
        return Judged(root, QuerySource.Events, new Terms(policy, vault, services), ref words);
    }

    private static Prepared Judged(FilterNode root, QuerySource source, Terms terms, ref int words)
    {
        var judge = new Judge(terms, source) { Words = words };
        var ready = judge.Visit(root);
        words = judge.Words;
        return ready is not null ? new Prepared(ready, null) : judge.Refusal!;
    }

    /// <summary>A filter's text as its tree, read and compiled as the engine will. A subquery in it is a node like any other.</summary>
    internal static FilterNode Read(string filter, QuerySource source)
    {
        var root = FilterParser.ParseWithSubqueries(filter, source);
        CompiledFilter.OfTree(filter, root);
        return root;
    }

    /// <summary>What the parser says of a mistake, with the tool that answers in the place of the server's own endpoint.</summary>
    internal static string Said(Exception e) =>
        e.Message
            .Replace(AggregationParser.AskConsole, $"{BuiltInTools.Query} answers it, where the profile has that tool.", StringComparison.Ordinal)
            .Replace(AggregationParser.AskForSpans, AskForSpans, StringComparison.Ordinal);

    private const string AskForSpans =
        $"{BuiltInTools.TracesSearch} finds spans and {BuiltInTools.TracesFields} lists what they carry, where the profile has those tools.";

    /// <summary>
    /// Said of a query that reads spans, itself or in a subquery, to a profile without <see cref="BuiltInTools.TracesSearch"/>:
    /// a profile is given the logs and the traces apart.
    /// </summary>
    internal const string EventsOnly = $"This profile reads from events alone. {AskForSpans} With {BuiltInTools.TracesSearch}, {BuiltInTools.Query} reads spans too.";

    /// <summary>
    /// How deep <see cref="Write"/> nests a tree: a level for each <c>not</c>, and for each
    /// <c>and</c> or <c>or</c> that has to be put in parentheses because it stands inside
    /// another. A chain of one operator is written flat and adds nothing however long it is,
    /// and its left spine is walked by a loop — so this recurses only as deep as the nesting
    /// it measures.
    /// </summary>
    internal static int WrittenDepth(FilterNode node)
    {
        switch (node)
        {
            case AndNode or OrNode:
            {
                bool and = node is AndNode;
                int deepest = 0;
                for (FilterNode at = node; ; )
                {
                    var (left, right) = at is AndNode a ? (a.Left, a.Right) : (((OrNode)at).Left, ((OrNode)at).Right);
                    deepest = Math.Max(deepest, MemberDepth(right));
                    if (and ? left is AndNode : left is OrNode) { at = left; continue; }
                    return Math.Max(deepest, MemberDepth(left));
                }
            }
            case NotNode not:             return 1 + MemberDepth(not.Operand);
            case InSubqueryNode subquery: return 1 + MemberDepth(subquery.Where);
            default:                      return 0;
        }

        // A member of a chain or the operand of a 'not': in parentheses when it is a pair itself.
        static int MemberDepth(FilterNode member) => WrittenDepth(member) + (member is AndNode or OrNode ? 1 : 0);
    }

    /// <summary>
    /// True when parentheses or brackets outside string literals nest deeper than
    /// <see cref="MaxNesting"/>. Asked of the text before it is parsed, which is what keeps the
    /// parser's own recursion short; a <c>not</c> is a level too, and is counted on the parsed
    /// tree (<see cref="WrittenDepth"/>), where it can be counted exactly.
    /// </summary>
    internal static bool TooDeep(ReadOnlySpan<char> text)
    {
        const char quote = '\'', escape = '\\';
        int depth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == quote)
            {
                // A string literal, skipped as the lexer reads one: a backslash takes the next
                // character with it, and two quotes are one.
                for (i++; i < text.Length; i++)
                {
                    if (text[i] == escape && i + 1 < text.Length) { i++; continue; }
                    if (text[i] != quote) continue;
                    if (i + 1 < text.Length && text[i + 1] == quote) { i++; continue; }
                    break;
                }
            }
            else if (c is '(' or '[') { if (++depth > MaxNesting) return true; }
            else if (c is ')' or ']') depth = Math.Max(0, depth - 1);
        }
        return false;
    }

    /// <summary>
    /// The same for a <c>select …</c> query, narrowed to what the profile may see. The columns
    /// and keys are the query's as written; only the where-clause is rebuilt — judged like a
    /// filter and joined to the profile's scope — so nothing a token stands for can reach a
    /// column heading. An aggregate other than a count may not be taken over a hidden field:
    /// <c>min(CardNumber)</c> is the card number.
    ///
    /// <para>Over a field that is not hidden, <c>sum</c>, <c>min</c>, <c>max</c> and <c>avg</c>
    /// take the values that are measurements and leave out the ones a search would hide
    /// (<see cref="MaskingPolicy.AdmitsToAggregate"/>); what was left out is counted in
    /// <paramref name="leftOut"/>, for the answer to say so.</para>
    /// </summary>
    public static PreparedQuery PrepareAggregation(
        string? text, MaskingPolicy policy, TokenVault vault, McpProfile profile, MaskStats? leftOut = null)
    {
        static PreparedQuery Refused(string error, RefusalKind kind = RefusalKind.Input) => new(null, error, kind);

        if (string.IsNullOrWhiteSpace(text))
            return Refused("'query' is empty. Example: select count(*) where @l = 'Error' group by @service");
        if (text.Length > MaxFilterChars)
            return Refused($"The query is {text.Length} characters long; a call may carry at most {MaxFilterChars}.");
        if (TooDeep(text))
            return Refused($"The query nests parentheses more than {MaxNesting} deep.");

        AggregationQuery asWritten;
        try { asWritten = AggregationParser.Parse(text); }
        catch (Exception e) { return Refused($"Invalid aggregation: {Said(e)}"); }

        var where    = Prepare(asWritten.FilterText, policy, vault, profile.Services);
        var measured = Measured(asWritten, where.Error is null ? Compose(where.Node, profile) : null, policy, profile, leftOut);
        return measured.Error is not null || where.Error is null ? measured : Refused(where.Error, where.Kind);
    }

    /// <summary>A built-in field that is text a service wrote: it goes past the detectors, as it does in a search.</summary>
    internal static bool IsWrittenText(BuiltinField field) =>
        field is BuiltinField.MessageTemplate or BuiltinField.ExceptionMessage or BuiltinField.ExceptionStack or BuiltinField.InnerExceptionMessage;

    /// <summary>
    /// Whether an answer always has the field's values as they are stored. Rows with the same first number come in the
    /// order of their keys where every key is such a field, and by the newest event of each group where one is not
    /// (<see cref="AggregationQuery.TiesByKey"/>).
    /// </summary>
    internal static bool IsShownAsStored(string property) =>
        BuiltinFields.TryResolve(property, out var field) && !IsWrittenText(field);

    /// <summary>
    /// The aggregation as it may run: over the events <paramref name="filter"/> lets through, which is judged already,
    /// and with no aggregate but a count over a hidden field.
    /// </summary>
    internal static PreparedQuery Measured(
        AggregationQuery asWritten, string? filter, MaskingPolicy policy, McpProfile profile, MaskStats? leftOut)
    {
        // The aggregates over a field a rule keeps as stored in every service: of those every
        // value is taken, as every value of them is shown.
        HashSet<AggregateSpec>? kept = null;
        // The first aggregate over each property: a value that is left out is left out of every
        // aggregate over its property, and is one value — counted where the first of them asks.
        var firstOfProperty = new HashSet<AggregateSpec>(ReferenceEqualityComparer.Instance);
        var properties      = new HashSet<string>(StringComparer.Ordinal);
        foreach (var aggregate in asWritten.Aggregates)
        {
            if (aggregate.Property is not { } property || aggregate.Kind == AggregateKind.Count) continue;
            if (IsHidden(policy, property, profile.Services))
                return new PreparedQuery(null, $"{PropertyPath.ToDisplay(property)} is a hidden field: it can be counted, not summed, averaged or ranged.",
                                         RefusalKind.Masking);
            if (!BuiltinFields.TryResolve(property, out _) && policy.KeepsEverywhere(RulePath(property), profile.Services))
                (kept ??= new HashSet<AggregateSpec>(ReferenceEqualityComparer.Instance)).Add(aggregate);
            if (properties.Add(property)) firstOfProperty.Add(aggregate);
        }

        // The keys the rules judge, and how each is shown.
        var ruled = asWritten.Keys.Where(static key => !BuiltinFields.TryResolve(key.Property, out _)).ToList();
        var forms = ruled.Count == 0 ? null : KeyForms.For(new RowKinds(policy, ofEvents: policy, ofSpans: null, profile.Services));   // spans are never read so
        var shown = new Dictionary<GroupKeySpec, KeyForms.Key>(ReferenceEqualityComparer.Instance);
        if (forms is not null)
            foreach (var key in ruled) shown.TryAdd(key, forms.Of(RulePath(key.Property)));

        var counted = leftOut ?? new MaskStats();
        return new PreparedQuery(new AggregationQuery
        {
            Aggregates = asWritten.Aggregates,
            Keys       = asWritten.Keys,
            FilterText = filter,
            Limit      = Math.Clamp(asWritten.Limit, 1, 200),
            TiesByKey  = asWritten.Keys.All(static key => IsShownAsStored(key.Property)),
            Apart      = forms is null ? null : (key, text, service) => shown.TryGetValue(key, out var form) ? form.In(ofSpan: false, service, text) : null,
            // Which stored values a sum, a minimum, a maximum or an average is made of: the
            // measurements. Not a text that reads as a number — an identifier, more often than
            // not — and not a number a search would hide. Masking the RESULT covers one value;
            // it does not cover the sum of two.
            Admits     = (aggregate, value) => kept?.Contains(aggregate) == true
                                                || policy.AdmitsToAggregate(value, firstOfProperty.Contains(aggregate) ? counted : null),
        }, null);
    }

    // ── What a profile may see ────────────────────────────────────────────────

    /// <summary>
    /// The text the engine runs: the prepared filter, the service the call named, and the
    /// profile's scope — its services, or, for a profile that sees every service, everything
    /// but the AI's own audit trail.
    /// </summary>
    /// <param name="source">What the filter is asked of.</param>
    public static string Compose(FilterNode? prepared, McpProfile profile, string? service = null, QuerySource source = QuerySource.Events)
    {
        // One chain, leaning left: the filter, then the service, then the scope. Written out it
        // is `… and @service = '…' and @service in […]`, with the filter in parentheses when it
        // is an `or` — and that it reads back as exactly this is checked, like everything Write
        // writes: a scope that an `or` could slip out from under would be a different tree.
        FilterNode? node = prepared;
        if (service is not null) node = node is null ? Equal(Service, service) : new AndNode(node, Equal(Service, service));
        return Write(Narrowed(node, profile, source), source);
    }

    /// <summary>A condition, or none, held to the rows of a source a profile may see.</summary>
    internal static FilterNode Narrowed(FilterNode? condition, McpProfile profile, QuerySource source)
    {
        var scope = ScopeOf(profile, source);
        return condition is null ? scope : new AndNode(condition, scope);
    }

    /// <summary>
    /// The rows of a source a profile may see, as a condition. Of the events that stand in a table beside spans, not one that
    /// carries a property called as a field of a span's own: <c>@name</c> would be the span's name in one row and in the next
    /// a value a service logged, which other rules are for.
    /// </summary>
    internal static FilterNode ScopeOf(McpProfile profile, QuerySource source = QuerySource.Events)
    {
        FilterNode services = profile.Services.Count == 0
            ? new CompareNode(Service, CompareOp.Ne, AuditService)
            : new InNode(Service, [.. profile.Services]);
        return source is QuerySource.Events or QuerySource.Spans ? services : new AndNode(services, NoEventCalledAsASpan);
    }

    // A span has no level, and every event has one.
    private static readonly FilterNode NoEventCalledAsASpan = new NotNode(new AndNode(
        new HasNode("@l"), SpanFields.All.Select(static name => (FilterNode)new HasNode(name)).Aggregate(static (one, next) => new OrNode(one, next))));

    /// <summary><c>property = 'value'</c>, as a node.</summary>
    public static FilterNode Equal(string property, string value) => new CompareNode(property, CompareOp.Eq, value);

    /// <summary>The events of one trace.</summary>
    public static FilterNode InTrace(string traceId) => Equal(TraceId, traceId);

    /// <summary>The events that carry an exception.</summary>
    public static FilterNode HasException() => new HasNode("@x");

    /// <summary>True when the profile may ask about <paramref name="service"/> by name.</summary>
    public static bool MaySee(McpProfile profile, string service) => profile.Services.Count == 0
        ? !service.Equals(AuditService, StringComparison.OrdinalIgnoreCase)
        : profile.SeesService(service);

    /// <summary>True when the profile may be shown this event at all.</summary>
    public static bool InScope(McpProfile profile, LogEvent ev) => profile.Services.Count == 0
        ? !string.Equals(ev.ServiceName, AuditService, StringComparison.OrdinalIgnoreCase)
        : profile.SeesService(ev.ServiceName);

    /// <summary><paramref name="value"/> as a string literal of the filter language.</summary>
    public static string Quote(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        WriteString(sb, value);
        return sb.ToString();
    }

    /// <summary>
    /// A number as the filter language spells one: digits and a point, never an exponent — the
    /// lexer has no reading of <c>1E-05</c>. Null for a value that is not a finite number.
    /// </summary>
    public static string? NumberLiteral(string text)
    {
        var sb = new StringBuilder(24);
        return TryNumber(text, out object? number) && TryWriteNumber(sb, number!) ? sb.ToString() : null;
    }

    /// <summary>
    /// True when a path names a field whose value never leaves as stored in some event a profile
    /// that reads <paramref name="services"/> can be shown (null or empty: every service). A
    /// built-in field is never one.
    /// </summary>
    public static bool IsHidden(MaskingPolicy policy, string encodedPath, IReadOnlyList<string>? services = null) =>
        !BuiltinFields.TryResolve(encodedPath, out _) && policy.HidesField(RulePath(encodedPath), services);

    /// <summary>
    /// A path as the rules know it — which is the path the answer judges a value by: the names
    /// walked down to the value, each put under the one before it by the answer's own function
    /// (<see cref="MaskingPolicy.Under"/>), with the positions written as subscripts
    /// (<c>Items[0]</c>) left out. A position written any other way — <c>Items.0</c>,
    /// <c>Items[' 0']</c> — is still in it, and is the masking policy's to recognise: it asks
    /// the engine's own question of every segment (<see cref="PropertyPath.TryReadPosition"/>).
    ///
    /// <para>It was made of <see cref="PropertyPath.ToDisplay"/> once, which writes a path for a
    /// person to read and puts a dot only after something it has already written: a first name
    /// that is empty went, and its dot with it. <c>[''].Pin</c> was judged as <c>Pin</c>, the
    /// answer judged the value as <c>.Pin</c>, and under a rule on <c>*.Pin</c> a filter and a
    /// table read what the answer hid (the fifth review). Every name keeps its place here,
    /// the empty one too.</para>
    ///
    /// <para>A path of one segment is a property's name as it is stored, whatever it begins
    /// with: the engine looks that name up as it is.</para>
    ///
    /// <para>The one position that stays is in <c>@name[0]</c>, an element of an attribute called so: without it the path
    /// would be that of the span's own name, which other rules are for. The policy takes a position both ways.</para>
    /// </summary>
    internal static string RulePath(string encodedPath)
    {
        if (!PropertyPath.IsNested(encodedPath)) return encodedPath;

        string? path = null;
        foreach (var segment in encodedPath.AsSpan().Split(PropertyPath.Separator))
        {
            var name = encodedPath.AsSpan(segment);
            if (PropertyPath.IsIndexSegment(name)) continue;
            path = path is null ? name.ToString() : MaskingPolicy.Under(path, name);
        }
        return path is null ? "" : SpanFields.IsOwn(path) ? MaskingPolicy.Under(path, "0") : path;
    }

    // ── Judging a tree ────────────────────────────────────────────────────────

    /// <summary>
    /// Walks a filter as it was written and answers with the tree that may run, or with null
    /// and a <see cref="Refusal"/>. A node type it does not know is refused: this is the list of
    /// what an AI's filter may be built from, and each entry is here because it is known which
    /// values it reads — the value at its path, or the elements of a list there, and nothing else.
    /// </summary>
    private sealed class Judge(Terms terms, QuerySource source)
    {
        private readonly TokenVault             _vault    = terms.Vault;
        private readonly IReadOnlyList<string>? _services = terms.Services;

        // Of what the condition being walked is asked: a subquery has a source of its own.
        private QuerySource   _source = source;
        private MaskingPolicy _policy = terms.PolicyOf(source);

        public Prepared? Refusal { get; private set; }

        /// <summary>
        /// Plain words seen so far in the whole filter. Each is three tests on every event read and
        /// none is helped by an index (they are written as alternatives), so the limit is on the
        /// filter — not on each run of words, which <c>w0 and w1 and …</c> would make 450 of.
        /// </summary>
        public int Words { get; set; }

        /// <summary>
        /// Recurses as deep as the filter nests, and no deeper: a chain of one operator, which may be hundreds of conditions
        /// long, is walked by a loop. The conditions themselves are judged apart (<see cref="Condition"/>), for the many
        /// roads there take room on the stack that a step of this one should not.
        /// </summary>
        public FilterNode? Visit(FilterNode node)
        {
            if (node is NotNode not) return Visit(not.Operand) is { } operand ? new NotNode(operand) : null;
            if (node is not (AndNode or OrNode)) return Condition(node);

            var members = Members(node);
            FilterNode? chain = null;
            for (int i = members.Count - 1; i >= 0; i--)
            {
                if (Visit(members[i]) is not { } member) return null;
                chain = chain is null ? member : node is AndNode ? new AndNode(chain, member) : new OrNode(chain, member);
            }
            return chain;
        }

        private FilterNode? Condition(FilterNode node)
        {
            if (TellsOfAnUnseenService(node)) return Refuse(Prepared.OutOfScope(ParentLimited));
            switch (node)
            {
                case CompareNode compare:
                    return Compare(compare);

                case InNode list:
                {
                    // `in` is equality against each of several values: a token is at home in the list —
                    // of a property's values, not of a built-in field's (see TokenOnBuiltIn).
                    var values = new object?[list.Values.Length];
                    for (int i = 0; i < values.Length; i++)
                    {
                        if (IsToken(list.Values[i], out _) && IsBuiltIn(list.Property, _source))
                            return Refuse(Prepared.Hidden(TokenOnBuiltIn(list.Values[i]!, list.Property)));
                        if (!Operand(list.Values[i], list.Property, out values[i])) return null;
                    }
                    return new InNode(list.Property, values);
                }

                // Presence tells nothing an answer does not: a hidden value is shown as a token.
                case HasNode or IsDefinedNode:
                    return node;

                // The bare word `Error`. Written out as the comparison it means, so that what is
                // written reads back as what was meant.
                case LevelNode level:
                    return new CompareNode(Level, CompareOp.Eq, level.Level.ToSeqString());

                case LikeNode like:
                    return Reads(like.Property, like.Pattern) ? like : null;
                case StartsWithNode starts:
                    return Reads(starts.Property, starts.Prefix) ? starts : null;
                case ContainsNode contains:
                    return Reads(contains.Property, contains.Text) ? contains : null;
                case EndsWithNode ends:
                    return Reads(ends.Property, ends.Suffix) ? ends : null;
                case RegexMatchNode regex:
                    return Reads(regex.Property, regex.Pattern) ? regex : null;
                case LengthCompareNode length:
                    return Reads(length.Property, length.Value) ? length : null;

                case FreeTextNode words:
                    return PlainWords(words);

                // A document a property holds as text: a place in it is judged as a property is, by its path.
                case FromJsonPathHasNode:
                    return node;
                case FromJsonPathCompareNode json:
                    return InJson(json.Property, json.Path, json.Op, json.Value) ? json : null;
                case FromJsonPathInNode json:
                    return json.Values.All(value => InJson(json.Property, json.Path, CompareOp.Eq, value)) ? json : null;
                case FromJsonPathLikeNode json:
                    return InJson(json.Property, json.Path, op: null, json.Pattern) ? json : null;
                case FromJsonPathStringPredicateNode json:
                    return InJson(json.Property, json.Path, op: null, json.Arg) ? json : null;
                case FromXmlCompareNode xml:
                    return InXml(xml) ? xml : null;
                case FromJsonCompareNode json:
                    return Refuse(Prepared.Unreadable(
                        $"fromJson() needs the way to a value after it here, for example fromJson({PropertyPath.ToDisplay(json.Property)}).order.id = 5."));

                case InSubqueryNode subquery:
                    return Subquery(subquery);

                case MatchAllNode:
                    return Refuse(Prepared.Unreadable("The filter has an empty clause."));

                default:
                    return Refuse(Prepared.Unreadable(
                        $"{Name(node)} is not available here. A filter may use =, !=, <, <=, >, >=, in, like, has(), isDefined(), " +
                        "startsWith(), contains(), endsWith() and their ci_ forms, length(), regexMatch(), a value in a document as " +
                        "fromJson(P).a.b or fromXml(P, '/a/b'), and plain words."));
            }
        }

        private FilterNode? Compare(CompareNode compare)
        {
            if (compare.RightProperty is { } right)
            {
                // Two fields compared with each other: whether they are equal is something about
                // both values, so neither may be a hidden one.
                if (IsHidden(_policy, compare.Property, _services)) return Refuse(Prepared.Hidden(HiddenField(compare.Property)));
                if (IsHidden(_policy, right, _services))            return Refuse(Prepared.Hidden(HiddenField(right)));
                return compare;
            }

            bool equality = compare.Op is CompareOp.Eq or CompareOp.Ne;
            if (IsToken(compare.Value, out _))
            {
                // `Elapsed > 'h:…'` would order the hidden value against a visible one, and a
                // few such questions are a binary search for it.
                if (!equality) return Refuse(Prepared.Hidden(TokenMisplaced(compare.Value!)));
                if (IsBuiltIn(compare.Property, _source)) return Refuse(Prepared.Hidden(TokenOnBuiltIn(compare.Value!, compare.Property)));
                return Operand(compare.Value, compare.Property, out object? value) ? new CompareNode(compare.Property, compare.Op, value) : null;
            }
            if (!equality && IsHidden(_policy, compare.Property, _services)) return Refuse(Prepared.Hidden(HiddenField(compare.Property)));
            return compare;
        }

        /// <summary>
        /// A condition on a place in a JSON document; <paramref name="op"/> is null for a pattern. A token takes no part in
        /// any: what may be shown of the document is decided by the property that holds it, and a token compared with a
        /// place inside could find its value in a document that is shown as it is stored.
        /// </summary>
        private bool InJson(string property, string[] path, CompareOp? op, object? operand)
        {
            if (IsToken(operand, out _)) { Refuse(Prepared.Hidden(TokenInDocument(operand!))); return false; }
            if (op is CompareOp.Eq or CompareOp.Ne || !_policy.HidesField(DocumentPath.OfJson(property, path), _services)) return true;
            Refuse(Prepared.Hidden(HiddenPlace(DocumentPath.Spell(property, path))));
            return false;
        }

        private bool InXml(FromXmlCompareNode xml)
        {
            if (IsToken(xml.Value, out _)) { Refuse(Prepared.Hidden(TokenInDocument(xml.Value!))); return false; }
            if (DocumentPath.OfXPath(xml.XPath) is not { } place) { Refuse(Prepared.Unreadable(DocumentPath.NotPlain(xml.XPath))); return false; }
            if (xml.Op is CompareOp.Eq or CompareOp.Ne) return true;
            if (!place.IsOneText)
            {
                Refuse(Prepared.Unreadable(DocumentPath.NotOneText(xml.Property, xml.XPath, "a comparison of order")));
                return false;
            }
            if (!_policy.HidesField(place.Of(xml.Property), _services)) return true;
            Refuse(Prepared.Hidden(HiddenPlace(DocumentPath.Spell(xml.Property, xml.XPath))));
            return false;
        }

        /// <summary>
        /// <c>P in (select Q where …)</c>: the values of Q found in P, without either being written out. The condition inside
        /// is judged like the one around it, by the rules of what it reads, and asked within the same scope: a subquery that
        /// read a service the profile does not see would tell what is logged there.
        /// </summary>
        private FilterNode? Subquery(InSubqueryNode subquery)
        {
            if (terms.Within is not { } within)
                return Refuse(Prepared.Unreadable(
                    $"in (select …) is answered by {BuiltInTools.Query}, where the profile has that tool: select @t, @service, @mt from events where @tr in (select @tr where @l = 'Error') limit 50."));

            if (subquery.Source != QuerySource.Events && terms.Of is null) return Refuse(Prepared.OutOfScope(EventsOnly));

            var  inner     = terms.PolicyOf(subquery.Source);
            bool openField = IsBuiltIn(subquery.Property, _source), openValues = IsBuiltIn(subquery.Selected, subquery.Source);
            if (openField  && IsHidden(inner,   subquery.Selected, _services)) return Refuse(Prepared.Hidden(MayNotMeet(subquery)));
            if (openValues && IsHidden(_policy, subquery.Property, _services)) return Refuse(Prepared.Hidden(MayNotMeet(subquery)));
            if (!openField && !openValues && !_policy.FieldsMayMeet(RulePath(subquery.Property), inner, RulePath(subquery.Selected), _services))
                return Refuse(Prepared.Hidden(MayNotMeet(subquery)));

            var outer = (_policy, _source);
            (_policy, _source) = (inner, subquery.Source);
            var where = subquery.Where is MatchAllNode ? null : Visit(subquery.Where);
            (_policy, _source) = outer;
            return where is null && subquery.Where is not MatchAllNode
                ? null
                : new InSubqueryNode(subquery.Property, subquery.Selected, within(where, subquery.Source) ?? new MatchAllNode(), subquery.Source);
        }

        private bool TellsOfAnUnseenService(FilterNode node)
        {
            foreach (string path in PathsOf(node))
                if (FilterGuard.TellsOfAnUnseenService(path, _source, _services)) return true;
            return node is InSubqueryNode subquery && FilterGuard.TellsOfAnUnseenService(subquery.Selected, subquery.Source, _services);
        }

        /// <summary>The fields a condition reads; none for a node <see cref="Condition"/> does not know, which it refuses.</summary>
        private static string[] PathsOf(FilterNode node) => node switch
        {
            CompareNode { RightProperty: { } right } n => [n.Property, right],
            CompareNode n                     => [n.Property],
            InNode n                          => [n.Property],
            HasNode n                         => [n.Property],
            IsDefinedNode n                   => [n.Property],
            LikeNode n                        => [n.Property],
            StartsWithNode n                  => [n.Property],
            ContainsNode n                    => [n.Property],
            EndsWithNode n                    => [n.Property],
            RegexMatchNode n                  => [n.Property],
            LengthCompareNode n               => [n.Property],
            FromJsonPathHasNode n             => [n.Property],
            FromJsonPathCompareNode n         => [n.Property],
            FromJsonPathInNode n              => [n.Property],
            FromJsonPathLikeNode n            => [n.Property],
            FromJsonPathStringPredicateNode n => [n.Property],
            FromXmlCompareNode n              => [n.Property],
            InSubqueryNode n                  => [n.Property],
            _                                 => [],
        };

        /// <summary>A predicate that reads the text or the size of a value: not for a hidden field, and not with a token.</summary>
        private bool Reads(string property, object? operand)
        {
            if (IsToken(operand, out _)) { Refuse(Prepared.Hidden(TokenMisplaced(operand!))); return false; }
            if (IsHidden(_policy, property, _services)) { Refuse(Prepared.Hidden(HiddenField(property))); return false; }
            return true;
        }

        /// <summary>The operand of an equality: itself, or — for a token — the value it stands for.</summary>
        private bool Operand(object? written, string property, out object? value)
        {
            value = written;
            if (!IsToken(written, out ulong bits)) return true;
            if (!_vault.TryResolve(bits, out var entry))
            {
                Refuse(Prepared.Hidden(
                    $"{written} is not a token this server remembers. Tokens can be searched for a limited time after an answer contained them: " +
                    "run the search that produced it again."));
                return false;
            }
            // Only where the value is hidden whatever event of this profile's it is read in.
            // Elsewhere the token would find the events where it lies in the open, and every
            // answer about them — the next call, a sum with a count beside it, an ordering of
            // the same field — would read it there (TokenMayMeet).
            if (!_policy.TokenMayMeet(RulePath(property), entry.Text, entry.IsNumber, _services))
            {
                Refuse(Prepared.Hidden(TokenInTheOpen(written!, property, _source)));
                return false;
            }
            if (terms.LeavesTokens) return true;
            // A number is put back as a number, so that it equals the number it was read from.
            value = entry.IsNumber && TryNumber(entry.Text, out object? number) ? number : entry.Text;
            return true;
        }

        /// <summary>
        /// Plain words: each has to occur in the message template or in the exception of an event, or in the name of a span.
        /// Not in a property value — there a word would be a question about every value, hidden ones included.
        /// </summary>
        private FilterNode? PlainWords(FreeTextNode words)
        {
            Words += words.Terms.Length;
            if (Words > MaxWords)
                return Refuse(Prepared.Unreadable(
                    $"The filter has more plain words than one search takes ({MaxWords}). " +
                    "Search for the few that matter, or write an expression such as ci_contains(@mt, 'the phrase')."));

            bool spans = (_source & QuerySource.Spans) != 0;
            if (spans && IsHidden(_policy, SpanFields.Name, _services)) return Refuse(Prepared.Hidden(WordsInAHiddenName));

            FilterNode? all = null;
            foreach (string term in words.Terms)
            {
                if (IsToken(term, out _)) return Refuse(Prepared.Hidden(TokenMisplaced(term)));
                FilterNode? one = (_source & QuerySource.Events) == 0 ? null : new OrNode(
                    new OrNode(new ContainsNode(Template, term, ci: true), new ContainsNode(ExceptionMessage, term, ci: true)),
                    new ContainsNode(ExceptionType, term, ci: true));
                if (spans)
                {
                    var name = new ContainsNode(SpanFields.Name, term, ci: true);
                    one = one is null ? name : new OrNode(one, name);
                }
                all = all is null ? one : new AndNode(all, one!);
            }
            return all ?? Refuse(Prepared.Unreadable("The filter has an empty clause."));
        }

        private FilterNode? Refuse(Prepared refusal)
        {
            Refusal ??= refusal;
            return null;
        }
    }

    /// <summary>
    /// A field of the row itself and no value a service logged under a name, which every answer shows as it is: one of the
    /// events', or of the spans' but for the name.
    /// </summary>
    private static bool IsBuiltIn(string path, QuerySource source) =>
        BuiltinFields.TryResolve(path, out _)
        || (source & QuerySource.Spans) != 0 && SpanFields.IsOwn(path) && path != SpanFields.Name;

    /// <summary>
    /// Whether a field tells a profile limited to services of others: the span one was called from may be of a service the
    /// profile does not see, as in <see cref="TraceGuard"/>.
    /// </summary>
    internal static bool TellsOfAnUnseenService(string path, QuerySource source, IReadOnlyList<string>? services) =>
        path == SpanFields.Parent && (source & QuerySource.Spans) != 0 && services is { Count: > 0 };

    internal const string ParentLimited =
        $"{SpanFields.Parent} is not available to a profile limited to services: the span one was called from may be of a service this profile does not see.";

    private const string WordsInAHiddenName =
        $"Plain words are looked for in {SpanFields.Name}, the name of a span, and here it is a hidden field. Name the field to search in, for example @service = 'api'.";

    private static bool IsToken(object? value, out ulong bits)
    {
        bits = 0;
        return value is string text && MaskToken.TryParse(text, out bits);
    }

    private static string HiddenField(string property) =>
        $"{PropertyPath.ToDisplay(property)} is a hidden field: a filter may only test it with =, !=, in or has(). " +
        "Compare it with a token from an earlier answer (for example 'h:91c0e2aa5d17') or with a value you already have.";

    private static string TokenMisplaced(object token) =>
        $"{token} is a token for a hidden value: it may only stand as the value in =, != or in " +
        "(for example CardNumber = 'h:91c0e2aa5d17'), never in a comparison of order, a pattern or plain words.";

    private static string HiddenPlace(string place) =>
        $"{place} is hidden: a filter may only test it with =, !=, in or has().";

    private static string TokenInDocument(object token) =>
        $"{token} is a token for a hidden value: compare it with a property, for example CardNumber = 'h:91c0e2aa5d17', not with a value inside a document.";

    /// <summary>Two fields of which one shows what the other hides (see MaskingPolicy.FieldsMayMeet).</summary>
    private static string MayNotMeet(InSubqueryNode subquery) =>
        $"{PropertyPath.ToDisplay(subquery.Property)} in (select {PropertyPath.ToDisplay(subquery.Selected)} …) compares two fields that are not hidden alike: " +
        "a value one of them hides would be found in the other as it is stored. Take the values of the same field, or of one hidden the same way.";

    /// <summary>
    /// A token compared with a built-in field. No hidden value is ever kept in one — the level,
    /// the service, the template, the exception's type — and every answer shows them as they
    /// are: in a group's header line, in an event's detail. So the only thing such a comparison
    /// can do is find the hidden value lying in the open, and an answer that cannot help but
    /// show it — refused for the same reason as a property that shows its values (TokenInTheOpen),
    /// and said apart, since no rule can change it.
    /// </summary>
    private static string TokenOnBuiltIn(object token, string property) =>
        $"{token} is a token for a hidden value, and {PropertyPath.ToDisplay(property)} is a built-in field, which every answer shows as it is. " +
        "Compare a token with a property, for example CardNumber = 'h:91c0e2aa5d17'.";

    /// <summary>A token compared with a field that shows its values as stored somewhere (see MaskingPolicy.TokenMayMeet).</summary>
    private static string TokenInTheOpen(object token, string property, QuerySource source) =>
        $"{token} is a token for a hidden value, and {PropertyPath.ToDisplay(property)} shows its values as they are stored — whole or in part, " +
        "in some service this profile reads: compared with it, the token would find the value in the open. Compare a token with a property " +
        source switch
        {
            QuerySource.Events => BuiltInTools.Fields,
            QuerySource.Spans  => BuiltInTools.TracesFields,
            _                  => $"{BuiltInTools.Fields} and {BuiltInTools.TracesFields} both",
        } +
        (source is QuerySource.Events or QuerySource.Spans ? " marks" : " mark") + " \"= only\" (not \"= only, no token\"), or — for a card number, an IIN or an email address a detector hid — " +
        "with the unmarked property it was found in.";

    /// <summary>A node type as a person would name the construct: <c>ToJsonCompareNode</c> is <c>toJson()</c>.</summary>
    private static string Name(FilterNode node)
    {
        string type = node.GetType().Name;
        foreach (string suffix in (ReadOnlySpan<string>)["CompareNode", "PredicateNode", "Node"])
            if (type.EndsWith(suffix, StringComparison.Ordinal)) { type = type[..^suffix.Length]; break; }
        return type.Length == 0 ? "This construct" : char.ToLowerInvariant(type[0]) + type[1..] + "()";
    }

    // ── Writing a tree out ────────────────────────────────────────────────────

    /// <summary>
    /// The tree as text the engine parses — checked by parsing it: the text has to read back as
    /// this tree, value for value. A path is written bare where it can be and in brackets where
    /// a bare spelling would be read as something else (a property called <c>length</c>); if
    /// neither reads back, the tree is not run.
    /// </summary>
    /// <param name="source">What the filter is asked of, which it is read back for.</param>
    internal static string Write(FilterNode node, QuerySource source = QuerySource.Events)
    {
        string wanted = Describe(node);
        foreach (bool bracketed in (ReadOnlySpan<bool>)[false, true])
        {
            var sb = new StringBuilder(128);
            Write(sb, node, bracketed);
            string text = sb.ToString();
            FilterNode back;
            try { back = Read(text, source); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                continue;   // this spelling does not read at all; the other may
            }
            if (string.Equals(Describe(back), wanted, StringComparison.Ordinal)) return text;
        }
        throw new InvalidOperationException("A filter could not be written out as the tree it was checked as.");
    }

    private static void Write(StringBuilder sb, FilterNode node, bool bracketed)
    {
        switch (node)
        {
            case AndNode or OrNode: Chain(sb, node, bracketed); break;
            case NotNode not:
                sb.Append("not ");
                Member(sb, not.Operand, bracketed);
                break;

            case CompareNode compare:
                WritePath(sb, compare.Property, bracketed);
                sb.Append(Operator(compare.Op));
                if (compare.RightProperty is { } right) WritePath(sb, right, bracketed);
                else WriteLiteral(sb, compare.Value);
                break;

            case InNode list:
                WritePath(sb, list.Property, bracketed);
                WriteList(sb, list.Values);
                break;

            case HasNode has:           Call(sb, "has", has.Property, bracketed).Append(')'); break;
            case IsDefinedNode defined: Call(sb, "isDefined", defined.Property, bracketed).Append(')'); break;

            case LikeNode like:
                WritePath(sb, like.Property, bracketed);
                sb.Append(" like ");
                WriteString(sb, like.Pattern);
                break;

            case StartsWithNode starts:
                WriteString(Call(sb, starts.CaseInsensitive ? "ci_startsWith" : "startsWith", starts.Property, bracketed).Append(", "), starts.Prefix);
                sb.Append(')');
                break;
            case ContainsNode contains:
                WriteString(Call(sb, contains.CaseInsensitive ? "ci_contains" : "contains", contains.Property, bracketed).Append(", "), contains.Text);
                sb.Append(')');
                break;
            case EndsWithNode ends:
                WriteString(Call(sb, ends.CaseInsensitive ? "ci_endsWith" : "endsWith", ends.Property, bracketed).Append(", "), ends.Suffix);
                sb.Append(')');
                break;
            case RegexMatchNode regex:
                WriteString(Call(sb, "regexMatch", regex.Property, bracketed).Append(", "), regex.Pattern);
                sb.Append(')');
                break;

            case LengthCompareNode length:
                Call(sb, "length", length.Property, bracketed).Append(')').Append(Operator(length.Op));
                WriteLiteral(sb, length.Value);
                break;

            case FromJsonPathCompareNode json:
                WriteJsonPlace(sb, json.Property, json.Path, bracketed).Append(Operator(json.Op));
                WriteLiteral(sb, json.Value);
                break;
            case FromJsonPathInNode json:
                WriteList(WriteJsonPlace(sb, json.Property, json.Path, bracketed), json.Values);
                break;
            case FromJsonPathHasNode json:
                WriteJsonPlace(sb.Append("has("), json.Property, json.Path, bracketed).Append(')');
                break;
            case FromJsonPathLikeNode json:
                WriteString(WriteJsonPlace(sb, json.Property, json.Path, bracketed).Append(" like "), json.Pattern);
                break;
            case FromJsonPathStringPredicateNode json:
                sb.Append(json.CaseInsensitive ? "ci_" : "").Append(json.Kind switch
                {
                    FromJsonPathPredicateKind.StartsWith => "startsWith(",
                    FromJsonPathPredicateKind.Contains   => "contains(",
                    _                                    => "endsWith(",
                });
                WriteString(WriteJsonPlace(sb, json.Property, json.Path, bracketed).Append(", "), json.Arg);
                sb.Append(')');
                break;
            case FromXmlCompareNode xml:
                WriteString(Call(sb, "fromXml", xml.Property, bracketed).Append(", "), xml.XPath);
                sb.Append(')').Append(Operator(xml.Op));
                WriteLiteral(sb, xml.Value);
                break;

            case InSubqueryNode subquery:
                WritePath(sb, subquery.Property, bracketed);
                sb.Append(" in (select ");
                WritePath(sb, subquery.Selected, bracketed);
                sb.Append(" from ").Append(QuerySources.Written(subquery.Source));
                if (subquery.Where is not MatchAllNode) Write(sb.Append(" where "), subquery.Where, bracketed);
                sb.Append(')');
                break;

            default:
                throw new InvalidOperationException($"{node.GetType().Name} is not a node a prepared filter holds.");
        }
    }

    /// <summary>
    /// A run of <c>and</c>s, or of <c>or</c>s, written flat: <c>a and b and c</c>. The parser
    /// reads that as <c>(a and b) and c</c> — a chain that leans left, which is how every chain
    /// it builds leans, and how the scope and the words of a search are joined here — so such a
    /// chain needs no parenthesis of its own. Only a member that is itself an <c>and</c> or an
    /// <c>or</c> gets one.
    ///
    /// <para>What this buys is depth. Every parenthesis is a level of recursion for the parser
    /// that reads the text back and for the engine's own; a filter of three hundred clauses has
    /// to be three hundred clauses long, not three hundred parentheses deep.</para>
    /// </summary>
    private static void Chain(StringBuilder sb, FilterNode node, bool bracketed)
    {
        bool and     = node is AndNode;
        var  members = Members(node);
        for (int i = members.Count - 1; i >= 0; i--)
        {
            if (i < members.Count - 1) sb.Append(and ? " and " : " or ");
            Member(sb, members[i], bracketed);
        }
    }

    /// <summary>The members of a chain of one operator — its left spine, followed by a loop — the last first.</summary>
    internal static List<FilterNode> Members(FilterNode chain)
    {
        bool and     = chain is AndNode;
        var  members = new List<FilterNode>(4);
        for (FilterNode at = chain; ; )
        {
            var (left, right) = at is AndNode a ? (a.Left, a.Right) : (((OrNode)at).Left, ((OrNode)at).Right);
            members.Add(right);
            if (and ? left is AndNode : left is OrNode) { at = left; continue; }
            members.Add(left);
            return members;
        }
    }

    /// <summary>One side of an <c>and</c>, an <c>or</c> or a <c>not</c>: in parentheses when it is itself a pair.</summary>
    private static void Member(StringBuilder sb, FilterNode node, bool bracketed)
    {
        if (node is not (AndNode or OrNode))
        {
            Write(sb, node, bracketed);
            return;
        }
        sb.Append('(');
        Write(sb, node, bracketed);
        sb.Append(')');
    }

    private static void WriteList(StringBuilder sb, object?[] values)
    {
        sb.Append(" in [");
        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            WriteLiteral(sb, values[i]);
        }
        sb.Append(']');
    }

    /// <summary><c>fromJson(P)['a']['0']</c>: every step in brackets, which any name and any position can be written in.</summary>
    private static StringBuilder WriteJsonPlace(StringBuilder sb, string property, string[] path, bool bracketed)
    {
        Call(sb, "fromJson", property, bracketed).Append(')');
        foreach (string step in path)
        {
            WriteString(sb.Append('['), step);
            sb.Append(']');
        }
        return sb;
    }

    private static StringBuilder Call(StringBuilder sb, string function, string property, bool bracketed)
    {
        sb.Append(function).Append('(');
        WritePath(sb, property, bracketed);
        return sb;
    }

    private static string Operator(CompareOp op) => op switch
    {
        CompareOp.Eq => " = ",
        CompareOp.Ne => " != ",
        CompareOp.Lt => " < ",
        CompareOp.Le => " <= ",
        CompareOp.Gt => " > ",
        _            => " >= ",
    };

    /// <summary>
    /// An encoded path as the grammar reads one: <c>Customer.Iin</c>, <c>Items[0].Sku</c>,
    /// <c>Headers['X-Forwarded-For']</c>. With <paramref name="bracketed"/> every name is
    /// written in brackets, which no keyword can be mistaken for.
    /// </summary>
    private static void WritePath(StringBuilder sb, string encoded, bool bracketed)
    {
        bool first = true;
        foreach (var range in encoded.AsSpan().Split(PropertyPath.Separator))
        {
            ReadOnlySpan<char> segment = encoded.AsSpan(range);
            if (PropertyPath.IsAnyElement(segment))
            {
                sb.Append("[%]");   // judged as a position is: RulePath leaves both out
            }
            else if (PropertyPath.IsIndexSegment(segment))
            {
                ReadOnlySpan<char> index = PropertyPath.SegmentValue(segment);
                if (index.IsEmpty || index.ContainsAnyExceptInRange('0', '9'))
                    throw new InvalidOperationException("A path's index is not a whole number.");
                sb.Append('[').Append(index).Append(']');
            }
            else if (!bracketed && IsBareName(segment))
            {
                if (!first) sb.Append('.');
                sb.Append(segment);
            }
            else
            {
                sb.Append('[');
                WriteString(sb, segment);
                sb.Append(']');
            }
            first = false;
        }
    }

    /// <summary>A name the lexer reads as one identifier: a letter, <c>_</c> or <c>@</c>, then letters, digits, <c>_</c> and <c>@</c>.</summary>
    private static bool IsBareName(ReadOnlySpan<char> segment)
    {
        if (segment.IsEmpty || !(segment[0] is '@' or '_' || char.IsLetter(segment[0]))) return false;
        foreach (char c in segment)
            if (!(c is '@' or '_' || char.IsLetterOrDigit(c))) return false;
        return true;
    }

    private static void WriteLiteral(StringBuilder sb, object? value)
    {
        switch (value)
        {
            case null:     sb.Append("null"); break;
            case bool b:   sb.Append(b ? "true" : "false"); break;
            case string s: WriteString(sb, s); break;
            default:
                if (!TryWriteNumber(sb, value))
                    throw new InvalidOperationException($"A {value.GetType().Name} is not a value a filter can hold.");
                break;
        }
    }

    /// <summary>A string literal. The lexer takes a backslash as "the next character as it is".</summary>
    private static void WriteString(StringBuilder sb, ReadOnlySpan<char> value)
    {
        sb.Append('\'');
        foreach (char c in value)
        {
            if (c is '\\' or '\'') sb.Append('\\');
            sb.Append(c);
        }
        sb.Append('\'');
    }

    private static bool TryWriteNumber(StringBuilder sb, object value)
    {
        switch (value)
        {
            case long l: sb.Append(l.ToString(CultureInfo.InvariantCulture)); return true;
            case int i:  sb.Append(i.ToString(CultureInfo.InvariantCulture)); return true;
            case double d when double.IsFinite(d):
                sb.Append(Fixed(d));
                return true;
            default: return false;
        }
    }

    /// <summary>
    /// A double in fixed notation with a point in it — the point is what makes the lexer's
    /// number a double, and it has no reading of an exponent. The digits are the shortest that
    /// read back as the same double, with the exponent spelled out as zeros:
    /// <c>1E-07</c> is <c>0.0000001</c>, <c>1.5E+20</c> is <c>150000000000000000000.0</c>.
    /// </summary>
    private static string Fixed(double d)
    {
        string shortest = d.ToString("R", CultureInfo.InvariantCulture);
        int e = shortest.IndexOf('E');
        if (e < 0) return shortest.Contains('.') ? shortest : shortest + ".0";

        int sign = shortest[0] == '-' ? 1 : 0;
        ReadOnlySpan<char> mantissa = shortest.AsSpan(sign, e - sign);
        int exponent = int.Parse(shortest.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        int dot      = mantissa.IndexOf('.');
        string digits = dot < 0 ? mantissa.ToString() : string.Concat(mantissa[..dot], mantissa[(dot + 1)..]);
        int point     = (dot < 0 ? mantissa.Length : dot) + exponent;   // digits before the point

        var sb = new StringBuilder(digits.Length + Math.Abs(exponent) + 4);
        if (sign == 1) sb.Append('-');
        if (point <= 0)                  sb.Append("0.").Append('0', -point).Append(digits);
        else if (point >= digits.Length) sb.Append(digits).Append('0', point - digits.Length).Append(".0");
        else                             sb.Append(digits, 0, point).Append('.').Append(digits, point, digits.Length - point);
        return sb.ToString();
    }

    /// <summary>A number's text as the value the parser would have made of it: a whole number, else a double.</summary>
    private static bool TryNumber(string text, out object? number)
    {
        number = null;
        text = text.Trim();
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long whole))
        {
            number = whole;
            return true;
        }
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double real) && double.IsFinite(real))
        {
            number = real;
            return true;
        }
        return false;
    }

    // ── Comparing two trees ───────────────────────────────────────────────────

    /// <summary>
    /// A tree as one line that says everything about it: every node, path, operator and value,
    /// each value with its type and its length. Two trees are the same exactly when their lines
    /// are — which is how the text written for the engine is held to the tree that was judged.
    /// </summary>
    internal static string Describe(FilterNode node)
    {
        var sb = new StringBuilder(128);
        Describe(sb, node, values: true);
        return sb.ToString();
    }

    /// <summary>
    /// The same line with every value left out: the SHAPE of a filter — its nodes, paths and
    /// operators, and where a value stands. Two bindings of one published tool differ in their
    /// values and in nothing else, and this is how that is held to be so.
    /// </summary>
    internal static string Shape(FilterNode? node)
    {
        if (node is null) return "";
        var sb = new StringBuilder(128);
        Describe(sb, node, values: false);
        return sb.ToString();
    }

    private static void Describe(StringBuilder sb, FilterNode node, bool values)
    {
        switch (node)
        {
            // A chain's members side by side, as Chain writes them: the first is never a chain of the same operator, so a
            // group that is one still reads as a group.
            case AndNode or OrNode:
            {
                var members = Members(node);
                sb.Append(node is AndNode ? "and(" : "or(");
                for (int i = members.Count - 1; i >= 0; i--)
                {
                    Describe(sb, members[i], values);
                    if (i > 0) sb.Append(',');
                }
                sb.Append(')');
                break;
            }
            case NotNode not: sb.Append("not("); Describe(sb, not.Operand, values); sb.Append(')'); break;

            // A path is always part of the shape; only what stands where a value stands is left out.
            case CompareNode compare:
                Text(sb.Append("cmp("), compare.Property).Append(compare.Op).Append(',');
                if (compare.RightProperty is { } right) Text(sb.Append("path:"), right);
                else Value(sb, compare.Value, values);
                sb.Append(')');
                break;

            case InNode list:
                Text(sb.Append("in("), list.Property);
                foreach (object? value in list.Values) Value(sb.Append(','), value, values);
                sb.Append(')');
                break;

            case HasNode has:           Text(sb.Append("has("), has.Property).Append(')'); break;
            case IsDefinedNode defined: Text(sb.Append("defined("), defined.Property).Append(')'); break;
            case LikeNode like:         Value(Text(sb.Append("like("), like.Property), like.Pattern, values); sb.Append(')'); break;
            case StartsWithNode starts: Value(Text(sb.Append("starts("), starts.Property), starts.Prefix, values); sb.Append(starts.CaseInsensitive).Append(')'); break;
            case ContainsNode contains: Value(Text(sb.Append("contains("), contains.Property), contains.Text, values); sb.Append(contains.CaseInsensitive).Append(')'); break;
            case EndsWithNode ends:     Value(Text(sb.Append("ends("), ends.Property), ends.Suffix, values); sb.Append(ends.CaseInsensitive).Append(')'); break;
            case RegexMatchNode regex:  Value(Text(sb.Append("regex("), regex.Property), regex.Pattern, values); sb.Append(regex.IgnoreCase).Append(')'); break;

            case LengthCompareNode length:
                Text(sb.Append("length("), length.Property).Append(length.Op).Append(',');
                Value(sb, length.Value, values);
                sb.Append(')');
                break;

            case FromJsonPathCompareNode json:
                Value(Steps(sb.Append("json("), json.Property, json.Path).Append(json.Op).Append(','), json.Value, values);
                sb.Append(')');
                break;
            case FromJsonPathInNode json:
                Steps(sb.Append("jsonIn("), json.Property, json.Path);
                foreach (object? value in json.Values) Value(sb.Append(','), value, values);
                sb.Append(')');
                break;
            case FromJsonPathHasNode json:  Steps(sb.Append("jsonHas("), json.Property, json.Path).Append(')'); break;
            case FromJsonPathLikeNode json: Value(Steps(sb.Append("jsonLike("), json.Property, json.Path), json.Pattern, values); sb.Append(')'); break;
            case FromJsonPathStringPredicateNode json:
                Value(Steps(sb.Append("jsonText("), json.Property, json.Path).Append(json.Kind).Append(json.CaseInsensitive).Append(','), json.Arg, values);
                sb.Append(')');
                break;
            case FromXmlCompareNode xml:
                Value(Text(Text(sb.Append("xml("), xml.Property), xml.XPath).Append(xml.Op).Append(','), xml.Value, values);
                sb.Append(')');
                break;

            case InSubqueryNode subquery:
                Text(Text(sb.Append("inSelect(").Append(subquery.Source).Append(','), subquery.Property), subquery.Selected);
                Describe(sb, subquery.Where, values);
                sb.Append(')');
                break;

            case MatchAllNode: sb.Append("all()"); break;   // of a subquery with no 'where'

            // Anything else has no line of its own, so no tree that holds one equals another.
            default: sb.Append('?').Append(node.GetType().Name).Append('#').Append(Guid.NewGuid().ToString("N")); break;
        }
    }

    private static StringBuilder Steps(StringBuilder sb, string property, string[] path)
    {
        Text(sb, property).Append(path.Length).Append('/');
        foreach (string step in path) Text(sb, step);
        return sb;
    }

    /// <summary>A text with its length in front, so that no text can be read as the end of another.</summary>
    private static StringBuilder Text(StringBuilder sb, string text) => sb.Append(text.Length).Append(':').Append(text).Append(';');

    private static void Value(StringBuilder sb, object? value, bool written)
    {
        if (written) Value(sb, value);
        else sb.Append('?');
    }

    private static void Value(StringBuilder sb, object? value)
    {
        switch (value)
        {
            case null:     sb.Append("null"); break;
            case bool b:   sb.Append(b ? "true" : "false"); break;
            case string s: Text(sb.Append("s:"), s); break;
            case long l:   sb.Append("n:").Append(l.ToString(CultureInfo.InvariantCulture)); break;
            case int i:    sb.Append("n:").Append(i.ToString(CultureInfo.InvariantCulture)); break;
            case double d: sb.Append("d:").Append(d.ToString("R", CultureInfo.InvariantCulture)); break;
            default:       sb.Append('?').Append(value.GetType().Name); break;
        }
    }
}
