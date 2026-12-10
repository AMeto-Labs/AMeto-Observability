using System.Diagnostics;
using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;
using static Ameto.Storage.Tests.ColdUnreadableRangeTests;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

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

    private static TraceStorageEngine Open(string dir, Reads reads, Clock? clock = null, Lines? lines = null)
    {
        var e = new TraceStorageEngine(dir, (Microsoft.Extensions.Logging.ILogger<TraceStorageEngine>?)lines
                                            ?? NullLogger<TraceStorageEngine>.Instance);
        e._readColdSegmentInfoForTest = reads.Read;
        if (clock is not null) e._clockMsForTest = () => clock.Now;
        return e;
    }

    /// <summary>Every line the engine logs, with its level.</summary>
    private sealed class Lines : Microsoft.Extensions.Logging.ILogger<TraceStorageEngine>
    {
        private readonly List<(MsLogLevel Level, string Message)> _lines = [];

        public (MsLogLevel Level, string Message)[] All { get { lock (_lines) return [.. _lines]; } }

        /// <summary>The one line at <paramref name="level"/> that names <paramref name="file"/> and says <paramref name="saying"/>.</summary>
        public string About(MsLogLevel level, string file, string saying = "") =>
            Assert.Single(All, l => l.Level == level
                                 && l.Message.Contains(file,   StringComparison.Ordinal)
                                 && l.Message.Contains(saying, StringComparison.Ordinal)).Message;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(MsLogLevel level) => true;

        public void Log<TState>(MsLogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state,
                                Exception? error, Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add((level, formatter(state, error)));
        }
    }

    /// <summary>Damaged where a v1 file is — the footer magic — with the header intact: its window can be recorded.</summary>
    private static void CorruptFooter(string trc)
    {
        using var fs = new FileStream(trc, FileMode.Open, FileAccess.Write);
        fs.Seek(-4, SeekOrigin.End);
        fs.Write([0xDE, 0xAD, 0xBE, 0xEF]);
    }

    /// <summary>
    /// Points <paramref name="link"/> at the directory <paramref name="target"/>: an NTFS junction on
    /// Windows — no privilege needed, as a symbolic link would — and a symbolic link elsewhere. Either
    /// one is a data directory that can go away and come back, with whatever behind it, while the
    /// engine holds its path. A link that cannot be made fails the test: nothing here may pass by
    /// asserting nothing.
    /// </summary>
    internal static void Link(string link, string target)
    {
        MakeLink(link, target);
        Assert.True(Directory.Exists(link), "the link does not lead to a directory");
    }

    /// <summary>
    /// The link <see cref="Link"/> makes, whether or not anything is at <paramref name="target"/>: a data
    /// directory left where it is while what it leads to is gone (#194 round 3). Windows makes the
    /// junction all the same, measured.
    /// </summary>
    private static void MakeLink(string link, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            };
            using var p = Process.Start(psi)!;
            string said = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit();
            Assert.True(p.ExitCode == 0, $"mklink /J failed ({p.ExitCode}): {said}");
        }
        else Directory.CreateSymbolicLink(link, target);
    }

    /// <summary>
    /// Removes the link itself, not what it points at: <see cref="Directory.Delete(string)"/> on a
    /// junction, or on a symbolic link to a directory, takes the link alone. A symbolic link that leads
    /// nowhere is no directory on Linux, and File.Delete takes that link alone.
    /// </summary>
    internal static void Unlink(string link)
    {
        if (Directory.Exists(link)) Directory.Delete(link);
        else if (File.Exists(link)) File.Delete(link);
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
    /// file would read. The wait counts from the END of the failed attempt: an open that took seven
    /// seconds to fail is due forty seconds after it failed, not thirty-three — counted from the pass's
    /// start, a slow open came back due early, and on a dead share the pass's first file was opened
    /// again before the second had been tried once. The worker's tick asks the engine when the next one
    /// is due.
    /// </summary>
    [Fact]
    public async Task A_pass_opens_only_what_is_due_and_each_failure_doubles_the_wait_from_its_end()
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

        clock.Advance(9_999);
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);
        Assert.Equal(0, reads.Opens);                                    // not yet due
        clock.Advance(1);
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);
        Assert.Equal(1, reads.Opens);                                    // due: opened, still held
        Assert.Equal(TimeSpan.FromSeconds(20), e.NextDeferredRetryIn()); // one failure: twenty seconds

        clock.Advance(19_999);
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);
        Assert.Equal(1, reads.Opens);
        clock.Advance(1);
        reads.OnOpen = (_, _) => clock.Advance(7_000);                   // this open takes seven seconds to fail
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);
        reads.OnOpen = null;
        Assert.Equal(2, reads.Opens);
        Assert.Equal(TimeSpan.FromSeconds(40), e.NextDeferredRetryIn()); // two: forty, from the failure

        reads.ReleaseAll();
        clock.Advance(39_999);
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);           // released, but not due: the backoff holds
        Assert.Equal(2, reads.Opens);
        clock.Advance(1);
        Assert.Equal(1, e.RetryDeferredColdSegments().Joined);
        Assert.Equal(3, reads.Opens);

        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Null(e.NextDeferredRetryIn());
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.Equal(20, (await ListAsync(e, _baseNano - Second, _baseNano + Second)).Rows.Count);
    }

    /// <summary>
    /// THE LONGEST WAITING FIRST. Twenty files deferred together, every open failing at once — a share
    /// that refuses them all — and a tick every ten seconds: each pass stops after eight failures in a
    /// row. The third pass must reach the four files nobody has tried yet before it opens again the
    /// eight the first pass failed on, which are due again by then. In the queue's order it opened
    /// those eight once more and never the last four; with a few hundred files ahead, a file that would
    /// read waited minutes, not ten seconds.
    /// </summary>
    [Fact]
    public void A_pass_opens_the_files_waiting_longest_first_so_every_file_is_tried_before_any_is_tried_again()
    {
        string dir   = Dir("order-of-due");
        var    files = WriteSegments(dir, 20);

        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(files);
        using var e = Open(dir, reads, clock);
        e.LoadColdSegments();
        Assert.Equal(20, e.DeferredColdSegmentCountForTest);

        var opened = new List<string>();
        reads.OnOpen = (_, path) => { lock (opened) opened.Add(path); };
        for (int pass = 1; pass <= 3; pass++)
        {
            clock.Advance(10_000);
            Assert.False(e.RetryDeferredColdSegments().MoreDue);         // each stopped by its run of failures
            Assert.Equal(8 * pass, opened.Count);
        }

        Assert.Equal(files.Order(StringComparer.Ordinal), opened.Distinct().Order(StringComparer.Ordinal));
        _out.WriteLine("opened: " + string.Join(", ", opened.Select(p => Array.IndexOf(files, p))));
    }

    /// <summary>
    /// …AND OF TWO DUE AT ONCE, THE NEWER WINDOW: the one the trace list and the alert rules read. Three
    /// files deferred by one scan are opened newest window first — though the scan lists them oldest
    /// first, and its clock moves while it does: every file it defers shares one due time. Each with its
    /// own, the oldest window was due first and opened first. Then the one tried first and failed is
    /// opened after the two that waited longer — oldest due time first, whatever the window.
    /// </summary>
    [Fact]
    public void Of_files_due_together_a_pass_opens_the_newest_window_first()
    {
        string dir   = Dir("order-of-windows");
        var    files = WriteSegments(dir, 3);                            // their windows: an hour apart, oldest first

        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(files);
        using var e = Open(dir, reads, clock);
        reads.OnOpen = (_, _) => clock.Advance(1_000);                   // the scan's opens take time, as they do
        e.LoadColdSegments();
        Assert.True(reads.Opens >= 3, "the scan opened fewer files than it deferred");

        var opened = new List<string>();
        reads.OnOpen = (n, path) =>
        {
            lock (opened) opened.Add(path);
            if (opened.Count == 1) clock.Advance(5_000);                 // the first open spends the budget
        };
        clock.Advance(10_000);
        var first = e.RetryDeferredColdSegments();
        Assert.False(first.MoreDue);                                     // a failure spent it: nothing answered
        Assert.Equal(new[] { files[2] }, opened);                        // the newest window first

        clock.Advance(20_000);                                           // the newest is due again; the others waited longer
        Assert.False(e.RetryDeferredColdSegments().MoreDue);
        Assert.Equal(new[] { files[2], files[1], files[0], files[2] }, opened);
    }

    // ── How much one pass may do ────────────────────────────────────────────────

    /// <summary>
    /// A PASS HAS A BUDGET. It is one tick of the index worker, and that tick's adoption, backfill and
    /// index merge wait behind it, as does a shutdown. Once the budget is spent it opens nothing more;
    /// what it did not reach keeps its due time, so the next tick takes it first — and the pass says it
    /// stopped short, so the worker comes back after its short pause rather than its floor.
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

        var first = e.RetryDeferredColdSegments();
        Assert.Equal(new TraceStorageEngine.DeferredRetryPass(2, MoreDue: true), first);
        Assert.Equal(2, reads.Opens);                                    // six seconds spent: the third waits
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(TimeSpan.Zero, e.NextDeferredRetryIn());            // still due: first in line
        Assert.Equal(QueryAvailability.Degraded, e.Availability);

        Assert.Equal(new TraceStorageEngine.DeferredRetryPass(1, MoreDue: false), e.RetryDeferredColdSegments());
        Assert.Equal(3, reads.Opens);
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.Equal(3, e.ColdSegmentCountForTest);
    }

    /// <summary>
    /// THE BUDGET IS FIVE SECONDS, to the millisecond: a pass that has run 4 999 ms opens one more file,
    /// one that has run 5 000 ms opens none. The figure is the one the worker's pacing and the
    /// documentation are written around; a budget a second longer or shorter passes every other test.
    /// </summary>
    [Fact]
    public void A_pass_s_budget_is_five_seconds()
    {
        string dir   = Dir("budget-exact");
        var    files = WriteSegments(dir, 3);

        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(files);
        using var e = Open(dir, reads, clock);
        e.LoadColdSegments();

        reads.ReleaseAll();
        reads.ResetCount();
        reads.OnOpen = (n, _) => clock.Advance(n == 1 ? 4_999 : 1);      // after two opens: exactly 5 000 ms
        clock.Advance(10_000);

        Assert.Equal(new TraceStorageEngine.DeferredRetryPass(2, MoreDue: true), e.RetryDeferredColdSegments());
        Assert.Equal(2, reads.Opens);                                    // at 4 999 ms the second; at 5 000 ms not the third
    }

    /// <summary>
    /// …AND A BUDGET ONLY FAILURES SPENT SAYS NOTHING MORE IS DUE. Seven opens that each take 0.72 s to
    /// fail spend five seconds before a run of eight is counted, and the pass stops on its budget — over
    /// a volume that is not answering. Saying "more is due" brought the worker back after its short pause
    /// to the same refusals; nothing answered, so the floor is the point, as after a run. One file that
    /// answers in the same pass — it reads, or a look sees it damaged, gone or newer — and the budget
    /// then says more is due.
    /// </summary>
    [Theory]
    [InlineData("none")]
    [InlineData("reads")]
    [InlineData("damaged")]
    [InlineData("gone")]
    [InlineData("newer")]
    public void A_pass_whose_budget_only_failures_spent_says_nothing_more_is_due(string first)
    {
        string dir   = Dir("budget-failures-" + first);
        var    files = WriteSegments(dir, 12);

        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(files);
        using var e = Open(dir, reads, clock);
        e.LoadColdSegments();

        string answering = files[11];                                    // opened first: the newest window
        if (first != "none") reads.Release(answering);
        switch (first)
        {
            case "damaged": CorruptFooter(answering);                                                    break;
            case "gone":    File.Delete(answering);                                                      break;
            case "newer":   MakeNewer(answering, _baseNano + 11 * Hour, _baseNano + 11 * Hour + 9 * Ms); break;
        }
        reads.ResetCount();
        reads.OnOpen = (_, _) => clock.Advance(720);
        clock.Advance(10_000);

        var pass = e.RetryDeferredColdSegments();
        Assert.Equal(7, reads.Opens);                                    // 7 × 720 ms: the budget, before a run of eight
        Assert.Equal(first == "reads" ? 1 : 0, pass.Joined);
        Assert.Equal(first != "none", pass.MoreDue);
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
        var first = e.RetryDeferredColdSegments();
        Assert.Equal(8, reads.Opens);                                            // eight — the documented run — not ten
        Assert.False(first.MoreDue);                                             // not the budget: the worker's floor stands
        Assert.Equal(TimeSpan.Zero, e.NextDeferredRetryIn());                   // the two not reached are still due
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);
        Assert.Equal(10, reads.Opens);                                           // ...and only they are opened next

        // Each has failed once, and is due twenty seconds after its failure; newest window first, the
        // fifth from the top now reads.
        reads.Release(files[4]);
        reads.ResetCount();
        clock.Advance(20_000);
        Assert.Equal(1, e.RetryDeferredColdSegments().Joined);
        Assert.Equal(10, reads.Opens);                                           // 5 failures, a read, 4 failures: no run of 8
        Assert.Equal(9, e.DeferredColdSegmentCountForTest);
    }

    /// <summary>
    /// A FILE THAT ANSWERS ENDS A RUN TOO. A run of failures stops a pass because they share a cause — a
    /// volume that is not answering. A file that turns out gone, newer or damaged answered: whatever the
    /// failures before it were, the ones after it are a run of their own. Seven held, then the one that
    /// answered, then eight held: sixteen opens, not nine. A newer one is settled by that look; a gone or
    /// damaged one waits for a second (<c>A_file_damaged_and_unchanged_at_two_looks_is_settled_after_the_second_not_before</c>).
    /// </summary>
    [Theory]
    [InlineData("gone")]
    [InlineData("newer")]
    [InlineData("damaged")]
    public void A_file_that_answers_ends_a_run_of_failures(string kind)
    {
        string dir   = Dir("run-settled-" + kind);
        var    files = WriteSegments(dir, 16);

        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(files);
        using var e = Open(dir, reads, clock);
        e.LoadColdSegments();
        clock.Advance(10_000);

        string odd = files[8];                                                   // opened eighth: newest window first
        reads.Release(odd);
        switch (kind)
        {
            case "gone":    File.Delete(odd);                                    break;
            case "newer":   MakeNewer(odd, _baseNano + 8 * Hour, _baseNano + 8 * Hour + 9 * Ms); break;
            case "damaged": CorruptFooter(odd);                                  break;
        }
        reads.ResetCount();
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);
        Assert.Equal(16, reads.Opens);
        Assert.Equal(kind == "newer" ? 15 : 16, e.DeferredColdSegmentCountForTest);
    }

    /// <summary>
    /// …AND A VOLUME THAT LOOKS ABSENT DOES NOT. A file missing while the data directory itself is
    /// missing is not gone, it is not there to look at — retried, and counted in the run like any other
    /// failure with the volume's cause. Eight opens, then the pass stops; every file stays deferred.
    /// Reads go through the seam, which says "not found" the way an open under an unmounted directory
    /// can; the directory here is a link taken away.
    /// </summary>
    [Fact]
    public void Files_missing_while_the_data_directory_is_missing_are_a_run_of_failures_not_gone()
    {
        string real = Dir("absent-real");
        string link = Path.Combine(_root, "absent");
        Link(link, real);
        try
        {
            var files = WriteSegments(link, 10);
            var clock = new Clock();
            var reads = new Reads();
            reads.Hold(files);
            using var e = Open(link, reads, clock);
            e.LoadColdSegments();
            Assert.Equal(10, e.DeferredColdSegmentCountForTest);

            Unlink(link);
            Assert.False(Directory.Exists(link));
            reads.ReleaseAll();
            reads.ResetCount();
            reads.OnOpen = (_, path) => throw new FileNotFoundException("not found", path);
            clock.Advance(10_000);

            Assert.False(e.RetryDeferredColdSegments().MoreDue);
            Assert.Equal(8, reads.Opens);                                        // a run of eight, as for any shared cause
            Assert.Equal(10, e.DeferredColdSegmentCountForTest);                 // none of them taken for gone
            Assert.Equal(10, e.CatalogCountsForTest.Segments);                   // nor their catalog entries
            Assert.Equal(QueryAvailability.Degraded, e.Availability);

            Link(link, real);                                                    // back before the engine closes over it
        }
        finally { Unlink(link); }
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

    /// <summary>
    /// …NOR DOES THE LOOK THAT WOULD SETTLE A FILE. The host stops while a pass looks at a file it would
    /// settle — the second look at damage or at no file, the one look at a newer format: the engine
    /// closes during that open. Nothing is settled: the file stays on the queue, with its catalog entry
    /// and its range, and the next start decides.
    /// </summary>
    [Theory]
    [InlineData("damaged")]
    [InlineData("gone")]
    [InlineData("newer")]
    public async Task A_look_the_engine_closes_under_settles_nothing(string kind)
    {
        string dir  = Dir("close-look-" + kind);
        string busy = WriteSegment(dir, 1_000, _baseNano, count: 20);
        WriteSegment(dir, 2_000, _baseNano + 2 * Hour, count: 10);

        var reads = new Reads();
        reads.Hold(busy);
        var  e       = Open(dir, reads);
        Task closing = Task.CompletedTask;
        try
        {
            e.LoadColdSegments();
            reads.ReleaseAll();
            switch (kind)
            {
                case "damaged": CorruptFooter(busy);                             break;
                case "gone":    File.Delete(busy);                               break;
                case "newer":   MakeNewer(busy, _baseNano, _baseNano + 19 * Ms); break;
            }
            if (kind != "newer") Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());   // the first look
            Assert.Equal(1, e.DeferredColdSegmentCountForTest);

            reads.OnOpen = (_, _) =>
            {
                closing = Task.Run(e.Dispose);                           // the host stops
                SpinWait.SpinUntil(() => e.WritesClosedForTest, TimeSpan.FromSeconds(30));
            };
            Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());       // the look that would settle it

            Assert.True(e.WritesClosedForTest);
            Assert.Equal(1, e.DeferredColdSegmentCountForTest);
            Assert.Equal(2, e.CatalogCountsForTest.Segments);            // a gone file's entry not dropped
            Assert.Equal(1, e.UnreadableFileCountForTest);
        }
        finally
        {
            if (!e.WritesClosedForTest) e.Dispose();
            await closing.WaitAsync(TimeSpan.FromSeconds(60));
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
        Link(link, real);                                                // a junction on Windows, a symbolic link elsewhere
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
                reads.ReleaseAll();

                // The directory goes: a DirectoryNotFoundException, tried again.
                Unlink(link);
                clock.Advance(10_000);
                Assert.Equal(0, e.RetryDeferredColdSegments().Joined);
                Assert.Equal(1, e.DeferredColdSegmentCountForTest);
                Assert.Equal(TimeSpan.FromSeconds(20), e.NextDeferredRetryIn());

                // It comes back empty: a FileNotFoundException, with no segment file and no log beside it.
                Link(link, empty);
                clock.Advance(20_000);
                Assert.Equal(0, e.RetryDeferredColdSegments().Joined);
                Assert.Equal(1, e.DeferredColdSegmentCountForTest);
                Assert.Equal(QueryAvailability.Degraded, e.Availability);
                Assert.Equal(TimeSpan.FromSeconds(40), e.NextDeferredRetryIn());   // two failures: forty seconds after the second

                // And with its files.
                Unlink(link);
                Link(link, real);
                clock.Advance(40_000);
                Assert.Equal(1, e.RetryDeferredColdSegments().Joined);
                Assert.Equal(0, e.DeferredColdSegmentCountForTest);
                Assert.Equal(QueryAvailability.Available, e.Availability);
                Assert.Equal(1, e.ColdSegmentCountForTest);
            }
        }
        finally { Unlink(link); }
    }

    /// <summary>
    /// A DATA DIRECTORY WHOSE LINK LEADS NOWHERE IS A VOLUME THAT DROPPED, NOT A FILE GONE (#194 round 3). The
    /// link stays where it is and what it leads to goes: a junction or a directory link whose volume went
    /// offline. On Windows the file system reports on the link — Directory.Exists says the directory is there,
    /// and the listing behind it throws — so the volume does not look absent (DataVolumeLooksAbsent), and the
    /// open of a deferred file through the link meets a path not found. That is no look: the file system
    /// shows no path there either. A failure, then — tried again on the failure's backoff, twenty seconds and
    /// then forty, the store Degraded — and read once the link leads to the volume again. Taken for a look
    /// (round 2), two of them settled every deferred file behind the link as gone: the store Available, and
    /// nobody read them when the volume came back. On Linux a link that leads nowhere is no directory, and the
    /// volume looks absent: a failure there too.
    /// </summary>
    [Fact]
    public void A_file_missing_behind_a_data_directory_link_that_leads_nowhere_is_retried_not_given_up()
    {
        string real    = Dir("dangling-real");
        string nowhere = Path.Combine(_root, "dangling-nowhere");          // never made
        string link    = Path.Combine(_root, "dangling");
        Link(link, real);
        try
        {
            string written = WriteSegment(link, 1_000, _baseNano, count: 20);
            var clock = new Clock();
            var lines = new Lines();
            var reads = new Reads();
            reads.Hold(written);
            using (var e = Open(link, reads, clock, lines))
            {
                e.LoadColdSegments();
                Assert.Equal(1, e.DeferredColdSegmentCountForTest);
                reads.ReleaseAll();

                // The link stays, and leads nowhere: its volume dropped.
                Unlink(link);
                MakeLink(link, nowhere);
                Assert.Equal(OperatingSystem.IsWindows(), Directory.Exists(link));   // Windows reports on the link itself
                for (int pass = 0, pause = 20; pass < 2; pass++, pause *= 2)
                {
                    clock.Advance((long)e.NextDeferredRetryIn()!.Value.TotalMilliseconds);
                    Assert.Equal(0, e.RetryDeferredColdSegments().Joined);
                    Assert.Equal(1, e.DeferredColdSegmentCountForTest);                // not settled
                    Assert.Equal(QueryAvailability.Degraded, e.Availability);
                    Assert.Equal(TimeSpan.FromSeconds(pause), e.NextDeferredRetryIn()); // a failure's pause, not a look's ten seconds
                }
                Assert.DoesNotContain(lines.All, l => l.Message.Contains("is gone from disk", StringComparison.Ordinal));
                Assert.DoesNotContain(lines.All, l => l.Message.Contains("is a link whose target is gone", StringComparison.Ordinal));

                // The volume is back behind the link.
                Unlink(link);
                Link(link, real);
                clock.Advance((long)e.NextDeferredRetryIn()!.Value.TotalMilliseconds);
                Assert.Equal(1, e.RetryDeferredColdSegments().Joined);
                Assert.Equal(0, e.DeferredColdSegmentCountForTest);
                Assert.Equal(QueryAvailability.Available, e.Availability);
                Assert.Equal(1, e.ColdSegmentCountForTest);
            }
        }
        finally { Unlink(link); }
    }

    /// <summary>
    /// A CATALOG THAT WILL NOT TAKE THE RETRY'S WRITE costs only what it must. A file the catalog
    /// already names keeps its id — that needs no write. One it has never named (a file copied back
    /// from a backup) joins with id 0, queryable, and is queued for the index worker's adoption, as a
    /// flush queues a segment whose registration failed. Every file joining unnamed and unqueued left
    /// the named ones without their ids and the rest unindexed until a restart. Queued AFTER the publish:
    /// an adoption that lands before it finds nothing of this pass's — queued earlier, it found the path
    /// out of the snapshot, took it off the queue as a merge's, and the file stayed at id 0.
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
        bool queuedUnpublished = false;
        e._beforeCatalogRegistrationForTest = () => throw new IOException("injected: the manifest write failed");
        e._beforeDeferredPublishForTest     = () => e.AdoptUnnamedSegments();   // an adoption landing before the publish
        e._coldPublishingForTest            = () => queuedUnpublished |= e.UnnamedSegmentsForTest.Contains(stranger);
        Assert.Equal(2, e.RetryDeferredColdSegmentsForTest());
        e._beforeDeferredPublishForTest = null;
        e._coldPublishingForTest        = null;
        Assert.False(queuedUnpublished, "the retry queued a segment for adoption before the snapshot held it");

        Assert.NotEqual(0UL, Assert.Single(e.ColdSegmentsForTest, s => s.FilePath == known).SegmentId);
        Assert.Equal(0UL, Assert.Single(e.ColdSegmentsForTest, s => s.FilePath == stranger).SegmentId);
        Assert.Equal(new[] { stranger }, e.UnnamedSegmentsForTest);
        Assert.Equal(1, e.CatalogCountsForTest.Segments);
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.Equal(10, (await ListAsync(e, _baseNano + Hour - Second, _baseNano + Hour + Second)).Rows.Count);

        e._beforeCatalogRegistrationForTest = null;
        e.AdoptUnnamedSegments();                                        // the index worker's next tick

        Assert.NotEqual(0UL, Assert.Single(e.ColdSegmentsForTest, s => s.FilePath == stranger).SegmentId);
        Assert.Equal(2, e.CatalogCountsForTest.Segments);
        Assert.Empty(e.UnnamedSegmentsForTest);
    }

    /// <summary>
    /// …AND SO DOES ONE THAT REFUSES THE LOAD'S WRITE — the startup's twin. The load's reconcile used to
    /// answer a refused manifest write with every segment at id 0 and none queued: the named ones lost
    /// their ids, and the rest stayed unindexed and scanned by every trace lookup until a restart. Now a
    /// path the catalog names keeps its id, and the stranger is queryable and queued for adoption —
    /// after the publish: the index worker runs beside the scan, and an adoption that landed between a
    /// queueing and the publish took the path, not yet in the snapshot, off the queue for good.
    /// </summary>
    [Fact]
    public async Task A_catalog_that_refuses_the_load_s_write_keeps_the_ids_it_has_and_queues_the_rest_for_adoption()
    {
        string dir      = Dir("catalog-load");
        string known    = WriteSegment(dir, 1_000, _baseNano, count: 20);
        string written  = WriteSegment(dir, 2_000, _baseNano + Hour, count: 10);
        string stranger = Path.Combine(dir, $"spans-{_baseNano + Hour}-{_baseNano + Hour + 9 * Ms}-10-0badc0de.trc");
        File.Move(written, stranger);

        using var e = Open(dir, new Reads());
        bool queuedUnpublished = false;
        e._beforeCatalogRegistrationForTest = () => throw new IOException("injected: the manifest write failed");
        e._beforeColdPublishForTest         = () => e.AdoptUnnamedSegments();   // the worker's tick, landing before the publish
        e._coldPublishingForTest            = () => queuedUnpublished |= e.UnnamedSegmentsForTest.Contains(stranger);
        e.LoadColdSegments();
        e._beforeCatalogRegistrationForTest = null;
        e._beforeColdPublishForTest         = null;
        e._coldPublishingForTest            = null;
        Assert.False(queuedUnpublished, "the load queued a segment for adoption before the snapshot held it");

        Assert.Equal(2, e.ColdSegmentCountForTest);
        Assert.NotEqual(0UL, Assert.Single(e.ColdSegmentsForTest, s => s.FilePath == known).SegmentId);
        Assert.Equal(0UL, Assert.Single(e.ColdSegmentsForTest, s => s.FilePath == stranger).SegmentId);
        Assert.Equal(new[] { stranger }, e.UnnamedSegmentsForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.Equal(10, (await ListAsync(e, _baseNano + Hour - Second, _baseNano + Hour + Second)).Rows.Count);

        e.AdoptUnnamedSegments();                                        // the index worker's next tick

        var adopted = Assert.Single(e.ColdSegmentsForTest, s => s.FilePath == stranger);
        Assert.NotEqual(0UL, adopted.SegmentId);
        Assert.Contains(stranger, e.CatalogPathsForTest);
    }

    /// <summary>
    /// THE WHOLE QUEUE IN ONE CATALOG GENERATION AND ONE SNAPSHOT REPLACEMENT. A catalog that refused the
    /// load's write leaves every segment it did not name queued — on the first start after an upgrade,
    /// all of them. Adopted one at a time, that was two manifest commits per path, each a rewrite and an
    /// fsync of the whole catalog, and a copy and sort of the whole snapshot under the write lock per
    /// path. Now: the generation moves by one, the snapshot is replaced once, every path gets its own id.
    /// While the manifest refuses, a pass costs one refused write, not one per path.
    /// </summary>
    [Fact]
    public void Adoption_names_the_whole_queue_in_one_catalog_generation_and_one_snapshot_replacement()
    {
        string dir   = Dir("adopt-batch");
        var    files = WriteSegments(dir, 6);
        File.Delete(Path.Combine(dir, TraceManifest.FileName));          // a catalog that names none of them

        var lines = new Lines();
        using var e = Open(dir, new Reads(), lines: lines);
        e._beforeCatalogRegistrationForTest = () => throw new IOException("injected: the manifest write failed");
        e.LoadColdSegments();
        e._beforeCatalogRegistrationForTest = null;
        Assert.Equal(files.Order(StringComparer.Ordinal), e.UnnamedSegmentsForTest.Order(StringComparer.Ordinal));

        int refusals = 0;
        e._beforeAdoptionRegistrationForTest = () => { refusals++; throw new IOException("injected: still refusing"); };
        e.AdoptUnnamedSegments();
        Assert.Equal(1, refusals);                                       // one refused write for six paths
        Assert.Equal("Trace catalog could not adopt 6 segment(s) it has not named; retrying later",
            Assert.Single(lines.All, l => l.Message.StartsWith("Trace catalog could not adopt", StringComparison.Ordinal)).Message);
        Assert.Equal(6, e.UnnamedSegmentsForTest.Length);
        Assert.Equal(0, e.AdoptionSnapshotSwapsForTest);
        e._beforeAdoptionRegistrationForTest = null;

        ulong generation = e.DescribeIndex().CatalogGeneration;
        e.AdoptUnnamedSegments();

        Assert.Equal(generation + 1, e.DescribeIndex().CatalogGeneration);
        Assert.Equal(1, e.AdoptionSnapshotSwapsForTest);
        Assert.Empty(e.UnnamedSegmentsForTest);
        Assert.Equal("Trace catalog adopted 6 segment(s) it had not named — their registration had failed at a flush, "
                   + "at the load, when a retry read them or at the merge that wrote them",
            Assert.Single(lines.All, l => l.Level == MsLogLevel.Information
                                       && l.Message.StartsWith("Trace catalog adopted", StringComparison.Ordinal)).Message);
        var ids = e.ColdSegmentsForTest.Select(s => s.SegmentId).ToArray();
        Assert.Equal(6, ids.Length);
        Assert.DoesNotContain(0UL, ids);
        Assert.Equal(6, ids.Distinct().Count());
        Assert.Equal(6, e.CatalogCountsForTest.Segments);
        var maxima = e.ColdSegmentsForTest.Select(s => s.MaxStartNano).ToArray();
        Assert.Equal(maxima.OrderDescending(), maxima);                  // the order the search stops on, kept
    }

    /// <summary>
    /// A PATH A MERGE HAS CLAIMED STAYS QUEUED. The pass that claimed it is about to retire it from the
    /// catalog and unlink it; adopted now, the catalog would name a file the merge deletes. The rest of
    /// the queue is adopted around it, in one generation; the claimed one waits for a later pass — and
    /// is adopted by it once the claim is let go (a merge that did not go through).
    /// </summary>
    [Fact]
    public void A_path_a_merge_has_claimed_stays_queued_and_a_later_pass_adopts_it_once_the_claim_is_gone()
    {
        string dir   = Dir("adopt-claimed");
        var    files = WriteSegments(dir, 3);
        File.Delete(Path.Combine(dir, TraceManifest.FileName));

        using var e = Open(dir, new Reads());
        e._beforeCatalogRegistrationForTest = () => throw new IOException("injected: the manifest write failed");
        e.LoadColdSegments();
        e._beforeCatalogRegistrationForTest = null;
        Assert.Equal(3, e.UnnamedSegmentsForTest.Length);

        e.ClaimForMergeForTest(files[1], claim: true);
        ulong generation = e.DescribeIndex().CatalogGeneration;
        e.AdoptUnnamedSegments();

        Assert.Equal(generation + 1, e.DescribeIndex().CatalogGeneration);
        Assert.Equal(new[] { files[1] }, e.UnnamedSegmentsForTest);
        Assert.Equal(0UL, Assert.Single(e.ColdSegmentsForTest, s => s.FilePath == files[1]).SegmentId);
        Assert.Equal(2, e.ColdSegmentsForTest.Count(s => s.SegmentId != 0));

        e.AdoptUnnamedSegments();                                        // still claimed: nothing to write
        Assert.Equal(generation + 1, e.DescribeIndex().CatalogGeneration);
        Assert.Equal(new[] { files[1] }, e.UnnamedSegmentsForTest);

        e.ClaimForMergeForTest(files[1], claim: false);
        e.AdoptUnnamedSegments();
        Assert.Equal(generation + 2, e.DescribeIndex().CatalogGeneration);
        Assert.Empty(e.UnnamedSegmentsForTest);
        Assert.NotEqual(0UL, Assert.Single(e.ColdSegmentsForTest, s => s.FilePath == files[1]).SegmentId);
        Assert.Equal(3, e.CatalogCountsForTest.Segments);
    }

    /// <summary>
    /// A QUEUED PATH WITH NOTHING TO NAME LEAVES THE QUEUE UNNAMED (#183 round 4): one the snapshot does
    /// not hold — a merge retired it — and one whose file the file system says is gone. Adopted, the
    /// catalog would name a file nobody serves; kept, it would be drafted again on every tick for the
    /// life of the process. The rest of the queue is adopted as ever.
    /// </summary>
    [Theory]
    [InlineData("not in the snapshot")]
    [InlineData("its file gone")]
    public void A_queued_path_with_nothing_to_name_leaves_the_queue_unnamed(string why)
    {
        string dir   = Dir("adopt-leave-" + why.Replace(' ', '-'));
        var    files = WriteSegments(dir, 2);
        File.Delete(Path.Combine(dir, TraceManifest.FileName));

        using var e = Open(dir, new Reads());
        e._beforeCatalogRegistrationForTest = () => throw new IOException("injected: the manifest write failed");
        e.LoadColdSegments();
        e._beforeCatalogRegistrationForTest = null;
        Assert.Equal(2, e.UnnamedSegmentsForTest.Length);

        string leaving = files[1];
        if (why == "not in the snapshot")
        {
            leaving = Path.Combine(dir, "spans-retired-by-a-merge.trc");
            e.QueueForAdoptionForTest(leaving);
        }
        else File.Delete(leaving);
        e.AdoptUnnamedSegments();

        Assert.Empty(e.UnnamedSegmentsForTest);
        Assert.DoesNotContain(leaving, e.CatalogPathsForTest);
        Assert.Contains(files[0], e.CatalogPathsForTest);
        Assert.NotEqual(0UL, Assert.Single(e.ColdSegmentsForTest, s => s.FilePath == files[0]).SegmentId);
    }

    /// <summary>
    /// A SHUTDOWN THAT BEGINS DURING AN ADOPTION PASS ENDS IT BEFORE ITS CATALOG WRITE. The host stops
    /// once a pass has drafted what it would name: the pass writes nothing — no catalog write, no
    /// snapshot replacement — so the shutdown, which waits for the pass, does not also wait behind a
    /// rewrite and an fsync of the whole catalog. The paths stay queued, and the next start's reconcile
    /// names them.
    /// </summary>
    [Fact]
    public async Task A_shutdown_that_begins_during_an_adoption_pass_ends_it_before_its_catalog_write()
    {
        string dir   = Dir("adopt-close");
        var    files = WriteSegments(dir, 3);
        File.Delete(Path.Combine(dir, TraceManifest.FileName));

        var  e       = Open(dir, new Reads());
        Task closing = Task.CompletedTask;
        try
        {
            e._beforeCatalogRegistrationForTest = () => throw new IOException("injected: the manifest write failed");
            e.LoadColdSegments();
            e._beforeCatalogRegistrationForTest = null;
            Assert.Equal(3, e.UnnamedSegmentsForTest.Length);

            int writes = 0;
            e._beforeAdoptionRegistrationForTest = () => writes++;
            e._adoptionDraftedForTest = () =>
            {
                closing = Task.Run(e.Dispose);                           // the host stops
                SpinWait.SpinUntil(() => e.WritesClosedForTest, TimeSpan.FromSeconds(30));
            };
            e.AdoptUnnamedSegments();

            Assert.True(e.WritesClosedForTest);
            Assert.Equal(0, writes);
            Assert.Equal(0, e.AdoptionSnapshotSwapsForTest);
            Assert.Equal(files.Order(StringComparer.Ordinal), e.UnnamedSegmentsForTest.Order(StringComparer.Ordinal));
            Assert.All(e.ColdSegmentsForTest, s => Assert.Equal(0UL, s.SegmentId));
        }
        finally
        {
            if (!e.WritesClosedForTest) e.Dispose();
            await closing.WaitAsync(TimeSpan.FromSeconds(60));
        }

        using var next = Open(dir, new Reads());                         // the next start names them
        next.LoadColdSegments();
        Assert.Empty(next.UnnamedSegmentsForTest);
        Assert.Equal(3, next.CatalogCountsForTest.Segments);
        Assert.DoesNotContain(next.ColdSegmentsForTest, s => s.SegmentId == 0);
    }

    /// <summary>
    /// …AND ONE THAT BEGINS WHILE THE PASS DRAFTS ENDS IT AT THE NEXT PATH (#183 round 4). Each path a
    /// pass drafts costs a look at the file system under the adoption gate — a queue the size of the load
    /// on a slow share is thousands of them, out of the time a shutdown waits. The host stops at the
    /// first look: the pass looks at no other path, writes nothing and leaves the queue as it was.
    /// </summary>
    [Fact]
    public async Task A_shutdown_that_begins_while_an_adoption_pass_drafts_ends_it_at_the_next_path()
    {
        string dir   = Dir("adopt-close-drafting");
        var    files = WriteSegments(dir, 3);
        File.Delete(Path.Combine(dir, TraceManifest.FileName));

        var  e       = Open(dir, new Reads());
        Task closing = Task.CompletedTask;
        try
        {
            e._beforeCatalogRegistrationForTest = () => throw new IOException("injected: the manifest write failed");
            e.LoadColdSegments();
            e._beforeCatalogRegistrationForTest = null;
            Assert.Equal(3, e.UnnamedSegmentsForTest.Length);

            int writes = 0, looks = 0, adopting = Environment.CurrentManagedThreadId;
            e._beforeAdoptionRegistrationForTest = () => writes++;
            FileRefusal.ForTest.Value = (path, access) =>
            {
                if (access != FileRefusal.Access.Look || Environment.CurrentManagedThreadId != adopting
                    || !files.Contains(path)) return null;
                if (++looks == 1)
                {
                    closing = Task.Run(e.Dispose);                       // the host stops
                    SpinWait.SpinUntil(() => e.WritesClosedForTest, TimeSpan.FromSeconds(30));
                }
                return null;
            };
            try     { e.AdoptUnnamedSegments(); }
            finally { FileRefusal.ForTest.Value = null; }

            Assert.True(e.WritesClosedForTest);
            Assert.Equal(1, looks);                                      // no path looked at after the first
            Assert.Equal(0, writes);
            Assert.Equal(0, e.AdoptionSnapshotSwapsForTest);
            Assert.Equal(files.Order(StringComparer.Ordinal), e.UnnamedSegmentsForTest.Order(StringComparer.Ordinal));
        }
        finally
        {
            if (!e.WritesClosedForTest) e.Dispose();
            await closing.WaitAsync(TimeSpan.FromSeconds(60));
        }
    }

    /// <summary>
    /// A RETRY THAT FINDS A FILE NEWER OR DAMAGED KEEPS IT, and the store is not Degraded for it: what
    /// the disk holds for this build is not a load left unfinished. A newer format is kept and its window
    /// unreadable, as at startup — one look: a version word is not a file half written. Damage is kept
    /// too — unlike at startup, which deletes a damaged file whose header it can read — and only once a
    /// second look agrees: a copy still being written looks damaged, so the first look keeps the file on
    /// the queue and the store Degraded. Its window stays unreadable and its catalog entry stays with
    /// it, and the NEXT START decides as it does for any damaged file: deleted, its window recorded as
    /// lost, its entry dropped.
    /// </summary>
    [Theory]
    [InlineData("newer")]
    [InlineData("damaged")]
    [InlineData("headerless")]
    public async Task A_retry_that_finds_a_file_newer_or_damaged_keeps_it_and_the_store_is_not_degraded(string kind)
    {
        string dir  = Dir("found-" + kind);
        string busy = WriteSegment(dir, 1_000, _baseNano, count: 20);
        WriteSegment(dir, 2_000, _baseNano + 2 * Hour, count: 10);

        var reads = new Reads();
        reads.Hold(busy);
        using (var e = Open(dir, reads))
        {
            e.LoadColdSegments();
            Assert.Equal(QueryAvailability.Degraded, e.Availability);
            Assert.Equal(2, e.CatalogCountsForTest.Segments);

            switch (kind)                                                // what it turned out to be, by the retry
            {
                case "newer":      MakeNewer(busy, _baseNano, _baseNano + 19 * Ms); break;
                case "damaged":    CorruptFooter(busy);                             break;
                case "headerless": MakeHeaderless(busy);                            break;
            }
            reads.ReleaseAll();
            Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());
            if (kind != "newer")
            {
                Assert.Equal(1, e.DeferredColdSegmentCountForTest);      // one look at damage: kept on the queue
                Assert.Equal(QueryAvailability.Degraded, e.Availability);
                Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());   // the second: the same size, the same last write
            }

            Assert.Equal(0, e.DeferredColdSegmentCountForTest);
            Assert.Equal(1, e.ColdSegmentCountForTest);
            Assert.Equal(QueryAvailability.Available, e.Availability);
            Assert.True(File.Exists(busy), "a retry deleted a file it had one look at");
            Assert.Equal(2, e.CatalogCountsForTest.Segments);

            var page   = await ListAsync(e, _baseNano - Second, _baseNano + Second);
            var search = await SearchAsync(e, _baseNano - Second, _baseNano + Second);
            Assert.True(page.Unreadable,   "the file's window was called complete by the list");
            Assert.True(search.Unreadable, "the file's window was called complete by the search");

            var later = await ListAsync(e, _baseNano + 2 * Hour - Second, _baseNano + 2 * Hour + Second);
            Assert.False(later.Unreadable);
            Assert.Equal(10, later.Rows.Count);
        }
        if (kind != "damaged") return;

        // The next start: a damaged file whose header reads is deleted, its window recorded as lost.
        using var next = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        next.LoadColdSegments();
        Assert.False(File.Exists(busy), "the next start kept a file it found damaged with its header readable");
        Assert.Equal(1, next.CatalogCountsForTest.Segments);
        Assert.Equal(QueryAvailability.Available, next.Availability);
        Assert.True((await ListAsync(next, _baseNano - Second, _baseNano + Second)).Unreadable,
            "the next start deleted the file and called its window complete");
    }

    // ── Two looks ───────────────────────────────────────────────────────────────

    /// <summary>
    /// DAMAGED AT ONE LOOK, WHOLE AT THE NEXT: IT JOINS. A restore still writing the file shows a header
    /// with no end; ten seconds later it is whole. The first look keeps it on the queue — the store
    /// Degraded, the next look ten seconds off (a look, not a failure: not twenty) — and the second
    /// reads it into the cold tier, with no restart. Settled on one look, the file was read by nobody
    /// until a restart, while the store said Available and every trace alert rule counted without its
    /// window.
    /// </summary>
    [Fact]
    public async Task A_file_damaged_at_one_look_and_whole_at_the_next_joins_the_cold_tier()
    {
        string dir   = Dir("look-whole");
        string busy  = WriteSegment(dir, 1_000, _baseNano, count: 20);
        byte[] whole = File.ReadAllBytes(busy);

        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads, clock);
        e.LoadColdSegments();

        reads.ReleaseAll();
        using (var fs = new FileStream(busy, FileMode.Open, FileAccess.Write))
            fs.SetLength(whole.Length / 2);                              // half written: a header, no end
        clock.Advance(10_000);
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Degraded, e.Availability);
        Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn());
        Assert.True(File.Exists(busy), "a retry deleted a file it had one look at");

        File.WriteAllBytes(busy, whole);                                 // the restore finishes
        clock.Advance(10_000);
        Assert.Equal(1, e.RetryDeferredColdSegments().Joined);
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.Equal(20, (await ListAsync(e, _baseNano - Second, _baseNano + Second)).Rows.Count);
    }

    /// <summary>
    /// DAMAGED AND UNCHANGED AT TWO LOOKS: SETTLED AFTER THE SECOND, NOT BEFORE. The second look comes
    /// ten seconds after the first — not after the backoff the file's failures had grown to: an
    /// operator who moved a file aside, or a restore that gave up, is not kept Degraded for minutes by a
    /// pause meant for a volume that is not answering. Until the second look the file waits, its window
    /// unreadable, the store Degraded; at the second it is settled — kept on disk, its window
    /// unreadable, the store Available — and the lines say so.
    /// </summary>
    [Fact]
    public async Task A_file_damaged_and_unchanged_at_two_looks_is_settled_after_the_second_not_before()
    {
        string dir  = Dir("look-damaged");
        string busy = WriteSegment(dir, 1_000, _baseNano, count: 20);

        var lines = new Lines();
        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads, clock, lines);
        e.LoadColdSegments();

        clock.Advance(10_000);
        e.RetryDeferredColdSegments();                                   // held: one failure
        clock.Advance(20_000);
        e.RetryDeferredColdSegments();                                   // two: the next in forty seconds
        Assert.Equal(TimeSpan.FromSeconds(40), e.NextDeferredRetryIn());

        reads.ReleaseAll();
        CorruptFooter(busy);
        reads.ResetCount();
        clock.Advance(40_000);
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);           // the first look at damage
        Assert.Equal(1, reads.Opens);
        Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn()); // the first pause, not eighty seconds
        string first = lines.About(MsLogLevel.Debug, busy, "looks damaged");
        Assert.Contains("it is looked at again in 10 s, and settled only if that look sees the same", first);

        clock.Advance(9_999);
        e.RetryDeferredColdSegments();
        Assert.Equal(1, reads.Opens);                                    // not yet due
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Degraded, e.Availability);

        clock.Advance(1);
        e.RetryDeferredColdSegments();                                   // the second: the same size, the same last write
        Assert.Equal(2, reads.Opens);
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.True(File.Exists(busy), "a retry deleted a file it found damaged");
        Assert.True((await ListAsync(e, _baseNano - Second, _baseNano + Second)).Unreadable);

        string deferred = lines.About(MsLogLevel.Error, busy, "could not be read at startup");
        Assert.EndsWith("check the file's permissions and its volume, or move it aside and restart the service", deferred);
        // The rules as #181 reads them (#190 round 2, item 1): not among the reads that report the window
        // unreadable while the file waits — they wait, or with EvaluateOnDegradedStore read it in part.
        Assert.Contains("the window statistics (stats, latency) alike", deferred);
        Assert.Contains("trace alert rules are not evaluated on the partial data unless "
                      + "Ameto:Alerts:EvaluateOnDegradedStore is set, and then a rule over that window reads it "
                      + "in part, its count a floor, and says so", deferred);
        string settled = lines.About(MsLogLevel.Error, busy, "two retries");
        Assert.Contains("was opened by two retries at least ten seconds apart and its bytes are damaged, "
                      + "its size and last write unchanged in between", settled);
        Assert.Contains($"[{_baseNano}, {_baseNano + 19 * Ms}]", settled);
        Assert.Contains("until the next start, which deletes it if its header can still be read then and keeps it "
                      + "otherwise, or until retention passes that window. If something was still writing it, restart "
                      + "once that is done", settled);
    }

    /// <summary>
    /// NO FILE AT ONE LOOK, THERE AT THE NEXT: IT IS READ. A restore that writes a copy elsewhere and
    /// renames it over shows no file for an instant. The first look keeps the file on the queue and its
    /// catalog entry with it; the next one reads it, under the id the catalog gave it before.
    /// </summary>
    [Fact]
    public void A_file_missing_at_one_look_and_there_at_the_next_is_read()
    {
        string dir   = Dir("look-back");
        string busy  = WriteSegment(dir, 1_000, _baseNano, count: 20);
        WriteSegment(dir, 2_000, _baseNano + 2 * Hour, count: 10);      // the volume is there: this is one file gone
        string aside = Path.Combine(Dir("look-back-aside"), Path.GetFileName(busy));

        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads, clock);
        e.LoadColdSegments();
        Assert.Equal(2, e.CatalogCountsForTest.Segments);

        reads.ReleaseAll();
        File.Move(busy, aside);
        clock.Advance(10_000);
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(2, e.CatalogCountsForTest.Segments);                // its entry kept
        Assert.Equal(QueryAvailability.Degraded, e.Availability);
        Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn());

        File.Move(aside, busy);
        clock.Advance(10_000);
        Assert.Equal(1, e.RetryDeferredColdSegments().Joined);
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.NotEqual(0UL, Assert.Single(e.ColdSegmentsForTest, s => s.FilePath == busy).SegmentId);
        Assert.Equal(2, e.CatalogCountsForTest.Segments);                // under the id it had, not a new one
    }

    /// <summary>
    /// DAMAGED AT TWO LOOKS, BUT CHANGED IN BETWEEN: NOT SETTLED. A file whose size or last write moved
    /// between two looks is being written by somebody — a restore, a copy — and what it will hold is not
    /// known yet. It stays on the queue, the store Degraded, and is looked at again ten seconds on; once
    /// two looks in a row agree, it is settled. Each of the two is changed alone: a comparison of one of
    /// them would pass the other.
    /// </summary>
    [Theory]
    [InlineData("size")]
    [InlineData("last write")]
    public void A_file_damaged_at_two_looks_but_changed_in_between_is_not_settled(string change)
    {
        string dir  = Dir("look-changed-" + change.Replace(' ', '-'));
        string busy = WriteSegment(dir, 1_000, _baseNano, count: 20);

        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads, clock);
        e.LoadColdSegments();

        reads.ReleaseAll();
        CorruptFooter(busy);
        clock.Advance(10_000);
        e.RetryDeferredColdSegments();                                   // the first look
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);

        DateTime written = File.GetLastWriteTimeUtc(busy);
        long     length  = new FileInfo(busy).Length;
        if (change == "size")
        {
            using (var fs = new FileStream(busy, FileMode.Append, FileAccess.Write))
                fs.Write(new byte[64]);                                  // still being written: still no end
            File.SetLastWriteTimeUtc(busy, written);
        }
        else File.SetLastWriteTimeUtc(busy, written.AddSeconds(5));
        Assert.Equal(change == "size", new FileInfo(busy).Length != length);
        Assert.Equal(change != "size", File.GetLastWriteTimeUtc(busy) != written);

        clock.Advance(10_000);
        e.RetryDeferredColdSegments();                                   // damaged, but not the same file
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Degraded, e.Availability);
        Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn());

        clock.Advance(10_000);
        e.RetryDeferredColdSegments();                                   // the third agrees with the second
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);
    }

    /// <summary>
    /// A FAILED OPEN BETWEEN TWO LOOKS STARTS THEM AGAIN. A look at damage, then an open that fails —
    /// the file held again by whoever is writing it — then damage again, the same size and last write as
    /// the first: not settled. Two looks that agree must be two looks in a row. And a look gives the file
    /// its failures back: it answered, so the volume under it is there — the failure after it waits
    /// twenty seconds, not the backoff the failures before it had grown.
    /// </summary>
    [Fact]
    public void A_failed_open_between_two_looks_starts_them_again()
    {
        string dir  = Dir("look-failure");
        string busy = WriteSegment(dir, 1_000, _baseNano, count: 20);

        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads, clock);
        e.LoadColdSegments();
        clock.Advance(10_000);
        e.RetryDeferredColdSegments();                                   // a failure
        clock.Advance(20_000);
        e.RetryDeferredColdSegments();                                   // two

        reads.ReleaseAll();
        CorruptFooter(busy);
        clock.Advance(40_000);
        e.RetryDeferredColdSegments();                                   // a look at damage

        reads.Hold(busy);
        clock.Advance(10_000);
        e.RetryDeferredColdSegments();                                   // held again: a failure
        Assert.Equal(TimeSpan.FromSeconds(20), e.NextDeferredRetryIn()); // the first failure's wait

        reads.ReleaseAll();
        clock.Advance(20_000);
        e.RetryDeferredColdSegments();                                   // damage again, unchanged: a first look again
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Degraded, e.Availability);

        clock.Advance(10_000);
        e.RetryDeferredColdSegments();
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
    }

    /// <summary>
    /// A LOOK THE FILE SYSTEM WOULD NOT GIVE IS A FAILURE, AND SETTLES NOTHING (#183 round 4). Damage
    /// seen, but the file system would not be asked about the file: nothing for the next look to agree
    /// with. Taken as a first look, it came round every ten seconds for ever — the store Degraded all the
    /// while — for a file whose metadata never reads. A failure: the wait doubles each time, the file
    /// stays on the queue, and two looks that can be compared are needed after it.
    /// </summary>
    [Fact]
    public void A_look_the_file_system_would_not_give_is_a_failure_and_settles_nothing()
    {
        string dir  = Dir("look-unknown");
        string busy = WriteSegment(dir, 1_000, _baseNano, count: 20);

        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads, clock);
        e.LoadColdSegments();

        reads.ReleaseAll();
        CorruptFooter(busy);
        FileRefusal.ForTest.Value = (p, a) =>
            a == FileRefusal.Access.Look && p == busy ? new IOException("test: the share did not answer") : null;
        try
        {
            foreach (int seconds in new[] { 20, 40, 80 })
            {
                clock.Advance((long)e.NextDeferredRetryIn()!.Value.TotalMilliseconds);
                e.RetryDeferredColdSegments();
                Assert.Equal(1, e.DeferredColdSegmentCountForTest);
                Assert.Equal(TimeSpan.FromSeconds(seconds), e.NextDeferredRetryIn());   // a failure's wait
            }
        }
        finally { FileRefusal.ForTest.Value = null; }
        Assert.Equal(QueryAvailability.Degraded, e.Availability);

        clock.Advance(80_000);
        e.RetryDeferredColdSegments();                                   // the first look that can be compared
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn());
        clock.Advance(10_000);
        e.RetryDeferredColdSegments();
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
    }

    /// <summary>
    /// LOOKS OF TWO KINDS DO NOT AGREE (#183 round 4). Damage and then no file, or no file and then
    /// damage, is a file somebody is moving or writing: the second look starts the count again, and only
    /// a third that agrees with it settles. And a read that found damage, followed by a look at the file
    /// that finds it gone, is no "no file" look: the read had the file open a moment before. Taken as one,
    /// it confirmed the "no file" before it, and the file was settled as gone; it is no look, a failure.
    /// </summary>
    [Theory]
    [InlineData("damage, then no file")]
    [InlineData("no file, then damage")]
    [InlineData("no file, then damage gone by its look")]
    public void Looks_of_two_kinds_do_not_agree(string order)
    {
        string dir  = Dir("kinds-" + order.Replace(", ", "-").Replace(' ', '-'));
        string busy = WriteSegment(dir, 1_000, _baseNano, count: 20);
        WriteSegment(dir, 2_000, _baseNano + 2 * Hour, count: 10);
        string away = Path.Combine(Dir("kinds-away-" + order.Replace(", ", "-").Replace(' ', '-')), Path.GetFileName(busy));

        var lines = new Lines();
        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads, new Clock(), lines);
        e.LoadColdSegments();
        reads.ReleaseAll();
        CorruptFooter(busy);
        bool Gone() => lines.All.Any(l => l.Message.Contains("is gone from disk", StringComparison.Ordinal));
        bool Damaged() => lines.All.Any(l => l.Level == MsLogLevel.Error && l.Message.Contains("its bytes are damaged", StringComparison.Ordinal));
        void NotFound() => reads.OnOpen = (_, path) => { if (path == busy) throw new FileNotFoundException("moved out", path); };

        if (order == "damage, then no file")
        {
            e.RetryDeferredColdSegmentsForTest();                        // damage
            File.Move(busy, away);
            e.RetryDeferredColdSegmentsForTest();                        // no file: not the same
            Assert.Equal(1, e.DeferredColdSegmentCountForTest);
            Assert.False(Gone());
            Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn());
            e.RetryDeferredColdSegmentsForTest();                        // no file again: settled
            Assert.Equal(0, e.DeferredColdSegmentCountForTest);
            Assert.True(Gone());
            return;
        }

        NotFound();
        e.RetryDeferredColdSegmentsForTest();                            // no file
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        if (order == "no file, then damage")
        {
            reads.OnOpen = null;
            e.RetryDeferredColdSegmentsForTest();                        // damage: not the same
            Assert.Equal(1, e.DeferredColdSegmentCountForTest);
            Assert.False(Damaged());
            Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn());
            e.RetryDeferredColdSegmentsForTest();                        // damage again, unchanged: settled
            Assert.Equal(0, e.DeferredColdSegmentCountForTest);
            Assert.True(Damaged());
            Assert.False(Gone());
            return;
        }

        reads.OnOpen = (_, path) =>
        {
            if (path != busy) return;
            File.Move(busy, away);                                       // gone between the read and its look
            throw new InvalidDataException("damaged");
        };
        e.RetryDeferredColdSegmentsForTest();
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);              // no look: not a second "no file"
        Assert.False(Gone());
        Assert.Equal(TimeSpan.FromSeconds(20), e.NextDeferredRetryIn()); // a failure's wait
        Assert.Equal(QueryAvailability.Degraded, e.Availability);
    }

    /// <summary>
    /// GONE AT TWO LOOKS TEN SECONDS APART: SETTLED, AND SAID. The store leaves Degraded at the second
    /// look, not the first; the window recorded for the file — every window, for one whose name says
    /// none and whose header could not be read — stays reported unreadable until a restart, and the
    /// line says which. The startup line's advice is the cure that leads here: move it aside, restart.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_gone_at_two_looks_is_settled_and_the_line_says_what_stays_unreadable(bool named)
    {
        string dir     = Dir("gone-said-" + named);
        string written = WriteSegment(dir, 1_000, _baseNano, count: 20);
        string file    = named ? written : Path.Combine(dir, "spans-copy.trc");
        if (!named) File.Move(written, file);
        WriteSegment(dir, 2_000, _baseNano + 2 * Hour, count: 10);

        var lines = new Lines();
        var clock = new Clock();
        using var e = Open(dir, new Reads(), clock, lines);
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            e.LoadColdSegments();                                        // held: not even its header read
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);

        File.Delete(file);
        clock.Advance(10_000);
        e.RetryDeferredColdSegments();
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);              // one look
        clock.Advance(9_999);
        e.RetryDeferredColdSegments();
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);              // the second not yet due
        Assert.Equal(QueryAvailability.Degraded, e.Availability);
        clock.Advance(1);
        e.RetryDeferredColdSegments();
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.True((await ListAsync(e, _baseNano - Second, _baseNano + Second)).Unreadable);

        string deferred = lines.About(MsLogLevel.Error, file, "could not be read at startup");
        Assert.EndsWith("check the file's permissions and its volume, or move it aside and restart the service", deferred);
        string said = lines.About(MsLogLevel.Warning, file, "is gone from disk");
        Assert.Contains("two retries at least ten seconds apart found no file", said);
        Assert.EndsWith("The trace store is not held Degraded for it", said);
        var other = await ListAsync(e, _baseNano + 2 * Hour - Second, _baseNano + 2 * Hour + Second);
        if (named)
        {
            Assert.Contains($"[{_baseNano}, {_baseNano + 19 * Ms}]", said);
            Assert.Contains("stays reported as unreadable until the service restarts or retention passes that window", said);
            Assert.False(other.Unreadable);
        }
        else
        {
            Assert.Contains("Neither its name nor its header said which window it held, so every trace query reports "
                          + "an unreadable region until the service restarts", said);
            Assert.True(other.Unreadable);
        }
    }

    /// <summary>
    /// DAMAGED TO ITS HEADER, A FILE KEEPS THE WINDOW RECORDED FOR IT. A file whose name says nothing,
    /// held at startup by a hand that let its header be read: deferred over the header's window. By the
    /// two looks that settle it the header is damaged too — the file claims nothing now — so the window
    /// recorded at startup is what stays unreadable: not every window, which one damaged copy would make
    /// of the whole install, and not none, which would call its window complete without it.
    /// </summary>
    [Fact]
    public async Task A_file_damaged_to_its_header_keeps_the_window_recorded_for_it_at_startup()
    {
        string dir      = Dir("damaged-recorded");
        string written  = WriteSegment(dir, 3_000, _baseNano, count: 20);
        string nameless = Path.Combine(dir, "spans-copy.trc");
        File.Move(written, nameless);
        WriteSegment(dir, 4_000, _baseNano + 2 * Hour, count: 10);
        Assert.True(UnreadableRegionLog.TryClaimedRange(nameless, out long min, out long max));   // its header's window

        var lines = new Lines();
        var reads = new Reads();
        reads.Hold(nameless);
        using var e = Open(dir, reads, lines: lines);
        e.LoadColdSegments();
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);

        reads.ReleaseAll();
        MakeHeaderless(nameless);
        Assert.False(UnreadableRegionLog.TryClaimedRange(nameless, out _, out _));
        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());
        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());

        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.True(File.Exists(nameless));
        Assert.True(e.ColdRangeUnreadableForTest(min, max), "the window recorded for it was called complete");
        Assert.True(e.ColdRangeUnreadableForTest(max, max));
        Assert.False(e.ColdRangeUnreadableForTest(max + 1, max + Hour), "a file damaged to its header made every window unreadable");
        Assert.Equal(10, (await ListAsync(e, _baseNano + 2 * Hour - Second, _baseNano + 2 * Hour + Second)).Rows.Count);

        string settled = lines.About(MsLogLevel.Error, nameless, "two retries");
        Assert.Contains("its bytes are damaged, its header too", settled);
        Assert.Contains($"the window recorded for it at startup, [{min}, {max}], reports an unreadable region until the "
                      + "file is moved aside and the service restarted, or until retention passes that window", settled);
    }

    /// <summary>
    /// …AND ONE THAT NEVER SAID A WINDOW CLAIMS EVERY WINDOW STILL. Held at startup so that not even its
    /// header could be read, and damaged to its header by the two looks that settle it: no window was
    /// ever known for it, so every window stays unreadable — and the store is Available, its wait over.
    /// </summary>
    [Fact]
    public async Task A_nameless_file_damaged_to_its_header_stays_every_window()
    {
        string dir      = Dir("damaged-everywhere");
        string written  = WriteSegment(dir, 3_000, _baseNano, count: 20);
        string nameless = Path.Combine(dir, "spans-copy.trc");
        File.Move(written, nameless);
        WriteSegment(dir, 4_000, _baseNano + 2 * Hour, count: 10);

        var lines = new Lines();
        using var e = Open(dir, new Reads(), lines: lines);
        using (new FileStream(nameless, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            e.LoadColdSegments();
        string deferred = lines.About(MsLogLevel.Error, nameless, "could not be read at startup");
        Assert.Contains("its name does not say which window it holds", deferred);
        Assert.Contains("the window statistics (stats, latency) alike", deferred);
        Assert.Contains("and then every rule reads its window in part, its count a floor, and says so", deferred);
        Assert.EndsWith("check the file's permissions and its volume, or move it aside and restart the service", deferred);

        MakeHeaderless(nameless);
        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());
        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());

        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.True((await ListAsync(e, _baseNano + 2 * Hour - Second, _baseNano + 2 * Hour + Second)).Unreadable);
        string settled = lines.About(MsLogLevel.Error, nameless, "two retries");
        Assert.Contains("since neither its name nor its header says which window it holds, every trace query reports "
                      + "an unreadable region until the file is moved aside and the service restarted", settled);
    }

    /// <summary>
    /// A DAMAGED FILE WHOSE NAME SAYS NOTHING IS ITS HEADER'S WINDOW once the retries that settle it can
    /// read the header. Held at startup, it claimed every window — neither its name nor its header could
    /// say otherwise. Two retries find it damaged with its header readable: from then on only the
    /// header's window is unreadable. Left at every window, one damaged copy made the whole install
    /// unreadable until a restart, under a banner promising a background retry that no longer comes.
    /// </summary>
    [Fact]
    public async Task A_nameless_file_a_retry_finds_damaged_is_unreadable_over_its_header_s_window_only()
    {
        string dir      = Dir("damaged-nameless");
        string written  = WriteSegment(dir, 3_000, _baseNano, count: 20);
        string nameless = Path.Combine(dir, "spans-copy.trc");
        File.Move(written, nameless);
        WriteSegment(dir, 4_000, _baseNano + 2 * Hour, count: 10);

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        using (new FileStream(nameless, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            e.LoadColdSegments();
            Assert.Equal(1, e.DeferredColdSegmentCountForTest);
            Assert.True((await ListAsync(e, _baseNano + 2 * Hour - Second, _baseNano + 2 * Hour + Second)).Unreadable,
                "a held file that names no window left another window complete");
        }

        CorruptFooter(nameless);
        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);              // one look: not yet
        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());

        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.True(File.Exists(nameless));
        Assert.Equal(QueryAvailability.Available, e.Availability);
        var over = await ListAsync(e, _baseNano - Second, _baseNano + Second);
        Assert.True(over.Unreadable, "the damaged file's own window was called complete");
        var other = await ListAsync(e, _baseNano + 2 * Hour - Second, _baseNano + 2 * Hour + Second);
        Assert.False(other.Unreadable, "a damaged file whose header says its window still made every window unreadable");
        Assert.Equal(10, other.Rows.Count);
        var month = await SearchAsync(e, _baseNano + 30 * 24 * Hour, _baseNano + 31 * 24 * Hour);
        Assert.False(month.Unreadable);
    }

    /// <summary>
    /// A FILE GONE BEFORE ITS RETRY TAKES ITS INDEX RUN WITH IT — once a second look has found it gone
    /// too. Its catalog entry is dropped, as the next start's reconcile would drop it, and the run that
    /// covered only that file is closed and deleted — not left open until a restart, holding a bloom in
    /// memory and a handle on a <c>.tix</c> that no lookup would consult. After one look, both stay: a
    /// file moved out for an instant comes back to find its id.
    /// </summary>
    [Fact]
    public void A_file_gone_before_its_retry_has_its_catalog_entry_and_its_index_run_retired()
    {
        string dir  = Dir("gone-run");
        string busy = WriteSegment(dir, 5_000, _baseNano, count: 20);
        string tix  = Path.ChangeExtension(busy, ".tix");
        Assert.True(File.Exists(tix), "the flush wrote no index run beside its segment");

        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads);
        e.LoadColdSegments();
        Assert.Equal(1, e.DescribeIndex().OpenRuns);
        Assert.Equal(1, e.CatalogCountsForTest.Segments);

        reads.ReleaseAll();
        File.Delete(busy);
        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());
        Assert.Equal(1, e.CatalogCountsForTest.Segments);                // one look retires nothing
        Assert.Equal(1, e.DescribeIndex().OpenRuns);
        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());

        Assert.Equal(0, e.CatalogCountsForTest.Segments);
        Assert.Equal(0, e.DescribeIndex().OpenRuns);
        Assert.False(File.Exists(tix), "the index run of a file that is gone was left on disk");
    }

    /// <summary>
    /// GONE AT TWO OPENS, BACK BY THE VERDICT: NOT SETTLED, AND READ (#183 round 4). The file system is
    /// asked before a file two opens found gone is settled — it says the file is there: a file moved out
    /// and straight back. It is not said to be gone and stays on the queue, the store Degraded, a first
    /// look again after the first pause; the next pass reads it, and it joins with its catalog id. A file
    /// system that cannot be asked gives no answer: a failure, its pause doubled. The opens here say "not
    /// found" for a file that never left, the way a file moved out and straight back looks.
    /// </summary>
    [Theory]
    [InlineData("there")]
    [InlineData("not to be asked")]
    public void A_file_back_by_the_time_two_opens_found_it_gone_is_not_settled_and_the_next_pass_reads_it(string verdict)
    {
        string dir  = Dir("gone-and-back-" + verdict.Replace(' ', '-'));
        string busy = WriteSegment(dir, 6_000, _baseNano, count: 20);
        WriteSegment(dir, 7_000, _baseNano + 2 * Hour, count: 10);

        var lines = new Lines();
        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads, clock, lines);
        e.LoadColdSegments();
        Assert.Equal(2, e.CatalogCountsForTest.Segments);

        reads.ReleaseAll();
        reads.OnOpen = (_, path) => { if (path == busy) throw new FileNotFoundException("moved out", path); };
        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());
        if (verdict == "not to be asked")
            FileRefusal.ForTest.Value = (p, a) =>
                a == FileRefusal.Access.Look && p == busy ? new IOException("test: the share did not answer") : null;
        try     { Assert.Equal(0, e.RetryDeferredColdSegmentsForTest()); }
        finally { FileRefusal.ForTest.Value = null; }

        Assert.Equal(1, e.DeferredColdSegmentCountForTest);              // not settled
        Assert.Equal(QueryAvailability.Degraded, e.Availability);
        Assert.DoesNotContain(lines.All, l => l.Message.Contains("is gone from disk", StringComparison.Ordinal));
        Assert.Equal(TimeSpan.FromSeconds(verdict == "there" ? 10 : 20), e.NextDeferredRetryIn());
        Assert.Equal(2, e.CatalogCountsForTest.Segments);

        reads.OnOpen = null;
        Assert.Equal(1, e.RetryDeferredColdSegmentsForTest());           // the next pass reads it
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.NotEqual(0UL, Assert.Single(e.ColdSegmentsForTest, s => s.FilePath == busy).SegmentId);
        Assert.Equal(2, e.CatalogCountsForTest.Segments);
    }

    /// <summary>
    /// AFTER A VERDICT THAT FOUND THE FILE BACK, TWO LOOKS AGAIN FROM THE FIRST PAUSE (#190 round 2). Two
    /// opens ten seconds apart find no file, and the file system shows it: not settled, and the next
    /// attempt is due ten seconds after that verdict — a pass 9 999 ms on opens nothing. What the two opens
    /// saw is forgotten: the file gone for real by the next open, that open is a first look, and it takes
    /// a second, ten seconds on, to settle the file as gone.
    /// </summary>
    [Fact]
    public void A_verdict_that_finds_the_file_back_starts_two_looks_again_from_the_first_pause()
    {
        string dir  = Dir("back-then-gone");
        string busy = WriteSegment(dir, 6_000, _baseNano, count: 20);
        WriteSegment(dir, 7_000, _baseNano + 2 * Hour, count: 10);

        var lines = new Lines();
        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads, clock, lines);
        e.LoadColdSegments();
        reads.ReleaseAll();
        reads.OnOpen = (_, path) => { if (path == busy) throw new FileNotFoundException("test: moved out", path); };

        clock.Advance(10_000);
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);           // a first look: no file
        clock.Advance(10_000);
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);           // the second, and the file system shows it
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn());  // from the verdict, not from the first look

        reads.ResetCount();
        clock.Advance(9_999);
        e.RetryDeferredColdSegments();
        Assert.Equal(0, reads.Opens);                                     // not due yet: nothing opened

        File.Move(busy, busy + ".aside");                                 // gone for real now
        clock.Advance(1);
        e.RetryDeferredColdSegments();
        Assert.Equal(1, reads.Opens);
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);               // a first look, not a verdict
        Assert.DoesNotContain(lines.All, l => l.Message.Contains("is gone from disk", StringComparison.Ordinal));

        clock.Advance(10_000);
        e.RetryDeferredColdSegments();                                    // the second agrees: gone
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        lines.About(MsLogLevel.Warning, busy, "is gone from disk");
    }

    /// <summary>
    /// A FILE THE FILE SYSTEM SHOWS AND NO OPEN FINDS WAITS A GROWING PAUSE, SAID ONCE (#190 round 2). Here
    /// every open of a file that never left, and is no link, says "not found". The first verdict that finds
    /// it there is a file moved out and straight back: two looks again from ten seconds later. The second
    /// in a row is a failure, and so is each after it, the pause doubling up to ten minutes across the
    /// looks; one Warning says what the file system shows and no open finds, and — apart (#193) — until
    /// what the store stays Degraded and until what its window stays unreadable; the store stays Degraded,
    /// and nothing calls the file gone. Once an open finds it, the pass it is due at reads it. (A link whose
    /// target is gone is settled as gone: see the next fact.) The Warning names what ends what (#194 round 2):
    /// retention, for a file that claims a window, and for one that claims none, nothing but a read.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_file_the_file_system_shows_and_no_open_finds_waits_a_growing_pause_and_is_said_once(bool named)
    {
        string dir     = Dir("shown-not-found-" + named);
        string written = WriteSegment(dir, 6_000, _baseNano, count: 20);
        string busy    = named ? written : Path.Combine(dir, "spans-copy.trc");
        if (!named) File.Move(written, busy);
        WriteSegment(dir, 7_000, _baseNano + 2 * Hour, count: 10);

        var lines = new Lines();
        var clock = new Clock();
        var reads = new Reads();
        using var e = Open(dir, reads, clock, lines);
        using (new FileStream(busy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            e.LoadColdSegments();                                        // held: not even its header read
        reads.OnOpen = (_, path) => { if (path == busy) throw new FileNotFoundException("test: the target is not there", path); };

        var   wait   = TimeSpan.FromSeconds(10);                          // the scan's first
        int[] pauses = [10, 20, 40, 80, 160, 320, 600, 600];             // after each verdict
        foreach (int seconds in pauses)
        {
            clock.Advance((long)wait.TotalMilliseconds);
            Assert.Equal(0, e.RetryDeferredColdSegments().Joined);       // a first look: no file
            Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn());
            clock.Advance(10_000);
            Assert.Equal(0, e.RetryDeferredColdSegments().Joined);       // the second, and the file system shows it
            wait = e.NextDeferredRetryIn()!.Value;
            Assert.Equal(TimeSpan.FromSeconds(seconds), wait);
            Assert.Equal(1, e.DeferredColdSegmentCountForTest);
            Assert.Equal(QueryAvailability.Degraded, e.Availability);
        }
        string said = lines.About(MsLogLevel.Warning, busy, "no open finds it");
        Assert.Contains("it is not a link whose target is gone (such a link is settled as gone)", said);
        Assert.Contains("doubles up to ten minutes", said);
        Assert.Contains("The trace store stays Degraded until an open finds the file and reads it, finds it in a newer "
                      + "format or damaged at two looks", said);
        if (named)
        {
            Assert.Contains("; until the file system no longer shows it and two looks settle it as gone; or until retention "
                          + $"passes the window recorded for it at startup, [{_baseNano}, {_baseNano + 19 * Ms}]. That window "
                          + "is reported unreadable until an open reads the file or retention passes it — or, once two "
                          + "looks have settled the file, until the service restarts", said);
        }
        else
        {
            Assert.Contains(", or until the file system no longer shows it and two looks settle it as gone. Neither its "
                          + "name nor its header said which window it held, so retention ends neither that nor the "
                          + "unreadable region every trace query reports for it: that lasts until an open reads the file "
                          + "— or, once two looks have settled the file, until the service restarts", said);
        }
        Assert.EndsWith("Said once per file", said);
        Assert.DoesNotContain(lines.All, l => l.Message.Contains("is gone from disk", StringComparison.Ordinal));
        Assert.DoesNotContain(lines.All, l => l.Message.Contains("is a link whose target is gone", StringComparison.Ordinal));

        reads.OnOpen = null;                                              // the target is back
        reads.ResetCount();
        clock.Advance((long)wait.TotalMilliseconds - 1);
        e.RetryDeferredColdSegments();
        Assert.Equal(0, reads.Opens);                                     // its pause holds
        clock.Advance(1);
        Assert.Equal(1, e.RetryDeferredColdSegments().Joined);
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);
    }

    /// <summary>
    /// A LINK WHOSE TARGET IS GONE IS SETTLED AS GONE AFTER TWO LOOKS, ITS CATALOG ENTRY KEPT (#193). The
    /// file the scan deferred becomes a link to nothing: the look reads the link and says it is there, every
    /// open follows it and finds no file. Taken for "shown, not found", it held the store Degraded until a
    /// restart — for ever, under a file whose name claims no window. Now the two looks settle it as gone, in
    /// words that say it is a link: nothing waits on it, the store leaves Degraded, its window stays
    /// unreadable, and its catalog entry stays for the next start, which tries it again. A real link where the
    /// platform makes one without a privilege — Linux; Windows in Developer Mode or elevated; elsewhere the
    /// engine is told through its seam that the path is one, and the test says which in its output.
    /// </summary>
    [Fact]
    public void A_link_whose_target_is_gone_is_settled_as_gone_after_two_looks_its_catalog_entry_kept()
    {
        string dir  = Dir("link-to-nothing");
        string busy = WriteSegment(dir, 6_000, _baseNano, count: 20);
        WriteSegment(dir, 7_000, _baseNano + 2 * Hour, count: 10);

        var lines = new Lines();
        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads, clock, lines);
        e.LoadColdSegments();
        reads.ReleaseAll();
        Assert.Equal(2, e.CatalogCountsForTest.Segments);

        bool real = TryLinkToNothing(busy, Path.Combine(dir, "moved-away.trc"));
        if (!real)
        {
            reads.OnOpen = (_, path) => { if (path == busy) throw new FileNotFoundException("test: the link's target is not there", path); };
            e.LinkLeadsNowhereForTest = path => path == busy;
        }
        _out.WriteLine(real ? "a real link to nothing"
                            : "this machine makes no file link without a privilege: the engine is told through its seam");

        clock.Advance(10_000);
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);           // no file: a first look
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Degraded, e.Availability);
        clock.Advance(10_000);
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);           // no file again, and the file system shows the link

        Assert.Equal(0, e.DeferredColdSegmentCountForTest);              // settled: nothing waits on it
        Assert.Null(e.NextDeferredRetryIn());
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.Equal(1, e.UnreadableFileCountForTest);                   // its window still reported unreadable
        Assert.Equal(2, e.CatalogCountsForTest.Segments);                // its entry kept: the link is on disk
        string said = lines.About(MsLogLevel.Warning, busy, "is a link whose target is gone");
        Assert.Contains("The trace store is not held Degraded for it, and the link is left where it is.", said);
        Assert.Contains("stays reported as unreadable until retention passes that window, or until a restart finds the "
                      + "link's target back or the link removed; a start that finds the link still leading nowhere "
                      + "defers it again", said);
        Assert.DoesNotContain(lines.All, l => l.Message.Contains("no open finds it", StringComparison.Ordinal));
        Assert.DoesNotContain(lines.All, l => l.Message.Contains("is gone from disk", StringComparison.Ordinal));
    }

    /// <summary>
    /// NO FILE, BY A DIRECTORY THAT IS NOT THERE (#194 round 2). Windows answers the open of a link whose
    /// target's directory — or drive — is gone with a path not found (DirectoryNotFoundException), where
    /// Linux says the file is not found. With the data directory there, that is a look like any that found
    /// no file: the first one's pause is a look's, ten seconds, and two of them settle the link as gone.
    /// Taken for a failure, the link Linux settled held the store Degraded on Windows for the life of the
    /// process, every trace alert rule silent and nothing said above Debug. Through the seam, so it runs
    /// everywhere; a real link is the fact after it.
    /// </summary>
    [Fact]
    public void An_open_that_finds_no_directory_on_the_way_is_a_look_and_two_settle_a_link_to_nothing()
    {
        using var e = DeferredAtStartup("no-dir-seam", out string busy, out var clock, out var lines, out var reads);
        reads.OnOpen = (_, path) =>
        {
            if (path == busy) throw new DirectoryNotFoundException($"test: Could not find a part of the path '{path}'.");
        };
        e.LinkLeadsNowhereForTest = path => path == busy;

        string said = SettledAsALinkToNothingAfterTwoLooks(e, clock, lines, busy, segments: 2);
        Assert.Contains("stays reported as unreadable until retention passes that window, or until a restart finds the "
                      + "link's target back or the link removed", said);
    }

    /// <summary>
    /// …BUT NOT FROM A PATH THE FILE SYSTEM DOES NOT SHOW (#194 round 3). An open that meets a path not found,
    /// where the look at the path itself finds it gone too — a path through a directory link that leads nowhere,
    /// a data directory whose volume dropped, which DataVolumeLooksAbsent cannot see behind the link on Windows —
    /// or will not describe it, is no look: a failure, tried again after twenty seconds and then forty, the store
    /// Degraded, nothing settled and nothing said of it as gone. Taken for a look, every deferred file of the
    /// volume was settled as gone and read by nobody when it came back. Through the seam, so it runs
    /// everywhere; a real link that leads nowhere is the data directory's fact above.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_open_that_finds_no_directory_on_the_way_to_a_path_not_shown_is_a_failure_not_a_look(bool lookFindsItGone)
    {
        using var e = DeferredAtStartup("no-dir-not-shown", out string busy, out var clock, out var lines, out var reads);
        reads.OnOpen = (_, path) =>
        {
            if (path == busy) throw new DirectoryNotFoundException($"test: Could not find a part of the path '{path}'.");
        };
        FileRefusal.ForTest.Value = (p, a) => a != FileRefusal.Access.Look || p != busy ? null
            : lookFindsItGone ? new DirectoryNotFoundException($"test: Could not find a part of the path '{p}'.")
            : new IOException("test: the share did not answer");
        try
        {
            for (int pass = 0, pause = 20; pass < 2; pass++, pause *= 2)
            {
                clock.Advance((long)e.NextDeferredRetryIn()!.Value.TotalMilliseconds);
                Assert.Equal(0, e.RetryDeferredColdSegments().Joined);
                Assert.Equal(1, e.DeferredColdSegmentCountForTest);              // not settled
                Assert.Equal(QueryAvailability.Degraded, e.Availability);
                Assert.Equal(TimeSpan.FromSeconds(pause), e.NextDeferredRetryIn()); // a failure's pause, not a look's ten seconds
            }
        }
        finally { FileRefusal.ForTest.Value = null; }
        Assert.Equal(2, e.CatalogCountsForTest.Segments);                    // its entry kept
        Assert.DoesNotContain(lines.All, l => l.Message.Contains("is gone from disk", StringComparison.Ordinal));
        Assert.DoesNotContain(lines.All, l => l.Message.Contains("is a link whose target is gone", StringComparison.Ordinal));
    }

    /// <summary>
    /// …AND A REAL LINK WHOSE TARGET'S DIRECTORY IS GONE: the open meets a path not found on Windows, as
    /// measured, and a file not found on Linux; two looks settle the link as gone on both.
    /// </summary>
    [FactWhereFileLinks]
    public void A_link_whose_target_directory_is_gone_is_settled_as_gone_after_two_looks()
    {
        using var e = DeferredAtStartup("no-dir-link", out string busy, out var clock, out var lines, out var reads);
        Assert.True(TryLinkToNothing(busy, Path.Combine(Path.GetDirectoryName(busy)!, "gone-dir", "seg.trc")));
        var met = new List<Type>();
        e._readColdSegmentInfoForTest = path =>
        {
            try { return reads.Read(path); }
            catch (Exception ex) when (path == busy) { lock (met) met.Add(ex.GetType()); throw; }
        };

        SettledAsALinkToNothingAfterTwoLooks(e, clock, lines, busy, segments: 2);
        Assert.Equal(2, met.Count);
        Assert.All(met, t => Assert.Equal(OperatingSystem.IsWindows() ? typeof(DirectoryNotFoundException)
                                                                      : typeof(FileNotFoundException), t));
    }

    /// <summary>
    /// SHOWN AT STARTUP, NOT FOUND: NO HANDOVER (#194 round 2). The scan lists a file, no open finds it, and
    /// the file system still shows it — a link whose target is gone. A handover's source is gone by the look
    /// and is skipped as before (TraceColdScanFailureLogTests); this one is deferred, its window unreadable
    /// and the store Degraded, and the retry's two looks settle it, its window still unreadable. Skipped at
    /// Debug, it was read as nothing: no window unreadable, the store Available, every trace alert rule
    /// counting its window as whole. Through the seam; a real link is the fact after it.
    /// </summary>
    [Fact]
    public async Task A_file_shown_but_not_found_at_startup_is_deferred_not_taken_for_a_handover()
    {
        string dir  = Dir("startup-shown");
        string busy = WriteSegment(dir, 6_000, _baseNano, count: 20);
        WriteSegment(dir, 7_000, _baseNano + 2 * Hour, count: 10);
        var lines = new Lines();
        var clock = new Clock();
        var reads = new Reads();
        reads.OnOpen = (_, path) => { if (path == busy) throw new FileNotFoundException("test: the link's target is not there", path); };
        using var e = Open(dir, reads, clock, lines);
        e.LoadColdSegments();

        StartupDeferredIt(e, lines, busy);
        Assert.True((await ListAsync(e, _baseNano - Second, _baseNano + Second)).Unreadable);

        e.LinkLeadsNowhereForTest = path => path == busy;
        SettledAsALinkToNothingAfterTwoLooks(e, clock, lines, busy, segments: 2);
        Assert.True((await ListAsync(e, _baseNano - Second, _baseNano + Second)).Unreadable);
    }

    /// <summary>
    /// NOT FOUND AT STARTUP, AND NOT TO BE LOOKED AT: NO HANDOVER EITHER (#194 round 3). The scan lists a file, no
    /// open finds it, and the file system will not say whether the path is there — a look refused, a share that
    /// did not answer. Only a look that finds the path gone proves a handover (a merge's sources are gone by
    /// then), at the first open and after the retries alike: this one is deferred, its window unreadable and the
    /// store Degraded, and the retry's looks decide. Skipped as a handover, its window was read as whole while
    /// the file may be there. Through the seam.
    /// </summary>
    [Fact]
    public async Task A_file_not_found_at_startup_whose_look_is_refused_is_deferred_not_taken_for_a_handover()
    {
        string dir  = Dir("startup-unlooked");
        string busy = WriteSegment(dir, 6_000, _baseNano, count: 20);
        WriteSegment(dir, 7_000, _baseNano + 2 * Hour, count: 10);
        var lines = new Lines();
        var clock = new Clock();
        var reads = new Reads();
        reads.OnOpen = (_, path) => { if (path == busy) throw new FileNotFoundException("test: not found", path); };
        using var e = Open(dir, reads, clock, lines);
        FileRefusal.ForTest.Value = (p, a) =>
            a == FileRefusal.Access.Look && p == busy ? new IOException("test: the share did not answer") : null;
        try { e.LoadColdSegments(); }
        finally { FileRefusal.ForTest.Value = null; }

        StartupDeferredIt(e, lines, busy);
        Assert.True((await ListAsync(e, _baseNano - Second, _baseNano + Second)).Unreadable);
    }

    /// <summary>…AND A REAL LINK TO NOTHING MET AT STARTUP: deferred, and settled as gone by two looks.</summary>
    [FactWhereFileLinks]
    public async Task A_link_to_nothing_met_at_startup_is_deferred_and_two_looks_settle_it()
    {
        string dir  = Dir("startup-link");
        string busy = WriteSegment(dir, 6_000, _baseNano, count: 20);
        WriteSegment(dir, 7_000, _baseNano + 2 * Hour, count: 10);
        Assert.True(TryLinkToNothing(busy, Path.Combine(dir, "moved-away.trc")));
        var lines = new Lines();
        var clock = new Clock();
        using var e = Open(dir, new Reads(), clock, lines);
        e.LoadColdSegments();

        StartupDeferredIt(e, lines, busy);
        Assert.True((await ListAsync(e, _baseNano - Second, _baseNano + Second)).Unreadable);

        SettledAsALinkToNothingAfterTwoLooks(e, clock, lines, busy, segments: 2);
        Assert.True((await ListAsync(e, _baseNano - Second, _baseNano + Second)).Unreadable);
    }

    /// <summary>
    /// A LINK TO NOTHING THAT CLAIMS NO WINDOW (#194 round 2): its name says none and its header was not
    /// read at startup, so it claims every window. Two looks settle it as any link to nothing, and its line
    /// says what that leaves: every trace query reports an unreadable region until a restart finds the link's
    /// target back or the link removed — no retention ends it — and a start that finds the link still leading
    /// nowhere defers it again (#194 round 3).
    /// </summary>
    [Fact]
    public async Task A_link_to_nothing_that_claims_no_window_says_every_query_stays_unreadable_until_a_restart()
    {
        string dir     = Dir("link-unranged");
        string written = WriteSegment(dir, 1_000, _baseNano, count: 20);
        string file    = Path.Combine(dir, "spans-copy.trc");
        File.Move(written, file);
        WriteSegment(dir, 2_000, _baseNano + 2 * Hour, count: 10);

        var lines = new Lines();
        var clock = new Clock();
        var reads = new Reads();
        using var e = Open(dir, reads, clock, lines);
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            e.LoadColdSegments();                                        // held: not even its header read
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);

        reads.OnOpen = (_, path) => { if (path == file) throw new FileNotFoundException("test: the link's target is not there", path); };
        e.LinkLeadsNowhereForTest = path => path == file;
        string said = SettledAsALinkToNothingAfterTwoLooks(e, clock, lines, file, segments: null);
        Assert.Contains("Neither its name nor its header said which window it held, so every trace query reports "
                      + "an unreadable region until a restart finds the link's target back or the link removed", said);
        Assert.DoesNotContain("retention", said);
        Assert.True((await ListAsync(e, _baseNano + 2 * Hour - Second, _baseNano + 2 * Hour + Second)).Unreadable);
    }

    /// <summary>
    /// A LINK WHOSE OWN LOOK IS REFUSED IS NOT SETTLED (#194 round 2). No open finds the file, and its target,
    /// by the seam, is gone — but the file system will not describe the path itself, so nothing says it shows
    /// a link at all. That is no verdict: a failure, retried, the store Degraded, and no line says it is a
    /// link to nothing. Settled on its target's word alone, a path no look reached was given up on.
    /// </summary>
    [Fact]
    public void A_link_whose_own_look_is_refused_is_not_settled_though_its_target_is_gone()
    {
        using var e = DeferredAtStartup("link-unlooked", out string busy, out var clock, out var lines, out var reads);
        reads.OnOpen = (_, path) => { if (path == busy) throw new FileNotFoundException("test: the link's target is not there", path); };
        e.LinkLeadsNowhereForTest = path => path == busy;
        FileRefusal.ForTest.Value = (p, a) =>
            a == FileRefusal.Access.Look && p == busy ? new IOException("test: the share did not answer") : null;
        try
        {
            for (int pass = 0; pass < 3; pass++)                         // a look, a second that settles nothing, and on
            {
                clock.Advance((long)e.NextDeferredRetryIn()!.Value.TotalMilliseconds);
                Assert.Equal(0, e.RetryDeferredColdSegments().Joined);
                Assert.Equal(1, e.DeferredColdSegmentCountForTest);
                Assert.Equal(QueryAvailability.Degraded, e.Availability);
            }
        }
        finally { FileRefusal.ForTest.Value = null; }
        Assert.NotNull(e.NextDeferredRetryIn());
        Assert.DoesNotContain(lines.All, l => l.Message.Contains("is a link whose target is gone", StringComparison.Ordinal));
        Assert.DoesNotContain(lines.All, l => l.Message.Contains("is gone from disk", StringComparison.Ordinal));
    }

    /// <summary>
    /// Two segments, the first held at startup and so deferred, then let go: the engine over them, its clock,
    /// its lines and its seam. Its catalog names both.
    /// </summary>
    private TraceStorageEngine DeferredAtStartup(string name, out string busy, out Clock clock, out Lines lines, out Reads reads)
    {
        string dir = Dir(name);
        busy  = WriteSegment(dir, 6_000, _baseNano, count: 20);
        WriteSegment(dir, 7_000, _baseNano + 2 * Hour, count: 10);
        lines = new Lines();
        clock = new Clock();
        reads = new Reads();
        reads.Hold(busy);
        var e = Open(dir, reads, clock, lines);
        e.LoadColdSegments();
        reads.ReleaseAll();
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(2, e.CatalogCountsForTest.Segments);
        return e;
    }

    /// <summary>
    /// The scan deferred <paramref name="busy"/>, not skipped it as a handover: the store Degraded. And its first
    /// Warning says what the scan does (#194 round 3): it tries the file again at once and defers what that leaves
    /// unread — not a request's "stays in the snapshot, the next request retries it".
    /// </summary>
    private static void StartupDeferredIt(TraceStorageEngine e, Lines lines, string busy)
    {
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Degraded, e.Availability);
        Assert.DoesNotContain(lines.All, l => l.Message.Contains("retired by the engine", StringComparison.Ordinal));
        lines.About(MsLogLevel.Error, busy, "could not be read at startup");
        string warned = lines.About(MsLogLevel.Warning, busy, "Cold segment load: segment ");
        Assert.Contains("treated as transient: the startup scan tries it again at once, and a file those tries leave "
                      + "unread — not found gone, damaged or in a newer format — is deferred and tried again in the "
                      + "background", warned);
        Assert.DoesNotContain("snapshot", warned);
        Assert.DoesNotContain("next request", warned);
    }

    /// <summary>
    /// The deferred <paramref name="busy"/>, a link to nothing by now, through two retries ten seconds apart:
    /// the first a look, its pause a look's ten seconds and not a failure's twenty; the second settles it as
    /// gone, in a link's words — nothing waits on it, the store Available, its window still unreadable, and,
    /// where the test counts them, its catalog entry kept. Returns that line.
    /// </summary>
    private static string SettledAsALinkToNothingAfterTwoLooks(TraceStorageEngine e, Clock clock, Lines lines, string busy, int? segments)
    {
        clock.Advance(10_000);
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);           // no file: a first look
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn()); // a look's pause, not a failure's
        Assert.Equal(QueryAvailability.Degraded, e.Availability);
        clock.Advance(10_000);
        Assert.Equal(0, e.RetryDeferredColdSegments().Joined);           // no file again, and the file system shows the link

        Assert.Equal(0, e.DeferredColdSegmentCountForTest);              // settled: nothing waits on it
        Assert.Null(e.NextDeferredRetryIn());
        Assert.Equal(QueryAvailability.Available, e.Availability);
        Assert.Equal(1, e.UnreadableFileCountForTest);                   // its window still reported unreadable
        if (segments is int n) Assert.Equal(n, e.CatalogCountsForTest.Segments);   // its entry kept: the link is on disk
        string said = lines.About(MsLogLevel.Warning, busy, "is a link whose target is gone");
        Assert.Contains("The trace store is not held Degraded for it, and the link is left where it is.", said);
        Assert.EndsWith("a start that finds the link still leading nowhere defers it again, and the trace store is "
                      + "Degraded until two looks settle it the same way", said);
        Assert.DoesNotContain(lines.All, l => l.Message.Contains("no open finds it", StringComparison.Ordinal));
        Assert.DoesNotContain(lines.All, l => l.Message.Contains("is gone from disk", StringComparison.Ordinal));
        return said;
    }

    /// <summary>
    /// WHAT IS NO LINK TO NOTHING (#193): a file that is no link, and a path with nothing at it. Everywhere.
    /// </summary>
    [Fact]
    public void A_file_that_is_no_link_and_a_path_with_nothing_at_it_are_no_link_to_nothing()
    {
        string dir  = Dir("link-probe-none");
        string file = Path.Combine(dir, "file.trc");
        File.WriteAllBytes(file, [1, 2, 3]);
        Assert.False(TraceStorageEngine.LinkLeadsNowhere(file));                              // no link
        Assert.False(TraceStorageEngine.LinkLeadsNowhere(Path.Combine(dir, "none.trc")));     // nothing at all
    }

    /// <summary>
    /// WHAT A LINK TO NOTHING IS (#193): a link whose final target the file system says is not there — the
    /// file gone, or a directory on its way to it, or on Windows its drive (#194 round 2) — and so a link to
    /// such a link. Not a link to a file that is there, a link whose target the file system will not
    /// describe, or a loop. Where the machine makes no file link this is reported skipped, not passed.
    /// </summary>
    [FactWhereFileLinks]
    public void A_link_to_nothing_is_a_link_whose_final_target_the_file_system_says_is_not_there()
    {
        string dir  = Dir("link-probe");
        string file = Path.Combine(dir, "file.trc");
        File.WriteAllBytes(file, [1, 2, 3]);

        string toFile = Path.Combine(dir, "to-file.trc");
        Assert.True(TryFileLink(toFile, file));
        Assert.False(TraceStorageEngine.LinkLeadsNowhere(toFile));                            // its target is there

        string gone      = Path.Combine(dir, "gone.trc");
        string toNothing = Path.Combine(dir, "to-nothing.trc");
        string toLink    = Path.Combine(dir, "to-link.trc");
        string toNoDir   = Path.Combine(dir, "to-no-dir.trc");
        Assert.True(TryFileLink(toNothing, gone));
        Assert.True(TryFileLink(toLink, toNothing));
        Assert.True(TryFileLink(toNoDir, Path.Combine(dir, "gone-dir", "seg.trc")));
        Assert.True(TraceStorageEngine.LinkLeadsNowhere(toNothing));
        Assert.True(TraceStorageEngine.LinkLeadsNowhere(toLink));                             // a link to a link to nothing
        Assert.True(TraceStorageEngine.LinkLeadsNowhere(toNoDir));                            // its target's directory gone
        if (OperatingSystem.IsWindows() && FreeDriveLetter() is char free)
        {
            string toNoDrive = Path.Combine(dir, "to-no-drive.trc");
            Assert.True(TryFileLink(toNoDrive, $@"{free}:\archive\seg.trc"));
            Assert.True(TraceStorageEngine.LinkLeadsNowhere(toNoDrive));                      // a drive letter with no drive behind it
        }

        FileRefusal.ForTest.Value = (p, a) =>
            a == FileRefusal.Access.Look && p == gone ? new IOException("test: the share did not answer") : null;
        try { Assert.False(TraceStorageEngine.LinkLeadsNowhere(toNothing)); }                 // its target not to be asked
        finally { FileRefusal.ForTest.Value = null; }

        string loopA = Path.Combine(dir, "loop-a.trc"), loopB = Path.Combine(dir, "loop-b.trc");
        Assert.True(TryFileLink(loopA, loopB));
        Assert.True(TryFileLink(loopB, loopA));
        Assert.False(TraceStorageEngine.LinkLeadsNowhere(loopA));                             // a loop: resolving it throws
    }

    /// <summary>
    /// Makes <paramref name="path"/> a file link to <paramref name="target"/>, which is not there, in place of
    /// the file at it; false, the file put back as it was, where the platform makes no file link without a
    /// privilege (Windows outside Developer Mode, not elevated).
    /// </summary>
    private static bool TryLinkToNothing(string path, string target)
    {
        string aside = path + ".aside";
        File.Move(path, aside);
        if (TryFileLink(path, target))
        {
            File.Delete(aside);
            return true;
        }
        File.Move(aside, path);
        return false;
    }

    /// <summary>A file symbolic link at <paramref name="link"/> to <paramref name="target"/>; false where the platform makes none without a privilege.</summary>
    private static bool TryFileLink(string link, string target)
    {
        try { File.CreateSymbolicLink(link, target); return true; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return false; }
    }

    /// <summary>A drive letter with no drive behind it, from Z down; null when every one has a drive.</summary>
    private static char? FreeDriveLetter()
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        for (char c = 'Z'; c >= 'D'; c--)
            if (!used.Contains(c)) return c;
        return null;
    }

    /// <summary>
    /// A fact about file links (#194 round 2): run where this machine makes a file symbolic link without a
    /// privilege — Linux; Windows in Developer Mode or elevated — and reported SKIPPED elsewhere, not passed
    /// by returning early: a skip is in the tally CI's skip guard reads, and a pass that asserted nothing is
    /// not. Its name begins with "Fact", so the Linux step that holds every fact of this class to running and
    /// passing there counts these too; there a file link is always made.
    /// </summary>
    public sealed class FactWhereFileLinksAttribute : FactAttribute
    {
        private static readonly Lazy<bool> Made = new(MakesAFileLink);

        public FactWhereFileLinksAttribute()
        {
            if (!Made.Value)
                Skip = "This machine makes no file symbolic link without a privilege (Windows outside Developer Mode, not elevated)";
        }

        /// <summary>Whether this machine makes a file link: one made in a directory of its own, which is then removed.</summary>
        private static bool MakesAFileLink()
        {
            string dir = Path.Combine(Path.GetTempPath(), "ameto-link-probe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try     { return TryFileLink(Path.Combine(dir, "link.trc"), Path.Combine(dir, "target.trc")); }
            finally { TestDataDirectory.Delete(dir); }
        }
    }

    /// <summary>
    /// AN OPEN THAT FINDS BYTES ENDS A RUN OF "SHOWN, NOT FOUND" (#190 round 2). A verdict finds the file
    /// there after two opens found none; the next open finds it — damaged, something still at it — and the
    /// two after that find no file again: that verdict is the first of a new run, not the second in a row.
    /// Two looks again from ten seconds later, and nothing said.
    /// </summary>
    [Fact]
    public void An_open_that_finds_bytes_ends_a_run_of_a_file_shown_and_not_found()
    {
        string dir  = Dir("shown-found-shown");
        string busy = WriteSegment(dir, 6_000, _baseNano, count: 20);
        WriteSegment(dir, 7_000, _baseNano + 2 * Hour, count: 10);

        var lines = new Lines();
        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads, clock, lines);
        e.LoadColdSegments();
        reads.ReleaseAll();
        bool notFound = true;
        reads.OnOpen = (_, path) =>
        {
            if (path != busy) return;
            if (notFound) throw new FileNotFoundException("test: not found", path);
            throw new InvalidDataException("test: a header with no end");
        };

        clock.Advance(10_000); e.RetryDeferredColdSegments();            // no file
        clock.Advance(10_000); e.RetryDeferredColdSegments();            // no file, and shown: the first verdict
        Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn());

        notFound = false;
        clock.Advance(10_000); e.RetryDeferredColdSegments();            // bytes, damaged: a first look
        notFound = true;
        clock.Advance(10_000); e.RetryDeferredColdSegments();            // no file: another kind, a first look again
        clock.Advance(10_000); e.RetryDeferredColdSegments();            // no file, and shown: a new run's first
        Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn());
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.DoesNotContain(lines.All, l => l.Message.Contains("no open finds it", StringComparison.Ordinal));
    }

    /// <summary>
    /// …AND SO DOES ONE THE FILE SYSTEM THEN WILL NOT DESCRIBE (#193). As above, but the open that finds the
    /// damaged bytes gets no look: the file system refuses to say the file's size and last write — no look,
    /// a failure, its pause growing. The file was found all the same, so the run ends there: the verdict
    /// that next finds it shown and not found is a new run's first — two looks again from ten seconds
    /// later, and nothing said — not the second in a row, which waited forty seconds and said a Warning.
    /// </summary>
    [Fact]
    public void An_open_that_finds_bytes_ends_a_run_of_a_file_shown_and_not_found_when_no_look_follows()
    {
        string dir  = Dir("shown-found-nolook-shown");
        string busy = WriteSegment(dir, 6_000, _baseNano, count: 20);
        WriteSegment(dir, 7_000, _baseNano + 2 * Hour, count: 10);

        var lines = new Lines();
        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads, clock, lines);
        e.LoadColdSegments();
        reads.ReleaseAll();
        bool notFound = true;
        reads.OnOpen = (_, path) =>
        {
            if (path != busy) return;
            if (notFound) throw new FileNotFoundException("test: not found", path);
            throw new InvalidDataException("test: a header with no end");
        };

        clock.Advance(10_000); e.RetryDeferredColdSegments();            // no file
        clock.Advance(10_000); e.RetryDeferredColdSegments();            // no file, and shown: the first verdict
        Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn());

        notFound = false;
        FileRefusal.ForTest.Value = (p, a) =>
            a == FileRefusal.Access.Look && p == busy ? new IOException("test: the file system did not answer") : null;
        try
        {
            clock.Advance(10_000); e.RetryDeferredColdSegments();        // bytes, damaged, and no look: a failure
        }
        finally { FileRefusal.ForTest.Value = null; }
        TimeSpan failed = e.NextDeferredRetryIn()!.Value;
        Assert.Equal(TimeSpan.FromSeconds(20), failed);                  // the failure's pause, doubled once

        notFound = true;
        clock.Advance((long)failed.TotalMilliseconds); e.RetryDeferredColdSegments();   // no file: a first look
        clock.Advance(10_000); e.RetryDeferredColdSegments();            // no file, and shown: a new run's first
        Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn());
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.DoesNotContain(lines.All, l => l.Message.Contains("no open finds it", StringComparison.Ordinal));
    }

    /// <summary>
    /// THE FIRST WAIT STARTS WHEN THE SCAN ENDS (#183 round 4). A scan defers a held file first and runs
    /// on for a minute after it — a slow share. Stamped from that deferral, the file was due before the
    /// load had ended, and the first pass opened it at once; now it is due ten seconds after the scan's
    /// end, and a pass before that opens nothing.
    /// </summary>
    [Fact]
    public void A_file_the_scan_deferred_is_first_due_ten_seconds_after_the_scan_ends()
    {
        string dir   = Dir("first-wait");
        var    files = WriteSegments(dir, 3);

        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(files[0]);
        reads.OnOpen = (_, path) => { if (path == files[2]) clock.Advance(60_000); };   // the scan runs on a minute
        using var e = Open(dir, reads, clock);
        e.LoadColdSegments();
        reads.OnOpen = null;

        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(TimeSpan.FromSeconds(10), e.NextDeferredRetryIn());
        reads.ResetCount();
        e.RetryDeferredColdSegments();
        Assert.Equal(0, reads.Opens);                                    // not due yet: nothing opened
        clock.Advance(10_000);
        reads.ReleaseAll();
        Assert.Equal(1, e.RetryDeferredColdSegments().Joined);
    }

    /// <summary>
    /// A SCAN THAT FAILED AS A WHOLE HOLDS DEGRADED, whatever a retry reads later. The scan deferred a
    /// held file and then failed — late, after its listing — so the segments it read were never
    /// published. The retry that reads the held file joins it; the store stays Degraded until a
    /// restart, because that one file is not what the scan left behind. The queue emptying is the end
    /// of one reason, not of both.
    /// </summary>
    [Fact]
    public void A_scan_that_failed_after_deferring_a_file_stays_degraded_when_the_retry_reads_it()
    {
        string dir  = Dir("late-failure");
        string busy = WriteSegment(dir, 8_000, _baseNano, count: 20);
        WriteSegment(dir, 9_000, _baseNano + 2 * Hour, count: 10);

        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads);
        e._failColdScanAfterListingForTest = new IOException("injected: the scan failed after its listing");
        e.LoadColdSegments();
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(0, e.ColdSegmentCountForTest);                      // nothing the scan read was published
        Assert.True(e.ColdTierIncompleteForTest);
        Assert.Equal(QueryAvailability.Degraded, e.Availability);

        reads.ReleaseAll();
        Assert.Equal(1, e.RetryDeferredColdSegmentsForTest());

        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(1, e.ColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Degraded, e.Availability);        // the failed scan's reason stands
    }

    // ── Retention ───────────────────────────────────────────────────────────────

    /// <summary>
    /// RETENTION ENDS A FILE'S WAIT once it has passed the window the file claims. Its range is
    /// forgotten — that window may not be asked for — and so is its place in the queue: it is not
    /// retried, and it no longer holds the store Degraded. Held for ever (its permissions refuse every
    /// open), it kept every trace alert rule silent over data retention had already passed. The file
    /// stays on disk. A held file whose name says nothing claims every window, which no cutoff passes:
    /// it waits on.
    /// </summary>
    [Fact]
    public async Task Retention_takes_a_deferred_file_off_the_queue_once_the_cutoff_passes_its_window()
    {
        string dir      = Dir("retention-queue");
        string old      = WriteSegment(dir, 10_000, _baseNano, count: 20);
        string written  = WriteSegment(dir, 11_000, _baseNano + Hour, count: 10);
        string nameless = Path.Combine(dir, "spans-copy.trc");
        File.Move(written, nameless);

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        bool refuse = true;
        e._readColdSegmentInfoForTest = p => refuse ? throw new IOException("busy: refused, every time") : SpanReader.ReadSegmentInfo(p);
        using (new FileStream(nameless, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            e.LoadColdSegments();                                        // the nameless one's header unread: every window
        Assert.Equal(2, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Degraded, e.Availability);

        // Base is months back; a day's TTL puts the cutoff long after the named file's window.
        await e.PruneAsync(TimeSpan.FromDays(1));

        Assert.Equal(1, e.DeferredColdSegmentCountForTest);              // the nameless one waits on
        Assert.Equal(1, e.UnreadableFileCountForTest);
        Assert.True(File.Exists(old), "retention deleted a file it never served");
        Assert.Equal(QueryAvailability.Degraded, e.Availability);

        // The nameless one holds it until it goes too — gone before a retry read it, at two looks. That
        // the prune alone ends a last wait is the next fact's.
        File.Delete(nameless);
        refuse = false;
        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());
        Assert.Equal(QueryAvailability.Degraded, e.Availability);        // one look: not yet
        Assert.Equal(0, e.RetryDeferredColdSegmentsForTest());           // gone at the second: settled, not Degraded
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);
    }

    /// <summary>
    /// …AND WHEN IT ENDS THE LAST WAIT, THE STORE IS AVAILABLE AT ONCE — by the prune itself, not by a
    /// retry that happens to republish the state later. One file refused by its permissions for ever was
    /// the only thing holding the store Degraded, and every trace alert rule silent, over a window
    /// retention had already passed; the file stays on disk for the next start.
    /// </summary>
    [Fact]
    public async Task Retention_that_ends_the_last_wait_leaves_the_store_available_at_once()
    {
        string dir  = Dir("retention-last");
        string held = WriteSegment(dir, 10_000, _baseNano, count: 20);

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        e._readColdSegmentInfoForTest = _ => throw new IOException("busy: refused, every time");
        e.LoadColdSegments();
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Degraded, e.Availability);

        // Base is months back; a day's TTL puts the cutoff long after the file's window.
        await e.PruneAsync(TimeSpan.FromDays(1));

        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);       // no retry ran in between
        Assert.True(File.Exists(held), "retention deleted a file it never served");
    }

    /// <summary>
    /// …AND KEEPS ONE WHOSE WINDOW THE CUTOFF FALLS INSIDE: the newer half of that window is still asked
    /// for, and the file still holds it. Only a window wholly older than the cutoff ends the wait.
    /// </summary>
    [Fact]
    public async Task Retention_keeps_a_deferred_file_whose_window_the_cutoff_falls_inside()
    {
        string dir    = Dir("retention-straddle");
        long   now    = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * Ms;
        long   oldest = now - 48 * Hour, newest = now - 12 * Hour;
        using (var w = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance))
        {
            Write(w, 12_000, oldest);
            Write(w, 12_001, newest);
            w.FlushHotTier();
        }

        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        e._readColdSegmentInfoForTest = _ => throw new IOException("busy");
        e.LoadColdSegments();
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);

        await e.PruneAsync(TimeSpan.FromDays(1));

        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Degraded, e.Availability);
    }

    /// <summary>
    /// …TO THE NANOSECOND: a wait ends when the window's LAST nanosecond is below the cutoff — the cold
    /// segments' own test (<c>MaxStartNano &lt; cutoff</c>) — not when the cutoff reaches it: at a cutoff
    /// equal to it, the file still holds a span that may be asked for. And the line says what is left.
    /// </summary>
    [Fact]
    public void Retention_ends_a_wait_once_the_cutoff_is_past_the_window_s_last_nanosecond_not_at_it()
    {
        string dir  = Dir("retention-edge");
        string held = WriteSegment(dir, 10_000, _baseNano, count: 20);
        Assert.True(UnreadableRegionLog.TryClaimedRange(held, out _, out long max));

        var lines = new Lines();
        var reads = new Reads();
        reads.Hold(held);
        using var e = Open(dir, reads, lines: lines);
        e.LoadColdSegments();

        Assert.Equal(0, e.ExpireDeferredBelowForTest(max));
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Degraded, e.Availability);

        Assert.Equal(1, e.ExpireDeferredBelowForTest(max + 1));
        Assert.Equal(0, e.DeferredColdSegmentCountForTest);
        Assert.Equal(QueryAvailability.Available, e.Availability);
        string said = lines.About(MsLogLevel.Warning, held, "retention has now passed");
        Assert.EndsWith("It is left on disk: a start that can read it serves it until retention deletes it; one that "
                      + "cannot leaves it to retention again, as now", said);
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

    /// <summary>
    /// A FLUSH THAT LANDS WHILE A PASS PUBLISHES IS NOT LOST. The pass reads the snapshot it replaces
    /// under the write lock — the one a flush publishes under — so a segment flushed between the pass's
    /// reads and its publish is in the array the pass replaces. Read before the lock, the swap put back
    /// the array from before the flush, and the flushed segment, its spans already out of the hot tier,
    /// was missing from every answer until a restart.
    /// </summary>
    [Fact]
    public async Task A_segment_flushed_while_a_pass_publishes_is_kept()
    {
        string dir  = Dir("flush-during-publish");
        string busy = WriteSegment(dir, 14_000, _baseNano, count: 20);

        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads);
        e.LoadColdSegments();
        reads.ReleaseAll();

        e._beforeDeferredPublishForTest = () =>
        {
            e._beforeDeferredPublishForTest = null;
            for (int k = 0; k < 10; k++) Write(e, 15_000 + (ulong)k, _baseNano + 2 * Hour + k * Ms);
            e.FlushHotTier();
        };
        Assert.Equal(1, e.RetryDeferredColdSegmentsForTest());

        Assert.Equal(2, e.ColdSegmentCountForTest);
        Assert.Equal(10, (await ListAsync(e, _baseNano + 2 * Hour - Second, _baseNano + 2 * Hour + Second)).Rows.Count);
        Assert.Equal(20, (await ListAsync(e, _baseNano - Second, _baseNano + Second)).Rows.Count);
    }

    // ── Who runs it ─────────────────────────────────────────────────────────────

    /// <summary>
    /// ONE PASS AT A TIME, ACROSS THREADS. A pass started on another thread while one is between its
    /// reads and its publish returns at once: it opens nothing and publishes nothing — the two would
    /// otherwise read the same files twice and race to publish them. (A pass re-entered on its OWN thread
    /// gets through the gate, a reentrant lock; the path check under the write lock is what stops a
    /// second copy then — <c>A_deferred_segment_published_by_another_pass_is_not_added_twice</c>.)
    /// </summary>
    [Fact]
    public async Task A_pass_started_on_another_thread_while_one_runs_does_nothing()
    {
        string dir  = Dir("gate");
        string busy = WriteSegment(dir, 16_000, _baseNano, count: 20);

        var reads = new Reads();
        reads.Hold(busy);
        using var e = Open(dir, reads);
        e.LoadColdSegments();
        reads.ReleaseAll();
        reads.ResetCount();

        int second = -1, opensBySecond = -1;
        e._beforeDeferredPublishForTest = () =>
        {
            e._beforeDeferredPublishForTest = null;
            int before = reads.Opens;
            second        = Task.Run(e.RetryDeferredColdSegmentsForTest).GetAwaiter().GetResult();
            opensBySecond = reads.Opens - before;
        };

        Assert.Equal(1, e.RetryDeferredColdSegmentsForTest());
        Assert.Equal(0, second);
        Assert.Equal(0, opensBySecond);
        Assert.Equal(1, reads.Opens);
        Assert.Equal(1, e.ColdSegmentCountForTest);
        Assert.Equal(20, (await ListAsync(e, _baseNano - Second, _baseNano + Second)).Rows.Count);
    }

    /// <summary>
    /// NO PASS BEFORE THE LOAD HAS ENDED. The scan publishes what it read at its end; a pass in the
    /// middle of it — the worker's tick lands where it lands — would race that publish for nothing. Here
    /// one is asked for from inside the scan, after the scan has deferred a file that would now read: it
    /// does nothing, and the file waits for the first pass after the load.
    /// </summary>
    [Fact]
    public void A_pass_asked_for_while_the_cold_load_runs_does_nothing()
    {
        string dir   = Dir("during-load");
        var    files = WriteSegments(dir, 2);

        var reads = new Reads();
        reads.Hold(files[0]);
        using var e = Open(dir, reads);
        int during = -1;
        reads.OnOpen = (_, path) =>
        {
            if (path != files[1] || during >= 0) return;                 // the scan, past the deferred file
            reads.ReleaseAll();
            during = e.RetryDeferredColdSegmentsForTest();
        };

        e.LoadColdSegments();

        Assert.Equal(0, during);
        Assert.Equal(1, e.DeferredColdSegmentCountForTest);
        Assert.Equal(1, e.ColdSegmentCountForTest);
        reads.OnOpen = null;
        Assert.Equal(1, e.RetryDeferredColdSegmentsForTest());           // the first pass after the load
        Assert.Equal(2, e.ColdSegmentCountForTest);
    }

    /// <summary>
    /// THE WORKER'S PACING, as production runs it — which the worker tests here, on milliseconds, cannot
    /// see: the first tick twenty seconds after start; between ticks with work five seconds (a tenth of a
    /// second when eager); with none, five minutes. While a file waits for its retry, the sleep is until
    /// it is due, never shorter than ten seconds — even for a file already due, which a run of failures
    /// left — nor longer than five minutes.
    /// </summary>
    [Fact]
    public void The_index_worker_sleeps_until_the_next_retry_is_due_within_ten_seconds_and_five_minutes()
    {
        var p = TraceWorkerPacing.Default;
        Assert.Equal(TimeSpan.FromSeconds(20),       p.StartDelay);
        Assert.Equal(TimeSpan.FromSeconds(5),        p.IdlePause);
        Assert.Equal(TimeSpan.FromMilliseconds(100), p.EagerPause);
        Assert.Equal(TimeSpan.FromMinutes(5),        p.Quiet);
        Assert.Equal(TimeSpan.FromSeconds(10),       p.DeferredMin);
        Assert.Equal(TimeSpan.FromMinutes(5),        p.DeferredMax);

        Assert.Equal(TimeSpan.FromMinutes(5),  TraceIndexBackfillWorker.IdleFor(null, p));
        Assert.Equal(TimeSpan.FromSeconds(10), TraceIndexBackfillWorker.IdleFor(TimeSpan.Zero, p));
        Assert.Equal(TimeSpan.FromSeconds(10), TraceIndexBackfillWorker.IdleFor(TimeSpan.FromSeconds(3), p));
        Assert.Equal(TimeSpan.FromSeconds(42), TraceIndexBackfillWorker.IdleFor(TimeSpan.FromSeconds(42), p));
        Assert.Equal(TimeSpan.FromMinutes(5),  TraceIndexBackfillWorker.IdleFor(TimeSpan.FromMinutes(10), p));
    }

    /// <summary>
    /// A PASS ITS BUDGET STOPPED BRINGS THE WORKER BACK AFTER ITS PAUSE, not after its floor. Six files
    /// are due when the worker starts, every open takes three seconds by the engine's clock, so a pass
    /// reads two; the floor here is an hour, and the index is off, so no index work keeps the worker
    /// busy. All six join within the test — three passes a pause apart. Taken for an idle tick, the first
    /// stopped pass put the worker to sleep for the floor: an hour here, ten seconds a pass in
    /// production, with the store Degraded all the while.
    /// </summary>
    [Fact]
    public async Task The_index_worker_comes_back_after_its_pause_when_a_pass_stops_on_its_budget()
    {
        string dir   = Dir("worker-budget");
        var    files = WriteSegments(dir, 6);

        var clock = new Clock();
        var reads = new Reads();
        reads.Hold(files);
        using var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance, indexEnabled: false);
        e._readColdSegmentInfoForTest = reads.Read;
        e._clockMsForTest = () => clock.Now;
        e.LoadColdSegments();
        Assert.Equal(6, e.DeferredColdSegmentCountForTest);
        reads.ReleaseAll();
        reads.OnOpen = (_, _) => clock.Advance(3_000);
        clock.Advance(10_000);                                           // all six due before the worker starts

        var pacing = new TraceWorkerPacing(
            StartDelay:  TimeSpan.Zero,
            IdlePause:   TimeSpan.FromMilliseconds(10),
            EagerPause:  TimeSpan.FromMilliseconds(10),
            Quiet:       TimeSpan.FromHours(1),
            DeferredMin: TimeSpan.FromHours(1),
            DeferredMax: TimeSpan.FromHours(1));
        using var worker = new TraceIndexBackfillWorker(
            e, new TraceIndexOptions(TraceIndexBackfillMode.Off) { Pacing = pacing },
            NullLogger<TraceIndexBackfillWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await WaitUntil(() => e.DeferredColdSegmentCountForTest == 0, TimeSpan.FromSeconds(30)),
                $"the worker slept its floor after a pass its budget stopped ({e.DeferredColdSegmentCountForTest} left)");
            Assert.Equal(6, e.ColdSegmentCountForTest);
            Assert.Equal(QueryAvailability.Available, e.Availability);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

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
