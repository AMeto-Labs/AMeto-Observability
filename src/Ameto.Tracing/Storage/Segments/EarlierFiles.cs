namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// What the versions of the server before this format left in the directory. None of it is read: the
/// first start after the update gives the files the ending <c>.old</c>, and they are deleted when the
/// term of the traces in them is over. Until then going back to the version that wrote them is a
/// matter of taking the ending off again.
/// </summary>
internal static class EarlierFiles
{
    public const string Mark = ".old";

    /// <summary>What lay beside each segment, and the catalogue of them all.</summary>
    private static readonly string[] s_beside = [".stats", ".svcgraph", ".tracesum"];
    private const string Catalogue = "traces.manifest";

    /// <summary>Copies of segments, which one of those versions put into a directory of their own.</summary>
    private const string Copies = "redundant";

    /// <summary>The files that go with the segments and are to be kept as they are.</summary>
    public static List<string> ToKeep(string directory)
    {
        var files = new List<string>();
        foreach (string ending in s_beside) files.AddRange(Directory.GetFiles(directory, NamesOf(ending)));
        string catalogue = Path.Combine(directory, Catalogue);
        if (File.Exists(catalogue)) files.Add(catalogue);
        return files;
    }

    /// <summary>The index files, which those versions make anew when they are not there, and what nobody finished.</summary>
    public static string[] ToDelete(string directory) =>
        [.. Directory.GetFiles(directory, "*.tix"), .. Directory.GetFiles(directory, "*.tix.tmp"), .. Directory.GetFiles(directory, Catalogue + ".tmp")];

    /// <summary>The segments whose term is counted from before <paramref name="cutoff"/>, in nanoseconds since 1970 (<see cref="SegmentFormat.TermFrom"/>).</summary>
    public static List<string> SegmentsBefore(string directory, long cutoff)
    {
        var files = new List<string>();
        Take(Directory.GetFiles(directory, NamesOf(SegmentFormat.Extension + Mark)));
        string copies = Path.Combine(directory, Copies);
        if (Directory.Exists(copies)) Take(Directory.GetFiles(copies, NamesOf(SegmentFormat.Extension)));
        return files;

        void Take(string[] segments)
        {
            foreach (string path in segments)
            {
                string name = Path.GetFileName(path);
                if (name.EndsWith(Mark, StringComparison.Ordinal)) name = name[..^Mark.Length];
                long written = SegmentFormat.WrittenAt(path);
                if ((SegmentFormat.TryParseName(name, out var said) ? SegmentFormat.TermFrom(said.Starts, written) : written) < cutoff) files.Add(path);
            }
        }
    }

    /// <summary>What lies beside a segment, under the same name but for the ending, whether it is there or not.</summary>
    public static IEnumerable<string> Beside(string segment)
    {
        string mark = segment.EndsWith(Mark, StringComparison.Ordinal) ? Mark : "";
        string stem = segment[..^(SegmentFormat.Extension.Length + mark.Length)];
        foreach (string ending in s_beside) yield return stem + ending + mark;
        if (mark.Length == 0) yield return stem + ".tix";
    }

    /// <summary>What is left when no segment is there any more it could belong to.</summary>
    public static List<string> LeftAlone(string directory)
    {
        var files = new List<string>();
        if (Directory.GetFiles(directory, NamesOf(SegmentFormat.Extension + Mark)).Length > 0) return files;
        foreach (string ending in s_beside) files.AddRange(Directory.GetFiles(directory, NamesOf(ending + Mark)));
        string catalogue = Path.Combine(directory, Catalogue + Mark);
        if (File.Exists(catalogue)) files.Add(catalogue);
        return files;
    }

    /// <summary>Takes the directory of copies away when there is nothing in it any more.</summary>
    public static void DeleteEmptyDirectory(string directory)
    {
        string copies = Path.Combine(directory, Copies);
        if (Directory.Exists(copies) && !Directory.EnumerateFileSystemEntries(copies).Any()) Directory.Delete(copies);
    }

    private static string NamesOf(string ending) => SegmentFormat.NameStart + "*" + ending;
}
