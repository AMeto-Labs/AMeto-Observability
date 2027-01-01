using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Ingestion;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Microsoft.Extensions.Logging.Abstractions;
using Event = Ameto.Testing.SpanMoreSample.Event;
using Link = Ameto.Testing.SpanMoreSample.Link;

namespace Ameto.Storage.Tests;

/// <summary>
/// WHAT A SPAN HAS BESIDES ITS ATTRIBUTES (<see cref="SpanMore"/>), IN THE STORE AND IN THE ANSWERS. Nothing between the receiver and the answer looks into
/// it, so whatever went in comes out byte for byte of every place a span ever lies in. A read of one span has all of it, a read of a whole trace a brief of it, and
/// what goes over many spans nothing. And the answers say of it what is there, or that there is nothing, whatever the bytes are.
/// </summary>
public sealed class SpanMoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ameto-more-" + Guid.NewGuid().ToString("N"));
    private readonly List<TraceStorageEngine> _engines = [];

    public void Dispose()
    {
        foreach (var engine in _engines) engine.Dispose();
        TestDataDirectory.Delete(_root);
    }

    private TraceStorageEngine Start(string directory, SpanStringPools? pools = null)
    {
        var engine = new TraceStorageEngine(Path.Combine(_root, directory), NullLogger<TraceStorageEngine>.Instance, null, pools);
        _engines.Add(engine);
        engine.StoreForTest.PageSize = new PageSize(16, 4_096);
        engine.LoadColdSegments();
        return engine;
    }

    // ── Every place a span lies in ────────────────────────────────────────────

    private const long Noon = 1_785_000_000_000_000_000;

    private static SpanIngestItem[] Spans(int seed, int count)
    {
        var rng = new Random(seed);
        return [.. Enumerable.Range(1, count).Select(i => new SpanIngestItem
        {
            TraceId = new TraceId(9, (ulong)(i % 37) + 1), SpanId = new SpanId((ulong)i), ParentSpanId = i <= 37 ? default : new SpanId((ulong)(i % 37)),
            StartTimeUnixNano = Noon + i * 1_000_000L, DurationNanos = 1_000, Name = "op " + i % 5, ServiceName = "service " + i % 3, Kind = SpanKind.Server,
            AttributesBytes = rng.Next(4) == 0 ? [] : [0x81, 0xA1, (byte)'k', 0xCE, .. BitConverter.GetBytes(i * 7_919)],
            MoreBytes = rng.Next(3) switch { 0 => [], 1 => SpanMoreSample.Next(rng).Bytes(), _ => SpanMoreSample.BytesOf(rng, 60_000) },
        })];
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task It_comes_out_as_it_went_in_of_every_place_a_span_lies_in(int seed)
    {
        var spans = Spans(seed, 480);
        Assert.Contains(spans, static s => s.MoreBytes.Length > 1 << 14);
        Assert.Contains(spans, static s => s.MoreBytes.Length > 0 && s.AttributesBytes!.Length == 0);

        // From the receiver through the ring to the log and the memory; the second half as items.
        var pools = new SpanStringPools();
        using var ring = new SpanRingBuffer(capacity: 1_024, maxBytes: 64 << 20, pools);
        var engine  = Start("spans", pools);
        var sink    = new SpanIngestionEndpoint(ring, NullLogger<SpanIngestionEndpoint>.Instance);
        var drainer = new SpanDrainer(ring, engine, NullLogger<SpanDrainer>.Instance, startLoop: false);
        foreach (var s in spans[..240])
        {
            byte[] service = Encoding.UTF8.GetBytes(s.ServiceName);
            Assert.True(sink.TryIngestRaw(s.TraceId, s.SpanId, s.ParentSpanId, s.StartTimeUnixNano, s.DurationNanos, Encoding.UTF8.GetBytes(s.Name), sink.InternService(service), service, s.Kind, s.Status, 0,
                                          s.AttributesBytes, 0, s.MoreBytes));
        }
        sink.EndBatch();
        while (drainer.DrainOnce(out _) > 0) { }
        Assert.Equal(0, ring.BytesInFlight);
        await AssertHas(engine, spans[..240], "in memory");

        SpanLogFiles.Copy(Path.Combine(_root, "spans"), Path.Combine(_root, "killed"));
        await AssertHas(Start("killed"), spans[..240], "after a kill");

        engine.StoreForTest.WritingForTest = static _ => throw new IOException("There is not enough space on the disk.");
        engine.FlushHotTier();
        engine.WriteSpans(spans[240..300]);
        Assert.Equal((0, 60), (engine.ColdSegmentCountForTest, engine.HotSpansForTest.Count));
        await AssertHas(engine, spans[..300], "with a flush that failed");

        engine.StoreForTest.WritingForTest = null;
        engine.FlushHotTier();
        for (int from = 300; from < spans.Length; from += 20)
        {
            engine.WriteSpans(spans[from..(from + 20)]);
            engine.FlushHotTier();
        }
        Assert.Empty(engine.UnflushedSpansForTest);
        int files = engine.ColdSegmentCountForTest;
        await AssertHas(engine, spans, "in files");

        // Pages are copied as they lie, and small ones made anew.
        Assert.True(engine.CompactSmallSegments() > 0);
        Assert.InRange(engine.ColdSegmentCountForTest, 1, files / 2);
        await AssertHas(engine, spans, "in merged files");

        engine.Dispose();
        await AssertHas(Start("spans"), spans, "after a restart");
    }

    private static async Task AssertHas(TraceStorageEngine engine, SpanIngestItem[] spans, string where)
    {
        foreach (var trace in spans.GroupBy(static s => s.TraceId))
        {
            var read = new List<SpanRecord>();
            await foreach (var s in engine.GetTraceWithBriefsAsync(trace.Key, new TraceReadReport(), int.MaxValue)) read.Add(s);
            Assert.Equal(trace.Select(static s => s.SpanId), read.Select(static s => s.SpanId));

            // Who does not ask for it gets the same spans without.
            int at = 0;
            await foreach (var s in engine.GetTraceAsync(trace.Key, new TraceReadReport(), int.MaxValue))
            {
                Assert.True(s.MoreBytes.IsEmpty, where);
                Assert.Equal((read[at].SpanId, read[at].Name, Convert.ToHexString(read[at].AttributesBytes.Span)), (s.SpanId, s.Name, Convert.ToHexString(s.AttributesBytes.Span)));
                at++;
            }
            Assert.Equal(read.Count, at);

            foreach (var (span, found) in trace.Zip(read))
            {
                AssertBytes(span.AttributesBytes!, found.AttributesBytes, "attributes");
                AssertBytes(SpanMore.BriefOf(span.MoreBytes), found.MoreBytes, "brief");

                var report = new TraceReadReport();
                var one    = await engine.GetSpanAsync(span.TraceId, span.SpanId, report);
                Assert.NotNull(one);
                Assert.Equal((span.StartTimeUnixNano, span.Name, span.ServiceName, TraceReadGaps.None), (one.StartTimeUnixNano, one.Name, one.ServiceName, report.Gaps));
                AssertBytes(span.AttributesBytes!, one.AttributesBytes, "attributes of the one");
                AssertBytes(span.MoreBytes, one.MoreBytes, "all of it");

                void AssertBytes(byte[] expected, ReadOnlyMemory<byte> bytes, string what) =>
                    Assert.True(expected.AsSpan().SequenceEqual(bytes.Span), $"{where}, span {span.SpanId.RawValue}: {what}, {bytes.Length} bytes for {expected.Length}");
            }
        }

        // What reads many spans has no use for it.
        int scanned = 0;
        await foreach (var s in engine.SearchSpansAsync(limit: 10_000))
        {
            Assert.True(s.MoreBytes.IsEmpty);
            scanned++;
        }
        Assert.Equal(spans.Length, scanned);
    }

    // ── One span ──────────────────────────────────────────────────────────────

    private static SpanIngestItem One(ulong id, string status, long start = Noon, ulong trace = 1) => new()
    {
        TraceId = new TraceId(3, trace), SpanId = new SpanId(id), StartTimeUnixNano = start, DurationNanos = 5, Name = "one", ServiceName = "service",
        MoreBytes = new SpanMoreSample { Status = status }.Bytes(),
    };

    private static string? StatusOf(SpanRecord? span) => span is null ? null : SpanMoreSample.Of(span.MoreBytes).Status;

    [Fact]
    public async Task One_span_is_found_by_its_id_wherever_it_is_and_no_other_for_it()
    {
        var engine = Start("one");
        engine.WriteSpans([One(1, "in a file"), One(2, "in a file"), One(3, "of another trace", trace: 2), One(0, "without an id")]);
        engine.FlushHotTier();
        engine.WriteSpans([One(4, "in memory"), One(2, "sent again")]);

        Assert.Equal(("in a file", TraceReadGaps.None), await Get(1));
        Assert.Equal(("in memory", TraceReadGaps.None), await Get(4));
        Assert.Equal(("sent again", TraceReadGaps.None), await Get(2));                                   // the copy the read of its trace has too
        var whole = new List<string?>();
        await foreach (var s in engine.GetTraceWithBriefsAsync(new TraceId(3, 1), new TraceReadReport(), int.MaxValue)) whole.Add(s.SpanId.RawValue + " " + StatusOf(s));
        Assert.Equal(["0 without an id", "1 in a file", "2 sent again", "4 in memory"], whole);

        Assert.Equal((null, TraceReadGaps.None), await Get(3));                                           // of another trace
        Assert.Equal(("of another trace", TraceReadGaps.None), await Get(3, trace: 2));
        Assert.Equal((null, TraceReadGaps.None), await Get(5));
        Assert.Equal((null, TraceReadGaps.None), await Get(0));                                           // those without an id are not told apart
        Assert.Equal((null, TraceReadGaps.None), await Get(1, trace: 9));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.GetSpanAsync(new TraceId(3, 1), new SpanId(1), new TraceReadReport(), new CancellationToken(canceled: true)));
        engine.Dispose();
        Assert.Equal((null, TraceReadGaps.Retry), await Get(1));

        async Task<(string?, TraceReadGaps)> Get(ulong id, ulong trace = 1)
        {
            var report = new TraceReadReport();
            var span   = await engine.GetSpanAsync(new TraceId(3, trace), new SpanId(id), report);
            return (StatusOf(span), report.Gaps);
        }
    }

    /// <summary>The answer may lack a span because of a file nobody can read; whoever asks is told so. A span that is found somewhere else is all there is to say.</summary>
    [Fact]
    public async Task A_span_in_a_file_that_cannot_be_read_is_said_to_be_missing()
    {
        var engine = Start("damaged");
        engine.WriteSpans([One(1, "first"), One(2, "second")]);
        engine.FlushHotTier();
        engine.WriteSpans([One(3, "in memory")]);
        string path = Assert.Single(engine.ColdSegmentsForTest).FilePath;
        long   page = engine.ColdSegmentsForTest[0].Pages[0].Offset;
        engine.Dispose();
        byte[] bytes = File.ReadAllBytes(path);
        bytes[page + 9] ^= 0x10;
        File.WriteAllBytes(path, bytes);

        engine = Start("damaged");
        var report = new TraceReadReport();
        Assert.Null(await engine.GetSpanAsync(new TraceId(3, 1), new SpanId(1), report));
        Assert.Equal(TraceReadGaps.Unreadable, report.Gaps);
        report = new TraceReadReport();
        Assert.Equal("in memory", StatusOf(await engine.GetSpanAsync(new TraceId(3, 1), new SpanId(3), report)));
        Assert.Equal(TraceReadGaps.None, report.Gaps);
    }

    /// <summary>What a provider has that says no more of how to read one span: the one of the whole trace.</summary>
    [Fact]
    public async Task One_span_of_a_provider_that_reads_whole_traces_alone()
    {
        ITraceProvider provider = new Whole([.. new[] { One(1, "a"), One(2, "b") }.Select(static s => new SpanRecord
        {
            TraceId = s.TraceId, SpanId = s.SpanId, ParentSpanId = default, StartTimeUnixNano = s.StartTimeUnixNano, DurationNanos = 5, Name = s.Name, ServiceName = s.ServiceName, MoreBytes = s.MoreBytes,
        })]);
        Assert.Equal("b", StatusOf(await provider.GetSpanAsync(new TraceId(3, 1), new SpanId(2), new TraceReadReport())));
        Assert.Null(await provider.GetSpanAsync(new TraceId(3, 1), new SpanId(3), new TraceReadReport()));
        Assert.Null(await provider.GetSpanAsync(new TraceId(3, 1), default, new TraceReadReport()));

        // And of a trace with briefs, the trace as it gives it, with what it says of it.
        var report = new TraceReadReport();
        var all    = new List<string?>();
        await foreach (var s in provider.GetTraceWithBriefsAsync(new TraceId(3, 1), report, maxSpans: 1)) all.Add(StatusOf(s));
        Assert.Equal(["a"], all);
        Assert.Equal(TraceReadGaps.Limit, report.Gaps);
    }

    private sealed class Whole(SpanRecord[] spans) : ITraceProvider
    {
        public async IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var s in spans) yield return s;
            await Task.CompletedTask;
        }

        public IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null, SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null,
            short? httpStatusCode = null, int limit = 200, IReadOnlyList<AttrHint>? attrHints = null, bool rootOnly = false, SpanScanFloor? scanFloor = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    // ── The brief ─────────────────────────────────────────────────────────────

    /// <summary>The first characters of a text, each of them as many UTF-16 units as it takes.</summary>
    private static string Beginning(string text, int characters)
    {
        var kept = new StringBuilder();
        foreach (var rune in text.EnumerateRunes().Take(characters)) kept.Append(rune);
        return kept.Length == text.Length ? text : kept.Append('…').ToString();
    }

    private static SpanMoreSample BriefOf(SpanMoreSample of)
    {
        var brief = new SpanMoreSample { Status = of.Status is null or "" ? null : Beginning(of.Status, SpanMore.BriefText) };
        int exceptions = Math.Min(SpanMore.BriefEvents, of.Events.Count(static e => e.Name == "exception")), others = SpanMore.BriefEvents - exceptions;
        bool isFirst = true;
        foreach (var e in of.Events)
        {
            bool isException = e.Name == "exception";
            if (isException ? exceptions-- <= 0 : others-- <= 0) { brief.Events.Add(new Event(null, "")); continue; }
            (string, object?)[] pairs = [];
            if (isException && isFirst)
            {
                pairs   = [.. e.Attributes.Where(static a => a.Key is "exception.type" or "exception.message" && a.Value is not (null or "")).Select(static a => (a.Key, (object?)Beginning((string)a.Value!, SpanMore.BriefText)))];
                isFirst = false;
            }
            brief.Events.Add(new Event(e.At, Beginning(e.Name, SpanMore.BriefName), pairs));
        }
        brief.Links = [.. of.Links.Select(static l => new Link(l.Trace, l.Span))];
        (brief.DroppedEvents, brief.DroppedLinks, brief.LeftOutEvents, brief.LeftOutLinks) = (of.DroppedEvents, of.DroppedLinks, of.LeftOutEvents, of.LeftOutLinks);
        return brief;
    }

    /// <summary>All a sample says, in a text of its own.</summary>
    private static string Text(SpanMoreSample s) =>
        $"'{s.Status}' [{string.Join(" | ", s.Events.Select(static e => $"{e.At} '{e.Name}' {Text(e.Attributes)}"))}] [{string.Join(" | ", s.Links.Select(static l => $"{l.Trace} {l.Span} {Text(l.Attributes)}"))}] "
        + $"{s.DroppedEvents} {s.DroppedLinks} {s.LeftOutEvents} {s.LeftOutLinks}";

    private static string Text((string Key, object? Value)[] pairs) => string.Join(", ", pairs.Select(static a => $"{a.Key}={SpanMoreSample.Said(a.Value)}"));

    [Fact]
    public void A_brief_has_the_beginning_of_the_texts_and_no_attributes_but_the_first_exceptions()
    {
        var rng = new Random(5);
        for (int round = 0; round < 1_500; round++)
        {
            var sample = SpanMoreSample.Next(rng);
            byte[] bytes = sample.Bytes(), brief = SpanMore.BriefOf(bytes);
            Assert.Equal(Text(sample), Text(SpanMoreSample.Of(bytes)));
            Assert.Equal(Text(BriefOf(sample)), Text(SpanMoreSample.Of(brief)));
            Assert.Equal(Text(BriefOf(BriefOf(sample))), Text(SpanMoreSample.Of(SpanMore.BriefOf(brief))));
        }
    }

    [Fact]
    public void A_brief_is_short_however_long_the_whole_is()
    {
        string character = "🚀";                                       // four bytes, and two of UTF-16
        var whole = new SpanMoreSample
        {
            Status = string.Concat(Enumerable.Repeat(character, 2_000)),
            Events = [.. Enumerable.Range(0, 40).Select(i => new Event(i, string.Concat(Enumerable.Repeat(character, 300)), ("text", new string('t', 200)))),
                      .. Enumerable.Range(0, 3).Select(i => SpanMoreSample.Exception(100 + i, string.Concat(Enumerable.Repeat(character, 400)), string.Concat(Enumerable.Repeat(character, 300)), new string('s', 9_000)))],
            Links  = [new Link(new TraceId(1, 2), new SpanId(3), ("text", new string('t', 5_000)))],
            DroppedEvents = 5, LeftOutLinks = 6,
        };
        var brief = SpanMoreSample.Of(SpanMore.BriefOf(whole.Bytes()));
        Assert.Equal(Text(BriefOf(whole)), Text(brief));
        Assert.Equal((300 * 2 + 1, 43, 1, 5L, 6L), (brief.Status!.Length, brief.Events.Count, brief.Links.Count, brief.DroppedEvents, brief.LeftOutLinks));
        Assert.Equal([.. Enumerable.Repeat(100 * 2 + 1, 29), .. Enumerable.Repeat(0, 11), 9, 9, 9], brief.Events.Select(static e => e.Name.Length));
        Assert.Equal([300 * 2 + 1, 300 * 2], brief.Events[40].Attributes.Select(static a => ((string)a.Value!).Length));   // the second has no more than that
        Assert.Empty(brief.Events[41].Attributes);
        Assert.InRange(SpanMore.BriefOf(whole.Bytes()).Length, 1, 16_000);
    }

    // ── The answers ───────────────────────────────────────────────────────────

    private static string Json(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) write(w);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string WholeOf(byte[] more) => Json(w => SpanMoreJson.WriteWhole(w, more));

    /// <summary>What stands behind the attributes of a span in the answer about its trace, as an object.</summary>
    private static string BriefOf(byte[] more) => Json(w =>
    {
        w.WriteStartObject();
        SpanMoreJson.WriteBrief(w, SpanMore.BriefOf(more));
        w.WriteEndObject();
    });

    private static readonly SpanMoreSample Ordinary = new()
    {
        Status = "The bank did not answer in 280 ms",
        Events =
        [
            new Event(8_100_000, "retry.scheduled", ("retry.attempt", 1), ("last", false), ("none", null)),
            SpanMoreSample.Exception(291_300_000, "System.TimeoutException", "Банк не ответил", "   at Shop.Bank.ChargeAsync()\n   at Shop.Orders.PayAsync()"),
            new Event(null, "without a time"),
        ],
        Links         = [new Link(new TraceId(0x0102030405060708, 0x090A0B0C0D0E0F10), new SpanId(0xA1), ("messaging.operation", "publish"))],
        DroppedEvents = 12, DroppedLinks = 3, LeftOutEvents = 1, LeftOutLinks = 2,
    };

    [Fact]
    public void The_answer_about_one_span_has_all_of_it()
    {
        Assert.Equal("""{"statusMessage":"The bank did not answer in 280 ms","events":["""
                   + """{"name":"retry.scheduled","at":8100000,"attributes":{"retry.attempt":"1","last":"False","none":""}},"""
                   + """{"name":"exception","at":291300000,"attributes":{"exception.type":"System.TimeoutException","exception.message":"Банк не ответил","exception.stacktrace":"   at Shop.Bank.ChargeAsync()\n   at Shop.Orders.PayAsync()"}},"""
                   + """{"name":"without a time","at":null,"attributes":{}}]"""
                   + ""","links":[{"traceId":"0102030405060708090a0b0c0d0e0f10","spanId":"00000000000000a1","attributes":{"messaging.operation":"publish"}}]"""
                   + ""","droppedEvents":12,"droppedLinks":3,"leftOutEvents":1,"leftOutLinks":2}""", WholeOf(Ordinary.Bytes()));
        Assert.Equal("""{"statusMessage":null,"events":[],"links":[],"droppedEvents":0,"droppedLinks":0,"leftOutEvents":0,"leftOutLinks":0}""", WholeOf([]));
    }

    [Fact]
    public void The_answer_about_a_trace_has_what_a_span_says_and_no_member_for_what_it_does_not()
    {
        Assert.Equal("""{"statusMessage":"The bank did not answer in 280 ms","eventCount":3,"events":[{"name":"retry.scheduled","at":8100000},{"name":"exception","at":291300000},{"name":"without a time","at":null}]"""
                   + ""","exception":{"type":"System.TimeoutException","message":"Банк не ответил"},"linkCount":1}""", BriefOf(Ordinary.Bytes()));
        Assert.Equal("{}", BriefOf([]));
        // That there were some is said of a span that has none of them any more.
        Assert.Equal("""{"eventCount":0,"events":[]}""", BriefOf(new SpanMoreSample { DroppedEvents = 1 }.Bytes()));
        Assert.Equal("""{"eventCount":0,"events":[]}""", BriefOf(new SpanMoreSample { LeftOutEvents = 1 }.Bytes()));
        Assert.Equal("""{"linkCount":0}""", BriefOf(new SpanMoreSample { DroppedLinks = 1 }.Bytes()));
        Assert.Equal("""{"linkCount":0}""", BriefOf(new SpanMoreSample { LeftOutLinks = 1 }.Bytes()));
        Assert.Equal("""{"statusMessage":"no","eventCount":0,"events":[],"linkCount":1}""", BriefOf(new SpanMoreSample { Status = "no", LeftOutEvents = 1, Links = [Ordinary.Links[0]] }.Bytes()));
        Assert.Equal("""{"statusMessage":"no"}""", BriefOf(new SpanMoreSample { Status = "no" }.Bytes()));
        Assert.Equal("""{"eventCount":1,"events":[{"name":"exception","at":5}],"exception":{"type":"","message":""}}""", BriefOf(new SpanMoreSample { Events = [new Event(5, "exception", ("exception.type", 5))] }.Bytes()));
        Assert.Equal("""{"linkCount":2}""", BriefOf(new SpanMoreSample { Links = [Ordinary.Links[0], Ordinary.Links[0]] }.Bytes()));

        // All events count, the first of them are named.
        var many = JsonNode.Parse(BriefOf(new SpanMoreSample { Events = [.. Enumerable.Range(0, 90).Select(static i => new Event(i, "e" + i)), Ordinary.Events[1]] }.Bytes()))!;
        Assert.Equal((91, 32, "exception"), ((int)many["eventCount"]!, many["events"]!.AsArray().Count, (string?)many["events"]![31]!["name"]));
        Assert.Equal("System.TimeoutException", (string?)many["exception"]!["type"]);

        // Behind the attributes, where a reader of the answer as it was does not mind it.
        string span = Json(w => TraceDetailJson.WriteSpan(w, new SpanRecord { TraceId = new TraceId(1, 2), SpanId = new SpanId(3), ParentSpanId = default, StartTimeUnixNano = Noon, DurationNanos = 5, Name = "n", ServiceName = "s",
                                                                              MoreBytes = SpanMore.BriefOf(new SpanMoreSample { Status = "no" }.Bytes()) }));
        Assert.EndsWith(""","attributes":{},"statusMessage":"no"}""", span);
    }

    [Fact]
    public void The_answers_say_what_is_there()
    {
        var rng = new Random(6);
        for (int round = 0; round < 600; round++)
        {
            var    of    = SpanMoreSample.Next(rng);
            byte[] bytes = of.Bytes();
            AssertSame(new JsonObject
            {
                ["statusMessage"] = of.Status,
                ["events"]        = new JsonArray([.. of.Events.Select(static e => new JsonObject { ["name"] = e.Name, ["at"] = e.At, ["attributes"] = Said(e.Attributes) })]),
                ["links"]         = new JsonArray([.. of.Links.Select(static l => new JsonObject { ["traceId"] = l.Trace.ToString(), ["spanId"] = l.Span.RawValue.ToString("x16"), ["attributes"] = Said(l.Attributes) })]),
                ["droppedEvents"] = of.DroppedEvents, ["droppedLinks"] = of.DroppedLinks, ["leftOutEvents"] = of.LeftOutEvents, ["leftOutLinks"] = of.LeftOutLinks,
            }, WholeOf(bytes));

            var brief    = BriefOf(of);
            var expected = new JsonObject();
            if (brief.Status is not null) expected["statusMessage"] = brief.Status;
            if (brief.Events.Count > 0 || of.DroppedEvents > 0 || of.LeftOutEvents > 0)
            {
                expected["eventCount"] = brief.Events.Count;
                expected["events"]     = new JsonArray([.. brief.Events.Where(static e => e.At is not null || e.Name != "").Select(static e => new JsonObject { ["name"] = e.Name, ["at"] = e.At })]);
                if (brief.Events.FirstOrDefault(static e => e.Name == "exception") is { } first)
                    expected["exception"] = new JsonObject { ["type"] = Of(first, "exception.type"), ["message"] = Of(first, "exception.message") };
            }
            if (brief.Links.Count > 0 || of.DroppedLinks > 0 || of.LeftOutLinks > 0) expected["linkCount"] = brief.Links.Count;
            AssertSame(expected, BriefOf(bytes));
        }

        static void AssertSame(JsonObject expected, string json) => Assert.Equal(expected.ToJsonString(), JsonNode.Parse(json)!.ToJsonString());
        static string Of(Event e, string key) => (string?)e.Attributes.FirstOrDefault(a => a.Key == key).Value ?? "";
        static JsonObject Said((string Key, object? Value)[] pairs)
        {
            var said = new JsonObject();
            // A list and a map are answered as nothing, as they are among a span's own attributes.
            foreach (var (key, value) in pairs) said[key] = value is Array ? "" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            return said;
        }
    }

    /// <summary>
    /// Nothing between the receiver and here looks into it, so whatever the bytes are, there is an answer, and it is JSON: of what is not laid out as it should be
    /// that there is nothing, before a byte of it is written; of a text that is none the marks a decoder puts there.
    /// </summary>
    [Fact]
    public void Bytes_that_are_none_of_it_are_as_if_there_were_nothing()
    {
        const string Nothing = """{"statusMessage":null,"events":[],"links":[],"droppedEvents":0,"droppedLinks":0,"leftOutEvents":0,"leftOutLinks":0}""";
        byte[] whole = Ordinary.Bytes();
        for (int length = 0; length < whole.Length; length++)
        {
            Assert.Equal(Nothing, WholeOf(whole[..length]));
            Assert.Equal("{}", BriefOf(whole[..length]));
            Assert.Empty(SpanMore.BriefOf(whole[..length]));
        }

        var rng = new Random(7);
        int read = 0, notRead = 0;
        for (int round = 0; round < 20_000; round++)
        {
            byte[] bytes = [.. whole];
            for (int more = rng.Next(1, 4); more > 0; more--) bytes[rng.Next(bytes.Length)] = (byte)rng.Next(256);
            string json = WholeOf(bytes);
            Assert.NotNull(JsonNode.Parse(json));
            Assert.NotNull(JsonNode.Parse(BriefOf(bytes)));
            if (json == Nothing) notRead++;
            else read++;
        }
        Assert.True(read > 2_000 && notRead > 2_000, $"{read} read, {notRead} not");

        // Of a status text that is not UTF-8.
        Assert.Equal("""{"statusMessage":"a\uFFFDb"}""".Replace("\\uFFFD", "\uFFFD"), BriefOf([0x91, 0xA3, (byte)'a', 0xFF, (byte)'b']));
        Assert.StartsWith("{\"statusMessage\":\"a\uFFFDb\",", WholeOf([0x91, 0xA3, (byte)'a', 0xFF, (byte)'b']));
        // And one with parts behind them that this version does not know has those it does.
        Assert.StartsWith("""{"statusMessage":"no","events":[],"links":[],"droppedEvents":1,"droppedLinks":2,"leftOutEvents":3,"leftOutLinks":4}""", WholeOf([0x98, 0xA2, (byte)'n', (byte)'o', 0x90, 0x90, 1, 2, 3, 4, 0xC1]));
    }
}
