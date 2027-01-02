using System.Buffers;
using System.Diagnostics.Tracing;
using Ameto.Columnar;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage.Segments;
using MessagePack;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// What work on the files holds in memory, whatever is in them: this server runs on hosts of 256 MB.
///
/// <para>A merge has a page or two, however heavy the spans are and however many pages it writes. A
/// builder keeps its buffers from page to page, so what it must not do is to keep in each the most that
/// any page has ever put there. A flush, and a read of the list, have what they need of the traces that
/// are cut: neither the spans the files have of them, nor all that are cut.</para>
/// </summary>
public sealed class SpanMergeMemoryTests(ITestOutputHelper log) : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ameto-span-merge-memory-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => TestDataDirectory.Delete(_dir);

    [Fact]
    public void A_merge_of_heavy_spans_holds_a_page_or_two()
    {
        const int Traces = 40, SpansOfOne = 40, Body = 40_000;
        var size = PageSize.Standard;

        // Each trace is a file, and less than half a page, so that the merge makes pages anew. Its spans have one long
        // text, behind as many short attributes as there were traces before it: in every page another column has the texts.
        var files = new List<SpanSegment>();
        for (int t = 0; t < Traces; t++)
        {
            var spans = new List<SpanRecord>(SpansOfOne);
            for (int i = 0; i < SpansOfOne; i++)
                spans.Add(new SpanRecord
                {
                    TraceId = new TraceId(9, (ulong)t + 1), SpanId = new SpanId((ulong)i + 1), StartTimeUnixNano = RandomSpans.Noon + (t * SpansOfOne + i) * 1_000_000L,
                    DurationNanos = 1_000_000, Name = "send", ServiceName = "mail", AttributesBytes = Map(t, i),
                });
            files.Add(SpanFlush.Write(Path.Combine(_dir, $"{t}.trc"), spans.InMemory(), [], null, zstdQuality: 1, unread: static (_, ex) => throw ex, pageSize: size));
        }

        try
        {
            using var rented = new RentedBuffers();
            var  merged = SpanSegmentMerge.Write(Path.Combine(_dir, "merged.trc"), files, [], null, zstdQuality: 1, size);
            long most   = rented.Most;
            files.Add(merged);
            log.WriteLine($"{merged.Pages.Length} pages out of {Traces} files of {SpansOfOne * Body / 1e6:N1} MB of attributes: {most / 1e6:N1} MB rented at most");
            Assert.Equal(Traces * SpansOfOne, merged.Facts.Spans);
            Assert.InRange(merged.Pages.Length, 10, 20);
            Assert.InRange(most, 8_000_000, 45_000_000);
        }
        finally { foreach (var file in files) file.LetGo(); }

        static byte[] Map(int trace, int span)
        {
            var bytes = new ArrayBufferWriter<byte>();
            var w     = new MessagePackWriter(bytes);
            w.WriteMapHeader(trace + 1);
            for (int k = 0; k < trace; k++) { w.Write($"key {k}"); w.Write(k); }
            w.Write("body");
            w.Write($"{trace} {span} " + new string((char)('a' + span % 26), Body));
            w.Flush();
            return bytes.WrittenSpan.ToArray();
        }
    }

    /// <summary>
    /// Twenty megabytes of statements, each another one: the flush has a page of three and a half of them in hand, in a
    /// buffer of four, and as much again where they are packed.
    /// </summary>
    [Fact]
    public void A_flush_of_heavy_spans_holds_little_of_them()
    {
        const int Count = 1_000, Body = 20_000;
        var rng   = new Random(1);
        var words = Enumerable.Range(0, 500).Select(_ => string.Concat(Enumerable.Range(0, rng.Next(2, 9)).Select(_ => (char)('a' + rng.Next(26))))).ToArray();
        var spans = Enumerable.Range(1, Count).Select(i => Span((ulong)i, 1, 0, RandomSpans.Noon + i * 1_000_000L, "orders", Statement())).ToList();

        using var rented = new RentedBuffers();
        var  file = Flush("heavy.trc", spans);
        long most = rented.Most;
        try
        {
            log.WriteLine($"{file.Pages.Length} pages of {spans.Sum(static s => s.AttributesBytes.Length) / 1e6:N1} MB of attributes: {most / 1e6:N1} MB rented at most");
            Assert.Equal(Count, file.Facts.Spans);
            Assert.All(file.Pages[..^1], static page => Assert.InRange(page.AttributeBytes, PageSize.Standard.HeavyBytes, PageSize.Standard.HeavyBytes + Body + 100));
            Assert.InRange(most, 4_000_000, 20_000_000);
        }
        finally { file.LetGo(); }

        byte[] Statement()
        {
            var text  = new System.Text.StringBuilder(Body + 10);
            while (text.Length < Body) text.Append(words[rng.Next(words.Length)]).Append(rng.Next(1_000)).Append(' ');
            var bytes = new ArrayBufferWriter<byte>();
            var w     = new MessagePackWriter(bytes);
            w.WriteMapHeader(1);
            w.Write("db.statement");
            w.Write(text.ToString(0, Body));
            w.Flush();
            return bytes.WrittenSpan.ToArray();
        }
    }

    /// <summary>
    /// A span or two of each of many senders, and what a sender says of itself is long: a command line with all there is on its class path. Their pages are put
    /// together by what that takes too, or one page would have all of them.
    /// </summary>
    [Fact]
    public void Small_pages_are_put_together_by_what_their_senders_say_of_themselves_too()
    {
        const int Senders = 40, Line = 10_000, Together = 4;
        var size  = new PageSize(2 * Together, (2 * Together + 1) * (Line + 100) * 4 / 7);         // four and a half of them are more than is put together
        var files = new List<SpanSegment>();
        for (int s = 0; s < Senders; s++)
        {
            var (map, resourceBytes) = Map(s);
            files.Add(SpanFlush.Write(Path.Combine(_dir, $"{s}.trc"), Enumerable.Range(1, 2).Select(i => new SpanRecord
            {
                TraceId = new TraceId(9, (ulong)(s + 1)), SpanId = new SpanId((ulong)i), StartTimeUnixNano = RandomSpans.Noon + (s * 2 + i) * 1_000_000L,
                DurationNanos = 1_000_000, Name = "send", ServiceName = "mail", AttributesBytes = map, ResourceBytes = resourceBytes,
            }).InMemory(), [], null, zstdQuality: 1, unread: static (_, ex) => throw ex, pageSize: size));
        }
        try
        {
            var merged = SpanSegmentMerge.Write(Path.Combine(_dir, "merged.trc"), files, [], null, zstdQuality: 1, size);
            files.Add(merged);
            Assert.Equal(2 * Senders, merged.Facts.Spans);
            Assert.Equal(Senders / Together, merged.Pages.Length);
            Assert.All(merged.Pages, page => Assert.InRange(page.AttributeBytes, Together * Line, size.AttributeBytes));
        }
        finally { foreach (var file in files) file.LetGo(); }

        static (byte[] Map, int ResourceBytes) Map(int sender) => FromSender($"{sender} " + new string('x', Line), 3);
    }

    /// <summary>The attributes of a span, the first of which its sender says of itself with every one.</summary>
    private static (byte[] Map, int ResourceBytes) FromSender(string line, int own)
    {
        var bytes = new ArrayBufferWriter<byte>();
        var w     = new MessagePackWriter(bytes);
        w.WriteMapHeader(2);
        w.Write("process.command_line");
        w.Write(line);
        w.Flush();
        int resource = bytes.WrittenCount - 1;
        w.Write("rows");
        w.Write(own);
        w.Flush();
        return (bytes.WrittenSpan.ToArray(), resource);
    }

    /// <summary>
    /// Twenty kilobytes that a sender says of itself come with each of its spans. A page has them once, and so has a merge that takes such pages apart:
    /// with a map for every span it would hold hundreds of megabytes to write one.
    /// </summary>
    /// <param name="isSaid">Which bytes of a span's map are its sender's. Without that all are the span's own, and a page is full after a few hundred spans.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_merge_holds_what_the_spans_of_a_sender_share_once(bool isSaid)
    {
        const int Files = 8, SpansOfOne = 900;
        string line = new('x', 20_000);
        var files = new List<SpanSegment>();
        SpanSegment? merged = null;
        try
        {
            for (int f = 0; f < Files; f++)
                files.Add(Flush($"{f}.trc", [.. Enumerable.Range(f * SpansOfOne, SpansOfOne).Select(i =>
                {
                    var (map, resourceBytes) = FromSender(line, i);
                    return new SpanRecord
                    {
                        TraceId = new TraceId(9, (ulong)(i / 4) + 1), SpanId = new SpanId((ulong)i + 1), StartTimeUnixNano = RandomSpans.Noon + i * 1_000_000L,
                        DurationNanos = 1_000_000, Name = "send", ServiceName = "mail", AttributesBytes = map, ResourceBytes = isSaid ? resourceBytes : 0,
                    };
                })]));
            long held = Held([.. files], 3, () => merged = SpanSegmentMerge.Write(Path.Combine(_dir, "merged.trc"), files, [], null, zstdQuality: 1));
            log.WriteLine($"{files.Sum(static f => f.Pages.Length)} pages into {merged!.Pages.Length}, which have {merged.Pages.Sum(static p => p.AttributeBytes) / 1e6:N1} MB of attributes: held {held / 1e6:N1} MB");
            Assert.Equal(Files * SpansOfOne, merged.Facts.Spans);
            Assert.InRange(held, 0, isSaid ? 6_000_000 : 40_000_000);
        }
        finally
        {
            foreach (var file in files) file.LetGo();
            merged?.LetGo();
        }
    }

    /// <summary>
    /// How much more memory was in use at any of the reads <paramref name="act"/> does of the files than before it: objects
    /// that something holds, and arrays the pools have, given out or not. It is counted at every so many reads.
    /// </summary>
    private static long Held(SpanSegment[] files, int every, Action act)
    {
        int  reads  = 0;
        long most   = 0, before = GC.GetTotalMemory(forceFullCollection: true);
        foreach (var file in files) file.ReadingForTest = _ => { if (reads++ % every == 0) Count(); };
        act();
        Count();
        foreach (var file in files) file.ReadingForTest = null;
        return most;

        void Count() => most = Math.Max(most, GC.GetTotalMemory(forceFullCollection: true) - before);
    }

    private SpanSegment Flush(string name, List<SpanRecord> spans, params SpanSegment[] before) =>
        SpanFlush.Write(Path.Combine(_dir, name), spans.InMemory(), before, null, zstdQuality: 1, unread: static (_, ex) => throw ex);

    private static SpanRecord Span(ulong trace, ulong id, ulong parent, long start, string service, byte[]? attributes = null) => new()
    {
        TraceId = new TraceId(trace * 0x9E3779B97F4A7C15UL, trace), SpanId = new SpanId(id), ParentSpanId = new SpanId(parent), StartTimeUnixNano = start, DurationNanos = 1_000_000,
        Name = "poll", ServiceName = service, AttributesBytes = attributes ?? [0x80],
    };

    /// <summary>
    /// Every value of every span is another one, and the index of a page is as large as it can be. A merge that takes pages
    /// over as they lie has the indexes of a few of them, and writes them where the pages' entries say.
    /// </summary>
    [Fact]
    public void Indexes_go_to_the_file_as_they_come()
    {
        const int Pages = 64, Values = 16;
        var file = Flush("one.trc", [.. Enumerable.Range(1, PageSize.Standard.Rows).Select(static i => Span((ulong)i, 1, 0, RandomSpans.Noon + i * 1_000_000L, "shop", Distinct(i)))]);
        SpanSegment? merged = null;
        try
        {
            Assert.Single(file.Pages);
            long held = Held([file], 8, () => merged = SpanSegmentMerge.Write(Path.Combine(_dir, "many.trc"), [.. Enumerable.Repeat(file, Pages)], [], null, zstdQuality: 1));
            log.WriteLine($"{Pages} pages with an index of {file.Pages[0].IndexLength / 1e6:N2} MB: held {held / 1e6:N1} MB");
            Assert.InRange(held, 0, 10_000_000);
            Assert.True(Pages * (long)file.Pages[0].IndexLength > 10_000_000);

            using PooledBytes page = new(), index = new(), figures = new(), pageThere = new(), indexThere = new(), figuresThere = new();
            file.ReadStored(0, page, index, figures);
            Assert.Equal(Pages, merged!.Pages.Length);
            for (int p = 0; p < Pages; p++)
            {
                merged.ReadStored(p, pageThere, indexThere, figuresThere);
                Assert.True(page.Written.SequenceEqual(pageThere.Written) && index.Written.SequenceEqual(indexThere.Written) && figures.Written.SequenceEqual(figuresThere.Written));
            }
        }
        finally
        {
            file.LetGo();
            merged?.LetGo();
        }

        static byte[] Distinct(int span)
        {
            var bytes = new ArrayBufferWriter<byte>();
            var w     = new MessagePackWriter(bytes);
            w.WriteMapHeader(Values);
            for (int k = 0; k < Values; k++) { w.Write($"key {k}"); w.Write($"{span * 7919 + k:x}"); }
            w.Flush();
            return bytes.WrittenSpan.ToArray();
        }
    }

    /// <summary>
    /// A worker that calls all it ever does one trace. The files have a hundred thousand of its spans, each with a parent that
    /// never came, and a flush has ten more: what the flush and the reads hold goes by the ten.
    /// </summary>
    [Fact]
    public void A_flush_beside_a_trace_that_never_ends_holds_what_the_new_spans_need()
    {
        const int Older = 100_000, Pieces = 4;
        var files = new List<SpanSegment>();
        for (int f = 0; f < Pieces; f++)
            files.Insert(0, Flush($"{f}.trc", [.. Enumerable.Range(f * (Older / Pieces), Older / Pieces).Select(static i => Span(1, (ulong)i + 1, (ulong)i + 10_000_000, RandomSpans.Noon + i * 1_000_000L, "worker"))], [.. files]));
        var more = Enumerable.Range(0, 10).Select(static i => Span(1, (ulong)i + 20_000_000, (ulong)i + 5, RandomSpans.Noon + (Older + i) * 1_000_000L, "other")).ToList();
        try
        {
            SpanSegment? last = null;
            long flush = Held([.. files], 1, () => last = Flush("last.trc", more, [.. files]));
            files.Insert(0, last!);
            Assert.Equal((1L, 10L), (last!.CutTraces, last.Facts.LateCalls));

            TraceListPage page = default;
            long list = Held([.. files], 1, () =>
            {
                var unflushed = new UnflushedSpans();
                unflushed.Add(more.Select(static s => Span(1, s.SpanId.RawValue + 100, s.ParentSpanId.RawValue, s.StartTimeUnixNano + 100, "other")).InMemory());
                var read = SpanReadSession.Rent();
                unflushed.Join(new OlderParts(), files, read, null, static (_, ex) => throw ex);
                SpanReadSession.Return(read);
                using var rows = new TraceListRead(new TraceListAsk(long.MinValue, long.MaxValue, null, null, null, null, null, 1), files, unflushed.Traces, null, static (_, ex) => throw ex);
                page = rows.Read(default, default);
            });
            Assert.Equal(Older + 20, (int)page.Rows.Single().SpanCount);
            log.WriteLine($"{files.Sum(static f => f.Pages.Length)} pages; the flush held {flush / 1e6:N1} MB, the list {list / 1e6:N1} MB");
            Assert.InRange(flush, 0, 4_000_000);
            Assert.InRange(list, 0, 4_000_000);
        }
        finally { foreach (var file in files) file.LetGo(); }
    }

    /// <summary>
    /// A flush falls into tens of thousands of traces, and they are all cut: requests that wait for an answer, or one span of each
    /// that comes late. A merge knows them by their ids, and a list those of the time it looks at.
    /// </summary>
    [Fact]
    public void Tens_of_thousands_of_cut_traces_are_held_by_their_ids()
    {
        const int Traces = 40_000;
        var a = Flush("a.trc", [.. Enumerable.Range(1, Traces).Select(static t => Span((ulong)t, 1, 0, RandomSpans.Noon + t * 1_000_000L, "shop"))]);
        var b = Flush("b.trc", [.. Enumerable.Range(1, Traces).Select(static t => Span((ulong)t, 2, 1, RandomSpans.Noon + t * 1_000_000L + 500_000_000L, "mail"))], a);
        SpanSegment? merged = null;
        try
        {
            Assert.Equal((Traces, Traces, (Traces - 1) / OutlineBlock.MostTraces + 1), ((int)b.CutTraces, (int)b.Facts.LateCalls, b.Outlines.Length));
            long few  = List("shop", 100, 100);
            long none = List("nobody", 100, 0);
            _         = List(null, Traces, Traces);
            long merge = Held([a, b], 10, () => merged = SpanSegmentMerge.Write(Path.Combine(_dir, "merged.trc"), [a, b], [], null, zstdQuality: 1));
            log.WriteLine($"{b.Outlines.Length} blocks; a list of the newest held {few / 1e6:N1} MB, one that finds nothing {none / 1e6:N1} MB, a merge {merge / 1e6:N1} MB");
            // Pages that are full are taken over as they lie, so the two spans of a trace stay in two pages.
            Assert.Equal((2L * Traces, b.Outlines.Length, (long)Traces), (merged!.Facts.Spans, merged.Outlines.Length, merged.Facts.LateCalls));
            Assert.InRange(few, 0, 4_000_000);
            Assert.InRange(none, 0, 2_000_000);
            Assert.InRange(merge, 0, 16_000_000);
        }
        finally
        {
            a.LetGo();
            b.LetGo();
            merged?.LetGo();
        }

        long List(string? service, int limit, int rows)
        {
            TraceListPage page = default;
            long held = Held([a, b], 10, () =>
            {
                using var read = new TraceListRead(new TraceListAsk(long.MinValue, long.MaxValue, service, null, null, null, null, limit), [b, a], new Dictionary<TraceId, TraceOutline>(), null, static (_, ex) => throw ex);
                page = read.Read(default, default);
            });
            Assert.Equal(rows, page.Rows.Count);
            Assert.All(page.Rows, static row => Assert.Equal(2U, row.SpanCount));        // each of them whole, the first that was read and the last
            return held;
        }
    }

    /// <summary>With as many cut traces, and as many calls between files, as are ever merged at once, no two files with one trace in common.</summary>
    [Fact]
    public void The_most_that_is_merged_at_once_has_room_on_a_small_host()
    {
        const int Traces = (int)MergePlan.MostOutlines;
        var a = Flush("a.trc", [.. Enumerable.Range(1, Traces).Select(static t => Span((ulong)t, 1, 0, RandomSpans.Noon + t * 1_000_000L, "shop"))]);
        var b = Flush("b.trc", [.. Enumerable.Range(1, Traces / 2).Select(static t => Span((ulong)t, 2, 1, RandomSpans.Noon + t * 1_000_000L + 500_000_000L, "mail"))], a);
        var c = Flush("c.trc", [.. Enumerable.Range(Traces / 2 + 1, Traces / 2).Select(static t => Span((ulong)t, 2, 1, RandomSpans.Noon + t * 1_000_000L + 500_000_000L, "mail"))], a);
        SpanSegment? merged = null;
        try
        {
            Assert.Equal((Traces, (long)MergePlan.MostLateCalls), (b.CutTraces + c.CutTraces, b.Facts.LateCalls + c.Facts.LateCalls));
            Assert.Equal([0, 1], MergePlan.Next([.. new[] { b, c }.Select(static f => new MergeFile(f.Facts.Spans, f.Facts.TermFrom, f.CutTraces, f.Facts.LateCalls))], RandomSpans.Noon));
            long held = Held([b, c], 40, () => merged = SpanSegmentMerge.Write(Path.Combine(_dir, "merged.trc"), [b, c], [], null, zstdQuality: 1));
            log.WriteLine($"{merged!.CutTraces:N0} cut traces, {merged.Facts.LateCalls:N0} calls: {held / 1e6:N1} MB");
            Assert.Equal((Traces, (long)Traces), (merged.CutTraces, merged.Facts.LateCalls));
            Assert.InRange(held, 0, 30_000_000);
        }
        finally
        {
            a.LetGo();
            b.LetGo();
            c.LetGo();
            merged?.LetGo();
        }
    }

    /// <summary>
    /// How much of the arrays this thread took from the shared pools it had not given back, at its most: the pools say
    /// so themselves, the runtime's in elements, which for all that is large here are bytes.
    /// </summary>
    private sealed class RentedBuffers : EventListener
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;
        private long _now;

        public long Most { get; private set; }

        public RentedBuffers() => Ameto.Core.LargeArrays.MovedForTest = Moved;

        public override void Dispose()
        {
            Ameto.Core.LargeArrays.MovedForTest = null;
            base.Dispose();
        }

        private void Moved(long bytes) => Most = Math.Max(Most, _now += bytes);

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "System.Buffers.ArrayPoolEventSource") EnableEvents(source, EventLevel.Verbose);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (Environment.CurrentManagedThreadId != _thread || e.Payload is not { Count: >= 2 } said) return;
            switch (e.EventName)
            {
                case "BufferRented":   _now += (int)said[1]!; break;
                case "BufferReturned": _now -= (int)said[1]!; break;
            }
            Most = Math.Max(Most, _now);
        }
    }
}
