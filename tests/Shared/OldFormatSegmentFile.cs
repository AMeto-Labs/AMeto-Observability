using System.Buffers.Binary;
using System.Text;
using Ameto.Core;
using K4os.Compression.LZ4;

namespace Ameto.Testing;

/// <summary>One event of a log segment of an older format, as <see cref="OldFormatSegmentFile"/> writes it.</summary>
internal sealed record OldRow(
    ulong Id, long Ticks, LogLevel Level, string Template = "", string? Service = null,
    byte[]? Properties = null, byte[]? Exception = null, ulong TraceHi = 0, ulong TraceLo = 0, ulong Span = 0);

/// <summary>
/// Writes a log segment as the releases before format v8 wrote one — v4, v5, v6 or v7 — for the
/// tests of what this build does with such files. Linked into the test projects that need them.
///
/// <para>The product reads these formats and writes none of them, so a test cannot ask it for
/// such a file. This is the layout of the writer those releases had (<c>SegmentWriter</c> at
/// <c>5ae9ffec</c>, the last of them): a 46-byte header, LZ4 blocks of nine columns, the index
/// sections, the block index and a 44-byte footer. The index sections are written as bytes that
/// mean nothing: no reader of this build opens them. One file a release DID write is kept beside
/// the tests (<c>Fixtures/OlderFormat</c>) and read by the same reader, which is what says this
/// layout is theirs and not only this helper's.</para>
/// </summary>
internal static class OldFormatSegmentFile
{
    private const uint MagicHeader = 0x52_44_4C_47, MagicFooter = 0x52_44_46_54;

    /// <summary>Where the blocks begin: the header's 42 bytes are followed by four that hold nothing.</summary>
    public const int FirstBlockAt = 46;

    /// <summary>The footer's length, the same in every one of these formats.</summary>
    public const int FooterBytes = 44;

    /// <summary>
    /// Writes the file into <paramref name="dir"/> under the name a segment has —
    /// <c>{node}-{id}-{min}-{max}.seg</c>, or <c>{node}-{id}.seg</c> for a replica — and returns its path.
    /// </summary>
    public static string Write(string dir, ushort version, uint node, ulong id, IReadOnlyList<OldRow> rows,
                               int rowsPerBlock = 64, bool replica = false, Func<int, byte[], byte[]>? block = null)
    {
        Directory.CreateDirectory(dir);
        long min = rows.Count == 0 ? 0 : rows.Min(static r => r.Ticks), max = rows.Count == 0 ? 0 : rows.Max(static r => r.Ticks);
        string path = Path.Combine(dir, replica ? $"{node}-{id}.seg" : $"{node}-{id}-{min}-{max}.seg");
        File.WriteAllBytes(path, Bytes(version, node, id, rows, rowsPerBlock, block));
        return path;
    }

    /// <summary>The file's bytes.</summary>
    /// <param name="block">Given a block's number and its bytes before they are packed, returns the bytes to pack: for a block that is not as a writer left it.</param>
    public static byte[] Bytes(ushort version, uint node, ulong id, IReadOnlyList<OldRow> rows,
                               int rowsPerBlock = 64, Func<int, byte[], byte[]>? block = null)
    {
        if (version is < 4 or > 7) throw new ArgumentOutOfRangeException(nameof(version));
        using var file = new MemoryStream();
        using var w    = new BinaryWriter(file);
        w.Write(new byte[FirstBlockAt]);   // the header goes in last, as the writer put it

        var index = new List<(long At, long MinTicks, ulong FirstId, uint FirstOrdinal)>();
        for (int first = 0; first < rows.Count; first += rowsPerBlock)
        {
            var    part     = rows.Skip(first).Take(rowsPerBlock).ToList();
            byte[] unpacked = Block(part);
            if (block is not null) unpacked = block(index.Count, unpacked);
            byte[] packed = new byte[LZ4Codec.MaximumOutputSize(unpacked.Length)];
            int    length = LZ4Codec.Encode(unpacked, 0, unpacked.Length, packed, 0, packed.Length);
            index.Add((file.Position, part.Min(static r => r.Ticks), part.Min(static r => r.Id), (uint)first));
            w.Write((uint)unpacked.Length);
            w.Write((uint)length);
            w.Write(packed, 0, length);
        }

        // The index sections: three to a file before v7, three to a group in v7. Not one byte of them is an index.
        long inverted = file.Position; w.Write(Encoding.ASCII.GetBytes("inverted-index-of-before"));
        long trigram  = file.Position; w.Write(Encoding.ASCII.GetBytes("trigram-index-of-before"));
        long bloom    = file.Position; w.Write(Encoding.ASCII.GetBytes("bloom-filter-of-before"));

        long directory = 0;
        if (version == 7)
        {
            directory = file.Position;
            w.Write(1u);                    // one group
            w.Write(0u);                    // its first block
            w.Write((uint)index.Count);     // its blocks
            w.Write(0u);                    // its first ordinal
            w.Write((uint)rows.Count);
            w.Write(rows.Count == 0 ? 0L : rows.Min(static r => r.Ticks));
            w.Write(rows.Count == 0 ? 0L : rows.Max(static r => r.Ticks));
            w.Write(inverted);
            w.Write(trigram);
            w.Write(bloom);
        }

        long blockIndex = file.Position;
        w.Write((uint)index.Count);
        foreach (var entry in index)
        {
            w.Write(entry.At);
            if (version >= 6) w.Write(entry.MinTicks); else w.Write(entry.FirstId);
            if (version >= 5) w.Write(entry.FirstOrdinal);
        }

        long footer = file.Position;
        w.Write(version == 7 ? directory : inverted);
        w.Write(version == 7 ? 0L : trigram);
        w.Write(version == 7 ? 0L : bloom);
        w.Write(blockIndex);
        w.Write(footer);
        w.Write(MagicFooter);

        file.Position = 0;
        w.Write(MagicHeader);
        w.Write(version);
        w.Write(node);
        w.Write(id);
        w.Write(rows.Count == 0 ? 0L : rows.Min(static r => r.Ticks));
        w.Write(rows.Count == 0 ? 0L : rows.Max(static r => r.Ticks));
        w.Write((uint)rows.Count);
        w.Write(rows.Count == 0 ? (byte)LogLevel.Fatal : (byte)rows.Min(static r => r.Level));
        w.Write((byte)0x01);   // flags: compressed
        w.Write((byte)0);
        w.Write((byte)0);
        w.Flush();
        return file.ToArray();
    }

    /// <summary>One block as it is before it is packed: its header, then its nine columns.</summary>
    public static byte[] Block(IReadOnlyList<OldRow> rows)
    {
        long  minTicks = rows.Min(static r => r.Ticks);
        ulong minId    = rows.Min(static r => r.Id);
        using var block = new MemoryStream();
        using var w     = new BinaryWriter(block);
        w.Write((uint)rows.Count);
        w.Write(minTicks);
        w.Write(minId);
        w.Write((byte)9);

        Column(w, 1, rows.SelectMany(r => BitConverter.GetBytes(r.Ticks - minTicks)).ToArray());
        Column(w, 2, rows.Select(static r => (byte)r.Level).ToArray());
        Column(w, 3, rows.SelectMany(r => BitConverter.GetBytes(r.Id - minId)).ToArray());
        Texts(w, 4, rows.Select(static r => Encoding.UTF8.GetBytes(r.Template)).ToList());
        Texts(w, 5, rows.Select(static r => r.Exception ?? []).ToList());
        Texts(w, 6, rows.Select(static r => r.Properties ?? []).ToList());
        Column(w, 7, rows.SelectMany(static r => BitConverter.GetBytes(r.TraceHi).Concat(BitConverter.GetBytes(r.TraceLo))).ToArray());
        Column(w, 8, rows.SelectMany(static r => BitConverter.GetBytes(r.Span)).ToArray());
        Texts(w, 9, rows.Select(static r => r.Service is null ? [] : Encoding.UTF8.GetBytes(r.Service)).ToList());
        w.Flush();
        return block.ToArray();
    }

    private static void Column(BinaryWriter w, byte id, byte[] bytes)
    {
        w.Write(id);
        w.Write((uint)bytes.Length);
        w.Write(bytes);
    }

    /// <summary>A column of texts: one more offset than there are rows, then the texts end to end.</summary>
    private static void Texts(BinaryWriter w, byte id, List<byte[]> texts)
    {
        w.Write(id);
        w.Write((uint)((texts.Count + 1) * 4 + texts.Sum(static t => t.Length)));
        uint at = 0;
        foreach (var text in texts)
        {
            w.Write(at);
            at += (uint)text.Length;
        }
        w.Write(at);
        foreach (var text in texts) w.Write(text);
    }

    /// <summary>Where the footer of <paramref name="file"/> names its block index.</summary>
    public static long BlockIndexAt(byte[] file) =>
        BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(file.Length - FooterBytes + 24));

    /// <summary>Where the index of <paramref name="file"/> names its block <paramref name="block"/>.</summary>
    public static long BlockAt(byte[] file, int block)
    {
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(4));
        return BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan((int)BlockIndexAt(file) + 4 + block * (version >= 5 ? 20 : 16)));
    }
}
