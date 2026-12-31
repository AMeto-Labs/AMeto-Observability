using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Ameto.Core;
using Ameto.Otel;
using Ameto.Testing;
using Ameto.Tracing;
using Google.Protobuf;
using Xunit;
using static Ameto.Perf.OtlpProtoPayloads;
using Event = Ameto.Testing.SpanMoreSample.Event;
using Link = Ameto.Testing.SpanMoreSample.Link;

namespace Ameto.Perf;

/// <summary>
/// THE STATUS TEXT, THE EVENTS AND THE LINKS OF A SPAN, as protobuf and as JSON. The path the parsers were made after reads none of them, so here the two are
/// held to one another and to a model: what a span is sent with is written from it as either, and what the sink is handed is to be what the model writes by the
/// description of <see cref="SpanMore"/>, byte for byte, while it is within the bounds of <see cref="SpanMoreBuilder"/>; beyond them, what those say.
/// </summary>
public sealed class OtlpTraceMoreTests
{
    private const long Start = 1_785_300_000_000_000_000;

    // ── A model as a request ──────────────────────────────────────────────────

    /// <summary>The members in another order; those of one kind among themselves in the order they are in.</summary>
    private static List<T> Mixed<T>(List<(char Kind, T Member)> members, Random? rng)
    {
        char[] kinds = [.. members.Select(static m => m.Kind)];
        rng?.Shuffle(kinds);
        var of = members.GroupBy(static m => m.Kind).ToDictionary(static m => m.Key, static m => new Queue<T>(m.Select(static one => one.Member)));
        return [.. kinds.Select(kind => of[kind].Dequeue())];
    }

    private static byte[] Text(int field, string text) => Msg(c => { c.WriteTag(field, WireFormat.WireType.LengthDelimited); c.WriteString(text); });
    private static byte[] Fixed(int field, long value) => Msg(c => { c.WriteTag(field, WireFormat.WireType.Fixed64); c.WriteFixed64((ulong)value); });
    private static byte[] Count(int field, long value) => Msg(c => { c.WriteTag(field, WireFormat.WireType.Varint); c.WriteUInt64((ulong)value); });
    private static byte[] In(int field, byte[] child)  => Msg(c => Nested(c, field, child));
    private static byte[] Of(List<byte[]> fields)      => [.. fields.SelectMany(static f => f)];

    private static byte[] ProtoAttribute((string Key, object? Value) pair) =>
        [.. Text(1, pair.Key), .. pair.Value is null && pair.Key.Length % 2 == 0 ? [] : In(2, ProtoValue(pair.Value))];       // no value, or one that says of no kind

    private static byte[] ProtoValue(object? value) => value switch
    {
        null                    => [],
        string s                => Text(1, s),
        bool b                  => Count(2, b ? 1 : 0),
        double d                => Msg(c => { c.WriteTag(4, WireFormat.WireType.Fixed64); c.WriteDouble(d); }),
        (string, object?)[] map => In(6, Of([.. map.Select(static pair => In(1, ProtoAttribute(pair)))])),
        object?[] list          => In(5, Of([.. list.Select(static one => In(1, ProtoValue(one)))])),
        _                       => Msg(c => { c.WriteTag(3, WireFormat.WireType.Varint); c.WriteInt64(Convert.ToInt64(value)); }),
    };

    private static byte[] Proto(SpanMoreSample sent, Random? rng = null)
    {
        var id = new byte[16];
        var members = new List<(char, byte[])>
        {
            ('i', In(1, [.. Enumerable.Range(1, 16).Select(static i => (byte)i)])), ('i', In(2, [1, 2, 3, 4, 5, 6, 7, 8])), ('n', Text(5, "op")), ('k', Count(6, 2)),
            ('s', Fixed(7, Start)), ('e', Fixed(8, Start + 5_000_000)), ('a', In(9, ProtoAttribute(("http.request.method", "GET")))),
        };
        foreach (var e in sent.Events)
        {
            var of = new List<(char, byte[])> { ('n', Text(2, e.Name)) };
            if (e.At is { } at) of.Add(('t', Fixed(1, Start + at)));
            of.AddRange(e.Attributes.Select(static a => ('a', In(3, ProtoAttribute(a)))));
            members.Add(('E', In(11, Of(Mixed(of, rng)))));
        }
        foreach (var link in sent.Links)
        {
            link.Trace.WriteTo(id);
            var of = new List<(char, byte[])> { ('t', In(1, id.ToArray())), ('s', In(2, Convert.FromHexString(link.Span.RawValue.ToString("x16")))), ('x', Text(3, "congo=t61rcWkgMzE")) };
            of.AddRange(link.Attributes.Select(static a => ('a', In(4, ProtoAttribute(a)))));
            members.Add(('L', In(13, Of(Mixed(of, rng)))));
        }
        if (sent.DroppedEvents > 0) members.Add(('d', Count(12, sent.DroppedEvents)));
        if (sent.DroppedLinks > 0)  members.Add(('D', Count(14, sent.DroppedLinks)));
        if (sent.Status is not null) members.Add(('S', In(15, Of(Mixed([('m', Text(2, sent.Status)), ('c', Count(3, 2))], rng)))));
        return Request(Of(Mixed(members, rng)));
    }

    /// <summary>A request of these spans, of one service.</summary>
    private static byte[] Request(params byte[][] spans) =>
        In(1, [.. In(1, In(1, ProtoAttribute(("service.name", "orders")))), .. In(2, Of([.. spans.Select(static span => In(2, span))]))]);

    /// <summary>Text as a sender that escapes all it may, and as one that escapes what it must.</summary>
    private static string Quoted(string text, Random? rng) =>
        JsonSerializer.Serialize(text, new JsonSerializerOptions { Encoder = rng?.Next(2) == 0 ? JavaScriptEncoder.Default : JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static string JsonAttribute((string Key, object? Value) pair, Random? rng)
    {
        string key = $"\"key\":{Quoted(pair.Key, rng)}";
        if (pair.Value is null && pair.Key.Length % 2 == 0) return $"{{{key}}}";
        string value = JsonValue(pair.Value, rng);
        return rng?.Next(2) == 0 ? $"{{\"value\":{value},{key}}}" : $"{{{key},\"value\":{value}}}";
    }

    private static string JsonValue(object? value, Random? rng) => value switch
    {
        null                    => "{}",
        string s                => $"{{\"stringValue\":{Quoted(s, rng)}}}",
        bool b                  => $"{{\"boolValue\":{(b ? "true" : "false")}}}",
        double d                => $"{{\"doubleValue\":{d.ToString("R", CultureInfo.InvariantCulture)}}}",
        (string, object?)[] map => $"{{\"kvlistValue\":{{\"values\":[{string.Join(',', map.Select(pair => JsonAttribute(pair, rng)))}]}}}}",
        object?[] list          => $"{{\"arrayValue\":{{\"values\":[{string.Join(',', list.Select(one => JsonValue(one, rng)))}]}}}}",
        _                       => $"{{\"intValue\":\"{value}\"}}",
    };

    private static string Attributes(IEnumerable<(string, object?)> pairs, Random? rng) => $"\"attributes\":[{string.Join(',', pairs.Select(pair => JsonAttribute(pair, rng)))}]";

    private static string Json(SpanMoreSample sent, Random? rng = null)
    {
        var members = new List<(char, string)>
        {
            ('i', "\"traceId\":\"0102030405060708090a0b0c0d0e0f10\""), ('j', "\"spanId\":\"0102030405060708\""), ('n', "\"name\":\"op\""), ('k', "\"kind\":2"),
            ('s', $"\"startTimeUnixNano\":\"{Start}\""), ('e', $"\"endTimeUnixNano\":{Start + 5_000_000}"), ('a', Attributes([("http.request.method", "GET")], rng)),
        };
        if (sent.Events.Count > 0) members.Add(('E', $"\"events\":[{string.Join(',', sent.Events.Select(e =>
        {
            var of = new List<(char, string)> { ('n', $"\"name\":{Quoted(e.Name, rng)}"), ('a', Attributes(e.Attributes, rng)) };
            if (e.At is { } at) of.Add(('t', rng?.Next(2) == 0 ? $"\"timeUnixNano\":{Start + at}" : $"\"timeUnixNano\":\"{Start + at}\""));
            return $"{{{string.Join(',', Mixed(of, rng))}}}";
        }))}]"));
        if (sent.Links.Count > 0) members.Add(('L', $"\"links\":[{string.Join(',', sent.Links.Select(link =>
        {
            var of = new List<(char, string)> { ('t', $"\"traceId\":\"{link.Trace}\""), ('s', $"\"spanId\":\"{link.Span.RawValue:x16}\""), ('x', "\"traceState\":\"congo=t61rcWkgMzE\""), ('a', Attributes(link.Attributes, rng)) };
            return $"{{{string.Join(',', Mixed(of, rng))}}}";
        }))}]"));
        if (sent.DroppedEvents > 0) members.Add(('d', $"\"droppedEventsCount\":{sent.DroppedEvents}"));
        if (sent.DroppedLinks > 0)  members.Add(('D', $"\"droppedLinksCount\":\"{sent.DroppedLinks}\""));
        if (sent.Status is not null) members.Add(('S', $"\"status\":{{{string.Join(',', Mixed([('m', $"\"message\":{Quoted(sent.Status, rng)}"), ('c', "\"code\":2")], rng))}}}"));
        return JsonOf($"{{{string.Join(',', Mixed(members, rng))}}}");
    }

    private static string JsonOf(params string[] spans) =>
        $"{{\"resourceSpans\":[{{\"resource\":{{{Attributes([("service.name", "orders")], null)}}},\"scopeSpans\":[{{\"spans\":[{string.Join(',', spans)}]}}]}}]}}";

    // ── What the sink is handed ───────────────────────────────────────────────

    private static CapturingSpanSink.Span Read(byte[] request, bool isProto)
    {
        var sink = new CapturingSpanSink();
        var (ingested, refused, _) = isProto ? OtlpTraceProtoParser.Parse(request, sink) : OtlpTraceStreamParser.Parse(request, sink);
        Assert.Equal((1, 0), (ingested, refused));
        var span = Assert.Single(sink.Spans);
        Assert.Equal((Start, 5_000_000L, "op", 1 + 1 + "http.request.method".Length + 1 + "GET".Length), (span.Start, span.Duration, Encoding.UTF8.GetString(span.Name), span.Attrs.Length));
        return span;
    }

    /// <summary>What either parser hands on of this. They say the same, whatever it is.</summary>
    private static byte[] MoreOf(SpanMoreSample sent, Random? rng = null)
    {
        byte[] proto = Read(Proto(sent, rng), isProto: true).More, json = Read(Encoding.UTF8.GetBytes(Json(sent, rng)), isProto: false).More;
        Assert.Equal(Convert.ToHexString(proto), Convert.ToHexString(json));
        return proto;
    }

    private static SpanMoreSample Kept(SpanMoreSample sent) => SpanMoreSample.Of(MoreOf(sent));

    private static readonly SpanMoreSample Ordinary = new()
    {
        Status = "The bank did not answer in 280 ms",
        Events =
        [
            new Event(8_100_000, "retry.scheduled", ("retry.attempt", 1), ("retry.delay_ms", 40L), ("why", "Банк не ответил 🚀"), ("last", false), ("share", 0.25), ("none", null),
                      ("hosts", new object?[] { "a", 2, null, new object?[] { true } }), ("bank", new (string, object?)[] { ("name", "b"), ("codes", Array.Empty<object?>()) })),
            SpanMoreSample.Exception(291_300_000, "System.TimeoutException", "The bank did not answer in 280 ms", "   at Shop.Bank.ChargeAsync()\n   at Shop.Orders.PayAsync()\n"),
            new Event(null, "without a time"),
            new Event(-5, ""),
        ],
        Links         = [new Link(new TraceId(1, 2), new SpanId(3), ("messaging.operation", "publish")), new Link(new TraceId(ulong.MaxValue, 0), new SpanId(1UL << 63))],
        DroppedEvents = 12,
        DroppedLinks  = 3,
    };

    [Fact]
    public void All_that_a_span_is_sent_with_is_handed_on()
    {
        Assert.Equal(Convert.ToHexString(Ordinary.Bytes()), Convert.ToHexString(MoreOf(Ordinary)));
        foreach (int seed in Enumerable.Range(1, 20)) Assert.Equal(Convert.ToHexString(Ordinary.Bytes()), Convert.ToHexString(MoreOf(Ordinary, new Random(seed))));
    }

    /// <summary>One of its parts at a time, so that none is there only because another is.</summary>
    [Fact]
    public void A_span_with_one_part_of_it_has_that_one()
    {
        SpanMoreSample[] each =
        [
            new(), new() { Status = Ordinary.Status }, new() { Events = [Ordinary.Events[2]] }, new() { Links = [Ordinary.Links[1]] },
            new() { DroppedEvents = 1 }, new() { DroppedLinks = uint.MaxValue },
        ];
        foreach (var sent in each) Assert.Equal(Convert.ToHexString(sent.Bytes()), Convert.ToHexString(MoreOf(sent)));
        Assert.Empty(MoreOf(each[0]));
        Assert.Empty(MoreOf(new() { Status = "" }));
    }

    /// <summary>What one span has is not the next one's: the parsers keep one builder a thread.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Spans_of_one_request_have_each_their_own(bool isProto)
    {
        SpanMoreSample[] sent = [Ordinary, new(), new() { Status = "no" }, new() { Events = [new Event(1, "one")] }, new(), Ordinary, new() { Links = [Ordinary.Links[0]] }, new() { DroppedLinks = 2 }, new()];
        var sink = new CapturingSpanSink();
        if (isProto) OtlpTraceProtoParser.Parse(Of([.. sent.Select(static s => Proto(s))]), sink);
        else OtlpTraceStreamParser.Parse(Encoding.UTF8.GetBytes($"{{\"resourceSpans\":[{string.Join(',', sent.Select(static s => Json(s)["{\"resourceSpans\":[".Length..^2]))}]}}"), sink);
        Assert.Equal(sent.Select(static s => Convert.ToHexString(s.Bytes())), sink.Spans.Select(static s => Convert.ToHexString(s.More)));
    }

    // ── At random, within the bounds and beyond them ──────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Whatever_a_span_is_sent_with_as_much_is_kept_as_there_is_room_for(int seed)
    {
        var rng = new Random(seed);
        int whole = 0, cut = 0, left = 0;
        for (int round = 0; round < 250; round++)
        {
            var sent = SpanMoreSample.Next(rng);
            sent.LeftOutEvents = sent.LeftOutLinks = 0;
            for (int more = rng.Next(6) == 0 ? rng.Next(300) : 0; more > 0; more--)
                sent.Events.Insert(rng.Next(sent.Events.Count + 1), rng.Next(9) == 0
                    ? SpanMoreSample.Exception(more, "T", new string('m', rng.Next(600)), string.Concat(Enumerable.Repeat("   at Shop.Orders.RunAsync()\n", rng.Next(12) == 0 ? rng.Next(4_000) : rng.Next(40))))
                    : new Event(more, "e", ("text", new string('ы', rng.Next(30) == 0 ? rng.Next(40_000) : rng.Next(200)))));
            if (rng.Next(8) == 0) sent.Events.Add(SpanMoreSample.Exception(9, "T", "m", string.Concat(Enumerable.Repeat(Frame, rng.Next(500, 3_000)))));
            for (int more = rng.Next(8) == 0 ? rng.Next(300) : 0; more > 0; more--)
                sent.Links.Add(new Link(new TraceId(7, (ulong)more), new SpanId((ulong)more), ("text", new string('l', rng.Next(300)))));

            byte[] bytes = MoreOf(sent, rng);
            var    kept  = SpanMoreSample.Of(bytes);
            Assert.InRange(bytes.Length, 0, SpanMoreBuilder.MaxBytes);
            Assert.Equal((sent.DroppedEvents, sent.DroppedLinks), (kept.DroppedEvents, kept.DroppedLinks));
            Assert.Equal((sent.Events.Count, sent.Links.Count), (kept.Events.Count + (int)kept.LeftOutEvents, kept.Links.Count + (int)kept.LeftOutLinks));
            AssertStartOf(sent.Status, kept.Status);

            // The events that are kept are some of them in their order, each with all its attributes.
            int at = 0;
            foreach (var e in kept.Events)
            {
                while (!IsOf(sent.Events[at], e)) at++;
                AssertSame(sent.Events[at++], e);
            }
            // Links are the first ones, each with all of its attributes or none, and nobody without them before one with.
            Assert.Equal(sent.Links.Take(kept.Links.Count).Select(static l => (l.Trace, l.Span)), kept.Links.Select(static l => (l.Trace, l.Span)));
            for (int i = 0; i < kept.Links.Count; i++)
                if (kept.Links[i].Attributes.Length > 0) Assert.Equal(sent.Links[i].Attributes.Select(static a => (a.Key, Said(a.Value))), kept.Links[i].Attributes.Select(static a => (a.Key, Said(a.Value))));

            // An exception is left out only when those before it have the room, or the places.
            var exceptions = sent.Events.Where(static e => e.Name == "exception").ToList();
            int keptOfThem = kept.Events.Count(static e => e.Name == "exception");
            if (keptOfThem < exceptions.Count) Assert.True(kept.Events.Count == SpanMoreBuilder.MaxEvents || bytes.Length > SpanMoreBuilder.EventsRoom - SpanMoreBuilder.RoomOfAnException, $"round {round}");

            if (kept.LeftOutEvents + kept.LeftOutLinks > 0) left++;
            else if (Convert.ToHexString(bytes) == Convert.ToHexString(sent.Bytes())) whole++;
            else cut++;
        }
        Assert.True(whole > 120 && cut > 10 && left > 20, $"{whole} whole, {cut} cut, {left} with some left out");

        static bool IsOf(Event sent, Event kept) =>
            sent.At == kept.At && sent.Attributes.Length == kept.Attributes.Length && IsStartOf(sent.Name, kept.Name)
            && sent.Attributes.Zip(kept.Attributes).All(static pair => pair.First.Key == pair.Second.Key && (pair.First.Value is string s ? pair.Second.Value is string k && IsStartOf(s, k) : Said(pair.First.Value) == Said(pair.Second.Value)));

        static void AssertSame(Event sent, Event kept)
        {
            AssertStartOf(sent.Name, kept.Name);
            foreach (var (s, k) in sent.Attributes.Zip(kept.Attributes))
                if (s.Value is string text) AssertStartOf(text, (string)k.Value!);
        }
    }

    private static string Said(object? value) => SpanMoreSample.Said(value);

    private const string Mark = "… [truncated by Ameto server: kept ";

    private static bool IsStartOf(string? sent, string? kept) =>
        sent == kept || (sent is not null && kept is not null && kept.LastIndexOf(Mark, StringComparison.Ordinal) is >= 0 and var at && sent.StartsWith(kept[..at], StringComparison.Ordinal));

    /// <summary>All of it, or its start and the mark, which says how much that is, and of how much.</summary>
    private static void AssertStartOf(string? sent, string? kept)
    {
        if (string.IsNullOrEmpty(sent)) { Assert.True(string.IsNullOrEmpty(kept)); return; }
        if (sent == kept) return;
        Assert.True(IsStartOf(sent, kept));
        int start = Encoding.UTF8.GetByteCount(kept!.AsSpan(0, kept.LastIndexOf(Mark, StringComparison.Ordinal)));
        Assert.EndsWith($"{Mark}{start} of {Encoding.UTF8.GetByteCount(sent)} B; limit 64 KB a span]", kept);
        Assert.InRange(Encoding.UTF8.GetByteCount(kept), 1, Math.Max(SpanMoreBuilder.EventsRoom, SpanMoreBuilder.StatusRoom));
    }

    // ── The bounds one by one ─────────────────────────────────────────────────

    private static readonly string Frame = "   at Shop.Orders.RunAsync(CancellationToken ct)\n";

    private static Event Small(int i) => new(i, "e" + i, ("n", i));

    [Fact]
    public void Of_two_hundred_events_the_first_are_kept_and_the_exception_at_the_end()
    {
        var kept = Kept(new() { Events = [.. Enumerable.Range(0, 200).Select(Small), SpanMoreSample.Exception(500, "T", "m", Frame)] });
        Assert.Equal((SpanMoreBuilder.MaxEvents, 73L), (kept.Events.Count, kept.LeftOutEvents));
        Assert.Equal([.. Enumerable.Range(0, 127).Select(static i => "e" + i), "exception"], kept.Events.Select(static e => e.Name));

        // Wherever it is, and none makes room for another exception.
        kept = Kept(new() { Events = [SpanMoreSample.Exception(500, "T", "m", Frame), .. Enumerable.Range(0, 200).Select(Small)] });
        Assert.Equal(["exception", .. Enumerable.Range(0, 127).Select(static i => "e" + i)], kept.Events.Select(static e => e.Name));
        kept = Kept(new() { Events = [Small(0), .. Enumerable.Range(1, 200).Select(static i => SpanMoreSample.Exception(i, "T", "m", Frame)), Small(1)] });
        Assert.Equal((128, 74L), (kept.Events.Count, kept.LeftOutEvents));
        Assert.Equal(Enumerable.Range(1, 128).Select(static i => (long?)i), kept.Events.Select(static e => e.At));
    }

    [Fact]
    public void A_stack_trace_that_is_too_long_costs_neither_the_type_nor_the_message()
    {
        string stack = string.Concat(Enumerable.Repeat(Frame, 6_000));
        var kept = Kept(new() { Status = "failed", Events = [Small(1), SpanMoreSample.Exception(5, "System.TimeoutException", "The bank did not answer", stack), Small(2)] });
        Assert.Equal(("failed", 2, 1L), (kept.Status, kept.Events.Count, kept.LeftOutEvents));       // it took all the room there was
        var of = kept.Events[1].Attributes;
        Assert.Equal(("System.TimeoutException", "The bank did not answer"), (of[0].Value, of[1].Value));
        string cut = (string)of[2].Value!;
        AssertStartOf(stack, cut);
        Assert.InRange(cut.Length, SpanMoreBuilder.EventsRoom - 300, SpanMoreBuilder.EventsRoom);
        Assert.EndsWith(Frame, cut[..cut.IndexOf(Mark, StringComparison.Ordinal)]);                   // on a whole frame

        // Two texts that are too long share the room; one that is not has all it needs.
        kept = Kept(new() { Events = [SpanMoreSample.Exception(5, "T", new string('m', 100_000), stack)] });
        of   = kept.Events[0].Attributes;
        int message = ((string)of[1].Value!).Length, trace = ((string)of[2].Value!).Length;
        Assert.Equal("T", of[0].Value);
        Assert.InRange(message, SpanMoreBuilder.EventsRoom / 2 - 200, SpanMoreBuilder.EventsRoom / 2);
        Assert.InRange(trace, SpanMoreBuilder.EventsRoom / 2 - 300, SpanMoreBuilder.EventsRoom / 2);
        kept = Kept(new() { Events = [SpanMoreSample.Exception(5, "T", new string('m', 5_000), stack)] });
        Assert.Equal(new string('m', 5_000), kept.Events[0].Attributes[1].Value);
        Assert.InRange(((string)kept.Events[0].Attributes[2].Value!).Length, SpanMoreBuilder.EventsRoom - 5_400, SpanMoreBuilder.EventsRoom - 5_000);
        kept = Kept(new() { Events = [new Event(5, "exception", ("exception.stacktrace", stack), ("exception.message", new string('m', 5_000)))] });      // whichever comes first
        Assert.InRange(((string)kept.Events[0].Attributes[0].Value!).Length, SpanMoreBuilder.EventsRoom - 5_400, SpanMoreBuilder.EventsRoom - 5_000);
    }

    /// <summary>The last of the other events make room for an exception, no more of them than it takes: until it has sixteen kilobytes, or all it needs.</summary>
    [Fact]
    public void An_exception_finds_room_where_other_events_have_it_all()
    {
        Event Big(int i) => new(i, "big", ("text", new string('b', 3_990)));                         // eleven of them fit
        Event Few(int i) => new(i, "e", ("text", new string('b', 400)));                             // 421 bytes, and a hundred and seven fit
        string stack = string.Concat(Enumerable.Repeat(Frame, 700));
        var kept = Kept(new() { Events = [.. Enumerable.Range(0, 12).Select(Big), SpanMoreSample.Exception(100, "T", "m", stack), SpanMoreSample.Exception(101, "U", "m", Frame)] });
        Assert.Equal([0L, 1, 2, 3, 4, 5, 100, 101], kept.Events.Select(static e => e.At!.Value));
        Assert.Equal(6, kept.LeftOutEvents);
        Assert.InRange(((string)kept.Events[6].Attributes[2].Value!).Length, SpanMoreBuilder.RoomOfAnException - 400, SpanMoreBuilder.RoomOfAnException + 4_096);
        Assert.Equal(Frame, kept.Events[7].Attributes[2].Value);

        // No more of them than it takes, whatever they weigh.
        kept = Kept(new() { Events = [.. Enumerable.Range(0, 107).Select(Few), SpanMoreSample.Exception(200, "T", "m", stack)] });
        Assert.Equal((SpanMoreBuilder.EventsRoom - SpanMoreBuilder.RoomOfAnException) / 421, kept.Events.Count - 1);

        // One that needs little takes little.
        kept = Kept(new() { Events = [.. Enumerable.Range(0, 11).Select(Big), SpanMoreSample.Exception(100, "T", "m", new string('s', 1_000))] });
        Assert.Equal((11, 1L), (kept.Events.Count, kept.LeftOutEvents));
        // And exceptions do not make room for one another: this one has less than is worth cutting to.
        Event[] exceptions = [.. Enumerable.Range(0, 11).Select(static i => SpanMoreSample.Exception(i, "T", "m", new string('s', 3_900)))];
        kept = Kept(new() { Events = [.. exceptions, SpanMoreSample.Exception(100, "T", "m", new string('s', 3_900))] });
        Assert.Equal((11, 1L), (kept.Events.Count, kept.LeftOutEvents));
        Assert.DoesNotContain(kept.Events, static e => e.At == 100);
        // Of one that is no longer than that the others leave as many as it needs, little as they have.
        kept = Kept(new() { Events = [.. exceptions, Few(20), Few(21), SpanMoreSample.Exception(100, "T", "m", new string('s', 500))] });
        Assert.Equal((13, 1L), (kept.Events.Count, kept.LeftOutEvents));
        Assert.Equal([20L, 100], kept.Events[11..].Select(static e => e.At!.Value));

        // What those had that have left is not there to be had again: the texts of the last one would not fit into what is, so it keeps its own three.
        Event wide = new(203, "exception", [("exception.type", "T"), ("exception.stacktrace", Frame), .. Enumerable.Range(0, 40).Select(static i => ("local." + i, (object?)new string('v', 400)))]);
        kept = Kept(new() { Events = [.. Enumerable.Range(0, 107).Select(Few), SpanMoreSample.Exception(200, "T", "m", stack), SpanMoreSample.Exception(201, "T", "m", stack), SpanMoreSample.Exception(202, "T", "m", new string('s', 7_000)), wide] });
        Assert.Equal([200L, 201, 202, 203], kept.Events[^4..].Select(static e => e.At!.Value));
        Assert.Equal([("exception.type", (object?)"T"), ("exception.stacktrace", Frame)], kept.Events[^1].Attributes);
        Assert.InRange(kept.Events.Count, 4 + 10, 4 + 13);
    }

    /// <summary>
    /// One with so much else that it would not fit, however short its texts were cut, keeps the three that make it an exception; and the others make room for no more than
    /// those take.
    /// </summary>
    [Fact]
    public void An_exception_with_much_besides_keeps_its_type_its_message_and_its_stack()
    {
        (string, object?)[] own = [("exception.type", "T"), ("exception.message", "m"), ("exception.stacktrace", Frame)];
        object? frames = Enumerable.Range(0, 9_000).Select(static i => (object?)("frame " + i)).ToArray();
        Event wide = new(500, "exception", [("first", 1), own[0], ("exception.frames", frames), own[1], ("exception.type", "another"), own[2]]);
        Event many = new(500, "exception", [.. own, .. Enumerable.Range(0, 200).Select(static i => ("local." + i, (object?)new string('v', 300)))]);
        Event[] others = [.. Enumerable.Range(0, 107).Select(static i => new Event(i, "e", ("text", new string('b', 400))))];       // which have all the room there is
        Event[] exceptions = [.. Enumerable.Range(0, 11).Select(static i => SpanMoreSample.Exception(i, "T", "m", new string('s', 3_900)))];      // all but a kilobyte
        foreach (var exception in new[] { wide, many })
        {
            var kept = Kept(new() { Events = [exception, Small(501)] });
            Assert.Equal((2, 0L), (kept.Events.Count, kept.LeftOutEvents));
            Assert.Equal(own, kept.Events[0].Attributes);
            kept = Kept(new() { Events = [.. others[..100], exception, Small(501)] });
            Assert.Equal((102, 0L), (kept.Events.Count, kept.LeftOutEvents));
            Assert.Equal(own, kept.Events[100].Attributes);
            kept = Kept(new() { Events = [.. others, exception] });
            Assert.Equal((107, 1L), (kept.Events.Count, kept.LeftOutEvents));
            Assert.Equal(own, kept.Events[106].Attributes);

            // Exceptions have left it less than an event is cut to; it needs less than that.
            kept = Kept(new() { Events = [.. exceptions, exception] });
            Assert.Equal((12, 0L), (kept.Events.Count, kept.LeftOutEvents));
            Assert.Equal(own, kept.Events[11].Attributes);
        }

        // Nor is it cut to as little as that where its texts would fit then: it is reduced.
        Event noted = new(500, "exception", [.. own, ("note", new string('n', 2_000))]);
        var last = Kept(new() { Events = [.. exceptions, noted] });
        Assert.Equal((12, 0L), (last.Events.Count, last.LeftOutEvents));
        Assert.Equal(own, last.Events[11].Attributes);
        Assert.Equal(noted.Attributes, Kept(new() { Events = [.. exceptions[..10], noted] }).Events[10].Attributes);

        // They are cut as they are of any other. What is no text is not one of the three.
        string stack = string.Concat(Enumerable.Repeat(Frame, 6_000));
        var of = Kept(new() { Events = [new Event(1, "exception", ("exception.frames", frames), ("exception.stacktrace", stack), ("exception.type", "T"))] }).Events.Single().Attributes;
        Assert.Equal(["exception.stacktrace", "exception.type"], of.Select(static a => a.Key));
        AssertStartOf(stack, (string)of[0].Value!);
        Assert.InRange(((string)of[0].Value!).Length, SpanMoreBuilder.EventsRoom - 400, SpanMoreBuilder.EventsRoom);
        of = Kept(new() { Events = [new Event(1, "exception", ("exception.message", frames), ("exception.message", "late"), ("exception.type", "T"))] }).Events.Single().Attributes;
        Assert.Equal([("exception.type", (object?)"T")], of);
        Assert.Empty(Kept(new() { Events = [new Event(1, "exception", ("exception.frames", frames))] }).Events.Single().Attributes);
    }

    /// <summary>But where its texts fit cut, it has all that it came with: in half the room there is no place for so many of them, and there is all of it.</summary>
    [Fact]
    public void An_exception_whose_texts_fit_cut_has_all_its_attributes()
    {
        (string, object?)[] many = [.. Enumerable.Range(0, 140).Select(static i => ("local." + i, (object?)new string('v', 400)))];
        (string, object?)[] own  = [("exception.type", "T"), ("retry", 3L), ("exception.stacktrace", string.Concat(Enumerable.Repeat(Frame, 1_500))), ("user", "u")];
        foreach (var sent in new[] { many, own })
        {
            var kept = Kept(new() { Events = [new Event(1, "exception", sent)] }).Events.Single().Attributes;
            Assert.Equal(sent.Select(static a => a.Item1), kept.Select(static a => a.Key));
            foreach (var ((_, whole), (_, value)) in sent.Zip(kept))
            {
                if (whole is string { Length: > 300 } text) AssertStartOf(text, (string)value!);
                else                                        Assert.Equal(whole, value);
            }
        }
    }

    /// <summary>Nor does anybody leave for an exception that is left out itself.</summary>
    [Fact]
    public void No_event_makes_room_for_an_exception_that_would_not_fit_then_either()
    {
        Event[] exceptions = [.. Enumerable.Range(0, 11).Select(static i => SpanMoreSample.Exception(i, "T", "m", new string('s', 3_900)))];
        var kept = Kept(new() { Events = [.. Enumerable.Range(20, 10).Select(Small), .. exceptions, SpanMoreSample.Exception(100, "T", "m", new string('s', 3_900))] });
        Assert.Equal((21, 1L), (kept.Events.Count, kept.LeftOutEvents));
        Assert.DoesNotContain(kept.Events, static e => e.At == 100);
        // Nor where the places are all taken by exceptions.
        kept = Kept(new() { Events = [.. Enumerable.Range(0, 128).Select(static i => SpanMoreSample.Exception(i, "T", "m", "")), SpanMoreSample.Exception(200, "T", "m", "")] });
        Assert.Equal((128, 1L), (kept.Events.Count, kept.LeftOutEvents));
    }

    [Fact]
    public void An_event_that_is_not_long_for_its_texts_is_left_out_whole()
    {
        var kept = Kept(new() { Events = [new Event(1, "wide", [.. Enumerable.Range(0, 10_000).Select(static i => ("key." + i, (object?)i))]), Small(2)] });
        Assert.Equal((1, 1L, "e2"), (kept.Events.Count, kept.LeftOutEvents, kept.Events[0].Name));
        kept = Kept(new() { Events = [new Event(1, "wide", [.. Enumerable.Range(0, 400).Select(static i => ("key." + i, (object?)new string('v', 300)))]), Small(2)] });     // 400 texts of a stump each
        Assert.Equal((1, 1L, "e2"), (kept.Events.Count, kept.LeftOutEvents, kept.Events[0].Name));

        // Every text of it keeps 256 bytes with its mark, or the event is not kept.
        static Event Texts(int n) => new(1, "texts", [.. Enumerable.Range(0, n).Select(static i => ("k" + i, (object?)new string('v', 300)))]);
        Assert.All(Kept(new() { Events = [Texts(165)] }).Events.Single().Attributes, static a => Assert.InRange(((string)a.Value!).Length, SpanMoreBuilder.LeastText - 2, SpanMoreBuilder.LeastText + 12));
        kept = Kept(new() { Events = [Texts(175), Small(2)] });
        Assert.Equal((1, 1L, "e2"), (kept.Events.Count, kept.LeftOutEvents, kept.Events[0].Name));

        // A name is a text as another.
        kept = Kept(new() { Events = [new Event(1, new string('n', 100_000), ("k", "v"))] });
        AssertStartOf(new string('n', 100_000), kept.Events[0].Name);
        Assert.Equal([("k", (object?)"v")], kept.Events[0].Attributes);
    }

    [Fact]
    public void Links_keep_their_ids_when_there_is_no_room_for_their_attributes()
    {
        var sent = Enumerable.Range(1, 200).Select(static i => new Link(new TraceId(9, (ulong)i), new SpanId((ulong)i), ("text", new string('l', 500)))).ToList();
        var kept = Kept(new() { Links = sent });
        Assert.Equal((SpanMoreBuilder.MaxLinks, 72L), (kept.Links.Count, kept.LeftOutLinks));
        Assert.Equal(sent.Take(128).Select(static l => (l.Trace, l.Span)), kept.Links.Select(static l => (l.Trace, l.Span)));
        int with = kept.Links.Count(static l => l.Attributes.Length > 0);
        Assert.InRange(with, 14, 17);                                                                // 12 KB, of which 128 times 29 bytes are the links' own
        Assert.All(kept.Links.Take(with), static l => Assert.Equal(new string('l', 500), l.Attributes[0].Value));
    }

    [Fact]
    public void The_text_of_a_status_has_a_room_of_its_own()
    {
        string text = string.Concat(Enumerable.Repeat("no answer from the bank\n", 4_000));
        var kept = Kept(new() { Status = text });
        AssertStartOf(text, kept.Status);
        Assert.InRange(Encoding.UTF8.GetByteCount(kept.Status!), SpanMoreBuilder.StatusRoom - 100, SpanMoreBuilder.StatusRoom);
        text = new string('s', SpanMoreBuilder.StatusRoom);
        Assert.Equal(text, Kept(new() { Status = text }).Status);
    }

    /// <summary>Everything at once and at its most. No span weighs more than this, wherever it is held.</summary>
    [Fact]
    public void There_is_a_most_to_what_a_span_has_of_it()
    {
        Assert.Equal(64 * 1024, SpanMoreBuilder.MaxBytes);
        byte[] bytes = MoreOf(new()
        {
            Status        = new string('s', 100_000),
            Events        = [.. Enumerable.Range(0, 300).Select(static i => new Event(long.MaxValue / 8 + i, new string('n', 200), ("a", new string('t', 400)))), SpanMoreSample.Exception(1, "T", "m", new string('x', 200_000))],
            Links         = [.. Enumerable.Range(1, 300).Select(static i => new Link(new TraceId(9, (ulong)i), new SpanId((ulong)i), ("text", new string('l', 60))))],
            DroppedEvents = uint.MaxValue, DroppedLinks = uint.MaxValue,
        });
        Assert.InRange(bytes.Length, SpanMoreBuilder.MaxBytes - 1_500, SpanMoreBuilder.MaxBytes);
    }

    // ── What is not as it should be ───────────────────────────────────────────

    /// <summary>None of it was looked at while nobody read it: a request is not refused for it now, and the span has the rest of what it was sent with.</summary>
    [Theory]
    [InlineData("""{ "events": 5, "links": {}, "status": 7 }""", null, 0, 0, 0)]
    [InlineData("""{ "events": null, "links": null, "status": null, "droppedEventsCount": null }""", null, 0, 0, 0)]
    [InlineData("""{ "events": { "name": "a" }, "links": "none", "status": { "message": 5, "code": 2 } }""", null, 0, 0, 0)]
    [InlineData("""{ "events": [5, null, "x", [], { "name": "one" }, [[{}]]], "links": [[], 5] }""", null, 1, 0, 0)]
    [InlineData("""{ "events": [{}, { "timeUnixNano": {}, "name": [1], "attributes": {} }, { "timeUnixNano": "no", "name": 7, "attributes": [5, {}, { "value": {} }] }] }""", null, 3, 0, 0)]
    [InlineData("""{ "links": [{}, { "traceId": "0102", "spanId": "0102030405060708" }, { "traceId": 5, "spanId": {} }, { "traceId": "0102030405060708090a0b0c0d0e0f10", "spanId": "010203040506070g" }] }""", null, 0, 0, 4)]
    [InlineData("""{ "links": [{ "traceId": "0102030405060708090A0B0C0D0E0F10", "spanId": "0102030405060708", "attributes": 5 }], "status": { "message": null, "message": "no" } }""", "no", 0, 1, 0)]
    [InlineData("""{ "links": [{ "traceId": "0102030405060708090a0b0c0d0e0f10", "traceId": "0a0b", "spanId": "0102030405060708" }, { "traceId": "0102030405060708090a0b0c0d0e0f10", "spanId": "0102030405060708", "spanId": "0a" }] }""", null, 0, 0, 2)]
    [InlineData("""{ "droppedEventsCount": [1], "droppedLinksCount": { "a": 1 }, "status": [1] }""", null, 0, 0, 0)]
    [InlineData("""{ "droppedEventsCount": -5, "droppedLinksCount": "-7", "status": { "message": "" } }""", null, 0, 0, 0)]
    public void What_is_not_of_its_kind_in_json_is_passed_by(string members, string? status, int events, int links, int leftOut)
    {
        foreach (string json in WithMembers(members))
        {
            var kept = SpanMoreSample.Of(Read(Encoding.UTF8.GetBytes(json), isProto: false).More);
            Assert.Equal((status, events, links, 0L, (long)leftOut, 0L, 0L), (kept.Status, kept.Events.Count, kept.Links.Count, kept.LeftOutEvents, kept.LeftOutLinks, kept.DroppedEvents, kept.DroppedLinks));
            Assert.All(kept.Events, static e => Assert.Equal((null, 0), (e.At, e.Attributes.Length)));
        }
    }

    [Theory]
    [InlineData("""{ "attributes": {}, "name": "late" }""")]
    [InlineData("""{ "attributes": { "name": "early", "attributes": [{ "key": "a", "value": { "stringValue": "b" } }] }, "name": "late" }""")]
    [InlineData("""{ "attributes": "none", "timeUnixNano": [{}], "name": "late" }""")]
    [InlineData("""{ "attributes": [[], 5, { "key": {}, "value": [] }], "name": "late" }""")]
    public void What_comes_after_it_in_json_is_read(string sent)
    {
        foreach (string json in WithMembers($$"""{ "events": [{{sent}}, { "name": "next" }], "status": { "message": "no" } }"""))
        {
            var kept = SpanMoreSample.Of(Read(Encoding.UTF8.GetBytes(json), isProto: false).More);
            Assert.Equal("no", kept.Status);
            Assert.Equal([(null, "late", 0), (null, "next", 0)], kept.Events.Select(static e => (e.At, e.Name, e.Attributes.Length)));
        }
    }

    /// <summary>A request with one span that has these members too: behind those every span has, and in front of them.</summary>
    private static string[] WithMembers(string members)
    {
        const string End = "]}]}]}";
        string span = Json(new())[(JsonOf().Length - End.Length)..^End.Length];
        return [JsonOf(span[..^1] + "," + members.Trim()[1..^1] + "}"), JsonOf("{" + members.Trim()[1..^1] + "," + span[1..])];
    }

    [Fact]
    public void A_link_in_protobuf_whose_ids_are_none_is_counted()
    {
        byte[] whole = Proto(new());
        byte[] ids   = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
        byte[] span  = [.. In(1, ids), .. In(2, ids[..8]), .. Text(5, "op"), .. Fixed(7, Start), .. Fixed(8, Start + 5_000_000), .. In(9, ProtoAttribute(("http.request.method", "GET"))),
                        .. In(13, [.. In(1, ids[..8]), .. In(2, ids[..8])]), .. In(13, [.. In(1, ids), .. In(2, ids)]), .. In(13, []), .. In(13, [.. In(1, ids), .. In(2, ids[8..])])];
        var kept = SpanMoreSample.Of(Read(Request(span), isProto: true).More);
        Assert.Equal((1, 3L), (kept.Links.Count, kept.LeftOutLinks));
        Assert.Equal((TraceId.Parse(ids), SpanId.Parse(ids.AsSpan(8))), (kept.Links[0].Trace, kept.Links[0].Span));
        Assert.Empty(Read(whole, isProto: true).More);
    }

    /// <summary>
    /// Nobody looked into an event or a link before either was kept, and a span was taken whatever was in them. It still is: one that cannot be read is left out by itself. Only a
    /// request that has many of them is refused, with the spans in front of the last of those handed on, as they are of any that breaks off.
    /// </summary>
    [Fact]
    public void An_event_or_a_link_in_protobuf_that_cannot_be_read_costs_itself_alone()
    {
        static byte[] Deep(int levels)
        {
            byte[] value = Text(1, "x");
            for (int i = 0; i < levels; i++) value = i % 2 == 0 ? In(5, In(1, value)) : In(6, In(1, [.. Text(1, "k"), .. In(2, value)]));
            return value;
        }
        static byte[] With(byte[] value) => [.. Text(2, "deep"), .. In(3, [.. Text(1, "k"), .. In(2, value)])];
        byte[] ids = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16], torn = [0x12, 0x7F, 0x01];
        byte[] Span(params byte[][] more) =>
            [.. In(1, ids), .. In(2, ids[..8]), .. Text(5, "op"), .. Fixed(7, Start), .. Fixed(8, Start + 5_000_000), .. In(9, ProtoAttribute(("http.request.method", "GET"))), .. Of([.. more])];

        byte[] span = Span(In(11, With(Deep(64))), In(11, torn), In(11, With(Deep(65))), In(11, With(Deep(64))), In(11, [0x33]), In(11, [0x12, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F]), In(11, [0x12, 0xFF, 0xFF, 0xFF, 0xFF, 0x07]),
                           In(13, [0x0A, 0x7F]), In(13, [.. In(1, ids), .. In(2, ids[..8]), .. In(4, [.. Text(1, "k"), .. In(2, Deep(65))])]), In(13, [.. In(1, ids), .. In(2, ids[..8])]),
                           In(11, Text(2, "last")), In(15, Text(2, "no")));
        var kept = SpanMoreSample.Of(Read(Request(span), isProto: true).More);
        Assert.Equal(("no", 5L, 2L), (kept.Status, kept.LeftOutEvents, kept.LeftOutLinks));
        Assert.Equal(["deep", "deep", "last"], kept.Events.Select(static e => e.Name));
        Assert.Equal(SpanMoreSample.Said(kept.Events[0].Attributes[0].Value), SpanMoreSample.Said(kept.Events[1].Attributes[0].Value));
        Assert.Empty(Assert.Single(kept.Links).Attributes);

        var sink = new CapturingSpanSink();
        byte[][] some = [.. Enumerable.Repeat(In(11, torn), OtlpTraceProtoParser.MostUnreadable / 2)];
        OtlpTraceProtoParser.Parse(Request(Span(some), Span(some), Span()), sink);
        Assert.Equal([OtlpTraceProtoParser.MostUnreadable / 2, OtlpTraceProtoParser.MostUnreadable / 2, 0], sink.Spans.Select(static s => (int)SpanMoreSample.Of(s.More).LeftOutEvents));
        OtlpTraceProtoParser.Parse(Request(Span(some), Span(some)), sink);       // it is counted anew for each
        Assert.Equal(5, sink.Spans.Count);
        Assert.Throws<InvalidDataException>(() => OtlpTraceProtoParser.Parse(Request(Span(some), Span(), Span([.. some, In(13, torn)]), Span()), sink));
        Assert.Equal(7, sink.Spans.Count);
    }

    /// <summary>A message in parts is one message, by the rules of either format: what the last of them does not say, an earlier one does.</summary>
    [Fact]
    public void A_status_in_two_parts_is_both()
    {
        const string End = "]}]}]}";
        string json = Json(new())[(JsonOf().Length - End.Length)..^(End.Length + 1)] + ",\"status\":{\"message\":\"no\",\"code\":1},\"status\":{\"code\":2}}";
        byte[] ids  = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
        byte[] span = [.. In(1, ids), .. In(2, ids[..8]), .. Text(5, "op"), .. Fixed(7, Start), .. Fixed(8, Start + 5_000_000), .. In(9, ProtoAttribute(("http.request.method", "GET"))),
                       .. In(15, [.. Text(2, "no"), .. Count(3, 1)]), .. In(15, Count(3, 2))];
        foreach (var read in new[] { Read(Request(span), isProto: true), Read(Encoding.UTF8.GetBytes(JsonOf(json)), isProto: false) })
            Assert.Equal((SpanStatusCode.Error, "no"), (read.Status, SpanMoreSample.Of(read.More).Status));
    }

    /// <summary>Protobuf has text that is not UTF-8. It is stored as text: what a page shows of it is what is in the file.</summary>
    [Fact]
    public void Text_in_protobuf_that_is_not_utf8_is_made_text()
    {
        byte[] bad  = [(byte)'a', 0xFF, (byte)'b', 0xC3];
        byte[] ids  = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
        byte[] span = [.. In(1, ids), .. In(2, ids[..8]), .. Text(5, "op"), .. Fixed(7, Start), .. Fixed(8, Start + 5_000_000), .. In(9, ProtoAttribute(("http.request.method", "GET"))),
                       .. In(15, In(2, bad)), .. In(11, [.. In(2, bad), .. In(3, [.. In(1, bad), .. In(2, In(1, bad))])])];
        byte[] more = Read(Request(span), isProto: true).More;
        var    kept = SpanMoreSample.Of(more);
        Assert.Equal(("a\uFFFDb\uFFFD", "a\uFFFDb\uFFFD"), (kept.Status, kept.Events[0].Name));
        Assert.Equal([("a\uFFFDb\uFFFD", (object?)"a\uFFFDb\uFFFD")], kept.Events[0].Attributes);
        Assert.Equal(Convert.ToHexString(kept.Bytes()), Convert.ToHexString(more));
    }

    // ── What it costs ─────────────────────────────────────────────────────────

    private sealed class DiscardingSink : ISpanSink
    {
        public long More;
        public int InternService(ReadOnlySpan<byte> serviceUtf8) => 0;
        public bool TryIngestRaw(TraceId traceId, SpanId spanId, SpanId parentSpanId, long startTimeUnixNano,
            long durationNanos, ReadOnlySpan<byte> nameUtf8, int serviceIdx, ReadOnlySpan<byte> serviceUtf8,
            SpanKind kind, SpanStatusCode status, short httpStatusCode, ReadOnlySpan<byte> msgpackAttributes, int resourceBytes, ReadOnlySpan<byte> more)
        {
            More += more.Length;
            return true;
        }
        public void EndBatch() { }
    }

    /// <summary>As the parsers cost nothing else on the way in, for spans with an exception, events and links, and for one of a stack trace that is cut.</summary>
    [Fact]
    public void Nothing_is_allocated_for_it()
    {
        var spans = Enumerable.Range(0, 100).Select(static i => i % 3 == 0 ? Ordinary : new SpanMoreSample { Events = [Small(i)] }).ToList();
        byte[] proto = Of([.. spans.Select(static s => Proto(s))]);
        byte[] json  = Encoding.UTF8.GetBytes($"{{\"resourceSpans\":[{string.Join(',', spans.Select(static s => Json(s)["{\"resourceSpans\":[".Length..^2]))}]}}");
        var sink = new DiscardingSink();
        for (int i = 0; i < 10; i++) { OtlpTraceProtoParser.Parse(proto, sink); OtlpTraceStreamParser.Parse(json, sink); }
        Assert.Equal(20L * spans.Sum(static s => s.Bytes().Length), sink.More);

        Assert.InRange(AllocationWindows.Measure(200, _ => OtlpTraceProtoParser.Parse(proto, sink)).Fewest, 0, 199);
        Assert.InRange(AllocationWindows.Measure(200, _ => OtlpTraceStreamParser.Parse(json, sink)).Fewest, 0, 199);
    }
}
