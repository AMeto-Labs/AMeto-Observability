using Microsoft.Extensions.Logging;

namespace Ameto.Tracing.Storage;

// ── A merge's source that outlived its delete ────────────────────────────────────
//
// A compaction publishes its merged segment, moves the catalog from its sources to it, and then deletes
// the sources' files — once, best effort (DeleteSegmentFiles). A delete that is refused leaves the .trc:
// on Windows a handle that does not share delete keeps its file — an antivirus, a backup agent, or, in
// v1.0.7.134, a span scan's cursor that a read cut short left open. A process that stops between the
// catalog's move and the deletes leaves every file of the sources. Either way the next start lists a .trc
// the catalog does not name and adopts it (ReconcileCatalog) — beside the merged segment that holds the
// same spans. Every read that adds segments up then counts those spans twice, until retention reaches
// their window: the window statistics once the comeback's .stats is rebuilt, the trace volume and the
// trace list from its spans. The span scan hands each span over once, but reads both copies, and its
// budget pays for both.
//
// So the start looks before it adopts. An uncatalogued segment whose every span — trace id, span id,
// start — is in ONE catalogued segment whose range covers its own is not adopted: it goes, with whatever
// sidecars it still has, into redundant/, which the listing (top-level *.trc) does not see, and is said.
// Nothing is deleted. Anything short of that proof is adopted as before: a flush the process stopped
// between its rename and its catalog write holds spans no other file has, a file only partly held may be
// the only copy of the rest, and a comparison that could not be made proves nothing. The holder must be
// catalogued: two uncatalogued copies of one segment each hold all of the other, and a rule that took
// "any other segment" would set both aside.
public sealed partial class TraceStorageEngine
{
    /// <summary>
    /// The subdirectory of the data directory that the start moves a segment into when a catalogued
    /// segment already holds every span of it (<see cref="SetAsideRedundantSegments"/>).
    /// </summary>
    internal const string RedundantDirectoryName = "redundant";

    /// <summary>
    /// What the comparison holds for each span of the uncatalogued segment: its identity — trace id, span
    /// id, start, 32 bytes — and whether the holder was seen to have it, one more.
    /// </summary>
    internal const int SetAsideBytesPerSpan = 33;

    /// <summary>
    /// The most spans an uncatalogued segment may hold for the start to compare it: what one compaction
    /// pass may spend, <paramref name="mergeBudgetBytes"/>, at <see cref="SetAsideBytesPerSpan"/> a span.
    /// The cold load runs on the compaction worker before its first pass, so the two never spend at once.
    /// A larger segment is adopted, as before, and said.
    /// </summary>
    internal static int SetAsideMaxSpansFor(long mergeBudgetBytes) =>
        (int)Math.Clamp(mergeBudgetBytes / SetAsideBytesPerSpan, 0L, Array.MaxLength);

    /// <summary>
    /// The sidecars a segment's <c>.trc</c> may have beside it, by extension: what a delete of a segment
    /// takes with it (<see cref="DeleteSegmentFiles"/>), and what a set-aside moves with it.
    /// </summary>
    private static readonly string[] SegmentSidecarExtensions = [".stats", ".svcgraph", ".tracesum", ".tix"];

    /// <summary>
    /// Test seam: the start is about to compare an uncatalogued segment (the first) with a catalogued one
    /// that covers its range (the second) — what it throws, the comparison threw.
    /// </summary>
    internal Action<SpanSegmentInfo, SpanSegmentInfo>? _setAsideComparingForTest;

    /// <summary>
    /// <paramref name="loaded"/> without the uncatalogued segments a catalogued one already holds, which
    /// it moves into <see cref="RedundantDirectoryName"/> — see the note above. Runs on the start's cold
    /// scan, before the catalog step adopts what it does not name; reads only the catalog's published
    /// snapshot, and costs nothing on a start where the catalog names every file, the ordinary one.
    /// </summary>
    private List<SpanSegmentInfo> SetAsideRedundantSegments(List<SpanSegmentInfo> loaded)
    {
        var (named, unknown, _) = SplitByCatalog(loaded);
        if (unknown.Count == 0 || named.Count == 0) return loaded;

        HashSet<string>? setAside = null;
        foreach (var seg in unknown)
        {
            if (HolderOf(seg, named) is not { } holder) continue;
            if (!TryMoveAside(seg, holder, out string movedTo)) continue;
            LogSegmentSetAside(_logger, seg.FilePath, holder.FilePath, movedTo);
            (setAside ??= new HashSet<string>(StringComparer.Ordinal)).Add(seg.FilePath);
        }
        if (setAside is null) return loaded;

        var kept = new List<SpanSegmentInfo>(loaded.Count - setAside.Count);
        foreach (var seg in loaded)
            if (!setAside.Contains(seg.FilePath)) kept.Add(seg);
        return kept;
    }

    /// <summary>
    /// The catalogued segment of <paramref name="named"/> whose range covers <paramref name="seg"/>'s and
    /// that holds every span of it, by trace id, span id and start; null when none does — and when the
    /// comparison cannot be made, too large or a read failed, since a doubt adopts.
    ///
    /// <para>The segment's own spans are read once, on the first segment that could hold them, into a
    /// sorted array of identities, each once; each candidate is then read over that segment's range alone,
    /// every span of it looked up there. One array and one flag a span, not a set of each: the start may
    /// run on a host whose whole budget for a merge is a few tens of megabytes.</para>
    /// </summary>
    private SpanSegmentInfo? HolderOf(SpanSegmentInfo seg, List<SpanSegmentInfo> named)
    {
        if (seg.SpanCount <= 0) return null;

        SpanIdentity[]? own  = null;    // the segment's spans, sorted, each once: [0, count)
        bool[]?         seen = null;    // which of them the candidate in hand was seen to hold
        int             count = 0;
        foreach (var candidate in named)
        {
            if (string.Equals(candidate.FilePath, seg.FilePath, StringComparison.Ordinal)) continue;   // never itself
            if (candidate.MinStartNano > seg.MinStartNano || candidate.MaxStartNano < seg.MaxStartNano) continue;
            if (own is null && seg.SpanCount > SetAsideMaxSpansFor(_mergeBudgetBytes))
            {
                LogSegmentTooLargeToCompare(_logger, seg.FilePath, seg.SpanCount, candidate.FilePath);
                return null;
            }
            try
            {
                _setAsideComparingForTest?.Invoke(seg, candidate);
                if (own is null)
                {
                    // Once per segment the start compares, and only here: an array of the size its header
                    // gives, not a pooled one a single start would keep rented for the life of the process.
                    own = new SpanIdentity[seg.SpanCount];
                    foreach (var s in SpanReader.ReadSpansBetween(seg.FilePath, long.MinValue, long.MaxValue, CancellationToken.None))
                    {
                        if (count == own.Length) return null;   // more spans than its header says: a doubt
                        own[count++] = SpanIdentity.Of(s);
                    }
                    if (count == 0) return null;
                    Array.Sort(own, 0, count);
                    count = DistinctSorted(own, count);
                    seen  = new bool[count];
                }
                else Array.Clear(seen!);

                int left = count;
                foreach (var s in SpanReader.ReadSpansBetween(candidate.FilePath, seg.MinStartNano, seg.MaxStartNano, CancellationToken.None))
                {
                    int at = Array.BinarySearch(own, 0, count, SpanIdentity.Of(s));
                    if (at < 0 || seen![at]) continue;
                    seen[at] = true;
                    if (--left == 0) return candidate;
                }
            }
            catch (Exception ex)
            {
                // Whatever it was, the start goes on: the file is adopted, and read where it is read for an
                // answer, which says what is wrong with it there.
                LogSegmentNotCompared(_logger, ex, seg.FilePath, candidate.FilePath);
                return null;
            }
        }
        return null;
    }

    /// <summary>Keeps the first of each run of equal identities in <c>[0, count)</c>; returns how many are left.</summary>
    private static int DistinctSorted(SpanIdentity[] sorted, int count)
    {
        int kept = 1;
        for (int i = 1; i < count; i++)
            if (!sorted[i].Equals(sorted[kept - 1])) sorted[kept++] = sorted[i];
        return kept;
    }

    /// <summary>
    /// A span as the start's comparison knows it — trace id, span id, start: 32 bytes, ordered so that a
    /// sorted array of them answers a binary search. <see cref="TraceId"/> orders itself but does not say
    /// so to the generic comparer, which the sort and the search use without boxing only through this.
    /// </summary>
    private readonly record struct SpanIdentity(TraceId Trace, ulong Span, long Start) : IComparable<SpanIdentity>
    {
        public static SpanIdentity Of(SpanRecord s) => new(s.TraceId, s.SpanId.RawValue, s.StartTimeUnixNano);

        public int CompareTo(SpanIdentity other)
        {
            int c = Trace.CompareTo(other.Trace);
            if (c != 0) return c;
            c = Span.CompareTo(other.Span);
            return c != 0 ? c : Start.CompareTo(other.Start);
        }
    }

    /// <summary>
    /// Moves <paramref name="seg"/>'s <c>.trc</c>, and each sidecar it still has, into
    /// <see cref="RedundantDirectoryName"/>. False — and the segment adopted, as before — when the
    /// <c>.trc</c> will not move; a sidecar that will not is left where it is, which nothing reads
    /// without its <c>.trc</c>.
    /// </summary>
    private bool TryMoveAside(SpanSegmentInfo seg, SpanSegmentInfo holder, out string movedTo)
    {
        string dir = Path.Combine(_dataDir, RedundantDirectoryName);
        movedTo = Path.Combine(dir, Path.GetFileName(seg.FilePath));
        try
        {
            Directory.CreateDirectory(dir);
            File.Move(seg.FilePath, movedTo);   // never over a file already there
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSegmentNotSetAside(_logger, ex, seg.FilePath, holder.FilePath, dir);
            return false;
        }
        foreach (string ext in SegmentSidecarExtensions)
        {
            string sidecar = Path.ChangeExtension(seg.FilePath, ext);
            try { if (File.Exists(sidecar)) File.Move(sidecar, Path.ChangeExtension(movedTo, ext)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* left beside: inert without its .trc */ }
        }
        return true;
    }

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Trace segment {File} is not in the trace catalog, and every span in it is in the catalogued segment "
                + "{Holder}: a compaction's source whose delete did not complete — a reader or another program held it, "
                + "or the server stopped first. Moved to {MovedTo} rather than read a second time; nothing was deleted")]
    private static partial void LogSegmentSetAside(ILogger logger, string file, string holder, string movedTo);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Trace segment {File} holds only spans that the catalogued segment {Holder} holds, but could not be "
                + "moved to {Directory}: it is read as before, and its spans count twice in the window statistics, the "
                + "trace volume and the trace list until retention removes it")]
    private static partial void LogSegmentNotSetAside(ILogger logger, Exception exception, string file, string holder, string directory);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Trace segment {File} is not in the trace catalog and could not be compared with the catalogued segment "
                + "{Holder}, which covers its range: it is adopted, as before. Were it a compaction's source whose delete "
                + "did not complete, its spans count twice in the window statistics, the trace volume and the trace list "
                + "until retention removes it")]
    private static partial void LogSegmentNotCompared(ILogger logger, Exception exception, string file, string holder);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Trace segment {File} is not in the trace catalog, and its {SpanCount} spans are more than the start "
                + "compares with the catalogued segment {Holder}, which covers its range, in one compaction pass's memory: "
                + "it is adopted, as before. Were it a compaction's source whose delete did not complete, its spans count "
                + "twice in the window statistics, the trace volume and the trace list until retention removes it")]
    private static partial void LogSegmentTooLargeToCompare(ILogger logger, string file, int spanCount, string holder);
}
