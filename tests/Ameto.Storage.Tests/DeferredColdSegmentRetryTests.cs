using System.Diagnostics;
using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;
using static Ameto.Storage.Tests.ColdUnreadableRangeTests;

namespace Ameto.Storage.Tests;

/// <summary>
/// THE RETRY OF A SEGMENT STARTUP COULD NOT OPEN: when a file is tried again, how much one pass may
/// do, what a pass does with what it meets, and who runs it. What a read over the file's window says
/// meanwhile is <see cref="ColdUnreadableRangeTests"/>.
///
/// <para>Every file here is "held" by the read seam (<see cref="Reads"/>) rather than by a handle,
/// except where the worker runs on its own: the seam fails the open the way a sharing violation does,
/// and lets a test count opens and act inside one. The engine's clock is the test's
/// (<see cref="Clock"/>), so "not yet", "now" and "out of time" cost nothing.</para>
/// </summary>
public sealed class DeferredColdSegmentRetryTests : IDisposable
{
    private const long Ms     = 1_000_000L;
    private const long Second = 1_000 * Ms;
    private const long Hour   = 3_600 * Second;
    private static readonly DateTimeOffset Base = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string            _root = Path.Combine(Path.GetTempPath(), "ameto-deferred-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;
    private readonly long              _baseNano = Base.ToUnixTimeMilliseconds() * Ms;

    public DeferredColdSegmentRetryTests(ITestOutputHelper output)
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

    /// <summary><paramref name="n"/> segments of ten one-span traces, an hour apart: their paths, in the order the scan lists them.</summary>
    private string[] WriteSegments(string dir, int n)
    {
        var paths = new string[n];
        for (int i = 0; i < n; i++)
            paths[i] = WriteSegment(dir, (ulong)(1_000 * (i + 1)), _baseNano + i * Hour, count: 10);
        Assert.Equal(paths.Order(StringComparer.Ordinal), paths);
        return paths;
    }

    /// <summary>The engine's clock, in milliseconds; only the test moves it.</summary>
    private sealed class Clock
    {
        private long _ms = 1_000_000;
        public long Now => Volatile.Read(ref _ms);
        public void Advance(long ms) => Interlocked.Add(ref _ms, ms);
    }

    /// <summary>
    /// The read seam: a held path fails as a file another process holds open; every open is counted,
    /// and <see cref="OnOpen"/> runs before it with the count so far.
    /// </summary>
    private sealed class Reads
    {
        private readonly HashSet<string> _held = new(StringComparer.Ordinal);
        private int _opens;

        public Action<int, string>? OnOpen;
        public int  Opens => Volatile.Read(ref _opens);
        public void ResetCount() => Volatile.Write(ref _opens, 0);
        public void Hold(params string[] paths)    { lock (_held) foreach (var p in paths) _held.Add(p); }
        public void Release(params string[] paths) { lock (_held) foreach (var p in paths) _held.Remove(p); }
        public void ReleaseAll()                   { lock (_held) _held.Clear(); }

        public SpanSegmentInfo Read(string path)
        {
            int n = Interlocked.Increment(ref _opens);
            OnOpen?.Invoke(n, path);
            lock (_held)
                if (_held.Contains(path))
                    throw new IOException($"busy: {Path.GetFileName(path)} is held open by another process");
            return SpanReader.ReadSegmentInfo(path);
        }
    }

    private static TraceStorageEngine Open(string dir, Reads reads, Clock? clock = null)
    {
        var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        e._readColdSegmentInfoForTest = reads.Read;
        if (clock is not null) e._clockMsForTest = () => clock.Now;
        return e;
    }

    /// <summary>Damaged where a v1 file is — the footer magic — with the header intact: its window can be recorded.</summary>
    private static void CorruptFooter(string trc)
    {
        using var fs = new FileStream(trc, FileMode.Open, FileAccess.Write);
        fs.Seek(-4, SeekOrigin.End);
        fs.Write([0xDE, 0xAD, 0xBE, 0xEF]);
    }

    /// <summary>Creates an NTFS junction. Returns false when the platform will not make one.</summary>
    private static bool TryJunction(string link, string target)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            };
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    private static async Task<bool> WaitUntil(Func<bool> done, TimeSpan within)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.Elapsed > within) return false;
            await Task.Delay(10);
        }
        return true;
    }

    // ── When a file is tried again ──────────────────────────────────────────────

    [Theory]
    [InlineData(0, 10)]
    [InlineData(1, 20)]
    [InlineData(2, 40)]
    [InlineData(3, 80)]
    [InlineData(4, 160)]
    [InlineData(5, 320)]
    [InlineData(6, 600)]
    [InlineData(7, 600)]
    [InlineData(8, 600)]
    [InlineData(int.MaxValue, 600)]
    public void The_wait_before_a_retry_is_ten_seconds_doubled_per_failure_up_to_ten_minutes(int failures, int seconds) =>
        Assert.Equal(seconds * 1_000L, TraceStorageEngine.DeferredRetryDelayMs(failures));

    /// <summary>
    /// A PASS OPENS ONLY WHAT IS DUE. Ten seconds after it was deferred a file is tried; each failure
    /// doubles the wait before the next; a pass a millisecond early opens nothing — not even once the
    /// file would read. The worker's tick asks the engine when the next one is due.
    /// </summary>
    [Fact]
    public async Task A_pass_opens_only_what_is_due_and_each_failure_doubles_the_wait()
    {
        string dir  = Dir("backoff");
        string busy = WriteSegment(dir, 1_000, _baseNano, count: 20);

        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads, clock);
        e.LoadColdSegments();
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn());
        reads.ResetCount();

        long t = clock.Now;
        Assert.Equal(0, e.RetryDeferredColdSegmentsAt(t + 9_999));
        Assert.Equal(0, reads.Opens);                                    // not yet due
        Assert.Equal(0, e.RetryDeferredColdSegmentsAt(t + 10_000));
        Assert.Equal(1, reads.Opens);                                    // due: opened, still held

        clock.Advance(10_000);
        t = clock.Now;
        Assert.Equal(TimeSpan.FromSeconds(20), e.NextDeferredRetryIn()); // one failure: twenty seconds
        Assert.Equal(0, e.RetryDeferredColdSegmentsAt(t + 19_999));
        Assert.Equal(1, reads.Opens);
        Assert.Equal(0, e.RetryDeferredColdSegmentsAt(t + 20_000));
        Assert.Equal(2, reads.Opens);

        clock.Advance(20_000);
        t = clock.Now;
        Assert.Equal(TimeSpan.FromSeconds(40), e.NextDeferredRetryIn()); // two: forty

        reads.ReleaseAll();
        Assert.Equal(0, e.RetryDeferredColdSegmentsAt(t + 39_999));      // released, but not due: the backoff holds
        Assert.Equal(2, reads.Opens);
        Assert.Equal(1, e.RetryDeferredColdSegmentsAt(t + 40_000));
        Assert.Equal(3, reads.Opens);

        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Null(e.NextDeferredRetryIn());
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.Equal(20, (await ListAsync(e, _baseNano - Second, _baseNano + Second)).Rows.Count);
    }

    // ── How much one pass may do ────────────────────────────────────────────────

    /// <summary>
    /// A PASS HAS A BUDGET. It is one tick of the index worker, and that tick's adoption, backfill and
    /// index merge wait behind it, as does a shutdown. Once the budget is spent it opens nothing more;
    /// what it did not reach keeps its due time, so the next tick takes it first.
    /// </summary>
    [Fact]
    public void A_pass_stops_opening_files_once_its_budget_is_spent_and_the_rest_keep_their_turn()
    {
        string dir   = Dir("budget");
        var    files = WriteSegments(dir, 3);

        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(files);
        using var e = Open(dir, reads, clock);
        e.LoadColdSegments();
        Assert.Equal(3, e.DeferredColdSegmentCountForTest);

        reads.ReleaseAll();
        reads.ResetCount();
        reads.OnOpen = (_, _) => clock.Advance(3_000);                   // every open takes three seconds
        clock.Advance(10_000);                                           // all three are due

        Assert.Equal(2, e.RetryDeferredColdSegmentsAt(clock.Now));
        Assert.Equal(2, reads.Opens);                                    // six seconds spent: the third waits
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(TimeSpan.Zero, e.NextDeferredRetryIn());            // still due: first in line
        Assert.Equal(QueryAvailability.Degraded, e.Availability);

        Assert.Equal(1, e.RetryDeferredColdSegmentsAt(clock.Now));
        Assert.Equal(3, reads.Opens);
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.Equal(3, e.ColdSegmentCountForTest);
    }

    /// <summary>
    /// A PASS STOPS AFTER A RUN OF FAILURES WITH ONE CAUSE. A volume that dropped during the scan
    /// defers every file after it with one due time, and each open on it fails, often slowly; eight in
    /// a row and the rest are not opened on this tick — they keep their due time, and the next pass
    /// takes them. A file that reads ends the run: the failures before it and after it are two runs.
    /// </summary>
    [Fact]
    public void A_pass_stops_after_a_run_of_failures_with_one_cause_and_a_read_ends_the_run()
    {
        string dir   = Dir("run");
        var    files = WriteSegments(dir, 10);

        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(files);
        using var e = Open(dir, reads, clock);
        e.LoadColdSegments();
        Assert.Equal(10, e.DeferredColdSegmentCountForTest);
        clock.Advance(10_000);                                                   // all ten are due

        reads.ResetCount();
        Assert.Equal(0, e.RetryDeferredColdSegmentsAt(clock.Now));
        Assert.Equal(TraceStorageEngine.DeferredPassFailureRun, reads.Opens);   // eight, not ten
        Assert.Equal(TimeSpan.Zero, e.NextDeferredRetryIn());                   // the two not reached are still due
        Assert.Equal(0, e.RetryDeferredColdSegmentsAt(clock.Now));
        Assert.Equal(10, reads.Opens);                                           // ...and only they are opened next

        // Each has failed once, and is due twenty seconds after its failure. The fifth now reads.
        reads.Release(files[4]);
        reads.ResetCount();
        clock.Advance(20_000);
        Assert.Equal(1, e.RetryDeferredColdSegmentsAt(clock.Now));
        Assert.Equal(10, reads.Opens);                                           // 4 failures, a read, 5 failures: no run of 8
        Assert.Equal(9, e.DeferredColdSegmentCountForTest);
    }

    /// <summary>
    /// A PASS THE ENGINE CLOSES UNDER ENDS. The host stops while a pass is opening files: the engine
    /// closes for writes and waits for the pass's heavy phase. The pass opens nothing after the close
    /// and publishes and settles nothing — not even what it already read: every file stays deferred,
    /// its range recorded, for the next start. Closed during the first open of three, and during the
    /// last, which leaves only the check after the loop to stop the publish.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task A_pass_the_engine_closes_under_publishes_nothing_and_settles_nothing(int closeDuring)
    {
        string dir   = Dir("close-" + closeDuring);
        var    files = WriteSegments(dir, 3);

        var reads = new Reads();
        reads.Hold(files);
        var  e       = Open(dir, reads);
        Task closing = Task.CompletedTask;
        try
        {
            e.LoadColdSegments();
            Assert.Equal(3, e.DeferredColdSegmentCountForTest);

            reads.ReleaseAll();
            reads.ResetCount();
            reads.OnOpen = (n, _) =>
            {
                if (n != closeDuring + 1) return;
                closing = Task.Run(e.Dispose);                           // the host stops
                SpinWait.SpinUntil(() => e.WritesClosedForTest, TimeSpan.FromSeconds(30));
            };

            int joined = e.RetryDeferredColdSegmentsForTest();

            Assert.True(e.WritesClosedForTest);
            Assert.Equal(0, joined);
            Assert.Equal(closeDuring + 1, reads.Opens);                  // nothing opened after the close
            Assert.Equal(0, e.ColdSegmentCountForTest);                  // nothing published
            Assert.Equal(3, e.DeferredColdSegmentCountForTest);          // nothing settled
            Assert.Equal(3, e.UnreadableFileCountForTest);               // every range still recorded
        }
        finally
        {
            if (!e.WritesClosedForTest) e.Dispose();
            await closing.WaitAsync(TimeSpan.FromSeconds(60));          // the engine's close finishes
        }
    }

    // ── What a pass does with what it meets ────────────────────────────────────

    /// <summary>
    /// NOT GONE: NOT THERE TO LOOK AT. A remount shows the directory empty for a moment — no segment
    /// file, not even the log this engine has open. A deferred file missing then is not a file moved
    /// aside, as the request path does not believe one either (MeetMissingSegmentFile): it is tried
    /// again on its backoff, and joins when the volume is back. Given up on, every deferred file of a
    /// blip was "gone" at once, and the store Degraded until a restart.
    /// </summary>
    [Fact]
    public void A_file_missing_while_the_data_volume_looks_absent_is_retried_not_given_up()
    {
        string real  = Dir("volume-real");
        string empty = Dir("volume-empty");
        string link  = Path.Combine(_root, "volume");
        if (!TryJunction(link, real)) { _out.WriteLine("no junctions on this platform: nothing to assert"); return; }
        try
        {
            string written = WriteSegment(link, 1_000, _baseNano, count: 20);
            var clock = new Clock();
            var reads = new Reads();
            reads.Hold(written);
            using (var e = Open(link, reads, clock))
            {
                e.LoadColdSegments();
                Assert.Equal(1, e.DeferredColdSegmentCountForTest);
                long t = clock.Now;
                reads.ReleaseAll();

                // The directory goes: a DirectoryNotFoundException, tried again.
                Directory.Delete(link);
                Assert.Equal(0, e.RetryDeferredColdSegmentsAt(t + 10_000));
                Assert.Equal(1, e.DeferredColdSegmentCountForTest);

                // It comes back empty: a FileNotFoundException, with no segment file and no log beside it.
                Assert.True(TryJunction(link, empty));
                Assert.Equal(0, e.RetryDeferredColdSegmentsAt(t + 30_000));
                Assert.Equal(1, e.DeferredColdSegmentCountForTest);
                Assert.Equal(QueryAvailability.Degraded, e.Availability);
                Assert.Equal(TimeSpan.FromSeconds(70), e.NextDeferredRetryIn());   // two failures: due forty seconds after the second

                // And with its files.
                Directory.Delete(link);
                Assert.True(TryJunction(link, real));
                Assert.Equal(1, e.RetryDeferredColdSegmentsAt(t + 70_000));
                Assert.Equal(0, e.DeferredColdSegmentCountForTest);
                Assert.Equal(QueryAvailability.Available, e.Availability);
                Assert.Equal(1, e.ColdSegmentCountForTest);
            }
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);          // the junction, not what it points at
        }
    }

    /// <summary>
    /// A CATALOG THAT WILL NOT TAKE THE RETRY'S WRITE costs only what it must. A file the catalog
    /// already names keeps its id — that needs no write. One it has never named (a file copied back
    /// from a backup) joins with id 0, queryable, and is queued for the index worker's adoption, as a
    /// flush queues a segment whose registration failed. Every file joining unnamed and unqueued left
    /// the named ones without their ids and the rest unindexed until a restart.
    /// </summary>
    [Fact]
    public async Task A_catalog_that_refuses_the_retry_keeps_the_ids_it_has_and_queues_the_rest_for_adoption()
    {
        string dir      = Dir("catalog");
        string known    = WriteSegment(dir, 1_000, _baseNano, count: 20);
        string written  = WriteSegment(dir, 2_000, _baseNano + Hour, count: 10);
        string stranger = Path.Combine(dir, $"spans-{_baseNano + Hour}-{_baseNano + Hour + 9 * Ms}-10-0badc0de.trc");
        File.Move(written, stranger);

        var reads = new Reads();
        reads.Hold(known, stranger);
        using var e = Open(dir, reads);
        e.LoadColdSegments();
        Assert.Equal(2, e.DeferredColdSegmentCountForTest);
        Assert.Equal(1, e.CatalogCountsForTest.Segments);                // the stranger's old name was reconciled away

        reads.ReleaseAll();
        e._beforeCatalogRegistrationForTest = () => throw new IOException("injected: the manifest write failed");
        Assert.Equal(2, e.RetryDeferredColdSegmentsForTest());

        Assert.NotEqual(0UL, Assert.Single(e.ColdSegmentsForTest, s => s.FilePath == known).SegmentId);
        Assert.Equal(0UL, Assert.Single(e.ColdSegmentsForTest, s => s.FilePath == stranger).SegmentId);
        Assert.Equal(1, e.CatalogCountsForTest.Segments);
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.Equal(10, (await ListAsync(e, _baseNano + Hour - Second, _baseNano + Hour + Second)).Rows.Count);

        e._beforeCatalogRegistrationForTest = null;
        e.AdoptUnnamedSegments();                                        // the index worker's next tick

        Assert.NotEqual(0UL, Assert.Single(e.ColdSegmentsForTest, s => s.FilePath == stranger).SegmentId);
        Assert.Equal(2, e.CatalogCountsForTest.Segments);
    }

    /// <summary>
    /// A RETRY THAT FINDS WHAT STARTUP WOULD HAVE FOUND does what startup would have done — and the
    /// store is not Degraded for it, as it would not have been at startup: what the disk holds for
    /// this build is not a load left unfinished. A newer format is kept and its window unreadable;
    /// damage with a readable header is deleted, its window recorded, and its catalog entry goes with
    /// the file; damage without one is kept, its name's window unreadable.
    /// </summary>
    [Theory]
    [InlineData("newer")]
    [InlineData("damaged")]
    [InlineData("headerless")]
    public async Task A_retry_that_finds_what_startup_would_have_found_leaves_the_store_as_startup_would_have(string kind)
    {
        string dir  = Dir("found-" + kind);
        string busy = WriteSegment(dir, 1_000, _baseNano, count: 20);
        WriteSegment(dir, 2_000, _baseNano + 2 * Hour, count: 10);

        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads);
        e.LoadColdSegments();
        Assert.Equal(QueryAvailability.Degraded, e.Availability);
        Assert.Equal(2, e.CatalogCountsForTest.Segments);

        switch (kind)                                                    // what it turned out to be, by the retry
        {
            case "newer":      MakeNewer(busy, _baseNano, _baseNano + 19 * Ms); break;
            case "damaged":    CorruptFooter(busy);                             break;
            case "headerless": MakeHeaderless(busy);                            break;
        }
        reads.ReleaseAll();
        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());

        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(1, e.ColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.Equal(kind != "damaged", File.Exists(busy));
        Assert.Equal(kind == "damaged" ? 1 : 2, e.CatalogCountsForTest.Segments);

        var page   = await ListAsync(e, _baseNano - Second, _baseNano + Second);
        var search = await SearchAsync(e, _baseNano - Second, _baseNano + Second);
        Assert.True(page.Unreadable,   "the file's window was called complete by the list");
        Assert.True(search.Unreadable, "the file's window was called complete by the search");

        var later = await ListAsync(e, _baseNano + 2 * Hour - Second, _baseNano + 2 * Hour + Second);
        Assert.False(later.Unreadable);
        Assert.Equal(10, later.Rows.Count);
    }

    /// <summary>
    /// A SEGMENT A RETRY READS TAKES ITS PLACE IN THE ORDER. The snapshot is kept sorted by its newest
    /// span, newest first, and the span search stops on that order: nothing past segment i can start
    /// above segment i's newest span. Appended at the end instead, the newest window on the box is
    /// walked last — and a search for the newest five spans stops before it.
    /// </summary>
    [Fact]
    public async Task A_segment_a_retry_reads_takes_its_place_in_the_snapshot_order()
    {
        string dir = Dir("order");
        WriteSegment(dir, 1_000, _baseNano, count: 10);
        string newest = WriteSegment(dir, 2_000, _baseNano + 2 * Hour, count: 10);
        WriteSegment(dir, 3_000, _baseNano + Hour, count: 10);

        var reads = new Reads();
        reads.Hold(newest);
        using var e = Open(dir, reads);
        e.LoadColdSegments();
        reads.ReleaseAll();
        Assert.Equal(1, e.RetryDeferredColdSegmentsForTest());

        var maxima = e.ColdSegmentsForTest.Select(s => s.MaxStartNano).ToArray();
        Assert.Equal(maxima.OrderDescending(), maxima);
        Assert.Equal(newest, e.ColdSegmentsForTest[0].FilePath);

        var starts = new List<long>();
        await foreach (var s in e.SearchSpansAsync(
                           DateTimeOffset.FromUnixTimeMilliseconds((_baseNano - Second) / Ms),
                           DateTimeOffset.FromUnixTimeMilliseconds((_baseNano + 3 * Hour) / Ms),
                           limit: 5))
            starts.Add(s.StartTimeUnixNano);
        Assert.Equal(5, starts.Count);
        Assert.All(starts, x => Assert.True(x >= _baseNano + 2 * Hour, "the newest spans were not the ones returned"));
    }

    /// <summary>
    /// A SEGMENT THIS PROCESS ALREADY SERVES IS NOT DEFERRED. Its own flush published it before the
    /// scan listed the directory, and an antivirus scanning the fresh file held it through every one
    /// of the scan's retries. Deferred, its window read as unreadable and the store as Degraded for a
    /// file in the snapshot.
    /// </summary>
    [Fact]
    public async Task A_segment_this_process_flushed_before_the_scan_is_not_deferred_when_the_scan_cannot_open_it()
    {
        string dir = Dir("own-flush");
        var reads  = new Reads();
        using var e = Open(dir, reads);
        for (int k = 0; k < 20; k++) Write(e, 1_000 + (ulong)k, _baseNano + k * Ms);
        e.FlushHotTier();
        string own = Directory.GetFiles(dir, "*.trc").Single();
        Assert.Equal(1, e.ColdSegmentCountForTest);

        reads.Hold(own);
        reads.ResetCount();
        e.LoadColdSegments();

        Assert.True(reads.Opens >= 1, "the scan never tried the file");
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(0, e.UnreadableFileCountForTest);
        Assert.Equal(1, e.ColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);

        var page   = await ListAsync(e, _baseNano - Second, _baseNano + Second);
        var search = await SearchAsync(e, _baseNano - Second, _baseNano + Second);
        Assert.False(page.Unreadable);
        Assert.False(search.Unreadable);
        Assert.Equal(20, page.Rows.Count);
        Assert.Equal(20, search.Spans);
    }

    /// <summary>
    /// ONE REBUILD FOR THE SCAN, ONE FOR A PASS. The unreadable ranges are rebuilt — a sort of all of
    /// them — on every change; the scan records its deferred files as one change, and a pass removes
    /// the files it read as one, after its publish.
    /// </summary>
    [Fact]
    public void The_scan_records_its_deferred_files_in_one_rebuild_and_a_pass_removes_them_in_one()
    {
        string dir   = Dir("rebuilds");
        var    files = WriteSegments(dir, 5);

        var reads = new Reads();
        reads.Hold(files);
        using var e = Open(dir, reads);
        int start = e.UnreadablePublishesForTest;

        e.LoadColdSegments();
        Assert.Equal(5, e.UnreadableFileCountForTest);
        Assert.Equal(start + 1, e.UnreadablePublishesForTest);

        reads.ReleaseAll();
        Assert.Equal(5, e.RetryDeferredColdSegmentsForTest());
        Assert.Equal(0, e.UnreadableFileCountForTest);
        Assert.Equal(start + 2, e.UnreadablePublishesForTest);
    }

    // ── Who runs it ─────────────────────────────────────────────────────────────

    /// <summary>
    /// THE INDEX WORKER RETRIES BY ITSELF. Nothing in this test calls a retry: the worker runs on
    /// pacing shrunk to milliseconds and an engine clock a thousand times fast, a file is held
    /// through the scan and released, and the worker's ticks read it — the store Available again
    /// with no restart. Its first tick runs before the cold scan ends, with nothing deferred yet, as
    /// on a data directory whose scan outlasts the start delay: a worker that slept Quiet then — an
    /// hour, here — would retry nothing within the test.
    /// </summary>
    [Fact]
    public async Task The_index_worker_retries_a_held_segment_by_itself_and_the_store_is_no_longer_degraded()
    {
        string dir  = Dir("worker");
        string held = WriteSegment(dir, 1_000, _baseNano, count: 20);
        WriteSegment(dir, 2_000, _baseNano + 2 * Hour, count: 10);

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        e._clockMsForTest = static () => Environment.TickCount64 * 1_000;    // ten seconds of backoff: ten milliseconds
        var pacing = new TraceWorkerPacing(
            StartDelay:  TimeSpan.Zero,
            IdlePause:   TimeSpan.FromMilliseconds(10),
            EagerPause:  TimeSpan.FromMilliseconds(10),
            Quiet:       TimeSpan.FromHours(1),
            DeferredMin: TimeSpan.FromMilliseconds(10),
            DeferredMax: TimeSpan.FromMilliseconds(100));
        using var worker = new TraceIndexBackfillWorker(
            e, new TraceIndexOptions(TraceIndexBackfillMode.Idle) { Pacing = pacing },
            NullLogger<TraceIndexBackfillWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await WaitUntil(() => worker.TicksForTest >= 1, TimeSpan.FromSeconds(30)), "the worker never ticked");

            using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                e.LoadColdSegments();
                Assert.Equal(1, e.DeferredColdSegmentCountForTest);
                Assert.Equal(QueryAvailability.Degraded, e.Availability);

                int ticks = worker.TicksForTest;
                Assert.True(await WaitUntil(() => worker.TicksForTest >= ticks + 3, TimeSpan.FromSeconds(30)),
                    "the worker slept through a load that deferred a file after its first tick");
                Assert.Equal(1, e.DeferredColdSegmentCountForTest);      // still held: its retries fail
            }

            Assert.True(await WaitUntil(() => e.DeferredColdSegmentCountForTest == 0, TimeSpan.FromSeconds(30)),
                "the worker did not read the released segment");
            Assert.Equal(QueryAvailability.Available, e.Availability);
            Assert.Equal(2, e.ColdSegmentCountForTest);
            var page = await ListAsync(e, _baseNano - Second, _baseNano + Second);
            Assert.False(page.Unreadable);
            Assert.Equal(20, page.Rows.Count);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }
}
