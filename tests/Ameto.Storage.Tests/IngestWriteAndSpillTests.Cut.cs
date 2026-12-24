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

    /// <summary>
    /// Events cut at the door while every flush slot is busy are spilled as they were cut: a template
    /// of the pool, cut, is the event's own text in the spill file, and the despill, finding both texts
    /// within their limits, neither cuts them again nor counts them again. Two cuts, counted as they
    /// were spilled, are two when the block is in the segments.
    /// </summary>
    [Fact]
    public async Task Events_cut_at_the_door_are_spilled_cut_and_despilled_without_a_second_cut()
    {
        const int Limit = 4096;
        var opts = new ServerOptions
        {
            DataDirectory = NewDir(),
            HotTier       = new HotTierOptions { MaxSizeBytes = TierBytes, FlushConcurrency = 1, SpillEnabled = true, SpillMinFreeDiskBytes = 0 },
            Ingestion     = new IngestionOptions { MaxEventMessageBytes = Limit, MaxEventExceptionBytes = Limit },
        };
        var    engine   = OneSlotEngine(opts);
        var    gate     = HoldFirstFlush(engine);
        string longTmpl = new string('é', 3000) + " {n}";   // 6 004 UTF-8 bytes, a row of the pool
        int    longIdx  = engine.TemplatePool.Intern(longTmpl);
        Assert.True(longIdx >= 0);
        const int First = 2 * TierEvents;                      // after A and B, in the tiers
        try
        {
            using (var tiers = Batch(engine, 0, First))
                Assert.Equal(new LogBatchWriteResult(First, 0, 0), await engine.WriteBatchAsync(tiers, HangGuard));
            using (var spilled = new LogWriteBatch())
            {
                spilled.Add(new LogEventHeader
                {
                    TimestampUtcTicks = T0 + First * TimeSpan.TicksPerMillisecond, Level = LogLevel.Information,
                    MessageTemplatePoolIndex = longIdx, ServiceNamePoolIndex = -1,
                }, Props(First), longTmpl, exception: null);
                spilled.Add(new LogEventHeader
                {
                    TimestampUtcTicks = T0 + (First + 1) * TimeSpan.TicksPerMillisecond, Level = LogLevel.Error,
                    MessageTemplatePoolIndex = engine.TemplatePool.Intern("event {n}"), ServiceNamePoolIndex = -1,
                }, Props(First + 1), "event {n}", LongException(6000));
                Assert.Equal(new LogBatchWriteResult(2, 0, 0), await engine.WriteBatchAsync(spilled, HangGuard));
            }
            Assert.Equal(2, engine.SpilledEvents);
            Assert.Equal(2, engine.IngestTruncated);

            gate.Set();
            WaitFor(() => !engine.IsSpilling && engine.SpillFilesPending == 0 && engine.DespilledEvents == 2,
                    "the spill to end and its block to be despilled");

            Assert.Equal(2, engine.IngestTruncated);
            var events = ReadAll(engine);
            Assert.Equal(EventTextCut.CutMessage(longTmpl, Limit), events[First].Template);
            var stack = events[First + 1].Exception?.StackTrace;
            Assert.NotNull(stack);
            Assert.Equal(1, stack.Split("[truncated by Ameto server").Length - 1);
            Assert.EndsWith("limit Ingestion.MaxEventExceptionBytes]", stack);
            Assert.Equal("System.InvalidOperationException", events[First + 1].Exception!.Type);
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
