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
    /// <param name="msgpackAttributes">One map: the pairs of the span's resource first, then its own.</param>
    /// <param name="resourceBytes">How many bytes the pairs of the resource take, which all spans of its block have alike: they are kept once.</param>
    /// <param name="more">Its status text, its events and its links (<see cref="SpanMore"/>). Empty for a span without, as most are.</param>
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
        ReadOnlySpan<byte> msgpackAttributes,
        int                resourceBytes,
        ReadOnlySpan<byte> more);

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
/// <para>The shape the item
/// APIs take — <see cref="ISpanIngester"/> and the parsers' list-returning <c>Parse</c> overloads,
/// which the tests use. It never reaches the ring: an item is turned into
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

    /// <summary>How many of its bytes behind the head of the map are the pairs of the span's resource; 0 when that is not known.</summary>
    public int            ResourceBytes       { get; init; }

    /// <summary>The span's status text, its events and its links (<see cref="SpanMore"/>). Empty when it has none.</summary>
    public byte[]         MoreBytes           { get; init; } = [];

    /// <summary>Promoted HTTP response status code (0 = absent). Extracted before msgpack serialisation.</summary>
    public short          HttpStatusCode      { get; init; }
}

/// <summary>Says which service called which in a window of time.</summary>
public interface IServiceGraphProvider : Ameto.Core.IQueryAvailability
{
    /// <summary>
    /// A call is a span whose parent is a span of another service. It is in the graph when IT started in
    /// <c>[from, to]</c>, whenever its parent did. The nodes are the services that call or are called, each
    /// with the figures of its own spans that started in the window.
    /// </summary>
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
/// The figures of each service in a window of time: how many spans, how many failed, how long they took.
/// </summary>
public interface ITraceStatsProvider : Ameto.Core.IQueryAvailability
{
    /// <summary>
    /// The services of <see cref="GetWindowStatsAsync"/>, one entry each, without what it says about them:
    /// a caller that has to know what they vouch for asks <see cref="GetWindowStatsAsync"/>.
    /// </summary>
    Task<IReadOnlyList<Ameto.Tracing.Storage.ServiceSegmentStats>> GetAggregateStatsAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);

    /// <summary>
    /// Per-service totals of the spans that STARTED in <c>[from, to]</c> (inclusive, millisecond
    /// precision as given), and what the read could not vouch for: spans counted that may have
    /// started outside the window, and parts of the window it could not read. See
    /// <see cref="TraceStatsRead"/>.
    ///
    /// <para>The default is for a provider that only has totals of some wider time: everything it
    /// counted is said to be possibly outside, and the window covered is unbounded — an answer
    /// that is never exact, and never claims to be. The store places every span by its own start.</para>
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
/// or earlier when the provider cannot place a span by its own.</param>
/// <param name="CoveredToNano">The latest a counted span may have started — the window's end or later.</param>
/// <param name="OutsideAtMost">How many of the counted spans may have started outside the window: 0
/// when every span was placed by its own start, as the store places them. An upper bound, not a count —
/// most of them are usually inside.</param>
/// <param name="Unreadable">Part of the window could not be read: a file that is damaged, gone, of a later
/// version or held shut by another program; or the files are not found yet after a start. Spans there are
/// missing from the counts, not estimated.</param>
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
    /// Totals of some wider time, vouched for as nothing more: every span possibly outside, the window
    /// unbounded, duration sums unknown. The answer of a provider that cannot cut them at the window.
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

/// <summary>Whole traces: a list of them, and how many there were at what time.</summary>
public interface ITraceSummaryProvider : Ameto.Core.IQueryAvailability
{
    /// <summary>
    /// The newest traces of the window that have what is asked for, newest first: at most
    /// <paramref name="limit"/> of them. A trace has the time of its root, or of its earliest span
    /// when it has no root, and every row is of the WHOLE trace, wherever its other spans are.
    ///
    /// <para>The page also says how far down it speaks — see <see cref="TraceListPage.Capped"/>. A
    /// caller paging backwards through a window cannot infer that from the row count: twelve rows
    /// can mean "twelve matched in the whole window" or "twelve matched as far as I got", and those
    /// two answers end a stream very differently.</para>
    /// </summary>
    /// <param name="httpStatus">Of the root.</param>
    /// <param name="soon">
    /// Cancelled, the read stops where it is and answers what it has settled, with a floor — for a caller
    /// that would rather ask again than wait for a window in which hardly a trace matches. The floor is a
    /// millisecond at least below <paramref name="to"/>: asked again from there, by the millisecond as the
    /// window is, the read always gets further.
    /// </param>
    Task<TraceListPage> GetTraceListAsync(
        DateTimeOffset   from,
        DateTimeOffset   to,
        string?          serviceName,
        string?          spanName,
        SpanStatusCode?  status,
        long?            minDurationNanos,
        long?            maxDurationNanos,
        int              limit,
        HttpStatusRange?  httpStatus = null,
        CancellationToken soon       = default,
        CancellationToken ct         = default);

    /// <summary>
    /// How many traces of the window have what is asked for: as many as <see cref="GetTraceListAsync"/> has rows when it is
    /// read to its end, found by the same walk, so that the two cannot say different things. A trace with parts that lie more
    /// than a day apart may have several rows, and is one trace. That a trace is there is known before what it is, so one whose
    /// row is damaged may be counted all the same.
    /// </summary>
    /// <param name="soon">
    /// Cancelled, the read stops where it is and answers what it has counted, and that there may be more
    /// (<see cref="TraceCount.Stopped"/>).
    /// </param>
    Task<TraceCount> CountTracesAsync(
        TraceListFilter filter, DateTimeOffset from, DateTimeOffset to, CancellationToken soon = default, CancellationToken ct = default);

    /// <summary>How many traces there were in <c>[from, to]</c> and how many of them failed, in all and by <paramref name="buckets"/> equal parts of it.</summary>
    Task<TraceVolume> GetTraceVolumeAsync(
        DateTimeOffset from, DateTimeOffset to, int buckets, CancellationToken ct = default);
}

/// <summary>
/// How many traces a window has, and whether all of it was read: <paramref name="Traces"/> is what was found in the rest when
/// it was not.
/// </summary>
/// <param name="Traces">Each trace once.</param>
/// <param name="Stopped">The read was told to stop before it came to the start of the window.</param>
/// <param name="AskAgain">Some of it could not be read right now: another read may have it.</param>
/// <param name="Unreadable">Some of it is lost, and no later read will have it: as <see cref="TraceListPage.Unreadable"/>.</param>
public readonly record struct TraceCount(long Traces, bool Stopped = false, bool AskAgain = false, bool Unreadable = false)
{
    public bool IsWhole => !Stopped && !AskAgain && !Unreadable;
}

/// <summary>
/// One page of the trace list, plus the bit its caller cannot work out for itself.
/// </summary>
/// <param name="Rows">Newest-first, at most the requested limit.</param>
/// <param name="Capped">
/// True when the read stopped short of its window: more traces matched than the limit allowed
/// through, its time was up, or it met data that it could not read RIGHT NOW. False is the strong
/// statement: every trace in <c>[from, to]</c> that can be read was examined and these are all the
/// ones that matched.
///
/// <para>Read that qualifier with <see cref="Unreadable"/> beside it, because the two CAN both be
/// set and the interesting case is when only the second is. A page over a damaged file read all
/// there is to read, so it is not capped by anything: there is no height a narrower page could
/// settle that this one did not. It is still missing rows, permanently, and <see cref="Unreadable"/>
/// is the field that says so. Capped means "ask me again, lower down"; Unreadable means "there is
/// nothing left to ask".</para>
/// </param>
/// <param name="ScanFloorNano">
/// THE HEIGHT ABOVE WHICH THIS PAGE SETTLED ITS WINDOW, as an EXCLUSIVE lower bound: every trace
/// in <c>(ScanFloorNano, to]</c> was examined AND every one of them that matched is in
/// <see cref="Rows"/>. Below it, this page claims nothing at all. <c>long.MinValue</c> means the
/// settled band is the whole of <c>[from, to]</c> — which is exactly when <see cref="Capped"/>
/// is false.
///
/// <para>WHERE IT LIES. Of a page that stopped at its limit, at the last row, which may have others at
/// the same instant; of one whose time was up, below its last row, by as much as it had read and found
/// nothing in; and right above the height of data that could not be read right now, for a row that starts
/// there may be half of its trace. That may lie ABOVE rows that are in the page: the read goes on below it.</para>
///
/// <para>FOR A PAGER: everything above it was settled, so to go on from it skips nothing — and to go on
/// from the oldest row when that lies lower loses the band between them, which no later page examines:
/// a stream that does so has to say that it is not complete.</para>
/// </param>
/// <param name="StopFloorNano">
/// Where the read itself ended, at its limit or when its time was up; <c>long.MinValue</c> when it has been
/// all the way down. It is <see cref="ScanFloorNano"/> of a page that could read all it came to, and lies
/// below that when data higher up could not be read right now.
///
/// <para>FOR A PAGER whose own height is that of such data, so that <see cref="ScanFloorNano"/> gets it no
/// further: it goes on from here, and says that something is missing.</para>
/// </param>
/// <param name="Unreadable">
/// True when spans of this window are missing AND NO LATER READ WILL HAVE THEM: a file that is damaged,
/// gone, or of a later version. What merely did not open right now is <see cref="ScanFloorNano"/>'s to say
/// and not this one's: a server with nothing wrong with it would otherwise be called damaged for a
/// moment's trouble with its disk.
///
/// <para>It is a bit for the whole window, not a height, for one thing a consumer may never decide: that
/// a later page has made the fault good.</para>
///
/// <para>THE MEMORY IS THE STORE'S, NOT THE REQUEST'S. A fault that only the request that met it speaks of is
/// gone with the next click on "refresh", and half a list is then labelled complete. The store keeps the
/// times of what it cannot read, and every window that overlaps one has this bit — also with
/// <see cref="Capped"/> false.</para>
/// </param>
public readonly record struct TraceListPage(
    IReadOnlyList<Ameto.Tracing.Storage.TraceSummary> Rows,
    bool Capped,
    long ScanFloorNano,
    long StopFloorNano,
    bool Unreadable = false);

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
    /// The higher of <see cref="StopFloorNano"/> and <see cref="RetryAboveNano"/>.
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
    /// one that is gone, a range startup could not load. It holds no floor: there is nothing below it
    /// a later read would make good, and a pager that stopped at it would stand still. Null when the
    /// window has no such place.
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
    /// is one the hints turned away, nor any of a page whose index rules it out: the filter was not asked about
    /// them. Each copy of a span met twice is counted.
    /// </summary>
    public long Examined { get; private set; }

    /// <summary>
    /// The selected spans HANDED OVER — answered TRUE by the filter, above <see cref="StopFloorNano"/> (and, cut,
    /// of the instant at it: <see cref="InstantCut"/>), each once: the N of "the newest N". A selected span the
    /// limit turned away, or one below the floor the scan met on its way, is not counted.
    /// </summary>
    public long Selected { get; private set; }

    /// <summary>
    /// Of the spans asked about (<see cref="Examined"/>), those above <see cref="StopFloorNano"/>: how far down its window
    /// the scan has come. A store that asks about a page of a file as a whole asks about what the page has below the floor
    /// as well, and the scan that goes on from there asks about it again. So who reads a window by many scans bounds by this
    /// how deep it looks, and by <see cref="Examined"/> its work. Told by the share of the selected spans that were handed
    /// over: exact for a filter that selects all it is asked about, else about right.
    /// </summary>
    public long Passed { get; private set; }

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
        if (nano <= FloorNano) return;
        FloorNano = nano;
        StoppedBy = cause;
    }

    /// <summary>
    /// A PERMANENT FAULT, WITH ITS HEIGHT AND WITHOUT A FLOOR (Д1): a segment that will not parse or is
    /// gone, met at <paramref name="aboveNano"/>. Sets <see cref="Unreadable"/> and raises
    /// <see cref="UnreadableAboveNano"/>; the scan goes on below it, and every page over that height and
    /// under it says so — none stands still on it. For what the NEXT request may read perfectly well it is
    /// the wrong call: that owes the caller a floor (<see cref="StoppedAbove(long, SpanScanStop)"/> with
    /// <see cref="SpanScanStop.Fault"/>), and is no loss. See <see cref="TraceListPage.Unreadable"/>.
    /// </summary>
    public void MetUnreadable(long aboveNano)
    {
        Unreadable = true;
        if (UnreadableAboveNano is not { } above || aboveNano > above) UnreadableAboveNano = aboveNano;
    }

    /// <summary>The scan's counts, set once as it ends (<see cref="Examined"/>, <see cref="Selected"/>, <see cref="Passed"/>).</summary>
    internal void Counted(long examined, long selected, long passed)
    {
        Examined = examined;
        Selected = selected;
        Passed   = passed;
    }

    /// <summary>The counts of a scan that asked about nothing below its floor.</summary>
    internal void Counted(long examined, long selected) => Counted(examined, selected, examined);

    /// <summary>The scan hands over part of the instant at its floor (<see cref="InstantCut"/>).</summary>
    internal void CutInstant() => InstantCut = true;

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
    /// <c>||</c>. A page of a file is asked about whole, so the scan may ask about the rest of one more than
    /// its budget.
    /// </summary>
    public int Budget { get; init; } = DefaultBudget;

    /// <summary>
    /// A SOFT stop: cancelled, the scan stops where it is and answers what it read, with a floor
    /// (<see cref="SpanScanStop.Time"/>) — not an exception, as the <c>CancellationToken</c> of the call is.
    /// Cancelled before the scan starts, it answers nothing, its floor the top of the window.
    /// </summary>
    public CancellationToken Stop { get; init; }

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

    /// <summary>
    /// The order spans are handed over in: the newest first, and those of one instant by their ids, the greater first — one
    /// order wherever they lie, in memory or in files, and whatever lies between them.
    /// </summary>
    internal static int NewestFirst(SpanRecord a, SpanRecord b) =>
        a.StartTimeUnixNano != b.StartTimeUnixNano ? b.StartTimeUnixNano.CompareTo(a.StartTimeUnixNano)
        : a.SpanId.RawValue != b.SpanId.RawValue   ? b.SpanId.RawValue.CompareTo(a.SpanId.RawValue)
        : b.TraceId.CompareTo(a.TraceId);

    /// <summary>
    /// The nanosecond a window bound in milliseconds starts at — how every reader turns a <see cref="DateTimeOffset"/> into a
    /// scan's bound. Held at the ends of <c>long</c> past them (before 1677 and after 2262), where the product
    /// would wrap to the other side of 1970.
    /// </summary>
    public static long NanosOf(DateTimeOffset t) => t.ToUnixTimeMilliseconds() switch
    {
        > long.MaxValue / 1_000_000 => long.MaxValue,
        < long.MinValue / 1_000_000 => long.MinValue,
        var ms                      => ms * 1_000_000,
    };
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
/// A necessary attribute condition extracted from a TraceQL AND-chain, for a provider that can
/// skip data by it. <see cref="LowerValue"/> is the
/// lowercased (<c>ToLowerInvariant</c>) string value for equality predicates, or null for
/// key-presence-only (any other operator still requires the key to exist on the span).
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
    /// The same, each span with a brief of what it has besides its attributes: for who shows the trace span by span. Every other read of a whole trace
    /// comes without, for nobody would look at it there.
    /// </summary>
    IAsyncEnumerable<SpanRecord> GetTraceWithBriefsAsync(TraceId traceId, TraceReadReport report, int maxSpans, CancellationToken ct = default) =>
        GetTraceAsync(traceId, report, maxSpans, ct);

    /// <summary>
    /// ONE SPAN WITH ALL IT HAS. A read of a whole trace has no more than a brief of what its spans have besides their attributes: the
    /// texts, the events and the links of thousands of spans at once are more than anybody looks at.
    /// </summary>
    /// <returns>
    /// Null when the trace has no such span — or when it was not found; then <paramref name="report"/> says what could not be read. An
    /// empty id finds nothing: the spans that came without one are not told apart.
    /// </returns>
    Task<SpanRecord?> GetSpanAsync(TraceId traceId, SpanId spanId, TraceReadReport report, CancellationToken ct = default) =>
        TraceReadsOverGetTrace.GetSpanAsync(this, traceId, spanId, report, ct);

    /// <summary>
    /// The spans of many traces at once (Д5): of each trace of <paramref name="read"/>, the spans of its window the
    /// filter selects, each once — in no order, the traces' spans among each other — and in
    /// <paramref name="report"/>, once the enumeration ends, which of the traces were not read whole, and why.
    ///
    /// <para>For a caller that met traces by some of their spans and needs all of them — a page of TraceQL rows. The
    /// store finds the traces' pages in the directories of its files and reads each page once, however many of the
    /// traces have spans in it. The spans are handed over as they are read, no more than a page of them at a time, and none is kept: what
    /// the read holds is an id for each, up to its limits.</para>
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
    /// Optional, and the ONLY way to learn that the scan stopped short of the window: the result
    /// is bounded at <paramref name="limit"/> spans, and at the oldest instant of them there may be
    /// more — see <see cref="SpanScanFloor"/>. An implementation that leaves it untouched is
    /// asserting it read the window out.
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
    /// as many again — newest first, those of one instant by their ids, and in <paramref name="floor"/>
    /// where the scan stopped, why, and how many spans it asked the filter about. Every selected span above
    /// <see cref="SpanScanFloor.FloorNano"/> is handed over.
    ///
    /// <para>The store reads what the filter can select and no more: a page that by its index has no span
    /// for the filter is not read, and the newest pages are read first, down to where nothing older can make
    /// the cut. The default, for a provider with nothing better, asks <see cref="SearchSpansAsync"/> with
    /// the filter's hints and its limit, and the filter after — the search's own floors carried as they
    /// are.</para>
    /// </summary>
    /// <param name="ct">The caller's end — the host stopping, the client gone: an
    /// <see cref="OperationCanceledException"/>, not a floor. A soft stop is <see cref="SpanScan.Stop"/>.</param>
    IAsyncEnumerable<SpanRecord> ScanSpansAsync(SpanScan scan, SpanScanFloor floor, CancellationToken ct = default) =>
        TraceQL.SpanScanOverSearch.ScanAsync(this, scan, floor, ct);
}

/// <summary>The trace store as a whole, for the Statistics page: counts of the segment files and of the hot tier.</summary>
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
    /// <summary>The segment files' lengths on disk; the WAL and files of an earlier version are not counted.</summary>
    public long  FileBytes       { get; init; }
    /// <summary>The names of the services whose spans the cold segments have.</summary>
    public IReadOnlyCollection<string> Services { get; init; } = [];
    public long? OldestStartNano { get; init; }
    public long? NewestStartNano { get; init; }
}
