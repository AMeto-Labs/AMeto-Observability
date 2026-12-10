using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// THE HINT THAT ONLY ROOTS BE READ (Д4.1), <c>rootOnly</c> of <see cref="ITraceProvider.SearchSpansAsync"/>:
/// <c>{ nestedSetParent &lt; 0 }</c> in a filter's <c>&amp;&amp;</c> chain asks storage for the spans with
/// no parent, and storage hands over those and only those — and spends the limit on them alone.
///
/// <para>Each fact compares the hinted read with the read without the hint, filtered here: a root the
/// hint loses, or a child it lets through, is a difference. Asked of the hot tier, of a v3 and a v4
/// segment — where a child is turned away on its parent id, the row's third field, before its name
/// and service are read, and its start is read all the same, since the next row's start is a delta
/// from it: a start skipped there would move every later root of the block, which the comparison
/// of starts sees — and of a v2 segment, whose root carries eight zero bytes for a parent.</para>
///
/// <para>The corpus: 500 traces of a root and nine children, the children starting both before and
/// after their root, so a block holds the two in every order; and, newest of all, 30 traces whose
/// root never arrived — a burst of 270 children that a read without the hint spends itself on.
/// 5 270 spans: two blocks of a segment.</para>
/// </summary>
public sealed class TraceRootOnlyScanTests : IDisposable
{
    private const long Ms = 1_000_000L;
    private const int  Traces = 500, Children = 9, Rootless = 30;

    private static readonly DateTimeOffset Base     = new(2026, 8, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly long           BaseNano = Base.ToUnixTimeMilliseconds() * Ms;
    private static readonly DateTimeOffset From     = Base.AddMinutes(-5);
    private static readonly DateTimeOffset To       = Base.AddMinutes(30);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-rootonly-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;

    public TraceRootOnlyScanTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose() => TestDataDirectory.Delete(_dir);

    // ── The corpus ───────────────────────────────────────────────────────────────

    private static IEnumerable<SpanRecord> Corpus()
    {
        for (int t = 1; t <= Traces; t++)
        {
            long rootStart = BaseNano + t * 10 * Ms;
            var  traceId   = new TraceId(0xD41, (ulong)t);
            var  rootId    = new SpanId((ulong)t * 16);
            yield return new SpanRecord
            {
                TraceId = traceId, SpanId = rootId, ParentSpanId = default,
                StartTimeUnixNano = rootStart, DurationNanos = (t % 50 + 1) * Ms,
                Name = $"GET /api/orders/{t % 7}", ServiceName = "checkout",
                Kind = SpanKind.Server, Status = t % 11 == 0 ? SpanStatusCode.Error : SpanStatusCode.Ok,
                HttpStatusCode = (short)(t % 11 == 0 ? 500 : 200),
            };
            for (int c = 1; c <= Children; c++)
                yield return Child(traceId, rootId, (ulong)t * 16 + (ulong)c, rootStart + (c - 5) * Ms / 2, c);
        }

        for (int r = 1; r <= Rootless; r++)
        {
            var traceId = new TraceId(0xD41, 10_000UL + (ulong)r);
            for (int c = 1; c <= Children; c++)
                yield return Child(traceId, new SpanId(999_999), (10_000UL + (ulong)r) * 16 + (ulong)c,
                                   BaseNano + (Traces + 1) * 10 * Ms + r * 7 * Ms + c * Ms / 3, c);
        }

        static SpanRecord Child(TraceId traceId, SpanId parent, ulong id, long start, int c) => new()
        {
            TraceId = traceId, SpanId = new SpanId(id), ParentSpanId = parent,
            StartTimeUnixNano = start, DurationNanos = c * Ms / 4,
            Name = c % 2 == 0 ? "SELECT orders" : "redis GET", ServiceName = c % 2 == 0 ? "db" : "cache",
            Kind = SpanKind.Client, Status = SpanStatusCode.Unset,
        };
    }

    private TraceStorageEngine Fill(bool flush, bool v4 = false)
    {
        var engine = new TraceStorageEngine(Path.Combine(_dir, v4 ? "v4" : "v3"), NullLogger<TraceStorageEngine>.Instance,
                                            writeSegmentFormatV4: v4);
        foreach (var s in Corpus())
            engine.WriteSpan(new SpanIngestItem
            {
                TraceId = s.TraceId, SpanId = s.SpanId, ParentSpanId = s.ParentSpanId,
                StartTimeUnixNano = s.StartTimeUnixNano, DurationNanos = s.DurationNanos,
                Name = s.Name, ServiceName = s.ServiceName, Kind = s.Kind, Status = s.Status,
                HttpStatusCode = s.HttpStatusCode,
            });

        if (flush)
        {
            engine.FlushHotTier();
            engine.WaitForFlushForTest();
            Assert.Equal(1, engine.ColdSegmentCountForTest);
            Assert.Equal(0, HotCount(engine));   // every read below is a read of the segment
        }
        return engine;
    }

    /// <summary>Live hot-tier span count — the tier has no public size.</summary>
    private static int HotCount(TraceStorageEngine engine)
    {
        var f = typeof(TraceStorageEngine).GetField("_hotSpans",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return ((System.Collections.ICollection)f.GetValue(engine)!).Count;
    }

    private static async Task<List<SpanRecord>> Read(ITraceProvider store, bool rootOnly, int limit = 100_000, string? service = null)
    {
        var spans = new List<SpanRecord>();
        await foreach (var s in store.SearchSpansAsync(From, To, serviceName: service, limit: limit, rootOnly: rootOnly))
            spans.Add(s);
        return spans;
    }

    /// <summary>What a span is, field for field: a start moved by a broken delta chain, or a name read from the wrong row, is a different span.</summary>
    private static string Print(SpanRecord s) =>
        $"{s.TraceId}/{s.SpanId} parent={s.ParentSpanId} start={s.StartTimeUnixNano} dur={s.DurationNanos} " +
        $"'{s.Name}' '{s.ServiceName}' {s.Kind} {s.Status} {s.HttpStatusCode}";

    private static void AssertSame(IEnumerable<SpanRecord> expected, IEnumerable<SpanRecord> actual)
    {
        var want = expected.Select(Print).Order(StringComparer.Ordinal).ToList();
        var got  = actual.Select(Print).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(want, got);
    }

    // ── Facts ────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("hot tier")]
    [InlineData("v3 segment")]
    [InlineData("v4 segment")]
    public async Task The_hint_hands_over_every_root_and_nothing_else(string where)
    {
        using var engine = Fill(flush: where != "hot tier", v4: where == "v4 segment");

        var all   = await Read(engine, rootOnly: false);
        var roots = await Read(engine, rootOnly: true);
        _out.WriteLine($"{where}: {all.Count} spans, {roots.Count} roots");

        Assert.Equal(Traces * (1 + Children) + Rootless * Children, all.Count);
        Assert.Equal(Traces, roots.Count);
        AssertSame(all.Where(s => s.ParentSpanId.IsEmpty), roots);

        // With another hint beside it: the two are both required.
        var checkout = await Read(engine, rootOnly: true, service: "checkout");
        AssertSame(all.Where(s => s.ParentSpanId.IsEmpty && s.ServiceName == "checkout"), checkout);
        Assert.Empty(await Read(engine, rootOnly: true, service: "db"));
    }

    /// <summary>
    /// THE LIMIT IS SPENT ON ROOTS: the newest hundred roots, not the newest hundred spans of which a
    /// tenth are roots — the reason the hint is plumbed to storage at all, and not left to the filter.
    /// </summary>
    [Theory]
    [InlineData("hot tier")]
    [InlineData("v3 segment")]
    [InlineData("v4 segment")]
    public async Task The_limit_counts_roots_alone(string where)
    {
        using var engine = Fill(flush: where != "hot tier", v4: where == "v4 segment");

        var all    = await Read(engine, rootOnly: false);
        var newest = await Read(engine, rootOnly: true, limit: 100);

        AssertSame(all.Where(s => s.ParentSpanId.IsEmpty).OrderByDescending(s => s.StartTimeUnixNano).Take(100), newest);
    }

    /// <summary>
    /// A v2 SEGMENT — a string-keyed map per span, read whole before anything is decided — writes a
    /// root's parent as eight zero bytes; it reads back as no parent, as the trace list reads it.
    /// </summary>
    [Fact]
    public async Task A_v2_segment_answers_as_a_v3_one()
    {
        var corpus = Corpus().ToList();
        string path = Path.Combine(_dir, "legacy-v2.trc");
        SpanFormatV3Tests.WriteV2File(path, corpus);

        var roots = new List<SpanRecord>();
        await foreach (var s in SpanReader.SearchAsync(path, long.MinValue, long.MaxValue,
                           null, null, null, null, null, null, null, rootOnly: true, CancellationToken.None))
            roots.Add(s);

        AssertSame(corpus.Where(s => s.ParentSpanId.IsEmpty), roots);
    }

    /// <summary>
    /// END TO END, OVER A SEGMENT: a page of <c>{ nestedSetParent &lt; 0 }</c> is a row per trace with
    /// a root, and a count of it is a count of those traces — whole, from a span limit of 1 000 in a
    /// window of 5 270 spans, which without the hint would have been the newest 1 000 spans and a
    /// tenth of the roots, cut. A trace whose root never arrived is in neither.
    ///
    /// <para>A page of twenty reads two hundred spans: without the hint, the newest two hundred are
    /// children of traces whose root never arrived, and the page would have no row.</para>
    /// </summary>
    [Fact]
    public async Task A_count_of_roots_is_a_count_of_traces()
    {
        using var engine = Fill(flush: true);

        var page = await TraceQLExecutor.ExecuteAsync(engine, TraceQLParser.Parse("{ nestedSetParent < 0 }"),
                                                      From, To, 1_000, CancellationToken.None);
        Assert.Equal(Traces, page.Rows.Count);

        var twenty = await TraceQLExecutor.ExecuteAsync(engine, TraceQLParser.Parse("{ nestedSetParent < 0 }"),
                                                        From, To, 20, CancellationToken.None);
        Assert.Equal(Enumerable.Range(Traces - 19, 20).Select(t => new TraceId(0xD41, (ulong)t).ToString()).Order(StringComparer.Ordinal),
                     twenty.Rows.Select(r => r.TraceId).Order(StringComparer.Ordinal));

        var counted = await TraceQLExecutor.AggregateAsync(engine, TraceQLParser.Parse("{ nestedSetParent < 0 }"),
                                                           From, To, [], spanLimit: 1_000, groupLimit: 10, CancellationToken.None);
        _out.WriteLine($"read {counted.SpansExamined}, matched {counted.SpansMatched}, truncated {counted.Truncated}");
        Assert.False(counted.Truncated);
        Assert.Equal(Traces, Assert.Single(counted.Groups).Count);

        // The root's name contains: the design's "root name contains X", one of the page's own filters.
        var named = await TraceQLExecutor.ExecuteAsync(engine,
            TraceQLParser.Parse("""{ nestedSetParent < 0 && name =~ ".*orders/3" }"""), From, To, 1_000, CancellationToken.None);
        Assert.Equal(Enumerable.Range(1, Traces).Count(t => t % 7 == 3), named.Rows.Count);
    }

    /// <summary>
    /// A REGULAR EXPRESSION ON AN ATTRIBUTE REQUIRES ITS KEY, and the key only — a block whose spans do
    /// not carry it is stepped over by its bloom, and none of its spans is lost by it: they could not
    /// have answered true. A value hint here would ask the bloom for the text <c>a.*</c>.
    /// </summary>
    [Fact]
    public async Task A_pattern_on_an_attribute_asks_the_bloom_for_its_key_only()
    {
        var hints = TraceQLExecutor.ExtractHints(TraceQLParser.Parse("""{ .tenant =~ "a.*" && .region !~ "eu.*" }"""));
        Assert.Equal(new[] { new AttrHint("tenant", null), new AttrHint("region", null) }, hints.AttrHints);

        string dir = Path.Combine(_dir, "tenants");
        using (var engine = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance))
        {
            for (int t = 1; t <= 200; t++)
                engine.WriteSpan(new SpanIngestItem
                {
                    TraceId = new TraceId(0xD42, (ulong)t), SpanId = new SpanId((ulong)t),
                    StartTimeUnixNano = BaseNano + t * Ms, DurationNanos = Ms,
                    Name = "GET /", ServiceName = "checkout", Kind = SpanKind.Server,
                    AttributesBytes = t % 4 == 0 ? [] : Tenant(t % 4 == 1 ? "acme" : t % 4 == 2 ? "Alpha" : "beta"),
                });
            engine.FlushHotTier();
            engine.WaitForFlushForTest();

            var page = await TraceQLExecutor.ExecuteAsync(engine, TraceQLParser.Parse("""{ .tenant =~ "a.*" }"""),
                                                          From, To, 1_000, CancellationToken.None);
            Assert.Equal(Enumerable.Range(1, 200).Count(t => t % 4 is 1 or 2), page.Rows.Count);
        }

        static byte[] Tenant(string tenant)
        {
            var buf = new System.Buffers.ArrayBufferWriter<byte>(32);
            var w   = new MessagePack.MessagePackWriter(buf);
            w.WriteMapHeader(1);
            w.Write("tenant");
            w.Write(tenant);
            w.Flush();
            return buf.WrittenSpan.ToArray();
        }
    }
}
