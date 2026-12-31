using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ameto.Otel;
using Ameto.Otel.Models;
using Ameto.Testing;
using Ameto.Tracing;
using MessagePack;
using Xunit;

namespace Ameto.Perf;

/// <summary>
/// #138: the order of a JSON object's members means nothing, and both streaming OTLP parsers read two of them in order.
/// A KeyValue's <c>value</c> written before its <c>key</c> was skipped and the pair stored with nil — the resource's
/// <c>service.name</c> among them, so the service was gone — and a trace block's <c>resource</c> after its
/// <c>scopeSpans</c> reached none of its spans. (The log parser's resource: <c>OtlpJsonResourceOrderTests</c>, #154.)
///
/// <para>A hand-built body shows it: an ordinary PowerShell hashtable keeps no order.</para>
/// </summary>
public sealed class OtlpJsonMemberOrderTests
{
    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    // ── Any order at all ──────────────────────────────────────────────────────

    /// <summary>The members of every object of the body, at every level, the other way round (seed 0) or shuffled. Arrays keep their order: that one means something.</summary>
    private static byte[] Reordered(string json, int seed)
    {
        var rng = new Random(seed);
        return Utf8(Of(JsonNode.Parse(json))!.ToJsonString());

        JsonNode? Of(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o:
                    var members = o.Select(m => KeyValuePair.Create(m.Key, Of(m.Value))).Reverse().ToArray();
                    if (seed != 0) rng.Shuffle(members);
                    return new JsonObject(members);
                case JsonArray a: return new JsonArray([.. a.Select(Of)]);
                default:          return node?.DeepClone();
            }
        }
    }

    private const int Orders = 60;

    [Fact]
    public void A_trace_batch_reads_the_same_in_any_order_of_its_members()
    {
        var expected = OtlpTraceMapper.Map(JsonSerializer.Deserialize<ExportTraceServiceRequest>(Traces, Dom)!);
        Assert.Equal(["orders", "orders", "orders", "unknown"], expected.Select(static s => s.ServiceName));   // setup
        Assert.Equal((short)503, expected[0].HttpStatusCode);
        for (int seed = 0; seed < Orders; seed++)
        {
            var sink = new CapturingSpanSink();
            OtlpTraceStreamParser.Parse(Reordered(Traces, seed), sink);
            sink.AssertMatches(expected);
            Assert.Equal(2, sink.InternCalls);   // once a block still
        }
    }

    [Fact]
    public void A_log_batch_reads_the_same_in_any_order_of_its_members()
    {
        var expected = new OtlpLogProtoParityTests.CapturingSink();
        OtlpLogStreamParser.Parse(Utf8(Logs), expected);
        Assert.Equal(["orders", "orders", null], expected.Records.Select(static r => r.Svc));                  // setup
        for (int seed = 0; seed < Orders; seed++)
        {
            byte[] body = Reordered(Logs, seed);
            var sink = new OtlpLogProtoParityTests.CapturingSink();
            Assert.Equal((3, 0), OtlpLogStreamParser.Parse(body, sink));
            for (int i = 0; i < expected.Records.Count; i++)
            {
                var (e, r) = (expected.Records[i], sink.Records[i]);
                Assert.True(e.Props.AsSpan().SequenceEqual(r.Props), $"seed {seed}, record {i}: its map differs\n  {Encoding.UTF8.GetString(body)}");
                Assert.Equal(e with { Props = r.Props }, r);
            }
        }
    }

    // ── A value before its key ────────────────────────────────────────────────

    private static string Resource(string attributes) => "\"resource\":{\"attributes\":[" + attributes + "]}";
    private const string ServiceValueFirst = "{\"value\":{\"stringValue\":\"orders\"},\"key\":\"service.name\"}";
    private const string EnvValueFirst     = "{\"value\":{\"stringValue\":\"prod\"},\"key\":\"deployment.environment\"}";

    private static string LogBody(string resource, string attributes) =>
        "{\"resourceLogs\":[{" + Resource(resource) + ",\"scopeLogs\":[{\"logRecords\":[{\"body\":{\"stringValue\":\"t\"},\"attributes\":[" + attributes + "]}]}]}]}";

    private static string Span(string attributes) =>
        "{\"traceId\":\"0af7651916cd43dd8448eb211c80319c\",\"spanId\":\"b7ad6b7169203331\",\"name\":\"n\",\"kind\":2," +
        "\"startTimeUnixNano\":\"1785300000000000000\",\"endTimeUnixNano\":\"1785300000012000000\",\"attributes\":[" + attributes + "]}";

    private static string Scopes(string attributes = "") => "\"scopeSpans\":[{\"spans\":[" + Span(attributes) + "]}]";
    private static string TraceBlock(params string[] members) => "{\"resourceSpans\":[{" + string.Join(",", members) + "}]}";

    private static OtlpLogProtoParityTests.CapturingSink.Record Log(string json)
    {
        var sink = new OtlpLogProtoParityTests.CapturingSink();
        Assert.Equal((1, 0), OtlpLogStreamParser.Parse(Utf8(json), sink));
        return Assert.Single(sink.Records);
    }

    private static CapturingSpanSink.Span Trace(string json)
    {
        var sink = new CapturingSpanSink();
        OtlpTraceStreamParser.Parse(Utf8(json), sink);
        return Assert.Single(sink.Spans);
    }

    /// <summary>The map a sink was given, every pair of it — and nothing after the last, which a count that does not match its pairs leaves.</summary>
    private static List<(string? Key, object? Value)> Pairs(byte[] map)
    {
        var r     = new MessagePackReader(map);
        int n     = r.ReadMapHeader();
        var pairs = new List<(string?, object?)>();
        for (int i = 0; i < n; i++) pairs.Add((r.ReadString(), Value(ref r)));
        Assert.True(r.End, $"{r.Sequence.Length - r.Consumed} B after the map's {n} pairs: {Convert.ToHexString(map)}");
        return pairs;

        static object? Value(ref MessagePackReader r)
        {
            switch (r.NextMessagePackType)
            {
                case MessagePackType.String:  return r.ReadString();
                case MessagePackType.Integer: return r.ReadInt64();
                case MessagePackType.Nil:     r.ReadNil(); return null;
                default:                      r.Skip();    return "(nested)";
            }
        }
    }

    [Fact]
    public void A_log_attribute_and_its_service_written_value_first_keep_their_values()
    {
        var record = Log(LogBody(ServiceValueFirst + "," + EnvValueFirst, "{\"value\":{\"stringValue\":\"/pay\"},\"key\":\"RequestPath\"}"));

        Assert.Equal("orders", record.Svc);
        Assert.Equal([("deployment.environment", "prod"), ("RequestPath", "/pay")], Pairs(record.Props));   // service.name is the header, not a property too
    }

    [Fact]
    public void A_span_attribute_and_its_service_written_value_first_keep_their_values()
    {
        var span = Trace(TraceBlock(Resource(ServiceValueFirst + "," + EnvValueFirst),
            Scopes("{\"value\":{\"stringValue\":\"/pay\"},\"key\":\"url.path\"},{\"value\":{\"intValue\":\"503\"},\"key\":\"http.response.status_code\"}")));

        Assert.Equal("orders", Encoding.UTF8.GetString(span.Service));
        Assert.Equal([("deployment.environment", "prod"), ("url.path", "/pay"), ("http.response.status_code", 503L)], Pairs(span.Attrs));
        Assert.Equal(503, span.Http);   // promoted: the key is known before the value is read
    }

    /// <summary>The first <c>service.name</c> decides, whichever way round it is written: with no string in it, it is an ordinary property of a log, and the next string one is a span's service.</summary>
    [Fact]
    public void A_service_name_that_is_no_string_is_no_service_value_first_either()
    {
        const string Number = "{\"value\":{\"intValue\":\"7\"},\"key\":\"service.name\"}";

        var record = Log(LogBody(Number + "," + ServiceValueFirst, ""));
        Assert.Null(record.Svc);
        Assert.Equal([("service.name", 7L), ("service.name", "orders")], Pairs(record.Props));

        Assert.Equal("orders", Encoding.UTF8.GetString(Trace(TraceBlock(Resource(Number + "," + ServiceValueFirst), Scopes())).Service));
    }

    /// <summary>One pair of one KeyValue, whatever it repeats: the first key and the first value. Two of either wrote a trace map whose count did not match it.</summary>
    [Theory]
    [InlineData("\"value\":{\"intValue\":\"1\"},\"key\":\"a\",\"value\":{\"intValue\":\"2\"}")]
    [InlineData("\"value\":{\"intValue\":\"1\"},\"key\":\"a\",\"key\":\"b\"")]
    [InlineData("\"value\":{\"intValue\":\"1\"},\"value\":{\"intValue\":\"2\"},\"key\":\"a\"")]
    [InlineData("\"key\":\"a\",\"value\":{\"intValue\":\"1\"},\"value\":{\"intValue\":\"2\"}")]
    [InlineData("\"key\":\"a\",\"key\":\"b\",\"value\":{\"intValue\":\"1\"}")]
    [InlineData("\"value\":{\"intValue\":\"1\"},\"key\":{\"key\":\"x\"},\"key\":\"a\"")]   // the first key that is a string
    public void A_pair_that_repeats_a_member_is_one_pair(string members)
    {
        string pair = "{" + members + "}", next = "{\"key\":\"next\",\"value\":{\"intValue\":\"9\"}}";
        (string?, object?)[] expected = [("a", 1L), ("next", 9L)];

        Assert.Equal(expected, Pairs(Log(LogBody("", pair + "," + next)).Props));
        Assert.Equal(expected, Pairs(Log(LogBody(pair + "," + next, "")).Props));
        Assert.Equal(expected, Pairs(Trace(TraceBlock(Resource(""), Scopes(pair + "," + next))).Attrs));
        Assert.Equal(expected, Pairs(Trace(TraceBlock(Resource(pair + "," + next), Scopes())).Attrs));
    }

    /// <summary>The same of the service's own pair: the key it has is its first, and a second makes no attribute of the resource.</summary>
    [Theory]
    [InlineData("\"key\":\"service.name\",\"key\":\"b\",\"value\":{\"stringValue\":\"orders\"}")]
    [InlineData("\"key\":\"service.name\",\"value\":{\"stringValue\":\"orders\"},\"key\":\"b\"")]
    [InlineData("\"value\":{\"stringValue\":\"orders\"},\"key\":\"service.name\",\"key\":\"b\"")]
    public void A_service_pair_that_repeats_its_key_is_the_service(string members)
    {
        var record = Log(LogBody("{" + members + "}", ""));
        Assert.Equal("orders", record.Svc);
        Assert.Empty(Pairs(record.Props));

        var span = Trace(TraceBlock(Resource("{" + members + "}"), Scopes()));
        Assert.Equal("orders", Encoding.UTF8.GetString(span.Service));
        Assert.Empty(span.Attrs);
    }

    /// <summary>
    /// A pair of many values and no key is walked to its end once, not from each of them — N²/2, as the look-ahead for a
    /// resource was before #154's review — and nothing is written for it.
    /// </summary>
    [Fact]
    public void A_pair_of_many_values_and_no_key_is_looked_past_once()
    {
        string pair = "{" + string.Join(",", Enumerable.Repeat("\"value\":{\"intValue\":\"1\"}", 1_000)) + "}";

        Assert.Equal((1, 0), LookAheads(() => Assert.Empty(Pairs(Log(LogBody("", pair)).Props))));
        Assert.Equal((1, 0), LookAheads(() => Assert.Empty(Pairs(Log(LogBody(pair, "")).Props))));
        Assert.Equal((1, 0), LookAheads(() => Assert.Empty(Trace(TraceBlock(Resource(""), Scopes(pair))).Attrs)));
        Assert.Equal((1, 0), LookAheads(() => Assert.Empty(Trace(TraceBlock(Resource(pair), Scopes())).Attrs)));
    }

    /// <summary>Nested value-first pairs: each is looked past once, at its own level, and reads as it does key first.</summary>
    [Fact]
    public void Nested_pairs_written_value_first_are_each_looked_past_once()
    {
        const int Depth = 12;
        string first = "{\"stringValue\":\"leaf\"}", last = first;
        for (int i = 0; i < Depth; i++)
        {
            first = "{\"kvlistValue\":{\"values\":[{\"key\":\"k" + i + "\",\"value\":" + first + "}]}}";
            last  = "{\"kvlistValue\":{\"values\":[{\"value\":" + last + ",\"key\":\"k" + i + "\"}]}}";
        }
        string keyFirst = "{\"key\":\"deep\",\"value\":" + first + "}", valueFirst = "{\"value\":" + last + ",\"key\":\"deep\"}";

        byte[] log = Log(LogBody("", keyFirst)).Props, span = Trace(TraceBlock(Scopes(keyFirst))).Attrs;
        Assert.Equal((Depth + 1, 0), LookAheads(() => Assert.Equal(log, Log(LogBody("", valueFirst)).Props)));
        Assert.Equal((Depth + 1, 1), LookAheads(() => Assert.Equal(span, Trace(TraceBlock(Scopes(valueFirst))).Attrs)));   // and one for the resource it has not
    }

    /// <summary>
    /// A body in the order every exporter writes looks no key ahead, and a resource only in the trace block that has none.
    /// The other way round costs no allocation either.
    /// </summary>
    [Fact]
    public void A_standard_body_looks_no_key_ahead_and_neither_order_allocates()
    {
        byte[] logs = Utf8(Logs), traces = Utf8(Traces), logsBack = Reordered(Logs, 0), tracesBack = Reordered(Traces, 0);
        Assert.Equal((0, 1), LookAheads(() =>
        {
            OtlpLogStreamParser.Parse(logs, new OtlpLogProtoParityTests.CapturingSink());
            OtlpTraceStreamParser.Parse(traces, new CapturingSpanSink());
        }));

        var sink = new NullSink();
        foreach (byte[] body in new[] { logs, logsBack })
        {
            for (int i = 0; i < 50; i++) OtlpLogStreamParser.Parse(body, sink);
            var read = AllocationWindows.Measure(1_024, _ => OtlpLogStreamParser.Parse(body, sink));
            Assert.True(read.Fewest < 1_024, $"one parse of the log batch allocated {read}");
        }
        foreach (byte[] body in new[] { traces, tracesBack })
        {
            for (int i = 0; i < 50; i++) OtlpTraceStreamParser.Parse(body, sink);
            var read = AllocationWindows.Measure(1_024, _ => OtlpTraceStreamParser.Parse(body, sink));
            Assert.True(read.Fewest < 1_024, $"one parse of the trace batch allocated {read}");
        }
    }

    private sealed class NullSink : Ameto.Ingestion.IOtlpLogSink, ISpanSink
    {
        public bool TryIngestRaw(long tsTicks, byte level, ReadOnlySpan<byte> templateUtf8, ReadOnlySpan<byte> msgpackProps,
                                 ulong traceHi, ulong traceLo, ulong spanId, ReadOnlySpan<byte> serviceUtf8) => true;
        public void NotifyBatchEnqueued() { }
        public int  InternService(ReadOnlySpan<byte> serviceUtf8) => 0;
        public bool TryIngestRaw(TraceId traceId, SpanId spanId, SpanId parentSpanId, long startTimeUnixNano, long durationNanos,
                                 ReadOnlySpan<byte> nameUtf8, int serviceIdx, ReadOnlySpan<byte> serviceUtf8, SpanKind kind,
                                 SpanStatusCode status, short httpStatusCode, ReadOnlySpan<byte> msgpackAttributes, int resourceBytes, ReadOnlySpan<byte> more) => true;
        public void EndBatch() { }
    }

    /// <summary>What <paramref name="parse"/> looked ahead for: keys past their values, and resources past a trace block's scopes.</summary>
    private static (int Keys, int Resources) LookAheads(Action parse)
    {
        OtlpJsonKeyOrder.LookAheadsForTest = 0;
        OtlpTraceStreamParser.ResourceLookAheadsForTest = 0;
        parse();
        return (OtlpJsonKeyOrder.LookAheadsForTest, OtlpTraceStreamParser.ResourceLookAheadsForTest);
    }

    // ── A trace block's resource after its scopes ─────────────────────────────

    private const string OrdersResource =
        "\"resource\":{\"attributes\":[{\"key\":\"service.name\",\"value\":{\"stringValue\":\"orders\"}}," +
        "{\"key\":\"deployment.environment\",\"value\":{\"stringValue\":\"prod\"}}]}";
    private const string HostResource = "\"resource\":{\"attributes\":[{\"key\":\"host.name\",\"value\":{\"stringValue\":\"h1\"}}]}";

    private static List<(string Service, string Keys)> Spans(params string[] members)
    {
        var sink = new CapturingSpanSink();
        OtlpTraceStreamParser.Parse(Utf8(TraceBlock(members)), sink);
        return [.. sink.Spans.Select(static s => (Encoding.UTF8.GetString(s.Service),
                                                  s.Attrs.Length == 0 ? "" : string.Join(",", Pairs(s.Attrs).Select(static p => p.Key))))];
    }

    [Fact]
    public void A_resource_after_the_scopes_reaches_every_span_of_the_block()
    {
        (string, string) orders = ("orders", "deployment.environment");
        Assert.Equal([orders],                 Spans(Scopes(), OrdersResource));
        Assert.Equal([orders, orders, orders], Spans(Scopes(), Scopes(), "\"schemaUrl\":\"x\"", Scopes(), OrdersResource));
        Assert.Equal([orders, orders],         Spans(Scopes(), OrdersResource, Scopes()));   // read once, for both
    }

    /// <summary>A further resource of a block (JSON allows it; OTLP does not send it) adds to the first for the scopes after it, as it did.</summary>
    [Fact]
    public void A_further_resource_adds_to_the_first_for_the_scopes_after_it()
    {
        Assert.Equal([("orders", "deployment.environment"), ("orders", "deployment.environment,host.name")],
                     Spans(OrdersResource, Scopes(), HostResource, Scopes()));
        Assert.Equal([("orders", "deployment.environment"), ("orders", "deployment.environment,host.name")],
                     Spans(Scopes(), OrdersResource, HostResource, Scopes()));
    }

    [Fact]
    public void A_block_with_no_resource_is_looked_past_once_and_its_service_is_unknown()
    {
        List<(string, string)> spans = [];
        var counted = LookAheads(() => spans = Spans([.. Enumerable.Repeat(Scopes(), 1_000)]));

        Assert.Equal((0, 1), counted);
        Assert.Equal(1_000, spans.Count);
        Assert.All(spans, static s => Assert.Equal(("unknown", ""), s));
        Assert.Equal([("unknown", "")], Spans(Scopes(), "\"resource\":null"));
    }

    /// <summary>A null resource is one that is not set: the look-ahead goes past it, and it is not taken for the one read ahead.</summary>
    [Fact]
    public void A_null_resource_hides_no_other()
    {
        (string, string) orders = ("orders", "deployment.environment");
        Assert.Equal([orders],         Spans(Scopes(), "\"resource\":null", OrdersResource));
        Assert.Equal([orders, orders], Spans(Scopes(), "\"resource\":null", OrdersResource, Scopes()));
        Assert.Equal([orders, orders], Spans(Scopes(), OrdersResource, "\"resource\":null", Scopes()));
    }

    // ── The bodies ────────────────────────────────────────────────────────────

    private static readonly JsonSerializerOptions Dom = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private const string Attributes = """
        [
          { "key": "http.status_code",          "value": { "intValue": "301" } },
          { "key": "http.response.status_code", "value": { "stringValue": "503" } },
          { "key": "path\u002ewith \"escapes\"", "value": { "stringValue": "a\n\u0416" } },
          { "key": "share",                     "value": { "doubleValue": 12.75 } },
          { "key": "retry",                     "value": { "boolValue": true } },
          { "key": "tags", "value": { "arrayValue": { "values": [
              { "stringValue": "a" }, { "intValue": "7" },
              { "kvlistValue": { "values": [ { "key": "in", "value": { "boolValue": false } } ] } } ] } } },
          { "key": "ctx",  "value": { "kvlistValue": { "values": [
              { "key": "region", "value": { "stringValue": "kz" } },
              { "key": "deep",   "value": { "kvlistValue": { "values": [
                  { "key": "zone", "value": { "intValue": "4" } }, { "key": "rack", "value": { "stringValue": "r1" } } ] } } } ] } } }
        ]
        """;

    private const string ResourceAttributes = """
        { "attributes": [
            { "key": "host.name",    "value": { "stringValue": "srv-01" } },
            { "key": "service.name", "value": { "stringValue": "orders" } },
            { "key": "labels",       "value": { "kvlistValue": { "values": [ { "key": "team", "value": { "stringValue": "pay" } } ] } } } ] }
        """;

    private const string Traces = $$"""
        { "resourceSpans": [
            { "resource": {{ResourceAttributes}},
              "scopeSpans": [ { "scope": { "name": "sdk" }, "spans": [
                { "traceId": "f6f6f098569a7f2ba54f3c734aa563f0", "spanId": "a1b2c3d4e5f60718", "parentSpanId": "0102030405060708",
                  "name": "POST /pay", "kind": 2, "startTimeUnixNano": "1783953780000000000", "endTimeUnixNano": "1783953780250000000",
                  "status": { "code": 2, "message": "boom" }, "attributes": {{Attributes}} },
                { "traceId": "11111111111111111111111111111111", "spanId": "1111111111111111", "name": "own export", "kind": 3,
                  "startTimeUnixNano": "1783953782000000000", "endTimeUnixNano": "1783953782010000000",
                  "attributes": [ { "key": "url.full", "value": { "stringValue": "http://ameto:8555/otlp/v1/traces" } } ] },
                { "traceId": "f6f6f098569a7f2ba54f3c734aa563f0", "spanId": "a1b2c3d4e5f60719", "name": "no attributes", "kind": 1,
                  "startTimeUnixNano": "1783953780000000000", "endTimeUnixNano": "1783953780250000000" } ] },
                { "spans": [ { "traceId": "f6f6f098569a7f2ba54f3c734aa563f0", "spanId": "a1b2c3d4e5f6071a", "name": "second scope", "kind": 1,
                  "startTimeUnixNano": "1783953780000000000", "endTimeUnixNano": "1783953780250000000" } ] } ] },
            { "scopeSpans": [ { "spans": [ { "traceId": "33333333333333333333333333333333", "spanId": "4444444444444444", "name": "no resource",
                  "kind": 1, "startTimeUnixNano": "1783953785000000000", "endTimeUnixNano": "1783953784000000000" } ] } ] } ] }
        """;

    private const string Logs = $$"""
        { "resourceLogs": [
            { "resource": {{ResourceAttributes}},
              "scopeLogs": [ { "scope": { "name": "sdk" }, "logRecords": [
                { "timeUnixNano": "1783953780000000000", "severityNumber": 17, "severityText": "Info", "body": { "stringValue": "paid {Id}" },
                  "traceId": "f6f6f098569a7f2ba54f3c734aa563f0", "spanId": "a1b2c3d4e5f60718", "attributes": {{Attributes}} },
                { "timeUnixNano": "1783953780500000000", "severityText": "warn", "body": { "stringValue": "no attributes" } } ] } ] },
            { "scopeLogs": [ { "logRecords": [ { "timeUnixNano": "1783953780500000000", "body": { "stringValue": "no resource" } } ] } ] } ] }
        """;
}
