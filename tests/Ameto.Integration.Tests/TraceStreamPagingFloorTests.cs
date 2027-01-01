using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;

namespace Ameto.Integration.Tests;

/// <summary>What the two classes below share: a host of their own, root spans written into it, and what a stream gave.</summary>
/// <remarks>
/// A host of their own, because <c>FlushHotTier</c> takes the whole tier, and other tests expect their
/// spans in memory. Every test has a time of its own, far from the others'.
/// </remarks>
public abstract class TraceStreamOverFiles : IClassFixture<AmetoWebAppFactory>
{
    protected const long Ms  = 1_000_000L;
    protected const long Sec = 1_000_000_000L;

    /// <summary>An arbitrary Unix-nanos anchor, exactly on a millisecond boundary.</summary>
    protected const long Anchor = 1_700_000_000_000_000_000L;

    private protected readonly TraceStorageEngine Traces;
    private readonly HttpClient _client;
    private ulong _id;

    protected TraceStreamOverFiles(AmetoWebAppFactory factory)
    {
        _client = factory.CreateClient();
        Traces  = factory.Services.GetRequiredService<TraceStorageEngine>();
        _id     = (ulong)Random.Shared.NextInt64(1, long.MaxValue / 2);   // the tests of a class share the store
    }

    /// <summary>A trace of one span.</summary>
    private protected void Write(string service, long startNano, SpanStatusCode status = SpanStatusCode.Ok)
    {
        ulong id = ++_id;
        Traces.WriteSpan(new SpanIngestItem
        {
            TraceId           = new TraceId(0, id),
            SpanId            = new SpanId(id),
            ParentSpanId      = default,          // root: no parent
            StartTimeUnixNano = startNano,
            DurationNanos     = 2 * Ms,
            Name              = "GET /orders",
            ServiceName       = service,
            Kind              = SpanKind.Server,
            Status            = status,
        });
    }

    /// <summary>What is written goes into a file of its own, and what others have left in memory does not get into it.</summary>
    private protected SpanSegment WriteFile(Action write)
    {
        Traces.FlushHotTier();
        var before = Traces.ColdSegmentsForTest;
        write();
        Traces.FlushHotTier();
        return Assert.Single(Traces.ColdSegmentsForTest, f => !before.Contains(f));
    }

    protected static string Window(long fromNano, long toNano)
    {
        var from = DateTimeOffset.FromUnixTimeMilliseconds(fromNano / Ms);
        var to   = DateTimeOffset.FromUnixTimeMilliseconds(toNano   / Ms);
        return $"from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}";
    }

    /// <summary>The filter list's stream to its end, which it has one of.</summary>
    private protected Task<TestHelpers.SseCapture> List(string service, string window, int max = 5_000, bool errors = false) =>
        Capture($"/api/traces/stream?service={service}{(errors ? "&status=Error" : "")}&max={max}&{window}");

    private protected async Task<TestHelpers.SseCapture> Capture(string url)
    {
        var got = await TestHelpers.CaptureSseAsync(_client, url, timeout: TimeSpan.FromSeconds(60));
        Assert.Equal(HttpStatusCode.OK, got.Status);
        Assert.Equal(1, got.TerminalCount);
        Assert.DoesNotContain("failed while streaming", got.Error ?? "", StringComparison.OrdinalIgnoreCase);
        return got;
    }

    /// <summary>A stream, and the pages it was read in.</summary>
    /// <param name="time">What a page may take: null, as long as it has to, and not what the machine is quick enough for.</param>
    /// <param name="before">Called before a page has looked at anything, with the token that says its time is over.</param>
    private protected async Task<(TestHelpers.SseCapture Got, int Pages)> InPages(
        Func<Task<TestHelpers.SseCapture>> stream, TimeSpan? time = null, Action<CancellationToken>? before = null)
    {
        int pages   = 0;
        var restore = TraceQueryEndpointMapper.StreamPageTime;
        TraceQueryEndpointMapper.StreamPageTime = time ?? TimeSpan.FromMinutes(1);
        Traces._beforeTraceListScan  = _ => pages++;
        Traces._traceListSoonForTest = before;
        try { return (await stream(), pages); }
        finally
        {
            Traces._beforeTraceListScan  = null;
            Traces._traceListSoonForTest = null;
            TraceQueryEndpointMapper.StreamPageTime = restore;
        }
    }

    private protected static List<long> StartsOf(TestHelpers.SseCapture c)
        => c.Rows.Select(r => r.GetProperty("startTimeUnixNano").GetInt64()).ToList();

    /// <summary>
    /// The rows are those of the starts given, no other and none twice, each newer than the next or as
    /// new. NOT strictly newer: traces of two producers that count in milliseconds start at the same
    /// nanosecond all day, and either order of them is right.
    /// </summary>
    private protected static void AssertRows(IEnumerable<long> expected, TestHelpers.SseCapture c)
    {
        var ids = c.Rows.Select(r => r.GetProperty("traceId").GetString()!).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal(expected.OrderDescending(), StartsOf(c));
    }

    /// <summary>The ending that claims the window was read out.</summary>
    private protected static void AssertReadOut(TestHelpers.SseCapture c)
    {
        Assert.True(c.Terminal == "done", $"{c.Terminal}: {c.Error}");
        Assert.True(c.TerminalPayload!.Value.GetProperty("complete").GetBoolean());
        Assert.Equal("exhausted", c.TerminalPayload!.Value.GetProperty("reason").GetString());
        Assert.Null(TruncatedBy(c));
    }

    /// <summary>The ending of a stream that was given as many rows as it asked for, and what it says was missed above the last.</summary>
    private protected static void AssertFull(TestHelpers.SseCapture c, string? truncatedBy)
    {
        Assert.Equal("done", c.Terminal);
        Assert.False(c.TerminalPayload!.Value.GetProperty("complete").GetBoolean());
        Assert.Equal("max-rows", c.TerminalPayload!.Value.GetProperty("reason").GetString());
        Assert.Equal(truncatedBy, TruncatedBy(c));
    }

    private protected static void AssertTruncated(TestHelpers.SseCapture c)
    {
        Assert.Equal("query-error", c.Terminal);
        Assert.Contains("truncated", c.Error ?? "", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The <c>truncatedBy</c> field of a terminal <c>done</c>, or null when absent.</summary>
    private protected static string? TruncatedBy(TestHelpers.SseCapture c) =>
        c.TerminalPayload is { } p && p.TryGetProperty("truncatedBy", out var t) ? t.GetString() : null;
}

/// <summary>
/// What the filter list's stream owes its client whatever the files look like, over the live route:
/// every row that matches, once, the newest first — across its pages too, since the client appends what
/// comes and does not sort — and an ending that says <c>complete</c> of a window that was read out, and
/// of no other.
///
/// <para>Files lie over one another in time, so a page ends at a height and not at a file: at its last
/// row, or, once its time is up, at how far down it has looked. The next page starts there.</para>
/// </summary>
public sealed class TraceStreamPagingFloorTests(AmetoWebAppFactory factory) : TraceStreamOverFiles(factory)
{
    /// <summary>Rows a page of the stream has at most: TraceQueryEndpointMapper.FilterStreamPageSize.</summary>
    private const int Page = 500;

    [Fact]
    public async Task FilterStream_FilesThatLieOverOneAnother_ArePagedAsOneList()
    {
        const string Service = "floor-nested";
        long from = Anchor;

        // Half of the wide file's traces match, three pages of them. Two more files lie inside of it,
        // in time: one in a page of the list, one across the end of another. The newest is in no file yet.
        var starts = new List<long>();
        void Error(long at) { Write(Service, at, SpanStatusCode.Error); starts.Add(at); }
        WriteFile(() => { for (int k = 0; k < 3_000; k++) if (k % 2 == 0) Error(from + k * Ms); else Write(Service, from + k * Ms); });
        WriteFile(() => { for (int k = 0; k < 5; k++) Error(from + (2_500 + k) * Ms + Ms / 2); });
        WriteFile(() => { for (int k = 0; k < 5; k++) Error(from + (2_000 + k) * Ms + Ms / 2); });
        Error(from + 3_000 * Ms);

        var (got, pages) = await InPages(() => List(Service, Window(from - Sec, from + 4 * Sec), errors: true));
        AssertRows(starts, got);
        AssertReadOut(got);
        Assert.Equal(starts.Count / Page + 1, pages);
    }

    /// <summary>
    /// A span that comes late — a batch, a clock behind, a log replayed — is in memory, and of a time
    /// that files are of. Its row waits for those above it: it was the first row of the stream once, and
    /// what the files held above it was never read.
    /// </summary>
    [Fact]
    public async Task FilterStream_AMatchThatCameLate_StandsAmongThoseOfTheFiles()
    {
        const string Service = "floor-latehot";
        long now = Anchor + 100_000 * Sec;

        var starts = new List<long>();
        WriteFile(() => { for (int k = 0; k < 100; k++)   { long at = now - 1_800 * Sec + k * Ms; Write(Service, at, SpanStatusCode.Error); starts.Add(at); } });
        WriteFile(() => { for (int k = 0; k < 3_000; k++) Write(Service, now - 600 * Sec + k * Ms); });
        Write(Service, now - 3_600 * Sec, SpanStatusCode.Error);
        starts.Add(now - 3_600 * Sec);

        var got = await List(Service, Window(now - 7_200 * Sec, now + 10 * Sec), errors: true);
        AssertRows(starts, got);
        AssertReadOut(got);
    }

    [Fact]
    public async Task FilterStream_FilesThatReachPastTheEndOfTheWindow_AreCutThere()
    {
        const string Service = "floor-ceiling";
        long from = Anchor + 200_000 * Sec, to = from + 2_999 * Ms;

        // Both reach the end of the window, one goes on a millisecond after it; the last row lies on it.
        WriteFile(() => { for (int k = 0; k <= 3_000; k++) Write(Service, from + k * Ms); });
        WriteFile(() => { for (int k = 0; k < 5; k++) Write(Service, to - k * Ms); });

        var expected = Enumerable.Range(0, 3_000).Select(k => from + k * Ms).Concat(Enumerable.Range(0, 5).Select(k => to - k * Ms)).OrderDescending();
        var got = await List(Service, Window(from - Sec, to), max: 1_000);
        AssertRows(expected.Take(1_000), got);
        AssertFull(got, truncatedBy: null);
    }

    /// <summary>
    /// The cursor is a nanosecond and a page is asked for by the millisecond, so the one is rounded up to
    /// the other, and a page meets rows again that the one before it gave. They are not given twice.
    /// </summary>
    [Fact]
    public async Task FilterStream_RowsCloserThanAMillisecond_AreGivenOnceAndInOrder()
    {
        const string Service = "floor-halfms";
        long from = Anchor + 650_000 * Sec;

        // Five to a millisecond, every other one in the other file: page after page ends inside of one.
        var starts = Enumerable.Range(0, 1_700).Select(k => from + k * (Ms / 5)).ToList();
        foreach (int half in new[] { 0, 1 })
            WriteFile(() => { for (int k = half; k < starts.Count; k += 2) Write(Service, starts[k]); });

        var (got, pages) = await InPages(() => List(Service, Window(from - Sec, from + Sec)));
        AssertRows(starts, got);
        AssertReadOut(got);
        Assert.Equal(4, pages);
    }

    /// <summary>
    /// A row that comes into the stream's store between two of its pages, and is of the millisecond that
    /// both are asked for. It is newer than the last row given, so it is not given; and is said.
    /// </summary>
    [Fact]
    public async Task FilterStream_ARowThatComesAboveTheLastOneGiven_IsLeftOutAndSaid()
    {
        const string Service = "floor-late";
        const int    Count   = 700;
        long from = Anchor + 700_000 * Sec;

        var starts = Enumerable.Range(0, Count).Select(k => from + k * Ms + Ms / 2).ToList();
        WriteFile(() => { foreach (long at in starts) Write(Service, at); });

        int pages = 0;
        Traces._beforeTraceListScan = _ => { if (++pages == 2) Write(Service, starts[Count - Page] + Ms / 4); };
        TestHelpers.SseCapture got;
        try     { got = await List(Service, Window(from - Sec, from + 2 * Sec)); }
        finally { Traces._beforeTraceListScan = null; }

        AssertRows(starts, got);
        AssertTruncated(got);
    }

    /// <summary>
    /// Ties are no corner case: a producer that counts in milliseconds puts two traces on one nanosecond
    /// all day. Here a page ends between the two of a pair, and the next one starts at the time of both.
    /// </summary>
    [Fact]
    public async Task FilterStream_TracesOfOneNanosecond_AllComeWhereverAPageEnds()
    {
        const string Service = "seg-tied-starts";
        const int    Pairs   = 300;
        long from = Anchor + 750_000 * Sec;

        var starts = Enumerable.Range(0, Pairs).SelectMany(k => new[] { from + k * Ms, from + k * Ms }).ToList();
        starts.Add(from + (Pairs - 1) * Ms);          // the newest three: from there on a page ends inside a pair
        WriteFile(() => { foreach (long at in starts) Write(Service, at); });

        var got = await List(Service, Window(from - Sec, from + Sec));
        AssertRows(starts, got);
        AssertReadOut(got);
    }

    /// <summary>
    /// The first instant of the window is of the window. A page that ends there has not given all of its
    /// rows for that, and one more page is asked for: of three traces that start there one fits here, and
    /// the others were left out without a word once.
    /// </summary>
    [Fact]
    public async Task FilterStream_RowsAtTheVeryStartOfTheWindow_AllCome()
    {
        const string Service = "floor-first";
        long from = Anchor + 850_000 * Sec;

        var starts = Enumerable.Range(1, Page - 1).Select(k => from + k * Ms).Concat([from, from, from]).ToList();
        WriteFile(() => { foreach (long at in starts) Write(Service, at); });

        var (got, pages) = await InPages(() => List(Service, Window(from, from + Sec)));
        AssertRows(starts, got);
        AssertReadOut(got);
        Assert.Equal(2, pages);
    }

    /// <summary>More of them than a page has cannot be told apart by a cursor made of time, there as anywhere else; and it is said.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task FilterStream_MoreRowsOfOneInstantThanAPageHas_AreCutAndSaid(int above)
    {
        string service = "floor-one-instant" + above;
        long from = Anchor + (860_000 + above) * Sec, at = from + above * Ms;
        WriteFile(() => { for (int k = 0; k < Page + 100; k++) Write(service, at); });

        var got = await List(service, Window(from, from + Sec));
        AssertRows(Enumerable.Repeat(at, Page), got);
        AssertTruncated(got);
        Assert.Contains("timestamp", got.Error);
    }

    /// <summary>
    /// A page whose time is up gives what it has, and the next goes on from the height it came down to,
    /// however little that was: no time at all is the least there is. The list is the same one.
    /// </summary>
    [Fact]
    public async Task FilterStream_PagesCutShortByTheirTime_GiveTheSameList()
    {
        const string Service = "floor-soon";
        long from = Anchor + 800_000 * Sec;

        // Files one after another and over one another, with ends that are less than a millisecond apart;
        // a match in each, and one in memory. Most of what is there does not match.
        var starts = new List<long>();
        void Error(long at) { Write(Service, at, SpanStatusCode.Error); starts.Add(at); }
        for (int f = 0; f < 8; f++)
            WriteFile(() =>
            {
                long at = from + f / 2 * 100 * Ms + f % 2 * (Ms / 10);
                for (int k = 0; k < 100; k++) Write(Service, at + k * Ms);
                Error(at + 50 * Ms + Ms / 3);
            });
        Error(from + 250 * Ms);

        string window = Window(from - Sec, from + Sec);
        var (whole, one) = await InPages(() => List(Service, window, errors: true));
        AssertRows(starts, whole);
        AssertReadOut(whole);
        Assert.Equal(1, one);

        var (cut, many) = await InPages(() => List(Service, window, errors: true), TimeSpan.Zero);
        Assert.Equal(whole.Rows.Select(static r => r.GetRawText()), cut.Rows.Select(static r => r.GetRawText()));
        AssertReadOut(cut);
        Assert.InRange(many, 5, 30);
    }

    /// <summary>
    /// What a page does before it looks for its first row is the same for each, and may take all of its time where many traces lie in many files. It
    /// would go down the window by the least step there is then, each time anew: so a page after one without a row has twice as long.
    /// </summary>
    [Fact]
    public async Task FilterStream_PagesThatFindNothing_AreGivenMoreAndMoreTime()
    {
        const string Service = "floor-longer";
        const int    Files   = 40;
        long from = Anchor + 870_000 * Sec;
        for (int f = 0; f < Files; f++)
            WriteFile(() => { for (int k = 0; k < 10; k++) Write(Service, from + (f * 20 + k) * Ms); });

        string url = $"/api/traces/stream?service={Service}&name=nothing-is-called-so&{Window(from - Sec, from + Sec)}";
        // The first eight look only once their time is over, however late they are told; those after them have all of theirs.
        const int Late = 8;
        var waited = new List<TimeSpan>();
        var (got, pages) = await InPages(() => Capture(url), TimeSpan.FromMilliseconds(5), soon =>
        {
            if (waited.Count == Late) return;
            long since = System.Diagnostics.Stopwatch.GetTimestamp();
            Assert.True(soon.WaitHandle.WaitOne(TimeSpan.FromSeconds(30)), "the page was never told that its time is over");
            waited.Add(System.Diagnostics.Stopwatch.GetElapsedTime(since));
        });
        AssertRows([], got);
        AssertReadOut(got);
        Assert.InRange(pages, Late + 1, Files / 2);
        // 5 ms, and twice as long seven times: 640. Less is waited here where the machine paused on the way to a page's look, so a part is asked for, of any.
        Assert.True(waited.Max() > TimeSpan.FromMilliseconds(160), $"no page had more than {waited.Max().TotalMilliseconds:N0} ms");
    }

    /// <summary>
    /// Down to where a page ended for want of time everything is settled, however far that is below its last row: the next one
    /// goes on from there, and does not go through the same files again.
    /// </summary>
    [Fact]
    public async Task FilterStream_APageGoesOnFromWhereTheOneBeforeItEnded()
    {
        const string Service = "floor-goes-on";
        const int    Files   = 3;
        long from   = Anchor + 880_000 * Sec;
        var  starts = new List<long>();
        for (int f = 0; f < Files; f++)
            WriteFile(() =>
            {
                foreach (long at in (long[])[from + f * 500 * Ms, from + f * 500 * Ms + Ms / 2])
                {
                    starts.Add(at);
                    Write(Service, at);
                }
            });

        // Each page has no time but for the way it has to come: down to the newest file, then of each of them and down to the next.
        var (got, pages) = await InPages(() => List(Service, Window(from - Sec, from + 2 * Sec)), TimeSpan.Zero);
        AssertRows(starts, got);
        AssertReadOut(got);
        Assert.Equal(1 + Files, pages);
    }

    [Fact]
    public void TheTimeOfAPage_GrowsWhileNothingIsFound_AndGoesBackWhenRowsCome()
    {
        var least = TraceQueryEndpointMapper.StreamPageTime;
        var time  = least;
        for (int i = 0; i < 100; i++)
        {
            var next = TraceQueryEndpointMapper.PageTimeAfter(time, hadRows: false);
            Assert.Equal(time < TraceQueryEndpointMapper.StreamDeadline ? time * 2 : time, next);
            time = next;
        }
        Assert.InRange(time, TraceQueryEndpointMapper.StreamDeadline, TraceQueryEndpointMapper.StreamDeadline * 2);
        for (int i = 0; i < 100; i++)
        {
            var next = TraceQueryEndpointMapper.PageTimeAfter(time, hadRows: true);
            Assert.Equal(time > least * 2 ? time / 2 : least, next);
            time = next;
        }
        Assert.Equal(least, time);
    }
}

/// <summary>
/// Files the list cannot read, or not all of. The rows of all others come, and the ending says that the
/// list is not whole: by whichever road it was read, whether the rows asked for were reached first, and
/// on every request, not only on the one that met the fault.
/// </summary>
public sealed class TraceStreamSegmentFailureTests(AmetoWebAppFactory factory) : TraceStreamOverFiles(factory)
{
    private const int Count = 50;

    /// <summary>Fifty traces of the service in a file of their own, a millisecond apart. Their starts, and the file.</summary>
    private (List<long> Starts, SpanSegment File) FileOf(string service, long from)
    {
        var starts = Enumerable.Range(0, Count).Select(k => from + k * Ms).ToList();
        return (starts, WriteFile(() => { foreach (long at in starts) Write(service, at); }));
    }


    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FilterStream_ADamagedFile_CostsItsOwnTracesAloneAndIsSaidEveryTime(bool newest)
    {
        string service = newest ? "seg-damaged-newest" : "seg-damaged-oldest";
        long   from    = Anchor + (newest ? 300_000 : 310_000) * Sec;

        var older = FileOf(service, from);
        var newer = FileOf(service, from + 200 * Ms);
        SpanFiles.Damage(newest ? newer.File : older.File);

        for (int asked = 0; asked < 2; asked++)
        {
            var got = await List(service, Window(from - Sec, from + Sec));
            AssertRows(newest ? older.Starts : newer.Starts, got);
            Assert.Equal("query-error", got.Terminal);
            // It will not come back with a narrower window, and the reader is not told to try one.
            Assert.Equal(TraceQueryEndpointMapper.UnreadableSegmentSentence, got.Error);
        }

        // The rows asked for come first: that is what ends the stream, and it says the same all the same.
        AssertFull(await List(service, Window(from - Sec, from + Sec), max: 10), "unreadable-segment");
    }

    [Fact]
    public async Task QlStream_ADamagedFile_CostsItsOwnTracesAloneAndIsSaidEveryTime()
    {
        const string Service = "seg-damaged-ql";
        long from = Anchor + 380_000 * Sec;

        var older = FileOf(Service, from);
        var newer = FileOf(Service, from + 200 * Ms);
        SpanFiles.Damage(older.File);

        string url = $"/api/traces/query/stream?ql={Uri.EscapeDataString($"{{ service = \"{Service}\" }}")}&max=1000&{Window(from - Sec, from + Sec)}";
        for (int asked = 0; asked < 2; asked++)
        {
            var got = await Capture(url);
            AssertRows(newer.Starts, got);
            Assert.Equal("query-error", got.Terminal);
            Assert.Equal(TraceQueryEndpointMapper.UnreadableSegmentSentence, got.Error);
        }
    }

    /// <summary>What is lost is of a time, and a window of another time is read out as ever.</summary>
    [Fact]
    public async Task FilterStream_AWindowThatADamagedFileIsNotOf_IsReadOut()
    {
        const string Service = "seg-damaged-elsewhere";
        long from = Anchor + 440_000 * Sec;

        var whole   = FileOf(Service, from);
        var damaged = FileOf(Service, from + 100 * Sec);
        SpanFiles.Damage(damaged.File);

        AssertTruncated(await List(Service, Window(from - Sec, from + 200 * Sec)));
        var got = await List(Service, Window(from - Sec, from + Sec));
        AssertRows(whole.Starts, got);
        AssertReadOut(got);
    }

    /// <summary>With nothing to show there is nothing claimed either; and the reason said is the one there is.</summary>
    [Fact]
    public async Task FilterStream_WhenNothingOfTheWindowCanBeRead_IsNotCalledReadOut()
    {
        const string Service = "seg-damaged-alone";
        long from = Anchor + 400_000 * Sec;
        SpanFiles.Damage(FileOf(Service, from).File);

        var got = await List(Service, Window(from - Sec, from + Sec));
        Assert.Empty(got.Rows);
        Assert.Equal("query-error", got.Terminal);
        Assert.Equal(TraceQueryEndpointMapper.UnreadableSegmentSentence, got.Error);
    }

    /// <summary>
    /// A file that is not to be had just now, wherever it lies: among the rows, or below the last of
    /// them. That rows are missing is said however many were asked for, and it is over when the file is
    /// read again.
    /// </summary>
    [Theory]
    [InlineData(500)]     // above the rows of the other file
    [InlineData(25)]      // among them
    [InlineData(-50)]     // right below them: the page that comes to it has the last of them again
    [InlineData(-500)]    // below them, and nothing else is
    public async Task FilterStream_AFileThatIsHeld_IsSaidUntilItIsReadAgain(int above)
    {
        string service = "seg-held" + above;
        long   from    = Anchor + (500_000 + above) * Sec;
        string window  = Window(from - Sec, from + Sec);

        var other = FileOf(service, from);
        var held  = FileOf(service, from + above * Ms + Ms / 2);
        using (SpanFiles.Hold(held.File))
        {
            var got = await List(service, window);
            AssertRows(other.Starts, got);
            AssertTruncated(got);
            Assert.Equal(TraceQueryEndpointMapper.UnreadSegmentSentence, got.Error);

            // Ten rows, from the newest down: whether some are missing above the last depends on where the file lies.
            AssertFull(await List(service, window, max: 10), above > 0 ? "unread-segment" : null);
        }

        var after = await List(service, window);
        AssertRows(other.Starts.Concat(held.Starts), after);
        AssertReadOut(after);
    }

    /// <summary>One that has no row below it is asked for once more, by a page that begins where it lies: it may have been a moment's trouble.</summary>
    [Fact]
    public async Task FilterStream_AFileBelowTheRowsThatIsHeldForAMoment_IsInTheList()
    {
        const string Service = "seg-held-once";
        long from = Anchor + 520_000 * Sec;

        var other = FileOf(Service, from);
        var once  = FileOf(Service, from - 500 * Ms);
        int asked = 0;
        once.File.ReadingForTest = _ => { if (++asked == 1) throw new IOException("not now"); };

        var got = await List(Service, Window(from - Sec, from + Sec));
        AssertRows(other.Starts.Concat(once.Starts), got);
        AssertReadOut(got);
    }

    /// <summary>
    /// What is refused for a moment may have a say in a row that starts right there. Here a trace goes on in a second file, and its outline of all six spans is not
    /// to be had: the row is made of the one that is there. The next page could read all, but a trace is sent once; so the stream says that the list is not whole.
    /// </summary>
    [Theory]
    [InlineData(false, false, 5_000)]
    [InlineData(false, true,  5_000)]
    [InlineData(true,  false, 5_000)]
    [InlineData(true,  true,  5_000)]
    [InlineData(true,  true,  1)]
    public async Task FilterStream_ARowThatLacksWhatWasRefusedWhereItStarts_IsNotCalledWhole(bool isRefused, bool isFromWithin, int max)
    {
        string service = $"seg-half{isRefused}{isFromWithin}{max}".ToLowerInvariant();
        long   from    = Anchor + (530_000 + max + (isRefused ? 1_000 : 0) + (isFromWithin ? 100 : 0)) * Sec, to = from + 40 * Ms;
        var    trace   = new TraceId(0x5E6, (ulong)from);

        WriteFile(() => { for (ulong span = 1; span <= 5; span++) WriteOne(span, from + (long)(span - 1) * Ms); });
        var second = WriteFile(() => WriteOne(6, to - 300_000));
        int asked  = 0;
        if (isRefused) second.ReadingForTest = at => { if (at == second.Outlines[0].Offset && asked++ == 0) throw new IOException("not now"); };

        // A window from within the trace has no row of it: that would start before. In the other the first page ends below the newest span, and the next one has the rest.
        var (got, _) = await InPages(() => List(service, Window(isFromWithin ? from + 20 * Ms : from - Sec, to), max), isFromWithin ? null : TimeSpan.Zero);
        uint[] counts = [.. got.Rows.Select(static row => row.GetProperty("spanCount").GetUInt32())];
        if (!isRefused)
        {
            Assert.Equal(isFromWithin ? [] : [6u], counts);
            AssertReadOut(got);
            return;
        }
        Assert.Equal([1u], counts);
        Assert.NotEqual(0, asked);
        if (max == 1) AssertFull(got, "unread-segment");
        else
        {
            AssertTruncated(got);
            Assert.Equal(TraceQueryEndpointMapper.UnreadSegmentSentence, got.Error);
        }

        void WriteOne(ulong span, long start) => Traces.WriteSpan(new SpanIngestItem
        {
            TraceId = trace, SpanId = new SpanId(span), ParentSpanId = span == 1 ? default : new SpanId(1), StartTimeUnixNano = start, DurationNanos = Ms,
            Name = "GET /orders", ServiceName = service, Kind = SpanKind.Server, Status = SpanStatusCode.Ok,
        });
    }

    /// <summary>
    /// A file that could not be read when the list went past it, and can be when the next page is asked for. Its rows are newer than those the client
    /// has by then, which it only appends to: they do not come after them, and the ending says that they are missing.
    /// </summary>
    [Fact]
    public async Task FilterStream_AFileThatCanBeReadAgain_DoesNotComeBehindOlderRows()
    {
        const string Service = "seg-back-again";
        long from = Anchor + 540_000 * Sec;

        var older = FileOf(Service, from);
        var newer = FileOf(Service, from + 500 * Ms);
        int asked = 0;
        newer.File.ReadingForTest = _ => { if (asked++ == 0) throw new IOException("not now"); };

        var got = await List(Service, Window(from - Sec, from + Sec));
        AssertRows(older.Starts, got);
        AssertTruncated(got);
        Assert.Equal((TraceQueryEndpointMapper.UnreadSegmentSentence, 1), (got.Error, asked));
    }

    /// <summary>
    /// What is below such a file comes, though a page that has met it ends before it gets there: the list
    /// goes past the file, and says so.
    /// </summary>
    [Fact]
    public async Task FilterStream_WhatIsBelowAFileThatIsHeld_ComesHoweverSoonAPageEnds()
    {
        const string Service = "seg-held-soon";
        long from = Anchor + 510_000 * Sec;

        var other = FileOf(Service, from);
        using (SpanFiles.Hold(FileOf(Service, from + 500 * Ms).File))
        {
            // Down to the file, past it, and what is below.
            var (got, pages) = await InPages(() => List(Service, Window(from - Sec, from + Sec)), TimeSpan.Zero);
            AssertRows(other.Starts, got);
            AssertTruncated(got);
            Assert.Equal((TraceQueryEndpointMapper.UnreadSegmentSentence, 3), (got.Error, pages));
        }
    }

    /// <summary>The server has its files open: one that is deleted under it is read until the server ends.</summary>
    [Fact]
    public async Task FilterStream_AFileThatIsDeletedUnderTheServer_IsStillRead()
    {
        const string Service = "seg-deleted";
        long from = Anchor + 600_000 * Sec;

        var file = FileOf(Service, from);
        File.Delete(file.File.FilePath);
        Assert.False(File.Exists(file.File.FilePath));

        var got = await List(Service, Window(from - Sec, from + Sec));
        AssertRows(file.Starts, got);
        AssertReadOut(got);
    }

    /// <summary>
    /// THE SENTENCES FOR A FILE THAT WAS NOT READ, WORD FOR WORD, AND THEIR COPIES (#183 review 2). The tests
    /// above see them whole on the stream; this pins their words — and the client's copies of them. The
    /// <c>done</c> frame carries only the code, so the page writes the sentence itself:
    /// <c>client/src/app/pages/traces/traces.ts</c>, <c>LOSS_SENTENCE</c>; and the
    /// page's spec holds a third copy, <c>traces.header-claims.spec.ts</c>, <c>UNREADABLE</c> and <c>TRUNCATION</c>. Before,
    /// the stream tests matched a fragment and the spec compared the page with its own literal, so a
    /// reworded server sentence passed both. Now a change fails here until all three say the same.
    /// </summary>
    [Fact]
    public void The_sentences_for_an_unread_file_are_pinned_word_for_word_and_the_client_copies_them()
    {
        const string NotThisTime =
            "Results are truncated: a storage file in this window did not open this time, so the traces "
          + "it holds are missing from this list. Refresh to read it again.";
        const string Expected =
            "Results are truncated: a storage segment inside this window could not be read, so the "
          + "traces it holds are missing from this list. The file may be held open by another process "
          + "(an antivirus, a backup agent) or sit on a volume that is not reachable — the server then "
          + "retries it in the background, and the traces come back by themselves — or it was deleted, "
          + "damaged, or written by a newer version of the server. Narrowing the time window will not "
          + "bring them back; the server log names the file and the cause.";
        Assert.Equal((Expected, NotThisTime), (TraceQueryEndpointMapper.UnreadableSegmentSentence, TraceQueryEndpointMapper.UnreadSegmentSentence));

        string pages = Path.Combine(RepoRoot(), "client", "src", "app", "pages", "traces");
        string page  = File.ReadAllText(Path.Combine(pages, "traces.ts")), spec = File.ReadAllText(Path.Combine(pages, "traces.header-claims.spec.ts"));
        Assert.Equal(Expected,    JoinedLiteral(page, "const LOSS_SENTENCE", "'unreadable-segment':"));
        Assert.Equal(NotThisTime, JoinedLiteral(page, "const LOSS_SENTENCE", "'unread-segment':"));
        Assert.Equal(Expected,    JoinedLiteral(spec, "const UNREADABLE ="));
        Assert.Equal(NotThisTime, JoinedLiteral(spec, "const TRUNCATION ="));
    }

    /// <summary>
    /// The TypeScript string after the last of <paramref name="anchors"/>, each found after the one
    /// before it: single-quoted literals joined by <c>+</c>, as the client writes its long sentences.
    /// Anything else where the sentence should be fails.
    /// </summary>
    private static string JoinedLiteral(string source, params string[] anchors)
    {
        int i = 0;
        foreach (string anchor in anchors)
        {
            i = source.IndexOf(anchor, i, StringComparison.Ordinal);
            Assert.True(i >= 0, $"no {anchor} in the client source");
            i += anchor.Length;
        }
        string after = anchors[^1];
        var joined = new System.Text.StringBuilder();
        while (true)
        {
            while (char.IsWhiteSpace(source[i])) i++;
            Assert.True(source[i] == '\'', $"no string literal where the client's sentence should be, after {after}");
            int close = source.IndexOf('\'', i + 1);
            Assert.True(close > i, $"an unclosed literal after {after}");
            joined.Append(source, i + 1, close - i - 1);
            i = close + 1;
            while (char.IsWhiteSpace(source[i])) i++;
            if (source[i] != '+') return joined.ToString();
            i++;
        }
    }

    /// <summary>The checkout's root: the first directory above the test binaries that holds <c>src/Ameto.Tracing</c>.</summary>
    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Ameto.Tracing")))
            d = d.Parent;
        Assert.NotNull(d);
        return d!.FullName;
    }
}
