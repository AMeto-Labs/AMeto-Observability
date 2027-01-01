using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// WHAT A FLUSH LEAVES AS IT WAS, AND WHAT IT COSTS. The spans it writes are the ones reads go on answering from
/// until the file is there: it may not move them, nor hang anything on them that stays for as long as they do. And
/// it runs beside ingestion on two cores and a quarter of a gigabyte, so it takes memory by the page and not by the
/// span.
/// </summary>
public sealed class SpanFlushTests(ITestOutputHelper log) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ameto-flush-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDataDirectory.Delete(_root);

    private string NewDir(string name) => Directory.CreateDirectory(Path.Combine(_root, name + "-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    private SpanSegmentStore Store(string name, PageSize? page = null)
    {
        var store = new SpanSegmentStore(NewDir(name), pools: null, new UnreadableRegionLog(), NullLogger.Instance);
        if (page is { } size) store.PageSize = size;
        store.Load();
        return store;
    }

    // ── What it leaves as it was ───────────────────────────────────────────────

    /// <summary>
    /// Reads go over the list a flush was given while it runs, without a lock it would have to take: an order of its
    /// own is made beside the list. And no span comes out with its attributes decoded, a dictionary with a string and
    /// a box for each that would live as long as the spans do.
    /// </summary>
    [Fact]
    public void The_spans_it_is_given_stay_as_they_are()
    {
        var decoded = typeof(SpanRecord).GetField("_decoded", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(decoded);                                 // by its name: a rename is to fail here, and not to count nothing

        var spans  = Spans(12_000);
        var before = spans.ToArray();
        using var store = Store("untouched");
        store.Add(store.Write(spans.InMemory()));

        Assert.True(spans.Zip(before).All(static p => ReferenceEquals(p.First, p.Second)), "the flush reordered the list it was given");
        Assert.Contains(spans, static s => s.ParentSpanId.IsEmpty && !s.AttributesBytes.IsEmpty);        // a root's method and path were looked for
        Assert.DoesNotContain(spans, s => !s.AttributesBytes.IsEmpty && (bool)decoded.GetValue(s)!);
    }

    /// <summary>
    /// The attributes of one span may be more than a page is meant to hold: a producer sends what it likes, and what
    /// was taken in is kept. The page it is in has them all the same, by itself, and so has a merged file's.
    /// </summary>
    [Fact]
    public void A_span_heavier_than_a_page_is_meant_to_be_comes_back_whole()
    {
        byte[] heavy = Map(new string('x', 200_000) + string.Concat(Enumerable.Range(0, 400_000).Select(static i => (char)('a' + i * 7919L % 26))), copies: 20);
        Assert.True(heavy.Length > 11_000_000);
        var size = new PageSize(100, 1 << 20);

        using var store = Store("heavy", size);
        var spans = new List<SpanRecord>();
        for (int file = 0; file < 4; file++)
        {
            var part = Enumerable.Range(0, 250).Select(i => Span(file * 250 + i, i == 125 && file % 2 == 0 ? heavy : Map("light", copies: 1))).ToArray();
            store.Add(store.Write(part.InMemory()));
            spans.AddRange(part);
        }
        AssertAll(4);
        Assert.Equal(1, store.Merge(new BackgroundRewriteGate(), default));
        AssertAll(1);

        void AssertAll(int files)
        {
            Assert.Equal(files, store.Files.Length);
            var read = new Dictionary<ulong, byte[]>();
            foreach (var file in store.Files)
            foreach (var span in SpansOf(file)) read.Add(span.SpanId.RawValue, span.AttributesBytes.ToArray());
            Assert.Equal(spans.Count, read.Count);
            foreach (var span in spans) Assert.True(span.AttributesBytes.Span.SequenceEqual(read[span.SpanId.RawValue]), $"span {span.SpanId}: {read[span.SpanId.RawValue].Length:N0} B of {span.AttributesBytes.Length:N0} came back");
        }
    }

    /// <summary>
    /// Spans with a row's share of a page's bytes or more, a thousand here, fill it with less than half of them, 43,750; and a trace is cut at twice that.
    /// </summary>
    [Fact]
    public void Heavy_spans_fill_a_page_with_less_than_half_of_its_bytes()
    {
        using var store = Store("heavy-pages", Hundred);
        int before = 0;
        Assert.Equal([100, 100],           File(200, 999));
        Assert.Equal([44, 44, 44, 44, 24], File(200, 1_000));
        Assert.Equal([88, 62, 44, 6],      File(200, 1_000, ofOne: 150));
        Assert.Equal([88, 44, 12],         File(144, 1_000, ofOne: 88));
        Assert.Equal([150, 50],            File(200, 999, ofOne: 150));

        int[] File(int count, int bytes, int ofOne = 1)
        {
            var file = store.Write(Heavy(before, ofOne, [.. Enumerable.Repeat(bytes, count)]).InMemory());
            store.Add(file);
            before += count;
            Assert.All(file.Pages, page => Assert.Equal(page.Rows * (long)bytes, page.AttributeBytes));
            Assert.Equal(file.Pages[0].Rows < ofOne ? 1 : 0, file.CutTraces);
            return [.. file.Pages.Select(static p => p.Rows)];
        }
    }

    /// <summary>
    /// A page of light spans that is not full may have more than twice what fills one of heavy spans. The trace that makes it a heavy one
    /// is cut for what it has brought itself, 43,750 here, and not for what lay there before.
    /// </summary>
    [Fact]
    public void A_trace_is_cut_when_it_would_fill_a_page_itself()
    {
        using var store = Store("heavy-trace", Hundred);
        int before = 0;
        AssertPages([98],          cut: 0, Many(95, 990), [2_000, 100, 100]);
        AssertPages([60, 38],      cut: 0, Many(49, 999), [39_000, .. Many(10, 100)], Many(38, 20));
        AssertPages([118],         cut: 0, Many(94, 990), Many(24, 1_750));
        AssertPages([119, 1],      cut: 1, Many(94, 990), Many(26, 1_750));                    // 43,750 before the last
        AssertPages([102, 44, 34], cut: 1, Many(80, 990), Many(100, 2_000));
        AssertPages([82, 44, 14],  cut: 1, Many(40, 100), Many(100, 2_000));

        // A trace of each of the first, one trace, and a trace of each of the last.
        void AssertPages(int[] rows, int cut, int[] first, int[] trace, params int[] last)
        {
            int at = before, behind = at + first.Length + trace.Length;
            before = behind + last.Length;
            SpanRecord[] spans = [.. Heavy(at, 1, first), .. Heavy(at + first.Length, trace.Length, trace), .. Heavy(behind, 1, last)];
            var file = store.Write(spans.InMemory());
            store.Add(file);
            Assert.Equal(rows, file.Pages.Select(static p => p.Rows));
            Assert.Equal(cut, file.CutTraces);
        }

        static int[] Many(int count, int bytes) => [.. Enumerable.Repeat(bytes, count)];
    }

    /// <summary>
    /// A merge takes a page of heavy spans over as it lies when it has half of what fills one, and puts together what is smaller. It has
    /// less in hand than a trace is cut at: the trace of the last file here would come to that together with the one before it.
    /// </summary>
    [Fact]
    public void A_merge_puts_heavy_pages_together_until_they_fill_one()
    {
        Assert.Equal([15, 22, 42], Merged(11, [.. new[] { 22, 21, 21, 10, 5 }.Select(static rows => Enumerable.Repeat(1_000, rows).ToArray())]));
        Assert.Equal([11, 24],     Merged(11, [.. new[] { 12, 12, 11 }.Select(static rows => Enumerable.Repeat(1_250, rows).ToArray())]));
        Assert.Equal([80, 80],     Merged(11, [.. new[] { 40, 40, 40, 40 }.Select(static rows => Enumerable.Repeat(999, rows).ToArray())]));
        Assert.Equal([45, 45],     Merged(45, [.. Enumerable.Repeat(999, 45)], [.. Enumerable.Repeat(8_000, 5), .. Enumerable.Repeat(110, 40)]));

        int[] Merged(int ofOne, params int[][] files)
        {
            using var store = Store("heavy-merge", Hundred);
            int before = 0;
            foreach (int[] bytes in files)
            {
                var file = store.Write(Heavy(before, ofOne, bytes).InMemory());
                Assert.Single(file.Pages);
                store.Add(file);
                before += bytes.Length;
            }
            Assert.Equal(1, store.Merge(new BackgroundRewriteGate(), default));
            var merged = Assert.Single(store.Files);
            Assert.Equal(before, merged.Facts.Spans);
            Assert.Equal(0, merged.CutTraces);
            return [.. merged.Pages.Select(static p => p.Rows).Order()];
        }
    }

    private static readonly PageSize Hundred = new(100, 100_000);

    /// <summary>Spans of so many bytes of attributes each, those behind the first few a trace each.</summary>
    private static SpanRecord[] Heavy(int first, int ofOne, params int[] bytes) =>
        [.. bytes.Select((length, i) => Span(first + i, Text(length), trace: first + (i < ofOne ? 0 : i)))];

    /// <summary>A map of one text that has so many bytes in all.</summary>
    private static byte[] Text(int bytes)
    {
        byte[] map = Map(new string('x', bytes - 9), copies: 1);
        return map.Length == bytes ? map : Map(new string('x', bytes - 9 - (map.Length - bytes)), copies: 1);
    }

    private static IEnumerable<SpanRecord> SpansOf(SpanSegment file)
    {
        var read = SpanReadSession.Rent();
        try
        {
            for (int number = 0; number < file.Pages.Length; number++)
            {
                var page = file.OpenPage(number, read);
                for (int row = 0; row < page.RowCount; row++) yield return page.ReadSpan(row, PageRows.TraceOf(page, row), pools: null, more: SpanMorePart.Whole);
            }
        }
        finally { SpanReadSession.Return(read); }
    }

    // ── What it costs ─────────────────────────────────────────────────────────

    /// <summary>
    /// Once the buffers are there a flush makes a file, its tables and no more: the bound is far from what a string, a
    /// box or an array for each span would come to.
    /// </summary>
    [Fact]
    public void A_flush_allocates_by_the_page_and_not_by_the_span()
    {
        const int Count = 20_000;
        const long Bound = 64L * Count;
        var spans = Spans(Count).InMemory();
        using var store = Store("cost");
        long bytes = 0;
        store.Write(spans);

        var  clock     = new Stopwatch();
        long allocated = Allocated();
        Assert.True(allocated < Bound, $"the flush allocated {(double)allocated / Count:N1} B a span");
        store.Add(store.Write(spans));
        Allocated();

        long Allocated()
        {
            long fewest = AllocationWindows.Measure(below: Bound, _ =>
            {
                clock.Restart();
                bytes = store.Write(spans).FileBytes;
                clock.Stop();
            }).Fewest;
            log.WriteLine($"{Count:N0} spans in {bytes:N0} B, {store.Files.Length} older files with all their traces: {clock.Elapsed.TotalMicroseconds / Count:N2} us and {(double)fewest / Count:N1} B allocated a span");
            return fewest;
        }
    }

    // ── Spans ────────────────────────────────────────────────────────────

    /// <summary>
    /// Ten spans a trace, a root with the method and the path of a request first, over eight names and twelve
    /// services, each a string there is one of, as the hot tier has them; not in the order they start in. Attributes
    /// of the kinds an instrumentation sends, one of them twice.
    /// </summary>
    private static List<SpanRecord> Spans(int count)
    {
        string[] names    = [.. Enumerable.Range(0, 8).Select(static n => "operation " + n)];
        string[] services = [.. Enumerable.Range(0, 12).Select(static n => "service-" + n)];
        var spans = new List<SpanRecord>(count);
        for (int i = 0; i < count; i++)
        {
            int  trace = i / 10;
            bool root  = i % 10 == 0;
            spans.Add(new SpanRecord
            {
                TraceId = new TraceId(0xA1B2_C3D4_0000_0000UL | (uint)trace, 0x0F1E_2D3C_4B5A_6978UL ^ ((ulong)trace * 2_654_435_761UL)),
                SpanId  = Id(i), ParentSpanId = root ? default : Id(trace * 10),
                StartTimeUnixNano = TraceReadStore.BaseNano + i % 500 * 1_000_000L, DurationNanos = i % 23 * 47_000_000L + 1,
                Name = names[i % 8], ServiceName = services[(i * 7 + trace) % 12], Kind = (SpanKind)(i % 6),
                Status = i % 13 == 0 ? SpanStatusCode.Error : SpanStatusCode.Unset, HttpStatusCode = (short)(root ? 200 + i % 5 * 100 : 0),
                AttributesBytes = Attributes(i, root),
            });
        }
        return spans;

        static SpanId Id(int i) => new((ulong)(i + 1) * 0x9E37_79B9_7F4A_7C15UL);
    }

    private static byte[] Attributes(int i, bool root)
    {
        if (i % 7 == 6) return [];
        var buffer = new ArrayBufferWriter<byte>(256);
        var writer = new MessagePackWriter(buffer);
        writer.WriteMapHeader(root ? 10 : 8);
        writer.Write("db.system");      writer.Write("mssql");
        writer.Write("db.statement");   writer.Write("SELECT TOP 100 * FROM Orders WHERE CustomerId = @p" + i % 17);
        writer.Write("net.peer.port");  writer.Write(1433L + i % 7);
        writer.Write("db.rows");        writer.Write((long)(i % 4096));
        writer.Write("sampling.ratio"); writer.Write(0.25 + i % 4 * 0.125);
        writer.Write("db.cached");      writer.Write(i % 2 == 0);
        writer.Write("deployment.env"); writer.Write("production");
        writer.Write("deployment.env"); writer.Write("production-2");
        if (root)
        {
            writer.Write("http.request.method"); writer.Write(i % 3 == 0 ? "POST" : "GET");
            writer.Write("url.path");            writer.Write("/api/v1/orders/" + i % 97);
        }
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static SpanRecord Span(int i, byte[] map, int? trace = null) => new()
    {
        TraceId = new TraceId(0xB16, (ulong)(trace ?? i) + 1), SpanId = new SpanId((ulong)i + 1), StartTimeUnixNano = TraceReadStore.BaseNano + i * 1_000_000L,
        DurationNanos = 1_000_000, Name = "op", ServiceName = "svc", AttributesBytes = map,
    };

    private static byte[] Map(string text, int copies)
    {
        var buffer = new ArrayBufferWriter<byte>(text.Length * copies + 64);
        var writer = new MessagePackWriter(buffer);
        writer.WriteMapHeader(copies);
        for (int i = 0; i < copies; i++)
        {
            writer.Write("text." + i);
            writer.Write(text);
        }
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }
}
