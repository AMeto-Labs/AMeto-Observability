using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;
using Microsoft.Extensions.Logging.Abstractions;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// A MERGE'S SOURCE THAT OUTLIVED ITS DELETE. A compaction moves the catalog from its sources to the merged
/// segment and then deletes the sources' files, once, best effort. A delete refused (on Windows, a handle that
/// does not share delete) left the source's <c>.trc</c> without its sidecars, and a server stopped in between
/// left every file of the sources; the next start adopted what the catalog did not name, beside the merged
/// segment holding the same spans, and every read that adds segments up counted them twice.
///
/// <para>Two answers, both here: the engine's own readers share delete, so a read does not keep a file a merge
/// takes; and the start moves an uncatalogued segment whose every span a catalogued segment holds into
/// <c>redundant/</c> instead of adopting it — and adopts anything short of that, as before.</para>
/// </summary>
public sealed class MergeSourceLeftoverTests : IDisposable
{
    private const long Ms = 1_000_000L;
    private static readonly DateTimeOffset Base     = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly long           BaseNano = Base.ToUnixTimeMilliseconds() * Ms;
    // A minute each side: the trace volume of a sealed segment stands at the middle of its ten-second cell.
    private static readonly DateTimeOffset From     = Base.AddMinutes(-1);
    private static readonly DateTimeOffset To       = Base.AddMinutes(1);

    private readonly string                   _root = Path.Combine(Path.GetTempPath(), "ameto-leftover-" + Guid.NewGuid().ToString("N"));
    private readonly List<TraceStorageEngine> _engines = [];

    public MergeSourceLeftoverTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var e in _engines) e.Dispose();
        TestDataDirectory.Delete(_root);
    }

    // ── A read does not keep a file a merge takes ───────────────────────────────

    /// <summary>
    /// A MERGE DELETES A SOURCE A SPAN SCAN IS READING. The scan holds its cursor on the first segment it reads,
    /// inside a block, while the merge takes both sources and deletes them: the delete goes through — on Windows
    /// because the scan's handle shares delete — and the scan ends without a fault. The next start finds the
    /// merged segment alone and counts the window once.
    /// </summary>
    [Fact]
    public async Task A_merge_deletes_a_source_a_span_scan_is_reading()
    {
        string dir = Dir("under-a-reader");
        var e = Open(dir, load: false);
        WriteTwoSources(e);
        string[] sources = [.. e.ColdSegmentsForTest.Select(static s => s.FilePath)];
        Assert.Equal(2, sources.Length);

        using var inside = new ManualResetEventSlim();
        using var go     = new ManualResetEventSlim();
        e._scanBlockDecodedForTest = _ =>
        {
            e._scanBlockDecodedForTest = null;
            inside.Set();
            Assert.True(go.Wait(TimeSpan.FromSeconds(30)), "the test never let the scan go on");
        };
        var page = Task.Run(() => Scan(e, "{}"));
        string merged;
        try
        {
            Assert.True(inside.Wait(TimeSpan.FromSeconds(30)), "the scan never reached a block");
            e.CompactSmallSegments();
            merged = Assert.Single(e.ColdSegmentsForTest).FilePath;
            Assert.DoesNotContain(merged, sources);
            Assert.All(sources, f => Assert.False(File.Exists(f), $"the merge could not delete {Path.GetFileName(f)}, which a scan was reading"));
        }
        finally { go.Set(); }
        var (_, floor) = await page;
        Assert.False(floor.Unreadable);

        e.Dispose();
        var reopened = Open(dir);
        Assert.Equal(merged, Assert.Single(reopened.ColdSegmentsForTest).FilePath);
        Assert.False(Directory.Exists(Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName)));
        Assert.Equal(200L, await SpansCounted(reopened));
    }

    // ── What the start does with a file the catalog does not name ──────────────────

    /// <summary>
    /// A MERGE'S SOURCE LEFT ON DISK IS SET ASIDE AT THE NEXT START, AND COUNTED ONCE. "held": a program held the
    /// source's <c>.trc</c> without sharing delete when the merge deleted it — on Windows the <c>.trc</c> stays and
    /// its sidecars go; where the system unlinks an open file, the test puts the <c>.trc</c> back, to the same
    /// state. "crashed": the server stopped between the catalog's move and the deletes — every file of both sources
    /// stays. Either way the next start moves what the merged segment holds into <c>redundant/</c>, says so, and
    /// counts each span once where it used to count it twice: the window statistics (after the rebuild of the
    /// sidecar a held source lost), the trace volume, the spans a scan examines.
    /// </summary>
    [Theory]
    [InlineData("held")]
    [InlineData("crashed")]
    public async Task A_merge_source_left_on_disk_is_set_aside_at_the_next_start_and_counted_once(string how)
    {
        string dir = Dir("left-" + how), kept = Dir("kept-" + how);
        var e = Open(dir, load: false);
        WriteTwoSources(e);
        string[] sources = [.. e.ColdSegmentsForTest.Select(static s => s.FilePath).Order(StringComparer.Ordinal)];
        string   held    = sources[0];
        string[] left    = how == "held" ? [held] : [.. sources.SelectMany(FilesOf)];
        foreach (string f in left) File.Copy(f, Path.Combine(kept, Path.GetFileName(f)));

        var holder = how == "held" ? new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        try { e.CompactSmallSegments(); }
        finally { holder?.Dispose(); }
        string merged = Assert.Single(e.ColdSegmentsForTest).FilePath;
        foreach (string f in left)
            if (!File.Exists(f)) File.Copy(Path.Combine(kept, Path.GetFileName(f)), f);
        if (how == "held") Assert.False(File.Exists(Path.ChangeExtension(held, ".stats")), "the merge's delete kept the sidecars");
        e.Dispose();

        var log      = new Lines();
        var reopened = Open(dir, log);
        string aside = Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName);
        Assert.Equal(merged, Assert.Single(reopened.ColdSegmentsForTest).FilePath);
        Assert.All(left, f =>
        {
            Assert.False(File.Exists(f), $"{Path.GetFileName(f)} is still in the data directory");
            Assert.True(File.Exists(Path.Combine(aside, Path.GetFileName(f))), $"{Path.GetFileName(f)} is not in {aside}");
        });
        foreach (string trc in left.Where(static f => f.EndsWith(".trc", StringComparison.Ordinal)))
            Assert.Single(log.All, l => l.Level == MsLogLevel.Warning
                                     && l.Message.Contains(Path.GetFileName(trc),    StringComparison.Ordinal)
                                     && l.Message.Contains(Path.GetFileName(merged), StringComparison.Ordinal)
                                     && l.Message.Contains("nothing was deleted",    StringComparison.Ordinal));

        Assert.Equal(200L, await SpansCounted(reopened));
        Assert.Equal(200,  (await reopened.GetTraceVolumeAsync(From, To, 10)).TotalTraces);
        var list = await reopened.GetTraceListAsync(From, To, null, null, null, null, null, 1_000);
        Assert.Equal(200, list.Rows.Count);
        Assert.All(list.Rows, static r => Assert.Equal(1u, r.SpanCount));
        var (spans, floor) = await Scan(reopened, "{}");
        Assert.Equal((200L, 200L, 200), (floor.Examined, floor.Selected, spans.Count));
    }

    /// <summary>
    /// A SPAN WRITTEN TWICE — a client that sent its batch again — is one span to the comparison: a source that
    /// holds it twice is held by the merged segment all the same and goes aside, and the window counts the merged
    /// segment's spans alone.
    /// </summary>
    [Fact]
    public async Task A_leftover_with_a_span_written_twice_is_set_aside()
    {
        string dir = Dir("twice"), kept = Dir("twice-kept");
        var e = Open(dir, load: false);
        Write(e, 1, BaseNano);                                   // the first source's first span, sent twice
        WriteTwoSources(e);
        string[] left = [.. e.ColdSegmentsForTest.SelectMany(static s => FilesOf(s.FilePath))];
        foreach (string f in left) File.Copy(f, Path.Combine(kept, Path.GetFileName(f)));
        e.CompactSmallSegments();
        Assert.Single(e.ColdSegmentsForTest);
        e.Dispose();
        foreach (string f in left)
            if (!File.Exists(f)) File.Copy(Path.Combine(kept, Path.GetFileName(f)), f);

        var reopened = Open(dir);
        var merged   = Assert.Single(reopened.ColdSegmentsForTest);
        string aside = Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName);
        Assert.All(left, f => Assert.True(File.Exists(Path.Combine(aside, Path.GetFileName(f))), $"{Path.GetFileName(f)} is not in {aside}"));
        Assert.Equal((long)merged.SpanCount, await SpansCounted(reopened));
    }

    /// <summary>
    /// A LEFTOVER THE START CANNOT COMPARE IS ADOPTED, AND SAID. Both sources of a merge are left on disk, as a
    /// crash leaves them; at the next start the comparison cannot be made — "too large": more spans than the
    /// start compares in one compaction pass's memory; "read fails": a read it needs throws. A doubt adopts: the
    /// start goes on, nothing goes aside, the copies count twice, and a warning names each source and the
    /// catalogued segment it was to be compared with.
    /// </summary>
    [Theory]
    [InlineData("too large")]
    [InlineData("read fails")]
    public async Task A_leftover_the_start_cannot_compare_is_adopted_and_said(string why)
    {
        string dir = Dir("doubt-" + why.Replace(' ', '-')), kept = Dir("doubt-kept-" + why.Replace(' ', '-'));
        var e = Open(dir, load: false);
        WriteTwoSources(e);
        string[] left = [.. e.ColdSegmentsForTest.SelectMany(static s => FilesOf(s.FilePath))];
        foreach (string f in left) File.Copy(f, Path.Combine(kept, Path.GetFileName(f)));
        e.CompactSmallSegments();
        string merged = Assert.Single(e.ColdSegmentsForTest).FilePath;
        e.Dispose();
        foreach (string f in left)
            if (!File.Exists(f)) File.Copy(Path.Combine(kept, Path.GetFileName(f)), f);

        var log = new Lines();
        // One span short of a source's hundred: the merge budget the comparison is held to.
        var options  = why == "too large" ? new TracesOptions { MergeBudgetBytes = 99L * TraceStorageEngine.SetAsideBytesPerSpan } : null;
        var reopened = Open(dir, log, load: false, options);
        if (why == "read fails") reopened._setAsideComparingForTest = static (_, _) => throw new IOException("injected");
        reopened.LoadColdSegments();

        Assert.False(reopened.ColdTierIncompleteForTest);
        Assert.Equal(3, reopened.ColdSegmentsForTest.Length);
        Assert.False(Directory.Exists(Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName)));
        foreach (string trc in left.Where(static f => f.EndsWith(".trc", StringComparison.Ordinal)))
            Assert.Single(log.All, l => l.Level == MsLogLevel.Warning
                                     && l.Message.Contains(Path.GetFileName(trc),    StringComparison.Ordinal)
                                     && l.Message.Contains(Path.GetFileName(merged), StringComparison.Ordinal)
                                     && l.Message.Contains("it is adopted, as before", StringComparison.Ordinal));
        Assert.Equal(400L, await SpansCounted(reopened));
    }

    /// <summary>
    /// AN UNCATALOGUED SEGMENT WITH SPANS OF ITS OWN IS ADOPTED, as every one was before: a catalogued segment
    /// covers its range, but holds none of its spans ("own spans") or only half ("partly held") — a flush the
    /// server stopped between its rename and its catalog write, a file that may be the only copy of the rest.
    /// Nothing goes aside, nothing is said, and every span of both is counted, the shared ones twice.
    /// </summary>
    [Theory]
    [InlineData("own spans")]
    [InlineData("partly held")]
    public async Task An_uncatalogued_segment_with_spans_of_its_own_is_adopted(string how)
    {
        string dir = Dir("adopt-" + how.Replace(' ', '-')), other = Dir("adopt-source-" + how.Replace(' ', '-'));
        var e = Open(dir, load: false);
        for (int k = 0; k < 100; k++) Write(e, 1 + (ulong)k, BaseNano + k * Ms);    // [Base, Base + 99 ms]
        Flush(e);
        e.Dispose();

        // Twenty spans inside that range, written by another engine: ten of them the catalogued segment's own
        // spans 11..20 when "partly held", the rest — or all — spans it does not have.
        var o = Open(other, load: false);
        for (int k = 0; k < 20; k++)
            Write(o, how == "partly held" && k < 10 ? 11 + (ulong)k : 1_000 + (ulong)k, BaseNano + (10 + k) * Ms);
        Flush(o);
        string foreign = Assert.Single(o.ColdSegmentsForTest).FilePath;
        o.Dispose();
        foreach (string f in FilesOf(foreign, withIndex: false)) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)));

        var log      = new Lines();
        var reopened = Open(dir, log);
        Assert.Equal(2, reopened.ColdSegmentsForTest.Length);
        Assert.False(Directory.Exists(Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName)));
        Assert.DoesNotContain(log.All, l => l.Message.Contains("nothing was deleted", StringComparison.Ordinal));
        Assert.Equal(120L, await SpansCounted(reopened));
    }

    /// <summary>
    /// THE HOLDER MUST BE CATALOGUED. Two uncatalogued copies of one segment each hold every span of the other;
    /// a start that took "any other segment" for the holder would move both aside, and their spans with them.
    /// Both are adopted. (The directory has a catalogued segment of its own, thirty seconds on: a start with no
    /// catalogued segment at all compares nothing.)
    /// </summary>
    [Fact]
    public async Task Two_uncatalogued_copies_of_one_segment_are_both_adopted()
    {
        string dir = Dir("two-copies"), other = Dir("two-copies-source");
        var e = Open(dir, load: false);
        for (int k = 0; k < 10; k++) Write(e, 500 + (ulong)k, BaseNano + (30_000 + k) * Ms);
        Flush(e);
        e.Dispose();

        var o = Open(other, load: false);
        for (int k = 0; k < 20; k++) Write(o, 1 + (ulong)k, BaseNano + k * Ms);
        Flush(o);
        string foreign = Assert.Single(o.ColdSegmentsForTest).FilePath;
        o.Dispose();
        // The name's last part is a nonce: a second one names a second segment of the same range and count.
        string name   = Path.GetFileNameWithoutExtension(foreign);
        string second = name[..(name.LastIndexOf('-') + 1)] + "0badc0de";
        foreach (string f in FilesOf(foreign, withIndex: false))
        {
            File.Copy(f, Path.Combine(dir, Path.GetFileName(f)));
            File.Copy(f, Path.Combine(dir, second + Path.GetExtension(f)));
        }

        var reopened = Open(dir);
        Assert.Equal(3, reopened.ColdSegmentsForTest.Length);
        Assert.False(Directory.Exists(Path.Combine(dir, TraceStorageEngine.RedundantDirectoryName)));
        Assert.Equal(50L, await SpansCounted(reopened));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private string Dir(string name)
    {
        string d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    private TraceStorageEngine Open(string dir, Microsoft.Extensions.Logging.ILogger<TraceStorageEngine>? log = null,
                                    bool load = true, TracesOptions? options = null)
    {
        var e = new TraceStorageEngine(dir, log ?? NullLogger<TraceStorageEngine>.Instance, options: options);
        _engines.Add(e);
        if (load) e.LoadColdSegments();
        return e;
    }

    /// <summary>Two sources one merge takes: a hundred spans each, two hundred milliseconds apart, one trace a span.</summary>
    private static void WriteTwoSources(TraceStorageEngine e)
    {
        for (int k = 0; k < 100; k++) Write(e, 1 + (ulong)k, BaseNano + k * Ms);
        Flush(e);
        for (int k = 0; k < 100; k++) Write(e, 101 + (ulong)k, BaseNano + (200 + k) * Ms);
        Flush(e);
    }

    private static void Write(TraceStorageEngine e, ulong id, long start) =>
        e.WriteSpan(new SpanIngestItem
        {
            TraceId = new TraceId(0xC0, id), SpanId = new SpanId(id), ParentSpanId = default,
            StartTimeUnixNano = start, DurationNanos = 2 * Ms,
            Name = "GET /orders", ServiceName = "billing", Kind = SpanKind.Server, Status = SpanStatusCode.Ok,
        });

    private static void Flush(TraceStorageEngine e)
    {
        e.FlushHotTier();
        e.WaitForFlushForTest();
    }

    /// <summary>
    /// A segment's <c>.trc</c> and each sidecar it has — without its trace-id index run when it is copied from
    /// another data directory, whose run names another catalog's segment id.
    /// </summary>
    private static IEnumerable<string> FilesOf(string trc) => FilesOf(trc, withIndex: true);

    private static IEnumerable<string> FilesOf(string trc, bool withIndex) =>
        new[] { ".trc", ".stats", ".svcgraph", ".tracesum", ".tix" }
            .Where(ext => withIndex || ext != ".tix")
            .Select(ext => Path.ChangeExtension(trc, ext))
            .Where(File.Exists);

    /// <summary>
    /// The spans the window statistics count over the whole window — read once, every sidecar the read queued
    /// rebuilt, and read again: a segment that lost its <c>.stats</c> is counted from the second read on.
    /// </summary>
    private static async Task<long> SpansCounted(TraceStorageEngine e)
    {
        await e.GetWindowStatsAsync(From, To);
        while (e.RebuildNextStatsSidecar()) { }
        var read = await e.GetWindowStatsAsync(From, To);
        Assert.False(read.Unreadable);
        return read.Services.Sum(static s => (long)s.SpanCount);
    }

    private static async Task<(List<SpanRecord> Spans, SpanScanFloor Floor)> Scan(ITraceProvider store, string query)
    {
        var floor = new SpanScanFloor();
        var spans = new List<SpanRecord>();
        var scan  = new SpanScan
        {
            FromNano = From.ToUnixTimeMilliseconds() * Ms, ToNano = To.ToUnixTimeMilliseconds() * Ms,
            Predicate = TraceQLParser.Parse(query), Limit = 1_000,
        };
        await foreach (var s in store.ScanSpansAsync(scan, floor, CancellationToken.None)) spans.Add(s);
        return (spans, floor);
    }

    /// <summary>Every line the engine logs, with its level.</summary>
    private sealed class Lines : Microsoft.Extensions.Logging.ILogger<TraceStorageEngine>
    {
        private readonly List<(MsLogLevel Level, string Message)> _lines = [];

        public (MsLogLevel Level, string Message)[] All { get { lock (_lines) return [.. _lines]; } }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(MsLogLevel level) => true;

        public void Log<TState>(MsLogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state,
                                Exception? error, Func<TState, Exception?, string> formatter)
        {
            lock (_lines) _lines.Add((level, formatter(state, error)));
        }
    }
}
