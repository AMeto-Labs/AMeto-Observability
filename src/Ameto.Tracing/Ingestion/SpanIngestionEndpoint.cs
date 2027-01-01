using System.Globalization;
using Ameto.Columnar;
using Microsoft.Extensions.Logging;

namespace Ameto.Tracing.Ingestion;

/// <summary>
/// Entry point for span ingestion: the raw sink the OTLP parsers stream into, over HTTP and gRPC
/// (<see cref="ISpanSink"/>, TI#3), and the item door the tests use
/// (<see cref="ISpanIngester"/>) — both into the one raw ring.
///
/// <para><b>A FULL RING IS REPORTED ONCE A SECOND, NOT ONCE A REQUEST.</b> This used to write one
/// formatted warning per refused request into the server's own log storage — so under exactly the
/// overload that fills the ring, the server added a log event (and its formatting, and its ingest)
/// for every export it turned away: thousands a second, competing with the drainer for the same CPU.
/// Now a refusal is counted, and at most one warning per second carries the counts since the last
/// one. <see cref="RefusedSpans"/> and <see cref="RefusedRequests"/> keep the lifetime totals.</para>
///
/// <para><b>NO BATCH-LEVEL PRE-CHECK OF THE ROOM.</b> A batch used to be refused WHOLE when the ring was 90 %
/// full. That bought nothing: a batch admitted at 89 % enqueued until <c>TryEnqueue</c> failed anyway,
/// and a batch refused at 90 % dropped spans the ring had room for. The per-item result is the
/// decision now — the caller already reports <c>accepted</c> against the batch size. (While the store takes
/// nothing at all the ring refuses a batch from its first span on: <see cref="SpanRingBuffer.IsHeldUp"/>.)</para>
///
/// <para><b>A BATCH LANDS AS A PREFIX, WHICHEVER DOOR IT CAME THROUGH.</b> The item door stops at
/// the first span the ring refuses; the raw sink does the same by refusing every span of a batch
/// after its first refusal (the batch is the calling thread's, from its first span to
/// <see cref="EndBatch"/>), and counts the batch as one refused request at its end.</para>
/// </summary>
internal sealed partial class SpanIngestionEndpoint : ISpanIngester, ISpanSink
{
    private readonly SpanRingBuffer                 _ring;
    private readonly ILogger<SpanIngestionEndpoint> _logger;
    private readonly TimeProvider                   _time;

    // Since the last warning; swapped to zero by the thread that writes it.
    private long _pendingRequests;
    private long _pendingSpans;

    // Lifetime totals, for diagnostics.
    private long _refusedRequests;
    private long _refusedSpans;

    /// <summary>The timestamp (<see cref="TimeProvider.GetTimestamp"/>) before which no further warning is written.</summary>
    private long _nextWarningAt;

    /// <summary>
    /// The calling thread's raw batch into this endpoint: how many of its spans were refused, and
    /// whether the first of them was refused for room — the ring full, which a retry finds freer —
    /// rather than for being heavier than the whole ring, which no retry fits (#138). The prefix
    /// refused after it inherits the reason. And when the first of them came, with the latest start that is believed of any
    /// (<see cref="MostAheadNanos"/>); by how much the last of those was moved back whose sender's clock is ahead
    /// (<see cref="IsAhead"/>), how many there were, and the first of them for the log.
    /// </summary>
    private struct RawBatch
    {
        public SpanIngestionEndpoint? Owner;
        public long                   CameAt, LatestStart, MovedBy, FirstMovedBy;
        public string?                FirstMovedOf;
        public int                    Moved, Refused;
        public bool                   ForRoom;
    }

    [ThreadStatic] private static RawBatch t_batch;

    public SpanIngestionEndpoint(
        SpanRingBuffer ring,
        ILogger<SpanIngestionEndpoint> logger,
        TimeProvider? time = null)
    {
        _ring   = ring;
        _logger = logger;
        _time   = time ?? TimeProvider.System;
        _nextWarningAt     = long.MinValue;
        _nextPoolWarningAt = long.MinValue;
        _ring.Pools.Saturated += OnPoolSaturated;
    }

    /// <summary>Requests that could not be taken whole since the process started.</summary>
    public long RefusedRequests => Interlocked.Read(ref _refusedRequests);

    /// <summary>Spans refused since the process started.</summary>
    public long RefusedSpans => Interlocked.Read(ref _refusedSpans);

    /// <summary>Span-name strings the name pool did not take since the process started.</summary>
    public long UnpooledSpanNames => _ring.Pools.UnpooledNames;

    /// <summary>Service strings the service pool did not take — once per run of a block's spans.</summary>
    public long UnpooledServiceNames => _ring.Pools.UnpooledServices;

    /// <summary>How many times an intern pool has filled up, or turned away as many as would have filled it: the service pool at most once, the name pool at most once per tier.</summary>
    public long InternPoolSaturations => _ring.Pools.Saturations;

    // ── AN INTERN POOL THAT TURNS NAMES AWAY IS SAID OUT LOUD (review F4) ───────
    //
    // A pool drops nothing — a span whose name it does not take keeps its own string — but each such span
    // (or each block, for services) costs a string the tier used to share, and the pool never says
    // so: a service.name per pod or a route with an id in it did it silently. Said once what the pool took
    // and what it turned away would have filled it (SpanStringPools.Saturated): it turns a new name away
    // from its half on (#138), so it need not be full. At most one warning a minute, the 6c614c5 rate
    // limit: the service pool comes to it once for the life of the process, the name pool at most once per
    // tier, which under a high-cardinality burst is every flush.

    /// <summary>The shortest gap between two pool warnings.</summary>
    internal static readonly TimeSpan PoolWarningInterval = TimeSpan.FromMinutes(1);

    private long _nextPoolWarningAt;
    private long _poolSaturationsSinceWarning;

    private void OnPoolSaturated(SpanPoolKind kind, int cap)
    {
        Interlocked.Increment(ref _poolSaturationsSinceWarning);
        long now  = _time.GetTimestamp();
        long next = Volatile.Read(ref _nextPoolWarningAt);
        if (now < next) return;
        long step = (long)(PoolWarningInterval.TotalSeconds * _time.TimestampFrequency);
        if (Interlocked.CompareExchange(ref _nextPoolWarningAt, now + step, next) != next) return;

        long since = Interlocked.Exchange(ref _poolSaturationsSinceWarning, 0);
        LogPoolSaturated(_logger, kind == SpanPoolKind.Services ? "service-name" : "span-name", cap, since,
                         _ring.Pools.UnpooledNames, _ring.Pools.UnpooledServices);
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The trace {Pool} intern pool turns new values away: those it took and those it turned away come to its {Cap} places "
                + "({Saturations} pool(s) since the last warning). Spans with a value it does not take keep their own strings — "
                + "nothing is dropped, but the hot tier holds more. "
                + "Unpooled so far: {UnpooledNames} span name(s), {UnpooledServices} service string(s). "
                + "A service.name per pod, or a span name carrying an id instead of a route template, does this")]
    private static partial void LogPoolSaturated(ILogger logger, string pool, int cap, long saturations,
                                                 long unpooledNames, long unpooledServices);

    /// <inheritdoc/>
    public bool TryIngest(ReadOnlySpan<SpanIngestItem> spans, out int accepted)
    {
        accepted = 0;
        try
        {
            foreach (var span in spans)
            {
                if (!_ring.TryEnqueue(span)) break;
                accepted++;
            }
        }
        finally { _ring.EndBatch(); }

        if (accepted == spans.Length) return true;
        NoteRefusal(spans.Length - accepted);
        return false;
    }

    /// <inheritdoc/>
    public int InternService(ReadOnlySpan<byte> serviceUtf8) =>
        _ring.Pools.ServiceIndex(serviceUtf8);

    /// <inheritdoc/>
    public bool TryIngestRaw(
        TraceId traceId, SpanId spanId, SpanId parentSpanId,
        long startTimeUnixNano, long durationNanos,
        ReadOnlySpan<byte> nameUtf8, int serviceIdx, ReadOnlySpan<byte> serviceUtf8,
        SpanKind kind, SpanStatusCode status, short httpStatusCode,
        ReadOnlySpan<byte> msgpackAttributes, int resourceBytes, ReadOnlySpan<byte> more)
    {
        ref var batch = ref t_batch;
        if (batch.Owner != this) batch = NewBatch();

        // A PREFIX: once one span of the batch was refused, the rest are too.
        if (batch.Refused > 0) { batch.Refused++; return false; }

        bool moved = (startTimeUnixNano > batch.LatestStart || batch.MovedBy != 0) && IsAhead(ref batch, startTimeUnixNano, durationNanos, serviceUtf8);
        if (moved)
        {
            msgpackAttributes  = WithSentStart(msgpackAttributes, startTimeUnixNano);
            startTimeUnixNano -= batch.MovedBy;
        }

        var fields = new SpanHeader
        {
            TraceId            = traceId,
            SpanId             = spanId,
            ParentSpanId       = parentSpanId,
            StartTimeUnixNano  = startTimeUnixNano,
            DurationNanos      = durationNanos,
            Kind               = kind,
            Status             = status,
            HttpStatusCode     = httpStatusCode,
            ResourceByteLength = SpanHeader.ResourceLength(resourceBytes),
        };
        if (_ring.TryEnqueueRaw(in fields, nameUtf8, serviceIdx, serviceUtf8, msgpackAttributes, more))
        {
            if (moved) batch.Moved++;
            return true;
        }

        batch.Refused = 1;
        batch.ForRoom = _ring.LastRefusalWasForRoom;
        return false;
    }

    /// <inheritdoc/>
    public bool RefusedForRoom
    {
        get
        {
            ref var batch = ref t_batch;
            return batch.Owner != this || batch.Refused == 0 || batch.ForRoom;
        }
    }

    /// <inheritdoc/>
    public void EndBatch()
    {
        _ring.EndBatch();

        ref var batch = ref t_batch;
        if (batch.Owner != this) return;
        var ended = batch;
        batch = default;
        if (ended.Refused > 0) NoteRefusal(ended.Refused);
        if (ended.MovedBy == 0) return;
        t_withSentStart?.Clear(most: 64 * 1024);          // one span may have had megabytes of attributes
        if (ended.Moved > 0) NoteAhead(ended.Moved, ended.FirstMovedOf!, ended.FirstMovedBy);
    }

    // ── A SPAN FROM THE FUTURE IS STORED UNDER THE TIME IT WAS ──────────────────
    //
    // A sender whose clock is ahead, or that gives its local time for UTC, sends spans that start tomorrow, or in years. No
    // window that ends now has them, so to whoever looks they are not there; and the file such a span lies in reaches from its
    // neighbours to it, and is looked into for every window in between. So one that starts more than an hour after it came is
    // moved back by as much as that clock is ahead. What it said is in an attribute of its own; its duration stays, and so do the
    // times of its events, which are kept from the start on.
    //
    // BY HOW MUCH THAT IS SAYS ITS END: a span is sent once it has ended, so the clock is ahead by what lies between the time it
    // came and its end, and by as long as it was on its way. How long that was nobody says, and the clock of this server may be a
    // little off too. So a clock is taken to be ahead by whole steps of five minutes. Time zones are whole quarters of an hour
    // apart: a local time sent for UTC comes out as the true one, unless the span was on its way for four minutes, or the clocks
    // differ by one. And of any other clock the spans are moved by as much in every request and of every service, but where two
    // of them happen to fall on either side of a step: a trace keeps its shape. With each of them at the time it came, all spans
    // of a trace would begin at once.

    /// <summary>How long after it came a span may say it starts, and is believed: clocks are a little off.</summary>
    internal const long MostAheadNanos = 3600L * 1_000_000_000;

    private const long MinuteNanos = MostAheadNanos / 60;

    /// <summary>A clock is taken to be ahead by a whole number of these, and by no more than a minute besides, as clocks are a little off.</summary>
    private const long StepNanos = 5 * MinuteNanos;

    /// <summary>One that says it took longer than a day is measured by its start: who is wrong about the one may be so about the other.</summary>
    internal const long LongestNanos = 24 * MostAheadNanos;

    /// <summary>
    /// The month this was written in, in seconds since 1970: 2026-12-01. A clock that says it is earlier has not been set yet, as
    /// on a machine that has just started and has none that runs without power. Nothing is measured by it: every span
    /// would be from the future, and stored so long ago that its term is over.
    /// </summary>
    internal const long WrittenAt = 1_796_083_200;

    /// <summary>The attribute that has the start a span was sent with, in UTC, when it is stored under another.</summary>
    internal static ReadOnlySpan<byte> SentStart => "ameto.start_clamped"u8;

    /// <summary>The attributes of the calling thread's last such span; what it takes is given back with the request's end when one was large.</summary>
    [ThreadStatic] private static PooledBytes? t_withSentStart;

    /// <summary>Test hook: how many bytes the calling thread keeps for them.</summary>
    internal static int KeptForSentStartsForTest => t_withSentStart?.Capacity ?? 0;

    /// <summary>The shortest gap between two warnings about them.</summary>
    internal static readonly TimeSpan AheadWarningInterval = TimeSpan.FromMinutes(1);

    private long _nextAheadWarningAt = long.MinValue;
    private long _aheadSinceWarning;

    private RawBatch NewBatch()
    {
        long now = (_time.GetUtcNow() - DateTimeOffset.UnixEpoch).Ticks * TimeSpan.NanosecondsPerTick;
        return new RawBatch { Owner = this, CameAt = now, LatestStart = now < WrittenAt * 1_000_000_000 ? long.MaxValue : now + MostAheadNanos };
    }

    /// <summary>
    /// Whether a span is of a sender whose clock is ahead. <see cref="RawBatch.MovedBy"/> says by how much it is to be moved back then.
    /// Where the one before it was moved, a span is of the same clock if it would end where one that has just been sent does: in the
    /// last ten minutes, or, the clocks being a little off, in the next one. That holds whenever it began, for the span of a long
    /// job may have begun before all others. Any other span is ahead by its start alone, and its own end says by how much. A clock that
    /// is ahead by an hour is one that is believed, and stays so where it is a little off: the spans of such a sender would be
    /// moved or not as it happens, each by itself.
    /// </summary>
    private static bool IsAhead(ref RawBatch batch, long startTimeUnixNano, long durationNanos, ReadOnlySpan<byte> serviceUtf8)
    {
        // A start before 1970 is none, and would come out far ahead for being out of the range of a long.
        long end = Math.Max(startTimeUnixNano, 0) - batch.CameAt + (durationNanos is > 0 and <= LongestNanos ? durationNanos : 0);
        if (batch.MovedBy != 0 && end - batch.MovedBy is >= -10 * MinuteNanos and <= MinuteNanos) return true;
        if (startTimeUnixNano <= batch.LatestStart) return false;

        long ahead = (end - MinuteNanos + StepNanos - 1) / StepNanos * StepNanos;
        if (ahead <= MostAheadNanos) return false;

        batch.MovedBy = ahead;
        if (batch.FirstMovedOf is null)
        {
            batch.FirstMovedOf = System.Text.Encoding.UTF8.GetString(serviceUtf8[..Math.Min(serviceUtf8.Length, 200)]);    // for the log
            batch.FirstMovedBy = ahead;
        }
        return true;
    }

    /// <summary>A span's attributes and one more behind them: the start it was sent with. Good until the thread's next span of this kind.</summary>
    private static ReadOnlySpan<byte> WithSentStart(ReadOnlySpan<byte> attributes, long startTimeUnixNano)
    {
        int at = 0, count = 0;
        // Not a map: no parser of ours writes such a thing, and what is stored of it is what came.
        if (!attributes.IsEmpty && !MsgPackCanon.TryReadMapHeader(attributes, ref at, out count)) return attributes;

        var with = t_withSentStart ??= new PooledBytes();
        with.Clear();
        MsgPackCanon.WriteMapHeader(with, count + 1);
        with.Write(attributes[at..]);
        MsgPackCanon.WriteString(with, SentStart);

        Span<byte> text = stackalloc byte[30];                             // 2027-01-31T23:59:59.123456789Z
        var start = DateTime.UnixEpoch.AddTicks(startTimeUnixNano / TimeSpan.NanosecondsPerTick);
        start.TryFormat(text, out int length, "yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture);
        long rest = startTimeUnixNano % TimeSpan.NanosecondsPerTick;
        text[length++] = (byte)('0' + rest / 10);
        text[length++] = (byte)('0' + rest % 10);
        text[length++] = (byte)'Z';
        MsgPackCanon.WriteString(with, text[..length]);
        return with.Written;
    }

    private void NoteAhead(int spans, string service, long ahead)
    {
        Interlocked.Add(ref _aheadSinceWarning, spans);
        long now  = _time.GetTimestamp();
        long next = Volatile.Read(ref _nextAheadWarningAt);
        if (now < next) return;
        long step = (long)(AheadWarningInterval.TotalSeconds * _time.TimestampFrequency);
        if (Interlocked.CompareExchange(ref _nextAheadWarningAt, now + step, next) != next) return;

        LogAhead(_logger, Interlocked.Exchange(ref _aheadSinceWarning, 0), service, new TimeSpan(ahead / TimeSpan.NanosecondsPerTick));
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{Spans} span(s) since the last such warning came with a time more than an hour ahead, those of {Service} by {Ahead}: the "
                + "clock of their sender is ahead, or it sends its local time for UTC, or the clock of this server is behind. They are stored "
                + "as much earlier, and the start they say is in their attribute ameto.start_clamped")]
    private static partial void LogAhead(ILogger logger, long spans, string service, TimeSpan ahead);

    private void NoteRefusal(int refused)
    {
        Interlocked.Increment(ref _refusedRequests);
        Interlocked.Add(ref _refusedSpans, refused);
        Interlocked.Increment(ref _pendingRequests);
        Interlocked.Add(ref _pendingSpans, refused);

        // One thread per second wins the exchange and writes the warning; every other refusal in
        // that second is two interlocked adds and a compare.
        long now  = _time.GetTimestamp();
        long next = Volatile.Read(ref _nextWarningAt);
        if (now < next) return;
        if (Interlocked.CompareExchange(ref _nextWarningAt, now + _time.TimestampFrequency, next) != next) return;

        long requests = Interlocked.Exchange(ref _pendingRequests, 0);
        long spans    = Interlocked.Exchange(ref _pendingSpans, 0);
        LogRingFull(_logger, spans, requests);
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Refused {RefusedSpans} span(s) from {RefusedRequests} request(s) since the last warning: the span ring is full because the drainer is behind, or the trace store is refusing writes (see the SpanDrainer errors)")]
    private static partial void LogRingFull(ILogger logger, long refusedSpans, long refusedRequests);
}
