using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Ameto.Columnar;
using Ameto.Core;
using Ameto.Tracing.Ingestion;

namespace Ameto.Tracing.Storage;

/// <summary>
/// THE LOG OF THE SPANS IN MEMORY. A span is written here before a read can see it, so that a server that ends without
/// its last flush has it again when it starts; only then may spans be gathered for minutes and become one segment.
///
/// <para><b>One file for each flush</b> (<c>spans-000012.wal</c>). A flush takes what is in memory and has the log go on in the
/// next file (<see cref="Cut"/>); once its segment has a name, the files up to there go (<see cref="LetGo"/>). Nothing is
/// moved or written over, and a flush that fails has nothing to undo: its spans are in memory and in their files until it is
/// written after all. A start takes back what files there are, and goes on in a new one.</para>
///
/// <para><b>What a file holds</b>: frames, each the spans of a batch the ingest handed over, as rows
/// (<see cref="SpanLogRows"/>), packed. The packing goes on from frame to frame, so a small request costs little more than its
/// share of a large one: the names, the keys and the statements it has are those of the ones before. That makes a frame
/// readable after all before it only, and so a read ends at the first one that is not whole.</para>
///
/// <para><b>How a span is not lost, nor there twice.</b> A frame is written whole or its spans are refused, and the ring they
/// came from offers them again. They join the hot tier after that, under the engine's lock; when a flush cut the log in
/// between, their frame is in a file the flush takes along and their spans are not, so they are written again
/// (<see cref="Number"/>). What is in a segment and still in the log when the server ends is known by the mark
/// (<see cref="SpanLogMark"/>).</para>
///
/// <para><b>What is NOT promised</b>, by choice: a frame is given to the operating system, and nothing waits for the disk to have
/// it. That outlives the process, killed or not. The machine losing its power can lose what the system had not
/// written yet, some seconds of spans on most; the checksums make that a clean end of the file, not a wrong span.</para>
///
/// <code>
///   file     0  magic   uint32          frame    0  length   uint32   of the packed rows
///            4  version uint16                   4  length   uint32   of the rows
///            6  0       uint16                   8  spans    uint32   and, as the highest bit: the packing starts anew here
///            8  number  int64                   12  CRC32C   uint32   of the file's number, the frame's place, the 12 bytes, the packed rows
///           16  CRC32C  uint32                  16  the packed rows
///           20  frames
/// </code>
/// </summary>
internal sealed partial class SpanLog : IDisposable
{
    /// <summary>
    /// The version of the log. 1 to 3 were those of the one file <c>spans.wal</c>, see <see cref="EarlierSpanLog"/>. The rows of 4 say
    /// nothing of what a span has besides its attributes, and are read as those of 5 that have nothing to say of it.
    /// </summary>
    public const int Version = 5;

    private const uint Magic = 0x474F_4C53;                 // "SLOG"
    internal const int FileHead = 20, FrameHead = 16;
    private const uint StartsAnew = 1u << 31;

    private const string NameStart = "spans-", Extension = ".wal";

    /// <summary>
    /// The most spans in a frame, and how many bytes of what they carry end one earlier. A frame is what is written at
    /// once and lost at once when it is cut off, and a flush can begin after any of them.
    /// </summary>
    internal const int MostSpans = 512, EnoughBytes = 256 * 1024;

    /// <summary>The rows of a frame are no longer than this: those before the last are not enough bytes, and the last is one the ring had room for.</summary>
    internal const long MostRows = EnoughBytes + SpanLogRows.MostFixedBytes + SpanRingBuffer.MostBytes;

    /// <summary>zstd's fastest, with 256 KB to look back: some thousand spans, and no more memory than a frame takes anyway.</summary>
    private const int Quality = 1, WindowLog2 = 18;

    /// <summary>A buffer that had to be longer than this for one frame is given back after it.</summary>
    private const int MostKeptBytes = 1024 * 1024;

    private sealed class LogFile(long number, string path, bool isEarlier = false)
    {
        public readonly long   Number = number;
        public readonly string Path   = path;

        /// <summary>It is the one an earlier release left (<see cref="EarlierSpanLog"/>).</summary>
        public readonly bool   IsEarlier = isEarlier;

        /// <summary>How much of it is frames that are whole. The next one goes there.</summary>
        public long            Length;
        public SafeFileHandle? Handle;
    }

    private readonly string  _directory;
    private readonly ILogger _logger;

    // ── Under _gate: the files, and the frame being made ─────────────

    private readonly Lock          _gate  = new();
    private readonly List<LogFile> _files = [];             // by number; the last is written to, when it is open
    private LogFile?               _open;
    private readonly PooledBytes   _rows = new(64 * 1024), _packed = new(16 * 1024), _service = new(256);
    private ZstandardEncoder?      _encoder;
    private bool                   _startsAnew = true;      // the encoder has seen rows that are in no file, or none of this file
    private bool                   _isDisposed;

    /// <summary>See <see cref="Number"/>. Raised under the engine's lock, read under <see cref="_gate"/>.</summary>
    private long _number;

    // ── Under _marking: what is in segments ──────────────────────────

    private readonly Lock         _marking = new();
    private readonly SpanLogMark  _mark;
    private long                  _done;                    // all files up to this one are in segments
    private int                   _doneVersion = Version;   // that are of this version or an earlier one. See SpanLogMark.Words
    private long                  _inDoubt;                 // up to this one they are in a segment whose name may not have reached the disk
    private readonly List<string> _refused = [];            // files that were to be deleted
    private readonly List<string> _tried   = [];            // segments the flushes since it last let go have given a name, or were about to
    private EarlierLog            _earlier;                 // the log of an earlier release, while it is there
    private volatile string?      _needed;                  // see Needs

    // ── Test seams ───────────────────────────────────────────────────

    internal delegate void Writer(SafeFileHandle file, ReadOnlySpan<byte> bytes, long at);

    /// <summary>Writes a frame: may write a part of it and throw, as a disk without room does.</summary>
    internal Writer         WriteFrame = RandomAccess.Write;
    internal Action<string> DeleteFile = File.Delete;

    /// <summary>Has the names of a directory's files on the disk. False when it could not be done.</summary>
    internal Func<string, bool> SyncDirectory = DurableFile.SyncDirectory;

    /// <summary>A frame is written and its spans are not in the hot tier yet.</summary>
    internal Action?        AppendedForTest;

    internal SpanLogMark    MarkForTest => _mark;

    /// <summary>What its buffers take between two frames.</summary>
    internal int            BufferBytesForTest => _rows.Capacity + _packed.Capacity + _service.Capacity;

    // ── A start ──────────────────────────────────────────────────────

    /// <summary>
    /// Opens the log of a directory. Files that are in segments go; the others are there for <see cref="Replay"/>.
    /// </summary>
    /// <exception cref="IOException">
    /// The directory, the mark or a file cannot be read, or another server has the log open. The caller does not start then.
    /// </exception>
    public static SpanLog Open(string directory, ILogger logger) => Open(directory, SpanLogMark.Open(directory), logger);

    /// <summary>As the other, with the directory's mark, which the log closes.</summary>
    internal static SpanLog Open(string directory, SpanLogMark mark, ILogger logger)
    {
        try { return new SpanLog(directory, mark, logger); }
        catch
        {
            mark.Dispose();
            throw;
        }
    }

    private SpanLog(string directory, SpanLogMark mark, ILogger logger)
    {
        (_directory, _mark, _logger) = (directory, mark, logger);

        var said = mark.Found;
        _done    = said.Done;
        if (said.Done > 0) _doneVersion = said.DoneVersion > 0 ? said.DoneVersion : said.Version;
        _number  = Math.Max(said.Earlier.Number, Math.Max(said.Done, said.UpTo));
        // A segment that cannot be looked at is not known to be there: at worst its spans are there twice.
        string? there = said.UpTo <= said.Done ? null : IsThere(said.Segment) ? said.Segment : IsThere(said.Other) ? said.Other : null;
        if (there is not null)
        {
            DurableFile.SyncDirectory(directory);           // the segment has its name for good before its spans are in no log any more
            (_done, _doneVersion) = (said.UpTo, said.Version);
        }

        bool isLeft = false;
        foreach (string path in Directory.GetFiles(directory, NameStart + "*" + Extension))
        {
            string name = Path.GetFileName(path);
            if (!TryParseName(name, out long number)) continue;
            _number = Math.Max(_number, number);
            // Of a file of a later version than it knew an earlier release has said nothing: that one is not done before it is known what it is.
            bool isDone = number <= _done, isSurelyDone = isDone && _doneVersion >= Version;

            int version;
            try { version = VersionOf(path, number); }
            catch (Exception ex) when (isSurelyDone && ex is IOException or UnauthorizedAccessException)
            {
                // It is not needed. That it is this log's to delete is not known either.
                _logger.LogWarning(ex, "{File} could not be opened to be deleted: its spans are in a segment. The next start tries it again", name);
                isLeft = true;
                continue;
            }
            if (version > Version)
            {
                _logger.LogError("{File} is a span log of format v{Version}, of a later release. It is left as it is, and its spans are not read: this release knows formats up to v{Known}",
                                 name, version, Version);
            }
            else if (version == NotKnown)
            {
                // One of this log's whose spans are in a segment, or one that nobody could read before this log began: the number does not tell them apart.
                if (isSurelyDone) _logger.LogWarning("{File} is no span log this release can read. It is left as it is. Nothing is missing if it is one of this log's, for the files of that number are in segments. Delete it when nothing is to be made of it any more", name);
                else              _logger.LogError("{File} is no span log this release can read: its head is damaged, and nothing sound is behind it. It is left as it is: spans that were only in there are missing. Delete it when nothing is to be made of it any more", name);
            }
            else if (isDone && version <= _doneVersion) Delete(path);
            else _files.Add(new LogFile(number, path));
        }
        FindEarlier(said.Earlier);
        _number++;
        _files.Sort(static (a, b) => a.Number.CompareTo(b.Number));

        // One that is there still is not to be read by the next start either, whatever becomes of the segment by then.
        if ((isLeft || _refused.Count > 0) && !Say()) _needed = there;

        bool IsThere(string? segment) => segment is not null && FileLook.Of(Path.Combine(directory, segment)) == FilePresence.There;
    }

    /// <summary>
    /// The log an earlier release left is read as the others are, and has a number among them. It keeps its name, for a release
    /// that is put back: so the mark says which one it was that has the number, for that release may have written to it since.
    /// </summary>
    private void FindEarlier(EarlierLog said)
    {
        try { File.Delete(Path.Combine(_directory, EarlierSpanLog.Unfinished)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* nobody reads it, and the next start tries again */ }

        string path = Path.Combine(_directory, EarlierSpanLog.FileName);
        if (FileLook.Of(path) == FilePresence.Gone) return;
        var found = EarlierSpanLog.Look(path);
        if (said.Number > 0 && found.IsTheSameAs(said)) _earlier = said;
        else
        {
            // Before those of this log that are there: their spans came after its own. (They did not when that release was put
            // back in between. That changes the order the spans are read in, and nothing else.)
            long first = long.MaxValue;
            foreach (var file in _files) first = Math.Min(first, file.Number);
            _earlier = found with { Number = _files.Count > 0 && first - 1 > _done ? first - 1 : ++_number };
        }
        if (_earlier.Number <= _done) Delete(path);
        else _files.Add(new LogFile(_earlier.Number, path, isEarlier: true));
    }

    /// <summary>Hands over the spans of all files, in the order they came in. How many there were.</summary>
    /// <exception cref="IOException">A file cannot be read. All of them are kept.</exception>
    /// <remarks>What <paramref name="each"/> throws comes back to the caller, who has not got all spans then: nothing is to be let go of.</remarks>
    public int Replay(LoggedSpan each)
    {
        int spans = 0;
        LoggedSpan count = (in span, name, service, attributes, more) => { each(in span, name, service, attributes, more); spans++; };
        using var decoder = new ZstandardDecoder();
        LogFile? unread = null;
        foreach (var file in _files)
        {
            if (!file.IsEarlier) ReplayFile(file, decoder, count);
            else if (EarlierSpanLog.Read(file.Path, _logger, count) is { } sound) file.Length = sound;
            else unread = file;
        }
        if (unread is not null)
        {
            // Nobody has what is in it: so it is not deleted with the others, and the mark does not say it is done with.
            _files.Remove(unread);
            _earlier = default;
        }
        return spans;
    }

    private void ReplayFile(LogFile file, ZstandardDecoder decoder, LoggedSpan each)
    {
        FileRefusal.ThrowIfRefused(file.Path, FileRefusal.Access.Open);
        using var handle = File.OpenHandle(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
        using var packed = new PooledBytes(64 * 1024);
        using var rows   = new PooledBytes(256 * 1024);
        using var before = new PooledBytes(4096);
        using var now    = new PooledBytes(4096);

        bool isHandedOver = false;                          // what is thrown then says nothing of the file
        LoggedSpan hand = (in span, name, service, attributes, more) =>
        {
            isHandedOver = true;
            each(in span, name, service, attributes, more);
            isHandedOver = false;
        };
        long length = RandomAccess.GetLength(handle), at = FileHead;
        Exception? fault = null;
        while (at < length && TryReadFrame(handle, file.Number, at, length, packed, out uint raw, out uint spans))
        {
            try
            {
                if ((spans & StartsAnew) != 0) decoder.Reset();
                rows.Clear(MostKeptBytes);
                Unpack(decoder, packed.Written, raw, rows);
                SpanLogRows.Read(rows.Written, (int)(spans & ~StartsAnew), before, now, hand);
            }
            catch (Exception ex) when (!isHandedOver && ex is InvalidDataException or OverflowException) { fault = ex; break; }
            at += FrameHead + packed.Length;
        }

        file.Length = Math.Min(at, length);
        if (at < length)
            _logger.LogWarning(fault, "{File} is sound up to byte {At} of {Length}. The spans up to there are back; what was written after it did not reach the disk whole, or was damaged there",
                               Path.GetFileName(file.Path), at, length);
    }

    /// <summary>Reads the frame at a place of a file. False when there is none that is whole.</summary>
    private static bool TryReadFrame(SafeFileHandle file, long number, long at, long length, PooledBytes packed, out uint raw, out uint spans)
    {
        Span<byte> head = stackalloc byte[FrameHead];
        head.Clear();
        bool isThere = SpanLogMark.ReadAll(file, head, at);
        uint stored  = BinaryPrimitives.ReadUInt32LittleEndian(head);
        raw   = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
        spans = BinaryPrimitives.ReadUInt32LittleEndian(head[8..]);
        if (!isThere || !FileBounds.LengthFits(stored, length - at - FrameHead)) return false;

        packed.Clear(MostKeptBytes);
        var bytes = packed.GetSpan((int)stored)[..(int)stored];
        if (!SpanLogMark.ReadAll(file, bytes, at + FrameHead)) return false;
        packed.Advance((int)stored);
        return BinaryPrimitives.ReadUInt32LittleEndian(head[12..]) == Checksum(number, at, head[..12], bytes);
    }

    /// <summary>
    /// Unpacks the rows of a frame. How long they are is what the frame says of itself, and is not believed: a start that made
    /// room for it would run out of memory over one wrong number, and the server would not come up. Room is made as the rows come.
    /// </summary>
    private static void Unpack(ZstandardDecoder decoder, ReadOnlySpan<byte> packed, uint length, PooledBytes rows)
    {
        if (length > MostRows) throw new InvalidDataException($"A frame of the span log says that it unpacks to {length} bytes, and none is that long.");
        while (!packed.IsEmpty)
        {
            // With some room to spare: a decoder that has filled its buffer would leave the end of its input lying.
            var room   = rows.GetSpan((int)Math.Min(length - rows.Length, MostKeptBytes) + 16);
            var status = decoder.Decompress(packed, room, out int consumed, out int written);
            packed = packed[consumed..];
            rows.Advance(written);
            if (status == OperationStatus.InvalidData || (consumed == 0 && written == 0)) throw new InvalidDataException("A frame of the span log does not unpack.");
            if (rows.Length > length) break;
        }
        if (rows.Length != length) throw new InvalidDataException($"A frame of the span log unpacks to {rows.Length} bytes or more, and not to the {length} it says.");
    }

    /// <summary>What <see cref="VersionOf"/> says of a file that may be of any.</summary>
    private const int NotKnown = 0;

    /// <summary>
    /// The version a file says it is of. When its head is damaged its first frame says it, which is sound only read as what it is.
    /// One with nothing in it is this version's: there is nothing to lose.
    /// </summary>
    private static int VersionOf(string path, long number)
    {
        FileRefusal.ThrowIfRefused(path, FileRefusal.Access.Open);
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> head = stackalloc byte[FileHead];
        if (!SpanLogMark.ReadAll(file, head, 0)) return Version;
        if (BinaryPrimitives.ReadUInt32LittleEndian(head) == Magic
            && BinaryPrimitives.ReadUInt32LittleEndian(head[(FileHead - 4)..]) == Crc32c.Append(0, head[..(FileHead - 4)]))
            return BinaryPrimitives.ReadUInt16LittleEndian(head[4..]);

        using var bytes = new PooledBytes(64 * 1024);
        long length = RandomAccess.GetLength(file);
        return TryReadFrame(file, number, FileHead, length, bytes, out _, out _) || IsBlank(file, length) ? Version : NotKnown;
    }

    /// <summary>Whether a file was given its length and nothing else: the machine lost its power before the rest was on the disk.</summary>
    private static bool IsBlank(SafeFileHandle file, long length)
    {
        Span<byte> bytes = stackalloc byte[4096];
        for (long at = 0; at < length; at += bytes.Length)
        {
            var some = bytes[..(int)Math.Min(bytes.Length, length - at)];
            if (!SpanLogMark.ReadAll(file, some, at) || some.ContainsAnyExcept((byte)0)) return false;
        }
        return true;
    }

    // ── Ingest ───────────────────────────────────────────────────────

    /// <summary>
    /// The file the next spans go to. Spans join the hot tier under the engine's lock, and only while this is what
    /// <see cref="Append"/> answered for them: a flush that begins changes it under that lock.
    /// </summary>
    public long Number => Volatile.Read(ref _number);

    /// <summary>The bytes in the files that are there. For diagnostics and tests.</summary>
    public long WrittenBytes
    {
        get
        {
            lock (_gate)
            {
                long bytes = 0;
                foreach (var file in _files) bytes += file.Length;
                return bytes;
            }
        }
    }

    /// <summary>How many spans of a batch, from one on, make the next frame.</summary>
    public static int FrameOf<TBatch>(ref TBatch batch, int from) where TBatch : ISpanBatch, allows ref struct
    {
        int  to = Math.Min(batch.Count, from + MostSpans), i = from;
        long bytes = 0;
        for (; i < to && bytes < EnoughBytes; i++)
            bytes += SpanLogRows.MostFixedBytes + batch.NameUtf8(i).Length + batch.ServiceUtf8(i).Length + batch.Attributes(i).Length + batch.More(i).Length;
        return i - from;
    }

    /// <summary>
    /// Writes a frame. All of its spans are in the log when this returns, and none when it throws. The answer is the number of the
    /// file they are in.
    /// </summary>
    public long Append<TBatch>(ref TBatch batch, int from, int count) where TBatch : ISpanBatch, allows ref struct
    {
        long number;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            number = Number;
            var file = _open?.Number == number ? _open : Begin(number);
            try
            {
                bool anew   = _startsAnew;
                _startsAnew = true;                         // until this frame is in the file
                SpanLogRows.Write(ref batch, from, count, _service, _rows);

                if (file.Length == 0) WriteHead(_packed, number);
                int frame = _packed.Length;
                _packed.GetSpan(FrameHead)[..FrameHead].Clear();
                _packed.Advance(FrameHead);
                Pack(_rows.Written, anew);

                var head = _packed.WrittenSpan.Slice(frame, FrameHead);
                var rows = _packed.WrittenSpan[(frame + FrameHead)..];
                BinaryPrimitives.WriteUInt32LittleEndian(head,       (uint)rows.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(head[4..],  (uint)_rows.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(head[8..],  (uint)count | (anew ? StartsAnew : 0));
                BinaryPrimitives.WriteUInt32LittleEndian(head[12..], Checksum(number, file.Length + frame, head[..12], rows));

                WriteFrame(file.Handle!, _packed.Written, file.Length);
                file.Length += _packed.Length;
                _startsAnew  = false;
            }
            finally
            {
                // At once: the next frame may be a long time in coming.
                _rows.Clear(MostKeptBytes);
                _packed.Clear(MostKeptBytes);
                _service.Clear(MostKeptBytes);
            }
        }
        AppendedForTest?.Invoke();
        return number;
    }

    private LogFile Begin(long number)
    {
        Close(_open);
        _open = null;
        var file = new LogFile(number, Path.Combine(_directory, NameOf(number)));
        _files.EnsureCapacity(_files.Count + 1);            // before there is a file nobody would know of
        FileRefusal.ThrowIfRefused(file.Path, FileRefusal.Access.Open);
        var handle = File.OpenHandle(file.Path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read | FileShare.Delete);
        try
        {
            if (RandomAccess.GetLength(handle) > 0) throw new IOException($"{file.Path} is there already, and is not this server's: is there another one running over the directory?");
        }
        catch
        {
            handle.Dispose();
            throw;
        }
        file.Handle = handle;
        _files.Add(file);
        _startsAnew = true;
        return _open = file;
    }

    private static void Close(LogFile? file)
    {
        file?.Handle?.Dispose();
        if (file is not null) file.Handle = null;
    }

    private void Pack(ReadOnlySpan<byte> rows, bool anew)
    {
        _encoder ??= new ZstandardEncoder(new ZstandardCompressionOptions { Quality = Quality, WindowLog2 = WindowLog2 });
        if (anew) _encoder.Reset();
        int  room = Math.Max(4096, rows.Length / 4), written;
        while (!rows.IsEmpty)
        {
            var status = _encoder.Compress(rows, _packed.GetSpan(room), out int consumed, out written, isFinalBlock: false);
            _packed.Advance(written);
            rows = rows[consumed..];
            if (status == OperationStatus.InvalidData) throw new InvalidOperationException("The rows of a frame of the span log could not be packed.");
        }
        // All of it, so that the frame can be read when there is nothing after it.
        while (true)
        {
            var status = _encoder.Flush(_packed.GetSpan(room), out written);
            _packed.Advance(written);
            if (status == OperationStatus.Done) return;
            if (status == OperationStatus.InvalidData) throw new InvalidOperationException("The rows of a frame of the span log could not be packed.");
        }
    }

    private static void WriteHead(PooledBytes to, long number)
    {
        var head = to.GetSpan(FileHead)[..FileHead];
        head.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(head, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(head[4..], Version);
        BinaryPrimitives.WriteInt64LittleEndian(head[8..], number);
        BinaryPrimitives.WriteUInt32LittleEndian(head[(FileHead - 4)..], Crc32c.Append(0, head[..(FileHead - 4)]));
        to.Advance(FileHead);
    }

    /// <summary>Of a frame at its place in its file: one that lies elsewhere, left there by whatever had the disk before, is none.</summary>
    private static uint Checksum(long number, long at, ReadOnlySpan<byte> head, ReadOnlySpan<byte> rows)
    {
        Span<byte> place = stackalloc byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(place, number);
        BinaryPrimitives.WriteInt64LittleEndian(place[8..], at);
        return Crc32c.Append(Crc32c.Append(Crc32c.Append(0, place), head), rows);
    }

    // ── A flush ──────────────────────────────────────────────────────

    /// <summary>
    /// A flush takes along all that is in the hot tier: the log goes on in the next file. The answer is the number of the last
    /// file its spans are in. Under the engine's lock, with the spans; it waits for nothing and does not fail.
    /// </summary>
    public long Cut() => Interlocked.Increment(ref _number) - 1;

    /// <summary>
    /// The files up to <paramref name="upTo"/> are in the segment <paramref name="segment"/>, once there is one of that name. To be
    /// said before it gets it.
    /// </summary>
    public void Covers(long upTo, string segment)
    {
        lock (_marking)
        {
            LetGoOfDoubts();
            // An earlier try of the same flush may have left one that could be neither listed nor deleted: that has the spans too.
            _tried.RemoveAll(name => FileLook.Of(Path.Combine(_directory, name)) == FilePresence.Gone);
            string? other = _tried.Count > 0 ? _tried[0] : null;
            _tried.Add(segment);
            _needed = segment;
            Say(upTo, segment, other);
        }
    }

    /// <summary>
    /// Whether the next start would look for a segment by its name, because files of the log are there still whose spans are in it.
    /// Merged into another by then, it would not be found, and its spans would come back from the log besides.
    /// </summary>
    public bool Needs(string segment) => segment == _needed;

    /// <summary>
    /// Has the mark say what is in segments. That it cannot be written stops nothing: a flush is worth more than what the mark keeps
    /// from happening. Whether it could.
    /// </summary>
    private bool Say(long upTo = 0, string? segment = null, string? other = null)
    {
        try
        {
            _mark.Say(_done, upTo, segment, _earlier, other, _doneVersion);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "{File} could not be written. A server that ends before the next flush may have spans twice after it starts again: from the log, and from their segment", SpanLogMark.FileName);
            return false;
        }
    }

    /// <summary>The files up to <paramref name="upTo"/> are in a segment, and go.</summary>
    /// <param name="isSafe">The segment's name has reached the disk. Until it has the files stay: a power loss could take the name back, and the segment with it.</param>
    public void LetGo(long upTo, bool isSafe = true)
    {
        lock (_marking)
        {
            if (isSafe) LetGoLocked(upTo);
            else _inDoubt = Math.Max(_inDoubt, upTo);
        }
    }

    /// <summary>
    /// Lets go of the files whose segment had a name that was not known to have reached the disk. At the next flush whether it is known by then
    /// or not: some time has gone by, and the system writes such things of itself within seconds; where a directory cannot be written
    /// through at all, to keep the files longer would be to keep all there ever are. At the end of the log no time may have gone by, and the
    /// machine may end too: they stay unless it is known, and the next start sees by the mark whether the segment is there.
    /// </summary>
    private void LetGoOfDoubts(bool isTheEnd = false)
    {
        if (_inDoubt <= _done) return;
        bool isSafe = SyncDirectory(_directory);
        if (isSafe || !isTheEnd) LetGoLocked(_inDoubt);
    }

    private void LetGoLocked(long upTo)
    {
        List<LogFile> gone;
        lock (_gate)
        {
            if (_open?.Number <= upTo)
            {
                Close(_open);
                _open = null;
            }
            gone = _files.FindAll(file => file.Number <= upTo);
            _files.RemoveAll(file => file.Number <= upTo);
        }
        (_done, _doneVersion) = (Math.Max(_done, upTo), Version);           // a flush takes along all that was read
        _tried.Clear();
        DeleteRefused();
        foreach (var file in gone) Delete(file.Path);
        // A file that is still there is not to be read again, whatever becomes of the segment.
        if (_refused.Count == 0 || Say()) _needed = null;
    }

    private void DeleteRefused()
    {
        var before = _refused.ToArray();
        _refused.Clear();
        foreach (string path in before) Delete(path);
    }

    private void Delete(string path)
    {
        try
        {
            DeleteFile(path);
            // The next one of its name is another, even should it look like this one.
            if (Path.GetFileName(path) == EarlierSpanLog.FileName) _earlier = default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _refused.Add(path);
            _logger.LogWarning(ex, "{File} could not be deleted: its spans are in a segment. It is tried again at the next flush", Path.GetFileName(path));
        }
    }

    // ── Names, and the end ───────────────────────────────────────────

    internal static string NameOf(long number) => NameStart + number.ToString("D6", CultureInfo.InvariantCulture) + Extension;

    /// <summary>A name in other letters is the same to a file system that does not tell them apart, and the file is in the way there.</summary>
    internal static bool TryParseName(string name, out long number)
    {
        number = 0;
        return name.StartsWith(NameStart, StringComparison.OrdinalIgnoreCase) && name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)
            && long.TryParse(name.AsSpan()[NameStart.Length..^Extension.Length], NumberStyles.None, CultureInfo.InvariantCulture, out number)
            && number > 0 && name.Equals(NameOf(number), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Closes the log. What is still in it has reached the disk: this end may be the machine's too. The mark is the last to be
    /// closed, for it keeps other servers off the rest.
    /// </summary>
    public void Dispose()
    {
        lock (_marking)
        {
            lock (_gate)
            {
                if (_isDisposed) return;
                _isDisposed = true;
            }
            try
            {
                LetGoOfDoubts(isTheEnd: true);
                DeleteRefused();
                lock (_gate)
                    foreach (var file in _files) if (!file.IsEarlier && file.Length > 0) WriteThrough(file);
            }
            finally
            {
                lock (_gate)
                {
                    Close(_open);
                    _open = null;
                    _encoder?.Dispose();
                    _rows.Dispose();
                    _packed.Dispose();
                    _service.Dispose();
                }
                _mark.Dispose();
            }
        }
    }

    private void WriteThrough(LogFile file)
    {
        try
        {
            using var again = file.Handle is null ? File.OpenHandle(file.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete) : null;
            RandomAccess.FlushToDisk(file.Handle ?? again!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "{File} could not be written through to the disk", Path.GetFileName(file.Path));
        }
    }
}
