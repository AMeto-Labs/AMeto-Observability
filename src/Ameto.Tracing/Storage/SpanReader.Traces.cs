using MessagePack;

namespace Ameto.Tracing.Storage;

// ── Many traces out of one segment (Д5) ──────────────────────────────────────────
//
// A page of trace rows needs up to a few hundred traces whole, and they lie in the same few blocks: read
// one trace at a time, each of those blocks is unpacked again for every trace in it. Here the traces'
// places in a segment — what the trace-id index says — are turned into the set of blocks that hold them,
// each block is read once, and its rows are told apart by their FULL trace id.

internal static partial class SpanReader
{
    /// <summary>How many rows of one index key the index places in one block of a segment.</summary>
    internal readonly record struct KeyPlace(int Key, int Block, int Rows);

    /// <summary>
    /// Opens a segment for a read of many traces; null when nothing in it can be selected inside the window.
    /// </summary>
    /// <param name="places">Where the index places the traces' rows; null — it does not answer for this segment.</param>
    /// <param name="spanCount">The rows the segment holds, by its header.</param>
    internal static TraceSegmentRead? OpenForTraces(
        string filePath, TraceBatchRun run, List<KeyPlace>? places, int spanCount, bool trustOrder)
    {
        var cursor = OpenScanCursor(filePath, run, run.ToNano, trustOrder);
        if (cursor is null) return null;
        try { return new TraceSegmentRead(cursor, run, places, spanCount); }
        catch
        {
            cursor.Dispose();
            throw;
        }
    }

    /// <summary>
    /// One segment's part of a read of many traces, a block per <see cref="Step"/>, the newest first.
    ///
    /// <para><b>Which blocks.</b> Those the index places the traces' rows in, inside the window — or, when the index
    /// does not answer for the segment, every block the window and the filter leave.</para>
    ///
    /// <para><b>The index is a hint here too.</b> A place is a row's number in the segment, and the block it lies in
    /// is that number over the block size the writer keeps — an assumption <see cref="WalkTraceOffsets"/> checks span
    /// by span. Here the rows are found by their id, so a wrong place cannot bring another trace's span; what it
    /// could do is leave a block unopened. So a segment whose blocks do not add up to its rows is read whole, and in
    /// any other the rows met are counted against the places: short of them, the rest of its blocks are read as
    /// well, and nothing the file holds is missed.</para>
    /// </summary>
    internal sealed class TraceSegmentRead : IDisposable
    {
        private const byte Wanted = 1, Read = 2;

        private readonly ScanCursor    _cursor;
        private readonly TraceBatchRun _run;
        private readonly byte[]        _blocks;
        private readonly int           _lowest;
        private int  _next;
        private bool _whole;

        internal TraceSegmentRead(ScanCursor cursor, TraceBatchRun run, List<KeyPlace>? places, int spanCount)
        {
            _cursor = cursor;
            _run    = run;
            _next   = cursor.Next;
            _lowest = cursor.Sorted && run.FromNano > long.MinValue
                // The last block that starts below the window: its tail may reach into it. One that starts AT the
                // window's bottom may follow others that end there, so it is asked strictly below.
                ? Math.Max(0, LastBlockStartingBy(cursor.Stream.SafeFileHandle, cursor.Offsets, cursor.Stream.Name, run.FromNano - 1))
                : 0;
            _blocks = new byte[cursor.Offsets.Count];
            Array.Clear(run.Expected);
            Array.Clear(run.Met);

            // A v2 segment promises nothing about its blocks' size, and one whose blocks do not add up to its rows
            // breaks the promise: the places say no block.
            if (places is null || cursor.Version < 3 || (spanCount + V3BlockSpans - 1) / V3BlockSpans != _blocks.Length)
                WantTheRest();
            else
                WantPlaces(places);
        }

        private void WantPlaces(List<KeyPlace> places)
        {
            // Two runs may both answer for a segment — a merge of runs beside its sources: the same places twice.
            // (One run says a key's rows in a block once, all its traces together: see TraceIndexReader.Lookup.)
            places.Sort(static (a, b) => a.Key != b.Key ? a.Key.CompareTo(b.Key) : a.Block.CompareTo(b.Block));
            for (int i = 0; i < places.Count; i++)
            {
                var (key, block, rows) = places[i];
                while (i + 1 < places.Count && places[i + 1].Key == key && places[i + 1].Block == block)
                    rows = Math.Max(rows, places[++i].Rows);

                if (block >= _blocks.Length) { _run.Expected[key] += rows; continue; }   // no such block: never met
                if (block < _lowest || block > _next) continue;                          // outside the window
                if (!Selectable(block)) continue;                                        // ruled out by the filter's indexes
                _run.Expected[key] += rows;
                _blocks[block] = Wanted;
            }
        }

        /// <summary>Reads the next block; false when nothing is left to read, or the read may read no more.</summary>
        internal bool Step(ScanBuffers buffers)
        {
            while (true)
            {
                while (_next >= _lowest && _blocks[_next] != Wanted) _next--;
                if (_next >= _lowest) break;
                if (_whole || !ShortOfItsPlaces()) return false;
                _next = _cursor.Next;
                WantTheRest();
            }

            if (!_run.MayReadMore()) return false;
            int b = _next--;
            _blocks[b] = Read;
            _run.CountRows(ReadBlockOfTraces(b, buffers));
            return !_run.Exhausted;
        }

        private bool Selectable(int block) => _cursor.Allowed is null || _cursor.Allowed.Contains((uint)block);

        private void WantTheRest()
        {
            _whole = true;
            for (int b = _lowest; b <= _next; b++)
                if (_blocks[b] != Read && Selectable(b)) _blocks[b] = Wanted;
        }

        private bool ShortOfItsPlaces()
        {
            for (int k = 0; k < _run.Expected.Length; k++)
                if (_run.Met[k] < _run.Expected[k]) return true;
            return false;
        }

        private int ReadBlockOfTraces(int block, ScanBuffers buffers)
        {
            var raw = ReadBlock(_cursor.Stream.SafeFileHandle, _cursor.Offsets[block], _cursor.Stream.Name, (uint)block, buffers);
            _run.BlockDecoded?.Invoke((uint)block);
            if (_cursor.Version < 3)
            {
                ScanBlockV2(raw, _run);
                return V3BlockSpans;   // not counted out: charged as a full block
            }

            int rows = IndexRows(raw, buffers);
            for (int i = 0; i < rows && !_run.Exhausted; i++)
            {
                var trace = TraceIdAt(raw, buffers.RowAt[i]);
                int key   = _run.PlaceOfKey(TraceIndexFile.KeyOf(trace));
                if (key < 0) continue;
                _run.Met[key]++;
                long ts = buffers.RowStart[i];
                if (ts < _run.FromNano || ts > _run.ToNano || !_run.Wants(trace)) continue;
                ScanRowV3(raw, buffers.RowAt[i], ts, _run);
            }
            return rows;
        }

        public void Dispose() => _cursor.Dispose();
    }

    /// <summary>The trace id of the v3 row at <paramref name="at"/> — its first field — and nothing else of it.</summary>
    private static TraceId TraceIdAt(ReadOnlyMemory<byte> raw, int at)
    {
        var r = new MessagePackReader(raw[at..]);
        r.ReadArrayHeader();
        if (r.ReadBytes() is not { } id) return default;
        Span<byte> b = stackalloc byte[16];
        CopyFixed(id, b);
        return TraceId.Parse(b);
    }
}
