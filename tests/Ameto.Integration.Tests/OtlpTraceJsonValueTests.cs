using System.Globalization;
using System.Text;
using Ameto.Otel;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using MessagePack;

namespace Ameto.Integration.Tests;

/// <summary>
/// A value in an OTLP/JSON trace body is ONE value of the span's attribute map, whatever it holds (the second reading of
/// #222). The map's header counts pairs, and <c>SpanBloom.TryAddBlob</c> turns a map that does not read to its last byte
/// away, after which <c>SpanWriter</c> stores nil: one value of none, or of two, and the span lost EVERY attribute, with
/// the request answered 200 — a resource attribute, and every span of its block did.
///
/// <para><c>{"arrayValue":{}}</c> is such a body and a lawful one: proto3 JSON leaves an empty repeated field out. So is
/// <c>{"doubleValue":"NaN"}</c>, JSON having no number for it, and that one refused the whole request.</para>
/// </summary>
public sealed class OtlpTraceJsonValueTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-trace-json-value-" + Guid.NewGuid().ToString("N"));

    public OtlpTraceJsonValueTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => TestDataDirectory.Delete(_dir);

    // ── Each shape of a value, on a span and on its resource, either side of its key ──────────

    /// <summary>The JSON of an AnyValue, and what the store holds for it (as <see cref="Text(byte[])"/> writes it).</summary>
    public static TheoryData<string, string> Values => new()
    {
        // An array or a kvlist with nothing in it, as it may be written.
        { """{"arrayValue":{}}""",               "[]" },
        { """{"arrayValue":[1,{"values":[]}]}""", "[]" },
        { """{"arrayValue":{"values":null}}""",  "[]" },
        { """{"arrayValue":{"values":{"a":1}}}""", "[]" },
        { """{"arrayValue":{"values":[]}}""",    "[]" },
        { """{"arrayValue":{"other":[1]}}""",    "[]" },
        { """{"kvlistValue":{}}""",              "{}" },
        { """{"kvlistValue":[1]}""",             "{}" },
        { """{"kvlistValue":{"values":null}}""", "{}" },
        { """{"kvlistValue":{"values":[]}}""",   "{}" },
        // The same a level down, among neighbours.
        { """{"arrayValue":{"values":[{"intValue":"1"},{"arrayValue":{}},{"kvlistValue":{}},{},{"stringValue":"x"}]}}""", "[1,[],{},nil,'x']" },
        { """{"kvlistValue":{"values":[{"key":"a","value":{"arrayValue":{}}},{"value":{"kvlistValue":{}},"key":"b"},{"key":"c","value":{"intValue":"2"}}]}}""", "{'a':[],'b':{},'c':2}" },
        { """{"arrayValue":{"values":[{"arrayValue":{"values":[{"arrayValue":{}}]}}]}}""", "[[[]]]" },
        // Two members where the oneof has one, and two lists where the message has one: the first is the value.
        { """{"arrayValue":{},"stringValue":"late"}""",     "[]" },
        { """{"kvlistValue":{},"arrayValue":{"values":[{"intValue":"1"}]}}""", "{}" },
        { """{"intValue":"5","stringValue":"late"}""",      "5" },
        { """{"stringValue":"a","stringValue":"b"}""",      "'a'" },
        { """{"doubleValue":0.5,"boolValue":true}""",       "0.5" },
        { """{"arrayValue":{"values":[{"intValue":"1"}],"values":[{"intValue":"2"},{"intValue":"3"}]}}""", "[1]" },
        { """{"arrayValue":{"values":[],"values":[{"intValue":"2"}]}}""",      "[]" },
        { """{"kvlistValue":{"values":[{"key":"a"}],"values":[{"key":"b"}]}}""", "{'a':nil}" },
        // A double as proto3 JSON writes one, and as it may not.
        { """{"doubleValue":0.25}""",         "0.25" },
        { """{"doubleValue":-3}""",           "-3.0" },
        { """{"doubleValue":"NaN"}""",        "NaN" },
        { """{"doubleValue":"Infinity"}""",   "Infinity" },
        { """{"doubleValue":"-Infinity"}""",  "-Infinity" },
        { """{"doubleValue":"0.25"}""",       "0.25" },
        { """{"doubleValue":"-1.5e3"}""",     "-1500.0" },
        { """{"doubleValue":"\u004ea\u004e"}""", "NaN" },
        { """{"doubleValue":"\u0030.25"}""", "0.25" },
        { """{"doubleValue":"\u0030.25x"}""", "nil" },
        // Past the buffer an escaped one is unescaped into: nil, and not an exception.
        { "{\"doubleValue\":\"" + string.Concat(Enumerable.Repeat("\\u0030", 200)) + "\"}", "nil" },
        { """{"doubleValue":"0.25x"}""",      "nil" },
        { """{"doubleValue":"abc"}""",        "nil" },
        { """{"doubleValue":""}""",           "nil" },
        { """{"doubleValue":null}""",         "nil" },
        { """{"doubleValue":true}""",         "nil" },
        { """{"doubleValue":{"a":[1]}}""",    "nil" },
        { """{"doubleValue":[1,[2]]}""",      "nil" },
        // An int64 likewise.
        { """{"intValue":"-7"}""",            "-7" },
        { """{"intValue":42}""",              "42" },
        { """{"intValue":1.5}""",             "nil" },
        { """{"intValue":92233720368547758080}""", "nil" },
        { """{"intValue":"1.5"}""",           "nil" },
        { """{"intValue":null}""",            "nil" },
        { """{"intValue":true}""",            "nil" },
        { """{"intValue":{"a":[1]}}""",       "nil" },
        { """{"intValue":[1,[2]]}""",         "nil" },
        // The other two, of a wrong kind: an object's end is not the value's.
        { """{"stringValue":null}""",         "nil" },
        { """{"stringValue":5}""",            "nil" },
        { """{"stringValue":{"a":[1]}}""",    "nil" },
        { """{"stringValue":[1,{"a":1}]}""",  "nil" },
        { """{"boolValue":true}""",           "true" },
        { """{"boolValue":false}""",          "false" },
        { """{"boolValue":null}""",           "nil" },
        { """{"boolValue":"true"}""",         "nil" },
        { """{"boolValue":{"a":[1]}}""",      "nil" },
        { """{"bytesValue":"AAE="}""",        "nil" },
        // The same inside a list and a map, where the next one is read from where this one ends.
        { """{"arrayValue":{"values":[{"intValue":{"a":[1]}},{"boolValue":[{}]},{"stringValue":"x"}]}}""", "[nil,nil,'x']" },
        { """{"arrayValue":{"values":[{"doubleValue":{"a":1},"stringValue":"y"},{"intValue":"2"}]}}""", "[nil,2]" },
        { """{"kvlistValue":{"values":[{"key":"k","value":{"intValue":{"a":{"b":1}}}},{"key":"l","value":{"boolValue":true}}]}}""", "{'k':nil,'l':true}" },
        // null is proto3 JSON's word for a member that is not set: the next one is read, and with none there is no value.
        { """{"arrayValue":null}""",                                  "nil" },
        { """{"kvlistValue":null}""",                                 "nil" },
        { """{"stringValue":null,"intValue":"5"}""",                  "5" },
        { """{"intValue":null,"doubleValue":null,"stringValue":"x"}""", "'x'" },
        { """{"boolValue":null,"arrayValue":{"values":[{"doubleValue":null,"boolValue":true}]}}""", "[true]" },
        { """{"arrayValue":null,"kvlistValue":{}}""",                 "{}" },
        { """{"kvlistValue":null,"boolValue":false}""",               "false" },
        { """{"doubleValue":null,"doubleValue":0.5}""",               "0.5" },
        { "{}",                               "nil" },
    };

    [Theory]
    [MemberData(nameof(Values))]
    public void A_value_is_one_value_and_its_neighbours_are_whole_on_disk(string value, string stored)
    {
        foreach (bool onResource in new[] { false, true })
        foreach (bool valueFirst in new[] { false, true })
        {
            string pair = valueFirst ? "{\"value\":" + value + ",\"key\":\"it\"}" : "{\"key\":\"it\",\"value\":" + value + "}";
            string list = Attr("before", "b") + "," + pair + "," + Attr("after", "a");
            string expected = onResource ? "{'before':'b','it':" + stored + ",'after':'a','own':'o'}"
                                         : "{'host':'h','before':'b','it':" + stored + ",'after':'a'}";
            byte[] body = onResource ? Body(list, Attr("own", "o"), Attr("own", "o")) : Body(Attr("host", "h"), list, list);

            var spans = Parse(body);
            Assert.Equal(2, spans.Count);   // a resource attribute is every span's of its block
            foreach (var span in spans)
            {
                Assert.Equal("orders", span.ServiceName);
                Assert.Equal(expected, Text(span.AttributesBytes));
            }

            // What the store holds: SpanWriter puts nil for a map that does not read.
            string path = SpanWriter.Write(Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName, spans).FilePath;
            var back = SpanReader.ReadAll(path).ToList();
            Assert.Equal(2, back.Count);
            foreach (var span in back)
            {
                Assert.Equal(expected, Text(span.AttributesBytes));
                Assert.Equal("b", span.Attributes!["before"]);
                Assert.Equal("a", span.Attributes!["after"]);
            }
        }
    }

    /// <summary>The status a span is filed under: only a value that was read is one, and the value is the first member.</summary>
    [Theory]
    [InlineData("""{"intValue":true}""",                        503)]   // was an exception, and a 400
    [InlineData("""{"intValue":1.5}""",                         503)]   // was 0, and latched
    [InlineData("""{"doubleValue":"404"}""",                    503)]   // a double promotes nothing, as in protobuf
    [InlineData("""{"intValue":"404","stringValue":"500"}""",   404)]
    [InlineData("""{"arrayValue":{},"intValue":"404"}""",       503)]
    public void A_status_is_promoted_from_the_value_that_is_stored(string value, int status)
    {
        var span = Parse(Body("", "{\"key\":\"http.response.status_code\",\"value\":" + value + "},{\"key\":\"http.status_code\",\"value\":{\"intValue\":\"503\"}}"))[0];
        Assert.Equal(status, span.HttpStatusCode);
    }

    // ── Any body at all ──────────────────────────────────────────────────────

    /// <summary>
    /// Bodies from a seed, each with the maps it must give: every shape above, nested, in pairs written either way round,
    /// with members twice, with no key, with no value. Seeded, so a failure names the seed that makes its body.
    /// </summary>
    [Fact]
    public void A_trace_body_of_any_shape_gives_the_maps_it_holds()
    {
        const int Seeds = 1_500;
        var failures = new List<string>();
        int spans = 0, empty = 0;
        for (int seed = 0; seed < Seeds && failures.Count < 5; seed++)
        {
            var (body, expected) = new Generator(new Random(seed)).Request();
            List<SpanRecord> got;
            try { got = Parse(Encoding.UTF8.GetBytes(body)); }
            catch (Exception e) { failures.Add($"seed {seed}: {e.GetType().Name} {e.Message}\n  {body}"); continue; }

            Assert.Equal(expected.Count, got.Count);
            for (int i = 0; i < got.Count; i++)
            {
                spans++;
                if (expected[i].Contains("[]") || expected[i].Contains("{}")) empty++;
                string text = Text(got[i].AttributesBytes);
                if (text != expected[i]) failures.Add($"seed {seed}, span {i}:\n  expected {expected[i]}\n  got      {text}\n  {body}");
            }
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        Assert.True(spans > Seeds && empty > Seeds / 4, $"setup: {spans} spans, {empty} of them with an empty list");
    }

    internal sealed class Generator(Random rng)
    {
        private static readonly (string Json, string Text)[] Strings =
            [("", ""), ("plain", "plain"), ("\\u00e9\\n", "é\n"), ("\\ud83d\\ude00", "\U0001F600"), ("€", "€"), ("a\\\"b\\\\", "a\"b\\")];

        private string Word(out string text)
        {
            var (json, plain) = Strings[rng.Next(Strings.Length)];
            int n = rng.Next(1000);
            text = plain + n.ToString(CultureInfo.InvariantCulture);
            return "\"" + json + n.ToString(CultureInfo.InvariantCulture) + "\"";
        }

        /// <summary>One member of the oneof and what it stores; an unknown one, or a null, stores nothing, and the next is read.</summary>
        private string Member(int depth, out string? stored)
        {
            switch (rng.Next(depth < 4 ? 12 : 8))
            {
                case 0: { string s = Word(out string text); stored = "'" + text + "'"; return "\"stringValue\":" + s; }
                case 1: { long v = rng.NextInt64(long.MinValue, long.MaxValue); stored = v.ToString(CultureInfo.InvariantCulture); return rng.Next(2) == 0 ? $"\"intValue\":\"{stored}\"" : $"\"intValue\":{stored}"; }
                case 2: { bool b = rng.Next(2) == 0; stored = b ? "true" : "false"; return "\"boolValue\":" + stored; }
                case 3: { double d = rng.NextDouble() * 1e6; stored = Number(d); string n = d.ToString("R", CultureInfo.InvariantCulture); return rng.Next(2) == 0 ? $"\"doubleValue\":{n}" : $"\"doubleValue\":\"{n}\""; }
                case 4: { stored = rng.Next(3) switch { 0 => "NaN", 1 => "Infinity", _ => "-Infinity" }; return $"\"doubleValue\":\"{stored}\""; }
                case 5: { string name = rng.Next(4) switch { 0 => "intValue", 1 => "doubleValue", 2 => "boolValue", _ => "stringValue" }, held = Wrong(); stored = held == "null" ? null : "nil"; return "\"" + name + "\":" + held; }
                case 6: { bool list = rng.Next(2) == 0; string held = rng.Next(4) switch { 0 => "{}", 1 => "null", 2 => "{\"values\":null}", _ => "{\"values\":[]}" }; stored = held == "null" ? null : list ? "[]" : "{}"; return (list ? "\"arrayValue\":" : "\"kvlistValue\":") + held; }
                case 7: stored = null; return "\"bytesValue\":\"AAE=\"";
                case 8: case 9: { string v = Elements(depth, out stored); string again = rng.Next(5) == 0 ? ",\"values\":" + Elements(depth, out _) : ""; return "\"arrayValue\":{\"values\":" + v + again + "}"; }
                default: { string v = Pairs(depth, rng.Next(0, 4), out stored); string again = rng.Next(5) == 0 ? ",\"values\":" + Pairs(depth, rng.Next(0, 3), out _) : ""; stored = "{" + stored + "}"; return "\"kvlistValue\":{\"values\":" + v + again + "}"; }
            }
        }

        /// <summary>What is neither a number, nor a bool, nor a string that reads as either (and no string at all, for stringValue).</summary>
        private string Wrong() => rng.Next(4) switch { 0 => "null", 1 => "{\"a\":{\"b\":[1]}}", 2 => "[1,{\"c\":2}]", _ => "{}" };

        private string Value(int depth, out string stored)
        {
            int members = rng.Next(10) switch { 0 => 0, 1 => 2, 2 => 3, _ => 1 };
            string? first = null;
            var parts = new List<string>();
            for (int i = 0; i < members; i++) { parts.Add(Member(depth, out string? it)); first ??= it; }
            stored = first ?? "nil";
            return "{" + string.Join(",", parts) + "}";
        }

        private string Elements(int depth, out string stored)
        {
            var json = new List<string>(); var text = new List<string>();
            for (int n = rng.Next(0, 4); n > 0; n--)
            {
                if (rng.Next(10) == 0) { json.Add(rng.Next(2) == 0 ? "null" : "[{}]"); continue; }   // no AnyValue: left out
                json.Add(Value(depth + 1, out string it)); text.Add(it);
            }
            stored = "[" + string.Join(",", text) + "]";
            return "[" + string.Join(",", json) + "]";
        }

        public string Pairs(int depth, int n, out string stored)
        {
            var json = new List<string>(); var text = new List<string>();
            for (; n > 0; n--)
            {
                string key = Word(out string keyText), value = Value(depth + 1, out string valueText);
                string k = "\"key\":" + key, v = "\"value\":" + value;
                switch (rng.Next(12))
                {
                    case 0:  json.Add("{" + k + "}");                    text.Add($"'{keyText}':nil"); break;
                    case 1:  json.Add("{" + v + "}");                    break;                          // no key: no pair
                    case 2:  json.Add("{" + k + "," + v + "," + v + "}"); text.Add($"'{keyText}':{valueText}"); break;
                    case 3:  json.Add("{" + v + "," + k + "," + k + "}"); text.Add($"'{keyText}':{valueText}"); break;
                    case 4:  json.Add("{" + k + ",\"value\":null}");      text.Add($"'{keyText}':nil"); break;
                    case 5 or 6 or 7: json.Add("{" + v + "," + k + "}");  text.Add($"'{keyText}':{valueText}"); break;
                    default: json.Add("{" + k + "," + v + "}");           text.Add($"'{keyText}':{valueText}"); break;
                }
            }
            stored = string.Join(",", text);
            return "[" + string.Join(",", json) + "]";
        }

        /// <summary>The same of a log body: the resource's attributes, then each record's own.</summary>
        public (string Body, List<string> Maps) LogRequest()
        {
            string resource = Pairs(0, rng.Next(0, 4), out string shared);
            var records = new List<string>(); var maps = new List<string>();
            for (int n = rng.Next(1, 4); n > 0; n--)
            {
                records.Add("{\"body\":{\"stringValue\":\"b\"},\"attributes\":" + Pairs(0, rng.Next(0, 6), out string own) + "}");
                maps.Add("{" + string.Join(",", new[] { shared, own }.Where(static s => s.Length > 0)) + "}");
            }
            return ("{\"resourceLogs\":[{\"resource\":{\"attributes\":" + resource + "},\"scopeLogs\":[{\"logRecords\":[" + string.Join(",", records) + "]}]}]}", maps);
        }

        public (string Body, List<string> Maps) Request()
        {
            string resource = Pairs(0, rng.Next(0, 4), out string shared);
            var spans = new List<string>(); var maps = new List<string>();
            for (int n = rng.Next(1, 4); n > 0; n--)
            {
                spans.Add(Span(Pairs(0, rng.Next(0, 6), out string own)));
                maps.Add("{" + string.Join(",", new[] { shared, own }.Where(static s => s.Length > 0)) + "}");
            }
            return ("{\"resourceSpans\":[{\"resource\":{\"attributes\":" + resource + "},\"scopeSpans\":[{\"spans\":[" + string.Join(",", spans) + "]}]}]}", maps);
        }
    }

    // ── Bodies, and the maps they give ──────────────────────────────────────

    internal static string Attr(string key, string value) => "{\"key\":\"" + key + "\",\"value\":{\"stringValue\":\"" + value + "\"}}";

    private static string Span(string attributes) =>
        "{\"traceId\":\"0af7651916cd43dd8448eb211c80319c\",\"spanId\":\"b7ad6b7169203331\",\"name\":\"n\",\"kind\":2," +
        "\"startTimeUnixNano\":\"1785300000000000000\",\"endTimeUnixNano\":\"1785300000012000000\",\"attributes\":" + attributes + "}";

    private static byte[] Body(string resource, params string[] spans) => Encoding.UTF8.GetBytes(
        "{\"resourceSpans\":[{\"resource\":{\"attributes\":[" + Attr("service.name", "orders") + (resource.Length > 0 ? "," + resource : "") + "]}," +
        "\"scopeSpans\":[{\"spans\":[" + string.Join(",", spans.Select(static s => Span("[" + s + "]"))) + "]}]}]}");

    private static List<SpanRecord> Parse(byte[] body)
    {
        var sink = new Sink();
        OtlpTraceStreamParser.Parse(body, sink);
        return sink.Spans;
    }

    private sealed class Sink : ISpanSink
    {
        public readonly List<SpanRecord> Spans = [];

        public int InternService(ReadOnlySpan<byte> serviceUtf8) => 0;

        public bool TryIngestRaw(TraceId traceId, SpanId spanId, SpanId parentSpanId, long startTimeUnixNano, long durationNanos,
            ReadOnlySpan<byte> nameUtf8, int serviceIdx, ReadOnlySpan<byte> serviceUtf8, SpanKind kind, SpanStatusCode status,
            short httpStatusCode, ReadOnlySpan<byte> msgpackAttributes)
        {
            Spans.Add(new SpanRecord
            {
                TraceId = traceId, SpanId = spanId, ParentSpanId = parentSpanId, StartTimeUnixNano = startTimeUnixNano,
                DurationNanos = durationNanos, Name = Encoding.UTF8.GetString(nameUtf8), ServiceName = Encoding.UTF8.GetString(serviceUtf8),
                Kind = kind, Status = status, HttpStatusCode = httpStatusCode, AttributesBytes = msgpackAttributes.ToArray(),
            });
            return true;
        }

        public void EndBatch() { }
    }

    /// <summary>
    /// A map as text, its pairs in order — <c>{'a':1,'b':[nil,0.5]}</c> — with whatever is left after the last one its header
    /// counts, or the exception it ends in.
    /// </summary>
    internal static string Text(ReadOnlyMemory<byte> map)
    {
        if (map.IsEmpty) return "{}";   // a span of no attributes is handed no map
        var text = new StringBuilder();
        var r    = new MessagePackReader(map);
        try
        {
            One(ref r, text);
            if (!r.End) text.Append($" and {r.Sequence.Length - r.Consumed} B after it");
        }
        catch (Exception e) { text.Append($" … {e.GetType().Name}"); }
        return text.ToString();

        static void One(ref MessagePackReader r, StringBuilder text)
        {
            switch (r.NextMessagePackType)
            {
                case MessagePackType.Nil:     r.ReadNil(); text.Append("nil"); break;
                case MessagePackType.Boolean: text.Append(r.ReadBoolean() ? "true" : "false"); break;
                case MessagePackType.Integer: text.Append(r.ReadInt64().ToString(CultureInfo.InvariantCulture)); break;
                case MessagePackType.Float:   text.Append(Number(r.ReadDouble())); break;
                case MessagePackType.String:  text.Append('\'').Append(r.ReadString()).Append('\''); break;
                case MessagePackType.Array:
                    text.Append('[');
                    for (int i = 0, n = r.ReadArrayHeader(); i < n; i++) { if (i > 0) text.Append(','); One(ref r, text); }
                    text.Append(']');
                    break;
                case MessagePackType.Map:
                    text.Append('{');
                    for (int i = 0, n = r.ReadMapHeader(); i < n; i++) { if (i > 0) text.Append(','); One(ref r, text); text.Append(':'); One(ref r, text); }
                    text.Append('}');
                    break;
                default: text.Append(r.NextMessagePackType); r.Skip(); break;
            }
        }
    }

    /// <summary>A double, told from an integer of the same value.</summary>
    private static string Number(double d)
    {
        string s = d.ToString("R", CultureInfo.InvariantCulture);
        return double.IsFinite(d) && s.AsSpan().IndexOfAny('.', 'E') < 0 ? s + ".0" : s;
    }
}
