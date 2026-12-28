using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Ameto.Columnar;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// Makes one segment file of several.
///
/// <para>A PAGE IS TAKEN OVER AS IT LIES, with its index and its figures: what is in it does not
/// change by lying in another file. Only pages that came out small are taken apart, the spans of
/// some of them put in order together, and written as pages that are full. So a merge costs about
/// what copying does, and holds in memory the spans of two pages at most, or of one when they are
/// large, whatever it merges.</para>
///
/// <para>Everything else a file says adds up: the figures, the grid, the calls. Of the outlines of a
/// trace cut between the files those stay that are gone by (<see cref="TracePart"/>), mostly the one that was made last alone, until the trace
/// is all in one page. Which ones that are has to be known
/// beforehand; the outlines themselves are read at the end, a block at a time, and written as they are read.</para>
///
/// <para>One with fewer spans than the new file has rows of the trace in its time does not stay either: some flush
/// could not look for the rest. Of a trace without an outline all rows are read, and the next flush it goes on in
/// makes one of them. SO IT IS TO BE when any of the rows here came after the last of the outlines was made, in a file that had none:
/// who looks for the trace finds an outline and those rows in one file now, and nothing would say any more
/// which was there first. The outlines stay, for the list, and say that they are not to be gone by (<see cref="OutlineLacks.WhatCameLater"/>).</para>
///
/// <para>So of the traces that are cut it holds some numbers each, and of the calls no page counts all of them.
/// Files with more of either than there is room for are not merged (<see cref="MergePlan"/>).</para>
/// </summary>
internal sealed class SpanSegmentMerge : IDisposable
{
    private readonly IReadOnlyList<SpanSegment> _sources;
    private readonly PageSize          _size;
    private readonly SpanSegmentWriter _writer;
    private readonly SpanPageCutter    _cutter;
    private readonly SpanReadSession   _read = SpanReadSession.Rent();
    private readonly SpanStringPools?  _pools;

    /// <summary>The file being read, null while the new one is written: whose a fault is.</summary>
    private SpanSegment? _reading;

    private readonly PooledBytes  _index = new(), _figures = new();
    private readonly Pooled<uint> _hashes = new();

    /// <summary>The blocks of outlines the sources have.</summary>
    private readonly List<(int Source, int Number)> _blocks = [];

    /// <summary>An outline of a trace.</summary>
    private struct Outline(TracePart about, int block, int row)
    {
        public readonly TracePart About = about;

        /// <summary>Where it is: in which of the blocks, and where in that.</summary>
        public readonly int Block = block, Row = row;


        /// <summary>
        /// A newer one meets it. An older one in another file that has no row for the sake of this one alone gets it back when this one does not stay; but the newer one was made of the
        /// rows there were, and those beside the older one were among them. Only when a file was away then does it not meet that too.
        /// </summary>
        public bool IsOutdated;

        /// <summary>How many of its spans the new pages have so far, and how many of these pages.</summary>
        private int _met, _pages;

        /// <summary>Whether it goes into the new file: not when all its spans are in one page of that, and not when there are more of them than it knows of.</summary>
        public readonly bool Stays => !IsOutdated && (_met < About.Spans || (_met == About.Spans && _pages > 1));

        /// <summary>One of the new pages has spans of the trace that started at these times, which are in order.</summary>
        public void Meet(ReadOnlySpan<long> starts)
        {
            int count = CountTo(starts, About.Last) - (About.First == long.MinValue ? 0 : CountTo(starts, About.First - 1));
            if (count == 0) return;
            _met += count;
            _pages++;
        }

        private static int CountTo(ReadOnlySpan<long> starts, long time)
        {
            int from = 0, to = starts.Length;
            while (from < to)
            {
                int middle = (from + to) >>> 1;
                if (starts[middle] <= time) from = middle + 1;
                else to = middle;
            }
            return from;
        }
    }

    /// <summary>A trace the sources have outlines of.</summary>
    private struct Cut
    {
        public Outline First;

        /// <summary>Mostly none: that a newer one is of all the time of an older one is seen at once.</summary>
        public List<Outline>? Others;

        /// <summary>The sources with an outline of it that knew of its spans there, a bit each. Those from the 65th on are not told apart, and count as without.</summary>
        public ulong Said;

        /// <summary>The last of the files that spans of it came in, as far as these say.</summary>
        public long Came;

        /// <summary>Whether an outline that stays was made after the last of the spans came. One that a merge before this put <see cref="OutlineLacks.WhatCameLater"/> to never was.</summary>
        public readonly bool IsSaidLast
        {
            get
            {
                long made = First.Stays ? First.About.Made : 0;
                foreach (ref readonly var other in CollectionsMarshal.AsSpan(Others))
                    if (other.Stays) made = Math.Max(made, other.About.Made);
                return made >= Came;
            }
        }
    }

    private readonly Dictionary<TraceId, Cut> _cut = [];

    // The spans of the small pages in hand, and of each whether it lay in its page with its parent, and its call was counted there.
    private readonly SpanRows         _spans   = new();
    private readonly List<bool>       _counted = [];
    private readonly SpanOrder        _order   = new();
    private readonly Pooled<long>     _starts  = new();

    private SpanSegmentMerge(string path, IReadOnlyList<SpanSegment> sources, SpanStringPools? pools, int zstdQuality, PageSize size)
    {
        _sources = sources;
        _pools   = pools;
        _size    = size;
        _writer  = new SpanSegmentWriter(path, zstdQuality);
        _cutter  = new SpanPageCutter(zstdQuality, size, _writer.Add, _writer.Late);
    }

    /// <summary>A page is worth taking apart when it has not half the rows a page is to have, and was not closed for its size.</summary>
    private bool IsSmall(in PageEntry page) => page.Rows < _size.Rows / 2 && page.AttributeBytes < _size.FullAt(page.Rows, page.AttributeBytes) / 2;

    /// <summary>Writes the file and opens it, held once, by the caller.</summary>
    /// <param name="path">The temporary name to write under.</param>
    /// <param name="sources">The files to merge, held by the caller.</param>
    /// <param name="replaced">The names the sources stand for whose files are still there: the new file stands for them too.</param>
    /// <exception cref="SegmentReadException">One of the sources could not be read.</exception>
    public static SpanSegment Write(string path, IReadOnlyList<SpanSegment> sources, IEnumerable<string> replaced, SpanStringPools? pools,
                                    int zstdQuality, PageSize? pageSize = null, CancellationToken ct = default)
    {
        using var merge = new SpanSegmentMerge(path, sources, pools, zstdQuality, pageSize ?? PageSize.Standard);
        try
        {
            return merge.Run(replaced, ct);
        }
        catch (Exception fault) when (merge._reading is not null && SpanSegment.IsReadFault(fault))
        {
            throw new SegmentReadException(merge._reading, fault);
        }
    }

    private SpanSegment Run(IEnumerable<string> replaced, CancellationToken ct)
    {
        _cut.EnsureCapacity((int)Math.Min(_sources.Sum(static s => s.CutTraces), MergePlan.MostOutlines));      // to grow would take half as much again
        for (int s = 0; s < _sources.Count; s++)
        {
            ct.ThrowIfCancellationRequested();
            var source = _sources[s];
            ReadParts(s);
            _writer.Replaces.Add(source.Name);
            _writer.Written    = Math.Max(_writer.Written, source.Facts.Written);
            _writer.Generation = Math.Max(_writer.Generation, source.Facts.Generation);
            _writer.TermFrom   = Math.Max(_writer.TermFrom ?? long.MinValue, source.Facts.TermFrom);
        }
        _writer.Late.LetTake();
        foreach (string name in replaced)
            if (!_writer.Replaces.Contains(name)) _writer.Replaces.Add(name);

        foreach (var step in Steps())
        {
            ct.ThrowIfCancellationRequested();
            if (step.Count == 1) Copy(step[0].Source, step[0].Page);
            else Remake(step);
        }

        CopyOutlines(ct);
        return _writer.Finish();
    }

    /// <summary>What of a source adds up, and which traces it has an outline of.</summary>
    private void ReadParts(int number)
    {
        var source = _reading = _sources[number];
        if (source.TryOpen(SegmentPart.Grid, _read, out var table)) _writer.Grid.Add(table);
        if (source.TryOpen(SegmentPart.LateCalls, _read, out table)) _writer.Late.Add(table);
        for (int b = 0; b < source.Outlines.Length; b++)
        {
            var outlines = source.OpenOutlines(b, _read);
            var ids      = outlines.TraceIds;
            for (int i = 0; i < ids.Length; i++)
            {
                var about   = new TracePart(outlines.Generations[i], outlines.SpanCounts[i], outlines.FirstStarts[i], outlines.LastStarts[i]);
                var outline = new Outline(about, _blocks.Count, i);
                ref var its = ref CollectionsMarshal.GetValueRefOrAddDefault(_cut, ids[i], out bool isKnown);
                if (isKnown) Take(ref its, outline);
                else its.First = outline;
                if (outlines.Lacks[i] == (int)OutlineLacks.WhatCameLater) continue;       // there is more in this file than it knows of
                its.Said |= BitOf(number);
                its.Came  = Math.Max(its.Came, about.Made);
            }
            _blocks.Add((number, b));
        }
        _reading = null;
    }

    private static ulong BitOf(int source) => source < 64 ? 1UL << source : 0;

    /// <summary>Takes an outline of a trace that has some already.</summary>
    private static void Take(ref Cut its, Outline outline)
    {
        if (its.First.About.IsForAllOf(in outline.About)) return;
        if (its.Others is null && outline.About.IsForAllOf(in its.First.About))
        {
            its.First = outline;
            return;
        }
        its.Others ??= [];
        its.Others.Add(its.First);
        foreach (ref var other in CollectionsMarshal.AsSpan(its.Others))
        {
            if (!other.About.Meets(outline.About.First, outline.About.Last)) continue;
            if (outline.About.IsNewerThan(in other.About)) other.IsOutdated = true;
            else outline.IsOutdated = true;
        }
        its.First = outline;
    }

    /// <summary>Writes the outlines of the traces that are cut still. The blocks they are read from come by their time, so that those written are each of some time too.</summary>
    private void CopyOutlines(CancellationToken ct)
    {
        var order = new (long End, int Block)[_blocks.Count];
        for (int b = 0; b < order.Length; b++) order[b] = (_sources[_blocks[b].Source].Outlines[_blocks[b].Number].Starts.To, b);
        Array.Sort(order);
        foreach (var (_, block) in order)
        {
            ct.ThrowIfCancellationRequested();
            var source   = _reading = _sources[_blocks[block].Source];
            var outlines = source.OpenOutlines(_blocks[block].Number, _read);
            for (int i = 0; i < outlines.RowCount; i++)
            {
                ref var its = ref CollectionsMarshal.GetValueRefOrNullRef(_cut, outlines.TraceIds[i]);
                if (!IsToStay(in its, block, i)) continue;
                var outline = outlines.Outline(i, _pools);
                if (!its.IsSaidLast) outline.Lacks = OutlineLacks.WhatCameLater;
                _reading = null;
                _writer.Add(outline);
                _reading = source;
            }
            _reading = null;
        }

        static bool IsToStay(in Cut its, int block, int row)
        {
            if (its.First.Block == block && its.First.Row == row) return its.First.Stays;
            foreach (ref readonly var other in CollectionsMarshal.AsSpan(its.Others))
                if (other.Block == block && other.Row == row) return other.Stays;
            return false;
        }
    }

    /// <summary>
    /// The pages of all sources by when their first span started: each large one alone, and the small
    /// ones together, up to two pages' worth of rows or one page's of attributes at a time: less than
    /// a trace is cut at, so that none is cut by being put together anew.
    /// </summary>
    private List<List<(int Source, int Page)>> Steps()
    {
        var pages = new List<(long Start, int Source, int Page)>();
        for (int s = 0; s < _sources.Count; s++)
            for (int p = 0; p < _sources[s].Pages.Length; p++) pages.Add((_sources[s].Pages[p].Starts.From, s, p));
        pages.Sort();

        var steps = new List<List<(int, int)>>();
        List<(int, int)>? small = null;
        long rows = 0, bytes = 0;
        foreach (var (_, source, page) in pages)
        {
            ref readonly var entry = ref _sources[source].Pages[page];
            if (!IsSmall(in entry))
            {
                steps.Add([(source, page)]);
                continue;
            }
            rows  += entry.Rows;
            bytes += entry.AttributeBytes;
            if (small is null || rows > 2 * _size.Rows || bytes >= Math.Min(_size.FullAt(rows, bytes), 2 * _size.HeavyBytes))
            {
                steps.Add(small = []);
                (rows, bytes) = (entry.Rows, entry.AttributeBytes);
            }
            small.Add((source, page));
        }
        return steps;
    }

    private void Copy(int source, int number)
    {
        var from = _reading = _sources[source];
        from.ReadStored(number, _read.PageBytes, _index, _figures);
        var page = _read.Page;
        page.Open(_read.PageBytes.WrittenMemory);
        page.CheckStreams();                     // damage is not to be handed on as a file that is sound
        CheckStreams(_index);
        CheckStreams(_figures);
        var ids    = page.TraceIds;
        var first  = page.FirstRows;
        var hashes = _hashes.Resize(ids.Length);
        for (int i = 0; i < ids.Length; i++)
        {
            hashes[i] = TraceDirectory.HashOf(ids[i]);
            if (IsCut(ids[i], source)) Meet(ids[i], page.Starts[first[i]..first[i + 1]]);
        }
        _reading = null;
        _writer.Copy(from.Pages[number], _read.PageBytes.Written, _index.WrittenMemory, _figures.WrittenMemory, hashes);

        void CheckStreams(PooledBytes part)
        {
            _read.Table.Open(part.WrittenMemory);
            _read.Table.CheckStreams();
        }
    }

    private void Remake(List<(int Source, int Page)> small)
    {
        _counted.Clear();
        foreach (var (source, number) in small)
        {
            _reading    = _sources[source];
            var page    = _reading.OpenPage(number, _read);
            var first   = page.FirstRows;
            var parents = page.Parents;
            for (int t = 0; t + 1 < first.Length; t++)
            {
                IsCut(page.TraceIds[t], source);
                for (int row = first[t]; row < first[t + 1]; row++)
                {
                    page.CopyTo(_spans, row, t, _pools);
                    _counted.Add(parents[row] >= 2);
                }
            }
        }
        _reading = null;
        _read.GiveBack();                        // the builder is to have the room the last page read took
        var spans = _spans.All;
        _order.Sort(spans);
        _cutter.Expect(spans.Count);
        var pageOf = new List<int>();
        for (int t = 0; t < _order.TraceCount; t++)
        {
            if (t == _order.FirstLong) _cutter.Finish();
            var rows = _order.RowsOf(t);
            var id   = spans[rows[0]].TraceId;
            _cutter.Add(id, rows, spans, pageOf, _counted);
            Debug.Assert(pageOf.Count == 0, "What is in hand is less than what a trace is cut at.");
            if (!_cut.ContainsKey(id)) continue;
            var starts = _starts.Resize(rows.Length);
            for (int i = 0; i < starts.Length; i++) starts[i] = spans[rows[i]].StartTimeUnixNano;
            Meet(id, starts);
        }
        _cutter.Finish();
        _spans.Clear();
    }

    /// <summary>Whether a trace that has spans in one of the sources is one that was cut. If it is, these came no later than the file: with it, when no outline there knew of them.</summary>
    private bool IsCut(TraceId trace, int source)
    {
        if (_cut.Count == 0) return false;
        ref var its = ref CollectionsMarshal.GetValueRefOrNullRef(_cut, trace);
        if (Unsafe.IsNullRef(ref its)) return false;
        if ((its.Said & BitOf(source)) == 0) its.Came = Math.Max(its.Came, _sources[source].Facts.Generation);
        return true;
    }

    /// <summary>A page of the new file has spans of a trace that was cut, which started at these times.</summary>
    private void Meet(TraceId trace, ReadOnlySpan<long> starts)
    {
        ref var its = ref CollectionsMarshal.GetValueRefOrNullRef(_cut, trace);
        its.First.Meet(starts);
        foreach (ref var other in CollectionsMarshal.AsSpan(its.Others)) other.Meet(starts);
    }

    public void Dispose()
    {
        _cutter.Dispose();
        _writer.Dispose();
        _index.Dispose();
        _figures.Dispose();
        _hashes.Dispose();
        _starts.Dispose();
        _order.Dispose();
        SpanReadSession.Return(_read);
    }
}
