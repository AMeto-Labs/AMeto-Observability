using System.Buffers.Binary;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// A COLD SEGMENT THIS PROCESS CANNOT READ MAKES ITS OWN WINDOW UNREADABLE, NOT EVERY WINDOW.
///
/// <para>Three things leave a segment on disk and out of the snapshot: a format newer than this
/// build reads (a rollback), damage that took the header with it, and a handle somebody else held
/// through the cold scan's retries. Each used to raise one process-wide flag, so the trace list and
/// the span search answered "part of this window is unreadable" over every window on the install —
/// the last five minutes included — until a roll-forward or a restart. The file's NAME says which
/// window it holds (<c>spans-{min}-{max}-{count}-{nonce}.trc</c>), and the scan read every other
/// file there is.</para>
///
/// <para>The flag remains for what has no window and will not get one: a scan that failed as a
/// whole, and a file this build will never read whose name says nothing (and whose header this build
/// cannot believe). A file held at startup is retried on the maintenance tick and joins the cold tier
/// when it reads, as the scan would have put it there; until then its window is unreadable — every
/// window, if its name says nothing, but by its path, so that the retry takes it back.</para>
/// </summary>
public sealed class ColdUnreadableRangeTests : IDisposable
{
    private const long Ms     = 1_000_000L;
    private const long Second = 1_000 * Ms;
    private const long Hour   = 3_600 * Second;
    private static readonly DateTimeOffset Base = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string            _root = Path.Combine(Path.GetTempPath(), "ameto-unreadable-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;
    private readonly long              _baseNano = Base.ToUnixTimeMilliseconds() * Ms;

    public ColdUnreadableRangeTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_root);
    }

    public void Dispose() => TestDataDirectory.Delete(_root);

    private string Dir(string name)
    {
        string d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    internal static void Write(TraceStorageEngine e, ulong id, long startNano)
        => e.WriteSpan(new SpanIngestItem
        {
            TraceId  = new TraceId(0, id), SpanId = new SpanId(id), ParentSpanId = default,
            StartTimeUnixNano = startNano, DurationNanos = 2 * Ms,
            Name = "GET /orders", ServiceName = "billing",
            Kind = SpanKind.Server, Status = SpanStatusCode.Ok,
        });

    /// <summary>One segment of <paramref name="count"/> one-span traces a millisecond apart, written and flushed by an engine that is then closed; its path.</summary>
    internal static string WriteSegment(string dir, ulong idBase, long firstNano, int count)
    {
        var before = Directory.GetFiles(dir, "*.trc").ToHashSet(StringComparer.Ordinal);
        using (var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance))
        {
            for (int k = 0; k < count; k++) Write(e, idBase + (ulong)k, firstNano + k * Ms);
            e.FlushHotTier();
        }
        return Directory.GetFiles(dir, "*.trc").Single(f => !before.Contains(f));
    }

    internal static Task<TraceListPage> ListAsync(TraceStorageEngine e, long fromNano, long toNano) =>
        e.GetTraceListAsync(
            DateTimeOffset.FromUnixTimeMilliseconds(fromNano / Ms),
            DateTimeOffset.FromUnixTimeMilliseconds(toNano   / Ms),
            serviceName: null, spanName: null, status: null,
            minDurationNanos: null, maxDurationNanos: null, limit: 1000);

    internal static async Task<(int Spans, bool Unreadable)> SearchAsync(TraceStorageEngine e, long fromNano, long toNano)
    {
        var floor = new SpanScanFloor();
        int n = 0;
        await foreach (var _ in e.SearchSpansAsync(
                           DateTimeOffset.FromUnixTimeMilliseconds(fromNano / Ms),
                           DateTimeOffset.FromUnixTimeMilliseconds(toNano   / Ms),
                           limit: 1000, scanFloor: floor))
            n++;
        return (n, floor.Unreadable);
    }

    /// <summary>
    /// Both read paths over one window: whether each called it unreadable, and how much each served.
    /// The list and the search are asked separately because each has its own check.
    /// </summary>
    private async Task<(bool List, bool Search, int Rows, int Spans)> ReadAsync(TraceStorageEngine e, long fromNano, long toNano, string what)
    {
        var page   = await ListAsync(e, fromNano, toNano);
        var search = await SearchAsync(e, fromNano, toNano);
        _out.WriteLine($"{what}: list rows={page.Rows.Count} unreadable={page.Unreadable}; "
                     + $"search spans={search.Spans} unreadable={search.Unreadable}");
        return (page.Unreadable, search.Unreadable, page.Rows.Count, search.Spans);
    }

    internal static void Patch(string path, int offset, ReadOnlySpan<byte> bytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Write);
        fs.Seek(offset, SeekOrigin.Begin);
        fs.Write(bytes);
    }

    internal static byte[] Int64(long v)  { var b = new byte[8]; BinaryPrimitives.WriteInt64LittleEndian(b, v);  return b; }
    internal static byte[] UInt16(ushort v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); return b; }

    /// <summary>
    /// A segment from a newer build, named as every build names one, whose header — in a layout this
    /// build does not know — claims a window two hours later: where the readable segment is.
    /// </summary>
    internal static string MakeNewer(string trc, long headerMin, long headerMax)
    {
        Patch(trc, 4,  UInt16((ushort)(SpanReader.MaxKnownVersion + 5)));
        Patch(trc, 10, Int64(headerMin));
        Patch(trc, 18, Int64(headerMax));
        Assert.Throws<NewerSpanFormatException>(() => SpanReader.ReadSegmentInfo(trc));
        return trc;
    }

    /// <summary>Damaged past reading anything: the footer magic (what a v1 file fails on) and the header magic.</summary>
    internal static string MakeHeaderless(string trc)
    {
        using (var fs = new FileStream(trc, FileMode.Open, FileAccess.Write))
        {
            fs.Seek(-4, SeekOrigin.End);
            fs.Write([0xDE, 0xAD, 0xBE, 0xEF]);
            fs.Seek(0, SeekOrigin.Begin);
            fs.Write([0x00, 0x00, 0x00, 0x00]);
        }
        Assert.False(SpanReader.TryReadHeaderRange(trc, out _, out _));
        return trc;
    }

    [Theory]
    [InlineData("newer")]
    [InlineData("headerless")]
    public async Task A_segment_this_build_cannot_read_makes_only_the_window_its_name_declares_unreadable(string kind)
    {
        string dir    = Dir(kind);
        string lost   = WriteSegment(dir, 1_000, _baseNano, count: 20);            // [Base, Base+19 ms]
        string kept   = WriteSegment(dir, 2_000, _baseNano + 2 * Hour, count: 10); // two hours later, readable
        if (kind == "newer") MakeNewer(lost, _baseNano + 2 * Hour, _baseNano + 2 * Hour + 10 * Second);
        else                 MakeHeaderless(lost);
        long size = new FileInfo(lost).Length;

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        e.LoadColdSegments();

        Assert.True(File.Exists(lost), "a segment this build cannot read was deleted");
        Assert.Equal(size, new FileInfo(lost).Length);
        Assert.Equal(1, e.ColdSegmentCountForTest);
        Assert.False(e.ColdTierIncompleteForTest, "a file whose name declares its window made every window unreadable");
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);                       // no retry reads a newer format or damage
        Assert.Equal(Ameto.Core.QueryAvailability.Available, e.Availability);    // what the disk holds, not a load left unfinished (#94)

        // Over the window the file's name declares: both read paths say part of it is unreadable.
        var over = await ReadAsync(e, _baseNano - Second, _baseNano + Second, "over the file");
        Assert.True(over.List,   "the trace list over the unreadable file's window answered complete");
        Assert.True(over.Search, "the span search over the unreadable file's window answered complete");
        Assert.Equal(0, over.Rows);

        // Two hours later — where a newer header claims to be, which nothing here may believe — the
        // readable segment is read out, and the window is whole.
        var later = await ReadAsync(e, _baseNano + 2 * Hour - Second, _baseNano + 2 * Hour + 11 * Second, "two hours later");
        Assert.False(later.List,   "a window clear of the unreadable file's name was called unreadable by the list");
        Assert.False(later.Search, "a window clear of the unreadable file's name was called unreadable by the search");
        Assert.Equal(10, later.Rows);
        Assert.Equal(10, later.Spans);

        // And an hour before it, where nothing was ever written.
        var before = await ReadAsync(e, _baseNano - 2 * Hour, _baseNano - Hour, "an hour before");
        Assert.False(before.List);
        Assert.False(before.Search);
    }

    [Theory]
    [InlineData("newer")]
    [InlineData("headerless")]
    public async Task A_segment_whose_name_says_nothing_still_makes_every_window_unreadable(string kind)
    {
        string dir  = Dir("nameless-" + kind);
        string file = WriteSegment(dir, 3_000, _baseNano, count: 20);
        if (kind == "newer") MakeNewer(file, _baseNano, _baseNano + 19 * Ms);
        else                 MakeHeaderless(file);
        string nameless = Path.Combine(dir, "spans-20260801-120000.trc");   // two numbers: not a name any build wrote
        File.Move(file, nameless);
        Assert.False(SpanWriter.TryParseSegmentName(nameless, out _, out _));

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        e.LoadColdSegments();

        Assert.True(File.Exists(nameless));
        Assert.True(e.ColdTierIncompleteForTest, "a file that names no window narrowed the claim to some window");
        var far = await ReadAsync(e, _baseNano + 30 * 24 * Hour, _baseNano + 31 * 24 * Hour, "a month later");
        Assert.True(far.List);
        Assert.True(far.Search);
    }

    [Fact]
    public async Task A_cold_scan_that_fails_as_a_whole_still_makes_every_window_unreadable()
    {
        string dir = Dir("scanfail");
        WriteSegment(dir, 4_000, _baseNano, count: 5);

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        e._failColdScanForTest = new IOException("injected: the data directory would not list");
        e.LoadColdSegments();

        Assert.True(e.ColdTierIncompleteForTest);
        Assert.Equal(0, e.UnreadableFileCountForTest);
        var far = await ReadAsync(e, _baseNano + 30 * 24 * Hour, _baseNano + 31 * 24 * Hour, "a month later");
        Assert.True(far.List);
        Assert.True(far.Search);

        // Nothing rescans: Degraded (#94) for the rest of the process, whatever a retry pass does.
        Assert.Equal(Ameto.Core.QueryAvailability.Degraded, e.Availability);
        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());
        Assert.Equal(Ameto.Core.QueryAvailability.Degraded, e.Availability);
    }

    /// <summary>
    /// A SEGMENT HELD THROUGH THE SCAN IS RETRIED, AND JOINS THE TIER WHEN IT READS. Held by a handle
    /// opened without sharing — a sharing violation on Windows, .NET's advisory lock on Linux — for as
    /// long as the test holds it. While held: its window is unreadable on both paths and the rest is
    /// whole; a retry changes nothing; the store is Degraded (#94). Released: the next retry reads it,
    /// with the catalog id its flush gave it, its window is served and whole — and the store is no
    /// longer Degraded, with no restart: its load is finished.
    /// </summary>
    [Fact]
    public async Task A_segment_held_at_startup_is_unreadable_over_its_window_until_a_retry_reads_it()
    {
        string dir  = Dir("held");
        string held = WriteSegment(dir, 5_000, _baseNano, count: 20);
        WriteSegment(dir, 6_000, _baseNano + 2 * Hour, count: 10);

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            e.LoadColdSegments();

            Assert.Equal(1, e.ColdSegmentCountForTest);
            Assert.Equal(1, e.DeferredColdSegmentCountForTest);
            Assert.False(e.ColdTierIncompleteForTest, "a held file whose name declares its window made every window unreadable");
            Assert.Equal(Ameto.Core.QueryAvailability.Degraded, e.Availability);   // a load left unfinished (#94)

            var over = await ReadAsync(e, _baseNano - Second, _baseNano + Second, "held: over the file");
            Assert.True(over.List);
            Assert.True(over.Search);
            Assert.Equal(0, over.Rows);

            var later = await ReadAsync(e, _baseNano + 2 * Hour - Second, _baseNano + 2 * Hour + Second, "held: two hours later");
            Assert.False(later.List);
            Assert.False(later.Search);
            Assert.Equal(10, later.Rows);

            Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());          // still held: nothing joins
            Assert.Equal(1, e.DeferredColdSegmentCountForTest);
            Assert.True((await ListAsync(e, _baseNano - Second, _baseNano + Second)).Unreadable);
            Assert.Equal(Ameto.Core.QueryAvailability.Degraded, e.Availability);
        }

        Assert.Equal(1, e.RetryDeferredColdSegmentsForTest());              // released: it reads, and joins
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(2, e.ColdSegmentCountForTest);
        Assert.Equal(0, e.UnreadableFileCountForTest);

        var served = await ReadAsync(e, _baseNano - Second, _baseNano + Second, "released: over the file");
        Assert.False(served.List,   "a segment the retry read is still reported unreadable by the list");
        Assert.False(served.Search, "a segment the retry read is still reported unreadable by the search");
        Assert.Equal(20, served.Rows);
        Assert.Equal(20, served.Spans);

        // As the startup scan would have put it there: under the id its flush registered, with no
        // second catalog entry for the same file.
        var joined = Assert.Single(e.ColdSegmentsForTest, s => s.FilePath == held);
        Assert.NotEqual(0UL, joined.SegmentId);
        Assert.Equal(2, e.CatalogCountsForTest.Segments);

        // The last deferred file has joined: the load is finished, and the alert evaluator may read
        // the store again — without a restart.
        Assert.Equal(Ameto.Core.QueryAvailability.Available, e.Availability);

        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());              // nothing left to retry
        Assert.Equal(2, e.ColdSegmentCountForTest);
    }

    /// <summary>
    /// A HELD FILE WHOSE NAME SAYS NOTHING IS EVERY WINDOW — UNTIL A RETRY READS IT. Held through the
    /// scan, its header cannot be read either, so nothing says what it holds, and every window is
    /// unreadable on both paths. Not by the process-wide flag, though, which nothing could take back:
    /// by the file's path, so the retry that reads it gives every other window back whole.
    /// </summary>
    [Fact]
    public async Task A_held_file_whose_name_says_nothing_is_unreadable_everywhere_until_a_retry_reads_it()
    {
        string dir      = Dir("held-nameless");
        string written  = WriteSegment(dir, 14_000, _baseNano, count: 20);
        string nameless = Path.Combine(dir, "spans-copy.trc");
        File.Move(written, nameless);
        Assert.False(SpanWriter.TryParseSegmentName(nameless, out _, out _));

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        using (new FileStream(nameless, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            e.LoadColdSegments();

            Assert.Equal(0, e.ColdSegmentCountForTest);
            Assert.Equal(1, e.DeferredColdSegmentCountForTest);
            Assert.False(e.ColdTierIncompleteForTest, "a held file was made unreadable by a flag no retry can take back");

            var far = await ReadAsync(e, _baseNano + 30 * 24 * Hour, _baseNano + 31 * 24 * Hour, "held: a month later");
            Assert.True(far.List,   "a held file that names no window left a window complete on the list");
            Assert.True(far.Search, "a held file that names no window left a window complete on the search");
        }

        Assert.Equal(1, e.RetryDeferredColdSegmentsForTest());
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(0, e.UnreadableFileCountForTest);

        var farAfter = await ReadAsync(e, _baseNano + 30 * 24 * Hour, _baseNano + 31 * 24 * Hour, "released: a month later");
        Assert.False(farAfter.List,   "a window the file read by the retry does not touch stayed unreadable on the list");
        Assert.False(farAfter.Search, "a window the file read by the retry does not touch stayed unreadable on the search");

        var over = await ReadAsync(e, _baseNano - Second, _baseNano + Second, "released: over the file");
        Assert.False(over.List);
        Assert.False(over.Search);
        Assert.Equal(20, over.Rows);
        Assert.Equal(20, over.Spans);
    }

    /// <summary>
    /// THE RANGE GOES AFTER THE PUBLISH. At the instant a retry has read the file and not yet put it
    /// in the snapshot, a read over its window must find it either unreadable or served — never
    /// neither, which is a window read out and labelled complete without the file. And the store is
    /// still Degraded then: a caller that sees Available and then reads must find the segment.
    /// </summary>
    [Fact]
    public async Task A_read_between_a_retry_and_its_publish_still_finds_the_window_unreadable()
    {
        string dir  = Dir("between");
        string busy = WriteSegment(dir, 7_000, _baseNano, count: 20);

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        bool holding = true;
        e._readColdSegmentInfoForTest = path => holding && path == busy
            ? throw new IOException("busy")
            : SpanReader.ReadSegmentInfo(path);
        e.LoadColdSegments();
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);

        holding = false;
        bool asked   = false;
        var  between = default(TraceListPage);
        var  status  = Ameto.Core.QueryAvailability.Closed;
        e._beforeDeferredPublishForTest = () =>
        {
            status  = e.Availability;
            between = Task.Run(() => ListAsync(e, _baseNano - Second, _baseNano + Second)).GetAwaiter().GetResult();
            asked   = true;
        };

        Assert.Equal(1, e.RetryDeferredColdSegmentsForTest());

        Assert.True(asked);
        _out.WriteLine($"between: rows={between.Rows.Count} unreadable={between.Unreadable} availability={status}");
        Assert.True(between.Unreadable || between.Rows.Count == 20,
            "a read between the retry and its publish found the window neither unreadable nor served");
        Assert.Equal(Ameto.Core.QueryAvailability.Degraded, status);     // not Available before the segment is served
        Assert.False((await ListAsync(e, _baseNano - Second, _baseNano + Second)).Unreadable);
        Assert.Equal(Ameto.Core.QueryAvailability.Available, e.Availability);
    }

    /// <summary>
    /// …AND AFTER THE PUBLISH, BEFORE THE RANGE GOES. The segment is in the snapshot and its range is
    /// still recorded: both reads find the window served (and may call it unreadable as well, which
    /// over-reports for an instant and loses nothing). A range removed before the publish — even under
    /// the write lock, before the swap — leaves the span search, which takes its snapshot without that
    /// lock, a window that is neither.
    /// </summary>
    [Fact]
    public async Task A_read_between_a_retry_s_publish_and_its_range_removal_finds_the_window_served()
    {
        string dir  = Dir("after-publish");
        string busy = WriteSegment(dir, 15_000, _baseNano, count: 20);

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        bool holding = true;
        e._readColdSegmentInfoForTest = path => holding && path == busy
            ? throw new IOException("busy")
            : SpanReader.ReadSegmentInfo(path);
        e.LoadColdSegments();

        holding = false;
        bool inSnapshot = false, stillRecorded = false;
        var  page   = default(TraceListPage);
        var  search = default((int Spans, bool Unreadable));
        var  status = Ameto.Core.QueryAvailability.Closed;
        e._afterDeferredPublishForTest = () =>
        {
            inSnapshot    = e.ColdSegmentsForTest.Any(s => s.FilePath == busy);
            stillRecorded = e.ColdRangeUnreadableForTest(_baseNano, _baseNano + 19 * Ms);
            status        = e.Availability;
            page   = Task.Run(() => ListAsync(e, _baseNano - Second, _baseNano + Second)).GetAwaiter().GetResult();
            search = Task.Run(() => SearchAsync(e, _baseNano - Second, _baseNano + Second)).GetAwaiter().GetResult();
        };

        Assert.Equal(1, e.RetryDeferredColdSegmentsForTest());

        _out.WriteLine($"after publish: inSnapshot={inSnapshot} recorded={stillRecorded} availability={status} "
                     + $"list rows={page.Rows?.Count} search spans={search.Spans}");
        Assert.True(inSnapshot, "the seam ran before the segment was published");
        Assert.True(stillRecorded, "the range was removed before the segment was published");
        // Degraded ends with the queue entry, LAST — after the publish and after the range: the store says
        // Available only once a read is sure to find the segment, and the alert evaluator acts on that word.
        Assert.Equal(Ameto.Core.QueryAvailability.Degraded, status);
        Assert.NotNull(page.Rows);
        Assert.Equal(20, page.Rows.Count);
        Assert.Equal(20, search.Spans);
        Assert.False(e.ColdRangeUnreadableForTest(_baseNano, _baseNano + 19 * Ms));   // and gone right after
    }

    /// <summary>
    /// THE SEARCH ASKS BEFORE ITS SNAPSHOT, as the list does. A search that took its cold snapshot
    /// before a retry published the segment walks a tier without it; had it asked about the file's
    /// range after that — after the retry also removed it — it would have called the window complete
    /// with none of the file's spans. The retry runs here from the search's own hook, right after its
    /// snapshot.
    /// </summary>
    [Fact]
    public async Task A_search_whose_snapshot_predates_a_retry_still_reports_the_window_unreadable()
    {
        string dir  = Dir("search-snapshot");
        string busy = WriteSegment(dir, 16_000, _baseNano, count: 20);

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        bool holding = true;
        e._readColdSegmentInfoForTest = path => holding && path == busy
            ? throw new IOException("busy")
            : SpanReader.ReadSegmentInfo(path);
        e.LoadColdSegments();

        holding = false;
        int joined = -1;
        e._searchSnapshotTakenForTest = () => { if (joined < 0) joined = e.RetryDeferredColdSegmentsForTest(); };

        var search = await SearchAsync(e, _baseNano - Second, _baseNano + Second);
        _out.WriteLine($"retry joined {joined}; search spans={search.Spans} unreadable={search.Unreadable}");

        Assert.Equal(1, joined);
        Assert.True(search.Unreadable || search.Spans == 20,
            "a search whose snapshot predates the retry called the window complete without the file's spans");
        e._searchSnapshotTakenForTest = null;
        var again = await SearchAsync(e, _baseNano - Second, _baseNano + Second);
        Assert.False(again.Unreadable);
        Assert.Equal(20, again.Spans);
    }

    /// <summary>
    /// THE LIST ASKS BEFORE ITS SNAPSHOT. A page that took its snapshot before a retry published the
    /// segment walks a cold tier without it; if it asked about the file's range only at the end — where
    /// it asks about vanished regions — it would find the range already gone and call the window
    /// complete with none of the file's rows. The retry runs here from the list's own hook, after the
    /// snapshot and before the cold walk.
    /// </summary>
    [Fact]
    public async Task A_page_whose_snapshot_predates_a_retry_still_reports_the_window_unreadable()
    {
        string dir  = Dir("snapshot");
        string busy = WriteSegment(dir, 13_000, _baseNano, count: 20);

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        bool holding = true;
        e._readColdSegmentInfoForTest = path => holding && path == busy
            ? throw new IOException("busy")
            : SpanReader.ReadSegmentInfo(path);
        e.LoadColdSegments();

        holding = false;
        int joined = -1;
        e._listHotVisitedForTest = _ => { if (joined < 0) joined = e.RetryDeferredColdSegmentsForTest(); };

        var page = await ListAsync(e, _baseNano - Second, _baseNano + Second);
        _out.WriteLine($"retry joined {joined}; page rows={page.Rows.Count} unreadable={page.Unreadable}");

        Assert.Equal(1, joined);
        Assert.True(page.Unreadable || page.Rows.Count == 20,
            "a page whose snapshot predates the retry called the window complete without the file's rows");
        e._listHotVisitedForTest = null;
        Assert.Equal(20, (await ListAsync(e, _baseNano - Second, _baseNano + Second)).Rows.Count);
    }

    /// <summary>
    /// A RETRY ADDS A SEGMENT ONCE. A second pass landing between the first one's read and its publish
    /// — here, re-entered from the seam — reads and publishes the same file; the first must then find
    /// the path in the snapshot and not add it again, or every span in it counts twice.
    /// </summary>
    [Fact]
    public async Task A_deferred_segment_published_by_another_pass_is_not_added_twice()
    {
        string dir  = Dir("twice");
        string busy = WriteSegment(dir, 8_000, _baseNano, count: 20);

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        bool holding = true;
        e._readColdSegmentInfoForTest = path => holding && path == busy
            ? throw new IOException("busy")
            : SpanReader.ReadSegmentInfo(path);
        e.LoadColdSegments();

        holding = false;
        int inner = -1;
        e._beforeDeferredPublishForTest = () =>
        {
            e._beforeDeferredPublishForTest = null;
            inner = e.RetryDeferredColdSegmentsForTest();
        };

        int outer = e.RetryDeferredColdSegmentsForTest();
        _out.WriteLine($"inner pass joined {inner}, outer pass joined {outer}, cold segments {e.ColdSegmentCountForTest}");

        Assert.Equal(1, inner);
        Assert.Equal(0, outer);
        Assert.Equal(1, e.ColdSegmentCountForTest);
        Assert.Equal(20, (await ListAsync(e, _baseNano - Second, _baseNano + Second)).Rows.Count);
        Assert.Equal(20, (await SearchAsync(e, _baseNano - Second, _baseNano + Second)).Spans);
    }

    /// <summary>
    /// GONE BEFORE A RETRY COULD READ IT. Nothing in the engine deletes a file that was not in its
    /// snapshot, so a deferred file that vanishes was, as a rule, moved aside by somebody — an
    /// antivirus's quarantine, the operator's own cure for a file that will not read — and what it held
    /// was never served by this process. Its window stays unreadable; once a second look, ten seconds
    /// on, finds no file either, it is not retried again, and its catalog entry goes, as the next
    /// start's reconcile would drop it. One look is not enough: a restore that renames a copy over the
    /// file shows no file for an instant (<c>DeferredColdSegmentRetryTests</c>). And the store is NOT
    /// Degraded for it after the second (#183 review 2): the load has reached what the disk holds, and a
    /// restart would not find the file either — held Degraded until one, every trace alert rule stayed
    /// silent for the life of the process over a window reported unreadable anyway. The directory still
    /// holds the log this engine has open, so this is a file gone, not a volume.
    /// </summary>
    [Fact]
    public async Task A_deferred_segment_gone_before_its_retry_leaves_its_window_unreadable()
    {
        string dir  = Dir("gone");
        string busy = WriteSegment(dir, 11_000, _baseNano, count: 20);

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        bool holding = true;
        e._readColdSegmentInfoForTest = path => holding && path == busy
            ? throw new IOException("busy")
            : SpanReader.ReadSegmentInfo(path);
        e.LoadColdSegments();
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(1, e.CatalogCountsForTest.Segments);

        holding = false;
        File.Delete(busy);
        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);              // one look: kept, and Degraded
        Assert.Equal(1, e.CatalogCountsForTest.Segments);
        Assert.Equal(Ameto.Core.QueryAvailability.Degraded, e.Availability);
        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());           // the second agrees

        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(0, e.ColdSegmentCountForTest);
        Assert.Equal(0, e.CatalogCountsForTest.Segments);
        Assert.Equal(Ameto.Core.QueryAvailability.Available, e.Availability);
        var over = await ReadAsync(e, _baseNano - Second, _baseNano + Second, "gone: over the file");
        Assert.True(over.List,   "a file that went before it was ever read left its window complete on the list");
        Assert.True(over.Search, "a file that went before it was ever read left its window complete on the search");

        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());
        Assert.Equal(Ameto.Core.QueryAvailability.Available, e.Availability);
    }

    /// <summary>
    /// RETENTION'S BOUND, the same as for a vanished region: once the cutoff has passed a window, the
    /// data in it could not have been asked for anyway, and the file that cannot be read stops being
    /// news. The file itself stays: it is not in the snapshot, so retention does not touch it.
    /// </summary>
    [Fact]
    public async Task Retention_forgets_an_unreadable_window_once_the_cutoff_has_passed_it()
    {
        string dir   = Dir("retention");
        string newer = MakeNewer(WriteSegment(dir, 12_000, _baseNano, count: 20), _baseNano, _baseNano + 19 * Ms);

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        e.LoadColdSegments();
        Assert.True((await ListAsync(e, _baseNano - Second, _baseNano + Second)).Unreadable);

        // Base is months back; a day's TTL puts the cutoff long after it.
        await e.PruneAsync(TimeSpan.FromDays(1));

        Assert.Equal(0, e.UnreadableFileCountForTest);
        Assert.False((await ListAsync(e, _baseNano - Second, _baseNano + Second)).Unreadable);
        Assert.True(File.Exists(newer));
    }

    /// <summary>
    /// …AND KEEPS ONE THE CUTOFF FALLS INSIDE. A file whose window began two days ago and ended twelve
    /// hours ago, under a day's TTL: retention has taken the older half of that window from every
    /// answer, but the newer half is still asked for, and the file still holds it. Only a range WHOLLY
    /// older than the cutoff is forgotten.
    /// </summary>
    [Fact]
    public async Task Retention_keeps_an_unreadable_window_the_cutoff_falls_inside()
    {
        string dir    = Dir("straddle");
        long   now    = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * Ms;
        long   oldest = now - 48 * Hour, newest = now - 12 * Hour;
        using (var w = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance))
        {
            Write(w, 17_000, oldest);
            Write(w, 17_001, newest);
            w.FlushHotTier();
        }
        string trc = MakeNewer(Directory.GetFiles(dir, "*.trc").Single(), oldest, newest);
        Assert.True(SpanWriter.TryParseSegmentName(trc, out long named, out long namedMax));
        Assert.Equal((oldest, newest), (named, namedMax));

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        e.LoadColdSegments();
        Assert.Equal(1, e.UnreadableFileCountForTest);

        await e.PruneAsync(TimeSpan.FromDays(1));

        Assert.Equal(1, e.UnreadableFileCountForTest);
        var recent = await ReadAsync(e, now - 13 * Hour, now - 11 * Hour, "after retention: the window's newer half");
        Assert.True(recent.List,   "retention forgot a window whose newer half is still asked for (list)");
        Assert.True(recent.Search, "retention forgot a window whose newer half is still asked for (search)");
        Assert.True(File.Exists(trc));
    }

    /// <summary>
    /// A MERGED SEGMENT'S NAME DECLARES ITS WINDOW TOO. The unreadable range of a file this build
    /// cannot read is read back from its name, and a merge writes the name of its own output: the
    /// window it declares is the one the merged header holds — the first source's first span to the
    /// last source's last.
    /// </summary>
    [Fact]
    public void A_merged_segment_s_name_declares_the_window_its_header_holds()
    {
        string dir = Dir("merged-name");
        var a = SpanReader.ReadSegmentInfo(WriteSegment(dir, 18_000, _baseNano, count: 10));
        var b = SpanReader.ReadSegmentInfo(WriteSegment(dir, 19_000, _baseNano + Hour, count: 10));

        var merged = SpanWriter.WriteMerged(dir, [a, b], TraceStorageEngine.MergeLimitsFor(24L * 1024 * 1024)).Info;
        _out.WriteLine($"merged: {Path.GetFileName(merged.FilePath)}");

        Assert.True(SpanWriter.TryParseSegmentName(merged.FilePath, out long min, out long max));
        Assert.Equal((merged.MinStartNano, merged.MaxStartNano), (min, max));
        Assert.Equal((_baseNano, _baseNano + Hour + 9 * Ms), (min, max));
        Assert.True(UnreadableRegionLog.TryClaimedRange(merged.FilePath, out min, out max));
        Assert.Equal((_baseNano, _baseNano + Hour + 9 * Ms), (min, max));
    }

    /// <summary>
    /// NAME AND HEADER, JOINED. A deferred file whose header this build can read (a known version) and
    /// whose name claims a different window: both windows are unreadable, and so is everything between
    /// them — one range, their union — while nothing around them is. Never the intersection, never one
    /// of the two alone.
    /// </summary>
    [Fact]
    public async Task A_deferred_file_whose_name_and_header_disagree_is_unreadable_over_both()
    {
        string dir     = Dir("disagree");
        string written = WriteSegment(dir, 9_000, _baseNano, count: 20);       // header: [Base, Base+19 ms]
        string renamed = Path.Combine(dir, $"spans-{_baseNano + Hour}-{_baseNano + Hour + 10 * Ms}-20-abcd1234.trc");
        File.Move(written, renamed);

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        e._readColdSegmentInfoForTest = _ => throw new IOException("busy");
        e.LoadColdSegments();

        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.False(e.ColdTierIncompleteForTest);
        Assert.True(e.ColdRangeUnreadableForTest(_baseNano, _baseNano + 5 * Ms),                    "the header's window");
        Assert.True(e.ColdRangeUnreadableForTest(_baseNano + Hour + Ms, _baseNano + Hour + 2 * Ms), "the name's window");
        Assert.True(e.ColdRangeUnreadableForTest(_baseNano + Hour / 2, _baseNano + Hour / 2),       "between them, inside the union");
        Assert.False(e.ColdRangeUnreadableForTest(_baseNano - Hour, _baseNano - Ms));
        Assert.False(e.ColdRangeUnreadableForTest(_baseNano + Hour + 11 * Ms, _baseNano + 2 * Hour));
        Assert.True((await ListAsync(e, _baseNano - Second, _baseNano + Second)).Unreadable);
    }

    [Fact]
    public void The_claimed_range_is_the_name_joined_with_a_header_this_build_knows()
    {
        string dir = Dir("claim");
        string trc = WriteSegment(dir, 10_000, _baseNano, count: 20);         // name and header: [Base, Base+19 ms]

        Assert.True(UnreadableRegionLog.TryClaimedRange(trc, out long min, out long max));
        Assert.Equal((_baseNano, _baseNano + 19 * Ms), (min, max));

        // The header now claims [Base+10 ms, Base+5 h]: overlapping the name's window, equal to neither,
        // so the union, the intersection and either one alone are four different answers.
        // A header in a layout this build does not know is not believed: the name alone.
        MakeNewer(trc, _baseNano + 10 * Ms, _baseNano + 5 * Hour);
        Assert.True(UnreadableRegionLog.TryClaimedRange(trc, out min, out max));
        Assert.Equal((_baseNano, _baseNano + 19 * Ms), (min, max));

        // A version this build knows: the name and the header, joined.
        Patch(trc, 4, UInt16(SpanWriter.DefaultVersion));
        Assert.True(UnreadableRegionLog.TryClaimedRange(trc, out min, out max));
        Assert.Equal((_baseNano, _baseNano + 5 * Hour), (min, max));

        // A name that says nothing, over a header this build knows: the header alone.
        string nameless = Path.Combine(dir, "spans-copy.trc");
        File.Move(trc, nameless);
        Assert.True(UnreadableRegionLog.TryClaimedRange(nameless, out min, out max));
        Assert.Equal((_baseNano + 10 * Ms, _baseNano + 5 * Hour), (min, max));

        // Neither: no range at all, which the engine reads as every window.
        MakeHeaderless(nameless);
        Assert.False(UnreadableRegionLog.TryClaimedRange(nameless, out _, out _));
    }

    [Theory]
    [InlineData("spans-100-200-3-ab12cd34.trc",  100,  200)]
    [InlineData("spans-100-200-3.trc",           100,  200)]   // the first builds' names, before the nonce
    [InlineData("spans--5-7-1-ff.trc",            -5,    7)]   // a producer's clock before the epoch
    [InlineData("spans-200-100-3-x.trc",         200,  100)]   // as written; the caller orders it
    public void A_segment_name_declares_its_window(string name, long min, long max)
    {
        Assert.True(SpanWriter.TryParseSegmentName(Path.Combine(_root, name), out long a, out long b));
        Assert.Equal((min, max), (a, b));
    }

    [Theory]
    [InlineData("spans-20260801-120000.trc")]
    [InlineData("spans-100-200-3-ab12cd34 - Copy.trc")]
    [InlineData("spans-merge-ab12cd34.trc.mrg.tmp")]
    [InlineData("spans-100-200-3-ab12cd34.trc.tmp")]
    [InlineData("spans-100-200-.trc")]
    [InlineData("spans-100-200-3-.trc")]
    [InlineData("segment-100-200-3.trc")]
    [InlineData("spans-99999999999999999999-1-1.trc")]
    public void A_name_no_build_wrote_declares_nothing(string name) =>
        Assert.False(SpanWriter.TryParseSegmentName(Path.Combine(_root, name), out _, out _));

    [Fact]
    public void The_log_only_ever_widens_a_claim_and_forgets_by_path_or_by_age()
    {
        var log = new UnreadableRegionLog();
        Assert.False(log.Overlaps(long.MinValue, long.MaxValue));

        log.Record("a", 100, 200);
        log.Record("b", 500, 400);                              // reversed: ordered, not dropped
        log.Record("c", 1_000, 1_100);
        log.Record("a", 150, 160);                              // a narrower second claim for the same file
        Assert.Equal(3, log.Count);

        Assert.True(log.Overlaps(100, 100));                    // bounds inclusive, at both ends
        Assert.True(log.Overlaps(200, 300));
        Assert.True(log.Overlaps(195, 205));                    // still the first claim's upper end
        Assert.False(log.Overlaps(201, 399));                   // the gap
        Assert.True(log.Overlaps(450, 450));
        Assert.False(log.Overlaps(501, 999));
        Assert.True(log.Overlaps(0, long.MaxValue));
        Assert.False(log.Overlaps(1_101, long.MaxValue));

        log.Record("d", 180, 450);                              // joins a and b into one range
        Assert.True(log.Overlaps(300, 300));
        Assert.True(log.Remove("d"));
        Assert.False(log.Overlaps(300, 300));                   // removal by path undoes only that file
        Assert.True(log.Overlaps(450, 450));
        Assert.False(log.Remove("d"));

        Assert.Equal(2, log.Forget(1_000));                     // a and b end below the cutoff
        Assert.False(log.Overlaps(0, 999));
        Assert.True(log.Overlaps(1_050, 1_050));
        Assert.Equal(1, log.Count);

        Assert.Equal(0, log.Forget(1_050));                     // c straddles this cutoff: kept whole
        Assert.Equal(1, log.Count);
        Assert.True(log.Overlaps(1_000, 1_000));
        Assert.True(log.Overlaps(1_100, 1_100));
        Assert.Equal(0, log.Forget(1_100));                     // ends AT the cutoff: not wholly older
        Assert.Equal(1, log.Forget(1_101));
        Assert.False(log.Overlaps(long.MinValue, long.MaxValue));
    }

    /// <summary>
    /// ONE REBUILD PER CHANGE OF MANY. Every change rebuilds the merged array reads see; a batch
    /// rebuilds once, when it ends, and what it recorded is invisible until then. A removal of many
    /// paths is one change.
    /// </summary>
    [Fact]
    public void The_log_rebuilds_once_for_a_batch_and_once_for_a_removal_of_many()
    {
        var log = new UnreadableRegionLog();
        int start = log.PublishesForTest;

        using (log.Batch())
        {
            log.Record("a", 100, 200);
            log.Record("b", 300, 400);
            using (log.Batch()) log.Record("c", 500, 600);     // nested: the outer one decides
            Assert.Equal(start, log.PublishesForTest);
            Assert.False(log.Overlaps(0, long.MaxValue));      // recorded, not yet published
            Assert.Equal(3, log.Count);
        }
        Assert.Equal(start + 1, log.PublishesForTest);
        Assert.True(log.Overlaps(150, 150));
        Assert.True(log.Overlaps(550, 550));

        using (log.Batch()) { }                                 // nothing changed: nothing rebuilt
        Assert.Equal(start + 1, log.PublishesForTest);

        Assert.Equal(2, log.RemoveAll(["a", "c", "nope"]));
        Assert.Equal(start + 2, log.PublishesForTest);
        Assert.False(log.Overlaps(150, 150));
        Assert.True(log.Overlaps(350, 350));
        Assert.False(log.Overlaps(550, 550));

        Assert.Equal(0, log.RemoveAll(["a", "nope"]));          // nothing removed: nothing rebuilt
        Assert.Equal(start + 2, log.PublishesForTest);
    }
}
