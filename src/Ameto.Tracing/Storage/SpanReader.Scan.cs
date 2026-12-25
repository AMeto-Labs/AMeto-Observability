using Ameto.Core;
using System.Buffers;
using System.Buffers.Binary;
using Ameto.Tracing.TraceQL;
using K4os.Compression.LZ4;
using MessagePack;
using Microsoft.Win32.SafeHandles;

namespace Ameto.Tracing.Storage;

// ── A segment in a span scan (Д1) ────────────────────────────────────────────────
//
// The search (SearchAsync above) hands a segment's spans to a caller that filters them afterwards. A
// span scan asks its filter HERE, row by row, on a record that is never built for a row it turns
// away: the row is read into the scan's one draft (SpanRecord.Redraft), its map a slice of the block,
// and only a span the heap keeps is copied out.
//
// A segment is read through a CURSOR, one step at a time, so the scan can interleave the segments
// and the unflushed spans by the newest start each could still hold (TraceStorageEngine.SpanScan):
// a sorted segment one block per step, from its newest block down; any other segment whole, in one
// step. Every step leaves the cursor's Upper — no unread row of the segment starts above it — and
// that is all the scan needs to know where it may stop.

internal static partial class SpanReader
{
    /// <summary>
    /// One segment as a span scan reads it: open, with what of it the filter can select, and how far down
    /// it has been read. Owned by the scan, which disposes it.
    /// </summary>
    internal sealed class ScanCursor : IDisposable
    {
        internal ScanCursor(FileStream stream, List<long> offsets, HashSet<uint>? allowed, bool sorted, ushort version,
                            int top, long upper)
        {
            Stream  = stream;
            Offsets = offsets;
            Allowed = allowed;
            Sorted  = sorted;
            Version = version;
            Next    = top;
            Upper   = upper;
        }

        internal readonly FileStream     Stream;
        internal readonly List<long>     Offsets;
        internal readonly HashSet<uint>? Allowed;
        internal readonly bool           Sorted;
        internal readonly ushort         Version;

        /// <summary>Sorted: the next block to read, going down; -1 when none is left.</summary>
        internal int Next;

        /// <summary>Sorted: the row of <see cref="Next"/> a paused read resumes at; -1 — its newest.</summary>
        internal int ResumeRow = -1;

        /// <summary>No unread row of the segment starts above it (inclusive): the height it holds the scan's floor at.</summary>
        internal long Upper;

        public void Dispose() => Stream.Dispose();
    }

    /// <summary>What one <see cref="ScanStep"/> left: more to read, the segment read out, or the soft stop met part-way.</summary>
    internal enum ScanStepEnd : byte { More, ReadOut, Stopped }

    /// <summary>
    /// A scan's pooled buffers, one set for the whole scan: a block compressed and unpacked, and its rows'
    /// offsets and starts — one block is held at a time, whichever segment it is of.
    /// </summary>
    internal sealed class ScanBuffers
    {
        internal byte[] Comp     = [];
        internal byte[] Raw      = [];
        internal int[]  RowAt    = [];
        internal long[] RowStart = [];

        internal void Return()
        {
            if (Comp.Length > 0)     ArrayPool<byte>.Shared.Return(Comp);
            if (Raw.Length > 0)      ArrayPool<byte>.Shared.Return(Raw);
            if (RowAt.Length > 0)    ArrayPool<int>.Shared.Return(RowAt);
            if (RowStart.Length > 0) ArrayPool<long>.Shared.Return(RowStart);
            Comp = Raw = []; RowAt = []; RowStart = [];
        }
    }

    /// <summary>
    /// Opens <paramref name="filePath"/> for a scan, or answers null when nothing in it can be selected inside the window.
    ///
    /// <para><b>Only what the filter can select is read.</b> A block the service index or the attribute blooms
    /// rule out is never unpacked; a row of a service the filter cannot select is stepped over at its service,
    /// nothing of it made into a string, and a row the filter's scalar hints turn away right after it: the
    /// filter is not asked about either, and the budget does not count them (<see cref="SpanScanRun.Examined"/>).</para>
    ///
    /// <para><b>A sorted segment</b> (<see cref="SpanWriter.SortedByStartFlag"/>, its header range believable)
    /// <b>is read newest first</b>, from the last block that starts at or below the window's top. Any other
    /// segment is read whole, in one step: nothing in it says where its newest rows are.</para>
    /// </summary>
    /// <param name="ceilingNano">The newest start the segment can hold inside the window: its <see cref="ScanCursor.Upper"/> until read.</param>
    /// <param name="trustOrder">False for a segment whose header range cannot be true: read whole, whatever its flag says.</param>
    internal static ScanCursor? OpenScanCursor(string filePath, SpanScanRun run, long ceilingNano, bool trustOrder)
    {
        if (run.Services.IsNone) return null;

        HashSet<uint>? allowed = null;
        if (!run.Services.IsAny)
        {
            // Null: the index cannot tell — every block is read, as for the search.
            allowed = ReadServiceBlockIndices(filePath, run.Services);
            if (allowed is { Count: 0 }) return null;
        }
        if (run.Hints.AttrHints is { Count: > 0 } hints && BloomFilterBlocks(filePath, hints) is { } bloom)
        {
            if (allowed is null) allowed = bloom;
            else                 allowed.IntersectWith(bloom);
            if (allowed.Count == 0) return null;
        }

        var fs = OpenRead(filePath);
        try
        {
            using var br = new BinaryReader(fs, System.Text.Encoding.UTF8, leaveOpen: true);
            br.ReadUInt32();                  // magic
            ushort version = br.ReadUInt16();
            br.ReadUInt32();                  // span count
            br.ReadInt64();                   // min start
            long maxNano = br.ReadInt64();
            byte flags   = br.ReadByte();
            var (blocksEnd, _, _) = ReadFooter(fs, br, version);

            var  offsets = BlockOffsets(fs.SafeFileHandle, filePath, blocksEnd);
            bool sorted  = trustOrder && version >= 3 && (flags & SpanWriter.SortedByStartFlag) != 0;
            if (offsets.Count == 0) { fs.Dispose(); return null; }

            int top = offsets.Count - 1;
            if (sorted && run.ToNano < maxNano)
            {
                // The newest block the window reaches: the last whose first span starts at or below its top.
                // Every block after it starts above the top, and so does every span in it.
                top = LastBlockStartingBy(fs.SafeFileHandle, offsets, filePath, run.ToNano);
                if (top < 0) { fs.Dispose(); return null; }
            }
            return new ScanCursor(fs, offsets, allowed, sorted, version, top, ceilingNano);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    /// <summary>
    /// One step of a cursor: a sorted segment's next block the filter can select — its rows newest first —
    /// or a whole unsorted segment. A sorted read pauses at the first row the scan can no longer take: older
    /// than every span kept once the heap is full — or of its oldest instant, once that is cut — or older than
    /// the instant the budget ran out in.
    /// </summary>
    internal static ScanStepEnd ScanStep(ScanCursor c, SpanScanRun run, ScanBuffers buffers) =>
        c.Sorted ? StepNewestFirst(c, run, buffers) : StepWhole(c, run, buffers);

    private static ScanStepEnd StepNewestFirst(ScanCursor c, SpanScanRun run, ScanBuffers buffers)
    {
        var handle = c.Stream.SafeFileHandle;
        while (c.Next >= 0 && c.Allowed is not null && !c.Allowed.Contains((uint)c.Next))
        {
            // Ruled out by the indexes: none of its rows can be selected. Its start is not known unread,
            // so Upper stays where it is — higher than it need be, never lower.
            c.Next--;
            c.ResumeRow = -1;
        }
        if (c.Next < 0) return ScanStepEnd.ReadOut;

        int b   = c.Next;
        var raw = ReadBlock(handle, c.Offsets[b], c.Stream.Name, (uint)b, buffers);
        run.BlockDecoded?.Invoke((uint)b);
        int rows = IndexRows(raw, buffers);
        if (rows == 0) { c.Next--; c.ResumeRow = -1; return c.Next < 0 ? ScanStepEnd.ReadOut : ScanStepEnd.More; }

        int from = c.ResumeRow >= 0 ? Math.Min(c.ResumeRow, rows - 1) : rows - 1;
        for (int i = from; i >= 0; i--)
        {
            long ts = buffers.RowStart[i];
            if (ts > run.ToNano) continue;
            if (ts < run.FromNano) return ScanStepEnd.ReadOut;   // the window's bottom: the rest is older still

            // Nothing from here down can be taken: pause on this row, and the scan stops on it once it is
            // the newest thing left anywhere.
            if (run.ClosedAt(ts) || (run.Spent && ts < run.SpentAt))
            {
                c.Upper     = ts;
                c.ResumeRow = i;
                return ScanStepEnd.More;
            }

            ScanRowV3(raw, buffers.RowAt[i], ts, run);
            run.NoteSpent(ts);
        }

        // The block read out: every row below it starts at or before its first.
        long first = buffers.RowStart[0];
        c.Next--;
        c.ResumeRow = -1;
        c.Upper     = Math.Min(c.Upper, first);
        return c.Next < 0 || first < run.FromNano ? ScanStepEnd.ReadOut : ScanStepEnd.More;
    }

    private static ScanStepEnd StepWhole(ScanCursor c, SpanScanRun run, ScanBuffers buffers)
    {
        var handle = c.Stream.SafeFileHandle;
        for (int b = 0; b < c.Offsets.Count; b++)
        {
            run.Ct.ThrowIfCancellationRequested();
            // Nothing in a segment read in file order says where its newest rows are: stopped part-way, it
            // answers for none of them, and holds the scan's floor at its top.
            if (b > 0 && run.Stop.IsCancellationRequested) return ScanStepEnd.Stopped;
            if (c.Allowed is not null && !c.Allowed.Contains((uint)b)) continue;

            var raw = ReadBlock(handle, c.Offsets[b], c.Stream.Name, (uint)b, buffers);
            run.BlockDecoded?.Invoke((uint)b);

            if (c.Version < 3)
            {
                ScanBlockV2(raw, run);
                continue;
            }

            int rows = IndexRows(raw, buffers);
            for (int i = 0; i < rows; i++)
            {
                long ts = buffers.RowStart[i];
                if (ts < run.FromNano || ts > run.ToNano) continue;
                ScanRowV3(raw, buffers.RowAt[i], ts, run);
            }
        }
        // Read whole: the instant its budget ran out in, if it did, is its top — whatever else might start there is read too.
        run.NoteSpent(c.Upper);
        c.Next = -1;
        return ScanStepEnd.ReadOut;
    }

    /// <summary>
    /// One v3 row, its start already known: read up to its service — a service the filter cannot select
    /// is stepped over there — then the scalar hints, then the whole filter on the scan's draft, asked and
    /// counted (<see cref="SpanScanRun.Examined"/>), and a selected span the heap keeps copied out.
    /// </summary>
    private static void ScanRowV3(ReadOnlyMemory<byte> raw, int at, long ts, SpanScanRun run)
    {
        var row = raw[at..];
        var r   = new MessagePackReader(row);
        r.ReadArrayHeader();

        TraceId trace  = default;
        SpanId  span   = default;
        SpanId  parent = default;
        if (r.ReadBytes() is { } tid) { Span<byte> b = stackalloc byte[16]; CopyFixed(tid, b); trace = TraceId.Parse(b); }
        if (r.ReadBytes() is { } sid) { Span<byte> b = stackalloc byte[8];  CopyFixed(sid, b); span  = SpanId.Parse(b); }
        if (!r.TryReadNil() && r.ReadBytes() is { } pid) { Span<byte> b = stackalloc byte[8]; CopyFixed(pid, b); parent = SpanId.Parse(b); }
        r.Skip();                                   // Δts: the start is known
        long dur  = r.ReadInt64();
        var  name = ReadUtf8(ref r);
        var  svc  = ReadUtf8(ref r);

        // ANOTHER SERVICE: stepped over here, before a string is made of anything in it, and not counted.
        if (!run.Services.IsAny && !AdmitsService(run.Services, svc)) return;
        run.Ct.ThrowIfCancellationRequested();

        var   kind   = (SpanKind)r.ReadByte();
        var   status = (SpanStatusCode)r.ReadByte();
        short hsc    = r.ReadInt16();
        // TURNED AWAY BY THE HINTS: not counted either — the filter is not asked about it.
        if (!run.PassesHints(parent, dur, status, hsc)) return;
        run.Examined++;

        // The map as a slice of the block, read by the filter in place; copied only for a span kept.
        ReadOnlyMemory<byte> attrs = default;
        if (!r.TryReadNil())
        {
            long before = r.Consumed;
            r.Skip();
            attrs = row.Slice((int)before, (int)(r.Consumed - before));
        }

        var draft = run.Draft;
        draft.Redraft(trace, span, parent, ts, dur, run.Names.Of(name), run.Names.Of(svc), kind, status, hsc, attrs);

        // ONLY TRUE SELECTS (#74): unknown is no match.
        if (run.Evaluator.Evaluate(draft) != true) return;
        if (run.Judge(trace, span, ts) != SpanScanRun.Verdict.Keep) return;

        run.Add(new SpanRecord
        {
            TraceId           = trace,
            SpanId            = span,
            ParentSpanId      = parent,
            StartTimeUnixNano = ts,
            DurationNanos     = dur,
            Name              = draft.Name,
            ServiceName       = draft.ServiceName,
            Kind              = kind,
            Status            = status,
            HttpStatusCode    = hsc,
            // COPIED, NOT SLICED: the block is a pooled buffer, unpacked over by the next one.
            AttributesBytes   = !attrs.IsEmpty && run.WantsAttributes(trace, parent, ts) ? attrs.ToArray() : default,
        });
    }

    /// <summary>A legacy v2 block: string-keyed maps, nothing decided before the whole row is read — so each row is a record, as the search reads it.</summary>
    private static void ScanBlockV2(ReadOnlyMemory<byte> raw, SpanScanRun run)
    {
        var filter = new SpanFilter(run.FromNano, run.ToNano, null, null, null, null, null, null);
        var r      = new MessagePackReader(raw);
        int cnt    = r.ReadArrayHeader();
        if (cnt > 50_000) throw new InvalidDataException($"Block contains too many spans: {cnt}");
        for (int i = 0; i < cnt; i++)
        {
            var s = DeserializeSpan(ref r, filter);
            if (s is null || !run.Wants(s.TraceId) || !run.Services.Admits(s.ServiceName)) continue;
            run.Ct.ThrowIfCancellationRequested();
            if (!run.PassesHints(s.ParentSpanId, s.DurationNanos, s.Status, s.HttpStatusCode)) continue;
            run.Examined++;
            if (run.Evaluator.Evaluate(s) != true) continue;
            if (run.Judge(s.TraceId, s.SpanId, s.StartTimeUnixNano) != SpanScanRun.Verdict.Keep) continue;
            run.Add(s.AttributesBytes.IsEmpty || run.WantsAttributes(s.TraceId, s.ParentSpanId, s.StartTimeUnixNano) ? s : WithoutAttributes(s));
        }
    }

    private static SpanRecord WithoutAttributes(SpanRecord s) => new()
    {
        TraceId = s.TraceId, SpanId = s.SpanId, ParentSpanId = s.ParentSpanId, StartTimeUnixNano = s.StartTimeUnixNano,
        DurationNanos = s.DurationNanos, Name = s.Name, ServiceName = s.ServiceName, Kind = s.Kind, Status = s.Status,
        HttpStatusCode = s.HttpStatusCode,
    };

    /// <summary>A string field's UTF-8, in place; nil reads as empty.</summary>
    private static ReadOnlySpan<byte> ReadUtf8(ref MessagePackReader r)
    {
        if (r.TryReadNil()) return default;
        if (r.TryReadStringSpan(out var utf8)) return utf8;
        // Not contiguous: a block is one array, so this is a reader the scan never builds.
        return r.ReadStringSequence() is { } seq ? seq.ToArray() : default;
    }

    /// <summary>Whether a row's service, as its UTF-8, is one the filter can select — compared as text, on the stack.</summary>
    private static bool AdmitsService(SpanServiceScope services, ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length > 512) return services.Admits(System.Text.Encoding.UTF8.GetString(utf8));
        Span<char> chars = stackalloc char[512];
        int n = System.Text.Encoding.UTF8.GetChars(utf8, chars);
        return services.Admits(chars[..n]);
    }

    // ── Blocks ────────────────────────────────────────────────────────────────

    /// <summary>Where each block of a segment starts, from its eight-byte headers — no block read.</summary>
    private static List<long> BlockOffsets(SafeFileHandle handle, string filePath, long blocksEnd)
    {
        Span<byte> head = stackalloc byte[8];
        var offsets = new List<long>(64);
        long pos = 27;   // right after the header
        while (pos < blocksEnd)
        {
            if (RandomAccess.Read(handle, head, pos) != head.Length)
                throw new EndOfStreamException($"Block {offsets.Count} header is cut short in {filePath}");
            uint comp = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
            FileBounds.RequireLengthFits(comp, blocksEnd - pos - head.Length, $"Block {offsets.Count}", filePath);
            offsets.Add(pos);
            pos += head.Length + comp;
        }
        return offsets;
    }

    /// <summary>The last block whose first span starts at or before <paramref name="toNano"/>; -1 when none does.</summary>
    private static int LastBlockStartingBy(SafeFileHandle handle, List<long> offsets, string filePath, long toNano)
    {
        int lo = 0, hi = offsets.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (int)(((uint)lo + (uint)hi) >> 1);
            if (FirstStartOf(handle, offsets[mid], filePath) <= toNano) { found = mid; lo = mid + 1; }
            else                                                        hi = mid - 1;
        }
        return found;
    }

    /// <summary>One block, read and unpacked into the scan's pooled buffer.</summary>
    private static ReadOnlyMemory<byte> ReadBlock(SafeFileHandle handle, long offset, string filePath, uint block, ScanBuffers buffers)
    {
        Span<byte> head = stackalloc byte[8];
        if (RandomAccess.Read(handle, head, offset) != head.Length)
            throw new EndOfStreamException($"Block {block} header is cut short in {filePath}");
        uint uncompSize = BinaryPrimitives.ReadUInt32LittleEndian(head);
        uint compSize   = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
        FileBounds.RequireLengthFits(compSize,   MaxBlockBytes, $"Block {block}", filePath);
        FileBounds.RequireLengthFits(uncompSize, MaxBlockBytes, $"Block {block} uncompressed", filePath);

        Grow(ref buffers.Comp, (int)compSize);
        if (RandomAccess.Read(handle, buffers.Comp.AsSpan(0, (int)compSize), offset + head.Length) != compSize)
            throw new EndOfStreamException($"Block {block} is cut short in {filePath}");
        int rawLen = LZ4Pickler.UnpickledSize(buffers.Comp.AsSpan(0, (int)compSize));
        if (rawLen is < 0 or > MaxBlockBytes)
            throw new InvalidDataException($"Block {block} decompresses to {rawLen} bytes in {filePath}");
        Grow(ref buffers.Raw, rawLen);
        LZ4Pickler.Unpickle(buffers.Comp.AsSpan(0, (int)compSize), buffers.Raw.AsSpan(0, rawLen));
        return buffers.Raw.AsMemory(0, rawLen);
    }

    /// <summary>
    /// The forward pass over a v3 block: where each row starts and the start time it carries — the Δts chain
    /// runs forward, so a block read newest first is first read this way. Returns the row count.
    /// </summary>
    private static int IndexRows(ReadOnlyMemory<byte> raw, ScanBuffers buffers)
    {
        var r   = new MessagePackReader(raw);
        int cnt = r.ReadArrayHeader();
        if (cnt > 50_000) // the per-block sanity bound every reader of a block enforces
            throw new InvalidDataException($"Block contains too many spans: {cnt}");
        Grow(ref buffers.RowAt, cnt);
        Grow(ref buffers.RowStart, cnt);

        long prev = 0;
        for (int i = 0; i < cnt; i++)
        {
            buffers.RowAt[i] = (int)r.Consumed;
            int n = r.ReadArrayHeader();
            r.Skip(); r.Skip(); r.Skip();                       // trace id, span id, parent id or nil
            long ts = i == 0 ? r.ReadInt64() : prev + r.ReadInt64();
            buffers.RowStart[i] = prev = ts;
            for (int f = 4; f < n; f++) r.Skip();
        }
        return cnt;
    }

    private static void Grow<T>(ref T[] buffer, int length)
    {
        if (buffer.Length >= length) return;
        if (buffer.Length > 0) ArrayPool<T>.Shared.Return(buffer);
        buffer = ArrayPool<T>.Shared.Rent(Math.Max(length, 1));
    }

    /// <summary>
    /// Blocks holding at least one span of a service <paramref name="services"/> admits — every service the
    /// segment's index lists, the excluded ones left out — or null when the index cannot be believed, by the
    /// checks of <see cref="ReadServiceBlockIndices(string, string)"/>.
    /// </summary>
    private static HashSet<uint>? ReadServiceBlockIndices(string filePath, SpanServiceScope services)
    {
        using var fs = OpenRead(filePath);
        using var br = new BinaryReader(fs);

        ushort version = ReadVersion(fs, br);
        var (traceIdxOffset, svcIdxOffset, bloomIdxOffset) = ReadFooter(fs, br, version);
        if (svcIdxOffset <= traceIdxOffset || (bloomIdxOffset > 0 && svcIdxOffset >= bloomIdxOffset))
            return null;
        if (svcIdxOffset <= 0 || svcIdxOffset >= fs.Length)
            throw new InvalidDataException(
                $"Service index offset {svcIdxOffset} is outside {filePath} ({fs.Length} bytes)");
        fs.Seek(svcIdxOffset, SeekOrigin.Begin);

        uint svcCount = br.ReadUInt32();
        FileBounds.RequireCountFits(svcCount, fs.Length - fs.Position, fileBytesPerElement: 6, "Service index", filePath);

        var found = new HashSet<uint>();
        int named = 0;
        for (uint i = 0; i < svcCount; i++)
        {
            ushort nameLen = br.ReadUInt16();
            var    name    = System.Text.Encoding.UTF8.GetString(br.ReadBytes(nameLen));
            uint   blkCnt  = br.ReadUInt32();
            FileBounds.RequireCountFits(blkCnt, fs.Length - fs.Position, fileBytesPerElement: 4, $"Service '{name}'", filePath);
            if (services.Admits(name))
            {
                named++;
                for (uint b = 0; b < blkCnt; b++) found.Add(br.ReadUInt32());
                continue;   // the answer stands only if the WHOLE index parses
            }
            fs.Seek(blkCnt * 4L, SeekOrigin.Current);
        }
        if (bloomIdxOffset > 0 && fs.Position != bloomIdxOffset) return null;

        // NONE NAMED IS NOT NONE THERE, for the reason the one-service reader gives: the segment was opened
        // because its service list admits one, so an index that names none is evidence about the index.
        return named == 0 ? null : found;
    }
}
