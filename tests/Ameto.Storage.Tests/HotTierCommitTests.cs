using Ameto.Core;
using Ameto.Storage;

namespace Ameto.Storage.Tests;

/// <summary>
/// What a hot tier costs the process before it is full. Its chunks and exception blocks are address
/// ranges committed step by step as the events arrive: taken whole, a tier of one event was charged
/// 9 MB, and 17 MB when that event had an exception.
/// </summary>
public sealed class HotTierCommitTests
{
    private const long MB = 1024 * 1024;

    [Fact]
    public void A_tier_is_charged_for_what_its_events_reached()
    {
        if (!OperatingSystem.IsWindows()) return;   // elsewhere the pages are lazy by themselves and nobody counts them

        using var tier = new HotTierSegment(HotTierSegment.EventCapacityFor(64 * MB), 64 * MB);
        Assert.Equal(0, tier.CommittedBytes);

        byte[] payload = Payload(0, 400), exception = Payload(1, 3000);
        for (int i = 0; i < 100; i++) Assert.True(tier.TryWrite(Header(i), payload, "t", exception));
        long few = tier.CommittedBytes;
        Assert.True(few <= 2 * MB, $"100 events with an exception each are charged {few / 1024:N0} KB");
        Assert.Equal(17 * MB, tier.AllocatedBytes);

        // And no more than a step past what they need, however many there are.
        for (int i = 100; i < 12_000; i++) Assert.True(tier.TryWrite(Header(i), payload));
        long needed = HotTierSegment.ChunkEventCapacity * (long)LogEventHeader.SizeOf + 12_000L * payload.Length + 100L * exception.Length;
        Assert.InRange(tier.CommittedBytes, needed, needed + 2 * HotTierSegment.CommitStepBytes);
    }

    [Fact]
    public void Events_written_across_the_steps_and_chunks_read_back()
    {
        using var tier = new HotTierSegment(3 * HotTierSegment.ChunkEventCapacity, 64 * MB);
        int n = 2 * HotTierSegment.ChunkEventCapacity + 500;
        for (int i = 0; i < n; i++)
            Assert.True(tier.TryWrite(Header(i), Payload(i, 200 + i % 300), null, i % 50 == 0 ? Payload(i, 20_000) : default));

        for (int i = 0; i < n; i++)
        {
            Assert.Equal(i, tier.GetHeader(i).TimestampUtcTicks);
            Assert.True(tier.GetPropertiesPayload(i).SequenceEqual(Payload(i, 200 + i % 300)), $"event {i} reads back other properties");
            if (i % 50 == 0) Assert.True(tier.GetExceptionPayload(i).SequenceEqual(Payload(i, 20_000)), $"event {i} reads back another exception");
        }
    }

    /// <summary>
    /// The machine out of memory to commit: a write that stored nothing, as one whose chunk could not be
    /// allocated is, and the same event taken once there is memory again.
    /// </summary>
    [Fact]
    public void A_write_whose_memory_cannot_be_committed_stores_nothing_and_is_taken_later()
    {
        using var tier = new HotTierSegment(64, 64 * MB);
        byte[] small = Payload(7, 1000), large = Payload(8, 2 * HotTierSegment.CommitStepBytes);
        Assert.True(tier.TryWrite(Header(0), small));

        var memory = tier.ChunkMemoryForTest(0);
        long mark = HotTierSegment.ChunkEventCapacity * (long)LogEventHeader.SizeOf + HotTierSegment.CommitStepBytes;
        memory.SimulateCommitFailure(true, plainHighWaterMark: (nuint)mark);
        Assert.Throws<OutOfMemoryException>(() => tier.TryWrite(Header(1), large, "the failed write's {n}"));
        Assert.Equal(1, tier.Count);
        Assert.True(tier.TryWrite(Header(1), small), "an event that fits what is committed was refused");
        Assert.Null(tier.GetTemplate(1));

        memory.SimulateCommitFailure(false);
        Assert.True(tier.TryWrite(Header(2), large));
        Assert.Equal(3, tier.Count);
        Assert.True(tier.GetPropertiesPayload(0).SequenceEqual(small));
        Assert.True(tier.GetPropertiesPayload(1).SequenceEqual(small));
        Assert.True(tier.GetPropertiesPayload(2).SequenceEqual(large));
    }

    private static LogEventHeader Header(int i) => new() { Id = (ulong)i, TimestampUtcTicks = i, ServiceNamePoolIndex = -1 };

    private static byte[] Payload(int seed, int length)
    {
        var bytes = new byte[length];
        for (int i = 0; i < length; i++) bytes[i] = (byte)(seed * 31 + i);
        return bytes;
    }
}
