using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// ONE segment on disk, of the size of a full tier's flush and of the spans an out-of-memory was about,
/// built once for a class.
///
/// <para>Written through <see cref="SpanSegmentStore"/> and not by an engine, whose own flush starts at
/// 50 000 spans and would decide where the file ends.</para>
///
/// <para>The span is the one that costs: a SqlClient client span with eight ordinary OTel attributes, a map of
/// 375 bytes. A record of it weighs about 600, against the 100 of a span without attributes; a fixture without
/// them would defend a shape six times lighter than the one that stopped a server.</para>
/// </summary>
public sealed class ColdSpanSegmentFixture : IDisposable
{
    public const int Spans = 50_000;

    public static readonly DateTimeOffset Base = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Start time of span <c>i</c> — strictly increasing, 1 ms apart.</summary>
    public static long StartNano(int i) => Base.ToUnixTimeMilliseconds() * 1_000_000L + i * 1_000_000L;

    /// <summary>
    /// Duration of span <c>i</c>: 1 ms … 2 s, so <c>duration &gt; 1s</c> splits the segment almost exactly in
    /// half instead of matching everything.
    /// </summary>
    public static long DurationNanos(int i) => 1_000_000L * (1 + i % 2000);

    public string Dir         { get; }
    public string SegmentPath { get; }

    public ColdSpanSegmentFixture()
    {
        Dir = Path.Combine(Path.GetTempPath(), "ameto-trcbound-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Dir);

        var corpus = new SpanRecord[Spans];
        for (int i = 0; i < Spans; i++)
            corpus[i] = new SpanRecord
            {
                TraceId           = new TraceId(0x9E3779B97F4A7C15UL, (ulong)(i + 1)),
                SpanId            = new SpanId((ulong)(i + 1)),
                StartTimeUnixNano = StartNano(i),
                DurationNanos     = DurationNanos(i),
                Name              = "SELECT payments",
                ServiceName       = "billing",
                Kind              = SpanKind.Client,
                Status            = SpanStatusCode.Unset,
                Attributes        = SqlClientAttributes(i),
            };

        using var store = new SpanSegmentStore(Dir, pools: null, new UnreadableRegionLog(), NullLogger.Instance);
        store.Load();
        var file = store.Write(corpus.InMemory());
        SegmentPath = file.FilePath;
        store.Add(file);

        // The corpus is as heavy as everything the tests are about to measure. Let it go before any of them
        // takes a baseline.
        Array.Clear(corpus);
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    /// <summary>
    /// The attributes an OpenTelemetry SqlClient instrumentation actually emits. Keys and values repeat across
    /// spans on purpose: they compress away on disk and are made anew for every span that is read back, which is
    /// what production does.
    /// </summary>
    public static IReadOnlyDictionary<string, object?> SqlClientAttributes(int i) =>
        new Dictionary<string, object?>(8, StringComparer.Ordinal)
        {
            ["db.system"]         = "mssql",
            ["db.name"]           = "payments",
            ["db.statement"]      = "SELECT TOP 100 Id, TenantId, Amount, CreatedUtc FROM dbo.Payments "
                                  + "WHERE TenantId = @p0 AND CreatedUtc >= @p1 ORDER BY CreatedUtc DESC",
            ["net.peer.name"]     = "sql-prod-03.svc.cluster.local",
            ["net.peer.port"]     = 1433L,
            ["http.route"]        = "/api/v1/tenants/{tenantId}/payments",
            ["thread.id"]         = (long)(i % 64),
            ["otel.library.name"] = "OpenTelemetry.Instrumentation.SqlClient",
        };

    /// <summary>A copy of the segment in a directory of its own, for a test that stands an engine over it.</summary>
    public string CopySegmentToPrivateDir()
    {
        string dst = Path.Combine(Path.GetTempPath(), "ameto-trcbound-e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dst);
        File.Copy(SegmentPath, Path.Combine(dst, Path.GetFileName(SegmentPath)));
        return dst;
    }

    public void Dispose() => TestDataDirectory.Delete(Dir);
}

/// <summary>
/// A SPAN SEARCH COSTS MEMORY BY WHAT IT RETURNS, not by what it matches, and not by what the segment it walks
/// holds: 50 000 of the spans above are 30 MB of records, and a search that held them for a page of 50 once
/// stopped a server of 512 MB.
///
/// <para>The peak is inside the walk and gone before the first span is handed over, so it is looked for from
/// inside: at every page the walk opens. That a page of the answer holds the newest matches, however many there
/// are, is <see cref="SpanScanTests"/>' to say.</para>
/// </summary>
public sealed class SpanSearchBoundTests : IDisposable, IClassFixture<ColdSpanSegmentFixture>
{
    private const int Limit = 50;

    private static readonly DateTimeOffset From = ColdSpanSegmentFixture.Base.AddMinutes(-5);
    private static readonly DateTimeOffset To   = ColdSpanSegmentFixture.Base.AddDays(7);

    private readonly string             _dir;
    private readonly TraceStorageEngine _engine;
    private readonly ITestOutputHelper  _out;

    public SpanSearchBoundTests(ColdSpanSegmentFixture segment, ITestOutputHelper output)
    {
        _out    = output;
        _dir    = segment.CopySegmentToPrivateDir();
        _engine = new TraceStorageEngine(_dir, NullLogger<TraceStorageEngine>.Instance);
        _engine.LoadColdSegments();
    }

    public void Dispose()
    {
        _engine.Dispose();
        TestDataDirectory.Delete(_dir);
    }

    /// <summary>Holds what is given it, and the memory there is besides: compacted, so that what is left of the reading before does not count.</summary>
    private static long Live()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        return GC.GetTotalMemory(forceFullCollection: false);
    }

    private List<SpanRecord> Search(int limit) => _engine.SearchSpansAsync(From, To, serviceName: "billing", limit: limit).ToBlockingEnumerable().ToList();

    [Fact]
    public void The_peak_inside_one_segment_is_a_page_not_the_segment()
    {
        Assert.Equal(Limit, Search(Limit).Count);                      // the buffers a walk rents are there from here on

        long before = Live();
        var  all    = Search(ColdSpanSegmentFixture.Spans);
        long whole  = Live() - before;
        Assert.Equal(ColdSpanSegmentFixture.Spans, all.Count);
        GC.KeepAlive(all);
        all = null;

        int  pages = 0;
        long peak  = 0;
        before = Live();
        _engine._pageReadForTest = _ => { pages++; peak = Math.Max(peak, Live() - before); };
        // Fewer of them than a page of the answer holds: every page is walked, and what it holds is held to the end.
        var last = _engine.SearchSpansAsync(From, To, serviceName: "billing", maxDurationNanos: 1_000_000, limit: Limit).ToBlockingEnumerable().ToList();
        _engine._pageReadForTest = null;

        int inFile = Assert.Single(_engine.ColdSegmentsForTest).Pages.Length;
        _out.WriteLine($"{ColdSpanSegmentFixture.Spans:N0} spans in {inFile} pages: held whole {whole / 1048576.0:N1} MB, peak of the walk {peak / 1048576.0:N2} MB over {pages} pages");
        Assert.Equal(ColdSpanSegmentFixture.Spans / 2000, last.Count);
        Assert.Equal(inFile, pages);
        Assert.True(peak < whole / 10, $"the walk held {peak:N0} B at its peak, {100.0 * peak / whole:N1} % of what the whole segment weighs");
    }

    /// <summary>
    /// A SPAN THE FILTER TURNS AWAY IS NOT MADE. Every span of the segment answers one of the two halves of the
    /// filter now and then, and none answers both, so no page can be ruled out and all of them are read.
    /// </summary>
    [Fact]
    public void A_scan_that_finds_nothing_allocates_nothing_a_span()
    {
        // Threads go by 64 and durations by 2 000: a remainder of 7 and one of 8 by 16 never meet.
        var nothing = TraceQLParser.Parse("{ .thread.id = 7 && duration = 9ms }");
        int pages   = 0, found = 0;
        _engine._pageReadForTest = _ => pages++;
        Assert.NotEmpty(TraceQLExecutor.ExecuteAsync(_engine, TraceQLParser.Parse("{ .thread.id = 7 }"), From, To, 10, CancellationToken.None).GetAwaiter().GetResult().Rows);
        Assert.NotEmpty(TraceQLExecutor.ExecuteAsync(_engine, TraceQLParser.Parse("{ duration = 9ms }"), From, To, 10, CancellationToken.None).GetAwaiter().GetResult().Rows);

        long allocated = AllocationWindows.Measure(below: 64 * 1024, _ =>
        {
            pages = 0;
            found = TraceQLExecutor.ExecuteAsync(_engine, nothing, From, To, 200, CancellationToken.None).GetAwaiter().GetResult().Rows.Count;
        }).Fewest;

        _out.WriteLine($"{ColdSpanSegmentFixture.Spans:N0} spans in {pages} pages read, none found: {allocated:N0} B allocated");
        Assert.Equal(0, found);
        Assert.Equal(Assert.Single(_engine.ColdSegmentsForTest).Pages.Length, pages);
        Assert.True(allocated < 64 * 1024, $"a scan that found nothing allocated {allocated:N0} B, {(double)allocated / ColdSpanSegmentFixture.Spans:N1} B a span");
    }
}
