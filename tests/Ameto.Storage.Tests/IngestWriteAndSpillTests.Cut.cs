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

    /// <summary>
    /// What a despilled block is charged to the frozen tiers for its events' own text, where a row of
    /// its pool is past the limit in force and is cut. The cut is one string for all the row's events.
    /// With the row in the live pool it is counted once, as it is made. A row the live pool does not
    /// take — a text longer than a row of it holds — was each event's own text before it was cut: it is
    /// counted for each event, and not once more for the cut.
    /// </summary>
    [Theory]
    [InlineData(6_000, 1)]    // a row the live pool takes: one string
    [InlineData(20_000, 5)]   // one it does not: counted for each of the five events
    public async Task A_despilled_blocks_cut_row_is_charged_once_or_for_each_event_by_where_the_row_is(int chars, int strings)
    {
        const int   Limit = 4096, Events = 5;
        const ulong Block = 9_000;
        string dir  = NewDir();
        var    opts = new ServerOptions
        {
            DataDirectory = dir,
            HotTier       = new HotTierOptions { MaxSizeBytes = TierBytes, FlushConcurrency = 1, SpillEnabled = true, SpillMinFreeDiskBytes = 0 },
            Ingestion     = new IngestionOptions { MaxEventMessageBytes = Limit },
        };
        string walDir = Path.Combine(dir, "wal");
        Directory.CreateDirectory(walDir);
        string row = "row {n} " + new string('r', chars);
        using (var wal = WriteAheadLog.Open(Path.Combine(walDir, $"{opts.NodeId.Value}-{Block}{StorageEngine.SpillExtension}"),
                                            opts.NodeId, new SegmentId(Block), 1 << 20))
        {
            for (int i = 0; i < Events; i++)
                Assert.True(wal.Append(T0 + i * TimeSpan.TicksPerMillisecond, LogLevel.Information, 1, row, Props(i)), $"the block took no event {i}");
        }

        var hold = new TaskCompletionSource();
        await using var engine = HeldOneSlotEngine(opts, hold);
        Assert.True(engine.FlushConcurrencyForTest.Wait(0));   // held: the block's tier is listed and charged, and waits to be written
        long charged;
        try
        {
            hold.SetResult();
            WaitFor(() => engine.FrozenTierCountForTest == 1 && engine.FrozenTextBytesForTest != 0, "the block's tier to be listed", ShortGuard);
            charged = engine.FrozenTextBytesForTest;
        }
        finally { engine.FlushConcurrencyForTest.Release(); }

        Assert.Equal(strings == 1, engine.TemplatePool.Intern(row) >= 0);   // setup: where the row is
        Assert.Equal(strings * HotTierSegment.ManagedBytesOf(EventTextCut.CutMessage(row, Limit)), charged);
        WaitFor(() => engine.SpillFilesPending == 0 && engine.DespilledEvents == Events, "the block to be despilled", ShortGuard);
        Assert.Equal(Events, engine.IngestTruncated);
        Assert.All(ReadAll(engine).Values, ev => Assert.True(ev.Template == EventTextCut.CutMessage(row, Limit), "an event of the row was not cut as the door cuts one"));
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
