using System.Buffers;
using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Text;
using K4os.Compression.LZ4;
using Microsoft.Win32.SafeHandles;
using Ameto.Core;
using Ameto.Core.Serialization;
using Ameto.Storage.Columnar;

namespace Ameto.Storage;

/// <summary>
/// Reads events from a cold-tier .seg file (v3, columnar) using memory-mapped I/O.
/// Older v1/v2 files are rejected — the data directory must be deleted on upgrade.
/// </summary>
public sealed partial class SegmentReader : ISegmentReader
{
    private const uint   MagicHeader      = 0x52_44_4C_47;
    private const uint   MagicFooter      = 0x52_44_46_54;
    // v4: TraceId/SpanId/ServiceName columns; block-index entry = (offset, firstId).
    // v5: block-index entry gains FirstOrdinal (file-order position of the block's first
    //     event) and index posting lists store file ordinals — enables candidate-driven
    //     block/row skipping. v4 segments remain readable (full scan, no skipping).
    // v6: block-index entry carries the block's MinTs (time zone map).
    // v7: INDEX GROUPS — the three index sections repeat per group of blocks instead of once
    //     per file, and a group directory names their offsets and time bounds. v4-v6 files
    //     stay readable as ONE implicit group covering the whole file, so no data is wiped.
    // v8: a block is a COLUMNAR PAGE (see SegmentReader.Pages.cs); the file around the blocks is
    //     v7's. Files up to v7 keep their LZ4 blocks and the code that reads them.
    private const ushort MinSupportedVersion = 4;
    internal const ushort MaxSupportedVersion = 8;

    /// <summary>Block MinTs for a pre-v6 segment, which has no zone map — never prunes.</summary>
    private const long UnknownBlockMinTs = long.MinValue;

    /// <summary>Group-directory entry size on disk — one definition, shared with the writer.</summary>
    private const int GroupEntrySize = SegmentWriter.GroupEntrySize;

    /// <summary>The fixed header (magic … min level) every supported version starts with, and the footer every one ends with.</summary>
    private const int HeaderSize = 39, FooterSize = 44;

    /// <summary>
    /// An offset the file's own bytes give, checked before anything is read AT it (#119 review F1):
    /// outside [<paramref name="min"/>, <paramref name="max"/>] it is a torn word, and named as the bytes
    /// it is. Unchecked, a position inside the view's last few bytes failed
    /// <c>UnmanagedMemoryAccessor.Read</c> with a plain <see cref="ArgumentException"/> ("not enough
    /// bytes remaining") — which says nothing about the file to a classifier, so the catalog scan kept
    /// the torn segment as unreachable, the store Degraded, at every start, instead of setting it aside
    /// once. One comparison; nothing allocated unless it throws.
    /// </summary>
    private static void RequireOffsetWithin(long offset, long min, long max, string what, string filePath)
    {
        if (offset < min || offset > max)
            throw new InvalidDataException(
                $"{what} offset {offset} in {filePath} is outside [{min}, {max}] — a torn or foreign segment");
    }

    private readonly long _blockIndexOffset;

    /// <summary>
    /// Index groups in file order. Exactly one synthetic entry for v4-v6, whose section
    /// offsets are the footer's file-level ones — so every consumer can be written against
    /// groups alone and old files need no special case beyond this constructor.
    /// </summary>
    private readonly SegmentIndexGroup[] _groups;

    /// <summary>
    /// Per-block (byte offset, min timestamp). MinTs is the v6 time zone map and is
    /// non-decreasing, because blocks are written in (ts, id) order — that ordering is
    /// what lets a windowed read skip blocks instead of decompressing them.
    /// <see cref="UnknownBlockMinTs"/> for pre-v6 files.
    /// </summary>
    private readonly (long FileOffset, long MinTs)[] _blocks;

    /// <summary>Per-block file ordinal of its first event (v5+); null for v4 segments.</summary>
    private readonly uint[]? _blockOrdinals;

    /// <summary>The blocks are pages (v8), not LZ4 frames of columns.</summary>
    private readonly bool _paged;

    private readonly MemoryMappedFile         _mmf;
    private readonly MemoryMappedViewAccessor _view;
    private readonly long                     _fileSize;

    public SegmentInfo Info { get; }

    /// <summary>
    /// The file's last-write time (UTC ticks), from the stat <see cref="Open"/> makes anyway. A
    /// segment is never rewritten in place, so this changes only when the file behind the path is
    /// replaced — which is what a cache keyed by path needs to notice (#80 review).
    /// </summary>
    public long LastWriteTicks { get; }

    /// <summary>
    /// CRC32C of the block index, computed over the bytes <see cref="Open"/> reads anyway — no
    /// extra I/O. The format stores no content digest; this one moves whenever any block's
    /// offset, zone-map timestamp or first ordinal does, i.e. whenever the compressed content is
    /// laid out differently, even in a file of the same size and group layout.
    /// </summary>
    public uint BlockIndexCrc { get; }

    /// <param name="computeUncompressedBytes">
    /// When true, <see cref="SegmentInfo.UncompressedBytes"/> is the real sum of the
    /// blocks' uncompressed sizes (two 4-byte reads at each block offset, both in the
    /// same page — pages in a slice of every block). The merge planner's co-fit gate needs the honest value,
    /// so the catalog-building call sites (startup scan, replication import) pass
    /// true. Query/merge-read opens keep the default: they never read the field, and
    /// paying a page-fault walk over the whole file on every query open would undo
    /// the header+footer-only open this reader is designed around. With the default,
    /// UncompressedBytes falls back to the compressed file size (legacy value).
    /// </param>
    public static SegmentReader Open(string filePath, bool computeUncompressedBytes = false)
    {
        // The file is opened, not looked at first (round-6 review R5-M6's class). FileInfo.Exists answers
        // false for a file it could not look at as well (a share that did not answer, an access check),
        // and this turned that false into a FileNotFoundException, which its callers read as "the segment
        // is gone": merge recovery took a whole output for one that never landed, freed its sources and
        // dropped the manifest, and the next start served the output beside them. The open says what the
        // file system says — FileNotFound only for a file that is not there — and the size and the write
        // time come off its handle. The share mode is what CreateFromFile by path opened with (Read).
        FileRefusal.ThrowIfRefused(filePath, FileRefusal.Access.Open);
        var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
        MemoryMappedFile mmf;
        long fileSize, lastWriteTicks;
        try
        {
            fileSize = fs.Length;
            ThrowIfShorterThanFooter(filePath, fileSize);
            lastWriteTicks = File.GetLastWriteTimeUtc(fs.SafeFileHandle).Ticks;
            mmf = MemoryMappedFile.CreateFromFile(fs, null, 0, MemoryMappedFileAccess.Read,
                                                  HandleInheritability.None, leaveOpen: false);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
        return Map(mmf, filePath, fileSize, computeUncompressedBytes, lastWriteTicks);   // the mapping owns the handle now
    }

    /// <summary>
    /// Opens a segment through a handle the caller ALREADY HOLDS on its file, instead of opening the
    /// path again: the mapping is made from <paramref name="handle"/>, and the size and write time
    /// come from it too, so nothing here resolves <paramref name="filePath"/>, which only names the
    /// file in the reader's <see cref="Info"/> and in its exceptions.
    ///
    /// <para>For the pin a query takes on every segment of its window when it snapshots the catalog
    /// (#114). The query opens its segments lazily, a batch at a time as the merge front reaches
    /// them, and a merge can commit in between: by then the catalog has swapped the sources out
    /// and unlinked them, and opening one BY PATH finds nothing — the query skipped it and lost its
    /// rows, while the merge output that holds them was not in the query's snapshot either. A
    /// handle taken at snapshot time keeps the file: on Linux the inode outlives the unlink, on
    /// Windows the unlink fails and is parked until the handle goes (see the share mode the query
    /// pins with).</para>
    ///
    /// <para>THE HANDLE STAYS THE CALLER'S. The mapping is created with <c>leaveOpen</c>, so
    /// <see cref="Dispose"/> releases the view and the mapping and never the handle; the caller
    /// closes it after every reader made from it, which is the order a mapping needs anyway.</para>
    /// </summary>
    public static SegmentReader Open(SafeFileHandle handle, string filePath, bool computeUncompressedBytes = false)
    {
        ArgumentNullException.ThrowIfNull(handle);

        long fileSize = RandomAccess.GetLength(handle);
        ThrowIfShorterThanFooter(filePath, fileSize);
        long lastWriteTicks = File.GetLastWriteTimeUtc(handle).Ticks;
        var mmf = MemoryMappedFile.CreateFromFile(
            handle, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        return Map(mmf, filePath, fileSize, computeUncompressedBytes, lastWriteTicks);
    }

    /// <summary>
    /// A file too short to hold even a footer is not a segment in any version this reader
    /// knows -- it is the torn write a power cut leaves behind. Named as corruption
    /// (InvalidDataException) so callers that quarantine on it can tell bytes from
    /// circumstance: without this guard a zero-byte file failed the MAPPING with
    /// ArgumentException and a sub-footer file failed the footer read with
    /// ArgumentOutOfRangeException, neither of which names the file as the problem -- and
    /// the more torn the file, the more certainly it dodged the quarantine.
    /// </summary>
    private static void ThrowIfShorterThanFooter(string filePath, long fileSize)
    {
        if (fileSize < 44)   // the footer is 44 bytes in every supported version
            throw new InvalidDataException(
                $"Segment file {filePath} is {fileSize} bytes -- too short to hold a segment footer; a torn or empty file.");
    }

    /// <summary>
    /// What both <c>Open</c> overloads do once they have a mapping, wherever it came from: the
    /// view over the whole file, the parse, the count. Owns <paramref name="mmf"/> from here on:
    /// a failure disposes it before rethrowing.
    /// </summary>
    private static SegmentReader Map(
        MemoryMappedFile mmf, string filePath, long fileSize, bool computeUncompressedBytes, long lastWriteTicks)
    {
        MemoryMappedViewAccessor? view = null;
        try
        {
            view = mmf.CreateViewAccessor(0, fileSize, MemoryMappedFileAccess.Read);
            var reader = new SegmentReader(filePath, mmf, view, fileSize, computeUncompressedBytes, lastWriteTicks);
            Interlocked.Increment(ref Opens);
            return reader;
        }
        catch
        {
            view?.Dispose();
            mmf.Dispose();
            throw;
        }
    }

    private SegmentReader(string filePath, MemoryMappedFile mmf, MemoryMappedViewAccessor view, long fileSize,
                          bool computeUncompressedBytes, long lastWriteTicks)
    {
        _mmf      = mmf;
        _view     = view;
        _fileSize = fileSize;
        LastWriteTicks = lastWriteTicks;

        long footerStart = fileSize - FooterSize;

        // The footer is parsed BEFORE the header, so its five int64 slots are read raw and
        // only interpreted once the version is known. v7 reuses slot 0 for the group
        // directory offset; v4-v6 spend slots 0-2 on the file-level section offsets.
        long slot0           = ReadInt64At(footerStart);
        long slot1           = ReadInt64At(footerStart + 8);
        long slot2           = ReadInt64At(footerStart + 16);
        _blockIndexOffset    = ReadInt64At(footerStart + 24);
        uint footerMagic     = (uint)ReadInt32At(footerStart + 40);

        uint   magic    = (uint)ReadInt32At(0);
        ushort version  = (ushort)ReadInt16At(4);
        uint   nodeId   = (uint)ReadInt32At(6);
        ulong  segId    = (ulong)ReadInt64At(10);
        long   minTs    = ReadInt64At(18);
        long   maxTs    = ReadInt64At(26);
        uint   evCount  = (uint)ReadInt32At(34);
        byte   minLevel = ReadByteAt(38);

        if (magic != MagicHeader)
            throw new InvalidDataException($"Segment header magic mismatch in {filePath}");
        // The FUTURE is not damage (#119 review F2): a version above the newest this build reads is a
        // rollback's file, which a build that knows the format reads whole. Its own exception, so the
        // catalog scan keeps it under its name where it sets torn bytes aside as .seg.corrupt — and
        // before the footer's magic or any offset is trusted, since a newer layout may change the
        // footer: what a future format has to keep for this to know it is the header's magic and a
        // higher version, the contract the metric and span readers already hold to.
        if (version > MaxSupportedVersion)
            throw new NewerSegmentFormatException(filePath, version);
        if (version < MinSupportedVersion)
            throw new InvalidDataException($"Unsupported segment version {version} in {filePath}; expected {MinSupportedVersion}-{MaxSupportedVersion}. Delete the data directory and restart.");
        if (footerMagic != MagicFooter)
            throw new InvalidDataException($"Segment footer magic mismatch in {filePath}");
        _paged = version >= 8;
        PackedHard = (ReadByteAt(39) & SegmentWriter.FlagHighCompression) != 0;

        // The index lies between the header and the footer, and its count is read AT it.
        RequireOffsetWithin(_blockIndexOffset, HeaderSize, footerStart - 4, "Block index", filePath);
        int blockCount = ReadInt32At(_blockIndexOffset);
        // Events live only in blocks, so a segment whose header counts events and whose index lists
        // no block has lost its index page (#119 review F3): it opened "whole", served none of its
        // events, and nothing — no quarantine, no Degraded store — said so. Named as the damage it
        // is; merge recovery's proof that an output committed rests on this open too.
        if (blockCount == 0 && evCount > 0)
            throw new InvalidDataException(
                $"Segment {filePath} counts {evCount} events in its header and lists no block — a lost or torn block index");
        int stride     = version >= 5 ? 20 : 16;
        // A count the file cannot hold is a claim about the BYTES, and is named as one (#119
        // review): unchecked, a torn count failed the allocation below with OutOfMemoryException —
        // a word about the machine, not the file — and the catalog scan, which sets a segment aside
        // only for bytes it refuses, would have kept it as unreachable at every start instead.
        FileBounds.RequireCountFits(blockCount, fileSize - _blockIndexOffset - 4, stride, "Block index", filePath);
        _blocks        = new (long, long)[blockCount];
        _blockOrdinals = version >= 5 ? new uint[blockCount] : null;

        // Pull the whole block index in ONE mapped read and parse it from the span. The
        // per-entry shape cost three MemoryMappedViewAccessor calls per block, so opening a
        // segment was O(segment size) in view reads — the cost that decides whether large
        // segments are cheap to open, and Open is on the query hot path.
        int idxBytes = blockCount * stride;
        byte[] rented = ArrayPool<byte>.Shared.Rent(Math.Max(idxBytes, 1));
        try
        {
            if (idxBytes > 0) _view.ReadArray(_blockIndexOffset + 4, rented, 0, idxBytes);
            var raw = rented.AsSpan(0, idxBytes);
            BlockIndexCrc = Crc32c.Append(0, raw);
            for (int i = 0; i < blockCount; i++)
            {
                var entry   = raw.Slice(i * stride, stride);
                long offset = BinaryPrimitives.ReadInt64LittleEndian(entry);
                // Checked once, here, for every read of the block's frame that follows: the walk
                // below and every block read reads 8 frame bytes AT this offset.
                RequireOffsetWithin(offset, 0, fileSize - 8, "Block", filePath);
                // v6 stores the block's min timestamp in the slot v4/v5 spent on
                // FirstEventId (written, never read). Older files have no zone map.
                long blockMinTs = version >= 6
                    ? BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(8, 8))
                    : UnknownBlockMinTs;
                if (_blockOrdinals is not null)
                    _blockOrdinals[i] = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(16, 4));
                _blocks[i] = (offset, blockMinTs);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }

        _groups = version >= 7
            ? ReadGroupDirectory(slot0, filePath)
            // v4-v6: ONE implicit group spanning the file, taking its section offsets from
            // the footer slots v7 repurposes. Everything above the reader then sees a single
            // uniform shape and no version branch survives past this constructor.
            : [new SegmentIndexGroup(0, blockCount, 0, evCount, minTs, maxTs, slot0, slot1, slot2)];
        GroupsCoverBlocks = CoverBlocks(_groups, blockCount);

        // Honest uncompressed size: every block frame starts with a uint32
        // uncompressedSize (see ReadAllRaw) — sum them instead of reporting the
        // compressed file size. The merge planner's co-fit gate relies on this
        // to spot prop-dense segments that would overflow a tier chunk when
        // re-packed from slot 0. Same quantity SegmentWriter accumulates: event
        // blocks only, index sections excluded — the two sides must agree or a
        // segment's candidacy would flip across a restart. Opt-in (see Open):
        // only catalog-building opens pay the block walk.
        long uncompressedBytes = fileSize;
        if (computeUncompressedBytes)
        {
            uncompressedBytes = 0;
            foreach (var (blockOffset, _) in _blocks)
            {
                int u = ReadInt32At(blockOffset);
                int c = ReadInt32At(blockOffset + 4);
                // The fifth frame-read site, and the one that could not even throw: the
                // unsigned cast turned a torn negative into ~4 GB and handed it to every
                // caller of this overload -- the classification gates among them -- as a
                // healthy number the merge planner then sized batches by.
                ValidateBlockFrame(filePath, blockOffset, u, c);
                uncompressedBytes += (uint)u;
            }
        }

        Info = new SegmentInfo
        {
            Id                = new SegmentId(segId),
            NodeId            = new NodeId(nodeId),
            FilePath          = filePath,
            MinTimestampTicks = minTs,
            MaxTimestampTicks = maxTs,
            EventCount        = evCount,
            MinLevel          = (LogLevel)minLevel,
            CompressedBytes   = fileSize,
            UncompressedBytes = uncompressedBytes,
        };
    }

    /// <summary>
    /// Parses the v7 group directory in ONE mapped read, for the same reason the block index
    /// is read that way: Open is on the query hot path and must not cost view reads
    /// proportional to segment size.
    /// </summary>
    private SegmentIndexGroup[] ReadGroupDirectory(long directoryOffset, string filePath)
    {
        if (directoryOffset <= 0)
            throw new InvalidDataException($"v7 segment {filePath} has no group directory");
        RequireOffsetWithin(directoryOffset, 1, _fileSize - FooterSize - 4, "Group directory", filePath);

        int count = ReadInt32At(directoryOffset);
        if (count <= 0) return [];
        // The same rule as the block index's count: what the file cannot hold is torn bytes.
        FileBounds.RequireCountFits(count, _fileSize - directoryOffset - 4, GroupEntrySize, "Group directory", filePath);

        var groups = new SegmentIndexGroup[count];
        int bytes  = count * GroupEntrySize;
        byte[] rented = ArrayPool<byte>.Shared.Rent(bytes);
        try
        {
            _view.ReadArray(directoryOffset + 4, rented, 0, bytes);
            var raw = rented.AsSpan(0, bytes);
            for (int i = 0; i < count; i++)
            {
                var e = raw.Slice(i * GroupEntrySize, GroupEntrySize);
                groups[i] = new SegmentIndexGroup(
                    FirstBlock:     (int)BinaryPrimitives.ReadUInt32LittleEndian(e),
                    BlockCount:     (int)BinaryPrimitives.ReadUInt32LittleEndian(e.Slice(4, 4)),
                    FirstOrdinal:   BinaryPrimitives.ReadUInt32LittleEndian(e.Slice(8, 4)),
                    EventCount:     BinaryPrimitives.ReadUInt32LittleEndian(e.Slice(12, 4)),
                    MinTs:          BinaryPrimitives.ReadInt64LittleEndian(e.Slice(16, 8)),
                    MaxTs:          BinaryPrimitives.ReadInt64LittleEndian(e.Slice(24, 8)),
                    InvertedOffset: BinaryPrimitives.ReadInt64LittleEndian(e.Slice(32, 8)),
                    TrigramOffset:  BinaryPrimitives.ReadInt64LittleEndian(e.Slice(40, 8)),
                    BloomOffset:    BinaryPrimitives.ReadInt64LittleEndian(e.Slice(48, 8)));
            }
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
        return groups;
    }

    /// <summary>
    /// The segment's index groups, in file order. A prefilter must consult these one at a
    /// time: the whole reason v7 exists is that ONE bloom over a day prunes nothing, so the
    /// filter's selectivity now lives per group and a rejected group costs no section read.
    /// v4-v6 files expose exactly one group, so a caller needs no version branch.
    /// </summary>
    public ReadOnlySpan<SegmentIndexGroup> Groups => _groups;

    /// <summary>
    /// Whether the file's blocks were packed at a merge's level and not at a flush's
    /// (<see cref="SegmentWriter.FlagHighCompression"/>). No read depends on it; a merge asks it
    /// before it takes a page of this file as it is stored.
    /// </summary>
    internal bool PackedHard { get; }

    /// <summary>
    /// True when the group directory accounts for every block exactly once, in order: group 0
    /// starts at block 0, each group starts where the one before it ended, and the last ends at
    /// the last block. Every file this build's writer produces is laid out that way (a group owns
    /// whole blocks and the next begins on the boundary), and so is the one implicit group of a
    /// v4-v6 file.
    ///
    /// <para>It is what <see cref="ReadGroupsAsync"/> rests on: a read that walks the file group
    /// by group returns every row only if the groups are the file. A directory that says
    /// otherwise is not something the writer makes, so nothing is assumed about it — the caller
    /// reads such a file by its blocks, through <see cref="ReadEventsAsync"/>, as before.</para>
    /// </summary>
    public bool GroupsCoverBlocks { get; }

    /// <summary>The rule behind <see cref="GroupsCoverBlocks"/>, apart from any file, so a test can put a directory no writer makes to it.</summary>
    internal static bool CoverBlocks(ReadOnlySpan<SegmentIndexGroup> groups, int blockCount)
    {
        long next = 0;
        for (int g = 0; g < groups.Length; g++)
        {
            // A count read off the file as a uint and held as an int: negative is a torn word.
            if (groups[g].FirstBlock != next || groups[g].BlockCount < 0) return false;
            next += groups[g].BlockCount;
        }
        return next == blockCount;
    }

    public IAsyncEnumerable<LogEvent> ReadEventsAsync(
        uint[]? candidateOffsets,
        DateTimeOffset? from,
        DateTimeOffset? to,
        bool reversed = false,
        CancellationToken ct = default)
        => ReadEventsAsync(candidateOffsets, rowFilter: null, from, to, reversed, ct);

    /// <summary>
    /// <see cref="ReadEventsAsync(uint[], DateTimeOffset?, DateTimeOffset?, bool, CancellationToken)"/>
    /// with a filter's reading of each page put before the building of its rows: a row
    /// <paramref name="rowFilter"/> rules out is not built. The filter is asked about the pages of a
    /// v8 file; the blocks of an older one are read as they always were, so the caller still puts
    /// every row it is handed to the filter itself.
    /// </summary>
    public IAsyncEnumerable<LogEvent> ReadEventsAsync(
        uint[]? candidateOffsets,
        PageRowFilter? rowFilter,
        DateTimeOffset? from,
        DateTimeOffset? to,
        bool reversed = false,
        CancellationToken ct = default)
        => ReadEventsAsync(candidateOffsets, rowFilter, sink: null, from, to, reversed, ct);

    /// <summary>
    /// <see cref="ReadEventsAsync(uint[], PageRowFilter, DateTimeOffset?, DateTimeOffset?, bool, CancellationToken)"/>
    /// for a reader that wants something of the matching rows and not the rows: the rows of a
    /// page that <paramref name="rowFilter"/> vouches for (<see cref="PageRowFilter.Judge"/>) are
    /// offered to <paramref name="sink"/> a page at a time, and those it takes are not built and
    /// do not come out of this enumeration. Every other row does, as it always did — a row the
    /// filter could not vouch for, a row the sink left, and every row of a file older than v8 —
    /// so the caller still puts each row it is handed to the filter itself. The read stops once
    /// the sink is <see cref="PageRowSink.Full"/>. A sink without a filter to vouch is never asked.
    /// </summary>
    public async IAsyncEnumerable<LogEvent> ReadEventsAsync(
        uint[]? candidateOffsets,
        PageRowFilter? rowFilter,
        PageRowSink? sink,
        DateTimeOffset? from,
        DateTimeOffset? to,
        bool reversed = false,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        if (rowFilter is null) sink = null;
        long fromTicks = from?.UtcTicks ?? long.MinValue;
        long toTicks   = to?.UtcTicks   ?? long.MaxValue;

        ReadOnlyMemory<uint>? cands = candidateOffsets is { Length: > 0 } ? InWalkOrder(candidateOffsets) : null;

        // One vocabulary table for the whole read — blocks of one segment share their
        // templates and service names, so the table is what makes string allocation
        // proportional to DISTINCT values instead of to rows. See BlockStringDedup.
        var dedup = new BlockStringDedup();
        // A page reader is not shared between reads as this segment reader is: one for this
        // enumeration, handed back when it ends or is abandoned.
        var session = _paged ? PageSession.Rent() : null;
        try
        {
            int blockCount = _blocks.Length;
            for (int bi = 0; bi < blockCount; bi++)
            {
                int idx = reversed ? blockCount - 1 - bi : bi;
                ct.ThrowIfCancellationRequested();
                if (sink is { Full: true }) yield break;

                if (BlockEvents(idx, cands, fromTicks, toTicks, reversed, dedup, session, rowFilter, sink) is not { } events) continue;
                foreach (var evt in events)
                {
                    long ts = evt.Timestamp.UtcTicks;
                    if (ts < fromTicks || ts > toTicks) continue;
                    yield return evt;
                }
                if (sink is not null && sink.Pause())
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            }
        }
        finally
        {
            if (session is not null) PageSession.Return(session);
        }
        await Task.CompletedTask;
    }

    /// <summary>
    /// Reads the segment ONE INDEX GROUP AT A TIME, asking <paramref name="plan"/> about each
    /// group when the read gets to it and not before: skip it, read all of it, or read the rows
    /// it names. Groups come in file order, or in reverse when <paramref name="reversed"/>, and
    /// the events in the same global (timestamp, id) order <see cref="ReadEventsAsync"/> gives —
    /// a group is a run of consecutive blocks, so walking groups is walking blocks.
    ///
    /// <para><b>Why the plan is asked late.</b> The caller's answer for a group can cost as much
    /// as a posting list per row of it, and a reader that stops early — a page of fifty rows off
    /// the newest end of the file — never reaches most groups. Asked up front, the answer for
    /// every one of them is built to be thrown away; asked here, a group the read does not reach
    /// costs its plan nothing. The same holds between files: nothing is asked of a segment whose
    /// read never starts.</para>
    ///
    /// <para><b>Why per group and not one list for the file.</b> The index is per group, so its
    /// answers are: "none of this group", "all of it", "these rows". One candidate list for the
    /// whole file can carry only the third, so the other two had to be spelled in it — a whole
    /// group as every ordinal it holds, four bytes a row to say "all" — and one group the index
    /// knew nothing about sent the entire file to a full scan, its narrowed groups included.</para>
    ///
    /// <para>Requires <see cref="GroupsCoverBlocks"/>, without which walking the groups is not
    /// walking the file. Each group's candidates are ordinals of THAT group, ascending (checked,
    /// and sorted into a copy when they are not — see <see cref="InWalkOrder"/>); a v4 file,
    /// which has no ordinals to resolve them by, reads a named group whole, and the caller's own
    /// per-row checks decide, as they always do.</para>
    /// </summary>
    public IAsyncEnumerable<LogEvent> ReadGroupsAsync(
        ISegmentGroupPlan plan,
        DateTimeOffset? from,
        DateTimeOffset? to,
        bool reversed = false,
        CancellationToken ct = default)
        => ReadGroupsAsync(plan, rowFilter: null, from, to, reversed, ct);

    /// <summary>
    /// <see cref="ReadGroupsAsync(ISegmentGroupPlan, DateTimeOffset?, DateTimeOffset?, bool, CancellationToken)"/>
    /// with <paramref name="rowFilter"/> asked about each page that is read, as
    /// <see cref="ReadEventsAsync(uint[], PageRowFilter, DateTimeOffset?, DateTimeOffset?, bool, CancellationToken)"/>
    /// asks it: of the rows the plan leaves, those the filter rules out are not built.
    /// </summary>
    public IAsyncEnumerable<LogEvent> ReadGroupsAsync(
        ISegmentGroupPlan plan,
        PageRowFilter? rowFilter,
        DateTimeOffset? from,
        DateTimeOffset? to,
        bool reversed = false,
        CancellationToken ct = default)
        => ReadGroupsAsync(plan, rowFilter, sink: null, from, to, reversed, ct);

    /// <summary>
    /// <see cref="ReadGroupsAsync(ISegmentGroupPlan, PageRowFilter, DateTimeOffset?, DateTimeOffset?, bool, CancellationToken)"/>
    /// with the rows <paramref name="rowFilter"/> vouches for offered to <paramref name="sink"/>,
    /// as <see cref="ReadEventsAsync(uint[], PageRowFilter, PageRowSink, DateTimeOffset?, DateTimeOffset?, bool, CancellationToken)"/>
    /// offers them: of the rows the plan leaves, those the sink takes are not built.
    /// </summary>
    public async IAsyncEnumerable<LogEvent> ReadGroupsAsync(
        ISegmentGroupPlan plan,
        PageRowFilter? rowFilter,
        PageRowSink? sink,
        DateTimeOffset? from,
        DateTimeOffset? to,
        bool reversed = false,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (rowFilter is null) sink = null;
        if (!GroupsCoverBlocks)
            throw new InvalidOperationException(
                $"The index groups of {Info.FilePath} do not cover its blocks; read it with ReadEventsAsync.");

        long fromTicks = from?.UtcTicks ?? long.MinValue;
        long toTicks   = to?.UtcTicks   ?? long.MaxValue;

        // One table for the whole read, as in ReadEventsAsync: the groups of a file share a vocabulary.
        var dedup   = new BlockStringDedup();
        var session = _paged ? PageSession.Rent() : null;
        try
        {
            int groupCount = _groups.Length;
            for (int gi = 0; gi < groupCount; gi++)
            {
                int g = reversed ? groupCount - 1 - gi : gi;
                ct.ThrowIfCancellationRequested();
                if (sink is { Full: true }) yield break;

                var read = plan.Read(g);
                if (read.IsSkip) continue;

                ReadOnlyMemory<uint>? cands = null;
                if (read.IsNamed)
                {
                    // A group whose rows are named and that names none has nothing to read. Unlike the
                    // file-wide overload, where an empty list is read as "no list".
                    if (read.Candidates.IsEmpty) continue;
                    cands = InWalkOrder(read.Candidates);
                }

                int firstBlock = _groups[g].FirstBlock, blocks = _groups[g].BlockCount;
                for (int bi = 0; bi < blocks; bi++)
                {
                    int idx = reversed ? firstBlock + blocks - 1 - bi : firstBlock + bi;
                    ct.ThrowIfCancellationRequested();
                    if (sink is { Full: true }) yield break;
                    // A page the plan leaves out is not opened: not read off the file, not counted.
                    if (read.IsPaged && !read.Opens(idx - firstBlock)) { Interlocked.Increment(ref PagesLeftOut); continue; }

                    if (BlockEvents(idx, cands, fromTicks, toTicks, reversed, dedup, session, rowFilter, sink) is not { } events) continue;
                    foreach (var evt in events)
                    {
                        long ts = evt.Timestamp.UtcTicks;
                        if (ts < fromTicks || ts > toTicks) continue;
                        yield return evt;
                    }
                    if (sink is not null && sink.Pause())
                        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                }
            }
        }
        finally
        {
            if (session is not null) PageSession.Return(session);
        }
        await Task.CompletedTask;
    }

    /// <summary>
    /// The candidate list as the block walk needs it, or null when this file cannot use one.
    ///
    /// <para>v5 + index candidates: posting-list offsets are file ordinals, so we can skip
    /// whole blocks with no candidate and, inside a touched block, materialise ONLY the
    /// candidate rows — the dominant query-path saving (no Dictionary/string per
    /// rejected event). Candidates may arrive unsorted (trigram set → array).</para>
    ///
    /// <para>ASCENDING CANDIDATES ARE REQUIRED, not merely tidy. Everything downstream — the
    /// LowerBound block window and the single-cursor walk in DecodeColumnarBlock —
    /// assumes them, so one out-of-order pair makes the cursor step past a candidate and
    /// drop a row the caller's index proved matches. The caller still makes no ordering
    /// promise, so the check stays; what is gone is paying a clone and an O(n log n) sort
    /// to learn what a single pass can prove. QueryExecutor's narrowing now merges sorted
    /// posting lists rather than draining a HashSet, so the ordered case is the norm and
    /// costs one scan; anything else is copied and sorted exactly as before, because the
    /// list belongs to the caller and must not be mutated.</para>
    ///
    /// <para>READ-ONLY MEMORY from here to the row walk, and that is the point of the type: a
    /// list handed to <see cref="ReadGroupsAsync"/> may be the very array an index cache keeps
    /// for every later query of the same filter — handed over uncopied, so that a page does not
    /// pay four bytes for each row its group lists. Nothing below can write to it.</para>
    /// </summary>
    private ReadOnlyMemory<uint>? InWalkOrder(ReadOnlyMemory<uint> candidateOffsets)
    {
        if (_blockOrdinals is null) return null;
        if (IsNonDescending(candidateOffsets.Span)) return candidateOffsets;

        uint[] sorted = candidateOffsets.ToArray();
        Array.Sort(sorted);
        return sorted;
    }

    /// <summary>
    /// The events of block <paramref name="idx"/> a read wants — all of them, or the candidate
    /// rows when <paramref name="cands"/> names any — or null when the zone map or the
    /// candidates say the block holds none. The one place both reads decide that.
    /// </summary>
    private IEnumerable<LogEvent>? BlockEvents(
        int idx, ReadOnlyMemory<uint>? cands, long fromTicks, long toTicks, bool reversed, BlockStringDedup dedup,
        PageSession? session, PageRowFilter? rowFilter, PageRowSink? sink = null)
    {
        if (SkipByWindow(idx, fromTicks, toTicks)) return null;
        if (cands is not { } named)
            return ReadBlock(_blocks[idx].FileOffset, reversed, dedup, session, null, 0, fromTicks, toTicks, rowFilter, sink);

        uint first    = _blockOrdinals![idx];
        uint next     = idx + 1 < _blocks.Length ? _blockOrdinals[idx + 1] : Info.EventCount;
        var  all      = named.Span;
        int candStart = LowerBound(all, first);
        int candEnd   = LowerBound(all, next);
        if (candStart == candEnd) return null;   // no candidate rows in this block

        // The block's own candidates, and none of the rest of the list.
        return ReadBlock(_blocks[idx].FileOffset, reversed, dedup, session, named.Slice(candStart, candEnd - candStart), first,
                         fromTicks, toTicks, rowFilter, sink);
    }

    /// <summary>
    /// True when block <paramref name="idx"/> provably holds nothing in [from, to], using
    /// the v6 zone map alone — no decompression.
    ///
    /// <para>Blocks are ordered by (ts, id), so block i's events all fall in
    /// [MinTs(i), MinTs(i+1)]. Two provable cases:</para>
    /// <list type="bullet">
    ///   <item>MinTs(i) &gt; to — every event in the block is past the window.</item>
    ///   <item>MinTs(i+1) &lt; from — every event in the block is before it. Strict &lt;,
    ///         because an event sitting exactly on `from` belongs to the window and may
    ///         live in block i.</item>
    /// </list>
    ///
    /// <para>This is an optimisation only: the per-event window check in the caller stays,
    /// so a wrong skip would be a bug rather than merely slower results — hence the
    /// conservative bounds and the pre-v6 opt-out.</para>
    /// </summary>
    private bool SkipByWindow(int idx, long fromTicks, long toTicks)
    {
        long minTs = _blocks[idx].MinTs;
        if (minTs == UnknownBlockMinTs) return false;          // pre-v6: no zone map
        if (minTs > toTicks) return true;
        if (idx + 1 < _blocks.Length)
        {
            long nextMinTs = _blocks[idx + 1].MinTs;
            if (nextMinTs != UnknownBlockMinTs && nextMinTs < fromTicks) return true;
        }
        return false;
    }

    /// <summary>
    /// True when <paramref name="a"/> is already in the order the candidate walk needs.
    /// Non-DESCENDING, not strictly ascending: a repeated ordinal is harmless — the walk's
    /// cursor steps past both copies on the next row — and rejecting it would cost a sort for
    /// nothing.
    /// </summary>
    private static bool IsNonDescending(ReadOnlySpan<uint> a)
    {
        for (int i = 1; i < a.Length; i++)
            if (a[i] < a[i - 1]) return false;
        return true;
    }

    /// <summary>First index in ascending <paramref name="a"/> whose value is ≥ <paramref name="key"/>.</summary>
    private static int LowerBound(ReadOnlySpan<uint> a, uint key)
    {
        int lo = 0, hi = a.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (a[mid] < key) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    // ── Header-only aggregation ─────────────────────────────────────────────────

    /// <summary>
    /// Counts events into <paramref name="agg"/> by decoding only the timestamp (@t), level (@l)
    /// and service (@service) columns of each block. The message-template, exception and
    /// properties columns are skipped entirely — no UTF-8 template decode, no MessagePack
    /// deserialisation, no <see cref="LogEvent"/> allocation. The block still has to be
    /// LZ4-decompressed (all columns share one compressed frame in the v4 format), but that is a
    /// fraction of the cost of full materialisation.
    /// </summary>
    public void AggregateHeaders(LogVolumeAggregator agg, long fromTicks, long toTicks)
    {
        // Whole-segment fast reject on the file header's min/max timestamps.
        if (Info.MaxTimestampTicks < fromTicks || Info.MinTimestampTicks > toTicks) return;

        // The same zone map the event scan prunes with: a narrow histogram window over a
        // wide segment used to decompress every block only for the per-event window check
        // to reject them all. Pre-v6 blocks report no MinTs and are never skipped.
        var sink = new AggregatorSink(agg);
        ScanHeaders(ref sink, fromTicks, toTicks, prune: true);
    }

    /// <summary>
    /// Every block's headers into <paramref name="sink"/>; with <paramref name="prune"/>, only the
    /// blocks the zone map does not rule out of the window.
    /// </summary>
    private void ScanHeaders<TSink>(ref TSink sink, long fromTicks, long toTicks, bool prune)
        where TSink : struct, IHeaderSink
    {
        var session = _paged ? PageSession.Rent() : null;
        try
        {
            for (int i = 0; i < _blocks.Length; i++)
            {
                if (prune && SkipByWindow(i, fromTicks, toTicks)) continue;
                AggregateBlockHeaders(_blocks[i].FileOffset, session, ref sink, fromTicks, toTicks);
            }
        }
        finally
        {
            if (session is not null) PageSession.Return(session);
        }
    }

    /// <summary>
    /// Reads EVERY event header of the segment (no window, no zone map) into
    /// <paramref name="counts"/>, and the ones inside [<paramref name="fromTicks"/>,
    /// <paramref name="toTicks"/>] into <paramref name="agg"/> as well. For a segment written before
    /// the counts section existed that lies wholly inside a counting window: the decode
    /// <see cref="AggregateHeaders"/> would do anyway, with the segment's summary as a by-product,
    /// so the next window costs it nothing.
    /// </summary>
    internal void AggregateAndSummariseHeaders(LogVolumeAggregator agg, SegmentCountsBuilder counts,
                                               long fromTicks, long toTicks)
    {
        var sink = new AggregateAndSummariseSink(agg, counts, fromTicks, toTicks);
        ScanHeaders(ref sink, long.MinValue, long.MaxValue, prune: false);
    }

    /// <summary>
    /// Reads EVERY event header of the segment into <paramref name="counts"/> and nothing else: the
    /// counts backfill's road for a segment written before summaries existed.
    /// </summary>
    internal void SummariseHeaders(SegmentCountsBuilder counts)
    {
        var sink = new SummariseSink(counts);
        ScanHeaders(ref sink, long.MinValue, long.MaxValue, prune: false);
    }

    private readonly struct SummariseSink(SegmentCountsBuilder counts) : IHeaderSink
    {
        public void Add(long timestampTicks, LogLevel level, ReadOnlySpan<byte> serviceUtf8) =>
            counts.Add(timestampTicks, (byte)level, serviceUtf8);
    }

    /// <summary>
    /// Where a header scan delivers each event. The scan is generic over it so the JIT
    /// specialises it per sink and the per-event call stays a direct, inlinable one.
    /// </summary>
    private interface IHeaderSink
    {
        void Add(long timestampTicks, LogLevel level, ReadOnlySpan<byte> serviceUtf8);
    }

    private readonly struct AggregatorSink(LogVolumeAggregator agg) : IHeaderSink
    {
        public void Add(long timestampTicks, LogLevel level, ReadOnlySpan<byte> serviceUtf8) =>
            agg.AddByServiceUtf8(timestampTicks, level, serviceUtf8);
    }

    private readonly struct AggregateAndSummariseSink(
        LogVolumeAggregator agg, SegmentCountsBuilder counts, long fromTicks, long toTicks) : IHeaderSink
    {
        public void Add(long timestampTicks, LogLevel level, ReadOnlySpan<byte> serviceUtf8)
        {
            counts.Add(timestampTicks, (byte)level, serviceUtf8);
            if (timestampTicks >= fromTicks && timestampTicks <= toTicks)
                agg.AddByServiceUtf8(timestampTicks, level, serviceUtf8);
        }
    }

    private void AggregateBlockHeaders<TSink>(
        long blockOffset, PageSession? session, ref TSink sink, long fromTicks, long toTicks)
        where TSink : struct, IHeaderSink
    {
        int uncompressedSize = ReadInt32At(blockOffset);
        int compressedSize   = ReadInt32At(blockOffset + 4);
        ValidateBlockFrame(Info.FilePath, blockOffset, uncompressedSize, compressedSize);
        if (_paged)
        {
            AggregatePageHeaders(blockOffset, compressedSize, session!, ref sink, fromTicks, toTicks);
            return;
        }

        byte[]? rentedComp   = null;
        byte[]? rentedUncomp = null;
        try
        {
            rentedComp   = ArrayPool<byte>.Shared.Rent(compressedSize);
            rentedUncomp = ArrayPool<byte>.Shared.Rent(uncompressedSize);

            _view.ReadArray(blockOffset + 8, rentedComp, 0, compressedSize);

            int decoded = LZ4Codec.Decode(rentedComp, 0, compressedSize, rentedUncomp, 0, uncompressedSize);
            if (decoded != uncompressedSize) return;

            ScanBlockHeaders(rentedUncomp.AsSpan(0, decoded), ref sink, fromTicks, toTicks);
        }
        finally
        {
            if (rentedComp   is not null) ArrayPool<byte>.Shared.Return(rentedComp);
            if (rentedUncomp is not null) ArrayPool<byte>.Shared.Return(rentedUncomp);
        }
    }

    /// <summary>Parses a decompressed columnar block, extracting only @t / @l / @service.</summary>
    private static void ScanBlockHeaders<TSink>(ReadOnlySpan<byte> span, ref TSink sink, long fromTicks, long toTicks)
        where TSink : struct, IHeaderSink
    {
        int   pos        = 0;
        int   eventCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos, 4)); pos += 4;
        long  blockMinTs = BinaryPrimitives.ReadInt64LittleEndian (span.Slice(pos, 8));      pos += 8;
        pos += 8; // skip blockMinId — @i is not needed for counting
        byte  colCount   = span[pos]; pos += 1;

        ReadOnlySpan<byte> colT = default, colL = default, colSvc = default;
        for (int c = 0; c < colCount; c++)
        {
            byte id      = span[pos]; pos += 1;
            int  byteLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos, 4)); pos += 4;
            var  data    = span.Slice(pos, byteLen); pos += byteLen;
            switch (id)
            {
                case 1: colT   = data; break;   // @t  int64 deltas
                case 2: colL   = data; break;   // @l  byte levels
                case 9: colSvc = data; break;   // @service string column
                default: break;                 // @i/@mt/@x/props/@tr/@sp: skipped, never decoded
            }
        }

        // @service is a string column: (eventCount+1) uint32 offsets, then the UTF-8 payload.
        int  offsetsBytes = (eventCount + 1) * 4;
        bool hasSvc       = colSvc.Length >= offsetsBytes;
        var  svcOffsets   = hasSvc ? colSvc.Slice(0, offsetsBytes) : default;
        var  svcPayload   = hasSvc ? colSvc.Slice(offsetsBytes)    : default;

        for (int i = 0; i < eventCount; i++)
        {
            long ts = blockMinTs + BinaryPrimitives.ReadInt64LittleEndian(colT.Slice(i * 8, 8));
            if (ts < fromTicks || ts > toTicks) continue;

            var level = (LogLevel)colL[i];

            ReadOnlySpan<byte> svc = default;
            if (hasSvc)
            {
                uint s = BinaryPrimitives.ReadUInt32LittleEndian(svcOffsets.Slice(i * 4, 4));
                uint e = BinaryPrimitives.ReadUInt32LittleEndian(svcOffsets.Slice((i + 1) * 4, 4));
                if (e > s) svc = svcPayload.Slice((int)s, (int)(e - s));
            }

            sink.Add(ts, level, svc);
        }
    }

    // ── Block reading ─────────────────────────────────────────────────────────

    /// <summary>
    /// Collapses repeated template / service strings inside ONE read. A block holds a couple
    /// of thousand rows drawn from a vocabulary of a few dozen templates, and the decoder used
    /// to run <c>Encoding.UTF8.GetString</c> per row per column — two strings per candidate,
    /// nearly all of them equal to one already on the heap and most of them belonging to rows
    /// the filter then rejected.
    ///
    /// <para>Probed BY UTF-8 through <see cref="Utf8StringComparer"/>, straight off the block
    /// buffer, so a repeat costs a hash of bytes that are already there and builds nothing.
    /// The merge's <c>SegmentEventCursor._stringDedup</c> is the same table for the same
    /// reason and carries the measurement, including why the insert goes through the string
    /// key rather than the alternate lookup.</para>
    ///
    /// <para>Scoped to one <see cref="ReadEventsAsync"/> enumeration, not to the reader: a
    /// reader is now shared between a query's prefilter and its scan, and a table shared by
    /// two concurrent enumerations would need a lock on the hottest loop in the decoder to buy
    /// a dedup window nothing uses — segments are scanned by one iterator each.</para>
    /// </summary>
    private sealed class BlockStringDedup
    {
        /// <summary>The same ceiling as the merge's <c>SegmentEventCursor.MaxDedupEntries</c>,
        /// for the same reason: past it the values are not a vocabulary any more (a template
        /// built by interpolation is distinct per event), and dedup is a pure allocation
        /// optimisation, so the table simply empties and refills with what it is seeing
        /// now.</summary>
        private const int MaxEntries = 65_536;

        private readonly Dictionary<string, string> _byString = new(Utf8StringComparer.Instance);
        private readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<byte>> _byUtf8;

        public BlockStringDedup() => _byUtf8 = _byString.GetAlternateLookup<ReadOnlySpan<byte>>();

        public string? Get(ReadOnlySpan<byte> utf8)
        {
            if (utf8.IsEmpty) return null;
            if (_byUtf8.TryGetValue(utf8, out var pooled)) return pooled;
            if (_byString.Count >= MaxEntries) _byString.Clear();

            string created = Encoding.UTF8.GetString(utf8);
            _byString[created] = created;
            return created;
        }
    }

    private IEnumerable<LogEvent> ReadBlock(
        long blockOffset, bool reversed, BlockStringDedup? dedup, PageSession? session,
        ReadOnlyMemory<uint>? cands = null, uint firstOrdinal = 0,
        long fromTicks = long.MinValue, long toTicks = long.MaxValue, PageRowFilter? rowFilter = null,
        PageRowSink? sink = null)
    {
        if (_paged)
        {
            // A page's rows are built ONE AT A TIME, as the walk asks for them, and only those
            // inside the window. A page holds some thousand rows where the block before v8 held
            // a hundred or two, so building all of them for a caller that wants the newest fifty
            // would cost a page of events for every page of results; and the timestamp column
            // says which rows a window wants before any other column is unpacked.
            //
            // A filter that can read the page's columns goes first of all: the rows it rules out
            // are skipped like the rows outside the window, at the cost of the columns it asked
            // for and of nothing else.
            //
            // And where the read has a sink, the rows the filter vouches for go to it off the
            // same columns, and of those only the ones it leaves are built.
            int rows  = OpenPage(blockOffset, session!);
            int built = 0;
            Interlocked.Increment(ref PagesOpened);
            try
            {
                ulong[]? left = rowFilter is null
                    ? null
                    : NarrowPage(blockOffset, session!, rowFilter, sink, rows, cands, firstOrdinal, fromTicks, toTicks);
                if (sink is { Full: true }) yield break;
                int count = cands is { } listed ? listed.Length : rows;
                int last  = -1;
                for (int k = 0; k < count; k++)
                {
                    int row = reversed ? count - 1 - k : k;
                    if (cands is { } named)
                    {
                        // The candidates are the block's own, so each is a row of it; one named
                        // twice is read once.
                        uint ordinal = named.Span[row] - firstOrdinal;
                        if (ordinal >= (uint)rows || (int)ordinal == last) continue;
                        row = last = (int)ordinal;
                    }
                    if (left is not null && (left[row >> 6] & (1UL << (row & 63))) == 0) continue;

                    if (PageRow(blockOffset, session!, row, dedup, fromTicks, toTicks) is not { } ev) continue;
                    built++;
                    yield return ev;
                }
            }
            finally
            {
                Interlocked.Add(ref RowsMaterialised, built);
                session!.Page.Close();
            }
            yield break;
        }

        // The decode lives in its own method because it reads the compressed bytes straight
        // out of the mapping, and C# forbids unsafe code inside an iterator (CS1629).
        var events = DecodeBlockAt(blockOffset, dedup, cands, firstOrdinal);
        if (events is null) yield break;

        if (reversed) events.Reverse();
        foreach (var ev in events) yield return ev;
    }

    /// <summary>
    /// Decompresses one block and decodes it. Null when the block does not decompress to its
    /// declared size — the caller's "stop reading this block" answer, unchanged.
    ///
    /// <para>LZ4 reads the compressed bytes WHERE THEY LIE, through the mapped pointer. They
    /// used to be copied into a second pooled buffer by
    /// <c>MemoryMappedViewAccessor.ReadArray</c> first, which is a memcpy of the whole
    /// compressed block — per block, per segment, per query — to hand the decoder bytes it
    /// could already see. The rent for that buffer goes with it.</para>
    ///
    /// <para>The pointer is held only across the decode. That is a smaller window than the
    /// enclosing iterator would have given it: an iterator's consumer decides when the next
    /// block is read, so acquiring there would keep the view pinned across the caller's
    /// filtering and delivery.</para>
    /// </summary>
    private unsafe List<LogEvent>? DecodeBlockAt(
        long blockOffset, BlockStringDedup? dedup, ReadOnlyMemory<uint>? cands, uint firstOrdinal)
    {
        int uncompressedSize = ReadInt32At(blockOffset);
        int compressedSize   = ReadInt32At(blockOffset + 4);
        ValidateBlockFrame(Info.FilePath, blockOffset, uncompressedSize, compressedSize);
        Interlocked.Increment(ref BlocksDecoded);

        byte[] rentedUncomp = ArrayPool<byte>.Shared.Rent(uncompressedSize);
        try
        {
            byte* basePtr = null;
            var handle = _view.SafeMemoryMappedViewHandle;
            handle.AcquirePointer(ref basePtr);
            try
            {
                var src = new ReadOnlySpan<byte>(
                    basePtr + _view.PointerOffset + blockOffset + 8, compressedSize);

                int decoded = LZ4Codec.Decode(src, rentedUncomp.AsSpan(0, uncompressedSize));
                if (decoded != uncompressedSize) return null;

                var events = cands is { } named
                    ? DecodeColumnarBlock(rentedUncomp.AsSpan(0, decoded), dedup, named: true, named.Span, firstOrdinal)
                    : DecodeColumnarBlock(rentedUncomp.AsSpan(0, decoded), dedup);
                Interlocked.Add(ref RowsMaterialised, events.Count);
                return events;
            }
            finally { if (basePtr is not null) handle.ReleasePointer(); }
        }
        finally { ArrayPool<byte>.Shared.Return(rentedUncomp); }
    }

    /// <summary>
    /// Decodes a columnar block into <see cref="LogEvent"/>s. When <paramref name="named"/>,
    /// only rows whose file ordinal (<paramref name="firstOrdinal"/> + row) is in
    /// <paramref name="cands"/> — the block's own candidates, ascending — are materialised:
    /// rejected rows cost a couple of integer comparisons, no Dictionary / string /
    /// ExceptionInfo allocation.
    /// </summary>
    private static List<LogEvent> DecodeColumnarBlock(
        ReadOnlySpan<byte> span, BlockStringDedup? dedup = null,
        bool named = false, ReadOnlySpan<uint> cands = default, uint firstOrdinal = 0)
    {
        int    pos        = 0;
        int    eventCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos, 4));   pos += 4;
        long   blockMinTs = BinaryPrimitives.ReadInt64LittleEndian (span.Slice(pos, 8));        pos += 8;
        ulong  blockMinId = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(pos, 8));        pos += 8;
        byte   colCount   = span[pos]; pos += 1;

        ReadOnlySpan<byte> colT  = default, colL = default, colI = default;
        ReadOnlySpan<byte> colMt = default, colEx = default, colPr = default;
        ReadOnlySpan<byte> colTr = default, colSp = default, colSvc = default;

        for (int c = 0; c < colCount; c++)
        {
            byte id      = span[pos]; pos += 1;
            int  byteLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos, 4)); pos += 4;
            var  data    = span.Slice(pos, byteLen); pos += byteLen;
            switch (id)
            {
                case 1: colT   = data; break;
                case 2: colL   = data; break;
                case 3: colI   = data; break;
                case 4: colMt  = data; break;
                case 5: colEx  = data; break;
                case 6: colPr  = data; break;
                case 7: colTr  = data; break;
                case 8: colSp  = data; break;
                case 9: colSvc = data; break;
                default: break; // unknown columns ignored for forward compat
            }
        }

        // For string columns: first (n+1)*4 bytes are offsets, rest is payload
        int offsetsBytes = (eventCount + 1) * 4;
        var mtOffsets    = colMt.Slice(0, offsetsBytes);
        var mtPayload    = colMt.Slice(offsetsBytes);
        var exOffsets    = colEx.Slice(0, offsetsBytes);
        var exPayload    = colEx.Slice(offsetsBytes);
        var prOffsets    = colPr.Slice(0, offsetsBytes);
        var prPayload    = colPr.Slice(offsetsBytes);
        var svcOffsets   = colSvc.Length >= offsetsBytes ? colSvc.Slice(0, offsetsBytes) : default;
        var svcPayload   = colSvc.Length >= offsetsBytes ? colSvc.Slice(offsetsBytes) : default;

        var list = new List<LogEvent>(named ? cands.Length : eventCount);
        int cp = 0;           // two-pointer walk: rows ascend, cands sorted ascending
        for (int i = 0; i < eventCount; i++)
        {
            if (named)
            {
                uint ord = firstOrdinal + (uint)i;
                while (cp < cands.Length && cands[cp] < ord) cp++;
                if (cp >= cands.Length) break;        // no candidates left in this block
                if (cands[cp] != ord) continue;       // this row is not a candidate
            }

            long  tDelta = BinaryPrimitives.ReadInt64LittleEndian (colT.Slice(i * 8, 8));
            byte  lvl    = colL[i];
            ulong iDelta = BinaryPrimitives.ReadUInt64LittleEndian(colI.Slice(i * 8, 8));

            ulong trHi = colTr.Length >= (i + 1) * 16
                ? BinaryPrimitives.ReadUInt64LittleEndian(colTr.Slice(i * 16, 8))
                : 0;
            ulong trLo = colTr.Length >= (i + 1) * 16
                ? BinaryPrimitives.ReadUInt64LittleEndian(colTr.Slice(i * 16 + 8, 8))
                : 0;
            ulong spId = colSp.Length >= (i + 1) * 8
                ? BinaryPrimitives.ReadUInt64LittleEndian(colSp.Slice(i * 8, 8))
                : 0;

            string? svcName = null;
            if (svcOffsets.Length > 0)
            {
                uint sStart = BinaryPrimitives.ReadUInt32LittleEndian(svcOffsets.Slice(i * 4, 4));
                uint sEnd   = BinaryPrimitives.ReadUInt32LittleEndian(svcOffsets.Slice((i + 1) * 4, 4));
                if (sEnd > sStart)
                {
                    var svcUtf8 = svcPayload.Slice((int)sStart, (int)(sEnd - sStart));
                    svcName = dedup is null ? Encoding.UTF8.GetString(svcUtf8) : dedup.Get(svcUtf8);
                }
            }

            uint mtStart = BinaryPrimitives.ReadUInt32LittleEndian(mtOffsets.Slice(i * 4, 4));
            uint mtEnd   = BinaryPrimitives.ReadUInt32LittleEndian(mtOffsets.Slice((i + 1) * 4, 4));
            string mt    = string.Empty;
            if (mtEnd > mtStart)
            {
                var mtUtf8 = mtPayload.Slice((int)mtStart, (int)(mtEnd - mtStart));
                mt = (dedup is null ? Encoding.UTF8.GetString(mtUtf8) : dedup.Get(mtUtf8)) ?? string.Empty;
            }

            uint exStart = BinaryPrimitives.ReadUInt32LittleEndian(exOffsets.Slice(i * 4, 4));
            uint exEnd   = BinaryPrimitives.ReadUInt32LittleEndian(exOffsets.Slice((i + 1) * 4, 4));
            // Carried as BYTES, like properties, and for the same reason one level up: an
            // Error segment is ~100 % exception-bearing, a stack trace is 1-5 KB, and the
            // candidate set a trigram hint produces is a SUPERSET of the matches — so
            // decoding here built an object tree and a UTF-16 copy of every frame for rows
            // the evaluator was about to reject. LogEvent.Exception decodes on first touch.
            // The copy is required: exPayload points into the pooled block buffer, which is
            // returned as soon as this block is decoded.
            ReadOnlyMemory<byte> rawExc = exEnd > exStart
                ? exPayload.Slice((int)exStart, (int)(exEnd - exStart)).ToArray()
                : default;

            uint prStart = BinaryPrimitives.ReadUInt32LittleEndian(prOffsets.Slice(i * 4, 4));
            uint prEnd   = BinaryPrimitives.ReadUInt32LittleEndian(prOffsets.Slice((i + 1) * 4, 4));
            // Carry the msgpack through instead of decoding it here. Delivery re-serialises
            // it straight to JSON, and a filter still gets a dictionary on demand via
            // LogEvent.Properties — so an unfiltered scroll never builds one. The copy is
            // required: prPayload points into the block buffer, which goes back to the pool
            // as soon as this block is decoded.
            ReadOnlyMemory<byte> rawProps = prEnd > prStart
                ? prPayload.Slice((int)prStart, (int)(prEnd - prStart)).ToArray()
                : default;

            list.Add(new LogEvent
            {
                Id              = new EventId(blockMinId + iDelta),
                Timestamp       = new DateTimeOffset(blockMinTs + tDelta, TimeSpan.Zero),
                Level           = (LogLevel)lvl,
                MessageTemplate = mt,
                RawException    = rawExc,
                RawProperties   = rawProps,
                TraceIdHi       = trHi,
                TraceIdLo       = trLo,
                SpanId          = spId,
                ServiceName     = svcName,
            });
        }

        return list;
    }

    // ── Raw event access (compaction) ─────────────────────────────────────────

    /// <summary>
    /// Decodes every event of the file with its RAW payloads — properties/exception bytes are
    /// not deserialised into dictionaries. <paramref name="stringDedup"/> collapses repeated
    /// template / service strings across blocks and segments.
    ///
    /// <para>WHOLE-FILE: this materialises the segment, one <c>byte[]</c> per properties
    /// payload. Compaction used to be built on it and paid ~3× the batch for it; it streams
    /// through <see cref="ReadBlockInto"/> now. What is left is the byte-parity oracle the merge
    /// tests compare against — do not put it back on a production path.</para>
    /// </summary>
    internal List<RawSegmentEvent> ReadAllRaw(Dictionary<string, string> stringDedup)
    {
        var result = new List<RawSegmentEvent>(checked((int)Info.EventCount));
        if (_paged)
        {
            var session = PageSession.Rent();
            try
            {
                foreach (var (blockOffset, _) in _blocks)
                {
                    int stagedBytes = ReadInt32At(blockOffset);
                    int pageLength  = ReadInt32At(blockOffset + 4);
                    ValidateBlockFrame(Info.FilePath, blockOffset, stagedBytes, pageLength);
                    ReadPageRaw(blockOffset, pageLength, session, result, stringDedup);
                }
            }
            finally
            {
                PageSession.Return(session);
            }
            return result;
        }

        foreach (var (blockOffset, _) in _blocks)
        {
            int uncompressedSize = ReadInt32At(blockOffset);
            int compressedSize   = ReadInt32At(blockOffset + 4);
            ValidateBlockFrame(Info.FilePath, blockOffset, uncompressedSize, compressedSize);

            byte[] rentedComp   = ArrayPool<byte>.Shared.Rent(compressedSize);
            byte[] rentedUncomp = ArrayPool<byte>.Shared.Rent(uncompressedSize);
            try
            {
                _view.ReadArray(blockOffset + 8, rentedComp, 0, compressedSize);
                if (LZ4Codec.Decode(rentedComp, 0, compressedSize, rentedUncomp, 0, uncompressedSize) != uncompressedSize)
                    throw new InvalidDataException($"Corrupt block at {blockOffset} in {Info.FilePath}");
                DecodeColumnarBlockRaw(rentedUncomp.AsSpan(0, uncompressedSize), result, stringDedup);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rentedComp);
                ArrayPool<byte>.Shared.Return(rentedUncomp);
            }
        }
        return result;
    }

    // ── Block streaming (compaction) ──────────────────────────────────────────

    /// <summary>Blocks in the file, in (ts, id) order — the unit a merge reads one at a time.</summary>
    internal int BlockCount => _blocks.Length;

    /// <summary>
    /// The file ordinal of block <paramref name="block"/>'s first row (v5 and later), for a test
    /// that has to know which rows the blocks a read decoded hold.
    /// </summary>
    internal uint FirstOrdinalOfBlock(int block) =>
        _blockOrdinals is { } ordinals ? ordinals[block] : throw new NotSupportedException("A v4 file has no block ordinals.");

    /// <summary>
    /// What block <paramref name="block"/> stands for in the unit a group's budget is counted in:
    /// its rows' staged bytes since v8, the block's own unpacked size before. For a probe that
    /// sets a group's terms against its payload.
    /// </summary>
    internal int StagedBytesOfBlock(int block) => ReadInt32At(_blocks[block].FileOffset);

    /// <summary>
    /// The stored block sizes are STRUCTURE and are validated as such, before either is
    /// handed to the pool. A torn four-byte field is uniform: about half come out negative
    /// and used to surface as ArgumentOutOfRangeException from Rent, the rest as absurd
    /// positives that surfaced as OutOfMemoryException -- both BEFORE the LZ4 length check
    /// that would have said InvalidDataException, so exactly the corruption the merge
    /// classifier's docstring names ("a block whose stored length does not match its
    /// frame") was classified as circumstance by every caller that quarantines on it.
    /// Called at every site that reads a block frame -- five, including the constructor's
    /// uncompressed-bytes sum, which used to cast a torn negative to a ~4 GB unsigned and
    /// return it as SegmentInfo.UncompressedBytes without throwing at all.
    /// </summary>
    private void ValidateBlockFrame(string filePath, long blockOffset, int uncompressedSize, int compressedSize)
    {
        if (_paged)
        {
            ValidatePageFrame(filePath, blockOffset, uncompressedSize, compressedSize);
            return;
        }

        // BOTH fields are bounded. compressedSize by the file that must contain the block;
        // uncompressedSize by LZ4's own maximum expansion -- a block cannot decompress to more
        // than 255x its compressed bytes, so a stored ratio above that is not a large block, it
        // is a torn field. The first version of this validator bounded only compressedSize, and
        // an absurd POSITIVE uncompressedSize sailed through to Rent as an
        // OutOfMemoryException -- classified as circumstance, retried forever.
        if (uncompressedSize <= 0 || compressedSize <= 0
            || blockOffset + 8 + compressedSize > _fileSize
            || uncompressedSize > 255L * compressedSize
            // The ratio stops binding once 255 * compressedSize outgrows int.MaxValue -- a
            // block compressed past ~8.4 MB (one near-chunk-sized incompressible event, which
            // Ingestion:MaxEventPayloadBytes can be configured to admit) lets ANY torn positive
            // int through the ratio test. The writer cannot produce a block above one hot-tier
            // chunk of payload plus framing, so twice the chunk is a ceiling no honest block
            // reaches and no torn word survives.
            || uncompressedSize > 2 * HotTierSegment.ChunkPayloadBytes)
            throw new InvalidDataException(
                $"Block at {blockOffset} in {filePath} stores sizes " +
                $"{uncompressedSize}/{compressedSize} that do not fit the file -- a torn block frame.");
    }

    /// <summary>
    /// Reads one block into <paramref name="buffer"/>, growing it from
    /// <see cref="ArrayPool{T}.Shared"/> when needed, and returns its length there: a v8 page as
    /// it is stored, an older block decompressed.
    ///
    /// <para>This is what lets compaction read a segment as a STREAM: <see cref="ReadAllRaw"/>
    /// materialises every event of the file (plus a <c>byte[]</c> per properties payload) before
    /// the caller sees the first one, so a merge's peak was ~3× its batch and the batch had to be
    /// capped at 32 MB. One block at a time is ~64 KB, whatever the segment's size.</para>
    /// </summary>
    /// <summary>
    /// Test seam for the grow path's rent. The rent-before-return ordering below is a real
    /// safety property (see the comment in the grow), but the frame validator now intercepts
    /// every poisoned size before the pool is consulted, so no FILE can drive the rent to
    /// throw any more -- only genuine allocation failure can, and a test cannot arrange that.
    /// The seam is the honest replacement: a validated, honest frame reaches the grow, and the
    /// seam fails the rent there.
    /// </summary>
    internal Func<int, byte[]> _rentBlockBuffer = static size => ArrayPool<byte>.Shared.Rent(size);

    internal int ReadBlockInto(int index, ref byte[] buffer)
    {
        long blockOffset     = _blocks[index].FileOffset;
        int uncompressedSize = ReadInt32At(blockOffset);
        int compressedSize   = ReadInt32At(blockOffset + 4);
        ValidateBlockFrame(Info.FilePath, blockOffset, uncompressedSize, compressedSize);

        // A page is handed over as it is stored, and its reader unpacks the columns it is asked
        // for; an LZ4 block is handed over decompressed.
        int needed = _paged ? compressedSize : uncompressedSize;
        if (buffer.Length < needed)
        {
            // RENT BEFORE RETURNING. `buffer` is the caller's own field taken by ref —
            // SegmentEventCursor._block — so returning first and renting second leaves a window
            // where the caller still references an array that is already back in the pool. If the
            // rent throws (a large block under memory pressure is the realistic way), the cursor
            // survives long enough to be disposed and returns that same array a second time.
            // A double return does not fault: the pool simply stacks the array twice and hands it
            // to two renters at once, so the failure is one buffer's contents appearing in an
            // unrelated reader's block. Holding both for the length of a copy costs one block.
            byte[] grown = _rentBlockBuffer(needed);
            if (buffer.Length > 0) ArrayPool<byte>.Shared.Return(buffer);
            buffer = grown;
        }

        if (_paged)
        {
            _view.ReadArray(blockOffset + 8, buffer, 0, compressedSize);
            return compressedSize;
        }

        byte[] comp = ArrayPool<byte>.Shared.Rent(compressedSize);
        try
        {
            _view.ReadArray(blockOffset + 8, comp, 0, compressedSize);
            if (LZ4Codec.Decode(comp, 0, compressedSize, buffer, 0, uncompressedSize) != uncompressedSize)
                throw new InvalidDataException($"Corrupt block {index} at {blockOffset} in {Info.FilePath}");
        }
        finally { ArrayPool<byte>.Shared.Return(comp); }

        return uncompressedSize;
    }

    private static void DecodeColumnarBlockRaw(
        ReadOnlySpan<byte> span, List<RawSegmentEvent> result, Dictionary<string, string> dedup)
    {
        int    pos        = 0;
        int    eventCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos, 4));   pos += 4;
        long   blockMinTs = BinaryPrimitives.ReadInt64LittleEndian (span.Slice(pos, 8));        pos += 8;
        ulong  blockMinId = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(pos, 8));        pos += 8;
        byte   colCount   = span[pos]; pos += 1;

        ReadOnlySpan<byte> colT  = default, colL = default, colI = default;
        ReadOnlySpan<byte> colMt = default, colEx = default, colPr = default;
        ReadOnlySpan<byte> colTr = default, colSp = default, colSvc = default;

        for (int c = 0; c < colCount; c++)
        {
            byte id      = span[pos]; pos += 1;
            int  byteLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos, 4)); pos += 4;
            var  data    = span.Slice(pos, byteLen); pos += byteLen;
            switch (id)
            {
                case 1: colT   = data; break;
                case 2: colL   = data; break;
                case 3: colI   = data; break;
                case 4: colMt  = data; break;
                case 5: colEx  = data; break;
                case 6: colPr  = data; break;
                case 7: colTr  = data; break;
                case 8: colSp  = data; break;
                case 9: colSvc = data; break;
                default: break;
            }
        }

        int offsetsBytes = (eventCount + 1) * 4;
        var mtOffsets    = colMt.Slice(0, offsetsBytes);
        var mtPayload    = colMt.Slice(offsetsBytes);
        var exOffsets    = colEx.Slice(0, offsetsBytes);
        var exPayload    = colEx.Slice(offsetsBytes);
        var prOffsets    = colPr.Slice(0, offsetsBytes);
        var prPayload    = colPr.Slice(offsetsBytes);
        var svcOffsets   = colSvc.Length >= offsetsBytes ? colSvc.Slice(0, offsetsBytes) : default;
        var svcPayload   = colSvc.Length >= offsetsBytes ? colSvc.Slice(offsetsBytes) : default;

        for (int i = 0; i < eventCount; i++)
        {
            long  tDelta = BinaryPrimitives.ReadInt64LittleEndian (colT.Slice(i * 8, 8));
            byte  lvl    = colL[i];
            ulong iDelta = BinaryPrimitives.ReadUInt64LittleEndian(colI.Slice(i * 8, 8));

            ulong trHi = colTr.Length >= (i + 1) * 16 ? BinaryPrimitives.ReadUInt64LittleEndian(colTr.Slice(i * 16, 8)) : 0;
            ulong trLo = colTr.Length >= (i + 1) * 16 ? BinaryPrimitives.ReadUInt64LittleEndian(colTr.Slice(i * 16 + 8, 8)) : 0;
            ulong spId = colSp.Length >= (i + 1) * 8  ? BinaryPrimitives.ReadUInt64LittleEndian(colSp.Slice(i * 8, 8)) : 0;

            uint mtStart = BinaryPrimitives.ReadUInt32LittleEndian(mtOffsets.Slice(i * 4, 4));
            uint mtEnd   = BinaryPrimitives.ReadUInt32LittleEndian(mtOffsets.Slice((i + 1) * 4, 4));
            string mt = string.Empty;
            if (mtEnd > mtStart)
            {
                mt = Encoding.UTF8.GetString(mtPayload.Slice((int)mtStart, (int)(mtEnd - mtStart)));
                if (dedup.TryGetValue(mt, out var pooled)) mt = pooled; else dedup[mt] = mt;
            }

            string? svc = null;
            if (svcOffsets.Length > 0)
            {
                uint sStart = BinaryPrimitives.ReadUInt32LittleEndian(svcOffsets.Slice(i * 4, 4));
                uint sEnd   = BinaryPrimitives.ReadUInt32LittleEndian(svcOffsets.Slice((i + 1) * 4, 4));
                if (sEnd > sStart)
                {
                    svc = Encoding.UTF8.GetString(svcPayload.Slice((int)sStart, (int)(sEnd - sStart)));
                    if (dedup.TryGetValue(svc, out var pooled)) svc = pooled; else dedup[svc] = svc;
                }
            }

            uint exStart = BinaryPrimitives.ReadUInt32LittleEndian(exOffsets.Slice(i * 4, 4));
            uint exEnd   = BinaryPrimitives.ReadUInt32LittleEndian(exOffsets.Slice((i + 1) * 4, 4));
            ExceptionInfo? exc = exEnd > exStart
                ? ExceptionInfo.FromBytes(exPayload.Slice((int)exStart, (int)(exEnd - exStart)))
                : null;

            uint prStart = BinaryPrimitives.ReadUInt32LittleEndian(prOffsets.Slice(i * 4, 4));
            uint prEnd   = BinaryPrimitives.ReadUInt32LittleEndian(prOffsets.Slice((i + 1) * 4, 4));
            byte[]? props = prEnd > prStart ? prPayload.Slice((int)prStart, (int)(prEnd - prStart)).ToArray() : null;

            result.Add(new RawSegmentEvent
            {
                Id        = blockMinId + iDelta,
                TsTicks   = blockMinTs + tDelta,
                Level     = lvl,
                TraceIdHi = trHi,
                TraceIdLo = trLo,
                SpanId    = spId,
                Template  = mt,
                Service   = svc,
                Props     = props,
                Exception = exc,
            });
        }
    }

    // ── Raw section access ────────────────────────────────────────────────────

    // Sections belong to a GROUP, not to the file. The no-argument overloads name group 0,
    // which for a v4-v6 file (and for any segment small enough to seal in one group) is the
    // whole segment — that keeps single-group call sites unchanged.
    public byte[] ReadInvertedIndexBytes(int group = 0)  => ReadSection(_groups[group].InvertedOffset);
    public byte[] ReadTrigramIndexBytes(int group = 0)   => ReadSection(_groups[group].TrigramOffset);
    public byte[] ReadBloomFilterBytes(int group = 0)    => ReadSection(_groups[group].BloomOffset);

    // Pooled variants for the query prefilter: index sections run to several MB per
    // segment and are only needed transiently (every deserialiser copies out of the
    // span), so renting kills what used to be gigabytes of short-lived arrays when
    // prefiltering hundreds of segments in parallel.
    public PooledSection RentInvertedIndexBytes(int group = 0) => RentSection(_groups[group].InvertedOffset);

    /// <summary>What <see cref="ReadIndexSection"/> hands a section's bytes to.</summary>
    public delegate TResult SectionReader<TState, TResult>(ReadOnlySpan<byte> section, ref TState state);

    /// <summary>
    /// Runs <paramref name="read"/> over the group's first index section WHERE IT LIES in the
    /// mapped file, and returns what it returns. Nothing is copied: a reader that looks at a few
    /// bits of a section touches those pages of the file and no more, where
    /// <see cref="RentInvertedIndexBytes(int)"/> reads megabytes to answer the same question. A
    /// group with no such section, and one whose section says it runs past the file, hand over
    /// no bytes. The span must not outlive the call: the mapping is held only for its length.
    /// </summary>
    public unsafe TResult ReadIndexSection<TState, TResult>(int group, ref TState state, SectionReader<TState, TResult> read)
    {
        long at = _groups[group].InvertedOffset;
        if (at <= 0 || at > _fileSize - 4) return read(default, ref state);
        uint length = (uint)ReadInt32At(at);
        if (length > int.MaxValue || length > _fileSize - at - 4) return read(default, ref state);

        byte* basePtr = null;
        var handle = _view.SafeMemoryMappedViewHandle;
        handle.AcquirePointer(ref basePtr);
        try
        {
            return read(new ReadOnlySpan<byte>(basePtr + _view.PointerOffset + at + 4, (int)length), ref state);
        }
        finally { if (basePtr is not null) handle.ReleasePointer(); }
    }

    /// <summary>
    /// The first four bytes of the group's first index section as a little-endian number, or 0
    /// when the group has no such section. They say what KIND of index the group has — a section
    /// of each kind begins with its own mark — so a reader of one kind is never handed the bytes
    /// of another.
    /// </summary>
    public uint IndexSectionLead(int group)
    {
        long section = _groups[group].InvertedOffset;
        if (section <= 0 || (uint)ReadInt32At(section) < 4) return 0;
        return (uint)ReadInt32At(section + 4);
    }

    /// <summary>
    /// Blocks a group read did not open because its plan named pages and left them out
    /// (<see cref="GroupRead.OnlyPages"/>), by any reader in this process. What a test states
    /// "the index kept this page closed" with.
    /// </summary>
    internal static long PagesLeftOut;
    public PooledSection RentTrigramIndexBytes(int group = 0)  => RentSection(_groups[group].TrigramOffset);
    public PooledSection RentBloomFilterBytes(int group = 0)   => RentSection(_groups[group].BloomOffset);

    /// <summary>
    /// <paramref name="length"/> bytes of group <paramref name="group"/>'s inverted section,
    /// starting <paramref name="offset"/> bytes into it: ONE posting list, for a caller that
    /// already knows where it lies.
    ///
    /// <para>The whole-section rent above copies every posting list a group has out of the
    /// mapping — megabytes for a prop-dense group — and a reader that is after one list it
    /// located earlier (it walked the section once, to count the list) would pay that a second
    /// time to decode a few kilobytes. This copies those kilobytes.</para>
    ///
    /// <para>The range is checked against the section's own length: it comes from a walk of
    /// these bytes, remembered across queries, and a range the section cannot hold says the
    /// bytes behind the path are not the ones that were walked.</para>
    /// </summary>
    public PooledSection RentInvertedIndexBytes(int group, int offset, int length)
    {
        long section = _groups[group].InvertedOffset;
        uint held    = section > 0 ? (uint)ReadInt32At(section) : 0;
        if (offset < 0 || length < 0 || (ulong)offset + (ulong)length > held)
            throw new InvalidDataException(
                $"Bytes [{offset}, {(long)offset + length}) are outside the {held}-byte inverted section of group {group} in {Info.FilePath}");
        if (length == 0) return default;

        var data = ArrayPool<byte>.Shared.Rent(length);
        _view.ReadArray(section + 4 + offset, data, 0, length);
        Interlocked.Increment(ref PooledSliceRents);
        return new PooledSection(data, length);
    }

    private byte[] ReadSection(long offset)
    {
        if (offset <= 0) return [];
        uint len  = (uint)ReadInt32At(offset);
        var  data = new byte[len];
        _view.ReadArray(offset + 4, data, 0, (int)len);
        return data;
    }

    /// <summary>
    /// Pooled sections rented by any reader in this process since it started.
    ///
    /// <para>A DIAGNOSTIC, and the only way from outside to tell how many times a query read a
    /// group's sections — which is a question worth being able to ask, because renting the same
    /// section twice is invisible in every other instrument. Below 1 MB the pool absorbs the
    /// second rent and the cost hides in noise; above it <see cref="ArrayPool{T}.Shared"/> stops
    /// pooling altogether and serves each rent from a fresh LOH allocation that Return then drops,
    /// so the same redundant call goes from free to the most expensive thing on the prefilter
    /// path — once per group, per segment, in parallel across the whole catalog. The counter
    /// costs one interlocked increment against a read of the section's whole length out of a
    /// mapped view.</para>
    /// </summary>
    internal static long PooledSectionRents;

    /// <summary>
    /// Pieces of a section rented by any reader in this process
    /// (<see cref="RentInvertedIndexBytes(int, int, int)"/>), counted apart from
    /// <see cref="PooledSectionRents"/> so that "how many times was a section read" keeps meaning
    /// whole sections — and so that a test can say a posting list was fetched by itself, which no
    /// other instrument shows. The same caveats: process-wide, attributable only with the
    /// assembly's parallelisation switched off.
    /// </summary>
    internal static long PooledSliceRents;

    /// <summary>
    /// Blocks decompressed and decoded for an event read (<see cref="ReadEventsAsync"/>,
    /// <see cref="ReadGroupsAsync"/>) by any reader in this process — what a scan pays in. A
    /// DIAGNOSTIC in the spirit of <see cref="PooledSectionRents"/>, with its caveats, and for a
    /// claim no other instrument can state: that rows the index ruled out were NOT READ. A scan
    /// that read them and rejected each returns the same rows, so a test that only compares
    /// rows cannot tell an index that prunes from one that merely agrees.
    /// </summary>
    internal static long BlocksDecoded;

    /// <summary>
    /// Pages an event read opened, by any reader in this process: what a query of a store of
    /// pages pays in, whatever its index named or left out. A DIAGNOSTIC like
    /// <see cref="BlocksDecoded"/>, which counts the blocks of the formats before pages.
    /// </summary>
    internal static long PagesOpened;

    /// <summary>
    /// Rows an event read made into <see cref="LogEvent"/>s, by any reader in this process: every
    /// row of a block read whole, only the candidate rows of a block read by its names. The same
    /// kind of DIAGNOSTIC as <see cref="BlocksDecoded"/>, for the claim it cannot state where a
    /// group is one block: that a group whose rows the index NAMED was read by those names and
    /// not whole. Both reads return the same rows — the scan rejects what the names left out —
    /// so nothing but this count tells them apart.
    /// </summary>
    internal static long RowsMaterialised;

    /// <summary>
    /// Rows a <see cref="PageRowFilter"/> ruled out, of the rows an event read wanted of the pages
    /// it opened (its candidates, inside its window), by any reader
    /// in this process. The same kind of DIAGNOSTIC as <see cref="RowsMaterialised"/>, which it is
    /// the other half of: a row counted here was not built.
    /// </summary>
    internal static long RowsRuledOut;

    /// <summary>
    /// Rows a <see cref="PageRowSink"/> took off the columns of the pages a read opened, by any
    /// reader in this process: rows that matched, were answered for, and were not built. A
    /// DIAGNOSTIC like <see cref="RowsMaterialised"/>.
    /// </summary>
    internal static long RowsTakenOffColumns;

    /// <summary>
    /// Process-wide count of successful <see cref="Open"/> calls, in the same spirit and with
    /// the same caveats as <see cref="PooledSectionRents"/> — a test that reads it needs the
    /// assembly's parallelisation switched off.
    ///
    /// <para>Opening a segment is a file open, a <c>CreateFromFile</c>, a
    /// <c>CreateViewAccessor</c> over the whole file and a block-index read and parse. A query
    /// used to do all of it TWICE per surviving segment — once to prefilter, once to scan —
    /// which is invisible in a wall clock next to the decode but is 40 mappings for a
    /// 20-segment query, and every one of them a handle that blocks deletion on Windows. This
    /// counter is how a test states "once per segment" as a number instead of a hope.</para>
    /// </summary>
    internal static long Opens;

    /// <summary>
    /// The other half of <see cref="Opens"/>: successful <see cref="Dispose"/> calls, counted
    /// exactly once per reader however many times it is disposed and from however many threads
    /// — the claim is an atomic exchange, so a second owner disposing concurrently cannot push
    /// Closes past Opens.
    ///
    /// <para>It exists because "the mapping was released" is otherwise only observable by
    /// trying to delete or rename the file, and that test passes for the WRONG reason as soon
    /// as a collection runs — an unreachable reader gets finalised and the handle goes with
    /// it, so a genuine leak of an un-primed survivor's reader can look fixed. Comparing
    /// Closes against Opens over a query is deterministic and does not care what the GC
    /// did.</para>
    /// </summary>
    internal static long Closes;

    private PooledSection RentSection(long offset)
    {
        if (offset <= 0) return default;
        uint len  = (uint)ReadInt32At(offset);
        var  data = ArrayPool<byte>.Shared.Rent((int)len);
        _view.ReadArray(offset + 4, data, 0, (int)len);
        Interlocked.Increment(ref PooledSectionRents);
        return new PooledSection(data, (int)len);
    }

    private int   ReadInt32At(long offset)  { int   v = 0; _view.Read(offset, out v); return v; }
    private long  ReadInt64At(long offset)  { long  v = 0; _view.Read(offset, out v); return v; }
    private short ReadInt16At(long offset)  { short v = 0; _view.Read(offset, out v); return v; }
    private byte  ReadByteAt(long offset)   { byte  v = 0; _view.Read(offset, out v); return v; }

    /// <summary>0 while the mapping is held, 1 once a <see cref="Dispose"/> has claimed it. An
    /// int so the claim is one atomic exchange: a bool check-then-set lets two concurrent
    /// Dispose calls both pass the check and count the close twice.</summary>
    private int _disposed;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _view.Dispose();
        _mmf.Dispose();
        Interlocked.Increment(ref Closes);
    }
}

/// <summary>
/// One index group of a segment: a run of consecutive blocks plus the inverted/trigram/bloom
/// sections built over exactly those blocks' events.
///
/// <para><paramref name="FirstOrdinal"/> and <paramref name="EventCount"/> delimit the group's
/// rows in FILE ordinals — the same space posting lists use — so a candidate array needs no
/// rebasing when it crosses a group boundary. <paramref name="MinTs"/>/<paramref name="MaxTs"/>
/// bound the group's events exactly, making the directory a coarse time zone map above the
/// block-level one: a windowed query drops a whole group's index sections without reading
/// them.</para>
///
/// <para>A section offset of 0 means the section is absent (no index was built for the group),
/// which readers must treat as NO INFORMATION rather than "no matches".</para>
/// </summary>
public readonly record struct SegmentIndexGroup(
    int  FirstBlock,
    int  BlockCount,
    uint FirstOrdinal,
    uint EventCount,
    long MinTs,
    long MaxTs,
    long InvertedOffset,
    long TrigramOffset,
    long BloomOffset);

/// <summary>
/// One event decoded with its raw payloads intact; properties stay msgpack bytes (no dictionary
/// roundtrip). The materialised counterpart of <see cref="SegmentEventRef"/>, which is what the
/// streaming paths use — this one owns its bytes and so costs an allocation per event.
/// </summary>
internal struct RawSegmentEvent
{
    public ulong          Id;
    public long           TsTicks;
    public byte           Level;
    public ulong          TraceIdHi, TraceIdLo, SpanId;
    public string         Template;
    public string?        Service;
    public byte[]?        Props;
    public ExceptionInfo? Exception;
}

/// <summary>
/// A segment section backed by a pooled buffer. Dispose returns the buffer to
/// <see cref="ArrayPool{T}.Shared"/> — consume the <see cref="Span"/> first (every
/// index deserialiser copies out of it, so disposal right after deserialise is safe).
/// </summary>
public readonly struct PooledSection : IDisposable
{
    private readonly byte[]? _rented;
    private readonly int     _length;

    internal PooledSection(byte[]? rented, int length)
    {
        _rented = rented;
        _length = length;
    }

    public ReadOnlySpan<byte> Span => _rented is null ? default : _rented.AsSpan(0, _length);

    public void Dispose()
    {
        if (_rented is not null) ArrayPool<byte>.Shared.Return(_rented);
    }
}

/// <summary>
/// A <c>.seg</c> whose header says it was written in a format NEWER than this build reads — the file
/// a rollback meets, not a damaged one (#119 review F2). The catalog scan sets torn bytes aside as
/// <c>.seg.corrupt</c>, which nothing enumerates again; this one it must keep under its name for the
/// build that reads it whole.
///
/// <para>Deliberately NOT an <see cref="InvalidDataException"/> (sealed in any case), the metric
/// engine's <c>NewerMetricFormatException</c>'s reasoning: every classifier of read failures here
/// decides "the bytes are bad" on that type, so this one cannot fall into a quarantining branch
/// whatever the order of a classifier's arms — and a caller that does not know it treats it like any
/// other failure to read (a query skips it, an import refuses it, an incumbent check keeps it).</para>
/// </summary>
internal sealed class NewerSegmentFormatException(string filePath, ushort version)
    : NotSupportedException(
        $"{filePath} is segment format v{version}, newer than this build reads (v{SegmentReader.MaxSupportedVersion} at most)")
{
    /// <summary>The format version the file's header declares.</summary>
    public ushort Version { get; } = version;
}
