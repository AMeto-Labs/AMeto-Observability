using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Ameto.Core;

namespace Ameto.Tracing.Storage;

/// <summary>
/// WHAT A START NEED NOT TAKE BACK: a small file beside those of the <see cref="SpanLog"/>. A flush has its spans in the log
/// until its segment has a name, and a moment longer, for no two files change at once. Stopped in that moment, the next
/// start would find the spans twice. So BEFORE the name is given the mark says "the logs up to 7 are in this segment", and the
/// next start looks whether the segment is there.
///
/// <para>It may name two. A flush that got as far as the name and then could neither list its segment nor delete it is tried
/// again, with another: whichever of the two is there has the spans.</para>
///
/// <para>Two places written in turn, each with a number and a checksum: a write cut off leaves the one before.</para>
///
/// <para><b>It keeps a second server off the directory</b>: it is opened once, stays so, and nobody else can open it to write
/// meanwhile. Two servers would each delete what the other is still writing to. One of a release that has no such log yet does not look
/// at it, and is not kept off. (Only Windows knows a file that others
/// may read and not write. Elsewhere the lock is for this one alone, and only who asks for a lock meets it: a copy of the
/// directory can be made as before.)</para>
///
/// <para>A mark speaks of logs of its own version and of earlier ones, never of later ones
/// (<see cref="SpanLog.Version"/>): a later release's log, left alone here, is still that release's to read. When that release
/// is back it has read them, and has them in no segment yet: until it has, its marks say of which version the logs are that
/// were done before.</para>
///
/// <code>
///   0  magic      uint32
///   4  version    uint16   of the logs it speaks of
///   6  length     uint16   of the segment's name, 0 for none
///   8  number     int64    of this write; the greater of the two places counts
///  16  done       int64    logs up to this are in segments that have been on the disk
///  24  upTo       int64    logs up to this are in the segment named, when it is there
///  32  earlier    int64    the number of the log an earlier release left, 0 for none
///  40  length     int64    of that file
///  48  start      uint32   CRC32C of its first bytes
///  52  length     uint16   of the other segment's name, 0 for none
///  54  version    uint16   of the logs "done" speaks of, 0 when it is the one above
///  56  names      UTF-8    one behind the other
/// 508  CRC32C     uint32   of all before it
/// </code>
/// </summary>
internal sealed class SpanLogMark : IDisposable
{
    public const string FileName = "spans.mark";

    private const uint Magic = 0x4B52_4D53;             // "SMRK"
    private const int  Place = 512, NameAt = 56, CrcAt = Place - 4;

    /// <summary>Whom the open mark keeps off: whoever wants to write to it.</summary>
    private static readonly FileShare Others = OperatingSystem.IsWindows() ? FileShare.Read : FileShare.None;

    /// <summary>The longest name that fits: a segment's is half of it.</summary>
    internal const int LongestName = (CrcAt - NameAt) / 2;

    /// <summary>What a mark says.</summary>
    /// <param name="Done">Logs up to this one are in segments, whatever has become of those since.</param>
    /// <param name="UpTo">Logs up to this one are in <paramref name="Segment"/>, if it is there.</param>
    /// <param name="Segment">The name of a segment. Null when nothing hangs on one.</param>
    /// <param name="Version">Of the logs it speaks of: those of later ones it does not know.</param>
    /// <param name="Earlier">The log of an earlier release that has one of the numbers.</param>
    /// <param name="Other">Another segment that has them all, if it is there. Null for none.</param>
    /// <param name="DoneVersion">Of the logs <paramref name="Done"/> speaks of, when that is not <paramref name="Version"/>; else 0.</param>
    internal readonly record struct Words(long Done, long UpTo, string? Segment, int Version, EarlierLog Earlier = default, string? Other = null, int DoneVersion = 0);

    private readonly SafeFileHandle _file;
    private long _number;

    /// <summary>Test seam: may write a part of a place and throw, as a disk without room does.</summary>
    internal SpanLog.Writer WritePlace = RandomAccess.Write;

    private SpanLogMark(SafeFileHandle file) => _file = file;

    /// <summary>What the mark said when it was opened. Nothing, of a new one or one that reads as none.</summary>
    public Words Found { get; private set; }

    /// <summary>Opens the mark of a directory, or makes it.</summary>
    /// <exception cref="IOException">
    /// It cannot be opened or read. A start that went on would not know what is in the segments already, or run beside the server that has it open.
    /// </exception>
    public static SpanLogMark Open(string directory)
    {
        string path = Path.Combine(directory, FileName);
        FileRefusal.ThrowIfRefused(path, FileRefusal.Access.Open);
        var file = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, Others);
        try
        {
            var mark = new SpanLogMark(file);
            Span<byte> place = stackalloc byte[Place];
            for (int i = 0; i < 2; i++)
            {
                if (ReadAll(file, place, i * Place) && TryRead(place, out long number, out var words) && number > mark._number)
                    (mark._number, mark.Found) = (number, words);
            }
            return mark;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>Says something else, and has it on the disk when it returns.</summary>
    /// <param name="doneVersion">Of the logs <paramref name="done"/> speaks of.</param>
    public void Say(long done, long upTo = 0, string? segment = null, EarlierLog earlier = default, string? other = null, int doneVersion = SpanLog.Version) =>
        Say(new Words(done, upTo, segment, SpanLog.Version, earlier, other, doneVersion == SpanLog.Version ? 0 : doneVersion));

    internal void Say(Words words)
    {
        Span<byte> place = stackalloc byte[Place];
        Write(place, _number + 1, words);
        WritePlace(_file, place, ((_number + 1) & 1) * Place);
        RandomAccess.FlushToDisk(_file);
        _number++;                                      // a write that failed is made again in its place: the other one holds what was said last
    }

    private static void Write(Span<byte> place, long number, Words words)
    {
        place.Clear();
        int length = LengthOf(words.Segment), other = LengthOf(words.Other);
        BinaryPrimitives.WriteUInt32LittleEndian(place, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(place[4..], (ushort)words.Version);
        BinaryPrimitives.WriteUInt16LittleEndian(place[6..], (ushort)length);
        BinaryPrimitives.WriteInt64LittleEndian(place[8..], number);
        BinaryPrimitives.WriteInt64LittleEndian(place[16..], words.Done);
        BinaryPrimitives.WriteInt64LittleEndian(place[24..], words.UpTo);
        BinaryPrimitives.WriteInt64LittleEndian(place[32..], words.Earlier.Number);
        BinaryPrimitives.WriteInt64LittleEndian(place[40..], words.Earlier.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(place[48..], words.Earlier.Start);
        BinaryPrimitives.WriteUInt16LittleEndian(place[52..], (ushort)other);
        BinaryPrimitives.WriteUInt16LittleEndian(place[54..], (ushort)words.DoneVersion);
        Encoding.UTF8.GetBytes(words.Segment, place[NameAt..]);
        Encoding.UTF8.GetBytes(words.Other, place[(NameAt + length)..]);
        BinaryPrimitives.WriteUInt32LittleEndian(place[CrcAt..], Crc32c.Append(0, place[..CrcAt]));

        static int LengthOf(string? name)
        {
            int length = name is null ? 0 : Encoding.UTF8.GetByteCount(name);
            return length <= LongestName ? length : throw new ArgumentException($"A segment's name of {length} bytes does not fit into the mark of the span log.", nameof(words));
        }
    }

    private static bool TryRead(ReadOnlySpan<byte> place, out long number, out Words words)
    {
        (number, words) = (0, default);
        if (BinaryPrimitives.ReadUInt32LittleEndian(place) != Magic) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(place[CrcAt..]) != Crc32c.Append(0, place[..CrcAt])) return false;
        int length = BinaryPrimitives.ReadUInt16LittleEndian(place[6..]), other = BinaryPrimitives.ReadUInt16LittleEndian(place[52..]);
        if (length > LongestName || other > LongestName) return false;

        number = BinaryPrimitives.ReadInt64LittleEndian(place[8..]);
        words  = new Words(
            BinaryPrimitives.ReadInt64LittleEndian(place[16..]),
            BinaryPrimitives.ReadInt64LittleEndian(place[24..]),
            NameIn(place.Slice(NameAt, length)),
            BinaryPrimitives.ReadUInt16LittleEndian(place[4..]),
            new EarlierLog(BinaryPrimitives.ReadInt64LittleEndian(place[32..]), BinaryPrimitives.ReadInt64LittleEndian(place[40..]), BinaryPrimitives.ReadUInt32LittleEndian(place[48..])),
            NameIn(place.Slice(NameAt + length, other)),
            BinaryPrimitives.ReadUInt16LittleEndian(place[54..]));
        return true;

        static string? NameIn(ReadOnlySpan<byte> bytes) => bytes.IsEmpty ? null : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Fills a buffer from a place of a file. False when the file ends before.</summary>
    internal static bool ReadAll(SafeFileHandle file, Span<byte> into, long at)
    {
        while (into.Length > 0)
        {
            int read = RandomAccess.Read(file, into, at);
            if (read == 0) return false;
            into = into[read..];
            at  += read;
        }
        return true;
    }

    public void Dispose() => _file.Dispose();
}
