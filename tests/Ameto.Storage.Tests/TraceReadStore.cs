using System.Buffers;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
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
    public TraceStorageEngine Engine(string name = "store", bool index = true, bool load = true, bool v4 = false)
    {
        string dir = Path.Combine(_dir, name);
        Directory.CreateDirectory(dir);
        var e = new TraceStorageEngine(dir, NullLogger<TraceStorageEngine>.Instance, writeSegmentFormatV4: v4, indexEnabled: index);
        _engines.Add(e);
        if (load) e.LoadColdSegments();
        return e;
    }

    /// <summary>A store over one segment of the legacy format.</summary>
    public TraceStorageEngine Legacy(IList<SpanRecord> spans)
    {
        string dir = Path.Combine(_dir, "legacy");
        Directory.CreateDirectory(dir);
        SpanFormatV3Tests.WriteV2File(Path.Combine(dir, "spans-legacy.trc"), spans);
        return Engine("legacy");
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

    /// <summary>The segments' files, the oldest spans first.</summary>
    public static string[] Files(TraceStorageEngine e) =>
        [.. e.ColdSegmentsForTest.OrderBy(s => s.MinStartNano).Select(s => s.FilePath)];

    /// <summary>Holds a file so that nothing else can open it.</summary>
    public static FileStream Hold(string file) => new(file, FileMode.Open, FileAccess.Read, FileShare.None);

    /// <summary>Cuts a segment in half: its footer, and with it every index, is gone.</summary>
    public static void Damage(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Write);
        fs.SetLength(fs.Length / 2);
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
