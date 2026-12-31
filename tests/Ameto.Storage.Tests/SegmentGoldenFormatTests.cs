using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using MessagePack;
using Ameto.Core;
using Xunit;
using Xunit.Abstractions;

namespace Ameto.Storage.Tests;

/// <summary>
/// A GOLDEN HASH of one segment file, written from a tier with nothing environmental in it.
///
/// <para>Every other format test in this suite compares the writer against ITSELF — two routes,
/// two orders, a round-trip through the reader — and all of them stay green through a change
/// that moves every byte in the same direction. This one compares it against a CONSTANT taken
/// from an earlier build, which is the only way "the format did not move" is a claim rather than
/// a hope. The .seg format is the on-disk contract: a segment written by one version is read by
/// every later one.</para>
///
/// <para>SCOPE: the writer's own bytes — header, block frames, every page (its header, its
/// directory with the checksums, and each column as its codec leaves it), block index, group
/// directory, footer and the counts section: <see cref="GoldenSha256"/> pins the file written
/// without that section, <see cref="GoldenWithCountsSha256"/> the file with it, and
/// <see cref="TheCountsSectionIsTheOnlyAddition"/> that nothing else differs between the two.
/// The index sections are excluded by writing with no sink, deliberately: they are built by
/// <c>Ameto.Indexing</c>, and a golden hash over them would fail for reasons that have nothing
/// to do with the writer.</para>
///
/// <para>NOT IN SCOPE, and why: zstd. The hashed files are written with every stream of a page
/// stored as it is (<c>SegmentWriter.StoresPagesUnpacked</c>). zstd promises that any build of
/// it reads what another wrote, not that two builds write the same bytes, and the library comes
/// with the runtime — so a hash over packed streams would move with a servicing update and say
/// nothing about this code. What packing adds is checked the other way round, by
/// <see cref="ThePackedFileHoldsTheSameEventsInFewerBytes"/>: the file as production writes it
/// gives back the events of the hashed one.</para>
///
/// <para>DETERMINISM is the whole value here, so the tier below contains no clock, no Guid and
/// no unseeded randomness: fixed ticks, fixed ids, arithmetic payloads, a fixed node and segment
/// id. The column codecs are integer arithmetic, and the one that handles doubles multiplies,
/// rounds and divides by table values, which IEEE 754 fixes to the bit. If this test ever becomes
/// flaky it is because something environmental crept into the tier or the writer, and that must
/// be fixed rather than the constant re-baselined.</para>
///
/// <para>If it fails after a deliberate format change: re-baseline the constants, say so in the
/// commit, and expect to bump <c>SegVersion</c> — an old reader will not understand the new
/// bytes. The exception is an addition old readers provably skip, as the counts section was for
/// v7 (a slot of the footer its readers never read): then keep the old constant for the file
/// without it, pin the new file with a second one, and prove the addition is the only
/// difference.</para>
/// </summary>
public sealed class SegmentGoldenFormatTests
{
    private readonly ITestOutputHelper _out;
    public SegmentGoldenFormatTests(ITestOutputHelper o) => _out = o;

    /// <summary>
    /// SHA-256 of the segment <see cref="BuildDeterministicTier"/> produces, without its counts
    /// section and with its pages unpacked, as written by the commit that made a block a
    /// columnar page (format v8, page format 1). It replaced the v7 constant
    /// <c>AFCF6BFB…7687CEA2</c>, which had stood since commit 677b49f: v8 changes what a block
    /// is, so no byte of the blocks was meant to survive. It must not be edited to make a failure
    /// go away.
    /// <para>Both constants moved once more with a service name of the TEST'S DATA, and not with
    /// the format: the commit touches nothing under <c>src</c>, and the same writer gives
    /// <c>357F1428…8908F1E2</c> and <c>57A965E3…2503C018</c> for the data before it.</para>
    /// </summary>
    private const string GoldenSha256 = "B0B817BB0D0212BFD9A842D97AE9CFC4453F11FA0032A6930B08101C5F3C05C6";

    /// <summary>
    /// SHA-256 of the same segment WITH its counts section. The section's own encoding did not
    /// change in v8; <see cref="TheCountsSectionIsTheOnlyAddition"/> proves everything around it
    /// is the bytes above, so this pins the section.
    /// </summary>
    private const string GoldenWithCountsSha256 = "48EBFC51883BFFCA69567BEAA517BC53621E35BBEE3E9ED6DE7B262423B11C2A";

    /// <summary>
    /// Where the hashed files cut their pages, said here and not left to the assembly's default
    /// (<c>TestPageSize</c>), which an environment variable moves: 64 KB of staged rows, so the
    /// 4,000 events make a file of several pages and the block index and the frames between them
    /// are in the hash too.
    /// </summary>
    private const int GoldenPageRows = 8_192, GoldenPageBytes = 64 * 1024;

    private static SegmentWriter Golden(string path, bool counts) => new(path)
    {
        WritesCountsSummary = counts,
        StoresPagesUnpacked = true,
        PageRows            = GoldenPageRows,
        PageBytesCut        = GoldenPageBytes,
    };

    private const int    Events   = 4_000;
    private const long   BaseTicks = 640_000_000_000_000_000L;   // a fixed instant, not a clock

    /// <summary>
    /// The file without its counts section: the header, the blocks and everything that names them.
    /// </summary>
    [Fact]
    public void TheWriterStillProducesTheGoldenBytes()
    {
        string path = Path.Combine(Path.GetTempPath(), $"Ameto-golden-{Guid.NewGuid():N}.seg");
        try
        {
            var pool = new StringInternPool();
            byte[] bytes;
            using (var hot = BuildDeterministicTier(pool))
            using (var w = Golden(path, counts: false))
            {
                w.WriteEvents(hot, pool, SegmentWriter.ComputeSortOrder(hot));
                var info = w.Finalise(new NodeId(5), new SegmentId(77UL));
                Assert.Equal((uint)Events, info.EventCount);
            }
            bytes = File.ReadAllBytes(path);

            string actual = Convert.ToHexString(SHA256.HashData(bytes));
            _out.WriteLine($"segment {bytes.Length} bytes, sha256 {actual}");

            Assert.Equal(GoldenSha256, actual);
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// The counts section (footer slot 1) is inserted before the group directory and NOTHING else
    /// moves: the bytes before it are the bytes of the file without it, the directory and block
    /// index after it are that file's shifted by its length, and the footer differs only in the
    /// offsets that shift and in slot 1.
    /// </summary>
    [Fact]
    public void TheCountsSectionIsTheOnlyAddition()
    {
        string withPath    = Path.Combine(Path.GetTempPath(), $"Ameto-golden-{Guid.NewGuid():N}.seg");
        string withoutPath = Path.Combine(Path.GetTempPath(), $"Ameto-golden-{Guid.NewGuid():N}.seg");
        try
        {
            var pool = new StringInternPool();
            SegmentInfo info;
            using (var hot = BuildDeterministicTier(pool))
            {
                using (var w = Golden(withPath, counts: true))
                {
                    w.WriteEvents(hot, pool, SegmentWriter.ComputeSortOrder(hot));
                    info = w.Finalise(new NodeId(5), new SegmentId(77UL));
                }
                using (var w = Golden(withoutPath, counts: false))
                {
                    w.WriteEvents(hot, pool, SegmentWriter.ComputeSortOrder(hot));
                    w.Finalise(new NodeId(5), new SegmentId(77UL));
                }
            }
            byte[] with    = File.ReadAllBytes(withPath);
            byte[] without = File.ReadAllBytes(withoutPath);

            static long Slot(byte[] f, int i) => BinaryPrimitives.ReadInt64LittleEndian(f.AsSpan(f.Length - 44 + i * 8));
            long section = Slot(with, 1);
            int  len     = with.Length - without.Length;
            Assert.True(len > 0);
            Assert.Equal(0, Slot(without, 1));
            Assert.Equal(Slot(without, 0), section);                 // where the directory used to start

            // Before the section: identical. After it, up to the footer: identical, shifted.
            Assert.True(with.AsSpan(0, (int)section).SequenceEqual(without.AsSpan(0, (int)section)));
            Assert.True(with.AsSpan((int)section + len, with.Length - 44 - (int)section - len)
                            .SequenceEqual(without.AsSpan((int)section, without.Length - 44 - (int)section)));

            // The footer: the shifted offsets, slot 1, and nothing else.
            Assert.Equal(Slot(without, 0) + len, Slot(with, 0));
            Assert.Equal(Slot(without, 2),       Slot(with, 2));
            Assert.Equal(Slot(without, 3) + len, Slot(with, 3));
            Assert.Equal(Slot(without, 4) + len, Slot(with, 4));
            Assert.True(with.AsSpan(with.Length - 4).SequenceEqual(without.AsSpan(without.Length - 4)));

            // And the section is the segment's summary.
            var summary = SegmentCountsSummary.Parse(with.AsSpan((int)section, len), info);
            Assert.NotNull(summary);
            Assert.Equal((uint)Events, summary!.EventCount);

            string actual = Convert.ToHexString(SHA256.HashData(with));
            _out.WriteLine($"segment with counts {with.Length} bytes, sha256 {actual}");
            Assert.Equal(GoldenWithCountsSha256, actual);
        }
        finally
        {
            File.Delete(withPath);
            File.Delete(withoutPath);
        }
    }

    /// <summary>
    /// What the two hashes leave out. The file as production writes it — its pages packed, at the
    /// flush level and at the merge level — is not the hashed file, and may not be the same bytes
    /// on the next runtime; what has to hold is that it carries the same events, every field and
    /// every byte of the properties and the exception, and that packing is worth having.
    /// </summary>
    [Theory]
    [InlineData(SegmentCompression.Fast)]
    [InlineData(SegmentCompression.High)]
    public void ThePackedFileHoldsTheSameEventsInFewerBytes(SegmentCompression compression)
    {
        string packedPath   = Path.Combine(Path.GetTempPath(), $"Ameto-golden-{Guid.NewGuid():N}.seg");
        string unpackedPath = Path.Combine(Path.GetTempPath(), $"Ameto-golden-{Guid.NewGuid():N}.seg");
        try
        {
            var pool = new StringInternPool();
            using (var hot = BuildDeterministicTier(pool))
            {
                using (var w = new SegmentWriter(packedPath, SegmentWriter.DefaultGroupPayloadBudgetBytes, compression)
                           { PageRows = GoldenPageRows, PageBytesCut = GoldenPageBytes })
                {
                    w.WriteEvents(hot, pool, SegmentWriter.ComputeSortOrder(hot));
                    w.Finalise(new NodeId(5), new SegmentId(77UL));
                }
                using (var w = Golden(unpackedPath, counts: true))
                {
                    w.WriteEvents(hot, pool, SegmentWriter.ComputeSortOrder(hot));
                    w.Finalise(new NodeId(5), new SegmentId(77UL));
                }
            }

            List<RawSegmentEvent> packed, unpacked;
            using (var r = SegmentReader.Open(packedPath))   packed   = r.ReadAllRaw(new Dictionary<string, string>());
            using (var r = SegmentReader.Open(unpackedPath)) unpacked = r.ReadAllRaw(new Dictionary<string, string>());

            Assert.Equal(Events, unpacked.Count);
            Assert.Equal(unpacked.Count, packed.Count);
            for (int i = 0; i < unpacked.Count; i++)
            {
                var e = unpacked[i];
                var a = packed[i];
                Assert.Equal(e.Id,        a.Id);
                Assert.Equal(e.TsTicks,   a.TsTicks);
                Assert.Equal(e.Level,     a.Level);
                Assert.Equal(e.TraceIdHi, a.TraceIdHi);
                Assert.Equal(e.TraceIdLo, a.TraceIdLo);
                Assert.Equal(e.SpanId,    a.SpanId);
                Assert.Equal(e.Template,  a.Template);
                Assert.Equal(e.Service,   a.Service);
                Assert.True((e.Props ?? []).AsSpan().SequenceEqual(a.Props ?? []), $"properties differ at row {i}");
                Assert.Equal(e.Props is null, a.Props is null);
                Assert.True((e.Exception?.ToBytes() ?? []).AsSpan().SequenceEqual(a.Exception?.ToBytes() ?? []),
                    $"the exception differs at row {i}");
            }

            long packedBytes = new FileInfo(packedPath).Length, unpackedBytes = new FileInfo(unpackedPath).Length;
            _out.WriteLine($"{compression}: {packedBytes} B packed, {unpackedBytes} B unpacked");
            Assert.True(packedBytes * 2 < unpackedBytes,
                $"packing at {compression} left {packedBytes} B of {unpackedBytes} B: zstd is not doing its half");
        }
        finally
        {
            File.Delete(packedPath);
            File.Delete(unpackedPath);
        }
    }

    /// <summary>
    /// A tier that is the same on every machine and every run. Deliberately varied across
    /// everything the writer encodes per row: both timestamp orders (the last tenth arrives out
    /// of order, so the sort runs rather than the identity path), several templates and service
    /// names so the memo hits and misses, every level, rows with and without trace/span ids,
    /// properties of three shapes, and exceptions with and without a stack and an inner chain.
    /// </summary>
    private static HotTierSegment BuildDeterministicTier(StringInternPool pool)
    {
        var hot = new HotTierSegment(Events + 1, (long)Events * 1024 + 1024 * 1024);

        string[] templates =
        [
            "HTTP {Method} {Route} responded {Status} in {Elapsed} ms",
            "cache {Key} miss",
            "payment {Id} settled for {Customer}",
        ];
        string?[] services = ["Ledger.API", "Ledger.Worker", null];
        int[] tmplIdx = new int[templates.Length];
        for (int t = 0; t < templates.Length; t++) tmplIdx[t] = pool.Intern(templates[t]);
        int[] svcIdx = new int[services.Length];
        for (int s = 0; s < services.Length; s++) svcIdx[s] = services[s] is null ? -1 : pool.Intern(services[s]!);

        var buf = new ArrayBufferWriter<byte>(512);
        for (int i = 0; i < Events; i++)
        {
            buf.Clear();
            var w = new MessagePackWriter(buf);
            switch (i % 3)
            {
                case 0:
                    w.WriteMapHeader(4);
                    w.Write("orderId");    w.Write((long)i);
                    w.Write("customerId"); w.Write("cust-" + (i % 97));
                    w.Write("route");      w.Write("/api/pay");
                    w.Write("duration");   w.Write((i % 400) + 0.5);
                    break;
                case 1:
                    w.WriteMapHeader(2);
                    w.Write("key");    w.Write("k:" + (i % 31));
                    w.Write("hit");    w.Write(i % 2 == 0);
                    break;
                default:
                    w.WriteMapHeader(0);     // present but empty
                    break;
            }
            w.Flush();

            ExceptionInfo? exc = (i % 5) switch
            {
                0 => new ExceptionInfo { Type = "System.TimeoutException" },
                1 => new ExceptionInfo
                {
                    Type       = "System.InvalidOperationException",
                    Message    = "payment " + (i % 211) + " could not be settled",
                    StackTrace = "   at Ameto.Wallet.Handler.Step(Int32 n)\n   at Ameto.Wallet.Handler.Run()\n",
                },
                2 => new ExceptionInfo
                {
                    Type    = "System.AggregateException",
                    Message = "one or more errors",
                    Inner   = new ExceptionInfo { Type = "System.Net.Http.HttpRequestException", Message = "refused" },
                },
                _ => null,
            };

            // The last tenth arrives out of order, so ComputeSortOrder takes its sorting route.
            long ticks = i < Events - Events / 10
                ? BaseTicks + (long)i * 10_000
                : BaseTicks + (long)(Events - i) * 10_000;

            int t2 = i % templates.Length;
            var h = new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)i).RawValue,
                TimestampUtcTicks        = ticks,
                Level                    = (LogLevel)(i % 6),
                MessageTemplatePoolIndex = tmplIdx[t2],
                ServiceNamePoolIndex     = svcIdx[i % services.Length],
                TraceIdHi                = i % 4 == 0 ? 0UL : (ulong)i * 0x9E3779B97F4A7C15UL,
                TraceIdLo                = i % 4 == 0 ? 0UL : (ulong)i * 0xBF58476D1CE4E5B9UL,
                SpanId                   = i % 3 == 0 ? 0UL : (ulong)i * 0x94D049BB133111EBUL,
            };
            Assert.True(hot.TryWrite(h, buf.WrittenSpan, pool.Get(tmplIdx[t2]), exc?.ToBytes()));
        }
        hot.Freeze();
        return hot;
    }
}
