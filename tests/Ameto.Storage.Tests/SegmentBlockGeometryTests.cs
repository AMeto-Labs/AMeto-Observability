using Ameto.Core;
using Xunit;

namespace Ameto.Storage.Tests;

/// <summary>
/// What one row is counted as before it holds anything.
///
/// <para><see cref="SegmentWriter.FixedRowCostBytes"/> is the base of the count a page is cut
/// by and a group's budget is spent in, and the unit <c>SegmentInfo.UncompressedBytes</c> is
/// kept in: the fixed columns of a row and one offset in each of its four string columns, as
/// the block before v8 laid them out. Since v8 a block is a columnar page and stores a row in
/// far less, so these are not bytes of the file; they are what the writer reckons, and every
/// budget tuned in them — a page's cut, a group's payload, the merge planner's sizes — moves
/// if the count does. What a row weighs in a page is measured by <c>Ameto.Perf pages</c>.</para>
/// </summary>
public sealed class SegmentBlockGeometryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-geometry-" + Guid.NewGuid().ToString("N"));
    private readonly long   _base = new DateTimeOffset(2026, 8, 3, 9, 0, 0, TimeSpan.Zero).UtcTicks;

    public SegmentBlockGeometryTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>
    /// The thinnest row the format can express — a one-character template, no service name, no
    /// properties, no exception, no trace — is counted as the fixed columns (@t 8, @l 1, @i 8,
    /// trace 16, span 8) and one uint32 offset in each of the four string columns, and its one
    /// character: 58, to the byte, for every row written. The number is stated here and not
    /// only read off the constant, because a change of it is a change of every budget above.
    /// </summary>
    [Fact]
    public void TheThinnestRowIsCountedAsTheFixedCostAndItsContent()
    {
        var (bytes, events) = WriteThinnestPossible(20_000);

        Assert.Equal(20_000, events);
        Assert.Equal(57, SegmentWriter.FixedRowCostBytes);
        Assert.Equal(events * 58, bytes);
    }

    /// <summary>Writes the thinnest rows the format can express and returns the segment's total
    /// uncompressed bytes and event count.</summary>
    private (long UncompressedBytes, long Events) WriteThinnestPossible(int events)
    {
        var pool = new StringInternPool();
        using var hot = new HotTierSegment(events + 1, (long)events * 256 + (8L << 20));
        int tmplIdx = pool.Intern("x");

        for (int i = 0; i < events; i++)
        {
            var h = new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)i).RawValue,
                TimestampUtcTicks        = _base + i * TimeSpan.TicksPerMillisecond,
                Level                    = LogLevel.Information,
                MessageTemplatePoolIndex = tmplIdx,
                ServiceNamePoolIndex     = -1,
            };
            if (!hot.TryWrite(h, default, null, null)) break;
        }
        hot.Freeze();

        string path = Path.Combine(_dir, "thin.seg");
        using var writer = new SegmentWriter(path);
        writer.WriteEvents(hot, pool, SegmentWriter.ComputeSortOrder(hot));
        var info = writer.Finalise(new NodeId(0), new SegmentId(1UL));
        return (info.UncompressedBytes, info.EventCount);
    }
}
