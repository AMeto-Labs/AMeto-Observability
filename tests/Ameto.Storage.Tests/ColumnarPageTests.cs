using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Ameto.Columnar;
using Ameto.Core;
using Ameto.Storage.Columnar;
using MessagePack;

namespace Ameto.Storage.Tests;

/// <summary>
/// A page stores an event's properties by their meaning and writes the bytes again on the way out.
/// Everything downstream (the filter, the index, the JSON writer) reads those bytes, so the one
/// thing a page may never do is hand back an event that differs from the one it was given, by a
/// byte, in any field. These tests give it every spelling MessagePack has, and data it cannot
/// pull apart at all, and compare what comes back with what went in.
/// </summary>
public sealed class ColumnarPageTests
{
    private sealed record Ev(
        ulong Id, long Ts, LogLevel Level, ulong TraceHi, ulong TraceLo, ulong Span,
        string Template, string? Service, byte[] Props, byte[] Exception);

    private static readonly long Day = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static byte[] Pack(Action<MessagePackWriterBox> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var box    = new MessagePackWriterBox(buffer);
        write(box);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>MessagePackWriter is a ref struct; this lets a lambda hold one call at a time.</summary>
    private sealed class MessagePackWriterBox(ArrayBufferWriter<byte> buffer)
    {
        public void Map(int count)        { var w = new MessagePackWriter(buffer); w.WriteMapHeader(count);   w.Flush(); }
        public void Array(int count)      { var w = new MessagePackWriter(buffer); w.WriteArrayHeader(count); w.Flush(); }
        public void Str(string? s)        { var w = new MessagePackWriter(buffer); w.Write(s);                w.Flush(); }
        public void Int(long v)           { var w = new MessagePackWriter(buffer); w.Write(v);                w.Flush(); }
        public void UInt(ulong v)         { var w = new MessagePackWriter(buffer); w.Write(v);                w.Flush(); }
        public void Double(double v)      { var w = new MessagePackWriter(buffer); w.Write(v);                w.Flush(); }
        public void Float(float v)        { var w = new MessagePackWriter(buffer); w.Write(v);                w.Flush(); }
        public void Bool(bool v)          { var w = new MessagePackWriter(buffer); w.Write(v);                w.Flush(); }
        public void Nil()                 { var w = new MessagePackWriter(buffer); w.WriteNil();              w.Flush(); }
        public void Bin(byte[] v)         { var w = new MessagePackWriter(buffer); w.Write(v);                w.Flush(); }
        public void Raw(params byte[] v)  { buffer.Write(v); }
    }

    private static Ev Event(int i, byte[] props, string template = "Request {Path} took {Elapsed} ms",
                            string? service = "Wallet.API", byte[]? exception = null, LogLevel level = LogLevel.Information,
                            ulong traceHi = 0, ulong traceLo = 0, ulong span = 0) =>
        new((ulong)(1_000_000 + i), Day + i * 10_000L, level, traceHi, traceLo, span, template, service, props, exception ?? []);

    private static byte[] WritePage(PageBuilder builder, IReadOnlyList<Ev> events)
    {
        foreach (var e in events)
            builder.Add(new SegmentEventRef(e.Id, e.Ts, e.Level, e.TraceHi, e.TraceLo, e.Span,
                                            e.Template, e.Service, e.Props, e.Exception));
        using var output = new PooledBytes();
        int length = builder.WriteTo(output);
        Assert.Equal(output.Length, length);
        return output.Written.ToArray();
    }

    private static void AssertRow(PageReader reader, PooledBytes scratch, IReadOnlyList<Ev> events, int row)
    {
        var e = events[row];
        Assert.Equal(e.Ts, reader.Timestamps[row]);
        Assert.Equal(e.Id, unchecked((ulong)reader.Ids[row]));
        Assert.Equal((int)e.Level, reader.Levels[row]);
        Assert.Equal(e.Template, Encoding.UTF8.GetString(reader.Template(row)));
        Assert.Equal(e.Service ?? "", Encoding.UTF8.GetString(reader.Service(row)));

        bool hasTrace = reader.TryGetTraceId(row, out ulong hi, out ulong lo);
        Assert.Equal((e.TraceHi | e.TraceLo) != 0, hasTrace);
        Assert.Equal(e.TraceHi, hi);
        Assert.Equal(e.TraceLo, lo);
        Assert.Equal(e.Span, reader.SpanId(row));

        Assert.True(e.Exception.AsSpan().SequenceEqual(reader.ExceptionPayload(row)), $"row {row}: the exception differs");

        scratch.Clear();
        reader.WriteProperties(row, scratch);
        if (!e.Props.AsSpan().SequenceEqual(scratch.Written))
            Assert.Fail($"row {row}: properties differ\n  stored {Convert.ToHexString(e.Props)}\n  read   {Convert.ToHexString(scratch.Written)}");
    }

    private static void AssertPage(byte[] page, IReadOnlyList<Ev> events)
    {
        using var reader  = new PageReader();
        using var scratch = new PooledBytes();
        reader.Open(page);
        Assert.Equal(events.Count, reader.RowCount);
        Assert.Equal(page.Length, reader.PageLength);
        Assert.Equal(events.Min(e => e.Ts), reader.MinTimestamp);
        Assert.Equal(events.Max(e => e.Ts), reader.MaxTimestamp);

        for (int row = 0; row < events.Count; row++) AssertRow(reader, scratch, events, row);

        // The same rows backwards and in a scattered order: a value's place in its column is found
        // from the rows before it, however the caller walks the page.
        for (int row = events.Count - 1; row >= 0; row--) AssertRow(reader, scratch, events, row);
        var rng = new Random(7);
        for (int i = 0; i < Math.Min(events.Count, 500); i++) AssertRow(reader, scratch, events, rng.Next(events.Count));
    }

    private static void RoundTrip(IReadOnlyList<Ev> events, int maxRows = PageBuilder.DefaultMaxRows)
    {
        using var builder = new PageBuilder(maxRows);
        AssertPage(WritePage(builder, events), events);
    }

    // ── Every kind of value ──────────────────────────────────────────────────

    public static TheoryData<long> IntegerEdges() =>
    [
        0, 1, 127, 128, 255, 256, 65_535, 65_536, uint.MaxValue, (long)uint.MaxValue + 1, long.MaxValue,
        -1, -32, -33, -128, -129, -32_768, -32_769, int.MinValue, (long)int.MinValue - 1, long.MinValue,
    ];

    [Theory]
    [MemberData(nameof(IntegerEdges))]
    public void An_integer_at_every_width_boundary_comes_back(long value)
    {
        var events = new List<Ev>();
        for (int i = 0; i < 40; i++)
            events.Add(Event(i, Pack(w => { w.Map(2); w.Str("N"); w.Int(i % 3 == 0 ? value : i); w.Str("K"); w.Int(value); })));
        RoundTrip(events);
    }

    [Fact]
    public void Doubles_come_back_with_their_bits()
    {
        double[] values =
        [
            0.0, -0.0, 0.1, 12.34, 99.95, 1234.5678, -7.25, 1e300, -1e-300, double.Epsilon, double.MaxValue, double.MinValue,
            double.NaN, double.PositiveInfinity, double.NegativeInfinity, Math.PI, 1.0 / 3, 9007199254740993.0, 123456789.123456789,
            BitConverter.Int64BitsToDouble(unchecked((long)0x7FF8_0000_0000_1234)),   // a NaN with a payload
        ];

        // One column where every value is a short decimal, and one that mixes in the rest.
        var decimals = new List<Ev>();
        for (int i = 0; i < 300; i++)
            decimals.Add(Event(i, Pack(w => { w.Map(1); w.Str("Elapsed"); w.Double(Math.Round(i * 0.37 + 1.5, 2)); })));
        RoundTrip(decimals);

        var mixed = new List<Ev>();
        for (int i = 0; i < 300; i++)
            mixed.Add(Event(i, Pack(w => { w.Map(2); w.Str("Elapsed"); w.Double(values[i % values.Length]); w.Str("Other"); w.Double(i / 8.0); })));
        RoundTrip(mixed);

        foreach (double v in values)
            RoundTrip([Event(0, Pack(w => { w.Map(1); w.Str("V"); w.Double(v); }))]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(65_535)]
    [InlineData(65_536)]
    public void A_string_at_every_length_boundary_comes_back(int length)
    {
        var events = new List<Ev>();
        for (int i = 0; i < 12; i++)
        {
            string text = new string((char)('a' + i % 5), length);
            events.Add(Event(i, Pack(w => { w.Map(2); w.Str("Text"); w.Str(text); w.Str(text.Length > 40 ? "K" : "K" + text); w.Int(i); })));
        }
        RoundTrip(events);
    }

    [Fact]
    public void Every_kind_of_value_comes_back()
    {
        var events = new List<Ev>();
        for (int i = 0; i < 200; i++)
        {
            int n = i;
            events.Add(Event(i, Pack(w =>
            {
                w.Map(12);
                w.Str("Nil");    w.Nil();
                w.Str("Flag");   w.Bool(n % 3 == 0);
                w.Str("Count");  w.Int(n * 37);
                w.Str("Ratio");  w.Double(n / 4.0);
                w.Str("Single"); w.Float(n * 0.5f);
                w.Str("Big");    w.UInt(ulong.MaxValue - (ulong)n);
                w.Str("Name");   w.Str("user-" + n % 7);
                w.Str("Bytes");  w.Bin([1, 2, (byte)n]);
                w.Str("List");   w.Array(3); w.Int(n); w.Str("x"); w.Nil();
                w.Str("Order");  w.Map(3); w.Str("Id"); w.Int(n); w.Str("Total"); w.Double(n * 1.25);
                                           w.Str("Customer"); w.Map(2); w.Str("Name"); w.Str("c" + n % 3); w.Str("Vip"); w.Bool(n % 2 == 0);
                w.Str("Empty");  w.Map(0);
                w.Str("Ext");    w.Raw(0xd4, 0x05, (byte)n);          // fixext 1
            }),
            template: n % 2 == 0 ? "Order {Order} created" : "Order {Order} failed",
            service: n % 5 == 0 ? null : "svc-" + n % 3,
            exception: n % 9 == 0 ? Pack(w => { w.Map(2); w.Str("type"); w.Str("System.TimeoutException"); w.Str("message"); w.Str("timed out " + n % 2); }) : null,
            level: (LogLevel)(n % 6),
            traceHi: n % 4 == 0 ? (ulong)n + 1 : 0, traceLo: n % 4 == 0 ? 0x1122334455667788UL : 0,
            span: n % 3 == 0 ? 0xAABBCCDD00000000UL + (ulong)n : 0));
        }
        RoundTrip(events);
    }

    [Fact]
    public void A_map_nested_deeper_than_the_page_pulls_apart_comes_back()
    {
        var events = new List<Ev>();
        for (int i = 0; i < 50; i++)
        {
            int n = i;
            events.Add(Event(i, Pack(w =>
            {
                w.Map(1);
                for (int depth = 0; depth < 10; depth++) { w.Str("L" + depth); w.Map(2); w.Str("v"); w.Int(n + depth); }
                w.Str("leaf"); w.Str("end");
            })));
        }
        RoundTrip(events);
    }

    [Fact]
    public void A_key_named_twice_in_one_map_comes_back_twice()
    {
        var events = new List<Ev>();
        for (int i = 0; i < 60; i++)
        {
            int n = i;
            events.Add(Event(i, Pack(w =>
            {
                w.Map(4);
                w.Str("Tag"); w.Str("a" + n);
                w.Str("Tag"); w.Str("b" + n);
                w.Str("N");   w.Int(n);
                w.Str("Tag"); w.Str("c" + n % 2);
            })));
        }
        RoundTrip(events);
    }

    [Fact]
    public void No_properties_and_an_empty_map_are_not_the_same_event()
    {
        var events = new List<Ev>
        {
            Event(0, []),
            Event(1, [0x80]),
            Event(2, []),
            Event(3, Pack(w => { w.Map(1); w.Str("A"); w.Int(1); })),
            Event(4, [0x80]),
        };
        RoundTrip(events);

        using var builder = new PageBuilder();
        var page = WritePage(builder, events);
        using var reader = new PageReader();
        reader.Open(page);
        Assert.Equal(PageFormat.ShapeNone, reader.ShapeOf(0));
        Assert.True(reader.ShapeOf(1) >= PageFormat.FirstTableShape);
        Assert.Equal(reader.ShapeOf(1), reader.ShapeOf(4));
    }

    // ── Spellings a page does not rebuild, and bytes that are not a map ──────

    [Fact]
    public void A_value_spelled_the_long_way_comes_back_spelled_the_long_way()
    {
        byte[][] values =
        [
            [0xd0, 0x05],                                     // 5 as int8
            [0xcc, 0x05],                                     // 5 as uint8
            [0xd2, 0x00, 0x00, 0x00, 0x05],                   // 5 as int32
            [0xd3, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff],   // -1 as int64
            [0xcf, 0, 0, 0, 0, 0, 0, 0, 1],                   // 1 as uint64
            [0xd9, 0x03, (byte)'a', (byte)'b', (byte)'c'],    // "abc" as str8
            [0xda, 0x00, 0x01, (byte)'z'],                    // "z" as str16
            [0xca, 0x3f, 0x80, 0x00, 0x00],                   // 1.0 as float32
            [0xde, 0x00, 0x01, 0xa1, (byte)'k', 0x01],        // a map of one entry as map16
            [0xdc, 0x00, 0x02, 0x01, 0x02],                   // an array as array16
            [0xc4, 0x00],                                     // empty bin
        ];

        var events = new List<Ev>();
        int i = 0;
        foreach (byte[] value in values)
            for (int repeat = 0; repeat < 3; repeat++)
                events.Add(Event(i++, [0x82, 0xa1, (byte)'V', .. value, 0xa1, (byte)'N', (byte)(i % 100)]));
        RoundTrip(events);

        // Nothing here needed a row kept whole: only the one value is stored as its bytes.
        using var builder = new PageBuilder();
        WritePage(builder, events);
        Assert.Equal(0, builder.RawRows);
        Assert.Equal(events.Count, builder.RawValues);
    }

    [Fact]
    public void Bytes_a_page_cannot_pull_apart_come_back_whole()
    {
        byte[][] oddities =
        [
            [0xde, 0x00, 0x01, 0xa1, (byte)'k', 0x01],                    // the event's own map as map16 of one
            [0x81, 0xd9, 0x01, (byte)'k', 0x01],                          // a key spelled as str8
            [0x81, 0x01, 0x02],                                           // a key that is a number
            [0x81, 0xa1, (byte)'k', 0x01, 0xff],                          // a byte after the map
            [0x82, 0xa1, (byte)'k', 0x01],                                // a map that ends early
            [0x81, 0xa1, (byte)'k', 0xd9, 0x09, (byte)'x'],               // a value that ends early
            [0x81, 0xa1, (byte)'k', 0xc1],                                // the byte MessagePack never assigned
            [0x05],                                                       // not a map: a number
            [0xa3, (byte)'a', (byte)'b', (byte)'c'],                      // not a map: a string
            [0x00, 0x00, 0x00],                                           // three zero bytes
            [0xdf, 0xff, 0xff, 0xff, 0xff],                               // a map of four billion entries and no bytes
            [0x81, 0xa1, (byte)'k', 0xdd, 0xff, 0xff, 0xff, 0xff],        // an array of four billion values and no bytes
        ];

        var events = new List<Ev>();
        int i = 0;
        foreach (byte[] odd in oddities)
        {
            events.Add(Event(i++, odd));
            events.Add(Event(i++, Pack(w => { w.Map(1); w.Str("Fine"); w.Int(i); })));
        }
        RoundTrip(events);

        using var builder = new PageBuilder();
        WritePage(builder, events);
        Assert.Equal(oddities.Length, builder.RawRows);
    }

    [Fact]
    public void An_array_nested_a_million_deep_costs_no_stack()
    {
        var deep = new byte[1_000_000 + 3 + 1];
        deep[0] = 0x81; deep[1] = 0xa1; deep[2] = (byte)'k';
        deep.AsSpan(3, 1_000_000).Fill(0x91);        // [[[[ … ]]]]
        deep[^1] = 0x01;
        RoundTrip([Event(0, deep), Event(1, deep)]);
    }

    // ── Tables that fill up ──────────────────────────────────────────────────

    [Fact]
    public void Events_that_name_their_keys_after_ids_come_back()
    {
        // More distinct keys than a page's key table holds: the events past that are kept whole.
        var events = new List<Ev>();
        for (int i = 0; i < PropertyColumnsBuilder.MaxKeys + 500; i++)
        {
            int n = i;
            events.Add(Event(i, Pack(w => { w.Map(2); w.Str("key-" + n); w.Int(n); w.Str("Common"); w.Str("v" + n % 4); })));
        }
        RoundTrip(events);

        using var builder = new PageBuilder();
        WritePage(builder, events);
        Assert.True(builder.RawRows > 0);
        Assert.True(builder.RawRows < events.Count);
    }

    [Fact]
    public void More_shapes_than_a_page_keeps_come_back()
    {
        // 13 optional keys in every combination: 8,192 shapes over 13 columns.
        var events = new List<Ev>();
        for (int i = 0; i < 6000; i++)
        {
            int bits = i, count = System.Numerics.BitOperations.PopCount((uint)bits & 0x1fff);
            events.Add(Event(i, Pack(w =>
            {
                w.Map(count);
                for (int b = 0; b < 13; b++)
                    if ((bits >> b & 1) != 0) { w.Str("opt" + b); w.Int(bits + b); }
            })));
        }
        RoundTrip(events);
    }

    [Fact]
    public void A_column_of_ids_and_a_column_of_a_few_values_both_come_back()
    {
        var events = new List<Ev>();
        var rng = new Random(11);
        for (int i = 0; i < 9000; i++)
        {
            int n = i;
            string id = Convert.ToHexString(BitConverter.GetBytes(rng.NextInt64())).ToLowerInvariant();
            events.Add(Event(i, Pack(w =>
            {
                w.Map(4);
                w.Str("RequestId"); w.Str("req-" + id);
                w.Str("Method");    w.Str(n % 3 == 0 ? "GET" : "POST");
                w.Str("Host");      w.Str("host-" + n % 5000);      // more distinct values than a dictionary holds
                w.Str("Status");    w.Int(n % 50 == 0 ? 500 : 200);
            }), template: "T" + n % 9000));                          // every template its own
        }
        RoundTrip(events, maxRows: 9000);
    }

    // ── One builder, many pages ──────────────────────────────────────────────

    [Fact]
    public void A_builder_and_a_reader_carry_nothing_from_one_page_to_the_next()
    {
        using var builder = new PageBuilder();
        using var reader  = new PageReader();
        using var scratch = new PooledBytes();

        var first  = Enumerable.Range(0, 300).Select(i => Event(i, Pack(w => { w.Map(2); w.Str("A"); w.Int(i); w.Str("B"); w.Str("b" + i % 3); }),
                                                                 traceHi: 1, traceLo: (ulong)i + 1)).ToList();
        var second = Enumerable.Range(0, 200).Select(i => Event(i, Pack(w => { w.Map(1); w.Str("C"); w.Double(i / 10.0); }),
                                                                 template: "Other {C}", service: null)).ToList();
        var third  = Enumerable.Range(0, 100).Select(i => Event(i, [])).ToList();

        byte[] a = WritePage(builder, first), b = WritePage(builder, second), c = WritePage(builder, third);

        // The pages one after another, as they lie in a file: a page ends where its header says.
        byte[] file = [.. a, .. b, .. c];
        int at = 0;
        foreach (var events in new[] { first, second, third })
        {
            reader.Open(file.AsMemory(at));
            Assert.Equal(events.Count, reader.RowCount);
            for (int row = 0; row < events.Count; row++) AssertRow(reader, scratch, events, row);
            at += reader.PageLength;
        }
        Assert.Equal(file.Length, at);
    }

    // ── Random maps in random spellings ──────────────────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Random_maps_in_random_spellings_come_back(int seed)
    {
        var rng    = new Random(seed);
        var events = new List<Ev>();
        string[] keys = ["Path", "Elapsed", "Status", "User", "Order", "Id", "Total", "Tags", "x", "y", ""];

        for (int i = 0; i < 3000; i++)
        {
            var o = new List<byte>();
            int entries = rng.Next(0, 9);
            WriteMapHeader(rng, o, entries);
            for (int e = 0; e < entries; e++)
            {
                WriteString(rng, o, rng.Next(20) == 0 ? "k" + rng.Next(200) : keys[rng.Next(keys.Length)]);
                WriteValue(rng, o, depth: 0);
            }
            if (rng.Next(200) == 0) o.Add((byte)rng.Next(256));          // now and then, a byte too many
            byte[] props = o.ToArray();
            if (rng.Next(300) == 0 && props.Length > 1) props = props[..^1];   // or one too few

            events.Add(Event(i, props,
                template: "T" + rng.Next(6), service: rng.Next(4) == 0 ? null : "s" + rng.Next(3),
                exception: rng.Next(10) == 0 ? [0x81, 0xa1, (byte)'t', (byte)rng.Next(100)] : null,
                level: (LogLevel)rng.Next(6),
                traceHi: rng.Next(3) == 0 ? (ulong)rng.NextInt64() : 0, traceLo: 0,
                span: rng.Next(3) == 0 ? (ulong)rng.NextInt64() | 1 : 0));
        }
        RoundTrip(events);
    }

    private static void WriteMapHeader(Random rng, List<byte> o, int count)
    {
        if (count <= 15 && rng.Next(10) != 0) o.Add((byte)(0x80 | count));
        else if (rng.Next(4) != 0) { o.Add(0xde); o.Add((byte)(count >> 8)); o.Add((byte)count); }
        else { o.Add(0xdf); o.Add(0); o.Add(0); o.Add((byte)(count >> 8)); o.Add((byte)count); }
    }

    private static void WriteString(Random rng, List<byte> o, string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        int form = rng.Next(12);
        if (utf8.Length <= 31 && form < 9) o.Add((byte)(0xa0 | utf8.Length));
        else if (utf8.Length <= 255 && form < 10) { o.Add(0xd9); o.Add((byte)utf8.Length); }
        else if (form < 11) { o.Add(0xda); o.Add((byte)(utf8.Length >> 8)); o.Add((byte)utf8.Length); }
        else { o.Add(0xdb); o.Add(0); o.Add(0); o.Add((byte)(utf8.Length >> 8)); o.Add((byte)utf8.Length); }
        o.AddRange(utf8);
    }

    private static void WriteInt(Random rng, List<byte> o)
    {
        long value = rng.Next(6) switch
        {
            0 => rng.Next(-40, 140),
            1 => rng.Next(-70_000, 70_000),
            2 => rng.NextInt64(),
            3 => -rng.NextInt64(),
            4 => 200,
            _ => rng.Next(0, 300),
        };

        Span<byte> wide = stackalloc byte[8];
        switch (rng.Next(12))
        {
            case 0 when value is >= sbyte.MinValue and <= sbyte.MaxValue:
                o.Add(0xd0); o.Add((byte)value); return;
            case 1 when value is >= short.MinValue and <= short.MaxValue:
                o.Add(0xd1); BinaryPrimitives.WriteInt16BigEndian(wide, (short)value); o.AddRange(wide[..2]); return;
            case 2 when value is >= int.MinValue and <= int.MaxValue:
                o.Add(0xd2); BinaryPrimitives.WriteInt32BigEndian(wide, (int)value); o.AddRange(wide[..4]); return;
            case 3:
                o.Add(0xd3); BinaryPrimitives.WriteInt64BigEndian(wide, value); o.AddRange(wide); return;
            case 4 when value is >= 0 and <= byte.MaxValue:
                o.Add(0xcc); o.Add((byte)value); return;
            case 5 when value is >= 0 and <= ushort.MaxValue:
                o.Add(0xcd); BinaryPrimitives.WriteUInt16BigEndian(wide, (ushort)value); o.AddRange(wide[..2]); return;
            case 6 when value is >= 0 and <= uint.MaxValue:
                o.Add(0xce); BinaryPrimitives.WriteUInt32BigEndian(wide, (uint)value); o.AddRange(wide[..4]); return;
            case 7 when value >= 0:
                o.Add(0xcf); BinaryPrimitives.WriteUInt64BigEndian(wide, (ulong)value); o.AddRange(wide); return;
        }

        // The shortest spelling, by the library the server's senders use.
        var buffer = new ArrayBufferWriter<byte>();
        var w = new MessagePackWriter(buffer);
        w.Write(value);
        w.Flush();
        o.AddRange(buffer.WrittenSpan);
    }

    private static void WriteValue(Random rng, List<byte> o, int depth)
    {
        Span<byte> wide = stackalloc byte[8];
        switch (rng.Next(depth >= 6 ? 9 : 13))
        {
            case 0: o.Add(0xc0); break;
            case 1: o.Add((byte)(rng.Next(2) == 0 ? 0xc2 : 0xc3)); break;
            case 2: case 3: WriteInt(rng, o); break;
            case 4:
            {
                double v = rng.Next(5) switch
                {
                    0 => Math.Round(rng.NextDouble() * 500, 2),
                    1 => rng.NextDouble(),
                    2 => rng.Next(-5, 5),
                    3 => BitConverter.Int64BitsToDouble(rng.NextInt64()),
                    _ => -0.0,
                };
                o.Add(0xcb); BinaryPrimitives.WriteDoubleBigEndian(wide, v); o.AddRange(wide);
                break;
            }
            case 5:
                o.Add(0xca); BinaryPrimitives.WriteSingleBigEndian(wide, (float)rng.NextDouble()); o.AddRange(wide[..4]);
                break;
            case 6: case 7:
                WriteString(rng, o, rng.Next(4) switch
                {
                    0 => "v" + rng.Next(5),
                    1 => Guid.NewGuid().ToString("N"),
                    2 => new string('q', rng.Next(0, 400)),
                    _ => "",
                });
                break;
            case 8:
            {
                int n = rng.Next(0, 5);
                o.Add(0xc4); o.Add((byte)n);
                for (int i = 0; i < n; i++) o.Add((byte)rng.Next(256));
                break;
            }
            case 9:
            {
                int n = rng.Next(0, 4);
                if (rng.Next(5) != 0) o.Add((byte)(0x90 | n)); else { o.Add(0xdc); o.Add(0); o.Add((byte)n); }
                for (int i = 0; i < n; i++) WriteValue(rng, o, depth + 1);
                break;
            }
            case 10: case 11:
            {
                int n = rng.Next(0, 4);
                WriteMapHeader(rng, o, n);
                for (int i = 0; i < n; i++)
                {
                    if (rng.Next(25) == 0) o.Add((byte)rng.Next(0, 100));      // a key that is a number
                    else WriteString(rng, o, "n" + rng.Next(4));
                    WriteValue(rng, o, depth + 1);
                }
                break;
            }
            default:
                o.Add(0xd5); o.Add(0x07); o.Add(1); o.Add(2);                  // fixext 2
                break;
        }
    }

    // ── A property read as a column ──────────────────────────────────────────
    //
    // A filter reads what a property holds off the page for all its rows at once and rules rows
    // out before they are built (PageRowFilter). What the page says of a row must then be what a
    // reader of the bytes the row comes back as finds there: a value it reports is the value the
    // name has, and a row it reports as not having the name does not have it. Other promises
    // nothing, so the first test below also says which rows may NOT be Other.

    private static (PageValueKind[] Kinds, long[] Values) ReadValues(IReadOnlyList<Ev> events, string key, int maxRows = PageBuilder.DefaultMaxRows)
    {
        using var builder = new PageBuilder(maxRows);
        byte[] page = WritePage(builder, events);

        using var reader  = new PageReader();
        using var scratch = new PooledBytes();
        reader.Open(page);
        var kinds  = new PageValueKind[events.Count];
        var values = new long[events.Count];
        reader.ReadValues(Encoding.UTF8.GetBytes(key), kinds, values, out int textColumn);

        for (int row = 0; row < events.Count; row++)
        {
            // What the name holds for a reader of the event's own bytes: the last of the entries
            // that have it, decoded as the filter's evaluator decodes it.
            byte[] props   = events[row].Props;
            object? held   = null;
            bool   present = props.Length > 0 && Ameto.Core.Serialization.LogEventSerializer.TryReadProperty(props, key, out held);

            string where = $"row {row}, '{key}', {Convert.ToHexString(props)}";
            switch (kinds[row])
            {
                case PageValueKind.Absent:
                    Assert.False(present, $"{where}: the page says the name is not there, and it is");
                    break;
                case PageValueKind.Nil:
                    Assert.True(present && held is null, $"{where}: the page says nil");
                    break;
                case PageValueKind.False:
                case PageValueKind.True:
                    Assert.True(present && held is bool b && b == (kinds[row] == PageValueKind.True), $"{where}: the page says {kinds[row]}");
                    break;
                case PageValueKind.Integer:
                    Assert.True(present && held is long l && l == values[row], $"{where}: the page says the integer {values[row]}");
                    break;
                case PageValueKind.Double:
                    Assert.True(present && held is double d && BitConverter.DoubleToInt64Bits(d) == values[row],
                                $"{where}: the page says the double {BitConverter.Int64BitsToDouble(values[row]):R}");
                    break;
                case PageValueKind.Text:
                {
                    Assert.True(textColumn >= 0, $"{where}: a text and no column of text");
                    Assert.InRange(values[row], 0, reader.TextSlots(textColumn) - 1);
                    string text = Encoding.UTF8.GetString(reader.Text(textColumn, (int)values[row]));
                    Assert.True(present && held is string s && s == text, $"{where}: the page says the text '{text}'");
                    break;
                }
                default:
                    Assert.Equal(PageValueKind.Other, kinds[row]);
                    break;
            }
        }

        // Reading a column moves nothing a row is built from: every row still comes back as it was.
        for (int row = events.Count - 1; row >= 0; row--) AssertRow(reader, scratch, events, row);
        reader.ReadValues(Encoding.UTF8.GetBytes(key), kinds, values, out _);
        for (int row = 0; row < events.Count; row++) AssertRow(reader, scratch, events, row);
        return (kinds, values);
    }

    [Fact]
    public void A_propertys_values_are_read_off_its_columns_for_every_row()
    {
        // One row of each thing a property can be, sixty times over, so that every kind sits at
        // every place in its column.
        var events = new List<Ev>();
        var expect = new List<(PageValueKind Kind, long Value)>();
        void Row(byte[] props, PageValueKind kind, long value = 0)
        {
            events.Add(Event(events.Count, props));
            expect.Add((kind, value));
        }

        for (int i = 0; i < 60; i++)
        {
            int n = i;
            Row(Pack(w => { w.Map(2); w.Str("Path"); w.Str("/a"); w.Str("Elapsed"); w.Int(n * 7 - 100); }), PageValueKind.Integer, n * 7 - 100);
            Row(Pack(w => { w.Map(2); w.Str("Elapsed"); w.Double(n + 0.25); w.Str("Path"); w.Str("/b"); }),
                PageValueKind.Double, BitConverter.DoubleToInt64Bits(n + 0.25));
            Row(Pack(w => { w.Map(1); w.Str("Path"); w.Str("/c"); }), PageValueKind.Absent);
            Row([], PageValueKind.Absent);
            Row(Pack(w => w.Map(0)), PageValueKind.Absent);
            // The name one level down is another property.
            Row(Pack(w => { w.Map(1); w.Str("Order"); w.Map(1); w.Str("Elapsed"); w.Int(n); }), PageValueKind.Absent);
            Row(Pack(w => { w.Map(1); w.Str("Elapsed"); w.Str("ms" + n % 7); }), PageValueKind.Text);
            Row(Pack(w => { w.Map(1); w.Str("Elapsed"); w.Bool(n % 2 == 0); }), n % 2 == 0 ? PageValueKind.True : PageValueKind.False);
            Row(Pack(w => { w.Map(1); w.Str("Elapsed"); w.Nil(); }), PageValueKind.Nil);
            Row(Pack(w => { w.Map(1); w.Str("Elapsed"); w.Array(2); w.Int(n); w.Int(5000); }), PageValueKind.Other);
            Row(Pack(w => { w.Map(1); w.Str("Elapsed"); w.Map(1); w.Str("ms"); w.Int(n); }), PageValueKind.Other);
            Row(Pack(w => { w.Map(1); w.Str("Elapsed"); w.Float(n + 0.5f); }), PageValueKind.Other);
            Row(Pack(w => { w.Map(1); w.Str("Elapsed"); w.UInt(ulong.MaxValue - (ulong)n); }), PageValueKind.Other);
            // The name twice, as two numbers, as a number beside text and as the same text twice:
            // the last one wins for a reader of the bytes, and the page does not say which that is.
            Row(Pack(w => { w.Map(2); w.Str("Elapsed"); w.Int(n); w.Str("Elapsed"); w.Int(n + 1); }), PageValueKind.Other);
            Row(Pack(w => { w.Map(2); w.Str("Elapsed"); w.Int(n); w.Str("Elapsed"); w.Double(0.5); }), PageValueKind.Other);
            Row(Pack(w => { w.Map(2); w.Str("Elapsed"); w.Int(n); w.Str("Elapsed"); w.Str("x"); }), PageValueKind.Other);
            Row(Pack(w => { w.Map(2); w.Str("Elapsed"); w.Str("x"); w.Str("Elapsed"); w.Str("x"); }), PageValueKind.Other);
            // The integer 5 in five bytes: kept as the bytes it came in.
            Row(Pack(w => { w.Map(1); w.Str("Elapsed"); w.Raw(0xd2, 0, 0, 0, 5); }), PageValueKind.Other);
            // Properties the page keeps whole.
            Row(Pack(w => { w.Map(1); w.Int(7); w.Int(n); }), PageValueKind.Other);
        }

        var (kinds, values) = ReadValues(events, "Elapsed");
        for (int row = 0; row < events.Count; row++)
        {
            Assert.True(expect[row].Kind == kinds[row], $"row {row}: {kinds[row]} where {expect[row].Kind} belongs");
            if (kinds[row] is PageValueKind.Integer or PageValueKind.Double) Assert.Equal(expect[row].Value, values[row]);
        }

        // A name no row has: absent everywhere but in the rows the page keeps whole, the last of
        // each round above, which it cannot speak for.
        const int perRound = 19;
        Assert.Equal(60 * perRound, events.Count);
        var (none, _) = ReadValues(events, "Missing");
        for (int row = 0; row < events.Count; row++)
            Assert.True(none[row] == (row % perRound == perRound - 1 ? PageValueKind.Other : PageValueKind.Absent), $"row {row}: {none[row]}");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void What_a_column_says_of_a_property_is_what_a_reader_of_the_event_finds(int seed)
    {
        var events = EventsOfColumns(new Random(seed));
        var met    = new int[8];
        foreach (string key in ColumnKeys.Concat(["k7", "n1", "Elapse", "Elapsed2"]))
        {
            var (kinds, _) = ReadValues(events, key, maxRows: 4096);
            foreach (var kind in kinds) met[(int)kind]++;
        }
        // The premise: the columns did answer, with every kind of value and not for a handful of rows.
        Assert.True(met[(int)PageValueKind.Integer] + met[(int)PageValueKind.Double] > 1500,
                    $"only {met[(int)PageValueKind.Integer]} integers and {met[(int)PageValueKind.Double]} doubles were read");
        foreach (var kind in Enum.GetValues<PageValueKind>())
            Assert.True(met[(int)kind] > 0, $"no row was reported as {kind}");
    }

    private static readonly string[] ColumnKeys = ["Path", "Elapsed", "Status", "User", "Order", "Id", "Total", "Tags", "x", "y", ""];

    private static List<Ev> EventsOfColumns(Random rng)
    {
        var events = new List<Ev>();
        for (int i = 0; i < 3000; i++)
        {
            var o = new List<byte>();
            int entries = rng.Next(0, 9);
            WriteMapHeader(rng, o, entries);
            for (int e = 0; e < entries; e++)
            {
                // A key spelled the long way makes the page keep the whole event as its bytes, which
                // it then says nothing about. One key in ten is, so that most rows are pulled apart;
                // and half the values are numbers in their shortest spelling, so that the columns
                // asked about hold numbers.
                string name = rng.Next(20) == 0 ? "k" + rng.Next(200) : ColumnKeys[rng.Next(ColumnKeys.Length)];
                if (rng.Next(10) == 0) WriteString(rng, o, name);
                else
                {
                    byte[] utf8 = Encoding.UTF8.GetBytes(name);
                    o.Add((byte)(0xa0 | utf8.Length));
                    o.AddRange(utf8);
                }
                if (rng.Next(2) == 0) WriteValue(rng, o, depth: 0);
                else if (rng.Next(2) == 0)
                {
                    var buffer = new ArrayBufferWriter<byte>();
                    var w = new MessagePackWriter(buffer);
                    w.Write(rng.Next(4) == 0 ? rng.NextInt64() - rng.NextInt64() : rng.Next(-300, 70_000));
                    w.Flush();
                    o.AddRange(buffer.WrittenSpan);
                }
                else
                {
                    Span<byte> wide = stackalloc byte[8];
                    BinaryPrimitives.WriteDoubleBigEndian(wide, rng.Next(3) == 0 ? double.NaN : Math.Round(rng.NextDouble() * 5000, 1));
                    o.Add(0xcb);
                    o.AddRange(wide);
                }
            }
            if (rng.Next(200) == 0) o.Add((byte)rng.Next(256));
            byte[] props = o.ToArray();
            if (rng.Next(300) == 0 && props.Length > 1) props = props[..^1];
            events.Add(Event(i, props, template: "T" + rng.Next(6)));
        }
        return events;
    }

    /// <summary>
    /// Of a row by itself a page gives the pairs that are under some names. They are the bytes the row has them in, every one of a
    /// name that is there twice, in their places, whatever lies between them and whatever was read before.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void The_pairs_of_a_row_under_some_names_are_those_of_its_own_bytes(int seed)
    {
        var rng    = new Random(seed);
        var events = EventsOfColumns(rng);
        using var builder = new PageBuilder(4096);
        using var reader  = new PageReader();
        using PooledBytes pairs = new(), scratch = new();
        reader.Open(WritePage(builder, events));
        var kept = new ulong[(events.Count + 63) / 64];
        reader.MarkRowsKeptWhole(kept);

        int whole = 0, none = 0, some = 0, twice = 0;
        for (int i = 0; i < 9000; i++)
        {
            int row = rng.Next(events.Count);
            string[] names = [.. ColumnKeys.Concat(["k7", "n1", "nowhere"]).OrderBy(_ => rng.Next()).Take(rng.Next(6))];
            if (rng.Next(3) == 0) AssertRow(reader, scratch, events, rng.Next(events.Count));

            pairs.Clear();
            pairs.WriteByte(0xC1);                         // what is there already stays
            int count = reader.WritePairs(row, Array.ConvertAll(names, Encoding.UTF8.GetBytes), pairs);
            bool isWhole = (kept[row >> 6] >> (row & 63) & 1) != 0;
            Assert.Equal(isWhole, count < 0);
            var expected = isWhole ? [] : PairsUnder(events[row].Props, names);
            Assert.Equal("C1" + string.Concat(expected.Select(static p => p.Bytes)), Convert.ToHexString(pairs.Written));
            if (isWhole) { whole++; continue; }
            Assert.Equal(expected.Count, count);
            if (count == 0) none++;
            else if (expected.DistinctBy(static p => p.Name).Count() == count) some++;
            else twice++;
        }
        Assert.True(whole > 100 && none > 100 && some > 1000 && twice > 100, $"{whole} rows kept whole, {none} without the names, {some} with some of them, {twice} with one twice");
    }

    /// <summary>The pairs of a map with a name out of <paramref name="names"/>, as they lie in it. It is one a page can pull apart, or empty.</summary>
    private static List<(string Name, string Bytes)> PairsUnder(ReadOnlySpan<byte> map, string[] names)
    {
        var pairs = new List<(string, string)>();
        int at = 0;
        if (map.IsEmpty) return pairs;
        Assert.True(MsgPackCanon.TryReadMapHeader(map, ref at, out int count));
        for (; count > 0; count--)
        {
            int start = at;
            Assert.True(MsgPackCanon.TryReadString(map, ref at, out int name, out int length) && MsgPackCanon.TrySkip(map, ref at));
            string text = Encoding.UTF8.GetString(map.Slice(name, length));
            if (names.Contains(text)) pairs.Add((text, Convert.ToHexString(map[start..at])));
        }
        Assert.Equal(map.Length, at);
        return pairs;
    }

    // ── Damage ───────────────────────────────────────────────────────────────

    [Fact]
    public void A_page_with_one_byte_changed_is_refused_not_misread()
    {
        var events = new List<Ev>();
        for (int i = 0; i < 400; i++)
        {
            int n = i;
            events.Add(Event(i, Pack(w =>
            {
                w.Map(5);
                w.Str("Path");    w.Str("/api/" + n % 6);
                w.Str("Elapsed"); w.Double(Math.Round(n * 0.731, 2));
                w.Str("Status");  w.Int(n % 40 == 0 ? 500 : 200);
                w.Str("Flag");    w.Bool(n % 2 == 0);
                w.Str("Id");      w.Str(Guid.NewGuid().ToString("N"));
            }),
            exception: n % 7 == 0 ? [0x81, 0xa1, (byte)'t', (byte)(n % 3)] : null,
            traceHi: n % 2 == 0 ? (ulong)n + 5 : 0, span: n % 5 == 0 ? (ulong)n + 9 : 0));
        }

        using var builder = new PageBuilder();
        byte[] page = WritePage(builder, events);
        AssertPage(page, events);

        using var reader  = new PageReader();
        using var scratch = new PooledBytes();
        int refused = 0;
        for (int at = 0; at < page.Length; at++)
        {
            byte[] damaged = (byte[])page.Clone();
            damaged[at] ^= 0x41;
            try
            {
                reader.Open(damaged);
                for (int row = 0; row < events.Count; row++) AssertRow(reader, scratch, events, row);
            }
            catch (InvalidDataException)
            {
                refused++;
                continue;
            }
            Assert.Fail($"byte {at} of {page.Length} was changed and the page was read as if it had not been");
        }
        Assert.Equal(page.Length, refused);
    }

    [Fact]
    public void A_page_cut_short_is_refused()
    {
        using var builder = new PageBuilder();
        var events = Enumerable.Range(0, 100).Select(i => Event(i, Pack(w => { w.Map(1); w.Str("A"); w.Str("value-" + i); }))).ToList();
        byte[] page = WritePage(builder, events);

        using var reader  = new PageReader();
        using var scratch = new PooledBytes();
        for (int length = 0; length < page.Length; length += 7)
        {
            Assert.Throws<InvalidDataException>(() =>
            {
                reader.Open(page.AsMemory(0, length));
                for (int row = 0; row < events.Count; row++) AssertRow(reader, scratch, events, row);
            });
        }
    }

    // ── The codecs by themselves ─────────────────────────────────────────────

    public static TheoryData<long[]> IntegerColumns() =>
    [
        [],
        [0],
        [long.MinValue],
        [long.MaxValue, long.MinValue, 0, -1, 1],                 // steps that wrap
        [5, 5, 5, 5, 5],
        [10, 20, 30, 40, 50, 60],                                 // one step: nothing to store
        [1_000_000, 1_000_003, 1_000_001, 1_000_250],
        [-3, 250, 17, 99, -128],
        [long.MaxValue - 2, long.MaxValue, long.MaxValue - 1],
        [0, 1L << 8, 1L << 16, 1L << 24, 1L << 32, 1L << 40, 1L << 48, 1L << 56],
    ];

    [Theory]
    [MemberData(nameof(IntegerColumns))]
    public void An_integer_column_comes_back(long[] values)
    {
        foreach (bool tryDelta in new[] { false, true })
        {
            using var meta    = new PooledBytes();
            using var stream  = new PooledBytes();
            using var scratch = new Pooled<long>();
            ColumnCodec.EncodeInts(values, tryDelta, scratch, meta, stream);

            var back = new long[values.Length];
            ColumnCodec.DecodeInts(meta.Written, stream.Written, back);
            Assert.Equal(values, back);
        }
    }

    [Fact]
    public void Codes_and_flags_come_back_at_every_width()
    {
        var rng = new Random(3);
        foreach (int max in new[] { 0, 1, 3, 15, 16, 255, 256, 65_535, 65_536, 5_000_000 })
        foreach (int count in new[] { 0, 1, 7, 8, 9, 63, 64, 65, 1000 })
        {
            int[] codes = Enumerable.Range(0, count).Select(i => i == 0 ? max : rng.Next(max + 1)).ToArray();
            using var meta   = new PooledBytes();
            using var stream = new PooledBytes();
            ColumnCodec.EncodeCodes(codes, meta, stream);
            var back = new int[count];
            ColumnCodec.DecodeCodes(meta.Written, stream.Written, back, limit: max + 1);
            Assert.Equal(codes, back);
            if (count > 0 && max > 0 && codes.Distinct().Count() > 1)
                Assert.Throws<InvalidDataException>(() => ColumnCodec.DecodeCodes(meta.Written, stream.Written, new int[count], limit: max));

            byte[] flags = Enumerable.Range(0, count).Select(i => (byte)(max == 0 ? 0 : max == 1 ? 1 : rng.Next(2))).ToArray();
            meta.Clear();
            stream.Clear();
            ColumnCodec.EncodeBits(flags, meta, stream);
            var words = new ulong[(count + 63) / 64 + 1];
            int set = ColumnCodec.DecodeBits(meta.Written, stream.Written, count, words);
            Assert.Equal(flags.Sum(f => f), set);
            for (int i = 0; i < count; i++) Assert.Equal(flags[i], (byte)(words[i >> 6] >> (i & 63) & 1));
        }
    }
}
