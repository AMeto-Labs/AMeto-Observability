namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// The files of the store at one moment. A list is never changed, a change makes another one; and
/// it holds its files, so that who holds the list can read them all to the end, whatever has become
/// of them in the store meanwhile.
/// </summary>
internal sealed class SegmentList
{
    private Holders _holders = new();

    private SegmentList(SpanSegment[] files, OlderParts older)
    {
        Files = files;
        Older = older;
    }

    /// <summary>A list of no files, held once, by the caller.</summary>
    public static SegmentList Empty() => new([], new OlderParts());

    /// <summary>
    /// By the start of their last span, the latest first. What is known of a file without reading it
    /// can be looked at by anyone; to read it, hold the list.
    /// </summary>
    public SpanSegment[] Files { get; }

    /// <summary>What these files have of the traces that also have spans in no file yet.</summary>
    public OlderParts Older { get; }

    /// <summary>False when nobody holds it any more, and its files may be closed.</summary>
    public bool TryHold() => _holders.TryAdd();

    public void LetGo()
    {
        if (!_holders.Remove()) return;
        foreach (var file in Files) file.LetGo();
    }

    /// <summary>
    /// The list that comes after this one, held once, by the caller. A name is in it once: of two
    /// files with one name it has the one added.
    /// </summary>
    /// <param name="added">Files the caller holds. The list holds them too.</param>
    /// <param name="goes">Which of the files are not in it any more.</param>
    /// <param name="sameSpans">The spans are the same in other files, so what was found out about them stays true.</param>
    /// <param name="hasReturned">Something is there again that was away: see <see cref="OlderParts.Returned"/>.</param>
    public SegmentList With(IReadOnlyList<SpanSegment> added, Predicate<SpanSegment>? goes, bool sameSpans, bool hasReturned = false)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in added) names.Add(file.Name);
        var files = new List<SpanSegment>(Files.Length + added.Count);
        files.AddRange(added);
        foreach (var file in Files)
            if (!names.Contains(file.Name) && goes?.Invoke(file) != true) files.Add(file);
        files.Sort(static (a, b) =>
        {
            int order = b.Facts.Starts.To.CompareTo(a.Facts.Starts.To);
            return order != 0 ? order : string.CompareOrdinal(a.Name, b.Name);
        });
        long returned = Older.Returned;
        if (hasReturned) foreach (var file in files) returned = Math.Max(returned, file.Facts.Generation);
        // Made first and held after: nothing is held for a list that there was no memory for.
        var list = new SegmentList([.. files], sameSpans && !hasReturned ? Older : new OlderParts(returned));
        foreach (var file in list.Files)
            if (!file.TryHold()) throw new InvalidOperationException($"{file.Name} is closed.");
        return list;
    }
}
