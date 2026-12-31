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
/// <para>NOT a minimum over the spans that came back: the oldest span a scan handed over says nothing
/// about how deep it looked — a budget, a soft stop or a segment that did not open stops it above
/// spans it never reached. It comes from <see cref="SpanScanFloor"/>, which the scan fills in as it
/// stops.</para>
///
/// <para>NOR IS IT THE CURSOR — see <see cref="TraceListPage.ScanFloorNano"/>, which carries the
/// same contract for the filter list and the argument for why. Its two jobs here are the page
/// with no usable row (a scan that spent its budget or its time before it met a selected span)
/// and telling the caller when its own cursor has jumped below this height, which is the one
/// thing that turns a short list into a wrong one.</para>
/// </param>
/// <param name="Unreadable">
/// True when the scan met what CANNOT BE READ, now or later, rather than what the next one may read —
/// the same bit, for the same reason, as <see cref="TraceListPage.Unreadable"/>: there is nothing left
/// to ask again, and a stream that treats it as an ordinary budget floor ends by calling a half-read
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

    /// <summary>
    /// What set <see cref="ScanFloorNano"/> (Д1): the scan's limit or the page's own cut of its traces
    /// (<see cref="SpanScanStop.Limit"/>), the scan's budget, its soft stop, or a segment that did not open
    /// right now (<see cref="SpanScanStop.Fault"/>) — see <see cref="SpanScanFloor.StoppedBy"/>.
    /// <see cref="SpanScanStop.None"/> when the page is not capped.
    /// </summary>
    public SpanScanStop StoppedBy { get; init; }

    /// <summary>
    /// Where the page's OWN stop left it, exclusive — its scan's limit, budget or soft stop, or its cut of the
    /// traces (<see cref="SpanScanFloor.StopFloorNano"/>); <c>long.MinValue</c> when none stopped it.
    /// </summary>
    public long StopFloorNano { get; init; } = long.MinValue;

    /// <summary>What set <see cref="StopFloorNano"/> — never <see cref="SpanScanStop.Fault"/>.</summary>
    public SpanScanStop StopCause { get; init; }

    /// <summary>The top of the highest segment that did not open right now: ask again (<see cref="SpanScanFloor.RetryAboveNano"/>).</summary>
    public long? RetryAboveNano { get; init; }

    /// <summary>The top of the highest place the store cannot read at all (<see cref="SpanScanFloor.UnreadableAboveNano"/>); it holds no floor.</summary>
    public long? UnreadableAboveNano { get; init; }

    /// <summary>
    /// The spans the page's scan asked its filter about (<see cref="SpanScanFloor.Examined"/>): in the window, of a
    /// service the filter can select, let through by its hints — what the scan's budget counts.
    /// </summary>
    public long SpansExamined { get; init; }

    /// <summary>Of them, those above the floor of the scan (<see cref="SpanScanFloor.Passed"/>): how deep the page has looked.</summary>
    public long SpansPassed { get; init; }

    /// <summary>
    /// The instant at <see cref="StopFloorNano"/> was cut by the scan (<see cref="SpanScanFloor.InstantCut"/>): more of
    /// its spans were selected than the scan keeps, and the rows of it here are some of its traces, not all. A
    /// caller paging on by nanoseconds asks strictly below it — the next page's top is <see cref="StopFloorNano"/>
    /// − 1, in <see cref="TraceQLExecutor.ExecuteAsync(ITraceProvider, SpanPredicate, long, long, int, CancellationToken)"/>
    /// — and says the rest of the instant is not shown. One paging by milliseconds cannot ask below it without
    /// skipping the rest of that millisecond, so it ends there: the Traces stream ends with its timestamp-collision
    /// words.
    /// </summary>
    public bool InstantCut { get; init; }
}

/// <summary>Hints extracted from the AST to accelerate <see cref="ITraceProvider.SearchSpansAsync"/>.</summary>
public sealed class SearchHints
{
    public string?          ServiceName      { get; set; }
    public SpanStatusCode?  Status           { get; set; }
    public long?            MinDurationNanos { get; set; }
    public long?            MaxDurationNanos { get; set; }
    public short?           HttpStatusCode   { get; set; }
    /// <summary>Necessary attribute conditions (AND-chain only): what a store that is searched by hints may step over data by.</summary>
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
            // string equality additionally pins the value. A store may step
            // over data by both.
            case AttributePredicate anyAttr:
                AddAttrHint(h, anyAttr);
                break;

            // THE TWO HALVES OF `nil` ARE NOT EQUALLY SAFE, and only one of them is a hint.
            //
            // `{ .foo != nil }` requires the key to EXIST, which is exactly what a value-less
            // AttrHint means and the same probe AddAttrHint already emits for <, >, >= and numeric
            // equality.
            //
            // `{ .foo = nil }` requires the key to be ABSENT and must therefore emit NOTHING: the
            // hint would have a store step over the very spans that are the answer. It falls through to no case at all,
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
            // does. Only the key: what a pattern matches cannot be looked up in an index of values.
            // On the name or the service it gives nothing — a pattern is no service to look up.
            case RegexPredicate { Target: RegexTarget.Attribute } regex:
                (h.AttrHints ??= new List<AttrHint>(2)).Add(new AttrHint(regex.Key!, null));
                break;
        }
    }

    private static void AddAttrHint(SearchHints h, AttributePredicate attr)
    {
        // Equality on a string value → the key and the value: TraceQL compares texts
        // OrdinalIgnoreCase, so the literal travels lowercased. Numeric equality matches across
        // representations (long/double/numeric string), so only the presence of the key is
        // necessary there.
        string? lower = attr.Op == TraceQLOp.Eq && !attr.Value.IsNumber
            ? attr.Value.StringVal?.ToLowerInvariant()
            : null;
        (h.AttrHints ??= new List<AttrHint>(2)).Add(new AttrHint(attr.Key, lower));
    }

    // ── Execution ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Returns one <see cref="TraceRowDto"/> per trace where at least one span matches
    /// <paramref name="predicate"/>, plus whether the underlying scan was CAPPED, and why.
    ///
    /// <para>A short result does NOT mean the window is exhausted, and a caller paging backwards
    /// must not read it that way: the scan's limit is ten times the trace limit, and one span-rich
    /// trace turns those spans into far fewer traces than spans; and the scan stops on its budget
    /// and on its soft stop as well as on its limit. What it does mean since Д1: every span the
    /// scan counts towards its limit is one the predicate selected (<see cref="ITraceProvider.ScanSpansAsync"/>)
    /// — an OR-predicate, or one on an attribute, no longer spends the page on spans it then throws
    /// away.</para>
    /// </summary>
    /// <exception cref="TraceQLException">A regular expression of the query ran past its clock on one
    /// value, or the page's matches past its <see cref="TraceQLMatchBudget"/> — a budget of the page's
    /// own; a caller running one query over several pages hands every page the same one, through the overload
    /// that takes one.</exception>
    public static Task<TraceQueryPage> ExecuteAsync(
        ITraceProvider  provider,
        SpanPredicate   predicate,
        DateTimeOffset  from,
        DateTimeOffset  to,
        int             limit,
        CancellationToken ct) =>
        ExecuteAsync(provider, predicate, SpanScan.NanosOf(from), SpanScan.NanosOf(to), limit, default, ct);

    /// <summary>
    /// The same, bounded beside its limit by <paramref name="limits"/>: the most spans its scan asks the filter
    /// about (<see cref="SpanScan.DefaultBudget"/> when 0 or less) and a soft stop — cancelled, the page answers what
    /// was read, with a floor (<see cref="SpanScanStop.Time"/>), not an exception.
    /// </summary>
    /// <exception cref="TraceQLException">As for the overload without limits.</exception>
    public static Task<TraceQueryPage> ExecuteAsync(
        ITraceProvider  provider,
        SpanPredicate   predicate,
        DateTimeOffset  from,
        DateTimeOffset  to,
        int             limit,
        SpanScanLimits  limits,
        CancellationToken ct) =>
        ExecuteAsync(provider, predicate, SpanScan.NanosOf(from), SpanScan.NanosOf(to), limit, limits, ct);

    /// <summary>
    /// The same page, its window in NANOSECONDS: <paramref name="fromNano"/> and <paramref name="toNano"/> are a
    /// span's start since the Unix epoch, both INCLUSIVE, as the scan reads them (<see cref="SpanScan.FromNano"/>,
    /// <see cref="SpanScan.ToNano"/>). The overloads in milliseconds are this one over the first nanosecond of each
    /// of their bounds (<see cref="SpanScan.NanosOf"/>); the page, and what it says, are the same.
    ///
    /// <para>PAST A CUT INSTANT. A page that says <see cref="TraceQueryPage.InstantCut"/> stopped at the instant
    /// <c>I</c> = <see cref="TraceQueryPage.StopFloorNano"/>, and some of that instant's traces are not on it. The next
    /// page asks <c>toNano = I − 1</c>: STRICTLY BELOW <c>I</c>. It shows none of <c>I</c> again, and skips nothing
    /// below it — the rest of <c>I</c>'s millisecond included. A window in milliseconds cannot ask that: its top is
    /// the first nanosecond of a millisecond, so it either takes <c>I</c> in again and meets the same cut, or ends
    /// below <c>I</c> and skips every span that started between its top and <c>I</c>. The traces of <c>I</c> left off
    /// the first page are on neither page: the caller says so.</para>
    /// </summary>
    /// <exception cref="TraceQLException">As for the overload in milliseconds.</exception>
    public static Task<TraceQueryPage> ExecuteAsync(
        ITraceProvider  provider,
        SpanPredicate   predicate,
        long            fromNano,
        long            toNano,
        int             limit,
        CancellationToken ct) =>
        ExecuteAsync(provider, predicate, fromNano, toNano, limit, default, ct);

    /// <summary>The same in nanoseconds, bounded beside its limit by <paramref name="limits"/> as the overload in milliseconds is.</summary>
    /// <exception cref="TraceQLException">As for the overload in milliseconds.</exception>
    public static Task<TraceQueryPage> ExecuteAsync(
        ITraceProvider  provider,
        SpanPredicate   predicate,
        long            fromNano,
        long            toNano,
        int             limit,
        SpanScanLimits  limits,
        CancellationToken ct) =>
        ExecuteAsync(provider, new SpanPredicateEvaluator(predicate), fromNano, toNano, limit, limits, ct);

    /// <summary>
    /// The same in nanoseconds, bounded by <paramref name="limits"/> (<c>default</c>: by nothing beside its limit), its
    /// matches timed against <paramref name="matches"/>: the ONE budget of a query read page after page. A caller paging
    /// one query hands every page the same one, so that its pages match for <see cref="TraceQLMatchBudget.Limit"/>
    /// together, not for that long each — as the TraceQL stream's pages do, and an alert rule's asks
    /// (<c>AggregateAsync</c>, the overload that takes one). Null: a budget of this page's own, as the overloads
    /// without one. One page at a time: a budget is not for two pages at once (<see cref="TraceQLMatchBudget"/>).
    ///
    /// <para>One overload takes both, and none the budget alone: beside the one with limits, it would make a call
    /// that passes <c>default</c> in that place ambiguous.</para>
    /// </summary>
    /// <exception cref="TraceQLException">As for the overload in milliseconds; the matches past
    /// <paramref name="matches"/> — this page's together with those of the pages that charged it before.</exception>
    public static Task<TraceQueryPage> ExecuteAsync(
        ITraceProvider      provider,
        SpanPredicate       predicate,
        long                fromNano,
        long                toNano,
        int                 limit,
        SpanScanLimits      limits,
        TraceQLMatchBudget? matches,
        CancellationToken   ct) =>
        ExecuteAsync(provider,
            matches is null ? new SpanPredicateEvaluator(predicate) : new SpanPredicateEvaluator(predicate, matches),
            fromNano, toNano, limit, limits, ct);

    /// <summary>
    /// The page, its spans selected by <paramref name="evaluator"/> — ONE per page, never shared: it
    /// holds the span it is evaluating. Internal so a test can hand in its own and count the walks
    /// the page made.
    /// </summary>
    internal static Task<TraceQueryPage> ExecuteAsync(
        ITraceProvider         provider,
        SpanPredicateEvaluator evaluator,
        DateTimeOffset         from,
        DateTimeOffset         to,
        int                    limit,
        CancellationToken      ct) =>
        ExecuteAsync(provider, evaluator, SpanScan.NanosOf(from), SpanScan.NanosOf(to), limit, default, ct);

    // THE ONE PATH every overload takes: the window in nanoseconds, both ends in.
    internal static async Task<TraceQueryPage> ExecuteAsync(
        ITraceProvider         provider,
        SpanPredicateEvaluator evaluator,
        long                   fromNano,
        long                   toNano,
        int                    limit,
        SpanScanLimits         limits,
        CancellationToken      ct)
    {
        // Ten selected spans a trace of headroom for the grouping.
        //
        // WHAT THIS RETAINS, MEASURED, because ten times a caller-supplied number is worth
        // writing down. A SpanRecord carrying an ordinary eight-attribute OTel attribute map
        // weighs about 607 bytes — the 375-byte msgpack blob, two strings and the record
        // (SpanSearchBoundTests measures it on its fixture) — so the scan's heap peaks at
        // spanLimit × ~0.6 KB, and at twice that when its oldest instant holds more spans than
        // fit: it keeps as many again of that instant, and past them cuts it, said
        // (SpanScanFloor.InstantCut) — a batch stamped with one time no longer makes the peak
        // the batch's size:
        //   * the SSE route (GET /api/traces/query/stream) pages at QlStreamPageSize = 200, so
        //     2 000 spans ≈ 1.2 MB per connected client (2.4 MB at most, over such an instant),
        //     and the stream is one page at a time;
        //   * POST /api/traces/query clamps limit to 1 000, so 10 000 spans ≈ 5.8 MB (11.6 MB at
        //     most) — PER CONCURRENT REQUEST, and the trace endpoints take no slot from QueryGuard
        //     by design, so nothing serialises them.
        //
        // LEFT AS IT IS, deliberately. The peak is proportional to what the caller asked for and
        // bounded by it — this is not the unbounded-in-the-match-count shape that killed the
        // server — and cutting the multiplier would silently return fewer TRACES than the caller
        // asked for on any span-rich service, which is the failure the multiplier exists to
        // prevent. If concurrent TraceQL POSTs ever need bounding, the honest place is admission
        // control over the endpoint, not a quieter answer here.
        int spanLimit = Math.Max(1, limit) * 10;

        // The scan reports where it STOPPED, and why. Nothing here may reconstruct that from the spans
        // it returned — see TraceQueryPage.ScanFloorNano for what a pager does with a floor that is
        // too low.
        var scanFloor = new SpanScanFloor();
        var scan      = new SpanScan
        {
            FromNano  = fromNano,
            ToNano    = toNano,
            Predicate = evaluator.Predicate,
            Limit     = spanLimit,
            Budget    = limits.Budget > 0 ? limits.Budget : SpanScan.DefaultBudget,
            Stop      = limits.Stop,
            Evaluator = evaluator,
        };

        // Every span handed over is one the predicate selected — ONLY TRUE SELECTS, three-valued
        // (issue #74), asked inside the scan on the evaluator given, which reads every attribute the
        // filter names in one walk of the span's map (#94).
        var traces = new Dictionary<TraceId, List<SpanRecord>>();
        await foreach (var s in provider.ScanSpansAsync(scan, scanFloor, ct).ConfigureAwait(false))
        {
            if (!traces.TryGetValue(s.TraceId, out var list))
            {
                list = new List<SpanRecord>(4);
                traces[s.TraceId] = list;
            }
            list.Add(s);
        }

        long         scanFloorNano = scanFloor.FloorNano;
        long         stopFloorNano = scanFloor.StopFloorNano;
        SpanScanStop stopCause     = scanFloor.StopCause;
        SpanScanStop stoppedBy     = scanFloor.StoppedBy;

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
            //
            // A cut of the page's own making: its LIMIT, like the scan's limit — "the newest N".
            long cut = groups[Math.Max(0, limit - 1)].StartNano;
            if (cut > scanFloorNano) { scanFloorNano = cut; stoppedBy = SpanScanStop.Limit; }
            if (cut > stopFloorNano) { stopFloorNano = cut; stopCause = SpanScanStop.Limit; }
            groups.RemoveRange(Math.Max(0, limit), groups.Count - Math.Max(0, limit));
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
        return new TraceQueryPage(result, scanFloorNano, scanFloor.Unreadable)
        {
            StoppedBy           = stoppedBy,
            StopFloorNano       = stopFloorNano,
            StopCause           = stopCause,
            RetryAboveNano      = scanFloor.RetryAboveNano,
            UnreadableAboveNano = scanFloor.UnreadableAboveNano,
            SpansExamined       = scanFloor.Examined,
            SpansPassed         = scanFloor.Passed,
            // The page's own cut above the scan's leaves none of the cut instant on the page.
            InstantCut          = scanFloor.InstantCut && stopFloorNano == scanFloor.StopFloorNano,
        };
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
        SpanRecord  first = spans[0];
        SpanRecord? root  = null;
        bool hasErr = false;
        services.Clear();

        foreach (var s in spans)
        {
            if (IsBefore(s, first)) first = s;
            if (s.ParentSpanId.IsEmpty && (root is null || IsBefore(s, root))) root = s;
            if (s.Status == SpanStatusCode.Error) hasErr = true;
            services.Add(s.ServiceName);
        }
        return RowOf(root ?? first, root is not null, hasErr, [.. services], spans.Count, first.StartTimeUnixNano, partial: null);
    }

    /// <summary>As the spans of a trace stand and its root is chosen: the earlier one, of two at once the longer, of two as long the one with the lower id.</summary>
    private static bool IsBefore(SpanRecord a, SpanRecord b) =>
        a.StartTimeUnixNano != b.StartTimeUnixNano ? a.StartTimeUnixNano < b.StartTimeUnixNano
        : a.DurationNanos != b.DurationNanos       ? a.DurationNanos > b.DurationNanos
        : a.SpanId.RawValue < b.SpanId.RawValue;

    /// <summary>
    /// The row of a trace whose matching spans are known: <paramref name="root"/> — the span it shows — and what the
    /// rest add to it. One place for the two that build one: a page's rows of its own spans, and the pager's
    /// (<see cref="TraceQLPager"/>), of the trace's.
    /// </summary>
    internal static TraceRowDto RowOf(
        SpanRecord root, bool ofRoot, bool hasErr, string[] services, int spanCount, long placeNano, string? partial)
    {
        // OUT OF THE BLOB, NOT OUT OF THE MEMOISED DICTIONARY — the same walk the trace list
        // makes, for the same reason and over the same records. `root.Attributes` was the FIRST
        // touch of a hot-tier record's blob here, so the lazy decode ran per page: a Dictionary,
        // a key string and a box per attribute (~987 B against the blob's 375 B for an ordinary
        // eight-attribute span), MEMOISED on the record, so the tier stayed that much heavier
        // until it flushed. Every TraceQL page put back onto the live tier exactly what
        // the trace list had been rewritten to stop putting there.
        HttpSemconvKeys.Resolve(root, out string httpMethod, out string httpPath);

        return new TraceRowDto
        {
            TraceId           = root.TraceId.ToString(),
            SpanId            = root.SpanId.ToString(),
            Name              = root.Name,
            ServiceName       = root.ServiceName,
            Services          = services,
            Status            = hasErr ? "Error" : root.Status.ToString(),
            HttpMethod        = httpMethod,
            HttpPath          = httpPath,
            HttpStatusCode    = root.HttpStatusCode != 0 ? root.HttpStatusCode : null,
            StartTimeUnixNano = root.StartTimeUnixNano,
            DurationNanos     = root.DurationNanos,
            SpanCount         = spanCount,
            HasRoot           = ofRoot ? true : null,
            Partial           = partial,
            PlaceNano         = placeNano,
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
    /// <c>TraceOutline</c>, and a second copy here had already drifted two path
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
