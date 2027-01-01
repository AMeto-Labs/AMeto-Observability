using Ameto.Mcp.Masking;
using Ameto.Query.Filtering;
using Ameto.Tracing.TraceQL;

namespace Ameto.Mcp.Tools;

/// <summary>
/// What a TraceQL filter written by the AI may ask, and the predicate that runs in its place —
/// <see cref="FilterGuard"/> for spans.
///
/// <para><b>The engine's parser reads the text and the guard judges the tree.</b> What a key means —
/// <c>{ foo = 1 }</c> an attribute, <c>{ name = … }</c> the span's name, <c>{ .http.status_code
/// &gt; 499 }</c> the promoted status column — is the parser's to decide, and the guard never
/// re-reads the text: it walks the predicates the parser built, by a short list of types
/// (<see cref="Judged"/>), and refuses any other by name. The tree the guard builds is what
/// <c>TraceQLExecutor</c> runs, so no text is written for the engine and none is replaced.</para>
///
/// <para><b>The rules are the answer's.</b> An attribute is judged by the path the answer judges
/// its value by (<see cref="MaskingPolicy.AttributePath"/>), with the traces policy's
/// <see cref="MaskingPolicy.HidesField"/> and <see cref="MaskingPolicy.TokenMayMeet"/>: a hidden
/// attribute takes <c>=</c>, <c>!=</c> and <c>nil</c> and no order, and a token stands only as
/// the operand of <c>=</c> or <c>!=</c> where the value is hidden wherever the profile can read
/// it. A token's value goes into the predicate as a string: TraceQL compares a number's own text
/// with a text exactly, where a double past 2^53 compared as a number would not be; and the
/// text a token is made of is the engine's text of the number (<c>MaskingPolicy.ReadNumber</c>).</para>
///
/// <para><b>A regular expression is judged as an order is.</b> Over a hidden value <c>=~</c> and
/// <c>!~</c> find it a few questions at a time, so they are refused where <c>=</c> and <c>!=</c>
/// alone are taken: on an attribute a rule hides in a service the profile reads, and on the name
/// under a rule on <c>@name</c>. A value no rule hides is matched as it may be ordered: an answer
/// shows it as it is, so a pattern tells nothing an answer does not — as <c>regexMatch()</c> in a
/// log filter (<see cref="FilterGuard"/>). A token never stands in a pattern: the engine would match
/// the token's own text, never the value it stands for. The service is a built-in part no rule
/// hides, and the scope joined to the filter keeps a pattern on it to the profile's services.</para>
///
/// <para><b>The root test</b> (<c>nestedSetParent</c>) reads whether the span has a parent: to a
/// profile that sees every service, a part of the tree it is shown. To one limited to services it
/// is refused: a span whose parent is of a service the profile does not see is no root, and the
/// test would tell of that caller, which <c>traces_get</c> and <c>traces_overview</c> keep from
/// it.</para>
///
/// <para><b>The scope is part of the predicate</b> (<see cref="Compose"/>): a span of a service the
/// profile does not see matches nothing, so a trace is found only by its visible spans and its
/// row is made of them.</para>
/// </summary>
internal static class TraceGuard
{
    /// <summary>A filter judged: the predicate to run, or why it may not run.</summary>
    internal sealed record Prepared(SpanPredicate? Predicate, string? Error, RefusalKind Kind = RefusalKind.None)
    {
        /// <summary>
        /// The filter asks for a service the profile does not see, so beside the scope it selects
        /// no span (<see cref="AsksForAnUnseenService"/>). The answer is "none", given without a
        /// read of the store: the same words, and the same time, as for a service that is not there.
        /// </summary>
        public bool SelectsNothing { get; init; }

        public static Prepared Unreadable(string error) => new(null, error, RefusalKind.Input);
        public static Prepared Hidden(string error)     => new(null, error, RefusalKind.Masking);
        public static Prepared OutOfScope(string error) => new(null, error, RefusalKind.Scope);
    }

    /// <summary>
    /// Every predicate type the guard judges. A type the parser can build and this list does not
    /// name is refused, not passed through: the list is what a filter may be built from, and each
    /// entry is here because it is known which value of a span it reads. A test holds it to the
    /// parser's whole set of <see cref="SpanPredicate"/> types.
    /// </summary>
    internal static readonly IReadOnlySet<Type> Judged = new HashSet<Type>
    {
        typeof(AndPredicate), typeof(OrPredicate), typeof(NotPredicate), typeof(TruePredicate),
        typeof(AttributePredicate), typeof(AttributePresencePredicate),
        typeof(DurationPredicate), typeof(StatusPredicate), typeof(KindPredicate),
        typeof(ServicePredicate), typeof(NamePredicate),
        typeof(HttpStatusCodePredicate), typeof(HttpStatusPresencePredicate),
        typeof(RegexPredicate), typeof(RootSpanPredicate),
    };

    /// <summary>
    /// The attributes the engine's HTTP status column is a copy of (<c>SpanPromotion</c>): a
    /// comparison with the column is a comparison with whichever of them the span carried.
    /// </summary>
    internal static readonly string[] HttpStatusKeys = ["http.status_code", "http.response.status_code"];

    /// <summary>
    /// Parses and judges <paramref name="filter"/> for <paramref name="profile"/>, and joins the
    /// service the call named and the profile's scope to it. Empty is every span. A filter without
    /// its braces is read as if it had them.
    /// </summary>
    public static Prepared Prepare(
        string? filter, MaskingPolicy policy, TokenVault vault, McpProfile profile, string? service)
    {
        var (_, written, refusal) = Parse(filter);
        return refusal ?? PrepareParsed(written, policy, vault, profile, service);
    }

    /// <summary>A filter in its braces, and its tree; or why it is none.</summary>
    private static (string Text, SpanPredicate Tree, Prepared? Refusal) Parse(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return ("{ }", TruePredicate.Instance, null);
        string text = filter.Trim();
        if (text.Length > FilterGuard.MaxFilterChars)
            return (text, TruePredicate.Instance, Prepared.Unreadable($"The filter is {text.Length} characters long; a call may carry at most {FilterGuard.MaxFilterChars}."));
        if (!text.StartsWith('{')) text = string.Concat("{ ", text, " }");
        try { return (text, TraceQLParser.Parse(text), null); }
        catch (TraceQLException e)
        {
            return (text, TruePredicate.Instance, Prepared.Unreadable(
                $"The filter is not TraceQL this server reads: {e.Message}. " +
                "Example: { status = error && .http.route = \"/pay\" }. traces_fields ends with the syntax."));
        }
    }

    // ── A filter that is kept ─────────────────────────────────────────────────

    /// <summary>
    /// A filter for a rule, as <see cref="KeptQuery.KeepFilter"/> has one of the logs: judged as one that runs, its tokens made
    /// the values they stand for, and by itself of no span the profile does not see.
    /// </summary>
    public static KeptQuery.Kept Keep(string? filter, MaskingPolicy policy, TokenVault vault, McpProfile profile)
    {
        var (text, written, refusal) = Parse(filter);
        if (refusal is null && FirstUnseen(written, profile) is { } service)
            refusal = Prepared.OutOfScope(ServiceScope.Refusal(profile, service, "filter", "service"));
        if (refusal is not null) return KeptQuery.Refused(refusal.Error!, refusal.Kind);

        bool confined = IsConfined(written, profile);
        try
        {
            string? asked = Text(new Judge(policy, vault, profile.Services) { LeavesTokens = true });
            string? kept  = refusal is null ? Text(new Judge(policy, vault, profile.Services)) : null;
            return refusal is not null ? KeptQuery.Refused(refusal.Error!, refusal.Kind)
                 : TraceQLLexer.Tokenize(filter).Exists(static token => token.Kind == Ameto.Tracing.TraceQL.TokenKind.String && token.Text.Contains(FilterMask.Hidden, StringComparison.Ordinal))
                                                 ? KeptQuery.Refused(KeptQuery.HiddenIsNoValue, RefusalKind.Input)
                 : asked is null || kept is null ? KeptQuery.NotExact
                 : KeptQuery.TooLong(asked)
                   ?? new KeptQuery.Kept(kept, asked, QuerySource.Spans) { Narrowed = !confined && profile.Services.Count > 0 };
        }
        catch (NotSupportedException) { return KeptQuery.NotExact; }

        // As it was written where the judge changed nothing of it.
        string? Text(Judge judge)
        {
            if (judge.Visit(written) is not { } judged)
            {
                refusal = judge.Refusal;
                return null;
            }
            bool same = TraceFilterText.Spell(judged) == TraceFilterText.Spell(written);
            return confined                    ? (same ? text : TraceFilterText.Write(judged))
                 : written is TruePredicate    ? TraceFilterText.Write(Scope(profile))
                 : same                        ? TraceFilterText.Join(text, written, Scope(profile))
                 : TraceFilterText.Write(new AndPredicate(judged, Scope(profile)));
        }
    }

    /// <summary>
    /// <see cref="Prepare"/> past the parser: the tree judged, every node of it, then composed with
    /// the call's service and the profile's scope. A kind of condition the guard has not judged
    /// is refused by name wherever it stands — alone, or under <c>&amp;&amp;</c>, <c>||</c> or
    /// <c>!</c> — so that a kind the engine learns is never run unjudged.
    /// </summary>
    internal static Prepared PrepareParsed(
        SpanPredicate written, MaskingPolicy policy, TokenVault vault, McpProfile profile, string? service)
    {
        var judge = new Judge(policy, vault, profile.Services);
        if (judge.Visit(written) is not { } judged) return judge.Refusal!;
        var predicate = Compose(judged, profile, service);
        return new Prepared(predicate, null) { SelectsNothing = AsksForAnUnseenService(predicate, profile) };
    }

    /// <summary>
    /// The predicate that runs: the service the call named, the profile's scope — its services, or,
    /// for a profile that sees every service, everything but the AI's own audit trail — and the
    /// judged filter, one chain of <c>&amp;&amp;</c> in that order. The engine's scan reads the
    /// services the whole chain can select, in any order (Д1, <c>SpanServiceScope</c>): the call's
    /// service, else the profile's, fewer when the filter names one, and never a service the profile
    /// does not see. The order is for a provider without a scan of its own, which asks its search by
    /// the first <c>service =</c> of the chain (<c>SpanScanOverSearch</c>): the call's own service or
    /// the scope's, never one the filter names — <c>{ service = "B" }</c> first would have it read
    /// B's spans for a profile that does not see B, and B's spans would decide how long the search
    /// took and where its cursor stopped.
    /// </summary>
    public static SpanPredicate Compose(SpanPredicate filter, McpProfile profile, string? service)
    {
        SpanPredicate node = Scope(profile);
        if (service is not null) node = new AndPredicate(new ServicePredicate(TraceQLOp.Eq, service), node);
        return new AndPredicate(node, filter);
    }

    /// <summary>
    /// True when the <c>&amp;&amp;</c> chain of <paramref name="predicate"/> asks for
    /// <c>service = X</c> with X a service the profile does not see. The scope is a link of the same
    /// chain, so no span meets both, and the engine is not asked at all: its scan would read nothing
    /// (Д1: no service can be selected), and the answer says so without it. A provider without a scan
    /// of its own would read X's spans for a profile of several services, whose scope is an
    /// <c>||</c> that names none to read by. Service names compare without regard to case, here as in
    /// the engine.
    /// </summary>
    public static bool AsksForAnUnseenService(SpanPredicate predicate, McpProfile profile) => predicate switch
    {
        AndPredicate and => AsksForAnUnseenService(and.Left, profile) || AsksForAnUnseenService(and.Right, profile),
        ServicePredicate { Op: TraceQLOp.Eq } service => !FilterGuard.MaySee(profile, service.Value),
        _ => false,
    };

    /// <summary>True when the filter by itself is of spans the profile sees: <see cref="ServiceScope.IsConfined"/>.</summary>
    public static bool IsConfined(SpanPredicate filter, McpProfile profile) => filter switch
    {
        AndPredicate and                            => IsConfined(and.Left, profile) || IsConfined(and.Right, profile),
        OrPredicate or                              => IsConfined(or.Left, profile) && IsConfined(or.Right, profile),
        ServicePredicate { Op: TraceQLOp.Eq } one   => FilterGuard.MaySee(profile, one.Value),
        _                                           => false,
    };

    /// <summary>Whether the filter names, in any way, a service a limited profile does not see: <see cref="ServiceScope.MentionsUnseen"/>.</summary>
    public static bool MentionsUnseen(SpanPredicate filter, McpProfile profile) => profile.Services.Count > 0 && filter switch
    {
        AndPredicate and                            => MentionsUnseen(and.Left, profile) || MentionsUnseen(and.Right, profile),
        OrPredicate or                              => MentionsUnseen(or.Left, profile) || MentionsUnseen(or.Right, profile),
        NotPredicate not                            => MentionsUnseen(not.Inner, profile),
        ServicePredicate one                        => !FilterGuard.MaySee(profile, one.Value),
        RegexPredicate { Target: RegexTarget.Service } => true,
        _                                           => false,
    };

    /// <summary>The first service the filter asks for that the profile does not see, whatever stands beside it; null where there is none.</summary>
    public static string? FirstUnseen(SpanPredicate filter, McpProfile profile) => filter switch
    {
        AndPredicate and                            => FirstUnseen(and.Left, profile) ?? FirstUnseen(and.Right, profile),
        OrPredicate or                              => FirstUnseen(or.Left, profile) ?? FirstUnseen(or.Right, profile),
        ServicePredicate { Op: TraceQLOp.Eq } one   => FilterGuard.MaySee(profile, one.Value) ? null : one.Value,
        _                                           => null,   // a '!' asks for the others
    };

    /// <summary>
    /// The services a profile sees, as a predicate. An <c>||</c> of one equality per service,
    /// BALANCED: the tree is built here and never parsed, so the parser's depth limit does not
    /// guard it, and a profile may list any number of services — a chain of a thousand would be a
    /// thousand frames deep on every span the engine evaluates. Balanced, it is ⌈log₂ N⌉ + 1.
    /// </summary>
    public static SpanPredicate Scope(McpProfile profile) =>
        profile.Services.Count == 0
            ? new ServicePredicate(TraceQLOp.Neq, FilterGuard.AuditService)
            : AnyOf(profile.Services, 0, profile.Services.Count);

    private static SpanPredicate AnyOf(IReadOnlyList<string> services, int from, int to)
    {
        if (to - from == 1) return new ServicePredicate(TraceQLOp.Eq, services[from]);
        int middle = from + (to - from) / 2;
        return new OrPredicate(AnyOf(services, from, middle), AnyOf(services, middle, to));
    }

    /// <summary>The depth of a predicate tree, for the test that holds the scope's to its bound.</summary>
    internal static int Depth(SpanPredicate node) => node switch
    {
        AndPredicate and => 1 + Math.Max(Depth(and.Left), Depth(and.Right)),
        OrPredicate or   => 1 + Math.Max(Depth(or.Left), Depth(or.Right)),
        NotPredicate not => 1 + Depth(not.Inner),
        _                => 1,
    };

    /// <summary>
    /// Whether a regular expression stands in the profile's scope, the part of the predicate the
    /// guard joins to the AI's filter (<see cref="Compose"/>) beside the call's service, which is an
    /// equality. The engine's words for a pattern that ran too long name its pattern, and a
    /// pattern of the scope is the profile's, not the AI's to be shown: where the scope holds one,
    /// a refusal is said in general words (<c>TraceTools.Stopped</c>). Today the scope is
    /// equalities of services, so a pattern that runs is the AI's own.
    /// </summary>
    internal static bool ScopeHoldsPattern(McpProfile profile) => HoldsPattern(Scope(profile));

    /// <summary>
    /// Whether <paramref name="predicate"/> holds a regular expression anywhere under its
    /// connectives — walked with a stack, so a scope of a thousand services costs no deep recursion.
    /// </summary>
    internal static bool HoldsPattern(SpanPredicate predicate)
    {
        var pending = new Stack<SpanPredicate>();
        pending.Push(predicate);
        while (pending.TryPop(out var node))
        {
            switch (node)
            {
                case RegexPredicate: return true;
                case AndPredicate and: pending.Push(and.Right); pending.Push(and.Left); break;
                case OrPredicate or:   pending.Push(or.Right);  pending.Push(or.Left);  break;
                case NotPredicate not: pending.Push(not.Inner); break;
            }
        }
        return false;
    }

    // ── Judging a tree ────────────────────────────────────────────────────────

    private sealed class Judge(MaskingPolicy policy, TokenVault vault, IReadOnlyList<string> services)
    {
        public Prepared? Refusal { get; private set; }

        /// <summary>A token is judged, and then left as it is written (<see cref="FilterGuard.Terms.LeavesTokens"/>).</summary>
        public bool LeavesTokens { get; init; }

        public SpanPredicate? Visit(SpanPredicate node)
        {
            switch (node)
            {
                case AndPredicate and:
                    return Visit(and.Left) is { } al && Visit(and.Right) is { } ar ? new AndPredicate(al, ar) : null;
                case OrPredicate or:
                    return Visit(or.Left) is { } ol && Visit(or.Right) is { } orr ? new OrPredicate(ol, orr) : null;
                case NotPredicate not:
                    return Visit(not.Inner) is { } inner ? new NotPredicate(inner) : null;
                case TruePredicate:
                    return node;

                case AttributePredicate attribute:
                    return Attribute(attribute);

                // Presence tells nothing an answer does not: a hidden attribute is shown as a token.
                case AttributePresencePredicate or HttpStatusPresencePredicate:
                    return node;

                // Built-in parts of a span no rule hides, compared with values that are not text
                // the AI wrote: a duration, a status, a kind.
                case DurationPredicate or StatusPredicate or KindPredicate:
                    return node;

                case ServicePredicate service:
                    return IsToken(service.Value, out _)
                        ? Refuse(Prepared.Hidden(TokenOnBuiltIn(service.Value, "service")))
                        : node;

                case NamePredicate name:
                    return Name(name);

                case HttpStatusCodePredicate status:
                    return HttpStatus(status);

                case RegexPredicate regex:
                    return Pattern(regex);

                // Whether a span has a parent: a part of the tree a profile of every service is
                // shown. To one limited to services, a span whose parent it does not see is no root
                // either, and the test would tell of that caller.
                case RootSpanPredicate:
                    return services.Count == 0 ? node : Refuse(Prepared.OutOfScope(RootTestLimited));

                // A span's events and the text of its status are in no answer here, so what a rule hides of them is not decided:
                // a filter on one would say of a value what no answer says.
                case SpanMorePredicate more:
                    return Refuse(Prepared.Unreadable(
                        $"{more.Name} is not available here: no tool shows a span's events or the text of its status yet. " +
                        "{ status = error } finds the spans that failed."));

                default:
                    return Refuse(Prepared.Unreadable(
                        $"{node.GetType().Name} is not available here. A filter may compare attributes (.key) with =, !=, <, <=, >, >=, " +
                        "=~, !~ and nil, and name, service, kind, status and duration."));
            }
        }

        /// <summary>
        /// A regular expression, <c>=~</c> or <c>!~</c>, judged as a comparison of order is: over a
        /// hidden value it is a search for it, so it is refused where a rule hides the attribute in
        /// a service the profile reads, and on the name under a rule on <c>@name</c>. A token in it is
        /// refused wherever it stands: the engine would match the token's own text, not the value.
        /// </summary>
        private SpanPredicate? Pattern(RegexPredicate regex)
        {
            if (SpellsToken(regex.Pattern)) return Refuse(Prepared.Hidden(TokenInPattern(regex.Pattern)));
            return regex.Target switch
            {
                RegexTarget.Attribute when policy.HidesField(MaskingPolicy.AttributePath(regex.Key!), services)
                    => Refuse(Prepared.Hidden(HiddenAttribute("." + regex.Key))),
                RegexTarget.Name when policy.HidesField(McpMaskRule.SpanName, services)
                    => Refuse(Prepared.Hidden(HiddenAttribute("name"))),
                _ => regex,
            };
        }

        private SpanPredicate? Attribute(AttributePredicate attribute)
        {
            string path   = MaskingPolicy.AttributePath(attribute.Key);
            bool equality = attribute.Op is TraceQLOp.Eq or TraceQLOp.Neq;
            if (!attribute.Value.IsNumber && IsToken(attribute.Value.StringVal, out ulong bits))
            {
                // `.amount > "h:…"` would order the hidden value against a visible one, and a few
                // such questions are a binary search for it.
                if (!equality) return Refuse(Prepared.Hidden(TokenMisplaced(attribute.Value.StringVal!)));
                return Resolve(bits, attribute.Value.StringVal!, path, "." + attribute.Key) is { } value
                    ? new AttributePredicate(attribute.Key, attribute.Op, TraceQLValue.FromString(value))
                    : null;
            }
            if (!equality && policy.HidesField(path, services))
                return Refuse(Prepared.Hidden(HiddenAttribute("." + attribute.Key)));
            return attribute;
        }

        /// <summary>
        /// The span's name: a built-in part, compared for equality or for order, and hidden only by a rule
        /// on <see cref="McpMaskRule.SpanName"/> — where a token for it is judged as a token for an
        /// attribute is, by the same function.
        /// </summary>
        private SpanPredicate? Name(NamePredicate name)
        {
            bool equality = name.Op is TraceQLOp.Eq or TraceQLOp.Neq;
            if (IsToken(name.Value, out ulong bits))
            {
                if (!equality) return Refuse(Prepared.Hidden(TokenMisplaced(name.Value)));
                return Resolve(bits, name.Value, McpMaskRule.SpanName, "name") is { } value
                    ? new NamePredicate(name.Op, value)
                    : null;
            }
            if (!equality && policy.HidesField(McpMaskRule.SpanName, services))
                return Refuse(Prepared.Hidden(HiddenAttribute("name")));
            return name;
        }

        /// <summary>
        /// A comparison with the promoted HTTP status — a copy of one of two attributes, so judged
        /// as both: hidden in either, it takes equality only. The answer never shows the column; the
        /// status is seen as the attribute it came from, under the rules.
        /// </summary>
        private SpanPredicate? HttpStatus(HttpStatusCodePredicate status)
        {
            if (status.Op is TraceQLOp.Eq or TraceQLOp.Neq) return status;
            foreach (string key in HttpStatusKeys)
                if (policy.HidesField(key, services)) return Refuse(Prepared.Hidden(HiddenAttribute("." + key)));
            return status;
        }

        /// <summary>The value a token stands for, where it may meet <paramref name="path"/>; null with a refusal otherwise.</summary>
        private string? Resolve(ulong bits, string token, string path, string shown)
        {
            if (!vault.TryResolve(bits, out var entry))
            {
                Refuse(Prepared.Hidden(
                    $"{token} is not a token this server remembers. Tokens can be searched for a limited time after an answer contained them: " +
                    "run the call that produced it again."));
                return null;
            }
            if (!policy.TokenMayMeet(path, entry.Text, entry.IsNumber, services))
            {
                Refuse(Prepared.Hidden(TokenInTheOpen(token, shown)));
                return null;
            }
            return LeavesTokens ? token : entry.Text;
        }

        private SpanPredicate? Refuse(Prepared refusal)
        {
            Refusal ??= refusal;
            return null;
        }
    }

    private static bool IsToken(string? value, out ulong bits)
    {
        bits = 0;
        return value is not null && MaskToken.TryParse(value, out bits);
    }

    /// <summary>
    /// Whether a token is spelled anywhere in <paramref name="pattern"/>: an <c>h:</c> — in either
    /// case, as the pattern is matched — followed by the twelve hex digits of one.
    /// </summary>
    private static bool SpellsToken(string pattern)
    {
        const int Digits = MaskToken.Length - 2;
        // `colon` past the first character, its twelve digits inside the pattern.
        for (int colon = 1; colon + Digits < pattern.Length; colon++)
        {
            if (pattern[colon] != ':' || (pattern[colon - 1] | 0x20) != 'h') continue;
            if (!pattern.AsSpan(colon + 1, Digits).ContainsAnyExcept(HexDigits)) return true;
        }
        return false;
    }

    private static readonly System.Buffers.SearchValues<char> HexDigits =
        System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");

    private const string RootTestLimited =
        "nestedSetParent is not available to a profile limited to services: whether a span has a parent can tell of a span of a " +
        "service this profile does not see.";

    private static string TokenInPattern(string pattern) =>
        $"\"{pattern}\" holds a token for a hidden value: a regular expression would match the token's own text, never the value " +
        "it stands for. A token may only stand as the value of = or != (for example .user.id = \"h:91c0e2aa5d17\").";

    private static string HiddenAttribute(string attribute) =>
        $"{attribute} is hidden: a filter may only test it with = or != (or = nil, != nil). " +
        "Compare it with a token from an earlier answer (for example \"h:91c0e2aa5d17\") or with a value you already have.";

    private static string TokenMisplaced(string token) =>
        $"{token} is a token for a hidden value: it may only stand as the value of = or != " +
        "(for example .user.id = \"h:91c0e2aa5d17\"), never in a comparison of order.";

    private static string TokenOnBuiltIn(string token, string field) =>
        $"{token} is a token for a hidden value, and {field} is a built-in part of a span, which every answer shows as it is. " +
        "Compare a token with an attribute, for example .user.id = \"h:91c0e2aa5d17\".";

    private static string TokenInTheOpen(string token, string attribute) =>
        $"{token} is a token for a hidden value, and {attribute} shows its values as they are stored — whole or in part, " +
        "in some service this profile reads: compared with it, the token would find the value in the open. Compare a token with an attribute " +
        "traces_fields marks \"= only\" (not \"= only, no token\"), or — for a card number, an IIN or an email address a detector hid — " +
        "with the unmarked attribute it was found in.";
}
