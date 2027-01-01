using System.Collections;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using System.Xml.XPath;
using Ameto.Core;
using Ameto.Core.Serialization;
using Ameto.Indexing;

namespace Ameto.Query.Filtering;

/// <summary>
/// Evaluates a compiled <see cref="FilterNode"/> AST against a single <see cref="LogEvent"/>.
///
/// <para>This runs once per CANDIDATE event, not once per returned row, so the per-event
/// allocation is the number that matters. The common shapes — a text or numeric predicate on a
/// property that is one key of the row, dots in its name or none — are read straight out of the
/// event's msgpack into stack scratch and allocate nothing at all (see <c>KeyOf</c>). Everything the probe declines
/// falls back to <c>GetValue</c>, which decodes the value to <c>object?</c> and therefore boxes
/// numbers and builds a string per string; a property already materialised into the event's
/// dictionary takes that road too, since the dictionary is then the cheaper answer.</para>
/// </summary>
public static class FilterEvaluator
{
    /// <summary>Returns true if <paramref name="ev"/> matches the filter.</summary>
    ///
    /// <remarks>
    /// Dispatch is a jump table on <see cref="FilterNode.DispatchKind"/>, not a chain of type tests.
    /// The switch below covers the shapes a log query produces in bulk; everything else falls
    /// through to <see cref="MatchesRare"/>, which is the fifty-arm type switch and stays the
    /// single place that knows how to evaluate the function predicates. A node type that is not
    /// tagged is therefore evaluated correctly, just without the shortcut — see
    /// <see cref="NodeKind"/>.
    /// </remarks>
    public static bool Matches(FilterNode filter, LogEvent ev)
    {
        switch (filter.DispatchKind)
        {
            case NodeKind.MatchAll:    return true;
            case NodeKind.And:         var and = (AndNode)filter;
                                       return Matches(and.Left, ev) && Matches(and.Right, ev);
            case NodeKind.Or:          var or  = (OrNode)filter;
                                       return Matches(or.Left, ev)  || Matches(or.Right, ev);
            case NodeKind.Not:         return !Matches(((NotNode)filter).Operand, ev);
            case NodeKind.Level:       return ev.Level == ((LevelNode)filter).Level;
            case NodeKind.Has:         { var n = (HasNode)filter;       return HasProperty(ev, n.Property, n.Key, n.AnyElement); }
            case NodeKind.IsDefined:   { var n = (IsDefinedNode)filter; return HasProperty(ev, n.Property, n.Key, n.AnyElement); }
            case NodeKind.Compare:     return EvalCompare((CompareNode)filter, ev);
            case NodeKind.TimeCompare: return EvalTimeCompare((TimeCompareNode)filter, ev);
            case NodeKind.TraceIdCompare:
                                       return EvalTraceIdCompare((TraceIdCompareNode)filter, ev);
            case NodeKind.Like:        return EvalLike((LikeNode)filter, ev);
            case NodeKind.StartsWith:  return EvalStartsWith((StartsWithNode)filter, ev);
            case NodeKind.Contains:    return EvalContains((ContainsNode)filter, ev);
            case NodeKind.EndsWith:    return EvalEndsWith((EndsWithNode)filter, ev);
            case NodeKind.In:          return EvalIn((InNode)filter, ev);
            case NodeKind.FreeText:    return EvalFreeText((FreeTextNode)filter, ev);
            default:                   return MatchesRare(filter, ev);
        }
    }

    /// <summary>
    /// As <see cref="Matches"/>, for a filter with a pattern that may run out of time: null where the answer hangs on a
    /// value nothing was learned of. A <c>not</c> of such a value is as unknown as the value, an <c>and</c> with a side
    /// that is false is false and an <c>or</c> with a side that is true is true, whatever the other side is. Only the
    /// chain's own nodes and the two pattern predicates are read here: every other predicate always has an answer.
    /// </summary>
    internal static bool? Decide(FilterNode filter, LogEvent ev, RegexTries tries)
    {
        switch (filter)
        {
            case AndNode and:
                bool? left = Decide(and.Left, ev, tries);
                return left == false ? false : left & Decide(and.Right, ev, tries);
            case OrNode or:
                bool? either = Decide(or.Left, ev, tries);
                return either == true ? true : either | Decide(or.Right, ev, tries);
            case NotNode not:                  return !Decide(not.Operand, ev, tries);
            case RegexMatchNode match:         return DecideRegexMatch(match, ev, tries);
            case RegexExtractCompareNode part: return DecideRegexExtract(part, ev, tries);
            default:                           return Matches(filter, ev);
        }
    }

    /// <summary>
    /// The function predicates — everything the tagged switch above does not shortcut. Kept as
    /// a type switch on purpose: these are dozens of one-off shapes, each already an order of
    /// magnitude more expensive than the dispatch that finds it, and one list of them is easier
    /// to keep true than two.
    /// </summary>
    private static bool MatchesRare(FilterNode filter, LogEvent ev)
    {
        return filter switch
        {
            MatchAllNode                  => true,
            AndNode and                   => Matches(and.Left, ev)  && Matches(and.Right, ev),
            OrNode or                     => Matches(or.Left, ev)   || Matches(or.Right, ev),
            NotNode not                   => !Matches(not.Operand, ev),
            LevelNode lvl                 => ev.Level == lvl.Level,
            HasNode has                   => HasProperty(ev, has.Property, has.Key, has.AnyElement),
            IsDefinedNode def             => HasProperty(ev, def.Property, def.Key, def.AnyElement),
            CompareNode cmp               => EvalCompare(cmp, ev),
            TimeCompareNode tc            => EvalTimeCompare(tc, ev),
            TraceIdCompareNode tid        => EvalTraceIdCompare(tid, ev),
            LikeNode like                 => EvalLike(like, ev),
            StartsWithNode sw             => EvalStartsWith(sw, ev),
            ContainsNode ct               => EvalContains(ct, ev),
            EndsWithNode ew               => EvalEndsWith(ew, ev),
            LengthCompareNode len         => EvalLengthCompare(len, ev),
            ToJsonCompareNode toJson      => EvalToJsonCompare(toJson, ev),
            FromJsonCompareNode fromJson  => EvalFromJsonCompare(fromJson, ev),
            FromJsonPathCompareNode fjp   => EvalFromJsonPathCompare(fjp, ev),
            FromJsonPathLikeNode fjLike   => EvalFromJsonPathLike(fjLike, ev),
            FromJsonPathInNode fjIn       => EvalFromJsonPathIn(fjIn, ev),
            FromJsonPathHasNode fjHas     => EvalFromJsonPathHas(fjHas, ev),
            FromJsonPathStringPredicateNode fjStr => EvalFromJsonPathString(fjStr, ev),
            CoalesceCompareNode coalesce  => EvalCoalesceCompare(coalesce, ev),
            ToLowerCompareNode toLower    => EvalToLowerCompare(toLower, ev),
            ToUpperCompareNode toUpper    => EvalToUpperCompare(toUpper, ev),
            ToNumberCompareNode toNumber  => EvalToNumberCompare(toNumber, ev),
            SubstringCompareNode sub      => EvalSubstringCompare(sub, ev),
            IndexOfCompareNode idx        => EvalIndexOfCompare(idx, ev),
            ReplaceCompareNode repl       => EvalReplaceCompare(repl, ev),
            ConcatCompareNode concat      => EvalConcatCompare(concat, ev),
            TypeOfCompareNode typeOf      => EvalTypeOfCompare(typeOf, ev),
            ElementAtCompareNode element  => EvalElementAtCompare(element, ev),
            KeysCompareNode keys          => EvalKeysCompare(keys, ev),
            ValuesCompareNode values      => EvalValuesCompare(values, ev),
            RoundCompareNode round        => EvalRoundCompare(round, ev),
            NowCompareNode now            => EvalNowCompare(now),
            DateTimeCompareNode dateTime  => EvalDateTimeCompare(dateTime, ev),
            ToIsoStringCompareNode iso    => EvalToIsoStringCompare(iso, ev),
            DatePartCompareNode datePart  => EvalDatePartCompare(datePart, ev),
            TimeOfDayCompareNode tod      => EvalTimeOfDayCompare(tod, ev),
            TimeSpanCompareNode span      => EvalTimeSpanCompare(span, ev),
            TotalMillisecondsCompareNode ms => EvalTotalMillisecondsCompare(ms, ev),
            ToTimeStringCompareNode tstr  => EvalToTimeStringCompare(tstr, ev),
            ToHexStringCompareNode hex    => EvalToHexStringCompare(hex, ev),
            BucketCompareNode bucket      => EvalBucketCompare(bucket, ev),
            OffsetInCompareNode off       => EvalOffsetInCompare(off, ev),
            ArrivedCompareNode arrived    => EvalArrivedCompare(arrived, ev),
            FromXmlCompareNode fromXml    => EvalFromXmlCompare(fromXml, ev),
            FromBase64CompareNode fb64    => EvalFromBase64Compare(fb64, ev),
            ToBase64CompareNode tb64      => EvalToBase64Compare(tb64, ev),
            RegexMatchNode rxm            => EvalRegexMatch(rxm, ev),
            RegexExtractCompareNode rxe   => DecideRegexExtract(rxe, ev, tries: null) == true,
            InNode inNode                 => EvalIn(inNode, ev),
            InSetNode set                 => set.Matches(ev),
            // Answered before the scan, never during it: see FilterScan.
            InSubqueryNode                => throw new InvalidOperationException("A subquery was not run before the filter that has it."),
            FreeTextNode ft               => EvalFreeText(ft, ev),
            // A node type NEITHER tagged nor listed above.
            _                             => UnhandledNode(filter),
        };
    }

    /// <summary>
    /// A node the evaluator cannot answer for THROWS, in every build configuration.
    ///
    /// <para>"Matches nothing, ever" is the most expensive silence a filter has: the query
    /// returns less than it should and nothing anywhere says why. This used to be a
    /// <c>Debug.Fail</c> followed by <c>return false</c>, which was the wrong shape in both
    /// configurations. Release — where CI and every deployment run — compiled the assertion
    /// out and kept the silence. A Debug server (<c>dotnet run</c>) turned it into a FailFast
    /// that killed the process. A throw is what every caller already knows how to report: the
    /// search stream ends in a <c>query-error</c> frame and the server log names the type.</para>
    ///
    /// <para><c>FilterEvaluatorCompletenessTests</c> walks every concrete
    /// <see cref="FilterNode"/> through here, so a node that loses its arm fails the build's
    /// tests rather than a user's query.</para>
    /// </summary>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static bool UnhandledNode(FilterNode node) =>
        throw new UnhandledFilterNodeException(node.GetType());

    /// <summary>
    /// Thrown by <see cref="UnhandledNode"/>, and by nothing else. A type of its own, rather
    /// than a message to match, so the completeness test can tell "this node has no arm" from
    /// whatever an arm throws when it meets a node built without its constructor. Rewording the
    /// message cannot make that test quietly stop finding anything.
    /// </summary>
    internal sealed class UnhandledFilterNodeException(Type nodeType)
        : NotSupportedException(
            $"FilterEvaluator has no arm for {nodeType.Name}, so it cannot say whether an event matches it.");

    // ── Free-text search ────────────────────────────────────────────────────────

    /// <summary>
    /// Maximum property-nesting depth searched by free-text: the DEFAULT depth to which
    /// <c>IndexWalk</c> flattens string values into the index's text filters
    /// (<see cref="IndexingOptions.DefaultMaxPropertyFlattenDepth"/>). A value nested deeper
    /// than this is not indexed by default, so it is not matched here either, or cold-tier
    /// (index-skipped) and hot-tier (full-scan) queries would diverge.
    ///
    /// <para>What free text matches does not follow <c>Indexing.MaxPropertyFlattenDepth</c>: a
    /// server configured to flatten less holds fewer of these values in its index, and asks the
    /// index no free-text question at all (<c>CompiledFilter.ForIndexDepth</c>) — the rows are
    /// read, and match exactly as here.</para>
    /// </summary>
    internal const int MaxFlattenDepth = IndexingOptions.DefaultMaxPropertyFlattenDepth;

    /// <summary>
    /// Bare free-text: every term must appear (case-insensitive substring) in one of
    /// the trigram-indexed text fields — message template, exception type/message, or
    /// any flattened string property value. The field set is kept in lock-step with
    /// <c>IndexWalk</c>'s coverage of text so hot-tier scans and cold-tier
    /// index skips return the same events.
    /// </summary>
    private static bool EvalFreeText(FreeTextNode ft, LogEvent ev)
    {
        foreach (var term in ft.Terms)
            if (!EventContainsTerm(ev, term))
                return false;
        return true;
    }

    private static bool EventContainsTerm(LogEvent ev, string term)
    {
        if (Ci(ev.MessageTemplate, term)) return true;

        // The exception is searched WITHOUT decoding it whenever the decoder carried the raw
        // bytes. This runs per row per term over everything a scan touches, and on a
        // level-split Error segment every row has an exception whose stack trace is 1-5 KB —
        // so reading ev.Exception here built the tree, the inner chain and a UTF-16 copy of
        // every frame for each of them, to look at two strings. RootTextContains reads those
        // same two (Type, Message, root only, Type defaulting to "Exception") straight out of
        // the msgpack, with the same OrdinalIgnoreCase substring test over the same chars.
        //
        // Hot-tier events carry the object and no bytes, so they take the second branch —
        // which is also the one a row takes once something else has already decoded it.
        if (!ev.ExceptionMaterialised && !ev.RawException.IsEmpty)
        {
            if (ExceptionInfo.RootTextContains(ev.RawException, term)) return true;
        }
        else if (ev.Exception is { } ex)
        {
            if (Ci(ex.Type, term))    return true;
            if (Ci(ex.Message, term)) return true;
        }

        return ev.Properties is { } props && PropsContainTerm(props, term, depth: 0);
    }

    /// <summary>
    /// Recursively scans property values for <paramref name="term"/>, mirroring
    /// <c>IndexWalk.WalkValue</c>: nested maps are walked, arrays/lists are
    /// expanded, and only STRING scalars are matched — numbers and bools are not
    /// trigram-indexed, so matching them would desync the cold-tier index fast-path.
    /// The <paramref name="depth"/> guard mirrors the index's flatten-depth limit so a
    /// value nested deeper than <see cref="MaxFlattenDepth"/> (which the index never
    /// trigrammed) is not matched here either.
    /// </summary>
    private static bool PropsContainTerm(Dictionary<string, object?> dict, string term, int depth)
    {
        // Mirrors IndexWalk.WalkMap's `if (depth > _maxFlattenDepth)`.
        if (depth > MaxFlattenDepth) return false;

        foreach (var v in dict.Values)
            if (ValueContainsTerm(v, term, depth))
                return true;
        return false;
    }

    private static bool ValueContainsTerm(object? v, string term, int depth)
    {
        switch (v)
        {
            case string s:
                return Ci(s, term);
            case Dictionary<string, object?> nested:
                return PropsContainTerm(nested, term, depth + 1); // nested map → +1 (arrays don't add depth)
            case IEnumerable seq: // arrays / lists — string is already handled above
                foreach (var item in seq)
                    if (ValueContainsTerm(item, term, depth)) return true;
                return false;
            default:
                return false; // numbers, bools, null — not trigram-indexed
        }
    }

    private static bool Ci(string? haystack, string term) =>
        haystack is not null && TermIn(haystack, term);

    /// <summary>
    /// Free text's test of ONE text: the term anywhere in it, by the ordinal comparison that
    /// ignores case. The one definition, for the event's own strings here and for the texts a
    /// page's columns hold (<see cref="PageFilter"/>).
    /// </summary>
    internal static bool TermIn(ReadOnlySpan<char> text, string term) =>
        text.Contains(term, StringComparison.OrdinalIgnoreCase);

    // ── Property access ───────────────────────────────────────────────────────

    private static bool HasProperty(LogEvent ev, string prop, string? key, bool anyElement)
    {
        // has(items[%].id): some element has it.
        if (anyElement) return AnyElement(ev, prop, 0, static (value, _) => value is not null);

        // `has(@x)` / `isDefined(@x)` is a question about PRESENCE, and LogEvent answers it
        // from the payload's type byte. Going through GetValue reads ev.Exception?.Type, which
        // builds the whole tree — stack trace included — to decide a boolean, for every row
        // the scan touches. LogEvent.HasException is documented as exactly
        // `Exception is not null`, and ExceptionType is the field @x resolves to, so the two
        // readings cannot disagree.
        if (key is null && BuiltinFields.TryResolve(prop, out var builtin) && builtin == BuiltinField.ExceptionType)
            return ev.HasException;

        return IsThere(ev, prop, key);
    }

    /// <summary><see cref="ReadProperty"/> is not null, with nothing made of a value that lies under one key.</summary>
    /// <param name="key">The property's <see cref="KeyOf"/>.</param>
    internal static bool IsThere(LogEvent ev, string prop, string? key) => IsThereUnread(ev, prop, key, out _) ?? GetValue(ev, prop) is not null;

    /// <summary>Whether <see cref="GetValue"/> of the property is something. Null where the value has to be read to know.</summary>
    /// <param name="isList">It is a list, each element of which is a value to a predicate.</param>
    private static bool? IsThereUnread(LogEvent ev, string prop, string? key, out bool isList)
    {
        isList = false;
        if (key is null) return (ev as SpanEvent)?.HasField(prop);
        if (!IsReadByKey(ev, prop)) return null;
        return Ameto.Core.Serialization.LogEventSerializer.HasProperty(ev.RawProperties, key, out bool isNil, out isList) && !isNil;
    }

    /// <summary>
    /// Reads one property the way a predicate reads it — built-in aliases, dotted paths, the
    /// flat-key reading of an OTLP attribute, all of it. Aggregation group keys go through
    /// here so that <c>group by @l</c> and <c>@l = 'Error'</c> can never disagree about what
    /// <c>@l</c> names.
    /// </summary>
    /// <param name="prop">An encoded path — <see cref="PropertyPath.Separator"/>-joined.</param>
    public static object? ReadProperty(LogEvent ev, string prop) => GetValue(ev, prop);

    private static object? GetValue(LogEvent ev, string prop)
    {
        if (ev is SpanEvent span && span.TryReadField(prop, out object? own)) return own;

        // Built-in CLEF fields. Which spellings count as built-in lives in BuiltinFields —
        // the same table CompiledFilter consults to learn which index bucket a field is
        // written to, so an alias accepted here can never be hinted under a name the index
        // has never heard of. Keys with a dot in the user grammar arrive here as
        // PropertyPath.Separator-joined segments (e.g. "@x\u0001type").
        if (BuiltinFields.TryResolve(prop, out var field))
            return ReadBuiltin(ev, field);

        // Fast path: top-level key (no nested path). Probed straight off the event's
        // msgpack — the dictionary is never built for it, which is the difference between
        // one value decoded and the whole property map materialised, per scanned event.
        int sep = prop.IndexOf(PropertyPath.Separator);
        if (sep < 0)
            return ev.TryGetProperty(prop, out var v) ? v : null;

        // A dotted path has two readings, and the order between them is load-bearing (see
        // the flat-key note below). But the walk can only succeed if its FIRST segment is
        // present, and that is one probe — so when it is absent the map still never
        // materialises, which is the common case for OTLP attributes (http.request.method
        // is one flat key, not a three-level tree).
        if (!ev.PropertiesMaterialised)
        {
            var head = prop.AsSpan(0, sep);
            // Presence only — decoding the head would build the very subtree this check
            // exists to avoid building.
            if (PropertyPath.IsIndexSegment(head)
                || !ev.HasNonNullProperty(PropertyPath.SegmentValue(head)))
                return ReadFlatKeyOrNull(ev, prop);
        }

        if (ev.Properties is null) return null;

        // Nested path: walk dictionary tree segment-by-segment.
        object? nested = WalkPath(ev.Properties, prop.AsSpan());
        if (nested is not null) return nested;

        // ...or ONE key that happens to contain dots. Every OTLP semantic-convention
        // attribute is spelled that way (http.request.method, k8s.pod.name), and the grammar
        // read a dotted name only as a walk, so those filters matched nothing at all unless
        // the user knew to write ['http.request.method']. Tried second, so a genuinely nested
        // map keeps the meaning it had.
        return ReadFlatKeyOrNull(ev, prop);
    }

    // ── The unboxed road for a plain top-level property ───────────────────────

    /// <summary>
    /// Longest property value answered out of stack scratch. Past this the general road takes
    /// over, which allocates the string it always did — a value this long is a payload, not
    /// something a text predicate is typed against, and the ceiling is what keeps the scratch
    /// buffer a fixed, small cost on every evaluator frame.
    /// </summary>
    private const int MaxProbeTextChars = 512;

    /// <summary>What the unboxed probe was able to say about a property.</summary>
    internal enum ScalarProbe : byte
    {
        /// <summary>Not answerable here — use <see cref="GetValue"/>, as before.</summary>
        Unavailable,
        /// <summary>Answered: the caller has the value, and no object was made for it.</summary>
        Value,
        /// <summary>Answered: the event does not carry this property at all.</summary>
        Absent,
    }

    /// <summary>
    /// Reads a string property into <paramref name="scratch"/> without allocating, or says it
    /// cannot. Asked where <see cref="IsReadByKey"/>, with the property's <see cref="KeyOf"/>: a
    /// caller asks that BEFORE the scratch buffer exists, because <c>stackalloc</c> zeroes what it
    /// reserves and a kilobyte of that on a road the probe cannot serve is pure loss. It doubled the
    /// cost of <c>@mt like 'Handled%'</c>, which the matcher already rejects at the first character.
    ///
    /// <para><see cref="ScalarProbe.Absent"/> means exactly what a null from
    /// <see cref="GetValue"/> would have meant for the property, so the caller may stop on it.
    /// Anything the probe declines — an array, a nested map, a number, a value past the
    /// scratch ceiling — falls through to the general road unchanged. When the map has already
    /// been materialised the dictionary is the cheaper answer and is left alone; that is also
    /// what keeps last-wins duplicate-key semantics identical, since both roads are the same
    /// walk over the same bytes.</para>
    /// </summary>
    private static ScalarProbe ProbeUserText(LogEvent ev, string key, Span<char> scratch, out int length)
    {
        if (Ameto.Core.Serialization.LogEventSerializer.TryReadPropertyText(
                ev.RawProperties, key, scratch, out length, out bool present))
            return ScalarProbe.Value;

        return present ? ScalarProbe.Unavailable : ScalarProbe.Absent;
    }

    /// <summary>
    /// The same of a number, an integer exactly beside the double nearest to it. <see cref="ScalarProbe.Unavailable"/> of
    /// anything that is no number.
    /// </summary>
    private static ScalarProbe ProbeUserNumber(LogEvent ev, string key, out double number, out Int128 integer, out bool isInteger)
    {
        if (Ameto.Core.Serialization.LogEventSerializer.TryReadPropertyNumber(
                ev.RawProperties, key, out number, out integer, out isInteger, out bool present))
            return ScalarProbe.Value;

        return present ? ScalarProbe.Unavailable : ScalarProbe.Absent;
    }

    /// <summary>
    /// The one key of the event's bytes that <see cref="GetValue"/> reads a property under where nothing is nested in the first
    /// part of its name: the name itself, a dotted one with its dots. Null for a field, and for a path into a list.
    /// </summary>
    internal static string? KeyOf(string prop)
    {
        if (BuiltinFields.TryResolve(prop, out _) || SpanFields.IsOwn(prop)) return null;
        if (prop.IndexOf(PropertyPath.Separator) < 0) return prop;
        return PropertyPath.MayBeFlatKey(prop) && prop.Length <= MaxFlatKeyChars ? prop.Replace(PropertyPath.Separator, '.') : null;
    }

    /// <summary>Whether <see cref="GetValue"/> of the property is, for this event, what lies under its <see cref="KeyOf"/>.</summary>
    private static bool IsReadByKey(LogEvent ev, string prop)
    {
        if (ev.PropertiesMaterialised || ev.RawProperties.IsEmpty) return false;
        int head = prop.IndexOf(PropertyPath.Separator);
        return head < 0 || !ev.HasNonNullProperty(prop.AsSpan(0, head));
    }

    /// <summary>
    /// The text a property is grouped by (<see cref="FilterScan.TextOf"/> of <see cref="ReadProperty"/>), written into
    /// <paramref name="destination"/>: for a reader that looks a row's text up and does not keep it. A string and an integer are
    /// answered here, and that there is nothing; the rest is <see cref="ScalarProbe.Unavailable"/>, as is what does not fit.
    /// </summary>
    /// <param name="key">The property's <see cref="KeyOf"/>.</param>
    internal static ScalarProbe ReadText(LogEvent ev, string prop, string key, Span<char> destination, out int length)
    {
        length = 0;
        return IsReadByKey(ev, prop) ? ReadTextAt(ev, key, destination, out length) : ScalarProbe.Unavailable;
    }

    /// <summary><see cref="ReadText"/> where <see cref="IsReadByKey"/>.</summary>
    private static ScalarProbe ReadTextAt(LogEvent ev, string key, Span<char> destination, out int length)
    {
        var found = ProbeUserText(ev, key, destination, out length);
        return found == ScalarProbe.Unavailable
            && ProbeUserNumber(ev, key, out _, out Int128 integer, out bool isInteger) == ScalarProbe.Value
            && isInteger && integer.TryFormat(destination, out length, default, System.Globalization.CultureInfo.InvariantCulture)
            ? ScalarProbe.Value : found;
    }

    /// <summary>The number a property holds, an integer exactly beside it: for a reader that has something to do with the number alone.</summary>
    /// <param name="key">The property's <see cref="KeyOf"/>.</param>
    internal static ScalarProbe ReadNumber(LogEvent ev, string prop, string key, out double number, out Int128 integer, out bool isInteger)
    {
        number    = 0;
        integer   = 0;
        isInteger = false;
        return IsReadByKey(ev, prop) ? ProbeUserNumber(ev, key, out number, out integer, out isInteger) : ScalarProbe.Unavailable;
    }

    /// <summary>The dotted name read as ONE key, when the grammar allows that reading.</summary>
    private static object? ReadFlatKeyOrNull(LogEvent ev, string prop) =>
        PropertyPath.MayBeFlatKey(prop) ? ReadFlatKey(ev, prop) : null;

    /// <summary>
    /// Longest flat property key probed through the stack. Beyond this the walk's answer
    /// stands; a key this long is not a name anyone types.
    /// </summary>
    private const int MaxFlatKeyChars = 512;

    /// <summary>
    /// Reads a property whose NAME contains the dots the parser split on. Allocation-free —
    /// this runs per event for every dotted-attribute filter, so the flattened spelling is
    /// built in stack scratch and probed through the dictionary's span alternate lookup.
    /// </summary>
    private static object? ReadFlatKey(LogEvent ev, string prop)
    {
        if (prop.Length > MaxFlatKeyChars) return null;

        Span<char> flat = stackalloc char[MaxFlatKeyChars];
        int n = PropertyPath.WriteFlatKey(prop.AsSpan(), flat);
        if (n < 0) return null;

        // Through the event, so an unmaterialised map is probed rather than built — the
        // dotted OTLP spelling is the case that reaches here on every scanned event.
        return ev.TryGetProperty(flat[..n], out var v) ? v : null;
    }

    /// <summary>
    /// Reads one resolved built-in field off the event. A switch over the enum compiles to a
    /// jump table, so the per-event cost is the frozen-dictionary probe in
    /// <see cref="BuiltinFields.TryResolve"/> plus one indirect branch — no allocation.
    /// A field of the events alone is null on a span, whichever road asks for it.
    /// </summary>
    private static object? ReadBuiltin(LogEvent ev, BuiltinField field) => ev is SpanEvent && !SpanFields.Shares(field) ? null : field switch
    {
        BuiltinField.Level                 => ev.Level.ToSeqString(),
        BuiltinField.MessageTemplate       => ev.MessageTemplate,
        BuiltinField.ExceptionType         => ExceptionField(ev, ExceptionInfo.Field.Type),
        BuiltinField.ExceptionMessage      => ExceptionField(ev, ExceptionInfo.Field.Message),
        BuiltinField.ExceptionStack        => ExceptionField(ev, ExceptionInfo.Field.StackTrace),
        BuiltinField.InnerExceptionType    => ExceptionField(ev, ExceptionInfo.Field.InnerType),
        BuiltinField.InnerExceptionMessage => ExceptionField(ev, ExceptionInfo.Field.InnerMessage),
        BuiltinField.ExceptionExists       => ev.HasException ? BoxedTrue : BoxedFalse,
        BuiltinField.Timestamp             => ev.Timestamp.ToString("O"),
        BuiltinField.TraceId               => TraceIdHelper.FormatTraceId(ev.TraceIdHi, ev.TraceIdLo),
        BuiltinField.SpanId                => TraceIdHelper.FormatSpanId(ev.SpanId),
        BuiltinField.EventId               => ev.Id.RawValue,
        BuiltinField.ServiceName           => ev.ServiceName,
        _                                  => null,
    };

    /// <summary>
    /// The two values of <c>@x.exists</c>, boxed once for the process. The field is read per
    /// candidate event and this road hands values back as <c>object?</c>, so boxing the answer
    /// where it is read would allocate on every row a <c>@x.exists = true</c> scan touches.
    /// The answer itself is <see cref="LogEvent.HasException"/>: the payload's lead byte, with
    /// nothing decoded, and the same reading <c>has(@x)</c> takes in <see cref="HasProperty"/>.
    /// </summary>
    private static readonly object BoxedTrue = true, BoxedFalse = false;

    /// <summary>
    /// One field of the event's exception — read out of the bytes wherever the event carries them
    /// (<see cref="ExceptionInfo.ReadField"/>: one string, no tree, no stack trace unless asked for),
    /// and off the tree where something already built it, or set it directly. Reading
    /// <see cref="LogEvent.Exception"/> here decoded the whole tree per candidate row for
    /// <c>@x.type = '…'</c>, stack trace included, on every row of an Error segment the predicate then
    /// rejected. Both roads answer alike: LazyExceptionEvaluationTests holds them to it.
    /// </summary>
    private static string? ExceptionField(LogEvent ev, ExceptionInfo.Field field)
    {
        if (!ev.ExceptionMaterialised && !ev.RawException.IsEmpty)
            return ExceptionInfo.ReadField(ev.RawException, field);

        var x = ev.Exception;
        return field switch
        {
            ExceptionInfo.Field.Type         => x?.Type,
            ExceptionInfo.Field.Message      => x?.Message,
            ExceptionInfo.Field.StackTrace   => x?.StackTrace,
            ExceptionInfo.Field.InnerType    => x?.Inner?.Type,
            ExceptionInfo.Field.InnerMessage => x?.Inner?.Message,
            _                                => null,
        };
    }

    /// <summary>
    /// Walks a separator-delimited path through nested
    /// <see cref="Dictionary{TKey,TValue}"/> objects and <see cref="IList"/>
    /// arrays. A segment carrying <see cref="PropertyPath.IndexMarker"/> is
    /// always treated as a numeric index (valid only against a list); all
    /// other segments are dictionary keys, except that a plain numeric-looking
    /// segment is also accepted as an index when the current node is a list
    /// (so <c>Foo.0</c> still works once <c>Foo</c> resolves to an array).
    /// Stops early and returns null if any segment is missing or the current
    /// node type does not support the requested lookup.
    /// </summary>
    private static object? WalkPath(Dictionary<string, object?> root, ReadOnlySpan<char> path)
    {
        object? current = root;
        while (path.Length > 0)
        {
            int sep   = path.IndexOf(PropertyPath.Separator);
            var seg   = sep < 0 ? path : path[..sep];
            path      = sep < 0 ? default : path[(sep + 1)..];
            if (!TryStep(ref current, seg)) return null;
        }
        return current;
    }

    /// <summary>One segment of <see cref="WalkPath"/>: false when it leads nowhere.</summary>
    private static bool TryStep(ref object? current, ReadOnlySpan<char> seg)
    {
        bool isIndex = PropertyPath.IsIndexSegment(seg);
        var rawSeg   = PropertyPath.SegmentValue(seg);

        if (current is IList list && current is not byte[])
        {
            // One definition of "this segment is a position", shared with everything that
            // has to know which paths reach a list's elements (see TryReadPosition). [%] reads
            // as none: only AnyElementFrom walks it.
            if (!PropertyPath.TryReadPosition(rawSeg, out int idx)) return false;
            if (idx < 0 || idx >= list.Count) return false;
            current = list[idx];
            return true;
        }

        if (isIndex) return false; // numeric index against non-list

        if (current is not Dictionary<string, object?> dict) return false;
        // Use span-based alternate lookup (available in .NET 9+) to avoid
        // allocating a string for rawSeg on every nested-path segment.
        var lookup = dict.GetAlternateLookup<ReadOnlySpan<char>>();
        return lookup.TryGetValue(rawSeg, out current);
    }

    // ── Any element: [%] ──────────────────────────────────────────────────────

    /// <summary>
    /// A predicate on a path with <c>[%]</c>, which stands for any element of the list there: true when
    /// <paramref name="test"/> holds of the value at some element, as it would hold of the same path with that element's
    /// position written in place of the <c>[%]</c> — <c>items[%].id &lt;&gt; 5</c> is <c>items[N].id &lt;&gt; 5</c> for some N
    /// the list has, and an element with no <c>id</c> is read as <c>items[N].id</c> reads it: absent. With no such N — the
    /// list empty, absent, or no list — nothing holds, <c>&lt;&gt;</c> neither. Several <c>[%]</c> are each any element.
    ///
    /// <para>The test is the predicate's own reading of one value, the one its plain road makes of what
    /// <see cref="GetValue"/> gives, so a position and any element cannot come to disagree. A static lambda with the node
    /// as its state: nothing is allocated per event beyond the property map a nested path already builds. The recursion
    /// goes one level per <c>[%]</c> that meets a list, so no deeper than the event's own nesting.</para>
    /// </summary>
    private static bool AnyElement<TState>(LogEvent ev, string prop, TState state, Func<object?, TState, bool> test)
    {
        // The parser puts no [%] first, so the path is nested and its first segment a name — the empty one too, ['']. Absent,
        // no element is there: probed off the payload when the map is not built yet, as GetValue does.
        int sep = prop.IndexOf(PropertyPath.Separator);
        if (sep < 0) return false;
        if (!ev.PropertiesMaterialised)
        {
            var head = prop.AsSpan(0, sep);
            if (PropertyPath.IsIndexSegment(head) || !ev.HasNonNullProperty(PropertyPath.SegmentValue(head))) return false;
        }
        return ev.Properties is { } root && AnyElementFrom(root, prop.AsSpan(), state, test);
    }

    private static bool AnyElementFrom<TState>(object? current, ReadOnlySpan<char> path, TState state, Func<object?, TState, bool> test)
    {
        while (path.Length > 0)
        {
            int sep = path.IndexOf(PropertyPath.Separator);
            var seg = sep < 0 ? path : path[..sep];
            path    = sep < 0 ? default : path[(sep + 1)..];

            if (PropertyPath.IsAnyElement(seg))
            {
                if (current is not IList list || current is byte[]) return false;   // no list, no element
                for (int i = 0; i < list.Count; i++)
                    if (AnyElementFrom(list[i], path, state, test)) return true;
                return false;
            }
            // Not there. Before a [%] that is still to come, no element is reached; past the last one, the element's
            // value is absent, as the path with its position reads it.
            if (!TryStep(ref current, seg))
                return !PropertyPath.HasAnyElement(path) && test(null, state);
        }
        return test(current, state);
    }

    // ── Comparison ────────────────────────────────────────────────────────────

    /// <summary>
    /// Chronological <c>@t</c> comparison — tick math against the literal parsed once at
    /// compile time (see <see cref="TimeCompareNode"/>), replacing a per-event ISO render
    /// plus ordinal string compare.
    /// </summary>
    private static bool EvalTimeCompare(TimeCompareNode node, LogEvent ev) => TimeHolds(node, ev.Timestamp.UtcTicks);

    /// <summary>The verdict of an <c>@t</c> comparison for an event stamped <paramref name="utcTicks"/> — for a reader that has the tick and no event.</summary>
    internal static bool TimeHolds(TimeCompareNode node, long utcTicks)
    {
        long a = utcTicks, b = node.Ticks;
        return node.Op switch
        {
            CompareOp.Eq => a == b,
            CompareOp.Ne => a != b,
            CompareOp.Lt => a <  b,
            CompareOp.Le => a <= b,
            CompareOp.Gt => a >  b,
            CompareOp.Ge => a >= b,
            _            => false,
        };
    }

    /// <summary>
    /// Integer <c>@tr</c> / <c>@sp</c> equality against the literal parsed once at compile time
    /// (see <see cref="TraceIdCompareNode"/>). An absent id (all zero) renders as null, which the
    /// string path answered as "not equal" — so <c>=</c> needs presence and <c>!=</c> is its
    /// exact negation.
    /// </summary>
    private static bool EvalTraceIdCompare(TraceIdCompareNode node, LogEvent ev) =>
        node.IsSpan ? SpanIdHolds(node, ev.SpanId) : TraceIdHolds(node, ev.TraceIdHi, ev.TraceIdLo);

    /// <summary>The verdict of an <c>@tr</c> comparison for an event with this trace id (zeros when it has none).</summary>
    internal static bool TraceIdHolds(TraceIdCompareNode node, ulong hi, ulong lo)
    {
        bool eq = (hi | lo) != 0 && hi == node.Hi && lo == node.Lo;
        return node.Op == CompareOp.Eq ? eq : !eq;
    }

    /// <summary>The verdict of an <c>@sp</c> comparison for an event with this span id (0 when it has none).</summary>
    internal static bool SpanIdHolds(TraceIdCompareNode node, ulong spanId)
    {
        bool eq = spanId != 0 && spanId == node.Lo;
        return node.Op == CompareOp.Eq ? eq : !eq;
    }

    /// <summary>
    /// The scalar comparison exactly as a <see cref="CompareNode"/> applies it to a non-list
    /// value — exposed so the header predicate can pre-compute a level's or a service name's
    /// verdict with the SAME semantics the per-event evaluation has (a verdict computed any
    /// other way would be a second definition of <c>=</c>).
    /// </summary>
    internal static bool CompareValues(object? actual, object? expected, CompareOp op)
        => CompareProperty(actual, expected, op);

    /// <summary>Same for a non-list, non-null value against an <c>in (...)</c> list.</summary>
    internal static bool InValues(object? actual, object?[] values)
        => actual is not null && MatchesInValues(actual, values);

    private static bool EvalCompare(CompareNode node, LogEvent ev)
    {
        if (node.AnyElement)
        {
            bool    twoProps = node.RightProperty is not null;   // a right side has no [%]: the parser refuses one there
            object? rightV   = twoProps ? GetValue(ev, node.RightProperty!) : node.Value;
            return AnyElement(ev, node.Property, (rightV, node.Op, twoProps),
                              static (value, s) => CompareAgainst(value, s.rightV, s.Op, s.twoProps));
        }

        // THE UNBOXED ROAD. It engages when the right operand is a LITERAL that is a text or a
        // number — not another property, not a bool — and the left is one key of the row
        // (CompareNode.Key) that has one of the same. Under exactly those conditions
        // CompareProperty() is provably its numeric tail or its text one, and nothing else.
        // Everything outside that falls through with its semantics untouched.
        //
        // Of null the question is whether there is a value: what the value is is not looked at.
        if (node.Value is null && node.RightProperty is null)
        {
            if (IsThereUnread(ev, node.Property, node.Key, out bool isList) is { } isThere && !isList)
                return node.Op == (isThere ? CompareOp.Ne : CompareOp.Eq);
        }
        else if (node.Key is { } key)
        {
            if (IsReadByKey(ev, node.Property) && CompareByKey(ev, key, node) is { } holds) return holds;
        }
        // A span's own number is one there always is.
        else if (ev is SpanEvent span && node.Property == SpanFields.Duration && node.Value is { } literal)
            return DoubleHolds(span.Milliseconds, literal, node.Op);

        // Inline MatchAny: avoids closure/delegate allocation on every event
        object? actual = GetValue(ev, node.Property);

        // `A = B`: the right operand is read off the same event, not off the AST.
        bool   twoProperties = node.RightProperty is not null;
        object? right        = twoProperties ? GetValue(ev, node.RightProperty!) : node.Value;

        return CompareAgainst(actual, right, node.Op, twoProperties);
    }

    /// <summary>
    /// The comparison with a literal of what lies under <paramref name="key"/> in the row's bytes, with no object made of it;
    /// null of what is neither a number nor a text, and of a long text. As the literal, so most often the value: what the one is,
    /// the other is looked for as first.
    ///
    /// <para>Not there is not "false": null against a literal is true for <c>!=</c>.</para>
    /// </summary>
    private static bool? CompareByKey(LogEvent ev, string key, CompareNode node) =>
        node.Value is string ? CompareTextByKey(ev, key, node)   ?? CompareNumberByKey(ev, key, node)
                             : CompareNumberByKey(ev, key, node) ?? CompareTextByKey(ev, key, node);

    /// <summary>
    /// A number is handed back as it was written — an integer exactly, a float as a double — and compared as the general road
    /// compares the same value, whatever the literal (<see cref="IndexValueForms.CompareNumber"/> goes on to the same two): an id
    /// past 2^53 is compared exactly here too.
    /// </summary>
    private static bool? CompareNumberByKey(LogEvent ev, string key, CompareNode node) =>
        ProbeUserNumber(ev, key, out double number, out Int128 integer, out bool isInteger) switch
        {
            ScalarProbe.Value  => isInteger ? IntegerHolds(integer, node.Value!, node.Op) : DoubleHolds(number, node.Value!, node.Op),
            ScalarProbe.Absent => AbsentHolds(node.Op),
            _                  => null,
        };

    /// <summary>A text goes by its letters, with a number too: <c>Elapsed > 100</c> for an <c>Elapsed</c> that is a string.</summary>
    private static bool? CompareTextByKey(LogEvent ev, string key, CompareNode node)
    {
        Span<char> scratch = stackalloc char[MaxProbeTextChars];
        return ProbeUserText(ev, key, scratch, out int length) switch
        {
            ScalarProbe.Value  => TextHolds(scratch[..length], node.Text, node.Op),
            ScalarProbe.Absent => AbsentHolds(node.Op),
            _                  => null,
        };
    }

    /// <summary>A comparison against one value read: any element of a list, the value itself otherwise.</summary>
    private static bool CompareAgainst(object? actual, object? right, CompareOp op, bool twoProperties)
    {
        if (actual is IList list && actual is not byte[] && actual is not string)
        {
            for (int i = 0; i < list.Count; i++)
                if (CompareProperty(list[i], right, op, twoProperties)) return true;
            return false;
        }
        return CompareProperty(actual, right, op, twoProperties);
    }

    // ── One value ───────────────────────────────────────────────────────────
    //
    // The predicates over ONE property — a comparison with a literal, in, like, startsWith,
    // contains, endsWith, has — read the property and judge what it holds. HoldsFor is that
    // judgement for a property that holds one value and not a list of them: what each Eval…
    // above answers once GetValue has handed it <paramref name="value"/>. A reader that knows what
    // a property holds without an event in hand (a page's column: ValueTest) answers by it.

    /// <summary>Whether <paramref name="node"/> is a predicate <see cref="HoldsFor"/> answers, and the property it reads.</summary>
    internal static bool IsValueTest(FilterNode node, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? property)
    {
        property = node switch
        {
            CompareNode { RightProperty: null } cmp => cmp.Property,
            InNode inNode                           => inNode.Property,
            LikeNode like                           => like.Property,
            StartsWithNode sw                       => sw.Property,
            ContainsNode ct                         => ct.Property,
            EndsWithNode ew                         => ew.Property,
            HasNode has                             => has.Property,
            IsDefinedNode def                       => def.Property,
            _                                       => null,
        };
        return property is not null;
    }

    /// <summary>
    /// What <paramref name="test"/> (<see cref="IsValueTest"/>) answers for an event whose property
    /// reads as <paramref name="value"/>: null for a property that is not there or is nil, else a
    /// string, a bool or a number. Not for a list or a map — a list matches by any of its elements,
    /// and that is the caller's loop.
    /// </summary>
    internal static bool HoldsFor(FilterNode test, object? value) => test switch
    {
        CompareNode cmp   => CompareProperty(value, cmp.Value, cmp.Op),
        InNode inNode     => InValues(value, inNode.Values),
        LikeNode like     => LikeAgainst(value, like),
        StartsWithNode sw => StartsWithAgainst(value, sw, sw.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
        ContainsNode ct   => ContainsAgainst(value, ct, ct.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
        EndsWithNode ew   => EndsWithAgainst(value, ew, ew.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
        HasNode or IsDefinedNode => value is not null,
        _                 => throw new ArgumentException($"{test.GetType().Name} is not a predicate over one value.", nameof(test)),
    };

    // ── The numeric road, for a reader that has the number already ────────────
    //
    // A page of a segment keeps a property's numbers side by side, and a filter that reads them
    // there (PageFilter) rules rows out before they are built. It may do that only by the
    // comparison EvalCompare makes, so that comparison is these three members, and EvalCompare's
    // unboxed road is written in them: there is no second definition to drift.

    /// <summary>The verdict for a property that holds the integer <paramref name="value"/>.</summary>
    internal static bool IntegerHolds(Int128 value, object literal, CompareOp op)
        => Holds(IndexValueForms.CompareInteger(value, literal), op);

    /// <summary>The verdict for a property that holds the float <paramref name="value"/>.</summary>
    internal static bool DoubleHolds(double value, object literal, CompareOp op)
        => Holds(IndexValueForms.CompareDouble(value, literal), op);

    /// <summary>The verdict for an event that does not have the property: <c>!=</c> holds, and nothing else.</summary>
    internal static bool AbsentHolds(CompareOp op) => op is CompareOp.Ne;

    /// <summary>
    /// Applies <paramref name="predicate"/> to <paramref name="value"/>.
    /// When the value is an array/list (but not a byte array, which represents
    /// binary payloads), returns true if <em>any</em> element satisfies the
    /// predicate — enabling expressions like <c>Tags = 'foo'</c> against an
    /// array property.
    /// </summary>
    private static bool MatchAny(object? value, Func<object?, bool> predicate)
    {
        if (value is IList list && value is not byte[] && value is not string)
        {
            for (int i = 0; i < list.Count; i++)
                if (predicate(list[i])) return true;
            return false;
        }
        return predicate(value);
    }

    /// <summary>
    /// Deep structural equality for the values MessagePack deserialisation produces
    /// (null / string / bool / numbers / byte[] / List / Dictionary). Mirrors the old
    /// JSON-string equality: dictionary entries compare in enumeration order, and
    /// numbers compare across types (1L == 1.0, as both serialised to "1").
    /// </summary>
    private static bool StructuralEquals(object? a, object? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;

        // byte[] first — it is an IList and must not fall into the list branch.
        if (a is byte[] ab) return b is byte[] bb && ab.AsSpan().SequenceEqual(bb);
        if (b is byte[]) return false;

        if (a is string sa) return b is string sb && string.Equals(sa, sb, StringComparison.Ordinal);
        if (b is string) return false;

        if (a is bool ba) return b is bool bb2 && ba == bb2;
        if (b is bool) return false;

        bool aNum = IsNumeric(a), bNum = IsNumeric(b);
        if (aNum || bNum) return aNum && bNum && ToDouble(a) == ToDouble(b);

        if (a is IDictionary da)
        {
            if (b is not IDictionary db || da.Count != db.Count) return false;
            var ea = da.GetEnumerator();
            var eb = db.GetEnumerator();
            while (ea.MoveNext())
            {
                if (!eb.MoveNext()) return false;
                if (!StructuralEquals(ea.Key, eb.Key)) return false;
                if (!StructuralEquals(ea.Value, eb.Value)) return false;
            }
            return !eb.MoveNext();
        }
        if (b is IDictionary) return false;

        if (a is IList la)
        {
            if (b is not IList lb || la.Count != lb.Count) return false;
            for (int i = 0; i < la.Count; i++)
                if (!StructuralEquals(la[i], lb[i])) return false;
            return true;
        }
        if (b is IList) return false;

        return a.Equals(b);
    }

    internal static bool IsNumeric(object o) =>
        o is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;

    /// <summary>How the numeric tail of <see cref="Compare(object?, object?, CompareOp, NumberRule)"/> compares.</summary>
    private enum NumberRule : byte
    {
        /// <summary>A computed value against a literal: doubles, equal within 1e-15.</summary>
        Tolerant,
        /// <summary>A property against a literal: in the property's own terms (<see cref="IndexValueForms.CompareNumber"/>).</summary>
        AgainstValue,
        /// <summary>Two properties: by the exact numbers they hold (<see cref="IndexValueForms.CompareProperties"/>).</summary>
        AgainstProperty,
    }

    /// <summary>
    /// A PROPERTY compared with a value — <c>Ratio = 0.3</c>, <c>OrderNo &gt; 5</c> — which is what
    /// the segment index answers for, so a number compares in the property's own terms
    /// (<see cref="IndexValueForms.CompareNumber"/>): an integer exactly, as the integer it is; a
    /// double as a double, by IEEE equality, the value read as the double nearest it. Against
    /// another property (<paramref name="rightIsProperty"/>, <c>A = B</c>) two numbers compare by
    /// the exact numbers they hold, so <c>A = B</c> and <c>B = A</c> agree.
    ///
    /// <para>It used to be the tolerant comparison below, and that cost rows. Through a double,
    /// every integer past 2^53 that rounds to the same one was equal — order
    /// 1234567890123456789 was …790 too — and the 1e-15 tolerance made <c>Ratio = 0.3</c> take a
    /// stored <c>0.1 + 0.2</c>. Neither set can be listed by an index that files each value under
    /// its own digits, so both held only while the events were hot: the flushed group was asked
    /// for the literal's forms, had none of them, and was dropped. Now a literal names one integer
    /// and one double, and the index is asked for both — and for -0.0 beside 0, which IEEE makes
    /// equal.</para>
    /// </summary>
    private static bool CompareProperty(object? left, object? right, CompareOp op, bool rightIsProperty = false)
        => Compare(left, right, op, rightIsProperty ? NumberRule.AgainstProperty : NumberRule.AgainstValue);

    /// <summary>
    /// A COMPUTED value compared with a literal — <c>bucket(…)</c>, <c>round(…)</c>,
    /// <c>coalesce(…)</c> and the rest. Its numbers keep the 1e-15 tolerance: arithmetic such as
    /// <c>bucket(Ratio, 0.1)</c> lands a hair off the literal it is meant to equal
    /// (0.31000000000000005 for 0.31), and no index is ever asked about a function's result.
    /// </summary>
    private static bool Compare(object? left, object? right, CompareOp op)
        => Compare(left, right, op, NumberRule.Tolerant);

    private static bool Compare(object? left, object? right, CompareOp op, NumberRule numbers)
    {
        if (left is null && right is null) return op is CompareOp.Eq;
        if (left is null || right is null) return op is CompareOp.Ne;

        if (left is IDictionary || right is IDictionary ||
            (left is IList && left is not byte[] && left is not string) ||
            (right is IList && right is not byte[] && right is not string))
        {
            if (op is not (CompareOp.Eq or CompareOp.Ne)) return false;
            // Structural comparison — same semantics as the old serialise-both-sides-to-JSON
            // equality (ordered dictionary entries, cross-type numeric equality), without
            // allocating two JSON strings per compared event.
            bool eq = StructuralEquals(left, right);
            return op == CompareOp.Eq ? eq : !eq;
        }

        // Bool comparison — must come before numeric path; ToDouble(bool) → NaN. A bool equals a
        // bool, or the TEXT of one: 'true' / 'false', in any case. Anything else — 0, 1, 'no',
        // 'banana' — is not a bool and equals none, so `!=` holds for it.
        //
        // It used to read every text but "true" as false, so a stored false equalled 'banana',
        // 0 and 1 alike. No index can follow that without asking for "false" on behalf of every
        // string and number literal, which would pass every page that holds a false — an index
        // would stop pruning plain string equality. It held only
        // while the events were hot; the flushed group was dropped.
        if (left is bool lb)
        {
            bool? rb = right is bool rb2 ? rb2 : BoolText(Text(right));
            if (rb is null) return op is CompareOp.Ne;
            return op is CompareOp.Eq ? lb == rb
                 : op is CompareOp.Ne ? lb != rb
                 : false;
        }

        // String comparison
        if (left is string ls)
        {
            // No ToString() when the right side is already a string — which it is for every
            // literal a filter carries, and this runs per candidate event. A number reads as
            // its invariant text, the same on every host: `Code = 2.5` is "2.5", never "2,5".
            return TextHolds(ls, LiteralText(right), op);
        }

        // Numeric comparison: a property's exactly, in its own terms or against another property's
        // number; a computed value's through doubles with the tolerance (see the rules above).
        return numbers switch
        {
            NumberRule.AgainstValue    => Holds(IndexValueForms.CompareNumber(left, right), op),
            NumberRule.AgainstProperty => Holds(IndexValueForms.CompareProperties(left, right), op),
            _                          => CompareComputed(left, right, op),
        };
    }

    /// <summary>
    /// The text a value is compared as when the other side of the comparison is a string: itself,
    /// or what <see cref="Text"/> reads it as.
    /// </summary>
    internal static string LiteralText(object? right) => right as string ?? Text(right) ?? string.Empty;

    /// <summary>
    /// A STRING compared with <paramref name="rs"/>, the text of the other side
    /// (<see cref="LiteralText"/>): without regard to case, by the ordinal order of the characters.
    /// The one comparison of text there is — <see cref="Compare(object?, object?, CompareOp, NumberRule)"/>
    /// makes it for a string it holds, and a reader that has the characters and no string
    /// (<see cref="ValueTest"/>) makes it here.
    /// </summary>
    internal static bool TextHolds(ReadOnlySpan<char> ls, string rs, CompareOp op)
    {
        // EQUALITY IS NOT AN ORDERING QUESTION. `@l = 'Error'` — the commonest predicate
        // in the product — went through string.Compare, which walks both strings to work
        // out WHICH is greater; Equals checks the lengths first and gives up on the
        // overwhelming majority of non-matches without reading a character, and compares
        // the rest vectorised. The answer is the same by construction: over the SAME
        // comparison type, Compare(a, b, cmp) == 0 is the definition of Equals(a, b, cmp).
        // That comparison type is OrdinalIgnoreCase here, not a culture-aware one, so there
        // is no linguistic collation being dropped either.
        if (op is CompareOp.Eq or CompareOp.Ne)
        {
            bool eq = ls.Equals(rs, StringComparison.OrdinalIgnoreCase);
            return op is CompareOp.Eq ? eq : !eq;
        }

        int cmp = ls.CompareTo(rs, StringComparison.OrdinalIgnoreCase);
        return op switch
        {
            CompareOp.Lt => cmp <  0,
            CompareOp.Le => cmp <= 0,
            CompareOp.Gt => cmp >  0,
            CompareOp.Ge => cmp >= 0,
            _            => false,
        };
    }

    /// <summary>
    /// Whether <paramref name="op"/> holds for two numbers that compare as <paramref name="order"/> —
    /// the same reading the index's value forms are built from. A pair that does not order — a side
    /// no number of its kind, or NaN — satisfies no operator, <c>!=</c> included, as it never did;
    /// a pair known to differ but not which way satisfies <c>!=</c> alone.
    /// </summary>
    private static bool Holds(IndexValueForms.NumberOrder order, CompareOp op) => op switch
    {
        CompareOp.Eq => order == IndexValueForms.NumberOrder.Equal,
        CompareOp.Ne => order is IndexValueForms.NumberOrder.Less or IndexValueForms.NumberOrder.Greater
                              or IndexValueForms.NumberOrder.Unequal,
        CompareOp.Lt => order == IndexValueForms.NumberOrder.Less,
        CompareOp.Le => order is IndexValueForms.NumberOrder.Less or IndexValueForms.NumberOrder.Equal,
        CompareOp.Gt => order == IndexValueForms.NumberOrder.Greater,
        CompareOp.Ge => order is IndexValueForms.NumberOrder.Greater or IndexValueForms.NumberOrder.Equal,
        _            => false,
    };

    /// <summary>
    /// The numeric tail of <see cref="Compare(object?, object?, CompareOp)"/> — a computed value
    /// against a literal, through doubles, with equality inside 1e-15. Text that reads as no number, and text that
    /// names NaN, compare as they do with a property (<see cref="IndexValueForms.CompareDouble"/>): the value
    /// <c>coalesce(P, 0)</c> and <c>elementAt(P, 0)</c> give is the event's own.
    /// </summary>
    private static bool CompareComputed(object left, object right, CompareOp op)
    {
        double r = ToDouble(right);
        return double.IsNaN(r) ? Holds(IndexValueForms.CompareNumber(left, right), op) : CompareNumbers(ToDouble(left), r, op);
    }

    /// <summary>Two infinities of one sign are equal, and have no difference to hold to the tolerance.</summary>
    private static bool CompareNumbers(double left, double right, CompareOp op) => op switch
    {
        CompareOp.Eq => left == right || Math.Abs(left - right) < 1e-15,
        CompareOp.Ne => left != right && Math.Abs(left - right) >= 1e-15,
        CompareOp.Lt => left <  right,
        CompareOp.Le => left <= right,
        CompareOp.Gt => left >  right,
        CompareOp.Ge => left >= right,
        _            => false,
    };

    // ── String predicates ─────────────────────────────────────────────────────

    private static bool EvalLike(LikeNode node, LogEvent ev)
    {
        if (node.AnyElement) return AnyElement(ev, node.Property, node, static (value, n) => LikeAgainst(value, n));

        // Built-ins are resolved here rather than inside GetValue so the name is looked up ONCE
        // per event however the value is eventually read — the probe below needs to know it is
        // not a built-in, and asking twice cost more than the probe saves.
        if (BuiltinFields.TryResolve(node.Property, out var field))
            return LikeAgainst(ReadBuiltin(ev, field), node);

        // The unboxed road: a string property that is one key of the row is compared straight out
        // of the event's msgpack, so the string the old road allocated for every candidate event is
        // never built. Anything the probe cannot answer falls through untouched.
        if (node.Key is { } key && IsReadByKey(ev, node.Property))
        {
            Span<char> scratch = stackalloc char[MaxProbeTextChars];
            switch (ProbeUserText(ev, key, scratch, out int len))
            {
                case ScalarProbe.Value:  return LikeMatchFast(scratch[..len], node);
                case ScalarProbe.Absent: return false;
            }
        }

        return LikeAgainst(GetValue(ev, node.Property), node);
    }

    /// <summary>
    /// LIKE against an already-read value: match-any over a list, inlined so there is no
    /// closure per event, and the pre-lowercased pattern so there is no ToLowerInvariant either.
    /// </summary>
    private static bool LikeAgainst(object? val, LikeNode node)
    {
        if (val is IList list && val is not byte[] && val is not string)
        {
            for (int i = 0; i < list.Count; i++)
                if (Text(list[i]) is { } s && LikeMatchFast(s.AsSpan(), node)) return true;
            return false;
        }
        return Text(val) is { } sv && LikeMatchFast(sv.AsSpan(), node);
    }

    private static bool EvalStartsWith(StartsWithNode node, LogEvent ev)
    {
        var cmp = node.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (node.AnyElement)
            return AnyElement(ev, node.Property, (node, cmp), static (value, s) => StartsWithAgainst(value, s.node, s.cmp));

        if (BuiltinFields.TryResolve(node.Property, out var field))
            return StartsWithAgainst(ReadBuiltin(ev, field), node, cmp);

        if (node.Key is { } key && IsReadByKey(ev, node.Property))
        {
            Span<char> scratch = stackalloc char[MaxProbeTextChars];
            switch (ProbeUserText(ev, key, scratch, out int len))
            {
                case ScalarProbe.Value:  return scratch[..len].StartsWith(node.Prefix, cmp);
                case ScalarProbe.Absent: return false;
            }
        }

        return StartsWithAgainst(GetValue(ev, node.Property), node, cmp);
    }

    /// <summary>Inline match-any: no closure allocation per event.</summary>
    private static bool StartsWithAgainst(object? val, StartsWithNode node, StringComparison cmp)
    {
        if (val is IList list && val is not byte[] && val is not string)
        {
            for (int i = 0; i < list.Count; i++)
                if (Text(list[i]) is { } s && s.StartsWith(node.Prefix, cmp)) return true;
            return false;
        }
        return Text(val) is { } sv && sv.StartsWith(node.Prefix, cmp);
    }

    private static bool EvalContains(ContainsNode node, LogEvent ev)
    {
        var cmp = node.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (node.AnyElement)
            return AnyElement(ev, node.Property, (node, cmp), static (value, s) => ContainsAgainst(value, s.node, s.cmp));

        if (BuiltinFields.TryResolve(node.Property, out var field))
            return ContainsAgainst(ReadBuiltin(ev, field), node, cmp);

        if (node.Key is { } key && IsReadByKey(ev, node.Property))
        {
            Span<char> scratch = stackalloc char[MaxProbeTextChars];
            switch (ProbeUserText(ev, key, scratch, out int len))
            {
                case ScalarProbe.Value:  return scratch[..len].Contains(node.Text, cmp);
                case ScalarProbe.Absent: return false;
            }
        }

        return ContainsAgainst(GetValue(ev, node.Property), node, cmp);
    }

    /// <summary>Inline match-any: no closure allocation per event.</summary>
    private static bool ContainsAgainst(object? val, ContainsNode node, StringComparison cmp)
    {
        if (val is IList list && val is not byte[] && val is not string)
        {
            for (int i = 0; i < list.Count; i++)
                if (Text(list[i]) is { } s && s.Contains(node.Text, cmp)) return true;
            return false;
        }
        return Text(val) is { } sv && sv.Contains(node.Text, cmp);
    }

    private static bool EvalEndsWith(EndsWithNode node, LogEvent ev)
    {
        var cmp = node.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (node.AnyElement)
            return AnyElement(ev, node.Property, (node, cmp), static (value, s) => EndsWithAgainst(value, s.node, s.cmp));

        if (BuiltinFields.TryResolve(node.Property, out var field))
            return EndsWithAgainst(ReadBuiltin(ev, field), node, cmp);

        if (node.Key is { } key && IsReadByKey(ev, node.Property))
        {
            Span<char> scratch = stackalloc char[MaxProbeTextChars];
            switch (ProbeUserText(ev, key, scratch, out int len))
            {
                case ScalarProbe.Value:  return scratch[..len].EndsWith(node.Suffix, cmp);
                case ScalarProbe.Absent: return false;
            }
        }

        return EndsWithAgainst(GetValue(ev, node.Property), node, cmp);
    }

    /// <summary>Inline match-any: no closure allocation per event.</summary>
    private static bool EndsWithAgainst(object? val, EndsWithNode node, StringComparison cmp)
    {
        if (val is IList list && val is not byte[] && val is not string)
        {
            for (int i = 0; i < list.Count; i++)
                if (Text(list[i]) is { } s && s.EndsWith(node.Suffix, cmp)) return true;
            return false;
        }
        return Text(val) is { } sv && sv.EndsWith(node.Suffix, cmp);
    }

    private static bool EvalLengthCompare(LengthCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            object? length = e switch
            {
                string s => s.Length,
                IList list when e is not byte[] => list.Count,
                _ => null,
            };
            return Compare(length, node.Value, node.Op);
        });
    }

    /// <summary>
    /// How <c>ToJson</c> and <c>values</c> write a value. The serializer's defaults throw on two values an
    /// event may hold, and one such event ended the search: a NaN or an infinity, written here under the name the event's
    /// own JSON gives it, and a value nested past 64 levels — <see cref="LogEventSerializer.MaxValueNesting"/> containers
    /// are read, with a scalar in the last one and <c>values</c>' own list around them.
    /// </summary>
    private static readonly JsonSerializerOptions _valueJson = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        MaxDepth       = LogEventSerializer.MaxValueNesting + 8,
    };

    private static bool EvalToJsonCompare(ToJsonCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            string json = JsonSerializer.Serialize(e, _valueJson);
            return Compare(json, node.Value, node.Op);
        });
    }

    private static bool EvalFromJsonCompare(FromJsonCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            if (e is not string s || s.Length == 0) return false;
            try
            {
                using var doc = JsonDocument.Parse(s);
                var parsed = ConvertJsonElement(doc.RootElement);
                return Compare(parsed, node.Value, node.Op);
            }
            catch { return false; }
        });
    }

    private static bool EvalFromJsonPathCompare(FromJsonPathCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            // Fast guard: only attempt JSON parse if the string looks like JSON.
            // GetValue returns null when property is absent → MatchAny returns false
            // without ever reaching this lambda, so no parse is attempted.
            if (e is not string s || !LooksLikeJson(s)) return false;
            try
            {
                using var doc = JsonDocument.Parse(s);
                var element = WalkJsonElementPath(doc.RootElement, node.Path);
                if (element is null) return false;
                var converted = ConvertJsonElement(element.Value);
                return Compare(converted, node.Value, node.Op);
            }
            catch { return false; }
        });
    }

    // Shared fast-guard: skip JsonDocument.Parse for strings that cannot be JSON.
    // Called before every fromJson eval. MatchAny handles the null/absent case.
    internal static bool LooksLikeJson(string s)
    {
        int start = s.AsSpan().IndexOfAnyExcept(" \t\r\n");   // what JSON takes for white space
        if (start < 0) return false;
        var c = s[start];
        return c == '{' || c == '[' || c == '"'
            || c == 't' || c == 'f' || c == 'n'
            || (c >= '0' && c <= '9') || c == '-';
    }

    private static bool EvalFromJsonPathLike(FromJsonPathLikeNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            if (e is not string s || !LooksLikeJson(s)) return false;
            try
            {
                using var doc = JsonDocument.Parse(s);
                var element = WalkJsonElementPath(doc.RootElement, node.Path);
                if (element is null) return false;
                var str = GetElementString(element.Value);
                return str is not null && LikeMatch(str, node.Pattern);
            }
            catch { return false; }
        });
    }

    private static bool EvalFromJsonPathIn(FromJsonPathInNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            if (e is not string s || !LooksLikeJson(s)) return false;
            try
            {
                using var doc = JsonDocument.Parse(s);
                var element = WalkJsonElementPath(doc.RootElement, node.Path);
                if (element is null) return false;
                var converted = ConvertJsonElement(element.Value);
                string elemStr = Text(converted) ?? string.Empty;
                foreach (var item in node.Values)
                    if (string.Equals(elemStr, Text(item) ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                        return true;
                return false;
            }
            catch { return false; }
        });
    }

    private static bool EvalFromJsonPathHas(FromJsonPathHasNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            if (e is not string s || !LooksLikeJson(s)) return false;
            try
            {
                using var doc = JsonDocument.Parse(s);
                var element = WalkJsonElementPath(doc.RootElement, node.Path);
                return element is not null && element.Value.ValueKind != JsonValueKind.Null;
            }
            catch { return false; }
        });
    }

    private static bool EvalFromJsonPathString(FromJsonPathStringPredicateNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        var cmp = node.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return MatchAny(val, e =>
        {
            if (e is not string s || !LooksLikeJson(s)) return false;
            try
            {
                using var doc = JsonDocument.Parse(s);
                var element = WalkJsonElementPath(doc.RootElement, node.Path);
                if (element is null) return false;
                string? str = GetElementString(element.Value);
                if (str is null) return false;
                return node.Kind switch
                {
                    FromJsonPathPredicateKind.StartsWith => str.StartsWith(node.Arg, cmp),
                    FromJsonPathPredicateKind.Contains   => str.Contains(node.Arg, cmp),
                    FromJsonPathPredicateKind.EndsWith   => str.EndsWith(node.Arg, cmp),
                    _ => false,
                };
            }
            catch { return false; }
        });
    }

    /// <summary>
    /// Walks a path array through a <see cref="JsonElement"/> tree.
    /// String segments are treated as object keys; numeric strings as array indices.
    /// Returns null when any segment is missing or the node type does not support the lookup.
    /// </summary>
    internal static JsonElement? WalkJsonElementPath(JsonElement current, string[] path)
    {
        foreach (var seg in path)
        {
            switch (current.ValueKind)
            {
                case JsonValueKind.Object:
                    if (!current.TryGetProperty(seg, out var child))
                        return null;
                    current = child;
                    break;

                case JsonValueKind.Array:
                    if (!int.TryParse(seg, out int idx) || idx < 0 || idx >= current.GetArrayLength())
                        return null;
                    current = current[idx];
                    break;

                default:
                    return null;
            }
        }
        return current;
    }

    private static bool EvalCoalesceCompare(CoalesceCompareNode node, LogEvent ev)
    {
        object? coalesced = null;
        bool found = false;

        foreach (var arg in node.Args)
        {
            object? candidate = arg switch
            {
                CoalescePropertyArgNode p => GetValue(ev, p.Property),
                CoalesceLiteralArgNode l  => l.Value,
                _ => null,
            };

            if (candidate is not null)
            {
                coalesced = candidate;
                found = true;
                break;
            }
        }

        if (!found) return false;
        return Compare(coalesced, node.Value, node.Op);
    }

    private static bool EvalToLowerCompare(ToLowerCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e => Text(e) is { } s && Compare(s.ToLowerInvariant(), node.Value, node.Op));
    }

    private static bool EvalToUpperCompare(ToUpperCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e => Text(e) is { } s && Compare(s.ToUpperInvariant(), node.Value, node.Op));
    }

    private static bool EvalToNumberCompare(ToNumberCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            double parsed = ToDouble(e);
            if (double.IsNaN(parsed)) return false;
            return Compare(parsed, node.Value, node.Op);
        });
    }

    private static bool EvalSubstringCompare(SubstringCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            if (Text(e) is not { } s) return false;
            if (node.Start < 0 || node.Start > s.Length) return false;
            if (node.Length is int len)
            {
                if (len < 0) return false;
                int take = Math.Min(len, s.Length - node.Start);
                return Compare(s.Substring(node.Start, take), node.Value, node.Op);
            }
            return Compare(s.Substring(node.Start), node.Value, node.Op);
        });
    }

    private static bool EvalIndexOfCompare(IndexOfCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            if (Text(e) is not { } s) return false;
            int idx = node.LastIndex
                ? s.LastIndexOf(node.Substring, StringComparison.Ordinal)
                : s.IndexOf(node.Substring, StringComparison.Ordinal);
            return Compare(idx, node.Value, node.Op);
        });
    }

    private static bool EvalReplaceCompare(ReplaceCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            if (Text(e) is not { } s) return false;
            return Compare(s.Replace(node.Substring, node.Replacement, StringComparison.Ordinal), node.Value, node.Op);
        });
    }

    private static bool EvalConcatCompare(ConcatCompareNode node, LogEvent ev)
    {
        var sb = new StringBuilder();
        foreach (var arg in node.Args)
        {
            object? value = arg switch
            {
                ConcatPropertyArgNode p => GetValue(ev, p.Property),
                ConcatLiteralArgNode l  => l.Value,
                _ => null,
            };
            if (value is null) return false;
            if (value is not string s) return false;
            sb.Append(s);
        }
        return Compare(sb.ToString(), node.Value, node.Op);
    }

    private static bool EvalTypeOfCompare(TypeOfCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        string type = GetTypeName(val);
        return Compare(type, node.Value, node.Op);
    }

    private static bool EvalElementAtCompare(ElementAtCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        object? element = null;
        if (val is IList list && val is not byte[] && val is not string)
        {
            int idx = (int)ToDouble(node.Index);
            if (idx >= 0 && idx < list.Count) element = list[idx];
        }
        else if (val is Dictionary<string, object?> dict)
        {
            string key = Text(node.Index) ?? string.Empty;
            dict.TryGetValue(key, out element);
        }
        return Compare(element, node.Value, node.Op);
    }

    private static bool EvalKeysCompare(KeysCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        if (val is not Dictionary<string, object?> dict) return false;
        // Avoid Cast+ToList allocation: only Eq/Ne make sense on a key collection;
        // serialize directly via Count or as JSON for structural compare
        if (node.Op is CompareOp.Ne) return dict.Count > 0 ? !CompareKeysJson(dict, node.Value) : false;
        if (node.Op is CompareOp.Eq) return CompareKeysJson(dict, node.Value);
        return false;
    }

    private static bool EvalValuesCompare(ValuesCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        if (val is not Dictionary<string, object?> dict) return false;
        if (node.Op is CompareOp.Ne) return dict.Count > 0 ? !CompareValuesJson(dict, node.Value) : false;
        if (node.Op is CompareOp.Eq) return CompareValuesJson(dict, node.Value);
        return false;
    }

    private static bool CompareKeysJson(Dictionary<string, object?> dict, object? right)
    {
        if (right is null) return dict.Count == 0;
        // Compare serialized keys array against the right-hand value
        string l = JsonSerializer.Serialize(dict.Keys);
        string r = JsonSerializer.Serialize(right);
        return string.Equals(l, r, StringComparison.Ordinal);
    }

    private static bool CompareValuesJson(Dictionary<string, object?> dict, object? right)
    {
        if (right is null) return dict.Count == 0;
        string l = JsonSerializer.Serialize(dict.Values, _valueJson);
        string r = JsonSerializer.Serialize(right, _valueJson);
        return string.Equals(l, r, StringComparison.Ordinal);
    }

    private static bool EvalRoundCompare(RoundCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            double d = ToDouble(e);
            if (double.IsNaN(d)) return false;
            double rounded = Math.Round(d, node.Places, MidpointRounding.AwayFromZero);
            return Compare(rounded, node.Value, node.Op);
        });
    }

    private static bool EvalNowCompare(NowCompareNode node)
    {
        long ticks = DateTimeOffset.UtcNow.UtcTicks;
        return Compare(ticks, node.Value, node.Op);
    }

    private static bool EvalDateTimeCompare(DateTimeCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            if (Text(e) is not { } s) return false;
            if (!DateTimeOffset.TryParse(s, out var dt)) return false;
            return Compare(dt.UtcTicks, node.Value, node.Op);
        });
    }

    private static bool EvalToIsoStringCompare(ToIsoStringCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            long ticks;
            if (e is long l) ticks = l;
            else if (e is string s && DateTimeOffset.TryParse(s, out var parsed)) ticks = parsed.UtcTicks;
            else return false;

            if (ticks < DateTimeOffset.MinValue.Ticks || ticks > DateTimeOffset.MaxValue.Ticks) return false;
            var instant = new DateTimeOffset(ticks, TimeSpan.Zero);
            if (node.OffsetHours is int h && !TryShift(ref instant, h)) return false;
            return Compare(instant.ToString("O"), node.Value, node.Op);
        });
    }

    private static bool EvalDatePartCompare(DatePartCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            if (!TryGetInstant(e, out var dt)) return false;
            if (node.OffsetHours is int h && !TryShift(ref dt, h)) return false;

            int part = node.Kind switch
            {
                DatePart.Year    => dt.Year,
                DatePart.Month   => dt.Month,
                DatePart.Day     => dt.Day,
                DatePart.Hour    => dt.Hour,
                DatePart.Minute  => dt.Minute,
                DatePart.Second  => dt.Second,
                DatePart.Weekday => ((int)dt.DayOfWeek + 6) % 7 + 1,
                _ => throw new System.Diagnostics.UnreachableException(),   // the parser reads no other
            };
            return Compare(part, node.Value, node.Op);
        });
    }

    private static bool EvalTimeOfDayCompare(TimeOfDayCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            if (!TryGetInstant(e, out var local) || !TryShift(ref local, node.OffsetHours)) return false;
            return Compare(local.TimeOfDay.Ticks, node.Value, node.Op);
        });
    }

    private static bool EvalTimeSpanCompare(TimeSpanCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            if (e is string s && System.TimeSpan.TryParse(s, out var ts))
                return Compare(ts.Ticks, node.Value, node.Op);
            return false;
        });
    }

    private static bool EvalTotalMillisecondsCompare(TotalMillisecondsCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            if (e is string s && System.TimeSpan.TryParse(s, out var ts))
                return Compare(ts.TotalMilliseconds, node.Value, node.Op);

            double ticks = ToDouble(e);
            if (double.IsNaN(ticks)) return false;
            return Compare(ticks / System.TimeSpan.TicksPerMillisecond, node.Value, node.Op);
        });
    }

    private static bool EvalToTimeStringCompare(ToTimeStringCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            double ticks = ToDouble(e);
            if (double.IsNaN(ticks)) return false;
            var ts = new System.TimeSpan((long)ticks);
            return Compare(ts.ToString("c"), node.Value, node.Op);
        });
    }

    private static bool EvalToHexStringCompare(ToHexStringCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            double d = ToDouble(e);
            if (double.IsNaN(d)) return false;
            long whole = (long)d;
            string hex = $"0x{whole:x}";
            return Compare(hex, node.Value, node.Op);
        });
    }

    private static bool EvalBucketCompare(BucketCompareNode node, LogEvent ev)
    {
        if (node.Error <= 0d) return false;
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            double x = ToDouble(e);
            if (double.IsNaN(x)) return false;
            if (x == 0d) return Compare(0d, node.Value, node.Op);

            double mag = Math.Pow(10d, Math.Floor(Math.Log10(Math.Abs(x))));
            double step = node.Error * mag;
            if (step <= 0d || double.IsNaN(step) || double.IsInfinity(step)) return false;
            double bucket = Math.Round(x / step) * step;
            return Compare(bucket, node.Value, node.Op);
        });
    }

    private static bool EvalOffsetInCompare(OffsetInCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.InstantProperty);
        if (!TryGetInstant(val, out var instant)) return false;

        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(node.TimeZoneId);
            var offset = tz.GetUtcOffset(instant.UtcDateTime);
            return Compare(offset.Ticks, node.Value, node.Op);
        }
        catch
        {
            return false;
        }
    }

    private static bool EvalArrivedCompare(ArrivedCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        if (val is null) return false;
        return Compare(ToDouble(val), node.Value, node.Op);
    }

    private static bool EvalIn(InNode node, LogEvent ev)
    {
        if (node.AnyElement) return AnyElement(ev, node.Property, node, static (value, n) => InAgainst(value, n.Texts));

        // The unboxed road, of a text and of an integer.
        if (node.Key is { } key && IsReadByKey(ev, node.Property))
        {
            Span<char> scratch = stackalloc char[MaxProbeTextChars];
            switch (ReadTextAt(ev, key, scratch, out int length))
            {
                case ScalarProbe.Value:  return IsAmong(scratch[..length], node.Texts);
                case ScalarProbe.Absent: return false;
            }
        }

        return InAgainst(GetValue(ev, node.Property), node.Texts);
    }

    private static bool IsAmong(ReadOnlySpan<char> text, string[] items)
    {
        foreach (string item in items)
            if (InItemHolds(text, item)) return true;
        return false;
    }

    /// <summary>Inline MatchAny: no closure; string items in Values avoid ToString() call.</summary>
    private static bool InAgainst(object? val, object?[] values)
    {
        if (val is null) return false;
        if (val is IList list && val is not byte[] && val is not string)
        {
            for (int i = 0; i < list.Count; i++)
                if (MatchesInValues(list[i], values)) return true;
            return false;
        }
        return MatchesInValues(val, values);
    }

    private static bool MatchesInValues(object? element, object?[] values)
    {
        ReadOnlySpan<char> elemStr = Text(element) ?? string.Empty;
        foreach (var item in values)
            if (InItemHolds(elemStr, InItemText(item))) return true;
        return false;
    }

    /// <summary>The text an item of an <c>in</c> list is matched as. A string is itself, so the common list costs nothing.</summary>
    internal static string InItemText(object? item) => item is string si ? si : Text(item) ?? string.Empty;

    /// <summary>Whether a value that reads as <paramref name="text"/> is the list's item <paramref name="itemText"/> (<see cref="InItemText"/>).</summary>
    internal static bool InItemHolds(ReadOnlySpan<char> text, string itemText) =>
        text.Equals(itemText, StringComparison.OrdinalIgnoreCase);

    // ── LIKE pattern matching ─────────────────────────────────────────────────
    // Supports % (any sequence) and _ (single char), case-insensitive.

    // Fast path: pattern already lowercased + flags pre-computed in LikeNode constructor.
    // Avoids two ToLowerInvariant() + two Contains() calls per event.
    internal static bool LikeMatchFast(ReadOnlySpan<char> text, LikeNode node)
    {
        if (node.IsMatchAll) return true;

        // THE ASCII SHORTCUT. `%timeout%` against a 130-character message template cost ~800 ns
        // in the folding matcher — a scalar loop with a char.ToLowerInvariant and a backtrack
        // point per position — which is per CANDIDATE event, not per returned row. When the
        // pattern reduced to one literal (see LikeNode.Classify) and the text is ASCII where it
        // is actually compared, the same question is answered by a vectorised span search.
        //
        // It is the SAME question: over ASCII, OrdinalIgnoreCase and ToLowerInvariant fold
        // identically (A–Z ↔ a–z and nothing else), so the two roads cannot disagree.
        // Ascii.IsValid is itself vectorised and is the guard that keeps the Kelvin-sign and
        // supplementary-plane cases — where the two foldings genuinely differ — on the matcher.
        //
        // THE GUARD IS SCOPED TO WHAT IS READ, which matters as much as the search itself: an
        // anchored pattern only ever looks at its own end of the value, so validating the whole
        // string would make `Handled%` — which the old matcher rejected at the first character —
        // pay a full scan of every value it rejects. A surrogate pair cannot straddle the edge
        // of an all-ASCII window, so an ASCII window is compared one char for one char and the
        // two roads line up exactly there.
        if (node.AffixAscii)
        {
            var value = text;
            var affix = node.Affix.AsSpan();
            switch (node.Shape)
            {
                case LikeShape.Contains:
                    // The literal may sit anywhere, so the whole value has to be ASCII.
                    if (Ascii.IsValid(value))
                        return value.Contains(affix, StringComparison.OrdinalIgnoreCase);
                    break;

                case LikeShape.StartsWith:
                    if (value.Length >= affix.Length && Ascii.IsValid(value[..affix.Length]))
                        return value.StartsWith(affix, StringComparison.OrdinalIgnoreCase);
                    break;

                case LikeShape.EndsWith:
                    if (value.Length >= affix.Length && Ascii.IsValid(value[^affix.Length..]))
                        return value.EndsWith(affix, StringComparison.OrdinalIgnoreCase);
                    break;

                case LikeShape.Equals:
                    if (value.Length == affix.Length && Ascii.IsValid(value))
                        return value.Equals(affix, StringComparison.OrdinalIgnoreCase);
                    break;
            }
            // Falling out means the window was not ASCII, or the value was too short to hold
            // the literal. Both go to the matcher below rather than answering here: it is the
            // one that knows the folding, and for a short value it is the cheap answer anyway.
        }

        // No ToLowerInvariant() copy of the value: the pattern is already lowercased, so
        // the walk lowercases one character at a time. That copy was an allocation per
        // scanned value, which is per event of every LIKE query.
        if (node.IsLiteral) return EqualsFolded(text, node.PatternLower.AsSpan());
        return LikeMatchLower(text, node.PatternLower.AsSpan());
    }

    // Kept for callers outside of LikeNode context (e.g. fromJson path LIKE).
    private static bool LikeMatch(string text, string pattern)
    {
        string lp = pattern.ToLowerInvariant();
        if (lp == "%") return true;
        if (!lp.Contains('%') && !lp.Contains('_'))
            return EqualsFolded(text.AsSpan(), lp.AsSpan());
        return LikeMatchLower(text.AsSpan(), lp.AsSpan());
    }

    /// <summary>
    /// Equality under the SAME folding the wildcard matcher uses, so the literal and
    /// wildcard paths can never disagree about which characters are equal.
    /// <c>OrdinalIgnoreCase</c> is not that folding — it leaves the Kelvin sign and its
    /// friends unequal to the letters <c>string.ToLowerInvariant()</c> maps them onto,
    /// which is what the pattern was lowered with.
    /// </summary>
    private static bool EqualsFolded(ReadOnlySpan<char> text, ReadOnlySpan<char> patternLower)
    {
        int t = 0, p = 0;
        while (t < text.Length && p < patternLower.Length)
        {
            if (!FoldedCharsMatch(text, ref t, patternLower, ref p)) return false;
        }
        return t == text.Length && p == patternLower.Length;
    }

    /// <summary>
    /// Compares ONE folded character of the value against one of the (already folded)
    /// pattern, advancing both. A surrogate pair is folded as the code point it forms —
    /// <c>char.ToLowerInvariant</c> cannot see astral letters, while the pattern was
    /// lowered by <c>string.ToLowerInvariant()</c>, which can; folding only half of a pair
    /// would make a byte-identical pattern stop matching its own value.
    /// </summary>
    private static bool FoldedCharsMatch(
        ReadOnlySpan<char> text, ref int t, ReadOnlySpan<char> pattern, ref int p)
    {
        if (char.IsHighSurrogate(text[t]) && t + 1 < text.Length && char.IsLowSurrogate(text[t + 1]))
        {
            var folded = System.Text.Rune.ToLowerInvariant(
                new System.Text.Rune(text[t], text[t + 1]));
            Span<char> buf = stackalloc char[2];
            int n = folded.EncodeToUtf16(buf);
            if (p + n > pattern.Length || !pattern.Slice(p, n).SequenceEqual(buf[..n])) return false;
            t += 2;
            p += n;
            return true;
        }

        if (pattern[p] != char.ToLowerInvariant(text[t])) return false;
        t++;
        p++;
        return true;
    }

    /// <summary>
    /// SQL LIKE over a value against an already-lowercased pattern.
    ///
    /// <para>Iterative with a single backtrack point per <c>%</c>, so it is O(text × pattern)
    /// at worst and linear in practice. The recursive version it replaces branched at every
    /// position after every wildcard, which is exponential in the number of <c>%</c>: a
    /// pattern like <c>'%a%a%a%a%a%'</c> against a long non-matching value could occupy a
    /// core for the rest of the query — and a filter box is exactly where such a pattern
    /// gets typed by accident.</para>
    /// </summary>
    private static bool LikeMatchLower(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern)
    {
        int t = 0, p = 0;
        int starP = -1, starT = 0;   // last '%' seen, and where it started consuming

        while (t < text.Length)
        {
            // The WILDCARD is tested first, and that order is the whole correctness of the
            // loop: '%' compares equal to itself, so testing the literal first let a '%'
            // IN THE VALUE consume the pattern's wildcard as an ordinary character. The
            // backtrack point was then never recorded and `Url like '%users'` stopped
            // matching "%2fapi%2fusers" — a URL-encoded path, or anything with a per-cent
            // sign in it, quietly dropped out of every contains-query.
            if (p < pattern.Length && pattern[p] == '%')
            {
                starP = p++;         // remember it and try to match the rest with zero chars
                starT = t;
            }
            else if (p < pattern.Length &&
                     (pattern[p] == '_' ? Advance(text, ref t, ref p) : FoldedCharsMatch(text, ref t, pattern, ref p)))
            {
                // consumed by the branch
            }
            else if (starP >= 0)
            {
                p = starP + 1;       // let the last '%' swallow one more character
                t = ++starT;
            }
            else return false;
        }

        while (p < pattern.Length && pattern[p] == '%') p++;
        return p == pattern.Length;
    }

    /// <summary>'_' consumes exactly one UTF-16 unit, as the recursive matcher did.</summary>
    private static bool Advance(ReadOnlySpan<char> text, ref int t, ref int p)
    {
        t++;
        p++;
        return true;
    }


    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The text a value reads as wherever the scan compares text — <c>contains</c>, <c>like</c>,
    /// <c>in</c>, a string against a number, and every function that works on a string — or null
    /// for a missing value. A string is itself. A number reads as its INVARIANT text, the text the
    /// index holds for it (<see cref="IndexValueForms.PlainText"/> is both): this used to be
    /// <c>ToString()</c>, the host culture's, so on a <c>ru-KZ</c> host a stored 12.5 read
    /// <c>12,5</c> — <c>contains(Ratio, '2,5')</c> matched hot rows that the flushed index, holding
    /// "12.5", then dropped, and <c>'2.5'</c> matched in neither tier. A number now reads the same
    /// on every host. (Dates and time spans are still PARSED in the host culture, by
    /// <c>dateTime()</c>, <c>datePart()</c>, <c>timeSpan()</c> and their kin — no index is asked
    /// about those.)
    /// </summary>
    private static string? Text(object? v) => v switch
    {
        null     => null,
        string s => s,
        _        => IndexValueForms.PlainText(v),
    };

    /// <summary>The bool a text names — <c>true</c> or <c>false</c>, in any case — or null.</summary>
    private static bool? BoolText(string? text) =>
        string.Equals(text, "true",  StringComparison.OrdinalIgnoreCase) ? true
      : string.Equals(text, "false", StringComparison.OrdinalIgnoreCase) ? false
      : null;

    private static double ToDouble(object? v) => v switch
    {
        double d  => d,
        float  f  => f,
        decimal m => (double)m,
        long   l  => l,
        ulong  ul => ul,
        int    i  => i,
        short  s16 => s16,
        byte   b => b,
        string s  => double.TryParse(s, System.Globalization.NumberStyles.Any,
                         System.Globalization.CultureInfo.InvariantCulture, out double d) ? d : double.NaN,
        _         => double.NaN,
    };

    private static object? ConvertJsonElement(JsonElement el)
    {
        return el.ValueKind switch
        {
            JsonValueKind.Object => JsonSerializer.Deserialize<Dictionary<string, object?>>(el.GetRawText()),
            JsonValueKind.Array => JsonSerializer.Deserialize<List<object?>>(el.GetRawText()),
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.TryGetInt64(out long l) ? l : el.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => null,
        };
    }

    private static string? GetElementString(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.GetRawText(),
        JsonValueKind.True   => "true",
        JsonValueKind.False  => "false",
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => el.GetRawText(),
    };

    // ── FromXml / Base64 / Regex ──────────────────────────────────────────────

    private static bool EvalFromXmlCompare(FromXmlCompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            if (e is not string s) return false;
            try
            {
                using var reader = new DepthBoundXmlReader(s);
                var doc = XDocument.Load(reader);
                var result = doc.XPathEvaluate(node.XPath);
                object? extracted = result switch
                {
                    IEnumerable<object?> seq => seq.FirstOrDefault() switch
                    {
                        XElement el   => el.Value,
                        XAttribute at => at.Value,
                        string str    => str,
                        var other     => Text(other),
                    },
                    _ => Text(result),
                };
                return Compare(extracted, node.Value, node.Op);
            }
            catch { return false; }
        });
    }

    private static bool EvalFromBase64Compare(FromBase64CompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            if (e is not string s) return false;
            try
            {
                var bytes = Convert.FromBase64String(s);
                var decoded = Encoding.UTF8.GetString(bytes);
                return Compare(decoded, node.Value, node.Op);
            }
            catch { return false; }
        });
    }

    private static bool EvalToBase64Compare(ToBase64CompareNode node, LogEvent ev)
    {
        object? val = GetValue(ev, node.Property);
        return MatchAny(val, e =>
        {
            if (Text(e) is not { } s) return false;
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
            return Compare(encoded, node.Value, node.Op);
        });
    }

    private static bool EvalRegexMatch(RegexMatchNode node, LogEvent ev) =>
        node.AnyElement
            ? AnyElement(ev, node.Property, node, static (value, n) => RegexAgainst(value, n.Compiled, tries: null) == true)
            : RegexAgainst(GetValue(ev, node.Property), node.Compiled, tries: null) == true;

    /// <summary>
    /// <see cref="EvalRegexMatch"/> for a pattern that may run out of time. Of several elements one that matches decides,
    /// though another ran out; with none, one that ran out leaves the row undecided.
    /// </summary>
    private static bool? DecideRegexMatch(RegexMatchNode node, LogEvent ev, RegexTries tries)
    {
        if (!node.AnyElement) return RegexAgainst(GetValue(ev, node.Property), node.Compiled, tries);

        var elements = new ElementsRead(node.Compiled, tries);
        return AnyElement(ev, node.Property, elements, static (value, read) => read.Matches(value)) ? true
             : elements.RanOut ? null : false;
    }

    /// <summary>The elements of a <c>[%]</c> as they are read, and whether the pattern ran out of time on one.</summary>
    private sealed class ElementsRead(Regex pattern, RegexTries tries)
    {
        public bool RanOut { get; private set; }

        public bool Matches(object? value)
        {
            bool? matches = RegexAgainst(value, pattern, tries);
            RanOut |= matches is null;
            return matches == true;
        }
    }

    /// <summary>
    /// A value, or any of a list, against a pattern; null where the pattern ran out of time and nothing else matched. Only
    /// the backtracking fallback can run out: the linear engine is compiled without a clock precisely so that a big value
    /// on a loaded box cannot go missing.
    /// </summary>
    private static bool? RegexAgainst(object? val, Regex compiled, RegexTries? tries)
    {
        if (val is IList list && val is not byte[])
        {
            bool? any = false;
            for (int i = 0; i < list.Count && any != true; i++)
                if (Text(list[i]) is { } s) any |= RegexTries.IsMatch(compiled, s, tries);
            return any;
        }
        return Text(val) is { } sv ? RegexTries.IsMatch(compiled, sv, tries) : false;
    }

    /// <summary>The group a pattern finds in a value, or in any of a list, compared; null as <see cref="RegexAgainst"/>.</summary>
    private static bool? DecideRegexExtract(RegexExtractCompareNode node, LogEvent ev, RegexTries? tries)
    {
        object? val = GetValue(ev, node.Property);
        if (val is not IList list || val is byte[]) return ExtractHolds(node, val, tries);

        bool? any = false;
        for (int i = 0; i < list.Count && any != true; i++) any |= ExtractHolds(node, list[i], tries);
        return any;
    }

    private static bool? ExtractHolds(RegexExtractCompareNode node, object? value, RegexTries? tries)
    {
        if (Text(value) is not { } s) return false;
        if (RegexTries.Match(node.Compiled, s, tries) is not { } m) return null;
        return m.Success && node.Group < m.Groups.Count && Compare(m.Groups[node.Group].Value, node.Value, node.Op);
    }

    private static string GetTypeName(object? value)
    {
        return value switch
        {
            null => "null",
            Dictionary<string, object?> => "object",
            IList when value is not byte[] and not string => "array",
            string => "string",
            bool => "bool",
            sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal => "number",
            _ => "undefined",
        };
    }

    /// <summary>
    /// An instant as a clock <paramref name="hours"/> from UTC has it; false where that clock is past the calendar's first
    /// day or its last, which is one event's value and no reason to end a search. (An offset no clock has is the filter's
    /// mistake, and the parser refuses it.)
    /// </summary>
    private static bool TryShift(ref DateTimeOffset instant, int hours)
    {
        var  offset = TimeSpan.FromHours(hours);
        long ticks  = instant.UtcTicks + offset.Ticks;
        if (ticks < DateTimeOffset.MinValue.Ticks || ticks > DateTimeOffset.MaxValue.Ticks) return false;
        instant = instant.ToOffset(offset);
        return true;
    }

    private static bool TryGetInstant(object? value, out DateTimeOffset instant)
    {
        instant = default;
        if (value is null) return false;

        if (value is string s)
        {
            if (DateTimeOffset.TryParse(s, out instant)) return true;
            return false;
        }

        if (value is long l)
        {
            try
            {
                instant = new DateTimeOffset(l, TimeSpan.Zero);
                return true;
            }
            catch { return false; }
        }

        if (value is double d && !double.IsNaN(d) && !double.IsInfinity(d))
        {
            try
            {
                instant = new DateTimeOffset((long)d, TimeSpan.Zero);
                return true;
            }
            catch { return false; }
        }

        return false;
    }
}
