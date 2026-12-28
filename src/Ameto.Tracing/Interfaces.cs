namespace Ameto.Tracing;

/// <summary>
/// Accepts pre-decoded spans for storage. Non-blocking on the hot path.
/// </summary>
public interface ISpanIngester
{
    /// <summary>
    /// Enqueue a batch of decoded spans.
    /// Returns false when the ring buffer is full (back-pressure).
    /// </summary>
    bool TryIngest(ReadOnlySpan<SpanIngestItem> spans, out int accepted);
}

/// <summary>
/// THE RAW SPAN SINK (TI#3): a parser hands each span over as spans of its own request buffer —
/// ids and times as values, the name, the service and the msgpack attribute blob as UTF-8 /
/// msgpack bytes — and the sink copies them into the ingest ring's arena. No
/// <see cref="SpanIngestItem"/>, no name string, no attribute array per span.
///
/// <para><b>It is the only way into the ring.</b> <see cref="ISpanIngester"/>, which takes items,
/// is implemented over the same ring by transcoding each item into this shape, so the ring holds
/// one form whichever door a span came through.</para>
///
/// <para><b>The contract.</b> <see cref="InternService"/> is called once per resource block and
/// its index passed with every span under it. <see cref="TryIngestRaw"/> answers false when the
/// span was refused (back-pressure: the ring's slots or its byte budget) — and once one span of a
/// batch is refused, the rest of that batch is too, so a batch lands as a PREFIX, exactly as
/// <see cref="ISpanIngester.TryIngest"/> always has. <see cref="EndBatch"/> must be called when the
/// batch is over, however it ends (a <c>finally</c>): the calling thread holds a piece of the arena
/// between spans, and that is what gives it back. The name and service must be valid UTF-8.</para>
///
/// <para><b>Partial batches.</b> A parser that throws part-way (a malformed tail) leaves the spans
/// it had already handed over in the ring — the same as the log path's streaming parsers — and
/// the receiver answers 400, which OTLP defines as not retryable. Nothing needs a separate
/// "batch done" wake-up: the ring signals the drainer per span.</para>
/// </summary>
public interface ISpanSink
{
    /// <summary>
    /// Interns a resource block's <c>service.name</c> ONCE and returns its pool index, so the
    /// spans under it do not each re-hash the same name. -1 when there is nothing to intern or
    /// the pool does not take it — the span's bytes then carry it alone, and nothing is lost.
    /// </summary>
    int InternService(ReadOnlySpan<byte> serviceUtf8);

    /// <summary>
    /// Takes one span into the ring. <paramref name="serviceIdx"/> is what
    /// <see cref="InternService"/> returned for <paramref name="serviceUtf8"/> (or -1).
    /// </summary>
    bool TryIngestRaw(
        TraceId            traceId,
        SpanId             spanId,
        SpanId             parentSpanId,
        long               startTimeUnixNano,
        long               durationNanos,
        ReadOnlySpan<byte> nameUtf8,
        int                serviceIdx,
        ReadOnlySpan<byte> serviceUtf8,
        SpanKind           kind,
        SpanStatusCode     status,
        short              httpStatusCode,
        ReadOnlySpan<byte> msgpackAttributes);

    /// <summary>
    /// The batch is over: gives back the arena the calling thread held for it, and reports what
    /// the batch had refused. Call it from a <c>finally</c>.
    /// </summary>
    void EndBatch();

    /// <summary>
    /// Whether what the calling thread's batch refused was refused FOR ROOM — a ring full by slots,
    /// by arena or by bytes in flight, which a retry finds freer as the drainer works — rather than
    /// for a span heavier than the whole ring, which no retry fits (#138). Read after a refusal and
    /// before <see cref="EndBatch"/>, which forgets it. The receivers answer 503/UNAVAILABLE, which
    /// exporters retry, only for a batch refused whole for room; a batch whose first span can never
    /// fit stays a partial success. A sink that cannot tell says true.
    /// </summary>
    bool RefusedForRoom => true;
}

/// <summary>
/// A single decoded span ready for ingestion.
/// Heap-allocated to carry variable-length fields (name, service, attributes bytes).
///
/// <para>Still the WAL's replay type (<c>SpanWriteAheadLog.ReadAll</c>) and the shape the item
/// APIs take — <see cref="ISpanIngester"/> and the parsers' list-returning <c>Parse</c> overloads,
/// which the gRPC receiver and the tests use. It never reaches the ring: an item is turned into
/// the raw form on the way in (<see cref="ISpanSink"/>).</para>
/// </summary>
public sealed class SpanIngestItem
{
    public TraceId        TraceId             { get; init; }
    public SpanId         SpanId              { get; init; }
    public SpanId         ParentSpanId        { get; init; }
    public long           StartTimeUnixNano   { get; init; }
    public long           DurationNanos       { get; init; }
    public string         Name                { get; init; } = string.Empty;
    public string         ServiceName         { get; init; } = string.Empty;
    public SpanKind       Kind                { get; init; }
    public SpanStatusCode Status              { get; init; }

    /// <summary>Pre-serialised msgpack attributes blob. May be empty.</summary>
    public byte[]         AttributesBytes     { get; init; } = [];

    /// <summary>Promoted HTTP response status code (0 = absent). Extracted before msgpack serialisation.</summary>
    public short          HttpStatusCode      { get; init; }
}

/// <summary>
/// Returns a service dependency graph for a time window.
/// Built from .svcgraph sidecar files — no span deserialisation.
/// </summary>
public interface IServiceGraphProvider : Ameto.Core.IQueryAvailability
{
    Task<ServiceGraphDto> GetServiceGraphAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);
}

/// <summary>Service-level aggregate for one node in the graph.</summary>
public sealed class ServiceNodeDto
{
    public string ServiceName { get; init; } = string.Empty;
    public uint   SpanCount   { get; init; }
    public double ErrorRate   { get; init; }  // 0–1
    public double P95Ms       { get; init; }
}

/// <summary>Directed call edge between two services.</summary>
public sealed class ServiceEdgeDto
{
    public string From       { get; init; } = string.Empty;
    public string To         { get; init; } = string.Empty;
    public uint   CallCount  { get; init; }
    public uint   ErrorCount { get; init; }
    public double ErrorRate  { get; init; }  // 0–1
    public double P95Ms      { get; init; }
}

/// <summary>Full service dependency graph response.</summary>
public sealed class ServiceGraphDto
{
    public ServiceNodeDto[] Nodes { get; init; } = [];
    public ServiceEdgeDto[] Edges { get; init; } = [];
}

/// <summary>
/// Returns pre-aggregated per-service stats (from .stats sidecar files — no span scan).
/// </summary>
public interface ITraceStatsProvider : Ameto.Core.IQueryAvailability
{
    /// <summary>
    /// Merges per-service histograms for all segments in [from, to].
    /// Returns one entry per service name across all matching segments + hot tier.
    ///
    /// <para>The services of <see cref="GetWindowStatsAsync"/>, without what it says about them:
    /// a segment an edge cuts may be counted whole here, and nothing says so. A caller that has to
    /// know asks <see cref="GetWindowStatsAsync"/>.</para>
    /// </summary>
    Task<IReadOnlyList<Ameto.Tracing.Storage.ServiceSegmentStats>> GetAggregateStatsAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);

    /// <summary>
    /// Per-service totals of the spans that STARTED in <c>[from, to]</c> (inclusive, millisecond
    /// precision as given), and what the read could not vouch for: spans counted that may have
    /// started outside the window, and parts of the window it could not read. See
    /// <see cref="TraceStatsRead"/>.
    ///
    /// <para>The default is for a provider that only has whole-segment totals: everything it
    /// counted is said to be possibly outside, and the window covered is unbounded — an answer
    /// that is never exact, and never claims to be.</para>
    /// </summary>
    async Task<TraceStatsRead> GetWindowStatsAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        var whole = await GetAggregateStatsAsync(from, to, ct).ConfigureAwait(false);
        return TraceStatsRead.CountedWhole(whole);
    }
}

/// <summary>
/// One window's span statistics and what they vouch for.
/// </summary>
/// <param name="Services">One entry per service, without regard to case; the name is the
/// ordinal-least spelling met. Each says how many of its spans may lie outside the window
/// (<see cref="Ameto.Tracing.Storage.ServiceSegmentStats.OutsideAtMost"/>) and its duration sum
/// when every span counted came with one.</param>
/// <param name="CoveredFromNano">The earliest a counted span may have started: the window's start,
/// or earlier where a segment or block was counted whole across it.</param>
/// <param name="CoveredToNano">The latest a counted span may have started — the window's end or later.</param>
/// <param name="OutsideAtMost">How many of the counted spans may have started outside the window: 0
/// when every span was placed by its own start. An upper bound, not a count — most of them are usually
/// inside. What is counted whole across an edge: a segment whose sidecar has no block section (an older
/// release's) or whose spans this build does not walk by block (a v2 segment's), and a block an edge
/// cuts that the read did not count from its spans — past its budget
/// (<c>StatsSidecar.MaxCutBlocksPerRead</c>), because its spans would not read, or because they read
/// and are not the ones its sidecar's entries describe (the segment changed since its sidecar was
/// written).</param>
/// <param name="Unreadable">Part of the window could not be read — a segment lost or unreadable; a
/// sidecar missing, held shut by another program, or whose body does not read; the cold tier not yet
/// loaded after a start, or not wholly scanned; a segment retired under the read twice in a row. Spans there are missing from the
/// counts, not estimated. A missing or damaged sidecar is queued for a rebuild from its segment's
/// spans, which the trace index worker makes on a later tick — a read after that has it, not the next
/// read as such; a fault of the machine's is tried again, but a segment whose own spans do not read
/// stays unreadable until it is merged or expires, and a v2 segment is left to compaction. Counted
/// rather than missing: a block an edge cuts whose spans would not read from its segment, or read and
/// are not the ones its sidecar describes — counted whole from its sidecar, its spans in
/// <paramref name="OutsideAtMost"/>. The second is a segment changed since its sidecar was written
/// (damaged, most likely): it is not rebuilt, and a window whose edge cuts that block stays unreadable
/// until the segment is merged or expires — at a read that decompresses the block: past the read's
/// budget (<c>StatsSidecar.MaxCutBlocksPerRead</c>) a cut block is counted whole without being
/// decompressed, and the window is not called unreadable for it; one over the whole segment is answered from its sidecar's
/// body, exact.</param>
public sealed record TraceStatsRead(
    IReadOnlyList<Ameto.Tracing.Storage.ServiceSegmentStats> Services,
    long CoveredFromNano,
    long CoveredToNano,
    long OutsideAtMost,
    bool Unreadable)
{
    /// <summary>Every span counted started in the window, and the whole window was read.</summary>
    public bool Exact => OutsideAtMost == 0 && !Unreadable;

    /// <summary>
    /// Whole-segment totals, vouched for as nothing more: every span possibly outside, the window
    /// unbounded, duration sums unknown. The answer of a provider that cannot cut a segment.
    /// </summary>
    public static TraceStatsRead CountedWhole(IReadOnlyList<Ameto.Tracing.Storage.ServiceSegmentStats> whole)
    {
        var  services = new Ameto.Tracing.Storage.ServiceSegmentStats[whole.Count];
        long outside  = 0;
        for (int i = 0; i < whole.Count; i++)
        {
            var s = whole[i];
            services[i] = new Ameto.Tracing.Storage.ServiceSegmentStats
            {
                ServiceName      = s.ServiceName,
                SpanCount        = s.SpanCount,
                ErrorCount       = s.ErrorCount,
                MinDurationNanos = s.MinDurationNanos,
                MaxDurationNanos = s.MaxDurationNanos,
                Buckets          = s.Buckets,
                OutsideAtMost    = s.SpanCount,
                DurationSumNanos = null,
            };
            outside += s.SpanCount;
        }
        return new TraceStatsRead(services, long.MinValue, long.MaxValue, outside, Unreadable: false);
    }
}

/// <summary>HTTP statuses from <paramref name="From"/> to <paramref name="To"/>, both included: one of them, or a class.</summary>
public readonly record struct HttpStatusRange(int From, int To)
{
    /// <summary>A span with no HTTP status has 0, and is in no range.</summary>
    public bool Holds(int code) => code != 0 && code >= From && code <= To;
}

/// <summary>
/// Pre-aggregated trace-level views built from <c>.tracesum</c> sidecars — the list rows
/// and the volume sparkline are served without deserialising any spans.
/// </summary>
public interface ITraceSummaryProvider : Ameto.Core.IQueryAvailability
{
    /// <summary>
    /// Newest-first, filtered trace summaries for the list view. Merges the hot tier with
    /// cold <c>.tracesum</c> bodies (deduped by trace id), applies the cheap filters, and
    /// returns at most <paramref name="limit"/> rows.
    ///
    /// <para>The result also says whether the scan was CAPPED — see
    /// <see cref="TraceListPage.Capped"/>. A caller paging backwards through a window cannot
    /// infer that from the row count, because the filters are applied AFTER the scan cap
    /// bites: a page of twelve rows can mean "twelve matched in the whole window" or "twelve
    /// matched among the first few thousand traces I was allowed to look at", and those two
    /// answers end a stream very differently.</para>
    /// </summary>
    Task<TraceListPage> GetTraceListAsync(
        DateTimeOffset   from,
        DateTimeOffset   to,
        string?          serviceName,
        string?          spanName,
        SpanStatusCode?  status,
        long?            minDurationNanos,
        long?            maxDurationNanos,
        int              limit,
        CancellationToken ct = default);

    /// <summary>
    /// Trace volume (total/error counts + time-bucketed sparkline) over [from, to],
    /// read from the tiny <c>.tracesum</c> volume headers + hot tier.
    /// </summary>
    Task<TraceVolume> GetTraceVolumeAsync(
        DateTimeOffset from, DateTimeOffset to, int buckets, CancellationToken ct = default);
}

/// <summary>
/// One page of the trace list, plus the bit its caller cannot work out for itself.
/// </summary>
/// <param name="Rows">Newest-first, at most the requested limit.</param>
/// <param name="Capped">
/// True when the scan stopped because it ran out of ROOM rather than out of DATA — it hit the
/// internal scan cap, met a segment it could not read, or more traces survived the filters than
/// the limit allowed through. False is the strong statement: every trace in <c>[from, to]</c>
/// that STILL EXISTS was examined and these are all the ones that matched.
///
/// <para>Read that qualifier with <see cref="Unreadable"/> beside it, because the two CAN both be
/// set and the interesting case is when only the second is. A page whose window overlaps a segment
/// that vanished on some EARLIER request opened every file that exists and finished all of them,
/// so it is not capped by anything: there is no height a narrower page could settle that this one
/// did not. It is still missing rows, permanently, and <see cref="Unreadable"/> is the field that
/// says so. Capped means "ask me again, lower down"; Unreadable means "there is nothing left to
/// ask".</para>
/// </param>
/// <param name="ScanFloorNano">
/// THE HEIGHT ABOVE WHICH THIS PAGE SETTLED ITS WINDOW, as an EXCLUSIVE lower bound: every trace
/// in <c>(ScanFloorNano, to]</c> was examined AND every one of them that matched is in
/// <see cref="Rows"/>. Below it, this page claims nothing at all. <c>long.MinValue</c> means the
/// settled band is the whole of <c>[from, to]</c> — which is exactly when <see cref="Capped"/>
/// is false.
///
/// <para>NOT a minimum over the rows that were merged, and NOT the cursor. The hot tier is
/// merged over the whole window with no cap, so ONE late-arriving span drags such a minimum an
/// hour below anything the cold walk reached; and cold segments overlap, so a WIDE segment
/// tripping the cap drags it below a NARROWER segment nested inside its range that was never
/// opened.</para>
///
/// <para>IT IS NOT THE CURSOR EITHER, and that is the harder half. A pager that moves its
/// ceiling to this height jumps over rows it has not sent yet whenever the floor sits ABOVE the
/// oldest row of the page — which emits them on a later page, after older rows, in a list the
/// client renders in arrival order. The cursor is the oldest row the page returned; this floor
/// has exactly two jobs beside it:</para>
/// <list type="number">
///   <item>THE PAGE WITH NO USABLE ROW. Filters run after the merge, so a page can come back
///   empty (or holding only rows an earlier page already sent) while a thousand traces were read
///   and rejected. There is no row to page from, and this is the only cursor that case has —
///   sound precisely because everything above it was settled, so moving the ceiling down to it
///   skips nothing.</item>
///   <item>HONESTY. When the cursor DOES land below this height, the band between them was never
///   examined and never will be: every later ceiling is lower still. The stream reports that as
///   truncation instead of claiming the window was read out.</item>
/// </list>
/// </param>
/// <param name="Unreadable">
/// True when this page met a segment inside its window that it COULD NOT READ — a file that
/// vanished, or one a power cut left truncated — as opposed to one it merely ran out of budget
/// to open. <see cref="ScanFloorNano"/> covers both, and for a pager that is the same fact; for
/// the STREAM above it, it is not.
///
/// <para>WHY IT HAS TO BE ITS OWN BIT. A budget skip is self-correcting: the segment stays in the
/// snapshot, the next page's narrower window reaches it, and the floor stops being reported.
/// A FAULT is not, because the engine HEALS the snapshot on the very page that discovers it —
/// <c>RemoveColdSegment</c> drops a vanished file so later reads do not keep failing on it — and
/// after that no later page can find the segment, meet the fault, or record the floor. If the
/// cursor never had to descend past that one floor, every later page then reported a window it
/// had read out, and the stream ended <c>done {"complete":true}</c> having delivered half of it.
/// Measured: two segments of 40 traces each, the OLDER one unlinked, 40 of 80 rows and a positive
/// claim of completeness.</para>
///
/// <para>So the removal keeps its job and this bit carries the memory of it. It is deliberately
/// COARSE — a bool for the whole window, not a height — because the one thing a consumer may
/// never do with it is decide the fault has been made good by a later page. It has not; nothing
/// re-reads a file that is gone.</para>
///
/// <para>WHICH IS ALSO WHAT KEEPS IT OFF THE FAULTS A LATER PAGE DOES MAKE GOOD, and that boundary
/// had to be drawn explicitly because three different events arrive through one catch block.
/// <c>TraceStorageEngine.ColdReadFault</c> names them, and only two of the four set this bit: a
/// segment genuinely LOST, and one that is present and CORRUPT — both permanent, both invisible to
/// every later page. The other two set <see cref="ScanFloorNano"/> and nothing else. A compaction
/// HANDOVER means this walk held the pre-swap snapshot and the rows are in the replacement, which
/// the next page reads; a TRANSIENT fault means the data directory could not be reached at all,
/// which the next request retries. Measured before the split: 1 in 60 requests racing a compaction
/// pass on an undamaged server came back with this bit set and nothing recorded in
/// <c>VanishedRegionLog</c> — the memory right, the request wrong — and a single mount blip set it
/// permanently over the whole cold tier. Both produced the red "deleted or damaged" banner and a
/// frozen list on a server with nothing wrong with it.</para>
///
/// <para>AND THE MEMORY IS THE ENGINE'S, NOT THE REQUEST'S. Scoping it to one stream is the same
/// forbidden decision made one level up: the removal is PROCESS-WIDE and PERMANENT, so a bit that
/// dies with the stream leaves the fault recordable exactly once, by whichever request happened to
/// discover it. Measured through <c>/api/traces/stream</c> with the SAME request issued twice —
/// <c>query-error</c> and 50 rows, then <c>done {"complete":true}</c> and the same 50 of 100. In
/// the product that second request is a REFRESH, the control beside the banner, so one click
/// converted "half your traces are gone" into a list labelled complete. <c>VanishedRegionLog</c>
/// keeps the ranges instead, bounded in size and pruned by retention, and this bit is set for any
/// window overlapping one — which is why a page can carry it with <see cref="Capped"/> false.</para>
/// </param>
/// <param name="StopFloorNano">
/// Where the read itself ended, at its limit or when its time was up; <c>long.MinValue</c> when it has been
/// all the way down. It lies below <see cref="ScanFloorNano"/> when data higher up could not be read right
/// now. The lists of the span segments say it (<see cref="Ameto.Tracing.Storage.Segments"/>), and nobody asks yet.
/// </param>
public readonly record struct TraceListPage(
    IReadOnlyList<Ameto.Tracing.Storage.TraceSummary> Rows,
    bool Capped,
    long ScanFloorNano,
    bool Unreadable = false,
    long StopFloorNano = long.MinValue);

/// <summary>
/// Where a bounded span scan actually stopped, filled in by
/// <see cref="ITraceProvider.ScanSpansAsync"/> and <see cref="ITraceProvider.SearchSpansAsync"/>
/// for a caller that has to page past it.
///
/// <para>An async iterator cannot return a second value, and the caller cannot work this one
/// out for itself: only the scan knows which tier evicted, which segment it broke inside, and
/// which segment it never opened. Allocated by the caller and passed in, because the alternative
/// — inferring the floor from the spans that came back — is precisely the unsound rule this type
/// exists to replace.</para>
///
/// <para><b>THREE HEIGHTS, NOT ONE</b> (Д1). A scan stops for reasons of its own — its limit, its
/// budget, its time — at <see cref="StopFloorNano"/>; a segment that would not open RIGHT NOW holds
/// <see cref="RetryAboveNano"/>, which the next ask usually makes good; data the store cannot read
/// at all lifts <see cref="UnreadableAboveNano"/>, which holds no floor — nothing below it is
/// waiting to be read, so a pager goes on past it. <see cref="FloorNano"/> is the highest of the
/// first two, as one floor always was; <see cref="StoppedBy"/> says which. One height hid the
/// difference: a segment that did not open, then a limit, read as a limit — "the newest N" — while
/// the segment's spans were newer than some of the N.</para>
/// </summary>
public sealed class SpanScanFloor
{
    /// <summary>
    /// EXCLUSIVE lower bound of the region the scan speaks for: every MATCHING span whose start
    /// is STRICTLY GREATER than this was yielded. <c>long.MinValue</c> — the window was read out.
    /// The highest of <see cref="StopFloorNano"/> and <see cref="RetryAboveNano"/>, and of a
    /// <see cref="StoppedAboveUnreadable"/> of the search that predates them.
    /// </summary>
    public long FloorNano { get; private set; } = long.MinValue;

    /// <summary>True once the scan has admitted it did not read the whole window.</summary>
    public bool Truncated => FloorNano != long.MinValue;

    /// <summary>
    /// True when the scan met a segment it COULD NOT READ, as opposed to one it had no room
    /// left to open. See <see cref="TraceListPage.Unreadable"/> for why the two cannot share
    /// one signal: a fault heals itself out of the segment snapshot, so no later page can
    /// rediscover it, and a stream that forgets it ends by claiming a window it never read.
    /// </summary>
    public bool Unreadable { get; private set; }

    /// <summary>
    /// Where the scan's OWN stop left it, exclusive: its limit, its budget or its time
    /// (<see cref="StopCause"/>). Every matching span above it, in every segment the scan could read,
    /// was handed over — and, when <see cref="InstantCut"/>, part of the instant at it. <c>long.MinValue</c>
    /// — nothing of the scan's own stopped it: the window was read out, but for what
    /// <see cref="RetryAboveNano"/> and <see cref="UnreadableAboveNano"/> name.
    /// </summary>
    public long StopFloorNano { get; private set; } = long.MinValue;

    /// <summary>
    /// THE INSTANT AT THE FLOOR WAS CUT: more selected spans start at <see cref="StopFloorNano"/> itself than
    /// the scan keeps — <see cref="SpanScan.Limit"/>, and as many again of its oldest instant — and the ones it
    /// kept are handed over: the only spans at the floor that are, the rest of that instant not. Its stop is
    /// the limit's (<see cref="SpanScanStop.Limit"/>), so a caller that reads a stop as a sample or a part reads
    /// this one so. A pager that asks for the instant again meets the same cut: it pages on strictly below it,
    /// and the spans of the instant not handed over are lost to it — said, as a stream says a timestamp it
    /// cannot page past.
    /// </summary>
    public bool InstantCut { get; private set; }

    /// <summary>
    /// What set <see cref="StopFloorNano"/>: <see cref="SpanScanStop.Limit"/>, <see cref="SpanScanStop.Budget"/>
    /// or <see cref="SpanScanStop.Time"/> — never <see cref="SpanScanStop.Fault"/>; <see cref="SpanScanStop.None"/>
    /// when it is not set. A caller that words its reading by the stop reads this, not <see cref="StoppedBy"/>:
    /// a fault above the stop takes the maximum, and with it the stop's own cause.
    /// </summary>
    public SpanScanStop StopCause { get; private set; }

    /// <summary>
    /// The top of the highest segment that did not open RIGHT NOW — a compaction handing it over, a
    /// file another process held, a volume that blipped — inside the window: ASK AGAIN, the next read
    /// usually opens it. Null when none. It outlives any stop: the segment's spans may be newer than
    /// what the scan read after it.
    /// </summary>
    public long? RetryAboveNano { get; private set; }

    /// <summary>
    /// The top of the highest place in the window the store cannot read at all — a damaged segment,
    /// one that is gone, a range startup could not load — once <see cref="Unreadable"/> has a height.
    /// It holds no floor: there is nothing below it a later read would make good, and a pager that
    /// stopped at it would stand still. Null when no such place has a height of its own.
    /// </summary>
    public long? UnreadableAboveNano { get; private set; }

    /// <summary>
    /// What set <see cref="FloorNano"/>, the highest floor: <see cref="SpanScanStop.Fault"/> for a segment
    /// that did not open right now, the stop's own cause otherwise; <see cref="SpanScanStop.None"/> when the
    /// window was read out. At equal heights the cause that reached it first stays.
    /// </summary>
    public SpanScanStop StoppedBy { get; private set; }

    /// <summary>
    /// The spans the scan asked its filter about (<see cref="SpanScan.Budget"/> counts these): in the window,
    /// of a service the filter can select, and let through by its scalar hints — status, HTTP status code,
    /// duration, a root where only roots match. A span of a service the filter rules out is not counted, nor
    /// is one the hints turned away: the filter was not asked about it. Each copy of a span met twice is
    /// counted.
    /// </summary>
    public long Examined { get; private set; }

    /// <summary>
    /// The selected spans HANDED OVER — answered TRUE by the filter, above <see cref="StopFloorNano"/> (and, cut,
    /// of the instant at it: <see cref="InstantCut"/>), each once: the N of "the newest N". A selected span the
    /// limit turned away, or one below the floor the scan met on its way, is not counted.
    /// </summary>
    public long Selected { get; private set; }

    /// <summary>
    /// Records one place the scan stopped short of its window at its LIMIT — the call the search
    /// always made, <see cref="StoppedAbove(long, SpanScanStop)"/> with <see cref="SpanScanStop.Limit"/>.
    /// </summary>
    public void StoppedAbove(long nano) => StoppedAbove(nano, SpanScanStop.Limit);

    /// <summary>
    /// Records one place the scan stopped short, and why. Always the MAXIMUM of what it is told: each
    /// call names a height above which everything was handed over, so the highest is the only one every
    /// other sits below — and a floor that is too LOW is a floor a pager jumps past. A
    /// <see cref="SpanScanStop.Fault"/> raises <see cref="RetryAboveNano"/>; any other cause
    /// <see cref="StopFloorNano"/>. <c>long.MinValue</c> names no height and changes nothing.
    /// </summary>
    public void StoppedAbove(long nano, SpanScanStop cause)
    {
        ArgumentOutOfRangeException.ThrowIfEqual((int)cause, (int)SpanScanStop.None, nameof(cause));
        if (nano == long.MinValue) return;
        if (cause == SpanScanStop.Fault)
        {
            if (RetryAboveNano is not { } retry || nano > retry) RetryAboveNano = nano;
        }
        else if (nano > StopFloorNano)
        {
            StopFloorNano = nano;
            StopCause     = cause;
        }
        Raise(nano, cause);
    }

    /// <summary>
    /// The same, for a segment that could not be READ — the search's call (<see cref="ITraceProvider.SearchSpansAsync"/>),
    /// which holds its floor at a damaged segment. Sets <see cref="Unreadable"/> and
    /// <see cref="UnreadableAboveNano"/>, and raises <see cref="FloorNano"/> by itself, as a
    /// <see cref="SpanScanStop.Fault"/>: not <see cref="RetryAboveNano"/> — asking again changes nothing.
    /// A span scan calls <see cref="MetUnreadable"/> instead and holds no floor.
    ///
    /// <para>CALL IT ONLY FOR A PERMANENT FAULT. Because it sets both at once it is the wrong
    /// call for a segment the NEXT request will read perfectly well — a compaction handover or a
    /// data directory that blipped — and being the unconditional call for every abandoned segment
    /// is exactly how those came to be reported as data loss. Those get
    /// <see cref="StoppedAbove(long, SpanScanStop)"/> with <see cref="SpanScanStop.Fault"/>: they owe the
    /// caller a height and nothing more. See <see cref="TraceListPage.Unreadable"/> for the full split.</para>
    /// </summary>
    public void StoppedAboveUnreadable(long nano)
    {
        MetUnreadable(nano);
        if (nano != long.MinValue) Raise(nano, SpanScanStop.Fault);
    }

    /// <summary>
    /// A PERMANENT FAULT, WITH ITS HEIGHT AND WITHOUT A FLOOR (Д1): a segment that will not parse or is
    /// gone, met at <paramref name="aboveNano"/>. Sets <see cref="Unreadable"/> and raises
    /// <see cref="UnreadableAboveNano"/>; the scan goes on below it, and every page over that height and
    /// under it says so — none stands still on it.
    /// </summary>
    public void MetUnreadable(long aboveNano)
    {
        Unreadable = true;
        if (aboveNano == long.MinValue) return;
        if (UnreadableAboveNano is not { } above || aboveNano > above) UnreadableAboveNano = aboveNano;
    }

    /// <summary>The scan's counts, set once as it ends (<see cref="Examined"/>, <see cref="Selected"/>).</summary>
    internal void Counted(long examined, long selected)
    {
        Examined = examined;
        Selected = selected;
    }

    /// <summary>The scan hands over part of the instant at its floor (<see cref="InstantCut"/>).</summary>
    internal void CutInstant() => InstantCut = true;

    private void Raise(long nano, SpanScanStop cause)
    {
        if (nano <= FloorNano) return;
        FloorNano = nano;
        StoppedBy = cause;
    }

    /// <summary>
    /// THE FAULT WITHOUT A HEIGHT: this window overlaps a range the storage has already lost —
    /// a segment that vanished on some earlier request and was dropped from the snapshot then, so
    /// this scan cannot meet it, cannot fail on it, and would otherwise report a window it read
    /// out in full.
    ///
    /// <para>Deliberately does NOT move <see cref="FloorNano"/>, and that is the difference from
    /// <see cref="StoppedAboveUnreadable"/> rather than an oversight. A floor is an invitation to
    /// come back with a narrower window and get the rest; there is no rest. This scan abandoned
    /// nothing part-read — it opened every file that still exists — so no height names work left
    /// undone, and a floor here would page a stream down through empty bands to a "could not be
    /// advanced" ending whose advice (narrow the window) is advice about the wrong thing.</para>
    /// </summary>
    public void MetUnreadableRegion() => Unreadable = true;
}

/// <summary>Why a span scan stopped short of its window (<see cref="SpanScanFloor"/>).</summary>
public enum SpanScanStop : byte
{
    /// <summary>It did not: the window was read out.</summary>
    None,
    /// <summary>
    /// Its limit: it holds the newest <see cref="SpanScan.Limit"/> spans its filter selected — "the newest N" — and,
    /// when more of its oldest instant were selected than it keeps, part of that instant
    /// (<see cref="SpanScanFloor.InstantCut"/>).
    /// </summary>
    Limit,
    /// <summary>
    /// Its budget of spans the filter was asked about (<see cref="SpanScan.Budget"/>): every matching span above
    /// the floor — "the matching spans of the last X". Only a filter its hints do not express whole — an
    /// attribute, an <c>||</c> — reaches it before its limit.
    /// </summary>
    Budget,
    /// <summary>Its time (<see cref="SpanScan.Stop"/>): every matching span above the floor, as for <see cref="Budget"/>.</summary>
    Time,
    /// <summary>A segment that did not open right now: ask again (<see cref="SpanScanFloor.RetryAboveNano"/>).</summary>
    Fault,
}

/// <summary>
/// One span scan (<see cref="ITraceProvider.ScanSpansAsync"/>): the window, the filter that decides, and
/// how much the scan may do.
///
/// <para><b>THE FILTER DECIDES INSIDE THE SCAN</b> (Д1). A span is handed over only when
/// <see cref="Predicate"/> answers TRUE for it — unknown is no match — and only those count to
/// <see cref="Limit"/>. The search the scan replaces counted every span its hints let through, and a
/// filter its hints could not express — an OR, an attribute — spent its limit on spans it then threw
/// away: a page of the newest spans of any route, of which one in a hundred matched.</para>
/// </summary>
public sealed class SpanScan
{
    /// <summary>The budget a scan takes when it is given none: 100 000 spans the filter is asked about.</summary>
    public const int DefaultBudget = 100_000;

    /// <summary>The window's lower bound, a span's start in nanoseconds, INCLUSIVE.</summary>
    public required long FromNano { get; init; }

    /// <summary>The window's upper bound, a span's start in nanoseconds, INCLUSIVE.</summary>
    public required long ToNano { get; init; }

    /// <summary>The filter: a span is handed over only when it answers TRUE (<see cref="TraceQL.SpanPredicate.Evaluate"/>).</summary>
    public required TraceQL.SpanPredicate Predicate { get; init; }

    /// <summary>
    /// The most SELECTED spans handed over, the newest — at least 1. More when the oldest instant kept
    /// holds more: an instant is handed over whole, so the floor never splits one — up to as many again of
    /// it. Past those the instant is cut, and the cut said (<see cref="SpanScanFloor.InstantCut"/>): a scan
    /// holds at most twice its limit, however many spans start in one nanosecond.
    /// </summary>
    public required int Limit { get; init; }

    /// <summary>
    /// The most spans of the instant a scan stops at that it keeps beside its <paramref name="limit"/> before
    /// it cuts that instant (<see cref="SpanScanFloor.InstantCut"/>): the limit again. The one place the
    /// relation is said; <see cref="MostHandedOver"/> and the scan itself read it here.
    /// </summary>
    public static int TiesBeyond(int limit) => limit;

    /// <summary>
    /// The most spans a scan of <paramref name="limit"/> hands over: its limit, and the spans of the instant
    /// it stops at kept beside it (<see cref="TiesBeyond"/>). A caller that keeps something for every span
    /// handed over — a group per span — sizes for this, not for the limit.
    /// </summary>
    public static int MostHandedOver(int limit) => (int)Math.Min(int.MaxValue, (long)limit + TiesBeyond(limit));

    /// <summary>
    /// The most spans the scan asks its filter about (<see cref="SpanScanFloor.Examined"/>) before it stops —
    /// at least 1. A span the filter's hints turn away — another service, another status or HTTP status code,
    /// a duration out of its bounds, a child where only roots match — is not asked about and not counted, so
    /// under a filter its hints express whole the budget counts only what the filter selects, as the search
    /// before the scan counted it; what it bounds is the filter's own work on the rest — an attribute, an
    /// <c>||</c>. The instant the budget runs out in is read to its end all the same.
    /// </summary>
    public int Budget { get; init; } = DefaultBudget;

    /// <summary>
    /// A SOFT stop: cancelled, the scan stops where it is and answers what it read, with a floor
    /// (<see cref="SpanScanStop.Time"/>) — not an exception, as the <c>CancellationToken</c> of the call is.
    /// Cancelled before the scan starts, it answers nothing, its floor the top of the window.
    /// </summary>
    public CancellationToken Stop { get; init; }

    /// <summary>Whether the spans handed over carry their attributes; a caller that reads none passes false and none are copied.</summary>
    public bool WithAttributes { get; init; } = true;

    /// <summary>
    /// The attributes the caller looks at of the spans handed over, which may come without the others: null, any of
    /// them; <see cref="SpanAttributeKeys.None"/> for a caller that looks at none.
    /// </summary>
    public SpanAttributeKeys? AttributesRead { get; init; }

    /// <summary>
    /// The evaluator the scan asks: one the caller built for the filter, so that a query of many pages
    /// times all its matches against one <see cref="TraceQL.TraceQLMatchBudget"/>. Null — one of the scan's own.
    /// </summary>
    internal TraceQL.SpanPredicateEvaluator? Evaluator { get; init; }

    /// <summary>The nanosecond a window bound in milliseconds starts at — how every reader turns a <see cref="DateTimeOffset"/> into a scan's bound.</summary>
    public static long NanosOf(DateTimeOffset t) => t.ToUnixTimeMilliseconds() * 1_000_000L;
}

/// <summary>
/// What a caller of a span read bounds it by, beside its limit: a budget of spans its filter is asked
/// about (<see cref="SpanScan.Budget"/>) and a soft stop (<see cref="SpanScan.Stop"/>).
/// </summary>
/// <param name="Budget">The most spans the filter is asked about; 0 or less — the read's own default.</param>
/// <param name="Stop">Cancelled, the read stops and answers what it read (<see cref="SpanScanStop.Time"/>).</param>
public readonly record struct SpanScanLimits(int Budget, CancellationToken Stop);

/// <summary>Trace-volume result: totals + per-bucket sparklines.</summary>
public sealed class TraceVolume
{
    public int      TotalTraces    { get; init; }
    public int      ErrorTraces    { get; init; }
    public double[] TotalSparkline { get; init; } = [];
    public double[] ErrorSparkline { get; init; } = [];
}

/// <summary>
/// A necessary attribute condition extracted from a TraceQL AND-chain, used to
/// skip storage blocks via their attribute blooms. <see cref="LowerValue"/> is the
/// lowercased (<c>ToLowerInvariant</c>) string value for equality predicates, or null for
/// key-presence-only (any other operator still requires the key to exist on the span). The bloom
/// probe folds it further — see <c>SpanBloom</c>.
/// </summary>
public readonly record struct AttrHint(string Key, string? LowerValue);

/// <summary>
/// Provides access to stored trace/span data.
/// </summary>
public interface ITraceProvider : Ameto.Core.IQueryAvailability
{
    /// <summary>
    /// Returns all spans belonging to the given trace, ordered by StartTimeUnixNano.
    /// Returns empty if the trace is not found.
    /// </summary>
    IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default);

    /// <summary>
    /// The same, at most <paramref name="maxSpans"/> of them — the earliest — and in <paramref name="report"/> what
    /// the read could not give (Д5): spans past the limit, a file that would not open right now, one that is damaged
    /// or gone. The report is complete before the first span is handed over — so a caller that writes the trace out
    /// as it comes can say first that it is not the whole of it — and, for a trace of no spans, when the read ends.
    /// </summary>
    /// <param name="maxSpans">At least 1; <c>int.MaxValue</c> for no limit.</param>
    IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, TraceReadReport report, int maxSpans, CancellationToken ct = default) =>
        TraceReadsOverGetTrace.GetAsync(this, traceId, report, maxSpans, ct);

    /// <summary>
    /// The spans of many traces at once (Д5): of each trace of <paramref name="read"/>, the spans of its window the
    /// filter selects, each once — in no order, the traces' spans among each other — and in
    /// <paramref name="report"/>, once the enumeration ends, which of the traces were not read whole, and why.
    ///
    /// <para>For a caller that met traces by some of their spans and needs all of them — a page of TraceQL rows. The
    /// store finds the traces' blocks in its trace-id index and reads each block once, however many of the traces
    /// have spans in it. The spans are handed over as they are read and none is kept: what the read holds is an id
    /// for each, up to its limits.</para>
    /// </summary>
    IAsyncEnumerable<SpanRecord> ReadTracesAsync(TraceRead read, TraceReadReport report, CancellationToken ct = default) =>
        TraceReadsOverGetTrace.ReadAsync(this, read, report, ct);

    /// <summary>
    /// Returns spans whose start time falls within [from, to], optionally filtered
    /// by service name and/or span name substring. <paramref name="attrHints"/> are
    /// necessary attribute conditions — storage may use them to skip data that
    /// cannot match, and callers must still post-filter.
    /// </summary>
    /// <param name="scanFloor">
    /// Optional, and the ONLY way to learn that the scan stopped short of the window. The result
    /// is bounded at <paramref name="limit"/> spans and each tier keeps only its own newest
    /// <paramref name="limit"/>, so a caller paging backwards cannot read the returned spans as
    /// "everything down to the oldest of them" — see <see cref="SpanScanFloor"/>. An
    /// implementation that leaves it untouched is asserting it read the window out.
    /// </param>
    /// <param name="rootOnly">
    /// Only root spans — no parent id — are handed over, and only they count to
    /// <paramref name="limit"/>: a hint, as the others are, that storage may use to step over every
    /// other span before reading its name and service (TraceQL's <c>nestedSetParent &lt; 0</c>).
    /// </param>
    IAsyncEnumerable<SpanRecord> SearchSpansAsync(
        DateTimeOffset?  from             = null,
        DateTimeOffset?  to               = null,
        string?          serviceName      = null,
        string?          spanName         = null,
        SpanStatusCode?  status           = null,
        long?            minDurationNanos = null,
        long?            maxDurationNanos = null,
        short?           httpStatusCode   = null,
        int              limit            = 200,
        IReadOnlyList<AttrHint>? attrHints = null,
        bool             rootOnly         = false,
        SpanScanFloor?   scanFloor        = null,
        CancellationToken ct              = default);

    /// <summary>
    /// The newest spans of <c>[scan.FromNano, scan.ToNano]</c> that <see cref="SpanScan.Predicate"/>
    /// selects — at most <see cref="SpanScan.Limit"/>, but for the rest of the oldest instant kept, up to
    /// as many again — newest first, and in <paramref name="floor"/> where the scan stopped, why, and how
    /// many spans it asked the filter about. Every selected span above <see cref="SpanScanFloor.FloorNano"/>
    /// is handed over.
    ///
    /// <para>The store reads what the filter can select and no more: a service the filter rules out is
    /// not read, a sorted segment is read from its newest blocks down to where nothing older can make
    /// the cut. The default, for a provider with nothing better, asks <see cref="SearchSpansAsync"/> with
    /// the filter's hints and its limit, and the filter after — the search's own floors carried as they
    /// are.</para>
    /// </summary>
    /// <param name="ct">The caller's end — the host stopping, the client gone: an
    /// <see cref="OperationCanceledException"/>, not a floor. A soft stop is <see cref="SpanScan.Stop"/>.</param>
    IAsyncEnumerable<SpanRecord> ScanSpansAsync(SpanScan scan, SpanScanFloor floor, CancellationToken ct = default) =>
        TraceQL.SpanScanOverSearch.ScanAsync(this, scan, floor, ct);
}

/// <summary>
/// The trace store as a whole, for the Statistics page: counts from the segment catalogue and the
/// hot tier, with no file opened but to learn a size the catalogue did not record.
/// </summary>
public interface ITraceStoreStats
{
    /// <summary>The store's figures as of now; zeros and no bounds from a closed engine.</summary>
    TraceStoreStats GetStoreStats();
}

/// <summary>What <see cref="ITraceStoreStats.GetStoreStats"/> answers.</summary>
public sealed class TraceStoreStats
{
    /// <summary>Spans in the cold segments plus the hot tier's.</summary>
    public long  Spans           { get; init; }
    /// <summary>Spans not yet flushed — the hot tier and a flush in progress.</summary>
    public int   HotSpans        { get; init; }
    public int   Segments        { get; init; }
    /// <summary>The segment files' lengths on disk; sidecars and the WAL are not counted.</summary>
    public long  FileBytes       { get; init; }
    /// <summary>Distinct service names across the cold segments' headers.</summary>
    public IReadOnlyCollection<string> Services { get; init; } = [];
    public long? OldestStartNano { get; init; }
    public long? NewestStartNano { get; init; }
}
