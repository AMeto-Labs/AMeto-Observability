using System.Buffers;
using MessagePack;
using Ameto.Core;
using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>
/// A table takes most of its numbers, and the texts it finds a row's group by, off the bytes of the row with no object made of
/// them. What is read so is what reading the value would have given: held here to that, over maps no sender should write and some do.
/// </summary>
public sealed class SelectFieldReaderTests
{
    private const char Dot = PropertyPath.Separator;

    private static readonly string[] Keys  = ["a", "b", "a.b", "a.b.c", "http", "http.route", "route", "@name", "0", ""];
    internal static readonly string[] Paths =
    [
        "a", "b", $"a{Dot}b", $"a{Dot}b{Dot}c", "a.b", $"http{Dot}route", $"b{Dot}a", $"a{Dot}{PropertyPath.IndexMarker}0", $"a{Dot}0",
        $"a{Dot}{PropertyPath.AnyElement}", "missing", "", $"{Dot}a", "@t", "@tr", "@service", "@l", "@mt", "@id", "@x", "@name", "@duration", "@status", "@parent",
    ];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void What_is_read_without_an_object_is_what_the_value_would_have_been(int seed)
    {
        var rng     = new Random(seed);
        var columns = Paths.Select(static p => new SelectColumn { Kind = SelectColumnKind.Property, Property = p, Alias = p }).ToArray();
        int texts = 0, numbers = 0, nothing = 0, left = 0;
        Span<char> room = new char[400];
        for (int i = 0; i < 50_000; i++)
        {
            byte[] map    = Map(rng);
            bool   isSpan = rng.Next(2) == 0;
            var    column = columns[rng.Next(columns.Length)];
            string what   = $"{column.Property.Replace(Dot, '/')} of {(isSpan ? "a span" : "an event")} with {MessagePackSerializer.ConvertToJson(Readable(map))}";
            using var fields = new SelectFieldReader();

            // Each is asked of a row nothing has been read off yet: a map once decoded is read another way.
            fields.MoveTo(Row(map, isSpan));
            object? value = fields.ReadValue(column);
            fields.MoveTo(Row(map, isSpan));
            var destination = room[..(rng.Next(4) == 0 ? rng.Next(12) : room.Length)];
            var asText      = fields.ReadText(column, destination, out int length);
            fields.MoveTo(Row(map, isSpan));
            var asNumber    = fields.ReadNumber(column, out var number);

            string? text = FilterScan.TextOf(value);
            if (asText == FilterEvaluator.ScalarProbe.Value) { Assert.True(destination[..length].SequenceEqual(text), what); texts++; }
            if (asText == FilterEvaluator.ScalarProbe.Absent) { Assert.True(value is null, what); nothing++; }

            var key = SortKey.Of(value);
            if (asNumber == FilterEvaluator.ScalarProbe.Value) { AssertSame(key, number, what); numbers++; }
            if (asNumber == FilterEvaluator.ScalarProbe.Absent) { Assert.True(value is null, what); AssertSame(key, number, what); }

            // What is a plain text or a number, of an attribute read by its name, is not left to the other road.
            if (asText == FilterEvaluator.ScalarProbe.Unavailable) left++;
            if (value is string or long or ulong && column.Property is "a" or "b" && text!.Length <= destination.Length)
                Assert.True(asText == FilterEvaluator.ScalarProbe.Value, what);
            if (value is long or ulong or double or float && column.Property is "a" or "b")
                Assert.True(asNumber == FilterEvaluator.ScalarProbe.Value, what);

            // And a row is ordered by what its value is ordered by, and counted when it has one.
            fields.MoveTo(Row(map, isSpan));
            if (column.Property is not ("@t" or "@l")) AssertSame(key, fields.ReadSortKey(column), what);
            fields.MoveTo(Row(map, isSpan));
            Assert.True(fields.Has(column) == value is not null, what);
        }
        Assert.All(new[] { texts, numbers, nothing, left }, static n => Assert.InRange(n, 500, 50_000));
    }

    private static void AssertSame(SortKey expected, SortKey key, string what)
    {
        Assert.True(SortKey.Compare(in expected, in key, false) == 0, what);
        Assert.True((expected.IsNumber, expected.HasOrder, expected.Text) == (key.IsNumber, key.HasOrder, key.Text), what);
        Assert.True(expected.TryGetNumber(out double e) == key.TryGetNumber(out double k) && e.Equals(k), what);
        Assert.True(Equals(expected.ToNumber(), key.ToNumber()), what);
    }

    [Fact]
    public void A_text_that_does_not_fit_is_not_cut()
    {
        var column = new SelectColumn { Kind = SelectColumnKind.Property, Property = "a", Alias = "a" };
        using var fields = new SelectFieldReader();
        fields.MoveTo(Row(One("a", static (ref MessagePackWriter w) => w.Write("twelve chars")), isSpan: true));
        Assert.Equal((FilterEvaluator.ScalarProbe.Unavailable, 0), (fields.ReadText(column, new char[11], out int length), length));
        Assert.Equal((FilterEvaluator.ScalarProbe.Value, 12), (fields.ReadText(column, new char[12], out length), length));

        fields.MoveTo(Row(One("a", static (ref MessagePackWriter w) => w.Write(-1234)), isSpan: true));
        Assert.Equal((FilterEvaluator.ScalarProbe.Unavailable, 0), (fields.ReadText(column, new char[4], out length), length));
        char[] exact = new char[5];
        Assert.Equal((FilterEvaluator.ScalarProbe.Value, 5), (fields.ReadText(column, exact, out length), length));
        Assert.Equal("-1234", new string(exact));
    }

    /// <summary>A map nested under the first part of a dotted name has the name first, and the key with the dots after it.</summary>
    [Fact]
    public void A_dotted_name_is_one_key_only_where_nothing_is_nested_under_it()
    {
        var column = new SelectColumn { Kind = SelectColumnKind.Property, Property = $"http{Dot}route", Alias = "http.route" };
        Assert.Equal("http.route", column.Key);
        using var fields = new SelectFieldReader();
        char[] room = new char[20];

        fields.MoveTo(Row(One("http.route", static (ref MessagePackWriter w) => w.Write("/a")), isSpan: false));
        Assert.Equal(FilterEvaluator.ScalarProbe.Value, fields.ReadText(column, room, out _));

        // {"http": {"route": "/b"}, "http.route": "/a"}
        fields.MoveTo(Row(Write(static (ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(2);
            w.Write("http");
            w.WriteMapHeader(1);
            w.Write("route");
            w.Write("/b");
            w.Write("http.route");
            w.Write("/a");
        }), isSpan: false));
        Assert.Equal(FilterEvaluator.ScalarProbe.Unavailable, fields.ReadText(column, room, out _));
        Assert.Equal(FilterEvaluator.ScalarProbe.Unavailable, fields.ReadNumber(column, out _));
        Assert.Equal("/b", fields.ReadValue(column));
    }

    [Theory]
    [InlineData("a", "a")]
    [InlineData("a/b", "a.b")]
    [InlineData("a.b", "a.b")]           // written ['a.b']: that key alone
    [InlineData("@l", null)]             // a field, of the events or of a span
    [InlineData("Level", null)]
    [InlineData("@duration", null)]
    [InlineData("@name", null)]
    [InlineData("a/#0", null)]           // a place in a list
    [InlineData("a/#%", null)]
    public void Only_an_attribute_has_a_key(string path, string? key)
    {
        string property = path.Replace('/', Dot).Replace('#', PropertyPath.IndexMarker);
        Assert.Equal(key, new SelectColumn { Kind = SelectColumnKind.Property, Property = property, Alias = "a" }.Key);
        Assert.Null(new SelectColumn { Kind = SelectColumnKind.Json, Property = property, Alias = "a" }.Key);
        Assert.Null(new SelectColumn { Kind = SelectColumnKind.Xml, Property = property, Alias = "a" }.Key);
    }

    // ── Rows ──────────────────────────────────────────────────────────────────

    private delegate void Writes(ref MessagePackWriter w);

    private static byte[] Write(Writes write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var w      = new MessagePackWriter(buffer);
        write(ref w);
        w.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] One(string key, Writes value) => Write((ref MessagePackWriter w) => { w.WriteMapHeader(1); w.Write(key); value(ref w); });

    internal static LogEvent Row(byte[] map, bool isSpan) => isSpan
        ? new SpanEvent().Fill(1, 2, 3, 0, 1_000_000_000, 1_500_000, "GET /", "shop", "Ok", "Server", map)
        : new LogEvent
        {
            Id = new EventId(0u, 7u), Timestamp = DateTimeOffset.UnixEpoch, Level = LogLevel.Error, MessageTemplate = "m", ServiceName = "gate",
            RawProperties = map,
        };

    internal static byte[] Map(Random rng) => Write((ref MessagePackWriter w) =>
    {
        if (rng.Next(50) == 0) { w.Write("no map"); return; }
        int pairs = rng.Next(6);
        w.WriteMapHeader(pairs);
        for (int i = 0; i < pairs; i++)
        {
            if (rng.Next(20) == 0) w.Write(7);                    // a key that names nothing
            else w.Write(Keys[rng.Next(Keys.Length)]);            // one key may come twice: the last is the one
            Value(ref w, rng, depth: 0);
        }
    });

    private static void Value(ref MessagePackWriter w, Random rng, int depth)
    {
        switch (rng.Next(depth < 2 ? 15 : 12))
        {
            case 0: w.WriteNil(); break;
            case 1: w.Write(rng.Next(2) == 0); break;
            case 2: w.Write(rng.Next(-5, 600)); break;
            case 3: w.Write(new[] { long.MinValue, long.MaxValue, (1L << 53) + 1, 0, -1 }[rng.Next(5)]); break;
            case 4: w.Write(new[] { ulong.MaxValue, 1UL << 63, 200UL }[rng.Next(3)]); break;
            case 5: w.Write(new[] { 0.5, -0.0, 3.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity, 1e300, 9007199254740993.0 }[rng.Next(8)]); break;
            case 6: w.Write(new[] { 0.1f, 2f, float.NaN, float.PositiveInfinity }[rng.Next(4)]); break;
            case 7: w.Write(new[] { "", "x", "GET /orders", "12", " 12.50 ", "NaN", "Infinity", "true", "тест", "\U0001F600", "a\0b" }[rng.Next(11)]); break;
            case 8: w.Write(new string('я', rng.Next(100, 390))); break;
            case 9: w.WriteStringHeader(3); w.WriteRaw([(byte)'a', 0xC3, (byte)'b']); break;       // a sequence cut short
            case 10: w.Write(new byte[] { 1, 2 }); break;
            case 11: w.WriteExtensionFormat(new ExtensionResult(5, new ReadOnlySequence<byte>([1, 2, 3]))); break;   // read as nothing
            case 12:
                int items = rng.Next(3);
                w.WriteArrayHeader(items);
                for (int i = 0; i < items; i++) Value(ref w, rng, depth + 1);
                break;
            default:
                int pairs = rng.Next(3);
                w.WriteMapHeader(pairs);
                for (int i = 0; i < pairs; i++) { w.Write(Keys[rng.Next(Keys.Length)]); Value(ref w, rng, depth + 1); }
                break;
        }
    }

    /// <summary>For a failure's message: text that is no UTF-8 does not stand in the way of it.</summary>
    internal static byte[] Readable(byte[] map)
    {
        byte[] copy = [.. map];
        for (int i = 0; i + 2 < copy.Length; i++)
            if (copy[i] == (byte)'a' && copy[i + 1] == 0xC3 && copy[i + 2] == (byte)'b') copy[i + 1] = (byte)'?';
        return copy;
    }
}
