using MessagePack;
using System.Buffers;
using Ameto.Core;
using Ameto.Otel.Models;

namespace Ameto.Otel;

/// <summary>
/// Maps an OTLP <see cref="ExportLogsServiceRequest"/> (JSON model) to
/// <see cref="LogEvent"/> objects.
///
/// Mapping rules:
/// - <c>body.stringValue</c>     → <c>@mt</c> (message template) — unless the record carries its
///   template beside a rendered body, in the attribute <c>{OriginalFormat}</c>: then that is
///   <c>@mt</c> and the attribute leaves the properties (<see cref="TemplateAttribute"/>)
/// - <c>severityNumber</c>       → <c>@l</c>  (log level)
/// - <c>attributes</c>           → structured properties
/// - <c>resource.attributes</c>  → added as properties, except the first <c>service.name</c>
///   when it is a non-empty string: that becomes the event's <c>@service</c> header field instead
///   (one copy, not two)
/// - <c>traceId</c> / <c>spanId</c> → properties <c>TraceId</c> / <c>SpanId</c>
///   (enables log↔trace correlation in the query UI)
///
/// <para>No longer on the request path: JSON streams through <see cref="OtlpLogStreamParser"/>
/// and protobuf through <see cref="OtlpLogProtoParser"/>, neither of which builds this object
/// model. It stays as the reference BOTH of those are pinned to — <c>OtlpStreamingParityTests</c>
/// and <c>OtlpLogProtoParityTests</c> map every payload through here and compare the result byte
/// for byte. The mapping rules above are therefore still the specification; this is just no
/// longer the code that runs.</para>
/// </summary>
public static class OtlpLogMapper
{
    public static List<LogEvent> Map(ExportLogsServiceRequest request, uint nodeId)
    {
        // Pre-count to avoid List<T> internal reallocations
        int total = 0;
        foreach (var rl in request.ResourceLogs ?? [])
            foreach (var sl in rl.ScopeLogs ?? [])
                total += sl.LogRecords?.Count ?? 0;

        var result = new List<LogEvent>(total);
        uint seq = (uint)Environment.TickCount;

        foreach (var rl in request.ResourceLogs ?? [])
        {
            // Hold OTLP list reference directly — avoids Dictionary<> allocation per resource
            var resourceAttrs = rl.Resource?.Attributes;

            foreach (var sl in rl.ScopeLogs ?? [])
            foreach (var rec in sl.LogRecords ?? [])
            {
                var ev = MapRecord(rec, resourceAttrs, nodeId, seq++);
                if (ev is not null) result.Add(ev);
            }
        }
        return result;
    }

    private static LogEvent? MapRecord(
        OtlpLogRecord rec,
        List<OtlpKeyValue>? resourceAttrs,
        uint nodeId,
        uint seq)
    {
        long nanos = OtlpTraceMapper.ParseNanoString(rec.TimeUnixNano);
        var ts = nanos > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(nanos / 1_000_000)
            : DateTimeOffset.UtcNow;
        var level = MapSeverity(rec.SeverityNumber, rec.SeverityText);
        string mt = rec.Body?.StringValue ?? string.Empty;

        // The template a sender carried beside a rendered body: it is the event's template, and the
        // attribute it came in leaves the property map — one copy, as with the service below.
        int templateAttr = TemplateAttribute(rec.Attributes, mt);
        if (templateAttr >= 0) mt = rec.Attributes![templateAttr].Value!.StringValue!;

        // Extract first-class correlation fields directly
        TraceIdHelper.TryParseTraceId(rec.TraceId, out ulong traceIdHi, out ulong traceIdLo);
        TraceIdHelper.TryParseSpanId(rec.SpanId, out ulong spanId);

        // The service: the FIRST resource attribute named service.name decides. A non-empty
        // string becomes the event's header field (@service) and leaves the property map — the
        // header is the event's one copy, and every filter spelling of the service reads it, so
        // a property beside it was a duplicate nothing could reach. Any other value gives no
        // service and stays an ordinary property, as does every later service.name.
        string? serviceName = null;
        int     serviceAttr = -1;
        if (resourceAttrs is not null)
            for (int j = 0; j < resourceAttrs.Count; j++)
                if (resourceAttrs[j].Key == ClefFields.LegacyServiceName)
                {
                    if (resourceAttrs[j].Value?.StringValue is { Length: > 0 } service)
                    {
                        serviceName = service;
                        serviceAttr = j;
                    }
                    break;
                }

        // Serialize all props directly — no intermediate Dictionary<> clone per record
        var rawProps = SerializeAllProps(resourceAttrs, serviceAttr, rec.Attributes, templateAttr, rec.TraceId, rec.SpanId);

        return new LogEvent
        {
            Id              = new EventId(nodeId, seq),
            Timestamp       = ts,
            Level           = level,
            MessageTemplate = mt,
            Properties      = null,   // RawProperties is authoritative; no dict alloc
            RawProperties   = rawProps,
            TraceIdHi       = traceIdHi,
            TraceIdLo       = traceIdLo,
            SpanId          = spanId,
            ServiceName     = serviceName,
        };
    }

    // ── The template beside a rendered body ───────────────────────────────────

    /// <summary>
    /// The index of the record attribute that is the event's template, or -1: the rule that
    /// <see cref="OtlpMessageTemplate"/> describes and gives its reasons for, written out here on the
    /// object model — the parsers ask it of the bytes they wrote, and are pinned to this.
    ///
    /// <para>The FIRST attribute named <c>{OriginalFormat}</c> decides. It is the template when it is
    /// a non-empty string, every hole in it names one — and only one — of the record's attributes,
    /// and its text outside the holes is the body's: the body begins with what stands before the
    /// first hole, ends with what stands after the last and holds the pieces between in their order
    /// (with no hole, the template is the body). A record with no string body, or an empty one, is
    /// not compared. A hole is what the page's renderer takes for one: a <c>{</c>, the first
    /// <c>}</c> after it, and at least one character between; its name is the text before the first
    /// <c>:</c> or <c>,</c>, trimmed, without one leading <c>@</c> or <c>$</c> — and a name that has
    /// more for the page to trim (a white space that is not ASCII, at either end) is no name to
    /// look up.</para>
    /// </summary>
    /// <param name="body">The record's body when it is a string.</param>
    private static int TemplateAttribute(List<OtlpKeyValue>? attrs, string body)
    {
        if (attrs is null) return -1;
        int index = attrs.FindIndex(static kv => kv.Key == OtlpMessageTemplate.KeyText);
        if (index < 0 || attrs[index].Value?.StringValue is not { Length: > 0 } template) return -1;

        bool compare = body.Length != 0;
        int  holes   = 0;
        int  text    = 0;   // where the template's text after the last hole begins
        int  read    = 0;   // how much of the body the text before it has taken
        for (int open = template.IndexOf('{'); open >= 0;)
        {
            int close = template.IndexOf('}', open + 1);
            if (close < 0) break;
            if (close == open + 1)
            {
                open = template.IndexOf('{', close);
                continue;
            }
            if (++holes > OtlpMessageTemplate.MaxHoles) return -1;

            string name = template[(open + 1)..close].Split(':')[0].Split(',')[0].Trim(' ', '\t', '\n', '\v', '\f', '\r');
            if (name.Length != 0 && (IsWideSpace(name[0]) || IsWideSpace(name[^1]))) return -1;
            if (name.StartsWith('@') || name.StartsWith('$')) name = name[1..];
            if (attrs.Count(kv => kv.Key == name) != 1) return -1;

            if (compare)
            {
                string piece = template[text..open];
                int found = holes == 1 ? (body.StartsWith(piece, StringComparison.Ordinal) ? 0 : -1)
                                       : body.IndexOf(piece, read, StringComparison.Ordinal);
                if (found < 0) return -1;
                read = found + piece.Length;
            }
            text = close + 1;
            open = template.IndexOf('{', close + 1);
        }
        if (compare)
        {
            string tail = template[text..];
            if (holes == 0 ? body != template : body.Length - read < tail.Length || !body.EndsWith(tail, StringComparison.Ordinal)) return -1;
        }
        return index;
    }

    /// <summary>A white space the page's trim takes and the trim above does not: every one that is not ASCII.</summary>
    private static bool IsWideSpace(char c) => c >= 0x80 && (char.IsWhiteSpace(c) || c == '\uFEFF');

    // ── Serialization ─────────────────────────────────────────────────────────

    /// <summary>
    /// Writes resource + record attributes directly to a msgpack map without
    /// cloning into an intermediate <see cref="Dictionary{TKey,TValue}"/>.
    /// Uses <see cref="ArrayBufferWriter{T}"/> to avoid MemoryStream + ToArray() double-copy.
    /// </summary>
    /// <param name="skipResourceAttr">Index of the resource attribute that became the header
    /// service, which the map does not repeat; -1 when none did.</param>
    /// <param name="skipRecordAttr">Index of the record attribute that became the template, which
    /// the map does not repeat either; -1 when none did.</param>
    private static ReadOnlyMemory<byte> SerializeAllProps(
        List<OtlpKeyValue>? resourceAttrs,
        int skipResourceAttr,
        List<OtlpKeyValue>? recordAttrs,
        int skipRecordAttr,
        string? traceId,
        string? spanId)
    {
        int count = CountValidKeys(resourceAttrs) - (skipResourceAttr >= 0 ? 1 : 0)
                  + CountValidKeys(recordAttrs) - (skipRecordAttr >= 0 ? 1 : 0)
                  + (string.IsNullOrEmpty(traceId) ? 0 : 1)
                  + (string.IsNullOrEmpty(spanId)  ? 0 : 1);
        if (count == 0) return ReadOnlyMemory<byte>.Empty;

        var buf = new ArrayBufferWriter<byte>(count * 32);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(count);
        WriteKeyValues(ref w, resourceAttrs, skipResourceAttr);
        WriteKeyValues(ref w, recordAttrs, skipRecordAttr);
        if (!string.IsNullOrEmpty(traceId)) { w.Write("@tr"); w.Write(traceId); }
        if (!string.IsNullOrEmpty(spanId))  { w.Write("@sp"); w.Write(spanId);  }
        w.Flush();
        return buf.WrittenMemory;
    }

    private static int CountValidKeys(List<OtlpKeyValue>? kvs)
    {
        if (kvs is null) return 0;
        int c = 0;
        for (int i = 0; i < kvs.Count; i++)
            if (kvs[i].Key is not null) c++;
        return c;
    }

    private static void WriteKeyValues(ref MessagePackWriter w, List<OtlpKeyValue>? kvs, int skip)
    {
        if (kvs is null) return;
        for (int i = 0; i < kvs.Count; i++)
        {
            var kv = kvs[i];
            if (kv.Key is null || i == skip) continue;
            w.Write(kv.Key);
            WriteAnyValue(ref w, kv.Value);
        }
    }

    /// <summary>
    /// Writes an <see cref="OtlpAnyValue"/> directly into a <see cref="MessagePackWriter"/>
    /// without boxing into an intermediate <c>object?</c>.
    /// </summary>
    private static void WriteAnyValue(ref MessagePackWriter w, OtlpAnyValue? v)
    {
        if (v is null)                { w.WriteNil(); return; }
        if (v.StringValue is not null)  { w.Write(v.StringValue); return; }
        if (v.BoolValue.HasValue)       { w.Write(v.BoolValue.Value); return; }
        if (v.DoubleValue.HasValue)     { w.Write(v.DoubleValue.Value); return; }
        if (v.IntValue is not null && long.TryParse(v.IntValue, out var l)) { w.Write(l); return; }
        if (v.ArrayValue?.Values is { } arr)
        {
            w.WriteArrayHeader(arr.Count);
            for (int i = 0; i < arr.Count; i++) // for loop — no LINQ iterator
                WriteAnyValue(ref w, arr[i]);
            return;
        }
        if (v.KvlistValue?.Values is { } kvl)
        {
            int cnt = CountValidKeys(kvl);
            w.WriteMapHeader(cnt);
            for (int i = 0; i < kvl.Count; i++)
            {
                if (kvl[i].Key is null) continue;
                w.Write(kvl[i].Key!);
                WriteAnyValue(ref w, kvl[i].Value);
            }
            return;
        }
        w.WriteNil();
    }

    /// <summary>
    /// OTLP severity number → Ameto level.
    /// Fallback uses <see cref="ReadOnlySpan{T}"/> comparison to avoid
    /// <c>ToUpperInvariant()</c> string allocation.
    /// </summary>
    private static LogLevel MapSeverity(int severityNumber, string? severityText)
    {
        if (severityNumber >= 21) return LogLevel.Fatal;
        if (severityNumber >= 17) return LogLevel.Error;
        if (severityNumber >= 13) return LogLevel.Warning;
        if (severityNumber >= 9)  return LogLevel.Information;
        if (severityNumber >= 5)  return LogLevel.Debug;
        if (severityNumber >= 1)  return LogLevel.Verbose;

        if (severityText is null) return LogLevel.Information;
        var sv = severityText.AsSpan();
        if (sv.StartsWith("FATAL", StringComparison.OrdinalIgnoreCase)) return LogLevel.Fatal;
        if (sv.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase)) return LogLevel.Error;
        if (sv.Equals("WARN",    StringComparison.OrdinalIgnoreCase) ||
            sv.Equals("WARNING", StringComparison.OrdinalIgnoreCase))   return LogLevel.Warning;
        if (sv.Equals("INFO",        StringComparison.OrdinalIgnoreCase) ||
            sv.Equals("INFORMATION", StringComparison.OrdinalIgnoreCase)) return LogLevel.Information;
        if (sv.StartsWith("DEBUG", StringComparison.OrdinalIgnoreCase)) return LogLevel.Debug;
        if (sv.StartsWith("TRACE", StringComparison.OrdinalIgnoreCase)) return LogLevel.Verbose;
        return LogLevel.Information;
    }
}
