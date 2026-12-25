using System.Buffers;
using System.Buffers.Binary;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Testing;
using MessagePack;
using Xunit;

namespace Ameto.Query.Tests;

/// <summary>
/// THE PAGE INDEX OF A PAGE A MERGE MOVED WHOLE (<c>SegmentWriter.CopiesReadyPages</c>,
/// <see cref="PageIndexBuilder.AddPage"/>): the page's filters are taken from the section of the
/// group it came from, and they are the filters its rows make.
///
/// <para>That is checked the plain way. After a merge, every group of the merged file is indexed
/// AGAIN from its rows — read back out of the file, a page ended where the file ends one — and
/// the section in the file is held against it: page for page the same filters, byte for byte;
/// the lists of buckets and of properties the same, or wider where a group took pages from a
/// source group and not all of them (a list comes along whole). Where nothing is wider, the
/// whole section is the same bytes.</para>
///
/// <para>A section the builder cannot take as it is — made with other settings, damaged, or
/// not there at all — moves no page: its rows are indexed like any others, and the merged
/// file's index is again what its rows make.</para>
/// </summary>
public sealed class MergeCopiesPageIndexTests : IDisposable
{
    private const int PageRows = 100;

    private static readonly long Origin = new DateTimeOffset(2026, 9, 3, 0, 0, 0, TimeSpan.Zero).UtcTicks;

    private static readonly SegmentIndexSinkFactory Pages = static () => new PageIndexBuilder();

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-copyindex-" + Guid.NewGuid().ToString("N"));
    private ulong _nextId = 1;

    public MergeCopiesPageIndexTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => TestDataDirectory.Delete(_dir);

    /// <summary>
    /// Three files one after another, seven of their pages moved: the merged file's one section is
    /// byte for byte the section its rows make.
    /// </summary>
    [Fact]
    public void TheIndexOfAMovedPageIsTheOneItsRowsMake()
    {
        string a = Write("a.seg", Run(0, 330), Pages), b = Write("b.seg", Run(1_000, 330), Pages), c = Write("c.seg", Run(2_000, 330), Pages);

        var moved = Merge("moved.seg", [a, b, c], Pages);

        Assert.Equal(7, moved.Copied);
        using var reader = SegmentReader.Open(moved.Path);
        Assert.Single(reader.Groups.ToArray());
        Assert.Equal(IndexAgain(moved.Path, 0), reader.ReadInvertedIndexBytes(0));
    }

    /// <summary>
    /// With a group sealed every few pages, the pages of one source group go to several groups of
    /// the merged file. Each of those describes its own pages, and lists what its source group
    /// listed: a property only the source's first rows had is listed by the groups that took its
    /// later pages too, and a question about it is answered there — no page holds it.
    /// </summary>
    [Fact]
    public void GroupsSealedBetweenMovedPagesDescribeTheirOwnPages_AndListWhatTheirSourceListed()
    {
        // The first three pages of a have a property the rest of the store does not.
        string a = Write("a.seg", Run(0, 1_000, early: 300), Pages), b = Write("b.seg", Run(2_000, 1_000), Pages);
        long budget;
        using (var source = SegmentReader.Open(a)) budget = 3L * source.StagedBytesOfBlock(0) - 1;

        var moved = Merge("moved.seg", [a, b], Pages, budget);
        Assert.Equal(20, moved.Copied);

        ulong early = PageIndexFormat.Name("early"u8);
        using var reader = SegmentReader.Open(moved.Path);
        Assert.True(reader.Groups.Length >= 5, $"{reader.Groups.Length} group(s): the budget was meant to seal one every few pages");

        int listedWithoutARow = 0;
        for (int g = 0; g < reader.Groups.Length; g++)
        {
            byte[] inFile = reader.ReadInvertedIndexBytes(g), again = IndexAgain(moved.Path, g);
            AssertSamePages(again, inFile, reader.Groups[g].BlockCount, listsMayBeWider: true);

            Assert.True(PageIndexSection.TryOpen(inFile, reader.Groups[g].BlockCount, out var section));
            Assert.True(PageIndexSection.TryOpen(again, reader.Groups[g].BlockCount, out var ofRows));
            if (!section.Has(early) || ofRows.Has(early)) continue;
            listedWithoutARow++;

            // Listed for the sake of pages that went elsewhere: the bucket is known, the pages are
            // asked, and none of them holds the value — which is so.
            var question = PageIndexQuestion.Build(
                section.Shape, [("early", "yes")], hasTemplate: false, template: null, levels: null, texts: [],
                reachedThrough: [["early"]]);
            var left = new ulong[(section.Pages + 63) / 64];
            Assert.Equal(0, section.Narrow(question, left));
        }
        Assert.True(listedWithoutARow >= 1, "no group listed the property for its source's sake: the case was not reached");
    }

    /// <summary>
    /// Sections made with other settings than the merge's builder has are not taken: no page is
    /// moved, and the merged file's index is the one its rows make with the merge's settings.
    /// </summary>
    [Theory]
    [InlineData("window")]
    [InlineData("depth")]
    [InlineData("no trigrams")]
    public void ASectionMadeOtherwiseMovesNoPage(string difference)
    {
        SegmentIndexSinkFactory sources = difference switch
        {
            "window"      => static () => new PageIndexBuilder(options: new PageIndexOptions { GramWindow = 4 }),
            "depth"       => static () => new PageIndexBuilder(maxFlattenDepth: 0),
            "no trigrams" => static () => new PageIndexBuilder(options: new PageIndexOptions { TrigramBits = 0 }),
            _             => throw new ArgumentOutOfRangeException(nameof(difference)),
        };
        string a = Write("a.seg", Run(0, 330), sources), b = Write("b.seg", Run(1_000, 330), sources);

        var moved = Merge("moved.seg", [a, b], Pages);

        Assert.Equal(0, moved.Copied);
        using var reader = SegmentReader.Open(moved.Path);
        Assert.Equal(IndexAgain(moved.Path, 0), reader.ReadInvertedIndexBytes(0));
    }

    /// <summary>
    /// A filter carries its size, so one made with other bits for an entry — and the same count of
    /// them set — is taken as it is: the moved pages keep the filters their source gave them, the
    /// pages built again get the merge's.
    /// </summary>
    [Fact]
    public void AFilterOfAnotherSizeIsTakenAsItIs()
    {
        var eleven = new PageIndexOptions { TermBits = 11 };
        Assert.Equal(PageIndexFormat.Probes(PageIndexOptions.Default.TermBits), PageIndexFormat.Probes(eleven.TermBits));
        SegmentIndexSinkFactory sources = () => new PageIndexBuilder(options: eleven);
        string a = Write("a.seg", Run(0, 330), sources), b = Write("b.seg", Run(1_000, 330), sources);

        var moved = Merge("moved.seg", [a, b], Pages);
        Assert.Equal(5, moved.Copied);

        using var reader = SegmentReader.Open(moved.Path);
        int pages = reader.Groups[0].BlockCount;
        Assert.True(PageIndexSection.TryOpen(reader.ReadInvertedIndexBytes(0), pages, out var inFile));
        Assert.True(PageIndexSection.TryOpen(IndexAgain(moved.Path, 0), pages, out var asTheMerge));
        Assert.True(PageIndexSection.TryOpen(IndexAgain(moved.Path, 0, () => new PageIndexBuilder(options: eleven)), pages, out var asTheSource));

        // a's three pages, the page built of a's last rows and b's first page, b's other two, b's last rows.
        bool[] movedPage = [true, true, true, false, true, true, false];
        Assert.Equal(movedPage.Length, pages);
        for (int p = 0; p < pages; p++)
        {
            var want = movedPage[p] ? asTheSource.FiltersOf(p, out _, out _, out _) : asTheMerge.FiltersOf(p, out _, out _, out _);
            Assert.True(want.SequenceEqual(inFile.FiltersOf(p, out _, out _, out _)), $"page {p} has other filters than its {(movedPage[p] ? "source" : "rows")} gave it");
        }
        Assert.False(asTheSource.FiltersOf(0, out _, out _, out _).SequenceEqual(asTheMerge.FiltersOf(0, out _, out _, out _)),
                     "the two settings make the same filter: the case shows nothing");
    }

    /// <summary>
    /// A source section that does not match its checksum is not taken: that file's rows are
    /// indexed again, the pages of the files around it are moved, and the merged file's index is
    /// the one its rows make.
    /// </summary>
    [Fact]
    public void ASectionThatDoesNotMatchItsChecksumMovesNoPage()
    {
        string a = Write("a.seg", Run(0, 330), Pages), b = Write("b.seg", Run(1_000, 330), Pages), c = Write("c.seg", Run(2_000, 330), Pages);

        long at; int length;
        using (var source = SegmentReader.Open(b))
        {
            at     = source.Groups[0].InvertedOffset;
            length = source.ReadInvertedIndexBytes(0).Length;
        }
        using (var fs = new FileStream(b, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            fs.Seek(at + 4 + length / 2, SeekOrigin.Begin);
            int held = fs.ReadByte();
            fs.Seek(-1, SeekOrigin.Current);
            fs.WriteByte((byte)(held ^ 0x10));
        }

        var moved = Merge("moved.seg", [a, b, c], Pages);

        // a's three; b's rows one at a time with a's last thirty, which leaves sixty waiting — a
        // page of their own — before c's three.
        Assert.Equal(6, moved.Copied);
        Assert.Equal(0, moved.Stretched);
        using var reader = SegmentReader.Open(moved.Path);
        Assert.Equal(IndexAgain(moved.Path, 0), reader.ReadInvertedIndexBytes(0));
    }

    /// <summary>
    /// A source written with no index has no section to take a page from: its rows are indexed
    /// as they are read, and the merged file's index is what its rows make. Beside sources that
    /// do have one, theirs still move — a source without is no reason to index the others again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASourceWithNoIndexMovesNoPage(bool besideSourcesThatHaveOne)
    {
        string a = Write("a.seg", Run(0, 330), null);
        using (var bare = SegmentReader.Open(a))
            Assert.Equal(0u, bare.IndexSectionLead(0));         // the premise: no section at all

        string b = Write("b.seg", Run(1_000, 330), besideSourcesThatHaveOne ? Pages : null);
        var moved = Merge("moved.seg", [a, b], Pages);

        // How many of b's pages move is the writer's business; that a's lack of a section did
        // not stop them is the point.
        if (besideSourcesThatHaveOne) Assert.True(moved.Copied > 0, "a source with a section moved no page");
        else                          Assert.Equal(0, moved.Copied);

        using var reader = SegmentReader.Open(moved.Path);
        Assert.Equal(660u, reader.Info.EventCount);
        Assert.Equal(PageIndexSection.Magic, reader.IndexSectionLead(0));
        Assert.Equal(IndexAgain(moved.Path, 0), reader.ReadInvertedIndexBytes(0));
    }

    /// <summary>
    /// A page is taken between two pages, never inside one: with rows waiting for the end of
    /// theirs the builder refuses, and a section that is not the one it was shown is refused too.
    /// </summary>
    [Fact]
    public void TheBuilderTakesAPageOnlyBetweenTwo()
    {
        string a = Write("a.seg", Run(0, 300), Pages);
        using var reader = SegmentReader.Open(a);
        byte[] section = reader.ReadInvertedIndexBytes(0);

        using var builder = new PageIndexBuilder();
        Assert.True(builder.Accepts(section, 3));
        Assert.False(builder.Accepts(section, 4));
        Assert.False(builder.Accepts(section.AsSpan(0, section.Length - 1), 3));

        builder.AddPage(section, 3, 1);
        Assert.Equal(1, builder.Pages);
        Assert.Throws<InvalidDataException>(() => builder.AddPage(section, 3, 3));
        Assert.Throws<InvalidDataException>(() => builder.AddPage(section, 4, 0));

        var row = Run(5_000, 1)[0];
        builder.Add(0, new SegmentEventRef(row.Id, row.Ts, row.Level, 0, 0, 0, row.Template, row.Service, row.Props, row.Exception));
        Assert.Throws<InvalidOperationException>(() => builder.AddPage(section, 3, 0));
        builder.EndPage();
        builder.AddPage(section, 3, 0);
        Assert.Equal(3, builder.Pages);
    }

    // ── Fixture ─────────────────────────────────────────────────────────────

    private sealed record Row(ulong Id, long Ts, LogLevel Level, string Template, string? Service, byte[] Props, byte[] Exception);

    private static readonly string[] Templates = ["Order {n} placed by {who}", "Order {n} shipped", "Stock of {who} is low"];
    private static readonly string?[] Services = ["Svc.Orders", "Svc.Stock", null];

    /// <summary>
    /// <paramref name="count"/> rows a second apart from <paramref name="firstSecond"/>; the first
    /// <paramref name="early"/> of them carry the property <c>early</c>. Numbers, short text, text
    /// long enough to keep grams of, a nested map, and an exception now and then.
    /// </summary>
    private List<Row> Run(int firstSecond, int count, int early = 0)
    {
        var rows = new List<Row>(count);
        for (int i = 0; i < count; i++)
        {
            ulong id = _nextId++;
            int   n  = (int)id;

            var buf = new ArrayBufferWriter<byte>(128);
            var w   = new MessagePackWriter(buf);
            w.WriteMapHeader(i < early ? 5 : 4);
            w.Write("n");    w.Write(n);
            w.Write("who");  w.Write("user-" + n % 17);
            w.Write("blob"); w.Write(string.Create(24, n, static (span, seed) =>
            {
                var rng = new Random(seed);
                for (int c = 0; c < span.Length; c++) span[c] = (char)('a' + rng.Next(26));
            }));
            w.Write("ctx");
            w.WriteMapHeader(2);
            w.Write("tenant"); w.Write("tenant-" + n % 5);
            w.Write("ok");     w.Write(n % 2 == 0);
            if (i < early) { w.Write("early"); w.Write("yes"); }
            w.Flush();

            rows.Add(new Row(
                id, Origin + (firstSecond + i) * TimeSpan.TicksPerSecond,
                n % 7 == 0 ? LogLevel.Warning : LogLevel.Information,
                Templates[n % Templates.Length], Services[n % Services.Length],
                buf.WrittenSpan.ToArray(),
                n % 13 == 0 ? new ExceptionInfo { Type = "System.TimeoutException", Message = "took " + n + " ms too long" }.ToBytes() : []));
        }
        return rows;
    }

    private sealed class ListSource(List<Row> rows) : ISegmentEventSource
    {
        private int _at;

        public bool TryReadNext(out SegmentEventRef ev)
        {
            if (_at >= rows.Count) { ev = default; return false; }
            var r = rows[_at++];
            ev = new SegmentEventRef(r.Id, r.Ts, r.Level, 0, 0, 0, r.Template, r.Service, r.Props, r.Exception);
            return true;
        }
    }

    private string Write(string name, List<Row> rows, SegmentIndexSinkFactory? sink)
    {
        string path = Path.Combine(_dir, name);
        using var writer = new SegmentWriter(path, SegmentWriter.DefaultGroupPayloadBudgetBytes, SegmentCompression.High)
        {
            PageRows = PageRows, PageBytesCut = SegmentWriter.MaxPageBytes,
        };
        writer.WriteEvents(new ListSource(rows), sink);
        writer.Finalise(new NodeId(0), new SegmentId(_nextId++));
        return path;
    }

    private sealed record Merged(string Path, long Copied, long Stretched);

    private Merged Merge(string name, string[] sources, SegmentIndexSinkFactory sink,
                         long budget = SegmentWriter.DefaultGroupPayloadBudgetBytes)
    {
        string path = Path.Combine(_dir, name);
        long copied = SegmentWriter.PagesCopied, stretched = SegmentWriter.PagesStretched;

        using var source = MergingSegmentEventSource.Open(sources);
        using var writer = new SegmentWriter(path, budget, SegmentCompression.High)
        {
            PageRows = PageRows, PageBytesCut = SegmentWriter.MaxPageBytes,
        };
        writer.WriteEvents(source, sink);
        writer.Finalise(new NodeId(0), new SegmentId(_nextId++));
        return new Merged(path, SegmentWriter.PagesCopied - copied, SegmentWriter.PagesStretched - stretched);
    }

    /// <summary>
    /// The section a builder makes of the rows of group <paramref name="group"/>, read back out of
    /// the file, with a page ended where the file ends one.
    /// </summary>
    private static byte[] IndexAgain(string path, int group, Func<PageIndexBuilder>? make = null)
    {
        using var reader = SegmentReader.Open(path);
        var g = reader.Groups[group];

        var pageEnds = new HashSet<uint>();
        for (int b = g.FirstBlock; b < g.FirstBlock + g.BlockCount; b++)
            pageEnds.Add(b + 1 < reader.BlockCount ? reader.FirstOrdinalOfBlock(b + 1) : reader.Info.EventCount);

        using var builder = make?.Invoke() ?? new PageIndexBuilder();
        using var source  = MergingSegmentEventSource.Open([path]);
        uint ordinal = 0;
        while (source.TryReadNext(out var ev))
        {
            if (ordinal >= g.FirstOrdinal && ordinal < g.FirstOrdinal + g.EventCount)
            {
                builder.Add(ordinal, in ev);
                if (pageEnds.Contains(ordinal + 1)) builder.EndPage();
            }
            ordinal++;
        }
        Assert.Equal(g.BlockCount, builder.Pages);
        return builder.Serialise();
    }

    /// <summary>
    /// Page for page the same filters and the same ranges; and the same lists, or — where a group may list more than
    /// its rows account for — every entry its rows make and possibly others.
    /// </summary>
    private static void AssertSamePages(byte[] ofRows, byte[] inFile, int pages, bool listsMayBeWider)
    {
        if (!listsMayBeWider)
        {
            Assert.Equal(ofRows, inFile);
            return;
        }

        Assert.True(PageIndexSection.TryOpen(ofRows, pages, out var want));
        Assert.True(PageIndexSection.TryOpen(inFile, pages, out var got));
        Assert.Equal(want.Shape, got.Shape);
        for (int p = 0; p < pages; p++)
        {
            var w = want.FiltersOf(p, out int wt, out int w3, out int wg);
            var f = got.FiltersOf(p, out int ft, out int f3, out int fg);
            Assert.Equal((wt, w3, wg), (ft, f3, fg));
            Assert.True(w.SequenceEqual(f), $"page {p} has other filters than its rows make");

            var wr = want.RangesOf(p, out bool wantCut);
            var fr = got.RangesOf(p, out bool gotCut);
            Assert.Equal(wantCut, gotCut);
            Assert.True(wr.SequenceEqual(fr), $"page {p} has other ranges than its rows make");
            Assert.False(wr.IsEmpty, $"page {p} has no range: its rows hold a number each");
        }
        Assert.Subset(Entries(got.BucketList), Entries(want.BucketList));
        Assert.Subset(Entries(got.NameList), Entries(want.NameList));
        Assert.Subset(Entries(got.TextList), Entries(want.TextList));
        Assert.False(want.TextList.IsEmpty);
    }

    private static HashSet<ulong> Entries(ReadOnlySpan<byte> list)
    {
        var entries = new HashSet<ulong>();
        for (int i = 0; i < list.Length; i += 8) entries.Add(BinaryPrimitives.ReadUInt64LittleEndian(list[i..]));
        return entries;
    }
}
