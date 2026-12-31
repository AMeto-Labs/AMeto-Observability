namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// What the versions of the server before this format left in the directory. None of it is read: the
/// first start after the update gives the files the ending <c>.old</c>, and they are deleted when the
/// term of the traces in them is over. Until then going back to the version that wrote them is a
/// matter of taking the ending off again.
///
/// <para>A SEGMENT WITHOUT ITS NAME IS KEPT TOO. Those versions write one as <c>.trc.tmp</c> and rename it, and a power loss may
/// take the rename back and leave the file: whole, and with the only copy of its spans. The version that wrote
/// it gives it its name at its next start, or deletes it when it is not whole.</para>
/// </summary>
internal static class EarlierFiles
{
    public const string Mark = ".old";

    /// <summary>What lay beside each segment, and the catalogue of them all.</summary>
    private static readonly string[] s_beside = [".stats", ".svcgraph", ".tracesum"];
    private const string Catalogue = "traces.manifest";

    /// <summary>The ending of a file that has not been given its name yet.</summary>
    private const string Unnamed = ".tmp";

    /// <summary>Copies of segments, which one of those versions put into a directory of their own.</summary>
    private const string Copies = "redundant";

    /// <summary>The files that go with the segments and are to be kept as they are, and the segments that have no name yet.</summary>
    public static List<string> ToKeep(string directory)
    {
        var files = new List<string>();
        files.AddRange(Directory.GetFiles(directory, NamesOf(SegmentFormat.Extension + Unnamed)));
        foreach (string ending in s_beside)
        {
            files.AddRange(Directory.GetFiles(directory, NamesOf(ending + Unnamed)));
            files.AddRange(Directory.GetFiles(directory, NamesOf(ending)));
        }
        string catalogue = Path.Combine(directory, Catalogue);
        if (File.Exists(catalogue)) files.Add(catalogue);
        return files;
    }

    /// <summary>Of a file without a name, <c>spans-….tmp</c>: whether one of those versions may give it one yet. It is a segment, or lies beside one.</summary>
    public static bool MayBeWhole(string path)
    {
        foreach (string ending in s_beside)
            if (path.EndsWith(ending + Unnamed, StringComparison.OrdinalIgnoreCase))
                return File.Exists(path[..^(ending.Length + Unnamed.Length)] + SegmentFormat.Extension + Unnamed);
        return path.EndsWith(SegmentFormat.Extension + Unnamed, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The index files, which those versions make anew when they are not there, and what nobody finished.</summary>
    public static string[] ToDelete(string directory) =>
        [.. Directory.GetFiles(directory, "*.tix"), .. Directory.GetFiles(directory, "*.tix.tmp"), .. Directory.GetFiles(directory, Catalogue + ".tmp")];

    /// <summary>The segments whose term is counted from before <paramref name="cutoff"/>, in nanoseconds since 1970 (<see cref="SegmentFormat.TermFrom"/>).</summary>
    public static List<string> SegmentsBefore(string directory, long cutoff)
    {
        var files = new List<string>();
        Take(Directory.GetFiles(directory, NamesOf(SegmentFormat.Extension + Mark)));
        Take(Directory.GetFiles(directory, NamesOf(SegmentFormat.Extension + Unnamed + Mark)));
        string copies = Path.Combine(directory, Copies);
        if (Directory.Exists(copies)) Take(Directory.GetFiles(copies, NamesOf(SegmentFormat.Extension)));
        return files;

        void Take(string[] segments)
        {
            foreach (string path in segments)
            {
                string name = Path.GetFileName(path);
                if (name.EndsWith(Mark, StringComparison.Ordinal))    name = name[..^Mark.Length];
                if (name.EndsWith(Unnamed, StringComparison.Ordinal)) name = name[..^Unnamed.Length];
                long written = SegmentFormat.WrittenAt(path);
                if ((SegmentFormat.TryParseName(name, out var said) ? SegmentFormat.TermFrom(said.Starts, written) : written) < cutoff) files.Add(path);
            }
        }
    }

    /// <summary>What lies beside a segment, under the same name but for the ending, whether it is there or not.</summary>
    public static IEnumerable<string> Beside(string segment)
    {
        string mark = segment.EndsWith(Mark, StringComparison.Ordinal) ? Mark : "";
        string stem = segment[..^mark.Length];
        bool isUnnamed = stem.EndsWith(Unnamed, StringComparison.Ordinal);
        if (isUnnamed) stem = stem[..^Unnamed.Length];
        stem = stem[..^SegmentFormat.Extension.Length];
        foreach (string ending in s_beside)
        {
            yield return stem + ending + mark;
            if (isUnnamed) yield return stem + ending + Unnamed + mark;     // they get their names before it does: some may have
        }
        if (mark.Length == 0) yield return stem + ".tix";
    }

    /// <summary>
    /// What is left when no segment is there any more it could belong to: none that is set aside, and none that waits to be, because another program
    /// has it. What lies beside that one has its ending already.
    /// </summary>
    public static List<string> LeftAlone(string directory)
    {
        var files = new List<string>();
        if (Directory.GetFiles(directory, NamesOf(SegmentFormat.Extension + Mark)).Length > 0
         || Directory.GetFiles(directory, NamesOf(SegmentFormat.Extension + Unnamed + Mark)).Length > 0
         || Directory.GetFiles(directory, NamesOf(SegmentFormat.Extension + Unnamed)).Length > 0
         || Array.Exists(Directory.GetFiles(directory, NamesOf(SegmentFormat.Extension)), static path => SegmentFormat.TryParseName(Path.GetFileName(path), out var said) && said.NamedAt == 0))
            return files;
        foreach (string ending in s_beside)
        {
            files.AddRange(Directory.GetFiles(directory, NamesOf(ending + Mark)));
            files.AddRange(Directory.GetFiles(directory, NamesOf(ending + Unnamed + Mark)));
        }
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
