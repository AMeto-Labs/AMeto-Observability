using System.Diagnostics;
using Ameto.Core;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// The segment files of the traces: which there are, and all that happens to them. They are found at
/// a start, written by a flush, merged, and deleted when their term is over.
///
/// <para>THE DIRECTORY IS THE CATALOGUE. A file is one of the store's when it is there under its
/// name, and it gets the name whole, by one rename. There is no other record of the files that could
/// say something else than they do. A merged file names those it was made of, so that a stop between
/// its rename and their deletion costs nothing: the next start finds both, takes the one and deletes
/// the others.</para>
///
/// <para>A FILE THAT DOES NOT OPEN IS NOT GIVEN UP. A scanner may have it for a moment, a disk may
/// come back. What its name says of its time is told to whoever reads
/// (<see cref="UnreadableRegionLog"/>), it is asked again, later and later (<see cref="Retry"/>), and
/// it is deleted when any file of its time would be. Until it opens nobody knows which files it stands
/// for, so those it could have been made of are not merged. A directory that cannot be listed is
/// asked again in the same way, and until then every time is one that something is missing of.</para>
///
/// <para>WHO WAITS FOR WHOM. A flush writes and adds its file whatever else goes on, once the files are
/// known. All other work on the files takes turns. Reads take the list as it is (<see cref="Hold"/>)
/// and wait for nothing.</para>
/// </summary>
internal sealed class SpanSegmentStore : IDisposable
{
    /// <summary>How well files are packed: a flush is waited for, a merged file is there to stay.</summary>
    private const int FlushQuality = 3, MergeQuality = 6;

    /// <summary>At a start, a file somebody has open is asked for again so often, after <see cref="Soon"/> each time.</summary>
    private const int SoonTries = 3;

    /// <summary>So often a flush is refused what others went without before it leaves the rest of that to the next one. A disk that fails takes its time to say so.</summary>
    private const int MostRefusals = 4;

    /// <summary>What could not be merged is let be for so long. It costs the reads a little, and trying costs the machine a lot.</summary>
    private static readonly TimeSpan LetBeFor = TimeSpan.FromHours(1);

    private const string Unfinished = ".tmp";

    private readonly string              _directory;
    private readonly SpanStringPools?    _pools;
    private readonly UnreadableRegionLog _unreadable;
    private readonly ILogger             _logger;
    private readonly TimeProvider        _clock;
    private readonly CancellationToken   _stopping;

    /// <summary>Held for work on the files, but for a flush's: one thing at a time.</summary>
    private readonly Lock _work = new();

    /// <summary>Held for the change of the list itself.</summary>
    private readonly Lock _change = new();
    private SegmentList _list = SegmentList.Empty();

    /// <summary>The files that are there and did not open, by name.</summary>
    private readonly Dictionary<string, Unopened> _unopened = new(StringComparer.Ordinal);

    /// <summary>What the file system refused to do, by path: to delete a file, or to give it the ending of an earlier version's. Its own lock.</summary>
    private readonly Dictionary<string, Refused> _refused = new(StringComparer.Ordinal);

    /// <summary>The files of flushes that could not be listed, by name: the next flush has their spans, and stands for them while they are there. Under the lock of <see cref="_refused"/>.</summary>
    private readonly List<string> _unlisted = [];

    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int           _loadBegun;
    private volatile bool _isShort;
    private Tries         _listing;

    /// <summary>In the place of a time: all files that are there are open; and nobody knows which there are.</summary>
    private const long NoneShut = -1, NotKnown = long.MaxValue;

    /// <summary>When the last was named of the files that are there and not open, whatever keeps them, in milliseconds since 1970.</summary>
    private long _shut = NotKnown;

    /// <summary>The file a flush has written last, and the list it looked for its traces in.</summary>
    private (SpanSegment File, SegmentList Before)? _written;

    /// <summary>There is more to be found of some traces than the last flushes could find, and the list does not say so yet (<see cref="OlderParts.Returned"/>). A flush's own.</summary>
    private bool _hasReturned;

    /// <summary>What a search for the files has found to do and nobody needs to wait for (<see cref="Tidy"/>): files others stand for, and segments of earlier versions.</summary>
    private readonly List<string> _replacedFiles = [], _earlierFiles = [];
    private bool _isTidy = true;

    /// <summary>Files that are none of the store's by their names, each said once.</summary>
    private readonly HashSet<string> _strangers = new(StringComparer.Ordinal);

    /// <summary>Files that could not be merged, by name, and until when they are let be.</summary>
    private readonly Dictionary<string, DateTimeOffset> _letBe = new(StringComparer.Ordinal);
    private DateTimeOffset _noMergeBefore;

    // ── Test seams ───────────────────────────────────────────────────

    /// <summary>How long a flush waits for a search for the files that another has begun.</summary>
    internal TimeSpan                  LongestWaitForLoad = TimeSpan.FromSeconds(30);

    internal TimeSpan                  Soon       = TimeSpan.FromMilliseconds(200);
    internal Func<string, SpanSegment> OpenFile   = SpanSegment.Open;
    internal Action<string>            DeleteFile = File.Delete;
    internal Action<string, string>    MoveFile   = static (from, to) => File.Move(from, to, overwrite: true);
    internal Func<string, string[]>    ListFiles  = static directory => Directory.GetFiles(directory, "*" + SegmentFormat.Extension);
    internal Func<SpanSegment, string, bool> NameFile = static (file, path) => file.MoveTo(path);
    internal PageSize                  PageSize   = PageSize.Standard;

    /// <summary>The list is about to be changed: may throw what the change itself could.</summary>
    internal Action? ChangingForTest;

    /// <summary>A file is about to be written under this name.</summary>
    internal Action<string>? WritingForTest;

    /// <summary>A merge has its file, under its name, and the sources are listed and there still.</summary>
    internal Action? MergedForTest;

    // ── The store ────────────────────────────────────────────────────

    /// <summary>
    /// A store without files: they are found by <see cref="Load"/>. Files nobody finished writing are deleted, but for those an
    /// earlier version may have finished (<see cref="EarlierFiles.MayBeWhole"/>).
    /// </summary>
    /// <param name="stopping">The server stops: nothing waits any more, and what the next start would do as well is left to it.</param>
    public SpanSegmentStore(string directory, SpanStringPools? pools, UnreadableRegionLog unreadable, ILogger logger, TimeProvider? clock = null, CancellationToken stopping = default)
    {
        _directory  = directory;
        _pools      = pools;
        _unreadable = unreadable;
        _logger     = logger;
        _clock      = clock ?? TimeProvider.System;
        _stopping   = stopping;
        try
        {
            foreach (string path in Directory.GetFiles(directory, SegmentFormat.NameStart + "*" + Unfinished))
                if (!EarlierFiles.MayBeWhole(path)) Delete(path);
        }
        catch (Exception fault) when (fault is IOException or UnauthorizedAccessException)
        {
            // No reason for a server not to start: they are in nobody's way.
            _logger.LogWarning(fault, "It could not be looked for span segments nobody finished writing in {Directory}. The next start looks again", directory);
        }
    }

    public void Dispose()
    {
        SegmentList before;
        lock (_change) (before, _list) = (_list, SegmentList.Empty());
        before.LetGo();
    }

    /// <summary>What is known of the files without reading them. To read them, <see cref="Hold"/>.</summary>
    public SpanSegment[] Files => Volatile.Read(ref _list).Files;

    /// <summary>Whether a file has to be there under its name for now, for a next start that looks for it (<see cref="SpanLog.Needs"/>): it is not merged then.</summary>
    public Func<string, bool> IsNeeded { get; init; } = static _ => false;

    /// <summary>Ends when the search for the files has, whatever it found (<see cref="Load"/>).</summary>
    public Task Loaded => _loaded.Task;

    /// <summary>Files are missing that may be there the next time they are asked for.</summary>
    public bool IsShort => _isShort;

    /// <summary>The files as they are now, for the caller to let go of.</summary>
    public SegmentList Hold()
    {
        while (true)
        {
            var list = Volatile.Read(ref _list);
            if (list.TryHold()) return list;                // else another has taken its place meanwhile
        }
    }

    /// <summary>
    /// Changes the list. Its files are held by the list before too, until its last reader is done: so
    /// a file that goes is closed then, and by nobody earlier.
    /// </summary>
    /// <param name="hasReturned">Asked about the list as it is: see <see cref="SegmentList.With"/>.</param>
    private void Change(IReadOnlyList<SpanSegment> added, Predicate<SpanSegment>? goes, bool sameSpans, Predicate<SegmentList>? hasReturned = null)
    {
        ChangingForTest?.Invoke();
        SegmentList before;
        lock (_change)
        {
            before = _list;
            Volatile.Write(ref _list, before.With(added, goes, sameSpans, hasReturned?.Invoke(before) == true));
        }
        before.LetGo();
    }

    /// <summary>
    /// A read of a listed file failed. Says so, the first time, and answers whether what it was after is
    /// lost for good.
    /// </summary>
    public bool Met(SpanSegment file, Exception fault)
    {
        bool lost = fault is InvalidDataException, first = file.Remember(fault);
        if (!first) _logger.LogDebug(fault, "{File} could not be read", file.Name);
        else if (lost) _logger.LogError(fault, "{File} is damaged. What is sound of it is still read; the rest of its traces are missing", file.Name);
        else _logger.LogWarning(fault, "{File} could not be read. The next read asks again", file.Name);
        return lost;
    }

    // ── A flush ──────────────────────────────────────────────────────

    /// <summary>
    /// Writes the spans of a flush as a file, whole and under its name when this returns. It is the
    /// caller's until it is given to <see cref="Add"/>.
    ///
    /// <para>It looks into the other files for the traces it has a part of. So they are searched for
    /// here when nobody has begun to, and waited for when somebody has; not for ever, and not when the
    /// server stops. What it says of a trace while some file is not open, or does not hand over something, says that it may
    /// lack that; it is found by the first flush the trace goes on in when it is there again.</para>
    /// </summary>
    /// <param name="naming">Told the name of the file before it gets it, when all that is in it is on the disk.</param>
    public SpanSegment Write(SpanRun spans, Action<string>? naming = null)
    {
        if (Interlocked.Exchange(ref _loadBegun, 1) == 0) Find();
        else if (!_loaded.Task.IsCompleted)
        {
            try { _loaded.Task.Wait(LongestWaitForLoad, _stopping); }
            catch (OperationCanceledException) { }
        }
        AskAgain();
        long shut   = Volatile.Read(ref _shut);             // before the files: one that opens just now is in both then, and not in neither
        var  before = Hold();
        try
        {
            string[] unlisted;
            lock (_refused) unlisted = [.. _unlisted.Where(name => _refused.ContainsKey(Path.Combine(_directory, name)))];
            long now   = Now();
            long? away = shut switch { NoneShut => null, NotKnown => now / 1_000_000 + SegmentName.LongestSetBack, _ => shut };
            var made   = Named(path => SpanFlush.Write(path, spans, before.Files, _pools, FlushQuality, now, (file, fault) =>
            {
                if (file is not null)
                {
                    Met(file, fault);
                    return;
                }
                _hasReturned = true;                        // for the next one, which may have the memory
                _logger.LogWarning(fault, "There was no memory to look for what other files have of the traces of a flush. Those they do have are counted twice, and may be listed twice");
            }, PageSize, unlisted, Soon, before.Older.Returned, away), naming: naming);
            _written = (made, before);
            return made;
        }
        finally { before.LetGo(); }
    }

    /// <summary>Asks the files for what flushes went without, each place in its turn, and has the list say so when any is there now.</summary>
    private void AskAgain()
    {
        try
        {
            var list = Hold();
            try
            {
                var places = new List<(long Turn, SpanSegment File, FilePlace Place)>();
                foreach (var file in list.Files) file.AddWithheld(places);
                places.Sort(static (a, b) => a.Turn.CompareTo(b.Turn));
                int refusals = 0;
                foreach (var (_, file, place) in places)
                {
                    if (file.AskAgain(place)) _hasReturned = true;
                    else if (++refusals == MostRefusals) break;
                }
            }
            finally { list.LetGo(); }
            if (!_hasReturned) return;
            Change([], goes: null, sameSpans: true, static _ => true);
            _hasReturned = false;
        }
        catch (OutOfMemoryException) { }                    // the next flush asks, and this one does without
    }

    /// <summary>
    /// Lists a file that was written. The store holds it from now on, and not the caller. When this
    /// throws the file is not listed, and its spans are the caller's again.
    /// </summary>
    public void Add(SpanSegment file)
    {
        var written = _written;
        _written = null;
        try { Change([file], goes: null, sameSpans: false, HasReturned); }
        catch
        {
            file.LetGo();
            TakeBack(file.FilePath, madeOf: null);
            throw;
        }
        file.LetGo();
        lock (_refused) _unlisted.Clear();                  // this one stands for them, or they are gone

        // Something may have come back while it was being written: what the file says lacks it, and was made after it came. Then what is known of the
        // traces is another (two that came back one after the other may have the same number). Or a merge has read what the flush went without, and the
        // file that would be asked again is gone.
        bool HasReturned(SegmentList now) =>
            written is not { } last || last.File != file || last.Before.Older != now.Older
            || last.Before.Files.Any(f => f.WithholdsAny && !now.Files.Contains(f));
    }

    /// <summary>
    /// Has a file written under a name of its own, and gives it its right one. Wherever the clock is, that says no earlier time
    /// than the file's <see cref="SegmentFacts.Generation"/>: when it does not open, there is nothing else to go by.
    /// </summary>
    /// <param name="sources">The files it is made of. None of their names says it was given later than its own does: see <see cref="SegmentName.MayBeMadeOf"/>.</param>
    private SpanSegment Named(Func<string, SpanSegment> write, List<SpanSegment>? sources = null, Action<string>? naming = null)
    {
        string  path  = Path.Combine(_directory, $"{SegmentFormat.NameStart}{Guid.NewGuid():N}{Unfinished}");
        string? named = null;
        SpanSegment? file = null;
        try
        {
            WritingForTest?.Invoke(path);
            file = write(path);
            long at = Math.Max(_clock.GetUtcNow().ToUnixTimeMilliseconds(), file.Facts.Generation);
            foreach (var source in sources ?? [])
                if (SegmentFormat.TryParseName(source.Name, out var said)) at = Math.Max(at, said.NamedAt);
            string name = SegmentFormat.NameOf(in file.Facts, DateTimeOffset.FromUnixTimeMilliseconds(Math.Min(at, SegmentFormat.LatestName)));
            naming?.Invoke(name);
            named = Path.Combine(_directory, name);
            file.IsNameSafe = NameFile(file, named);
            if (!file.IsNameSafe)
                _logger.LogWarning("{File} has its name, but its directory could not be written through to the disk: until that is done by the system itself, a power loss can bring the name back it was written under, and the next start deletes such a file", file.Name);
            return file;
        }
        catch
        {
            file?.LetGo();
            Delete(path);
            if (named is not null) TakeBack(named, sources is null ? null : file!.Replaces);        // a name may be given and an error come of it all the same
            throw;
        }
    }

    /// <summary>
    /// Deletes a file that is not to be listed after all. While it is there all the same, the next start would find its spans twice,
    /// and it is remembered whose they are: those of <paramref name="madeOf"/>, or the next flush's.
    /// </summary>
    private void TakeBack(string path, IReadOnlyList<string>? madeOf)
    {
        if (Delete(path)) return;
        lock (_refused)
        {
            if (madeOf is null) _unlisted.Add(Path.GetFileName(path));
            else if (_refused.TryGetValue(path, out var what)) _refused[path] = what with { MadeOf = madeOf };
        }
    }

    // ── A start ──────────────────────────────────────────────────────

    /// <summary>
    /// Finds the files of the directory, and lists all that open at once. Who calls it first does it; anybody
    /// after waits for the end of it. Then those that others stand for are deleted, and those of
    /// earlier versions set aside: there may be thousands, and <see cref="Loaded"/> does not wait for that.
    /// </summary>
    /// <param name="ct">Who called it is to end: what is left to delete or to set aside then is left to the next start.</param>
    public void Load(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _loadBegun, 1) == 0) Find();
        else _loaded.Task.Wait();
        lock (_work) Tidy(ct);
    }

    private void Find()
    {
        try { lock (_work) FindFiles(); }
        finally { _loaded.TrySetResult(); }
    }

    /// <summary>Does what a search for the files has left to do.</summary>
    private void Tidy(CancellationToken ct = default)
    {
        if (_isTidy || IsStopping(ct)) return;
        foreach (string path in _replacedFiles) Delete(path);
        _replacedFiles.Clear();
        SetAside(_earlierFiles, ct);
        _earlierFiles.Clear();
        _isTidy = true;
    }

    private bool IsStopping(CancellationToken ct) => _stopping.IsCancellationRequested || ct.IsCancellationRequested;

    private void FindFiles()
    {
        long begun   = Stopwatch.GetTimestamp();
        var  answers = new List<Answer>();
        List<Answer>    others;
        HashSet<string> replaced;
        try
        {
            HashSet<string> goes;                               // files that are to be deleted and are there still
            lock (_refused) goes = [.. _refused.Where(static r => r.Value.MoveTo is null).Select(static r => Path.GetFileName(r.Key))];
            foreach (string path in ListFiles(_directory))
            {
                string name = Path.GetFileName(path);
                if (goes.Contains(name)) continue;
                if (SegmentFormat.TryParseName(name, out _)) answers.Add(Open(path));
                else if (_strangers.Add(name)) _logger.LogWarning("{File} is not a span segment by its name, and is left alone", name);
            }
            for (int i = 0; i < SoonTries && answers.Exists(static a => a.Why == Reason.Busy); i++)
            {
                Thread.Sleep(Soon);
                for (int a = 0; a < answers.Count; a++)
                    if (answers[a].Why == Reason.Busy) answers[a] = Open(answers[a].Path);
            }

            var opened = answers.FindAll(static a => a.File is not null).ConvertAll(static a => a.File!);
            replaced   = NamesReplacedBy(opened);
            others     = answers.FindAll(a => a.File is null && !replaced.Contains(a.Name));
            // What is missing is said before the rest can be read: a read is never whole without it.
            using (_unreadable.Batch())
                foreach (var answer in others)
                    if (answer.Why != Reason.Earlier) Miss(answer);
            Admit(opened, replaced);
        }
        catch (Exception fault)
        {
            // Whatever it was, no memory for the list too: all files are in it that can be, or all is missing and is said to be.
            foreach (var answer in answers) answer.File?.LetGo();
            _listing.Refused(_clock.GetUtcNow());
            Settle();
            _unreadable.Record(_directory, long.MinValue, long.MaxValue);
            // Said once: what it costs is the same until it is over.
            _logger.Log(_listing.Count == 1 ? LogLevel.Error : LogLevel.Debug, fault,
                        "The span segments in {Directory} could not be found. It is tried again; until then their traces are missing", _directory);
            return;
        }
        foreach (var answer in answers) if (answer.File is not null || replaced.Contains(answer.Name)) Forget(answer.Name);
        if (_listing.Count > 0) _unreadable.Remove(_directory);
        _listing = default;
        _logger.LogInformation("Loaded {Count} span segments in {Ms:F0} ms", Files.Length, Stopwatch.GetElapsedTime(begun).TotalMilliseconds);

        _replacedFiles.AddRange(answers.FindAll(a => replaced.Contains(a.Name)).ConvertAll(static a => a.Path));
        _earlierFiles.AddRange(others.FindAll(static a => a.Why == Reason.Earlier).ConvertAll(static a => a.Path));
        _isTidy = false;
        Settle();
    }

    private static HashSet<string> NamesReplacedBy(List<SpanSegment> files)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files) names.UnionWith(file.Replaces);
        return names;
    }

    /// <summary>Lists files that have opened; those that others stand for are not listed, or not any more. They are the caller's still when this throws.</summary>
    private void Admit(List<SpanSegment> opened, HashSet<string> replaced)
    {
        if (opened.Count == 0) return;
        Change(opened.FindAll(f => !replaced.Contains(f.Name)), f => replaced.Contains(f.Name), sameSpans: false, static _ => true);
        foreach (var file in opened) file.LetGo();
    }

    // ── Files that do not open ───────────────────────────────────────

    /// <summary>Why a file has not opened.</summary>
    private enum Reason
    {
        None,

        /// <summary>The machine did not hand it over. It may the next time.</summary>
        Busy,

        /// <summary>It is not there any more.</summary>
        Gone,

        /// <summary>It is not what was written. Asked again all the same: it may be a copy that is not finished.</summary>
        Damaged,

        /// <summary>A later version of the server wrote it. It is not asked again: this one does not learn to read it.</summary>
        Newer,

        /// <summary>A version before this format wrote it.</summary>
        Earlier,
    }

    /// <summary>What came of opening a file.</summary>
    private readonly record struct Answer(string Path, SpanSegment? File, Reason Why, Exception? Fault)
    {
        public string Name => System.IO.Path.GetFileName(Path);
    }

    /// <summary>How often something was refused, and when to ask again: in ten seconds, then in twenty, at last every ten minutes.</summary>
    private struct Tries
    {
        private const int Longest = 600;

        public int            Count;
        public DateTimeOffset Next;

        public void Refused(DateTimeOffset now) => Next = now.AddSeconds(Math.Min(Longest, 10 << Math.Min(Count++, 6)));

        public void Never() => Next = DateTimeOffset.MaxValue;

        public readonly bool IsDue(DateTimeOffset now) => Next != DateTimeOffset.MaxValue && IsOver(Next, now, TimeSpan.FromSeconds(Longest));
    }

    /// <summary>Whether a time of rest is over, of <paramref name="length"/> at the most. When more is left of it than that, the clock was set back.</summary>
    private static bool IsOver(DateTimeOffset until, DateTimeOffset now, TimeSpan length) => until <= now || until - now > length;

    private sealed class Unopened(string path, SegmentName said)
    {
        public readonly string      Path = path;
        public readonly SegmentName Said = said;

        /// <summary>What its term is counted from.</summary>
        public readonly long TermFrom = SegmentFormat.TermFrom(said.Starts, said.NamedAt > 0 ? said.NamedAt * 1_000_000 : SegmentFormat.WrittenAt(path));

        public Reason Why;
        public Tries  Tries;
    }

    private struct Refused
    {
        /// <summary>The name to give the file; null when it is to be deleted.</summary>
        public string? MoveTo;
        public Tries   Tries;

        /// <summary>
        /// Of a merged file that could not be listed, the names of those it was made of. They are listed still, and must
        /// not be merged into another while this one is there: the next start would take its word that it stands for them.
        /// </summary>
        public IReadOnlyList<string>? MadeOf;
    }

    private Answer Open(string path)
    {
        try
        {
            return new(path, OpenFile(path), Reason.None, null);
        }
        catch (OtherSpanFormatException other)
        {
            return new(path, null, other.IsNewer ? Reason.Newer : Reason.Earlier, other);
        }
        catch (FileNotFoundException fault)
        {
            return new(path, null, Reason.Gone, fault);
        }
        catch (Exception fault) when (fault is not InvalidDataException && SpanSegment.IsReadFault(fault))
        {
            // The directory not being there is one of these: it is no word on a file of it.
            return new(path, null, Reason.Busy, fault);
        }
        catch (Exception fault) when (fault is not OutOfMemoryException)
        {
            // Whatever else comes of its bytes, it is they that are wrong: one file is not to keep the others from being found.
            return new(path, null, Reason.Damaged, fault);
        }
    }

    /// <summary>Remembers a file that did not open, and tells reads which time they miss some spans of.</summary>
    private void Miss(in Answer answer)
    {
        if (!_unopened.TryGetValue(answer.Name, out var file))
        {
            if (!SegmentFormat.TryParseName(answer.Name, out var said)) return;
            _unopened.Add(answer.Name, file = new(answer.Path, said));
            _unreadable.Record(answer.Path, said.Starts.From, said.Starts.To);
        }
        if (file.Why != answer.Why) Say(answer);
        file.Why = answer.Why;
        file.Tries.Refused(_clock.GetUtcNow());
        if (answer.Why == Reason.Newer) file.Tries.Never();
    }

    private void Say(in Answer answer)
    {
        switch (answer.Why)
        {
            case Reason.Busy:
                _logger.LogWarning(answer.Fault, "{File} could not be opened. It is tried again; until then traces of its time are incomplete", answer.Name);
                break;
            case Reason.Gone:
                _logger.LogWarning("{File} is not there any more. Unless it comes back, traces of its time are incomplete", answer.Name);
                break;
            case Reason.Damaged:
                _logger.LogError(answer.Fault, "{File} is damaged and cannot be read. Traces of its time are incomplete. It is deleted when their term is over", answer.Name);
                break;
            case Reason.Newer:
                _logger.LogWarning(answer.Fault, "{File} was written by a later version of the server and is not read by this one. Until that version is back, traces of its time are incomplete. It is deleted when their term is over", answer.Name);
                break;
        }
    }

    private void Forget(string name)
    {
        if (_unopened.Remove(name, out var file)) _unreadable.Remove(file.Path);
    }

    /// <summary>Asks again for all that was refused and is due: files that did not open, deletions, names.</summary>
    /// <param name="ct">As for <see cref="Load"/>.</param>
    public void Retry(CancellationToken ct = default)
    {
        lock (_work)
        {
            var now = _clock.GetUtcNow();
            if (_listing.Count > 0 && _listing.IsDue(now)) FindFiles();

            var opened  = new List<SpanSegment>();
            var earlier = new List<string>();
            string[]        names;
            HashSet<string> replaced;
            try
            {
                foreach (var file in _unopened.Values.Where(f => f.Tries.IsDue(now)).ToList())
                {
                    var answer = Open(file.Path);
                    if (answer.File is not null) opened.Add(answer.File);
                    else if (answer.Why != Reason.Earlier) Miss(answer);
                    else
                    {
                        Forget(answer.Name);
                        earlier.Add(answer.Path);
                    }
                }
                names    = [.. opened.Select(static f => f.Name)];
                replaced = NamesReplacedBy(opened);
                Admit(opened, replaced);
            }
            catch
            {
                foreach (var file in opened) file.LetGo();
                throw;
            }
            // Listed first, and only then not missing any more: a read that finds nothing missing finds them.
            foreach (string name in names)
            {
                Forget(name);
                _logger.LogInformation("{File} could be opened now", name);
            }
            foreach (string name in replaced)
            {
                Forget(name);
                if (SegmentFormat.TryParseName(name, out _)) _replacedFiles.Add(Path.Combine(_directory, name));
            }
            _earlierFiles.AddRange(earlier);
            _isTidy &= _replacedFiles.Count == 0 && _earlierFiles.Count == 0;
            Tidy(ct);

            KeyValuePair<string, Refused>[] refused;
            lock (_refused) refused = [.. _refused.Where(r => r.Value.Tries.IsDue(now))];
            foreach (var (path, what) in refused)
            {
                if (IsStopping(ct)) break;
                Do(path, what.MoveTo);
            }
            Settle();
        }
    }

    /// <summary>When <see cref="Retry"/> has something to ask for next; null when nothing was refused.</summary>
    public DateTimeOffset? NextRetry()
    {
        lock (_work)
        lock (_refused)
        {
            var next = DateTimeOffset.MaxValue;
            if (_listing.Count > 0) next = _listing.Next;
            foreach (var file in _unopened.Values) if (file.Tries.Next < next) next = file.Tries.Next;
            foreach (var what in _refused.Values) if (what.Tries.Next < next) next = what.Tries.Next;
            return next == DateTimeOffset.MaxValue ? null : next;
        }
    }

    private void Settle()
    {
        bool isListed = _listing.Count == 0, isBusy = false;
        long shut     = NoneShut;
        foreach (var file in _unopened.Values)
        {
            shut    = Math.Max(shut, file.Said.NamedAt);
            isBusy |= file.Why == Reason.Busy;
        }
        Volatile.Write(ref _shut, isListed ? shut : NotKnown);
        _isShort = !isListed || isBusy;
    }

    // ── Files that go, and files of earlier versions ─────────────────

    private bool Delete(string path) => Do(path, null);

    /// <summary>
    /// Deletes a file, or gives it another name. False when that was refused: then it is asked again by
    /// <see cref="Retry"/>, and by the next start.
    /// </summary>
    private bool Do(string path, string? moveTo)
    {
        try
        {
            if (moveTo is null) DeleteFile(path);
            else MoveFile(path, moveTo);
        }
        catch (Exception fault) when (fault is FileNotFoundException or DirectoryNotFoundException) { }        // gone already
        catch (Exception fault) when (fault is IOException or UnauthorizedAccessException or OutOfMemoryException)
        {
            Refused what;
            lock (_refused)
            {
                _refused.TryGetValue(path, out what);
                what.MoveTo = moveTo;
                what.Tries.Refused(_clock.GetUtcNow());
                _refused[path] = what;
            }
            // A scanner that has the file for a moment is no news; one that has it for a minute is.
            _logger.Log(what.Tries.Count == 4 ? LogLevel.Warning : LogLevel.Debug, fault, "{File} is not read any more, but cannot be {What} yet. It is tried again",
                        Path.GetFileName(path), moveTo is null ? "deleted" : "set aside");
            return false;
        }
        lock (_refused) _refused.Remove(path);
        return true;
    }

    /// <summary>
    /// Gives segments of earlier versions, and all that lies beside them, the ending that says so. What
    /// lies beside them is looked for when there is no segment either: a start before this one may have
    /// come no further.
    ///
    /// <para>It is SAID FIRST. Said when all is done it was not said at all by a start that was ended before that, or whose
    /// renames were refused and went through later: and the next one finds none any more to say it of.</para>
    /// </summary>
    private void SetAside(List<string> segments, CancellationToken ct)
    {
        try
        {
            if (segments.Count > 0)
            {
                long bytes = 0;
                foreach (string path in segments) bytes += new FileInfo(path) is { Exists: true } file ? file.Length : 0;
                _logger.LogWarning(
                    "{Count} span segments ({Bytes:N0} bytes) were written by an earlier version of the server, whose format is not read any more. They are set aside as "
                  + "*.trc.old: their traces are not shown, retention deletes them when their term is over, and to go back to that version take the ending .old off again",
                    segments.Count, bytes);
            }
            foreach (string path in segments)
            {
                if (IsStopping(ct)) return;
                Do(path, path + EarlierFiles.Mark);
            }
            foreach (string path in EarlierFiles.ToKeep(_directory))
            {
                if (IsStopping(ct)) return;
                Do(path, path + EarlierFiles.Mark);
            }
            foreach (string path in EarlierFiles.ToDelete(_directory)) Delete(path);
        }
        catch (Exception fault) when (fault is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(fault, "Not all files of an earlier version could be set aside. The next start tries again");
        }
    }

    /// <summary>
    /// Deletes the files whose term is counted from before <paramref name="cutoff"/>, in nanoseconds since
    /// 1970 (<see cref="SegmentFormat.TermFrom"/>): read or not, of this version or another, a later one's too. How many went.
    /// </summary>
    public int DeleteBefore(long cutoff)
    {
        lock (_work)
        {
            Tidy();
            int gone = 0;
            var old  = Files.Where(f => f.Facts.TermFrom < cutoff).ToHashSet();
            if (old.Count > 0) Change([], old.Contains, sameSpans: false);
            foreach (var file in old) if (Delete(file.FilePath)) gone++;
            foreach (var (name, file) in _unopened.Where(f => f.Value.TermFrom < cutoff).ToList())
            {
                Forget(name);
                if (Delete(file.Path)) gone++;
            }
            try
            {
                foreach (string path in EarlierFiles.SegmentsBefore(_directory, cutoff))
                {
                    if (!Delete(path)) continue;
                    gone++;
                    foreach (string beside in EarlierFiles.Beside(path)) Delete(beside);
                }
                foreach (string path in EarlierFiles.LeftAlone(_directory)) Delete(path);
                EarlierFiles.DeleteEmptyDirectory(_directory);
            }
            catch (Exception fault) when (fault is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(fault, "The files of an earlier version could not be gone through. The next time they are");
            }
            Settle();
            return gone;
        }
    }

    // ── Merging ──────────────────────────────────────────────────────

    /// <summary>
    /// Merges files until none are worth it (<see cref="MergePlan"/>), each merge in its turn at
    /// <paramref name="gate"/>. How many were made.
    /// </summary>
    public int Merge(BackgroundRewriteGate gate, CancellationToken ct)
    {
        int merges = 0;
        while (true)
        {
            using (gate.Enter())
            lock (_work)
            {
                var now = _clock.GetUtcNow();
                if (ct.IsCancellationRequested || _listing.Count > 0 || !IsOver(_noMergeBefore, now, LetBeFor)) return merges;
                Tidy();
                if (!_isTidy) return merges;                // what a listed file stands for has to be known to be there still
                foreach (var (name, until) in _letBe) if (IsOver(until, now, LetBeFor)) _letBe.Remove(name);
                List<SpanSegment> sources = [];
                var list = Hold();
                try
                {
                    var files = Array.FindAll(list.Files, f => !f.IsDamaged && !_letBe.ContainsKey(f.Name) && !IsNeeded(f.Name) && !MayBeReplaced(f));
                    var sizes = Array.ConvertAll(files, static f => new MergeFile(f.Facts.Spans, f.Facts.TermFrom, f.CutTraces, f.Facts.LateCalls));
                    sources   = MergePlan.Next(sizes, Now()).ConvertAll(i => files[i]);
                    if (sources.Count == 0) return merges;
                    Merge(sources, ct);
                    merges++;
                }
                catch (SegmentReadException fault)
                {
                    Met(fault.File, fault.InnerException!);
                    _letBe[fault.File.Name] = now + LetBeFor;
                }
                catch (OperationCanceledException) { return merges; }
                catch (Exception fault) when (fault is IOException or UnauthorizedAccessException)
                {
                    // It is the new file that could not be written, and no other could be either.
                    _logger.LogWarning(fault, "Span segments could not be merged. They stay as they are, and nothing is merged for an hour");
                    _noMergeBefore = now + LetBeFor;
                    return merges;
                }
                catch (Exception fault)
                {
                    // Something about these: the others are not to wait for them. With no sources, about none of them.
                    _logger.LogError(fault, "{Count} span segments could not be merged ({Files}). They stay as they are for an hour", sources.Count, string.Join(", ", sources.Select(static f => f.Name)));
                    if (sources.Count == 0) _noMergeBefore = now + LetBeFor;
                    foreach (var file in sources) _letBe[file.Name] = now + LetBeFor;
                }
                finally { list.LetGo(); }
            }
        }
    }

    private long Now() => _clock.GetUtcNow().ToUnixTimeMilliseconds() * 1_000_000;

    /// <summary>Whether a file that is there and not listed was made of this one, or may have been.</summary>
    private bool MayBeReplaced(SpanSegment file)
    {
        lock (_refused)
            foreach (var other in _refused.Values)
                if (other.MadeOf is { } sources && sources.Contains(file.Name)) return true;
        if (_unopened.Count == 0 || !SegmentFormat.TryParseName(file.Name, out var said)) return false;
        foreach (var other in _unopened.Values) if (other.Said.MayBeMadeOf(in said)) return true;
        return false;
    }

    private void Merge(List<SpanSegment> sources, CancellationToken ct)
    {
        // Files the sources stand for are named on for as long as they are there: were this one the only file at the next
        // start, nobody else would say that they are not to be read.
        var there = new List<string>();
        lock (_refused)
            foreach (var source in sources)
                foreach (string name in source.Replaces)
                    if (_refused.ContainsKey(Path.Combine(_directory, name))) there.Add(name);

        long begun  = Stopwatch.GetTimestamp();
        var  merged = Named(path => SpanSegmentMerge.Write(path, sources, there, _pools, MergeQuality, PageSize, ct), sources);
        MergedForTest?.Invoke();
        Swap(sources, merged);
        _logger.LogInformation("Merged {Count} span segments into {File}: {Spans} spans in {Ms:F0} ms", sources.Count, merged.Name, merged.Facts.Spans, Stopwatch.GetElapsedTime(begun).TotalMilliseconds);
    }

    /// <summary>
    /// Lists a merged file in the place of those it was made of, and deletes these; when it cannot be listed, that
    /// one. What is left to delete has to be remembered whatever happens then, no memory for it too: so both
    /// have their place among the refused before, and only the change of the list decides whose it is.
    /// </summary>
    private void Swap(List<SpanSegment> sources, SpanSegment merged)
    {
        string[] old = [.. sources.Select(static f => f.FilePath)];
        string   made = merged.FilePath;
        bool     done = false;
        try
        {
            lock (_refused)
            {
                _refused[made] = new() { MadeOf = merged.Replaces };
                foreach (string path in old) _refused[path] = default;
            }
            // The merge has read what flushes went without in a source, and nobody will ask that file again.
            Change([merged], sources.Contains, sameSpans: true, _ => sources.Exists(static f => f.WithholdsAny));
            done = true;
        }
        finally
        {
            lock (_refused)
            {
                if (done) _refused.Remove(made);
                else foreach (string path in old) _refused.Remove(path);
            }
            merged.LetGo();
            if (!done) Delete(made);
        }
        foreach (string path in old) Delete(path);
    }
}
