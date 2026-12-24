using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Ameto.Core;

/// <summary>
/// Bit flags packed into <see cref="LogEventHeader.Flags"/>.
/// </summary>
[Flags]
public enum LogEventFlags : byte
{
    None         = 0,
    /// <summary>The event carries an exception: <see cref="LogEventHeader.ExceptionByteLength"/> is non-zero.</summary>
    HasException = 1 << 0,
    Reserved1    = 1 << 1,
}

/// <summary>
/// Fixed-size header stored contiguously in the hot-tier NativeMemory array (and in a staged
/// batch's record array). Variable-length data — the message template, the properties bytes
/// and the exception bytes — is stored separately; the offsets below point into the payload arena.
///
/// Total size: 64 bytes — one full cache line.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 64)]
public struct LogEventHeader
{
    /// <summary>Monotonic event id — NodeId (hi 32) + Sequence (lo 32).</summary>
    public ulong  Id;

    /// <summary>UTC ticks (DateTime.UtcNow.Ticks).</summary>
    public long   TimestampUtcTicks;

    /// <summary>Offset of the MessageTemplate string in the string intern pool (or -1).</summary>
    public int    MessageTemplatePoolIndex;

    /// <summary>Byte offset of this event's msgpack properties blob in the payload arena.</summary>
    public int    PropertiesArenaOffset;

    /// <summary>Byte length of the msgpack properties blob.</summary>
    public int    PropertiesByteLength;

    /// <summary>Intern-pool index of the event's <c>@service</c> string (-1 if absent).</summary>
    public int    ServiceNamePoolIndex;

    /// <summary>Log level.</summary>
    public LogLevel Level;

    /// <summary>Packed bitflags — see <see cref="LogEventFlags"/>.</summary>
    public byte   Flags;

    // 2 bytes padding
    private short _pad;

    /// <summary>
    /// Byte length of the event's exception — the CLEF <c>@x</c> value as its msgpack arrived
    /// (a map, or a legacy plain string); 0: no exception. Where the bytes are is the holder's
    /// business: a staged batch keeps them right behind the properties blob, the hot tier in its
    /// exception arena. Kept as bytes rather than decoded (see <see cref="ExceptionInfo"/>): an
    /// exception-bearing event costs the tier its bytes, not a tree of UTF-16 strings two to three
    /// times their size, and nothing serialises it again on the way to the write-ahead log or the
    /// segment.
    /// </summary>
    public int    ExceptionByteLength;

    /// <summary>High 64 bits of the 128-bit TraceId (0 when absent).</summary>
    public ulong  TraceIdHi;

    /// <summary>Low 64 bits of the 128-bit TraceId (0 when absent).</summary>
    public ulong  TraceIdLo;

    /// <summary>64-bit SpanId (0 when absent).</summary>
    public ulong  SpanId;

    public static int SizeOf => Unsafe.SizeOf<LogEventHeader>();

    public bool HasTraceId => (TraceIdHi | TraceIdLo) != 0;
    public bool HasSpanId  => SpanId != 0;

    /// <summary>Convenience: read / set <see cref="LogEventFlags.HasException"/>.</summary>
    public bool HasException
    {
        get => ((LogEventFlags)Flags & LogEventFlags.HasException) != 0;
        set => Flags = (byte)(value
                              ? (LogEventFlags)Flags | LogEventFlags.HasException
                              : (LogEventFlags)Flags & ~LogEventFlags.HasException);
    }
}

/// <summary>
/// Fully materialised, heap-allocated event used in query results and API responses.
/// Not stored in hot path — only created when an event is decoded for delivery.
///
/// Note: there is no rendered-message field. The UI renders the human-readable
/// message on the fly from <see cref="MessageTemplate"/> + <see cref="Properties"/>.
/// </summary>
public class LogEvent
{
    // Written by the initialisers and by Refill alone.
    private EventId        _id;
    private DateTimeOffset _timestamp;
    private string         _messageTemplate = string.Empty;
    private ulong          _traceIdHi;
    private ulong          _traceIdLo;
    private ulong          _spanId;
    private string?        _serviceName;

    public required EventId Id                           { get => _id;              init => _id              = value; }
    public required DateTimeOffset Timestamp             { get => _timestamp;       init => _timestamp       = value; }
    public required LogLevel Level                       { get; init; }
    public required string MessageTemplate               { get => _messageTemplate; init => _messageTemplate = value; }

    /// <summary>
    /// Makes this another row: for a kind of row a scan reads one after another through one object, asking its filter about
    /// each before it is known whether the row is wanted. A row handed on is one of its own.
    /// </summary>
    protected void Refill(
        EventId id, DateTimeOffset timestamp, string messageTemplate, ulong traceIdHi, ulong traceIdLo, ulong spanId,
        string? serviceName, ReadOnlyMemory<byte> rawProperties)
    {
        _id              = id;
        _timestamp       = timestamp;
        _messageTemplate = messageTemplate;
        _traceIdHi       = traceIdHi;
        _traceIdLo       = traceIdLo;
        _spanId          = spanId;
        _serviceName     = serviceName;
        _rawProperties   = rawProperties;
        _properties      = null;   // the last row's, if anything decoded them
    }

    private ExceptionInfo? _exception;

    /// <summary>
    /// The structured exception, or <c>null</c>. Materialised on first access from
    /// <see cref="RawException"/> when the decoder supplied only the msgpack bytes.
    ///
    /// <para>Lazy for the same reason <see cref="Properties"/> is, and the saving is larger:
    /// a level-split Error segment is ~100 % exception-bearing and a stack trace is 1-5 KB,
    /// so <c>ExceptionInfo.FromBytes</c> per candidate row built a small object tree plus a
    /// UTF-16 copy of every frame — for rows the filter was about to reject. A filter only
    /// touches this for an <c>@x…</c> predicate; delivery only touches it for the rows it
    /// returns. Everything else now pays the byte slice the decoder already had to keep.</para>
    ///
    /// <para>Not synchronised, exactly like <see cref="Properties"/>: a race decodes twice
    /// and one equal result wins, and an event is consumed by one reader.</para>
    ///
    /// <para>WHERE A TORN PAYLOAD SURFACES moved with the laziness, as it did for
    /// <see cref="RawProperties"/>. A malformed <c>@x</c> blob used to throw inside
    /// <c>SegmentReader.ReadEventsAsync</c> for EVERY row the reader decoded. Nothing on the way
    /// out caught it: <c>QueryExecutor.ScanSegmentAsync</c> catches only
    /// <c>SegmentReader.Open</c>, so the throw went through the merge to the search endpoint's
    /// <c>catch (Exception)</c>, and the whole search failed with "Search failed after the
    /// stream had opened". There was never a per-segment "this segment stops here", so do not add
    /// a per-segment catch to bring one back. It now throws where the payload is first READ: in
    /// the evaluator for a predicate that reads a field of <c>@x</c> (<c>@x.Type</c>,
    /// <c>@x.Message</c>, …) or for a free-text term (which reads the root type and message out
    /// of the bytes), or in delivery for a returned row. <c>has(@x)</c> and <c>isDefined(@x)</c>
    /// are not among them: they go through <see cref="HasException"/>, which reads only the
    /// header, never throws, and may answer either way for a torn payload (see
    /// <see cref="ExceptionInfo.IsPresent"/>). So it fails the search in fewer cases than before:
    /// a torn blob on a row the filter rejects without reading <c>@x</c>'s fields no longer fails
    /// anything. The bytes are still bounded and length-checked by the block frame before they
    /// get here.</para>
    /// </summary>
    public ExceptionInfo? Exception
    {
        get => _exception ??= RawException.IsEmpty
                   ? null
                   : ExceptionInfo.FromBytes(RawException);   // ReadOnlyMemory overload — no copy
        init => _exception = value;
    }

    private ReadOnlyMemory<byte> _rawException;

    /// <summary>
    /// The exception as its msgpack arrived — the CLEF <c>@x</c> value: a map, or a legacy plain
    /// string — when the event was decoded from a segment, the hot tier or an ingest body, which
    /// all keep it as bytes. Empty when the event carries no exception, or when
    /// <see cref="Exception"/> was set directly (hand-built events, tests). Delivery writes it
    /// straight to JSON (<see cref="LogEventJsonWriter"/>) and a filter reads single fields out of
    /// it (<see cref="ExceptionInfo.ReadField"/>), so the tree is built only by a caller that asks
    /// for <see cref="Exception"/>.
    ///
    /// <para>A row materialised by the hot tier's scan holds a VIEW into the tier's exception arena
    /// here — native memory, valid while the reader snapshot that found the row is held — so that
    /// the candidates a filter rejects (most of a scan) pay no copy for the exception they were
    /// tested on. A consumer that keeps the row past the snapshot calls <see cref="OwnRawBytes"/>
    /// first; the query executor does, for every row it yields.</para>
    /// </summary>
    public ReadOnlyMemory<byte> RawException
    {
        get  => _rawException;
        init => _rawException = value;
    }

    /// <summary>
    /// Makes the event's raw bytes its own: a view into a hot tier's arena (see <see cref="RawException"/>)
    /// is copied once and the copy kept; bytes that are an array already — a segment row's, an ingest
    /// body's, a copy made by an earlier call — are left as they are, so this is free to call twice
    /// and free for every row that is not a hot-tier view. Called by whoever keeps a row past the
    /// reader snapshot that found it: the executor for each row it yields, so a page the events list
    /// serialises after releasing the snapshot never reads a tier that has gone. The properties
    /// travel as a copy today; they are covered here for the day they travel as a view too.
    /// </summary>
    public void OwnRawBytes()
    {
        if (!_rawException.IsEmpty && !MemoryMarshal.TryGetArray(_rawException, out _))
            _rawException = _rawException.ToArray();
        if (!_rawProperties.IsEmpty && !MemoryMarshal.TryGetArray(_rawProperties, out _))
            _rawProperties = _rawProperties.ToArray();
    }

    /// <summary>
    /// True when <see cref="Exception"/> is already decoded, so reading it costs nothing —
    /// the counterpart of <see cref="PropertiesMaterialised"/>, for callers that want to ask
    /// without forcing the decode they are asking about.
    /// </summary>
    public bool ExceptionMaterialised => _exception is not null;

    /// <summary>
    /// Whether the event carries an exception at all, WITHOUT decoding it — what <c>has(@x)</c>
    /// and <c>isDefined(@x)</c> need, and the reason the laziness above is worth anything to
    /// them: the answer is a type byte, not a tree.
    ///
    /// <para>EXACTLY <c><see cref="Exception"/> is not null</c>, which is the only way a
    /// predicate may use it. A non-empty payload is not the same thing as a non-null
    /// exception — nil, an empty legacy string and any non-map non-string shape all decode to
    /// null — so the decision is delegated to <see cref="ExceptionInfo.IsPresent"/>, which
    /// mirrors those three cases off the msgpack header rather than assuming a length.</para>
    /// </summary>
    public bool HasException => _exception is not null
                             || (!RawException.IsEmpty && ExceptionInfo.IsPresent(RawException.Span));

    private Dictionary<string, object?>? _properties;

    /// <summary>
    /// Decoded properties. Materialised on first access from <see cref="RawProperties"/>
    /// when the decoder supplied only the raw bytes.
    ///
    /// <para>Lazy because the two consumers want different things: a filter needs the
    /// values, but delivery only needs to re-serialise them, and the SSE path now writes
    /// the msgpack straight to JSON (see <c>MsgPackJsonTranscoder</c>). An unfiltered
    /// query — scrolling the log list — therefore never builds a dictionary at all.</para>
    ///
    /// <para>Not synchronised: a race materialises twice and one result wins, which is
    /// harmless because both are equal and an event is consumed by one reader.</para>
    /// </summary>
    public Dictionary<string, object?>? Properties
    {
        get => _properties ??= RawProperties.IsEmpty
                   ? null
                   : Serialization.LogEventSerializer.DeserializePropertiesMap(RawProperties.Span);
        init => _properties = value;
    }

    /// <summary>Raw msgpack bytes of the properties map (for re-serialization without re-deserializing).</summary>
    public ReadOnlyMemory<byte> RawProperties
    {
        get  => _rawProperties;
        init => _rawProperties = value;
    }

    private ReadOnlyMemory<byte> _rawProperties;

    /// <summary>
    /// Reads ONE top-level property without building <see cref="Properties"/>.
    ///
    /// <para>This is what a filter needs per scanned event, and building the whole map for
    /// it was the single largest per-event cost of any property predicate: a dictionary, a
    /// string per key and a box per value, recursively, for every event the scan touched —
    /// to answer a question about one of them. The raw bytes are walked in place instead
    /// (see <c>LogEventSerializer.TryReadProperty</c>). Once something else has materialised
    /// the map — delivery, a nested-path filter — the dictionary is the cheaper answer and
    /// is used as-is.</para>
    ///
    /// <para>Both paths compare keys ORDINALLY, so they cannot disagree.</para>
    /// </summary>
    /// <summary>
    /// True when <see cref="Properties"/> is already built, so reading it costs nothing
    /// more. Callers use it to decide between a probe and the dictionary WITHOUT forcing
    /// the materialisation the question is about.
    /// </summary>
    public bool PropertiesMaterialised => _properties is not null;

    public bool TryGetProperty(ReadOnlySpan<char> key, out object? value)
    {
        if (_properties is not null)
            return _properties.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(key, out value);

        if (!RawProperties.IsEmpty)
            return Serialization.LogEventSerializer.TryReadProperty(RawProperties, key, out value);

        value = null;
        return false;
    }

    /// <summary>
    /// Whether the event carries this key with a non-null value, WITHOUT decoding it —
    /// for callers that only need to know whether a path can start here. Decoding the
    /// value would materialise a whole nested subtree just to throw it away.
    /// </summary>
    public bool HasNonNullProperty(ReadOnlySpan<char> key)
    {
        if (_properties is not null)
            return _properties.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(key, out var v) && v is not null;

        return !RawProperties.IsEmpty
            && Serialization.LogEventSerializer.HasProperty(RawProperties, key, out bool isNil)
            && !isNil;
    }

    /// <summary>High 64 bits of the 128-bit distributed TraceId (0 when absent).</summary>
    public ulong TraceIdHi   { get => _traceIdHi; init => _traceIdHi = value; }

    /// <summary>Low 64 bits of the 128-bit distributed TraceId (0 when absent).</summary>
    public ulong TraceIdLo   { get => _traceIdLo; init => _traceIdLo = value; }

    /// <summary>64-bit SpanId (0 when absent).</summary>
    public ulong SpanId      { get => _spanId; init => _spanId = value; }

    /// <summary>Service name — the event's <c>@service</c> (from CLEF <c>@service</c> or <c>service.name</c>, or the OTLP resource attribute <c>service.name</c>).</summary>
    public string? ServiceName { get => _serviceName; init => _serviceName = value; }
}

/// <summary>
/// Compact wire format matching Seq CLEF (Compact Log Event Format) over MessagePack.
/// Field names match the CLEF spec: @t, @mt, @l, @x, + arbitrary properties.
///
/// Note on <c>@m</c>: CLEF defines a pre-rendered message field, but Ameto
/// renders messages on the client. On ingest, if a payload contains <c>@m</c>
/// without <c>@mt</c>, the value is promoted to <c>@mt</c>; otherwise <c>@m</c>
/// is silently dropped. The server never emits <c>@m</c>.
/// </summary>
public static class ClefFields
{
    /// <summary>
    /// Separator used to join property path segments in index keys.
    /// U+0001 matches the internal encoding used by FilterParser/PropertyPath,
    /// preventing collisions with property names that contain literal dots.
    /// </summary>
    public const char PropertyPathSeparator = '\u0001';

    public const string Timestamp       = "@t";
    public const string MessageTemplate = "@mt";
    public const string Level           = "@l";
    /// <summary>Legacy CLEF rendered message — accepted on ingest as <c>@mt</c> fallback only.</summary>
    public const string Message         = "@m";
    public const string Exception       = "@x";
    public const string TraceId         = "@tr";
    public const string SpanId          = "@sp";
    /// <summary>Per-event 64-bit Snowflake EventId (Ameto extension to CLEF, persisted in cold-tier).</summary>
    public const string EventId         = "@i";
    /// <summary>
    /// The service/application name, a header field like <c>@tr</c> and <c>@sp</c>: the key
    /// every event JSON carries it under, the key CLEF ingest reads it from, the inverted-index
    /// bucket it is filed in, and the canonical filter spelling.
    /// </summary>
    public const string ServiceName     = "@service";

    /// <summary>
    /// The service's spelling before <see cref="ServiceName"/>, and still OpenTelemetry's: the
    /// OTLP resource attribute the service is READ from, a key CLEF ingest still accepts (the
    /// Serilog sink writes it), a filter alias, and the inverted-index bucket segments built
    /// before <c>@service</c> filed the service in. Those segments are never rewritten, so the
    /// index readers fall back to this bucket when a group has no <see cref="ServiceName"/>
    /// one. Metric labels and span attributes keep this name — it is the semantic convention
    /// there, and only the log event's header field was renamed.
    /// </summary>
    public const string LegacyServiceName = "service.name";

    // ── Segment-index bucket names for the structured exception ───────────────
    // An exception is not one indexable value: the builder writes the type, the inner
    // type and an existence marker into separate inverted buckets. These constants are
    // the ONLY spelling of those bucket names — SegmentIndexBuilder writes them and
    // BuiltinFields maps filter-side aliases (@x, Exception, @x.type, …) onto them, so
    // the writer and the query hint cannot drift apart. Note the literal dots: unlike a
    // user property path (joined with <see cref="PropertyPathSeparator"/>) these are
    // single opaque key names, not paths.

    /// <summary>Inverted bucket holding <c>ExceptionInfo.Type</c>.</summary>
    public const string ExceptionType      = "@x.type";
    /// <summary>Inverted bucket holding <c>ExceptionInfo.Inner.Type</c>.</summary>
    public const string ExceptionInnerType = "@x.inner.type";
    /// <summary>Inverted bucket marking "this event carries an exception".</summary>
    public const string ExceptionExists    = "@x.exists";

    /// <summary>
    /// An inverted bucket with NO value in it: the builder's word that
    /// <see cref="ExceptionExists"/> is COMPLETE in the index group that holds it — every row
    /// whose exception column <c>ExceptionInfo.IsPresent</c> accepts is filed there, which is
    /// every row <see cref="LogEvent.HasException"/> is true for. Only in such a group may the
    /// marker answer <c>has(@x)</c>: its posting list is the answer, and its absence is proof
    /// that no row carries an exception.
    ///
    /// <para>A builder before this one filed the marker only for an exception it could READ,
    /// and its groups hold no such bucket, so they are scanned as they always were. An empty
    /// bucket is also something only a builder can write: a property enters the index with its
    /// first value, so neither an older group nor a user property that happens to have this
    /// name can pass for one — a property of this name with a value in it vouches for nothing.</para>
    ///
    /// <para>The word is given for <c>ExceptionInfo.IsPresent</c> AS IT STOOD when the group was
    /// built, and every group that carries it holds that method's answers. So the name is also
    /// a version: should <c>IsPresent</c> ever come to accept a payload it rejects today, the
    /// builder has to vouch under a NEW name, or the groups already written would be trusted
    /// about rows their lists leave out. See the note on that method.</para>
    /// </summary>
    public const string ExceptionExistsComplete = "@x.exists.complete";
}
