using System.Runtime.CompilerServices;
using System.Text;
using Ameto.Core;
using Ameto.Storage;
using Ameto.Storage.Columnar;
using Ameto.Testing;
using Xunit;

namespace Ameto.Storage.Tests;

/// <summary>
/// A message template longer than <see cref="PageBuilder.LongTextChars"/> is a text of its row's
/// own: the writer does not remember its string to know it again by reference, and a page does
/// not either (in a merge that string is two bytes a character of a message of megabytes, and
/// nothing else holds it once its row is staged). What must not change for that is what is
/// WRITTEN: every row has its own template, a long one that comes twice running is written
/// twice, and a short one after a long one is not read out of the long one's bytes.
/// </summary>
public sealed class LongTemplateTests : IDisposable
{
    private static readonly long Origin = new DateTimeOffset(2026, 7, 30, 9, 0, 0, TimeSpan.Zero).UtcTicks;
    private static readonly byte[] NoProperties = [0x80];

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-longtemplate-" + Guid.NewGuid().ToString("N"));

    public LongTemplateTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => TestDataDirectory.Delete(_dir);

    private sealed class Templates(IReadOnlyList<string> templates, int firstId) : ISegmentEventSource
    {
        private int _at;

        public bool TryReadNext(out SegmentEventRef ev)
        {
            if (_at >= templates.Count) { ev = default; return false; }
            int i = _at++;
            ev = new SegmentEventRef((ulong)(firstId + i), Origin + (firstId + i) * TimeSpan.TicksPerMillisecond, LogLevel.Information,
                                     0, 0, 0, templates[i], "Svc.Long", NoProperties, default);
            return true;
        }
    }

    private string Write(string name, IReadOnlyList<string> templates, int firstId)
    {
        string path = Path.Combine(_dir, name);
        using var writer = new SegmentWriter(path);
        writer.WriteEvents(new Templates(templates, firstId), static () => new Ameto.Indexing.PageIndexBuilder());
        writer.Finalise(new NodeId(0), new SegmentId((ulong)firstId));
        return path;
    }

    private static List<string> TemplatesOf(params string[] paths)
    {
        var read = new List<string>();
        using var source = MergingSegmentEventSource.Open(paths);
        while (source.TryReadNext(out var ev)) read.Add(ev.MessageTemplate);
        return read;
    }

    private static List<string> Mixed()
    {
        int n = PageBuilder.LongTextChars;
        string longLatin    = "L:" + new string('a', n);            // over the bound by two
        string atTheBound   = new string('b', n);                    // the longest that is not long
        string longCyrillic = "К:" + new string('я', n);            // two bytes a letter
        string longCjk      = "漢:" + new string('語', n);           // three
        return
        [
            "short one",
            longLatin,
            longLatin,                 // the same string again: written again, not skipped
            "short two",               // after a long one: its own bytes, not the head of the long one's
            atTheBound,
            atTheBound,
            longCyrillic,
            "short two",
            longCjk,
            new string(longLatin),     // equal text in another string
            "",
            "short one",
        ];
    }

    [Fact]
    public void EveryRowKeepsItsOwnTemplate_LongOnesAndShortOnesBetween()
    {
        var written = Mixed();
        string path = Write("mixed.seg", written, firstId: 1);

        var read = TemplatesOf(path);
        Assert.Equal(written.Count, read.Count);
        for (int i = 0; i < written.Count; i++)
            Assert.True(written[i] == read[i],
                        $"row {i}: a template of {written[i].Length} characters was read back as one of {read[i].Length}");
    }

    /// <summary>
    /// What a writer holds of a long template while its row is staged is its BYTES and no more.
    /// Asked by the source as it is called for the next row, having let go of the row before as
    /// a merge's source does: the string itself is held by nothing (neither the writer's memo
    /// of the last template, nor the page's table of the templates it has numbered, nor the
    /// page index's of the templates it has filed — in a merge it is two bytes a character of a
    /// message of megabytes); the memo's buffer is the text's
    /// own bytes, not three for every character; and that buffer goes with the next template
    /// that is not long.
    /// </summary>
    [Fact]
    public void ALongTemplateIsHeldAsItsBytesAndNoMore()
    {
        string path = Path.Combine(_dir, "held.seg");
        using (var writer = new SegmentWriter(path))
        {
            var source = new Watching(writer);
            writer.WriteEvents(source, static () => new Ameto.Indexing.PageIndexBuilder());

            Assert.False(source.LongAliveWhileStaged, "the string of a long template is still held while its row is staged");
            Assert.Equal(Watching.LongBytes, source.MemoAfterLong);
            Assert.True(source.MemoAfterShort <= Encoding.UTF8.GetMaxByteCount(PageBuilder.LongTextChars),
                        $"the memo still holds {source.MemoAfterShort} B after a template that is not long");
            writer.Finalise(new NodeId(0), new SegmentId(1));
        }

        var read = TemplatesOf(path);
        Assert.Equal(2, read.Count);
        Assert.Equal(Watching.LongChars, read[0].Length);
        Assert.Equal("short one", read[1]);
    }

    /// <summary>A long template, then a short one; what the writer holds is read as each next row is asked for.</summary>
    private sealed class Watching(SegmentWriter writer) : ISegmentEventSource
    {
        // Longer in bytes than a buffer the memo may keep between texts (three bytes for each of 65 536 characters).
        internal const int LongChars = 2 + 100_000;
        internal const int LongBytes = 3 + 2 * 100_000;   // 'Д' and 'я' are two bytes each, ':' one

        private WeakReference? _long;
        private int _at;

        internal bool LongAliveWhileStaged;
        internal int  MemoAfterLong, MemoAfterShort;

        public bool TryReadNext(out SegmentEventRef ev)
        {
            ev = default;   // the caller's own hold on the row before
            switch (_at++)
            {
                case 0:
                    ev = new SegmentEventRef(1, Origin, LogLevel.Information, 0, 0, 0, MakeLong(), "Svc.Long", NoProperties, default);
                    return true;
                case 1:
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    LongAliveWhileStaged = _long!.IsAlive;
                    MemoAfterLong        = writer.TemplateMemoBytes;
                    ev = new SegmentEventRef(2, Origin + TimeSpan.TicksPerMillisecond, LogLevel.Information, 0, 0, 0, "short one", "Svc.Long", NoProperties, default);
                    return true;
                default:
                    MemoAfterShort = writer.TemplateMemoBytes;
                    return false;
            }
        }

        // Made where no local of the test's keeps it: only what it is handed to can.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private string MakeLong()
        {
            string text = "Д:" + new string('я', 100_000);
            _long = new WeakReference(text);
            return text;
        }
    }

    /// <summary>
    /// The same through a merge, whose source hands a long template out as a string of the row's
    /// own (<see cref="Utf8StringTable.MaxKeptBytes"/>) and whose writer takes it as the flush's does.
    /// </summary>
    [Fact]
    public void AMergeWritesEveryRowsOwnTemplateToo()
    {
        var first  = Mixed();
        var second = Mixed();
        second.Reverse();
        string a = Write("a.seg", first, firstId: 1), b = Write("b.seg", second, firstId: 1_001);

        string merged = Path.Combine(_dir, "merged.seg");
        using (var source = MergingSegmentEventSource.Open([a, b]))
        using (var writer = new SegmentWriter(merged, SegmentWriter.DefaultGroupPayloadBudgetBytes, SegmentCompression.High))
        {
            writer.WriteEvents(source, static () => new Ameto.Indexing.PageIndexBuilder());
            writer.Finalise(new NodeId(0), new SegmentId(9));
        }

        var read = TemplatesOf(merged);
        var expected = first.Concat(second).ToList();
        Assert.Equal(expected.Count, read.Count);
        for (int i = 0; i < expected.Count; i++)
            Assert.True(expected[i] == read[i],
                        $"row {i}: a template of {expected[i].Length} characters was read back as one of {read[i].Length}");
    }
}
