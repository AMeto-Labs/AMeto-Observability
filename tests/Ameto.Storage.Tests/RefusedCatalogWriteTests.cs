using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// A MERGE WHOSE CATALOG WRITE IS REFUSED, AND A SOURCE WHOSE DELETE IS REFUSED AS WELL. The merge published its
/// output unnamed and deleted its sources, while the catalog went on naming them. The source another program held
/// stayed on disk, catalogued: the next start read it, adopted the output beside it — the set-aside compares only
/// what the catalog does not name — and counted the source's spans twice. The same once the index worker had
/// adopted the output before the stop: both catalogued.
///
/// <para>Now the removal the write refused is kept and written again — by the index worker, before it adopts the
/// output, and at the stop — and the next start deletes the source instead of reading it.</para>
///
/// <para>Only what <c>main</c> at <c>7a92153f</c> has is used here — the refused catalog write at its seam, the
/// refused delete as a handle that does not share delete, which Windows refuses — so the same file shows the
/// double count there: three hundred spans where two hundred were written. Windows only, for that handle: Linux
/// removes a file under it.</para>
/// </summary>
public sealed class RefusedCatalogWriteTests : IDisposable
{
    private const long Ms = 1_000_000L;
    private static readonly DateTimeOffset Base     = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly long           BaseNano = Base.ToUnixTimeMilliseconds() * Ms;

    private readonly string                   _root = Path.Combine(Path.GetTempPath(), "ameto-refused-catalog-" + Guid.NewGuid().ToString("N"));
    private readonly List<TraceStorageEngine> _engines = [];

    public RefusedCatalogWriteTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var e in _engines) e.Dispose();
        TestDataDirectory.Delete(_root);
    }

    /// <summary>
    /// THE STOP WRITES WHAT THE MERGE COULD NOT: the server stops before the index worker's next tick, and the next
    /// start counts each span once.
    /// </summary>
    [Fact]
    public async Task A_source_held_after_a_refused_catalog_write_is_not_counted_twice_after_a_stop()
    {
        if (!OperatingSystem.IsWindows()) return;   // see the class remarks

        string dir    = Dir("stop");
        var    e      = Open(dir, load: false);
        string held   = MergeWithTheCatalogRefusedAndOneSourceHeld(e, out var holder);
        e.Dispose();
        holder.Dispose();

        var reopened = Open(dir);
        Assert.Equal(200L, await SpansCounted(reopened));
        Assert.False(File.Exists(held), "the start read the held source again instead of deleting it");
        Assert.Single(reopened.ColdSegmentsForTest);
    }

    /// <summary>
    /// THE INDEX WORKER WRITES IT BEFORE IT ADOPTS THE OUTPUT: adoption before the stop named the output while the
    /// catalog still named the held source, and both were read; now the sources leave first.
    /// </summary>
    [Fact]
    public async Task A_source_held_after_a_refused_catalog_write_is_not_counted_twice_once_the_output_is_adopted()
    {
        if (!OperatingSystem.IsWindows()) return;   // see the class remarks

        string dir  = Dir("adopted");
        var    e    = Open(dir, load: false);
        string held = MergeWithTheCatalogRefusedAndOneSourceHeld(e, out var holder);

        e.AdoptUnnamedSegments();                                              // the index worker's tick
        string merged = Assert.Single(e.ColdSegmentsForTest).FilePath;
        Assert.NotEqual(0UL, Assert.Single(e.ColdSegmentsForTest).SegmentId);
        e.Dispose();
        holder.Dispose();

        var reopened = Open(dir);
        Assert.Equal(200L, await SpansCounted(reopened));
        Assert.False(File.Exists(held), "the start read the held source again instead of deleting it");
        Assert.Equal(merged, Assert.Single(reopened.ColdSegmentsForTest).FilePath);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Two sources of a hundred spans each, merged with the catalog's write refused while another program holds
    /// the first source's <c>.trc</c>: the output is published unnamed, the other source deleted. The held
    /// source's path; <paramref name="holder"/> is the handle, for the caller to let go after the stop.
    /// </summary>
    private static string MergeWithTheCatalogRefusedAndOneSourceHeld(TraceStorageEngine e, out FileStream holder)
    {
        for (int k = 0; k < 100; k++) Write(e, 1 + (ulong)k, BaseNano + k * Ms);
        Flush(e);
        for (int k = 0; k < 100; k++) Write(e, 101 + (ulong)k, BaseNano + (200 + k) * Ms);
        Flush(e);
        string[] sources = [.. e.ColdSegmentsForTest.Select(static s => s.FilePath).Order(StringComparer.Ordinal)];
        Assert.Equal(2, sources.Length);
        Assert.All(e.ColdSegmentsForTest, static s => Assert.NotEqual(0UL, s.SegmentId));

        holder = new FileStream(sources[0], FileMode.Open, FileAccess.Read, FileShare.Read);   // no delete share
        e._beforeCatalogRegistrationForTest = static () => throw new IOException("injected: the manifest write failed");
        e.CompactSmallSegments();
        e._beforeCatalogRegistrationForTest = null;

        var output = Assert.Single(e.ColdSegmentsForTest);
        Assert.Equal(0UL, output.SegmentId);                                   // published unnamed
        Assert.Equal(200, output.SpanCount);
        Assert.True(File.Exists(sources[0]), "the held source was deleted: nothing held it");
        Assert.False(File.Exists(sources[1]));
        return sources[0];
    }

    private string Dir(string name)
    {
        string d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        return d;
    }

    private TraceStorageEngine Open(string dir, bool load = true)
    {
        var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance);
        _engines.Add(e);
        if (load) e.LoadColdSegments();
        return e;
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
    /// The spans the window statistics count over the whole window — read once, every sidecar the read queued
    /// rebuilt, and read again.
    /// </summary>
    private static async Task<long> SpansCounted(TraceStorageEngine e)
    {
        var from = Base.AddMinutes(-1);
        var to   = Base.AddMinutes(1);
        await e.GetWindowStatsAsync(from, to);
        while (e.RebuildNextStatsSidecar()) { }
        var read = await e.GetWindowStatsAsync(from, to);
        Assert.False(read.Unreadable);
        return read.Services.Sum(static s => (long)s.SpanCount);
    }
}
