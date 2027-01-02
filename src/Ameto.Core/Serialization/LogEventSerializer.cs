using System.Buffers;
using System.Buffers.Text;
using System.Text;
using MessagePack;

namespace Ameto.Core.Serialization;

/// <summary>
/// Serialises and deserialises <see cref="LogEvent"/> objects using the
/// CLEF (Compact Log Event Format) field names over MessagePack binary encoding.
///
/// Each event is a MessagePack map where keys are CLEF field names (strings).
/// This matches the Seq wire format, making ingestion clients compatible.
///
/// Hot path (Deserialize) uses ArrayPool and Span — zero heap allocs for
/// the parsing itself; the resulting LogEvent is the only allocation.
/// </summary>
public static class LogEventSerializer
{
    // CLEF ingest scratch, reused per thread (one request per thread at a time):
    // raw property pair bytes and the msgpack map header. Contents are copied into
    // each event's own array before the next event is parsed.
    [ThreadStatic] private static ArrayBufferWriter<byte>? _tRawPairs;
    [ThreadStatic] private static ArrayBufferWriter<byte>? _tHeader;

    private static readonly MessagePackSerializerOptions _options =
        MessagePackSerializerOptions.Standard
            .WithCompression(MessagePackCompression.None);

    // ── Deserialise a single CLEF/msgpack map into a LogEvent ────────────────

    public static LogEvent Deserialize(ReadOnlySequence<byte> sequence, EventId id)
    {
        var reader = new MessagePackReader(sequence);
        return ReadEvent(ref reader, id);
    }

    public static LogEvent Deserialize(ReadOnlySpan<byte> span, EventId id)
    {
        // MessagePackReader needs a Memory/Sequence, the callers hold spans over pooled
        // segment buffers — a copy is unavoidable, but it can live in the pool instead of
        // being a fresh byte[] per event (~110 MB of gen0 churn on the query path in a
        // 7-minute allocation trace). Safe to return in finally: ReadEvent copies every
        // string, id and raw-property slice into the event's own storage.
        byte[] rented = LargeArrayPool<byte>.Shared.Rent(span.Length);
        try
        {
            span.CopyTo(rented);
            var reader = new MessagePackReader(rented.AsMemory(0, span.Length));
            return ReadEvent(ref reader, id);
        }
        finally
        {
            LargeArrayPool<byte>.Shared.Return(rented);
        }
    }

    // ── Deserialise a batch (array of maps) ─────────────────────────────────

    public static int DeserializeBatch(
        ReadOnlySequence<byte> sequence,
        uint nodeId,
        ref uint nextSequence,
        IList<LogEvent> output)
    {
        var reader = new MessagePackReader(sequence);
        int count  = 0;

        // Expect msgpack array at top level
        int arrayCount = reader.ReadArrayHeader();

        for (int i = 0; i < arrayCount; i++)
        {
            var id    = new EventId(nodeId, nextSequence++);
            var evt   = ReadEvent(ref reader, id);
            output.Add(evt);
            count++;
        }

        return count;
    }

    // ── Streaming batch read (no LogEvent per event) ─────────────────────────

    /// <summary>
    /// Receives one CLEF event straight off the wire — no <see cref="LogEvent"/>, no strings.
    /// Every span points into the caller's body buffer (or into per-thread scratch) and is valid
    /// only for the duration of the call.
    /// </summary>
    public interface IClefBatchSink
    {
        /// <param name="exceptionMsgpack">
        /// The event's <c>@x</c> as it arrived — the msgpack of a structured map or of a legacy plain
        /// string — validated to be a value <see cref="ExceptionInfo.Read"/> reads as an exception;
        /// empty when the event has none (or one Read reads as none: nil, an empty string). Kept as
        /// bytes all the way to the segment: see <see cref="LogEvent.RawException"/>.
        /// </param>
        /// <returns>True when the event was ingested; false when it was dropped.</returns>
        bool TryIngestClef(
            long tsTicks,
            byte level,
            ReadOnlySpan<byte> templateUtf8,
            ReadOnlySpan<byte> exceptionMsgpack,
            ReadOnlySpan<byte> msgpackProps,
            ulong traceHi, ulong traceLo, ulong spanId,
            ReadOnlySpan<byte> serviceUtf8);

        /// <summary>
        /// The longest property map an event may have: past it the batch reader stops copying the
        /// event's properties into its scratch and hands the event to <see cref="TryIngestOversizedClef"/>.
        /// Unbounded for a sink that keeps everything.
        /// </summary>
        int MaxEventPayloadBytes => int.MaxValue;

        /// <summary>
        /// An event whose property map would be <paramref name="payloadBytes"/> long — past
        /// <see cref="MaxEventPayloadBytes"/> — refused before it was copied. Returns false: dropped.
        /// </summary>
        bool TryIngestOversizedClef(
            long tsTicks,
            byte level,
            ReadOnlySpan<byte> templateUtf8,
            long payloadBytes,
            ulong traceHi, ulong traceLo, ulong spanId,
            ReadOnlySpan<byte> serviceUtf8) => false;
    }

    // Second scratch for the streaming path: map header + raw pairs, contiguous, so the
    // sink gets exactly the bytes DeserializeBatch would have put in RawProperties —
    // without the per-event byte[] that array used to be.
    [ThreadStatic] private static ArrayBufferWriter<byte>? _tPropsOut;

    /// <summary>
    /// Streaming counterpart of <see cref="DeserializeBatch"/>: walks the CLEF array and
    /// hands each event to <paramref name="sink"/> as spans, with zero managed allocation
    /// per event — the structured <c>@x</c> included, which travels as the bytes it arrived in.
    ///
    /// <para>Takes contiguous memory, not a sequence: the ingest body is always one pooled
    /// array, and contiguity is what lets every string be read as a span.</para>
    ///
    /// <para>A body that is not a CLEF array is rejected before any event is seen (the
    /// array header is read first). A body that turns malformed PART WAY THROUGH throws
    /// with the events before that point already handed to the sink — unlike the old
    /// materialise-the-list-first read, which discarded the whole batch. Validating the
    /// whole body up front to restore that costs a second full msgpack walk (measured at
    /// roughly the price of the decode itself), and the events before the fault are
    /// perfectly good ones the caller would otherwise throw away on a status the client
    /// does not retry.</para>
    /// </summary>
    /// <returns>The number of events the sink accepted.</returns>
    /// <remarks>
    /// Any exception may escape. A malformed body throws whatever <c>MessagePackReader</c>
    /// chooses (<c>MessagePackSerializationException</c>, <c>EndOfStreamException</c> and
    /// <c>OverflowException</c> among them), and whatever the sink throws passes through. To
    /// tell a bad body from a sink fault, use the <see cref="ClefBatchProgress"/> overload and
    /// read <see cref="ClefBatchProgress.InSink"/> — never a list of exception types.
    /// </remarks>
    public static int StreamBatch(ReadOnlyMemory<byte> body, IClefBatchSink sink, out int dropped)
    {
        var progress = default(ClefBatchProgress);
        StreamBatch(body, sink, ref progress);
        dropped = progress.Dropped;
        return progress.Ingested;
    }

    /// <summary>
    /// How far a batch got. A struct passed by ref, so the counts SURVIVE the exception a
    /// malformed element throws — the caller needs them: events already handed to the sink
    /// are still written, and an operator reading the 400 needs to know that some of the batch
    /// landed, and where it stopped.
    /// </summary>
    public struct ClefBatchProgress
    {
        /// <summary>Events the sink accepted.</summary>
        public int Ingested;
        /// <summary>Events the sink refused (oversized, or back-pressure).</summary>
        public int Dropped;
        /// <summary>
        /// Index of the element being read — where a throw happened, if one did. -1 while the
        /// array header itself is being read, so a body that is not a CLEF array at all is not
        /// reported the same as one that failed inside element 0.
        /// </summary>
        public int ElementIndex;
        /// <summary>Elements the array header declared. Zero until the header is read.</summary>
        public int ElementCount;
        /// <summary>
        /// True for exactly the duration of the sink call, and left true when the sink throws.
        /// That is how a caller tells whose fault a throw was WITHOUT listing exception types:
        /// set, it came from the sink (the server's side — ring, pool, logger, shutdown); clear,
        /// it came from reading the body, whatever MessagePackReader chose to throw for it.
        /// </summary>
        public bool InSink;
    }

    /// <summary>
    /// As <see cref="StreamBatch(ReadOnlyMemory{byte}, IClefBatchSink, out int)"/>, but
    /// reporting progress through <paramref name="progress"/> so the counts — and
    /// <see cref="ClefBatchProgress.InSink"/> — are readable after a throw.
    /// </summary>
    /// <remarks>
    /// Any exception may escape, exactly as on the counting overload: a malformed body throws
    /// whatever <c>MessagePackReader</c> chooses, and whatever the sink throws passes through.
    /// This overload returns nothing — what the batch achieved is in <paramref name="progress"/>,
    /// and <see cref="ClefBatchProgress.InSink"/> is what says whose fault a throw was.
    /// </remarks>
    // No whole-method <inheritdoc> here: it pulled the other overload's <returns> onto a void
    // method, and its remark "use the ClefBatchProgress overload" onto the overload that IS one.
    public static void StreamBatch(ReadOnlyMemory<byte> body, IClefBatchSink sink, ref ClefBatchProgress progress)
    {
        try
        {
            var reader = new MessagePackReader(body);
            progress.ElementIndex = -1;   // the header read below is not "element 0"
            progress.ElementCount = reader.ReadArrayHeader();

            for (int i = 0; i < progress.ElementCount; i++)
            {
                progress.ElementIndex = i;
                if (StreamEvent(ref reader, sink, ref progress)) progress.Ingested++;
                else                                             progress.Dropped++;
            }
        }
        finally
        {
            // Scratch a request grew past this is let go, not kept on the thread for the next one:
            // requests that grew it to megabytes held that on their threads for good.
            if (_tRawPairs is { Capacity: > KeepScratchBytes }) _tRawPairs = null;
            if (_tPropsOut is { Capacity: > KeepScratchBytes }) _tPropsOut = null;
        }
    }

    /// <summary>Scratch a request grew past this is let go at its end rather than kept on the thread.</summary>
    private const int KeepScratchBytes = 1 << 20;

    private static bool StreamEvent(ref MessagePackReader reader, IClefBatchSink sink, ref ClefBatchProgress progress)
    {
        var sourceSequence = reader.Sequence;
        int mapCount       = reader.ReadMapHeader();

        ReadOnlySpan<byte> tsUtf8    = default;
        ReadOnlySpan<byte> tmplUtf8  = default;
        ReadOnlySpan<byte> levelUtf8 = default;
        ReadOnlySpan<byte> msgUtf8   = default;   // CLEF @m — template fallback only
        ReadOnlySpan<byte> svcUtf8   = default;   // @service
        ReadOnlySpan<byte> legacySvc = default;   // service.name — see ServiceTieRule
        // Where @x is: its bytes are sliced, and validated, once the event is known to be kept
        // (round-5 review L-17: decoded where it stood, an event then refused as oversized had built
        // its exception for nothing, charged to nothing — 15.6 MB of strings for an 8.4 MB @x).
        SequencePosition exceptionAt  = default;
        SequencePosition exceptionEnd = default;
        bool             hasException = false;
        ulong traceIdHi = 0, traceIdLo = 0, spanId = 0;

        ArrayBufferWriter<byte>? rawPropsBuf = null;
        int                      rawPropsCount = 0;
        long                     rawPropsBytes = 0;
        bool                     oversized     = false;

        for (int i = 0; i < mapCount; i++)
        {
            SequencePosition pairStart = reader.Position;

            ClefField field = reader.TryReadStringSpan(out ReadOnlySpan<byte> keySpan)
                ? ClassifyKey(keySpan)
                : ClassifyKey(reader.ReadString()); // rare: nil / non-contiguous key

            switch (field)
            {
                case ClefField.Timestamp:       tsUtf8    = ReadUtf8Value(ref reader); break;
                case ClefField.MessageTemplate: tmplUtf8  = ReadUtf8Value(ref reader); break;
                case ClefField.Level:           levelUtf8 = ReadUtf8Value(ref reader); break;
                case ClefField.Message:         msgUtf8   = ReadUtf8Value(ref reader); break;
                case ClefField.ServiceName:       svcUtf8   = ReadUtf8Value(ref reader); break;
                case ClefField.LegacyServiceName: legacySvc = ReadUtf8Value(ref reader); break;
                case ClefField.Exception:
                    exceptionAt  = reader.Position;
                    reader.Skip();
                    exceptionEnd = reader.Position;
                    hasException = true;
                    break;
                case ClefField.TraceId:
                    TraceIdHelper.TryParseTraceId(ReadUtf8Value(ref reader), out traceIdHi, out traceIdLo);
                    break;
                case ClefField.SpanId:
                    TraceIdHelper.TryParseSpanId(ReadUtf8Value(ref reader), out spanId);
                    break;
                default:
                    // Unrecognised key: copy the (key, value) pair verbatim — the bytes that
                    // end up in the ring must be identical to the non-streaming path's. Counted,
                    // and no longer copied once the map passes the sink's limit: the event is then
                    // refused unassembled (below), where its scratch grew to the whole map first.
                    reader.Skip();
                    SequencePosition pairEnd = reader.Position;
                    var pair = sourceSequence.Slice(pairStart, pairEnd);
                    rawPropsBytes += pair.Length;
                    rawPropsCount++;
                    // The map's header as it stands (round-5 review L-9): it only grows with the count,
                    // so a map past the limit now is past it at the end. The largest header, 5 B, was
                    // counted from the first pair, and a map within 4 B of the limit was refused.
                    if (!oversized && (rawPropsCount < 16 ? 1 : rawPropsCount < 65_536 ? 3 : 5) + rawPropsBytes > sink.MaxEventPayloadBytes)
                        oversized = true;
                    if (oversized) break;
                    if (rawPropsBuf is null)
                    {
                        rawPropsBuf = _tRawPairs ??= new ArrayBufferWriter<byte>(256);
                        rawPropsBuf.ResetWrittenCount();
                    }
                    foreach (var segment in pair)
                        rawPropsBuf.Write(segment.Span);
                    break;
            }
        }

        LogLevel level = LogLevel.Information;
        if (!levelUtf8.IsEmpty)
            TryParseLevelUtf8(levelUtf8, out level);

        long tsTicks = TryParseTimestampUtf8(tsUtf8, out DateTimeOffset parsed)
            ? parsed.UtcTicks
            : DateTimeOffset.UtcNow.UtcTicks;

        // CLEF @m fallback: a client that sent only a rendered message gets it as template.
        ReadOnlySpan<byte> template = tmplUtf8.IsEmpty ? msgUtf8 : tmplUtf8;

        // ServiceTieRule: @service, unless it is absent or empty, then service.name.
        if (svcUtf8.IsEmpty) svcUtf8 = legacySvc;

        // The last @x, as the field loop's assignment kept the last; never for an event refused below.
        // Its bytes as they lie in the body, not a tree built from them: validated the way the decoder
        // read them, so a value the decoder refused (a non-string type, a torn map) still refuses the
        // batch here, with the same exception, and one it read as no exception (nil, an empty string,
        // a scalar) is none. The sink copies the bytes once, into its batch; nothing decodes them
        // again until a consumer wants a field.
        ReadOnlySpan<byte> exception = default;
        if (hasException && !oversized)
        {
            var slice = sourceSequence.Slice(exceptionAt, exceptionEnd);
            ReadOnlyMemory<byte> raw = slice.IsSingleSegment ? slice.First : slice.ToArray();   // the body is one array
            if (ExceptionInfo.Validate(raw)) exception = raw.Span;
        }

        if (oversized)
        {
            long mapBytes = (rawPropsCount < 16 ? 1 : rawPropsCount < 65_536 ? 3 : 5) + rawPropsBytes;
            progress.InSink = true;
            bool kept = sink.TryIngestOversizedClef(tsTicks, (byte)level, template, mapBytes, traceIdHi, traceIdLo, spanId, svcUtf8);
            progress.InSink = false;
            return kept;
        }

        // header(N) + raw pairs, contiguous in per-thread scratch — no per-event byte[].
        ReadOnlySpan<byte> props = default;
        if (rawPropsBuf is not null && rawPropsCount > 0)
        {
            var outBuf = _tPropsOut ??= new ArrayBufferWriter<byte>(512);
            outBuf.ResetWrittenCount();
            var hw = new MessagePackWriter(outBuf);
            hw.WriteMapHeader(rawPropsCount);
            hw.Flush();
            outBuf.Write(rawPropsBuf.WrittenSpan);
            props = outBuf.WrittenSpan;
        }

        // Every read of the body is behind us: from here to the end of the call, a throw is the
        // sink's. Deliberately not cleared in a finally — the caller reads the flag AFTER the
        // exception, and a sink fault must still say so there.
        progress.InSink = true;
        bool accepted = sink.TryIngestClef(
            tsTicks, (byte)level, template, exception, props,
            traceIdHi, traceIdLo, spanId, svcUtf8);
        progress.InSink = false;
        return accepted;
    }

    /// <summary>
    /// Reads a string value as raw UTF-8 with no allocation. Nil yields an empty span
    /// (matching <c>ReadString()</c> returning null); a non-string value throws, exactly as
    /// <c>ReadString()</c> does, so a malformed field still rejects the batch.
    /// </summary>
    private static ReadOnlySpan<byte> ReadUtf8Value(scoped ref MessagePackReader reader)
    {
        if (reader.TryReadStringSpan(out ReadOnlySpan<byte> span)) return span;
        // Nil, or a truncated string (Skip then throws — the batch is rejected). A string
        // spanning segments cannot occur: StreamBatch reads from contiguous memory.
        reader.Skip();
        return default;
    }

    /// <summary>UTF-8 twin of <see cref="LogLevelExtensions.TryParse(ReadOnlySpan{char}, out LogLevel)"/>.</summary>
    private static bool TryParseLevelUtf8(ReadOnlySpan<byte> value, out LogLevel level)
    {
        if (Ascii.EqualsIgnoreCase(value, "Verbose"u8))     { level = LogLevel.Verbose;     return true; }
        if (Ascii.EqualsIgnoreCase(value, "Debug"u8))       { level = LogLevel.Debug;       return true; }
        if (Ascii.EqualsIgnoreCase(value, "Information"u8)) { level = LogLevel.Information; return true; }
        if (Ascii.EqualsIgnoreCase(value, "Info"u8))        { level = LogLevel.Information; return true; }
        if (Ascii.EqualsIgnoreCase(value, "Warning"u8))     { level = LogLevel.Warning;     return true; }
        if (Ascii.EqualsIgnoreCase(value, "Warn"u8))        { level = LogLevel.Warning;     return true; }
        if (Ascii.EqualsIgnoreCase(value, "Error"u8))       { level = LogLevel.Error;       return true; }
        if (Ascii.EqualsIgnoreCase(value, "Fatal"u8))       { level = LogLevel.Fatal;       return true; }
        level = LogLevel.Information;
        return false;
    }

    /// <summary>
    /// Parses a CLEF <c>@t</c> straight from UTF-8. The round-trip ("O") shape that every
    /// .NET client emits goes through <see cref="Utf8Parser"/> — no string, no culture
    /// machinery, ~10x cheaper than the general parser. Anything else (notably the 3-digit
    /// fractional seconds other Seq clients send) falls back to the exact call the
    /// non-streaming path makes, so the set of accepted inputs is unchanged.
    /// </summary>
    private static bool TryParseTimestampUtf8(ReadOnlySpan<byte> value, out DateTimeOffset result)
    {
        if (value.IsEmpty) { result = default; return false; }

        if (Utf8Parser.TryParse(value, out result, out int consumed, 'O') && consumed == value.Length)
            return true;

        // Non-"O" shape: decode and use the general parser, which is what the batch path has always
        // used — into the stack, never into a buffer as long as the value (round-5 review L-17): a
        // 7.9 MB @t took a 15.9 MB char[], charged to nothing. The parser skips the whitespace around a
        // value, so that is trimmed first; a value still longer than MaxTimestampChars is no timestamp a
        // client sends (the round-trip shape is 33 characters) and is answered as one that does not parse.
        value = value.Trim(" \t\r\n\v\f"u8);
        if (value.IsEmpty || value.Length > MaxTimestampChars) { result = default; return false; }
        Span<char> chars = stackalloc char[MaxTimestampChars];
        int written = Encoding.UTF8.GetChars(value, chars);
        return DateTimeOffset.TryParse(
            chars[..written], null, System.Globalization.DateTimeStyles.RoundtripKind, out result);
    }

    /// <summary>The longest CLEF <c>@t</c>, past the whitespace around it, the general parser is asked to read.</summary>
    private const int MaxTimestampChars = 256;



    // ── Serialise a LogEvent back to msgpack (for replication / export) ──────

    public static byte[] Serialize(LogEvent evt)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        var writer = new MessagePackWriter(buffer);

        // The bytes it arrived in go back out as they are; only a tree set directly is serialised.
        bool hasException = evt.ExceptionMaterialised ? evt.Exception is not null : evt.HasException;
        int propCount = (evt.Properties?.Count ?? 0)
                      + (hasException ? 1 : 0)
                      + 3; // @t, @mt, @l always present

        writer.WriteMapHeader(propCount);

        writer.Write(ClefFields.Timestamp);
        writer.Write(evt.Timestamp.UtcDateTime.ToString("O"));

        writer.Write(ClefFields.Level);
        writer.Write(evt.Level.ToSeqString());

        writer.Write(ClefFields.MessageTemplate);
        writer.Write(evt.MessageTemplate);

        if (hasException)
        {
            writer.Write(ClefFields.Exception);
            if (evt.ExceptionMaterialised) evt.Exception!.Write(ref writer);
            else                           writer.WriteRaw(evt.RawException.Span);
        }

        if (evt.Properties is not null)
        {
            foreach (var (k, v) in evt.Properties)
            {
                writer.Write(k);
                WriteValue(ref writer, v);
            }
        }

        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    // ── Private helpers ──────────────────────────────────────────────────────

    /// <summary>Known CLEF field discriminator — lets the parse loop match keys without allocating.</summary>
    private enum ClefField : byte
    {
        Unknown = 0, Timestamp, MessageTemplate, Level, Message, Exception, TraceId, SpanId, ServiceName,
        LegacyServiceName,
    }

    // ── ServiceTieRule ────────────────────────────────────────────────────────
    //
    // The service has two CLEF keys: `@service` (ClefFields.ServiceName), the header field's own
    // name, and `service.name` (ClefFields.LegacyServiceName), what it was called before — and
    // what the Serilog sink and every Seq-era client still send. Both set the HEADER, and
    // neither is ever kept as a user property: the header is the event's one copy of the
    // service, and a `service.name` property beside it would be unreachable anyway (every
    // filter spelling of it resolves to the header).
    //
    // When a map carries both, `@service` wins WHATEVER THE ORDER: it is the explicit key, while
    // `service.name` is also the natural name for an enricher-added property, and a map's key
    // order is no basis for a rule. An empty or nil `@service` counts as absent, so it does not
    // erase a `service.name` sent beside it. A key repeated in one map keeps its last value, as
    // every repeated CLEF key always has. Both the streaming path and ReadEvent apply it.

    /// <summary>Classifies a CLEF key from its raw UTF-8 bytes — zero allocation (hot path).</summary>
    private static ClefField ClassifyKey(ReadOnlySpan<byte> key) =>
        key.SequenceEqual("@t"u8)            ? ClefField.Timestamp         :
        key.SequenceEqual("@mt"u8)           ? ClefField.MessageTemplate   :
        key.SequenceEqual("@l"u8)            ? ClefField.Level             :
        key.SequenceEqual("@m"u8)            ? ClefField.Message           :
        key.SequenceEqual("@x"u8)            ? ClefField.Exception         :
        key.SequenceEqual("@tr"u8)           ? ClefField.TraceId           :
        key.SequenceEqual("@sp"u8)           ? ClefField.SpanId            :
        key.SequenceEqual("@service"u8)      ? ClefField.ServiceName       :
        key.SequenceEqual("service.name"u8)  ? ClefField.LegacyServiceName :
        ClefField.Unknown;

    /// <summary>Fallback classifier for the rare non-contiguous-key path.</summary>
    private static ClefField ClassifyKey(string? key) => key switch
    {
        ClefFields.Timestamp         => ClefField.Timestamp,
        ClefFields.MessageTemplate   => ClefField.MessageTemplate,
        ClefFields.Level             => ClefField.Level,
        ClefFields.Message           => ClefField.Message,
        ClefFields.Exception         => ClefField.Exception,
        ClefFields.TraceId           => ClefField.TraceId,
        ClefFields.SpanId            => ClefField.SpanId,
        ClefFields.ServiceName       => ClefField.ServiceName,
        ClefFields.LegacyServiceName => ClefField.LegacyServiceName,
        _                            => ClefField.Unknown,
    };

    private static LogEvent ReadEvent(ref MessagePackReader reader, EventId id)
    {
        // Capture the underlying sequence so we can slice raw msgpack bytes for
        // user properties without having to re-encode them later.
        var sourceSequence = reader.Sequence;

        int mapCount = reader.ReadMapHeader();

        string? timestamp       = null;
        string? messageTemplate = null;
        string? levelStr        = null;
        string? messageFallback = null;   // CLEF @m — promoted to @mt only if @mt missing
        ReadOnlyMemory<byte> rawException = default;   // the last @x's bytes, copied out below
        ulong   traceIdHi = 0, traceIdLo = 0, spanId = 0;
        string? serviceName = null;          // @service
        string? legacyServiceName = null;    // service.name — see ServiceTieRule

        ArrayBufferWriter<byte>? rawPropsBuf = null;
        int                      rawPropsCount = 0;

        for (int i = 0; i < mapCount; i++)
        {
            // Remember the position right before the key so we can copy the
            // (key, value) pair as a single msgpack-encoded slice if it turns
            // out to be a user property.
            SequencePosition pairStart = reader.Position;

            // Match the field key as UTF-8 bytes without allocating a string.
            // CLEF events carry ~8 fields each; the old `reader.ReadString()` per
            // key allocated a throwaway string for every field of every event —
            // the dominant managed-allocation source on the ingest hot path.
            ClefField field = reader.TryReadStringSpan(out ReadOnlySpan<byte> keySpan)
                ? ClassifyKey(keySpan)
                : ClassifyKey(reader.ReadString()); // rare: non-contiguous key

            switch (field)
            {
                case ClefField.Timestamp:
                    timestamp = reader.ReadString();
                    break;
                case ClefField.MessageTemplate:
                    messageTemplate = reader.ReadString();
                    break;
                case ClefField.Level:
                    levelStr = reader.ReadString();
                    break;
                case ClefField.Message:
                    // CLEF rendered-message — kept only as a fallback in case @mt is absent.
                    messageFallback = reader.ReadString();
                    break;
                case ClefField.Exception:
                {
                    // The bytes, as the streaming path keeps them (StreamEvent): the event's own copy,
                    // validated as Read would read it, and none at all for a value Read reads as null.
                    SequencePosition valueStart = reader.Position;
                    reader.Skip();
                    byte[] raw = sourceSequence.Slice(valueStart, reader.Position).ToArray();
                    rawException = ExceptionInfo.Validate(raw) ? raw : default;
                    break;
                }
                case ClefField.TraceId:
                {
                    string? hex = reader.ReadString();
                    TraceIdHelper.TryParseTraceId(hex, out traceIdHi, out traceIdLo);
                    break;
                }
                case ClefField.SpanId:
                {
                    string? hex = reader.ReadString();
                    TraceIdHelper.TryParseSpanId(hex, out spanId);
                    break;
                }
                case ClefField.ServiceName:
                    serviceName = reader.ReadString();
                    break;
                case ClefField.LegacyServiceName:
                    legacyServiceName = reader.ReadString();
                    break;
                default:
                    // Skip the value without decoding it; then copy the raw
                    // (key, value) pair bytes straight into rawPropsBuf. This
                    // avoids boxing values into object?, building a dictionary,
                    // and re-serialising them downstream in IngestionEndpoint.
                    reader.Skip();
                    SequencePosition pairEnd = reader.Position;
                    if (rawPropsBuf is null)
                    {
                        // Thread-reused scratch (one request per thread at a time); the
                        // pair bytes are copied into the event's own array below, so
                        // nothing escapes. Avoids an ArrayBufferWriter per event.
                        rawPropsBuf = _tRawPairs ??= new ArrayBufferWriter<byte>(256);
                        rawPropsBuf.Clear();
                    }
                    foreach (var segment in sourceSequence.Slice(pairStart, pairEnd))
                        rawPropsBuf.Write(segment.Span);
                    rawPropsCount++;
                    break;
            }
        }

        LogLevel level = LogLevel.Information;
        if (levelStr is not null)
            LogLevelExtensions.TryParse(levelStr.AsSpan(), out level);

        DateTimeOffset ts = DateTimeOffset.UtcNow;
        if (timestamp is not null &&
            DateTimeOffset.TryParse(timestamp, null,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsed))
        {
            ts = parsed;
        }

        // Materialise RawProperties as a single msgpack map: header(N) + raw pairs.
        // The combined array is the event's own storage (it outlives the parse); only
        // the header/pair scratch writers are thread-reused.
        ReadOnlyMemory<byte> rawProps = ReadOnlyMemory<byte>.Empty;
        if (rawPropsBuf is not null && rawPropsCount > 0)
        {
            var headerBuf = _tHeader ??= new ArrayBufferWriter<byte>(8);
            headerBuf.Clear();
            var headerWriter = new MessagePackWriter(headerBuf);
            headerWriter.WriteMapHeader(rawPropsCount);
            headerWriter.Flush();

            var combined = new byte[headerBuf.WrittenCount + rawPropsBuf.WrittenCount];
            headerBuf.WrittenSpan.CopyTo(combined);
            rawPropsBuf.WrittenSpan.CopyTo(combined.AsSpan(headerBuf.WrittenCount));
            rawProps = combined;
        }

        // CLEF @m fallback: if the client only sent a rendered message, treat it
        // as the template so the UI has something meaningful to display.
        string finalTemplate = !string.IsNullOrEmpty(messageTemplate)
            ? messageTemplate
            : (messageFallback ?? string.Empty);

        return new LogEvent
        {
            Id              = id,
            Timestamp       = ts,
            Level           = level,
            MessageTemplate = finalTemplate,
            RawException    = rawException,
            Properties      = null,
            RawProperties   = rawProps,
            TraceIdHi       = traceIdHi,
            TraceIdLo       = traceIdLo,
            SpanId          = spanId,
            // ServiceTieRule: @service, unless it is absent or empty, then service.name.
            ServiceName     = string.IsNullOrEmpty(serviceName) ? legacyServiceName ?? serviceName : serviceName,
        };
    }

    /// <summary>
    /// How many arrays and maps may lie one in another inside an event's property map before what is deeper is read as
    /// nothing. The readers of a stored event walk its values by recursion, so each of them needs a bound of its own: the
    /// ingest keeps a value as it was sent, and an event may already be on disk or come from a replica.
    ///
    /// <para>One number for every reader — this one, <see cref="MsgPackJsonTranscoder"/> and <c>IndexWalk</c>'s
    /// walk — which have to agree on what is there: a container past it is null, and <c>"&lt;null&gt;"</c> as an element
    /// of an array, as an extension is. 64 is also the most the OTLP/protobuf parser accepts, and the JSON one accepts
    /// less, so nothing that came over OTLP is cut.</para>
    /// </summary>
    public const int MaxValueNesting = 64;

    /// <summary>
    /// The text an element of an array reads as when it is a nil, an extension or a container
    /// nested past <see cref="MaxValueNesting"/> (<see cref="ReadArray"/>). A text of the reader's
    /// own: no byte of the value spells it.
    /// </summary>
    public const string NullElementText = "<null>";

    /// <param name="nesting">The arrays and maps the value lies in, the property map itself not counted.</param>
    private static object? ReadDynamic(ref MessagePackReader reader, int nesting)
    {
        return reader.NextMessagePackType switch
        {
            MessagePackType.Array or MessagePackType.Map when nesting >= MaxValueNesting => SkipAndReturnNull(ref reader),
            MessagePackType.Nil      => ReadNil(ref reader),
            MessagePackType.Boolean  => reader.ReadBoolean() ? BoxedTrue : BoxedFalse,
            MessagePackType.Integer  => ReadInteger(ref reader),
            MessagePackType.Float    => reader.ReadDouble(),
            MessagePackType.String   => reader.ReadString(),
            MessagePackType.Binary   => reader.ReadBytes()?.ToArray(),
            MessagePackType.Array    => ReadArray(ref reader, nesting + 1),
            MessagePackType.Map      => ReadMap(ref reader, nesting + 1),
            _                        => SkipAndReturnNull(ref reader),
        };
    }

    private static readonly object BoxedTrue = true, BoxedFalse = false;

    private static object? SkipAndReturnNull(ref MessagePackReader reader)
    {
        reader.Skip();
        return null;
    }

    private static object? ReadNil(ref MessagePackReader reader)
    {
        reader.ReadNil();
        return null;
    }

    private static object ReadInteger(ref MessagePackReader reader)
    {
        // Only use ulong for true uint64 values that exceed long.MaxValue.
        // All other integer encodings (fixint, uint8..uint32, int8..int64, negative fixint)
        // are safely representable as long via ReadInt64(), which handles all msgpack codes.
        if (reader.NextCode == MessagePackCode.UInt64)
        {
            ulong u = reader.ReadUInt64();
            return u <= (ulong)long.MaxValue ? (object)(long)u : u;
        }
        return (object)reader.ReadInt64();
    }

    private static object[] ReadArray(ref MessagePackReader reader, int nesting)
    {
        int count = reader.ReadArrayHeader();
        var arr   = new object[count];
        // An element ReadDynamic answers null for — a nil, an extension, a container nested too deep — reads as the string
        // "<null>": what the scan compares, what clients are shown (MsgPackJsonTranscoder writes
        // the same text) and what IndexWalk files for it. A change here is a change to
        // all three.
        for (int i = 0; i < count; i++)
            arr[i] = ReadDynamic(ref reader, nesting) ?? NullElementText;
        return arr;
    }

    public static Dictionary<string, object?>? DeserializePropertiesMap(ReadOnlySpan<byte> span)
    {
        if (span.IsEmpty) return null;
        // Pooled copy instead of ToArray() — same reasoning as Deserialize(span) above;
        // ReadMap materialises strings/boxes, nothing references the source buffer after it.
        byte[] rented = LargeArrayPool<byte>.Shared.Rent(span.Length);
        try
        {
            span.CopyTo(rented);
            var reader = new MessagePackReader(rented.AsMemory(0, span.Length));
            return ReadMap(ref reader, nesting: 0);
        }
        catch { return null; }
        finally
        {
            LargeArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Finds ONE top-level key in a properties map and decodes only its value, leaving
    /// every other entry untouched.
    ///
    /// <para>This is the filter's per-event property read. Going through
    /// <see cref="DeserializePropertiesMap"/> built the WHOLE map for it — a dictionary, a
    /// string per key, a box per value, recursively through nested maps and arrays — for
    /// every event a scan touches, when the predicate wanted one value. Here the map is
    /// walked in place over the event's own buffer (no copy: the reader takes the memory
    /// directly), keys are compared as UTF-8 bytes, and values are skipped until the match.</para>
    ///
    /// <para>Ordinal comparison, matching the dictionary's default comparer, so a probe and
    /// a lookup can never disagree about which key is which.</para>
    /// </summary>
    /// <returns>True when the key was present; <paramref name="value"/> is then its decoded value.</returns>
    public static bool TryReadProperty(ReadOnlyMemory<byte> map, ReadOnlySpan<char> key, out object? value)
        => Probe(map, key, ProbeWant.Decode, out value, out _, default, out _, out _, out _, out _, out _);

    /// <summary>
    /// Presence of a key WITHOUT decoding its value — used where only "is there anything
    /// under this name" matters, so a nested subtree is never built just to be discarded.
    /// </summary>
    /// <param name="isNil">Its value reads as null: a nil, or an extension.</param>
    public static bool HasProperty(ReadOnlyMemory<byte> map, ReadOnlySpan<char> key, out bool isNil)
        => HasProperty(map, key, out isNil, out _);

    /// <inheritdoc cref="HasProperty(ReadOnlyMemory{byte}, ReadOnlySpan{char}, out bool)"/>
    /// <param name="isArray">Its value is an array, each element of which is a value of its own to a predicate.</param>
    public static bool HasProperty(ReadOnlyMemory<byte> map, ReadOnlySpan<char> key, out bool isNil, out bool isArray)
    {
        bool isThere = Probe(map, key, ProbeWant.Presence, out _, out var type, default, out _, out _, out _, out _, out _);
        isNil   = type is MessagePackType.Nil or MessagePackType.Extension;
        isArray = type is MessagePackType.Array;
        return isThere;
    }

    /// <summary>
    /// A string-valued property decoded straight into the CALLER'S buffer — no string, no box,
    /// nothing on the heap at all.
    ///
    /// <para>This is what a text predicate wants per scanned event. <see cref="TryReadProperty"/>
    /// already avoided building the whole map, but it still handed back <c>object?</c>, so every
    /// candidate event a <c>like '%…%'</c> touched allocated one string for the value and threw
    /// it away — ~62 B per event, per predicate, on a scan that evaluates hundreds of thousands
    /// of them to return a few hundred rows.</para>
    ///
    /// <para>Deliberately narrow. It answers only for a top-level key whose value is a msgpack
    /// STRING that fits <paramref name="destination"/>; an array, a nested map, a number and an
    /// over-long value all return false with <paramref name="keyPresent"/> telling the caller
    /// which it was, so the caller can fall back to the general road for the first three and
    /// stop immediately for a key the event does not carry. The last-wins duplicate-key rule is
    /// the one walk below, shared with every other probe, so the two can never disagree.</para>
    /// </summary>
    /// <param name="destination">Buffer the value's UTF-16 characters are written into.</param>
    /// <param name="charsWritten">Length of the value in <paramref name="destination"/>.</param>
    /// <param name="keyPresent">
    /// True when the key WAS on the event, whatever its value turned out to be. False is a
    /// positive statement — this event does not carry the key — so a caller that has already
    /// established the key is a plain top-level name needs no second lookup to answer null.
    /// </param>
    public static bool TryReadPropertyText(
        ReadOnlyMemory<byte> map, ReadOnlySpan<char> key,
        Span<char> destination, out int charsWritten, out bool keyPresent)
        => Probe(map, key, ProbeWant.Text, out _, out _, destination, out charsWritten, out _, out _, out _, out keyPresent);

    /// <summary>
    /// A numeric property as a <see cref="double"/> without the box <see cref="TryReadProperty"/>
    /// would hand back. Integers, unsigned integers and floats all answer; anything else returns
    /// false and leaves the caller on the general road.
    /// </summary>
    /// <param name="keyPresent">As for <see cref="TryReadPropertyText"/>.</param>
    public static bool TryReadPropertyNumber(
        ReadOnlyMemory<byte> map, ReadOnlySpan<char> key, out double number, out bool keyPresent)
        => Probe(map, key, ProbeWant.Number, out _, out _, default, out _, out number, out _, out _, out keyPresent);

    /// <summary>
    /// <see cref="TryReadPropertyNumber(ReadOnlyMemory{byte}, ReadOnlySpan{char}, out double, out bool)"/>,
    /// and the number as it was written: an integer EXACTLY in <paramref name="integer"/>, with
    /// <paramref name="isInteger"/> set — a msgpack integer past 2^53, which the double rounds, is
    /// still the integer it was — and a float in <paramref name="number"/> alone. Still no box.
    /// </summary>
    public static bool TryReadPropertyNumber(
        ReadOnlyMemory<byte> map, ReadOnlySpan<char> key,
        out double number, out Int128 integer, out bool isInteger, out bool keyPresent)
        => Probe(map, key, ProbeWant.Number, out _, out _, default, out _, out number, out integer, out isInteger, out keyPresent);

    /// <summary>What the caller wants out of the one walk below.</summary>
    private enum ProbeWant : byte
    {
        /// <summary>Is the key there at all (and of what type is its value)?</summary>
        Presence,
        /// <summary>Decode the value to <c>object?</c>, boxing as the dictionary would.</summary>
        Decode,
        /// <summary>Write a string value into the caller's char buffer.</summary>
        Text,
        /// <summary>Read a numeric value as a double.</summary>
        Number,
    }

    private static bool Probe(
        ReadOnlyMemory<byte> map, ReadOnlySpan<char> key, ProbeWant want,
        out object? value, out MessagePackType type,
        Span<char> destination, out int charsWritten, out double number, out Int128 integer, out bool isInteger, out bool keyPresent)
    {
        value        = null;
        type         = MessagePackType.Unknown;
        charsWritten = 0;
        number       = 0;
        integer      = 0;
        isInteger    = false;
        keyPresent   = false;
        if (map.IsEmpty) return false;

        int byteCount = Encoding.UTF8.GetByteCount(key);
        // Stack for the names anyone actually writes; heap only for absurd ones, so the
        // probe always runs and the caller never needs a second code path.
        Span<byte> keyUtf8 = byteCount <= 256 ? stackalloc byte[256] : new byte[byteCount];
        keyUtf8 = keyUtf8[..byteCount];
        Encoding.UTF8.GetBytes(key, keyUtf8);

        try
        {
            var reader = new MessagePackReader(map);
            if (reader.NextMessagePackType != MessagePackType.Map) return false;

            int count = reader.ReadMapHeader();

            // LAST occurrence wins, which is why the walk cannot stop at the first hit:
            // the dictionary is built with dict[key] = value, so a repeated key keeps the
            // LAST one, and the ingest path really does repeat keys — OTLP concatenates
            // resource attributes and record attributes into one flat map with no dedup,
            // so anything set at both levels appears twice. Returning the first would make
            // a probe and a lookup disagree about the same event, and which one ran would
            // depend on whether something else had already materialised the map.
            bool found = false;
            MessagePackReader hit = default;   // positioned at the winning VALUE
            for (int i = 0; i < count; i++)
            {
                bool isMatch;
                if (reader.NextMessagePackType == MessagePackType.String)
                    isMatch = ReadKey(ref reader).SequenceEqual(keyUtf8);
                else
                {
                    reader.Skip();           // a key that is not a string cannot match
                    isMatch = false;
                }

                if (isMatch)
                {
                    found = true;
                    hit   = reader;          // struct copy: a bookmark at this value
                    type  = reader.NextMessagePackType;
                }
                reader.Skip();               // step over the value and try the next entry
            }

            if (found)
            {
                keyPresent = true;
                switch (want)
                {
                    case ProbeWant.Decode:
                        value = ReadDynamic(ref hit, nesting: 0);
                        return true;

                    case ProbeWant.Text:
                        // Only a msgpack string answers here, and only when it fits. Anything
                        // else leaves keyPresent true and the result false, which is the
                        // caller's signal to take the general road rather than to conclude the
                        // event has no such property.
                        if (hit.NextMessagePackType != MessagePackType.String) return false;
                        if (!hit.TryReadStringSpan(out ReadOnlySpan<byte> utf8))
                        {
                            // Defensive: properties arrive as one contiguous buffer, so a value
                            // that spans segments does not occur here. Hand it to the caller's
                            // fallback rather than growing a second decode path for it.
                            return false;
                        }
                        // ONE pass, not two: GetCharCount followed by GetChars walks the bytes
                        // twice to answer a question the transcode answers on its own. Utf8
                        // .ToUtf16 reports DestinationTooSmall instead, which is the "it does
                        // not fit, use the general road" answer this method already owes its
                        // caller. Nothing is written into `destination` that the caller can
                        // see, because a false return means charsWritten stays 0.
                        var status = System.Text.Unicode.Utf8.ToUtf16(
                            utf8, destination, out _, out int chars, replaceInvalidSequences: true);
                        if (status != System.Buffers.OperationStatus.Done) return false;
                        charsWritten = chars;
                        return true;

                    case ProbeWant.Number:
                        switch (hit.NextMessagePackType)
                        {
                            case MessagePackType.Integer:
                                // Mirrors ReadInteger: only a true uint64 above long.MaxValue
                                // is read unsigned, so the value is the one the boxing road
                                // would have produced, converted the same way.
                                if (hit.NextCode == MessagePackCode.UInt64)
                                {
                                    ulong u = hit.ReadUInt64();
                                    number  = u <= (ulong)long.MaxValue ? (long)u : u;
                                    integer = u;
                                }
                                else
                                {
                                    long l  = hit.ReadInt64();
                                    number  = l;
                                    integer = l;
                                }
                                isInteger = true;
                                return true;

                            case MessagePackType.Float:
                                number = hit.ReadDouble();
                                return true;

                            default:
                                return false;
                        }

                    default:                       // ProbeWant.Presence
                        return true;
                }
            }
        }
        catch { /* malformed map — same answer as the full deserialiser: nothing */ }
        return false;
    }

    private static readonly byte[] EmptyKey = [];

    private static ReadOnlySpan<byte> ReadKey(ref MessagePackReader reader)
    {
        if (reader.TryReadStringSpan(out ReadOnlySpan<byte> span)) return span;
        // Rare: the string spans buffer segments. Properties arrive as one contiguous
        // buffer, so this is defensive rather than reachable.
        var seq = reader.ReadStringSequence();
        return seq.HasValue ? seq.Value.ToArray() : EmptyKey;
    }

    private static Dictionary<string, object?> ReadMap(ref MessagePackReader reader, int nesting)
    {
        int count = reader.ReadMapHeader();
        var dict  = new Dictionary<string, object?>(count);
        for (int i = 0; i < count; i++)
        {
            // A key that is not a string names nothing a filter can ask for: the pair is skipped
            // and the map read on, as Probe skips such a key at the top level. msgpack allows any
            // key, and the project's own Serilog sink writes a Dictionary<int, …> property's keys
            // as integers. Read as a string, such a key threw, and the catch around the read
            // answered as if nothing were there: DeserializePropertiesMap lost the WHOLE map (free
            // text and every nested path saw no properties on the event), and Probe, decoding a
            // value that held such a map — an array of maps, say — answered that the property was
            // absent. IndexWalk's walk skips the pair the same way.
            if (reader.NextMessagePackType != MessagePackType.String)
            {
                reader.Skip();   // the key
                reader.Skip();   // its value
                continue;
            }
            string k = reader.ReadString()!;
            dict[k]  = ReadDynamic(ref reader, nesting);
        }
        return dict;
    }

    private static void WriteValue(ref MessagePackWriter writer, object? value)
    {
        switch (value)
        {
            case null:                              writer.WriteNil();              break;
            case bool b:                            writer.Write(b);               break;
            case int i:                             writer.Write(i);               break;
            case long l:                            writer.Write(l);               break;
            case double d:                          writer.Write(d);               break;
            case float f:                           writer.Write(f);               break;
            case string s:                          writer.Write(s);               break;
            case byte[] bytes:                      writer.Write(bytes);           break;
            case ulong u:                           writer.Write(u);               break;
            case Dictionary<string, object?> dict:
                writer.WriteMapHeader(dict.Count);
                foreach (var (k, v) in dict) { writer.Write(k); WriteValue(ref writer, v); }
                break;
            case object[] arr:
                writer.WriteArrayHeader(arr.Length);
                foreach (var item in arr) WriteValue(ref writer, item);
                break;
            default:                                writer.Write(value.ToString()); break;
        }
    }
}
