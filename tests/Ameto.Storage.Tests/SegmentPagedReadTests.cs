using System.Buffers;
using Ameto.Core;
using Ameto.Storage.Columnar;
using Ameto.Testing;
using MessagePack;
using Xunit;

namespace Ameto.Storage.Tests;

/// <summary>
/// WHAT A READ OF A V8 SEGMENT BUILDS, AND WHAT IT REFUSES.
///
/// <para>Since v8 a block is a columnar page: in production half a megabyte of staged rows, a
/// thousand events or more, where the block before it held a hundred or two. A read that built
/// every row of every page it opened would pay a page of events for a window that wants ten of
/// them, so a page's rows are built ONE AT A TIME, as the walk asks for them, and only the rows
/// inside the window — which the timestamp column says before any other column is unpacked.</para>
///
/// <para>None of that shows in what a read returns: the caller checks the window again, and a
/// read that built the whole page would hand back the same events. So the first half of this
/// class asserts the counters — <see cref="SegmentReader.RowsMaterialised"/> and
/// <see cref="SegmentReader.BlocksDecoded"/>, process-wide, which is why this depends on the
/// assembly's <c>DisableTestParallelization</c> (see AssemblyInfo.cs).</para>
///
/// <para>The second half is the page's edges as a file has them: a page cut at the format's own
/// limit reads back whatever this build's default is, a frame that claims more than the limit is
/// a torn frame, and a page with a damaged byte is reported as the block it is, by every read.</para>
/// </summary>
public sealed class SegmentPagedReadTests : IDisposable
{
    private const int Rows = 3_000;

    private static readonly long Origin = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-pagedread-" + Guid.NewGuid().ToString("N"));

    public SegmentPagedReadTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => TestDataDirectory.Delete(_dir);

    private static DateTimeOffset At(int row) => new(Origin + row * TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
    private static int RowOf(LogEvent ev) => checked((int)((ev.Timestamp.UtcTicks - Origin) / TimeSpan.TicksPerMillisecond));

    // ── What a read builds ───────────────────────────────────────────────────

    /// <summary>
    /// A window that begins inside one page and ends inside another: the pages wholly outside it
    /// are not opened, and of the two it cuts through only the rows inside it are built.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWindowBuildsOnlyTheRowsInsideIt(bool reversed)
    {
        string path = Write("window.seg", Rows);
        using var reader = SegmentReader.Open(path);
        Assert.True(reader.BlockCount >= 4, $"{reader.BlockCount} page(s): the window needs a page on each side of it and two to cut through");

        // Neither edge on a page's first or last row.
        int first = (int)reader.FirstOrdinalOfBlock(1) + 7;
        int last  = (int)reader.FirstOrdinalOfBlock(reader.BlockCount - 1) - 9;

        long made = SegmentReader.RowsMaterialised, opened = SegmentReader.BlocksDecoded;
        var got = new List<int>();
        await foreach (var ev in reader.ReadEventsAsync(null, At(first), At(last), reversed)) got.Add(RowOf(ev));

        var want = Enumerable.Range(first, last - first + 1);
        Assert.Equal(reversed ? want.Reverse() : want, got);

        Assert.Equal(reader.BlockCount - 2, SegmentReader.BlocksDecoded - opened);
        Assert.Equal(got.Count, SegmentReader.RowsMaterialised - made);
    }

    /// <summary>
    /// A caller that takes ten events and leaves has had ten built, not the page they came from —
    /// and the reader it left in the middle of a page reads the whole file afterwards.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReadThatStopsEarlyBuildsOnlyWhatItTook(bool reversed)
    {
        string path = Write("early.seg", Rows);
        using var reader = SegmentReader.Open(path);
        Assert.True(reader.FirstOrdinalOfBlock(1) > 20 && Rows - reader.FirstOrdinalOfBlock(reader.BlockCount - 1) > 20,
            "the first page or the last is shorter than what the read takes");

        long made = SegmentReader.RowsMaterialised, opened = SegmentReader.BlocksDecoded;
        var got = new List<int>();
        await foreach (var ev in reader.ReadEventsAsync(null, null, null, reversed))
        {
            got.Add(RowOf(ev));
            if (got.Count == 10) break;
        }

        Assert.Equal(reversed ? Enumerable.Range(Rows - 10, 10).Reverse() : Enumerable.Range(0, 10), got);
        Assert.Equal(1, SegmentReader.BlocksDecoded - opened);
        Assert.Equal(10, SegmentReader.RowsMaterialised - made);

        var all = new List<int>();
        await foreach (var ev in reader.ReadEventsAsync(null, null, null, reversed)) all.Add(RowOf(ev));
        Assert.Equal(reversed ? Enumerable.Range(0, Rows).Reverse() : Enumerable.Range(0, Rows), all);
    }

    /// <summary>
    /// Rows the index names are the rows built: a page that holds none of them is not opened, and
    /// a row named twice is built once.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANamedRowIsBuiltOnce_AndNoOtherRowOfItsPageIs(bool reversed)
    {
        string path = Write("named.seg", Rows);
        using var reader = SegmentReader.Open(path);
        Assert.True(reader.BlockCount >= 4, $"{reader.BlockCount} page(s): the candidates need a page that holds none of them");

        uint inThird = reader.FirstOrdinalOfBlock(2) + 1;
        uint[] named = [3, 3, 50, inThird, inThird, Rows - 1];

        long made = SegmentReader.RowsMaterialised, opened = SegmentReader.BlocksDecoded;
        var got = new List<int>();
        await foreach (var ev in reader.ReadEventsAsync(named, null, null, reversed)) got.Add(RowOf(ev));

        int[] want = [3, 50, (int)inThird, Rows - 1];
        Assert.Equal(reversed ? want.Reverse() : want, got);
        Assert.Equal(3, SegmentReader.BlocksDecoded - opened);     // the first page, the third and the last
        Assert.Equal(want.Length, SegmentReader.RowsMaterialised - made);
    }

    // ── A page's edges, as a file has them ───────────────────────────────────

    /// <summary>
    /// What a reader holds a page's frame to is the FORMAT's limit, not the size this build writes
    /// by default: a file cut at the limit reads back, every property byte for byte, and a frame
    /// that says its page stands for more than the limit allows is a torn frame.
    /// </summary>
    [Fact]
    public async Task APageCutAtTheFormatsLimitReadsBack_AndAFrameThatSaysMoreIsRefused()
    {
        const int Fat = 1_600, BlobChars = 4_000;
        string path = Write("limit.seg", Fat, BlobChars, pageRows: int.MaxValue, pageBytes: SegmentWriter.MaxPageBytes);

        long firstBlock;
        using (var reader = SegmentReader.Open(path))
        {
            int staged = reader.StagedBytesOfBlock(0);
            Assert.True(reader.BlockCount >= 2, "the fixture fits one page: nothing was cut at the limit");
            Assert.InRange(staged, SegmentWriter.MaxPageBytes - 2 * BlobChars, SegmentWriter.MaxPageBytes);
            Assert.True(staged > PageBuilder.DefaultMaxBytes, "the limit is no larger than the default: this proves nothing");

            int row = 0;
            await foreach (var ev in reader.ReadEventsAsync(null, null, null))
            {
                Assert.Equal(row, RowOf(ev));
                Assert.True(Props(row, BlobChars).AsSpan().SequenceEqual(ev.RawProperties.Span), $"properties differ at row {row}");
                row++;
            }
            Assert.Equal(Fat, row);
            firstBlock = BlockOffsets(path)[0];
        }

        // The most a frame may say its page stands for: the largest cut and twice the largest
        // row a hot tier holds. That much still reads; one byte more is a torn frame.
        long most = SegmentWriter.MaxPageBytes + 2 * HotTierSegment.ChunkPayloadBytes;
        Patch(path, firstBlock, BitConverter.GetBytes(checked((int)most)));
        using (var atTheLimit = SegmentReader.Open(path))
            await foreach (var _ in atTheLimit.ReadEventsAsync(null, null, null)) { }

        Patch(path, firstBlock, BitConverter.GetBytes(checked((int)most + 1)));
        var torn = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            using var reader = SegmentReader.Open(path);
            await foreach (var _ in reader.ReadEventsAsync(null, null, null)) { }
        });
        Assert.Contains("torn block frame", torn.Message);
    }

    /// <summary>
    /// A page with one byte changed is refused by every read that gets to it, as the block it is
    /// in the file it is in — and the pages before it are read first, since a read opens a page
    /// when it gets there and not before.
    /// </summary>
    [Theory]
    [InlineData(9)]      // in the page's header
    [InlineData(-5)]     // in its last stream
    public async Task ADamagedPageIsRefusedAsItsBlock_ByEveryRead(int at)
    {
        string path = Write($"damaged{at}.seg", Rows);
        long[] blocks = BlockOffsets(path);
        Assert.True(blocks.Length >= 3, $"{blocks.Length} page(s): the damaged one needs a whole page before it");

        int beforeIt;
        using (var reader = SegmentReader.Open(path)) beforeIt = (int)reader.FirstOrdinalOfBlock(1);

        long frame      = blocks[1];
        int  pageLength = BitConverter.ToInt32(ReadAt(path, frame + 4, 4));
        long where      = frame + 8 + (at >= 0 ? at : pageLength + at);
        byte was        = ReadAt(path, where, 1)[0];
        Patch(path, where, [(byte)(was ^ 0x40)]);

        // The events, one at a time.
        var got = new List<int>();
        var byRow = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            using var reader = SegmentReader.Open(path);
            await foreach (var ev in reader.ReadEventsAsync(null, null, null)) got.Add(RowOf(ev));
        });
        Assert.Contains($"Block at {frame} in {path}", byRow.Message);
        Assert.Equal(Enumerable.Range(0, beforeIt), got);

        // The whole file, as the merge tests' oracle reads it.
        var whole = Assert.Throws<InvalidDataException>(() =>
        {
            using var reader = SegmentReader.Open(path);
            reader.ReadAllRaw(new Dictionary<string, string>());
        });
        Assert.Contains($"Block at {frame} in {path}", whole.Message);

        // And a merge's cursor.
        int read = 0;
        var byCursor = Assert.Throws<InvalidDataException>(() =>
        {
            using var source = MergingSegmentEventSource.Open([path]);
            while (source.TryReadNext(out _)) read++;
        });
        Assert.Contains($"Block 1 of {path}", byCursor.Message);
        Assert.Equal(beforeIt, read);
    }

    // ── Pages a plan names ───────────────────────────────────────────────────

    private sealed class PagesOfTheGroup(ulong[] pages) : ISegmentGroupPlan
    {
        public GroupRead Read(int group) => group == 0 ? GroupRead.OnlyPages(pages) : GroupRead.Skip;
    }

    /// <summary>
    /// A plan that names pages — what an index of page granularity gives — has every row of those
    /// pages read and no other page opened: not decoded, and not counted as read.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APlanThatNamesPagesOpensThosePagesOnly(bool reversed)
    {
        string path = Write("pages.seg", Rows);
        using var reader = SegmentReader.Open(path);
        int blocks = reader.BlockCount;
        Assert.True(blocks >= 5, $"{blocks} page(s)");
        Assert.True(reader.GroupsCoverBlocks);
        Assert.Equal(1, reader.Groups.Length);

        int[] named = [1, 3, blocks - 1];
        var bits = new ulong[(blocks + 63) >> 6];
        foreach (int b in named) bits[b >> 6] |= 1UL << (b & 63);

        var want = new List<int>();
        foreach (int b in named)
        {
            int first = (int)reader.FirstOrdinalOfBlock(b);
            int end   = b + 1 < blocks ? (int)reader.FirstOrdinalOfBlock(b + 1) : Rows;
            for (int row = first; row < end; row++) want.Add(row);
        }
        if (reversed) want.Reverse();

        long opened = SegmentReader.BlocksDecoded, leftOut = SegmentReader.PagesLeftOut;
        var got = new List<int>();
        await foreach (var ev in reader.ReadGroupsAsync(new PagesOfTheGroup(bits), null, null, reversed)) got.Add(RowOf(ev));

        Assert.Equal(want, got);
        Assert.Equal(named.Length, SegmentReader.BlocksDecoded - opened);
        Assert.Equal(blocks - named.Length, SegmentReader.PagesLeftOut - leftOut);
    }

    /// <summary>A set that names no page reads nothing, and one too short for the group leaves out the pages past its end.</summary>
    [Fact]
    public async Task APageSetNamesOnlyWhatItReaches()
    {
        string path = Write("short.seg", Rows, pageRows: 40);
        using var reader = SegmentReader.Open(path);
        int blocks = reader.BlockCount;
        Assert.True(blocks > 64, $"{blocks} page(s): the set below must be shorter than the group");

        var none = new List<int>();
        await foreach (var ev in reader.ReadGroupsAsync(new PagesOfTheGroup(new ulong[(blocks + 63) >> 6]), null, null)) none.Add(RowOf(ev));
        Assert.Empty(none);

        // One word: pages 0..63 can be named, and of them the first and the last are.
        var got = new List<int>();
        await foreach (var ev in reader.ReadGroupsAsync(new PagesOfTheGroup([1UL | 1UL << 63]), null, null)) got.Add(RowOf(ev));
        int afterFirst = (int)reader.FirstOrdinalOfBlock(1), last = (int)reader.FirstOrdinalOfBlock(63), afterLast = (int)reader.FirstOrdinalOfBlock(64);
        Assert.Equal(Enumerable.Range(0, afterFirst).Concat(Enumerable.Range(last, afterLast - last)), got);

        Assert.False(GroupRead.Skip.Opens(0));
        Assert.True(GroupRead.Whole.Opens(1_000_000));
        Assert.True(GroupRead.Only(new uint[] { 5 }).Opens(3));
    }

    // ── Fixture ──────────────────────────────────────────────────────────────

    private static byte[] Props(int row, int blobChars)
    {
        var buf = new ArrayBufferWriter<byte>(blobChars + 64);
        var w   = new MessagePackWriter(buf);
        w.WriteMapHeader(2);
        w.Write("n");    w.Write((long)row);
        // Differs from row to row along its whole length, so that a page of these is not one
        // repeated string a dictionary stores once.
        w.Write("blob"); w.Write(string.Create(blobChars, row, static (span, seed) =>
        {
            var rng = new Random(seed);
            for (int i = 0; i < span.Length; i++) span[i] = (char)('a' + rng.Next(26));
        }));
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    /// <summary>
    /// <paramref name="rows"/> events a millisecond apart, row i at <see cref="At"/>(i), written
    /// with the assembly's page geometry (see <c>TestPageSize</c>) unless one is given.
    /// </summary>
    private string Write(string name, int rows, int blobChars = 48, int? pageRows = null, int? pageBytes = null)
    {
        var pool = new StringInternPool();
        int tmpl = pool.Intern("Row {n} of the fixture");
        int svc  = pool.Intern("Svc.Paged");

        using var hot = new HotTierSegment(rows + 1, (long)rows * (blobChars + 256) + (1 << 20));
        for (int i = 0; i < rows; i++)
        {
            var h = new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)i).RawValue,
                TimestampUtcTicks        = At(i).UtcTicks,
                Level                    = LogLevel.Information,
                MessageTemplatePoolIndex = tmpl,
                ServiceNamePoolIndex     = svc,
            };
            Assert.True(hot.TryWrite(h, Props(i, blobChars)));
        }
        hot.Freeze();

        string path = Path.Combine(_dir, name);
        using var writer = pageRows is null && pageBytes is null
            ? new SegmentWriter(path)
            : new SegmentWriter(path)
              {
                  PageRows     = pageRows  ?? SegmentWriter.DefaultPageRows,
                  PageBytesCut = pageBytes ?? SegmentWriter.DefaultPageBytesCut,
              };
        writer.WriteEvents(hot, pool, SegmentWriter.ComputeSortOrder(hot));
        writer.Finalise(new NodeId(0), new SegmentId(7UL));
        return path;
    }

    /// <summary>Where each block's frame begins, read from the file's own block index.</summary>
    private static long[] BlockOffsets(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var br = new BinaryReader(fs);
        fs.Seek(-44, SeekOrigin.End);                       // the footer: three offsets, then the block index's
        br.ReadInt64(); br.ReadInt64(); br.ReadInt64();
        fs.Seek(br.ReadInt64(), SeekOrigin.Begin);

        var offsets = new long[br.ReadUInt32()];
        for (int i = 0; i < offsets.Length; i++)
        {
            offsets[i] = br.ReadInt64();
            br.ReadInt64();                                 // the block's first timestamp
            br.ReadUInt32();                                // and its first row's ordinal
        }
        return offsets;
    }

    private static byte[] ReadAt(string path, long offset, int count)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        fs.Seek(offset, SeekOrigin.Begin);
        var bytes = new byte[count];
        fs.ReadExactly(bytes);
        return bytes;
    }

    private static void Patch(string path, long offset, ReadOnlySpan<byte> bytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
        fs.Seek(offset, SeekOrigin.Begin);
        fs.Write(bytes);
    }
}
