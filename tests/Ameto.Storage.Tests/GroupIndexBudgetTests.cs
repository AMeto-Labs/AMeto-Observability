using System.Buffers;
using MessagePack;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Storage;
using Ameto.Testing;
using Xunit;

namespace Ameto.Storage.Tests;

/// <summary>
/// A group is sealed when its payload budget is spent — and when its index holds as much as a
/// group's may (<see cref="SegmentWriter.DefaultGroupIndexBudgetBytes"/>), whatever its payload.
///
/// <para>A group's page index is kept whole until the group is sealed and a search reads it
/// whole. For ordinary rows it is a twentieth of the rows; for text in which nothing repeats it
/// is nearly the size of the rows, and a group of 64 MB of such text held tens of megabytes of
/// it, which nothing that prices a build knew of. Held here with small files: the bound is set
/// to a few pages' worth, and the same rows are written with it and without.</para>
/// </summary>
public sealed class GroupIndexBudgetTests : IDisposable
{
    private static readonly long Origin = new DateTimeOffset(2026, 7, 30, 9, 0, 0, TimeSpan.Zero).UtcTicks;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-groupindex-" + Guid.NewGuid().ToString("N"));

    public GroupIndexBudgetTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => TestDataDirectory.Delete(_dir);

    private sealed record Row(ulong Id, long Ts, byte[] Props);

    /// <summary>
    /// Rows with a body of tokens drawn at random, about a kilobyte each: every term, trigram
    /// and gram of a page is new to it, so a page's filters are most of its size.
    /// </summary>
    private static List<Row> Dense(int count)
    {
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        var rng  = new Random(20260730);
        var text = new System.Text.StringBuilder(1_024);
        var rows = new List<Row>(count);
        for (int i = 0; i < count; i++)
        {
            text.Clear();
            while (text.Length < 900)
            {
                for (int c = 0; c < 5; c++) text.Append(Alphabet[rng.Next(Alphabet.Length)]);
                text.Append(' ');
            }
            var buf = new ArrayBufferWriter<byte>(1_024);
            var w   = new MessagePackWriter(buf);
            w.WriteMapHeader(2);
            w.Write("n");    w.Write(i);
            w.Write("body"); w.Write(text.ToString());
            w.Flush();
            rows.Add(new Row((ulong)i + 1, Origin + i * TimeSpan.TicksPerMillisecond, buf.WrittenSpan.ToArray()));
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
            ev = new SegmentEventRef(r.Id, r.Ts, LogLevel.Information, 0, 0, 0, "Body received", "Svc.Bodies", r.Props, default);
            return true;
        }
    }

    private string Write(string name, List<Row> rows, long indexBudget, SegmentIndexSinkFactory sink,
                         long payloadBudget = SegmentWriter.DefaultGroupPayloadBudgetBytes)
    {
        string path = Path.Combine(_dir, name);
        using var writer = new SegmentWriter(path, payloadBudget, SegmentCompression.Fast) { GroupIndexBudgetBytes = indexBudget };
        writer.WriteEvents(new ListSource(rows), sink);
        writer.Finalise(new NodeId(0), new SegmentId(1));
        return path;
    }

    private static List<ulong> IdsOf(string path)
    {
        var ids = new List<ulong>();
        using var source = MergingSegmentEventSource.Open([path]);
        while (source.TryReadNext(out var ev)) ids.Add(ev.Id);
        return ids;
    }

    /// <summary>
    /// The bytes of the three filters of every page of a group's section together — what its
    /// builder said it held as it ended the group's pages — and those of its last page.
    /// </summary>
    private static (long All, long Last) FiltersOf(SegmentReader reader, int group)
    {
        byte[] section = reader.ReadInvertedIndexBytes(group);
        Assert.True(PageIndexSection.TryOpen(section, reader.Groups[group].BlockCount, out var opened),
                    $"group {group} has no page index of its {reader.Groups[group].BlockCount} pages");
        long all = 0, last = 0;
        for (int p = 0; p < opened.Pages; p++)
        {
            var (terms, trigrams, grams) = opened.FilterBytes(p);
            last = terms + trigrams + grams;
            all += last;
        }
        return (all, last);
    }

    /// <summary>
    /// With a bound of 256 KB of index, two megabytes of dense rows are a file of many groups.
    /// Every group but the last was sealed because its index reached the bound, and by the page
    /// that took it there: it holds the bound or more, and less than the bound with that page
    /// taken off. The groups divide the file's pages between them, each has a section for its
    /// own, and the rows are the rows that were written, in their order.
    /// </summary>
    [Fact]
    public void AGroupIsSealedWhenItsIndexHoldsAsMuchAsAGroupsMay()
    {
        const long Bound = 256 * 1024;
        var rows = Dense(2_000);
        string path = Write("bounded.seg", rows, Bound, static () => new PageIndexBuilder());

        AssertSealedByItsIndex(path, Bound);
        Assert.Equal(rows.Select(r => r.Id), IdsOf(path));
    }

    /// <summary>
    /// A merge that moves a page as it is stored takes the page's filters with it, and they count
    /// as the filters of a page built here do: a file of one group, moved page by page under a
    /// bound of 256 KB of index, is a file of groups sealed at that bound — not one group holding
    /// the index of every page it was handed.
    /// </summary>
    [Fact]
    public void AGroupOfPagesMovedAsTheyAreIsSealedByItsIndexToo()
    {
        const long Bound = 256 * 1024;
        var rows = Dense(2_000);
        string whole = Write("whole.seg", rows, SegmentWriter.DefaultGroupIndexBudgetBytes, static () => new PageIndexBuilder());
        int pages;
        using (var reader = SegmentReader.Open(whole))
        {
            Assert.Equal(1, reader.Groups.Length);
            pages = reader.BlockCount;
        }

        string path   = Path.Combine(_dir, "moved.seg");
        long   copied = SegmentWriter.PagesCopied;
        using (var source = MergingSegmentEventSource.Open([whole]))
        using (var writer = new SegmentWriter(path, SegmentWriter.DefaultGroupPayloadBudgetBytes, SegmentCompression.Fast) { GroupIndexBudgetBytes = Bound })
        {
            writer.WriteEvents(source, static () => new PageIndexBuilder());
            writer.Finalise(new NodeId(0), new SegmentId(2));
        }
        // Every page but the last, which may be a short one: it is built with nothing, as it was.
        long moved = SegmentWriter.PagesCopied - copied;
        Assert.True(moved >= pages - 1, $"{moved} of the source's {pages} pages were moved as they are: the test is of moved pages");

        AssertSealedByItsIndex(path, Bound);
        Assert.Equal(rows.Select(r => r.Id), IdsOf(path));
    }

    /// <summary>
    /// The file is one of several groups, every one but the last sealed by the page that took its
    /// index to <paramref name="bound"/>, and the groups divide the file's pages and rows between them.
    /// </summary>
    private static void AssertSealedByItsIndex(string path, long bound)
    {
        using (var reader = SegmentReader.Open(path))
        {
            Assert.True(reader.GroupsCoverBlocks);
            Assert.True(reader.Groups.Length >= 4, $"{reader.Groups.Length} group(s): the bound was meant to seal one every few pages");

            int  pages = 0;
            uint first = 0;
            for (int g = 0; g < reader.Groups.Length; g++)
            {
                var group = reader.Groups[g];
                Assert.Equal(pages, group.FirstBlock);
                Assert.Equal(first, group.FirstOrdinal);
                pages += group.BlockCount;
                first += group.EventCount;

                var (held, last) = FiltersOf(reader, g);
                if (g == reader.Groups.Length - 1) continue;   // the last is what was left
                Assert.True(held >= bound, $"group {g} was sealed with {held} bytes of filters, under the bound of {bound}");
                Assert.True(held - last < bound,
                            $"group {g} had {held - last} bytes of filters before its last page: at the bound of {bound} already, and not sealed");
                Assert.True(group.BlockCount >= 2, $"group {g} is one page: the bound is under a page's filters, and the test shows nothing");
            }
            Assert.Equal(reader.BlockCount, pages);
            Assert.Equal(reader.Info.EventCount, first);
        }
    }

    /// <summary>
    /// The same rows with the bound as it ships — far above what two megabytes of rows have of
    /// index — are one group, and hold the same rows: where a group is cut is how the index is
    /// laid out, not what the file holds.
    /// </summary>
    [Fact]
    public void RowsWhoseIndexIsUnderTheBoundAreSealedByTheirPayloadAlone()
    {
        var rows = Dense(2_000);
        string whole   = Write("whole.seg", rows, SegmentWriter.DefaultGroupIndexBudgetBytes, static () => new PageIndexBuilder());
        string bounded = Write("bounded.seg", rows, 256 * 1024, static () => new PageIndexBuilder());

        using (var reader = SegmentReader.Open(whole)) Assert.Equal(1, reader.Groups.Length);
        Assert.Equal(IdsOf(whole), IdsOf(bounded));
    }

    /// <summary>
    /// The bound is met, not passed: a sink that holds a hundred bytes a page is sealed with three
    /// pages at a bound of 300, and with four at 301. And a sink that keeps nothing by the page
    /// (it says it holds none) seals no group early, whatever the bound.
    /// </summary>
    [Fact]
    public void TheBoundIsWhatTheSinkSaysItHolds_AndASinkThatHoldsNothingSealsNoGroupEarly()
    {
        var rows = Dense(1_000);

        int[] at   = PagesAGroup(Write("at.seg", rows, 300, static () => new CountingSink(100)));
        int[] over = PagesAGroup(Write("over.seg", rows, 301, static () => new CountingSink(100)));
        // Three groups at the least: with one, there is no sealed group to look at, and nothing below is asked.
        Assert.True(at.Length >= 3 && over.Length >= 3, $"{at.Length} and {over.Length} group(s): too few to show where one is sealed");
        Assert.All(at[..^1], pages => Assert.Equal(3, pages));
        Assert.All(over[..^1], pages => Assert.Equal(4, pages));
        Assert.Single(PagesAGroup(Write("none.seg", rows, 1, static () => new CountingSink(0))));

        static int[] PagesAGroup(string path)
        {
            using var reader = SegmentReader.Open(path);
            Assert.True(reader.BlockCount >= 9, $"{reader.BlockCount} page(s): too few to seal a group every three");
            var pages = new int[reader.Groups.Length];
            for (int g = 0; g < pages.Length; g++) pages[g] = reader.Groups[g].BlockCount;
            return pages;
        }
    }

    /// <summary>A sink that says it holds <paramref name="bytesAPage"/> for every page ended.</summary>
    private sealed class CountingSink(int bytesAPage) : ISegmentIndexSink
    {
        private int _pages;

        public void Add(uint fileOrdinal, in SegmentEventRef ev) { }
        public void EndPage() => _pages++;
        public long HeldBytes => (long)_pages * bytesAPage;

        public void WriteSections(Stream destination, out long invertedOffset, out long trigramOffset, out long bloomOffset)
        {
            invertedOffset = ISegmentIndexSink.WriteFramed(destination, "pages"u8.ToArray());
            trigramOffset  = 0;
            bloomOffset    = 0;
        }

        public void Dispose() { }
    }
}
