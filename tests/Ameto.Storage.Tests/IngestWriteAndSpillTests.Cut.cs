using System.Buffers;
using MessagePack;
using Ameto.Core;

namespace Ameto.Storage.Tests;

/// <summary>
/// An event whose text is cut at the engine's door (a message template or an exception past its
/// limit) under a tier that has no room: it is counted as cut when it is written, not each time
/// the write is tried.
/// </summary>
public sealed partial class IngestWriteAndSpillTests
{
    /// <summary>
    /// The flush is held behind and there is no spill: tier A is being written, tier B takes its
    /// fill of ordinary events, and the event after them — its exception past the limit — finds no
    /// room, waits for it, is tried again and is given up. It was cut twice and written neither
    /// time: nothing is counted. With the flush let go the same event is written, and counted once.
    /// </summary>
    [Fact]
    public async Task An_event_cut_at_the_door_is_counted_when_it_is_written_not_when_it_is_tried()
    {
        var opts = new ServerOptions
        {
            DataDirectory = NewDir(),
            HotTier       = new HotTierOptions { MaxSizeBytes = TierBytes, FlushConcurrency = 1, SpillEnabled = false, SpillMinFreeDiskBytes = 0 },
            Ingestion     = new IngestionOptions { MaxEventExceptionBytes = 4096 },
        };
        var engine = OneSlotEngine(opts);
        var gate   = HoldFirstFlush(engine);
        try
        {
            using (var a = Batch(engine, 0, TierEvents))
                Assert.Equal(new LogBatchWriteResult(TierEvents, 0, 0), await engine.WriteBatchAsync(a, HangGuard));
            WaitFor(() => engine.LiveHotTier.Count == 0 && engine.HeavyPhasesInFlight == 1, "tier A to be swapped and held");

            var header = new LogEventHeader
            {
                TimestampUtcTicks        = T0 + 2L * TierEvents * TimeSpan.TicksPerMillisecond,
                Level                    = LogLevel.Error,
                MessageTemplatePoolIndex = engine.TemplatePool.Intern("event {n}"),
                ServiceNamePoolIndex     = engine.TemplatePool.Intern("spill.svc"),
            };
            byte[] props = Props(2L * TierEvents), exception = LongException(6000);

            using (var b = Batch(engine, TierEvents, TierEvents))
            {
                b.Add(header, props, "event {n}", exception);
                var r = await engine.WriteBatchAsync(b, TimeSpan.FromMilliseconds(200));

                Assert.Equal(new LogBatchWriteResult(TierEvents, 0, 1), r);
                Assert.True(engine.IngestRoomWaits > 0, "the write did not wait for room");
                Assert.Equal(0, engine.IngestTruncated);
            }

            gate.Set();
            using var c = new LogWriteBatch();
            c.Add(header, props, "event {n}", exception);
            Assert.Equal(new LogBatchWriteResult(1, 0, 0), await engine.WriteBatchAsync(c, HangGuard));
            Assert.Equal(1, engine.IngestTruncated);
        }
        finally
        {
            gate.Set();
            await engine.DisposeAsync();
        }
    }

    /// <summary>An exception as it is stored — a map of its type and its stack — of about <paramref name="bytes"/>.</summary>
    private static byte[] LongException(int bytes)
    {
        var buf = new ArrayBufferWriter<byte>(bytes + 64);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(2);
        w.Write("type"); w.Write("System.InvalidOperationException");
        w.Write("stk");  w.Write(new string('s', bytes));
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }
}
