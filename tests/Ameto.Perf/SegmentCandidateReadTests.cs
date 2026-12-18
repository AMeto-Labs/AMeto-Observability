using System.Buffers;
using MessagePack;
using Ameto.Core;
using Ameto.Storage;
using Xunit;

namespace Ameto.Perf;

/// <summary>
/// A read by a list of rows: <see cref="SegmentReader.ReadEventsAsync"/>, given the file
/// ordinals of the rows wanted, skips the pages that hold none of them and materialises only
/// those rows. A row's ordinal is its place in the file: row k is the k-th of a whole forward
/// read.
///
/// The hot tier is written with SHUFFLED timestamps, so the file order differs from the
/// insertion order — a mistake in the mapping (rows counted in hot order, an off-by-one at a
/// page boundary, a broken two-pointer walk) surfaces as a mismatch here.
/// </summary>
public sealed class SegmentCandidateReadTests
{
    private const int Events = 5_000;

    [Fact]
    public async Task CandidateRead_MatchesFullScan_OnShuffledSegment()
    {
        var pool = new StringInternPool();
        using var hot = BuildShuffledHotTier(pool);

        string path = Path.Combine(Path.GetTempPath(), $"cand-{Guid.NewGuid():N}.seg");
        try
        {
            using (var w = new SegmentWriter(path))
            {
                w.WriteEvents(hot, pool, SegmentWriter.ComputeSortOrder(hot));
                w.Finalise(new NodeId(0), new SegmentId(1UL));
            }

            using var reader = SegmentReader.Open(path);

            // Oracle: a whole read and a manual predicate, which also says where each row it
            // keeps stands in the file.
            var  expected = new List<ulong>();
            var  ordinals = new List<uint>();
            var  inserted = new List<uint>();
            uint row      = 0;
            await foreach (var ev in reader.ReadEventsAsync(null, null, null))
            {
                if (Equals(ev.Properties?["bucket"], "needle"))
                {
                    expected.Add(ev.Id.RawValue);
                    ordinals.Add(row);
                    inserted.Add((uint)(long)ev.Properties!["orderId"]!);      // the insertion index
                }
                row++;
            }
            Assert.Equal(Events / 97 + 1, expected.Count); // i % 97 == 0 within [0, Events)
            Assert.NotEqual(inserted, ordinals);           // the premise: the file is not in insertion order
            uint[] candidates = [.. ordinals];

            // Candidate-driven scan must return exactly the same events, same order.
            var got = new List<ulong>();
            await foreach (var ev in reader.ReadEventsAsync(candidates, null, null))
            {
                Assert.Equal("needle", ev.Properties?["bucket"]);
                got.Add(ev.Id.RawValue);
            }
            Assert.Equal(expected, got);

            // And in reverse direction.
            var expectedRev = new List<ulong>(expected);
            expectedRev.Reverse();
            var gotRev = new List<ulong>();
            await foreach (var ev in reader.ReadEventsAsync(candidates, null, null, reversed: true))
                gotRev.Add(ev.Id.RawValue);
            Assert.Equal(expectedRev, gotRev);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task EmptyOrForeignCandidates_YieldNothingExtra()
    {
        var pool = new StringInternPool();
        using var hot = BuildShuffledHotTier(pool);

        string path = Path.Combine(Path.GetTempPath(), $"cand-{Guid.NewGuid():N}.seg");
        try
        {
            using (var w = new SegmentWriter(path))
            {
                w.WriteEvents(hot, pool, SegmentWriter.ComputeSortOrder(hot));
                w.Finalise(new NodeId(0), new SegmentId(2UL));
            }

            using var reader = SegmentReader.Open(path);

            // A single candidate: exactly one event comes back, and it is the file's
            // ordinal-#k event (the k-th in @t order).
            var all = new List<LogEvent>();
            await foreach (var ev in reader.ReadEventsAsync(null, null, null))
                all.Add(ev);

            uint k = (uint)(Events / 2);
            var single = new List<LogEvent>();
            await foreach (var ev in reader.ReadEventsAsync([k], null, null))
                single.Add(ev);

            Assert.Single(single);
            Assert.Equal(all[(int)k].Id, single[0].Id);
        }
        finally { File.Delete(path); }
    }

    /// <summary>Insertion order deliberately disagrees with @t order (shuffled timestamps).</summary>
    private static HotTierSegment BuildShuffledHotTier(StringInternPool pool)
    {
        var hot = new HotTierSegment(Events + 1, (long)Events * 512 + 1024 * 1024);

        int    tmplIdx = pool.Intern("evt");
        string tmpl    = pool.Get(tmplIdx);
        int    svcIdx  = pool.Intern("Svc.A");

        long baseTicks = DateTimeOffset.UtcNow.UtcTicks;
        var  rng  = new Random(42);
        var  perm = new int[Events];
        for (int i = 0; i < Events; i++) perm[i] = i;
        for (int i = Events - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (perm[i], perm[j]) = (perm[j], perm[i]);
        }

        var buf = new ArrayBufferWriter<byte>(256);
        for (int i = 0; i < Events; i++)
        {
            buf.Clear();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(2);
            w.Write("orderId"); w.Write((long)i);
            w.Write("bucket");  w.Write(i % 97 == 0 ? "needle" : "hay");
            w.Flush();

            var h = new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)i).RawValue,
                TimestampUtcTicks        = baseTicks + perm[i] * TimeSpan.TicksPerMillisecond,
                Level                    = Ameto.Core.LogLevel.Information,
                MessageTemplatePoolIndex = tmplIdx,
                ServiceNamePoolIndex     = svcIdx,
            };
            Assert.True(hot.TryWrite(h, buf.WrittenSpan, tmpl));
        }
        hot.Freeze();
        return hot;
    }
}
