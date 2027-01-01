using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;
using Microsoft.Extensions.Logging;
using EventId = Microsoft.Extensions.Logging.EventId;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// What the reads say of spans they could not have: that they are lost, or that they may be there the next
/// time; and that nothing else is missing for it. A caller takes silence for a whole answer.
/// </summary>
public sealed class TraceEngineFaultTests : IDisposable
{
    private const long Second = 1_000_000_000, Hour = 3600 * Second;
    private const int  Traces = 5, SpansATrace = 4, AFile = Traces * SpansATrace;

    private readonly string _dir = Directory.CreateTempSubdirectory("ameto-trace-faults-").FullName;
    private readonly ManualTimeProvider _clock = new();
    private readonly Lines _log = new();
    private readonly long  _noon;
    private TraceStorageEngine _engine;

    /// <summary>Two files, of eleven and of ten o'clock, and spans of twelve that are in none. An orderly stop writes these out too.</summary>
    public TraceEngineFaultTests()
    {
        _clock.Advance(TimeSpan.FromHours(13));
        _noon   = _clock.GetUtcNow().ToUnixTimeMilliseconds() * 1_000_000 - Hour;
        _engine = Start();
        Send(_noon - 2 * Hour);
        _engine.FlushHotTier();
        Send(_noon - Hour);
        _engine.FlushHotTier();
        Send(_noon);
    }

    public void Dispose()
    {
        _engine.Dispose();
        TestDataDirectory.Delete(_dir);
    }

    private sealed class Lines : ILogger<TraceStorageEngine>
    {
        public readonly List<(LogLevel Level, string Text)> Said = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? fault, Func<TState, Exception?, string> format)
        {
            lock (Said) Said.Add((level, format(state, fault)));
        }

        public string[] Of(LogLevel level)
        {
            lock (Said) return [.. Said.Where(l => l.Level == level).Select(static l => l.Text)];
        }
    }

    private TraceStorageEngine Start(Action<SpanSegmentStore>? before = null, bool load = true)
    {
        _engine?.Dispose();
        lock (_log.Said) _log.Said.Clear();
        _engine = new TraceStorageEngine(_dir, _log, null, null, null, _clock);
        _engine.StoreForTest.PageSize = new PageSize(AFile / 2, 1 << 20);
        _engine.StoreForTest.Soon     = TimeSpan.Zero;
        before?.Invoke(_engine.StoreForTest);
        if (load) _engine.LoadColdSegments();
        return _engine;
    }

    /// <summary>Five traces, one a second, of four spans each.</summary>
    private void Send(long at)
    {
        for (int t = 0; t < Traces; t++)
            for (int s = 0; s < SpansATrace; s++)
                Assert.True(_engine.WriteSpan(new SpanIngestItem
                {
                    TraceId = Trace(at, t), SpanId = new SpanId((ulong)(at / Hour * 1000 + t * 10 + s + 1)), ParentSpanId = s == 0 ? default : new SpanId((ulong)(at / Hour * 1000 + t * 10 + 1)),
                    StartTimeUnixNano = at + t * Second + s * 1000, DurationNanos = 5_000_000, Name = "GET", ServiceName = "shop", AttributesBytes = [],
                }));
    }

    private static TraceId Trace(long at, int trace) => new((ulong)(at / Hour), (ulong)trace + 1);

    private SpanSegment FileOf(long at) => Assert.Single(_engine.ColdSegmentsForTest, f => f.Facts.Starts.From == at);
    private SpanSegment Ten    => FileOf(_noon - 2 * Hour);
    private SpanSegment Eleven => FileOf(_noon - Hour);

    private long End => _noon + 2 * Hour;

    private static DateTimeOffset At(long nano) => DateTimeOffset.UnixEpoch.AddTicks(nano / 100);

    // ── What the reads say ────────────────────────────────────────────────

    /// <summary>
    /// Every way to read a window, and one trace of it: how many spans came, and the read's word, if it has
    /// any, of what did not. The figures of a window know one word for both kinds.
    /// </summary>
    private string[] Answers(long from, long to, TraceId trace, string? only = null) =>
        [.. new[] { "scan", "list", "statistics", "one", "many" }.Where(kind => only is null || kind == only).Select(kind => kind switch
        {
            "scan"       => Scan(from, to),
            "list"       => Counted(from, to, List(from, to)),
            "statistics" => Statistics(from, to),
            "one"        => One(trace),
            _            => Many(trace),
        })];

    private string Scan(long from, long to)
    {
        var floor = new SpanScanFloor();
        int spans = _engine.ScanSpansAsync(new SpanScan { FromNano = from, ToNano = to, Predicate = TruePredicate.Instance, Limit = 1000 }, floor).ToBlockingEnumerable().Count();
        return Said("scan", spans, floor.RetryAboveNano is not null, floor.UnreadableAboveNano is not null);
    }

    private string List(long from, long to)
    {
        var page = _engine.GetTraceListAsync(At(from), At(to), null, null, null, null, null, 1000).Result;
        return Said("list", page.Rows.Sum(static r => (int)r.SpanCount), page.Capped, page.Unreadable);
    }

    /// <summary>How many rows the list has, and the same word of what it lacks.</summary>
    private TraceCount Count(long from, long to) => _engine.CountTracesAsync(default, At(from), At(to)).Result;

    /// <summary>
    /// What the list said, and the count says no other. Only that there may be more while the files are searched for: who asks
    /// for a list asks for the availability too.
    /// </summary>
    private string Counted(long from, long to, string list)
    {
        var page = _engine.GetTraceListAsync(At(from), At(to), null, null, null, null, null, 1000).Result;
        Assert.Equal(new TraceCount(page.Rows.Count, Stopped: false, page.Capped || _engine.Availability == QueryAvailability.Loading, page.Unreadable), Count(from, to));
        return list;
    }

    private string Statistics(long from, long to)
    {
        var read = _engine.GetWindowStatsAsync(At(from), At(to)).Result;
        return Said("statistics", read.Services.Sum(static s => (int)s.SpanCount), false, read.Unreadable);
    }

    private string One(TraceId trace)
    {
        var report = new TraceReadReport();
        int spans  = _engine.GetTraceAsync(trace, report, 1000).ToBlockingEnumerable().Count();
        return Said("one", spans, report.Gaps.HasFlag(TraceReadGaps.Retry), report.Gaps.HasFlag(TraceReadGaps.Unreadable));
    }

    private string Many(TraceId trace)
    {
        var report = new TraceReadReport();
        int spans  = _engine.ReadTracesAsync(new TraceRead { TraceIds = [trace], FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = TruePredicate.Instance }, report).ToBlockingEnumerable().Count();
        return Said("many", spans, report.GapsOf(trace).HasFlag(TraceReadGaps.Retry), report.GapsOf(trace).HasFlag(TraceReadGaps.Unreadable));
    }

    /// <summary>One of <see cref="Answers"/>, by its name: over all of time, or of a trace of ten.</summary>
    private string Answer(string kind) => Answers(0, End, Trace(_noon - 2 * Hour, 1), kind).Single();

    private static string Said(string read, int spans, bool again, bool lost) => $"{read} {spans}{(again ? ", ask again" : "")}{(lost ? ", lost" : "")}";

    private void AssertWhole(int spans = 3 * AFile)
    {
        Assert.Equal([$"scan {spans}", $"list {spans}", $"statistics {spans}", "one 4", "many 4"], Answers(0, End, Trace(_noon - 2 * Hour, 1)));
        Assert.Equal((QueryAvailability.Available, 0, null), (_engine.Availability, _engine.UnreadableFileCountForTest, _engine.NextRetryIn));
    }

    // ── A start ───────────────────────────────────────────────────────

    [Fact]
    public void Nothing_is_missing_and_nothing_is_said() => AssertWhole();

    [Fact]
    public void While_the_files_are_searched_for_the_store_says_so()
    {
        Start(load: false);
        Send(_noon + Hour);
        Assert.Equal(QueryAvailability.Loading, _engine.Availability);
        // Who asks for a window asks for the availability too.
        Assert.Equal(["scan 20", "list 20", "statistics 20, lost", "one 0, ask again", "many 0"], Answers(0, End, Trace(_noon, 1)));
        Assert.Equal("one 4, ask again", One(Trace(_noon + Hour, 1)));

        using ManualResetEventSlim listing = new(), listed = new();
        _engine.StoreForTest.ListFiles = path =>
        {
            listing.Set();
            Assert.True(listed.Wait(TimeSpan.FromSeconds(30)));
            return Directory.GetFiles(path, "*.trc");
        };
        var load = Task.Run(() => _engine.LoadColdSegments());
        Assert.True(listing.Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal(QueryAvailability.Loading, _engine.Availability);
        listed.Set();
        load.Wait();
        AssertWhole(4 * AFile);
    }

    [Fact]
    public void A_directory_that_cannot_be_listed_is_missing_from_every_window_until_it_can()
    {
        Start(static store => store.ListFiles = static _ => throw new UnauthorizedAccessException("not now"));
        Send(_noon + Hour);
        Assert.Equal(QueryAvailability.Degraded, _engine.Availability);
        Assert.Equal(["scan 20, lost", "list 20, lost", "statistics 20, lost", "one 0, lost", "many 0"], Answers(0, End, Trace(_noon, 1)));
        Assert.Equal(["scan 20, lost", "list 20, lost", "statistics 20, lost", "one 4, lost", "many 4, lost"], Answers(_noon + Hour, End, Trace(_noon + Hour, 1)));
        Assert.Single(_log.Of(LogLevel.Error));

        _engine.StoreForTest.ListFiles = static path => Directory.GetFiles(path, "*.trc");
        _clock.Advance(_engine.NextRetryIn!.Value);
        _engine.RetryColdSegments();
        AssertWhole(4 * AFile);
        Assert.Single(_log.Of(LogLevel.Error));
    }

    /// <summary>A file that is there and cannot be read is missing from the windows and the traces of its time, and from no others.</summary>
    [Theory]
    [InlineData("in use",  QueryAvailability.Degraded,  true)]
    [InlineData("gone",    QueryAvailability.Available, true)]
    [InlineData("damaged", QueryAvailability.Available, true)]
    [InlineData("newer",   QueryAvailability.Available, false)]
    public void A_file_that_does_not_open_is_missing_from_its_own_time(string what, QueryAvailability availability, bool isTriedAgain)
    {
        string path = Ten.FilePath, aside = path + ".aside";
        long   from = Ten.Facts.Starts.From, to = Ten.Facts.Starts.To;
        bool   opens = false;
        Start(store =>
        {
            store.OpenFile = asked => asked != path || opens ? SpanSegment.Open(asked) : throw (what switch
            {
                "in use"  => new IOException("in use"),
                "gone"    => new FileNotFoundException("gone"),
                "damaged" => new InvalidDataException("damaged"),
                _         => new OtherSpanFormatException(path, SegmentFormat.Version + 1),
            });
            if (what != "gone") return;
            // It went between the list of files and the opening of it.
            store.ListFiles = directory =>
            {
                string[] files = Directory.GetFiles(directory, "*.trc");
                File.Move(path, aside);
                return files;
            };
        });

        Assert.Equal((availability, 1, isTriedAgain), (_engine.Availability, _engine.UnreadableFileCountForTest, _engine.NextRetryIn is not null));
        Assert.Equal(["scan 40, lost", "list 40, lost", "statistics 40, lost", "one 0, lost", "many 0"], Answers(0, End, Trace(_noon - 2 * Hour, 1)));
        Assert.Equal(["scan 40", "list 40", "statistics 40", "one 4", "many 4"], Answers(to + Second, End, Trace(_noon - Hour, 1)));
        Assert.Equal(["scan 0", "list 0", "statistics 0"], Answers(from - Hour, from - Second, default)[..3]);

        // The height of what is missing is where it ends.
        var floor = new SpanScanFloor();
        Assert.Equal(40, _engine.ScanSpansAsync(new SpanScan { FromNano = 0, ToNano = End, Predicate = TruePredicate.Instance, Limit = 1000 }, floor).ToBlockingEnumerable().Count());
        Assert.Equal((to, null, long.MinValue), (floor.UnreadableAboveNano, floor.RetryAboveNano, floor.StopFloorNano));

        opens = true;
        if (what == "gone") File.Move(aside, path);
        _clock.Advance(TimeSpan.FromHours(1));
        _engine.RetryColdSegments();
        if (isTriedAgain) AssertWhole();
        else Assert.Equal(1, _engine.UnreadableFileCountForTest);
    }

    /// <summary>
    /// A trace that starts in the window goes on after it, through the time of a file that is not there. Its row may lack what
    /// was in that, and both the list and the number of its rows say so; a window of other traces is whole.
    /// </summary>
    [Fact]
    public void A_trace_that_goes_on_through_a_lost_time_is_said_to_lack_something()
    {
        long ten = _noon - 2 * Hour;
        void GoOn(long at, ulong span) => Assert.True(_engine.WriteSpan(new SpanIngestItem
        {
            TraceId = Trace(ten, 1), SpanId = new SpanId(span), ParentSpanId = new SpanId((ulong)(ten / Hour * 1000 + 11)), StartTimeUnixNano = at, DurationNanos = 1,
            Name = "later", ServiceName = "shop", AttributesBytes = [],
        }));
        GoOn(_noon - Hour / 2, 77);
        _engine.FlushHotTier();
        string path = FileOf(_noon - Hour / 2).FilePath;
        GoOn(_noon + Hour, 78);                                        // the last file knows where the trace has been
        _engine.FlushHotTier();
        Assert.Equal("list 22", Counted(ten - Second, ten + Hour / 2, List(ten - Second, ten + Hour / 2)));

        Start(store => store.OpenFile = asked => asked != path ? SpanSegment.Open(asked) : throw new IOException("in use"));
        string inPart = List(ten - Second, ten + Hour / 2), whole = List(ten + 2 * Second, ten + Hour / 2);
        Assert.Equal(("list 22, lost", "list 12"), (Counted(ten - Second, ten + Hour / 2, inPart), Counted(ten + 2 * Second, ten + Hour / 2, whole)));
    }

    /// <summary>
    /// A file comes back just as a window is read that it was missing from. The read may have it or not; it asked what is
    /// missing before it looked at the files, so it never lacks one and says nothing.
    /// </summary>
    [Fact]
    public void A_file_that_comes_back_under_a_read_is_never_missing_unsaid()
    {
        string path = Ten.FilePath;
        foreach (string kind in new[] { "scan", "list", "statistics", "one", "many" })
        {
            bool opens = false;
            Start(store => store.OpenFile = asked => asked != path || opens ? SpanSegment.Open(asked) : throw new IOException("in use"));
            opens = true;
            _clock.Advance(TimeSpan.FromHours(1));

            string said = "";
            var reader  = new Thread(() => said = Answer(kind)) { IsBackground = true };
            var gate = _engine.LockForTest;
            gate.EnterWriteLock();                                     // it waits here for its view of the store
            try
            {
                reader.Start();
                Assert.True(SpinWait.SpinUntil(() => gate.WaitingReadCount > 0, TimeSpan.FromSeconds(30)));
                _engine.RetryColdSegments();
                Assert.Equal(3, _engine.ColdSegmentCountForTest);
            }
            finally { gate.ExitWriteLock(); }
            Assert.True(reader.Join(TimeSpan.FromSeconds(30)));
            Assert.Equal(kind is "one" or "many" ? $"{kind} 4, lost" : $"{kind} 60, lost", said);
            AssertWhole();
        }
    }

    // ── Under a running store ────────────────────────────────────────────

    /// <summary>Changes a byte of a file under the store that has it open.</summary>
    private static void Damage(SpanSegment file, long at)
    {
        using var stream = new FileStream(file.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        stream.Position = at;
        int was = stream.ReadByte();
        stream.Position--;
        stream.WriteByte((byte)(was ^ 0x55));
    }

    /// <summary>Damage costs the spans of its page, those who need them hear of it, and the store goes on.</summary>
    [Fact]
    public void A_damaged_page_costs_its_own_spans_only()
    {
        // The file has two pages, of three traces and of two.
        var file = Ten;
        Assert.Equal([12, 8], file.Pages.Select(static p => p.Rows));
        long from = file.Facts.Starts.From, to = file.Facts.Starts.To;
        Damage(file, file.Pages[0].Offset + 9);

        for (int time = 0; time < 2; time++)
        {
            Assert.Equal(QueryAvailability.Available, _engine.Availability);
            // What is known of the file as a whole is sound, and is all that figures of a window around it need.
            Assert.Equal(["scan 48, lost", "list 48, lost", "statistics 60", "one 0, lost", "many 0, lost"], Answers(from - Hour, End, Trace(_noon - 2 * Hour, 1)));
            Assert.Equal(["scan 48, lost", "list 48, lost", "statistics 48, lost", "one 4", "many 4"], Answers(from + Second, End, Trace(_noon - 2 * Hour, 3)));
            Assert.Equal(["scan 48", "list 48", "statistics 48", "one 4", "many 4"], Answers(from + 3 * Second, End, Trace(_noon - 2 * Hour, 4)));
        }
        Assert.Contains(file.Name, Assert.Single(_log.Of(LogLevel.Error)));

        // It is left out of merges, so that what is sound of it stays.
        Assert.Equal(0, _engine.CompactSmallSegments());
        Assert.Equal(2, _engine.ColdSegmentCountForTest);
    }

    private static void FailOnce(SpanSegment file, long offset, Action read)
    {
        bool failed = false;
        file.ReadingForTest = asked =>
        {
            if (asked != offset || failed) return;
            failed = true;
            throw new IOException("a device that is not ready");
        };
        read();
        Assert.True(failed);
        file.ReadingForTest = null;
    }

    /// <summary>A span of noon, of the trace 1 of eleven.</summary>
    private void GoOn() => Assert.True(_engine.WriteSpan(new SpanIngestItem
    {
        TraceId = Trace(_noon - Hour, 1), SpanId = new SpanId(77), ParentSpanId = default, StartTimeUnixNano = _noon + Second / 2, DurationNanos = 1, Name = "late", ServiceName = "shop", AttributesBytes = [],
    }));

    /// <summary>
    /// What a trace that goes on has in the files could not be looked for just now. What is in memory of it is a row by
    /// itself then, and so are its older spans: put together here, since they are on one page of the list. That they may not be is
    /// said, and the next time it is one row wherever they are.
    /// </summary>
    /// <param name="isCounted">
    /// The two rows are one trace. With the older one out of the window the other is there by mistake, and that is said of the
    /// number too.
    /// </param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_older_part_of_a_trace_that_cannot_be_read_just_now_is_missing_once_and_said(bool isCounted)
    {
        var file = Eleven;
        GoOn();
        foreach (long offset in new[] { file.PlaceOf(SegmentPart.DirectoryBlocks).Offset, file.Pages[0].Offset })
        {
            FailOnce(file, offset, () => Assert.Equal(isCounted ? "15, lost" : "list 61, lost", isCounted ? Number(0)     : List(0, End)));
            FailOnce(file, offset, () => Assert.Equal(isCounted ? "6, lost"  : "list 21, lost", isCounted ? Number(_noon) : List(_noon, End)));
        }
        AssertWhole(3 * AFile + 1);
        Assert.Equal("list 20", List(_noon, End));                     // it began an hour before
        Assert.Equal("5", Number(_noon));

        string Number(long from)
        {
            var count = Count(from, End);
            Assert.False(count.Stopped || count.AskAgain);
            return $"{count.Traces}{(count.Unreadable ? ", lost" : "")}";
        }
    }

    /// <summary>
    /// The directory of a file says which traces have spans in it. With that damaged nobody can know any more which of
    /// them go on in others, and rows of a trace in part, or two of one, are in the list for good. EVERY list of that
    /// time says so, not only the one that met it; and it is all the same after the flush.
    /// </summary>
    [Fact]
    public void A_damaged_directory_is_said_by_every_list_of_its_time()
    {
        var file = Eleven;
        Damage(file, file.PlaceOf(SegmentPart.DirectoryBlocks).Offset + 9);
        Assert.Equal("list 60, lost", List(0, End));                   // whether a trace of noon goes on from there it cannot tell either
        GoOn();
        for (int time = 0; time < 3; time++) Assert.Equal("list 61, lost", List(0, End));       // both parts are rows, and are put together
        _engine.FlushHotTier();
        for (int time = 0; time < 2; time++) Assert.Equal("list 61, lost", List(0, End));
        Assert.Equal("list 20", List(0, _noon - 2 * Hour + 10 * Second));
        Assert.Equal("list 21", List(_noon - Second, End));
        Assert.Contains(file.Name, Assert.Single(_log.Of(LogLevel.Error)));
    }

    /// <summary>What cannot be read just now is to be asked for again, from its own height down; the next time it is there.</summary>
    [Fact]
    public void A_read_that_fails_once_says_ask_again_and_goes_on_below()
    {
        var file = Eleven;
        long page = file.Pages[1].Offset;                              // of the traces 3 and 4
        FailOnce(file, page, () => Assert.Equal("scan 52, ask again", Scan(0, End)));
        FailOnce(file, page, () => Assert.Equal("one 0, ask again",  One(Trace(_noon - Hour, 4))));
        FailOnce(file, page, () => Assert.Equal("many 0, ask again", Many(Trace(_noon - Hour, 4))));
        FailOnce(file, file.PlaceOf(SegmentPart.Figures).Offset, () => Assert.Equal("statistics 40, lost", Statistics(0, End)));

        var floor = new SpanScanFloor();
        FailOnce(file, page, () => _ = _engine.ScanSpansAsync(new SpanScan { FromNano = 0, ToNano = End, Predicate = TruePredicate.Instance, Limit = 1000 }, floor).ToBlockingEnumerable().Count());
        Assert.Equal((file.Facts.Starts.To, SpanScanStop.None), (floor.RetryAboveNano!.Value, floor.StopCause));

        // A pager comes back to what the list could not read: what the page vouches for ends right above it.
        TraceListPage list = default;
        FailOnce(file, page, () => list = _engine.GetTraceListAsync(At(0), At(End), null, null, null, null, null, 1000).Result);
        Assert.Equal((true, false), (list.Capped, list.Unreadable));
        Assert.Equal((_noon - Hour + 4 * Second + 1, long.MinValue), (list.ScanFloorNano, list.StopFloorNano));   // above the row of trace 4, and the end
        Assert.Equal(52, list.Rows.Sum(static r => (int)r.SpanCount));

        // How many there are is not known then: these, and there may be more.
        FailOnce(file, page, () => Assert.Equal(new TraceCount(13, AskAgain: true), Count(0, End)));
        Assert.Equal(new TraceCount(15), Count(0, End));

        AssertWhole();
        Assert.Empty(_log.Of(LogLevel.Error));
        Assert.Single(_log.Of(LogLevel.Warning));
    }

    /// <summary>A read has the store as it was when it looked, whatever is done to it before the read's end: files go, are written and merged.</summary>
    [Theory]
    [InlineData("scan", 60, 40)]
    [InlineData("list", 60, 40)]
    [InlineData("statistics", 60, 40)]
    [InlineData("many", 4, 0)]
    public void What_is_done_under_a_read_costs_it_nothing(string kind, int spans, int left)
    {
        int merges = 0;
        _engine._aggregatePassForTest       = _ => Upheaval();
        _engine._searchSnapshotTakenForTest = _ => Upheaval();
        Assert.Equal($"{kind} {spans}", Answer(kind));
        Assert.Equal(1, merges);
        Assert.Equal($"{kind} {left}", Answer(kind));
        Assert.Equal(1, _engine.ColdSegmentCountForTest);

        void Upheaval()
        {
            _engine._aggregatePassForTest       = null;
            _engine._searchSnapshotTakenForTest = null;
            Assert.Equal(1, _engine.PruneAsync(TimeSpan.FromMinutes(150)).Result);
            _engine.FlushHotTier();
            _clock.Advance(TimeSpan.FromDays(1));                      // the files of a day that is over
            merges = _engine.CompactSmallSegments();
        }
    }

    // ── Retention ──────────────────────────────────────────────────────

    [Fact]
    public async Task What_is_missing_is_forgotten_with_its_term()
    {
        string path = Ten.FilePath;
        long   to   = Ten.Facts.Starts.To;
        Start(store => store.OpenFile = asked => asked != path ? SpanSegment.Open(asked) : throw new InvalidDataException("damaged"));

        // Its last span is still inside the term.
        var now = _clock.GetUtcNow();
        Assert.Equal(0, await _engine.PruneAsync(now - At(to - Second)));
        Assert.Equal(1, _engine.UnreadableFileCountForTest);
        Assert.True(File.Exists(path));

        Assert.Equal(1, await _engine.PruneAsync(now - At(to + Second)));
        Assert.False(File.Exists(path));
        Assert.Equal(["scan 40", "list 40", "statistics 40", "one 0", "many 0"], Answers(0, End, Trace(_noon - 2 * Hour, 1)));
        Assert.Equal((QueryAvailability.Available, 0, null), (_engine.Availability, _engine.UnreadableFileCountForTest, _engine.NextRetryIn));
    }
}
