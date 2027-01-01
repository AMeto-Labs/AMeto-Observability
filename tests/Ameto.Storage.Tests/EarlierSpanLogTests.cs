using System.Buffers.Binary;
using System.Text;
using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Storage.Tests;

/// <summary>
/// THE SPAN LOG OF EARLIER RELEASES IS READ ONCE MORE, at the start after an update that finds spans in it: what the server before had taken
/// in and not flushed is there, whichever release wrote it and wherever it stopped, and a release that is put back finds its
/// file as it left it until the spans are in a segment.
///
/// <para>Nothing writes these files any more, so they are made here byte by byte. That this is how those releases made them
/// is said by one of their own (<see cref="A_log_a_release_wrote"/>).</para>
/// </summary>
public sealed class EarlierSpanLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-earlierlog-" + Guid.NewGuid().ToString("N"));
    private readonly SpanLogLines _lines = new();

    public EarlierSpanLogTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        FileRefusal.ForTest.Value = null;
        TestDataDirectory.Delete(_dir);
    }

    private string LogPath => Path.Combine(_dir, EarlierSpanLog.FileName);

    private List<SpanIngestItem> Read(byte[] file)
    {
        _lines.Clear();
        File.WriteAllBytes(LogPath, file);
        var spans = new List<SpanIngestItem>();
        EarlierSpanLog.Read(LogPath, _lines, (in span, name, service, attributes, more) => spans.Add(SpanLogFiles.ItemOf(in span, name, service, attributes, more)));
        Assert.Equal(file, File.ReadAllBytes(LogPath));          // as it was found
        return spans;
    }

    private static ulong[] Ids(IEnumerable<SpanIngestItem> spans) => [.. spans.Select(static s => s.SpanId.RawValue)];

    // ── The files, as those releases made them ───────────────────────

    /// <summary>An entry of 100 bytes, or of 96 in v1: a step of a move ends where an entry does.</summary>
    private static SpanIngestItem Span(int id) => new()
    {
        TraceId           = new TraceId((ulong)id * 0x9E3779B97F4A7C15UL + 1, (ulong)id),
        SpanId            = new SpanId((ulong)id),
        ParentSpanId      = new SpanId((ulong)id + 7),
        StartTimeUnixNano = 1_785_300_000_000_000_000L + id,
        DurationNanos     = 1_000 + id,
        Name              = $"op-{id:D7}",
        ServiceName       = "svc-01",
        Kind              = SpanKind.Server,
        HttpStatusCode    = 200,
        AttributesBytes   = [0x81, 0xA1, (byte)'k', 0xC4, 11, .. new byte[7], .. BitConverter.GetBytes(id * 31)],
    };

    private static SpanIngestItem[] Spans(int first, int count) => [.. Enumerable.Range(first, count).Select(Span)];

    private static byte[] Entry(SpanIngestItem s, uint generation, int version)
    {
        byte[] name = Encoding.UTF8.GetBytes(s.Name), service = Encoding.UTF8.GetBytes(s.ServiceName);
        int head = version == 1 ? 64 : 68;
        var e = new byte[head + name.Length + service.Length + s.AttributesBytes.Length];
        s.TraceId.WriteTo(e.AsSpan(0, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(e.AsSpan(16), s.SpanId.RawValue);
        BinaryPrimitives.WriteUInt64LittleEndian(e.AsSpan(24), s.ParentSpanId.RawValue);
        BinaryPrimitives.WriteInt64LittleEndian (e.AsSpan(32), s.StartTimeUnixNano);
        BinaryPrimitives.WriteInt64LittleEndian (e.AsSpan(40), s.DurationNanos);
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(48), (uint)s.AttributesBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(52), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(54), (ushort)service.Length);
        BinaryPrimitives.WriteInt16LittleEndian (e.AsSpan(56), s.HttpStatusCode);
        e[58] = (byte)s.Kind;
        e[59] = (byte)s.Status;
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(60), generation);
        name.CopyTo(e, head);
        service.CopyTo(e, head + name.Length);
        s.AttributesBytes.CopyTo(e, head + name.Length + service.Length);
        if (version > 1) BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(64), Crc32c.Append(Crc32c.Append(0, e.AsSpan(0, 64)), e.AsSpan(68)));
        return e;
    }

    private static byte[] Entries(int version, params (SpanIngestItem Span, uint Generation)[] entries) =>
        [.. entries.SelectMany(e => Entry(e.Span, e.Generation, version))];

    /// <summary>What the head of a v3 log says.</summary>
    /// <param name="Of">0: its checksums are right. 1 and 2: only the first is, or the second: the change of a field that was under way.</param>
    private record struct Head(uint Generation, long End, long From = 0, long Length = 0, long Done = 0, int Of = 0);

    private const int HeadV3 = 64, HeadV2 = 32, Slack = 64 * 1024;

    /// <summary>A whole file: its head, its entries, and the room behind them that was mapped and not written to.</summary>
    private static byte[] FileOf(int version, Head head, byte[] entries)
    {
        int headBytes = version == 3 ? HeadV3 : HeadV2;
        var file = new byte[headBytes + entries.Length + Slack];
        BinaryPrimitives.WriteUInt32LittleEndian(file, 0x52_44_53_57);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(4), (ushort)version);
        BinaryPrimitives.WriteInt64LittleEndian (file.AsSpan(8), headBytes + head.End);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(16), head.Generation);
        entries.CopyTo(file, headBytes);
        if (version < 3) return file;

        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(32), head.From);
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(40), head.Length);
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(48), head.Done);
        Seal(file, head.Of);
        return file;
    }

    private static void Seal(byte[] file, int of = 0)
    {
        byte[] h = file[..HeadV3];
        if (BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(40)) == 0) { h.AsSpan(32, 8).Clear(); h.AsSpan(48, 8).Clear(); }
        uint crc = Crc32c.Append(Crc32c.Append(0, h.AsSpan(0, 8)), h.AsSpan(16, 40));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(56), of == 2 ? ~crc : crc);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(60), of == 1 ? ~crc : crc);
    }

    /// <summary>
    /// The used part of a file v1.0.7.166 wrote: a flush of two spans was done, the two that came in behind them moved to the front, another flush
    /// begun and one more span taken in when it was closed.
    /// </summary>
    [Fact]
    public void A_log_a_release_wrote()
    {
        byte[] file = Convert.FromBase64String(
            "V1NEUgMAAABsAQAAAAAAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAxAi+gMQIvptXGOtyMPBpAAAAAAAAAMjIAAAAAAAA"
          + "AM8AAAAAAAAAyECBHeSoxhiwBAAAAAAAABAAAAAKAAYAyAACAAIAAADcuqVwb3AtMDAwMDIwMHN2Yy0wMYGha8QLAAAAAAAAADgYAAA5jpKk8Xtsfg"
          + "AAAAAAAADJyQAAAAAAAADQAAAAAAAAAMlAgR3kqMYYsQQAAAAAAAAQAAAACgAGAMgAAgACAAAAgN/pp29wLTAwMDAyMDFzdmMtMDGBoWvECwAAAAAA"
          + "AABXGAAAaQKlYStJaJ0AAAAAAAABLCwBAAAAAAAAMwEAAAAAAAAsQYEd5KjGGBQFAAAAAAAAEAAAAAoABgDIAAIAAwAAAEyMi0hvcC0wMDAwMzAwc3"
          + "ZjLTAxgaFrxAsAAAAAAAAAVCQAAA==");
        SpanLogFiles.AssertSame([Span(200), Span(201), Span(300)], Read(file));
        Assert.Empty(_lines.Above(LogLevel.Information));
        // And the files made here are such ones.
        byte[] made = FileOf(3, new Head(2, 300), Entries(3, (Span(200), 2u), (Span(201), 2u), (Span(300), 3u)));
        Assert.Equal(file, made[..file.Length]);
    }

    // ── Every release's ──────────────────────────────────────────────

    /// <summary>Every field, of the two flushes whose spans are in no segment for sure; those of flushes that were done are not taken.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void The_spans_of_the_last_two_flushes_are_read_as_they_were_written(int version)
    {
        var spans = SpanLogFiles.Random(new Random(version), 60, more: false);
        foreach (uint generation in new uint[] { 5, 1, uint.MaxValue })
        {
            uint next = generation == uint.MaxValue ? 1 : generation + 1, before = generation == 1 ? uint.MaxValue : generation - 1;
            byte[] entries = Entries(version, [.. spans.Select((s, i) => (s, i < 20 ? before : i < 40 ? generation : next))]);
            SpanLogFiles.AssertSame(spans[20..], Read(FileOf(version, new Head(generation, entries.Length), entries)), $"v{version}, flush {generation}");
            Assert.Empty(_lines.Above(LogLevel.Information));
        }
    }

    [Fact]
    public void Spans_written_after_a_stop_within_a_flush_are_of_the_flush_before_and_are_read_too()
    {
        // The start after such a stop went on writing under the head's number, behind entries of the next.
        var file = FileOf(3, new Head(4, 600), Entries(3, [.. Spans(100, 6).Select(static (s, i) => (s, i is 2 or 3 ? 5u : 4u))]));
        Assert.Equal(Ids(Spans(100, 6)), Ids(Read(file)));
    }

    // ── Stopped while it moved its entries to the front ──────────────

    /// <summary>
    /// Every state of the file a stop within a move can have left. A flush of <c>flushed</c> spans was done, <c>tail</c> had come in
    /// behind them and were being moved to the front, a step of at most what the flushed took at a time. From the moment the
    /// move is written down, all of the tail and nothing of the flushed is read; before it, both.
    /// </summary>
    [Theory]
    [InlineData(6, 4)]                                           // one step
    [InlineData(2, 5)]                                           // steps of 200, 200 and 100 bytes
    [InlineData(3, 3)]
    [InlineData(1, 8)]
    public void A_move_that_was_cut_off_is_finished(int flushed, int tail)
    {
        const uint Generation = 7;
        var before = Spans(100, flushed);
        var after  = Spans(200, tail);
        byte[] entries = [.. Entries(3, [.. before.Select(static s => (s, Generation))]), .. Entries(3, [.. after.Select(static s => (s, Generation + 1))])];
        long from = flushed * 100L, length = tail * 100L;

        void Expect(string when, Head head, byte[] data, bool isBefore = false)
        {
            for (int of = 0; of <= 2; of++)
            {
                SpanLogFiles.AssertSame(isBefore ? [.. before, .. after] : after, Read(FileOf(3, head with { Of = of }, data)), when);
                Assert.Empty(_lines.Above(LogLevel.Information));
            }
            // The number of the flush is damaged besides: the entries know theirs. Spans of the flush that is done may be read again.
            byte[] rotted = FileOf(3, head, data);
            BinaryPrimitives.WriteUInt32LittleEndian(rotted.AsSpan(16), 0xDEAD_BEEF);
            SpanLogFiles.AssertSame(isBefore ? [.. before, .. after] : after, Read(rotted), $"{when}, and the head is damaged");
            Assert.Contains("is damaged", Assert.Single(_lines.Above(LogLevel.Error)));
        }

        byte[] Moved(long done, int into)
        {
            byte[] data = [.. entries];
            entries.AsSpan((int)from, (int)done).CopyTo(data);
            // A step reads what those before it have left, and copies from its first byte on.
            int step = (int)Math.Min(from, length - done);
            data.AsSpan((int)(from + done), Math.Min(into, step)).ToArray().CopyTo(data, (int)done);
            return data;
        }

        Expect("nothing is written down", new Head(Generation, from + length), entries, isBefore: true);
        for (long done = 0; ; done = Math.Min(done + from, length))
        {
            foreach (int into in done == length ? [0] : new[] { 0, 1, 50, 99, 100, 130, (int)from - 1, (int)from })
                Expect($"{done} moved, and {into} of the next step", new Head(Generation, from + length, from, length, done), Moved(done, into));
            if (done == length) break;
        }
        byte[] moved = Moved(length, 0);
        Expect("the new end is written", new Head(Generation, length, from, length, length), moved);
        Expect("the move is crossed out", new Head(Generation, length, from, 0, length), moved);
        // The number 0 where the entries end, when there is room for an entry there.
        if (moved.Length - length >= 68) BinaryPrimitives.WriteUInt32LittleEndian(moved.AsSpan((int)length + 60), 0);
        Expect("the end is marked", new Head(Generation, length, from, 0, length), moved);
        Expect("the flush is done", new Head(Generation + 1, length, from, 0, length), moved);
    }

    [Fact]
    public void A_move_that_does_not_fit_the_file_is_not_made()
    {
        byte[] entries = Entries(3, [.. Spans(100, 6).Select(static s => (s, 1u)), .. Spans(200, 4).Select(static s => (s, 2u))]);
        long room = entries.Length + Slack;
        foreach (var (from, length, done) in new[] { (600L, room, 0L), (-1, 400, 0), (0, 400, 0), (600, -4, 0), (600, 400, 401), (600, 400, -1), (room - 399, 400, 0), (long.MaxValue, 2, 0) })
        {
            Assert.Equal(Ids([.. Spans(100, 6), .. Spans(200, 4)]), Ids(Read(FileOf(3, new Head(1, 1_000, from, length, done), entries))));
            Assert.Contains("what cannot be", Assert.Single(_lines.Above(LogLevel.Error)));
        }
    }

    /// <summary>In a damaged head a move is believed only if it is one a flush could have written down; read as it lies, the file still has what was moved.</summary>
    [Fact]
    public void A_move_no_flush_has_made_is_not_made_from_a_damaged_head()
    {
        byte[] entries = Entries(3, [.. Spans(100, 2).Select(static s => (s, 1u)), .. Spans(200, 5).Select(static s => (s, 2u))]);
        byte[] half    = [.. entries];
        entries.AsSpan(200, 200).CopyTo(half);
        half.AsSpan(400, 130).ToArray().CopyTo(half, 200);

        byte[] Damaged(Head head, byte[] data)
        {
            byte[] file = FileOf(3, head, data);
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(16), 0xDEAD_BEEF);
            return file;
        }

        // 50 bytes are never what was done after a step of 200.
        Assert.Equal([200, 201, 202], Ids(Read(Damaged(new Head(1, 700, 200, 500, 50), half))));
        Assert.Equal(2, _lines.Above(LogLevel.Error).Length);

        // All was moved and the new end written, and what was done says less: to go on from there would read what the later steps have written over.
        byte[] whole = [.. entries];
        entries.AsSpan(200, 500).CopyTo(whole);
        Assert.Equal([200, 201, 202, 203, 204], Ids(Read(Damaged(new Head(1, 500, 200, 500, 200), whole))));
        Assert.Equal(2, _lines.Above(LogLevel.Error).Length);
    }

    // ── Damaged ones ─────────────────────────────────────────────────

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void A_damaged_entry_ends_the_log_before_it(int version)
    {
        byte[] entries = Entries(version, [.. Spans(100, 5).Select(static s => (s, 1u))]);
        byte[] file    = FileOf(version, new Head(1, entries.Length), entries);
        int data = version == 3 ? HeadV3 : HeadV2;
        for (int at = 0; at < 100; at++)
        {
            byte[] damaged = [.. file];
            damaged[data + 300 + at] ^= 0x5A;
            Assert.Equal([100, 101, 102], Ids(Read(damaged)));
        }
        // The last one was never written: zeroes, or a part of it.
        for (int written = 0; written < 95; written += 9)
        {
            byte[] torn = [.. file];
            torn.AsSpan(data + 400 + written, 100 - written).Clear();
            Assert.Equal([100, 101, 102, 103], Ids(Read(torn)));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void An_end_that_is_wrong_makes_no_spans_and_a_file_that_is_too_short_loses_only_what_is_cut_off(int version)
    {
        int size = version == 1 ? 96 : 100, data = version == 3 ? HeadV3 : HeadV2;
        byte[] entries = Entries(version, [.. Spans(100, 5).Select(static s => (s, 1u))]);
        foreach (long end in new long[] { 5 * size + 40, 5 * size + 4_096, 5 * size + Slack, long.MaxValue - 100, 1L << 40 })
            Assert.Equal(5, Read(FileOf(version, new Head(1, end), entries)).Count);
        foreach (long end in new long[] { 0, -1, long.MinValue + 100, size - 1 })
            Assert.Empty(Read(FileOf(version, new Head(1, end), entries)));
        Assert.Equal(3, Read(FileOf(version, new Head(1, 3 * size), entries)).Count);

        byte[] file = FileOf(version, new Head(1, entries.Length), entries);
        for (int length = data; length <= data + entries.Length; length += 7)
            Assert.Equal((length - data) / size, Read(file[..length]).Count);

        // Where none was written the entries end, whatever lies behind: the end the head says was on the disk before they were.
        byte[] hole = [.. entries[..(2 * size)], .. new byte[version == 1 ? 64 : 68], .. entries[(2 * size)..]];
        Assert.Equal([100, 101], Ids(Read(FileOf(version, new Head(1, hole.Length), hole))));
    }

    /// <summary>One changed bit in the head of a v3 log costs no span: its fields have a checksum, and the entries say what they do not.</summary>
    [Theory]
    [InlineData("nothing",     6,  0x01, true)]
    [InlineData("number",      17, 0x40, true)]
    [InlineData("nothing",     20, 0x01, true)]
    [InlineData("nothing",     31, 0x80, true)]
    [InlineData("move from",   33, 0x01, false)]                 // there is no move: nothing reads it
    [InlineData("move length", 40, 0x08, true)]
    [InlineData("move done",   48, 0x10, false)]
    [InlineData("checksum",    57, 0x01, false)]                 // the other one is right
    [InlineData("checksum",    62, 0x01, false)]
    [InlineData("end",         13, 0x01, false)]                 // it has none; the entries end where they end
    public void A_changed_bit_in_the_head_costs_no_span(string field, int at, byte bit, bool isSaid)
    {
        byte[] entries = Entries(3, [.. Spans(100, 5).Select(static (s, i) => (s, i < 3 ? 1u : 2u))]);
        byte[] file    = FileOf(3, new Head(1, entries.Length), entries);
        file[at] ^= bit;
        Assert.True(Ids(Spans(100, 5)).SequenceEqual(Ids(Read(file))), field);
        Assert.Equal(isSaid, _lines.Above(LogLevel.Error).Any(static l => l.Contains("is damaged", StringComparison.Ordinal)));
    }

    /// <summary>The numbers go round: the newest is not the greatest, nor the last in the file.</summary>
    [Theory]
    [InlineData(5u, 4u)]
    [InlineData(uint.MaxValue, 1u)]
    [InlineData(1u, uint.MaxValue)]
    [InlineData(1u, 1u)]
    [InlineData(1u, 2u)]
    public void A_damaged_head_is_read_by_the_newest_of_the_entries_numbers(uint first, uint then)
    {
        byte[] entries = Entries(3, [.. Spans(100, 4).Select((s, i) => (s, i < 2 ? first : then))]);
        byte[] file    = FileOf(3, new Head(0xDEAD_BEEF, entries.Length, Of: 0), entries);
        file[57] ^= 1;
        file[61] ^= 1;
        Assert.Equal(Ids(Spans(100, 4)), Ids(Read(file)));
    }

    [Fact]
    public void What_is_no_log_of_an_earlier_release_is_said_and_left()
    {
        byte[] entries = Entries(3, (Span(1), 1u));
        byte[] sound   = FileOf(3, new Head(1, entries.Length), entries);
        foreach (var (at, to) in new[] { (0, (byte)'x'), (4, (byte)0), (4, (byte)4), (5, (byte)1) })
        {
            byte[] other = [.. sound];
            other[at] = to;
            Assert.Empty(Read(other));
            Assert.Contains("no span log this release can read", Assert.Single(_lines.Above(LogLevel.Error)));
        }
        Assert.Empty(Read(sound[..63]));
        Assert.Single(_lines.Above(LogLevel.Error));

        // One that was made and never written to.
        foreach (int length in new[] { 0, 1, 31 })
        {
            Assert.Empty(Read(new byte[length]));
            Assert.Empty(_lines.Above(LogLevel.Information));
        }
    }

    // ── At the start after the update ────────────────────────────────

    [Fact]
    public void Its_spans_come_before_those_of_the_logs_after_it_and_it_goes_with_the_first_flush()
    {
        byte[] entries = Entries(3, [.. Spans(100, 5).Select(static s => (s, 1u))]);
        byte[] file    = FileOf(3, new Head(1, entries.Length), entries);
        File.WriteAllBytes(LogPath, file);
        // An update that was stopped before its first flush: the spans it took in are in a log of its own.
        using (var log = SpanLog.Open(_dir, _lines))
        {
            Assert.Equal(Ids(Spans(100, 5)), Ids(SpanLogFiles.ReadAll(log)));
            Assert.Equal(2, log.Number);                         // it has the first
            var batch = new ItemSpanBatch(Spans(1, 3));
            log.Append(ref batch, 0, 3);
            batch.Dispose();
        }
        Assert.Equal(file, File.ReadAllBytes(LogPath));

        using (var log = SpanLog.Open(_dir, _lines))
        {
            long own = log.WrittenBytes;
            Assert.Equal(Ids([.. Spans(100, 5), .. Spans(1, 3)]), Ids(SpanLogFiles.ReadAll(log)));
            Assert.Equal(0, own);                                // nobody has looked yet
            Assert.Equal(entries.Length + new FileInfo(Path.Combine(_dir, SpanLog.NameOf(2))).Length, log.WrittenBytes);
            long upTo = log.Cut();
            log.Covers(upTo, "a segment.trc");
            Assert.True(File.Exists(LogPath));
            log.LetGo(upTo);
        }
        Assert.Equal([SpanLogMark.FileName], Directory.GetFiles(_dir).Select(Path.GetFileName));

        // The release before is put back, runs, and is stopped; then this one again. What the mark says is not said of that file.
        entries = Entries(3, [.. Spans(200, 5).Select(static s => (s, 1u))]);
        File.WriteAllBytes(LogPath, FileOf(3, new Head(1, entries.Length), entries));
        using (var mark = SpanLogMark.Open(_dir)) Assert.True(mark.Found.UpTo > 0);
        File.WriteAllText(Path.Combine(_dir, "a segment.trc"), "the segment");
        Assert.Equal(Ids(Spans(200, 5)), Ids(SpanLogFiles.ReadHere(_dir)));
    }

    /// <summary>At the first look, or at the second when its spans are to be read.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void One_that_cannot_be_read_ends_the_start_and_stays(int time)
    {
        byte[] entries = Entries(3, (Span(1), 1u));
        File.WriteAllBytes(LogPath, FileOf(3, new Head(1, entries.Length), entries));
        int opened = 0;
        FileRefusal.ForTest.Value = (path, access) => path == LogPath && access == FileRefusal.Access.Open && ++opened == time ? new IOException("test") : null;
        Assert.Throws<IOException>(() => SpanLogFiles.ReadHere(_dir));
        FileRefusal.ForTest.Value = null;
        Assert.Single(SpanLogFiles.ReadHere(_dir));
        Assert.True(File.Exists(LogPath));
    }

    /// <summary>
    /// Nobody knows what is in one this release cannot read, and it was said to be left: so no flush deletes it, and each start says it again. A later one than those
    /// this release knows is as unknown as a damaged one.
    /// </summary>
    [Theory]
    [InlineData(0, (byte)'x')]
    [InlineData(4, (byte)4)]
    public void One_that_is_not_known_for_a_log_stays_whatever_is_flushed(int at, byte to)
    {
        byte[] entries = Entries(3, (Span(1), 1u));
        byte[] unknown = FileOf(3, new Head(1, entries.Length), entries);
        unknown[at] = to;
        File.WriteAllBytes(LogPath, unknown);
        for (int start = 1; start <= 3; start++)
        {
            _lines.Clear();
            using var log = SpanLog.Open(_dir, _lines);
            Assert.Empty(SpanLogFiles.ReadAll(log));
            Assert.Contains("no span log this release can read", Assert.Single(_lines.Above(LogLevel.Warning)));
            FlushOf(log, 2 * start);
            FlushOf(log, 2 * start + 1);                         // the mark speaks of all logs up to the flush before
            Assert.Equal(unknown, File.ReadAllBytes(LogPath));
        }
        Assert.Equal([SpanLogMark.FileName, EarlierSpanLog.FileName], Directory.GetFiles(_dir).Select(static p => Path.GetFileName(p)!).Order(StringComparer.Ordinal));
    }

    /// <summary>A few spans come in and a flush has them in a segment.</summary>
    private static void FlushOf(SpanLog log, int first)
    {
        var batch = new ItemSpanBatch(Spans(first, 3));
        log.Append(ref batch, 0, 3);
        batch.Dispose();
        long upTo = log.Cut();
        log.Covers(upTo, $"{first}.trc");
        log.LetGo(upTo);
    }

    /// <summary>
    /// Somebody holds the file, so the flush that has its spans in a segment cannot delete it: the next starts do not take them back once more. The release before,
    /// put back meanwhile, has written to it since: what is in it then is new, and is read.
    /// </summary>
    [Fact]
    public void One_that_cannot_be_deleted_is_read_again_only_when_it_was_written_to_since()
    {
        if (!OperatingSystem.IsWindows()) return;                // elsewhere a file that is open can be deleted
        byte[] entries = Entries(3, [.. Spans(100, 5).Select(static s => (s, 1u))]);
        File.WriteAllBytes(LogPath, FileOf(3, new Head(1, entries.Length), entries));
        using (new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            for (int start = 1; start <= 3; start++)
            {
                using var log = SpanLog.Open(_dir, _lines);
                Assert.Equal(start == 1 ? 5 : 0, SpanLogFiles.ReadAll(log).Count);
                FlushOf(log, start);
                Assert.True(File.Exists(LogPath));
            }

        entries = [.. entries, .. Entries(3, (Span(200), 1u))];
        File.WriteAllBytes(LogPath, FileOf(3, new Head(1, entries.Length), entries));
        using (var log = SpanLog.Open(_dir, _lines))
        {
            Assert.Equal([100, 101, 102, 103, 104, 200], Ids(SpanLogFiles.ReadAll(log)));
            FlushOf(log, 1);
        }
        Assert.False(File.Exists(LogPath));

        // One of the same length that says another thing at its start: those logs grew by large steps, so that most are as long as each other.
        File.WriteAllBytes(LogPath, FileOf(3, new Head(1, entries.Length), entries));
        using (new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var log = SpanLog.Open(_dir, _lines))
        {
            Assert.Equal(6, SpanLogFiles.ReadAll(log).Count);
            FlushOf(log, 1);
        }
        File.WriteAllBytes(LogPath, FileOf(3, new Head(2, entries.Length), [.. Entries(3, [.. Spans(300, 6).Select(static s => (s, 2u))])]));
        Assert.Equal(Ids(Spans(300, 6)), Ids(SpanLogFiles.ReadHere(_dir)));
    }

    /// <summary>One that went, and is there again as it was: put back out of a copy of the directory. It is not the one a flush was done with.</summary>
    [Fact]
    public void One_that_went_and_is_there_again_is_read_again()
    {
        byte[] entries = Entries(3, [.. Spans(100, 5).Select(static s => (s, 1u))]);
        byte[] file    = FileOf(3, new Head(1, entries.Length), entries);
        File.WriteAllBytes(LogPath, file);
        using (var log = SpanLog.Open(_dir, _lines))
        {
            Assert.Equal(5, SpanLogFiles.ReadAll(log).Count);
            FlushOf(log, 1);
            Assert.False(File.Exists(LogPath));
            FlushOf(log, 2);
        }
        File.WriteAllBytes(LogPath, file);
        Assert.Equal(Ids(Spans(100, 5)), Ids(SpanLogFiles.ReadHere(_dir)));
        Assert.True(File.Exists(LogPath));
    }

    /// <summary>
    /// The release before was put back and has left spans, and so has this one, in the file after its last flush. There is no number left between that file and those that
    /// are done: the log has the next one, for with one that is done it would go unread.
    /// </summary>
    [Fact]
    public void One_that_comes_when_there_is_no_number_before_the_others_has_the_next()
    {
        using (var log = SpanLog.Open(_dir, _lines))
        {
            FlushOf(log, 1);
            var batch = new ItemSpanBatch(Spans(10, 3));
            Assert.Equal(2, log.Append(ref batch, 0, 3));
            batch.Dispose();
        }
        File.WriteAllText(Path.Combine(_dir, "1.trc"), "the segment");
        byte[] entries = Entries(3, [.. Spans(100, 5).Select(static s => (s, 1u))]);
        File.WriteAllBytes(LogPath, FileOf(3, new Head(1, entries.Length), entries));

        using (var log = SpanLog.Open(_dir, _lines))
        {
            Assert.Equal(Ids([.. Spans(10, 3), .. Spans(100, 5)]), Ids(SpanLogFiles.ReadAll(log)));
            Assert.Equal(4, log.Number);
            FlushOf(log, 2);
        }
        Assert.False(File.Exists(LogPath));
        Assert.Empty(_lines.Above(LogLevel.Warning));
    }

    /// <summary>The numbers of the log go on from the one it has, were it the only thing that has it: nothing was written behind it before the server stopped.</summary>
    [Fact]
    public void No_file_has_the_number_it_was_given()
    {
        byte[] entries = Entries(3, (Span(1), 1u));
        File.WriteAllBytes(LogPath, FileOf(3, new Head(1, entries.Length), entries));
        using (var mark = SpanLogMark.Open(_dir)) mark.Say(3, earlier: EarlierSpanLog.Look(LogPath) with { Number = 5 });
        using var log = SpanLog.Open(_dir, _lines);
        Assert.Equal(6, log.Number);
        Assert.Single(SpanLogFiles.ReadAll(log));
    }

    [Fact]
    public void One_is_the_same_as_another_when_it_is_as_long_and_begins_like_it()
    {
        EarlierLog Of(byte[] file)
        {
            File.WriteAllBytes(LogPath, file);
            return EarlierSpanLog.Look(LogPath);
        }
        byte[] entries = Entries(3, [.. Spans(100, 5).Select(static s => (s, 1u))]);
        byte[] file    = FileOf(3, new Head(1, entries.Length), entries), changed = [.. file];
        changed[HeadV3 + 450] ^= 1;
        var one = Of(file);
        Assert.True (Of(file).IsTheSameAs(one with { Number = 7 }));
        Assert.False(Of(changed).IsTheSameAs(one));
        Assert.False(Of([.. file, 0]).IsTheSameAs(one));
        Assert.False(Of(file[..^1]).IsTheSameAs(one));
        Assert.False(Of(file[..100]).IsTheSameAs(one));
    }

    /// <summary>The release before kept its log open for itself, to write to it. While it does this one does not start: it would take the spans of a server that runs.</summary>
    [Fact]
    public void A_server_of_an_earlier_release_that_still_runs_keeps_this_one_off()
    {
        byte[] entries = Entries(3, (Span(1), 1u));
        File.WriteAllBytes(LogPath, FileOf(3, new Head(1, entries.Length), entries));
        using (new FileStream(LogPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
        {
            Assert.Throws<IOException>(() => SpanLogFiles.ReadHere(_dir));
            Assert.True(File.Exists(LogPath));
        }
        Assert.Single(SpanLogFiles.ReadHere(_dir));
    }

    /// <summary>The release before made a new file of a still earlier one's log, under another name first. Stopped at that, it left the log as it was, and the file it had begun.</summary>
    [Fact]
    public void What_was_begun_to_be_made_of_a_still_earlier_log_goes()
    {
        byte[] entries = Entries(2, (Span(1), 1u), (Span(2), 1u));
        File.WriteAllBytes(LogPath, FileOf(2, new Head(1, entries.Length), entries));
        string begun = Path.Combine(_dir, "spans.wal.upgrade.tmp");
        File.WriteAllBytes(begun, FileOf(3, new Head(1, entries.Length), entries)[..90]);
        Assert.Equal([1, 2], Ids(SpanLogFiles.ReadHere(_dir, _lines)));
        Assert.False(File.Exists(begun));
        Assert.Empty(_lines.Above(LogLevel.Warning));
    }

    /// <summary>As every clean stop of those releases left it: a head, and no span of a flush that was not done. Or as a power loss may: it was given its length, and nothing of it had reached the disk.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_empty_one_goes_with_the_first_flush(bool isBlank)
    {
        File.WriteAllBytes(LogPath, isBlank ? new byte[Slack] : FileOf(3, new Head(7, 0), []));
        using var log = SpanLog.Open(_dir, _lines);
        Assert.Empty(SpanLogFiles.ReadAll(log));
        Assert.True(File.Exists(LogPath));                       // the release before may be put back
        FlushOf(log, 1);
        Assert.False(File.Exists(LogPath));
        Assert.Empty(_lines.Above(LogLevel.Warning));
    }

    /// <summary>One the file system will not say it has, and does open, is read as the log it is.</summary>
    [Fact]
    public void One_that_cannot_be_looked_at_is_not_taken_for_none()
    {
        byte[] entries = Entries(3, (Span(1), 1u), (Span(2), 1u));
        File.WriteAllBytes(LogPath, FileOf(3, new Head(1, entries.Length), entries));
        FileRefusal.ForTest.Value = (path, access) => path == LogPath && access == FileRefusal.Access.Look ? new IOException("test: the network path did not answer") : null;
        Assert.Equal([1UL, 2UL], Ids(SpanLogFiles.ReadHere(_dir)));
    }
}
