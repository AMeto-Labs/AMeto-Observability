using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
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
///             blockCount uint32 | blocksLength int64 (the blocks' bytes) | bodyCrc uint32 (CRC-32C of the body's bytes)
///             headCrc uint32 (CRC-32C of the head's bytes before it)
///     blocks: blocksLength bytes — per block of the .trc, in file order:
///               fileOffset int64 | minStart int64 | maxStart int64 | entryCount varint
///               per service with spans in the block:
///                 svcIdx varint | count varint | errors varint | minDur zigzag | maxDur zigzag |
///                 durSum zigzag (128-bit) | bucketMask 3 bytes (bit b = bucket b) | per set bit: count varint
///             blocksCrc uint32 (CRC-32C of the blocks' bytes), right after them
///     [anything between blocksCrc and the tail — nothing, as this release writes it — is a later
///      release's: this one neither parses it nor trusts it]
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
/// <para><b>WHAT A READER TRUSTS — BY WHO WROTE THE FILE.</b> The body's version word says, and the
/// tail's magic. A file this release writes — version 2, or "RDT2" at its end — must pass ALL that
/// this release put in it: the tail; the body ending exactly where the tail says the section starts;
/// the section's head under its own checksum; the body under the checksum the head keeps of it; sums,
/// a block count and a blocks' length the bytes can hold; and, when the blocks are read, their
/// checksum, right after their length, and a walk of them that adds up to the body — per service the
/// spans, errors, buckets, sums and shortest and longest durations — and ends exactly on that length,
/// nothing of them applied before that is known. A file that fails any of it is no answer — read as
/// a missing one (<see cref="Condition.Missing"/>): unreadable, nothing of it counted, rebuilt first.
/// It is never read as an older release's file instead — a format-2 body whose service count lost a
/// bit would read, leniently, as a shorter body of the same file. Only version 1, what every release
/// before format 2 wrote, with no sum to check, is trusted without one, as those releases trusted it:
/// checked for what it could not have been written as, counted whole across an edge and said, and
/// rebuilt. Any other version is not trusted at all, and rebuilt: a rollback's promise is that an
/// older release reads this one's files, not that this release reads a later one's. A rebuild's own
/// file is read back the same way before it takes the old one's place (<see cref="Verifies"/>).
/// The checksums are what stands behind a block's RANGE: no total can tell a block whose range was
/// torn from one that was written so, and the range decides whether a block is counted, skipped or
/// cut. A block an edge cuts is held besides, before any of its spans is added, to what its own
/// section entries say of it, service by service (<see cref="CutProof"/>): one whose spans come to
/// anything else is counted whole from the section, said, and the window unreadable. Its sidecar is
/// NOT rebuilt: one that passed all of the above is what the writer wrote from this segment's spans,
/// so what has changed since is the <c>.trc</c>, and a rebuild from it would describe the changed
/// spans and call them exact (<c>TraceStorageEngine.SettleChangedSegment</c>).</para>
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
    /// <summary>What closes the head before its own checksum: blockCount, blocksLength, bodyCrc.</summary>
    private const int HeadCloseBytes   = 4 + 8 + CrcBytes;
    /// <summary>A section of no service and no block: its head (no sums; blockCount, blocksLength, bodyCrc, headCrc) and blocksCrc.</summary>
    private const int MinSectionBytes  = SectionHeadBytes + HeadCloseBytes + CrcBytes + CrcBytes;

    /// <summary>
    /// Blocks an edge cuts that one read of a window decompresses, over every segment it reaches.
    /// Past it a cut block is counted whole from its section entries and SAID — its spans possibly
    /// outside, the covered window widened to it — not decompressed. A window's two edges cut one
    /// block in each segment they fall in, and segments rarely overlap by more than a few; what this
    /// bounds is a store where they do — every segment holding a span with a start far in the future
    /// reaches past "now", and the block holding it is cut by every recent window, to add nothing.
    /// About a millisecond a block of ordinary spans (TraceWindowStatsTests prints it).
    /// </summary>
    internal const int MaxCutBlocksPerRead = 16;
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
        /// but for the version: <c>TraceFlushProbe</c> holds that to the byte. It is built in memory
        /// first, for the checksum the head keeps of it (a few hundred bytes: 140 B a service).
        /// </summary>
        public void WriteTo(string path)
        {
            if (_services.Count == 0) return;
            if (_blockOffset >= 0) throw new InvalidOperationException("A stats block is still open.");

            using var body = new RentedBytes();
            body.UInt32(Magic);
            body.UInt16(Version);
            body.UInt32((uint)_services.Count);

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
                    body.UInt16((ushort)n);
                    body.Bytes(name.AsSpan(0, n));
                    body.UInt32(s.Spans);
                    body.UInt32(s.Errors);
                    body.Int64(s.MinDur == long.MaxValue ? 0L : s.MinDur);
                    body.Int64(s.MaxDur == long.MinValue ? 0L : s.MaxDur);
                    foreach (var c in s.Buckets) body.UInt32(c);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(name); }

            // The head, built whole to be checksummed: 20 B, 16 B a service, the block count, the
            // blocks' length, the body's checksum — then its own.
            int    headLen = SectionHeadBytes + SumBytes * _services.Count + HeadCloseBytes;
            byte[] head    = ArrayPool<byte>.Shared.Rent(headLen + CrcBytes);
            try
            {
                var h = head.AsSpan(0, headLen + CrcBytes);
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
                BinaryPrimitives.WriteInt64LittleEndian(h[(at + 4)..], _blocks.Written.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(h[(at + 12)..], Crc32c.Append(0, body.Written));
                BinaryPrimitives.WriteUInt32LittleEndian(h[headLen..], Crc32c.Append(0, h[..headLen]));

                Span<byte> close = stackalloc byte[CrcBytes + TailBytes];
                BinaryPrimitives.WriteUInt32LittleEndian(close, Crc32c.Append(0, _blocks.Written));
                BinaryPrimitives.WriteInt64LittleEndian(close[CrcBytes..], body.Written.Length);   // where the section starts
                BinaryPrimitives.WriteUInt32LittleEndian(close[(CrcBytes + 8)..], TailMagic);

                // Create (not CreateNew): a temp name may carry the residue of a flush that died.
                using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
                fs.Write(body.Written);
                fs.Write(h);
                fs.Write(_blocks.Written);
                fs.Write(close);
                fs.Flush(flushToDisk: true);   // durable before the caller renames it into place
            }
            finally { ArrayPool<byte>.Shared.Return(head); }
        }

        public void Dispose() => _blocks.Dispose();

        /// <summary>
        /// A name's length as the body's <c>uint16</c> can carry it: the whole name, or — past 65 535
        /// bytes — the longest prefix that ends on a whole character. The writer before format 2 wrote
        /// the length modulo 65 536 and then every byte, a body no reader could walk past.
        /// </summary>
        internal static int FitName(ReadOnlySpan<byte> utf8)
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

        /// <summary>Blocks an edge cuts this read may still decompress (<see cref="MaxCutBlocksPerRead"/>).</summary>
        public int CutBlocksLeft = MaxCutBlocksPerRead;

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
        /// <summary>Read as written: a sidecar this release writes, that passed all it put in it.</summary>
        Sound,

        /// <summary>
        /// Inside the window, counted from the body alone — a sidecar a release before format 2 wrote
        /// (version 1): exact, without duration sums. A rebuild from the segment's spans gives it the
        /// section a later edge needs.
        /// </summary>
        Stale,

        /// <summary>
        /// Across an edge, counted whole from the body: a version-1 sidecar, with no section to cut by
        /// and no duration sums — or a v2 segment's, whose spans this build does not walk by block.
        /// Every span said in <c>OutsideAtMost</c>. A rebuild gives a v3 segment the section, and a
        /// later read its blocks.
        /// </summary>
        CountedWhole,

        /// <summary>
        /// Nothing counted: absent — or there and no answer: not a sidecar, a version this release
        /// does not know, a version-1 body that will not read, or a file this release writes that
        /// fails any of what it put in it. Unreadable; rebuilt first — unless the segment has left
        /// the cold tier since the snapshot (a handover).
        /// </summary>
        Missing,

        /// <summary>
        /// The sidecar passed, and a block an edge cuts holds spans its own section entries do not
        /// describe (<see cref="CutProof"/>): that block counted whole from its entries, said, the
        /// window unreadable. The segment's <c>.trc</c> has changed since its sidecar was written from
        /// it: the segment is settled, its sidecar kept and not rebuilt.
        /// </summary>
        Disagrees,

        /// <summary>
        /// The sidecar read, but the <c>.trc</c> was not there for a block an edge cuts: the block was
        /// counted whole from the section and the window said unreadable. Retired under the read (a
        /// handover) or lost — the snapshot tells which.
        /// </summary>
        Gone,

        /// <summary>
        /// Not opened or not read for a reason that is not the file's — a lock, a sharing violation:
        /// the sidecar, or the <c>.trc</c> for a block an edge cuts (on Windows a file whose deletion is
        /// under way answers so). Unreadable for this read; nothing to rebuild. Retired under the read
        /// (a handover) or held — the snapshot tells which.
        /// </summary>
        Unreachable,
    }

    /// <summary>
    /// Test seam: called with the sidecar's path once it is open, before a byte of it is read — so a
    /// test can fail the read as a disk does, on any OS. Process-wide, like the reader's other seams;
    /// null in production.
    /// </summary>
    internal static Action<string>? _afterSidecarOpenForTest;

    /// <summary>
    /// Adds what <paramref name="seg"/> holds of <c>[fromNano, toNano]</c> (by span start, inclusive)
    /// to <paramref name="into"/>: from the body when the segment is inside the window; block by block
    /// across an edge, with the cut block counted from its spans once they are proven to be the ones
    /// its entries describe; the whole body, said in <c>OutsideAtMost</c>, when there is no section
    /// to cut by. Nothing is added from a sidecar before all of what is added has been read and
    /// checked.
    /// </summary>
    internal static Condition AddWindow(SpanSegmentInfo seg, long fromNano, long toNano, WindowStats into, CancellationToken ct)
    {
        string path = Path.ChangeExtension(seg.FilePath, ".stats");
        SafeFileHandle handle;
        try
        {
            // DELETE SHARED, so a merge or retention can delete the segment's files while this read
            // holds the sidecar. Not so that a rebuild can rename a new one over it: on Windows that
            // rename is refused while any handle is open, delete shared or not — the rebuild tries
            // again (PublishRebuiltSidecar), and this read closes the handle as soon as it has the
            // sidecar's bytes, before it reads a block of the .trc.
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
            try
            {
                _afterSidecarOpenForTest?.Invoke(path);
                return AddWindowCore(handle, seg, fromNano, toNano, into, ct);
            }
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

        // ── Who wrote it: the body's version word, and this release's tail ─────
        if (!TryReadWho(h, len, out ushort version, out bool tailed, out long sectionAt))
        {
            into.Unreadable = true;
            return Condition.Missing;                     // no sidecar at all
        }
        if (version != Version && !tailed)
        {
            // Version 1 is what every release before format 2 wrote, with no sum to check: trusted as
            // those releases trusted it. Any other is a later release's, or no release's: not trusted.
            if (version == 1) return AddVersion1(h, seg, len, fromNano, toNano, into);
            into.Unreadable = true;
            return Condition.Missing;
        }

        // ── A file this release writes — by its version or by its tail — passes all of it ──
        //
        // Never read as an older release's instead: a body whose service count lost a bit would read,
        // leniently, as a shorter body of the same file — a service gone, and the answer "exact".
        if (version != Version || !tailed || !SectionAtFits(sectionAt, len))
        {
            into.Unreadable = true;
            return Condition.Missing;
        }

        byte[]?             body    = null;
        BodyEntry[]?        entries = null;
        WindowStats.Acc?[]? accs    = null;
        Int128[]?           sums    = null;
        byte[]?             blocks  = null;
        try
        {
            if (!TryLoadBody(h, sectionAt, exactEnd: true, out body, out entries, out int count))
            {
                into.Unreadable = true;
                return Condition.Missing;
            }
            sums = RentPerService<Int128>(count);
            if (!TryReadSectionHead(h, sectionAt, len, body!.AsSpan(0, (int)sectionAt), entries!, count, sums, out var head))
            {
                into.Unreadable = true;
                return Condition.Missing;
            }

            // The section's own range: written from the spans, where the header's is believed as
            // written (see SpanSegmentInfo.HeaderRangeSuspect).
            if (head.Max < fromNano || head.Min > toNano) return Condition.Sound;

            accs = RentPerService<WindowStats.Acc?>(count);
            accs.AsSpan(0, count).Clear();
            var services = new Accumulators(body!, entries!, accs, into);

            // ── Inside the window: the body is the answer, with its sums ────────
            //
            // FROM THE SIDECAR ALONE — the .trc is not opened, here or for a version-1 sidecar inside
            // the window. A .trc gone from under a listed segment is not noticed by window statistics:
            // this path has no MeetMissingSegmentFile, and the segment's spans are counted, as exact,
            // from the sidecar written from them — until a read that opens the .trc (a search, a trace
            // by id, a window read whose edge cuts a block of it) meets it missing and takes the
            // segment out of the snapshot, after which its windows say "unreadable". A merge does not:
            // it skips a source it cannot open and keeps it listed.
            if (head.Min >= fromNano && head.Max <= toNano)
            {
                AddBody(entries!, body, count, in services, sums, outside: false);
                return Condition.Sound;
            }

            // ── Across an edge of a v2 segment: its spans are maps, not walked by block here ──
            if (seg.FormatVersion < 3)
            {
                AddBody(entries!, body, count, in services, sums, outside: true);
                into.Widen(head.Min, head.Max);
                return Condition.CountedWhole;
            }

            // ── Across an edge, block by block — every block checked before one is applied ──
            if (!TryReadBlocks(h, in head, body, entries!, count, sums, out blocks))
            {
                into.Unreadable = true;
                return Condition.Missing;
            }

            // Every byte of the sidecar this read needs is in memory now: closed before a block of the
            // .trc is read, because a rebuild renaming a new sidecar over this one is refused on
            // Windows for as long as any handle is open.
            h.Dispose();
            return AddBlocks(seg, blocks!.AsSpan(0, (int)head.BlocksLength), head.BlockCount, body, entries!, in services, ct);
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
    /// A version-1 sidecar — what every release before format 2 wrote — read as those releases read
    /// it: the body, trailing bytes left alone, no sum to check it by. Inside the window it is exact
    /// without duration sums; across an edge it is counted whole and said. Either way it is rebuilt.
    /// </summary>
    private static Condition AddVersion1(
        SafeFileHandle h, SpanSegmentInfo seg, long len, long fromNano, long toNano, WindowStats into)
    {
        if (!TryLoadBody(h, len, exactEnd: false, out var body, out var entries, out int count))
        {
            into.Unreadable = true;
            return Condition.Missing;
        }
        WindowStats.Acc?[]? accs = null;
        try
        {
            // No range of its own: the header's, the one that put the segment in this read.
            long segMin = seg.MinStartNano, segMax = seg.MaxStartNano;
            if (segMax < fromNano || segMin > toNano) return Condition.Stale;

            accs = RentPerService<WindowStats.Acc?>(count);
            accs.AsSpan(0, count).Clear();
            var services = new Accumulators(body!, entries!, accs, into);
            if (segMin >= fromNano && segMax <= toNano)
            {
                AddBody(entries!, body!, count, in services, sums: null, outside: false);
                return Condition.Stale;
            }
            AddBody(entries!, body!, count, in services, sums: null, outside: true);
            into.Widen(segMin, segMax);
            return Condition.CountedWhole;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(body!);
            ArrayPool<BodyEntry>.Shared.Return(entries!);
            if (accs is not null) ArrayPool<WindowStats.Acc?>.Shared.Return(accs, clearArray: true);
        }
    }

    /// <summary>
    /// Whether the sidecar at <paramref name="path"/> — one a rebuild has just written — reads back as
    /// this release reads its own files: the tail, the body to the byte, the head and the body under
    /// their checksums, and every block, walked whole and adding up to the body. A rebuild that does
    /// not is not put in place. A fault reading it is the machine's, and thrown.
    /// </summary>
    internal static bool Verifies(string path)
    {
        using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        long len = RandomAccess.GetLength(h);
        if (!TryReadWho(h, len, out ushort version, out bool tailed, out long sectionAt)
            || version != Version || !tailed || !SectionAtFits(sectionAt, len))
            return false;

        byte[]?      body    = null;
        BodyEntry[]? entries = null;
        Int128[]?    sums    = null;
        byte[]?      blocks  = null;
        try
        {
            if (!TryLoadBody(h, sectionAt, exactEnd: true, out body, out entries, out int count)) return false;
            sums = RentPerService<Int128>(count);
            return TryReadSectionHead(h, sectionAt, len, body!.AsSpan(0, (int)sectionAt), entries!, count, sums, out var head)
                && TryReadBlocks(h, in head, body!, entries!, count, sums, out blocks);
        }
        finally
        {
            if (body    is not null) ArrayPool<byte>.Shared.Return(body);
            if (entries is not null) ArrayPool<BodyEntry>.Shared.Return(entries);
            if (sums    is not null) ArrayPool<Int128>.Shared.Return(sums);
            if (blocks  is not null) ArrayPool<byte>.Shared.Return(blocks);
        }
    }

    /// <summary>
    /// The body's magic and version word, and whether this release's tail ends the file — with the
    /// offset it gives, unchecked. False when the file is no sidecar at all.
    /// </summary>
    private static bool TryReadWho(SafeFileHandle h, long len, out ushort version, out bool tailed, out long sectionAt)
    {
        version   = 0;
        tailed    = false;
        sectionAt = -1;
        Span<byte> lead = stackalloc byte[BodyHeadBytes];
        if (len < BodyHeadBytes || !ReadFully(h, lead, 0) || BinaryPrimitives.ReadUInt32LittleEndian(lead) != Magic)
            return false;
        version = BinaryPrimitives.ReadUInt16LittleEndian(lead[4..]);

        if (len >= BodyHeadBytes + TailBytes)
        {
            Span<byte> tail = stackalloc byte[TailBytes];
            if (ReadFully(h, tail, len - TailBytes) && BinaryPrimitives.ReadUInt32LittleEndian(tail[8..]) == TailMagic)
            {
                tailed    = true;
                sectionAt = BinaryPrimitives.ReadInt64LittleEndian(tail);
            }
        }
        return true;
    }

    /// <summary>Whether a tail's section offset leaves room for a body head before it and the smallest section and the tail after it.</summary>
    private static bool SectionAtFits(long sectionAt, long len) =>
        sectionAt >= BodyHeadBytes && sectionAt <= len - TailBytes - MinSectionBytes;

    /// <summary>
    /// The blocks of the section: those inside the window from their entries, those an edge cuts from
    /// their spans — each held to its entries first. Called only on blocks <see cref="ValidateBlocks"/>
    /// has passed.
    /// </summary>
    /// <returns>
    /// <see cref="Condition.Disagrees"/> when a block an edge cuts held other spans than its entries
    /// say; <see cref="Condition.Gone"/> when one was wanted and the <c>.trc</c> was not there;
    /// <see cref="Condition.Sound"/> otherwise.
    /// </returns>
    private static Condition AddBlocks(
        SpanSegmentInfo seg, ReadOnlySpan<byte> section, uint blockCount, byte[] body, BodyEntry[] entries,
        in Accumulators accs, CancellationToken ct)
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

                if (max < fromNano || min > toNano) { SkipEntries(ref r, n); continue; }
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
                SkipEntries(ref r, n);
                cuts[cutCount++] = new Cut(offset, min, max, at, n);
            }
            if (cutCount == 0) return Condition.Sound;

            SafeFileHandle? trc = null;
            long trcLength = 0;
            bool found     = true, opened = false, disagrees = false, unreachable = false;
            try
            {
                for (int i = 0; i < cutCount; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    ref readonly var c = ref cuts![i];

                    // PAST THE READ'S BUDGET a cut block is not decompressed (MaxCutBlocksPerRead): it
                    // is counted whole from its entries and said — every span of it possibly outside,
                    // the covered window widened to it — but not unreadable: nothing of it is missing.
                    bool budgeted = into.CutBlocksLeft > 0;
                    if (budgeted)
                    {
                        into.CutBlocksLeft--;
                        if (!opened)
                        {
                            opened = true;
                            try
                            {
                                trc       = File.OpenHandle(seg.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                                trcLength = RandomAccess.GetLength(trc);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                trc?.Dispose();
                                trc         = null;
                                found       = ex is not (FileNotFoundException or DirectoryNotFoundException);
                                // NOT THE FILE'S: a lock, a sharing violation — a deletion under way among
                                // them. Said, so the walk asks whether the segment was retired under the
                                // read before it calls the window short.
                                unreachable = found;
                            }
                        }
                        if (trc is not null)
                        {
                            // HELD TO ITS ENTRIES FIRST: the block's spans are counted service by
                            // service, as the writer counted them, and only a block that comes to what
                            // its own entries say is counted from its spans. One that does not is
                            // counted whole from the entries, below, and its segment settled with its
                            // sidecar kept: the .trc is what changed.
                            var proof = new CutProof(section, c.EntriesAt, c.Entries, c.Min, c.Max, body, entries);
                            try
                            {
                                if (SpanReader.AddBlockWindow(trc, trcLength, c.Offset, ref proof, into, seg.FilePath)) continue;
                                disagrees = true;
                            }
                            catch (Exception ex) when (FileBounds.DescribesContent(ex) || ex is IOException or UnauthorizedAccessException)
                            {
                                // Falls through: nothing of the block was added (AddBlockWindow is all or nothing).
                            }
                            finally { proof.Dispose(); }
                        }
                    }

                    // Its entries whole — every span of it counted, the ones past the edge said in
                    // OutsideAtMost — and, when its spans were wanted and did not read or did not
                    // agree, the window said to be not wholly read.
                    var whole = new SectionReader(section) { Pos = c.EntriesAt };
                    AddEntries(ref whole, c.Entries, in accs, outside: true);
                    into.Widen(c.Min, c.Max);
                    if (budgeted) into.Unreadable = true;
                }
            }
            finally { trc?.Dispose(); }
            return disagrees   ? Condition.Disagrees
                 : !found      ? Condition.Gone
                 : unreachable ? Condition.Unreachable
                 :               Condition.Sound;
        }
        finally
        {
            if (cuts is not null) ArrayPool<Cut>.Shared.Return(cuts);
        }
    }

    /// <summary>A block an edge cuts: where it is in the .trc, its range, and where its entries are in the section.</summary>
    private readonly record struct Cut(long Offset, long Min, long Max, int EntriesAt, uint Entries);

    /// <summary>
    /// A block an edge cuts, held to its own section entries before any span of it is counted: what
    /// its spans come to, service by service — spans, errors, buckets, the duration sum, the shortest
    /// and the longest duration — and the range of their starts, against what the entries say, as
    /// the writer counted them. A service is its name as the writer wrote it: UTF-8, cut as
    /// <see cref="Builder.FitName"/> cuts it — so names the body cannot tell apart are one service
    /// here too, their entries added together. A span of a service no entry names, or any figure that
    /// differs, and the block is not the one the section describes.
    ///
    /// <para>Its arrays are rented and sized by the block's entry count, which
    /// <see cref="ValidateBlocks"/> has held to the body's services; <see cref="Dispose"/> returns
    /// them. Its services are found by binary search over their names, so a block of many services
    /// costs a few comparisons a span, not one per service.</para>
    /// </summary>
    internal struct CutProof : SpanReader.IScalarSpanSink, IDisposable
    {
        /// <summary>What a service's spans in the block come to: said by the entries, or counted from the spans.</summary>
        private struct Tally
        {
            public uint   Count, Errors;
            public long   Min, Max;
            public Int128 Sum;
        }

        private readonly byte[]      _body;
        private readonly BodyEntry[] _entries;
        private readonly long        _wantMin, _wantMax;
        /// <summary>The block's entries — the size of each half of the arrays below.</summary>
        private readonly int         _n;
        /// <summary>Services by name, <c>_n</c> at most.</summary>
        private int      _services;
        /// <summary>[_n, _n + _services): per service, in name order, a body entry that names it. The rest is the build's scratch.</summary>
        private int[]?   _ix;
        /// <summary>[0, _n): per service, what the entries say; [_n, 2·_n): what its spans came to.</summary>
        private Tally[]? _tally;
        /// <summary>The same two halves, <see cref="B"/> buckets a service.</summary>
        private uint[]?  _buckets;
        /// <summary>A span's service as the writer wrote it.</summary>
        private byte[]?  _name;
        private long     _min, _max;
        /// <summary>The service the previous span was of: a block's spans run in streaks of one.</summary>
        private int      _last;
        /// <summary>A span of a service no entry names.</summary>
        private bool     _stray;

        public CutProof(ReadOnlySpan<byte> section, int entriesAt, uint entryCount, long min, long max, byte[] body, BodyEntry[] entries)
        {
            _body    = body;
            _entries = entries;
            _wantMin = min;
            _wantMax = max;
            _n       = (int)entryCount;
            _min     = long.MaxValue;
            _max     = long.MinValue;
            _last    = -1;
            _ix      = RentPerService<int>(3 * _n);
            _tally   = RentPerService<Tally>(2 * _n);
            _buckets = RentPerService<uint>(2 * _n * B);
            _name    = ArrayPool<byte>.Shared.Rent(256);
            _tally.AsSpan(0, 2 * _n).Clear();
            _buckets.AsSpan(0, 2 * _n * B).Clear();

            // The entries, as read: entry k's service at _ix[k], its figures in the second half at
            // [_n + k] for now, its place in name order at _ix[2·_n + k].
            int n = _n;
            var svc   = _ix.AsSpan(0, n);
            var order = _ix.AsSpan(2 * n, n);
            var r     = new SectionReader(section) { Pos = entriesAt };
            Span<uint> buckets = stackalloc uint[B];
            for (int k = 0; k < n; k++)
            {
                TryReadEntry(ref r, buckets, out var e);   // validated: it reads, and holds a span at least
                svc[k]   = (int)e.Service;
                order[k] = k;
                _tally[n + k] = new Tally { Count = e.Count, Errors = e.Errors, Min = e.MinDur, Max = e.MaxDur, Sum = e.DurSum };
                buckets.CopyTo(_buckets.AsSpan((n + k) * B, B));
            }
            order.Sort(new ByName(body, entries, _ix));

            // One service per name, in name order: [_n + s] names it; [s] adds up its entries.
            int s = -1, prev = -1;
            for (int i = 0; i < n; i++)
            {
                int k = order[i];
                if (prev < 0 || !NameOf(svc[k]).SequenceEqual(NameOf(prev)))
                {
                    prev = svc[k];
                    _ix[n + ++s] = prev;
                    _tally[s] = new Tally { Min = long.MaxValue, Max = long.MinValue };
                }
                ref var said  = ref _tally[s];
                ref var entry = ref _tally[n + k];
                said.Count  += entry.Count;
                said.Errors += entry.Errors;
                said.Sum    += entry.Sum;
                if (entry.Min < said.Min) said.Min = entry.Min;
                if (entry.Max > said.Max) said.Max = entry.Max;
                var into = _buckets.AsSpan(s * B, B);
                var from = _buckets.AsSpan((n + k) * B, B);
                for (int b = 0; b < B; b++) into[b] += from[b];
            }
            _services = s + 1;

            // The second half, cleared for the spans.
            for (int t = 0; t < _services; t++) _tally[n + t] = new Tally { Min = long.MaxValue, Max = long.MinValue };
            _tally.AsSpan(n + _services, n - _services).Clear();
            _buckets.AsSpan(n * B, n * B).Clear();
        }

        public bool Wants(long startNano)
        {
            if (startNano < _min) _min = startNano;
            if (startNano > _max) _max = startNano;
            return true;
        }

        public void Span(long startNano, long durationNanos, ReadOnlySpan<char> service, SpanStatusCode status)
        {
            var name = AsWritten(service);
            int s = _last >= 0 && NameOf(_ix![_n + _last]).SequenceEqual(name) ? _last : Find(name);
            if (s < 0) { _stray = true; return; }
            _last = s;

            ref var came = ref _tally![_n + s];
            came.Count++;
            if (status == SpanStatusCode.Error) came.Errors++;
            if (durationNanos < came.Min) came.Min = durationNanos;
            if (durationNanos > came.Max) came.Max = durationNanos;
            came.Sum += durationNanos;
            _buckets![(_n + s) * B + HistogramBuckets.IndexOf(durationNanos)]++;
        }

        /// <summary>Whether the block's spans came to what its entries say, every figure of every service, and started where they say.</summary>
        public readonly bool Holds()
        {
            if (_stray || _min != _wantMin || _max != _wantMax) return false;
            for (int s = 0; s < _services; s++)
            {
                ref readonly var said = ref _tally![s];
                ref readonly var came = ref _tally[_n + s];
                if (came.Count != said.Count || came.Errors != said.Errors || came.Sum != said.Sum
                    || came.Min != said.Min || came.Max != said.Max)
                    return false;
                if (!_buckets.AsSpan(s * B, B).SequenceEqual(_buckets.AsSpan((_n + s) * B, B))) return false;
            }
            return true;
        }

        public void Dispose()
        {
            if (_ix      is not null) ArrayPool<int>.Shared.Return(_ix);
            if (_tally   is not null) ArrayPool<Tally>.Shared.Return(_tally);
            if (_buckets is not null) ArrayPool<uint>.Shared.Return(_buckets);
            if (_name    is not null) ArrayPool<byte>.Shared.Return(_name);
            _ix      = null;
            _tally   = null;
            _buckets = null;
            _name    = null;
        }

        private readonly ReadOnlySpan<byte> NameOf(int bodyEntry) =>
            _body.AsSpan(_entries[bodyEntry].NameAt, _entries[bodyEntry].NameLen);

        /// <summary>The service's UTF-8 bytes, cut as the writer cuts a name the body's 16-bit length cannot carry.</summary>
        private ReadOnlySpan<byte> AsWritten(ReadOnlySpan<char> service)
        {
            int max = Encoding.UTF8.GetMaxByteCount(service.Length);
            if (max > _name!.Length)
            {
                ArrayPool<byte>.Shared.Return(_name);
                _name = null;
                _name = ArrayPool<byte>.Shared.Rent(max);
            }
            int len = Encoding.UTF8.GetBytes(service, _name);
            return _name.AsSpan(0, Builder.FitName(_name.AsSpan(0, len)));
        }

        private readonly int Find(ReadOnlySpan<byte> name)
        {
            int lo = 0, hi = _services - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                int c   = NameOf(_ix![_n + mid]).SequenceCompareTo(name);
                if (c == 0) return mid;
                if (c < 0) lo = mid + 1;
                else       hi = mid - 1;
            }
            return -1;
        }

        /// <summary>Entries in the order of their services' names, as the writer wrote them.</summary>
        private readonly struct ByName(byte[] body, BodyEntry[] entries, int[] svc) : IComparer<int>
        {
            public int Compare(int a, int b) => Name(svc[a]).SequenceCompareTo(Name(svc[b]));

            private ReadOnlySpan<byte> Name(int e) => body.AsSpan(entries[e].NameAt, entries[e].NameLen);
        }
    }

    /// <summary>
    /// Test hook: the proof of block <paramref name="block"/> of the format-2 sidecar at
    /// <paramref name="path"/>, made as a read makes it — so a test can hand it spans of its own and
    /// ask whether they are the block's. The sidecar must pass; what it rents is left to the GC.
    /// </summary>
    internal static CutProof CutProofForTest(string path, int block)
    {
        using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        long len = RandomAccess.GetLength(h);
        if (!TryReadWho(h, len, out ushort version, out bool tailed, out long sectionAt)
            || version != Version || !tailed || !SectionAtFits(sectionAt, len)
            || !TryLoadBody(h, sectionAt, exactEnd: true, out var body, out var entries, out int count))
            throw new InvalidDataException($"{path} is not a format-2 sidecar that passes");
        var sums = new Int128[Math.Max(1, count)];
        if (!TryReadSectionHead(h, sectionAt, len, body!.AsSpan(0, (int)sectionAt), entries!, count, sums, out var head)
            || !TryReadBlocks(h, in head, body!, entries!, count, sums, out var blocks))
            throw new InvalidDataException($"{path} is not a format-2 sidecar that passes");

        var section = blocks!.AsSpan(0, (int)head.BlocksLength);
        var r       = new SectionReader(section);
        for (int b = 0; b < (int)head.BlockCount; b++)
        {
            r.TryInt64(out _);
            r.TryInt64(out long min);
            r.TryInt64(out long max);
            r.TryVarUInt32(out uint n);
            if (b == block) return new CutProof(section, r.Pos, n, min, max, body, entries!);
            SkipEntries(ref r, n);
        }
        throw new ArgumentOutOfRangeException(nameof(block), block, $"{path} has {head.BlockCount} blocks");
    }

    // ── The body ────────────────────────────────────────────────────────────────

    internal struct BodyEntry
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
        SafeFileHandle h, long bodyLen, bool exactEnd,
        [NotNullWhen(true)] out byte[]? body, [NotNullWhen(true)] out BodyEntry[]? entries, out int count)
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

    private static bool TryParseBody(ReadOnlySpan<byte> body, bool exactEnd, [NotNullWhen(true)] out BodyEntry[]? entries, out int count)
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

            // THE WRITER'S 0 FOR "NONE CAME UNDER" (#189): a service every span of which lasts
            // long.MaxValue leaves its shortest at the accumulator's mark of none, and the body writes
            // that as 0 — read as a duration, the shortest of a window over the whole of this segment
            // and any other span of that service. Its sum says so: spans × long.MaxValue is every span
            // that long, and the shortest is left where those spans leave it. A version-1 body carries
            // no sum, and keeps its 0 until it is rebuilt.
            long shortest = e.MinDur == 0 && e.MaxDur == long.MaxValue
                         && sums is not null && sums[i] == (Int128)long.MaxValue * e.Spans
                ? long.MaxValue
                : e.MinDur;
            if (shortest < a.MinDur) a.MinDur = shortest;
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

    /// <summary>A section head that passed: the segment's range, and where its blocks are, how many and how long.</summary>
    private readonly record struct SectionHead(long Min, long Max, long BlocksAt, long BlocksLength, uint BlockCount);

    /// <summary>
    /// The section's head — its range, the per-service sums, the block count, the blocks' length and
    /// the body's checksum — under its own checksum, which is all that stands behind the range and the
    /// sums of a segment read whole inside the window; and the body, <paramref name="body"/>, under the
    /// checksum the head keeps of it. Checked besides for what no writer produces (a range upside down,
    /// a sum outside <c>[spans × min, spans × max]</c>, blocks the bytes before the tail cannot hold)
    /// before anything is sized by it. False on any of it: the file is no answer.
    /// </summary>
    private static bool TryReadSectionHead(
        SafeFileHandle h, long sectionAt, long len, ReadOnlySpan<byte> body, BodyEntry[] entries, int count, Int128[] sums,
        out SectionHead head)
    {
        head = default;
        long headLen = SectionHeadBytes + (long)SumBytes * count + HeadCloseBytes + CrcBytes;
        if (!FileBounds.LengthFits(headLen, len - TailBytes - CrcBytes - sectionAt)) return false;

        byte[] buf = ArrayPool<byte>.Shared.Rent((int)headLen);
        try
        {
            var bytes = buf.AsSpan(0, (int)headLen);
            if (!ReadFully(h, bytes, sectionAt)) return false;
            if (Crc32c.Append(0, bytes[..^CrcBytes]) != BinaryPrimitives.ReadUInt32LittleEndian(bytes[^CrcBytes..]))
                return false;
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes) != SectionMagic) return false;
            if (Crc32c.Append(0, body) != BinaryPrimitives.ReadUInt32LittleEndian(bytes[^(2 * CrcBytes)..]))
                return false;   // the body is not the one the head was written over
            long min = BinaryPrimitives.ReadInt64LittleEndian(bytes[4..]);
            long max = BinaryPrimitives.ReadInt64LittleEndian(bytes[12..]);
            if (min > max) return false;

            for (int i = 0; i < count; i++)
            {
                var p   = bytes.Slice(SectionHeadBytes + SumBytes * i, SumBytes);
                var sum = new Int128(unchecked((ulong)BinaryPrimitives.ReadInt64LittleEndian(p[8..])),
                                     BinaryPrimitives.ReadUInt64LittleEndian(p));
                ref readonly var e = ref entries[i];
                if (sum < (Int128)e.MinDur * e.Spans || sum > (Int128)e.MaxDur * e.Spans) return false;
                sums[i] = sum;
            }

            // blockCount, blocksLength, bodyCrc — then the head's own checksum.
            var  close        = bytes[^(HeadCloseBytes + CrcBytes)..];
            uint blockCount   = BinaryPrimitives.ReadUInt32LittleEndian(close);
            long blocksLength = BinaryPrimitives.ReadInt64LittleEndian(close[4..]);
            long blocksAt     = sectionAt + headLen;

            // The blocks and their checksum before the tail; what lies between them and the tail is a
            // later release's, of any length — none, as this one writes it.
            if (!FileBounds.LengthFits(blocksLength, len - TailBytes - CrcBytes - blocksAt)) return false;
            bool fits = count == 0
                ? blockCount == 0
                : blockCount >= 1 && FileBounds.CountFits(blockCount, blocksLength, MinBlockBytes);
            if (!fits) return false;

            head = new SectionHead(min, max, blocksAt, blocksLength, blockCount);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    /// <summary>
    /// The blocks, by the length the head gives, and their checksum right after them — then walked
    /// whole without applying any of it (<see cref="ValidateBlocks"/>), a walk that must end exactly on
    /// that length. On success they are <c>blocks[..head.BlocksLength]</c>, rented: the caller returns
    /// them. False on any of it: the file is no answer.
    /// </summary>
    private static bool TryReadBlocks(
        SafeFileHandle h, in SectionHead head, byte[] body, BodyEntry[] entries, int count, Int128[] sums, out byte[]? blocks)
    {
        blocks = null;
        long blocksLength = head.BlocksLength;
        if (!FileBounds.LengthFits(blocksLength, MaxSectionBytes)) return false;

        byte[] buf = ArrayPool<byte>.Shared.Rent((int)blocksLength + CrcBytes);
        bool   ok  = false;
        try
        {
            var withCrc = buf.AsSpan(0, (int)blocksLength + CrcBytes);
            var section = withCrc[..(int)blocksLength];
            ok = ReadFully(h, withCrc, head.BlocksAt)
              && Crc32c.Append(0, section) == BinaryPrimitives.ReadUInt32LittleEndian(withCrc[(int)blocksLength..])
              && ValidateBlocks(section, head.BlockCount, body, entries, count, sums, head.Min, head.Max);
        }
        finally
        {
            if (!ok) ArrayPool<byte>.Shared.Return(buf);
        }
        if (ok) blocks = buf;
        return ok;
    }

    /// <summary>
    /// Walks the whole section without applying any of it, and passes it only if every byte is where
    /// the format puts it and, per service, the blocks add up to the body: spans, errors, every
    /// bucket, the duration sum, and the shortest and the longest duration — the last two as the
    /// writer writes the body, where a service with no shortest duration (every span of it
    /// <c>long.MaxValue</c>) or no longest (every span <c>long.MinValue</c>) carries 0. Blocks that fail
    /// make the file no answer.
    /// </summary>
    private static bool ValidateBlocks(
        ReadOnlySpan<byte> section, uint blockCount, byte[] body, BodyEntry[] entries, int count, Int128[] sums,
        long secMin, long secMax)
    {
        if (!FileBounds.CountFits(blockCount, section.Length, MinBlockBytes)) return false;

        // Per service: spans, errors, B buckets — and the sums, the duration range and the "seen in
        // this block" stamps.
        int      stride  = 2 + B;
        uint[]   totals  = RentPerService<uint>(count * stride);
        Int128[] summed  = RentPerService<Int128>(count);
        long[]   range   = RentPerService<long>(count * 2);
        uint[]   stamps  = RentPerService<uint>(count);
        try
        {
            totals.AsSpan(0, count * stride).Clear();
            summed.AsSpan(0, count).Clear();
            stamps.AsSpan(0, count).Clear();
            for (int s = 0; s < count; s++)
            {
                range[2 * s]     = long.MaxValue;
                range[2 * s + 1] = long.MinValue;
            }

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
                    ref long lo = ref range[2 * (int)e.Service];
                    ref long hi = ref range[2 * (int)e.Service + 1];
                    if (e.MinDur < lo) lo = e.MinDur;
                    if (e.MaxDur > hi) hi = e.MaxDur;
                }
            }
            if (!r.AtEnd) return false;

            for (int s = 0; s < count; s++)
            {
                ref readonly var e = ref entries[s];
                var t = totals.AsSpan(s * stride, stride);
                if (t[0] != e.Spans || t[1] != e.Errors || summed[s] != sums[s]) return false;
                long lo = range[2 * s] == long.MaxValue ? 0 : range[2 * s];
                long hi = range[2 * s + 1] == long.MinValue ? 0 : range[2 * s + 1];
                if (e.Spans != 0 && (lo != e.MinDur || hi != e.MaxDur)) return false;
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
            ArrayPool<long>.Shared.Return(range);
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

    private static void SkipEntries(ref SectionReader r, uint n)
    {
        Span<uint> buckets = stackalloc uint[B];
        for (uint k = 0; k < n; k++) TryReadEntry(ref r, buckets, out _);   // validated: it reads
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

        public void UInt32(uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Take(4), v);

        public void UInt16(ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(Take(2), v);

        public void Bytes(ReadOnlySpan<byte> v) => v.CopyTo(Take(v.Length));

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
