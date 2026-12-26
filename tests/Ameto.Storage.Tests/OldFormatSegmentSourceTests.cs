using System.Buffers.Binary;
using Ameto.Core;
using Ameto.Testing;
using K4os.Compression.LZ4;

namespace Ameto.Storage.Tests;

/// <summary>
/// The reader of log segments written before format v8 (<see cref="OldFormatSegmentSource"/>): what
/// the migration of those files reads them with. It hands out every row of a v4, v5, v6 or v7
/// file as it was written, and names a file whose bytes do not hold together as damaged before
/// it hands out a row of it wrong.
/// </summary>
public sealed class OldFormatSegmentSourceTests : IDisposable
{
    private const long Most = 64 * 1024 * 1024;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-oldsource-" + Guid.NewGuid().ToString("N"));

    public OldFormatSegmentSourceTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => TestDataDirectory.Delete(_dir);

    private static readonly long T0 = new DateTimeOffset(2026, 11, 3, 8, 0, 0, TimeSpan.Zero).UtcTicks;

    /// <summary>Rows of every shape a row has: with and without a service, properties, an exception, a trace and a span.</summary>
    private static List<OldRow> Rows(int count, ulong firstId = 1000)
    {
        var rows = new List<OldRow>(count);
        for (int i = 0; i < count; i++)
            rows.Add(new OldRow(
                Id:         firstId + (ulong)i,
                Ticks:      T0 + i * TimeSpan.TicksPerMillisecond,
                Level:      (LogLevel)(i % 6),
                Template:   i % 7 == 0 ? "" : $"Order {{OrderId}} took {{Elapsed}} ms #{i % 5}",
                Service:    i % 4 == 0 ? null : $"svc-{i % 3}",
                Properties: i % 5 == 0 ? null : [0x81, 0xA1, (byte)'k', (byte)(i % 100)],
                Exception:  i % 6 == 0 ? [0x91, 0xA4, (byte)'b', (byte)'o', (byte)'o', (byte)('a' + i % 26)] : null,
                TraceHi:    i % 3 == 0 ? 0 : 0xAA00_0000_0000_0000UL + (ulong)i,
                TraceLo:    i % 3 == 0 ? 0 : 0xBB00_0000_0000_0000UL + (ulong)i,
                Span:       i % 2 == 0 ? 0 : 0xCC00_0000_0000_0000UL + (ulong)i));
        return rows;
    }

    private sealed record Read(ulong Id, long Ticks, LogLevel Level, string Template, string? Service,
                               byte[] Properties, byte[] Exception, ulong TraceHi, ulong TraceLo, ulong Span);

    private static List<Read> ReadAll(string path, long most = Most)
    {
        using var source = OldFormatSegmentSource.Open(path, most);
        var read = new List<Read>();
        while (source.TryReadNext(out var ev))
            read.Add(new Read(ev.Id, ev.TimestampUtcTicks, ev.Level, ev.MessageTemplate, ev.ServiceName,
                              ev.Properties.ToArray(), ev.ExceptionPayload.ToArray(), ev.TraceIdHi, ev.TraceIdLo, ev.SpanId));
        Assert.Equal(read.Count, source.EventsRead);
        Assert.False(source.TryReadNext(out _));   // the end is the end, asked again
        return read;
    }

    private string Put(byte[] bytes, string name = "0-1-1-2.seg.old")
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void AssertDamaged(string path, string says, long most = Most)
    {
        var ex = Record.Exception(() => ReadAll(path, most));
        Assert.NotNull(ex);
        Assert.True(FileBounds.DescribesContent(ex), $"{ex.GetType().Name}: {ex.Message}");
        Assert.True(ex.Message.Contains(says, StringComparison.Ordinal), $"said: {ex.Message}");
    }

    // ── What it reads ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void Every_row_of_a_file_of_each_format_is_handed_out_as_it_was_written(ushort version)
    {
        var rows = Rows(230);
        string path = OldFormatSegmentFile.Write(_dir, version, node: 3, id: 77, rows, rowsPerBlock: 50);

        Assert.True(OldFormatSegmentSource.TryReadHeader(path, out var header));
        Assert.Equal(new OldFormatHeader(version, 3, 77, rows[0].Ticks, rows[^1].Ticks, 230, LogLevel.Verbose), header);

        using (var source = OldFormatSegmentSource.Open(path, Most))
        {
            Assert.Equal(header, source.Header);
            Assert.Equal(5, source.BlockCount);
        }

        var read = ReadAll(path);
        Assert.Equal(rows.Count, read.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            var (want, got) = (rows[i], read[i]);
            Assert.Equal(want.Id, got.Id);
            Assert.Equal(want.Ticks, got.Ticks);
            Assert.Equal(want.Level, got.Level);
            Assert.Equal(want.Template, got.Template);
            Assert.Equal(want.Service, got.Service);
            Assert.Equal(want.Properties ?? [], got.Properties);
            Assert.Equal(want.Exception ?? [], got.Exception);
            Assert.Equal((want.TraceHi, want.TraceLo, want.Span), (got.TraceHi, got.TraceLo, got.Span));
        }
    }

    /// <summary>
    /// The file a release wrote — fourteen Warning events flushed by <c>main</c> at <c>bc182d60</c>,
    /// format v7 — and not one this assembly's helper made: what says the layout read here is that
    /// release's.
    /// </summary>
    [Fact]
    public void A_file_the_release_before_wrote_is_read_whole()
    {
        const string name = "0-4-639236772000000000-639236772130000000.seg";
        string path = Path.Combine(_dir, name + ".old");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "OlderFormat", name), path);

        Assert.True(OldFormatSegmentSource.TryReadHeader(path, out var header));
        Assert.Equal((ushort)7, header.Version);
        Assert.Equal((0u, 4ul, 14u, LogLevel.Warning), (header.NodeId, header.SegmentId, header.EventCount, header.MinLevel));
        Assert.Equal((639236772000000000, 639236772130000000), (header.MinTimestampTicks, header.MaxTimestampTicks));

        var read = ReadAll(path);
        Assert.Equal(14, read.Count);
        Assert.All(read, static r => Assert.Equal(LogLevel.Warning, r.Level));
        Assert.Equal(header.MinTimestampTicks, read[0].Ticks);
        Assert.Equal(header.MaxTimestampTicks, read[^1].Ticks);
        Assert.Equal(14, read.Select(static r => r.Id).Distinct().Count());
        for (int i = 1; i < read.Count; i++)
            Assert.True(read[i].Ticks > read[i - 1].Ticks || (read[i].Ticks == read[i - 1].Ticks && read[i].Id > read[i - 1].Id));
        Assert.All(read, static r => Assert.NotEqual("", r.Template));
    }

    [Fact]
    public void A_file_of_no_events_ends_at_once()
    {
        string path = OldFormatSegmentFile.Write(_dir, 7, 0, 5, []);
        Assert.Empty(ReadAll(path));
    }

    [Fact]
    public void A_block_without_the_columns_v4_added_gives_rows_no_trace_span_or_service()
    {
        var rows = Rows(8);
        byte[] file = OldFormatSegmentFile.Bytes(7, 0, 9, rows, rowsPerBlock: 8, block: (_, bytes) =>
        {
            // Six columns of the nine, and one no reader knew, in the place of the seventh.
            int at = 21;
            for (int c = 0; c < 6; c++) at += 5 + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 1));
            byte[] cut = [.. bytes.AsSpan(0, at), 42, 3, 0, 0, 0, 1, 2, 3];
            cut[20] = 7;
            return cut;
        });
        var read = ReadAll(Put(file));
        Assert.Equal(8, read.Count);
        Assert.All(read, static r => Assert.Equal((0ul, 0ul, 0ul, (string?)null), (r.TraceHi, r.TraceLo, r.Span, r.Service)));
        Assert.Equal(rows.Select(static r => r.Template), read.Select(static r => r.Template));
    }

    [Fact]
    public void A_template_met_again_is_one_string()
    {
        var rows = Enumerable.Range(0, 40).Select(i => new OldRow((ulong)i, T0 + i, LogLevel.Information, "the same template", "one-service")).ToList();
        string path = OldFormatSegmentFile.Write(_dir, 7, 0, 6, rows, rowsPerBlock: 10);

        using var source = OldFormatSegmentSource.Open(path, Most);
        string? template = null, service = null;
        while (source.TryReadNext(out var ev))
        {
            template ??= ev.MessageTemplate;
            service  ??= ev.ServiceName;
            Assert.Same(template, ev.MessageTemplate);
            Assert.Same(service, ev.ServiceName);
        }
        Assert.Equal(40, source.EventsRead);
    }

    /// <summary>
    /// Read by plain reads with the delete shared: the file is renamed when its events are served
    /// again, and retention may remove it meanwhile. Neither stops a read that has begun, and
    /// neither is refused for it — on Windows a mapped file would refuse both.
    /// </summary>
    [Fact]
    public void The_file_is_renamed_and_removed_under_a_reader_that_reads_on()
    {
        var rows = Rows(120);
        string path = OldFormatSegmentFile.Write(_dir, 7, 0, 8, rows, rowsPerBlock: 30);
        File.Move(path, path += ".old");

        using var source = OldFormatSegmentSource.Open(path, Most);
        Assert.True(source.TryReadNext(out _));
        string moved = path[..^".old".Length] + ".migrated";
        File.Move(path, moved);
        for (int i = 0; i < 50; i++) Assert.True(source.TryReadNext(out _));
        File.Delete(moved);
        int rest = 0;
        while (source.TryReadNext(out _)) rest++;
        Assert.Equal(120, 51 + rest);
    }

    // ── What it refuses ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(0)]
    public void A_version_that_is_not_one_of_the_four_is_not_read(ushort version)
    {
        byte[] file = OldFormatSegmentFile.Bytes(7, 0, 1, Rows(3));
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(4), version);
        string path = Put(file);
        Assert.False(OldFormatSegmentSource.TryReadHeader(path, out _));
        AssertDamaged(path, "does not begin as a log segment of format v4 to v7 does");
    }

    [Fact]
    public void A_header_is_not_read_of_a_file_that_is_no_segment_too_short_or_not_there()
    {
        Assert.False(OldFormatSegmentSource.TryReadHeader(Path.Combine(_dir, "no-such.seg.old"), out _));
        Assert.False(OldFormatSegmentSource.TryReadHeader(Put(new byte[64]), out _));
        Assert.False(OldFormatSegmentSource.TryReadHeader(Put(OldFormatSegmentFile.Bytes(7, 0, 1, Rows(3))[..60], "0-2-1-2.seg.old"), out _));

        byte[] level = OldFormatSegmentFile.Bytes(7, 0, 1, Rows(3));
        level[38] = 6;
        Assert.False(OldFormatSegmentSource.TryReadHeader(Put(level, "0-3-1-2.seg.old"), out _));

        AssertDamaged(Put(new byte[40], "0-4-1-2.seg.old"), "shorter than a segment's header and footer");
    }

    [Fact]
    public void A_footer_or_a_block_index_that_does_not_hold_is_damage()
    {
        var rows = Rows(60);
        byte[] whole = OldFormatSegmentFile.Bytes(7, 0, 1, rows, rowsPerBlock: 20);
        int footer = whole.Length - OldFormatSegmentFile.FooterBytes;
        int index  = (int)OldFormatSegmentFile.BlockIndexAt(whole);

        byte[] magic = (byte[])whole.Clone();
        magic[^1] ^= 0xFF;
        AssertDamaged(Put(magic), "footer magic mismatch");

        foreach (long at in new long[] { 0, 38, footer - 3, long.MaxValue, -1 })
        {
            byte[] named = (byte[])whole.Clone();
            BinaryPrimitives.WriteInt64LittleEndian(named.AsSpan(footer + 24), at);
            AssertDamaged(Put(named), "outside the file's");
        }

        byte[] count = (byte[])whole.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(count.AsSpan(index), 1_000_000);
        AssertDamaged(Put(count), "Block index count too large");
        BinaryPrimitives.WriteInt32LittleEndian(count.AsSpan(index), -1);
        AssertDamaged(Put(count), "Block index count too large");

        byte[] none = (byte[])whole.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(none.AsSpan(index), 0);
        AssertDamaged(Put(none), "lists no block");

        foreach (long at in new long[] { 0, 38, index - 7, whole.Length, -5 })
        {
            byte[] block = (byte[])whole.Clone();
            BinaryPrimitives.WriteInt64LittleEndian(block.AsSpan(index + 4 + 20), at);
            AssertDamaged(Put(block), "outside the blocks' part of the file");
        }

        AssertDamaged(Put(whole[..^9]), "footer magic mismatch");
    }

    [Fact]
    public void A_block_frame_that_does_not_fit_the_file_is_damage()
    {
        byte[] whole = OldFormatSegmentFile.Bytes(6, 0, 1, Rows(60), rowsPerBlock: 20);
        int at = (int)OldFormatSegmentFile.BlockAt(whole, 1);
        int unpacked = BinaryPrimitives.ReadInt32LittleEndian(whole.AsSpan(at)), packed = BinaryPrimitives.ReadInt32LittleEndian(whole.AsSpan(at + 4));

        foreach (var (u, p) in new[] { (0, packed), (-1, packed), (20, packed), (20, 20), (unpacked, 0), (unpacked, -4), (unpacked, whole.Length), (255 * packed + 1, packed) })
        {
            byte[] torn = (byte[])whole.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(torn.AsSpan(at), u);
            BinaryPrimitives.WriteInt32LittleEndian(torn.AsSpan(at + 4), p);
            AssertDamaged(Put(torn), "a torn block frame");
        }

        // A packed size one byte past the file's end, and no more than a block of that size packs
        // into: nothing but the file's own length says it does not fit.
        int last         = (int)OldFormatSegmentFile.BlockAt(whole, 2);
        int lastUnpacked = BinaryPrimitives.ReadInt32LittleEndian(whole.AsSpan(last));
        int past         = whole.Length - last - 8 + 1;
        Assert.True(past <= LZ4Codec.MaximumOutputSize(lastUnpacked), "the rows of this test pack too little for the case");
        byte[] over = (byte[])whole.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(over.AsSpan(last + 4), past);
        AssertDamaged(Put(over), "a torn block frame");

        // A size that fits the file and is not the block's: the unpacking says so.
        byte[] other = (byte[])whole.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(other.AsSpan(at), unpacked + 1);
        AssertDamaged(Put(other), "Corrupt block 1");

        byte[] noise = (byte[])whole.Clone();
        new Random(7).NextBytes(noise.AsSpan(at + 8, packed));
        var ex = Record.Exception(() => ReadAll(Put(noise)));
        Assert.True(ex is not null && FileBounds.DescribesContent(ex), ex?.ToString());
    }

    [Fact]
    public void A_block_whose_columns_do_not_hold_is_damage()
    {
        var rows = Rows(20);
        string With(Func<byte[], byte[]> change) =>
            Put(OldFormatSegmentFile.Bytes(7, 0, 1, rows, rowsPerBlock: 20, block: (_, bytes) => change(bytes)));

        AssertDamaged(With(b => { BinaryPrimitives.WriteUInt32LittleEndian(b, 1_000_000); return b; }), "counts 1000000 rows");
        AssertDamaged(With(b => { BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(22), (uint)b.Length); return b; }), "more than it has left");
        AssertDamaged(With(b => { BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(22), 159); b[21 + 5 + 159] = 9; return b; }), "where its rows take 160");
        AssertDamaged(With(b => b[..24]), "counts 20 rows in 24 bytes");
        AssertDamaged(With(b => { BinaryPrimitives.WriteUInt32LittleEndian(b, 0); return b[..24]; }), "ends inside the header of its column 0");
        AssertDamaged(With(b => { b[20] = 0; return b; }), "has no column of times, of levels or of ids");
        // And without one of the three, whichever: its column under a number no reader knew.
        foreach (int column in new[] { 21, 21 + (5 + 160), 21 + (5 + 160) + (5 + 20) })
            AssertDamaged(With(b => { b[column] = 42; return b; }), "has no column of times, of levels or of ids");

        // The column of templates is the fourth: after the times (160), the levels (20) and the ids (160).
        const int templates = 21 + (5 + 160) + (5 + 20) + (5 + 160);
        AssertDamaged(With(b => { BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(templates + 5 + 4 * 3), 0xFFFF_FFF0); return b; }), "runs back, or past the column's end");
        AssertDamaged(With(b =>
        {
            uint third = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(templates + 5 + 4 * 3));
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(templates + 5 + 4 * 4), third - 1);
            return b;
        }), "runs back, or past the column's end");

        // The column given fewer bytes than its offsets alone take.
        AssertDamaged(With(b => { BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(templates + 1), 40); return b; }), "less than its 21 offsets take");
        // And its last offset past the texts: no offset after it runs back to say so.
        AssertDamaged(With(b => { BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(templates + 5 + 4 * 20), 0xFFFF_FFF0); return b; }), "runs back, or past the column's end");

        // A level that is none, in the seventh row.
        AssertDamaged(With(b => { b[21 + (5 + 160) + 5 + 6] = 6; return b; }), "the level 6, which is none");
    }

    [Fact]
    public void Rows_out_of_their_order_are_damage_and_rows_at_one_time_and_id_are_not()
    {
        var back = Rows(30);
        (back[11], back[12]) = (back[12], back[11]);
        AssertDamaged(OldFormatSegmentFile.Write(_dir, 7, 0, 21, back, rowsPerBlock: 30), "not in (time, id) order");

        // Across two blocks: the second begins before the first ends.
        var blocks = Rows(30);
        blocks[15] = blocks[15] with { Ticks = blocks[0].Ticks };
        AssertDamaged(OldFormatSegmentFile.Write(_dir, 7, 0, 22, blocks, rowsPerBlock: 15), "not in (time, id) order");

        // One time, ids rising; and the same time and id twice — a row written twice is not out of order.
        var ties = Enumerable.Range(0, 10).Select(i => new OldRow((ulong)(i / 2), T0, LogLevel.Error, "t")).ToList();
        Assert.Equal(10, ReadAll(OldFormatSegmentFile.Write(_dir, 7, 0, 23, ties)).Count);

        var byId = new List<OldRow> { new(9, T0, LogLevel.Error), new(8, T0, LogLevel.Error) };
        AssertDamaged(OldFormatSegmentFile.Write(_dir, 7, 0, 24, byId), "not in (time, id) order");
    }

    [Theory]
    [InlineData(19)]
    [InlineData(21)]
    public void Rows_that_are_not_as_many_as_the_header_counts_are_damage(uint counted)
    {
        byte[] file = OldFormatSegmentFile.Bytes(7, 0, 1, Rows(20));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(34), counted);
        AssertDamaged(Put(file), $"holds 20 events in its blocks and counts {counted} in its header");
    }

    /// <summary>
    /// The sizes a frame names are held from both sides BEFORE a byte is rented for them. A packed
    /// size that the file could hold and no writer made — more than LZ4 makes of a block in which
    /// nothing repeats — is a torn word: held to the file alone, it rented as much as the file is
    /// long. And an unpacked size above the most any block of these formats is was a torn frame to
    /// the release that wrote the file; it is damage here too, however much this reader may hold.
    /// </summary>
    [Fact]
    public void A_frame_larger_than_any_writer_made_is_damage_before_anything_is_rented_for_it()
    {
        byte[] whole = OldFormatSegmentFile.Bytes(7, 0, 1, Rows(200), rowsPerBlock: 20);
        int at = (int)OldFormatSegmentFile.BlockAt(whole, 0);
        int unpacked = BinaryPrimitives.ReadInt32LittleEndian(whole.AsSpan(at));

        // Packed: every byte the file has after this frame, less one. The file holds it.
        int rest = whole.Length - at - 8 - 1;
        Assert.True(rest > K4os.Compression.LZ4.LZ4Codec.MaximumOutputSize(unpacked), "the file is too short for this test to mean anything");
        Assert.True(unpacked <= 255L * rest);
        byte[] packed = (byte[])whole.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(at + 4), rest);
        AssertDamaged(Put(packed), "a torn block frame");

        // The most LZ4 makes of the block is still a frame; what follows is the unpacking's to say.
        byte[] most = (byte[])whole.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(most.AsSpan(at + 4), K4os.Compression.LZ4.LZ4Codec.MaximumOutputSize(unpacked));
        var ex = Record.Exception(() => ReadAll(Put(most)));
        Assert.True(ex is not null && FileBounds.DescribesContent(ex), ex?.ToString());
        Assert.DoesNotContain("a torn block frame", ex!.Message, StringComparison.Ordinal);

        // Unpacked: one byte over the most a block is, in a block packed large enough for the ratio to allow it.
        var large = Rows(3);
        var noise = new byte[100_000];
        new Random(11).NextBytes(noise);
        large[1] = large[1] with { Properties = noise };
        byte[] over = OldFormatSegmentFile.Bytes(7, 0, 1, large);
        int first = (int)OldFormatSegmentFile.BlockAt(over, 0);
        long tooMuch = OldFormatSegmentSource.MostAnyBlockBytes + 1;
        Assert.True(tooMuch <= 255L * BinaryPrimitives.ReadInt32LittleEndian(over.AsSpan(first + 4)), "the block is packed too small for this test to mean anything");
        BinaryPrimitives.WriteInt32LittleEndian(over.AsSpan(first), (int)tooMuch);
        AssertDamaged(Put(over), "a torn block frame");
        AssertDamaged(Put(over), "a torn block frame", most: 1_000_000);   // and not "too large" for a reader that holds less

        // At the most a block is, it is a block: too large for a reader that holds less, and not damage.
        BinaryPrimitives.WriteInt32LittleEndian(over.AsSpan(first), (int)OldFormatSegmentSource.MostAnyBlockBytes);
        Assert.Throws<OldFormatBlockTooLargeException>(() => ReadAll(Put(over), most: 1_000_000));
    }

    /// <summary>
    /// The block index is checked entry by entry without being held, a window at a time: a file
    /// with more blocks than one window names is read whole, and an entry past the first window
    /// that points outside the blocks is found when the file is opened.
    /// </summary>
    [Fact]
    public void A_block_index_longer_than_one_window_is_checked_to_its_end_and_read()
    {
        const int blocks = 3_400;   // a window is 64 KB: 3 276 entries of 20 bytes
        var rows = new List<OldRow>(blocks);
        for (int i = 0; i < blocks; i++) rows.Add(new OldRow((ulong)i, T0 + i, LogLevel.Warning, "t", Service: "s"));
        byte[] whole = OldFormatSegmentFile.Bytes(7, 0, 1, rows, rowsPerBlock: 1);

        string path = Put(whole);
        using (var source = OldFormatSegmentSource.Open(path, Most)) Assert.Equal(blocks, source.BlockCount);
        var read = ReadAll(path);
        Assert.Equal(blocks, read.Count);
        Assert.Equal(rows.Select(r => r.Id), read.Select(r => r.Id));

        int index = (int)OldFormatSegmentFile.BlockIndexAt(whole);
        foreach (int entry in new[] { 3_275, 3_276, 3_399 })
        {
            byte[] torn = (byte[])whole.Clone();
            BinaryPrimitives.WriteInt64LittleEndian(torn.AsSpan(index + 4 + entry * 20), whole.Length);
            string named = Put(torn, $"0-{entry}-1-2.seg.old");
            var ex = Record.Exception(() => OldFormatSegmentSource.Open(named, Most).Dispose());   // at the opening, before a row
            Assert.True(ex is InvalidDataException && ex.Message.Contains($"Block {entry} of", StringComparison.Ordinal), ex?.ToString());
        }
    }

    /// <summary>
    /// The header's two times and its lowest level were taken from the rows by the writer of every
    /// one of these formats, and the file is asked about by them — which deletions reach its events,
    /// when its term has passed. A row outside them is a byte that changed since, and is damage; and
    /// a header whose times run back or are no times is no header.
    /// </summary>
    [Fact]
    public void A_row_outside_the_times_or_below_the_level_its_header_names_is_damage()
    {
        var rows = Enumerable.Range(0, 20).Select(i => new OldRow((ulong)i, T0 + i * 10, i == 7 ? LogLevel.Warning : LogLevel.Error, "t")).ToList();
        byte[] whole = OldFormatSegmentFile.Bytes(7, 0, 1, rows, rowsPerBlock: 5);
        Assert.Equal(T0, BinaryPrimitives.ReadInt64LittleEndian(whole.AsSpan(18)));
        Assert.Equal(T0 + 190, BinaryPrimitives.ReadInt64LittleEndian(whole.AsSpan(26)));
        Assert.Equal((byte)LogLevel.Warning, whole[38]);
        Assert.Equal(20, ReadAll(Put(whole)).Count);

        const string says = "outside the times or below the level its header names";
        byte[] later = (byte[])whole.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(later.AsSpan(18), T0 + 1);          // the first row is before it
        AssertDamaged(Put(later), says);

        byte[] earlier = (byte[])whole.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(earlier.AsSpan(26), T0 + 189);      // the last row is after it
        AssertDamaged(Put(earlier), says);

        byte[] level = (byte[])whole.Clone();
        level[38] = (byte)LogLevel.Error;                                            // the eighth row is below it
        AssertDamaged(Put(level), says);

        // Bounds wider than the rows are bounds: nothing says the rows fill them.
        byte[] wide = (byte[])whole.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(wide.AsSpan(18), T0 - 5);
        BinaryPrimitives.WriteInt64LittleEndian(wide.AsSpan(26), T0 + 500);
        wide[38] = (byte)LogLevel.Verbose;
        Assert.Equal(20, ReadAll(Put(wide)).Count);

        foreach (var (min, max) in new[] { (T0 + 190, T0), (-1L, T0 + 190), (T0, DateTime.MaxValue.Ticks + 1), (T0, long.MaxValue) })
        {
            byte[] none = (byte[])whole.Clone();
            BinaryPrimitives.WriteInt64LittleEndian(none.AsSpan(18), min);
            BinaryPrimitives.WriteInt64LittleEndian(none.AsSpan(26), max);
            string path = Put(none);
            Assert.False(OldFormatSegmentSource.TryReadHeader(path, out _));
            AssertDamaged(path, "does not begin as a log segment of format v4 to v7 does");
        }

        // The latest time there is, is a time.
        byte[] last = (byte[])whole.Clone();
        BinaryPrimitives.WriteInt64LittleEndian(last.AsSpan(26), DateTime.MaxValue.Ticks);
        Assert.True(OldFormatSegmentSource.TryReadHeader(Put(last), out var header));
        Assert.Equal(DateTime.MaxValue.Ticks, header.MaxTimestampTicks);
    }

    /// <summary>
    /// The order is (time, id): a row later in time follows whatever its id — events are stamped
    /// by their senders, and an id says only when the server took one.
    /// </summary>
    [Fact]
    public void Rows_whose_ids_fall_while_their_times_rise_are_in_order()
    {
        var rows = Enumerable.Range(0, 12).Select(i => new OldRow((ulong)(500 - i), T0 + i, LogLevel.Information, "t")).ToList();
        var read = ReadAll(OldFormatSegmentFile.Write(_dir, 6, 0, 41, rows, rowsPerBlock: 5));
        Assert.Equal(rows.Select(r => r.Id), read.Select(r => r.Id));
    }

    /// <summary>
    /// A block larger than the reader may hold is not damage: the file is whole, and what a host
    /// reads at once is the host's. Said when the read reaches the block, not before.
    /// </summary>
    [Fact]
    public void A_block_larger_than_the_reader_may_hold_is_refused_as_too_large_and_not_as_damage()
    {
        var rows = Rows(40);
        rows[25] = rows[25] with { Properties = new byte[40_000] };
        string path = OldFormatSegmentFile.Write(_dir, 7, 0, 31, rows, rowsPerBlock: 20);

        using var source = OldFormatSegmentSource.Open(path, mostBlockBytes: 8_000);
        for (int i = 0; i < 20; i++) Assert.True(source.TryReadNext(out _));
        var ex = Assert.Throws<OldFormatBlockTooLargeException>(() => source.TryReadNext(out _));
        Assert.False(FileBounds.DescribesContent(ex));
        Assert.Contains("this host reads 8000 at once", ex.Message, StringComparison.Ordinal);

        Assert.Equal(40, ReadAll(path, most: 64_000).Count);
    }
}
