using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Ameto.Tracing.Storage;

// ── What a compaction that did not finish leaves behind ──────────────────────────
//
// A compaction writes its merged segment, moves the catalog from its sources to it, and then deletes the
// sources' files — once, best effort, until the catalog listed what a merge lets go of (TraceStorageEngine.
// Retired.cs): a start now deletes a listed leftover instead of reading it, and what comes here is what the
// list does not name — a leftover of a build before it, or of a stop the catalog's write was refused to.
// Any step can be the last one:
//   - a delete that is refused leaves a source's .trc: on Windows a handle that does not share delete keeps
//     its file — an antivirus, a backup agent, or, in v1.0.7.134, a span scan's cursor that a read cut short
//     left open;
//   - a process that stops between the catalog's move and the deletes leaves every file of the sources;
//   - a process that stops between the merged segment's rename and the catalog's move leaves the merged
//     segment, beside the catalogued sources that hold its spans between them (PublishMerged).
// Each way the next start lists a .trc the catalog does not name and adopts it (ReconcileCatalog), beside
// catalogued segments holding the same spans. Every read that adds segments up then counts those spans
// twice, until retention reaches their window: the window statistics once the comeback's .stats is rebuilt,
// the trace volume and the trace list from its spans. The span scan hands each span over once, but reads
// both copies, and its budget pays for both.
//
// So the start looks before it adopts. An uncatalogued segment whose every span — trace id, span id,
// start — is in the catalogued segments that meet its range, in one of them or across several, is not
// adopted: it goes, with whatever sidecars it still has, into redundant/, which the listing (top-level
// *.trc) does not see, and is said. Nothing is deleted then; retention removes it with the window it holds
// (PruneRedundantSegments). Anything short of that proof is adopted as before: a flush the process stopped
// between its rename and its catalog write holds spans no other file has; a file only partly held may be
// the only copy of the rest; and a comparison that could not be made — too large, a read that failed, a
// span count unlike its header's, the start's time for it spent — proves nothing. The holders must be
// catalogued: two uncatalogued copies of one segment each hold all of the other, and a rule that took any
// other segment would set both aside.
public sealed partial class TraceStorageEngine
{
    /// <summary>
    /// The subdirectory of the data directory that the start moves a segment into when catalogued segments
    /// already hold every span of it (<see cref="SetAsideRedundantSegments"/>), and that retention clears
    /// by the same cutoff as the catalogued segments (<see cref="PruneRedundantSegments"/>).
    /// </summary>
    internal const string RedundantDirectoryName = "redundant";

    /// <summary>
    /// What the comparison holds for each span of the uncatalogued segment: its identity — trace id, span
    /// id, start, 32 bytes — and whether a catalogued segment was seen to have it, one more.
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
    /// How long one start may spend comparing uncatalogued segments, ALL OF THEM together — as
    /// <see cref="LoadRetryBudget"/> bounds its waiting on busy files. The cold tier is not served until
    /// the load ends, and trace alert rules wait for it; an install whose catalog names little — restored
    /// from an older backup, segments copied in, a manifest that will not write — would read for minutes
    /// on every start. Past it the rest are adopted, as before, and said once.
    /// </summary>
    internal static readonly TimeSpan SetAsideBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The sidecars a segment's <c>.trc</c> may have beside it, by extension: what a delete of a segment
    /// takes with it (<see cref="DeleteSegmentFiles"/>), and what a set-aside moves with it.
    /// </summary>
    private static readonly string[] SegmentSidecarExtensions = [".stats", ".svcgraph", ".tracesum", ".tix"];

    /// <summary>
    /// Test seam: the start is about to compare an uncatalogued segment (the first) with a catalogued one
    /// that meets its range (the second) — what it throws, the comparison threw.
    /// </summary>
    internal Action<SpanSegmentInfo, SpanSegmentInfo>? _setAsideComparingForTest;

    /// <summary>
    /// Test seam: given how many uncatalogued segments the start has compared so far, how long it has spent
    /// comparing — held to <see cref="SetAsideBudget"/> before each catalogued segment it reads. Null in
    /// production: the clock answers.
    /// </summary>
    internal Func<int, TimeSpan>? _setAsideElapsedForTest;

    /// <summary>
    /// <paramref name="loaded"/> without the uncatalogued segments the catalogued ones already hold, which
    /// it moves into <see cref="RedundantDirectoryName"/> — see the note above. Runs on the start's cold
    /// scan, before the catalog step adopts what it does not name; reads only the catalog's published
    /// snapshot, and costs nothing on a start where the catalog names every file, the ordinary one.
    /// </summary>
    private List<SpanSegmentInfo> SetAsideRedundantSegments(List<SpanSegmentInfo> loaded)
    {
        var (named, unknown, _) = SplitByCatalog(loaded);
        if (unknown.Count == 0 || named.Count == 0) return loaded;

        long started  = Stopwatch.GetTimestamp();
        int  compared = 0;
        HashSet<string>? setAside = null;
        List<string>? leftBeside = null;   // the names of those a sidecar of stayed in the data directory
        for (int i = 0; i < unknown.Count; i++)
        {
            var seg = unknown[i];
            // ONE THIS PROCESS ALREADY SERVES STAYS WHERE IT IS: its own flush published it before the listing,
            // and the catalog would not name it — the file the cold scan keeps when it cannot open it (above it,
            // in ScanColdSegments), for the same reason. Moved from under the snapshot, the first read of it met
            // a file gone, and its window read as lost until retention passed it.
            if (InColdSnapshot(seg.FilePath)) continue;

            // Stopped before any read, of this segment or a catalogued one, when the start's time for comparing
            // is spent — said once, with how many are left — or a teardown has begun, which waits for this load
            // and has no use for its answer.
            var holders = HoldersOf(seg, named, started, compared, out bool stopped);
            if (stopped)
            {
                if (Volatile.Read(ref _writesClosed) == 0)
                    LogSetAsideBudgetSpent(_logger, (int)SetAsideBudget.TotalSeconds, unknown.Count - i);
                break;
            }
            compared++;
            if (holders is null) continue;

            if (!TryMoveAside(seg, holders, out string movedTo, out bool sidecarLeft)) continue;
            LogSegmentSetAside(_logger, seg.FilePath, NamesOf(holders), movedTo);
            (setAside ??= new HashSet<string>(StringComparer.Ordinal)).Add(seg.FilePath);
            if (sidecarLeft) (leftBeside ??= []).Add(Path.GetFileName(seg.FilePath));
        }
        // A SIDECAR THAT WOULD NOT MOVE stays beside no .trc, which the start does not list: its segment's name goes
        // on the catalog's list of files let go of, and the retry deletes it from the data directory — never from
        // redundant/, where its .trc now is.
        if (leftBeside is not null)
        {
            LogSidecarsLeftBeside(_logger, leftBeside.Count, leftBeside[0]);
            ListLeftBehind(leftBeside);
        }
        if (setAside is null) return loaded;

        var kept = new List<SpanSegmentInfo>(loaded.Count - setAside.Count);
        foreach (var seg in loaded)
            if (!setAside.Contains(seg.FilePath)) kept.Add(seg);
        return kept;
    }

    /// <summary>Whether the start's time for comparing (<see cref="SetAsideBudget"/>) is spent.</summary>
    private bool SetAsideBudgetSpent(long started, int compared) =>
        (_setAsideElapsedForTest?.Invoke(compared) ?? Stopwatch.GetElapsedTime(started)) >= SetAsideBudget;

    /// <summary>
    /// The catalogued segments of <paramref name="named"/> that meet <paramref name="seg"/>'s range and hold
    /// every span of it between them, by trace id, span id and start — each of them giving at least one;
    /// null when they do not, and when the comparison cannot be made (too large, a read that failed, a span
    /// count unlike its header's), since a doubt adopts. <paramref name="stopped"/> when the start's time
    /// for comparing ran out, or a teardown began, before the answer: the caller stops there.
    ///
    /// <para>The segment's own spans are read once, on the first segment that could hold any of them, into
    /// a sorted array of identities, each once; each catalogued segment is then read over that range alone,
    /// every span of it looked up there and marked found — in ONE set of flags for all of them, so spans
    /// two segments hold between them count as held. A merge's output that the process stopped before
    /// cataloguing is held that way, by the sources it was made from. One array and one flag a span, not a
    /// set of each: the start may run on a host whose whole budget for a merge is a few tens of
    /// megabytes.</para>
    /// </summary>
    private List<SpanSegmentInfo>? HoldersOf(SpanSegmentInfo seg, List<SpanSegmentInfo> named, long started,
                                             int compared, out bool stopped)
    {
        stopped = false;
        if (seg.SpanCount <= 0) return null;

        SpanIdentity[]? own  = null;    // the segment's spans, sorted, each once: [0, count)
        bool[]?         seen = null;    // which of them a catalogued segment was seen to hold — any of them
        int             count = 0, left = 0;
        List<SpanSegmentInfo>? holders = null;
        foreach (var candidate in named)
        {
            if (string.Equals(candidate.FilePath, seg.FilePath, StringComparison.Ordinal)) continue;   // never itself
            if (candidate.MaxStartNano < seg.MinStartNano || candidate.MinStartNano > seg.MaxStartNano) continue;
            if (own is null && seg.SpanCount > SetAsideMaxSpansFor(_mergeBudgetBytes))
            {
                LogSegmentTooLargeToCompare(_logger, seg.FilePath, seg.SpanCount, candidate.FilePath);
                return null;
            }
            if (Volatile.Read(ref _writesClosed) != 0 || SetAsideBudgetSpent(started, compared))
            {
                stopped = true;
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
                        if (count == own.Length) throw SpanCountUnlikeHeader(seg, "more than");
                        own[count++] = SpanIdentity.Of(s);
                    }
                    // FEWER IS A DOUBT TOO. A footer torn short ends every walk of the file early, and says
                    // nothing (SpanReader.ReadTraceIndex): "every span" would be every span the walk reached.
                    if (count != own.Length) throw SpanCountUnlikeHeader(seg, $"only {count} of");
                    Array.Sort(own, 0, count);
                    count = DistinctSorted(own, count);
                    seen  = new bool[count];
                    left  = count;
                }

                bool gave = false;
                foreach (var s in SpanReader.ReadSpansBetween(candidate.FilePath, seg.MinStartNano, seg.MaxStartNano, CancellationToken.None))
                {
                    int at = Array.BinarySearch(own, 0, count, SpanIdentity.Of(s));
                    if (at < 0 || seen![at]) continue;
                    seen[at] = true;
                    gave     = true;
                    if (--left == 0) break;
                }
                if (gave) (holders ??= []).Add(candidate);
                if (left == 0) return holders;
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

    private static InvalidDataException SpanCountUnlikeHeader(SpanSegmentInfo seg, string read) =>
        new($"The walk of {Path.GetFileName(seg.FilePath)} read {read} the {seg.SpanCount} spans its header counts");

    /// <summary>Keeps the first of each run of equal identities in <c>[0, count)</c>; returns how many are left.</summary>
    private static int DistinctSorted(SpanIdentity[] sorted, int count)
    {
        int kept = 1;
        for (int i = 1; i < count; i++)
            if (!sorted[i].Equals(sorted[kept - 1])) sorted[kept++] = sorted[i];
        return kept;
    }

    /// <summary>The file names of <paramref name="segments"/>, for a log line.</summary>
    private static string NamesOf(List<SpanSegmentInfo> segments)
    {
        var names = new string[segments.Count];
        for (int i = 0; i < names.Length; i++) names[i] = Path.GetFileName(segments[i].FilePath);
        return string.Join(", ", names);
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
    /// <see cref="RedundantDirectoryName"/> — under a name no file there has (<see cref="FreePathAside"/>).
    /// False — and the segment adopted, as before — when the <c>.trc</c> will not move; a sidecar that will
    /// not is left where it is, which nothing reads without its <c>.trc</c>, and said in
    /// <paramref name="sidecarLeft"/>, for the caller to list.
    ///
    /// <para>THE <c>.trc</c> FIRST. A stop between two moves then leaves sidecars in the data directory beside no
    /// <c>.trc</c> — inert — and never a sidecar in <c>redundant/</c> whose <c>.trc</c> is still where a start would
    /// compare it again; the sweep of <c>redundant/</c> (<see cref="DeleteOrphanSidecarsAside"/>) asks both places
    /// all the same.</para>
    /// </summary>
    private bool TryMoveAside(SpanSegmentInfo seg, List<SpanSegmentInfo> holders, out string movedTo, out bool sidecarLeft)
    {
        string dir = Path.Combine(_dataDir, RedundantDirectoryName);
        movedTo = Path.Combine(dir, Path.GetFileName(seg.FilePath));
        sidecarLeft = false;
        try
        {
            Directory.CreateDirectory(dir);
            movedTo = FreePathAside(dir, seg.FilePath);
            File.Move(seg.FilePath, movedTo);   // never over a file already there
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSegmentNotSetAside(_logger, ex, seg.FilePath, NamesOf(holders), dir);
            return false;
        }
        foreach (string ext in SegmentSidecarExtensions)
        {
            string sidecar = Path.ChangeExtension(seg.FilePath, ext);
            try { if (File.Exists(sidecar)) File.Move(sidecar, Path.ChangeExtension(movedTo, ext)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { sidecarLeft = true; }   // left beside: inert without its .trc
        }
        return true;
    }

    /// <summary>
    /// Where a segment's <c>.trc</c> goes in <paramref name="dir"/>: under its own name, or — taken by a copy
    /// set aside before (the files put back by hand, a backup restored over the directory) — under the same
    /// name with a new nonce, so that the name still says its window (<see cref="SpanWriter.TryParseSegmentName"/>)
    /// and no sidecar of it lands on another's. Never a name any file of a segment there has.
    /// </summary>
    private static string FreePathAside(string dir, string trcPath)
    {
        string stem = Path.GetFileNameWithoutExtension(trcPath);
        if (IsFreeAside(dir, stem)) return Path.Combine(dir, stem + ".trc");

        // spans-{min}-{max}-{count}-{nonce}: the nonce replaced; a name without one, or not of that shape, gains one.
        int    dash = stem.LastIndexOf('-');
        string head = dash > 0 && SpanWriter.TryParseSegmentName(stem[..dash] + ".trc", out _, out _) ? stem[..dash] : stem;
        for (int attempt = 0; attempt < 16; attempt++)
        {
            string next = head + "-" + Guid.NewGuid().ToString("N")[..8];
            if (IsFreeAside(dir, next)) return Path.Combine(dir, next + ".trc");
        }
        throw new IOException($"No free name in {dir} for {Path.GetFileName(trcPath)}");
    }

    private static bool IsFreeAside(string dir, string stem)
    {
        if (File.Exists(Path.Combine(dir, stem + ".trc"))) return false;
        foreach (string ext in SegmentSidecarExtensions)
            if (File.Exists(Path.Combine(dir, stem + ext))) return false;
        return true;
    }

    /// <summary>
    /// Retention, for the segments a start set aside (<see cref="RedundantDirectoryName"/>): one whose newest
    /// span, by its header, started before <paramref name="cutoffNano"/> goes with its sidecars — the cutoff,
    /// and the rule, a catalogued segment goes by (<see cref="PruneCore"/>), so that a copy never outlives the
    /// window it holds. A header that will not read, or one in a layout this build does not know, keeps its
    /// file and says so: what cannot be dated is not deleted. How many went.
    /// </summary>
    private int PruneRedundantSegments(long cutoffNano)
    {
        string dir = Path.Combine(_dataDir, RedundantDirectoryName);
        if (!Directory.Exists(dir)) return 0;

        string[] files;
        try { files = Directory.GetFiles(dir, "*.trc", SearchOption.TopDirectoryOnly); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogRedundantSegmentsNotListed(_logger, ex, dir);
            return 0;
        }

        int removed = 0;
        foreach (string trc in files)
        {
            // The version as well as the range: offsets 10 and 18 are a timestamp only in a layout this build knows.
            if (!SpanReader.TryReadHeaderRange(trc, out _, out long maxNano, out ushort version)
             || version < 2 || version > SpanReader.MaxKnownVersion)
            {
                LogRedundantSegmentUndated(_logger, trc);
                continue;
            }
            if (maxNano >= cutoffNano) continue;
            DeleteSegmentFiles(trc);
            if (!File.Exists(trc)) removed++;
        }
        if (removed > 0) LogRedundantSegmentsPruned(_logger, removed, dir);
        DeleteOrphanSidecarsAside(dir);
        return removed;
    }

    /// <summary>
    /// Deletes each sidecar in <paramref name="dir"/> whose <c>.trc</c> is in neither it nor the data directory —
    /// what a delete above left when one of a segment's files was refused, or a stop between two of them. Nothing
    /// reads such a file, and it has no header to date it by, so it is not left for a cutoff. One whose
    /// <c>.trc</c> is in either place, or could not be looked at there, is kept: a set-aside may still be under
    /// way for it (<see cref="TryMoveAside"/>). Every retention pass sweeps again what one could not delete.
    /// How many went.
    /// </summary>
    private int DeleteOrphanSidecarsAside(string dir)
    {
        string[] files;
        try { files = Directory.GetFiles(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogRedundantSegmentsNotListed(_logger, ex, dir);
            return 0;
        }

        int removed = 0;
        foreach (string file in files)
        {
            if (!IsSidecar(file)) continue;
            string trcName = Path.GetFileNameWithoutExtension(file) + ".trc";
            if (Ameto.Core.FileLook.Of(Path.Combine(dir, trcName))      != Ameto.Core.FilePresence.Gone) continue;
            if (Ameto.Core.FileLook.Of(Path.Combine(_dataDir, trcName)) != Ameto.Core.FilePresence.Gone) continue;
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (Ameto.Core.FileLook.Of(file) == Ameto.Core.FilePresence.Gone) removed++;
        }
        if (removed > 0) LogOrphanSidecarsPruned(_logger, removed, dir);
        return removed;

        static bool IsSidecar(string path)
        {
            string ext = Path.GetExtension(path);
            foreach (string s in SegmentSidecarExtensions)
                if (string.Equals(ext, s, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Trace segment {File} is not in the trace catalog, and every span in it is in the catalogued segments "
                + "{Holders}: a compaction that did not finish left it — a source whose delete did not complete (a reader or "
                + "another program held it, or the server stopped first), or a merged segment the server stopped before "
                + "cataloguing. Moved to {MovedTo} rather than read a second time; nothing was deleted, and retention "
                + "removes it with the window it holds")]
    private static partial void LogSegmentSetAside(ILogger logger, string file, string holders, string movedTo);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Trace segment {File} holds only spans that the catalogued segments {Holders} hold, but could not be "
                + "moved to {Directory}: it is read as before, and its spans count twice in the window statistics, the "
                + "trace volume and the trace list until retention removes it")]
    private static partial void LogSegmentNotSetAside(ILogger logger, Exception exception, string file, string holders, string directory);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Trace segment {File} is not in the trace catalog and could not be compared with the catalogued segment "
                + "{Holder}, which meets its range: it is adopted, as before. Were it left by a compaction that did not "
                + "finish, its spans count twice in the window statistics, the trace volume and the trace list until "
                + "retention removes it")]
    private static partial void LogSegmentNotCompared(ILogger logger, Exception exception, string file, string holder);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Trace segment {File} is not in the trace catalog, and its {SpanCount} spans are more than the start "
                + "compares with the catalogued segments that meet its range, {Holder} the first, in one compaction "
                + "pass's memory: it is adopted, as before. Were it left by a compaction that did not finish, its spans "
                + "count twice in the window statistics, the trace volume and the trace list until retention removes it")]
    private static partial void LogSegmentTooLargeToCompare(ILogger logger, string file, int spanCount, string holder);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "The start compared trace segments the catalog does not name for {Seconds} s, its limit, and stopped: "
                + "the other {Count} are adopted, as before, without the comparison. Any of them left by a compaction "
                + "that did not finish counts its spans twice in the window statistics, the trace volume and the trace "
                + "list until retention removes it")]
    private static partial void LogSetAsideBudgetSpent(ILogger logger, int seconds, int count);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Information,
        Message = "Retention removed {Count} trace segment(s) from {Directory}, set aside at a start, with the window they held")]
    private static partial void LogRedundantSegmentsPruned(ILogger logger, int count, string directory);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Retention cannot date {File}, a trace segment set aside at a start: its header does not read, or is in "
                + "a format this build does not know. It is kept")]
    private static partial void LogRedundantSegmentUndated(ILogger logger, string file);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "Retention could not list {Directory}: the trace segments set aside there are tried again at its next pass")]
    private static partial void LogRedundantSegmentsNotListed(ILogger logger, Exception exception, string directory);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Information,
        Message = "Retention removed {Count} sidecar file(s) from {Directory} whose trace segment is gone")]
    private static partial void LogOrphanSidecarsPruned(ILogger logger, int count, string directory);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning,
        Message = "A sidecar file of {Count} trace segment(s) set aside, {First} the first, could not be moved with it and "
                + "stays in the data directory, read by nothing: the catalog lists it, and it is deleted from the background "
                + "and at the next start")]
    private static partial void LogSidecarsLeftBeside(ILogger logger, int count, string first);
}
