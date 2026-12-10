namespace Ameto.Tracing.TraceQL;

/// <summary>
/// One page of TraceQL results, plus how deep into the window the work behind it speaks for.
/// </summary>
/// <param name="Rows">Newest-first, at most the requested limit.</param>
/// <param name="ScanFloorNano">
/// THE HEIGHT ABOVE WHICH THIS PAGE SETTLED ITS WINDOW, as an EXCLUSIVE lower bound: every trace
/// in <c>(ScanFloorNano, to]</c> was decided — grouped into <see cref="Rows"/>, rejected by the
/// predicate, or read and dropped by neither. <c>long.MinValue</c> means the settled band is the
/// whole window, which is exactly when <see cref="Capped"/> is false.
///
/// <para>NOT a minimum over the spans that came back. <c>SearchSpansAsync</c> serves the hot tier
/// first and yield-breaks on a GLOBAL <c>yielded &gt;= limit</c> while walking segments ordered by
/// MaxStartNano, so the oldest span it handed over says nothing about how deep it looked: one
/// wide segment, or one late hot span, puts that minimum arbitrarily far below the last thing
/// anyone actually read. It comes from <see cref="SpanScanFloor"/>, which the scan fills in as it
/// stops.</para>
///
/// <para>NOR IS IT THE CURSOR — see <see cref="TraceListPage.ScanFloorNano"/>, which carries the
/// same contract for the filter list and the argument for why. Its two jobs here are the page
/// with no usable row (an OR-chain extracts no hints, so the scan returns the newest
/// <c>limit*10</c> spans whatever the query says and the predicate can reject every one of them)
/// and telling the caller when its own cursor has jumped below this height, which is the one
/// thing that turns a short list into a wrong one.</para>
/// </param>
/// <param name="Unreadable">
/// True when the scan met a segment it COULD NOT READ rather than one it had no room to open —
/// the same bit, for the same reason, as <see cref="TraceListPage.Unreadable"/>: the engine heals
/// a vanished segment out of its snapshot on the page that discovers it, so the floor is recorded
/// once and a stream that treats it as an ordinary budget floor ends by calling a half-read
/// window exhausted.
/// </param>
public readonly record struct TraceQueryPage(
    List<TraceRowDto> Rows, long ScanFloorNano, bool Unreadable = false)
{
    /// <summary>
    /// True when the scan stopped short of the window, or more traces matched than the limit let
    /// through. DERIVED, so the contradictory pair cannot be constructed: "capped with no floor"
    /// has no honest ending and "a floor with not capped" invites a caller to page past it.
    /// </summary>
    public bool Capped => ScanFloorNano != long.MinValue;
}

/// <summary>Hints extracted from the AST to accelerate <see cref="ITraceProvider.SearchSpansAsync"/>.</summary>
public sealed class SearchHints
{
    public string?          ServiceName      { get; set; }
    public SpanStatusCode?  Status           { get; set; }
    public long?            MinDurationNanos { get; set; }
    public long?            MaxDurationNanos { get; set; }
    public short?           HttpStatusCode   { get; set; }
    /// <summary>Necessary attribute conditions (AND-chain only) — drive per-block bloom skip.</summary>
    public List<AttrHint>?  AttrHints        { get; set; }

    /// <summary>
    /// Only root spans can match (<c>nestedSetParent &lt; 0</c> in the AND-chain): the scan steps over
    /// every other span by its parent id, before its name and service are read, and its limit is
    /// spent on roots alone.
    /// </summary>
    public bool             RootOnly         { get; set; }
}

/// <summary>
/// Executes a parsed TraceQL predicate against <see cref="ITraceProvider"/>.
///
/// Strategy:
///   1. <see cref="ExtractHints"/> walks the AND-chain and extracts indexed predicates
///      (service, status, duration range, http status code).
///   2. These hints are passed to <c>SearchSpansAsync</c> — the storage engine uses its
///      service-name index and block-skip logic to avoid reading irrelevant data.
///   3. Returned spans are post-filtered with the full predicate (handles attribute
///      predicates not covered by the index), every attribute it names read in ONE walk of
///      each span's map — see <see cref="SpanPredicateEvaluator"/>.
///   4. Matching spans are grouped by TraceId and returned as <see cref="TraceRowDto"/> list.
/// </summary>
public static partial class TraceQLExecutor
{
    // ── Hint extraction ────────────────────────────────────────────────────────

    public static SearchHints ExtractHints(SpanPredicate pred)
    {
        var h = new SearchHints();
        Collect(pred, h);
        return h;
    }

    private static void Collect(SpanPredicate pred, SearchHints h)
    {
        switch (pred)
        {
            // Only AND propagates hints — OR is too broad
            case AndPredicate and:
                Collect(and.Left,  h);
                Collect(and.Right, h);
                break;

            case ServicePredicate svc when svc.Op == TraceQLOp.Eq:
                h.ServiceName ??= svc.Value;
                break;

            case StatusPredicate st when st.Op == TraceQLOp.Eq:
                h.Status ??= st.Value;
                break;

            case DurationPredicate dur:
                if (dur.Op is TraceQLOp.Gt or TraceQLOp.Gte)
                {
                    long min = dur.Op == TraceQLOp.Gt ? dur.Nanos + 1 : dur.Nanos;
                    if (h.MinDurationNanos is null || min > h.MinDurationNanos)
                        h.MinDurationNanos = min;
                }
                else if (dur.Op is TraceQLOp.Lt or TraceQLOp.Lte)
                {
                    long max = dur.Op == TraceQLOp.Lt ? dur.Nanos - 1 : dur.Nanos;
                    if (h.MaxDurationNanos is null || max < h.MaxDurationNanos)
                        h.MaxDurationNanos = max;
                }
                break;

            case HttpStatusCodePredicate hsc when hsc.Op == TraceQLOp.Eq:
                h.HttpStatusCode ??= hsc.Code;
                break;

            // If the query is simply { .http.status_code = 500 } via AttributePredicate fallthrough
            case AttributePredicate attr
                when attr.Op == TraceQLOp.Eq
                  && attr.Key is "http.status_code" or "http.response.status_code"
                  && attr.Value.IsNumber
                  && attr.Value.Number is >= 100 and <= 999:
                h.HttpStatusCode ??= (short)attr.Value.Number;
                AddAttrHint(h, attr);
                break;

            // Every attribute predicate in an AND-chain requires the KEY to exist
            // on the span (a missing attribute never matches, whatever the op);
            // string equality additionally pins the value. Both drive the
            // per-block bloom skip in the cold reader.
            case AttributePredicate anyAttr:
                AddAttrHint(h, anyAttr);
                break;

            // THE TWO HALVES OF `nil` ARE NOT EQUALLY SAFE, and only one of them is a hint.
            //
            // `{ .foo != nil }` requires the key to EXIST, which is exactly what a value-less
            // AttrHint means and the same probe AddAttrHint already emits for <, >, >= and numeric
            // equality. Without this case the new syntax arrived without the block skip its
            // neighbours get, so `{ .foo != nil && duration > 1s }` read every block.
            //
            // `{ .foo = nil }` requires the key to be ABSENT and must therefore emit NOTHING: the
            // hint would tell the cold reader to keep only blocks whose bloom has the key, which is
            // precisely the set that cannot contain the answer. It falls through to no case at all,
            // deliberately — see A_presence_test_contributes_no_attribute_hint.
            case AttributePresencePredicate presence when presence.Present:
                (h.AttrHints ??= new List<AttrHint>(2)).Add(new AttrHint(presence.Key, null));
                break;

            // A ROOT TEST IN THE AND-CHAIN: no span with a parent can match, so the scan need not
            // hand one over. The other half — `nestedSetParent >= 0` — is no hint: almost every span
            // has a parent, and the scan has nothing cheaper to skip by.
            case RootSpanPredicate { Root: true }:
                h.RootOnly = true;
                break;

            // A regular expression on an attribute answers unknown — never true — where the key is
            // absent, under =~ and !~ alike, so it requires the key as every attribute comparison
            // does. Only the key: what a pattern matches cannot be looked up in a bloom of values.
            // On the name or the service it gives nothing — a pattern is no service to look up.
            case RegexPredicate { Target: RegexTarget.Attribute } regex:
                (h.AttrHints ??= new List<AttrHint>(2)).Add(new AttrHint(regex.Key!, null));
                break;
        }
    }

    private static void AddAttrHint(SearchHints h, AttributePredicate attr)
    {
        // Equality on a string value → key+value probe. The bloom stores a case-folded,
        // culture-invariant text of every value because TraceQL string comparison is
        // OrdinalIgnoreCase over that text (SpanBloom, #86); the literal travels lowercased and
        // the probe folds it the same way. Numeric equality matches across representations
        // (long/double/numeric string), so only the key-presence probe is safe there.
        string? lower = attr.Op == TraceQLOp.Eq && !attr.Value.IsNumber
            ? attr.Value.StringVal?.ToLowerInvariant()
            : null;
        (h.AttrHints ??= new List<AttrHint>(2)).Add(new AttrHint(attr.Key, lower));
    }

    // ── Execution ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Returns one <see cref="TraceRowDto"/> per trace where at least one span matches
    /// <paramref name="predicate"/>, plus whether the underlying scan was CAPPED.
    ///
    /// <para>A short result does NOT mean the window is exhausted, and a caller paging backwards
    /// must not read it that way. The span fetch is bounded at ten times the trace limit and the
    /// predicate is applied AFTERWARDS: an OR-predicate extracts no hints at all, so the scan
    /// returns the newest spans in the window regardless of the query and most are then thrown
    /// away; and one span-rich service turns those spans into far fewer traces than spans. Both
    /// produce a page far short of <paramref name="limit"/> with plenty more matching traces
    /// deeper in the window.</para>
    /// </summary>
    /// <exception cref="TraceQLException">A regular expression of the query ran past its clock on one
    /// value, or the page's matches past its <see cref="TraceQLMatchBudget"/> — a budget of the page's
    /// own; a caller running one query over several pages hands each page's evaluator the same one.</exception>
    public static Task<TraceQueryPage> ExecuteAsync(
        ITraceProvider  provider,
        SpanPredicate   predicate,
        DateTimeOffset  from,
        DateTimeOffset  to,
        int             limit,
        CancellationToken ct) =>
        ExecuteAsync(provider, new SpanPredicateEvaluator(predicate), from, to, limit, ct);

    /// <summary>
    /// The page, post-filtered by <paramref name="evaluator"/> — ONE per page, never shared: it
    /// holds the span it is evaluating. Internal so a test can hand in its own and count the walks
    /// the page made.
    /// </summary>
    internal static async Task<TraceQueryPage> ExecuteAsync(
        ITraceProvider         provider,
        SpanPredicateEvaluator evaluator,
        DateTimeOffset         from,
        DateTimeOffset         to,
        int                    limit,
        CancellationToken      ct)
    {
        var hints = ExtractHints(evaluator.Predicate);

        // Fetch spans using indexed filters; multiply limit for grouping headroom.
        //
        // WHAT THIS RETAINS, MEASURED, because ten times a caller-supplied number is worth
        // writing down. A SpanRecord carrying an ordinary eight-attribute OTel attribute map
        // weighs about 607 bytes — the 375-byte msgpack blob, two strings and the record
        // (SpanSearchBoundTests measures it on its fixture) — so this list peaks at
        // spanLimit × ~0.6 KB:
        //   * the SSE route (GET /api/traces/query/stream) pages at QlStreamPageSize = 200, so
        //     2 000 spans ≈ 1.2 MB per connected client, and the stream is one page at a time;
        //   * POST /api/traces/query clamps limit to 1 000, so 10 000 spans ≈ 5.8 MB — PER
        //     CONCURRENT REQUEST, and the trace endpoints take no slot from QueryGuard by
        //     design, so nothing serialises them.
        //
        // It was 1,749 B, 3.6 MB and 17 MB until the attribute map stopped being decoded into a
        // dictionary for every span a scan touched; the filter now reads its keys straight out of
        // the bytes, all of them in one walk of each span's map (SpanPredicateEvaluator).
        //
        // LEFT AS IT IS, deliberately. The peak is proportional to what the caller asked for and
        // bounded by it — this is not the unbounded-in-the-match-count shape that killed the
        // server — and cutting the multiplier would silently return fewer TRACES than the caller
        // asked for on any span-rich service, which is the failure the multiplier exists to
        // prevent. If concurrent TraceQL POSTs ever need bounding, the honest place is admission
        // control over the endpoint, not a quieter answer here.
        int spanLimit = limit * 10;
        var spans     = new List<SpanRecord>();

        // The scan reports where it STOPPED. Nothing here may reconstruct that from the spans it
        // returned — see TraceQueryPage.ScanFloorNano for the two mechanisms that make any such
        // reconstruction wrong, and for what a pager does with a floor that is too low.
        var scanFloor = new SpanScanFloor();
        await foreach (var s in provider.SearchSpansAsync(
            from, to,
            serviceName      : hints.ServiceName,
            status           : hints.Status,
            minDurationNanos : hints.MinDurationNanos,
            maxDurationNanos : hints.MaxDurationNanos,
            httpStatusCode   : hints.HttpStatusCode,
            limit            : spanLimit,
            attrHints        : hints.AttrHints,
            rootOnly         : hints.RootOnly,
            scanFloor        : scanFloor,
            ct               : ct))
            spans.Add(s);

        // `spans.Count >= spanLimit` is deliberately NOT the test any more. It over-reports the
        // one case that has an honest ending — a window holding exactly spanLimit matching spans
        // was read OUT, not cut off — and it under-reports the ones that matter, because a tier
        // can evict a thousand matches and still hand back fewer than spanLimit spans once the
        // dedupe has had them. The scan says which it was.
        long scanFloorNano = scanFloor.FloorNano;

        // Post-filter + group by trace
        var traces = new Dictionary<TraceId, List<SpanRecord>>(capacity: spans.Count / 4);
        foreach (var s in spans)
        {
            // A CLIENT THAT HAS GONE, asked at every span: the scan is over by now, so nothing else
            // asks, and ten thousand matches each inside its clock are minutes of a pooled thread.
            ct.ThrowIfCancellationRequested();

            // ONLY TRUE SELECTS. Evaluate is three-valued (issue #74): null means the span could
            // not answer — the field the query asks about is not on it — and an unanswered question
            // is not a match. Writing this as `!Evaluate(s)` would not compile against bool? and
            // writing it as `Evaluate(s) == false` would silently admit every unknown.
            //
            // THE EVALUATOR, NOT THE PREDICATE: the same answer, with every attribute the filter
            // names read in one walk of the span's map instead of one walk per predicate (#94).
            if (evaluator.Evaluate(s) != true) continue;
            if (!traces.TryGetValue(s.TraceId, out var list))
            {
                list = new List<SpanRecord>(4);
                traces[s.TraceId] = list;
            }
            list.Add(s);
        }

        // Sort newest-first BEFORE truncating, on the cheap key, and only then build rows.
        // The old order — take the first `limit` traces in dictionary-encounter order, then
        // sort — returned a page whose oldest row was the boundary of nothing: encounter
        // order is only roughly newest-first (grouping by trace shuffles it), so a caller
        // paging on "everything older than my oldest row" skipped real traces. Building rows
        // after the cut also keeps BuildRow's allocations (id strings, the services array) to
        // the `limit` survivors instead of every matching trace in the window — the
        // difference compounds page by page under the client's load-more.
        //
        // The trace-id tiebreak makes equal-millisecond boundaries deterministic: without it,
        // which of several same-timestamp traces survive the cut is unstable sort luck, and
        // the client's overlapping cursor could then see a different winner on every page.
        var groups = new List<(long StartNano, TraceId Id, List<SpanRecord> Spans)>(traces.Count);
        foreach (var (id, traceSpans) in traces)
        {
            long start = long.MaxValue;
            foreach (var sp in traceSpans)
                if (sp.StartTimeUnixNano < start) start = sp.StartTimeUnixNano;
            groups.Add((start, id, traceSpans));
        }
        groups.Sort(static (a, b) =>
        {
            int byTime = b.StartNano.CompareTo(a.StartNano);
            return byTime != 0 ? byTime : b.Id.CompareTo(a.Id);
        });
        if (groups.Count > limit)
        {
            // The cut is a SECOND place this page stopped short, and floors compose by MAXIMUM:
            // each names a height above which everything was dealt with, so the highest is the
            // only one all the others sit below. Taken on the group key the sort ran on, not on
            // the row's root start — the two can differ when a matching span predates its own
            // root, and it is the key that decided which side of the cut a trace landed.
            //
            // Unlike the scan's own floors, this one costs the caller nothing: a pager whose
            // cursor is its oldest returned row lands exactly on it, so the groups under the cut
            // come back on the next page.
            scanFloorNano = Math.Max(scanFloorNano, groups[Math.Max(0, limit - 1)].StartNano);
            groups.RemoveRange(limit, groups.Count - limit);
        }

        // ONE SERVICE SET FOR THE PAGE, cleared by every row — see BuildRow — and let go after a
        // row that filled it past WideRowServices, so one wide trace cannot make every row after it
        // pay for a wide clear.
        var services = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result   = new List<TraceRowDto>(groups.Count);
        foreach (var (_, _, traceSpans) in groups)
        {
            result.Add(BuildRow(traceSpans, services));
            if (services.Count > WideRowServices)
                services = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        return new TraceQueryPage(result, scanFloorNano, scanFloor.Unreadable);
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    /// <summary>
    /// The most services a row may leave in the page's set before the page starts a fresh one. A
    /// <c>HashSet</c> of up to 64 entries holds at most 89 buckets, so that is the most any clear
    /// wipes; an ordinary trace crosses a handful of services, so a fresh set is the rare case.
    /// </summary>
    internal const int WideRowServices = 64;

    /// <summary>
    /// One row for one trace's matching spans.
    ///
    /// <para><paramref name="services"/> is the PAGE'S scratch set, cleared here; the row keeps only
    /// the array made from it. It was a <c>new HashSet</c> per row — 176 B for an ordinary
    /// one-service row (the set, its buckets, its entries) on a page of up to a thousand rows, of
    /// which only the array outlived the row. Per page and never static: pages run concurrently —
    /// a TraceQL POST takes no admission slot, and every SSE client pages on its own — and a set is
    /// not safe for two of them at once.</para>
    ///
    /// <para>Clearing costs the set's WHOLE bucket array, and the array keeps the width of the widest
    /// row the set has held. One trace of nine thousand services — per-pod service names, under the
    /// 10 000-span clamp — would leave it at 17 519 buckets, and each of up to 999 rows after it would
    /// clear 70 KB: some 70 MB of memset on one page. So the page lets the set go after a row fills it
    /// past <see cref="WideRowServices"/>, and no clear is ever of more than 89 buckets.</para>
    /// </summary>
    private static TraceRowDto BuildRow(List<SpanRecord> spans, HashSet<string> services)
    {
        SpanRecord? root = null;
        bool hasErr = false;
        services.Clear();

        foreach (var s in spans)
        {
            if (s.ParentSpanId.IsEmpty) root = s;
            if (s.Status == SpanStatusCode.Error) hasErr = true;
            services.Add(s.ServiceName);
        }
        root ??= spans.MinBy(s => s.StartTimeUnixNano)!;

        // OUT OF THE BLOB, NOT OUT OF THE MEMOISED DICTIONARY — the same walk the trace list
        // makes, for the same reason and over the same records. `root.Attributes` was the FIRST
        // touch of a hot-tier record's blob here, so the lazy decode ran per page: a Dictionary,
        // a key string and a box per attribute (~987 B against the blob's 375 B for an ordinary
        // eight-attribute span), MEMOISED on the record, so the tier stayed that much heavier
        // until it flushed. Every TraceQL page put back onto the live tier exactly what
        // MergeSpanInto was rewritten to stop putting there.
        HttpSemconvKeys.Resolve(root, out string httpMethod, out string httpPath);

        return new TraceRowDto
        {
            TraceId           = root.TraceId.ToString(),
            SpanId            = root.SpanId.ToString(),
            Name              = root.Name,
            ServiceName       = root.ServiceName,
            Services          = [.. services],
            Status            = hasErr ? "Error" : root.Status.ToString(),
            HttpMethod        = httpMethod,
            HttpPath          = httpPath,
            HttpStatusCode    = root.HttpStatusCode != 0 ? root.HttpStatusCode : null,
            StartTimeUnixNano = root.StartTimeUnixNano,
            DurationNanos     = root.DurationNanos,
            SpanCount         = spans.Count,
        };
    }

    /// <summary>
    /// The semconv key lists, allocated ONCE for the process rather than once per returned row.
    /// A <c>params string[]</c> parameter with literal arguments is a fresh <c>string[]</c> on
    /// every call, and this is called twice per row of every TraceQL page — the arrays were the
    /// row's own allocation, not the caller's, and no caller could see them to hoist them out.
    ///
    /// <para>They are <see cref="HttpSemconvKeys"/>' lists and not this file's own: the trace list
    /// reads the same two attributes of the same span through
    /// <c>TraceStorageEngine.MergeSpanInto</c>, and a second copy here had already drifted two path
    /// keys short of the engine's.</para>
    /// </summary>
    internal static readonly string[] MethodKeys = HttpSemconvKeys.MethodKeys;
    internal static readonly string[] PathKeys   = HttpSemconvKeys.PathKeys;

    /// <summary>
    /// First key that is present with a value, as text — <see cref="HttpSemconvKeys.GetAttr"/>,
    /// which is where the rule now lives for all three readers of these lists. Kept as a name in
    /// this file because the probes and the parity tests reach it by this one.
    /// </summary>
    internal static string GetAttr(IReadOnlyDictionary<string, object?>? attrs, ReadOnlySpan<string> keys) =>
        HttpSemconvKeys.GetAttr(attrs, keys);
}
