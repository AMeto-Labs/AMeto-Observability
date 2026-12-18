using Ameto.Core;
using Microsoft.Extensions.Logging;

namespace Ameto.Tracing.Storage;

// ── The files a merge or retention let go of ─────────────────────────────────────
//
// A merge moves the catalog from its sources to its output and then deletes the sources' files; retention
// takes expired segments out of the catalog and deletes theirs. That delete was one try, its refusal
// swallowed (DeleteSegmentFiles). A handle that does not share delete — an antivirus, a backup agent — kept
// the file, and the next start read it again: set aside when it could prove the catalogued segments held
// every span of it (SetAsideRedundantSegments), taken in beside them otherwise. A sidecar whose delete was
// refused stayed for good beside no .trc, since nothing lists sidecars.
//
// Now the catalog names them. The generation that takes a segment out of the catalog puts its file name on
// the manifest's list of files let go of (TraceManifest.Retired), so there is no moment at which it is in
// neither. The delete is tried at once, as before; what it leaves is tried again on the index worker's tick,
// ten seconds later and doubling up to ten minutes (DeferredRetryDelayMs), and a name leaves the list only
// when the file system says its .trc and every sidecar are gone — Gone, not "could not look" (FileLook). A
// start deletes a listed file instead of reading it: no comparison, no adoption, nothing in redundant/. What
// the list does not hold — the name of a manifest write that failed, a leftover of an earlier build — is the
// set-aside's, as before.
public sealed partial class TraceStorageEngine
{
    /// <summary>A file let go of whose delete is to be tried again, and when. Under <see cref="_retiredGate"/>.</summary>
    private sealed class RetiredFile(string name)
    {
        /// <summary>The segment's <c>.trc</c> name, in the data directory: what <see cref="TraceManifest.Retired"/> lists.</summary>
        public readonly string Name = name;

        /// <summary>Tries that left something behind; the next waits <see cref="DeferredRetryDelayMs"/> of it.</summary>
        public int Failures;

        /// <summary>When it is tried again, by <see cref="NowMs"/>.</summary>
        public long DueMs;

        /// <summary>Every file of it is gone, and only the manifest's list still names it: a write that refused to take it off.</summary>
        public bool FilesGone;
    }

    private readonly Lock _retiredGate = new();

    /// <summary>The files let go of that a try left behind, by name. Under <see cref="_retiredGate"/>.</summary>
    private readonly Dictionary<string, RetiredFile> _retiredRetry = new(StringComparer.Ordinal);

    /// <summary>
    /// The most names one tick tries (<see cref="RetryRetiredDeletes"/>): ten deletes and looks each. A pass
    /// that stops there says so, and the worker comes back after its short pause rather than its floor.
    /// </summary>
    internal const int RetiredPassLimit = 256;

    /// <summary>
    /// Test seam: called with each path a delete of a file let go of is about to remove — what it throws, the
    /// delete threw: a refusal on any system, where Linux removes a file under an open handle. Null in production.
    /// </summary>
    internal Action<string>? _beforeRetiredDeleteForTest;

    /// <summary>Test hook: the names whose delete is waiting to be tried again.</summary>
    internal string[] RetiredRetryForTest { get { lock (_retiredGate) return [.. _retiredRetry.Keys]; } }

    /// <summary>Test hook: the names the manifest lists as let go of.</summary>
    internal string[] RetiredListedForTest => [.. _manifest.Retired];

    /// <summary>Test hook: puts <paramref name="name"/> on the retry, as a delete that left a file of it does.</summary>
    internal void ScheduleRetiredForTest(string name)
    {
        lock (_retiredGate) ScheduleRetired(name, filesGone: false);
    }

    /// <summary>
    /// Deletes the files of segments the catalog has just let go of — by <paramref name="what"/>, a merge or
    /// retention — with every sidecar, and takes the ones gone off the manifest's list. What a refusal left is
    /// tried again on the tick (<see cref="RetryRetiredDeletes"/>), and said once for all of them.
    /// </summary>
    private void DeleteLetGoFiles(IEnumerable<string> trcPaths, string what)
    {
        List<string>? gone = null;
        int     left = 0;
        string? firstLeft = null;
        Exception? firstRefusal = null;
        foreach (string path in trcPaths)
        {
            string name = Path.GetFileName(path);
            if (DeleteSegmentFilesOf(path, out var refused)) { (gone ??= []).Add(name); continue; }
            left++;
            firstLeft    ??= name;
            firstRefusal ??= refused;
            lock (_retiredGate) ScheduleRetired(name, filesGone: false);
        }
        if (gone is not null) ForgetGoneFiles(gone);
        if (left == 0) return;

        LogLetGoNotDeleted(_logger, firstRefusal, left, what, firstLeft!, DeferredRetryDelayMs(0) / 1_000);
        WakeStatsRebuild();   // the index worker's wake: its idle wait was reckoned without these
    }

    /// <summary>
    /// The start's part, before anything is read: the files of every name the manifest lists as let go of —
    /// a delete an earlier run did not complete — deleted, with their sidecars, instead of read; the gone ones
    /// taken off the list in one write, the rest tried again on the tick. The listing passes these names over
    /// (<see cref="ScanColdSegments"/>).
    /// </summary>
    private void DeleteRetiredAtLoad()
    {
        var listed = _manifest.Retired;   // the published set: replaced by a write, never changed
        if (listed.Count == 0) return;

        List<string>? gone = null;
        int     left = 0;
        string? firstLeft = null;
        Exception? firstRefusal = null;
        foreach (string name in listed)
        {
            if (DeleteSegmentFilesOf(Path.Combine(_dataDir, name), out var refused)) { (gone ??= []).Add(name); continue; }
            left++;
            firstLeft    ??= name;
            firstRefusal ??= refused;
            lock (_retiredGate) ScheduleRetired(name, filesGone: false);
        }
        if (gone is not null)
        {
            ForgetGoneFiles(gone);
            LogRetiredDeletedAtLoad(_logger, gone.Count);
        }
        if (left > 0) LogLetGoNotDeleted(_logger, firstRefusal, left, "an earlier run", firstLeft!, DeferredRetryDelayMs(0) / 1_000);
    }

    /// <summary>
    /// The index worker's step for the files let go of: tries the deletes that are due again — the longest
    /// waiting first, at most <see cref="RetiredPassLimit"/> — and takes the gone ones off the manifest's list
    /// in one write. True when more were due than the pass took. A no-op, one lock, with nothing waiting.
    /// </summary>
    internal bool RetryRetiredDeletes()
    {
        RetiredFile[] due;
        bool more;
        long now = NowMs();
        lock (_retiredGate)
        {
            if (_retiredRetry.Count == 0) return false;
            var ready = new List<RetiredFile>();
            foreach (var f in _retiredRetry.Values)
                if (f.DueMs <= now) ready.Add(f);
            if (ready.Count == 0) return false;
            ready.Sort(static (a, b) => a.DueMs.CompareTo(b.DueMs));
            more = ready.Count > RetiredPassLimit;
            due  = [.. ready.Count > RetiredPassLimit ? ready.GetRange(0, RetiredPassLimit) : ready];
        }

        if (!TryBeginHeavyPhase()) return false;
        try
        {
            List<string>? gone = null;
            int     deleted = 0;
            string? firstDeleted = null;
            bool    closing = false;
            foreach (var f in due)
            {
                // A teardown has begun, and waits for this pass: the rest keep their names on the list, for
                // the next start. What this pass deleted is still taken off.
                if (Volatile.Read(ref _writesClosed) != 0) { closing = true; break; }
                if (f.FilesGone) { (gone ??= []).Add(f.Name); continue; }
                if (DeleteSegmentFilesOf(Path.Combine(_dataDir, f.Name), out _))
                {
                    (gone ??= []).Add(f.Name);
                    deleted++;
                    firstDeleted ??= f.Name;
                    continue;
                }
                lock (_retiredGate) ScheduleRetired(f.Name, filesGone: false);
            }
            if (gone is not null) ForgetGoneFiles(gone);
            if (deleted > 0) LogLetGoDeletedLater(_logger, deleted, firstDeleted!);
            return more && !closing;
        }
        finally { EndHeavyPhase(); }
    }

    /// <summary>
    /// How long until the earliest file let go of is due to be tried again — zero when one is due now — or
    /// null when none is waiting: one of the things the index worker sleeps by.
    /// </summary>
    internal TimeSpan? NextRetiredDeleteIn()
    {
        long now = NowMs();
        lock (_retiredGate)
        {
            if (_retiredRetry.Count == 0) return null;
            long due = long.MaxValue;
            foreach (var f in _retiredRetry.Values) due = Math.Min(due, f.DueMs);
            return TimeSpan.FromMilliseconds(Math.Max(0L, due - now));
        }
    }

    /// <summary>
    /// Puts <paramref name="name"/> on the retry, or counts one more failure of it: due again after
    /// <see cref="DeferredRetryDelayMs"/> of its failures so far. Under <see cref="_retiredGate"/>.
    /// </summary>
    private void ScheduleRetired(string name, bool filesGone)
    {
        if (!_retiredRetry.TryGetValue(name, out var f)) _retiredRetry[name] = f = new RetiredFile(name);
        f.DueMs     = NowMs() + DeferredRetryDelayMs(f.Failures);
        f.Failures++;
        f.FilesGone = filesGone;
    }

    /// <summary>
    /// Takes names whose files are all gone off the retry and off the manifest's list, in one write. A write
    /// that is refused leaves them listed — harmless: a start that finds a listed name with no file takes it
    /// off then — and the tick asks again.
    /// </summary>
    private void ForgetGoneFiles(List<string> names)
    {
        try
        {
            _manifest.ForgetRetired(names);
            lock (_retiredGate) foreach (string n in names) _retiredRetry.Remove(n);
        }
        catch (Exception ex)
        {
            lock (_retiredGate) foreach (string n in names) ScheduleRetired(n, filesGone: true);
            LogRetiredNotForgotten(_logger, ex, names.Count);
        }
    }

    /// <summary>
    /// Deletes a segment's <c>.trc</c> and every sidecar it may have; true when the file system then says each
    /// of them is gone. <paramref name="refused"/>: the first delete that threw.
    /// </summary>
    private bool DeleteSegmentFilesOf(string trcPath, out Exception? refused)
    {
        refused = null;
        bool gone = DeleteAndLook(trcPath, ref refused);
        foreach (string ext in SegmentSidecarExtensions)
            gone &= DeleteAndLook(Path.ChangeExtension(trcPath, ext), ref refused);   // every one tried, whatever came before
        return gone;
    }

    private bool DeleteAndLook(string path, ref Exception? refused)
    {
        try
        {
            _beforeRetiredDeleteForTest?.Invoke(path);
            File.Delete(path);   // no file there is no error
        }
        catch (Exception ex) { refused ??= ex; }
        return FileLook.Of(path) == FilePresence.Gone;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{Count} trace segment(s) let go of by {What} could not be deleted, {First} the first — another "
                + "program holds a file of it, or the file system did not answer. They are not read again: the catalog "
                + "lists them, and they are tried again from {Seconds} s, doubling up to ten minutes, and at the next start")]
    private static partial void LogLetGoNotDeleted(ILogger logger, Exception? exception, int count, string what, string first, long seconds);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "{Count} trace segment(s) let go of that an earlier try could not delete are deleted now, {First} the first")]
    private static partial void LogLetGoDeletedLater(ILogger logger, int count, string first);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "The start deleted what was left of {Count} trace segment(s) that a merge or retention had let go of "
                + "before it stopped, instead of reading them")]
    private static partial void LogRetiredDeletedAtLoad(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "The trace catalog could not take {Count} deleted segment(s) off its list of files let go of; tried again")]
    private static partial void LogRetiredNotForgotten(ILogger logger, Exception exception, int count);
}
