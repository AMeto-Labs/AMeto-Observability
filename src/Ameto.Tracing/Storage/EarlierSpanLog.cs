using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Tracing.Storage;

/// <summary>The log of an earlier release, as a start found it: what the next one knows it by.</summary>
/// <param name="Number">The number it was given among the files of the log. 0: there is none.</param>
/// <param name="Length">How long the file is.</param>
/// <param name="Start">A checksum of its first bytes: the head, and the spans after it.</param>
internal readonly record struct EarlierLog(long Number, long Length, uint Start)
{
    public bool IsTheSameAs(EarlierLog other) => Length == other.Length && Start == other.Start;
}

/// <summary>
/// READS THE SPAN LOG OF EARLIER RELEASES (<c>spans.wal</c>, v1 to v3), for the one start after an update that finds spans in it:
/// those a server had taken and not flushed when it ended. Nothing writes this file any more. It is left as it was found,
/// for a release that is put back, until the first flush has its spans in a segment.
///
/// <para>That log was one file: a head, then an entry for each span with the number of the flush it was written under (its
/// generation). The spans of two generations are live: the head's, and the next, written while the flush of the head's ran. When a
/// flush was done it moved the later entries to the front of the file. A server that ended within that move left it half made, and
/// v3 has in its head how far it had come: it is finished here, in memory, over a private view of the file.</para>
///
/// <code>
///   head     0  magic   uint32  "RDSW"
///            4  version uint16  1 to 3
///            8  end     int64   where the entries end, with the head
///           16  generation uint32
///           32  move: from, length, done   int64 each     (v3 only, as all from here on; a head of v1 and v2 ends at 32)
///           56  CRC32C  uint32  of [0, 8) and [16, 56)
///           60  CRC32C  uint32  the same, of the head as the change under way was leaving it
///   entry   64 bytes: trace 16, id 8, parent 8, start 8, duration 8, attributes 4, name 2, service 2, HTTP status 2, kind 1, status 1, generation 4
///            CRC32C  uint32  of those and what follows      (not in v1)
///            name, service, attributes
/// </code>
/// </summary>
internal static unsafe class EarlierSpanLog
{
    public const string FileName = "spans.wal";

    /// <summary>A file such a release had begun to make of a still earlier one's log, and not finished: that log is there as it was.</summary>
    public const string Unfinished = FileName + ".upgrade.tmp";

    private const uint Magic = 0x52_44_53_57;
    private const int  EntryBytes = 64, StartBytes = 4096;

    /// <summary>Not whoever writes to it: a server of that release still runs over the directory then, and this one is not to start beside it.</summary>
    private static readonly FileShare Others = OperatingSystem.IsWindows() ? FileShare.Read | FileShare.Delete : FileShare.None;

    /// <summary>What the file is known by. An earlier release that has run over it since has changed that: its head says where the entries end.</summary>
    /// <exception cref="IOException">The file cannot be read, or another server has it open.</exception>
    public static EarlierLog Look(string path)
    {
        FileRefusal.ThrowIfRefused(path, FileRefusal.Access.Open);
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, Others);
        long length = RandomAccess.GetLength(file);
        Span<byte> bytes = stackalloc byte[StartBytes];
        var start = bytes[..(int)Math.Min(length, StartBytes)];
        if (!SpanLogMark.ReadAll(file, start, 0)) throw new EndOfStreamException($"{path} became shorter while it was read.");
        return new EarlierLog(0, length, Crc32c.Append(0, start));
    }

    /// <summary>
    /// Hands over the spans of the file that no segment has. How many of its bytes are sound entries; null when it is no log this release
    /// can read, so that nobody knows what is in it.
    /// </summary>
    /// <exception cref="IOException">The file cannot be read, or another server has it open.</exception>
    public static long? Read(string path, ILogger logger, LoggedSpan each)
    {
        FileRefusal.ThrowIfRefused(path, FileRefusal.Access.Open);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, Others, bufferSize: 0);
        long length = file.Length;
        if (length < 32) return 0;                          // begun, and never written to

        using var map  = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.CopyOnWrite, HandleInheritability.None, leaveOpen: true);
        using var view = map.CreateViewAccessor(0, length, MemoryMappedFileAccess.CopyOnWrite);
        byte* bytes = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref bytes);
        try     { return Read(path, bytes + view.PointerOffset, length, logger, each); }
        finally { view.SafeMemoryMappedViewHandle.ReleasePointer(); }
    }

    private static long? Read(string path, byte* file, long length, ILogger logger, LoggedSpan each)
    {
        var head = new ReadOnlySpan<byte>(file, (int)Math.Min(length, 64));
        int version = BinaryPrimitives.ReadUInt16LittleEndian(head[4..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(head) != Magic || version is < 1 or > 3 || (version == 3 && length < 64))
        {
            if (IsBlank(file, length)) return 0;            // it was given its length, and nothing else
            logger.LogError("{File} is no span log this release can read. It is left as it is: spans that were only in there are missing. Delete it when nothing is to be made of it any more", path);
            return null;
        }

        int   headBytes = version == 3 ? 64 : 32, entryHead = version == 1 ? EntryBytes : EntryBytes + 4;
        byte* data = file + headBytes;
        long  room = length - headBytes;
        long  end  = Math.Clamp(BinaryPrimitives.ReadInt64LittleEndian(head[8..]) - headBytes, 0, room);
        uint  generation = BinaryPrimitives.ReadUInt32LittleEndian(head[16..]);
        bool  isSound = version < 3 || IsSound(head);

        if (version == 3) end = FinishMove(path, data, head, end, room, isSound, logger);
        if (!isSound)
        {
            // The entries say for themselves whether they are sound, so they are asked: the newest generation there is, and the
            // one before it. At worst that one is in a segment already, and its spans are there twice.
            uint newest = 0;
            for (long at = 0, size; (size = EntryAt(data, at, end, entryHead)) > 0; at += size)
            {
                uint own = GenerationAt(data + at);
                if (newest == 0 || IsAfter(own, newest)) newest = own;
            }
            logger.LogError("The head of {File} is damaged. It is read as its entries say", path);
            generation = newest <= 1 ? newest == 0 ? 1 : uint.MaxValue : newest - 1;
        }
        if (generation == 0) generation = 1;
        uint next = generation == uint.MaxValue ? 1 : generation + 1;

        long pos = 0;
        for (long size; (size = EntryAt(data, pos, end, entryHead)) > 0; pos += size)
        {
            byte* entry = data + pos;
            uint  own   = GenerationAt(entry);
            if (own != generation && own != next) continue; // of a flush that is done

            var fields = new ReadOnlySpan<byte>(entry, EntryBytes);
            int attributes = (int)BinaryPrimitives.ReadUInt32LittleEndian(fields[48..]);
            int name       = BinaryPrimitives.ReadUInt16LittleEndian(fields[52..]), service = BinaryPrimitives.ReadUInt16LittleEndian(fields[54..]);
            var span = new SpanHeader
            {
                TraceId           = TraceId.Parse(fields),
                SpanId            = new SpanId(BinaryPrimitives.ReadUInt64LittleEndian(fields[16..])),
                ParentSpanId      = new SpanId(BinaryPrimitives.ReadUInt64LittleEndian(fields[24..])),
                StartTimeUnixNano = BinaryPrimitives.ReadInt64LittleEndian(fields[32..]),
                DurationNanos     = BinaryPrimitives.ReadInt64LittleEndian(fields[40..]),
                HttpStatusCode    = BinaryPrimitives.ReadInt16LittleEndian(fields[56..]),
                Kind              = (SpanKind)fields[58],
                Status            = (SpanStatusCode)fields[59],
            };
            byte* texts = entry + entryHead;
            each(in span, new(texts, name), new(texts + name, service), new(texts + name + service, attributes), more: default);   // nobody kept it then
        }
        return pos;
    }

    private static bool IsBlank(byte* file, long length)
    {
        const int Step = 1 << 20;
        for (long at = 0; at < length; at += Step)
            if (new ReadOnlySpan<byte>(file + at, (int)Math.Min(Step, length - at)).ContainsAnyExcept((byte)0)) return false;
        return true;
    }

    /// <summary>
    /// The end of the entries, once the move a flush had begun is made: <c>length</c> bytes from <c>from</c> to the front, in
    /// steps of at most <c>from</c>, of which <c>done</c> were. A step repeated copies from bytes no step before it has touched.
    /// </summary>
    private static long FinishMove(string path, byte* data, ReadOnlySpan<byte> head, long end, long room, bool isSound, ILogger logger)
    {
        long from   = BinaryPrimitives.ReadInt64LittleEndian(head[32..]);
        long length = BinaryPrimitives.ReadInt64LittleEndian(head[40..]);
        long done   = BinaryPrimitives.ReadInt64LittleEndian(head[48..]);
        if (length == 0) return end;

        bool fits = from > 0 && length > 0 && done >= 0 && done <= length && from <= room - length;
        bool isOneOfAFlush = fits && ((end == from + length && (done % from == 0 || done == length)) || (end == length && done == length));
        if (!fits || (!isSound && !isOneOfAFlush))
        {
            logger.LogError("{File} says of a move of its entries what cannot be. It is read as it lies", path);
            return end;
        }
        while (done < length)
        {
            long step = Math.Min(from, length - done);
            Buffer.MemoryCopy(data + from + done, data + done, step, step);
            done += step;
        }
        return length;
    }

    private static bool IsSound(ReadOnlySpan<byte> head)
    {
        Span<byte> own = stackalloc byte[64];
        head.CopyTo(own);
        if (BinaryPrimitives.ReadInt64LittleEndian(own[40..]) == 0) { own.Slice(32, 8).Clear(); own.Slice(48, 8).Clear(); }
        uint crc = Crc32c.Append(Crc32c.Append(0, own[..8]), own[16..56]);
        return BinaryPrimitives.ReadUInt32LittleEndian(head[56..]) == crc || BinaryPrimitives.ReadUInt32LittleEndian(head[60..]) == crc;
    }

    private static uint GenerationAt(byte* entry) => Unsafe.ReadUnaligned<uint>(entry + 60);

    /// <summary>Whether generation <paramref name="a"/> is later than <paramref name="b"/>: they go round, and 0 is none.</summary>
    private static bool IsAfter(uint a, uint b)
    {
        uint x = a - 1, y = b - 1, ahead = x >= y ? x - y : x - y - 1;
        return ahead != 0 && ahead < 0x8000_0000u;
    }

    /// <summary>The size of the entry at a place, or 0 when the entries end there: nothing was written, it does not fit, or its checksum is another.</summary>
    private static long EntryAt(byte* data, long at, long end, int entryHead)
    {
        if (at + entryHead > end) return 0;
        byte* entry  = data + at;
        var   fields = new ReadOnlySpan<byte>(entry, EntryBytes);
        if (GenerationAt(entry) == 0) return 0;

        long texts = (long)BinaryPrimitives.ReadUInt32LittleEndian(fields[48..]) + BinaryPrimitives.ReadUInt16LittleEndian(fields[52..]) + BinaryPrimitives.ReadUInt16LittleEndian(fields[54..]);
        if (at + entryHead + texts > end || texts > int.MaxValue) return 0;
        if (entryHead > EntryBytes
            && Unsafe.ReadUnaligned<uint>(entry + EntryBytes) != Crc32c.Append(Crc32c.Append(0, fields), new ReadOnlySpan<byte>(entry + entryHead, (int)texts))) return 0;
        return entryHead + texts;
    }
}
