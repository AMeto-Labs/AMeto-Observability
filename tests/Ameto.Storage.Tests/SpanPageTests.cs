using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Ameto.Columnar;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using MessagePack;

namespace Ameto.Storage.Tests;

/// <summary>
/// A page of spans keeps a trace's id once, a parent as a distance, a time in the page's unit and an
/// attribute map in two parts. A reader must hand back the span it was given, to the byte of its
/// attributes, whatever it was: these tests compare every field of every span, and what a page
/// answers a column at a time with what its spans say one by one.
/// </summary>
public sealed class SpanPageTests
{
    // ── Helpers ──────────────────────────────────────────────────────

    private const long Second = 1_000_000_000L;
    private static readonly long Noon = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000L;

    private static readonly (string, object?)[] Shop =
    [
        ("service.version", "3.7.2"), ("host.name", "node-02"), ("telemetry.sdk.language", "dotnet"),
    ];

    private static void Write(ref MessagePackWriter w, object? value)
    {
        switch (value)
        {
            case null:     w.WriteNil();   break;
            case string s: w.Write(s);     break;
            case int n:    w.Write(n);     break;
            case long n:   w.Write(n);     break;
            case ulong n:  w.Write(n);     break;
            case double d: w.Write(d);     break;
            case float f:  w.Write(f);     break;
            case bool b:   w.Write(b);     break;
            case byte[] b: w.Write(b);     break;
            case object?[] list:
                w.WriteArrayHeader(list.Length);
                foreach (var item in list) Write(ref w, item);
                break;
            case (string, object?)[] map:
                w.WriteMapHeader(map.Length);
                foreach (var (k, v) in map)
                {
                    w.Write(k);
                    Write(ref w, v);
                }
                break;
            default: throw new ArgumentException(value.GetType().Name);
        }
    }

    /// <summary>A span's map as a decoder writes it: the pairs of the resource, then the span's own; and how many bytes the first are.</summary>
    private static (byte[] Map, int ResourceBytes) Attributes((string, object?)[] resource, params (string, object?)[] own)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var w      = new MessagePackWriter(buffer);
        w.WriteMapHeader(resource.Length + own.Length);
        w.Flush();
        int header = buffer.WrittenCount;
        foreach (var (k, v) in resource)
        {
            w.Write(k);
            Write(ref w, v);
        }
        w.Flush();
        int resourceBytes = buffer.WrittenCount - header;
        foreach (var (k, v) in own)
        {
            w.Write(k);
            Write(ref w, v);
        }
        w.Flush();
        return (buffer.WrittenSpan.ToArray(), resourceBytes);
    }

    private static SpanRecord Span(
        ulong trace, ulong id, ulong parent = 0, long start = 0, long duration = 1_500_000, string name = "GET /orders",
        string service = "orders", SpanKind kind = SpanKind.Server, SpanStatusCode status = SpanStatusCode.Unset, short http = 0,
        (byte[] Map, int ResourceBytes) attributes = default, byte[]? more = null) => new()
    {
        TraceId = new TraceId(trace * 0x9E3779B97F4A7C15UL, trace), SpanId = new SpanId(id), ParentSpanId = new SpanId(parent),
        StartTimeUnixNano = Noon + start, DurationNanos = duration, Name = name, ServiceName = service,
        Kind = kind, Status = status, HttpStatusCode = http,
        AttributesBytes = attributes.Map, ResourceBytes = attributes.ResourceBytes, MoreBytes = more,
    };

    /// <summary>The spans as one page, those of a trace together in the order they come.</summary>
    private static byte[] WritePage(SpanPageBuilder builder, params SpanRecord[] spans)
    {
        var rows = new SpanRows();
        foreach (var trace in spans.GroupBy(static s => s.TraceId))
        {
            builder.BeginTrace(trace.Key);
            foreach (var span in trace)
            {
                SpansInMemory.Add(rows, span);
                builder.Add(rows, in rows[rows.Count - 1]);
            }
            builder.EndTrace();
        }
        using var output = new PooledBytes();
        output.Write("before"u8);
        int length = builder.WriteTo(output);
        Assert.Equal(output.Length, 6 + length);
        return output.Written[6..].ToArray();
    }

    private static byte[] WritePage(params SpanRecord[] spans)
    {
        using var builder = new SpanPageBuilder(3);
        return WritePage(builder, spans);
    }

    private static void AssertSame(SpanRecord expected, SpanRecord read)
    {
        Assert.Equal(expected.TraceId, read.TraceId);
        Assert.Equal(expected.SpanId, read.SpanId);
        Assert.Equal(expected.ParentSpanId, read.ParentSpanId);
        Assert.Equal(expected.StartTimeUnixNano, read.StartTimeUnixNano);
        Assert.Equal(expected.DurationNanos, read.DurationNanos);
        Assert.Equal(expected.Name, read.Name);
        Assert.Equal(expected.ServiceName, read.ServiceName);
        Assert.Equal(expected.Kind, read.Kind);
        Assert.Equal(expected.Status, read.Status);
        Assert.Equal(expected.HttpStatusCode, read.HttpStatusCode);
        Assert.Equal(Convert.ToHexString(expected.AttributesBytes.Span), Convert.ToHexString(read.AttributesBytes.Span));
        Assert.Equal(Convert.ToHexString(expected.MoreBytes.Span), Convert.ToHexString(read.MoreBytes.Span));
    }

    private static void AssertReads(SpanPage page, byte[] bytes, params SpanRecord[] spans)
    {
        page.Open(bytes);
        var traces = spans.GroupBy(static s => s.TraceId).ToArray();
        spans = traces.SelectMany(static t => t).ToArray();
        Assert.Equal(bytes.Length, page.PageLength);
        Assert.Equal(spans.Length, page.RowCount);
        Assert.Equal(spans.Min(static s => s.StartTimeUnixNano), page.MinTimestamp);
        Assert.Equal(spans.Max(static s => s.StartTimeUnixNano), page.MaxTimestamp);
        Assert.Equal(traces.Select(static t => t.Key), page.TraceIds.ToArray());

        // Whole spans first, then the columns: a value may not depend on what was unpacked before it.
        int row = 0;
        for (int t = 0; t < traces.Length; t++)
        {
            Assert.Equal(t, page.FindTrace(traces[t].Key));
            Assert.Equal(row, page.FirstRows[t]);
            foreach (var span in traces[t]) AssertSame(span, page.ReadSpan(row++, t, pools: null, more: SpanMorePart.Whole));
        }
        Assert.Equal(spans.Length, page.FirstRows[^1]);
        Assert.Equal(-1, page.FindTrace(new TraceId(7, 7)));

        page.Open(bytes);
        Assert.Equal(spans.Select(static s => s.ParentSpanId.RawValue), page.ParentIds.ToArray());
        Assert.Equal(spans.Select(static s => s.SpanId.RawValue), page.Ids.ToArray());
        Assert.Equal(spans.Select(static s => s.StartTimeUnixNano), page.Starts.ToArray());
        Assert.Equal(spans.Select(static s => s.DurationNanos), page.Durations.ToArray());
        Assert.Equal(spans.Select(static s => (int)s.Kind), page.Kinds.ToArray());
        Assert.Equal(spans.Select(static s => (int)s.Status), page.Statuses.ToArray());
        Assert.Equal(spans.Select(static s => (long)s.HttpStatusCode), page.HttpStatuses.ToArray());
        for (int r = 0; r < spans.Length; r++)
        {
            Assert.Equal(spans[r].Name, Encoding.UTF8.GetString(page.Text(SpanPage.NameText, page.SlotsOf(SpanPage.NameText)[r])));
            Assert.Equal(spans[r].ServiceName, Encoding.UTF8.GetString(page.Text(SpanPage.ServiceText, page.SlotsOf(SpanPage.ServiceText)[r])));
        }
        page.CheckStreams();
    }

    private static void RoundTrip(params SpanRecord[] spans)
    {
        using var page = new SpanPage();
        AssertReads(page, WritePage(spans), spans);
    }

    // ── A span as it was ──────────────────────────────────────────────────

    [Fact]
    public void A_trace_of_two_services_comes_back()
    {
        RoundTrip(
            Span(1, 10, 0, 0, 9_000_000, "GET /api/orders/{id}", "gateway", SpanKind.Server, http: 200, attributes: Attributes(Shop, ("http.request.method", "GET"), ("http.response.status_code", 200), ("url.path", "/api/orders/7"))),
            Span(1, 11, 10, 1_000_000, 7_000_000, "GET", "gateway", SpanKind.Client, attributes: Attributes(Shop, ("server.port", 8080), ("network.protocol.version", "1.1"))),
            Span(1, 12, 11, 1_500_000, 6_000_000, "GET /orders/{id}", "orders", attributes: Attributes([("service.version", "1.0"), ("host.name", "node-07")], ("rows", 3L), ("ratio", 0.25), ("cached", true), ("note", null))),
            Span(1, 13, 12, 2_000_000, 100, "SELECT", "orders", SpanKind.Client, SpanStatusCode.Error, -1),
            Span(2, 20, 0, 3 * Second, 0, "", "", SpanKind.Unspecified, SpanStatusCode.Ok, short.MaxValue, Attributes([])),
            Span(3, 30, 99, 2 * Second, long.MaxValue, "Ünïcode 注文 🧾", "заказы", SpanKind.Consumer, attributes: Attributes(Shop)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(1_000)]
    [InlineData(1_000_000)]
    public void Times_come_back_in_any_step_a_clock_has(long step)
    {
        var spans = new List<SpanRecord>();
        for (int i = 0; i < 300; i++)
            spans.Add(Span((ulong)(i / 4 + 1), (ulong)i + 1, 0, i * 7_919L * step, i * 31L * step));
        RoundTrip([.. spans]);

        // One span of a finer clock, first and last.
        spans.Add(Span(500, 9_000, 0, 5_000 * step + 1, 40));
        RoundTrip([.. spans]);
        spans.Reverse();
        RoundTrip([.. spans]);
        spans.Add(Span(501, 9_001, 0, 5_000 * step, 41 * step + 1));
        RoundTrip([.. spans]);
    }

    [Fact]
    public void Times_no_clock_gives_come_back()
    {
        SpanRecord At(ulong trace, ulong id, long start, long duration) => new()
        {
            TraceId = new TraceId(1, trace), SpanId = new SpanId(id), StartTimeUnixNano = start, DurationNanos = duration,
        };
        RoundTrip(At(1, 1, 0, 0), At(2, 2, long.MaxValue, long.MaxValue));
        RoundTrip(At(1, 1, long.MinValue, -5), At(1, 2, long.MaxValue, long.MinValue), At(2, 3, -100, 100), At(2, 4, 100, 0));
        RoundTrip(At(1, 1, -1_000_000, 1_000_000), At(1, 2, 1_000_000, 2_000_000));
        // Whole microseconds, and between them more nanoseconds than there are numbers.
        RoundTrip(At(1, 1, -9_223_372_036_854_775_000, 0), At(1, 2, 9_223_372_036_854_775_000, 1_000));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(700)]
    public void A_parent_is_found_wherever_it_lies(int size)
    {
        // A root that comes last (its clock is late), a chain, a fan, a span that names itself, two
        // spans with one id, and parents that are not here.
        var rng   = new Random(size);
        var spans = new List<SpanRecord>();
        for (int trace = 1; trace <= 3; trace++)
        {
            ulong At(int i) => (ulong)(trace * 10_000 + i);
            for (int i = 0; i < size; i++)
            {
                ulong parent = (i % 7) switch
                {
                    0 => At(size - 1),
                    1 => At(0),
                    2 => At(Math.Max(0, i - 1)),
                    3 => At(i),
                    4 => At(rng.Next(size)),
                    5 => 0xDEAD_0000UL + (ulong)i,
                    _ => At(Math.Min(size - 1, i + 1)),
                };
                spans.Add(Span((ulong)trace, i % 50 == 49 ? At(i - 1) : At(i), i == size - 1 ? 0 : parent, i * 1000));
            }
        }
        RoundTrip([.. spans]);

        using var page = new SpanPage();
        page.Open(WritePage([.. spans]));
        var parents = page.Parents;
        for (int r = 0; r < page.RowCount; r++)
        {
            ulong id = page.ParentIds[r];
            var trace = page.TraceIds[r / size];
            bool here = spans.Any(s => s.TraceId.Equals(trace) && s.SpanId.RawValue == id);
            Assert.Equal(id == 0 ? 0 : here ? 2 : 1, Math.Min(parents[r], 2));
            if (parents[r] < 2) continue;
            int begin = r / size * size;
            Assert.Equal(begin + page.Ids[begin..].IndexOf(id), SpanPage.ParentRow(r, parents[r]));      // of two with one id the first
        }
    }

    // ── Attributes in two parts ─────────────────────────────────────────────

    [Fact]
    public void A_map_comes_back_to_the_byte_however_it_is_parted()
    {
        (string, object?)[] many = [.. Enumerable.Range(0, 20).Select(static i => ("key" + i, (object?)i))];
        (string, object?)[] odd  =
        [
            ("list", new object?[] { 1, "two", null }), ("map", new (string, object?)[] { ("a", 1), ("b", new (string, object?)[] { ("c", 2.5) }) }),
            ("big", ulong.MaxValue), ("single", 0.5f), ("bytes", new byte[] { 1, 2, 3 }), ("empty", ""), ("long", new string('x', 70_000)),
        ];

        // The header grows from one byte to three at sixteen pairs, whichever part they are in.
        var spans = new List<SpanRecord>();
        ulong id = 1;
        foreach (var resource in new[] { [], Shop, many[..15], many[..16], many })
            foreach (var own in new[] { [], odd, [("host.name", "its own")], many[..1], many[..15], many[..16], many })
                spans.Add(Span(id, id++, attributes: Attributes(resource, own)));
        spans.Add(Span(id, id));                                        // no map at all, not an empty one
        RoundTrip([.. spans]);

        using var page = new SpanPage();
        page.Open(WritePage([.. spans]));
        for (int r = 0; r < page.RowCount; r++) Assert.Equal(spans[r].ResourceBytes, page.ReadSpan(r, r, null).ResourceBytes);
        Assert.Equal(5, page.TextSlots(page.Unpacked(SpanPage.ResourceText)));   // each resource once, the empty one among them
    }

    [Fact]
    public void Bytes_that_are_not_a_map_in_two_parts_come_back_as_they_are()
    {
        var (map, resource) = Attributes(Shop, ("rows", 3), ("cached", true));
        byte[] longHeader = [0xDE, 0x00, .. map[..1].Select(static b => (byte)(b & 0x0F)), .. map[1..]];
        SpanRecord[] spans =
        [
            Span(1, 1, attributes: (map, resource)),
            Span(1, 2, attributes: (map, resource - 1)),                // the first part ends inside a value
            Span(1, 3, attributes: (map, resource + 3)),
            Span(1, 4, attributes: (map, map.Length)),                  // longer than what is behind the header
            Span(1, 5, attributes: (map, int.MaxValue)),
            Span(1, 6, attributes: (map, map.Length - 1)),              // all of it: the span has nothing of its own
            Span(1, 7, attributes: (longHeader, resource)),             // a header in more bytes than it needs
            Span(1, 8, attributes: ([.. map, 0xC0], resource)),         // a value too many
            Span(1, 9, attributes: (map[..^1], resource)),              // a value short
            Span(1, 10, attributes: ([0xC1], 0)),
            Span(1, 11, attributes: ([0xC1], 1)),
            Span(1, 12, attributes: ([0x81, 0x01, 0x02], 2)),           // a key that is a number
            Span(1, 13, attributes: ([0x80], 0)),
        ];
        RoundTrip(spans);

        // What does not end where a pair does is nobody's resource.
        using var page = new SpanPage();
        page.Open(WritePage(spans));
        Assert.Equal([resource, 0, 0, 0, 0, map.Length - 1, 0, resource, resource, 0, 0, 2, 0], spans.Select((_, row) => page.ReadSpan(row, 0, null).ResourceBytes));
    }

    /// <summary>A map whose header says fewer pairs than the first part has: what comes after a map is no resource's, whether the page knows the resource or not.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_resource_of_more_pairs_than_its_map_says_is_none(bool known)
    {
        var (map, resource) = Attributes(Shop, ("rows", 3));
        byte[] fewer = [(byte)(0x80 | (Shop.Length - 1)), .. map[1..]];
        var whole = Span(1, 1, attributes: (map, resource));
        var odd   = Span(1, 2, attributes: (fewer, resource));
        SpanRecord[] spans = known ? [whole, odd] : [odd, whole];
        RoundTrip(spans);
        RoundTrip(odd);

        using var page = new SpanPage();
        page.Open(WritePage(spans));
        for (int r = 0; r < 2; r++) Assert.Equal(spans[r] == whole ? resource : 0, page.ReadSpan(r, 0, null).ResourceBytes);
        Assert.Equal(2, page.TextSlots(page.Unpacked(SpanPage.ResourceText)));             // the one, and the empty one
    }

    /// <summary>
    /// A page is cut, and small ones are put together, by what its attributes take and what its spans have besides them. What a sender says of itself with every span may
    /// be the longest of the attributes, and is there once: so it counts once a page, and not never.
    /// </summary>
    [Fact]
    public void What_the_spans_of_a_sender_share_counts_once_a_page()
    {
        var shop  = Attributes(Shop, ("rows", 3));
        var again = Attributes(Shop, ("rows", 4), ("cached", true));
        var agent = Attributes([("process.command_line", new string('x', 21_000))], ("rows", 3));
        using var builder = new SpanPageBuilder(3);
        using var output  = new PooledBytes();
        for (int page = 0; page < 2; page++)
        {
            long bytes = 0;
            builder.BeginTrace(new TraceId(1, 1));
            Add(shop, shop.ResourceBytes);
            Add(shop);
            Add(again);
            Add(agent, agent.ResourceBytes);
            Add(shop);
            Add(agent);
            Add((shop.Map, 0), shop.ResourceBytes + 1);         // nobody says how long it is: all of it, and its header, are the span's
            Add(([0xC1], 0), 1);
            Add(shop, more: 9_000);                             // the stack trace of a failed span is in the page as its attributes are
            builder.EndTrace();
            builder.WriteTo(output);

            void Add((byte[] Map, int ResourceBytes) attributes, int shared = 0, int more = 0)
            {
                var rows = new[] { Span(1, (ulong)builder.RowCount + 1, attributes: attributes, more: new byte[more]) }.InMemory();
                builder.Add(rows.Rows, in rows[0]);
                int own = attributes.Map.Length - 1 - Math.Max(attributes.ResourceBytes, attributes == (shop.Map, 0) ? shop.ResourceBytes : 0);
                Assert.Equal(bytes += own + shared + more, builder.AttributeBytes);
            }
        }
    }

    [Fact]
    public void A_record_made_from_a_dictionary_is_stored_as_its_map()
    {
        var record = new SpanRecord
        {
            TraceId = new TraceId(1, 1), SpanId = new SpanId(1), Name = "job", ServiceName = "worker",
            Attributes = new Dictionary<string, object?> { ["queue"] = "mail", ["size"] = 12 },
        };
        using var page = new SpanPage();
        page.Open(WritePage(record));
        Assert.Equal("""[queue, mail][size, 12]""", string.Concat(page.ReadSpan(0, 0, null).Attributes!));
    }

    // ── Many keys, few rows a key ───────────────────────────────────────────

    /// <summary>Spans of a database client: every statement has parameters of its own names, so most keys are on a few spans.</summary>
    private static SpanRecord[] Statements(int count, int seed = 3)
    {
        var rng   = new Random(seed);
        var spans = new SpanRecord[count];
        for (int i = 0; i < count; i++)
        {
            int statement = rng.Next(90);
            var own = new List<(string, object?)> { ("db.system", "postgresql"), ("db.statement", "SELECT " + statement), ("server.port", 5432) };
            for (int p = 0; p < 1 + statement % 5; p++)
                own.Add(($"db.query.parameter.s{statement}_{p}", ((p + statement) % 4) switch
                {
                    0 => (object)rng.Next(100_000), 1 => "value " + rng.Next(50), 2 => rng.Next(2) == 0, _ => rng.NextDouble(),
                }));
            spans[i] = Span((ulong)(i / 9 + 1), (ulong)i + 1, 0, i * 100_000L, rng.Next(1, 50_000) * 100L, "SELECT " + statement % 12, "orders", SpanKind.Client, attributes: Attributes(Shop, [.. own]));
        }
        return spans;
    }

    [Fact]
    public void Hundreds_of_sparse_keys_share_a_few_streams()
    {
        var spans = Statements(3_000);
        var bytes = WritePage(spans);
        using var page = new SpanPage();
        AssertReads(page, bytes, spans);

        // Some 270 keys, and the chunks are those of the span, of the schema, of the keys most rows have, and a few groups.
        Assert.InRange(page.PropertyColumns, 200, 400);
        Assert.InRange(PageFormat.ChunkCountOf(bytes), 18, 40);

        var sizes = new long[64];
        page.AddSizes(sizes);
        Assert.True(sizes[(int)ChunkKind.PropertyGroup] > 0 && sizes[(int)ChunkKind.GroupedColumns] > 0);
        Assert.Equal(bytes.Length, sizes.Sum());
    }

    /// <summary>
    /// What spans have besides their attributes lies in two chunks of its own: which spans have any, and what. A page whose spans have none has neither, and a
    /// reader that asks for none of it is not kept by what they hold.
    /// </summary>
    [Fact]
    public void What_spans_have_besides_their_attributes_is_in_chunks_of_its_own()
    {
        var rng = new Random(11);
        using var page = new SpanPage();
        foreach (int oneOf in new[] { 1, 2, 9, 300 })
        {
            var spans = Enumerable.Range(0, 300).Select(i => Span((ulong)(i / 7 + 1), (ulong)i + 1, start: i, attributes: Attributes(Shop, ("k", i)),
                                                                  more: (i + 1) % oneOf == 0 ? SpanMoreSample.BytesOf(rng) : null)).ToArray();
            var bytes = WritePage(spans);
            AssertReads(page, bytes, spans);
            Assert.Equal(spans.Count(static s => !s.MoreBytes.IsEmpty), Enumerable.Range(0, 300).Count(r => !page.More(r).IsEmpty));
            for (int row = 299; row >= 0; row--)
            {
                Assert.Equal(SpanMore.BriefOf(spans[row].MoreBytes.Span), page.ReadSpan(row, row / 7, pools: null, more: SpanMorePart.Brief).MoreBytes.ToArray());
                Assert.True(page.ReadSpan(row, row / 7, pools: null).MoreBytes.IsEmpty);
            }
            AssertHasBoth(true, bytes);
            AssertHasBoth(false, WritePage([.. spans.Where(static s => s.MoreBytes.IsEmpty), Span(99, 1)]));
        }

        // Each of the two is held against what the other says and how many spans there are.
        (byte[] Flags, int Values)[] wrong = [([1, 0, 1, 0], 3), ([1, 0, 1, 0], 1), ([1, 0, 1, 0], 0), ([1, 0, 1], 2), ([1, 0, 1, 0, 0], 2)];
        foreach (var (flags, values) in wrong)
        {
            page.Open(Made(besides: (flags, values)));
            Assert.Equal([0UL, 77, 4, 0], page.ParentIds.ToArray());
            Assert.Throws<InvalidDataException>(() => page.More(0).Length);
        }
        page.Open(Made(besides: ([1, 0, 1, 0], 2)));
        Assert.Equal(["value 0", "", "value 1", ""], Enumerable.Range(0, 4).Select(r => Encoding.UTF8.GetString(page.More(r))));

        void AssertHasBoth(bool has, byte[] bytes)
        {
            page.Open(bytes);
            var sizes = new long[64];
            page.AddSizes(sizes);
            Assert.Equal((has, has), (sizes[(int)ChunkKind.MorePresence] > 0, sizes[(int)ChunkKind.More] > 0));
            Assert.Equal(bytes.Length, sizes.Sum());
        }
    }

    [Fact]
    public void A_key_is_answered_from_its_column_whether_it_shares_a_stream_or_not()
    {
        var spans = Statements(3_000);
        using var page = new SpanPage();
        page.Open(WritePage(spans));
        var kinds  = new PageValueKind[spans.Length];
        var values = new long[spans.Length];
        foreach (string key in new[] { "server.port", "db.statement", "db.query.parameter.s8_0", "db.query.parameter.s41_1", "db.query.parameter.s7_3", "host.name", "nothing" })
        {
            page.ReadValues(Encoding.UTF8.GetBytes(key), kinds, values, out int text);
            for (int r = 0; r < spans.Length; r++)
            {
                object? expected = spans[r].Attributes!.TryGetValue(key, out var v) && key != "host.name" ? v : "absent";
                object? read = kinds[r] switch
                {
                    PageValueKind.Absent  => "absent",
                    PageValueKind.Integer => values[r],
                    PageValueKind.Double  => BitConverter.Int64BitsToDouble(values[r]),
                    PageValueKind.True    => true,
                    PageValueKind.False   => false,
                    PageValueKind.Text    => Encoding.UTF8.GetString(page.Text(text, (int)values[r])),
                    _                     => null,
                };
                Assert.Equal(expected, read);
            }
        }
    }

    // ── One builder, one reader, page after page ─────────────────────────────

    [Fact]
    public void A_builder_and_a_reader_start_every_page_clean()
    {
        using var builder = new SpanPageBuilder(3);
        using var page    = new SpanPage();
        SpanRecord[][] pages =
        [
            Statements(2_000), [Span(1, 1)], Statements(400, seed: 9), [Span(1, 5, 4, 7, 33), Span(2, 6, attributes: ([0xC1], 0))],
            [.. Enumerable.Range(1, 900).Select(static i => Span((ulong)i, (ulong)i, (ulong)i + 1, i, i, "name " + i, "service " + i))],
        ];
        foreach (var spans in pages)
        {
            var alone = WritePage(spans);
            var bytes = WritePage(builder, spans);
            Assert.Equal(Convert.ToHexString(alone), Convert.ToHexString(bytes));
            Assert.Equal((0, 0, 0L), (builder.RowCount, builder.TraceCount, builder.AttributeBytes));
            AssertReads(page, bytes, spans);
        }
        page.Release();
        AssertReads(page, WritePage(pages[0]), pages[0]);
    }

    [Fact]
    public void Names_and_services_are_handed_out_once_a_page_and_shared_with_the_hot_tier()
    {
        var pools   = new SpanStringPools();
        string warm = pools.Name("GET /orders", out _);
        using var page = new SpanPage();
        page.Open(WritePage(Span(1, 1), Span(1, 2, 1, name: "cold"), Span(1, 3, 1), Span(1, 4, 1, name: "cold")));
        var read = Enumerable.Range(0, 4).Select(r => page.ReadSpan(r, 0, pools)).ToArray();
        Assert.Same(warm, read[0].Name);
        Assert.Same(warm, read[2].Name);
        Assert.Same(read[1].Name, read[3].Name);
        Assert.Same(read[0].ServiceName, read[3].ServiceName);
        Assert.False(pools.Names.TryGet("cold", out _, out _));         // a read of old spans does not fill the tier's pool
    }

    // ── The bytes ────────────────────────────────────────────────────────

    /// <summary>
    /// The page is a file format: a build must read what another wrote. Stored without zstd, whose
    /// output is the runtime's, these bytes are this code's alone, and a change of them is a change
    /// of the format: a new version, not a new hash here.
    /// </summary>
    [Fact]
    public void The_bytes_of_a_page_do_not_change()
    {
        using var builder = new SpanPageBuilder(ZstdCodec.StoredOnly);
        var spans = Statements(600);
        var bytes = WritePage(builder, [.. spans, Span(1000, 1, 77, 5, 5), Span(1000, 2, attributes: ([0xC1], 0))]);
        Assert.Equal("33190 79BCDA3C37ACBEBDE927CC6C0CBB8A898B993B7504B14FB0FD4CF88C7351BF65", bytes.Length + " " + Convert.ToHexString(SHA256.HashData(bytes)));

        // And with what spans may have besides.
        bytes = WritePage(builder, [.. Enumerable.Range(1, 200).Select(static i => Span(1, (ulong)i, start: i, more: i % 3 == 0 ? More(i) : null))]);
        Assert.Equal("53370 00E3A821F621900A4716AE69824F2C2CC44F330B00DD93220AF988DA8A6F1054", bytes.Length + " " + Convert.ToHexString(SHA256.HashData(bytes)));

        static byte[] More(int i) => new SpanMoreSample
        {
            Status        = i % 2 == 0 ? "no answer to " + i : null,
            Events        = [.. Enumerable.Range(0, i % 7).Select(at => at == 1 ? SpanMoreSample.Exception(i, "T", "m " + i, new string('s', i * 9)) : new SpanMoreSample.Event(at * 1_000, "retry", ("attempt", at)))],
            Links         = i % 5 == 0 ? [new SpanMoreSample.Link(new TraceId(7, (ulong)i), new SpanId(8), ("kind", "batch"))] : [],
            DroppedEvents = i % 9 == 0 ? i : 0,
        }.Bytes();
    }

    // ── What a page may say ──────────────────────────────────────────────────

    /// <summary>A page of two traces of two spans each; its checksums hold, whatever it says.</summary>
    /// <param name="more">A chunk of this kind too.</param>
    /// <param name="besides">Which spans it says have something besides their attributes, and for how many it holds that.</param>
    private static byte[] Made(long unit = 10, long[]? rows = null, int[]? parents = null, ulong[]? outside = null, int more = 0, (byte[] Flags, int Values) besides = default)
    {
        using var page   = new PageAssembler(ZstdCodec.StoredOnly);
        using var output = new PooledBytes();
        page.Begin();
        page.IntChunk(ChunkKind.TimeUnit, 0, [unit], tryDelta: false);
        page.OpaqueChunk(ChunkKind.TraceTable, 0, 2, new byte[32]);
        page.IntChunk(ChunkKind.TraceRows, 0, rows ?? [2, 2], tryDelta: false);
        page.IntChunk(ChunkKind.StartOffsets, 0, [0, 1, 0, 2], tryDelta: false);
        page.IntChunk(ChunkKind.TraceStarts, 0, [5, 9], tryDelta: false);
        page.OpaqueChunk(ChunkKind.RowIds, 0, 4, BigEndian([1, 2, 3, 4]));
        page.CodeChunk(ChunkKind.Parents, 0, parents ?? [0, 1, Row(-1), 0]);
        if (outside is not []) page.OpaqueChunk(ChunkKind.OutsideParents, 0, (outside ?? [77]).Length, BigEndian(outside ?? [77]));
        if (more != 0) page.IntChunk((ChunkKind)more, 0, [1, 2, 3], tryDelta: false);
        if (besides.Flags is { } flags) page.BitChunk(ChunkKind.MorePresence, 0, flags);
        if (besides.Values > 0)
        {
            using var values = new StringColumnBuilder();
            for (int i = 0; i < besides.Values; i++) values.Add(Encoding.UTF8.GetBytes("value " + i));
            values.Encode(page, ChunkKind.More, 0);
        }
        page.Finish(4, 50, 110, output);
        return output.Written.ToArray();

        static byte[] BigEndian(ulong[] ids) => [.. ids.SelectMany(static id => BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(id)))];
    }

    /// <summary>That the parent lies so many rows before the span, as a page says it.</summary>
    private static int Row(int before) => 2 + ((before << 1) ^ (before >> 31));

    /// <summary>
    /// Whoever reads a page reckons with what it says: that its traces have rows, and all of them; that a parent it says is
    /// there is of the trace; that times are in some unit. A page that says other things is refused, though its checksums hold.
    /// </summary>
    [Fact]
    public void What_a_page_says_that_cannot_be_is_refused()
    {
        using var page = new SpanPage();
        page.Open(Made());
        Assert.Equal([0, 2, 4], page.FirstRows.ToArray());
        Assert.Equal([50L, 60, 90, 110], page.Starts.ToArray());
        Assert.Equal([0UL, 77, 4, 0], page.ParentIds.ToArray());

        foreach (long[] rows in new long[][] { [0, 4], [4, 0], [-1, 5], [5, -1], [2, 3], [5, 2], [long.MaxValue, 2], [long.MinValue, 2] })
            Refused(Made(rows: rows), "do not have the rows", static p => p.FirstRows.Length);
        foreach (long[] rows in new long[][] { [2, 1], [1, 1] })
            Refused(Made(rows: rows), "have fewer rows", static p => p.FirstRows.Length);
        foreach (long unit in new[] { 0, -1, long.MinValue })
            Refused(Made(unit), "time unit", static p => p.Starts.Length);

        // The parent of a span lies in its trace, wherever that is in the page.
        foreach (int[] parents in new int[][] { [Row(1), 1, 0, 0], [0, Row(-1), 1, 0], [1, 0, Row(1), 0], [1, 0, 0, Row(-1)], [1, 0, Row(3), 0], [Row(-3), 1, 0, 0] })
            Refused(Made(parents: parents), "outside its trace", static p => p.Parents.Length);
        Refused(Made(parents: [1, 0, 0, Row(100)]), "refers to entry", static p => p.Parents.Length);
        foreach (var (parents, outside) in new (int[], ulong[])[] { ([0, 1, 0, 0], []), ([0, 1, 1, 0], [77]), ([0, 1, 0, 0], [77, 78]), ([0, 0, 0, 0], [77]) })
            Refused(Made(parents: parents, outside: outside), "does not name the parents", static p => p.Parents.Length);

        void Refused(byte[] bytes, string why, Func<SpanPage, int> read)
        {
            page.Open(bytes);
            Assert.Contains(why, Assert.Throws<InvalidDataException>(() => { read(page); }).Message);
        }
    }

    /// <summary>A later build may keep more of a span, in chunks of the kinds that are left for that. This one reads the rest, and nothing with a chunk of any other kind.</summary>
    [Fact]
    public void What_else_a_later_build_keeps_of_a_span_is_passed_by()
    {
        using var page = new SpanPage();
        foreach (int kind in new[] { 50, 51, 63 })
        {
            page.Open(Made(more: kind));
            Assert.Equal([0UL, 77, 4, 0], page.ParentIds.ToArray());
            page.CheckStreams();
        }
        foreach (int kind in new[] { (int)ChunkKind.TableColumn, 34, 47, 64, 255 })
            Assert.Contains("does not know", Assert.Throws<InvalidDataException>(() => page.Open(Made(more: kind))).Message);
    }

    // ── Damage ────────────────────────────────────────────────────────────

    [Fact]
    public void A_byte_changed_anywhere_is_found()
    {
        var spans = Statements(120);
        var bytes = WritePage(spans);
        using var page = new SpanPage();
        for (int at = 0; at < bytes.Length; at++)
        {
            var damaged = (byte[])bytes.Clone();
            damaged[at] ^= 0x10;
            Assert.Throws<InvalidDataException>(() =>
            {
                page.Open(damaged);
                page.CheckStreams();
            });
        }
        for (int length = 0; length < bytes.Length; length += 7)
            Assert.Throws<InvalidDataException>(() => page.Open(bytes.AsMemory(0, length)));
        AssertReads(page, bytes, spans);
    }
}
