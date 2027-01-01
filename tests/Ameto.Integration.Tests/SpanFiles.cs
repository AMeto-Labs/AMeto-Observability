using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.Storage.Segments;

namespace Ameto.Integration.Tests;

/// <summary>Files of spans made with no engine around them, each as a flush of one makes it.</summary>
internal static class SpanFiles
{
    /// <summary>The spans as one more file of the directory. Its path.</summary>
    public static string Write(string directory, IReadOnlyList<SpanRecord> spans)
    {
        using var store = new SpanSegmentStore(directory, pools: null, new UnreadableRegionLog(), NullLogger.Instance);
        var file = store.Write(spans.InMemory());
        string path = file.FilePath;
        store.Add(file);
        return path;
    }

    /// <summary>Has the reads of a file fail as those of a disk that does not answer just now: all of them, or of one page alone.</summary>
    public static IDisposable Hold(SpanSegment file, int? page = null)
    {
        file.ReadingForTest = offset =>
        {
            if (page is null || offset == file.Pages[page.Value].Offset) throw new IOException("not now");
        };
        return new Held(file);
    }

    private sealed class Held(SpanSegment file) : IDisposable { public void Dispose() => file.ReadingForTest = null; }

    /// <summary>Changes a byte of a page where it lies, under the store that has the file open.</summary>
    public static void Damage(SpanSegment file, int page = 0)
    {
        using var stream = new FileStream(file.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        stream.Position = file.Pages[page].Offset + 9;
        int was = stream.ReadByte();
        stream.Position--;
        stream.WriteByte((byte)(was ^ 0x55));
    }

    /// <summary>The spans of a file, from its first page to its last.</summary>
    public static List<SpanRecord> Read(string path)
    {
        var spans = new List<SpanRecord>();
        var file  = SpanSegment.Open(path);
        var read  = SpanReadSession.Rent();
        try
        {
            for (int p = 0; p < file.Pages.Length; p++)
            {
                var page  = file.OpenPage(p, read);
                var first = page.FirstRows;
                for (int t = 0; t < first.Length - 1; t++)
                    for (int row = first[t]; row < first[t + 1]; row++) spans.Add(page.ReadSpan(row, t, pools: null, more: SpanMorePart.Whole));
            }
        }
        finally
        {
            SpanReadSession.Return(read);
            file.LetGo();
        }
        return spans;
    }
}
