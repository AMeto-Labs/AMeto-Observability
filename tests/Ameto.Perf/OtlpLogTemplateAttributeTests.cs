using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ameto.Core;
using Ameto.Ingestion;
using Ameto.Otel;
using Ameto.Otel.Models;
using Ameto.Testing;
using Google.Protobuf;
using MessagePack;
using Xunit;
using static Ameto.Perf.OtlpProtoPayloads;

namespace Ameto.Perf;

/// <summary>
/// A record that carries its message template beside a rendered body, in the attribute
/// <c>{OriginalFormat}</c>, is stored under that template — on the JSON road, the protobuf road and
/// in the mapper both are pinned to — and keeps its body where the template could not be rendered
/// back from the record's attributes.
///
/// <para>Every shape is read four ways (JSON and protobuf, each with the body before the attributes
/// and after them) and compared with the mapper: the template, and the property map byte for byte.</para>
/// </summary>
public sealed class OtlpLogTemplateAttributeTests
{
    private const string Key      = "{OriginalFormat}";
    private const string Rendered = "the rendered text";
    private const ulong  Nanos    = 1_783_953_780_000_000_000UL;

    private static readonly JsonSerializerOptions Dom = new();

    /// <summary>An attribute for either wire form: text, a whole number, a flag, nothing, a list of pairs — or, protobuf only, a string of raw bytes.</summary>
    private readonly record struct Attr(string Name, object? Value);

    private sealed record Shape(object? Body, Attr[] Attributes, Attr[]? Resource = null, string? SpanId = null, bool AttributesFirst = false);

    private static Attr S(string name, string value) => new(name, value);
    private static Attr Template(object? value)      => new(Key, value);

    // ── The rule ─────────────────────────────────────────────────────────

    [Fact]
    public void A_template_beside_a_rendered_body_is_the_events_template_and_leaves_its_properties()
    {
        var shape = new Shape("User alice signed in from 10.0.0.7",
            [S("UserName", "alice"), Template("User {UserName} signed in from {Ip}"), S("Ip", "10.0.0.7")],
            Resource: [S("host.name", "web-1")],
            SpanId: "b7ad6b7169203300");

        Check(shape, "User {UserName} signed in from {Ip}", "host.name", "UserName", "Ip", "@sp");
    }

    [Fact]
    public void A_hole_no_attribute_fills_leaves_the_body_the_template_and_the_attribute_a_property()
    {
        var shape = new Shape("User alice signed in from 10.0.0.7",
            [S("UserName", "alice"), Template("User {UserName} signed in from {Ip}")]);

        Check(shape, "User alice signed in from 10.0.0.7", "UserName", Key);
    }

    [Fact]
    public void The_attributes_come_in_any_order_and_one_fills_every_hole_of_its_name()
    {
        Check(new Shape(Rendered, [S("B", "2"), Template("{A} then {B} then {A}"), S("C", "3"), S("A", "1")]),
            "{A} then {B} then {A}", "B", "C", "A");

        // …but not a hole of another name.
        Check(new Shape(Rendered, [S("B", "2"), S("B", "3"), Template("{A} then {B}")]),
            Rendered, "B", "B", Key);
    }

    [Theory]
    [InlineData("Application started")]
    [InlineData("another text than the body's")]
    public void A_text_with_no_hole_is_taken_as_it_is(string template)
    {
        Check(new Shape("Application started", [Template(template)]), template);
    }

    [Fact]
    public void A_value_that_is_no_text_or_an_empty_one_stays_a_property()
    {
        object?[] values = [5L, true, null, "", new Attr[] { S("inner", "x") }];
        foreach (object? value in values)
            Check(new Shape(Rendered, [Template(value), S("Name", "x")]), Rendered, Key, "Name");
    }

    [Fact]
    public void The_first_one_decides()
    {
        // The first is a template: taken, and the second stays where it was.
        Check(new Shape(Rendered, [Template("Hello {Name}"), S("Name", "x"), Template("Another")]),
            "Hello {Name}", "Name", Key);

        // The first is not: the second, a good one, is not asked.
        Check(new Shape(Rendered, [Template(5L), S("Name", "x"), Template("Hello {Name}")]),
            Rendered, Key, "Name", Key);
    }

    [Theory]
    // What the page's renderer looks a hole up by.
    [InlineData("{Name}", "Name", true)]
    [InlineData("{Name:000}", "Name", true)]
    [InlineData("{Name,10}", "Name", true)]
    [InlineData("{Name,-10:N2}", "Name", true)]
    [InlineData("{Name:hh,mm}", "Name", true)]
    [InlineData("{ Name }", "Name", true)]
    [InlineData("{\tName\r\n}", "Name", true)]
    [InlineData("{\u000BName\u000C}", "Name", true)]
    [InlineData("{@Name}", "Name", true)]
    [InlineData("{$Name}", "Name", true)]
    [InlineData("{ @Name }", "Name", true)]
    [InlineData("{0}", "0", true)]
    [InlineData("{Имя}", "Имя", true)]
    [InlineData("{Name} and {Name}", "Name", true)]
    // …and what it does not find.
    [InlineData("{@Name}", "@Name", false)]       // a sender's own "@Name": the renderer looks up "Name"
    [InlineData("{@@Name}", "@Name", true)]       // one prefix is taken off, not two
    [InlineData("{@@Name}", "Name", false)]
    [InlineData("{@ Name}", " Name", true)]       // …and what follows it is not trimmed again
    [InlineData("{@ Name}", "Name", false)]
    [InlineData("{Name}", "name", false)]
    [InlineData("{Name }{Other}", "Name", false)]
    [InlineData("{Other}{Name}", "Name", false)]
    [InlineData("{:x}", "Name", false)]
    [InlineData("{Name\u00A0}", "Name", false)]   // a space of more than one byte stays in the name
    // What is a hole at all: a brace, the first closing one after it, something between.
    [InlineData("{}", "Name", true)]
    [InlineData("{} {Name}", "Name", true)]
    [InlineData("{} {Other}", "Name", false)]
    [InlineData("{}{Name}", "Name", true)]
    [InlineData("{}{Other}", "Name", false)]
    [InlineData("{Name", "Other", true)]
    [InlineData("}{Name", "Other", true)]
    [InlineData("a } b {Name}", "Name", true)]
    [InlineData("a } b {Other}", "Name", false)]
    [InlineData("{Name} {Other", "Name", true)]
    [InlineData("{{Name}}", "Name", false)]       // no escape to the renderer: the hole is "{Name"
    [InlineData("{{Name}}", "{Name", true)]
    [InlineData("{Na{me}", "Na{me", true)]
    public void A_hole_is_what_the_pages_renderer_takes_for_one(string template, string attribute, bool taken)
    {
        var shape = new Shape(Rendered, [S(attribute, "v"), Template(template)]);
        if (taken) Check(shape, template, attribute);
        else       Check(shape, Rendered, attribute, Key);
    }

    [Fact]
    public void Only_the_records_own_attributes_fill_a_hole()
    {
        // The resource's do not…
        Check(new Shape(Rendered, [Template("in {Region}")], Resource: [S("Region", "eu")]),
            Rendered, "Region", Key);

        // …nor the span id the record is stored with.
        Check(new Shape(Rendered, [Template("span {@@sp}")], SpanId: "b7ad6b7169203300"),
            Rendered, Key, "@sp");
    }

    [Fact]
    public void The_key_inside_a_value_is_not_the_attribute()
    {
        var nested = new Attr("ctx", new Attr[] { Template("Hello {Name}") });

        Check(new Shape(Rendered, [nested, S("Name", "x")]), Rendered, "ctx", "Name");

        // The same bytes in a text.
        Check(new Shape(Rendered, [S("note", "°" + Key), S("Name", "x")]), Rendered, "note", "Name");

        // One behind such a value is found, and it alone leaves the map.
        Check(new Shape(Rendered, [nested, S("note", "°" + Key), Template("Hello {Name}"), S("Name", "x")]),
            "Hello {Name}", "ctx", "note", "Name");
    }

    [Theory]
    [InlineData(1, -1, true)]
    [InlineData(63, -1, true)]
    [InlineData(63, 62, false)]
    [InlineData(64, -1, true)]
    [InlineData(64, 0, false)]
    [InlineData(64, 31, false)]
    [InlineData(64, 63, false)]
    [InlineData(65, -1, false)]    // one hole more than is checked: the body stays, filled or not
    [InlineData(200, -1, false)]
    public void As_many_holes_as_are_checked_and_no_more(int holes, int unfilled, bool taken)
    {
        string template = string.Concat(Enumerable.Range(0, holes).Select(static i => $"{{P{i}}} "));
        var attributes  = Enumerable.Range(0, holes).Where(i => i != unfilled).Select(static i => S($"P{i}", "v")).ToList();
        string[] names  = [.. attributes.Select(static a => a.Name)];
        attributes.Insert(attributes.Count / 2, Template(template));

        if (taken) Check(new Shape(Rendered, [.. attributes]), template, names);
        else       Check(new Shape(Rendered, [.. attributes]), Rendered, [.. attributes.Select(static a => a.Name)]);
    }

    [Fact]
    public void A_body_that_is_no_text_takes_the_template_too()
    {
        Check(new Shape(null, [Template("Hello {Name}"), S("Name", "x")]), "Hello {Name}", "Name");
        Check(new Shape(42L,  [Template("Hello {Name}"), S("Name", "x")]), "Hello {Name}", "Name");

        // …and without one that can be taken it has none, as before.
        Check(new Shape(42L,  [Template("Hello {Name}")]), string.Empty, Key);
    }

    /// <summary>
    /// Neither parser writes a key that is no text; the walk over a record's pairs passes one over
    /// all the same, where it looks for the attribute and where it looks for what fills its holes.
    /// </summary>
    [Fact]
    public void A_key_that_is_no_text_is_passed_over()
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        var w      = new MessagePackWriter(buffer);
        w.Write(5);      w.Write("five");
        w.Flush();
        int start = buffer.WrittenCount;
        w.Write(Key);    w.Write("Hello {Name}");
        w.Flush();
        int end = buffer.WrittenCount;
        w.WriteNil();    w.Write(1);
        w.Write("Name"); w.Write("v");
        w.Flush();

        Assert.True(OtlpMessageTemplate.TryTake(buffer.WrittenMemory, 4, out var taken));
        Assert.Equal((start, end), (taken.PairStart, taken.PairEnd));
        Assert.Equal("Hello {Name}", Encoding.UTF8.GetString(buffer.WrittenSpan.Slice(taken.TextStart, taken.TextLength)));

        // The pairs counted stop short of the one that fills the hole: not taken.
        Assert.False(OtlpMessageTemplate.TryTake(buffer.WrittenMemory, 3, out _));
        Assert.False(OtlpMessageTemplate.TryTake(buffer.WrittenMemory, 0, out _));
    }

    // ── What each road has of its own ───────────────────────────────────────────

    [Fact]
    public void An_escaped_key_and_an_escaped_template_are_read_as_what_they_say()
    {
        const string json = """
            {"resourceLogs":[{"scopeLogs":[{"logRecords":[{"timeUnixNano":"1783953780000000000","severityNumber":9,
              "body":{"stringValue":"Say \"hi\" twice"},
              "attributes":[
                {"key":"Word","value":{"stringValue":"hi"}},
                {"value":{"stringValue":"Say \"{Word}\" twice\n\u0414\u0430"},"key":"\u007bOriginalFormat\u007d"}
              ]}]}]}]}
            """;
        byte[] utf8 = Encoding.UTF8.GetBytes(json);

        var reference = Assert.Single(OtlpLogMapper.Map(JsonSerializer.Deserialize<ExportLogsServiceRequest>(utf8, Dom)!, NodeId.Local.Value));
        Assert.Equal("Say \"{Word}\" twice\nДа", reference.MessageTemplate);
        Assert.Equal(["Word"], Keys(reference.RawProperties.Span));

        var sink = new OtlpLogProtoParityTests.CapturingSink();
        Assert.Equal((1, 0), OtlpLogStreamParser.Parse(utf8, sink));
        Same(reference, Assert.Single(sink.Records), "JSON");
    }

    [Fact]
    public void A_template_of_bytes_that_are_not_text_is_taken_as_it_is_stored()
    {
        byte[] raw   = [.. "Hi "u8, 0xFF, .. " {Name}"u8];
        byte[] proto = Proto(new Shape(Rendered, [new Attr(Key, raw), S("Name", "x")]));

        var reference = Assert.Single(OtlpLogMapper.Map(OtlpProtoDecoder.DecodeLogs(proto, proto.Length), NodeId.Local.Value));
        Assert.Equal("Hi \uFFFD {Name}", reference.MessageTemplate);
        Assert.Equal(["Name"], Keys(reference.RawProperties.Span));

        var sink = new OtlpLogProtoParityTests.CapturingSink();
        Assert.Equal((1, 0), OtlpLogProtoParser.Parse(proto, sink));
        Same(reference, Assert.Single(sink.Records), "protobuf");
    }

    /// <summary>
    /// A record is measured as it came, the attribute in its map: one that fits so is taken, one a
    /// byte over is refused as it was before — with its body named, and the size its map would have had.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_record_past_the_map_limit_is_refused_as_before(bool protobuf)
    {
        var shape = new Shape(Rendered, [Template("Hello {Name}"), S("Name", new string('x', 100))]);
        int whole = WholeMapBytes(shape);

        var fits = new LimitedSink(whole);
        Assert.Equal((1, 0), Parse(shape, protobuf, fits));
        Assert.Equal("Hello {Name}", Assert.Single(fits.Records).Template);
        Assert.Equal(["Name"], Keys(fits.Records[0].Props));
        Assert.Empty(fits.Oversized);

        var over = new LimitedSink(whole - 1);
        Assert.Equal((0, 1), Parse(shape, protobuf, over));
        Assert.Empty(over.Records);
        Assert.Equal((Rendered, (long)whole), Assert.Single(over.Oversized));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Taking_a_template_allocates_nothing(bool protobuf)
    {
        // Each kind of record the rule tells apart: taken, kept for an unfilled hole, and without the attribute.
        Shape[] shapes =
        [
            new("User alice signed in from 10.0.0.7", [S("UserName", "alice"), Template("User {UserName} signed in from {Ip}"), S("Ip", "10.0.0.7")], SpanId: "b7ad6b7169203300"),
            new("User bob signed in", [S("UserName", "bob"), Template("User {UserName} signed in from {Ip}")]),
            new("Plain", [S("UserName", "carol"), new Attr("ctx", new Attr[] { Template("x {y}") })]),
        ];
        byte[][] bodies = [.. shapes.Select(s => protobuf ? Proto(s) : Json(s))];

        var sink = new LimitedSink(int.MaxValue) { Keep = false };
        foreach (byte[] body in bodies)
        {
            for (int i = 0; i < 50; i++) Parse(body, protobuf, sink);
            var read = AllocationWindows.Measure(1, _ => Parse(body, protobuf, sink));
            Assert.True(read.Fewest == 0, $"one parse allocated {read}");
        }
        Assert.True(sink.Taken > 0 && sink.Taken < sink.Seen, $"setup: {sink.Taken} of {sink.Seen} taken");
    }

    // ── Reading a shape every way ───────────────────────────────────────────────

    private static void Check(Shape shape, string template, params string[] keys)
    {
        foreach (bool attributesFirst in new[] { false, true })
        {
            var s = shape with { AttributesFirst = attributesFirst };
            string how = attributesFirst ? "attributes first" : "body first";

            byte[] json   = Json(s);
            var reference = Assert.Single(OtlpLogMapper.Map(JsonSerializer.Deserialize<ExportLogsServiceRequest>(json, Dom)!, NodeId.Local.Value));
            Assert.Equal(template, reference.MessageTemplate);
            Assert.Equal(keys, Keys(reference.RawProperties.Span));

            var fromJson = new OtlpLogProtoParityTests.CapturingSink();
            Assert.Equal((1, 0), OtlpLogStreamParser.Parse(json, fromJson));
            Same(reference, Assert.Single(fromJson.Records), $"JSON, {how}");

            byte[] proto  = Proto(s);
            var fromProto = new OtlpLogProtoParityTests.CapturingSink();
            Assert.Equal((1, 0), OtlpLogProtoParser.Parse(proto, fromProto));
            Same(reference, Assert.Single(fromProto.Records), $"protobuf, {how}");

            // The object model as read from protobuf has no nested values, so only its template is compared.
            var protoDom = Assert.Single(OtlpLogMapper.Map(OtlpProtoDecoder.DecodeLogs(proto, proto.Length), NodeId.Local.Value));
            Assert.Equal(template, protoDom.MessageTemplate);
            Assert.Equal(keys, Keys(protoDom.RawProperties.Span));
        }
    }

    private static void Same(LogEvent reference, OtlpLogProtoParityTests.CapturingSink.Record record, string road)
    {
        Assert.Equal(reference.MessageTemplate, record.Tmpl);
        Assert.True(Normalise(reference.RawProperties.Span).SequenceEqual(Normalise(record.Props)),
            $"{road}: the property map differs\n  mapper: {Convert.ToHexString(reference.RawProperties.Span)}\n  parser: {Convert.ToHexString(record.Props)}");
    }

    /// <summary>An empty map and no bytes at all are the same map: the mapper writes the second, the parsers the first.</summary>
    private static ReadOnlySpan<byte> Normalise(ReadOnlySpan<byte> props)
        => props.Length == 1 && props[0] == 0x80 ? default : props;

    /// <summary>A map's keys in the order they are written, every one of them — and that its header counts them.</summary>
    private static string[] Keys(ReadOnlySpan<byte> map)
    {
        if (map.IsEmpty) return [];
        var r    = new MessagePackReader(map.ToArray());
        var keys = new string[r.ReadMapHeader()];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = r.ReadString()!;
            r.Skip();
        }
        Assert.True(r.End, "the map holds more than its header counts");
        return keys;
    }

    private static (int Ingested, int Dropped) Parse(Shape shape, bool protobuf, IOtlpLogSink sink)
        => Parse(protobuf ? Proto(shape) : Json(shape), protobuf, sink);

    private static (int Ingested, int Dropped) Parse(byte[] body, bool protobuf, IOtlpLogSink sink)
        => protobuf ? OtlpLogProtoParser.Parse(body, sink) : OtlpLogStreamParser.Parse(body, sink);

    /// <summary>The record's map as it came, every attribute in it: what its size is measured as.</summary>
    private static int WholeMapBytes(Shape shape)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        var w      = new MessagePackWriter(buffer);
        w.WriteMapHeader(shape.Attributes.Length);
        foreach (var a in shape.Attributes)
        {
            w.Write(a.Name);
            w.Write((string)a.Value!);
        }
        w.Flush();
        return buffer.WrittenCount;
    }

    private sealed class LimitedSink(int limit) : IOtlpLogSink
    {
        public readonly List<(string Template, byte[] Props)> Records = [];
        public readonly List<(string Template, long Bytes)> Oversized = [];
        public bool Keep = true;
        public int  Seen, Taken;

        public int MaxEventPayloadBytes => limit;

        public bool TryIngestRaw(long tsTicks, byte level, ReadOnlySpan<byte> templateUtf8, ReadOnlySpan<byte> msgpackProps,
                                 ulong traceHi, ulong traceLo, ulong spanId, ReadOnlySpan<byte> serviceUtf8)
        {
            Seen++;
            if (templateUtf8.IndexOf((byte)'{') >= 0) Taken++;
            if (Keep) Records.Add((Encoding.UTF8.GetString(templateUtf8), msgpackProps.ToArray()));
            return true;
        }

        public bool TryIngestOversized(long tsTicks, byte level, ReadOnlySpan<byte> templateUtf8, long payloadBytes,
                                       ulong traceHi, ulong traceLo, ulong spanId, ReadOnlySpan<byte> serviceUtf8, int serviceIdx)
        {
            Oversized.Add((Encoding.UTF8.GetString(templateUtf8), payloadBytes));
            return false;
        }

        public void NotifyBatchEnqueued() { }
    }

    // ── The two wire forms of a shape ───────────────────────────────────────────

    private static byte[] Json(Shape s)
    {
        var record = new JsonObject
        {
            ["timeUnixNano"]   = Nanos.ToString(CultureInfo.InvariantCulture),
            ["severityNumber"] = 9,
        };
        var attributes = new JsonArray([.. s.Attributes.Select(JsonPair)]);
        if (s.AttributesFirst) record["attributes"] = attributes;
        if (s.Body is not null) record["body"] = JsonValue(s.Body);
        if (!s.AttributesFirst) record["attributes"] = attributes;
        if (s.SpanId is not null) record["spanId"] = s.SpanId;

        var block = new JsonObject();
        if (s.Resource is { } resource)
            block["resource"] = new JsonObject { ["attributes"] = new JsonArray([.. resource.Select(JsonPair)]) };
        block["scopeLogs"] = new JsonArray(new JsonObject { ["logRecords"] = new JsonArray(record) });

        return Encoding.UTF8.GetBytes(new JsonObject { ["resourceLogs"] = new JsonArray(block) }.ToJsonString());
    }

    private static JsonNode JsonPair(Attr a) => new JsonObject { ["key"] = a.Name, ["value"] = JsonValue(a.Value) };

    private static JsonObject JsonValue(object? value) => value switch
    {
        string text => new JsonObject { ["stringValue"] = text },
        bool flag   => new JsonObject { ["boolValue"] = flag },
        long number => new JsonObject { ["intValue"] = number.ToString(CultureInfo.InvariantCulture) },
        Attr[] list => new JsonObject { ["kvlistValue"] = new JsonObject { ["values"] = new JsonArray([.. list.Select(JsonPair)]) } },
        null        => new JsonObject(),
        _           => throw new NotSupportedException($"no JSON form for {value.GetType().Name}"),
    };

    private static byte[] Proto(Shape s) => Msg(c => Nested(c, 1, Msg(block =>
    {
        if (s.Resource is { } resource)
            Nested(block, 1, Msg(r => { foreach (var a in resource) Nested(r, 1, ProtoPair(a)); }));
        Nested(block, 2, Msg(scope => Nested(scope, 2, Msg(record =>
        {
            record.WriteTag(1, WireFormat.WireType.Fixed64); record.WriteFixed64(Nanos);
            record.WriteTag(2, WireFormat.WireType.Varint);  record.WriteEnum(9);
            if (!s.AttributesFirst && s.Body is not null) Nested(record, 5, ProtoValue(s.Body));
            foreach (var a in s.Attributes) Nested(record, 6, ProtoPair(a));
            if (s.AttributesFirst && s.Body is not null) Nested(record, 5, ProtoValue(s.Body));
            if (s.SpanId is not null)
            {
                record.WriteTag(10, WireFormat.WireType.LengthDelimited);
                record.WriteBytes(ByteString.CopyFrom(Convert.FromHexString(s.SpanId)));
            }
        }))));
    })));

    private static byte[] ProtoPair(Attr a) => Msg(c =>
    {
        c.WriteTag(1, WireFormat.WireType.LengthDelimited); c.WriteString(a.Name);
        Nested(c, 2, ProtoValue(a.Value));
    });

    private static byte[] ProtoValue(object? value) => Msg(v =>
    {
        switch (value)
        {
            case string text: v.WriteTag(1, WireFormat.WireType.LengthDelimited); v.WriteString(text); break;
            case byte[] raw:  v.WriteTag(1, WireFormat.WireType.LengthDelimited); v.WriteBytes(ByteString.CopyFrom(raw)); break;
            case bool flag:   v.WriteTag(2, WireFormat.WireType.Varint); v.WriteBool(flag); break;
            case long number: v.WriteTag(3, WireFormat.WireType.Varint); v.WriteInt64(number); break;
            case Attr[] list: Nested(v, 6, Msg(k => { foreach (var a in list) Nested(k, 1, ProtoPair(a)); })); break;
            case null:        break;
            default:          throw new NotSupportedException($"no protobuf form for {value.GetType().Name}");
        }
    });
}
