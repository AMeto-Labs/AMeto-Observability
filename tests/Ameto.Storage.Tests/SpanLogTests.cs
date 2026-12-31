using System.Buffers.Binary;
using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// THE LOG OF THE SPANS IN MEMORY, by itself: what was taken in is there again after a stop, whatever the stop left of the last
/// frame; what a segment has is not; and nothing that is not a span this log was given ever comes out of it.
/// </summary>
public sealed class SpanLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-spanlog-" + Guid.NewGuid().ToString("N"));
    private readonly SpanLogLines _lines = new();
    private readonly List<SpanLog> _logs = [];

    public SpanLogTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        FileRefusal.ForTest.Value = null;
        foreach (var log in _logs) log.Dispose();
        TestDataDirectory.Delete(_dir);
    }

    private SpanLog Open()
    {
        var log = SpanLog.Open(_dir, _lines);
        _logs.Add(log);
        return log;
    }

    /// <summary>The next start: the log of the one before is closed, and this one's is open, its spans taken back.</summary>
    private SpanLog Restart(SpanLog? before, out List<SpanIngestItem> found)
    {
        before?.Dispose();
        var log = Open();
        found = SpanLogFiles.ReadAll(log);
        return log;
    }

    private static long Append(SpanLog log, SpanIngestItem[] spans)
    {
        var batch = new ItemSpanBatch(spans);
        try     { return log.Append(ref batch, 0, spans.Length); }
        finally { batch.Dispose(); }
    }

    private static int FrameOf(SpanIngestItem[] spans, int from = 0)
    {
        var batch = new ItemSpanBatch(spans);
        try     { return SpanLog.FrameOf(ref batch, from); }
        finally { batch.Dispose(); }
    }

    /// <summary>Spans of one request, much as they come: the same resource, names out of a few.</summary>
    private static SpanIngestItem[] Request(int number, int count)
    {
        byte[] resource = [0xA9, .. "host.name"u8, 0xAD, .. "a-host-of-ten"u8, 0xA7, .. "version"u8, 0xA5, .. "1.2.3"u8];
        return [.. Enumerable.Range(0, count).Select(i => new SpanIngestItem
        {
            TraceId           = new TraceId((ulong)number + 1, (ulong)(i / 4) + 1),
            SpanId            = new SpanId((ulong)(number * 1_000 + i + 1)),
            ParentSpanId      = i % 4 == 0 ? default : new SpanId((ulong)(number * 1_000 + i)),
            StartTimeUnixNano = 1_790_000_000_000_000_000L + (number * 1_000L + i) * 1_000_000L,
            DurationNanos     = 1_000_000 + i,
            Name              = $"GET /api/thing/{i % 5}",
            ServiceName       = "OrderDesk.API",
            Kind              = SpanKind.Server,
            HttpStatusCode    = 200,
            AttributesBytes   = [0x83, .. resource, 0xA3, (byte)'k', (byte)'e', (byte)'y', (byte)(i & 0x7F)],
        })];
    }

    private string PathOf(long number) => Path.Combine(_dir, SpanLog.NameOf(number));

    private string[] LogFiles() => [.. Directory.GetFiles(_dir, "*.wal").Select(static p => Path.GetFileName(p)!).Order(StringComparer.Ordinal)];

    private static byte[] ReadShared(string path) => SpanLogFiles.Bytes(path);

    // ── What goes in comes out ───────────────────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void All_spans_are_there_after_a_start_in_the_order_they_came(int seed)
    {
        var rng = new Random(seed);
        var log = Open();
        Assert.Empty(SpanLogFiles.ReadAll(log));
        var all = new List<SpanIngestItem>();
        for (int life = 0; life < 4; life++)
        {
            for (int frame = 0; frame < 25; frame++)
            {
                var spans = SpanLogFiles.Random(rng, rng.Next(1, 60));
                Assert.Equal(log.Number, Append(log, spans));
                all.AddRange(spans);
                if (rng.Next(6) == 0) log.Cut();
            }
            long bytes = log.WrittenBytes;
            log = Restart(log, out var found);
            SpanLogFiles.AssertSame(all, found, $"seed {seed}, life {life}");
            Assert.Equal(bytes, log.WrittenBytes);
        }
        Assert.Empty(_lines.Of(LogLevel.Warning));
        Assert.Empty(_lines.Of(LogLevel.Error));
    }

    [Fact]
    public void A_start_with_nothing_to_take_back_is_quiet_and_writes_no_file()
    {
        var log = Open();
        Assert.Equal(1, log.Number);
        Assert.Equal(0, log.WrittenBytes);
        log = Restart(log, out var found);
        Assert.Empty(found);
        Assert.Empty(LogFiles());
        Assert.Empty(_lines.Of(LogLevel.Warning));

        Append(log, Request(1, 3));
        Assert.Equal([SpanLog.NameOf(1)], LogFiles());
        Assert.Equal(new FileInfo(PathOf(1)).Length, log.WrittenBytes);
    }

    [Fact]
    public void A_start_goes_on_in_a_file_of_its_own()
    {
        var log = Open();
        Append(log, Request(1, 10));
        byte[] first = ReadShared(PathOf(1));

        log = Restart(log, out _);
        Assert.Equal(2, log.Number);
        Append(log, Request(2, 10));
        Assert.Equal(first, ReadShared(PathOf(1)));
        Assert.Equal([SpanLog.NameOf(1), SpanLog.NameOf(2)], LogFiles());

        Restart(log, out var found);
        SpanLogFiles.AssertSame([.. Request(1, 10), .. Request(2, 10)], found);
    }

    [Fact]
    public void Files_are_taken_back_by_their_numbers_and_not_by_their_names()
    {
        // 999,999 and what comes after it: seven digits, which sort before six of them as text.
        using (var mark = SpanLogMark.Open(_dir)) mark.Say(999_998);
        var log = Open();
        Assert.Equal(999_999, log.Number);
        Append(log, Request(2, 2));
        log.Cut();
        Append(log, Request(3, 2));
        Assert.Equal(["spans-1000000.wal", "spans-999999.wal"], LogFiles());
        Restart(log, out var found);
        SpanLogFiles.AssertSame([.. Request(2, 2), .. Request(3, 2)], found);
    }

    // ── How much it is ───────────────────────────────────────────────

    /// <summary>The packing goes on from frame to frame: a request of a few spans costs a fraction of what it does alone.</summary>
    [Fact]
    public void A_small_request_after_others_like_it_takes_little()
    {
        var log = Open();
        Append(log, Request(0, 3));
        long first = log.WrittenBytes;
        for (int i = 1; i <= 50; i++) Append(log, Request(i, 3));
        long each = (log.WrittenBytes - first) / 50;
        Assert.True(first > 180, $"the first takes {first} bytes");
        Assert.True(each < first * 6 / 10, $"the first takes {first} bytes, one of those after it {each}");

        // In the next file it begins anew: a file is read by itself.
        long before = log.WrittenBytes;
        log.Cut();
        Append(log, Request(0, 3));
        Assert.Equal(first, log.WrittenBytes - before);
    }

    [Fact]
    public void A_frame_ends_after_enough_spans_or_enough_bytes_and_has_one_at_least()
    {
        Assert.Equal(SpanLog.MostSpans, FrameOf(Request(1, SpanLog.MostSpans + 100)));
        Assert.Equal(100, FrameOf(Request(1, SpanLog.MostSpans + 100), SpanLog.MostSpans));

        var large = Request(1, 8);
        for (int i = 0; i < large.Length; i++)
            large[i] = new SpanIngestItem { TraceId = large[i].TraceId, SpanId = large[i].SpanId, AttributesBytes = new byte[SpanLog.EnoughBytes / 2] };
        Assert.Equal(2, FrameOf(large));
        large[0] = new SpanIngestItem { AttributesBytes = new byte[5 * SpanLog.EnoughBytes] };
        Assert.Equal(1, FrameOf(large));
        Assert.Equal(2, FrameOf(large, 1));
        Assert.Equal(1, FrameOf(large, 7));

        // Whatever the bytes are of: a name may be a statement.
        string half = new('x', SpanLog.EnoughBytes / 2);
        Assert.Equal(2, FrameOf([.. Enumerable.Repeat(new SpanIngestItem { Name = half }, 5)]));
        Assert.Equal(2, FrameOf([.. Enumerable.Repeat(new SpanIngestItem { ServiceName = half }, 5)]));
        Assert.Equal(2, FrameOf([.. Enumerable.Repeat(new SpanIngestItem { MoreBytes = new byte[SpanLog.EnoughBytes / 2] }, 5)]));
        // And what every row has beside them.
        const int Each = 1_000 + SpanLogRows.MostFixedBytes;
        Assert.Equal((SpanLog.EnoughBytes + Each - 1) / Each, FrameOf([.. Enumerable.Repeat(new SpanIngestItem { AttributesBytes = new byte[1_000] }, 400)]));
    }

    /// <summary>A span with a statement of megabytes goes in, and its buffers do not stay: those after it are as small as before.</summary>
    [Fact]
    public void One_very_large_span_goes_in_and_comes_back()
    {
        var bytes = new byte[5 * 1024 * 1024];
        new Random(3).NextBytes(bytes);
        SpanIngestItem[] large = [new() { TraceId = new TraceId(1, 1), SpanId = new SpanId(9), Name = new string('n', 200_000), ServiceName = new string('s', 2_000_000), AttributesBytes = bytes }];
        var log = Open();
        Append(log, Request(1, 5));
        int buffers = log.BufferBytesForTest;
        Append(log, large);
        Assert.True(log.BufferBytesForTest < 1024 * 1024, $"{log.BufferBytesForTest} bytes of buffers after it, {buffers} before");
        Append(log, Request(2, 5));

        // Nor after one that did not go in.
        log.WriteFrame = static (_, _, _) => throw new IOException("There is not enough space on the disk.");
        Assert.Throws<IOException>(() => Append(log, large));
        log.WriteFrame = RandomAccess.Write;
        Assert.True(log.BufferBytesForTest < 1024 * 1024, $"{log.BufferBytesForTest} bytes of buffers after a frame that was refused");
        Restart(log, out var found);
        SpanLogFiles.AssertSame([.. Request(1, 5), .. large, .. Request(2, 5)], found);
    }

    // ── A file that is not whole ─────────────────────────────────────

    /// <summary>Frames of a few requests in one file, and where each ends.</summary>
    private (List<SpanIngestItem> Spans, List<(int Spans, long End)> Frames) Frames(SpanLog log, int count)
    {
        var spans  = new List<SpanIngestItem>();
        var frames = new List<(int, long)>();
        for (int i = 0; i < count; i++)
        {
            var request = Request(i, 2 + i % 3);
            Append(log, request);
            spans.AddRange(request);
            frames.Add((spans.Count, log.WrittenBytes));
        }
        return (spans, frames);
    }

    [Fact]
    public void A_file_cut_off_anywhere_has_the_frames_before_the_cut()
    {
        var log = Open();
        var (spans, frames) = Frames(log, 6);
        log.Dispose();
        byte[] file = File.ReadAllBytes(PathOf(1));
        Assert.Equal(frames[^1].End, file.Length);

        for (int length = 0; length <= file.Length; length++)
        {
            File.WriteAllBytes(PathOf(1), file[..length]);
            _lines.Clear();
            var found = SpanLogFiles.ReadHere(_dir, _lines);
            var whole = frames.LastOrDefault(f => f.End <= length);
            SpanLogFiles.AssertSame(spans[..whole.Spans], found, $"cut off at {length}");
            // Whether it says so: only when there is something after the last whole frame.
            bool isWhole = length <= SpanLog.FileHead || length == whole.End;
            Assert.Equal(isWhole ? 0 : 1, _lines.Of(LogLevel.Warning).Length);
            Assert.Empty(_lines.Of(LogLevel.Error));
        }
    }

    [Fact]
    public void A_damaged_byte_costs_its_frame_and_those_after_it_and_no_span_is_ever_wrong()
    {
        var log = Open();
        var (spans, frames) = Frames(log, 5);
        log.Dispose();
        byte[] file = File.ReadAllBytes(PathOf(1));

        for (int at = 0; at < file.Length; at++)
        {
            byte[] damaged = [.. file];
            damaged[at] ^= (byte)(1 << (at % 8));
            File.WriteAllBytes(PathOf(1), damaged);
            _lines.Clear();
            var found = SpanLogFiles.ReadHere(_dir, _lines);
            // The head of the file is not needed: the frames say whose they are.
            int whole = at < SpanLog.FileHead ? spans.Count : frames.LastOrDefault(f => f.End <= at).Spans;
            SpanLogFiles.AssertSame(spans[..whole], found, $"damaged at {at}");
            Assert.Equal(at < SpanLog.FileHead ? 0 : 1, _lines.Of(LogLevel.Warning).Length);
            Assert.True(File.Exists(PathOf(1)));
        }
    }

    /// <summary>A frame whose checksum is right and whose rows are none was written wrong. It ends its file as damage does, and the start goes on with what there was before.</summary>
    /// <param name="field">What of its head is not so: how long its rows are when they are unpacked, or how many. 0 for the rows themselves.</param>
    [Theory]
    [InlineData(0, 0u)]
    [InlineData(4, 1u)]
    [InlineData(4, uint.MaxValue)]                               // one fewer
    [InlineData(4, 0x3000_0000u)]                                // as many as a frame may have, were they there
    [InlineData(4, 0x7FFF_FF00u)]                                // about what an array can have
    [InlineData(4, 0x8000_0000u)]                                // and more than that
    [InlineData(8, 1u)]
    [InlineData(8, uint.MaxValue)]                               // one fewer
    public void A_frame_with_the_right_checksum_and_the_wrong_rows_ends_its_file(int field, uint more)
    {
        var log = Open();
        var (spans, frames) = Frames(log, 4);
        log.Dispose();
        byte[] file = File.ReadAllBytes(PathOf(1));
        int at = (int)frames[1].End, rows = at + SpanLog.FrameHead, end = (int)frames[2].End;
        if (field == 0) file.AsSpan(rows, end - rows).Fill(0xFF);
        var said = file.AsSpan(at + field, 4);
        if (field != 0) BinaryPrimitives.WriteUInt32LittleEndian(said, unchecked(BinaryPrimitives.ReadUInt32LittleEndian(said) + more));
        byte[] place = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(place, 1);
        BinaryPrimitives.WriteInt64LittleEndian(place.AsSpan(8), at);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(at + 12), Crc32c.Append(Crc32c.Append(Crc32c.Append(0, place), file.AsSpan(at, 12)), file.AsSpan(rows, end - rows)));
        File.WriteAllBytes(PathOf(1), file);

        // How many rows there are turns out at the end of them: those that are there are right.
        int whole = field != 8 ? frames[1].Spans : more == 1 ? frames[2].Spans : frames[2].Spans - 1;
        long before = GC.GetAllocatedBytesForCurrentThread();
        var found = SpanLogFiles.ReadHere(_dir, _lines);
        long taken = GC.GetAllocatedBytesForCurrentThread() - before;
        SpanLogFiles.AssertSame(spans[..whole], found);
        Assert.Contains($"is sound up to byte {at} of {file.Length}", Assert.Single(_lines.Of(LogLevel.Warning)));
        Assert.Empty(_lines.Of(LogLevel.Error));

        // Nobody makes room for what a frame says of itself: a small machine would not come up over one wrong number.
        Assert.True(taken < 16 * 1024 * 1024, $"{taken} bytes taken to read a file of {file.Length}");
    }

    /// <summary>A file of one frame says of its rows that they are this long, and is sound but for that.</summary>
    private void SayLength(long number, uint length)
    {
        byte[] file = File.ReadAllBytes(PathOf(number)), place = new byte[16];
        const int At = SpanLog.FileHead, Rows = At + SpanLog.FrameHead;
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(At + 4), length);
        BinaryPrimitives.WriteInt64LittleEndian(place, number);
        BinaryPrimitives.WriteInt64LittleEndian(place.AsSpan(8), At);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(At + 12), Crc32c.Append(Crc32c.Append(Crc32c.Append(0, place), file.AsSpan(At, 12)), file.AsSpan(Rows)));
        File.WriteAllBytes(PathOf(number), file);
    }

    /// <summary>A frame that says it is longer than any there can be is not unpacked to see.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void No_frame_is_longer_than_the_most_the_ring_can_hold(int more, bool isTurnedAway)
    {
        var log = Open();
        Append(log, Request(1, 3));
        log.Dispose();
        SayLength(1, (uint)(SpanLog.MostRows + more));

        Assert.Empty(SpanLogFiles.ReadHere(_dir, _lines));
        string said = Assert.IsType<InvalidDataException>(Assert.Single(_lines.Faults)).Message;
        Assert.Equal(isTurnedAway, said.Contains("none is that long"));
    }

    /// <summary>And one that goes on after the end it says it has is not unpacked any further: bytes that are all the same pack to nearly nothing, and may be any number.</summary>
    [Fact]
    public void A_frame_longer_than_it_says_is_not_unpacked_to_its_end()
    {
        const int Long = 64 * 1024 * 1024;
        var log = Open();
        Append(log, [new() { TraceId = new TraceId(1, 1), SpanId = new SpanId(9), Name = "n", ServiceName = "s", AttributesBytes = new byte[Long] }]);
        log.Dispose();
        Assert.True(new FileInfo(PathOf(1)).Length < 64 * 1024);
        SayLength(1, 100);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Empty(SpanLogFiles.ReadHere(_dir, _lines));
        long taken = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.IsType<InvalidDataException>(Assert.Single(_lines.Faults));
        Assert.True(taken < Long / 4, $"{taken} bytes taken to read a frame that says it has 100");
    }

    /// <summary>
    /// What whoever takes the spans throws is no damage of their file, whatever kind of fault it is. It used to end the file as damage does: the start went on without
    /// the rest of it, and the next flush let go of that.
    /// </summary>
    [Fact]
    public void What_whoever_takes_the_spans_throws_comes_back_to_it()
    {
        var log = Open();
        Append(log, Request(1, 3));
        Append(log, Request(2, 3));
        log.Dispose();
        foreach (var fault in new Exception[] { new InvalidDataException(), new OverflowException(), new OutOfMemoryException(), new IOException() })
        {
            using var again = SpanLog.Open(_dir, _lines);
            int taken = 0;
            Assert.Same(fault, Record.Exception(() => again.Replay((in span, name, service, attributes, more) => { if (++taken == 2) throw fault; })));
            Assert.Equal(2, taken);
        }
        Assert.Empty(_lines.Above(LogLevel.Warning));
        Restart(null, out var found);
        SpanLogFiles.AssertSame([.. Request(1, 3), .. Request(2, 3)], found);
    }

    [Fact]
    public void Frames_of_another_file_or_from_another_place_are_none()
    {
        var log = Open();
        var (spans, frames) = Frames(log, 4);
        log.Dispose();
        byte[] file = File.ReadAllBytes(PathOf(1));

        // The second frame twice, in the place of the third: the disk gave an old block back.
        byte[] twice = [.. file];
        file.AsSpan((int)frames[0].End, (int)Math.Min(frames[1].End - frames[0].End, file.Length - frames[1].End)).CopyTo(twice.AsSpan((int)frames[1].End));
        File.WriteAllBytes(PathOf(1), twice);
        SpanLogFiles.AssertSame(spans[..frames[1].Spans], SpanLogFiles.ReadHere(_dir), "a frame at another's place");

        // The first one, which is read without any before it, once more behind the last.
        File.WriteAllBytes(PathOf(1), [.. file, .. file[SpanLog.FileHead..(int)frames[0].End]]);
        SpanLogFiles.AssertSame(spans, SpanLogFiles.ReadHere(_dir), "the first frame behind the last");

        // All of the file under another number.
        File.WriteAllBytes(PathOf(7), file);
        File.Delete(PathOf(1));
        Assert.Empty(SpanLogFiles.ReadHere(_dir));
    }

    [Fact]
    public void A_file_that_is_not_whole_does_not_keep_the_next_ones_from_being_read()
    {
        var log = Open();
        Append(log, Request(1, 3));
        log.Cut();
        Append(log, Request(2, 3));
        log.Cut();
        Append(log, Request(3, 3));
        log.Dispose();
        File.WriteAllBytes(PathOf(2), File.ReadAllBytes(PathOf(2))[..^1]);

        log = Restart(null, out var found);
        SpanLogFiles.AssertSame([.. Request(1, 3), .. Request(3, 3)], found);
        Assert.Contains(SpanLog.NameOf(2), Assert.Single(_lines.Of(LogLevel.Warning)));
        Assert.Equal(4, log.Number);
    }

    /// <summary>
    /// A file whose head is damaged may be of any release. When its frames are not this one's nobody knows what is in it, so it is said, and stays:
    /// no flush of this server lets go of it, and none of its files has that number.
    /// </summary>
    /// <param name="hasChecksum">The head is whole, and is another program's.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_file_that_says_nothing_of_itself_is_left_as_it_is(bool hasChecksum)
    {
        var log = Open();
        Append(log, Request(1, 2));
        log.Dispose();
        byte[] unknown = File.ReadAllBytes(PathOf(1));
        unknown[2] ^= 0x10;                                      // the head
        unknown[SpanLog.FileHead + 40] ^= 0x10;                  // and what is in the first frame
        if (hasChecksum) BinaryPrimitives.WriteUInt32LittleEndian(unknown.AsSpan(SpanLog.FileHead - 4), Crc32c.Append(0, unknown.AsSpan(0, SpanLog.FileHead - 4)));
        File.Move(PathOf(1), PathOf(5));
        File.WriteAllBytes(PathOf(5), unknown);

        for (int start = 1; start <= 3; start++)
        {
            _lines.Clear();
            log = Restart(log, out var found);
            Assert.Empty(found);
            // That spans are missing is said once: the next time its number is among those that are in segments, and it may be that they are.
            Assert.Contains(SpanLog.NameOf(5), Assert.Single(_lines.Above(LogLevel.Warning)));
            Assert.Equal(start == 1 ? 1 : 0, _lines.Of(LogLevel.Error).Length);
            Assert.Equal(5 + start, log.Number);
            Append(log, Request(start, 2));
            long upTo = log.Cut();
            log.Covers(upTo, "a segment.trc");
            File.WriteAllText(Path.Combine(_dir, "a segment.trc"), "the segment");
            log.LetGo(upTo);
            Assert.Equal([SpanLog.NameOf(5)], LogFiles());
        }
        Assert.Equal(unknown, ReadShared(PathOf(5)));
    }

    /// <summary>A power loss leaves files that were given their length and nothing else. There is nothing in them, so there is nothing to say, and they go.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(SpanLog.FileHead)]
    [InlineData(100)]
    [InlineData(4_096)]
    [InlineData(70_001)]
    public void A_file_with_nothing_in_it_goes_with_the_first_flush(int length)
    {
        File.WriteAllBytes(PathOf(3), new byte[length]);
        var log = Restart(null, out var found);
        Assert.Empty(found);
        Assert.Empty(_lines.Of(LogLevel.Error));
        Assert.Equal(4, log.Number);
        log.LetGo(log.Cut());
        Assert.Empty(LogFiles());

        // One byte of something, wherever it is, and it is not known to be nothing.
        if (length <= SpanLog.FileHead) return;
        var bytes = new byte[length];
        bytes[^1] = 1;
        File.WriteAllBytes(PathOf(9), bytes);
        log = Restart(log, out _);
        Assert.Contains(SpanLog.NameOf(9), Assert.Single(_lines.Of(LogLevel.Error)));
        log.LetGo(log.Cut());
        Assert.Equal([SpanLog.NameOf(9)], LogFiles());
    }

    // ── A disk that does not take it ─────────────────────────────────

    /// <summary>
    /// A write that fails, wherever it does, refuses its spans and no others: they are not in the log, and those that come next lie in
    /// their place. A disk that is full takes a part of a frame; one that fails at the end has taken all of it.
    /// </summary>
    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    public void Spans_that_were_refused_are_not_in_the_log_and_the_others_are(int seed)
    {
        var rng = new Random(seed);
        var log = Open();
        var taken = new List<SpanIngestItem>();
        for (int i = 0; i < 120; i++)
        {
            var request  = SpanLogFiles.Random(rng, rng.Next(1, 20));
            long before  = log.WrittenBytes;
            bool isFull  = rng.Next(3) == 0;
            double share = rng.NextDouble();
            log.WriteFrame = !isFull ? RandomAccess.Write : (file, bytes, at) =>
            {
                RandomAccess.Write(file, bytes[..(int)(bytes.Length * share)], at);
                throw new IOException("There is not enough space on the disk.");
            };
            if (isFull)
            {
                Assert.Throws<IOException>(() => Append(log, request));
                Assert.Equal(before, log.WrittenBytes);
            }
            else
            {
                Append(log, request);
                taken.AddRange(request);
            }
            if (rng.Next(25) == 0) log.Cut();
            if (rng.Next(12) == 0) SpanLogFiles.AssertSame(taken, SpanLogFiles.Read(_dir), $"seed {seed}, after {i}");
        }
        log.WriteFrame = RandomAccess.Write;
        Append(log, Request(1, 2));
        Restart(log, out var found);
        SpanLogFiles.AssertSame([.. taken, .. Request(1, 2)], found, $"seed {seed}");
    }

    [Fact]
    public void A_frame_reported_as_failed_that_is_there_all_the_same_is_written_over_by_the_next()
    {
        var log = Open();
        Append(log, Request(1, 4));
        log.WriteFrame = static (file, bytes, at) =>
        {
            RandomAccess.Write(file, bytes, at);
            throw new IOException("The device did not answer in time.");
        };
        Assert.Throws<IOException>(() => Append(log, Request(2, 30)));
        log.WriteFrame = RandomAccess.Write;
        Append(log, Request(3, 1));                              // shorter: the rest of the other one lies behind it
        Append(log, Request(2, 30));                             // offered again
        Restart(log, out var found);
        SpanLogFiles.AssertSame([.. Request(1, 4), .. Request(3, 1), .. Request(2, 30)], found);
    }

    [Fact]
    public void A_file_that_cannot_be_made_refuses_the_spans_until_it_can()
    {
        var log = Open();
        FileRefusal.ForTest.Value = (path, _) => path.EndsWith(".wal", StringComparison.Ordinal) ? new UnauthorizedAccessException("test") : null;
        Assert.Throws<UnauthorizedAccessException>(() => Append(log, Request(1, 2)));
        Assert.Throws<UnauthorizedAccessException>(() => Append(log, Request(1, 2)));
        Assert.Equal(0, log.WrittenBytes);
        FileRefusal.ForTest.Value = null;
        Append(log, Request(2, 2));

        // And one that is made and could not be written to is there, empty, for the next frame.
        log.Cut();
        log.WriteFrame = static (_, _, _) => throw new IOException("test");
        Assert.Throws<IOException>(() => Append(log, Request(3, 2)));
        Assert.Equal(0, new FileInfo(PathOf(2)).Length);
        log.WriteFrame = RandomAccess.Write;
        Append(log, Request(4, 2));
        Restart(log, out var found);
        SpanLogFiles.AssertSame([.. Request(2, 2), .. Request(4, 2)], found);
        Assert.Empty(_lines.Of(LogLevel.Warning));
    }

    [Fact]
    public void A_file_somebody_else_has_begun_is_not_written_into()
    {
        var log = Open();
        File.WriteAllText(PathOf(1), "what another server has written");
        Assert.Contains("another one running", Assert.Throws<IOException>(() => Append(log, Request(1, 2))).Message);
        Assert.Equal("what another server has written", File.ReadAllText(PathOf(1)));
        // The flush that begins next goes on in a file that is not there.
        log.Cut();
        Append(log, Request(1, 2));
        Assert.Equal(new FileInfo(PathOf(2)).Length, log.WrittenBytes);
    }

    [Fact]
    public void A_file_that_cannot_be_read_ends_the_start_and_stays()
    {
        var log = Open();
        Append(log, Request(1, 2));
        log.Dispose();
        FileRefusal.ForTest.Value = (path, _) => path == PathOf(1) ? new IOException("test: the network path did not answer") : null;
        Assert.Throws<IOException>(() => SpanLog.Open(_dir, _lines));
        FileRefusal.ForTest.Value = (path, _) => path.EndsWith(SpanLogMark.FileName, StringComparison.Ordinal) ? new IOException("test") : null;
        Assert.Throws<IOException>(() => SpanLog.Open(_dir, _lines));
        FileRefusal.ForTest.Value = null;
        // Nor when it could be looked at, and is refused a moment later, when its spans are to be read.
        using (var opened = SpanLog.Open(_dir, _lines))
        {
            FileRefusal.ForTest.Value = (path, access) => path == PathOf(1) && access == FileRefusal.Access.Open ? new IOException("test") : null;
            Assert.Throws<IOException>(() => SpanLogFiles.ReadAll(opened));
            FileRefusal.ForTest.Value = null;
        }
        Restart(null, out var found);                            // and neither of them has kept a file open
        Assert.Equal(2, found.Count);
    }

    [Fact]
    public void A_closed_log_takes_no_span_and_can_be_closed_again()
    {
        var log = Open();
        Append(log, Request(1, 2));
        log.Dispose();
        log.Dispose();
        long bytes = new FileInfo(PathOf(1)).Length;
        Assert.Throws<ObjectDisposedException>(() => Append(log, Request(2, 2)));
        Assert.Equal(bytes, new FileInfo(PathOf(1)).Length);
    }

    // ── A flush ──────────────────────────────────────────────────────

    [Fact]
    public void A_flush_lets_go_of_the_files_up_to_its_own_and_of_no_other()
    {
        var log = Open();
        Append(log, Request(1, 3));
        Append(log, Request(2, 3));
        long upTo = log.Cut();
        Assert.Equal(1, upTo);
        Assert.Equal(2, log.Number);
        Append(log, Request(3, 3));                              // comes in while the segment is written
        Assert.Equal([SpanLog.NameOf(1), SpanLog.NameOf(2)], LogFiles());

        log.Covers(upTo, "a segment");
        SpanLogFiles.AssertSame([.. Request(1, 3), .. Request(2, 3), .. Request(3, 3)], SpanLogFiles.Read(_dir), "the segment has no name yet");
        log.LetGo(upTo);
        Assert.Equal([SpanLog.NameOf(2)], LogFiles());
        Assert.Equal(new FileInfo(PathOf(2)).Length, log.WrittenBytes);
        SpanLogFiles.AssertSame(Request(3, 3), SpanLogFiles.Read(_dir));

        // One that nothing came in after, and one of nothing at all.
        log.LetGo(log.Cut());
        Assert.Empty(LogFiles());
        Assert.Equal(0, log.WrittenBytes);
        log.LetGo(log.Cut());
        Append(log, Request(4, 1));
        SpanLogFiles.AssertSame(Request(4, 1), SpanLogFiles.Read(_dir));
        Assert.Empty(_lines.Of(LogLevel.Warning));
    }

    [Fact]
    public void A_flush_that_failed_lets_go_of_nothing_and_the_next_of_both()
    {
        var log = Open();
        Append(log, Request(1, 3));
        log.Covers(log.Cut(), "never came to be");
        Append(log, Request(2, 3));
        SpanLogFiles.AssertSame([.. Request(1, 3), .. Request(2, 3)], SpanLogFiles.Read(_dir), "the first flush failed");

        long upTo = log.Cut();
        Append(log, Request(3, 3));
        log.LetGo(upTo);
        SpanLogFiles.AssertSame(Request(3, 3), SpanLogFiles.Read(_dir), "the second had the spans of both");
    }

    /// <summary>
    /// Stopped between any two steps of a flush, the spans of the flush are in one place: in the log until the segment has its name,
    /// in the segment from then on. What came in while it ran is in the log at every one of them.
    /// </summary>
    [Fact]
    public void A_stop_between_any_two_steps_of_a_flush_leaves_each_span_in_one_place()
    {
        const string Segment = "a segment.trc";
        SpanIngestItem[] flushed = [.. Request(1, 3), .. Request(2, 3)], later = Request(3, 3);
        var log = Open();
        Append(log, Request(1, 3));
        log = Restart(log, out _);                               // of an earlier life, so that two files go
        Append(log, Request(2, 3));

        void Expect(bool isInSegment, string when) =>
            SpanLogFiles.AssertSame(isInSegment ? later : [.. flushed, .. later], SpanLogFiles.Read(_dir), when);

        long upTo = log.Cut();
        Append(log, later);
        Expect(false, "the log is cut");
        log.Covers(upTo, Segment);
        Expect(false, "the mark is written, the segment has no name");
        File.WriteAllText(Path.Combine(_dir, Segment), "the segment");
        Expect(true, "the segment has its name, the log has all of its files");

        int deleted = 0;
        log.DeleteFile = path =>
        {
            Expect(true, $"{deleted} of its files are gone");
            File.Delete(path);
            deleted++;
        };
        log.LetGo(upTo);
        Assert.Equal(2, deleted);
        Expect(true, "its files are gone");

        // From here on it does not matter whether the segment is there: it may be merged away, and its term may end.
        File.Delete(Path.Combine(_dir, Segment));
        Expect(true, "the segment is gone");
    }

    [Fact]
    public void A_start_after_such_a_stop_deletes_what_the_segment_has()
    {
        var log = Open();
        Append(log, Request(1, 3));
        long upTo = log.Cut();
        Append(log, Request(2, 3));
        log.Covers(upTo, "a segment.trc");
        File.WriteAllText(Path.Combine(_dir, "a segment.trc"), "the segment");
        log = Restart(log, out var found);
        SpanLogFiles.AssertSame(Request(2, 3), found);
        Assert.Equal([SpanLog.NameOf(2)], LogFiles());
        Assert.Equal(3, log.Number);
        Assert.Empty(_lines.Of(LogLevel.Warning));

        // And without the segment nothing is deleted: it never came to be, or the file system will not say.
        Append(log, Request(3, 3));
        log.Covers(log.Cut(), "another segment.trc");
        log = Restart(log, out found);
        SpanLogFiles.AssertSame([.. Request(2, 3), .. Request(3, 3)], found);

        string another = Path.Combine(_dir, "another segment.trc");
        File.WriteAllText(another, "the segment");
        FileRefusal.ForTest.Value = (path, access) => path == another && access == FileRefusal.Access.Look ? new IOException("test") : null;
        Restart(log, out found);
        SpanLogFiles.AssertSame([.. Request(2, 3), .. Request(3, 3)], found);
    }

    /// <summary>
    /// The name of a segment that may not outlive a power loss is no place for the only copy of its spans: the files stay until the
    /// next flush has made sure of it.
    /// </summary>
    [Fact]
    public void Files_stay_until_the_name_of_the_segment_is_on_the_disk()
    {
        var log = Open();
        Append(log, Request(1, 3));
        long first = log.Cut();
        log.Covers(first, "one.trc");
        log.LetGo(first, isSafe: false);
        Append(log, Request(2, 3));
        SpanLogFiles.AssertSame([.. Request(1, 3), .. Request(2, 3)], SpanLogFiles.Read(_dir), "the name was lost");

        long second = log.Cut();
        log.Covers(second, "two.trc");                           // makes sure of the first
        SpanLogFiles.AssertSame(Request(2, 3), SpanLogFiles.Read(_dir), "the first is safe, the second has no name yet");
        log.LetGo(second);
        Assert.Empty(LogFiles());
    }

    /// <summary>
    /// Where a directory cannot be written through at all no name is ever known to be on the disk. The files go all the same, a flush later: to keep them until it
    /// is known would be to keep all there ever are, and to take all of them back at the next start.
    /// </summary>
    [Fact]
    public void Files_in_doubt_go_with_the_next_flush_though_nobody_can_say_that_the_name_is_on_the_disk()
    {
        var log = Open();
        int asked = 0;
        log.SyncDirectory = directory => { Assert.Equal(_dir, directory); asked++; return false; };
        for (int flush = 1; flush <= 4; flush++)
        {
            Append(log, Request(flush, 3));
            long upTo = log.Cut();
            log.Covers(upTo, $"{flush}.trc");
            Assert.Equal(flush - 1, asked);
            log.LetGo(upTo, isSafe: false);
            Assert.Equal([SpanLog.NameOf(upTo)], LogFiles());
        }
        // The last of them is not a flush old at the end, which may be the machine's too.
        log.Dispose();
        Assert.Equal(4, asked);
        Assert.Equal([SpanLog.NameOf(4)], LogFiles());
        SpanLogFiles.AssertSame(Request(4, 3), SpanLogFiles.Read(_dir), "the power went, and took the name back");

        // It did not: the mark says where the spans are, and nothing is read twice.
        File.WriteAllText(Path.Combine(_dir, "4.trc"), "the segment");
        Restart(null, out var found);
        Assert.Empty(found);
        Assert.Empty(LogFiles());
        Assert.Empty(_lines.Above(LogLevel.Warning));
    }

    /// <summary>When the name is known to be on the disk by the end, there is nothing in this log for the next start.</summary>
    [Fact]
    public void Files_in_doubt_go_at_the_end_when_the_name_has_reached_the_disk_by_then()
    {
        var log = Open();
        Append(log, Request(1, 3));
        long upTo = log.Cut();
        log.Covers(upTo, "a segment.trc");
        log.LetGo(upTo, isSafe: false);
        Append(log, Request(2, 3));                              // of no segment yet: that stays
        int asked = 0;
        log.SyncDirectory = _ => { asked++; return true; };
        log.Dispose();
        Assert.Equal(1, asked);
        Assert.Equal([SpanLog.NameOf(2)], LogFiles());
    }

    [Fact]
    public void A_file_that_cannot_be_deleted_is_not_read_again_and_goes_later()
    {
        var log = Open();
        Append(log, Request(1, 3));
        long upTo = log.Cut();
        Append(log, Request(2, 3));
        log.Covers(upTo, "a segment.trc");
        log.DeleteFile = static path => throw new IOException($"{path} is used by another process.");
        log.LetGo(upTo);
        Assert.Contains(SpanLog.NameOf(1), Assert.Single(_lines.Of(LogLevel.Warning)));
        Assert.Equal(new FileInfo(PathOf(2)).Length, log.WrittenBytes);
        Assert.Equal([SpanLog.NameOf(1), SpanLog.NameOf(2)], LogFiles());
        SpanLogFiles.AssertSame(Request(2, 3), SpanLogFiles.Read(_dir), "no segment of that name is there any more");

        log.DeleteFile = File.Delete;
        Append(log, Request(3, 3));
        log.LetGo(log.Cut());
        Assert.Empty(LogFiles());

        // Refused at a start: said again, and still not read by the one after it.
        Append(log, Request(4, 3));
        upTo = log.Cut();
        log.DeleteFile = static path => throw new IOException("test");
        log.LetGo(upTo);
        log = Restart(log, out var found);
        Assert.Empty(found);
        Assert.Empty(LogFiles());

        // Or at the end of this one: a server that stops need not come back.
        Append(log, Request(5, 3));
        upTo = log.Cut();
        log.DeleteFile = static path => throw new IOException("test");
        log.LetGo(upTo);
        Assert.Equal([SpanLog.NameOf(upTo)], LogFiles());
        log.DeleteFile = File.Delete;
        log.Dispose();
        Assert.Empty(LogFiles());
    }

    /// <summary>One that is open can be deleted all the same, and is in the way until it is closed: nothing can be made under its name on Windows, and its room is not given back elsewhere.</summary>
    [Fact]
    public void The_file_that_was_written_to_last_is_closed_before_it_goes()
    {
        var log = Open();
        Append(log, Request(1, 3));
        log.DeleteFile = static path =>
        {
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
            File.Delete(path);
        };
        log.LetGo(log.Cut());
        Assert.Empty(_lines.Of(LogLevel.Warning));
        Assert.Empty(LogFiles());
    }

    /// <summary>
    /// What is left at the end has reached the disk, for it may be the machine's end too: all files that have spans, those too that are not written to any more. One that does not is said, and does
    /// not keep the others from it, nor the log from being closed.
    /// </summary>
    [Fact]
    public void What_is_in_the_log_at_the_end_is_written_through()
    {
        var log = Open();
        for (int i = 1; i <= 3; i++)
        {
            Append(log, Request(i, 3));
            log.Cut();
        }
        using (new FileStream(PathOf(1), FileMode.Open, FileAccess.Read, FileShare.None))
        using (new FileStream(PathOf(2), FileMode.Open, FileAccess.Read, FileShare.None))
            log.Dispose();
        string[] said = _lines.Of(LogLevel.Warning);
        Assert.Equal(2, said.Length);
        for (int i = 1; i <= 2; i++) Assert.Equal($"{SpanLog.NameOf(i)} could not be written through to the disk", said[i - 1]);
        Restart(null, out var found);
        Assert.Equal(9, found.Count);
    }

    /// <summary>
    /// The mark is what tells a start which files are in a segment. When it cannot be written the flush goes on: its spans are safe, and
    /// at worst they are there twice after a stop that comes at that moment.
    /// </summary>
    [Fact]
    public void A_mark_that_cannot_be_written_does_not_stop_the_flush()
    {
        var log = Open();
        Append(log, Request(1, 3));
        log.Covers(log.Cut(), "never came to be");
        var before = Marked(shared: true);

        // The disk is full: a part of the place is written, and what was said last is still there to be read.
        log.MarkForTest.WritePlace = static (file, bytes, at) =>
        {
            RandomAccess.Write(file, bytes[..100], at);
            throw new IOException("There is not enough space on the disk.");
        };
        Append(log, Request(2, 3));
        long upTo = log.Cut();
        log.Covers(upTo, "a segment.trc");
        Assert.Contains(SpanLogMark.FileName, Assert.Single(_lines.Of(LogLevel.Warning)));
        Assert.Equal(before, Marked(shared: true));
        // Nor when it has to say that a file would not go.
        log.DeleteFile = static path => throw new IOException("test");
        log.LetGo(upTo);
        Assert.Equal(4, _lines.Of(LogLevel.Warning).Length);
        Assert.Equal(before, Marked(shared: true));

        // There is room again, and it says all of it at the next flush.
        log.MarkForTest.WritePlace = RandomAccess.Write;
        log.DeleteFile = File.Delete;
        Append(log, Request(3, 3));
        long next = log.Cut();
        log.Covers(next, "the next.trc");
        Assert.Equal(new SpanLogMark.Words(upTo, next, "the next.trc", SpanLog.Version), Marked(shared: true));
        log.LetGo(next);
        Assert.Empty(LogFiles());
        Assert.Equal(4, _lines.Of(LogLevel.Warning).Length);
    }

    /// <summary>A start that cannot delete what a segment has says so in the mark: the segment may be merged away before the next one.</summary>
    [Fact]
    public void A_file_a_start_cannot_delete_is_not_read_by_the_next_one_either()
    {
        if (!OperatingSystem.IsWindows()) return;                // elsewhere a file that is open can be deleted
        var log = Open();
        Append(log, Request(1, 3));
        log.Covers(log.Cut(), "a segment.trc");
        log.Dispose();
        string segment = Path.Combine(_dir, "a segment.trc");
        File.WriteAllText(segment, "the segment");
        using (new FileStream(PathOf(1), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.Empty(SpanLogFiles.ReadHere(_dir, _lines));
        Assert.All(_lines.Of(LogLevel.Warning), static line => Assert.Contains(SpanLog.NameOf(1), line));
        Assert.NotEmpty(_lines.Of(LogLevel.Warning));
        Assert.True(File.Exists(PathOf(1)));

        File.Delete(segment);
        Assert.Empty(SpanLogFiles.ReadHere(_dir));
        Assert.Empty(LogFiles());
    }

    /// <summary>
    /// What is in a segment is not needed: that it cannot even be opened, for somebody has it for himself, does not keep the server from starting. Nor is it
    /// read when it can be opened again and the segment is gone.
    /// </summary>
    [Fact]
    public void A_file_that_is_in_a_segment_and_cannot_be_opened_does_not_keep_the_server_from_starting()
    {
        var log = Open();
        Append(log, Request(1, 3));
        long upTo = log.Cut();
        Append(log, Request(2, 3));
        log.Covers(upTo, "a segment.trc");
        log.Dispose();
        string segment = Path.Combine(_dir, "a segment.trc");
        File.WriteAllText(segment, "the segment");

        FileRefusal.ForTest.Value = (path, access) => path == PathOf(1) && access == FileRefusal.Access.Open ? new UnauthorizedAccessException("test") : null;
        log = Restart(null, out var found);
        SpanLogFiles.AssertSame(Request(2, 3), found);
        Assert.Contains(SpanLog.NameOf(1), Assert.Single(_lines.Of(LogLevel.Warning)));
        Assert.False(log.Needs("a segment.trc"));                // the mark says that it is done with
        File.Delete(segment);
        log = Restart(log, out found);
        SpanLogFiles.AssertSame(Request(2, 3), found);

        FileRefusal.ForTest.Value = null;
        Restart(log, out found);
        SpanLogFiles.AssertSame(Request(2, 3), found);
        Assert.Equal([SpanLog.NameOf(2)], LogFiles());
    }

    /// <summary>
    /// Until the mark says that a file of the log is done with, a start asks whether the segment is there that the mark names. The one who merges segments has to know
    /// which that is: merged into another, its spans would be in the log as well.
    /// </summary>
    /// <param name="isTriedAgain">The flush the server stopped in was tried once more, and it is the first try's segment that is there.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_segment_the_next_start_would_look_for_is_needed_until_the_log_is_done_with_it(bool isTriedAgain)
    {
        var log = Open();
        Assert.False(log.Needs("one.trc"));
        Append(log, Request(1, 3));
        long upTo = log.Cut();
        log.Covers(upTo, "one.trc");
        Assert.True(log.Needs("one.trc"));
        Assert.False(log.Needs("another.trc"));
        log.LetGo(upTo, isSafe: false);
        Assert.True(log.Needs("one.trc"));                       // its files are still there

        Append(log, Request(2, 3));
        upTo = log.Cut();
        log.Covers(upTo, "two.trc");
        Assert.False(log.Needs("one.trc"));
        Assert.True(log.Needs("two.trc"));
        log.LetGo(upTo);
        Assert.False(log.Needs("two.trc"));

        // Files that will not go: the mark says that they are done with, when it can.
        log.DeleteFile = static _ => throw new IOException("test");
        Append(log, Request(3, 3));
        log.Covers(upTo = log.Cut(), "three.trc");
        log.LetGo(upTo);
        Assert.False(log.Needs("three.trc"));
        log.MarkForTest.WritePlace = static (_, _, _) => throw new IOException("There is not enough space on the disk.");
        Append(log, Request(4, 3));
        log.Covers(upTo = log.Cut(), "four.trc");
        log.LetGo(upTo);
        Assert.True(log.Needs("four.trc"));

        // And the same at a start, after a stop before the log had let go.
        log.MarkForTest.WritePlace = RandomAccess.Write;
        log.DeleteFile = File.Delete;
        Append(log, Request(5, 3));
        log.Covers(upTo = log.Cut(), "five.trc");
        File.WriteAllText(Path.Combine(_dir, "five.trc"), "the segment");
        if (isTriedAgain) log.Covers(upTo, "six.trc");
        log.Dispose();
        FileRefusal.ForTest.Value = (path, access) => path == PathOf(5) && access == FileRefusal.Access.Open ? new IOException("test") : null;
        var mark = SpanLogMark.Open(_dir);
        mark.WritePlace = static (_, _, _) => throw new IOException("There is not enough space on the disk.");
        _logs.Add(log = SpanLog.Open(_dir, mark, _lines));
        Assert.True(log.Needs("five.trc"));
        Assert.False(log.Needs("six.trc"));
        log = Restart(log, out _);
        Assert.False(log.Needs("five.trc"));
    }

    [Fact]
    public void A_name_too_long_for_the_mark_is_refused_and_no_segment_has_one()
    {
        string longest = new('n', SpanLogMark.LongestName), other = new('o', SpanLogMark.LongestName);
        using (var mark = SpanLogMark.Open(_dir))
        {
            Assert.Throws<ArgumentException>(() => mark.Say(0, 1, longest + "n"));
            Assert.Throws<ArgumentException>(() => mark.Say(0, 1, longest, other: other + "o"));
            mark.Say(0, 1, longest, other: other);
        }
        Assert.Equal((longest, other), (Marked().Segment, Marked().Other));
        var starts = new TimeRange();
        starts.Cover(long.MinValue);
        starts.Cover(long.MaxValue);
        Assert.InRange(SegmentFormat.NameOf(new SegmentFacts { Spans = long.MaxValue, Starts = starts }, DateTimeOffset.MaxValue).Length, 1, SpanLogMark.LongestName);
    }

    /// <summary>
    /// A try of a flush that got as far as its segment's name, and could then neither list the segment nor delete it, is followed by another. Whichever
    /// is there at the next start has the spans. That the segment of the flush before is there as well says nothing of them.
    /// </summary>
    [Theory]
    [InlineData(null,         true)]
    [InlineData(null,         false)]
    [InlineData("first.trc",  true)]
    [InlineData("second.trc", true)]
    [InlineData("second.trc", false)]
    [InlineData("third.trc",  true)]
    public void Whichever_try_of_a_flush_has_left_a_segment_the_next_start_reads_its_spans_once(string? left, bool isSafe)
    {
        var log = Open();
        Append(log, Request(1, 3));
        long upTo = log.Cut();
        log.Covers(upTo, "before.trc");
        File.WriteAllText(Path.Combine(_dir, "before.trc"), "the segment");
        log.LetGo(upTo, isSafe);

        Append(log, Request(2, 3));
        upTo = log.Cut();
        Append(log, Request(3, 3));
        foreach (string segment in new[] { "first.trc", "second.trc", "third.trc" })
        {
            log.Covers(upTo, segment);
            Assert.True(log.Needs(segment));
            if (segment == left) File.WriteAllText(Path.Combine(_dir, segment), "the segment");
        }
        Assert.Equal(left is null or "third.trc" ? null : left, Marked(shared: true).Other);

        log = Restart(log, out var found);
        SpanLogFiles.AssertSame(left is null ? [.. Request(2, 3), .. Request(3, 3)] : Request(3, 3), found);
        Assert.Empty(_lines.Of(LogLevel.Error));
        // And so it stays, whatever becomes of the segment.
        File.Delete(Path.Combine(_dir, left ?? "before.trc"));
        Restart(log, out var later);
        SpanLogFiles.AssertSame(found, later);
    }

    /// <summary>One that has gone since is not named: the mark has room for one, and that is for a segment that is there.</summary>
    [Fact]
    public void The_mark_names_the_first_try_that_is_there_or_cannot_be_looked_at()
    {
        var log = Open();
        Append(log, Request(1, 3));
        long upTo = log.Cut();
        foreach (string segment in new[] { "first.trc", "second.trc", "third.trc" })
        {
            log.Covers(upTo, segment);
            File.WriteAllText(Path.Combine(_dir, segment), "the segment");
        }
        Assert.Equal(("third.trc", "first.trc"), (Marked(shared: true).Segment, Marked(shared: true).Other));
        File.Delete(Path.Combine(_dir, "first.trc"));
        log.Covers(upTo, "fourth.trc");
        Assert.Equal(("fourth.trc", "second.trc"), (Marked(shared: true).Segment, Marked(shared: true).Other));

        FileRefusal.ForTest.Value = static (path, access) => path.EndsWith("second.trc", StringComparison.Ordinal) && access == FileRefusal.Access.Look ? new IOException("test") : null;
        File.Delete(Path.Combine(_dir, "third.trc"));
        log.Covers(upTo, "fifth.trc");
        FileRefusal.ForTest.Value = null;
        Assert.Equal(("fifth.trc", "second.trc"), (Marked(shared: true).Segment, Marked(shared: true).Other));
        Restart(log, out var found);
        Assert.Empty(found);
    }

    /// <summary>A file with a damaged head whose spans are in a segment is no loss, and is not said to be one. Whose it is cannot be told: it stays.</summary>
    [Fact]
    public void A_damaged_file_that_is_in_a_segment_is_not_said_to_be_a_loss()
    {
        var log = Open();
        Append(log, Request(1, 3));
        long upTo = log.Cut();
        Append(log, Request(2, 3));
        log.Covers(upTo, "a segment.trc");
        log.Dispose();
        File.WriteAllText(Path.Combine(_dir, "a segment.trc"), "the segment");
        byte[] bytes = File.ReadAllBytes(PathOf(1));
        bytes[0] ^= 1;
        bytes[SpanLog.FileHead + 1] ^= 1;
        File.WriteAllBytes(PathOf(1), bytes);

        Restart(null, out var found);
        SpanLogFiles.AssertSame(Request(2, 3), found);
        Assert.Equal([SpanLog.NameOf(1), SpanLog.NameOf(2)], LogFiles());
        Assert.Contains("Nothing is missing if", Assert.Single(_lines.Above(LogLevel.Warning)));
        Assert.Empty(_lines.Of(LogLevel.Error));
    }

    /// <summary>Whatever goes wrong at the end, the directory is free for the next server: the files are closed, and the mark that kept others off.</summary>
    [Fact]
    public void A_log_whose_end_fails_keeps_no_file_open()
    {
        var log = Open();
        Append(log, Request(1, 3));
        long upTo = log.Cut();
        Append(log, Request(2, 3));
        log.LetGo(upTo, isSafe: false);
        log.SyncDirectory = static _ => throw new InvalidOperationException("test");
        Assert.Throws<InvalidOperationException>(log.Dispose);
        log.Dispose();
        using (File.Open(PathOf(2), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Restart(null, out var found);
        SpanLogFiles.AssertSame([.. Request(1, 3), .. Request(2, 3)], found);
    }

    [Fact]
    public void Spans_come_in_while_files_are_cut_and_let_go_of()
    {
        // One thread writes, another flushes: all frames the flushes did not take along are there at the end, and only those.
        var log = Open();
        var frames = new List<(long File, SpanIngestItem[] Spans)>();
        long upTo = 0;
        var flushes = Task.Run(() =>
        {
            for (int i = 0; i < 100; i++)
            {
                long cut = log.Cut();
                if (i % 2 == 0) log.Covers(cut, "none.trc");
                log.LetGo(cut);
                upTo = cut;
            }
        });
        int written = 0;
        while (!flushes.IsCompleted || written < 500)
        {
            var request = Request(written, 1 + written % 7);
            frames.Add((Append(log, request), request));
            written++;
        }
        flushes.GetAwaiter().GetResult();
        for (int i = 0; i < 20; i++) frames.Add((Append(log, Request(i, 3)), Request(i, 3)));

        Assert.Equal(100, upTo);
        Assert.InRange(frames.Select(static f => f.File).Distinct().Count(), 5, 101);
        Assert.Equal(frames.Select(static f => f.File), frames.Select(static f => f.File).Order());
        Restart(log, out var found);
        SpanLogFiles.AssertSame([.. frames.Where(f => f.File > upTo).SelectMany(static f => f.Spans)], found);
    }

    // ── Other files ──────────────────────────────────────────────────

    [Theory]
    [InlineData("spans-000001.wal", 1)]
    [InlineData("spans-999999.wal", 999_999)]
    [InlineData("spans-1000000.wal", 1_000_000)]
    [InlineData("spans-9223372036854775806.wal", 9_223_372_036_854_775_806)]
    [InlineData("spans-000000.wal", 0)]
    [InlineData("spans-1.wal", 0)]
    [InlineData("spans-0000001.wal", 0)]
    [InlineData("spans--00001.wal", 0)]
    [InlineData("spans- 00001.wal", 0)]
    [InlineData("spans-9223372036854775808.wal", 0)]
    [InlineData("spans.wal", 0)]
    [InlineData("spans-.wal", 0)]
    [InlineData("Spans-000001.wal", 1)]                          // the same file, where a file system does not tell the letters apart
    [InlineData("SPANS-000012.WAL", 12)]
    [InlineData("spans-000001.wal.tmp", 0)]
    [InlineData("spans-00000a.wal", 0)]
    public void The_name_says_the_number(string name, long number)
    {
        Assert.Equal(number > 0, SpanLog.TryParseName(name, out long parsed));
        if (number > 0)
        {
            Assert.Equal(number, parsed);
            Assert.Equal(name, SpanLog.NameOf(number), ignoreCase: true);
        }
    }

    /// <summary>Somebody has copied the files with a tool that writes names in its own way: they are the log's all the same, and none of them is in the way of the next.</summary>
    [Fact]
    public void Files_whose_names_are_in_other_letters_are_the_logs()
    {
        if (!OperatingSystem.IsWindows()) return;                // elsewhere those are other files, which are in nobody's way
        var log = Open();
        Append(log, Request(1, 2));
        log.Dispose();
        string other = Path.Combine(_dir, SpanLog.NameOf(1).ToUpperInvariant());
        File.Move(PathOf(1), other + ".tmp");
        File.Move(other + ".tmp", other);
        log = Restart(null, out var found);
        SpanLogFiles.AssertSame(Request(1, 2), found);
        Assert.Equal(2, log.Number);
        Append(log, Request(2, 2));
        log.LetGo(log.Cut());
        Assert.Equal([SpanLogMark.FileName], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public void Files_that_are_not_the_logs_are_left_alone()
    {
        string[] others = ["spans-1.wal", "spans-abc.wal", "metrics.wal", "spans-000001.wal.bak"];
        foreach (string name in others) File.WriteAllText(Path.Combine(_dir, name), name);
        var log = Restart(null, out var found);
        Assert.Empty(found);
        Assert.Equal(1, log.Number);
        Append(log, Request(1, 1));
        log.LetGo(log.Cut());
        foreach (string name in others) Assert.Equal(name, File.ReadAllText(Path.Combine(_dir, name)));
        Assert.Empty(_lines.Of(LogLevel.Warning));
    }

    /// <summary>
    /// After a later release was put back to this one: what it had not flushed is that release's to read. This one says so, writes
    /// under other numbers, and deletes nothing of it, whatever its own flushes let go of.
    /// </summary>
    [Fact]
    public void The_log_of_a_later_release_is_left_as_it_is()
    {
        var log = Open();
        Append(log, Request(1, 2));
        log.Cut();
        Append(log, Request(2, 2));
        log.Dispose();
        byte[] later = File.ReadAllBytes(PathOf(2));
        BinaryPrimitives.WriteUInt16LittleEndian(later.AsSpan(4), SpanLog.Version + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(later.AsSpan(SpanLog.FileHead - 4), Crc32c.Append(0, later.AsSpan(0, SpanLog.FileHead - 4)));
        File.WriteAllBytes(PathOf(2), later);

        log = Restart(null, out var found);
        SpanLogFiles.AssertSame(Request(1, 2), found);
        Assert.Contains(SpanLog.NameOf(2), Assert.Single(_lines.Of(LogLevel.Error)));
        Assert.Equal(3, log.Number);
        Append(log, Request(3, 2));
        long upTo = log.Cut();
        log.Covers(upTo, "a segment.trc");
        File.WriteAllText(Path.Combine(_dir, "a segment.trc"), "the segment");
        log.LetGo(upTo);
        Assert.Equal([SpanLog.NameOf(2)], LogFiles());
        log = Restart(log, out found);
        Assert.Empty(found);
        Assert.Equal(later, ReadShared(PathOf(2)));

        // The mark of that release knows of it: when it says the file is in a segment, it is.
        log.Dispose();
        using (var mark = SpanLogMark.Open(_dir)) mark.Say(new SpanLogMark.Words(2, 0, null, SpanLog.Version + 1));
        BinaryPrimitives.WriteUInt16LittleEndian(later.AsSpan(4), SpanLog.Version);
        BinaryPrimitives.WriteUInt32LittleEndian(later.AsSpan(SpanLog.FileHead - 4), Crc32c.Append(0, later.AsSpan(0, SpanLog.FileHead - 4)));
        File.WriteAllBytes(PathOf(2), later);
        log = Restart(null, out found);
        Assert.Empty(found);
        Assert.Empty(LogFiles());

        // And this one's says so as well until its own flush is over: one of that release's files that would not go is not read again when that is back.
        Append(log, Request(4, 2));
        log.Covers(upTo = log.Cut(), "another.trc");
        Assert.Equal(new SpanLogMark.Words(2, upTo, "another.trc", SpanLog.Version, DoneVersion: SpanLog.Version + 1), Marked(shared: true));
    }

    /// <summary>
    /// A log of version 4 has the same rows, but that none of them says there is more behind its attributes. What a server of that release had not flushed is read
    /// by this one, which goes on in a file of its own.
    /// </summary>
    [Fact]
    public void The_log_of_version_4_is_read()
    {
        var log = Open();
        var spans = SpanLogFiles.Random(new Random(3), 40, more: false);
        Append(log, spans);
        log.Dispose();
        byte[] earlier = File.ReadAllBytes(PathOf(1));
        Assert.Equal(5, BinaryPrimitives.ReadUInt16LittleEndian(earlier.AsSpan(4)));
        BinaryPrimitives.WriteUInt16LittleEndian(earlier.AsSpan(4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(earlier.AsSpan(SpanLog.FileHead - 4), Crc32c.Append(0, earlier.AsSpan(0, SpanLog.FileHead - 4)));
        File.WriteAllBytes(PathOf(1), earlier);

        log = Restart(null, out var found);
        SpanLogFiles.AssertSame(spans, found);
        Assert.Empty(_lines.Above(LogLevel.Information));
        var more = SpanLogFiles.Random(new Random(4), 40);
        Assert.Contains(more, static s => s.MoreBytes.Length > 0);
        Append(log, more);
        Restart(log, out found);
        SpanLogFiles.AssertSame([.. spans, .. more], found);
        Assert.Equal(earlier, ReadShared(PathOf(1)));
    }

    /// <summary>
    /// And as this release after an earlier one was put back: that one left these files alone and gave its own the numbers after them. What it says is done
    /// are its own.
    /// </summary>
    [Fact]
    public void What_an_earlier_release_says_in_the_mark_is_not_said_of_the_log_of_a_later_one()
    {
        var log = Open();
        Append(log, Request(1, 2));
        log.Dispose();
        using (var mark = SpanLogMark.Open(_dir)) mark.Say(new SpanLogMark.Words(3, 0, null, SpanLog.Version - 1));

        log = Restart(null, out var found);
        SpanLogFiles.AssertSame(Request(1, 2), found);
        Assert.Equal([SpanLog.NameOf(1)], LogFiles());
        Assert.Equal(4, log.Number);
        log.LetGo(log.Cut());
        Assert.Empty(LogFiles());
    }

    /// <summary>
    /// They are in no segment before a flush of this release has come to its end. The mark that is written ahead of it does not say that they are: a start after
    /// one that was cut off has them, and not a second time when the segment got its name.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_log_that_an_earlier_release_passed_over_is_done_with_once_a_flush_is(bool isNamed)
    {
        const int Earlier = SpanLog.Version - 1;
        var log = Open();
        Append(log, Request(1, 2));
        log.Dispose();
        using (var mark = SpanLogMark.Open(_dir)) mark.Say(new SpanLogMark.Words(3, 0, null, Earlier));

        log = Restart(null, out _);
        Append(log, Request(2, 2));
        long upTo = log.Cut();
        log.Covers(upTo, "a segment.trc");
        Assert.Equal(new SpanLogMark.Words(3, upTo, "a segment.trc", SpanLog.Version, DoneVersion: Earlier), Marked(shared: true));
        if (isNamed) File.WriteAllText(Path.Combine(_dir, "a segment.trc"), "the segment");
        log = Restart(log, out var found);
        SpanLogFiles.AssertSame(isNamed ? [] : [.. Request(1, 2), .. Request(2, 2)], found);

        // And another start in the same place still has them. After the flush the mark speaks of all there is.
        log = Restart(log, out found);
        Assert.Equal(isNamed ? 0 : 4, found.Count);
        Append(log, Request(3, 2));
        log.Covers(upTo = log.Cut(), "the next.trc");
        log.LetGo(upTo);
        Assert.Empty(LogFiles());
        Append(log, Request(4, 2));
        long next = log.Cut();
        log.Covers(next, "the last.trc");
        Assert.Equal(new SpanLogMark.Words(upTo, next, "the last.trc", SpanLog.Version), Marked(shared: true));
        Restart(log, out found);
        SpanLogFiles.AssertSame(Request(4, 2), found);
        Assert.Empty(_lines.Above(LogLevel.Information));
    }

    /// <summary>
    /// A start writes the mark where a file that is done with will not go. Of an earlier release's file it says so, and not of the log which that release passed over.
    /// </summary>
    [Fact]
    public void An_earlier_releases_file_that_will_not_go_says_nothing_of_the_log_it_passed_over()
    {
        if (!OperatingSystem.IsWindows()) return;                // elsewhere a file that is open can be deleted
        var log = Open();
        Append(log, Request(1, 2));
        log.Cut();
        Append(log, Request(2, 2));
        log.Dispose();
        SaysItIsOf(PathOf(2), SpanLog.Version - 1);
        using (var mark = SpanLogMark.Open(_dir)) mark.Say(new SpanLogMark.Words(2, 0, null, SpanLog.Version - 1));

        List<SpanIngestItem> found;
        using (new FileStream(PathOf(2), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            for (int start = 0; start < 3; start++)
            {
                Restart(null, out found).Dispose();
                SpanLogFiles.AssertSame(Request(1, 2), found, $"start {start}");
            }
        }
        Restart(null, out found);
        SpanLogFiles.AssertSame(Request(1, 2), found);
        Assert.Equal([SpanLog.NameOf(1)], LogFiles());
    }

    /// <summary>
    /// Whether a file is of the release that says it is done with can only be seen in it. One that cannot be opened may be the one that was passed over: the server
    /// does not start without its spans, as with any other. And of one that nobody can read it is not said that nothing is missing.
    /// </summary>
    [Fact]
    public void A_file_that_cannot_be_read_may_be_the_one_an_earlier_release_passed_over()
    {
        var log = Open();
        Append(log, Request(1, 2));
        log.Dispose();
        using (var mark = SpanLogMark.Open(_dir)) mark.Say(new SpanLogMark.Words(3, 0, null, SpanLog.Version - 1));

        FileRefusal.ForTest.Value = (path, access) => path == PathOf(1) && access == FileRefusal.Access.Open ? new IOException("test") : null;
        Assert.Throws<IOException>(Open);
        FileRefusal.ForTest.Value = null;
        Restart(null, out var found).Dispose();
        SpanLogFiles.AssertSame(Request(1, 2), found);
        Assert.Empty(_lines.Above(LogLevel.Information));

        byte[] bytes = File.ReadAllBytes(PathOf(1));
        bytes[0] ^= 1;
        bytes[SpanLog.FileHead] ^= 1;
        File.WriteAllBytes(PathOf(1), bytes);
        Restart(null, out found);
        Assert.Empty(found);
        Assert.Contains("are missing", Assert.Single(_lines.Of(LogLevel.Error)));
        Assert.Empty(_lines.Of(LogLevel.Warning));
        Assert.Equal(bytes, ReadShared(PathOf(1)));
    }

    /// <summary>Has the head of a file say that it is of another version.</summary>
    private static void SaysItIsOf(string path, int version)
    {
        byte[] bytes = File.ReadAllBytes(path);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), (ushort)version);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(SpanLog.FileHead - 4), Crc32c.Append(0, bytes.AsSpan(0, SpanLog.FileHead - 4)));
        File.WriteAllBytes(path, bytes);
    }

    [Fact]
    public void A_second_server_over_the_directory_does_not_start()
    {
        var log = Open();
        Append(log, Request(1, 2));
        Assert.Throws<IOException>(() => SpanLog.Open(_dir, _lines));
        Append(log, Request(2, 2));
        Restart(log, out var found);
        Assert.Equal(4, found.Count);
    }

    // ── The mark ─────────────────────────────────────────────────────

    private static readonly SpanLogMark.Words
        One = new(5, 9, "0199-a-segment.trc", SpanLog.Version), Two = new(9, 12, "0199-the-next.trc", SpanLog.Version, Other: "0198-tried-before-it.trc"), Three = new(12, 0, null, SpanLog.Version);

    /// <summary>What the mark says to the next start.</summary>
    /// <param name="shared">A log has it open: a copy is read.</param>
    private SpanLogMark.Words Marked(bool shared = false)
    {
        string dir = _dir;
        if (shared) Directory.CreateDirectory(dir = Path.Combine(_dir, "copy"));
        if (shared) File.WriteAllBytes(Path.Combine(dir, SpanLogMark.FileName), ReadShared(Path.Combine(_dir, SpanLogMark.FileName)));
        using var mark = SpanLogMark.Open(dir);
        return mark.Found;
    }

    [Fact]
    public void The_mark_says_what_was_said_last()
    {
        Assert.Equal(default, Marked());
        using (var mark = SpanLogMark.Open(_dir))
        {
            mark.Say(One);
            mark.Say(Two);
        }
        Assert.Equal(Two, Marked());
        using (var mark = SpanLogMark.Open(_dir)) mark.Say(Three);
        Assert.Equal(Three, Marked());
        Assert.Equal(1_024, new FileInfo(Path.Combine(_dir, SpanLogMark.FileName)).Length);
    }

    [Fact]
    public void A_mark_cut_off_while_it_was_written_says_what_was_said_before()
    {
        string path = Path.Combine(_dir, SpanLogMark.FileName);
        using (var mark = SpanLogMark.Open(_dir)) { mark.Say(One); mark.Say(Two); }
        byte[] before = File.ReadAllBytes(path);
        using (var mark = SpanLogMark.Open(_dir)) mark.Say(Three);
        byte[] after = File.ReadAllBytes(path);

        int first = Enumerable.Range(0, after.Length).First(i => after[i] != before[i]), place = first / 512 * 512;
        for (int written = 0; written <= 512; written += written < 40 || written > 500 ? 1 : 23)
        {
            byte[] torn = [.. before];
            after.AsSpan(place, written).CopyTo(torn.AsSpan(place));
            File.WriteAllBytes(path, torn);
            var said = Marked();
            Assert.True(said == Two || (said == Three && torn.AsSpan().SequenceEqual(after)), $"after {written} bytes it says {said}");
        }
        // And a damaged one the same: at worst nothing is said, which only means that more is read back.
        for (int at = 0; at < after.Length; at += at % 512 is < 40 or > 500 ? 1 : 23)
        {
            byte[] damaged = [.. after];
            damaged[at] ^= 0x10;
            File.WriteAllBytes(path, damaged);
            Assert.Contains(Marked(), new[] { Two, Three });
        }
        // Something else that has a checksum in the same place, and names that are longer than there is room for.
        foreach (var (field, value) in new[] { (0, 0), (6, SpanLogMark.LongestName + 1), (6, ushort.MaxValue), (52, SpanLogMark.LongestName + 1), (52, ushort.MaxValue) })
        {
            byte[] other = [.. after];
            for (int at = 0; at < other.Length; at += 512)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(other.AsSpan(at + field), (ushort)value);
                BinaryPrimitives.WriteUInt32LittleEndian(other.AsSpan(at + 508), Crc32c.Append(0, other.AsSpan(at, 508)));
            }
            File.WriteAllBytes(path, other);
            Assert.Equal((field, value, default), (field, value, Marked()));
        }
        File.WriteAllBytes(path, new byte[1_024]);
        Assert.Equal(default, Marked());
        File.WriteAllBytes(path, [1, 2, 3]);
        Assert.Equal(default, Marked());
    }

    [Fact]
    public void Numbers_go_on_from_those_the_mark_knows_of()
    {
        // All files are gone: a new one must not come under a number the mark says is in a segment.
        var log = Open();
        Append(log, Request(1, 1));
        long upTo = log.Cut();
        log.Covers(upTo, "a segment.trc");
        log.LetGo(upTo);
        log = Restart(log, out _);
        Assert.Equal(upTo + 1, log.Number);
        File.WriteAllText(Path.Combine(_dir, "a segment.trc"), "the segment");
        Append(log, Request(2, 1));
        Restart(log, out var found);
        SpanLogFiles.AssertSame(Request(2, 1), found);
    }

    // ── What it costs ────────────────────────────────────────────────

    [Fact]
    public void Taking_spans_in_allocates_nothing()
    {
        var log = Open();
        var requests = Enumerable.Range(0, 64).Select(static i => Request(i, 20)).ToArray();
        void Take(int i)
        {
            var batch = new ItemSpanBatch(requests[i % requests.Length]);
            log.Append(ref batch, 0, batch.Count);
            batch.Dispose();
        }
        for (int i = 0; i < 64; i++) Take(i);
        long fewest = AllocationWindows.Measure(1_024, _ => { for (int i = 0; i < 64; i++) Take(i); }).Fewest;
        Assert.True(fewest < 1_024, $"64 frames allocate {fewest} bytes");
    }
}
