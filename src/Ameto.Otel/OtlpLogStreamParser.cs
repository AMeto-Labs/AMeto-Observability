using System.Buffers;
using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using MessagePack;
using Ameto.Core;
using Ameto.Ingestion;

namespace Ameto.Otel;

/// <summary>
/// Zero-alloc streaming parser for OTLP <c>ExportLogsServiceRequest</c> JSON. Walks the body
/// with a forward-only <see cref="Utf8JsonReader"/> and writes each log record (header +
/// msgpack properties) straight into a log batch via
/// <see cref="IOtlpLogSink.TryIngestRaw(long, byte, ReadOnlySpan{byte}, ReadOnlySpan{byte}, ulong, ulong, ulong, ReadOnlySpan{byte})"/> — never materialising the OTLP object graph,
/// per-record <c>LogEvent</c>s, or per-attribute strings. Replaces the reflection-based
/// <c>JsonSerializer.Deserialize&lt;ExportLogsServiceRequest&gt;</c> + <c>OtlpLogMapper.Map</c>
/// path that dominated GC pressure above ~60k events/s.
///
/// Reads the standard OTLP document order in one pass (a resourceLogs' <c>resource</c> precedes its
/// <c>scopeLogs</c>; a KeyValue's <c>key</c> precedes its <c>value</c>) — what every conformant
/// exporter writes. The order of an object's members means nothing in JSON, so what comes the other way
/// round is looked for ahead, on a copy of the reader (#138): a <c>resource</c> after the block's scopes,
/// once per block, and a <c>key</c> after its value, once per pair (<see cref="OtlpJsonKeyOrder"/>).
/// A nested array or kvlist value is counted on a copy of the reader and then written in place, so
/// nothing is buffered for it.
///
/// <para>The resource's <c>service.name</c> becomes the event's <c>@service</c> header and
/// leaves the property map, exactly as the mapper and the protobuf parser do it — see
/// <see cref="ServiceCapture"/>.</para>
///
/// <para><b>What a record's map would take is counted before it is written</b> (<see cref="Room"/>,
/// round-5 review H-E), as the protobuf parser counts it: exactly, and once the map is past the
/// sink's limit nothing more of it is written — the record is refused unassembled. Attribute values
/// used to be written whole into the scratch, and an escaped one first unescaped into a rent as long
/// as the value: one 7.9 MB attribute took 7.9 MB of scratch (16.3 MB with one escape) against a
/// 2.1 MB charge, and sixteen such requests held 233 MiB the in-flight bound never saw. Escaped
/// strings are unescaped straight into the map now; a template's unescaped copy, which can be as
/// long as the body, is counted against the batch before it is taken
/// (<see cref="IOtlpLogSink.ChargeScratch"/>); a service name is copied no further than the sink
/// keeps it.</para>
///
/// <para><b>Text is stored as the protobuf parser stores it</b> (round-5 L-10): a sequence that is
/// not UTF-8 — raw in the body, or a lone surrogate escape — becomes U+FFFD. Raw invalid bytes were
/// stored as they came, and an escape beside them, or a lone surrogate escape, threw out of the
/// parse part way through the batch, with its prefix already staged.</para>
/// </summary>
public static class OtlpLogStreamParser
{
    // Reused across requests on the same request thread (one request per thread at a time)
    // so a batch allocates no msgpack scratch — the whole point of the streaming path.
    [ThreadStatic] private static ArrayBufferWriter<byte>? _tRes;
    [ThreadStatic] private static ArrayBufferWriter<byte>? _tRec;
    [ThreadStatic] private static ArrayBufferWriter<byte>? _tOut;

    /// <summary>Scratch a request grew past this is let go at its end rather than kept on the thread.</summary>
    private const int KeepScratchBytes = 1 << 20;

    /// <summary>
    /// A template whose JSON string carries escapes is unescaped here when it fits: long enough for a
    /// message, a path or a stack frame. A longer one takes an array of its own, counted against the
    /// batch (<see cref="TemplateScratch"/>). A template with no escape is read where it lies.
    /// </summary>
    private const int TemplateScratchBytes = 4096;

    public static (int Ingested, int Dropped) Parse(ReadOnlySpan<byte> json, IOtlpLogSink sink)
    {
        var reader = new Utf8JsonReader(json, isFinalBlock: true, state: default);

        // Thread-reused scratch, reset per resource/record.
        var resBuf = _tRes ??= new ArrayBufferWriter<byte>(4096);   // resource attrs (msgpack KV pairs)
        var recBuf = _tRec ??= new ArrayBufferWriter<byte>(8192);   // record attrs + @tr/@sp (msgpack KV pairs)
        var outBuf = _tOut ??= new ArrayBufferWriter<byte>(8192);   // assembled map: header + resBuf + recBuf
        resBuf.ResetWrittenCount(); recBuf.ResetWrittenCount(); outBuf.ResetWrittenCount();

        var map  = new MapBudget { Limit = sink.MaxEventPayloadBytes };
        // The resource's service.name, captured per resource, no further than the sink keeps it; its
        // buffer grows (rent, then return) for a long name, so the one to give back is whatever it holds
        // when the parse ends.
        var svc  = new ServiceCapture { Buf = LargeArrayPool<byte>.Shared.Rent(256), Max = ServiceCaptureBytes(sink.MaxServiceNameBytes) };
        var tmpl = new TemplateScratch { Small = LargeArrayPool<byte>.Shared.Rent(TemplateScratchBytes) };
        byte[] trBuf = LargeArrayPool<byte>.Shared.Rent(32);    // traceId bytes (per record)
        byte[] spBuf = LargeArrayPool<byte>.Shared.Rent(16);    // spanId bytes (per record)

        int ingested = 0, dropped = 0;
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return (0, 0);

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType == JsonTokenType.PropertyName &&
                    JsonStringText.NameIs(ref reader, "resourceLogs"u8) &&
                    reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        ParseResourceLogs(ref reader, sink, resBuf, recBuf, outBuf, ref map,
                            ref svc, ref tmpl, trBuf, spBuf, ref ingested, ref dropped);
                }
                else
                {
                    reader.Skip();
                }
            }

            return (ingested, dropped);
        }
        finally
        {
            // IN A FINALLY for the reason the protobuf parser states: this parser hands records
            // over as it walks, so a malformed tail throws out of the reader with the prefix
            // already in the sink, and a sink that acts on the notification must hear it then too.
            if (ingested > 0) sink.NotifyBatchEnqueued();

            LargeArrayPool<byte>.Shared.Return(svc.Buf);
            LargeArrayPool<byte>.Shared.Return(tmpl.Small);
            // The large template scratch is the GC's; what it was counted at goes back. A negative
            // count never throws.
            if (tmpl.Charged > 0) sink.ChargeScratch(-tmpl.Charged);
            LargeArrayPool<byte>.Shared.Return(trBuf);
            LargeArrayPool<byte>.Shared.Return(spBuf);

            // Scratch a request grew past this is let go, not kept on the thread for the next one
            // (see the protobuf parser).
            if (_tRes is { Capacity: > KeepScratchBytes }) _tRes = null;
            if (_tRec is { Capacity: > KeepScratchBytes }) _tRec = null;
            if (_tOut is { Capacity: > KeepScratchBytes }) _tOut = null;
        }
    }

    // ── What the map being built would take ─────────────────────────────────────

    /// <summary>
    /// The property map being built, counted as the protobuf parser counts it (its <c>ParseState</c>):
    /// every byte the writes below would put into it, written or not.
    /// </summary>
    private struct MapBudget
    {
        /// <summary>The sink's limit on a record's property map (<see cref="IOtlpLogSink.MaxEventPayloadBytes"/>).</summary>
        public long Limit;
        /// <summary>Bytes of the map already in another buffer: the resource's, while a record's attributes are written.</summary>
        public long Base;
        /// <summary>Bytes counted into the buffer being written — all of them, written or not once <see cref="Over"/>.</summary>
        public long Bytes;
        /// <summary>The map passed <see cref="Limit"/>: nothing more is written into the buffer, only counted.</summary>
        public bool Over;
        /// <summary>The resource's attribute bytes, and whether they alone passed the limit.</summary>
        public long ResBytes;
        public bool ResOver;
    }

    /// <summary>
    /// Counts <paramref name="bytes"/> more of the property map being built; false once the map —
    /// with what is already in another buffer (<see cref="MapBudget.Base"/>) — passes the sink's
    /// limit: the caller then writes nothing more of it, and the record is refused as oversized
    /// before it is assembled. Everything is still counted, for the size the drop reports.
    /// </summary>
    private static bool Room(ref MapBudget map, long bytes)
    {
        map.Bytes += bytes;
        if (!map.Over && map.Base + map.Bytes > map.Limit) map.Over = true;
        return !map.Over;
    }

    // ── resourceLogs[] element ─────────────────────────────────────────────────
    private static void ParseResourceLogs(
        ref Utf8JsonReader reader, IOtlpLogSink sink,
        ArrayBufferWriter<byte> resBuf, ArrayBufferWriter<byte> recBuf, ArrayBufferWriter<byte> outBuf, ref MapBudget map,
        ref ServiceCapture svc, ref TemplateScratch tmpl, byte[] trBuf, byte[] spBuf,
        ref int ingested, ref int dropped)
    {
        if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); return; }

        resBuf.ResetWrittenCount();
        int resKeyCount = 0;
        svc.Len  = 0;       // >0 ⇒ this resource's service.name is in svc.Buf
        svc.Seen = false;
        // The service name is a property of THIS resource, shared by every record under it:
        // intern it once here instead of re-hashing the same bytes per record.
        int svcIdx      = -1;
        // A resource with no attributes adds nothing to its records' maps.
        map.ResBytes = 0;
        map.ResOver  = false;
        // The block's first "resource" was read AHEAD of its scopes, on a copy of the reader (below), and
        // the real reader skips it when it gets there.
        bool resourceReadAhead = false;
        bool resourceSeen      = false;
        // ONCE PER BLOCK. The look-ahead walks the rest of the block, and the rest after any later "scopeLogs"
        // key is part of what it walked, so a second look-ahead can find nothing new. Run per key, a block of
        // N such keys and no resource (JSON allows the duplicates; OTLP does not send them) cost N²/2: 64 000
        // keys took 28 s, and an 8 MiB body — 16 KB gzipped — about forty minutes of one core, with its
        // inflate slot held the while (#138 review).
        bool lookedAhead = false;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }

            if (JsonStringText.NameIs(ref reader, "resource"u8))
            {
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                    reader.Skip();
                else if (resourceReadAhead)
                {
                    // Already in resBuf, from the look-ahead: skipped, once. A further "resource" key
                    // still merges, as the twice-given case below always did.
                    resourceReadAhead = false;
                    reader.Skip();
                }
                else
                {
                    // Counted as they are written, ONE budget for every resource of the block: past the
                    // limit they stop being written, and every record under them is refused unassembled. A
                    // "resource" key given twice (not OTLP, but JSON) adds its attributes to the first's —
                    // resBuf holds both, as the protobuf parser merges a resource field given twice — so it
                    // is counted on from the first's, never from zero (round-6 review R5-M8). Counted from
                    // zero, a record was assembled past the limit, or with a map cut part way that the store
                    // answered 200 for and gave back with no properties.
                    ParseResource(ref reader, sink, resBuf, ref resKeyCount, ref svc, ref map, ref svcIdx);
                    resourceSeen = true;
                }
            }
            else if (JsonStringText.NameIs(ref reader, "scopeLogs"u8))
            {
                // A RESOURCE AFTER THE SCOPES (#138 item 2). The block is read in one pass, and the records
                // of a scope are assembled as they are read, with whatever resource attributes are in
                // resBuf by then: a block whose "resource" came after its "scopeLogs" stored its records
                // without the resource's attributes and without service.name — nothing lost, the service
                // silently gone. Every encoder by the specification (protojson, the Collector, the SDKs)
                // writes the resource first, and so does alphabetical order; protobuf has no field order
                // to get wrong. So before the first record of a block that began with its scopes is
                // assembled, the resource is looked for ahead, on a copy of the reader — a checkpoint, as
                // TryCaptureService uses one — and read from there; the real reader skips it later.
                if (!resourceSeen && !lookedAhead)
                {
                    lookedAhead = true;
                    if (TryReadResourceAhead(reader, sink, resBuf, ref resKeyCount, ref svc, ref map, ref svcIdx))
                    {
                        resourceSeen      = true;
                        resourceReadAhead = true;
                    }
                }

                if (reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        ParseScopeLogs(ref reader, sink, resBuf, resKeyCount, svc.Buf, svc.Len, svcIdx,
                            recBuf, outBuf, ref map, ref tmpl, trBuf, spBuf, ref ingested, ref dropped);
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
    /// <paramref name="resBuf"/> under the block's one budget, its <c>service.name</c> captured and interned.
    /// </summary>
    private static void ParseResource(
        ref Utf8JsonReader reader, IOtlpLogSink sink, ArrayBufferWriter<byte> resBuf, ref int resKeyCount,
        ref ServiceCapture svc, ref MapBudget map, ref int svcIdx)
    {
        map.Base  = 0;
        map.Bytes = map.ResBytes;
        map.Over  = map.ResOver;
        ParseResourceAttributes(ref reader, resBuf, ref resKeyCount, ref svc, ref map);
        map.ResBytes = map.Bytes;
        map.ResOver  = map.Over;
        svcIdx = svc.Len > 0 ? sink.InternService(svc.Buf.AsSpan(0, svc.Len)) : -1;
    }

    /// <summary>Test hook: look-aheads run on this thread — one per block at most, whatever the block holds.</summary>
    [ThreadStatic] internal static int ResourceLookAheadsForTest;

    /// <summary>
    /// Looks past the <c>scopeLogs</c> property <paramref name="peek"/> stands on for a <c>resource</c>
    /// among the block's remaining properties, and reads the first one it finds through
    /// <see cref="ParseResource"/>. <paramref name="peek"/> is a COPY of the reader — a struct over the
    /// whole body — so nothing of this moves the caller's reader; true when a resource was read. Run
    /// once per block (the caller's <c>lookedAhead</c>): it walks the rest of the block.
    /// </summary>
    private static bool TryReadResourceAhead(
        Utf8JsonReader peek, IOtlpLogSink sink, ArrayBufferWriter<byte> resBuf, ref int resKeyCount,
        ref ServiceCapture svc, ref MapBudget map, ref int svcIdx)
    {
        ResourceLookAheadsForTest++;
        peek.Skip();   // the scopeLogs value: the records are the real reader's to assemble
        while (peek.Read() && peek.TokenType != JsonTokenType.EndObject)
        {
            if (peek.TokenType != JsonTokenType.PropertyName) { peek.Skip(); continue; }
            if (!JsonStringText.NameIs(ref peek, "resource"u8)) { peek.Skip(); continue; }
            if (!peek.Read() || peek.TokenType != JsonTokenType.StartObject) { peek.Skip(); continue; }   // null: not this one
            ParseResource(ref peek, sink, resBuf, ref resKeyCount, ref svc, ref map, ref svcIdx);
            return true;
        }
        return false;
    }

    private static void ParseResourceAttributes(
        ref Utf8JsonReader reader, ArrayBufferWriter<byte> resBuf, ref int keyCount, ref ServiceCapture svc, ref MapBudget map)
    {
        var w = new MessagePackWriter(resBuf);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }
            if (JsonStringText.NameIs(ref reader, "attributes"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
            {
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    if (WriteKeyValue(ref reader, ref w, ref svc, captureService: true, ref map)) keyCount++;
            }
            else reader.Skip();
        }
        w.Flush();
    }

    /// <summary>
    /// The resource's <c>service.name</c>, as the mapper reads it: the FIRST attribute of that
    /// name decides (<see cref="Seen"/>), and only a non-empty <c>stringValue</c> becomes the
    /// service (<see cref="Len"/> &gt; 0). That attribute is the event's <c>@service</c> header
    /// and is NOT written to the property map — the header is the one copy. Anything else stays an
    /// ordinary property, as does every later <c>service.name</c>. (This parser used to let the
    /// LAST string one win, unlike the mapper and the protobuf parser; with the attribute now
    /// leaving the map, which one is captured decides which one is missing from it, so all three
    /// agree.)
    /// </summary>
    private struct ServiceCapture
    {
        /// <summary>Pooled; grown (rent, then return) for a long name, returned by <see cref="Parse"/>.</summary>
        public byte[] Buf;
        public int    Len;
        public bool   Seen;
        /// <summary>The most of a name copied (<see cref="ServiceCaptureBytes"/>): the sink cuts the rest.</summary>
        public int    Max;
    }

    /// <summary>
    /// How much of a <c>service.name</c> to copy for a sink that keeps <paramref name="sinkMax"/> bytes of
    /// it: four more, so its cut — at the start of the character that would be split, at most three
    /// bytes back (<c>IngestionEndpoint.ServiceName</c>) — lands where it would on the whole name. A name
    /// of the body's length used to be copied whole, into a rent as long.
    /// </summary>
    private static int ServiceCaptureBytes(int sinkMax) => sinkMax >= int.MaxValue - 4 ? int.MaxValue : sinkMax + 4;

    /// <summary>
    /// The unescaped template of a record whose body string carries escapes. A template with no escape
    /// is read where it lies in the body and needs none of this.
    /// </summary>
    private struct TemplateScratch
    {
        /// <summary>Pooled, <see cref="TemplateScratchBytes"/>: the usual escaped template.</summary>
        public byte[] Small;
        /// <summary>The GC's, grown to the longest escaped template so far; never pooled, so it does not outlive the request.</summary>
        public byte[]? Large;
        /// <summary>What <see cref="Large"/> is counted at against the batch (<see cref="IOtlpLogSink.ChargeScratch"/>).</summary>
        public long Charged;
    }

    // ── scopeLogs[] element ────────────────────────────────────────────────────
    private static void ParseScopeLogs(
        ref Utf8JsonReader reader, IOtlpLogSink sink,
        ArrayBufferWriter<byte> resBuf, int resKeyCount, byte[] svcBuf, int svcLen, int svcIdx,
        ArrayBufferWriter<byte> recBuf, ArrayBufferWriter<byte> outBuf, ref MapBudget map,
        ref TemplateScratch tmpl, byte[] trBuf, byte[] spBuf,
        ref int ingested, ref int dropped)
    {
        if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); return; }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }
            if (JsonStringText.NameIs(ref reader, "logRecords"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
            {
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    bool ok = ParseLogRecord(ref reader, sink, resBuf, resKeyCount, svcBuf, svcLen, svcIdx,
                        recBuf, outBuf, ref map, ref tmpl, trBuf, spBuf);
                    if (ok) ingested++; else dropped++;
                }
            }
            else reader.Skip();
        }
    }

    // ── one logRecord → one staged event ───────────────────────────────────────
    private static bool ParseLogRecord(
        ref Utf8JsonReader reader, IOtlpLogSink sink,
        ArrayBufferWriter<byte> resBuf, int resKeyCount, byte[] svcBuf, int svcLen, int svcIdx,
        ArrayBufferWriter<byte> recBuf, ArrayBufferWriter<byte> outBuf, ref MapBudget map,
        ref TemplateScratch tmpl, byte[] trBuf, byte[] spBuf)
    {
        if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); return false; }

        long tsTicks   = 0;
        byte level     = (byte)LogLevel.Information;
        int  sevNumber = 0;
        int  trLen     = 0;
        int  spLen     = 0;
        ReadOnlySpan<byte> template = default;

        recBuf.ResetWrittenCount();
        var w = new MessagePackWriter(recBuf);
        int recKeyCount = 0;
        map.Base  = map.ResBytes;
        map.Bytes = 0;
        map.Over  = map.ResOver;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }

            if (JsonStringText.NameIs(ref reader, "timeUnixNano"u8))
            {
                reader.Read();
                long nanos = ReadUnixNano(ref reader);
                tsTicks = nanos > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(nanos / 1_000_000).UtcTicks
                                    : DateTimeOffset.UtcNow.UtcTicks;
            }
            else if (JsonStringText.NameIs(ref reader, "severityNumber"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.Number) reader.TryGetInt32(out sevNumber);
                else reader.Skip();
            }
            else if (JsonStringText.NameIs(ref reader, "severityText"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.String) { if (sevNumber == 0) level = (byte)MapSeverityText(ref reader); }
                else reader.Skip();
            }
            else if (JsonStringText.NameIs(ref reader, "body"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                    template = ReadBodyString(ref reader, ref tmpl, sink);
                else reader.Skip();
            }
            else if (JsonStringText.NameIs(ref reader, "traceId"u8))
            {
                reader.Read();
                trLen = CopyString(ref reader, trBuf);
            }
            else if (JsonStringText.NameIs(ref reader, "spanId"u8))
            {
                reader.Read();
                spLen = CopyString(ref reader, spBuf);
            }
            else if (JsonStringText.NameIs(ref reader, "attributes"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
            {
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    if (WriteKeyValue(ref reader, ref w, ref map)) recKeyCount++;   // records never carry the service
            }
            else
            {
                reader.Skip();
            }
        }

        if (sevNumber != 0) level = (byte)MapSeverityNumber(sevNumber);

        // The record's own attributes: what a template beside the body may name (below).
        int attrCount = recKeyCount;

        // Append @tr / @sp into the record buffer.
        var trSpan = trLen == 32 ? trBuf.AsSpan(0, trLen) : default;
        var spSpan = spLen == 16 ? spBuf.AsSpan(0, spLen) : default;
        if (!trSpan.IsEmpty)
        {
            if (Room(ref map, 4 + OtlpLogProtoParser.StrHeaderBytes(trSpan.Length) + trSpan.Length)) { w.WriteString("@tr"u8); w.WriteString(trSpan); }
            recKeyCount++;
        }
        if (!spSpan.IsEmpty)
        {
            if (Room(ref map, 4 + OtlpLogProtoParser.StrHeaderBytes(spSpan.Length) + spSpan.Length)) { w.WriteString("@sp"u8); w.WriteString(spSpan); }
            recKeyCount++;
        }
        w.Flush();

        int total = resKeyCount + recKeyCount;
        ulong trHi = 0, trLo = 0, spanId = 0;
        if (!trSpan.IsEmpty) TraceIdHelper.TryParseTraceId(trSpan, out trHi, out trLo);
        if (!spSpan.IsEmpty) TraceIdHelper.TryParseSpanId(spSpan, out spanId);
        if (tsTicks == 0) tsTicks = DateTimeOffset.UtcNow.UtcTicks;

        // Past the sink's limit — the resource's attributes alone, or with the record's — the map is
        // not assembled: the record is refused as oversized with the size it would have had, as
        // counted (the buffers hold only what was written before it passed).
        long mapBytes = OtlpLogProtoParser.CollectionHeaderBytes(total) + map.ResBytes + map.Bytes;
        if (map.Over || mapBytes > map.Limit)
            return sink.TryIngestOversized(tsTicks, level, template, mapBytes,
                                           trHi, trLo, spanId, svcLen > 0 ? svcBuf.AsSpan(0, svcLen) : default, svcIdx);

        // The template a sender carried beside a rendered body (OtlpMessageTemplate): read where it
        // was written, and its pair left out of the map. Asked only of a record that fits as it
        // came, the attribute in its map — one that does not is refused above, as it always was.
        ReadOnlySpan<byte> rec = recBuf.WrittenSpan;
        int cutFrom = 0, cutTo = 0;
        if (OtlpMessageTemplate.TryTake(recBuf.WrittenMemory, attrCount, template, out var taken))
        {
            template = rec.Slice(taken.TextStart, taken.TextLength);
            cutFrom  = taken.PairStart;
            cutTo    = taken.PairEnd;
            total--;
        }

        // Assemble the final msgpack map: header(total) + resource KV bytes + record KV bytes.
        outBuf.ResetWrittenCount();
        var ow = new MessagePackWriter(outBuf);
        ow.WriteMapHeader(total);
        if (resKeyCount > 0)    ow.WriteRaw(resBuf.WrittenSpan);
        if (cutFrom > 0)        ow.WriteRaw(rec[..cutFrom]);
        if (cutTo < rec.Length) ow.WriteRaw(rec[cutTo..]);
        ow.Flush();

        return sink.TryIngestRaw(
            tsTicks, level,
            template,
            outBuf.WrittenSpan,
            trHi, trLo, spanId,
            svcLen > 0 ? svcBuf.AsSpan(0, svcLen) : default,
            svcIdx);
    }

    // ── KeyValue { "key": "...", "value": { AnyValue } } → msgpack key + value ──

    /// <summary>A record or kvlist attribute: never the service.</summary>
    private static bool WriteKeyValue(ref Utf8JsonReader reader, ref MessagePackWriter w, ref MapBudget map)
    {
        ServiceCapture none = default;   // untouched: capture is off
        return WriteKeyValue(ref reader, ref w, ref none, captureService: false, ref map);
    }

    /// <summary>
    /// Writes one KeyValue as a msgpack pair and returns whether it wrote one — counted first
    /// (<see cref="Room"/>), and not written once the map is past its limit. With
    /// <paramref name="captureService"/>, the resource's first <c>service.name</c> is decided here
    /// (see <see cref="ServiceCapture"/>): its key is held back until the value is known, and a
    /// value that becomes the service writes nothing at all — the pair is not in the map. One pair:
    /// a second <c>key</c> or <c>value</c> in the same KeyValue (not OTLP) is skipped, as a pair
    /// with two keys was a map whose count no longer matched it. A value written before its key is
    /// that key's all the same (<see cref="TryWriteKeyPastValue"/>).
    /// </summary>
    private static bool WriteKeyValue(
        ref Utf8JsonReader reader, ref MessagePackWriter w, ref ServiceCapture svc, bool captureService, ref MapBudget map)
    {
        if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); return false; }

        bool wroteKey = false, wrote = false;
        bool heldKey  = false;   // the service.name key, not yet written
        bool captured = false;   // …and its value became the service: write neither
        bool keyless  = false;   // a value with no key before it or after it: nothing to write
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }

            if (JsonStringText.NameIs(ref reader, "key"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.String && !wroteKey)
                {
                    heldKey  = !WriteKey(ref reader, ref w, ref svc, captureService, ref map);
                    wroteKey = true;
                }
                else reader.Skip();
            }
            else if (JsonStringText.NameIs(ref reader, "value"u8))
            {
                if (captured || wrote || keyless) { reader.Skip(); continue; }   // a second value, or one with no key
                if (!wroteKey)
                {
                    wroteKey = TryWriteKeyPastValue(in reader, ref w, ref svc, captureService, ref map, out heldKey);
                    keyless  = !wroteKey;   // asked once: no later value has a key after it either
                    if (keyless) { reader.Skip(); continue; }
                }
                if (heldKey)
                {
                    heldKey = false;
                    if (TryCaptureService(ref reader, ref svc)) { captured = true; continue; }
                    WriteServiceNameKey(ref w, ref map);   // not the service: an ordinary property after all
                }
                if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
                    WriteAnyValue(ref reader, ref w, ref map);
                else
                {
                    reader.Skip();
                    if (Room(ref map, 1)) w.WriteNil();
                }
                wrote = true;
            }
            else reader.Skip();
        }

        if (captured) return false;
        if (heldKey) WriteServiceNameKey(ref w, ref map);              // a held key whose value never came
        if (wroteKey && !wrote && Room(ref map, 1)) w.WriteNil();      // key with no value object
        return wroteKey;
    }

    /// <summary>
    /// The key the reader is on, written — or, the resource's first <c>service.name</c>, held back until its value is
    /// known, and false.
    /// </summary>
    private static bool WriteKey(
        ref Utf8JsonReader reader, ref MessagePackWriter w, ref ServiceCapture svc, bool captureService, ref MapBudget map)
    {
        if (captureService && !svc.Seen && JsonStringText.NameIs(ref reader, "service.name"u8))
        {
            svc.Seen = true;
            return false;
        }
        WriteString(ref reader, ref w, ref map);
        return true;
    }

    /// <summary>
    /// The key of the pair whose <c>value</c> property the reader is on, when it comes after that value: written, or
    /// held, as <see cref="WriteKey"/> has it; false when the pair has none. The reader does not move, and reads the
    /// value next. The copy that does is made HERE, in a frame of its own: a parameter by value is the caller's to copy,
    /// and the caller is every attribute, at every level.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryWriteKeyPastValue(
        in Utf8JsonReader reader, ref MessagePackWriter w, ref ServiceCapture svc, bool captureService, ref MapBudget map, out bool held)
    {
        held = false;
        var peek = reader;
        if (!OtlpJsonKeyOrder.ToKeyPastValue(ref peek)) return false;
        held = !WriteKey(ref peek, ref w, ref svc, captureService, ref map);
        return true;
    }

    /// <summary>The <c>service.name</c> key, written as an ordinary property's.</summary>
    private static void WriteServiceNameKey(ref MessagePackWriter w, ref MapBudget map)
    {
        if (Room(ref map, 1 + 12)) w.WriteString("service.name"u8);
    }

    /// <summary>
    /// With the reader on a held <c>service.name</c>'s <c>"value"</c> property: when the AnyValue
    /// carries a non-empty <c>stringValue</c>, copies it — no further than <see cref="ServiceCapture.Max"/>
    /// — into <see cref="ServiceCapture.Buf"/>, moves the reader past the value and returns true.
    /// Otherwise leaves the reader where it was and returns false, and the caller writes the pair as
    /// usual. The look-ahead runs on a COPY of the reader — a struct over the whole body, so the copy is
    /// a checkpoint and costs nothing.
    /// </summary>
    private static bool TryCaptureService(ref Utf8JsonReader reader, ref ServiceCapture svc)
    {
        var peek = reader;
        if (!peek.Read() || peek.TokenType != JsonTokenType.StartObject) return false;

        int len = 0;
        while (peek.Read() && peek.TokenType != JsonTokenType.EndObject)
        {
            if (peek.TokenType != JsonTokenType.PropertyName) { peek.Skip(); continue; }
            if (JsonStringText.NameIs(ref peek, "stringValue"u8))
            {
                peek.Read();
                if (peek.TokenType == JsonTokenType.String) len = CopyServiceName(ref peek, ref svc);
                else peek.Skip();
            }
            else peek.Skip();
        }
        if (len == 0) return false;

        svc.Len = len;
        reader.Skip();   // on the "value" property name: past its whole AnyValue
        return true;
    }

    /// <summary>
    /// Copies the current string token's text — unescaped, as the store keeps it — into
    /// <see cref="ServiceCapture.Buf"/>, no further than <see cref="ServiceCapture.Max"/> bytes (at a
    /// character), growing the buffer (rent, then return) as far as that; returns its length.
    /// </summary>
    private static int CopyServiceName(ref Utf8JsonReader reader, ref ServiceCapture svc)
    {
        var  raw     = reader.ValueSpan;
        bool escaped = reader.ValueIsEscaped;

        // One pass when the name fits whole at its escaped length (see WriteString).
        if (escaped && raw.Length <= svc.Max && raw.Length <= svc.Buf.Length
            && JsonStringText.TryUnescape(raw, svc.Buf.AsSpan(0, raw.Length), out int fitted))
            return fitted;

        long full    = escaped ? JsonStringText.UnescapedLength(raw) : raw.Length;
        int  want    = (int)Math.Min(full, svc.Max);
        if (want > svc.Buf.Length)
        {
            // Rent first, then return — same reasoning as SegmentReader.ReadBlockInto. The buffer is
            // the parse's, returned in its finally, so a throw between the return and the reassignment
            // would have it returned twice and the pool would then lease one array to two owners.
            byte[] grown = LargeArrayPool<byte>.Shared.Rent(want);
            LargeArrayPool<byte>.Shared.Return(svc.Buf);
            svc.Buf = grown;
        }
        if (!escaped)
        {
            raw[..want].CopyTo(svc.Buf);   // raw bytes: the sink cuts, and decodes what is not UTF-8, as for protobuf
            return want;
        }
        return JsonStringText.Unescape(raw, svc.Buf.AsSpan(0, want));
    }

    // ── AnyValue { stringValue | intValue | boolValue | doubleValue | array | kvlist } ──

    /// <summary>
    /// One AnyValue → one msgpack value, counted first. The first case of the oneof that is set decides; a second
    /// (not OTLP) is skipped — two were written, and the map then had a value too many. A member that is not what its
    /// name says is nil, as it is in a trace: it used to be 0, <c>"1.5"</c> in an <c>intValue</c> 1.
    /// </summary>
    private static void WriteAnyValue(ref Utf8JsonReader reader, ref MessagePackWriter w, ref MapBudget map)
    {
        bool wrote = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }
            if (wrote) { reader.Skip(); continue; }

            if (JsonStringText.NameIs(ref reader, "stringValue"u8))
            {
                if (!JsonStringText.MoveToValue(ref reader)) continue;
                WriteString(ref reader, ref w, ref map);
                wrote = true;
            }
            else if (JsonStringText.NameIs(ref reader, "intValue"u8))
            {
                if (!JsonStringText.MoveToValue(ref reader)) continue;
                // OTLP encodes int64 as a JSON string; tolerate a raw number too.
                long v    = 0;
                bool read = reader.TokenType == JsonTokenType.String ? JsonStringText.TryReadInt64(ref reader, out v)
                          : reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out v);
                if (!read)                                                WriteNil(ref w, ref map);
                else if (Room(ref map, OtlpLogProtoParser.IntBytes(v)))   w.Write(v);
                wrote = true;
            }
            else if (JsonStringText.NameIs(ref reader, "boolValue"u8))
            {
                if (!JsonStringText.MoveToValue(ref reader)) continue;
                if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False)) WriteNil(ref w, ref map);
                else if (Room(ref map, 1))                                               w.Write(reader.TokenType == JsonTokenType.True);
                wrote = true;
            }
            else if (JsonStringText.NameIs(ref reader, "doubleValue"u8))
            {
                if (!JsonStringText.MoveToValue(ref reader)) continue;
                // A number, or the text of one: "NaN" and the infinities are written so, JSON having no number for them.
                double d    = 0;
                bool   read = reader.TokenType == JsonTokenType.String ? JsonStringText.TryReadDouble(ref reader, out d)
                            : reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out d);
                if (!read)                  WriteNil(ref w, ref map);
                else if (Room(ref map, 9))  w.Write(d);
                wrote = true;
            }
            else if (JsonStringText.NameIs(ref reader, "arrayValue"u8))
            {
                if (!JsonStringText.MoveToValue(ref reader)) continue;
                if (reader.TokenType == JsonTokenType.StartObject) WriteArrayValue(ref reader, ref w, ref map);
                else if (Room(ref map, 1))                         w.WriteArrayHeader(0);
                wrote = true;
            }
            else if (JsonStringText.NameIs(ref reader, "kvlistValue"u8))
            {
                if (!JsonStringText.MoveToValue(ref reader)) continue;
                if (reader.TokenType == JsonTokenType.StartObject) WriteKvlistValue(ref reader, ref w, ref map);
                else if (Room(ref map, 1))                         w.WriteMapHeader(0);
                wrote = true;
            }
            reader.Skip();   // what an unknown member holds, or an object or an array where another kind belongs, whole
        }
        if (!wrote) WriteNil(ref w, ref map);
    }

    private static void WriteNil(ref MessagePackWriter w, ref MapBudget map)
    {
        if (Room(ref map, 1)) w.WriteNil();
    }

    /// <summary>
    /// ArrayValue → msgpack array. msgpack needs the element count before the elements: they are
    /// counted on a copy of the reader (a checkpoint, as in <see cref="TryCaptureService"/>) and then
    /// written straight into the map. Each level used to be buffered in a new writer and copied into
    /// the one above it: a 4 MB leaf fifteen levels deep allocated 131 MB. An array value with no
    /// <c>values</c> is an empty array — it was no value at all, and the map lost its count.
    /// </summary>
    private static void WriteArrayValue(ref Utf8JsonReader reader, ref MessagePackWriter w, ref MapBudget map)
    {
        bool header = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }
            if (JsonStringText.NameIs(ref reader, "values"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
            {
                if (header) { reader.Skip(); continue; }   // a second "values" (not OTLP): the first is the array

                int n = 0;
                var peek = reader;
                while (peek.Read() && peek.TokenType != JsonTokenType.EndArray)
                {
                    if (peek.TokenType == JsonTokenType.StartObject) n++;
                    peek.Skip();
                }
                if (Room(ref map, OtlpLogProtoParser.CollectionHeaderBytes(n))) w.WriteArrayHeader(n);
                header = true;

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType == JsonTokenType.StartObject) WriteAnyValue(ref reader, ref w, ref map);
                    else reader.Skip();
                }
            }
            else reader.Skip();
        }
        if (!header && Room(ref map, 1)) w.WriteArrayHeader(0);
    }

    /// <summary>KvlistValue → msgpack map, counting only the entries that carry a key, as <see cref="WriteArrayValue"/> counts.</summary>
    private static void WriteKvlistValue(ref Utf8JsonReader reader, ref MessagePackWriter w, ref MapBudget map)
    {
        bool header = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }
            if (JsonStringText.NameIs(ref reader, "values"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
            {
                if (header) { reader.Skip(); continue; }

                int n = 0;
                var peek = reader;
                while (peek.Read() && peek.TokenType != JsonTokenType.EndArray)
                {
                    if (peek.TokenType == JsonTokenType.StartObject) { if (HasKey(ref peek)) n++; }
                    else peek.Skip();
                }
                if (Room(ref map, OtlpLogProtoParser.CollectionHeaderBytes(n))) w.WriteMapHeader(n);
                header = true;

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    WriteKeyValue(ref reader, ref w, ref map);
            }
            else reader.Skip();
        }
        if (!header && Room(ref map, 1)) w.WriteMapHeader(0);
    }

    /// <summary>
    /// With the reader on a KeyValue's StartObject: whether <see cref="WriteKeyValue"/> would write a
    /// pair for it — a <c>key</c> that is a string. Leaves the reader on its EndObject.
    /// </summary>
    private static bool HasKey(ref Utf8JsonReader reader)
    {
        bool has = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }
            if (JsonStringText.NameIs(ref reader, "key"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.String) has = true;
                else reader.Skip();
            }
            else reader.Skip();
        }
        return has;
    }

    // ── Small helpers ──────────────────────────────────────────────────────────

    /// <summary>
    /// Reads a body <c>{ "stringValue": "..." }</c>: the template's UTF-8 — where it lies in the body
    /// when it has no escape (the sink decodes what is not UTF-8, as for protobuf), or unescaped into
    /// <paramref name="tmpl"/>. Empty for a body with no string. A string the body sent as an object
    /// or an array is skipped whole (its first object used to end the body early).
    /// </summary>
    private static ReadOnlySpan<byte> ReadBodyString(scoped ref Utf8JsonReader reader, scoped ref TemplateScratch tmpl, IOtlpLogSink sink)
    {
        ReadOnlySpan<byte> text = default;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) { reader.Skip(); continue; }
            if (JsonStringText.NameIs(ref reader, "stringValue"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.String) text = TemplateText(ref reader, ref tmpl, sink);
                else { reader.Skip(); text = default; }
            }
            else reader.Skip();
        }
        return text;
    }

    /// <summary>The current string token as a template: see <see cref="ReadBodyString"/>.</summary>
    private static ReadOnlySpan<byte> TemplateText(scoped ref Utf8JsonReader reader, scoped ref TemplateScratch tmpl, IOtlpLogSink sink)
    {
        var raw = reader.ValueSpan;
        if (!reader.ValueIsEscaped) return raw;

        // One pass into the small scratch when the text fits it at its escaped length (see WriteString).
        if (raw.Length <= tmpl.Small.Length && JsonStringText.TryUnescape(raw, tmpl.Small, out int fitted))
            return tmpl.Small.AsSpan(0, fitted);

        long length = JsonStringText.UnescapedLength(raw);
        byte[] dest = tmpl.Small;
        if (length > dest.Length)
        {
            if (tmpl.Large is null || tmpl.Large.Length < length)
            {
                // Counted against the batch BEFORE it is taken (round-5 H-E): it can be as long as the
                // body, and nothing counted it. A refusal throws here with nothing taken.
                sink.ChargeScratch(length - tmpl.Charged);
                tmpl.Charged = length;
                tmpl.Large   = null;                                            // the old one is garbage first
                tmpl.Large   = GC.AllocateUninitializedArray<byte>((int)length);
            }
            dest = tmpl.Large;
        }
        return dest.AsSpan(0, JsonStringText.Unescape(raw, dest));
    }

    /// <summary>
    /// Writes the current JSON string token to msgpack as a str holding the text the store keeps —
    /// escapes resolved, and U+FFFD for each sequence that is not UTF-8 — counted first
    /// (<see cref="Room"/>), and not written once the map is past the limit. An escaped one is
    /// unescaped straight into the writer: it used to be unescaped into a rent as long as the value,
    /// body-sized for a hostile one. A token that is not a string is a nil.
    /// </summary>
    private static void WriteString(ref Utf8JsonReader reader, ref MessagePackWriter w, ref MapBudget map)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            reader.Skip();   // an object or array where a string belongs (not OTLP): skipped whole
            if (Room(ref map, 1)) w.WriteNil();
            return;
        }

        var raw = reader.ValueSpan;
        if (!reader.ValueIsEscaped)
        {
            bool valid = Utf8.IsValid(raw);
            // Longer than the limit in bytes, it passes it whatever it decodes to: not decoded at all.
            long length = valid || raw.Length > map.Limit ? raw.Length : OtlpLogProtoParser.ReplacedLength(raw);
            if (!Room(ref map, OtlpLogProtoParser.StrHeaderBytes(length) + length)) return;
            if (valid) w.WriteString(raw);
            else OtlpLogProtoParser.WriteReplacingInvalid(ref w, raw, (int)length);
            return;
        }

        // One pass where the map has room for the text at its escaped length (round-6 review, the LOW on two passes): it is
        // unescaped straight into the writer behind room for the str header that length would need — the text is no
        // longer, unless it holds bytes that are not UTF-8 — and counted once its length is known. Not committed until
        // then (Advance), so a text that turned out longer is written by the two-pass road below, from the same place.
        long room = map.Limit - map.Base - map.Bytes;
        if (!map.Over && raw.Length + 5 <= room)
        {
            int reserved = OtlpLogProtoParser.StrHeaderBytes(raw.Length);
            Span<byte> span = w.GetSpan(reserved + raw.Length);
            if (JsonStringText.TryUnescape(raw, span.Slice(reserved, raw.Length), out int length))
            {
                int header = OtlpLogProtoParser.StrHeaderBytes(length);
                Room(ref map, header + length);   // within the room above: length <= raw.Length, header <= 5
                if (header != reserved) span.Slice(reserved, length).CopyTo(span[header..]);
                WriteStrHeader(span, length, header);
                w.Advance(header + length);
                return;
            }
        }

        long unescaped = JsonStringText.UnescapedLength(raw);
        if (!Room(ref map, OtlpLogProtoParser.StrHeaderBytes(unescaped) + unescaped)) return;
        w.WriteStringHeader((int)unescaped);
        int written = JsonStringText.Unescape(raw, w.GetSpan((int)unescaped));
        System.Diagnostics.Debug.Assert(written == unescaped, "the unescaped length counted is not the one written");
        w.Advance(written);
    }

    /// <summary>
    /// A msgpack str header of <paramref name="header"/> bytes (<see cref="OtlpLogProtoParser.StrHeaderBytes"/>) for a text of
    /// <paramref name="length"/> bytes, at the start of <paramref name="span"/> — as <see cref="MessagePackWriter.WriteStringHeader"/>
    /// writes it.
    /// </summary>
    private static void WriteStrHeader(Span<byte> span, int length, int header)
    {
        switch (header)
        {
            case 1:  span[0] = (byte)(0xa0 | length); break;
            case 2:  span[0] = 0xd9; span[1] = (byte)length; break;
            case 3:  span[0] = 0xda; System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(span[1..], (ushort)length); break;
            default: span[0] = 0xdb; System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(span[1..], (uint)length); break;
        }
    }

    /// <summary>Copies the current string token (unescaped) into a fixed buffer; returns length (0 if it doesn't fit).</summary>
    private static int CopyString(ref Utf8JsonReader reader, byte[] dest)
    {
        if (reader.TokenType != JsonTokenType.String) { reader.Skip(); return 0; }
        var raw = reader.ValueSpan;
        if (!reader.ValueIsEscaped)
        {
            if (raw.Length > dest.Length) return 0;
            raw.CopyTo(dest);
            return raw.Length;
        }
        return JsonStringText.TryUnescape(raw, dest, out int written) ? written : 0;   // one pass: 0 when it does not fit
    }

    private static long ReadUnixNano(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String)
            return Utf8Parser.TryParse(reader.ValueSpan, out long v, out _) ? v : 0;
        if (reader.TokenType == JsonTokenType.Number)
            return reader.TryGetInt64(out long n) ? n : 0;
        reader.Skip();
        return 0;
    }

    private static LogLevel MapSeverityNumber(int n) => OtlpSeverity.Map(n, default);

    /// <summary>
    /// The level a <c>severityText</c> string token names, by the rule the protobuf parser applies
    /// (<see cref="OtlpSeverity.Map"/>; #138 item 3): this parser compared the raw token with two
    /// spellings per level, so <c>"Error"</c> or <c>"Warning"</c> stored as Information over JSON and as
    /// their level over protobuf. An escaped token is unescaped first, into a 16-byte stack buffer, as
    /// much of it as fits: the rule reads a five-byte prefix or a whole word of at most eleven bytes,
    /// and a text cut here is thirteen bytes or more — past every whole word, as the whole text is, and
    /// with the same first five bytes — so a cut text maps as its whole would (<c>"ERROR in payments"</c>
    /// is Error, escaped or not).
    /// </summary>
    private static LogLevel MapSeverityText(ref Utf8JsonReader reader)
    {
        if (!reader.ValueIsEscaped) return OtlpSeverity.Map(0, reader.ValueSpan);
        Span<byte> buf = stackalloc byte[16];
        return OtlpSeverity.Map(0, buf[..JsonStringText.Unescape(reader.ValueSpan, buf)]);
    }
}

/// <summary>
/// The text of a JSON string token as the store keeps it (round-5 review H-E, L-10): escapes resolved,
/// and each sequence that is not UTF-8 — raw bytes, or a <c>\u</c> escape of a lone surrogate — as
/// U+FFFD, as the protobuf parser stores a protobuf string (its <c>WriteReplacingInvalid</c>). For
/// valid input, byte for byte what <see cref="Utf8JsonReader.CopyString(Span{byte})"/> writes; that
/// threw on the rest, part way through a batch. Its length is known before anything is written
/// (<see cref="UnescapedLength"/>), so a value is counted against the map's limit first and then
/// written straight into its destination. Allocates nothing.
///
/// <para>The input is a token <see cref="Utf8JsonReader"/> has read: its escapes are well-formed (a
/// backslash, then one of <c>"\/bfnrt</c>, or <c>u</c> and four hex digits) and it holds no control
/// character.</para>
/// </summary>
internal static class JsonStringText
{
    /// <summary>
    /// Whether the reader's current property name — or string — is <paramref name="text"/>, an ASCII name of a few
    /// bytes, read as the store reads text: a <c>\u</c> escape of a lone surrogate is U+FFFD, so such a name is none
    /// of ours (round-6 review, the LOW on L-10). <see cref="Utf8JsonReader.ValueTextEquals(ReadOnlySpan{byte})"/>
    /// threw on it, out of a parse the weighing walk had accepted: a 400 with the records before it written, where a
    /// lone surrogate in a value was stored with U+FFFD. Allocates nothing. The reader is over one span.
    /// </summary>
    /// <remarks>
    /// The unescaped name, by far the common one, is compared inline (round-6 review: not inlinable, NameIs cost the
    /// JSON parse 12 %); an escaped one is compared out of line.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool NameIs(scoped ref Utf8JsonReader reader, ReadOnlySpan<byte> text) =>
        !reader.ValueIsEscaped ? reader.ValueSpan.SequenceEqual(text) : NameIsEscaped(ref reader, text);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool NameIsEscaped(scoped ref Utf8JsonReader reader, ReadOnlySpan<byte> text)
    {
        var raw = reader.ValueSpan;
        // An escape spells one byte in two at the least, so a name that unescapes to `text` is longer than it — and in
        // six at the most (A), so one past six times its length is not it, uncounted (round-6 review: a long
        // escaped name was walked whole for every name it was compared with, 3–4× slower).
        if (raw.Length <= text.Length || raw.Length > 6 * text.Length || UnescapedLength(raw) != text.Length) return false;
        Span<byte> unescaped = stackalloc byte[text.Length];
        return Unescape(raw, unescaped) == text.Length && unescaped.SequenceEqual(text);
    }

    /// <summary>
    /// With the reader on a member's name: moves it to the value, and says whether there is one. A <c>null</c> is proto3
    /// JSON's word for a field that is not set, so the next member of the oneof is read in its place.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool MoveToValue(scoped ref Utf8JsonReader reader) => reader.Read() && reader.TokenType != JsonTokenType.Null;

    /// <summary>
    /// The current string token as an <c>int64</c>, whole or not at all.
    ///
    /// <para>An escaped text is unescaped first, as a tree parse does. The buffer for it needs no pooled
    /// fallback: an <c>int64</c> is at most 20 characters of text and no character escapes to more than
    /// the six bytes of <c>\uXXXX</c>, so an escaped form past this buffer cannot unescape to one.</para>
    /// </summary>
    public static bool TryReadInt64(scoped ref Utf8JsonReader reader, out long value)
    {
        if (reader.ValueIsEscaped) return TryReadEscapedInt64(ref reader, out value);

        ReadOnlySpan<byte> raw = reader.ValueSpan;
        return Utf8Parser.TryParse(raw, out value, out int consumed) && consumed == raw.Length;
    }

    /// <summary>Its own frame, so the stack buffer is not in every attribute's.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryReadEscapedInt64(scoped ref Utf8JsonReader reader, out long value)
    {
        const int MaxEscapedInt64Bytes = 20 * 6;   // 20 characters, \uXXXX each

        if (reader.ValueSpan.Length > MaxEscapedInt64Bytes) { value = 0; return false; }

        Span<byte> tmp = stackalloc byte[MaxEscapedInt64Bytes];
        if (!TryUnescape(reader.ValueSpan, tmp, out int len)) { value = 0; return false; }   // outgrew the buffer: no int64
        return Utf8Parser.TryParse(tmp[..len], out value, out int used) && used == len;
    }

    /// <summary>The current string token as a double, whole or not at all, as <see cref="TryReadInt64"/> reads an int64.</summary>
    public static bool TryReadDouble(scoped ref Utf8JsonReader reader, out double value)
    {
        if (reader.ValueIsEscaped) return TryReadEscapedDouble(ref reader, out value);

        ReadOnlySpan<byte> raw = reader.ValueSpan;
        return Utf8Parser.TryParse(raw, out value, out int consumed) && consumed == raw.Length;
    }

    /// <summary>Its own frame, as <see cref="TryReadEscapedInt64"/>. An exact double is 17 digits; a text past the buffer is none.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryReadEscapedDouble(scoped ref Utf8JsonReader reader, out double value)
    {
        Span<byte> tmp = stackalloc byte[64];
        if (!TryUnescape(reader.ValueSpan, tmp, out int len)) { value = 0; return false; }   // outgrew the buffer
        return Utf8Parser.TryParse(tmp[..len], out value, out int used) && used == len;
    }

    /// <summary>
    /// The bytes <see cref="Unescape"/> writes for <paramref name="escaped"/>: a pass of its own over the text, taken
    /// only where one pass cannot do (<see cref="TryUnescape"/>) — a text that may not fit where it goes, which must be
    /// counted before it is written.
    /// </summary>
    public static long UnescapedLength(ReadOnlySpan<byte> escaped)
    {
        UnescapedLengthWalksForTest++;
        long length = 0;
        int  i      = 0;
        while (i < escaped.Length)
        {
            int next = escaped[i..].IndexOf((byte)'\\');
            int end  = next < 0 ? escaped.Length : i + next;
            if (end > i)
            {
                var run = escaped[i..end];
                length += Utf8.IsValid(run) ? run.Length : OtlpLogProtoParser.ReplacedLength(run);
                i = end;
                continue;
            }

            // An escape.
            byte e = escaped[i + 1];
            if (e != (byte)'u') { length++; i += 2; continue; }
            int u = Hex4(escaped.Slice(i + 2, 4));
            if (IsPair(escaped, i, u)) { length += 4; i += 12; continue; }
            length += char.IsSurrogate((char)u) ? 3 : u < 0x80 ? 1 : u < 0x800 ? 2 : 3;
            i += 6;
        }
        return length;
    }

    /// <summary>
    /// Writes the text of <paramref name="escaped"/> into <paramref name="dest"/>, at least
    /// <see cref="UnescapedLength"/> long — or, shorter, as much of it as fits, stopping before a
    /// character that does not; returns the bytes written.
    /// </summary>
    public static int Unescape(ReadOnlySpan<byte> escaped, Span<byte> dest) => Unescape(escaped, dest, out _);

    /// <summary>
    /// Writes the text of <paramref name="escaped"/> into <paramref name="dest"/> in ONE pass (round-6 review, the LOW on
    /// two): true, with its length, when all of it fit; false when it did not — and what was written is to be dropped. A
    /// destination as long as <paramref name="escaped"/> holds its text unless the text holds bytes that are not UTF-8
    /// (each three as U+FFFD): an escape only shortens it. The length used to be walked first (<see cref="UnescapedLength"/>),
    /// then the text written: two passes over every escaped string, +5–12 % on escape-heavy JSON in Release.
    /// </summary>
    public static bool TryUnescape(ReadOnlySpan<byte> escaped, Span<byte> dest, out int written)
    {
        written = Unescape(escaped, dest, out bool complete);
        return complete;
    }

    /// <summary>Test hook: walks of <see cref="UnescapedLength"/> on this thread.</summary>
    [ThreadStatic] internal static int UnescapedLengthWalksForTest;

    private static int Unescape(ReadOnlySpan<byte> escaped, Span<byte> dest, out bool complete)
    {
        complete = false;
        int i = 0, o = 0;
        while (i < escaped.Length)
        {
            int next = escaped[i..].IndexOf((byte)'\\');
            int end  = next < 0 ? escaped.Length : i + next;
            if (end > i)
            {
                // A run of raw bytes: copied, each sequence that is not UTF-8 as U+FFFD.
                var run = escaped[i..end];
                if (Utf8.IsValid(run))
                {
                    if (run.Length <= dest.Length - o) { run.CopyTo(dest[o..]); o += run.Length; i = end; continue; }
                }
                while (!run.IsEmpty)
                {
                    var status = Rune.DecodeFromUtf8(run, out var rune, out int consumed);
                    int n = status == OperationStatus.Done ? consumed : 3;
                    if (n > dest.Length - o) return o;   // incomplete
                    if (status == OperationStatus.Done) run[..consumed].CopyTo(dest[o..]);
                    else ReplacementUtf8.CopyTo(dest[o..]);
                    o += n;
                    run = run[consumed..];
                }
                i = end;
                continue;
            }

            byte e = escaped[i + 1];
            if (e != (byte)'u')
            {
                if (o >= dest.Length) return o;
                dest[o++] = e switch
                {
                    (byte)'b' => (byte)'\b',
                    (byte)'f' => (byte)'\f',
                    (byte)'n' => (byte)'\n',
                    (byte)'r' => (byte)'\r',
                    (byte)'t' => (byte)'\t',
                    _         => e,   // " \ /
                };
                i += 2;
                continue;
            }

            int u = Hex4(escaped.Slice(i + 2, 4));
            Rune r;
            int  width;
            if (IsPair(escaped, i, u))
            {
                r     = new Rune(char.ConvertToUtf32((char)u, (char)Hex4(escaped.Slice(i + 8, 4))));
                width = 12;
            }
            else
            {
                r     = char.IsSurrogate((char)u) ? Rune.ReplacementChar : new Rune(u);
                width = 6;
            }
            if (r.Utf8SequenceLength > dest.Length - o) return o;
            o += r.EncodeToUtf8(dest[o..]);
            i += width;
        }
        complete = true;
        return o;
    }

    /// <summary>U+FFFD in UTF-8.</summary>
    private static ReadOnlySpan<byte> ReplacementUtf8 => [0xEF, 0xBF, 0xBD];

    /// <summary>Whether the <c>\u</c> escape at <paramref name="i"/> (of <paramref name="u"/>) is a high surrogate with an escaped low one right after it.</summary>
    private static bool IsPair(ReadOnlySpan<byte> escaped, int i, int u) =>
        char.IsHighSurrogate((char)u) && i + 12 <= escaped.Length &&
        escaped[i + 6] == (byte)'\\' && escaped[i + 7] == (byte)'u' &&
        char.IsLowSurrogate((char)Hex4(escaped.Slice(i + 8, 4)));

    private static int Hex4(ReadOnlySpan<byte> h) => (Hex(h[0]) << 12) | (Hex(h[1]) << 8) | (Hex(h[2]) << 4) | Hex(h[3]);

    private static int Hex(byte c) => c <= (byte)'9' ? c - '0' : (c | 0x20) - 'a' + 10;
}
