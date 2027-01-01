using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Ameto.Columnar;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Ameto.Testing;

namespace Ameto.Storage.Tests;

/// <summary>
/// A segment file of spans is written once and answers for its spans from then on: every span as it
/// was, and counts that no read has to work out again. What the files of a store say together must
/// not depend on where a flush fell into a trace, nor on which files were merged since. So these
/// tests cut one stream of spans in many ways, and hold what the files say against
/// <see cref="SpanTruth"/>, which works everything out from the spans.
/// </summary>
public sealed class SpanSegmentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-span-segment-" + Guid.NewGuid().ToString("N"));
    private readonly List<SpanSegment> _open = [];
    private int _files;

    public SpanSegmentTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var file in _open) file.LetGo();
        TestDataDirectory.Delete(_dir);
    }

    // ── Helpers ──────────────────────────────────────────────────────

    /// <summary>Pages of a few rows, so that a test of some hundred spans has many.</summary>
    private static readonly PageSize Small = new(16, 4096);

    private string NewPath() => Path.Combine(_dir, $"{_files++}.trc");

    private SpanSegment Open(string path) => Held(SpanSegment.Open(path));

    private SpanSegment Held(SpanSegment file)
    {
        _open.Add(file);
        return file;
    }

    /// <summary>Flushes <paramref name="spans"/> behind the files <paramref name="before"/>, the oldest of them first.</summary>
    private SpanSegment Flush(IReadOnlyList<SpanRecord> spans, IReadOnlyList<SpanSegment>? before = null, PageSize? size = null, Action<SpanSegment?, Exception>? unread = null, long written = 0)
    {
        string path = NewPath();
        return Held(SpanFlush.Write(path, spans.InMemory(), [.. (before ?? []).Reverse()], pools: null, zstdQuality: 1, written, unread ?? ((_, ex) => throw ex), size ?? Small));
    }

    private SpanSegment Merge(params SpanSegment[] sources) =>
        Held(SpanSegmentMerge.Write(NewPath(), sources, [], pools: null, zstdQuality: 1, Small));

    private static void Read(Action<SpanReadSession> read)
    {
        var session = SpanReadSession.Rent();
        try { read(session); }
        finally { SpanReadSession.Return(session); }
    }

    internal static List<SpanRecord> SpansOf(SpanSegment file)
    {
        var spans = new List<SpanRecord>();
        Read(read =>
        {
            for (int p = 0; p < file.Pages.Length; p++)
            {
                var page  = file.OpenPage(p, read);
                var first = page.FirstRows;
                for (int t = 0; t + 1 < first.Length; t++)
                    for (int row = first[t]; row < first[t + 1]; row++) spans.Add(page.ReadSpan(row, t, pools: null, more: SpanMorePart.Whole));
            }
        });
        return spans;
    }

    private static string Text(SpanRecord s) =>
        $"{s.TraceId} {s.SpanId} {s.ParentSpanId} {s.StartTimeUnixNano} {s.DurationNanos} {s.Name} {s.ServiceName} {s.Kind} {s.Status} {s.HttpStatusCode} {s.ResourceBytes} {Convert.ToHexString(s.AttributesBytes.Span)} {Convert.ToHexString(s.MoreBytes.Span)}";

    internal static string[] Texts(IEnumerable<SpanRecord> spans) => [.. spans.Select(Text).Order(StringComparer.Ordinal)];

    private static string[] Lines<TKey, TValue>(Dictionary<TKey, TValue> of) where TKey : notnull => [.. of.Select(static f => $"{f.Key}: {f.Value}").Order(StringComparer.Ordinal)];

    /// <summary>Everything <paramref name="files"/> say together is what <paramref name="truth"/> says.</summary>
    private static void AssertSays(SpanTruth truth, IReadOnlyList<SpanSegment> files)
    {
        Assert.Equal(Texts(truth.Spans), Texts(files.SelectMany(SpansOf)));

        using var figures = new SpanFigures();
        using var grid    = new TraceGrid();
        var outlines      = new Dictionary<TraceId, TraceOutline>();
        Read(read =>
        {
            foreach (var file in files)
            {
                using var ofPages = new SpanFigures();
                for (int p = 0; p < file.Pages.Length; p++) file.AddPageFigures(p, ofPages, read);
                using var ofFile = new SpanFigures();
                Assert.True(file.TryOpen(SegmentPart.Figures, read, out var table));
                ofFile.Add(table);
                Assert.Equal(Lines(SpanTruth.Said(ofPages)), Lines(SpanTruth.Said(ofFile)));
                figures.Add(ofFile);

                using var late = new LateCalls();
                if (file.TryOpen(SegmentPart.LateCalls, read, out table)) late.Add(table);
                foreach (var call in late.Calls) Assert.True(file.Facts.Reach.Overlaps(call.Start, call.Start));
                late.CountInto(figures, long.MinValue, long.MaxValue);

                if (file.TryOpen(SegmentPart.Grid, read, out table)) grid.Add(table);
                var its = OutlinesOf(file, read);
                Assert.Equal((its.Count, (long)its.Count), (its.Select(static t => t.Id).Distinct().Count(), file.CutTraces));
                foreach (var outline in its)
                    if (!outlines.TryGetValue(outline.Id, out var other) || other.SpanCount < outline.SpanCount) outlines[outline.Id] = outline;
            }

            // The row of a trace is its outline's when a file keeps one, and else what its rows make in the one page they are in.
            foreach (var file in files)
                for (int p = 0; p < file.Pages.Length; p++)
                {
                    var page = file.OpenPage(p, read);
                    for (int t = 0; t < page.TraceIds.Length; t++)
                    {
                        if (outlines.ContainsKey(page.TraceIds[t])) continue;
                        var outline = new TraceOutline();
                        outline.Add(page, t, pools: null);
                        outlines.Add(outline.Id, outline);
                        Assert.Equal(truth.Row(outline.Id), SpanTruth.Line(outline.ToSummary()));
                    }
                }
        });
        Assert.Equal(Lines(truth.Figures()), Lines(SpanTruth.Said(figures)));
        Assert.Equal(truth.Grid(), SpanTruth.Said(grid));
        foreach (var (id, outline) in outlines) Assert.Equal(truth.Row(id), SpanTruth.Line(outline.ToSummary()));
    }

    /// <summary>All outlines <paramref name="file"/> keeps, and that its table says of each block what is in it.</summary>
    private static List<TraceOutline> OutlinesOf(SpanSegment file, SpanReadSession read)
    {
        var all = new List<TraceOutline>();
        for (int b = 0; b < file.Outlines.Length; b++)
        {
            var block  = file.OpenOutlines(b, read);
            var starts = new TimeRange();
            for (int i = 0; i < block.RowCount; i++)
            {
                var outline = block.Outline(i, pools: null);
                starts.Cover(outline.FirstStart);
                starts.Cover(outline.LastStart);
                all.Add(outline);
            }
            Assert.InRange(block.RowCount, 1, OutlineBlock.MostTraces);
            Assert.Equal((block.RowCount, starts.From, starts.To), (file.Outlines[b].Count, file.Outlines[b].Starts.From, file.Outlines[b].Starts.To));
        }
        return all;
    }

    // ── The bytes ────────────────────────────────────────────────────────

    /// <summary>
    /// The file is a format, the tables that go with its pages as much as these: a build must read what another wrote.
    /// Stored without zstd, whose output is the runtime's, the bytes are this code's alone, and a change of them is a
    /// change of the format: a new version, as <see cref="SpanPageIndex.MoreVersion"/> is one of what an index has of the events,
    /// and never a new hash here alone.
    /// </summary>
    [Theory]
    [InlineData(false, "8767 C610CFBC88719C41AC770D98EC4964E32EBAD5513E152C60568F0D8AADCC141E",
                       "5756 24A8B62E6FCA81C4176BED3BBFDF799CB7B034E33D6E9A574FDD76F3ADF6D8F4",
                       "12687 B9D584151E3CC2DCD691E27BDDA6638CE2AEC8A39F2D57E05844B4077DA1BF2F")]
    [InlineData(true,  "51801 16AF1243FEE4F025A29056E7222BEED163F28A4C0AA69B5B4DFDFF651E34B411",
                       "35752 B8F31EC368026CFC3879C108533792A250BF87BFD1D5F3B41B7CB0DC5B1FAD20",
                       "85996 EDA2A81DE4E75EC486A68C03EF7CD70BA86449E16970FBF160754715AFA6F8A0")]
    public void The_bytes_of_a_file_do_not_change(bool events, string older, string newer, string merged)
    {
        const long Second = 1_000_000_000L;
        SpanRecord Of(int trace, int id, int parent, long start, long duration = 1_500_000, short http = 0)
        {
            byte[] resource = [0xA4, .. "host"u8, 0xA2, (byte)'n', (byte)('0' + trace % 4)], own = [0xA4, .. "rows"u8, (byte)(id % 100), 0xA2, .. "id"u8, 0xA3, (byte)('a' + trace % 26), (byte)('a' + id % 26), (byte)'z'];
            var more = new SpanMoreSample
            {
                Status = $"no answer, {trace % 2}", DroppedEvents = 2,
                Events = { new(5, "retry", ("attempt", id), ("hosts", new object?[] { "a", "b" })), SpanMoreSample.Exception(7, "System.TimeoutException", $"No answer in {trace} ms", new string('s', 900 + 40 * trace)) },
                Links  = { new(new TraceId(7, 7), new SpanId(8)) },
            };
            return new SpanRecord
            {
                TraceId = new TraceId(0x0123_4567_89AB_CDEF, (ulong)trace), SpanId = new SpanId((ulong)id), ParentSpanId = new SpanId((ulong)parent), StartTimeUnixNano = RandomSpans.Noon + start,
                DurationNanos = duration, Name = $"step {id % 5}", ServiceName = $"service-{(trace + id) % 3}", Kind = (SpanKind)(id % 6), Status = id % 7 == 3 ? SpanStatusCode.Error : SpanStatusCode.Ok,
                HttpStatusCode = http, AttributesBytes = (byte[])[0x83, .. resource, .. own], ResourceBytes = resource.Length, MoreBytes = events && id % 3 == 1 ? more.Bytes() : default,
            };
        }

        // Traces that are whole; one that is longer than a page, one of years, and two without their roots, which are in the second file
        // with the rest of the long one: so it has outlines, calls between its spans and the older ones, and takes back where two were counted.
        var first = new List<SpanRecord>();
        for (int t = 1; t <= 10; t++) first.AddRange([Of(t, 1, 0, t * Second, http: 200), Of(t, 2, 1, t * Second + 100), Of(t, 3, 2, t * Second + 200)]);
        for (int id = 1; id <= 40; id++) first.Add(Of(11, id, id / 3, 5 * Second + id));
        first.AddRange([Of(12, 2, 1, -600 * Second), Of(13, 2, 1, 600 * Second), Of(14, 1, 0, 0), Of(14, 2, 1, 400 * 86_400L * Second)]);
        var second = new List<SpanRecord> { Of(12, 1, 0, 0), Of(12, 3, 2, 1), Of(13, 1, 0, 2), Of(11, 41, 40, 9 * Second) };
        for (int t = 15; t <= 20; t++) second.AddRange([Of(t, 1, 0, t * Second, http: 404), Of(t, 2, 1, t * Second + 7, long.MaxValue), Of(t, 3, 1, t * Second + 8, long.MaxValue), Of(t, 4, 1, t * Second + 9, long.MaxValue)]);

        var a   = Held(SpanFlush.Write(NewPath(), first.InMemory(), [], null, ZstdCodec.StoredOnly, RandomSpans.Noon + Second, static (_, ex) => throw ex, Small));
        var b   = Held(SpanFlush.Write(NewPath(), second.InMemory(), [a], null, ZstdCodec.StoredOnly, RandomSpans.Noon + 2 * Second, static (_, ex) => throw ex, Small, replaced: ["spans-1-2-3-x.trc"]));
        var one = Held(SpanSegmentMerge.Write(NewPath(), [a, b], ["spans-1-2-3-x.trc"], null, ZstdCodec.StoredOnly, Small));
        AssertSays(new SpanTruth([.. first, .. second]), [one]);
        string[] are = [.. new[] { a, b, one }.Select(static f => File.ReadAllBytes(f.FilePath)).Select(static bytes => bytes.Length + " " + Convert.ToHexString(SHA256.HashData(bytes)))];
        Assert.True(are.SequenceEqual([older, newer, merged]), string.Join('\n', are));
    }

    // ── One file ─────────────────────────────────────────────────────

    [Fact]
    public void A_file_says_of_itself_what_its_spans_are()
    {
        var truth = new SpanTruth(new RandomSpans(1).Next(80, RandomSpans.Noon, 600));
        var file  = Flush(truth.Spans);
        AssertSays(truth, [file]);

        Assert.Equal(truth.Spans.Count, file.Facts.Spans);
        Assert.Equal((truth.Spans.Min(static s => s.StartTimeUnixNano), truth.Spans.Max(static s => s.StartTimeUnixNano)), (file.Facts.Starts.From, file.Facts.Starts.To));
        Assert.Equal(new FileInfo(file.FilePath).Length, file.FileBytes);
        Assert.Empty(file.Replaces);

        // What the table says of a page is what its rows say.
        Assert.InRange(file.Pages.Length, truth.Spans.Count / 40, truth.Spans.Count / 8);
        Read(read =>
        {
            for (int p = 0; p < file.Pages.Length; p++)
            {
                var entry = file.Pages[p];
                var page  = file.OpenPage(p, read);
                var spans = new List<SpanRecord>();
                var rows  = new TimeRange();
                for (int t = 0; t < page.TraceIds.Length; t++)
                {
                    var outline = new TraceOutline();
                    var copies   = new SpanRows();
                    for (int row = page.FirstRows[t]; row < page.FirstRows[t + 1]; row++)
                    {
                        spans.Add(page.ReadSpan(row, t, pools: null));
                        page.CopyTo(copies, row, t, pools: null);
                        outline.Add(copies, copies.Count - 1);
                    }
                    rows.Cover(outline.RowStart);
                }
                var roots = spans.Where(static s => s.ParentSpanId.IsEmpty).ToList();
                Assert.Equal((spans.Count, page.TraceIds.Length, spans.Count(static s => s.Status == SpanStatusCode.Error), roots.Count), (entry.Rows, entry.Traces, entry.Errors, entry.Roots));
                Assert.Equal((spans.Min(static s => s.StartTimeUnixNano), spans.Max(static s => s.StartTimeUnixNano)), (entry.Starts.From, entry.Starts.To));
                Assert.Equal((spans.Min(static s => s.DurationNanos), spans.Max(static s => s.DurationNanos)), (entry.Durations.From, entry.Durations.To));
                Assert.Equal((rows.From, rows.To), (entry.RowStarts.From, entry.RowStarts.To));
                Assert.Equal(roots.Count == 0, entry.RootDurations.IsEmpty);
                if (roots.Count > 0) Assert.Equal((roots.Min(static s => s.DurationNanos), roots.Max(static s => s.DurationNanos)), (entry.RootDurations.From, entry.RootDurations.To));
            }

            Assert.Equal(truth.Spans.Select(static s => s.ServiceName).Distinct().Order(StringComparer.Ordinal), file.ServicesOf(read).Order(StringComparer.Ordinal));
            file.ReadingForTest = static _ => Assert.Fail("read once, and kept");
            Assert.NotEmpty(file.ServicesOf(read));
            file.ReadingForTest = null;
        });
    }

    [Fact]
    public void A_trace_is_found_by_its_id_in_every_page_that_has_it()
    {
        var truth = new SpanTruth(new RandomSpans(2).Next(300, RandomSpans.Noon, 600));
        var file  = Flush(truth.Spans);
        var ids   = truth.Spans.Select(static s => s.TraceId).Distinct().Append(new TraceId(5, 5)).ToArray();
        Read(read =>
        {
            var wanted = ids.Select(static (id, i) => (ulong)TraceDirectory.HashOf(id) << 32 | (uint)i).Order().ToArray();
            var found  = new List<(int Which, int Page)>();
            file.FindPages(wanted, read, found);

            var there = new HashSet<(int, int)>();
            for (int p = 0; p < file.Pages.Length; p++)
                foreach (var id in file.OpenPage(p, read).TraceIds) there.Add((Array.IndexOf(ids, id), p));
            Assert.Equal(there.Order(), found.Order());
        });
    }

    [Fact]
    public void A_damaged_block_of_the_directory_costs_its_own_traces_alone()
    {
        // Three blocks, and the second is damaged.
        var file   = Flush([.. Enumerable.Range(0, 2500).Select(static i => new SpanRecord
        {
            TraceId = new TraceId(83, (ulong)i), SpanId = new SpanId(1), StartTimeUnixNano = RandomSpans.Noon + i, DurationNanos = 1, Name = "n", ServiceName = "s",
        })], size: new PageSize(700, 1 << 20));
        var wanted = Enumerable.Range(0, 2500).Select(static i => (ulong)TraceDirectory.HashOf(new TraceId(83, (ulong)i)) << 32 | (uint)i).Order().ToArray();
        var blocks = new List<long>();
        var found  = new List<(int Which, int Page)>();
        file.ReadingForTest = blocks.Add;
        Read(read => file.FindPages(wanted, read, found));
        Assert.Equal((3, 2500), (blocks.Count, found.Count));

        byte[] bytes = File.ReadAllBytes(file.FilePath);
        bytes[blocks[1] + 50] ^= 0x04;
        string path = NewPath();
        File.WriteAllBytes(path, bytes);
        var damaged = Open(path);
        var others  = new List<(int Which, int Page)>();
        Assert.False(damaged.IsDirectoryLost);
        Read(read => Assert.Throws<InvalidDataException>(() => damaged.FindPages(wanted, read, others)));
        Assert.Equal(found.Take(TraceDirectory.BlockEntries).Concat(found.Skip(2 * TraceDirectory.BlockEntries)), others);
        Assert.True(damaged.IsDirectoryLost);
    }

    /// <summary>
    /// A build that knows no version 5 reads these first bytes before anything else of a file, and its
    /// name for the time it is of: so it finds the file to be newer than itself and leaves it. One it
    /// took for damaged it would delete.
    /// </summary>
    [Fact]
    public void Its_first_bytes_and_its_name_are_what_every_build_looks_at()
    {
        // Two traces go on that an older file counts at other times than their roots are, earlier and later than any span here: this one takes that back, and it is no business of an older build's.
        static SpanRecord Of(ulong trace, ulong id, ulong parent, long start) => new()
        {
            TraceId = new TraceId(80, trace), SpanId = new SpanId(id), ParentSpanId = new SpanId(parent), StartTimeUnixNano = RandomSpans.Noon + start, DurationNanos = 1, Name = "n", ServiceName = "s",
        };
        const long Hour = 3600L * 1_000_000_000;
        var older = Flush([Of(1, 2, 1, -Hour), Of(2, 2, 1, Hour)]);
        var truth = new SpanTruth([.. new RandomSpans(3).Next(20, RandomSpans.Noon, 60), Of(1, 1, 0, 5), Of(2, 1, 0, 6)]);
        var file  = Flush(truth.Spans, [older]);
        long first = truth.Spans.Min(static s => s.StartTimeUnixNano), last = truth.Spans.Max(static s => s.StartTimeUnixNano);
        Assert.True(file.Facts.Reach.From < first && file.Facts.Reach.To > last);

        byte[] bytes = File.ReadAllBytes(file.FilePath);
        Assert.Equal(0x52445443u, BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        Assert.Equal(5, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4)));
        Assert.Equal((uint)truth.Spans.Count, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(6)));
        Assert.Equal(first, BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(10)));
        Assert.Equal(last, BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(18)));

        var    now  = DateTimeOffset.FromUnixTimeMilliseconds(RandomSpans.Noon / 1_000_000 + 7);
        string name = SegmentFormat.NameOf(file.Facts, now);
        Assert.Matches($"^spans-{first}-{last}-{truth.Spans.Count}-[0-9a-f]{{32}}\\.trc$", name);
        Assert.True(SegmentFormat.TryParseName(name, out var said));
        Assert.Equal((first, last, truth.Spans.Count, now.ToUnixTimeMilliseconds()), (said.Starts.From, said.Starts.To, said.Spans, said.NamedAt));
        Assert.NotEqual(name, SegmentFormat.NameOf(file.Facts, now));
    }

    [Theory]
    [InlineData("spans-1-2-3.trc", 1, 2, 3)]                                      // of the first versions, without a nonce
    [InlineData("spans-1-2-3-ab12cd34.trc", 1, 2, 3)]
    [InlineData("spans--5--2-3-ab12cd34.trc", -5, -2, 3)]
    [InlineData("spans-2-1-3-ab12cd34.trc", 1, 2, 3)]
    [InlineData("SPANS-1-2-3-AB12CD34.TRC", 1, 2, 3)]
    [InlineData("spans--9223372036854775808-9223372036854775807-3-ab12cd34.trc", long.MinValue, long.MaxValue, 3)]
    public void A_name_says_what_the_file_has(string name, long first, long last, long spans)
    {
        Assert.True(SegmentFormat.TryParseName(name, out var said));
        Assert.Equal((first, last, spans, 0L), (said.Starts.From, said.Starts.To, said.Spans, said.NamedAt));
    }

    [Theory]
    [InlineData("")]
    [InlineData("spans-.trc")]
    [InlineData("spans.wal")]
    [InlineData("spans-1-2.trc")]
    [InlineData("spans-1-2-.trc")]
    [InlineData("spans-1-2--3.trc")]
    [InlineData("spans-1-2-3-.trc")]
    [InlineData("spans-1-2-3-ab 12.trc")]
    [InlineData("spans-1-2-3-ab12 (2).trc")]
    [InlineData("spans-1-2-3-ab12-cd34.trc")]
    [InlineData("spans-1-2-3-ab12cd34.trc.old")]
    [InlineData("spans-1-2-3-ab12cd34.trc.tmp")]
    [InlineData("copy of spans-1-2-3-ab12cd34.trc")]
    [InlineData("spans-9223372036854775808-2-3-ab12cd34.trc")]
    [InlineData("spans-one-two-three-ab12cd34.trc")]
    [InlineData("spans-1-2-3-08637bd05af770008000000000000000.trc")]              // named in the year 2262, after the last nanosecond
    [InlineData("spans-1-2-3-ffffffffffff70008000000000000000.trc")]
    public void Any_other_name_is_no_segments(string name) => Assert.False(SegmentFormat.TryParseName(name, out _));

    [Fact]
    public void A_name_says_which_files_it_may_have_been_made_of()
    {
        const long Hour = 3_600_000;
        var merged = Said(10, 90, 300, at: 100 * Hour);
        Assert.True(merged.MayBeMadeOf(Said(10, 90, 299, at: 99 * Hour)));
        Assert.True(merged.MayBeMadeOf(Said(20, 30, 5, at: 0)));                    // of an earlier version, whose name says no time
        Assert.True(merged.MayBeMadeOf(Said(10, 90, 300, at: 99 * Hour)));          // a flush that was written again with nothing new
        Assert.False(merged.MayBeMadeOf(Said(10, 90, 301, at: 99 * Hour)));         // it has all spans
        Assert.False(merged.MayBeMadeOf(Said(9, 90, 5, at: 99 * Hour)));
        Assert.False(merged.MayBeMadeOf(Said(10, 91, 5, at: 99 * Hour)));
        Assert.True(merged.MayBeMadeOf(Said(20, 30, 5, at: 124 * Hour)));           // a clock that was set back
        Assert.False(merged.MayBeMadeOf(Said(20, 30, 5, at: 124 * Hour + 1)));      // it came after
        Assert.True(Said(10, 90, 300, at: 0).MayBeMadeOf(Said(20, 30, 5, at: 500 * Hour)));

        static SegmentName Said(long from, long to, long spans, long at) => new(new TimeRange { From = from, To = to }, spans, at);
    }

    [Fact]
    public void The_term_of_a_file_is_counted_from_its_last_span_unless_that_has_yet_to_start()
    {
        var starts = new TimeRange { From = 100, To = 200 };
        foreach (var (written, from) in new[] { (300L, 200L), (200L, 200L), (199L, 199L), (100L, 100L), (99L, 200L), (0L, 200L) })
            Assert.Equal(from, SegmentFormat.TermFrom(starts, written));

        // A file says it of itself, and a merged one of all its sources.
        var spans = new RandomSpans(36);
        var a = Flush(spans.Next(5, RandomSpans.Noon, 30), written: RandomSpans.Noon + 1);
        var b = Flush(spans.Next(5, RandomSpans.Noon, 30), written: RandomSpans.Noon + 2);
        Assert.Equal((RandomSpans.Noon + 1, RandomSpans.Noon + 2, RandomSpans.Noon + 2), (a.Facts.Written, b.Facts.Written, Merge(b, a).Facts.Written));
        foreach (var file in new[] { a, b }) Assert.Equal(SegmentFormat.TermFrom(file.Facts.Starts, file.Facts.Written), file.Facts.TermFrom);

        // Of a merged one it is the last of theirs, and not what the whole of it would make: that is later, with a span from the future in one and spans of before in another.
        const long Hour = 3_600_000_000_000;
        var early = Flush([.. spans.Next(5, RandomSpans.Noon, 30), .. spans.Next(1, RandomSpans.Noon + 9000 * Hour, 30)], written: RandomSpans.Noon + Hour);
        var late  = Flush(spans.Next(5, RandomSpans.Noon + Hour, 30), written: RandomSpans.Noon + 9 * Hour);
        var one   = Merge(early, late);
        Assert.Equal((RandomSpans.Noon + Hour, late.Facts.Starts.To), (early.Facts.TermFrom, late.Facts.TermFrom));
        Assert.Equal((late.Facts.Starts.To, RandomSpans.Noon + 9 * Hour), (one.Facts.TermFrom, SegmentFormat.TermFrom(one.Facts.Starts, one.Facts.Written)));
        Assert.Equal(late.Facts.Starts.To, Merge(Merge(late, a), Merge(b, early)).Facts.TermFrom);
    }

    [Fact]
    public void A_file_of_a_later_version_is_not_taken_for_a_damaged_one()
    {
        var file = Flush(new RandomSpans(4).Next(5, RandomSpans.Noon, 60));
        byte[] bytes = File.ReadAllBytes(file.FilePath);
        bytes[4] = 6;
        string path = NewPath();
        File.WriteAllBytes(path, bytes.AsSpan(0, 40));                  // whatever else a later version may have
        var newer = Assert.Throws<OtherSpanFormatException>(() => SpanSegment.Open(path));
        Assert.Equal((6, true), (newer.Version, newer.IsNewer));

        bytes[4] = 4;
        File.WriteAllBytes(path, bytes);
        var older = Assert.Throws<OtherSpanFormatException>(() => SpanSegment.Open(path));
        Assert.Equal((4, false), (older.Version, older.IsNewer));
    }

    [Fact]
    public void A_byte_changed_or_lost_anywhere_is_found()
    {
        var truth = new SpanTruth(new RandomSpans(5).Next(12, RandomSpans.Noon, 60));
        var old   = Flush(truth.Spans.Take(truth.Spans.Count / 2).ToList());
        var file  = Flush(truth.Spans.Skip(truth.Spans.Count / 2).ToList(), [old]);
        byte[] bytes = File.ReadAllBytes(file.FilePath);
        string path  = NewPath();
        for (int at = 0; at < bytes.Length; at += at < SegmentFormat.HeaderSize || at > bytes.Length - 100 ? 1 : 13)
        {
            if (at is >= SegmentFormat.HeaderUsed and < SegmentFormat.HeaderSize) continue;          // nothing is there yet
            bytes[at] ^= 0x04;
            File.WriteAllBytes(path, bytes);
            bytes[at] ^= 0x04;
            var found = Assert.ThrowsAny<Exception>(() => ReadAll(path));
            if (at is 4 or 5) Assert.IsType<OtherSpanFormatException>(found);        // the version: 1, or 1029
            else Assert.IsType<InvalidDataException>(found);
        }
        for (int length = 0; length < bytes.Length; length += 1 + length / 40)
        {
            File.WriteAllBytes(path, bytes.AsSpan(0, length));
            Assert.Throws<InvalidDataException>(() => ReadAll(path));
        }
        File.WriteAllBytes(path, bytes);
        ReadAll(path);

        static void ReadAll(string path)
        {
            var file = SpanSegment.Open(path);
            try
            {
                Read(read =>
                {
                    using PooledBytes page = new(), index = new(), figures = new();
                    var hashes = new List<ulong>();
                    for (int p = 0; p < file.Pages.Length; p++)
                    {
                        foreach (var id in file.OpenPage(p, read).TraceIds) hashes.Add((ulong)TraceDirectory.HashOf(id) << 32);
                        read.Page.CheckStreams();
                        file.ReadStored(p, page, index, figures);
                        foreach (var stored in new[] { index, figures })
                        {
                            read.Table.Open(stored.WrittenMemory);
                            read.Table.CheckStreams();
                        }
                    }
                    hashes.Sort();
                    file.FindPages([.. hashes], read, []);
                    for (int b = 0; b < file.Outlines.Length; b++) file.OpenOutlines(b, read).CheckStreams();
                    foreach (var part in new[] { SegmentPart.Figures, SegmentPart.Grid, SegmentPart.LateCalls, SegmentPart.Outlines, SegmentPart.PageTable, SegmentPart.Directory })
                        if (file.TryOpen(part, read, out var table)) table.CheckStreams();
                });
            }
            finally { file.LetGo(); }
        }
    }

    /// <summary>
    /// A footer whose checksum holds, and that says what no file is. Whoever reads reckons with a range that ends
    /// before it begins, and with an offset before the first byte, as with any other: such a file is not opened.
    /// </summary>
    [Fact]
    public void What_a_footer_says_that_cannot_be_is_refused()
    {
        var spans = new RandomSpans(6).Next(12, RandomSpans.Noon, 60);
        var old   = Flush(spans.GetRange(0, spans.Count / 2));
        var file  = Flush(spans.GetRange(spans.Count / 2, spans.Count - spans.Count / 2), [old]);
        byte[] bytes = File.ReadAllBytes(file.FilePath);
        long end = file.FileBytes - SegmentFormat.TrailerSize, footerAt = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan((int)end));
        int  length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan((int)end + 8)), parts = 0;
        Assert.Equal(end, footerAt + length);

        Open(With(f => parts = f.Parts.Count));
        Assert.Equal(7, parts);
        foreach (var lie in new Action<SegmentFooter>[]
        {
            static f => f.About.Starts = new() { From = 9, To = 8 },
            static f => f.About.Starts = new(),
            static f => f.About.Reach  = new() { From = f.About.Reach.From, To = f.About.Starts.To - 1 },
            static f => f.About.Reach  = new() { From = f.About.Starts.From + 1, To = f.About.Reach.To },
            static f => f.About.Spans  = 0,
            static f => f.About.Spans  = -4,
            static f => f.About.LateCalls = -1,
            static f => f.About.Generation = -1,
            static f => f.About.TermFrom = f.About.Starts.From - 1,
            static f => f.About.TermFrom = f.About.Starts.To + 1,
            static f => f.About.TermFrom = long.MinValue,
        }) Assert.Contains("cannot be", Assert.Throws<InvalidDataException>(() => SpanSegment.Open(With(lie))).Message);
        foreach (var edge in new Action<SegmentFooter>[] { static f => f.About.TermFrom = f.About.Starts.From, static f => f.About.TermFrom = f.About.Starts.To, static f => f.About.Generation = 0 }) Open(With(edge));

        // A later build may say more of a file. One that says less is of none.
        Open(WithFacts(static facts => [.. facts, 1, -1]));
        Assert.Contains("less of it", Assert.Throws<InvalidDataException>(() => SpanSegment.Open(WithFacts(static facts => facts[..^1]))).Message);
        for (int part = 0; part < parts; part++)
            foreach (var (offset, size) in new[] { (-1L, 0L), (long.MinValue, 0L), (long.MaxValue, 0L), (end, 0L), (0L, -1L), (0L, long.MinValue), (0L, long.MaxValue) })
                Assert.Contains("outside of it", Assert.Throws<InvalidDataException>(() => SpanSegment.Open(With(f =>
                {
                    var (name, at, its) = f.Parts[part];
                    f.Parts[part] = (name, offset == 0 ? at : offset, size == 0 ? its : size);
                }))).Message);

        // And the end of the file, which says where the footer is.
        foreach (long at in new[] { long.MinValue, -1, 0, SegmentFormat.HeaderSize - 1, footerAt, footerAt + 1, end, end + 1, long.MaxValue })
            foreach (int size in new[] { length, 0, -1, int.MinValue, int.MaxValue })
            {
                if ((at, size) == (footerAt, length)) continue;
                byte[] lie = [.. bytes];
                SegmentFormat.WriteTrailer(lie.AsSpan((int)end), at, size);
                string path = NewPath();
                File.WriteAllBytes(path, lie);
                Assert.Contains("does not end", Assert.Throws<InvalidDataException>(() => SpanSegment.Open(path)).Message);
            }
        foreach (int at in new[] { 0, 1, SegmentFormat.HeaderSize - 1 })                 // a footer that goes to its end, and begins in the header
        {
            byte[] lie = [.. bytes];
            SegmentFormat.WriteTrailer(lie.AsSpan((int)end), at, (int)end - at);
            string path = NewPath();
            File.WriteAllBytes(path, lie);
            Assert.Contains("does not end", Assert.Throws<InvalidDataException>(() => SpanSegment.Open(path)).Message);
        }

        string With(Action<SegmentFooter> change)
        {
            var footer = new SegmentFooter();
            using (var read = new SpanTable())
            {
                read.Open(bytes.AsMemory((int)footerAt, length));
                footer.Read(read);
            }
            change(footer);
            return Ends(footer, footer.WriteTo);
        }

        string WithFacts(Func<long[], long[]> change)
        {
            var footer = new SegmentFooter();
            using var read = new SpanTable();
            read.Open(bytes.AsMemory((int)footerAt, length));
            footer.Read(read);
            Assert.Empty(footer.Replaces);
            return Ends(footer, (table, output) =>
            {
                using var values = new Pooled<long>();
                using var fixedBytes = new PooledBytes();
                table.Begin();
                for (int column = 0; column < 3; column++) table.IntChunk(ChunkKind.TableColumn, column, read.Ints(column, parts, values), tryDelta: false);
                long[] facts = change([.. MemoryMarshal.Cast<byte, long>(read.Fixed(3, read.Count(3), sizeof(long), fixedBytes))]);
                table.OpaqueChunk(ChunkKind.TableColumn, 3, facts.Length, MemoryMarshal.AsBytes(facts.AsSpan()));
                return table.Finish(1, 0, 0, output);
            });
        }

        string Ends(SegmentFooter footer, Func<PageAssembler, PooledBytes, int> write)
        {
            using var table  = new PageAssembler(1);
            using var output = new PooledBytes();
            output.Write(bytes.AsSpan(0, (int)footerAt));
            int written = write(table, output);
            SegmentFormat.WriteTrailer(output.GetSpan(SegmentFormat.TrailerSize), footerAt, written);
            output.Advance(SegmentFormat.TrailerSize);
            byte[] all = output.Written.ToArray();
            SegmentFormat.WriteHeader(all, in footer.About);              // it says the same as the footer does
            string path = NewPath();
            File.WriteAllBytes(path, all);
            return path;
        }
    }

    /// <summary>
    /// Tables whose checksums hold, and that say what cannot be of the pages of a file: that one is where no page is, or
    /// has other spans than it has. The first is found when the file is opened, the second when the page is.
    /// </summary>
    [Fact]
    public void What_a_file_says_of_its_pages_that_cannot_be_is_refused()
    {
        var spans = new RandomSpans(7).Next(30, RandomSpans.Noon, 60);
        var old   = Flush(spans.GetRange(0, spans.Count / 2));
        var file  = Flush(spans.GetRange(spans.Count / 2, spans.Count - spans.Count / 2), [old]);
        byte[] bytes = File.ReadAllBytes(file.FilePath);
        long footerAt = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(bytes.Length - SegmentFormat.TrailerSize)), end = file.PlaceOf(SegmentPart.DirectoryBlocks).Offset;
        Assert.True(file.Pages.Length > 1 && file.Outlines.Length > 0);
        Open(With());

        // They are behind the header and before the first of the parts, and not by a byte beyond either.
        foreach (int by in new[] { -1, 0, 1 })
            foreach (bool atEnd in new[] { false, true })
            {
                long Place(int length) => (atEnd ? end - length : SegmentFormat.HeaderSize) + by;
                foreach (string path in new[]
                {
                    With(p => p[1].Offset = Place(p[1].Length)),
                    With(p => p[1].IndexOffset = Place(p[1].IndexLength)),
                    With(p => p[1].FiguresOffset = Place(p[1].FiguresLength)),
                    With(blocks: b => b[0].Offset = Place(b[0].Length)),
                })
                {
                    if (atEnd ? by > 0 : by < 0) Assert.Contains("outside of its pages", Assert.Throws<InvalidDataException>(() => SpanSegment.Open(path)).Message);
                    else Open(path);
                }
            }
        foreach (long far in new[] { long.MinValue, -1, end, long.MaxValue })
            Assert.Contains("outside of its pages", Assert.Throws<InvalidDataException>(() => SpanSegment.Open(With(p => p[0].Offset = far))).Message);

        Assert.Contains("and says it has", Assert.Throws<InvalidDataException>(() => SpanSegment.Open(With(static p => p[0].Rows++))).Message);
        Read(read =>
        {
            var other = Open(With(static p => { p[0].Rows++; p[1].Rows--; }));             // as many together
            Assert.Contains("other rows", Assert.Throws<InvalidDataException>(() => { other.OpenPage(0, read); }).Message);
            Assert.Contains("other rows", Assert.Throws<InvalidDataException>(() => { other.OpenPage(1, read); }).Message);
            other = Open(With(blocks: static b => b[0].Count++));
            Assert.Contains("other traces", Assert.Throws<InvalidDataException>(() => { other.OpenOutlines(0, read); }).Message);
        });

        string With(Action<PageEntry[]>? pages = null, Action<OutlineEntry[]>? blocks = null)
        {
            var entries = file.Pages.ToArray();
            var kept    = file.Outlines.ToArray();
            pages?.Invoke(entries);
            blocks?.Invoke(kept);

            using var table  = new PageAssembler(1);
            using var output = new PooledBytes();
            using var read   = new SpanTable();
            var footer = new SegmentFooter();
            read.Open(bytes.AsMemory((int)footerAt, bytes.Length - SegmentFormat.TrailerSize - (int)footerAt));
            footer.Read(read);
            output.Write(bytes.AsSpan(0, (int)footerAt));
            Put(SegmentPart.Outlines, OutlineTable.Write(kept, table, output));
            Put(SegmentPart.PageTable, PageTable.Write(entries, table, output));
            long at     = output.Length;
            int written = footer.WriteTo(table, output);
            SegmentFormat.WriteTrailer(output.GetSpan(SegmentFormat.TrailerSize), at, written);
            output.Advance(SegmentFormat.TrailerSize);
            string path = NewPath();
            File.WriteAllBytes(path, output.Written.ToArray());
            return path;

            void Put(SegmentPart part, int length) => footer.Parts[footer.Parts.FindIndex(p => p.Part == part)] = (part, output.Length - length, length);
        }
    }

    /// <summary>When the new file cannot be written that is said of nobody it is made of: these are sound, and are merged another time.</summary>
    [Fact]
    public void A_disk_that_takes_no_more_is_no_fault_of_a_source()
    {
        if (!OperatingSystem.IsWindows()) return;                       // elsewhere nobody can keep another from writing
        var spans = new RandomSpans(23).Next(40, RandomSpans.Noon, 60);
        var a     = Flush(spans.GetRange(0, spans.Count / 2));
        var b     = Flush(spans.GetRange(spans.Count / 2, spans.Count - spans.Count / 2), [a]);
        foreach (var size in new[] { new PageSize(1, 1), new PageSize(1000, 1 << 20) })           // pages that are taken over, and such as are made anew
        {
            string path = NewPath();
            FileStream? other = null;
            a.ReadingForTest = at =>
            {
                if (other is not null || !a.Pages.Any(p => p.Offset == at)) return;
                other = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                other.Lock(0, long.MaxValue);
            };
            try { Assert.Throws<IOException>(() => SpanSegmentMerge.Write(path, [a, b], [], null, 1, size)); }
            finally { other?.Dispose(); }
            Assert.NotNull(other);
            a.ReadingForTest = null;
            File.Delete(path);
            Held(SpanSegmentMerge.Write(path, [a, b], [], null, 1, size));
        }
    }

    [Fact]
    public void A_file_stays_readable_for_those_who_hold_it_after_it_is_deleted()
    {
        var truth = new SpanTruth(new RandomSpans(6).Next(20, RandomSpans.Noon, 60));
        string path = NewPath();
        var file = SpanFlush.Write(path, truth.Spans.InMemory(), [], pools: null, zstdQuality: 1, pageSize: Small);
        Assert.True(file.TryHold());
        File.Delete(path);
        file.LetGo();                                   // the store's own hold
        Assert.False(File.Exists(path));
        Assert.Equal(Texts(truth.Spans), Texts(SpansOf(file)));
        file.LetGo();
        Assert.False(file.TryHold());
        Assert.Throws<ObjectDisposedException>(() => SpansOf(file));
    }

    [Fact]
    public void Nothing_is_written_over_and_no_spans_make_no_file()
    {
        var file = Flush(new RandomSpans(7).Next(3, RandomSpans.Noon, 60));
        Assert.Throws<IOException>(() => SpanFlush.Write(file.FilePath, new RandomSpans(8).Next(3, RandomSpans.Noon, 60).InMemory(), [], null, 1));
        Assert.Throws<InvalidOperationException>(() => SpanFlush.Write(NewPath(), default, [], null, 1));
    }

    // ── Traces cut between files ───────────────────────────────────────────

    public static TheoryData<int, int> Cuts()
    {
        var data = new TheoryData<int, int>();
        for (int seed = 10; seed < 22; seed++) data.Add(seed, new[] { 3, 25, 90, 400 }[seed % 4]);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cuts))]
    public void Where_a_flush_falls_into_a_trace_changes_nothing_the_files_say(int seed, int flushSpans)
    {
        var truth = new SpanTruth(new RandomSpans(seed).Next(60, RandomSpans.Noon, 40));
        var files = new List<SpanSegment>();
        foreach (var batch in truth.Spans.Chunk(flushSpans)) files.Add(Flush(batch, files));
        AssertSays(truth, files);
    }

    [Theory]
    [MemberData(nameof(Cuts))]
    public void Which_files_were_merged_changes_nothing_they_say(int seed, int flushSpans)
    {
        var rng   = new Random(seed);
        var all   = new RandomSpans(seed + 100).Next(60, RandomSpans.Noon, 40);
        var files = new List<SpanSegment>();
        var taken = new List<SpanRecord>();
        foreach (var batch in all.Chunk(flushSpans))
        {
            files.Add(Flush(batch, files));
            taken.AddRange(batch);
            if (files.Count < 2 || rng.Next(3) != 0) continue;
            MergeSome();
            AssertSays(new SpanTruth(taken), files);
        }
        while (files.Count > 1) MergeSome();
        AssertSays(new SpanTruth(all), files);

        void MergeSome()
        {
            int from = rng.Next(files.Count - 1), count = rng.Next(2, Math.Min(6, files.Count - from) + 1);
            var some = files.GetRange(from, count);
            var one  = Merge([.. some]);
            Assert.Equal(some.Select(static f => Path.GetFileName(f.FilePath)), one.Replaces);
            files.RemoveRange(from, count);
            files.Insert(from, one);
        }
    }

    /// <summary>
    /// Files are merged by their size, so there may be others between them. And a span whose batch was sent
    /// again is in two of them: the call from it is counted by the first that had both its spans, and by no
    /// page that has both since.
    /// </summary>
    [Theory]
    [MemberData(nameof(Cuts))]
    public void Files_with_others_between_them_are_merged_and_no_call_counts_twice_for_it(int seed, int flushSpans)
    {
        // Not so many files that a flush leaves pages unread that it could find calls in.
        var rng = new Random(seed);
        var all = new RandomSpans(seed + 200, more: false).Next(flushSpans < 10 ? 8 : 50, RandomSpans.Noon, 40);
        for (int i = all.Count / 4; i > 0; i--) all.Insert(rng.Next(all.Count + 1), all[rng.Next(all.Count)]);
        var files = new List<SpanSegment>();
        foreach (var batch in all.Chunk(flushSpans)) files.Add(Flush(batch, files));
        Assert.InRange(files.Sum(static f => f.Pages.Length), 2, TraceJoin.MostPages);
        var truth = new SpanTruth(all);
        AssertSays(truth, files);
        while (files.Count > 1)
        {
            var some = files.OrderBy(_ => rng.Next()).Take(rng.Next(2, 6)).ToArray();
            files.RemoveAll(some.Contains);
            files.Insert(rng.Next(files.Count + 1), Merge(some));
            if (files.Count < 4 || rng.Next(4) == 0) AssertSays(truth, files);
        }
    }

    /// <summary>The directory knows a trace by its number, and two may have one number: what a page has of another is not taken for more of this one.</summary>
    [Fact]
    public void Traces_of_one_number_are_told_apart_by_who_joins_them()
    {
        var truth = new SpanTruth(new RandomSpans(24, numbers: 4).Next(60, RandomSpans.Noon, 40));
        var files = new List<SpanSegment>();
        foreach (var batch in truth.Spans.Chunk(40)) files.Add(Flush(batch, files));
        AssertSays(truth, files);
        AssertSays(truth, [Merge([.. files])]);
    }

    /// <summary>
    /// By trace, the traces by their first start, and behind them those that are longer than a day; within a trace by start, the longer first, and of
    /// those that are alike in that by their ids. Only copies lie as they came.
    /// </summary>
    [Fact]
    public void Spans_lie_in_one_order_however_they_came()
    {
        const long Day = 24L * 3600 * 1_000_000_000;
        using var order = new SpanOrder();
        for (int seed = 0; seed < 40; seed++)
        {
            var rng   = new Random(seed);
            var spans = new List<SpanRecord>();
            for (int i = rng.Next(1, 400); i > 0; i--) spans.Add(new SpanRecord
            {
                TraceId = new TraceId(1, (ulong)Math.Min(rng.Next(1, 20), 8)), SpanId = new SpanId((ulong)rng.Next(1, 5)), StartTimeUnixNano = RandomSpans.Noon + rng.Next(6) * (seed % 2 == 0 ? 1 : Day / 4),
                DurationNanos = rng.Next(3), Name = "n", ServiceName = "s",
            });
            order.Sort(spans.InMemory());

            var traces = spans.Select(static (span, came) => (Span: span, Came: came)).GroupBy(static s => s.Span.TraceId)
                              .Select(static t => (Rows: t.ToArray(), First: t.Min(static s => s.Span.StartTimeUnixNano), Last: t.Max(static s => s.Span.StartTimeUnixNano)))
                              .OrderBy(static t => t.Last - t.First > Day).ThenBy(static t => t.First).ThenBy(static t => t.Rows[0].Came).ToArray();
            Assert.Equal((traces.Length, traces.Count(static t => t.Last - t.First <= Day)), (order.TraceCount, order.FirstLong));
            for (int t = 0; t < traces.Length; t++)
                Assert.Equal(traces[t].Rows.OrderBy(static s => s.Span.StartTimeUnixNano).ThenByDescending(static s => s.Span.DurationNanos).ThenBy(static s => s.Span.SpanId.RawValue).ThenBy(static s => s.Came).Select(static s => s.Came),
                             order.RowsOf(t).ToArray());
            Assert.Equal(Enumerable.Range(0, traces.Length).SelectMany(t => order.RowsOf(t).ToArray()), order.Rows.ToArray());
        }
    }

    /// <summary>
    /// A sender's clock is years off for some spans of a trace, or a trace never ends. Its spans lie last, in pages of
    /// their own: a page is looked into for every time between its first span and its last, and so no other is for its sake.
    /// </summary>
    [Fact]
    public void A_trace_that_is_stretched_over_days_has_pages_of_its_own()
    {
        const long Hour = 3600L * 1_000_000_000;
        var spans  = new RandomSpans(44).Next(100, RandomSpans.Noon, 30);
        long first = spans.Min(static s => s.StartTimeUnixNano), last = spans.Max(static s => s.StartTimeUnixNano);
        var long_  = new List<SpanRecord>();
        foreach (var (trace, apart) in new[] { (1UL, 24 * Hour + 1), (2UL, 400 * 24 * Hour), (3UL, long.MaxValue - RandomSpans.Noon) })
            for (int i = 0; i < 2; i++) long_.Add(new SpanRecord
            {
                TraceId = new TraceId(77, trace), SpanId = new SpanId((ulong)i + 1), StartTimeUnixNano = RandomSpans.Noon + i * apart,
                DurationNanos = 1, Name = "poll", ServiceName = "worker",
            });
        // A day to the nanosecond is no such stretch.
        spans.AddRange(new[] { 0, 24 * Hour }.Select((after, i) => new SpanRecord
        {
            TraceId = new TraceId(78, 1), SpanId = new SpanId((ulong)i + 1), StartTimeUnixNano = RandomSpans.Noon + after, DurationNanos = 1, Name = "poll", ServiceName = "worker",
        }));
        var truth = new SpanTruth([.. long_, .. spans]);
        var a     = Flush([.. long_, .. spans.Take(spans.Count / 2)]);
        var b     = Flush([.. spans.Skip(spans.Count / 2)], [a]);
        AssertSays(truth, [a, b]);
        var one   = Merge(b, a);
        AssertSays(truth, [one]);
        foreach (var file in new[] { a, one })
            Read(read =>
            {
                int pages = 0;
                for (int p = 0; p < file.Pages.Length; p++)
                {
                    var ids    = file.OpenPage(p, read).TraceIds.ToArray();
                    var starts = file.Pages[p].Starts;
                    if (ids.Any(id => id.High == 77))
                    {
                        Assert.All(ids, static id => Assert.Equal(77UL, id.High));
                        pages++;
                    }
                    else if (ids.All(static id => id.High != 78)) Assert.True(starts.IsInside(first, last));
                    else Assert.True(starts.IsInside(RandomSpans.Noon, RandomSpans.Noon + 24 * Hour));
                }
                Assert.Equal(1, pages);
            });
    }

    [Fact]
    public void Traces_that_are_whole_again_leave_no_outline_and_no_call_behind()
    {
        // All parts of every trace meet in small pages here, so every outline and every call kept apart is settled.
        var spans = new RandomSpans(30).Next(40, RandomSpans.Noon, 20).GroupBy(static s => s.TraceId).Where(static t => t.Count() < 16).SelectMany(static t => t)
                                       .OrderBy(static s => s.StartTimeUnixNano).ToList();
        var files = new List<SpanSegment>();
        foreach (var batch in spans.Chunk(10)) files.Add(Flush(batch, files, PageSize.Standard));
        Assert.Contains(files, static f => f.CutTraces > 0);
        Assert.Contains(files, static f => f.Facts.LateCalls > 0 && f.PlaceOf(SegmentPart.LateCalls).Length > 0);

        var one = Held(SpanSegmentMerge.Write(NewPath(), files, [], pools: null, zstdQuality: 1));
        Assert.Equal((1, 0, 0L, 0L), (one.Pages.Length, one.Outlines.Length, one.PlaceOf(SegmentPart.LateCalls).Length, one.Facts.LateCalls));
        AssertSays(new SpanTruth(spans), [one]);

        // And a span that has its parent beside it again says so by its row, not by its id.
        Read(read =>
        {
            var page = one.OpenPage(0, read);
            int orphans = 0;
            for (int t = 0; t < page.TraceIds.Length; t++)
                for (int row = page.FirstRows[t]; row < page.FirstRows[t + 1]; row++)
                {
                    if (page.Parents[row] != 1) continue;
                    Assert.False(page.Ids[page.FirstRows[t]..page.FirstRows[t + 1]].Contains(page.ParentIds[row]));
                    orphans++;
                }
            Assert.InRange(orphans, 1, page.RowCount / 2);
        });
    }

    /// <summary>
    /// Few spans make a full page when their attributes are large, and a trace that has more of them than two pages is cut. A merge takes such pages
    /// over as they lie: to unpack them would be as much work for nothing.
    /// </summary>
    [Fact]
    public void A_page_is_full_by_its_attributes_too()
    {
        var size = new PageSize(100, 9_143);
        Assert.Equal(3_997, size.HeavyBytes);
        byte[] map = [0x81, 0xA1, (byte)'t', 0xDA, 994 >> 8, 994 & 0xFF, .. Enumerable.Repeat((byte)'x', 994)];
        Assert.Equal(1000, map.Length);
        SpanRecord Heavy(int trace, int id, int second) => new()
        {
            TraceId = new TraceId(81, (ulong)trace), SpanId = new SpanId((ulong)id), StartTimeUnixNano = RandomSpans.Noon + second * 1_000_000_000L, DurationNanos = 1, Name = "n", ServiceName = "s", AttributesBytes = map,
        };

        // The spans of the two files take turns in time, so that no page of the one would be the same with those of the other between them.
        var a = Flush([.. Enumerable.Range(0, 40).Select(i => Heavy(i, 1, 2 * i)), .. Enumerable.Range(1, 20).Select(i => Heavy(1000, i, 200 + i))], size: size);
        var b = Flush([.. Enumerable.Range(0, 40).Select(i => Heavy(i + 100, 1, 2 * i + 1))], [a], size);
        int[] tens = [.. Enumerable.Repeat(4, 10)];
        Assert.Equal([.. tens, 8, 8, 4], a.Pages.Select(static p => p.Rows));
        Assert.Equal(tens, b.Pages.Select(static p => p.Rows));

        var one = Held(SpanSegmentMerge.Write(NewPath(), [a, b], [], null, 1, size));
        Assert.Equal(Stored(a).Concat(Stored(b)).Order(StringComparer.Ordinal), Stored(one).Order(StringComparer.Ordinal));

        // A page that is half full stays alone, though there would be room for a small one beside it.
        var three = Flush([Heavy(2001, 1, 300), Heavy(2002, 1, 302), Heavy(2003, 1, 304)], size: size);
        var last  = Flush([Heavy(2004, 1, 301)], [three], size);
        one = Held(SpanSegmentMerge.Write(NewPath(), [three, last], [], null, 1, size));
        Assert.Equal([3, 1], one.Pages.Select(static p => p.Rows));

        // Small ones are unpacked together, as many as come to one page's bytes and no more: all of them at once might be any amount of memory.
        map = [0x81, 0xA1, (byte)'t', 0xDA, 1494 >> 8, 1494 & 0xFF, .. Enumerable.Repeat((byte)'x', 1494)];
        var small = Enumerable.Range(0, 6).Select(i => Flush([Heavy(3000 + i, 1, 400 + i)], size: size)).ToArray();
        one = Held(SpanSegmentMerge.Write(NewPath(), small, [], null, 1, size));
        Assert.Equal([2, 2, 2], one.Pages.Select(static p => p.Rows));

        static List<string> Stored(SpanSegment file)
        {
            var pages = new List<string>();
            using PooledBytes page = new(), index = new(), figures = new();
            for (int p = 0; p < file.Pages.Length; p++)
            {
                file.ReadStored(p, page, index, figures);
                pages.Add(Convert.ToHexString(SHA256.HashData(page.Written)) + Convert.ToHexString(index.Written) + Convert.ToHexString(figures.Written));
            }
            return pages;
        }
    }

    [Fact]
    public void A_page_that_is_full_is_taken_over_as_it_lies()
    {
        var spans = new RandomSpans(31);
        var a = Flush(spans.Next(60, RandomSpans.Noon, 30));
        var b = Flush(spans.Next(60, RandomSpans.Noon + 10_000_000_000L, 30));
        var one = Merge(a, b);

        var had = new HashSet<string>(StringComparer.Ordinal);
        int full = 0;
        foreach (var file in new[] { a, b })
            foreach (var bytes in PagesOf(file))
                if (had.Add(bytes)) full++;
        int kept = PagesOf(one).Count(had.Contains);
        int small = a.Pages.Concat(b.Pages).Count(static p => p.Rows < Small.Rows / 2 && p.AttributeBytes < Small.FullAt(p.Rows, p.AttributeBytes) / 2);
        Assert.True(kept >= full - small && kept > 0, $"{kept} of {full} pages are the same, {small} were small");

        static List<string> PagesOf(SpanSegment file)
        {
            var pages = new List<string>();
            using PooledBytes page = new(), index = new(), figures = new();
            for (int p = 0; p < file.Pages.Length; p++)
            {
                file.ReadStored(p, page, index, figures);
                pages.Add(Convert.ToHexString(page.Written) + Convert.ToHexString(index.Written) + Convert.ToHexString(figures.Written));
            }
            return pages;
        }
    }

    /// <summary>
    /// The indexes and the figures of the pages do not wait in memory for the end of the file: some pages' are written behind them, one after another.
    /// The table says of each page where its are. And the outlines of many traces are in blocks, of which a read of the list opens those of its time.
    /// </summary>
    [Fact]
    public void What_goes_with_the_pages_is_written_as_it_comes_to_be_much()
    {
        var from = Flush(new RandomSpans(37).Next(60, RandomSpans.Noon, 30));
        var rng  = new Random(37);
        var had  = new List<(string Page, string Index, string Figures)>();
        using var writer = new SpanSegmentWriter(NewPath(), 1);
        using PooledBytes page = new(), index = new(), figures = new();
        for (int i = 0; i < 10; i++)
        {
            int p = i % from.Pages.Length;
            from.ReadStored(p, page, index, figures);
            byte[] its = new byte[SpanSegmentWriter.RunBytes / 4 + i];              // nobody looks into it before it is asked
            rng.NextBytes(its);
            uint[] traces = [];
            Read(read => traces = [.. from.OpenPage(p, read).TraceIds.ToArray().Select(static id => TraceDirectory.HashOf(id))]);
            var entry = from.Pages[p] with { IndexLength = its.Length };
            writer.Copy(entry, page.Written, its, figures.WrittenMemory, traces);
            had.Add((Hash(page.Written), Hash(its), Hash(figures.Written)));
        }
        for (int i = 0; i < 2 * OutlineBlock.MostTraces + 5; i++)
        {
            var outline = new TraceOutline { Id = new TraceId(82, (ulong)i), SpanCount = 2, Generation = 1, FirstStart = RandomSpans.Noon + i, LastStart = RandomSpans.Noon + i, FirstService = "s" };
            outline.Services.Add("s");
            writer.Add(outline);
        }
        var file = Held(writer.Finish());

        for (int p = 0; p < had.Count; p++)
        {
            file.ReadStored(p, page, index, figures);
            Assert.Equal(had[p], (Hash(page.Written), Hash(index.Written), Hash(figures.Written)));
        }
        // Four of them are as much as is kept: the first four go behind the fourth page, the next four behind the eighth.
        long[] places = [.. file.Pages.Select(static p => p.IndexOffset)];
        Assert.Equal(places.Order(), places);
        Assert.True(places[0] > file.Pages[3].Offset && places[3] < file.Pages[4].Offset, "the first are behind the fourth page");
        Assert.True(places[4] > file.Pages[7].Offset && places[7] < file.Pages[8].Offset, "the next are behind the eighth page");
        Assert.True(places[8] > file.Pages[9].Offset, "the last are behind the last page");

        Assert.Equal([OutlineBlock.MostTraces, OutlineBlock.MostTraces, 5], file.Outlines.Select(static o => o.Count));
        Read(read => Assert.Equal(Enumerable.Range(0, 2 * OutlineBlock.MostTraces + 5).Select(static i => (ulong)i), OutlinesOf(file, read).Select(static o => o.Id.Low).Order()));

        static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    }

    /// <summary>Where a byte of a part of <paramref name="file"/> is that nothing but its checksum notices.</summary>
    private static IEnumerable<(string Part, long At)> LastBytesOfParts(SpanSegment file)
    {
        foreach (int page in new[] { 0, file.Pages.Length - 1 })
        {
            var entry = file.Pages[page];
            yield return ($"page {page}", entry.Offset + entry.Length - 1);
            yield return ($"index of {page}", entry.IndexOffset + entry.IndexLength - 1);
            yield return ($"figures of {page}", entry.FiguresOffset + entry.FiguresLength - 1);
        }
        foreach (var part in new[] { SegmentPart.Grid, SegmentPart.LateCalls })
        {
            var (offset, length) = file.PlaceOf(part);
            Assert.True(length > 0, $"{part} is not in the file");
            yield return (part.ToString(), offset + length - 1);
        }
        var block = file.Outlines[^1];
        yield return ("outlines", block.Offset + block.Length - 1);
    }

    [Fact]
    public void Damage_in_a_source_stops_the_merge_and_says_whose_it_is()
    {
        var spans = new SpanTruth(new RandomSpans(32).Next(60, RandomSpans.Noon, 30)).Spans;
        var a     = Flush(spans.GetRange(0, spans.Count / 2));
        var b     = Flush(spans.GetRange(spans.Count / 2, spans.Count - spans.Count / 2), [a]);
        byte[] bytes = File.ReadAllBytes(b.FilePath);
        foreach (var (part, at) in LastBytesOfParts(b))
        {
            bytes[at] ^= 1;
            string path = NewPath();
            File.WriteAllBytes(path, bytes);
            bytes[at] ^= 1;
            var damaged = Open(path);                     // the parts it is opened by are sound
            var stopped = Assert.Throws<SegmentReadException>(() => Merge(a, damaged));
            Assert.True(ReferenceEquals(damaged, stopped.File), part);
            Assert.IsType<InvalidDataException>(stopped.InnerException);
        }
    }

    [Fact]
    public void A_merge_whose_own_file_cannot_be_written_blames_no_source()
    {
        var a = Flush(new RandomSpans(35).Next(20, RandomSpans.Noon, 30));
        string path = NewPath();
        File.WriteAllText(path, "somebody else's");
        Assert.Equal(typeof(IOException), Assert.ThrowsAny<IOException>(() => SpanSegmentMerge.Write(path, [a], [], null, 1, Small)).GetType());
    }

    [Fact]
    public void A_merge_can_be_stopped()
    {
        var a = Flush(new RandomSpans(33).Next(20, RandomSpans.Noon, 30));
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        string path = NewPath();
        Assert.Throws<OperationCanceledException>(() => SpanSegmentMerge.Write(path, [a, a], [], null, 1, Small, stopped.Token));
        File.Delete(path);                              // let go of, and the owner's to delete

        // Between any two of its pages.
        using var later = new CancellationTokenSource();
        int pages = 0;
        a.ReadingForTest = at => { if (a.Pages.Any(p => p.Offset == at) && ++pages == 3) later.Cancel(); };
        path = NewPath();
        Assert.Throws<OperationCanceledException>(() => SpanSegmentMerge.Write(path, [a], [], null, 1, new PageSize(1, 1), later.Token));
        Assert.Equal(3, pages);
        File.Delete(path);
    }

    [Fact]
    public void A_merged_file_stands_for_the_files_its_sources_stood_for()
    {
        var spans = new RandomSpans(34);
        var a = Flush(spans.Next(5, RandomSpans.Noon, 30));
        var b = Flush(spans.Next(5, RandomSpans.Noon, 30));
        var one = Held(SpanSegmentMerge.Write(NewPath(), [a, b], ["spans-1-2-3-x.trc", Path.GetFileName(a.FilePath)], null, 1, Small));
        Assert.Equal([Path.GetFileName(a.FilePath), Path.GetFileName(b.FilePath), "spans-1-2-3-x.trc"], one.Replaces);

        // One that is written anew since it could not be listed stands for itself alone.
        var again = Held(SpanFlush.Write(NewPath(), SpansOf(a).InMemory(), [], null, zstdQuality: 1, replaced: ["spans-1-2-3-x.trc"]));
        Assert.Equal(["spans-1-2-3-x.trc"], again.Replaces);
        Assert.Empty(a.Replaces);
    }

    [Fact]
    public void A_file_says_what_came_later_whatever_the_clock_did()
    {
        const long Ms = 1_000_000;
        var spans = new RandomSpans(36);
        var a = Flush(spans.Next(2, RandomSpans.Noon, 30), written: 5_000 * Ms + 7);
        var b = Flush(spans.Next(2, RandomSpans.Noon, 30), [a], written: 9_000 * Ms);
        var c = Flush(spans.Next(2, RandomSpans.Noon, 30), [a, b], written: 1_000 * Ms);           // the clock was set back
        var d = Flush(spans.Next(2, RandomSpans.Noon, 30), [a, b, c], written: 1_001 * Ms);
        var e = Flush(spans.Next(2, RandomSpans.Noon, 30), [a, b, c, d], written: 9_500 * Ms);
        Assert.Equal([5_000, 9_000, 9_001, 9_002, 9_500], new[] { a, b, c, d, e }.Select(static f => f.Facts.Generation));
        Assert.Equal([5_000 * Ms + 7, 9_000 * Ms, 1_000 * Ms, 1_001 * Ms, 9_500 * Ms], new[] { a, b, c, d, e }.Select(static f => f.Facts.Written));

        // Of what a merged file has, the last came as late as that of its sources.
        foreach (SpanSegment[] sources in new[] { new[] { b, a }, [a, c, b], [d, a] })
            Assert.Equal((sources.Max(static f => f.Facts.Generation), sources.Max(static f => f.Facts.Written)), (Merge(sources).Facts.Generation, Merge(sources).Facts.Written));
        Assert.Equal(0, Flush(spans.Next(2, RandomSpans.Noon, 30), written: -1).Facts.Generation);         // a clock from before 1970 is no reason not to write
    }

    // ── What the join does not find ─────────────────────────────────────────

    [Fact]
    public void A_file_that_cannot_be_read_costs_the_join_its_traces_and_no_more()
    {
        var truth = new SpanTruth(new RandomSpans(40).Next(30, RandomSpans.Noon, 20));
        int half  = truth.Spans.Count / 2;
        var first = Flush(truth.Spans.GetRange(0, half), size: PageSize.Standard);           // no trace of it is cut, so it keeps no outline
        byte[] bytes = File.ReadAllBytes(first.FilePath);
        bytes[Assert.Single(first.Pages).Offset + 8] ^= 1;
        string damaged = NewPath();
        File.WriteAllBytes(damaged, bytes);

        var unread = new List<Exception>();
        var second = Flush(truth.Spans.GetRange(half, truth.Spans.Count - half), [Open(damaged)], unread: (_, ex) => unread.Add(ex));
        Assert.All(unread, static ex => Assert.IsType<InvalidDataException>(ex));
        Assert.NotEmpty(unread);
        AssertSays(new SpanTruth(truth.Spans.GetRange(half, truth.Spans.Count - half)), [second]);
    }

    [Fact]
    public void An_outline_some_file_keeps_is_found_without_reading_a_page()
    {
        var truth = new SpanTruth(new RandomSpans(41).Next(40, RandomSpans.Noon, 20));
        var files = new List<SpanSegment>();
        foreach (var batch in truth.Spans.Chunk(truth.Spans.Count / 5 + 1)) files.Add(Flush(batch, files));
        var ids = truth.Spans.Select(static s => s.TraceId).Distinct().ToArray();
        Read(read =>
        {
            int pages = 0;
            foreach (var file in files) file.ReadingForTest = at => { if (file.Pages.Any(p => p.Offset == at)) pages++; };
            var join = new TraceJoin(ids, StartsOf(ids, truth.Spans), [.. files.AsEnumerable().Reverse()], 0, read, null, static (_, ex) => throw ex);
            join.Look(forCalls: false);
            Assert.Equal(0, pages);
            Assert.Equal(ids.Length, join.Traces().Count + join.Older.Count);
            Assert.InRange(join.Older.Count, 5, ids.Length - 1);
            foreach (var (which, outline) in join.Older) Assert.Equal(truth.Row(ids[which]), SpanTruth.Line(outline.ToSummary()));

            // Of all others the rows are read, and no page for those that are known.
            join.Read(calls: null);
            Assert.InRange(pages, 1, files.Sum(static f => f.Pages.Length) - 1);
            Assert.Equal(ids.Length, join.Older.Count);
            foreach (var (which, outline) in join.Older) Assert.Equal(truth.Row(ids[which]), SpanTruth.Line(outline.ToSummary()));
        });
    }

    /// <summary>Of each trace, when its spans among <paramref name="spans"/> started.</summary>
    private static TimeRange[] StartsOf(TraceId[] ids, IEnumerable<SpanRecord> spans)
    {
        var starts = spans.GroupBy(static s => s.TraceId).ToDictionary(static t => t.Key, static t => new TimeRange { From = t.Min(static s => s.StartTimeUnixNano), To = t.Max(static s => s.StartTimeUnixNano) });
        return Array.ConvertAll(ids, id => starts[id]);
    }

    [Fact]
    public void All_pages_with_traces_that_have_no_outline_are_read_and_so_many_for_calls_alone()
    {
        // Some hundred traces in pages of 16 rows, two or three to a page; then a late span of each.
        var before = new RandomSpans(43, more: false).Next(600, RandomSpans.Noon, 300).GroupBy(static s => s.TraceId).Where(static t => t.Count() < 16).SelectMany(static t => t).ToList();
        var ids    = before.Select(static s => s.TraceId).Distinct().ToArray();
        var first  = Flush(before);
        Assert.True(first.Pages.Length > 2 * TraceJoin.MostPages, $"{first.Pages.Length} pages");
        Assert.Empty(first.Outlines);

        int pages = 0;
        first.ReadingForTest = at => { if (first.Pages.Any(p => p.Offset == at)) pages++; };
        var late   = ids.Select(id => Late(before.First(s => s.TraceId.Equals(id)), 1)).ToList();
        var second = Flush(late, [first]);
        Assert.Equal(first.Pages.Length, pages);
        AssertSays(new SpanTruth([.. before, .. late]), [first, second]);

        // Of half of them there are, and pages are read for calls alone only while there are not so many without those.
        pages = 0;
        var known  = ids[..(ids.Length / 2)].ToHashSet();
        var some   = Flush([.. late.Where(s => known.Contains(s.TraceId))], [first]);
        int needed = first.Pages.Length;
        Read(session =>
        {
            for (int p = 0; p < first.Pages.Length; p++)
                if (first.OpenPage(p, session).TraceIds.ToArray().All(known.Contains)) needed--;
        });
        Assert.InRange(needed, TraceJoin.MostPages, first.Pages.Length - 1);
        pages = 0;
        Flush([.. ids.Select(id => Late(before.First(s => s.TraceId.Equals(id)), 2))], [first, some]);
        Assert.Equal(needed, pages);

        // Now they have outlines, and pages are read for their calls: no more than so many, the newest.
        pages = 0;
        var read = new HashSet<long>();
        foreach (var file in new[] { first, second }) file.ReadingForTest = at => { if (file.Pages.Any(p => p.Offset == at)) { pages++; read.Add(at); } };
        var later = ids.Select(id => Late(before.First(s => s.TraceId.Equals(id)), 2)).ToList();
        var third = Flush(later, [first, second]);
        Assert.Equal(TraceJoin.MostPages, pages);
        Assert.Equal(ids.Length, third.CutTraces);
        var truth = new SpanTruth([.. before, .. late, .. later]);
        Read(session => Assert.All(OutlinesOf(third, session), t => Assert.Equal(truth.Row(t.Id), SpanTruth.Line(t.ToSummary()))));
        Assert.All(second.Pages, page => Assert.Contains(page.Offset, read));

        // A span of another service that the trace's first one calls for, a second later each time.
        static SpanRecord Late(SpanRecord parent, int after) => new()
        {
            TraceId = parent.TraceId, SpanId = new SpanId(parent.SpanId.RawValue + (ulong)after), ParentSpanId = parent.SpanId,
            StartTimeUnixNano = parent.StartTimeUnixNano + after * 1_000_000_000L, DurationNanos = 5, Name = "late", ServiceName = "late-" + after,
        };
    }

    /// <summary>A sender that gives no start: its span is of 1970, and nobody else's trace is looked for back to there.</summary>
    [Fact]
    public void A_span_of_another_time_does_not_have_every_file_looked_into()
    {
        const long Day = TraceJoin.WithinNanos;
        var spans = new RandomSpans(45);
        var files = Enumerable.Range(0, 6).Select(d => Flush(spans.Next(20, RandomSpans.Noon - (6 - d) * Day, 30), written: RandomSpans.Noon - (6 - d) * Day)).ToList();
        var asked = new HashSet<SpanSegment>();
        files.ForEach(f => f.ReadingForTest = _ => asked.Add(f));

        var last = SpansOf(files[5]);
        asked.Clear();
        var one  = new SpanRecord { TraceId = last[0].TraceId, SpanId = new SpanId(5_000), ParentSpanId = last[0].SpanId, StartTimeUnixNano = RandomSpans.Noon - Day / 2, DurationNanos = 1, Name = "late", ServiceName = "late" };
        var none = new SpanRecord { TraceId = new TraceId(79, 1), SpanId = new SpanId(1), StartTimeUnixNano = 0, DurationNanos = 1, Name = "no start", ServiceName = "odd" };
        var file = Flush([one, none], files);
        Assert.Equal([files[4], files[5]], asked.OrderBy(files.IndexOf));      // written within a day of the last there is
        Assert.Equal(1, file.CutTraces);
        AssertSays(new SpanTruth([.. files.SelectMany(SpansOf), one, none]), [.. files, file]);
    }

    /// <summary>Of files that were written more than a day before the last one.</summary>
    [Fact]
    public void Older_files_further_than_a_day_away_are_not_looked_into()
    {
        var spans = new RandomSpans(42).Next(10, RandomSpans.Noon, 20);
        var file  = Flush(spans, written: 1);
        var newer = Flush([new SpanRecord { TraceId = new TraceId(79, 1), SpanId = new SpanId(1), StartTimeUnixNano = 0, DurationNanos = 1, Name = "n", ServiceName = "s" }], written: TraceJoin.WithinNanos + 2);
        var ids   = spans.Select(static s => s.TraceId).Distinct().ToArray();
        long last = file.Facts.Starts.To, first = file.Facts.Starts.From;
        Read(read =>
        {
            foreach (var (at, there) in new[] { (last + TraceJoin.WithinNanos, true), (last + TraceJoin.WithinNanos + 1, false), (first - TraceJoin.WithinNanos, true), (first - TraceJoin.WithinNanos - 1, false), (long.MaxValue, false), (long.MinValue, false) })
                Assert.Equal(there ? ids.Length : 0, Found(Array.ConvertAll(ids, _ => new TimeRange { From = at, To = at })));

            // Of each trace by its own times: one that is stretched over years does not have the others looked for everywhere.
            var starts = Array.ConvertAll(ids, _ => new TimeRange { From = long.MaxValue, To = long.MaxValue });
            starts[3] = new() { From = 0, To = long.MaxValue };
            Assert.Equal(1, Found(starts));

            // One that was written a day before the last is looked into whenever its spans were.
            newer = Flush([new SpanRecord { TraceId = new TraceId(79, 2), SpanId = new SpanId(1), StartTimeUnixNano = 0, DurationNanos = 1, Name = "n", ServiceName = "s" }], written: TraceJoin.WithinNanos + 1);
            Assert.Equal(ids.Length, Found(Array.ConvertAll(ids, static _ => new TimeRange { From = long.MaxValue, To = long.MaxValue })));

            int Found(TimeRange[] starts)
            {
                var join = new TraceJoin(ids, starts, [newer, file], 0, read, null, static (_, ex) => throw ex);
                join.Look(forCalls: true);
                int traces = join.Traces().Count;
                join.Read(null);
                Assert.Equal(traces, join.Older.Count);
                return traces;
            }
        });
    }
}
