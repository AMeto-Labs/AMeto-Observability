using System.Text;
using System.Text.Json;
using Google.Protobuf;
using MessagePack;
using Ameto.Otel;
using Ameto.Otel.Models;
using Ameto.Tracing;
using Xunit;
using Xunit.Abstractions;

namespace Ameto.Perf;

/// <summary>
/// THE TWO STREAMING TRACE PARSERS, OVER THE SAME LOGICAL PAYLOAD, MUST AGREE.
///
/// <para>Each is pinned to the reflection DOM path by a parity suite of its own —
/// <c>OtlpTraceProtoParityTests</c> (protobuf vs <c>OtlpProtoDecoder</c>) and
/// <c>OtlpTraceStreamingParityTests</c> (JSON vs <c>JsonSerializer</c>) — and NEITHER of those
/// compares the two parsers. That left the promotion rules, which both parsers implement by hand
/// and neither DOM oracle exercises in the shapes below, free to drift apart on the road nobody
/// tests: protobuf is what every SDK exporter and the collector send, JSON is what a curl and
/// the docs use.</para>
///
/// <para><b>It had drifted, twice</b>, and this file is written around the two cases:</para>
/// <list type="number">
/// <item><b>The status latch.</b> <c>OtlpTraceMapper.ExtractHttpStatusCode</c> <c>break</c>s at
/// the first <c>http.response.status_code</c> that parses, so the FIRST one wins. The protobuf
/// parser latched; the JSON parser re-tested a <c>httpFromNew</c> flag but never blocked on it,
/// so a span carrying the key twice came back 500 over protobuf and 503 over JSON.</item>
/// <item><b>The status parse.</b> <c>short.TryParse</c> takes the whole string or nothing. The
/// protobuf parser checked <c>consumed == length</c>; the JSON parser discarded the count, so
/// <c>"200abc"</c> promoted as 200 there and as nothing everywhere else.</item>
/// </list>
///
/// <para><b>Three oracles, not two.</b> Two parsers that agree can still be wrong together — one
/// hand edits both, or edits one and the literal beside it — so the same protobuf payload also
/// goes through the path neither of them is, <c>OtlpProtoDecoder.DecodeTraces</c> +
/// <c>OtlpTraceMapper.Map</c>, and the promotions are read off that as well. It is the definition
/// the streaming parsers reproduce, and the one shape it cannot state (an array attribute, which
/// its decoder drops to nil) is asserted AS that difference rather than skipped.</para>
///
/// <para>The comparison is field by field and the attribute map is compared as BYTES, because key
/// order and msgpack encoding are both part of what lands in a <c>.trc</c> segment. Both payloads
/// are written out in full in this file, side by side, so that changing one and not the other is
/// visible in the diff rather than only in a failure.</para>
/// </summary>
public sealed class OtlpTraceRouteParityTests
{
    private readonly ITestOutputHelper _out;
    public OtlpTraceRouteParityTests(ITestOutputHelper o) => _out = o;

    [Fact]
    public void The_two_streaming_parsers_agree_on_one_payload()
    {
        byte[] proto  = ProtoPayload();
        var fromProto = OtlpTraceProtoParser.Parse(proto);
        var fromJson  = OtlpTraceStreamParser.Parse(Encoding.UTF8.GetBytes(JsonPayload));

        _out.WriteLine($"protobuf {fromProto.Count} span(s), JSON {fromJson.Count} span(s)");
        for (int i = 0; i < Math.Min(fromProto.Count, fromJson.Count); i++)
            _out.WriteLine($"  [{i}] {fromProto[i].Name,-22} http={fromProto[i].HttpStatusCode,-4} "
                         + $"svc={fromProto[i].ServiceName,-12} attrs={fromProto[i].AttributesBytes.Length} B");

        Assert.Equal(fromProto.Count, fromJson.Count);

        for (int i = 0; i < fromProto.Count; i++)
        {
            var p = fromProto[i];
            var j = fromJson[i];

            Assert.Equal(p.TraceId,           j.TraceId);
            Assert.Equal(p.SpanId,            j.SpanId);
            Assert.Equal(p.ParentSpanId,      j.ParentSpanId);
            Assert.Equal(p.StartTimeUnixNano, j.StartTimeUnixNano);
            Assert.Equal(p.DurationNanos,     j.DurationNanos);
            Assert.Equal(p.Name,              j.Name);
            Assert.Equal(p.ServiceName,       j.ServiceName);
            Assert.Equal(p.Kind,              j.Kind);
            Assert.Equal(p.Status,            j.Status);
            Assert.Equal(p.HttpStatusCode,    j.HttpStatusCode);
            Assert.True(p.AttributesBytes.AsSpan().SequenceEqual(j.AttributesBytes),
                $"attribute msgpack differs on span #{i} ({p.Name}):\n"
              + $"  protobuf {Convert.ToHexString(p.AttributesBytes)}\n"
              + $"  json     {Convert.ToHexString(j.AttributesBytes)}");
        }

        // AND THE ANSWERS THEMSELVES, so a parser that has drifted into agreement with the other
        // rather than with the DOM mapper is still caught. Both payloads carry four spans; the
        // CLIENT span pointing at this server's own receiver is dropped by both, leaving three.
        Assert.Equal(3, fromProto.Count);

        // The latch: the FIRST http.response.status_code wins, and the second is only an
        // attribute. This is OtlpTraceMapper's `break`.
        Assert.Equal("latched",     fromProto[0].Name);
        Assert.Equal((short)500,    fromProto[0].HttpStatusCode);

        // The whole string or nothing: "200abc" is not a status on any route.
        Assert.Equal("partial",     fromProto[1].Name);
        Assert.Equal((short)0,      fromProto[1].HttpStatusCode);

        // A duplicate resource service.name: the FIRST string-valued one is the service, and
        // NEITHER copy reaches the attribute map.
        Assert.Equal("last",        fromProto[2].Name);
        Assert.Equal("Wallet.API",  fromProto[2].ServiceName);
        Assert.Equal((short)404,    fromProto[2].HttpStatusCode);   // a new-key status as a string

        var attrs = Attrs(fromProto[2].AttributesBytes);
        Assert.False(attrs.ContainsKey("service.name"));
        Assert.Equal("srv-01", attrs["host.name"]);
        Assert.Equal(true,     attrs["retry"]);
        Assert.Equal(12.75,    attrs["duration_ms"]);
        Assert.Equal("404",    attrs["http.response.status_code"]);  // promoted AND kept
        Assert.Equal(new object?[] { "a", "b" }, attrs["tags"]);

        // ── AND THE THIRD ORACLE ─────────────────────────────────────────────────
        //
        // The literals above are written here, which makes them a statement about this file and
        // not yet about the mapper the parsers reproduce: the same hand that moves a parser can
        // move a literal beside it. So the SAME protobuf bytes go through the path neither
        // streaming parser is, OtlpProtoDecoder.DecodeTraces + OtlpTraceMapper.Map, and the three
        // promotions are read off IT.
        var fromDom = OtlpTraceMapper.Map(OtlpProtoDecoder.DecodeTraces(proto, proto.Length));

        Assert.Equal(3, fromDom.Count);                             // the same self-ingest drop
        Assert.Equal("latched",     fromDom[0].Name);
        Assert.Equal((short)500,    fromDom[0].HttpStatusCode);     // the break, in the original
        Assert.Equal("partial",     fromDom[1].Name);
        Assert.Equal((short)0,      fromDom[1].HttpStatusCode);     // short.TryParse on "200abc"
        Assert.Equal("last",        fromDom[2].Name);
        Assert.Equal("Wallet.API",  fromDom[2].ServiceName);
        Assert.Equal((short)404,    fromDom[2].HttpStatusCode);

        // The blob as well, for the two spans whose values the DOM decoder can state at all.
        for (int i = 0; i < 2; i++)
            Assert.True(fromDom[i].AttributesBytes.AsSpan().SequenceEqual(fromProto[i].AttributesBytes),
                $"attribute msgpack differs from the DOM on span #{i} ({fromDom[i].Name}):\n"
              + $"  dom      {Convert.ToHexString(fromDom[i].AttributesBytes)}\n"
              + $"  streamed {Convert.ToHexString(fromProto[i].AttributesBytes)}");

        // The third span carries the ONE shape the DOM cannot state: its decoder has no case for
        // AnyValue field 5, so `tags` arrives as nil where both streaming parsers encode the
        // array — a deliberate divergence in the client's favour, recorded by
        // OtlpTraceProtoParityTests.EncodesArrayValues_TheDomPathDroppedToNil and asserted here
        // rather than skipped, so that a parser quietly REGRESSING to nil is still a failure.
        // Every other pair in that map is compared by value.
        var domAttrs = Attrs(fromDom[2].AttributesBytes);
        Assert.Null(domAttrs["tags"]);
        foreach (string key in (string[])["host.name", "retry", "duration_ms", "http.response.status_code"])
            Assert.Equal(attrs[key], domAttrs[key]);
        Assert.False(domAttrs.ContainsKey("service.name"));
    }

    /// <summary>
    /// A span's map begins with the pairs of its resource, and how many bytes those are goes with it: the log and the segments keep them once for
    /// all spans of a sender. Said too long, a span's own pairs would be taken for its sender's; said too short, they would be kept
    /// again with every span. So it is held against the bytes themselves, on all four roads.
    /// </summary>
    [Fact]
    public void How_long_the_resources_pairs_are_is_said_of_every_span_on_every_road()
    {
        (string Key, string Value)[][] resources =
        [
            [("service.name", "billing"), ("host.name", "srv-01"), ("k8s.pod.name", "billing-7c9d-платёж"), ("service.version", "1.2.3")],
            [("host.name", "srv-02"), ("service.name", "gateway")],
            [("service.name", "alone")],
            [],
        ];
        int[] own = [0, 1, 12, 13, 40];                          // three of the resource's and thirteen of its own: the head of the map is two bytes longer
        static (string Key, string Value)[] Own(int count) => [.. Enumerable.Range(0, count).Select(static i => ("own." + i, "value " + i))];
        static string Id(int block, int span) => $"{block + 1:x2}000000000000{span + 1:x2}";

        byte[] proto = [.. resources.SelectMany((resource, block) => Request(
            Resource([.. resource.Select(static a => StringAttr(a.Key, a.Value))]),
            [.. own.Select((count, i) => Span("op", 2, "aa000000000000000000000000000003", Id(block, i), [.. Own(count).Select(static a => StringAttr(a.Key, a.Value))]))]))];

        static string Attributes((string Key, string Value)[] pairs) =>
            "\"attributes\": [" + string.Join(", ", pairs.Select(static a => $$"""{ "key": "{{a.Key}}", "value": { "stringValue": "{{a.Value}}" } }""")) + "]";
        string Block((string Key, string Value)[] resource, int block)
        {
            string said  = $$"""  "resource": { {{Attributes(resource)}} }  """;
            string spans = string.Join(", ", own.Select((count, i) =>
                $$"""{ "traceId": "aa000000000000000000000000000003", "spanId": "{{Id(block, i)}}", "name": "op", "kind": 2, {{Attributes(Own(count))}} }"""));
            string scopes = $$"""  "scopeSpans": [ { "spans": [ {{spans}} ] } ]  """;
            return "{" + (block == 1 ? scopes + "," + said : said + "," + scopes) + "}";    // the second block says it last
        }
        byte[] json = Encoding.UTF8.GetBytes("{ \"resourceSpans\": [" + string.Join(", ", resources.Select(Block)) + "] }");

        foreach (var (road, spans) in ((string, List<SpanIngestItem>)[])
        [
            ("protobuf",        OtlpTraceProtoParser.Parse(proto)),
            ("protobuf, whole", OtlpTraceMapper.Map(OtlpProtoDecoder.DecodeTraces(proto, proto.Length))),
            ("JSON",            OtlpTraceStreamParser.Parse(json)),
            ("JSON, whole",     OtlpTraceMapper.Map(JsonSerializer.Deserialize<ExportTraceServiceRequest>(json, DomOptions)!)),
        ])
        {
            Assert.Equal(resources.Length * own.Length, spans.Count);
            for (int i = 0; i < spans.Count; i++)
            {
                var    resource = resources[i / own.Length].Where(static a => a.Key != "service.name").ToArray();
                var    its      = Own(own[i % own.Length]);
                byte[] theirs   = Pairs(resource);
                string where    = $"{road}, block {i / own.Length}, {its.Length} pairs of its own";
                Assert.True(theirs.Length == spans[i].ResourceBytes, $"{where}: {spans[i].ResourceBytes} bytes are said to be the resource's, {theirs.Length} are");
                if (resource.Length + its.Length > 0)
                    Assert.True(spans[i].AttributesBytes.AsSpan().SequenceEqual((byte[])[.. Head(resource.Length + its.Length), .. theirs, .. Pairs(its)]), $"{where}: the map is {Convert.ToHexString(spans[i].AttributesBytes)}");
            }
        }

        static byte[] Pairs((string Key, string Value)[] pairs) => Packed((ref MessagePackWriter w) =>
        {
            foreach (var (key, value) in pairs) { w.Write(key); w.Write(value); }
        });
        static byte[] Head(int pairs) => Packed((ref MessagePackWriter w) => w.WriteMapHeader(pairs));
        static byte[] Packed(Pack pack)
        {
            var bytes  = new System.Buffers.ArrayBufferWriter<byte>();
            var writer = new MessagePackWriter(bytes);
            pack(ref writer);
            writer.Flush();
            return bytes.WrittenSpan.ToArray();
        }
    }

    private delegate void Pack(ref MessagePackWriter writer);

    /// <summary>
    /// The latch stated against the DOM mapper as well, so "the two agree" cannot become "the two
    /// are wrong together". <c>ExtractHttpStatusCode</c> is the definition both parsers reproduce
    /// and it is nine lines long; running it on the same bytes is what stops a future edit from
    /// moving all three at once.
    /// </summary>
    [Theory]
    [InlineData(500, 503, 500)]   // first new-key value wins — the mapper breaks
    [InlineData(200, 404, 200)]
    public void The_first_parsed_new_key_status_wins_on_both_routes(int first, int second, int expected)
    {
        byte[] proto = Request(Resource(StringAttr("service.name", "svc")), Span(
            name: "dup", kind: 2, traceHex: "aa000000000000000000000000000001", spanHex: "bb00000000000001",
            attrs: [IntAttr("http.response.status_code", first), IntAttr("http.response.status_code", second)]));

        string json = $$"""
        { "resourceSpans": [ { "resource": { "attributes": [
            { "key": "service.name", "value": { "stringValue": "svc" } } ] },
          "scopeSpans": [ { "spans": [ {
            "traceId": "aa000000000000000000000000000001", "spanId": "bb00000000000001",
            "name": "dup", "kind": 2,
            "startTimeUnixNano": "1785300000000000000", "endTimeUnixNano": "1785300000001000000",
            "attributes": [
              { "key": "http.response.status_code", "value": { "intValue": "{{first}}" } },
              { "key": "http.response.status_code", "value": { "intValue": "{{second}}" } } ]
          } ] } ] } ] }
        """;

        Assert.Equal((short)expected, Assert.Single(OtlpTraceProtoParser.Parse(proto)).HttpStatusCode);
        Assert.Equal((short)expected, Assert.Single(OtlpTraceStreamParser.Parse(Encoding.UTF8.GetBytes(json))).HttpStatusCode);

        // The definition itself, on the same bytes.
        Assert.Equal((short)expected,
            Assert.Single(OtlpTraceMapper.Map(OtlpProtoDecoder.DecodeTraces(proto, proto.Length))).HttpStatusCode);
    }

    /// <summary>
    /// AN <c>intValue</c> THAT IS NOT AN INT, which is a JSON-only shape: protobuf's
    /// <c>int_value</c> is a varint and cannot carry one, so the oracle here is the DOM mapper
    /// alone — <c>JsonSerializer</c> + <c>OtlpTraceMapper.Map</c>, the path OTLP/JSON is held to.
    ///
    /// <para>proto3 JSON writes every 64-bit field as a QUOTED decimal, so the value under
    /// <c>intValue</c> is a string on the ordinary road and whatever the exporter put there.
    /// <c>Utf8Parser</c> answers such a string twice — a success flag and a consumed count
    /// — and the JSON parser used to discard both and capture the <c>out</c> value anyway. Under
    /// <c>http.response.status_code</c> that promoted 0 for <c>"abc"</c> and 200 for
    /// <c>"200abc"</c>, and because the key is the NEW one it also LATCHED: the valid status
    /// beside it could no longer be promoted, while the DOM's <c>short.TryParse</c> — which takes
    /// the whole string or nothing — returned it.</para>
    ///
    /// <para>The attribute blob is compared as well, because the same answer decides what the map
    /// carries: the mapper falls through to nil when <c>long.TryParse</c> says no, and a parser
    /// that wrote the 0 or the 200 it had just refused would put a number in a <c>.trc</c> segment
    /// that the span never sent.</para>
    /// </summary>
    [Theory]
    [InlineData("abc")]                    // TryParse says false and hands back 0
    [InlineData("200abc")]                 // it says true and stops after three bytes
    [InlineData("")]                       // nothing at all
    [InlineData("99999999999999999999")]   // past int64
    [InlineData("\\u0032\\u0030\\u0030")]  // escaped "200": a whole int64 the DOM does read
    public void A_non_numeric_int_value_neither_promotes_nor_blocks_the_next_status(string text)
    {
        // The garbage FIRST, so a parser that latched on it cannot reach the 503 behind it.
        byte[] utf8 = Encoding.UTF8.GetBytes($$"""
        { "resourceSpans": [ { "resource": { "attributes": [
            { "key": "service.name", "value": { "stringValue": "svc" } } ] },
          "scopeSpans": [ { "spans": [ {
            "traceId": "aa000000000000000000000000000002", "spanId": "bb00000000000002",
            "name": "not-an-int", "kind": 2,
            "startTimeUnixNano": "1785300000000000000", "endTimeUnixNano": "1785300000001000000",
            "attributes": [
              { "key": "http.response.status_code", "value": { "intValue": "{{text}}" } },
              { "key": "http.response.status_code", "value": { "intValue": "503" } } ]
          } ] } ] } ] }
        """);

        var streamed = Assert.Single(OtlpTraceStreamParser.Parse(utf8));
        var dom      = Assert.Single(OtlpTraceMapper.Map(
            JsonSerializer.Deserialize<ExportTraceServiceRequest>(utf8, DomOptions)!));

        // The literal first — "the two agree" is not enough when one of them is the subject.
        // An escaped "200" IS an int64 once unescaped, and the latch then belongs to it.
        short expected = text.StartsWith("\\u", StringComparison.Ordinal) ? (short)200 : (short)503;
        Assert.Equal(expected, dom.HttpStatusCode);
        Assert.Equal(expected, streamed.HttpStatusCode);

        Assert.True(dom.AttributesBytes.AsSpan().SequenceEqual(streamed.AttributesBytes),
            $"attribute msgpack differs for intValue \"{text}\":\n"
          + $"  dom  {Convert.ToHexString(dom.AttributesBytes)}\n"
          + $"  json {Convert.ToHexString(streamed.AttributesBytes)}");
    }

    /// <summary>Camel case and nothing else — <c>OtlpTraceStreamingParityTests</c>' options.</summary>
    private static readonly JsonSerializerOptions DomOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowTrailingCommas  = true,
    };

    // ── The payload, in both encodings ────────────────────────────────────────

    /// <summary>
    /// Four spans under one resource that names itself twice:
    /// <list type="number">
    ///   <item><c>latched</c> — <c>http.response.status_code</c> twice (500, then 503).</item>
    ///   <item><c>partial</c> — <c>http.status_code</c> as the string <c>"200abc"</c>.</item>
    ///   <item><c>self-ingest</c> — a CLIENT span whose <c>url.full</c> is this server's own OTLP
    ///   receiver. Dropped by both parsers, which is what makes the URL check part of this
    ///   parity rather than a separate test.</item>
    ///   <item><c>last</c> — a scalar of every kind, an array attribute, and a new-key status as
    ///   a STRING (the other half of the promotion, which reads text rather than a varint).</item>
    /// </list>
    /// </summary>
    private static byte[] ProtoPayload() => Request(
        Resource(
            StringAttr("service.name", "Wallet.API"),
            StringAttr("service.name", "Ignored.Second"),
            StringAttr("host.name", "srv-01")),
        Span("latched", 2, "11111111111111111111111111111111", "1111111111111111",
             [IntAttr("http.response.status_code", 500), IntAttr("http.response.status_code", 503)]),
        Span("partial", 2, "22222222222222222222222222222222", "2222222222222222",
             [StringAttr("http.status_code", "200abc")]),
        Span("self-ingest", 3, "33333333333333333333333333333333", "3333333333333333",
             [StringAttr("url.full", "http://AMETO-HOST:8555/OTLP/v1/traces")]),
        Span("last", 2, "44444444444444444444444444444444", "4444444444444444",
             [StringAttr("http.response.status_code", "404"),
              BoolAttr("retry", true),
              DoubleAttr("duration_ms", 12.75),
              ArrayAttr("tags", "a", "b")]));

    private const string JsonPayload = """
    {
      "resourceSpans": [
        {
          "resource": {
            "attributes": [
              { "key": "service.name", "value": { "stringValue": "Wallet.API" } },
              { "key": "service.name", "value": { "stringValue": "Ignored.Second" } },
              { "key": "host.name",    "value": { "stringValue": "srv-01" } }
            ]
          },
          "scopeSpans": [
            {
              "spans": [
                {
                  "traceId": "11111111111111111111111111111111",
                  "spanId":  "1111111111111111",
                  "name": "latched", "kind": 2,
                  "startTimeUnixNano": "1785300000000000000",
                  "endTimeUnixNano":   "1785300000001000000",
                  "attributes": [
                    { "key": "http.response.status_code", "value": { "intValue": "500" } },
                    { "key": "http.response.status_code", "value": { "intValue": "503" } }
                  ]
                },
                {
                  "traceId": "22222222222222222222222222222222",
                  "spanId":  "2222222222222222",
                  "name": "partial", "kind": 2,
                  "startTimeUnixNano": "1785300000000000000",
                  "endTimeUnixNano":   "1785300000001000000",
                  "attributes": [
                    { "key": "http.status_code", "value": { "stringValue": "200abc" } }
                  ]
                },
                {
                  "traceId": "33333333333333333333333333333333",
                  "spanId":  "3333333333333333",
                  "name": "self-ingest", "kind": 3,
                  "startTimeUnixNano": "1785300000000000000",
                  "endTimeUnixNano":   "1785300000001000000",
                  "attributes": [
                    { "key": "url.full", "value": { "stringValue": "http://AMETO-HOST:8555/OTLP/v1/traces" } }
                  ]
                },
                {
                  "traceId": "44444444444444444444444444444444",
                  "spanId":  "4444444444444444",
                  "name": "last", "kind": 2,
                  "startTimeUnixNano": "1785300000000000000",
                  "endTimeUnixNano":   "1785300000001000000",
                  "attributes": [
                    { "key": "http.response.status_code", "value": { "stringValue": "404" } },
                    { "key": "retry",       "value": { "boolValue": true } },
                    { "key": "duration_ms", "value": { "doubleValue": 12.75 } },
                    { "key": "tags", "value": { "arrayValue": { "values": [
                        { "stringValue": "a" }, { "stringValue": "b" } ] } } }
                  ]
                }
              ]
            }
          ]
        }
      ]
    }
    """;

    // ── protobuf builders ─────────────────────────────────────────────────────

    private static byte[] Request(byte[] resource, params byte[][] spans) => OtlpProtoPayloads.Msg(c =>
        OtlpProtoPayloads.Nested(c, 1, OtlpProtoPayloads.Msg(rs =>
        {
            OtlpProtoPayloads.Nested(rs, 1, resource);
            OtlpProtoPayloads.Nested(rs, 2, OtlpProtoPayloads.Msg(ss =>
            {
                foreach (byte[] s in spans) OtlpProtoPayloads.Nested(ss, 2, s);
            }));
        })));

    private static byte[] Resource(params byte[][] attrs) => OtlpProtoPayloads.Msg(r =>
    {
        foreach (byte[] a in attrs) OtlpProtoPayloads.Nested(r, 1, a);
    });

    private static byte[] Span(string name, int kind, string traceHex, string spanHex, byte[][] attrs) =>
        OtlpProtoPayloads.Msg(c =>
        {
            c.WriteTag(1, WireFormat.WireType.LengthDelimited);
            c.WriteBytes(ByteString.CopyFrom(Convert.FromHexString(traceHex)));
            c.WriteTag(2, WireFormat.WireType.LengthDelimited);
            c.WriteBytes(ByteString.CopyFrom(Convert.FromHexString(spanHex)));
            c.WriteTag(5, WireFormat.WireType.LengthDelimited); c.WriteString(name);
            c.WriteTag(6, WireFormat.WireType.Varint);          c.WriteEnum(kind);
            c.WriteTag(7, WireFormat.WireType.Fixed64);         c.WriteFixed64(1_785_300_000_000_000_000UL);
            c.WriteTag(8, WireFormat.WireType.Fixed64);         c.WriteFixed64(1_785_300_000_001_000_000UL);
            foreach (byte[] a in attrs) OtlpProtoPayloads.Nested(c, 9, a);
        });

    private static byte[] StringAttr(string key, string value) => OtlpProtoPayloads.Msg(c =>
    {
        c.WriteTag(1, WireFormat.WireType.LengthDelimited); c.WriteString(key);
        OtlpProtoPayloads.Nested(c, 2, OtlpProtoPayloads.Msg(
            v => { v.WriteTag(1, WireFormat.WireType.LengthDelimited); v.WriteString(value); }));
    });

    private static byte[] IntAttr(string key, long value) => OtlpProtoPayloads.Msg(c =>
    {
        c.WriteTag(1, WireFormat.WireType.LengthDelimited); c.WriteString(key);
        OtlpProtoPayloads.Nested(c, 2, OtlpProtoPayloads.Msg(
            v => { v.WriteTag(3, WireFormat.WireType.Varint); v.WriteInt64(value); }));
    });

    private static byte[] BoolAttr(string key, bool value) => OtlpProtoPayloads.Msg(c =>
    {
        c.WriteTag(1, WireFormat.WireType.LengthDelimited); c.WriteString(key);
        OtlpProtoPayloads.Nested(c, 2, OtlpProtoPayloads.Msg(
            v => { v.WriteTag(2, WireFormat.WireType.Varint); v.WriteBool(value); }));
    });

    private static byte[] DoubleAttr(string key, double value) => OtlpProtoPayloads.Msg(c =>
    {
        c.WriteTag(1, WireFormat.WireType.LengthDelimited); c.WriteString(key);
        OtlpProtoPayloads.Nested(c, 2, OtlpProtoPayloads.Msg(
            v => { v.WriteTag(4, WireFormat.WireType.Fixed64); v.WriteDouble(value); }));
    });

    private static byte[] ArrayAttr(string key, params string[] values) => OtlpProtoPayloads.Msg(c =>
    {
        c.WriteTag(1, WireFormat.WireType.LengthDelimited); c.WriteString(key);
        OtlpProtoPayloads.Nested(c, 2, OtlpProtoPayloads.Msg(
            v => OtlpProtoPayloads.Nested(v, 5, OtlpProtoPayloads.Msg(arr =>
            {
                foreach (string s in values)
                {
                    string t = s;
                    OtlpProtoPayloads.Nested(arr, 1, OtlpProtoPayloads.Msg(
                        e => { e.WriteTag(1, WireFormat.WireType.LengthDelimited); e.WriteString(t); }));
                }
            }))));
    });

    /// <summary>
    /// One span's attribute map, decoded far enough to compare. An ARRAY is decoded rather than
    /// skipped because the DOM path writes nil where the streaming parsers write the array, and a
    /// helper that answered null for both would hide exactly that.
    /// </summary>
    private static Dictionary<string, object?> Attrs(byte[] msgpack)
    {
        var reader = new MessagePackReader(msgpack);
        int count  = reader.ReadMapHeader();
        var d      = new Dictionary<string, object?>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string key = reader.ReadString() ?? string.Empty;
            d[key] = Value(ref reader);
        }
        return d;

        static object? Value(ref MessagePackReader r) => r.NextMessagePackType switch
        {
            MessagePackType.String  => r.ReadString(),
            MessagePackType.Integer => r.ReadInt64(),
            MessagePackType.Float   => r.ReadDouble(),
            MessagePackType.Boolean => r.ReadBoolean(),
            MessagePackType.Array   => Array(ref r),
            _                       => Skip(ref r),
        };

        static object?[] Array(ref MessagePackReader r)
        {
            int n     = r.ReadArrayHeader();
            var items = new object?[n];
            for (int i = 0; i < n; i++) items[i] = Value(ref r);
            return items;
        }

        static object? Skip(ref MessagePackReader r) { r.Skip(); return null; }
    }
}
