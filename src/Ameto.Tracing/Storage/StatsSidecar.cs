using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Ameto.Core;
using Microsoft.Win32.SafeHandles;

namespace Ameto.Tracing.Storage;

/// <summary>
/// THE <c>.stats</c> SIDECAR: a segment's span totals per service and, from format 2, the same totals
/// BLOCK BY BLOCK — so a window that cuts a segment is counted exactly: the blocks inside it from the
/// section, the block each edge cuts from its own spans, and no other span of the segment read.
///
/// <code>
///   [Body — read by every release]
///     magic "RDTS" uint32 | version uint16 (2; 1 before the section) | serviceCount uint32
///     per service: nameLen uint16 | name UTF-8 | spanCount uint32 | errorCount uint32 |
///                  minDur int64 | maxDur int64 | buckets 19 × uint32
///   [Block section — format 2]
///     head:   magic "RDTB" uint32 | minStart int64 | maxStart int64
///             per body service, in body order: durSum Int128 (low uint64, high int64)
///             blockCount uint32 | headCrc uint32 (CRC-32C of the head's bytes before it)
///     blocks: per block of the .trc, in file order:
///               fileOffset int64 | minStart int64 | maxStart int64 | entryCount varint
///               per service with spans in the block:
///                 svcIdx varint | count varint | errors varint | minDur zigzag | maxDur zigzag |
///                 durSum zigzag (128-bit) | bucketMask 3 bytes (bit b = bucket b) | per set bit: count varint
///             blocksCrc uint32 (CRC-32C of the blocks' bytes)
///   [Tail — format 2]
///     sectionOffset int64 | magic "RDT2" uint32
/// </code>
///
/// <para><b>WHY HERE, AND WHY A ROLLBACK READS IT.</b> A release before this one reads the magic,
/// skips the version, reads <c>serviceCount</c> entries and stops: the section and the tail are bytes
/// it never asks for, and its one bound (<c>FileBounds.RequireCountFits</c> against the bytes left)
/// is only looser with more bytes behind the body. So a rolled-back build serves these files exactly
/// as it served its own. Inside the <c>.trc</c> the section would have needed a format version that
/// build refuses; as a sidecar of its own it would have been a file that build's deletions do not
/// list, left behind by every merge and every retention pass it ran.</para>
///
/// <para><b>WHO WRITES IT.</b> The flush and the streaming merge (<see cref="SpanWriter"/>), block by
/// block as the blocks go out; and <see cref="SpanReader.RebuildStats"/> for a segment whose sidecar
/// is missing, damaged or an older release's — from the segment's spans, the same bytes. Nothing
/// merges sidecars: a merge counts its output's spans as it writes them.</para>
///
/// <para><b>WHAT A READER TRUSTS.</b> The body as every release trusted it, checked only for what it
/// could not have been written as. The section's head — its range and the sums, all a segment inside
/// the window is read for — only under its checksum. The blocks only when their checksum holds and ALL
/// of them read and add up to the body — per service, the blocks' spans, errors, buckets and sums are
/// the body's — and nothing of them is applied before that is known. The checksums are what stands
/// behind a block's RANGE: no total can tell a block whose range was torn from one that was written
/// so, and the range decides whether a block is counted, skipped or cut. A section that fails is a
/// sidecar read as an older release's: the segment whole, said in
/// <see cref="TraceStatsRead.OutsideAtMost"/>, and rebuilt.</para>
/// </summary>
internal static class StatsSidecar
{
    internal const uint   Magic        = 0x52_44_54_53; // "RDTS"
    internal const uint   SectionMagic = 0x52_44_54_42; // "RDTB"
    internal const uint   TailMagic    = 0x52_44_54_32; // "RDT2"
    internal const ushort Version      = 2;

    private const int B = HistogramBuckets.Count;

    private const int BodyHeadBytes    = 4 + 2 + 4;
    private const int BodyFixedBytes   = 4 + 4 + 8 + 8 + 4 * B;        // what follows a name
    private const int MinBodyEntry     = 2 + BodyFixedBytes;
    internal const int TailBytes       = 8 + 4;
    private const int SectionHeadBytes = 4 + 8 + 8;                    // magic, minStart, maxStart
    private const int SumBytes         = 16;
    private const int CrcBytes         = 4;
    /// <summary>A section of no service: its head (no sums, blockCount, headCrc) and blocksCrc.</summary>
    private const int MinSectionBytes  = SectionHeadBytes + 4 + CrcBytes + CrcBytes;
    private const int MinEntryBytes    = 1 + 1 + 1 + 1 + 1 + 1 + 3 + 1;
    private const int MinBlockBytes    = 8 + 8 + 8 + 1 + MinEntryBytes;

    /// <summary>The first byte a span block can start at: right after the 27-byte <c>.trc</c> header.</summary>
    private const long FirstBlockOffset = 27;

    /// <summary>
    /// What a body or a section may weigh before it is garbage rather than a sidecar. A body is about
    /// 140 B a service and a section about 0.7 KB a block at twenty services; these are past anything
    /// a segment writes, and only stop a torn length from being handed to <c>ArrayPool.Rent</c>.
    /// </summary>
    private const long MaxBodyBytes    = 64L  * 1024 * 1024;
    private const long MaxSectionBytes = 256L * 1024 * 1024;

    // ── Writing ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// The writer's accumulator: totals per service and per block, fed one span at a time as the
    /// blocks are written, and written out as one sidecar at the end.
    ///
    /// <para>The per-span work is what the flush's stats always cost — one lookup by service and a
    /// few counters — with the counters now the BLOCK's; a block's totals fold into the service's
    /// when the block closes, which is also when its entries are written to the section buffer. The
    /// buffer is rented: about 0.7 KB a block at twenty services, ≈ 9 KB for a flush and ≈ 170 KB for
    /// a merge of a million spans.</para>
    /// </summary>
    internal sealed class Builder : IDisposable
    {
        private readonly Dictionary<string, Service> _byName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Service>.AlternateLookup<ReadOnlySpan<char>> _byChars;
        private readonly List<Service> _services = [];
        private readonly List<Service> _touched  = [];
        private readonly RentedBytes   _blocks   = new();
        private int  _blockCount;
        private long _blockOffset = -1, _blockMin, _blockMax;
        private long _min = long.MaxValue, _max = long.MinValue;

        public Builder() => _byChars = _byName.GetAlternateLookup<ReadOnlySpan<char>>();

        /// <summary>Services seen so far — the body's entries, in the order they were first met.</summary>
        public int ServiceCount => _services.Count;

        /// <summary>Blocks closed with at least one span in them.</summary>
        public int BlockCount => _blockCount;

        /// <summary>Opens the block that starts at <paramref name="fileOffset"/> in the <c>.trc</c>.</summary>
        public void BeginBlock(long fileOffset)
        {
            if (_blockOffset >= 0) throw new InvalidOperationException("A stats block is already open.");
            _blockOffset = fileOffset;
            _blockMin    = long.MaxValue;
            _blockMax    = long.MinValue;
        }

        /// <summary>One span of the open block — the writer's path, where the service is a string already.</summary>
        public void Add(string service, long startNano, long durationNanos, SpanStatusCode status)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_byName, service, out bool exists);
            if (!exists)
            {
                slot = new Service(service, _services.Count);
                _services.Add(slot);
            }
            AddTo(slot!, startNano, durationNanos, status);
        }

        /// <summary>One span of the open block — the rebuild's path: a string only for a service not met before.</summary>
        public void Add(ReadOnlySpan<char> service, long startNano, long durationNanos, SpanStatusCode status)
        {
            if (!_byChars.TryGetValue(service, out var svc))
            {
                string name = service.ToString();
                svc = new Service(name, _services.Count);
                _services.Add(svc);
                _byName.Add(name, svc);
            }
            AddTo(svc, startNano, durationNanos, status);
        }

        private void AddTo(Service s, long startNano, long durationNanos, SpanStatusCode status)
        {
            if (_blockOffset < 0) throw new InvalidOperationException("No stats block is open.");
            if (s.BSpans == 0)
            {
                _touched.Add(s);
                s.BMin = long.MaxValue;
                s.BMax = long.MinValue;
                s.BSum = 0;
            }
            s.BSpans++;
            if (status == SpanStatusCode.Error) s.BErrors++;
            if (durationNanos < s.BMin) s.BMin = durationNanos;
            if (durationNanos > s.BMax) s.BMax = durationNanos;
            s.BSum += durationNanos;
            s.BBuckets[HistogramBuckets.IndexOf(durationNanos)]++;
            if (startNano < _blockMin) _blockMin = startNano;
            if (startNano > _blockMax) _blockMax = startNano;
        }

        /// <summary>
        /// Closes the open block: its entries go to the section buffer, its counters into the
        /// services' totals. A block with no spans writes nothing — no writer makes one.
        /// </summary>
        public void EndBlock()
        {
            if (_blockOffset < 0) throw new InvalidOperationException("No stats block is open.");
            if (_touched.Count > 0)
            {
                var w = _blocks;
                w.Int64(_blockOffset);
                w.Int64(_blockMin);
                w.Int64(_blockMax);
                w.VarUInt((uint)_touched.Count);
                foreach (var s in _touched)
                {
                    w.VarUInt((uint)s.Index);
                    w.VarUInt(s.BSpans);
                    w.VarUInt(s.BErrors);
                    w.ZigZag(s.BMin);
                    w.ZigZag(s.BMax);
                    w.ZigZag(s.BSum);
                    uint mask = 0;
                    for (int b = 0; b < B; b++) if (s.BBuckets[b] != 0) mask |= 1u << b;
                    w.Mask(mask);
                    for (int b = 0; b < B; b++)
                    {
                        uint c = s.BBuckets[b];
                        if (c == 0) continue;
                        w.VarUInt(c);
                        s.Buckets[b] += c;
                        s.BBuckets[b] = 0;
                    }

                    s.Spans  += s.BSpans;
                    s.Errors += s.BErrors;
                    if (s.BMin < s.MinDur) s.MinDur = s.BMin;
                    if (s.BMax > s.MaxDur) s.MaxDur = s.BMax;
                    s.DurSum += s.BSum;
                    s.BSpans  = 0;
                    s.BErrors = 0;
                }
                _touched.Clear();
                _blockCount++;
                if (_blockMin < _min) _min = _blockMin;
                if (_blockMax > _max) _max = _blockMax;
            }
            _blockOffset = -1;
        }

        /// <summary>
        /// Writes the sidecar to <paramref name="path"/> and fsyncs it — nothing at all when no span
        /// was added, as the flush always did. The body is the bytes the writer before format 2 wrote,
        /// but for the version: <c>TraceFlushProbe</c> holds that to the byte.
        /// </summary>
        public void WriteTo(string path)
        {
            if (_services.Count == 0) return;
            if (_blockOffset >= 0) throw new InvalidOperationException("A stats block is still open.");

            // Create (not CreateNew): a temp name may carry the residue of a flush that died.
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
            using var bw = new BinaryWriter(fs);

            bw.Write(Magic);
            bw.Write(Version);
            bw.Write((uint)_services.Count);

            byte[] name = ArrayPool<byte>.Shared.Rent(256);
            try
            {
                foreach (var s in _services)
                {
                    int need = Encoding.UTF8.GetByteCount(s.Name);
                    if (need > name.Length)
                    {
                        ArrayPool<byte>.Shared.Return(name);
                        name = ArrayPool<byte>.Shared.Rent(need);
                    }
                    int n = FitName(name.AsSpan(0, Encoding.UTF8.GetBytes(s.Name, name)));
                    bw.Write((ushort)n);
                    bw.Write(name, 0, n);
                    bw.Write(s.Spans);
                    bw.Write(s.Errors);
                    bw.Write(s.MinDur == long.MaxValue ? 0L : s.MinDur);
                    bw.Write(s.MaxDur == long.MinValue ? 0L : s.MaxDur);
                    foreach (var c in s.Buckets) bw.Write(c);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(name); }

            bw.Flush();
            long sectionAt = fs.Position;

            // The head, built whole to be checksummed: 20 B, 16 B a service, the block count.
            int    headLen = SectionHeadBytes + SumBytes * _services.Count + 4;
            byte[] head    = ArrayPool<byte>.Shared.Rent(headLen);
            try
            {
                var h = head.AsSpan(0, headLen);
                BinaryPrimitives.WriteUInt32LittleEndian(h, SectionMagic);
                BinaryPrimitives.WriteInt64LittleEndian(h[4..], _min);
                BinaryPrimitives.WriteInt64LittleEndian(h[12..], _max);
                int at = SectionHeadBytes;
                foreach (var s in _services)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(h[at..], unchecked((ulong)s.DurSum));
                    BinaryPrimitives.WriteInt64LittleEndian(h[(at + 8)..], (long)(s.DurSum >> 64));
                    at += SumBytes;
                }
                BinaryPrimitives.WriteUInt32LittleEndian(h[at..], (uint)_blockCount);
                bw.Write(h);
                bw.Write(Crc32c.Append(0, h));
            }
            finally { ArrayPool<byte>.Shared.Return(head); }

            bw.Write(_blocks.Written);
            bw.Write(Crc32c.Append(0, _blocks.Written));
            bw.Write(sectionAt);
            bw.Write(TailMagic);

            bw.Flush();
            fs.Flush(flushToDisk: true);   // durable before the caller renames it into place
        }

        public void Dispose() => _blocks.Dispose();

        /// <summary>
        /// A name's length as the body's <c>uint16</c> can carry it: the whole name, or — past 65 535
        /// bytes — the longest prefix that ends on a whole character. The writer before format 2 wrote
        /// the length modulo 65 536 and then every byte, a body no reader could walk past.
        /// </summary>
        private static int FitName(ReadOnlySpan<byte> utf8)
        {
            if (utf8.Length <= ushort.MaxValue) return utf8.Length;
            int n = ushort.MaxValue;
            while (n > 0 && (utf8[n] & 0xC0) == 0x80) n--;   // utf8[n] is the first byte left out
            return n;
        }

        private sealed class Service(string name, int index)
        {
            public readonly string Name  = name;
            public readonly int    Index = index;

            public uint   Spans, Errors;
            public long   MinDur = long.MaxValue, MaxDur = long.MinValue;
            public Int128 DurSum;
            public readonly uint[] Buckets = new uint[HistogramBuckets.Count];

            // The open block's counters, folded into the totals above when it closes.
            public uint   BSpans, BErrors;
            public long   BMin, BMax;
            public Int128 BSum;
            public readonly uint[] BBuckets = new uint[HistogramBuckets.Count];
        }
    }

    // ── A window's totals ───────────────────────────────────────────────────────

    /// <summary>
    /// One window's totals per service, without regard to case, as they are read: unflushed spans,
    /// whole segments, blocks, and the spans of the blocks an edge cuts — and what the read could not
    /// vouch for: spans that may have started outside the window, and parts of it not read.
    /// </summary>
    internal sealed class WindowStats
    {
        internal sealed class Acc(string name)
        {
            /// <summary>The ordinal-least spelling met — not the first, which depends on the order segments are read in.</summary>
            public string Name = name;
            public uint   Spans, Errors, Outside;
            public long   MinDur = long.MaxValue, MaxDur = long.MinValue;
            public Int128 DurSum;
            public bool   SumUnknown;
            public readonly uint[] Buckets = new uint[HistogramBuckets.Count];
        }

        private readonly Dictionary<string, Acc> _agg = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Acc>.AlternateLookup<ReadOnlySpan<char>> _byChars;

        public readonly long FromNano, ToNano;

        /// <summary>What the counted spans may span: the window, widened by everything counted whole across an edge.</summary>
        public long CoveredFrom, CoveredTo;

        /// <summary>Spans counted that may have started outside the window.</summary>
        public long OutsideAtMost;

        /// <summary>Part of the window could not be read.</summary>
        public bool Unreadable;

        public WindowStats(long fromNano, long toNano)
        {
            FromNano    = fromNano;
            ToNano      = toNano;
            CoveredFrom = fromNano;
            CoveredTo   = toNano;
            _byChars    = _agg.GetAlternateLookup<ReadOnlySpan<char>>();
        }

        public Acc For(string name)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_agg, name, out bool exists);
            if (!exists) return slot = new Acc(name);
            if (string.CompareOrdinal(name, slot!.Name) < 0) slot.Name = name;
            return slot;
        }

        public Acc For(ReadOnlySpan<char> name)
        {
            if (_byChars.TryGetValue(name, out var acc))
            {
                if (name.SequenceCompareTo(acc.Name) < 0) acc.Name = name.ToString();
                return acc;
            }
            string s = name.ToString();
            acc = new Acc(s);
            _agg.Add(s, acc);
            return acc;
        }

        public static void AddSpan(Acc a, long durationNanos, SpanStatusCode status)
        {
            a.Spans++;
            if (status == SpanStatusCode.Error) a.Errors++;
            if (durationNanos < a.MinDur) a.MinDur = durationNanos;
            if (durationNanos > a.MaxDur) a.MaxDur = durationNanos;
            a.DurSum += durationNanos;
            a.Buckets[HistogramBuckets.IndexOf(durationNanos)]++;
        }

        /// <summary>
        /// The in-window spans of an unflushed run, in place: a run of one service skips the lookup,
        /// as the accumulator this replaced did — a bucket increment per span, no allocation.
        /// </summary>
        public void AddRun(ReadOnlySpan<SpanRecord> spans)
        {
            string? lastService = null;
            Acc?    last        = null;
            foreach (var s in spans)
            {
                if (s.StartTimeUnixNano < FromNano || s.StartTimeUnixNano > ToNano) continue;
                if (!ReferenceEquals(s.ServiceName, lastService))
                {
                    lastService = s.ServiceName;
                    last        = For(lastService);
                }
                AddSpan(last!, s.DurationNanos, s.Status);
            }
        }

        /// <summary>Records that what was counted may reach from <paramref name="minNano"/> to <paramref name="maxNano"/>.</summary>
        public void Widen(long minNano, long maxNano)
        {
            if (minNano < CoveredFrom) CoveredFrom = minNano;
            if (maxNano > CoveredTo)   CoveredTo   = maxNano;
        }

        public TraceStatsRead Build()
        {
            var services = new List<ServiceSegmentStats>(_agg.Count);
            foreach (var a in _agg.Values)
                services.Add(new ServiceSegmentStats
                {
                    ServiceName      = a.Name,
                    SpanCount        = a.Spans,
                    ErrorCount       = a.Errors,
                    MinDurationNanos = a.MinDur == long.MaxValue ? 0 : a.MinDur,
                    MaxDurationNanos = a.MaxDur == long.MinValue ? 0 : a.MaxDur,
                    Buckets          = a.Buckets,
                    OutsideAtMost    = a.Outside,
                    DurationSumNanos = a.SumUnknown ? null : a.DurSum,
                });
            return new TraceStatsRead(services, CoveredFrom, CoveredTo, OutsideAtMost, Unreadable);
        }
    }

    // ── Reading a window ────────────────────────────────────────────────────────

    /// <summary>What reading one segment's sidecar for a window came to — for the engine's rebuild queue.</summary>
    internal enum Condition : byte
    {
        /// <summary>Read as written: a format-2 sidecar whose section reads.</summary>
        Sound,

        /// <summary>
        /// Counted from the body alone — an older release's sidecar, or one whose section will not
        /// read: without duration sums, and whole across a window edge, said in <c>OutsideAtMost</c>.
        /// A rebuild from the segment's spans gives it the section, and the next read its blocks.
        /// </summary>
        Stale,

        /// <summary>
        /// Nothing could be counted: absent, or its body will not read. Unreadable; a rebuild brings
        /// it back — unless the segment has left the cold tier since the snapshot (a handover).
        /// </summary>
        Missing,

        /// <summary>
        /// The sidecar read, but the <c>.trc</c> was not there for a block an edge cuts: the block was
        /// counted whole from the section and the window said unreadable. Retired under the read (a
        /// handover) or lost — the snapshot tells which.
        /// </summary>
        Gone,

        /// <summary>Not opened or not read for a reason that is not the file's — a lock, a sharing violation. Unreadable for this read; nothing to rebuild.</summary>
        Unreachable,
    }

    /// <summary>
    /// Adds what <paramref name="seg"/> holds of <c>[fromNano, toNano]</c> (by span start, inclusive)
    /// to <paramref name="into"/>: from the body when the segment is inside the window; block by block
    /// across an edge, with the cut block counted from its spans; the whole body, said in
    /// <c>OutsideAtMost</c>, when there is no section to cut by. Nothing is added from a sidecar
    /// before all of what is added has been read.
    /// </summary>
    internal static Condition AddWindow(SpanSegmentInfo seg, long fromNano, long toNano, WindowStats into, CancellationToken ct)
    {
        string path = Path.ChangeExtension(seg.FilePath, ".stats");
        SafeFileHandle handle;
        try
        {
            // DELETE SHARED, so the rebuild can rename a new sidecar over this one while it is read.
            handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            into.Unreadable = true;
            return Condition.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            into.Unreadable = true;
            return Condition.Unreachable;
        }

        using (handle)
        {
            try { return AddWindowCore(handle, seg, fromNano, toNano, into, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A read of the SIDECAR failed. Every sidecar read happens before anything is added, so
                // nothing of this segment is in the totals; a .trc fault on a cut block is handled where
                // it happens and never reaches here.
                into.Unreadable = true;
                return Condition.Unreachable;
            }
        }
    }

    private static Condition AddWindowCore(
        SafeFileHandle h, SpanSegmentInfo seg, long fromNano, long toNano, WindowStats into, CancellationToken ct)
    {
        long len = RandomAccess.GetLength(h);

        // ── The tail: where the section starts, when there is one ──────────────
        long sectionAt = -1;
        if (len >= BodyHeadBytes + MinSectionBytes + TailBytes)
        {
            Span<byte> tail = stackalloc byte[TailBytes];
            if (ReadFully(h, tail, len - TailBytes)
                && BinaryPrimitives.ReadUInt32LittleEndian(tail[8..]) == TailMagic)
            {
                long at = BinaryPrimitives.ReadInt64LittleEndian(tail);
                if (at >= BodyHeadBytes && at <= len - TailBytes - MinSectionBytes) sectionAt = at;
            }
        }

        byte[]?            body    = null;
        BodyEntry[]?       entries = null;
        WindowStats.Acc?[]? accs   = null;
        Int128[]?          sums    = null;
        byte[]?           blocks  = null;
        int count = 0;
        try
        {
            // ── The body ────────────────────────────────────────────────────────
            if (!TryLoadBody(h, sectionAt >= 0 ? sectionAt : len, exactEnd: sectionAt >= 0, out body, out entries, out count))
            {
                // A tail whose offset is not where a whole body ends is no tail: read as an older
                // sidecar, and rebuilt like one.
                if (sectionAt < 0 || !TryLoadBody(h, len, exactEnd: false, out body, out entries, out count))
                {
                    into.Unreadable = true;
                    return Condition.Missing;
                }
                sectionAt = -1;
            }

            // ── The section's head: its time range and the duration sums ─────────
            //
            // Only over a .trc this build walks positionally (v3 and later): a cut block is read by
            // its spans, and a v2 segment's spans are maps.
            bool sectioned = false;
            long secMin = 0, secMax = 0, blocksAt = 0;
            uint blockCount = 0;
            if (sectionAt >= 0 && seg.FormatVersion >= 3)
            {
                sums      = RentPerService<Int128>(count);
                sectioned = TryReadSectionHead(h, sectionAt, len, entries!, count, sums,
                                               out secMin, out secMax, out blocksAt, out blockCount);
            }
            // A sidecar with no section that reads — an older release's, or one torn since — is counted
            // from its body: without sums, and whole across an edge. A rebuild gives it the section.
            var condition = sectioned ? Condition.Sound : Condition.Stale;

            // The section's own range when there is one: written from the spans, where the header's is
            // believed as written (see SpanSegmentInfo.HeaderRangeSuspect).
            long segMin = sectioned ? secMin : seg.MinStartNano;
            long segMax = sectioned ? secMax : seg.MaxStartNano;
            if (segMax < fromNano || segMin > toNano) return condition;

            accs = RentPerService<WindowStats.Acc?>(count);
            accs.AsSpan(0, count).Clear();
            var services = new Accumulators(body!, entries!, accs, into);

            // ── Inside the window: the body is the answer ───────────────────────
            if (segMin >= fromNano && segMax <= toNano)
            {
                AddBody(entries!, body!, count, in services, sectioned ? sums : null, outside: false);
                return condition;
            }

            // ── Across an edge with nothing to cut it by: the whole segment, said ─
            if (sectioned)
            {
                long blocksLen = len - TailBytes - CrcBytes - blocksAt;
                if (FileBounds.LengthFits(blocksLen, MaxSectionBytes))
                {
                    blocks = ArrayPool<byte>.Shared.Rent((int)blocksLen + CrcBytes);
                    var withCrc = blocks.AsSpan(0, (int)blocksLen + CrcBytes);
                    var section = withCrc[..(int)blocksLen];
                    if (ReadFully(h, withCrc, blocksAt)
                        && Crc32c.Append(0, section) == BinaryPrimitives.ReadUInt32LittleEndian(withCrc[(int)blocksLen..])
                        && ValidateBlocks(section, blockCount, body!, entries!, count, sums!, secMin, secMax))
                    {
                        // ── Across an edge, block by block ──────────────────────
                        return AddBlocks(seg, section, blockCount, in services, ct) ? Condition.Sound : Condition.Gone;
                    }
                }
            }

            AddBody(entries!, body!, count, in services, sums: null, outside: true);
            into.Widen(segMin, segMax);
            return Condition.Stale;
        }
        finally
        {
            if (body    is not null) ArrayPool<byte>.Shared.Return(body);
            if (entries is not null) ArrayPool<BodyEntry>.Shared.Return(entries);
            if (accs    is not null) ArrayPool<WindowStats.Acc?>.Shared.Return(accs, clearArray: true);
            if (sums    is not null) ArrayPool<Int128>.Shared.Return(sums);
            if (blocks  is not null) ArrayPool<byte>.Shared.Return(blocks);
        }
    }

    /// <summary>
    /// The blocks of the section: those inside the window from their entries, those an edge cuts from
    /// their spans. Called only on a section <see cref="ValidateBlocks"/> has passed.
    /// </summary>
    /// <returns>False when a block an edge cuts was wanted and the <c>.trc</c> was not there.</returns>
    private static bool AddBlocks(
        SpanSegmentInfo seg, ReadOnlySpan<byte> section, uint blockCount, in Accumulators accs, CancellationToken ct)
    {
        var  into     = accs.Into;
        long fromNano = into.FromNano, toNano = into.ToNano;
        var  r        = new SectionReader(section);
        Cut[]? cuts   = null;
        int   cutCount = 0;
        try
        {
            for (uint b = 0; b < blockCount; b++)
            {
                r.TryInt64(out long offset);
                r.TryInt64(out long min);
                r.TryInt64(out long max);
                r.TryVarUInt32(out uint n);

                if (max < fromNano || min > toNano) { SkipEntries(ref r, n, out _); continue; }
                if (min >= fromNano && max <= toNano) { AddEntries(ref r, n, in accs, outside: false); continue; }

                // Cut by an edge: counted from its spans once the section has been walked.
                if (cuts is null) cuts = ArrayPool<Cut>.Shared.Rent(4);
                else if (cutCount == cuts.Length)
                {
                    var bigger = ArrayPool<Cut>.Shared.Rent(cuts.Length * 2);
                    cuts.AsSpan(0, cutCount).CopyTo(bigger);
                    ArrayPool<Cut>.Shared.Return(cuts);
                    cuts = bigger;
                }
                int at = r.Pos;
                SkipEntries(ref r, n, out uint spans);
                cuts[cutCount++] = new Cut(offset, min, max, at, n, spans);
            }
            if (cutCount == 0) return true;

            SafeFileHandle? trc = null;
            long trcLength = 0;
            bool found     = true;
            try
            {
                trc       = File.OpenHandle(seg.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                trcLength = RandomAccess.GetLength(trc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                trc?.Dispose();
                trc   = null;
                found = ex is not (FileNotFoundException or DirectoryNotFoundException);
            }

            using (trc)
            {
                for (int i = 0; i < cutCount; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    ref readonly var c = ref cuts![i];
                    if (trc is not null)
                    {
                        try
                        {
                            SpanReader.AddBlockWindow(trc, trcLength, c.Offset, c.Spans, into, seg.FilePath);
                            continue;
                        }
                        catch (Exception ex) when (FileBounds.DescribesContent(ex) || ex is IOException or UnauthorizedAccessException)
                        {
                            // Falls through: nothing of the block was added (AddBlockWindow is all or nothing).
                        }
                    }

                    // The block will not read: its entries whole — every span of it counted, the ones
                    // past the edge said in OutsideAtMost — and the window said to be not wholly read.
                    var whole = new SectionReader(section) { Pos = c.EntriesAt };
                    AddEntries(ref whole, c.Entries, in accs, outside: true);
                    into.Widen(c.Min, c.Max);
                    into.Unreadable = true;
                }
            }
            return found;
        }
        finally
        {
            if (cuts is not null) ArrayPool<Cut>.Shared.Return(cuts);
        }
    }

    /// <summary>A block an edge cuts: where it is in the .trc, its range, and where its entries are in the section.</summary>
    private readonly record struct Cut(long Offset, long Min, long Max, int EntriesAt, uint Entries, uint Spans);

    // ── The body ────────────────────────────────────────────────────────────────

    private struct BodyEntry
    {
        public int  NameAt, NameLen;
        public uint Spans, Errors;
        public long MinDur, MaxDur;
        public int  BucketsAt;
    }

    /// <summary>
    /// Scratch for a parsed body's services, <paramref name="slots"/> being their count or a multiple
    /// of it. That count is <see cref="TryParseBody"/>'s, which refuses one the body's own bytes could
    /// not hold, and the body is at most <see cref="MaxBodyBytes"/>. Every rent sized by it goes
    /// through here, so the claim is made once (<c>FileBoundsConventionTests.ExemptSite</c>).
    /// </summary>
    private static T[] RentPerService<T>(int slots) => ArrayPool<T>.Shared.Rent(Math.Max(1, slots));

    /// <summary>
    /// Reads and parses <c>[0, bodyLen)</c>; on failure returns nothing it rented. With
    /// <paramref name="exactEnd"/> the last entry must end exactly at <paramref name="bodyLen"/> — where
    /// the tail says the section starts; without it trailing bytes are left alone, as every release
    /// before format 2 left them.
    /// </summary>
    private static bool TryLoadBody(
        SafeFileHandle h, long bodyLen, bool exactEnd, out byte[]? body, out BodyEntry[]? entries, out int count)
    {
        body    = null;
        entries = null;
        count   = 0;
        if (bodyLen < BodyHeadBytes || bodyLen > MaxBodyBytes) return false;

        byte[] buf = ArrayPool<byte>.Shared.Rent((int)bodyLen);
        if (!ReadFully(h, buf.AsSpan(0, (int)bodyLen), 0)
            || !TryParseBody(buf.AsSpan(0, (int)bodyLen), exactEnd, out entries, out count))
        {
            ArrayPool<byte>.Shared.Return(buf);
            count = 0;
            return false;
        }
        body = buf;
        return true;
    }

    private static bool TryParseBody(ReadOnlySpan<byte> body, bool exactEnd, out BodyEntry[]? entries, out int count)
    {
        entries = null;
        count   = 0;
        if (BinaryPrimitives.ReadUInt32LittleEndian(body) != Magic) return false;
        uint declared = BinaryPrimitives.ReadUInt32LittleEndian(body[6..]);
        if (!FileBounds.CountFits(declared, body.Length - BodyHeadBytes, MinBodyEntry)) return false;

        var parsed = ArrayPool<BodyEntry>.Shared.Rent((int)declared);
        int pos = BodyHeadBytes;
        for (int i = 0; i < (int)declared; i++)
        {
            if (body.Length - pos < 2) return Refuse(parsed);
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(body[pos..]);
            pos += 2;
            if (body.Length - pos < nameLen + BodyFixedBytes) return Refuse(parsed);

            ref var e = ref parsed[i];
            e.NameAt   = pos;
            e.NameLen  = nameLen;
            pos       += nameLen;
            e.Spans    = BinaryPrimitives.ReadUInt32LittleEndian(body[pos..]);
            e.Errors   = BinaryPrimitives.ReadUInt32LittleEndian(body[(pos + 4)..]);
            e.MinDur   = BinaryPrimitives.ReadInt64LittleEndian(body[(pos + 8)..]);
            e.MaxDur   = BinaryPrimitives.ReadInt64LittleEndian(body[(pos + 16)..]);
            e.BucketsAt = pos + 24;
            pos       += BodyFixedBytes;

            // What no writer of this file could have written: more errors than spans, a histogram
            // that is not one bucket per span.
            ulong inBuckets = 0;
            for (int b = 0; b < B; b++)
                inBuckets += BinaryPrimitives.ReadUInt32LittleEndian(body[(e.BucketsAt + 4 * b)..]);
            if (e.Errors > e.Spans || inBuckets != e.Spans) return Refuse(parsed);
        }
        if (exactEnd && pos != body.Length) return Refuse(parsed);

        entries = parsed;
        count   = (int)declared;
        return true;

        static bool Refuse(BodyEntry[] rented)
        {
            ArrayPool<BodyEntry>.Shared.Return(rented);
            return false;
        }
    }

    /// <summary>
    /// The body's services as the window's accumulators, by the entry's index, each resolved by its
    /// name only when it first counts a span — so a service none of whose spans is counted is not in
    /// the answer, and its spelling names no entry. <paramref name="accs"/> is rented and cleared; the
    /// caller returns it.
    /// </summary>
    private readonly struct Accumulators(byte[] body, BodyEntry[] entries, WindowStats.Acc?[] accs, WindowStats into)
    {
        public WindowStats Into => into;

        public WindowStats.Acc For(int entry) => accs[entry] ?? Resolve(entry);

        private WindowStats.Acc Resolve(int entry)
        {
            var     utf8   = body.AsSpan(entries[entry].NameAt, entries[entry].NameLen);
            int     max    = Encoding.UTF8.GetMaxCharCount(utf8.Length);
            char[]? rented = null;
            Span<char> chars = max <= 256 ? stackalloc char[256] : (rented = ArrayPool<char>.Shared.Rent(max));
            try     { return accs[entry] = into.For(chars[..Encoding.UTF8.GetChars(utf8, chars)]); }
            finally { if (rented is not null) ArrayPool<char>.Shared.Return(rented); }
        }
    }

    private static void AddBody(
        BodyEntry[] entries, byte[] body, int count, in Accumulators accs, Int128[]? sums, bool outside)
    {
        var into = accs.Into;
        for (int i = 0; i < count; i++)
        {
            ref readonly var e = ref entries[i];
            if (e.Spans == 0) continue;   // nothing of it to count, and no spelling to give
            var a = accs.For(i);
            a.Spans  += e.Spans;
            a.Errors += e.Errors;
            if (e.MinDur < a.MinDur) a.MinDur = e.MinDur;
            if (e.MaxDur > a.MaxDur) a.MaxDur = e.MaxDur;
            var buckets = body.AsSpan(e.BucketsAt, 4 * B);
            for (int b = 0; b < B; b++) a.Buckets[b] += BinaryPrimitives.ReadUInt32LittleEndian(buckets[(4 * b)..]);
            if (sums is not null) a.DurSum += sums[i];
            else                  a.SumUnknown = true;
            if (outside)
            {
                a.Outside         += e.Spans;
                into.OutsideAtMost += e.Spans;
            }
        }
    }

    // ── The section ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The section's head — its range, the per-service sums and the block count — under its checksum,
    /// which is all that stands behind the range and the sums of a segment read whole inside the
    /// window. Checked besides for what no writer produces (a sum outside <c>[spans × min, spans ×
    /// max]</c>, a block count the bytes left cannot hold) before anything is sized by it.
    /// </summary>
    private static bool TryReadSectionHead(
        SafeFileHandle h, long sectionAt, long len, BodyEntry[] entries, int count, Int128[] sums,
        out long min, out long max, out long blocksAt, out uint blockCount)
    {
        min = max = blocksAt = 0;
        blockCount = 0;
        long headLen = SectionHeadBytes + (long)SumBytes * count + 4 + CrcBytes;
        if (!FileBounds.LengthFits(headLen, len - TailBytes - CrcBytes - sectionAt)) return false;

        byte[] buf = ArrayPool<byte>.Shared.Rent((int)headLen);
        try
        {
            var head = buf.AsSpan(0, (int)headLen);
            if (!ReadFully(h, head, sectionAt)) return false;
            if (Crc32c.Append(0, head[..^CrcBytes]) != BinaryPrimitives.ReadUInt32LittleEndian(head[^CrcBytes..]))
                return false;
            if (BinaryPrimitives.ReadUInt32LittleEndian(head) != SectionMagic) return false;
            min = BinaryPrimitives.ReadInt64LittleEndian(head[4..]);
            max = BinaryPrimitives.ReadInt64LittleEndian(head[12..]);
            if (min > max) return false;

            for (int i = 0; i < count; i++)
            {
                var p   = head.Slice(SectionHeadBytes + SumBytes * i, SumBytes);
                var sum = new Int128(unchecked((ulong)BinaryPrimitives.ReadInt64LittleEndian(p[8..])),
                                     BinaryPrimitives.ReadUInt64LittleEndian(p));
                ref readonly var e = ref entries[i];
                if (sum < (Int128)e.MinDur * e.Spans || sum > (Int128)e.MaxDur * e.Spans) return false;
                sums[i] = sum;
            }

            blockCount = BinaryPrimitives.ReadUInt32LittleEndian(head[^(4 + CrcBytes)..]);
            blocksAt   = sectionAt + headLen;
            long blocksLen = len - TailBytes - CrcBytes - blocksAt;
            return count == 0
                ? blockCount == 0
                : blockCount >= 1 && FileBounds.CountFits(blockCount, blocksLen, MinBlockBytes);
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    /// <summary>
    /// Walks the whole section without applying any of it, and passes it only if every byte is where
    /// the format puts it and, per service, the blocks add up to the body: spans, errors, every
    /// bucket and the duration sum. A section that fails is read as no section.
    /// </summary>
    private static bool ValidateBlocks(
        ReadOnlySpan<byte> section, uint blockCount, byte[] body, BodyEntry[] entries, int count, Int128[] sums,
        long secMin, long secMax)
    {
        if (!FileBounds.CountFits(blockCount, section.Length, MinBlockBytes)) return false;

        // Per service: spans, errors, B buckets — and the sums and the "seen in this block" stamps.
        int      stride  = 2 + B;
        uint[]   totals  = RentPerService<uint>(count * stride);
        Int128[] summed  = RentPerService<Int128>(count);
        uint[]   stamps  = RentPerService<uint>(count);
        try
        {
            totals.AsSpan(0, count * stride).Clear();
            summed.AsSpan(0, count).Clear();
            stamps.AsSpan(0, count).Clear();

            Span<uint> buckets = stackalloc uint[B];
            var  r = new SectionReader(section);
            long lastOffset = FirstBlockOffset - 1;
            for (uint b = 0; b < blockCount; b++)
            {
                if (!r.TryInt64(out long offset) || !r.TryInt64(out long min) || !r.TryInt64(out long max)
                    || !r.TryVarUInt32(out uint n))
                    return false;
                if (offset <= lastOffset || min > max || min < secMin || max > secMax || n == 0 || n > (uint)count)
                    return false;
                lastOffset = offset;

                for (uint k = 0; k < n; k++)
                {
                    if (!TryReadEntry(ref r, buckets, out var e)) return false;
                    if (e.Service >= (uint)count || stamps[e.Service] == b + 1) return false;   // one entry a service a block
                    stamps[e.Service] = b + 1;

                    var t = totals.AsSpan((int)e.Service * stride, stride);
                    if (t[0] + (ulong)e.Count > entries[e.Service].Spans) return false;        // past the body: stops overflow too
                    t[0] += e.Count;
                    t[1] += e.Errors;
                    for (int x = 0; x < B; x++) t[2 + x] += buckets[x];
                    summed[e.Service] += e.DurSum;
                }
            }
            if (!r.AtEnd) return false;

            for (int s = 0; s < count; s++)
            {
                ref readonly var e = ref entries[s];
                var t = totals.AsSpan(s * stride, stride);
                if (t[0] != e.Spans || t[1] != e.Errors || summed[s] != sums[s]) return false;
                var bodyBuckets = body.AsSpan(e.BucketsAt, 4 * B);
                for (int x = 0; x < B; x++)
                    if (t[2 + x] != BinaryPrimitives.ReadUInt32LittleEndian(bodyBuckets[(4 * x)..])) return false;
            }
            return true;
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(totals);
            ArrayPool<Int128>.Shared.Return(summed);
            ArrayPool<uint>.Shared.Return(stamps);
        }
    }

    private struct Entry
    {
        public uint   Service, Count, Errors;
        public long   MinDur, MaxDur;
        public Int128 DurSum;
    }

    /// <summary>
    /// One block entry, its bucket counts into <paramref name="buckets"/> (zero where the mask has no
    /// bit). False on anything no writer produces: no spans, more errors than spans, a duration range
    /// upside down, a sum outside it, a mask with a bit past the last bucket, a bucket the mask names
    /// with nothing in it, buckets that do not add up to the count.
    /// </summary>
    private static bool TryReadEntry(ref SectionReader r, scoped Span<uint> buckets, out Entry e)
    {
        e = default;
        if (!r.TryVarUInt32(out e.Service) || !r.TryVarUInt32(out e.Count) || !r.TryVarUInt32(out e.Errors)
            || !r.TryZigZag64(out e.MinDur) || !r.TryZigZag64(out e.MaxDur) || !r.TryZigZag128(out e.DurSum)
            || !r.TryMask(out uint mask))
            return false;
        if (mask == 0 || (mask >> B) != 0) return false;

        ulong inBuckets = 0;
        for (int b = 0; b < B; b++)
        {
            if ((mask & (1u << b)) == 0) { buckets[b] = 0; continue; }
            if (!r.TryVarUInt32(out uint c) || c == 0) return false;
            buckets[b] = c;
            inBuckets += c;
        }
        return e.Count != 0 && inBuckets == e.Count && e.Errors <= e.Count && e.MinDur <= e.MaxDur
            && e.DurSum >= (Int128)e.MinDur * e.Count && e.DurSum <= (Int128)e.MaxDur * e.Count;
    }

    /// <summary>A validated block's entries, added — whole, and as possibly outside the window when <paramref name="outside"/>.</summary>
    private static void AddEntries(ref SectionReader r, uint n, in Accumulators accs, bool outside)
    {
        var into = accs.Into;
        Span<uint> buckets = stackalloc uint[B];
        for (uint k = 0; k < n; k++)
        {
            TryReadEntry(ref r, buckets, out var e);   // validated: it reads, and holds a span at least
            var a = accs.For((int)e.Service);
            a.Spans  += e.Count;
            a.Errors += e.Errors;
            if (e.MinDur < a.MinDur) a.MinDur = e.MinDur;
            if (e.MaxDur > a.MaxDur) a.MaxDur = e.MaxDur;
            a.DurSum += e.DurSum;
            for (int b = 0; b < B; b++) a.Buckets[b] += buckets[b];
            if (outside)
            {
                a.Outside          += e.Count;
                into.OutsideAtMost += e.Count;
            }
        }
    }

    private static void SkipEntries(ref SectionReader r, uint n, out uint spans)
    {
        Span<uint> buckets = stackalloc uint[B];
        spans = 0;
        for (uint k = 0; k < n; k++)
        {
            TryReadEntry(ref r, buckets, out var e);   // validated: it reads
            spans += e.Count;
        }
    }

    // ── Bytes ───────────────────────────────────────────────────────────────────

    private static bool ReadFully(SafeFileHandle h, Span<byte> into, long offset)
    {
        while (!into.IsEmpty)
        {
            int n = RandomAccess.Read(h, into, offset);
            if (n <= 0) return false;
            into    = into[n..];
            offset += n;
        }
        return true;
    }

    /// <summary>A cursor over section bytes in which every read says whether its bytes were there.</summary>
    private ref struct SectionReader(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> _b = bytes;
        public int Pos;

        public readonly bool AtEnd => Pos == _b.Length;

        public bool TryInt64(out long v)
        {
            if (_b.Length - Pos < 8) { v = 0; return false; }
            v = BinaryPrimitives.ReadInt64LittleEndian(_b[Pos..]);
            Pos += 8;
            return true;
        }

        public bool TryMask(out uint mask)
        {
            if (_b.Length - Pos < 3) { mask = 0; return false; }
            mask = _b[Pos] | (uint)_b[Pos + 1] << 8 | (uint)_b[Pos + 2] << 16;
            Pos += 3;
            return true;
        }

        public bool TryVarUInt32(out uint v)
        {
            v = 0;
            for (int shift = 0; shift < 35; shift += 7)
            {
                if (Pos >= _b.Length) return false;
                byte x = _b[Pos++];
                if (shift == 28 && x > 0x0F) return false;    // the fifth byte carries the top four bits only
                v |= (uint)(x & 0x7F) << shift;
                if (x < 0x80) return true;
            }
            return false;
        }

        public bool TryZigZag64(out long v)
        {
            v = 0;
            ulong z = 0;
            for (int shift = 0; shift < 70; shift += 7)
            {
                if (Pos >= _b.Length) return false;
                byte x = _b[Pos++];
                if (shift == 63 && x > 0x01) return false;    // the tenth byte carries the top bit only
                z |= (ulong)(x & 0x7F) << shift;
                if (x < 0x80)
                {
                    v = (long)(z >> 1) ^ -(long)(z & 1);
                    return true;
                }
            }
            return false;
        }

        public bool TryZigZag128(out Int128 v)
        {
            v = 0;
            UInt128 z = UInt128.Zero;
            for (int shift = 0; shift < 133; shift += 7)
            {
                if (Pos >= _b.Length) return false;
                byte x = _b[Pos++];
                if (shift == 126 && x > 0x03) return false;   // the nineteenth byte carries the top two bits only
                z |= (UInt128)(x & 0x7F) << shift;
                if (x < 0x80)
                {
                    v = unchecked((Int128)(z >> 1)) ^ -unchecked((Int128)(z & UInt128.One));
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>A growable rented byte buffer — the section as the blocks close.</summary>
    private sealed class RentedBytes : IDisposable
    {
        private byte[] _buf = ArrayPool<byte>.Shared.Rent(4096);
        private int    _len;

        public ReadOnlySpan<byte> Written => _buf.AsSpan(0, _len);

        private Span<byte> Take(int n)
        {
            if (_buf.Length - _len < n)
            {
                var next = ArrayPool<byte>.Shared.Rent(Math.Max(_len + n, _buf.Length * 2));
                _buf.AsSpan(0, _len).CopyTo(next);
                ArrayPool<byte>.Shared.Return(_buf);
                _buf = next;
            }
            var span = _buf.AsSpan(_len, n);
            _len += n;
            return span;
        }

        public void Int64(long v) => BinaryPrimitives.WriteInt64LittleEndian(Take(8), v);

        public void Mask(uint m)
        {
            var s = Take(3);
            s[0] = (byte)m;
            s[1] = (byte)(m >> 8);
            s[2] = (byte)(m >> 16);
        }

        public void VarUInt(ulong v)
        {
            Span<byte> tmp = stackalloc byte[10];
            int i = 0;
            while (v >= 0x80) { tmp[i++] = (byte)(v | 0x80); v >>= 7; }
            tmp[i++] = (byte)v;
            tmp[..i].CopyTo(Take(i));
        }

        public void ZigZag(long v) => VarUInt((ulong)((v << 1) ^ (v >> 63)));

        public void ZigZag(Int128 v)
        {
            UInt128 z = unchecked((UInt128)((v << 1) ^ (v >> 127)));
            Span<byte> tmp = stackalloc byte[19];
            int i = 0;
            while (z >= (UInt128)0x80u) { tmp[i++] = (byte)((ulong)(z & (UInt128)0x7Fu) | 0x80); z >>= 7; }
            tmp[i++] = (byte)(ulong)z;
            tmp[..i].CopyTo(Take(i));
        }

        public void Dispose()
        {
            if (_buf.Length == 0) return;
            ArrayPool<byte>.Shared.Return(_buf);
            _buf = [];
            _len = 0;
        }
    }
}
