using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Ameto.Core;
using MessagePack;
using Xunit;

namespace Ameto.Storage.Tests;

/// <summary>
/// v7 cuts a segment into INDEX GROUPS so index-build memory is bounded by a group rather
/// than by the file. That moves the index sections into the middle of the file, between
/// blocks — the one change that could make a segment unreadable or silently truncate it —
/// so every event is compared field by field against what was written, and the group
/// directory is checked to actually PARTITION the file rather than merely describe part of it.
/// </summary>
public sealed class SegmentIndexGroupTests : IDisposable
{
    private const int  Events      = 3_000;
    private const long GroupBudget = 256 * 1024;   // forces many groups out of a small file

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-groups-" + Guid.NewGuid().ToString("N"));
    private readonly long   _base = new DateTimeOffset(2026, 7, 30, 9, 0, 0, TimeSpan.Zero).UtcTicks;

    public SegmentIndexGroupTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private long TickAt(int i) => _base + i * TimeSpan.TicksPerSecond;

    // ── Round trip ────────────────────────────────────────────────────────────

    [Fact]
    public void EveryEventSurvivesAMultiGroupSegmentByteForByte()
    {
        var (path, expected, groupCount) = BuildSegment(GroupBudget);
        Assert.True(groupCount > 3, $"test is meaningless with {groupCount} group(s)");

        var read = ReadAll(path);
        Assert.Equal(expected.Count, read.Count);

        for (int i = 0; i < expected.Count; i++)
        {
            var e = expected[i];
            var a = read[i];
            Assert.Equal(e.Id,       a.Id.RawValue);
            Assert.Equal(e.Ticks,    a.Timestamp.UtcTicks);
            Assert.Equal(e.Level,    a.Level);
            Assert.Equal(e.Template, a.MessageTemplate);
            Assert.Equal(e.Service,  a.ServiceName);
            Assert.True(e.Props.AsSpan().SequenceEqual(a.RawProperties.Span),
                $"properties differ at ordinal {i}");
        }
    }

    /// <summary>
    /// The same events written as one group and as many must produce the same rows in the
    /// same order — grouping is an index-layout change, not a data change.
    /// </summary>
    [Fact]
    public void GroupingDoesNotChangeWhatTheSegmentContains()
    {
        var (grouped, _, groupCount) = BuildSegment(GroupBudget, "grouped.seg");
        var (single,  _, singleCount) = BuildSegment(long.MaxValue, "single.seg");

        Assert.True(groupCount > 3);
        Assert.Equal(1, singleCount);

        var a = ReadAll(grouped);
        var b = ReadAll(single);
        Assert.Equal(b.Select(e => e.Id.RawValue).ToArray(), a.Select(e => e.Id.RawValue).ToArray());
        Assert.Equal(b.Select(e => e.Timestamp.UtcTicks).ToArray(), a.Select(e => e.Timestamp.UtcTicks).ToArray());
    }

    // ── Group directory ───────────────────────────────────────────────────────

    /// <summary>
    /// The directory must partition the file: blocks and ordinals contiguous from 0, counts
    /// summing to the header's, every group carrying its own three sections. A gap here is
    /// events that no query can ever reach.
    /// </summary>
    [Fact]
    public void TheDirectoryPartitionsTheFile()
    {
        var (path, expected, _) = BuildSegment(GroupBudget);
        using var reader = SegmentReader.Open(path);
        var groups = reader.Groups;

        int  nextBlock   = 0;
        uint nextOrdinal = 0;
        uint total       = 0;
        for (int g = 0; g < groups.Length; g++)
        {
            var grp = groups[g];
            Assert.Equal(nextBlock,   grp.FirstBlock);
            Assert.Equal(nextOrdinal, grp.FirstOrdinal);
            Assert.True(grp.BlockCount > 0, $"group {g} owns no blocks");
            Assert.True(grp.EventCount > 0, $"group {g} owns no events");

            // Sections are per group and distinct — group 0's bloom must not be group 1's.
            Assert.True(grp.InvertedOffset > 0, $"group {g} has no inverted section");
            Assert.True(grp.TrigramOffset  > grp.InvertedOffset);
            Assert.True(grp.BloomOffset    > grp.TrigramOffset);

            nextBlock   += grp.BlockCount;
            nextOrdinal += grp.EventCount;
            total       += grp.EventCount;
        }

        Assert.Equal(reader.Info.EventCount, total);
        Assert.Equal((uint)expected.Count,   total);
    }

    /// <summary>
    /// A group owns whole pages and is sealed between two, so it may run past its budget — the
    /// budget being what bounds the memory its index is built in — by less than one page, and by
    /// no more. Asked at the production page size on purpose: the rest of this class runs at the
    /// assembly's 64 KB cut (see <c>TestPageSize</c>), where the question is never close.
    ///
    /// <para>The other half is that a budget does not cut pages short. A budget smaller than a
    /// page gives a group to every page; it must not give a page to every row, which is what a
    /// writer that ended the open page at the budget did with the one-byte budget the query
    /// tests use to get a group per block.</para>
    /// </summary>
    [Fact]
    public void AGroupRunsLessThanAPagePastItsBudgetAndABudgetCutsNoPageShort()
    {
        int pageRows  = Ameto.Storage.Columnar.PageBuilder.DefaultMaxRows;
        int pageBytes = Ameto.Storage.Columnar.PageBuilder.DefaultMaxBytes;

        // What the writer reckons a row costs: the fixed columns and the content.
        static long Cost(Row r) => SegmentWriter.FixedRowCostBytes
                                 + System.Text.Encoding.UTF8.GetByteCount(r.Template)
                                 + System.Text.Encoding.UTF8.GetByteCount(r.Service)
                                 + r.Props.Length;

        foreach (long budget in new[] { GroupBudget, 1L })
        {
            var (path, expected, sealedGroups) = BuildSegment(budget, $"production-pages-{budget}.seg", pageRows, pageBytes);
            using var reader = SegmentReader.Open(path);
            var groups = reader.Groups;
            Assert.Equal(sealedGroups, groups.Length);

            long dearest = expected.Max(Cost);
            long whole   = expected.Sum(Cost);
            Assert.True(whole > 2L * pageBytes, $"the fixture is {whole} B of rows, not two pages of {pageBytes} B");

            int blocks = 0;
            for (int gi = 0; gi < groups.Length; gi++)
            {
                var grp = groups[gi];
                long staged = 0;
                for (uint o = grp.FirstOrdinal; o < grp.FirstOrdinal + grp.EventCount; o++) staged += Cost(expected[(int)o]);

                Assert.True(staged < budget + pageBytes + dearest,
                    $"group {gi} holds {staged} B of rows against a budget of {budget} B and a page of {pageBytes} B");
                blocks += grp.BlockCount;
            }

            // No page was cut short for the budget: every page but the file's last is as full as
            // the page size lets it be, whatever the budget.
            Assert.Equal(reader.BlockCount, blocks);
            for (int b = 0; b < reader.BlockCount - 1; b++)
            {
                uint first = reader.FirstOrdinalOfBlock(b), next = reader.FirstOrdinalOfBlock(b + 1);
                long staged = 0;
                for (uint o = first; o < next; o++) staged += Cost(expected[(int)o]);
                Assert.True(next - first == pageRows || staged + dearest > pageBytes,
                    $"page {b} ends at {next - first} rows and {staged} B with budget {budget}: neither its {pageRows} rows nor its {pageBytes} B");
            }

            // And the file is whole.
            var read = ReadAll(path);
            Assert.Equal(expected.Count, read.Count);
            for (int i = 0; i < expected.Count; i++)
            {
                Assert.Equal(expected[i].Id, read[i].Id.RawValue);
                Assert.True(expected[i].Props.AsSpan().SequenceEqual(read[i].RawProperties.Span), $"properties differ at row {i}");
            }
        }
    }

    /// <summary>
    /// A group's MinTs/MaxTs must BOUND its rows exactly — the prefilter drops a group's
    /// index sections on those two numbers alone, so a bound that is too tight loses rows.
    /// </summary>
    [Fact]
    public void GroupTimeBoundsContainExactlyTheGroupsEvents()
    {
        var (path, expected, _) = BuildSegment(GroupBudget);
        using var reader = SegmentReader.Open(path);

        var groups = reader.Groups;
        for (int g = 0; g < groups.Length; g++)
        {
            var grp = groups[g];
            long lo = long.MaxValue, hi = long.MinValue;
            for (uint o = grp.FirstOrdinal; o < grp.FirstOrdinal + grp.EventCount; o++)
            {
                long ts = expected[(int)o].Ticks;
                if (ts < lo) lo = ts;
                if (ts > hi) hi = ts;
            }
            Assert.Equal(lo, grp.MinTs);
            Assert.Equal(hi, grp.MaxTs);
        }
    }

    // ── Windowed reads over a multi-group segment ─────────────────────────────

    [Fact]
    public void WindowedReadsMatchABruteForceScan()
    {
        var (path, _, _) = BuildSegment(GroupBudget);
        var all = ReadAll(path);

        (int From, int To)[] windows =
        [
            (0, 0), (0, 1), (0, Events - 1), (7, 9), (100, 900),
            (1499, 1501), (2000, 2000), (Events - 2, Events - 1), (Events - 1, Events - 1),
        ];

        foreach (var (from, to) in windows)
        {
            long f = TickAt(from), t = TickAt(to);
            var expect = all.Where(e => e.Timestamp.UtcTicks >= f && e.Timestamp.UtcTicks <= t)
                            .Select(e => e.Id.RawValue).OrderBy(x => x).ToList();
            var got = Read(path, new DateTimeOffset(f, TimeSpan.Zero), new DateTimeOffset(t, TimeSpan.Zero))
                            .Select(e => e.Id.RawValue).OrderBy(x => x).ToList();
            Assert.Equal(expect, got);
        }
    }

    /// <summary>Candidate ordinals are FILE-global, so they must resolve across group edges.</summary>
    [Fact]
    public void CandidateOrdinalsResolveAcrossGroupBoundaries()
    {
        var (path, expected, _) = BuildSegment(GroupBudget);
        using var reader = SegmentReader.Open(path);

        // One ordinal on each side of every group boundary, plus the file's first and last.
        var wanted = new List<uint> { 0, (uint)(expected.Count - 1) };
        var groups = reader.Groups;
        for (int g = 1; g < groups.Length; g++)
        {
            wanted.Add(groups[g].FirstOrdinal - 1);
            wanted.Add(groups[g].FirstOrdinal);
        }
        var cands = wanted.Distinct().OrderBy(x => x).ToArray();

        var got = Drain(reader.ReadEventsAsync(cands, null, null, false, default));
        Assert.Equal(cands.Length, got.Count);
        for (int i = 0; i < cands.Length; i++)
            Assert.Equal(expected[(int)cands[i]].Id, got[i].Id.RawValue);
    }

    /// <summary>
    /// The caller makes no ordering promise about candidates. QueryExecutor's trigram
    /// narrowing hands back a <c>HashSet&lt;uint&gt;</c>'s enumeration order, which is
    /// unspecified by contract, and the reader's block window (LowerBound) and row walk
    /// (a single cursor advancing alongside ascending ordinals) both need ascending input —
    /// so ReadEventsAsync sorts a clone of what it is given.
    ///
    /// <para>Every other candidate test in the suite passes an already-sorted array, so
    /// deleting that sort broke nothing anyone would notice until a query quietly returned
    /// fewer rows than the index proved it should. This feeds shuffles instead, and checks
    /// the caller's own array is left alone — the clone is why the sort is safe to do.</para>
    /// </summary>
    [Fact]
    public void UnsortedCandidatesReturnTheSameRowsAndTheCallersArrayIsNotReordered()
    {
        var (path, expected, groupCount) = BuildSegment(GroupBudget);
        Assert.True(groupCount > 3, $"test is meaningless with {groupCount} group(s)");
        using var reader = SegmentReader.Open(path);

        // Spread across group and block edges so a mis-stepped cursor loses rows rather
        // than happening to land right.
        var wanted = new List<uint> { 0, 1, (uint)(expected.Count - 1) };
        var groups = reader.Groups;
        for (int g = 1; g < groups.Length; g++)
        {
            wanted.Add(groups[g].FirstOrdinal - 1);
            wanted.Add(groups[g].FirstOrdinal);
            wanted.Add(groups[g].FirstOrdinal + 7);
        }
        var sorted = wanted.Distinct().Where(o => o < expected.Count).OrderBy(x => x).ToArray();

        var baseline = Drain(reader.ReadEventsAsync(sorted, null, null, false, default));
        Assert.Equal(sorted.Length, baseline.Count);

        var rng = new Random(20260808);
        for (int trial = 0; trial < 16; trial++)
        {
            var shuffled = (uint[])sorted.Clone();
            for (int i = shuffled.Length - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
            }
            var snapshot = (uint[])shuffled.Clone();

            var got = Drain(reader.ReadEventsAsync(shuffled, null, null, false, default));

            Assert.Equal(baseline.Count, got.Count);
            for (int i = 0; i < baseline.Count; i++)
                Assert.Equal(baseline[i].Id.RawValue, got[i].Id.RawValue);
            Assert.Equal(snapshot, shuffled);   // the reader sorted a clone, not the caller's array
        }
    }

    // ── Backward compatibility ────────────────────────────────────────────────

    // What a v4-v6 file — and now a v7 one — looks like to this reader, one group over the
    // whole file with its sections where the footer or the directory says, is asserted in
    // LegacySegmentFormatTests on files written in those formats. The test that stood here made
    // its v6 file by stamping the version over a file of the current writer, which only worked
    // while the blocks of the two were the same bytes.

    // ── Fixtures ──────────────────────────────────────────────────────────────

    private readonly record struct Row(ulong Id, long Ticks, LogLevel Level, string Template, string Service, byte[] Props);

    /// <summary>
    /// Writes a segment through the group path. The index sections are stand-in bytes that
    /// identify their group — this file exercises the ENVELOPE (offsets, directory, block
    /// ownership); the real index build over groups is covered in Ameto.Perf, which can
    /// reference the indexing layer.
    /// </summary>
    private (string Path, List<Row> Rows, int Groups) BuildSegment(
        long groupBudget, string name = "0-1-0-0.seg", int? pageRows = null, int? pageBytes = null,
        SegmentIndexSinkFactory? sink = null)
    {
        var pool = new StringInternPool();
        using var hot = new HotTierSegment(Events + 1, (long)Events * 640 + (8L << 20));

        int tmplIdx = pool.Intern("group event {n}");
        string tmpl = pool.Get(tmplIdx);
        int svcIdx  = pool.Intern("Svc.Group");

        var rows = new List<Row>(Events);
        var buf  = new ArrayBufferWriter<byte>(512);
        for (int i = 0; i < Events; i++)
        {
            buf.ResetWrittenCount();
            var w = new MessagePackWriter(buf);
            w.WriteMapHeader(2);
            w.Write("n");   w.Write((long)i);
            w.Write("pad"); w.Write(new string((char)('a' + i % 26), 300));
            w.Flush();
            var props = buf.WrittenSpan.ToArray();

            var h = new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)i).RawValue,
                TimestampUtcTicks        = TickAt(i),
                Level                    = LogLevel.Information,
                MessageTemplatePoolIndex = tmplIdx,
                ServiceNamePoolIndex     = svcIdx,
            };
            Assert.True(hot.TryWrite(h, props, tmpl));
            rows.Add(new Row(h.Id, h.TimestampUtcTicks, h.Level, tmpl, "Svc.Group", props));
        }
        hot.Freeze();

        rows.Sort(static (a, b) => a.Ticks != b.Ticks ? a.Ticks.CompareTo(b.Ticks) : a.Id.CompareTo(b.Id));

        string path = Path.Combine(_dir, name);
        int groups  = 0;
        using (var sw = new SegmentWriter(path, groupBudget)
               {
                   PageRows     = pageRows  ?? SegmentWriter.DefaultPageRows,
                   PageBytesCut = pageBytes ?? SegmentWriter.DefaultPageBytesCut,
               })
        {
            sw.WriteEvents(hot, pool, SegmentWriter.ComputeSortOrder(hot), sink ?? ((_, _) => new StubSink(() => ++groups)));
            sw.Finalise(new NodeId(0), new SegmentId(1UL));
        }
        return (path, rows, groups);
    }

    /// <summary>
    /// A group's bloom filter is allocated from a forecast made at its FIRST EVENT and can never
    /// be resized, so the forecast has to survive an unrepresentative first row. Sizing it from
    /// that row's own cost let one fat event shrink the whole file's filter by the ratio of its
    /// size to the rest — measured elsewhere at 36× on a 20,000-event segment, which saturates
    /// the filter and leaves the prefilter rejecting nothing.
    /// </summary>
    [Fact]
    public void AFatFirstRowDoesNotShrinkTheGroupsEventForecast()
    {
        var pool = new StringInternPool();
        using var hot = new HotTierSegment(Events + 2, (long)Events * 640 + (16L << 20));
        int    tmplIdx = pool.Intern("group event {n}");
        string tmpl    = pool.Get(tmplIdx);

        for (int i = 0; i <= Events; i++)
        {
            var buf = new ArrayBufferWriter<byte>(512);
            var w   = new MessagePackWriter(buf);
            w.WriteMapHeader(2);
            w.Write("n");   w.Write((long)i);
            w.Write("pad"); w.Write(new string('x', i == 0 ? 120 * 1024 : 300));   // one fat row, first
            w.Flush();
            Assert.True(hot.TryWrite(new LogEventHeader
            {
                Id                       = new EventId(0u, (uint)i).RawValue,
                TimestampUtcTicks        = TickAt(i),
                Level                    = LogLevel.Information,
                MessageTemplatePoolIndex = tmplIdx,
            }, buf.WrittenSpan, tmpl));
        }
        hot.Freeze();

        var estimates = new List<int>();
        using (var sw = new SegmentWriter(Path.Combine(_dir, "fat-first.seg"),
                                          SegmentWriter.DefaultGroupPayloadBudgetBytes))
        {
            sw.WriteEvents(hot, pool, SegmentWriter.ComputeSortOrder(hot),
                           (n, _) => { estimates.Add(n); return new StubSink(() => 1); });
            sw.Finalise(new NodeId(0), new SegmentId(1UL));
        }

        // One group at the production budget, forecast at the source's own remaining count
        // (which excludes the event already in the writer's hand, hence Events and not Events+1)
        // rather than at what one 120 KB row suggests the budget affords — that would be 546.
        Assert.Single(estimates);
        Assert.True(estimates[0] >= Events,
            $"forecast {estimates[0]} for a {Events + 1}-event group — the fat first row shrank it");
    }

    // ── A section read where it lies ──────────────────────────────────────────────────

    /// <summary>
    /// A section read in the mapped file is the section a rent copies out of it, byte for byte,
    /// and each group's own: the stub's sections differ from group to group.
    /// </summary>
    [Fact]
    public void ASectionReadWhereItLiesIsTheSectionARentCopies()
    {
        var (path, _, _) = BuildSegment(GroupBudget);
        using var reader = SegmentReader.Open(path);
        Assert.True(reader.Groups.Length > 2, $"{reader.Groups.Length} groups");

        var seenBefore = new HashSet<string>();
        for (int g = 0; g < reader.Groups.Length; g++)
        {
            byte[]? seen = null;
            int length = reader.ReadIndexSection(g, ref seen, static (ReadOnlySpan<byte> section, ref byte[]? copy) =>
            {
                copy = section.ToArray();
                return section.Length;
            });

            using var rented = reader.RentInvertedIndexBytes(g);
            Assert.True(length > 0);
            Assert.Equal(rented.Span.Length, length);
            Assert.Equal(rented.Span.ToArray(), seen);
            Assert.Equal(reader.IndexSectionLead(g), BinaryPrimitives.ReadUInt32LittleEndian(seen));
            Assert.True(seenBefore.Add(Convert.ToHexString(seen!)), $"group {g} was handed another group's section");
        }
    }

    /// <summary>A group with no first section hands over no bytes, once, and its lead reads as none.</summary>
    [Fact]
    public void AGroupWithoutAFirstSectionHandsOverNoBytes()
    {
        var (path, _, _) = BuildSegment(GroupBudget, sink: static (_, _) => new LastSectionOnlySink());
        using var reader = SegmentReader.Open(path);
        Assert.True(reader.Groups.Length > 2, $"{reader.Groups.Length} groups");

        // A run that puts its own index under every segment (AMETO_TEST_INDEX) replaces the sink:
        // there the premise is gone and the case says nothing.
        if (SegmentWriter.SinkFactoryOverride is not null) return;

        for (int g = 0; g < reader.Groups.Length; g++)
        {
            Assert.Equal(0L, reader.Groups[g].InvertedOffset);
            Assert.True(reader.Groups[g].BloomOffset > 0);

            int calls  = 0;
            int length = reader.ReadIndexSection(g, ref calls, static (ReadOnlySpan<byte> section, ref int n) =>
            {
                n++;
                return section.Length;
            });
            Assert.Equal(0, length);
            Assert.Equal(1, calls);
            Assert.Equal(0u, reader.IndexSectionLead(g));
        }
    }

    /// <summary>
    /// A section whose length says it runs past the end of the file hands over no bytes: the
    /// span it would be is not one the mapping has.
    /// </summary>
    [Theory]
    [InlineData(0x7FFFFFF0u)]
    [InlineData(0xFFFFFFFFu)]
    [InlineData(0x80000000u)]
    public void ASectionThatSaysItRunsPastTheFileHandsOverNoBytes(uint length)
    {
        var (path, _, _) = BuildSegment(GroupBudget);
        long at;
        int  last;
        using (var reader = SegmentReader.Open(path))
        {
            last = reader.Groups.Length - 1;
            at   = reader.Groups[last].InvertedOffset;
            Assert.True(at > 0);
        }

        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            Span<byte> said = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(said, length);
            file.Position = at;
            file.Write(said);
        }

        using var damaged = SegmentReader.Open(path);
        int calls = 0;
        int handed = damaged.ReadIndexSection(last, ref calls, static (ReadOnlySpan<byte> section, ref int n) =>
        {
            n++;
            return section.Length;
        });
        Assert.Equal(0, handed);
        Assert.Equal(1, calls);

        // The group before it is read as it was.
        Assert.True(damaged.ReadIndexSection(last - 1, ref calls, static (ReadOnlySpan<byte> section, ref int n) => section.Length) > 0);
    }

    /// <summary>A sink that writes the last of the three sections and neither of the first two.</summary>
    private sealed class LastSectionOnlySink : ISegmentIndexSink
    {
        public void Add(uint fileOrdinal, in SegmentEventRef ev) { }

        public long BloomTermsAdded   => 0;
        public long BloomTermCapacity => 0;

        public void WriteSections(Stream destination, out long invertedOffset, out long trigramOffset, out long bloomOffset)
        {
            invertedOffset = 0;
            trigramOffset  = 0;
            bloomOffset    = ISegmentIndexSink.WriteFramed(destination, "the last one"u8.ToArray());
        }

        public void Dispose() { }
    }

    /// <summary>
    /// Stand-in index sink: records the group's ordinal range from the events actually pushed
    /// into it, and emits sections sized differently per group so a mixed-up section offset
    /// shows up as a wrong length rather than as silence.
    /// </summary>
    private sealed class StubSink(Func<int> onSeal) : ISegmentIndexSink
    {
        private uint _first = uint.MaxValue;
        private int  _count;

        public void Add(uint fileOrdinal, in SegmentEventRef ev)
        {
            if (fileOrdinal < _first) _first = fileOrdinal;
            _count++;
        }

        /// <summary>No bloom here, so nothing is measured and nothing is bounded — the writer
        /// falls back to its assumption and seals on payload alone, which is what makes the
        /// forecast and geometry tests below read the same as before.</summary>
        public long BloomTermsAdded   => 0;
        public long BloomTermCapacity => 0;

        public void WriteSections(Stream destination, out long invertedOffset, out long trigramOffset, out long bloomOffset)
        {
            int seq = onSeal();
            invertedOffset = ISegmentIndexSink.WriteFramed(destination, Encoding.UTF8.GetBytes($"inv:{_first}:{_count}"));
            trigramOffset  = ISegmentIndexSink.WriteFramed(destination, Encoding.UTF8.GetBytes($"tri:{_first}:{_count}:{new string('t', seq)}"));
            bloomOffset    = ISegmentIndexSink.WriteFramed(destination, Encoding.UTF8.GetBytes($"bloom:{_first}:{_count}"));
        }

        public void Dispose() { }
    }

    private static List<LogEvent> ReadAll(string path) => Read(path, null, null);

    private static List<LogEvent> Read(string path, DateTimeOffset? from, DateTimeOffset? to)
    {
        using var reader = SegmentReader.Open(path);
        return Drain(reader.ReadEventsAsync(null, from, to, false, default));
    }

    private static List<LogEvent> Drain(IAsyncEnumerable<LogEvent> src)
    {
        var list = new List<LogEvent>();
        var e = src.GetAsyncEnumerator();
        try { while (e.MoveNextAsync().GetAwaiter().GetResult()) list.Add(e.Current); }
        finally { e.DisposeAsync().GetAwaiter().GetResult(); }
        return list;
    }
}
