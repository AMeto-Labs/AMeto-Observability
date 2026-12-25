using Ameto.Core;

namespace Ameto.Storage;

/// <summary>
/// One event, as the segment writer and the index build see it: everything that ends up in a
/// .seg row, and nothing else.
///
/// <para>A <c>readonly ref struct</c> rather than a class or an interface because
/// <see cref="Properties"/> points STRAIGHT AT the producer's buffer — the hot tier's native
/// arena on the flush path, a decompressed block on the merge path. Materialising a per-event
/// object instead would put the merge back where it started: <c>ReadAllRaw</c> allocated one
/// <c>byte[]</c> per event's properties, which is most of what made a whole-batch merge cost
/// ~3× the batch. The stack-only guarantee is what makes "no copy" safe to promise.</para>
///
/// <para>LIFETIME: valid only until the next <see cref="ISegmentEventSource.TryReadNext"/> on the
/// source that produced it. Consume it — copy the payload, index it — before pulling again.</para>
/// </summary>
public readonly ref struct SegmentEventRef
{
    public readonly ulong              Id;
    public readonly long               TimestampUtcTicks;
    public readonly LogLevel           Level;
    public readonly ulong              TraceIdHi;
    public readonly ulong              TraceIdLo;
    public readonly ulong              SpanId;
    /// <summary>Never null; <see cref="string.Empty"/> when the event carries no template.</summary>
    public readonly string             MessageTemplate;
    public readonly string?            ServiceName;
    /// <summary>
    /// The exception exactly as it sits in the source — the hot tier's arena on the flush path,
    /// the column of a source file on the merge path — and empty when there is none. There is no
    /// decoded form: every producer holds the bytes the client sent (see
    /// <see cref="LogEvent.RawException"/>).
    ///
    /// <para>This is what makes the exception column zero-copy through a flush and a merge, like
    /// every other column. Decoding it into an object graph and re-serialising it per row cost
    /// 6843 B/event against 182 B for the same merge without exceptions — 37×, and it lands
    /// squarely on the compaction path, because level-split flush means an Error segment is 100 %
    /// exceptions and compaction is what gathers them.</para>
    /// </summary>
    public readonly ReadOnlySpan<byte> ExceptionPayload;
    /// <summary>Raw msgpack property map — empty when the event has no properties.</summary>
    public readonly ReadOnlySpan<byte> Properties;

    public SegmentEventRef(
        ulong id, long timestampUtcTicks, LogLevel level,
        ulong traceIdHi, ulong traceIdLo, ulong spanId,
        string messageTemplate, string? serviceName,
        ReadOnlySpan<byte> properties, ReadOnlySpan<byte> exceptionPayload = default)
    {
        Id                = id;
        TimestampUtcTicks = timestampUtcTicks;
        Level             = level;
        TraceIdHi         = traceIdHi;
        TraceIdLo         = traceIdLo;
        SpanId            = spanId;
        MessageTemplate   = messageTemplate;
        ServiceName       = serviceName;
        ExceptionPayload  = exceptionPayload;
        Properties        = properties;
    }

    public bool HasTraceId   => (TraceIdHi | TraceIdLo) != 0;
    public bool HasSpanId    => SpanId != 0;
    public bool HasException => !ExceptionPayload.IsEmpty;

    /// <summary>
    /// The exception as an object graph, decoded from <see cref="ExceptionPayload"/> (a copy of it:
    /// the span may be native memory).
    ///
    /// <para>Only the INDEX BUILD needs anything of it — the type, the message and the inner
    /// type. The writer does not, and asking for it there is what put a decode plus a re-encode
    /// on every exception-carrying row of every merge. The streaming builder does not decode
    /// either: it reads the three fields as spans out of <see cref="ExceptionPayload"/>
    /// (<see cref="ExceptionInfo.TryReadIndexFields"/>), skipping the stack trace. This full
    /// decode remains for the builder's reference oracle and any caller that wants the graph.</para>
    /// </summary>
    public ExceptionInfo? DecodeException() =>
        ExceptionPayload.IsEmpty ? null : ExceptionInfo.FromBytes(ExceptionPayload);
}

/// <summary>
/// A source of events in FILE WRITE ORDER — ascending (timestamp, id).
///
/// <para>This is the seam that lets a segment be written without ever holding it: the flush path
/// supplies a frozen <see cref="HotTierSegment"/> in sort order, compaction supplies a k-way
/// merge over several .seg files, and <see cref="SegmentWriter"/> cannot tell the difference.
/// Before it existed, the writer and the index builder both indexed INTO a hot tier
/// (<c>hot.GetHeader(i)</c>), so a merge had to materialise its whole batch into one just to be
/// writable — which is what made merged-segment size a memory question instead of a policy one.</para>
///
/// <para>Implementations are pull-only and single-pass. One interface call per event (the event
/// comes back whole rather than field by field) so the abstraction costs a virtual dispatch per
/// event, not per column.</para>
/// </summary>
public interface ISegmentEventSource
{
    /// <summary>
    /// Reads the next event. The returned <paramref name="ev"/> is valid until the NEXT call —
    /// its <see cref="SegmentEventRef.Properties"/> may point into a buffer this source reuses.
    /// </summary>
    bool TryReadNext(out SegmentEventRef ev);
}

/// <summary>
/// Receives every event of ONE INDEX GROUP as the writer emits it, then hands back the group's
/// three index sections.
///
/// <para>Push, not pull, and that is the whole point. The pre-streaming contract had the writer
/// call back at the group boundary with an ordinal range, and the builder re-read those events
/// out of the hot tier — which only works if something still holds them. Pushing each event once,
/// while it is in the writer's hand anyway, means neither side has to retain the group: peak
/// build state is the accumulators alone.</para>
///
/// <para>The ordinal handed to <see cref="Add"/> is the event's place in the FILE, not in the
/// group — see the ordinal contract on <see cref="SegmentWriter"/>.</para>
/// </summary>
public interface ISegmentIndexSink : IDisposable
{
    void Add(uint fileOrdinal, in SegmentEventRef ev);

    /// <summary>
    /// The events added since the last call are one block of the file — one page — and the next
    /// one starts another. Called by the writer after it emits each block of the group, the last
    /// included, before <see cref="WriteSections"/>.
    ///
    /// <para>For an index that describes PAGES rather than rows: the page is the writer's to cut,
    /// by rows and by bytes, and an index that guessed where it cut would describe pages the file
    /// does not have. A sink that keeps nothing by page has no use for it, hence the default.</para>
    /// </summary>
    void EndPage() { }

    /// <summary>
    /// The bytes of index this sink holds for the open group that grow with the group's PAGES,
    /// as of the last <see cref="EndPage"/> or page taken ready. The writer seals a group whose
    /// sink holds as much as a group's index may (<c>SegmentWriter.GroupIndexBudgetBytes</c>),
    /// whatever payload the group has: what a build holds for its index is then bounded by
    /// what is written, not by what the rows are like. A sink that keeps nothing by the page
    /// says none, hence the default.
    /// </summary>
    long HeldBytes => 0;

    /// <summary>
    /// Writes the group's three sections to <paramref name="destination"/> at its current
    /// position — each as <c>uint32 length</c> + bytes (<see cref="WriteFramed"/>), the framing
    /// the segment reader expects — and reports where each one starts. Called once, after the
    /// last <see cref="Add"/>. This is the production call: a sink that can stream writes its
    /// accumulators straight into the file instead of handing back three multi-MB blobs that
    /// die as soon as they are copied. <paramref name="destination"/> must be seekable: a
    /// streaming sink writes a length placeholder and patches it once the section's size is
    /// known.
    /// </summary>
    void WriteSections(Stream destination, out long invertedOffset, out long trigramOffset, out long bloomOffset);

    /// <summary>
    /// The three sections as blobs — a test and probe seam, never called by the writer. The
    /// default runs <see cref="WriteSections"/> into memory and slices the frames back out; a
    /// sink with its own blobs may override it to skip the round trip.
    /// </summary>
    (byte[] Inverted, byte[] Trigram, byte[] Bloom) Serialise()
    {
        var ms = new MemoryStream();
        WriteSections(ms, out long inv, out long tri, out long bloom);
        var all = ms.GetBuffer();
        return (Unframe(all, inv), Unframe(all, tri), Unframe(all, bloom));

        static byte[] Unframe(byte[] all, long at)
        {
            uint len = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(all.AsSpan((int)at));
            return all.AsSpan((int)at + 4, (int)len).ToArray();
        }
    }

    /// <summary>Writes one section as <c>uint32 length</c> + bytes and returns where it starts.</summary>
    static long WriteFramed(Stream destination, ReadOnlySpan<byte> section)
    {
        long at = destination.Position;
        Span<byte> len = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(len, (uint)section.Length);
        destination.Write(len);
        destination.Write(section);
        return at;
    }
}

/// <summary>
/// An index sink that can take A PAGE AS ANOTHER FILE HOLDS IT: what that file's index says of
/// the page, in place of the page's rows.
///
/// <para>A merge whose sources do not run into each other in time moves whole pages from a
/// source to its output as they are stored (<see cref="SegmentWriter"/>). The rows of such a
/// page are never built, so the sink cannot be given them. What it can be given is the index
/// section of the group the page came from, which says of that very page everything the sink
/// would work out again. A sink that is not one of these is always given rows, and a merge
/// into it moves no page.</para>
/// </summary>
public interface IReadyPageSink
{
    /// <summary>
    /// Whether this sink can take pages described by <paramref name="section"/>: the first index
    /// section of a source group of <paramref name="pages"/> pages, as it lies in its file. False
    /// for a section of another kind or version, for one made otherwise than this sink makes its
    /// own, and for one whose bytes do not match their checksum. Every byte of the section is
    /// read to say so, which is why it is asked once a group and not once a page.
    /// </summary>
    bool Accepts(ReadOnlySpan<byte> section, int pages);

    /// <summary>
    /// Takes page <paramref name="page"/> of a section <see cref="Accepts"/> said yes to as the
    /// next page of this sink's group. No row may be waiting for its
    /// <see cref="ISegmentIndexSink.EndPage"/>: a page is taken between two, never inside one.
    /// </summary>
    void AddPage(ReadOnlySpan<byte> section, int pages, int page);
}

/// <summary>
/// Creates the sink for one index group: a fresh one for each, so that what a sink holds while
/// it is fed goes at the group's boundary (see <see cref="SegmentWriter"/>).
/// </summary>
public delegate ISegmentIndexSink SegmentIndexSinkFactory();

/// <summary>
/// The flush path's <see cref="ISegmentEventSource"/>: a frozen hot tier walked in the order
/// produced by <see cref="SegmentWriter.ComputeSortOrder"/>.
///
/// <para><paramref name="order"/> need not cover the whole tier — a level-split flush writes one
/// level's subsequence per segment. Properties are handed out as spans into the tier's native
/// arena, so nothing is copied on the way to the block writer.</para>
/// </summary>
public sealed class HotTierEventSource : ISegmentEventSource
{
    private readonly HotTierSegment   _hot;
    private readonly StringInternPool _pool;
    private readonly int[]?           _order;
    private readonly int              _end;
    private          int              _pos;

    public HotTierEventSource(HotTierSegment hot, StringInternPool pool, int[]? order = null)
        : this(hot, pool, order, 0, order?.Length ?? hot.Count) { }

    public HotTierEventSource(HotTierSegment hot, StringInternPool pool, int[]? order, int firstOrdinal, int eventCount)
    {
        _hot   = hot;
        _pool  = pool;
        _order = order;
        _pos   = firstOrdinal;
        _end   = Math.Min(firstOrdinal + eventCount, order?.Length ?? hot.Count);
    }

    /// <summary>Carried across events so the pool is asked only when the answer changes.</summary>
    private InternMemo _memo;

    public bool TryReadNext(out SegmentEventRef ev)
    {
        if (_pos >= _end) { ev = default; return false; }
        int i = _order is null ? _pos : _order[_pos];
        _pos++;
        ev = EventAt(_hot, _pool, i, ref _memo);
        return true;
    }

    /// <summary>
    /// Builds the event view for tier index <paramref name="i"/>. Static so the index build can
    /// keep its by-index entry point (the parity probes drive it directly) while reading exactly
    /// the same fields the streaming path does — one definition of "what an event is".
    /// </summary>
    public static SegmentEventRef EventAt(HotTierSegment hot, StringInternPool pool, int i)
    {
        InternMemo none = default;
        return EventAt(hot, pool, i, ref none);
    }

    // `scoped`: the memo is read and updated here and nothing about it reaches the returned ref
    // struct, so it must not be treated as a reference the result could capture.
    private static SegmentEventRef EventAt(HotTierSegment hot, StringInternPool pool, int i, scoped ref InternMemo memo)
    {
        ref readonly LogEventHeader h = ref hot.GetHeader(i);
        // The tier-local template wins over the pool: it survives a pool miss (WAL recovery
        // restores the pool separately), which is why the tier stores it at all.
        string template = hot.GetTemplate(i)
                       ?? memo.Template.Resolve(pool, h.MessageTemplatePoolIndex)
                       ?? string.Empty;
        // A service with no pool index (the pool was full when it arrived) is the string the tier
        // keeps beside the event, as for a template; a flush used to write such an event with none.
        string? service = h.ServiceNamePoolIndex >= 0
            ? memo.Service.Resolve(pool, h.ServiceNamePoolIndex)
            : hot.GetService(i);
        return new SegmentEventRef(
            h.Id, h.TimestampUtcTicks, h.Level,
            h.TraceIdHi, h.TraceIdLo, h.SpanId,
            template, service,
            hot.GetPropertiesPayload(i), hot.GetExceptionPayload(i));
    }

    /// <summary>
    /// The last (pool index → string) answer for each interned column.
    ///
    /// <para><see cref="StringInternPool.Get"/> is a <c>ConcurrentDictionary</c> probe — a hash,
    /// a bucket walk and a volatile read — and a tier's templates and service names are a handful
    /// of values repeated across every one of its events, so it was asked the same question a
    /// quarter of a million times per flush. A pool index is assigned once and never reassigned,
    /// so a remembered answer cannot go stale.</para>
    ///
    /// <para>The index is held PLUS ONE so that <c>default</c> — every field zero — is an EMPTY
    /// memo rather than one claiming to know some real index. Only non-negative indices are ever
    /// memoised, which is what makes that encoding unambiguous: were a negative index allowed in,
    /// -1 would store a plus-one of 0 and a fresh memo would then "match" it and answer null,
    /// while a memo warmed on anything else would ask the pool and be told <see cref="string.Empty"/>.
    /// Both answers reach the same place today — the only caller that can pass a negative index is
    /// the template, whose result goes through <c>?? string.Empty</c> — but the two routes
    /// disagreeing about the same input is exactly the kind of thing that stops being harmless
    /// when someone adds a third caller.</para>
    /// </summary>
    private struct InternMemo
    {
        public Slot Template;
        public Slot Service;

        public struct Slot
        {
            private int     _indexPlusOne;
            private string? _value;

            public string? Resolve(StringInternPool pool, int index)
            {
                // "No index" (-1: the event carries no template / no service) is not worth a memo
                // slot and must not occupy one — the pool answers it from a branch, not a probe.
                if (index < 0) return pool.Get(index);
                if (_indexPlusOne == index + 1) return _value;
                _value        = pool.Get(index);
                _indexPlusOne = index + 1;
                return _value;
            }
        }
    }
}
