using System.Buffers;
using System.Text;
using Ameto.Core;
using Ameto.Storage.Columnar;

namespace Ameto.Storage;

// A v8 file's blocks are columnar pages (Columnar/PageFormat). Everything a read does with a block
// has its page form here; the file around the blocks, and the reads above them, are the same.
public sealed partial class SegmentReader
{
    /// <summary>
    /// The most a page's frame may say it stands for: a page is cut at no more than
    /// <see cref="SegmentWriter.MaxPageBytes"/> of staged rows, and the row that crosses the line is
    /// at most one hot-tier chunk. Twice the chunk is a ceiling no written page reaches and no torn
    /// word survives, as for the blocks before it.
    /// </summary>
    private const long MaxPageStagedBytes = SegmentWriter.MaxPageBytes + 2 * HotTierSegment.ChunkPayloadBytes;

    /// <summary>Whether the blocks of this file are pages (v8) and not LZ4 frames of columns (v4-v7).</summary>
    internal bool IsPaged => _paged;

    private void ValidatePageFrame(string filePath, long blockOffset, int stagedBytes, int pageLength)
    {
        if (stagedBytes <= 0 || pageLength < PageFormat.HeaderSize + 4
            || blockOffset + 8 + pageLength > _fileSize
            || stagedBytes > MaxPageStagedBytes)
            throw new InvalidDataException(
                $"Block at {blockOffset} in {filePath} stores sizes " +
                $"{stagedBytes}/{pageLength} that do not fit the file -- a torn block frame.");
    }

    private InvalidDataException DamagedPage(long blockOffset, InvalidDataException inner) =>
        new($"Block at {blockOffset} in {Info.FilePath} does not read: {inner.Message}", inner);

    /// <summary>
    /// Opens the page at <paramref name="blockOffset"/> for a read that takes its rows one at a
    /// time (<see cref="ReadBlock"/>), and returns how many it has. The stored page is copied into
    /// the session first — see <see cref="PageSession.Stored"/> for why it is not read where it
    /// lies, as a header scan reads it. Nothing is unpacked yet: a column is when a row first asks
    /// for it.
    /// </summary>
    private int OpenPage(long blockOffset, PageSession session)
    {
        int stagedBytes = ReadInt32At(blockOffset);
        int pageLength  = ReadInt32At(blockOffset + 4);
        ValidateBlockFrame(Info.FilePath, blockOffset, stagedBytes, pageLength);
        Interlocked.Increment(ref BlocksDecoded);

        byte[] stored = session.Stored(pageLength);
        _view.ReadArray(blockOffset + 8, stored, 0, pageLength);
        try
        {
            session.Page.Open(stored.AsMemory(0, pageLength));
        }
        catch (InvalidDataException e)
        {
            throw DamagedPage(blockOffset, e);
        }
        return session.Page.RowCount;
    }

    /// <summary>
    /// The open page put to <paramref name="filter"/>: of the rows the read wants (its candidates,
    /// inside its window), which cannot match. Returns the rows left to build, one bit a row, in
    /// the session's own words.
    ///
    /// <para>With a <paramref name="sink"/> the filter is asked for more — which rows match for
    /// certain — and those are offered to the sink first; what it takes is not built, so the rows
    /// left are the ones the filter could neither rule out nor vouch for, and the ones the sink
    /// left.</para>
    /// </summary>
    private ulong[] NarrowPage(
        long blockOffset, PageSession session, PageRowFilter filter, PageRowSink? sink, int rows,
        ReadOnlyMemory<uint>? cands, uint firstOrdinal, long fromTicks, long toTicks)
    {
        ulong[] leftBits = session.RowBits(rows);
        ulong[] sureBits = session.SureBits(rows);
        var left = leftBits.AsSpan(0, (rows + 63) >> 6);
        var sure = sureBits.AsSpan(0, left.Length);
        try
        {
            // The rows the read wants, before the filter is asked: a row it does not want is
            // offered to nobody, whatever the filter says of it.
            if (cands is { } named)
            {
                var ordinals = named.Span;
                for (int k = 0; k < ordinals.Length; k++)
                {
                    uint row = ordinals[k] - firstOrdinal;
                    if (row < (uint)rows) sure[(int)(row >> 6)] |= 1UL << (int)(row & 63);
                }
                for (int i = 0; i < left.Length; i++) left[i] &= sure[i];
                sure.Clear();
            }
            if (fromTicks != long.MinValue || toTicks != long.MaxValue)
            {
                var ticks = session.Page.Timestamps;
                for (int r = 0; r < ticks.Length; r++)
                    if (ticks[r] < fromTicks || ticks[r] > toTicks) left[r >> 6] &= ~(1UL << (r & 63));
            }

            int wanted = Count(left);
            if (sink is null)
            {
                filter.Narrow(session.Columns, left);
                Interlocked.Add(ref RowsRuledOut, wanted - Count(left));
                return leftBits;
            }

            filter.Judge(session.Columns, left, sure);
            int standing = Count(left);

            // Vouched for, and wanted: a filter is not relied on to keep to the rows it was given.
            for (int i = 0; i < left.Length; i++)
            {
                sure[i] &= left[i];
                left[i] &= ~sure[i];
            }
            int offered = Count(sure);
            if (offered > 0) sink.Take(session.Columns, sure);

            // What the sink left is built after all.
            for (int i = 0; i < left.Length; i++) left[i] |= sure[i];

            Interlocked.Add(ref RowsRuledOut, wanted - standing);
            Interlocked.Add(ref RowsTakenOffColumns, offered - Count(sure));
            return leftBits;
        }
        catch (InvalidDataException e)
        {
            throw DamagedPage(blockOffset, e);
        }

        static int Count(ReadOnlySpan<ulong> bits)
        {
            int n = 0;
            for (int i = 0; i < bits.Length; i++) n += System.Numerics.BitOperations.PopCount(bits[i]);
            return n;
        }
    }

    /// <summary>
    /// Row <paramref name="i"/> of the open page as a <see cref="LogEvent"/>, or null when its
    /// timestamp is outside the window — which the timestamp column alone decides, so a row that
    /// is not wanted costs one comparison and none of the other columns.
    /// </summary>
    private LogEvent? PageRow(
        long blockOffset, PageSession session, int i, BlockStringDedup? dedup, long fromTicks, long toTicks)
    {
        try
        {
            var  page = session.Page;
            long ts   = page.Timestamps[i];
            if (ts < fromTicks || ts > toTicks) return null;

            page.TryGetTraceId(i, out ulong trHi, out ulong trLo);

            var     svcUtf8 = page.Service(i);
            string? svcName = svcUtf8.IsEmpty ? null : dedup is null ? Encoding.UTF8.GetString(svcUtf8) : dedup.Get(svcUtf8);
            var     mtUtf8  = page.Template(i);
            string  mt      = mtUtf8.IsEmpty ? string.Empty
                            : (dedup is null ? Encoding.UTF8.GetString(mtUtf8) : dedup.Get(mtUtf8)) ?? string.Empty;

            // Copies, both: the exception lies in the session's buffers and the properties are
            // rebuilt into its scratch, and a LogEvent outlives the page it came from.
            var excBytes = page.ExceptionPayload(i);
            ReadOnlyMemory<byte> rawExc = excBytes.IsEmpty ? default : excBytes.ToArray();

            var scratch = session.Scratch;
            scratch.Clear();
            page.WriteProperties(i, scratch);
            ReadOnlyMemory<byte> rawProps = scratch.Length == 0 ? default : scratch.Written.ToArray();

            return new LogEvent
            {
                Id              = new EventId(unchecked((ulong)page.Ids[i])),
                Timestamp       = new DateTimeOffset(ts, TimeSpan.Zero),
                Level           = (LogLevel)page.Levels[i],
                MessageTemplate = mt,
                RawException    = rawExc,
                RawProperties   = rawProps,
                TraceIdHi       = trHi,
                TraceIdLo       = trLo,
                SpanId          = page.SpanId(i),
                ServiceName     = svcName,
            };
        }
        catch (InvalidDataException e)
        {
            throw DamagedPage(blockOffset, e);
        }
    }

    /// <summary>Timestamp, level and service of every row of a page inside the window: three columns, and no others unpacked.</summary>
    private unsafe void AggregatePageHeaders<TSink>(
        long blockOffset, int pageLength, PageSession session, ref TSink sink, long fromTicks, long toTicks)
        where TSink : struct, IHeaderSink
    {
        byte* basePtr = null;
        var handle = _view.SafeMemoryMappedViewHandle;
        handle.AcquirePointer(ref basePtr);
        try
        {
            session.Mapped.Point(basePtr + _view.PointerOffset + blockOffset + 8, pageLength);
            var page = session.Page;
            page.Open(session.Mapped.Memory);

            var timestamps = page.Timestamps;
            var levels     = page.Levels;
            for (int i = 0; i < timestamps.Length; i++)
            {
                long ts = timestamps[i];
                if (ts < fromTicks || ts > toTicks) continue;
                sink.Add(ts, (LogLevel)levels[i], page.Service(i));
            }
        }
        catch (InvalidDataException e)
        {
            throw DamagedPage(blockOffset, e);
        }
        finally
        {
            session.Page.Close();
            session.Mapped.Point(null, 0);
            if (basePtr is not null) handle.ReleasePointer();
        }
    }

    private static string? Pooled(ReadOnlySpan<byte> utf8, Dictionary<string, string> dedup)
    {
        if (utf8.IsEmpty) return null;
        string text = Encoding.UTF8.GetString(utf8);
        if (dedup.TryGetValue(text, out var pooled)) return pooled;
        dedup[text] = text;
        return text;
    }

    /// <summary>Every row of a page with its raw payloads, for <see cref="ReadAllRaw"/>.</summary>
    private void ReadPageRaw(
        long blockOffset, int pageLength, PageSession session, List<RawSegmentEvent> result, Dictionary<string, string> dedup)
    {
        try
        {
            byte[] stored = session.Stored(pageLength);
            _view.ReadArray(blockOffset + 8, stored, 0, pageLength);
            var page = session.Page;
            page.Open(stored.AsMemory(0, pageLength));

            for (int i = 0; i < page.RowCount; i++)
            {
                page.TryGetTraceId(i, out ulong trHi, out ulong trLo);

                string  mt  = Pooled(page.Template(i), dedup) ?? string.Empty;
                string? svc = Pooled(page.Service(i), dedup);

                var excBytes = page.ExceptionPayload(i);
                session.Scratch.Clear();
                page.WriteProperties(i, session.Scratch);

                result.Add(new RawSegmentEvent
                {
                    Id        = unchecked((ulong)page.Ids[i]),
                    TsTicks   = page.Timestamps[i],
                    Level     = (byte)page.Levels[i],
                    TraceIdHi = trHi,
                    TraceIdLo = trLo,
                    SpanId    = page.SpanId(i),
                    Template  = mt,
                    Service   = svc,
                    Props     = session.Scratch.Length == 0 ? null : session.Scratch.Written.ToArray(),
                    Exception = excBytes.IsEmpty ? null : ExceptionInfo.FromBytes(excBytes),
                });
            }
        }
        catch (InvalidDataException e)
        {
            throw DamagedPage(blockOffset, e);
        }
        finally
        {
            session.Page.Close();
        }
    }
}
