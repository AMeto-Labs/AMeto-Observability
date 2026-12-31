using System.Buffers;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>A directory of trace stores for the tests of the reads by id (Д5), and the spans they are filled with.</summary>
internal sealed class TraceReadStore : IDisposable
{
    public const long Ms = 1_000_000L;

    public static readonly long BaseNano = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * Ms;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-byid-" + Guid.NewGuid().ToString("N"));
    private readonly List<TraceStorageEngine> _engines = [];

    public void Dispose()
    {
        foreach (var e in _engines) e.Dispose();
        TestDataDirectory.Delete(_dir);
    }

    /// <summary>A store that has finished loading: one still loading says so of every trace.</summary>
    /// <param name="page">How many rows its files have a page.</param>
    /// <param name="lost">The time of a file that is gone when the store looks for it.</param>
    public TraceStorageEngine Engine(string name = "store", bool load = true, int page = 500, (long From, long To)? lost = null, TimeProvider? clock = null)
    {
        string dir = Path.Combine(_dir, name);
        Directory.CreateDirectory(dir);
        var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance, options: null, pools: null, clock: clock);
        _engines.Add(e);
        e.StoreForTest.PageSize = new PageSize(page, 1 << 20);
        if (lost is var (from, to))
            e.StoreForTest.ListFiles = path => [.. Directory.GetFiles(path, "*.trc"), Path.Combine(path, $"spans-{from}-{to}-1-{Guid.NewGuid():N}.trc")];
        if (load) e.LoadColdSegments();
        return e;
    }

    /// <summary>The i-th trace: an id with both halves its own, as a producer of 128-bit ids makes them.</summary>
    public static TraceId Trace(int i) => new(
        unchecked((ulong)(i + 1) * 0x9E37_79B9_7F4A_7C15UL), unchecked((ulong)(i + 1) * 0xC2B2_AE3D_27D4_EB4FUL));

    public static void Write(TraceStorageEngine e, TraceId trace, ulong span, long start, ulong parent = 0,
                             string name = "GET /", string service = "checkout", bool error = false, long duration = 2 * Ms,
                             byte[]? attrs = null) =>
        e.WriteSpan(new SpanIngestItem
        {
            TraceId = trace, SpanId = new SpanId(span), ParentSpanId = parent == 0 ? default : new SpanId(parent),
            StartTimeUnixNano = start, DurationNanos = duration, Name = name, ServiceName = service,
            Kind = SpanKind.Server, Status = error ? SpanStatusCode.Error : SpanStatusCode.Ok, AttributesBytes = attrs ?? [],
        });

    public static void Flush(TraceStorageEngine e)
    {
        e.FlushHotTier();
        e.WaitForFlushForTest();
    }

    /// <summary>The segments, the oldest spans first.</summary>
    public static SpanSegment[] Files(TraceStorageEngine e) => [.. e.ColdSegmentsForTest.OrderBy(static s => s.Facts.Starts.From)];

    /// <summary>What a read of the file at <paramref name="offset"/> meets until the return value is disposed of: a refusal of the moment.</summary>
    public static IDisposable Refuse(SpanSegment file, long offset)
    {
        file.ReadingForTest = asked => { if (asked == offset) throw new IOException("not now"); };
        return new Undo(() => file.ReadingForTest = null);
    }

    /// <summary>What a scan of all the store gives for the filter, all of it.</summary>
    public static IEnumerable<SpanRecord> Scan(TraceStorageEngine e, SpanPredicate predicate) => e.ScanSpansAsync(
        new SpanScan { FromNano = long.MinValue, ToNano = long.MaxValue, Predicate = predicate, Limit = 1_000_000, Budget = int.MaxValue }, new SpanScanFloor()).ToBlockingEnumerable();

    /// <summary>How many spans of the store the filter selects as its files let it be asked, how many of all there are, each asked about, and how many pages the first read.</summary>
    public static (int Found, int Truth, int Pages) Selects(TraceStorageEngine e, SpanPredicate predicate)
    {
        int truth = Scan(e, TruePredicate.Instance).Count(s => predicate.Evaluate(s) == true), pages = 0;
        e._pageReadForTest = _ => pages++;
        int found = Scan(e, predicate).Count();
        e._pageReadForTest = null;
        return (found, truth, pages);
    }

    /// <summary>The same of every read of the file.</summary>
    public static IDisposable Refuse(SpanSegment file)
    {
        file.ReadingForTest = static _ => throw new IOException("not now");
        return new Undo(() => file.ReadingForTest = null);
    }

    private sealed class Undo(Action undo) : IDisposable { public void Dispose() => undo(); }

    /// <summary>Changes a byte of a page where it lies, under the store that has the file open.</summary>
    /// <param name="at">Which of the page's bytes: by default one of its head.</param>
    public static void Damage(SpanSegment file, int page = 0, int at = 9)
    {
        using var stream = new FileStream(file.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        stream.Position = file.Pages[page].Offset + at;
        int was = stream.ReadByte();
        stream.Position--;
        stream.WriteByte((byte)(was ^ 0x55));
    }

    /// <summary>Holds that nobody has the file but the store: once retention takes it from there, its handle is closed and the disk has the room.</summary>
    public static async Task AssertLetGoAsync(TraceStorageEngine e, SpanSegment file)
    {
        Assert.True(file.TryHold());                                   // the store has it
        file.LetGo();
        await e.PruneAsync(TimeSpan.FromMilliseconds(1));
        Assert.False(file.TryHold(), "somebody still holds the file");
        Assert.False(File.Exists(file.FilePath));
    }

    /// <summary>Makes a segment one of a format this build does not know: the version, after the magic.</summary>
    public static void FromTheFuture(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Write);
        fs.Position = 4;
        fs.Write([9, 0]);
    }

    public static byte[] Attrs(params (string Key, string Value)[] attrs)
    {
        var buf = new ArrayBufferWriter<byte>();
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(attrs.Length);
        foreach (var (k, v) in attrs) { w.Write(k); w.Write(v); }
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    /// <summary>
    /// What a read allocates, on whatever threads: the fewest of five windows, after one to warm the pools. The count is
    /// the process's, and a gen2 collection under memory pressure trims the pools the blocks are read into — a window
    /// after one rents them anew, megabytes that are not the read's.
    /// </summary>
    public static async Task<long> FewestAllocated(Func<Task> read)
    {
        await read();
        long fewest = long.MaxValue;
        for (int window = 0; window < 5; window++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            await read();
            fewest = Math.Min(fewest, GC.GetTotalAllocatedBytes(precise: true) - before);
        }
        return fewest;
    }

    public static ulong[] Ids(IEnumerable<SpanRecord> spans) => [.. spans.Select(s => s.SpanId.RawValue)];
}
