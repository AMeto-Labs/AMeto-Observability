using System.Buffers;
using MessagePack;
using Ameto.Core;
using Ameto.Storage;
using Xunit;
using Xunit.Abstractions;

namespace Ameto.Perf;

/// <summary>
/// What a row costs a read that never looks at its exception: the row is built, and the tree of
/// its exception is not — that is decoded when it is first asked for.
/// </summary>
public sealed class ExceptionDeferredDecodeProbe
{
    private readonly ITestOutputHelper _out;
    public ExceptionDeferredDecodeProbe(ITestOutputHelper o) => _out = o;

    /// <summary>
    /// An Error segment, where every row carries a stack trace and a template drawn from a small
    /// vocabulary, read by a filter that rejects most of what it is handed. What a REJECTED row
    /// costs is the whole question — so the measurement reads the rows without ever touching
    /// <c>Exception</c>, which is what an evaluator does for any predicate that is not about the
    /// exception.
    /// </summary>
    [Fact]
    public async Task ARowNotAskedForItsException_DoesNotPayForItsTree()
    {
        string path = Path.Combine(Path.GetTempPath(), $"cand-exc-{Guid.NewGuid():N}.seg");
        try
        {
            BuildExceptionSegment(path);
            using var reader = SegmentReader.Open(path);

            await DrainAsync(reader);                       // warm (JIT + ArrayPool)
            await DrainDecodingExceptionsAsync(reader);

            long scanned  = await MeasureAsync(reader);
            long decoded  = await MeasureDecodingAsync(reader);

            _out.WriteLine($"events={ExcEvents} exception-bearing rows, {Templates} distinct templates");
            _out.WriteLine($"scan, exception untouched : {scanned / 1024.0:F1} KB  ({scanned / (double)ExcEvents:F0} B/row)");
            _out.WriteLine($"scan + decode every one   : {decoded / 1024.0:F1} KB  ({decoded / (double)ExcEvents:F0} B/row)");
            _out.WriteLine($"deferred                  : {(decoded - scanned) / 1024.0:F1} KB  ({(double)decoded / scanned:F1}x)");

            // A row the filter will reject must not pay for the tree it never reads.
            Assert.True(scanned * 2 < decoded,
                $"the exception tree is not being deferred: untouched={scanned} B, decoded={decoded} B");
        }
        finally { File.Delete(path); }
    }

    private static async Task<long> MeasureDecodingAsync(SegmentReader reader)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        await DrainDecodingExceptionsAsync(reader);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static async Task DrainDecodingExceptionsAsync(SegmentReader reader)
    {
        await foreach (var ev in reader.ReadEventsAsync(null, null))
            _ = ev.Exception?.Type;
    }

    private const int ExcEvents = 4_000;
    private const int Templates = 20;

    private static void BuildExceptionSegment(string path)
    {
        var pool   = new StringInternPool();
        int svcIdx = pool.Intern("Billing.Api");

        var tmplIdx = new int[Templates];
        for (int t = 0; t < Templates; t++) tmplIdx[t] = pool.Intern($"order {{OrderId}} failed at stage {t}");

        using var hot = new HotTierSegment(ExcEvents + 1, (long)ExcEvents * 4096 + (1 << 20));
        long baseTicks = DateTimeOffset.UtcNow.UtcTicks;

        var buf = new ArrayBufferWriter<byte>(256);
        for (int i = 0; i < ExcEvents; i++)
        {
            buf.Clear();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(1);
            w.Write("orderId"); w.Write((long)i);
            w.Flush();

            int t = i % Templates;
            var exc = new ExceptionInfo
            {
                Type       = "System.InvalidOperationException",
                Message    = "order could not be settled",
                StackTrace = string.Join('\n', Enumerable.Repeat(
                    "   at Billing.Api.Orders.SettleAsync(OrderId id) in /src/Orders.cs:line 118", 14)),
                Inner      = new ExceptionInfo { Type = "System.FormatException", Message = "bad amount" },
            };

            var h = new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)i).RawValue,
                TimestampUtcTicks        = baseTicks + i,
                Level                    = Ameto.Core.LogLevel.Error,
                MessageTemplatePoolIndex = tmplIdx[t],
                ServiceNamePoolIndex     = svcIdx,
                HasException             = true,
            };
            Assert.True(hot.TryWrite(h, buf.WrittenSpan, pool.Get(tmplIdx[t]), exc.ToBytes()));
        }
        hot.Freeze();

        var order = SegmentWriter.ComputeSortOrder(hot);
        using var sw = new SegmentWriter(path);
        sw.WriteEvents(hot, pool, order);
        sw.Finalise(new NodeId(0), new SegmentId(7UL));
    }

    private static async Task<long> MeasureAsync(SegmentReader reader)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        await DrainAsync(reader);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static async Task DrainAsync(SegmentReader reader)
    {
        await foreach (var _ in reader.ReadEventsAsync(null, null)) { }
    }
}
