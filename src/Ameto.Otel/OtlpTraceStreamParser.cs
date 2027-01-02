using System.Buffers;
using System.Buffers.Text;
using System.Text.Json;
using MessagePack;
using Ameto.Core;
using Ameto.Tracing;

namespace Ameto.Otel;

/// <summary>
/// Streaming parser for OTLP <c>ExportTraceServiceRequest</c> JSON. Walks the body with a
/// forward-only <see cref="Utf8JsonReader"/> and produces <see cref="SpanIngestItem"/>s
/// directly — no <c>OtlpSpan</c>/<c>OtlpKeyValue</c>/<c>OtlpAnyValue</c> object graph, no
/// intermediate hex/nano strings, attributes serialised to msgpack in one pass. Replaces
/// the reflection <c>JsonSerializer.Deserialize&lt;ExportTraceServiceRequest&gt;</c> +
/// <c>OtlpTraceMapper.Map</c> path for the JSON content type. The protobuf content type has
/// its own span parser, <see cref="OtlpTraceProtoParser"/>, and no longer goes through the DOM
/// either; <c>OtlpProtoDecoder.DecodeTraces</c> survives only as the parity oracle for it.
///
/// Behaviour is pinned to the DOM path by <c>OtlpTraceStreamingParityTests</c>: identical
/// items (including byte-identical attribute msgpack) for the same body, the same drop
/// rules (missing/invalid ids; outbound CLIENT spans targeting Ameto's own endpoints), and
/// the same duplicate-<c>service.name</c> rule as the protobuf parser (first string wins).
///
/// A span's status text, its events and its links go to <see cref="SpanMoreBuilder"/>, which both streaming parsers have in
/// common and the DOM path does not know. What is not of the kind it should be in them is passed by, as all of it was while nobody read it.
///
/// Reads the standard OTLP document order in one pass (<c>resource</c> precedes <c>scopeSpans</c>;
/// a KeyValue's <c>key</c> precedes its <c>value</c>) — true for conformant exporters. The order of an
/// object's members means nothing in JSON, so what comes the other way round is looked for ahead, on a
/// copy of the reader (#138), as the log parser looks: a <c>resource</c> after the block's scopes, once
/// per block, and a <c>key</c> after its value, once per pair (<see cref="OtlpJsonKeyOrder"/>).
/// </summary>
public static class OtlpTraceStreamParser
{
    // Thread-reused scratch: span attribute pairs, resource attribute pairs, and
    // the assembled header+pairs blob.
    //
    // All three are reset with ResetWrittenCount rather than Clear. Clear ZEROES everything the
    // last span wrote before the next one starts — about 750 B of memset per span between the
    // three of them — and nothing here ever reads past WrittenSpan.
    [ThreadStatic] private static ArrayBufferWriter<byte>? _tAttr;
    [ThreadStatic] private static ArrayBufferWriter<byte>? _tRes;
    [ThreadStatic] private static ArrayBufferWriter<byte>? _tOut;

    /// <summary>
    /// One scratch writer per open nesting level, reused across spans and requests.
    ///
    /// <para>msgpack needs an array's or a map's element count before its elements, and a
    /// <c>Utf8JsonReader</c> cannot be rewound to count them first — so a nested value is
    /// buffered and spliced. That buffer used to be <c>new ArrayBufferWriter&lt;byte&gt;(256)</c>,
    /// allocated fresh FOR EVERY nested value: two objects and a 256-byte array per array or
    /// kvlist attribute, on every span that carries one. Indexing by depth is what makes reuse
    /// safe — a level's buffer is fully spliced into its parent before the next sibling opens,
    /// and a child is always one level deeper.</para>
    ///
    /// <para>Depth is bounded by <c>Utf8JsonReader</c>'s own MaxDepth of 64, which each attribute
    /// level costs two or three of, so the array settles at a couple of dozen entries at worst.
    /// It still grows on demand rather than assuming that.</para>
    ///
    /// <para>Entries are dropped again past <see cref="MaxKeptNestScratch"/> — see
    /// <see cref="ReleaseNestBuffer"/>.</para>
    /// </summary>
    [ThreadStatic] private static ArrayBufferWriter<byte>?[]? _tNest;

    /// <summary>
    /// Per-thread scratch for unescaping a JSON string, in place of an
    /// <see cref="ArrayPool{T}"/> rent and return per escaped key or value.
    /// </summary>
    [ThreadStatic] private static byte[]? _tEsc;

    /// <summary>
    /// Above this, the unescape scratch is rented rather than kept: one pathological attribute
    /// must not pin a large array to a request thread for the life of the process.
    /// </summary>
    private const int MaxKeptEscapeScratch = 64 * 1024;

    /// <summary>
    /// The same rule for a nesting level's scratch, and it matters more here: every OPEN level
    /// buffers the whole subtree below it before splicing, so one in-limits POST carrying a
    /// multi-megabyte nested attribute would pin a copy of it at EVERY open level — arrays that
    /// <see cref="ArrayBufferWriter{T}.ResetWrittenCount"/> empties but never shrinks, on every
    /// thread-pool thread that ever served such a request.
    /// </summary>
    private const int MaxKeptNestScratch = 64 * 1024;

    /// <summary>
    /// And the same rule for the three top-level writers. <c>ResetWrittenCount</c> keeps the
    /// array, so <see cref="_tAttr"/> (one span's attribute pairs) and <see cref="_tOut"/> (that
    /// span's assembled map) each hold a copy of the largest attribute blob the thread ever saw,
    /// for the life of the process. A single in-limits POST — <c>Ingestion.MaxOtlpBatchBytes</c>
    /// is 8 MiB — whose one span carries a multi-megabyte attribute map therefore pins twice its
    /// size on the request thread, and again on every other thread-pool thread that serves one.
    /// Every other large ingest buffer in the server is bounded (<c>IngestBufferPool</c>); these
    /// were the exception.
    /// </summary>
    private const int MaxKeptAttrScratch = 64 * 1024;

    /// <summary>
    /// Drops every scratch buffer that grew past its ceiling, so the next request on this thread
    /// starts from the small defaults again.
    ///
    /// <para>Runs once per batch, not per span: an ordinary span never trips the ceiling, and a
    /// batch of them must keep the buffer it has grown to.</para>
    ///
    /// <para>Safe because every consumer has copied by then — the assembled map leaves as
    /// <c>WrittenSpan.ToArray()</c>, and <c>MessagePackWriter.WriteRaw</c> copies the pairs into
    /// it.</para>
    ///
    /// <para>The nesting levels are swept here as well as released at their splice, because a
    /// splice is the ONE thing a malformed body never reaches: the reader is constructed with
    /// <c>isFinalBlock: true</c>, so a truncated document throws out of the middle of a nested
    /// value with that level's buffer full and <see cref="ReleaseNestBuffer"/> skipped. This
    /// sweep is the backstop that runs anyway, which is why it is called from a
    /// <c>finally</c>.</para>
    /// </summary>
    private static void ReleaseScratch()
    {
        if (_tAttr is { Capacity: > MaxKeptAttrScratch }) _tAttr = null;
        if (_tRes  is { Capacity: > MaxKeptAttrScratch }) _tRes  = null;
        if (_tOut  is { Capacity: > MaxKeptAttrScratch }) _tOut  = null;
        if (_tName     is { Length: > MaxKeptAttrScratch }) _tName     = null;
        if (_tSvcBlock is { Length: > MaxKeptAttrScratch }) _tSvcBlock = null;
        if (_tSvcEntry is { Length: > MaxKeptAttrScratch }) _tSvcEntry = null;
        if (_tStatus   is { Length: > MaxKeptAttrScratch }) _tStatus   = null;
        if (_tEvent    is { Length: > MaxKeptAttrScratch }) _tEvent    = null;
        SpanMoreBuilder.ReleaseScratch();

        if (_tNest is not { } nest) return;
        for (int d = 0; d < nest.Length; d++)
            if (nest[d] is { Capacity: > MaxKeptNestScratch }) nest[d] = null;
    }

    /// <summary>The scratch writer for one nesting level, emptied and ready to write.</summary>
    private static ArrayBufferWriter<byte> NestBuffer(int depth)
    {
        var pool = _tNest ??= new ArrayBufferWriter<byte>?[8];
        if (depth >= pool.Length)
        {
            Array.Resize(ref pool, Math.Max(depth + 1, pool.Length * 2));
            _tNest = pool;
        }
        var buf = pool[depth] ??= new ArrayBufferWriter<byte>(256);
        buf.ResetWrittenCount();
        return buf;
    }

    /// <summary>
    /// Releases a nesting level's scratch once its value has been spliced into the parent,
    /// dropping it if it has grown past <see cref="MaxKeptNestScratch"/> so the next value at
    /// that level starts from 256 bytes again.
    ///
    /// <para>Safe to drop here because <c>MessagePackWriter.WriteRaw</c> COPIES: by the time
    /// this runs the bytes are already in the parent's buffer, and the level is closed.</para>
    /// </summary>
    private static void ReleaseNestBuffer(int depth)
    {
        var pool = _tNest;
        if (pool is null || (uint)depth >= (uint)pool.Length) return;
        if (pool[depth] is { } buf && buf.Capacity > MaxKeptNestScratch) pool[depth] = null;
    }

    /// <summary>Scratch of at least <paramref name="needed"/> bytes, kept per thread while it is small.</summary>
    private static byte[] EscapeScratch(int needed)
    {
        var buf = _tEsc;
        if (buf is not null && buf.Length >= needed) return buf;

        // Rounded up so a batch of growing values reallocates a handful of times, not once each.
        int size = Math.Max(256, (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)needed));
        buf = new byte[size];
        if (size <= MaxKeptEscapeScratch) _tEsc = buf;
        return buf;
    }

    /// <summary>
    /// The <c>finally</c> is the point: <c>OtlpEndpointMapper</c> catches whatever this throws
    /// and answers 400, then the thread goes back into the pool — so a body that is refused must
    /// not be the one shape that keeps its scratch.
    ///
    /// <para>The list this returns is built by <see cref="SpanItemCollector"/> over the same streaming
    /// core the receiver uses (<see cref="Parse(ReadOnlySpan{byte}, ISpanSink)"/>) — one parser.</para>
    /// </summary>
    public static List<SpanIngestItem> Parse(ReadOnlySpan<byte> json)
    {
        var items = new SpanItemCollector();
        Parse(json, items);
        return items.Items;
    }

    /// <summary>
    /// Streams the batch into <paramref name="sink"/> (TI#3) and says how many spans it took, how
    /// many it refused, and whether it refused them for room (<see cref="ISpanSink.RefusedForRoom"/>:
    /// a retry would find some) rather than for a span no retry fits. A malformed body throws with
    /// its prefix already ingested; the sink's batch is ended either way.
    /// </summary>
    public static (int Ingested, int Refused, bool RefusedForRoom) Parse(ReadOnlySpan<byte> json, ISpanSink sink)
    {
        try
        {
            var (ingested, refused) = ParseBatch(json, sink);
            return (ingested, refused, refused == 0 || sink.RefusedForRoom);   // asked before EndBatch forgets it
        }
        finally
        {
            sink.EndBatch();
            ReleaseScratch();
        }
    }

    /// <summary>
    /// The batch's running state: the sink, the counts, and the current resource block's service —
    /// its UTF-8 (the block scratch, or the literal) and the index the sink interned it as, taken
    /// once per block at its first span (<see cref="ServiceNotInterned"/> until then).
    /// </summary>
    private ref struct BatchState
    {
        public ISpanSink          Sink;
        public int                Ingested;
        public int                Refused;
        public ReadOnlySpan<byte> Service;
        public int                ServiceIdx;
        public SpanMoreBuilder?   More;        // of the span being read, from the first event, link or status text it has
    }

    private const int ServiceNotInterned = -2;

    /// <summary>What a resource with no string <c>service.name</c> is called.</summary>
    private static ReadOnlySpan<byte> UnknownServiceUtf8 => "unknown"u8;

    // The chosen service of the current block, and the last stringValue of the service.name entry
    // being read — two buffers, because an entry is read into the second before the first-wins
    // rule decides whether it becomes the first. And a span name that had to be unescaped.
    [ThreadStatic] private static byte[]? _tSvcBlock;
    [ThreadStatic] private static byte[]? _tSvcEntry;
    [ThreadStatic] private static byte[]? _tName;

    // The text of a span's status, and the name of the event being read, which may come before its attributes or after them.
    [ThreadStatic] private static byte[]? _tStatus;
    [ThreadStatic] private static byte[]? _tEvent;

    private static (int Ingested, int Refused) ParseBatch(ReadOnlySpan<byte> json, ISpanSink sink)
    {
        var reader  = new Utf8JsonReader(json, isFinalBlock: true, state: default);
        var attrBuf = _tAttr ??= new ArrayBufferWriter<byte>(4096);
        var resBuf  = _tRes  ??= new ArrayBufferWriter<byte>(1024);
        var outBuf  = _tOut  ??= new ArrayBufferWriter<byte>(4096);
        var st      = new BatchState { Sink = sink, Service = UnknownServiceUtf8, ServiceIdx = ServiceNotInterned };

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            return (0, 0);

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType == JsonTokenType.PropertyName &&
                JsonStringText.NameIs(ref reader, "resourceSpans"u8) &&
                reader.Read() && reader.TokenType == JsonTokenType.StartArray)
            {
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    ParseResourceSpans(ref reader, attrBuf, resBuf, outBuf, ref st);
            }
            else
            {
                reader.Skip();
            }
        }
        return (st.Ingested, st.Refused);
    }

    // ── resourceSpans[] element ────────────────────────────────────────────────
    private static void ParseResourceSpans(
        ref Utf8JsonReader reader,
        ArrayBufferWriter<byte> attrBuf, ArrayBufferWriter<byte> resBuf, ArrayBufferWriter<byte> outBuf,
        ref BatchState st)
    {
        if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); return; }

        // One service per resource batch, shared by every span under it (same as the DOM path) —
        // and interned ONCE for the block. Resource attributes (env, deployment id, …) are likewise
        // serialised once as msgpack pairs and spliced into every span's attribute map.
        st.Service    = UnknownServiceUtf8;
        st.ServiceIdx = ServiceNotInterned;
        int resCount  = 0;
        resBuf.ResetWrittenCount();
        bool resourceSeen      = false;
        bool resourceReadAhead = false;   // the first "resource" was read ahead of the scopes: the real reader skips it
        bool lookedAhead       = false;   // ONCE PER BLOCK: a look-ahead walks the rest of it (see the log parser's)

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }

            if (JsonStringText.NameIs(ref reader, "resource"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                    reader.Skip();
                else if (resourceReadAhead)
                {
                    resourceReadAhead = false;   // a further one still adds to it, for the scopes after it
                    reader.Skip();
                }
                else
                {
                    ReadResource(ref reader, resBuf, ref resCount, ref st);
                    resourceSeen = true;
                }
            }
            else if (JsonStringText.NameIs(ref reader, "scopeSpans"u8))
            {
                // A RESOURCE AFTER THE SCOPES (#138). A span is assembled and handed over as it is read, with the
                // resource attributes read by then: a block whose "resource" came last stored its spans under the
                // service "unknown" and without the resource's attributes. Looked for ahead, as the log parser does.
                if (!resourceSeen && !lookedAhead)
                {
                    lookedAhead  = true;
                    resourceSeen = resourceReadAhead = TryReadResourceAhead(reader, resBuf, ref resCount, ref st);
                }

                if (reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        ParseScopeSpans(ref reader, attrBuf, resBuf, resCount, outBuf, ref st);
                }
                else reader.Skip();
            }
            else
            {
                reader.Skip();
            }
        }
    }

    /// <summary>
    /// A block's <c>resource</c> object, the reader on its <c>StartObject</c>: its attributes into
    /// <paramref name="resBuf"/>, its <c>service.name</c> into the batch's state.
    /// </summary>
    private static void ReadResource(ref Utf8JsonReader reader, ArrayBufferWriter<byte> resBuf, ref int resCount, ref BatchState st)
    {
        int svcLen = ReadResourceAttributes(ref reader, resBuf, ref resCount);
        if (svcLen < 0) return;
        st.Service    = _tSvcBlock.AsSpan(0, svcLen);
        st.ServiceIdx = ServiceNotInterned;
    }

    /// <summary>Test hook: look-aheads for a resource run on this thread — one per block at most, whatever the block holds.</summary>
    [ThreadStatic] internal static int ResourceLookAheadsForTest;

    /// <summary>
    /// Looks past the <c>scopeSpans</c> property <paramref name="peek"/> stands on for a <c>resource</c> among the
    /// block's remaining properties, and reads the first one. <paramref name="peek"/> is a COPY of the reader — a struct
    /// over the whole body — so nothing of this moves the caller's; true when a resource was read. Run once per block
    /// (the caller's <c>lookedAhead</c>): a block of N <c>scopeSpans</c> keys and no resource, looked past at each, is
    /// N²/2 — some forty minutes of one core for 8 MiB of them, on the log road, before it was held to once.
    /// </summary>
    private static bool TryReadResourceAhead(Utf8JsonReader peek, ArrayBufferWriter<byte> resBuf, ref int resCount, ref BatchState st)
    {
        ResourceLookAheadsForTest++;
        peek.Skip();   // the scopeSpans value: the spans are the real reader's to assemble
        while (peek.Read() && peek.TokenType != JsonTokenType.EndObject)
        {
            if (peek.TokenType != JsonTokenType.PropertyName) { peek.Skip(); continue; }
            if (!JsonStringText.NameIs(ref peek, "resource"u8)) { peek.Skip(); continue; }
            if (!peek.Read() || peek.TokenType != JsonTokenType.StartObject) { peek.Skip(); continue; }   // null: not this one
            ReadResource(ref peek, resBuf, ref resCount, ref st);
            return true;
        }
        return false;
    }

    /// <summary>
    /// A JSON string value's text as VALID UTF-8, copied into <paramref name="scratch"/>: the raw
    /// bytes when they are unescaped and valid, else unescaped as the store keeps text
    /// (<see cref="JsonStringText"/>) — a <c>\u</c> escape of a lone surrogate becomes U+FFFD, where
    /// <c>GetString</c> threw and the receiver answered 400 with the batch's prefix already in the ring
    /// (#138 item 5; the log parser was given the same in round 5, H-E).
    /// </summary>
    private static int CaptureUtf8(ref Utf8JsonReader reader, ref byte[]? scratch)
    {
        // Both parsers build their reader over one span, so a value never spans segments; the GetString
        // road this once kept for that case threw on a lone surrogate, and was unreachable.
        System.Diagnostics.Debug.Assert(!reader.HasValueSequence, "the trace JSON reader is built over one span");
        var raw = reader.ValueSpan;
        if (!reader.ValueIsEscaped && System.Text.Unicode.Utf8.IsValid(raw))
        {
            if (scratch is null || scratch.Length < raw.Length) scratch = new byte[Math.Max(64, raw.Length)];
            raw.CopyTo(scratch);
            return raw.Length;
        }
        // Escaped, or holding bytes that are not UTF-8 (each three as U+FFFD): sized by a walk, then written.
        long need = JsonStringText.UnescapedLength(raw);
        if (scratch is null || scratch.Length < need) scratch = new byte[Math.Max(64, (int)need)];
        return JsonStringText.Unescape(raw, scratch);
    }

    /// <summary>
    /// Walks resource.attributes: captures <c>service.name</c> — the first entry whose value is a
    /// string, into <see cref="_tSvcBlock"/>, returning its length (-1: none), and kept out of the
    /// pairs, since it is the dedicated service column — and writes every other attribute into
    /// <paramref name="resBuf"/> as msgpack key + value pairs, counting them in
    /// <paramref name="resCount"/>.
    /// </summary>
    private static int ReadResourceAttributes(
        ref Utf8JsonReader reader, ArrayBufferWriter<byte> resBuf, ref int resCount)
    {
        int service = -1;
        var w = new MessagePackWriter(resBuf);
        // Promotion capture is span-level only — dummies for the shared AnyValue writer.
        SpanPromotion none = default;   // a RESOURCE attribute promotes nothing

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }
            if (JsonStringText.NameIs(ref reader, "attributes"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
            {
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); continue; }
                    bool isService = false, wroteKey = false, wroteValue = false, keyless = false;
                    // Held per ENTRY (its length in _tSvcEntry), adopted into _tSvcBlock once the entry closes: the
                    // first STRING-valued service.name in the list wins, as OtlpTraceMapper's
                    // ExtractServiceName and OtlpTraceProtoParser do. Within one entry the last
                    // stringValue still wins, because that is a duplicate JSON property and
                    // JsonSerializer — the oracle — overwrites on those.
                    int entryService = -1;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }
                        if (JsonStringText.NameIs(ref reader, "key"u8))
                        {
                            reader.Read();
                            if (reader.TokenType != JsonTokenType.String || isService || wroteKey) { reader.Skip(); continue; }   // one key a pair
                            isService = !WriteResourceKey(ref reader, ref w);
                            wroteKey  = !isService;
                        }
                        else if (JsonStringText.NameIs(ref reader, "value"u8))
                        {
                            if (!isService && !wroteKey && !keyless)
                            {
                                // Its key after it (#138), asked for once: no later value has one after it either.
                                keyless  = !TryWriteResourceKeyPastValue(in reader, ref w, out isService);
                                wroteKey = !keyless && !isService;
                            }
                            if (isService)
                            {
                                if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                                {
                                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                                    {
                                        if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }
                                        if (JsonStringText.NameIs(ref reader, "stringValue"u8))
                                        {
                                            reader.Read();
                                            if (reader.TokenType == JsonTokenType.String)
                                                entryService = CaptureUtf8(ref reader, ref _tSvcEntry);
                                        }
                                        else reader.Skip();
                                    }
                                }
                                else reader.Skip();
                            }
                            else if (wroteKey && !wroteValue)
                            {
                                if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                                    WriteAnyValue(ref reader, ref w, SpanKeyKind.Plain, ref none);
                                else
                                    w.WriteNil();
                                wroteValue = true;
                            }
                            else reader.Skip();
                        }
                        else reader.Skip();
                    }
                    if (wroteKey && !wroteValue) w.WriteNil();
                    if (wroteKey) resCount++;
                    if (isService && service < 0 && entryService >= 0)
                    {
                        if (_tSvcBlock is null || _tSvcBlock.Length < entryService) _tSvcBlock = new byte[Math.Max(64, entryService)];
                        _tSvcEntry.AsSpan(0, entryService).CopyTo(_tSvcBlock);
                        service = entryService;
                    }
                }
            }
            else reader.Skip();
        }
        w.Flush();
        return service;
    }

    /// <summary>The resource attribute key the reader is on, written — or, <c>service.name</c>, not written, and false.</summary>
    private static bool WriteResourceKey(ref Utf8JsonReader reader, ref MessagePackWriter w)
    {
        if (JsonStringText.NameIs(ref reader, "service.name"u8)) return false;
        WriteJsonStringToMsgpack(ref reader, ref w);
        return true;
    }

    /// <summary>
    /// The key of the pair whose <c>value</c> property the reader is on, when it comes after that value: as
    /// <see cref="WriteResourceKey"/> has it; false when the pair has none. The reader does not move.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool TryWriteResourceKeyPastValue(in Utf8JsonReader reader, ref MessagePackWriter w, out bool isService)
    {
        isService = false;
        var peek  = reader;
        if (!OtlpJsonKeyOrder.ToKeyPastValue(ref peek)) return false;
        isService = !WriteResourceKey(ref peek, ref w);
        return true;
    }

    // ── scopeSpans[] element ───────────────────────────────────────────────────
    private static void ParseScopeSpans(
        ref Utf8JsonReader reader,
        ArrayBufferWriter<byte> attrBuf, ArrayBufferWriter<byte> resBuf, int resCount,
        ArrayBufferWriter<byte> outBuf,
        ref BatchState st)
    {
        if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); return; }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }
            if (JsonStringText.NameIs(ref reader, "spans"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
            {
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    ParseSpan(ref reader, attrBuf, resBuf, resCount, outBuf, ref st);
            }
            else reader.Skip();
        }
    }

    // ── one span → one call of the sink ────────────────────────────────────────
    private static void ParseSpan(
        ref Utf8JsonReader reader,
        ArrayBufferWriter<byte> attrBuf, ArrayBufferWriter<byte> resBuf, int resCount,
        ArrayBufferWriter<byte> outBuf,
        ref BatchState st)
    {
        if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); return; }

        Span<byte> trHex = stackalloc byte[32];
        Span<byte> spHex = stackalloc byte[16];
        Span<byte> paHex = stackalloc byte[16];
        int trLen = 0, spLen = 0, paLen = 0;

        int     nameLen    = 0;            // the name, valid UTF-8, in _tName
        int     statusLen  = 0;            // the text of the status, valid UTF-8, in _tStatus
        int     kind       = 0;
        int     statusCode = 0;
        long    startNano  = 0, endNano = 0;

        attrBuf.ResetWrittenCount();
        var w = new MessagePackWriter(attrBuf);
        int   attrCount = 0;

        // Every promotion a span attribute makes, in one place shared with the protobuf parser —
        // see SpanPromotion for the two divergences this route was carrying.
        SpanPromotion promo = default;
        st.More = null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }

            if      (JsonStringText.NameIs(ref reader, "traceId"u8))           { reader.Read(); trLen = CopyFixed(ref reader, trHex); }
            else if (JsonStringText.NameIs(ref reader, "spanId"u8))            { reader.Read(); spLen = CopyFixed(ref reader, spHex); }
            else if (JsonStringText.NameIs(ref reader, "parentSpanId"u8))      { reader.Read(); paLen = CopyFixed(ref reader, paHex); }
            else if (JsonStringText.NameIs(ref reader, "name"u8))              { reader.Read(); if (reader.TokenType == JsonTokenType.String) nameLen = CaptureUtf8(ref reader, ref _tName); }
            else if (JsonStringText.NameIs(ref reader, "kind"u8))              { reader.Read(); reader.TryGetInt32(out kind); }
            else if (JsonStringText.NameIs(ref reader, "startTimeUnixNano"u8)) { reader.Read(); startNano = ReadUnixNano(ref reader); }
            else if (JsonStringText.NameIs(ref reader, "endTimeUnixNano"u8))   { reader.Read(); endNano   = ReadUnixNano(ref reader); }
            else if (JsonStringText.NameIs(ref reader, "status"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }
                        if (JsonStringText.NameIs(ref reader, "code"u8)) { reader.Read(); reader.TryGetInt32(out statusCode); }
                        else if (JsonStringText.NameIs(ref reader, "message"u8))
                        {
                            reader.Read();
                            if (reader.TokenType == JsonTokenType.String) statusLen = CaptureUtf8(ref reader, ref _tStatus);
                            else reader.Skip();
                        }
                        else reader.Skip();
                    }
                }
                else reader.Skip();
            }
            else if (JsonStringText.NameIs(ref reader, "attributes"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        if (WriteSpanKeyValue(ref reader, ref w, ref promo))
                            attrCount++;
                }
                else reader.Skip();
            }
            else if (JsonStringText.NameIs(ref reader, "events"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) ReadEvent(ref reader, ref st);
                else reader.Skip();
            }
            else if (JsonStringText.NameIs(ref reader, "links"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) ReadLink(ref reader, ref st);
                else reader.Skip();
            }
            else if (JsonStringText.NameIs(ref reader, "droppedEventsCount"u8)) More(ref st).SenderDroppedEvents = ReadCount(ref reader);
            else if (JsonStringText.NameIs(ref reader, "droppedLinksCount"u8))  More(ref st).SenderDroppedLinks  = ReadCount(ref reader);
            else
            {
                reader.Skip();
            }
        }
        w.Flush();

        // Same drop rules as the DOM mapper.
        if (trLen != 32 || !TraceIdHelper.TryParseTraceId(trHex, out ulong trHi, out ulong trLo)) return;
        if (spLen != 16 || !TraceIdHelper.TryParseSpanId(spHex, out ulong spRaw))                 return;
        if (kind == 3 /* CLIENT */ && promo.AmetoInternal)                                          return;

        SpanId parentId = default;
        if (paLen == 16 && TraceIdHelper.TryParseSpanId(paHex, out ulong paRaw))
            parentId = new SpanId(paRaw);

        // Final map = resource pairs first + span pairs after (span wins on collision).
        int totalAttrs = attrCount + resCount;
        ReadOnlySpan<byte> attrBytes = default;
        if (totalAttrs > 0)
        {
            outBuf.ResetWrittenCount();
            var ow = new MessagePackWriter(outBuf);
            ow.WriteMapHeader(totalAttrs);
            if (resCount > 0) ow.WriteRaw(resBuf.WrittenSpan);
            ow.WriteRaw(attrBuf.WrittenSpan);
            ow.Flush();
            attrBytes = outBuf.WrittenSpan;   // the sink copies it before the next span reuses the buffer
        }

        ReadOnlySpan<byte> more = default;
        if (st.More is not null || statusLen > 0) more = More(ref st).Finish(startNano, _tStatus.AsSpan(0, statusLen));

        // Interned at the block's FIRST span, once: every later span of the block reuses the index.
        if (st.ServiceIdx == ServiceNotInterned) st.ServiceIdx = st.Sink.InternService(st.Service);

        bool taken = st.Sink.TryIngestRaw(
            new TraceId(trHi, trLo),
            new SpanId(spRaw),
            parentId,
            startNano,
            endNano > startNano ? endNano - startNano : 0,
            _tName.AsSpan(0, nameLen),
            st.ServiceIdx,
            st.Service,
            (SpanKind)(kind & 0x07),
            statusCode switch { 1 => SpanStatusCode.Ok, 2 => SpanStatusCode.Error, _ => SpanStatusCode.Unset },
            promo.HttpStatus,
            attrBytes,
            resCount > 0 ? resBuf.WrittenCount : 0,
            more);

        if (taken) st.Ingested++;
        else       st.Refused++;
    }

    // ── What a span has besides its attributes ─────────────────────────────────

    /// <summary>What the events, the links and the status text of this span go to. A span with none of them never asks.</summary>
    private static SpanMoreBuilder More(ref BatchState st) => st.More ??= SpanMoreBuilder.OfNewSpan();

    /// <summary>One event. Its attributes are written like the span's own, and promote nothing: a status in them is that of something else.</summary>
    private static void ReadEvent(ref Utf8JsonReader reader, ref BatchState st)
    {
        if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); return; }

        SpanMoreBuilder more = More(ref st);
        long time       = 0;
        int  nameLen    = 0;               // in _tEvent
        int  attributes = 0;

        var w = new MessagePackWriter(more.Attributes());
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }

            if (JsonStringText.NameIs(ref reader, "timeUnixNano"u8))
            {
                reader.Read();
                if (reader.TokenType is JsonTokenType.String or JsonTokenType.Number) time = ReadUnixNano(ref reader);
                else reader.Skip();
            }
            else if (JsonStringText.NameIs(ref reader, "name"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.String) nameLen = CaptureUtf8(ref reader, ref _tEvent);
                else reader.Skip();
            }
            else if (JsonStringText.NameIs(ref reader, "attributes"u8)) attributes += WriteAttributes(ref reader, ref w);
            else reader.Skip();
        }
        w.Flush();
        more.Event(time, _tEvent.AsSpan(0, nameLen), attributes);
    }

    /// <summary>One link. One whose ids are not ids leads nowhere, and is left out.</summary>
    private static void ReadLink(ref Utf8JsonReader reader, ref BatchState st)
    {
        if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); return; }

        SpanMoreBuilder more = More(ref st);
        Span<byte> trHex = stackalloc byte[32];
        Span<byte> spHex = stackalloc byte[16];
        int trLen = 0, spLen = 0, attributes = 0;

        var w = new MessagePackWriter(more.Attributes());
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }

            if      (JsonStringText.NameIs(ref reader, "traceId"u8))    { reader.Read(); trLen = CopyFixed(ref reader, trHex); reader.Skip(); }
            else if (JsonStringText.NameIs(ref reader, "spanId"u8))     { reader.Read(); spLen = CopyFixed(ref reader, spHex); reader.Skip(); }
            else if (JsonStringText.NameIs(ref reader, "attributes"u8)) attributes += WriteAttributes(ref reader, ref w);
            else reader.Skip();
        }
        w.Flush();
        if (trLen == 32 && TraceIdHelper.TryParseTraceId(trHex, out ulong hi, out ulong lo) &&
            spLen == 16 && TraceIdHelper.TryParseSpanId(spHex, out ulong id))
            more.Link(new TraceId(hi, lo), new SpanId(id), attributes);
        else
            more.LeaveOutLink();
    }

    /// <summary>The attributes of an event or a link, the reader on their name; says how many pairs were written.</summary>
    private static int WriteAttributes(ref Utf8JsonReader reader, ref MessagePackWriter w)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) { reader.Skip(); return 0; }
        SpanPromotion none = default;
        int count = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            if (WriteSpanKeyValue(ref reader, ref w, ref none)) count++;
        return count;
    }

    /// <summary>A count, the reader on its name: a number, or the text of one. Anything else is none.</summary>
    private static uint ReadCount(ref Utf8JsonReader reader)
    {
        reader.Read();
        long count = 0;
        if      (reader.TokenType == JsonTokenType.Number) reader.TryGetInt64(out count);
        else if (reader.TokenType == JsonTokenType.String) JsonStringText.TryReadInt64(ref reader, out count);
        else reader.Skip();
        return (uint)Math.Clamp(count, 0, uint.MaxValue);
    }

    // ── span attribute KeyValue with promotion hooks ───────────────────────────

    /// <summary>
    /// Writes one <c>{ "key": …, "value": { AnyValue } }</c> pair as msgpack key + value,
    /// capturing the promoted HTTP status code and the "targets Ameto's own endpoints"
    /// URL check along the way (both old and new semconv key names, like the DOM mapper).
    /// One pair: a second <c>key</c> or <c>value</c> in the same KeyValue (not OTLP) is skipped — written,
    /// it left a map whose count no longer matched it.
    /// </summary>
    private static bool WriteSpanKeyValue(
        ref Utf8JsonReader reader, ref MessagePackWriter w,
        ref SpanPromotion promo, int depth = 0)
    {
        if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); return false; }

        bool wroteKey = false, wroteValue = false, keyless = false;
        var  keyKind  = SpanKeyKind.Plain;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }

            if (JsonStringText.NameIs(ref reader, "key"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.String && !wroteKey)
                {
                    keyKind  = WriteSpanKey(ref reader, ref w);
                    wroteKey = true;
                }
                else reader.Skip();
            }
            else if (JsonStringText.NameIs(ref reader, "value"u8))
            {
                if (wroteValue || keyless) { reader.Skip(); continue; }   // a second value, or one with no key
                if (!wroteKey)
                {
                    wroteKey = TryWriteSpanKeyPastValue(in reader, ref w, out keyKind);
                    keyless  = !wroteKey;   // asked once: no later value has a key after it either
                    if (keyless) { reader.Skip(); continue; }
                }
                if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                    WriteAnyValue(ref reader, ref w, keyKind, ref promo, depth);
                else
                    w.WriteNil();
                wroteValue = true;
            }
            else reader.Skip();
        }

        if (wroteKey && !wroteValue) w.WriteNil();
        return wroteKey;
    }

    /// <summary>The span attribute key the reader is on, written; returns what it promotes.</summary>
    private static SpanKeyKind WriteSpanKey(ref Utf8JsonReader reader, ref MessagePackWriter w)
    {
        // THE SHARED LIST, over the reader's own UTF-8 bytes. An escaped key
        // (http.url) is unescaped into a stack buffer first, because
        // ValueTextEquals — which this replaces — did compare the unescaped form and
        // dropping that would quietly stop promoting such a key.
        var kind = reader.ValueIsEscaped
            ? KindOfEscapedKey(ref reader)
            : SpanPromotion.KindOf(reader.ValueSpan);
        WriteJsonStringToMsgpack(ref reader, ref w);
        return kind;
    }

    /// <summary>
    /// The key of the pair whose <c>value</c> property the reader is on, when it comes after that value: written, and
    /// what it promotes; false when the pair has none. The reader does not move, and reads the value next. The copy that
    /// does is made HERE, in a frame of its own: a parameter by value is the caller's to copy, and the caller is every
    /// attribute, at every level.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool TryWriteSpanKeyPastValue(in Utf8JsonReader reader, ref MessagePackWriter w, out SpanKeyKind keyKind)
    {
        keyKind  = SpanKeyKind.Plain;
        var peek = reader;
        if (!OtlpJsonKeyOrder.ToKeyPastValue(ref peek)) return false;
        keyKind = WriteSpanKey(ref peek, ref w);
        return true;
    }

    // ── AnyValue → msgpack (with promotion capture) ────────────────────────────

    /// <summary>
    /// One AnyValue → one msgpack value, whatever it holds: the count in the map's header is of pairs, and a pair of no
    /// value, or of two, leaves a map that does not read — stored as nil, so that the span loses every attribute it has.
    /// The first case of the oneof that is set decides; a second (not OTLP) is skipped, and a <c>null</c> sets none. A member that is not what its name says is
    /// the one value lost, nil, and not a request refused.
    /// </summary>
    private static void WriteAnyValue(
        ref Utf8JsonReader reader, ref MessagePackWriter w,
        SpanKeyKind keyKind, ref SpanPromotion promo, int depth = 0)
    {
        bool wrote = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }
            if (wrote) { reader.Skip(); continue; }

            if (JsonStringText.NameIs(ref reader, "stringValue"u8))
            {
                if (!JsonStringText.MoveToValue(ref reader)) continue;
                CaptureString(ref reader, keyKind, ref promo);
                WriteJsonStringToMsgpack(ref reader, ref w);
                wrote = true;
            }
            else if (JsonStringText.NameIs(ref reader, "intValue"u8))
            {
                if (!JsonStringText.MoveToValue(ref reader)) continue;
                CaptureAndWriteInt(ref reader, ref w, keyKind, ref promo);
                wrote = true;
            }
            else if (JsonStringText.NameIs(ref reader, "boolValue"u8))
            {
                if (!JsonStringText.MoveToValue(ref reader)) continue;
                if (reader.TokenType is JsonTokenType.True or JsonTokenType.False) w.Write(reader.TokenType == JsonTokenType.True);
                else w.WriteNil();
                wrote = true;
            }
            else if (JsonStringText.NameIs(ref reader, "doubleValue"u8))
            {
                if (!JsonStringText.MoveToValue(ref reader)) continue;
                WriteDouble(ref reader, ref w);
                wrote = true;
            }
            else if (JsonStringText.NameIs(ref reader, "arrayValue"u8))
            {
                if (!JsonStringText.MoveToValue(ref reader)) continue;
                if (reader.TokenType == JsonTokenType.StartObject)
                    WriteArrayValue(ref reader, ref w, depth);
                else w.WriteArrayHeader(0);
                wrote = true;
            }
            else if (JsonStringText.NameIs(ref reader, "kvlistValue"u8))
            {
                if (!JsonStringText.MoveToValue(ref reader)) continue;
                if (reader.TokenType == JsonTokenType.StartObject)
                    WriteKvlistValue(ref reader, ref w, depth);
                else w.WriteMapHeader(0);
                wrote = true;
            }
            reader.Skip();   // what an unknown member holds, or an object or an array where another kind belongs, whole
        }
        if (!wrote) w.WriteNil();
    }

    /// <summary>
    /// An escaped attribute key, unescaped far enough to classify. The longest promoted key is
    /// <c>http.response.status_code</c> at 25 bytes, and unescaping only ever SHORTENS, so a
    /// key whose escaped form is already past the buffer cannot become one of them.
    ///
    /// <para>Its own method so the stack buffer is in the frame of a call that takes this branch,
    /// which no conformant exporter ever does, rather than in every attribute's frame.</para>
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static SpanKeyKind KindOfEscapedKey(ref Utf8JsonReader reader)
    {
        const int MaxEscapedKeyBytes = 256;   // 25 bytes of key is at most 150 as \uXXXX

        if (reader.ValueSpan.Length > MaxEscapedKeyBytes) return SpanKeyKind.Plain;

        // A key that outgrows the buffer once unescaped (bytes that are not UTF-8, three for one) is not ours.
        Span<byte> tmp = stackalloc byte[MaxEscapedKeyBytes];
        return JsonStringText.TryUnescape(reader.ValueSpan, tmp, out int len) ? SpanPromotion.KindOf(tmp[..len]) : SpanKeyKind.Plain;
    }

    /// <summary>
    /// <c>intValue</c> — WHICH ARRIVES AS A STRING, and a string is whatever the exporter put in
    /// it. proto3 JSON writes every 64-bit field as a quoted decimal, so this is the ordinary
    /// shape, not the exotic one; the bare-number branch is the courtesy.
    ///
    /// <para><b>The whole text or nothing</b>, which is what the other two routes already do:
    /// <see cref="SpanPromotion.Capture(SpanKeyKind, ReadOnlySpan{byte})"/> demands
    /// <c>consumed == length</c>, and the DOM mapper's <c>short.TryParse</c> / <c>long.TryParse</c>
    /// refuse a trailing remainder outright. This branch discarded BOTH of
    /// <see cref="Utf8Parser"/>'s answers — the success flag and the count — and captured the
    /// <c>out</c> value regardless, so <c>{"intValue":"abc"}</c> under
    /// <c>http.response.status_code</c> promoted 0 and, being the new key, LATCHED it: a later,
    /// valid status on the same span could no longer be promoted, while protobuf and the DOM both
    /// returned it. <c>"200abc"</c> promoted 200 for the same reason.</para>
    ///
    /// <para>The map value follows the same answer, because the mapper is what OTLP/JSON is held
    /// to and its <c>WriteAnyValue</c> falls through to nil when <c>long.TryParse</c> says no —
    /// writing the 0 or the 200 that failed the test would put a number in the blob that the span
    /// never carried.</para>
    /// </summary>
    private static void CaptureAndWriteInt(
        ref Utf8JsonReader reader, ref MessagePackWriter w,
        SpanKeyKind keyKind, ref SpanPromotion promo)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            if (!JsonStringText.TryReadInt64(ref reader, out long parsed))
            {
                w.WriteNil();   // not an int64 — the DOM mapper writes nil here too
                return;
            }
            promo.Capture(keyKind, parsed);
            w.Write(parsed);
            return;
        }

        // A bare JSON number, when it is an int64. Anything else is nil, as above: TryGetInt64 THROWS on a token that is
        // not a number — the whole request was answered 400 for a true in one attribute — and leaves 0 for 1.5.
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out long v))
        {
            w.WriteNil();
            return;
        }
        promo.Capture(keyKind, v);
        w.Write(v);
    }

    /// <summary>
    /// <c>doubleValue</c>: a JSON number, or the text of one. proto3 JSON writes <c>"NaN"</c>, <c>"Infinity"</c> and
    /// <c>"-Infinity"</c> as strings, JSON having no number for them, and lets a reader take any other double quoted;
    /// <see cref="Utf8JsonReader.TryGetDouble"/> throws on a string, so one such attribute cost the request a 400.
    /// Anything else is nil.
    /// </summary>
    private static void WriteDouble(ref Utf8JsonReader reader, ref MessagePackWriter w)
    {
        double value = 0;
        bool   read  = reader.TokenType == JsonTokenType.Number ? reader.TryGetDouble(out value)
                     : reader.TokenType == JsonTokenType.String && JsonStringText.TryReadDouble(ref reader, out value);
        if (read) w.Write(value);
        else      w.WriteNil();
    }

    /// <summary>String value of a promoted key: parse the HTTP status / run the URL check.</summary>
    private static void CaptureString(
        ref Utf8JsonReader reader, SpanKeyKind keyKind,
        ref SpanPromotion promo)
    {
        if (reader.TokenType != JsonTokenType.String || keyKind == SpanKeyKind.Plain) return;

        // Unescaped is the ordinary case for both a status and a URL, and the reader's own bytes
        // go straight to the shared rule. The escape branch is the one that has to make a copy,
        // because the rule reads UTF-8 and an escaped value is not yet UTF-8.
        if (!reader.ValueIsEscaped) { promo.Capture(keyKind, reader.ValueSpan); return; }
        if (keyKind == SpanKeyKind.Url && promo.AmetoInternal) return;   // already decided
        CaptureEscapedString(ref reader, keyKind, ref promo);
    }

    /// <summary>
    /// The escaped case, whose buffer is a <c>stackalloc</c> — sized at the longest URL the
    /// matcher will look at at all, which also comfortably holds any numeric status. An escaped
    /// value longer than that can still unescape to something shorter (<c>&amp;#65;</c> is six
    /// bytes for one), so the long case keeps a pooled buffer rather than being skipped.
    ///
    /// <para>Separate method so the stack buffer is only in the frame of a call that takes this
    /// branch, not in every frame of a deeply nested value.</para>
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void CaptureEscapedString(
        ref Utf8JsonReader reader, SpanKeyKind keyKind, ref SpanPromotion promo)
    {
        // Captured only when the whole text fits its buffer: one that outgrows it (bytes that are not
        // UTF-8, three for one) is past what the matcher looks at anyway, and is not captured cut.
        int max = reader.ValueSpan.Length;
        if (max <= MaxMatchableUrlBytes)
        {
            Span<byte> tmp = stackalloc byte[MaxMatchableUrlBytes];
            if (JsonStringText.TryUnescape(reader.ValueSpan, tmp, out int len)) promo.Capture(keyKind, tmp[..len]);
            return;
        }

        byte[] rented = LargeArrayPool<byte>.Shared.Rent(max);
        try
        {
            if (JsonStringText.TryUnescape(reader.ValueSpan, rented, out int n)) promo.Capture(keyKind, rented.AsSpan(0, n));
        }
        finally
        {
            LargeArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// The longest URL <see cref="AmetoIngestEndpoints.Matches(ReadOnlySpan{byte})"/> compares;
    /// it refuses anything longer outright. <see cref="SpanPromotion.MaxMatchableUrlBytes"/> is
    /// where that fact lives now, for both parsers.
    /// </summary>
    private const int MaxMatchableUrlBytes = SpanPromotion.MaxMatchableUrlBytes;

    // ── Nested array / kvlist (no promotion inside) ────────────────────────────

    /// <summary>
    /// ArrayValue → msgpack array. One with no <c>values</c> is the EMPTY array: proto3 JSON leaves an empty repeated
    /// field out, so <c>{"arrayValue":{}}</c> is how a conformant exporter writes it, and protobuf stores the same. It
    /// was no value at all, and the map lost its count.
    /// </summary>
    private static void WriteArrayValue(ref Utf8JsonReader reader, ref MessagePackWriter w, int depth)
    {
        bool header = false;
        SpanPromotion none = default;   // a nested value promotes nothing
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }
            if (JsonStringText.NameIs(ref reader, "values"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
            {
                if (header) { reader.Skip(); continue; }   // a second "values" (not OTLP): the first is the array

                var tmp = NestBuffer(depth);
                var tw  = new MessagePackWriter(tmp);
                int n = 0;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType == JsonTokenType.StartObject)
                    {
                        WriteAnyValue(ref reader, ref tw, SpanKeyKind.Plain, ref none, depth + 1);
                        n++;
                    }
                    else reader.Skip();
                }
                tw.Flush();
                w.WriteArrayHeader(n);
                w.WriteRaw(tmp.WrittenSpan);
                ReleaseNestBuffer(depth);
                header = true;
            }
            else reader.Skip();
        }
        if (!header) w.WriteArrayHeader(0);
    }

    /// <summary>KvlistValue → msgpack map; one with no <c>values</c> is the empty map, as <see cref="WriteArrayValue"/> has it.</summary>
    private static void WriteKvlistValue(ref Utf8JsonReader reader, ref MessagePackWriter w, int depth)
    {
        bool header = false;
        SpanPromotion none = default;   // a nested kvlist entry promotes nothing
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }
            if (JsonStringText.NameIs(ref reader, "values"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
            {
                if (header) { reader.Skip(); continue; }

                var tmp = NestBuffer(depth);
                var tw  = new MessagePackWriter(tmp);
                int n = 0;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    if (WriteSpanKeyValue(ref reader, ref tw, ref none, depth + 1)) n++;
                tw.Flush();
                w.WriteMapHeader(n);
                w.WriteRaw(tmp.WrittenSpan);
                ReleaseNestBuffer(depth);
                header = true;
            }
            else reader.Skip();
        }
        if (!header) w.WriteMapHeader(0);
    }

    // ── Small helpers ──────────────────────────────────────────────────────────

    /// <summary>
    /// Writes the current JSON string token to msgpack as a str, unescaping if needed.
    ///
    /// <para>The unescape buffer is the per-thread scratch, not a pooled rent: renting and
    /// returning per escaped key or value is two interlocked operations and a bucket walk for a
    /// buffer whose life ends four lines later. Anything past <see cref="MaxKeptEscapeScratch"/>,
    /// or that outgrows the scratch once unescaped, is measured and written straight into the map,
    /// so one enormous attribute cannot pin a large array to a request thread.</para>
    ///
    /// <para>The scratch is an array rather than a <c>stackalloc</c> because
    /// <see cref="MessagePackWriter"/> is a ref struct taken by ref, so ref-safety has to assume
    /// a span handed to it could be stored in it and refuses a stack buffer outright.</para>
    /// </summary>
    private static void WriteJsonStringToMsgpack(ref Utf8JsonReader reader, ref MessagePackWriter w)
    {
        if (reader.TokenType != JsonTokenType.String) { w.WriteNil(); return; }
        var raw = reader.ValueSpan;
        if (!reader.ValueIsEscaped) { w.WriteString(raw); return; }

        // An escape only shortens a text, but a byte beside it that is not UTF-8 is stored as U+FFFD,
        // three for one — the reader does not validate UTF-8 (CopyString threw on such text) — so the
        // escaped length does not bound the result. One pass at the escaped length, which fits every
        // valid text; a text that did not fit is measured and written straight into the map (the log
        // parser's WriteString shape). Sized at the escaped length alone, such a text was stored cut
        // wherever the scratch's slack happened to end (#138 review).
        if (raw.Length <= MaxKeptEscapeScratch)
        {
            byte[] scratch = EscapeScratch(raw.Length);
            if (JsonStringText.TryUnescape(raw, scratch, out int len)) { w.WriteString(scratch.AsSpan(0, len)); return; }
        }
        int need = (int)JsonStringText.UnescapedLength(raw);   // at most 3 × MaxOtlpBatchBytes
        w.WriteStringHeader(need);
        w.Advance(JsonStringText.Unescape(raw, w.GetSpan(need)));
    }

    /// <summary>
    /// Copies the current string token (unescaped) into a fixed span; returns length (0 if it doesn't
    /// fit, once unescaped — bytes that are not UTF-8 grow three for one).
    /// </summary>
    private static int CopyFixed(ref Utf8JsonReader reader, scoped Span<byte> dest)
    {
        if (reader.TokenType != JsonTokenType.String) return 0;
        if (reader.ValueSpan.Length > dest.Length) return 0;
        if (!reader.ValueIsEscaped)
        {
            reader.ValueSpan.CopyTo(dest);
            return reader.ValueSpan.Length;
        }
        return JsonStringText.TryUnescape(reader.ValueSpan, dest, out int n) ? n : 0;
    }

    /// <summary>uint64 nano timestamp — OTLP encodes it as a JSON string; tolerate a raw number.</summary>
    private static long ReadUnixNano(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String)
            return Utf8Parser.TryParse(reader.ValueSpan, out long v, out _) ? v : 0;
        return reader.TryGetInt64(out long n) ? n : 0;
    }
}
