using System.Buffers;
using System.Text.Json;
using Ameto.Core.Serialization;
using MessagePack;

namespace Ameto.Core.Tests;

/// <summary>
/// Every value an event may hold goes out as JSON. The ingest keeps a property as it was sent, so a writer that threw on
/// one, or recursed into it without a bound, took more than the event: the list of events it was on came back as an error,
/// or the process ended.
///
/// <para>Both doors of <see cref="LogEventJsonWriter"/> are asked — the event's own msgpack, and the dictionary
/// <see cref="LogEventSerializer"/> makes of it — and must write the same.</para>
/// </summary>
public sealed class StoredValueJsonTests
{
    private const int Limit = LogEventSerializer.MaxValueNesting;

    /// <summary>The value as a property, and the JSON it is written as.</summary>
    private static readonly Dictionary<string, (byte[] Value, string Json)> Values = new()
    {
        ["NaN"]                    = (Msgpack(static (ref MessagePackWriter w) => w.Write(double.NaN)),              "\"NaN\""),
        ["infinity"]               = (Msgpack(static (ref MessagePackWriter w) => w.Write(double.PositiveInfinity)), "\"Infinity\""),
        ["negative infinity"]      = (Msgpack(static (ref MessagePackWriter w) => w.Write(double.NegativeInfinity)), "\"-Infinity\""),
        ["single NaN"]             = (Msgpack(static (ref MessagePackWriter w) => w.Write(float.NaN)),               "\"NaN\""),
        ["single infinity"]        = (Msgpack(static (ref MessagePackWriter w) => w.Write(float.NegativeInfinity)),  "\"-Infinity\""),
        ["NaN in an array"]        = (Msgpack(static (ref MessagePackWriter w) => { w.WriteArrayHeader(2); w.Write(double.NaN); w.Write(1.5); }), "[\"NaN\",1.5]"),
        ["NaN in a map"]           = (Msgpack(static (ref MessagePackWriter w) => { w.WriteMapHeader(1); w.Write("k"); w.Write(double.NaN); }),    "{\"k\":\"NaN\"}"),
        ["the largest double"]     = (Msgpack(static (ref MessagePackWriter w) => w.Write(double.MaxValue)),         "1.7976931348623157E+308"),

        ["arrays to the limit"]    = (Nested(Limit, map: false),     Opened(Limit, "[", "7", "]")),
        ["arrays past the limit"]  = (Nested(Limit + 1, map: false), Opened(Limit, "[", "\"\\u003Cnull\\u003E\"", "]")),
        ["arrays to the bottom"]   = (Nested(60_000, map: false),    Opened(Limit, "[", "\"\\u003Cnull\\u003E\"", "]")),
        ["maps to the limit"]      = (Nested(Limit, map: true),      Opened(Limit, "{\"m\":", "7", "}")),
        ["maps past the limit"]    = (Nested(Limit + 1, map: true),  Opened(Limit, "{\"m\":", "null", "}")),
        ["maps to the bottom"]     = (Nested(20_000, map: true),     Opened(Limit, "{\"m\":", "null", "}")),
    };

    public static TheoryData<string> Names => [.. Values.Keys];

    [Theory]
    [MemberData(nameof(Names))]
    public void Both_doors_write_any_value(string name)
    {
        var (value, json) = Values[name];
        byte[] props = Msgpack((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(3);
            w.Write("Before"); w.Write("b");
            w.Write("Value");  w.WriteRaw(value);
            w.Write("After");  w.Write("a");
        });
        string expected = $"{{\"Before\":\"b\",\"Value\":{json},\"After\":\"a\"}}";

        Assert.Equal(expected, Props(Event(raw: props)));

        var map = LogEventSerializer.DeserializePropertiesMap(props);
        Assert.NotNull(map);
        // The dictionary holds "<null>" for an element the reader reads as nothing, so the two doors meet on that text.
        Assert.Equal(expected, Props(Event(map: map)));
    }

    /// <summary>A value boxed as a <see cref="float"/>, which only a hand-built event holds: the reader makes doubles.</summary>
    [Fact]
    public void A_boxed_single_is_written_too()
    {
        var map = new Dictionary<string, object?> { ["a"] = float.NaN, ["b"] = float.PositiveInfinity, ["c"] = 0.1f };
        Assert.Equal("{\"a\":\"NaN\",\"b\":\"Infinity\",\"c\":0.1}", Props(Event(map: map)));
    }

    /// <summary>One property read on its own, as a filter reads it, is bounded like the whole map.</summary>
    [Fact]
    public void One_property_read_alone_is_bounded_the_same()
    {
        byte[] props = Msgpack(static (ref MessagePackWriter w) => { w.WriteMapHeader(1); w.Write("Value"); w.WriteRaw(Nested(60_000, map: false)); });

        Assert.True(LogEventSerializer.TryReadProperty(props, "Value", out object? value));

        int levels = 0;
        while (value is object[] array) { levels++; value = Assert.Single(array); }
        Assert.Equal(Limit, levels);
        Assert.Equal("<null>", value);
    }

    private static LogEvent Event(ReadOnlyMemory<byte> raw = default, Dictionary<string, object?>? map = null) => new()
    {
        Id              = new EventId(0, 1),
        Timestamp       = DateTimeOffset.UnixEpoch,
        Level           = LogLevel.Information,
        MessageTemplate = "t",
        RawProperties   = raw,
        Properties      = map,
    };

    private static string Props(LogEvent ev)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer)) LogEventJsonWriter.Write(writer, ev);
        using var json = JsonDocument.Parse(buffer.WrittenMemory, new JsonDocumentOptions { MaxDepth = 256 });
        return json.RootElement.GetProperty("props").GetRawText();
    }

    private static string Opened(int levels, string open, string inside, string close) =>
        string.Concat(Enumerable.Repeat(open, levels)) + inside + string.Concat(Enumerable.Repeat(close, levels));

    private static byte[] Nested(int levels, bool map) => Msgpack((ref MessagePackWriter w) =>
    {
        for (int i = 0; i < levels; i++)
        {
            if (map) { w.WriteMapHeader(1); w.Write("m"); }
            else     w.WriteArrayHeader(1);
        }
        w.Write(7);
    });

    private delegate void Pack(ref MessagePackWriter writer);

    private static byte[] Msgpack(Pack pack)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        var writer = new MessagePackWriter(buffer);
        pack(ref writer);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }
}
